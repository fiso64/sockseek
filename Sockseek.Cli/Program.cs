using System.Threading.Channels;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Api;
using Sockseek.Server;
using Sockseek.Core.UserProfiles;
using Microsoft.Extensions.DependencyInjection;
using Sockseek.Core.Diagnostics;
using System.Diagnostics;

namespace Sockseek.Cli;

internal static partial class Program
{
    private static readonly TimeSpan RetainedWorkflowAvailabilityTimeout = TimeSpan.FromSeconds(5);

    internal enum CliExitCode
    {
        Success = 0,
        WorkFailed = 1,
        UsageError = 2,
        Cancelled = 130,
    }

    public static async Task<int> Main(string[] args)
    {
        Console.ResetColor();
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        using var output = CliOutputController.Install(args);

        try
        {
            if (Help.PrintAndExitIfNeeded(args))
                return (int)CliExitCode.Success;
            CliExitCode? configuredCommand = await ConfiguredCommandDispatcher.TryRunAsync(args, output)
                .ConfigureAwait(false);
            if (configuredCommand is not null)
                return (int)configuredCommand.Value;
            if (args.Contains("--version"))
            {
                Help.PrintVersion();
                return (int)CliExitCode.Success;
            }
            return (int)await MainCore(args, output);
        }
        catch (Exception ex)
        {
            Write(output, LogLevel.Critical, $"Unhandled CLI startup error: {ExceptionText.Summary(ex)}");
            return (int)CliExitCode.WorkFailed;
        }
    }

    internal static async Task<CliExitCode> MainCore(string[] args)
    {
        using var output = CliOutputController.CreateDetached();
        return await MainCore(args, output, CancellationToken.None);
    }

    internal static async Task<CliExitCode> MainCore(
        string[] args,
        CancellationToken cancellationToken)
    {
        using var output = CliOutputController.CreateDetached();
        return await MainCore(args, output, cancellationToken);
    }

    internal static Task<CliExitCode> MainCore(string[] args, CliOutputController output)
        => MainCore(args, output, CancellationToken.None);

