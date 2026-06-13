using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using hum2n.Models;
using hum2n.Services;
using hum2n.Services.Transcription;
using hum2n.Services.Transcription.BasicPitch;
using hum2n.Services.Transcription.Crepe;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;

namespace hum2n.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly RecordingService _recordingService;
    private readonly PlaybackService _playbackService;
    private readonly DispatcherTimer _elapsedTimer;
    private DateTime _recordingStartedAt;
    private Recording? _currentlyPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonLabel))]
    private bool _isRecording;

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private TimeSpan _elapsed;

    public ObservableCollection<Recording> Recordings { get; } = new();

    public ObservableCollection<SequencerTrack> SequencerTracks { get; } = new()
    {
        new SequencerTrack("Track 1", labelHex: "#42A5F5", noteHex: "#90CAF9"),
        new SequencerTrack("Track 2", labelHex: "#66BB6A", noteHex: "#A5D6A7"),
        new SequencerTrack("Track 3", labelHex: "#FFA726", noteHex: "#FFCC80"),
        new SequencerTrack("Track 4", labelHex: "#AB47BC", noteHex: "#CE93D8"),
    };

    [ObservableProperty]
    private bool _isSequencerPlaying;

    // ---- Editor (tab 2) ----
    public ObservableCollection<EditableNote> EditorNotes { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditorTargetLabel))]
    [NotifyPropertyChangedFor(nameof(HasEditorTarget))]
    private Recording? _editorTarget;

    [ObservableProperty]
    private bool _editorHasUnsavedChanges;

    [ObservableProperty]
    private bool _isEditorPlaying;

    private const string EditorPlaybackIdentifier = "::editor::";

    public bool HasEditorTarget => EditorTarget is not null;
    public string EditorTargetLabel => EditorTarget?.DisplayName ?? "(pick a recording above)";

    public IReadOnlyList<Recording> RecordingsWithMidi =>
        Recordings.Where(r => r.HasMidi && r.IsValid).ToList();

    partial void OnEditorTargetChanged(Recording? value)
    {
        EditorNotes.Clear();
        EditorHasUnsavedChanges = false;
        if (value is null) return;
        LoadEditorNotesFromMidi(value.MidiPath);
    }

    private void LoadEditorNotesFromMidi(string midiPath)
    {
        try
        {
            var midi = MidiFile.Read(midiPath);
            var tempoMap = midi.GetTempoMap();
            foreach (var n in midi.GetNotes())
            {
                var start = TimeConverter.ConvertTo<MetricTimeSpan>(n.Time, tempoMap);
                var len = LengthConverter.ConvertTo<MetricTimeSpan>(n.Length, n.Time, tempoMap);
                EditorNotes.Add(new EditableNote
                {
                    MidiNumber = n.NoteNumber,
                    StartSeconds = start.TotalMicroseconds / 1_000_000.0,
                    DurationSeconds = len.TotalMicroseconds / 1_000_000.0,
                    Velocity = n.Velocity / 127f,
                });
            }
        }
        catch (Exception ex)
        {
            CrashLogger.Log("LoadEditorNotes", ex, extra: midiPath);
            StatusText = $"Couldn't load MIDI for editing: {ex.Message}";
        }
    }

    public IReadOnlyList<InstrumentVoice> AvailableInstruments => Instruments.All;

    [ObservableProperty]
    private InstrumentVoice _selectedInstrument = Instruments.Piano;

    [ObservableProperty]
    private bool _lowVoiceBoost;

    [ObservableProperty]
    private bool _glide;

    [ObservableProperty]
    private bool _useNeuralTranscription = true;

    [ObservableProperty]
    private double _onsetThreshold = 0.2;

    [ObservableProperty]
    private double _frameThreshold = 0.16;

    [ObservableProperty]
    private double _minNoteFrames = 4;

    [ObservableProperty]
    private double _maxPitchJump = 7;

    [ObservableProperty]
    private double _maxPitch = 84;

    private BasicPitchTranscriber? _basicPitch;
    private CrepeTranscriber? _crepe;

    public string ButtonLabel => IsRecording ? "Stop" : "Record";

    private static string RecordingsDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Recordings");

    public MainWindowViewModel() : this(new RecordingService(), new PlaybackService()) { }

    public MainWindowViewModel(RecordingService recordingService, PlaybackService playbackService)
    {
        _recordingService = recordingService;
        _playbackService = playbackService;
        _playbackService.PlaybackEnded += (_, path) =>
            Dispatcher.UIThread.Post(() => OnPlaybackEnded(path));

        _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _elapsedTimer.Tick += (_, _) => Elapsed = DateTime.UtcNow - _recordingStartedAt;

        LoadExistingRecordings();
    }

    private void LoadExistingRecordings()
    {
        if (!Directory.Exists(RecordingsDirectory)) return;
        var files = new DirectoryInfo(RecordingsDirectory)
            .EnumerateFiles("*.wav")
            .OrderByDescending(f => f.LastWriteTime);
        foreach (var f in files)
            Recordings.Add(new Recording(f.FullName));
    }

    [RelayCommand]
    private async Task ToggleRecordAsync()
    {
        if (!IsRecording)
        {
            // Stop any in-progress playback before recording.
            if (_currentlyPlaying is not null)
            {
                _playbackService.Stop();
                _currentlyPlaying.IsPlaying = false;
                _currentlyPlaying.IsMidiPlaying = false;
                _currentlyPlaying = null;
            }

            try
            {
                var path = Path.Combine(
                    RecordingsDirectory,
                    $"hum2n_{DateTime.Now:yyyyMMdd_HHmmss}.wav");
                _recordingService.Start(path);
                _recordingStartedAt = DateTime.UtcNow;
                Elapsed = TimeSpan.Zero;
                IsRecording = true;
                StatusText = "Recording…";
                _elapsedTimer.Start();
            }
            catch (Exception ex)
            {
                StatusText = $"Error: {ex.Message}";
            }
        }
        else
        {
            _elapsedTimer.Stop();
            IsRecording = false;
            StatusText = "Saving…";
            try
            {
                var saved = await _recordingService.StopAsync();
                if (saved is not null && File.Exists(saved))
                {
                    Recordings.Insert(0, new Recording(saved));
                    StatusText = $"Saved {Path.GetFileName(saved)}";
                }
                else
                {
                    StatusText = "Stopped";
                }
            }
            catch (Exception ex)
            {
                StatusText = $"Error: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void PlayRecording(Recording? recording)
    {
        if (recording is null) return;

        if (!recording.IsValid)
        {
            StatusText = $"Skipped (malformed WAV: {recording.InvalidReason})";
            return;
        }

        // Toggle: clicking the row that's currently playing (either mode) stops playback.
        if (_currentlyPlaying == recording && (recording.IsPlaying || recording.IsMidiPlaying))
        {
            _playbackService.Stop();
            recording.IsPlaying = false;
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = "Stopped";
            return;
        }

        // Switching to a new clip while another is playing.
        if (_currentlyPlaying is not null)
        {
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying.IsMidiPlaying = false;
        }

        try
        {
            _playbackService.Play(recording.Path);
            recording.IsPlaying = true;
            _currentlyPlaying = recording;
            StatusText = $"Playing {recording.FileName}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("PlayRecording", ex, extra: recording.Path);
            recording.IsPlaying = false;
            _currentlyPlaying = null;
            StatusText = $"Error: {ex.Message}";
        }
    }

    private void OnPlaybackEnded(string path)
    {
        if (path == SequencerPlaybackIdentifier)
        {
            IsSequencerPlaying = false;
            StatusText = "Ready";
            return;
        }
        if (path == EditorPlaybackIdentifier)
        {
            IsEditorPlaying = false;
            StatusText = "Ready";
            return;
        }
        if (_currentlyPlaying is null) return;
        if (_currentlyPlaying.Path == path)
        {
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying = null;
            StatusText = "Ready";
        }
        else if (_currentlyPlaying.MidiPath == path)
        {
            _currentlyPlaying.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = "Ready";
        }
    }

    [RelayCommand]
    private async Task MidiActionAsync(Recording? recording)
    {
        if (recording is null || !recording.IsValid || recording.IsConverting) return;

        if (!recording.HasMidi)
        {
            await ConvertAsync(recording);
            return;
        }

        // Already has MIDI: toggle MIDI playback.
        if (recording.IsMidiPlaying)
        {
            _playbackService.Stop();
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = "Stopped";
            return;
        }

        // Stop anything else first.
        if (_currentlyPlaying is not null)
        {
            _playbackService.Stop();
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        try
        {
            var voice = SelectedInstrument;
            var portamentoSeconds = Glide ? 0.06f : 0f;
            StatusText = $"Synthesizing MIDI ({voice.Name})…";
            var synth = new MidiSynthesizer();
            var samples = await Task.Run(() => synth.Render(recording.MidiPath, voice, portamentoSeconds));
            if (samples.Length == 0)
            {
                StatusText = "MIDI has no notes to play";
                return;
            }
            _playbackService.PlayBuffer(samples, MidiSynthesizer.SampleRate, recording.MidiPath);
            recording.IsMidiPlaying = true;
            _currentlyPlaying = recording;
            StatusText = $"Playing MIDI on {voice.Name}: {Path.GetFileName(recording.MidiPath)}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("PlayMidi", ex, extra: recording.MidiPath);
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = $"MIDI playback error: {ex.Message}";
        }
    }

    private async Task ConvertAsync(Recording recording)
    {
        recording.IsConverting = true;
        var engineName = UseNeuralTranscription ? "Basic Pitch" : "YIN";
        StatusText = $"Transcribing {recording.FileName} ({engineName})…";
        try
        {
            string midiPath;
            int noteCount;
            int rawCount;
            if (UseNeuralTranscription)
            {
                _basicPitch ??= new BasicPitchTranscriber(GetBasicPitchModelPath());
                var bpOptions = new BasicPitchTranscriber.Options
                {
                    OnsetThreshold = (float)OnsetThreshold,
                    FrameThreshold = (float)FrameThreshold,
                    MinNoteFrames = Math.Max(1, (int)Math.Round(MinNoteFrames)),
                    MaxPitchJumpSemitones = Math.Max(1, (int)Math.Round(MaxPitchJump)),
                    MaxMidiPitch = Math.Clamp((int)Math.Round(MaxPitch), 24, 127),
                    PitchBoostOctaves = LowVoiceBoost ? 1 : 0,
                };
                (midiPath, noteCount, rawCount) = await _basicPitch.ConvertWavToMidiAsync(recording.Path, bpOptions);
            }
            else
            {
                var opts = new TranscriptionOptions
                {
                    PitchBoostOctaves = LowVoiceBoost ? 1 : 0,
                };
                var transcriber = new MonophonicTranscriber(opts);
                (midiPath, noteCount, rawCount) = await transcriber.ConvertWavToMidiAsync(recording.Path);
            }
            recording.HasMidi = true;
            // Show pre-filter (raw) vs post-filter count so it's clear whether
            // the model didn't detect notes (low rawCount) vs filters threw
            // them away (rawCount >> noteCount).
            var dropped = rawCount - noteCount;
            var diagnosticSuffix = UseNeuralTranscription && dropped > 0
                ? $" ({rawCount} decoded, {dropped} filtered out)"
                : "";
            StatusText = $"Wrote {noteCount} notes to {Path.GetFileName(midiPath)}{diagnosticSuffix}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("ConvertToMidi", ex, extra: recording.Path);
            StatusText = $"MIDI conversion failed: {ex.Message}";
        }
        finally
        {
            recording.IsConverting = false;
        }
    }

    private static string GetBasicPitchModelPath() =>
        Path.Combine(AppContext.BaseDirectory, "Models", "BasicPitch", "nmp.onnx");

    [RelayCommand]
    private async Task RetranscribeAsync(Recording? recording)
    {
        if (recording is null || !recording.IsValid || recording.IsConverting) return;

        // Stop any in-progress MIDI playback first; we're about to overwrite the file.
        if (_currentlyPlaying == recording && recording.IsMidiPlaying)
        {
            _playbackService.Stop();
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        try
        {
            if (File.Exists(recording.MidiPath)) File.Delete(recording.MidiPath);
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't remove existing MIDI: {ex.Message}";
            return;
        }
        recording.HasMidi = false;

        await ConvertAsync(recording);
    }

    // ============================================================
    // CLEAN MODE
    // ============================================================
    // Runs Basic Pitch with Spotify's reference defaults and bypasses every
    // custom post-processing pass (harmonic suppression, monophonic enforcement,
    // pitch outliers, max-pitch cap, adjacent merge, pitch boost, peak
    // normalization). Output is exactly what the model produces after standard
    // decoding — same as running Spotify's `basic-pitch` CLI.

    private static string GetCrepeModelPath() =>
        Path.Combine(AppContext.BaseDirectory, "Models", "Crepe", "medium.onnx");

    // ============================================================
    // RENAME
    // ============================================================

    [RelayCommand]
    private void StartRename(Recording? recording)
    {
        if (recording is null || recording.IsConverting) return;

        // Playback holds the file handle open; we can't rename while it's playing.
        if (_currentlyPlaying == recording)
        {
            _playbackService.Stop();
            recording.IsPlaying = false;
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        recording.EditableName = recording.DisplayName;
        recording.IsRenaming = true;
    }

    [RelayCommand]
    private void CommitRename(Recording? recording)
    {
        if (recording is null || !recording.IsRenaming) return;
        if (recording.TryRename(recording.EditableName))
        {
            recording.IsRenaming = false;
            StatusText = $"Renamed to {recording.FileName}";
        }
        else
        {
            StatusText = "Rename failed (empty, invalid characters, or a recording with that name already exists)";
            // Stay in rename mode so the user can fix the name.
        }
    }

    [RelayCommand]
    private void CancelRename(Recording? recording)
    {
        if (recording is null) return;
        recording.EditableName = "";
        recording.IsRenaming = false;
    }

    // ============================================================
    // SEQUENCER
    // ============================================================

    private const string SequencerPlaybackIdentifier = "::sequencer::";

    /// <summary>Called from the drag-drop code-behind when a recording is dropped on a track.</summary>
    public void LoadRecordingIntoTrack(SequencerTrack track, Recording recording)
    {
        if (!recording.IsValid)
        {
            StatusText = $"Can't load {recording.DisplayName}: malformed WAV";
            return;
        }
        if (!recording.HasMidi)
        {
            StatusText = $"{recording.DisplayName} hasn't been transcribed yet — click →MID first";
            return;
        }
        if (track.LoadFromMidi(recording.MidiPath, recording.DisplayName))
        {
            StatusText = $"Loaded '{recording.DisplayName}' into {track.Name} ({track.Notes.Count} notes)";
        }
        else
        {
            StatusText = $"Failed to load MIDI into {track.Name}";
        }
    }

    [RelayCommand]
    private async Task PlaySequencerAsync()
    {
        if (IsSequencerPlaying)
        {
            _playbackService.Stop();
            IsSequencerPlaying = false;
            StatusText = "Sequencer stopped";
            return;
        }

        // Stop any individual playback first so it doesn't compete with the sequencer.
        if (_currentlyPlaying is not null)
        {
            _playbackService.Stop();
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        var voice = SelectedInstrument;
        var portamento = Glide ? 0.06f : 0f;

        // Snapshot tracks' notes off the UI thread so we can safely render.
        var snapshots = SequencerTracks
            .Where(t => t.Notes.Count > 0)
            .Select(t => t.Notes
                .Select(n => new SynthesizerNote(n.StartSeconds, n.DurationSeconds, n.MidiNumber, n.Velocity))
                .ToList())
            .ToList();

        if (snapshots.Count == 0)
        {
            StatusText = "Sequencer is empty — drag a recording onto a track";
            return;
        }

        try
        {
            StatusText = $"Rendering sequencer ({snapshots.Count} tracks, {voice.Name})…";
            var samples = await Task.Run(() => RenderSequencerMix(snapshots, voice, portamento));
            if (samples.Length == 0)
            {
                StatusText = "Sequencer has no audible notes";
                return;
            }
            _playbackService.PlayBuffer(samples, MidiSynthesizer.SampleRate, SequencerPlaybackIdentifier);
            IsSequencerPlaying = true;
            StatusText = $"Playing sequencer ({snapshots.Count} tracks)";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("PlaySequencer", ex);
            StatusText = $"Sequencer playback error: {ex.Message}";
        }
    }

    private static float[] RenderSequencerMix(
        List<List<SynthesizerNote>> trackNoteLists,
        InstrumentVoice voice,
        float portamento)
    {
        var synth = new MidiSynthesizer();
        var trackBuffers = new List<float[]>(trackNoteLists.Count);
        var maxLen = 0;
        foreach (var notes in trackNoteLists)
        {
            var buf = synth.RenderFromNotes(notes, voice, portamento);
            if (buf.Length > 0)
            {
                trackBuffers.Add(buf);
                if (buf.Length > maxLen) maxLen = buf.Length;
            }
        }
        if (maxLen == 0) return Array.Empty<float>();

        var mixed = new float[maxLen];
        foreach (var buf in trackBuffers)
        {
            for (var i = 0; i < buf.Length; i++) mixed[i] += buf[i];
        }
        // Final soft-clip in case the summed tracks exceed unity.
        for (var i = 0; i < mixed.Length; i++) mixed[i] = MathF.Tanh(mixed[i]);
        return mixed;
    }

    [RelayCommand]
    private void ClearTrack(SequencerTrack? track)
    {
        if (track is null) return;
        if (IsSequencerPlaying)
        {
            _playbackService.Stop();
            IsSequencerPlaying = false;
        }
        var before = track.Notes.Count;
        track.Clear();
        StatusText = $"Cleared {track.Name} ({before} notes removed)";
    }

    [RelayCommand]
    private void DeleteSelectedNotes(SequencerTrack? track)
    {
        if (track is null) return;
        var removed = track.DeleteSelected();
        StatusText = removed > 0
            ? $"Deleted {removed} notes from {track.Name}"
            : $"Nothing selected in {track.Name}";
    }

    // ============================================================
    // EDITOR (Tab 2)
    // ============================================================

    /// <summary>Called by the editor canvas code-behind when the user clicks empty grid space.</summary>
    public EditableNote AddEditorNote(double startSeconds, int midiNumber, double durationSeconds)
    {
        var note = new EditableNote
        {
            MidiNumber = Math.Clamp(midiNumber, EditableNote.PitchMin, EditableNote.PitchMax),
            StartSeconds = Math.Max(0, startSeconds),
            DurationSeconds = Math.Max(0.05, durationSeconds),
            Velocity = 0.8f,
            IsSelected = false,
        };
        EditorNotes.Add(note);
        EditorHasUnsavedChanges = true;
        return note;
    }

    /// <summary>Called when a drag operation finishes mutating a note's pitch / length.</summary>
    public void MarkEditorDirty() => EditorHasUnsavedChanges = true;

    [RelayCommand]
    private void DeleteSelectedEditorNotes()
    {
        var removed = 0;
        for (var i = EditorNotes.Count - 1; i >= 0; i--)
        {
            if (EditorNotes[i].IsSelected) { EditorNotes.RemoveAt(i); removed++; }
        }
        if (removed > 0)
        {
            EditorHasUnsavedChanges = true;
            StatusText = $"Deleted {removed} notes from {EditorTargetLabel}";
        }
        else
        {
            StatusText = "Nothing selected in the editor";
        }
    }

    [RelayCommand]
    private void ClearEditorSelection()
    {
        foreach (var n in EditorNotes) n.IsSelected = false;
    }

    [RelayCommand]
    private async Task SaveEditorAsync()
    {
        if (EditorTarget is null) return;
        var path = EditorTarget.MidiPath;
        var notesSnapshot = EditorNotes
            .Select(n => new SynthesizerNote(n.StartSeconds, n.DurationSeconds, n.MidiNumber, n.Velocity))
            .OrderBy(n => n.StartSeconds)
            .ToList();
        try
        {
            await Task.Run(() => WriteEditorNotesToMidi(path, notesSnapshot));
            EditorHasUnsavedChanges = false;
            EditorTarget.HasMidi = true;
            StatusText = $"Saved {notesSnapshot.Count} notes to {Path.GetFileName(path)}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("SaveEditor", ex, extra: path);
            StatusText = $"Save failed: {ex.Message}";
        }
    }

    private static void WriteEditorNotesToMidi(string path, List<SynthesizerNote> notes)
    {
        const short ppq = 480;
        const long microsecondsPerQuarter = 500_000; // 120 BPM
        var ticksPerSecond = ppq * 1_000_000.0 / microsecondsPerQuarter;

        var track = new TrackChunk();
        track.Events.Add(new SetTempoEvent(microsecondsPerQuarter));

        var events = new List<(long abs, MidiEvent ev)>();
        foreach (var n in notes)
        {
            var onTicks = (long)Math.Round(n.StartSeconds * ticksPerSecond);
            var offTicks = Math.Max(onTicks + 1,
                (long)Math.Round((n.StartSeconds + n.DurationSeconds) * ticksPerSecond));
            var note = (Melanchall.DryWetMidi.Common.SevenBitNumber)Math.Clamp(n.MidiNumber, 0, 127);
            var velocity = (Melanchall.DryWetMidi.Common.SevenBitNumber)Math.Clamp((int)MathF.Round(n.Velocity * 127f), 1, 127);
            events.Add((onTicks, new NoteOnEvent(note, velocity)));
            events.Add((offTicks, new NoteOffEvent(note, (Melanchall.DryWetMidi.Common.SevenBitNumber)0)));
        }
        events.Sort((a, b) =>
        {
            var c = a.abs.CompareTo(b.abs);
            if (c != 0) return c;
            return (a.ev is NoteOffEvent ? 0 : 1).CompareTo(b.ev is NoteOffEvent ? 0 : 1);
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

    [RelayCommand]
    private async Task PlayEditorAsync()
    {
        if (IsEditorPlaying)
        {
            _playbackService.Stop();
            IsEditorPlaying = false;
            StatusText = "Editor stopped";
            return;
        }

        if (EditorNotes.Count == 0)
        {
            StatusText = "Editor has no notes to play";
            return;
        }

        // Don't compete with other playback.
        if (_currentlyPlaying is not null)
        {
            _playbackService.Stop();
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }
        if (IsSequencerPlaying)
        {
            _playbackService.Stop();
            IsSequencerPlaying = false;
        }

        var voice = SelectedInstrument;
        var portamento = Glide ? 0.06f : 0f;
        var snapshot = EditorNotes
            .Select(n => new SynthesizerNote(n.StartSeconds, n.DurationSeconds, n.MidiNumber, n.Velocity))
            .OrderBy(n => n.StartSeconds)
            .ToList();

        try
        {
            StatusText = $"Rendering editor preview ({voice.Name})…";
            var synth = new MidiSynthesizer();
            var samples = await Task.Run(() => synth.RenderFromNotes(snapshot, voice, portamento));
            if (samples.Length == 0)
            {
                StatusText = "Editor has no audible notes";
                return;
            }
            _playbackService.PlayBuffer(samples, MidiSynthesizer.SampleRate, EditorPlaybackIdentifier);
            IsEditorPlaying = true;
            StatusText = $"Playing editor ({snapshot.Count} notes, {voice.Name})";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("PlayEditor", ex);
            IsEditorPlaying = false;
            StatusText = $"Editor playback error: {ex.Message}";
        }
    }

    /// <summary>Called by Tab 1's "Edit" button. Loads the recording into the editor and lets the user switch tabs.</summary>
    [RelayCommand]
    private void OpenInEditor(Recording? recording)
    {
        if (recording is null || !recording.HasMidi) return;
        EditorTarget = recording;
        SelectedTabIndex = 1;
        StatusText = $"Opened {recording.DisplayName} in the editor";
    }

    [ObservableProperty]
    private int _selectedTabIndex;

    /// <summary>Surface the recordings-with-MIDI list to bindings; refresh on demand.</summary>
    public void RefreshRecordingsWithMidi() => OnPropertyChanged(nameof(RecordingsWithMidi));

    [RelayCommand]
    private async Task CleanMidiActionAsync(Recording? recording)
    {
        if (recording is null || !recording.IsValid || recording.IsConverting) return;

        if (!recording.HasMidi)
        {
            await CleanConvertAsync(recording);
            return;
        }

        if (recording.IsMidiPlaying)
        {
            _playbackService.Stop();
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = "Stopped";
            return;
        }

        if (_currentlyPlaying is not null)
        {
            _playbackService.Stop();
            _currentlyPlaying.IsPlaying = false;
            _currentlyPlaying.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        try
        {
            var voice = SelectedInstrument;
            var portamentoSeconds = Glide ? 0.06f : 0f;
            StatusText = $"Synthesizing MIDI ({voice.Name})…";
            var synth = new MidiSynthesizer();
            var samples = await Task.Run(() => synth.Render(recording.MidiPath, voice, portamentoSeconds));
            if (samples.Length == 0)
            {
                StatusText = "MIDI has no notes to play";
                return;
            }
            _playbackService.PlayBuffer(samples, MidiSynthesizer.SampleRate, recording.MidiPath);
            recording.IsMidiPlaying = true;
            _currentlyPlaying = recording;
            StatusText = $"Playing MIDI on {voice.Name}: {Path.GetFileName(recording.MidiPath)}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("CleanPlayMidi", ex, extra: recording.MidiPath);
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
            StatusText = $"MIDI playback error: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CleanRetranscribeAsync(Recording? recording)
    {
        if (recording is null || !recording.IsValid || recording.IsConverting) return;

        if (_currentlyPlaying == recording && recording.IsMidiPlaying)
        {
            _playbackService.Stop();
            recording.IsMidiPlaying = false;
            _currentlyPlaying = null;
        }

        try
        {
            if (File.Exists(recording.MidiPath)) File.Delete(recording.MidiPath);
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't remove existing MIDI: {ex.Message}";
            return;
        }
        recording.HasMidi = false;

        await CleanConvertAsync(recording);
    }

    private async Task CleanConvertAsync(Recording recording)
    {
        recording.IsConverting = true;
        StatusText = $"Clean transcribing {recording.FileName} (CREPE)…";
        try
        {
            _crepe ??= new CrepeTranscriber(GetCrepeModelPath());
            var (midiPath, noteCount, _) = await _crepe.ConvertWavToMidiAsync(recording.Path);
            recording.HasMidi = true;
            StatusText = $"Clean (CREPE): {noteCount} notes → {Path.GetFileName(midiPath)}";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("CleanConvert", ex, extra: recording.Path);
            StatusText = $"MIDI conversion failed: {ex.Message}";
        }
        finally
        {
            recording.IsConverting = false;
        }
    }

    [RelayCommand]
    private void OpenRecordingsFolder()
    {
        try
        {
            Directory.CreateDirectory(RecordingsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = RecordingsDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't open folder: {ex.Message}";
        }
    }
}
