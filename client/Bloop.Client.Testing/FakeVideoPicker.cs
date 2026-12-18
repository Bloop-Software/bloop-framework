using Bloop.Client;

namespace Bloop.Client.Testing;

public sealed class FakeVideoPicker : IVideoPicker
{
    public bool CanPick { get; set; } = true;

    // The video the person picks next; null is closing the question without one.
    public PickedFile? Picks { get; set; }

    public int TimesAsked { get; private set; }

    // How many picked files have been let go of.
    public int Released { get; private set; }

    public Task<PickedFile?> PickAsync(CancellationToken cancellationToken = default)
    {
        TimesAsked++;
        return Task.FromResult(Picks);
    }

    public PickedFile File(string name, byte[] content, string? contentType = null, long? length = null) =>
        new(name, contentType, length ?? content.Length, _ => Task.FromResult<Stream>(new MemoryStream(content)), () => Released++);
}
