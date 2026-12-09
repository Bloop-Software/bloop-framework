using System.Globalization;

namespace Bloop.Net;

public static class DomainNames
{
    public const int MaxLength = 253;

    private static readonly IdnMapping Idn = new() { UseStd3AsciiRules = true };

    // The one form in which domains are stored and compared: lower case, ASCII (an
    // internationalised name in its xn-- form), with no trailing dot. Only names a person
    // could register qualify: at least two labels, and a last label that is not a number.
    public static bool TryNormalize(string? input, out string domain)
    {
        domain = "";
        var trimmed = input?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxLength)
            return false;

        string ascii;
        try
        {
            ascii = Idn.GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        var labels = ascii.Split('.');
        if (ascii.Length > MaxLength || labels.Length < 2 || labels.Any(l => !IsLabel(l)) || labels[^1].All(char.IsAsciiDigit))
            return false;

        domain = ascii;
        return true;
    }

    // Whether the address's domain is the given one or lies beneath it: whoever controls a
    // domain controls its subdomains. The domain must already be normalised.
    public static bool Covers(string domain, string? emailAddress) => IsWithin(DomainOf(emailAddress), domain);

    // Both in their normalised form.
    public static bool IsWithin(string? candidate, string domain) =>
        candidate != null
        && (candidate == domain || candidate.EndsWith("." + domain, StringComparison.Ordinal));

    public static string? DomainOf(string? emailAddress)
    {
        var at = emailAddress?.LastIndexOf('@') ?? -1;
        return at >= 0 && TryNormalize(emailAddress![(at + 1)..], out var domain) ? domain : null;
    }

    private static bool IsLabel(string label) =>
        label.Length is >= 1 and <= 63
        && label[0] != '-'
        && label[^1] != '-'
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
