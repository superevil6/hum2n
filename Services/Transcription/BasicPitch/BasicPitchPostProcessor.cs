using System;
using System.Collections.Generic;

namespace hum2n.Services.Transcription.BasicPitch;

/// <summary>
/// Port of basic_pitch/note_creation.py — turns the model's frame and onset
/// posterior matrices into discrete note events. The matrices have shape
/// (n_frames, 88), one column per piano key (MIDI 21..108).
/// </summary>
internal static class BasicPitchPostProcessor
{
    private const int NBins = BasicPitchTranscriber.NFreqBinsNotes;
    private const int MaxFreqIdx = NBins - 1;
    private const int MidiOffset = BasicPitchTranscriber.MidiOffset;

    internal readonly record struct DecodedNote(int StartFrame, int EndFrame, int MidiPitch, float Amplitude);

    /// <summary>
    /// Adds "inferred" onsets to the model's predicted onset matrix by looking
    /// for sharp positive jumps in the frame posterior. The inferred onset
    /// matrix is rescaled to match the predicted onset matrix's max, then
    /// element-wise-maxed with it.
    /// </summary>
    public static float[,] InferOnsets(float[,] onsets, float[,] frames, int nDiff = 2)
    {
        var nFrames = frames.GetLength(0);
        if (nFrames == 0) return onsets;

        var frameDiff = new float[nFrames, NBins];

        // Initialize frameDiff to +infinity so we can take an element-wise min.
        for (var t = 0; t < nFrames; t++)
            for (var p = 0; p < NBins; p++)
                frameDiff[t, p] = float.PositiveInfinity;

        for (var n = 1; n <= nDiff; n++)
        {
            for (var t = n; t < nFrames; t++)
            {
                for (var p = 0; p < NBins; p++)
                {
                    var diff = frames[t, p] - frames[t - n, p];
                    if (diff < frameDiff[t, p]) frameDiff[t, p] = diff;
                }
            }
        }

        // Clamp negative values to 0; zero out the first nDiff rows.
        float maxFrameDiff = 0f;
        for (var t = 0; t < nFrames; t++)
        {
            for (var p = 0; p < NBins; p++)
            {
                if (t < nDiff || float.IsInfinity(frameDiff[t, p]) || frameDiff[t, p] < 0f)
                    frameDiff[t, p] = 0f;
                if (frameDiff[t, p] > maxFrameDiff) maxFrameDiff = frameDiff[t, p];
            }
        }

        float maxOnsets = 0f;
        for (var t = 0; t < nFrames; t++)
            for (var p = 0; p < NBins; p++)
                if (onsets[t, p] > maxOnsets) maxOnsets = onsets[t, p];

        // Rescale frame-diff onsets to have the same max as predicted onsets,
        // then take element-wise max.
        var scale = maxFrameDiff > 0f ? maxOnsets / maxFrameDiff : 0f;
        var combined = new float[nFrames, NBins];
        for (var t = 0; t < nFrames; t++)
        {
            for (var p = 0; p < NBins; p++)
            {
                var scaled = frameDiff[t, p] * scale;
                combined[t, p] = onsets[t, p] >= scaled ? onsets[t, p] : scaled;
            }
        }
        return combined;
    }

