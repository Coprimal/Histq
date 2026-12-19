// DisplayText: untrusted names made safe to show and to read through UI Automation (no bidi reordering, no line
// breaks or control characters, a cap by text element that never splits a surrogate pair, a flag or a ZWJ sequence).
using System.Globalization;

namespace Histq.Core.Tests;

public sealed class DisplayTextTests
{
    [Theory]
    [InlineData("\u202Egpj.exe", "gpj.exe")]
    [InlineData("a\u202Ab\u202Bc\u202Cd\u202De", "abcde")]
    [InlineData("\u2066repo\u2069\u2067x\u2068y", "repoxy")]
    [InlineData("\u200Ename\u200F\u061C", "name")]
    public void DropsBidiFormattingCharacters(string text, string expected) =>
        Assert.Equal(expected, DisplayText.Sanitize(text));

    [Theory]
    [InlineData("line1\nline2", "line1 line2")]
    [InlineData("a\r\n\tb", "a b")]
    [InlineData("a\u0000\u0007b", "a b")]
    [InlineData("a\u2028b\u2029c\u0085d", "a b c d")]
    public void TurnsEachRunOfControlCharactersIntoOneSpace(string text, string expected) =>
        Assert.Equal(expected, DisplayText.Sanitize(text));

    // Security: a token or password git echoes in a remote's URL never reaches a toast.
    [Theory]
    [InlineData("fatal: unable to access 'https://u:p@h.example/x/'", "fatal: unable to access 'https://h.example/x/'")]
    [InlineData("https://u:p@h.example/x", "https://h.example/x")]
    [InlineData("https://tok@h/x", "https://h/x")]
    [InlineData("ssh://git:pw@h:22/x and ftp://a@b/c", "ssh://h:22/x and ftp://b/c")]
    [InlineData("https://u:p@ss@h/x", "https://h/x")]
    [InlineData("git@github.com:org/repo.git", "git@github.com:org/repo.git")]
    [InlineData("https://h/x user@mail and file:///a@b", "https://h/x user@mail and file:///a@b")]
    public void RedactsUrlCredentials(string text, string expected) =>
        Assert.Equal(expected, DisplayText.RedactUrlCredentials(text));

    // Fake token bodies, built from parts so no scanner takes this file for one holding live secrets.
    private const string Body = "Ab1Ab1Ab1Ab1Ab1Ab1";

