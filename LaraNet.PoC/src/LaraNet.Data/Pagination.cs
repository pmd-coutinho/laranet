using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace LaraNet.Data;

public readonly record struct PageRequest(int Page, int PageSize)
{
    public long Offset => (long)(Math.Max(1, Page) - 1) * Math.Max(1, PageSize);

    public static PageRequest Create(
        int page,
        int pageSize,
        int defaultPageSize = 20,
        int maxPageSize = 100)
    {
        var normalizedMax = Math.Max(1, maxPageSize);
        var normalizedDefault = Math.Clamp(defaultPageSize, 1, normalizedMax);
        var clampedPage = page < 1 ? 1 : page;
        var clampedSize = pageSize < 1
            ? normalizedDefault
            : Math.Min(pageSize, normalizedMax);
        return new PageRequest(clampedPage, clampedSize);
    }

    public static PageRequest FromQuery(
        string? page,
        string? pageSize,
        int defaultPageSize = 20,
        int maxPageSize = 100)
    {
        var parsedPage = int.TryParse(page, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
            ? p
            : 1;
        var parsedSize = int.TryParse(pageSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)
            ? s
            : defaultPageSize;
        return Create(parsedPage, parsedSize, defaultPageSize, maxPageSize);
    }
}

public sealed record PagedResult<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages,
    bool HasPrevious,
    bool HasNext);

public static class PaginationExtensions
{
    public const int DefaultMaxPageSize = 100;

    /// <summary>
    /// Projects an ordered query. Include a unique tie-breaker in the ordering.
    /// The count and page are separate reads and can observe concurrent changes.
    /// Issues constant 2 SQL queries for in-range pages (1 count query when empty or beyond the last page).
    /// </summary>
    public static Task<PagedResult<TDto>> ToPageAsync<TEntity, TDto>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, TDto>> selector,
        PageRequest page,
        CancellationToken ct = default)
        => ToPageAsync(query, selector, page, DefaultMaxPageSize, ct);

    public static async Task<PagedResult<TDto>> ToPageAsync<TEntity, TDto>(
        this IOrderedQueryable<TEntity> query,
        Expression<Func<TEntity, TDto>> selector,
        PageRequest page,
        int maxPageSize,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(selector);

        var normalized = PageRequest.Create(page.Page, page.PageSize, maxPageSize: maxPageSize);
        var (effectivePage, effectiveSize) = normalized;

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var totalPages = totalCount == 0
            ? 0
            : (int)Math.Ceiling(totalCount / (double)effectiveSize);

        IReadOnlyList<TDto> items;
        if (totalCount == 0 || effectivePage > totalPages)
        {
            items = [];
        }
        else
        {
            items = await query
                .Skip(checked((int)normalized.Offset))
                .Take(effectiveSize)
                .Select(selector)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        return new PagedResult<TDto>(
            Items: items,
            Page: effectivePage,
            PageSize: effectiveSize,
            TotalCount: totalCount,
            TotalPages: totalPages,
            HasPrevious: effectivePage > 1 && totalPages > 0,
            HasNext: effectivePage < totalPages);
    }
}
