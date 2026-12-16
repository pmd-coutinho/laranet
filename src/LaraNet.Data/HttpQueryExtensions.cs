using System.Text.Json.Serialization.Metadata;
using LaraNet.Core.Http;
using Microsoft.EntityFrameworkCore;

namespace LaraNet.Data;

public static class HttpQueryExtensions
{
    private static readonly Response CachedNotFound = Response.NotFound("Not Found").Freeze();

    /// <summary>
    /// Executes <see cref="EntityFrameworkQueryableExtensions.FirstOrDefaultAsync{TSource}(IQueryable{TSource}, CancellationToken)"/>
    /// and maps the result directly to a 200 JSON <see cref="Response"/> or a frozen 404 without throwing exceptions.
    /// </summary>
    public static async Task<Response> FirstOrNotFoundAsync<T>(
        this IQueryable<T> query,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        var item = await query.FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return item is null ? CachedNotFound : Response.Json(item, jsonTypeInfo);
    }
}
