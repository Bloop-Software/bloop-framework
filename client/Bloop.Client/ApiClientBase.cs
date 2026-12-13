using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Bloop.Client;

// Where the API lives. Held separately from HttpClient so the address can be changed
// at run time, for example from a settings screen.
public sealed class ApiEndpoint(TimeProvider? timeProvider = null)
{
    private Uri? _baseAddress;

    public FreshReads FreshReads { get; } = new(timeProvider ?? TimeProvider.System);

    public Uri BaseAddress
    {
        get => _baseAddress ?? throw new InvalidOperationException("The server address has not been set");
        set => _baseAddress = new Uri(value.AbsoluteUri.TrimEnd('/') + "/");
    }

    public bool IsConfigured => _baseAddress != null;

    public Uri Resolve(string path) => new(BaseAddress, path.TrimStart('/'));
}

// A server may answer what only reads from a copy of its data that is a moment behind.
// For a short while after this device changed something there, or heard that something
// changed, its reads ask for the latest instead, so that what was just done is in what
// comes back. Shared by every client of one endpoint.
public sealed class FreshReads(TimeProvider timeProvider)
{
    public const string Header = "Bloop-Fresh-Read";
    public const string Requested = "1";

    // Longer than a copy is normally behind and than a screen waits before it reads
    // again after a change, and short enough that most reads still go to the copy.
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(5);

    private long _startedAt;
    private int _started;

    public bool AreWanted =>
        Volatile.Read(ref _started) == 1 && timeProvider.GetElapsedTime(Volatile.Read(ref _startedAt)) < Window;

    public void Begin()
    {
        Volatile.Write(ref _startedAt, timeProvider.GetTimestamp());
        Volatile.Write(ref _started, 1);
    }
}

// The server answered, but not with success. Code is the server's stable name for the
// error, which clients turn into text (see ErrorText); the message is the server's
// English detail. An answer that carries no error of the server's own, such as a proxy's
// error page, gets the generic code for its status.
public class ApiException(HttpStatusCode statusCode, string detail, string? code = null) : Exception(detail)
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    public string? Code { get; } = code;
}

// Typed JSON client for APIs that report errors as { "detail": "...", "code": "..." }. Callers pass
// source-generated type metadata so the client stays usable under trimming and AOT.
//
// Every failure surfaces as one of two exceptions: ApiException when the server
// answered, and HttpRequestException when it could not be reached or did not answer in
// time. Cancellation by the caller's own token still throws OperationCanceledException.
public abstract class ApiClientBase(HttpClient httpClient, ApiEndpoint endpoint, OfflineCopies? offline = null)
{
    // For word of a change that reached this device by another way than a request.
    protected void BeginFreshReads() => endpoint.FreshReads.Begin();

    protected Task<TResponse> GetAsync<TResponse>(
        string path, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken = default) =>
        SendAsync(() => new HttpRequestMessage(HttpMethod.Get, endpoint.Resolve(path)), responseType, cancellationToken);

    // As GetAsync, keeping a copy of the answer on the device. When the server cannot be
    // reached, the copy kept last time stands in for the answer.
    protected async Task<TResponse> GetOrCopyAsync<TResponse>(
        string path, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken = default)
    {
        if (offline == null)
            return await GetAsync(path, responseType, cancellationToken);

        var epoch = offline.Epoch;
        var key = endpoint.Resolve(path).AbsoluteUri;
        TResponse response;

        try
        {
            response = await GetAsync(path, responseType, cancellationToken);
        }
        catch (HttpRequestException)
        {
            offline.SetOffline(true);

            var (found, copy) = await offline.LoadAsync(key, responseType, epoch);
            if (found)
                return copy!;

            throw;
        }

        offline.SetOffline(false);
        await offline.SaveAsync(key, response, responseType, epoch);
        return response;
    }

    protected Task<TResponse> SendAsync<TRequest, TResponse>(
        HttpMethod method,
        string path,
        TRequest body,
        JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType,
        CancellationToken cancellationToken = default) =>
        SendAsync(() => CreateRequest(method, path, body, requestType), responseType, cancellationToken);

    protected Task<TResponse> SendAsync<TResponse>(
        HttpMethod method, string path, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken = default) =>
        SendAsync(() => new HttpRequestMessage(method, endpoint.Resolve(path)), responseType, cancellationToken);

    protected Task SendAsync<TRequest>(
        HttpMethod method,
        string path,
        TRequest body,
        JsonTypeInfo<TRequest> requestType,
        CancellationToken cancellationToken = default) =>
        SendAsync(() => CreateRequest(method, path, body, requestType), cancellationToken);

    protected Task SendAsync(HttpMethod method, string path, CancellationToken cancellationToken = default) =>
        SendAsync(() => new HttpRequestMessage(method, endpoint.Resolve(path)), cancellationToken);

    private HttpRequestMessage CreateRequest<TRequest>(
        HttpMethod method, string path, TRequest body, JsonTypeInfo<TRequest> requestType) =>
        new(method, endpoint.Resolve(path)) { Content = JsonContent.Create(body, requestType) };

    private async Task SendAsync(Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(createRequest, cancellationToken);
    }

    private async Task<TResponse> SendAsync<TResponse>(
        Func<HttpRequestMessage> createRequest, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(createRequest, cancellationToken);

        try
        {
            return await response.Content.ReadFromJsonAsync(responseType, cancellationToken)
                ?? throw new ApiException(
                    response.StatusCode, "The server returned an empty response", ApiErrorCodes.InvalidResponse);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            // Typically a proxy or captive portal answering in place of the server, at
            // times in a character set this device cannot read.
            throw new ApiException(
                response.StatusCode, "The server returned a response that could not be read", ApiErrorCodes.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The server did not respond in time");
        }
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        Func<HttpRequestMessage> createRequest, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        var onlyReads = true;

        try
        {
            using var request = createRequest();
            onlyReads = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
            if (onlyReads && endpoint.FreshReads.AreWanted)
                request.Headers.TryAddWithoutValidation(FreshReads.Header, FreshReads.Requested);

            response = await httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a cancellation.
            throw new HttpRequestException("The server did not respond in time");
        }
        finally
        {
            // However it ended: a change that was refused is followed by a look at what
            // is there now, and one that went unanswered may have been made all the same.
            if (!onlyReads)
                endpoint.FreshReads.Begin();
        }

        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            var (detail, code) = await ReadErrorAsync(response, cancellationToken);
            throw new ApiException(response.StatusCode, detail, code);
        }
    }

    private static async Task<(string Detail, string? Code)> ReadErrorAsync(
        HttpResponseMessage response, CancellationToken cancellationToken)
    {
        (string Detail, string Code) fallback =
            ($"The server returned {(int)response.StatusCode}", ApiErrorCodes.For(response.StatusCode));

        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return fallback;

            var detail = String(document.RootElement, "detail");
            var code = String(document.RootElement, "code");

            return detail == null ? (fallback.Detail, code ?? fallback.Code) : (detail, code);
        }
        catch (Exception ex) when (
            ex is JsonException or InvalidOperationException or NotSupportedException or HttpRequestException
                or OperationCanceledException)
        {
            return fallback;
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
