using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Bloop.EntityFramework.PostgreSql;

// A database that exists for the lifetime of this object, for tests that need the real
// server. It is created empty under a unique name on the given server and dropped again
// on disposal, so nothing that already exists on that server is ever touched.
public sealed class TemporaryDatabase : IAsyncDisposable
{
    public const string ServerVariable = "BLOOP_TEST_PG";

    private TemporaryDatabase(string connectionString)
    {
        ConnectionString = connectionString;
    }

    // A connection string to a PostgreSQL 16+ server whose user may create databases,
    // or null when tests that need one should be skipped.
    public static string? ServerConnectionString => Environment.GetEnvironmentVariable(ServerVariable);

    public string ConnectionString { get; }

    public static async Task<TemporaryDatabase> CreateAsync(string serverConnectionString, string prefix = "bloop_test")
    {
        var connectionString = new NpgsqlConnectionStringBuilder(serverConnectionString)
        {
            Database = $"{prefix}_{Guid.NewGuid():N}",
        }.ConnectionString;

        await using var context = CreateContext(connectionString);
        await context.GetService<IRelationalDatabaseCreator>().CreateAsync();

        return new TemporaryDatabase(connectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await using var context = CreateContext(ConnectionString);
        await context.Database.EnsureDeletedAsync();
    }

    private static DbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder().UseNpgsql(connectionString).Options);
}
