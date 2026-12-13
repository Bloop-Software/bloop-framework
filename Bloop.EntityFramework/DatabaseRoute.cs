namespace Bloop.EntityFramework;

// Where the read-only contexts of a scope read from: the reader, a copy of the database
// that may be a moment behind, or the writer, on the connection the writable contexts
// use. It is settled when the scope first asks and is the same for every read-only
// context in it, so one operation never reads from both.
//
// Only an operation that changes nothing and accepts data that is a moment old reads from
// the reader. Everything else stays on the writer, where a check made before a write, and
// a read inside a unit of work, see what the scope and everyone else have written.
public sealed class DatabaseRoute(bool readsFromReader)
{
    public bool ReadsFromReader { get; } = readsFromReader;
}
