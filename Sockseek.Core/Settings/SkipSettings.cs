using Sockseek.Api;

namespace Sockseek.Core.Settings;

/// Controls when and how already-downloaded tracks are skipped.
public class SkipSettings
{
    [SettingOption("--se", "--skip-existing")]
    public bool SkipExisting { get; set; } = true;

    [SettingOption("--snf", "--skip-not-found")]
    public bool SkipNotFound { get; set; }

    [SettingOption("--smod", "--skip-mode-output-dir")]
    public SkipMode SkipMode { get; set; } = SkipMode.Index;

    [SettingOption("--smd", "--skip-music-dir")]
    public string? SkipMusicDir { get; set; }

    // The music directory has no index of its own, so it takes every skip mode but that one.
    [SettingOption("--smmd", "--skip-mode-music-dir", Parser = nameof(ParseMusicSkipMode))]
    public SkipMode SkipModeMusicDir { get; set; } = SkipMode.Name;

    private static SkipMode ParseMusicSkipMode(string value, string flag)
        => SettingParser.Parse(value, typeof(SkipMode), flag) is SkipMode mode and not SkipMode.Index ? mode
            : throw new Exception($"Input error: Invalid skip mode '{value}' for '{flag}'");

    [SettingOption("--scc", "--skip-check-cond")]
    public bool SkipCheckCond { get; set; }

    [SettingOption("--scpc", "--skip-check-pref-cond")]
    public bool SkipCheckPrefCond { get; set; }
}
