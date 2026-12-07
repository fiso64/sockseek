using System.Diagnostics.CodeAnalysis;
using Sockseek.Core.Models;

namespace Sockseek.Core.PeerBrowsing;

/// <summary>
/// Shared browse-wire path parsing for disk-backed daemon artifacts and the
/// one-shot directory fallback. Display normalization is deliberately separate.
/// </summary>
public static class PeerBrowsePath
{
    public static string NormalizeDirectoryIdentity(string wirePath)
        => TryNormalizeDirectoryIdentity(wirePath, out string? identity)
            ? identity
            : throw Invalid("directory path");

    /// <summary>
    /// A folder path made of real names: not relative, without empty, "." or ".."
    /// parts, which no file system holds and which would escape a download folder.
    /// </summary>
    public static bool TryNormalizeDirectoryIdentity(string wirePath, [NotNullWhen(true)] out string? identity)
    {
        identity = null;
        string normalized = wirePath.Replace('/', '\\');
        if (normalized.Length == 0 || normalized[0] == '\\')
            return false;
        foreach (var range in normalized.AsSpan().Split('\\'))
        {
            ReadOnlySpan<char> component = normalized.AsSpan(range);
            if (component.IsEmpty || component is "." or "..")
                return false;
        }
        if (!PeerIdentityValidator.IsValidRemotePath(normalized))
            return false;
        identity = normalized;
        return true;
    }

    /// <summary>
    /// Places a file listed in a browse folder. Fails for a name that cannot be
    /// told apart from a path in another folder, such as one holding a backslash
    /// after its encoding was misread.
    /// </summary>
    public static bool TryResolveFile(
        string directoryIdentity,
        string directoryWirePath,
        string fileWireName,
        out PeerBrowseFilePath path)
    {
        ArgumentException.ThrowIfNullOrEmpty(directoryIdentity);
        ArgumentException.ThrowIfNullOrEmpty(directoryWirePath);
        path = default;
        if (string.IsNullOrEmpty(fileWireName))
            return false;

        string normalizedFilename = fileWireName.Replace('/', '\\');
        string identityFilename;
        string wireFilename;
        if (normalizedFilename.Contains('\\'))
        {
            // Some peers list a file by its full path rather than its name.
            string prefix = directoryIdentity + "\\";
            if (!normalizedFilename.StartsWith(prefix, StringComparison.Ordinal)
                || normalizedFilename[prefix.Length..].Contains('\\'))
            {
                return false;
            }
            identityFilename = normalizedFilename;
            wireFilename = fileWireName;
        }
        else
        {
            identityFilename = directoryIdentity + "\\" + normalizedFilename;
            wireFilename = directoryWirePath + "\\" + fileWireName;
        }

        if (!PeerIdentityValidator.IsValidRemotePath(wireFilename)
            || !PeerIdentityValidator.IsValidRemotePath(identityFilename))
            return false;
        string leaf = identityFilename[(identityFilename.LastIndexOf('\\') + 1)..];
        path = new PeerBrowseFilePath(identityFilename, wireFilename, leaf);
        return true;
    }

    /// <summary>A listed extension, or none when the peer sent text that is not one.</summary>
    public static string? FileExtension(string wireExtension)
        => PeerIdentityValidator.IsValidRemotePath(wireExtension) ? wireExtension : null;

    public static bool IsSameOrDescendant(string candidate, string root)
        => StringComparer.Ordinal.Equals(candidate, root)
           || IsDescendant(candidate, root);

    public static bool IsDescendant(string candidate, string root)
        => candidate.Length > root.Length
           && candidate.StartsWith(root, StringComparison.Ordinal)
           && candidate[root.Length] == '\\';

    public static string ToDisplayPath(string identityPath)
        => string.Join('\\', identityPath.Split('\\').Select(PeerIdentityValidator.ToDisplayText));

    public static string Leaf(string identityPath)
    {
        int separator = identityPath.LastIndexOf('\\');
        return separator < 0 ? identityPath : identityPath[(separator + 1)..];
    }

    private static PeerBrowseProtocolException Invalid(string detail)
        => new($"The peer returned an invalid browse response: invalid {detail}.");
}

public readonly record struct PeerBrowseFilePath(
    string IdentityFilename,
    string WireFilename,
    string LeafName);
