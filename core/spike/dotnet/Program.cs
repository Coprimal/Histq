// The C# harness of the go/no-go gate. core/spike/run-gate.sh starts it and says in its header what it must measure and
// print. Throwaway: goes away in phase 5.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace CoreSpike;

internal static class Program
{
    private const string Usage =
        """
        usage: CoreSpike --self-test [--one-process]
               CoreSpike run <Sn> --side rust|native --mode <mode> [--repo <path>] [--file <path>] [--count <n>] [--size <n>]
        """;

    private static async Task<int> Main(string[] arguments)
    {
        try
        {
            if (!Core.IsAbiKnown)
                throw new HarnessException("the library has another ABI than the header");
            if (arguments is ["--self-test", ..])
                return await SelfTest.RunAsync(inOneProcess: arguments.Contains("--one-process")).ConfigureAwait(false) ? 0 : 1;
            await RunAsync(arguments).ConfigureAwait(false);
            // At once: nothing may print behind the JSON.
            Environment.Exit(0);
            return 0;
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync($"CoreSpike: {error}").ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task RunAsync(string[] arguments)
    {
        // `host` is only for S6, which starts it itself.
        var isHost = arguments is ["host", ..];
        var options = new Options(arguments.AsSpan(isHost ? 1 : 2 <= arguments.Length && arguments[0] == "run"
            ? 2 : throw new HarnessException(Usage)));
        var side = options.Text("side") switch
        {
            "rust" => Side.Rust,
            "native" => Side.Native,
            _ => throw new HarnessException("--side is rust or native"),
        };
        if (isHost)
        {
            if (!OperatingSystem.IsWindows())
                throw new HarnessException("only on Windows");
            await ProcessExperiments.HostAsync(side, options.Text("repo")).ConfigureAwait(false);
            return;
        }

        var metrics = await MeasureAsync(arguments[1], side, options).ConfigureAwait(false);
        // As bytes: a Windows console has another encoding, and a writer could put a byte order mark in front.
        using var output = Console.OpenStandardOutput();
        output.Write([.. Report(arguments[1], side, options.Text("mode"), metrics), (byte)'\n']);
        output.Flush();
    }

    /// <summary>The JSON line of one run.</summary>
    public static byte[] Report(string experiment, Side side, string mode, Metrics metrics)
    {
        using var self = Process.GetCurrentProcess();
        return JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["experiment"] = experiment, ["side"] = side.ToString().ToLowerInvariant(), ["mode"] = mode,
            ["pid"] = Environment.ProcessId, ["started_ms"] = new DateTimeOffset(self.StartTime).ToUnixTimeMilliseconds(),
            ["core_hash"] = Core.BuildHash(), ["metrics"] = metrics,
        });
    }

    private static async Task<Metrics> MeasureAsync(string experiment, Side side, Options options)
    {
        var mode = options.Text("mode");
        string[] modes = experiment switch
        {
            "S4" => ["finished", "streaming"],
            // Windows has no SIGINT for a child.
            "S5" => OperatingSystem.IsWindows() ? ["kill_tree"] : ["interrupt", "interrupt-ignored", "kill_tree"],
            "S6" => ["host-killed", "on-started"],
            "S7" => ["pulls", "stream-cancel", "tokens"],
            "S8" => ["line"],
            "S10" => ["stream"],
            "S11" => ["echo"],
            _ => throw new HarnessException($"no {experiment} in C#"),
        };
        if (!modes.Contains(mode))
            throw new HarnessException($"no {experiment} with mode {mode} on this system");
        if (side == Side.Native && (experiment is "S4" or "S5" or "S6" or "S11" || mode == "tokens"))
            throw new HarnessException($"{experiment} {mode} has only a rust side");
        switch (experiment)
        {
            case "S4":
                return await LogExperiments.S4Async(
                    mode, options.Text("repo"), options.Number("count"), options.Number("size")).ConfigureAwait(false);
            case "S5":
                return await ProcessExperiments.S5Async(mode, options.Number("count")).ConfigureAwait(false);
            case "S6":
                return OperatingSystem.IsWindows()
                    ? await ProcessExperiments.S6Async(mode, options.Number("count")).ConfigureAwait(false)
                    : throw new HarnessException("S6 runs only on Windows");
            case "S7":
                return await NetworkExperiment.S7Async(side, mode, options.Number("count")).ConfigureAwait(false);
            case "S8":
                return CallExperiments.S8(side, options.Text("file"));
            case "S10":
                return await LogExperiments.S10Async(side, options.Text("repo")).ConfigureAwait(false);
            default:
                return CallExperiments.S11(options.Number("count"), options.Number("size"));
        }
    }

    private sealed class Options
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public Options(ReadOnlySpan<string> arguments)
        {
            for (var at = 0; at < arguments.Length; at += 2)
            {
                if (at + 1 == arguments.Length || !arguments[at].StartsWith("--", StringComparison.Ordinal))
                    throw new HarnessException($"not an option with a value: {arguments[at]}");
                _values[arguments[at][2..]] = arguments[at + 1];
            }
        }

        public string Text(string name) => _values.GetValueOrDefault(name) ?? throw new HarnessException($"--{name} is missing");

        public int Number(string name) =>
            int.TryParse(Text(name), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value : throw new HarnessException($"--{name} is no count");
    }
}
