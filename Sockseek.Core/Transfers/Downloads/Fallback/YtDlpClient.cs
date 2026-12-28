using Sockseek.Api;
using System.Diagnostics;
using System.Text.Json;
using Sockseek.Core.Extractors;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

public sealed class YtDlpSongDownloadFallback(IYtDlpClient client) : ISongDownloadFallback
{
    public bool CanRun(SongJob song, DownloadSettings settings)
        => settings.YtDlp.UseYtdlp;

    public async Task<JobOutcome?> TryDownloadAsync(
        SongJob song,
        DownloadSettings settings,
        FileManager organizer,
        IJobLog? log,
        CancellationToken ct,
        Action<FallbackTransferDescriptor>? transferStarting = null)
    {
        if (!CanRun(song, settings))
            return null;

        song.Fallback = new FallbackSource("yt-dlp");
        song.UpdateActivity(JobActivityPhase.SearchingFallback);
        var results = await client.SearchAsync(song.Query, log, ct);
        if (results.Count == 0)
            return null;

        var result = results[0];
        var sourceName = string.IsNullOrWhiteSpace(result.Title)
            ? $"{song.Query.Artist} - {song.Query.Title}"
            : result.Title;
        var savePathNoExt = OutputFinalizer.GetFallbackDownloadPathNoExt(settings, song, organizer, sourceName);
        song.Fallback = new FallbackSource("yt-dlp", sourceName, result.Id);
        song.UpdateActivity(JobActivityPhase.DownloadingFallback);
        transferStarting?.Invoke(new FallbackTransferDescriptor(result.Id, savePathNoExt));
        var downloadPath = await client.DownloadAsync(
            result.Id,
            savePathNoExt,
            settings.YtDlp.YtdlpArgument ?? "",
            log,
            ct,
            () => song.UpdateActivity(JobActivityPhase.ProcessingFallback));

        return string.IsNullOrWhiteSpace(downloadPath)
            ? null
            : JobOutcome.Done(downloadPath, downloadSource: SongDownloadSource.Fallback);
    }
}

public sealed record YtDlpSearchResult(int Length, string Id, string Title);

public interface IYtDlpClient
{
    Task<IReadOnlyList<YtDlpSearchResult>> SearchAsync(SongQuery query, IJobLog? log, CancellationToken ct);

    Task<string> DownloadAsync(string id, string savePathNoExt, string ytdlpArgument, IJobLog? log, CancellationToken ct, Action? processing = null);
}

public sealed class YtDlpClient : IYtDlpClient
{
    public async Task<IReadOnlyList<YtDlpSearchResult>> SearchAsync(SongQuery query, IJobLog? log, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var results = await YtDlpCommand.SearchAsync(query, log, ct);
        ct.ThrowIfCancellationRequested();
        return results
            .Select(result => new YtDlpSearchResult(result.length, result.id, result.title))
            .ToList();
    }

