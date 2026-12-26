// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
namespace ReolinkManager;

/// <summary>
/// Meanings of device fields that the official app does not explain. Sources are the public
/// reolink_aio, neolink and nodelink-js projects and values observed on the tested cameras.
/// Labels ending in （推定） are inferred from the field name. Fields without an entry stay unknown.
/// </summary>
internal static class SettingMeanings
{
    private sealed record Meaning(string Label, Func<string, string>? Text = null);

    internal static (string Label, string Text) Describe(string path, string raw, string[]? abilities)
    {
        if (abilities is { Length: > 0 })
            raw = Ui.F($"{raw}（{string.Join(Ui.T("、"), abilities.Select(name => Ui.T(Abilities.GetValueOrDefault(name, name))))}）");
        return Fields.TryGetValue(path, out var field)
            ? (Ui.T(field.Label), raw.Length == 0 || field.Text == null ? raw : field.Text(raw))
            : (Ui.T("不明な項目"), raw);
    }

    // The official app shows these settings, or the camera lists them among the operations that the login can change.
    private static readonly HashSet<string> Changeable =
    [
        "maintenance/AutoReboot.enable", "maintenance/AutoReboot.weekDay / hour / minute", "maintenance/Dst.enable",
        "maintenance/Dst.startMonth / WeekIndex / Weekday / Hour / Minute", "maintenance/Dst.endMonth / WeekIndex / Weekday / Hour / Minute",
        "remote/PTOP.enable", "remote/Upnp.enable", "record_config/RecEncCfg.enable", "sleep/sleepState.sleep",
        "light/preview_auto", "light/schedule.startHour / startMin / endHour / endMin", "led/LedState.IRLedBrightness",
        "image/bdDayColor.mode", "image/bdNight.mode", "image/bdNightColor.mode", "ftp_config/Ftp.mode", "ftp_config/Ftp.autoDir",
        "detection/AiDetectCfg[people].area", "detection/AiDetectCfg[vehicle].area", "detection/AiDetectCfg[dog_cat].area",
        "detection/AiDetectCfg[other].sensitivity", "detection/AiDetectCfg[other].stayTime",
    ];

    internal static bool IsKnown(string path) => Fields.ContainsKey(path);

    internal static char Editable(string path) => Changeable.Contains(path) ? '+'
        : path.Split('/')[0] is "abilities" or "performance" or "permissions" or "stream_choices" or "device" ? '-' : '?';

    private static readonly Dictionary<string, string> Abilities = new()
    {
        ["people"] = "人物", ["vehicle"] = "車両", ["face"] = "顔", ["dog_cat"] = "動物", ["other"] = "その他の動き",
        ["package"] = "荷物", ["tracking"] = "自動追尾", ["delay"] = "検知の遅延設定", ["sensitivity"] = "検知の感度設定",
        ["tamper"] = "いたずら検知",
        ["status_led"] = "ステータスLED", ["spotlight"] = "スポットライト", ["ir_brightness"] = "赤外線の明るさ",
        ["color_temperature"] = "ライトの色温度", ["event_light"] = "検知時の点灯",
        ["day_night"] = "昼夜モード", ["anti_flicker"] = "フリッカー低減", ["exposure"] = "露出", ["brightness"] = "明るさ",
        ["contrast"] = "コントラスト", ["saturation"] = "彩度", ["hue"] = "色合い", ["sharpness"] = "シャープネス", ["shadows"] = "明暗の補正",
        ["pre_record"] = "検知前の録画", ["ai_extend"] = "AI検知による録画の延長",
        ["preview_light"] = "ライブ表示中の自動点灯", ["light_timer"] = "タイマーでの点灯",
        ["push_interval"] = "送信間隔", ["push_picture"] = "画像付きの通知",
    };

    private static Func<string, string> Unit(string unit) => raw => raw + Ui.T(unit);

    // Keep the device value visible beside its meaning, and show an unexpected value unchanged.
    private static Func<string, string> Choice(params (string Value, string Name)[] choices) => raw =>
        choices.FirstOrDefault(choice => choice.Value == raw).Name is string name ? Ui.F($"{Ui.T(name)}（{raw}）") : raw;

