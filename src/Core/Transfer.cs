using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace Soop;

public sealed record MediaSource(Uri Uri, bool Direct = false, bool AudioRequired = false, string? Title = null)
{
    public override string ToString() => Title ?? "SOOP 미디어";
}

public sealed record DownloadSettings(string Directory, Quality Quality, int Segments = 4, bool KeepBeginning = false);
public sealed record TransferUpdate(string Status, string Progress = "—", string Speed = "—", string? Quality = null);
public sealed record DownloadResult(string Path, string Quality);

public sealed class Transfer(HttpClient http, Func<Uri, bool> allowedUri, Func<CancellationToken, Task<MediaTools>> mediaTools)
{
    private readonly SemaphoreSlim requests = new(8);
    private readonly SemaphoreSlim afterLimit = new(1);
    private readonly SemaphoreSlim mux = new(1);
    private long blockedUntil;
    private long reducedUntil;

    public async Task<DownloadResult> RunAsync(ClipLink link, MediaSource mediaSource, DownloadSettings settings,
        IProgress<TransferUpdate> progress, CancellationToken token)
    {
        Validate(mediaSource.Uri);
        double start = settings.KeepBeginning ? 0 : link.StartSeconds();

        string output = Path.GetFullPath(settings.Directory);
        Directory.CreateDirectory(output);
        string staging = Path.Combine(output, $".soopclip-work-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        string partial = Path.Combine(staging, "output.partial.mp4");
        string quality = "직접 파일";
        double? duration = null;
        try
        {
            if (mediaSource.Direct)
            {
                progress.Report(new("다운로드 중"));
                await RetryAsync(mediaSource.Uri, (response, ct) => WriteAsync(response, partial, 1024L * 1024 * 1024, null, ct), token);
            }
            else
            {
                progress.Report(new("재생 목록 분석 중"));
                Uri active = mediaSource.Uri;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                HlsPlaylist playlist;
                Variant? chosen = null;
                for (int depth = 0; ; depth++)
                {
                    if (depth == 4 || !visited.Add(active.AbsoluteUri))
                        throw new ClipFailure("재생 목록이 반복되거나 너무 깊습니다.", "PLAYLIST_INVALID");
                    var remote = await RetryAsync(active, ReadPlaylistAsync, token);
                    if (remote.Item2.AbsoluteUri != active.AbsoluteUri && !visited.Add(remote.Item2.AbsoluteUri))
                        throw new ClipFailure("재생 목록이 반복됩니다.", "PLAYLIST_INVALID");
                    playlist = Hls.Parse(remote.Item1, remote.Item2);
                    if (playlist.Variants.Count == 0) break;
                    chosen = Hls.Select(playlist.Variants, settings.Quality);
                    if (chosen.Audio is not null) throw Hls.Unsupported();
                    active = chosen.Uri;
                }
                if (chosen is null && settings.Quality != Quality.Best)
                    throw new ClipFailure("이 링크에는 선택할 화질 목록이 없습니다.", "QUALITY_MISSING");
                quality = chosen?.Label ?? "단일 화질";
                duration = playlist.Duration;
                var resources = new[] { playlist.Map! }.Concat(playlist.Segments.Select(x => x.Uri)).ToArray();
                foreach (var uri in resources) Validate(uri);
                await DownloadSegmentsAsync(resources, staging, settings.Segments, quality, progress, token);
                string local = Path.Combine(staging, "local.m3u8");
                await File.WriteAllTextAsync(local, LocalPlaylist(playlist), token);
                progress.Report(new("MP4 구성 중", "조각 100%", Quality: quality));
                await mux.WaitAsync(token);
                try
                {
                    var tools = await mediaTools(token);
                    await tools.RemuxAsync(local, partial, token);
                }
                finally { mux.Release(); }
            }
            progress.Report(new("파일 확인 중", Quality: quality));
            var media = await mediaTools(token);
            var dimensions = await media.VerifyAsync(partial, duration, mediaSource.AudioRequired, token);
            if (!mediaSource.Direct)
            {
                string actual = $"{dimensions.Height}p";
                if (quality != "단일 화질" && quality != "해상도 미확인" && quality != actual)
                    throw new ClipFailure("재생 목록과 저장 파일의 해상도가 다릅니다.", "MEDIA_VERIFY_FAILED");
                quality = actual;
            }
            if (start > 0)
            {
                if (start >= dimensions.Duration)
                    throw new ClipFailure("링크의 시작 시간이 영상 길이 이상입니다. ‘잘라내지 않기’를 켜면 전체를 저장할 수 있습니다.", "START_PAST_END");
                progress.Report(new("앞부분 자르는 중", Quality: quality));
                string trimmed = Path.Combine(staging, "trimmed.partial.mp4");
                await mux.WaitAsync(token);
                try { await media.TrimAsync(partial, trimmed, start, token); }
                finally { mux.Release(); }
                progress.Report(new("파일 확인 중", Quality: quality));
                await media.VerifyAsync(trimmed, dimensions.Duration - start, mediaSource.AudioRequired, token);
                partial = trimmed;
            }
            token.ThrowIfCancellationRequested();
            string file = Commit(partial, output, SafeName(link.Id, mediaSource.Title));
            return new(file, quality);
        }
        finally
        {
            try { Directory.Delete(staging, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task DownloadSegmentsAsync(Uri[] sources, string directory, int parallelism, string quality,
        IProgress<TransferUpdate> progress, CancellationToken token)
    {
        long bytes = 0, lastBytes = 0;
        int complete = 0;
        var watch = Stopwatch.StartNew();
        double lastTime = 0;
        string speed = "—";
        var sync = new object();
        progress.Report(new("다운로드 중", $"조각 0/{sources.Length}", Quality: quality));
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), new ParallelOptions {
            MaxDegreeOfParallelism = Math.Clamp(parallelism, 1, 4), CancellationToken = token
        }, async (i, ct) =>
        {
            string path = Path.Combine(directory, SegmentName(i));
            await RetryAsync(sources[i], (response, requestToken) =>
                WriteAsync(response, path, 128L * 1024 * 1024, i == 0, requestToken), ct);
            lock (sync)
            {
                complete++;
                bytes += new FileInfo(path).Length;
                double time = watch.Elapsed.TotalSeconds;
                if (time - lastTime >= 0.35 || complete == sources.Length)
                {
                    speed = $"{(bytes - lastBytes) / Math.Max(time - lastTime, .01) / 1048576:F1} MiB/s";
                    lastTime = time;
                    lastBytes = bytes;
                    progress.Report(new("다운로드 중", $"조각 {complete}/{sources.Length}", speed, quality));
                }
            }
        });
    }

    private async Task<T> RetryAsync<T>(Uri uri, Func<HttpResponseMessage, CancellationToken, Task<T>> receive, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            bool reduced = false;
            bool requestSlot = false;
            try
            {
                await requests.WaitAsync(token);
                requestSlot = true;
                if (Environment.TickCount64 < Interlocked.Read(ref reducedUntil))
                {
                    requests.Release();
                    requestSlot = false;
                    await afterLimit.WaitAsync(token);
                    reduced = true;
                    await requests.WaitAsync(token);
                    requestSlot = true;
                }
                try
                {
                    long remaining;
                    while ((remaining = Interlocked.Read(ref blockedUntil) - Environment.TickCount64) > 0)
                        await Task.Delay(TimeSpan.FromMilliseconds(remaining), token);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    Uri current = uri;
                    for (int redirects = 0; ; redirects++)
                    {
                        Validate(current);
                        using var response = await http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                        int status = (int)response.StatusCode;
                        if (status is 301 or 302 or 303 or 307 or 308)
                        {
                            var location = response.Headers.Location;
                            if (redirects == 3 || location is null || !Uri.TryCreate(current, location, out var next))
                                throw new ClipFailure("리디렉션을 확인하지 못했습니다.", "BAD_REDIRECT");
                            current = next;
                            continue;
                        }
                        if (status is 401 or 403)
                            throw new ClipFailure("서버에서 접근 권한을 거부했습니다.", "DOWNLOAD_DENIED");
                        if (status == 429)
                        {
                            var retry = response.Headers.RetryAfter;
                            double delay = (retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(2)).TotalMilliseconds;
                            long now = Environment.TickCount64;
                            Extend(ref blockedUntil, now + (long)Math.Clamp(delay, 500, 86_400_000));
                            Extend(ref reducedUntil, Interlocked.Read(ref blockedUntil) + 15_000);
                            if (attempt == 2 || delay > 60_000)
                                throw new ClipFailure("서버 요청 제한입니다. 잠시 후 다시 시도하세요.", "RATE_LIMITED");
                            break;
                        }
                        if (status >= 500 && status <= 599 || status == 408)
                            throw new HttpRequestException();
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new ClipFailure($"서버가 파일 요청에 응답하지 않았습니다. HTTP {status}", "SEGMENT_FAILED");
                        return await receive(response, timeout.Token);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or EndOfStreamException)
                {
                    token.ThrowIfCancellationRequested();
                    if (attempt == 2) throw new ClipFailure("영상 서버 연결이 끊겼거나 응답 시간이 초과됐습니다.", "SEGMENT_FAILED");
                }
            }
            finally
            {
                if (requestSlot) requests.Release();
                if (reduced) afterLimit.Release();
            }
            await Task.Delay(200 * (1 << attempt) + Random.Shared.Next(100), token);
        }
    }

    private static void Extend(ref long target, long value)
    {
        while (true)
        {
            long current = Interlocked.Read(ref target);
            if (current >= value || Interlocked.CompareExchange(ref target, value, current) == current) return;
        }
    }

    private void Validate(Uri uri)
    {
        if (!uri.IsAbsoluteUri || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment) || !allowedUri(uri))
            throw new ClipFailure("확인된 다운로드 서버 범위를 벗어난 주소입니다.", "BAD_REDIRECT");
    }

    private static async Task<(string, Uri)> ReadPlaylistAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(stream, buffer, 1_048_576, token);
        try { return (new UTF8Encoding(false, true).GetString(buffer.ToArray()), response.RequestMessage!.RequestUri!); }
        catch (DecoderFallbackException) { throw new ClipFailure("재생 목록 문자 인코딩이 올바르지 않습니다.", "PLAYLIST_INVALID"); }
    }

    private static async Task<bool> WriteAsync(HttpResponseMessage response, string path, long limit, bool? initializer,
        CancellationToken token)
    {
        if (response.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true ||
            response.Content.Headers.ContentLength > limit)
            throw new ClipFailure("영상 서버가 유효한 미디어를 반환하지 않았습니다.", "SEGMENT_FAILED");
        string partial = path + ".part";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await CopyLimitedAsync(source, output, limit, token);
                if (response.Content.Headers.ContentLength is long expected && output.Length != expected)
                    throw new EndOfStreamException();
            }
            CheckBoxes(partial, initializer);
            File.Move(partial, path);
            return true;
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    private static void CheckBoxes(string path, bool? initializer)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[16];
        var types = new HashSet<string>(StringComparer.Ordinal);
        for (int boxes = 0; stream.Position < stream.Length && boxes < 100_000; boxes++)
        {
            long start = stream.Position;
            if (stream.Length - start < 8) throw InvalidBox();
            stream.ReadExactly(header[..8]);
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header);
            string type = Encoding.ASCII.GetString(header[4..8]);
            int headerSize = 8;
            if (size == 1)
            {
                if (stream.Length - start < 16) throw InvalidBox();
                stream.ReadExactly(header[8..16]);
                size = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(header[8..16]);
                headerSize = 16;
            }
            if (size == 0) size = stream.Length - start;
            if (size < headerSize || size > stream.Length - start) throw InvalidBox();
            types.Add(type);
            stream.Position = start + size;
        }
        bool valid = initializer switch
        {
            true => types.Contains("ftyp") && types.Contains("moov"),
            false => types.Contains("moof") && types.Contains("mdat"),
            null => types.Contains("ftyp") && types.Contains("moov") && types.Contains("mdat")
        };
        if (!valid || stream.Position != stream.Length) throw InvalidBox();
    }

    private static ClipFailure InvalidBox() =>
        new("영상 조각의 MP4 구조가 올바르지 않습니다.", "SEGMENT_FAILED");

    private static async Task CopyLimitedAsync(Stream source, Stream output, long limit, CancellationToken token)
    {
        byte[] buffer = new byte[65536];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token)) != 0)
        {
            total += read;
            if (total > limit) throw new ClipFailure("서버 응답이 허용 크기를 넘었습니다.", "SEGMENT_FAILED");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
        }
        if (total == 0) throw new ClipFailure("서버가 빈 미디어를 반환했습니다.", "SEGMENT_FAILED");
    }

    private static string SegmentName(int i) => $"fragment-{i:D5}.mp4";
    private static string LocalPlaylist(HlsPlaylist playlist)
    {
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        text.AppendLine($"#EXT-X-TARGETDURATION:{(int)Math.Ceiling(playlist.Segments.Max(x => x.Duration))}");
        text.AppendLine($"#EXT-X-MEDIA-SEQUENCE:{playlist.Sequence}");
        text.AppendLine($"#EXT-X-MAP:URI=\"{SegmentName(0)}\"");
        for (int i = 0; i < playlist.Segments.Count; i++)
        {
            text.AppendLine("#EXTINF:" + playlist.Segments[i].Duration.ToString("0.#########", CultureInfo.InvariantCulture) + ",");
            text.AppendLine(SegmentName(i + 1));
        }
        return text.AppendLine("#EXT-X-ENDLIST").ToString();
    }

    private static string SafeName(string id, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return $"SOOP_{id}";
        string cleaned = new(title.Trim().Select(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c) ? '_' : c).Take(72).ToArray());
        return $"SOOP {cleaned.TrimEnd(' ', '.')} ({id})";
    }

    private static string Commit(string source, string directory, string name)
    {
        for (int i = 0; i < 1000; i++)
        {
            string file = Path.Combine(directory, name + (i == 0 ? "" : $" ({i})") + ".mp4");
            try { File.Move(source, file, false); return file; }
            catch (IOException) when (File.Exists(file) || Directory.Exists(file)) { }
        }
        throw new ClipFailure("저장 파일명을 확보하지 못했습니다.", "OUTPUT_IO_FAILED");
    }
}

