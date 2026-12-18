using Bloop.Client;

namespace Bloop.Client.Testing;

public sealed class FakeLinkOpener : ILinkOpener
{
    // Off when nothing on the device opens web addresses.
    public bool Opens { get; set; } = true;

    public List<Uri> Opened { get; } = [];

    public Task<bool> OpenAsync(Uri address)
    {
        var opens = Opens && ILinkOpener.IsWebAddress(address);
        if (opens)
            Opened.Add(address);

        return Task.FromResult(opens);
    }
}
