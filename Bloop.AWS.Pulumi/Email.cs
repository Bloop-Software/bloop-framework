using Pulumi;
using System.Collections.Immutable;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// Given ZoneId, the Route 53 zone the domain is in, the domain's records are created
// there; otherwise they have to be added by hand wherever the domain's DNS is served.
// DmarcReportAddress is where receivers send their daily counts of mail that passed and
// failed the checks. With AlarmTopicArn, the topic is told when bounces or complaints
// approach the rates at which SES starts reviewing an account.
public sealed record EmailArgs(
    string Prefix,
    string Domain,
    Input<string>? ZoneId = null,
    string? DmarcReportAddress = null,
    Input<string>? AlarmTopicArn = null);

// DkimRecords are the DNS records, one per line as "name CNAME value", that prove the
// domain is ours. SES sends from the domain only once they can be looked up, and to anyone
// only once the account has been moved out of the SES sandbox. PolicyRecords, in the same
// form, are the rest: where bounces come back to, who may send in the domain's name, and
// what receivers should do with mail that only claims to be from it. RecordSets are the
// ones created in the zone.
public sealed record EmailResult(
    Aws.SesV2.EmailIdentity Identity,
    Aws.SesV2.ConfigurationSet ConfigurationSet,
    Output<ImmutableArray<string>> DkimRecords,
    Output<ImmutableArray<string>> PolicyRecords,
    IReadOnlyList<Aws.Route53.Record> RecordSets)
{
    // Sending through a configuration set needs leave to use it as well as the identity,
    // even when the identity brings it in by default.
    public IReadOnlyList<FunctionPermission> SendPermissions =>
    [
        new("ses:SendEmail", Identity.Arn),
        new("ses:SendEmail", ConfigurationSet.Arn),
    ];
}

public static class Email
{
    // Easy DKIM gives each domain three keys, which SES rotates behind the same names.
    public const int DkimKeyCount = 3;

    public const int DkimRecordTtlSeconds = 1800;

    // The subdomain bounces are returned to. SES needs it to be one used for nothing else.
    public const string MailFromLabel = "bounce";

    // SES reviews an account whose bounces reach 5% or whose complaints reach 0.1%, and
    // stops its sending at 10% and 0.5%. The alarms go off a little before the review.
    public const double BounceRateAlarm = 0.04;
    public const double ComplaintRateAlarm = 0.0008;

    public static string MailFromDomain(string domain) => $"{MailFromLabel}.{domain}";

    // Only SES may send with the bounce subdomain as the envelope sender.
    public const string SpfPolicy = "v=spf1 include:amazonses.com -all";

    // Mail that is not signed by the domain itself is to be refused. The bounce subdomain
    // is not the domain, so under strict alignment it is the DKIM signature alone that
    // passes; the SPF record still stops others using the subdomain.
    public static string DmarcPolicy(string? reportAddress) =>
        "v=DMARC1; p=reject; adkim=s; aspf=s" + (reportAddress is { Length: > 0 } ? $"; rua=mailto:{reportAddress}" : "");

