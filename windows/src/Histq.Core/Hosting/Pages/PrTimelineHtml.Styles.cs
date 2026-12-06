// The Conversation page's stylesheet: the timeline's boxes, headers, threads, diff rows, slots, folds and rails, dark
// only (the app is dark only). The rules are the Mac's; the colors come from the caller's palette (PrPageColors: the
// App maps its Windows palette, PrPageColors.Dark is the default), and the monospace stack adds the Windows fonts.
//
// Ported from GitHubHTMLView.swift at 76522de (HostedHTML.stylesheet 457-622). The Mac reads its colors from its
// Palette and the system's semantic colors in the dark appearance; the document around the body (the policy, the
// charset) is the App's HostedHtmlView.Document.
namespace Histq.Core;

/// <summary>The stylesheet's colors, each a CSS color (<c>rgba(r, g, b, a)</c>) from Histq's own palette, never from a
/// host. <see cref="Dark"/> holds the dark appearance's values.</summary>
public sealed record PrPageColors(
    string Background, string Text, string Secondary, string Border, string Header, string Code, string Link,
    string PinnedFill, string Added, string Removed, string AddedFill, string RemovedFill, string Number,
    string Outdated, string AddedMark, string RemovedMark, string Skeleton)
{
    /// <summary>The dark appearance's values (the page's card fill behind it).</summary>
    public static PrPageColors Dark { get; } = new(
        Background: "rgba(30, 30, 30, 1.000)", Text: "rgba(228, 228, 228, 1.000)",
        Secondary: "rgba(255, 255, 255, 0.550)", Border: "rgba(255, 255, 255, 0.120)",
        Header: "rgba(255, 255, 255, 0.050)", Code: "rgba(255, 255, 255, 0.080)", Link: "rgba(76, 154, 255, 1.000)",
        PinnedFill: "rgba(76, 154, 255, 0.080)", Added: "rgba(63, 185, 80, 1.000)", Removed: "rgba(248, 81, 73, 1.000)",
        AddedFill: "rgba(46, 160, 67, 0.150)", RemovedFill: "rgba(248, 81, 73, 0.150)",
        Number: "rgba(255, 255, 255, 0.350)", Outdated: "rgba(210, 153, 34, 1.000)",
        AddedMark: "rgba(63, 185, 80, 0.300)", RemovedMark: "rgba(248, 81, 73, 0.300)",
        Skeleton: "rgba(255, 255, 255, 0.080)");
}

public sealed partial record PrTimelineHtml
{
    /// <summary>The code font stack: the Mac's, then the Windows monospace fonts.</summary>
    private const string Mono = "ui-monospace, \"SF Mono\", Menlo, \"Cascadia Mono\", Consolas, monospace";

