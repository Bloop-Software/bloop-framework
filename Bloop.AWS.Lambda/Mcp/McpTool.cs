using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bloop.AWS.Lambda.Mcp;

// What a Model Context Protocol server says about itself. Instructions tell the model
// that uses the tools how they fit together.
public sealed record McpServerInfo(string Name, string Title, string Version, string? Instructions = null);

// One thing a client may ask the server to do. Input is the JSON Schema of its arguments,
// and what Run returns goes back to the client as JSON. A WebApiException from Run that
// puts the fault with the caller is given to the client as the tool's own failure, so
// that the model which called it can put it right.
public sealed record McpTool<TContext>(
    string Name,
    string Title,
    string Description,
    JsonObject Input,
    Func<TContext, JsonElement, CancellationToken, Task<object>> Run)
{
    public bool ReadOnly { get; init; }

    // Calling it again with the same arguments changes nothing further.
    public bool Idempotent { get; init; }

    // Whether this caller is told of the tool at all. Run still decides for itself whether
    // the caller may use it.
    public Func<TContext, bool>? Offered { get; init; }
}

// The few shapes tool arguments are made of.
public static class McpSchema
{
    public static JsonObject Object(IReadOnlyList<string> required, params (string Name, JsonObject Schema)[] properties)
    {
        var listed = new JsonObject();
        foreach (var (name, schema) in properties)
            listed[name] = schema;

        var shape = new JsonObject { ["type"] = "object", ["properties"] = listed, ["additionalProperties"] = false };
        if (required.Count > 0)
            shape["required"] = new JsonArray([.. required.Select(name => JsonValue.Create(name))]);

        return shape;
    }

    public static JsonObject Text(
        string description, IReadOnlyList<string>? oneOf = null, int? maxLength = null, string? format = null)
    {
        var shape = new JsonObject { ["type"] = "string", ["description"] = description };
        if (oneOf != null)
            shape["enum"] = new JsonArray([.. oneOf.Select(word => JsonValue.Create(word))]);
        if (maxLength != null)
            shape["maxLength"] = maxLength;
        if (format != null)
            shape["format"] = format;

        return shape;
    }

    public static JsonObject Integer(string description, int? minimum = null, int? maximum = null)
    {
        var shape = new JsonObject { ["type"] = "integer", ["description"] = description };
        if (minimum != null)
            shape["minimum"] = minimum;
        if (maximum != null)
            shape["maximum"] = maximum;

        return shape;
    }

    public static JsonObject List(string description, JsonObject items) =>
        new() { ["type"] = "array", ["description"] = description, ["items"] = items };

    extension(JsonObject shape)
    {
        public JsonObject Described(string description)
        {
            shape["description"] = description;
            return shape;
        }

        // The value may also be null, which a change takes as "clear this".
        public JsonObject OrNull()
        {
            shape["type"] = new JsonArray(shape["type"]!.DeepClone(), "null");
            if (shape["enum"] is JsonArray words)
                words.Add(null);

            return shape;
        }
    }
}
