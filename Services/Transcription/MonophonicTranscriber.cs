using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;

namespace hum2n.Services.Transcription;

public sealed record TranscriptionOptions
{
    public int FrameSize { get; init; } = 2048;
    public int HopSize { get; init; } = 256;
    public float YinThreshold { get; init; } = 0.20f;
    public float MinFrequency { get; init; } = 50f;    // ~G1 — covers deep chest-voice humming
    public float MaxFrequency { get; init; } = 1500f;  // ~F#6
    public int MinNoteFrames { get; init; } = 2;       // notes shorter than ~12 ms are dropped
    public float SilenceRmsThreshold { get; init; } = 0.003f;
    public float MidiHysteresisCents { get; init; } = 25f; // "sticky" zone around the semitone boundary
    public float StickyHoldSeconds { get; init; } = 0.3f; // keep MIDI sticky across silences shorter than this
    public float OnsetRmsRatio { get; init; } = 1.5f;  // split when RMS rises this much over recent average
    public int OnsetLookbackFrames { get; init; } = 5; // window for the recent-average RMS in onset detection
    public float MaxMergeGapSeconds { get; init; } = 0.01f; // only fuse same-pitch notes separated by <10 ms
    public int MinSandwichFlankFrames { get; init; } = 4; // sandwich glitch only if flanks are this sustained
    public float NormalizationPeak { get; init; } = 0.9f;
    public int PitchBoostOctaves { get; init; } = 0;   // tell YIN the audio is 2^N times its real rate; useful for low voices
    public int Bpm { get; init; } = 120;
    public short PulsesPerQuarterNote { get; init; } = 480;
}

public sealed record TranscribedNote(double StartSeconds, double DurationSeconds, int MidiNumber, float Velocity);

public sealed class MonophonicTranscriber
{
    private readonly TranscriptionOptions _options;

    public MonophonicTranscriber(TranscriptionOptions? options = null)
    {
        _options = options ?? new TranscriptionOptions();
    }

    public async Task<(string MidiPath, int NoteCount, int RawDecodedCount)> ConvertWavToMidiAsync(string wavPath, string? outputMidiPath = null)
    {
        outputMidiPath ??= Path.ChangeExtension(wavPath, ".mid");
        var (samples, sampleRate) = WavReader.ReadMonoFloat(wavPath);
        var notes = await Task.Run(() => Transcribe(samples, sampleRate));
        WriteMidi(outputMidiPath, notes);
        // YIN doesn't have a meaningful pre-filter count separate from final.
        return (outputMidiPath, notes.Count, notes.Count);
    }

