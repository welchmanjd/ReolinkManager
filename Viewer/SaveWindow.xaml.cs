// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace ReolinkManager;

/// <summary>Saves recordings one after another and shows how far it is.</summary>
public partial class SaveWindow : Window
{
    private readonly SaveItem[] _items;
    private readonly CameraPanel[] _cameras;
    private readonly CancellationToken _closing;
    private string _folder;
    private CancellationTokenSource? _stop;
    private CameraPanel? _waking;
    private bool _closeWhenDone;
    private readonly HashSet<string> _left = []; // Cameras that cannot be reached. Their other recordings would only fail too.
    internal bool Saving => _stop != null;
    /// <summary>Whether recordings of this camera are still to be fetched. Between two of them the camera only looks free.</summary>
    internal bool Needs(CameraPanel camera) => Saving && !_left.Contains(camera.Key) && _items.Any(item => item.Clip.Key == camera.Key && item.State == SaveState.Waiting);
    internal Task Finished { get; private set; } = Task.CompletedTask;
    internal event Action? Changed;

    internal SaveWindow(SaveItem[] items, CameraPanel[] cameras, string folder, CancellationToken closing)
    {
        InitializeComponent();
        _items = items;
        _cameras = cameras;
        _folder = folder;
        _closing = closing;
        foreach (var camera in _cameras) camera.Changed += ShowWake;
        Closed += (_, _) =>
        {
            foreach (var camera in _cameras) camera.Changed -= ShowWake;
            foreach (var key in _items.Select(item => item.Clip.Key).Distinct()) CameraService.ForgetSaveList(key);
        };
    }

    /// <summary>Saves everything that is not saved yet: at first all of them, later what failed or was not reached.</summary>
    internal void Begin()
    {
        if (!Saving && !_closing.IsCancellationRequested) Finished = SaveAsync();
    }

