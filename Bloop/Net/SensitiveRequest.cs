namespace Bloop.Net;

// Some addresses are secrets in themselves, for example a private feed link. Marking a
// request tells telemetry not to record where it went.
public static class SensitiveRequest
{
    private static readonly HttpRequestOptionsKey<bool> Key = new("bloop.sensitive-address");

    extension(HttpRequestMessage request)
    {
        public void MarkAddressSensitive() => request.Options.Set(Key, true);

        public bool HasSensitiveAddress() => request.Options.TryGetValue(Key, out var sensitive) && sensitive;
    }
}
