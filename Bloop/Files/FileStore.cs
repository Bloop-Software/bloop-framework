namespace Bloop.Files;

// Keeps files that are too large for a request or a database row. Their bytes never pass
// through the service: it hands out addresses that carry their own permission for a short
// while, and whoever holds one sends or fetches the file there directly.
public interface IFileStore
{
    // Where the file's bytes may be sent with PUT until the address expires: as that
    // content type and exactly that many bytes, and nothing else. A store may not be able
    // to hold a sender to the size, so it is read back with FindAsync before the file is used.
    // The sender adds the header WriteOnceHeader with the value WriteOnceValue, and the
    // store then takes one file at the address and refuses any sent after it.
    Uri UploadAddress(string key, string contentType, long size, TimeSpan validFor);

    // Where the file can be fetched from until the address expires. It always arrives as a
    // download of that name and type, whatever was stored, so a browser saves it rather
    // than showing it as a page of the store's own.
    Uri DownloadAddress(string key, string fileName, string contentType, TimeSpan validFor);

    // Null when nothing has been stored under the key.
    Task<StoredFile?> FindAsync(string key, CancellationToken cancellationToken = default);

    // The first bytes of the file, fewer when it is shorter than count. Null when nothing
    // has been stored under the key.
    Task<byte[]?> ReadStartAsync(string key, int count, CancellationToken cancellationToken = default);

    // The labels on the file, such as the verdict of whatever scans the store. Null when
    // nothing has been stored under the key.
    Task<IReadOnlyDictionary<string, string>?> TagsAsync(string key, CancellationToken cancellationToken = default);

    // Moves the file to the store's cold class: kept for less, and fetched from a
    // DownloadAddress as before, but each fetch is then charged for. False when nothing
    // has been stored under the key.
    Task<bool> MoveToColdAsync(string key, CancellationToken cancellationToken = default);

    Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default);
}

public static class FileUploads
{
    public const string WriteOnceHeader = "If-None-Match";
    public const string WriteOnceValue = "*";
}

public sealed record StoredFile(long Size, string? ContentType);

public sealed class FileStoreException(string message, Exception? innerException = null) : Exception(message, innerException);