    private static readonly Func<string, string> Switch = Choice(("0", "オフ"), ("1", "オン"));
    private static readonly Func<string, string> Balance = Choice(("auto", "自動"), ("manual", "手動"));
    private static readonly Func<string, string> Zone100 = raw => raw == "100" ? Ui.T("100%（非検知領域なし）") : raw + "%";
    private static readonly Func<string, string> YesNo = Choice(("0", "いいえ"), ("1", "はい"));
    private static readonly Func<string, string> Support = raw =>
        Ui.F($"{(raw == "0" ? Ui.T("非対応") : Ui.T("対応"))}（{raw}）");
    private static readonly Func<string, string> Horizontal = Choice(("0", "左端"), ("1", "左端"), ("65537", "中央"), ("65536", "右端"));
    private static readonly Func<string, string> Vertical = Choice(("0", "上端"), ("1", "上端"), ("65537", "中央"), ("65536", "下端"));
    private static readonly Func<string, string> Volts = raw => int.TryParse(raw, out int millivolts) ? $"{millivolts / 1000d:0.00} V" : raw;
    private static readonly Func<string, string> List = raw => raw.Replace(",", Ui.T("、"), StringComparison.Ordinal);

    // Values that the camera side joins with spaces. Show them unchanged when a part is missing or unexpected.
    private static Func<string, string> Parts(int count, Func<string[], string> text) => raw =>
        raw.Split(' ') is var parts && parts.Length == count ? text(parts) : raw;
    private static string Clock(string hour, string minute) => $"{hour.PadLeft(2, '0')}:{minute.PadLeft(2, '0')}";
    private static string Day(string name) => Ui.T(name switch
    {
        "Sunday" => "日曜", "Monday" => "月曜", "Tuesday" => "火曜", "Wednesday" => "水曜",
        "Thursday" => "木曜", "Friday" => "金曜", "Saturday" => "土曜", _ => name
    });
    private static readonly Func<string, string> Week = Parts(3, p => p[0] == "everyday"
        ? Ui.F($"毎日 {Clock(p[1], p[2])}") : Ui.F($"毎週{Day(p[0])} {Clock(p[1], p[2])}"));
    private static readonly Func<string, string> YearDay = Parts(5, p => p[1] == "5"
        ? Ui.F($"{p[0]}月の最終{Day(p[2])} {Clock(p[3], p[4])}") : Ui.F($"{p[0]}月の第{p[1]}{Day(p[2])} {Clock(p[3], p[4])}"));
    private static readonly Func<string, string> Period = Parts(4, p => $"{Clock(p[0], p[1])}〜{Clock(p[2], p[3])}");
    private static readonly Func<string, string> Area = Parts(4, p => Ui.F($"左から {p[0]}、上から {p[1]} の位置に {p[2]} × {p[3]}"));
    private static readonly Func<string, string> Cells = Parts(2, p => $"{p[0]} × {p[1]}");
    private static readonly Func<string, string> Pictures = raw => string.Join(Ui.T("、"), raw.Split(',').Select(Parts(3, p =>
        Ui.F($"{$"{p[0]} × {p[1]}"}（{(p[2] == "1" ? "H.265" : p[2] == "0" ? "H.264" : p[2])}）"))));
    private static readonly Func<string, string> Changes = raw => raw == "none" ? Ui.T("なし")
        : string.Join('\n', raw.Split(',').Select(Parts(3, p => $"{p[0]}: {p[1]} → {p[2]}")));
    // The camera counts the seconds to add to its own time to get UTC.
    private static readonly Func<string, string> Zone = raw => int.TryParse(raw, out int seconds) && Math.Abs((long)seconds) <= 14 * 3600
        ? $"UTC{(seconds > 0 ? "-" : "+")}{TimeSpan.FromSeconds(Math.Abs(seconds)):h\\:mm}" : raw;
    private static readonly Func<string, string> Permissions = raw => string.Join(Ui.T("、"), raw.Split(", ").Select(name =>
        name.EndsWith("_rw", StringComparison.Ordinal) ? name[..^3]
        : name.EndsWith("_ro", StringComparison.Ordinal) ? Ui.F($"{name[..^3]}（参照のみ）") : name));
    private static readonly Func<string, string> Homes = raw => string.Join(Ui.T("、"), raw.Split(',').Select(name => name switch
    {
        "googleHome" => "Google Home", "amazonAlexa" => "Amazon Alexa", _ => name
    }));
    private static readonly Func<string, string> Unset = Choice(("-1", "未設定"));
    private static readonly Func<string, string> Targets = raw =>
        string.Join(Ui.T("、"), raw.Split(',').Select(name => Ui.T(Abilities.GetValueOrDefault(name.Trim(), name.Trim()))));

