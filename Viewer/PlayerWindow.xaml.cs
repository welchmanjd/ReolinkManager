// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using LibVLCSharp.Shared;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Player = LibVLCSharp.Shared.MediaPlayer;

namespace ReolinkManager;

public partial class PlayerWindow : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _waiting = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
    private long _waitingSince;
    private LibVLC? _engine;
    private Player? _player;
    private Clip _clip = null!;
    private CameraPanel _camera = null!;
    private CancellationTokenSource? _request;
    private string? _file;
    private bool _main, _muted, _settingTime, _ended, _closed;
    private float _rate = 1f;
    private long _resume;
    private long? _videoStarting;
    private bool _allowFallback, _autoSwitched;
    private long _stepTarget, _steppedAt;
    private const double MaxZoom = 8;
    // The part of the picture in view, in fractions of its width and height. It keeps the picture's shape.
    private Rect _view = new(0, 0, 1, 1);
    private Point? _dragFrom;
    private bool _dragged, _savingImage;
    private readonly DispatcherTimer _noted = new() { Interval = TimeSpan.FromSeconds(4) };
    internal Task Finished { get; private set; } = Task.CompletedTask;

    public PlayerWindow()
    {
        InitializeComponent();
        ShowPlaybackChoices();
        _timer.Tick += Tick;
        _waiting.Tick += (_, _) => ShowWake();
        _noted.Tick += (_, _) => ShowQuality();
        Closed += (_, _) =>
        {
            _closed = true;
            _noted.Stop();
            ShowWaiting(false);
            if (_camera != null) _camera.Changed -= ShowWake;
            _request?.Cancel();
            ReleaseClip();
            _engine?.Dispose();
        };
    }

    internal void OpenClip(CameraPanel camera, Clip clip)
    {
        if (_camera != null) _camera.Changed -= ShowWake;
        _camera = camera;
        camera.Changed += ShowWake;
        _clip = clip;
        Heading.Text = Title = Ui.F($"{clip.Location}　SDカード録画");
        Stamp.Text = $"{clip.Start:yyyy/MM/dd  HH:mm:ss}  –  {clip.End:HH:mm:ss}";
        _view = new Rect(0, 0, 1, 1);
        LoadClip(true, 0, allowFallback: true);
    }

    private void ReleaseClip()
    {
        _timer.Stop();
        _videoStarting = null;
        if (_player != null)
        {
            _player.Stop();
            Screen.MediaPlayer = null;
            _player.Dispose();
            _player = null;
        }
        if (_file != null) RemoveTemp(_file);
        _file = null;
    }

    private static void RemoveTemp(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void LoadClip(bool main, long resume, bool allowFallback = false, bool autoSwitched = false)
    {
        _request?.Cancel();
        ReleaseClip();
        _main = main;
        _allowFallback = allowFallback;
        _autoSwitched = autoSwitched;
        _resume = resume;
        _ended = false;
        ShowVideo(false);
        ShowWaiting(true);
        Message.Visibility = Loading.Visibility = Visibility.Visible;
        Retry.Visibility = Visibility.Collapsed;
        Loading.IsIndeterminate = true;
        Notice.Text = LoadingText();
        Controls.IsEnabled = Seek.IsEnabled = Sound.IsEnabled = Speed.IsEnabled = false;
        Sound.Visibility = Visibility.Visible;
        NoSound.Visibility = Visibility.Collapsed;
        Sub.Background = main ? Brushes.WhiteSmoke : Brushes.Turquoise;
        Main.Background = main ? Brushes.Turquoise : Brushes.WhiteSmoke;
        ShowQuality();
        Pause.Content = Ui.T("一時停止");
        SetTime(resume, _clip.Seconds * 1000);
        _request = new CancellationTokenSource();
        Finished = FetchAsync(Finished, _request, _camera, _clip, main);
    }

    private void ShowQuality()
    {
        _noted.Stop();
        Status.Text = _main ? Ui.T("高画質 4K") : Ui.T("標準画質");
    }

    // Shows a short message in place of the quality for a few seconds.
    private void Note(string text)
    {
        if (_closed) return;
        _noted.Stop();
        Status.Text = text;
        _noted.Start();
    }

    private void ShowVideo(bool shown)
    {
        Screen.Visibility = shown ? Visibility.Visible : Visibility.Hidden;
        ClickLayer.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowWaiting(bool waiting)
    {
        Spinner.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        SpinnerTurn.BeginAnimation(RotateTransform.AngleProperty, waiting
            ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
        _waitingSince = Stopwatch.GetTimestamp();
        _waiting.IsEnabled = waiting;
    }

    // Until the recording starts to arrive, show the seconds waited. A battery camera that is being woken has its own text.
    private void ShowWake()
    {
        if (Message.Visibility == Visibility.Visible && Loading.Visibility == Visibility.Visible && Loading.IsIndeterminate)
            Notice.Text = _camera.WakeText ?? LoadingText();
    }

    private string LoadingText(int? percent = null)
    {
        string status = _autoSwitched ? Ui.T("標準画質に切り替えて読み込んでいます…") : Ui.T("SDカードから録画を読み込んでいます…");
        if (percent is int value) return $"{status}　{value}%";
        int seconds = (int)Stopwatch.GetElapsedTime(_waitingSince).TotalSeconds;
        return seconds > 0 ? $"{status}　{seconds}{Ui.T(" 秒")}" : status;
    }

    private async Task FetchAsync(Task previous, CancellationTokenSource request, CameraPanel camera, Clip clip, bool main)
    {
        var token = request.Token;
        try
        {
            // Finish assigning the current task before a failure can queue its replacement.
            await Task.Yield();
            await previous;
            token.ThrowIfCancellationRequested();
            if (_engine == null)
            {
                Core.Initialize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC"));
                // Without no-snapshot-preview and no-osd, a saved image and the path of its temporary file would appear on the video.
                _engine = new LibVLC("--no-video-title-show", "--no-sub-autodetect-file", "--no-metadata-network-access",
                    "--no-snapshot-preview", "--no-osd", "--quiet");
            }
            var file = await camera.Download(clip, main, pct =>
            {
                if (token.IsCancellationRequested) return;
                Loading.IsIndeterminate = false;
                Loading.Value = pct;
                Notice.Text = LoadingText(pct);
            }, token);
            if (token.IsCancellationRequested) { RemoveTemp(file); return; }
            _file = file;
            _player = new Player(_engine);
            using var media = new Media(_engine, file, FromType.FromPath);
            _player.EnableKeyInput = false;
            _player.EnableMouseInput = false;
            ShowWaiting(false);
            Message.Visibility = Visibility.Collapsed;
            ShowVideo(true);
            Screen.MediaPlayer = _player;
            if (!_player.Play(media))
            {
                PlaybackFailed(Ui.T("動画を開けませんでした。"));
                return;
            }
            _videoStarting = Stopwatch.GetTimestamp();
            _player.Mute = _muted;
            _timer.Start();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (PlaybackDownloadException e) when (!token.IsCancellationRequested)
        {
            if (e.CanTryOtherQuality) PlaybackFailed(e.Message);
            else Error(e.Message);
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested)
                Error(e is InvalidDataException ? e.Message :
                    _engine == null ? Ui.T("VLCの読み込みに失敗しました。64ビット版のVLCを確認してください。") :
                    Ui.T("録画を読み込めませんでした。接続と録画一覧を確認してください。"));
        }
        finally
        {
            if (_request == request) _request = null;
            request.Dispose();
        }
    }

    private void PlaybackFailed(string message)
    {
        if (_allowFallback && _main)
        {
            LoadClip(false, (long)Seek.Value, autoSwitched: true);
            return;
        }
        Error(_autoSwitched ? Ui.T("標準画質と高画質4Kの両方で再生できませんでした。一覧やカメラの接続を確認してください。") : message);
    }

    private void Error(string text)
    {
        ReleaseClip();
        ShowVideo(false);
        ShowWaiting(false);
        Loading.Visibility = Visibility.Hidden;
        Message.Visibility = Retry.Visibility = Visibility.Visible;
        Notice.Text = text;
        Controls.IsEnabled = Seek.IsEnabled = Sound.IsEnabled = Speed.IsEnabled = false;
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (_player == null || _closed) return;
        var state = _player.State;
        if (state == VLCState.Error)
        {
            PlaybackFailed(Ui.T("動画を再生できません。別の画質もお試しください。"));
            return;
        }
        if (_videoStarting is long started)
        {
            if (_player.VoutCount > 0)
            {
                _videoStarting = null;
                if (Zoomed) ShowView(); // Another quality of the same recording keeps the part in view.
            }
            else if (state == VLCState.Ended || Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(12))
            {
                PlaybackFailed(Ui.T("映像を表示できませんでした。"));
                return;
            }
        }
        if (state == VLCState.Ended)
        {
            _ended = true;
            Pause.Content = Ui.T("再生");
            SetTime((long)Seek.Maximum, (long)Seek.Maximum);
            _timer.Stop();
            return;
        }
        if (_player.Length <= 0 || state is not (VLCState.Playing or VLCState.Paused)) return;
        if (!Controls.IsEnabled)
        {
            Controls.IsEnabled = Seek.IsEnabled = Speed.IsEnabled = true;
            if (_player.SetRate(_rate) != 0) _rate = 1f;
            ShowPlaybackChoices();
            _player.Mute = _muted;
            if (_resume > 0) _player.Time = Math.Min(_resume, _player.Length - 1);
            _resume = 0;
        }
        if (!Sound.IsEnabled)
        {
            bool hasAudio = _player.AudioTrackDescription.Any(track => track.Id >= 0);
            Sound.IsEnabled = hasAudio;
            Sound.Visibility = hasAudio ? Visibility.Visible : Visibility.Collapsed;
            NoSound.Visibility = hasAudio ? Visibility.Collapsed : Visibility.Visible;
        }
        Pause.Content = state == VLCState.Playing ? Ui.T("一時停止") : Ui.T("再生");
        if (!Seek.IsMouseCaptureWithin && !JustStepped) SetTime(_player.Time, _player.Length);
    }

    private static string Clock(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"mm\:ss");

    private void SetTime(long ms, long length)
    {
        _settingTime = true;
        Seek.Maximum = Math.Max(1, length);
        Seek.Value = ms;
        _settingTime = false;
        Position.Text = Clock(ms);
        Length.Text = Clock(length);
    }

    private void Jump(long ms)
    {
        if (_player == null || !Controls.IsEnabled) return;
        ms = Math.Clamp(ms, 0, (long)Seek.Maximum - 1);
        if (_ended)
        {
            _ended = false;
            _player.Stop();
            _player.Play();
            _resume = ms;
            Controls.IsEnabled = Speed.IsEnabled = Sound.IsEnabled = false;
            _timer.Start();
        }
        else _player.Time = ms;
        Position.Text = Clock(ms);
    }

    private void SeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_settingTime) Jump((long)e.NewValue);
    }

    private void Toggle(object sender, RoutedEventArgs e)
    {
        if (_player == null || !Controls.IsEnabled) return;
        if (_ended) Jump(0);
        else _player.SetPause(_player.IsPlaying);
    }

    private void VideoPressed(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        // The clickable layer lives in its own small window above the video. Keep the keys working in this one.
        Activate();
        // Every click pauses or resumes at once, so the picture stops where the user clicked.
        // A double click does nothing more: it was too easy to set off by accident.
        // While zoomed the press may start a drag instead, so a click counts when the button comes up.
        if (!Zoomed) Toggle(this, new RoutedEventArgs());
        else if (ClickLayer.CaptureMouse())
        {
            _dragFrom = e.GetPosition(ClickLayer);
            _dragged = false;
        }
    }

    private void VideoDragged(object sender, MouseEventArgs e)
    {
        if (_dragFrom != null) DragTo(e.GetPosition(ClickLayer));
    }

    private void VideoReleased(object sender, MouseButtonEventArgs e)
    {
        if (_dragFrom == null) return;
        e.Handled = true;
        bool click = !_dragged;
        ClickLayer.ReleaseMouseCapture();
        if (click) Toggle(this, new RoutedEventArgs());
    }

    private void DragEnded(object sender, MouseEventArgs e)
    {
        _dragFrom = null;
        ClickLayer.Cursor = null;
    }

    private bool Zoomed => _view.Width < 1;

    // The wheel can arrive here from the layer above the video or, with some mouse settings, from this window itself.
    private void WheelTurned(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        ZoomAt(e.GetPosition(ClickLayer), Math.Pow(1.25, e.Delta / 120.0));
    }

    // The point under the mouse stays where it is.
    private void ZoomAt(Point mouse, double factor)
    {
        if (_ended || PictureArea() is not Rect area) return;
        double size = Math.Clamp(_view.Width / factor, 1 / MaxZoom, 1);
        if (size > 0.999) size = 1; // Rounding must not leave it a hair short of the whole picture.
        double x = Math.Clamp((mouse.X - area.X) / area.Width, 0, 1), y = Math.Clamp((mouse.Y - area.Y) / area.Height, 0, 1);
        MoveView(_view.X + x * (_view.Width - size), _view.Y + y * (_view.Height - size), size);
    }

    private void DragTo(Point mouse)
    {
        if (_dragFrom is not Point from || PictureArea() is not Rect area) return;
        var moved = mouse - from;
        if (!_dragged && Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragged = true;
        _dragFrom = mouse;
        ClickLayer.Cursor = Cursors.SizeAll;
        MoveView(_view.X - moved.X / area.Width * _view.Width, _view.Y - moved.Y / area.Height * _view.Height, _view.Width);
    }

    private void MoveView(double x, double y, double size)
    {
        _view = new Rect(Math.Clamp(x, 0, 1 - size), Math.Clamp(y, 0, 1 - size), size, size);
        ShowView();
    }

    private (int Width, int Height)? PictureSize()
    {
        uint width = 0, height = 0;
        return _player != null && _player.Size(0, ref width, ref height) && width > 0 && height > 0 ? ((int)width, (int)height) : null;
    }

    // Where the picture is drawn on the layer. A window of another shape has black bars beside it.
    private Rect? PictureArea()
    {
        double width = ClickLayer.ActualWidth, height = ClickLayer.ActualHeight;
        if (PictureSize() is not var (w, h) || width <= 0 || height <= 0) return null;
        double scale = Math.Min(width / w, height / h);
        return new Rect((width - w * scale) / 2, (height - h * scale) / 2, w * scale, h * scale);
    }

    // LibVLC 3 takes the borders to cut away: left+top+right+bottom. Its other form, WxH+X+Y, cuts the wrong part.
    private void ShowView()
    {
        if (PictureSize() is not var (w, h)) return;
        static int Even(double pixels) => (int)Math.Round(pixels / 2) * 2;
        int left = Even(_view.X * w), top = Even(_view.Y * h), width = Even(_view.Width * w), height = Even(_view.Height * h);
        _player!.CropGeometry = Zoomed
            ? FormattableString.Invariant($"{left}+{top}+{Math.Max(0, w - left - width)}+{Math.Max(0, h - top - height)}") : null;
    }

    private bool CanSaveImage => !_savingImage && _file != null && Controls.IsEnabled && !_ended && _player is { VoutCount: > 0 };

    private void PrepareVideoMenu(object sender, ContextMenuEventArgs e) => MenuSaveImage.IsEnabled = CanSaveImage;

    // Keep the keys working, as after a click. Not if the menu closed because the user went to another window.
    private void VideoMenuClosed(object sender, RoutedEventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (!_closed && GetWindow(ClickLayer) is { IsActive: true }) Activate();
    });

    private async void SaveImage(object sender, RoutedEventArgs e)
    {
        if (!CanSaveImage) return;
        var saving = SaveImageAsync();
        SaveFiles.Track(saving);
        await saving;
    }

    // Saves the frame in view as PNG. While zoomed, that is only the part in view.
    private async Task SaveImageAsync()
    {
        var at = _clip.Start.AddMilliseconds(_player!.Time);
        string stem = SaveFiles.Stem(_clip, at, ((MainWindow)Owner).Cameras.Select(c => c.Label));
        // Taken before the folder is chosen, because the video may be playing. VLC would also read % and $ in a chosen path.
        string picture = Path.Combine(Path.GetDirectoryName(_file)!, Guid.NewGuid().ToString("N") + ".png");
        _savingImage = true;
        try
        {
            if (!_player.TakeSnapshot(0, picture, 0, 0) || !File.Exists(picture)) Note(Ui.T("画像を保存できませんでした"));
            else if (SaveFiles.CurrentFolder(this) is string folder)
            {
                await Task.Run(() => SaveFiles.PlaceImage(picture, folder, stem)); // A shared folder can be slow.
                Note(Ui.T("画像を保存しました"));
            }
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { Note(SaveFiles.FolderProblem(problem)); }
        finally
        {
            RemoveTemp(picture);
            _savingImage = false;
        }
    }

    // F maximizes the window, as its maximize button does, so the title bar and the seek bar stay in view.
    private void SwitchMaximized() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    // The player reports its new time a little after a jump, so for a moment the next arrow key counts from the last target.
    private bool JustStepped => _steppedAt != 0 && Stopwatch.GetElapsedTime(_steppedAt) < TimeSpan.FromMilliseconds(700);

    // The arrow keys move one second, because the part worth watching in a recording is often only about ten seconds long.
    private void Step(long ms)
    {
        if (_player == null || !Controls.IsEnabled) return;
        long from = _ended ? (long)Seek.Maximum : JustStepped ? _stepTarget : _player.Time;
        _stepTarget = Math.Clamp(from + ms, 0, (long)Seek.Maximum - 1);
        _steppedAt = Stopwatch.GetTimestamp();
        Jump(_stepTarget);
        SetTime(_stepTarget, (long)Seek.Maximum);
    }

    // The period key shows the next frame and leaves the video paused. LibVLC 3 can step forward only.
    private void NextFrame()
    {
        if (_player == null || !Controls.IsEnabled || _ended) return;
        _steppedAt = 0;
        _player.NextFrame();
    }

    private void ChangeSound(object sender, RoutedEventArgs e)
    {
        if (_player == null || !Sound.IsEnabled) return;
        _muted = sender == SoundOff;
        _player.Mute = _muted;
        ShowPlaybackChoices();
    }

    private void ChangeSpeed(object sender, RoutedEventArgs e)
    {
        if (_player == null || !Speed.IsEnabled) return;
        float rate = sender == DoubleSpeed ? 2f : 1f;
        if (_ended || _player.SetRate(rate) == 0)
        {
            _rate = rate;
            ShowPlaybackChoices();
        }
    }

    private void ShowPlaybackChoices()
    {
        ShowChoice(NormalSpeed, "1×", _rate == 1f);
        ShowChoice(DoubleSpeed, "2×", _rate == 2f);
        ShowChoice(SoundOff, Ui.T("消音"), _muted);
        ShowChoice(SoundOn, Ui.T("音あり"), !_muted);
    }

    private static void ShowChoice(Button button, string label, bool selected)
    {
        button.Content = selected ? $"✓ {label}" : label;
        button.Background = selected ? Brushes.Turquoise : Brushes.WhiteSmoke;
    }

    private void ChangeQuality(object sender, RoutedEventArgs e)
    {
        if ((sender == Main) != _main) LoadClip(!_main, _ended ? 0 : (long)Seek.Value);
    }

    private void TryAgain(object sender, RoutedEventArgs e)
    {
        if (_autoSwitched) LoadClip(true, 0, allowFallback: true);
        else LoadClip(_main, 0, _allowFallback);
    }

    private void KeysPressed(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.F: SwitchMaximized(); break;
            case Key.Space: Toggle(sender, e); break;
            case Key.Left: Step(-1000); break;
            case Key.Right: Step(1000); break;
            case Key.OemPeriod: NextFrame(); break;
            default: return;
        }
        e.Handled = true;
    }

    internal static async Task<int> VerifyAsync(MainWindow owner, DateOnly? historyDay = null, DateTime? priorityStart = null)
    {
        string report = priorityStart != null ? "quality-check.txt" : historyDay != null ? "history-check.txt" : "player-check.txt";
        var path = Path.Combine(CameraService.Root, ".local", report);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var log = new StreamWriter(path) { AutoFlush = true };
        static void Offscreen(Window window)
        {
            window.ShowInTaskbar = window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = window.Top = -24000;
        }
        Offscreen(owner);
        owner.Show();
        var p = owner.GetPlayer();
        Offscreen(p);
        var files = new List<string>();
        try
        {
            if (!Equals(p.SoundOn.Content, Ui.T("✓ 音あり"))) throw new InvalidOperationException("Default audio is not on");
            p._muted = true;
            p.ShowPlaybackChoices();
            var history = historyDay is DateOnly day ? await owner.VerifyHistoryAsync(day, priorityStart != null) : null;
            if (history != null) log.WriteLine($"{historyDay:yyyy-MM-dd}: {history.Length} historical entries");
            foreach (var camera in history == null ? owner.Cameras : [owner.VerificationCamera(battery: priorityStart == null)])
            {
                var clip = (history ?? camera.Clips).FirstOrDefault(c => priorityStart is DateTime start
                    ? c.Start == start : c.Seconds >= 8 && c.Seconds <= 35);
                if (clip == null)
                {
                    log.WriteLine($"{camera.Key} skipped, no short recording in the current index");
                    continue;
                }
                owner.Table.ScrollIntoView(clip);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                owner.Table.UpdateLayout();
                if (owner.Table.ItemContainerGenerator.ContainerFromItem(clip) is not System.Windows.Controls.DataGridRow row)
                    throw new InvalidOperationException("Row unavailable");
                row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Control.MouseDoubleClickEvent });
                if (!p.IsVisible || p._clip != clip || !p._main || !p._allowFallback)
                    throw new InvalidOperationException("Row double click did not request 4K first");
                log.WriteLine($"{camera.Key} row double click requested 4K first");
                await VerifyCurrent();
                if (priorityStart != null)
                {
                    if (!p._main || p._autoSwitched) throw new InvalidOperationException("The clip did not play directly in 4K");
                    log.WriteLine("4K displayed directly without a manual switch");
                }
                if (camera == owner.Cameras[0])
                {
                    if (p._main) p.ChangeQuality(p.Sub, new RoutedEventArgs());
                    await VerifyCurrent();
                    if (p._main) throw new InvalidOperationException("Manual standard selection did not persist");

                    p.OpenClip(camera, clip);
                    // Inject a playback failure while the 4K request is queued.
                    p.PlaybackFailed("Test: simulated 4K failure");
                    await VerifyCurrent();
                    if (p._main || !p._autoSwitched || p._allowFallback)
                        throw new InvalidOperationException("4K failure did not switch to standard once");
                    log.WriteLine("Simulated 4K failure: standard displayed, no further auto-switch armed");
                }
                async Task VerifyCurrent()
                {
                    Task pending;
                    do
                    {
                        pending = p.Finished;
                        await pending;
                    } while (p.Finished != pending);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
                    while (p._request != null || p._player != null &&
                        (!p.Controls.IsEnabled || p._player.Time < 300 || p._player.VoutCount == 0))
                        await Task.Delay(100, timeout.Token);
                    if (p._player == null || p._file == null) throw new InvalidDataException();
                    files.Add(p._file);
                    p.Toggle(p.Pause, new RoutedEventArgs());
                    while (p._player.State != VLCState.Paused) await Task.Delay(60, timeout.Token);
                    if (p.Sound.IsEnabled)
                    {
                        p.ChangeSound(p.SoundOn, new RoutedEventArgs());
                        p.ChangeSound(p.SoundOff, new RoutedEventArgs());
                        log.WriteLine($"{camera.Key} audio track detected");
                    }
                    p.Seek.Value = 3000;
                    p.Toggle(p.Pause, new RoutedEventArgs());
                    while (!p._player.IsPlaying || p._player.Time < 3200) await Task.Delay(80, timeout.Token);
                    log.WriteLine($"{camera.Key} main={p._main}, length={p._player.Length}ms, pause/seek/resume OK");
                    if (camera == owner.Cameras[0] && !p._main)
                    {
                        p.ChangeSpeed(p.DoubleSpeed, new RoutedEventArgs());
                        if (p._player.Rate != 2f) throw new InvalidDataException("2× rejected");
                        long start = p._player.Time;
                        await Task.Delay(1600, timeout.Token);
                        if (p._player.Time - start < 2300) throw new InvalidDataException("2× playback too slow");
                        p.ChangeSpeed(p.NormalSpeed, new RoutedEventArgs());
                        if (p._player.Rate != 1f) throw new InvalidDataException("1× rejected");
                        log.WriteLine("2× playback and return to 1× OK");
                    }
                }
            }
            p.Close();
            await p.Finished;
            if (files.Count == 0) throw new InvalidDataException("No recordings tested");
            if (files.Any(File.Exists)) throw new IOException();
            log.WriteLine("Temporary files removed");
            return 0;
        }
        catch (Exception e)
        {
            log.WriteLine($"{e.GetType().Name}: {e.Message} {p._player?.State} {p._player?.Time} {p.Notice.Text}");
            if (!p._closed) p.Close();
            return 1;
        }
    }
}
