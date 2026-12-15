// The OAuth device flow (RFC 8628) of GitHub and GitLab: StartAsync asks for a user code the user types at the
// verification URL, then WaitForTokenAsync polls the token endpoint until the user approves. GitHub's endpoints are
// `https://<host>/login/device/code` and `https://<host>/login/oauth/access_token` (the web host, not the API host),
// GitLab's `https://<host>[/<basePath>]/oauth/authorize_device` and `.../oauth/token`. Both report the flow's states as
// `error` codes, GitHub in a 200 answer and GitLab (as RFC 8628 says) in a 400, read either way:
// `authorization_pending` (poll again), `slow_down` (wait 5 s longer from now on), `expired_token` and `access_denied`.
// The wait is an injected delay, so tests never wait, and the time slept counts against the code's `expires_in` so a
// flow cannot poll forever. RefreshAsync trades a refresh token for new tokens at the same token endpoint. A GitLab
// request never follows a redirect off its origin or outside `<basePath>/oauth`.
//
// Ported from DeviceFlow.swift at 76522de. Differences from the Swift struct:
// - Every request goes through HostingHttp.LoadAsync with the injected HttpClient (default HostingHttp.Client), as the
//   Mac passes HostingHTTP.session, so the request observer and the stub handlers see each one.
// - DeviceCode's `device_code` is `Code` (C# forbids a member named as its type), and its ToString leaves it out.
// - DeviceFlowError's host texts (code, description) go through DisplayText.RedactSecrets, as HostingError's do.
// - GitLabClient.basePathSegments is BasePathSegments here (GitLabClient.BasePathSegments calls it).
// - The host's `interval` (also after `slow_down`) is kept within 1..MaxPollInterval seconds and its `expires_in` at
//   most MaxExpiresIn seconds, so a host cannot make a flow sleep for days (Task.Delay throws past ~49 days) or poll
//   forever; the Mac takes both as sent.
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;

namespace Histq.Core;

/// <summary>The cases of <see cref="DeviceFlowError"/>, as the Mac enum's.</summary>
public enum DeviceFlowErrorKind
{
    /// <summary>No OAuth client ID (the GitHub or GitLab client ID is empty).</summary>
    MissingClientId,

    /// <summary>The user did not enter the code in time.</summary>
    Expired,

    /// <summary>The user pressed Cancel on the host.</summary>
    AccessDenied,

    /// <summary>Any other OAuth error code (<c>device_flow_disabled</c>, <c>incorrect_client_credentials</c>...).</summary>
    Failed,
}

/// <summary>
/// A device flow that did not end with a token. Equal when the kind, code and description are equal.
/// <see cref="Exception.Message"/> is the GitHub wording; <see cref="Description(string)"/> names another host. The
/// host's code and description are redacted (<see cref="DisplayText.RedactSecrets"/>).
/// </summary>
public sealed class DeviceFlowError : Exception, IEquatable<DeviceFlowError>
{
    private DeviceFlowError(DeviceFlowErrorKind kind, string? code = null, string? errorDescription = null)
        : base(Describe(kind, Redacted(code), Redacted(errorDescription), "GitHub"))
    {
        Kind = kind;
        Code = Redacted(code);
        ErrorDescription = Redacted(errorDescription);
    }

    public DeviceFlowErrorKind Kind { get; }

    /// <summary>The OAuth error code of <see cref="DeviceFlowErrorKind.Failed"/>, else null.</summary>
    public string? Code { get; }

    /// <summary>The host's <c>error_description</c> of <see cref="DeviceFlowErrorKind.Failed"/>, when it sent
    /// one.</summary>
    public string? ErrorDescription { get; }

    public static DeviceFlowError MissingClientId() => new(DeviceFlowErrorKind.MissingClientId);

    public static DeviceFlowError Expired() => new(DeviceFlowErrorKind.Expired);

    public static DeviceFlowError AccessDenied() => new(DeviceFlowErrorKind.AccessDenied);

    public static DeviceFlowError Failed(string code, string? errorDescription) =>
        new(DeviceFlowErrorKind.Failed, code, errorDescription);

