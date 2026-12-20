using System.Text.Json;
using System.Text.Json.Serialization;
using LaraNet.Core.Pagination;
using Xunit;
using Xunit.Abstractions;

namespace LaraNet.Tests.Database;

[JsonSerializable(typeof(LengthAwarePaginator<M23ItemRow>))]
[JsonSerializable(typeof(Paginator<M23ItemRow>))]
[JsonSerializable(typeof(CursorPaginator<M23ItemRow>))]
internal sealed partial class M23PaginationJsonContext : JsonSerializerContext;

/// <summary>
/// M23: what a page costs once warm, outside the database: building a paginator and writing its JSON with
/// source-generated serialization. The link window is bounded, so the cost does not grow with the number of pages.
/// </summary>
public sealed class PaginationAllocationM23Tests(ITestOutputHelper output)
{
    private static readonly M23ItemRow[] Rows = [.. Enumerable.Range(1, 15).Select(static i => new M23ItemRow(i, "Item " + i))];
    private static readonly PaginatorOptions Options = new() { Path = "http://localhost/items" };

    private static long Measure(Action action)
    {
        for (var i = 0; i < 200; i++)
            action();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
            action();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
    }

    [Fact]
    public void A_length_aware_page_costs_the_same_for_ten_pages_and_a_million()
    {
        var buffer = new MemoryStream(64 * 1024);
        using var writer = new Utf8JsonWriter(buffer);

        void Page(long total)
        {
            buffer.Position = 0;
            writer.Reset(buffer);
            var paginator = new LengthAwarePaginator<M23ItemRow>(Rows, total, 15, 6, Options);
            JsonSerializer.Serialize(writer, paginator, M23PaginationJsonContext.Default.LengthAwarePaginatorM23ItemRow);
        }

        var small = Measure(() => Page(150));
        var huge = Measure(() => Page(15_000_000));
        // 100,000 and 999,999 pages: the page numbers have the same number of digits, so the cost must be the same.
        var sixDigits = Measure(() => Page(1_500_000));
        var sixDigitsMore = Measure(() => Page(14_999_985));
        var simple = Measure(() =>
        {
            buffer.Position = 0;
            writer.Reset(buffer);
            JsonSerializer.Serialize(writer, new Paginator<M23ItemRow>(Rows, 14, 2, Options), M23PaginationJsonContext.Default.PaginatorM23ItemRow);
        });
        output.WriteLine($"length-aware, 10 pages: {small} B; 100,000: {sixDigits} B; 999,999: {sixDigitsMore} B; 1,000,000: {huge} B; simple: {simple} B");

        // The window holds at most 13 page links plus two separators either way; only the digits of the numbers grow
        // (about 1.8 KB from 10 to a million pages: one or two more characters in each URL and label).
        Assert.True(Math.Abs(sixDigitsMore - sixDigits) <= 256, $"{sixDigitsMore} B for 999,999 pages vs {sixDigits} B for 100,000");
        Assert.True(huge <= small + 4096, $"{huge} B for a million pages vs {small} B for ten");
        // A page of 15 rows: the URLs and links are strings, so a few KB; a regression to per-link allocation of
        // JSON nodes or a reflection fallback costs several times this.
        Assert.True(small < 10 * 1024, $"{small} B");
        Assert.True(simple < 3 * 1024, $"{simple} B");
    }

    [Fact]
    public void Cursor_fast_path_round_trips_ascii_unicode_null_and_special_characters()
    {
        var cases = new[]
        {
            new Cursor(new Dictionary<string, object?> { ["id"] = 42L }, pointsToNextItems: true),
            new Cursor(new Dictionary<string, object?> { ["created_at"] = "2026-12-20T12:00:00Z", ["id"] = 99L }, pointsToNextItems: false),
            new Cursor(new Dictionary<string, object?> { ["title"] = "quote\"slash\\line\nnext", ["note"] = null }, pointsToNextItems: true),
            new Cursor(new Dictionary<string, object?> { ["label"] = "café 日本", ["flag"] = true }, pointsToNextItems: false),
        };

        foreach (var expected in cases)
        {
            var encoded = expected.Encode();
            var decoded = Cursor.FromEncoded(encoded);
            Assert.NotNull(decoded);
            Assert.Equal(expected.PointsToNextItems, decoded!.PointsToNextItems);
            Assert.Equal(expected.Parameters.Count, decoded.Parameters.Count);
            foreach (var (key, value) in expected.Parameters)
                Assert.Equal(value?.ToString(), decoded.Parameter(key)?.ToString());
        }
    }
}
