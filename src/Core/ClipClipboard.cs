using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Soop;

public static partial class ClipLinks
{
    [GeneratedRegex("""<!--\s*StartFragment\s*-->(?<fragment>[\s\S]*?)<!--\s*EndFragment\s*-->""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlFragment();

    [GeneratedRegex("""<!--[\s\S]*?(?:-->|$)|<(?<hidden>head|script|style|template)\b[^>]*>[\s\S]*?(?:</\k<hidden>\s*>|$)|<(?<closing>/)?(?<tag>[a-z][\w:-]*)\b(?<attributes>(?:[^"'<>]|"[^"]*"|'[^']*')*)>|<![^>]*>""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlMarkup();

    [GeneratedRegex("""(?<name>[^\s=/"'<>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'=<>]+)))?""")]
    private static partial Regex HtmlAttributes();

    public static IReadOnlyList<ClipLink> ParseClipboard(string? text, string? html = null)
    {
        var plainLinks = Parse(text);
        if (string.IsNullOrWhiteSpace(html))
            return plainLinks.DistinctBy(link => link.Uri.OriginalString, StringComparer.Ordinal).ToArray();

        Match selected = HtmlFragment().Match(html);
        int firstTag = selected.Success ? selected.Groups["fragment"].Index : html.IndexOf('<');
        if (firstTag < 0)
            return plainLinks.DistinctBy(link => link.Uri.OriginalString, StringComparer.Ordinal).ToArray();

        string fragment = selected.Success ? selected.Groups["fragment"].Value : html[firstTag..];
        var visible = new StringBuilder();
        int start = 0;
        foreach (Match match in HtmlMarkup().Matches(fragment))
        {
            visible.Append(WebUtility.HtmlDecode(fragment[start..match.Index]));
            start = match.Index + match.Length;

            string tag = match.Groups["tag"].Value.ToLowerInvariant();
            if (tag is "br" or "td" or "th" or "tr" or "p" or "div" or "li")
                visible.Append(' ');
            if (tag != "a" || match.Groups["closing"].Success) continue;

            foreach (Match attribute in HtmlAttributes().Matches(match.Groups["attributes"].Value))
            {
                if (!attribute.Groups["name"].Value.Equals("href", StringComparison.OrdinalIgnoreCase)) continue;
                string address = WebUtility.HtmlDecode(attribute.Groups["value"].Value).Trim();
                var links = Parse(address);
                if (links.Count == 1 && links[0].Uri.OriginalString == address)
                    visible.Append(' ').Append(address).Append(' ');
                break;
            }
        }
        visible.Append(WebUtility.HtmlDecode(fragment[start..]));
        return Parse(visible.ToString()).Concat(plainLinks)
            .DistinctBy(link => link.Uri.OriginalString, StringComparer.Ordinal).ToArray();
    }
}
