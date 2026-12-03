using Sockseek.Core.Services;
using Sockseek.Api;
using Sockseek.Core.Diagnostics;
using Sockseek.Core.Sharing;
using Sockseek.Core.UserProfiles;
using Soulseek;

namespace Sockseek.Server.UserProfiles;

public sealed class UserProfileUnavailableException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public interface IUserProfileTransport
{
    Task<UserInfo> GetInfoAsync(string username, CancellationToken cancellationToken);
    Task<UserStatistics> GetStatisticsAsync(string username, CancellationToken cancellationToken);
}

public sealed class SoulseekUserProfileTransport(Func<ISoulseekClient?> clientProvider)
    : IUserProfileTransport
{
    public Task<UserInfo> GetInfoAsync(string username, CancellationToken cancellationToken)
        => Client().GetUserInfoAsync(username, cancellationToken);

    public Task<UserStatistics> GetStatisticsAsync(string username, CancellationToken cancellationToken)
        => Client().GetUserStatisticsAsync(username, cancellationToken);

    private ISoulseekClient Client()
        => clientProvider() ?? throw new UserProfileUnavailableException("Soulseek is unavailable.");
}

/// <summary>
/// Daemon-lifetime composite profile coordinator. Identical requests share one
/// set of protocol calls. Details stay cached until explicit refresh or eviction;
/// presence has its own live owner. Retained pictures are bounded by count and byte-budget
/// eviction, never by rejecting otherwise valid peer data.
/// </summary>
public sealed class UserProfileService : IAsyncDisposable
{
    public static readonly TimeSpan SectionTimeout = TimeSpan.FromSeconds(10);
    public const int DefaultNetworkConcurrency = 4;
    public const int MaximumCachedProfiles = 128;
    public const long PictureCacheByteTarget = 32L * 1024 * 1024;

    private readonly IUserProfileTransport transport;
    private readonly Func<CancellationToken, Task> ensureSessionStarted;
    private readonly Func<string?> localAccountProvider;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly TimeSpan sectionTimeout;
    private readonly ILogger<UserProfileService> logger;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<ProfileKey, ActiveProfile> active = [];
    private readonly Dictionary<ProfileKey, CachedProfile> cache = [];
    private readonly SemaphoreSlim networkGate;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object sessionSync = new();
    private readonly object connectionSync = new();
    private CancellationTokenSource connectionLifetime = new();
    private Task? sessionStartup;
    private int observedLoggedInSession;
    private int disposeState;

    public UserProfileService(
        IUserProfileTransport transport,
        Func<CancellationToken, Task> ensureSessionStarted,
        Func<string?> localAccountProvider,
        ILogger<UserProfileService> logger,
        int networkConcurrency = DefaultNetworkConcurrency,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? sectionTimeout = null)
    {
        this.transport = transport ?? throw new ArgumentNullException(nameof(transport));
        this.ensureSessionStarted = ensureSessionStarted ?? throw new ArgumentNullException(nameof(ensureSessionStarted));
        this.localAccountProvider = localAccountProvider ?? throw new ArgumentNullException(nameof(localAccountProvider));
        this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        this.sectionTimeout = sectionTimeout ?? SectionTimeout;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (networkConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(networkConcurrency));
        if (this.sectionTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sectionTimeout));

