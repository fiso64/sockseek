using Sockseek.Api;
using Sockseek.Core.Services;

namespace Sockseek.Core.Settings;

/// Controls where and how results are written.
public class OutputSettings
{
    /// null resolves to Directory.GetCurrentDirectory() at bind time.
    [SettingOption("-o", Parser = nameof(ParseLegacyOutputDirectory))]
    [SettingOption("-p", "--path", "--parent", "--output-dir")]
    public string? ParentDir { get; set; }

    private static string ParseLegacyOutputDirectory(string value, string flag)
    {
        if (int.TryParse(value.Replace("_", ""), out _))
            throw new Exception(
                $"Input error: '-o {value}' looks like the old short form for '--offset {value}'. " +
                $"'-o' now means '--output-dir'. Use '--offset {value}' to skip tracks, or " +
                $"'-o ./{value}' if you really want to download into a '{value}' subdirectory of the current directory.");
        return value;
    }

    /// Files keep their names, and an album or folder its tree, inside any enclosing list folders.
    public const string DefaultNameFormat = "{list-folder}/{downloaded-folder}/{filename}";

    /// A blank value, or "auto", selects the default format.
    [SettingOption("--nf", "--name-format")]
    public string NameFormat
    {
        get;
        set => field = string.IsNullOrWhiteSpace(value) || value.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? DefaultNameFormat : value.Trim();
    } = DefaultNameFormat;

    /// A format that reads the downloaded file (its tags or local path) places it once it is
    /// in, from a staging folder. Any other format names the final path before the download.
    public bool PlacesAfterDownload => FileManager.ReadsDownloadedFile(NameFormat);

    [SettingOption("--irs", "--invalid-replace-str")]
    public string InvalidReplaceStr { get; set; } = " ";

    [SettingOption("--wp", "--write-playlist")]
    public bool WritePlaylist { get; set; }

    [SettingOption("--pp", "--playlist-path", PerInvocation = true)]
    public string? M3uFilePath { get; set; }

    /// Null selects the default for the input; an explicit path also enables indexing.
    [SettingOption("--wi", "--write-index")]
    public bool? WriteIndex { get; set; }

    /// Null selects the default place. An empty path is no index: none is read or written.
    [SettingOption("--ip", "--index-path")]
    public string? IndexFilePath { get; set; }

    /// Controls what happens to completed files when another file in the album fails.
    /// Unset (auto) keeps hand-picked folders and moves the rest to {ParentDir}/failed.
    [SettingOption("--iaa", "--incomplete-album-action", Parser = nameof(ParseIncompleteAlbumAction), Formatter = nameof(FormatIncompleteAlbumAction))]
    public IncompleteAlbumActionSettings IncompleteAlbumAction { get; set; } = new();

    private static IncompleteAlbumActionSettings ParseIncompleteAlbumAction(string value, string flag)
    {
        string text = value.Trim();
        var action = new IncompleteAlbumActionSettings();
        if (text.StartsWith("move:", StringComparison.OrdinalIgnoreCase))
        {
            action.Kind = IncompleteAlbumActionKind.Move;
            action.Path = text["move:".Length..].Trim();
            if (action.Path.Length == 0)
                throw new Exception($"Input error: Option '{flag}' requires a path for move:<path>");
        }
        else
        {
            action.Kind = text.ToLowerInvariant() switch
            {
                "auto" => null,
                "move" => IncompleteAlbumActionKind.Move,
                "delete" => IncompleteAlbumActionKind.Delete,
                "keep" => IncompleteAlbumActionKind.Keep,
                _ => throw new Exception($"Input error: Invalid incomplete album action '{value}' for '{flag}'"),
            };
        }
        return action;
    }

    private static string FormatIncompleteAlbumAction(IncompleteAlbumActionSettings action) => action.Kind switch
    {
        IncompleteAlbumActionKind.Delete => "delete",
        IncompleteAlbumActionKind.Keep => "keep",
        IncompleteAlbumActionKind.Move => action.Path is { } path ? "move:" + path : "move",
        _ => "auto",
    };

    [SettingOption("--oc", "--on-complete", ListSyntax = OptionListSyntax.SingleItem)]
    [SettingValidation(typeof(OnCompleteExecutor), nameof(OnCompleteExecutor.ValidateCommands))]
    public List<string>? OnComplete { get; set; }
}

public class IncompleteAlbumActionSettings
{
    public IncompleteAlbumActionKind? Kind { get; set; }

    /// Used when Kind is Move. Null means {ParentDir}/failed.
    public string? Path { get; set; }
}

public sealed record ResolvedIncompleteAlbumAction(IncompleteAlbumActionKind Kind, string? Path);
