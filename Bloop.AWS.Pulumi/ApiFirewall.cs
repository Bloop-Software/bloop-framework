using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// A lower limit for the requests whose path starts with PathPrefix, such as those that
// sign people in. Name becomes the name of its rule and of the rule's metric.
public sealed record PathRateLimit(string Name, string PathPrefix, int RequestsPer5Minutes);

// DomainName, a name in the Route 53 zone ZoneId, is where callers reach the API.
// RequestsPer5Minutes is what one address may send to the whole of it in any five
// minutes, and PathLimits what it may send to parts of it. OriginSecret is what the
// distribution adds to every request it passes on, by which the functions know that a
// request came through it (OriginOptions in Bloop.AWS.Lambda).
public sealed record ApiFirewallArgs(
    string Prefix,
    string DomainName,
    Input<string> ZoneId,
    Input<string> OriginSecret,
    int RequestsPer5Minutes = 2000,
    IReadOnlyList<PathRateLimit>? PathLimits = null);

// An HTTP API's own limits are one bucket shared by all callers, and AWS WAF, which can
// tell callers apart, cannot be attached to an HTTP API. So callers reach the API through
// a CloudFront distribution, which WAF can be attached to. The distribution keeps nothing
// and passes everything on; its web ACL answers 429 to an address that has sent more than
// its share, until it has slowed down. The API's own execute-api address stays reachable:
// what makes going round the distribution useless is the secret, which the functions
// insist on once they are given it.
public sealed record ApiFirewall(Aws.CloudFront.Distribution Distribution, Aws.WafV2.WebAcl WebAcl, Aws.Route53.Record Record)
{
    // CloudFront's managed policy that keeps no response and so asks the API every time.
    public const string CachingDisabledPolicyId = "4135ea2d-6df8-44a3-9df3-4b5a84be39ad";

    // A web ACL for CloudFront is kept in this region, whichever the stack is in.
    public const string WebAclRegion = "us-east-1";

    // OriginOptions.SecretHeader and OriginOptions.CallerAddressHeader in Bloop.AWS.Lambda.
    public const string SecretHeader = "X-Origin-Verify";
    public const string CallerAddressHeader = "X-Viewer-Address";

    // AWS takes no lower limit.
    public const int LowestLimit = 10;

    public const int WindowSeconds = 300;

    // The gateway only ever sees the distribution's own addresses, so the caller's is
    // passed on in a header. CloudFront has a header of its own for it, but offers that
    // only together with the caller's Host header, which the gateway refuses. Whatever
    // the caller sent under the name is replaced.
    public static readonly string CallerAddressCode =
        "function handler(event) {\n"
        + "  var request = event.request;\n"
        + $"  request.headers['{CallerAddressHeader.ToLowerInvariant()}'] = {{ value: event.viewer.ip }};\n"
        + "  return request;\n"
        + "}\n";

