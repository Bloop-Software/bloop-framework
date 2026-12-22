using System.Buffers.Text;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Bloop.Client;

// Keeps each copy in its own file, encrypted and authenticated with a key held in the
// platform's secure store. Clearing deletes the files and then the key, so a file that
// could not be deleted can no longer be read. Past maxFiles copies, the oldest go.
[UnsupportedOSPlatform("browser")]
public sealed class FileOfflineStore(
    string folder, ISecureStore keys, int maxFiles = 1000, string keyName = FileOfflineStore.CopiesKeyName) : IOfflineStore
{
    // A store kept apart from the copies has a key of its own, which clearing the copies leaves alone.
    public const string CopiesKeyName = "bloop.offline-copies";

    private const int KeySize = 32;
    private const int BlockSize = 16;
    private const int TagSize = 32;
    private const int WritesBetweenTrims = 50;

    private byte[]? _key;
    private int _writesSinceTrim;

    public async Task<string?> ReadAsync(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path) || await KeyAsync(create: false) is not { } secret)
            return null;

        try
        {
            return Decrypt(secret, await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return null;
        }
    }

    public async Task WriteAsync(string key, string value)
    {
        var secret = await KeyAsync(create: true) ?? throw new InvalidOperationException("No key to keep copies with");
        var path = PathFor(key);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

        try
        {
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(temporary, Encrypt(secret, value));
            File.Move(temporary, path, overwrite: true);

            if (++_writesSinceTrim >= Math.Min(WritesBetweenTrims, maxFiles))
            {
                _writesSinceTrim = 0;
                Trim();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public async Task ClearAsync()
    {
        _key = null;

        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        await keys.RemoveAsync(keyName);
    }

    private string PathFor(string key) =>
        Path.Combine(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".copy");

    private async Task<byte[]?> KeyAsync(bool create)
    {
        if (_key != null)
            return _key;

        if (await keys.GetAsync(keyName) is { } stored && TryDecode(stored) is { } existing)
            return _key = existing;

        if (!create)
            return null;

        var created = RandomNumberGenerator.GetBytes(KeySize * 2);
        await keys.SetAsync(keyName, Base64Url.EncodeToString(created));
        return _key = created;
    }

    private static byte[]? TryDecode(string stored)
    {
        try
        {
            var bytes = Base64Url.DecodeFromChars(stored);
            return bytes.Length == KeySize * 2 ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private void Trim()
    {
        var files = new DirectoryInfo(folder).GetFiles("*.copy");
        foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(maxFiles))
            file.Delete();
    }

    // The initialisation vector, the AES-CBC ciphertext, then an HMAC-SHA256 of both.
    private static byte[] Encrypt(byte[] key, string value)
    {
        using var aes = Aes.Create();
        aes.Key = key[..KeySize];
        var iv = RandomNumberGenerator.GetBytes(BlockSize);
        byte[] body = [.. iv, .. aes.EncryptCbc(Encoding.UTF8.GetBytes(value), iv)];
        return [.. body, .. HMACSHA256.HashData(key.AsSpan(KeySize), body)];
    }

    private static string Decrypt(byte[] key, byte[] data)
    {
        if (data.Length < BlockSize * 2 + TagSize)
            throw new CryptographicException("The copy is too short");

        var body = data.AsSpan(0, data.Length - TagSize);
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(key.AsSpan(KeySize), body), data.AsSpan(body.Length)))
            throw new CryptographicException("The copy was not written with this key");

        using var aes = Aes.Create();
        aes.Key = key[..KeySize];
        return Encoding.UTF8.GetString(aes.DecryptCbc(body[BlockSize..], body[..BlockSize]));
    }
}