    public async Task<string> DownloadAsync(string id, string savePathNoExt, string ytdlpArgument, IJobLog? log, CancellationToken ct, Action? processing = null)
    {
        ct.ThrowIfCancellationRequested();
        string destination = Path.GetDirectoryName(Path.GetFullPath(savePathNoExt))!;
        string root = Path.Combine(destination, OutputStaging.DirectoryName);
        Directory.CreateDirectory(root);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join('\0', id, Path.GetFileName(savePathNoExt), ytdlpArgument))));
        string stage = Path.Combine(root, key);
        // Concurrent requests for the same output must never append to the same partial.
        using var lease = TryClaim(stage + ".lock");
        if (lease == null) stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
        CleanPartialDownloads(stage, keepHttp: lease != null);
        Directory.CreateDirectory(stage);
        bool publishing = false;
        try
        {
            // yt-dlp knows the actual protocol and format only after selecting the media.
            string prefix = Path.Combine(stage, "%(protocol)s-%(format_id)s", Path.GetFileName(savePathNoExt));
            string media = Path.GetFullPath(await YtDlpCommand.DownloadAsync(id, prefix, ytdlpArgument, log, ct, processing));
            ct.ThrowIfCancellationRequested();
            publishing = true;
            string finalMedia = media;
            foreach (string format in Directory.EnumerateDirectories(stage))
            {
                foreach (string file in Directory.EnumerateFiles(format, "*", SearchOption.AllDirectories))
                {
                    if (file == media || file.EndsWith(".part", StringComparison.Ordinal)) continue;
                    string target = Path.Combine(destination, Path.GetRelativePath(format, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    Utils.Move(file, target);
                }
                if (Utils.IsInDirectory(media, format, strict: true))
                    finalMedia = Path.Combine(destination, Path.GetRelativePath(format, media));
            }
            if (finalMedia != media)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(finalMedia)!);
                Utils.Move(media, finalMedia);
            }
            Directory.Delete(stage, recursive: true);
            return finalMedia;
        }
        finally
        {
            if (!publishing) CleanPartialDownloads(stage, keepHttp: lease != null);
        }
    }

    private static FileStream? TryClaim(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) when (File.Exists(path)) { return null; }
    }

    private static void CleanPartialDownloads(string stage, bool keepHttp)
    {
        if (!Directory.Exists(stage)) return;
        foreach (string format in Directory.GetDirectories(stage))
        {
            // Resume a plain HTTP file by byte offset. Restart segmented formats
            // because their fragment checkpoint can disagree with the partial media.
            string name = Path.GetFileName(format);
            if (keepHttp && (name.StartsWith("http-", StringComparison.Ordinal) || name.StartsWith("https-", StringComparison.Ordinal)))
            {
                bool hasPartial = false;
                foreach (string file in Directory.EnumerateFiles(format, "*", SearchOption.AllDirectories))
                {
                    if (file.EndsWith(".part", StringComparison.Ordinal)) hasPartial = true;
                    else File.Delete(file);
                }
                if (hasPartial) continue;
            }
            Directory.Delete(format, recursive: true);
        }
        if (!Directory.EnumerateFileSystemEntries(stage).Any()) Directory.Delete(stage);
    }
}

internal static class YtDlpCommand
{
    private const string ProcessingMarker = "sockseek-fallback-processing";
    private const string DownloadPathPrefix = "sockseek-download-path:";
    private const string DownloadResultPrefix = "sockseek-download-result:";
    private const string DownloadResultTemplate =
        "[%(filepath)j,%(id)j,%(title)j,%(webpage_url)j,%(extractor)j,%(format_id)j,%(ext)j,%(duration)j]";
    private static readonly string[] ResultArguments =
        ["--print", $"after_move:{DownloadResultPrefix}{DownloadResultTemplate}", "--print", $"post_process:{ProcessingMarker}"];

    public static async Task<List<(int length, string id, string title)>> SearchAsync(SongQuery query, IJobLog? log = null, CancellationToken ct = default)
    {
        log ??= ExtractorContext.None.Log;
        string search = query.Artist.Length > 0 ? $"{query.Artist} - {query.Title}" : query.Title;
        var result = await RunAsync([$"ytsearch3:{search}", "--dump-json"], [], log, ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"yt-dlp search failed with exit code {result.ExitCode}: {string.Join(Environment.NewLine, result.Stderr)}");

        List<(int, string, string)> results = [];
        foreach (var output in result.Stdout)
        {
            if (!TryParseSearchResult(output, out var parsed))
                continue;

            results.Add(parsed);
        }

        return results;
    }

    internal static bool TryParseSearchResult(string json, out (int length, string id, string title) result)
    {
        result = default;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!TryGetString(root, "id", out var id) || !TryGetString(root, "title", out var title))
                return false;

