using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Extractors;
    public partial class MusicBrainzExtractor : IExtractor, IInputMatcher
    {
        [GeneratedRegex(@"musicbrainz\.org/([a-z\-]+)/([0-9a-f\-]{36})")]
        private static partial Regex MusicBrainzUrlRegex();

        // A link says nothing to read: the job shows as what it listed, an artist by name.
        public JobSourceInfo? DescribeSource(ExtractJob source, Job item)
        {
            bool artist = source.Input.Contains("musicbrainz.org/artist/", StringComparison.OrdinalIgnoreCase);
            if (ReferenceEquals(source, item)) return new(Detail: "MusicBrainz import", UseResultName: true, Artist: artist);
            return artist && item is JobList ? new(Artist: true) : null;
        }

        public static bool InputMatches(string input)
        {
            return input.IsInternetUrl()
                && input.Contains("musicbrainz.org", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<Job> ExtractAsync(string input, ExtractionSettings extraction, ExtractorContext? context = null)
        {
            context ??= ExtractorContext.None;
            var maxTracks = extraction.MaxTracks;
            var offset    = extraction.Offset;
            var reverse   = extraction.Reverse;

            using var musicBrainzClient = new MusicBrainzClient(context.Log);

            int max = reverse ? int.MaxValue : maxTracks;
            int off = reverse ? 0 : offset;

            var match = MusicBrainzUrlRegex().Match(input);
            if (!match.Success || !Guid.TryParseExact(match.Groups[2].Value, "D", out Guid id))
                throw new ArgumentException($"Could not parse MusicBrainz URL: {input}");

            var entityType = match.Groups[1].Value;
            var mbid = match.Groups[2].Value;

            switch (entityType)
            {
                case "release":
                    {
                        var queue = await musicBrainzClient.GetReleaseAsAlbum(mbid, max, off, extraction);
                        return queue.Jobs.Count == 1 ? queue.Jobs[0] : queue;
                    }
                case "release-group":
                    {
                        var queue = await musicBrainzClient.GetReleaseGroupAsAlbum(mbid, max, off, extraction);
                        return queue.Jobs.Count == 1 ? queue.Jobs[0] : queue;
                    }
                case "collection":
                    {
                        var queue = await musicBrainzClient.GetCollectionReleases(mbid, max, off, extraction);
                        if (reverse)
                        {
                            queue.ReverseMembers();
                            queue.RemoveRange(0, Math.Min(offset, queue.Jobs.Count));
                            if (queue.Jobs.Count > maxTracks)
                                queue.RemoveRange(maxTracks, queue.Jobs.Count - maxTracks);
                        }
                        return queue;
                    }
                case "artist":
                    {
                        var queue = await GetArtistReleases(id, extraction, context);
                        if (reverse) queue.ReverseMembers();
                        queue.RemoveRange(0, Math.Min(offset, queue.Jobs.Count));
                        if (queue.Jobs.Count > maxTracks)
                            queue.RemoveRange(maxTracks, queue.Jobs.Count - maxTracks);
                        return queue;
                    }
                default:
                    throw new ArgumentException($"Unsupported MusicBrainz entity type: {entityType}");
            }
        }
    }

    public partial class MusicBrainzExtractor
    {
        // An artist's releases come from the host's artist index: MusicBrainz's own service
        // answers one page a second, and an artist is many pages.
        private static async Task<JobList> GetArtistReleases(Guid artistId, ExtractionSettings extraction, ExtractorContext context)
        {
            if (context.Artists is not { } catalogue)
                throw new InvalidOperationException("A MusicBrainz artist is read from the index relations, which only a Sockseek server has.");
            // Every release has a format, so kinds alone would list nothing.
            if (!extraction.ReleaseTypes.Any(type => type is ArtistReleaseType.Albums or ArtistReleaseType.Eps
                    or ArtistReleaseType.Singles or ArtistReleaseType.Other or ArtistReleaseType.All))
                throw new ArgumentException("An artist's release types need at least one of albums, eps, singles, other or all.");
            var artist = await catalogue.ReadAsync(artistId, new ArtistReleasesRequest(extraction.Appearances) { Types = extraction.ReleaseTypes })
                ?? throw new ArgumentException($"The index relations do not know the MusicBrainz artist {artistId}.");
            var queue = new JobList(artist.Name) { EnablesIndexByDefault = true };
            var albums = artist.Albums.Select(album => (album.Date, Job: (Job)new AlbumJob(new AlbumQuery { Artist = album.Artist ?? "", Album = album.Title })
                {
                    SourceInfo = new(ReleaseDate: album.Date),
                    ExtractorFolderCond = new FolderConditionPatch
                    {
                        MinTrackCount = extraction.SetAlbumMinTrackCount ? album.MinTracks : null,
                        MaxTrackCount = extraction.SetAlbumMaxTrackCount ? album.MaxTracks : null,
                    },
                }));
            var songs = artist.Tracks.Select(track => (track.Date, Job: (Job)new SongJob(new SongQuery
                {
                    Artist = track.Artist, Title = track.Title, Album = track.Album ?? "", Length = track.LengthSeconds ?? -1,
                }) { SourceInfo = new(ReleaseDate: track.Date) }));
            // Newest first, undated last, and best known first on the same date.
            foreach (var (_, job) in albums.Concat(songs).OrderByDescending(item => item.Date))
                queue.Add(job);
            context.Log.Info($"{artist.Name}: {artist.Albums.Count} albums" + (artist.Tracks.Count > 0 ? $", {artist.Tracks.Count} songs" : ""));
            return queue;
        }
    }

    public class MusicBrainzClient : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly IJobLog _log;

        public MusicBrainzClient(IJobLog? log = null)
        {
            _log = log ?? ExtractorContext.None.Log;
            _httpClient = new HttpClient();
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Sockseek/1.0 ( https://github.com/fiso64/sockseek )");
            _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }

        public async Task<JobList> GetReleaseAsAlbum(string mbid, int max, int offset, ExtractionSettings extraction)
        {
            var queue = new JobList();
            if (offset > 0 || max == 0)
                return queue;

            _log.Info("Loading release...");
            var url = $"https://musicbrainz.org/ws/2/release/{mbid}?inc=artist-credits+media&fmt=json";
            var response = await _httpClient.GetStringAsync(url);
            var release = JsonDocument.Parse(response).RootElement;

            var artistCredit = release.GetProperty("artist-credit")[0].GetProperty("name").GetString() ?? "";
            var albumTitle = release.GetProperty("title").GetString() ?? "";

            int totalTracks = 0;
            if (release.TryGetProperty("media", out var media))
            {
                foreach (var medium in media.EnumerateArray())
                {
                    if (medium.TryGetProperty("track-count", out var trackCount))
                        totalTracks += trackCount.GetInt32();
                }
            }

            var query = new AlbumQuery
            {
                Artist = artistCredit,
                Album = albumTitle,
            };

            queue.Add(new AlbumJob(query)
            {
                ExtractorFolderCond = extraction.AlbumTrackCountCondition(totalTracks),
            });
            return queue;
        }

        public async Task<JobList> GetReleaseGroupAsAlbum(string mbid, int max, int offset, ExtractionSettings extraction)
        {
            _log.Info("Loading release group...");
            var url = $"https://musicbrainz.org/ws/2/release-group/{mbid}?inc=releases&fmt=json";
            var response = await _httpClient.GetStringAsync(url);
            var releaseGroup = JsonDocument.Parse(response).RootElement;

            var releases = releaseGroup.GetProperty("releases").EnumerateArray().ToList();
            if (releases.Count == 0)
            {
                _log.Info("Release group contains no releases.");
                return new JobList();
            }

            var bestRelease = releases.FirstOrDefault(r => r.TryGetProperty("status", out var s) && s.GetString() == "Official");
            if (bestRelease.ValueKind == JsonValueKind.Undefined)
                bestRelease = releases.FirstOrDefault(r => r.TryGetProperty("release-group", out var rg) && rg.TryGetProperty("primary-type", out var pt) && pt.GetString() == "Album");
            if (bestRelease.ValueKind == JsonValueKind.Undefined)
                bestRelease = releases.First();

            var releaseMbid = bestRelease.GetProperty("id").GetString();
            if (string.IsNullOrWhiteSpace(releaseMbid))
                throw new InvalidOperationException("MusicBrainz release group did not include a release id.");

            _log.Info($"Found release '{bestRelease.GetProperty("title").GetString()}' ({releaseMbid}) in release group. Getting album info...");
            return await GetReleaseAsAlbum(releaseMbid, max, offset, extraction);
        }

        public async Task<JobList> GetCollectionReleases(string mbid, int max, int offset, ExtractionSettings extraction)
        {
            var collectionInfoUrl = $"https://musicbrainz.org/ws/2/collection/{mbid}?fmt=json";
            var collectionInfoResponse = await _httpClient.GetStringAsync(collectionInfoUrl);
            var collectionInfo = JsonDocument.Parse(collectionInfoResponse).RootElement;
            var collectionName = collectionInfo.GetProperty("name").GetString();
            _log.Info($"Loading releases from collection '{collectionName}'...");

            var queue = new JobList();
            int limit = Math.Min(max, 100);
            int currentOffset = offset;
            int count = 0;

            while (count < max)
            {
                var url = $"https://musicbrainz.org/ws/2/collection/{mbid}/releases?limit={limit}&offset={currentOffset}&fmt=json";
                var response = await _httpClient.GetStringAsync(url);
                var collectionData = JsonDocument.Parse(response).RootElement;

                var releases = collectionData.GetProperty("releases").EnumerateArray().ToList();
                if (releases.Count == 0) break;

                foreach (var release in releases)
                {
                    if (count >= max) break;

                    var artistCredit = release.GetProperty("artist-credit")[0].GetProperty("name").GetString() ?? "";
                    var albumTitle = release.GetProperty("title").GetString() ?? "";
                    var trackCount = release.GetProperty("track-count").GetInt32();
                    var releaseId = release.GetProperty("id").GetString() ?? "";

                    var query = new AlbumQuery
                    {
                        Artist = artistCredit,
                        Album = albumTitle,
                        URI = releaseId,
                    };

                    var job = new AlbumJob(query)
                    {
                        ItemNumber = offset + count + 1,
                        EnablesIndexByDefault = true,
                        ExtractorFolderCond = extraction.AlbumTrackCountCondition(trackCount),
                    };
                    queue.Add(job);
                    count++;
                }

                if (releases.Count < limit) break;
                currentOffset += limit;
            }

            _log.Info($"Found {queue.Jobs.Count} releases in collection '{collectionName}'");
            return queue;
        }

        public void Dispose()
        {
            _httpClient.Dispose();
            GC.SuppressFinalize(this);
        }
    }
