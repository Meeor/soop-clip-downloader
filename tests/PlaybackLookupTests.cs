using System.Net;
using System.Text;
using Soop;

internal static class PlaybackLookupTests
{
    private const string Master = "https://vod-normal-kr-cdn-z01.sooplive.com/spkt/clip/example/123.smil/manifest.m3u8?rp=o00&ut=test-signature";
    private const string ReviewMaster = "https://vod-normal-kr-cdn-z01.sooplive.com/spkt/review_clip/example/123.smil/manifest.m3u8?rp=o00&ut=test-signature";
    private const string Clip = "https://vod.sooplive.com/player/123";
    private const string Catch = "https://vod.sooplive.com/player/123/catch";

    public static IEnumerable<(string, Action)> Cases()
    {
        yield return ("Playback lookup sends the expected metadata request for a clip", () => ValidateLookup(Clip, "CLIP", "123"));
        yield return ("Playback lookup handles a Catch response with a string ID", () => ValidateLookup(Catch, "CATCH", "\"123\""));
        yield return ("Playback lookup accepts a clip made from a replay", () =>
            ValidateLookup(Clip, "CLIP", "123", ReviewMaster, "review_user"));
        yield return ("SOOP media requests are confined to the HTTPS clip CDN", () =>
        {
            Require(SoopPlaybackLookup.IsPlaybackResource(new Uri(Master)), "valid master was rejected");
            Require(SoopPlaybackLookup.IsPlaybackResource(new Uri("https://vod-normal-kr-cdn-z03.sooplive.com/spkt/clip/example/123.mp4/seg-1.m4s")),
                "valid media resource was rejected");
            Require(SoopPlaybackLookup.IsPlaybackResource(new Uri("https://vod-normal-kr-cdn-z01.sooplive.com/spkt/review_clip/example/123.mp4/init.m4s")),
                "valid replay clip media resource was rejected");
            foreach (var uri in new[]
            {
                "http://vod-normal-kr-cdn-z01.sooplive.com/spkt/clip/example/seg-1.m4s",
                "https://vod-normal-kr-cdn-z01.sooplive.com:8080/spkt/clip/example/seg-1.m4s",
                "https://vod-normal-kr-cdn-z01.sooplive.com/spkt/other/example/seg-1.m4s",
                "https://vod-normal-kr-cdn-z01.sooplive.com/spkt/review_clip_other/example/seg-1.m4s",
                "https://vod-normal-kr-cdn-z01.sooplive.com.invalid/spkt/clip/example/seg-1.m4s",
                "https://vod-normal-kr-cdn-z01.sooplive.com/spkt/clip/example/seg-1.m4s#fragment"
            })
                Require(!SoopPlaybackLookup.IsPlaybackResource(new Uri(uri)), "untrusted media resource was accepted");
        });
        yield return ("Playback lookup rejects different IDs, generic VOD, or ambiguous files", () =>
        {
            Reject(Response(idLiteral: "456"));
            Reject(Response(type: "REVIEW"));
            Reject(Response(type: "REVIEW", address: ReviewMaster));
            Reject(Response(duplicateFile: true));
        });
        yield return ("Playback lookup rejects untrusted, malformed, and protected media", () =>
        {
            Reject(Response(address: Master.Replace(".sooplive.com/", ".sooplive.com.invalid/")));
            Reject(Response(address: Master.Replace("https://", "http://")));
            Reject(Response(address: Master.Replace("manifest.m3u8", "video.mp4")));
            Reject(Response(address: "not a URL"));
            Reject(Response(drm: "Y"));
        });
        yield return ("Playback lookup stops on HTTP failures and invalid responses", () =>
        {
            Reject(Response(), HttpStatusCode.Forbidden);
            Reject(Response(), (HttpStatusCode)307);
            Reject("not JSON");
            Reject(Response(result: 0));
        });
    }

    private static void ValidateLookup(string url, string type, string idLiteral, string address = Master, string clipType = "live_user")
    {
        using var handler = new ResponseHandler(Response(type, idLiteral, address, clipType: clipType), HttpStatusCode.OK);
        using var http = new HttpClient(handler);
        var link = ClipLinks.Parse(url)[0];
        var source = new SoopPlaybackLookup(http).FindAsync(link, CancellationToken.None).GetAwaiter().GetResult();

        Require(handler.Count == 1, "expected one request");
        Require(handler.Method == HttpMethod.Post, "expected POST");
        Require(handler.RequestUri?.AbsoluteUri == "https://api.m.sooplive.com/station/video/a/view", "unexpected lookup endpoint");
        Require(handler.ContentType == "application/x-www-form-urlencoded", "unexpected request encoding");
        Require((handler.Body ?? "").Split('&').Order().SequenceEqual(new[] { "nApiLevel=11", "nPlaylistIdx=0", "nTitleNo=123" }),
            "unexpected request fields");
        Require(source.IsCatch == link.IsCatch, "unexpected media type");
        Require(source.Title?.Contains("재생 테스트", StringComparison.Ordinal) == true, "unexpected title");
        Require(source.MasterUri.AbsoluteUri == address, "master URI should retain its original query");
        Require(source.DisplayUri == address[..address.IndexOf('?')], "display URI exposes the playback query");
        Require(!source.ToString().Contains("test-signature", StringComparison.Ordinal), "string representation exposes the playback query");
    }

    private static void Reject(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        using var http = new HttpClient(new ResponseHandler(body, status));
        try { _ = new SoopPlaybackLookup(http).FindAsync(ClipLinks.Parse(Clip)[0], CancellationToken.None).GetAwaiter().GetResult(); }
        catch (ClipFailure error)
        {
            Require(!error.ToString().Contains("test-signature", StringComparison.Ordinal), "failure exposes the playback query");
            return;
        }
        throw new Exception("expected playback lookup to reject the response");
    }

    private static string Response(string type = "CLIP", string idLiteral = "123", string address = Master, string drm = "N",
        bool duplicateFile = false, int result = 1, string clipType = "live_user")
    {
        string entry = $$"""{"file":"{{address}}","drm_apply_yn":"{{drm}}"}""";
        string entries = duplicateFile ? $"{entry},{entry}" : entry;
        string category = type == "CATCH" ? "캐치" : "클립";
        return $$$"""{"result":{{{result}}},"data":{"title_no":{{{idLiteral}}},"file_type":"{{{type}}}","clip_type":"{{{clipType}}}","title":"[{{{category}}}]재생 테스트","files":[{{{entries}}}]}}""";
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class ResponseHandler(string response, HttpStatusCode status) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? ContentType { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Method = request.Method;
            RequestUri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.MediaType;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}
