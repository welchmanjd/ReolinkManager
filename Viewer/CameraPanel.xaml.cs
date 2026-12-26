// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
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
    internal DateTime? IndexTime { get; private set; }
    internal DateOnly? HistoryDay { get; private set; }
    internal Clip[] HistoryClips { get; private set; } = [];
    internal string? HistoryError { get; private set; }
    internal bool SearchingHistory => _searchingDay != null && _searchingDay == HistoryDay;
    private DateOnly? _searchingDay; // Meanwhile, HistoryDay can be another day whose recordings are known.
    internal RecordingCalendar? Calendar { get; private set; }
    internal bool SearchingCalendar { get; private set; }
    internal string? CalendarError { get; private set; }
    internal DateOnly? CalendarMonth { get; private set; } // The month last asked for. The error is about this one.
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
    private readonly DispatcherTimer _waitTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private long _waitedSince;
    // The running update and its start, to show it again if a live view on the same wired camera is stopped first.
    private (Func<int, string> Text, long Since)? _update;
    private Func<int, string>? _waitText; // What the card waits for, from the seconds waited so far.
    private string _wakeStage = ""; // Empty unless a battery camera is being woken.
    private readonly Stopwatch _searched = new();
    internal int SearchSeconds => (int)_searched.Elapsed.TotalSeconds;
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
        _waitTimer.Tick += (_, _) => ShowWait();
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

    /// <summary>Shows on the card what it waits for, with the seconds so far, until EndWait. A newer wait takes over.</summary>
    private void BeginWait(Func<int, string> text, string wakeStage = "", long? since = null)
    {
        _waitedSince = since ?? Stopwatch.GetTimestamp();
        _waitText = text;
        _wakeStage = wakeStage;
        _waitTimer.Start();
        ShowWait();
    }

    /// <summary>Shows how long the app has waited for a sleeping battery camera, and goes on with the other text when
    /// it has connected. Returns the handler for the stages that camera.py reports, or null for a wired camera.</summary>
    private Action<string>? BeginWake(Func<int, string> afterWake)
    {
        if (!IsBattery) return null;
        BeginWait(afterWake, "connecting");
        return stage => Dispatcher.BeginInvoke(() =>
        {
            if (_wakeStage.Length == 0) return;
            _wakeStage = stage == "connected" ? "" : stage;
            ShowWait();
        });
    }

    private void ShowWait()
    {
        if (_waitText == null) return;
        int seconds = (int)Stopwatch.GetElapsedTime(_waitedSince).TotalSeconds;
        string? before = WakeText;
        WakeText = _wakeStage switch
        {
            "" => null,
            "waiting" => Ui.F($"接続中・省電力モードからの復帰を待っています（{seconds}秒）"),
            _ => Ui.F($"接続を開始しています（{seconds}秒）")
        };
        ShowBusy(WakeText ?? _waitText(seconds));
        if (WakeText != before) Changed?.Invoke();
    }

    private void EndWait()
    {
        _waitTimer.Stop();
        _waitText = null;
        _wakeStage = "";
        if (WakeText == null) return;
        WakeText = null;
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

    internal void SearchCalendar(DateOnly month)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) return;
        RefreshTask = UpdateCalendarAsync(month);
    }

    private async Task UpdateCalendarAsync(DateOnly month)
    {
        _updating = SearchingCalendar = true;
        _searched.Restart();
        CalendarMonth = month;
        CalendarError = null;
        SyncButtons();
        try
        {
            Calendar = await CameraService.SearchCalendar(Key, month, _closing, BeginWake(s => Ui.F($"カメラが応答しました。録画日を調べています（{s}秒）")));
            if (Calendar.Unavailable is { Length: > 0 }) CalendarError = Ui.T("録画日を取得できませんでした");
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
    private Image? _largePicture; // Lies over the card's picture in the large window. Empty while that one is shown.
    private LargeLive? _large;
    private readonly LiveSound _sound = new();
    internal Task LargeTask { get; private set; } = Task.CompletedTask;

    /// <summary>Shows this card's live picture in a large window, with its sound. Closing the window stops only a live view that
    /// the window started. A wired camera gets a second connection for the high quality, see StartLarge.</summary>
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
        _largePicture = new Image { Stretch = Stretch.Uniform };
        var screen = new Grid { Background = new SolidColorBrush(Color.FromRgb(12, 27, 34)) };
        screen.Children.Add(picture);
        screen.Children.Add(_largePicture);
        screen.Children.Add(badge);
        _ = new LiveZoom(screen, picture, _largePicture);
        var owner = Window.GetWindow(this);
        _liveWindow = new Window
        {
            Title = Ui.F($"{Label}　ライブ"), Content = screen, Owner = owner, Width = 1280, Height = 760,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = screen.Background
        };
        _liveWindow.KeyDown += (_, key) => { if (key.Key == System.Windows.Input.Key.Escape) _liveWindow?.Close(); };
        _liveWindow.Closed += (_, _) =>
        {
            StopLarge();
            _sound.WindowClosed();
            _liveWindow = null;
            _largePicture = null;
            if (_windowStarted && Playing) Stop();
            _windowStarted = false;
        };
        _liveWindow.Show();
        _sound.WindowOpened();
        StartLarge();
    }

    /// <summary>Gets the high quality while the large window is open and the card is live. A battery camera takes only one
    /// connection at a time, so its window keeps the card's picture.</summary>
    private void StartLarge()
    {
        if (IsBattery || _liveWindow == null || _large != null || _live is not { IsCancellationRequested: false }) return;
        _large = new LargeLive(Camera, LargeTask, ShowLarge, _closing);
        LargeTask = _large.Finished;
    }

    private void StopLarge()
    {
        _large?.Stop();
        _large = null;
        ShowLarge(null, false);
    }

    /// <summary>Without a picture the window shows the card's. failed says so in the title, so that a lower quality is noticed.</summary>
    private void ShowLarge(ImageSource? picture, bool failed)
    {
        if (_liveWindow == null || _largePicture == null) return;
        _largePicture.Source = picture;
        _liveWindow.Title = failed ? Ui.F($"{Label}　ライブ（標準画質）") : Ui.F($"{Label}　ライブ");
    }

    internal Task<DeviceSettings> ReadSettings(CancellationToken closed = default) =>
        RunSettingsQuery(CameraService.ReadSettings, closed, s => Ui.F($"カメラが応答しました。機器情報を読み取っています（{s}秒）"));

    internal Task<WifiScan> ScanWifi(CancellationToken closed = default) =>
        RunSettingsQuery(CameraService.ScanWifi, closed, s => Ui.F($"カメラが応答しました。電波強度を確認しています（{s}秒）"));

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
    private Task<T> RunSettingsQuery<T>(Func<string, CancellationToken, Action<string>?, Task<T>> read, CancellationToken closed, Func<int, string> afterWake)
    {
        if (!CanRefresh || _closing.IsCancellationRequested) throw new InvalidOperationException(Ui.T("カメラは使用中です"));
        var task = ReadSettingsAsync(read, closed, afterWake);
        // MainWindow waits for panel work during shutdown. The settings dialog owns error presentation.
        RefreshTask = task.ContinueWith(_ => { }, TaskScheduler.Default);
        return task;
    }

    private async Task<T> ReadSettingsAsync<T>(Func<string, CancellationToken, Action<string>?, Task<T>> read, CancellationToken closed, Func<int, string> afterWake)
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
        // On a wired camera, a live view can have started meanwhile. Then the card shows that one's wait or picture.
        if (!Playing)
        {
            ShowStill(RefreshError ?? _liveError);
            EndWait(); // Last, because a search that waited for this can start here and shows its own wait.
        }
        SyncButtons();
    }

    /// <summary>Shows the recordings of a day without asking the camera, if they are known: its list was fetched today, the
    /// calendar told today that there are none, or the day is being searched already. Today itself can still get more.</summary>
    internal bool ShowKnownDay(DateOnly day, DateOnly today)
    {
        var month = new DateOnly(day.Year, day.Month, 1);
        bool none = Calendar?.Knows(month, today) == true && !Calendar.Months[RecordingCalendar.Key(month)].Contains(day);
        var clips = day == _searchingDay ? [] : day >= today ? null : CameraService.FetchedDay(Key, day, today) ?? (none ? [] : null);
        if (clips == null) return false;
        SetHistory(day, clips);
        return true;
    }

    private void SetHistory(DateOnly day, Clip[] clips, string? error = null)
    {
        foreach (var clip in clips)
        {
            clip.Location = Label;
            clip.Key = Key;
            clip.RecordingDay = day;
        }
        HistoryDay = day;
        HistoryClips = clips;
        HistoryError = error;
    }

    private async Task SearchHistoryAsync(DateOnly day)
    {
        _updating = true;
        _searchingDay = day;
        _searched.Restart();
        SetHistory(day, []);
        SyncButtons();
        Clip[] clips = [];
        string? error = null;
        try
        {
            clips = await CameraService.SearchDay(Key, day, _closing, BeginWake(s => Ui.F($"カメラが応答しました。録画を検索しています（{s}秒）")));
        }
        catch (InvalidDataException e) { error = e.Message; }
        catch (Exception) { error = Ui.T("指定日の録画を検索できませんでした"); }
        finally
        {
            if (SearchingHistory) SetHistory(day, clips, error);
            _updating = false;
            _searchingDay = null;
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
            return await CameraService.Download(clip, main, progress, token, BeginWake(s => Ui.F($"カメラが応答しました。録画を読み込んでいます（{s}秒）")));
        }
        finally { FinishFetch(); }
    }

    /// <summary>Fetches a whole recording to save it. A battery camera takes one connection at a time. A search or an update
    /// ends by itself, so this waits for it. During a live view or playback it fails at once and does not stop them.</summary>
    internal Task<string> FetchToSave(Clip clip, Action<int> progress, CancellationToken token)
    {
        if (IsBattery && (Playing || _fetching > 0))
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
            if (IsBattery) await RefreshTask.WaitAsync(token);
            return await CameraService.Download(clip, null, progress, token, BeginWake(s => Ui.F($"カメラが応答しました。録画を読み込んでいます（{s}秒）")));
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
        Func<int, string> text = s => stillOnly ? Ui.F($"静止画を更新中（{s}秒）") : Ui.F($"更新中（{s}秒）");
        _update = (text, Stopwatch.GetTimestamp());
        if (!Playing) BeginWait(text);
        SyncButtons();
        try
        {
            RefreshError = await CameraService.Refresh(Key, _closing, BeginWake(s => Ui.F($"カメラが応答しました。取得しています（{s}秒）")), stillOnly);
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
            _update = null;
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
        StartLarge();
    }

    internal void Stop()
    {
        _manualStop = true;
        _live?.Cancel();
        StopLarge();
        SyncButtons();
    }

    private async Task Play(CancellationToken token)
    {
        _liveError = null;
        var timer = Stopwatch.StartNew();
        Frames = 0;
        Preview.Source = null;
        Hint.Text = "";
        BeginWait(s => Ui.F($"接続中（{s}秒）"));
        var stage = BeginWake(s => Ui.F($"カメラが応答しました。映像を待っています（{s}秒）"));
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
                    EndWait();
                    Spin(false);
                    timer.Restart();
                    if (IsBattery) _live?.CancelAfter(TimeSpan.FromSeconds(LiveLimit));
                    Preview.Source = video;
                    Badge.Background = new SolidColorBrush(Color.FromRgb(0, 109, 92));
                }
                var remaining = Math.Max(0, LiveLimit - (int)timer.Elapsed.TotalSeconds);
                var suffix = IsBattery ? Ui.F($"　残り {remaining / 60}:{remaining % 60:D2}") : "";
                State.Text = Ui.F($"●  ライブ   {DateTime.Now:HH:mm:ss}{suffix}");
            }), _sound, token, stage);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException e) { error = e.Message; }
        catch { error = Ui.T("映像を表示できません"); }
        finally
        {
            TimedOut = IsBattery && Frames > 0 && token.IsCancellationRequested && !_manualStop && !_closing.IsCancellationRequested;
            EndWait();
            _windowStarted = false;
            StopLarge(); // Also when the card's stream failed. Then nothing has cancelled it.
            _live?.Dispose();
            _live = null;
            _liveError = token.IsCancellationRequested ? null : error;
            ShowStill(_liveError ?? RefreshError);
            if (_liveError == null && _update is var (text, since)) BeginWait(text, since: since);
            SyncButtons();
        }
    }
}
