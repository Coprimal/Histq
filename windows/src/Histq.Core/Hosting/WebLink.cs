// The check every untrusted link passes before it reaches the default browser (BrowserLaunch in the app). Ported from
// GitHubHTMLView.swift at 76522de (GitHubLinks, 406): http and https only, never another scheme a page could name
// (file:, javascript:, data:, ms-settings: and the like), and never a URL with userinfo (user:password@host, which
// could pass credentials or disguise the real host).
namespace Histq.Core;

/// <summary>The web links a page may hand to the default browser.</summary>
public static class WebLink
{
    /// <summary>The absolute http(s) URI of <paramref name="text"/>, or null when it is anything else: another scheme,
    /// a relative reference, no host, or userinfo.</summary>
    public static Uri? WebUri(string? text)
    {
        if (string.IsNullOrEmpty(text) || !Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            return null;
        }

        if (uri.Host.Length == 0 || uri.UserInfo.Length > 0)
        {
            return null;
        }

        return uri;
    }
}
