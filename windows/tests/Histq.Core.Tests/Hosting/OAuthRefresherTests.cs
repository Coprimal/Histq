// Tests of the single-flight OAuth refresher with an in-memory store and a fake token request: no test reaches the
// network or Credential Manager. Rotating refresh tokens are single-use, so these guard that one refresh runs per
// account, that the new pair is saved before anyone gets its access token, and that a rejected or used-up pair is never
// sent again. Token checks are bound to a bool first, so a failure never prints a token.
//
// Ported from OAuthRefresherTests.swift at 76522de: every row. The store and the token request yield on every call (the
// Mac's Task.yield), so concurrent callers really interleave; the clock is fixed.
namespace Histq.Core.Tests;

public sealed class OAuthRefresherTests
{
    private const string Key = "gitlab.profile.gitlab.com";

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);

    /// <summary>Made-up tokens. <c>Expired</c> is still valid for 30 s, inside the refresh margin.</summary>
    private static readonly OAuthRefresher.TokenPair Expired = new("fake-access-old", "fake-refresh-old", Now.AddSeconds(30));

    private static readonly OAuthRefresher.TokenPair Fresh = new("fake-access-new", "fake-refresh-new", Now.AddSeconds(7200));

    /// <summary>The account store: yields on every call and logs saves. A write signals <see cref="WriteEntered"/>,
    /// then waits on <see cref="WriteGate"/> (open by default) before it saves.</summary>
    private sealed class Store : IOAuthStore
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<string, OAuthRefresher.TokenPair> _pairs = new(StringComparer.Ordinal);
        private readonly List<string> _log = [];

        public Store(OAuthRefresher.TokenPair? pair)
        {
            if (pair is not null)
                _pairs[Key] = pair;
        }

        public volatile bool FailWrites;

        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WriteGate { get; init; } = Task.CompletedTask;

        public OAuthRefresher.TokenPair? Pair
        {
            get
            {
                lock (_lock)
                    return _pairs.GetValueOrDefault(Key);
            }
        }

        public void Set(OAuthRefresher.TokenPair pair)
        {
            lock (_lock)
                _pairs[Key] = pair;
        }

        public void Log(string entry)
        {
            lock (_lock)
                _log.Add(entry);
        }

        public IReadOnlyList<string> Entries
        {
            get
            {
                lock (_lock)
                    return [.. _log];
            }
        }

        public async Task<OAuthRefresher.TokenPair?> ReadAsync(string key)
        {
            await Task.Yield();
            lock (_lock)
                return _pairs.GetValueOrDefault(key);
        }

        public async Task WriteAsync(OAuthRefresher.TokenPair pair, string key)
        {
            await Task.Yield();
            WriteEntered.TrySetResult();
            await WriteGate;
            if (FailWrites)
                throw new IOException("write failed");
            lock (_lock)
            {
                _pairs[key] = pair;
                _log.Add("save");
            }
        }
    }

    /// <summary>The token request: records the refresh tokens it was sent and answers with its answer
    /// (<c>(refreshToken, call)</c>, the call counted from 1).</summary>
    private sealed class Endpoint(Func<string, int, DeviceFlow.Token>? answer = null)
    {
        private readonly Lock _lock = new();
        private readonly List<string> _sent = [];

        private readonly Func<string, int, DeviceFlow.Token> _answer = answer
            ?? ((_, call) => new DeviceFlow.Token($"fake-access-{call}", $"fake-refresh-{call}", 7200));

        public IReadOnlyList<string> Sent
        {
            get
            {
                lock (_lock)
                    return [.. _sent];
            }
        }

        public int Count => Sent.Count;

        public async Task<DeviceFlow.Token> RefreshAsync(string refreshToken)
        {
            int call;
            lock (_lock)
            {
                _sent.Add(refreshToken);
                call = _sent.Count;
            }

            for (var index = 0; index < 5; index++)
                await Task.Yield();
            return _answer(refreshToken, call);
        }
    }

    private static OAuthRefresher Refresher(Store store, Endpoint endpoint) =>
        new(store, (_, refreshToken) => endpoint.RefreshAsync(refreshToken), () => Now);

    /// <summary>The error <see cref="OAuthRefresher.TokenAsync"/> throws, or null when it hands out a token.</summary>
    private static async Task<Exception?> Failure(OAuthRefresher refresher, string? rejecting = null)
    {
        try
        {
            _ = await refresher.TokenAsync(Key, rejecting);
            return null;
        }
        catch (Exception error)
        {
            return error;
        }
    }

    private static bool IsKind(Exception? error, RefresherErrorKind kind) => error is RefresherError { } failure && failure.Kind == kind;

    private static bool IsReconnect(Exception? error) => IsKind(error, RefresherErrorKind.ReconnectNeeded);

    // Concurrent callers of an expired token share one refresh, saved before anyone gets the new token
    // (Mac: singleFlight).
    [Fact]
    public async Task ConcurrentCallersShareOneRefreshSavedBeforeAnyoneGetsTheNewToken()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Store(Expired) { WriteGate = gate.Task };
        var endpoint = new Endpoint();
        var refresher = Refresher(store, endpoint);

        var savedFirst = 0;
        var callers = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            var token = await refresher.TokenAsync(Key);
            store.Log("return");
            if (store.Pair?.AccessToken == token)
                Interlocked.Increment(ref savedFirst);
            return token;
        }, TestContext.Current.CancellationToken)).ToArray();

        // While the save is held, no caller (the one refreshing or those waiting on it) has the new token.
        await store.WriteEntered.Task.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken);
        var noneReturned = !callers.Any(caller => caller.IsCompleted);
        Assert.True(noneReturned);
        gate.SetResult();
        var tokens = await Task.WhenAll(callers);

        Assert.Equal(1, endpoint.Count);
        var sentOld = endpoint.Sent.SequenceEqual(["fake-refresh-old"]);
        Assert.True(sentOld);
        var allNew = tokens.Length == 20 && tokens.All(token => token == "fake-access-1");
        Assert.True(allNew);
        var storedRotated = store.Pair?.RefreshToken == "fake-refresh-1" && store.Pair?.AccessToken == "fake-access-1";
        Assert.True(storedRotated);
        Assert.Equal(Now.AddSeconds(7200), store.Pair?.ExpiresAt);
        var log = store.Entries;
        Assert.Equal("save", log[0]);
        Assert.Single(log, entry => entry == "save");
        Assert.Equal(20, savedFirst);

        // The new token is fresh: later calls get it without a request.
        var again = await refresher.TokenAsync(Key) == "fake-access-1";
        Assert.True(again);
        Assert.Equal(1, endpoint.Count);
    }

    // A 400 or 401 from the token endpoint needs a reconnect, makes no more requests, and clears with a new pair
    // (Mac: rejected).
    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    public async Task ARejectedRefreshNeedsAReconnectAndClearsWithANewPair(int status)
    {
        var rejection = status == 401 ? HostingError.Unauthorized() : HostingError.Http(400, "invalid_grant");
        var store = new Store(Expired);
        var endpoint = new Endpoint((_, _) => throw rejection);
        var refresher = Refresher(store, endpoint);

        Assert.True(IsReconnect(await Failure(refresher)));
        Assert.Equal(1, endpoint.Count);
        Assert.True(IsReconnect(await Failure(refresher)));
        Assert.True(IsReconnect(await Failure(refresher, rejecting: "fake-access-old")));
        Assert.Equal(1, endpoint.Count);
        var kept = store.Pair == Expired;
        Assert.True(kept);

        // A reconnect saves a new pair: the mark clears.
        store.Set(Fresh);
        var works = await refresher.TokenAsync(Key) == "fake-access-new";
        Assert.True(works);
        Assert.Equal(1, endpoint.Count);
    }

    // A pair another process already rotated is used without a token request (Mac: rotatedElsewhere).
    [Fact]
    public async Task APairAnotherProcessRotatedIsUsedWithoutATokenRequest()
    {
        var store = new Store(Fresh);
        var endpoint = new Endpoint();
        var refresher = Refresher(store, endpoint);
        _ = await refresher.TokenAsync(Key);

        // The token just handed out got a 401, and another process saved a newer pair meanwhile.
        store.Set(new OAuthRefresher.TokenPair("fake-access-other", "fake-refresh-other", Now.AddSeconds(3600)));
        var usesNewer = await refresher.TokenAsync(Key, "fake-access-new") == "fake-access-other";
        Assert.True(usesNewer);
        Assert.Equal(0, endpoint.Count);

        // Without a newer pair, the forced call refreshes with the stored refresh token.
        var refreshed = await refresher.TokenAsync(Key, "fake-access-other") == "fake-access-1";
        Assert.True(refreshed);
        var sentOther = endpoint.Sent.SequenceEqual(["fake-refresh-other"]);
        Assert.True(sentOther);
    }

    // A rejected refresh retries once with a newer refresh token found in the store; when the newer pair's access
    // token is still valid it is used as is (Mac: retryWithNewerRefreshToken).
    [Fact]
    public async Task ARejectedRefreshRetriesOnceWithANewerRefreshTokenFromTheStore()
    {
        var store = new Store(Expired);
        var newer = new OAuthRefresher.TokenPair("fake-access-other", "fake-refresh-other", Now.AddSeconds(-5));
        var endpoint = new Endpoint((refreshToken, call) =>
        {
            if (refreshToken != "fake-refresh-other")
            {
                // Another process rotated the pair while this request was on its way.
                store.Set(newer);
                throw HostingError.Http(400, "invalid_grant");
            }

            return new DeviceFlow.Token($"fake-access-{call}", $"fake-refresh-{call}", 600);
        });
        var refresher = Refresher(store, endpoint);

        var token = await refresher.TokenAsync(Key) == "fake-access-2";
        Assert.True(token);
        var sent = endpoint.Sent.SequenceEqual(["fake-refresh-old", "fake-refresh-other"]);
        Assert.True(sent);
        var stored = store.Pair?.RefreshToken == "fake-refresh-2";
        Assert.True(stored);

        // When the newer pair's access token is still valid, it is used as is: no second rotation.
        var freshStore = new Store(Expired);
        var freshEndpoint = new Endpoint((_, _) =>
        {
            freshStore.Set(Fresh);
            throw HostingError.Http(400, "invalid_grant");
        });
        var usesNewer = await Refresher(freshStore, freshEndpoint).TokenAsync(Key) == "fake-access-new";
        Assert.True(usesNewer);
        Assert.Equal(1, freshEndpoint.Count);
        var kept = freshStore.Pair == Fresh;
        Assert.True(kept);
    }

    // Forget during a refresh: nothing is saved or handed out, and a new sign-in is kept (Mac: forgetDuringRefresh).
    [Fact]
    public async Task ForgetDuringARefreshSavesAndHandsOutNothing()
    {
        var store = new Store(Expired);
        var sent = 0;
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forgotten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresher = new OAuthRefresher(store, async (_, _) =>
        {
            Interlocked.Increment(ref sent);
            requested.TrySetResult();
            await forgotten.Task;
            return new DeviceFlow.Token("fake-access-1", "fake-refresh-1", 7200);
        }, () => Now);

        var caller = Failure(refresher);
        await requested.Task.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken);
        // A reconnect saves a new pair and forgets the account while the old grant's request is on its way.
        store.Set(Fresh);
        refresher.Forget(Key);
        forgotten.SetResult();

        var cancelled = await caller.WaitAsync(StubHandler.Patience, TestContext.Current.CancellationToken)
            is OperationCanceledException;
        Assert.True(cancelled);
        var kept = store.Pair == Fresh;
        Assert.True(kept);
        Assert.Empty(store.Entries);
        var usesNewSignIn = await refresher.TokenAsync(Key) == "fake-access-new";
        Assert.True(usesNewSignIn);
        Assert.Equal(1, Volatile.Read(ref sent));
    }

    // A network failure keeps the pair, and a later call refreshes again (Mac: networkFailure).
    [Fact]
    public async Task ANetworkFailureKeepsThePairAndALaterCallRefreshesAgain()
    {
        var store = new Store(Expired);
        var endpoint = new Endpoint((_, call) => call == 1
            ? throw HostingError.Transport("URL error -1009")
            : new DeviceFlow.Token($"fake-access-{call}", $"fake-refresh-{call}", 600));
        var refresher = Refresher(store, endpoint);

        var error = await Failure(refresher);
        Assert.True(IsKind(error, RefresherErrorKind.RefreshFailed));
        Assert.IsType<HostingError>(error?.InnerException);
        var kept = store.Pair == Expired;
        Assert.True(kept);

        var token = await refresher.TokenAsync(Key) == "fake-access-2";
        Assert.True(token);
        var sent = endpoint.Sent.SequenceEqual(["fake-refresh-old", "fake-refresh-old"]);
        Assert.True(sent);
    }

    // Without a refresh token: an expired or refused token needs a reconnect, a valid one is handed out
    // (Mac: noRefreshToken).
    [Fact]
    public async Task WithoutARefreshTokenAnExpiredOrRefusedTokenNeedsAReconnect()
    {
        var endpoint = new Endpoint();
        var expired = Refresher(new Store(new OAuthRefresher.TokenPair("fake-access-old", ExpiresAt: Now)), endpoint);
        Assert.True(IsReconnect(await Failure(expired)));

        var valid = Refresher(new Store(new OAuthRefresher.TokenPair("fake-access-pat")), endpoint);
        var handedOut = await valid.TokenAsync(Key) == "fake-access-pat";
        Assert.True(handedOut);
        Assert.True(IsReconnect(await Failure(valid, rejecting: "fake-access-pat")));

        Assert.True(IsReconnect(await Failure(Refresher(new Store(null), endpoint))));
        Assert.Equal(0, endpoint.Count);
    }

    // A straggler refused an access token already replaced gets the current one without a token request, also from
    // another process's refresher (Mac: stragglerRejection).
    [Fact]
    public async Task AStragglerRefusedAReplacedTokenGetsTheCurrentOneWithoutARequest()
    {
        var store = new Store(Fresh);
        var endpoint = new Endpoint();
        var refresher = Refresher(store, endpoint);
        _ = await refresher.TokenAsync(Key);

        // Two requests got a 401 for the same token: the first refreshes, the second gets the new token as it is.
        var first = await refresher.TokenAsync(Key, "fake-access-new") == "fake-access-1";
        Assert.True(first);
        var second = await refresher.TokenAsync(Key, "fake-access-new") == "fake-access-1";
        Assert.True(second);
        Assert.Equal(1, endpoint.Count);

        // So does another process's refresher, which never handed out that token: the store already has a newer one.
        var other = Refresher(store, endpoint);
        var fromStore = await other.TokenAsync(Key, "fake-access-new") == "fake-access-1";
        Assert.True(fromStore);
        Assert.Equal(1, endpoint.Count);
    }

    // A refresh answer without a refresh token keeps the old one (Mac: keepsRefreshToken).
    [Fact]
    public async Task ARefreshAnswerWithoutARefreshTokenKeepsTheOldOne()
    {
        var store = new Store(Expired);
        var endpoint = new Endpoint((_, call) => new DeviceFlow.Token($"fake-access-{call}", ExpiresIn: 600));
        var refresher = Refresher(store, endpoint);

        var token = await refresher.TokenAsync(Key) == "fake-access-1";
        Assert.True(token);
        var stored = store.Pair == new OAuthRefresher.TokenPair("fake-access-1", "fake-refresh-old", Now.AddSeconds(600));
        Assert.True(stored);
    }

    // A failed save hands out no token, and the used-up refresh token is never sent again (Mac: saveFailure).
    [Fact]
    public async Task AFailedSaveHandsOutNoTokenAndTheUsedUpRefreshTokenIsNeverSentAgain()
    {
        var store = new Store(Expired) { FailWrites = true };
        var endpoint = new Endpoint();
        var refresher = Refresher(store, endpoint);

        Assert.True(IsKind(await Failure(refresher), RefresherErrorKind.StoreFailed));
        Assert.Equal(1, endpoint.Count);

        store.FailWrites = false;
        Assert.True(IsReconnect(await Failure(refresher)));
        Assert.Equal(1, endpoint.Count);
    }

    // A token pair's descriptions never show its tokens; neither do DeviceFlow.Token's (Mac: redacted). Its record
    // members hold them by design, hidden from the debugger.
    [Fact]
    public void ATokenPairsDescriptionsNeverShowItsTokens()
    {
        var texts = new[] { Fresh.ToString(), new DeviceFlow.Token("fake-access-1", "fake-refresh-1", 600).ToString() };

        foreach (var text in texts)
        {
            var leaks = text.Contains("fake-access", StringComparison.Ordinal)
                || text.Contains("fake-refresh", StringComparison.Ordinal);
            Assert.False(leaks);
        }
    }
}
