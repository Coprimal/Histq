// Uploaded images used as tab icons. A tab icon slot holds one string: an emoji or a reference `icon:<name>`, where
// `<name>` is the lowercase hex SHA-256 of the image's bytes plus the extension of its detected type. The images live
// in one folder (Library). Uploads and the references read from session and workspace files are untrusted: a reference
// is parsed strictly before it names a file, so it never leaves the folder, and an upload is size-checked before it is
// read. The rules are the Rust core's (core/histq-core/src/icons.rs): it takes the type and size of a bitmap from its
// header, never from its name, and decodes nothing. An SVG is recognised here, by its root element `<svg>`, read with
// XmlReader with DTDs prohibited and no resolver (so no entity expansion and no external reference), and has no pixel
// size to check; the app draws it, but only a self-contained one (IsSelfContainedSvg: no script, image, foreign object or
// style sheet, no reference outside the document), checked at upload and again before each draw of a stored file. A file
// is read with a bounded read (ReadFile), never past MaxBytes + 1 bytes. The Swift side is HistqCore's
// Icons/CustomIcon.swift.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Histq.Core;

public static class CustomIcon
{
    private static readonly Lazy<Rules> CoreRules = new(() =>
        NativeCore.Call(CoreMessage.Request("icons.rules", new { }), reply => reply.Decode<Rules>()));

    /// <summary>The largest file accepted, in bytes.</summary>
    public static int MaxBytes => CoreRules.Value.MaxBytes;

    /// <summary>The smallest accepted width and height, in pixels.</summary>
    public static uint MinSide => CoreRules.Value.MinSide;

    /// <summary>The largest accepted width and height, in pixels.</summary>
    public static uint MaxSide => CoreRules.Value.MaxSide;

    /// <summary>The marker that starts a reference.</summary>
    public static string Prefix => CoreRules.Value.Prefix;

    /// <summary>The extension an SVG is stored with.</summary>
    public static string SvgExtension => CoreRules.Value.SvgExtension;

    /// <summary>The deepest element nesting accepted in an SVG (a renderer may recurse once per level).</summary>
    public const int MaxSvgDepth = 64;

    /// <summary>SVG elements that run code, load another resource, bring a style sheet or change an attribute as they
    /// animate (which could set an outside <c>href</c>); refused wherever they are.</summary>
    private static readonly string[] SvgRefusedElements =
    [
        "script", "image", "foreignObject", "style", "feImage", "iframe", "object", "embed", "audio", "video", "handler",
        "set", "animate", "animateMotion", "animateTransform",
    ];

    /// <summary>The reference for a stored file name.</summary>
    public static string Ref(string fileName) => Prefix + fileName;

    /// <summary>The file name a reference names, or null when the value is not a valid reference.</summary>
    public static string? FileName(string reference) =>
        NativeCore.Call(
            """{"icons.file_name":{}}"""u8, Encoding.UTF8.GetBytes(reference),
            reply => reply.Bytes.IsEmpty ? null : Encoding.UTF8.GetString(reply.Bytes));

    /// <summary>Whether the value is a valid reference.</summary>
    public static bool IsRef(string? value) => value is not null && FileName(value) is not null;

    /// <summary>Exactly 64 lowercase hex digits, a dot and one accepted extension: nothing that can leave the folder.</summary>
    public static bool IsValidFileName(string name) => IsRef(Ref(name));

