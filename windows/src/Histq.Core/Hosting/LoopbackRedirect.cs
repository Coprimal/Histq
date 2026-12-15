// The loopback end of an OAuth authorization code sign-in (RFC 8252 section 7.3): listens on 127.0.0.1 only (never on
// every interface) at the redirect URI's port and returns the request target (`/callback?code=…&state=…`) of the first
// GET of the redirect path that the caller accepts (it carries this sign-in's `state`). That request gets a short "You
// can close this tab" page; any other request (a favicon, another path or method, a wrong `state`) gets a 404 and the
// wait goes on. It stops after that callback, after 5 minutes, or when the wait is cancelled (Cancel, the Settings
// window closing), and the port is free again when it returns. The request target holds the code and is never logged.
// The port is never shared (no address reuse): after a sign-in that ended, the system holds it for up to a minute
// (TIME_WAIT), so a bind that finds it in use is tried again for that long before the port counts as another app's.
//
// Ported from LoopbackRedirect.swift at 76522de. Differences from the Swift enum:
// - Histq.Core has no UI, so it opens no browser: the caller opens the authorize URL in `listening`, which gets the
//   bound port (the port given, or the system's pick for 0).
// - A TcpListener instead of NWListener, with ExclusiveAddressUse (SO_EXCLUSIVEADDRUSE on Windows, so no other socket
//   can bind the port while Histq listens on it).
// - The wait between binds is an injected delay (as DeviceFlow's), and the time slept counts against the minute a busy
//   port is tried, so tests never wait; the time limit is exact (the Mac's rounds down to whole seconds).
// - An overload takes an OAuthCodeFlow and its Attempt, and accepts a target as the Mac's Integrations settings do: any
//   CodeFromCallback answer but InvalidCallback (an error with the right `state` ends the wait too).
// - The request head is read into one 16 KB buffer: a head without its blank line within 16 KB is closed unanswered.
// - An `accepts` that throws ends the wait with its error (the Mac's closure cannot throw).
// - "this PC" for "this Mac", and Segoe UI for -apple-system on the closing page.
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Histq.Core;

/// <summary>The cases of <see cref="LoopbackRedirectFailure"/>, as the Mac enum's.</summary>
public enum LoopbackRedirectFailureKind
{
    /// <summary>Another app listens on the port.</summary>
    PortInUse,

    /// <summary>No callback within the time limit.</summary>
    TimedOut,

    /// <summary>The listener failed (the socket error's text, which never holds a request).</summary>
    ListenerFailed,
}

/// <summary>A loopback wait that ended without a callback. Equal when the kind, port and detail are equal.</summary>
public sealed class LoopbackRedirectFailure : Exception, IEquatable<LoopbackRedirectFailure>
{
    private LoopbackRedirectFailure(LoopbackRedirectFailureKind kind, ushort port = 0, string? detail = null)
        : base(Describe(kind, port, detail))
    {
        Kind = kind;
        Port = port;
        Detail = detail;
    }

    public LoopbackRedirectFailureKind Kind { get; }

    /// <summary>The port of <see cref="LoopbackRedirectFailureKind.PortInUse"/>, else 0.</summary>
    public ushort Port { get; }

    /// <summary>The socket error's text of <see cref="LoopbackRedirectFailureKind.ListenerFailed"/>, else
    /// null.</summary>
    public string? Detail { get; }

    public static LoopbackRedirectFailure PortInUse(ushort port) => new(LoopbackRedirectFailureKind.PortInUse, port);

    public static LoopbackRedirectFailure TimedOut() => new(LoopbackRedirectFailureKind.TimedOut);

    public static LoopbackRedirectFailure ListenerFailed(string detail) =>
        new(LoopbackRedirectFailureKind.ListenerFailed, detail: detail);

    public bool Equals(LoopbackRedirectFailure? other) =>
        other is not null && Kind == other.Kind && Port == other.Port
        && string.Equals(Detail, other.Detail, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as LoopbackRedirectFailure);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Port, Detail is null ? 0 : StringComparer.Ordinal.GetHashCode(Detail));

    private static string Describe(LoopbackRedirectFailureKind kind, ushort port, string? detail) => kind switch
    {
        LoopbackRedirectFailureKind.PortInUse =>
            $"Port {port} on this PC is used by another app, so the browser cannot return to Histq. Quit that "
            + "app and try again, or connect with a token.",
        LoopbackRedirectFailureKind.TimedOut =>
            "The sign-in was not approved in the browser within 5 minutes. Start again.",
        _ => $"Histq could not wait for the browser: {detail}",
    };
}

/// <summary>The loopback listener an OAuth code flow sign-in waits on for the browser's callback.</summary>
public static class LoopbackRedirect
{
    /// <summary>How long a callback is waited for once listening.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(300);

