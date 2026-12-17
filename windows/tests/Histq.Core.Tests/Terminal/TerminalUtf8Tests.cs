// The terminal catch-up's look-back (M11 task 14.3): a character cut by a hide is sent again from its lead byte, a
// complete one is not, and stray continuation bytes never move the catch-up.
namespace Histq.Core.Tests;

public sealed class TerminalUtf8Tests
{
    [Theory]
    [InlineData("é", 1)]
    [InlineData("€", 1)]
    [InlineData("€", 2)]
    [InlineData("😊", 1)]
    [InlineData("😊", 2)]
    [InlineData("😊", 3)]
    public void ACharacterCutAfterItsFirstBytesStartsAgainAtItsLeadByte(string character, int sent)
    {
        byte[] bytes = [.. "ab"u8, .. System.Text.Encoding.UTF8.GetBytes(character)];
        Assert.Equal(sent, TerminalUtf8.UnfinishedLength(bytes.AsSpan(0, 2 + sent)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("ab")]
    [InlineData("é")]
    [InlineData("x€")]
    [InlineData("😊")]
    public void CompleteTextNeedsNoLookBack(string text)
    {
        Assert.Equal(0, TerminalUtf8.UnfinishedLength(System.Text.Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void StrayContinuationBytesAndBytesNoCharacterStartsWithAreNotHeldBack()
    {
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0x80, 0x80, 0x80]));
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0x61, 0x80, 0x80, 0x80]));
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0xC0]));
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0xF8, 0x80]));
    }

    [Fact]
    public void OnlyTheLastThreeBytesAreRead()
    {
        // A 4-byte lead with 3 continuations after it is complete; a lead 4 bytes back is out of reach.
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0xF0, 0x9F, 0x98, 0x8A]));
        Assert.Equal(0, TerminalUtf8.UnfinishedLength([0xF0, 0x9F, 0x98, 0x8A, 0x80]));
    }
}