    // Security: token-shaped secrets are masked, the text around them kept, with the Mac's replacement text
    // (AIPrompts.swift at 76522de, redactingSecrets; x-access-token is Windows only).
    [Theory]
    [InlineData("> Authorization: Basic " + Body + "\nnext", "> Authorization: [redacted]\nnext")]
    [InlineData("authorization:token " + Body, "authorization:[redacted]")]
    [InlineData(
        "grant_type=refresh_token&refresh_token=" + Body + "&client_id=histq&client_secret=" + Body,
        "grant_type=refresh_token&refresh_token=[redacted]&client_id=histq&client_secret=[redacted]")]
    [InlineData("env GH_TOKEN=" + Body + " db_password=" + Body, "env GH_TOKEN=[redacted] db_password=[redacted]")]
    [InlineData(
        "curl -H \"X-Auth: Bearer " + Body + ".sig\" https://example.com/api?access_token=" + Body + "&page=2",
        "curl -H \"X-Auth: Bearer [redacted]\" https://example.com/api?access_token=[redacted]&page=2")]
    [InlineData("hook: found ghp_" + Body + " in config.yml", "hook: found ghp_[redacted] in config.yml")]
    [InlineData("gho_" + Body + " ghu_" + Body + " ghs_" + Body + " ghr_" + Body,
        "gho_[redacted] ghu_[redacted] ghs_[redacted] ghr_[redacted]")]
    [InlineData("push protection: github_pat_" + Body + "_" + Body + " found", "push protection: github_pat_[redacted] found")]
    [InlineData("glpat-" + Body + "-x expired", "glpat-[redacted] expired")]
    [InlineData("aws key AKIA" + "FAKEFAKEFAKEFAKE" + " leaked", "aws key AKIA[redacted] leaked")]
    [InlineData("slack xoxb-1234-5678-" + Body + ", xoxp-" + Body, "slack xoxb-[redacted], xoxp-[redacted]")]
    [InlineData("credential x-access-token:" + Body + "@github.com", "credential x-access-token:[redacted]@github.com")]
    [InlineData("fatal: 'https://x-access-token:" + Body + "@github.com/o/r'", "fatal: 'https://github.com/o/r'")]
    [InlineData("{\"access_token\": \"" + Body + "\", \"name\": \"x\"}", "{\"access_token\": \"[redacted]\", \"name\": \"x\"}")]
    [InlineData("run tool --password " + Body + " --verbose", "run tool --password [redacted] --verbose")]
    [InlineData("run tool --password \"hunter2 x\" --verbose", "run tool --password [redacted] --verbose")]
    [InlineData("run tool --token 'abc def' go", "run tool --token [redacted] go")]
    [InlineData("aws_secret_access_key = \"a b\" x", "aws_secret_access_key = [redacted] x")]
    [InlineData("{\"access-token\": \"ab\\\"" + Body + "\", \"client-secret\": \"" + Body + "\"}", "{\"access-token\": \"[redacted]\", \"client-secret\": \"[redacted]\"}")]
    [InlineData("run tool --client-secret=" + Body, "run tool --client-secret=[redacted]")]
    [InlineData("aws_secret_access_key = " + Body, "aws_secret_access_key = [redacted]")]
    [InlineData("temp key ASIA" + "FAKEFAKEFAKEFAKE here", "temp key ASIA[redacted] here")]
    [InlineData("jwt eyJ" + Body + "." + Body + "." + Body + " end", "jwt eyJ[redacted] end")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIB" + Body + "\n-----END RSA PRIVATE KEY-----\nafter", "-----BEGIN RSA PRIVATE KEY-----[redacted]\nafter")]
    [InlineData("-----BEGIN PRIVATE KEY-----\nMIIB" + Body + "\n", "-----BEGIN PRIVATE KEY-----[redacted]")]
    [InlineData("npm ERR! npm_" + Body + Body + " rejected", "npm ERR! npm_[redacted] rejected")]
    [InlineData("openai sk-proj-" + Body + Body + " bad", "openai sk-[redacted] bad")]
    [InlineData("key=AIza" + Body + Body + " x", "key=AIza[redacted] x")]
    [InlineData("run tool --password \"abc def", "run tool --password [redacted]")]
    [InlineData("run tool --token 'abc def\nnext", "run tool --token [redacted]\nnext")]
    [InlineData("run tool --password \"a\\\"b c\" --x", "run tool --password [redacted] --x")]
    [InlineData("run tool password=\"a b\" x", "run tool password=[redacted] x")]
    [InlineData("run tool --password=\"a b\" x", "run tool --password=[redacted] x")]
    [InlineData("run tool --password=\"abc def", "run tool --password=[redacted]")]
    [InlineData("ghp_" + Body + " gho_" + Body + " ghs_" + Body + " github_pat_" + Body + " glpat-" + Body,
        "ghp_[redacted] gho_[redacted] ghs_[redacted] github_pat_[redacted] glpat-[redacted]")]
    [InlineData("curl -H Bearer\u00A0" + Body + " x", "curl -H Bearer\u00A0[redacted] x")]
    [InlineData("run tool --token\u3000" + Body + " go", "run tool --token\u3000[redacted] go")]
    [InlineData("Authorization:\u2007Basic " + Body, "Authorization:\u2007[redacted]")]
    public void RedactsTokenShapedSecrets(string text, string expected)
    {
        Assert.Equal(expected, DisplayText.RedactSecrets(text));
        Assert.Equal(expected, DisplayText.RedactUrlCredentials(text));
        Assert.Equal(expected, DisplayText.RedactSecrets(expected));
    }

    // Security: a hostile line (many quotes and backslashes) is scanned in linear time.
    [Fact]
    public void RedactsHostileLongLineQuickly()
    {
        string text = "run --password " + string.Concat(Enumerable.Repeat("\\\"'", 5000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string result = DisplayText.RedactSecrets(text);
        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 2000, $"took {watch.ElapsedMilliseconds} ms");
        Assert.Equal(result, DisplayText.RedactSecrets(result));
    }

    // Security: ordinary words, short look-alikes and already masked text stay as they are (a second pass changes
    // nothing).
    [Theory]
    [InlineData("remote: Invalid username or token. Password authentication is not supported.")]
    [InlineData("the secret is a token; check your password")]
    [InlineData("authorization failed for ghp_short and AKIA1234")]
    [InlineData("Bearer abc, glpat-short, xoxb-1234, github_pattern")]
    [InlineData("x-access-token is the user name; AKIA" + "FAKEFAKEFAKEFAKE1 is no key")]
    [InlineData("commit 0123456789abcdef0123456789abcdef01234567 task-force risk-assessment-of-the-release-notes")]
    [InlineData("usage: --password-stdin, --token --verbose; \"name\": \"token reset\"; eyJ.short sk-short npm_x AIzaX")]
    [InlineData("dev-sk-some-long-identifier-name-here and run tool --password [redacted] --x")]
    [InlineData("-----BEGIN PUBLIC KEY----- is not private; ghp_short gho_short glpat-short github_pat_short")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----[redacted]\nafter")]
    [InlineData("Authorization: [redacted]\ntoken=[redacted] Bearer [redacted] ghp_[redacted] x-access-token:[redacted]")]
    public void KeepsTextWithoutSecrets(string text) =>
        Assert.Equal(text, DisplayText.RedactSecrets(text));

    // Security: git's error tail (the M6 redacting path every toast and activity entry reads) masks tokens too.
    [Fact]
    public void GitErrorTailMasksTokens()
    {
        var error = GitError.Auth(128, "remote: Authorization: Bearer " + Body + "\nfatal: token ghs_" + Body + " expired\n");
        Assert.DoesNotContain(Body, error.StderrTail, StringComparison.Ordinal);
        Assert.Equal("remote: Authorization: [redacted]\nfatal: token ghs_[redacted] expired\n", error.StderrTail);
    }

    // Security (regression): an 8 KiB stderr tail cut mid-userinfo (its URL's scheme fell off the front) and a
    // password holding a raw "/" both leak nothing.
    [Fact]
    public void RedactsATailCutMidUserinfoAndASlashInAPassword()
    {
        string tail = CutTail("ser:s3cr/et@host/path fatal: unable to access\n");
        string shown = DisplayText.RedactUrlCredentials(tail, cut: true);
        Assert.DoesNotContain("s3cr/et", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("pa/ss", shown, StringComparison.Ordinal);
        Assert.Contains("fatal: unable to access 'https://host/'", shown, StringComparison.Ordinal);
    }

    // Security: git's error keeps the cut tail redacted, while its kind still comes from the whole raw tail.
    [Fact]
    public void GitErrorClassifiesTheRawTailAndKeepsItRedacted()
    {
        byte[] tail = System.Text.Encoding.UTF8.GetBytes(CutTail("ser:s3cr/et@host/': Authentication failed\n"));
        var error = new ChildProcess.Outcome(128, [], [], tail, TimedOut: false).Error([0]);
        Assert.NotNull(error);
        Assert.Equal(GitErrorKind.Auth, error.Kind);
        Assert.DoesNotContain("s3cr/et", error.StderrTail, StringComparison.Ordinal);
        Assert.DoesNotContain("pa/ss", error.StderrTail, StringComparison.Ordinal);
    }

    /// <summary>A stderr tail of exactly <see cref="ChildProcess.TailBytes"/> ASCII bytes: <paramref name="head"/>,
    /// filler lines, then a full line with a URL whose password holds a raw "/".</summary>
    private static string CutTail(string head)
    {
        const string last = "fatal: unable to access 'https://user:pa/ss@host/'\n";
        var text = new System.Text.StringBuilder(head);
        while (text.Length + last.Length < ChildProcess.TailBytes)
            text.Append(text.Length % 64 == 63 ? '\n' : 'x');
        text.Append(last);
        Assert.Equal(ChildProcess.TailBytes, text.Length);
        return text.ToString();
    }

    [Fact]
    public void ReturnsACleanShortTextAsIs()
    {
        const string text = "histq-deep-demo \U0001F525";
        Assert.Same(text, DisplayText.Sanitize(text));
    }

    [Fact]
    public void KeepsZwjSequencesAndVariationSelectors()
    {
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        const string heart = "\u2764\uFE0F";
        Assert.Equal(family + heart, DisplayText.Sanitize(family + heart));
    }

    [Fact]
    public void CapsByTextElementWithTheEllipsisIncluded()
    {
        Assert.Equal("abcd…", DisplayText.Sanitize("abcdefgh", 5));
        Assert.Equal("abcde", DisplayText.Sanitize("abcde", 5));
    }

    [Fact]
    public void NeverSplitsASurrogatePairOrAZwjSequence()
    {
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        const string pair = "\U0001F525";
        Assert.Equal(family + family + "…", DisplayText.Sanitize(family + family + family + family, 3));
        Assert.Equal(pair + pair + "…", DisplayText.Sanitize(pair + pair + pair + pair, 3));
    }

    [Fact]
    public void CapsAMultiMegabyteText()
    {
        string text = "\u202E" + new string('x', 4_000_000);
        string shown = DisplayText.Sanitize(text);
        Assert.Equal(DisplayText.MaxLength, shown.Length);
        Assert.EndsWith("…", shown, StringComparison.Ordinal);
        Assert.DoesNotContain('\u202E', shown);
    }

    [Fact]
    public void StopsBeforeAnOversizedTextElement()
    {
        string marks = new string('\u0301', 4_000_000);
        Assert.Equal("ab…", DisplayText.Sanitize("ab" + "x" + marks));
        Assert.Equal("ab", DisplayText.Capped("ab" + "x" + marks));
        Assert.Equal("e\u0301", DisplayText.Sanitize("e\u0301"));
    }

    [Fact]
    public void RemovedCharactersDoNotCountTowardTheCap() =>
        Assert.Equal("abc", DisplayText.Sanitize("\u202Ea\u202Eb\u202Ec\u202E", 3));

    [Fact]
    public void NullAndEmptyGiveEmpty()
    {
        Assert.Equal(string.Empty, DisplayText.Sanitize(null));
        Assert.Equal(string.Empty, DisplayText.Sanitize(string.Empty));
    }

    private const string Family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";

    public static TheoryData<string?, string> AutomationCases => new()
    {
        { null, "" },
        { "a\u0000b\tc\u001Fd\u007Fe\u0085f", "a b c d e f" },
        { "subject\r\n\r\nbody", "subject body" },
        { "\u202Eevil\u202C\u202Ax\u202By\u202Dz", "evilxyz" },
        { "\u2066a\u2069\u2067b\u2068c\u200Ed\u200Fe\u061C", "abcde" },
        { "\u202E" + Family + "\u2069", Family },
    };

    [Theory]
    [MemberData(nameof(AutomationCases))]
    public void ForAutomationStripsControlAndBidiCharacters(string? text, string expected) =>
        Assert.Equal(expected, DisplayText.ForAutomation(text));

    public static TheoryData<string, string> LongAutomationCases => new()
    {
        { new string('x', 100_000), "x" },
        { "\u202E" + string.Concat(Enumerable.Repeat(Family, 2_000)), Family },
        { string.Concat(Enumerable.Repeat("\U0001F525\u0007", 2_000)), "\U0001F525" },
    };

    [Theory]
    [MemberData(nameof(LongAutomationCases))]
    public void ForAutomationCapsOnATextElementBoundary(string text, string element)
    {
        string name = DisplayText.ForAutomation(text);
        var elements = new List<string>();
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(name);
        while (enumerator.MoveNext())
            elements.Add(enumerator.GetTextElement());

        // At most the cap, the ellipsis last; every element before it is whole (a cut never splits a pair or a ZWJ
        // sequence), and no control or bidi character is left.
        Assert.Equal(DisplayText.MaxLength, elements.Count);
        Assert.Equal("…", elements[^1]);
        Assert.All(elements[..^1], shown => Assert.True(shown == element || shown == " ", shown));
        Assert.DoesNotContain(name, character => char.IsControl(character) || character is '\u202E');
    }

    [Fact]
    public void CappedCutsByTextElementAndKeepsEverythingElse()
    {
        const string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal("\u202Ea" + family, DisplayText.Capped("\u202Ea" + family + "bc", 3));
        Assert.Equal("ab", DisplayText.Capped("ab", 3));
    }
}
