using Pulumi;
using System.Text;
using System.Text.Json;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// A file is either text given here or one read from disk at SourcePath.
public sealed record SiteFile(string Key, Input<string>? Content, string ContentType, string? SourcePath = null)
{
    public const string BrieflyCached = "max-age=300";

    // Kept by browsers and by the distribution, but asked after before each use. For a file
    // whose name stays the same from one publish to the next while the files it names change,
    // which an old copy would send looking for files that are gone.
    public const string AlwaysChecked = "no-cache";

    public string CacheControl { get; init; } = BrieflyCached;

    // Every file under a folder, keyed by its path within it. Precompressed copies are left
    // out: S3 cannot choose between them, and CloudFront compresses on its own.
    public static IReadOnlyList<SiteFile> FromFolder(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is not (".br" or ".gz"))
            .Select(path => new SiteFile(
                "/" + Path.GetRelativePath(folder, path).Replace(Path.DirectorySeparatorChar, '/'),
                null,
                ContentTypeOf(path),
                Path.GetFullPath(path)))
            .OrderBy(file => file.Key, StringComparer.Ordinal)
            .ToList();

    public static string ContentTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" or ".map" => "application/json",
        ".webmanifest" => "application/manifest+json",
        ".wasm" => "application/wasm",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".ico" => "image/x-icon",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".txt" => "text/plain; charset=utf-8",
        ".xml" => "application/xml",
        _ => "application/octet-stream",
    };
}

// Rewrites maps a path prefix to the file served for every path under it, such as
// "/invite/" to "/invite.html" for a page that reads the rest of the path itself. A path
// that does not end in a slash stands for that address alone.
// FolderIndexes serves /pricing/ and /pricing from /pricing/index.html. NotFoundPage is
// served, with status 404, for any path that has no file. ContentSecurityPolicy is sent
// with every response, beside the usual security headers, and stops the site being shown
// in a frame anywhere.
public sealed record StaticSiteArgs(
    string Prefix,
    string Name,
    string DomainName,
    Input<string> ZoneId,
    IReadOnlyList<SiteFile> Files,
    IReadOnlyDictionary<string, string>? Rewrites = null,
    bool FolderIndexes = false,
    string? NotFoundPage = null,
    Input<string>? ContentSecurityPolicy = null);

public sealed record StaticSite(Aws.CloudFront.Distribution Distribution, Aws.S3.Bucket Bucket)
{
    // CloudFront's managed policies: cache by path alone, and add the usual security headers.
    public const string CachingOptimizedPolicyId = "658327ea-f89d-4fab-a63d-7e88639e58f6";
    public const string SecurityHeadersPolicyId = "67f7725c-6f97-4210-82d7-5512b31e9d03";

    // CloudFront only takes certificates from this region.
    public const string CertificateRegion = "us-east-1";

