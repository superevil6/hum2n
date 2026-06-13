using System;
using CommunityToolkit.Mvvm.ComponentModel;

namespace hum2n.Models;

/// <summary>
/// A single note inside a <see cref="SequencerTrack"/>. Owns its own display
/// geometry (X = startSec * px/sec, Y mapped from MIDI pitch into the fixed
/// pitch window). The geometry properties exist so the Canvas item-template
/// can data-bind directly without converters.
/// </summary>
public sealed partial class TrackNote : ObservableObject
{
    public const double PixelsPerSecond = 60;
    public const double TrackHeight = 80;
    public const int PitchMin = 36; // C2
    public const int PitchMax = 84; // C6
    private const double PitchRange = PitchMax - PitchMin;
    private const double VerticalMargin = 4;
    private const double UsableHeight = TrackHeight - 2 * VerticalMargin;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayY))]
    private int _midiNumber;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayX))]
    private double _startSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayWidth))]
    private double _durationSeconds;

    [ObservableProperty]
    private float _velocity;

    [ObservableProperty]
    private bool _isSelected;

    public double DisplayX => StartSeconds * PixelsPerSecond;

    public double DisplayY
    {
        get
        {
            var clamped = Math.Clamp(MidiNumber, PitchMin, PitchMax);
            return VerticalMargin + (PitchMax - clamped) * (UsableHeight / PitchRange);
        }
    }

    public double DisplayWidth => Math.Max(3, DurationSeconds * PixelsPerSecond);
    public const double DisplayHeight = 5;
}