    /// <summary>
    /// Decode the frame + onset posteriors into note events. Mirrors
    /// output_to_notes_polyphonic in note_creation.py. We don't pass min/max
    /// frequency constraints — those can be applied at the UI layer.
    /// </summary>
    public static List<DecodedNote> DecodeNotes(
        float[,] framesMatrix,
        float[,] onsetsMatrix,
        float onsetThreshold,
        float frameThreshold,
        int minNoteFrames,
        int energyTolerance,
        bool useMelodiaTrick)
    {
        var nFrames = framesMatrix.GetLength(0);
        var noteEvents = new List<DecodedNote>();
        if (nFrames < 2) return noteEvents;

        // Local maxima of the onset matrix along the time axis (scipy.signal.argrelmax),
        // then threshold. Iterate in reverse time order so we get a deterministic ordering.
        var peakOnsets = new List<(int t, int p)>();
        for (var t = 1; t < nFrames - 1; t++)
        {
            for (var p = 0; p < NBins; p++)
            {
                var v = onsetsMatrix[t, p];
                if (v > onsetsMatrix[t - 1, p] && v > onsetsMatrix[t + 1, p] && v >= onsetThreshold)
                    peakOnsets.Add((t, p));
            }
        }
        peakOnsets.Reverse();

        // Working copy of the frame matrix; decoded notes consume "energy" from it.
        var remainingEnergy = (float[,])framesMatrix.Clone();

        foreach (var (onsetT, freqIdx) in peakOnsets)
        {
            if (onsetT >= nFrames - 1) continue;

            // Walk forward until the frame posterior at this pitch has been below
            // frameThreshold for energyTolerance frames in a row.
            var i = onsetT + 1;
            var k = 0;
            while (i < nFrames - 1 && k < energyTolerance)
            {
                if (remainingEnergy[i, freqIdx] < frameThreshold) k++;
                else k = 0;
                i++;
            }
            i -= k; // step back to the last above-threshold frame

            if (i - onsetT <= minNoteFrames) continue;

            ConsumeEnergy(remainingEnergy, onsetT, i, freqIdx);

            float amp = 0f;
            for (var j = onsetT; j < i; j++) amp += framesMatrix[j, freqIdx];
            amp /= Math.Max(1, i - onsetT);

            noteEvents.Add(new DecodedNote(onsetT, i, freqIdx + MidiOffset, amp));
        }

        if (!useMelodiaTrick) return noteEvents;

        // Melodia trick: find the strongest remaining energy peak (in any pitch
        // bin, any frame), then trace forward and backward from there as a new
        // note. Repeat until the strongest peak is below the frame threshold.
        while (true)
        {
            var (maxT, maxP, maxV) = ArgMax2D(remainingEnergy);
            if (maxV <= frameThreshold) break;
            remainingEnergy[maxT, maxP] = 0f;

            // Forward
            var i = maxT + 1;
            var k = 0;
            while (i < nFrames - 1 && k < energyTolerance)
            {
                if (remainingEnergy[i, maxP] < frameThreshold) k++;
                else k = 0;
                ConsumeEnergyAt(remainingEnergy, i, maxP);
                i++;
            }
            var iEnd = i - 1 - k;

            // Backward
            i = maxT - 1;
            k = 0;
            while (i > 0 && k < energyTolerance)
            {
                if (remainingEnergy[i, maxP] < frameThreshold) k++;
                else k = 0;
                ConsumeEnergyAt(remainingEnergy, i, maxP);
                i--;
            }
            var iStart = i + 1 + k;

            if (iStart < 0) iStart = 0;
            if (iEnd >= nFrames) iEnd = nFrames - 1;
            if (iEnd - iStart <= minNoteFrames) continue;

            float amp = 0f;
            for (var j = iStart; j < iEnd; j++) amp += framesMatrix[j, maxP];
            amp /= Math.Max(1, iEnd - iStart);

            noteEvents.Add(new DecodedNote(iStart, iEnd, maxP + MidiOffset, amp));
        }

        return noteEvents;
    }

    /// <summary>
    /// Drop notes that look like integer harmonics of a concurrent lower note.
    /// The fundamental at f produces overtones at 2f (+12 semitones), 3f
    /// (+19), 4f (+24), 5f (+28), 6f (+31). When the polyphonic decoder picks
    /// up the fundamental AND one of those overtones at the same time, we
    /// drop the overtone. Doesn't anchor on note density, so it isn't fooled
    /// when the model emits more harmonic-overtone detections than real
    /// fundamental detections — what matters is that the lower note exists
    /// concurrently.
    /// </summary>
    public static List<DecodedNote> FilterHarmonics(List<DecodedNote> notes, int minOverlapFrames = 2)
    {
        if (notes.Count <= 1) return notes;
        ReadOnlySpan<int> harmonicOffsets = stackalloc int[] { 12, 19, 24, 28, 31 };

        var keep = new bool[notes.Count];
        for (var i = 0; i < notes.Count; i++) keep[i] = true;

        for (var i = 0; i < notes.Count; i++)
        {
            if (!keep[i]) continue;
            for (var j = 0; j < notes.Count; j++)
            {
                if (i == j || !keep[j]) continue;
                var diff = notes[j].MidiPitch - notes[i].MidiPitch;

                var isHarmonic = false;
                foreach (var off in harmonicOffsets) if (diff == off) { isHarmonic = true; break; }
                if (!isHarmonic) continue;

                // notes[j] sits at a harmonic interval above notes[i].
                // If they overlap in time, j is suspicious.
                var overlapStart = Math.Max(notes[i].StartFrame, notes[j].StartFrame);
                var overlapEnd = Math.Min(notes[i].EndFrame, notes[j].EndFrame);
                if (overlapEnd - overlapStart >= minOverlapFrames)
                    keep[j] = false; // drop the suspected harmonic
            }
        }

        var result = new List<DecodedNote>(notes.Count);
        for (var i = 0; i < notes.Count; i++) if (keep[i]) result.Add(notes[i]);
        return result;
    }

