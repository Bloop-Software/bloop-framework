using System.Text.Json;

namespace Bloop.Client.Maui;

// Shows rich text with MAUI's own labels, for a platform with no web view to run the editor
// in. It is for reading only.
public sealed class RichTextReader : IRichTextSurface
{
    private const double Indent = 22;

    private readonly Label _title = new() { FontSize = 26, FontAttributes = FontAttributes.Bold };
    private readonly Label _meta = new() { FontSize = 13, Opacity = 0.65 };
    private readonly VerticalStackLayout _text = new() { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };

    public RichTextReader()
    {
        View = new ScrollView
        {
            Content = new VerticalStackLayout { Padding = new Thickness(20, 16, 20, 40), MaximumWidthRequest = 760, Children = { _title, _meta, _text } },
        };
        View.HandlerChanged += (_, _) => MessageReceived?.Invoke("""{"type":"ready"}""");
    }

    public View View { get; }

    public bool CanEdit => false;

    public event Action<string>? MessageReceived;

    public void Send(string message)
    {
        using var sent = JsonDocument.Parse(message);
        var root = sent.RootElement;

        switch (root.GetProperty("type").GetString())
        {
            case "load":
                _title.Text = root.GetProperty("title").GetString();
                _meta.Text = root.GetProperty("meta").GetString();
                _text.Children.Clear();
                Add(_text, root.GetProperty("body"), 0);
                break;
            case "meta":
                _meta.Text = root.GetProperty("value").GetString();
                break;
            case "read":
                var id = root.GetProperty("id").GetString();
                MessageReceived?.Invoke($$"""{"type":"read","id":"{{id}}","typed":false}""");
                break;
        }
    }

    private static void Add(VerticalStackLayout place, JsonElement parent, double left, Func<int, string>? mark = null)
    {
        var number = 0;
        foreach (var node in Children(parent))
        {
            var type = node.GetProperty("type").GetString();
            switch (type)
            {
                case "paragraph" or "heading" or "codeBlock":
                    place.Children.Add(Line(node, type, left, mark?.Invoke(number)));
                    mark = null;
                    break;
                case "bulletList":
                    AddItems(place, node, left, _ => "•");
                    break;
                case "orderedList":
                    var start = Attribute(node, "start") is { ValueKind: JsonValueKind.Number } from ? from.GetInt32() : 1;
                    AddItems(place, node, left, index => $"{start + index}.");
                    break;
                case "taskList":
                    var items = Children(node).ToList();
                    AddItems(place, node, left, index => Attribute(items[index], "checked")?.ValueKind == JsonValueKind.True ? "☑" : "☐");
                    break;
                case "horizontalRule":
                    place.Children.Add(new BoxView { HeightRequest = 1, Opacity = 0.2, Color = Colors.Gray, Margin = new Thickness(left, 6, 0, 6) });
                    break;
                case "table":
                    place.Children.Add(Table(node, left));
                    break;
                default:
                    Add(place, node, left + Indent);
                    break;
            }

            number++;
        }
    }

    private static void AddItems(VerticalStackLayout place, JsonElement list, double left, Func<int, string> mark)
    {
        var index = 0;
        foreach (var item in Children(list))
        {
            var at = index++;
            Add(place, item, left + Indent, _ => mark(at));
        }
    }

    private static Label Line(JsonElement node, string type, double left, string? mark)
    {
        var size = type != "heading" ? 16 : Attribute(node, "level")?.GetInt32() switch { 1 => 24, 2 => 20, _ => 17 };
        var text = new FormattedString();
        if (mark != null)
            text.Spans.Add(new Span { Text = mark + "  ", FontSize = size });

        foreach (var part in Children(node))
            text.Spans.Add(Words(part, size, type));

        return new Label { FormattedText = text, Margin = new Thickness(mark == null ? left : left - Indent, 0, 0, 0) };
    }

    private static Span Words(JsonElement part, double size, string type)
    {
        if (part.GetProperty("type").GetString() == "hardBreak")
            return new Span { Text = "\n" };

        var span = new Span { Text = part.GetProperty("text").GetString(), FontSize = size };
        if (type == "heading")
            span.FontAttributes = FontAttributes.Bold;

        if (!part.TryGetProperty("marks", out var marks))
            return span;

        foreach (var mark in marks.EnumerateArray())
        {
            switch (mark.GetProperty("type").GetString())
            {
                case "bold":
                    span.FontAttributes |= FontAttributes.Bold;
                    break;
                case "italic":
                    span.FontAttributes |= FontAttributes.Italic;
                    break;
                case "underline" or "link":
                    span.TextDecorations |= TextDecorations.Underline;
                    break;
                case "strike":
                    span.TextDecorations |= TextDecorations.Strikethrough;
                    break;
            }
        }

        return span;
    }

    private static Grid Table(JsonElement node, double left)
    {
        var grid = new Grid { ColumnSpacing = 14, RowSpacing = 6, Margin = new Thickness(left, 0, 0, 0) };
        var row = 0;
        foreach (var cells in Children(node))
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var column = 0;
            foreach (var cell in Children(cells))
            {
                if (grid.ColumnDefinitions.Count <= column)
                    grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

                var held = new VerticalStackLayout();
                Add(held, cell, 0);
                grid.Add(held, column++, row);
            }

            row++;
        }

        return grid;
    }

    private static IEnumerable<JsonElement> Children(JsonElement node) =>
        node.TryGetProperty("content", out var content) ? content.EnumerateArray() : [];

    private static JsonElement? Attribute(JsonElement node, string name) =>
        node.TryGetProperty("attrs", out var attributes) && attributes.TryGetProperty(name, out var value) ? value : null;
}
