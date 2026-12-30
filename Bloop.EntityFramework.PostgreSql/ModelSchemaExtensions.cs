using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using System.Linq.Expressions;

namespace Bloop.EntityFramework.PostgreSql;

// Schema changes derived from the EF model, for use inside migrations. Every operation
// brings the database towards what the model declares and does nothing when the database
// is already there, so a migration behaves the same on a new database and on one that
// has been upgraded step by step. The SQL itself comes from EF's own generator, which
// keeps it in step with everything the model can express.
public static class ModelSchemaExtensions
{
    private const string DefaultSchema = "public";

    extension(DbContext context)
    {
        // Creates the PostgreSQL extensions the model declares (HasPostgresExtension) that
        // the database does not have yet. An index that names an operator class of an
        // extension, such as gin_trgm_ops, can only be created once this has run.
        public async Task EnsureExtensionsAsync(CancellationToken cancellationToken = default)
        {
            var declared = CreateOperations(context).OfType<AlterDatabaseOperation>()
                .SelectMany(operation => operation.GetPostgresExtensions())
                .ToList();
            if (declared.Count == 0)
                return;

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            var names = declared.Select(e => e.Name).ToList();
            var existing = await catalog.Extensions
                .Where(e => names.Contains(e.Name))
                .Select(e => e.Name)
                .ToListAsync(cancellationToken);

            var create = new AlterDatabaseOperation();
            foreach (var extension in declared.Where(e => !existing.Contains(e.Name)))
                create.GetOrAddPostgresExtension(extension.Schema, extension.Name, extension.Version);

            if (create.GetPostgresExtensions().Count > 0)
                await ExecuteAsync(context, [create], cancellationToken);
        }

        // Creates the tables of the given entity types that do not exist yet, with their
        // indexes and foreign keys. Listing the types, rather than creating everything in
        // the model, keeps a migration from changing meaning as entities are added later.
        // The model's extensions are created first, as a new table's indexes may need them.
        public async Task EnsureTablesAsync(Type[] entityClrTypes, CancellationToken cancellationToken = default)
        {
            var wanted = entityClrTypes.Select(type => TableOf(FindEntityType(context, type))).ToHashSet();

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            var schemas = wanted.Select(t => t.Schema).Distinct().ToList();
            var existing = (await catalog.Tables
                    .Where(t => schemas.Contains(t.Schema))
                    .Select(t => new { t.Schema, t.Name })
                    .ToListAsync(cancellationToken))
                .Select(t => (t.Schema, t.Name))
                .ToHashSet();

            var missing = wanted.Where(t => !existing.Contains(t)).ToHashSet();
            if (missing.Count == 0)
                return;

            var operations = CreateOperations(context)
                .Where(operation => operation switch
                {
                    EnsureSchemaOperation schema => missing.Any(t => t.Schema == schema.Name),
                    CreateTableOperation table => missing.Contains((table.Schema ?? DefaultSchema, table.Name)),
                    CreateIndexOperation index => missing.Contains((index.Schema ?? DefaultSchema, index.Table)),
                    AddForeignKeyOperation foreignKey =>
                        missing.Contains((foreignKey.Schema ?? DefaultSchema, foreignKey.Table)),
                    _ => false,
                })
                .ToList();

            await context.EnsureExtensionsAsync(cancellationToken);
            await ExecuteAsync(context, operations, cancellationToken);
        }

        // Adds the column a property maps to, if the table does not have it yet.
        public async Task EnsureColumnAsync<TEntity>(
            Expression<Func<TEntity, object?>> property, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var column = FindColumnOperation(context, property);

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            var schema = column.Schema ?? DefaultSchema;
            if (await catalog.Columns.AnyAsync(
                    c => c.Schema == schema && c.Table == column.Table && c.Name == column.Name, cancellationToken))
                return;

            // Existing rows need a value for a new required column.
            if (!column.IsNullable && column.DefaultValue == null && column.DefaultValueSql == null
                && column.ComputedColumnSql == null && !column.GetAnnotations().Any(a => a.Name.Contains("ValueGeneration")))
                column.DefaultValue = DefaultFor(column.ClrType);

            await ExecuteAsync(context, [column], cancellationToken);
        }

