using Bloop.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Bloop.EntityFramework.PostgreSql.Tests;

// Checks what would be sent to the database, without needing one.
public class GeneratedSqlTests
{
    private static string Sql()
    {
        using var context = ShopDbContext.Offline();
        return string.Join("\n", ModelSchemaExtensions.GenerateSql(context, ModelSchemaExtensions.CreateOperations(context)));
    }

    [Fact]
    public void CreateOperations_LeaveOutTablesOwnedElsewhere_ButKeepForeignKeysToThem()
    {
        using var context = ShopDbContext.Offline();
        var tables = ModelSchemaExtensions.CreateOperations(context).OfType<CreateTableOperation>().Select(t => t.Name);

        Assert.Equal(["order", "order_line"], tables.Order());
        Assert.Contains("REFERENCES core.\"user\" (id) ON DELETE RESTRICT", Sql());
    }

    [Fact]
    public void GeneratedSql_CoversWhatHandWrittenDdlMissed()
    {
        var sql = Sql();

        Assert.Contains("CONSTRAINT order_reference_key UNIQUE (reference)", sql);
        Assert.Contains("REFERENCES shop.\"order\" (reference) ON DELETE CASCADE", sql);
        Assert.Contains("WHERE deleted_at IS NULL", sql);
        Assert.Contains("GENERATED ALWAYS AS IDENTITY", sql);
        Assert.Contains("DEFAULT ('{}'::jsonb)", sql);
        Assert.Contains("DEFAULT 1", sql);
    }

    [Fact]
    public void GeneratedSql_CreatesTheModelsExtension_AndTheIndexThatNeedsIt()
    {
        var sql = Sql();

        Assert.Contains("CREATE EXTENSION IF NOT EXISTS pg_trgm", sql);
        Assert.Contains("USING gin (notes gin_trgm_ops)", sql);
    }
}

public class RejectedCredentialsDetectorTests
{
    private static readonly RejectedCredentialsDetector Detector = new();

    private static PostgresException Postgres(string sqlState) => new("refused", "FATAL", "FATAL", sqlState);

    [Theory]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.InvalidAuthorizationSpecification)]
    public void RefusedUserOrPassword_MeansTheSettingsAreStale_HoweverDeeplyItIsWrapped(string sqlState)
    {
        Assert.True(Detector.IndicatesStaleSettings(Postgres(sqlState)));
        Assert.True(Detector.IndicatesStaleSettings(
            new InvalidOperationException("outer", new DbUpdateException("save failed", Postgres(sqlState)))));
    }

    [Fact]
    public void AnyOtherFailure_DoesNot()
    {
        Assert.False(Detector.IndicatesStaleSettings(Postgres(PostgresErrorCodes.UniqueViolation)));
        Assert.False(Detector.IndicatesStaleSettings(Postgres(PostgresErrorCodes.TooManyConnections)));
        Assert.False(Detector.IndicatesStaleSettings(new TimeoutException()));
        Assert.False(Detector.IndicatesStaleSettings(new NpgsqlException("connection refused")));
    }

    [Fact]
    public void SharedConnection_RegistersTheDetectorOnce()
    {
        var services = new ServiceCollection();
        services.AddSharedNpgsqlConnection("Host=db.invalid");
        services.AddSharedNpgsqlConnection("Host=db.invalid");

        Assert.Single(services, d => d.ServiceType == typeof(IStaleSettingsDetector));
    }
}
