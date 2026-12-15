// Security tests of the loopback listener an OAuth code flow sign-in waits on, over real sockets on 127.0.0.1: the
// system picks every port (port 0, read from the `listening` callback), except the busy-port row, which holds a port of
// its own. They guard that it listens on loopback only, that a request that is not this sign-in's callback gets a 404
// and the wait goes on, the time limit, that the port is free again once the wait ends, a port in use, and an
// oversized request head. No test sleeps: the bind retry's wait is injected, the time limit short, and every wait on
// the listener is bounded. The one exception is BindAgainAsync off Windows (see there).
//
// Windows rows: the Mac has no test of LoopbackRedirect.swift at 76522de (it lives in the app target), so these come
// from the plan (phase 5, task 5.5).
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Histq.Core.Tests;

public sealed class LoopbackRedirectTests
{
    /// <summary>The longest a test waits on the listener or a socket: a hang guard, never a pace.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A sign-in on <c>http://127.0.0.1:0/callback</c>: the listener binds a port the system picks.</summary>
    private static OAuthCodeFlow Flow() => new(
        new Uri("https://login.example.test/authorize"), new Uri("https://login.example.test/token"), "client",
        new Uri("http://127.0.0.1:0/callback"));

    /// <summary>The attempt's <c>state</c> (base64url: no escaping needed in a target).</summary>
    private static string State(OAuthCodeFlow.Attempt attempt) => attempt.State;

    /// <summary>A wait on <paramref name="flow"/> started, with the port it listens on.</summary>
    private static async Task<(Task<string> Wait, ushort Port)> StartAsync(
        OAuthCodeFlow flow, OAuthCodeFlow.Attempt attempt, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var listening = new TaskCompletionSource<ushort>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = LoopbackRedirect.CallbackAsync(
            flow, attempt, listening: port => listening.TrySetResult(port), timeout: timeout,
            cancellationToken: cancellationToken);
        // A wait that fails before it listens (a port it may not bind) throws its own error, not a timeout.
        if (await Task.WhenAny(listening.Task, wait).WaitAsync(Bound, Ct) == wait)
            await wait;
        return (wait, await listening.Task);
    }

    /// <summary>
    /// Binds <c>127.0.0.1:<paramref name="port"/></c> again once a wait has returned, proving it freed the port. On
    /// Windows the first bind must succeed. Elsewhere (the Mac test host) a bind refused with AddressAlreadyInUse is
    /// tried again every 50 ms for up to <see cref="Bound"/>: there, run beside test classes that spawn git, the
    /// immediate rebind is sometimes refused (suspected: a git child forked by another test class briefly holds a copy
    /// of the listener's descriptor). The app runs only on Windows, which keeps the strict check.
    /// </summary>
    private static async Task<TcpListener> BindAgainAsync(ushort port, bool exclusive = false)
    {
        var deadline = DateTime.UtcNow + Bound;
        while (true)
        {
            var again = new TcpListener(IPAddress.Loopback, port);
            try
            {
                if (exclusive)
                    again.Server.ExclusiveAddressUse = true;
                again.Start();
                return again;
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse
                                                && !OperatingSystem.IsWindows() && DateTime.UtcNow < deadline)
            {
                again.Dispose();
                await Task.Delay(50, Ct);
            }
            catch
            {
                again.Dispose();
                throw;
            }
        }
    }