        networkGate = new SemaphoreSlim(networkConcurrency, networkConcurrency);
    }

    /// <param name="partial">Return the server's statistics without waiting for a slow peer.</param>
    public async Task<UserProfileDto> GetAsync(
        string username,
        bool refresh = false,
        CancellationToken cancellationToken = default,
        bool partial = false)
    {
        (CachedProfile? cached, ActiveProfile? running) = await FindOrStartAsync(
            username, refresh, cancellationToken).ConfigureAwait(false);
        if (cached is not null)
            return cached.Profile;
        if (partial)
        {
            await Task.WhenAny(running!.Partial.Task, running.Completion)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!running.Completion.IsCompleted)
                return await running.Partial.Task.ConfigureAwait(false);
        }
        // The daemon owns the operation; cancelling one HTTP/CLI waiter detaches.
        return (await running!.Completion.WaitAsync(cancellationToken).ConfigureAwait(false)).Profile;
    }

    public async Task<UserPicture?> GetPictureAsync(
        string username,
        CancellationToken cancellationToken = default)
    {
        (CachedProfile? cached, ActiveProfile? running) = await FindOrStartAsync(
            username, refresh: false, cancellationToken).ConfigureAwait(false);
        return (cached ?? await running!.Completion.WaitAsync(cancellationToken).ConfigureAwait(false)).Picture;
    }

    public void OnSoulseekStateChanged(SoulseekClientStates state)
    {
        if (Volatile.Read(ref disposeState) != 0)
            return;
        if (state.HasFlag(SoulseekClientStates.Connected)
            && state.HasFlag(SoulseekClientStates.LoggedIn))
        {
            Volatile.Write(ref observedLoggedInSession, 1);
            return;
        }
        if (Interlocked.Exchange(ref observedLoggedInSession, 0) == 0)
            return;

        CancellationTokenSource previous;
        lock (connectionSync)
        {
            previous = connectionLifetime;
            connectionLifetime = new CancellationTokenSource();
        }
        previous.Cancel();
        previous.Dispose();
        lock (sessionSync)
            sessionStartup = null;
    }

    /// <summary>Exactly one of the two is returned.</summary>
    private async Task<(CachedProfile? Cached, ActiveProfile? Active)> FindOrStartAsync(
        string username,
        bool refresh,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposeState) != 0, this);
        username = PeerUsername.Validate(username);
        string peerHash = LogIdentity.PeerHash(username);

        try
        {
            await EnsureSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            UserProfileLogMessages.SessionUnavailable(logger, exception, peerHash);
            throw;
        }
        string localAccount = PeerUsername.Validate(
            localAccountProvider()
            ?? throw new UserProfileUnavailableException("Soulseek is not logged in."));
        var key = new ProfileKey(localAccount, username);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (active.TryGetValue(key, out ActiveProfile? running))
            {
                UserProfileLogMessages.JoinedActive(logger, peerHash);
                return (null, running);
            }
            if (!refresh
                && cache.TryGetValue(key, out CachedProfile? existing))
            {
                existing.LastAccess = utcNow();
                UserProfileLogMessages.ReusedCached(
                    logger,
                    peerHash,
                    (long)(utcNow() - existing.Profile.ObservedAtUtc).TotalMilliseconds);
                return (existing, null);
            }
            CancellationToken connectionToken;
            lock (connectionSync)
                connectionToken = connectionLifetime.Token;
            var partial = new TaskCompletionSource<UserProfileDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new ActiveProfile(partial, RunAndStoreAsync(key, peerHash, partial, connectionToken));
            active.Add(key, started);
            return (null, started);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsureSessionAsync(CancellationToken cancellationToken)
    {
        Task startup;
        lock (sessionSync)
            startup = sessionStartup ??= ensureSessionStarted(lifetime.Token);

        try
        {
            await startup.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (sessionSync)
            {
                if (ReferenceEquals(sessionStartup, startup))
                    sessionStartup = null;
            }
            throw new UserProfileUnavailableException("Soulseek is unavailable.", ex);
        }
    }

    private async Task<CachedProfile> RunAndStoreAsync(
        ProfileKey key,
        string peerHash,
        TaskCompletionSource<UserProfileDto> partial,
        CancellationToken connectionToken)
    {
        using OperationLogScope operationLog = OperationLogScope.Start(
            logger, "user-profile.fetch", peerHash);
        bool networkAcquired = false;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(
            lifetime.Token,
            connectionToken);
        try
        {
            await networkGate.WaitAsync(operation.Token).ConfigureAwait(false);
            networkAcquired = true;
            Task<SectionResult<UserInfo>> infoTask = CaptureAsync(
                token => transport.GetInfoAsync(key.Username, token),
                operation.Token,
                sectionTimeout,
                logger,
                peerHash,
                "info");
            Task<SectionResult<UserStatistics>> statisticsTask = CaptureAsync(
                token => transport.GetStatisticsAsync(key.Username, token),
                operation.Token,
                sectionTimeout,
                logger,
                peerHash,
                "statistics");
            if (await Task.WhenAny(infoTask, statisticsTask).ConfigureAwait(false) == statisticsTask
                && await statisticsTask.ConfigureAwait(false) is { Value: not null } early)
            {
                var pending = new SectionResult<UserInfo>(
                    new UserProfileSectionDto(ResourceSectionState.Pending, null), null);
                partial.TrySetResult(Compose(key.Username, pending, early, pending.Section, null, utcNow()));
            }
            await Task.WhenAll(infoTask, statisticsTask).ConfigureAwait(false);

            SectionResult<UserInfo> info = await infoTask.ConfigureAwait(false);
            SectionResult<UserStatistics> statistics = await statisticsTask.ConfigureAwait(false);

            (UserProfileSectionDto PictureSection, UserPicture? Picture) picture =
                await ResolvePictureAsync(info, operation.Token, logger, peerHash).ConfigureAwait(false);
            DateTimeOffset observedAt = utcNow();
            UserProfileDto profile = Compose(
                key.Username, info, statistics, picture.PictureSection, picture.Picture, observedAt);
            var cached = new CachedProfile(profile, picture.Picture, observedAt);

            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                cache[key] = cached;
                EvictCache(key);
            }
            finally
            {
                gate.Release();
            }
            ResourceSectionState[] states =
            [
                info.Section.State,
                statistics.Section.State,
                picture.PictureSection.State,
            ];
            int availableSections = states.Count(state => state == ResourceSectionState.Available);
            string outcome = availableSections == states.Length
                ? "available"
                : $"partial-{availableSections}-of-{states.Length}";
            if (availableSections == states.Length)
            {
                operationLog.Succeeded(
                    outcome,
                    itemCount: availableSections,
                    byteCount: picture.Picture?.Bytes.Length);
            }
            else
            {
                operationLog.Degraded(
                    outcome,
                    itemCount: availableSections,
                    byteCount: picture.Picture?.Bytes.Length);
            }
            return cached;
        }
        catch (OperationCanceledException ex) when (!lifetime.IsCancellationRequested)
        {
            operationLog.Failed(ex, "connection-lost");
            throw new UserProfileUnavailableException("Soulseek connection was lost.", ex);
        }
        catch (OperationCanceledException)
        {
            operationLog.Cancelled();
            throw;
        }
        catch (Exception exception)
        {
            operationLog.Failed(exception);
            throw;
        }
        finally
        {
            if (networkAcquired)
                networkGate.Release();
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                active.Remove(key);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static UserProfileDto Compose(
        string username,
        SectionResult<UserInfo> info,
        SectionResult<UserStatistics> statistics,
        UserProfileSectionDto pictureSection,
        UserPicture? picture,
        DateTimeOffset observedAt)
        => new(
            username,
            false,
            false,
            info.Section,
            statistics.Section,
            pictureSection,
            info.Value is { } infoValue
                ? UserProfileText.NormalizeDescription(infoValue.Description)
                : null,
            NonNegative(statistics.Value?.FileCount),
            NonNegative(statistics.Value?.DirectoryCount),
            NonNegative(statistics.Value?.AverageSpeed),
            UploadCount(statistics.Value?.UploadCount),
            NonNegativeInt(info.Value?.UploadSlots),
            NonNegativeInt(info.Value?.QueueLength),
            info.Value?.HasFreeUploadSlot,
            picture is null
                ? null
                : new UserPictureRefDto(
                    $"/api/users/{Uri.EscapeDataString(username)}/picture?v={picture.ETag.Trim('"')}",
                    picture.MediaType,
                    picture.Bytes.Length,
                    picture.ETag),
            observedAt);

    private static async Task<SectionResult<T>> CaptureAsync<T>(
        Func<CancellationToken, Task<T>> request,
        CancellationToken operationToken,
        TimeSpan timeoutDuration,
        ILogger logger,
        string peerHash,
        string section)
        where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
        timeout.CancelAfter(timeoutDuration);
        try
        {
            T value = await request(timeout.Token).ConfigureAwait(false);
            return new SectionResult<T>(
                new UserProfileSectionDto(ResourceSectionState.Available, null),
                value);
        }
        catch (OperationCanceledException) when (!operationToken.IsCancellationRequested)
        {
            return new SectionResult<T>(
                new UserProfileSectionDto(ResourceSectionState.TimedOut, "timeout"),
                null);
        }
        catch (UserOfflineException)
        {
            return new SectionResult<T>(
                new UserProfileSectionDto(ResourceSectionState.Unavailable, "offline"),
                null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            UserProfileLogMessages.SectionFailed(
                logger, exception, peerHash, section);
            return new SectionResult<T>(
                new UserProfileSectionDto(
                    ResourceSectionState.Unavailable,
                    PeerConnectionFailure.Matches(exception) ? PeerConnectionFailure.Code : "request-failed"),
                null);
        }
    }

    private static async Task<(UserProfileSectionDto PictureSection, UserPicture? Picture)>
        ResolvePictureAsync(
            SectionResult<UserInfo> info,
            CancellationToken cancellationToken,
            ILogger logger,
            string peerHash)
    {
        if (info.Value is null)
            return (info.Section, null);
        if (!info.Value.HasPicture || info.Value.Picture is null)
            return (new UserProfileSectionDto(ResourceSectionState.Available, null), null);

        try
        {
            UserPicture picture = await UserPictureCodec.ValidateRemoteAsync(
                info.Value.Picture,
                cancellationToken).ConfigureAwait(false);
            return (new UserProfileSectionDto(ResourceSectionState.Available, null), picture);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (new UserProfileSectionDto(ResourceSectionState.TimedOut, "decode-timeout"), null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            UserProfileLogMessages.PictureRejected(logger, exception, peerHash);
            return (new UserProfileSectionDto(ResourceSectionState.Unavailable, "invalid-image"), null);
        }
    }

    private void EvictCache(ProfileKey newest)
    {
        long pictureBytes = cache.Values.Sum(value => (long)(value.Picture?.Bytes.Length ?? 0));
        while (cache.Count > MaximumCachedProfiles || pictureBytes > PictureCacheByteTarget)
        {
            KeyValuePair<ProfileKey, CachedProfile>[] victims = cache
                .Where(pair => !pair.Key.Equals(newest))
                .OrderBy(pair => pair.Value.LastAccess)
                .Take(1)
                .ToArray();
            if (victims.Length == 0)
                break;
            pictureBytes -= victims[0].Value.Picture?.Bytes.Length ?? 0;
            cache.Remove(victims[0].Key);
        }
    }

    private static long? NonNegative(int? value) => value >= 0 ? value.Value : null;
    private static int? NonNegativeInt(int? value) => value >= 0 ? value : null;
    private static int? UploadCount(long? value)
        => value is >= 0 and <= int.MaxValue ? (int)value.Value : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeState, 1) != 0)
            return;
        lifetime.Cancel();
        CancellationTokenSource connection;
        lock (connectionSync)
        {
            connection = connectionLifetime;
            connectionLifetime = new CancellationTokenSource();
        }
        connection.Cancel();
        Task[] pending;
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            pending = active.Values.Select(value => value.Completion).ToArray<Task>();
            cache.Clear();
        }
        finally
        {
            gate.Release();
        }
        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch { /* disposal observes and suppresses daemon-lifetime cancellation */ }
        connection.Dispose();
        connectionLifetime.Dispose();
        lifetime.Dispose();
        networkGate.Dispose();
        gate.Dispose();
    }

    private sealed record SectionResult<T>(UserProfileSectionDto Section, T? Value)
        where T : class;

    private sealed record ActiveProfile(
        TaskCompletionSource<UserProfileDto> Partial,
        Task<CachedProfile> Completion);

    private sealed class CachedProfile(
        UserProfileDto profile,
        UserPicture? picture,
        DateTimeOffset lastAccess)
    {
        public UserProfileDto Profile { get; } = profile;
        public UserPicture? Picture { get; } = picture;
        public DateTimeOffset LastAccess { get; set; } = lastAccess;
    }

    private readonly record struct ProfileKey(string LocalAccount, string Username);
}

