using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ReolinkManager;

public partial class CameraPanel : UserControl
{
    internal CameraInfo Camera { get; private set; } = null!;
    internal string Key => Camera.Key;
    internal string Label => Title.Text;
    internal Clip[] Clips { get; private set; } = [];
    internal DateTimeOffset? IndexTime { get; private set; }
    internal DateOnly? HistoryDay { get; private set; }
    internal Clip[] HistoryClips { get; private set; } = [];
    internal string? HistoryError { get; private set; }
    internal bool SearchingHistory { get; private set; }
    internal RecordingCalendar? Calendar { get; private set; }
    internal bool SearchingCalendar { get; private set; }
    internal string? CalendarError { get; private set; }
    internal int Frames { get; private set; }
    internal bool HasStill => _still != null;
    private BitmapImage? _still;
    private string _stillLabel = "";
    private string Folder => Path.Combine(CameraService.Root, "output", Key);
    private string Snapshot => Path.Combine(Folder, "snapshot.jpg");
    private CancellationTokenSource? _live;
    private bool _updating;
    internal bool IsBattery => Camera.Battery;
    // A configured model is authoritative. Otherwise the last response names the model.
    private string Model => Camera.Model.Length > 0 ? Camera.Model : _summary?.Type ?? "";
    internal bool IsTested => CameraService.SupportedModels.ContainsKey(Model);
    internal static string TestedModels => string.Join(", ", CameraService.SupportedModels.Keys);
    internal bool Playing => _live != null;
    private bool _fetching;
    internal bool CanStart => !Playing && !(IsBattery && (_updating || _fetching));
    internal bool CanRefresh => !_updating && !(IsBattery && (Playing || _fetching));
    internal string? RefreshError { get; private set; }
    internal Task StreamTask { get; private set; } = Task.CompletedTask;
    internal Task RefreshTask { get; private set; } = Task.CompletedTask;
    internal event Action? Changed;
    private CancellationToken _closing;
    private string? _liveError;
    internal int LiveLimit { get; set; } = 180;
    internal bool TimedOut { get; private set; }
    private bool _manualStop;
    private Summary? _summary;
    private int? _connectedSignal;
    private int? _batteryPercent;
    private WifiScan? _wifiScan;

    public CameraPanel() => InitializeComponent();

    internal void Setup(CameraInfo camera, string label, CancellationToken closing)
    {
        Camera = camera;
        Title.Text = label;
        _closing = closing;
        Update.Click += (_, _) => RefreshData();
        PlayButton.Click += (_, _) => { if (Playing) Stop(); else Start(); };
        Calendar = CameraService.CachedCalendar(Key);
        Reload();
        SyncButtons();
    }

