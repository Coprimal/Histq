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
// Ported from OAuthCodeFlow.swift at 76522de. Differences from the Swift struct:
// - Every request goes through HostingHttp.LoadAsync with the injected HttpClient (default HostingHttp.Client), as the
//   Mac passes HostingHTTP.session, so the request observer and the stub handlers see each one.
// - System.Uri adds a `/` to `http://localhost:<port>` and cannot tell a missing port from a default one, so the
//   redirect URI is checked and sent as written (Uri.OriginalString): `http://127.0.0.1:<port>/<path>` or
//   `http://localhost:<port>`, the port given in digits.
// - The callback target is parsed by hand (never resolved against a base URL): it must be RFC 3986 characters only,
//   start with one `/`, and its path (before `?` and `#`) must be CallbackPath exactly.
// - CodeFlowError's host texts (code, description) go through DisplayText.RedactSecrets, as HostingError's do.
using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>The cases of <see cref="CodeFlowError"/>, as the Mac enum's.</summary>
public enum CodeFlowErrorKind
{
    /// <summary>No OAuth client ID, or an empty client secret.</summary>
    MissingClient,

    /// <summary>A request on the redirect path that is not this sign-in's answer: a missing, repeated or wrong
    /// <c>state</c>, or no usable <c>code</c>.</summary>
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
public sealed partial class OAuthCodeFlow
{
    /// <summary>The callback URL registered on Histq's Bitbucket OAuth client.</summary>
    public static readonly Uri BitbucketRedirectUri = new("http://127.0.0.1:47823/callback", UriKind.Absolute);

    /// <summary>The Azure DevOps API's resource (<c>/.default</c>: the permissions granted to Histq's Entra app) and a
    /// refresh token.</summary>
    public static readonly IReadOnlyList<string> AzureDevOpsScopes =
        ["499b84ac-1321-427f-aa17-267ca6975798/.default", "offline_access"];

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string? _clientSecret;

    private readonly HttpClient _client;

    /// <summary>The redirect URI as written, as it is registered and sent.</summary>
    private readonly string _redirectText;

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
        foreach (var endpoint in new[] { authorizeEndpoint, tokenEndpoint })
        {
            if (!IsHttpsEndpoint(endpoint))
                throw HostingError.InvalidHost(endpoint.OriginalString);
        }

        var loopback = LoopbackRedirect().Match(redirectUri.OriginalString);
        var path = loopback.Groups["path"];
        var loopbackPath = loopback.Groups["host"].Value switch
        {
            "127.0.0.1" => path.Success,
            "localhost" => !path.Success,
            _ => false,
        };
        if (!redirectUri.IsAbsoluteUri || !loopback.Success || !loopbackPath
            || !int.TryParse(loopback.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port > 65535)
        {
            throw HostingError.InvalidHost(redirectUri.OriginalString);
        }

        if (string.IsNullOrWhiteSpace(clientId) || (clientSecret is not null && string.IsNullOrWhiteSpace(clientSecret)))
            throw CodeFlowError.MissingClient();
        AuthorizeEndpoint = authorizeEndpoint;
        TokenEndpoint = tokenEndpoint;
        ClientId = clientId;
        _clientSecret = clientSecret;
        RedirectUri = redirectUri;
        _redirectText = redirectUri.OriginalString;
        CallbackPath = path.Success ? path.Value : "/";
        Scopes = scopes ?? [];
        UsesPkce = usesPkce;
        _client = client ?? HostingHttp.Client;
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
        var state = RandomToken();
        var verifier = UsesPkce ? RandomToken() : null;
        var query = new Dictionary<string, string>
        {
            ["client_id"] = ClientId, ["response_type"] = "code", ["redirect_uri"] = _redirectText, ["state"] = state,
        };
        if (Scopes.Count > 0)
            query["scope"] = string.Join(" ", Scopes);
        if (verifier is not null)
        {
            query["code_challenge"] = Challenge(verifier);
            query["code_challenge_method"] = "S256";
        }

        var url = new Uri(AuthorizeEndpoint.AbsoluteUri + "?" + DeviceFlow.FormEncoded(query), UriKind.Absolute);
        return new Attempt(url, state, verifier);
    }

