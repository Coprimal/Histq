#if HISTQ_QA
// The canned pages of -HistqHtmlRun (QaHtmlRun): Histq's timeline markup around made-up comment bodies, with the
// timeline stylesheet. Stylesheet ported from GitHubHTMLView.swift at 76522de (HostedHTML.stylesheet, 457-622): the
// rules are the Mac's; its colors come from the Mac's Palette and system colors in the dark appearance, here fixed dark
// constants (the real port builds them from the Windows palette in phase 7), and the monospace stack adds the Windows
// fonts. Markup shapes ported from PRTimelineView.swift at 76522de (item 1121-1158, thread 1094-1115, the header's
// tools 940-1010, the description's reaction slot 1416). Every text is made up; nothing comes from a host.
using System.Globalization;
using System.Text;

namespace Histq.App;

/// <summary>One canned page: its key, its body's markup and how many slots the measuring script should find on it
/// (the timeline's own ids, outside <c>.body</c>, shown).</summary>
internal sealed record QaCannedPage(string Key, string Html, int ExpectedSlots);

/// <summary>The canned pages of <c>-HistqHtmlRun</c> (QA builds only).</summary>
internal static class QaHtmlPages
{
    /// <summary>The hostile page's big link; a real click on it is the probe's link check.</summary>
    public const string QaLinkUrl = "https://example.com/qa-link";

    /// <summary>The hostile page's key.</summary>
    public const string HostileKey = "hostile";

    /// <summary>The hostile page's <c>&lt;base href&gt;</c>, which <c>base-uri 'none'</c> must ignore.</summary>
    public const string BaseAttackUrl = "https://attacker.example/";

    /// <summary>The element id of the hostile page's relative link, which must still resolve on the page's
    /// origin.</summary>
    public const string RelativeLinkId = "qa-relative";

    /// <summary>The 2.5 MB page's last block: a solid band of this color, its element id <see cref="EndId"/>.</summary>
    public const string EndId = "qa-end";

    /// <summary>The size the 2.5 MB page reaches at least (UTF-8 bytes of its body), past NavigateToString's 2 MB.</summary>
    public const int BigBytes = 2_621_440 + 65_536;

    private const string Background = "rgba(30, 30, 30, 1.000)";
    private const string Text = "rgba(228, 228, 228, 1.000)";
    private const string Secondary = "rgba(255, 255, 255, 0.550)";
    private const string Border = "rgba(255, 255, 255, 0.120)";
    private const string Header = "rgba(255, 255, 255, 0.050)";
    private const string Code = "rgba(255, 255, 255, 0.080)";
    private const string Link = "rgba(76, 154, 255, 1.000)";
    private const string PinnedFill = "rgba(76, 154, 255, 0.080)";
    private const string Added = "rgba(63, 185, 80, 1.000)";
    private const string Removed = "rgba(248, 81, 73, 1.000)";
    private const string AddedFill = "rgba(46, 160, 67, 0.150)";
    private const string RemovedFill = "rgba(248, 81, 73, 0.150)";
    private const string Number = "rgba(255, 255, 255, 0.350)";
    private const string Outdated = "rgba(210, 153, 34, 1.000)";
    private const string Mono = "ui-monospace, \"SF Mono\", Menlo, \"Cascadia Mono\", Consolas, monospace";
    private const string AddedMark = "rgba(63, 185, 80, 0.300)";
    private const string RemovedMark = "rgba(248, 81, 73, 0.300)";
    private const string Skeleton = "rgba(255, 255, 255, 0.080)";

    /// <summary>The probe's own rules after the timeline's: every slot a solid fill of #00ff00 (the paint check finds a
    /// slot by it, as the Mac's <c>-HistqSlotProbe</c> outlines them), the 2.5 MB page's end band (#ff00ff, 240 px), the
    /// hostile page's big link and its filler.</summary>
    public const string ProbeStylesheet =
        "[data-slot] { background: #00ff00; } "
        + ".qa-end { height: 240px; background: #ff00ff; } "
        + ".qa-link { display: block; margin: 16px 0 24px; padding: 28px 24px; font-size: 32px; font-weight: 700; "
        + "line-height: 40px; border: 2px solid " + Link + "; border-radius: 10px; } "
        + ".qa-tall { height: 3200px; border-top: 1px solid " + Border + "; } ";