    internal static async Task<CliExitCode> MainCore(
        string[] args,
        CliOutputController output,
        CancellationToken cancellationToken)
    {
        bool daemonMode = args.Length > 0 && string.Equals(args[0], "daemon", StringComparison.OrdinalIgnoreCase);
        var bindArgs = daemonMode ? args.Skip(1).ToArray() : args;

        ConfigFile configFile;
        EngineSettings engineSettings;
        DownloadSettings rootSettings;
        CliSettings cliSettings;
        DaemonSettings daemonSettings;
        RemoteSettings remoteSettings;
        ParsedInvocation invocation;
        string configPath;

        // TODO [ARCHITECTURE]: Replace scattered CLI/server validation exception handling
        // with typed diagnostics carrying severity, exit-code class, output stream, and
        // optional debug detail. Parser, daemon startup, remote startup, and extractor
        // validation currently encode that policy in several catch/log branches, and
        // a usage error is recognised by its message starting with "Input error:".
        // That text is thrown as plain Exception, FormatException and
        // ArgumentException, including from Core (SharePath), so Core carries CLI
        // wording and any reworded message silently becomes an internal error.
        try
        {
            invocation = ConfigManager.ParseInvocation(bindArgs);
            configPath = ConfigManager.GetConfigPath(invocation);
            configFile = ConfigManager.Load(configPath);
            (engineSettings, rootSettings, cliSettings, daemonSettings, remoteSettings) = ConfigManager.BindAll(configFile, invocation);
            ConfigManager.ApplyAutoProfileCliSettings(configFile, rootSettings, cliSettings);
        }
        catch (Exception ex) when (ex is ArgumentException || ex.Message.StartsWith("Input error:"))
        {
            Write(output, LogLevel.Error, ex.Message);
            return CliExitCode.UsageError;
        }

        string? profileArg = invocation.ProfileName;
        if (profileArg != null)
        {
            var requestedProfiles = profileArg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (requestedProfiles.Contains("help", StringComparer.OrdinalIgnoreCase))
            {
                if (remoteSettings.IsEnabled)
                {
                    try
                    {
                        using var http = remoteSettings.CreateHttpClient();
                        var api = new SockseekApiClient(http, RemoteCliBackend.CreateJsonOptions());
                        var profiles = await api.GetProfilesAsync();

                        if (profiles.Count == 0)
                            Console.WriteLine("No profiles found on remote daemon.");
                        else
                        {
                            Console.WriteLine($"Available profiles on remote daemon ({remoteSettings.ServerUrl}):");
                            foreach (var p in profiles)
                                Console.WriteLine($"  {p.Name}{(p.IsAutoProfile ? " (auto)" : "")}");
                        }
            }
            catch (Exception ex)
            {
                Write(output, LogLevel.Error, $"Failed to retrieve profiles from remote daemon: {ExceptionText.Summary(ex)}");
                return CliExitCode.WorkFailed;
            }
                }
                else
                {
                    var profiles = ConfigManager.GetProfileNames(configFile);
                    if (profiles.Count == 0)
                        Console.WriteLine("No profiles found in local config.");
                    else
                    {
                        Console.WriteLine("Available profiles:");
                        foreach (var p in profiles)
                            Console.WriteLine($"  {p}");
                    }
                }
                return CliExitCode.Success;
            }
        }

        output.RouteLogsToError(cliSettings.ProgressJson || remoteSettings.Detach);
        // The daemon's console is its operator log. A one-shot run's console is a
        // frontend: job activity and session state reach it through the client
        // store, the same for local and remote runs, so process diagnostics start
        // at Warning there. Information events stay in the log file; -v shows all.
        LogLevel consoleLevel = rootSettings.NonVerbosePrint ? LogLevel.Error
            : daemonMode || engineSettings.LogLevel < LogLevel.Information ? engineSettings.LogLevel
            : (LogLevel)Math.Max((int)engineSettings.LogLevel, (int)LogLevel.Warning);
        using ILoggerFactory loggerFactory = output.CreateLoggerFactory(
            consoleLevel,
            engineSettings.LogFilePath,
            LogLevel.Debug);
        ILogger logger = loggerFactory.CreateLogger("Sockseek.Cli.Program");
        // The daemon reports process faults through its own log, once its host exists.
        using var exceptionObserver = daemonMode ? null : ProcessExceptionObserver.Install(logger);

        if (daemonMode)
        {
            try
            {
                await RunDaemonAsync(invocation, configFile, daemonSettings);
            }
            catch (ArgumentException ex)
            {
                Write(output, LogLevel.Error, ex.Message);
                return CliExitCode.UsageError;
            }
            catch (DaemonEndpointUnavailableException ex)
            {
                Write(output, LogLevel.Error, ex.Message);
                return CliExitCode.WorkFailed;
            }
            catch (Exception ex)
            {
                CliLogMessages.OperationFailed(logger, ex, "daemon");
                Write(output, LogLevel.Error, $"Unhandled daemon error: {ExceptionText.Summary(ex)}");
                return CliExitCode.WorkFailed;
            }
            return CliExitCode.Success;
        }

        if (remoteSettings.Detach && (!remoteSettings.IsEnabled || cliSettings.InteractiveMode))
        {
            Write(output, LogLevel.Error, "Input error: --detach requires --remote and cannot be used with interactive mode.");
            return CliExitCode.UsageError;
        }
        LogCliSessionStart(logger, remoteSettings);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (cliSettings.Monitor)
        {
            if (!remoteSettings.IsEnabled)
            {
                Write(output, LogLevel.Error,
                    "Monitor mode requires a configured remote URL "
                    + "(remote = <url> or --remote <url>).");
                return CliExitCode.UsageError;
            }

            try
            {
                return await RunRemoteMonitorAsync(
                    invocation, engineSettings, rootSettings, cliSettings, remoteSettings, output, cts);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                CliLogMessages.OperationFailed(logger, ex, "remote-monitor");
                Write(output, LogLevel.Error, $"Remote monitor failed: {ExceptionText.Summary(ex)}");
                return CliExitCode.WorkFailed;
            }
        }

        if (remoteSettings.IsEnabled)
        {
            try
            {
                return await RunRemoteAsync(
                    invocation,
                    engineSettings,
                    rootSettings,
                    cliSettings,
                    remoteSettings,
                    output,
                    logger,
                    cts);
            }
            catch (SockseekApiRequestException ex)
            {
                Write(output, LogLevel.Error, ex.Message);
                return CliExitCode.WorkFailed;
            }
            catch (Exception ex)
            {
                CliLogMessages.OperationFailed(logger, ex, "remote-session");
                Write(output, LogLevel.Error, $"Unhandled remote CLI error: {ExceptionText.Summary(ex)}");
                return CliExitCode.WorkFailed;
            }
        }

        var clientManager = new SoulseekClientManager(
            engineSettings,
            localProfile: await LocalUserProfile.LoadAsync(engineSettings, cts.Token,
                loggerFactory.CreateLogger<LocalUserProfile>()),
            logger: loggerFactory.CreateLogger<SoulseekClientManager>());

        if (string.IsNullOrEmpty(rootSettings.Extraction.Input))
        {
            var diagnostic = new DiagnosticService(output);
            try
            {
                await diagnostic.PerformNoInputActions(rootSettings.PrintOption, rootSettings.Output.IndexFilePath, cts.Token);
            }
            catch (Exception ex)
            {
                CliLogMessages.OperationFailed(logger, ex, "diagnostic-action");
                Write(output, LogLevel.Error, $"Diagnostic action failed: {ExceptionText.Summary(ex)}");
            }

            if (!rootSettings.PrintOption.HasFlag(PrintOption.Index))
            {
                Write(output, LogLevel.Error, "Input error: No input provided.");
                Help.PrintAndExitIfNeeded([]);
                return CliExitCode.UsageError;
            }
            return CliExitCode.Success;
        }

        IJobSettingsResolver jobSettingsResolver;
        try
        {
            jobSettingsResolver = ConfigManager.CreateJobSettingsResolver(configFile, invocation, cliSettings, engine: engineSettings);
        }
        catch (Exception ex) when (ex is ArgumentException || ex.Message.StartsWith("Input error:"))
        {
            Write(output, LogLevel.Error, ex.Message);
            return CliExitCode.UsageError;
        }

        var localSubmissionOptionsResolver = new SubmissionOptionsJobSettingsResolver(
            jobSettingsResolver,
            normalize: settings => SettingsNormalizer.NormalizeDownloadPaths(settings, settings.RuntimePathContext));

        bool attachHumanProgressReporter = ShouldAttachHumanProgressReporter(rootSettings.PrintOption);
        if (attachHumanProgressReporter)
        {
            output.ConfigureLiveRendering(cliSettings, engineSettings.LogLevel);
            // Only the foreground local renderer replaces the engine's plain interval
            // progress logs. Daemon and remote execution must retain their own policy.
            if (output.WillUseLiveRendering)
                engineSettings.ReportIntervalProgress = false;
        }

        var engine = new DownloadEngine(
            engineSettings,
            clientManager,
            localSubmissionOptionsResolver,
            loggerFactory: loggerFactory,
            // The index a daemon on this machine keeps in the same data directory.
            artists: new Sockseek.Server.SearchCompletions.ArtistIndex(
                Path.Combine(SockseekDataPaths.ResolveDataDirectory(daemonSettings.DataDirectory), "search-completions")));
        await using var backend = new LocalCliBackend(
            engine,
            rootSettings,
            localSubmissionOptionsResolver,
            DownloadSettingsPatchDtoMapper.FromCore(invocation.DownloadSettings),
            // Local files involve no Soulseek session.
            string.IsNullOrEmpty(engineSettings.MockFilesDir) ? clientManager : null,
            engineSettings);

        CliProgressReporter? cliReporter = null;
        if (cliSettings.ProgressJson)
            new JsonStreamProgressReporter(Console.Out).Attach(backend);
        else if (attachHumanProgressReporter)
        {
            cliReporter = new CliProgressReporter(cliSettings, output);
            cliReporter.Attach(backend);
        }

        bool localFiles = !string.IsNullOrEmpty(engineSettings.MockFilesDir);
        if (localFiles)
            CliProcessOutput.Write(output, LogLevel.Information, "Using local files instead of the Soulseek network", "soulseek");
        var eventLogger = new EventLogger(backend, output, includeDiagnosticDetails: engineSettings.LogLevel <= LogLevel.Debug);
        eventLogger.Attach();

        PrintBatchPreviews(backend, () => cliReporter, output);

        Task? interactiveCoordinatorTask = null;
        if (cliSettings.InteractiveMode)
        {
            var workflowId = Guid.NewGuid();
            var coordinator = new InteractiveCliCoordinator(backend, cliSettings, cts.Token);
            var submission = await coordinator.StartAsync(
                new ExtractJobDraftDto(
                    rootSettings.Extraction.Input,
                    rootSettings.Extraction.InputType.ToInputName()),
                new SubmissionOptionsDto(workflowId),
                cts.Token);
            interactiveCoordinatorTask = coordinator.RunUntilCompleteAsync(submission.Display.WorkflowId, cts.Token);
            _ = interactiveCoordinatorTask
                .ContinueWith(_ => engine.CompleteEnqueue(), TaskScheduler.Default);
        }
        else
        {
            await backend.SubmitJobAsync(
                new ExtractJobDraftDto(
                    rootSettings.Extraction.Input,
                    rootSettings.Extraction.InputType.ToInputName()),
                ct: cts.Token);
            engine.CompleteEnqueue();
        }

        using var consoleControls = StartConsoleControls(
            backend,
            cliReporter,
            workflowId: null,
            cancelPrompt: "Cancel job ID or all jobs? id/[A]ll/n: ",
            cancelAllMessage: "Cancelling all jobs...",
            cancelAll: _ =>
            {
                engine.Cancel();
                return Task.CompletedTask;
            },
            cts);

        try
        {
            await engine.RunAsync(cts.Token);
            if (interactiveCoordinatorTask != null)
                await interactiveCoordinatorTask;

            bool hasDownloadableJobs = PrintOutputRenderer.HasDownloadableJobs(engine.Queue);
            bool hasRequestedOutput = PrintOutputRenderer.HasRequestedOutput(engine.Queue);

            var jobs = await backend.GetJobsAsync(new JobQuery(null, null, null, null, IncludeAll: true), cts.Token);
            var summary = DownloadRunSummary.FromJobs(jobs);
            if (hasDownloadableJobs)
                summary.Print();

            if (hasRequestedOutput)
            {
                cliReporter?.Stop(printSummary: hasDownloadableJobs);
                cliReporter = null;
                PrintOutputRenderer.PrintRequestedOutput(
                    engine.Queue,
                    engine.GetPeerFailureCounts);
            }

            var exitCode = LogCliSessionExit(logger, summary.ExitCode);
            cliReporter?.Stop();
            cliReporter = null;

            return exitCode;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return LogCliSessionExit(logger, CliExitCode.Cancelled);
        }
        catch (SoulseekConnectionUnavailableException ex)
        {
            Write(output, LogLevel.Error, ex.Message);
            return LogCliSessionExit(logger, CliExitCode.WorkFailed);
        }
        catch (Exception ex)
        {
            CliLogMessages.OperationFailed(logger, ex, "local-session");
            Write(output, LogLevel.Error, $"Unhandled CLI error: {ExceptionText.Summary(ex)}");
            return LogCliSessionExit(logger, CliExitCode.WorkFailed);
        }
        finally
        {
            engine.Cancel();
            await engine.DisposeAsync();
            await cts.CancelAsync();
            cliReporter?.Stop();
            clientManager.Dispose();
            Printing.SetBuffering(false);
        }
    }


