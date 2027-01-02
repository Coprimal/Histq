// The Rust core (core/) as C# sees it: a short call, an op as a Task, and an op with items as an IAsyncEnumerable. The
// contract is core/histq-ffi/include/histq_core.h; the Swift side is HistqCore's Interop/CoreBridge.swift.
using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Histq.Core;

/// <summary>The Rust core, <c>histq_ffi.dll</c> beside this assembly (<c>libhistq_ffi.dylib</c> on the Mac). Everything
/// here throws <see cref="DllNotFoundException"/> or <see cref="BadImageFormatException"/> when it cannot be loaded, and
/// <see cref="InvalidOperationException"/> when it is not the one this file was written for.</summary>
public static partial class NativeCore
{
    /// <summary>The <c>RULES</c> of the calls on text: compare text as .NET does.</summary>
    internal const string TextRules = "ordinal";

    /// <summary>Asked once, before anything else.</summary>
    private static readonly Lazy<uint> LinkedAbi = new(hc_abi_version);

    /// <summary>Set once per process, before the first op.</summary>
    private static readonly unsafe Lazy<int> HostSet = new(() => hc_set_host(&OnHostRequest, null));

    /// <summary>What the core was built from, for the log:
    /// <c>{"hash":"...","clean":"...","rustc":"...","profile":"..."}</c>.</summary>
    public static unsafe string BuildInfo
    {
        get
        {
            CheckAbi();
            return Marshal.PtrToStringUTF8((nint)hc_build_info())!;
        }
    }

    /// <summary>Runs a short request on this thread. <paramref name="read"/> gets the reply, which is freed
    /// afterwards.</summary>
    internal static T Call<T>(CoreMessage request, Func<CoreView, T> read) => Call(request.Json, request.Bytes, read);

    /// <summary>The same for a request whose JSON is ready and whose bytes lie in the caller's own memory.</summary>
    internal static unsafe T Call<T>(ReadOnlySpan<byte> json, ReadOnlySpan<byte> bytes, Func<CoreView, T> read)
    {
        CheckAbi();
        HcMessage reply = default;
        try
        {
            int status;
            fixed (byte* jsonStart = json, bytesStart = bytes)
            {
                var message = new HcMessage(jsonStart, json.Length, bytesStart, bytes.Length);
                status = hc_call(&message, &reply);
            }

            var view = new CoreView(&reply);
            return status == Ok ? read(view) : throw CoreException.From(view.Json);
        }
        finally
        {
            hc_free(&reply);
        }
    }

    /// <summary>The same for a request about <paramref name="handle"/>, made of its number.</summary>
    internal static T Call<T>(CoreHandle handle, Func<ulong, CoreMessage> request, Func<CoreView, T> read)
    {
        using var open = handle.Open();
        return Call(request(open.Id), read);
    }

