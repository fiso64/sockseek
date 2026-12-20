using System.Text;
using Sockseek.Api;
using Sockseek.Core;

namespace Sockseek.Server.Wishlists;

/// <summary>A wishlist written as a list file: its notes as comments, then what is still wanted.</summary>
internal static class WishlistExportFile
{
    // Also tells an export from a file of the user's own, which is never overwritten.
    private const string Mark = "# Exported by Sockseek.";

    public static string Render(string notes, IEnumerable<JobDraftDto> wanted)
    {
        var text = new StringBuilder($"{Mark} Changes to this file are overwritten.\n\n");
        if (notes.Length > 0)
        {
            foreach (string line in notes.ReplaceLineEndings("\n").Split('\n')) text.Append($"# {line}".TrimEnd()).Append('\n');
            text.Append('\n');
        }
        foreach (string line in wanted.Select(Line).OfType<string>()) text.Append(line).Append('\n');
        return text.ToString();
    }

    private static string? Line(JobDraftDto job) => job switch
    {
        SongJobDraftDto song => Query("s:", song.SongQuery.Artist, "title", song.SongQuery.Title),
        AlbumJobDraftDto album => Query("a:", album.AlbumQuery.Artist, "album", album.AlbumQuery.Album),
        // A source not read yet. An upload has no address to write.
        ExtractJobDraftDto { InputText: null, Input.Length: > 0 } source => Plain(source.Input),
        _ => null,
    };

    private static string? Query(string prefix, string? artist, string nameKey, string? name)
    {
        artist = Plain(artist);
        name = Plain(name);
        if (artist.Length == 0 && name.Length == 0) return null;
        // "Artist - Name" splits at its first dash, so anything that would split elsewhere names its parts.
        if (name.Length > 0 && !(artist.Length > 0 ? artist : name).Contains(" - "))
            return prefix + (artist.Length > 0 ? $"{artist} - {name}" : name);
        return prefix + string.Join(", ", new[] { (Key: "artist", Value: artist), (Key: nameKey, Value: name) }
            .Where(part => part.Value.Length > 0).Select(part => $"{part.Key}={part.Value}"));
    }

    // Quotes and repeated spaces separate fields in a list file, and a quote cannot be escaped.
    private static string Plain(string? text)
        => string.Join(' ', (text ?? "").Replace('"', '\'').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Replaces the file in one step, unless it has this text already.</summary>
    /// <exception cref="IOException">It cannot be written, or is not an export.</exception>
    public static void Write(string path, string text)
    {
        if (File.Exists(path))
        {
            // Only an export is read whole: the path may name a file of any size.
            if (new FileInfo(path).Length > 0 && !IsExport(path))
                throw new IOException($"'{path}' already exists and was not exported by Sockseek, so it is left as it is. Choose another path, or move the file away.");
            if (File.ReadAllText(path) == text) return;
        }
        Utils.WriteAtomically(path, stream => stream.Write(Encoding.UTF8.GetBytes(text)));
    }

    private static bool IsExport(string path)
    {
        using var reader = new StreamReader(path);
        var start = new char[Mark.Length];
        return reader.ReadBlock(start) == start.Length && start.AsSpan().SequenceEqual(Mark);
    }
}