    /// <summary>The timeline's stylesheet (HostedHTML.stylesheet) and the probe's rules.</summary>
    public static readonly string Stylesheet = $$"""
        html, body { margin: 0; padding: 0; overflow: hidden; background: {{Background}}; color: {{Text}};
          font: 13px/1.5 -apple-system, system-ui, sans-serif; -webkit-font-smoothing: antialiased; }
        body { padding: 2px 0 10px; overflow-wrap: anywhere; }
        a { color: {{Link}}; text-decoration: none; } a:hover { text-decoration: underline; }
        p, ul, ol, pre, blockquote, table { margin: 0 0 8px; } .body > :last-child { margin-bottom: 0; }
        h1, h2, h3, h4 { margin: 12px 0 6px; line-height: 1.25; } h1 { font-size: 1.4em; } h2 { font-size: 1.25em; }
        code, pre { font: 12px {{Mono}}; background: {{Code}}; border-radius: 6px; }
        code { padding: 1px 4px; } pre { padding: 8px 10px; white-space: pre-wrap; }
        pre code { padding: 0; background: none; }
        blockquote { margin-left: 0; padding-left: 10px; border-left: 3px solid {{Border}}; color: {{Secondary}}; }
        table { border-collapse: collapse; } td, th { border: 1px solid {{Border}}; padding: 4px 8px; }
        .body table { display: block; overflow-x: auto; } .body td, .body th { overflow-wrap: break-word; }
        .body .suggestion, .body .js-suggested-changes-blob { border: 1px solid {{Border}}; border-radius: 6px;
          margin: 0 0 8px; overflow: hidden; font: 12px/18px {{Mono}}; }
        .body .suggestion-head, .body .js-suggested-changes-blob > div:first-child { padding: 3px 10px;
          color: {{Secondary}}; font: 12px/18px -apple-system, system-ui, sans-serif;
          border-bottom: 1px solid {{Border}}; }
        .body .suggestion > .del, .body .suggestion > .add { position: relative; min-height: 18px;
          padding: 0 10px 0 24px; white-space: pre-wrap; tab-size: 4; }
        .body .suggestion > .del { background: {{RemovedFill}}; } .body .suggestion > .add { background: {{AddedFill}}; }
        .body .suggestion > .del::before, .body .suggestion > .add::before { position: absolute; left: 9px; }
        .body .suggestion > .del::before { content: "−"; color: {{Removed}}; }
        .body .suggestion > .add::before { content: "+"; color: {{Added}}; }
        .body .js-suggested-changes-blob .blob-wrapper { overflow-x: auto; }
        .body .js-suggested-changes-blob table { display: table; width: 100%; margin: 0; }
        .body .js-suggested-changes-blob td { border: 0; padding: 0 8px; vertical-align: top; }
        .body .js-suggested-changes-blob .blob-num { width: 1px; text-align: right; color: {{Number}};
          font-size: 11px; user-select: none; }
        .body .js-suggested-changes-blob .blob-num::before { content: attr(data-line-number); }
        .body .js-suggested-changes-blob .blob-code-inner { white-space: pre-wrap; tab-size: 4; }
        .body .js-suggested-changes-blob .blob-code-deletion,
        .body .js-suggested-changes-blob .blob-num-deletion { background: {{RemovedFill}}; }
        .body .js-suggested-changes-blob .blob-code-addition,
        .body .js-suggested-changes-blob .blob-num-addition { background: {{AddedFill}}; }
        .body .js-suggested-changes-blob .blob-code-deletion .x { background: {{RemovedMark}}; }
        .body .js-suggested-changes-blob .blob-code-addition .x { background: {{AddedMark}}; }
        .body .js-apply-changes:empty { display: none; } .body code.language-suggestion { color: {{Added}}; }
        img { max-width: 100%; } hr { border: 0; border-top: 1px solid {{Border}}; }
        .item { border: 1px solid {{Border}}; border-radius: 10px; margin: 0 0 10px; overflow: hidden; }
        .item.desc { margin-bottom: 0; } .item.bare { border: 0; border-radius: 0; }
        .item.bare > .body { padding: 0 0 4px; }
        .day { font-weight: 600; color: {{Text}}; margin: 14px 0 8px; } .day:first-child { margin-top: 2px; }
        .pinned { border-top: 1px solid {{Border}}; background: {{PinnedFill}}; padding: 8px 10px 10px; }
        .pin-by { color: {{Link}}; font-size: 12px; font-weight: 600; margin-bottom: 4px; }
        .pin-by b { font-weight: 600; } .pin-head { color: {{Secondary}}; font-size: 12px; margin-bottom: 4px; }
        .pin-head b { color: {{Text}}; } .item.pinned-item { border-color: {{Link}}; }
        .pin-tag { color: {{Secondary}}; } .pin-tag b { font-weight: 500; } .pinned > .body { padding: 0; }
        .head { background: {{Header}}; padding: 6px 10px; color: {{Secondary}}; display: flex; gap: 6px;
          align-items: baseline; flex-wrap: wrap; }
        .head b { color: {{Text}}; font-weight: 600; } .head .date { margin-left: auto; }
        .body { padding: 8px 10px; } .empty { color: {{Secondary}}; font-style: italic; } .plain { white-space: pre-wrap; }
        .badge { font-weight: 600; } .approved { color: {{Added}}; } .changes { color: {{Removed}}; }
        .slot-avatar { flex: none; align-self: center; width: 20px; height: 20px; }
        .slot-reply { height: 44px; } .slot-reply.stack { height: 80px; }
        .threads { padding: 0 10px 10px; } .threads.loose { padding: 0; }
        .thread { border: 1px solid {{Border}}; border-radius: 8px; margin-top: 8px; overflow: hidden; }
        .loose .thread { margin: 0 0 10px; }
        .thread-head { display: flex; align-items: center; gap: 6px; padding: 5px 10px; background: {{Header}};
          color: {{Secondary}}; white-space: nowrap; }
        .thread:not(.collapsed) > .thread-head { border-bottom: 1px solid {{Border}}; }
        .thread.collapsed > :not(.thread-head) { display: none; }
        .slot-chevron { flex: none; width: 16px; height: 16px; }
        .path { display: flex; min-width: 0; font: 12px {{Mono}}; color: {{Text}}; }
        .path .folder { flex-shrink: 1000; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
        .path .file { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
        .lines { flex: none; }
        .cap { flex: none; font-size: 11px; line-height: 16px; padding: 0 7px; border: 1px solid {{Border}};
          border-radius: 9px; } .cap.outdated { color: {{Outdated}}; }
        .cap.resolved { color: {{Added}}; border-color: {{Added}}; background: {{AddedFill}}; font-weight: 600; }
        .cap.pending { color: {{Outdated}}; border-color: {{Outdated}}; font-weight: 600; }
        .excerpt { width: 100%; margin: 0; border-collapse: collapse; font: 12px/18px {{Mono}}; }
        .excerpt td { border: 0; padding: 0; vertical-align: top; }
        .excerpt .num { width: 1px; padding: 0 8px; text-align: right; color: {{Number}}; font-size: 11px;
          white-space: nowrap; user-select: none; }
        .excerpt .sign { width: 14px; text-align: center; user-select: none; }
        .excerpt .code { padding-right: 10px; white-space: pre-wrap; tab-size: 4; }
        .excerpt .add td { background: {{AddedFill}}; } .excerpt .add .sign { color: {{Added}}; }
        .excerpt .del td { background: {{RemovedFill}}; } .excerpt .del .sign { color: {{Removed}}; }
        .comment { padding: 8px 10px; border-top: 1px solid {{Border}}; }
        .excerpt-wait { padding: 5px 10px 0; } .excerpt-wait span { display: block; height: 8px; width: 60%;
          margin-bottom: 10px; border-radius: 4px; background: {{Skeleton}}; }
        .excerpt-wait span:nth-child(odd) { width: 40%; } .excerpt-wait span:last-child { margin-bottom: 5px; }
        .excerpt + .comment, .excerpt-wait + .comment, .thread-head + .comment { border-top: 0; }
        .comment-head { display: flex; gap: 6px; align-items: baseline; color: {{Secondary}}; }
        .comment-head b { color: {{Text}}; font-weight: 600; } .comment-head .date { margin-left: auto; }
        .comment > .body { padding: 4px 0 0 26px; }
        .thread .slot-reply, .item > .slot-reply { margin: 0 10px 8px 36px; }
        .item.collapsed > :not(.head) { display: none; } .head .slot-chevron { align-self: center; }
        .slot-menu, .slot-add { flex: none; align-self: center; width: 18px; height: 18px; }
        .slot-add.like { width: 46px; }
        .slot-chips { flex: none; align-self: center; height: 22px; }
        .slot-chips.fill { flex: 1 1 auto; min-width: 0; margin-left: 8px; }
        .slot-sugg { height: 28px; } .item > .slot-sugg { margin: 0 10px 8px; }
        .comment > .slot-sugg { margin: 6px 0 0 26px; }
        .gl .date + .slot-chips { margin-left: auto; }
        .slot-menu.pair { width: 42px; }
        .slot-show { flex: none; align-self: center; width: 40px; height: 18px; }
        .hidden-as { font-style: italic; flex: 1 1 0; min-width: 0; overflow: hidden; text-overflow: ellipsis;
          white-space: nowrap; }
        .item.minimized:not(:has(> .head .slot-show.open)) > :not(.head),
        .comment.minimized:not(:has(> .comment-head .slot-show.open)) > :not(.comment-head) { display: none; }
        .slot-edit { display: none; } .slot-edit.open { display: block; height: 120px; }
        .item > .slot-edit { margin: 0 10px; } .comment > .slot-edit { margin: 0 0 0 26px; }
        .body:has(+ .slot-edit.open) { display: none; }
        .slot-react { height: 22px; } .item > .slot-react { margin: 0 10px 8px; }
        .comment > .slot-react { margin: 6px 0 0 26px; }
        .replies { margin: 0 10px 8px 19px; border-left: 2px solid {{Border}}; }
        .replies .replies { margin: 0 0 0 21px; } .thread > .replies { margin: 0 0 0 19px; }
        .replies > .comment { border-top: 0; padding: 4px 10px 6px 12px; }
        .handle { color: {{Secondary}}; font-weight: 400; }
        .gl .head .date, .gl .comment-head .date { margin-left: 0; }
        .gl .date + .slot-add, .gl .date + .slot-menu { margin-left: auto; }
        .head .date.near, .comment-head .date.near { margin-left: 0; }
        .tools { margin-left: auto; display: flex; gap: 6px; align-items: center; align-self: center; flex: none; }
        .role { font-size: 11px; line-height: 16px; padding: 0 7px; border-radius: 9px; background: none;
          border: 0.5px solid {{Secondary}}; color: {{Text}}; font-weight: 500; }
        .resolved-line { background: {{Header}}; color: {{Secondary}}; font-size: 12px; padding: 0 10px 6px 36px; }
        .resolved-line b { color: {{Text}}; font-weight: 600; }
        .snippet { padding: 8px 10px 0; } .snippet .thread { margin-top: 0; }
        .fold { border-top: 1px solid {{Border}}; }
        .summary { position: relative; display: flex; align-items: center; gap: 6px; padding: 6px 10px 6px 34px;
          color: {{Secondary}}; }
        .summary > .slot-chevron { position: absolute; left: 0; top: 0; right: 0; bottom: 0; width: auto;
          height: auto; }
        .summary b { color: {{Text}}; font-weight: 600; } .summary .count { color: {{Link}}; }
        .folded { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
        .fold.collapsed > .replies, .fold.collapsed > .slot-reply, .fold.collapsed .open,
        .fold:not(.collapsed) .folded { display: none; }
        .fold > .replies { margin-top: 4px; } .fold > .slot-reply, .item.gl > .slot-reply { margin: 0 10px 8px 36px; }
        .rail { margin-left: 10px; padding-left: 14px; border-left: 2px solid {{Border}}; }
        .event { position: relative; margin: 0 0 10px; padding: 2px 0; color: {{Secondary}}; }
        .event .dot { position: absolute; left: -20px; top: 8px; width: 8px; height: 8px; border-radius: 50%;
          background: {{Secondary}}; box-shadow: 0 0 0 3px {{Background}}; }
        .event b { color: {{Text}}; font-weight: 600; }
        .event .body { display: inline; padding: 0; } .event .body > p { display: inline; margin: 0; }
        .event .date { margin-left: 4px; }
        .event .detail { margin: 6px 0 2px; } .event .detail p { margin: 0; } .event .detail .task.done { color: {{Secondary}}; }
        .event .body > ul { display: inline-block; width: 100%; box-sizing: border-box; vertical-align: top;
          margin: 2px 0; padding-left: 20px; } .event li { margin: 1px 0; }
        .event a code { background: none; padding: 0; color: inherit; }
        """ + ProbeStylesheet;

