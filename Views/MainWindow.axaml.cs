using System;
using Avalonia.Controls;
using Avalonia.Input;
using hum2n.Models;
using hum2n.ViewModels;

namespace hum2n.Views;

public partial class MainWindow : Window
{
    // In-process format = no serialization, stays inside the app. Perfect for
    // dragging a model object reference between two controls.
    private static readonly DataFormat<Recording> RecordingFormat =
        DataFormat.CreateInProcessFormat<Recording>("hum2n.recording");

    public MainWindow()
    {
        InitializeComponent();
    }

    // ===== Drag source: the ⋮⋮ handle on a recording row =====
    // The handle has no other purpose (unlike the row Button which has a
    // click-to-play command), so pressing it can immediately initiate the drag
    // without competing for the pointer.

    private async void OnRecordingDragHandlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: Recording rec }) return;
        if (rec.IsRenaming) return;
        // Stop the press from bubbling up to the row Button (which would treat
        // it as a play-click on release).
        e.Handled = true;

        var item = new DataTransferItem();
        item.Set(RecordingFormat, rec);
        var transfer = new DataTransfer();
        transfer.Add(item);

        try
        {
            await DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Copy);
        }
        catch
        {
            // Drag aborted or cancelled — nothing to do.
        }
    }

    // ===== Drop target: a sequencer track =====

    private void OnTrackDragEnter(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer is not null && e.DataTransfer.Contains(RecordingFormat))
        {
            e.DragEffects = DragDropEffects.Copy;
            if (sender is Border border) border.Classes.Set("dragover", true);
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    private void OnTrackDragLeave(object? sender, DragEventArgs e)
    {
        if (sender is Border border) border.Classes.Set("dragover", false);
    }

    private void OnTrackDrop(object? sender, DragEventArgs e)
    {
        if (sender is Border border) border.Classes.Set("dragover", false);
        if (e.DataTransfer is null) return;
        var rec = e.DataTransfer.TryGetValue(RecordingFormat);
        if (rec is null) return;
        if (sender is not Control ctrl || ctrl.DataContext is not SequencerTrack track) return;
        if (DataContext is not MainWindowViewModel vm) return;
        vm.LoadRecordingIntoTrack(track, rec);
    }

    // ===== Click-to-select a note inside a track =====

    private void OnNotePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: TrackNote note })
        {
            note.IsSelected = !note.IsSelected;
            e.Handled = true;
        }
    }

    // ===== Piano-roll editor (Tab 2) =====
    //
    // Interaction model: pointer-pressed on a note body starts a vertical drag
    // (pitch); pressed on the right edge of a note starts a length drag;
    // pressed on empty grid space adds a new note. Delete key removes selected.

    private enum EditorDragMode { None, Pitch, Length, AddedNote }

    private EditorDragMode _editorDragMode = EditorDragMode.None;
    private EditableNote? _editorDragNote;
    private int _editorDragStartMidi;
    private double _editorDragStartY;
    private double _editorDragStartDuration;
    private double _editorDragStartX;

    private const double EditorDefaultNoteDuration = 0.25;

    private void OnEditorCanvasPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (sender is not Control surface) return;
        var point = e.GetPosition(surface);

        // Walk the hit list to see if a note Border was hit.
        var hit = surface.InputHitTest(point);
        EditableNote? hitNote = null;
        double xWithinNote = 0;
        if (hit is Control { DataContext: EditableNote en } ctrl)
        {
            hitNote = en;
            xWithinNote = e.GetPosition(ctrl).X;
        }

        if (hitNote is not null)
        {
            // Make the new selection authoritative (single-select on plain click).
            foreach (var n in vm.EditorNotes) n.IsSelected = false;
            hitNote.IsSelected = true;

            if (hitNote.IsOnResizeHandle(xWithinNote))
            {
                _editorDragMode = EditorDragMode.Length;
                _editorDragNote = hitNote;
                _editorDragStartDuration = hitNote.DurationSeconds;
                _editorDragStartX = point.X;
            }
            else
            {
                _editorDragMode = EditorDragMode.Pitch;
                _editorDragNote = hitNote;
                _editorDragStartMidi = hitNote.MidiNumber;
                _editorDragStartY = point.Y;
            }
        }
        else
        {
            // Empty grid: add a new note where the user clicked.
            if (vm.EditorTarget is null) return;
            var midi = EditableNote.CanvasYToMidi(point.Y);
            var startSec = EditableNote.CanvasXToSeconds(point.X);
            var note = vm.AddEditorNote(startSec, midi, EditorDefaultNoteDuration);
            foreach (var n in vm.EditorNotes) n.IsSelected = false;
            note.IsSelected = true;
            _editorDragMode = EditorDragMode.AddedNote;
            _editorDragNote = note;
            _editorDragStartX = point.X;
            _editorDragStartDuration = EditorDefaultNoteDuration;
        }
        surface.Focus();
        e.Handled = true;
    }

    private void OnEditorCanvasPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_editorDragMode == EditorDragMode.None || _editorDragNote is null) return;
        if (sender is not Control surface) return;
        var point = e.GetPosition(surface);

        switch (_editorDragMode)
        {
            case EditorDragMode.Pitch:
                {
                    var deltaY = point.Y - _editorDragStartY;
                    var semitoneDelta = (int)Math.Round(-deltaY / EditableNote.SemitoneHeight);
                    var newMidi = Math.Clamp(_editorDragStartMidi + semitoneDelta, EditableNote.PitchMin, EditableNote.PitchMax);
                    if (newMidi != _editorDragNote.MidiNumber)
                        _editorDragNote.MidiNumber = newMidi;
                    break;
                }
            case EditorDragMode.Length:
            case EditorDragMode.AddedNote:
                {
                    var deltaX = point.X - _editorDragStartX;
                    var deltaSec = deltaX / EditableNote.PixelsPerSecond;
                    var newDur = Math.Max(0.05, _editorDragStartDuration + deltaSec);
                    if (Math.Abs(newDur - _editorDragNote.DurationSeconds) > 1e-4)
                        _editorDragNote.DurationSeconds = newDur;
                    break;
                }
        }
    }

    private void OnEditorCanvasPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_editorDragMode != EditorDragMode.None && DataContext is MainWindowViewModel vm)
            vm.MarkEditorDirty();
        _editorDragMode = EditorDragMode.None;
        _editorDragNote = null;
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (e.Key == Key.Delete || e.Key == Key.Back)
        {
            vm.DeleteSelectedEditorNotesCommand.Execute(null);
            e.Handled = true;
        }
    }
}