    /// <summary>
    /// Collapse overlapping concurrent detections into a monophonic stream.
    /// A *small* overlap between two different-pitch notes is treated as a
    /// melodic transition — the later note's start is trimmed to where the
    /// earlier one ends, and both survive. A *large* overlap (>=
    /// <paramref name="overlapDropRatio"/> of the shorter note's duration)
    /// is treated as a concurrent artifact — the lower-energy note is dropped.
    /// </summary>
    public static List<DecodedNote> EnforceMonophonic(
        List<DecodedNote> notes, float overlapDropRatio = 0.4f)
    {
        if (notes.Count <= 1) return notes;
        notes.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        var result = new List<DecodedNote>(notes.Count);

        foreach (var note in notes)
        {
            if (result.Count == 0) { result.Add(note); continue; }
            var last = result[^1];
            var overlapStart = Math.Max(last.StartFrame, note.StartFrame);
            var overlapEnd = Math.Min(last.EndFrame, note.EndFrame);
            var overlap = overlapEnd - overlapStart;

            if (overlap <= 0)
            {
                result.Add(note);
                continue;
            }

            if (last.MidiPitch == note.MidiPitch)
            {
                // Same pitch overlapping — extend the running note.
                result[^1] = new DecodedNote(
                    last.StartFrame,
                    Math.Max(last.EndFrame, note.EndFrame),
                    last.MidiPitch,
                    (last.Amplitude + note.Amplitude) * 0.5f);
                continue;
            }

            var shorterDur = Math.Max(1, Math.Min(
                last.EndFrame - last.StartFrame,
                note.EndFrame - note.StartFrame));
            var overlapRatio = (float)overlap / shorterDur;

            if (overlapRatio < overlapDropRatio)
            {
                // Small overlap — looks like a melodic transition tail. Keep
                // the earlier note as-is; trim the later note's start to
                // where the earlier ended, so both survive.
                var trimmedStart = last.EndFrame;
                var trimmedDuration = note.EndFrame - trimmedStart;
                if (trimmedDuration >= 2)
                {
                    result.Add(new DecodedNote(trimmedStart, note.EndFrame, note.MidiPitch, note.Amplitude));
                }
                continue;
            }

            // Significant overlap — concurrent artifact. Keep higher-energy.
            var lastEnergy = last.Amplitude * (last.EndFrame - last.StartFrame);
            var noteEnergy = note.Amplitude * (note.EndFrame - note.StartFrame);
            if (noteEnergy > lastEnergy) result[^1] = note;
            // else: keep last, drop note
        }
        return result;
    }

