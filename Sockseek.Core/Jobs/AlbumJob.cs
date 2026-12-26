using Sockseek.Core.Snapshots;
using Sockseek.Core.Models;
using Sockseek.Core.Planning;

namespace Sockseek.Core.Jobs;
    public enum AlbumDirectoryResolutionPolicy
    {
        CompleteIfNeeded,
        UseSelectedSnapshot,
        RetrieveBeforeSelection,
    }

    public enum AlbumValidationRequirement
    {
        Standard,
        // Explicitly accepted input is not rechecked against discovery conditions.
        UserAccepted,
    }

    // Unified album job. If ResolvedTarget is null the engine searches; once
    // a folder is chosen it's set on ResolvedTarget and download proceeds.
    public class AlbumJob : DirectoryDownloadJob, IUpgradeable
    {
        public override JobSnapshotKind Kind => JobSnapshotKind.Album;
        internal override IReadOnlyList<Job> Children => FolderJobs;

        public AlbumQuery Query { get; set; }

        // Whole-folder acceptance may still exclude individual files. Apply this
        // after optional retrieval so browsing cannot reintroduce them.
        public IReadOnlySet<string>? ExcludedFilenames { get; set; }

        // SongQuery-shaped view of the album query (used for display and key computation).
        // Recomputed from Query so it stays current after preprocessing.
        public override SongQuery QueryTrack =>
            new SongQuery { Artist = Query.Artist, Title = Query.Album, URI = Query.URI };

        protected override bool DefaultCanBeSkipped => ValidationRequirement != AlbumValidationRequirement.UserAccepted;

        // Populated after search. Each element is one candidate folder version.
        public List<AlbumFolder> Results { get; set; } = new();
        private int releasedResultCount;
        internal int ResultCount => Results is { Count: > 0 } results ? results.Count : releasedResultCount;

        internal override void ReleaseSearchResults()
        {
            releasedResultCount = ResultCount;
            Results = [];
            base.ReleaseSearchResults();
        }

        // Non-empty only for album jobs produced by upgrading song jobs. Used to safely
        // deduplicate playlist tracks from the same album without merging explicit album jobs.
        public List<SongQuery> UpgradeSources { get; } = new();

        // Set by the engine after the user/callback selects a folder.
        // When pre-set (e.g. direct link), the search phase is skipped.
        private AlbumFolder? _resolvedTarget;
        private AlbumFolder? _folderJobsFolder;
        public AlbumFolder? ResolvedTarget
        {
            get => _resolvedTarget;
            set { if (!ReferenceEquals(_resolvedTarget, value)) { _resolvedTarget = value; OnPropertyChanged(); } }
        }

        // Runtime child jobs for the files of the currently selected/downloaded
        // album folder: a song for each audio file, a remote file for the rest.
        // AlbumFolder.Files stays as pure search-result candidate data.
        public List<FileDownloadJob> FolderJobs { get; } = [];
        internal IReadOnlyList<string>? ExistingPlaylistTracks { get; set; }

        public List<FileDownloadJob> EnsureFolderJobs(AlbumFolder folder)
        {
            if (!ReferenceEquals(_folderJobsFolder, folder))
            {
                FolderJobs.Clear();
                ClearDirectoryChildren();
                _folderJobsFolder = folder;
            }

            var existing = FolderJobs.Select(child => TargetOf(child).Identity).ToHashSet();
            foreach (var file in folder.Files)
            {
                if (existing.Add(file.Candidate.Target.Identity))
                    FolderJobs.Add(CreateFolderJob(file));
            }

            return FolderJobs;
        }

        public DirectoryTransferAttempt BeginAlbumTransferAttempt(AlbumFolder folder)
        {
            ArgumentNullException.ThrowIfNull(folder);
            var children = EnsureFolderJobs(folder);
            var attempt = BeginDirectoryAttempt(AlbumTransferPlanner.FromSelectedDirectory(folder));
            var byTarget = children.ToDictionary(child => TargetOf(child).Identity);
            MaterializeDirectoryChildren(attempt.Plan.Entries.Select(entry => byTarget[entry.Target.Identity]));
            BeginDirectoryTransfer();
            return attempt;
        }

        internal FileDownloadJob CreateFolderJob(AlbumFile file)
        {
            FileDownloadJob child = file.IsNotAudio
                ? new RemoteFileJob(file.Candidate.Target) { BelongsToAlbum = true }
                : new SongJob(new SongQuery(file.Query))
                {
                    ResolvedTarget = file.Candidate,
                    ExactTarget = !CanBeSkipped ? file.Candidate.Target : null,
                    Candidates = [file.Candidate],
                    FileSize = file.Candidate.Target.Size,
                };
            SubmissionIdentity.AssignExecutionChild(this, child);
            return child;
        }

        /// <summary>The peer file a child of this album downloads.</summary>
        internal static PeerFileTarget TargetOf(FileDownloadJob child) => child switch
        {
            SongJob song => song.ResolvedPeerTarget!,
            RemoteFileJob file => file.Target,
            _ => throw new ArgumentException("An album child is a song or a remote file.", nameof(child)),
        };

        public void ClearFolderJobs()
        {
            FolderJobs.Clear();
            _folderJobsFolder = null;
            ClearDirectoryChildren();
        }

        // Album-only resolution policy. It explicitly distinguishes a search candidate,
        // an exact user-selected snapshot, and a directory identity which must first be
        // retrieved; the common directory lifecycle does not need workflow booleans.
        public AlbumDirectoryResolutionPolicy DirectoryResolutionPolicy { get; set; }
            = AlbumDirectoryResolutionPolicy.CompleteIfNeeded;

        public AlbumValidationRequirement ValidationRequirement { get; set; }
            = AlbumValidationRequirement.Standard;

        public AlbumJob(AlbumQuery query)
        {
            Query = query;
        }

        public override string ToString(bool noInfo)
            => ItemName ?? Query.ToString(noInfo);

        public IEnumerable<Job> Upgrade(bool album, bool group)
        {
            if (group)
            {
                var newJob = new AlbumGroupsJob(Query);
                newJob.CopySharedFieldsFrom(this);
                newJob.ItemName ??= newJob.ToString(noInfo: true);
                yield return newJob;
            }
            else
            {
                yield return this;
            }
        }
    }
