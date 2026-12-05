using Soop;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static class Integration
{
    internal static async Task<List<(bool Passed, string Message)>> RunAsync(string mediaDirectory)
    {
        var results = new List<(bool, string)>();
        string root = Path.Combine(Path.GetTempPath(), $"SOOP 통합 검증 {Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var tools = new MediaTools(Path.Combine(mediaDirectory, "ffmpeg.exe"), Path.Combine(mediaDirectory, "ffprobe.exe"));
        try
        {
            await MakeFixtureAsync(root, tools.FFmpeg);
            using var server = new FixtureServer(root);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            Transfer engine = new(http, uri => uri.IsLoopback && uri.Port == server.Uri.Port && uri.Scheme == "http",
                _ => Task.FromResult(tools));
            var clip = ClipLinks.Parse("https://vod.sooplive.com/player/12345")[0];
            var source = new MediaSource(new Uri(server.Uri, "master.m3u8"), AudioRequired: true);
            var progress = new Progress<TransferUpdate>();

            await Check("Master, sequential HTTP, muxed audio and decode", async () =>
            {
                var run = await Download(source, 1);
                Require(server.Peak == 1);
                Require(run.Result.Quality == "180p");
                Require(await Decode(run.Result.Path) == 0);
                Console.WriteLine($"Serial timing: {run.Elapsed:F0} ms, peak {server.Peak}");
            });
            await Check("Parallel HTTP, order and no-overwrite output", async () =>
            {
                server.ResetPeak();
                var run = await Download(source, 4);
                Require(server.Peak is >= 2 and <= 4);
                Require(run.Result.Path.EndsWith(" (1).mp4"));
                Require(await Decode(run.Result.Path) == 0);
                Console.WriteLine($"Parallel timing: {run.Elapsed:F0} ms, peak {server.Peak}");
            });
            await Check("503 retries the affected segment", async () =>
            {
                server.RetryOnce = true;
                await Download(source, 4);
                Require(server.TransientFailures == 1);
            });
            await Check("Six HLS jobs respect global cap and publish unique names", async () =>
            {
                server.ResetPeak();
                var runs = await Task.WhenAll(Enumerable.Range(0, ClipConcurrency.Maximum).Select(_ => Download(source, 4)));
                Require(server.Peak is >= 2 and <= 8);
                Require(runs.Select(run => run.Result.Path).Distinct().Count() == ClipConcurrency.Maximum);
            });
            await Check("Wrong HTTP origin refused before media access", async () =>
            {
                int before = server.RequestCount;
                await Fails(source with { Uri = new Uri("https://example.invalid/media.m3u8") }, "BAD_REDIRECT");
                Require(server.RequestCount == before);
            });
            await Check("403 blocks media and isn't retried", async () =>
            {
                int before = server.RequestCount;
                await Fails(source with { Uri = new Uri(server.Uri, "denied.m3u8") }, "DOWNLOAD_DENIED");
                Require(server.RequestCount == before + 1);
            });
            await Check("429 Retry-After observed before retrying", async () =>
            {
                long tick = Environment.TickCount64;
                await Download(source with { Uri = new Uri(server.Uri, "limited.m3u8") }, 4);
                Require(server.RateLimits == 1 && Environment.TickCount64 - tick >= 1000);
            });
            await Check("HTML payload is rejected", () =>
                Fails(source with { Uri = new Uri(server.Uri, "html.m3u8") }, "PLAYLIST_INVALID"));
            await Check("A corrupt fragment is rejected without publishing an MP4", async () =>
            {
                int completedBefore = Directory.EnumerateFiles(root, "SOOP_*.mp4").Count();
                await Fails(source with { Uri = new Uri(server.Uri, "truncated.m3u8") }, "SEGMENT_FAILED");
                Require(Directory.EnumerateFiles(root, "SOOP_*.mp4").Count() == completedBefore);
            });
            await Check("Direct MP4 route and verification", async () =>
            {
                var run = await Download(source with { Uri = new Uri(server.Uri, "direct.mp4"), Direct = true }, 4);
                Require(run.Result.Quality == "직접 파일" && File.Exists(run.Result.Path));
            });
            await Check("Trim a non-keyframe offset, or keep the full clip via opt-out", async () =>
            {
                var link = ClipLinks.Parse("https://vod.sooplive.com/player/777?change_second=2.37")[0];
                var trimmed = await engine.RunAsync(link, source, new(root, Quality.Best), progress, CancellationToken.None);
                var whole = await engine.RunAsync(link, source, new(root, Quality.Best, KeepBeginning: true), progress, CancellationToken.None);
                var trimmedInfo = await tools.VerifyAsync(trimmed.Path, 3.63, true, CancellationToken.None);
                var wholeInfo = await tools.VerifyAsync(whole.Path, 6, true, CancellationToken.None);
                Require(trimmedInfo.Duration < 3.8 && wholeInfo.Duration >= 6);
                string expected = await FirstFrame(whole.Path, "2.37");
                string actual = await FirstFrame(trimmed.Path, "0");
                Require(expected == actual);
            });
            await Check("Canceled jobs release resources and staging", async () =>
            {
                using var cancel = new CancellationTokenSource(220);
                try
                {
                    await engine.RunAsync(clip, source, new(root, Quality.Best), progress, cancel.Token);
                    throw new Exception("Expected cancellation");
                }
                catch (OperationCanceledException) { }
                Require(!Directory.EnumerateDirectories(root, ".soopclip-work-*").Any());
            });

            async Task<(DownloadResult Result, double Elapsed)> Download(MediaSource input, int concurrency)
            {
                var watch = Stopwatch.StartNew();
                var result = await engine.RunAsync(clip, input, new(root, Quality.Best, concurrency), progress, CancellationToken.None);
                return (result, watch.Elapsed.TotalMilliseconds);
            }

            async Task Fails(MediaSource input, string code)
            {
                try { await Download(input, 4); }
                catch (ClipFailure e) when (e.Code == code) { return; }
                throw new Exception($"Expected {code}");
            }

            Task<int> Decode(string file) => RunAsync(tools.FFmpeg, root, "-nostdin", "-v", "error", "-xerror", "-i", file,
                "-map", "0:v:0", "-map", "0:a:0", "-f", "null", "-");

            async Task<string> FirstFrame(string file, string seconds)
            {
                string hash = Path.Combine(root, Guid.NewGuid().ToString("N") + ".md5");
                Require(await RunAsync(tools.FFmpeg, root, "-nostdin", "-v", "error", "-ss", seconds, "-i", file,
                    "-map", "0:v:0", "-frames:v", "1", "-f", "framemd5", hash) == 0);
                return (await File.ReadAllLinesAsync(hash))[^1].Split(',')[^1].Trim();
            }
        }
        catch (Exception e) { results.Add((false, "Fixture initialization: " + e.Message)); }
        finally { Directory.Delete(root, true); }
        return results;

        async Task Check(string name, Func<Task> test)
        {
            try { await test(); results.Add((true, name)); }
            catch (Exception e) { results.Add((false, name + ": " + e.Message)); }
        }
    }

    internal static async Task MakeFixtureAsync(string root, string ffmpeg)
    {
        int code = await RunAsync(ffmpeg, root, "-nostdin", "-v", "error", "-xerror", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30",
            "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-t", "6", "-c:v", "libx264", "-preset", "ultrafast",
            "-g", "30", "-c:a", "aac", "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod", "-hls_segment_type", "fmp4",
            "-hls_fmp4_init_filename", "init.mp4", "-hls_segment_filename", "segment-%02d.mp4", "local.m3u8");
        if (code != 0) throw new Exception($"FFmpeg fixture generation exited with {code}.");
        File.WriteAllText(Path.Combine(root, "master.m3u8"), "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=320x180,CODECS=\"avc1,mp4a\"\nlocal.m3u8?fixture=1\n");
        code = await RunAsync(ffmpeg, root, "-nostdin", "-v", "error", "-i", "local.m3u8", "-c", "copy", "direct.mp4");
        if (code != 0) throw new Exception($"FFmpeg direct fixture generation exited with {code}.");
    }

    private static async Task<int> RunAsync(string file, string directory, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory };
        foreach (string value in arguments) info.ArgumentList.Add(value);
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
    private static void Require(bool valid) { if (!valid) throw new Exception("Assertion failed."); }

    private sealed class FixtureServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stop = new();
        private readonly string root;
        private int inFlight, peak, requests, transient, rateLimits;
        public Uri Uri { get; }
        public bool RetryOnce { get; set; }
        public int RequestCount => Volatile.Read(ref requests);
        public int Peak => Volatile.Read(ref peak);
        public int TransientFailures => Volatile.Read(ref transient);
        public int RateLimits => Volatile.Read(ref rateLimits);

        public FixtureServer(string root)
        {
            this.root = root;
            listener.Start();
            Uri = new($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
            _ = AcceptAsync();
        }
        public void ResetPeak() => Interlocked.Exchange(ref peak, 0);

        private async Task AcceptAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested) _ = ReplyAsync(await listener.AcceptTcpClientAsync(stop.Token));
            }
            catch (OperationCanceledException) { }
            catch (SocketException) when (stop.IsCancellationRequested) { }
        }

        private async Task ReplyAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                bool fragment = false;
                try
                {
                    string? request = await reader.ReadLineAsync(stop.Token);
                    if (request is null) return;
                    while (await reader.ReadLineAsync(stop.Token) is string header && header.Length != 0) { }
                    Interlocked.Increment(ref requests);
                    string file = request.Split(' ')[1].TrimStart('/').Split('?')[0];
                    if (file == "denied.m3u8") { await Send("403 Forbidden", [], "text/plain"); return; }
                    if (file == "html.m3u8") { await Send("200 OK", "<html>not video</html>"u8.ToArray(), "text/html"); return; }
                    if (file == "truncated.m3u8")
                    {
                        string body = await File.ReadAllTextAsync(Path.Combine(root, "local.m3u8"), stop.Token);
                        await Send("200 OK", Encoding.UTF8.GetBytes(body.Replace("segment-00.mp4", "corrupt.mp4")), "application/vnd.apple.mpegurl");
                        return;
                    }
                    if (file == "corrupt.mp4") { await Send("200 OK", new byte[12], "video/mp4"); return; }
                    if (file == "limited.m3u8")
                    {
                        if (Interlocked.CompareExchange(ref rateLimits, 1, 0) == 0)
                        { await Send("429 Too Many Requests", [], "text/plain", "Retry-After: 1\r\n"); return; }
                        file = "master.m3u8";
                    }
                    if (file == "init.mp4" || file.StartsWith("segment-", StringComparison.Ordinal))
                    {
                        fragment = true;
                        int count = Interlocked.Increment(ref inFlight);
                        int old;
                        do { old = Volatile.Read(ref peak); }
                        while (count > old && Interlocked.CompareExchange(ref peak, count, old) != old);
                        await Task.Delay(file.EndsWith("00.mp4") ? 270 : 160, stop.Token);
                        if (RetryOnce && file == "segment-01.mp4" && Interlocked.CompareExchange(ref transient, 1, 0) == 0)
                        {
                            await Send("503 Service Unavailable", [], "text/plain");
                            return;
                        }
                    }
                    string path = Path.Combine(root, Path.GetFileName(file));
                    if (!File.Exists(path)) { await Send("404 Not Found", [], "text/plain"); return; }
                    await Send("200 OK", await File.ReadAllBytesAsync(path, stop.Token),
                        file.EndsWith(".mp4") ? "video/mp4" : "application/vnd.apple.mpegurl");
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
                finally { if (fragment) Interlocked.Decrement(ref inFlight); }

                async Task Send(string status, byte[] bytes, string type, string extra = "")
                {
                    string header = $"HTTP/1.1 {status}\r\nContent-Length: {bytes.Length}\r\nContent-Type: {type}\r\n{extra}Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), stop.Token);
                    await stream.WriteAsync(bytes, stop.Token);
                }
            }
        }
        public void Dispose() { stop.Cancel(); listener.Stop(); }
    }
}

