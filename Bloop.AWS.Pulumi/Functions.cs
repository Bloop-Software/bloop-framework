using Pulumi;
using System.Text.Json;
using Aws = Pulumi.Aws;
using Command = Pulumi.Command;

namespace Bloop.AWS.Deploy;

// One function. Handler is "Assembly::Namespace.Type::Method". An API function lists the
// route keys its handler answers; the handler's own router does the matching, so a route
// missing here is simply unreachable. SnapStart is for functions that answer people: it
// makes publishing slower and gains nothing for a job nobody waits on. ReadableSecretArns
// are secrets this function alone may read, on top of those every function may.
// ReservedConcurrency caps how many copies run at once, and with them the database
// connections they hold. An account can only reserve what its concurrency quota leaves
// above 100, which on a new account is nothing, so it is unset unless asked for.
// Permissions are further actions this function alone may take. Queue makes the function
// the consumer of a queue.
public sealed record FunctionDefinition(
    string Name,
    string Handler,
    IReadOnlyList<string>? RouteKeys = null,
    IReadOnlyDictionary<string, Input<string>>? Environment = null,
    string? Schedule = null,
    int TimeoutSeconds = 30,
    bool SnapStart = true,
    IReadOnlyList<Output<string>>? ReadableSecretArns = null,
    int? ReservedConcurrency = null,
    IReadOnlyList<FunctionPermission>? Permissions = null,
    QueueSource? Queue = null);

public sealed record FunctionPermission(string Action, Output<string> Resource);

// PermissionsBoundaryArn names a policy that caps what any function role can be granted,
// whatever is attached to it later. With it, the role that deploys can be allowed to
// create function roles without being able to grant itself anything through them.
public sealed record FunctionsArgs(
    string Prefix,
    NetworkResult Network,
    IReadOnlyDictionary<string, Input<string>> Environment,
    IReadOnlyList<Output<string>> ReadableSecretArns,
    string Architecture = "arm64",
    int MemoryMb = 1024,
    int LogRetentionDays = 3,
    bool EnableSchedules = true,
    string? PermissionsBoundaryArn = null);

// InvokeArn is what a trigger calls: the alias for a SnapStart function, since only
// published versions are restored from a snapshot, and the function itself otherwise.
public sealed record DeployedFunction(
    FunctionDefinition Definition,
    Aws.Lambda.Function Function,
    Aws.Lambda.Alias? Alias)
{
    public Output<string> InvokeArn => Alias?.Arn ?? Function.Arn;
    public Output<string>? Qualifier => Alias?.Name;
}

public sealed record FunctionPackage(Aws.S3.Bucket Bucket, Aws.S3.BucketObjectv2 Object);

// Functions on the managed .NET runtime, all from one zip package, each with its own
// role, inside the VPC.
public static class Functions
{
    private const string Runtime = "dotnet10";
    private const string AliasName = "live";

