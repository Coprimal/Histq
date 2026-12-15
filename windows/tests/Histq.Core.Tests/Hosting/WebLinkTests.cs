// The link check before the default browser. Security-relevant: a page's link must never open another scheme's handler
// or carry userinfo, so every reject path is a row here.
namespace Histq.Core.Tests;

public sealed class WebLinkTests
{
    // text, then the absolute URI taken; null means the link is dropped.
    public static TheoryData<string?, string?> Links => new()
    {
        // Web links.
        { "https://example.com/qa-link", "https://example.com/qa-link" },
        { "http://example.com/a?b=1#c", "http://example.com/a?b=1#c" },
        // Other schemes.
        { "file:///C:/Windows/win.ini", null },
        { "javascript:alert(1)", null },
        { "data:text/html,<p>x</p>", null },
        { "ms-settings:privacy", null },
        // Userinfo, also an empty one.
        { "http://user:pw@host/", null },
        { "https://:@host/", null },
        // A relative reference, empty and null.
        { "qa/relative", null },
        { "", null },
        { null, null },
    };

    // Only an absolute http(s) URI with a host and no userinfo is taken.
    [Theory]
    [MemberData(nameof(Links))]
    public void TakesWebLinksOnly(string? text, string? expected)
    {
        Assert.Equal(expected, WebLink.WebUri(text)?.AbsoluteUri);
    }
}
