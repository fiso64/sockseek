using Sockseek.Core.Snapshots;
using Sockseek.Core.Models;

namespace Sockseek.Core.Jobs;

/// <summary>An ordinary remote-file download with an exact peer target.</summary>
public sealed class RemoteFileJob : FileDownloadJob
{
    public override JobSnapshotKind Kind => JobSnapshotKind.RemoteFile;

    public RemoteFileJob(PeerFileTarget target, RelativeOutputPath? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        Target = target;
        OutputPath = outputPath ?? RelativeOutputPath.FromRemoteFile(target);
        ItemName = Path.GetFileName(target.Filename.Replace('\\', Path.DirectorySeparatorChar));
        FileSize = target.Size;
    }

    public PeerFileTarget Target { get; }
    public RelativeOutputPath OutputPath { get; }
    /// <summary>Part of an album's folder, such as its cover. An automatic album can take another folder instead.</summary>
    internal bool BelongsToAlbum { get; init; }
    public override bool WaitsForPeer => IsHandPicked || !BelongsToAlbum;

    protected override bool DefaultCanBeSkipped => true;

    public override string ToString(bool noInfo) => ItemName ?? Target.Filename;
}
