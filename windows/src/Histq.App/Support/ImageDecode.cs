using System.Runtime.InteropServices.WindowsRuntime;
using Histq.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Histq.App.Support;

/// <summary>An image decoded off the UI thread: premultiplied BGRA <see cref="Pixels"/>, <see cref="Width"/> ×
/// <see cref="Height"/> (rows packed, at most <see cref="ImageDecode.DecodeSide"/> on the longer side), the image's own
/// upright size in pixels (what its label says and the most a pane draws it at) and its file's size.</summary>
internal sealed record DecodedImage(byte[] Pixels, int Width, int Height, int PixelWidth, int PixelHeight, int ByteCount);

/// <summary>
/// Decodes a repo's image for its diff (DiffImage in App/Diff/DiffView.swift at fa39b0c), off the UI thread. The bytes
/// are untrusted: their type is sniffed from them (<see cref="ImageSniff"/>, never the file's name) and the WIC decoder
/// of that type alone is pinned (<see cref="BitmapDecoder.CreateAsync(Guid, IRandomAccessStream)"/>), so WIC never picks
/// another codec from a pattern in the bytes (follow-up #56); only PNG, JPEG, GIF, WebP, BMP, TIFF and ICO are decoded,
/// HEIF/HEIC and anything else never reach a decoder. Before any pixel is decoded the file is held to a byte cap and
/// the decoder's header size to <see cref="MaxSide"/> pixels a side (a small file can declare a huge image); the pixels
/// are then decoded scaled down to <see cref="DecodeSide"/> on the longer side (no pane is wider), turned upright by
/// their EXIF orientation as the Mac does.
/// </summary>
internal static class ImageDecode
{
    /// <summary>The longest side an image may declare (in its header) to be decoded.</summary>
    internal const int MaxSide = 4096;

    /// <summary>The longest side decoded: larger images are scaled down while decoding.</summary>
    internal const int DecodeSide = 2048;

    /// <summary>
    /// <paramref name="data"/> decoded; null for no data, more than <paramref name="maxBytes"/>, a type that is not
    /// decoded, a header past <see cref="MaxSide"/>, or bytes the decoder refuses. Scaled down to
    /// <paramref name="decodeSide"/> on the longer side (<see cref="DecodeSide"/> by default; an avatar asks for its
    /// node's size). <paramref name="kinds"/>, when given, narrows the types decoded to those listed (an avatar takes PNG,
    /// JPEG, GIF and WebP only); any other type is null. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled. Any thread (off the UI thread).
    /// </summary>
    internal static async Task<DecodedImage?> DecodeAsync(
        byte[]? data, int maxBytes, CancellationToken ct, int decodeSide = DecodeSide,
        IReadOnlyCollection<ImageKind>? kinds = null)
    {
        if (data is not { Length: > 0 } || data.Length > maxBytes)
            return null;
        ImageKind kind = ImageSniff.Kind(data);
        if ((kinds is not null && !kinds.Contains(kind)) || DecoderId(kind) is not { } decoderId)
            return null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(data.AsBuffer()).AsTask(ct);
            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(decoderId, stream).AsTask(ct);
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (width == 0 || height == 0 || width > MaxSide || height > MaxSide)
                return null;

            double scale = Math.Min(1, Math.Max(1, decodeSide) / (double)Math.Max(width, height));
            uint scaledWidth = (uint)Math.Max(1, Math.Round(width * scale));
            uint scaledHeight = (uint)Math.Max(1, Math.Round(height * scale));
            var transform = new BitmapTransform
            {
                ScaledWidth = scaledWidth,
                ScaledHeight = scaledHeight,
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            PixelDataProvider pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct);
            byte[] bytes = pixels.DetachPixelData();

            // The orientation is applied after the scale: a quarter turn swaps the decoded sides.
            bool turned = decoder.OrientedPixelWidth != width;
            int outWidth = (int)(turned ? scaledHeight : scaledWidth);
            int outHeight = (int)(turned ? scaledWidth : scaledHeight);
            if ((long)bytes.Length != (long)outWidth * outHeight * 4)
                return null;
            return new DecodedImage(
                bytes, outWidth, outHeight, (int)(turned ? height : width), (int)(turned ? width : height), data.Length);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Bytes the decoder refuses (a broken body, a codec missing on this Windows): no preview.
            System.Diagnostics.Trace.WriteLine($"Histq: image not decoded: {error.GetType().Name}");
            return null;
        }
    }

    /// <summary>The WIC decoder of <paramref name="kind"/>; null for a type that is never decoded.</summary>
    internal static Guid? DecoderId(ImageKind kind) => kind switch
    {
        ImageKind.Png => BitmapDecoder.PngDecoderId,
        ImageKind.Jpeg => BitmapDecoder.JpegDecoderId,
        ImageKind.Gif => BitmapDecoder.GifDecoderId,
        ImageKind.WebP => BitmapDecoder.WebpDecoderId,
        ImageKind.Bmp => BitmapDecoder.BmpDecoderId,
        ImageKind.Tiff => BitmapDecoder.TiffDecoderId,
        ImageKind.Ico => BitmapDecoder.IcoDecoderId,
        _ => null,
    };
}
