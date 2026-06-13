using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace hum2n.Services.Transcription.BasicPitch;

/// <summary>
/// Spotify Basic Pitch (Apache 2.0) audio -> MIDI transcription, run locally
/// via Microsoft.ML.OnnxRuntime. Mirrors the
/// <see cref="MonophonicTranscriber"/> public surface so the rest of the app
/// (MIDI writer, playback, UI) doesn't care which engine produced the notes.
///
/// The model takes raw audio at 22050 Hz mono in 43844-sample windows.
/// All audio preprocessing (CQT, harmonic stacking) lives inside the model
/// graph, so the C# side is just: resample -> window -> infer -> decode.
/// </summary>
public sealed class BasicPitchTranscriber : IDisposable
{
    // Constants mirror basic_pitch/constants.py
    public const int ModelSampleRate = 22050;
    private const int FftHop = 256;
    private const int AnnotationsFps = ModelSampleRate / FftHop; // 86
    private const int AudioWindowSeconds = 2;
    private const int AnnotFrames = AnnotationsFps * AudioWindowSeconds; // 172
    private const int AudioNSamples = ModelSampleRate * AudioWindowSeconds - FftHop; // 43844
    public const int NFreqBinsNotes = 88;
    private const int OverlappingFrames = 30;
    private const int OverlapSamples = OverlappingFrames * FftHop; // 7680
    private const int WindowHopSamples = AudioNSamples - OverlapSamples; // 36164
    private const int FramesKeptPerWindow = AnnotFrames - OverlappingFrames; // 142
    private const int OlapHalf = OverlappingFrames / 2; // 15

    private const string InputName = "serving_default_input_2:0";
    private const string NotesOutputName = "StatefulPartitionedCall:1";
    private const string OnsetsOutputName = "StatefulPartitionedCall:2";

    public const int MidiOffset = 21; // pitch bin 0 = A0 = MIDI 21

    public sealed record Options
    {
        // Spotify's defaults are 0.5 / 0.3 / 11 — tuned for general instrument
        // transcription. Vocal/hummed input has softer attacks and quieter
        // sustains, so we run more permissive thresholds by default.
        public float OnsetThreshold { get; init; } = 0.3f;
        public float FrameThreshold { get; init; } = 0.2f;
        public int MinNoteFrames { get; init; } = 5;        // ~58 ms at 86 fps
        public int EnergyTolerance { get; init; } = 11;
        public bool MelodiaTrick { get; init; } = true;
        public bool InferOnsets { get; init; } = true;
        public float NormalizationPeak { get; init; } = 0.9f; // peak-normalize quiet recordings
        // Pitch-outlier filter: drop notes whose pitch differs from the local
        // median of their neighbors by more than this many semitones. The model
        // is polyphonic and picks up harmonics; this strips them.
        public int MaxPitchJumpSemitones { get; init; } = 12;
        public int OutlierContextWindow { get; init; } = 3;
        // Hard pitch ceiling — set to your vocal range's top.
        public int MaxMidiPitch { get; init; } = 84; // C6
        // Auto-strip integer-harmonic overtones concurrent with a fundamental.
        public bool FilterHarmonics { get; init; } = true;
        // Enforce one note at a time (drops overlapping detections, keeping the
        // higher-energy one). Safe for hummed/sung input.
        public bool EnforceMonophonic { get; init; } = true;
        // Merge consecutive notes within this gap (in frames) whose pitches
        // differ by at most MergePitchToleranceSemitones. Catches
        // mid-articulation pitch wobble.
        public int MergeGapFrames { get; init; } = 4;          // ~46 ms
        public int MergePitchToleranceSemitones { get; init; } = 0;
        // Pitch-boost for low voices: resample to (model_rate / 2^N) but tell the
        // model it's at the model's rate. The model perceives all frequencies as
        // 2^N times higher — low fundamentals land in the model's well-trained
        // midrange — then we subtract 12*N from detected MIDI and multiply
        // detected times by 2^N to recover the real pitch / time.
        public int PitchBoostOctaves { get; init; } = 0;
        public int Bpm { get; init; } = 120;
        public short PulsesPerQuarterNote { get; init; } = 480;
    }

