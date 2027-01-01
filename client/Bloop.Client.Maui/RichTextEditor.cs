using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bloop.Client.Maui;

// The body is ProseMirror's JSON.
public sealed record RichText(string Title, JsonElement Body);

public sealed record RichTextPage(
    RichText Text, string? Meta = null, bool IsEditable = false, bool CanComment = false, IReadOnlyCollection<Guid>? OpenThreads = null,
    RichTextImageSources ImageSources = RichTextImageSources.None);

// Where the person can choose an image to add from. With none, the toolbar has no image button.
[Flags]
public enum RichTextImageSources
{
    None = 0,
    Files = 1,
    Photos = 2,
}

public enum RichTextImageState
{
    Ready,
    Checking,
    Harmful,
    Unchecked,
    Missing,
    Offline,
}

// An image the text names by the id of its file: where it is to be had for now, which is
// there for one that is ready, or why it is not shown.
public sealed record RichTextImage(Guid Id, RichTextImageState State, string? Url = null);

// What runs the editor: a web view, or an element of the page in a browser app. Messages
// are JSON, listed at the top of rich-text/editor.js.
public interface IRichTextSurface
{
    View View { get; }

    bool CanEdit { get; }

    event Action<string>? MessageReceived;

    void Send(string message);
}

// A titled document of rich text, to read or to edit, with the toolbar for doing so. The
// editor itself is the JavaScript in Bloop.Client.Browser/wwwroot/rich-text, which an app
// with a web view carries as assets (see Bloop.Client.Maui.RichText.targets).
public sealed class RichTextEditor : ContentView
{
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromSeconds(3);

    private static readonly IReadOnlyList<KeyValuePair<RichTextImageSources, string>> ImageSources =
        [new(RichTextImageSources.Photos, "photos"), new(RichTextImageSources.Files, "files")];

    private readonly IRichTextSurface _surface = CreateSurface();
    private readonly Dictionary<string, TaskCompletionSource<RichText?>> _reads = [];
    private RichTextPage? _page;
    private bool _isReady;
    private int _read;

    public RichTextEditor()
    {
        _surface.MessageReceived += OnMessageReceived;
        Content = _surface.View;
        Loaded += (_, _) => FollowTheme(true);
        Unloaded += (_, _) => FollowTheme(false);
    }

    // Set at start-up by an app whose platform has no web view.
    public static Func<IRichTextSurface> CreateSurface { get; set; } = static () => new WebViewRichTextSurface();

    public bool CanEdit => _surface.CanEdit;

    // Some moments after each change.
    public event EventHandler<RichText>? Changed;

    public event EventHandler<string>? LinkPressed;

    // With the passage chosen, as plain text. Mark then puts the thread on it.
    public event EventHandler<string>? CommentRequested;

    public event EventHandler<Guid>? ThreadPressed;

    public event EventHandler? SaveRequested;

    // The person asked to add an image from the one place named. InsertImage puts one in
    // at the caret.
    public event EventHandler<RichTextImageSources>? ImageRequested;

    // The text names these images and the editor has yet to be told of them. ShowImages
    // answers, and may be called again as what is known of an image changes.
    public event EventHandler<IReadOnlyList<Guid>>? ImagesRequested;

    public void Show(RichTextPage page, bool keepsPlace = false)
    {
        _page = page;
        if (_isReady)
            Load(keepsPlace);
    }

    public void ShowMeta(string? meta)
    {
        _page = _page is { } page ? page with { Meta = meta } : null;
        Send(new JsonObject { ["type"] = "meta", ["value"] = meta });
    }

    public void ShowThreads(IReadOnlyCollection<Guid> open)
    {
        _page = _page is { } page ? page with { OpenThreads = open } : null;
        Send(new JsonObject { ["type"] = "openThreads", ["value"] = Ids(open) });
    }

    // The text as it stands, or null where it has not been touched or cannot be had.
    public async Task<RichText?> ReadAsync()
    {
        if (!_isReady)
            return null;

        var id = (++_read).ToString(CultureInfo.InvariantCulture);
        var answer = _reads[id] = new TaskCompletionSource<RichText?>();
        Send(new JsonObject { ["type"] = "read", ["id"] = id });

        try
        {
            return await answer.Task.WaitAsync(AnswerWithin);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _reads.Remove(id);
        }
    }

    public void Mark(Guid threadId) => SendThread("mark", threadId);

    public void Unmark(Guid threadId) => SendThread("unmark", threadId);

    public void Reveal(Guid threadId) => SendThread("reveal", threadId);

    public void ShowImages(IEnumerable<RichTextImage> images) =>
        Send(new JsonObject
        {
            ["type"] = "images",
            ["value"] = new JsonArray([.. images.Select(image => (JsonNode)new JsonObject
            {
                ["id"] = image.Id.ToString(),
                ["state"] = image.State.ToString().ToLowerInvariant(),
                ["url"] = image.Url,
            })]),
        });

    public void InsertImage(Guid id, string? description) =>
        Send(new JsonObject { ["type"] = "insertImage", ["id"] = id.ToString(), ["alt"] = description });

    private void SendThread(string type, Guid threadId) => Send(new JsonObject { ["type"] = type, ["threadId"] = threadId.ToString() });

    private void Send(JsonObject message)
    {
        if (_isReady)
            _surface.Send(message.ToJsonString());
    }

