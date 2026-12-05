using Pulumi;
using Aws = Pulumi.Aws;
using Random = Pulumi.Random;

namespace Bloop.AWS.Deploy;

// Protect makes AWS refuse to delete the instance. SkipFinalSnapshot decides what is left
// once it is deleted: nothing, or a snapshot of the data as it was. They are separate so
// that lifting the protection to retire a database does not also throw its data away.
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
    bool SkipFinalSnapshot = false);

// ConnectionString carries no user or password. Those live in the secret RDS manages,
// which the functions read at start-up.
public sealed record DatabaseResult(
    Aws.Rds.Instance Instance,
    Output<string> MasterSecretArn,
    Output<string> ConnectionString);

// A private, encrypted PostgreSQL instance whose master password RDS generates, stores
// in Secrets Manager and rotates.
public static class Database
{
    public const string MasterUser = "postgres";

    public static DatabaseResult Create(DatabaseArgs args, CustomResourceOptions? options = null)
    {
        var subnetGroup = new Aws.Rds.SubnetGroup("database-subnets", new Aws.Rds.SubnetGroupArgs
        {
            Name = $"{args.Prefix}-database",
            SubnetIds = args.Network.PrivateSubnets.Select(subnet => subnet.Id).ToList(),
        }, options);

        var instanceArgs = new Aws.Rds.InstanceArgs
        {
            Identifier = $"{args.Prefix}-database",
            Engine = "postgres",
            EngineVersion = "16",
            AutoMinorVersionUpgrade = true,
            InstanceClass = args.InstanceClass,
            AllocatedStorage = args.StorageGb,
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
        };

        if (!args.SkipFinalSnapshot)
        {
            // A snapshot name can be used once, so a stack that is put back up after
            // being torn down must not ask for the name its predecessor used.
            var incarnation = new Random.RandomId(
                "database-final-snapshot", new Random.RandomIdArgs { ByteLength = 4 }, options);

            instanceArgs.FinalSnapshotIdentifier = Output.Format($"{args.Prefix}-database-final-{incarnation.Hex}");
        }

        var instance = new Aws.Rds.Instance("database", instanceArgs, options);

        var connectionString = Output.Format(
            $"Host={instance.Address};Port={instance.Port};Database={args.DatabaseName};SSL Mode=Require;Maximum Pool Size={args.MaxPoolSize}");

        var masterSecretArn = instance.MasterUserSecrets.Apply(secrets => secrets[0].SecretArn!);

        return new DatabaseResult(instance, masterSecretArn, connectionString);
    }
}
