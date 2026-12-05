using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Bloop.EntityFramework;

public static class ReadOnlyDbContextExtensions
{
    private static readonly ReadOnlySaveChangesInterceptor SaveChangesInterceptor = new();
    private static readonly ReadOnlyCommandInterceptor CommandInterceptor = new();

    extension(IServiceCollection services)
    {
        // Registers a no-tracking context that refuses every kind of write.
        public IServiceCollection AddReadOnlyDbContext<TReadOnly, TBase>(
            Action<IServiceProvider, DbContextOptionsBuilder> configureProvider)
            where TReadOnly : TBase, IReadOnlyDbContext
            where TBase : DbContext
        {
            services.AddDbContext<TReadOnly>((provider, options) =>
            {
                configureProvider(provider, options);
                options.AddInterceptors(SaveChangesInterceptor, CommandInterceptor)
                    .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
            });

            return services;
        }

        public IServiceCollection AddReadOnlyDbContext<TReadOnly, TBase>(
            Action<DbContextOptionsBuilder> configureProvider)
            where TReadOnly : TBase, IReadOnlyDbContext
            where TBase : DbContext =>
            services.AddReadOnlyDbContext<TReadOnly, TBase>((_, options) => configureProvider(options));
    }

    extension(DbContextOptionsBuilder options)
    {
        // For contexts constructed by hand, such as in tests.
        public DbContextOptionsBuilder AsReadOnly() =>
            options.AddInterceptors(SaveChangesInterceptor, CommandInterceptor)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
    }
}