    /// <summary>How long a port in use is tried again: longer than the system holds a closed connection's port
    /// (TIME_WAIT).</summary>
    internal static readonly TimeSpan PortRelease = TimeSpan.FromSeconds(60);

    /// <summary>The wait between two binds of a port in use.</summary>
    internal static readonly TimeSpan BindRetry = TimeSpan.FromSeconds(1);

    /// <summary>The longest request head read.</summary>
    private const int MaxHead = 16_384;

    private static readonly byte[] Page = Response(
        "200 OK", "<!doctype html><html><head><meta charset=\"utf-8\"><title>Histq</title></head>"
        + "<body style=\"font: 15px 'Segoe UI', sans-serif; margin: 3em; color-scheme: light dark\">"
        + "<p>You can close this tab and return to Histq.</p></body></html>");

    private static readonly byte[] NotFound = Response("404 Not Found", "Not found");

    /// <summary>
    /// Waits on <paramref name="flow"/>'s redirect URI port and callback path for the callback of
    /// <paramref name="attempt"/>: a target whose <see cref="OAuthCodeFlow.CodeFromCallback"/> answer is not
    /// <see cref="CodeFlowErrorKind.InvalidCallback"/> (a code, or an OAuth error with this attempt's <c>state</c>).
    /// Returns that target, for <see cref="OAuthCodeFlow.CodeFromCallback"/>. See the other overload for the rest.
    /// </summary>
    public static Task<string> CallbackAsync(
        OAuthCodeFlow flow, OAuthCodeFlow.Attempt attempt, Action? portBusy = null, Action<ushort>? listening = null,
        TimeSpan? timeout = null, Func<TimeSpan, CancellationToken, Task>? sleep = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentNullException.ThrowIfNull(attempt);
        return CallbackAsync(
            (ushort)flow.RedirectUri.Port, flow.CallbackPath, target => Accepts(flow, attempt, target), portBusy,
            listening, timeout, sleep, cancellationToken);
    }

