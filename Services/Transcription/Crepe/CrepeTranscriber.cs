using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using hum2n.Services.Transcription.BasicPitch;

namespace hum2n.Services.Transcription.Crepe;

/// <summary>
/// Google CREPE (MIT) monophonic pitch tracker. Designed for vocal pitch
/// tracking — gives one well-calibrated pitch + confidence per frame, with
/// no polyphonic ambiguity to fight. We resample to 16 kHz, run 1024-sample
/// windows through the model at 10 ms hop, decode each frame to a MIDI
/// integer with hysteresis quantization, then run-length-encode consecutive
/// same-MIDI frames into notes. No harmonic filter, no monophonic-enforcement
/// — none of it needed.
/// </summary>
public sealed class CrepeTranscriber : IDisposable
{
    public const int ModelSampleRate = 16000;
    private const int WindowSize = 1024;
    private const int HopSamples = 160;            // 10 ms at 16 kHz → 100 fps pitch readings
    private const int PitchBins = 360;
    private const int CentsPerBin = 20;
    private const float CentsOffset = 1997.3794084376191f;
    private const int BatchSize = 64;

    private const string InputName = "frames";
    private const string OutputName = "probabilities";

    public sealed record Options
    {
        /// <summary>Frame is "voiced" if the model's peak bin confidence exceeds this.</summary>
        public float ConfidenceThreshold { get; init; } = 0.5f;

        /// <summary>Drop notes shorter than this many frames. 5 = ~50 ms.</summary>
        public int MinNoteFrames { get; init; } = 5;

        /// <summary>"Sticky" band around the semitone boundary: once we commit to MIDI X,
        /// the pitch has to move beyond X +/- (0.5 + hysteresis/100) semitones before
        /// the integer flips. Resists vibrato.</summary>
        public float HysteresisCents { get; init; } = 25f;

        public int Bpm { get; init; } = 120;
        public short PulsesPerQuarterNote { get; init; } = 480;
    }

    private readonly InferenceSession _session;

    public CrepeTranscriber(string modelPath)
    {
        var sessionOptions = new SessionOptions
        {
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING,
        };
        _session = new InferenceSession(modelPath, sessionOptions);
    }

    public async Task<(string MidiPath, int NoteCount, int RawDecodedCount)> ConvertWavToMidiAsync(
        string wavPath,
        Options? options = null,
        string? outputMidiPath = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new Options();
        outputMidiPath ??= Path.ChangeExtension(wavPath, ".mid");
        var (samples, sampleRate) = WavReader.ReadMonoFloat(wavPath);
        var notes = await Task.Run(() => Transcribe(samples, sampleRate, options), cancellationToken);
        WriteMidi(outputMidiPath, notes, options);
        return (outputMidiPath, notes.Count, notes.Count);
    }

