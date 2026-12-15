using System.Buffers.Binary;
using System.Text;

namespace LaraNet.Core.Validation.Internal;

/// <summary>
/// A small stand-in for PHP's <c>finfo</c>: the MIME type of common formats from their signatures, and Symfony's
/// first extension for each type.
/// </summary>
internal static class MimeSniffer
{
    private static readonly Dictionary<string, string> Extensions = new(StringComparer.Ordinal)
    {
        ["image/jpeg"] = "jpg",
        ["image/png"] = "png",
        ["image/gif"] = "gif",
        ["image/bmp"] = "bmp",
        ["image/webp"] = "webp",
        ["image/tiff"] = "tif",
        ["image/vnd.microsoft.icon"] = "ico",
        ["image/avif"] = "avif",
        ["image/heic"] = "heic",
        ["image/svg+xml"] = "svg",
        ["application/pdf"] = "pdf",
        ["application/zip"] = "zip",
        ["application/gzip"] = "gz",
        ["application/x-7z-compressed"] = "7z",
        ["application/x-rar"] = "rar",
        ["application/json"] = "json",
        ["application/octet-stream"] = "bin",
        ["audio/mpeg"] = "mp3",
        ["audio/ogg"] = "oga",
        ["audio/x-wav"] = "wav",
        ["audio/flac"] = "flac",
        ["video/mp4"] = "mp4",
        ["video/webm"] = "webm",
        ["video/x-msvideo"] = "avi",
        ["video/quicktime"] = "mov",
        ["text/plain"] = "txt",
        ["text/html"] = "html",
        ["text/xml"] = "xml",
        ["text/csv"] = "csv",
    };

    public static string? Extension(string mimeType) => Extensions.TryGetValue(mimeType, out var extension) ? extension : null;

    public static string Sniff(ReadOnlySpan<byte> head, long size)
    {
        if (size == 0 || head.Length == 0)
            return "application/x-empty";
        if (head.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }))
            return "image/jpeg";
        if (head.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return "image/png";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return "image/gif";
        if (head.StartsWith("BM"u8) && head.Length >= 14)
            return "image/bmp";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8))
        {
            var kind = head.Slice(8, 4);
            if (kind.SequenceEqual("WEBP"u8))
                return "image/webp";
            if (kind.SequenceEqual("WAVE"u8))
                return "audio/x-wav";
            if (kind.SequenceEqual("AVI "u8))
                return "video/x-msvideo";
        }
        if (head.StartsWith(new byte[] { 0x49, 0x49, 0x2A, 0x00 }) || head.StartsWith(new byte[] { 0x4D, 0x4D, 0x00, 0x2A }))
            return "image/tiff";
        if (head.StartsWith(new byte[] { 0x00, 0x00, 0x01, 0x00 }))
            return "image/vnd.microsoft.icon";
        if (head.Length >= 12 && head.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(head.Slice(8, 4));
            return brand switch
            {
                "avif" or "avis" => "image/avif",
                "heic" or "heix" or "mif1" => "image/heic",
                "qt  " => "video/quicktime",
                _ => "video/mp4",
            };
        }
        if (head.StartsWith("%PDF-"u8))
            return "application/pdf";
        if (head.StartsWith("PK\x03\x04"u8) || head.StartsWith("PK\x05\x06"u8))
            return "application/zip";
        if (head.StartsWith(new byte[] { 0x1F, 0x8B }))
            return "application/gzip";
        if (head.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }))
            return "application/x-7z-compressed";
        if (head.StartsWith("Rar!"u8))
            return "application/x-rar";
        if (head.StartsWith("ID3"u8) || (head.Length > 1 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0))
            return "audio/mpeg";
        if (head.StartsWith("OggS"u8))
            return "audio/ogg";
        if (head.StartsWith("fLaC"u8))
            return "audio/flac";
        if (head.StartsWith(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }))
            return "video/webm";
        if (!LooksLikeText(head))
            return "application/octet-stream";

        var text = Encoding.UTF8.GetString(head).TrimStart('﻿', ' ', '\t', '\r', '\n');
        var lower = text.ToLowerInvariant();
        if (lower.StartsWith("<?php", StringComparison.Ordinal))
            return "text/x-php";
        if (lower.StartsWith("<svg", StringComparison.Ordinal) || (lower.StartsWith("<?xml", StringComparison.Ordinal) && lower.Contains("<svg", StringComparison.Ordinal)))
            return "image/svg+xml";
        if (lower.StartsWith("<?xml", StringComparison.Ordinal))
            return "text/xml";
        if (lower.StartsWith("<!doctype html", StringComparison.Ordinal) || lower.StartsWith("<html", StringComparison.Ordinal))
            return "text/html";
        if ((text.StartsWith('{') || text.StartsWith('[')) && head.Length == size && IsJson(head))
            return "application/json";
        if (LooksLikeCsv(text))
            return "text/csv";
        return "text/plain";
    }

    // libmagic's text test: no NUL and no control bytes other than the usual whitespace, BEL, backspace and escape.
    // UTF-8, ISO-8859 and other 8-bit text all count (finfo reports text/plain for them).
    private static bool LooksLikeText(ReadOnlySpan<byte> head)
    {
        foreach (var b in head)
        {
            if (b < 0x20 && b is not ((byte)'\t' or (byte)'\n' or (byte)'\r' or 0x0B or 0x0C or 0x07 or 0x08 or 0x1B))
                return false;
            if (b == 0x7F)
                return false;
        }
        return true;
    }

    // libmagic's CSV test (is_csv.c), simplified: at least two lines with the same number (one or more) of
    // separating commas outside double quotes.
    private static bool LooksLikeCsv(string text)
    {
        var lines = text.Split('\n');
        var count = lines.Length > 0 && lines[^1].Length == 0 ? lines.Length - 1 : lines.Length;
        if (count < 2)
            return false;
        var fields = -1;
        for (var l = 0; l < count; l++)
        {
            var commas = 0;
            var quoted = false;
            foreach (var c in lines[l])
            {
                if (c == '"')
                    quoted = !quoted;
                else if (c == ',' && !quoted)
                    commas++;
            }
            if (commas == 0 || (fields >= 0 && commas != fields))
                return false;
            fields = commas;
        }
        return true;
    }

    private static bool IsJson(ReadOnlySpan<byte> content)
    {
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(content);
            if (!reader.Read())
                return false;
            reader.Skip();
            return !reader.Read();
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

/// <summary>Image width and height from PNG, GIF, JPEG, BMP and WebP headers (PHP's <c>getimagesize</c>).</summary>
internal static class ImageSize
{
    public static (int Width, int Height)? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }))
            return ((int)BinaryPrimitives.ReadUInt32BigEndian(data[16..]), (int)BinaryPrimitives.ReadUInt32BigEndian(data[20..]));
        if (data.Length >= 10 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)))
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
        if (data.Length >= 26 && data.StartsWith("BM"u8))
            return (Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data[18..])), Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data[22..])));
        if (data.Length >= 30 && data.StartsWith("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            return WebP(data);
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
            return Jpeg(data);
        return null;
    }

    private static (int, int)? WebP(ReadOnlySpan<byte> data)
    {
        var chunk = data.Slice(12, 4);
        if (chunk.SequenceEqual("VP8 "u8) && data.Length >= 30)
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[28..]) & 0x3FFF);
        if (chunk.SequenceEqual("VP8L"u8) && data.Length >= 25)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data[21..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }
        if (chunk.SequenceEqual("VP8X"u8) && data.Length >= 30)
            return ((data[24] | data[25] << 8 | data[26] << 16) + 1, (data[27] | data[28] << 8 | data[29] << 16) + 1);
        return null;
    }

    private static (int, int)? Jpeg(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF)
                return null;
            var marker = data[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(i + 2)..]);
            // SOF0..SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                return (BinaryPrimitives.ReadUInt16BigEndian(data[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(data[(i + 5)..]));
            i += 2 + length;
        }
        return null;
    }
}

