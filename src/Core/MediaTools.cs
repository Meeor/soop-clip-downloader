using System.Diagnostics;
using System.Text.Json;
using System.Globalization;

namespace Soop;

public sealed record MediaTools(string FFmpeg, string FFprobe)
{
    public Task<string> RemuxAsync(string playlist, string output, CancellationToken token) =>
        RunAsync(FFmpeg, ["-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file",
            "-allowed_extensions", "mp4,m3u8", "-i", playlist, "-map", "0:v:0", "-map", "0:a:0?",
            "-c", "copy", "-movflags", "+faststart", "-n", output], "REMUX_FAILED", token);

    public Task<string> TrimAsync(string input, string output, double seconds, CancellationToken token) =>
        RunAsync(FFmpeg, ["-nostdin", "-v", "error", "-xerror", "-protocol_whitelist", "file",
            "-ss", seconds.ToString("0.######", CultureInfo.InvariantCulture), "-i", input, "-map", "0:v:0", "-map", "0:a:0?",
            "-c", "copy", "-avoid_negative_ts", "disabled", "-use_editlist", "1", "-movflags", "+faststart", "-n", output],
            "REMUX_FAILED", token);

    public async Task<(int Width, int Height, double Duration)> VerifyAsync(string output, double? expectedLength,
        bool audioRequired, CancellationToken token)
    {
        string result = await RunAsync(FFprobe, ["-v", "error", "-protocol_whitelist", "file", "-show_entries",
            "format=format_name,duration:stream=codec_type,codec_tag_string,width,height", "-of", "json", output],
            "MEDIA_VERIFY_FAILED", token);
        using var data = JsonDocument.Parse(result);
        var format = data.RootElement.GetProperty("format");
        var streams = data.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var videos = streams.Where(x => x.GetProperty("codec_type").GetString() == "video").ToArray();
        if (!(format.GetProperty("format_name").GetString() ?? "").Split(',').Contains("mp4") ||
            videos.Length != 1 || streams.Any(x => x.GetProperty("codec_tag_string").GetString() is "encv" or "enca") ||
            (audioRequired && !streams.Any(x => x.GetProperty("codec_type").GetString() == "audio")) ||
            !double.TryParse(format.GetProperty("duration").GetString(), CultureInfo.InvariantCulture, out double length) ||
            !double.IsFinite(length) || length <= 0 ||
            (expectedLength.HasValue && Math.Abs(length - expectedLength.Value) > Math.Max(.5, .01 * expectedLength.Value)))
            throw new ClipFailure("저장된 MP4의 재생 길이 또는 트랙이 예상과 다릅니다.", "MEDIA_VERIFY_FAILED");
        return (videos[0].GetProperty("width").GetInt32(), videos[0].GetProperty("height").GetInt32(), length);
    }

    private static async Task<string> RunAsync(string executable, string[] arguments, string code, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var start = new ProcessStartInfo(executable)
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new ClipFailure("미디어 도구를 실행하지 못했습니다.", "MEDIA_TOOL_MISSING");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            token.ThrowIfCancellationRequested();
            throw new ClipFailure("미디어 처리 시간이 초과됐습니다.", code);
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(await stderr))
            throw new ClipFailure(code == "REMUX_FAILED" ? "MP4 구성에 실패했습니다." : "저장된 MP4를 검증하지 못했습니다.", code);
        return await stdout;
    }
}

