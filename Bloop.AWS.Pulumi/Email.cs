using Pulumi;
using System.Collections.Immutable;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// DkimRecords are the DNS records, one per line as "name CNAME value", that prove the
// domain is ours. Given the Route 53 zone the domain is in, they are created there as
// DkimRecordSets; otherwise they have to be added by hand wherever the domain's DNS is
// served. SES sends from the domain only once they can be looked up, and to anyone only
// once the account has been moved out of the SES sandbox.
public sealed record EmailResult(
    Aws.SesV2.EmailIdentity Identity,
    Output<ImmutableArray<string>> DkimRecords,
    IReadOnlyList<Aws.Route53.Record> DkimRecordSets);

public static class Email
{
    // Easy DKIM gives each domain three keys, which SES rotates behind the same names.
    public const int DkimKeyCount = 3;

    public const int DkimRecordTtlSeconds = 1800;

    // A domain SES may send from in this stack's region.
    public static EmailResult CreateDomainIdentity(string domain, Input<string>? zoneId = null)
    {
        var identity = new Aws.SesV2.EmailIdentity("email-identity", new Aws.SesV2.EmailIdentityArgs
        {
            EmailIdentityDetails = domain,
        });

        // Absent until SES has generated the keys.
        var tokens = identity.DkimSigningAttributes.Apply(attributes => attributes?.Tokens ?? []);
        var records = tokens.Apply(all => all
            .Select(token => $"{DkimName(token, domain)} CNAME {DkimTarget(token)}")
            .ToImmutableArray());

        var recordSets = zoneId == null
            ? []
            : Enumerable.Range(0, DkimKeyCount).Select(index => new Aws.Route53.Record($"email-dkim-{index + 1}", new Aws.Route53.RecordArgs
            {
                ZoneId = zoneId,
                Name = tokens.Apply(all => DkimName(Token(all, index), domain)),
                Type = "CNAME",
                Ttl = DkimRecordTtlSeconds,
                Records = { tokens.Apply(all => DkimTarget(Token(all, index))) },
            })).ToList();

        return new EmailResult(identity, records, recordSets);
    }

    private static string DkimName(string token, string domain) => $"{token}._domainkey.{domain}";

    private static string DkimTarget(string token) => $"{token}.dkim.amazonses.com";

    private static string Token(ImmutableArray<string> tokens, int index) =>
        index < tokens.Length
            ? tokens[index]
            : throw new InvalidOperationException($"SES gave {tokens.Length} DKIM keys rather than {DkimKeyCount}");
}
