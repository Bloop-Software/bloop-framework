using Microsoft.Extensions.Configuration;
using Xunit;

namespace Bloop.AWS.Secrets.Tests;

public class SecretsConfigurationTests
{
    private const string Missing = "missing";

    private sealed class FakeReader(Dictionary<string, string> secrets) : ISecretReader
    {
        public List<string> Read { get; } = [];

        public Task<string?> ReadAsync(string secretId, CancellationToken cancellationToken = default)
        {
            Read.Add(secretId);

            if (secretId == Missing)
                return Task.FromResult<string?>(null);

            return secrets.TryGetValue(secretId, out var value)
                ? Task.FromResult<string?>(value)
                : throw new InvalidOperationException("access denied");
        }
    }

    private static IConfigurationRoot Build(FakeReader reader, params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .AddSecretsManager(reader)
            .Build();

    [Fact]
    public void NoSecretsListed_AddsNothingAndReadsNothing()
    {
        var reader = new FakeReader([]);

        var configuration = Build(reader, ("Core:Auth:PublicBaseUrl", "https://example.test"));

        Assert.Empty(reader.Read);
        Assert.Equal("https://example.test", configuration["Core:Auth:PublicBaseUrl"]);
    }

    [Fact]
    public void JsonObject_BecomesOneSettingPerProperty()
    {
        var reader = new FakeReader(new()
        {
            ["app"] = """
                {
                    "Core:Auth:Providers:microsoft:ClientSecret": "ms-secret",
                    "Core__Auth__Providers__google__ClientSecret": "google-secret",
                    "Core": { "Secrets": { "LocalKey": "key" } }
                }
                """,
        });

        var configuration = Build(reader, ("Bloop:Secrets:0:Id", "app"));

        Assert.Equal("ms-secret", configuration["Core:Auth:Providers:microsoft:ClientSecret"]);
        Assert.Equal("google-secret", configuration["Core:Auth:Providers:google:ClientSecret"]);
        Assert.Equal("key", configuration["Core:Secrets:LocalKey"]);
    }

    [Fact]
    public void Prefix_PlacesAnObjectsPropertiesBeneathIt()
    {
        var reader = new FakeReader(new() { ["db"] = """{"username":"postgres","password":"p@ss","port":5432}""" });

        var configuration = Build(
            reader,
            ("Bloop:Secrets:0:Id", "db"),
            ("Bloop:Secrets:0:Prefix", "Core:Database:Credentials"));

        Assert.Equal("postgres", configuration["Core:Database:Credentials:username"]);
        Assert.Equal("p@ss", configuration["Core:Database:Credentials:Password"]);
        Assert.Equal("5432", configuration["Core:Database:Credentials:port"]);
    }

    [Fact]
    public void PlainValue_FillsTheSettingNamedByItsPrefix()
    {
        var reader = new FakeReader(new() { ["key"] = "-----BEGIN PRIVATE KEY-----" });

        var configuration = Build(
            reader,
            ("Bloop:Secrets:0:Id", "key"),
            ("Bloop:Secrets:0:Prefix", "Core:Auth:Jwt:PrivateKey"));

        Assert.Equal("-----BEGIN PRIVATE KEY-----", configuration["Core:Auth:Jwt:PrivateKey"]);
    }

    [Fact]
    public void PlainValue_WithoutAPrefix_IsRefusedWithoutRevealingIt()
    {
        var reader = new FakeReader(new() { ["key"] = "hunter2" });

        var error = Assert.Throws<InvalidOperationException>(() => Build(reader, ("Bloop:Secrets:0:Id", "key")));

        Assert.Contains("'key'", error.Message);
        Assert.DoesNotContain("hunter2", error.ToString());
    }

    [Fact]
    public void NullInASecret_LeavesTheSettingAsItWas()
    {
        var reader = new FakeReader(new() { ["app"] = """{"Core:Auth:Jwt:Issuer":null,"Core":{"Email":{"Provider":null}}}""" });

        var configuration = Build(
            reader,
            ("Bloop:Secrets:0:Id", "app"),
            ("Core:Auth:Jwt:Issuer", "from-environment"));

        Assert.Equal("from-environment", configuration["Core:Auth:Jwt:Issuer"]);
        Assert.Null(configuration["Core:Email:Provider"]);
    }

    [Fact]
    public void ListInASecret_BecomesOneSettingPerItem()
    {
        var reader = new FakeReader(new() { ["app"] = """{"Core:Auth:AllowedOrigins":["https://a.example",{"Name":"b"},true]}""" });

        var configuration = Build(reader, ("Bloop:Secrets:0:Id", "app"));

        Assert.Equal("https://a.example", configuration["Core:Auth:AllowedOrigins:0"]);
        Assert.Equal("b", configuration["Core:Auth:AllowedOrigins:1:Name"]);
        Assert.Equal("true", configuration["Core:Auth:AllowedOrigins:2"]);
        Assert.Null(configuration["Core:Auth:AllowedOrigins"]);
    }

    [Fact]
    public void Secret_OverridesTheSameSettingFromAnEarlierSource()
    {
        var reader = new FakeReader(new() { ["app"] = """{"Core:Auth:Jwt:Issuer":"from-secret"}""" });

        var configuration = Build(
            reader,
            ("Bloop:Secrets:0:Id", "app"),
            ("Core:Auth:Jwt:Issuer", "from-environment"));

        Assert.Equal("from-secret", configuration["Core:Auth:Jwt:Issuer"]);
    }

    [Fact]
    public void UnreadableSecret_FailsNamingTheSecret()
    {
        var reader = new FakeReader([]);

        var error = Assert.Throws<InvalidOperationException>(() => Build(reader, ("Bloop:Secrets:0:Id", "missing")));

        Assert.Contains("'missing'", error.Message);
    }

    [Fact]
    public void Reload_ReadsTheSecretAgain()
    {
        var secrets = new Dictionary<string, string> { ["db"] = """{"password":"first"}""" };
        var configuration = Build(new FakeReader(secrets), ("Bloop:Secrets:0:Id", "db"));

        secrets["db"] = """{"password":"second"}""";
        configuration.Reload();

        Assert.Equal("second", configuration["password"]);
    }

    [Fact]
    public void OptionalSecretWithoutValue_AddsNothing()
    {
        var reader = new FakeReader(new() { ["app"] = """{ "Setting": "value" }""" });

        var configuration = Build(reader,
            ("Bloop:Secrets:0:Id", Missing),
            ("Bloop:Secrets:0:Optional", "true"),
            ("Bloop:Secrets:1:Id", "app"));

        Assert.Equal("value", configuration["Setting"]);
    }

    [Fact]
    public void RequiredSecretWithoutValue_StopsTheHost()
    {
        var reader = new FakeReader([]);

        var error = Assert.Throws<InvalidOperationException>(() => Build(reader, ("Bloop:Secrets:0:Id", Missing)));

        Assert.Contains(Missing, error.Message);
    }
}
