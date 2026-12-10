using Pulumi;
using Aws = Pulumi.Aws;

namespace Bloop.AWS.Deploy;

public static class Certificates
{
    // A certificate for one domain, proved by a record in the domain's Route 53 zone. The
    // ARN given back is only known once the certificate has been issued, so whatever uses
    // it waits for that. Without a region the certificate is made in the stack's own.
    public static Output<string> CreateValidated(
        string name, string domainName, Input<string> zoneId, string? region = null, CustomResourceOptions? options = null)
    {
        var certificateArgs = new Aws.Acm.CertificateArgs
        {
            DomainName = domainName,
            ValidationMethod = "DNS",
        };

        if (region != null)
            certificateArgs.Region = region;

        var certificate = new Aws.Acm.Certificate($"{name}-certificate", certificateArgs, options);

        var validationRecord = new Aws.Route53.Record($"{name}-certificate-validation", new Aws.Route53.RecordArgs
        {
            ZoneId = zoneId,
            Name = certificate.DomainValidationOptions.Apply(o => o[0].ResourceRecordName!),
            Type = certificate.DomainValidationOptions.Apply(o => o[0].ResourceRecordType!),
            Records = { certificate.DomainValidationOptions.Apply(o => o[0].ResourceRecordValue!) },
            Ttl = 300,
            AllowOverwrite = true,
        }, options);

        var validationArgs = new Aws.Acm.CertificateValidationArgs
        {
            CertificateArn = certificate.Arn,
            ValidationRecordFqdns = { validationRecord.Fqdn },
        };

        if (region != null)
            validationArgs.Region = region;

        return new Aws.Acm.CertificateValidation($"{name}-certificate-issued", validationArgs, options).CertificateArn;
    }
}
