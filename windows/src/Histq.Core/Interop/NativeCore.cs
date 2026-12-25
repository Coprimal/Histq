// The Rust core (core/) as C# sees it: a short call, an op as a Task, and an op with items as an IAsyncEnumerable. The
// contract is core/histq-ffi/include/histq_core.h; the Swift side is HistqCore's Interop/CoreBridge.swift.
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

    /// <summary>Runs one op to its final event, which comes once git and the like are gone. Cancelling
    /// <paramref name="ct"/> cancels the op, and then this throws <see cref="OperationCanceledException"/>.
    /// <paramref name="onItem"/> gets the items, all before this ends, also after a cancel;
    /// <paramref name="onHostRequest"/> what the core asks the host for the op. Both run on threads of the core, and what
    /// they throw ends the op and comes out here.</summary>
    internal static async Task<CoreMessage> RunAsync(
        CoreMessage request, CancellationToken ct = default, Action<CoreView>? onItem = null,
        Action<CoreView>? onHostRequest = null)
    {
        ct.ThrowIfCancellationRequested();
        // Asynchronously: the caller must not go on on the core's thread.
        var done = new TaskCompletionSource<CoreMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var op = Op.Start(request, onItem, onHostRequest, (message, error) =>
        {
            if (error is null)
                done.SetResult(message!);
            else
                done.SetException(error);
        });
        // A token cancelled since the check above cancels the op right here.
        using (ct.UnsafeRegister(static op => ((Op)op!).Cancel(), op))
        {
            return await CancelFirstAsync(done.Task, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The items of an op as a stream; <paramref name="onItem"/> makes any number of elements of one, on a thread of the
    /// core. The op starts on the first <c>MoveNextAsync</c>. Leaving the loop early cancels it, and so does cancelling
    /// <paramref name="ct"/> (or the enumerator's token), which throws <see cref="OperationCanceledException"/>; neither
    /// waits until git is gone. <paramref name="onItem"/> still gets the items that come after that, but then its writer
    /// takes nothing more. <paramref name="onHostRequest"/> is as for <see cref="RunAsync"/>, and
    /// <paramref name="mapError"/> makes the caller's error of the op's.
    /// </summary>
    internal static async IAsyncEnumerable<T> StreamAsync<T>(
        CoreMessage request, Action<CoreView, ChannelWriter<T>> onItem,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default,
        Action<CoreView>? onHostRequest = null, Func<Exception, Exception>? mapError = null)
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

        var op = Op.Start(request, Item, onHostRequest, (_, error) => End(error));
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

    private static void CheckAbi()
    {
        if (LinkedAbi.Value != AbiVersion)
            throw new InvalidOperationException($"The Rust core has the ABI {LinkedAbi.Value}, not {AbiVersion}.");
    }

    /// <summary>The core asks for something on behalf of an op and waits: answered here, exactly once. An exception must
    /// not leave it.</summary>
    [UnmanagedCallersOnly]
    private static unsafe void OnHostRequest(void* context, ulong request, ulong op, void* opContext, HcMessage* message)
    {
        var isDone = GCHandle<Op>.FromIntPtr((nint)opContext).Target.HostRequest(message);
        // Why it failed stays on this side: the op ends with that exception.
        hc_host_reply(request, isDone ? Ok : Failed, null);
    }

    /// <summary>One running op: what the callback finds through <c>context</c>. It needs no lock: the id is set before
    /// anyone but the callback has the op, and the callback gets the id itself.</summary>
    private sealed class Op
    {
        private readonly Action<CoreView>? _onItem;
        private readonly Action<CoreView>? _onHostRequest;

        /// <summary>Gets the result or the error, exactly once.</summary>
        private readonly Action<CoreMessage?, Exception?> _onEnd;

        private ulong _id;

        /// <summary>What an item or a request of the core threw first. It becomes the result.</summary>
        private Exception? _failure;

        private Op(
            Action<CoreView>? onItem, Action<CoreView>? onHostRequest, Action<CoreMessage?, Exception?> onEnd) =>
            (_onItem, _onHostRequest, _onEnd) = (onItem, onHostRequest, onEnd);

        /// <summary><paramref name="onItem"/> gets the items, one at a time, on a thread of the core, and so do
        /// <paramref name="onHostRequest"/> the core's requests and <paramref name="onEnd"/> the end. All can run before
        /// this returns.</summary>
        public static unsafe Op Start(
            CoreMessage request, Action<CoreView>? onItem, Action<CoreView>? onHostRequest,
            Action<CoreMessage?, Exception?> onEnd)
        {
            CheckAbi();
            if (HostSet.Value != Ok)
                throw new InvalidOperationException("The Rust core has another host.");
            var op = new Op(onItem, onHostRequest, onEnd);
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
                onEnd(null, new CoreException("not_started"));
            }

            return op;
        }

        /// <summary>Any number of times, from any thread. The final event still comes.</summary>
        public void Cancel() => hc_cancel(_id);

        /// <summary>False when the host could not do what the core asked for; true also when nobody here wants to
        /// know.</summary>
        public unsafe bool HostRequest(HcMessage* message)
        {
            try
            {
                _onHostRequest?.Invoke(new CoreView(message));
                return true;
            }
            catch (Exception error)
            {
                _failure ??= error;
                return false;
            }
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
                _failure ??= error;
                hc_cancel(id);
            }
        }

        private unsafe void End(int kind, HcMessage* message)
        {
            CoreMessage? result = null;
            var error = _failure;
            try
            {
                var view = new CoreView(message);
                if (kind == EventDone)
                    result = new CoreMessage(view.Json.ToArray(), view.Bytes.ToArray());
                else
                    error ??= CoreException.From(view.Json);
            }
            catch (Exception failure)
            {
                error ??= failure;
            }

            _onEnd(result, error);
        }
    }

    // histq_core.h

    private const uint AbiVersion = 1;
    private const int Ok = 0;
    private const int Failed = 1;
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
}

/// <summary>Owns a handle of the core and gives it back once: when disposed, or else when the garbage collector finds
/// it.</summary>
internal sealed class CoreHandle : SafeHandle
{
    public CoreHandle(ulong id)
        : base(0, ownsHandle: true) => SetHandle((nint)id);

    /// <summary>For a request. Keep this object alive until the core has read it.</summary>
    public ulong Id => (ulong)handle;

    public override bool IsInvalid => handle == 0;

    protected override bool ReleaseHandle()
    {
        NativeCore.hc_release(Id);
        return true;
    }
}

/// <summary>A message of the core. Its memory is valid only during the call that gave it, which a ref struct cannot
/// outlive: copy what must stay.</summary>
internal readonly unsafe ref struct CoreView(NativeCore.HcMessage* message)
{
    public ReadOnlySpan<byte> Json { get; } = new(message->Json, checked((int)message->JsonLength));

    public ReadOnlySpan<byte> Bytes { get; } = new(message->Bytes, checked((int)message->BytesLength));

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

    public T Decode<T>() => Decode<T>(Json);

    internal static T Decode<T>(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null instead of a message");
}

/// <summary>An error of the core. Whoever sent the request turns it into an error of its own.</summary>
internal sealed class CoreException(string kind, string json = "") : Exception($"The Rust core failed: {kind}.")
{
    public string Kind { get; } = kind;

    /// <summary><c>{"kind":...,"fields":...}</c> as it came. May quote git's output, so it is not in the message.</summary>
    public string Json { get; } = json;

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
}
