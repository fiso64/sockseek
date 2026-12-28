using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Services;

public sealed class FileOrganizationException : IOException
{
    public FileOrganizationException(string message, string sourcePath, string targetPath, Exception innerException)
        : base($"{message} {innerException.Message}", innerException)
    {
        SourcePath = sourcePath;
        TargetPath = targetPath;
    }

    public string SourcePath { get; }
    public string TargetPath { get; }
}

// Context object passed to music-variable extractors and name-format helpers.
// Constructed from a SongJob so name format works uniformly across single songs and album files.
public struct FileManagerContext
{
    public Job Job;
    public string ExtractorName;  // {extractor}
    public string InputSource;    // {input}
    public string OutputDir;      // {output-dir}
    public string ConfigDir;      // {configdir}
    public string? ListFolder;  // {list-folder}; null falls back to the job's own name
    public string? FallbackFilename; // stands in for the peer's filename for a fallback source
    public SongQuery Query;         // artist, title, album, length, uri, artistMaybeWrong
    public FileCandidate? Candidate;    // slsk-filename, slsk-foldername
    public PeerFileTarget? PeerTarget;  // exact remote identity; does not imply search evidence
    public string? DownloadPath;  // path, path-noext, ext
    public JobTerminalOutcome TerminalOutcome;
    public JobSkipReason SkipReason;
    public JobFailureReason FailureReason;
    public bool IsNotAudio;
    public int LineNumber;
    public int ItemNumber;
    public string? RemoteBaseDir;

    public static FileManagerContext FromSongJob(SongJob song, Job job, string? remoteBaseDir = null)
    {
        return new FileManagerContext
        {
            Job = job,
            Query = song.Query,
            Candidate = song.ResolvedTarget ?? song.Candidates?.FirstOrDefault(),
            PeerTarget = song.ResolvedPeerTarget ?? song.Candidates?.FirstOrDefault()?.Target,
            DownloadPath = song.DownloadPath,
            TerminalOutcome = song.TerminalOutcome,
            SkipReason = song.SkipReason,
            FailureReason = song.FailureReason,
            LineNumber = song.LineNumber,
            ItemNumber = song.ItemNumber,
            RemoteBaseDir = remoteBaseDir,
            FallbackFilename = song.Fallback?.Title is { } title ? title + Path.GetExtension(song.DownloadPath) : null,
        };
    }

}

public sealed class OutputScope
{
    private readonly string[] listFolderSegments;

    private OutputScope(IEnumerable<string> listFolderSegments)
    {
        this.listFolderSegments = listFolderSegments.ToArray();
    }

    public static OutputScope Empty { get; } = new([]);

    public string ListFolder => listFolderSegments.Length == 0
        ? ""
        : Path.Join(listFolderSegments);

    public static string OutputParentDir(OutputSettings output)
        => string.IsNullOrWhiteSpace(output.ParentDir)
            ? Directory.GetCurrentDirectory()
            : output.ParentDir;

    public string DefaultDirectory(OutputSettings output)
        => listFolderSegments.Length == 0
            ? OutputParentDir(output)
            : Path.Join([OutputParentDir(output), .. listFolderSegments]);

    public string ScopedPath(OutputSettings output, params string[] pathParts)
        => Path.Join([DefaultDirectory(output), .. pathParts]);

    public OutputScope WithListFolder(string? folderName, string invalidReplaceStr)
    {
        var cleaned = CleanListFolderSegment(folderName, invalidReplaceStr);
        if (string.IsNullOrEmpty(cleaned))
            return this;

        return new OutputScope(listFolderSegments.Append(cleaned));
    }

    public static OutputScope ForPreparedJob(Job job, OutputScope inherited, OutputSettings output)
        => JobCreatesListFolder(job)
            ? inherited.WithListFolder(job.DefaultFolderName(), output.InvalidReplaceStr)
            : inherited;

    private static bool JobCreatesListFolder(Job job)
        => job is JobList or SongGroupsJob or AlbumGroupsJob;

    private static string CleanListFolderSegment(string? folderName, string invalidReplaceStr)
        => string.IsNullOrWhiteSpace(folderName)
            ? ""
            : Utils.FitPathComponent(folderName.ReplaceInvalidChars(invalidReplaceStr).Trim(' ', '.'));
}


