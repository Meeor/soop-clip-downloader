using Soop;
using System.Net;
using System.Text;

var check = new List<(string, Action)>
{
    ("Clip scheduler permits six parallel jobs and queues the seventh", () =>
    {
        var concurrency = new ClipConcurrency();
        Assert(ClipConcurrency.Maximum == 6);
        for (int i = 0; i < ClipConcurrency.Maximum; i++)
        {
            Assert(concurrency.CanStart(parallel: true, limit: ClipConcurrency.Maximum));
            concurrency.Start(parallel: true);
        }
        Assert(concurrency.Active == 6);
        Assert(!concurrency.CanStart(parallel: true, limit: ClipConcurrency.Maximum));
        Assert(!concurrency.CanStart(parallel: false, limit: ClipConcurrency.Maximum));
        concurrency.Finish(parallel: true);
        Assert(concurrency.CanStart(parallel: true, limit: ClipConcurrency.Maximum));
        Assert(!concurrency.CanStart(parallel: true, limit: 3));
        for (int i = 0; i < 3; i++) concurrency.Finish(parallel: true);
        Assert(concurrency.Active == 2);
        Assert(concurrency.CanStart(parallel: true, limit: 3));
    }),
    ("Clip scheduler serializes single jobs while allowing parallel jobs", () =>
    {
        var concurrency = new ClipConcurrency();
        Assert(concurrency.CanStart(parallel: false, limit: 2));
        concurrency.Start(parallel: false);
        Assert(!concurrency.CanStart(parallel: false, limit: 2));
        Assert(concurrency.CanStart(parallel: true, limit: 2));
        concurrency.Start(parallel: true);
        Assert(!concurrency.CanStart(parallel: true, limit: 2));
        concurrency.Finish(parallel: true);
        Assert(!concurrency.CanStart(parallel: false, limit: 2));
        concurrency.Finish(parallel: false);
        Assert(concurrency.Active == 0);
        Assert(concurrency.CanStart(parallel: false, limit: 2));
    }),
    ("Catch route parses without disclosing the query", () =>
    {
        var clip = ClipLinks.Parse("[캐치](https://vod.sooplive.com/player/123/catch?change_second=24)")[0];
        Assert(clip.IsCatch && clip.Uri.Query == "?change_second=24");
        Assert(clip.Display == "https://vod.sooplive.com/player/123/catch");
    }),
    ("Playback offsets preserve queries and reject ambiguity", () =>
    {
        Assert(ClipLinks.Parse("https://vod.sooplive.com/player/123?change_second=24&other=1")[0].StartSeconds() == 24);
        Assert(ClipLinks.Parse("https://vod.sooplive.com/player/123/catch?change_second=120")[0].StartSeconds() == 120);
        Assert(ClipLinks.Parse("https://vod.sooplive.com/player/123?other=24")[0].StartSeconds() == 0);
        ExpectFailure(() => ClipLinks.Parse("https://vod.sooplive.com/player/123?change_second=2&change_second=4")[0].StartSeconds());
    }),
    ("Markdown, order and duplicate IDs", () =>
    {
        var links = ClipLinks.Parse("[clip](https://vod.sooplive.com/player/1?q=secret)\nhttps://vod.sooplive.com/player/2\nhttps://vod.sooplive.com/player/1#abc");
        Assert(links.Count == 3 && links[0].Uri.Query == "?q=secret" && links[^1].Id == "1");
        Assert(!links[0].ToString().Contains("secret"));
        Assert(links.DistinctBy(x => x.Id).Select(x => x.Id).SequenceEqual(new[] {"1","2"}));
    }),
    ("A large link list is parsed independently from the six active slots", () =>
    {
        const int linkCount = 5000;
        string batch = string.Join('\n', Enumerable.Range(1, linkCount).Select(i => $"https://vod.sooplive.com/player/{i}"));
        var links = ClipLinks.Parse(batch);
        Assert(links.Count == linkCount && links[0].Id == "1" && links[^1].Id == linkCount.ToString());
    }),
    ("Excel clipboard text keeps only valid SOOP links in cell order", () =>
    {
        const string text = "제목\t주소\t횟수\r\n일반 클립\thttps://vod.sooplive.com/player/101?a=1&b=2\t12\r\n" +
            "의심 주소\thttps://vod.sooplive.com.example/player/999\t\r\n캐치\thttps://vod.sooplive.com/player/102/catch?change_second=3\r\n" +
            "다른 경로\thttps://vod.sooplive.com/player/103/comment\t12345";
        var links = ClipLinks.ParseClipboard(text);
        Assert(links.Select(link => link.Id).SequenceEqual(new[] { "101", "102" }));
        Assert(links[0].Uri.Query == "?a=1&b=2" && links[1].IsCatch && links[1].StartSeconds() == 3);
    }),
    ("Excel clipboard HTML uses selected cells and friendly hyperlinks", () =>
    {
        const string html = """
            Version:1.0
            SourceURL:https://vod.sooplive.com/player/999
            <html><body><a href="https://vod.sooplive.com/player/998">outside</a><table>
            <!--StartFragment--><tr><td><a title="test" href='https://vod.sooplive.com/player/201/catch?a=1&amp;b=2'>Catch</a></td>
            <td><span>https://vod.sooplive.com/player/</span><span>202</span></td>
            <td><a title="href='https://vod.sooplive.com/player/997'" href="https://example.com">외부</a></td>
            <td><a href="javascript: example('https://vod.sooplive.com/player/992')">스크립트</a></td>
            <td data-nonlink="https://vod.sooplive.com/player/996">메모</td>
            <td><!-- https://vod.sooplive.com/player/995 --><script>https://vod.sooplive.com/player/994</script></td>
            </tr><!--EndFragment--></table><a href="https://vod.sooplive.com/player/993">outside</a></body></html>
            """;
        var links = ClipLinks.ParseClipboard("Catch\thttps://vod.sooplive.com/player/202\t메모", html);
        Assert(links.Select(link => link.Id).SequenceEqual(new[] { "201", "202" }));
        Assert(links[0].Uri.Query == "?a=1&b=2");
    }),
    ("Reject invalid hosts and paths", () =>
    {
        foreach (string url in new[] {"https://vod.sooplive.com.evil.example/player/1","http://vod.sooplive.com/player/1","https://vod.sooplive.com:443/player/1","https://x@vod.sooplive.com/player/1","https://vod.sooplive.com/player/1/extra","https://vod.sooplive.com/a/../player/1"})
            Assert(ClipLinks.Parse(url).Count == 0);
    }),
    ("Variant attributes, relative URL and resolution", () =>
    {
        var playlist = Hls.Parse("#EXTM3U\r\n#EXT-X-STREAM-INF:NAME=\"hd4k\",RESOLUTION=1280x720,BANDWIDTH=4000000,CODECS=\"avc1,mp4a\"\r\n../720/index.m3u8?t=next\r\n#EXT-X-STREAM-INF:NAME=\"original\",RESOLUTION=1920x1080,BANDWIDTH=8000000\r\n../orig/index.m3u8\r\n", Base());
        Assert(Hls.Select(playlist.Variants, Quality.Best).Height == 1080);
        Assert(Hls.Select(playlist.Variants, Quality.P720).Uri.AbsoluteUri == "https://cdn.example/720/index.m3u8?t=next");
        Assert(Hls.Select(playlist.Variants, Quality.Original).Name == "original");
        ExpectFailure(() => Hls.Select(playlist.Variants, Quality.P540));
    }),
    ("Finite media and exact playlist duration", () =>
    {
        var list = Hls.Parse(Media(), Base());
        Assert(list.Segments.Count == 6 && Math.Abs(list.Duration - 35.103667) < .000001);
        Assert(list.Map?.AbsoluteUri == "https://cdn.example/parent/init.m4s?test=1");
        Assert(list.Segments[0].Uri.Query == "");
    }),
    ("Reject live, HTML, encryption, range and discontinuity", () =>
    {
        foreach (var body in new[] { "<html/>", Media().Replace("#EXT-X-ENDLIST",""), Media().Replace("#EXTINF:6.737","#EXT-X-KEY:METHOD=AES-128,URI=\"key\"\n#EXTINF:6.737"), Media().Replace("#EXTINF:6.737","#EXT-X-BYTERANGE:200\n#EXTINF:6.737"), Media().Replace("#EXTINF:6.737","#EXT-X-DISCONTINUITY\n#EXTINF:6.737") })
            ExpectFailure(() => Hls.Parse(body, Base()));
    })
};
check.AddRange(PlaybackLookupTests.Cases());
int failures = 0;
foreach (var (name, test) in check)
{
    try { test(); Console.WriteLine("PASS " + name); }
    catch (Exception e) { failures++; Console.WriteLine("FAIL " + name + " " + e.Message); }
}
int integration = 0;
if (args is [var mediaDirectory])
{
    foreach (var result in await Integration.RunAsync(mediaDirectory))
    {
        integration++;
        if (!result.Passed) failures++;
        Console.WriteLine((result.Passed ? "PASS " : "FAIL ") + result.Message);
    }
}
Console.WriteLine($"{check.Count + integration - failures} passed, {failures} failed" +
    (integration == 0 ? " (media integration omitted without media directory)" : ""));
return failures == 0 ? 0 : 1;

static Uri Base() => new("https://cdn.example/parent/master.m3u8?parent=1");
static string Media() => "#EXTM3U\n#EXT-X-MAP:URI=\"init.m4s?test=1\"\n" +
    string.Concat(new[] {"6.737","6","6","6","6.216","4.150667"}.Select((duration, i) => $"#EXTINF:{duration},\nseg-{i}.m4s\n")) + "#EXT-X-ENDLIST";
static void Assert(bool value) { if (!value) throw new Exception("Assertion failed"); }
static void ExpectFailure(Action act) { try { act(); } catch (ClipFailure) { return; } throw new Exception("Expected rejection"); }