    /// <summary>
    /// Listens on <c>127.0.0.1:<paramref name="port"/></c> (0: a port the system picks) and returns the request target
    /// of the first GET whose path is <paramref name="path"/> and that <paramref name="accepts"/> takes.
    /// <paramref name="portBusy"/> runs when a bind finds the port in use (it is tried again each second for a
    /// minute), <paramref name="listening"/> with the bound port once listening (the caller opens the browser then):
    /// both on the calling thread or a thread-pool thread, so the caller marshals to the UI.
    /// <paramref name="accepts"/> can run for several connections at once. <paramref name="timeout"/> (default
    /// <see cref="DefaultTimeout"/>) counts from listening; <paramref name="sleep"/> is the wait between binds
    /// (default <see cref="Task.Delay(TimeSpan, CancellationToken)"/>). Throws <see cref="LoopbackRedirectFailure"/>,
    /// or <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled. The port is
    /// released when it returns.
    /// </summary>
    public static async Task<string> CallbackAsync(
        ushort port, string path, Func<string, bool> accepts, Action? portBusy = null, Action<ushort>? listening = null,
        TimeSpan? timeout = null, Func<TimeSpan, CancellationToken, Task>? sleep = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(accepts);
        sleep ??= (delay, token) => Task.Delay(delay, token);
        var slept = TimeSpan.Zero;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TcpListener listener;
            try
            {
                listener = Listen(port);
            }
            catch (LoopbackRedirectFailure failure)
                when (failure.Kind == LoopbackRedirectFailureKind.PortInUse && slept < PortRelease)
            {
                // Most likely the last sign-in's port, still in TIME_WAIT: the browser opens once it is free.
                portBusy?.Invoke();
                await sleep(BindRetry, cancellationToken).ConfigureAwait(false);
                slept += BindRetry;
                continue;
            }

            using (listener)
            {
                var wait = new Wait(path, accepts);
                return await wait.RunAsync(
                    listener, listening, timeout ?? DefaultTimeout, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The Mac Integrations settings' rule: any answer but a request that is not this sign-in's.</summary>
    private static bool Accepts(OAuthCodeFlow flow, OAuthCodeFlow.Attempt attempt, string target)
    {
        try
        {
            _ = flow.CodeFromCallback(target, attempt);
            return true;
        }
        catch (CodeFlowError error) when (error.Kind == CodeFlowErrorKind.InvalidCallback)
        {
            return false;
        }
        catch (CodeFlowError)
        {
            return true;
        }
    }

    /// <summary>A started listener on <c>127.0.0.1:<paramref name="port"/></c>, never sharing the port.</summary>
    private static TcpListener Listen(ushort port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.Server.ExclusiveAddressUse = true;
            listener.Start();
            return listener;
        }
        catch (SocketException error)
        {
            listener.Dispose();
            throw error.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? LoopbackRedirectFailure.PortInUse(port)
                : LoopbackRedirectFailure.ListenerFailed(error.Message);
        }
    }

    private static byte[] Response(string status, string body) => Encoding.UTF8.GetBytes(
        $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\n"
        + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
        + $"Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{body}");

    /// <summary>One wait on a started listener: each connection is served on its own, so an idle one (a browser's
    /// preconnect) never holds up the callback.</summary>
    private sealed class Wait(string path, Func<string, bool> accepts)
    {
        private readonly TaskCompletionSource<string> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly HashSet<Socket> _connections = [];

        /// <summary>1 once a connection has the outcome (the callback, or <c>accepts</c> throwing): no later request is
        /// the callback.</summary>
        private int _decided;

        public async Task<string> RunAsync(
            TcpListener listener, Action<ushort>? listening, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task<Socket>? accept = null;
            try
            {
                listening?.Invoke((ushort)((IPEndPoint)listener.LocalEndpoint).Port);
                stop.CancelAfter(timeout);
                while (true)
                {
                    accept = listener.AcceptSocketAsync(stop.Token).AsTask();
                    await Task.WhenAny(accept, _result.Task).ConfigureAwait(false);
                    if (_result.Task.IsCompleted)
                        return await _result.Task.ConfigureAwait(false);
                    Socket socket;
                    try
                    {
                        socket = await accept.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // A connection that has the outcome finishes its page before completing the result.
                        if (Volatile.Read(ref _decided) != 0)
                            return await _result.Task.ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        throw LoopbackRedirectFailure.TimedOut();
                    }
                    catch (SocketException error)
                    {
                        throw LoopbackRedirectFailure.ListenerFailed(error.Message);
                    }

                    lock (_connections)
                        _connections.Add(socket);
                    _ = ServeAsync(socket, stop.Token);
                }
            }
            finally
            {
                // Stops listening and drops every connection, so the port is free once the wait returns.
                await stop.CancelAsync().ConfigureAwait(false);
                listener.Stop();
                // A connection accepted as the wait ended, never served; an accept the stop cancelled or failed is
                // observed here, so its exception never reaches TaskScheduler.UnobservedTaskException.
                _ = accept?.ContinueWith(
                    task =>
                    {
                        if (task.IsCompletedSuccessfully)
                            task.Result.Dispose();
                        else
                            _ = task.Exception;
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                lock (_connections)
                {
                    foreach (var connection in _connections)
                        connection.Dispose();
                    _connections.Clear();
                }
            }
        }

        /// <summary>Reads the request head and answers it: the callback gets the closing page, then ends the wait;
        /// anything else gets a 404; a head that ends early or runs past 16 KB is closed unanswered.</summary>
        private async Task ServeAsync(Socket socket, CancellationToken stop)
        {
            string? callback = null;
            try
            {
                if (await ReadRequestLineAsync(socket, stop).ConfigureAwait(false) is not { } line)
                    return;
                if (Target(line) is { } target && Volatile.Read(ref _decided) == 0 && accepts(target)
                    && Interlocked.CompareExchange(ref _decided, 1, 0) == 0)
                {
                    callback = target;
                }

                var reply = callback is null ? NotFound : Page;
                await socket.SendAsync(reply, SocketFlags.None, stop).ConfigureAwait(false);
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception error) when (error is SocketException or IOException or OperationCanceledException
                                              or ObjectDisposedException)
            {
                // The browser went away, or the wait ended: nothing more to answer.
            }
            catch (Exception error)
            {
                // `accepts` threw: the wait ends with its error.
                if (Interlocked.CompareExchange(ref _decided, 1, 0) == 0)
                    _result.TrySetException(error);
            }
            finally
            {
                lock (_connections)
                    _connections.Remove(socket);
                socket.Dispose();
                // A callback whose page could not be sent still ends the wait.
                if (callback is not null)
                    _result.TrySetResult(callback);
            }
        }

        /// <summary>The request target of a GET of <c>path</c> (with any query), else null.</summary>
        private string? Target(string requestLine)
        {
            var parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith('/'))
                return null;
            return string.Equals(parts[1].Split('?', 2)[0], path, StringComparison.Ordinal) ? parts[1] : null;
        }

        /// <summary>The request line (before the first CR) of a head that ends with its blank line within
        /// <see cref="MaxHead"/> bytes; null when the connection ends first or the head is longer.</summary>
        private static async Task<string?> ReadRequestLineAsync(Socket socket, CancellationToken stop)
        {
            var head = new byte[MaxHead];
            var count = 0;
            while (count < MaxHead)
            {
                var read = await socket.ReceiveAsync(head.AsMemory(count), SocketFlags.None, stop)
                    .ConfigureAwait(false);
                if (read == 0)
                    return null;
                count += read;
                if (head.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0)
                    return Encoding.UTF8.GetString(head, 0, head.AsSpan(0, count).IndexOf((byte)'\r'));
            }

            return null;
        }
    }
}
