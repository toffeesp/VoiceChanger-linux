using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NAudio.Wave;
using VoiceChanger.Audio;
using VoiceChanger.Core;

namespace VoiceChanger.Linux;

public partial class MainWindow : Window
{
    const int SampleRate = AudioFiles.SampleRate;

    RealtimeAudio? _audio;

    // ----- shared microphone capture -----
    MicCapture? _mic;
    PitchTracker? _micTracker;
    bool _recording;

    // ----- playback -----
    PlaybackSession? _playback;
    FloatBufferSampleProvider? _source;
    VoiceChain? _chain;

    // ----- live monitor -----
    PlaybackSession? _monitorPlayback;
    LiveMicProvider? _liveMic;
    VoiceChain? _monitorChain;
    bool _monitoring;
    bool _suppressMonitorToggle;

    readonly List<float> _recorded = new();
    float _volumeGain = 1.0f;

    readonly DispatcherTimer _timer;
    readonly DispatcherTimer _analysisTimer;
    volatile float _level;

    // ----- pitch analysis -----
    const int LiveHistoryFrames = 6000;   // ~70 s
    readonly List<float> _liveIn = new();
    readonly List<float> _liveOut = new();
    float[]? _recInContour;
    float[]? _recOutContour;
    double _hopSeconds = 0.0116;
    PitchStats _recInStats;
    CancellationTokenSource? _analysisCts;
    int _tick;

    // Speaking pitch the presets are calibrated against.
    double? _baselineHz;
    string _baselineSource = "";
    bool _baselineFromRecording;

    // ----- Hz readout reference bands -----
    const double VoiceLowHz = 85.0;
    const double VoiceHighHz = 255.0;
    const double FormantLowHz = 300.0;
    const double FormantHighHz = 3500.0;

    bool _initialising = true;

    public MainWindow()
    {
        InitializeComponent();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _timer.Tick += (_, _) => OnTimerTick();
        _analysisTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _analysisTimer.Tick += (_, _) => { _analysisTimer.Stop(); RunProcessedAnalysis(); };

        foreach (var slider in new[] { PitchSlider, ResonanceSlider, BreathSlider, IntonationSlider })
            slider.PropertyChanged += EffectSlider_Changed;
        VolumeSlider.PropertyChanged += VolumeSlider_Changed;
        MonitorToggle.PropertyChanged += MonitorToggle_Changed;

        try
        {
            _audio = new RealtimeAudio();
        }
        catch (Exception ex)
        {
            Status("No audio backend: " + ex.Message + " — the app can still analyse files, but not play or record.");
        }

        _initialising = false;
        UpdateUi();
        UpdateEffectTexts();
        UpdateFrequencyReadout();
        UpdateBaselineText();

        // "Open with…" / command line: load the given audio file.
        string[] args = Environment.GetCommandLineArgs();
        if (args.Length > 1 && File.Exists(args[1]))
            Opened += (_, _) => LoadFile(args[1]);
    }

    // =======================================================================
    // Settings
    // =======================================================================

    VoiceSettings CurrentSettings() => new(
        (float)PitchSlider.Value,
        (float)(ResonanceSlider.Value / 100.0),
        (float)(BreathSlider.Value / 100.0),
        (float)(IntonationSlider.Value / 100.0));

    void ApplySettings()
    {
        if (_initialising) return;
        var s = CurrentSettings();
        _chain?.Apply(s);
        _monitorChain?.Apply(s);
        UpdateFrequencyReadout();
        ScheduleProcessedAnalysis();
    }

    // =======================================================================
    // Microphone lifecycle (shared by recording and monitoring)
    // =======================================================================

    void StartMic()
    {
        if (_mic != null) return;
        if (_audio == null) throw new InvalidOperationException("no audio backend");

        _micTracker = new PitchTracker(SampleRate);
        var mic = _audio.OpenMicrophone();
        mic.Data += OnMicData;
        try
        {
            mic.Start();
        }
        catch
        {
            mic.Data -= OnMicData;
            mic.Dispose();
            throw;
        }
        _mic = mic;
    }

    void StopMic()
    {
        if (_mic == null) return;
        _mic.Data -= OnMicData;
        _mic.Dispose();
        _mic = null;
        _micTracker = null;
    }