    public static FunctionPackage Upload(string prefix, string packagePath, CustomResourceOptions? options = null)
    {
        var bucket = new Aws.S3.Bucket("artifacts", new Aws.S3.BucketArgs
        {
            BucketPrefix = $"{prefix}-artifacts-",
            ForceDestroy = true,
        }, options);

        new Aws.S3.BucketPublicAccessBlock("artifacts-private", new Aws.S3.BucketPublicAccessBlockArgs
        {
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, options);

        var versioning = new Aws.S3.BucketVersioning("artifacts-versioning", new Aws.S3.BucketVersioningArgs
        {
            Bucket = bucket.Id,
            VersioningConfiguration = new Aws.S3.Inputs.BucketVersioningVersioningConfigurationArgs
            {
                Status = "Enabled",
            },
        }, options);

        var package = new Aws.S3.BucketObjectv2("functions-package", new Aws.S3.BucketObjectv2Args
        {
            Bucket = bucket.Id,
            Key = "functions.zip",
            Source = new FileAsset(packagePath),
        }, Dependencies.After(options, versioning));

        return new FunctionPackage(bucket, package);
    }

    public static IReadOnlyList<DeployedFunction> Create(
        FunctionsArgs args, FunctionPackage package, IReadOnlyList<FunctionDefinition> definitions,
        CustomResourceOptions? options = null) =>
        definitions.Select(definition => Create(args, package, definition, options)).ToList();

    public static DeployedFunction Create(
        FunctionsArgs args, FunctionPackage package, FunctionDefinition definition,
        CustomResourceOptions? options = null)
    {
        var functionName = $"{args.Prefix}-{definition.Name}";

        if (definition.Queue is { } queue)
            definition = definition with { Permissions = [.. definition.Permissions ?? [], .. Queues.ConsumerPermissions(queue.QueueArn)] };

        var (role, grants) = CreateRole(args, definition, options);

        var logGroup = new Aws.CloudWatch.LogGroup($"{definition.Name}-logs", new Aws.CloudWatch.LogGroupArgs
        {
            Name = $"/aws/lambda/{functionName}",
            RetentionInDays = args.LogRetentionDays,
        }, options);

        // A function's own value for a variable stands in for the one all of them share.
        var merged = new Dictionary<string, Input<string>>(args.Environment);
        foreach (var (key, value) in definition.Environment ?? new Dictionary<string, Input<string>>())
            merged[key] = value;

        var environment = new InputMap<string>();
        foreach (var (key, value) in merged)
            environment[key] = value;

        var functionArgs = new Aws.Lambda.FunctionArgs
        {
            Name = functionName,
            Runtime = Runtime,
            Handler = definition.Handler,
            Architectures = { args.Architecture },
            S3Bucket = package.Bucket.Id,
            S3Key = package.Object.Key,
            S3ObjectVersion = package.Object.VersionId,
            Role = role.Arn,
            Timeout = definition.TimeoutSeconds,
            MemorySize = args.MemoryMb,
            Publish = definition.SnapStart,
            VpcConfig = new Aws.Lambda.Inputs.FunctionVpcConfigArgs
            {
                SubnetIds = args.Network.PrivateSubnets.Select(subnet => subnet.Id).ToList(),
                SecurityGroupIds = { args.Network.FunctionSecurityGroup.Id },
            },
            Environment = new Aws.Lambda.Inputs.FunctionEnvironmentArgs { Variables = environment },
        };

        if (definition.SnapStart)
            functionArgs.SnapStart = new Aws.Lambda.Inputs.FunctionSnapStartArgs { ApplyOn = "PublishedVersions" };

        if (definition.ReservedConcurrency is { } reserved)
            functionArgs.ReservedConcurrentExecutions = reserved;

        // Publishing a version starts the function once, and it reads its secrets from
        // inside the VPC as it starts, so what its role is granted must be in place first.
        var function = new Aws.Lambda.Function(
            definition.Name,
            functionArgs,
            Dependencies.After(options, [role, .. grants, logGroup, args.Network.OutboundRoute]));

        var alias = definition.SnapStart
            ? new Aws.Lambda.Alias($"{definition.Name}-{AliasName}", new Aws.Lambda.AliasArgs
            {
                Name = AliasName,
                FunctionName = function.Name,
                FunctionVersion = function.Version,
            }, options)
            : null;

        if (alias != null)
            PruneEarlierVersions(definition.Name, function, alias);

        var deployed = new DeployedFunction(definition, function, alias);

        if (definition.Schedule != null && args.EnableSchedules)
            CreateSchedule(functionName, deployed, options);

        if (definition.Queue != null)
            CreateQueueSource(deployed, options);

        return deployed;
    }

    // Outside Java, every published SnapStart version is charged for its snapshot until it
    // is deleted, and Lambda never retires one by itself. Once the alias has moved, the
    // versions no alias points at are deleted. This runs the AWS CLI with the credentials
    // of the deployment itself, not those of a provider passed in options; the function's
    // ARN keeps it from acting on any other account.
    public const string PruneVersionsScript = """
        set -euo pipefail
        export AWS_PAGER=""
        live=" $KEEP $(aws lambda list-aliases --region "$REGION" --function-name "$FUNCTION" --query 'Aliases[].FunctionVersion' --output text | tr -s '\t\n' '  ') "
        versions=$(aws lambda list-versions-by-function --region "$REGION" --function-name "$FUNCTION" --query 'Versions[].Version' --output text)
        for version in $versions; do
            case "$version" in '$LATEST') continue ;; esac
            case "$live" in *" $version "*) continue ;; esac
            aws lambda delete-function --region "$REGION" --function-name "$FUNCTION" --qualifier "$version"
            echo "Deleted version $version"
        done
        """;

    private static void PruneEarlierVersions(string name, Aws.Lambda.Function function, Aws.Lambda.Alias alias) =>
        new Command.Local.Command($"{name}-prune-versions", new Command.Local.CommandArgs
        {
            Interpreter = { "/bin/bash", "-c" },
            Create = PruneVersionsScript,
            Environment =
            {
                ["FUNCTION"] = function.Arn,
                ["REGION"] = function.Arn.Apply(arn => arn.Split(':')[3]),
                ["KEEP"] = alias.FunctionVersion,
            },
            Triggers = { (Input<object>)alias.FunctionVersion.Apply(version => (object)version) },
        });

    private static (Aws.Iam.Role Role, IReadOnlyList<Resource> Grants) CreateRole(
        FunctionsArgs args, FunctionDefinition definition, CustomResourceOptions? options)
    {
        var roleArgs = new Aws.Iam.RoleArgs
        {
            Name = $"{args.Prefix}-{definition.Name}",
            AssumeRolePolicy = """
                {
                    "Version": "2012-10-17",
                    "Statement": [{
                        "Action": "sts:AssumeRole",
                        "Effect": "Allow",
                        "Principal": { "Service": "lambda.amazonaws.com" }
                    }]
                }
                """,
        };

        if (args.PermissionsBoundaryArn is { Length: > 0 } boundary)
            roleArgs.PermissionsBoundary = boundary;

        var role = new Aws.Iam.Role($"{definition.Name}-role", roleArgs, options);

        var grants = new List<Resource>
        {
            new Aws.Iam.RolePolicyAttachment($"{definition.Name}-vpc-access", new Aws.Iam.RolePolicyAttachmentArgs
            {
                Role = role.Name,
                PolicyArn = "arn:aws:iam::aws:policy/service-role/AWSLambdaVPCAccessExecutionRole",
            }, options),
        };

        var readableSecrets = args.ReadableSecretArns.Concat(definition.ReadableSecretArns ?? []).ToList();

        if (readableSecrets.Count > 0)
        {
            grants.Add(new Aws.Iam.RolePolicy($"{definition.Name}-secrets", new Aws.Iam.RolePolicyArgs
            {
                Role = role.Name,
                Policy = Output.All(readableSecrets).Apply(arns => JsonSerializer.Serialize(new
                {
                    Version = "2012-10-17",
                    Statement = new[]
                    {
                        new { Effect = "Allow", Action = "secretsmanager:GetSecretValue", Resource = arns },
                    },
                })),
            }, options));
        }

        if (definition.Permissions is { Count: > 0 } permissions)
        {
            grants.Add(new Aws.Iam.RolePolicy($"{definition.Name}-permissions", new Aws.Iam.RolePolicyArgs
            {
                Role = role.Name,
                Policy = Output.All(permissions.Select(p => p.Resource)).Apply(resources => JsonSerializer.Serialize(new
                {
                    Version = "2012-10-17",
                    Statement = permissions.Select((p, i) => new { Effect = "Allow", Action = p.Action, Resource = resources[i] }),
                })),
            }, options));
        }

        return (role, grants);
    }

    // Failures are reported message by message, so one bad message in a batch does not
    // send the others round again.
    private static void CreateQueueSource(DeployedFunction deployed, CustomResourceOptions? options)
    {
        var queue = deployed.Definition.Queue!;

        new Aws.Lambda.EventSourceMapping($"{deployed.Definition.Name}-queue-source", new Aws.Lambda.EventSourceMappingArgs
        {
            EventSourceArn = queue.QueueArn,
            FunctionName = deployed.InvokeArn,
            BatchSize = queue.BatchSize,
            FunctionResponseTypes = { "ReportBatchItemFailures" },
            ScalingConfig = new Aws.Lambda.Inputs.EventSourceMappingScalingConfigArgs
            {
                MaximumConcurrency = queue.MaximumConcurrency,
            },
        }, options);
    }

    private static void CreateSchedule(string functionName, DeployedFunction deployed, CustomResourceOptions? options)
    {
        var name = deployed.Definition.Name;

        var rule = new Aws.CloudWatch.EventRule($"{name}-schedule", new Aws.CloudWatch.EventRuleArgs
        {
            Name = functionName,
            ScheduleExpression = deployed.Definition.Schedule!,
        }, options);

        new Aws.CloudWatch.EventTarget($"{name}-target", new Aws.CloudWatch.EventTargetArgs
        {
            Rule = rule.Name,
            Arn = deployed.InvokeArn,
        }, options);

        var permission = new Aws.Lambda.PermissionArgs
        {
            Action = "lambda:InvokeFunction",
            Function = deployed.Function.Name,
            Principal = "events.amazonaws.com",
            SourceArn = rule.Arn,
        };

        if (deployed.Qualifier != null)
            permission.Qualifier = deployed.Qualifier;

        new Aws.Lambda.Permission($"{name}-schedule-permission", permission, options);
    }
}
