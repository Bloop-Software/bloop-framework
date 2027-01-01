namespace Bloop.Client;

// A change made while the server could not be reached, kept as the request it would have
// been, to be sent when the server can be reached again. About names what it is a change
// to, so that the changes to one thing can be told from the rest.
public sealed record WaitingChange(Guid Id, string Method, string Path, string? Body, DateTime MadeAt, string? About = null);

// Where the changes that are waiting are kept: a document apart from the offline copies,
// which are cleared whenever someone signs in or out, and from anything else kept on the
// device. Where the app can be open more than once over it, Hold says which window has it.
public sealed record WaitingDocument(IDeviceDocument Document, IDeviceDocumentHold? Hold = null)
{
    public const string KeyName = "bloop.waiting";

    // In a folder of its own, which must not be one the system clears to make room.
    public static WaitingDocument In(string folder, ISecureStore keys) => new(StoredDeviceDocument.In(folder, keys, KeyName));
}
