using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Bloop.EntityFramework.PostgreSql;

// A sign-in for the code that serves requests: it reads and changes rows, and can neither
// change the schema nor manage the server. Whoever migrates the schema keeps it in step,
// signed in as a user that may create roles.
public static class DatabaseRoleExtensions
{
    extension(DbContext context)
    {
        // Creates the sign-in, or gives the one that exists this password. The server is
        // sent what it would have stored for the password, not the password, so neither
        // its log nor a failed statement can show it.
        public async Task EnsureLoginRoleAsync(string name, string password, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            var verifier = ScramVerifier.Create(password);

            await using var admin = await RoleAdmin.ForAsync(context, cancellationToken);
            await ModelSchemaExtensions.ExecuteAsync(
                admin,
                [new LoginRoleOperation { Name = name, Verifier = verifier, Exists = await context.RoleExistsAsync(name, cancellationToken) }],
                cancellationToken);
        }

        // Rows in every table the schemas hold now. The record of which schema steps have
        // run can only be read: whoever could change it could make every step run again.
        // Tables made later are not covered until this runs again, so it belongs after
        // each migration.
        public async Task GrantDataAccessAsync(
            string role, IEnumerable<string> schemas, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(role);

            var grants = new List<MigrationOperation>();
            foreach (var schema in schemas.Distinct(StringComparer.Ordinal))
            {
                grants.Add(new GrantDataAccessOperation
                {
                    Role = role,
                    Schema = schema,
                    ReadOnly = await context.TableExistsAsync(schema, MigrationRunner.HistoryTable, cancellationToken)
                        ? [MigrationRunner.HistoryTable]
                        : [],
                });
            }

            await using var admin = await RoleAdmin.ForAsync(context, cancellationToken);
            await ModelSchemaExtensions.ExecuteAsync(admin, grants, cancellationToken);
        }

        // Takes back everything the role was granted in this database, then removes it.
        public async Task DropLoginRoleAsync(string name, CancellationToken cancellationToken = default)
        {
            if (!await context.RoleExistsAsync(name, cancellationToken))
                return;

            await using var admin = await RoleAdmin.ForAsync(context, cancellationToken);
            await ModelSchemaExtensions.ExecuteAsync(admin, [new DropLoginRoleOperation { Name = name }], cancellationToken);
        }

        public async Task<bool> RoleExistsAsync(string name, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Roles.AnyAsync(r => r.Name == name, cancellationToken);
        }
    }

    internal static IReadOnlyList<string> GenerateSql(IReadOnlyList<MigrationOperation> operations)
    {
        using var admin = RoleAdmin.Offline();
        return ModelSchemaExtensions.GenerateSql(admin, operations);
    }
}

internal sealed class LoginRoleOperation : MigrationOperation
{
    public required string Name { get; init; }

    public required string Verifier { get; init; }

    public bool Exists { get; init; }
}

internal sealed class GrantDataAccessOperation : MigrationOperation
{
    public required string Role { get; init; }

    public required string Schema { get; init; }

    public IReadOnlyList<string> ReadOnly { get; init; } = [];
}

internal sealed class DropLoginRoleOperation : MigrationOperation
{
    public required string Name { get; init; }
}

// EF has no operations for roles and privileges, so these are stated here, the one place
// their SQL is written, with names and values quoted by the provider.
internal sealed class RoleSqlGenerator(MigrationsSqlGeneratorDependencies dependencies) : MigrationsSqlGenerator(dependencies)
{
    protected override void Generate(MigrationOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var sql = Dependencies.SqlGenerationHelper;

        switch (operation)
        {
            // A new role starts with no rights over the server. They are not restated:
            // a user who is not a superuser is refused when it names them.
            case LoginRoleOperation login:
                var verifier = Dependencies.TypeMappingSource.GetMapping(typeof(string)).GenerateSqlLiteral(login.Verifier);
                builder
                    .Append(login.Exists ? "ALTER ROLE " : "CREATE ROLE ")
                    .Append(sql.DelimitIdentifier(login.Name))
                    .Append(" LOGIN PASSWORD ")
                    .Append(verifier)
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                break;

            case GrantDataAccessOperation grant:
                var schema = sql.DelimitIdentifier(grant.Schema);
                var role = sql.DelimitIdentifier(grant.Role);
                builder
                    .Append($"GRANT USAGE ON SCHEMA {schema} TO {role}")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                builder
                    .Append($"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA {schema} TO {role}")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                builder
                    .Append($"GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA {schema} TO {role}")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                foreach (var table in grant.ReadOnly)
                {
                    builder
                        .Append($"REVOKE INSERT, UPDATE, DELETE ON TABLE {sql.DelimitIdentifier(table, grant.Schema)} FROM {role}")
                        .AppendLine(sql.StatementTerminator)
                        .EndCommand();
                }

                break;

            // Only a member of a role may take back what it was granted, and whoever
            // created the role is not one until it says so.
            case DropLoginRoleOperation drop:
                builder
                    .Append($"GRANT {sql.DelimitIdentifier(drop.Name)} TO CURRENT_USER")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                builder
                    .Append($"DROP OWNED BY {sql.DelimitIdentifier(drop.Name)}")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                builder
                    .Append($"DROP ROLE {sql.DelimitIdentifier(drop.Name)}")
                    .AppendLine(sql.StatementTerminator)
                    .EndCommand();
                break;

            default:
                base.Generate(operation, model, builder);
                break;
        }
    }
}

// Runs the role operations on the caller's connection and inside the caller's
// transaction. It has no logger, so what it sends is not written anywhere.
internal sealed class RoleAdmin : DbContext
{
    private RoleAdmin(DbContextOptions<RoleAdmin> options) : base(options)
    {
    }

    public static async Task<RoleAdmin> ForAsync(DbContext context, CancellationToken cancellationToken)
    {
        var admin = new RoleAdmin(new DbContextOptionsBuilder<RoleAdmin>()
            .UseNpgsql(context.Database.GetDbConnection())
            .ReplaceService<IMigrationsSqlGenerator, RoleSqlGenerator>()
            .Options);

        var transaction = context.Database.CurrentTransaction;
        if (transaction != null)
            await admin.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);

        return admin;
    }

    public static RoleAdmin Offline() =>
        new(new DbContextOptionsBuilder<RoleAdmin>()
            .UseNpgsql("Host=unused")
            .ReplaceService<IMigrationsSqlGenerator, RoleSqlGenerator>()
            .Options);
}

// What PostgreSQL stores for a password under SCRAM-SHA-256 (RFC 5803), which it accepts
// in place of the password when a role is created or altered.
internal static class ScramVerifier
{
    private const int Iterations = 4096;

    private const int SaltBytes = 16;

    public static string Create(string password) => Create(password, RandomNumberGenerator.GetBytes(SaltBytes));

    // The server prepares a password (SASLprep) before hashing what is typed at sign-in.
    // Printable ASCII is left as it is by that step, so only that is accepted here.
    public static string Create(string password, byte[] salt)
    {
        if (string.IsNullOrEmpty(password) || password.Any(c => c is < ' ' or > '~'))
            throw new ArgumentException("The password must be printable ASCII characters, at least one", nameof(password));

        var salted = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.ASCII.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, SHA256.HashSizeInBytes);
        var storedKey = SHA256.HashData(HMACSHA256.HashData(salted, "Client Key"u8));
        var serverKey = HMACSHA256.HashData(salted, "Server Key"u8);

        return $"SCRAM-SHA-256${Iterations}:{Convert.ToBase64String(salt)}${Convert.ToBase64String(storedKey)}:{Convert.ToBase64String(serverKey)}";
    }
}
