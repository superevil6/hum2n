using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace hum2n.Services;

public sealed class RecordingService : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private MiniAudioEngine? _engine;
    private AudioCaptureDevice? _device;
    private Recorder? _recorder;
    private string? _currentPath;

    public bool IsRecording
    {
        get { lock (_lock) return _recorder is not null; }
    }

    public string Start(string outputPath)
    {
        lock (_lock)
        {
            if (_recorder is not null)
                throw new InvalidOperationException("A recording is already in progress.");

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

            _engine ??= new MiniAudioEngine();

            // SoundFlow's MiniAudio encoder pipeline expects float samples; using anything
            // other than F32 here produces a malformed WAV (loud-noise / native crash on playback).
            var format = new AudioFormat
            {
                SampleRate = 44100,
                Channels = 1,
                Format = SampleFormat.F32,
                Layout = ChannelLayout.Mono,
            };

            _device = _engine.InitializeCaptureDevice(deviceInfo: null, format);
            _device.Start();

            _recorder = new Recorder(_device, outputPath, formatId: "wav");
            var result = _recorder.StartRecording();
            if (!result.IsSuccess)
            {
                CleanupLocked();
                throw new InvalidOperationException($"Failed to start recording: {result.Error}");
            }

            _currentPath = outputPath;
            return outputPath;
        }
    }

    public async Task<string?> StopAsync()
    {
        Recorder? recorder;
        AudioCaptureDevice? device;
        string? path;
        lock (_lock)
        {
            recorder = _recorder;
            device = _device;
            path = _currentPath;
            _recorder = null;
            _device = null;
            _currentPath = null;
        }

        if (recorder is null) return null;

        try
        {
            var result = await recorder.StopRecordingAsync().ConfigureAwait(false);
            device?.Stop();
            if (!result.IsSuccess)
                throw new InvalidOperationException($"Failed to stop recording: {result.Error}");
            return path;
        }
        finally
        {
            recorder.Dispose();
            device?.Dispose();
        }
    }

    private void CleanupLocked()
    {
        _recorder?.Dispose();
        _device?.Dispose();
        _recorder = null;
        _device = null;
        _currentPath = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (IsRecording)
        {
            try { await StopAsync().ConfigureAwait(false); }
            catch { /* swallow on shutdown */ }
        }
        _engine?.Dispose();
        _engine = null;
    }
}
