// Guards the argument and path handling of a second launch (CommandLineToArgvW rules) and the registry entries of the
// .histqws association: a wrong split opens the wrong folder, a wrong open command runs the wrong program.
namespace Histq.Core.Tests;

public sealed class CommandLineTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \t ")]
    public void EmptyInputGivesNoArguments(string? input) => Assert.Empty(CommandLine.Split(input));

    [Fact]
    public void SpacesAndTabsSeparate() =>
        Assert.Equal(["a", "b", "c"], CommandLine.Split("  a   b\tc \t"));

    [Fact]
    public void QuotesGroupAndAreRemoved() =>
        Assert.Equal([@"C:\a b\c", "d"], CommandLine.Split("\"C:\\a b\\c\" d"));

    [Fact]
    public void SemicolonAndAmpersandAreLiteralInsideAndOutsideQuotes()
    {
        Assert.Equal([@"C:\a&b;c", "x"], CommandLine.Split(@"C:\a&b;c x"));
        Assert.Equal([@"C:\a b&c;d"], CommandLine.Split("\"C:\\a b&c;d\""));
    }

    [Fact]
    public void EmptyQuotesGiveAnEmptyArgument() =>
        Assert.Equal(["", "a"], CommandLine.Split("\"\" a"));

    [Fact]
    public void TrailingBackslashBeforeClosingQuoteEscapesIt()
    {
        // 1 backslash + quote: a literal quote, so the group runs on to the end.
        Assert.Equal(["C:\\a b\""], CommandLine.Split("\"C:\\a b\\\""));
        // 2 backslashes + quote: one backslash, the quote closes.
        Assert.Equal([@"C:\a b\", "next"], CommandLine.Split("\"C:\\a b\\\\\" next"));
    }

    [Theory]
    [InlineData("a\\\\\\b", "a\\\\\\b")] // backslashes not before a quote are literal
    [InlineData("a\\\\\"b c\"", "a\\b c")] // 2 -> 1 backslash, the quote toggles
    [InlineData("a\\\\\\\"b", "a\\\"b")] // 3 -> 1 backslash, literal quote
    [InlineData("a\\\\\\\\\"b\"", "a\\\\b")] // 4 -> 2 backslashes, the quote toggles
    public void BackslashesBeforeAQuoteFollowTheRules(string input, string expected) =>
        Assert.Equal([expected], CommandLine.Split(input));

    [Fact]
    public void UnterminatedQuoteRunsToTheEnd() =>
        Assert.Equal(["a b  c"], CommandLine.Split("\"a b  c"));

    [Fact]
    public void QuotedAndUnquotedPiecesJoinIntoOneArgument() =>
        Assert.Equal(["premid dlepost", "n"], CommandLine.Split("pre\"mid dle\"post n"));

    [Fact]
    public void AssociationEntriesAreTheExactRegistryData()
    {
        const string exe = @"C:\Users\A B\AppData\Local\Histq\current\Histq.exe";
        Assert.Equal(
            [
                new CommandLine.RegistryEntry(".histqws", null, "Histq.Workspace"),
                new("Histq.Workspace", null, "Histq Workspace"),
                new(@"Histq.Workspace\DefaultIcon", null, "\"" + exe + "\",0"),
                new(@"Histq.Workspace\shell\open\command", null, "\"" + exe + "\" \"%1\""),
            ],
            CommandLine.AssociationEntries(exe));
    }

    [Fact]
    public void OpenCommandSplitsBackIntoTheExeAndOnePlaceholder()
    {
        const string exe = @"C:\A & B\Histq.exe";
        string command = CommandLine.AssociationEntries(exe)[^1].Value;
        Assert.Equal([exe, "%1"], CommandLine.Split(command));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Histq.exe")]
    [InlineData(@"C:\a""b\Histq.exe")]
    public void BadExePathsAreRejected(string exe) =>
        Assert.Throws<ArgumentException>(() => CommandLine.AssociationEntries(exe));

    [Fact]
    public void NullExePathIsRejected() =>
        Assert.Throws<ArgumentException>(() => CommandLine.AssociationEntries(null!));
}
