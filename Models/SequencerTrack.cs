using System;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace hum2n.Models;

/// <summary>
/// One sequencer lane. Holds an ObservableCollection of notes that the view
/// renders on a Canvas. Load a MIDI file via <see cref="LoadFromMidi"/>;
/// edit by toggling <see cref="TrackNote.IsSelected"/> and calling
/// <see cref="DeleteSelected"/>.
/// </summary>
public sealed partial class SequencerTrack : ObservableObject
{
    public string Name { get; }
    public IBrush LabelBrush { get; }
    public IBrush NoteBrush { get; }
    public IBrush NoteSelectedBrush { get; } = SolidColorBrush.Parse("#FFEB3B");

    public ObservableCollection<TrackNote> Notes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceLabel))]
    [NotifyPropertyChangedFor(nameof(HasSource))]
    private string? _sourceRecordingName;

    public string SourceLabel => SourceRecordingName ?? "drop a recording here";
    public bool HasSource => SourceRecordingName is not null;

    public SequencerTrack(string name, string labelHex, string noteHex)
    {
        Name = name;
        LabelBrush = SolidColorBrush.Parse(labelHex);
        NoteBrush = SolidColorBrush.Parse(noteHex);
    }

    public bool LoadFromMidi(string midiPath, string recordingName)
    {
        try
        {
            var midi = MidiFile.Read(midiPath);
            var tempoMap = midi.GetTempoMap();

            Notes.Clear();
            foreach (var n in midi.GetNotes())
            {
                var start = TimeConverter.ConvertTo<MetricTimeSpan>(n.Time, tempoMap);
                var len = LengthConverter.ConvertTo<MetricTimeSpan>(n.Length, n.Time, tempoMap);
                Notes.Add(new TrackNote
                {
                    MidiNumber = n.NoteNumber,
                    StartSeconds = start.TotalMicroseconds / 1_000_000.0,
                    DurationSeconds = len.TotalMicroseconds / 1_000_000.0,
                    Velocity = n.Velocity / 127f,
                });
            }
            SourceRecordingName = recordingName;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Clear()
    {
        Notes.Clear();
        SourceRecordingName = null;
    }

    public int DeleteSelected()
    {
        var removed = 0;
        for (var i = Notes.Count - 1; i >= 0; i--)
        {
            if (Notes[i].IsSelected) { Notes.RemoveAt(i); removed++; }
        }
        return removed;
    }

    public double DurationSeconds => Notes.Count == 0
        ? 0
        : Notes.Max(n => n.StartSeconds + n.DurationSeconds);
}
