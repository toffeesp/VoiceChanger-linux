using NAudio.Wave;
using SoundFlow.Abstracts;
using SoundFlow.Enums;
using SoundFlow.Structs;

namespace VoiceChanger.Core;

/// <summary>
/// Reading and writing audio files without any Windows-only component.
///
/// Decoding goes through the audio engine (miniaudio), which understands WAV,
/// MP3 and FLAC on every platform and converts straight to mono 32-bit float at
/// the working sample rate. Writing uses NAudio's managed WAV writer.
/// </summary>
public static class AudioFiles
{
    public const int SampleRate = 44100;
    public const double MaxSeconds = 600;

    static readonly string[] Extensions = { ".wav", ".mp3", ".flac", ".aiff", ".aif", ".ogg" };

    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads any supported file as mono float samples at <paramref name="targetRate"/>.</summary>
    public static float[] Load(string path, AudioEngine engine, int targetRate = SampleRate)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Audio file not found.", path);
        if (!IsSupported(path)) throw new NotSupportedException($"Unsupported file type '{Path.GetExtension(path)}'.");

        using var stream = File.OpenRead(path);
        var wanted = MonoFormat(targetRate);
        using var decoder = engine.CreateDecoder(stream, out _, wanted);

        int cap = targetRate * (int)MaxSeconds;
        var samples = new List<float>(Math.Min(Math.Max(decoder.Length, 4096), cap));
        var buffer = new float[16384];

        int n;
        while ((n = decoder.Decode(buffer)) > 0)
        {
            for (int i = 0; i < n; i++) samples.Add(buffer[i]);
            if (samples.Count > cap)
                throw new NotSupportedException($"Files longer than {MaxSeconds / 60:0} minutes are not supported.");
        }

        return samples.ToArray();
    }

    /// <summary>Writes mono float samples as a 16-bit PCM WAV file.</summary>
    public static void SaveWav(string path, ReadOnlySpan<float> data, int sampleRate = SampleRate)
    {
        using var writer = new WaveFileWriter(path, new WaveFormat(sampleRate, 16, 1));
        foreach (float v in data)
            writer.WriteSample(Math.Clamp(v, -1f, 1f));
    }

    public static AudioFormat MonoFormat(int sampleRate = SampleRate) => new()
    {
        SampleRate = sampleRate,
        Channels = 1,
        Format = SampleFormat.F32,
        Layout = ChannelLayout.Mono,
    };
}
