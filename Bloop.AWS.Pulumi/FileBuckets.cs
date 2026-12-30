using Pulumi;
using System.Text.Json;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// UploadOrigins are the web origins whose pages may send files to, and fetch them from,
// the addresses a function signs; apps that are not web pages need none. A disposable
// bucket is emptied and removed with its stack; any other has to be emptied by hand first.
// ScanRoleArn is the role GuardDuty assumes to scan every file as it arrives and label it
// with what it found (FileBuckets.ScanTag); without it nothing is scanned.
public sealed record FileBucketArgs(
    string Prefix,
    string Name,
    IReadOnlyList<string>? UploadOrigins = null,
    bool Disposable = false,
    string? ScanRoleArn = null);

public sealed record FileBucketResult(Aws.S3.Bucket Bucket, bool IsScanned = false)
{
    // The host of every address signed for the bucket.
    public Output<string> Host => Bucket.BucketRegionalDomainName;

    // For a function that signs addresses, asks what was stored and deletes. Listing is
    // what lets it be told that a file is not there rather than that it may not look.
    public IReadOnlyList<FunctionPermission> ReadWritePermissions =>
    [
        new("s3:GetObject", Objects),
        new("s3:PutObject", Objects),
        new("s3:DeleteObject", Objects),
        new("s3:ListBucket", Bucket.Arn),
    ];

    public IReadOnlyList<FunctionPermission> DeletePermissions => [new("s3:DeleteObject", Objects)];

    // For a function that moves files to another storage class, which S3 does as a copy
    // of the file onto itself, without its labels.
    public IReadOnlyList<FunctionPermission> MovePermissions =>
    [
        new("s3:GetObject", Objects),
        new("s3:PutObject", Objects),
        new("s3:ListBucket", Bucket.Arn),
    ];

    // For a function that reads what the scan made of a file.
    public IReadOnlyList<FunctionPermission> ReadLabelPermissions => [new("s3:GetObjectTagging", Objects)];

    private Output<string> Objects => Bucket.Arn.Apply(arn => $"{arn}/*");
}

// A private bucket for files people send: nothing in it is public, it is reached only
// over TLS and only through addresses a function signed, it keeps no earlier version of
// anything, so what is deleted is gone, and an upload that was begun and abandoned is
// cleared away after a day.
public static class FileBuckets
{
    // The label GuardDuty leaves on a file it has scanned, and its values for a file that
    // is clean and one that is not. Anything else means the file could not be scanned.
    public const string ScanTag = "GuardDutyMalwareScanStatus";
    public const string ScanClean = "NO_THREATS_FOUND";
    public const string ScanThreat = "THREATS_FOUND";

    public static FileBucketResult Create(FileBucketArgs args, CustomResourceOptions? options = null)
    {
        var name = args.Name;

        var bucket = new Aws.S3.Bucket($"{name}-files", new Aws.S3.BucketArgs
        {
            BucketPrefix = $"{args.Prefix}-{name}-",
            ForceDestroy = args.Disposable,
        }, options);

        var privateAccess = new Aws.S3.BucketPublicAccessBlock($"{name}-files-private", new Aws.S3.BucketPublicAccessBlockArgs
        {
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, options);

        new Aws.S3.BucketPolicy($"{name}-files-policy", new Aws.S3.BucketPolicyArgs
        {
            Bucket = bucket.Id,
            Policy = bucket.Arn.Apply(EncryptedConnectionsOnly),
        }, Dependencies.After(options, privateAccess));

        new Aws.S3.BucketLifecycleConfiguration($"{name}-files-lifecycle", new Aws.S3.BucketLifecycleConfigurationArgs
        {
            Bucket = bucket.Id,
            Rules =
            {
                new Aws.S3.Inputs.BucketLifecycleConfigurationRuleArgs
                {
                    Id = "abandoned-uploads",
                    Status = "Enabled",
                    Filter = new Aws.S3.Inputs.BucketLifecycleConfigurationRuleFilterArgs { Prefix = "" },
                    AbortIncompleteMultipartUpload = new Aws.S3.Inputs.BucketLifecycleConfigurationRuleAbortIncompleteMultipartUploadArgs
                    {
                        DaysAfterInitiation = 1,
                    },
                },
            },
        }, options);

        if (args.UploadOrigins is { Count: > 0 } origins)
        {
            new Aws.S3.BucketCorsConfiguration($"{name}-files-cors", new Aws.S3.BucketCorsConfigurationArgs
            {
                Bucket = bucket.Id,
                CorsRules =
                {
                    new Aws.S3.Inputs.BucketCorsConfigurationCorsRuleArgs
                    {
                        AllowedMethods = { "GET", "PUT" },
                        AllowedOrigins = origins.ToList(),
                        AllowedHeaders = { "content-type", "if-none-match" },
                        MaxAgeSeconds = 3600,
                    },
                },
            }, options);
        }

        if (args.ScanRoleArn is { Length: > 0 } scanRole)
        {
            // GuardDuty wires the bucket's events to itself with the role, and scans what
            // arrives from then on: a file stored before the plan exists is never labelled.
            new Aws.GuardDuty.MalwareProtectionPlan($"{name}-files-scan", new Aws.GuardDuty.MalwareProtectionPlanArgs
            {
                Role = scanRole,
                ProtectedResource = new Aws.GuardDuty.Inputs.MalwareProtectionPlanProtectedResourceArgs
                {
                    S3Bucket = new Aws.GuardDuty.Inputs.MalwareProtectionPlanProtectedResourceS3BucketArgs
                    {
                        BucketName = bucket.BucketName,
                    },
                },
                Actions =
                {
                    new Aws.GuardDuty.Inputs.MalwareProtectionPlanActionArgs
                    {
                        Taggings = { new Aws.GuardDuty.Inputs.MalwareProtectionPlanActionTaggingArgs { Status = "ENABLED" } },
                    },
                },
            }, Dependencies.After(options, privateAccess));
        }

        return new FileBucketResult(bucket, args.ScanRoleArn is { Length: > 0 });
    }

    public static string EncryptedConnectionsOnly(string bucketArn) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new
            {
                Sid = "EncryptedConnectionsOnly",
                Effect = "Deny",
                Principal = "*",
                Action = "s3:*",
                Resource = new[] { bucketArn, $"{bucketArn}/*" },
                Condition = new { Bool = new Dictionary<string, string> { ["aws:SecureTransport"] = "false" } },
            },
        },
    });
}