    /// <summary>
    /// Merge consecutive notes whose time gap is &lt;= <paramref name="maxGapFrames"/>
    /// and whose pitch differs by &lt;= <paramref name="maxPitchDiffSemitones"/>. Catches
    /// mid-articulation pitch wobble that produces two short adjacent notes
    /// inside what should be one "boop". The merged note inherits the pitch
    /// of whichever input had more amp*duration energy.
    /// </summary>
    public static List<DecodedNote> MergeAdjacent(
        List<DecodedNote> notes, int maxGapFrames, int maxPitchDiffSemitones)
    {
        if (notes.Count < 2) return notes;
        notes.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));
        var result = new List<DecodedNote>(notes.Count) { notes[0] };

        for (var i = 1; i < notes.Count; i++)
        {
            var prev = result[^1];
            var curr = notes[i];
            var gap = curr.StartFrame - prev.EndFrame;
            var pitchDiff = Math.Abs(prev.MidiPitch - curr.MidiPitch);

            if (gap >= 0 && gap <= maxGapFrames && pitchDiff <= maxPitchDiffSemitones)
            {
                var prevEnergy = prev.Amplitude * (prev.EndFrame - prev.StartFrame);
                var currEnergy = curr.Amplitude * (curr.EndFrame - curr.StartFrame);
                var dominantPitch = prevEnergy >= currEnergy ? prev.MidiPitch : curr.MidiPitch;
                result[^1] = new DecodedNote(
                    prev.StartFrame,
                    curr.EndFrame,
                    dominantPitch,
                    (prev.Amplitude + curr.Amplitude) * 0.5f);
            }
            else
            {
                result.Add(curr);
            }
        }
        return result;
    }

    /// <summary>
    /// Hard cap: drop any note whose pitch exceeds the supplied MIDI value.
    /// Set generously to disable.
    /// </summary>
    public static List<DecodedNote> FilterAbovePitch(List<DecodedNote> notes, int maxMidiPitch)
    {
        if (maxMidiPitch >= 127) return notes;
        var result = new List<DecodedNote>(notes.Count);
        foreach (var n in notes) if (n.MidiPitch <= maxMidiPitch) result.Add(n);
        return result;
    }

    /// <summary>
    /// Drop notes whose pitch differs from the median pitch of their time-adjacent
    /// neighbors by more than <paramref name="maxDeviationSemitones"/>. This is a
    /// monophonic-melody recovery step — Basic Pitch is polyphonic and frequently
    /// picks up harmonics or noise as extra "high" notes; this filter strips them
    /// without dropping legitimate melodic intervals (up to one octave by default).
    /// Using a local-median context means a cluster of outliers can't elect itself
    /// as the new "true" pitch and exclude the real melody.
    /// </summary>
    public static List<DecodedNote> FilterPitchOutliers(
        List<DecodedNote> notes,
        int maxDeviationSemitones,
        int contextWindowEachSide)
    {
        if (notes.Count <= 2 || maxDeviationSemitones >= 127) return notes;

        notes.Sort((a, b) => a.StartFrame.CompareTo(b.StartFrame));

        var pitchBuffer = new List<int>(contextWindowEachSide * 2);
        var result = new List<DecodedNote>(notes.Count);
        for (var i = 0; i < notes.Count; i++)
        {
            pitchBuffer.Clear();
            var lo = Math.Max(0, i - contextWindowEachSide);
            var hi = Math.Min(notes.Count - 1, i + contextWindowEachSide);
            for (var j = lo; j <= hi; j++)
            {
                if (j != i) pitchBuffer.Add(notes[j].MidiPitch);
            }
            if (pitchBuffer.Count == 0)
            {
                result.Add(notes[i]);
                continue;
            }
            pitchBuffer.Sort();
            var medianPitch = pitchBuffer[pitchBuffer.Count / 2];

            if (Math.Abs(notes[i].MidiPitch - medianPitch) <= maxDeviationSemitones)
                result.Add(notes[i]);
            // else: outlier — drop
        }
        return result;
    }

    private static void ConsumeEnergy(float[,] energy, int startFrame, int endFrame, int freqIdx)
    {
        for (var t = startFrame; t < endFrame; t++) ConsumeEnergyAt(energy, t, freqIdx);
    }

    private static void ConsumeEnergyAt(float[,] energy, int t, int freqIdx)
    {
        energy[t, freqIdx] = 0f;
        if (freqIdx < MaxFreqIdx) energy[t, freqIdx + 1] = 0f;
        if (freqIdx > 0) energy[t, freqIdx - 1] = 0f;
    }

    private static (int t, int p, float v) ArgMax2D(float[,] m)
    {
        var nFrames = m.GetLength(0);
        var nPitches = m.GetLength(1);
        var best = float.NegativeInfinity;
        int bestT = 0, bestP = 0;
        for (var t = 0; t < nFrames; t++)
        {
            for (var p = 0; p < nPitches; p++)
            {
                if (m[t, p] > best)
                {
                    best = m[t, p];
                    bestT = t;
                    bestP = p;
                }
            }
        }
        return (bestT, bestP, best);
    }
}
