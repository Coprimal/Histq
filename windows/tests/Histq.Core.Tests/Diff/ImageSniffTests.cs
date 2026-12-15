// Key feature tests for an image diff's type sniffing: each decoded format is told by its bytes whatever its name
// (a PNG named .jpg is a PNG), HEIC and AVIF are told apart so they say "no preview", look-alike or cut-short headers
// are not images, and an image path is told by its extension (SVG is not one). Ported behaviour from DiffView.swift's
// DiffImage and FileTarget.isImage at fa39b0c, which have no Swift tests.
namespace Histq.Core.Tests;

public sealed class ImageSniffTests
{
    private static byte[] Bytes(params byte[] head)
    {
        var data = new byte[32];
        head.CopyTo(data, 0);
        return data;
    }

    private static byte[] Ascii(string head, int length = 32)
    {
        var data = new byte[Math.Max(length, head.Length)];
        System.Text.Encoding.Latin1.GetBytes(head).CopyTo(data, 0);
        return data;
    }

    [Fact]
    public void EachDecodedFormatIsToldByItsBytes()
    {
        Assert.Equal(ImageKind.Png, ImageSniff.Kind(Ascii("\x89PNG\r\n\x1a\n\0\0\0\rIHDR")));
        Assert.Equal(ImageKind.Jpeg, ImageSniff.Kind(Bytes(0xFF, 0xD8, 0xFF, 0xE0)));
        Assert.Equal(ImageKind.Gif, ImageSniff.Kind(Ascii("GIF89a")));
        Assert.Equal(ImageKind.Gif, ImageSniff.Kind(Ascii("GIF87a")));
        Assert.Equal(ImageKind.WebP, ImageSniff.Kind(Ascii("RIFF\x10\0\0\0WEBPVP8L")));
        Assert.Equal(ImageKind.Bmp, ImageSniff.Kind(Ascii("BM\0\0\0\0\0\0\0\0\x36\0\0\0\x28\0\0\0")));
        Assert.Equal(ImageKind.Tiff, ImageSniff.Kind(Ascii("II*\0\x08\0\0\0")));
        Assert.Equal(ImageKind.Tiff, ImageSniff.Kind(Ascii("MM\0*\0\0\0\x08")));
        Assert.Equal(ImageKind.Ico, ImageSniff.Kind(Bytes(0, 0, 1, 0, 1, 0)));
        Assert.All(
            new[] { ImageKind.Png, ImageKind.Jpeg, ImageKind.Gif, ImageKind.WebP, ImageKind.Bmp, ImageKind.Tiff, ImageKind.Ico },
            kind => Assert.True(ImageSniff.IsDecoded(kind)));
    }

    [Fact]
    public void HeifIsToldButNeverDecoded()
    {
        Assert.Equal(ImageKind.Heif, ImageSniff.Kind(Ascii("\0\0\0\x18" + "ftypheic\0\0\0\0mif1heic")));
        Assert.Equal(ImageKind.Heif, ImageSniff.Kind(Ascii("\0\0\0\x1C" + "ftypavif\0\0\0\0avifmif1")));
        Assert.False(ImageSniff.IsDecoded(ImageKind.Heif));
        Assert.False(ImageSniff.IsDecoded(ImageKind.Unknown));
        // An MP4 is an ISO media file too, but not an image.
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Ascii("\0\0\0\x18" + "ftypisom\0\0\0\0isomiso2")));
    }

    [Fact]
    public void LookAlikesAndCutShortHeadersAreNotImages()
    {
        // "BM" text with no bitmap header size after it.
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Ascii("BMW is a car brand, not a bitmap")));
        // A PNG signature without its IHDR chunk, a RIFF that is a WAV, an icon directory with no entry.
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Ascii("\x89PNG\r\n\x1a\n\0\0\0\rIDAT")));
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Ascii("RIFF\x10\0\0\0WAVEfmt ")));
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Bytes(0, 0, 1, 0, 0, 0)));
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind([0xFF, 0xD8]));
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind([]));
        Assert.Equal(ImageKind.Unknown, ImageSniff.Kind(Ascii("hello\0world")));
    }

    [Fact]
    public void AnImagePathIsToldByItsExtension()
    {
        Assert.True(ImageSniff.IsImagePath("assets/logo.PNG"));
        Assert.True(ImageSniff.IsImagePath("photo.heic"));
        Assert.True(ImageSniff.IsImagePath("a.b/icon.ico"));
        Assert.False(ImageSniff.IsImagePath("art/drawing.svg"));
        Assert.False(ImageSniff.IsImagePath("data.bin"));
        Assert.False(ImageSniff.IsImagePath("images.png/readme"));
        Assert.False(ImageSniff.IsImagePath(".png"));
        Assert.False(ImageSniff.IsImagePath("logo."));
    }
}
