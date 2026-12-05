using Microsoft.Extensions.Configuration;
using System.Text.Json;

namespace Bloop.AWS.Secrets;

public sealed class SecretsConfigurationSource(IReadOnlyList<SecretReference> secrets, Func<ISecretReader> reader)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) =>
        new SecretsConfigurationProvider(secrets, reader);
}

public sealed class SecretsConfigurationProvider(IReadOnlyList<SecretReference> secrets, Func<ISecretReader> reader)
    : ConfigurationProvider
{
    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var secretReader = reader();

        foreach (var secret in secrets)
        {
            string? value;

            try
            {
                // Configuration is loaded synchronously, and this runs once while the
                // host starts, before anything could be waiting on the thread.
                value = secretReader.ReadAsync(secret.Id).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Secret '{secret.Id}' could not be read", ex);
            }

            if (value != null)
                Add(data, secret, value);
            else if (!secret.Optional)
                throw new InvalidOperationException($"Secret '{secret.Id}' does not exist or has no value");
        }

        Data = data;
    }

    private static void Add(Dictionary<string, string?> data, SecretReference secret, string value)
    {
        if (TryParseObject(value) is { } json)
        {
            using (json)
                Flatten(data, secret.Prefix, json.RootElement);

            return;
        }

        if (string.IsNullOrEmpty(secret.Prefix))
            throw new InvalidOperationException(
                $"Secret '{secret.Id}' is not a JSON object, so it needs a Prefix naming the setting it fills");

        data[secret.Prefix] = value;
    }

    private static JsonDocument? TryParseObject(string value)
    {
        if (!value.AsSpan().TrimStart().StartsWith("{"))
            return null;

        try
        {
            return JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Flatten(Dictionary<string, string?> data, string? path, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var name = property.Name.Replace("__", ConfigurationPath.KeyDelimiter);
                    Flatten(data, string.IsNullOrEmpty(path) ? name : ConfigurationPath.Combine(path, name), property.Value);
                }

                break;

            case JsonValueKind.Array when path != null:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                    Flatten(data, ConfigurationPath.Combine(path, (index++).ToString()), item);

                break;

            // A null says nothing, and must not replace a value set elsewhere with the
            // word "null".
            case JsonValueKind.Null:
                break;

            default:
                if (path != null)
                    data[path] = element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();

                break;
        }
    }
}
