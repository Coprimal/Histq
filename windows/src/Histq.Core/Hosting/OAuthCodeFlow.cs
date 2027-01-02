// The OAuth authorization code grant (RFC 6749 section 4.1) with a loopback redirect (RFC 8252 section 7.3), for hosts
// without a device flow (Bitbucket Cloud, Microsoft Entra for Azure DevOps). Start makes the authorize URL with a fresh
// random `state` (and, for a host that takes it, a PKCE S256 challenge, RFC 7636); the app opens it in the browser and
// listens on the redirect URI's loopback port; CodeFromCallback reads the callback's request target and refuses another
// path and a missing, repeated or wrong `state`; ExchangeAsync trades the code at the token endpoint, and RefreshAsync a
// refresh token (rotated on each use by Bitbucket and Entra) for new tokens, as OAuthRefresher's refresh wants.
// Requests go only to the token endpoint (https; a redirect off its origin or path is not followed). A confidential
// client's secret (Bitbucket requires one) is passed in by the app, kept in memory, sent only in the token requests'
// `Authorization: Basic` header, and never shown by ToString or an error, even when a server repeats it. A public
// client (Entra) has no secret: PKCE instead, and `client_id` in the form.
//
// The flow itself is the Rust core's (histq-core/src/hosting/oauth.rs): here are its types and the random bytes.
// Differences from the Mac's OAuthCodeFlow.swift:
// - Every request goes through the injected HttpClient (default HostingHttp.Client), as the Mac passes
//   HostingHTTP.session, so the request observer and the stub handlers see each one.
// - System.Uri adds a `/` to `http://localhost:<port>` and cannot tell a missing port from a default one, so the URIs go to
//   the core as written (Uri.OriginalString).
// - CodeFlowError's host texts (code, description) go through DisplayText.RedactSecrets, as HostingError's do.
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace Histq.Core;

/// <summary>The cases of <see cref="CodeFlowError"/>, as the Mac enum's.</summary>
public enum CodeFlowErrorKind
{
    /// <summary>No OAuth client ID, or an empty client secret.</summary>
    MissingClient,

    /// <summary>A request on the redirect path that is not this sign-in's answer: a missing or wrong <c>state</c>, a
    /// repeated <c>state</c>, <c>error</c> or <c>code</c>, or no usable <c>code</c>.</summary>
    InvalidCallback,

    /// <summary>The user declined on the host.</summary>
    AccessDenied,

    /// <summary>Any other OAuth error code, from the callback or the token endpoint.</summary>
    Failed,
}

/// <summary>
/// A code flow sign-in that did not end with a token. Equal when the kind, code and description are equal.
/// <see cref="Exception.Message"/> is the Bitbucket wording; <see cref="Description(string)"/> names another host. The
/// host's code and description are redacted (<see cref="DisplayText.RedactSecrets"/>).
/// </summary>
public sealed class CodeFlowError : Exception, IEquatable<CodeFlowError>
{
    private CodeFlowError(CodeFlowErrorKind kind, string? code = null, string? errorDescription = null)
        : base(Describe(kind, Redacted(code), Redacted(errorDescription), "Bitbucket"))
    {
        Kind = kind;
        Code = Redacted(code);
        ErrorDescription = Redacted(errorDescription);
    }

    public CodeFlowErrorKind Kind { get; }

    /// <summary>The OAuth error code of <see cref="CodeFlowErrorKind.Failed"/>, else null.</summary>
    public string? Code { get; }

    /// <summary>The host's <c>error_description</c> of <see cref="CodeFlowErrorKind.Failed"/>, when it sent
    /// one.</summary>
    public string? ErrorDescription { get; }

    public static CodeFlowError MissingClient() => new(CodeFlowErrorKind.MissingClient);

    public static CodeFlowError InvalidCallback() => new(CodeFlowErrorKind.InvalidCallback);

    public static CodeFlowError AccessDenied() => new(CodeFlowErrorKind.AccessDenied);

    public static CodeFlowError Failed(string code, string? errorDescription) =>
        new(CodeFlowErrorKind.Failed, code, errorDescription);

    /// <summary>The user-facing text, naming the host's product (<paramref name="provider"/>:
    /// "Bitbucket").</summary>
    public string Description(string provider) => Describe(Kind, Code, ErrorDescription, provider);