    /// <summary>Whether <paramref name="data"/> is an XML document whose root element is <c>svg</c> (by local name).
    /// Only the start of the document is read; a DTD, malformed XML or anything else is not an SVG.</summary>
    internal static bool IsSvg(byte[] data)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data, writable: false), settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    return string.Equals(reader.LocalName, "svg", StringComparison.Ordinal);
                }
            }
        }
        catch (XmlException)
        {
        }

        return false;
    }

    /// <summary>
    /// Whether the SVG <paramref name="data"/> draws from itself alone: read whole with DTDs prohibited and no resolver,
    /// it has no processing instruction (an <c>xml-stylesheet</c>), no element of <see cref="SvgRefusedElements"/>, no
    /// event handler attribute (<c>on…</c>), no <c>href</c> that is not a fragment (<c>#id</c>), no <c>url(…)</c> that
    /// is not a fragment, no <c>@import</c>, no backslash or <c>/*</c> in any attribute (a CSS escape or comment in a
    /// <c>style</c>, a presentation attribute such as <c>fill</c> or <c>clip-path</c>, or an animation value could hide
    /// a <c>url(</c> from the check), and no nesting deeper than <see cref="MaxSvgDepth"/>. False for anything that
    /// does not read as XML.
    /// </summary>
    public static bool IsSelfContainedSvg(byte[] data)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = false,
            IgnoreWhitespace = true,
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(data, writable: false), settings);
            while (reader.Read())
            {
                switch (reader.NodeType)
                {
                    case XmlNodeType.ProcessingInstruction:
                        return false;
                    case XmlNodeType.Element:
                        if (reader.Depth > MaxSvgDepth
                            || SvgRefusedElements.Contains(reader.LocalName, StringComparer.OrdinalIgnoreCase)
                            || !SvgAttributesSelfContained(reader))
                        {
                            return false;
                        }

                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA:
                        if (!SvgValueSelfContained(reader.Value))
                        {
                            return false;
                        }

                        break;
                }
            }

            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    /// <summary>The current element's attributes: no event handler, every <c>href</c> a fragment, no backslash or
    /// <c>/*</c> in any of them, every value self-contained (<see cref="SvgValueSelfContained"/>). Leaves the reader on
    /// the element.</summary>
    private static bool SvgAttributesSelfContained(XmlReader reader)
    {
        if (!reader.MoveToFirstAttribute())
        {
            return true;
        }

        try
        {
            do
            {
                var name = reader.LocalName;
                var value = reader.Value;
                if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(name, "href", StringComparison.OrdinalIgnoreCase)
                        && !value.TrimStart().StartsWith('#'))
                    || value.Contains('\\', StringComparison.Ordinal) || value.Contains("/*", StringComparison.Ordinal)
                    || !SvgValueSelfContained(value))
                {
                    return false;
                }
            }
            while (reader.MoveToNextAttribute());

            return true;
        }
        finally
        {
            reader.MoveToElement();
        }
    }

    /// <summary>A value with no <c>@import</c> and whose every <c>url(</c> (any case, spaces and quotes allowed)
    /// names a fragment (<c>url(#id)</c>).</summary>
    private static bool SvgValueSelfContained(string value)
    {
        if (value.Contains("@import", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var index = 0;
        while ((index = value.IndexOf("url(", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            index += "url(".Length;
            var target = value.AsSpan(index).TrimStart().TrimStart("\"'").TrimStart();
            if (target.IsEmpty || target[0] != '#')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The bytes of the file at <paramref name="path"/>, read with a bounded read: never more than
    /// <see cref="MaxBytes"/> + 1 bytes, whatever its size says, and a Windows device path (<c>\\.\</c>, <c>\\?\</c>)
    /// or a stream that cannot seek (a pipe, a character device) is refused before any read. Throws
    /// <see cref="Problem"/>: <see cref="ProblemKind.TooLarge"/> past <see cref="MaxBytes"/>,
    /// <see cref="ProblemKind.Unreadable"/> for a refused path or a failed read.
    /// </summary>
    public static byte[] ReadFile(string path)
    {
        if (IsDevicePath(path, PathFlavor.Host))
        {
            throw Problem.Unreadable();
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            if (!stream.CanSeek)
            {
                throw Problem.Unreadable();
            }

            if (stream.Length > MaxBytes)
            {
                throw Problem.TooLarge((int)Math.Min(stream.Length, int.MaxValue));
            }

            var buffer = new byte[MaxBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
            }

            if (total > MaxBytes)
            {
                throw Problem.TooLarge(total);
            }

            return buffer[..total];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
                                          or ArgumentException)
        {
            throw Problem.Unreadable();
        }
    }

    /// <summary>Whether <paramref name="path"/> names a Windows device namespace (<c>\\.\</c> or <c>\\?\</c>, either
    /// separator), where pipes and devices live; never on POSIX.</summary>
    internal static bool IsDevicePath(string path, PathFlavor flavor) =>
        flavor == PathFlavor.Windows && path.Length >= 4
        && path[0] is '\\' or '/' && path[1] is '\\' or '/' && path[2] is '.' or '?' && path[3] is '\\' or '/';

    /// <summary>The type and size of a bitmap from its header, and why the core refuses it: "unsupported_type",
    /// "unreadable", or an object when a side is out of range.</summary>
    private static Sniffed Sniff(ReadOnlySpan<byte> data) =>
        NativeCore.Call("""{"icons.sniff":{}}"""u8, data, reply => reply.Decode<Sniffed>());

    /// <summary>
    /// Whether the stored raster file <paramref name="file"/> holds what an upload of it would have been stored as: its
    /// bytes sniff as PNG, JPEG or WebP, that type's extension is the file's own, and each side is
    /// <see cref="MinSide"/>–<see cref="MaxSide"/> px. Checked before a stored file reaches a decoder, so a file put in
    /// the folder by hand or by a sync (a GIF, a TIFF, any other codec's format) never does.
    /// </summary>
    public static bool IsStoredRaster(string file, byte[] data) =>
        Sniff(data) is { Problem: null, Bitmap: { } bitmap }
        && string.Equals(System.IO.Path.GetExtension(file), "." + bitmap.Extension, StringComparison.Ordinal);

    /// <summary>Why an image was refused.</summary>
    public enum ProblemKind
    {
        TooLarge,
        UnsupportedType,
        SizeOutOfRange,
        Unreadable,
        NotSelfContained,
    }

    /// <summary>Why an image was refused, with a user-facing <see cref="Exception.Message"/>. Equal when the kind and
    /// its numbers are equal.</summary>
    public sealed class Problem : Exception, IEquatable<Problem>
    {
        private Problem(ProblemKind kind, int bytes, int width, int height, string message)
            : base(message)
        {
            Kind = kind;
            Bytes = bytes;
            Width = width;
            Height = height;
        }

        public ProblemKind Kind { get; }

        /// <summary>The file's size for <see cref="ProblemKind.TooLarge"/>, else 0.</summary>
        public int Bytes { get; }

        /// <summary>The image's width for <see cref="ProblemKind.SizeOutOfRange"/>, else 0.</summary>
        public int Width { get; }

        /// <summary>The image's height for <see cref="ProblemKind.SizeOutOfRange"/>, else 0.</summary>
        public int Height { get; }

        public static Problem TooLarge(int bytes) =>
            new(ProblemKind.TooLarge, bytes, 0, 0, MessageOf(new { tooLarge = new { bytes } }));

        public static Problem UnsupportedType() =>
            new(ProblemKind.UnsupportedType, 0, 0, 0, MessageOf("unsupported_type"));

        public static Problem SizeOutOfRange(int width, int height) =>
            new(ProblemKind.SizeOutOfRange, 0, width, height, MessageOf(new { sizeOutOfRange = new { width, height } }));

        public static Problem Unreadable() => new(ProblemKind.Unreadable, 0, 0, 0, MessageOf("unreadable"));

        public static Problem NotSelfContained() =>
            new(ProblemKind.NotSelfContained, 0, 0, 0,
                "The SVG has scripts, images, style sheets or links to other files. Use a self-contained SVG.");

        private static string MessageOf<T>(T problem) =>
            NativeCore.Call(CoreMessage.Request("icons.message", problem), reply => reply.Decode<ProblemText>()).Message;

        public bool Equals(Problem? other) =>
            other is not null && Kind == other.Kind && Bytes == other.Bytes && Width == other.Width && Height == other.Height;

        public override bool Equals(object? obj) => Equals(obj as Problem);

        public override int GetHashCode() => HashCode.Combine(Kind, Bytes, Width, Height);
    }

    private sealed record Rules(int MaxBytes, uint MinSide, uint MaxSide, string Prefix, string SvgExtension);

    private sealed record Sniffed(Bitmap? Bitmap, JsonElement? Problem);

    private sealed record Bitmap(string Extension, int Width, int Height);

    private sealed record ProblemText(string Message);

    /// <summary>The folder of uploaded images, one file per distinct image.</summary>
    public sealed class Library(string directory)
    {
        public string Directory { get; } = directory;

        /// <summary>
        /// Checks the image at <paramref name="path"/>, stores it unless the same image is already stored (then marks it
        /// as the newest) and returns its reference. Throws a <see cref="Problem"/> for a refused image, or the error of
        /// a failed write.
        /// </summary>
        public string Add(string path)
        {
            var data = ReadFile(path);
            if (IsSvg(data))
            {
                return IsSelfContainedSvg(data) ? Store(data, SvgExtension) : throw Problem.NotSelfContained();
            }

            var (bitmap, problem) = Sniff(data);
            if (bitmap is null)
            {
                throw problem?.GetString() == "unsupported_type" ? Problem.UnsupportedType() : Problem.Unreadable();
            }

            return problem is null
                ? Store(data, bitmap.Extension)
                : throw Problem.SizeOutOfRange(bitmap.Width, bitmap.Height);
        }

        /// <summary>The references of the stored images, newest first; empty when the folder does not exist.</summary>
        public IReadOnlyList<string> Refs()
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return [];
            }

            return System.IO.Directory.EnumerateFiles(Directory)
                .Select(file => (Path: file, Name: System.IO.Path.GetFileName(file)))
                .Where(entry => IsValidFileName(entry.Name))
                .Select(entry => (entry.Name, Date: File.GetLastWriteTimeUtc(entry.Path)))
                .OrderByDescending(entry => entry.Date)
                .ThenBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(entry => Ref(entry.Name))
                .ToList();
        }

        /// <summary>Deletes the stored image of a reference; nothing for an invalid reference or a missing file.</summary>
        public void Remove(string reference)
        {
            if (PathFor(reference) is not { } file)
            {
                return;
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }

        /// <summary>The file a reference names, or null for an invalid reference. The file may not exist.</summary>
        public string? PathFor(string reference) =>
            FileName(reference) is { } name ? System.IO.Path.Join(Directory, name) : null;

        /// <summary>Stores <paramref name="data"/> under the SHA-256 of its bytes unless it is already stored (then
        /// marks it as the newest) and returns its reference.</summary>
        private string Store(byte[] data, string extension)
        {
            var name = Convert.ToHexStringLower(SHA256.HashData(data)) + "." + extension;
            var file = System.IO.Path.Join(Directory, name);
            System.IO.Directory.CreateDirectory(Directory);
            if (File.Exists(file))
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
                return Ref(name);
            }

            var temp = System.IO.Path.Join(Directory, $".{name}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, file, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }

                throw;
            }

            return Ref(name);
        }
    }
}
