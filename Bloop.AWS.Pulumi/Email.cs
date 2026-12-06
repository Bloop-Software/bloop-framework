using Pulumi;
using System.Collections.Immutable;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

// DkimRecords are the DNS records, one per line as "name CNAME value", that prove the
// domain is ours. SES sends from it only once they are published, and to anyone only
// once the account has been moved out of the SES sandbox.
public sealed record EmailResult(Aws.SesV2.EmailIdentity Identity, Output<ImmutableArray<string>> DkimRecords);

public static class Email
{
    // A domain SES may send from in this stack's region.
    public static EmailResult CreateDomainIdentity(string domain)
    {
        var identity = new Aws.SesV2.EmailIdentity("email-identity", new Aws.SesV2.EmailIdentityArgs
        {
            EmailIdentityDetails = domain,
        });

        // Absent until SES has generated the keys.
        var records = identity.DkimSigningAttributes.Apply(attributes => (attributes?.Tokens ?? [])
            .Select(token => $"{token}._domainkey.{domain} CNAME {token}.dkim.amazonses.com")
            .ToImmutableArray());

        return new EmailResult(identity, records);
    }
}
