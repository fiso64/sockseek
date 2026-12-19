using System.Text.RegularExpressions;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Sharing;

/// <summary>
/// What one share configuration covers: its folders, less the excluded
/// directories and filtered paths. The scanner builds a catalog from it, and
/// uploads ask it again, because a catalog outlives the settings it was scanned
/// under until the next scan is published.
/// </summary>
public sealed class ShareScope
{
    private readonly ShareRootSettings[] roots;
    private readonly HashSet<string> excludedDirectories;
    private readonly Regex[] filters;

    public ShareScope(SharingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        roots = [.. settings.Roots];
        excludedDirectories = new HashSet<string>(
            settings.ExcludedDirectories.Select(Path.GetFullPath),
            LocalPathComparer);
        filters = settings.Filters.Select(SharingSettingsValidator.CompileFilter).ToArray();
    }

    public bool IsExcludedDirectory(string localPath)
        => excludedDirectories.Contains(Path.GetFullPath(localPath));

    public bool IsFiltered(string remotePath)
    {
        foreach (var filter in filters)
        {
            // A timeout intentionally escapes: the caller fails its scan or request.
            if (filter.IsMatch(remotePath))
                return true;
        }
        return false;
    }

    /// <summary>Whether a file of an earlier scan is still shared under this configuration.</summary>
    public bool Covers(ShareCatalogResolvedFile resolved)
    {
        ArgumentNullException.ThrowIfNull(resolved);
        ShareCatalogRoot root = resolved.Root;
        if (!roots.Any(configured => LocalPathComparer.Equals(configured.LocalPath, root.LocalPath)
                && StringComparer.Ordinal.Equals(configured.EffectiveAlias, root.Alias)))
            return false;

        return CoversDirectory(root.LocalPath, root.Alias, Path.GetDirectoryName(resolved.File.RelativePath) ?? "")
            && !IsFiltered(resolved.File.RemotePath);
    }

    /// <summary>
    /// Whether a directory below a shared folder is still scanned. The scan
    /// stops at an excluded or filtered directory, so its parents count too.
    /// </summary>
    public bool CoversDirectory(string rootPath, string alias, string relative)
    {
        for (string? directory = relative; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (IsExcludedDirectory(Path.Combine(rootPath, directory))
                || IsFiltered(CombineRemote(alias, directory)))
                return false;
        }
        return true;
    }

    public static string CombineRemote(string alias, string relative)
        => relative.Length == 0
            ? alias
            : $"{alias}\\{ToRemoteSeparators(relative)}";

    public static string ToRemoteSeparators(string path)
        => path.Replace(Path.DirectorySeparatorChar, '\\')
            .Replace(Path.AltDirectorySeparatorChar, '\\');

    internal static StringComparer LocalPathComparer
        => OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
}
