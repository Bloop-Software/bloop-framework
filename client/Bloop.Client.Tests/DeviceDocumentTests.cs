using Xunit;

namespace Bloop.Client.Tests;

public sealed class DeviceDocumentTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bloop-device-document-" + Guid.NewGuid().ToString("N"));
    private readonly InMemorySecureStore _keys = new();

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private FileOfflineStore Copies() => new(Path.Combine(_folder, "copies"), _keys);

    private StoredDeviceDocument Document() => StoredDeviceDocument.In(Path.Combine(_folder, "on-device"), _keys);

    [Fact]
    public async Task StoredDocument_IsReadBackByALaterRun_AndIsGoneOnceRemoved()
    {
        Assert.Null(await Document().ReadAsync());

        await Document().WriteAsync("first");
        await Document().WriteAsync("second");

        Assert.Equal("second", await Document().ReadAsync());

        await Document().RemoveAsync();

        Assert.Null(await Document().ReadAsync());
    }

    [Fact]
    public async Task StoredDocument_OutlivesTheOfflineCopiesBeingCleared_AndTheOtherWayRound()
    {
        await Copies().WriteAsync("widgets/1", "copy");
        await Document().WriteAsync("mine");

        await Copies().ClearAsync();

        Assert.Equal("mine", await Document().ReadAsync());

        await Copies().WriteAsync("widgets/1", "copy");
        await Document().RemoveAsync();

        Assert.Equal("copy", await Copies().ReadAsync("widgets/1"));
    }

    [Fact]
    public async Task SecretDocument_IsKeptUnderItsNameBesideTheOtherSecrets()
    {
        await _keys.SetAsync("other", "kept");
        var document = new SecretDeviceDocument(_keys, "on-device");

        await document.WriteAsync("mine");

        Assert.Equal("mine", await new SecretDeviceDocument(_keys, "on-device").ReadAsync());

        await document.RemoveAsync();

        Assert.Null(await document.ReadAsync());
        Assert.Equal("kept", await _keys.GetAsync("other"));
    }
}