    public bool Equals(CodeFlowError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(ErrorDescription, other.ErrorDescription, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as CodeFlowError);

    public override int GetHashCode() => HashCode.Combine(
        Kind, Code is null ? 0 : StringComparer.Ordinal.GetHashCode(Code),
        ErrorDescription is null ? 0 : StringComparer.Ordinal.GetHashCode(ErrorDescription));

    private static string? Redacted(string? text) => text is null ? null : DisplayText.RedactSecrets(text);

    private static string Describe(CodeFlowErrorKind kind, string? code, string? description, string provider) =>
        kind switch
        {
            CodeFlowErrorKind.MissingClient => $"No {provider} OAuth client ID or secret is set.",
            CodeFlowErrorKind.InvalidCallback => "The browser's answer did not come from this sign-in. Start again.",
            CodeFlowErrorKind.AccessDenied => $"The authorization was cancelled on {provider}.",
            _ => $"{provider} sign-in failed ({code})" + (description is null ? "." : $": {description}"),
        };
}

/// <summary>The OAuth authorization code grant with a loopback redirect, for one OAuth client. Its ToString shows only
/// the token endpoint's host.</summary>
[DebuggerDisplay("{ToString(),nq}")]
public sealed class OAuthCodeFlow
{
    /// <summary>The callback URL registered on Histq's Bitbucket OAuth client.</summary>
    public static readonly Uri BitbucketRedirectUri = new("http://127.0.0.1:47823/callback", UriKind.Absolute);

    /// <summary>The Azure DevOps API's resource (<c>/.default</c>: the permissions granted to Histq's Entra app) and a
    /// refresh token.</summary>
    public static readonly IReadOnlyList<string> AzureDevOpsScopes =
        ["499b84ac-1321-427f-aa17-267ca6975798/.default", "offline_access"];

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string? _clientSecret;

    private readonly CoreHosting _hosting;

    /// <summary>
    /// Throws <see cref="CodeFlowError"/> <see cref="CodeFlowErrorKind.MissingClient"/> for an empty client ID or
    /// secret, <see cref="HostingError"/> <see cref="HostingErrorKind.InvalidHost"/> for an endpoint that is not https on
    /// a valid host (or has userinfo, a query or a fragment), or a redirect URI that is neither
    /// <c>http://127.0.0.1:&lt;port&gt;/&lt;path&gt;</c> nor <c>http://localhost:&lt;port&gt;</c> (no path: Entra's
    /// registered form). Requests go through <paramref name="client"/> (default <see cref="HostingHttp.Client"/>).
    /// </summary>
    public OAuthCodeFlow(
        Uri authorizeEndpoint, Uri tokenEndpoint, string clientId, Uri redirectUri, string? clientSecret = null,
        IReadOnlyList<string>? scopes = null, bool usesPkce = false, HttpClient? client = null)
    {
        ArgumentNullException.ThrowIfNull(authorizeEndpoint);
        ArgumentNullException.ThrowIfNull(tokenEndpoint);
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(redirectUri);
        AuthorizeEndpoint = authorizeEndpoint;
        TokenEndpoint = tokenEndpoint;
        ClientId = clientId;
        _clientSecret = clientSecret;
        RedirectUri = redirectUri;
        Scopes = scopes ?? [];
        UsesPkce = usesPkce;
        _hosting = new CoreHosting(client ?? HostingHttp.Client);
        var section = new ByteSection();
        CallbackPath = Call("check", new { client = Client(section) }, section)
            .Decode<CheckReply>().CallbackPath;
    }

    public Uri AuthorizeEndpoint { get; }

    public Uri TokenEndpoint { get; }

    public string ClientId { get; }

    /// <summary>The loopback URL the host sends the browser back to, exactly as registered.</summary>
    public Uri RedirectUri { get; }

    /// <summary>Sent as <c>scope</c> when not empty, in the authorize URL and the token requests (Bitbucket takes the
    /// scopes from the client's settings).</summary>
    public IReadOnlyList<string> Scopes { get; }

    public bool UsesPkce { get; }

    /// <summary>The path the loopback callback comes on: the redirect URI's (percent-encoded, as written), <c>/</c> for
    /// one without a path.</summary>
    public string CallbackPath { get; }

