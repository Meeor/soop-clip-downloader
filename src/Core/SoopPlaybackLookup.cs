using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Soop;

public sealed record PlaybackSource(string? Title, Uri MasterUri, bool IsCatch, bool AudioRequired)
{
    public string DisplayUri => MasterUri.GetLeftPart(UriPartial.Path);
    public override string ToString() => DisplayUri;
}

public sealed partial class SoopPlaybackLookup(HttpClient http)
{
    private static readonly Uri Endpoint = new("https://api.m.sooplive.com/station/video/a/view");
    private const int MaxResponseBytes = 1024 * 1024;

    [GeneratedRegex(@"\Avod-normal-kr-cdn-z[0-9]{2}\.sooplive\.com\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlaybackHost();

    public static bool IsPlaybackResource(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && PlaybackHost().IsMatch(uri.IdnHost) &&
        (uri.AbsolutePath.StartsWith("/spkt/clip/", StringComparison.Ordinal) ||
         uri.AbsolutePath.StartsWith("/spkt/review_clip/", StringComparison.Ordinal));

    public async Task<PlaybackSource> FindAsync(ClipLink clip, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["nTitleNo"] = clip.Id,
                ["nApiLevel"] = "11",
                ["nPlaylistIdx"] = "0"
            })
        };
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ClipFailure("SOOP의 재생 주소 조회가 일시적으로 제한됐습니다. 잠시 후 다시 시도하세요.", "PLAYBACK_RATE_LIMITED");
            if (response.StatusCode != HttpStatusCode.OK)
                throw new ClipFailure($"SOOP 재생 주소 조회에 실패했습니다. HTTP {(int)response.StatusCode}", "PLAYBACK_HTTP_ERROR");
            if (response.Content.Headers.ContentLength > MaxResponseBytes) throw InvalidResponse();
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var body = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (body.Length + count > MaxResponseBytes) throw InvalidResponse();
                body.Write(buffer, 0, count);
            }
            body.Position = 0;
            using var json = JsonDocument.Parse(body);
            return ReadSource(clip, json.RootElement);
        }
        catch (JsonException) { throw InvalidResponse(); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ClipFailure("SOOP 재생 주소 조회 시간이 초과됐습니다.", "PLAYBACK_TIMEOUT");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            throw new ClipFailure("SOOP 재생 정보 서버에 연결하지 못했습니다.", "PLAYBACK_CONNECTION_FAILED");
        }
    }

    private static PlaybackSource ReadSource(ClipLink clip, JsonElement response)
    {
        if (ReadValue(response, "result") != "1" ||
            !response.TryGetProperty("data", out var data) || ReadValue(data, "title_no") != clip.Id)
            throw InvalidResponse();

        string? type = ReadValue(data, "file_type");
        if (type is not ("CLIP" or "CATCH") || clip.IsCatch && type != "CATCH")
            throw new ClipFailure("SOOP 클립 또는 Catch의 재생 주소만 지원합니다.", "PLAYBACK_UNSUPPORTED");
        if (!data.TryGetProperty("files", out var files) ||
            files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1)
            throw InvalidResponse();

        var file = files[0];
        if (ReadValue(file, "drm_apply_yn") != "N")
            throw new ClipFailure("SOOP 응답에서 보호되지 않은 재생 주소를 확인하지 못했습니다.", "PLAYBACK_UNSUPPORTED");
        if (!Uri.TryCreate(ReadValue(file, "file"), UriKind.Absolute, out var master) ||
            !IsPlaybackResource(master) ||
            !master.AbsolutePath.EndsWith(".smil/manifest.m3u8", StringComparison.Ordinal))
            throw InvalidResponse();

        string? title = ReadValue(data, "title");
        if (title is not null)
        {
            string label = type == "CATCH" ? "[캐치]" : "[클립]";
            if (title.StartsWith(label, StringComparison.Ordinal)) title = title[label.Length..];
            title = new string(title.Where(c => !char.IsControl(c)).Take(160).ToArray()).Trim();
        }
        bool audioRequired = !string.IsNullOrWhiteSpace(ReadValue(file, "radio_url"));
        return new PlaybackSource(string.IsNullOrEmpty(title) ? null : title, master, type == "CATCH", audioRequired);
    }

    private static string? ReadValue(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var property)) return null;
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }

    private static ClipFailure InvalidResponse() =>
        new("SOOP 응답에서 이 클립의 마스터 재생 주소를 확인하지 못했습니다.", "PLAYBACK_INVALID_RESPONSE");
}
