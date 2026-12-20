using LaraNet.Core.Http.Resources;
using LaraNet.Core.Pagination;

namespace LaraNet.Core.Support;

/// <summary>Integrates <see cref="Collection{TKey, TValue}"/> with M21 API resources and M23 paginators.</summary>
public static class CollectionInteropExtensions
{
    /// <summary>Converts a collection to an API <see cref="ResourceCollection"/>.</summary>
    public static ResourceCollection ToResourceCollection<TKey, TValue>(
        this Collection<TKey, TValue> source,
        Func<TValue, JsonResource> mapper)
        where TKey : notnull
        => new(source.Select(mapper));

    /// <summary>Converts a collection of <see cref="JsonResource"/> items to a <see cref="ResourceCollection"/>.</summary>
    public static ResourceCollection ToResourceCollection<TKey, TValue>(
        this Collection<TKey, TValue> source)
        where TKey : notnull
        where TValue : JsonResource
        => new(source);

    /// <summary>Creates a <see cref="LengthAwarePaginator{T}"/> over an in-memory collection.</summary>
    public static LengthAwarePaginator<TValue> Paginate<TKey, TValue>(
        this Collection<TKey, TValue> source,
        int perPage = Paginator.DefaultPerPage,
        int page = 1,
        PaginatorOptions? options = null)
        where TKey : notnull
    {
        if (perPage < 1)
            throw new ArgumentOutOfRangeException(nameof(perPage), "Per-page size must be positive.");
        if (page < 1)
            page = 1;
        var items = source.Skip((page - 1) * perPage).Take(perPage).Values().ToList();
        return new LengthAwarePaginator<TValue>(items, source.Count, perPage, page, options);
    }

    /// <summary>Creates a simple <see cref="Paginator{T}"/> over an in-memory collection.</summary>
    public static Paginator<TValue> SimplePaginate<TKey, TValue>(
        this Collection<TKey, TValue> source,
        int perPage = Paginator.DefaultPerPage,
        int page = 1,
        PaginatorOptions? options = null)
        where TKey : notnull
    {
        if (perPage < 1)
            throw new ArgumentOutOfRangeException(nameof(perPage), "Per-page size must be positive.");
        if (page < 1)
            page = 1;
        var slice = source.Skip((page - 1) * perPage).Take(perPage + 1).Values().ToList();
        return new Paginator<TValue>(slice, perPage, page, options);
    }

    /// <summary>Exposes a <see cref="LengthAwarePaginator{T}"/>'s items as a <see cref="Collection{TKey, TValue}"/>.</summary>
    public static Collection<int, T> ToCollection<T>(this LengthAwarePaginator<T> paginator)
        => Collection<int, T>.FromValues(paginator.Items);

    /// <summary>Exposes a simple <see cref="Paginator{T}"/>'s items as a <see cref="Collection{TKey, TValue}"/>.</summary>
    public static Collection<int, T> ToCollection<T>(this Paginator<T> paginator)
        => Collection<int, T>.FromValues(paginator.Items);

    /// <summary>Exposes a <see cref="CursorPaginator{T}"/>'s items as a <see cref="Collection{TKey, TValue}"/>.</summary>
    public static Collection<int, T> ToCollection<T>(this CursorPaginator<T> paginator)
        => Collection<int, T>.FromValues(paginator.Items);
}