    void OnMicData(float[] buffer, int count)
    {
        if (_recording)
            lock (_recorded) _recorded.AddRange(new ArraySegment<float>(buffer, 0, count));

        if (_monitoring && _liveMic != null)
            _liveMic.Write(buffer, 0, count);

        _level = _mic?.Peak ?? 0f;
        _micTracker?.Process(buffer.AsSpan(0, count),
            (hz, conf) => AddLive(_liveIn, conf >= 0.5f ? hz : 0f));
    }

    static void AddLive(List<float> list, float hz)
    {
        lock (list)
        {
            list.Add(hz);
            if (list.Count > LiveHistoryFrames) list.RemoveRange(0, list.Count - LiveHistoryFrames + 1000);
        }
    }

    static float[] Tail(List<float> list, int frames)
    {
        lock (list)
        {
            int n = Math.Min(frames, list.Count);
            return list.GetRange(list.Count - n, n).ToArray();
        }
    }

    void ClearLive()
    {
        lock (_liveIn) _liveIn.Clear();
        lock (_liveOut) _liveOut.Clear();
    }

    // =======================================================================
    // Recording
    // =======================================================================

    void StartRecording()
    {
        try
        {
            lock (_recorded) _recorded.Clear();
            _source = null;
            _recInContour = null;
            _recOutContour = null;
            _analysisCts?.Cancel();
            AnalysisInText.Text = "";
            AnalysisOutText.Text = "";
            if (!_monitoring) ClearLive();

            StartMic();
            _recording = true;
            _timer.Start();
            UpdateUi();
            Status("Recording… read a few sentences in your normal voice.");
        }
        catch (Exception ex)
        {
            Status("Could not start recording: " + ex.Message);
            StopRecording();
        }
    }

    void StopRecording()
    {
        _recording = false;
        if (!_monitoring) StopMic();
        _level = 0;
        UpdateUi();

        int count;
        lock (_recorded) count = _recorded.Count;
        if (count > 0)
        {
            Status($"Recorded {count / (float)SampleRate:0.0} s — pick a preset or move the sliders, then press Play.");
            AnalyseRecording();
        }
        else
        {
            Status("Nothing was recorded.");
        }
    }

    // =======================================================================
    // Analysis of the recording
    // =======================================================================

    float[] RecordedCopy()
    {
        lock (_recorded) return _recorded.ToArray();
    }

