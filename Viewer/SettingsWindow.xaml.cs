// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace ReolinkManager;

public partial class SettingsWindow : Window
{
    private readonly CameraPanel _camera;
    private sealed record SettingRow(string Group, string Original, string Label, string Value, string Editable, bool Minor, bool Main);
    // The values people check most often. The window shows only these at first.
    private static readonly HashSet<string> MainKeys = ["name", "model", "firmware", "signal", "battery", "battery_state", "sd_capacity", "sd_free"];
    private DeviceSettings? _settings;
    private WifiScan? _lastScan;
    private bool _reading, _scanning;
    private readonly CancellationTokenSource _closed = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly Stopwatch _waited = new();

    internal SettingsWindow(CameraPanel camera)
    {
        _camera = camera;
        InitializeComponent();
        Heading.Text = Ui.F($"{camera.Label}の機器情報と設定");
        MainOnly.IsChecked = true;
        if (!camera.IsTested)
        {
            Untested.Visibility = Visibility.Visible;
            Untested.Text = Ui.F($"動作未確認の機種です。動作を確認した機種は {CameraPanel.TestedModels} です。");
        }
        if (camera.IsBattery) ScanButton.Visibility = Visibility.Visible;
        camera.Changed += ShowWait;
        _timer.Tick += (_, _) => ShowWait();
        Closed += (_, _) =>
        {
            camera.Changed -= ShowWait;
            _timer.Stop();
            // Stop what this window started. Otherwise the camera stays in use after the window is gone.
            _closed.Cancel();
        };
    }

    // Show the seconds waited, so the window does not look stuck. A battery camera that is being woken has its own text.
    private void ShowWait()
    {
        int seconds = (int)_waited.Elapsed.TotalSeconds;
        if (_reading) Status.Text = _camera.WakeText ?? Ui.F($"設定を取得しています（{seconds}秒）");
        if (_scanning) WifiStatus.Text = _camera.WakeText ?? Ui.F($"電波強度を確認しています（{seconds}秒）");
    }

    private void StartWait()
    {
        _waited.Restart();
        _timer.Start();
        ShowWait();
    }

    private async void Read(object sender, RoutedEventArgs e)
    {
        if (!ReloadButton.IsEnabled) return;
        ReloadButton.IsEnabled = ScanButton.IsEnabled = false;
        _reading = true;
        StartWait();
        try
        {
            var settings = await _camera.ReadSettings(_closed.Token);
            _reading = false;
            _camera.ApplySettingsSignal(settings);
            ShowSettings(settings);
        }
        catch (Exception error)
        {
            _reading = false;
            Status.Text = error is InvalidDataException ? error.Message : Ui.T("カメラの設定を取得できませんでした");
            SettingsTable.ItemsSource = null;
        }
        finally { _reading = false; _timer.Stop(); ReloadButton.IsEnabled = ScanButton.IsEnabled = true; }
    }

    private async void Scan(object sender, RoutedEventArgs e)
    {
        ReloadButton.IsEnabled = ScanButton.IsEnabled = false;
        WifiStatus.Visibility = Visibility.Visible;
        _scanning = true;
        StartWait();
        try
        {
            var scan = await _camera.ScanWifi(_closed.Token);
            _scanning = false;
            ShowWifiScan(scan);
        }
        catch (Exception error)
        {
            _scanning = false;
            WifiStatus.Text = error is InvalidDataException ? error.Message : Ui.T("電波強度を確認できませんでした");
        }
        finally { _scanning = false; _timer.Stop(); ReloadButton.IsEnabled = ScanButton.IsEnabled = true; }
    }

