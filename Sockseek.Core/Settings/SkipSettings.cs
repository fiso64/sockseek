using Sockseek.Api;

namespace Sockseek.Core.Settings;

/// Controls when and how already-downloaded items are skipped.
public class SkipSettings
{
    [SettingOption("--se", "--skip-existing")]
    public bool SkipExisting { get; set; } = true;

    [SettingOption("--snf", "--skip-not-found")]
    public bool SkipNotFound { get; set; }

    [SettingOption("--skip-check")]
    public SkipCheck SkipCheck { get; set; } = SkipCheck.Off;
}
