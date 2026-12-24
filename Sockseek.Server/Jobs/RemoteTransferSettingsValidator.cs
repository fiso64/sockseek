using Sockseek.Api;
using Sockseek.Core.Services;

namespace Sockseek.Server;

/// <summary>
/// Validates settings given with an ordinary remote transfer itself. Music settings it
/// inherits may coexist with it, but a caller must not attach ones it would ignore.
/// </summary>
public static class RemoteTransferSettingsValidator
{
    public static void ValidateExplicitPatch(
        DownloadSettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ValidateExplicitNameFormat(patch);

        var invalid = new List<string>();
        if (patch.Search != null)
            invalid.Add("Search");
        if (patch.Skip is { } skip)
        {
            // Exact remote jobs support only path-based skip-existing. The
            // remaining options depend on music indexes, search, or tags.
            if (skip.SkipNotFound != null) invalid.Add("Skip.SkipNotFound");
            if (skip.SkipMusicDirs != null) invalid.Add("Skip.SkipMusicDirs");
            if (skip.SkipMatch != null) invalid.Add("Skip.SkipMatch");
            if (skip.SkipCheck != null) invalid.Add("Skip.SkipCheck");
        }
        if (patch.Preprocess != null) invalid.Add("Preprocess");
        if (patch.Spotify != null) invalid.Add("Spotify");
        if (patch.YouTube != null) invalid.Add("YouTube");
        if (patch.YtDlp != null) invalid.Add("YtDlp");
        if (patch.Csv != null) invalid.Add("Csv");
        if (patch.Bandcamp != null) invalid.Add("Bandcamp");
        if (patch.Extraction is { } extraction
            && (extraction.Input != null
                || extraction.InputType != null
                || extraction.MaxTracks != null
                || extraction.Offset != null
                || extraction.Reverse != null
                || extraction.RemoveTracksFromSource != null
                || extraction.RequestedMode is ExtractionMode.Song or ExtractionMode.Album
                || extraction.UpgradeToAlbum != null
                || extraction.SetAlbumMinTrackCount != null
                || extraction.SetAlbumMaxTrackCount != null
                || extraction.Appearances != null
                || extraction.ReleaseTypes != null))
        {
            invalid.Add("Extraction");
        }

        if (patch.Transfer is { MaxDownloadRetries: not null }) invalid.Add("Transfer.MaxDownloadRetries");
        if (patch.Transfer is { AlbumTrackCountMaxRetries: not null }) invalid.Add("Transfer.AlbumTrackCountMaxRetries");
        if (patch.Output is { } output)
        {
            if (output.WritePlaylist != null) invalid.Add("Output.WritePlaylist");
            if (output.WriteIndex != null) invalid.Add("Output.WriteIndex");
            if (output.M3uFilePath != null) invalid.Add("Output.M3uFilePath");
            if (output.IndexFilePath != null) invalid.Add("Output.IndexFilePath");
            if (output.IncompleteAlbumAction != null) invalid.Add("Output.IncompleteAlbumAction");
        }

        if (invalid.Count > 0)
        {
            throw new ArgumentException(
                $"The following settings do not apply to an ordinary remote transfer: {string.Join(", ", invalid.Distinct())}.",
                nameof(patch));
        }
    }

    /// <summary>
    /// Remote files know fewer name variables than songs. Among songs they fall back to the default
    /// format; a format asked for when there is nothing but remote files is a mistake to report.
    /// </summary>
    public static void ValidateExplicitNameFormat(DownloadSettingsPatchDto? patch)
    {
        if (patch?.Output?.NameFormat is not { } format)
            return;

        NameFormatRenderer.ValidateVariables(format, NameFormatVariableProvider.Supported);
    }
}