public delegate string PlaceDownloadedFile(FileDownloadJob file, string destination, string cleanupRoot);

public class FileManager
{
    readonly Job job;
    // Final album organization skips files already placed as individual tracks finished.
    readonly HashSet<object> organized = new();
    readonly Lock sync = new();
    public string? remoteBaseDir { get; private set; }
    private readonly OutputSettings output;
    private readonly ExtractionSettings extraction;
    private readonly OutputScope outputScope;
    private readonly ILogger<FileManager> logger;
    private int metadataReadFailureLogged;

    private string OutputParentDir => OutputScope.OutputParentDir(output);

    public FileManager(
        Job job,
        OutputSettings output,
        ExtractionSettings extraction,
        ILogger<FileManager> logger,
        OutputScope outputScope)
    {
        this.job = job;
        this.output = output;
        this.extraction = extraction;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.outputScope = outputScope;
    }

    /// <summary>
    /// The final path of a file whose format does not read the downloaded file, named before
    /// it is downloaded. A fallback source has no <paramref name="target"/> but a filename.
    /// </summary>
    public string PlannedPath(FileDownloadJob file, PeerFileTarget? target, string? fallbackFilename = null,
        bool withExtension = true)
    {
        lock (sync)
        {
            var context = NameFormatContext(file) with
            {
                PeerTarget = target,
                Candidate = null,
                FallbackFilename = fallbackFilename,
            };
            return RenderPath(context, withExtension);
        }
    }

    internal void MarkOrganized(FileDownloadJob file)
    {
        lock (sync) organized.Add(file);
    }

    public void SetremoteBaseDir(string? dir)
    {
        lock (sync)
            this.remoteBaseDir = dir != null ? Utils.NormalizedPath(dir) : null;
    }

    // Organizes all files in a completed album download.
    public void OrganizeAlbum(Job albumJob, List<FileDownloadJob> allFiles, bool remainingOnly = true, PlaceDownloadedFile? placeFile = null)
    {
        lock (sync)
        {
            var tracks = allFiles.OfType<SongJob>().ToList();
            foreach (var track in tracks)
            {
                if (remainingOnly && organized.Contains(track))
                    continue;
                OrganizeDownloadedFile(track, placeFile);
            }

            // A format named before the download placed the other files with the tracks.
            if (!output.PlacesAfterDownload)
                return;
            var nonAudioToOrganize = allFiles.OfType<RemoteFileJob>().ToList();
            if (nonAudioToOrganize.Count == 0)
                return;

            var completedAudioPaths = tracks
                .Where(f => f.IsSuccessfulTerminal && !string.IsNullOrEmpty(f.DownloadPath))
                .Select(f => f.DownloadPath!)
                .ToList();
            string parent = completedAudioPaths.Count == 0 ? OutputParentDir : Utils.GreatestCommonDirectory(
                completedAudioPaths);

            foreach (var file in nonAudioToOrganize)
            {
                if (remainingOnly && organized.Contains(file))
                    continue;
                OrganizeNonAudio(file, parent, placeFile);
            }
        }
    }

    public void OrganizeDownloadedFile(SongJob song, PlaceDownloadedFile? placeFile = null)
    {
        lock (sync)
        {
            if (string.IsNullOrEmpty(song.DownloadPath))
                return;

            if (!output.PlacesAfterDownload)
            {
                organized.Add(song);
                return;
            }

            string newFilePath = RenderPath(NameFormatContext(song));
            PlaceOrganizedFile(song, newFilePath, placeFile);
        }
    }

    private void OrganizeNonAudio(RemoteFileJob file, string parent, PlaceDownloadedFile? placeFile)
    {
        if (string.IsNullOrEmpty(file.DownloadPath))
            return;

        // Beside the tracks, keeping the file's folders below the album folder.
        string? part = null;
        string directory = Utils.NormalizedPath(Utils.GetDirectoryNameSlsk(file.Target.Filename));
        if (remoteBaseDir != null && Utils.IsInDirectory(directory, remoteBaseDir, true))
            part = Path.GetRelativePath(remoteBaseDir, directory);

        string newFilePath = Path.Join(parent, part, Path.GetFileName(file.DownloadPath));

        PlaceOrganizedFile(file, newFilePath, placeFile);
    }