    /// <summary>The user-facing text, naming the host's product (<paramref name="provider"/>: "GitHub",
    /// "GitLab").</summary>
    public string Description(string provider) => Describe(Kind, Code, ErrorDescription, provider);

    public bool Equals(DeviceFlowError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Code, other.Code, StringComparison.Ordinal)
        && string.Equals(ErrorDescription, other.ErrorDescription, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as DeviceFlowError);

    public override int GetHashCode() => HashCode.Combine(
        Kind, Code is null ? 0 : StringComparer.Ordinal.GetHashCode(Code),
        ErrorDescription is null ? 0 : StringComparer.Ordinal.GetHashCode(ErrorDescription));

    private static string? Redacted(string? text) => text is null ? null : DisplayText.RedactSecrets(text);

    private static string Describe(DeviceFlowErrorKind kind, string? code, string? description, string provider) =>
        kind switch
        {
            DeviceFlowErrorKind.MissingClientId => provider == "GitHub"
                ? "No GitHub OAuth App client ID is set."
                : $"No {provider} application ID is set.",
            DeviceFlowErrorKind.Expired => "The code expired before it was entered. Start again.",
            DeviceFlowErrorKind.AccessDenied => $"The authorization was cancelled on {provider}.",
            _ => $"{provider} sign-in failed ({code})" + (description is null ? "." : $": {description}"),
        };
}

/// <summary>The OAuth device flow of GitHub (and GitHub Enterprise Server) and GitLab.</summary>
public sealed class DeviceFlow
{
    private const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    /// <summary>The longest wait between polls, in seconds, whatever the host's <c>interval</c> or <c>slow_down</c>
    /// says.</summary>
    internal const int MaxPollInterval = 60;

    /// <summary>The longest a flow polls, in seconds, whatever the host's <c>expires_in</c> says (GitHub's codes last
    /// 900 s).</summary>
    internal const int MaxExpiresIn = 1800;

    private readonly string _webBase;
    private readonly HttpClient _client;
    private readonly Func<TimeSpan, CancellationToken, Task> _sleep;

    /// <summary>
    /// A flow on <paramref name="host"/> for the OAuth app <paramref name="clientId"/>. <paramref name="scopes"/>
    /// (null for the kind's own): on GitHub <c>repo</c> for private repositories and HTTPS pushes, <c>read:org</c> for
    /// organization repositories, <c>workflow</c> because GitHub refuses a push that changes <c>.github/workflows</c>
    /// without it; on GitLab <c>api</c>, <c>read_user</c>, <c>read_repository</c> and <c>write_repository</c>.
    /// <paramref name="basePath"/> is GitLab's relative URL root (ignored for GitHub). Requests go through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>); <paramref name="sleep"/> is the wait
    /// between polls (default <see cref="Task.Delay(TimeSpan, CancellationToken)"/>). Throws
    /// <see cref="HostingError"/> <see cref="HostingErrorKind.InvalidHost"/> or <see cref="DeviceFlowError"/>
    /// <see cref="DeviceFlowErrorKind.MissingClientId"/>.
    /// </summary>
    public DeviceFlow(
        string clientId, HostingKind kind = HostingKind.GitHub, string host = "github.com", string? basePath = null,
        IReadOnlyList<string>? scopes = null, HttpClient? client = null,
        Func<TimeSpan, CancellationToken, Task>? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        ArgumentNullException.ThrowIfNull(host);
        var segments = kind == HostingKind.GitLab ? BasePathSegments(basePath) : [];
        var webBase = HostingHttp.ValidatedHost(host) is { } valid && segments is not null
            ? $"https://{valid}" + string.Concat(segments.Select(segment => "/" + segment))
            : null;
        if (webBase is null || !Uri.TryCreate(webBase, UriKind.Absolute, out _))
            throw HostingError.InvalidHost(host);
        if (string.IsNullOrWhiteSpace(clientId))
            throw DeviceFlowError.MissingClientId();
        Kind = kind;
        Host = HostingHttp.ValidatedHost(host)!;
        BasePath = segments!;
        ClientId = clientId;
        Scopes = scopes ?? (kind == HostingKind.GitHub
            ? ["repo", "read:org", "workflow"]
            : ["api", "read_user", "read_repository", "write_repository"]);
        _webBase = webBase;
        _client = client ?? HostingHttp.Client;
        _sleep = sleep ?? ((delay, token) => Task.Delay(delay, token));
    }