    private static readonly Dictionary<string, Meaning> Fields = new()
    {
        ["device/IEClient"] = new("Internet Explorer用の部品名（推定）"),
        ["device/pakSuffix"] = new("ファームウェアファイルの拡張子"),
        ["device/cc3200Version"] = new("モジュールのバージョン"),
        ["device/spVersion"] = new("モジュールSpのバージョン"),
        ["device/aiVersion"] = new("AI検知の版（推定）"),

        ["performance/PerformanceInfo.cpuUseRate"] = new("取得時のCPU負荷", Unit("%")),
        ["performance/PerformanceInfo.netDataRate"] = new("取得時の通信量（機器の値）"),
        ["performance/PerformanceInfo.codeRate"] = new("配信中の映像のビットレート（機器の値）"),

        ["abilities/autoUpdate"] = new("自動更新", Support),
        ["abilities/audioTalk"] = new("双方向の音声通話", Support),
        ["abilities/timelapse"] = new("タイムラプス", Support),
        ["abilities/IOTLink"] = new("スマートリンク（推定）", Support),
        ["abilities/reportNetinfo"] = new("ネットワーク情報の通知（推定）", Support),
        ["abilities/networkDiagnosis"] = new("ネットワーク診断", Support),
        ["abilities/encryptRecord"] = new("録画の暗号化", Support),
        ["abilities/sceneModeCfg"] = new("シーンモード", Support),
        ["abilities/batteryMode"] = new("電池の動作モード", Support),
        ["abilities/newIspCfg"] = new("調整できる画質項目"),
        ["abilities/ledCtrl"] = new("ライトの機能"),
        ["abilities/aitype"] = new("検知の対象と機能"),
        ["abilities/recordCfg"] = new("録画の機能"),
        ["abilities/pushAlarm"] = new("プッシュ通知の機能"),
        ["abilities/rtsp"] = new("RTSP", Support),
        ["abilities/onvif"] = new("ONVIF", Support),
        ["abilities/rtmp"] = new("RTMP", Support),
        ["abilities/audioAlarm"] = new("サイレン", Support),
        ["abilities/dynamicReso"] = new("解像度の切替（推定）", Support),
        ["abilities/ptzType"] = new("首振り", Support),
        ["abilities/autoFocus"] = new("オートフォーカス", Support),
        ["abilities/nasVersion"] = new("NASへの保存（推定）", Support),
        ["abilities/cloudVersion"] = new("Reolink Cloud", Support),
        ["abilities/diskNum"] = new("ストレージの数"),
        ["abilities/IOInputPortNum"] = new("外部センサー用の入力端子の数"),
        ["abilities/IOOutputPortNum"] = new("外部機器用の出力端子の数"),
        ["abilities/gps"] = new("GPS", Support),
        ["abilities/IOTLinkActionMax"] = new("スマートリンクの最大動作数（推定）"),
        ["abilities/smartHome.item.name"] = new("連携できるスマートホーム", Homes),

        ["clock_settings/lockTime"] = new("ロックアウトの時間", Unit(" 秒")),
        ["clock_settings/allowedTimes"] = new("ログイン失敗の許容回数", Unit(" 回")),
        ["clock_settings/language"] = new("機器の言語"),
        ["clock_settings/timeZone"] = new("タイムゾーン", Zone),
        ["clock_settings/norm"] = new("映像の標準方式"),

        ["maintenance/AutoReboot.enable"] = new("カメラの自動再起動", Switch),
        ["maintenance/AutoReboot.weekDay / hour / minute"] = new("カメラを自動で再起動する時刻", Week),
        ["maintenance/Dst.enable"] = new("サマータイム", Switch),
        ["maintenance/Dst.startMonth / WeekIndex / Weekday / Hour / Minute"] = new("サマータイムの開始", YearDay),
        ["maintenance/Dst.endMonth / WeekIndex / Weekday / Hour / Minute"] = new("サマータイムの終了", YearDay),

        ["permissions/AbilityInfo.system"] = new("このログインで使える操作・システム", Permissions),
        ["permissions/AbilityInfo.network"] = new("このログインで使える操作・ネットワーク", Permissions),
        ["permissions/AbilityInfo.record"] = new("このログインで使える操作・録画", Permissions),
        ["permissions/AbilityInfo.alarm"] = new("このログインで使える操作・検知", Permissions),
        ["permissions/AbilityInfo.image"] = new("このログインで使える操作・画質とライト", Permissions),
        ["permissions/AbilityInfo.video"] = new("このログインで使える操作・画面表示", Permissions),

        ["remote/PTOP.enable"] = new("外出先からの接続（UID）", Switch),
        ["remote/Upnp.enable"] = new("ルーターのポートの自動開放（UPnP）", Switch),
        ["remote/Ddns.enable"] = new("ダイナミックDNS（DDNS）", Switch),
        ["remote/Ddns.ddnsType"] = new("DDNSサービスの種類"),
        ["remote/CloudBindInfo.binded"] = new("Reolink Cloudへの登録", YesNo),
        ["remote/CloudBindInfo.clientType"] = new("クラウドの種類（推定）"),
        ["remote/LinkType.type"] = new("回線の種類"),
        ["remote/accessUserList.maxAccessUserNum"] = new("共有できるユーザー数の上限（推定）"),

        ["wifi/type"] = new("接続中のWi-Fi帯域", Choice(("1", "2.4 GHz"), ("2", "5 GHz"))),
        ["wifi/mode"] = new("Wi-Fiの接続モード", Choice(("station", "子機"))),
        ["wifi/countryCode"] = new("Wi-Fiの国設定"),
        ["wifi/isNVRSsid"] = new("録画機（NVR）のWi-Fiへの接続", YesNo),

        ["timelapse/timelapseCfg.maxFileNum"] = new("タイムラプスの最大ファイル数"),
        ["record_config/RecEncCfg.enable"] = new("録画の暗号化", Switch),
        ["record_config/RecEncCfg.pwdValid"] = new("録画の暗号化コードの登録（推定）", YesNo),
        ["encoding/mainStream.gop.min"] = new("高画質のキーフレーム間隔の下限"),
        ["encoding/mainStream.gop.max"] = new("高画質のキーフレーム間隔の上限"),
        ["encoding/subStream.gop.min"] = new("標準のキーフレーム間隔の下限"),
        ["encoding/subStream.gop.max"] = new("標準のキーフレーム間隔の上限"),
        ["encoding/mainStream.encoderType"] = new("高画質のビットレート方式", Choice(("vbr", "可変"), ("cbr", "固定"))),
        ["encoding/subStream.encoderType"] = new("標準のビットレート方式", Choice(("vbr", "可変"), ("cbr", "固定"))),
        ["encoding/mainStream.encoderProfile"] = new("高画質の圧縮プロファイル"),
        ["encoding/subStream.encoderProfile"] = new("標準の圧縮プロファイル"),
        ["stream_choices/encodeTable[mainStream].resolution / videoEncType"] = new("高画質で選べる解像度", Pictures),
        ["stream_choices/encodeTable[mainStream].framerateTable"] = new("高画質で選べるフレームレート（fps）", List),
        ["stream_choices/encodeTable[mainStream].defaultFramerate"] = new("高画質のフレームレートの初期値", Unit(" fps")),
        ["stream_choices/encodeTable[mainStream].bitrateTable"] = new("高画質で選べるビットレート（kbps）", List),
        ["stream_choices/encodeTable[mainStream].defaultBitrate"] = new("高画質のビットレートの初期値", Unit(" kbps")),
        ["stream_choices/encodeTable[subStream].resolution / videoEncType"] = new("標準で選べる解像度", Pictures),
        ["stream_choices/encodeTable[subStream].framerateTable"] = new("標準で選べるフレームレート（fps）", List),
        ["stream_choices/encodeTable[subStream].defaultFramerate"] = new("標準のフレームレートの初期値", Unit(" fps")),
        ["stream_choices/encodeTable[subStream].bitrateTable"] = new("標準で選べるビットレート（kbps）", List),
        ["stream_choices/encodeTable[subStream].defaultBitrate"] = new("標準のビットレートの初期値", Unit(" kbps")),

        ["detection/smartTrack"] = new("自動追尾", Switch),
        ["detection/smartTrackMode"] = new("追尾の方式"),
        ["detection/smartTrackModeAbility"] = new("選べる追尾方式"),
        ["detection/smartTrackType"] = new("追尾する対象", Targets),
        ["detection/smartTrackPt"] = new("首振りによる追尾（推定）", Switch),
        ["detection/smartTrackObjectStopDelay"] = new("追尾対象が止まってから戻るまでの時間", Unit(" 秒")),
        ["detection/smartTrackObjectDisappearDelay"] = new("追尾対象が消えてから戻るまでの時間", Unit(" 秒")),
        ["detection/interval"] = new("PIR検知の間隔（機器の値）"),
        ["detection/maxAlarmTime"] = new("検知を続ける最長時間（推定）"),
        ["detection/detectType"] = new("AI検知の対象", Targets),
        ["detection/MD.usepir"] = new("動体検知でのPIRの使い方（推定）"),
        ["detection/MD.width / height"] = new("動体検知の範囲を分けるマス目", Cells),
        ["detection/MD.scope.valueTable"] = new("動体検知の範囲（画面に占める割合）", Unit("%")),
        ["detection/AiDetectCfg[people].area"] = new("人物の検知範囲（画面に占める割合）", Zone100),
        ["detection/AiDetectCfg[vehicle].area"] = new("車両の検知範囲（画面に占める割合）", Zone100),
        ["detection/AiDetectCfg[dog_cat].area"] = new("動物の検知範囲（画面に占める割合）", Zone100),
        ["detection/AiDetectCfg[other].sensitivity"] = new("その他の動きの検知感度"),
        ["detection/AiDetectCfg[other].stayTime"] = new("その他の動きの検知遅延", Unit(" 秒")),
        ["detection/AiDetectCfg[other].area"] = new("その他の動きの検知範囲（画面に占める割合）", Unit("%")),
        ["detection/AiDetectCfg[face].sensitivity"] = new("顔の検知感度"),
        ["detection/AiDetectCfg[face].stayTime"] = new("顔の検知遅延", Unit(" 秒")),
        ["detection/AiDetectCfg[face].area"] = new("顔の検知範囲（画面に占める割合）", Unit("%")),

        ["ptz/PtzGuard.benable"] = new("見張り位置へ自動で戻る機能", Switch),
        ["ptz/PtzGuard.timeout"] = new("見張り位置へ戻るまでの時間", Unit(" 秒")),
        ["ptz/ptzCurPos.pPos"] = new("いまの左右の向き", Unset),
        ["ptz/ptzCurPos.tPos"] = new("いまの上下の向き", Unset),
        ["ptz/trackLimit.leftLimit"] = new("自動追尾の左端", Unset),
        ["ptz/trackLimit.rightLimit"] = new("自動追尾の右端", Unset),

        ["power/batteryMode"] = new("電池の動作モード", Choice(("0", "見逃し防止"), ("1", "省電力"), ("2", "スマート"), ("3", "カスタム"))),
        ["power/pirEnable"] = new("カスタムモードのPIR検知", Switch),
        ["power/pirCdSec"] = new("カスタムモードの再検知までの時間", Unit(" 秒")),
        ["power/recEnable"] = new("カスタムモードの録画", Switch),
        ["power/recordTimeSec"] = new("カスタムモードの録画時間", Unit(" 秒")),
        ["power/pirSensitive"] = new("カスタムモードのPIR感度"),
        ["power/autoLongrun"] = new("自動の長時間動作（推定）", Switch),
        ["scene/curSceneId"] = new("現在のシーン番号"),
        ["scene/sceneListID.id"] = new("登録されているシーンの番号", List),
        ["sleep/sleepState.sleep"] = new("プライバシーモード（撮影の休止）", Switch),

        ["light/preview_auto"] = new("ライブ表示中の自動点灯", Switch),
        ["light/lightSensThreshold.min"] = new("点灯を決める明るさセンサー値の下限"),
        ["light/lightSensThreshold.max"] = new("点灯を決める明るさセンサー値の上限"),
        ["light/lightSensThreshold.lightCur"] = new("明るいと判定するセンサー値"),
        ["light/lightSensThreshold.darkCur"] = new("暗いと判定するセンサー値"),
        ["light/lightSensThreshold.lightDef"] = new("明るいと判定するセンサー値の初期値"),
        ["light/lightSensThreshold.darkDef"] = new("暗いと判定するセンサー値の初期値"),
        ["light/FloodlightScheduleList.maxNum"] = new("ライトの予定の最大登録数"),
        ["light/nightLongViewMultiBrightness.enable"] = new("夜間点灯中、検知時だけ明るくする機能", Switch),
        ["light/nightLongViewMultiBrightness.alarmBrightness.cur"] = new("検知時だけ明るくするときの明るさ", Unit("%")),
        ["light/nightLongViewMultiBrightness.alarmDelay.cur"] = new("検知時の明るさを保つ時間", Unit(" 秒")),
        ["light/nightLongViewMultiBrightness.alarmBrightness.def"] = new("検知時だけ明るくするときの明るさの初期値", Unit("%")),
        ["light/nightLongViewMultiBrightness.alarmBrightness.min"] = new("検知時だけ明るくするときの明るさの下限", Unit("%")),
        ["light/nightLongViewMultiBrightness.alarmBrightness.max"] = new("検知時だけ明るくするときの明るさの上限", Unit("%")),
        ["light/nightLongViewMultiBrightness.alarmDelay.def"] = new("検知時の明るさを保つ時間の初期値", Unit(" 秒")),
        ["light/nightLongViewMultiBrightness.alarmDelay.min"] = new("検知時の明るさを保つ時間の下限", Unit(" 秒")),
        ["light/nightLongViewMultiBrightness.alarmDelay.max"] = new("検知時の明るさを保つ時間の上限", Unit(" 秒")),
        ["light/schedule.startHour / startMin / endHour / endMin"] = new("タイマーで点灯する時間帯", Period),
        ["led/LedState.IRLedBrightness"] = new("赤外線ライトの明るさ", Unit("%")),
        ["led/LedState.ledVersion"] = new("ライト機能の版（推定）"),

        ["osd/OsdChannelName.topLeftX"] = new("カメラ名の横位置", Horizontal),
        ["osd/OsdChannelName.topLeftY"] = new("カメラ名の縦位置", Vertical),
        ["osd/OsdChannelName.width"] = new("カメラ名の表示幅"),
        ["osd/OsdChannelName.height"] = new("カメラ名の表示高さ"),
        ["osd/OsdChannelName.enBgcolor"] = new("カメラ名の背景色", Switch),
        ["osd/OsdDatetime.topLeftX"] = new("日時の横位置", Horizontal),
        ["osd/OsdDatetime.topLeftY"] = new("日時の縦位置", Vertical),
        ["osd/OsdDatetime.width"] = new("日時の表示幅"),
        ["osd/OsdDatetime.height"] = new("日時の表示高さ"),
        ["osd/OsdDatetime.enBgcolor"] = new("日時の背景色", Switch),

        ["image/Exposure.Gainctl.curMin"] = new("露出のゲイン範囲の下限"),
        ["image/Exposure.Gainctl.curMax"] = new("露出のゲイン範囲の上限"),
        ["image/Exposure.Shutterctl.curMin"] = new("露出のシャッター範囲の下限"),
        ["image/Exposure.Shutterctl.curMax"] = new("露出のシャッター範囲の上限"),
        ["image/Exposure.gainLevel"] = new("露出のゲイン"),
        ["image/Exposure.shutterLevel"] = new("露出のシャッター速度"),
        ["image/Scene.modeList"] = new("ホワイトバランスの選択肢"),
        ["image/BLC.mode"] = new("逆光補正の方式"),
        ["image/DayNight.Threshold"] = new("昼夜切替の感度"),
        ["image/DayNight.IrcutMode"] = new("赤外線カットフィルターの切替方式"),
        ["image/DayNightThreshold.threshold"] = new("昼夜の切替しきい値の決め方", Choice(("custom", "個別に指定"))),
        ["image/VideoInput / InputAdvanceCfg"] = new("初期値から変わっている画質の項目", Changes),
        ["image/Crop.topLeftX / topLeftY / cropWidth / cropHeight"] = new("拡大表示用に切り出す範囲（推定）", Area),
        ["image/constantFrameRate"] = new("フレームレートの固定", Switch),
        ["image/firstFrameStrategy"] = new("最初のフレームの優先方式（推定）"),
        ["image/bdDayColor.mode"] = new("日中カラーの輝度設定", Balance),
        ["image/bdDayColor.bright.cur"] = new("昼（カラー）の明るい部分の補正値"),
        ["image/bdDayColor.dark.cur"] = new("昼（カラー）の暗い部分の補正値"),
        ["image/bdNight.mode"] = new("夜間白黒の輝度設定", Balance),
        ["image/bdNight.bright.cur"] = new("夜（白黒）の明るい部分の補正値"),
        ["image/bdNight.dark.cur"] = new("夜（白黒）の暗い部分の補正値"),
        ["image/bdNightColor.mode"] = new("夜間カラーの輝度設定", Balance),
        ["image/bdNightColor.bright.cur"] = new("夜（カラー）の明るい部分の補正値"),
        ["image/bdNightColor.dark.cur"] = new("夜（カラー）の暗い部分の補正値"),

        ["push_config/PushCfg.consentAgreement"] = new("通知に関する同意（推定）", YesNo),
        ["sound/audioCfg.preAlarm"] = new("サイレンの前に鳴らす警告音（推定）", Switch),
        ["sound/audioCfg.audioSelect"] = new("選択中のサイレン音（推定）"),
        ["sound/audioCfg.audioListId"] = new("サイレン音の一覧の番号（推定）"),
        ["sound/audioFileInfo.fileName"] = new("内蔵の音声ファイル", List),
        ["sound/audioFileInfo.type"] = new("内蔵の音声ファイルの用途", Choice(("alarm", "サイレン"), ("reply", "応答メッセージ"))),
        ["sound/TalkAbility.duplexList.duplex"] = new("通話の方式", Choice(("FDX", "同時に話せる"), ("HDX", "交互に話す"))),
        ["sound/TalkAbility.audioConfigList.audioConfig.audioType"] = new("通話の音声形式"),
        ["sound/TalkAbility.audioConfigList.audioConfig.sampleRate"] = new("通話の音声のサンプリング周波数", Unit(" Hz")),
        ["sound/TalkAbility.audioConfigList.audioConfig.samplePrecision"] = new("通話の音声の量子化ビット数", Unit(" bit")),
        ["sound/TalkAbility.audioConfigList.audioConfig.soundTrack"] = new("通話の音声のチャンネル", Choice(("mono", "モノラル"), ("stereo", "ステレオ"))),
        ["mail_config/Email.emailAuthTypeList"] = new("外部認証に対応するメールサービス（推定）"),
        ["mail_config/Email.emailLoginType"] = new("メールのログイン方式", Choice(("password", "パスワード"))),
        ["mail_config/Email.anonymous"] = new("匿名でのメール送信", Switch),
        ["mail_config/Email.attachmentType"] = new("メールの添付", Choice(("picture", "静止画"), ("video", "動画"), ("none", "なし"))),
        ["mail_config/Email.textType"] = new("メールの本文", Choice(("withText", "あり"), ("noText", "なし"))),
        ["mail_config/Email.emailAttachType"] = new("メールの添付方式（推定）"),

        ["ftp_config/Ftp.mode"] = new("FTPの転送モード", Choice(("0", "自動"))),
        ["ftp_config/Ftp.autoDir"] = new("FTPのサブフォルダーの作成", Choice(("1", "YYYY-MM-DD"))),
        ["ftp_config/Ftp.picPolicy"] = new("FTPの静止画の保存方式（推定）"),
        ["ftp_config/Ftp.videoPolicy"] = new("FTPの動画の保存方式（推定）"),
        ["ftp_config/Ftp.streamType"] = new("FTPで送る映像の種類（推定）"),
        ["ftp_config/Ftp.ftpVersion"] = new("FTP機能の版（推定）"),
        ["ftp_config/Ftp.intervals"] = new("FTPの送信間隔（推定）"),
        ["ftp_config/Ftp.picIntervals"] = new("FTPの静止画の送信間隔（推定）"),
        ["ftp_config/Ftp.picWidth"] = new("FTPで送る静止画の幅"),
        ["ftp_config/Ftp.picHeight"] = new("FTPで送る静止画の高さ"),
        ["ftp_config/Ftp.fileLen"] = new("FTPのファイルサイズ上限（推定）"),
        ["ftp_config/Ftp.bnameEncrypt"] = new("FTPのファイル名の暗号化（推定）", Switch),
        ["ftp_config/Ftp.delay"] = new("検知後もFTP送信を続ける時間（推定）"),
        ["ftp_config/Ftp.picType"] = new("FTPで送る静止画の種類（推定）"),

        ["battery/voltage"] = new("電池の電圧", Volts),
        ["battery/current"] = new("電池の電流", Unit(" mA")),
        ["battery/adapterStatus"] = new("外部からの給電", Choice(("none", "なし"), ("solarPanel", "ソーラーパネル"), ("adapter", "電源アダプター"))),
        ["battery/batteryVersion"] = new("電池情報の版"),
        ["battery/lowPower"] = new("電池残量低下の警告", Switch),
        ["battery/powerSupplyStatus"] = new("外部給電の状態"),
    };
}