    // Files in a private bucket, served over HTTPS on a domain in a Route 53 zone. Only
    // the distribution can read the bucket.
    public static StaticSite Create(StaticSiteArgs args, CustomResourceOptions? options = null)
    {
        var name = args.Name;

        var bucket = new Aws.S3.Bucket($"{name}-site", new Aws.S3.BucketArgs
        {
            BucketPrefix = $"{args.Prefix}-{name}-",
            ForceDestroy = true,
        }, options);

        var privateAccess = new Aws.S3.BucketPublicAccessBlock($"{name}-site-private", new Aws.S3.BucketPublicAccessBlockArgs
        {
            Bucket = bucket.Id,
            BlockPublicAcls = true,
            BlockPublicPolicy = true,
            IgnorePublicAcls = true,
            RestrictPublicBuckets = true,
        }, options);

        foreach (var file in args.Files)
        {
            var objectArgs = new Aws.S3.BucketObjectv2Args
            {
                Bucket = bucket.Id,
                Key = file.Key.TrimStart('/'),
                ContentType = file.ContentType,
                CacheControl = file.CacheControl,
            };

            if (file.SourcePath is { } source)
                objectArgs.Source = new FileAsset(source);
            else
                objectArgs.Content = file.Content;

            new Aws.S3.BucketObjectv2($"{name}-site-{Slug(file.Key)}", objectArgs, options);
        }

        var certificateArn = Certificates.CreateValidated(name, args.DomainName, args.ZoneId, CertificateRegion, options);

        var access = new Aws.CloudFront.OriginAccessControl($"{name}-site-access", new Aws.CloudFront.OriginAccessControlArgs
        {
            Name = $"{args.Prefix}-{name}",
            OriginAccessControlOriginType = "s3",
            SigningBehavior = "always",
            SigningProtocol = "sigv4",
        }, options);

        var behaviour = new Aws.CloudFront.Inputs.DistributionDefaultCacheBehaviorArgs
        {
            TargetOriginId = "site",
            ViewerProtocolPolicy = "redirect-to-https",
            AllowedMethods = { "GET", "HEAD" },
            CachedMethods = { "GET", "HEAD" },
            CachePolicyId = CachingOptimizedPolicyId,
            ResponseHeadersPolicyId = args.ContentSecurityPolicy == null
                ? SecurityHeadersPolicyId
                : SecurityHeaders(args, args.ContentSecurityPolicy, options).Id,
            Compress = true,
        };

        var rewrites = args.Rewrites ?? new Dictionary<string, string>();
        if (rewrites.Count > 0 || args.FolderIndexes)
        {
            var rewrite = new Aws.CloudFront.Function($"{name}-rewrites", new Aws.CloudFront.FunctionArgs
            {
                Name = $"{args.Prefix}-{name}-rewrites",
                Runtime = "cloudfront-js-2.0",
                Code = RewriteCode(rewrites, args.FolderIndexes),
                Publish = true,
            }, options);

            behaviour.FunctionAssociations.Add(new Aws.CloudFront.Inputs.DistributionDefaultCacheBehaviorFunctionAssociationArgs
            {
                EventType = "viewer-request",
                FunctionArn = rewrite.Arn,
            });
        }

        var distribution = new Aws.CloudFront.Distribution($"{name}-site", new Aws.CloudFront.DistributionArgs
        {
            Enabled = true,
            IsIpv6Enabled = true,
            Aliases = { args.DomainName },
            DefaultRootObject = "index.html",
            PriceClass = "PriceClass_100",
            HttpVersion = "http2and3",
            Origins =
            {
                new Aws.CloudFront.Inputs.DistributionOriginArgs
                {
                    OriginId = "site",
                    DomainName = bucket.BucketRegionalDomainName,
                    OriginAccessControlId = access.Id,
                },
            },
            DefaultCacheBehavior = behaviour,
            CustomErrorResponses = NotFoundResponses(args.NotFoundPage),
            Restrictions = new Aws.CloudFront.Inputs.DistributionRestrictionsArgs
            {
                GeoRestriction = new Aws.CloudFront.Inputs.DistributionRestrictionsGeoRestrictionArgs { RestrictionType = "none" },
            },
            ViewerCertificate = new Aws.CloudFront.Inputs.DistributionViewerCertificateArgs
            {
                AcmCertificateArn = certificateArn,
                SslSupportMethod = "sni-only",
                MinimumProtocolVersion = "TLSv1.2_2021",
            },
        }, options);

        new Aws.S3.BucketPolicy($"{name}-site-policy", new Aws.S3.BucketPolicyArgs
        {
            Bucket = bucket.Id,
            Policy = Output.Tuple(bucket.Arn, distribution.Arn).Apply(t => ReadPolicy(t.Item1, t.Item2)),
        }, Dependencies.After(options, privateAccess));

        foreach (var type in new[] { "A", "AAAA" })
        {
            new Aws.Route53.Record($"{name}-site-{type.ToLowerInvariant()}", new Aws.Route53.RecordArgs
            {
                ZoneId = args.ZoneId,
                Name = args.DomainName,
                Type = type,
                Aliases =
                {
                    new Aws.Route53.Inputs.RecordAliasArgs
                    {
                        Name = distribution.DomainName,
                        ZoneId = distribution.HostedZoneId,
                        EvaluateTargetHealth = false,
                    },
                },
            }, options);
        }

        return new StaticSite(distribution, bucket);
    }

