using System.Text;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

public sealed record FilePlacement(
    PeerFileTarget Target,
    RelativeOutputPath RelativePath,
    string OutputPath);

/// <summary>
/// Resolves ordinary remote-transfer destinations without interpreting files as music.
/// Every result is sanitized and proven to remain below the configured parent.
/// </summary>
public sealed class PlacementPlanner(OutputScope outputScope)
{
    public FilePlacement PlanFile(
        PeerFileTarget target,
        RelativeOutputPath relativePath,
        OutputSettings output)
        => PlanFile(target, relativePath, output, settings: null);

    public FilePlacement PlanFile(
        PeerFileTarget target,
        RelativeOutputPath relativePath,
        DownloadSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return PlanFile(target, relativePath, settings.Output, settings);
    }

    private FilePlacement PlanFile(
        PeerFileTarget target,
        RelativeOutputPath relativePath,
        OutputSettings output,
        DownloadSettings? settings)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(relativePath);
        ArgumentNullException.ThrowIfNull(output);

        string parent = Path.GetFullPath(OutputScope.OutputParentDir(output));
        var directories = relativePath.Components.Take(relativePath.Components.Count - 1).ToArray();
        var plannedRelative = RenderRelativePath(
            target,
            directories,
            folderName: RemoteLeaf(RemoteDirectory(target.Filename)),
            albumFolder: Path.Join(directories),
            itemName: Path.GetFileNameWithoutExtension(RemoteLeaf(target.Filename)),
            listFolder: outputScope.ListFolder,
            jobType: "RemoteFile",
            parent,
            output,
            settings);
        string path = ResolveContainedPath(parent, plannedRelative.Components, output.InvalidReplaceStr);
        return new FilePlacement(target, ToRelativePath(parent, path), path);
    }

    public IReadOnlyList<FilePlacement> PlanDirectory(
        DirectoryTransferPlan plan,
        OutputSettings output)
        => PlanDirectory(plan, output, settings: null);

    /// <param name="selection">Interactive selections settle filename collisions
    /// after transfer, from the finished bytes, instead of numbering them up front.</param>
    public IReadOnlyList<FilePlacement> PlanDirectory(
        DirectoryTransferPlan plan,
        DownloadSettings settings,
        bool selection = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return PlanDirectory(plan, settings.Output, settings, selection);
    }

    private IReadOnlyList<FilePlacement> PlanDirectory(
        DirectoryTransferPlan plan,
        OutputSettings output,
        DownloadSettings? settings,
        bool selection = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(output);

        string parent = Path.GetFullPath(OutputScope.OutputParentDir(output));
        // A selected folder keeps its name; individually selected files land flat.
        string selectedFolder = plan.RepresentsDirectorySelection ? plan.DisplayRoot : "";
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffixByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var placements = new List<FilePlacement>(plan.Entries.Count);

        foreach (var entry in plan.Entries)
        {
            var components = RenderRelativePath(
                entry.Target,
                entry.RelativeDirectoryComponents,
                Path.Join([plan.DisplayRoot, .. entry.RelativeDirectoryComponents]),
                Path.Join([selectedFolder, .. entry.RelativeDirectoryComponents]),
                plan.DisplayRoot,
                outputScope.ListFolder,
                "RemoteDirectory",
                parent,
                output,
                settings).Components;

            string resolved = ResolveContainedPath(parent, components, output.InvalidReplaceStr);
            if (!selection)
                resolved = Utils.ResolvePathCollision(resolved, path => occupied.Add(CollisionKey(path)), nextSuffixByPath);
            placements.Add(new FilePlacement(entry.Target, ToRelativePath(parent, resolved), resolved));
        }

        return placements.AsReadOnly();
    }

    private static string ResolveContainedPath(
        string parent,
        IEnumerable<string> logicalComponents,
        string replacement)
    {
        string[] safe = logicalComponents.Select(component => SafeComponent(component, replacement)).ToArray();
        if (safe.Length == 0)
            throw new InvalidOperationException("An output path must contain at least one component.");

        string path = Path.GetFullPath(Path.Combine([parent, .. safe]));
        if (!Utils.IsInDirectory(path, parent, strict: true))
            throw new InvalidOperationException("The resolved output path escapes its configured parent.");
        return path;
    }

    private static string SafeComponent(string component, string replacement)
    {
        // Use one portable destination contract regardless of the daemon host.
        // A share downloaded on Linux may later be accessed from Windows, and
        // collision suffixes must not change with the test/runtime platform.
        string safe = component.ReplaceInvalidChars(replacement, windows: true).Trim(' ', '.');
        if (safe.Length == 0 || safe is "." or "..")
            safe = "_";

        string stem = Path.GetFileNameWithoutExtension(safe);
        if (WindowsReservedNames.Contains(stem))
            safe += "_";
        return Utils.FitPathComponent(safe);
    }

    private static string CollisionKey(string path)
        => path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Normalize(NormalizationForm.FormC);

    private static RelativeOutputPath ToRelativePath(string parent, string path)
    {
        string relative = Path.GetRelativePath(parent, path);
        return new RelativeOutputPath(relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries));
    }

    private static RelativeOutputPath RenderRelativePath(
        PeerFileTarget target,
        IReadOnlyList<string> relativeDirectoryComponents,
        string folderName,
        string albumFolder,
        string itemName,
        string listFolder,
        string jobType,
        string outputParent,
        OutputSettings output,
        DownloadSettings? settings)
    {
        string extension = NameFormatVariableProvider.RemoteExtension(target.Filename, target.Extension);
        var context = new NameFormatContext(
            target.Username,
            target.Filename,
            relativeDirectoryComponents,
            folderName,
            albumFolder,
            itemName,
            listFolder,
            outputParent,
            jobType,
            extension,
            settings?.Extraction.InputType.ToInputName() ?? "",
            settings?.Extraction.Input ?? "",
            settings?.RuntimePathContext.ConfigDir ?? "");
        string rendered = NameFormatRenderer.Render(
            output.NameFormat,
            output.InvalidReplaceStr,
            new NameFormatVariableProvider(context),
            rejectUnsupportedVariables: true);
        string[] components = NameFormatVariableProvider.Components(rendered, target.Filename, output.InvalidReplaceStr);
        components[^1] = NameFormatVariableProvider.WithExtension(output.NameFormat, components[^1], extension);
        return new RelativeOutputPath(components);
    }

    private static string RemoteLeaf(string filename) => NameFormatVariableProvider.RemoteLeaf(filename);

    private static string RemoteDirectory(string filename)
    {
        string normalized = filename.Replace('/', '\\').TrimEnd('\\');
        int separator = normalized.LastIndexOf('\\');
        return separator < 0 ? "" : normalized[..separator];
    }

    private static readonly HashSet<string> WindowsReservedNames = new(
        ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"],
        StringComparer.OrdinalIgnoreCase);
}