    private List<TranscribedNote> Transcribe(float[] samples, int sampleRate)
    {
        var opts = _options;
        // Pitch boost: lie to YIN about the sample rate so it reports periods as
        // higher frequencies. This effectively shifts the detected pitch up by
        // 2^N octaves without resampling the audio — gives YIN a more reliable
        // working range when the source is a deep voice.
        var boostFactor = 1 << Math.Clamp(opts.PitchBoostOctaves, 0, 3);
        var effectiveSampleRate = sampleRate * boostFactor;
        var hopSeconds = (double)opts.HopSize / sampleRate;
        var minPeriod = (int)Math.Floor((double)effectiveSampleRate / opts.MaxFrequency);
        var maxPeriod = (int)Math.Ceiling((double)effectiveSampleRate / opts.MinFrequency);

        // Peak-normalize so quiet recordings don't fall under the silence gate.
        samples = NormalizePeak(samples, opts.NormalizationPeak);

        // Frame-by-frame: estimate pitch, then quantize to integer MIDI with a
        // hysteresis state machine — once we commit to MIDI X, the pitch has to
        // move beyond X +/- (0.5 + hysteresis) semitones before we'll switch to
        // a different integer. The sticky value persists across short silences
        // (consonant articulations like "bah bah bah") and only resets after a
        // longer pause that suggests a real phrase boundary.
        var frameMidi = new List<int>();
        var rms = new List<float>();
        int? sticky = null;
        var hyst = opts.MidiHysteresisCents / 100f;
        var stickyMaxSilence = Math.Max(1, (int)(opts.StickyHoldSeconds * sampleRate / opts.HopSize));
        var silenceFramesSinceVoiced = 0;
        for (var i = 0; i + opts.FrameSize <= samples.Length; i += opts.HopSize)
        {
            var span = samples.AsSpan(i, opts.FrameSize);
            float sumSq = 0;
            for (var k = 0; k < opts.FrameSize; k++) sumSq += span[k] * span[k];
            var frameRms = MathF.Sqrt(sumSq / opts.FrameSize);
            rms.Add(frameRms);

            if (frameRms < opts.SilenceRmsThreshold)
            {
                frameMidi.Add(-1);
                silenceFramesSinceVoiced++;
                if (silenceFramesSinceVoiced > stickyMaxSilence) sticky = null;
                continue;
            }

            var hz = Yin.EstimatePitch(span, effectiveSampleRate, opts.YinThreshold, minPeriod, maxPeriod);
            if (hz < opts.MinFrequency || hz > opts.MaxFrequency)
            {
                frameMidi.Add(-1);
                silenceFramesSinceVoiced++;
                if (silenceFramesSinceVoiced > stickyMaxSilence) sticky = null;
                continue;
            }

            silenceFramesSinceVoiced = 0;

            var midiF = 69f + 12f * MathF.Log2(hz / 440f);
            int quantized;
            if (sticky is null)
            {
                quantized = (int)MathF.Round(midiF);
            }
            else
            {
                var upper = sticky.Value + 0.5f + hyst;
                var lower = sticky.Value - 0.5f - hyst;
                quantized = midiF > upper || midiF < lower
                    ? (int)MathF.Round(midiF)
                    : sticky.Value;
            }

            if (quantized is < 0 or > 127)
            {
                frameMidi.Add(-1);
                sticky = null;
                continue;
            }
            frameMidi.Add(quantized);
            sticky = quantized;
        }

        // Run-length encode the raw quantized series. Each run can also be split
        // mid-way when an amplitude transient signals re-articulation of the
        // same pitch — measured by the ratio of the current frame's RMS to
        // the MINIMUM RMS in the last few frames. The min (not average) is what
        // catches speech-like articulation: a brief consonant dip ("b"/"h"/"w"
        // in "bah bah bah") pulls the min low, so the vowel attack right after
        // shows up as a large ratio even though the average was barely moved.
        var rawRuns = new List<(int Midi, int Start, int Count)>();
        var idx = 0;
        while (idx < frameMidi.Count)
        {
            if (frameMidi[idx] < 0) { idx++; continue; }

            var runStart = idx;
            var currentMidi = frameMidi[idx];
            var endIdx = idx + 1;
            while (endIdx < frameMidi.Count && frameMidi[endIdx] == currentMidi)
            {
                var lookback = Math.Min(opts.OnsetLookbackFrames, endIdx - runStart);
                if (lookback > 0)
                {
                    var minRecent = rms[endIdx - 1];
                    for (var b = endIdx - lookback; b < endIdx; b++)
                    {
                        if (rms[b] < minRecent) minRecent = rms[b];
                    }
                    if (minRecent > 0
                        && rms[endIdx] / minRecent > opts.OnsetRmsRatio
                        && rms[endIdx] > opts.SilenceRmsThreshold * 3f)
                    {
                        break; // strong recovery from a recent dip → new note
                    }
                }
                endIdx++;
            }
            rawRuns.Add((currentMidi, runStart, endIdx - runStart));
            idx = endIdx;
        }

        // Consolidate: drop a short run only if it's a clear "sandwich glitch" —
        // a 1-frame outlier flanked by two SUSTAINED same-MIDI runs. Without the
        // sustained-flank requirement we'd kill ornaments and fast melodies that
        // happen to fall into a same-different-same pattern.
        var keepFlags = new bool[rawRuns.Count];
        for (var k = 0; k < rawRuns.Count; k++)
        {
            if (rawRuns[k].Count >= opts.MinNoteFrames)
            {
                keepFlags[k] = true;
                continue;
            }
            var sandwiched = k > 0
                && k + 1 < rawRuns.Count
                && rawRuns[k - 1].Midi == rawRuns[k + 1].Midi
                && rawRuns[k - 1].Midi != rawRuns[k].Midi
                && rawRuns[k - 1].Count >= opts.MinSandwichFlankFrames
                && rawRuns[k + 1].Count >= opts.MinSandwichFlankFrames;
            keepFlags[k] = !sandwiched;
        }

        // Pass kept runs through as-is. We deliberately do NOT merge adjacent
        // same-MIDI runs here — the post-pass MergeNearbySamePitchNotes will do
        // the gap-aware merging, so genuine fast same-pitch repetition (with a
        // real silence between notes) survives instead of being collapsed.
        var keptRuns = new List<(int Midi, int Start, int Count)>();
        for (var k = 0; k < rawRuns.Count; k++)
        {
            if (keepFlags[k]) keptRuns.Add(rawRuns[k]);
        }

        var notes = new List<TranscribedNote>();
        foreach (var run in keptRuns)
        {
            var startSec = run.Start * hopSeconds;
            var endSec = (run.Start + run.Count) * hopSeconds;
            float rmsSum = 0;
            for (var k = run.Start; k < run.Start + run.Count; k++) rmsSum += rms[k];
            var velocity = Math.Clamp(rmsSum / run.Count * 8f, 0.2f, 1f);
            notes.Add(new TranscribedNote(startSec, endSec - startSec, run.Midi, velocity));
        }

        // Fuse adjacent same-pitch notes separated by a tiny unvoiced gap
        // (likely a brief YIN failure or RMS dip within one sustained note).
        return MergeNearbySamePitchNotes(notes, opts.MaxMergeGapSeconds);
    }

