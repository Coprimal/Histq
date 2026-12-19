// Security: the terminal's shell is only ever an absolute local-drive `.exe`. A relative name, an empty PATH entry, the
// current folder, a UNC entry and a non-`.exe` are never chosen even when a file "exists" there; the installed
// PowerShell 7 beats a PATH one; the fallback is the absolute Windows PowerShell path; a bad custom path is an error.
namespace Histq.Core.Tests;

public sealed class TerminalShellTests
{
    private const string SystemRoot = @"C:\Windows";
    private const string ProgramFiles = @"C:\Program Files";
    private const string WindowsPowerShell = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    private static TerminalShellResult Login(Func<string, bool> fileExists, string? path) =>
        TerminalShell.Resolve("", fileExists, path, SystemRoot, ProgramFiles);

    // Every candidate "exists" except the install folder's: hostile PATH entries still lose to the fallback.
    [Fact]
    public void RelativeEmptyCurrentFolderAndUncPathEntriesAreNeverChosen()
    {
        var result = Login(
            path => !path.StartsWith(ProgramFiles, StringComparison.OrdinalIgnoreCase),
            @";.;bin;C:tools;\tools;\\server\share;\\?\C:\x;C:\x:stream");

        Assert.Equal(WindowsPowerShell, result.Shell?.ExePath);
        Assert.Equal(["-NoLogo"], result.Shell!.Arguments);
        Assert.Equal("Windows PowerShell", result.Shell.DisplayName);
    }

    [Fact]
    public void InstalledPwshBeatsAPathPwsh()
    {
        var result = Login(_ => true, @"C:\Users\me\bin;C:\Tools");

        Assert.Equal(@"C:\Program Files\PowerShell\7\pwsh.exe", result.Shell?.ExePath);
        Assert.Equal("PowerShell 7", result.Shell!.DisplayName);
    }

    // Security: a pwsh.exe on a network, removable or subst drive is not trusted; Windows PowerShell wins instead.
    [Theory]
    [InlineData(false, @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe")]
    [InlineData(true, @"X:\Tools\pwsh.exe")]
    public void PwshOnAnotherDriveIsUsedOnlyWhenTheDriveIsPlainAndFixed(bool plain, string expected)
    {
        var result = TerminalShell.Resolve(
            "", path => path == @"X:\Tools\pwsh.exe", @"X:\Tools", SystemRoot, ProgramFiles, letter => plain || letter != 'X');

        Assert.Equal(expected, result.Shell?.ExePath);
    }

    [Fact]
    public void PathPwshIsTheFallbackWhenNotInstalled()
    {
        var result = Login(path => path == @"C:\Tools\pwsh.exe", @"""C:\Tools\""");

        Assert.Equal(@"C:\Tools\pwsh.exe", result.Shell?.ExePath);
    }

    [Fact]
    public void FallbackIsTheAbsoluteWindowsPowerShellPath() =>
        Assert.Equal(WindowsPowerShell, Login(_ => false, null).Shell?.ExePath);

    [Fact]
    public void EmptyRootsNeverGiveARelativePath()
    {
        var result = TerminalShell.Resolve("", _ => true, null, "", "");

        Assert.Null(result.Shell);
        Assert.Equal(TerminalShell.NoWindowsPowerShellError, result.Error);
    }

    [Fact]
    public void CustomExeIsUsedWithItsArguments()
    {
        var result = TerminalShell.Resolve(
            @"  C:\Program Files\Git\bin\BASH.EXE ", _ => true, null, SystemRoot, ProgramFiles);

        Assert.Equal(@"C:\Program Files\Git\bin\BASH.EXE", result.Shell?.ExePath);
        Assert.Equal(["--login", "-i"], result.Shell!.Arguments);
        Assert.Equal("Git Bash", result.Shell.DisplayName);
    }

    [Theory]
    [InlineData("bash.exe", "Enter an absolute path.")]
    [InlineData(@".\cmd.exe", "Enter an absolute path.")]
    [InlineData(@"\\server\share\bash.exe", "Enter an absolute path.")]
    [InlineData(@"\\?\C:\Windows\System32\cmd.exe", "Enter an absolute path.")]
    [InlineData(@"C:\x\run.cmd", @"C:\x\run.cmd is not an executable file.")]
    [InlineData(@"C:\x\a.txt:b.exe", @"C:\x\a.txt:b.exe is not an executable file.")]
    [InlineData(@"C:\x\missing.exe", @"C:\x\missing.exe is not an executable file.")]
    public void BadCustomPathGivesTheErrorText(string custom, string error)
    {
        var result = TerminalShell.Resolve(
            custom, path => !path.EndsWith("missing.exe", StringComparison.Ordinal), null, SystemRoot, ProgramFiles);

        Assert.Null(result.Shell);
        Assert.Equal(error, result.Error);
    }
}
