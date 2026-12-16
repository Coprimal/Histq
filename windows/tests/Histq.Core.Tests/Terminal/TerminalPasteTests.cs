// Security: clipboard text pasted into the terminal keeps no ESC, 8-bit CSI or other control character (it could end
// bracketed paste early and run the rest as typed commands); tab, CR, LF and non-BMP characters pass unchanged.
namespace Histq.Core.Tests;

public sealed class TerminalPasteTests
{
    [Fact]
    public void ControlCharactersCannotEndBracketedPaste()
    {
        Assert.Equal(
            "a[201~b201~c\td\r\ne😊",
            TerminalPaste.Safe("a\u001b[201~b\u009b201~c\td\r\ne\u0000\u007f😊"));
    }
}
