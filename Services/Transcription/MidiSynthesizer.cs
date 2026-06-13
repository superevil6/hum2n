using System;
using System.Collections.Generic;
using System.Linq;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace hum2n.Services.Transcription;

/// <summary>
/// Renders a MIDI file to a mono float buffer. Each note is synthesized with
/// the supplied <see cref="InstrumentVoice"/>: additive harmonic mix, or 2-op
/// FM (carrier phase-modulated by a modulator oscillator) for the FM mode.
/// </summary>
public readonly record struct SynthesizerNote(double StartSeconds, double DurationSeconds, int MidiNumber, float Velocity);

public sealed class MidiSynthesizer
{
    public const int SampleRate = 44100;
    private const int TailSamples = 4096; // pad so release tails don't get cut off

    public float[] Render(string midiPath, InstrumentVoice voice, float portamentoSeconds = 0f)
    {
        var midiFile = MidiFile.Read(midiPath);
        var tempoMap = midiFile.GetTempoMap();
        var notes = midiFile.GetNotes().ToList();
        if (notes.Count == 0) return Array.Empty<float>();

        var synthNotes = new List<SynthesizerNote>(notes.Count);
        foreach (var n in notes)
        {
            var start = TimeConverter.ConvertTo<MetricTimeSpan>(n.Time, tempoMap);
            var len = LengthConverter.ConvertTo<MetricTimeSpan>(n.Length, n.Time, tempoMap);
            synthNotes.Add(new SynthesizerNote(
                start.TotalMicroseconds / 1_000_000.0,
                len.TotalMicroseconds / 1_000_000.0,
                n.NoteNumber,
                (float)n.Velocity / 127f));
        }

        return RenderFromNotes(synthNotes, voice, portamentoSeconds);
    }

    public float[] RenderFromNotes(IEnumerable<SynthesizerNote> notes, InstrumentVoice voice, float portamentoSeconds = 0f)
    {
        var ordered = notes.OrderBy(n => n.StartSeconds).ToList();
        if (ordered.Count == 0) return Array.Empty<float>();

        var lastEnd = ordered.Max(n => n.StartSeconds + n.DurationSeconds);
        var totalSeconds = lastEnd + 0.5 + voice.ReleaseSeconds;
        var totalSamples = (int)(totalSeconds * SampleRate) + TailSamples;
        var output = new float[totalSamples];

        const float MaxGlideGapSec = 0.12f;
        float? prevFreq = null;
        double prevEndSec = 0;

        foreach (var note in ordered)
        {
            var startSec = note.StartSeconds;
            var durationSec = note.DurationSeconds;
            var startSample = (int)Math.Round(startSec * SampleRate);
            var noteSamples = Math.Max(1, (int)Math.Round(durationSec * SampleRate));
            var freq = MidiToHz(note.MidiNumber);
            var velocity = note.Velocity;

            var glideFromFreq = freq;
            var slideSamples = 0;
            if (portamentoSeconds > 0f
                && prevFreq.HasValue
                && startSec - prevEndSec <= MaxGlideGapSec
                && MathF.Abs(prevFreq.Value - freq) > 0.01f)
            {
                glideFromFreq = prevFreq.Value;
                slideSamples = Math.Min(
                    (int)(portamentoSeconds * SampleRate),
                    Math.Max(1, noteSamples / 2));
            }

            switch (voice.Mode)
            {
                case SynthMode.Fm:
                    RenderFmNote(output, startSample, noteSamples, freq, velocity, voice, glideFromFreq, slideSamples);
                    break;
                case SynthMode.Pulse:
                    RenderPulseNote(output, startSample, noteSamples, freq, velocity, voice, glideFromFreq, slideSamples);
                    break;
                default:
                    RenderAdditiveNote(output, startSample, noteSamples, freq, velocity, voice, glideFromFreq, slideSamples);
                    break;
            }

            prevFreq = freq;
            prevEndSec = startSec + durationSec;
        }

        for (var i = 0; i < output.Length; i++)
            output[i] = MathF.Tanh(output[i]);

        return output;
    }

    private static void RenderAdditiveNote(float[] output, int startSample, int durationSamples,
                                             float freq, float velocity, InstrumentVoice voice,
                                             float glideFromFreq, int slideSamples)
    {
        if (startSample >= output.Length) return;
        var env = AdsrState.Create(voice.AttackSeconds, voice.DecaySeconds, voice.SustainLevel,
                                    voice.ReleaseSeconds, durationSamples);

        var nHarm = voice.HarmonicAmps.Length;
        if (nHarm == 0) return;

        Span<float> phases = stackalloc float[nHarm];
        for (var k = 0; k < nHarm; k++) phases[k] = 0f;

        float harmSum = 0f;
        for (var k = 0; k < nHarm; k++) harmSum += voice.HarmonicAmps[k];
        if (harmSum < 1e-6f) harmSum = 1f;

        var amp = velocity * voice.Gain;
        var drive = 1f + voice.Distortion * 3f;
        var endSample = Math.Min(startSample + durationSamples + env.ReleaseSamples + TailSamples, output.Length);

        for (var i = startSample; i < endSample; i++)
        {
            var local = i - startSample;
            var e = env.Evaluate(local);
            if (e < 1e-4f && local >= durationSamples) break;

            var currentFreq = slideSamples > 0 && local < slideSamples
                ? glideFromFreq + (freq - glideFromFreq) * ((float)local / slideSamples)
                : freq;
            var omega = MathF.Tau * currentFreq / SampleRate;

            float sample = 0f;
            for (var h = 0; h < nHarm; h++)
            {
                sample += voice.HarmonicAmps[h] * MathF.Sin(phases[h]);
                phases[h] += omega * (h + 1);
                if (phases[h] > MathF.Tau) phases[h] -= MathF.Tau;
            }
            sample /= harmSum;

            if (voice.Distortion > 0f)
                sample = MathF.Tanh(sample * drive);

            output[i] += sample * amp * e;
        }
    }

