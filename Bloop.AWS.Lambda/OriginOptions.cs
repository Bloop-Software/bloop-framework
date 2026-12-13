using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Bloop.AWS.Lambda;

// For an API that callers are meant to reach only through something in front of it, such
// as a distribution that limits what each of them may send. The gateway's own address
// stays reachable, so the front adds Secret to every request it passes on, in
// SecretHeader, and a routed handler refuses any request that does not carry it. Behind
// a front the gateway only ever sees the front's address, so the front also states the
// caller's, in CallerAddressHeader, and that is believed of a request that carries the
// secret and of no other. Without a secret neither header means anything. Required is
// for a function that is meant to have a secret: it then does not start without one,
// where otherwise a secret that went missing would leave it serving everyone.
public sealed class OriginOptions
{
    public const string Section = "Bloop:Origin";

    public const string SecretHeader = "X-Origin-Verify";

    public const string CallerAddressHeader = "X-Viewer-Address";

    public const int MinSecretLength = 32;

    public string? Secret { get; set; }

    public bool Required { get; set; }

    internal bool IsOn => !string.IsNullOrEmpty(Secret);

    internal bool IsCarriedBy(GatewayEvent request) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(request.GetHeader(SecretHeader) ?? ""), Encoding.UTF8.GetBytes(Secret ?? ""));

    internal static string? CallerAddress(GatewayEvent request) =>
        IPAddress.TryParse(request.GetHeader(CallerAddressHeader)?.Trim(), out var address) ? address.ToString() : null;
}

public static class OriginServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        // Read from the host's configuration, where it has one, and checked as it starts.
        public IServiceCollection AddOriginOptions()
        {
            if (services.Any(d => d.ServiceType == typeof(IValidateOptions<OriginOptions>)))
                return services;

            services.AddOptions<OriginOptions>()
                .Configure<IServiceProvider>((options, provider) =>
                    provider.GetService<IConfiguration>()?.GetSection(OriginOptions.Section).Bind(options))
                .Validate(o => string.IsNullOrEmpty(o.Secret) || o.Secret.Length >= OriginOptions.MinSecretLength,
                    $"{OriginOptions.Section}:Secret must be {OriginOptions.MinSecretLength} characters or more")
                .Validate(o => !o.Required || !string.IsNullOrEmpty(o.Secret),
                    $"{OriginOptions.Section}:Secret is required, as {OriginOptions.Section}:Required says")
                .ValidateOnStart();

            return services;
        }
    }
}
