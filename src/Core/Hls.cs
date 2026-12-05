using System.Globalization;
using System.Text.RegularExpressions;

namespace Soop;

public enum Quality { Best, Original, P720, P540 }
public sealed record Variant(Uri Uri, string? Name, int Width, int Height, long Bandwidth, string? Audio)
{
    public string Label => Height > 0 ? $"{Height}p" : "해상도 미확인";
    public override string ToString() => Label;
}
public sealed record Segment(Uri Uri, double Duration)
{
    public override string ToString() => $"{Duration:F3}초";
}
public sealed record HlsPlaylist(IReadOnlyList<Variant> Variants, Uri? Map, IReadOnlyList<Segment> Segments, long Sequence)
{
    public double Duration => Segments.Sum(s => s.Duration);
    public override string ToString() => $"{Variants.Count}개 화질, {Segments.Count}개 조각";
}

public static partial class Hls
{
    [GeneratedRegex("""\G([A-Z0-9-]+)=(?:"([^"]*)"|([^,]+))(,|$)""", RegexOptions.CultureInvariant)]
    private static partial Regex Attribute();

    public static HlsPlaylist Parse(string body, Uri baseUri)
    {
        if (body.Length > 1_048_576) throw Invalid();
        var lines = body.Split('\n').Select(l => l.Trim()).ToArray();
        if (lines.Length == 0 || lines[0].TrimStart('\uFEFF') != "#EXTM3U") throw Invalid();
        var variants = new List<Variant>();
        var segments = new List<Segment>();
        Dictionary<string, string>? variant = null;
        Uri? map = null;
        double? duration = null;
        long sequence = 0;
        bool end = false;
        foreach (string line in lines.Skip(1))
        {
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXT-X-SESSION-KEY:") ||
                (line.StartsWith("#EXT-X-KEY:") && Attributes(Value(line)).GetValueOrDefault("METHOD") != "NONE"))
                throw new ClipFailure("암호화된 영상은 지원하지 않습니다.", "PROTECTED_STREAM");
            if (line is "#EXT-X-DISCONTINUITY" || new[] { "#EXT-X-BYTERANGE:", "#EXT-X-DISCONTINUITY-SEQUENCE:", "#EXT-X-DEFINE:", "#EXT-X-GAP", "#EXT-X-PART:" }.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal)))
                throw Unsupported();
            if (line.StartsWith("#EXT-X-STREAM-INF:"))
            {
                if (variant is not null || duration.HasValue || end) throw Invalid();
                variant = Attributes(Value(line));
            }
            else if (line.StartsWith("#EXT-X-MEDIA:"))
            {
                _ = Attributes(Value(line));
            }
            else if (line.StartsWith("#EXT-X-MAP:"))
            {
                var attributes = Attributes(Value(line));
                if (attributes.ContainsKey("BYTERANGE")) throw Unsupported();
                Uri candidate = Resolve(baseUri, attributes.GetValueOrDefault("URI"));
                if (map is not null && map.AbsoluteUri != candidate.AbsoluteUri) throw Unsupported();
                if (segments.Count > 0 && map is null) throw Invalid();
                map = candidate;
            }
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:"))
            {
                if (segments.Count != 0 || !long.TryParse(Value(line), NumberStyles.None, CultureInfo.InvariantCulture, out sequence)) throw Invalid();
            }
            else if (line.StartsWith("#EXTINF:"))
            {
                if (duration.HasValue || variant is not null || end) throw Invalid();
                if (!double.TryParse(Value(line).Split(',')[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) || number <= 0 || number > 600)
                    throw Invalid();
                duration = number;
            }
            else if (line == "#EXT-X-ENDLIST")
            {
                if (duration.HasValue || variant is not null) throw Invalid();
                end = true;
            }
            else if (!line.StartsWith('#'))
            {
                Uri uri = Resolve(baseUri, line);
                if (variant is not null)
                {
                    if (segments.Count > 0 || variants.Count >= 50 ||
                        !long.TryParse(variant.GetValueOrDefault("BANDWIDTH"), NumberStyles.None, CultureInfo.InvariantCulture, out long bandwidth) || bandwidth <= 0)
                        throw Invalid();
                    string[] size = (variant.GetValueOrDefault("RESOLUTION") ?? "").Split('x');
                    int width = 0, height = 0;
                    if (size.Length == 2) { int.TryParse(size[0], out width); int.TryParse(size[1], out height); }
                    variants.Add(new Variant(uri, variant.GetValueOrDefault("NAME"), width, height, bandwidth, variant.GetValueOrDefault("AUDIO")));
                    variant = null;
                }
                else if (duration.HasValue && variants.Count == 0 && segments.Count < 2000)
                {
                    segments.Add(new Segment(uri, duration.Value));
                    duration = null;
                }
                else throw Invalid();
            }
        }
        if (variant != null || duration.HasValue) throw Invalid();
        if (variants.Count > 0)
        {
            if (map != null || end) throw Invalid();
            return new(variants, null, [], 0);
        }
        if (!end || map == null) throw Unsupported();
        if (segments.Count == 0) throw Invalid();
        if (segments.Sum(x => x.Duration) > 1200) throw Unsupported();
        return new([], map, segments, sequence);
    }

    public static Variant Select(IReadOnlyList<Variant> variants, Quality quality)
    {
        if (quality == Quality.Original)
            return variants.Where(v => string.Equals(v.Name, "original", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(v => (long)v.Width * v.Height).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
                ?? throw new ClipFailure("원본으로 표시된 화질이 없습니다.", "QUALITY_MISSING");
        int maxHeight = quality == Quality.P720 ? 720 : 540;
        return variants.Where(v => quality == Quality.Best || v.Height > 0 && v.Height <= maxHeight)
            .OrderByDescending(v => (long)v.Width * v.Height).ThenByDescending(v => v.Bandwidth).FirstOrDefault()
            ?? throw new ClipFailure("선택한 화질 또는 더 낮은 화질이 없습니다.", "QUALITY_MISSING");
    }

    private static Uri Resolve(Uri baseUri, string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 8192 && !path.Contains('\\') && !path.Contains("{$") &&
        Uri.TryCreate(baseUri, path, out var uri) && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment)
            ? uri : throw Invalid();

    private static string Value(string line) => line[(line.IndexOf(':') + 1)..];
    private static Dictionary<string, string> Attributes(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        int end = 0;
        foreach (Match match in Attribute().Matches(text))
        {
            if (!result.TryAdd(match.Groups[1].Value, match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value))
                throw Invalid();
            end += match.Length;
        }
        if (end == 0 || end != text.Length || text.EndsWith(',')) throw Invalid();
        return result;
    }
    private static ClipFailure Invalid() => new("영상 재생 목록 형식이 올바르지 않습니다.", "PLAYLIST_INVALID");
    internal static ClipFailure Unsupported() => new("현재 지원하지 않는 영상 구조입니다.", "UNSUPPORTED_STREAM");
}

