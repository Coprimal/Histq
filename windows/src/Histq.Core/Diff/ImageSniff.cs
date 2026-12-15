// An image file's type for its diff, from its first bytes, never from its name: a repo's file is untrusted, so the
// decoder is chosen by what the bytes are (the app pins that one decoder) and anything else is never decoded. Ported
// from DiffView.swift's DiffImage (fa39b0c), where ImageIO sniffs the type (CGImageSourceGetType) and only common web
// and photo formats are decoded; HEIF/HEIC and AVIF are recognised here only to say they have no preview. The file's
// extension only decides whether a binary diff is worth showing as images (FileTarget.isImage).
using System.Buffers.Binary;

namespace Histq.Core;

/// <summary>What an image file's bytes are.</summary>
public enum ImageKind
{
    /// <summary>None of the formats below (or cut short).</summary>
    Unknown,
    Png,
    Jpeg,
    Gif,
    WebP,
    Bmp,
    Tiff,
    Ico,

    /// <summary>An HEIF-family file (HEIC, AVIF): never decoded, it has no preview.</summary>
    Heif,
}

/// <summary>Sniffs an image's type from its bytes, and tells an image's path by its extension.</summary>
public static class ImageSniff
{
    /// <summary>The raster image extensions (SVG is text: it keeps its line diff), lowercase.</summary>
    private static readonly string[] ImageExtensions =
        ["png", "jpg", "jpeg", "jpe", "jfif", "gif", "webp", "bmp", "dib", "tif", "tiff", "ico", "heic", "heif", "avif"];

    /// <summary>The BITMAPINFOHEADER family's sizes (core, info, v2, v3, OS/2 2, v4, v5).</summary>
    private static readonly uint[] BmpHeaderSizes = [12, 40, 52, 56, 64, 108, 124];

    /// <summary>The HEIF-family major brands of an ISO media file's <c>ftyp</c> box.</summary>
    private static readonly string[] HeifBrands =
        ["heic", "heix", "hevc", "hevx", "heim", "heis", "mif1", "msf1", "avif", "avis"];

    /// <summary>Whether <paramref name="path"/> names a raster image by its extension (case-insensitive): its binary
    /// diff shows as images.</summary>
    public static bool IsImagePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        if (dot <= slash + 1 || dot == path.Length - 1)
        {
            return false;
        }

        var extension = path[(dot + 1)..];
        return Array.Exists(ImageExtensions, known => string.Equals(known, extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the app decodes <paramref name="kind"/> (PNG, JPEG, GIF, WebP, BMP, TIFF, ICO).</summary>
    public static bool IsDecoded(ImageKind kind) => kind is >= ImageKind.Png and <= ImageKind.Ico;

    /// <summary>What <paramref name="data"/> is, from its signature and the header fields its decoder starts from.</summary>
    public static ImageKind Kind(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 16 && data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            && data[12..16].SequenceEqual("IHDR"u8))
        {
            return ImageKind.Png;
        }

        if (data.Length >= 4 && data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return ImageKind.Jpeg;
        }

        if (data.Length >= 13 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
        {
            return ImageKind.Gif;
        }

        if (data.Length >= 16 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8)
            && (data[12..16].SequenceEqual("VP8 "u8) || data[12..16].SequenceEqual("VP8L"u8)
                || data[12..16].SequenceEqual("VP8X"u8)))
        {
            return ImageKind.WebP;
        }

        if (data.Length >= 18 && data[0] == (byte)'B' && data[1] == (byte)'M'
            && Array.IndexOf(BmpHeaderSizes, BinaryPrimitives.ReadUInt32LittleEndian(data[14..])) >= 0)
        {
            return ImageKind.Bmp;
        }

        if (data.Length >= 8 && (data.StartsWith("II*\0"u8) || data.StartsWith("MM\0*"u8)))
        {
            return ImageKind.Tiff;
        }

        // ICONDIR: reserved 0, type 1 (icon), at least one entry, whose 16-byte directory entry is there.
        if (data.Length >= 22 && data.StartsWith((ReadOnlySpan<byte>)[0, 0, 1, 0])
            && BinaryPrimitives.ReadUInt16LittleEndian(data[4..]) > 0)
        {
            return ImageKind.Ico;
        }

        if (data.Length >= 12 && data[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(data[8..12]);
            if (Array.IndexOf(HeifBrands, brand) >= 0)
            {
                return ImageKind.Heif;
            }
        }

        return ImageKind.Unknown;
    }
}
