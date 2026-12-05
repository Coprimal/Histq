// What a code host request can fail with. Ported from GitHubClient.swift at 76522de (HostingError, line 12). Every text
// a case carries goes through DisplayText.RedactSecrets when the error is made, so no factory can put a token into the
// error, its Message or its description.
using System.Globalization;

namespace Histq.Core;

/// <summary>The cases of <see cref="HostingError"/>, as the Mac enum's.</summary>
public enum HostingErrorKind
{
    /// <summary>A host name that is not a plain DNS name with an optional port.</summary>
    InvalidHost,

    /// <summary>A token with whitespace, control or non-ASCII characters (it would break the header).</summary>
    InvalidToken,

    /// <summary>The repository is on another host than the client's.</summary>
    WrongHost,

    /// <summary>401: the token is missing, revoked or expired.</summary>
    Unauthorized,

    /// <summary>403 that is not a rate limit (missing scope, SSO not authorized, blocked).</summary>
    Forbidden,

    /// <summary>404, which GitHub also answers for a private repository the token cannot see.</summary>
    NotFound,

    /// <summary>The hourly quota is used up (<c>X-RateLimit-Remaining: 0</c>); the reset time from
    /// <c>X-RateLimit-Reset</c>.</summary>
    RateLimited,

    /// <summary>A secondary (abuse) limit: 429, <c>Retry-After</c>, or a 403 that says so.</summary>
    SecondaryRateLimited,

    /// <summary>422: the host refused the request's fields (a pull request that already exists, an unknown
    /// branch).</summary>
    ValidationFailed,

    /// <summary>409 on a merge: the head is no longer the commit the merge pinned (pushed to since it was
    /// reviewed).</summary>
    HeadChanged,

    /// <summary>A GraphQL request the host answered with 200 and an <c>errors</c> array (an unknown thread, no
    /// permission); the first error's message.</summary>
    GraphQL,

    /// <summary>Any other status.</summary>
    Http,

    /// <summary>A body that is not the expected JSON, or a <c>Link</c> to another origin.</summary>
    InvalidResponse,

    /// <summary>The request did not complete (offline, timeout, TLS).</summary>
    Transport,
}

/// <summary>
/// A code host request that failed. Equal when the kind and every value are equal. <see cref="Exception.Message"/> is
/// <see cref="Description()"/> (GitHub's wording); its texts are redacted (<see cref="DisplayText.RedactSecrets"/>).
/// </summary>
public sealed class HostingError : Exception, IEquatable<HostingError>
{
    private HostingError(
        HostingErrorKind kind, string? text = null, int? status = null, int? retryAfterSeconds = null,
        DateTimeOffset? resetsAt = null)
        : base(Describe(kind, Redacted(text), status, retryAfterSeconds, resetsAt, "GitHub", "pull request"))
    {
        Kind = kind;
        Text = Redacted(text);
        Status = status;
        RetryAfterSeconds = retryAfterSeconds;
        ResetsAt = resetsAt;
    }

    public HostingErrorKind Kind { get; }

    /// <summary>The case's text, redacted: the host name of <see cref="HostingErrorKind.InvalidHost"/> and
    /// <see cref="HostingErrorKind.WrongHost"/>, the host's message, or the detail of
    /// <see cref="HostingErrorKind.InvalidResponse"/> and <see cref="HostingErrorKind.Transport"/>; null for the cases
    /// without one.</summary>
    public string? Text { get; }

    /// <summary>The HTTP status of <see cref="HostingErrorKind.Http"/>, else null.</summary>
    public int? Status { get; }

    /// <summary>The <c>Retry-After</c> seconds of <see cref="HostingErrorKind.SecondaryRateLimited"/>, when the host
    /// gave them.</summary>
    public int? RetryAfterSeconds { get; }

    /// <summary>When the quota of <see cref="HostingErrorKind.RateLimited"/> resets, when the host said.</summary>
    public DateTimeOffset? ResetsAt { get; }

    public static HostingError InvalidHost(string name) => new(HostingErrorKind.InvalidHost, name);

