using Sockseek.Core.Models;
using Sockseek.Core.Jobs;
using System.Text.RegularExpressions;
using Sockseek.Core.Settings;
using System.Globalization;

namespace Sockseek.Core.Extractors;
    public partial class CsvExtractor : IExtractor, IInputMatcher
    {
        public JobSourceInfo? DescribeSource(ExtractJob source, Job item)
        {
            if (ReferenceEquals(source, item)) return new(Detail: "CSV import", PreviewDetail: "CSV import");
            string? detail = item is JobList list ? ContentSummary(list)
                : item is SongJob or AlbumJob && item.LineNumber > 0 ? $"CSV row {item.LineNumber}" : null;
            return detail is null ? null : new(Detail: detail, PreviewDetail: detail);
        }

        private static string ContentSummary(JobList list)
        {
            int albums = 0;
            foreach (Job job in list.Jobs)
                if (job is AlbumJob) albums++;
            int tracks = list.Count - albums;
            static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
            return albums == 0 ? Count(tracks, "track")
                : tracks == 0 ? Count(albums, "album")
                : $"{Count(albums, "album")}, {Count(tracks, "track")}";
        }

        [GeneratedRegex(@"\(.*?\)")]
        private static partial Regex ParenthesesRegex();

        [GeneratedRegex("[a-zA-Z]")]
        private static partial Regex LettersRegex();

        [GeneratedRegex(@"\W+")]
        private static partial Regex NonWordRegex();

        private readonly CsvSettings _csv;
        private readonly PathVariableContext pathVariables;

        public CsvExtractor(CsvSettings csv)
            : this(csv, PathVariableContext.Empty)
        {
        }

        public CsvExtractor(CsvSettings csv, PathVariableContext pathVariables)
        {
            _csv = csv;
            this.pathVariables = pathVariables;
        }

        public static bool InputMatches(string input)
        {
            input = input.ToLower();
            return !input.IsInternetUrl() && input.EndsWith(".csv");
        }

        public async Task<Job> ExtractAsync(string input, ExtractionSettings extraction, ExtractorContext? context = null)
        {
            context ??= ExtractorContext.None;
            var maxTracks = extraction.MaxTracks;
            var offset    = extraction.Offset;
            var reverse   = extraction.Reverse;

            string csvFilePath = Utils.ExpandVariables(input, pathVariables);

            if (!File.Exists(csvFilePath))
                throw new FileNotFoundException($"CSV file '{csvFilePath}' not found");

            var rows = await ParseCsvRows(csvFilePath, _csv.ArtistCol, _csv.TitleCol, _csv.LengthCol,
                _csv.AlbumCol, _csv.DescCol, _csv.YtIdCol, _csv.TrackCountCol, _csv.TimeUnit, _csv.YtParse, context.Log);

            if (reverse)
                rows.Reverse();

            var csvName = Path.GetFileNameWithoutExtension(csvFilePath).Trim();
            var list = new JobList { ItemName = csvName, EnablesIndexByDefault = true };
            list.AddRange(rows.Skip(offset).Take(maxTracks));
            return list;
        }

        // Returns a list of rows — either SongJob (song row) or AlbumJob (album row).
        async Task<List<Job>> ParseCsvRows(string path, string artistCol = "", string trackCol = "",
            string lengthCol = "", string albumCol = "", string descCol = "", string ytIdCol = "", string trackCountCol = "",
            string timeUnit = AutoTimeFormat, bool ytParse = false, IJobLog? log = null)
        {
            log ??= ExtractorContext.None.Log;
            ValidateTimeFormat(timeUnit);
            var rows = new List<Job>();
            using var reader = new SourceRecordReader(File.OpenRead(path));

            int index = 1;
            var header = reader.ReadRecord();
            while (header == null || header.Count == 0 || !header.Any(t => t.Trim().Length > 0))
            {
                if (header == null)
                    return rows;

                index++;
                header = reader.ReadRecord();
            }

            string headerHash = reader.Fingerprint();
            string[] cols = [artistCol, albumCol, trackCol, lengthCol, descCol, ytIdCol, trackCountCol];
            string[][] aliases = [
                ["artist", "artistname", "artists", "artistnames"],
                ["album", "albumname", "albumtitle"],
                ["title", "song", "tracktitle", "trackname", "songname", "track"],
                ["length", "duration", "tracklength", "trackduration", "songlength", "songduration"],
                ["description", "youtubedescription"],
                ["url", "trackurl", "uri", "id", "youtubeid"],
                ["trackcount", "albumtrackcount"]
            ];

            string usingColumns = "";
            for (int i = 0; i < cols.Length; i++)
            {
                if (string.IsNullOrEmpty(cols[i]))
                {
                    string? res = header.FirstOrDefault(h => ParenthesesRegex().Replace(h, "").Replace(" ", "").EqualsAny(aliases[i], StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(res))
                    {
                        cols[i] = res;
                        usingColumns += $"{aliases[i][0]}:\"{res}\", ";
                    }
                }
                else
                {
                    if (header.IndexOf(cols[i]) == -1)
                        throw new Exception($"Column \"{cols[i]}\" not found in CSV file");
                    usingColumns += $"{aliases[i][0]}:\"{cols[i]}\", ";
                }
            }

            int foundCount = cols.Count(col => col.Length > 0);
            if (!string.IsNullOrEmpty(usingColumns))
                log.Info($"Using columns: {usingColumns.TrimEnd(' ', ',')}.");
            else if (foundCount == 0)
                throw new Exception("No columns specified and couldn't determine automatically");

            int[] indices = cols.Select(col => col.Length == 0 ? -1 : header.IndexOf(col)).ToArray();
            int artistIndex, albumIndex, trackIndex, lengthIndex, descIndex, ytIdIndex, trackCountIndex;
            (artistIndex, albumIndex, trackIndex, lengthIndex, descIndex, ytIdIndex, trackCountIndex)
                = (indices[0], indices[1], indices[2], indices[3], indices[4], indices[5], indices[6]);

            while (true)
            {
                index++;
                List<string>? values = null;
                try
                {
                    values = reader.ReadRecord();
                }
                catch (Exception e)
                {
                    throw new InvalidDataException($"Error parsing CSV at line {index}: {e.Message}", e);
                }

                if (values == null) break;
                if (!values.Any(t => t.Trim().Length > 0)) continue;
                var mutation = SourceMutation.ClearCsvRow(path, index, rows.Count + 1, header.Count, reader.Fingerprint(headerHash));
                while (values.Count < header.Count) values.Add("");

                string artist = "", title = "", album = "", uri = "", desc = "";
                int length = -1;
                int minAlbumTrackCount = -1, maxAlbumTrackCount = -1;

                if (artistIndex     >= 0) artist = values[artistIndex];
                if (trackIndex      >= 0) title  = values[trackIndex];
                if (albumIndex      >= 0) album  = values[albumIndex];
                if (descIndex       >= 0) desc   = values[descIndex];
                if (ytIdIndex       >= 0) uri    = values[ytIdIndex];
                if (trackCountIndex >= 0)
                {
                    string a = values[trackCountIndex].Trim();
                    if (a.Length == 0 || a == "-1")
                    {
                        minAlbumTrackCount = -1;
                        maxAlbumTrackCount = -1;
                    }
                    else if (a.Last() == '-' && int.TryParse(a.AsSpan(0, a.Length - 1), out int n))
                        maxAlbumTrackCount = n;
                    else if (a.Last() == '+' && int.TryParse(a.AsSpan(0, a.Length - 1), out n))
                        minAlbumTrackCount = n;
                    else if (int.TryParse(a, out n))
                    {
                        minAlbumTrackCount = n;
                        maxAlbumTrackCount = n;
                    }
                }
                if (lengthIndex >= 0)
                {
                    try { length = (int)ParseTrackLength(values[lengthIndex], timeUnit); }
                    catch { log.Warn($"Couldn't parse track length \"{values[lengthIndex]}\" with format \"{timeUnit}\""); }
                }

                if (title.Length == 0 && album.Length == 0 && artist.Length == 0)
                    continue;

                // Album row: no title, has album name
                if (title.Length == 0 && album.Length > 0)
                {
                    var query = new AlbumQuery
                    {
                        Artist        = artist,
                        Album         = album,
                        URI           = uri,
                    };
                    var itemNumber = rows.Count + 1;
                    rows.Add(new AlbumJob(query)
                    {
                        ItemNumber = itemNumber,
                        LineNumber = index,
                        SourceMutation = mutation,
                        ExtractorFolderCond = new FolderConditionPatch
                        {
                            MinTrackCount = minAlbumTrackCount >= 0 ? minAlbumTrackCount : null,
                            MaxTrackCount = maxAlbumTrackCount >= 0 ? maxAlbumTrackCount : null,
                        },
                    });
                }
                else if (ytParse)
                {
                    var song = await YouTube.ParseSongInfo(title, artist, uri, length, desc, log: log);
                    song.ItemNumber = rows.Count + 1;
                    song.LineNumber = index;
                    song.SourceMutation = mutation;
                    rows.Add(song);
                }
                else
                {
                    var query = new SongQuery { Artist = artist, Title = title, Album = album, URI = uri, Length = length };
                    var itemNumber = rows.Count + 1;
                    rows.Add(new SongJob(query)
                    {
                        ItemNumber = itemNumber,
                        LineNumber = index,
                        SourceMutation = mutation,
                    });
                }
            }

            if (ytParse)
                YouTube.StopService();

            return rows;
        }

        static double ParseTrackLength(string duration, string format)
        {
            if (string.IsNullOrEmpty(format))
                throw new ArgumentException("Duration format string empty");
            duration = LettersRegex().Replace(duration, "");
            if (format == AutoTimeFormat)
            {
                // Seconds, or a clock time: "124", "2:04", "1:02:04".
                format = duration.Count(c => c == ':') switch { 0 => "s", 1 => "m:s", _ => "h:m:s" };
            }
            var formatParts   = NonWordRegex().Split(format).Where(s => !string.IsNullOrEmpty(s)).ToArray();
            var durationParts = NonWordRegex().Split(duration).Where(s => !string.IsNullOrEmpty(s)).ToArray();
            if (formatParts is ["m", "s"] && durationParts.Length == 3 && duration.Count(c => c == ':') == 2)
                formatParts = ["h", "m", "s"];
            if (durationParts.Length != formatParts.Length)
                throw new FormatException($"Duration '{duration}' does not match time format '{format}'.");

            double totalSeconds = 0;
            for (int i = 0; i < formatParts.Length; i++)
            {
                switch (formatParts[i])
                {
                    case "h":  totalSeconds += double.Parse(durationParts[i], CultureInfo.InvariantCulture) * 3600; break;
                    case "m":  totalSeconds += double.Parse(durationParts[i], CultureInfo.InvariantCulture) * 60;   break;
                    case "s":  totalSeconds += double.Parse(durationParts[i], CultureInfo.InvariantCulture);         break;
                    case "ms": totalSeconds += double.Parse(durationParts[i], CultureInfo.InvariantCulture) / Math.Pow(10, durationParts[i].Length); break;
                }
            }
            return totalSeconds;
        }

        public const string AutoTimeFormat = "auto";

        public static void ValidateTimeFormat(string format)
        {
            if (format == AutoTimeFormat)
                return;
            var parts = NonWordRegex()
                .Split(format)
                .Where(part => !string.IsNullOrWhiteSpace(part))
                .ToArray();

            if (parts.Length == 0)
                throw new ArgumentException("Invalid CSV time format: expected at least one of h, m, s, or ms.");

            foreach (var part in parts)
            {
                if (part is not ("h" or "m" or "s" or "ms"))
                    throw new ArgumentException($"Invalid CSV time format unit '{part}'. Supported units are h, m, s, and ms.");
            }
        }
    }
