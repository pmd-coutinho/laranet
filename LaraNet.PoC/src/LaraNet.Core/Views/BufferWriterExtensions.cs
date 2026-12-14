using System.Buffers;

namespace LaraNet.Core.Views;

internal static class BufferWriterExtensions
{
    private const int MaxChunk = 4096;

    /// <summary>
    /// Copies <paramref name="source"/> into the writer, always asking for a non-zero size. Kestrel's response
    /// <c>PipeWriter</c> returns an empty span from <c>GetSpan()</c> without a size hint before the response has
    /// started, which makes <c>BuffersExtensions.Write</c> throw.
    /// </summary>
    public static void WriteBytes(this IBufferWriter<byte> writer, ReadOnlySpan<byte> source)
    {
        while (!source.IsEmpty)
        {
            var destination = writer.GetSpan(Math.Min(source.Length, MaxChunk));
            var count = Math.Min(destination.Length, source.Length);
            if (count == 0)
                throw new InvalidOperationException("The output returned an empty buffer for a non-zero size hint.");
            source[..count].CopyTo(destination);
            writer.Advance(count);
            source = source[count..];
        }
    }
}
