using LaraNet.Storage;
using Microsoft.AspNetCore.Http;
using System.Text;

namespace LaraNet.Core.Http;

public readonly record struct StreamedEvent(string Data, string Event = "update");

public sealed partial class Response
{
    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider FileTypes = new();

    public static Response Download(string path, string? name = null, IReadOnlyDictionary<string,string>? headers = null,
        string disposition = "attachment", string? contentType = null)
    {
        var file = new FileInfo(path);
        var length = file.Length;
        var modified = file.LastWriteTimeUtc;
        contentType ??= FileTypes.TryGetContentType(file.Name, out var type) ? type : "application/octet-stream";
        var tag = StorageResponseBuilder.WeakETag(length, new DateTimeOffset(modified).ToUnixTimeSeconds(),
            modified.Ticks % TimeSpan.TicksPerSecond * 100, 0);
        return StorageResponseBuilder.Build(new(length, modified, contentType, tag),
            name ?? file.Name, disposition, headers, async (body, start, count, ct) =>
            {
                await using var source = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
                source.Position = start;
                await StorageResponseBuilder.CopyExactlyAsync(source, body, count, ct);
            });
    }

    private static Response WithHeaders(Response response, IReadOnlyDictionary<string,string>? headers)
    {
        if (headers != null)
            foreach (var header in headers)
                response = response.WithHeader(header.Key, header.Value);
        return response;
    }

    public static Response NoContent(int statusCode = 204, IReadOnlyDictionary<string,string>? headers = null)
        => WithHeaders(Empty(statusCode), headers);

    public static Response Stream(Func<Stream,CancellationToken,Task> write, int statusCode = 200,
        IReadOnlyDictionary<string,string>? headers = null, string contentType = "application/octet-stream")
        => WithHeaders(Custom(statusCode, contentType, (http, ct) => HttpMethods.IsHead(http.HttpContext.Request.Method)
            ? Task.CompletedTask : write(http.Body, ct)), headers);

    public static Response StreamDownload(Func<Stream,CancellationToken,Task> write, string name,
        IReadOnlyDictionary<string,string>? headers = null, string disposition = "attachment")
        => Stream(write, headers: headers).WithHeader("Content-Disposition", ContentDispositionFormatter.Format(disposition, name));

    public static Response EventStream(IAsyncEnumerable<StreamedEvent> events, IReadOnlyDictionary<string,string>? headers = null)
        => EventStream(events, new StreamedEvent("</stream>"), headers);

    public static Response EventStream(IAsyncEnumerable<StreamedEvent> events, StreamedEvent? endStreamWith,
        IReadOnlyDictionary<string,string>? headers = null)
        => WithHeaders(Stream(async (body, ct) =>
        {
            async Task Send(StreamedEvent item)
            {
                if (item.Event.AsSpan().ContainsAny('\r','\n')) throw new ArgumentException("Invalid event name.");
                var data = item.Data.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\ndata: ");
                await body.WriteAsync(Encoding.UTF8.GetBytes($"event: {item.Event}\ndata: {data}\n\n"), ct);
                await body.FlushAsync(ct);
            }
            await foreach (var item in events.WithCancellation(ct))
                await Send(item);
            if (endStreamWith is { } end) await Send(end);
        }, contentType: "text/event-stream"), headers).WithHeader("Cache-Control", "no-cache, private")
            .WithHeader("X-Accel-Buffering", "no").WithHeader("Content-Type", "text/event-stream");
}