    /// <summary>
    /// Histq's Bitbucket Cloud OAuth client (Workspace settings › OAuth clients): authorize
    /// <c>https://bitbucket.org/site/oauth2/authorize</c>, token <c>https://bitbucket.org/site/oauth2/access_token</c>
    /// with the secret as HTTP Basic client authentication, redirect <see cref="BitbucketRedirectUri"/>. No PKCE:
    /// Atlassian's Bitbucket Cloud REST docs describe the grant without it, and do not say whether the token endpoint
    /// accepts or ignores it.
    /// </summary>
    public static OAuthCodeFlow BitbucketCloud(string clientId, string clientSecret, HttpClient? client = null) =>
        new(
            new Uri("https://bitbucket.org/site/oauth2/authorize", UriKind.Absolute),
            new Uri("https://bitbucket.org/site/oauth2/access_token", UriKind.Absolute),
            clientId, BitbucketRedirectUri, clientSecret, client: client);

    /// <summary>
    /// Histq's Microsoft Entra app for Azure DevOps (a public client, any work or school tenant): authorize
    /// <c>https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize</c>, token <c>…/oauth2/v2.0/token</c>,
    /// PKCE S256, no secret, <see cref="AzureDevOpsScopes"/>, redirect <c>http://localhost:&lt;port&gt;</c> (Entra
    /// ignores the port of a registered <c>http://localhost</c>; without <paramref name="port"/> one in 49152...65535 is
    /// picked at random, so a sign-in never waits on a port the last one held). The tokens are opaque: never decoded.
    /// </summary>
    public static OAuthCodeFlow AzureDevOps(string clientId, ushort? port = null, HttpClient? client = null)
    {
        var chosen = port ?? (ushort)Random.Shared.Next(49152, 65536);
        return new OAuthCodeFlow(
            new Uri("https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize", UriKind.Absolute),
            new Uri("https://login.microsoftonline.com/organizations/oauth2/v2.0/token", UriKind.Absolute),
            clientId,
            new Uri(string.Create(CultureInfo.InvariantCulture, $"http://localhost:{chosen}"), UriKind.Absolute),
            scopes: AzureDevOpsScopes, usesPkce: true, client: client);
    }

    public override string ToString() => $"OAuthCodeFlow({TokenEndpoint.Host})";

    /// <summary>One sign-in: open <see cref="Url"/>, then give its callback to <see cref="CodeFromCallback"/> and the
    /// code to <see cref="ExchangeAsync"/>. Its ToString shows only the authorize host.</summary>
    [DebuggerDisplay("{ToString(),nq}")]
    public sealed class Attempt
    {
        internal Attempt(Uri url, string state, string? codeVerifier)
        {
            Url = url;
            State = state;
            CodeVerifier = codeVerifier;
        }

        /// <summary>The authorize URL to open in the browser.</summary>
        public Uri Url { get; }

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal string State { get; }

        /// <summary>The PKCE verifier, null without PKCE.</summary>
        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        internal string? CodeVerifier { get; }

        public override string ToString() => $"OAuthCodeFlow.Attempt({Url.Host})";
    }

    /// <summary>A new sign-in: the authorize URL with <c>client_id</c>, <c>response_type=code</c>,
    /// <c>redirect_uri</c>, a fresh <c>state</c> (and <c>scope</c>, and the PKCE challenge, when set).</summary>
    public Attempt Start()
    {
        var section = new ByteSection();
        var client = Client(section);
        // The system's cryptographically secure generator.
        var random = section.Add(RandomNumberGenerator.GetBytes(64));
        var message = Call("start", new { client, random }, section);
        var reply = message.Decode<StartReply>();
        return new Attempt(
            new Uri(message.Text(reply.Url), UriKind.Absolute), message.Text(reply.State),
            reply.Verifier is { } verifier ? message.Text(verifier) : null);
    }

    /// <summary>
    /// The code of the callback <paramref name="target"/> (the request target of the loopback request,
    /// <c>/callback?code=…&amp;state=…</c>). Throws <see cref="CodeFlowError"/>
    /// <see cref="CodeFlowErrorKind.InvalidCallback"/> for another path, a missing or wrong <c>state</c>, a
    /// repeated <c>state</c>, <c>error</c> or <c>code</c>, or no usable code;
    /// <see cref="CodeFlowErrorKind.AccessDenied"/> or <see cref="CodeFlowErrorKind.Failed"/> for an OAuth error that
    /// carries the right <c>state</c>.
    /// </summary>
    public string CodeFromCallback(string target, Attempt attempt)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(attempt);
        var section = new ByteSection();
        var request = new { client = Client(section), target = section.Add(target), state = section.Add(attempt.State) };
        var message = Call("code", request, section);
        return message.Text(message.Decode<CodeReply>().Code);
    }