    /// <summary>
    /// The code of the callback <paramref name="target"/> (the request target of the loopback request,
    /// <c>/callback?code=…&amp;state=…</c>). Throws <see cref="CodeFlowError"/>
    /// <see cref="CodeFlowErrorKind.InvalidCallback"/> for another path, a missing, repeated or wrong <c>state</c>, or
    /// no usable code; <see cref="CodeFlowErrorKind.AccessDenied"/> or <see cref="CodeFlowErrorKind.Failed"/> for an
    /// OAuth error that carries the right <c>state</c>.
    /// </summary>
    public string CodeFromCallback(string target, Attempt attempt)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(attempt);
        // Only an origin-form target: no scheme, no `//authority`.
        if (!IsUriReference(target) || !target.StartsWith('/') || target.StartsWith("//", StringComparison.Ordinal))
            throw CodeFlowError.InvalidCallback();
        var hash = target.IndexOf('#', StringComparison.Ordinal);
        var beforeFragment = hash < 0 ? target : target[..hash];
        var question = beforeFragment.IndexOf('?', StringComparison.Ordinal);
        var path = question < 0 ? beforeFragment : beforeFragment[..question];
        if (!string.Equals(path, CallbackPath, StringComparison.Ordinal))
            throw CodeFlowError.InvalidCallback();
        var items = question < 0
            ? []
            : beforeFragment[(question + 1)..].Split('&').Select(item =>
            {
                var pair = item.Split('=', 2);
                return (Name: PercentDecoded(pair[0]), Value: pair.Length == 2 ? PercentDecoded(pair[1]) : null);
            }).ToArray();

        // The value of the one item `name`; null when it is missing or repeated.
        string? Value(string name)
        {
            var values = items.Where(item => string.Equals(item.Name, name, StringComparison.Ordinal)).ToArray();
            return values.Length == 1 ? values[0].Value : null;
        }

        if (Value("state") is not { } state || !string.Equals(state, attempt.State, StringComparison.Ordinal))
            throw CodeFlowError.InvalidCallback();
        if (Value("error") is { } error)
        {
            throw error == "access_denied"
                ? CodeFlowError.AccessDenied()
                : CodeFlowError.Failed(error, Value("error_description"));
        }

        return Value("code") is { } code && HostingHttp.IsUsableToken(code) ? code : throw CodeFlowError.InvalidCallback();
    }

