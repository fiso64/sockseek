using Sockseek.Api;

namespace Sockseek.Core.Settings;

/// Controls when and how already-downloaded items are skipped. Inputs that keep an
/// index skip what it records; folders are checked only when listed here.
public class SkipSettings
{
    [SettingOption("--se", "--skip-existing")]
    public bool SkipExisting { get; set; } = true;

    [SettingOption("--snf", "--skip-not-found")]
    public bool SkipNotFound { get; set; }

    [SettingOption("--smd", "--skip-music-dir", ListSyntax = OptionListSyntax.SingleItem)]
    public string[] SkipMusicDirs { get; set; } = [];

    [SettingOption("--skip-match")]
    public SkipMatch SkipMatch { get; set; } = SkipMatch.Name;

    [SettingOption("--skip-check")]
    public SkipCheck SkipCheck { get; set; } = SkipCheck.Off;
}