internal static partial class UserProfileLogMessages
{
    [LoggerMessage(
        EventId = 4100,
        EventName = "user-profile.session-unavailable",
        Level = LogLevel.Error,
        Message = "User profile session unavailable for peer hash {PeerHash}")]
    public static partial void SessionUnavailable(
        ILogger logger, Exception exception, string peerHash);

    [LoggerMessage(
        EventId = 4101,
        EventName = "user-profile.joined-active",
        Level = LogLevel.Debug,
        Message = "Joined active user profile acquisition for peer hash {PeerHash}")]
    public static partial void JoinedActive(ILogger logger, string peerHash);

    [LoggerMessage(
        EventId = 4102,
        EventName = "user-profile.reused-cache",
        Level = LogLevel.Debug,
        Message = "Reused cached user profile for peer hash {PeerHash} at age {AgeMs} ms")]
    public static partial void ReusedCached(ILogger logger, string peerHash, long ageMs);

    [LoggerMessage(
        EventId = 4103,
        EventName = "user-profile.section-failed",
        Level = LogLevel.Warning,
        Message = "User profile {Section} section failed for peer hash {PeerHash}")]
    public static partial void SectionFailed(
        ILogger logger, Exception exception, string peerHash, string section);

    [LoggerMessage(
        EventId = 4104,
        EventName = "user-profile.picture-rejected",
        Level = LogLevel.Debug,
        Message = "User profile picture was rejected for peer hash {PeerHash}")]
    public static partial void PictureRejected(
        ILogger logger, Exception exception, string peerHash);
}
