using System.Globalization;

namespace Bloop;

// Versions as the app stores number them: one to four whole numbers with dots between.
public static class VersionNumbers
{
    public static bool IsVersion(string? version) => Read(version) != null;

    // 1.2 and 1.2.0 are the same version. A version that cannot be read is not below any,
    // and none is below it.
    public static bool IsBelow(string? version, string? other)
    {
        if (Read(version) is not { } have || Read(other) is not { } need)
            return false;

        for (var i = 0; i < Math.Max(have.Length, need.Length); i++)
        {
            var (a, b) = (i < have.Length ? have[i] : 0, i < need.Length ? need[i] : 0);
            if (a != b)
                return a < b;
        }

        return false;
    }

    private static int[]? Read(string? version)
    {
        var parts = version?.Split('.') ?? [];
        if (parts.Length is 0 or > 4)
            return null;

        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length is 0 or > 9 || !parts[i].All(char.IsAsciiDigit))
                return null;

            numbers[i] = int.Parse(parts[i], CultureInfo.InvariantCulture);
        }

        return numbers;
    }
}
