// One account's token for git over https on its host (see GitInvocation). Ported from GitInvocation.swift at 24127bc
// (GitCredential, gitUsername, isSafeUsername). Its ToString and debugger views never show the token, so a log, a
// debugger or a test failure that prints it leaks nothing.
using System.Diagnostics;

namespace Histq.Core;

/// <summary>
/// One account's token for git over https on <see cref="Host"/>. Equal when every field, the token included, is
/// equal; <see cref="ToString"/> and the debugger show <c>token: &lt;redacted&gt;</c> instead of the token.
/// </summary>
/// <param name="Kind">The account's code host kind.</param>
/// <param name="Host">The host as the account has it, <see cref="HostingHttp.ValidatedHost"/> style (with a port if it
/// has one).</param>
/// <param name="Username">The username git sends with the token for kinds that need one; it must pass
/// <see cref="IsSafeUsername"/>, else the credential is never used. Not for Azure DevOps, whose token reaches git as a
/// header without it.</param>
/// <param name="Token">The secret. Never printed, logged or put in argv, config or a URL.</param>
[DebuggerDisplay("{ToString(),nq}")]
public sealed record GitCredential(
    HostingKind Kind,
    string Host,
    string Username,
    [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string Token)
{
    /// <summary>
    /// What the token helper answers as the username: GitHub's <c>x-access-token</c>, whatever
    /// <see cref="Username"/> says; for GitLab <see cref="Username"/> (any name works with a personal access token; an
    /// OAuth account saves <c>oauth2</c>), else <c>oauth2</c>; Bitbucket Cloud's <c>x-token-auth</c>, which its API
    /// tokens and OAuth tokens both accept; Bitbucket Data Center's <see cref="Username"/>, the account's own name,
    /// which its HTTP access tokens go with; Azure DevOps' <see cref="Username"/> too, which git never gets: its token
    /// goes in an <c>Authorization: Bearer</c> header. Only a name <see cref="IsSafeUsername"/> accepts is ever
    /// answered.
    /// </summary>
    internal string GitUsername => Kind switch
    {
        HostingKind.GitHub => "x-access-token",
        HostingKind.GitLab => IsSafeUsername(Username) ? Username : "oauth2",
        HostingKind.BitbucketCloud => "x-token-auth",
        _ => Username,
    };

    /// <summary>
    /// Printable ASCII without a space, <c>:</c>, <c>@</c>, <c>/</c>, quote, <c>$</c>, backslash or backquote, and not
    /// empty: nothing a shell, a URL or the credential protocol could read as more than a name.
    /// </summary>
    public static bool IsSafeUsername(string username) =>
        username.Length > 0
        && username.All(c => c is >= '!' and <= '~' and not (':' or '@' or '/' or '\'' or '"' or '$' or '\\' or '`'));

    /// <summary>The kind, host and username; the token is shown as <c>&lt;redacted&gt;</c>.</summary>
    public override string ToString() => $"GitCredential({Kind}, {Host}, {Username}, token: <redacted>)";
}
