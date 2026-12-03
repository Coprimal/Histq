using Windows.Win32;
using Windows.Win32.System.Diagnostics.Debug;

// Not Histq.Platform.System: that namespace would hide System for every System.-qualified name under Histq.Platform.
namespace Histq.Platform.SystemServices;

/// <summary>
/// The process's error mode, which every process Histq starts inherits (git, Explorer, any launcher added later) and
/// the processes they start in turn.
/// </summary>
public static class ErrorDialogs
{
    /// <summary>
    /// Adds SEM_FAILCRITICALERRORS to the process's error mode, keeping its other flags: a git process stopped while one
    /// of its children is still starting (Cancel kills the whole tree, its console with it) makes that child fail with
    /// 0xc0000142, which Windows otherwise reports in an "Application Error" box. The failure itself still reaches
    /// git as the child's exit code.
    /// </summary>
    public static void SuppressCriticalErrorBoxes()
    {
        var mode = (THREAD_ERROR_MODE)PInvoke.GetErrorMode();
        PInvoke.SetErrorMode(mode | THREAD_ERROR_MODE.SEM_FAILCRITICALERRORS);
    }
}
