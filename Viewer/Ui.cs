// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Globalization;
using System.Windows.Markup;

namespace ReolinkManager;

public sealed class UiTextExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Ui.T(text);
}

internal static class Ui
{
    internal static bool English { get; set; }

    internal static string T(string text) => English && EnglishText.TryGetValue(text, out var translation)
        ? translation : text;

    internal static string F(FormattableString message) => string.Format(
        CultureInfo.CurrentCulture, T(message.Format), message.GetArguments());

    internal static string Value(string key, string value)
    {
        if (!English) return value;
        return key switch
        {
            "light_detect_types" => string.Join(", ", value.Split('、').Select(T)),
            "users" or "online_users" => value.Replace("（管理者）", " (Administrator)", StringComparison.Ordinal)
                            .Replace("（ユーザー）", " (User)", StringComparison.Ordinal)
                            .Replace("（種別未取得）", " (Role unavailable)", StringComparison.Ordinal),
            "motion_schedule" => value.Replace("　感度 ", "  Sensitivity ", StringComparison.Ordinal),
            "osd_name_position" or "osd_time_position" => T(value).Replace("位置コード ", "Position codes ", StringComparison.Ordinal),
            _ => value
        };
    }

    private static readonly Dictionary<string, string> EnglishText = Catalog.Split('\n')
        .Select(line => line.TrimEnd('\r').Split('|', 2))
        .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal);

    private const string Catalog = """
 件| items
 秒| s
 分| min
 回| times
FTPで送る映像の種類（推定）|FTP video stream (inferred)
FTPで送る静止画の幅|FTP snapshot width
FTPで送る静止画の種類（推定）|FTP snapshot type (inferred)
FTPで送る静止画の高さ|FTP snapshot height
FTPのファイルサイズ上限（推定）|FTP file size limit (inferred)
FTPのファイル名の暗号化（推定）|FTP file name encryption (inferred)
FTPのサブフォルダーの作成|FTP subfolders
FTPの動画の保存方式（推定）|FTP video storage policy (inferred)
FTPの転送モード|FTP transfer mode
FTPの送信間隔（推定）|FTP interval (inferred)
FTPの静止画の保存方式（推定）|FTP snapshot storage policy (inferred)
FTPの静止画の送信間隔（推定）|FTP snapshot interval (inferred)
FTP機能の版（推定）|FTP feature version (inferred)
Internet Explorer用の部品名（推定）|Internet Explorer component name (inferred)
PIR検知の間隔（機器の値）|PIR detection interval (device value)
Wi-Fiの国設定|Wi-Fi country
Wi-Fiの接続モード|Wi-Fi mode
、|, 
あり|Included
いいえ|No
いたずら検知|Tamper detection
はい|Yes
カスタム|Custom
カスタムモードのPIR感度|Custom mode PIR sensitivity
カスタムモードのPIR検知|Custom mode PIR detection
カスタムモードの再検知までの時間|Custom mode PIR cooldown
カスタムモードの録画|Custom mode recording
カスタムモードの録画時間|Custom mode recording time
カメラが設定されていません。READMEの手順で .local/cameras.json を作り、アプリを起動し直してください。|No cameras are configured. Create .local/cameras.json as described in the README, then restart the app.
.local/cameras.json に、使えるカメラの設定がありません。READMEの例と見比べて直し、アプリを起動し直してください。|.local/cameras.json has no usable camera. Compare it with the example in the README, correct it, then restart the app.
.local/cameras.json の書き方に間違いがあります。{0}行目か、その前の行で、カンマ、かっこ、引用符を確かめて直し、アプリを起動し直してください。|.local/cameras.json has a mistake on line {0} or the line before it. Check the commas, brackets and quotation marks there, then restart the app.
.local/cameras.json を読み込めませんでした。ほかのアプリで開いていないかを確かめて、アプリを起動し直してください。|Could not read .local/cameras.json. Check that no other app has it open, then restart the app.
Pythonの環境（.venv フォルダ）がないか、壊れています。READMEの「準備」の手順2の、最初の2つのコマンドをもう一度実行してください。py -3.14 が使えない場合は、先に手順1のPython 3.14を入れてください|The Python environment (.venv folder) is missing or damaged. Run the first two commands in step 2 of "Install and configure" in the README again. If py -3.14 does not work, install Python 3.14 first (step 1)
カメラ名の横位置|Camera name horizontal position
カメラ名の縦位置|Camera name vertical position
カメラ名の背景色|Camera name background
カメラ名の表示幅|Camera name width
カメラ名の表示高さ|Camera name height
スポットライト|Spotlight
スマート|Smart
スマートリンク（推定）|Smart Link (inferred)
ソーラーパネル|Solar panel
タイムラプス|Time-lapse
タイムラプスの最大ファイル数|Maximum time-lapse files
ネットワーク情報の通知（推定）|Network information reports (inferred)
ネットワーク診断|Network diagnosis
パスワード|Password
ファームウェアファイルの拡張子|Firmware file extension
フレームレートの固定|Constant frame rate
ホワイトバランスの選択肢|White balance options
メールのログイン方式|Email login method
メールの本文|Email text
メールの添付|Email attachment
メールの添付方式（推定）|Email attachment method (inferred)
ライトの予定の最大登録数|Maximum light schedules
ライトの機能|Light functions
ライトの色温度|Light color temperature
ライブ表示中の自動点灯|Automatic light during live view
ログイン失敗の許容回数|Allowed failed logins
ロックアウトの時間|Lockout time
上端|Top
下中央|Bottom center
下端|Bottom
中央|Center
動作未確認|Untested
動画|Video
匿名でのメール送信|Anonymous email
双方向の音声通話|Two-way audio
右上|Top right
右端|Right
外部からの給電|External power source
外部給電の状態|External power status
外部認証に対応するメールサービス（推定）|Email services with external sign-in (inferred)
夜間点灯中、検知時だけ明るくする機能|Brighter light on detection at night
夜（カラー）の明るい部分の補正値|Night (color) highlights
夜間カラーの輝度設定|Night color brightness mode
夜（カラー）の暗い部分の補正値|Night (color) shadows
夜（白黒）の明るい部分の補正値|Night (black and white) highlights
夜間白黒の輝度設定|Night black and white brightness mode
夜（白黒）の暗い部分の補正値|Night (black and white) shadows
子機|Client
対応|Supported
左上|Top left
左下|Bottom left
左端|Left
接続中のWi-Fi帯域|Connected Wi-Fi band
接続中のWi-Fi帯域（推定）|Connected Wi-Fi band (inferred)
日時の横位置|Timestamp horizontal position
日時の縦位置|Timestamp vertical position
日時の背景色|Timestamp background
日時の表示幅|Timestamp width
日時の表示高さ|Timestamp height
明るいと判定するセンサー値|Sensor value treated as bright
明るいと判定するセンサー値の初期値|Default sensor value treated as bright
明暗の補正|Brightness and shadows
昼夜切替の感度|Day/night switching sensitivity
昼（カラー）の明るい部分の補正値|Day (color) highlights
日中カラーの輝度設定|Day color brightness mode
昼（カラー）の暗い部分の補正値|Day (color) shadows
暗いと判定するセンサー値|Sensor value treated as dark
暗いと判定するセンサー値の初期値|Default sensor value treated as dark
最初のフレームの優先方式（推定）|First frame strategy (inferred)
検知の対象と機能|Detection types and functions
検知の感度設定|Detection sensitivity
検知の遅延設定|Detection delay
検知を続ける最長時間（推定）|Maximum detection time (inferred)
検知前の録画|Pre-recording
検知後もFTP送信を続ける時間（推定）|FTP upload time after detection (inferred)
検知時だけ明るくするときの明るさ|Brightness on detection at night
検知時の明るさを保つ時間|Duration of the brighter light
検知時の点灯|Light on detection
標準のキーフレーム間隔の上限|Standard maximum key frame interval
標準のキーフレーム間隔の下限|Standard minimum key frame interval
機器の言語|Device language
点灯を決める明るさセンサー値の上限|Light sensor threshold maximum
点灯を決める明るさセンサー値の下限|Light sensor threshold minimum
現在のシーン番号|Current scene number
省電力|Power saving
自動の長時間動作（推定）|Automatic extended operation (inferred)
自動更新|Automatic updates
自動追尾|Auto tracking
荷物|Package
見逃し防止|Optimal surveillance
調整できる画質項目|Adjustable image settings
赤外線の明るさ|Infrared brightness
赤外線カットフィルターの切替方式|Infrared cut filter mode
追尾する対象|Tracked objects
追尾の方式|Tracking method
追尾対象が止まってから戻るまでの時間|Return delay after the object stops
追尾対象が消えてから戻るまでの時間|Return delay after the object disappears
逆光補正の方式|Backlight compensation method
通常は電池式以外のカメラを操作します。電池式カメラは電池節約のためライブを3分で停止します。|Group controls normally skip the battery camera. Its live view stops after 3 minutes to save power.
通知に関する同意（推定）|Notification consent (inferred)
選べる追尾方式|Available tracking methods
録画の暗号化|Recording encryption
録画の機能|Recording functions
録画機（NVR）のWi-Fiへの接続|Connected to the Wi-Fi of an NVR
電池の動作モード|Battery mode
電池の電圧|Battery voltage
電池の電流|Battery current
120秒待ちましたが、電池式カメラから応答がありませんでした。しばらくしてから、もう一度試してください。続く場合は、カメラの電源と、PCと同じネットワークにつながっているかを確認してください|Waited 120 seconds, but the battery camera did not respond. Try again later. If this continues, check that it is powered on and on the same network as this PC.
接続を開始しています（{0}秒）|Connecting ({0} s)
接続中・省電力モードからの復帰を待っています（{0}秒）|Connecting: waiting for the camera to wake from power saving ({0} s)
カメラが応答しました。取得しています（{0}秒）|The camera answered. Getting data ({0} s)
カメラが応答しました。映像を待っています（{0}秒）|The camera answered. Waiting for video ({0} s)
カメラが応答しました。録画日を調べています（{0}秒）|The camera answered. Checking recording days ({0} s)
カメラが応答しました。機器情報を読み取っています（{0}秒）|The camera answered. Reading device information ({0} s)
カメラが応答しました。電波強度を確認しています（{0}秒）|The camera answered. Checking signal strength ({0} s)
カメラが応答しました。録画を検索しています（{0}秒）|The camera answered. Searching recordings ({0} s)
カメラが応答しました。録画を読み込んでいます（{0}秒）|The camera answered. Loading the recording ({0} s)
静止画を更新|Update image
静止画を更新中（{0}秒）|Updating image ({0} s)
このカメラの静止画を更新|Update this camera's snapshot
静止画・録画一覧・機器情報をまとめて更新（電池式カメラは、起こす回数を減らすため）|Update the snapshot, recordings, and details together (a battery camera is woken as few times as possible)
カメラの機器情報と設定を読み取る（変更はしません）|Read the camera's details and settings (nothing is changed)
大きいライブ画面を表示|Show the large live window
3分ライブを大きく開く|Open the 3-minute live view large
ライブを大きく開く|Open the live view large
{0}　ライブ|{0}  Live
{0}　ライブ（標準画質）|{0}  Live (standard quality)
クリックで3分ライブを大きく表示。右クリックでメニュー|Click for a large 3-minute live view. Right-click for more
クリックでライブを大きく表示。右クリックでメニュー|Click for a large live view. Right-click for more
主要な項目だけ表示|Show main items only
元のパスをコピー|Copy the path on the SD card
右上の更新ボタンで録画一覧を取得できます。|Use the refresh button at the top right to load recordings.
外すと、読み取ったすべての項目を表示します（カメラには再接続しません）|Clear to show every value already read (the camera is not contacted again)
電波強度を確認しています（{0}秒）|Checking the Wi-Fi signal ({0} s)
電池式カメラのUIDファイルを確認してください|Check the battery camera UID file
電池式カメラのライブは3分で自動停止|Battery camera live view stops after 3 minutes
電池式カメラのライブを停止してから更新してください|Stop the battery camera live view before refreshing
電池式カメラのライブを停止するか、チェックを外してください|Stop the battery camera live view or clear its check box
電池式カメラへの別の接続を終了してください|Close the other connection to the battery camera
電池式カメラも含める|Include battery camera
電池情報の版|Battery data version
電池残量低下の警告|Low battery warning
電源アダプター|Power adapter
露出|Exposure
露出のゲイン|Exposure gain
露出のゲイン範囲の上限|Exposure gain maximum
露出のゲイン範囲の下限|Exposure gain minimum
露出のシャッター範囲の上限|Exposure shutter maximum
露出のシャッター範囲の下限|Exposure shutter minimum
露出のシャッター速度|Exposure shutter speed
静止画|Snapshot
非対応|Not supported
顔|Face
首振りによる追尾（推定）|Tracking by pan and tilt (inferred)
高画質のキーフレーム間隔の上限|High-quality maximum key frame interval
高画質のキーフレーム間隔の下限|High-quality minimum key frame interval
■　ライブ停止|■ Stop live
■ 停止|■ Stop
▶　2台ライブ|▶ Live: 2
▶ 3分ライブ|▶ 3-min live
▶ ライブ|▶ Live
✓ 音あり|✓ Sound on
✓ 消音|✓ Mute
12時間制|12-hour clock
2.4 GHzのみ|2.4 GHz only
24時間制|24-hour clock
2台を更新|Refresh 2
2倍速|Double speed
AI検知による録画の延長|Extend recording on AI detection
FFmpegの配置を確認してください|Check the FFmpeg installation
アプリのあるドライブの空き容量が足りません|The drive with this app is full
FTPサーバー|FTP server
FTPサーバーの登録|FTP server configuration
FTPのリモートディレクトリ|FTP remote directory
FTPポート|FTP port
FTP転送|FTP upload
iPhoneで確認|Check on iPhone
MACアドレス|MAC address
NTPサーバー|NTP server
NTPによる時刻同期|NTP time synchronization
NTPポート|NTP port
NTP同期間隔（機器の値）|NTP synchronization interval (device value)
PCの時計との差（概算）|Approximate difference from PC clock
PIRの誤検知抑制|PIR false-alarm reduction
PIR感度|PIR sensitivity
SD 容量未確認|SD capacity unavailable
SDカードから録画を読み込んでいます…|Loading the SD card recording…
SDカードのフォーマット状態|SD card format status
SDカードのマウント状態|SD card mount status
SDカードの空き容量|SD card free space
SDカードの総容量|SD card total capacity
SDカードの録画|SD card recordings
SDへの録画|Record to SD card
SD録画の上書き|Overwrite SD recordings
SMTPサーバー|SMTP server
SMTPポート|SMTP port
VLCの読み込みに失敗しました。64ビット版のVLCを確認してください。|Could not load VLC. Check that 64-bit VLC is installed.
電波強度を確認できませんでした|Could not check the Wi-Fi signal
接続中の電波は取得できませんでした|Connected signal unavailable
周辺にある同じ名前の電波|Nearby signals with the same name
Wi-Fiチャンネル（機器の値）|Wi-Fi channel (device value)
{0}（接続中のチャンネルとは限りません）|{0} (may not be the connected channel)
電池残量の履歴|Battery level history
稼働時間の履歴|Camera usage history
未取得（読み取り方法未確認）|Unavailable (read method unconfirmed)
未取得（このアプリは未対応）|Unavailable (not supported by this app)
電波強度を確認|Check Wi-Fi signal
Wi-Fi帯域の設定|Wi-Fi band preference
Wi-Fi電波強度|Connected Wi-Fi signal
オフ|Off
オン|On
カメラ|Camera
カメラが返した更新情報|Firmware update status reported by camera
カメラに接続できません。カメラの電源と、PCと同じネットワークにつながっているかを確認してください|Could not connect to the camera. Check that it is powered on and on the same network as this PC.
カメラのスピーカー音量|Camera speaker volume
カメラのユーザーと権限|Camera users and roles
カメラの時刻|Camera time
カメラの設定を取得できませんでした|Could not read camera settings
カメラの設定値|Camera settings
カメラは使用中です|Camera is busy
カメラ情報と設定|Camera information and settings
カメラ名|Camera name
ゲートウェイ|Gateway
この日の録画はありません。|No recordings for this date.
この録画には音声トラックがありません|This recording has no audio track
コントラスト|Contrast
サイズ|Size
サイレン|Siren
サブネットマスク|Subnet mask
シーンモード|Scene mode
シャープネス|Sharpness
シリアル番号|Serial number
すべて|All
ステータスLED|Status LED
スヌーズアラート（iPhone）|Snooze alerts (iPhone)
スポットライトに保存された時間帯|Saved spotlight schedule
スポットライトのモード|Spotlight mode
スポットライトの検知対象|Spotlight detection types
スポットライトの最小明るさ|Minimum spotlight brightness
スポットライトの最大明るさ|Maximum spotlight brightness
スポットライトの明るさ|Spotlight brightness
スマートリンクのモード（機器の値）|Smart Link mode (device value)
スマートリンクの登録数|Registered Smart Links
その他の動き|Other motion
ダイナミックレンジ補正の設定値|Dynamic range compensation level
タイマー|Timer
タイマー録画|Scheduled recording
タイムラプスファイルの上書き|Overwrite time-lapse files
デバイスの通知着信音（iPhone）|Device notification sound (iPhone)
なし|None
ネットワークと電源|Network and power
ハードウェアバージョン|Hardware version
ビルド番号|Build number
ファームウェアの自動更新|Automatic firmware updates
ファームウェアバージョン|Firmware version
ファイル名|File name
プッシュ通知|Push notifications
プッシュ通知の送信間隔|Push notification interval
プライバシーマスク|Privacy mask
プライバシーマスクの登録範囲|Configured privacy mask areas
フリッカー低減|Anti-flicker
フリッカー低減の設定|Anti-flicker setting
ホワイトバランス|White balance
ホワイトバランス・青ゲイン|White balance blue gain
ホワイトバランス・赤ゲイン|White balance red gain
マウント済み|Mounted
メールとFTP|Email and FTP
メールのSSLまたはTLS|Email SSL or TLS
メールの登録済み宛先数|Configured email recipients
メールの認証状態（機器の値）|Email authentication status (device value)
メールの認証方式（機器の値）|Email authentication method (device value)
メール送信間隔（機器の値）|Email interval (device value)
メール通知|Email alerts
もう一度試す|Retry
モーションマーク|Motion marking
ユーザーの変更可否|User changeable
ライト|Lights
ライブ映像の応答がありません|The live stream did not respond
ログイン失敗時のロックアウト|Failed-login lockout
ロゴ透かし|Logo watermark
暗号化されていないFTPを禁止|Require encrypted FTP
一時停止|Pause
一部の機器情報を取得できません|Some device information could not be read
一覧の取得日時　{0}|Recording index updated at {0}
一覧未取得|Index unavailable
映像・録画|Video and recording
映像にカメラ名を表示|Show camera name on video
映像に日時を表示|Show date and time on video
映像ノイズ低減（3D DNR）|Video noise reduction (3D DNR)
映像ノイズ低減の強度|Video noise reduction strength
映像を表示できません|Could not display the video
映像を表示できませんでした。|Could not display the video.
映像上のカメラ名の位置|Camera name position on video
映像上の日時の位置|Timestamp position on video
応答がありません。続く場合は、カメラの電源と、PCと同じネットワークにつながっているかを確認してください|No response. If this continues, check that the camera is powered on and on the same network as this PC.
音あり|Sound on
音声|Audio
音声と通知|Audio and notifications
音声ノイズ低減|Audio noise reduction
音声ノイズ低減のレベル|Audio noise reduction level
音声を録音（高画質）|Record audio (high-quality stream)
下の「静止画を更新」で取得|Select Update image to load
可|Yes
火|Tue
画像付きプッシュ通知|Image push notifications
画面表示|Display
基本サービス|Basic service
機器情報|Device info
登録したカメラと一致しません。カメラを交換したり、名前を変えたりした場合は、READMEを見て設定を直してください|This is not the camera that was set up. If you replaced or renamed the camera, correct the settings as described in the README.
逆光補正|Backlight compensation
逆光補正の設定値|Backlight compensation level
金|Fri
型番|Model
月|Mon
検索結果を読み込めませんでした|Could not read search results
検索済みの録画はありません。各カメラの検索状況を確認してください。|No search results yet. Check each camera's search status.
検知|Detection
検知後の録画時間|Post-detection recording duration
検知後の録画時間の選択肢（秒）|Post-detection recording options (seconds)
検知時のサイレン|Siren on detection
検知時の点灯時間設定|Light duration on detection
検知前の録画時間設定|Pre-detection recording duration
元の項目名|Original field
現在の設定値|Current value
現在の昼夜判定|Current day/night state
更新|Refresh
更新できませんでした|Could not refresh
更新時の電波強度・電池残量|Wi-Fi strength and battery level
更新中|Refreshing
更新中（{0}秒）|Refreshing ({0} s)
構成バージョン|Configuration version
項目を検索|Search settings
項目名の意味|Meaning
高画質|High quality
高画質 4K|High quality 4K
左右反転|Mirror horizontally
再取得|Reload
再生|Play
最小高さ|minimum height
最小幅|minimum width
最大高さ|maximum height
最大幅|maximum width
彩度|Saturation
済み|Formatted
指定日の録画を検索できませんでした|Could not search recordings for the selected date
時刻の表示形式|Time format
自動停止|Auto-stopped
車両|Vehicle
取得できませんでした|Could not retrieve data
取得結果を読み込めませんでした|Could not read the response
充電完了|Fully charged
充電状態|Charging status
充電中|Charging
重要なアラート（iPhone）|Critical alerts (iPhone)
消音|Mute
詳細|Details
上下反転|Flip vertically
色合い|Hue
新しいバージョンあり|New version available
新しいバージョンの報告なし|No new version reported
人物|Person
水|Wed
製品番号|Product number
静止画・録画一覧・機器情報を更新|Refresh snapshots, recordings, and device information
静止画と録画一覧を更新できません|Could not refresh snapshot or recordings
静止画なし|No snapshot
静止画を開く|Open snapshot
静止画を開けません。更新してから再度お試しください。|Could not open the snapshot. Refresh and try again.
静止画を更新できません|Could not refresh the snapshot
赤外線ライト|Infrared lights
接続先IPアドレス|Camera IP address
接続中（{0}秒）|Connecting ({0} s)
接続中のWi-Fi（SSID）|Connected Wi-Fi (SSID)
設定|Settings
設定を取得しています（{0}秒）|Reading settings ({0} s)
全時間帯（週168時間）|All hours (168 hours/week)
速度|Speed
対応機能（機器が返す値）|Capabilities (device values)
代替DNS|Secondary DNS
昼夜しきい値の最小値|Minimum day/night threshold
昼夜しきい値の最大値|Maximum day/night threshold
昼夜の切替しきい値|Day/night switch threshold
昼夜モード|Day/night mode
長さ|Duration
直近24時間|Last 24 hours
直近24時間に録画はありません。前の録画は日付を選んで検索できます。|No recordings in the last 24 hours. Select a date to find older recordings.
通常速度|Normal speed
停止中|Stopping
電池温度|Battery temperature
電池残量|Battery level
登録済み|Configured
土|Sat
動画を開けませんでした。|Could not open the recording.
動画を再生できません。別の画質もお試しください。|Could not play the recording. Try the other quality setting.
動体検知・時間帯別感度表|Motion sensitivity by time of day
動体検知（PIR）|PIR motion detection
動体検知の感度|Motion sensitivity
動物|Animal
匿名FTP|Anonymous FTP
読み取り専用|Read-only
日|Sun
日付と時刻・管理|Date, time, and administration
日付の表示形式|Date format
任意の動き|Any motion
認証エラー。入力ファイルを確認してください|Authentication failed. Check the credentials file.
認証ファイルが見つからないか形式が違います|Credentials file missing or invalid
{0} がありません。READMEの「準備」の手順4で作ってください|{0} is missing. Create it as described in step 4 of "Install and configure" in the README.
{0} がありません。.local/cameras.json の credentials_file に書いた名前と置き場所を確認してください。作り直すときは、credentials.example.txt をコピーして使えます|{0} is missing. Check the name and place written as credentials_file in .local/cameras.json. To create it again, you can copy credentials.example.txt.
{0} の文字コードがUTF-8ではありません。メモ帳で開き、文字コードをUTF-8にして保存し直してください|{0} is not saved as UTF-8. Open it in Notepad and save it again with the encoding UTF-8.
{0} を読み込めません。ほかのアプリで開いていないかを確かめてください|{0} cannot be read. Check whether another app has it open.
{0} のユーザー名の行を読み取れません。User name / ユーザー名: "…" の形で、前後を半角の " で囲んでください|The user name line in {0} cannot be read. Write it like User name / ユーザー名: "…", with a straight " on both sides.
{0} のパスワードの行を読み取れません。Password / パスワード: "…" の形で、前後を半角の " で囲んでください|The password line in {0} cannot be read. Write it like Password / パスワード: "…", with a straight " on both sides.
{0} のユーザー名とパスワードの行を読み取れません。READMEの「準備」の手順4の例と同じ形にしてください|The user name and password lines in {0} cannot be read. Write them like the example in step 4 of "Install and configure" in the README.
{0} にユーザー名の行が2つ以上あります。1つだけ残してください|{0} has more than one user name line. Keep only one.
{0} にパスワードの行が2つ以上あります。1つだけ残してください|{0} has more than one password line. Keep only one.
.local/credentials.json を読み取れません。READMEの「準備」の手順4の例と見比べて直してください|.local/credentials.json cannot be read. Compare it with the example in step 4 of "Install and configure" in the README and correct it.
credentials.txt の ID と PASSWORD を、カメラのユーザー名とパスワードに書き換えてください|Replace ID and PASSWORD in credentials.txt with your camera's user name and password
.local/cameras.json のカメラ設定を確認してください|Check the camera configuration in .local/cameras.json
否|No
標準|Standard
標準画質|Standard quality
標準画質と高画質4Kの両方で再生できませんでした。一覧やカメラの接続を確認してください。|Playback failed at both quality levels. Check the recording list and camera connection.
標準画質に切り替えて読み込んでいます…|Switching to standard quality…
不明|Unknown
不明な項目|Unknown field
変更可否は純正アプリなどからの変更可否です。この画面は読み取り専用です。— は機器の項目名が未確認、または集計・派生値です。|User changeable refers to the official app or another supported interface. This window is read-only. A dash denotes a derived value or an unverified field name.
放電中|Discharging
満杯時に最古の録画を上書き|Overwrite oldest recordings when full
未フォーマット|Unformatted
未マウント|Not mounted
未取得|Unavailable
未設定|Not configured
無効|Disabled
無効（週0時間）|Disabled (0 hours/week)
無制限|Unlimited
明るさ|Brightness
木|Thu
夜間スマート|Smart night mode
夜間常時点灯|Always on at night
約 0 秒|About 0 s
優先DNS|Primary DNS
露出モード|Exposure mode
録画|Recording
録画の再生|Recording playback
録画の上書き・保存期間の選択肢（機器の値）|Overwrite and retention options (device values)
録画の保存期間|Recording retention
録画ファイルの分割時間設定|Recording segment duration
録画を検索中…|Searching recordings…
録画を再生|Play recording
録画を取得できません。一覧を更新するか、別の画質をお試しください。|Could not retrieve the recording. Refresh the list or try the other quality setting.
録画を読み込めませんでした。接続と録画一覧を確認してください。|Could not load the recording. Check the connection and recording list.
録画一覧がありません。上の更新ボタンで取得できます。|No recording list. Select Refresh to load it.
録画一覧を更新してから、もう一度録画を選んでください。|Refresh the recording list, then select the recording again.
録画一覧を更新できません|Could not refresh the recording list
録画開始|Start
録画終了|End
前の日|Previous day
次の日|Next day
日付を選ぶ|Choose a date
前の月|Previous month
次の月|Next month
日,月,火,水,木,金,土|Su,Mo,Tu,We,Th,Fr,Sa
{0} 録画あり|{0}, has recordings
{0} 検索待ち|{0}: waiting to search
緑の日：{0}に録画があります|Green: recordings from {0}
{0}の録画日を調べています（{1}秒）|Finding recording dates: {0} ({1} s)
{0}の録画日は、今の操作が終わったら調べます|{0}: dates will be checked when the camera is free
{0}は未確認|{0}: not checked
{0}は{1}に確認|{0}: checked {1}
{0}を調べる|Check {0}
{0}も調べる|Check {0} too
録画日を取得できませんでした|Could not find recording dates
{0}の更新に失敗しました。前回のデータが表示される場合があります。|Refresh failed for {0}. Previously cached data may still be visible.
　残り {0}:{1:D2}|  {0}:{1:D2} left
{0} 秒遅れ|{0} s behind
{0} {1:N0}件|{0}: {1:N0} recordings
{0} 検索中（{1}秒）|{0}: searching ({1} s)
{0} 未検索|{0}: not searched
{0}の機器情報と設定|{0} information and settings
{0}　SDカード録画|{0} SD card recording
{0}台を更新|Refresh {0}
{0:N0} 件|{0:N0} recordings
{0}のキーフレーム間隔（機器の値）|{0} keyframe interval (device value)
{0}のビットレート|{0} bitrate
{0}のフレームレート|{0} frame rate
{0}の圧縮形式|{0} codec
{0}の解像度|{0} resolution
{0}の検知感度|{0} detection sensitivity
{0}の検知対象・{1}（機器の値）|{0} target {1} (device value)
{0}の検知遅延|{0} detection delay
{0}のポート番号|{0} port number
周辺にある同じ名前の電波 {0}（{1}件）|Nearby signals with the same name: {0} ({1})
{0}・{1}|{0} · {1}
{0}・{1}（{2}）|{0} · {1} ({2})
{0} 秒進み|{0} s ahead
▶　{0}台ライブ|▶ Live: {0}
●  ライブ   {0:HH:mm:ss}{1}|● Live   {0:HH:mm:ss}{1}
SD 空き {0:0.0} / {1:0.0} GB|SD free {0:0.0} / {1:0.0} GB
Wi-Fi {0}　電池 {1}|Wi-Fi {0}  Battery {1}
接続中の電波 {0} dBm|Connected signal {0} dBm
周辺に同じ名前の電波はありません|No nearby signals with the same name
周辺 {0}|nearby {0}
機器の設定値 {0}|Device value {0}
週 {0} / 168 時間|{0} / 168 hours/week
静止画   {0:MM/dd HH:mm:ss}|Snapshot   {0:MM/dd HH:mm:ss}
前回の静止画   {0:MM/dd HH:mm:ss}|Previous snapshot   {0:MM/dd HH:mm:ss}
{0}（{1:MM/dd HH:mm}）|{0} ({1:MM/dd HH:mm})
読み取り専用　取得 {0:yyyy/MM/dd HH:mm:ss}|Read-only · Read at {0:yyyy/MM/dd HH:mm:ss}
録画 {0} 件|{0} recordings
録画 {0} 件（前回）|{0} recordings (previous)
右下|Bottom right
上中央|Top center
{0}（{1}）|{0} ({1})
［ひな形］| [Template]
［ひな形］は対応していない機能の初期値、［無効な値］は機器が返した意味のない数字です。（推定）は項目名などから推測した意味です。|[Template] marks default values for functions this camera lacks. [Invalid] marks meaningless numbers returned by the device. "Inferred" marks a meaning guessed from the field name.
［無効な値］| [Invalid]
動作を確認した機種は {0} です。他の機種では一部の機能が動かない場合があります。|Tested models: {0}. Some functions may not work on other models.
動作未確認の機種です。動作を確認した機種は {0} です。|This model is untested. Tested models: {0}.
カメラ{0}|Camera {0}
日曜|Sunday
月曜|Monday
火曜|Tuesday
水曜|Wednesday
木曜|Thursday
金曜|Friday
土曜|Saturday
毎日 {0}|Every day {0}
毎週{0} {1}|Every {0} {1}
{0}月の最終{1} {2}|Last {1} of month {0}, {2}
{0}月の第{1}{2} {3}|{2} no. {1} of month {0}, {3}
左から {0}、上から {1} の位置に {2} × {3}|{2} × {3} at {0} from the left, {1} from the top
{0}（参照のみ）|{0} (read only)
いまの状態|Current activity
いま接続しているユーザー|Connected users
モジュールのバージョン|Module version
モジュールSpのバージョン|Module SP version
AI検知の版（推定）|AI detection version (inferred)
取得時のCPU負荷|CPU load during this read
取得時の通信量（機器の値）|Network rate during this read (device value)
配信中の映像のビットレート（機器の値）|Bitrate of the streams in use (device value)
解像度の切替（推定）|Resolution switching (inferred)
首振り|Pan and tilt
オートフォーカス|Autofocus
NASへの保存（推定）|NAS storage (inferred)
ストレージの数|Storage slots
外部センサー用の入力端子の数|Alarm input terminals
外部機器用の出力端子の数|Alarm output terminals
スマートリンクの最大動作数（推定）|Maximum smart link actions (inferred)
連携できるスマートホーム|Supported smart home services
タイムゾーン|Time zone
映像の標準方式|Video standard
カメラの自動再起動|Automatic camera restart
カメラを自動で再起動する時刻|Automatic restart time
サマータイム|Daylight saving time
サマータイムの開始|Daylight saving time start
サマータイムの終了|Daylight saving time end
このログインで使える操作・システム|Operations for this login: system
このログインで使える操作・ネットワーク|Operations for this login: network
このログインで使える操作・録画|Operations for this login: recording
このログインで使える操作・検知|Operations for this login: detection
このログインで使える操作・画質とライト|Operations for this login: picture and lights
このログインで使える操作・画面表示|Operations for this login: display
外出先からの接続（UID）|Remote access (UID)
ルーターのポートの自動開放（UPnP）|Automatic router port opening (UPnP)
ダイナミックDNS（DDNS）|Dynamic DNS (DDNS)
DDNSサービスの種類|DDNS service type
Reolink Cloudへの登録|Registered with Reolink Cloud
クラウドの種類（推定）|Cloud type (inferred)
回線の種類|Connection type
共有できるユーザー数の上限（推定）|Maximum number of shared users (inferred)
録画の暗号化コードの登録（推定）|Recording encryption code set (inferred)
高画質のビットレート方式|High quality bitrate mode
標準のビットレート方式|Standard bitrate mode
可変|Variable
固定|Constant
高画質の圧縮プロファイル|High quality compression profile
標準の圧縮プロファイル|Standard compression profile
高画質で選べる解像度|High quality resolution choices
高画質で選べるフレームレート（fps）|High quality frame rate choices (fps)
高画質のフレームレートの初期値|High quality default frame rate
高画質で選べるビットレート（kbps）|High quality bitrate choices (kbps)
高画質のビットレートの初期値|High quality default bitrate
標準で選べる解像度|Standard resolution choices
標準で選べるフレームレート（fps）|Standard frame rate choices (fps)
標準のフレームレートの初期値|Standard default frame rate
標準で選べるビットレート（kbps）|Standard bitrate choices (kbps)
標準のビットレートの初期値|Standard default bitrate
AI検知の対象|AI detection targets
動体検知でのPIRの使い方（推定）|PIR use in motion detection (inferred)
動体検知の範囲を分けるマス目|Motion detection grid
動体検知の範囲（画面に占める割合）|Motion detection area (share of the picture)
人物の検知範囲（画面に占める割合）|Person detection area (share of the picture)
車両の検知範囲（画面に占める割合）|Vehicle detection area (share of the picture)
動物の検知範囲（画面に占める割合）|Animal detection area (share of the picture)
その他の動きの検知感度|Other motion sensitivity
その他の動きの検知遅延|Other motion delay
その他の動きの検知範囲（画面に占める割合）|Other motion detection area (share of the picture)
顔の検知感度|Face sensitivity
顔の検知遅延|Face delay
顔の検知範囲（画面に占める割合）|Face detection area (share of the picture)
見張り位置へ自動で戻る機能|Return to the guard position
見張り位置へ戻るまでの時間|Time before returning to the guard position
いまの左右の向き|Current pan position
いまの上下の向き|Current tilt position
自動追尾の左端|Auto-tracking left limit
自動追尾の右端|Auto-tracking right limit
登録されているシーンの番号|Stored scene numbers
プライバシーモード（撮影の休止）|Privacy mode (camera paused)
検知時だけ明るくするときの明るさの初期値|Default brightness when detection raises the light
検知時だけ明るくするときの明るさの下限|Minimum brightness when detection raises the light
検知時だけ明るくするときの明るさの上限|Maximum brightness when detection raises the light
検知時の明るさを保つ時間の初期値|Default time to hold the detection brightness
検知時の明るさを保つ時間の下限|Minimum time to hold the detection brightness
検知時の明るさを保つ時間の上限|Maximum time to hold the detection brightness
タイマーで点灯する時間帯|Timer mode hours
赤外線ライトの明るさ|Infrared light brightness
ライト機能の版（推定）|Light feature version (inferred)
昼夜の切替しきい値の決め方|Day and night threshold mode
個別に指定|Custom
初期値から変わっている画質の項目|Picture settings changed from the defaults
拡大表示用に切り出す範囲（推定）|Area cropped for the enlarged view (inferred)
サイレンの前に鳴らす警告音（推定）|Warning sound before the siren (inferred)
選択中のサイレン音（推定）|Selected siren sound (inferred)
サイレン音の一覧の番号（推定）|Siren sound list number (inferred)
内蔵の音声ファイル|Stored audio files
内蔵の音声ファイルの用途|Purpose of the stored audio files
応答メッセージ|Reply message
通話の方式|Talk mode
同時に話せる|Both sides at once
交互に話す|One side at a time
通話の音声形式|Talk audio format
通話の音声のサンプリング周波数|Talk audio sample rate
通話の音声の量子化ビット数|Talk audio bit depth
通話の音声のチャンネル|Talk audio channels
モノラル|Mono
ステレオ|Stereo
プッシュ通知（カメラ側）|Push notifications (camera side)
プッシュ通知の機能|Push notification functions
タイマーでの点灯|Timer mode
送信間隔|Interval
画像付きの通知|Notifications with pictures
100%（非検知領域なし）|100% (no excluded area)
制限なし（0）|No limit (0)
ひな形・無効・不明な項目を隠す（{0}件）|Hide template, invalid, and unknown fields ({0})
自動|Automatic
手動|Manual
表示中の録画を保存|Save listed recordings
下の一覧にある録画のうち、保存先にまだ無いものをPCに保存します|Saves the recordings listed below to this PC, except those already in the save folder
保存|Save
録画の保存|Save recordings
保存先のフォルダを選んでください|Choose a save folder
前の保存先が見つかりません。保存先のフォルダを選んでください|The previous save folder was not found. Choose a save folder
画像を保存|Save image
画像を保存しました|Image saved
画像を保存できませんでした|Could not save the image
録画を保存しています|Saving recordings
保存が終わりました|Saving finished
保存を中止しました|Saving stopped
中止しています…|Stopping…
保存できなかった録画があります|Some recordings were not saved
{0} / {1}本|{0} of {1}
保存 {0}本　｜　保存済み {1}本　｜　失敗 {2}本　｜　未処理 {3}本|Saved {0}  ｜  Already saved {1}  ｜  Failed {2}  ｜  Not processed {3}
保存先　{0}|Save folder: {0}
保存先を変更|Change folder
フォルダを開く|Open folder
もう一度|Try again
中止|Stop
閉じる|Close
保存先の空き容量が足りません|The save folder's drive is full
保存先に書き込めません|Cannot write to the save folder
保存先のフォルダを開けませんでした。|Could not open the save folder.
保存を始められませんでした。アプリのフォルダに書き込めるかを確かめてください。|Could not start saving. Check that the app's folder can be written to.
同じ名前になる録画が、一覧にもう1本あります|Another recording in the list would get the same name
前後の録画との区切りを確かめられませんでした|Could not tell it apart from the recordings next to it
録画を最後まで受け取れませんでした|The whole recording did not arrive
時間内に受け取れませんでした|It did not arrive in time
{0}の残りの録画は、同じ理由で失敗するため飛ばしました。|Skipped the other recordings of {0}, because they would fail for the same reason.
""";
}
