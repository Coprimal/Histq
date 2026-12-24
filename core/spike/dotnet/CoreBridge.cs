// The Rust core as C# sees it: one op as a Task, an op with items as an IAsyncEnumerable, short calls, handles, and the
// host's answers to what the core asks. Written as the real bridge of phase 5 (NativeCore) would be. histq_core.h is the
// contract; the ops on top of it are in core/spike/rust/src/lib.rs.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

// The library lies beside the program; the few system functions of ProcessTree.cs are Windows' own.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace CoreSpike;

/// <summary><c>hc_message</c>.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HcMessage
{
    public byte* Json;
    public nuint JsonLength;
    public byte* Bytes;
    public nuint BytesLength;
}

internal static unsafe partial class Native
{
    public const uint AbiVersion = 1;
    public const int Ok = 0;
    public const int Failed = 1;
    public const int BufferTooSmall = 4;
    public const int EventItem = 0;
    public const int EventDone = 1;
    private const string Library = "histq_spike";

    [LibraryImport(Library)]
    public static partial uint hc_abi_version();

    [LibraryImport(Library)]
    public static partial byte* hc_build_info();

    [LibraryImport(Library)]
    public static partial void hc_free(HcMessage* reply);

    [LibraryImport(Library)]
    public static partial void hc_cancel(ulong op);

    [LibraryImport(Library)]
    public static partial int hc_set_host(
        delegate* unmanaged<void*, ulong, ulong, void*, HcMessage*, void> callback, void* context);

    [LibraryImport(Library)]
    public static partial void hc_host_reply(ulong request, int status, HcMessage* message);

    [LibraryImport(Library)]
    public static partial void hc_release(ulong handle);

    /// <summary>The handle is a <c>u64</c>, which a SafeHandle passes as it is on the 64-bit systems the core is built
    /// for; it also keeps the handle from being released during the call.</summary>
    [LibraryImport(Library)]
    public static partial int hc_log_rows(
        CoreHandle handle, ulong first, uint count, void* buffer, nuint capacity, nuint* needed);

    /// <summary><c>hc_start</c> with the ops of the spike on top.</summary>
    [LibraryImport(Library)]
    public static partial ulong spike_start(
        HcMessage* request, delegate* unmanaged<void*, ulong, int, HcMessage*, void> callback, void* context);

    /// <summary><c>hc_call</c> with the calls of the spike on top.</summary>
    [LibraryImport(Library)]
    public static partial int spike_call(HcMessage* request, HcMessage* reply);
}

// Messages

/// <summary>A message of the core. Its memory is valid only during the callback or call that gave it, which a ref
/// struct cannot outlive: copy what must stay.</summary>
internal readonly unsafe ref struct CoreView(HcMessage* message)
{
    public ReadOnlySpan<byte> Json { get; } = new(message->Json, checked((int)message->JsonLength));

    public ReadOnlySpan<byte> Bytes { get; } = new(message->Bytes, checked((int)message->BytesLength));

    public T Decode<T>(JsonTypeInfo<T> type) => CoreMessage.Decode(Json, type);
}

/// <summary>A message of our own, or a copy of the core's.</summary>
internal sealed record CoreMessage(ReadOnlyMemory<byte> Json, ReadOnlyMemory<byte> Bytes = default)
{
    public static CoreMessage From<T>(T value, JsonTypeInfo<T> type, ReadOnlyMemory<byte> bytes = default) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, type), bytes);

    public T Decode<T>(JsonTypeInfo<T> type) => Decode(Json.Span, type);

    internal static T Decode<T>(ReadOnlySpan<byte> json, JsonTypeInfo<T> type) =>
        JsonSerializer.Deserialize(json, type) ?? throw new JsonException("null instead of a message");
}

/// <summary>An error of the core that has no C# counterpart here. A cancel is .NET's own error instead.</summary>
internal sealed class CoreException(string kind, string json = "") : Exception($"The core failed: {kind} {json}")
{
    public string Kind { get; } = kind;

