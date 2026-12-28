using Sockseek.Core.Models;

namespace Sockseek.Core.Services;

/// <param name="RemotePath">The peer's path for the file, or a fallback source's name.</param>
/// <param name="DownloadedFolder">The downloaded folder plus the file's
/// subfolders in it; empty for a single file.</param>
public sealed record NameFormatContext(
    string Username,
    string RemotePath,
    IReadOnlyList<string> RelativeDirectoryComponents,
    string FolderName,
    string DownloadedFolder,
    string ItemName,
    string ListFolder,
    string OutputDirectory,
    string JobType,
    string OutputExtension,
    string ExtractorName = "",
    string InputSource = "",
    string ConfigDirectory = "");

public sealed class NameFormatVariableProvider : INameFormatVariableProvider
{
    private static readonly string[] Variables =
    [
        "peer-username", "username", "filename", "slsk-filename",
        "ext",
        "relative-path",
        "foldername", "slsk-foldername", "downloaded-folder", "item-name", "list-folder", "output-dir", "outputdir", "type",
        "extractor", "input", "bindir", "configdir",
    ];

    public static IReadOnlyCollection<string> Supported => Variables;
    public static IReadOnlyCollection<NameFormatVariableDescriptor> Capabilities { get; } =
        Array.AsReadOnly(Variables.Select(name => new NameFormatVariableDescriptor(
            name,
            NameFormatVariableApplicability.Shared,
            NameFormatEvaluationPhase.Placement)).ToArray());

    private readonly NameFormatContext context;

    public NameFormatVariableProvider(NameFormatContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        this.context = context;
    }

    public IReadOnlyCollection<string> SupportedVariables => Variables;
    public IReadOnlyCollection<NameFormatVariableDescriptor> VariableDescriptors => Capabilities;

    public bool TryResolve(string name, out NameFormatVariableValue value)
    {
        value = name switch
        {
            "peer-username" or "username" => Component(context.Username),
            "filename" or "slsk-filename" => Component(FileStem()),
            "ext" => Component(NormalizeExtension(context.OutputExtension)),
            "relative-path" => PathValue(Path.Join([.. context.RelativeDirectoryComponents, FileStem()])),
            "foldername" or "slsk-foldername" => PathValue(context.FolderName),
            "downloaded-folder" => PathValue(context.DownloadedFolder),
            "item-name" => Component(context.ItemName),
            "list-folder" => PathValue(context.ListFolder),
            "output-dir" or "outputdir" => Raw(context.OutputDirectory),
            "type" => Component(context.JobType),
            "extractor" => Component(context.ExtractorName),
            "input" => Component(context.InputSource),
            "bindir" => Raw(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('/', '\\')),
            "configdir" => Raw(context.ConfigDirectory),
            _ => default,
        };
        return Variables.Contains(name, StringComparer.Ordinal);
    }

    private string FileStem() => Path.GetFileNameWithoutExtension(RemoteLeaf(context.RemotePath));

    private static NameFormatVariableValue Component(string value)
        => new(value, NameFormatValueKind.Component);

    private static NameFormatVariableValue PathValue(string value)
        => new(value, NameFormatValueKind.Path);

    private static NameFormatVariableValue Raw(string value)
        => new(value, NameFormatValueKind.Raw);

    /// <summary>A rendered path's components. A format that renders nothing, such as
    /// tags a file lacks, keeps the remote file's name.</summary>
    public static string[] Components(string rendered, string remotePath, string invalidReplacement)
    {
        string[] components = rendered.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (components.Length > 0)
            return components;
        string name = Path.GetFileNameWithoutExtension(RemoteLeaf(remotePath))
            .ReplaceInvalidChars(invalidReplacement).Trim(' ', '.');
        return name.Length > 0
            ? [name]
            : throw new InvalidOperationException("Name format produced an empty output path.");
    }

    /// <summary>A rendered path gets the output extension unless the format places it with {ext}.</summary>
    public static string WithExtension(string format, string rendered, string extension)
        => string.IsNullOrEmpty(extension) || NameFormatRenderer.VariableNames(format).Contains("ext", StringComparer.Ordinal)
            ? rendered
            : rendered + extension;

    /// <summary>The output extension of a remote file: its own name's, else the one the peer reported.
    /// That one is free text, which only counts when it could be part of a file name.</summary>
    public static string RemoteExtension(string remotePath, string? reported)
    {
        string own = Path.GetExtension(RemoteLeaf(remotePath));
        if (own.Length > 0)
            return NormalizeExtension(own);
        return reported == reported?.ReplaceInvalidChars("", windows: true) ? NormalizeExtension(reported) : "";
    }

    public static string RemoteLeaf(string path)
    {
        string normalized = path.Replace('/', '\\').TrimEnd('\\');
        int separator = normalized.LastIndexOf('\\');
        return separator < 0 ? normalized : normalized[(separator + 1)..];
    }

    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return "";
        return extension[0] == '.' ? extension : "." + extension;
    }
}