    private void PlaceOrganizedFile(FileDownloadJob file, string destination, PlaceDownloadedFile? placeFile)
    {
        string source = file.DownloadPath!;
        if (Utils.NormalizedPath(destination) != Utils.NormalizedPath(source))
        {
            string cleanupRoot = CleanupRootForSourcePath(source);
            try
            {
                if (placeFile != null)
                    destination = placeFile(file, destination, cleanupRoot);
                else
                    Utils.MoveAndDeleteParent(source, destination, cleanupRoot);
            }
            catch (Exception ex)
            {
                throw new FileOrganizationException(
                    $"Failed to move organized file from '{source}' to '{destination}'.", source, destination, ex);
            }
        }
        file.DownloadPath = destination;
        organized.Add(file);
    }

    private FileManagerContext NameFormatContext(FileDownloadJob file)
        => (file is SongJob song
            ? FileManagerContext.FromSongJob(song, job, remoteBaseDir)
            : new FileManagerContext
            {
                Job = job,
                Query = job.QueryTrack ?? new SongQuery(),
                PeerTarget = (file as RemoteFileJob)?.Target,
                DownloadPath = file.DownloadPath,
                IsNotAudio = true,
                LineNumber = file.LineNumber,
                ItemNumber = file.ItemNumber,
                RemoteBaseDir = remoteBaseDir,
            }) with
        {
            ExtractorName = extraction.InputType.ToInputName(),
            InputSource = extraction.Input ?? "",
            OutputDir = OutputParentDir,
            ListFolder = outputScope.ListFolder,
            ConfigDir = job.Config?.RuntimePathContext.ConfigDir ?? "",
        };

    private string RenderPath(FileManagerContext context, bool withExtension = true)
    {
        var structural = GetStructuralNameFormatContext(context);
        var components = NameFormatVariableProvider.Components(ApplyNameFormat(output.NameFormat, context),
            structural.RemotePath, output.InvalidReplaceStr);
        components[^1] = NameFormatVariableProvider.WithExtension(
            output.NameFormat, components[^1], withExtension ? structural.OutputExtension : "");
        return Path.Join([OutputParentDir, .. components.Select(Utils.FitPathComponent)]);
    }

    private string CleanupRootForSourcePath(string sourcePath)
    {
        var stagingRoot = OutputStaging.Root(output);
        return Utils.IsInDirectory(sourcePath, stagingRoot, strict: true)
            ? stagingRoot
            : OutputParentDir;
    }

    private string ApplyNameFormat(string format, FileManagerContext ctx)
    {
        TagLib.File? tagFile = null;
        bool tried = false;
        TagLib.File? getTagFile()
        {
            if (!tried)
            {
                tried = true;
                try { tagFile = TagLib.File.Create(ctx.DownloadPath, Utils.AudioMetadataReadStyle); }
                catch (Exception ex)
                {
                    if (Interlocked.Exchange(ref metadataReadFailureLogged, 1) == 0)
                        DownloadLogMessages.MetadataReadFailed(logger, ex.GetType().Name);
                }
            }
            return tagFile;
        }
        try { return ApplyNameFormatInternal(format, output.InvalidReplaceStr, ctx, getTagFile); }
        finally { tagFile?.Dispose(); }
    }

    static string ApplyNameFormatInternal(string format, string invalidReplaceStr, FileManagerContext ctx, Func<TagLib.File?> getTagFile)
        => NameFormatRenderer.Render(
            format,
            invalidReplaceStr,
            new MusicNameFormatVariableProvider(ctx, getTagFile),
            rejectUnsupportedVariables: true);