    private static void RenderFmNote(float[] output, int startSample, int durationSamples,
                                       float freq, float velocity, InstrumentVoice voice,
                                       float glideFromFreq, int slideSamples)
    {
        if (startSample >= output.Length) return;
        var carrierEnv = AdsrState.Create(voice.AttackSeconds, voice.DecaySeconds, voice.SustainLevel,
                                           voice.ReleaseSeconds, durationSamples);
        var modEnv = AdsrState.Create(voice.ModulatorAttackSeconds, voice.ModulatorDecaySeconds,
                                       voice.ModulatorSustain, voice.ReleaseSeconds, durationSamples);

        var amp = velocity * voice.Gain;
        var endSample = Math.Min(startSample + durationSamples + carrierEnv.ReleaseSamples + TailSamples, output.Length);

        float phaseM = 0, phaseC = 0;
        for (var i = startSample; i < endSample; i++)
        {
            var local = i - startSample;
            var carrier = carrierEnv.Evaluate(local);
            if (carrier < 1e-4f && local >= durationSamples) break;
            var modGain = modEnv.Evaluate(local);

            var currentFreq = slideSamples > 0 && local < slideSamples
                ? glideFromFreq + (freq - glideFromFreq) * ((float)local / slideSamples)
                : freq;
            var omegaCarrier = MathF.Tau * currentFreq / SampleRate;
            var omegaMod = omegaCarrier * voice.ModulatorRatio;

            var modulator = MathF.Sin(phaseM) * voice.ModulatorIndex * modGain;
            var sample = MathF.Sin(phaseC + modulator);

            output[i] += sample * amp * carrier;

            phaseM += omegaMod;
            phaseC += omegaCarrier;
            if (phaseM > MathF.Tau) phaseM -= MathF.Tau;
            if (phaseC > MathF.Tau) phaseC -= MathF.Tau;
        }
    }

    private static void RenderPulseNote(float[] output, int startSample, int durationSamples,
                                          float freq, float velocity, InstrumentVoice voice,
                                          float glideFromFreq, int slideSamples)
    {
        if (startSample >= output.Length) return;
        var env = AdsrState.Create(voice.AttackSeconds, voice.DecaySeconds, voice.SustainLevel,
                                    voice.ReleaseSeconds, durationSamples);

        var amp = velocity * voice.Gain;
        // Duty threshold maps the [0, 2π) phase to where the pulse flips sign.
        // 0.5 = perfect square wave (50% duty); the NES 25% duty cycle gives
        // the nasal/bright lead tone (Mario, Mega Man).
        var duty = MathF.Tau * Math.Clamp(voice.PulseDutyCycle, 0.01f, 0.99f);
        var endSample = Math.Min(startSample + durationSamples + env.ReleaseSamples + TailSamples, output.Length);

        float phase = 0;
        for (var i = startSample; i < endSample; i++)
        {
            var local = i - startSample;
            var e = env.Evaluate(local);
            if (e < 1e-4f && local >= durationSamples) break;

            var currentFreq = slideSamples > 0 && local < slideSamples
                ? glideFromFreq + (freq - glideFromFreq) * ((float)local / slideSamples)
                : freq;
            var omega = MathF.Tau * currentFreq / SampleRate;

            var sample = phase < duty ? 1f : -1f;
            output[i] += sample * amp * e;

            phase += omega;
            if (phase >= MathF.Tau) phase -= MathF.Tau;
        }
    }

    private static float MidiToHz(int midi) => 440f * MathF.Pow(2f, (midi - 69) / 12f);

    private readonly struct AdsrState
    {
        public readonly int AttackSamples;
        public readonly int DurationSamples;
        public readonly int ReleaseSamples;
        public readonly float SustainLevel;
        public readonly float DecayTau;
        public readonly float ReleaseTau;
        public readonly float NoteOffEnv;

        private AdsrState(int attack, int duration, int release, float sustain, float decayTau, float releaseTau, float noteOffEnv)
        {
            AttackSamples = attack;
            DurationSamples = duration;
            ReleaseSamples = release;
            SustainLevel = sustain;
            DecayTau = decayTau;
            ReleaseTau = releaseTau;
            NoteOffEnv = noteOffEnv;
        }

        public static AdsrState Create(float attackSec, float decaySec, float sustain, float releaseSec, int durationSamples)
        {
            var attack = Math.Max(1, (int)(attackSec * SampleRate));
            var decay = Math.Max(1, (int)(decaySec * SampleRate));
            var release = Math.Max(1, (int)(releaseSec * SampleRate));
            var decayTau = decay / 4.6f;
            var releaseTau = release / 4.6f;
            var decayElapsed = Math.Max(0, durationSamples - attack);
            var noteOffEnv = sustain + (1f - sustain) * MathF.Exp(-decayElapsed / decayTau);
            return new AdsrState(attack, durationSamples, release, sustain, decayTau, releaseTau, noteOffEnv);
        }

        public float Evaluate(int local)
        {
            if (local < AttackSamples)
                return (float)local / AttackSamples;
            if (local < DurationSamples)
            {
                var t = local - AttackSamples;
                return SustainLevel + (1f - SustainLevel) * MathF.Exp(-t / DecayTau);
            }
            var rt = local - DurationSamples;
            return NoteOffEnv * MathF.Exp(-rt / ReleaseTau);
        }
    }
}