        // Brings an existing column's type, nullability and default in line with the model.
        public async Task AlterColumnAsync<TEntity>(
            Expression<Func<TEntity, object?>> property, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var column = FindColumnOperation(context, property);

            var alter = new AlterColumnOperation
            {
                Schema = column.Schema,
                Table = column.Table,
                Name = column.Name,
                ClrType = column.ClrType,
                ColumnType = column.ColumnType,
                IsNullable = column.IsNullable,
                MaxLength = column.MaxLength,
                Precision = column.Precision,
                Scale = column.Scale,
                IsUnicode = column.IsUnicode,
                IsFixedLength = column.IsFixedLength,
                DefaultValue = column.DefaultValue,
                DefaultValueSql = column.DefaultValueSql,
                Collation = column.Collation,
                // Described as the opposite of the target so that the generator always
                // states the type and nullability, whatever the column looks like now.
                OldColumn = new AddColumnOperation
                {
                    ClrType = column.ClrType,
                    ColumnType = "",
                    IsNullable = !column.IsNullable,
                },
            };
            alter.AddAnnotations(column.GetAnnotations());

            await ExecuteAsync(context, [alter], cancellationToken);
        }

        public async Task EnsureIndexAsync<TEntity>(string indexName, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var (schema, table) = TableOf(FindEntityType(context, typeof(TEntity)));

            var index = CreateOperations(context).OfType<CreateIndexOperation>().FirstOrDefault(i =>
                    i.Name == indexName && i.Table == table && (i.Schema ?? DefaultSchema) == schema)
                ?? throw new InvalidOperationException(
                    $"Index '{indexName}' is not defined on entity type '{typeof(TEntity).Name}'");

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            if (await catalog.Indexes.AnyAsync(i => i.Schema == schema && i.Name == indexName, cancellationToken))
                return;

            await ExecuteAsync(context, [index], cancellationToken);
        }

        // Adds a foreign key the model declares on a table that already exists, by its
        // constraint name. EnsureTablesAsync only creates the keys of the tables it creates.
        public async Task EnsureForeignKeyAsync<TEntity>(string constraintName, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var (schema, table) = TableOf(FindEntityType(context, typeof(TEntity)));

            var foreignKey = ForeignKeys(CreateOperations(context)).FirstOrDefault(f =>
                    f.Name == constraintName && f.Table == table && (f.Schema ?? DefaultSchema) == schema)
                ?? throw new InvalidOperationException(
                    $"Foreign key '{constraintName}' is not defined on entity type '{typeof(TEntity).Name}'");

            if (await context.ConstraintExistsAsync(schema, table, constraintName, cancellationToken))
                return;

            await ExecuteAsync(context, [foreignKey], cancellationToken);
        }

        // Adds the model's primary key to a table that has none. A table already keyed on
        // the same columns is left alone whatever its key is called, as an older database
        // may carry PostgreSQL's default name; a key on other columns is an error.
        public async Task EnsurePrimaryKeyAsync<TEntity>(CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var (schema, table) = TableOf(FindEntityType(context, typeof(TEntity)));

            var primaryKey = FindTableOperation(context, schema, table).PrimaryKey
                ?? throw new InvalidOperationException($"Entity type '{typeof(TEntity).Name}' has no primary key");

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            var existing = await catalog.Constraints
                .Where(c => c.Schema == schema && c.Table == table && c.Type == CatalogConstraint.PrimaryKey)
                .Select(c => c.Name)
                .FirstOrDefaultAsync(cancellationToken);

            if (existing == null)
            {
                await ExecuteAsync(context, [primaryKey], cancellationToken);
                return;
            }

            var columns = await catalog.KeyColumns
                .Where(k => k.Schema == schema && k.Table == table && k.Constraint == existing)
                .OrderBy(k => k.Position)
                .Select(k => k.Column)
                .ToListAsync(cancellationToken);

            if (!columns.ToHashSet().SetEquals(primaryKey.Columns))
                throw new InvalidOperationException(
                    $"Table '{schema}.{table}' already has primary key '{existing}' on ({string.Join(", ", columns)}), " +
                    $"but the model keys it on ({string.Join(", ", primaryKey.Columns)})");
        }

