namespace Bloop.AWS.Secrets;

// A secret to load into configuration. A JSON object contributes one setting per
// property, under Prefix when one is given. Any other value becomes the single setting
// named by Prefix. An optional secret that does not exist, or has been created but not
// yet given a value, contributes nothing; any other secret in that state stops the host.
public sealed record SecretReference(string Id, string? Prefix = null, bool Optional = false);