    public static Exception From(ReadOnlySpan<byte> json)
    {
        string kind;
        try
        {
            kind = CoreMessage.Decode(json, CoreJson.Default.CoreErrorKind).Kind;
        }
        catch (JsonException)
        {
            kind = "unreadable";
        }

        return kind == "cancelled" ? new OperationCanceledException() : new CoreException(kind, Encoding.UTF8.GetString(json));
    }
}

/// <summary>Owns a handle of the core. A forgotten one is given back by its finalizer.</summary>
internal sealed class CoreHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public CoreHandle(ulong raw)
        : base(ownsHandle: true)
    {
        SetHandle(checked((nint)raw));
        Interlocked.Increment(ref Ledger.Handles);
    }

    protected override bool ReleaseHandle()
    {
        Native.hc_release((ulong)handle);
        Interlocked.Decrement(ref Ledger.Handles);
        return true;
    }
}

/// <summary>What the host holds for the core, to find leaks.</summary>
internal static class Ledger
{
    /// <summary>The GCHandles that <c>context</c> points to, one per running op.</summary>
    public static int Contexts;

    /// <summary>Requests of the core neither answered nor dropped.</summary>
    public static int Asks;

    /// <summary>Host work for a request that still runs, also when nobody waits for its answer any more.</summary>
    public static int Answers;

    /// <summary>Response bodies that are not closed.</summary>
    public static int Bodies;

    public static int Handles;

    /// <summary>Ops that ended with "cancelled". Not a leak.</summary>
    public static int CancelledOps;

    public static int Alive =>
        Volatile.Read(ref Contexts) + Volatile.Read(ref Asks) + Volatile.Read(ref Answers) + Volatile.Read(ref Bodies)
        + Volatile.Read(ref Handles);
}

// Calls and ops

internal static class Core
{
    public delegate T Reader<out T>(CoreView reply);

    public delegate void ItemHandler(CoreView item);

    public delegate void StreamItemHandler<T>(CoreView item, ChannelWriter<T> writer);

    /// <summary>Ask before any other call.</summary>
    public static bool IsAbiKnown => Native.hc_abi_version() == Native.AbiVersion;

    /// <summary>The <c>hash</c> of <c>hc_build_info()</c>.</summary>
    public static unsafe string BuildHash() =>
        CoreMessage.Decode(
            MemoryMarshal.CreateReadOnlySpanFromNullTerminated(Native.hc_build_info()), CoreJson.Default.BuildInfo).Hash;

    /// <summary>Runs a short request on this thread. <paramref name="read"/> gets the reply, which is freed
    /// afterwards.</summary>
    public static unsafe T Call<T>(ReadOnlySpan<byte> json, ReadOnlySpan<byte> bytes, Reader<T> read)
    {
        HcMessage reply = default;
        try
        {
            int status;
            fixed (byte* jsonStart = json, bytesStart = bytes)
            {
                var request = new HcMessage
                {
                    Json = jsonStart, JsonLength = (nuint)json.Length, Bytes = bytesStart, BytesLength = (nuint)bytes.Length,
                };
                status = Native.spike_call(&request, &reply);
            }

            var view = new CoreView(&reply);
            return status == Native.Ok ? read(view) : throw CoreException.From(view.Json);
        }
        finally
        {
            Native.hc_free(&reply);
        }
    }

