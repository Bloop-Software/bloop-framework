using DnsClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bloop.Dns;

// The resolver could not give an answer, as opposed to answering that there is none.
public class DnsLookupException(string message, Exception? innerException = null) : Exception(message, innerException);

public interface ITxtRecordLookup
{
    // The strings of every TXT record at the name, each record's parts joined; empty when
    // the name or its records do not exist.
    Task<IReadOnlyList<string>> FindAsync(string name, CancellationToken cancellationToken = default);
}

// Asks the resolvers the host is configured with, fresh each time: a record someone has
// just added must not be hidden by an answer cached before they added it.
public sealed class DnsTxtRecordLookup : ITxtRecordLookup
{
    private readonly LookupClient _client = new(new LookupClientOptions
    {
        UseCache = false,
        Timeout = TimeSpan.FromSeconds(5),
        Retries = 2,
        ThrowDnsErrors = false,
        ContinueOnDnsError = true,
    });

    public async Task<IReadOnlyList<string>> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        IDnsQueryResponse response;
        try
        {
            response = await _client.QueryAsync(name, QueryType.TXT, cancellationToken: cancellationToken);
        }
        catch (DnsResponseException exception)
        {
            throw new DnsLookupException($"Looking up TXT records for {name} failed", exception);
        }

        if (response.HasError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain)
            throw new DnsLookupException($"Looking up TXT records for {name} failed: {response.ErrorMessage}");

        return response.Answers.TxtRecords().Select(r => string.Concat(r.Text)).ToList();
    }
}

public static class DnsServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddTxtRecordLookup()
        {
            services.TryAddSingleton<ITxtRecordLookup, DnsTxtRecordLookup>();
            return services;
        }
    }
}
