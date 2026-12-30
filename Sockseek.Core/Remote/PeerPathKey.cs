namespace Sockseek.Core.Models;

/// <summary>
/// Exact, non-normalizing in-memory identity for a peer-owned remote file or directory.
/// </summary>
internal readonly record struct PeerPathKey(string Username, string RemotePath)
{
    /// <summary>By username, then by path.</summary>
    internal static readonly Comparer<PeerPathKey> Order = Comparer<PeerPathKey>.Create((x, y) =>
    {
        int comparison = string.CompareOrdinal(x.Username, y.Username);
        return comparison != 0 ? comparison : string.CompareOrdinal(x.RemotePath, y.RemotePath);
    });
}
