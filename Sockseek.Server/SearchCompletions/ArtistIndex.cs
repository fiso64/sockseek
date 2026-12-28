using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Extractors;
using Sockseek.Core.Services;

namespace Sockseek.Server.SearchCompletions;

/// <summary>
/// An artist's albums and songs from the index relations: relations.db, which says which rows of
/// index.db and long-tail.db belong to an artist, and recent.db, which says so of its own newer rows.
/// Nothing leaves the daemon.
/// </summary>
/// <remarks>
/// A reference is twice a row's rank in index.db, or twice its rank in long-tail.db plus one.
/// A song has one album, the artist's own release of it where there is one, so a song whose
/// album is not the artist's came out on someone else's release only. Releases spell songs and
/// credits in different ways though, and each spelling is a row, so <see cref="SongKey"/> tells songs apart.
/// </remarks>
public sealed partial class ArtistIndex(string directory) : IArtistCatalogue
{
    private const string VariousArtists = "Various Artists";
    private static readonly (string Name, string File)[] Files = [("standard", "index.db"), ("tail", "long-tail.db")];
    // A remix that is in the title and on none of the artist's releases is someone else's work.
    [GeneratedRegex(@"[(\[][^)\]]*\b(remix|rmx|mix|edit|rework|bootleg|refix|flip|dub|mashup)\b[^)\]]*[)\]]", RegexOptions.IgnoreCase)]
    private static partial Regex RemixNote();
    [GeneratedRegex(@"\s*(?:[,;&/+]|\b(?:and|with|vs|x|feat|ft|featuring)\b).*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OtherArtists();

    /// <summary>A row's reference by its file and rank; null in a file the relations do not cover.</summary>
    internal static long? Reference(string path, long rank)
        => Array.FindIndex(Files, file => file.File == Path.GetFileName(path)) is >= 0 and int bit ? rank * 2 + bit : null;

    /// <summary>The MusicBrainz IDs of the artists referred to; none while the relations are not installed.</summary>
    internal async Task<Dictionary<long, Guid>> IdentifyAsync(IReadOnlyCollection<long> references, CancellationToken cancellationToken)
    {
        var ids = new Dictionary<long, Guid>();
        try
        {
            await using SqliteConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            command.CommandText = $"SELECT ref, mbid FROM artist WHERE ref IN ({string.Join(',', references)})";
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                ids[reader.GetInt64(0)] = new Guid(Convert.ToHexString((byte[])reader.GetValue(1)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or SqliteException) { }
        return ids;
    }

    // relations.db with the files its references are into attached as standard and tail.
    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        string relations = Path.Combine(directory, "relations.db");
        if (!File.Exists(relations) || Files.Any(file => !File.Exists(Path.Combine(directory, file.File))))
            throw new InvalidOperationException("A MusicBrainz artist needs the index relations, which are not installed. Turn on index-relations in the server's settings and wait for their download.");
        // The attached files stay with the connection, so it is not one to pool.
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = relations, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteCommand command = connection.CreateCommand();
            foreach ((string name, string file) in Files)
            {
                command.CommandText = $"ATTACH $path AS {name}";
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$path", Path.Combine(directory, file));
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            command.Parameters.Clear();
            // While an update is half installed the references would name other rows. Ranks count from one without gaps.
            command.CommandText = string.Join(" UNION ALL ", Files.Select((file, bit) => $"""
                SELECT 1 FROM base b WHERE b.file = {bit} AND (b.artists, b.albums, b.tracks) IS NOT (
                    (SELECT coalesce(max(rank), 0) FROM {file.Name}.artist), (SELECT coalesce(max(rank), 0) FROM {file.Name}.album),
                    (SELECT coalesce(max(rank), 0) FROM {file.Name}.track))
                """)) + " UNION ALL SELECT 1 WHERE (SELECT count(*) FROM base) != 2";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                throw new InvalidOperationException("The index relations are being updated. Try again once they have downloaded.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ArtistReleases?> ReadAsync(Guid artistId, ArtistReleasesRequest request, CancellationToken cancellationToken = default)
    {
        await using SqliteConnection connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = connection.CreateCommand();
        byte[] mbid = Convert.FromHexString(artistId.ToString("N"));
        command.CommandText = "SELECT ref FROM artist WHERE mbid = $mbid";
        command.Parameters.AddWithValue("$mbid", mbid);
        long? artist = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as long?;
        // Where the artist's albums or tracks are found: the base files through relations.db's references,
        // and recent.db, which names its own rows' artists.
        var sources = new List<(string File, string Relation, string Rank, string Where)>();
        if (artist is { } reference)
        {
            command.Parameters.AddWithValue("$artist", reference);
            sources.AddRange(Files.Select((file, bit) => (file.Name, "main.artist_{0}", "r.{0} >> 1", $"r.artist = $artist AND r.{{0}} & 1 = {bit}")));
        }
        string recent = Path.Combine(directory, "recent.db");
        if (File.Exists(recent))
        {
            command.CommandText = "ATTACH $path AS recent";
            command.Parameters.AddWithValue("$path", recent);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            sources.Add(("recent", "recent.artist_{0}", "r.{0}", "r.artist = $mbid"));
        }
        command.CommandText = artist is null ? "SELECT name FROM recent.artist WHERE mbid = $mbid"
            : $"SELECT name FROM {Files[artist.Value & 1].Name}.artist WHERE rank = $artist >> 1";
        if (sources.Count == 0 || await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string artistName)
            return null;

        const string album = "al.mbid, al.title, ac.name, y.name, al.secondary, al.bootleg, al.min_tracks, al.max_tracks, al.listeners, al.date";
        command.CommandText = string.Join(" UNION ALL ", sources.Select(source => $"""
            SELECT {album}, {Recent(source.File)} FROM {string.Format(source.Relation, "album")} r JOIN {source.File}.album al ON al.rank = {string.Format(source.Rank, "album")}
            JOIN {source.File}.credit ac ON ac.id = al.credit LEFT JOIN {source.File}.album_type y ON y.id = al.type
            WHERE {string.Format(source.Where, "album")}
            """));
        var own = new Dictionary<Guid, Album>();
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                Album read = ReadAlbum(reader, 0);
                own[read.Id] = read;
            }
        List<Album> albums = own.Values.Where(item => item.Wanted(request.Types)).ToList();
        if (request.Appearances == ArtistAppearances.None)
            return new(artistName, Catalogue(albums), []);

        command.CommandText = string.Join(" UNION ALL ", sources.Select(source => $"""
            SELECT t.title, c.name, t.length, t.listeners, t.date, {album}, {Recent(source.File)}
            FROM {string.Format(source.Relation, "track")} r JOIN {source.File}.track t ON t.rank = {string.Format(source.Rank, "track")}
            JOIN {source.File}.credit c ON c.id = t.credit JOIN {source.File}.album al ON al.rank = t.album
            JOIN {source.File}.credit ac ON ac.id = al.credit LEFT JOIN {source.File}.album_type y ON y.id = al.type
            WHERE {string.Format(source.Where, "track")}
            """));
        var ownSongs = new HashSet<(string, string)>();
        var others = new List<(CatalogueTrack Track, Standing Standing, Album Album)>();
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string title = reader.GetString(0), credit = reader.GetString(1);
                Album home = ReadAlbum(reader, 5);
                if (own.ContainsKey(home.Id))
                {
                    if (!home.Bootleg) ownSongs.Add(SongKey(credit, title));
                    continue;
                }
                if (!home.Wanted(request.Types, request.Appearances)
                    || RemixNote().Match(title) is { Success: true } note && !note.Value.Contains(artistName, StringComparison.OrdinalIgnoreCase))
                    continue;
                int? date = reader.IsDBNull(4) ? null : reader.GetInt32(4);
                others.Add((new(credit, title, home.Title, date, reader.IsDBNull(2) ? null : reader.GetInt32(2)),
                    new(reader.GetBoolean(15), reader.GetInt64(3), date), home));
            }
        others.RemoveAll(song => ownSongs.Contains(SongKey(song.Track.Artist, song.Track.Title)));
        if (request.Appearances == ArtistAppearances.Releases)
            return new(artistName, Catalogue(albums.Concat(others.Select(song => song.Album).DistinctBy(home => home.Id))), []);
        return new(artistName, Catalogue(albums),
            others.OrderBy(song => song.Standing.Recent).ThenByDescending(song => song.Standing.Order)
                .Select(song => song.Track).DistinctBy(song => SongKey(song.Artist, song.Title)).ToList());
    }

    // The same however a release spells it: the first artist credited, and the title without the guests.
    private static (string Artist, string Title) SongKey(string credit, string title)
    {
        string artist = OtherArtists().Replace(credit, "");
        if (artist.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) artist = artist[4..];
        return (Letters(artist.Length > 0 ? artist : credit), Letters(title.RemoveFt()));

        static string Letters(string text)
            => string.Concat(text.RemoveDiacritics().Where(char.IsLetterOrDigit)) is { Length: > 0 } letters ? letters.ToLowerInvariant() : DownloadIdentity.Part(text);
    }

    // Downloads and wishlists know a release by its artist and title. Of those that share both the fullest
    // stands, or the newer single of a title track would take its album's place.
    private static List<CatalogueAlbum> Catalogue(IEnumerable<Album> albums)
        => albums.GroupBy(album => DownloadIdentity.Album(album.Artist, album.Title))
            .SelectMany(same => same.Where(album => album.Fullness == same.Max(other => other.Fullness)))
            .OrderBy(album => album.Standing.Recent).ThenByDescending(album => album.Standing.Order)
            .Select(album => new CatalogueAlbum(album.Artist == VariousArtists ? null : album.Artist, album.Title, album.Standing.Date, album.MinTracks, album.MaxTracks))
            .ToList();

    // The album's columns from first on.
    private static Album ReadAlbum(SqliteDataReader reader, int first)
    {
        int? Number(int ordinal) => reader.IsDBNull(first + ordinal) ? null : reader.GetInt32(first + ordinal);
        return new(new Guid(Convert.ToHexString((byte[])reader.GetValue(first))), reader.GetString(first + 1), reader.GetString(first + 2),
            reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3), reader.IsDBNull(first + 4) ? null : reader.GetString(first + 4),
            reader.GetBoolean(first + 5), Number(6), Number(7), new(reader.GetBoolean(first + 10), reader.GetInt64(first + 8), Number(9)));
    }

    private static int Recent(string file) => file == "recent" ? 1 : 0;

    /// <summary>
    /// Where a row comes among the artist's: the base's by their listeners, then recent.db's, newest first.
    /// recent.db counts the artist's listeners for each of its rows, which says nothing of the row.
    /// </summary>
    private readonly record struct Standing(bool Recent, long Listeners, int? Date)
    {
        public long Order => Recent ? Date ?? 0 : Listeners;
    }

    /// <param name="Secondary">MusicBrainz's secondary types, such as Live+Compilation.</param>
    private sealed record Album(Guid Id, string Title, string Artist, string? Type, string? Secondary, bool Bootleg,
        int? MinTracks, int? MaxTracks, Standing Standing)
    {
        private ArtistReleaseType Format => Type switch
        {
            "Album" => ArtistReleaseType.Albums,
            "EP" => ArtistReleaseType.Eps,
            "Single" => ArtistReleaseType.Singles,
            _ => ArtistReleaseType.Other,
        };

        // Soundtracks and mixtapes are albums like any other.
        private IEnumerable<ArtistReleaseType> Kinds => (Secondary?.Split('+') ?? []).Where(kind => kind is not ("Soundtrack" or "Mixtape/Street"))
            .Select(kind => kind switch
            {
                "Remix" => ArtistReleaseType.Remixes,
                "Live" => ArtistReleaseType.Live,
                "Compilation" => ArtistReleaseType.Compilations,
                "Demo" => ArtistReleaseType.Demos,
                _ => ArtistReleaseType.Other,
            });

        /// <summary>Albums before EPs before singles, then studio releases before any other kind.</summary>
        public (int Format, bool Studio) Fullness => (-(int)Format, !Kinds.Any());

        /// <summary>
        /// Official, and of the types asked for. Someone else's compilation is what an appearance usually is: it needs
        /// neither that kind nor its format chosen. A song alone needs no format: it is the same song on a single or an album.
        /// </summary>
        public bool Wanted(IReadOnlyCollection<ArtistReleaseType> types, ArtistAppearances appearance = ArtistAppearances.None)
        {
            bool compilation = appearance != ArtistAppearances.None && Kinds.Contains(ArtistReleaseType.Compilations);
            return !Bootleg && (types.Contains(ArtistReleaseType.All)
                || (compilation || appearance == ArtistAppearances.Songs || types.Contains(Format))
                && Kinds.All(kind => types.Contains(kind) || compilation && kind == ArtistReleaseType.Compilations));
        }
    }
}