    private readonly InferenceSession _session;

    public BasicPitchTranscriber(string modelPath)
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
        var result = await Task.Run(() => Transcribe(samples, sampleRate, options), cancellationToken);
        WriteMidi(outputMidiPath, result.Notes, options);
        return (outputMidiPath, result.Notes.Count, result.RawDecodedCount);
    }

    private (List<TranscribedNote> Notes, int RawDecodedCount) Transcribe(float[] sourceAudio, int sourceSampleRate, Options options)
    {
        // Peak-normalize so quiet recordings don't sit below the model's
        // confidence floor. Operates on a copy to avoid mutating the caller's buffer.
        var normalized = NormalizePeak(sourceAudio, options.NormalizationPeak);

        // Pitch-boost for low voices: resample to a lower physical rate but feed
        // the same number of samples to the model, which still believes the rate
        // is ModelSampleRate. The model perceives every frequency as 2^N higher.
        // After detection we'll undo this by subtracting 12*N from pitches and
        // multiplying timestamps by 2^N.
        var boostOctaves = Math.Clamp(options.PitchBoostOctaves, 0, 3);
        var boostFactor = 1 << boostOctaves;
        var effectiveTargetRate = ModelSampleRate / boostFactor;
        var audio = AudioResampler.ResampleToTarget(normalized, sourceSampleRate, effectiveTargetRate);
        var originalLen = audio.Length;

        // Pre-pad with half the overlap so the first window's "kept" frames
        // start aligned with t=0 of the original audio.
        var padded = new float[OlapHalf * FftHop + audio.Length];
        Array.Copy(audio, 0, padded, OlapHalf * FftHop, audio.Length);

        // Walk overlapping windows, run inference, trim half the overlap from each end.
        var allNotes = new List<float[]>();   // each item is one frame's 88-bin row
        var allOnsets = new List<float[]>();
        var windowBuf = new float[AudioNSamples];

        for (var start = 0; start < padded.Length; start += WindowHopSamples)
        {
            // Build the window — zero-pad if we ran past the end.
            Array.Clear(windowBuf, 0, AudioNSamples);
            var copyCount = Math.Min(AudioNSamples, padded.Length - start);
            if (copyCount <= 0) break;
            Array.Copy(padded, start, windowBuf, 0, copyCount);

            var (notesFrame, onsetsFrame) = RunWindow(windowBuf);

            // Trim half the overlap from each side: keep frames [OlapHalf, AnnotFrames - OlapHalf).
            for (var t = OlapHalf; t < AnnotFrames - OlapHalf; t++)
            {
                var notesRow = new float[NFreqBinsNotes];
                var onsetsRow = new float[NFreqBinsNotes];
                Array.Copy(notesFrame, t * NFreqBinsNotes, notesRow, 0, NFreqBinsNotes);
                Array.Copy(onsetsFrame, t * NFreqBinsNotes, onsetsRow, 0, NFreqBinsNotes);
                allNotes.Add(notesRow);
                allOnsets.Add(onsetsRow);
            }
        }

        // Trim to the number of frames that correspond to the original audio length.
        var expectedFrames = Math.Min(
            allNotes.Count,
            (int)((double)originalLen / WindowHopSamples * FramesKeptPerWindow));
        if (expectedFrames < allNotes.Count)
        {
            allNotes = allNotes.GetRange(0, expectedFrames);
            allOnsets = allOnsets.GetRange(0, expectedFrames);
        }

        var notesMat = ToMatrix(allNotes);
        var onsetsMat = ToMatrix(allOnsets);

        // Optionally augment onsets by detecting frame-energy jumps the model missed.
        if (options.InferOnsets)
            onsetsMat = BasicPitchPostProcessor.InferOnsets(onsetsMat, notesMat);

        var rawNotes = BasicPitchPostProcessor.DecodeNotes(
            framesMatrix: notesMat,
            onsetsMatrix: onsetsMat,
            onsetThreshold: options.OnsetThreshold,
            frameThreshold: options.FrameThreshold,
            minNoteFrames: options.MinNoteFrames,
            energyTolerance: options.EnergyTolerance,
            useMelodiaTrick: options.MelodiaTrick);

        var rawDecodedCount = rawNotes.Count;

        // Order matters:
        // 1. Strip harmonics first — anchors the median in subsequent filters
        //    on real fundamentals, not on artifact-rich higher-octave detections.
        // 2. Enforce monophonic — overlap-resolve before any pitch-vote filter,
        //    so concurrent artifacts don't influence what's kept.
        // 3. Enforce the absolute pitch ceiling.
        // 4. Local-median pitch-jump outlier filter.
        // 5. Merge adjacent same-ish-pitch notes — final smoothing so one
        //    "boop" / "dah" comes through as one note even if the model
        //    decoded it as two short fragments at slightly different pitches.
        if (options.FilterHarmonics)
            rawNotes = BasicPitchPostProcessor.FilterHarmonics(rawNotes);

        if (options.EnforceMonophonic)
            rawNotes = BasicPitchPostProcessor.EnforceMonophonic(rawNotes);

        rawNotes = BasicPitchPostProcessor.FilterAbovePitch(rawNotes, options.MaxMidiPitch);

        rawNotes = BasicPitchPostProcessor.FilterPitchOutliers(
            rawNotes,
            maxDeviationSemitones: options.MaxPitchJumpSemitones,
            contextWindowEachSide: options.OutlierContextWindow);

        if (options.MergeGapFrames > 0)
            rawNotes = BasicPitchPostProcessor.MergeAdjacent(
                rawNotes,
                maxGapFrames: options.MergeGapFrames,
                maxPitchDiffSemitones: options.MergePitchToleranceSemitones);

        // Convert to seconds + the shared TranscribedNote shape, undoing the
        // pitch-boost transform: real time = model time * boostFactor;
        // real MIDI = model MIDI - 12 * octaves.
        var result = new List<TranscribedNote>(rawNotes.Count);
        var secondsPerFrame = (double)boostFactor / AnnotationsFps;
        var pitchOffset = -12 * boostOctaves;
        foreach (var note in rawNotes)
        {
            var startSec = note.StartFrame * secondsPerFrame;
            var endSec = note.EndFrame * secondsPerFrame;
            var midi = note.MidiPitch + pitchOffset;
            if (midi < 0 || midi > 127) continue;
            var velocity = Math.Clamp(note.Amplitude, 0.2f, 1.0f);
            result.Add(new TranscribedNote(startSec, endSec - startSec, midi, velocity));
        }
        return (result, rawDecodedCount);
    }

    private (float[] notes, float[] onsets) RunWindow(float[] window)
    {
        var inputTensor = new DenseTensor<float>(new[] { 1, AudioNSamples, 1 });
        for (var i = 0; i < AudioNSamples; i++) inputTensor[0, i, 0] = window[i];

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(InputName, inputTensor),
        };

        using var outputs = _session.Run(inputs, new[] { NotesOutputName, OnsetsOutputName });

        var notes = TensorToFlatArray(outputs[0].AsTensor<float>(), AnnotFrames * NFreqBinsNotes);
        var onsets = TensorToFlatArray(outputs[1].AsTensor<float>(), AnnotFrames * NFreqBinsNotes);
        return (notes, onsets);
    }

    private static float[] TensorToFlatArray(Tensor<float> tensor, int expectedLength)
    {
        var arr = new float[expectedLength];
        var i = 0;
        foreach (var v in tensor) { arr[i++] = v; if (i >= expectedLength) break; }
        return arr;
    }

    private static float[] NormalizePeak(float[] samples, float targetPeak)
    {
        float peak = 0f;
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

    private static float[,] ToMatrix(List<float[]> rows)
    {
        var matrix = new float[rows.Count, NFreqBinsNotes];
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = 0; c < NFreqBinsNotes; c++) matrix[r, c] = row[c];
        }
        return matrix;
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