    public static ApiFirewall Create(ApiFirewallArgs args, Aws.ApiGatewayV2.Api api, CustomResourceOptions? options = null)
    {
        var pathLimits = args.PathLimits ?? [];

        if (pathLimits.Select(limit => limit.RequestsPer5Minutes).Append(args.RequestsPer5Minutes).Any(limit => limit < LowestLimit))
            throw new ArgumentException($"A firewall's limits must be {LowestLimit} or more: AWS takes nothing lower", nameof(args));

        if (pathLimits.FirstOrDefault(limit => !limit.PathPrefix.StartsWith('/')) is { } relative)
            throw new ArgumentException($"The limit '{relative.Name}' needs a path that starts with '/', not '{relative.PathPrefix}'", nameof(args));

        var webAcl = CreateWebAcl(args, pathLimits, options);

        var certificateArn = Certificates.CreateValidated(
            HttpApi.DomainResourceName, args.DomainName, args.ZoneId, StaticSite.CertificateRegion, options);

        // Everything the caller sent goes on to the API except Host: the gateway finds
        // the API by that header, so it has to be the API's own.
        var forwarding = new Aws.CloudFront.OriginRequestPolicy("api-firewall-forwarding", new Aws.CloudFront.OriginRequestPolicyArgs
        {
            Name = $"{args.Prefix}-api",
            Comment = "Everything the caller sent except the Host header",
            HeadersConfig = new Aws.CloudFront.Inputs.OriginRequestPolicyHeadersConfigArgs
            {
                HeaderBehavior = "allExcept",
                Headers = new Aws.CloudFront.Inputs.OriginRequestPolicyHeadersConfigHeadersArgs { Items = { "Host" } },
            },
            CookiesConfig = new Aws.CloudFront.Inputs.OriginRequestPolicyCookiesConfigArgs { CookieBehavior = "all" },
            QueryStringsConfig = new Aws.CloudFront.Inputs.OriginRequestPolicyQueryStringsConfigArgs { QueryStringBehavior = "all" },
        }, options);

        var callerAddress = new Aws.CloudFront.Function("api-firewall-caller-address", new Aws.CloudFront.FunctionArgs
        {
            Name = $"{args.Prefix}-api-caller-address",
            Runtime = "cloudfront-js-2.0",
            Comment = "Tells the API the address of the caller",
            Code = CallerAddressCode,
            Publish = true,
        }, options);

        // Callers are told apart by address, and over IPv6 one caller has as many as it
        // likes, so the API is reached over IPv4 alone, as it is at the gateway.
        var distribution = new Aws.CloudFront.Distribution("api-firewall", new Aws.CloudFront.DistributionArgs
        {
            Enabled = true,
            IsIpv6Enabled = false,
            Comment = $"{args.Prefix} API",
            Aliases = { args.DomainName },
            PriceClass = "PriceClass_100",
            HttpVersion = "http2",
            WebAclId = webAcl.Arn,
            Origins =
            {
                new Aws.CloudFront.Inputs.DistributionOriginArgs
                {
                    OriginId = "api",
                    DomainName = api.ApiEndpoint.Apply(endpoint => new Uri(endpoint).Host),
                    CustomOriginConfig = new Aws.CloudFront.Inputs.DistributionOriginCustomOriginConfigArgs
                    {
                        HttpPort = 80,
                        HttpsPort = 443,
                        OriginProtocolPolicy = "https-only",
                        OriginSslProtocols = { "TLSv1.2" },
                    },
                    CustomHeaders =
                    {
                        new Aws.CloudFront.Inputs.DistributionOriginCustomHeaderArgs
                        {
                            Name = SecretHeader,
                            Value = args.OriginSecret,
                        },
                    },
                },
            },
            DefaultCacheBehavior = new Aws.CloudFront.Inputs.DistributionDefaultCacheBehaviorArgs
            {
                TargetOriginId = "api",
                ViewerProtocolPolicy = "https-only",
                AllowedMethods = { "GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE" },
                CachedMethods = { "GET", "HEAD" },
                CachePolicyId = CachingDisabledPolicyId,
                OriginRequestPolicyId = forwarding.Id,
                Compress = false,
                FunctionAssociations =
                {
                    new Aws.CloudFront.Inputs.DistributionDefaultCacheBehaviorFunctionAssociationArgs
                    {
                        EventType = "viewer-request",
                        FunctionArn = callerAddress.Arn,
                    },
                },
            },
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

        var record = HttpApi.Alias(args.DomainName, args.ZoneId, distribution.DomainName, distribution.HostedZoneId, options);

        return new ApiFirewall(distribution, webAcl, record);
    }

    // The narrower limits are looked at first, and the one for everything last.
    private static Aws.WafV2.WebAcl CreateWebAcl(
        ApiFirewallArgs args, IReadOnlyList<PathRateLimit> pathLimits, CustomResourceOptions? options)
    {
        var webAclArgs = new Aws.WafV2.WebAclArgs
        {
            Name = $"{args.Prefix}-api",
            Description = "Limits what one address may send to the API",
            Scope = "CLOUDFRONT",
            Region = WebAclRegion,
            DefaultAction = new Aws.WafV2.Inputs.WebAclDefaultActionArgs { Allow = new Aws.WafV2.Inputs.WebAclDefaultActionAllowArgs() },
            VisibilityConfig = new Aws.WafV2.Inputs.WebAclVisibilityConfigArgs
            {
                CloudwatchMetricsEnabled = true,
                MetricName = $"{args.Prefix}-api",
                SampledRequestsEnabled = true,
            },
        };

        foreach (var (limit, priority) in pathLimits.Select((limit, index) => (limit, index)))
            webAclArgs.Rules.Add(Rule(args, limit.Name, priority, limit.RequestsPer5Minutes, limit.PathPrefix));

        webAclArgs.Rules.Add(Rule(args, "all", pathLimits.Count, args.RequestsPer5Minutes, pathPrefix: null));

        return new Aws.WafV2.WebAcl("api-firewall-limits", webAclArgs, options);
    }

    private static Aws.WafV2.Inputs.WebAclRuleArgs Rule(ApiFirewallArgs args, string name, int priority, int limit, string? pathPrefix)
    {
        var rate = new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementArgs
        {
            Limit = limit,
            AggregateKeyType = "IP",
            EvaluationWindowSec = WindowSeconds,
        };

        if (pathPrefix != null)
        {
            // The path is compared decoded and with its detours taken out, so that it
            // cannot be written in a way that falls outside the limit.
            rate.ScopeDownStatement = new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementArgs
            {
                ByteMatchStatement = new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementByteMatchStatementArgs
                {
                    FieldToMatch = new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementByteMatchStatementFieldToMatchArgs
                    {
                        UriPath = new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementByteMatchStatementFieldToMatchUriPathArgs(),
                    },
                    PositionalConstraint = "STARTS_WITH",
                    SearchString = pathPrefix,
                    TextTransformations =
                    {
                        new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementByteMatchStatementTextTransformationArgs
                        {
                            Priority = 0,
                            Type = "URL_DECODE",
                        },
                        new Aws.WafV2.Inputs.WebAclRuleStatementRateBasedStatementScopeDownStatementByteMatchStatementTextTransformationArgs
                        {
                            Priority = 1,
                            Type = "NORMALIZE_PATH",
                        },
                    },
                },
            };
        }

        return new Aws.WafV2.Inputs.WebAclRuleArgs
        {
            Name = name,
            Priority = priority,
            Action = new Aws.WafV2.Inputs.WebAclRuleActionArgs
            {
                Block = new Aws.WafV2.Inputs.WebAclRuleActionBlockArgs
                {
                    CustomResponse = new Aws.WafV2.Inputs.WebAclRuleActionBlockCustomResponseArgs { ResponseCode = 429 },
                },
            },
            Statement = new Aws.WafV2.Inputs.WebAclRuleStatementArgs { RateBasedStatement = rate },
            VisibilityConfig = new Aws.WafV2.Inputs.WebAclRuleVisibilityConfigArgs
            {
                CloudwatchMetricsEnabled = true,
                MetricName = $"{args.Prefix}-api-{name}",
                SampledRequestsEnabled = true,
            },
        };
    }
}