        // Removes a column that the model no longer maps, by its database name.
        public async Task DropColumnIfExistsAsync<TEntity>(string columnName, CancellationToken cancellationToken = default)
            where TEntity : class
        {
            var (schema, table) = TableOf(FindEntityType(context, typeof(TEntity)));

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            if (!await catalog.Columns.AnyAsync(
                    c => c.Schema == schema && c.Table == table && c.Name == columnName, cancellationToken))
                return;

            await ExecuteAsync(
                context, [new DropColumnOperation { Schema = schema, Table = table, Name = columnName }], cancellationToken);
        }

        // Removes a table the model no longer maps. Nothing is cascaded: a table that still
        // refers to it must be dropped first, or the drop fails.
        public async Task DropTableIfExistsAsync(string schema, string table, CancellationToken cancellationToken = default)
        {
            if (!await context.TableExistsAsync(schema, table, cancellationToken))
                return;

            await ExecuteAsync(context, [new DropTableOperation { Schema = schema, Name = table }], cancellationToken);
        }

        // What the model declares in a schema that the database does not have: tables,
        // columns, indexes and foreign keys, each by name. Empty when nothing is missing.
        public async Task<IReadOnlyList<string>> FindMissingAsync(string schema, CancellationToken cancellationToken = default)
        {
            var operations = CreateOperations(context);
            var tables = operations.OfType<CreateTableOperation>()
                .Where(t => (t.Schema ?? DefaultSchema) == schema)
                .ToList();
            if (tables.Count == 0)
                return [];

            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            var columns = (await catalog.Columns
                    .Where(c => c.Schema == schema)
                    .Select(c => new { c.Table, c.Name })
                    .ToListAsync(cancellationToken))
                .ToLookup(c => c.Table, c => c.Name);
            var indexes = (await catalog.Indexes
                    .Where(i => i.Schema == schema)
                    .Select(i => i.Name)
                    .ToListAsync(cancellationToken))
                .ToHashSet();
            var foreignKeys = (await catalog.Constraints
                    .Where(c => c.Schema == schema && c.Type == CatalogConstraint.ForeignKey)
                    .Select(c => new { c.Table, c.Name })
                    .ToListAsync(cancellationToken))
                .Select(c => (c.Table, c.Name))
                .ToHashSet();

            var missing = new List<string>();
            var present = new HashSet<string>();

            foreach (var table in tables)
            {
                // A table always has columns, so one without any is not there.
                if (!columns.Contains(table.Name))
                {
                    missing.Add($"table {schema}.{table.Name}");
                    continue;
                }

                present.Add(table.Name);
                var existing = columns[table.Name].ToHashSet();
                missing.AddRange(table.Columns
                    .Where(c => !existing.Contains(c.Name))
                    .Select(c => $"column {schema}.{table.Name}.{c.Name}"));
            }

            missing.AddRange(operations.OfType<CreateIndexOperation>()
                .Where(i => (i.Schema ?? DefaultSchema) == schema && present.Contains(i.Table) && !indexes.Contains(i.Name))
                .Select(i => $"index {i.Name} on {schema}.{i.Table}"));

            missing.AddRange(ForeignKeys(operations)
                .Where(f => (f.Schema ?? DefaultSchema) == schema && present.Contains(f.Table)
                    && !foreignKeys.Contains((f.Table, f.Name)))
                .Select(f => $"foreign key {f.Name} on {schema}.{f.Table}"));

            return missing;
        }

        public async Task<bool> TableExistsAsync(string schema, string table, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Tables.AnyAsync(t => t.Schema == schema && t.Name == table, cancellationToken);
        }

        public async Task<bool> ColumnExistsAsync(
            string schema, string table, string column, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Columns.AnyAsync(
                c => c.Schema == schema && c.Table == table && c.Name == column, cancellationToken);
        }

        public async Task<bool> IndexExistsAsync(string schema, string indexName, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Indexes.AnyAsync(i => i.Schema == schema && i.Name == indexName, cancellationToken);
        }