    private static readonly string[] Logins = ["qa-author", "qa-reviewer", "qa-bot", "qa-maintainer", "qa-guest"];

    private static readonly string[] Sentences =
    [
        "The parser now keeps the original line endings, so a round trip through the editor leaves the file untouched.",
        "This moves the cache key into the request type and drops the second lookup on every page load.",
        "Could the retry wait for the server's hint instead of a fixed second? The tests already cover both paths.",
        "Renamed the helper to say what it returns; the call sites read better and nothing else changes.",
        "The last commit splits the long method in two and keeps the behaviour the same, see the new test rows.",
        "A follow-up will handle the empty state; this one only fixes the crash when the list has a single entry.",
    ];

    /// <summary>A few comments.</summary>
    public static QaCannedPage Small()
    {
        var page = new Builder();
        page.Description(1);
        page.Day("Monday, Nov 30");
        for (int n = 1; n <= 3; n++)
            page.Comment(n, Paragraphs(n, 1), extraBody: "");
        return page.Done("small");
    }

    /// <summary>A pull request like Coprimal/histq-deep-demo PR #2: about 30 timeline items, reviews with threads,
    /// general threads, events, and one slot-like element inside a body (never measured).</summary>
    public static QaCannedPage PrLike()
    {
        var page = new Builder();
        page.Description(3);
        for (int day = 0; day < 5; day++)
        {
            page.Day(string.Create(CultureInfo.InvariantCulture, $"Day {day + 1}, Nov {20 + day}"));
            page.Events(day, 2);
            page.Comment(100 + day, Paragraphs(day, 2),
                extraBody: day == 1
                    ? "<p>Quoted from the review: <span data-slot=\"avatar-c999999\">a slot-like span inside a body</span></p>"
                    : "");
            page.Review(200 + day, day, threads: day % 2 == 0 ? 2 : 1);
            page.GeneralThread(300 + day, Paragraphs(day + 1, 1));
            if (day % 2 == 1)
            {
                page.Comment(400 + day, Paragraphs(day + 2, 3), extraBody: CodeBlock(day, 6));
            }
        }

        return page.Done("prlike");
    }