    private static List<TranscribedNote> MergeNearbySamePitchNotes(List<TranscribedNote> notes, float maxGapSec)
    {
        if (notes.Count < 2) return notes;
        var result = new List<TranscribedNote>(notes.Count) { notes[0] };
        for (var i = 1; i < notes.Count; i++)
        {
            var prev = result[^1];
            var curr = notes[i];
            var prevEnd = prev.StartSeconds + prev.DurationSeconds;
            var gap = curr.StartSeconds - prevEnd;
            if (prev.MidiNumber == curr.MidiNumber && gap >= 0 && gap <= maxGapSec)
            {
                var mergedEnd = curr.StartSeconds + curr.DurationSeconds;
                result[^1] = prev with
                {
                    DurationSeconds = mergedEnd - prev.StartSeconds,
                    Velocity = (prev.Velocity + curr.Velocity) * 0.5f,
                };
            }
            else
            {
                result.Add(curr);
            }
        }
        return result;
    }

    private static float[] NormalizePeak(float[] samples, float targetPeak)
    {
        float peak = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }
        if (peak < 1e-6f || peak >= targetPeak) return samples;
        var gain = targetPeak / peak;
        var output = new float[samples.Length];
        for (var i = 0; i < samples.Length; i++) output[i] = samples[i] * gain;
        return output;
    }

    private void WriteMidi(string path, List<TranscribedNote> notes)
    {
        var ppq = _options.PulsesPerQuarterNote;
        var microsecondsPerQuarter = 60_000_000L / _options.Bpm;
        var ticksPerSecond = ppq * 1_000_000.0 / microsecondsPerQuarter;

        var track = new TrackChunk();
        track.Events.Add(new SetTempoEvent(microsecondsPerQuarter));

        // Build absolute-tick event list, sort, then convert to delta-time.
        var events = new List<(long abs, MidiEvent ev)>();
        foreach (var n in notes)
        {
            var onTicks = (long)Math.Round(n.StartSeconds * ticksPerSecond);
            var offTicks = Math.Max(onTicks + 1, (long)Math.Round((n.StartSeconds + n.DurationSeconds) * ticksPerSecond));
            var note = (SevenBitNumber)Math.Clamp(n.MidiNumber, 0, 127);
            var velocity = (SevenBitNumber)Math.Clamp((int)MathF.Round(n.Velocity * 127f), 1, 127);
            events.Add((onTicks, new NoteOnEvent(note, velocity)));
            events.Add((offTicks, new NoteOffEvent(note, (SevenBitNumber)0)));
        }
        // Stable order: ticks asc, NoteOff before NoteOn at the same tick to avoid retrigger glitches.
        events.Sort((a, b) =>
        {
            var c = a.abs.CompareTo(b.abs);
            if (c != 0) return c;
            var aOff = a.ev is NoteOffEvent ? 0 : 1;
            var bOff = b.ev is NoteOffEvent ? 0 : 1;
            return aOff.CompareTo(bOff);
        });

        long prev = 0;
        foreach (var (abs, ev) in events)
        {
            ev.DeltaTime = abs - prev;
            track.Events.Add(ev);
            prev = abs;
        }

        var midiFile = new MidiFile(track)
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(ppq),
        };
        midiFile.Write(path, overwriteFile: true);
    }

}