    private async Task SaveAsync()
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(_closing);
        var token = _stop.Token;
        string folder = _folder;
        var queue = _items.Where(item => item.State is SaveState.Waiting or SaveState.Failed).ToArray();
        foreach (var item in queue) item.State = SaveState.Waiting;
        var notes = new List<string>();
        _left.Clear();
        var timeouts = new Dictionary<string, int>(); // In a row, for each camera.
        ShowRunning();
        try
        {
            foreach (var group in _items.GroupBy(item => item.Clip.Key))
                CameraService.KeepSaveList(group.Key, group.Select(item => item.Clip));
            for (int i = 0; i < queue.Length && !token.IsCancellationRequested; ++i)
            {
                var item = queue[i];
                var camera = _cameras.Single(c => c.Key == item.Clip.Key);
                if (_left.Contains(camera.Key)) continue;
                ShowItem(item, i + 1, queue.Length);
                if (item.Twin)
                {
                    Fail(item, "name", "same_name", Ui.T("同じ名前になる録画が、一覧にもう1本あります"));
                    continue;
                }
                string target = Path.Combine(folder, item.Name), stage = "connect";
                void Answered(bool inTime, bool goOn = true)
                {
                    int late = timeouts[camera.Key] = inTime ? 0 : timeouts.GetValueOrDefault(camera.Key) + 1;
                    if (goOn && late < 2) return;
                    _left.Add(camera.Key);
                    if (queue.Skip(i + 1).Any(next => next.Clip.Key == camera.Key))
                        notes.Add(Ui.F($"{camera.Label}の残りの録画は、同じ理由で失敗するため飛ばしました。"));
                }
                try
                {
                    // A network folder can answer slowly, so do not hold up the window.
                    var (ready, exists) = await Task.Run(() => (Directory.Exists(folder), File.Exists(target)), token);
                    if (exists) { item.State = SaveState.Existing; continue; }
                    if (!ready) throw new DirectoryNotFoundException();
                    _waking = camera;
                    string file = await camera.FetchToSave(item.Clip, percent =>
                    {
                        if (token.IsCancellationRequested) return;
                        stage = "receive";
                        Bar.IsIndeterminate = false;
                        Bar.Value = percent;
                        Notice.Text = "";
                    }, token);
                    Answered(inTime: true);
                    stage = "write";
                    // Without the token here: Place has to run after a stop too, to remove the fetched file.
                    item.State = await Task.Run(() => SaveFiles.Place(file, target, token)) ? SaveState.Saved : SaveState.Existing;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (PlaybackDownloadException e)
                {
                    Fail(item, stage, e.Code, Reason(e));
                    if (e.Code == "FileNotFoundError") { notes.Add(e.Message); break; } // FFmpeg is missing.
                    if (e.Code == "disk_full") break; // Long recordings of every camera would be received in vain.
                    Answered(inTime: e.Code != "timeout", goOn: !e.EndsCamera);
                }
                catch (InvalidDataException e) // The Python environment is missing.
                {
                    Fail(item, stage, "python", e.Message);
                    break;
                }
                catch (Exception e) when (stage == "write" || e is DirectoryNotFoundException)
                {
                    string problem = SaveFiles.FolderProblem(e);
                    Fail(item, "write", e.GetType().Name, problem);
                    break;
                }
                catch (OperationCanceledException) // The time limit of this recording.
                {
                    Fail(item, stage, "time_limit", Ui.T("時間内に受け取れませんでした"));
                    Answered(inTime: false);
                }
                catch (Exception e)
                {
                    Fail(item, stage, e.GetType().Name, Ui.T("取得できませんでした"));
                    Answered(inTime: true);
                }
                finally { _waking = null; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) // The list for camera.py could not be written.
        {
            notes.Add(Ui.T("保存を始められませんでした。アプリのフォルダに書き込めるかを確かめてください。"));
        }
        finally
        {
            bool stopped = token.IsCancellationRequested;
            _stop.Dispose();
            _stop = null;
            ShowResult(stopped, notes);
        }
    }

    private static string Reason(PlaybackDownloadException e) => e.Code switch
    {
        "ClipUnclear" => Ui.T("前後の録画との区切りを確かめられませんでした"),
        "ClipUnavailable" or "NoDataError" or "UnexpectedDataError" => Ui.T("録画を最後まで受け取れませんでした"),
        _ => e.Message
    };

    private static void Fail(SaveItem item, string stage, string code, string reason)
    {
        item.State = SaveState.Failed;
        item.Reason = reason;
        SaveFiles.Log(item.Clip, stage, code);
    }

    private static string Describe(SaveItem item) => $"{item.Clip.Start:MM/dd HH:mm:ss}　{item.Clip.Location}";

    private void ShowRunning()
    {
        Heading.Text = Ui.T("録画を保存しています");
        Current.Text = Notice.Text = "";
        Bar.Visibility = Visibility.Visible;
        FailureArea.Visibility = Again.Visibility = OpenFolder.Visibility = Visibility.Collapsed;
        ChangeFolder.IsEnabled = false;
        Folder.Text = Ui.F($"保存先　{_folder}");
        Finish.Content = Ui.T("中止");
        Finish.IsEnabled = true;
        Changed?.Invoke();
    }

    private void ShowItem(SaveItem item, int number, int count)
    {
        Current.Text = Ui.F($"{number} / {count}本") + "　　" + Describe(item);
        Bar.IsIndeterminate = true;
        Notice.Text = "";
    }

    // While a battery camera is being woken, show the same text as its card.
    private void ShowWake()
    {
        if (Saving && _waking?.WakeText is string text) Notice.Text = text;
    }

    private void ShowResult(bool stopped, List<string> notes)
    {
        int Count(SaveState state) => _items.Count(item => item.State == state);
        var failed = _items.Where(item => item.State == SaveState.Failed).ToArray();
        bool all = failed.Length == 0 && Count(SaveState.Waiting) == 0;
        Heading.Text = stopped ? Ui.T("保存を中止しました") : all ? Ui.T("保存が終わりました") : Ui.T("保存できなかった録画があります");
        Current.Text = Ui.F($"保存 {Count(SaveState.Saved)}本　｜　保存済み {Count(SaveState.Existing)}本　｜　失敗 {failed.Length}本　｜　未処理 {Count(SaveState.Waiting)}本");
        Bar.IsIndeterminate = false;
        Bar.Visibility = Visibility.Collapsed;
        Notice.Text = string.Join("\n", notes);
        Failures.ItemsSource = failed.Select(item => $"{Describe(item)}　{item.Reason}").ToArray();
        FailureArea.Visibility = failed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Again.Visibility = all ? Visibility.Collapsed : Visibility.Visible;
        OpenFolder.Visibility = Visibility.Visible;
        ChangeFolder.IsEnabled = true;
        Finish.Content = Ui.T("閉じる");
        Finish.IsEnabled = true;
        Changed?.Invoke();
        if (_closeWhenDone && !_closing.IsCancellationRequested) Close();
    }

    private void Stop()
    {
        Heading.Text = Ui.T("中止しています…");
        Finish.IsEnabled = false;
        _stop?.Cancel();
    }

    private void StopOrClose(object sender, RoutedEventArgs e)
    {
        if (Saving) Stop(); else Close();
    }

    // Closing the window while it saves also stops. It closes as soon as the camera is logged out.
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!Saving) return;
        e.Cancel = _closeWhenDone = true;
        Stop();
    }

    private void TryAgain(object sender, RoutedEventArgs e) => Begin();

    private void Change(object sender, RoutedEventArgs e)
    {
        if (SaveFiles.ChooseFolder(this, Ui.T("保存先のフォルダを選んでください")) is not string folder) return;
        _folder = folder;
        Folder.Text = Ui.F($"保存先　{_folder}");
    }

    private void ShowFolder(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_folder) { UseShellExecute = true }); }
        catch (Exception problem) when (problem is Win32Exception or IOException)
        {
            Notice.Text = Ui.T("保存先のフォルダを開けませんでした。");
        }
    }
}