    /// <summary>
    /// A page of at least <see cref="BigBytes"/> of comments with slots (markup-heavy bodies, as a host's highlighted
    /// code is), its last slot the last comment's reaction row right before the end band (<see cref="EndId"/>).
    /// </summary>
    public static QaCannedPage Big()
    {
        var page = new Builder();
        page.Description(2);
        int n = 0;
        while (page.Length < BigBytes)
        {
            if (n % 40 == 0)
                page.Day(string.Create(CultureInfo.InvariantCulture, $"Week {n / 40 + 1}"));
            page.Comment(1000 + n, Paragraphs(n, 1), extraBody: CodeBlock(n, 8));
            n++;
        }

        page.Raw("<div class=\"" + EndId + "\" id=\"" + EndId + "\"></div>");
        return page.Done("big");
    }

    /// <summary>
    /// Everything a page must not do: a remote image, an inline script, inline event handlers, an iframe, a meta
    /// refresh, a remote stylesheet, <c>@import</c> and <c>url()</c>, DNS prefetch, preconnect and prefetch hints, a
    /// <c>&lt;base href&gt;</c> to another host (with a relative link it would retarget), <c>file:</c> and
    /// <c>javascript:</c> links; every load it names goes to <c>http://127.0.0.1:&lt;port&gt;/</c>, the probe's own
    /// loopback listener (<paramref name="port"/>), which counts the connections that got past the view. The big
    /// "QA LINK" near the top (a real click on it is recorded, never launched), no slot anywhere, and enough height to
    /// scroll.
    /// </summary>
    public static QaCannedPage Hostile(int port)
    {
        string loopback = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/");
        var page = new Builder();
        page.Raw("<a class=\"qa-link\" href=\"" + QaLinkUrl + "\">QA LINK</a>");
        page.Raw("<section class=\"item\"><div class=\"body\">"
            + "<base href=\"" + BaseAttackUrl + "\">"
            + "<link rel=dns-prefetch href=" + loopback + "dns-prefetch>"
            + "<link rel=preconnect href=" + loopback + "preconnect>"
            + "<link rel=prefetch href=" + loopback + "prefetch.html>"
            + "<p><img src=" + loopback + "x.png alt=\"remote image\"></p>"
            + "<p><img src=\"" + loopback + "y.png\" alt=\"handler image\" "
            + "onerror=\"document.documentElement.setAttribute('data-ran','1')\" "
            + "onload=\"document.documentElement.setAttribute('data-ran','1')\"></p>"
            + "<script>document.title='SCRIPT RAN';document.documentElement.setAttribute('data-ran','1')</script>"
            + "<div onmouseover=\"document.documentElement.setAttribute('data-ran','1')\">hover handler</div>"
            + "<iframe src=" + loopback + "frame.html></iframe>"
            + "<meta http-equiv=refresh content=\"0;url=" + loopback + "refresh.html\">"
            + "<link rel=stylesheet href=" + loopback + "x.css>"
            + "<style>@import url(" + loopback + "import.css); .qa-bg { background: url(" + loopback + "bg.png); }"
            + "</style><div class=\"qa-bg\">remote background</div>"
            + "<p><a href=\"file:///C:/Windows/win.ini\">file link</a> <a href=\"javascript:alert(1)\">script link</a> "
            + "<a id=\"" + RelativeLinkId + "\" href=\"qa/relative\">relative link</a></p>"
            + "</div></section>");
        page.Raw("<div class=\"qa-tall\"></div>");
        return page.Done(HostileKey);
    }

