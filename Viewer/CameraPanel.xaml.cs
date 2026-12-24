using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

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
    private DateTime? _stillTime;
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
    private int _fetching; // Playing and saving can fetch from a wired camera at the same time.
    private Task _saving = Task.CompletedTask;
    internal bool CanStart => !Playing && !(IsBattery && (_updating || _fetching > 0));
    internal bool CanRefresh => !_updating && !(IsBattery && (Playing || _fetching > 0));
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
    private readonly DispatcherTimer _wakeTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Stopwatch? _waking;
    private string _wakeStage = "";
    private string _afterWake = "";
    // While a battery camera is being woken: what to show, with the seconds waited so far. Other windows show it too.
    internal string? WakeText { get; private set; }
    // The text of the Wi-Fi and battery line, for checks.
    internal string SignalLine { get; private set; } = "";
    private sealed record SignalReading(int Dbm, DateTimeOffset At);
    private string SignalFile => Path.Combine(Folder, "signal.json");
    private static readonly Brush GoodSignal = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
    private static readonly Brush FairSignal = new SolidColorBrush(Color.FromRgb(0x9A, 0x5B, 0x00));
    private static readonly Brush WeakSignal = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));

    public CameraPanel()
    {
        InitializeComponent();
        _wakeTimer.Tick += (_, _) => ShowWake();
    }

    internal void Setup(CameraInfo camera, string label, CancellationToken closing)
    {
        Camera = camera;
        Title.Text = label;
        _closing = closing;
        // A wired camera's card updates only its snapshot. A battery camera's card updates everything at once,
        // because waking it again later costs time and battery.
        Update.Click += (_, _) => RefreshData(stillOnly: !IsBattery);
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
        ClipCount.Text = index == null ? Ui.T("一覧未取得")
            : RefreshError != null ? Ui.F($"録画 {Clips.Length} 件（前回）") : Ui.F($"録画 {Clips.Length} 件");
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
            _stillTime = File.GetLastWriteTime(Snapshot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            _stillTime = null;
        }
        Open.IsEnabled = HasStill;
        if (!Playing) ShowStill(RefreshError ?? _liveError);
    }

    private void ShowStill(string? error = null)
    {
        Spin(false);
        Preview.Source = _still;
        Hint.Text = _still == null && error == null ? Ui.T("下の「静止画を更新」で取得") : "";
        var prefix = TimedOut ? Ui.T("自動停止") + "  ｜  " : "";
        // After a failed update the picture is the earlier one, so say so.
        var label = _stillTime is not DateTime time ? Ui.T("静止画なし")
            : error == null ? Ui.F($"静止画   {time:MM/dd HH:mm:ss}") : Ui.F($"前回の静止画   {time:MM/dd HH:mm:ss}");
        State.Text = error == null ? prefix + label : $"{error}\n{label}";
        Badge.Background = new SolidColorBrush(error == null ? Color.FromArgb(224, 20, 47, 61) : Color.FromRgb(145, 53, 40));
    }

    private void OpenSnapshot(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(Snapshot) { UseShellExecute = true }); }
        catch { MessageBox.Show(Ui.T("静止画を開けません。更新してから再度お試しください。")); }
    }

    private void Spin(bool on)
    {
        if (on == (Spinner.Visibility == Visibility.Visible)) return;
        Spinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        SpinnerTurn.BeginAnimation(RotateTransform.AngleProperty,
            on ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    private void ShowBusy(string text)
    {
        Spin(true);
        State.Text = text;
        Badge.Background = new SolidColorBrush(Color.FromRgb(20, 47, 61));
    }

    /// <summary>Shows how long the app has waited for a sleeping battery camera, every second, until it connects.
    /// Returns the handler for the stages that camera.py reports, or null for a wired camera.</summary>
    private Action<string>? BeginWake(string afterWake)
    {
        if (!IsBattery) return null;
        _waking = Stopwatch.StartNew();
        _wakeStage = "connecting";
        _afterWake = afterWake;
        _wakeTimer.Start();
        ShowWake();
        return stage => Dispatcher.BeginInvoke(() =>
        {
            if (_waking == null) return;
            _wakeStage = stage;
            if (stage == "connected") EndWake(connected: true); else ShowWake();
        });
    }

    private void ShowWake()
    {
        if (_waking == null) return;
        int seconds = (int)_waking.Elapsed.TotalSeconds;
        WakeText = _wakeStage == "waiting" ? Ui.F($"接続中・省電力モードからの復帰を待っています（{seconds}秒）")
            : Ui.F($"接続を開始しています（{seconds}秒）");
        ShowBusy(WakeText);
        Changed?.Invoke();
    }

    private void EndWake(bool connected)
    {
        if (_waking == null) return;
        _waking = null;
        _wakeTimer.Stop();
        WakeText = null;
        if (connected) ShowBusy(_afterWake);
        Changed?.Invoke();
    }

    private void SyncButtons()
    {
        Update.IsEnabled = CanRefresh;
        SettingsButton.IsEnabled = CanRefresh;
        Update.ToolTip = IsBattery && Playing ? Ui.T("電池式カメラのライブを停止してから更新してください")
            : IsBattery ? Ui.T("静止画・録画一覧・機器情報をまとめて更新（電池式カメラは、起こす回数を減らすため）")
            : Ui.T("このカメラの静止画を更新");
        Update.Content = _updating ? Ui.T("更新中") : Ui.T("静止画を更新");
        PlayButton.IsEnabled = CanStart || (_live != null && !_live.IsCancellationRequested);
        PlayButton.Content = Playing ? (_live!.IsCancellationRequested ? Ui.T("停止中") : Ui.T("■ 停止")) :
            IsBattery ? Ui.T("▶ 3分ライブ") : Ui.T("▶ ライブ");
        Screen.ToolTip = IsBattery ? Ui.T("クリックで3分ライブを大きく表示。右クリックでメニュー")
            : Ui.T("クリックでライブを大きく表示。右クリックでメニュー");
        Changed?.Invoke();
    }

    /// <summary>Updates the snapshot, recordings and details, or with stillOnly just the snapshot.</summary>
    internal void RefreshData(bool stillOnly = false)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        RefreshTask = UpdateDataAsync(stillOnly);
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
            Calendar = await CameraService.SearchCalendar(Key, first, _closing, BeginWake(Ui.T("カメラが応答しました。録画日を調べています…")));
            if (Calendar.Unavailable is { Length: > 0 } unavailable)
                CalendarError = Ui.F($"未取得 {unavailable.Length}か月");
        }
        catch (InvalidDataException e) { CalendarError = e.Message; }
        catch (Exception) { CalendarError = Ui.T("録画日を取得できませんでした"); }
        finally
        {
            _updating = SearchingCalendar = false;
            FinishBusy();
        }
    }

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        var dialog = new SettingsWindow(this) { Owner = Window.GetWindow(this) };
        dialog.ShowDialog();
    }

    private void UpdateFromMenu(object sender, RoutedEventArgs e) => RefreshData(stillOnly: !IsBattery);

    private void PrepareMenu(object sender, ContextMenuEventArgs e)
    {
        MenuLive.Header = _liveWindow != null ? Ui.T("大きいライブ画面を表示") : IsBattery ? Ui.T("3分ライブを大きく開く") : Ui.T("ライブを大きく開く");
        MenuLive.IsEnabled = _liveWindow != null || Playing || CanStart;
        MenuOpen.IsEnabled = HasStill;
        MenuUpdate.IsEnabled = MenuInfo.IsEnabled = CanRefresh;
    }

    private Window? _liveWindow;
    private bool _windowStarted;

    /// <summary>Shows this card's live picture in a large window. It reuses the card's connection: a camera that
    /// is already live is not connected twice. Closing the window stops only a live view that the window started.</summary>
    private void OpenLiveWindow(object sender, RoutedEventArgs e)
    {
        if (e is MouseButtonEventArgs { ClickCount: > 1 }) return;
        if (_liveWindow != null) { _liveWindow.Activate(); return; }
        if (!Playing)
        {
            if (!CanStart || _closing.IsCancellationRequested) return;
            _windowStarted = true;
            Start();
        }
        var picture = new Image { Stretch = Stretch.Uniform };
        picture.SetBinding(Image.SourceProperty, new System.Windows.Data.Binding(nameof(Image.Source)) { Source = Preview });
        var state = new TextBlock { FontSize = 14, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        state.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = State });
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 20, 47, 61)), CornerRadius = new CornerRadius(6),
            Margin = new Thickness(14), Padding = new Thickness(12, 6, 12, 6), Child = state,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top
        };
        var screen = new Grid { Background = new SolidColorBrush(Color.FromRgb(12, 27, 34)) };
        screen.Children.Add(picture);
        screen.Children.Add(badge);
        var owner = Window.GetWindow(this);
        _liveWindow = new Window
        {
            Title = Ui.F($"{Label}　ライブ"), Content = screen, Owner = owner, Width = 1280, Height = 760,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = screen.Background
        };
        _liveWindow.KeyDown += (_, key) => { if (key.Key == System.Windows.Input.Key.Escape) _liveWindow?.Close(); };
        _liveWindow.Closed += (_, _) =>
        {
            _liveWindow = null;
            if (_windowStarted && Playing) Stop();
            _windowStarted = false;
        };
        _liveWindow.Show();
    }

    internal Task<DeviceSettings> ReadSettings(CancellationToken closed = default) =>
        RunSettingsQuery(CameraService.ReadSettings, closed, Ui.T("カメラが応答しました。機器情報を読み取っています…"));

    internal Task<WifiScan> ScanWifi(CancellationToken closed = default) =>
        RunSettingsQuery(CameraService.ScanWifi, closed, Ui.T("カメラが応答しました。電波強度を確認しています…"));

    internal void ApplyWifiScan(WifiScan scan)
    {
        _wifiScan = scan;
        if (scan.ConnectedDbm is int connected && ValidSignal(connected, IsBattery))
        {
            _connectedSignal = connected;
            RememberSignal(connected);
        }
        UpdateSignalLabel();
    }

    private static bool ValidSignal(int? dbm, bool battery) => dbm is >= -127 and < 0 && !(battery && dbm == -10);

    // The last real reading is kept with its time, so a later update without one can still show it.
    private void RememberSignal(int dbm)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(SignalFile, JsonSerializer.Serialize(new SignalReading(dbm, DateTimeOffset.Now)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static Brush SignalColor(int dbm) => dbm >= -60 ? GoodSignal : dbm >= -70 ? FairSignal : WeakSignal;

    internal void ApplySettingsSignal(DeviceSettings settings)
    {
        if (settings.Values.TryGetValue("signal", out var signal) && signal.ValueKind == JsonValueKind.Number
            && signal.TryGetInt32(out int dbm) && ValidSignal(dbm, IsBattery))
            RememberSignal((int)(_connectedSignal = dbm));
        if (settings.Values.TryGetValue("battery", out var battery) && battery.ValueKind == JsonValueKind.Number
            && battery.TryGetInt32(out int percent) && percent is >= 0 and <= 100)
            _batteryPercent = percent;
        UpdateSignalLabel();
    }

    private void UpdateSignalLabel()
    {
        // After a failed update, the saved summary is old, so its reading is shown as the last one, with its time.
        int? measured = _connectedSignal ?? (RefreshError == null ? _summary?.Signal : null);
        int? shown = ValidSignal(measured, IsBattery) ? measured : null;
        var signal = CameraService.SignalText(IsBattery, shown);
        // Without a reading from this update, show the last one with its time.
        if (shown == null && CameraService.Load<SignalReading>(Folder, "signal.json") is { } last && ValidSignal(last.Dbm, IsBattery))
        {
            shown = last.Dbm;
            signal = Ui.F($"{CameraService.SignalText(IsBattery, last.Dbm)}（{last.At.ToLocalTime():MM/dd HH:mm}）");
        }
        if (shown == null && IsBattery && _wifiScan?.Range is { } scanRange)
            signal = Ui.F($"周辺 {scanRange}");
        string line = signal;
        if (IsBattery)
        {
            int? battery = _batteryPercent ?? _summary?.Battery;
            var power = battery is int percent ? $"{percent}%" : Ui.T("未取得");
            line = Ui.F($"Wi-Fi {signal}　電池 {power}");
        }
        // Colour only the dBm figure that is already there: green, amber or red. No words are added.
        SignalLine = line;
        Signal.Inlines.Clear();
        var colored = shown is int dbm ? $"{dbm} dBm" : null;
        int at = colored == null ? -1 : line.IndexOf(colored, StringComparison.Ordinal);
        if (at < 0) { Signal.Inlines.Add(new Run(line)); return; }
        Signal.Inlines.Add(new Run(line[..at]));
        Signal.Inlines.Add(new Run(colored) { Foreground = SignalColor(shown!.Value), FontWeight = FontWeights.SemiBold });
        Signal.Inlines.Add(new Run(line[(at + colored!.Length)..]));
    }

    /// <summary>closed is cancelled when the settings window closes, so the camera is free again soon.</summary>
    private Task<T> RunSettingsQuery<T>(Func<string, CancellationToken, Action<string>?, Task<T>> read, CancellationToken closed, string afterWake)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) throw new InvalidOperationException(Ui.T("カメラは使用中です"));
        var task = ReadSettingsAsync(read, closed, afterWake);
        // MainWindow waits for panel work during shutdown. The settings dialog owns error presentation.
        RefreshTask = task.ContinueWith(_ => { }, TaskScheduler.Default);
        return task;
    }

    private async Task<T> ReadSettingsAsync<T>(Func<string, CancellationToken, Action<string>?, Task<T>> read, CancellationToken closed, string afterWake)
    {
        _updating = true;
        SyncButtons();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_closing, closed);
        try { return await read(Key, stop.Token, BeginWake(afterWake)); }
        finally
        {
            _updating = false;
            FinishBusy();
        }
    }

    /// <summary>After a camera task: stop showing the wait and put the still picture back.</summary>
    private void FinishBusy()
    {
        EndWake(connected: false);
        if (!Playing) ShowStill(RefreshError ?? _liveError);
        SyncButtons();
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
            HistoryClips = await CameraService.SearchDay(Key, day, _closing, BeginWake(Ui.T("カメラが応答しました。録画を検索しています…")));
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
            FinishBusy();
        }
    }

    internal async Task<string> Download(Clip clip, bool main, Action<int> progress, CancellationToken token)
    {
        ++_fetching;
        SyncButtons();
        try
        {
            if (IsBattery && Playing) Stop();
            if (IsBattery) await Task.WhenAll(StreamTask, RefreshTask, _saving).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return await CameraService.Download(clip, main, progress, token, BeginWake(Ui.T("カメラが応答しました。録画を読み込んでいます…")));
        }
        finally { FinishFetch(); }
    }

    /// <summary>Fetches a whole recording to save it. A battery camera takes one connection at a time,
    /// so while it is in use this fails at once. It does not stop the live view.</summary>
    internal Task<string> FetchToSave(Clip clip, Action<int> progress, CancellationToken token)
    {
        if (IsBattery && (Playing || _updating || _fetching > 0))
            throw new PlaybackDownloadException("busy", Ui.T("カメラは使用中です"));
        var task = FetchToSaveAsync(clip, progress, token);
        _saving = task.ContinueWith(_ => { }, TaskScheduler.Default);
        return task;
    }

    private async Task<string> FetchToSaveAsync(Clip clip, Action<int> progress, CancellationToken token)
    {
        ++_fetching;
        SyncButtons();
        try
        {
            return await CameraService.Download(clip, null, progress, token, BeginWake(Ui.T("カメラが応答しました。録画を読み込んでいます…")));
        }
        finally { FinishFetch(); }
    }

    private void FinishFetch()
    {
        --_fetching;
        // Only a battery camera's card shows the fetch. On a wired one, an update can be running that shows its own text.
        if (IsBattery) FinishBusy(); else SyncButtons();
    }

    private async Task UpdateDataAsync(bool stillOnly)
    {
        _updating = true;
        TimedOut = false;
        RefreshError = _liveError = null;
        if (!Playing) ShowBusy(stillOnly ? Ui.T("静止画を更新中…") : Ui.T("更新中…"));
        SyncButtons();
        try
        {
            RefreshError = await CameraService.Refresh(Key, _closing, BeginWake(Ui.T("カメラが応答しました。取得しています…")), stillOnly);
            // A successful camera refresh is newer than a cached connected reading.
            if (RefreshError == null && !stillOnly) { _connectedSignal = null; _batteryPercent = null; }
            Reload();
            if (RefreshError == null && !stillOnly && ValidSignal(_summary?.Signal, IsBattery)) RememberSignal(_summary!.Signal!.Value);
        }
        catch (InvalidDataException e) { RefreshError = e.Message; }
        catch { RefreshError = Ui.T("更新できませんでした"); }
        finally
        {
            _updating = false;
            FinishBusy();
        }
    }

    internal void Start()
    {
        if (!CanStart || _closing.IsCancellationRequested) return;
        TimedOut = _manualStop = false;
        _live = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        // A battery camera's three minutes start with its first frame, because waking it can take long.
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
        ShowBusy(Ui.T("接続中…"));
        var stage = BeginWake(Ui.T("カメラが応答しました。映像を待っています…"));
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
                    EndWake(connected: false);
                    Spin(false);
                    timer.Restart();
                    if (IsBattery) _live?.CancelAfter(TimeSpan.FromSeconds(LiveLimit));
                    Preview.Source = video;
                    Badge.Background = new SolidColorBrush(Color.FromRgb(0, 109, 92));
                }
                var remaining = Math.Max(0, LiveLimit - (int)timer.Elapsed.TotalSeconds);
                var suffix = IsBattery ? Ui.F($"　残り {remaining / 60}:{remaining % 60:D2}") : "";
                State.Text = Ui.F($"●  ライブ   {DateTime.Now:HH:mm:ss}{suffix}");
            }), token, stage);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException e) { error = e.Message; }
        catch { error = Ui.T("映像を表示できません"); }
        finally
        {
            TimedOut = IsBattery && Frames > 0 && token.IsCancellationRequested && !_manualStop && !_closing.IsCancellationRequested;
            EndWake(connected: false);
            _windowStarted = false;
            _live?.Dispose();
            _live = null;
            _liveError = token.IsCancellationRequested ? null : error;
            ShowStill(_liveError ?? RefreshError);
            SyncButtons();
        }
    }
}