    private List<TranscribedNote> Transcribe(float[] sourceAudio, int sourceSampleRate, Options options)
    {
        var audio = AudioResampler.ResampleToTarget(sourceAudio, sourceSampleRate, ModelSampleRate);
        if (audio.Length < WindowSize) return new List<TranscribedNote>();

        // Pad with WINDOW_SIZE/2 zeros on each side so the first frame is centered at t=0.
        var padded = new float[audio.Length + WindowSize];
        Array.Copy(audio, 0, padded, WindowSize / 2, audio.Length);

        var nFrames = 1 + (padded.Length - WindowSize) / HopSamples;
        if (nFrames < 1) return new List<TranscribedNote>();

        var midiPerFrame = new int[nFrames];
        var confPerFrame = new float[nFrames];
        var voicedPerFrame = new bool[nFrames];

        // Hysteresis-quantizer state, persistent across frames.
        int? sticky = null;
        var hyst = options.HysteresisCents / 100f;

        for (var batchStart = 0; batchStart < nFrames; batchStart += BatchSize)
        {
            var thisBatch = Math.Min(BatchSize, nFrames - batchStart);
            var input = new DenseTensor<float>(new[] { thisBatch, WindowSize });
            var inputBuf = input.Buffer.Span;

            // Each frame is per-frame-normalized to mean 0 / std 1 (CREPE's expected preprocessing).
            for (var f = 0; f < thisBatch; f++)
            {
                var off = (batchStart + f) * HopSamples;
                float sum = 0;
                for (var j = 0; j < WindowSize; j++) sum += padded[off + j];
                var mean = sum / WindowSize;

                float varSum = 0;
                for (var j = 0; j < WindowSize; j++)
                {
                    var c = padded[off + j] - mean;
                    varSum += c * c;
                }
                var std = MathF.Sqrt(varSum / WindowSize);
                if (std < 1e-6f) std = 1f;

                var fBase = f * WindowSize;
                for (var j = 0; j < WindowSize; j++)
                    inputBuf[fBase + j] = (padded[off + j] - mean) / std;
            }

            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor(InputName, input),
            };
            using var outputs = _session.Run(inputs, new[] { OutputName });

            // Flatten probs for fast indexed access.
            var probsTensor = outputs[0].AsTensor<float>();
            var probs = new float[thisBatch * PitchBins];
            var pi = 0;
            foreach (var v in probsTensor)
            {
                probs[pi++] = v;
                if (pi >= probs.Length) break;
            }

            for (var f = 0; f < thisBatch; f++)
            {
                var globalF = batchStart + f;
                var fBase = f * PitchBins;

                // Peak bin + value.
                var peakBin = 0;
                var peakVal = float.MinValue;
                for (var b = 0; b < PitchBins; b++)
                {
                    var v = probs[fBase + b];
                    if (v > peakVal) { peakVal = v; peakBin = b; }
                }
                confPerFrame[globalF] = peakVal;

                if (peakVal < options.ConfidenceThreshold)
                {
                    voicedPerFrame[globalF] = false;
                    midiPerFrame[globalF] = -1;
                    sticky = null;
                    continue;
                }

                // Weighted average over a ±4-bin window around the peak gives
                // sub-bin resolution for cents.
                var loBin = Math.Max(0, peakBin - 4);
                var hiBin = Math.Min(PitchBins, peakBin + 5);
                float centsSum = 0, weightSum = 0;
                for (var b = loBin; b < hiBin; b++)
                {
                    var w = Math.Max(0f, probs[fBase + b]);
                    centsSum += w * (CentsPerBin * b + CentsOffset);
                    weightSum += w;
                }
                var cents = weightSum > 1e-9f
                    ? centsSum / weightSum
                    : CentsPerBin * peakBin + CentsOffset;
                var freq = 10f * MathF.Pow(2f, cents / 1200f);
                var midiF = 69f + 12f * MathF.Log2(freq / 440f);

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
                    voicedPerFrame[globalF] = false;
                    midiPerFrame[globalF] = -1;
                    sticky = null;
                    continue;
                }

                voicedPerFrame[globalF] = true;
                midiPerFrame[globalF] = quantized;
                sticky = quantized;
            }
        }

        // Run-length encode same-MIDI voiced runs into notes.
        var hopSeconds = (double)HopSamples / ModelSampleRate;
        var notes = new List<TranscribedNote>();
        var idx = 0;
        while (idx < nFrames)
        {
            if (!voicedPerFrame[idx]) { idx++; continue; }
            var startIdx = idx;
            var thisMidi = midiPerFrame[idx];
            float confSum = confPerFrame[idx];
            var confCount = 1;
            idx++;
            while (idx < nFrames && voicedPerFrame[idx] && midiPerFrame[idx] == thisMidi)
            {
                confSum += confPerFrame[idx];
                confCount++;
                idx++;
            }
            var runLength = idx - startIdx;
            if (runLength < options.MinNoteFrames) continue;

            var startSec = startIdx * hopSeconds;
            var endSec = idx * hopSeconds;
            var avgConf = confSum / confCount;
            var velocity = Math.Clamp(avgConf, 0.2f, 1.0f);
            notes.Add(new TranscribedNote(startSec, endSec - startSec, thisMidi, velocity));
        }

        return notes;
    }

    private static void WriteMidi(string path, List<TranscribedNote> notes, Options options)
    {
        var ppq = options.PulsesPerQuarterNote;
        var microsecondsPerQuarter = 60_000_000L / options.Bpm;
        var ticksPerSecond = ppq * 1_000_000.0 / microsecondsPerQuarter;

        var track = new TrackChunk();
        track.Events.Add(new SetTempoEvent(microsecondsPerQuarter));

        var events = new List<(long abs, MidiEvent ev)>();
        foreach (var n in notes)
        {
            var onTicks = (long)Math.Round(n.StartSeconds * ticksPerSecond);
            var offTicks = Math.Max(onTicks + 1,
                (long)Math.Round((n.StartSeconds + n.DurationSeconds) * ticksPerSecond));
            var note = (SevenBitNumber)Math.Clamp(n.MidiNumber, 0, 127);
            var velocity = (SevenBitNumber)Math.Clamp((int)MathF.Round(n.Velocity * 127f), 1, 127);
            events.Add((onTicks, new NoteOnEvent(note, velocity)));
            events.Add((offTicks, new NoteOffEvent(note, (SevenBitNumber)0)));
        }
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

    public void Dispose() => _session.Dispose();
}
