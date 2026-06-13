using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace hum2n.Models;

/// <summary>
/// A note inside the piano-roll editor. Larger display scale than
/// <see cref="TrackNote"/> (which has to fit in a thin sequencer lane), so
/// individual notes are clickable and drag-friendly. Pitch axis covers C1..C7
/// at 12 px per semitone.
/// </summary>
public sealed partial class EditableNote : ObservableObject
{
    public const double PixelsPerSecond = 80;
    public const double SemitoneHeight = 12;
    public const int PitchMin = 24; // C1
    public const int PitchMax = 96; // C7
    public const int PitchRange = PitchMax - PitchMin + 1;
    public const double GridWidth = SemitoneHeight * PitchRange; // 876 px
    public const double NoteVerticalPadding = 1;
    public const double ResizeHandleWidth = 6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayY))]
    [NotifyPropertyChangedFor(nameof(PitchLabel))]
    private int _midiNumber;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayX))]
    private double _startSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayWidth))]
    private double _durationSeconds;

    [ObservableProperty]
    private float _velocity = 0.8f;

    [ObservableProperty]
    private bool _isSelected;

    public double DisplayX => StartSeconds * PixelsPerSecond;
    public double DisplayY => (PitchMax - Math.Clamp(MidiNumber, PitchMin, PitchMax)) * SemitoneHeight;
    public double DisplayWidth => Math.Max(8, DurationSeconds * PixelsPerSecond);
    public const double DisplayHeight = SemitoneHeight - 2 * NoteVerticalPadding;

    public string PitchLabel => MidiToName(MidiNumber);

    private static readonly string[] NoteNames = ["C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B"];
    private static string MidiToName(int midi)
    {
        var octave = midi / 12 - 1;
        var name = NoteNames[((midi % 12) + 12) % 12];
        return $"{name}{octave}";
    }

    /// <summary>Hit-test: is the pointer-relative-X inside the right-edge resize area?</summary>
    public bool IsOnResizeHandle(double xWithinNote) =>
        xWithinNote >= DisplayWidth - ResizeHandleWidth;

    /// <summary>Convert a Canvas Y to a MIDI integer (clamped to the editor range).</summary>
    public static int CanvasYToMidi(double y) =>
        Math.Clamp((int)Math.Round(PitchMax - y / SemitoneHeight), PitchMin, PitchMax);

    /// <summary>Convert a Canvas X to seconds.</summary>
    public static double CanvasXToSeconds(double x) =>
        Math.Max(0, x / PixelsPerSecond);
}
