using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Data;

public static class LaraNetDataServiceCollectionExtensions
{
    public static IServiceCollection AddLaraNetData<TDbContext>(this IServiceCollection services)
        where TDbContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddTransient<ITransactionRunner<TDbContext>, EfTransactionRunner<TDbContext>>();
        return services;
    }
}