    /// <summary>Prints each resolved batch as plain lines unless a live display already shows it.</summary>
    private static void PrintBatchPreviews(ICliBackend backend, Func<CliProgressReporter?> reporter, CliOutputController output)
        => backend.ActivityReceived += activity =>
        {
            if (activity.Payload is TrackBatchResolvedActivityDto batch
                && batch.PrintOption == ServerPrintOption.None
                && ShouldPrintHumanBatchPreview(batch.PrintOption.ToCore())
                && reporter()?.UsesLiveRendering != true)
            {
                PrintCompactTrackBatchResolved(activity, batch, output);
            }
        };

    private static async Task<CliExitCode> RunRemoteAsync(
        ParsedInvocation invocation,
        EngineSettings engineSettings,
        DownloadSettings rootSettings,
        CliSettings cliSettings,
        RemoteSettings remoteSettings,
        CliOutputController output,
        ILogger logger,
        CancellationTokenSource cts)
    {
        var workflowId = Guid.NewGuid();
        var (extractJob, extractOptions) = BuildRemoteExtractRequest(invocation, rootSettings, cliSettings, workflowId);
        if (string.IsNullOrWhiteSpace(extractJob.Input) && extractOptions.ProfileNames is not { Count: > 0 })
        {
            Write(output, LogLevel.Error, "Remote mode requires an input.");
            return CliExitCode.UsageError;
        }

        if (remoteSettings.Detach)
        {
            using var http = remoteSettings.CreateHttpClient();
            var api = new SockseekApiClient(http);
            extractJob = await RemoteCliBackend.PrepareSubmissionInputAsync(extractJob, cts.Token);
            var detached = await api.SubmitJobAsync(extractJob, extractOptions, cts.Token);
            if (cliSettings.ProgressJson)
                new JsonStreamProgressReporter(Console.Out).ReportWorkflowSubmitted(detached.Display.WorkflowId);
            else
                Console.WriteLine(detached.Display.WorkflowId);
            return LogCliSessionExit(logger, CliExitCode.Success, remoteSettings);
        }

        await using var backend = new RemoteCliBackend(remoteSettings.CreateHttpClient());
        await backend.StartAsync(cts.Token);

        CliProgressReporter? cliReporter = null;
        if (cliSettings.ProgressJson)
            new JsonStreamProgressReporter(Console.Out).Attach(backend);
        else if (ShouldAttachHumanProgressReporter(rootSettings.PrintOption))
        {
            output.ConfigureLiveRendering(cliSettings, engineSettings.LogLevel);
            cliReporter = new CliProgressReporter(cliSettings, output);
            cliReporter.Attach(backend);
        }

        var eventLogger = new EventLogger(backend, output, includeDiagnosticDetails: false);
        eventLogger.Attach();

        PrintBatchPreviews(backend, () => cliReporter, output);

        try
        {
            using var terminalUpdateObserver = new WorkflowTerminalUpdateObserver(backend, workflowId);

            InteractiveCliCoordinator? interactiveCoordinator = null;
            JobSummaryDto submission;
            if (cliSettings.InteractiveMode)
            {
                interactiveCoordinator = new InteractiveCliCoordinator(backend, cliSettings, cts.Token);
                submission = await interactiveCoordinator.StartAsync(extractJob, extractOptions, cts.Token);
            }
            else
            {
                submission = await backend.SubmitJobAsync(extractJob, extractOptions, cts.Token);
            }

            using var consoleControls = StartConsoleControls(
                backend,
                cliReporter,
                submission.Display.WorkflowId,
                cancelPrompt: "Cancel job ID or current workflow? id/[A]ll/n: ",
                cancelAllMessage: "Cancelling workflow...",
                cancelAll: async ct =>
                {
                    await backend.CancelWorkflowAsync(submission.Display.WorkflowId, ct);
                },
                cts);

            if (interactiveCoordinator != null)
                await backend.AwaitLiveAsync(interactiveCoordinator.RunUntilCompleteAsync(submission.Display.WorkflowId, cts.Token));

            var terminalJobs = terminalUpdateObserver.WaitAsync(cts.Token);
            await backend.AwaitLiveAsync(terminalJobs);
            var jobs = await terminalJobs;
            var summary = DownloadRunSummary.FromJobs(jobs);
            if (!rootSettings.DoNotDownload)
                summary.Print();

            var exitCode = LogCliSessionExit(logger, summary.ExitCode, remoteSettings);
            cliReporter?.Stop();
            cliReporter = null;

            if (rootSettings.PrintResults || rootSettings.PrintJobs)
            {
                await PrintRemoteRequestedOutputAsync(
                    backend,
                    submission.Display.WorkflowId,
                    rootSettings,
                    cts.Token,
                    expectedJobIds: jobs.Select(job => job.JobId).ToArray());
            }

            return exitCode;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return LogCliSessionExit(logger, CliExitCode.Cancelled, remoteSettings);
        }
        catch (SockseekApiRequestException ex)
        {
            if (cliReporter != null)
                cliReporter.ReportClientError(ex.Message);
            else
                Write(output, LogLevel.Error, ex.Message);

            return LogCliSessionExit(logger, CliExitCode.WorkFailed, remoteSettings);
        }
        catch (Exception ex)
        {
            if (cliReporter != null)
                cliReporter.ReportClientError($"Unhandled remote CLI error: {ExceptionText.Summary(ex)}");
            else
                Write(output, LogLevel.Error, $"Unhandled remote CLI error: {ExceptionText.Summary(ex)}");

            CliLogMessages.OperationFailed(logger, ex, "remote-session");
            return LogCliSessionExit(logger, CliExitCode.WorkFailed, remoteSettings);
        }
        finally
        {
            await cts.CancelAsync();
            cliReporter?.Stop();
        }
    }

