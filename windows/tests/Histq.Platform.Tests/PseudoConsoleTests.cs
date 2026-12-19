using System.Diagnostics;
using System.Runtime.InteropServices;
using Histq.Platform.SystemServices;

namespace Histq.Platform.Tests;

// Real cmd.exe and ping.exe runs on a pseudo console. Every wait is bounded and every process ends with the test.
// Arguments are bare tokens: PseudoConsoleProcess quotes by the CommandLineToArgvW rules, which cmd.exe does not read.
public sealed class PseudoConsoleTests
{
    private const string WindowsOnly = "The pseudo console tests need Windows.";
    private static readonly TimeSpan StartBound = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan EndBound = TimeSpan.FromSeconds(2);

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void OutputArrivesThroughThePseudoConsole()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var output = new List<byte>();
        using var markerSeen = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        var exitCode = -1;
        using var pty = new PseudoConsoleProcess();
        pty.Output += chunk =>
        {
            lock (output)
            {
                output.AddRange(chunk.Span);
                if (CollectionsMarshal.AsSpan(output).IndexOf("histq-pty-marker"u8) >= 0) markerSeen.Set();
            }
        };
        pty.Exited += code =>
        {
            exitCode = code;
            exited.Set();
        };

        // The test host's own std handles are redirected by the runner: the output still comes through the console.
        // The caret keeps the marker out of the command line (a console title could echo it).
        pty.Start(Cmd, ["/c", "echo", "histq-pty^-marker"], Path.GetTempPath(), MinimalEnvironment(), 120, 30);

        Assert.True(markerSeen.Wait(StartBound, TestContext.Current.CancellationToken), "The marker never arrived.");
        Assert.True(exited.Wait(StartBound, TestContext.Current.CancellationToken), "Exited never came.");
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void DisposeEndsTheWholeTree()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var before = PingIds();
        var tree = new List<Process>();
        try
        {
            using var pty = new PseudoConsoleProcess();
            // A background ping that would outlive cmd, then a foreground one that keeps cmd alive until Dispose.
            pty.Start(Cmd, ["/c", "start", "/b", "ping.exe", "-n", "30", "127.0.0.1", "&", "ping.exe", "-n", "30", "127.0.0.1"],
                Path.GetTempPath(), MinimalEnvironment(), 120, 30);
            tree.Add(Process.GetProcessById(pty.ProcessId));
            HashSet<int> pings = [];
            Assert.True(SpinWait.SpinUntil(() => (pings = NewPingIds(before)).Count >= 2, StartBound), "The pings never started.");
            foreach (var id in pings) tree.Add(Process.GetProcessById(id));
            // Pin each handle while the process is alive, so the waits below never follow a reused id.
            foreach (var process in tree)
            {
                _ = process.SafeHandle;
                Assert.False(process.HasExited);
            }

            pty.Dispose();

            var deadline = Stopwatch.StartNew();
            foreach (var process in tree)
            {
                var left = Math.Max(0, (int)(EndBound - deadline.Elapsed).TotalMilliseconds);
                Assert.True(process.WaitForExit(left), $"Process {process.Id} outlived Dispose by {EndBound.TotalSeconds} s.");
            }
        }
        finally
        {
            foreach (var process in tree) process.Dispose();
        }
    }

    [Fact]
    public void WriteNeverBlocksWhileTheProgramDoesNotRead()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var pty = new PseudoConsoleProcess();
        // A foreground ping that reads no input for the whole test.
        pty.Start(Cmd, ["/c", "ping.exe", "-n", "30", "127.0.0.1"], Path.GetTempPath(), MinimalEnvironment(), 120, 30);
        var chunk = new byte[256 * 1024];
        Array.Fill(chunk, (byte)'x');

        var clock = Stopwatch.StartNew();
        var refused = 0;
        // 24 MiB: well past PseudoConsoleProcess.MaxQueuedInputBytes.
        for (var i = 0; i < 96; i++)
            if (!pty.Write(chunk)) refused++;

        Assert.True(clock.Elapsed < StartBound, $"Write blocked: 24 MiB took {clock.Elapsed.TotalSeconds:F1} s ({refused} refused).");
    }

    [Fact]
    public void CtrlCStopsARunningProgramEvenWhenTheLauncherIgnoresIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var output = new List<byte>();
        using var replying = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        // A launcher that ignores Ctrl+C (the VM's command runner did): its children inherit the attribute.
        Assert.True(SetConsoleCtrlHandler(0, true), "Could not set the ignore-Ctrl+C attribute.");
        try
        {
            using var pty = new PseudoConsoleProcess();
            pty.Output += chunk =>
            {
                lock (output)
                {
                    output.AddRange(chunk.Span);
                    // "TTL=" is in every reply line, in every language, and never in the console title.
                    if (CollectionsMarshal.AsSpan(output).IndexOf("TTL="u8) >= 0) replying.Set();
                }
            };
            pty.Exited += _ => exited.Set();
            pty.Start(Cmd, ["/c", "ping.exe", "-n", "30", "127.0.0.1"], Path.GetTempPath(), MinimalEnvironment(), 120, 30);
            Assert.True(replying.Wait(StartBound, TestContext.Current.CancellationToken), "ping never replied.");

            pty.Write([0x03]);

            // ping -n 30 runs for about 29 s unless Ctrl+C stops it.
            Assert.True(exited.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken),
                "Ctrl+C did not stop ping within 5 s.");
        }
        finally
        {
            SetConsoleCtrlHandler(0, false);
        }
    }

    [Fact]
    public void StartRefusesARelativeProgram()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        using var pty = new PseudoConsoleProcess();

        Assert.Throws<ArgumentException>(() =>
            pty.Start("cmd.exe", ["/c", "echo", "x"], Path.GetTempPath(), MinimalEnvironment(), 80, 24));

        Assert.Equal(0, pty.ProcessId);
    }

    /// <summary>The few variables cmd.exe and ping.exe need, copied from the test process.</summary>
    private static Dictionary<string, string> MinimalEnvironment()
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "SystemRoot", "PATH", "ComSpec", "TEMP", "TMP", "USERPROFILE" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value) environment[name] = value;
        }
        return environment;
    }

    private static HashSet<int> PingIds()
    {
        var processes = Process.GetProcessesByName("PING");
        try
        {
            return processes.Select(process => process.Id).ToHashSet();
        }
        finally
        {
            foreach (var process in processes) process.Dispose();
        }
    }

    private static HashSet<int> NewPingIds(HashSet<int> before)
    {
        var ids = PingIds();
        ids.ExceptWith(before);
        return ids;
    }

    /// <summary>With a null handler, sets (true) or clears (false) the process's ignore-Ctrl+C attribute.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(nint handler, [MarshalAs(UnmanagedType.Bool)] bool add);
}
