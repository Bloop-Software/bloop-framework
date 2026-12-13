using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Bloop.AWS.Deploy;

// What a Content-Security-Policy needs to know of the pages it covers. A policy that
// refuses inline scripts and styles still runs the ones whose hashes it lists, so a
// site's own pages keep working and nothing injected into them does.
public static partial class ContentSecurity
{
    // The source expressions, such as 'sha256-…', for every inline script in the pages.
    public static IReadOnlyList<string> InlineScripts(IEnumerable<string> pages) => Inline(pages, Script());

    // The same for every style element. A style attribute cannot be allowed this way.
    public static IReadOnlyList<string> InlineStyles(IEnumerable<string> pages) => Inline(pages, Style());

    // The pages among a site's files, those read from disk included.
    public static IEnumerable<string> PagesOnDisk(IEnumerable<SiteFile> files) =>
        files
            .Where(file => file.SourcePath != null && file.ContentType.StartsWith("text/html", StringComparison.Ordinal))
            .Select(file => File.ReadAllText(file.SourcePath!));

    // Directives in the order given, each with its sources; a directive without any is left out.
    public static string Policy(IEnumerable<(string Directive, IEnumerable<string> Sources)> directives) =>
        string.Join("; ", directives
            .Select(directive => (directive.Directive, Sources: directive.Sources.ToList()))
            .Where(directive => directive.Sources.Count > 0)
            .Select(directive => $"{directive.Directive} {string.Join(' ', directive.Sources.Distinct(StringComparer.Ordinal))}"));

    // A browser hashes the text between the tags as it parsed it, in which every line
    // ends with a line feed whatever the file had.
    private static List<string> Inline(IEnumerable<string> pages, Regex element) =>
        pages
            .SelectMany(page => element.Matches(page))
            .Where(match => !Source().IsMatch(match.Groups["attributes"].Value))
            .Select(match => match.Groups["content"].Value.Replace("\r\n", "\n").Replace('\r', '\n'))
            .Where(content => content.Length > 0)
            .Select(content => $"'sha256-{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(content)))}'")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    [GeneratedRegex(@"<script\b(?<attributes>[^>]*)>(?<content>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Script();

    [GeneratedRegex(@"<style\b(?<attributes>[^>]*)>(?<content>.*?)</style\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Style();

    [GeneratedRegex(@"\bsrc\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex Source();
}