    private static async Task<CliExitCode> RunRemoteMonitorAsync(
        ParsedInvocation invocation,
        EngineSettings engineSettings,
        DownloadSettings rootSettings,
        CliSettings cliSettings,
        RemoteSettings remoteSettings,
        CliOutputController output,
        CancellationTokenSource cts)
    {
        await using var backend = new RemoteCliBackend(remoteSettings.CreateHttpClient());
        CliProgressReporter? reporter = null;
        if (cliSettings.ProgressJson)
            new JsonStreamProgressReporter(Console.Out).Attach(backend);
        else
        {
            output.ConfigureLiveRendering(cliSettings, engineSettings.LogLevel);
            reporter = new CliProgressReporter(cliSettings, output);
            reporter.Attach(backend);
        }

        var eventLogger = new EventLogger(backend, output, includeDiagnosticDetails: false);
        eventLogger.Attach();

        ConsoleCancelEventHandler cancel = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            await backend.SubscribeAllAsync(cts.Token);
            using var consoleControls = StartConsoleControls(
                backend,
                reporter,
                workflowId: null,
                cancelPrompt: "Cancel job ID or all daemon jobs? id/[A]ll/n: ",
                cancelAllMessage: "Cancelling all daemon jobs...",
                cancelAll: async ct =>
                {
                    await backend.CancelAllJobsAsync(ct);
                },
                cts);

            if (!string.IsNullOrWhiteSpace(rootSettings.Extraction.Input))
            {
                var (job, options) = BuildRemoteExtractRequest(invocation, rootSettings, cliSettings);
                await backend.SubmitJobAsync(job, options, cts.Token);
            }
            await backend.AwaitLiveAsync(Task.Delay(Timeout.InfiniteTimeSpan, cts.Token));
            return CliExitCode.Success;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            reporter?.Stop();
        }
    }

    private static IDisposable StartConsoleControls(
        ICliBackend backend,
        CliProgressReporter? reporter,
        Guid? workflowId,
        string cancelPrompt,
        string cancelAllMessage,
        Func<CancellationToken, Task> cancelAll,
        CancellationTokenSource cts)
    {
        ConsoleInputManager.Reporter = reporter;

        Func<Task> cancelHandler = async () =>
        {
            lock (Printing.ConsoleLock)
            {
                Printing.WriteLine(force: true);
                Printing.Write(cancelPrompt, ConsoleColor.Yellow, force: true);
            }

            var result = ConsoleInputManager.ReadCancelPromptResult();
            if (result.Action == ConsoleInputManager.CancelPromptAction.Abort)
                return;

            if (result.Action == ConsoleInputManager.CancelPromptAction.CancelAll)
            {
                Printing.WriteLine(cancelAllMessage, ConsoleColor.Gray, force: true);
                await cancelAll(cts.Token);
                return;
            }

            if (result.Action == ConsoleInputManager.CancelPromptAction.CancelJob
                && result.JobId is int id)
            {
                if (await backend.CancelJobByDisplayIdAsync(id, workflowId, cts.Token))
                    Printing.WriteLine($"Cancelling job [{id}]...", force: true);
                else
                    Printing.WriteLine($"Job ID [{id}] not found.", ConsoleColor.Red, force: true);
                return;
            }

            Printing.WriteLine($"Invalid input '{result.Input}'.", ConsoleColor.Red, force: true);
        };

        Func<Task> nextCandidateHandler = async () =>
        {
            lock (Printing.ConsoleLock)
            {
                Printing.WriteLine(force: true);
                Printing.Write(
                    "Try next candidate for job ID or n: ",
                    ConsoleColor.Yellow,
                    force: true);
            }

            var result = ConsoleInputManager.ReadCancelPromptResult();
            if (result.Action == ConsoleInputManager.CancelPromptAction.Abort)
                return;

            if (result.Action == ConsoleInputManager.CancelPromptAction.CancelJob
                && result.JobId is int id)
            {
                if (await backend.TryNextCandidateByDisplayIdAsync(
                    id,
                    workflowId,
                    cts.Token))
                {
                    Printing.WriteLine($"Trying next candidate for job [{id}]...", force: true);
                }
                else
                {
                    Printing.WriteLine(
                        $"Job ID [{id}] not found or has no active download.",
                        ConsoleColor.Red,
                        force: true);
                }
                return;
            }

            Printing.WriteLine($"Invalid input '{result.Input}'.", ConsoleColor.Red, force: true);
        };

        Func<Task> infoHandler = async () =>
        {
            lock (Printing.ConsoleLock)
            {
                Printing.WriteLine(force: true);
                Printing.Write(
                    "Info for job ID (blank to cancel): ",
                    ConsoleColor.Yellow,
                    force: true);
            }

            var id = ConsoleInputManager.ReadJobIdInput();
            if (id == null)
                return;

            while (true)
            {
                int printStart = Console.IsOutputRedirected ? -1 : Console.CursorTop;
                var detail = await backend.GetJobDetailByDisplayIdAsync(
                    id.Value,
                    workflowId,
                    cts.Token);
                if (detail == null)
                    Printing.WriteLine($"Job ID [{id}] not found.", ConsoleColor.Red, force: true);
                else
                {
                    var children = await backend.GetJobsAsync(
                        new JobQuery(null, null, null, detail.Summary.Display.WorkflowId, IncludeAll: true,
                            ParentJobId: detail.Summary.JobId),
                        cts.Token);
                    JobInfoPrinter.Print(detail, children, backend.ClientStore
                        .GetJobTransfers(detail.Summary.JobId).LastOrDefault(transfer => !transfer.Status.IsTerminal)?.Status);
                }

                lock (Printing.ConsoleLock)
                {
                    Printing.Write(
                        "Info for job ID (r to refresh, blank to exit): ",
                        ConsoleColor.Yellow,
                        force: true);
                }

                var result = ConsoleInputManager.ReadJobIdOrRefreshResult();
                if (result.Action == ConsoleInputManager.CancelPromptAction.Refresh)
                {
                    ClearPrintedJobInfo(printStart);
                }
                else if (result.Action == ConsoleInputManager.CancelPromptAction.CancelJob
                         && result.JobId.HasValue)
                {
                    id = result.JobId.Value;
                }
                else
                {
                    return;
                }
            }
        };

        ConsoleInputManager.OnCancelRequested = cancelHandler;
        ConsoleInputManager.OnNextCandidateRequested = nextCandidateHandler;
        ConsoleInputManager.OnInfoRequested = infoHandler;
        _ = Task.Run(() => ConsoleInputManager.RunLoopAsync(cts.Token), cts.Token);

        return new ConsoleControlRegistration(
            reporter,
            cancelHandler,
            nextCandidateHandler,
            infoHandler);
    }

    private static void ClearPrintedJobInfo(int printStart)
    {
        if (printStart < 0)
            return;

        int pos = Console.CursorTop;
        while (pos > printStart && pos > 0)
        {
            Console.SetCursorPosition(0, pos - 1);
            Console.Write(new string(' ', Console.BufferWidth));
            Console.SetCursorPosition(0, pos - 1);
            pos--;
        }
        Console.SetCursorPosition(0, printStart);
    }

    private sealed class ConsoleControlRegistration(
        CliProgressReporter? reporter,
        Func<Task> cancelHandler,
        Func<Task> nextCandidateHandler,
        Func<Task> infoHandler) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            if (ReferenceEquals(ConsoleInputManager.OnCancelRequested, cancelHandler))
                ConsoleInputManager.OnCancelRequested = null;
            if (ReferenceEquals(ConsoleInputManager.OnNextCandidateRequested, nextCandidateHandler))
                ConsoleInputManager.OnNextCandidateRequested = null;
            if (ReferenceEquals(ConsoleInputManager.OnInfoRequested, infoHandler))
                ConsoleInputManager.OnInfoRequested = null;
            if (ReferenceEquals(ConsoleInputManager.Reporter, reporter))
                ConsoleInputManager.Reporter = null;
        }
    }

    private sealed class WorkflowTerminalUpdateObserver : IDisposable
    {
        private readonly ICliBackend backend;
        private readonly Guid workflowId;
        // Terminal live rows can be evicted before the command returns from Submit.
        // Keep them at receipt. An empty reconnect snapshot asks the reader to use history.
        private readonly Channel<IReadOnlyList<JobSummaryDto>?> updates =
            Channel.CreateUnbounded<IReadOnlyList<JobSummaryDto>?>(new() { SingleReader = true });
        private bool receivedSnapshot;

        public async Task<IReadOnlyList<JobSummaryDto>> WaitAsync(CancellationToken ct)
        {
            while (true)
            {
                var liveJobs = await updates.Reader.ReadAsync(ct);
                if (liveJobs is not null) return liveJobs;

                var workflow = await backend.GetWorkflowAsync(workflowId, ct);
                if (workflow is null)
                    throw new InvalidOperationException($"Workflow {workflowId} is no longer available after reconnect.");
                if (workflow.Summary.State is ServerWorkflowState.Completed or ServerWorkflowState.Failed)
                    return await backend.GetJobsAsync(new JobQuery(null, null, null, workflowId, IncludeAll: true), ct);
            }
        }

        public WorkflowTerminalUpdateObserver(ICliBackend backend, Guid workflowId)
        {
            this.backend = backend;
            this.workflowId = workflowId;
            backend.StateUpdated += OnStateUpdated;
        }

        public void Dispose()
            => backend.StateUpdated -= OnStateUpdated;

        private void OnStateUpdated(DaemonClientUpdate update)
        {
            if (update.Status != DaemonClientApplyStatus.Applied || update.Scope.WorkflowId != workflowId)
                return;

            var workflow = update.ChangedWorkflows.FirstOrDefault(row => row.WorkflowId == workflowId);
            if (workflow?.State is ServerWorkflowState.Completed or ServerWorkflowState.Failed)
                updates.Writer.TryWrite(backend.ClientStore.GetWorkflowJobs(workflowId));
            else if (update.IsSnapshot && receivedSnapshot && workflow is null)
                updates.Writer.TryWrite(null);

            if (update.IsSnapshot) receivedSnapshot = true;
        }
    }

    private static void PrintCompactTrackBatchResolved(
        ActivityEventDto activity,
        TrackBatchResolvedActivityDto batch,
        CliOutputController output)
    {
        if (batch.IsNormal && batch.PendingCount == 1 && batch.ExistingCount + batch.NotFoundCount == 0)
            return;

        string skipped = string.Join(
            ", ",
            new[]
            {
                batch.ExistingCount > 0 ? $"{batch.ExistingCount} already exist" : null,
                batch.NotFoundCount > 0 ? $"{batch.NotFoundCount} not found" : null,
            }.Where(value => value != null));
        string message = batch.PendingCount > 0
            ? $"Downloading {batch.PendingCount} tracks{(skipped.Length > 0 ? $" ({skipped})" : "")}."
            : $"No tracks pending{(skipped.Length > 0 ? $" ({skipped})" : "")}.";

        if (batch.IsNormal || activity.JobId == null)
        {
            Write(output, LogLevel.Information, message);
            return;
        }

        var line = new TerminalLogLine(
            TerminalLogKind.Status,
            activity.JobId.Value.ToString(),
            batch.DisplayId,
            "Job List",
            message);
        output.WriteOutput(new CliOutputEvent.JobLog(line));
    }

    private static bool ShouldAttachHumanProgressReporter(PrintOption printOption)
        => !IsMachineReadablePrint(printOption);

    private static bool ShouldPrintHumanBatchPreview(PrintOption printOption)
        => !IsMachineReadablePrint(printOption);

    private static bool IsMachineReadablePrint(PrintOption printOption)
        => (printOption & (PrintOption.Json | PrintOption.Link | PrintOption.Index)) != 0;

    internal static async Task PrintRemoteRequestedOutputAsync(
        ICliBackend backend,
        Guid workflowId,
        DownloadSettings settings,
        CancellationToken ct,
        TextWriter? output = null,
        IReadOnlyCollection<Guid>? expectedJobIds = null)
    {
        var queue = await BuildRemotePrintQueueAsync(
            backend,
            workflowId,
            settings,
            expectedJobIds,
            ct);
        using var outputScope = output is null ? null : Printing.RedirectOutput(output);
        PrintOutputRenderer.PrintRequestedOutput(queue);
    }

    private static async Task<JobList> BuildRemotePrintQueueAsync(
        ICliBackend backend,
        Guid workflowId,
        DownloadSettings settings,
        IReadOnlyCollection<Guid>? expectedJobIds,
        CancellationToken ct)
    {
        var deadline = Stopwatch.GetTimestamp()
            + (long)(Stopwatch.Frequency * RetainedWorkflowAvailabilityTimeout.TotalSeconds);
        while (true)
        {
            var (queue, complete) = await TryBuildRemotePrintQueueAsync(
                backend,
                workflowId,
                settings,
                expectedJobIds,
                ct);
            if (complete)
                return queue;

            if (Stopwatch.GetTimestamp() >= deadline)
            {
                throw new InvalidOperationException(
                    "The completed workflow did not become available from daemon history. " +
                    "Check that daemon persistence is enabled and healthy.");
            }

            await Task.Delay(25, ct);
        }
    }

    private static async Task<(JobList Queue, bool Complete)> TryBuildRemotePrintQueueAsync(
        ICliBackend backend,
        Guid workflowId,
        DownloadSettings settings,
        IReadOnlyCollection<Guid>? expectedJobIds,
        CancellationToken ct)
    {
        var queue = new JobList("remote workflow")
        {
            Config = SettingsCloner.Clone(settings),
        };

        var workflow = await backend.GetWorkflowAsync(workflowId, ct);
        if (workflow == null)
            return (queue, false);

        var roots = await backend.GetJobsAsync(
            new JobQuery(null, null, null, workflowId, IncludeAll: false),
            ct);
        if (roots.Count != workflow.Summary.RootJobCount)
            return (queue, false);

        var details = new Dictionary<Guid, JobDetailDto>();
        foreach (var summary in roots)
        {
            if (!await LoadRemoteJobTreeAsync(backend, summary.JobId, details, ct))
                return (queue, false);
        }

        if (expectedJobIds != null
            && (details.Count != expectedJobIds.Count
                || expectedJobIds.Any(jobId => !details.ContainsKey(jobId))))
        {
            return (queue, false);
        }

        var rootDetails = details.Values
            .Where(detail => detail.Summary.Relationships.ParentJobId == null)
            .OrderBy(detail => detail.Summary.Display.DisplayId)
            .ToList();

        var visited = new HashSet<Guid>();
        foreach (var root in rootDetails)
        {
            var job = await ToRemotePrintJobAsync(backend, root, details, settings, visited, ct);
            if (job != null)
                queue.Add(job);
        }

        return (queue, true);
    }

    private static async Task<Job?> ToRemotePrintJobAsync(
        ICliBackend backend,
        JobDetailDto detail,
        IReadOnlyDictionary<Guid, JobDetailDto> details,
        DownloadSettings settings,
        HashSet<Guid> visited,
        CancellationToken ct)
    {
        if (!visited.Add(detail.Summary.JobId) || detail.Payload == null)
            return null;

        var effectiveSettings = RemotePrintSettings(settings, detail.Summary);

        Job? job = detail.Payload switch
        {
            ExtractJobPayloadDto extract
                => await ToRemoteExtractPrintJobAsync(backend, detail, extract, details, effectiveSettings, visited, ct),

            JobListPayloadDto
                => await ToRemoteJobListPrintJobAsync(backend, detail, details, effectiveSettings, visited, ct),

            SearchJobPayloadDto search
                => effectiveSettings.PrintResults
                    ? await ToSearchResultsJobAsync(backend, detail.Summary.JobId, search, ct)
                    : ToSearchJob(search, detail.Summary),

            SongJobPayloadDto song
                => effectiveSettings.PrintResults
                    ? await ToSongResultsJobAsync(backend, detail.Summary, song, ct)
                    : ToSongJob(song, detail.Summary),

            AlbumJobPayloadDto album
                => effectiveSettings.PrintResults
                    ? await ToAlbumResultsJobAsync(backend, detail.Summary.JobId, album, detail.Summary, ct)
                    : ToAlbumJob(album, detail.Summary),

            SongGroupsJobPayloadDto group
                => effectiveSettings.PrintResults
                    ? await ToGroupResultsJobAsync(
                        backend,
                        detail.Summary.JobId,
                        group,
                        ct)
                    : ToSongGroupsJob(group, ChildrenOf(detail, details)),

            AlbumGroupsJobPayloadDto albumGroups
                => effectiveSettings.PrintResults
                    ? await ToAlbumGroupsResultsJobAsync(
                        backend,
                        detail.Summary.JobId,
                        albumGroups,
                        ct)
                    : ToAlbumGroupsJob(albumGroups, detail.Summary),

            RetrieveFolderJobPayloadDto folder
                => ToRetrieveFolderJob(folder, detail.Summary),

            _ => null,
        };

        if (job != null)
            ApplyRemotePrintConfig(job, effectiveSettings);

        return job;
    }

    private static async Task<ExtractJob> ToRemoteExtractPrintJobAsync(
        ICliBackend backend,
        JobDetailDto detail,
        ExtractJobPayloadDto extract,
        IReadOnlyDictionary<Guid, JobDetailDto> details,
        DownloadSettings settings,
        HashSet<Guid> visited,
        CancellationToken ct)
    {
        var job = new ExtractJob(extract.Input, ParseRemoteInputType(extract.InputType));
        ApplyJobOutcome(job, detail.Summary.Lifecycle.LifecycleState, detail.Summary.Lifecycle.ActivityPhase, detail.Summary.Lifecycle.TerminalOutcome, detail.Summary.Lifecycle.SkipReason, detail.Summary.Lifecycle.FailureReason, detail.Summary.Lifecycle.FailureMessage, detail.Summary.Lifecycle.CancellationSource);

        if (extract.ResultJobId is Guid resultJobId
            && details.TryGetValue(resultJobId, out var resultDetail))
        {
            job.Result = await ToRemotePrintJobAsync(backend, resultDetail, details, settings, visited, ct);
        }

        return job;
    }

    private static async Task<JobList> ToRemoteJobListPrintJobAsync(
        ICliBackend backend,
        JobDetailDto detail,
        IReadOnlyDictionary<Guid, JobDetailDto> details,
        DownloadSettings settings,
        HashSet<Guid> visited,
        CancellationToken ct)
    {
        var jobList = new JobList(detail.Summary.Display.ItemName ?? detail.Summary.Display.QueryText);
        ApplyJobOutcome(jobList, detail.Summary.Lifecycle.LifecycleState, detail.Summary.Lifecycle.ActivityPhase, detail.Summary.Lifecycle.TerminalOutcome, detail.Summary.Lifecycle.SkipReason, detail.Summary.Lifecycle.FailureReason, detail.Summary.Lifecycle.FailureMessage, detail.Summary.Lifecycle.CancellationSource);

        foreach (var child in ChildrenOf(detail, details))
        {
            var childJob = await ToRemotePrintJobAsync(backend, child, details, settings, visited, ct);
            if (childJob != null)
                jobList.Add(childJob);
        }

        return jobList;
    }

    private static async Task<Job?> ToSearchResultsJobAsync(
        ICliBackend backend,
        Guid searchJobId,
        SearchJobPayloadDto search,
        CancellationToken ct)
    {
        if (search.AlbumQuery != null)
        {
            var folders = await backend.GetFolderResultsAsync(
                searchJobId,
                new FolderSearchProjectionRequestDto(
                    search.AlbumQuery,
                    IncludeFiles: true),
                ct);
            return folders == null
                ? null
                : new AlbumJob(JobRequestMapper.ToCore(search.AlbumQuery))
                {
                    Results = folders.Items.Select(CliSearchProjectionMapper.ToCore).ToList(),
                };
        }

        var fileProjection = new FileSearchProjectionRequestDto(
            search.SongQuery
                ?? new SongQueryDto(null, search.QueryText, null, null, null, false),
            search.IncludeFullResults);
        var files = await backend.GetFileResultsAsync(searchJobId, fileProjection, ct);
        return files == null
            ? null
            : new SongJob(JobRequestMapper.ToCore(fileProjection.SongQuery ?? new SongQueryDto(null, search.QueryText, null, null, null, false)))
            {
                Candidates = files.Items.Select(CliSearchProjectionMapper.ToCore).ToList(),
            };
    }

    private static async Task<Job?> ToSongResultsJobAsync(
        ICliBackend backend,
        JobSummaryDto summary,
        SongJobPayloadDto song,
        CancellationToken ct)
    {
        var files = await backend.GetFileResultsAsync(summary.JobId,
            new FileSearchProjectionRequestDto(IncludeFullResults: true), ct);
        var job = ToSongJob(song, summary);
        job.Candidates = files?.Items.Select(CliSearchProjectionMapper.ToCore).ToList();
        return job;
    }

    private static async Task<Job?> ToAlbumResultsJobAsync(
        ICliBackend backend,
        Guid albumJobId,
        AlbumJobPayloadDto album,
        JobSummaryDto? summary,
        CancellationToken ct)
    {
        var folders = await backend.GetFolderResultsAsync(albumJobId, includeFiles: true, ct);
        var job = ToAlbumJob(album, summary);
        job.Results = folders?.Items.Select(CliSearchProjectionMapper.ToCore).ToList() ?? [];
        return job;
    }

    private static async Task<Job?> ToGroupResultsJobAsync(
        ICliBackend backend,
        Guid songGroupsJobId,
        SongGroupsJobPayloadDto group,
        CancellationToken ct)
    {
        // Print-only discovery does not execute/register child jobs. Read the
        // same source projection as the UI instead of depending on those jobs.
        var results = await backend.GetTrackGroupResultsAsync(
            songGroupsJobId,
            new TrackGroupProjectionRequestDto(group.Query, IncludeCandidates: true),
            ct);
        return results == null ? null : new SongGroupsJob(JobRequestMapper.ToCore(group.Query))
        {
            Songs = results.Items.Select(result => new SongJob(JobRequestMapper.ToCore(result.Query))
            {
                ItemName = result.ItemName,
                Candidates = result.Candidates?.Select(CliSearchProjectionMapper.ToCore).ToList(),
            }).ToList(),
        };
    }

    private static async Task<Job?> ToAlbumGroupsResultsJobAsync(
        ICliBackend backend,
        Guid songGroupsJobId,
        AlbumGroupsJobPayloadDto group,
        CancellationToken ct)
    {
        var results = await backend.GetAlbumGroupResultsAsync(
            songGroupsJobId,
            new AlbumGroupProjectionRequestDto(group.Query, IncludeFolders: true),
            ct);
        return results == null ? null : new AlbumGroupsJob(JobRequestMapper.ToCore(group.Query))
        {
            Albums = results.Items.Select(result => new AlbumJob(JobRequestMapper.ToCore(result.Query))
            {
                ItemName = result.ItemName,
                Results = result.Folders?.Select(CliSearchProjectionMapper.ToCore).ToList() ?? [],
            }).ToList(),
        };
    }

    private static SearchJob ToSearchJob(SearchJobPayloadDto search, JobSummaryDto summary)
    {
        SearchJob job;
        if (search.AlbumQuery != null)
        {
            job = new SearchJob(JobRequestMapper.ToCore(search.AlbumQuery));
        }
        else if (search.SongQuery != null)
        {
            job = new SearchJob(
                JobRequestMapper.ToCore(search.SongQuery),
                search.IncludeFullResults);
        }
        else
        {
            job = new SearchJob(search.QueryText);
        }

        ApplyJobOutcome(job, summary.Lifecycle.LifecycleState, summary.Lifecycle.ActivityPhase, summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason, summary.Lifecycle.FailureReason, summary.Lifecycle.FailureMessage, summary.Lifecycle.CancellationSource);
        return job;
    }

    private static RetrieveFolderJob ToRetrieveFolderJob(RetrieveFolderJobPayloadDto folder, JobSummaryDto summary)
    {
        var directory = new PeerDirectoryIdentity(folder.Username, folder.FolderPath);
        var job = new RetrieveFolderJob(directory)
        {
            NewFilesFoundCount = folder.NewFilesFoundCount,
            RetrievalOutcome = ToCoreFolderRetrievalOutcome(folder.RetrievalOutcome),
        };

        ApplyJobOutcome(job, summary.Lifecycle.LifecycleState, summary.Lifecycle.ActivityPhase, summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason, summary.Lifecycle.FailureReason, summary.Lifecycle.FailureMessage, summary.Lifecycle.CancellationSource);
        return job;
    }

    private static void ApplyRemotePrintConfig(Job job, DownloadSettings settings)
        => job.Config = SettingsCloner.Clone(settings);

    private static DownloadSettings RemotePrintSettings(DownloadSettings inherited, JobSummaryDto summary)
    {
        var settings = SettingsCloner.Clone(inherited);
        if (summary.Display.PrintOption != ServerPrintOption.None)
            settings.PrintOption = summary.Display.PrintOption.ToCore();
        return settings;
    }

    private static InputType? ParseRemoteInputType(string? inputType)
        => InputTypes.TryParse(inputType, out var parsed)
            ? parsed
            : null;

    private static FolderRetrievalOutcome ToCoreFolderRetrievalOutcome(ServerFolderRetrievalOutcome outcome)
        => Enum.TryParse<FolderRetrievalOutcome>(outcome.ToString(), out var parsed)
            ? parsed
            : FolderRetrievalOutcome.None;

    private static async Task<bool> LoadRemoteJobTreeAsync(
        ICliBackend backend,
        Guid jobId,
        Dictionary<Guid, JobDetailDto> details,
        CancellationToken ct)
    {
        if (details.ContainsKey(jobId))
            return true;

        var detail = await backend.GetJobDetailAsync(jobId, ct);
        if (detail == null)
            return false;

        details[jobId] = detail;

        if (detail.Payload is ExtractJobPayloadDto { ResultJobId: Guid resultJobId })
        {
            if (!await LoadRemoteJobTreeAsync(backend, resultJobId, details, ct))
                return false;
        }

        var children = await backend.GetJobsAsync(
            new JobQuery(null, null, null, detail.Summary.Display.WorkflowId, IncludeAll: true,
                ParentJobId: detail.Summary.JobId),
            ct);
        if (children.Count != detail.ChildCount)
            return false;

        foreach (var child in children)
        {
            if (!await LoadRemoteJobTreeAsync(backend, child.JobId, details, ct))
                return false;
        }

        return true;
    }

    private static List<JobDetailDto> ChildrenOf(
        JobDetailDto detail,
        IReadOnlyDictionary<Guid, JobDetailDto> details)
        => details.Values
            .Where(candidate => candidate.Summary.Relationships.ParentJobId == detail.Summary.JobId)
            .OrderBy(candidate => candidate.Summary.Display.DisplayId)
            .ToList();

    internal static (ExtractJobDraftDto Job, SubmissionOptionsDto Options) BuildRemoteExtractRequest(
        ParsedInvocation invocation, DownloadSettings rootSettings, CliSettings cliSettings, Guid? workflowId = null)
    {
        var profiles = SplitProfileNames(invocation.ProfileName);
        // Named profile inputs come from the daemon unless the CLI supplied an override.
        bool useClientInput = profiles is not { Length: > 0 };
        string? input = useClientInput ? rootSettings.Extraction.Input : null;
        string? inputType = useClientInput ? rootSettings.Extraction.InputType.ToInputName() : null;
        var overrides = new List<SettingChange>();
        foreach (var change in invocation.Profile.Profile.Download.Operations)
        {
            // Input identifies the job. Only the remaining settings apply to its downloads.
            switch (change.Path)
            {
                case "Extraction.Input":
                    input = rootSettings.Extraction.Input;
                    break;
                case "Extraction.InputType":
                    inputType = rootSettings.Extraction.InputType.ToInputName();
                    break;
                default:
                    overrides.Add(change);
                    break;
            }
        }

        return (new ExtractJobDraftDto(input, inputType), new SubmissionOptionsDto(
            WorkflowId: workflowId,
            ProfileNames: profiles,
            ProfileContext: new Dictionary<string, bool>
            {
                ["interactive"] = cliSettings.InteractiveMode,
                ["progress-json"] = cliSettings.ProgressJson,
                ["no-progress"] = cliSettings.NoProgress,
            },
            DownloadSettings: DownloadSettingsPatchDtoMapper.FromCore(new SettingsPatch(overrides))));
    }

    private static string[]? SplitProfileNames(string? names)
        => string.IsNullOrWhiteSpace(names)
            ? null
            : names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static void LogCliSessionStart(ILogger logger, RemoteSettings remoteSettings)
        => CliLogMessages.SessionStarted(
            logger,
            remoteSettings.IsEnabled ? "remote" : "local");

    private static CliExitCode LogCliSessionExit(
        ILogger logger,
        CliExitCode exitCode,
        RemoteSettings? remoteSettings = null)
    {
        logger.LogDebug("CLI session in {Mode} mode ended with exit code {ExitCode}",
            remoteSettings?.IsEnabled == true ? "remote" : "local",
            (int)exitCode);
        return exitCode;
    }

    private static async Task RunDaemonAsync(
        ParsedInvocation invocation,
        ConfigFile configFile,
        DaemonSettings operatorSettings)
    {
        using var parentGone = new CancellationTokenSource();
        if (operatorSettings.StopOnStdinClose)
        {
            // Reading blocks for the life of the parent, so it has a thread of its own.
            new Thread(() =>
            {
                try
                {
                    using var input = Console.OpenStandardInput();
                    byte[] ignored = new byte[256];
                    while (input.Read(ignored) > 0) { }
                }
                catch (IOException) { }
                parentGone.Cancel();
            }) { IsBackground = true, Name = "daemon-parent-watch" }.Start();
        }

        // A restart requested through the API runs the daemon again in this
        // process, from the configuration as it is then.
        while (await RunDaemonOnceAsync(invocation, configFile, operatorSettings, parentGone.Token) && !parentGone.IsCancellationRequested)
        {
            configFile = ConfigManager.Load(ConfigManager.GetConfigPath(invocation));
            operatorSettings = ConfigManager.BindAll(configFile, invocation).Daemon;
        }
    }

    /// <returns>Whether the daemon stopped in order to restart.</returns>
    private static async Task<bool> RunDaemonOnceAsync(
        ParsedInvocation invocation,
        ConfigFile configFile,
        DaemonSettings operatorSettings,
        CancellationToken parentGone)
    {
        // The data directory is the operator's: stored settings cannot move themselves.
        string storedPath = StoredSettings.PathFor(operatorSettings.DataDirectory);
        DaemonConfiguration configuration;
        try { configuration = StoredSettings.Resolve(configFile, invocation, StoredSettings.Read(storedPath)); }
        catch (Exception ex) when (ex is ArgumentException || ex.Message.StartsWith("Input error:"))
        {
            throw new ArgumentException($"{ex.Message} (with stored settings from {storedPath})", ex);
        }
        var (engineSettings, daemonSettings) = (configuration.Engine, configuration.Daemon);
        var url = BuildDaemonListenUrl(daemonSettings);
        EnsureDaemonEndpointAvailable(daemonSettings);
        var options = daemonSettings.CreateServerOptions(engineSettings, configuration.Merged, invocation);

        bool restart = false;
        var app = ServerHost.Build([], options, url, configureServices: services =>
        {
            services.AddSingleton(provider => new DaemonConfigWatcher(
                configuration, storedPath, invocation,
                provider.GetRequiredService<EngineSupervisor>(),
                provider.GetRequiredService<ILogger<DaemonConfigWatcher>>(),
                restart: () =>
                {
                    restart = true;
                    provider.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>().StopApplication();
                }));
            services.AddHostedService(provider => provider.GetRequiredService<DaemonConfigWatcher>());
            services.AddSingleton<IDaemonSettingsEditor>(provider => provider.GetRequiredService<DaemonConfigWatcher>());
        });
        var logger = app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Sockseek.Cli.Daemon");
        using var exceptionObserver = ProcessExceptionObserver.Install(logger);
        CliLogMessages.DaemonStarting(logger, url);
        if (IsDaemonListenAddressNetworkExposed(daemonSettings))
            CliLogMessages.DaemonNetworkExposed(logger);
        using var stopWithParent = parentGone.Register(() =>
        {
            logger.LogInformation("Standard input closed; stopping the daemon with its parent process");
            app.Lifetime.StopApplication();
        });
        try
        {
            await app.RunAsync();
        }
        finally
        {
            CliLogMessages.DaemonStopped(logger);
        }
        return restart;
    }

    internal static void EnsureDaemonEndpointAvailable(DaemonSettings daemonSettings)
    {
        if (!System.Net.IPAddress.TryParse(daemonSettings.ListenIp, out var ipAddress))
            throw new ArgumentException($"Invalid daemon listen IP '{daemonSettings.ListenIp}'. Use a valid IP address such as 127.0.0.1, 0.0.0.0, ::1, or ::.");

        try
        {
            using var listener = new System.Net.Sockets.TcpListener(ipAddress, daemonSettings.ListenPort);
            listener.Start();
            listener.Stop();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            throw new DaemonEndpointUnavailableException(
                $"Cannot start Sockseek daemon on {BuildDaemonListenUrl(daemonSettings)}: {ExceptionText.Summary(ex)}",
                ex);
        }
    }

    internal static string BuildDaemonListenUrl(DaemonSettings daemonSettings)
    {
        if (!System.Net.IPAddress.TryParse(daemonSettings.ListenIp, out var ipAddress))
            throw new ArgumentException($"Invalid daemon listen IP '{daemonSettings.ListenIp}'. Use a valid IP address such as 127.0.0.1, 0.0.0.0, ::1, or ::.");

        var host = ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{ipAddress}]"
            : ipAddress.ToString();

        return $"http://{host}:{daemonSettings.ListenPort}";
    }

    internal static bool IsDaemonListenAddressNetworkExposed(DaemonSettings daemonSettings)
    {
        if (!System.Net.IPAddress.TryParse(daemonSettings.ListenIp, out var ipAddress))
            throw new ArgumentException($"Invalid daemon listen IP '{daemonSettings.ListenIp}'. Use a valid IP address such as 127.0.0.1, 0.0.0.0, ::1, or ::.");

        return ipAddress.Equals(System.Net.IPAddress.Any)
            || ipAddress.Equals(System.Net.IPAddress.IPv6Any);
    }

    internal sealed class DaemonEndpointUnavailableException : Exception
    {
        public DaemonEndpointUnavailableException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    private static SongJob ToSongJob(SongJobPayloadDto song, JobSummaryDto? summary)
    {
        var job = new SongJob(JobRequestMapper.ToCore(song.Query))
        {
            DownloadPath = song.File.DownloadPath,
            BytesTransferred = song.File.BytesTransferred,
            FileSize = song.File.FileSize,
            DownloadSource = ToSongDownloadSource(song.DownloadSource),
        };

        if (summary != null)
        {
            ApplyJobOutcome(job, summary.Lifecycle.LifecycleState, summary.Lifecycle.ActivityPhase, summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason, summary.Lifecycle.FailureReason, summary.Lifecycle.FailureMessage, summary.Lifecycle.CancellationSource);
        }

        if (song.ExactTarget != null)
        {
            job.ExactTarget = JobRequestMapper.ToPeerFileTarget(song.ExactTarget);
        }
        else if (song.Resolved is { Target: var target, Peer: var peer })
        {
            job.ResolvedTarget = CliSearchProjectionMapper.ToCore(new FileCandidateDto(
                new FileCandidateRefDto(target.Username, target.Filename),
                target.Username,
                target.Filename,
                new PeerInfoDto(target.Username, peer.HasFreeUploadSlot, peer.UploadSpeed),
                new FileMetadataDto(
                    Utils.GetFileNameSlsk(target.Filename),
                    target.Size ?? 0,
                    target.Extension,
                    target.BitRate,
                    target.BitDepth,
                    target.SampleRate,
                    target.Length)));
        }

        return job;
    }

    private static AlbumJob ToAlbumJob(AlbumJobPayloadDto album, JobSummaryDto? summary)
    {
        var job = new AlbumJob(JobRequestMapper.ToCore(album.Query))
        {
            DownloadPath = album.Directory.DownloadPath,
        };

        if (summary != null)
            ApplyJobOutcome(job, summary.Lifecycle.LifecycleState, summary.Lifecycle.ActivityPhase, summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason, summary.Lifecycle.FailureReason, summary.Lifecycle.FailureMessage, summary.Lifecycle.CancellationSource);

        return job;
    }

    private static SongGroupsJob ToSongGroupsJob(
        SongGroupsJobPayloadDto group,
        IEnumerable<JobDetailDto> children)
        => new(JobRequestMapper.ToCore(group.Query))
        {
            Songs = children
                .Where(child => child.Payload is SongJobPayloadDto)
                .Select(child => ToSongJob((SongJobPayloadDto)child.Payload!, child.Summary))
                .ToList(),
        };

    private static AlbumGroupsJob ToAlbumGroupsJob(AlbumGroupsJobPayloadDto albumGroups, JobSummaryDto? summary = null)
    {
        var job = new AlbumGroupsJob(JobRequestMapper.ToCore(albumGroups.Query));
        if (summary != null)
            ApplyJobOutcome(job, summary.Lifecycle.LifecycleState, summary.Lifecycle.ActivityPhase, summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason, summary.Lifecycle.FailureReason, summary.Lifecycle.FailureMessage, summary.Lifecycle.CancellationSource);
        return job;
    }

    private static void ApplyJobOutcome(
        Job job,
        JobLifecycleState? lifecycleState,
        JobActivityPhase? activityPhase,
        JobTerminalOutcome? terminalOutcome,
        JobSkipReason? skipReason,
        JobFailureReason? failureReason,
        string? failureMessage,
        JobCancellationSource cancellationSource)
    {
        if (lifecycleState == JobLifecycleState.AwaitingSelection)
        {
            job.SetAwaitingSelection();
            return;
        }

        if (lifecycleState is JobLifecycleState.Running or JobLifecycleState.Pending)
        {
            ApplyJobActivity(job, lifecycleState.Value, activityPhase ?? JobActivityPhase.None);
            return;
        }

        if (lifecycleState != JobLifecycleState.Terminal || terminalOutcome is null or JobTerminalOutcome.None)
            return;

        TryToCoreFailureReason(failureReason, out var parsedFailureReason);

        switch (terminalOutcome.Value)
        {
            case JobTerminalOutcome.Succeeded:
                job.SetDone();
                break;
            case JobTerminalOutcome.Skipped:
                job.SetSkipped(ToCoreSkipReason(skipReason), parsedFailureReason);
                break;
            case JobTerminalOutcome.PartialSuccess:
                job.SetPartialSuccess(failureMessage);
                break;
            case JobTerminalOutcome.Cancelled:
                job.SetCancelled(ToCoreCancellationSource(cancellationSource), failureMessage);
                break;
            case JobTerminalOutcome.Failed:
                job.Fail(parsedFailureReason, failureMessage);
                break;
        }
    }

    private static void ApplyJobActivity(Job job, JobLifecycleState lifecycleState, JobActivityPhase activityPhase)
    {
        if (lifecycleState == JobLifecycleState.Pending)
        {
            job.ResetToPending();
            return;
        }

        var corePhase = activityPhase switch
        {
            JobActivityPhase.Extracting => JobActivityPhase.Extracting,
            JobActivityPhase.Downloading => JobActivityPhase.Downloading,
            JobActivityPhase.RetrievingFolder => JobActivityPhase.RetrievingFolder,
            JobActivityPhase.RunningChildren => JobActivityPhase.RunningChildren,
            JobActivityPhase.Searching => JobActivityPhase.Searching,
            JobActivityPhase.SearchingWildcards => JobActivityPhase.SearchingWildcards,
            JobActivityPhase.WaitingForSearchConcurrency => JobActivityPhase.WaitingForSearchConcurrency,
            JobActivityPhase.SearchRateLimited => JobActivityPhase.SearchRateLimited,
            JobActivityPhase.ProcessingSearchResults => JobActivityPhase.ProcessingSearchResults,
            JobActivityPhase.Organizing => JobActivityPhase.Organizing,
            JobActivityPhase.RunningOnComplete => JobActivityPhase.RunningOnComplete,
            JobActivityPhase.RunningFallback => JobActivityPhase.RunningFallback,
            JobActivityPhase.SearchingFallback => JobActivityPhase.SearchingFallback,
            JobActivityPhase.DownloadingFallback => JobActivityPhase.DownloadingFallback,
            JobActivityPhase.ProcessingFallback => JobActivityPhase.ProcessingFallback,
            _ => JobActivityPhase.None,
        };

        if (corePhase == JobActivityPhase.None)
            job.UpdateActivity(JobActivityPhase.RunningChildren);
        else
            job.UpdateActivity(corePhase);
    }

    private static bool TryToCoreFailureReason(JobFailureReason? reason, out JobFailureReason coreReason)
    {
        if (reason == null)
        {
            coreReason = default;
            return false;
        }

        return Enum.TryParse(reason.Value.ToString(), out coreReason);
    }

    private static SongDownloadSource ToSongDownloadSource(SongDownloadSource source)
        => Enum.TryParse<SongDownloadSource>(source.ToString(), out var coreSource)
            ? coreSource
            : SongDownloadSource.None;

    private static JobSkipReason ToCoreSkipReason(JobSkipReason? reason)
        => reason == null
            ? JobSkipReason.None
            : Enum.TryParse(reason.Value.ToString(), out JobSkipReason coreReason)
                ? coreReason
                : JobSkipReason.None;

    private static JobCancellationSource ToCoreCancellationSource(JobCancellationSource source)
        => source == JobCancellationSource.None
            ? JobCancellationSource.InternalEngine
            : Enum.TryParse(source.ToString(), out JobCancellationSource coreSource)
                ? coreSource
                : JobCancellationSource.InternalEngine;

    private static void Write(
        CliOutputController output,
        LogLevel level,
        string message,
        string category = "cli")
        => CliProcessOutput.Write(output, level, message, category);
}
