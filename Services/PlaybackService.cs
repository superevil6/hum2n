using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Enums;
using SoundFlow.Interfaces;
using SoundFlow.Providers;
using SoundFlow.Structs;

namespace hum2n.Services;

public sealed class PlaybackService : IAsyncDisposable
{
    private readonly Lock _lock = new();
    private MiniAudioEngine? _engine;
    private AudioPlaybackDevice? _device;
    private SoundPlayer? _player;
    private ISoundDataProvider? _dataProvider;
    private FileStream? _fileStream;
    private string? _currentPath;

    public event EventHandler<string>? PlaybackEnded;

    public string? CurrentPath
    {
        get { lock (_lock) return _currentPath; }
    }

    public void Play(string path)
    {
        lock (_lock)
        {
            StopLocked();

            _engine ??= new MiniAudioEngine();

            var format = new AudioFormat
            {
                SampleRate = 44100,
                Channels = 1,
                Format = SampleFormat.F32,
                Layout = ChannelLayout.Mono,
            };

            _device = _engine.InitializePlaybackDevice(deviceInfo: null, format);
            _device.Start();

            _fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            // Auto-detect the file's actual format from its WAV header rather than asserting one.
            _dataProvider = new StreamDataProvider(_engine, _fileStream);
            _player = new SoundPlayer(_engine, format, _dataProvider);
            _player.PlaybackEnded += OnPlaybackEnded;

            _device.MasterMixer.AddComponent(_player);
            _player.Play();

            _currentPath = path;
        }
    }

    public void PlayBuffer(float[] samples, int sampleRate, string identifier)
    {
        lock (_lock)
        {
            StopLocked();

            _engine ??= new MiniAudioEngine();

            var format = new AudioFormat
            {
                SampleRate = sampleRate,
                Channels = 1,
                Format = SampleFormat.F32,
                Layout = ChannelLayout.Mono,
            };

            _device = _engine.InitializePlaybackDevice(deviceInfo: null, format);
            _device.Start();

            _dataProvider = new RawDataProvider(samples, sampleRate);
            _player = new SoundPlayer(_engine, format, _dataProvider);
            _player.PlaybackEnded += OnPlaybackEnded;

            _device.MasterMixer.AddComponent(_player);
            _player.Play();

            _currentPath = identifier;
        }
    }

    public void Stop()
    {
        lock (_lock) StopLocked();
    }

    private void OnPlaybackEnded(object? sender, EventArgs e)
    {
        // SoundFlow raises this from the audio callback thread; disposing the
        // SoundPlayer / playback device from inside that thread is a textbook
        // native race. Defer cleanup to a worker thread.
        var finishedPath = _currentPath;
        _ = Task.Run(() =>
        {
            try
            {
                lock (_lock) StopLocked();
                if (finishedPath is not null)
                    PlaybackEnded?.Invoke(this, finishedPath);
            }
            catch (Exception ex)
            {
                CrashLogger.Log("PlaybackService.OnPlaybackEnded", ex);
            }
        });
    }

    private void StopLocked()
    {
        if (_player is not null)
        {
            _player.PlaybackEnded -= OnPlaybackEnded;
            try { _player.Stop(); } catch { /* ignore */ }
            try { _device?.MasterMixer.RemoveComponent(_player); } catch { /* ignore */ }
            _player.Dispose();
            _player = null;
        }
        _dataProvider?.Dispose();
        _dataProvider = null;
        _fileStream?.Dispose();
        _fileStream = null;
        if (_device is not null)
        {
            try { _device.Stop(); } catch { /* ignore */ }
            _device.Dispose();
            _device = null;
        }
        _currentPath = null;
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        _engine?.Dispose();
        _engine = null;
        return ValueTask.CompletedTask;
    }
}