    /// <summary>Sends <paramref name="head"/> to <c>127.0.0.1:<paramref name="port"/></c> and reads the answer to its
    /// end; null when the listener closed the connection without a reply (an IOException or a reset counts as
    /// closed).</summary>
    private static async Task<string?> SendAsync(ushort port, string head)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bounded.CancelAfter(Bound);
        await client.ConnectAsync(IPAddress.Loopback, port, bounded.Token);
        var stream = client.GetStream();
        var reply = new MemoryStream();
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head), bounded.Token);
            await stream.CopyToAsync(reply, bounded.Token);
        }
        catch (Exception error) when (error is IOException or SocketException)
        {
        }

        return reply.Length == 0 ? null : Encoding.UTF8.GetString(reply.ToArray());
    }

    private static Task<string?> GetAsync(ushort port, string target) =>
        SendAsync(port, $"GET {target} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n");

    /// <summary>Ends a wait a test left running and awaits it, so its port is free before the next test.</summary>
    private static async Task StopAsync(CancellationTokenSource cancel, Task wait)
    {
        await cancel.CancelAsync();
        try
        {
            await wait.WaitAsync(Bound, CancellationToken.None);
        }
        catch (Exception error) when (error is OperationCanceledException or LoopbackRedirectFailure)
        {
        }
    }

    /// <summary>An IPv4 address of this machine that is not loopback, on an interface that is up; null when it has
    /// none.</summary>
    private static IPAddress? NonLoopbackAddress() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(network => network.OperationalStatus == OperationalStatus.Up
                && network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(network => network.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)
                && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal));

    // The listener binds 127.0.0.1 at the port it reports, and this sign-in's callback there gets the closing page and
    // ends the wait with its target.
    [Fact]
    public async Task TheCallbackOnLoopbackGetsTheClosingPageAndEndsTheWait()
    {
        var flow = Flow();
        var attempt = flow.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, attempt, cancel.Token);
        try
        {
            Assert.NotEqual(0, port);
            var target = $"/callback?code=abc123&state={State(attempt)}";

            var reply = await GetAsync(port, target);

            Assert.StartsWith("HTTP/1.1 200 OK\r\n", reply, StringComparison.Ordinal);
            Assert.Contains("You can close this tab", reply, StringComparison.Ordinal);
            Assert.Equal(target, await wait.WaitAsync(Bound, Ct));
            Assert.Equal("abc123", flow.CodeFromCallback(target, attempt));
        }
        finally
        {
            await StopAsync(cancel, wait);
        }
    }

    // Loopback only: while the listener waits, a connection to this machine's non-loopback address at its port fails
    // or is refused. A connect still pending after 2 s counts as failed: a Mac firewall in stealth mode drops it
    // instead of refusing it. (No control listener on that address proves it reachable, as listening there could
    // bring up a firewall prompt.)
    [Fact]
    public async Task TheListenerIsNotReachableOnANonLoopbackAddress()
    {
        var address = NonLoopbackAddress();
        Assert.SkipWhen(address is null, "This machine has no non-loopback IPv4 address that is up.");
        var flow = Flow();
        var attempt = flow.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, attempt, cancel.Token);
        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(2));
            var connected = false;
            try
            {
                await client.ConnectAsync(address!, port, bounded.Token);
                connected = true;
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException)
            {
            }

            Assert.False(connected, $"connected to {address}:{port}");
            Assert.False(wait.IsCompleted);
        }
        finally
        {
            await StopAsync(cancel, wait);
        }
    }

    // A request that is not this sign-in's callback (a wrong state, another path, another method) gets a 404 and the
    // wait goes on; the right callback then ends it.
    [Fact]
    public async Task AWrongStateGetsA404AndTheWaitGoesOn()
    {
        var flow = Flow();
        var attempt = flow.Start();
        var other = flow.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, attempt, cancel.Token);
        try
        {
            foreach (var head in new[]
                     {
                         $"GET /callback?code=abc123&state={State(other)} HTTP/1.1\r\n\r\n",
                         "GET /favicon.ico HTTP/1.1\r\n\r\n",
                         $"POST /callback?code=abc123&state={State(attempt)} HTTP/1.1\r\nContent-Length: 0\r\n\r\n",
                     })
            {
                var reply = await SendAsync(port, head);
                Assert.StartsWith("HTTP/1.1 404 Not Found\r\n", reply, StringComparison.Ordinal);
                Assert.False(wait.IsCompleted);
            }

            var target = $"/callback?code=abc123&state={State(attempt)}";
            Assert.StartsWith("HTTP/1.1 200 OK\r\n", await GetAsync(port, target), StringComparison.Ordinal);
            Assert.Equal(target, await wait.WaitAsync(Bound, Ct));
        }
        finally
        {
            await StopAsync(cancel, wait);
        }
    }

    // No callback within the time limit ends the wait with TimedOut, and frees the port.
    [Fact]
    public async Task NoCallbackWithinTheTimeLimitIsTimedOut()
    {
        var flow = Flow();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, flow.Start(), cancel.Token, TimeSpan.FromMilliseconds(100));

        var error = await Assert.ThrowsAsync<LoopbackRedirectFailure>(() => wait.WaitAsync(Bound, Ct));

        Assert.Equal(LoopbackRedirectFailure.TimedOut(), error);
        using var again = await BindAgainAsync(port);
    }

    // Cancelling the wait ends it with OperationCanceledException and releases the port: it can be bound again.
    [Fact]
    public async Task CancellingTheWaitReleasesThePort()
    {
        var flow = Flow();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, flow.Start(), cancel.Token);

        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Bound, Ct));
        using var again = await BindAgainAsync(port, exclusive: true);
    }

    // A port another app holds is tried again each second for a minute (the injected sleep returns at once), telling
    // the caller each time, then the wait ends with PortInUse and never listens.
    [Fact]
    public async Task ABusyPortIsTriedForAMinuteThenIsPortInUse()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var port = (ushort)((IPEndPoint)holder.LocalEndpoint).Port;
        var busy = 0;
        var listened = false;
        var sleeps = new List<TimeSpan>();

        var error = await Assert.ThrowsAsync<LoopbackRedirectFailure>(() => LoopbackRedirect.CallbackAsync(
            port, "/callback", _ => true, portBusy: () => busy++, listening: _ => listened = true,
            sleep: (delay, _) =>
            {
                sleeps.Add(delay);
                return Task.CompletedTask;
            },
            cancellationToken: Ct).WaitAsync(Bound, Ct));

        Assert.Equal(LoopbackRedirectFailure.PortInUse(port), error);
        Assert.Equal(60, busy);
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(1), 60), sleeps);
        Assert.False(listened);
    }

    // A request head without its blank line within 16 KB is closed without a reply, and the wait goes on.
    [Fact]
    public async Task AnOversizedHeadIsClosedWithoutAReply()
    {
        var flow = Flow();
        var attempt = flow.Start();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var (wait, port) = await StartAsync(flow, attempt, cancel.Token);
        try
        {
            var target = $"/callback?code=abc123&state={State(attempt)}";
            var oversized = $"GET {target} HTTP/1.1\r\nX-Padding: {new string('a', 17 * 1024)}\r\n";

            Assert.Null(await SendAsync(port, oversized));
            Assert.False(wait.IsCompleted);

            Assert.StartsWith("HTTP/1.1 200 OK\r\n", await GetAsync(port, target), StringComparison.Ordinal);
            Assert.Equal(target, await wait.WaitAsync(Bound, Ct));
        }
        finally
        {
            await StopAsync(cancel, wait);
        }
    }
}
