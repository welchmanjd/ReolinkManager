// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ReolinkManager;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        string[] args = e.Args;
        if (args is ["--lang", "en" or "ja", .. var remaining])
        {
            Ui.English = args[1] == "en";
            args = remaining;
        }
        base.OnStartup(e);
        if (args is ["--verify-playback"])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PlayerWindow.VerifyAsync(new MainWindow()));
            return;
        }
        if (args is ["--verify-settings"])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await VerifySettingsAsync(new MainWindow()));
            return;
        }
        if (args is ["--verify-history", var rawDate] && DateOnly.TryParseExact(rawDate, "yyyy-MM-dd", out var day))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PlayerWindow.VerifyAsync(new MainWindow(), day));
            return;
        }
        if (args is ["--verify-4k", var date, var time] &&
            DateTime.TryParseExact($"{date} {time}", "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var start))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await PlayerWindow.VerifyAsync(new MainWindow(), DateOnly.FromDateTime(start), start));
            return;
        }
        if (args is not ["--verify"] and not ["--verify-live"] and not ["--verify-all"])
        {
            var mainWindow = new MainWindow();
            bool verifyStartup = args is ["--verify-startup"];
            if (verifyStartup)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                mainWindow.ShowInTaskbar = mainWindow.ShowActivated = false;
                mainWindow.WindowStartupLocation = WindowStartupLocation.Manual;
                mainWindow.Left = mainWindow.Top = -24000;
            }
            mainWindow.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            mainWindow.RefreshOnStartup();
            if (verifyStartup)
            {
                await Task.WhenAll(mainWindow.Cameras.Select(c => c.RefreshTask));
                var results = mainWindow.Cameras.Select(c =>
                    $"{c.Key}: updated={c.IndexTime:O}, count={c.Clips.Length}, error={c.RefreshError ?? "none"}");
                File.WriteAllLines(Path.Combine(CameraService.Root, ".local", "startup-check.txt"), results);
                Shutdown(mainWindow.Cameras.Any(c => c.RefreshError != null) ? 1 : 0);
            }
            return;
        }

        // Offscreen check. Replace private imagery and file names before rendering.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var path = Path.Combine(CameraService.Root, ".local");
        Directory.CreateDirectory(path);
        try
        {
            var window = new MainWindow();
            var cameras = window.Cameras;
            if (cameras.Length == 0 || cameras.Where(c => !c.IsBattery).Any(c => !c.HasStill || c.IndexTime == null)) throw new InvalidDataException();
            if (window.Table.Items.Count != cameras.Sum(c => c.Clips.Length)) throw new InvalidDataException();
            if (args[0] != "--verify") await window.VerifyLiveAsync(args[0] == "--verify-all");
            var details = cameras.Select(c => $"{c.Key}: {c.Clips.Length} records, {c.Frames} live frames").ToArray();
            foreach (var c in cameras) c.Preview.Source = null;
            window.Table.ItemsSource = Enumerable.Range(0, 9).Select(i => new Clip(DateTime.Now.AddMinutes(-i-1),
                DateTime.Now.AddMinutes(-i-1).AddSeconds(28), 28, 13300000, $"sample_{i:D3}.mp4")
                { Location = cameras[i % cameras.Length].Label }).ToArray();
            var root = (FrameworkElement)window.Content;
            for (int i = 0; i < 3; ++i)
            {
                root.Measure(new Size(1100, 765));
                root.Arrange(new Rect(0, 0, 1100, 765));
                root.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            var bmp = new RenderTargetBitmap(1100, 765, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bmp));
            using (var stream = File.Create(Path.Combine(path, "layout.png"))) png.Save(stream);
            File.WriteAllLines(Path.Combine(path, "check.txt"), details);
            Shutdown(0);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(path, "check.txt"), ex.GetType().Name);
            Shutdown(1);
        }
    }

    private static async Task<int> VerifySettingsAsync(MainWindow window)
    {
        var results = await Task.WhenAll(window.Cameras.Select(async camera =>
        {
            try
            {
                var settings = await camera.ReadSettings();
                var view = new SettingsWindow(camera);
                camera.ApplySettingsSignal(settings);
                view.ShowSettings(settings);
                view.HideMinor.IsChecked = view.MainOnly.IsChecked = false;
                bool identity = new[] { "model", "hardware", "firmware" }.All(settings.Values.ContainsKey);
                bool schedule = settings.Values.ContainsKey("schedule") && settings.Values.ContainsKey("overwrite_mode");
                bool expanded = new[] { "uid", "build", "image_flip", "image_mirror", "ntp_enabled", "push_interval",
                    "push_schedule_hours", "email_recipient_count", "ftp_server_configured", "timelapse_overwrite" }
                    .All(settings.Values.ContainsKey);
                int diagnosticCount = settings.Uninterpreted?.Values.Sum(group => group.Count) ?? 0;
                int rows = view.SettingsTable.Items.Count;
                view.SearchBox.Text = Ui.T("プッシュ通知の送信間隔");
                bool filter = view.SettingsTable.Items.Count == 1;
                view.SearchBox.Clear();
                filter &= view.SettingsTable.Items.Count == rows;
                view.SearchBox.Text = "PushCfg.interval";
                filter &= view.SettingsTable.Items.Count == 1;
                view.SearchBox.Clear();
                string[] headers = ["元の項目名", "項目名の意味", "現在の設定値", "ユーザーの変更可否"];
                bool columns = view.SettingsTable.Columns.Select(column => column.Header?.ToString()).SequenceEqual(headers.Select(Ui.T));
                bool success = identity && schedule && expanded && filter && columns && diagnosticCount > 0 && rows > 125;
                string scanDetails = "";
                if (camera.IsBattery)
                {
                    success &= settings.Values.ContainsKey("battery") && camera.SignalLine.Contains("Wi-Fi ")
                        && camera.SignalLine.Contains(Ui.English ? "Battery " : "電池 ") && !camera.SignalLine.Contains("-10 dBm");
                    success &= settings.Uninterpreted?.GetValueOrDefault("battery") is { } battery
                        && battery.ContainsKey("voltage") && battery.ContainsKey("current");
                    var scan = await camera.ScanWifi();
                    view.ShowWifiScan(scan);
                    success &= !string.IsNullOrEmpty(scan.Ssid) && scan.Range != null
                        && (camera.SignalLine.Contains("dBm") && !camera.SignalLine.Contains("-10 dBm"));
                    scanDetails = $", scan candidates={scan.Count}, range={scan.MinDbm}…{scan.MaxDbm} dBm";
                }
                string header = camera.IsBattery ? $" [{camera.SignalLine}]" : "";
                return (success, Text: $"{camera.Key}: identity={identity}, schedule={schedule}, expanded={expanded}, filter={filter}, columns={columns}, values={settings.Values.Count}, unexplained={diagnosticCount}, rows={rows}{header}{scanDetails}, issues={string.Join(", ", settings.Errors.Keys)}");
            }
            catch (Exception e)
            {
                return (success: false, Text: $"{camera.Key}: {e.GetType().Name}");
            }
        }));
        var folder = Path.Combine(CameraService.Root, ".local");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, "settings-check.txt"), results.Select(result => result.Text));
        return results.All(result => result.success) ? 0 : 1;
    }
}
