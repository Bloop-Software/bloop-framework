namespace Bloop.WebApi;

// How a client asks that a request which only reads is answered from the latest data. It
// sends this for a short while after it has changed something, or been told of a change,
// because the copy that reads are otherwise answered from can be a moment behind. The
// header is a preference about freshness and nothing else may be decided from it.
public static class FreshRead
{
    public const string Header = "Bloop-Fresh-Read";

    public const string Requested = "1";
}
