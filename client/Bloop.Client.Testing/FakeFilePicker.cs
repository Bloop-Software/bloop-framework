using Bloop.Client;

namespace Bloop.Client.Testing;

public sealed class FakeFilePicker : IFilePicker
{
    public bool CanPick { get; set; } = true;

    public bool ReachesPhotos { get; set; }

    // The file the person picks next; null is closing the question without one.
    public PickedFile? Picks { get; set; }

    public int TimesAsked { get; private set; }

    // The kinds of file last asked for.
    public IReadOnlyList<PickableFileType> AskedFor { get; private set; } = [];

    // How many picked files have been let go of.
    public int Released { get; private set; }

    public Task<PickedFile?> PickAsync(IReadOnlyList<PickableFileType> types, CancellationToken cancellationToken = default)
    {
        TimesAsked++;
        AskedFor = types;
        return Task.FromResult(Picks);
    }

    public PickedFile File(string name, byte[] content, string? contentType = null, long? length = null) =>
        new(name, contentType, length ?? content.Length, _ => Task.FromResult<Stream>(new MemoryStream(content)), () => Released++);
}
