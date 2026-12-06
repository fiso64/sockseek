namespace Sockseek.Core.Settings;

/// Controls file transfer behaviour: retries and incomplete-file handling.
public class TransferSettings
{
    /// Maximum number of times to retry downloading before giving up on the item.
    [SettingOption("--Mr", "--retries", "--max-retries")]
    public int MaxDownloadRetries { get; set; } = 10;

    /// Number of extra attempts when an unknown/transient error occurs during download.
    [SettingOption("--uer", "--unknown-error-retries")]
    public int UnknownErrorRetries { get; set; } = 2;

    /// Write directly to the destination during download.
    [SettingOption("--incomplete-ext", Negate = true)]
    public bool NoIncompleteExt { get; set; }

    [SettingOption("--album-track-count-max-retries")]
    public int AlbumTrackCountMaxRetries { get; set; } = 5;
}

/// Controls yt-dlp as a download fallback when a track is not found on Soulseek.
public class YtDlpSettings
{
    /// When true, fall back to yt-dlp for tracks not found on Soulseek.
    [SettingOption("--yd", "--yt-dlp-fallback")]
    public bool UseYtdlp { get; set; }

    public const string DefaultArgument = "\"{id}\" -f bestaudio/best -o \"{savepath-noext}.%(ext)s\" -x";

    /// Command-line arguments passed to yt-dlp. Supports {id} and {savepath-noext} placeholders.
    /// Unset uses <see cref="DefaultArgument"/>.
    [SettingOption("--yda", "--yt-dlp-argument", Formatter = nameof(FormatArgument))]
    public string? YtdlpArgument { get; set; }

    private static string FormatArgument(string? argument) => string.IsNullOrEmpty(argument) ? DefaultArgument : argument;
}
