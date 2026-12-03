using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

public sealed record DatabaseArgs(
    string Prefix,
    string DatabaseName,
    NetworkResult Network,
    string InstanceClass = "db.t4g.micro",
    int StorageGb = 20,
    bool MultiAz = false,
    bool Protect = true,
    int BackupRetentionDays = 7,
    int MaxPoolSize = 2);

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
            SkipFinalSnapshot = !args.Protect,
        };

        if (args.Protect)
            instanceArgs.FinalSnapshotIdentifier = $"{args.Prefix}-database-final";

        var instance = new Aws.Rds.Instance("database", instanceArgs, options);

        var connectionString = Output.Format(
            $"Host={instance.Address};Port={instance.Port};Database={args.DatabaseName};SSL Mode=Require;Maximum Pool Size={args.MaxPoolSize}");

        var masterSecretArn = instance.MasterUserSecrets.Apply(secrets => secrets[0].SecretArn!);

        return new DatabaseResult(instance, masterSecretArn, connectionString);
    }
}
