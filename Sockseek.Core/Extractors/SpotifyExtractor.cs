using SpotifyAPI.Web;
using SpotifyAPI.Web.Auth;
using Swan;
using System.Text.Json;

using Sockseek.Core.Models;
using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Extractors;
    public class SpotifyExtractor : IExtractor, IInputMatcher
    {
        private enum SourceKind { Playlist, Album, LikedSongs, LikedAlbums, Artist, Track }
        private (string? Input, SourceKind? Kind) describedSource;

        public JobSourceInfo? DescribeSource(ExtractJob source, Job item)
        {
            if (describedSource.Input != source.Input)
                describedSource = (source.Input, ClassifyInput(source.Input));
            SourceKind? kind = describedSource.Kind;
            string label = kind switch
            {
                SourceKind.Playlist => "Spotify playlist",
                SourceKind.Album => "Spotify album",
                SourceKind.LikedSongs => "Spotify liked songs",
                SourceKind.LikedAlbums => "Spotify liked albums",
                SourceKind.Artist => "Spotify artist",
                _ => "Spotify",
            };
            if (ReferenceEquals(source, item))
            {
                string? unit = null;
                if (kind is SourceKind.Playlist or SourceKind.LikedSongs or SourceKind.LikedAlbums)
                {
                    unit = kind == SourceKind.LikedAlbums ? "album" : "song";
                    if (source.Config.Extraction.UpgradeToAlbum) unit = "album";
                    if (source.Config.Search.GroupResults) unit = "job";
                }
                return new(Detail: label, UseResultName: true,
                    PreviewTitle: label, PreviewDetail: source.Input,
                    CollectionLabel: label, CollectionItemName: unit, Artist: kind == SourceKind.Artist);
            }
            if (item is JobList list) return new(Detail: label, PreviewDetail: $"{list.Count} jobs", Artist: kind == SourceKind.Artist);
            if (item.ItemNumber <= 0) return null;
            if (item is SongJob) return new(Detail: $"Spotify · track {item.ItemNumber}",
                PreviewDetail: kind == SourceKind.LikedSongs ? $"Liked song {item.ItemNumber}"
                    : kind == SourceKind.Playlist ? $"Track {item.ItemNumber}" : $"Spotify · track {item.ItemNumber}");
            if (item is AlbumJob && kind == SourceKind.LikedAlbums)
                return new(Detail: $"Spotify · album {item.ItemNumber}", PreviewDetail: $"Liked album {item.ItemNumber}");
            return null;
        }

        private readonly SpotifySettings _spotify;
        private Spotify? spotifyClient;
        public string playlistUri = "";

        public SpotifyExtractor(SpotifySettings spotify) { _spotify = spotify; }

        public static bool InputMatches(string input)
        {
            return input.Equals("spotify-likes", StringComparison.OrdinalIgnoreCase)
                || input.Equals("spotify-albums", StringComparison.OrdinalIgnoreCase)
                || input.IsInternetUrl() && input.Contains("spotify.com", StringComparison.OrdinalIgnoreCase);
        }

        // Collection identity is independent of its editable name.
        private static SourceKind? ClassifyInput(string input)
        {
            if (input.Equals("spotify-likes", StringComparison.OrdinalIgnoreCase)) return SourceKind.LikedSongs;
            if (input.Equals("spotify-albums", StringComparison.OrdinalIgnoreCase)) return SourceKind.LikedAlbums;
            string path;
            if (Uri.TryCreate(input, UriKind.Absolute, out var uri)) path = uri.AbsolutePath;
            else
            {
                int suffix = input.AsSpan().IndexOfAny('?', '#');
                path = suffix < 0 ? input : input[..suffix];
            }
            // Query/fragment text is not the resource being extracted.
            return path.Contains("/album/", StringComparison.Ordinal) ? SourceKind.Album
                : path.Contains("/track/", StringComparison.Ordinal) ? SourceKind.Track
                : path.Contains("/artist/", StringComparison.Ordinal) ? SourceKind.Artist
                : path.Contains("/playlist/", StringComparison.Ordinal) ? SourceKind.Playlist : null;
        }

        public async Task<Job> ExtractAsync(string input, ExtractionSettings extraction, ExtractorContext? context = null)
        {
            context ??= ExtractorContext.None;
            var maxTracks = extraction.MaxTracks;
            var offset    = extraction.Offset;
            var reverse   = extraction.Reverse;

            int max = reverse ? int.MaxValue : maxTracks;
            int off = reverse ? 0 : offset;

            SourceKind? sourceKind = ClassifyInput(input);
            if (sourceKind == SourceKind.Track)
                throw new NotSupportedException("Spotify track URLs are not supported. Use a playlist or album URL, or search by artist and song title.");
            // Spotify returns a playlist's tracks only to a user who owns it or collaborates on it.
            bool needLogin = sourceKind is not SourceKind.Album || extraction.RemoveTracksFromSource;

            if (string.IsNullOrEmpty(_spotify.ClientId) || string.IsNullOrEmpty(_spotify.ClientSecret))
                throw new Exception("Spotify client ID and secret are required. Create a Spotify developer app and set spotify-id and spotify-secret.");

            spotifyClient = new Spotify(_spotify, context.Log);
            await spotifyClient.Authorize(needLogin);

            Job result;

            if (sourceKind == SourceKind.LikedSongs)
            {
                context.Log.Info("Loading likes..");
                var songs = await spotifyClient.GetLikes(max, off);
                var slj   = new JobList { ItemName = "Spotify Likes", EnablesIndexByDefault = true };
                foreach (var s in songs) slj.Add(s);
                result = slj;
            }
            else if (sourceKind == SourceKind.LikedAlbums)
            {
                context.Log.Info("Loading liked albums..");
                var albumList = await spotifyClient.GetAlbums(extraction, max, off);
                albumList.ItemName              = "Spotify Liked Albums";
                albumList.EnablesIndexByDefault = true;
                result = albumList;
            }
            else if (sourceKind == SourceKind.Album)
            {
                context.Log.Info("Loading album..");
                result = await spotifyClient.GetAlbumJob(input, extraction);
            }
            else if (sourceKind == SourceKind.Artist)
            {
                throw new Exception("Spotify artist download currently not supported.");
            }
            else
            {
                context.Log.Info("Loading playlist");
                List<SongJob> songs;
                string playlistName;
                try { (playlistName, playlistUri, songs) = await spotifyClient.GetPlaylist(input, max, off); }
                catch (APIException ex) { throw SpotifyApiRequestException.Create("Spotify playlist request", ex); }

                if (!string.IsNullOrWhiteSpace(playlistUri))
                {
                    foreach (var s in songs.Where(s => !string.IsNullOrWhiteSpace(s.Query.URI)))
                        s.SourceMutation = SourceMutation.RemoveSpotifyPlaylistTrack(playlistUri, s.Query.URI, s.ItemNumber);
                }

                var slj = new JobList { ItemName = playlistName, EnablesIndexByDefault = true };
                foreach (var s in songs) slj.Add(s);
                result = slj;
            }

            if (reverse && result is JobList jl)
            {
                jl.ReverseMembers();
                if (jl.Jobs.Count > offset)
                    jl.RemoveRange(0, offset);
                else
                    jl.Clear();

                if (jl.Jobs.Count > maxTracks)
                    jl.RemoveRange(maxTracks, jl.Jobs.Count - maxTracks);
            }

            return result;
        }

    }


    public sealed class SpotifyApiRequestException : Exception
    {
        private readonly APIException apiException;

        private SpotifyApiRequestException(string message, APIException apiException)
            : base(message)
        {
            this.apiException = apiException;
        }

        public static SpotifyApiRequestException Create(string operation, APIException apiException)
            => new($"{operation} failed: {Describe(apiException)}", apiException);

        public override string ToString()
            => $"{base.ToString()}{Environment.NewLine}{Environment.NewLine}Original Spotify API exception:{Environment.NewLine}{apiException}";

        private static string Describe(APIException exception)
        {
            if (exception.Response == null)
                return exception.Message;

            var parts = new List<string>
            {
                $"HTTP {(int)exception.Response.StatusCode} {exception.Response.StatusCode}",
            };

            if (!string.IsNullOrWhiteSpace(exception.Response.ContentType))
                parts.Add($"content-type={exception.Response.ContentType}");

            var body = FormatBody(exception.Response.Body);
            if (!string.IsNullOrWhiteSpace(body))
                parts.Add($"body={body}");

            if (exception.Response.Headers != null
                && exception.Response.Headers.TryGetValue("Retry-After", out var retryAfter)
                && !string.IsNullOrWhiteSpace(retryAfter))
            {
                parts.Add($"retry-after={retryAfter}");
            }

            return string.Join("; ", parts);
        }

        private static string? FormatBody(object? body)
        {
            if (body == null)
                return null;
            if (body is string text)
                return text;

            try
            {
                return JsonSerializer.Serialize(body);
            }
            catch
            {
                return body.ToString();
            }
        }
    }


    public class Spotify
    {
        public const string CallbackUrl = "http://127.0.0.1:48721/callback";

        private readonly SpotifySettings _settings;
        private SpotifyClient? _client;
        private readonly IJobLog _log;
        private bool loggedIn = false;

        public Spotify(SpotifySettings settings, IJobLog? log = null)
        {
            _settings = settings;
            _log      = log ?? ExtractorContext.None.Log;
        }

        /// <summary>
        /// Connects as the app alone, or as the user whose token the settings hold. Logging in to
        /// get that token is a step of its own (<see cref="LogInAsync"/>): a job never waits on a browser.
        /// </summary>
        public async Task Authorize(bool asUser = false)
        {
            _client = null;
            _log.Debug($"Authorizing (user={asUser})");
            var config = SpotifyClientConfig.CreateDefault();

            if (!asUser)
            {
                var response = await new OAuthClient(config).RequestToken(
                    new ClientCredentialsRequest(_settings.ClientId ?? "", _settings.ClientSecret ?? ""));
                _client = new SpotifyClient(config.WithToken(response.AccessToken));
                return;
            }

            if (string.IsNullOrEmpty(_settings.Refresh))
                throw new InvalidOperationException(
                    "Spotify needs a login for this. Run 'sockseek spotify-login' on a computer with a browser, then set spotify-refresh to the token it prints.");

            try
            {
                var response = await new OAuthClient(config).RequestToken(new AuthorizationCodeRefreshRequest(
                    _settings.ClientId ?? "", _settings.ClientSecret ?? "", _settings.Refresh));
                (_client, loggedIn) = (new SpotifyClient(config.WithToken(response.AccessToken)), true);
            }
            catch (APIException ex)
            {
                throw new InvalidOperationException(
                    $"Spotify did not accept spotify-refresh ({ex.Message}). Run 'sockseek spotify-login' again and set the new token.", ex);
            }
        }

        /// <summary>
        /// Logs in through the browser and returns the refresh token. Spotify sends the browser back to
        /// <see cref="CallbackUrl"/>, so the browser must run on this machine.
        /// </summary>
        public static async Task<string> LogInAsync(SpotifySettings settings, Action<Uri> open, CancellationToken cancellationToken)
        {
            Swan.Logging.Logger.NoLogging();
            var callback = new Uri(CallbackUrl);
            using var server = new EmbedIOAuthServer(callback, callback.Port);
            var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.AuthorizationCodeReceived += (_, response) => { code.TrySetResult(response.Code); return Task.CompletedTask; };
            server.ErrorReceived += (_, error, _) =>
            {
                code.TrySetException(new InvalidOperationException($"Spotify login failed: {error}"));
                return Task.CompletedTask;
            };
            await server.Start();
            try
            {
                // One login serves every Spotify input, removing tracks from playlists included.
                open(new LoginRequest(callback, settings.ClientId ?? "", LoginRequest.ResponseType.Code)
                {
                    Scope = [Scopes.UserLibraryRead, Scopes.PlaylistReadPrivate, Scopes.PlaylistReadCollaborative,
                        Scopes.PlaylistModifyPublic, Scopes.PlaylistModifyPrivate],
                }.ToUri());
                var response = await new OAuthClient(SpotifyClientConfig.CreateDefault()).RequestToken(new AuthorizationCodeTokenRequest(
                    settings.ClientId ?? "", settings.ClientSecret ?? "", await code.Task.WaitAsync(cancellationToken), callback));
                return response.RefreshToken;
            }
            finally { await server.Stop(); }
        }

        private SpotifyClient RequireClient()
            => _client ?? throw new InvalidOperationException("Spotify client is not authorized.");

        private static object? ReadPropertyValue(object? source, string propertyName)
            => source?.ReadProperty(propertyName);

        private static string ReadStringProperty(object? source, string propertyName)
            => ReadPropertyValue(source, propertyName) as string ?? "";

        private static int ReadIntProperty(object? source, string propertyName)
            => ReadPropertyValue(source, propertyName) switch
            {
                int value => value,
                long value => checked((int)value),
                double value => checked((int)value),
                _ => -1,
            };

        private static string ReadNestedStringProperty(object? source, params string[] propertyPath)
        {
            object? current = source;
            foreach (var propertyName in propertyPath)
                current = ReadPropertyValue(current, propertyName);
            return current as string ?? "";
        }

        private static string[] ReadArtists(object? track)
        {
            var artists = ReadPropertyValue(track, "artists") as IEnumerable<object>;
            return artists?
                .Select(artist => ReadStringProperty(artist, "name"))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .ToArray() ?? [];
        }

        private static bool TryCreateTrackQuery(object? track, out SongQuery query)
        {
            var artists = ReadArtists(track);
            var title = ReadStringProperty(track, "name");

            if (artists.Length == 0 || string.IsNullOrWhiteSpace(title))
            {
                query = new SongQuery();
                return false;
            }

            var durationMs = ReadIntProperty(track, "durationMs");
            query = new SongQuery
            {
                Artist = artists[0],
                Album  = ReadNestedStringProperty(track, "album", "name"),
                Title  = title,
                Length = durationMs >= 0 ? durationMs / 1000 : -1,
                URI    = ReadStringProperty(track, "uri"),
            };
            return true;
        }

        public async Task<List<SongJob>> GetLikes(int max = int.MaxValue, int offset = 0)
        {
            if (!loggedIn)
                throw new Exception("Can't get liked music as user is not logged in");

            var client = RequireClient();
            var songs = new List<SongJob>();
            int limit = Math.Min(max, 50);
            int num   = offset + 1;

            while (true)
            {
                var tracks = await client.Library.GetTracks(new LibraryTracksRequest { Limit = limit, Offset = offset });

                var items = tracks.Items;
                if (items == null)
                    break;

                foreach (var track in items)
                {
                    if (TryCreateTrackQuery(track.Track, out var query))
                        songs.Add(new SongJob(query) { ItemNumber = num++ });
                }

                if (items.Count < limit || songs.Count >= max) break;
                offset += limit;
                limit   = Math.Min(max - songs.Count, 50);
            }

            return songs;
        }

        public async Task<JobList> GetAlbums(ExtractionSettings extraction, int max = int.MaxValue, int offset = 0)
        {
            if (!loggedIn)
                throw new Exception("Can't get liked albums as user is not logged in");

            var client = RequireClient();
            var queue = new JobList();
            int limit = Math.Min(max, 50);
            int num   = offset + 1;

            while (true)
            {
                var albums = await client.Library.GetAlbums(new LibraryAlbumsRequest { Limit = limit, Offset = offset });

                var items = albums.Items;
                if (items == null)
                    break;

                foreach (var savedAlbum in items)
                {
                    var album  = savedAlbum.Album;
                    if (album == null || string.IsNullOrWhiteSpace(album.Name))
                        continue;

                    string artist = album.Artists?
                        .Select(a => a.Name)
                        .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "";

                    var query = new AlbumQuery
                    {
                        Album         = album.Name,
                        Artist        = artist,
                    };

                    var job = new AlbumJob(query)
                    {
                        ItemNumber            = num++,
                        EnablesIndexByDefault = true,
                        ExtractorFolderCond = extraction.AlbumTrackCountCondition(album.TotalTracks),
                    };
                    queue.Add(job);
                }

                if (items.Count < limit || queue.Jobs.Count >= max) break;
                offset += limit;
                limit   = Math.Min(max - queue.Jobs.Count, 50);
            }

            _log.Info($"Found {queue.Jobs.Count} liked albums");
            return queue;
        }

        public async Task RemoveTrackFromPlaylist(string playlistId, string trackUri)
        {
            var client = RequireClient();
            var request = new PlaylistRemoveItemsRequestV2
            {
                Items = [new PlaylistRemoveItemsRequestV2.Item { Uri = trackUri }],
            };
            try { await client.Playlists.RemovePlaylistItems(playlistId, request); }
            catch { }
        }

        public async Task<(string Name, string Id, List<SongJob> Songs)> GetPlaylist(string url, int max = int.MaxValue, int offset = 0)
        {
            var client = RequireClient();
            var playlistId = GetPlaylistIdFromUrl(url);
            var p          = await client.Playlists.Get(playlistId);

            var songs = new List<SongJob>();
            int limit = Math.Min(max, 50);
            int num   = offset + 1;

            while (true)
            {
                var tracks = await client.Playlists.GetPlaylistItems(playlistId, new PlaylistGetItemsRequest { Limit = limit, Offset = offset });

                var items = tracks.Items;
                // Spotify leaves the tracks out of playlists the user neither owns nor collaborates on.
                if (items == null && songs.Count == 0)
                    throw new InvalidOperationException("Spotify only lists the tracks of your own playlists and ones you collaborate on.");
                if (items == null)
                    break;

                foreach (var track in items)
                {
                    try
                    {
                        if (TryCreateTrackQuery(track.Item, out var query))
                            songs.Add(new SongJob(query) { ItemNumber = num++ });
                    }
                    catch { continue; }
                }

                if (items.Count < limit || songs.Count >= max) break;
                offset += limit;
                limit   = Math.Min(max - songs.Count, 50);
            }

            return (p.Name ?? "", p.Id ?? playlistId, songs);
        }

        private static string GetPlaylistIdFromUrl(string url)
        {
            var uri      = new Uri(url);
            var segments = uri.Segments;
            return segments[segments.Length - 1].TrimEnd('/');
        }

        public async Task<AlbumJob> GetAlbumJob(string url, ExtractionSettings extraction)
        {
            var client = RequireClient();
            var albumId = GetAlbumIdFromUrl(url);
            var album   = await client.Albums.Get(albumId);
            if (album?.Tracks?.Items == null)
                throw new Exception("Could not retrieve Spotify album tracks.");

            var trackCount = album.Tracks.Items.Count;

            var albumQuery = new AlbumQuery
            {
                Album  = album.Name ?? "",
                Artist = album.Artists?
                    .Select(a => a.Name)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "",
            };

            return new AlbumJob(albumQuery) { ExtractorFolderCond = extraction.AlbumTrackCountCondition(trackCount) };
        }

        private static string GetAlbumIdFromUrl(string url)
        {
            var uri      = new Uri(url);
            var segments = uri.Segments;
            return segments[^1].TrimEnd('/');
        }
    }
