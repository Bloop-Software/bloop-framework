using System.Globalization;
using System.Text.Json;
using Pulumi;
using Aws = Pulumi.Aws;
using Random = Pulumi.Random;

namespace Bloop.AWS.Deploy;

// Protect makes AWS refuse to delete the instance. SkipFinalSnapshot decides what is left
// once it is deleted: nothing, or a snapshot of the data as it was. They are separate so
// that lifting the protection to retire a database does not also throw its data away.
// Storage starts at StorageGb and RDS adds to it as it fills, up to MaxStorageGb, so that a
// full disk does not stop every write. LogConnections records each login in the
// database's log, which needs a restart of an instance that is already running.
// ReadReplica adds a second instance that follows the first, for reads that can do with
// data a moment old. With AlarmTopicArn, the topic is told when less than
// LowStorageAlarmGb is free. AppUser names a sign-in for the code that serves requests,
// apart from the master user: its password is generated here and kept in a secret of its
// own, and whatever migrates the schema creates the user from that secret. A new
// AppUserPasswordVersion replaces the password. SecretRecoveryDays is how long that
// secret can be restored after it is deleted; nothing, where its name must be free at once.
public sealed record DatabaseArgs(
    string Prefix,
    string DatabaseName,
    NetworkResult Network,
    string InstanceClass = "db.t4g.micro",
    int StorageGb = 20,
    bool MultiAz = false,
    bool Protect = true,
    int BackupRetentionDays = 7,
    int MaxPoolSize = 2,
    bool SkipFinalSnapshot = false,
    int MaxStorageGb = 100,
    int LogRetentionDays = 90,
    bool LogConnections = false,
    bool ReadReplica = false,
    Input<string>? AlarmTopicArn = null,
    int LowStorageAlarmGb = 5,
    string? AppUser = null,
    int AppUserPasswordVersion = 1,
    int SecretRecoveryDays = 30);

// ConnectionString carries no user or password. Those live in a secret, which a function
// reads at start-up: the one RDS manages for the master user, or AppUserSecretArn, which
// holds the same two fields for the user named in the arguments and is null without one.
public sealed record DatabaseResult(
    Aws.Rds.Instance Instance,
    Output<string> MasterSecretArn,
    Output<string> ConnectionString,
    Aws.Rds.Instance? Replica = null,
    Output<string>? AppUserSecretArn = null);

// A private, encrypted PostgreSQL instance whose master password RDS generates, stores
// in Secrets Manager and rotates.
public static class Database
{
    public const string MasterUser = "postgres";

    private const string EngineVersion = "16";

    private const string LogType = "postgresql";

