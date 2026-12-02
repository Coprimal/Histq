// The code host tokens git gets for a profile: each account's token read from the credential store into a
// GitCredential. Ported from HostingTokens.credentials(for:) in App/Support/KeychainStore.swift at 24127bc: the token
// is the item `<kind>.<PROFILEID>.<host>` (KeychainStore.hostingAccount; its `.oauth` record holds the refresh token,
// never a token for git). The OAuth refresher is not ported (M8): a token is used as stored. Tokens are never logged:
// a failure says the host and the Win32 code or the error's type only.
using System.ComponentModel;
using System.Diagnostics;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Support;

internal static class HostingTokens
{
    /// <summary>The <c>HostingKind</c> raw value the Mac saves and names its items with.</summary>
    public static string RawKind(HostingKind kind) => kind switch
    {
        HostingKind.GitHub => "github",
        HostingKind.GitLab => "gitlab",
        HostingKind.BitbucketCloud => "bitbucketCloud",
        HostingKind.BitbucketDataCenter => "bitbucketDataCenter",
        HostingKind.AzureDevOps => "azureDevOps",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The token's target of <paramref name="account"/> of profile <paramref name="profileId"/>. Throws
    /// <see cref="ArgumentException"/> when the account's host is not a valid host.</summary>
    public static CredentialTarget Target(HostingAccount account, Guid profileId) =>
        new(RawKind(account.Kind), profileId, account.Host);

    /// <summary>
    /// What git gets for <paramref name="profile"/>: one credential per account of the profile that has a usable token
    /// (<see cref="HostingHttp.IsUsableToken"/>), for the account's host; an account whose token is missing, unusable
    /// or cannot be read is left out (logged). Empty without a profile. Reads <paramref name="store"/> off the UI
    /// thread; never faults.
    /// </summary>
    public static Task<IReadOnlyList<GitCredential>> CredentialsAsync(Profile? profile, ICredentialStore store)
    {
        if (profile is null || profile.Accounts.Count == 0) return Task.FromResult<IReadOnlyList<GitCredential>>([]);
        return Task.Run<IReadOnlyList<GitCredential>>(() =>
        {
            var credentials = new List<GitCredential>();
            foreach (var account in profile.Accounts)
            {
                if (Token(account, profile.Id, store) is { } token)
                    credentials.Add(new GitCredential(account.Kind, account.Host, Username(account), token));
            }
            return credentials;
        });
    }

    /// <summary>
    /// The username git sends with the token: the account's <c>gitUsername</c>, else <c>x-access-token</c> for GitHub,
    /// <c>oauth2</c> for GitLab, <c>x-token-auth</c> for Bitbucket Cloud and the login for Bitbucket Data Center (the
    /// name its HTTP access tokens go with) and Azure DevOps (whose token reaches git as a Bearer header without it).
    /// One <see cref="GitCredential.IsSafeUsername"/> rejects gets the credential dropped by GitInvocation.
    /// </summary>
    public static string Username(HostingAccount account) => account.GitUsername ?? account.Kind switch
    {
        HostingKind.GitHub => "x-access-token",
        HostingKind.GitLab => "oauth2",
        HostingKind.BitbucketCloud => "x-token-auth",
        _ => account.Login,
    };

    private static string? Token(HostingAccount account, Guid profileId, ICredentialStore store)
    {
        string? token;
        try
        {
            token = store.Read(Target(account, profileId));
        }
        catch (ArgumentException)
        {
            // The host came from profiles.json and failed the target's check: not written to the log as it is.
            Trace.WriteLine("Histq: no token for git: an account's host is not a valid host name");
            return null;
        }
        catch (Win32Exception error)
        {
            Trace.WriteLine($"Histq: no token of {account.Host} for git: Win32 error {error.NativeErrorCode}");
            return null;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: no token of {account.Host} for git: {error.GetType().Name}");
            return null;
        }

        if (token is null) return null;
        if (HostingHttp.IsUsableToken(token)) return token;
        Trace.WriteLine($"Histq: the token of {account.Host} is not usable by git");
        return null;
    }
}