    internal void Reload()
    {
        var summary = CameraService.Load<Summary>(Folder, "summary.json");
        _summary = summary;
        Caption.Text = Camera.Name.Length > 0 ? Camera.Name : Model;
        Untested.Visibility = IsTested ? Visibility.Collapsed : Visibility.Visible;
        Untested.ToolTip = Ui.F($"動作を確認した機種は {TestedModels} です。他の機種では一部の機能が動かない場合があります。");
        var index = CameraService.Load<RecordingIndex>(Folder, "recordings.json");
        Clips = index?.Clips ?? [];
        IndexTime = index?.End;
        foreach (var c in Clips) { c.Location = Label; c.Key = Key; }
        UpdateSignalLabel();
        ClipCount.Text = index == null ? Ui.T("一覧未取得") : Ui.F($"録画 {Clips.Length} 件");
        var storage = summary?.Storage?.FirstOrDefault();
        Details.Text = storage is { Mounted: true }
            ? Ui.F($"SD 空き {storage.Free / 1000d:0.0} / {storage.Capacity / 1000d:0.0} GB")
            : Ui.T("SD 容量未確認");
        _still = null;
        try
        {
            using var file = new FileStream(Snapshot, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = file;
            bmp.DecodePixelWidth = 1280;
            bmp.EndInit();
            bmp.Freeze();
            _still = bmp;
            _stillLabel = Ui.F($"静止画   {File.GetLastWriteTime(Snapshot):MM/dd HH:mm:ss}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            _stillLabel = Ui.T("静止画なし");
        }
        Open.IsEnabled = HasStill;
        if (!Playing) ShowStill(RefreshError ?? _liveError);
    }

    private void ShowStill(string? error = null)
    {
        Preview.Source = _still;
        Hint.Text = _still == null && error == null ? Ui.T("下の「更新」で静止画と録画一覧を取得") : "";
        var prefix = TimedOut ? Ui.T("自動停止") + "  ｜  " : "";
        State.Text = error == null ? prefix + _stillLabel : $"{error}\n{_stillLabel}";
        Badge.Background = new SolidColorBrush(error == null ? Color.FromArgb(224, 20, 47, 61) : Color.FromRgb(145, 53, 40));
    }

    private void OpenSnapshot(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Snapshot) { UseShellExecute = true }); }
        catch { MessageBox.Show(Ui.T("静止画を開けません。更新してから再度お試しください。")); }
    }

    private void SyncButtons()
    {
        Update.IsEnabled = CanRefresh;
        SettingsButton.IsEnabled = CanRefresh;
        Update.ToolTip = IsBattery && Playing ? Ui.T("電池式カメラのライブを停止してから更新してください") : Ui.T("静止画・録画一覧・機器情報を更新");
        Update.Content = _updating ? Ui.T("更新中") : Ui.T("更新");
        PlayButton.IsEnabled = CanStart || (_live != null && !_live.IsCancellationRequested);
        PlayButton.Content = Playing ? (_live!.IsCancellationRequested ? Ui.T("停止中") : Ui.T("■ 停止")) :
            IsBattery ? Ui.T("▶ 3分ライブ") : Ui.T("▶ ライブ");
        Changed?.Invoke();
    }

    internal void RefreshData()
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        RefreshTask = UpdateDataAsync();
    }

    internal void SearchHistory(DateOnly day)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        RefreshTask = SearchHistoryAsync(day);
    }

    internal void SearchCalendar(DateOnly first)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        RefreshTask = UpdateCalendarAsync(first);
    }

    private async Task UpdateCalendarAsync(DateOnly first)
    {
        _updating = SearchingCalendar = true;
        CalendarError = null;
        SyncButtons();
        try
        {
            Calendar = await CameraService.SearchCalendar(Key, first, _closing);
            if (Calendar.Unavailable is { Length: > 0 } unavailable)
                CalendarError = Ui.F($"未取得 {unavailable.Length}か月");
        }
        catch (InvalidDataException e) { CalendarError = e.Message; }
        catch (Exception) { CalendarError = Ui.T("録画日を取得できませんでした"); }
        finally
        {
            _updating = SearchingCalendar = false;
            SyncButtons();
        }
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        var dialog = new SettingsWindow(this) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    internal Task<DeviceSettings> ReadSettings() => RunSettingsQuery(CameraService.ReadSettings);

    internal Task<WifiScan> ScanWifi() => RunSettingsQuery(CameraService.ScanWifi);

    internal void ApplyWifiScan(WifiScan scan)
    {
        _wifiScan = scan;
        if (scan.ConnectedDbm is >= -127 and < 0 and not -10) _connectedSignal = scan.ConnectedDbm;
        UpdateSignalLabel();
    }

    internal void ApplySettingsSignal(DeviceSettings settings)
    {
        if (settings.Values.TryGetValue("signal", out var signal) && signal.ValueKind == JsonValueKind.Number
            && signal.TryGetInt32(out int dbm) && dbm is >= -127 and < 0 && (!IsBattery || dbm != -10))
            _connectedSignal = dbm;
        if (settings.Values.TryGetValue("battery", out var battery) && battery.ValueKind == JsonValueKind.Number
            && battery.TryGetInt32(out int percent) && percent is >= 0 and <= 100)
            _batteryPercent = percent;
        UpdateSignalLabel();
    }

    private void UpdateSignalLabel()
    {
        int? measured = _connectedSignal ?? _summary?.Signal;
        var signal = CameraService.SignalText(IsBattery, measured);
        if (!IsBattery) { Signal.Text = signal; return; }
        if ((measured is null or < -127 or >= 0 or -10) && _wifiScan?.Range is { } scanRange)
            signal = Ui.F($"周辺 {scanRange}");
        int? battery = _batteryPercent ?? _summary?.Battery;
        var power = battery is int percent ? $"{percent}%" : Ui.T("未取得");
        Signal.Text = Ui.F($"Wi-Fi {signal}　電池 {power}");
    }

    private Task<T> RunSettingsQuery<T>(Func<string, CancellationToken, Task<T>> read)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) throw new InvalidOperationException(Ui.T("カメラは使用中です"));
        var task = ReadSettingsAsync(read);
        // MainWindow waits for panel work during shutdown. The settings dialog owns error presentation.
        RefreshTask = task.ContinueWith(_ => { }, TaskScheduler.Default);
        return task;
    }

    private async Task<T> ReadSettingsAsync<T>(Func<string, CancellationToken, Task<T>> read)
    {
        _updating = true;
        SyncButtons();
        try { return await read(Key, _closing); }
        finally
        {
            _updating = false;
            SyncButtons();
        }
    }

    private async Task SearchHistoryAsync(DateOnly day)
    {
        _updating = SearchingHistory = true;
        HistoryDay = day;
        HistoryClips = [];
        HistoryError = null;
        SyncButtons();
        try
        {
            HistoryClips = await CameraService.SearchDay(Key, day, _closing);
            foreach (var clip in HistoryClips)
            {
                clip.Location = Label;
                clip.Key = Key;
                clip.RecordingDay = day;
            }
        }
        catch (InvalidDataException e) { HistoryError = e.Message; }
        catch (Exception) { HistoryError = Ui.T("指定日の録画を検索できませんでした"); }
        finally
        {
            _updating = SearchingHistory = false;
            SyncButtons();
        }
    }

    internal async Task<string> Download(Clip clip, bool main, Action<int> progress, CancellationToken token)
    {
        _fetching = true;
        SyncButtons();
        try
        {
            if (IsBattery && Playing) Stop();
            if (IsBattery) await Task.WhenAll(StreamTask, RefreshTask).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return await CameraService.Download(clip, main, progress, token);
        }
        finally
        {
            _fetching = false;
            SyncButtons();
        }
    }

    private async Task UpdateDataAsync()
    {
        _updating = true;
        TimedOut = false;
        RefreshError = _liveError = null;
        if (!Playing) State.Text = Ui.T("更新中…");
        SyncButtons();
        try
        {
            RefreshError = await CameraService.Refresh(Key, _closing);
            // A successful camera refresh is newer than a cached connected reading.
            if (RefreshError == null) { _connectedSignal = null; _batteryPercent = null; }
            Reload();
        }
        catch { RefreshError = Ui.T("更新できませんでした"); }
        finally
        {
            _updating = false;
            if (!Playing) ShowStill(RefreshError);
            SyncButtons();
        }
    }

    internal void Start()
    {
        if (!CanStart || _closing.IsCancellationRequested) return;
        TimedOut = _manualStop = false;
        _live = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        if (IsBattery) _live.CancelAfter(TimeSpan.FromSeconds(LiveLimit));
        SyncButtons();
        StreamTask = Play(_live.Token);
    }

    internal void Stop()
    {
        _manualStop = true;
        _live?.Cancel();
        SyncButtons();
    }

    private async Task Play(CancellationToken token)
    {
        _liveError = null;
        var timer = Stopwatch.StartNew();
        Frames = 0;
        Preview.Source = null;
        Hint.Text = "";
        Badge.Background = new SolidColorBrush(Color.FromRgb(20, 47, 61));
        State.Text = Ui.T("接続中…");
        var (width, height) = CameraService.FrameSize(IsBattery);
        var video = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
        string? error = null;
        try
        {
            error = await CameraService.Play(Camera, frame => Dispatcher.Invoke(() =>
            {
                if (token.IsCancellationRequested) return;
                video.WritePixels(new Int32Rect(0, 0, width, height), frame, width * 3, 0);
                if (Frames++ == 0)
                {
                    Preview.Source = video;
                    Badge.Background = new SolidColorBrush(Color.FromRgb(0, 109, 92));
                }
                var remaining = Math.Max(0, LiveLimit - (int)timer.Elapsed.TotalSeconds);
                var suffix = IsBattery ? Ui.F($"　残り {remaining / 60}:{remaining % 60:D2}") : "";
                State.Text = Ui.F($"●  ライブ   {DateTime.Now:HH:mm:ss}{suffix}");
            }), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { error = Ui.T("映像を表示できません"); }
        finally
        {
            TimedOut = IsBattery && token.IsCancellationRequested && !_manualStop && !_closing.IsCancellationRequested;
            _live?.Dispose();
            _live = null;
            _liveError = token.IsCancellationRequested ? null : error;
            ShowStill(_liveError ?? RefreshError);
            SyncButtons();
        }
    }
}