            var length = TryGetInt(root, "duration", out var duration)
                ? duration
                : -1;
            result = (length, id, title);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }

        static bool TryGetString(JsonElement element, string propertyName, out string value)
        {
            value = "";
            if (!element.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String)
                return false;

            value = property.GetString() ?? "";
            return value.Length > 0;
        }

        static bool TryGetInt(JsonElement element, string propertyName, out int value)
        {
            value = 0;
            if (!element.TryGetProperty(propertyName, out var property))
                return false;

            if (property.ValueKind == JsonValueKind.Number)
                return property.TryGetInt32(out value)
                    || (property.TryGetDouble(out var number) && TryRound(number, out value));

            if (property.ValueKind == JsonValueKind.String)
                return int.TryParse(property.GetString(), out value);

            return false;

            static bool TryRound(double number, out int value)
            {
                value = 0;
                if (number < int.MinValue || number > int.MaxValue)
                    return false;

                value = (int)Math.Round(number);
                return true;
            }
        }
    }

    public static async Task<string> DownloadAsync(string id, string savePathNoExt, string ytdlpArgument = "", IJobLog? log = null, CancellationToken ct = default, Action? processing = null)
    {
        log ??= ExtractorContext.None.Log;
        var arguments = BuildDownloadArguments(id, savePathNoExt, ytdlpArgument);

        var result = await RunAsync(arguments, ResultArguments, log, ct,
            line => { if (line == ProcessingMarker) processing?.Invoke(); });
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"yt-dlp download failed with exit code {result.ExitCode}: {string.Join(Environment.NewLine, result.Stderr)}");

        var downloadResult = result.Stdout
            .Select(TryParseDownloadResult)
            .Where(download => !string.IsNullOrWhiteSpace(download?.Filepath))
            .LastOrDefault();

        var outputPath = downloadResult?.Filepath;
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new InvalidOperationException("yt-dlp did not report an output path.");

        if (!File.Exists(outputPath))
            throw new FileNotFoundException($"yt-dlp reported output path '{outputPath}', but the file does not exist.", outputPath);

        log.Info("yt-dlp downloaded: " + FormatDownloadSuccess(downloadResult!));
        log.Debug("yt-dlp download result: " + FormatDownloadResult(downloadResult!));

        return outputPath;
    }

    // Titles and IDs come from strangers. They are filled in after the arguments are split,
    // so that none of them can add an argument, such as yt-dlp's --exec.
    internal static string[] BuildDownloadArguments(string id, string savePathNoExt, string ytdlpArgument = "")
    {
        if (ytdlpArgument.Length == 0)
            ytdlpArgument = YtDlpSettings.DefaultArgument;

        return [.. Utils.SplitArguments(ytdlpArgument).Select(argument => argument == "{id}" && id.StartsWith('-')
            ? $"https://www.youtube.com/watch?v={id}" // yt-dlp would read the ID as options.
            : argument
                .Replace("{id}", id)
                .Replace("{savepath}", savePathNoExt)
                .Replace("{savepath-noext}", savePathNoExt)
                .Replace("{savedir}", Path.GetDirectoryName(savePathNoExt)))];
    }

    internal static string? TryParseDownloadPath(string line)
        => TryParseDownloadResult(line)?.Filepath;

    internal static YtDlpDownloadResult? TryParseDownloadResult(string line)
    {
        if (line.StartsWith(DownloadPathPrefix, StringComparison.Ordinal))
        {
            var rawPath = line[DownloadPathPrefix.Length..];
            try
            {
                using var pathDoc = JsonDocument.Parse(rawPath);
                return pathDoc.RootElement.ValueKind == JsonValueKind.String
                    ? new YtDlpDownloadResult(pathDoc.RootElement.GetString())
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        if (!line.StartsWith(DownloadResultPrefix, StringComparison.Ordinal))
            return null;

        var rawResult = line[DownloadResultPrefix.Length..];
        try
        {
            using var doc = JsonDocument.Parse(rawResult);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 8)
                return null;

            var filepath = ParseYtDlpString(root[0]);
            return string.IsNullOrWhiteSpace(filepath)
                ? null
                : new YtDlpDownloadResult(
                    filepath,
                    ParseYtDlpString(root[1]),
                    ParseYtDlpString(root[2]),
                    ParseYtDlpString(root[3]),
                    ParseYtDlpString(root[4]),
                    ParseYtDlpString(root[5]),
                    ParseYtDlpString(root[6]),
                    ParseYtDlpInt(root[7]));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal sealed record YtDlpDownloadResult(
        string? Filepath,
        string? Id = null,
        string? Title = null,
        string? WebpageUrl = null,
        string? Extractor = null,
        string? FormatId = null,
        string? Ext = null,
        int? Duration = null);

    private static string FormatDownloadResult(YtDlpDownloadResult result)
    {
        var parts = new List<string>();
        Add("id", result.Id);
        Add("title", result.Title);
        Add("url", result.WebpageUrl);
        Add("extractor", result.Extractor);
        Add("format", result.FormatId);
        Add("ext", result.Ext);
        Add("duration", result.Duration?.ToString());
        Add("path", result.Filepath);
        return string.Join(", ", parts);

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
                parts.Add($"{name}={value}");
        }
    }

    internal static string FormatDownloadSuccess(YtDlpDownloadResult result)
    {
        var source = !string.IsNullOrWhiteSpace(result.Title) && !string.IsNullOrWhiteSpace(result.Id)
            ? $"{result.Title} ({result.Id})"
            : result.Title ?? result.Id ?? "unknown item";
        return $"{source} -> {DisplayPath(result.Filepath)}";
    }

    private static string DisplayPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "<unknown path>";

        try
        {
            var fullPath = Path.GetFullPath(path);
            var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), fullPath);
            return IsContainedRelativePath(relative) && relative.Length < fullPath.Length
                ? relative
                : path;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static bool IsContainedRelativePath(string path)
        => path != ".."
            && !path.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !path.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(path);

    private static string? ParseYtDlpString(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String)
            return element.GetString();
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return element.GetRawText();
    }

    private static int? ParseYtDlpInt(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (element.ValueKind == JsonValueKind.Number)
        {
            if (element.TryGetInt32(out var integer))
                return integer;
            if (element.TryGetDouble(out var number) && number >= int.MinValue && number <= int.MaxValue)
                return (int)Math.Round(number);
        }

        return element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), out var parsed)
            ? parsed
            : null;
    }

    internal sealed record ProcessResult(int ExitCode, IReadOnlyList<string> Stdout, IReadOnlyList<string> Stderr);

    private static Task<ProcessResult> RunAsync(string[] arguments, string[] unloggedArguments, IJobLog log,
        CancellationToken ct, Action<string>? output = null)
    {
        log.Info("yt-dlp " + string.Join(' ', arguments.Select(argument => argument.AsSpan().ContainsAny(' ', '"')
            ? $"\"{argument.Replace("\"", "\\\"")}\"" : argument)));
        return RunAsync(new ProcessStartInfo(FindYtDlp(), [.. arguments, .. unloggedArguments])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        }, log, ct, output);
    }

    internal static string FindYtDlp()
        => Utils.FindProgram("yt-dlp") ?? throw new FileNotFoundException("yt-dlp was not found in PATH.");

    internal static async Task<ProcessResult> RunAsync(ProcessStartInfo startInfo, IJobLog log,
        CancellationToken ct = default, Action<string>? output = null)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(startInfo)!;
        List<string> stdout = [], stderr = [];
        try
        {
            await foreach (var line in process.ReadAllLinesAsync(ct))
            {
                (line.StandardError ? stderr : stdout).Add(line.Content);
                if (!line.StandardError) output?.Invoke(line.Content);
            }
            await process.WaitForExitAsync(ct);
            foreach (var line in stderr) log.Info(line);
            return new ProcessResult(process.ExitCode, stdout, stderr);
        }
        finally
        {
            // Canceling output enumeration or a wait does not terminate yt-dlp.
            // Join the child on failure/cancellation as well as normal EOF.
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
        }
    }
}
