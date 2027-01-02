using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Bloop.EntityFramework.PostgreSql.Tests;

public class DatabaseRoleSqlTests
{
    [Fact]
    public void LoginRole_IsCreatedOrAltered_WithItsPasswordAsAVerifier()
    {
        var created = DatabaseRoleExtensions.GenerateSql([new LoginRoleOperation { Name = "app", Verifier = "SCRAM-SHA-256$v" }]);
        var altered = DatabaseRoleExtensions.GenerateSql(
            [new LoginRoleOperation { Name = "app", Verifier = "SCRAM-SHA-256$v", Exists = true }]);

        Assert.Equal("CREATE ROLE app LOGIN PASSWORD 'SCRAM-SHA-256$v';", created.Single().Trim());
        Assert.Equal("ALTER ROLE app LOGIN PASSWORD 'SCRAM-SHA-256$v';", altered.Single().Trim());
    }

    [Fact]
    public void Names_AreQuotedWhereTheyNeedToBe()
    {
        var sql = DatabaseRoleExtensions.GenerateSql(
        [
            new LoginRoleOperation { Name = "app\"; DROP ROLE postgres; --", Verifier = "it's" },
            new GrantDataAccessOperation { Role = "App User", Schema = "user" },
        ]);

        Assert.StartsWith("CREATE ROLE \"app\"\"; DROP ROLE postgres; --\" LOGIN", sql[0]);
        Assert.Contains("PASSWORD 'it''s'", sql[0]);
        Assert.Contains("ON SCHEMA \"user\" TO \"App User\"", sql[1]);
    }

    [Fact]
    public void DataAccess_IsRowsAndSequences_AndNothingThatChangesTheSchema()
    {
        var sql = DatabaseRoleExtensions.GenerateSql([new GrantDataAccessOperation { Role = "app", Schema = "shop" }])
            .Select(s => s.Trim())
            .ToList();

        Assert.Equal(
        [
            "GRANT USAGE ON SCHEMA shop TO app;",
            "GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA shop TO app;",
            "GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA shop TO app;",
        ], sql);
    }

    [Fact]
    public void ReadOnlyTables_LoseTheirChangesAfterTheGrant()
    {
        var sql = DatabaseRoleExtensions.GenerateSql(
            [new GrantDataAccessOperation { Role = "app", Schema = "shop", ReadOnly = ["_schema_migrations"] }])
            .Select(s => s.Trim())
            .ToList();

        Assert.Equal(4, sql.Count);
        Assert.Equal("REVOKE INSERT, UPDATE, DELETE ON TABLE shop._schema_migrations FROM app;", sql[^1]);
    }

    // The example of RFC 7677, section 3, which gives the salt and both keys.
    [Fact]
    public void Verifier_MatchesThePublishedExample()
    {
        var verifier = ScramVerifier.Create("pencil", Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="));

        Assert.Equal(
            "SCRAM-SHA-256$4096:W22ZaJ0SNY7soEsUEjb6gQ==$WG5d8oPm3OtcPnkdi4Uo7BkeZkBFzpcXkuLmtbsT4qY=:wfPLwcE6nTWhTAmQ7tl2KeoiWGPlZqQxSrmfPwDl2dU=",
            verifier);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pass\u00e9")]
    [InlineData("line\nbreak")]
    public void Verifier_RefusesWhatTheServerWouldPrepareDifferently(string password) =>
        Assert.Throws<ArgumentException>(() => ScramVerifier.Create(password));
}

public class DatabaseRoleTests : PostgresTestBase
{
    private readonly string _role = $"bloop_test_{Guid.NewGuid():N}";

    private const string Password = "first-Password 1";

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();

        await using var context = Context();
        await MigrateAsync(context, CreateTables);
    }

    private ShopDbContext ContextAs(string password) =>
        new(new DbContextOptionsBuilder<ShopDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(Database.ConnectionString)
            {
                Username = _role,
                Password = password,
                Pooling = false,
            }.ConnectionString)
            .Options);