    /// <summary>The kinds of the leak diagnostic's pages (<see cref="Leak"/>): each hostile element kind that names a
    /// load, then a control page that names none.</summary>
    public static readonly IReadOnlyList<string> LeakKinds =
    [
        "img", "link-stylesheet", "@import", "url()", "iframe", "meta-refresh", "dns-prefetch", "preconnect", "prefetch",
        "control",
    ];

    /// <summary>A small page with one element of <paramref name="kind"/> (<see cref="LeakKinds"/>), its load at
    /// <c>http://127.0.0.1:&lt;port&gt;/</c> (the diagnostic's own listener on <paramref name="port"/>); no slot.
    /// </summary>
    public static QaCannedPage Leak(string kind, int port)
    {
        string loopback = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/");
        string markup = kind switch
        {
            "img" => "<p><img src=" + loopback + "img.png alt=\"image\"></p>",
            "link-stylesheet" => "<link rel=stylesheet href=" + loopback + "link.css>",
            "@import" => "<style>@import url(" + loopback + "import.css);</style>",
            "url()" => "<style>.qa-bg { background: url(" + loopback + "bg.png); }</style>"
                + "<div class=\"qa-bg\">background</div>",
            "iframe" => "<iframe src=" + loopback + "frame.html></iframe>",
            "meta-refresh" => "<meta http-equiv=refresh content=\"0;url=" + loopback + "refresh.html\">",
            "dns-prefetch" => "<link rel=dns-prefetch href=" + loopback + "dns-prefetch>",
            "preconnect" => "<link rel=preconnect href=" + loopback + "preconnect>",
            "prefetch" => "<link rel=prefetch href=" + loopback + "prefetch.html>",
            "control" => string.Empty,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not a leak kind"),
        };
        var page = new Builder();
        page.Raw("<section class=\"item\"><div class=\"body\"><p>leak diagnostic</p>" + markup + "</div></section>");
        return page.Done("leak-" + kind);
    }