    internal void ShowWifiScan(WifiScan scan)
    {
        _lastScan = scan;
        _camera.ApplyWifiScan(scan);
        if (_settings is { } settings) ShowSettings(settings);
        string connected = scan.ConnectedDbm is >= -127 and < 0 and not -10
            ? Ui.F($"接続中の電波 {scan.ConnectedDbm} dBm") : Ui.T("接続中の電波は取得できませんでした");
        string nearby = scan.Range is { } range
            ? Ui.F($"周辺にある同じ名前の電波 {range}（{scan.Count}件）") : Ui.T("周辺に同じ名前の電波はありません");
        WifiStatus.Text = $"{scan.Ssid}　{connected}　｜　{nearby}　{scan.CheckedAt:HH:mm:ss}";
    }

    // A grouped table keeps its first column widths when the window is resized, so set the widths again.
    private void FitColumns(object sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportWidthChange == 0) return;
        foreach (var column in SettingsTable.Columns)
        {
            var width = new DataGridLength(column.Width.Value, column.Width.UnitType);
            column.Width = 0;
            column.Width = width;
        }
    }

    private void FilterSettings(object sender, TextChangedEventArgs e)
    {
        if (SettingsTable?.ItemsSource is ListCollectionView view) ApplyFilter(view);
    }

    private void ShowMinorRows(object sender, RoutedEventArgs e)
    {
        if (SettingsTable?.ItemsSource is ListCollectionView view) ApplyFilter(view);
    }

    private void ApplyFilter(ListCollectionView view)
    {
        string query = SearchBox.Text.Trim();
        bool hideMinor = HideMinor.IsChecked == true, mainOnly = MainOnly.IsChecked == true;
        // Showing all fields again uses the values already read. The camera is not asked again.
        view.Filter = query.Length == 0 && !hideMinor && !mainOnly ? null : item => item is SettingRow row
            && !(hideMinor && row.Minor) && !(mainOnly && !row.Main) && (
            query.Length == 0 || row.Group.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Original.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Label.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Value.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Editable.Equals(query, StringComparison.CurrentCultureIgnoreCase));
    }

    internal void ShowSettings(DeviceSettings settings)
    {
        _settings = settings;
        Status.Text = Ui.F($"読み取り専用　取得 {settings.CheckedAt:yyyy/MM/dd HH:mm:ss}");
        var rows = new List<SettingRow>();
        string group = Ui.T("機器情報");
        // Firmware also reports values for functions that the camera lacks. Never show them as real settings.
        string Mark(string key) => settings.Assessment?.Template.Contains(key) == true ? Ui.T("［ひな形］")
            : settings.Assessment?.Invalid.Contains(key) == true ? Ui.T("［無効な値］") : "";
        void Row(string original, string label, string value, char editable, bool minor = false, bool main = false) => rows.Add(new SettingRow(
            group, original, label, value, editable switch { '+' => Ui.T("可"), '-' => Ui.T("否"), _ => Ui.T("不明") }, minor, main));
        void Add(string key, string label, string unit = "", Func<int, string>? number = null,
            (string On, string Off)? onOff = null, string? missing = null)
        {
            missing ??= Ui.T("未取得");
            string value = missing;
            if (settings.Values.TryGetValue(key, out var observed))
            {
                value = observed.ValueKind switch
                {
                    JsonValueKind.True => onOff?.On ?? Ui.T("オン"),
                    JsonValueKind.False => onOff?.Off ?? Ui.T("オフ"),
                    JsonValueKind.Number when number != null && observed.TryGetInt32(out var parsed) => number(parsed),
                    JsonValueKind.Number => $"{observed}{unit}",
                    JsonValueKind.String when observed.GetString() is { Length: > 0 } raw => Ui.Value(key, raw),
                    _ => value,
                };
            }
            var field = SettingFields.Get(key);
            string mark = value == missing ? "" : Mark(key);
            Row(field.Original, label, value + mark, mark.Length > 0 ? '-' : value == missing && field.Editable == '+' ? '?' : field.Editable, mark.Length > 0,
                MainKeys.Contains(key));
        }
        void AddUninterpreted(string key)
        {
            if (settings.Uninterpreted is not { } groups || !groups.TryGetValue(key, out var fields)) return;
            foreach (var (name, value) in fields)
            {
                string path = key + "/" + name, mark = Mark(path);
                var (label, text) = SettingMeanings.Describe(path, value.ToString(), settings.Assessment?.Abilities.GetValueOrDefault(name));
                if (path == "wifi/type" && !_camera.IsTested) label = Ui.T("接続中のWi-Fi帯域（推定）");
                // Do not attach a unit or a meaning to a meaningless number.
                if (settings.Assessment?.Invalid.Contains(path) == true) text = value.ToString();
                Row(name, label, text + mark, mark.Length > 0 ? '-' : SettingMeanings.Editable(path),
                    mark.Length > 0 || !SettingMeanings.IsKnown(path));
            }
        }
        void AddSchedule(string key, string prefix)
        {
            if (!settings.Values.TryGetValue(key, out var schedule) || schedule.ValueKind != JsonValueKind.Object)
            {
                Row("typeScheduleList.item.valueTable", prefix, Ui.T("未取得"), '?');
                return;
            }
            foreach (var (code, name) in new[] { ("MD", Ui.T("任意の動き")), ("other", Ui.T("その他の動き")),
                         ("Normal", Ui.T("タイマー録画")), ("people", Ui.T("人物")), ("vehicle", Ui.T("車両")), ("dog_cat", Ui.T("動物")) })
            {
                if (schedule.TryGetProperty(code, out var entry) && entry.TryGetInt32(out var hours))
                {
                    string value = hours switch
                    {
                        0 => Ui.T("無効（週0時間）"), 168 => Ui.T("全時間帯（週168時間）"), _ => Ui.F($"週 {hours} / 168 時間")
                    };
                    string raw = $"typeScheduleList.item[{code}].valueTable";
                    Row(raw, Ui.F($"{Ui.T(prefix)}・{Ui.T(name)}"), value, '+');
                    if (hours is > 0 and < 168 && settings.Values.TryGetValue(key + "_hours", out var tables)
                        && tables.ValueKind == JsonValueKind.Object && tables.TryGetProperty(code, out var table)
                        && table.ValueKind == JsonValueKind.String && table.GetString() is { Length: 168 } bits)
                    {
                        string[] days = [Ui.T("日"), Ui.T("月"), Ui.T("火"), Ui.T("水"), Ui.T("木"), Ui.T("金"), Ui.T("土")];
                        for (int day = 0; day < days.Length; day++)
                        {
                            var periods = new List<string>();
                            for (int hour = 0; hour < 24;)
                            {
                                if (bits[day * 24 + hour] != '1') { hour++; continue; }
                                int start = hour++;
                                while (hour < 24 && bits[day * 24 + hour] == '1') hour++;
                                periods.Add($"{start:00}:00〜{hour:00}:00");
                            }
                            Row(raw, Ui.F($"{Ui.T(prefix)}・{Ui.T(name)}（{Ui.T(days[day])}）"),
                                periods.Count == 0 ? Ui.T("無効") : string.Join("、", periods), '+');
                        }
                    }
                }
            }
        }

        Add("name", Ui.T("カメラ名"));
        Add("model", Ui.T("型番"));
        Add("hardware", Ui.T("ハードウェアバージョン"));
        Add("firmware", Ui.T("ファームウェアバージョン"));
        Add("build", Ui.T("ビルド番号"));
        Add("configuration_version", Ui.T("構成バージョン"));
        Add("device_detail", Ui.T("詳細"));
        Add("item_number", Ui.T("製品番号"));
        Add("serial", Ui.T("シリアル番号"));
        Add("uid", "UID");
        AddUninterpreted("device");
        group = Ui.T("いまの状態");
        AddUninterpreted("performance");
        if (settings.Values.ContainsKey("online_users")) Add("online_users", Ui.T("いま接続しているユーザー"));
        group = Ui.T("対応機能（機器が返す値）");
        AddUninterpreted("abilities");
        group = Ui.T("日付と時刻・管理");
        Add("clock", Ui.T("カメラの時刻"));
        Add("clock_offset_seconds", Ui.T("PCの時計との差（概算）"), number: value => value switch
        {
            > 0 => Ui.F($"{value} 秒進み"), < 0 => Ui.F($"{-(long)value} 秒遅れ"), _ => Ui.T("約 0 秒")
        });
        Add("date_format", Ui.T("日付の表示形式"));
        Add("time_format", Ui.T("時刻の表示形式"), number: value => value switch { 0 => Ui.T("24時間制"), 1 => Ui.T("12時間制"), _ => Ui.F($"機器の設定値 {value}") });
        Add("ntp_enabled", Ui.T("NTPによる時刻同期"));
        Add("ntp_server", Ui.T("NTPサーバー"));
        Add("ntp_port", Ui.T("NTPポート"));
        Add("ntp_interval", Ui.T("NTP同期間隔（機器の値）"));
        Add("login_lock", Ui.T("ログイン失敗時のロックアウト"));
        Add("users", Ui.T("カメラのユーザーと権限"));
        Add("auto_update", Ui.T("ファームウェアの自動更新"), missing: Ui.T("未取得（このアプリは未対応）"));
        Add("latest_status", Ui.T("カメラが返した更新情報"), onOff: (Ui.T("新しいバージョンあり"), Ui.T("新しいバージョンの報告なし")));
        Add("smart_link", Ui.T("スマートリンクの登録数"), Ui.T(" 件"));
        Add("smart_link_modes", Ui.T("スマートリンクのモード（機器の値）"));
        if (_camera.IsBattery) Add("scene_mode", Ui.T("シーンモード"));
        AddUninterpreted("clock_settings");
        AddUninterpreted("maintenance");
        AddUninterpreted("scene");
        AddUninterpreted("sleep");
        AddUninterpreted("permissions");

        group = Ui.T("ネットワークと電源");
        Add("ip", Ui.T("接続先IPアドレス"));
        Add("net_mask", Ui.T("サブネットマスク"));
        Add("net_gateway", Ui.T("ゲートウェイ"));
        Add("net_mac", Ui.T("MACアドレス"));
        Add("net_dns1", Ui.T("優先DNS"));
        Add("net_dns2", Ui.T("代替DNS"));
        Add("net_dhcp", "DHCP");
        Add("wifi_ssid", Ui.T("接続中のWi-Fi（SSID）"));
        // The cameras seen so far answer 1 at either band, so do not present it as the connected channel.
        Add("wifi_channel", Ui.T("Wi-Fiチャンネル（機器の値）"), number: value => Mark("wifi_channel").Length > 0
            ? $"{value}" : Ui.F($"{value}（接続中のチャンネルとは限りません）"));
        Add("wifi_band_policy", Ui.T("Wi-Fi帯域の設定"), number: value => value switch
        {
            1 => Ui.T("自動"), 4 => Ui.T("2.4 GHzのみ"), _ => Ui.F($"機器の設定値 {value}")
        });
        if (_lastScan?.ConnectedDbm is >= -127 and < 0 and not -10 && _lastScan.CheckedAt >= settings.CheckedAt)
            Row("WifiSignal.signal / NetInfo.signal", Ui.T("Wi-Fi電波強度"), $"{_lastScan.ConnectedDbm} dBm", '-', main: true);
        else Add("signal", Ui.T("Wi-Fi電波強度"), number: value => CameraService.SignalText(_camera.IsBattery, value));
        if (_lastScan is { } scan)
            Row("Wifi.udidList.udid.signal", Ui.T("周辺にある同じ名前の電波"), scan.Range ?? Ui.T("なし"), '-');
        AddUninterpreted("wifi");
        AddUninterpreted("remote");
        if (_camera.IsBattery)
        {
            Add("battery", Ui.T("電池残量"), "%");
            Add("battery_temp", Ui.T("電池温度"), " ℃");
            Add("battery_state", Ui.T("充電状態"), number: value => value switch
            {
                0 => Ui.T("放電中"), 1 => Ui.T("充電中"), 2 => Ui.T("充電完了"), _ => Ui.T("未取得")
            });
            Add("battery_level_history", Ui.T("電池残量の履歴"), missing: Ui.T("未取得（このアプリは未対応）"));
            Add("battery_usage_history", Ui.T("稼働時間の履歴"), missing: Ui.T("未取得（読み取り方法未確認）"));
            AddUninterpreted("battery");
            AddUninterpreted("power");
        }
        foreach (var (key, name) in new[] { ("server", Ui.T("基本サービス")), ("http", "HTTP"), ("https", "HTTPS"),
                     ("rtmp", "RTMP"), ("rtsp", "RTSP"), ("onvif", "ONVIF") })
        {
            if (!_camera.IsBattery || key is "http" or "https" || settings.Values.ContainsKey("port_" + key))
            {
                Add("port_" + key, name);
                Add("port_" + key + "_number", Ui.F($"{name}のポート番号"));
            }
        }

        group = Ui.T("映像・録画");
        Add("sd_capacity", Ui.T("SDカードの総容量"), " GB");
        Add("sd_free", Ui.T("SDカードの空き容量"), " GB");
        Add("sd_formatted", Ui.T("SDカードのフォーマット状態"), onOff: (Ui.T("済み"), Ui.T("未フォーマット")));
        Add("sd_mounted", Ui.T("SDカードのマウント状態"), onOff: (Ui.T("マウント済み"), Ui.T("未マウント")));
        Add("overwrite_mode", Ui.T("SD録画の上書き"), number: value => value == 1
            ? Ui.T("満杯時に最古の録画を上書き") : Ui.F($"機器の設定値 {value}"));
        Add("overwrite_mode", Ui.T("録画の保存期間"), number: value => value switch
        {
            1 => Ui.T("無制限"), _ => Ui.F($"機器の設定値 {value}")
        });
        Add("overwrite_choices", Ui.T("録画の上書き・保存期間の選択肢（機器の値）"));
        Add("timelapse_overwrite", Ui.T("タイムラプスファイルの上書き"));
        AddUninterpreted("timelapse");
        Add("recording", Ui.T("SDへの録画"));
        AddSchedule("schedule", Ui.T("録画"));
        Add("audio", Ui.T("音声を録音（高画質）"));
        Add("pre_seconds", Ui.T("検知前の録画時間設定"), Ui.T(" 秒"));
        Add("post_seconds", Ui.T("検知後の録画時間"), Ui.T(" 秒"));
        Add("post_seconds_choices", Ui.T("検知後の録画時間の選択肢（秒）"));
        Add("segment_minutes", Ui.T("録画ファイルの分割時間設定"), Ui.T(" 分"));
        if (_camera.IsBattery) Add("ai_extend_record", Ui.T("AI検知による録画の延長"));
        AddUninterpreted("record_config");
        foreach (var (key, name) in new[] { ("main", Ui.T("高画質")), ("sub", Ui.T("標準")) })
        {
            Add(key + "_size", Ui.F($"{name}の解像度"));
            Add(key + "_codec", Ui.F($"{name}の圧縮形式"));
            Add(key + "_fps", Ui.F($"{name}のフレームレート"), " fps");
            Add(key + "_kbps", Ui.F($"{name}のビットレート"), " kbps");
            Add(key + "_gop", Ui.F($"{name}のキーフレーム間隔（機器の値）"));
        }
        AddUninterpreted("encoding");
        AddUninterpreted("stream_choices");

        group = Ui.T("画面表示");
        Add("osd_name", Ui.T("映像にカメラ名を表示"));
        Add("osd_name_position", Ui.T("映像上のカメラ名の位置"));
        Add("osd_time", Ui.T("映像に日時を表示"));
        Add("osd_time_position", Ui.T("映像上の日時の位置"));
        Add("osd_watermark", Ui.T("ロゴ透かし"));
        Add("motion_mark", Ui.T("モーションマーク"), missing: Ui.T("未取得（読み取り方法未確認）"));
        Add("privacy_mask", Ui.T("プライバシーマスク"));
        Add("privacy_regions", Ui.T("プライバシーマスクの登録範囲"), Ui.T(" 件"));
        Add("image_flip", Ui.T("上下反転"));
        Add("image_mirror", Ui.T("左右反転"));
        Add("image_day_night", Ui.T("昼夜モード"));
        Add("day_night_state", Ui.T("現在の昼夜判定"));
        Add("day_night_threshold", Ui.T("昼夜の切替しきい値"));
        Add("day_night_threshold_min", Ui.T("昼夜しきい値の最小値"));
        Add("day_night_threshold_max", Ui.T("昼夜しきい値の最大値"));
        Add("image_flicker_enabled", Ui.T("フリッカー低減"));
        Add("image_flicker", Ui.T("フリッカー低減の設定"));
        Add("image_brightness", Ui.T("明るさ"));
        Add("image_contrast", Ui.T("コントラスト"));
        Add("image_saturation", Ui.T("彩度"));
        Add("image_sharpness", Ui.T("シャープネス"));
        Add("image_tint", Ui.T("色合い"));
        Add("image_exposure", Ui.T("露出モード"));
        Add("image_white_balance", Ui.T("ホワイトバランス"));
        Add("image_red_gain", Ui.T("ホワイトバランス・赤ゲイン"));
        Add("image_blue_gain", Ui.T("ホワイトバランス・青ゲイン"));
        Add("image_backlight", Ui.T("逆光補正"));
        Add("image_backlight_value", Ui.T("逆光補正の設定値"));
        Add("image_dynamic_range", Ui.T("ダイナミックレンジ補正の設定値"));
        Add("image_noise_reduction", Ui.T("映像ノイズ低減（3D DNR）"));
        Add("image_noise_strength", Ui.T("映像ノイズ低減の強度"));
        AddUninterpreted("osd");
        AddUninterpreted("image");

        group = Ui.T("検知");
        if (_camera.IsBattery)
        {
            Add("pir", Ui.T("動体検知（PIR）"));
            Add("pir_sensitivity", Ui.T("PIR感度"));
            Add("pir_reduce_false_alarm", Ui.T("PIRの誤検知抑制"));
        }
        else
        {
            Add("motion_sensitivity", Ui.T("動体検知の感度"));
            Add("motion_schedule", Ui.T("動体検知・時間帯別感度表"));
        }
        foreach (var (key, name) in new[] { ("people", Ui.T("人物")), ("vehicle", Ui.T("車両")), ("dog_cat", Ui.T("動物")) })
        {
            Add(key, Ui.F($"{name}の検知感度"));
            Add(key + "_delay", Ui.F($"{name}の検知遅延"), Ui.T(" 秒"));
            foreach (var (field, dimension) in new[] { ("minTargetWidth", Ui.T("最小幅")), ("minTargetHeight", Ui.T("最小高さ")),
                         ("maxTargetWidth", Ui.T("最大幅")), ("maxTargetHeight", Ui.T("最大高さ")) })
                Add(key + "_" + field, Ui.F($"{name}の検知対象・{dimension}（機器の値）"),
                    number: value => value == 0 ? Ui.T("制限なし（0）") : $"{value}");
        }
        AddUninterpreted("detection");
        AddUninterpreted("ptz");
        group = Ui.T("ライト");
        Add("status_led", Ui.T("ステータスLED"));
        Add("ir_mode", Ui.T("赤外線ライト"));
        Add("light_mode", Ui.T("スポットライトのモード"), number: value => value switch
        {
            0 => Ui.T("オフ"), 1 => Ui.T("夜間スマート"), 2 => Ui.T("夜間常時点灯"), 3 => Ui.T("タイマー"), _ => Ui.F($"機器の設定値 {value}")
        });
        Add("light_brightness", Ui.T("スポットライトの明るさ"), "%");
        Add("light_brightness_min", Ui.T("スポットライトの最小明るさ"), "%");
        Add("light_brightness_max", Ui.T("スポットライトの最大明るさ"), "%");
        Add("light_seconds", Ui.T("検知時の点灯時間設定"), Ui.T(" 秒"));
        Add("light_detect_types", Ui.T("スポットライトの検知対象"));
        Add("light_schedule", Ui.T("スポットライトに保存された時間帯"));
        AddUninterpreted("light");
        AddUninterpreted("led");

        group = Ui.T("音声と通知");
        Add("audio_volume", Ui.T("カメラのスピーカー音量"), "%");
        Add("audio_noise_enabled", Ui.T("音声ノイズ低減"));
        Add("audio_noise_level", Ui.T("音声ノイズ低減のレベル"));
        Add("siren", Ui.T("検知時のサイレン"));
        AddSchedule("siren_schedule", Ui.T("サイレン"));
        AddUninterpreted("sound");
        Add("push", Ui.T("プッシュ通知（カメラ側）"));
        Add("push_interval", Ui.T("プッシュ通知の送信間隔"), Ui.T(" 秒"));
        Add("push_rich", Ui.T("画像付きプッシュ通知"));
        Add("push_critical", Ui.T("重要なアラート（iPhone）"), missing: Ui.T("iPhoneで確認"));
        Add("push_sound", Ui.T("デバイスの通知着信音（iPhone）"), missing: Ui.T("iPhoneで確認"));
        Add("push_snooze", Ui.T("スヌーズアラート（iPhone）"), missing: Ui.T("iPhoneで確認"));
        AddSchedule("push_schedule", Ui.T("プッシュ通知"));
        AddUninterpreted("push_config");
        group = Ui.T("メールとFTP");
        Add("email", Ui.T("メール通知"));
        Add("email_recipient_count", Ui.T("メールの登録済み宛先数"));
        Add("email_host", Ui.T("SMTPサーバー"));
        Add("email_port", Ui.T("SMTPポート"));
        Add("email_ssl", Ui.T("メールのSSLまたはTLS"));
        Add("email_interval", Ui.T("メール送信間隔（機器の値）"));
        Add("email_auth", Ui.T("メールの認証方式（機器の値）"));
        Add("email_auth_status", Ui.T("メールの認証状態（機器の値）"));
        AddSchedule("email_schedule", Ui.T("メール通知"));
        AddUninterpreted("mail_config");
        Add("ftp", Ui.T("FTP転送"));
        Add("ftp_server_configured", Ui.T("FTPサーバーの登録"), onOff: (Ui.T("登録済み"), Ui.T("未設定")));
        Add("ftp_host", Ui.T("FTPサーバー"));
        Add("ftp_port", Ui.T("FTPポート"));
        Add("ftp_anonymous", Ui.T("匿名FTP"));
        Add("ftp_require_tls", Ui.T("暗号化されていないFTPを禁止"));
        Add("ftp_remote_dir", Ui.T("FTPのリモートディレクトリ"));
        AddSchedule("ftp_schedule", Ui.T("FTP転送"));
        AddUninterpreted("ftp_config");

        HideMinor.Content = Ui.F($"ひな形・無効・不明な項目を隠す（{rows.Count(row => row.Minor)}件）");
        HideMinor.Visibility = Visibility.Visible;
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SettingRow.Group)));
        ApplyFilter(view);
        SettingsTable.ItemsSource = view;
        // Hidden until now. Before the first rows, the table squeezes its headers to a letter each.
        SettingsTable.HeadersVisibility = DataGridHeadersVisibility.Column;
    }
}
