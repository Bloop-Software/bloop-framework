namespace Bloop;

// Marks a value that must never be written to logs, such as a password or token.
// Logging hosts replace the value of a marked member with a mask.
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class SensitiveAttribute : Attribute;
