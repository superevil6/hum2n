using System;
using System.IO;
using System.Linq;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace hum2n.Models;

public sealed partial class Recording : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _path = "";

    [ObservableProperty]
    private string _fileName = "";

    [ObservableProperty]
    private string _midiPath = "";

    public DateTime RecordedAt { get; }
    public long FileSizeBytes { get; }
    public TimeSpan ApproxDuration { get; }
    public bool IsValid { get; }
    public bool IsBroken => !IsValid;
    public string? InvalidReason { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    private bool _isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    [NotifyPropertyChangedFor(nameof(MidiButtonLabel))]
    private bool _isMidiPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MidiButtonLabel))]
    [NotifyPropertyChangedFor(nameof(HasMidiOrConverting))]
    private bool _hasMidi;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MidiButtonLabel))]
    [NotifyPropertyChangedFor(nameof(HasMidiOrConverting))]
    [NotifyPropertyChangedFor(nameof(Glyph))]
    [NotifyPropertyChangedFor(nameof(DurationDisplay))]
    private bool _isConverting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotRenaming))]
    private bool _isRenaming;

    [ObservableProperty]
    private string _editableName = "";

    public bool IsNotRenaming => !IsRenaming;
    public string DisplayName => System.IO.Path.GetFileNameWithoutExtension(Path);

    public string MidiButtonLabel
    {
        get
        {
            if (IsConverting) return "…";
            if (IsMidiPlaying) return "⏹";
            if (HasMidi) return "♬";
            return "→MID";
        }
    }

    public bool HasMidiOrConverting => HasMidi || IsConverting;

    public string Glyph
    {
        get
        {
            if (!IsValid) return "⚠";
            if (IsConverting) return "⟳";
            if (IsPlaying) return "▶";
            if (IsMidiPlaying) return "♬";
            return "♪";
        }
    }

    public string DisplayTitle => RecordedAt.ToString("yyyy-MM-dd HH:mm:ss");
    public string RecordedSubtitle => $"Recorded {RecordedAt:yyyy-MM-dd HH:mm:ss}";

    public string DurationDisplay
    {
        get
        {
            if (IsConverting) return "Converting…";
            if (!IsValid) return "broken";
            return ApproxDuration.TotalHours >= 1
                ? ApproxDuration.ToString(@"h\:mm\:ss")
                : ApproxDuration.ToString(@"m\:ss");
        }
    }

    public Recording(string path)
    {
        _path = path;
        _fileName = System.IO.Path.GetFileName(path);
        _midiPath = System.IO.Path.ChangeExtension(path, ".mid");
        var fi = new FileInfo(path);
        FileSizeBytes = fi.Length;
        RecordedAt = fi.LastWriteTime;

        var (valid, reason, duration) = ReadWavHeader(path);
        IsValid = valid;
        InvalidReason = reason;
        ApproxDuration = duration;
        _hasMidi = File.Exists(_midiPath);
    }

    /// <summary>
    /// Renames the underlying WAV (and the paired MIDI if it exists) to the
    /// given display name. Returns true on success. False on empty/invalid
    /// name, collision with another file in the directory, or I/O failure.
    /// </summary>
    public bool TryRename(string newDisplayName)
    {
        if (string.IsNullOrWhiteSpace(newDisplayName)) return false;

        // Strip a redundant ".wav" suffix if the user typed it; sanitize the rest.
        var trimmed = newDisplayName.Trim();
        if (trimmed.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];

        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var sanitized = string.Concat(trimmed.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
        sanitized = sanitized.Trim('.', ' ', '_');
        if (string.IsNullOrWhiteSpace(sanitized)) return false;

        var dir = System.IO.Path.GetDirectoryName(Path) ?? "";
        var newWavPath = System.IO.Path.Combine(dir, sanitized + ".wav");

        if (string.Equals(newWavPath, Path, StringComparison.OrdinalIgnoreCase))
            return true; // No-op rename to same name.

        if (File.Exists(newWavPath)) return false; // Collision with another recording.

        try
        {
            File.Move(Path, newWavPath);
            var newMidiPath = System.IO.Path.ChangeExtension(newWavPath, ".mid");
            if (File.Exists(MidiPath))
                File.Move(MidiPath, newMidiPath);

            Path = newWavPath;
            FileName = System.IO.Path.GetFileName(newWavPath);
            MidiPath = newMidiPath;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (bool valid, string? reason, TimeSpan duration) ReadWavHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var br = new BinaryReader(fs, Encoding.ASCII, leaveOpen: false);

            if (fs.Length < 44)
                return (false, "file too small to be a valid WAV", TimeSpan.Zero);

            if (new string(br.ReadChars(4)) != "RIFF")
                return (false, "missing RIFF header", TimeSpan.Zero);
            br.ReadUInt32(); // riff size
            if (new string(br.ReadChars(4)) != "WAVE")
                return (false, "missing WAVE marker", TimeSpan.Zero);

            uint byteRate = 0;
            uint dataBytes = 0;
            ushort fmtTag = 0;
            ushort channels = 0;
            uint sampleRate = 0;
            ushort bitsPerSample = 0;
            var fmtSeen = false;

            while (fs.Position + 8 <= fs.Length)
            {
                var chunkId = new string(br.ReadChars(4));
                var chunkSize = br.ReadUInt32();
                var chunkStart = fs.Position;
                if (chunkId == "fmt ")
                {
                    fmtTag = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadUInt32();
                    byteRate = br.ReadUInt32();
                    br.ReadUInt16(); // block align
                    bitsPerSample = br.ReadUInt16();
                    fmtSeen = true;
                    fs.Position = chunkStart + chunkSize;
                }
                else if (chunkId == "data")
                {
                    dataBytes = chunkSize;
                    break;
                }
                else
                {
                    // skip unknown chunk
                    fs.Position = chunkStart + chunkSize;
                }

                if (fs.Position > fs.Length) break;
            }

            if (!fmtSeen) return (false, "no fmt chunk", TimeSpan.Zero);
            if (channels == 0 || sampleRate == 0 || bitsPerSample == 0 || byteRate == 0)
                return (false, "fmt chunk has zero fields", TimeSpan.Zero);
            // Reject plausibly-malformed combinations (e.g. our former S16-encoder-bug files).
            if (fmtTag != 1 /* PCM */ && fmtTag != 3 /* IEEE float */ && fmtTag != 0xFFFE /* extensible */)
                return (false, $"unsupported fmt tag 0x{fmtTag:X4}", TimeSpan.Zero);
            if (dataBytes == 0) return (false, "no data chunk", TimeSpan.Zero);

            var duration = TimeSpan.FromSeconds((double)dataBytes / byteRate);
            return (true, null, duration);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, TimeSpan.Zero);
        }
    }
}