    // What the managed policy sends, with the content policy added. Each header replaces
    // whatever the origin sent, which for a bucket is nothing.
    private static Aws.CloudFront.ResponseHeadersPolicy SecurityHeaders(
        StaticSiteArgs args, Input<string> contentSecurityPolicy, CustomResourceOptions? options) =>
        new($"{args.Name}-headers", new Aws.CloudFront.ResponseHeadersPolicyArgs
        {
            Name = $"{args.Prefix}-{args.Name}-headers",
            Comment = $"Security headers of the {args.Name} site",
            SecurityHeadersConfig = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigArgs
            {
                ContentSecurityPolicy = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigContentSecurityPolicyArgs
                {
                    ContentSecurityPolicy = contentSecurityPolicy,
                    Override = true,
                },
                ContentTypeOptions = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigContentTypeOptionsArgs
                {
                    Override = true,
                },
                FrameOptions = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigFrameOptionsArgs
                {
                    FrameOption = "DENY",
                    Override = true,
                },
                ReferrerPolicy = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigReferrerPolicyArgs
                {
                    ReferrerPolicy = "strict-origin-when-cross-origin",
                    Override = true,
                },
                StrictTransportSecurity = new Aws.CloudFront.Inputs.ResponseHeadersPolicySecurityHeadersConfigStrictTransportSecurityArgs
                {
                    AccessControlMaxAgeSec = 31536000,
                    Override = true,
                },
            },
        }, options);

    public static string ReadPolicy(string bucketArn, string distributionArn) => JsonSerializer.Serialize(new
    {
        Version = "2012-10-17",
        Statement = new[]
        {
            new
            {
                Effect = "Allow",
                Principal = new { Service = "cloudfront.amazonaws.com" },
                Action = "s3:GetObject",
                Resource = $"{bucketArn}/*",
                Condition = new { StringEquals = new Dictionary<string, string> { ["AWS:SourceArn"] = distributionArn } },
            },
        },
    });

    // Longest prefix first, so a narrower rule wins over a wider one. A rule for one address
    // must not take the files whose names start with it. A folder's index is tried only for
    // paths no rule matched; a path whose last part has no dot is a folder.
    public static string RewriteCode(IReadOnlyDictionary<string, string> rewrites, bool folderIndexes = false)
    {
        var code = new StringBuilder("function handler(event) {\n  var request = event.request;\n");
        foreach (var (prefix, target) in rewrites.OrderByDescending(r => r.Key.Length))
        {
            var matches = prefix.EndsWith('/')
                ? $"request.uri.startsWith({JsonSerializer.Serialize(prefix)})"
                : $"request.uri === {JsonSerializer.Serialize(prefix)}";
            code.Append($"  if ({matches}) {{ ")
                .Append($"request.uri = {JsonSerializer.Serialize(target)}; return request; }}\n");
        }

        if (folderIndexes)
        {
            code.Append("  if (request.uri.endsWith('/')) { request.uri += 'index.html'; }\n")
                .Append("  else if (request.uri.lastIndexOf('.') < request.uri.lastIndexOf('/')) { request.uri += '/index.html'; }\n");
        }

        return code.Append("  return request;\n}\n").ToString();
    }

    // Without permission to list the bucket, S3 answers 403 rather than 404 for a missing file.
    public static List<Aws.CloudFront.Inputs.DistributionCustomErrorResponseArgs> NotFoundResponses(string? page)
    {
        var responses = new List<Aws.CloudFront.Inputs.DistributionCustomErrorResponseArgs>();
        if (page == null)
            return responses;

        foreach (var status in new[] { 403, 404 })
        {
            responses.Add(new Aws.CloudFront.Inputs.DistributionCustomErrorResponseArgs
            {
                ErrorCode = status,
                ResponseCode = 404,
                ResponsePagePath = page,
                ErrorCachingMinTtl = 60,
            });
        }

        return responses;
    }

    private static string Slug(string key) =>
        new string(key.Trim('/').Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray());
}