/// <summary><c>mb_check_encoding</c> for the encodings .NET can check strictly.</summary>
internal static class EncodingCheck
{
    public static bool IsValid(byte[] bytes, string encoding)
    {
        switch (encoding.ToUpperInvariant().Replace("_", "-", StringComparison.Ordinal))
        {
            case "UTF-8" or "UTF8":
                return Strict(new UTF8Encoding(false, true), bytes);
            case "ASCII" or "US-ASCII":
                return bytes.All(static b => b < 0x80);
            case "ISO-8859-1" or "LATIN1" or "8BIT" or "BINARY":
                return true;
            case "UTF-16" or "UTF-16BE":
                return bytes.Length % 2 == 0 && Strict(new UnicodeEncoding(true, false, true), bytes);
            case "UTF-16LE":
                return bytes.Length % 2 == 0 && Strict(new UnicodeEncoding(false, false, true), bytes);
            case "UTF-32" or "UTF-32BE":
                return bytes.Length % 4 == 0 && Strict(new UTF32Encoding(true, false, true), bytes);
            case "UTF-32LE":
                return bytes.Length % 4 == 0 && Strict(new UTF32Encoding(false, false, true), bytes);
            default:
                throw new ArgumentException($"Validation rule encoding parameter [{encoding}] is not a valid encoding.");
        }
    }

    /// <summary>The encodings <see cref="IsValid"/> knows, for the build-time check.</summary>
    public static readonly string[] Known = ["UTF-8", "UTF8", "ASCII", "US-ASCII", "ISO-8859-1", "LATIN1", "8BIT", "BINARY", "UTF-16", "UTF-16BE", "UTF-16LE", "UTF-32", "UTF-32BE", "UTF-32LE"];

    private static bool Strict(Encoding encoding, byte[] bytes)
    {
        try
        {
            encoding.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