    /// <summary>Trades the callback's <paramref name="code"/> for tokens (<c>grant_type=authorization_code</c>, the
    /// same <c>redirect_uri</c>, the PKCE verifier and <c>scope</c> when set). Throws <see cref="CodeFlowError"/>
    /// <see cref="CodeFlowErrorKind.Failed"/> for an OAuth error, else a <see cref="HostingError"/>.</summary>
    public Task<DeviceFlow.Token> ExchangeAsync(string code, Attempt attempt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(attempt);
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = _redirectText,
        };
        if (attempt.CodeVerifier is { } verifier)
            form["code_verifier"] = verifier;
        if (Scopes.Count > 0)
            form["scope"] = string.Join(" ", Scopes);
        return TokenRequestAsync(form, isRefresh: false, cancellationToken);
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
        var form = new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken };
        if (Scopes.Count > 0)
            form["scope"] = string.Join(" ", Scopes);
        return TokenRequestAsync(form, isRefresh: true, cancellationToken);
    }

    /// <summary>The token endpoint's answer.</summary>
    private sealed record Answer(
        [property: JsonPropertyName("access_token")] string? AccessToken = null,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken = null,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn = null,
        [property: JsonPropertyName("error")] string? Error = null,
        [property: JsonPropertyName("error_description")] string? ErrorDescription = null)
    {
        // Never print the tokens.
        public override string ToString() => "OAuthCodeFlow.Answer";
    }

    /// <summary>A form POST to the token endpoint, the client authenticated with HTTP Basic when it has a secret, else
    /// by <c>client_id</c> in the form.</summary>
    private async Task<DeviceFlow.Token> TokenRequestAsync(
        Dictionary<string, string> form, bool isRefresh, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "Histq");
        if (BasicCredentials() is { } basic)
            request.Headers.TryAddWithoutValidation("Authorization", $"Basic {basic}");
        else
            form["client_id"] = ClientId;
        request.Content = DeviceFlow.FormContent(form);
        var response = await HostingHttp.LoadAsync(
            request, _client, TokenEndpoint.AbsolutePath, cancellationToken: cancellationToken).ConfigureAwait(false);
        var answer = TryDecode(response.Body);
        if (response.StatusCode is < 200 or >= 300)
        {
            if (!isRefresh && answer?.Error is { } failure)
                throw Scrubbed(CodeFlowError.Failed(failure, answer.ErrorDescription), 400);
            throw Scrubbed(HostingHttp.Error(response), response.StatusCode);
        }

        if (answer is null)
            throw HostingError.InvalidResponse("unexpected JSON for the token");
        if (answer.AccessToken is not { } token)
        {
            if (answer.Error is not { } code)
                throw HostingError.InvalidResponse("neither a token nor an error");
            throw Scrubbed(
                isRefresh ? HostingError.Http(400, code) : CodeFlowError.Failed(code, answer.ErrorDescription), 400);
        }

        if (!HostingHttp.IsUsableToken(token)
            || (answer.RefreshToken is { } refresh && !HostingHttp.IsUsableToken(refresh)))
        {
            throw HostingError.InvalidResponse("an unusable token");
        }

        return new DeviceFlow.Token(token, answer.RefreshToken, answer.ExpiresIn);
    }

    /// <summary>Swift's <c>try? decode(Answer.self)</c>.</summary>
    private static Answer? TryDecode(byte[] data)
    {
        try
        {
            return HostingHttp.Decode<Answer>(data);
        }
        catch (HostingError)
        {
            return null;
        }
    }

    /// <summary><c>client_id:secret</c> in base64, null without a secret.</summary>
    private string? BasicCredentials() =>
        _clientSecret is null ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{_clientSecret}"));

    /// <summary><paramref name="error"/>, or the bare <paramref name="status"/> without the server's text when that
    /// text holds the secret or the Basic credentials (a server could echo them back).</summary>
    private Exception Scrubbed(Exception error, int status)
    {
        if (_clientSecret is null || BasicCredentials() is not { } basic)
            return error;
        var text = error switch
        {
            HostingError hosting => $"{hosting.Message}\n{hosting.Text}",
            CodeFlowError flow => $"{flow.Message}\n{flow.Code}\n{flow.ErrorDescription}",
            _ => error.Message,
        };
        if (!text.Contains(_clientSecret, StringComparison.Ordinal) && !text.Contains(basic, StringComparison.Ordinal))
            return error;
        return status == 401 ? HostingError.Unauthorized() : HostingError.Http(status, "");
    }

    /// <summary>Whether <paramref name="endpoint"/> is an absolute https URL on a valid host (with an optional port),
    /// without userinfo, a query or a fragment.</summary>
    private static bool IsHttpsEndpoint(Uri endpoint) =>
        endpoint.IsAbsoluteUri && endpoint.Scheme == Uri.UriSchemeHttps
        && HostingHttp.ValidatedHost(endpoint.IsDefaultPort
            ? endpoint.Host
            : string.Create(CultureInfo.InvariantCulture, $"{endpoint.Host}:{endpoint.Port}")) is not null
        && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;

    /// <summary>
    /// Whether <paramref name="text"/> has only characters a URI reference may have (RFC 3986: unreserved,
    /// <c>:/?#@</c>, sub-delims, and <c>%</c> followed by two hex digits), as Foundation's <c>URLComponents(string:)</c>
    /// refuses anything else.
    /// </summary>
    private static bool IsUriReference(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c == '%')
            {
                if (index + 2 >= text.Length || !char.IsAsciiHexDigit(text[index + 1]) || !char.IsAsciiHexDigit(text[index + 2]))
                    return false;
                index += 2;
            }
            else if (!char.IsAsciiLetterOrDigit(c) && !"-._~:/?#@!$&'()*+,;=".Contains(c, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><paramref name="text"/> percent-decoded as UTF-8 (a <c>+</c> stays a <c>+</c>); null when the bytes are
    /// not UTF-8, as Foundation's <c>removingPercentEncoding</c>. Escapes are already checked
    /// (<see cref="IsUriReference"/>).</summary>
    private static string? PercentDecoded(string text)
    {
        if (!text.Contains('%', StringComparison.Ordinal))
            return text;
        var bytes = new List<byte>(text.Length);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '%')
            {
                bytes.Add(byte.Parse(text.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                index += 2;
            }
            else
            {
                bytes.Add((byte)text[index]);
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes.ToArray());
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>32 bytes from the system's cryptographically secure generator, base64url without padding: 43 URL-safe
    /// characters, also a valid PKCE verifier.</summary>
    private static string RandomToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>The PKCE S256 challenge of <paramref name="verifier"/>: base64url(SHA-256(verifier)) without
    /// padding.</summary>
    private static string Challenge(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    /// <summary>A loopback redirect URI as written: <c>http://</c>, <c>127.0.0.1</c> or <c>localhost</c>, a port in
    /// digits, and an optional path of RFC 3986 path characters (no query, no fragment, no userinfo).</summary>
    [GeneratedRegex(@"^http://(?<host>127\.0\.0\.1|localhost):(?<port>[0-9]{1,5})(?<path>/[A-Za-z0-9\-._~!$&'()*+,;=:@%/]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LoopbackRedirect();
}
