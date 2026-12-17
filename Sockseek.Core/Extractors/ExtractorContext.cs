using Sockseek.Core.Jobs;

namespace Sockseek.Core.Extractors;

public sealed class ExtractorContext
{
    public static ExtractorContext None { get; } = new(NullJobLog.Instance);

    public IJobLog Log { get; }

    /// <summary>The host's artist index, where it has one.</summary>
    public IArtistCatalogue? Artists { get; }

    private ExtractorContext(IJobLog log, IArtistCatalogue? artists = null) => (Log, Artists) = (log, artists);

    /// <summary>Collects what the extractor reports, for a job that has no activity stream yet.</summary>
    public static ExtractorContext Recording(ICollection<ExtractionNote> notes, IArtistCatalogue? artists = null)
        => new(new RecordingJobLog(notes), artists);

    public static ExtractorContext ForJob(
        Job job,
        DownloadEvents events,
        string? source = null,
        IArtistCatalogue? artists = null)
        => new(new EventExtractorJobLog(job, events, source), artists);
}

public interface IJobLog
{
    void Trace(string message);
    void Debug(string message);
    void Info(string message);
    void Warn(string message);
    void Error(string message);
}

/// <summary>One thing an extractor said about its input.</summary>
public sealed record ExtractionNote(LogLevel Level, string Message);

internal sealed class RecordingJobLog(ICollection<ExtractionNote> notes) : IJobLog
{
    public void Trace(string message) => notes.Add(new(LogLevel.Trace, message));
    public void Debug(string message) => notes.Add(new(LogLevel.Debug, message));
    public void Info(string message) => notes.Add(new(LogLevel.Information, message));
    public void Warn(string message) => notes.Add(new(LogLevel.Warning, message));
    public void Error(string message) => notes.Add(new(LogLevel.Error, message));
}

internal sealed class EventExtractorJobLog(Job job, DownloadEvents events, string? source) : IJobLog
{
    public void Trace(string message) => Log(LogLevel.Trace, message);
    public void Debug(string message) => Log(LogLevel.Debug, message);
    public void Info(string message) => Log(LogLevel.Information, message);
    public void Warn(string message) => Log(LogLevel.Warning, message);
    public void Error(string message) => Log(LogLevel.Error, message);

    private void Log(LogLevel level, string message)
        => events.RaiseJobMessage(job, level, source, message);
}

internal sealed class NullJobLog : IJobLog
{
    public static NullJobLog Instance { get; } = new();
    private NullJobLog() { }
    public void Trace(string message) { }
    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message) { }
}
