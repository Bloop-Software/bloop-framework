using Bloop.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Bloop.EntityFramework.PostgreSql;

public static class SharedConnectionExtensions
{
    extension(IServiceCollection services)
    {
        // One connection per scope, shared by every context in it. That is what lets
        // several contexts take part in a single transaction, and it keeps a scope to
        // one pooled connection however many contexts it uses.
        public IServiceCollection AddSharedNpgsqlConnection(string connectionString) =>
            services.AddSharedNpgsqlConnection(_ => connectionString);

        public IServiceCollection AddSharedNpgsqlConnection(Func<IServiceProvider, string> connectionString)
        {
            services.TryAddSingleton(provider => NpgsqlDataSource.Create(connectionString(provider)));
            services.TryAddScoped(provider => provider.GetRequiredService<NpgsqlDataSource>().CreateConnection());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IStaleSettingsDetector, RejectedCredentialsDetector>());
            return services;
        }
    }

    extension(DbContextOptionsBuilder options)
    {
        public DbContextOptionsBuilder UseSharedNpgsqlConnection(IServiceProvider provider) =>
            options.UseNpgsql(provider.GetRequiredService<NpgsqlConnection>());
    }
}