    // Music-only enrichment. Structural variables are resolved by
    // NameFormatVariableProvider for every download type.
    private static readonly Dictionary<string, Func<FileManagerContext, TagLib.File?, string>> MusicVarExtractors = new()
    {
        // Tag-based (read from the downloaded file's embedded tags)
        { "artist",       (_, f) => f?.Tag.FirstPerformer ?? "" },
        { "artists",      (_, f) => f != null ? string.Join(" & ", f.Tag.Performers) : "" },
        { "albumartist",  (_, f) => f?.Tag.FirstAlbumArtist ?? "" },
        { "albumartists", (_, f) => f != null ? string.Join(" & ", f.Tag.AlbumArtists) : "" },
        { "title",        (_, f) => f?.Tag.Title ?? "" },
        { "album",        (_, f) => f?.Tag.Album ?? "" },
        { "year",         (_, f) => f?.Tag.Year.ToString() ?? "" },
        { "track",        (_, f) => f?.Tag.Track.ToString("D2") ?? "" },
        { "disc",         (_, f) => f?.Tag.Disc.ToString() ?? "" },
        { "length",       (_, f) => f is null ? "" : ConditionFile.From(f).Length?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "" },

        // Search-query fields (from the original query, prefix 's' = "source")
        { "sartist",  (ctx, _) => ctx.Query.Artist },
        { "sartists", (ctx, _) => ctx.Query.Artist },
        { "stitle",   (ctx, _) => ctx.Query.Title },
        { "salbum",   (ctx, _) => ctx.Query.Album },
        { "slength",  (ctx, _) => ctx.Query.Length.ToString() },
        { "uri",      (ctx, _) => ctx.Query.URI },
        { "url",      (ctx, _) => ctx.Query.URI },

        { "artist-maybe-wrong", (ctx, _) => ctx.Query.ArtistMaybeWrong.ToString().ToLower() },
        { "row",              (ctx, _) => ctx.LineNumber.ToString() },
        { "line",             (ctx, _) => ctx.LineNumber.ToString() },
        { "snum",             (ctx, _) => ctx.ItemNumber.ToString() },
    };

    // Generic values available after a local payload exists.
    private static readonly Dictionary<string, Func<FileManagerContext, string>> PostDownloadVarExtractors = new()
    {
        { "is-audio",         ctx => (!ctx.IsNotAudio).ToString().ToLower() },
        { "path",             ctx => LocalCommandPath(ctx.DownloadPath) },
        { "path-noext",       ctx => LocalCommandPathNoExtension(ctx.DownloadPath) },
    };

    // Outcome values only make sense to on-complete commands. Name formatting
    // runs while a successful payload is being organized, before terminal commit.
    private static readonly Dictionary<string, Func<FileManagerContext, string>> OnCompleteVarExtractors = new()
    {
        { "terminal-outcome", ctx => ctx.TerminalOutcome.ToString() },
        { "skip-reason",      ctx => ctx.SkipReason.ToString() },
        { "failure-reason",   ctx => ctx.FailureReason.ToString() },
    };

    private static readonly HashSet<string> NoCleanSeparatorVars = new()
    {
        "path",
        "path-noext",
    };

    private static readonly HashSet<string> TagVars = new()
    {
        "artist", "artists", "albumartist", "albumartists",
        "title", "album", "year", "track", "disc", "length"
    };

    /// <summary>Whether the name format needs the downloaded file: its tags or its local path.</summary>
    public static bool ReadsDownloadedFile(string format)
        => NameFormatRenderer.VariableNames(format)
            .Any(name => TagVars.Contains(name) || PostDownloadVarExtractors.ContainsKey(name));

    public static bool HasTagVariables(string x)
    {
        return TagVars.Any(v => x.Contains($"{{{v}}}"));
    }

    private static string LocalCommandPath(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? ""
            : Path.GetFullPath(path).TrimEnd('/').TrimEnd('\\');

    private static string LocalCommandPathNoExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var fullPath = Path.GetFullPath(path);
        return Path.Combine(Path.GetDirectoryName(fullPath) ?? "", Path.GetFileNameWithoutExtension(fullPath));
    }

    private static string GetFolderName(string? remoteFilename, string? remoteBaseDir)
    {
        if (string.IsNullOrEmpty(remoteBaseDir) || string.IsNullOrEmpty(remoteFilename))
        {
            if (!string.IsNullOrEmpty(remoteBaseDir))
                return Path.GetFileName(Utils.NormalizedPath(remoteBaseDir)) ?? "";
            if (!string.IsNullOrEmpty(remoteFilename))
                return Path.GetFileName(Path.GetDirectoryName(Utils.NormalizedPath(remoteFilename))) ?? "";
            return "";
        }

        string normalizedRbd = Utils.NormalizedPath(remoteBaseDir);
        string d = Path.GetDirectoryName(Utils.NormalizedPath(remoteFilename)) ?? "";
        string r = Path.GetFileName(normalizedRbd) ?? "";
        string result = Path.Join(r, Path.GetRelativePath(normalizedRbd, d));
        return result;
    }