    void AnalyseRecording()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0) return;

        _recInContour = PitchTracker.Analyse(data, SampleRate, out _hopSeconds);
        _recInStats = PitchStats.From(_recInContour);
        _recOutContour = null;

        if (_recInStats.HasData)
        {
            SetBaseline(_recInStats.MedianHz, "from your recording", fromRecording: true);
            AnalysisInText.Text =
                $"Original:  median {_recInStats.MedianHz:0} Hz  ·  range {_recInStats.LowHz:0}–{_recInStats.HighHz:0} Hz  ·  " +
                $"melody {_recInStats.SpreadSemitones:0.0} st  ·  {PitchStats.Zone(_recInStats.MedianHz)}";
        }
        else
        {
            AnalysisInText.Text = "Original:  not enough voiced speech to measure pitch — try speaking a bit longer or louder.";
        }

        RefreshGraph();
        RunProcessedAnalysis();
    }

    void ScheduleProcessedAnalysis()
    {
        if (_recInContour == null || _recording || _initialising) return;
        _analysisTimer.Stop();
        _analysisTimer.Start();
    }

    /// <summary>
    /// Renders the recording through the current settings in the background and
    /// measures the result, so the graph shows what the listener actually hears.
    /// </summary>
    async void RunProcessedAnalysis()
    {
        float[] data = RecordedCopy();
        if (data.Length == 0 || _recInContour == null) return;

        _analysisCts?.Cancel();
        var cts = new CancellationTokenSource();
        _analysisCts = cts;
        var settings = CurrentSettings();
        AnalysisOutText.Text = "With effects:  analysing…";

        try
        {
            var contour = await Task.Run(() =>
            {
                var rendered = VoiceChain.Render(data, SampleRate, settings, cts.Token);
                return PitchTracker.Analyse(rendered, SampleRate, out _);
            }, cts.Token);

            if (cts.IsCancellationRequested) return;

            _recOutContour = contour;
            var st = PitchStats.From(_recOutContour);
            AnalysisOutText.Text = st.HasData
                ? $"With effects:  median {st.MedianHz:0} Hz  ·  range {st.LowHz:0}–{st.HighHz:0} Hz  ·  melody {st.SpreadSemitones:0.0} st  ·  " +
                  $"{st.FeminineShare:P0} of speech in the feminine range"
                : "With effects:  no voiced speech detected.";
            RefreshGraph();
        }
        catch (OperationCanceledException) { /* superseded by a newer run */ }
        catch (Exception ex)
        {
            AnalysisOutText.Text = "With effects:  analysis failed — " + ex.Message;
        }
    }

    // =======================================================================
    // Playback
    // =======================================================================

    void StartPlayback(bool original)
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing recorded yet. Click Record first.");
            return;
        }
        if (_audio == null)
        {
            Status("No audio backend available.");
            return;
        }

        StopPlayback();

        _source = new FloatBufferSampleProvider(data, SampleRate);
        ISampleProvider output;
        if (original)
        {
            _chain = null;
            output = _source;
        }
        else
        {
            _chain = new VoiceChain(_source, CurrentSettings());
            output = _chain.Output;
        }

        try
        {
            _playback = _audio.Play(output, data.Length, _volumeGain);
        }
        catch (Exception ex)
        {
            ClearPlayback();
            Status("Could not start playback: " + ex.Message);
            return;
        }

        _timer.Start();
        UpdateUi();
        Status(original
            ? "Playing the original recording…"
            : "Playing with effects… move the sliders to change the voice live.");
    }

    void ClearPlayback()
    {
        _playback = null;
        _source = null;
        _chain = null;
    }

    void FinishPlayback()
    {
        _playback?.Dispose();
        ClearPlayback();
        if (!_recording && !_monitoring) _timer.Stop();
        UpdateUi();
        RefreshGraph();
        Status("Playback finished. Try another preset, or A/B with “Play original”.");
    }

    void StopPlayback()
    {
        var session = _playback;
        ClearPlayback();
        session?.Dispose();
        if (!_recording && !_monitoring) _timer.Stop();
        UpdateUi();
        RefreshGraph();
        Status("Stopped.");
    }

    // =======================================================================
    // Live monitor
    // =======================================================================

    void StartMonitor()
    {
        if (_monitoring) return;
        try
        {
            if (_audio == null) throw new InvalidOperationException("no audio backend");
            if (!_recording) ClearLive();
            StartMic();

            _liveMic = new LiveMicProvider(SampleRate, 8192);
            _monitorChain = new VoiceChain(_liveMic, CurrentSettings());
            var tap = new PitchTapProvider(_monitorChain.Output,
                (hz, conf) => AddLive(_liveOut, conf >= 0.5f ? hz : 0f));
            _monitorPlayback = _audio.Play(tap, long.MaxValue, _volumeGain);

            _monitoring = true;
            _timer.Start();
            UpdateUi();
            Status("Monitoring live — you hear your voice through the effects. Headphones recommended.");
        }
        catch (Exception ex)
        {
            StopMonitor();
            SetMonitorToggle(false);
            Status("Could not start monitoring: " + ex.Message);
        }
    }

    void StopMonitor()
    {
        _monitorPlayback?.Dispose();
        _monitorPlayback = null;
        _liveMic = null;
        _monitorChain = null;
        _monitoring = false;

        if (!_recording) StopMic();
        if (!_recording && _playback == null) _timer.Stop();
        UpdateUi();
        RefreshGraph();
        Status("Monitoring stopped.");
    }

    void SetMonitorToggle(bool on)
    {
        _suppressMonitorToggle = true;
        MonitorToggle.IsChecked = on;
        _suppressMonitorToggle = false;
    }

    void MonitorToggle_Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ToggleButton.IsCheckedProperty || _initialising) return;
        if (_suppressMonitorToggle) return;

        if (MonitorToggle.IsChecked == true) StartMonitor();
        else StopMonitor();
    }

    // =======================================================================
    // Files
    // =======================================================================

    static readonly FilePickerFileType AudioTypes = new("Audio files")
    {
        Patterns = new[] { "*.wav", "*.mp3", "*.flac", "*.aiff", "*.aif", "*.ogg" },
        MimeTypes = new[] { "audio/wav", "audio/mpeg", "audio/flac", "audio/aiff", "audio/ogg" },
    };

    static readonly FilePickerFileType WavType = new("WAV audio")
    {
        Patterns = new[] { "*.wav" },
        MimeTypes = new[] { "audio/wav" },
    };

    async void OpenButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Open a recording",
                AllowMultiple = false,
                FileTypeFilter = new[] { AudioTypes },
            });

            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
                LoadFile(path);
        }
        catch (Exception ex)
        {
            Status("Could not show the file picker: " + ex.Message);
        }
    }

    void LoadFile(string path)
    {
        if (_audio == null)
        {
            Status("No audio backend available.");
            return;
        }

        try
        {
            float[] data = AudioFiles.Load(path, _audio.Engine);
            StopPlayback();
            lock (_recorded)
            {
                _recorded.Clear();
                _recorded.AddRange(data);
            }
            UpdateUi();
            Status($"Loaded {Path.GetFileName(path)} ({data.Length / (float)SampleRate:0.0} s).");
            AnalyseRecording();
        }
        catch (Exception ex)
        {
            Status("Could not open the file: " + ex.Message);
        }
    }

    async void SaveButton_Click(object? sender, RoutedEventArgs e)
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing to save yet.");
            return;
        }

        if (await PickSaveTarget("Save the original recording", "recording.wav") is not { } path) return;

        try
        {
            AudioFiles.SaveWav(path, data);
            Status("Saved " + path);
        }
        catch (Exception ex)
        {
            Status("Could not save: " + ex.Message);
        }
    }

    async void ExportButton_Click(object? sender, RoutedEventArgs e)
    {
        float[] data = RecordedCopy();
        if (data.Length == 0)
        {
            Status("Nothing to export yet.");
            return;
        }

        var s = CurrentSettings();
        string suggested = $"voice {s.Semitones:+0.0;-0.0;0.0}st res{s.Resonance:0.00} breath{s.Breathiness * 100:0} inton{s.Intonation:0.00}.wav";
        if (await PickSaveTarget("Export with effects", suggested) is not { } path) return;

        ExportButton.IsEnabled = false;
        Status("Exporting…");
        try
        {
            await Task.Run(() => AudioFiles.SaveWav(path, VoiceChain.Render(data, SampleRate, s)));
            Status("Exported " + path);
        }
        catch (Exception ex)
        {
            Status("Export failed: " + ex.Message);
        }
        finally
        {
            UpdateUi();
        }
    }

    async Task<string?> PickSaveTarget(string title, string suggestedName)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = title,
                SuggestedFileName = suggestedName,
                DefaultExtension = "wav",
                FileTypeChoices = new[] { WavType },
                ShowOverwritePrompt = true,
            });
            return file?.TryGetLocalPath();
        }
        catch (Exception ex)
        {
            Status("Could not show the file picker: " + ex.Message);
            return null;
        }
    }

    // =======================================================================
    // Presets & baseline
    // =======================================================================

    void SetBaseline(double hz, string source, bool fromRecording)
    {
        _baselineHz = hz;
        _baselineSource = source;
        _baselineFromRecording = fromRecording;
        UpdateBaselineText();
        UpdateFrequencyReadout();
    }

    void UpdateBaselineText()
    {
        if (BaselineText == null) return;
        BaselineText.Text = _baselineHz is double b
            ? $"Your speaking pitch: {b:0} Hz ({_baselineSource}) — {PitchStats.Zone(b)}"
            : "Your speaking pitch: not measured yet";
    }

    void Preset_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;

        if (key == "natural")
        {
            PitchSlider.Value = 0;
            ResonanceSlider.Value = 100;
            BreathSlider.Value = 0;
            IntonationSlider.Value = 100;
            Status("Natural — all effects off.");
            return;
        }

        var preset = Presets.Find(key);
        if (preset == null) return;

        double baseline = _baselineHz ?? Presets.AssumedBaselineHz;
        float st = Presets.ShiftSemitones(preset, baseline);

        PitchSlider.Value = st;
        ResonanceSlider.Value = Math.Round(preset.Resonance * 100);
        BreathSlider.Value = Math.Round(preset.Breath * 100);
        IntonationSlider.Value = Math.Round(preset.Intonation * 100);

        string reached = $"{baseline * Math.Pow(2, st / 12.0):0} Hz";
        Status(_baselineHz.HasValue
            ? $"{preset.Name}: {baseline:0} Hz → {reached} ({st:+0.0;-0.0} st). Fine-tune with the sliders."
            : $"{preset.Name}: assuming a {Presets.AssumedBaselineHz:0} Hz voice ({st:+0.0;-0.0} st). Record a few sentences so the app can measure your pitch and get it right.");
    }

    // =======================================================================
    // Sliders (update all active effect chains)
    // =======================================================================

    void EffectSlider_Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != RangeBase.ValueProperty) return;
        UpdateEffectTexts();
        ApplySettings();
    }

    void UpdateEffectTexts()
    {
        if (PitchText == null) return; // can fire during InitializeComponent
        PitchText.Text = $"{PitchSlider.Value:+0.0;-0.0;0.0} st";
        ResonanceText.Text = "×" + (ResonanceSlider.Value / 100.0).ToString("0.00");
        BreathText.Text = $"{BreathSlider.Value:0}%";
        IntonationText.Text = "×" + (IntonationSlider.Value / 100.0).ToString("0.00");
    }

    /// <summary>
    /// Recomputes the Hz readouts under the pitch and resonance sliders.
    ///
    /// Pitch: the measured speaking pitch (or a typical 85–255 Hz band when not
    /// measured yet) mapped through the shift ratio.
    /// Resonance: the formant band mapped through the resonance scale (the PSOLA
    /// pitch stage leaves formants in place, so the slider value is what you hear).
    /// </summary>
    void UpdateFrequencyReadout()
    {
        if (PitchHzText == null || ResonanceHzText == null || PitchSlider == null || ResonanceSlider == null) return;

        double pitchRatio = Math.Pow(2.0, PitchSlider.Value / 12.0);
        if (_baselineHz is double b)
        {
            double outHz = b * pitchRatio;
            PitchHzText.Text = $"you {b:0} Hz → {outHz:0} Hz  ({PitchStats.Zone(outHz)})";
        }
        else
        {
            PitchHzText.Text =
                $"{VoiceLowHz:0}–{VoiceHighHz:0} Hz → {VoiceLowHz * pitchRatio:0}–{VoiceHighHz * pitchRatio:0} Hz";
        }

        double net = ResonanceSlider.Value / 100.0;
        ResonanceHzText.Text =
            $"formants {FormantLowHz:0}–{FormantHighHz:0} Hz → {FormantLowHz * net:0}–{FormantHighHz * net:0} Hz";
    }

    void VolumeSlider_Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != RangeBase.ValueProperty || VolumeText == null) return;
        int pct = (int)Math.Round(VolumeSlider.Value);
        VolumeText.Text = pct + "%";
        _volumeGain = (float)Math.Pow(pct / 100.0, 1.6); // perceptual curve
        if (_playback != null) _playback.Volume = _volumeGain;
        if (_monitorPlayback != null) _monitorPlayback.Volume = _volumeGain;
    }

    // =======================================================================
    // Buttons
    // =======================================================================

    void RecordButton_Click(object? sender, RoutedEventArgs e) => StartRecording();
    void PlayButton_Click(object? sender, RoutedEventArgs e) => StartPlayback(original: false);
    void PlayOriginalButton_Click(object? sender, RoutedEventArgs e) => StartPlayback(original: true);

    void StopButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_recording) StopRecording();
        else StopPlayback();
    }

    // =======================================================================
    // UI upkeep
    // =======================================================================

    void OnTimerTick()
    {
        _tick++;

        if (_playback is { Finished: true })
        {
            FinishPlayback();
            return;
        }

        if (_recording)
        {
            int c;
            lock (_recorded) c = _recorded.Count;
            Meter.Value = _level;
            MeterText.Text = $"{c / (float)SampleRate:0.0}s";
            Status(_monitoring
                ? $"● Recording {c / (float)SampleRate:0.0} s   ·   monitoring live"
                : $"● Recording… {c / (float)SampleRate:0.0} s");
        }
        else if (_monitoring)
        {
            Meter.Value = _level;
            MeterText.Text = "mic";
        }
        else if (_playback != null && _source != null && _source.Length > 0)
        {
            double total = _source.Length / (double)SampleRate;
            double pos = _playback.Position / (double)SampleRate;
            Meter.Value = Math.Clamp(_playback.Position / (double)_source.Length, 0, 1);
            MeterText.Text = $"{Math.Min(pos, total):0.0} / {total:0.0}s";
        }

        if (_recording || _monitoring) UpdateLiveAnalysis();
        RefreshGraph();
    }

    void UpdateAnalysisVisibility()
    {
        bool live = _recording || _monitoring;
        LiveText.IsVisible = live;
        AnalysisInText.IsVisible = !live;
        AnalysisOutText.IsVisible = !live;
        if (live && string.IsNullOrEmpty(LiveText.Text)) LiveText.Text = "Live:  speak to see your pitch…";
        if (!live) LiveText.Text = "";
    }

    /// <summary>Live readouts while the microphone is open.</summary>
    void UpdateLiveAnalysis()
    {
        int recent = (int)(2.0 / _hopSeconds);
        var inStats = PitchStats.From(Tail(_liveIn, recent));
        var outStats = _monitoring ? PitchStats.From(Tail(_liveOut, recent)) : default;

        string now = inStats.HasData
            ? $"Live:  you {inStats.MedianHz:0} Hz ({PitchStats.Zone(inStats.MedianHz)})"
            : "Live:  speak to see your pitch…";
        if (outStats.HasData)
            now += $"   →   output {outStats.MedianHz:0} Hz ({PitchStats.Zone(outStats.MedianHz)})";
        if (_monitoring && !_recording) Status("● " + now);
        LiveText.Text = now;

        // Without a recording, calibrate the presets from the live voice
        // (median over the last ~10 s, refreshed about once a second).
        if (!_baselineFromRecording && _tick % 12 == 0)
        {
            var longStats = PitchStats.From(Tail(_liveIn, (int)(10.0 / _hopSeconds)));
            if (longStats.VoicedFrames >= 150)
                SetBaseline(longStats.MedianHz, "live mic", fromRecording: false);
        }
    }

    void RefreshGraph()
    {
        if (Graph == null) return;

        if (_recording || _monitoring)
        {
            int frames = (int)(6.0 / _hopSeconds);
            var input = Tail(_liveIn, frames);
            var output = _monitoring ? Tail(_liveOut, frames) : null;
            // Pad to the full window so the trace scrolls in from the right.
            Graph.SetData(PadLeft(input, frames), output == null ? null : PadLeft(output, frames));
        }
        else if (_recInContour != null)
        {
            double playhead = -1;
            if (_playback != null && _source != null && _source.Length > 0)
            {
                // The output lags the read position by the chain latency and the
                // device queue, so pull the playhead back by about 90 ms.
                double pos = _playback.Position - SampleRate * 0.09;
                playhead = Math.Max(0, pos) / _source.Length;
            }
            Graph.SetData(_recInContour, _recOutContour, playhead);
        }
        else
        {
            Graph.SetData(null, null);
        }
    }

    static float[] PadLeft(float[] a, int length)
    {
        if (a.Length >= length) return a;
        var r = new float[length];
        Array.Copy(a, 0, r, length - a.Length, a.Length);
        return r;
    }

    void UpdateUi()
    {
        int count;
        lock (_recorded) count = _recorded.Count;

        bool playing = _playback != null;
        bool has = count > 0;
        RecordButton.IsEnabled = !_recording && !playing;
        PlayButton.IsEnabled = !_recording && !playing && has;
        PlayOriginalButton.IsEnabled = !_recording && !playing && has;
        StopButton.IsEnabled = _recording || playing;
        OpenButton.IsEnabled = !_recording;
        SaveButton.IsEnabled = !_recording && has;
        ExportButton.IsEnabled = !_recording && has;
        MonitorToggle.IsEnabled = true; // monitoring can be toggled at any time
        UpdateAnalysisVisibility();

        // Clear the meter readout when nothing is driving it, so a stale "mic"
        // or time label does not linger after stopping.
        if (!_recording && !_monitoring && !playing)
        {
            Meter.Value = 0;
            MeterText.Text = "–";
        }
    }

    void Status(string text) => StatusText.Text = text;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _timer.Stop();
        _analysisTimer.Stop();
        _analysisCts?.Cancel();

        _monitorPlayback?.Dispose();
        _monitorPlayback = null;
        StopPlayback();
        StopMic();
        _audio?.Dispose();
        _audio = null;

        base.OnClosing(e);
    }
}