    public HostingKind Kind { get; }

    /// <summary>The lowercase host, with an optional port.</summary>
    public string Host { get; }

    /// <summary>GitLab's relative URL root as segments; always empty for GitHub.</summary>
    public IReadOnlyList<string> BasePath { get; }

    public string ClientId { get; }

    public IReadOnlyList<string> Scopes { get; }

    public override string ToString() => $"DeviceFlow({Kind}, {Host})";

    /// <summary>What <see cref="StartAsync"/> returns: show <see cref="UserCode"/> and open
    /// <see cref="VerificationUri"/>. Its ToString leaves out <see cref="Code"/>.</summary>
    /// <param name="Code">The device code the polls send (<c>device_code</c>).</param>
    /// <param name="VerificationUriComplete"><see cref="VerificationUri"/> with the user code filled in, when the host
    /// sends it (GitLab).</param>
    /// <param name="ExpiresIn">Seconds until the codes expire.</param>
    /// <param name="Interval">Seconds to wait between polls.</param>
    [DebuggerDisplay("{ToString(),nq}")]
    public sealed record DeviceCode(
        [property: JsonPropertyName("device_code"), DebuggerBrowsable(DebuggerBrowsableState.Never)] string Code,
        [property: JsonPropertyName("user_code")] string UserCode,
        [property: JsonPropertyName("verification_uri")] string VerificationUri,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("interval")] int Interval,
        [property: JsonPropertyName("verification_uri_complete")] string? VerificationUriComplete = null)
    {
        public override string ToString() => string.Create(
            CultureInfo.InvariantCulture,
            $"DeviceFlow.DeviceCode(userCode: {UserCode}, verificationUri: {VerificationUri}, expiresIn: {ExpiresIn}, interval: {Interval})");
    }

    /// <summary>What <see cref="WaitForTokenAsync"/> and the refreshes return. <see cref="RefreshToken"/> and
    /// <see cref="ExpiresIn"/> are there only when the host sends them (GitLab's documented device grant has no refresh
    /// token). Its ToString and debugger views never show the tokens.</summary>
    /// <param name="ExpiresIn">Seconds until the access token expires.</param>
    [DebuggerDisplay("{ToString(),nq}")]
    public sealed record Token(
        [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string AccessToken,
        [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string? RefreshToken = null,
        int? ExpiresIn = null)
    {
        public override string ToString() =>
            $"DeviceFlow.Token(refresh: {(RefreshToken is null ? "none" : "set")}, expiresIn: {ExpiresIn?.ToString(CultureInfo.InvariantCulture) ?? "none"})";
    }

    /// <summary>Asks for a device code and a user code. Throws <see cref="DeviceFlowError"/>
    /// <see cref="DeviceFlowErrorKind.Failed"/> for an OAuth error, else a <see cref="HostingError"/>.</summary>
    public async Task<DeviceCode> StartAsync(CancellationToken cancellationToken = default)
    {
        string[] path = Kind == HostingKind.GitHub ? ["login", "device", "code"] : ["oauth", "authorize_device"];
        var data = await PostAsync(
            path, new Dictionary<string, string> { ["client_id"] = ClientId, ["scope"] = string.Join(" ", Scopes) },
            cancellationToken).ConfigureAwait(false);
        if (TryDecode(data) is { Error: { } code } failure)
            throw DeviceFlowError.Failed(code, failure.ErrorDescription);
        return HostingHttp.Decode<DeviceCode>(data);
    }

    /// <summary>
    /// Polls until the user approves and returns the tokens, waiting the code's interval (1 to
    /// <see cref="MaxPollInterval"/> s) between polls for at most its <c>expires_in</c> (up to
    /// <see cref="MaxExpiresIn"/> s). Throws <see cref="DeviceFlowError"/>
    /// (<see cref="DeviceFlowErrorKind.Expired"/>, <see cref="DeviceFlowErrorKind.AccessDenied"/> or
    /// <see cref="DeviceFlowErrorKind.Failed"/>), a <see cref="HostingError"/> for an HTTP failure or an unusable token,
    /// or <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<Token> WaitForTokenAsync(DeviceCode code, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(code);
        string[] path = Kind == HostingKind.GitHub ? ["login", "oauth", "access_token"] : ["oauth", "token"];
        long interval = Math.Clamp(code.Interval, 1, MaxPollInterval);
        long expiresIn = Math.Min(code.ExpiresIn, MaxExpiresIn);
        long waited = 0;
        while (true)
        {
            if (waited >= expiresIn)
                throw DeviceFlowError.Expired();
            await _sleep(TimeSpan.FromSeconds(interval), cancellationToken).ConfigureAwait(false);
            waited += interval;
            cancellationToken.ThrowIfCancellationRequested();
            var data = await PostAsync(
                path,
                new Dictionary<string, string>
                {
                    ["client_id"] = ClientId, ["device_code"] = code.Code, ["grant_type"] = DeviceGrant,
                },
                cancellationToken, errorIsAnswer: Kind == HostingKind.GitLab).ConfigureAwait(false);
            var answer = HostingHttp.Decode<Answer>(data);
            if (answer.AccessToken is { } token)
                return UsableToken(token, answer);
            switch (answer.Error)
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    // Every later poll waits 5 s longer; GitHub may also say the new interval itself.
                    interval = Math.Min(Math.Max(interval + 5, answer.Interval ?? 0), MaxPollInterval);
                    break;
                case "expired_token":
                    throw DeviceFlowError.Expired();
                case "access_denied":
                    throw DeviceFlowError.AccessDenied();
                case { } other:
                    throw DeviceFlowError.Failed(other, answer.ErrorDescription);
                case null:
                    throw HostingError.InvalidResponse("neither a token nor an error");
            }
        }
    }

    /// <summary>
    /// A new access token for <paramref name="refreshToken"/> (<c>grant_type=refresh_token</c>, RFC 6749 section 6)
    /// from the token endpoint. A rejected grant throws as <see cref="OAuthRefresher"/> expects:
    /// <see cref="HostingErrorKind.Unauthorized"/> for a 401, <see cref="HostingErrorKind.Http"/> 400 for a 400
    /// (<c>invalid_grant</c>) or an OAuth error in a 200 answer; any other failure is another
    /// <see cref="HostingError"/>.
    /// </summary>
    public async Task<Token> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(refreshToken);
        string[] path = Kind == HostingKind.GitHub ? ["login", "oauth", "access_token"] : ["oauth", "token"];
        var data = await PostAsync(
            path,
            new Dictionary<string, string>
            {
                ["client_id"] = ClientId, ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken,
            },
            cancellationToken, oauthErrors: false).ConfigureAwait(false);
        var answer = HostingHttp.Decode<Answer>(data);
        if (answer.AccessToken is not { } token)
        {
            throw answer.Error is { } code
                ? HostingError.Http(400, code)
                : HostingError.InvalidResponse("neither a token nor an error");
        }

        return UsableToken(token, answer);
    }

    /// <summary>The token endpoint's answer: tokens, or an OAuth error code (with a new <c>interval</c> for
    /// <c>slow_down</c>).</summary>
    private sealed record Answer(
        [property: JsonPropertyName("access_token")] string? AccessToken = null,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken = null,
        [property: JsonPropertyName("expires_in")] int? ExpiresIn = null,
        [property: JsonPropertyName("error")] string? Error = null,
        [property: JsonPropertyName("error_description")] string? ErrorDescription = null,
        [property: JsonPropertyName("interval")] int? Interval = null)
    {
        // Never print the tokens.
        public override string ToString() => "DeviceFlow.Answer";
    }

    /// <summary><paramref name="token"/> and <paramref name="answer"/>'s other fields as a <see cref="Token"/>; throws
    /// <see cref="HostingErrorKind.InvalidResponse"/> when a token could not go in a header.</summary>
    private static Token UsableToken(string token, Answer answer)
    {
        if (!HostingHttp.IsUsableToken(token)
            || (answer.RefreshToken is { } refresh && !HostingHttp.IsUsableToken(refresh)))
        {
            throw HostingError.InvalidResponse("an unusable token");
        }

        return new Token(token, answer.RefreshToken, answer.ExpiresIn);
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

    /// <summary>
    /// A form POST asking for JSON. An HTTP failure with an OAuth error code is returned as the answer when
    /// <paramref name="errorIsAnswer"/> (GitLab's polls), else it throws <see cref="DeviceFlowError"/>
    /// <see cref="DeviceFlowErrorKind.Failed"/>; one without, any HTTP failure without <paramref name="oauthErrors"/>
    /// (a refresh), or a GitLab 404, becomes a <see cref="HostingError"/>. GitLab's requests refuse a redirect outside
    /// <c>&lt;basePath&gt;/oauth</c>.
    /// </summary>
    private async Task<byte[]> PostAsync(
        string[] segments, Dictionary<string, string> form, CancellationToken cancellationToken,
        bool errorIsAnswer = false, bool oauthErrors = true)
    {
        var url = new Uri(_webBase + string.Concat(segments.Select(segment => "/" + segment)), UriKind.Absolute);
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", "Histq");
        request.Content = FormContent(form);
        var prefix = Kind == HostingKind.GitLab ? new Uri(_webBase + "/oauth", UriKind.Absolute).AbsolutePath : null;
        var response = await HostingHttp.LoadAsync(request, _client, prefix, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is >= 200 and < 300)
            return response.Body;

        // A GitLab without the endpoint (no device grant) may still send an `error` in its 404 body.
        if (!oauthErrors || (Kind != HostingKind.GitHub && response.StatusCode == 404))
            throw HostingHttp.Error(response);
        var answer = TryDecode(response.Body);
        if (errorIsAnswer && answer?.Error is not null)
            return response.Body;
        if (answer?.Error is { } code)
            throw DeviceFlowError.Failed(code, answer.ErrorDescription);
        throw HostingHttp.Error(response);
    }

    /// <summary><paramref name="form"/> as an <c>application/x-www-form-urlencoded</c> body
    /// (<see cref="FormEncoded"/>), the content type without a charset.</summary>
    internal static ByteArrayContent FormContent(IReadOnlyDictionary<string, string> form)
    {
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(FormEncoded(form)));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        return content;
    }

    /// <summary><c>application/x-www-form-urlencoded</c>, names sorted, with only unreserved characters (ASCII letters
    /// and digits, <c>-._~</c>) left as they are: every other UTF-8 byte is <c>%XX</c> (a space is <c>%20</c>, never
    /// <c>+</c>).</summary>
    internal static string FormEncoded(IReadOnlyDictionary<string, string> form)
    {
        ArgumentNullException.ThrowIfNull(form);
        return string.Join(
            "&",
            form.OrderBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => $"{PercentEncoded(item.Key)}={PercentEncoded(item.Value)}"));
    }

    private static string PercentEncoded(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var value in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)value;
            if (value < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~'))
                result.Append(c);
            else
                result.Append('%').Append(value.ToString("X2", CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }

    /// <summary>
    /// GitLab's relative URL root (<c>/gitlab/</c>, <c>gitlab</c>) as path segments: empty for none, null when a
    /// segment is empty, <c>.</c>, <c>..</c> or has a character other than ASCII letters, digits and <c>-_.~</c>. The
    /// Mac's GitLabClient.basePathSegments, which the GitLab client's port should share.
    /// </summary>
    internal static IReadOnlyList<string>? BasePathSegments(string? basePath)
    {
        var trimmed = (basePath ?? "").Trim('/');
        if (trimmed.Length == 0)
            return [];
        var segments = trimmed.Split('/');
        return segments.All(segment =>
            segment.Length > 0 && segment is not ("." or "..")
            && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~'))
            ? segments
            : null;
    }
}
