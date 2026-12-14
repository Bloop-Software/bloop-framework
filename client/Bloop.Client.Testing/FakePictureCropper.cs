using Bloop.Client;

namespace Bloop.Client.Testing;

public sealed class FakePictureCropper : IPictureCropper
{
    // What the person makes of the picture they are shown; null is backing out. Left unset,
    // the picture comes back as it went in.
    public Func<byte[], int, Task<byte[]?>>? Crops { get; set; }

    public List<(byte[] Picture, int MaxSide)> Asked { get; } = [];

    public Task<byte[]?> CropAsync(byte[] picture, int maxSide, CancellationToken cancellationToken = default)
    {
        Asked.Add((picture, maxSide));
        return Crops == null ? Task.FromResult<byte[]?>(picture) : Crops(picture, maxSide);
    }
}
