using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Soop;

internal sealed record Settings(bool Direct = false, bool Parallel = false, string? Output = null,
    int Quality = 0, int Clips = ClipConcurrency.Maximum, int Segments = 4, bool KeepBeginning = false,
    bool ClipLimitConfigured = false)
{
    private static readonly string Root =
        Environment.GetEnvironmentVariable("SOOPCLIP_PROFILE_DIR") is { } profile && Path.IsPathFullyQualified(profile)
            ? profile
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SOOPClipDownloader");
    internal static string MediaRoot => Path.Combine(Root, "media");
    private static string FileName => Path.Combine(Root, "settings.json");

    internal static Settings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName)) ?? new();
            // Older versions saved two even when the user never opened Settings.
            return !settings.ClipLimitConfigured && settings.Clips == 2
                ? settings with { Clips = ClipConcurrency.Maximum }
                : settings;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    internal void Save()
    {
        Directory.CreateDirectory(Root);
        string temporary = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this with { ClipLimitConfigured = true }));
            File.Move(temporary, FileName, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static string DefaultFolder()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        int result = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out IntPtr pointer);
        try
        {
            string? folder = result == 0 ? Marshal.PtrToStringUni(pointer) : null;
            return Path.Combine(folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), "SOOP Clips");
        }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr user, out IntPtr path);
}

internal static class EmbeddedTools
{
    private static readonly Lazy<Task<MediaTools>> Cached = new(() => Task.Run(() => ExtractTo(Settings.MediaRoot)));
    public static Task<MediaTools> ResolveAsync(CancellationToken token) => Cached.Value.WaitAsync(token);

    internal static MediaTools ExtractTo(string root)
    {
        using var source = Assembly.GetExecutingAssembly().GetManifestResourceStream("SOOP.Media.zip")
            ?? throw new ClipFailure("내장 미디어 도구가 포함된 빌드가 필요합니다.", "MEDIA_TOOL_MISSING");
        using var archive = new ZipArchive(source, ZipArchiveMode.Read);
        using var manifest = new StreamReader(archive.GetEntry("sha256.json")!.Open());
        var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(manifest.ReadToEnd())!;
        string target = Path.Combine(root, hashes["ffmpeg.exe"][..16] + "-" + hashes["ffprobe.exe"][..16]);
        Directory.CreateDirectory(target);
        foreach (string name in new[] { "ffmpeg.exe", "ffprobe.exe" })
        {
            var file = Path.Combine(target, name);
            string expected = hashes[name];
            if (Matches(file, expected)) continue;
            string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                archive.GetEntry(name)!.ExtractToFile(temporary);
                if (!Matches(temporary, expected))
                    throw new ClipFailure("내장 미디어 도구의 파일 확인에 실패했습니다.", "MEDIA_TOOL_MISSING");
                try { File.Move(temporary, file, true); }
                catch (IOException) when (Matches(file, expected)) { }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return new(Path.Combine(target, "ffmpeg.exe"), Path.Combine(target, "ffprobe.exe"));
    }

    private static bool Matches(string file, string expected)
    {
        if (!File.Exists(file)) return false;
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}