    /// <summary>The page's stylesheet in <paramref name="colors"/> (the Mac builds it once: cache it).</summary>
    public static string Stylesheet(PrPageColors colors)
    {
        ArgumentNullException.ThrowIfNull(colors);
        return $$"""
        html, body { margin: 0; padding: 0; overflow: hidden; background: {{colors.Background}}; color: {{colors.Text}};
          font: 13px/1.5 -apple-system, system-ui, sans-serif; -webkit-font-smoothing: antialiased; }
        body { padding: 2px 0 10px; overflow-wrap: anywhere; }
        a { color: {{colors.Link}}; text-decoration: none; } a:hover { text-decoration: underline; }
        p, ul, ol, pre, blockquote, table { margin: 0 0 8px; } .body > :last-child { margin-bottom: 0; }
        h1, h2, h3, h4 { margin: 12px 0 6px; line-height: 1.25; } h1 { font-size: 1.4em; } h2 { font-size: 1.25em; }
        code, pre { font: 12px {{Mono}}; background: {{colors.Code}}; border-radius: 6px; }
        code { padding: 1px 4px; } pre { padding: 8px 10px; white-space: pre-wrap; }
        pre code { padding: 0; background: none; }
        blockquote { margin-left: 0; padding-left: 10px; border-left: 3px solid {{colors.Border}}; color: {{colors.Secondary}}; }
        table { border-collapse: collapse; } td, th { border: 1px solid {{colors.Border}}; padding: 4px 8px; }
        .body table { display: block; overflow-x: auto; } .body td, .body th { overflow-wrap: break-word; }
        .body .suggestion, .body .js-suggested-changes-blob { border: 1px solid {{colors.Border}}; border-radius: 6px;
          margin: 0 0 8px; overflow: hidden; font: 12px/18px {{Mono}}; }
        .body .suggestion-head, .body .js-suggested-changes-blob > div:first-child { padding: 3px 10px;
          color: {{colors.Secondary}}; font: 12px/18px -apple-system, system-ui, sans-serif;
          border-bottom: 1px solid {{colors.Border}}; }
        .body .suggestion > .del, .body .suggestion > .add { position: relative; min-height: 18px;
          padding: 0 10px 0 24px; white-space: pre-wrap; tab-size: 4; }
        .body .suggestion > .del { background: {{colors.RemovedFill}}; } .body .suggestion > .add { background: {{colors.AddedFill}}; }
        .body .suggestion > .del::before, .body .suggestion > .add::before { position: absolute; left: 9px; }
        .body .suggestion > .del::before { content: "−"; color: {{colors.Removed}}; }
        .body .suggestion > .add::before { content: "+"; color: {{colors.Added}}; }
        .body .js-suggested-changes-blob .blob-wrapper { overflow-x: auto; }
        .body .js-suggested-changes-blob table { display: table; width: 100%; margin: 0; }
        .body .js-suggested-changes-blob td { border: 0; padding: 0 8px; vertical-align: top; }
        .body .js-suggested-changes-blob .blob-num { width: 1px; text-align: right; color: {{colors.Number}};
          font-size: 11px; user-select: none; }
        .body .js-suggested-changes-blob .blob-num::before { content: attr(data-line-number); }
        .body .js-suggested-changes-blob .blob-code-inner { white-space: pre-wrap; tab-size: 4; }
        .body .js-suggested-changes-blob .blob-code-deletion,
        .body .js-suggested-changes-blob .blob-num-deletion { background: {{colors.RemovedFill}}; }
        .body .js-suggested-changes-blob .blob-code-addition,
        .body .js-suggested-changes-blob .blob-num-addition { background: {{colors.AddedFill}}; }
        .body .js-suggested-changes-blob .blob-code-deletion .x { background: {{colors.RemovedMark}}; }
        .body .js-suggested-changes-blob .blob-code-addition .x { background: {{colors.AddedMark}}; }
        .body .js-apply-changes:empty { display: none; } .body code.language-suggestion { color: {{colors.Added}}; }
        img { max-width: 100%; } hr { border: 0; border-top: 1px solid {{colors.Border}}; }
        .item { border: 1px solid {{colors.Border}}; border-radius: 10px; margin: 0 0 10px; overflow: hidden; }
        .item.desc { margin-bottom: 0; } .item.bare { border: 0; border-radius: 0; }
        .item.bare > .body { padding: 0 0 4px; }
        .day { font-weight: 600; color: {{colors.Text}}; margin: 14px 0 8px; } .day:first-child { margin-top: 2px; }
        .pinned { border-top: 1px solid {{colors.Border}}; background: {{colors.PinnedFill}}; padding: 8px 10px 10px; }
        .pin-by { color: {{colors.Link}}; font-size: 12px; font-weight: 600; margin-bottom: 4px; }
        .pin-by b { font-weight: 600; } .pin-head { color: {{colors.Secondary}}; font-size: 12px; margin-bottom: 4px; }
        .pin-head b { color: {{colors.Text}}; } .item.pinned-item { border-color: {{colors.Link}}; }
        .pin-tag { color: {{colors.Secondary}}; } .pin-tag b { font-weight: 500; } .pinned > .body { padding: 0; }
        .head { background: {{colors.Header}}; padding: 6px 10px; color: {{colors.Secondary}}; display: flex; gap: 6px;
          align-items: baseline; flex-wrap: wrap; }
        .head b { color: {{colors.Text}}; font-weight: 600; } .head .date { margin-left: auto; }
        .body { padding: 8px 10px; } .empty { color: {{colors.Secondary}}; font-style: italic; } .plain { white-space: pre-wrap; }
        .badge { font-weight: 600; } .approved { color: {{colors.Added}}; } .changes { color: {{colors.Removed}}; }
        .slot-avatar { flex: none; align-self: center; width: 20px; height: 20px; }
        .slot-reply { height: 44px; } .slot-reply.stack { height: 80px; }
        .threads { padding: 0 10px 10px; } .threads.loose { padding: 0; }
        .thread { border: 1px solid {{colors.Border}}; border-radius: 8px; margin-top: 8px; overflow: hidden; }
        .loose .thread { margin: 0 0 10px; }
        .thread-head { display: flex; align-items: center; gap: 6px; padding: 5px 10px; background: {{colors.Header}};
          color: {{colors.Secondary}}; white-space: nowrap; }
        .thread:not(.collapsed) > .thread-head { border-bottom: 1px solid {{colors.Border}}; }
        .thread.collapsed > :not(.thread-head) { display: none; }
        .slot-chevron { flex: none; width: 16px; height: 16px; }
        .path { display: flex; min-width: 0; font: 12px {{Mono}}; color: {{colors.Text}}; }
        .path .folder { flex-shrink: 1000; min-width: 0; overflow: hidden; text-overflow: ellipsis; }
        .path .file { min-width: 0; overflow: hidden; text-overflow: ellipsis; }
        .lines { flex: none; }
        .cap { flex: none; font-size: 11px; line-height: 16px; padding: 0 7px; border: 1px solid {{colors.Border}};
          border-radius: 9px; } .cap.outdated { color: {{colors.Outdated}}; }
        .cap.resolved { color: {{colors.Added}}; border-color: {{colors.Added}}; background: {{colors.AddedFill}}; font-weight: 600; }
        .cap.pending { color: {{colors.Outdated}}; border-color: {{colors.Outdated}}; font-weight: 600; }
        .excerpt { width: 100%; margin: 0; border-collapse: collapse; font: 12px/18px {{Mono}}; }
        .excerpt td { border: 0; padding: 0; vertical-align: top; }
        .excerpt .num { width: 1px; padding: 0 8px; text-align: right; color: {{colors.Number}}; font-size: 11px;
          white-space: nowrap; user-select: none; }
        .excerpt .sign { width: 14px; text-align: center; user-select: none; }
        .excerpt .code { padding-right: 10px; white-space: pre-wrap; tab-size: 4; }
        .excerpt .add td { background: {{colors.AddedFill}}; } .excerpt .add .sign { color: {{colors.Added}}; }
        .excerpt .del td { background: {{colors.RemovedFill}}; } .excerpt .del .sign { color: {{colors.Removed}}; }
        .comment { padding: 8px 10px; border-top: 1px solid {{colors.Border}}; }
        .excerpt-wait { padding: 5px 10px 0; } .excerpt-wait span { display: block; height: 8px; width: 60%;
          margin-bottom: 10px; border-radius: 4px; background: {{colors.Skeleton}}; }
        .excerpt-wait span:nth-child(odd) { width: 40%; } .excerpt-wait span:last-child { margin-bottom: 5px; }
        .excerpt + .comment, .excerpt-wait + .comment, .thread-head + .comment { border-top: 0; }
        .comment-head { display: flex; gap: 6px; align-items: baseline; color: {{colors.Secondary}}; }
        .comment-head b { color: {{colors.Text}}; font-weight: 600; } .comment-head .date { margin-left: auto; }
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
        .replies { margin: 0 10px 8px 19px; border-left: 2px solid {{colors.Border}}; }
        .replies .replies { margin: 0 0 0 21px; } .thread > .replies { margin: 0 0 0 19px; }
        .replies > .comment { border-top: 0; padding: 4px 10px 6px 12px; }
        .handle { color: {{colors.Secondary}}; font-weight: 400; }
        .gl .head .date, .gl .comment-head .date { margin-left: 0; }
        .gl .date + .slot-add, .gl .date + .slot-menu { margin-left: auto; }
        .head .date.near, .comment-head .date.near { margin-left: 0; }
        .tools { margin-left: auto; display: flex; gap: 6px; align-items: center; align-self: center; flex: none; }
        .role { font-size: 11px; line-height: 16px; padding: 0 7px; border-radius: 9px; background: none;
          border: 0.5px solid {{colors.Secondary}}; color: {{colors.Text}}; font-weight: 500; }
        .resolved-line { background: {{colors.Header}}; color: {{colors.Secondary}}; font-size: 12px; padding: 0 10px 6px 36px; }
        .resolved-line b { color: {{colors.Text}}; font-weight: 600; }
        .snippet { padding: 8px 10px 0; } .snippet .thread { margin-top: 0; }
        .fold { border-top: 1px solid {{colors.Border}}; }
        .summary { position: relative; display: flex; align-items: center; gap: 6px; padding: 6px 10px 6px 34px;
          color: {{colors.Secondary}}; }
        .summary > .slot-chevron { position: absolute; left: 0; top: 0; right: 0; bottom: 0; width: auto;
          height: auto; }
        .summary b { color: {{colors.Text}}; font-weight: 600; } .summary .count { color: {{colors.Link}}; }
        .folded { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
        .fold.collapsed > .replies, .fold.collapsed > .slot-reply, .fold.collapsed .open,
        .fold:not(.collapsed) .folded { display: none; }
        .fold > .replies { margin-top: 4px; } .fold > .slot-reply, .item.gl > .slot-reply { margin: 0 10px 8px 36px; }
        .rail { margin-left: 10px; padding-left: 14px; border-left: 2px solid {{colors.Border}}; }
        .event { position: relative; margin: 0 0 10px; padding: 2px 0; color: {{colors.Secondary}}; }
        .event .dot { position: absolute; left: -20px; top: 8px; width: 8px; height: 8px; border-radius: 50%;
          background: {{colors.Secondary}}; box-shadow: 0 0 0 3px {{colors.Background}}; }
        .event b { color: {{colors.Text}}; font-weight: 600; }
        .event .body { display: inline; padding: 0; } .event .body > p { display: inline; margin: 0; }
        .event .date { margin-left: 4px; }
        .event .detail { margin: 6px 0 2px; } .event .detail p { margin: 0; } .event .detail .task.done { color: {{colors.Secondary}}; }
        /* An atomic box on its own line, not a block inside the inline body: WebKit lays a block-in-inline's lines out
           again when a link in it gets its hover underline, and the entry moved by 2 px each time. */
        .event .body > ul { display: inline-block; width: 100%; box-sizing: border-box; vertical-align: top;
          margin: 2px 0; padding-left: 20px; } .event li { margin: 1px 0; }
        .event a code { background: none; padding: 0; color: inherit; }
        """;
    }
}
