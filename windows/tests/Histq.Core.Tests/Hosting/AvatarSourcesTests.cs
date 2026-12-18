// The real avatars' URL rules, fetch and disk cache. The Mac has no tests for AvatarStore.swift at 76522de: these rows
// are derived from its source (AvatarStore.identity, gitHubEmail, hostedIdentity, AvatarLoader.url / load,
// HTTPSOnly), plus the Windows security rows (userinfo, ports, backslash, IDN, token-shaped URLs, anonymous requests,
// capped bodies, redirects, local and IP-literal hosts).
using System.Security.Cryptography;
using System.Text;

namespace Histq.Core.Tests;

public sealed class AvatarSourcesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AdaHash = "b5fc85e55755f9e0d030a10ab4429b6b2944855f9a0d60077fe832becbc41d72";

    [Fact]
    public void IdentityIsTheTrimmedLowercasedEmailElseTheName()
    {
        Assert.Equal("ada@example.com", AvatarSources.Identity("  Ada@Example.COM\n", "Ada"));
        Assert.Equal("name:Ada Lovelace", AvatarSources.Identity(" ", "Ada Lovelace"));
        Assert.Equal(AdaHash, AvatarSources.Hash("ada@example.com"));
    }

    [Fact]
    public void GitHubEmailIsTheNoReplyAddressWithTheIdWhenKnown()
    {
        Assert.Equal("583231+octocat@users.noreply.github.com", AvatarSources.GitHubEmail("octocat", 583231));
        Assert.Equal("octocat@users.noreply.github.com", AvatarSources.GitHubEmail("octocat", null));
        Assert.Equal("583231+octocat@users.noreply.github.com", AvatarSources.GitHubIdentity("OctoCat", 583231));
    }

    [Fact]
    public void GravatarIsTheEmailHashAskingFor404()
    {
        Assert.Equal(
            $"https://gravatar.com/avatar/{AdaHash}?s=40&d=404",
            AvatarSources.Url("ada@example.com", 40)?.AbsoluteUri);
    }

    [Theory]
    [InlineData("583231+octocat@users.noreply.github.com", "https://avatars.githubusercontent.com/u/583231?s=40")]
    [InlineData("octocat@users.noreply.github.com", "https://avatars.githubusercontent.com/octocat?s=40")]
    [InlineData("49699333+dependabot[bot]@users.noreply.github.com", "https://avatars.githubusercontent.com/u/49699333?s=40")]
    [InlineData("github-actions[bot]@users.noreply.github.com", "https://avatars.githubusercontent.com/github-actions?s=40")]
    // An id over 20 digits, or not ASCII digits, falls back to the login.
    [InlineData("123456789012345678901+octocat@users.noreply.github.com", "https://avatars.githubusercontent.com/octocat?s=40")]
    [InlineData("١٢٣+octocat@users.noreply.github.com", "https://avatars.githubusercontent.com/octocat?s=40")]
    public void GitHubNoReplyAddressesUseTheGitHubAvatar(string identity, string expected) =>
        Assert.Equal(expected, AvatarSources.Url(identity, 40)?.AbsoluteUri);

    [Theory]
    [InlineData("bad_login@users.noreply.github.com")]
    [InlineData("x+bad_login@users.noreply.github.com")]
    [InlineData("@users.noreply.github.com")]
    [InlineData("a234567890123456789012345678901234567890@users.noreply.github.com")]
    [InlineData("name:Ada")]
    [InlineData("owner:github.com/coprimal")]
    [InlineData("avatar:http://gitlab.com/a.png")]
    [InlineData("avatar:https://user:pw@gitlab.com/a.png")]
    [InlineData("avatar:https://gitlаb.com/a.png")]
    [InlineData("avatar:data:image/png;base64,AAAA")]
    public void IdentitiesWithoutAUsableUrlLoadNothing(string identity) => Assert.Null(AvatarSources.Url(identity, 40));

    [Fact]
    public void AnAvatarIdentityLoadsItsUrl() =>
        Assert.Equal(
            "https://gitlab.com/uploads/-/system/user/avatar/1001/avatar.png",
            AvatarSources.Url("avatar:https://gitlab.com/uploads/-/system/user/avatar/1001/avatar.png", 40)?.AbsoluteUri);

    [Fact]
    public void BotsAndLoadableAuthors()
    {
        Assert.True(AvatarSources.IsGitHubBot("dependabot[bot]@users.noreply.github.com"));
        Assert.True(AvatarSources.IsGitHubBot("49699333+dependabot[bot]@users.noreply.github.com"));
        Assert.False(AvatarSources.IsGitHubBot("octocat@users.noreply.github.com"));
        Assert.True(AvatarSources.IsAuthorLoadable("ada@example.com"));
        Assert.False(AvatarSources.IsAuthorLoadable("name:Ada"));
        Assert.False(AvatarSources.IsAuthorLoadable("owner:github.com/x"));
        Assert.False(AvatarSources.IsAuthorLoadable("avatar:https://gitlab.com/a.png"));
        Assert.False(AvatarSources.IsAuthorLoadable("noreply@github.com"));
        Assert.False(AvatarSources.IsAuthorLoadable("commits-noreply@bitbucket.org"));
        Assert.True(AvatarSources.IsProviderAddress("no-reply@dev.azure.com"));
        Assert.True(AvatarSources.IsProviderAddress("noreply@codeberg.org"));
        Assert.False(AvatarSources.IsProviderAddress("noreply@example.com"));
        Assert.False(AvatarSources.IsProviderAddress("ada@github.com"));
        Assert.False(AvatarSources.IsProviderAddress("noreply"));
    }

    [Theory]
    [InlineData("https://gitlab.com/uploads/-/system/user/avatar/1001/Avatar.PNG", "gitlab.com")]
    [InlineData("https://gitlab.com/uploads/a.png", "GitLab.com")]
    [InlineData("https://git.example.com:8443/uploads/a.png", "git.example.com:8443")]
    [InlineData("https://secure.gravatar.com/avatar/abc?s=80&d=identicon", "gitlab.com")]
    [InlineData("https://gravatar.com/avatar/abc", "bitbucket.org")]
    [InlineData("https://avatar-management--avatars.us-west-2.prod.public.atl-paas.net/initials/AL-5.png", "bitbucket.org")]
    [InlineData("https://bitbucket.org/account/stub/avatar/", "bitbucket.org")]
    [InlineData("https://gitlab.com/uploads/a.png?width=64", "gitlab.com")]
    [InlineData("https://gitlab.com/uploads/a.png#x", "gitlab.com")]
    public void HostedAvatarsOnTheAccountsHostOrItsAvatarServiceAreAccepted(string url, string host) =>
        Assert.Equal("avatar:" + url, AvatarSources.HostedIdentity(url, host));

    [Theory]
    [InlineData(null, "gitlab.com")]
    [InlineData("http://gitlab.com/a.png", "gitlab.com")]
    [InlineData("HTTPS://gitlab.com/a.png", "gitlab.com")]
    [InlineData("data:image/png;base64,AAAA", "gitlab.com")]
    [InlineData("javascript:alert(1)", "gitlab.com")]
    [InlineData("https://evil.example/a.png", "gitlab.com")]
    [InlineData("https://gitlab.com.evil.example/a.png", "gitlab.com")]
    [InlineData("https://gitlab.com:8443/a.png", "gitlab.com")]
    [InlineData("https://git.example.com/a.png", "git.example.com:8443")]
    // Userinfo, in any form.
    [InlineData("https://user:pw@gitlab.com/a.png", "gitlab.com")]
    [InlineData("https://gitlab.com@evil.example/a.png", "gitlab.com")]
    [InlineData("https://gitlab.com\\@evil.example/a.png", "gitlab.com")]
    // Gravatar only for gitlab.com and bitbucket.org, on gravatar.com itself, without a port.
    [InlineData("https://secure.gravatar.com/avatar/abc", "git.example.com")]
    [InlineData("https://gravatar.com.evil.example/avatar/abc", "gitlab.com")]
    [InlineData("https://evilgravatar.com/avatar/abc", "gitlab.com")]
    [InlineData("https://x-gravatar.com/avatar/abc", "gitlab.com")]
    [InlineData("https://gravatar.com:443/avatar/abc", "gitlab.com")]
    [InlineData("https://gravatar.com:8443/avatar/abc", "gitlab.com")]
    // Atlassian's avatar service only for bitbucket.org, without a port.
    [InlineData("https://avatars.atl-paas.net/a.png", "gitlab.com")]
    [InlineData("https://avatars.atl-paas.net:8443/a.png", "bitbucket.org")]
    [InlineData("https://atl-paas.net.evil.example/a.png", "bitbucket.org")]
    // IDN: a look-alike host, as text or punycode.
    [InlineData("https://gitlаb.com/a.png", "gitlab.com")]
    [InlineData("https://xn--gitlb-7ve.com/a.png", "gitlab.com")]
    [InlineData("https://secure.grаvatar.com/avatar/abc", "gitlab.com")]
    // A token-shaped part, a space or a control character.
    [InlineData("https://gitlab.com/a.png?private_token=glpat-abcdefghijklmnopqrst", "gitlab.com")]
    [InlineData("https://gitlab.com/a b.png", "gitlab.com")]
    [InlineData("https://gitlab.com/a\n.png", "gitlab.com")]
    public void OtherHostedAvatarUrlsAreRefused(string? url, string host) =>
        Assert.Null(AvatarSources.HostedIdentity(url, host));

    [Fact]
    public void AnOverlongHostedAvatarUrlIsRefused()
    {
        string url = "https://gitlab.com/" + new string('a', AvatarSources.MaxUrlLength);
        Assert.Null(AvatarSources.HostedIdentity(url, "gitlab.com"));
    }

    // The fetch.

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private static StubReply Image(byte[]? body = null) => new() { Body = body ?? Png };

    [Fact]
    public async Task AFoundAvatarIsItsBodyFetchedAnonymously()
    {
        using var stub = new StubHandler(_ => Image());
        AvatarFetch fetched = await AvatarSources.FetchAsync(new Uri("https://gravatar.com/avatar/x?s=40&d=404"), stub.Client, Ct);
        Assert.Equal(AvatarFetchResult.Found, fetched.Result);
        Assert.Equal(Png, fetched.Data);
        StubRequest request = Assert.Single(stub.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Null(request.Header("Authorization"));
        Assert.Null(request.Header("Cookie"));
        Assert.Equal("", request.Url.UserInfo);
    }

    [Theory]
    [InlineData(404, AvatarFetchResult.NotFound)]
    [InlineData(500, AvatarFetchResult.Failed)]
    [InlineData(403, AvatarFetchResult.Failed)]
    [InlineData(204, AvatarFetchResult.Failed)]
    public async Task OtherStatusesAreAMissOrAFailure(int status, AvatarFetchResult expected)
    {
        using var stub = new StubHandler(_ => new StubReply { Status = status });
        AvatarFetch fetched = await AvatarSources.FetchAsync(new Uri("https://gravatar.com/avatar/x"), stub.Client, Ct);
        Assert.Equal(expected, fetched.Result);
        Assert.Null(fetched.Data);
    }

    [Fact]
    public async Task ATransportFailureIsAFailure()
    {
        using var stub = new StubHandler(_ => StubReply.Failure(new HttpRequestException("offline")));
        Assert.Equal(AvatarFetchResult.Failed, (await AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), stub.Client, Ct)).Result);
    }

    [Fact]
    public async Task ABodyOverTheCapIsRefused()
    {
        using var large = new StubHandler(_ => Image(new byte[AvatarSources.MaxBytes + 1]));
        Assert.Equal(AvatarFetchResult.Failed, (await AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), large.Client, Ct)).Result);

        using var exact = new StubHandler(_ => Image(new byte[AvatarSources.MaxBytes]));
        Assert.Equal(AvatarFetchResult.Found, (await AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), exact.Client, Ct)).Result);

        using var declared = new StubHandler(_ => new StubReply
        {
            Body = Png,
            Headers = new Dictionary<string, string> { ["Content-Length"] = "2000000" },
        });
        Assert.Equal(AvatarFetchResult.Failed, (await AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), declared.Client, Ct)).Result);
    }

    [Fact]
    public void BitbucketAccountsSharingADisplayNameGetDistinctKeys()
    {
        // Two users without a nickname both have the display name "Alex Smith" as their login.
        string? first = AvatarSources.HostedAccountKey("bitbucket.org", "Alex Smith", 11);
        string? second = AvatarSources.HostedAccountKey("Bitbucket.org", "alex smith", 22);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Equal(first, AvatarSources.HostedAccountKey("BITBUCKET.ORG", "Another Name", 11));
    }

    [Fact]
    public void ABitbucketAccountWithoutAnIdHasNoKeyAndOtherHostsKeyByLogin()
    {
        Assert.Null(AvatarSources.HostedAccountKey("bitbucket.org", "Alex Smith", null));
        Assert.Null(AvatarSources.HostedAccountKey("bitbucket.org", "Alex Smith", 0));
        Assert.Equal(
            AvatarSources.HostedAccountKey("gitlab.com", "Octo", 5), AvatarSources.HostedAccountKey("gitlab.com", "octo", null));
        Assert.NotEqual(
            AvatarSources.HostedAccountKey("gitlab.com", "octo", null), AvatarSources.HostedAccountKey("gitlab.com", "cat", null));
        Assert.Null(AvatarSources.HostedAccountKey("gitlab.com", "", null));
    }

    [Fact]
    public async Task RedirectsAreFollowedToHttpsOnly()
    {
        using var stub = new StubHandler(request => request.Url.Host switch
        {
            "bitbucket.org" => StubReply.Redirect("https://avatars.atl-paas.net/a.png"),
            "avatars.atl-paas.net" => Image(),
            _ => null,
        });
        AvatarFetch fetched = await AvatarSources.FetchAsync(new Uri("https://bitbucket.org/account/stub/avatar/"), stub.Client, Ct);
        Assert.Equal(AvatarFetchResult.Found, fetched.Result);
        Assert.Equal(["bitbucket.org", "avatars.atl-paas.net"], stub.Requests.Select(request => request.Url.Host));
        Assert.All(stub.Requests, request => Assert.Null(request.Header("Authorization")));

        using var relative = new StubHandler(request => request.Path == "/octocat" ? StubReply.Redirect("/u/583231") : Image());
        Assert.Equal(
            AvatarFetchResult.Found,
            (await AvatarSources.FetchAsync(new Uri("https://avatars.githubusercontent.com/octocat"), relative.Client, Ct)).Result);
    }

    [Theory]
    [InlineData("http://avatars.atl-paas.net/a.png")]
    [InlineData("https://user:pw@avatars.atl-paas.net/a.png")]
    [InlineData("https://аvatars.example/a.png")]
    [InlineData("data:image/png;base64,AAAA")]
    // Windows: an IP literal or a local host.
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://10.0.0.1/")]
    [InlineData("https://localhost/")]
    [InlineData("https://printer.local/")]
    [InlineData("https://avatars.localhost/a.png")]
    [InlineData("https://metadata.google.internal/a.png")]
    [InlineData("https://intranet/a.png")]
    public async Task ARedirectElsewhereIsRefusedAndNotRequested(string location)
    {
        using var stub = new StubHandler(request => request.Url.Host == "bitbucket.org" ? StubReply.Redirect(location) : Image());
        AvatarFetch fetched = await AvatarSources.FetchAsync(new Uri("https://bitbucket.org/account/stub/avatar/"), stub.Client, Ct);
        Assert.Equal(AvatarFetchResult.Failed, fetched.Result);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task EndlessRedirectsStop()
    {
        using var stub = new StubHandler(request => StubReply.Redirect(request.Path + "x"));
        Assert.Equal(AvatarFetchResult.Failed, (await AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), stub.Client, Ct)).Result);
        Assert.Equal(HostingHttp.MaxRedirects + 1, stub.Requests.Count);
    }

    [Theory]
    [InlineData("http://gravatar.com/a")]
    [InlineData("https://user@gravatar.com/a")]
    public async Task AnUnsafeUrlIsNeverRequested(string url)
    {
        using var stub = new StubHandler(_ => Image());
        Assert.Equal(AvatarFetchResult.Failed, (await AvatarSources.FetchAsync(new Uri(url), stub.Client, Ct)).Result);
        Assert.Empty(stub.Requests);
    }

    // Windows: a self-managed host on a private name or address (the account's own) loads, and may redirect on itself.
    [Theory]
    [InlineData("https://git.corp.internal/a")]
    [InlineData("https://192.168.1.2/a")]
    public async Task AnAccountOnAPrivateHostLoads(string url)
    {
        using var stub = new StubHandler(request => request.Path == "/a" ? StubReply.Redirect(url + "b") : Image());
        Assert.Equal(AvatarFetchResult.Found, (await AvatarSources.FetchAsync(new Uri(url), stub.Client, Ct)).Result);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public void AnAvatarIdentityOnAPrivateHostLoadsItsUrl() =>
        Assert.Equal("https://git.corp.internal/a.png", AvatarSources.Url("avatar:https://git.corp.internal/a.png", 40)?.AbsoluteUri);

    [Fact]
    public async Task TheCallersCancellationIsThrown()
    {
        using var stub = new StubHandler(_ => Image());
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => AvatarSources.FetchAsync(new Uri("https://gravatar.com/a"), stub.Client, cancel.Token));
    }

    // The disk cache and the load.

    private static Task<byte[]?> Decode(byte[] data, CancellationToken _) =>
        Task.FromResult<byte[]?>(data.AsSpan().StartsWith(Png.AsSpan(0, 4)) ? data : null);

    private static Task<byte[]?> Refuse(byte[] data, CancellationToken _) => Task.FromResult<byte[]?>(null);

    [Fact]
    public async Task ALoadedAvatarIsCachedOnDiskAndReadFromThere()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(Path.Combine(folder.FullName, "Avatars"));
            using var stub = new StubHandler(_ => Image());
            Assert.Equal(Png, await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, stub.Client, Ct));
            Assert.Equal(Png, File.ReadAllBytes(Path.Combine(cache.Directory, AdaHash + "-40.img")));
            Assert.Equal(Png, await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, stub.Client, Ct));
            Assert.Single(stub.Requests);
            // Another size is another file.
            Assert.Equal(Png, await AvatarSources.LoadAsync("ada@example.com", 80, cache, Decode, stub.Client, Ct));
            Assert.Equal(2, stub.Requests.Count);
            Assert.Equal("80", stub.Requests[1].Query("s"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A404IsRememberedForSevenDaysAndForgottenOnceFound()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            bool found = false;
            using var stub = new StubHandler(_ => found ? Image() : new StubReply { Status = 404 });
            Assert.Null(await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, stub.Client, Ct));
            string marker = Path.Combine(folder.FullName, AdaHash + ".404");
            Assert.True(File.Exists(marker));
            Assert.Null(await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, stub.Client, Ct));
            Assert.Single(stub.Requests);
            Assert.True(cache.IsKnownMissing("ada@example.com", DateTimeOffset.UtcNow.AddDays(6)));
            Assert.False(cache.IsKnownMissing("ada@example.com", DateTimeOffset.UtcNow.AddDays(8)));

            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddDays(-8));
            found = true;
            Assert.Equal(Png, await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, stub.Client, Ct));
            Assert.Equal(2, stub.Requests.Count);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AFailureOrAnUndecodableBodyIsNotRemembered()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            using var failing = new StubHandler(_ => new StubReply { Status = 500 });
            Assert.Null(await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, failing.Client, Ct));
            using var refused = new StubHandler(_ => Image());
            Assert.Null(await AvatarSources.LoadAsync("ada@example.com", 40, cache, Refuse, refused.Client, Ct));
            Assert.Empty(Directory.GetFiles(folder.FullName));
            // A broken cached file is not used: the network is asked again.
            File.WriteAllBytes(cache.ImageFile("ada@example.com", 40), [1, 2, 3]);
            using var good = new StubHandler(_ => Image());
            Assert.Equal(Png, await AvatarSources.LoadAsync("ada@example.com", 40, cache, Decode, good.Client, Ct));
            Assert.Single(good.Requests);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task IdentitiesWithoutAUrlNeverReachTheNetwork()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            using var stub = new StubHandler(_ => Image());
            Assert.Null(await AvatarSources.LoadAsync("name:Ada", 40, cache, Decode, stub.Client, Ct));
            Assert.Null(await AvatarSources.LoadAsync("owner:github.com/coprimal", 40, cache, Decode, stub.Client, Ct));
            Assert.Null(await AvatarSources.LoadAsync("bad_login@users.noreply.github.com", 40, cache, Decode, stub.Client, Ct));
            Assert.Empty(stub.Requests);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void CacheFilesAreNamedByTheHashNeverTheEmail()
    {
        var cache = new AvatarDiskCache("/c");
        Assert.Equal(Path.Combine("/c", AdaHash + "-40.img"), cache.ImageFile("ada@example.com", 40));
        Assert.Equal(Path.Combine("/c", AdaHash + ".404"), cache.MarkerFile("ada@example.com"));
        Assert.Equal(AdaHash, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("ada@example.com"))));
    }

    // Windows-only rows: the disk cache's trim (the Mac's cache has no cap).

    private static readonly DateTimeOffset TrimNow = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A file of <paramref name="length"/> bytes written <paramref name="daysAgo"/> days before
    /// <see cref="TrimNow"/>.</summary>
    private static string Written(string path, int length, double daysAgo)
    {
        File.WriteAllBytes(path, new byte[length]);
        File.SetLastWriteTimeUtc(path, TrimNow.UtcDateTime.AddDays(-daysAgo));
        return path;
    }

    [Fact]
    public void TrimDeletesTheOldestPicturesOverTheCapDownToTheTarget()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            // Written out of order: the oldest go first whatever the names.
            string[] pictures =
            [
                Written(cache.ImageFile("c@example.com", 40), 10, 3),
                Written(cache.ImageFile("a@example.com", 40), 10, 5),
                Written(cache.ImageFile("e@example.com", 40), 10, 1),
                Written(cache.ImageFile("b@example.com", 80), 10, 4),
                Written(cache.ImageFile("d@example.com", 40), 10, 2),
            ];
            // At the cap nothing goes.
            Assert.Equal(50, cache.Trim(cap: 50, target: 25, TrimNow));
            Assert.All(pictures, picture => Assert.True(File.Exists(picture)));

            // Past it the oldest go until the pictures take at most the target: 50 -> 20.
            Assert.Equal(20, cache.Trim(cap: 40, target: 25, TrimNow));
            Assert.False(File.Exists(pictures[1]));
            Assert.False(File.Exists(pictures[3]));
            Assert.False(File.Exists(pictures[0]));
            Assert.True(File.Exists(pictures[4]));
            Assert.True(File.Exists(pictures[2]));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrimDeletesAnExpired404MarkerAndKeepsAFreshOne()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            string expired = Written(cache.MarkerFile("old@example.com"), 0, 8);
            string fresh = Written(cache.MarkerFile("new@example.com"), 0, 6);
            string picture = Written(cache.ImageFile("ada@example.com", 40), 10, 30);
            // Markers are not pictures: they count for nothing against the cap.
            Assert.Equal(10, cache.Trim(cap: 10, target: 0, TrimNow));
            Assert.False(File.Exists(expired));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(picture));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrimLeavesOtherNamesSubfoldersAndLinks()
    {
        DirectoryInfo folder = Directory.CreateTempSubdirectory("histq-avatars-");
        DirectoryInfo outside = Directory.CreateTempSubdirectory("histq-avatars-outside-");
        try
        {
            var cache = new AvatarDiskCache(folder.FullName);
            string[] others =
            [
                Written(Path.Combine(folder.FullName, "notes.txt"), 10, 30),
                Written(Path.Combine(folder.FullName, AdaHash.ToUpperInvariant() + "-40.img"), 10, 30),
                Written(Path.Combine(folder.FullName, AdaHash + "-40.png"), 10, 30),
                Written(Path.Combine(folder.FullName, AdaHash + "-40.img.tmp"), 10, 30),
                Written(Path.Combine(folder.FullName, AdaHash + ".404.bak"), 0, 30),
            ];
            // A subfolder named as a picture, and its own file named as one.
            string subfolder = Directory.CreateDirectory(cache.ImageFile("sub@example.com", 40)).FullName;
            string inside = Written(Path.Combine(subfolder, AdaHash + "-40.img"), 10, 30);
            // Another identity than the upper-case name's: one file on a case-insensitive file system.
            string picture = Written(cache.ImageFile("grace@example.com", 40), 10, 30);

            // A link named as a picture, to a file outside the cache (where the platform lets the test make one).
            string target = Written(Path.Combine(outside.FullName, "target.img"), 10, 30);
            string link = cache.ImageFile("link@example.com", 40);
            bool linked = TryLink(link, target);

            Assert.Equal(0, cache.Trim(cap: 0, target: 0, TrimNow));
            Assert.False(File.Exists(picture));
            Assert.All(others, other => Assert.True(File.Exists(other)));
            Assert.True(Directory.Exists(subfolder));
            Assert.True(File.Exists(inside));
            Assert.True(File.Exists(target));
            if (linked)
                Assert.NotNull(new FileInfo(link).LinkTarget);
        }
        finally
        {
            folder.Delete(recursive: true);
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void TrimDoesNothingInAFolderThatIsALink()
    {
        DirectoryInfo outside = Directory.CreateTempSubdirectory("histq-avatars-outside-");
        try
        {
            string picture = Written(Path.Combine(outside.FullName, AdaHash + "-40.img"), 10, 30);
            string marker = Written(Path.Combine(outside.FullName, AdaHash + ".404"), 0, 30);
            string link = outside.FullName + "-link";
            try
            {
                Directory.CreateSymbolicLink(link, outside.FullName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("This platform does not let the test make a folder link: " + error.Message);
            }

            try
            {
                Assert.Equal(0, new AvatarDiskCache(link).Trim(cap: 0, target: 0, TrimNow));
                Assert.True(File.Exists(picture));
                Assert.True(File.Exists(marker));
            }
            finally
            {
                Directory.Delete(link);
            }
        }
        finally
        {
            outside.Delete(recursive: true);
        }
    }

    /// <summary>Makes a file link, false when the platform refuses (Windows without the symlink privilege).</summary>
    private static bool TryLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>The fetch's hook rows, which set the process-wide <see cref="AvatarSources.FetchObserver"/> (and check
/// <see cref="HostingHttp.RequestObserver"/> never sees an avatar load): in the cache collection, which runs alone, on
/// hosts no other row uses.</summary>
[Collection(HostingCacheTests.Collection)]
public sealed class AvatarSourcesObserverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheHookSeesEachLoadOnceWithItsFirstUrlAndFinalStatus()
    {
        var seen = new List<(Uri Url, int Status)>();
        var hosting = new List<Uri>();
        AvatarSources.FetchObserver = (url, status) =>
        {
            if (url.Host.StartsWith("avatar-observer", StringComparison.Ordinal))
            {
                lock (seen)
                    seen.Add((url, status));
            }
        };
        HostingHttp.RequestObserver = (_, url, _, _, _) =>
        {
            if (url.Host.StartsWith("avatar-observer", StringComparison.Ordinal))
            {
                lock (hosting)
                    hosting.Add(url);
            }
        };
        try
        {
            using var stub = new StubHandler(request => request.Url.Host switch
            {
                "avatar-observer.example" => StubReply.Redirect("https://avatar-observer-cdn.example/a.png"),
                "avatar-observer-cdn.example" => new StubReply { Body = [0x89, 0x50, 0x4E, 0x47] },
                _ => StubReply.Failure(new HttpRequestException("offline")),
            });
            await AvatarSources.FetchAsync(new Uri("https://avatar-observer.example/avatar/"), stub.Client, Ct);
            await AvatarSources.FetchAsync(new Uri("https://avatar-observer-offline.example/avatar/x"), stub.Client, Ct);
            // Refused before any request: nothing to observe.
            await AvatarSources.FetchAsync(new Uri("http://avatar-observer.example/avatar/x"), stub.Client, Ct);
        }
        finally
        {
            AvatarSources.FetchObserver = null;
            HostingHttp.RequestObserver = null;
        }

        Assert.Equal(
            [(new Uri("https://avatar-observer.example/avatar/"), 200), (new Uri("https://avatar-observer-offline.example/avatar/x"), 0)],
            seen);
        Assert.Empty(hosting);
    }
}
