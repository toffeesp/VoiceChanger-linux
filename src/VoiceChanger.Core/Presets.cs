using VoiceChanger.Audio;

namespace VoiceChanger.Core;

/// <summary>
/// One of the built-in voice presets. The pitch shift is not stored: it is
/// computed from the speaker's own measured pitch so the preset lands on
/// <see cref="TargetHz"/> whoever is speaking.
/// </summary>
public sealed record VoicePreset(
    string Key,
    string Name,
    double TargetHz,
    float Resonance,
    float Breath,
    float Intonation,
    string Hint);

/// <summary>
/// The preset table, shared by the desktop app and the command line tool.
/// Targets follow common voice-training figures: average adult female speaking
/// F0 is roughly 180-230 Hz, and female formants sit ~15-20 % above male ones.
/// </summary>
public static class Presets
{
    /// <summary>Used until a recording or the live microphone has been measured.</summary>
    public const double AssumedBaselineHz = 115.0;

    public const float PitchMin = -12f;
    public const float PitchMax = 16f;

    public static readonly VoicePreset[] All =
    {
        new("androgynous", "Androgynous", 165, 1.08f, 0.10f, 1.10f,
            "≈165 Hz · resonance ×1.08 · a little breath"),
        new("feminine", "Feminine", 200, 1.16f, 0.25f, 1.25f,
            "≈200 Hz · resonance ×1.16 · light breath · livelier melody"),
        new("soft", "Soft & breathy", 195, 1.14f, 0.45f, 1.20f,
            "≈195 Hz · resonance ×1.14 · breathy"),
        new("bright", "Bright", 225, 1.22f, 0.20f, 1.35f,
            "≈225 Hz · resonance ×1.22 · expressive melody"),
    };

    public static VoicePreset? Find(string key) =>
        All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Semitones needed to move <paramref name="baselineHz"/> to the preset target.</summary>
    public static float ShiftSemitones(VoicePreset preset, double baselineHz)
    {
        if (baselineHz <= 0) baselineHz = AssumedBaselineHz;
        double st = 12.0 * Math.Log2(preset.TargetHz / baselineHz);
        return (float)Math.Clamp(Math.Round(st, 1), PitchMin, PitchMax);
    }

    /// <summary>The settings a preset stands for at a given speaking pitch.</summary>
    public static VoiceSettings Settings(VoicePreset preset, double baselineHz) => new(
        ShiftSemitones(preset, baselineHz),
        preset.Resonance,
        preset.Breath,
        preset.Intonation);

    /// <summary>All effects off.</summary>
    public static VoiceSettings Neutral => new(0f, 1f, 0f, 1f);
}
