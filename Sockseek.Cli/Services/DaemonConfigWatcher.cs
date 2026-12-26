using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Sockseek.Api;
using Sockseek.Core.Settings;
using Sockseek.Server;

namespace Sockseek.Cli;

/// <summary>
/// Owns the daemon's configuration after startup: the operator's file, the
/// stored settings and edits to them. Each change reuses startup binding
/// (including CLI precedence), validates a whole candidate, then updates the
/// existing runtime owners and future-work profiles. Other engine/host settings
/// stay fixed until restart. No file values or parser errors containing secrets go into logs.
/// </summary>
internal sealed partial class DaemonConfigWatcher : BackgroundService, IDaemonSettingsEditor
{
    private const string InputError = "Input error: ";
    private readonly string path;
    private readonly string storedPath;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DaemonConfiguration current;
    private readonly Action? restart;
    private readonly ParsedInvocation invocation;
    private readonly bool disabled;
    private readonly EngineSupervisor supervisor;
    private readonly ILogger logger;
    private readonly EngineSettings startupEngine;
    private readonly DaemonSettings startupDaemon;
    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest,
    });
    private (string File, string Stored)? appliedText;
    private int revision;
    private (string File, string Stored)? rejectedText;
    private string? picturePath;
    private FileSystemWatcher? pictureWatcher;
    private PosixSignalRegistration? hangup;
    private int pictureChanged;
    private int explicitReload;
    private bool watching;
    private bool restartRequired;

    internal DaemonConfigWatcher(DaemonConfiguration initial, string storedPath, ParsedInvocation invocation,
        EngineSupervisor supervisor, ILogger<DaemonConfigWatcher> logger, Action? restart = null)
    {
        this.restart = restart;
        path = string.IsNullOrEmpty(initial.File.Path) || initial.File.Path == "none" ? "" : Path.GetFullPath(initial.File.Path);
        this.storedPath = storedPath;
        this.invocation = invocation;
        disabled = !initial.Daemon.ConfigWatch;
        this.supervisor = supervisor;
        this.logger = logger;
        current = initial;
        // The check once watching begins then reloads only what changed since startup.
        appliedText = (initial.File.Text, initial.Stored.Text);
        ReportIgnored(initial);
        (startupEngine, _, _, startupDaemon, _) = ConfigManager.BindAll(initial.Merged, invocation);
    }

    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!CanRestart) throw new InvalidOperationException("This daemon cannot restart itself.");
            // A restart binds the configuration afresh: do not trade a running daemon for one that cannot start.
            if (!await ReloadCoreAsync(cancellationToken, force: true).ConfigureAwait(false))
                throw new ArgumentException("The configuration is invalid. Correct it before restarting.");
            // The reload may have turned remote settings off.
            if (!CanRestart) throw new InvalidOperationException("This daemon cannot restart itself.");
            var daemon = current.Daemon;
            if (daemon.ListenIp != startupDaemon.ListenIp || daemon.ListenPort != startupDaemon.ListenPort)
                Program.EnsureDaemonEndpointAvailable(daemon);
            RestartRequested(logger);
            restart!();
        }
        catch (Program.DaemonEndpointUnavailableException exception) { throw new ArgumentException(exception.Message, exception); }
        finally { gate.Release(); }
    }

    public bool Enabled => Volatile.Read(ref current).Policy != SettingsPolicy.Disabled;
    private bool CanRestart => restart != null && Enabled;

    public DaemonSettingsDto Read() => StoredSettings.Describe(Volatile.Read(ref current), invocation, Volatile.Read(ref revision));

    public async Task<DaemonSettingsDto> UpdateAsync(DaemonSettingsUpdateDto update, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (stored, candidate, profiles) = StoredSettings.Check(() =>
            {
                // Edit what is on disk: 'sockseek settings' may have changed it since the last reload.
                var basis = StoredSettings.Resolve(current.File, invocation, StoredSettings.Read(storedPath));
                string text = StoredSettings.Edit(basis, invocation, update.Changes);
                var (candidate, profiles) = Resolve(current.File, text);
                return (text, candidate, profiles);
            });
            StoredSettings.Write(storedPath, stored);
            // Stored is committed: apply it whether or not the request is still waiting.
            try { await ApplyAsync(candidate, profiles, (appliedText?.File ?? FileText(), stored), false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception)
            {
                appliedText = null;
                ReportError(exception);
                ApplyFailed(logger, exception.GetType().Name);
                throw new InvalidOperationException("The settings were stored but could not be applied. They apply on the next reload or restart.", exception);
            }
            return Read();
        }
        finally { gate.Release(); }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        PublishStatus();
        if (!OperatingSystem.IsWindows())
            hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
            {
                context.Cancel = true;
                RequestReload();
            });
        return base.StartAsync(cancellationToken);
    }

    internal void RequestReload()
    {
        Interlocked.Exchange(ref explicitReload, 1);
        QueueChange();
    }

    private void QueueChange() => changes.Writer.TryWrite(true);

    public override void Dispose()
    {
        hangup?.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (disabled && hangup == null) return;
        try
        {
            using var watcher = disabled || path.Length == 0 ? null : WatchConfigFile(path);
            // Also picks up 'sockseek settings' run beside the daemon and edits by hand.
            using var storedWatcher = disabled || !Directory.Exists(Path.GetDirectoryName(storedPath)) ? null : WatchConfigFile(storedPath);
            watching = (path.Length == 0 ? storedWatcher : watcher) != null;
            PublishStatus();
            // Close the startup-read/watch-registration gap too.
            if (watching) QueueChange();
            while (await changes.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                // Coalesce truncate/write and rename bursts. Only one reload runs
                // at a time; edits arriving during binding are processed next.
                do
                {
                    while (changes.Reader.TryRead(out _)) { }
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken).ConfigureAwait(false);
                } while (changes.Reader.TryPeek(out _));
                bool force = Interlocked.Exchange(ref explicitReload, 0) != 0;
                await ReloadAsync(stoppingToken, force).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            watching = false;
            ReportError(exception);
            WatchFailed(logger, exception.GetType().Name);
        }
        finally { pictureWatcher?.Dispose(); }
    }

    private FileSystemWatcher? WatchConfigFile(string path)
    {
        try
        {
            // Watch the directory, not the inode: editors commonly save by rename.
            return WatchFile(path, QueueChange, (_, error) =>
            {
                WatchFailed(logger, error.GetException().GetType().Name);
                QueueChange(); // Reconcile changes missed by the filesystem watcher.
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            WatchFailed(logger, ex.GetType().Name);
            return null; // Explicit reloads still work.
        }
    }

    private static FileSystemWatcher WatchFile(string file, Action changed, ErrorEventHandler error)
    {
        var watcher = new FileSystemWatcher(Path.GetDirectoryName(file)!, Path.GetFileName(file))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
        };
        void Notify(object sender, FileSystemEventArgs args) => changed();
        watcher.Changed += Notify;
        watcher.Created += Notify;
        watcher.Deleted += Notify;
        watcher.Renamed += Notify;
        watcher.Error += error;
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void WatchPicture(string? nextPath)
    {
        if (!watching || picturePath == nextPath && pictureWatcher != null) return;
        pictureWatcher?.Dispose();
        pictureWatcher = null;
        picturePath = nextPath;
        if (string.IsNullOrWhiteSpace(nextPath) || !Directory.Exists(Path.GetDirectoryName(nextPath))) return;
        void Notify()
        {
            Interlocked.Exchange(ref pictureChanged, 1);
            changes.Writer.TryWrite(true);
        }
        try { pictureWatcher = WatchFile(nextPath, Notify, (_, _) => Notify()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Profile picture watching is unavailable ({ErrorType})", ex.GetType().Name);
        }
    }

    internal async Task<bool> ReloadAsync(CancellationToken cancellationToken = default, bool force = false)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await ReloadCoreAsync(cancellationToken, force).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    // Missing/unreadable files must not silently reset defaults. Empty
    // files are valid, intentional removal of all configured overrides.
    private string FileText() => path.Length == 0 ? "" : File.ReadAllText(path);

    private async Task<bool> ReloadCoreAsync(CancellationToken cancellationToken, bool force)
    {
        bool applying = false;
        try
        {
            var text = (File: FileText(), Stored: StoredSettings.Read(storedPath));
            bool refreshPicture = Interlocked.Exchange(ref pictureChanged, 0) != 0;
            if (!force && text == appliedText && !refreshPicture)
            {
                rejectedText = null;
                PublishStatus();
                return true;
            }
            if (!force && text == rejectedText) return false;
            rejectedText = text;
            var (candidate, profiles) = Resolve(ConfigManager.ParseConfigText(path, text.File), text.Stored);
            applying = true;
            await ApplyAsync(candidate, profiles, text, refreshPicture, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Config parser exception messages can embed a supplied password/token.
            // Report the category, never the raw exception or candidate values.
            if (applying) appliedText = null;
            if (applying || exception is IOException or UnauthorizedAccessException) rejectedText = null;
            ReportError(exception);
            ReloadRejected(logger, exception.GetType().Name, exception.Data["ConfigLine"] is int line ? $" at line {line}" : "");
            return false;
        }
    }

    /// Binds a whole candidate, including every profile a later request could name.
    private (DaemonConfiguration Candidate, ProfileCatalog Profiles) Resolve(ConfigFile file, string stored)
    {
        var candidate = StoredSettings.Resolve(file, invocation, stored);
        var profiles = ConfigManager.CreateProfileCatalog(candidate.Merged);
        profiles.ResolveNamedProfiles(invocation.ProfileName?.Split(','));
        foreach (string name in candidate.Merged.Profiles.Keys)
            ConfigManager.BindAll(candidate.Merged, invocation, name);
        return (candidate, profiles);
    }

    private async Task ApplyAsync(DaemonConfiguration candidate, ProfileCatalog profiles, (string File, string Stored) text,
        bool refreshPicture, CancellationToken cancellationToken)
    {
        var (engine, daemon) = (candidate.Engine, candidate.Daemon);
        // Compare only effective settings: overridden file values do not
        // require restart. Existing schema metadata avoids a second option list.
        SettingsSchema schema = SettingsSchema.For(typeof(EngineSettings));
        SettingsSchema daemonSchema = SettingsSchema.For(typeof(DaemonSettings));
        var restartChanges = (SettingsPatch.Difference(startupEngine, engine)?.Operations ?? [])
            .Where(change => !schema.GetMember(change.Path).Reloadable)
            .Select(change => "Engine." + change.Path)
            .Concat((SettingsPatch.Difference(startupDaemon, daemon)?.Operations ?? [])
                .Where(change => !daemonSchema.GetMember(change.Path).Reloadable)
                .Select(change => "Daemon." + change.Path)).ToArray();

        WatchPicture(engine.UserPicturePath);
        await supervisor.Runtime.ReloadConfigurationAsync(engine, daemon.ApplyReloadable, cancellationToken, profilePictureChanged: refreshPicture).ConfigureAwait(false);
        supervisor.Submissions.ReloadProfiles(profiles);
        Volatile.Write(ref current, candidate);
        ReportIgnored(candidate);
        restartRequired = restartChanges.Length != 0;
        if (text != appliedText) revision++;
        appliedText = text;
        rejectedText = null;
        PublishStatus();
        Reloaded(logger, profiles.NamedProfiles.Count, restartRequired);
        if (restartRequired) RestartNeeded(logger, string.Join(", ", restartChanges));
    }

    private void ReportError(Exception exception)
    {
        // Details go only to the authenticated operator state, never to logs.
        string error = exception.Message;
        if (error.StartsWith(InputError, StringComparison.Ordinal)) error = error[InputError.Length..];
        PublishStatus(error, exception.Data["ConfigLine"] as int?);
    }

    /// The configuration status the UI shows; an error marks the last reload as failed.
    private void PublishStatus(string? error = null, int? errorLine = null)
        => supervisor.StateStore.UpdateConfigurationStatus(new(watching, restartRequired, error != null,
            error, errorLine, revision, CanRestart, StoredSettings.SetupNeeded(Volatile.Read(ref current), invocation),
            Volatile.Read(ref current).Ignored is { Count: > 0 } ignored ? ignored : null));

    private void ReportIgnored(DaemonConfiguration configuration)
    {
        if (configuration.Ignored.Count > 0) StoredSettingsIgnored(logger, string.Join(" ", configuration.Ignored));
    }

    [LoggerMessage(5016, LogLevel.Warning, "Stored settings were ignored: {Settings} The next settings change removes them")]
    private static partial void StoredSettingsIgnored(ILogger logger, string settings);
    [LoggerMessage(5010, LogLevel.Information, "Configuration reloaded: {ProfileCount} profiles; restart required: {RestartRequired}")]
    private static partial void Reloaded(ILogger logger, int profileCount, bool restartRequired);
    [LoggerMessage(5011, LogLevel.Warning, "Configuration reload failed ({ErrorType}){Location}; check the configuration file")]
    private static partial void ReloadRejected(ILogger logger, string errorType, string location);
    [LoggerMessage(5012, LogLevel.Information, "Configuration changes require daemon restart: {Settings}")]
    private static partial void RestartNeeded(ILogger logger, string settings);
    [LoggerMessage(5015, LogLevel.Error, "Stored settings could not be applied ({ErrorType})")]
    private static partial void ApplyFailed(ILogger logger, string errorType);
    [LoggerMessage(5014, LogLevel.Information, "Daemon restart requested")]
    private static partial void RestartRequested(ILogger logger);
    [LoggerMessage(5013, LogLevel.Warning, "Configuration watcher error ({ErrorType}); check the configuration path")]
    private static partial void WatchFailed(ILogger logger, string errorType);
}
