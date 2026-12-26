// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;

namespace ReolinkManager;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _closing = new();
    private Button _filter;
    private bool _canClose;
    private PlayerWindow? _player;
    private SaveWindow? _save;
    private DateOnly? _historyDate; // Null shows the last 24 hours.
    private readonly HashSet<CameraPanel> _unsearched = []; // Still to be searched for that day, once they are free.
    // Asked for the month that the calendar shows. A failure is tried again when that month is opened again.
    private readonly HashSet<CameraPanel> _daysAsked = [], _batteryAsked = [];
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    internal CameraPanel[] Cameras { get; }
    private readonly Button[] _cameraFilters;
    private CameraPanel[] Group => IncludeBattery.IsChecked == true || Cameras.All(c => c.IsBattery)
        ? Cameras : Cameras.Where(c => !c.IsBattery).ToArray();
    private CameraPanel[] SelectedCameras => Cameras.Where((_, i) => _filter == AllFilter || _filter == _cameraFilters[i]).ToArray();

    public MainWindow()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        DependencyPropertyDescriptor.FromProperty(System.Windows.Controls.Primitives.Popup.IsOpenProperty, DayPopup.GetType())
            .AddValueChanged(DayPopup, CalendarOpenedOrClosed);
        Cameras = CameraService.Cameras.Select((camera, i) =>
        {
            var panel = new CameraPanel { Margin = new Thickness(6) };
            panel.Setup(camera, camera.Label.Length > 0 ? camera.Label : Ui.F($"カメラ{i + 1}"), _closing.Token);
            CameraGrid.Children.Add(panel);
            return panel;
        }).ToArray();
        _cameraFilters = Cameras.Select(panel =>
        {
            var button = new Button { Content = panel.Label, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(6, 0, 0, 0) };
            button.Click += Filter;
            Filters.Children.Add(button);
            return button;
        }).ToArray();
        bool battery = Cameras.Any(c => c.IsBattery);
        IncludeBattery.Visibility = battery && Cameras.Any(c => !c.IsBattery) ? Visibility.Visible : Visibility.Collapsed;
        BatteryNote.Visibility = battery ? Visibility.Visible : Visibility.Collapsed;
        NoCameras.Text = CameraService.NoCamerasText;
        NoCameras.Visibility = Cameras.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _filter = AllFilter;
        Picker.Picked += ShowDay;
        Picker.MonthChanged += OpenMonth;
        Picker.BatteryAsked += FindBatteryDays;
        _searchTimer.Tick += (_, _) => ShowSearches();
        foreach (var camera in Cameras) camera.Changed += Sync;
        Sync();
    }

    private void ArrangeCameras(object sender, SizeChangedEventArgs e)
    {
        // Use one row while every card keeps a usable width. Further rows scroll.
        double width = CameraScroll.ActualWidth;
        int perRow = Math.Max(1, Math.Max(Math.Min(3, (int)(width / 295)), (int)(width / 380)));
        int rows = Math.Max(1, (Cameras.Length + perRow - 1) / perRow);
        CameraGrid.Rows = rows;
        CameraGrid.Columns = Math.Max(1, (Cameras.Length + rows - 1) / rows);
        CameraGrid.Height = rows == 1 ? CameraScroll.ActualHeight : Math.Max(CameraScroll.ActualHeight, rows * 300);
        CameraRow.MaxHeight = rows == 1 ? 520 : double.PositiveInfinity;
    }

    private void Sync()
    {
        var group = Group;
        var playing = group.Any(c => c.Playing);
        Live.Content = playing ? Ui.T("■　ライブ停止") : Ui.F($"▶　{group.Length}台ライブ");
        Live.IsEnabled = playing || group.Length > 0 && group.All(c => c.CanStart);
        Refresh.Content = Ui.F($"{group.Length}台を更新");
        Refresh.IsEnabled = group.Length > 0 && group.All(c => c.CanRefresh);
        Refresh.ToolTip = group.Any(c => c.IsBattery && c.Playing) ?
            Ui.T("電池式カメラのライブを停止するか、チェックを外してください") : Ui.T("静止画・録画一覧・機器情報を更新");
        var timestamps = string.Join("　｜　", Cameras.Select(c =>
            c.Label + "  " + (c.IndexTime?.ToString("MM/dd HH:mm:ss") ?? Ui.T("未取得"))));
        Status.Text = Ui.F($"一覧の取得日時　{timestamps}");
        var errors = Cameras.Where(c => c.RefreshError != null).Select(c => c.Label).ToArray();
        if (errors.Length != 0)
        {
            var names = string.Join(", ", errors);
            Status.Text = Ui.F($"{names}の更新に失敗しました。前回のデータが表示される場合があります。");
        }
        SearchFreeCameras();
        UpdateCalendar();
        Display();
    }

    private void Display()
    {
        foreach (var button in _cameraFilters.Append(AllFilter))
        {
            button.Background = button == _filter ? (Brush)FindResource("Accent") : Brushes.Transparent;
            button.Foreground = button == _filter ? Brushes.White : (Brush)FindResource("Muted");
        }
        var selected = SelectedCameras;
        var searched = selected.Where(c => c.HistoryDay == _historyDate && !c.SearchingHistory && c.HistoryError == null).ToArray();
        var list = (_historyDate == null ? selected.SelectMany(c => c.Clips) : searched.SelectMany(c => c.HistoryClips))
            .OrderByDescending(c => c.Start).ToArray();
        if (Table.ItemsSource is not Clip[] old || !list.SequenceEqual(old))
            Table.ItemsSource = list;
        Empty.Visibility = list.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.IsEnabled = list.Length > 0 && _save is not { Saving: true };
        SaveMenu.IsEnabled = SaveButton.IsEnabled;
        DayButton.Content = (_historyDate is DateOnly day ? DayPicker.DayText(day, Today) : Ui.T("直近24時間")) + "　▾";
        EarlierDay.IsEnabled = DayButton.IsEnabled = Cameras.Length > 0;
        LaterDay.IsEnabled = _historyDate != null;
        if (_historyDate == null)
        {
            Empty.Text = selected.Any(c => c.IndexTime == null) ? Ui.T("右上の更新ボタンで録画一覧を取得できます。")
                : Ui.T("直近24時間に録画はありません。前の録画は日付を選んで検索できます。");
        }
        else
        {
            Empty.Text = searched.Length == selected.Length ? Ui.T("この日の録画はありません。")
                : selected.Any(c => _unsearched.Contains(c) || c.SearchingHistory && c.HistoryDay == _historyDate) ? Ui.T("録画を検索中…")
                : Ui.T("検索済みの録画はありません。各カメラの検索状況を確認してください。");
        }
        Count.Text = Ui.F($"{list.Length:N0} 件");
        ShowSearches();
        _searchTimer.IsEnabled = Cameras.Any(c => c.SearchingHistory || c.SearchingCalendar);
        if (Cameras.Length == 0) Status.Text = Empty.Text = "";
    }

    // The line above the list, and the calendar's. While a search runs, only these are written again, for the seconds waited.
    private void ShowSearches()
    {
        HistoryStatus.Text = _historyDate == null ? "" : string.Join("　｜　", SelectedCameras.Select(c =>
            _unsearched.Contains(c) ? Ui.F($"{c.Label} 検索待ち")
                : c.HistoryDay != _historyDate ? Ui.F($"{c.Label} 未検索")
                : c.SearchingHistory ? Ui.F($"{c.Label} 検索中（{c.SearchSeconds}秒）")
                : c.HistoryError == null ? Ui.F($"{c.Label} {c.HistoryClips.Length:N0}件") : $"{c.Label} {c.HistoryError}"));
        if (DayPopup.IsOpen) DisplayCalendar();
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    /// <summary>Shows the recordings of a day, or of the last 24 hours. Cameras whose recordings are not known are searched.</summary>
    private void ShowDay(DateOnly? day)
    {
        DayPopup.IsOpen = false;
        _historyDate = day;
        _unsearched.Clear();
        SearchLater(SelectedCameras);
        Sync();
    }

    // Before the last 24 hours comes yesterday. Days without recordings are not left out, because it is not known for all cameras.
    private void ShowEarlierDay(object sender, RoutedEventArgs e) => ShowDay((_historyDate ?? Today).AddDays(-1));

    private void ShowLaterDay(object sender, RoutedEventArgs e) =>
        ShowDay(_historyDate?.AddDays(1) is DateOnly day && day < Today ? day : null);

    private void SearchLater(IEnumerable<CameraPanel> cameras)
    {
        if (_historyDate != null) _unsearched.UnionWith(cameras);
    }

    /// <summary>A camera is searched as soon as it is free. If another day is chosen meanwhile, only that one is searched, so
    /// a battery camera that is still waking up does not hold up the way to the next day. One that the filter hides is not
    /// searched until it is shown again.</summary>
    private void SearchFreeCameras()
    {
        if (_historyDate is not DateOnly day || _closing.IsCancellationRequested) return;
        foreach (var camera in SelectedCameras.Where(_unsearched.Contains).ToArray())
            if (camera.ShowKnownDay(day, Today)) _unsearched.Remove(camera);
            else if (IsFree(camera) && _unsearched.Remove(camera)) camera.SearchHistory(day);
    }

    // A battery camera takes one connection at a time, so its recordings that are being saved come first.
    private bool IsFree(CameraPanel camera) => camera.CanRefresh && !(camera.IsBattery && _save?.Needs(camera) == true);

    private void OpenCalendar(object sender, RoutedEventArgs e)
    {
        Picker.ShowMonthOf(_historyDate ?? Today);
        DayButton.IsHitTestVisible = false; // A click on it closes the calendar. It must not open it again.
        DayPopup.IsOpen = true;
        OpenMonth();
        Picker.Focus();
    }

    private void OpenMonth()
    {
        _daysAsked.Clear();
        _batteryAsked.Clear();
        UpdateCalendar();
    }

    // After the click that closed it. Popup.Closed is too late: it waits until the window has nothing else to do.
    private void CalendarOpenedOrClosed(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => DayButton.IsHitTestVisible = !DayPopup.IsOpen);

    private void CalendarKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        DayPopup.IsOpen = false;
        DayButton.Focus();
    }

    private void FindBatteryDays()
    {
        foreach (var camera in SelectedCameras.Where(c => c.IsBattery))
        {
            _batteryAsked.Add(camera);
            _daysAsked.Remove(camera);
        }
        UpdateCalendar();
    }

    // Opening the calendar asks the cameras for the month it shows. A battery camera is asked only after a click.
    private bool WantsDays(CameraPanel camera) => camera.Calendar?.Knows(Picker.Month, Today) != true
        && !_daysAsked.Contains(camera) && (!camera.IsBattery || _batteryAsked.Contains(camera));

    private void UpdateCalendar()
    {
        if (!DayPopup.IsOpen || _closing.IsCancellationRequested) return;
        foreach (var camera in SelectedCameras.Where(c => WantsDays(c) && IsFree(c)).ToArray())
            if (camera.CanRefresh && _daysAsked.Add(camera)) camera.SearchCalendar(Picker.Month);
        DisplayCalendar();
    }

    private void DisplayCalendar()
    {
        var month = Picker.Month;
        var selected = SelectedCameras;
        string Names(IEnumerable<CameraPanel> cameras) => string.Join(Ui.English ? ", " : "・", cameras.Select(c => c.Label));
        bool Searching(CameraPanel c) => c.SearchingCalendar && c.CalendarMonth == month;
        var known = selected.Where(c => c.Calendar?.CheckedOn(month) != null).ToArray();
        var days = known.SelectMany(c => c.Calendar!.Months[RecordingCalendar.Key(month)].Concat(
            c.Clips.Select(clip => DateOnly.FromDateTime(clip.Start)))).ToHashSet();
        var searching = selected.Where(Searching).ToArray();
        var waiting = selected.Where(c => !Searching(c) && WantsDays(c)).ToArray();
        var lines = new List<string>();
        if (known.Length > 0) lines.Add(Ui.F($"緑の日：{Names(known)}に録画があります"));
        if (searching.Length > 0) lines.Add(Ui.F($"{Names(searching)}の録画日を調べています（{searching.Max(c => c.SearchSeconds)}秒）"));
        if (waiting.Length > 0) lines.Add(Ui.F($"{Names(waiting)}の録画日は、今の操作が終わったら調べます"));
        lines.AddRange(selected.Where(c => c.CalendarError != null && c.CalendarMonth == month && !waiting.Contains(c))
            .Select(c => $"{c.Label} {c.CalendarError}"));
        var battery = selected.Where(c => c.IsBattery && c.Calendar?.Knows(month, Today) != true
            && !searching.Contains(c) && !waiting.Contains(c)).ToArray();
        Picker.Display(Today, _historyDate, known.Length > 0 ? days : null, string.Join("\n", lines),
            string.Join("\n", battery.Select(c => c.Calendar?.CheckedOn(month) is DateOnly day
                ? Ui.F($"{c.Label}は{DayPicker.DayText(day, Today)}に確認") : Ui.F($"{c.Label}は未確認"))),
            battery.Length == 0 ? "" : selected.All(c => c.IsBattery) ? Ui.F($"{Names(battery)}を調べる") : Ui.F($"{Names(battery)}も調べる"));
    }

    internal CameraPanel VerificationCamera(bool battery) => Cameras.LastOrDefault(c => c.IsBattery == battery) ?? Cameras[^1];

    internal async Task<Clip[]> VerifyHistoryAsync(DateOnly day, bool byDate = false)
    {
        var camera = VerificationCamera(battery: !byDate);
        _cameraFilters[Array.IndexOf(Cameras, camera)].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!byDate)
        {
            var month = new DateOnly(day.Year, day.Month, 1);
            camera.SearchCalendar(month);
            await camera.RefreshTask;
            if (camera.Calendar?.Months.GetValueOrDefault(RecordingCalendar.Key(month))?.Contains(day) != true)
                throw new InvalidOperationException(camera.CalendarError ?? "The recording day was not listed");
        }
        ShowDay(day);
        if (camera.RefreshTask.IsCompleted) camera.SearchHistory(day); // The list was known, but this is to check the camera.
        await camera.RefreshTask;
        if (camera.HistoryError != null) throw new InvalidOperationException(camera.HistoryError);
        if (_historyDate != day || Table.ItemsSource is not Clip[] clips || clips.Length == 0
            || clips.Any(clip => clip.Key != camera.Key || clip.RecordingDay != day))
            throw new InvalidOperationException("Historical recording list is missing");
        return clips;
    }

    private void Filter(object sender, RoutedEventArgs e)
    {
        _filter = (Button)sender;
        // Also search the cameras that were not selected when the day was chosen, and try again those that failed.
        SearchLater(SelectedCameras.Where(c => c.HistoryDay != _historyDate || c.HistoryError != null));
        Sync();
    }

    private void OnSelection(object sender, RoutedEventArgs e) => Sync();

    private void RecordingClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow { Item: Clip clip }) OpenRecording(clip);
    }

    private void PlayClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: Clip clip })
        {
            e.Handled = true;
            Table.SelectedItem = clip;
            OpenRecording(clip);
        }
    }

    // A right click acts on the row that was clicked, so select it first.
    private void SelectRow(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGridRow row) row.IsSelected = true;
    }

    private void PlaySelected(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Clip clip) OpenRecording(clip);
    }

    private void SaveShown(object sender, RoutedEventArgs e) => SaveRecordings(Table.ItemsSource as Clip[] ?? []);

    private void SaveSelected(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is Clip clip) SaveRecordings([clip]);
    }

    private void SaveRecordings(Clip[] chosen)
    {
        // The list can change while the user chooses a folder and while it saves. What was shown at the click counts.
        if (chosen.Length == 0 || _save is { Saving: true } || Table.ItemsSource is not Clip[] listed) return;
        if (SaveFiles.CurrentFolder(this) is not string folder) return;
        _save?.Close();
        var window = new SaveWindow(SaveFiles.Plan(chosen, listed, Cameras.Select(c => c.Label)), Cameras, folder, _closing.Token) { Owner = this };
        window.Changed += Sync;
        window.Closed += (_, _) => { if (_save == window) _save = null; };
        _save = window;
        window.Show();
        window.Begin();
    }

    private void CopyPath(object sender, RoutedEventArgs e)
    {
        if (Table.SelectedItem is not Clip clip) return;
        try { Clipboard.SetText(clip.File); }
        catch (System.Runtime.InteropServices.ExternalException) { }
    }

    private void RecordingKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Table.SelectedItem is Clip clip)
        {
            e.Handled = true;
            OpenRecording(clip);
        }
    }

    internal PlayerWindow GetPlayer()
    {
        if (_player == null)
        {
            _player = new PlayerWindow { Owner = this };
            _player.Closed += (_, _) => _player = null;
        }
        return _player;
    }

    private void OpenRecording(Clip clip)
    {
        var player = GetPlayer();
        if (!player.IsVisible) player.Show();
        if (player.WindowState == WindowState.Minimized) player.WindowState = WindowState.Normal;
        if (player.ShowActivated) player.Activate();
        player.OpenClip(Cameras.Single(c => c.Key == clip.Key), clip);
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        foreach (var panel in Group) panel.RefreshData();
    }

    internal void RefreshOnStartup()
    {
        foreach (var panel in Cameras) panel.RefreshData();
    }

    private void OnLive(object sender, RoutedEventArgs e)
    {
        var group = Group;
        var stop = group.Any(c => c.Playing);
        foreach (var panel in group)
            if (stop) panel.Stop(); else panel.Start();
    }

    internal async Task VerifyLiveAsync(bool withBattery)
    {
        // Waking a sleeping battery camera can take up to CameraService.WakeSeconds.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65 + CameraService.WakeSeconds));
        if (Cameras.Any(c => !c.IsBattery) && Group.Any(c => c.IsBattery)) throw new InvalidOperationException("Unexpected battery wake");
        IncludeBattery.IsChecked = withBattery;
        Sync();
        var group = Group;
        var battery = withBattery && Cameras.Any(c => c.IsBattery) ? VerificationCamera(battery: true) : null;
        var wired = group.Where(c => !c.IsBattery).ToArray();
        if (battery != null)
        {
            // Exercise the timer without holding a battery-powered camera awake for three minutes.
            if (battery.LiveLimit != 180) throw new InvalidOperationException("Unexpected default timer");
            battery.LiveLimit = 20;
            var before = battery.IndexTime;
            battery.RefreshData();
            await battery.RefreshTask.WaitAsync(deadline.Token);
            if (battery.IndexTime == before || !battery.HasStill || battery.RefreshError != null)
                throw new InvalidOperationException("Battery camera update failed");
        }
        OnLive(Live, new RoutedEventArgs());
        try
        {
            if (battery is { CanRefresh: true }) throw new InvalidOperationException("Parallel UDP session");
            while (group.Any(c => c.Frames < 10))
            {
                if (group.Any(c => c.StreamTask.IsCompleted)) throw new InvalidOperationException("Stream start failed");
                await Task.Delay(100, deadline.Token);
            }
            var previous = wired.Select(c => c.IndexTime).ToArray();
            foreach (var p in wired) p.RefreshData();
            await Task.WhenAll(group.Select(c => c.RefreshTask)).WaitAsync(deadline.Token);
            if (wired.Where((c, i) => c.IndexTime == previous[i] || !c.HasStill || c.RefreshError != null).Any())
                throw new InvalidOperationException("Refresh failed");
            foreach (var (filter, count) in _cameraFilters.Zip(Cameras, (button, c) => (button, c.Clips.Length))
                         .Append((AllFilter, Cameras.Sum(c => c.Clips.Length))))
            {
                Filter(filter, new RoutedEventArgs());
                if (Table.Items.Count != count) throw new InvalidOperationException("Filter error");
            }
            while (group.Any(c => c.Frames < 60))
            {
                if (group.Any(c => c.StreamTask.IsCompleted)) throw new InvalidOperationException("Stream ended");
                await Task.Delay(100, deadline.Token);
            }
            if (battery != null)
            {
                await battery.StreamTask.WaitAsync(deadline.Token);
                if (!battery.TimedOut || battery.Playing || wired.Any(c => !c.Playing))
                    throw new InvalidOperationException("Independent stop failed");
            }
        }
        finally
        {
            foreach (var p in group) p.Stop();
            await Task.WhenAll(group.Select(c => c.StreamTask)).WaitAsync(TimeSpan.FromSeconds(10));
        }
        if (group.Any(c => !c.CanRefresh || !c.CanStart)) throw new InvalidOperationException("Session not released");
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        if (_closing.IsCancellationRequested) return;
        _closing.Cancel();
        DayPopup.IsOpen = false;
        var player = _player;
        var save = _save;
        player?.Close();
        save?.Hide();
        IsEnabled = false;
        Hide();
        await Task.Yield();
        if (player != null) await player.Finished;
        if (save != null) await save.Finished;
        await SaveFiles.ImagesPlaced;
        await Task.WhenAll(Cameras.SelectMany(c => new[] { c.StreamTask, c.LargeTask, c.RefreshTask }));
        _canClose = true;
        Close();
    }
}
