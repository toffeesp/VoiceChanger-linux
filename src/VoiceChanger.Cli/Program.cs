using System.Diagnostics;
using System.Globalization;
using VoiceChanger.Audio;
using VoiceChanger.Core;

// vcvoice - the headless half of the Linux port.
//
//   vcvoice devices
//   vcvoice analyse <file.wav|mp3> [--baseline 110]
//   vcvoice render  <in> <out.wav> [options]
//   vcvoice monitor [options]
//
// Options: --preset <key> --pitch <st> --resonance <x> --breath <0-1>
//          --intonation <x> --baseline <hz>

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    Help();
    return 0;
}

try
{
    switch (args[0])
    {
        case "devices": return Devices();
        case "analyse" or "analyze": return Analyse(args);
        case "render": return Render(args);
        case "monitor": return Monitor(args);
        default:
            Console.Error.WriteLine($"Unknown command '{args[0]}'.");
            Help();
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("error: " + ex.Message);
    return 1;
}

static void Help()
{
    Console.WriteLine("""
        vcvoice - Voice Changer (Linux port)

          vcvoice devices
              List the playback and capture devices the audio backend can see.

          vcvoice analyse <file> [options]
              Measure the speaking pitch of a recording, then of the processed result.

          vcvoice render <in> <out.wav> [options]
              Render a file through the effect chain.

          vcvoice monitor [options]
              Live monitoring through the microphone and speakers (Ctrl+C to stop).

        Options
          --preset <natural|androgynous|feminine|soft|bright>
          --pitch <semitones>        -12 … 16
          --resonance <factor>       0.5 … 1.8
          --breath <0 … 1>
          --intonation <factor>      1.0 … 1.8
          --baseline <hz>            speaking pitch used by presets (default 115)

        Explicit --pitch/--resonance/--breath/--intonation override the preset.
        """);
}

static int Devices()
{
    using var audio = new RealtimeAudio();
    Console.WriteLine("Playback devices:");
    foreach (string d in audio.PlaybackDeviceNames) Console.WriteLine("  " + d);
    Console.WriteLine("Capture devices:");
    foreach (string d in audio.CaptureDeviceNames) Console.WriteLine("  " + d);
    return 0;
}

static (VoiceSettings settings, double baseline) Settings(string[] args)
{
    double baseline = OptDouble(args, "--baseline", Presets.AssumedBaselineHz);
    string? key = OptString(args, "--preset");
    VoiceSettings s = Presets.Neutral;

    if (key is not null && !key.Equals("natural", StringComparison.OrdinalIgnoreCase))
    {
        var p = Presets.Find(key) ?? throw new ArgumentException($"Unknown preset '{key}'.");
        s = Presets.Settings(p, baseline);
    }

    return (s with
    {
        Semitones = OptFloat(args, "--pitch", s.Semitones),
        Resonance = OptFloat(args, "--resonance", s.Resonance),
        Breathiness = OptFloat(args, "--breath", s.Breathiness),
        Intonation = OptFloat(args, "--intonation", s.Intonation),
    }, baseline);
}

static int Analyse(string[] args)
{
    string path = Positional(args, 0) ?? throw new ArgumentException("analyse needs a file.");
    var (settings, baseline) = Settings(args);

    using var audio = new RealtimeAudio();
    float[] input = AudioFiles.Load(path, audio.Engine);
    Console.WriteLine($"{Path.GetFileName(path)}: {input.Length / (double)AudioFiles.SampleRate:0.00} s");

    var inContour = PitchTracker.Analyse(input, AudioFiles.SampleRate, out double hop);
    Print("original   ", PitchStats.From(inContour));

    var sw = Stopwatch.StartNew();
    float[] output = VoiceChain.Render(input, AudioFiles.SampleRate, settings);
    double elapsed = sw.Elapsed.TotalSeconds;

    Print("with effect", PitchStats.From(PitchTracker.Analyse(output, AudioFiles.SampleRate, out _)));
    Console.WriteLine($"settings   : pitch {settings.Semitones:+0.0;-0.0;0.0} st · resonance ×{settings.Resonance:0.00} · " +
                      $"breath {settings.Breathiness * 100:0}% · intonation ×{settings.Intonation:0.00}");
    Console.WriteLine($"baseline   : {baseline:0} Hz assumed for presets");
    Console.WriteLine($"speed      : {input.Length / (double)AudioFiles.SampleRate / elapsed:0}× real time " +
                      $"(chain latency {VoiceChain.LatencySamples * 1000.0 / AudioFiles.SampleRate:0.0} ms)");
    return 0;

    static void Print(string label, PitchStats s) =>
        Console.WriteLine(s.HasData
            ? $"{label}: median {s.MedianHz,5:0} Hz  range {s.LowHz,3:0}-{s.HighHz,3:0} Hz  " +
              $"melody {s.SpreadSemitones:0.0} st  {s.FeminineShare:P0} feminine  ({PitchStats.Zone(s.MedianHz)})"
            : $"{label}: no voiced speech measured");
}

static int Render(string[] args)
{
    string input = Positional(args, 0) ?? throw new ArgumentException("render needs an input file.");
    string output = Positional(args, 1) ?? throw new ArgumentException("render needs an output file.");
    var (settings, _) = Settings(args);

    using var audio = new RealtimeAudio();
    float[] data = AudioFiles.Load(input, audio.Engine);
    var sw = Stopwatch.StartNew();
    float[] rendered = VoiceChain.Render(data, AudioFiles.SampleRate, settings);
    sw.Stop();

    AudioFiles.SaveWav(output, rendered);
    Console.WriteLine($"{Path.GetFileName(input)} → {Path.GetFileName(output)}");
    Console.WriteLine($"  {data.Length / (double)AudioFiles.SampleRate:0.00} s in {sw.Elapsed.TotalSeconds:0.00} s " +
                      $"({data.Length / (double)AudioFiles.SampleRate / sw.Elapsed.TotalSeconds:0}× real time)");
    Console.WriteLine($"  pitch {settings.Semitones:+0.0;-0.0;0.0} st · resonance ×{settings.Resonance:0.00} · " +
                      $"breath {settings.Breathiness * 100:0}% · intonation ×{settings.Intonation:0.00}");
    return 0;
}

static int Monitor(string[] args)
{
    var (settings, _) = Settings(args);

    using var audio = new RealtimeAudio();
    using var mic = audio.OpenMicrophone();

    var inputPitch = new PitchWindow();
    var outputPitch = new PitchWindow();

    var liveMic = new LiveMicProvider(AudioFiles.SampleRate, 8192);
    var chain = new VoiceChain(liveMic, settings);
    var tap = new PitchTapProvider(chain.Output, (hz, conf) => outputPitch.Add(conf >= 0.5f ? hz : 0f));
    using var playback = audio.Play(tap, long.MaxValue);

    var tracker = new PitchTracker(AudioFiles.SampleRate);
    mic.Data += (buffer, count) =>
    {
        liveMic.Write(buffer, 0, count);
        tracker.Process(buffer.AsSpan(0, count), (hz, conf) => inputPitch.Add(conf >= 0.5f ? hz : 0f));
    };

    mic.Start();
    Console.WriteLine("Monitoring. Speak normally; Ctrl+C stops.");
    Console.WriteLine("(Use headphones: speakers will feed back into the microphone.)");

    var stop = new ManualResetEventSlim();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();

    while (!stop.Wait(250))
    {
        var inStats = inputPitch.Stats();
        var outStats = outputPitch.Stats();
        double level = mic.Peak;
        int bars = (int)Math.Round(Math.Clamp(20 * Math.Log10(Math.Max(level, 1e-6)) + 60, 0, 60) / 2.0);
        string meter = new string('|', bars).PadRight(30, '.');
        string inHz = inStats.HasData ? $"{inStats.MedianHz,4:0} Hz" : "   –   ";
        string outHz = outStats.HasData ? $"{outStats.MedianHz,4:0} Hz" : "   –   ";
        Console.Write($"\r[{meter}] you {inHz} → out {outHz}   ");
    }

    Console.WriteLine("\nStopped.");
    return 0;
}

static string? OptString(string[] args, string name)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static float OptFloat(string[] args, string name, float fallback) =>
    OptString(args, name) is { } s &&
    (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ||
     float.TryParse(s, out v))
        ? v : fallback;

static double OptDouble(string[] args, string name, double fallback) =>
    OptString(args, name) is { } s &&
    (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ||
     double.TryParse(s, out v))
        ? v : fallback;

static string? Positional(string[] args, int index)
{
    var positional = args.Skip(1).Where(a => !a.StartsWith("--")).ToArray();
    // Skip values that belong to an option.
    var values = new HashSet<string>(StringComparer.Ordinal);
    for (int i = 0; i + 1 < args.Length; i++)
        if (args[i].StartsWith("--")) values.Add(args[i + 1]);
    var real = positional.Where(a => !values.Contains(a)).ToArray();
    return index < real.Length ? real[index] : null;
}

/// <summary>Rolling pitch history shared between the audio thread and the console.</summary>
sealed class PitchWindow
{
    const int Capacity = 900;   // ~10 s
    readonly List<float> _values = new(Capacity);

    public void Add(float hz)
    {
        lock (_values)
        {
            _values.Add(hz);
            if (_values.Count > Capacity) _values.RemoveRange(0, _values.Count - Capacity);
        }
    }

    public PitchStats Stats()
    {
        lock (_values) return PitchStats.From(_values, Math.Max(0, _values.Count - 220));
    }
}
