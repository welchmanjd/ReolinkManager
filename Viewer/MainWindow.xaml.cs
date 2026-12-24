using System.ComponentModel;
using System.Globalization;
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
    private DateOnly? _historyDate;
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _syncingAvailableDays;
    private sealed record AvailableDay(DateOnly Day, int? Count)
    {
        public string Label => Count is int count ? Ui.F($"{Day:yyyy/MM/dd}　{count:N0}件") : $"{Day:yyyy/MM/dd}";
    }
    internal CameraPanel[] Cameras { get; }
    private readonly Button[] _cameraFilters;
    private CameraPanel[] Group => IncludeBattery.IsChecked == true || Cameras.All(c => c.IsBattery)
        ? Cameras : Cameras.Where(c => !c.IsBattery).ToArray();
    private CameraPanel[] SelectedCameras => Cameras.Where((_, i) => _filter == AllFilter || _filter == _cameraFilters[i]).ToArray();

    public MainWindow()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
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
        RecordingDate.DisplayDateEnd = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)).Date;
        RecordingDate.SelectedDate = RecordingDate.DisplayDateEnd;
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
        RecordingPeriod.Text = _historyDate is DateOnly day ? Ui.F($"{day:yyyy/MM/dd}（日本時間）") : Ui.T("直近24時間");
        RecentButton.IsEnabled = _historyDate != null;
        UpdateSearchButton();
        DisplayCalendar(selected);
        if (_historyDate == null)
        {
            Empty.Text = selected.Any(c => c.IndexTime == null) ? Ui.T("右上の更新ボタンで録画一覧を取得できます。")
                : Ui.T("直近24時間に録画はありません。前の録画は日付を選んで検索できます。");
        }
        else
        {
            Empty.Text = searched.Length == selected.Length ? Ui.T("この日の録画はありません。")
                : selected.Any(c => c.SearchingHistory && c.HistoryDay == _historyDate) ? Ui.T("録画を検索中…")
                : Ui.T("検索済みの録画はありません。各カメラの検索状況を確認してください。");
        }
        Count.Text = Ui.F($"{list.Length:N0} 件");
        ShowSearches();
        _searchTimer.IsEnabled = Cameras.Any(c => c.SearchingHistory || c.SearchingCalendar);
        if (Cameras.Length == 0) Status.Text = Empty.Text = CalendarStatus.Text = "";
    }

    private void DisplayCalendar(CameraPanel[] selected)
    {
        var days = selected.SelectMany(c => (c.Calendar?.Months.Values.SelectMany(d => d) ?? []).Concat(
                c.Clips.Select(clip => DateOnly.FromDateTime(clip.Start.ToOffset(TimeSpan.FromHours(9)).Date))))
            .Distinct().OrderDescending();
        var options = days.Select(day => new AvailableDay(day, selected.All(c =>
            c.HistoryDay == day && !c.SearchingHistory && c.HistoryError == null)
                ? selected.Sum(c => c.HistoryClips.Length) : null)).ToArray();
        _syncingAvailableDays = true;
        if (AvailableDays.ItemsSource is not AvailableDay[] old || !options.SequenceEqual(old))
            AvailableDays.ItemsSource = options;
        AvailableDays.SelectedItem = options.FirstOrDefault(d => d.Day == _historyDate);
        _syncingAvailableDays = false;
        bool busy = Cameras.Any(c => c.SearchingCalendar);
        bool ready = !busy && selected.Any(c => c.CanRefresh);
        CalendarButton.IsEnabled = ready;
        CalendarButton.Content = selected.Any(c => c.Calendar?.Months.Count > 0) ? Ui.T("録画日を更新") : Ui.T("録画日を取得");
        OlderCalendarButton.IsEnabled = ready && selected.Any(c => c.Calendar?.Months.Count > 0);
        AvailableDays.IsEnabled = options.Length > 0 && !busy && selected.Any(c => c.CanRefresh)
            && !Cameras.Any(c => c.SearchingHistory);
    }

    // The two lines above the list. While a search runs, only these are written again, for the seconds waited.
    private void ShowSearches()
    {
        var selected = SelectedCameras;
        HistoryStatus.Text = _historyDate == null ? "" : string.Join("　｜　", selected.Select(c =>
            c.HistoryDay != _historyDate ? Ui.F($"{c.Label} 未検索")
                : c.SearchingHistory ? Ui.F($"{c.Label} 検索中（{c.SearchSeconds}秒）")
                : c.HistoryError == null ? Ui.F($"{c.Label} {c.HistoryClips.Length:N0}件") : $"{c.Label} {c.HistoryError}"));
        int days = AvailableDays.Items.Count;
        var status = selected.Where(c => c.SearchingCalendar || c.CalendarError != null)
            .Select(c => c.Label + " " + (c.SearchingCalendar ? Ui.F($"録画日を取得中（{c.SearchSeconds}秒）") : c.CalendarError)).ToArray();
        CalendarStatus.Text = status.Length > 0 ? string.Join("　｜　", status)
            : days > 0 ? Ui.F($"録画がある日 {days:N0}日")
            : selected.All(c => c.Calendar?.Months.Count > 0) ? Ui.T("取得した期間に録画はありません") : Ui.T("録画日を取得すると、ここから選べます");
    }

    private static DateOnly CalendarMonth()
    {
        var today = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
        return new DateOnly(today.Year, today.Month, 1);
    }

    private void LoadCalendar(object sender, RoutedEventArgs e)
    {
        foreach (var camera in SelectedCameras) camera.SearchCalendar(CalendarMonth().AddMonths(-11));
    }

    private void LoadOlderCalendar(object sender, RoutedEventArgs e)
    {
        foreach (var camera in SelectedCameras)
        {
            var oldest = camera.Calendar?.Months.Keys.Order().FirstOrDefault();
            if (DateOnly.TryParseExact(oldest + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var month) && month.Year > 1)
                camera.SearchCalendar(month.AddMonths(-12));
        }
    }

    private void AvailableDayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingAvailableDays || AvailableDays.SelectedItem is not AvailableDay option) return;
        RecordingDate.SelectedDate = option.Day.ToDateTime(TimeOnly.MinValue);
        SearchDate(sender, e);
    }

    private void UpdateSearchButton()
    {
        SearchButton.IsEnabled = RecordingDate.SelectedDate is DateTime value && value <= RecordingDate.DisplayDateEnd
            && SelectedCameras.Any(c => c.CanRefresh) && !Cameras.Any(c => c.SearchingHistory || c.SearchingCalendar);
    }

    private void RecordingDateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_filter != null) UpdateSearchButton();
    }

    private void SearchDate(object sender, RoutedEventArgs e)
    {
        if (!SearchButton.IsEnabled || RecordingDate.SelectedDate is not DateTime value) return;
        _historyDate = DateOnly.FromDateTime(value);
        foreach (var panel in SelectedCameras) panel.SearchHistory(_historyDate.Value);
        Display();
    }

    private void ShowRecent(object sender, RoutedEventArgs e)
    {
        _historyDate = null;
        Display();
    }

    internal CameraPanel VerificationCamera(bool battery) => Cameras.LastOrDefault(c => c.IsBattery == battery) ?? Cameras[^1];

    internal async Task<Clip[]> VerifyHistoryAsync(DateOnly day, bool byDate = false)
    {
        var camera = VerificationCamera(battery: !byDate);
        _cameraFilters[Array.IndexOf(Cameras, camera)].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (byDate)
        {
            RecordingDate.SelectedDate = day.ToDateTime(TimeOnly.MinValue);
            SearchButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else
        {
            CalendarButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await camera.RefreshTask;
            if (AvailableDays.ItemsSource is not AvailableDay[] options || options.FirstOrDefault(d => d.Day == day) is not { } option)
                throw new InvalidOperationException(camera.CalendarError ?? "The recording day was not listed");
            AvailableDays.SelectedItem = option;
        }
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
        Display();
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
        window.Changed += Display;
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
