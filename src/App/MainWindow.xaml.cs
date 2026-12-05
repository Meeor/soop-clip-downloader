using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Soop;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ClipLink> collected = [];
    private readonly ObservableCollection<Job> jobs = [];
    private readonly ClipConcurrency running = new();
    private readonly LinkedList<Job> pending = new();
    private readonly HashSet<string> busyIds = new(StringComparer.Ordinal);
    private readonly DispatcherTimer settingsTimer = new() { Interval = TimeSpan.FromMilliseconds(420) };
    private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });
    private readonly Transfer transfer;
    private readonly SoopPlaybackLookup lookup;
    private Settings settings = Settings.Load();
    private HwndSource? source;
    private bool listening, ready, submitting, pumping, closing, closed;
    private int completed, failed, canceled, clipboardGeneration;
    private uint lastSequence;

    public MainWindow()
    {
        InitializeComponent();
        lookup = new(http);
        transfer = new(http, SoopPlaybackLookup.IsPlaybackResource, EmbeddedTools.ResolveAsync);
        JobsGrid.ItemsSource = jobs;
        CollectedList.ItemsSource = collected;
        collected.CollectionChanged += (_, _) => CollectedCount.Text = $"수집된 클립 {collected.Count}개";
        CollectedCount.Text = "수집된 클립 0개";
        Direct.IsChecked = settings.Direct;
        ParallelMode.IsChecked = settings.Parallel;
        KeepBeginning.IsChecked = settings.KeepBeginning;
        DirectoryBox.Text = settings.Output ?? Settings.DefaultFolder();
        QualityBox.SelectedIndex = Math.Clamp(settings.Quality, 0, 3);
        settingsTimer.Tick += (_, _) => { settingsTimer.Stop(); Save(); };
        SourceInitialized += (_, _) =>
        {
            source = (HwndSource?)PresentationSource.FromVisual(this);
            source?.AddHook(WindowMessage);
            ready = true;
            _ = ShowModeAsync();
            string directory = DirectoryBox.Text;
            _ = Task.Run(() => RemoveOldStaging(directory));
        };
        Closing += OnClosing;
        UpdateSummary();
    }

    private bool FromClipboard => Direct.IsChecked != true;
    private bool IsParallel => ParallelMode.IsChecked == true;

    private async void ModeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || closing) return;
        await ShowModeAsync();
        ScheduleSave();
    }

    private async Task ShowModeAsync()
    {
        bool collect = FromClipboard && IsParallel;
        Single.Visibility = !FromClipboard && !IsParallel ? Visibility.Visible : Visibility.Collapsed;
        Multi.Visibility = !FromClipboard && IsParallel ? Visibility.Visible : Visibility.Collapsed;
        InputCount.Visibility = Multi.Visibility;
        Collected.Visibility = collect ? Visibility.Visible : Visibility.Collapsed;
        if (Multi.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(Multi.Text) && Single.Text.Length != 0)
            Multi.Text = Single.Text;
        if (Single.Visibility == Visibility.Visible && string.IsNullOrWhiteSpace(Single.Text) && Multi.Text.Length != 0)
            Single.Text = Multi.Text.Split('\n')[0].TrimEnd('\r');
        ModeHelp.Text = (FromClipboard, IsParallel) switch
        {
            (true, false) => "클립 주소를 복사한 뒤 ‘링크 다운로드’를 누르세요.",
            (false, false) => "SOOP 클립 링크 한 개를 입력하세요.",
            (false, true) => "링크를 한 줄씩 입력하거나 엑셀 셀을 붙여넣으세요. 붙여넣을 때는 SOOP 링크만 들어갑니다.",
            _ => "클립보드 링크 수집 중 · SOOP 링크를 복사하면 아래 목록에 추가됩니다."
        };
        if (source is null || collect == listening) return;
        if (!collect) { StopListening(); return; }
        listening = AddClipboardFormatListener(source.Handle);
        if (!listening)
        {
            ModeHelp.Text = "클립보드 수집을 시작하지 못했습니다. 직접 입력을 이용하세요.";
            return;
        }
        lastSequence = GetClipboardSequenceNumber();
        await CollectAsync(++clipboardGeneration);
    }

    private void StopListening()
    {
        clipboardGeneration++;
        if (listening && source is not null) RemoveClipboardFormatListener(source.Handle);
        listening = false;
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam, ref bool handled)
    {
        if (message != 0x031D || !listening) return IntPtr.Zero;
        uint sequence = GetClipboardSequenceNumber();
        if (sequence != lastSequence)
        {
            lastSequence = sequence;
            _ = CollectAsync(++clipboardGeneration);
        }
        return IntPtr.Zero;
    }

    private async Task CollectAsync(int generation)
    {
        string? input = await ReadClipboardAsync(() => listening && clipboardGeneration == generation);
        if (!listening || clipboardGeneration != generation || input is null) return;
        var ids = collected.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var clip in ClipLinks.Parse(input))
            if (ids.Add(clip.Id)) collected.Add(clip);
    }

    private static async Task<string?> ReadClipboardAsync(Func<bool> stillReading)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!stillReading()) return null;
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
            catch (ExternalException) { await Task.Delay(30 * (attempt + 1)); }
        }
        return null;
    }

    private void UpdateInputCount(object sender, TextChangedEventArgs e)
    {
        var (links, duplicates, invalid) = Analyze(Multi.Text);
        InputCount.Text = $"유효 링크 {links.Length}개 · 중복 {duplicates}개 · 잘못된 줄 {invalid}개";
    }

    private void PasteIntoMulti(object sender, DataObjectPastingEventArgs e)
    {
        IReadOnlyList<ClipLink> links;
        try
        {
            var text = e.SourceDataObject.GetData(DataFormats.UnicodeText, true) as string;
            var html = e.SourceDataObject.GetData(DataFormats.Html, false) as string;
            links = ClipLinks.ParseClipboard(text, html);
        }
        catch (ExternalException)
        {
            e.CancelCommand();
            Notice.Text = "클립보드를 읽지 못했습니다. 다시 시도해 주세요.";
            return;
        }
        if (links.Count == 0)
        {
            e.CancelCommand();
            Notice.Text = "붙여넣을 SOOP 클립 또는 Catch 링크가 없습니다.";
            return;
        }

        string replacement = string.Join(Environment.NewLine, links.Select(link => link.Uri.OriginalString));
        int start = Multi.SelectionStart;
        int end = start + Multi.SelectionLength;
        if (start > 0 && Multi.Text[start - 1] is not ('\r' or '\n'))
            replacement = Environment.NewLine + replacement;
        if (end < Multi.Text.Length && Multi.Text[end] is not ('\r' or '\n'))
            replacement += Environment.NewLine;

        e.DataObject = new DataObject(DataFormats.UnicodeText, replacement);
        e.FormatToApply = DataFormats.UnicodeText;
        Notice.Text = $"SOOP 링크 {links.Count}개를 붙여넣었습니다.";
    }

    private static (ClipLink[] Links, int Duplicates, int Invalid) Analyze(string input)
    {
        var parsed = ClipLinks.Parse(input);
        var links = parsed.DistinctBy(x => x.Id).ToArray();
        int invalid = input.Split('\n').Count(line => !string.IsNullOrWhiteSpace(line) && ClipLinks.Parse(line).Count == 0);
        return (links, parsed.Count - links.Length, invalid);
    }

    private async void Submit(object sender, RoutedEventArgs e)
    {
        if (submitting || closing) return;
        submitting = true;
        try
        {
            bool clipboard = FromClipboard;
            bool parallel = IsParallel;
            IReadOnlyList<ClipLink> candidates;
            string inputNote = "";
            if (clipboard && parallel) candidates = collected.ToArray();
            else if (!clipboard && parallel)
            {
                var analysis = Analyze(Multi.Text);
                candidates = analysis.Links;
                inputNote = $"중복 {analysis.Duplicates}개, 잘못된 줄 {analysis.Invalid}개 제외. ";
            }
            else
            {
                string? value = clipboard ? await ReadClipboardAsync(() => !closing && FromClipboard && !IsParallel) : Single.Text;
                if (closing || clipboard != FromClipboard || parallel != IsParallel) return;
                if (value is null) { Notice.Text = "클립보드를 읽지 못했습니다. 다시 시도해 주세요."; return; }
                candidates = ClipLinks.Parse(value);
                if (!clipboard && candidates.Count > 1) { Notice.Text = "여러 링크는 병렬 다운로드를 켜고 입력하세요."; return; }
                if (clipboard && candidates.Count > 1)
                {
                    candidates = [candidates[^1]];
                    inputNote = "클립보드의 마지막 링크를 선택했습니다. ";
                }
            }
            if (candidates.Count == 0)
            {
                Notice.Text = clipboard && !parallel
                    ? "클립보드에 SOOP 클립 링크가 없습니다. 링크를 복사한 뒤 다시 시도해 주세요."
                    : "다운로드할 클립 링크가 없습니다.";
                return;
            }
            if (DirectoryBox.Text.Trim().Length == 0) { Notice.Text = "저장 폴더를 선택하세요."; return; }
            string directory = Path.GetFullPath(DirectoryBox.Text.Trim());
            var options = new DownloadSettings(directory, (Quality)Math.Clamp(QualityBox.SelectedIndex, 0, 3),
                settings.Segments, KeepBeginning.IsChecked == true);
            int added = 0;
            var batch = Guid.NewGuid();
            foreach (var clip in candidates)
            {
                if (!Enqueue(new Job(clip, options, parallel, batch))) continue;
                added++;
                if (clipboard && parallel) collected.Remove(clip);
            }
            Notice.Text = $"{inputNote}{added}개 등록 · 대기 또는 진행 중인 중복 {candidates.Count - added}개 제외";
            Pump();
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Notice.Text = "저장 폴더 경로를 확인해 주세요.";
        }
        finally { submitting = false; }
    }

    private bool Enqueue(Job job)
    {
        if (!busyIds.Add(job.Clip.Id)) return false;
        jobs.Add(job);
        pending.AddLast(job);
        return true;
    }

    private void Pump()
    {
        if (closing) { UpdateSummary(); return; }
        if (pumping) return;
        pumping = true;
        try
        {
            while (running.CanStart(true, settings.Clips))
            {
                var next = pending.First;
                while (next is not null && !running.CanStart(next.Value.Parallel, settings.Clips))
                    next = next.Next;
                if (next is null) break;
                Job job = next.Value;
                pending.Remove(next);
                running.Start(job.Parallel);
                _ = RunAsync(job);
            }
        }
        finally
        {
            pumping = false;
            UpdateSummary();
        }
    }

    private async Task RunAsync(Job job)
    {
        try
        {
            job.Status = "재생 주소 조회 중";
            var started = Stopwatch.GetTimestamp();
            var token = job.Cancel.Token;
            var playback = await lookup.FindAsync(job.Clip, token);
            job.LookupTime = $"{Math.Max(1, (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds))} ms";
            job.PlaybackAddress = playback.DisplayUri;
            if (playback.Title is not null) job.Title = playback.Title;
            var source = new MediaSource(playback.MasterUri, AudioRequired: playback.AudioRequired, Title: playback.Title);
            UpdateSelected();
            var progress = new Progress<TransferUpdate>(update =>
            {
                if (!job.Busy) return;
                job.Status = update.Status;
                job.Progress = update.Progress;
                job.Speed = update.Speed;
                job.Quality = update.Quality ?? job.Quality;
            });
            var result = await Task.Run(() => transfer.RunAsync(job.Clip, source, job.Options, progress, token), token);
            job.Result = result.Path;
            job.Quality = result.Quality;
            job.State = JobState.Completed;
        }
        catch (OperationCanceledException) { job.State = JobState.Canceled; }
        catch (ClipFailure e)
        {
            job.Message = e.Message;
            job.State = e.Code == "DOWNLOAD_DENIED" ? JobState.Denied : JobState.Failed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            job.Message = "저장 폴더의 권한과 남은 공간을 확인하세요.";
            job.State = JobState.Failed;
        }
        catch (Exception)
        {
            job.Message = job.PlaybackAddress is null
                ? "재생 주소를 조회하지 못했습니다. SOOP 접속 상태를 확인하세요."
                : "다운로드를 완료하지 못했습니다. 네트워크와 저장 폴더를 확인하세요.";
            job.State = JobState.Failed;
        }
        finally
        {
            job.Cancel.Dispose();
            job.Status = job.State switch
            {
                JobState.Completed => "완료", JobState.Canceled => "취소",
                JobState.Denied => "다운로드 거부", _ => "실패"
            };
            job.Speed = "—";
            running.Finish(job.Parallel);
            RecordTerminalState(job);
            UpdateSelected();
            Pump();
            if (closing && running.Active == 0) _ = Dispatcher.BeginInvoke(Close);
        }
    }

    private void RemoveCollected(object sender, RoutedEventArgs e)
    {
        if (CollectedList.SelectedItem is ClipLink clip) collected.Remove(clip);
    }
    private void ClearCollected(object sender, RoutedEventArgs e) => collected.Clear();
    private void JobSelected(object sender, SelectionChangedEventArgs e) => UpdateSelected();
    private void UpdateSelected()
    {
        if (JobAction is null || JobsGrid is null) return;
        var job = JobsGrid.SelectedItem as Job;
        Details.Text = job?.Result ?? (job?.PlaybackAddress is string address
            ? $"{job.Message}  {address}".Trim() : job?.Message ?? "");
        JobAction.IsEnabled = job is not null && job.State != JobState.Denied;
        JobAction.Content = job is null || job.Busy ? "작업 취소" : job.State == JobState.Completed ? "파일 열기" : "재시도";
    }

    private void SelectedAction(object sender, RoutedEventArgs e)
    {
        if (JobsGrid.SelectedItem is not Job job) return;
        if (job.State == JobState.Denied) return;
        if (job.Busy)
        {
            job.Cancel.Cancel();
            if (job.Status == "대기")
            {
                job.State = JobState.Canceled;
                job.Status = "취소";
                job.Cancel.Dispose();
                pending.Remove(job);
                RecordTerminalState(job);
            }
        }
        else if (job.Result is string file) Launch(file);
        else if (Enqueue(new Job(job.Clip, job.Options, job.Parallel, Guid.NewGuid()))) Pump();
        UpdateSelected();
        UpdateSummary();
    }

    private void ClearCompleted(object sender, RoutedEventArgs e)
    {
        foreach (var job in jobs.Where(x => x.State == JobState.Completed).ToArray()) jobs.Remove(job);
        completed = 0;
        UpdateSummary();
    }

    private void RecordTerminalState(Job job)
    {
        busyIds.Remove(job.Clip.Id);
        switch (job.State)
        {
            case JobState.Completed: completed++; break;
            case JobState.Canceled: canceled++; break;
            case JobState.Failed or JobState.Denied: failed++; break;
        }
    }

    private void UpdateSummary()
    {
        Summary.Text = $"대기 {pending.Count} · 진행 {running.Active} · 완료 {completed} · 실패 {failed} · 취소 {canceled}";
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "클립 저장 폴더" };
        if (Directory.Exists(DirectoryBox.Text)) dialog.InitialDirectory = DirectoryBox.Text;
        if (dialog.ShowDialog(this) == true) DirectoryBox.Text = dialog.FolderName;
    }

    private void OpenOutput(object sender, RoutedEventArgs e)
    {
        try
        {
            string directory = (JobsGrid.SelectedItem as Job)?.Result is string path
                ? Path.GetDirectoryName(path)! : DirectoryBox.Text.Trim();
            if (directory.Length == 0) { Notice.Text = "저장 폴더를 선택하세요."; return; }
            Directory.CreateDirectory(directory);
            Launch(directory);
        }
        catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Notice.Text = "저장 폴더를 열 수 없습니다."; }
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        ComboBox clips = AddCount(panel, "동시 클립 수", settings.Clips, ClipConcurrency.Maximum);
        ComboBox segments = AddCount(panel, "클립당 동시 조각 수", settings.Segments, 4);
        var notices = new TextBlock {
            Text = "비공식 앱 · FFmpeg 및 ffprobe 사용(GPL v3 이상)",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 8)
        };
        panel.Children.Add(notices);
        var dialog = new Window { Owner = this, Title = "설정", Width = 385, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var save = new Button { Content = "저장", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(save);
        save.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return;
        settings = settings with { Clips = clips.SelectedIndex + 1, Segments = segments.SelectedIndex + 1 };
        Save();
        Pump();
    }

    private static ComboBox AddCount(Panel panel, string label, int value, int max)
    {
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 6, 0, 4) });
        var combo = new ComboBox { ItemsSource = Enumerable.Range(1, max), SelectedIndex = Math.Clamp(value, 1, max) - 1 };
        System.Windows.Automation.AutomationProperties.SetName(combo, label);
        panel.Children.Add(combo);
        return combo;
    }

    private void Launch(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (Exception e) when (e is Win32Exception or ArgumentException) { Notice.Text = "파일 또는 폴더를 열 수 없습니다."; }
    }

    private void StoreSettings(object sender, RoutedEventArgs e) { if (ready) ScheduleSave(); }
    private void ScheduleSave() { settingsTimer.Stop(); settingsTimer.Start(); }
    private void Save()
    {
        settings = settings with { Direct = !FromClipboard, Parallel = IsParallel, Output = DirectoryBox.Text,
            Quality = QualityBox.SelectedIndex, KeepBeginning = KeepBeginning.IsChecked == true };
        try { settings.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Notice.Text = "로컬 설정을 저장하지 못했습니다."; }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closed) return;
        if (!closing)
        {
            closing = true;
            StopListening();
            foreach (var job in pending.Where(job => job.Busy))
            {
                job.Cancel.Cancel();
                job.Cancel.Dispose();
                job.State = JobState.Canceled;
                job.Status = "취소";
                RecordTerminalState(job);
            }
            pending.Clear();
            foreach (var job in jobs.Where(job => job.Busy)) job.Cancel.Cancel();
        }
        if (running.Active > 0) { e.Cancel = true; return; }
        closed = true;
        source?.RemoveHook(WindowMessage);
        settingsTimer.Stop();
        Save();
        http.Dispose();
    }

    private static void RemoveOldStaging(string output)
    {
        try
        {
            foreach (string path in Directory.EnumerateDirectories(output, ".soopclip-work-*"))
            {
                if (!Guid.TryParseExact(Path.GetFileName(path)[15..], "N", out _) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-2)) continue;
                // Only clean known generated files. Preserve folders containing anything else.
                bool removable = !Directory.EnumerateDirectories(path).Any() &&
                    Directory.EnumerateFiles(path).All(file => System.Text.RegularExpressions.Regex.IsMatch(
                        Path.GetFileName(file), @"\A(?:fragment-\d{5}\.mp4(?:\.part)?|local\.m3u8|(?:output|trimmed)\.partial\.mp4(?:\.part)?)\z"));
                if (removable) Directory.Delete(path, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    [DllImport("user32.dll")] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
}

internal enum JobState { Active, Completed, Canceled, Failed, Denied }
internal sealed class Job(ClipLink clip, DownloadSettings options, bool parallel, Guid batch) : INotifyPropertyChanged
{
    public ClipLink Clip { get; } = clip;
    public DownloadSettings Options { get; } = options;
    public bool Parallel { get; } = parallel;
    public Guid Batch { get; } = batch;
    public CancellationTokenSource Cancel { get; } = new();
    public JobState State { get; set; }
    public bool Busy => State == JobState.Active;
    public string? Result { get; set; }
    public string? Message { get; set; }
    public string? PlaybackAddress { get; set; }
    private string title = $"SOOP {(clip.IsCatch ? "캐치" : "클립")} {clip.Id}", status = "대기", quality = "—",
        lookupTime = "—", progress = "—", speed = "—";
    public string Title { get => title; set => Set(ref title, value); }
    public string Status { get => status; set => Set(ref status, value); }
    public string Quality { get => quality; set => Set(ref quality, value); }
    public string Progress { get => progress; set => Set(ref progress, value); }
    public string Speed { get => speed; set => Set(ref speed, value); }
    public string LookupTime { get => lookupTime; set => Set(ref lookupTime, value); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set(ref string field, string value, [CallerMemberName] string? property = null)
    {
        if (field == value) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