    public static HostingError InvalidToken() => new(HostingErrorKind.InvalidToken);

    public static HostingError WrongHost(string other) => new(HostingErrorKind.WrongHost, other);

    public static HostingError Unauthorized() => new(HostingErrorKind.Unauthorized);

    public static HostingError Forbidden(string message) => new(HostingErrorKind.Forbidden, message);

    public static HostingError NotFound() => new(HostingErrorKind.NotFound);

    public static HostingError RateLimited(DateTimeOffset? resetsAt) =>
        new(HostingErrorKind.RateLimited, resetsAt: resetsAt);

    public static HostingError SecondaryRateLimited(int? retryAfterSeconds) =>
        new(HostingErrorKind.SecondaryRateLimited, retryAfterSeconds: retryAfterSeconds);

    public static HostingError ValidationFailed(string message) => new(HostingErrorKind.ValidationFailed, message);

    public static HostingError HeadChanged() => new(HostingErrorKind.HeadChanged);

    public static HostingError GraphQL(string message) => new(HostingErrorKind.GraphQL, message);

    public static HostingError Http(int status, string message) => new(HostingErrorKind.Http, message, status);

    public static HostingError InvalidResponse(string detail) => new(HostingErrorKind.InvalidResponse, detail);

    public static HostingError Transport(string detail) => new(HostingErrorKind.Transport, detail);

    /// <summary>The description with GitHub's names (the Mac <c>description</c>).</summary>
    public string Description() => Message;

    /// <summary>The description with <paramref name="host"/> as the host's product name ("GitLab") and
    /// <paramref name="pullRequest"/> as what it calls a pull request ("merge request").</summary>
    public string Description(string host, string pullRequest) =>
        Describe(Kind, Text, Status, RetryAfterSeconds, ResetsAt, host, pullRequest);

    public bool Equals(HostingError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && Status == other.Status && RetryAfterSeconds == other.RetryAfterSeconds && ResetsAt == other.ResetsAt;

    public override bool Equals(object? obj) => Equals(obj as HostingError);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Text is null ? 0 : StringComparer.Ordinal.GetHashCode(Text), Status, RetryAfterSeconds, ResetsAt);

    private static string? Redacted(string? text) => text is null ? null : DisplayText.RedactSecrets(text);

    private static string Describe(
        HostingErrorKind kind, string? text, int? status, int? retryAfterSeconds, DateTimeOffset? resetsAt, string host,
        string pullRequest) =>
        kind switch
        {
            HostingErrorKind.InvalidHost => $"Not a valid {host} host: {text}",
            HostingErrorKind.InvalidToken => $"The {host} token has characters a token cannot have.",
            HostingErrorKind.WrongHost => $"The repository is on {text}, not on this account's host.",
            HostingErrorKind.Unauthorized => $"{host} refused the token (revoked or expired). Connect the account again.",
            HostingErrorKind.Forbidden => $"{host} refused the request: {text}",
            HostingErrorKind.NotFound => $"Not found on {host} (or the account cannot see it).",
            HostingErrorKind.RateLimited => resetsAt is { } reset
                ? $"{host}'s rate limit is used up until {reset.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}."
                : $"{host}'s rate limit is used up.",
            HostingErrorKind.SecondaryRateLimited => retryAfterSeconds is { } seconds
                ? $"{host} asks to slow down; retry in {seconds} s."
                : $"{host} asks to slow down.",
            HostingErrorKind.ValidationFailed => $"{host} refused the request: {text}",
            HostingErrorKind.HeadChanged => $"The {pullRequest}'s head changed: reload and review it again.",
            HostingErrorKind.GraphQL => $"{host} refused the request: {text}",
            HostingErrorKind.Http => $"{host} answered {status}: {text}",
            HostingErrorKind.InvalidResponse => $"Unexpected answer from {host}: {text}",
            HostingErrorKind.Transport => $"Could not reach {host}: {text}",
            _ => $"{host} request failed.",
        };
}
