using System.Text;

namespace LaraNet.Testing;

/// <summary>A file to upload in a multipart request (Laravel's <c>UploadedFile::fake()</c>).</summary>
public sealed record TestFile(string Field, string Name, byte[] Content, string ContentType = "application/octet-stream")
{
    /// <summary>A file with this text as its content.</summary>
    public static TestFile FromText(string field, string name, string text, string contentType = "text/plain")
        => new(field, name, Encoding.UTF8.GetBytes(text), contentType);

    /// <summary>A file of <paramref name="kilobytes"/> KB of random bytes (Laravel's <c>UploadedFile::fake()->create($name, $kilobytes)</c>).</summary>
    public static TestFile Create(string field, string name, int kilobytes, string contentType = "application/octet-stream")
    {
        var bytes = new byte[kilobytes * 1024];
        Random.Shared.NextBytes(bytes);
        return new TestFile(field, name, bytes, contentType);
    }
}