    // A domain SES may send from in this stack's region. Everything sent from it goes
    // through a configuration set that stops mail to addresses that have bounced or
    // complained, and counts both.
    public static EmailResult Create(EmailArgs args, CustomResourceOptions? options = null)
    {
        var domain = args.Domain;

        var configurationSet = new Aws.SesV2.ConfigurationSet("email-configuration", new Aws.SesV2.ConfigurationSetArgs
        {
            ConfigurationSetName = args.Prefix,
            ReputationOptions = new Aws.SesV2.Inputs.ConfigurationSetReputationOptionsArgs { ReputationMetricsEnabled = true },
            SuppressionOptions = new Aws.SesV2.Inputs.ConfigurationSetSuppressionOptionsArgs
            {
                SuppressedReasons = { "BOUNCE", "COMPLAINT" },
            },
        }, options);

        var identity = new Aws.SesV2.EmailIdentity("email-identity", new Aws.SesV2.EmailIdentityArgs
        {
            EmailIdentityDetails = domain,
            ConfigurationSetName = configurationSet.ConfigurationSetName,
        }, options);

        // Until the MX record can be looked up, SES goes on using its own domain for bounces.
        new Aws.SesV2.EmailIdentityMailFromAttributes("email-mail-from", new Aws.SesV2.EmailIdentityMailFromAttributesArgs
        {
            EmailIdentity = identity.EmailIdentityDetails,
            MailFromDomain = MailFromDomain(domain),
            BehaviorOnMxFailure = "USE_DEFAULT_VALUE",
        }, options);

        // Absent until SES has generated the keys.
        var tokens = identity.DkimSigningAttributes.Apply(attributes => attributes?.Tokens ?? []);
        var dkimRecords = tokens.Apply(all => all
            .Select(token => $"{DkimName(token, domain)} CNAME {DkimTarget(token)}")
            .ToImmutableArray());

        var mailFrom = MailFromDomain(domain);
        var bounceHost = identity.Region.Apply(region => $"10 feedback-smtp.{region}.amazonses.com");
        var dmarc = DmarcPolicy(args.DmarcReportAddress);
        var policyRecords = bounceHost.Apply(mx => ImmutableArray.Create(
            $"{mailFrom} MX {mx}",
            $"{mailFrom} TXT \"{SpfPolicy}\"",
            $"_dmarc.{domain} TXT \"{dmarc}\""));

        var recordSets = new List<Aws.Route53.Record>();

        if (args.ZoneId is { } zoneId)
        {
            recordSets.AddRange(Enumerable.Range(0, DkimKeyCount).Select(index => new Aws.Route53.Record($"email-dkim-{index + 1}", new Aws.Route53.RecordArgs
            {
                ZoneId = zoneId,
                Name = tokens.Apply(all => DkimName(Token(all, index), domain)),
                Type = "CNAME",
                Ttl = DkimRecordTtlSeconds,
                Records = { tokens.Apply(all => DkimTarget(Token(all, index))) },
            }, options)));

            recordSets.Add(new Aws.Route53.Record("email-mail-from-mx", new Aws.Route53.RecordArgs
            {
                ZoneId = zoneId,
                Name = mailFrom,
                Type = "MX",
                Ttl = DkimRecordTtlSeconds,
                Records = { bounceHost },
            }, options));

            recordSets.Add(new Aws.Route53.Record("email-mail-from-spf", new Aws.Route53.RecordArgs
            {
                ZoneId = zoneId,
                Name = mailFrom,
                Type = "TXT",
                Ttl = DkimRecordTtlSeconds,
                Records = { SpfPolicy },
            }, options));

            recordSets.Add(new Aws.Route53.Record("email-dmarc", new Aws.Route53.RecordArgs
            {
                ZoneId = zoneId,
                Name = $"_dmarc.{domain}",
                Type = "TXT",
                Ttl = DkimRecordTtlSeconds,
                Records = { dmarc },
            }, options));
        }

        if (args.AlarmTopicArn != null)
        {
            Alerts.Alarm(args.Prefix, args.AlarmTopicArn, new AlarmArgs(
                "email-bounces",
                "Too much of the mail sent is bouncing. SES reviews an account at 5% and stops its sending at 10%.",
                "AWS/SES", "Reputation.BounceRate", "GreaterThanOrEqualToThreshold", BounceRateAlarm,
                Statistic: "Maximum", PeriodSeconds: 3600), options);

            Alerts.Alarm(args.Prefix, args.AlarmTopicArn, new AlarmArgs(
                "email-complaints",
                "Too many recipients are marking the mail as spam. SES reviews an account at 0.1% and stops its sending at 0.5%.",
                "AWS/SES", "Reputation.ComplaintRate", "GreaterThanOrEqualToThreshold", ComplaintRateAlarm,
                Statistic: "Maximum", PeriodSeconds: 3600), options);
        }

        return new EmailResult(identity, configurationSet, dkimRecords, policyRecords, recordSets);
    }

    private static string DkimName(string token, string domain) => $"{token}._domainkey.{domain}";

    private static string DkimTarget(string token) => $"{token}.dkim.amazonses.com";

    private static string Token(ImmutableArray<string> tokens, int index) =>
        index < tokens.Length
            ? tokens[index]
            : throw new InvalidOperationException($"SES gave {tokens.Length} DKIM keys rather than {DkimKeyCount}");
}
