export interface RouteDefinition<TMethod extends string = string> {
    url: string;
    method: TMethod;
}

export interface RouteFormDefinition<TMethod extends string = string> {
    action: string;
    method: TMethod;
}

export interface RouteQueryOptions {
    query?: Record<string, string | number | boolean | undefined>;
    mergeQuery?: Record<string, string | number | boolean | undefined>;
}

function appendQuery(url: string, options?: RouteQueryOptions): string {
    const query = options?.query ?? options?.mergeQuery;
    if (!query) return url;
    const params = new URLSearchParams();
    for (const [key, value] of Object.entries(query)) {
        if (value !== undefined) params.set(key, String(value));
    }
    const qs = params.toString();
    return qs ? `${url}?${qs}` : url;
}

export function defineRoute<TMethod extends 'get' | 'post' | 'put' | 'patch' | 'delete'>(
    path: string,
    method: TMethod,
) {
    const routeFn = (options?: RouteQueryOptions): RouteDefinition<TMethod> => ({
        url: appendQuery(path, options),
        method,
    });
    routeFn.definition = { methods: [method], url: path } as const;
    routeFn.url = (options?: RouteQueryOptions) => appendQuery(path, options);
    routeFn.form = (options?: RouteQueryOptions): RouteFormDefinition<TMethod> => ({
        action: appendQuery(path, options),
        method,
    });
    const record = routeFn as unknown as Record<string, unknown>;
    if (method === 'get') {
        record.get = routeFn;
        record.head = (options?: RouteQueryOptions) => ({
            url: appendQuery(path, options),
            method: 'head' as const,
        });
    } else {
        record[method] = routeFn;
    }
    return routeFn;
}