    /// <summary>Reads up to <paramref name="count"/> graph rows of the version <paramref name="log"/> from
    /// <paramref name="first"/> on. <paramref name="read"/> gets the <c>hc_log_window</c>. It takes a second call when
    /// that has more than <paramref name="size"/> bytes.</summary>
    internal static unsafe T LogRows<T>(CoreHandle log, int first, int count, int size, Func<CoreView, T> read)
    {
        CheckAbi();
        using var version = log.Open();
        while (true)
        {
            // Numbers of 8 bytes, because the core wants the buffer aligned to them.
            var buffer = ArrayPool<ulong>.Shared.Rent((size + 7) / 8);
            try
            {
                int status;
                nuint needed;
                fixed (ulong* start = buffer)
                {
                    status = hc_log_rows(
                        version.Id, (ulong)first, (uint)count, start, (nuint)buffer.Length * 8, &needed);
                }

                size = checked((int)needed);
                if (status == Ok)
                    return read(new CoreView([], MemoryMarshal.AsBytes(buffer.AsSpan())[..size]));
                if (status != BufferTooSmall)
                    throw new CoreException($"hc_log_rows gave {status}");
            }
            finally
            {
                ArrayPool<ulong>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>Runs one op to its final event, which comes once git and the like are gone. Cancelling
    /// <paramref name="ct"/> cancels the op, and then this throws <see cref="OperationCanceledException"/>.
    /// <paramref name="onItem"/> gets the items, all before this ends, also after a cancel;
    /// <paramref name="onHostRequest"/> each "process_started" of the op. Both run on threads of the core, and what they
    /// throw ends the op and comes out here. <paramref name="hosting"/> answers what a hosting op asks.</summary>
    internal static Task<CoreMessage> RunAsync(
        CoreMessage request, CancellationToken ct = default, Action<CoreView>? onItem = null,
        Action<CoreView>? onHostRequest = null, CoreHosting? hosting = null) =>
        RunAsync(request, message => message, ct, onItem, onHostRequest, hosting: hosting);

    /// <summary>The same for an op that writes: what it did counts more than a cancel that comes meanwhile. So the
    /// caller gets the reply of an op that was done already, and the op's own error, such as where the changes are now.
    /// Only an op that the cancel stopped, or that never started, throws
    /// <see cref="OperationCanceledException"/>.</summary>
    internal static async Task<CoreMessage> WriteAsync(
        CoreMessage request, CancellationToken ct = default, Action<CoreView>? onItem = null,
        Action<CoreView>? onHostRequest = null, CoreHosting? hosting = null)
    {
        ct.ThrowIfCancellationRequested();
        var (result, error, failure) =
            await EndAsync(request, ct, onItem, onHostRequest, hosting: hosting).ConfigureAwait(false);
        if (result is not null)
            return result;
        // What failed here ended the op with one of these two; any other error is the op's own.
        if (failure is not null && error is OperationCanceledException or CoreException { Kind: "host_failed" })
            ExceptionDispatchInfo.Throw(failure);
        if (error is OperationCanceledException)
            ct.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Throw(error!);
        return null!;
    }

    /// <summary>The same for an op that brings a handle: <paramref name="read"/> makes the value that owns it, also when
    /// the token was cancelled or an item failed meanwhile. That value is then disposed, and the handle with it.
    /// <paramref name="logLayout"/> answers "log_layout".</summary>
    internal static async Task<T> RunAsync<T>(
        CoreMessage request, Func<CoreMessage, T> read, CancellationToken ct = default,
        Action<CoreView>? onItem = null, Action<CoreView>? onHostRequest = null, LogLayoutAnswer? logLayout = null,
        CoreHosting? hosting = null)
    {
        ct.ThrowIfCancellationRequested();
        var (result, own, failed) =
            await EndAsync(request, ct, onItem, onHostRequest, logLayout, hosting).ConfigureAwait(false);
        var error = failed ?? own;
        T? value = default;
        try
        {
            if (result is not null)
                value = read(result);
        }
        catch (Exception failure)
        {
            error ??= failure;
        }

        // The cancel wins: the op may have finished or failed just before it, and the caller asked for it all the same.
        if (error is null && !ct.IsCancellationRequested)
            return value!;
        (value as IDisposable)?.Dispose();
        ct.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Throw(error!);
        return value!;
    }

    /// <summary>Starts an op, which <paramref name="ct"/> cancels, and waits for its final event: its result or its own
    /// error, and what a handler here threw first.</summary>
    private static async Task<(CoreMessage? Result, Exception? Error, Exception? Failure)> EndAsync(
        CoreMessage request, CancellationToken ct, Action<CoreView>? onItem, Action<CoreView>? onHostRequest,
        LogLayoutAnswer? logLayout = null, CoreHosting? hosting = null)
    {
        // Asynchronously: the caller must not go on on the core's thread.
        var done = new TaskCompletionSource<(CoreMessage?, Exception?, Exception?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var op = Op.Start(
            request, onItem, onHostRequest, logLayout, hosting,
            (message, error, failure) => done.SetResult((message, error, failure)));
        // A token cancelled since the caller's check cancels the op right here.
        using (ct.UnsafeRegister(static op => ((Op)op!).Cancel(), op))
        {
            return await done.Task.ConfigureAwait(false);
        }
    }

    /// <summary>The same for a request about <paramref name="handle"/>, made of its number.</summary>
    internal static async Task<T> RunAsync<T>(
        CoreHandle handle, Func<ulong, CoreMessage> request, Func<CoreMessage, T> read, CancellationToken ct,
        Action<CoreView>? onItem = null, Action<CoreView>? onHostRequest = null, LogLayoutAnswer? logLayout = null)
    {
        using var open = handle.Open();
        return await RunAsync(request(open.Id), read, ct, onItem, onHostRequest, logLayout).ConfigureAwait(false);
    }

    /// <summary>
    /// The items of an op as a stream; <paramref name="onItem"/> makes any number of elements of one, on a thread of the
    /// core. The op starts on the first <c>MoveNextAsync</c>. Leaving the loop early cancels it, and so does cancelling
    /// <paramref name="ct"/> (or the enumerator's token), which throws <see cref="OperationCanceledException"/>; neither
    /// waits until git is gone. <paramref name="onItem"/> still gets the items that come after that, but then its writer
    /// takes nothing more. An element that owns a handle and is not read gives it back once the garbage collector finds
    /// it. <paramref name="onHostRequest"/> is as for
    /// <see cref="RunAsync(CoreMessage, CancellationToken, Action{CoreView}, Action{CoreView}, CoreHosting)"/>,
    /// <paramref name="logLayout"/> answers "log_layout", and <paramref name="mapError"/> makes the caller's error of the
    /// op's.
    /// </summary>
    internal static async IAsyncEnumerable<T> StreamAsync<T>(
        CoreMessage request, Action<CoreView, ChannelWriter<T>> onItem,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
        Action<CoreView>? onHostRequest = null, Func<Exception, Exception>? mapError = null,
        LogLayoutAnswer? logLayout = null)
    {
        ct.ThrowIfCancellationRequested();
        var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
        void End(Exception? error) =>
            channel.Writer.TryComplete(error is null || mapError is null ? error : mapError(error));
        void Item(CoreView item)
        {
            try
            {
                onItem(item, channel.Writer);
            }
            catch (Exception error)
            {
                // At once: with an element of a later item the consumer would miss some in between.
                End(error);
                throw;
            }
        }

        var op = Op.Start(
            request, Item, onHostRequest, logLayout, hosting: null, (_, error, failure) => End(failure ?? error));
        try
        {
            while (await CancelFirstAsync(channel.Reader.WaitToReadAsync(ct).AsTask(), ct).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out var element))
                {
                    yield return element;
                    ct.ThrowIfCancellationRequested();
                }
            }
        }
        finally
        {
            // Nobody reads any more, so onItem need not make elements.
            channel.Writer.TryComplete();
            // Does nothing when the op has ended.
            op.Cancel();
        }
    }

    /// <summary>The result of <paramref name="task"/>, but the cancel wins: the op may have finished or failed just before
    /// it, and the caller asked for it all the same.</summary>
    private static async Task<T> CancelFirstAsync<T>(Task<T> task, CancellationToken ct)
    {
        await ((Task)task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
        return await task.ConfigureAwait(false);
    }

    /// <summary>Starts an op that nobody waits for or cancels; <paramref name="hosting"/> lives until it has ended. So what
    /// <paramref name="onItem"/> throws is dropped: others wait for what the op brings. Gives the reason when it did not
    /// start; <paramref name="onEnd"/> also runs then.</summary>
    internal static CoreMessage? StartAlone(
        CoreMessage request, Action<CoreView> onItem, CoreHosting hosting, Action onEnd)
    {
        void Item(CoreView item)
        {
            try
            {
                onItem(item);
            }
            catch (Exception)
            {
                // Else the op would be cancelled.
            }
        }

        // Set before this returns when the op did not start.
        var isRefused = false;
        Op.Start(request, Item, onHostRequest: null, logLayout: null, hosting, (_, error, _) =>
        {
            if (error is CoreException { Kind: NotStarted })
                isRefused = true;
            onEnd();
        });
        return isRefused ? CoreMessage.Error(NotStarted) : null;
    }

    private static void CheckAbi()
    {
        if (LinkedAbi.Value != AbiVersion)
            throw new InvalidOperationException($"The Rust core has the ABI {LinkedAbi.Value}, not {AbiVersion}.");
    }

    /// <summary>Gives the <c>LAYOUT</c> of histq_core.h. The token is cancelled with the op, and when the op ends without
    /// the answer. What it throws is the op's error.</summary>
    internal delegate Task<CoreMessage> LogLayoutAnswer(CancellationToken ct);

    /// <summary>The core asks for something on behalf of an op and waits: answered exactly once. An exception must not
    /// leave it.</summary>
    [UnmanagedCallersOnly]
    private static unsafe void OnHostRequest(
        void* context, ulong request, ulong op, void* opContext, HcMessage* message) =>
        GCHandle<Op>.FromIntPtr((nint)opContext).Target.HostRequest(request, message);

    private static unsafe void Reply(ulong request, int status, CoreMessage? answer = null)
    {
        fixed (byte* json = answer?.Json, bytes = answer?.Bytes)
        {
            var message = new HcMessage(json, answer?.Json.Length ?? 0, bytes, answer?.Bytes.Length ?? 0);
            hc_host_reply(request, status, &message);
        }
    }

    /// <summary>The answer to a request that nobody here takes.</summary>
    internal static readonly CoreMessage NoHost = CoreMessage.Error("no_host");

    /// <summary>The <c>kind</c> of the error that stands for a layout's exception on its way through the core.</summary>
    private const string LayoutFailed = "log_layout_failed";

    private static readonly CoreMessage LayoutFailure = CoreMessage.Error(LayoutFailed);

    /// <summary>The <c>kind</c> of the error of an op that did not start.</summary>
    private const string NotStarted = "not_started";

    /// <summary>One running op: what the callback finds through <c>context</c>. It needs no lock: the id is set before
    /// anyone but the callback has the op, and the callback gets the id itself.</summary>
    private sealed class Op
    {
        private readonly Action<CoreView>? _onItem;
        private readonly Action<CoreView>? _onHostRequest;
        private readonly LogLayoutAnswer? _logLayout;
        private readonly CoreHosting? _hosting;

        /// <summary>For the answers of <see cref="_logLayout"/> and <see cref="_hosting"/>; null without both.</summary>
        private readonly CancellationTokenSource? _answerCancel;

        /// <summary>Gets the result or the op's own error, and beside it <see cref="_failure"/>, exactly once.</summary>
        private readonly Action<CoreMessage?, Exception?, Exception?> _onEnd;

        private ulong _id;

        /// <summary>What an item or a request of the core threw first.</summary>
        private Exception? _failure;

        /// <summary>What <see cref="_logLayout"/> threw.</summary>
        private Exception? _layoutError;

        private Op(
            Action<CoreView>? onItem, Action<CoreView>? onHostRequest, LogLayoutAnswer? logLayout, CoreHosting? hosting,
            Action<CoreMessage?, Exception?, Exception?> onEnd)
        {
            (_onItem, _onHostRequest, _logLayout, _hosting, _onEnd) = (onItem, onHostRequest, logLayout, hosting, onEnd);
            _answerCancel = logLayout is null && hosting is null ? null : new CancellationTokenSource();
        }

        /// <summary><paramref name="onItem"/> gets the items, one at a time, on a thread of the core, and so do
        /// <paramref name="onHostRequest"/> each "process_started" and <paramref name="onEnd"/> the end. All can run before
        /// this returns.</summary>
        public static unsafe Op Start(
            CoreMessage request, Action<CoreView>? onItem, Action<CoreView>? onHostRequest,
            LogLayoutAnswer? logLayout, CoreHosting? hosting, Action<CoreMessage?, Exception?, Exception?> onEnd)
        {
            CheckAbi();
            if (HostSet.Value != Ok)
                throw new InvalidOperationException("The Rust core has another host.");
            var op = new Op(onItem, onHostRequest, logLayout, hosting, onEnd);
            // The final event frees it.
            var context = new GCHandle<Op>(op);
            fixed (byte* json = request.Json, bytes = request.Bytes)
            {
                var message = new HcMessage(json, request.Json.Length, bytes, request.Bytes.Length);
                op._id = hc_start(&message, &OnEvent, (void*)GCHandle<Op>.ToIntPtr(context));
            }

            if (op._id == 0)
            {
                context.Dispose();
                onEnd(null, new CoreException(NotStarted), null);
            }

            return op;
        }

        /// <summary>Any number of times, from any thread. The final event still comes.</summary>
        public void Cancel() => Cancel(_id);

        private void Cancel(ulong id)
        {
            hc_cancel(id);
            CancelAnswers();
        }

        /// <summary>Not on this thread, which can be the core's or the UI's: the token runs its callbacks.</summary>
        private void CancelAnswers() => _ = _answerCancel?.CancelAsync();

        /// <summary>Answers <paramref name="request"/>: a layout and most of what <see cref="_hosting"/> is for later, all
        /// else before this returns, a "process_started" with success also when nobody here wants to know.</summary>
        public unsafe void HostRequest(ulong request, HcMessage* message)
        {
            var (status, answer) = (Ok, (CoreMessage?)null);
            try
            {
                var view = new CoreView(message);
                var asked = view.Decode<CoreRequest>();
                // Not here: the thread is the op's.
                if (asked.LogLayout is not null && _logLayout is not null)
                {
                    _ = Task.Run(() => AnswerLayoutAsync(request, _logLayout, _answerCancel!.Token));
                    return;
                }

                if (asked.ProcessStarted is not null)
                {
                    _onHostRequest?.Invoke(view);
                }
                else if (asked.StartLoad is { } load && _hosting is not null)
                {
                    // Right here: a task of this op could be cancelled before it has started the load that others wait for.
                    answer = _hosting.Start(load);
                    status = answer is null ? Ok : Failed;
                }
                else if (_hosting is not null && _hosting.CanAnswer(asked))
                {
                    var bytes = view.Bytes.ToArray();
                    _ = Task.Run(() => AnswerHostingAsync(request, _hosting, asked, bytes, _answerCancel!.Token));
                    return;
                }
                else
                {
                    (status, answer) = (Failed, NoHost);
                }
            }
            catch (Exception error)
            {
                // Why it failed stays on this side: the op ends with that exception.
                Interlocked.CompareExchange(ref _failure, error, null);
                status = Failed;
            }

            Reply(request, status, answer);
        }

        private static async Task AnswerHostingAsync(
            ulong request, CoreHosting hosting, CoreRequest asked, byte[] bytes, CancellationToken ct)
        {
            var (isAnswer, answer) = await hosting.AnswerAsync(asked, bytes, ct).ConfigureAwait(false);
            // Does nothing when the op has ended.
            Reply(request, isAnswer ? Ok : Failed, answer);
        }

        private async Task AnswerLayoutAsync(ulong request, LogLayoutAnswer logLayout, CancellationToken ct)
        {
            CoreMessage answer;
            var status = Ok;
            try
            {
                answer = await logLayout(ct).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _layoutError = error;
                (answer, status) = (LayoutFailure, Failed);
            }

            // Does nothing when the op has ended.
            Reply(request, status, answer);
        }

        /// <summary>An exception must not leave it: nothing above could catch it.</summary>
        [UnmanagedCallersOnly]
        private static unsafe void OnEvent(void* context, ulong id, int kind, HcMessage* message)
        {
            var handle = GCHandle<Op>.FromIntPtr((nint)context);
            var op = handle.Target;
            switch (kind)
            {
                case EventItem:
                    op.Item(id, message);
                    break;
                case EventDone:
                case EventFailed:
                    handle.Dispose();
                    op.End(kind, message);
                    break;
                default:
                    // Not the final event for sure, so the op can neither go on nor be freed.
                    Environment.FailFast($"The Rust core sent an event of the unknown kind {kind}.");
                    break;
            }
        }

        /// <summary>Also after a cancel: an item can be the report of the end, or bring a handle that must be given
        /// back.</summary>
        private unsafe void Item(ulong id, HcMessage* message)
        {
            try
            {
                _onItem?.Invoke(new CoreView(message));
            }
            catch (Exception error)
            {
                Interlocked.CompareExchange(ref _failure, error, null);
                Cancel(id);
            }
        }

        private unsafe void End(int kind, HcMessage* message)
        {
            CoreMessage? result = null;
            Exception? error = null;
            try
            {
                var view = new CoreView(message);
                if (kind == EventDone)
                    result = new CoreMessage(view.Json.ToArray(), view.Bytes.ToArray());
                else
                    error = CoreException.From(view.Json);
                if (error is CoreException { Kind: LayoutFailed })
                    error = _layoutError ?? error;
            }
            catch (Exception failure)
            {
                error = failure;
            }

            CancelAnswers();
            _onEnd(result, error, _failure);
        }
    }

    // histq_core.h

    private const uint AbiVersion = 1;
    private const int Ok = 0;
    private const int Failed = 1;
    private const int BufferTooSmall = 4;
    private const int EventItem = 0;
    private const int EventDone = 1;
    private const int EventFailed = 2;

    private const string Library = "histq_ffi";

    /// <summary>Nowhere else, not even on the PATH. On each function, because the assembly also imports from
    /// kernel32.</summary>
    private const DllImportSearchPath Beside = DllImportSearchPath.AssemblyDirectory;

    /// <summary><c>hc_message</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal readonly unsafe struct HcMessage(byte* json, int jsonLength, byte* bytes, int bytesLength)
    {
        public readonly byte* Json = json;
        public readonly nuint JsonLength = (nuint)jsonLength;
        public readonly byte* Bytes = bytes;
        public readonly nuint BytesLength = (nuint)bytesLength;
    }

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static partial uint hc_abi_version();

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial byte* hc_build_info();

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial int hc_call(HcMessage* request, HcMessage* reply);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial void hc_free(HcMessage* reply);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial ulong hc_start(
        HcMessage* request, delegate* unmanaged<void*, ulong, int, HcMessage*, void> callback, void* context);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static partial void hc_cancel(ulong op);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial int hc_set_host(
        delegate* unmanaged<void*, ulong, ulong, void*, HcMessage*, void> callback, void* context);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial void hc_host_reply(ulong request, int status, HcMessage* message);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    internal static partial void hc_release(ulong handle);

    [LibraryImport(Library), DefaultDllImportSearchPaths(Beside)]
    private static unsafe partial int hc_log_rows(
        ulong handle, ulong first, uint count, void* buffer, nuint capacity, nuint* needed);
}

/// <summary>Owns a handle of the core and gives it back once: when disposed, or else when the garbage collector finds
/// it.</summary>
internal sealed class CoreHandle : SafeHandle
{
    private long _memory;

    /// <summary>The base class knows it only once nothing has it open any more.</summary>
    private volatile bool _isDisposed;

    /// <param name="memory">See <see cref="AddMemory"/>.</param>
    public CoreHandle(ulong id, long memory = 0)
        : base(0, ownsHandle: true)
    {
        SetHandle((nint)id);
        AddMemory(memory);
    }

    /// <summary>For a request. Keep this object alive until the core has read it, or use <see cref="Open"/>.</summary>
    public ulong Id => (ulong)handle;

    public override bool IsInvalid => handle == 0;

    /// <summary>Tells the garbage collector about how many bytes the core keeps for this handle, until it is given back:
    /// the collector sees only this small object, and would let one after the other pile up. Before others have
    /// this.</summary>
    public void AddMemory(long bytes)
    {
        if (bytes <= 0)
            return;
        GC.AddMemoryPressure(bytes);
        _memory += bytes;
    }

    /// <summary>The handle for requests until the result is disposed: it is not given back meanwhile, whoever disposes this
    /// object. Throws <see cref="ObjectDisposedException"/> when that has happened.</summary>
    public Use Open()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        return new Use(this);
    }

    protected override void Dispose(bool disposing)
    {
        _isDisposed = true;
        base.Dispose(disposing);
    }

    protected override bool ReleaseHandle()
    {
        NativeCore.hc_release(Id);
        if (_memory > 0)
            GC.RemoveMemoryPressure(_memory);
        return true;
    }

    /// <summary><see cref="Open"/>. Dispose it once.</summary>
    public readonly struct Use : IDisposable
    {
        private readonly CoreHandle _owner;

        public Use(CoreHandle owner)
        {
            var isAdded = false;
            owner.DangerousAddRef(ref isAdded);
            _owner = owner;
        }

        public ulong Id => _owner.Id;

        public void Dispose() => _owner.DangerousRelease();
    }
}

/// <summary>A message of the core. Its memory is valid only during the call that gave it, which a ref struct cannot
/// outlive: copy what must stay.</summary>
internal readonly unsafe ref struct CoreView(ReadOnlySpan<byte> json, ReadOnlySpan<byte> bytes)
{
    public CoreView(NativeCore.HcMessage* message)
        : this(new(message->Json, checked((int)message->JsonLength)),
            new(message->Bytes, checked((int)message->BytesLength)))
    {
    }

    public ReadOnlySpan<byte> Json { get; } = json;

    public ReadOnlySpan<byte> Bytes { get; } = bytes;

    public T Decode<T>() => CoreMessage.Decode<T>(Json);

    /// <summary>A copy of <paramref name="count"/> elements of the byte section, from <paramref name="offset"/> on.
    /// Copied as bytes, since they may lie unaligned.</summary>
    public T[] Array<T>(int offset, int count)
        where T : unmanaged =>
        MemoryMarshal.Cast<byte, T>(Bytes.Slice(offset, checked(count * sizeof(T)))).ToArray();

    /// <summary>The same for a reply whose byte section is nothing but these elements.</summary>
    public T[] Array<T>()
        where T : unmanaged => Array<T>(0, Bytes.Length / sizeof(T));

    /// <summary>The number or record at <paramref name="offset"/> of the byte section, which may lie unaligned.</summary>
    public T Read<T>(int offset)
        where T : unmanaged => MemoryMarshal.Read<T>(Bytes[offset..]);

    /// <summary>The UTF-8 text of <paramref name="count"/> bytes at <paramref name="offset"/>.</summary>
    public string Text(int offset, int count) => Encoding.UTF8.GetString(Bytes.Slice(offset, count));
}

/// <summary>A message with its own memory: a request, or a copy of what the core sent.</summary>
internal sealed class CoreMessage(byte[] json, byte[] bytes)
{
    /// <summary>The names of the messages are in snake case; a null member is left out.</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public byte[] Json { get; } = json;

    public byte[] Bytes { get; } = bytes;

    /// <summary>The request <c>{"&lt;name&gt;": &lt;value&gt;}</c>.</summary>
    public static CoreMessage Request<T>(string name, T value, byte[]? bytes = null) =>
        new(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, T> { [name] = value }, Options), bytes ?? []);

    /// <summary>An answer to the core.</summary>
    public static CoreMessage Of<T>(T value, byte[]? bytes = null) =>
        new(JsonSerializer.SerializeToUtf8Bytes(value, Options), bytes ?? []);

    /// <summary>An answer that fails what the core asked for.</summary>
    public static CoreMessage Error(string kind) => Error(kind, new { });

    /// <inheritdoc cref="Error(string)"/>
    public static CoreMessage Error<T>(string kind, T fields) => Of(new { kind, fields });

    public T Decode<T>() => Decode<T>(Json);

    /// <summary>For its byte section, which a view reads.</summary>
    public CoreView View => new(Json, Bytes);

    /// <summary>The text of a byte field: offset and length.</summary>
    public string Text(int[] span) => View.Text(span[0], span[1]);

    internal static T Decode<T>(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null instead of a message");
}

/// <summary>An error of the core. Whoever sent the request turns it into an error of its own.</summary>
internal sealed class CoreException(string kind, string json = "") : Exception($"The Rust core failed: {kind}.")
{
    public string Kind { get; } = kind;

    /// <summary><c>{"kind":...,"fields":...}</c> as it came. May quote git's output, so it is not in the message.</summary>
    public string Json { get; } = json;

    /// <summary>Its fields, for a kind that has them.</summary>
    public T Fields<T>() => CoreMessage.Decode<Reply<T>>(Encoding.UTF8.GetBytes(Json)).Fields;

    /// <summary>A cancel is .NET's own error.</summary>
    internal static Exception From(ReadOnlySpan<byte> json)
    {
        string? kind = null;
        try
        {
            kind = CoreMessage.Decode<ErrorKind>(json).Kind;
        }
        catch (JsonException)
        {
        }

        return kind == "cancelled"
            ? new OperationCanceledException()
            : new CoreException(kind ?? "unreadable", Encoding.UTF8.GetString(json));
    }

    private sealed record ErrorKind(string? Kind);

    private sealed record Reply<T>(T Fields);
}
