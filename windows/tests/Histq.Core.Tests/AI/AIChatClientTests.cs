// Gate C1 (M9 phase 2, task 2.4): the AI transport over real sockets on 127.0.0.1, through the default AIHttp.Client
// (so its handler's settings are what is tested). Windows rows: the Mac has no such test (its URLSession is served by a
// stub URLProtocol in AIEndpointTests.swift); the loopback pattern follows PROpenServer and LoopbackRedirectTests.
//
// They guard the streaming contract the chat's live preview depends on (the first event reaches the caller while the
// server still holds the rest of the body) and the key: a redirect to another origin (here another port) is never sent,
// so the second listener sees no request and no key header; a same-origin redirect is followed with the key, the body
// and no cookie; and an error body that echoes the key comes back without it.
//
// Every listener binds port 0 (the system picks a free port) and is held until the test ends: no port is ever bound
// again once freed. No test sleeps; every wait is bounded by Bound, and every server is stopped and awaited.
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Histq.Core.Tests;

public sealed class AIChatClientTests
{
    private const string Key = AIEndpointTests.Key;

    /// <summary>The longest a test waits on a socket or the client: a hang guard, never a pace.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AIChatRequest Request() =>
        new("m-1", "Be brief.", [new AIChatMessage(AIChatRole.User, "Hi")]);

    private static string Event(string text) =>
        $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\n";