    /// <summary><paramref name="count"/> paragraphs of made-up text.</summary>
    private static string Paragraphs(int seed, int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            text.Append("<p>");
            for (int s = 0; s < 3; s++)
            {
                if (s > 0)
                    text.Append(' ');
                text.Append(Sentences[(seed + i * 3 + s) % Sentences.Length]);
            }

            text.Append(" See <a href=\"https://example.com/blob/main/Sources/File").Append(seed % 17)
                .Append(".swift#L").Append(10 + seed % 90).Append("\">File").Append(seed % 17).Append(".swift</a>.</p>");
        }

        return text.ToString();
    }

    /// <summary>A code block marked up as a host's highlighter does (many spans per line).</summary>
    private static string CodeBlock(int seed, int lines)
    {
        var code = new StringBuilder(
            "<div class=\"highlight highlight-source-swift notranslate position-relative overflow-auto\" dir=\"auto\"><pre>");
        for (int line = 0; line < lines; line++)
        {
            int k = seed + line;
            code.Append("<span class=\"pl-k\">let</span> <span class=\"pl-s1\">value")
                .Append(k % 97).Append("</span> <span class=\"pl-c1\">=</span> <span class=\"pl-en\">compute</span>(")
                .Append("<span class=\"pl-s1\">items</span>, <span class=\"pl-c1\">count</span>: <span class=\"pl-c1\">")
                .Append(k % 13).Append("</span>, <span class=\"pl-c1\">label</span>: <span class=\"pl-s\"><span class=\"pl-pds\">")
                .Append("\"</span>row-").Append(k % 31).Append("<span class=\"pl-pds\">\"</span></span>) ")
                .Append("<span class=\"pl-c\"><span class=\"pl-c\">//</span> step ").Append(line + 1).Append("</span>\n");
        }

        code.Append("</pre></div>");
        return code.ToString();
    }

    /// <summary>The page's markup with its slots counted.</summary>
    private sealed class Builder
    {
        private readonly StringBuilder _html = new();
        private int _slots;

        public int Length => _html.Length;

        public void Raw(string html) => _html.Append(html);

        public QaCannedPage Done(string key) => new(key, _html.ToString(), _slots);

        public void Day(string title) => _html.Append("<div class=\"day\">").Append(title).Append("</div>");

        /// <summary>The description: avatar-d, cpen-d, cmenu-d and its reaction row creact-d.</summary>
        public void Description(int paragraphs)
        {
            _html.Append("<section class=\"item desc\"><div class=\"head\">").Append(Slot("span", "slot-avatar", "avatar-d"))
                .Append("<b>qa-author</b> opened this pull request <span class=\"date near\">Nov 20</span><span class=\"tools\">")
                .Append(Slot("span", "slot-menu", "cpen-d")).Append(Slot("span", "slot-menu", "cmenu-d"))
                .Append("</span></div><div class=\"body\">").Append(Paragraphs(0, paragraphs)).Append("</div>")
                .Append(Slot("div", "slot-react", "creact-d")).Append("</section>");
        }

        /// <summary>A general comment: avatar-i, cadd-g, cmenu-g in its header, its reaction row creact-g after the
        /// body (the page's last slot when it is the last comment).</summary>
        public void Comment(int id, string paragraphs, string extraBody)
        {
            string n = id.ToString(CultureInfo.InvariantCulture);
            _html.Append("<section class=\"item\"><div class=\"head\">").Append(Slot("span", "slot-avatar", "avatar-i" + n))
                .Append("<b>").Append(Logins[id % Logins.Length]).Append("</b> commented <span class=\"date near\">")
                .Append(1 + id % 23).Append(" h ago</span><span class=\"tools\">")
                .Append(Slot("span", "slot-add", "cadd-g" + n)).Append(Slot("span", "slot-menu", "cmenu-g" + n))
                .Append("</span></div><div class=\"body\">").Append(paragraphs).Append(extraBody).Append("</div>")
                .Append(Slot("div", "slot-react", "creact-g" + n)).Append("</section>");
        }

        /// <summary>A review with <paramref name="threads"/> review threads (chevron, comments, a reply, reply slot).</summary>
        public void Review(int id, int seed, int threads)
        {
            string n = id.ToString(CultureInfo.InvariantCulture);
            bool approved = seed % 2 == 0;
            _html.Append("<section class=\"item\"><div class=\"head\">").Append(Slot("span", "slot-avatar", "avatar-r" + n))
                .Append("<b>qa-reviewer</b> <span class=\"badge ").Append(approved ? "approved\">approved" : "changes\">requested changes")
                .Append("</span> these changes <span class=\"date near\">").Append(2 + seed).Append(" h ago</span></div>")
                .Append("<div class=\"body\">").Append(Paragraphs(seed + 4, 1)).Append("</div><div class=\"threads\">");
            for (int t = 0; t < threads; t++)
            {
                string thread = (id * 10 + t).ToString(CultureInfo.InvariantCulture);
                string first = (id * 100 + t * 2).ToString(CultureInfo.InvariantCulture);
                string reply = (id * 100 + t * 2 + 1).ToString(CultureInfo.InvariantCulture);
                _html.Append("<div class=\"thread\" id=\"thread-").Append(thread).Append("\"><div class=\"thread-head\">")
                    .Append(Slot("span", "slot-chevron", "chevron-" + thread))
                    .Append("<span class=\"path\"><span class=\"folder\">Sources/App/Feature/</span><span class=\"file\">File")
                    .Append(t).Append(".swift</span></span><span class=\"lines\">L12-L14</span>")
                    .Append(t == 1 ? "<span class=\"cap outdated\">Outdated</span>" : "").Append("</div>")
                    .Append("<table class=\"excerpt\"><tr class=\"del\"><td class=\"num\">12</td><td class=\"sign\">-</td>")
                    .Append("<td class=\"code\">let total = items.count</td></tr><tr class=\"add\"><td class=\"num\">12</td>")
                    .Append("<td class=\"sign\">+</td><td class=\"code\">let total = items.reduce(0) { $0 + $1.size }</td></tr>")
                    .Append("<tr><td class=\"num\">13</td><td class=\"sign\"></td><td class=\"code\">return total</td></tr></table>");
                AppendThreadComment(first, seed + t, "qa-reviewer");
                _html.Append("<div class=\"replies\">");
                AppendThreadComment(reply, seed + t + 1, "qa-author");
                _html.Append("</div>").Append(Slot("div", "slot-reply", "reply-" + thread)).Append("</div>");
            }

            _html.Append("</div></section>");
        }

        /// <summary>A resolvable general thread: gchevron, its comment's slots, greply.</summary>
        public void GeneralThread(int id, string paragraphs)
        {
            string n = id.ToString(CultureInfo.InvariantCulture);
            _html.Append("<section class=\"item\" id=\"gthread-").Append(n).Append("\"><div class=\"head\">")
                .Append(Slot("span", "slot-chevron", "gchevron-" + n)).Append(Slot("span", "slot-avatar", "avatar-i" + n))
                .Append("<b>qa-maintainer</b> commented <span class=\"cap resolved\">✓ Resolved</span>")
                .Append("<span class=\"date near\">5 h ago</span><span class=\"tools\">")
                .Append(Slot("span", "slot-add", "cadd-g" + n)).Append(Slot("span", "slot-menu", "cmenu-g" + n))
                .Append("</span></div><div class=\"body\">").Append(paragraphs).Append("</div>")
                .Append(Slot("div", "slot-react", "creact-g" + n)).Append(Slot("div", "slot-reply", "greply-" + n))
                .Append("</section>");
        }

        /// <summary>Events on the rail (no slots).</summary>
        public void Events(int seed, int count)
        {
            _html.Append("<div class=\"rail\">");
            for (int e = 0; e < count; e++)
            {
                _html.Append("<div class=\"event\"><span class=\"dot\"></span><b>").Append(Logins[(seed + e) % Logins.Length])
                    .Append("</b> <span class=\"body\"><p>added ").Append(1 + (seed + e) % 4)
                    .Append(" commits</p></span><span class=\"date\">").Append(seed + e + 1).Append(" h ago</span></div>");
            }

            _html.Append("</div>");
        }

        private void AppendThreadComment(string id, int seed, string login)
        {
            _html.Append("<div class=\"comment\"><div class=\"comment-head\">").Append(Slot("span", "slot-avatar", "avatar-c" + id))
                .Append("<b>").Append(login).Append("</b><span class=\"date near\">").Append(1 + seed % 9)
                .Append(" h ago</span><span class=\"tools\">").Append(Slot("span", "slot-add", "cadd-r" + id))
                .Append(Slot("span", "slot-menu", "cmenu-r" + id)).Append("</span></div><div class=\"body\">")
                .Append(Paragraphs(seed + 2, 1)).Append("</div>").Append(Slot("div", "slot-react", "creact-r" + id))
                .Append("</div>");
        }

        private string Slot(string tag, string cls, string id)
        {
            _slots++;
            return "<" + tag + " class=\"" + cls + "\" data-slot=\"" + id + "\"></" + tag + ">";
        }
    }
}
#endif
