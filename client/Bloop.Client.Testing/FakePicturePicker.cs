using Bloop.Client;

namespace Bloop.Client.Testing;

public sealed class FakePicturePicker : IPicturePicker
{
    public bool CanPick { get; set; } = true;

    // The picture the person picks next; null is closing the question without one.
    public byte[]? Picks { get; set; }

    public List<int> SidesAsked { get; } = [];

    public Task<byte[]?> PickAsync(int maxSide, CancellationToken cancellationToken = default)
    {
        SidesAsked.Add(maxSide);
        return Task.FromResult(Picks);
    }
}
