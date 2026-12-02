using Microsoft.EntityFrameworkCore.Migrations.Operations;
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
}