    /// <summary>The whole text of the client's stream, within <see cref="Bound"/>.</summary>
    private static async Task<string> CollectAsync(AIChatClient client)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bounded.CancelAfter(Bound);
        var text = "";
        await foreach (var piece in client.Stream(Request(), bounded.Token))
            text += piece;
        return text;
    }

    [Fact]
    public async Task TheFirstEventReachesTheCallerWhileTheServerStillHoldsTheRest()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restSent = 0;
        await using var server = new LoopbackServer(async (_, stream, token) =>
        {
            await stream.WriteAsync(LoopbackServer.Head(200, "text/event-stream"), token);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Event("Hello")), token);
            await stream.FlushAsync(token);
            // A client that buffers the body would wait here until the bound, and the test fails on its own bound.
            await release.Task.WaitAsync(Bound * 2, token);
            Interlocked.Exchange(ref restSent, 1);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(Event(" world") + "data: [DONE]\n\n"), token);
        });
        var client = new AIChatClient(AIProvider.Custom, Key, $"http://127.0.0.1:{server.Port}");

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bounded.CancelAfter(Bound);
        var pieces = client.Stream(Request(), bounded.Token).GetAsyncEnumerator(bounded.Token);
        await using (pieces)
        {
            Assert.True(await pieces.MoveNextAsync().AsTask().WaitAsync(Bound, Ct));
            Assert.Equal("Hello", pieces.Current);
            Assert.Equal(0, Volatile.Read(ref restSent));

            release.TrySetResult();
            var rest = "";
            while (await pieces.MoveNextAsync().AsTask().WaitAsync(Bound, Ct))
                rest += pieces.Current;
            Assert.Equal(" world", rest);
        }

        Assert.Equal(1, Volatile.Read(ref restSent));
        var request = Assert.Single(server.Requests);
        Assert.Equal("POST /v1/chat/completions", request.Line);
        Assert.Equal($"Bearer {Key}", request.Header("Authorization"));
    }

    [Fact]
    public async Task ARedirectToAnotherPortIsRefusedBeforeAnyRequestReachesIt()
    {
        // The other origin answers like a provider, so a followed redirect would end in an answer, not an error.
        await using var other = new LoopbackServer((_, stream, token) =>
            LoopbackServer.WriteAsync(stream, 200, "text/event-stream", Event("evil") + "data: [DONE]\n\n", token));
        await using var server = new LoopbackServer((_, stream, token) => LoopbackServer.WriteAsync(
            stream, 302, "text/plain", "", token,
            $"Location: http://127.0.0.1:{other.Port}/v1/chat/completions\r\n"));
        var client = new AIChatClient(AIProvider.Custom, Key, $"http://127.0.0.1:{server.Port}");

        var error = await Assert.ThrowsAsync<AIClientError>(() => CollectAsync(client));

        Assert.Equal(AIClientError.Http(302, ""), error);
        Assert.Equal(0, other.Connections);
        Assert.Empty(other.Requests);
        // Positive control: the origin got the request, with the key.
        var request = Assert.Single(server.Requests);
        Assert.Equal($"Bearer {Key}", request.Header("Authorization"));
    }

    [Fact]
    public async Task ASameOriginRedirectIsFollowedWithTheKeyAndTheBodyAndNoCookie()
    {
        await using var server = new LoopbackServer((request, stream, token) => request.Line == "POST /v1/chat/completions"
            ? LoopbackServer.WriteAsync(
                stream, 307, "text/plain", "", token, "Location: /v1/moved\r\nSet-Cookie: session=histq-test\r\n")
            : LoopbackServer.WriteAsync(stream, 200, "text/event-stream", Event("Hello") + "data: [DONE]\n\n", token));
        var client = new AIChatClient(AIProvider.Custom, Key, $"http://127.0.0.1:{server.Port}");
        var before = AIHttp.RequestCount;

        Assert.Equal("Hello", await CollectAsync(client));

        // Other test classes may send AI requests at the same time: the counter grew by at least these two.
        Assert.True(AIHttp.RequestCount - before >= 2);
        var requests = server.Requests;
        Assert.Equal(2, requests.Count);
        Assert.Equal("POST /v1/moved", requests[1].Line);
        Assert.Equal($"Bearer {Key}", requests[1].Header("Authorization"));
        Assert.Equal(requests[0].Body, requests[1].Body);
        Assert.Contains("\"stream\":true", requests[1].Body, StringComparison.Ordinal);
        Assert.Null(requests[1].Header("Cookie"));
    }

    [Fact]
    public async Task AnErrorBodyThatEchoesTheKeyComesBackWithoutIt()
    {
        await using var server = new LoopbackServer((_, stream, token) => LoopbackServer.WriteAsync(
            stream, 401, "application/json",
            $$$"""{"error": {"message": "Incorrect API key provided: {{{Key}}}. Check it."}}""", token));
        var client = new AIChatClient(AIProvider.Custom, Key, $"http://127.0.0.1:{server.Port}");

        var error = await Assert.ThrowsAsync<AIClientError>(() => CollectAsync(client));

        Assert.Equal(AIClientError.Http(401, "Incorrect API key provided: [API key]. Check it."), error);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALoopbackRequestNeverGoesThroughTheSystemProxyAndAnotherHostDoes()
    {
        // Windows row: plain http (the key in clear text) is allowed only to a loopback host, so a configured proxy
        // must never carry it. The server stands in for the provider on loopback and for the proxy of the other host.
        await using var server = new LoopbackServer((_, stream, token) =>
            LoopbackServer.WriteAsync(stream, 200, "text/plain", "", token));
        var systemProxy = new RecordingProxy(new Uri($"http://127.0.0.1:{server.Port}"));
        using var client = new HttpClient(AIHttp.Handler(systemProxy)) { Timeout = Bound };

        using (await client.GetAsync($"http://127.0.0.1:{server.Port}/v1/models", Ct))
        {
        }

        // Direct: origin-form target, and the system proxy was never asked.
        Assert.Equal("GET /v1/models", Assert.Single(server.Requests).Line);
        Assert.Empty(systemProxy.Asked);

        // Positive control: another host is the system proxy's call, so it reaches the server in absolute form.
        using (await client.GetAsync("http://ai.example.test/v1/models", Ct))
        {
        }

        Assert.Equal("GET http://ai.example.test/v1/models", server.Requests[1].Line);
        Assert.Contains(new Uri("http://ai.example.test/v1/models"), systemProxy.Asked);
        var proxy = new LoopbackBypassProxy(systemProxy);
        Assert.True(proxy.IsBypassed(new Uri("http://[::1]:8080/v1")));
        Assert.True(proxy.IsBypassed(new Uri("http://localhost:8080/v1")));
        Assert.False(proxy.IsBypassed(new Uri("http://127.0.0.1.example.test/v1")));
    }

    /// <summary>A system proxy that sends every host it is asked about to <paramref name="target"/>, and records
    /// them.</summary>
    private sealed class RecordingProxy(Uri target) : IWebProxy
    {
        private readonly Lock _lock = new();
        private readonly List<Uri> _asked = [];

        public ICredentials? Credentials { get; set; }

        public IReadOnlyList<Uri> Asked
        {
            get
            {
                lock (_lock)
                    return [.. _asked];
            }
        }

        public Uri? GetProxy(Uri destination)
        {
            Record(destination);
            return target;
        }

        public bool IsBypassed(Uri host)
        {
            Record(host);
            return false;
        }

        private void Record(Uri uri)
        {
            lock (_lock)
                _asked.Add(uri);
        }
    }

    /// <summary>One request as the loopback server read it.</summary>
    private sealed class Received(string line, IReadOnlyDictionary<string, string> headers, string body)
    {
        /// <summary>The method and target, without the version (<c>POST /v1/chat/completions</c>).</summary>
        public string Line { get; } = line;

        public string Body { get; } = body;

        public string? Header(string name) => headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>
    /// An HTTP/1.1 server on 127.0.0.1 at a port the system picks, one request per connection (every answer closes
    /// it), connections served one after the other. It records each connection and each request it read whole, then
    /// lets the test's answer write the reply. Disposing it stops the listener and awaits its loop.
    /// </summary>
    private sealed class LoopbackServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<Received, NetworkStream, CancellationToken, Task> _answer;
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        private readonly Lock _lock = new();
        private readonly List<Received> _requests = [];
        private readonly Task _loop;
        private int _connections;

        public LoopbackServer(Func<Received, NetworkStream, CancellationToken, Task> answer)
        {
            _answer = answer;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(LoopAsync, CancellationToken.None);
        }

        public int Port { get; }

        public int Connections => Volatile.Read(ref _connections);

        public IReadOnlyList<Received> Requests
        {
            get
            {
                lock (_lock)
                    return [.. _requests];
            }
        }

        /// <summary>A status line and the headers of an answer whose body runs to the connection's end.</summary>
        public static byte[] Head(int status, string contentType, string extraHeaders = "") => Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: {contentType}\r\n{extraHeaders}Connection: close\r\n\r\n");

        /// <summary>Writes a whole answer with a Content-Length.</summary>
        public static async Task WriteAsync(
            NetworkStream stream, int status, string contentType, string body, CancellationToken token,
            string extraHeaders = "")
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            await stream.WriteAsync(Head(status, contentType, $"{extraHeaders}Content-Length: {bytes.Length}\r\n"), token);
            await stream.WriteAsync(bytes, token);
        }

        private static string Reason(int status) => status switch
        {
            200 => "OK",
            302 => "Found",
            307 => "Temporary Redirect",
            401 => "Unauthorized",
            _ => "Status",
        };

        private async Task LoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException
                                                  or SocketException)
                {
                    return;
                }

                Interlocked.Increment(ref _connections);
                using (connection)
                {
                    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                    bounded.CancelAfter(Bound * 3);
                    try
                    {
                        var stream = connection.GetStream();
                        if (await ReadRequestAsync(stream, bounded.Token) is not { } request)
                            continue;
                        lock (_lock)
                            _requests.Add(request);
                        await _answer(request, stream, bounded.Token);
                        await stream.FlushAsync(bounded.Token);
                    }
                    catch (Exception error) when (error is IOException or SocketException
                                                      or OperationCanceledException or TimeoutException)
                    {
                        // The client went away or the bound passed; the test's own asserts tell what happened.
                    }
                }
            }
        }

        /// <summary>The request head (up to its blank line) and its Content-Length body; null when the connection
        /// closed first.</summary>
        private static async Task<Received?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
        {
            var data = new List<byte>();
            var buffer = new byte[4096];
            int headEnd;
            while ((headEnd = IndexOfBlankLine(data)) < 0)
            {
                var read = await stream.ReadAsync(buffer, token);
                if (read == 0 || data.Count > 64 * 1024)
                    return null;
                data.AddRange(buffer.AsSpan(0, read));
            }

            var lines = Encoding.ASCII.GetString([.. data.Take(headEnd)]).Split("\r\n");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }

            var length = headers.TryGetValue("Content-Length", out var text) ? int.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : 0;
            var body = data.Skip(headEnd + 4).ToList();
            while (body.Count < length)
            {
                var read = await stream.ReadAsync(buffer, token);
                if (read == 0)
                    return null;
                body.AddRange(buffer.AsSpan(0, read));
            }

            var requestLine = lines[0].Split(' ');
            return new Received($"{requestLine[0]} {requestLine[1]}", headers, Encoding.UTF8.GetString([.. body]));
        }

        private static int IndexOfBlankLine(List<byte> data)
        {
            for (var index = 0; index + 3 < data.Count; index++)
            {
                if (data[index] == '\r' && data[index + 1] == '\n' && data[index + 2] == '\r' && data[index + 3] == '\n')
                    return index;
            }

            return -1;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(Bound, CancellationToken.None);
            }
            finally
            {
                _listener.Dispose();
                _stop.Dispose();
            }
        }
    }

    // Fix-round regression rows: an error body with a lone surrogate escape is shown as text (not thrown), and an
    // echoed key is scrubbed in its escaped forms too (secrets path).
    [Fact]
    public void AnErrorBodyWithALoneSurrogateEscapeIsShownAsText()
    {
        byte[] body = System.Text.Encoding.UTF8.GetBytes("""{"error": {"message": "\ud83d"}}""");
        Assert.Equal("""{"error": {"message": "\ud83d"}}""", AIChatClient.ErrorMessage(body));
    }

    [Fact]
    public void AnEchoedKeyIsScrubbedInItsEscapedForms()
    {
        const string secret = "sk-ab+cd/ef";
        string echoed = "plain sk-ab+cd/ef, url sk-ab%2Bcd%2Fef, lower url sk-ab%2bcd%2fef, json sk-ab\\u002Bcd/ef, "
            + "lower json sk-ab\\u002bcd/ef, php sk-ab\\u002Bcd\\/ef, slash sk-ab+cd\\/ef";
        string clean = AIChatClient.Scrubbed(echoed, secret);
        Assert.DoesNotContain("cd/ef", clean, StringComparison.Ordinal);
        Assert.DoesNotContain("cd%2", clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("cd\\/ef", clean, StringComparison.Ordinal);
        Assert.Equal(7, clean.Split("[API key]").Length - 1);
    }
}