    /// <summary>
    /// Runs one op to its final event, which comes once git and the like are gone. <paramref name="onItem"/> gets its
    /// items, one at a time, on a thread of the core. Cancelling <paramref name="ct"/> cancels the op, and then this
    /// throws <see cref="OperationCanceledException"/>, also when the op had just finished (as GitRunner does).
    /// </summary>
    public static async Task<CoreMessage> RunAsync(
        CoreMessage request, CoreHost? host = null, ItemHandler? onItem = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Asynchronously: the caller must not go on on the core's thread.
        var done = new TaskCompletionSource<CoreMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = new CoreOp(host, onItem, (message, error) =>
        {
            if (message is not null)
                done.SetResult(message);
            else if (error is OperationCanceledException)
                done.SetCanceled(ct);
            else
                done.SetException(error!);
        });
        op.Start(request);
        CoreMessage result;
        using (ct.UnsafeRegister(static op => ((CoreOp)op!).Cancel(), op))
        {
            result = await done.Task.ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>
    /// The items of an op as a stream, in the shape of <c>GitRunner.StreamAsync</c>: the op starts on the first
    /// <c>MoveNextAsync</c>, leaving the loop early cancels it, and cancelling <paramref name="ct"/> cancels it and throws
    /// <see cref="OperationCanceledException"/>. <paramref name="onItem"/> makes any number of elements of an item,
    /// <paramref name="onEnd"/> the last ones after a success.
    /// </summary>
    public static async IAsyncEnumerable<T> StreamAsync<T>(
        CoreMessage request, StreamItemHandler<T> onItem, Action<CoreMessage, ChannelWriter<T>>? onEnd = null,
        CoreHost? host = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
        var op = new CoreOp(host, item => onItem(item, channel.Writer), (message, error) =>
        {
            try
            {
                if (message is not null)
                    onEnd?.Invoke(message, channel.Writer);
            }
            catch (Exception failure)
            {
                error = failure;
            }

            channel.Writer.TryComplete(error);
        });
        op.Start(request);
        var isFinished = false;
        try
        {
            await foreach (var element in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return element;
            isFinished = true;
        }
        finally
        {
            if (!isFinished)
                op.Cancel();
        }
    }
}

/// <summary>
/// One running op: what the callbacks find through <c>context</c>. No lock is held while anything outside runs: not the
/// core (a cancel can run inline on the thread that cancels), not a continuation, not a callback of the host.
/// </summary>
internal sealed class CoreOp(
    CoreHost? host, Core.ItemHandler? onItem, Action<CoreMessage?, Exception?> onEnd)
{
    private static readonly Lazy<int> HostStatus = new(SetHost);

    private readonly Lock _lock = new();

    /// <summary>Cancelled by the final event: it ends what the host still does for the op.</summary>
    private readonly CancellationTokenSource _life = new();

    /// <summary>The requests that are not answered yet, and the open bodies by their number.</summary>
    private readonly HashSet<ulong> _asks = [];
    private readonly Dictionary<ulong, HttpBody> _bodies = [];

    /// <summary>0 until <c>spike_start</c> returned; events can come before that.</summary>
    private ulong _id;
    private bool _isCancelled;
    private bool _hasEnded;

    /// <summary>An item the host could not read. It becomes the result.</summary>
    private Exception? _failure;

    /// <summary>Call it once. <c>onEnd</c> runs exactly once, maybe before this returns.</summary>
    public unsafe void Start(CoreMessage request)
    {
        if (host is not null && HostStatus.Value != Native.Ok)
            throw new InvalidOperationException("The host is set only here.");
        // The final event frees it.
        var self = new GCHandle<CoreOp>(this);
        Interlocked.Increment(ref Ledger.Contexts);
        ulong id;
        fixed (byte* json = request.Json.Span, bytes = request.Bytes.Span)
        {
            var message = View(request, json, bytes);
            id = Native.spike_start(&message, &OnEvent, (void*)GCHandle<CoreOp>.ToIntPtr(self));
        }

        if (id == 0)
        {
            Free(self);
            End(null, new CoreException("not_started"));
            return;
        }

        bool isCancelled;
        lock (_lock)
        {
            _id = id;
            isCancelled = _isCancelled;
        }

        // A cancel that came earlier had no id yet.
        if (isCancelled)
            Native.hc_cancel(id);
    }

    /// <summary>Any number of times, from any thread, also before <see cref="Start"/> returned. The final event still
    /// comes.</summary>
    public void Cancel()
    {
        ulong id;
        lock (_lock)
        {
            _isCancelled = true;
            id = _id;
        }

        if (id != 0)
            Native.hc_cancel(id);
    }

    private static unsafe HcMessage View(CoreMessage message, byte* json, byte* bytes) => new()
    {
        Json = json, JsonLength = (nuint)message.Json.Length, Bytes = bytes, BytesLength = (nuint)message.Bytes.Length,
    };

    private static void Free(GCHandle<CoreOp> self)
    {
        self.Dispose();
        Interlocked.Decrement(ref Ledger.Contexts);
    }

    // The callbacks. An exception must never leave them: it would end the process.

    [UnmanagedCallersOnly]
    private static unsafe void OnEvent(void* context, ulong op, int kind, HcMessage* message)
    {
        var handle = GCHandle<CoreOp>.FromIntPtr((nint)context);
        var self = handle.Target;
        if (kind == Native.EventItem)
        {
            self.Item(message);
            return;
        }

        Free(handle);
        CoreMessage? result = null;
        Exception? error = null;
        try
        {
            var view = new CoreView(message);
            if (kind == Native.EventDone)
                result = new CoreMessage(view.Json.ToArray(), view.Bytes.ToArray());
            else
                error = CoreException.From(view.Json);
        }
        catch (Exception failure)
        {
            error = failure;
        }

        self.End(result, error);
    }

    private unsafe void Item(HcMessage* message)
    {
        try
        {
            onItem?.Invoke(new CoreView(message));
        }
        catch (Exception failure)
        {
            _failure ??= failure;
            Cancel();
        }
    }

    private void End(CoreMessage? result, Exception? error)
    {
        HttpBody[] bodies;
        int asks;
        lock (_lock)
        {
            _hasEnded = true;
            bodies = [.. _bodies.Values];
            _bodies.Clear();
            asks = _asks.Count;
            _asks.Clear();
        }

        // The core asks for nothing more, and after a cancel it had no way to say so.
        Interlocked.Add(ref Ledger.Asks, -asks);
        try
        {
            _life.Cancel();
            foreach (var body in bodies)
                body.Dispose();
        }
        catch (Exception)
        {
            // A handler that fails on its way out changes nothing for the op.
        }

        if (error is OperationCanceledException)
            Interlocked.Increment(ref Ledger.CancelledOps);
        if (_failure is not null)
            onEnd(null, _failure);
        else
            onEnd(result, error);
    }

    // The host

    private static unsafe int SetHost() => Native.hc_set_host(&OnAsk, null);

    [UnmanagedCallersOnly]
    private static unsafe void OnAsk(void* context, ulong request, ulong op, void* opContext, HcMessage* message) =>
        GCHandle<CoreOp>.FromIntPtr((nint)opContext).Target.Asked(request, message);

    private unsafe void Asked(ulong request, HcMessage* message)
    {
        Interlocked.Increment(ref Ledger.Asks);
        lock (_lock)
            _asks.Add(request);
        try
        {
            var view = new CoreView(message);
            // On this thread as far as it goes without waiting: the core waits here for the answer anyway.
            _ = AnswerAsync(request, view.Decode(CoreJson.Default.HostAsk), view.Bytes.ToArray());
        }
        catch (Exception error)
        {
            Reply(request, null, error);
        }
    }

    private async Task AnswerAsync(ulong request, HostAsk ask, byte[] body)
    {
        Interlocked.Increment(ref Ledger.Answers);
        try
        {
            Reply(request, await HandleAsync(request, ask, body).ConfigureAwait(false), null);
        }
        catch (Exception error)
        {
            Reply(request, null, error);
        }
        finally
        {
            Interlocked.Decrement(ref Ledger.Answers);
        }
    }

    private async Task<CoreMessage> HandleAsync(ulong request, HostAsk ask, byte[] body)
    {
        var empty = new CoreMessage("{}"u8.ToArray());
        if (host is null)
            throw new CoreException("no_host");
        if (ask.ProcessStarted is { } started)
        {
            host.OnStarted(checked((int)started.Pid));
            return empty;
        }

        if (ask.Token is { } token)
        {
            var reply = new TokenReply(await host.Token(token.Name, _life.Token).ConfigureAwait(false));
            return CoreMessage.From(reply, CoreJson.Default.TokenReply);
        }

        if (ask.Http is { } hop)
        {
            using var message = hop.Message(body);
            using var response = await host.Client.SendAsync(message, _life.Token).ConfigureAwait(false);
            var content = await response.Content.ReadAsByteArrayAsync(_life.Token).ConfigureAwait(false);
            return CoreMessage.From(HttpReply.Of(response), CoreJson.Default.HttpReply, content);
        }

        if (ask.HttpOpen is { } open)
        {
            using var message = open.Message(body);
            var opened = await HttpBody.OpenAsync(host.Client, message, _life.Token).ConfigureAwait(false);
            // The request's number becomes the body's.
            return CoreMessage.From(new OpenReply(request, Keep(request, opened)), CoreJson.Default.OpenReply);
        }

        if (ask.HttpNext is { } next)
        {
            HttpBody? reading;
            lock (_lock)
                _bodies.TryGetValue(next.Stream, out reading);
            if (reading is null)
                throw new CoreException("no_stream");
            return empty with { Bytes = await reading.NextAsync(_life.Token).ConfigureAwait(false) };
        }

        if (ask.HttpClose is { } close)
        {
            HttpBody? closing;
            lock (_lock)
                _bodies.Remove(close.Stream, out closing);
            closing?.Dispose();
            return empty;
        }

        throw new CoreException("unknown_request");
    }

    /// <summary>Gives the status, or closes the body at once when the op ended while it opened.</summary>
    private int Keep(ulong number, HttpBody body)
    {
        lock (_lock)
        {
            if (!_hasEnded)
            {
                _bodies.Add(number, body);
                return body.Status;
            }
        }

        body.Dispose();
        throw new OperationCanceledException();
    }

    private unsafe void Reply(ulong request, CoreMessage? message, Exception? error)
    {
        lock (_lock)
        {
            // The op may have ended first.
            if (!_asks.Remove(request))
                return;
        }

        Interlocked.Decrement(ref Ledger.Asks);
        // A short code only: the text of an HTTP error can hold the URL.
        message ??= CoreMessage.From(
            new CoreError("transport", new() { ["message"] = error is HttpRequestException http
                ? $"HTTP error {http.HttpRequestError}" : error!.GetType().Name }), CoreJson.Default.CoreError);
        fixed (byte* json = message.Json.Span, bytes = message.Bytes.Span)
        {
            var view = View(message, json, bytes);
            Native.hc_host_reply(request, error is null ? Native.Ok : Native.Failed, &view);
        }
    }
}

/// <summary>What the app gives the core: its HTTP client (which must follow no redirect), its tokens, and what it does
/// with each git that starts.</summary>
internal sealed class CoreHost
{
    public HttpClient Client { get; init; } = new(new SocketsHttpHandler { AllowAutoRedirect = false });

    /// <summary>The token of a service ("github"), null when there is none.</summary>
    public Func<string, CancellationToken, Task<string?>> Token { get; init; } = (_, _) => Task.FromResult<string?>(null);

    /// <summary>Gets git's pid before git does anything (a request with ReportStart). When it throws, git is killed and
    /// the op fails.</summary>
    public Action<int> OnStarted { get; init; } = _ => { };
}

/// <summary>A response whose body the core reads piece by piece.</summary>
internal sealed class HttpBody : IDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[16_384];
    private int _isClosed;

    private HttpBody(HttpResponseMessage response, Stream stream)
    {
        _response = response;
        _stream = stream;
        Interlocked.Increment(ref Ledger.Bodies);
    }

    public int Status => (int)_response.StatusCode;

    public static async Task<HttpBody> OpenAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        try
        {
            return new HttpBody(response, await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>The next bytes, empty at the end. One at a time; valid until the next call.</summary>
    public async Task<ReadOnlyMemory<byte>> NextAsync(CancellationToken ct) =>
        _buffer.AsMemory(0, await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isClosed, 1) != 0)
            return;
        Interlocked.Decrement(ref Ledger.Bodies);
        _stream.Dispose();
        _response.Dispose();
    }
}
