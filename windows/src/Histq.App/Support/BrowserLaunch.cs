// Ported from GitHubHTMLView.swift at 76522de (GitHubLinks, 406). Opens a web link in the default browser: only what
// WebLink.WebUri (Histq.Core) takes, http and https without userinfo; every other scheme and a URL with userinfo are
// dropped. NSWorkspace.open on the Mac, Windows.System.Launcher here (the URI goes to the http(s) handler as a URI,
// never through a command line).
//
// Windows-only QA rule (the VM has internet): with RecordOnly on (QA builds; set by the -HistqHtmlRun probe and by
// -HistqGitHubStub YES; the later hosts' stub flags must set it too) the URL is kept in Recorded for the probe JSON and
// no browser starts. Only links the user clicked come here, so the record holds nothing else.
using Histq.Core;
using Windows.System;

namespace Histq.App.Support;

internal static class BrowserLaunch
{
    /// <summary>Opens <paramref name="text"/> in the default browser when it is a web link
    /// (<see cref="WebLink.WebUri"/>); whether it was taken. The launch runs on its own; a browser that does not start
    /// is ignored, as on the Mac.</summary>
    public static bool Open(string? text)
    {
        if (WebLink.WebUri(text) is not { } uri)
            return false;
#if HISTQ_QA
        if (RecordOnly)
        {
            lock (s_recordedLock)
                s_recorded.Add(uri.AbsoluteUri);
            return true;
        }

        Interlocked.Increment(ref s_launched);
#endif
        _ = LaunchAsync(uri);
        return true;
    }

    private static async Task LaunchAsync(Uri uri)
    {
        try
        {
            await Launcher.LaunchUriAsync(uri);
        }
        catch (Exception)
        {
            // Expected (no handler, the shell refusing): nothing opens, as when NSWorkspace.open fails.
        }
    }

#if HISTQ_QA
    private static readonly object s_recordedLock = new();
    private static readonly List<string> s_recorded = [];

    /// <summary>QA builds: set by the <c>-HistqHtmlRun</c> probe and by <c>-HistqGitHubStub YES</c> (the later hosts'
    /// stub flags must set it too); links are recorded (<see cref="Recorded"/>) and no browser starts. Off by default,
    /// so a Debug build used by hand still opens links.</summary>
    public static bool RecordOnly { get; set; }

    private static int s_launched;

    /// <summary>QA builds: how many links went to the default browser (none while <see cref="RecordOnly"/> is on).</summary>
    public static int Launched => Volatile.Read(ref s_launched);

    /// <summary>QA builds: the links taken while <see cref="RecordOnly"/> was on, oldest first.</summary>
    public static IReadOnlyList<string> Recorded
    {
        get
        {
            lock (s_recordedLock)
                return [.. s_recorded];
        }
    }
#endif
}
