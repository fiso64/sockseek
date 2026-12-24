using Sockseek.Core.Models;
using Sockseek.Core.Jobs;
using HtmlAgilityPack;
using System.Text.RegularExpressions;
using System.Text.Json;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Extractors;
    public partial class BandcampExtractor : IExtractor, IInputMatcher
    {
        public JobSourceInfo? DescribeSource(ExtractJob source, Job item)
            => ReferenceEquals(source, item) ? new(Detail: "Bandcamp import", PreviewDetail: "Bandcamp import") : null;

        private readonly BandcampSettings _bandcamp;

        public BandcampExtractor(BandcampSettings bandcamp) { _bandcamp = bandcamp; }

        [GeneratedRegex(@"band_id=(\d+)&")]
        private static partial Regex BandIdRegex();

        public static bool InputMatches(string input)
        {
            input = input.ToLower();
            return input.IsInternetUrl() && input.Contains("bandcamp.com");
        }

        public async Task<Job> ExtractAsync(string input, ExtractionSettings extraction, ExtractorContext? context = null)
        {
            context ??= ExtractorContext.None;
            var maxTracks = extraction.MaxTracks;
            var offset    = extraction.Offset;
            var reverse   = extraction.Reverse;

            Job result;
            bool isTrack = input.Contains("/track/");
            bool isAlbum = !isTrack && input.Contains("/album/");
            bool isWishlist = !isTrack && !isAlbum && input.Contains("/wishlist");
            bool isArtist = !isTrack && !isAlbum && !isWishlist;

            if (isWishlist)
            {
                context.Log.Info("Retrieving wishlist..");
                HtmlDocument doc = await LoadPageAsync(input);

                var items = doc.DocumentNode.SelectNodes("//li[contains(@class, 'collection-item-container')]");

                var albumList = new JobList { ItemName = "Bandcamp Wishlist", EnablesIndexByDefault = true };
                if (items != null)
                {
                    int num = 1;
                    foreach (var item in items)
                    {
                        var titleNode  = item.SelectSingleNode(".//div[contains(@class, 'collection-item-title')]");
                        var artistNode = item.SelectSingleNode(".//div[contains(@class, 'collection-item-artist')]");

                        if (titleNode != null && artistNode != null)
                        {
                            string album  = titleNode.InnerText.UnHtmlString().Trim();
                            string artist = artistNode.InnerText.UnHtmlString().Trim();

                            if (artist.StartsWith("by ", StringComparison.OrdinalIgnoreCase))
                                artist = artist.Substring(3).Trim();

                            bool isSingleTrack = item.GetAttributeValue("data-itemtype", "") == "track";
                            albumList.Add(ListedRelease(artist, album, isSingleTrack, num++, extraction));
                        }
                    }
                }
                result = albumList;
            }
            else if (isArtist)
            {
                context.Log.Info("Retrieving artist discography..");
                using var httpClient = new HttpClient();
                // Bandcamp's API answers a client that does not name itself with a challenge page.
                httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Sockseek");
                string response;

                if (!string.IsNullOrEmpty(_bandcamp.HtmlFromFile))
                {
                    response = await File.ReadAllTextAsync(_bandcamp.HtmlFromFile);
                }
                else
                {
                    string artistUrl = input.TrimEnd('/');
                    if (!artistUrl.EndsWith("/music"))
                        artistUrl += "/music";
                    response = await httpClient.GetStringAsync(artistUrl);
                }

                var match = BandIdRegex().Match(response);
                if (!match.Success)
                    throw new InvalidOperationException("Could not find Bandcamp band id in artist page.");

                var id = match.Groups[1].Value;

                var address = $"https://bandcamp.com/api/mobile/24/band_details?band_id={id}";
                var responseString = await httpClient.GetStringAsync(address);
                var jsonDocument = JsonDocument.Parse(responseString);
                var root = jsonDocument.RootElement;

                string artistName = root.GetProperty("name").GetString() ?? "";

                var albumList = new JobList { ItemName = artistName, EnablesIndexByDefault = true };
                int num = 1;
                foreach (var item in root.GetProperty("discography").EnumerateArray())
                {
                    string albumTitle  = item.GetProperty("title").GetString() ?? "";
                    string albumArtist = item.GetProperty("artist_name").GetString()
                                      ?? item.GetProperty("band_name").GetString()
                                      ?? artistName;

                    bool isSingleTrack = item.TryGetProperty("item_type", out var type) && type.GetString() == "track";
                    albumList.Add(ListedRelease(albumArtist, albumTitle, isSingleTrack, num++, extraction));
                }
                result = albumList;
            }
            else
            {
                context.Log.Info("Retrieving item..");
                HtmlDocument doc = await LoadPageAsync(input);

                var nameSection = doc.DocumentNode.SelectSingleNode("//div[@id='name-section']")
                    ?? throw new InvalidOperationException("Could not find Bandcamp item details in page.");
                var name = RequiredText(nameSection, ".//h2[contains(@class, 'trackTitle')]", "title");

                if (isAlbum)
                {
                    var artist = RequiredText(nameSection, ".//h3/span/a", "artist");
                    var query  = new AlbumQuery { Artist = artist, Album = name };
                    var folderCond = new FolderConditionPatch();

                    if (extraction.SetAlbumMinTrackCount || extraction.SetAlbumMaxTrackCount)
                    {
                        var tracks = doc.DocumentNode.SelectSingleNode("//*[@id='track_table']")?.SelectNodes(".//tr");
                        if (tracks == null || tracks.Count == 0)
                            throw new InvalidOperationException("Could not find Bandcamp track list in page.");
                        int n = tracks.Count;

                        folderCond = extraction.AlbumTrackCountCondition(n);
                    }

                    result = new AlbumJob(query) { ExtractorFolderCond = folderCond };
                }
                else
                {
                    var album = RequiredText(nameSection, ".//h3[contains(@class, 'albumTitle')]/span/a", "album");
                    var artist = RequiredText(nameSection, ".//h3[contains(@class, 'albumTitle')]/span[last()]/a", "artist");
                    var songQuery = new SongQuery { Artist = artist, Title = name, Album = album };
                    result = new SongJob(songQuery);
                }
            }

            if (result is JobList jl)
            {
                if (reverse) jl.ReverseMembers();
                if (offset > 0) jl.RemoveRange(0, Math.Min(offset, jl.Count));
                if (jl.Jobs.Count > maxTracks) jl.RemoveRange(maxTracks, jl.Jobs.Count - maxTracks);
            }

            return result;
        }

        /// <summary>
        /// A release on an artist or wishlist page. The page marks single tracks but gives no track counts
        /// for albums, so albums get no limit and a folder with far more tracks is accepted. Their counts would
        /// take a request per album (api/mobile/24/tralbum_details) each time the page is read.
        /// </summary>
        private static AlbumJob ListedRelease(string artist, string title, bool isSingleTrack, int number, ExtractionSettings extraction)
            => new(new AlbumQuery { Album = title, Artist = artist })
            {
                ItemNumber = number,
                ExtractorFolderCond = isSingleTrack ? extraction.AlbumTrackCountCondition(1) : null,
            };

        /// <summary>The page to read: a saved copy when one is configured, otherwise the live page.</summary>
        private async Task<HtmlDocument> LoadPageAsync(string url)
        {
            if (string.IsNullOrEmpty(_bandcamp.HtmlFromFile))
                return await new HtmlWeb().LoadFromWebAsync(url);
            var saved = new HtmlDocument();
            saved.Load(_bandcamp.HtmlFromFile);
            return saved;
        }

        private static string RequiredText(HtmlNode parent, string xpath, string field)
        {
            var text = parent.SelectSingleNode(xpath)?.InnerText.UnHtmlString().Trim();
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException($"Could not find Bandcamp {field} in page.");
            return text;
        }
    }