    /// <summary>Trades the callback's <paramref name="code"/> for tokens (<c>grant_type=authorization_code</c>, the
    /// same <c>redirect_uri</c>, the PKCE verifier and <c>scope</c> when set). Throws <see cref="CodeFlowError"/>
    /// <see cref="CodeFlowErrorKind.Failed"/> for an OAuth error, else a <see cref="HostingError"/>.</summary>
    public Task<DeviceFlow.Token> ExchangeAsync(string code, Attempt attempt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(attempt);
        var section = new ByteSection();
        // A dictionary writes its null.
        var request = new Dictionary<string, object?>
        {
            ["client"] = Client(section), ["code"] = section.Add(code),
            ["verifier"] = attempt.CodeVerifier is { } verifier ? section.Add(verifier) : null,
        };
        return TokenAsync("exchange", request, section, cancellationToken);
    }

    /// <summary>
    /// New tokens for <paramref name="refreshToken"/> (<c>grant_type=refresh_token</c>, and <c>scope</c> when set). A
    /// rejected grant throws as <see cref="OAuthRefresher"/> expects: <see cref="HostingErrorKind.Unauthorized"/> for a
    /// 401, <see cref="HostingErrorKind.Http"/> 400 for a 400 or an OAuth error in a 200 answer; any other failure is
    /// another <see cref="HostingError"/>.
    /// </summary>
    public Task<DeviceFlow.Token> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(refreshToken);
        var section = new ByteSection();
        var request = new { client = Client(section), refresh_token = section.Add(refreshToken) };
        return TokenAsync("refresh", request, section, cancellationToken);
    }

    /// <summary>The <c>OAUTH</c> of histq_core.h. Adds the secret to <paramref name="section"/>. A dictionary writes its
    /// null.</summary>
    private Dictionary<string, object?> Client(ByteSection section) => new()
    {
        ["authorize_url"] = AuthorizeEndpoint.OriginalString, ["token_url"] = TokenEndpoint.OriginalString,
        ["id"] = ClientId, ["secret"] = _clientSecret is null ? null : section.Add(_clientSecret),
        ["redirect_uri"] = RedirectUri.OriginalString, ["scope"] = string.Join(" ", Scopes), ["pkce"] = UsesPkce,
    };

    private CoreMessage Call<T>(string name, T request, ByteSection section)
    {
        try
        {
            return NativeCore.Call(
                CoreMessage.Request($"hosting.oauth.{name}", request, section.ToArray()),
                view => new CoreMessage(view.Json.ToArray(), view.Bytes.ToArray()));
        }
        catch (CoreException error)
        {
            throw OwnError(error) ?? _hosting.ErrorOf(error);
        }
    }

    /// <summary>The tokens that a request brings. As a write: the code works once, and the host has replaced the refresh
    /// token once it answers, so a cancel that comes then must not lose them.</summary>
    private async Task<DeviceFlow.Token> TokenAsync<T>(
        string name, T request, ByteSection section, CancellationToken cancellationToken) =>
        DeviceFlow.Token.From(await _hosting.WriteAsync(
            CoreMessage.Request($"hosting.oauth.{name}", request, section.ToArray()), cancellationToken, OwnError)
            .ConfigureAwait(false));

    private static CodeFlowError? OwnError(CoreException error)
    {
        if (error.Kind != "code_flow_failed")
            return null;
        var fields = error.Fields<FailedFields>();
        return fields.Reason switch
        {
            "missing_client" => CodeFlowError.MissingClient(),
            "invalid_callback" => CodeFlowError.InvalidCallback(),
            "access_denied" => CodeFlowError.AccessDenied(),
            _ => CodeFlowError.Failed(fields.Code ?? "", fields.Description),
        };
    }

    private sealed record CheckReply(string CallbackPath);

    private sealed record StartReply(int[] Url, int[] State, int[]? Verifier = null);

    private sealed record CodeReply(int[] Code);

    private sealed record FailedFields(string Reason, string? Code = null, string? Description = null);
}