    private async Task WithRoleAsync(Func<ShopDbContext, Task> test)
    {
        await using var context = Context();

        try
        {
            await context.EnsureLoginRoleAsync(_role, Password, TestContext.Current.CancellationToken);
            await context.GrantDataAccessAsync(_role, ["shop", "core"], TestContext.Current.CancellationToken);
            await test(context);
        }
        finally
        {
            await context.DropLoginRoleAsync(_role, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public Task Role_ReadsAndChangesRows() => WithRoleAsync(async _ =>
    {
        await using var app = ContextAs(Password);

        app.Orders.Add(new Order { Id = Guid.NewGuid(), OwnerId = Owner, Reference = "A-1", Lines = [new OrderLine { Sku = "one" }] });
        await app.SaveChangesAsync(TestContext.Current.CancellationToken);

        var order = await app.Orders.Include(o => o.Lines).SingleAsync(TestContext.Current.CancellationToken);
        order.Notes = "changed";
        await app.SaveChangesAsync(TestContext.Current.CancellationToken);

        app.Orders.Remove(order);
        await app.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await app.Orders.ToListAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task Role_CannotChangeTheSchema() => WithRoleAsync(async _ =>
    {
        await using var app = ContextAs(Password);
        var created = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var connection = new NpgsqlConnection(app.Database.GetConnectionString());
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("CREATE TABLE shop.extra (id int)", connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        });

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, created.SqlState);

        var dropped = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var connection = new NpgsqlConnection(app.Database.GetConnectionString());
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("DROP TABLE shop.order_line", connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        });

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, dropped.SqlState);
    });

    [Theory]
    [InlineData("DELETE FROM shop._schema_migrations")]
    [InlineData("UPDATE shop._schema_migrations SET applied_at = now()")]
    public Task Role_ReadsTheRecordOfSchemaSteps_AndCannotChangeIt(string statement) => WithRoleAsync(async context =>
    {
        await context.GrantDataAccessAsync(_role, ["shop"], TestContext.Current.CancellationToken);

        await using var app = ContextAs(Password);
        Assert.Equal(0, await MigrateAsync(app, CreateTables));

        var refused = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var connection = new NpgsqlConnection(app.Database.GetConnectionString());
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        });

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    });

    [Fact]
    public Task EnsuringAgain_ChangesThePassword() => WithRoleAsync(async context =>
    {
        const string second = "second-Password 2";
        await context.EnsureLoginRoleAsync(_role, second, TestContext.Current.CancellationToken);

        await using var withOld = ContextAs(Password);
        var refused = await Assert.ThrowsAsync<PostgresException>(
            () => withOld.Orders.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.InvalidPassword, refused.SqlState);
        Assert.True(new RejectedCredentialsDetector().IndicatesStaleSettings(refused));

        await using var withNew = ContextAs(second);
        Assert.Equal(0, await withNew.Orders.CountAsync(TestContext.Current.CancellationToken));
    });

    [Fact]
    public Task TableMadeLater_IsReachedOnceAccessIsGrantedAgain() => WithRoleAsync(async context =>
    {
        await using (var setup = new NpgsqlConnection(Database.ConnectionString))
        {
            await setup.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("CREATE TABLE shop.later (id int)", setup);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        async Task<object?> CountAsync()
        {
            await using var connection = new NpgsqlConnection(ContextAs(Password).Database.GetConnectionString());
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM shop.later", connection);
            return await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        }

        var refused = await Assert.ThrowsAsync<PostgresException>(CountAsync);
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);

        await context.GrantDataAccessAsync(_role, ["shop"], TestContext.Current.CancellationToken);

        Assert.Equal(0L, await CountAsync());
    });

    [Fact]
    public async Task Drop_RemovesTheRole_AndIsQuietWhenThereIsNone()
    {
        await using var context = Context();

        await context.EnsureLoginRoleAsync(_role, Password, TestContext.Current.CancellationToken);
        await context.GrantDataAccessAsync(_role, ["shop"], TestContext.Current.CancellationToken);
        Assert.True(await context.RoleExistsAsync(_role, TestContext.Current.CancellationToken));

        await context.DropLoginRoleAsync(_role, TestContext.Current.CancellationToken);
        await context.DropLoginRoleAsync(_role, TestContext.Current.CancellationToken);

        Assert.False(await context.RoleExistsAsync(_role, TestContext.Current.CancellationToken));
    }
}