        public async Task<bool> ExtensionExistsAsync(string name, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Extensions.AnyAsync(e => e.Name == name, cancellationToken);
        }

        public async Task<bool> ConstraintExistsAsync(
            string schema, string table, string constraintName, CancellationToken cancellationToken = default)
        {
            await using var catalog = await PgCatalog.ForAsync(context, cancellationToken);
            return await catalog.Constraints.AnyAsync(
                c => c.Schema == schema && c.Table == table && c.Name == constraintName, cancellationToken);
        }
    }

    // What it takes to build the whole model on an empty database, in dependency order.
    // Tables the model marks as excluded from migrations are left out by EF.
    internal static IReadOnlyList<MigrationOperation> CreateOperations(DbContext context) =>
        context.GetService<IMigrationsModelDiffer>()
            .GetDifferences(null, context.GetService<IDesignTimeModel>().Model.GetRelationalModel());

    // EF puts a table's keys inside its create operation, and states them apart only
    // where tables refer to each other in a ring.
    private static IEnumerable<AddForeignKeyOperation> ForeignKeys(IReadOnlyList<MigrationOperation> operations) =>
        operations.OfType<CreateTableOperation>().SelectMany(t => t.ForeignKeys)
            .Concat(operations.OfType<AddForeignKeyOperation>());

    internal static IReadOnlyList<string> GenerateSql(DbContext context, IReadOnlyList<MigrationOperation> operations) =>
        context.GetService<IMigrationsSqlGenerator>()
            .Generate(operations, context.GetService<IDesignTimeModel>().Model)
            .Select(command => command.CommandText)
            .ToList();

    internal static async Task ExecuteAsync(
        DbContext context, IReadOnlyList<MigrationOperation> operations, CancellationToken cancellationToken)
    {
        if (operations.Count == 0)
            return;

        var commands = context.GetService<IMigrationsSqlGenerator>()
            .Generate(operations, context.GetService<IDesignTimeModel>().Model);
        var connection = context.GetService<IRelationalConnection>();

        foreach (var command in commands)
            await command.ExecuteNonQueryAsync(connection, cancellationToken: cancellationToken);
    }

    private static IEntityType FindEntityType(DbContext context, Type clrType)
    {
        var entityType = context.GetService<IDesignTimeModel>().Model.FindEntityType(clrType)
            ?? throw new InvalidOperationException($"Entity type '{clrType.Name}' is not part of the model");

        if (entityType.GetTableName() == null || entityType.IsTableExcludedFromMigrations())
            throw new InvalidOperationException(
                $"Entity type '{clrType.Name}' has no table of its own here; it is excluded from migrations or not mapped to one");

        return entityType;
    }

    private static (string Schema, string Name) TableOf(IEntityType entityType) =>
        (entityType.GetSchema() ?? DefaultSchema, entityType.GetTableName()!);

    private static CreateTableOperation FindTableOperation(DbContext context, string schema, string table) =>
        CreateOperations(context).OfType<CreateTableOperation>()
            .First(t => t.Name == table && (t.Schema ?? DefaultSchema) == schema);

    private static AddColumnOperation FindColumnOperation<TEntity>(
        DbContext context, Expression<Func<TEntity, object?>> property)
    {
        var entityType = FindEntityType(context, typeof(TEntity));
        var (schema, table) = TableOf(entityType);

        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert
            ? convert.Operand
            : property.Body;

        if (body is not MemberExpression member)
            throw new ArgumentException("Expression must select a single property", nameof(property));

        var columnName = entityType.FindProperty(member.Member.Name)
                ?.GetColumnName(StoreObjectIdentifier.Table(entityType.GetTableName()!, entityType.GetSchema()))
            ?? throw new InvalidOperationException(
                $"Property '{member.Member.Name}' is not mapped to a column on '{typeof(TEntity).Name}'");

        return FindTableOperation(context, schema, table).Columns.First(c => c.Name == columnName);
    }

    private static object? DefaultFor(Type clrType)
    {
        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;

        if (type == typeof(string))
            return "";

        if (type == typeof(byte[]))
            return Array.Empty<byte>();

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
