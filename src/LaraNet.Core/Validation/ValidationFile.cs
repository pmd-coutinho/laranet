using Microsoft.AspNetCore.Http;

namespace LaraNet.Core.Validation;

/// <summary>
/// An uploaded file in validation data (Symfony's <c>UploadedFile</c> in Laravel). The MIME type comes from the
/// content, like PHP's <c>finfo</c>, through a built-in table of signatures (images, PDF, archives, audio, video, SVG,
/// HTML, JSON and plain text); the extension a type maps to follows Symfony's <c>MimeTypes</c>.
/// </summary>
public sealed class ValidationFile
{
    private readonly Func<Stream>? _open;
    private byte[]? _head;
    private string? _mimeType;

    private ValidationFile(string name, long size, Func<Stream>? open, bool isValid, string path)
    {
        ClientOriginalName = name;
        Size = size;
        _open = open;
        IsValid = isValid;
        Path = path;
    }

    /// <summary>A file from a form upload.</summary>
    public static ValidationFile FromFormFile(IFormFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return new ValidationFile(file.FileName, file.Length, file.OpenReadStream, isValid: true, path: "upload:" + file.Name);
    }

    /// <summary>A file with the given content.</summary>
    public static ValidationFile FromBytes(string name, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new ValidationFile(name, content.LongLength, () => new MemoryStream(content, writable: false), isValid: true, path: "memory:" + name);
    }

    /// <summary>An upload that failed (too large, partial): every file and implicit rule fails with <c>uploaded</c>.</summary>
    public static ValidationFile Failed(string name) => new(name, 0, null, isValid: false, path: string.Empty);

    /// <summary>The name the client sent.</summary>
    public string ClientOriginalName { get; }

    /// <summary>The extension of the client's name, without the dot (<c>getClientOriginalExtension</c>).</summary>
    public string ClientExtension
    {
        get
        {
            var dot = ClientOriginalName.LastIndexOf('.');
            return dot < 0 ? string.Empty : ClientOriginalName[(dot + 1)..];
        }
    }

    /// <summary>The size in bytes.</summary>
    public long Size { get; }

    /// <summary>False for a failed upload.</summary>
    public bool IsValid { get; }

    /// <summary>Where the content lives; empty for a failed upload.</summary>
    public string Path { get; }

    /// <summary>The MIME type read from the content (<c>getMimeType</c>).</summary>
    public string MimeType => _mimeType ??= Internal.MimeSniffer.Sniff(Head(), Size);

    /// <summary>The extension of <see cref="MimeType"/> (<c>guessExtension</c>), or null.</summary>
    public string? GuessExtension() => Internal.MimeSniffer.Extension(MimeType);

    /// <summary>The image width and height, or null when the content is not a readable image.</summary>
    public (int Width, int Height)? Dimensions() => Internal.ImageSize.Read(Head(64 * 1024));

    /// <summary>
    /// A fresh stream over the content, read from the start, for storing without buffering the whole file. A failed
    /// upload has no content and throws.
    /// </summary>
    public Stream OpenReadStream()
        => _open is not null && IsValid
            ? _open()
            : throw new InvalidOperationException($"The upload '{ClientOriginalName}' failed and has no content to read.");

    /// <summary>The whole content.</summary>
    public byte[] ReadAllBytes()
    {
        if (_open is null)
            return [];
        using var stream = _open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private byte[] Head(int length = 8192)
    {
        if (_head is { } head && (head.Length >= length || head.Length >= Size))
            return head;
        if (_open is null)
            return _head = [];
        using var stream = _open();
        var buffer = new byte[(int)Math.Min(length, Math.Max(Size, 0))];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = stream.Read(buffer, read, buffer.Length - read);
            if (n == 0)
                break;
            read += n;
        }
        return _head = read == buffer.Length ? buffer : buffer[..read];
    }

    public override string ToString() => ClientOriginalName;
}
