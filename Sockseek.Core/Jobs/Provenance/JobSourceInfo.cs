using System.Text.Json.Serialization;

namespace Sockseek.Core.Jobs;

// Interactive selections are sources, not extractors. Keep them separate from
// InputType so they cannot be requested as extractor input formats.
public enum JobSelectionSource { ManualSearch, PeerShares }

/// <summary>
/// Source-owned descriptions carried with a job and retained with reviewed work.
/// Consumers read these values without interpreting provider URLs or credentials.
/// </summary>
public sealed record JobSourceInfo(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseResultName = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviewTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NestedPreviewTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PreviewDetail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CollectionLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CollectionItemName = null,
    // What a job without a name of its own is shown as. Unlike an item name,
    // it never becomes part of an output path.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    // The source is an artist: the job and the list it reads are labelled as one.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Artist = false,
    // When a song or album of an artist first came out, as its catalogue has it.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ReleaseDate = null)
{
    public string? CollectionDescription(int count) => CollectionLabel is null ? null
        : CollectionItemName is null ? CollectionLabel
        : $"{CollectionLabel} · {count} {CollectionItemName}{(count == 1 ? "" : "s")}";
}
