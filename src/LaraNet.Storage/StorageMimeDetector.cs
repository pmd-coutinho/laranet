using System.Text;

namespace LaraNet.Storage;

/// <summary>
/// Content-first MIME type detection with extension fallback, matching Flysystem's <c>FinfoMimeTypeDetector</c>
/// and Symfony's <c>MimeTypes</c> extension mapping.
/// </summary>
public static class StorageMimeDetector
{
    private static readonly Dictionary<string, string> ExtensionMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain",
        [".csv"] = "text/csv",
        [".htm"] = "text/html",
        [".html"] = "text/html",
        [".css"] = "text/css",
        [".js"] = "application/javascript",
        [".mjs"] = "application/javascript",
        [".json"] = "application/json",
        [".xml"] = "application/xml",
        [".md"] = "text/markdown",
        [".ics"] = "text/calendar",
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".ico"] = "image/vnd.microsoft.icon",
        [".svg"] = "image/svg+xml",
        [".avif"] = "image/avif",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".bin"] = "application/octet-stream",
    };

    private static readonly Dictionary<string, string> MimeToExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text/plain"] = "txt",
        ["text/csv"] = "csv",
        ["text/html"] = "html",
        ["text/css"] = "css",
        ["application/javascript"] = "js",
        ["text/javascript"] = "js",
        ["application/json"] = "json",
        ["application/xml"] = "xml",
        ["text/xml"] = "xml",
        ["text/markdown"] = "md",
        ["application/pdf"] = "pdf",
        ["application/zip"] = "zip",
        ["application/gzip"] = "gz",
        ["image/png"] = "png",
        ["image/jpeg"] = "jpg",
        ["image/gif"] = "gif",
        ["image/webp"] = "webp",
        ["image/bmp"] = "bmp",
        ["image/svg+xml"] = "svg",
        ["image/avif"] = "avif",
        ["audio/mpeg"] = "mp3",
        ["audio/wav"] = "wav",
        ["video/mp4"] = "mp4",
        ["video/webm"] = "webm",
        ["application/octet-stream"] = "bin",
    };

    /// <summary>Detects MIME type from content magic bytes and path extension.</summary>
    public static string Detect(string? path, ReadOnlySpan<byte> head)
    {
        var ext = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path);

        // 1. Binary magic signatures first (unambiguous).
        if (head.Length >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47 &&
            head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A)
            return "image/png";

        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return "image/jpeg";

        if (head.Length >= 6 && (head[..6].SequenceEqual("GIF87a"u8) || head[..6].SequenceEqual("GIF89a"u8)))
            return "image/gif";

        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
            return "image/webp";

        if (head.Length >= 2 && head[0] == 0x42 && head[1] == 0x4D)
            return "image/bmp";

        if (head.Length >= 5 && head[..5].SequenceEqual("%PDF-"u8))
            return "application/pdf";

        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] is 0x03 or 0x05 or 0x07 && head[3] is 0x04 or 0x06 or 0x08)
        {
            if (ExtensionMap.TryGetValue(ext, out var officeMime) && officeMime.Contains("openxmlformats", StringComparison.Ordinal))
                return officeMime;
            return "application/zip";
        }

        if (head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B)
            return "application/gzip";

        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
            return "video/mp4";

        // 2. For text-like content, check markup signatures, then extension, then text/plain vs application/octet-stream.
        if (IsLikelyText(head))
        {
            var text = Encoding.UTF8.GetString(head).TrimStart();
            if (text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
                (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && text.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
                return "image/svg+xml";

            if (text.StartsWith("<!DOCTYPE html", StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith("<html", StringComparison.OrdinalIgnoreCase))
                return "text/html";

            // Extension refines text/plain (e.g. .css, .js, .csv, .json, .md), matching Flysystem's FinfoMimeTypeDetector.
            if (!string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var textExtMime))
                return textExtMime;

            if ((text.StartsWith('{') && text.TrimEnd().EndsWith('}')) || (text.StartsWith('[') && text.TrimEnd().EndsWith(']')))
                return "application/json";

            return "text/plain";
        }

        // 3. Fallback to extension if known, otherwise application/octet-stream.
        if (!string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var fallbackMime))
            return fallbackMime;

        return "application/octet-stream";
    }

    public static string DetectFromPath(string? path)
    {
        var ext = string.IsNullOrEmpty(path) ? string.Empty : Path.GetExtension(path);
        return !string.IsNullOrEmpty(ext) && ExtensionMap.TryGetValue(ext, out var mime)
            ? mime
            : "application/octet-stream";
    }

    public static string? ExtensionForMime(string? mimeType)
        => !string.IsNullOrEmpty(mimeType) && MimeToExtension.TryGetValue(mimeType, out var ext) ? ext : null;

    private static bool IsLikelyText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return true;
        foreach (var b in bytes)
        {
            if (b == 0)
                return false;
            if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B))
                return false;
        }
        return true;
    }
}
