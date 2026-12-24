// StubHandler of windows/tests/Histq.Core.Tests/Hosting/StubHandler.cs, which a program cannot reference: an
// HttpMessageHandler that answers every request of its own HttpClient from a route, records each request (body included)
// and never reaches the network. Without its ETags, held waves and clock, and with one addition: a body that never ends,
// and what became of it.
using System.Net;
using System.Text;

namespace CoreSpike;

/// <summary>What <see cref="StubHandler"/> answers to one request.</summary>
internal sealed class StubReply
{
    public int Status { get; init; } = 200;

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public byte[] Body { get; init; } = [];

    /// <summary>Instead of <see cref="Body"/>: the pieces of a body, one every 5 ms, until the client closes it.</summary>
    public Func<int, byte[]>? Endless { get; init; }

    public static StubReply Json(string body, int status = 200, IReadOnlyDictionary<string, string>? headers = null) =>
        new() { Status = status, Body = Encoding.UTF8.GetBytes(body), Headers = headers ?? new Dictionary<string, string>() };
}

/// <summary>One request as it reached <see cref="StubHandler"/>, copied on arrival. A header's values are joined by
/// <c>", "</c>, names are compared case-insensitively.</summary>
internal sealed record StubRequest(string Method, string Url, IReadOnlyDictionary<string, string> Headers, byte[]? Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<StubRequest, StubReply> _route;
    private readonly Lock _lock = new();
    private readonly List<StubRequest> _requests = [];
    private int _running;
    private int _stopped;
    private int _pieces;

    public StubHandler(Func<StubRequest, StubReply> route)
    {
        _route = route;
        Client = new HttpClient(this, disposeHandler: false);
    }

    /// <summary>A client whose every request this stub answers.</summary>
    public HttpClient Client { get; }

    public IReadOnlyList<StubRequest> Requests
    {
        get
        {
            lock (_lock)
                return [.. _requests];
        }
    }

    /// <summary>Requests without an answer yet, and endless bodies that the client did not close.</summary>
    public int Running => Volatile.Read(ref _running);

    /// <summary>Endless bodies the client closed.</summary>
    public int Stopped => Volatile.Read(ref _stopped);

    /// <summary>Pieces of endless bodies sent so far.</summary>
    public int Pieces => Volatile.Read(ref _pieces);

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _running);
        var isEndless = false;
        try
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers.NonValidated)
                headers[header.Key] = string.Join(", ", header.Value);
            if (request.Content is not null)
            {
                foreach (var header in request.Content.Headers.NonValidated)
                    headers[header.Key] = string.Join(", ", header.Value);
            }

            var recorded = new StubRequest(request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body);
            lock (_lock)
                _requests.Add(recorded);

            var reply = _route(recorded);
            var response = new HttpResponseMessage((HttpStatusCode)reply.Status)
            {
                Content = reply.Endless is null
                    ? new ByteArrayContent(reply.Body)
                    : new StreamContent(new EndlessBody(this, reply.Endless)),
                RequestMessage = request,
            };
            isEndless = reply.Endless is not null;
            foreach (var (name, value) in reply.Headers)
            {
                if (!response.Headers.TryAddWithoutValidation(name, value)
                    && !response.Content.Headers.TryAddWithoutValidation(name, value))
                {
                    throw new InvalidOperationException($"The stub cannot send the header {name}.");
                }
            }

            return response;
        }
        finally
        {
            if (!isEndless)
                Interlocked.Decrement(ref _running);
        }
    }

    private sealed class EndlessBody(StubHandler handler, Func<int, byte[]> piece) : Stream
    {
        private ReadOnlyMemory<byte> _rest;
        private int _number;
        private int _isClosed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_rest.IsEmpty)
            {
                await Task.Delay(5, cancellationToken).ConfigureAwait(false);
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _isClosed) != 0, this);
                Interlocked.Increment(ref handler._pieces);
                _rest = piece(_number++);
            }

            var count = Math.Min(buffer.Length, _rest.Length);
            _rest[..count].CopyTo(buffer);
            _rest = _rest[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _isClosed, 1) == 0)
            {
                Interlocked.Increment(ref handler._stopped);
                Interlocked.Decrement(ref handler._running);
            }

            base.Dispose(disposing);
        }
    }
}