    private static string GetRelativeRemoteDirectory(string filename, string? remoteBaseDir)
    {
        if (string.IsNullOrEmpty(filename) || string.IsNullOrEmpty(remoteBaseDir))
            return "";

        string root = Utils.NormalizedPath(remoteBaseDir);
        string directory = Path.GetDirectoryName(Utils.NormalizedPath(filename)) ?? "";
        string relative = Path.GetRelativePath(root, directory);
        return relative == "." ? "" : relative;
    }

    // The downloaded folder, plus the file's folders inside it.
    private static string GetDownloadedFolder(string filename, string? remoteBaseDir)
    {
        if (string.IsNullOrEmpty(remoteBaseDir))
            return "";
        string root = Utils.NormalizedPath(remoteBaseDir);
        string path = Utils.NormalizedPath(filename);
        string relative = path.StartsWith(root + '/', StringComparison.Ordinal)
            ? Path.GetDirectoryName(Path.GetRelativePath(root, path)) ?? ""
            : "";
        return Path.Join(Path.GetFileName(root), relative);
    }

    internal static NameFormatContext GetStructuralNameFormatContext(FileManagerContext context)
    {
        PeerFileTarget? target = context.PeerTarget ?? context.Candidate?.Target;
        string filename = target?.Filename ?? context.FallbackFilename ?? "";
        string[] relativeComponents = GetRelativeRemoteDirectory(filename, context.RemoteBaseDir).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        string outputExtension = !string.IsNullOrWhiteSpace(context.DownloadPath)
            ? Path.GetExtension(context.DownloadPath)
            : NameFormatVariableProvider.RemoteExtension(filename, target?.Extension);

        return new NameFormatContext(
            target?.Username ?? "",
            filename,
            relativeComponents,
            GetFolderName(filename, context.RemoteBaseDir),
            GetDownloadedFolder(filename, context.RemoteBaseDir),
            context.Job.ItemNameOrSource(),
            context.ListFolder ?? context.Job.DefaultFolderName(),
            context.OutputDir,
            context.Job.GetType().Name.Replace("Job", ""),
            outputExtension,
            context.ExtractorName,
            context.InputSource,
            context.ConfigDir);
    }

    private sealed class MusicNameFormatVariableProvider : INameFormatVariableProvider
    {
        private static readonly IReadOnlyCollection<NameFormatVariableDescriptor> MusicCapabilities =
            Array.AsReadOnly(MusicVarExtractors.Keys.Select(name => new NameFormatVariableDescriptor(
                name,
                NameFormatVariableApplicability.Music,
                NameFormatEvaluationPhase.MusicFinalization)).ToArray());

        private static readonly IReadOnlyCollection<NameFormatVariableDescriptor> PostDownloadCapabilities =
            Array.AsReadOnly(PostDownloadVarExtractors.Keys.Select(name => new NameFormatVariableDescriptor(
                name,
                NameFormatVariableApplicability.Shared,
                NameFormatEvaluationPhase.Completion)).ToArray());

        private static readonly IReadOnlyCollection<NameFormatVariableDescriptor> OnCompleteCapabilities =
            Array.AsReadOnly(OnCompleteVarExtractors.Keys.Select(name => new NameFormatVariableDescriptor(
                name,
                NameFormatVariableApplicability.Shared,
                NameFormatEvaluationPhase.OnComplete)).ToArray());

        internal static readonly IReadOnlyCollection<NameFormatVariableDescriptor> NameFormatCapabilities =
            Array.AsReadOnly(NameFormatVariableProvider.Capabilities
                .Concat(PostDownloadCapabilities)
                .Concat(MusicCapabilities)
                .ToArray());

        internal static readonly IReadOnlyCollection<NameFormatVariableDescriptor> AllCapabilities =
            Array.AsReadOnly(NameFormatCapabilities
                .Concat(OnCompleteCapabilities)
                .ToArray());