    public static DatabaseResult Create(DatabaseArgs args, CustomResourceOptions? options = null)
    {
        if (args.MaxStorageGb <= args.StorageGb)
            throw new ArgumentException(
                $"The most storage the database may grow to must be above the {args.StorageGb} GB it starts with, not {args.MaxStorageGb}",
                nameof(args));

        var identifier = $"{args.Prefix}-database";

        // RDS would create this group itself, and keep what is in it for ever.
        var logs = new Aws.CloudWatch.LogGroup("database-logs", new Aws.CloudWatch.LogGroupArgs
        {
            Name = $"/aws/rds/instance/{identifier}/{LogType}",
            RetentionInDays = args.LogRetentionDays,
        }, options);

        var parameters = args.LogConnections
            ? new Aws.Rds.ParameterGroup("database-parameters", new Aws.Rds.ParameterGroupArgs
            {
                Name = identifier,
                Family = $"postgres{EngineVersion}",
                Description = "Records each login to the database",
                Parameters =
                {
                    new Aws.Rds.Inputs.ParameterGroupParameterArgs { Name = "log_connections", Value = "1" },
                    new Aws.Rds.Inputs.ParameterGroupParameterArgs { Name = "log_disconnections", Value = "1" },
                },
            }, options)
            : null;

        var subnetGroup = new Aws.Rds.SubnetGroup("database-subnets", new Aws.Rds.SubnetGroupArgs
        {
            Name = $"{args.Prefix}-database",
            SubnetIds = args.Network.PrivateSubnets.Select(subnet => subnet.Id).ToList(),
        }, options);

        var instanceArgs = new Aws.Rds.InstanceArgs
        {
            Identifier = identifier,
            Engine = "postgres",
            EngineVersion = EngineVersion,
            AutoMinorVersionUpgrade = true,
            InstanceClass = args.InstanceClass,
            AllocatedStorage = args.StorageGb,
            MaxAllocatedStorage = args.MaxStorageGb,
            StorageType = "gp3",
            StorageEncrypted = true,
            DbName = args.DatabaseName,
            Username = MasterUser,
            ManageMasterUserPassword = true,
            DbSubnetGroupName = subnetGroup.Name,
            VpcSecurityGroupIds = { args.Network.DatabaseSecurityGroup.Id },
            PubliclyAccessible = false,
            MultiAz = args.MultiAz,
            BackupRetentionPeriod = args.BackupRetentionDays,
            CopyTagsToSnapshot = true,
            DeletionProtection = args.Protect,
            SkipFinalSnapshot = args.SkipFinalSnapshot,
            EnabledCloudwatchLogsExports = { LogType },
        };

        if (parameters != null)
            instanceArgs.ParameterGroupName = parameters.Name;

        if (!args.SkipFinalSnapshot)
        {
            // A snapshot name can be used once, so a stack that is put back up after
            // being torn down must not ask for the name its predecessor used.
            var incarnation = new Random.RandomId(
                "database-final-snapshot", new Random.RandomIdArgs { ByteLength = 4 }, options);

            instanceArgs.FinalSnapshotIdentifier = Output.Format($"{args.Prefix}-database-final-{incarnation.Hex}");
        }

        var instance = new Aws.Rds.Instance("database", instanceArgs, Dependencies.After(options, logs));

        var connectionString = Output.Format(
            $"Host={instance.Address};Port={instance.Port};Database={args.DatabaseName};SSL Mode=Require;Maximum Pool Size={args.MaxPoolSize}");

        var masterSecretArn = instance.MasterUserSecrets.Apply(secrets => secrets[0].SecretArn!);

        if (args.AlarmTopicArn != null)
        {
            Alerts.Alarm(args.Prefix, args.AlarmTopicArn, new AlarmArgs(
                "database-storage",
                $"The database has less than {args.LowStorageAlarmGb} GB free. It grows by itself up to {args.MaxStorageGb} GB, and every write fails once it is full.",
                "AWS/RDS",
                "FreeStorageSpace",
                "LessThanThreshold",
                args.LowStorageAlarmGb * 1024d * 1024 * 1024,
                new Dictionary<string, Input<string>> { ["DBInstanceIdentifier"] = instance.Identifier },
                Statistic: "Minimum"), options);
        }

        return new DatabaseResult(
            instance,
            masterSecretArn,
            connectionString,
            args.ReadReplica ? CreateReplica(args, instance, parameters, options) : null,
            args.AppUser is { Length: > 0 } appUser ? CreateAppUserSecret(args, appUser, options) : null);
    }

    // Letters and digits only: the server reads them as they are, whatever it does to
    // prepare a password, and 40 of them are beyond guessing.
    private static Output<string> CreateAppUserSecret(DatabaseArgs args, string appUser, CustomResourceOptions? options)
    {
        if (appUser == MasterUser)
            throw new ArgumentException($"The user for the code that serves requests cannot be the master user, '{MasterUser}'", nameof(args));

        var password = new Random.RandomPassword("database-user-password", new Random.RandomPasswordArgs
        {
            Length = 40,
            Special = false,
            Keepers = { ["version"] = args.AppUserPasswordVersion.ToString(CultureInfo.InvariantCulture) },
        }, options);

        var secret = new Aws.SecretsManager.Secret("database-user-secret", new Aws.SecretsManager.SecretArgs
        {
            Name = $"{args.Prefix}/database-user",
            Description = "The database sign-in of the code that serves requests. Generated by the stack; do not edit.",
            RecoveryWindowInDays = args.SecretRecoveryDays,
        }, options);

        var value = new Aws.SecretsManager.SecretVersion("database-user-secret-value", new Aws.SecretsManager.SecretVersionArgs
        {
            SecretId = secret.Id,
            SecretString = password.Result.Apply(result => JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["username"] = appUser,
                ["password"] = result,
            })),
        }, options);

        // The version gives the secret's own address, and only once the password is in it.
        return value.SecretArn;
    }

    // The replica is a copy: it shares the first instance's credentials and subnets, and
    // nothing is lost when it is deleted, so it is neither protected nor snapshotted.
    private static Aws.Rds.Instance CreateReplica(
        DatabaseArgs args, Aws.Rds.Instance source, Aws.Rds.ParameterGroup? parameters, CustomResourceOptions? options)
    {
        var replicaArgs = new Aws.Rds.InstanceArgs
        {
            Identifier = $"{args.Prefix}-database-replica",
            ReplicateSourceDb = source.Identifier,
            InstanceClass = args.InstanceClass,
            MaxAllocatedStorage = args.MaxStorageGb,
            AutoMinorVersionUpgrade = true,
            VpcSecurityGroupIds = { args.Network.DatabaseSecurityGroup.Id },
            PubliclyAccessible = false,
            SkipFinalSnapshot = true,
        };

        if (parameters != null)
            replicaArgs.ParameterGroupName = parameters.Name;

        return new Aws.Rds.Instance("database-replica", replicaArgs, options);
    }
}
