using NAudio.Wave;
using SoundFlow.Abstracts;
using SoundFlow.Abstracts.Devices;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Backends.MiniAudio.Devices;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace VoiceChanger.Core;

/// <summary>
/// Real-time microphone and speaker I/O on top of SoundFlow (miniaudio).
///
/// This replaces NAudio's Windows-only WaveInEvent/WaveOutEvent. Everything
/// above it - the jitter buffer, the effect chain, the analysis - is the same
/// code the desktop app uses, because a <see cref="SoundComponent"/> can pull
/// from any <see cref="ISampleProvider"/>.
/// </summary>
public sealed class RealtimeAudio : IDisposable
{
    readonly MiniAudioEngine _engine;

    public RealtimeAudio()
    {
        // No backend preference: miniaudio picks PulseAudio, PipeWire (via
        // PulseAudio) or ALSA on Linux, WASAPI on Windows, CoreAudio on macOS.
        _engine = new MiniAudioEngine();
    }

    public AudioEngine Engine => _engine;

    public string[] PlaybackDeviceNames => _engine.PlaybackDevices
        .Select(d => d.IsDefault ? d.Name + "  (default)" : d.Name).ToArray();

    public string[] CaptureDeviceNames => _engine.CaptureDevices
        .Select(d => d.IsDefault ? d.Name + "  (default)" : d.Name).ToArray();

    /// <summary>Starts sending <paramref name="source"/> to the default speakers.</summary>
    public PlaybackSession Play(ISampleProvider source, long totalSamples, float volume = 1f)
    {
        var format = AudioFiles.MonoFormat();
        var device = _engine.InitializePlaybackDevice(null, format, new MiniAudioDeviceConfig
        {
            // ~20 ms periods keep the monitor responsive without underruns.
            PeriodSizeInMilliseconds = 20,
            Periods = 3,
        });

        var component = new ProviderComponent(_engine, format, source)
        {
            Name = "voice",
            Volume = Math.Clamp(volume, 0f, 4f),
        };

        try
        {
            device.MasterMixer.AddComponent(component);
            device.Start();
        }
        catch
        {
            device.Dispose();
            throw;
        }

        return new PlaybackSession(device, component, totalSamples);
    }

    /// <summary>Opens the default microphone. Dispose to close it.</summary>
    public MicCapture OpenMicrophone()
    {
        var device = _engine.InitializeCaptureDevice(null, AudioFiles.MonoFormat(), new MiniAudioDeviceConfig
        {
            PeriodSizeInMilliseconds = 20,
            Periods = 4,
        });
        return new MicCapture(device);
    }

    public void Dispose()
    {
        try { _engine.Dispose(); } catch { /* closing the process anyway */ }
    }
}

/// <summary>
/// Adapts an <see cref="ISampleProvider"/> to a SoundFlow component. Handles
/// mono sources and duplicates them if the device is multi-channel.
/// </summary>
sealed class ProviderComponent : SoundComponent
{
    readonly ISampleProvider _source;
    float[] _scratch = Array.Empty<float>();
    long _position;
    volatile bool _finished;

    public ProviderComponent(AudioEngine engine, AudioFormat format, ISampleProvider source)
        : base(engine, format)
    {
        _source = source;
    }

    /// <summary>Samples handed to the device so far (for the playhead).</summary>
    public long Position => Interlocked.Read(ref _position);

    public bool Finished => _finished;

    protected override void GenerateAudio(Span<float> buffer, int channels)
    {
        buffer.Clear();
        if (channels <= 0) return;

        int frames = buffer.Length / channels;
        if (frames <= 0) return;
        if (_scratch.Length < frames) _scratch = new float[frames];

        int got = 0;
        if (!_finished)
        {
            while (got < frames)
            {
                int n = _source.Read(_scratch, got, frames - got);
                if (n <= 0)
                {
                    _finished = true;
                    break;
                }
                got += n;
            }
            if (got > 0) Interlocked.Add(ref _position, got);
        }

        for (int i = 0; i < got; i++)
            for (int c = 0; c < channels; c++)
                buffer[i * channels + c] = _scratch[i];
    }
}

/// <summary>A running playback device. Stops and disposes itself.</summary>
public sealed class PlaybackSession : IDisposable
{
    readonly AudioPlaybackDevice _device;
    readonly ProviderComponent _component;
    bool _disposed;

    internal PlaybackSession(AudioPlaybackDevice device, ProviderComponent component, long totalSamples)
    {
        _device = device;
        _component = component;
        TotalSamples = totalSamples;
    }

    public long TotalSamples { get; }
    public long Position => _component.Position;
    public bool Finished => _component.Finished;

    public float Volume
    {
        get => _component.Volume;
        set => _component.Volume = Math.Clamp(value, 0f, 4f);
    }

    public void Stop()
    {
        try { _device.Stop(); } catch { /* device may already be gone */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        try { _device.Dispose(); } catch { /* ignore */ }
    }
}

/// <summary>
/// An open microphone. <see cref="Data"/> fires on the audio callback thread with
/// a mono float buffer that is reused - copy out what you need synchronously.
/// </summary>
public sealed class MicCapture : IDisposable
{
    readonly AudioCaptureDevice _device;
    float[] _buffer = Array.Empty<float>();
    volatile float _peak;
    bool _disposed;

    internal MicCapture(AudioCaptureDevice device)
    {
        _device = device;
        _device.OnAudioProcessed += OnAudio;
    }

    /// <summary>(samples, count) - valid only during the call.</summary>
    public event Action<float[], int>? Data;

    /// <summary>Peak of the last block, for the level meter.</summary>
    public float Peak => _peak;

    public void Start() => _device.Start();

    void OnAudio(Span<float> samples, Capability capability)
    {
        if (_disposed || samples.Length == 0) return;
        if (_buffer.Length < samples.Length) _buffer = new float[samples.Length];
        samples.CopyTo(_buffer);

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = Math.Abs(_buffer[i]);
            if (a > peak) peak = a;
        }
        _peak = peak;

        Data?.Invoke(_buffer, samples.Length);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _device.OnAudioProcessed -= OnAudio;
        try { _device.Stop(); } catch { /* ignore */ }
        try { _device.Dispose(); } catch { /* ignore */ }
    }
}