        private static readonly IReadOnlyCollection<string> NameFormatVariables =
            Array.AsReadOnly(NameFormatCapabilities.Select(capability => capability.Name).ToArray());

        private static readonly IReadOnlyCollection<string> AllVariables =
            Array.AsReadOnly(AllCapabilities.Select(capability => capability.Name).ToArray());

        private readonly FileManagerContext context;
        private readonly Func<TagLib.File?> getFile;
        private readonly NameFormatVariableProvider structural;
        private readonly bool includeOnCompleteVariables;

        public MusicNameFormatVariableProvider(
            FileManagerContext context,
            Func<TagLib.File?> getFile,
            bool includeOnCompleteVariables = false)
        {
            this.context = context;
            this.getFile = getFile;
            this.includeOnCompleteVariables = includeOnCompleteVariables;
            structural = new NameFormatVariableProvider(GetStructuralNameFormatContext(context));
        }

        public IReadOnlyCollection<string> SupportedVariables
            => includeOnCompleteVariables ? AllVariables : NameFormatVariables;

        public IReadOnlyCollection<NameFormatVariableDescriptor> VariableDescriptors
            => includeOnCompleteVariables ? AllCapabilities : NameFormatCapabilities;

        public bool TryResolve(string name, out NameFormatVariableValue value)
        {
            if (structural.TryResolve(name, out value))
                return true;

            if (PostDownloadVarExtractors.TryGetValue(name, out var postDownloadExtractor))
            {
                var kind = NoCleanSeparatorVars.Contains(name)
                    ? NameFormatValueKind.Raw
                    : NameFormatValueKind.Component;
                value = new NameFormatVariableValue(postDownloadExtractor(context), kind);
                return true;
            }

            if (!MusicVarExtractors.TryGetValue(name, out var extractor))
            {
                if (includeOnCompleteVariables
                    && OnCompleteVarExtractors.TryGetValue(name, out var onCompleteExtractor))
                {
                    value = new NameFormatVariableValue(
                        onCompleteExtractor(context),
                        NameFormatValueKind.Component);
                    return true;
                }

                value = default;
                return false;
            }

            var tagFile = TagVars.Contains(name) ? getFile() : null;
            value = new NameFormatVariableValue(
                extractor(context, tagFile),
                NameFormatValueKind.Component);
            return true;
        }
    }

    public static bool TryGetCleanVarValue(string x, FileManagerContext ctx, Func<TagLib.File?> getFile, string replaceWith, out string res)
    {
        var provider = new MusicNameFormatVariableProvider(ctx, getFile);
        if (provider.TryResolve(x, out var value))
        {
            res = value.Kind switch
            {
                NameFormatValueKind.Raw => value.Value,
                NameFormatValueKind.Path => value.Value.CleanPath(replaceWith),
                _ => value.Value.ReplaceInvalidChars(replaceWith),
            };
            return true;
        }

        res = x.ReplaceInvalidChars(replaceWith);
        return false;
    }

    public static IEnumerable<string> GetAllVariableNames()
    {
        return MusicNameFormatVariableProvider.AllCapabilities.Select(capability => capability.Name);
    }

    internal static IReadOnlyCollection<NameFormatVariableDescriptor> GetNameFormatVariableDescriptors()
        => MusicNameFormatVariableProvider.AllCapabilities;

    internal static bool TryResolveNameFormatVariable(
        string name,
        FileManagerContext context,
        Func<TagLib.File?> getFile,
        out NameFormatVariableValue value,
        bool includeOnCompleteVariables = false)
        => new MusicNameFormatVariableProvider(
            context,
            getFile,
            includeOnCompleteVariables).TryResolve(name, out value);

    /// <param name="replaceQuotes">Whether double quotes in the values become single quotes.</param>
    public static string ReplaceVariables(string x, FileManagerContext ctx, TagLib.File? tagFile,
        Func<string, string>? escape = null)
    {
        var provider = new MusicNameFormatVariableProvider(
            ctx,
            () => tagFile,
            includeOnCompleteVariables: true);
        foreach (string key in provider.SupportedVariables)
        {
            var k = '{' + key + '}';
            if (x.Contains(k) && provider.TryResolve(key, out var value))
            {
                x = x.Replace(k, escape == null ? value.Value : escape(value.Value));
            }
        }
        return x;
    }
}
