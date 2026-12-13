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
// just added must not be hidden by an answer cached before they added it. The name looked
// up is whatever a user asked about, and its name servers may never answer, so each
// resolver is given a short time and one more try, and the lookup as a whole a deadline
// however many resolvers there are.
public sealed class DnsTxtRecordLookup : ITxtRecordLookup
{
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>> _resolve;
    private readonly TimeSpan _deadline;

    public DnsTxtRecordLookup() : this(Resolver(), Deadline)
    {
    }

    internal DnsTxtRecordLookup(Func<string, CancellationToken, Task<IReadOnlyList<string>>> resolve, TimeSpan deadline)
    {
        _resolve = resolve;
        _deadline = deadline;
    }

    public async Task<IReadOnlyList<string>> FindAsync(string name, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_deadline);

        try
        {
            // Waited on as well as cancelled, so the deadline holds even if the resolver is
            // slow to notice it.
            return await _resolve(name, deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DnsLookupException($"Looking up TXT records for {name} took too long");
        }
    }

    private static Func<string, CancellationToken, Task<IReadOnlyList<string>>> Resolver()
    {
        var client = new LookupClient(new LookupClientOptions
        {
            UseCache = false,
            Timeout = QueryTimeout,
            Retries = 1,
            ThrowDnsErrors = false,
            ContinueOnDnsError = true,
        });

        return async (name, cancellationToken) =>
        {
            IDnsQueryResponse response;
            try
            {
                response = await client.QueryAsync(name, QueryType.TXT, cancellationToken: cancellationToken);
            }
            catch (DnsResponseException exception)
            {
                throw new DnsLookupException($"Looking up TXT records for {name} failed", exception);
            }

            if (response.HasError && response.Header.ResponseCode != DnsHeaderResponseCode.NotExistentDomain)
                throw new DnsLookupException($"Looking up TXT records for {name} failed: {response.ErrorMessage}");

            return response.Answers.TxtRecords().Select(r => string.Concat(r.Text)).ToList();
        };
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