    private void Load(bool keepsPlace)
    {
        if (_page is not { } page)
            return;

        Send(new JsonObject
        {
            ["type"] = "load",
            ["title"] = page.Text.Title,
            ["body"] = JsonObject.Create(page.Text.Body),
            ["meta"] = page.Meta,
            ["editable"] = page.IsEditable,
            ["canComment"] = page.CanComment,
            ["imageSources"] = new JsonArray([.. ImageSources.Where(source => page.ImageSources.HasFlag(source.Key))
                .Select(source => (JsonNode?)JsonValue.Create(source.Value))]),
            ["theme"] = Theme,
            ["surface"] = Surface,
            ["openThreads"] = page.OpenThreads is { } open ? Ids(open) : null,
            ["keepPlace"] = keepsPlace,
            ["words"] = Words(),
        });
    }

    // Android hands over a web view's messages on a thread of its own.
    private void OnMessageReceived(string message)
    {
        if (Dispatcher.IsDispatchRequired)
            Dispatcher.Dispatch(() => Receive(message));
        else
            Receive(message);
    }

    private void Receive(string message)
    {
        using var received = JsonDocument.Parse(message);
        var root = received.RootElement;

        switch (root.GetProperty("type").GetString())
        {
            // Said again when the system has stopped the web view and started another.
            case "ready":
                _isReady = true;
                Load(keepsPlace: false);
                break;
            case "changed" when _page != null:
                _page = _page with { Text = TextOf(root) };
                Changed?.Invoke(this, _page.Text);
                break;
            case "read" when _reads.TryGetValue(root.GetProperty("id").GetString() ?? "", out var answer):
                var typed = root.GetProperty("typed").GetBoolean();
                if (typed && _page != null)
                    _page = _page with { Text = TextOf(root) };
                answer.TrySetResult(typed ? _page?.Text : null);
                break;
            case "link" when root.GetProperty("href").GetString() is { } address:
                LinkPressed?.Invoke(this, address);
                break;
            case "comment" when root.GetProperty("quote").GetString() is { } quote:
                CommentRequested?.Invoke(this, quote);
                break;
            case "thread" when root.GetProperty("threadId").TryGetGuid(out var threadId):
                ThreadPressed?.Invoke(this, threadId);
                break;
            case "save":
                SaveRequested?.Invoke(this, EventArgs.Empty);
                break;
            case "image" when root.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.String
                && ImageSources.FirstOrDefault(source => source.Value == from.GetString()) is { Key: not RichTextImageSources.None } asked
                && _page?.ImageSources.HasFlag(asked.Key) == true:
                ImageRequested?.Invoke(this, asked.Key);
                break;
            case "images" when root.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array:
                List<Guid> wanted = [.. ids.EnumerateArray()
                    .Select(id => id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var found) ? found : Guid.Empty)
                    .Where(id => id != Guid.Empty)];
                if (wanted.Count > 0)
                    ImagesRequested?.Invoke(this, wanted);
                break;
        }
    }

    private static RichText TextOf(JsonElement message) =>
        new(message.GetProperty("title").GetString() ?? "", message.GetProperty("body").Clone());

    private static JsonArray Ids(IEnumerable<Guid> ids) => new([.. ids.Select(id => (JsonNode?)JsonValue.Create(id.ToString()))]);

    private static string Theme => Application.Current?.RequestedTheme == AppTheme.Dark ? "dark" : "light";

    // The colour of the page it is on, as BaseStyles has it.
    private static string? Surface =>
        Application.Current?.Resources.TryGetValue(Theme == "dark" ? "PageDark" : "PageLight", out var found) == true && found is Color colour
            ? colour.ToHex()
            : null;

    private void FollowTheme(bool follow)
    {
        if (Application.Current is not { } app)
            return;

        app.RequestedThemeChanged -= OnThemeChanged;
        if (!follow)
            return;

        app.RequestedThemeChanged += OnThemeChanged;
        OnThemeChanged(this, null);
    }

    private void OnThemeChanged(object? sender, AppThemeChangedEventArgs? e) =>
        Send(new JsonObject { ["type"] = "theme", ["value"] = Theme, ["surface"] = Surface });

    // The editor's own words are in ClientStrings, named as it names them.
    private static JsonObject Words()
    {
        const string prefix = "RichText_";
        var words = new JsonObject();
        var neutral = ClientStrings.ResourceManager.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true);
        foreach (System.Collections.DictionaryEntry entry in neutral!)
        {
            if (entry.Key is string name && name.StartsWith(prefix, StringComparison.Ordinal))
                words[name[prefix.Length..]] = ClientStrings.ResourceManager.GetString(name, CultureInfo.CurrentUICulture);
        }

        return words;
    }
}

// The editor in the platform's web view.
public sealed class WebViewRichTextSurface : IRichTextSurface
{
    private readonly HybridWebView _web = new() { HybridRoot = "rich-text", DefaultFile = "index.html" };

    public WebViewRichTextSurface() =>
        _web.RawMessageReceived += (_, e) =>
        {
            if (e.Message is { } message)
                MessageReceived?.Invoke(message);
        };

    public View View => _web;

    public bool CanEdit => true;

    public event Action<string>? MessageReceived;

    public void Send(string message) => _web.SendRawMessage(message);
}
