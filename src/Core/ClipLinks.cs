using System.Text.RegularExpressions;

namespace Soop;

public sealed record ClipLink(string Id, Uri Uri)
{
    public bool IsCatch => Uri.AbsolutePath.EndsWith("/catch", StringComparison.OrdinalIgnoreCase);
    public string Display => $"https://vod.sooplive.com/player/{Id}{(IsCatch ? "/catch" : "")}";
    public double StartSeconds()
    {
        var values = Uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => System.Uri.UnescapeDataString(parts[0]) == "change_second")
            .ToArray();
        if (values.Length == 0) return 0;
        if (values.Length != 1 || values[0].Length != 2 ||
            !double.TryParse(System.Uri.UnescapeDataString(values[0][1]), System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out double seconds) || !double.IsFinite(seconds) || seconds < 0)
            throw new ClipFailure("링크의 시작 시간이 올바르지 않습니다. 필요하면 ‘잘라내지 않기’를 켜세요.", "INVALID_START_TIME");
        return seconds;
    }
    public override string ToString() => Display;
}

public static partial class ClipLinks
{
    [GeneratedRegex("""(?<![\w/])https?://[^\s<>"'\[\]()]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Candidates();

    [GeneratedRegex(@"\Ahttps://vod\.sooplive\.com/player/([0-9]{1,128})(?:/catch)?(?:[?#].*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Format();

    public static IReadOnlyList<ClipLink> Parse(string? input)
    {
        if (string.IsNullOrEmpty(input)) return [];
        var result = new List<ClipLink>();
        foreach (Match candidate in Candidates().Matches(input))
        {
            string value = candidate.Value.TrimEnd('.', ',', '!', ';', '。', '，', '＞', '）', '>', '’', '”');
            Match match = Format().Match(value);
            if (match.Success && !value.Contains('\\') && Uri.TryCreate(value, UriKind.Absolute, out var uri))
                result.Add(new ClipLink(match.Groups[1].Value, uri));
        }
        return result;
    }
}

public sealed class ClipFailure(string message, string code = "FAILED") : Exception(message)
{
    public string Code { get; } = code;
}

