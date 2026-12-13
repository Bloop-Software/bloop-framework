using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Bloop.EntityFramework.PostgreSql;

// The reader's own pool of connections. There is none where no reader is configured.
public sealed class NpgsqlReaderDataSource(string? connectionString) : IDisposable, IAsyncDisposable
{
    public NpgsqlDataSource? DataSource { get; } =
        string.IsNullOrEmpty(connectionString) ? null : NpgsqlDataSource.Create(connectionString);

    public void Dispose() => DataSource?.Dispose();

    public ValueTask DisposeAsync() => DataSource?.DisposeAsync() ?? ValueTask.CompletedTask;
}

// One connection to the reader per scope, shared by every read-only context in it. Like
// the writer's it is opened when a query first needs it, so a scope that reads nothing
// from the reader costs the reader nothing.
public sealed class NpgsqlReaderConnection(NpgsqlConnection connection) : IDisposable, IAsyncDisposable
{
    public NpgsqlConnection Connection { get; } = connection;

    public void Dispose() => Connection.Dispose();

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
}

public static class ReaderConnectionExtensions
{
    extension(IServiceCollection services)
    {
        // Lets read-only contexts read from a second server that follows the first, in
        // the scopes that can live with data a moment old: those for which onlyReads
        // answers true when the scope first uses a read-only context. Without a reader
        // connection string there is no second server and no second connection, and
        // every scope reads from the writer. Call after AddSharedNpgsqlConnection.
        public IServiceCollection AddReaderNpgsqlConnection(
            Func<IServiceProvider, string?> connectionString, Func<IServiceProvider, bool> onlyReads)
        {
            services.TryAddSingleton(provider => new NpgsqlReaderDataSource(connectionString(provider)));
            services.TryAddScoped(provider => new DatabaseRoute(
                provider.GetRequiredService<NpgsqlReaderDataSource>().DataSource != null && onlyReads(provider)));
            services.TryAddScoped(provider => new NpgsqlReaderConnection(
                provider.GetRequiredService<NpgsqlReaderDataSource>().DataSource!.CreateConnection()));
            return services;
        }
    }

    extension(DbContextOptionsBuilder options)
    {
        // For read-only contexts: the reader's connection in a scope routed to the reader,
        // and otherwise the connection the scope's writable contexts share, so that reads
        // see what the scope has written and take part in its transaction.
        public DbContextOptionsBuilder UseReaderNpgsqlConnection(IServiceProvider provider) =>
            provider.GetService<DatabaseRoute>() is { ReadsFromReader: true }
                ? options.UseNpgsql(provider.GetRequiredService<NpgsqlReaderConnection>().Connection)
                : options.UseSharedNpgsqlConnection(provider);
    }
}
