# Reolink Manager

[English](README.en.md)

Reolinkカメラの静止画、ライブ映像、SDカードの録画、機器設定をLAN内で確認する、Windows用の非公式ビューアーです。Reolink社による提供・運営ではありません。カメラの設定や録画ファイルは読み取り専用です。

![Reolink Managerのメイン画面。3台のカメラの静止画とSDカードの録画一覧](docs/screenshots/reolink-manager-ja.png)

*サンプルのカメラ画像と録画一覧を表示した画面です。*

## 準備

1. Windows版の [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)、[Python 3.14](https://www.python.org/downloads/windows/)、64ビット版の [VLC](https://www.videolan.org/vlc/download-windows.html) をインストールします。VLCは、ダウンロードボタンの横の一覧から「Installer for 64bit version」を選びます。Windows版のFFmpegもダウンロードします。[FFmpegの公式サイト](https://ffmpeg.org/download.html)が案内している [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) の `ffmpeg-release-essentials.zip` には、必要な `ffmpeg.exe` と `ffprobe.exe` が入っています。
2. このリポジトリをクローンし、プロジェクト直下で次のPowerShellコマンドを実行します。公開リポジトリはソース配布です。ビルドすると `app` フォルダが作られます。置き場所は、自分のユーザーフォルダ（`C:\Users\<自分の名前>`）の中で、OneDriveなどで同期されない所をすすめます。理由は[ローカルデータと開発](#ローカルデータと開発)に書いてあります。

   ```powershell
   py -3.14 -m venv .venv
   .\.venv\Scripts\python.exe -m pip install -r requirements.txt
   dotnet publish .\Viewer\ReolinkManager.csproj -c Release -o .\app
   New-Item -ItemType Directory -Force .local
   ```

   FFmpegのzipファイルを展開し、中にある `ffmpeg-` で始まるフォルダを、プロジェクト直下に置きます。`ffmpeg-〇〇\bin\ffmpeg.exe` という並びになれば正しい場所です。FFmpegのフォルダは1つだけにしてください。2つあると、どちらも使えません。

3. `.local/cameras.json` をUTF-8で作ります。カメラは何台でも、どの順番でも書けます。画面には書いた順に並びます。以下のIPアドレスと名前は例です。

   ```json
   {
     "cameras": {
       "camera1": { "ip": "192.0.2.10", "name": "Camera 1", "model": "RLC-810WA", "label": "カメラ1" },
       "camera2": { "ip": "192.0.2.11", "name": "Camera 2", "model": "Argus 3 Ultra", "label": "カメラ2" }
     },
     "battery_wifi_ssid": "Example Wi-Fi"
   }
   ```

   | 項目 | 内容 |
   |---|---|
   | `camera1` など | カメラごとに重ならない名前。半角の英数字、`-`、`_` で32文字まで。保存フォルダーの名前にも使います |
   | `ip` | 必須。純正アプリで確認したLAN内のIPアドレス |
   | `model` | 機種名。書くと、接続先の機種と一致するか確認します。対応機種以外は省略できます |
   | `name` | カメラ本体に登録した名前。書くと、接続先と一致するか確認します。省略できます |
   | `label` | 画面に表示する名前。省略すると「カメラ1」のように番号で表示します |
   | `battery` | 対応機種以外の電池式カメラでは `true` にします |
   | `battery_wifi_ssid` | 電波強度の確認で照合するSSID。省略すると、カメラが接続中のSSIDを使います |

4. カメラのユーザー名とパスワードを `credentials.txt` に書きます。次のコマンドは、`credentials.txt` がないときだけ、ひな形をコピーして作り、メモ帳で開きます。

   ```powershell
   if (-not (Test-Path .\credentials.txt)) { Copy-Item .\credentials.example.txt .\credentials.txt }
   notepad .\credentials.txt
   ```

   書き換えるのは、ひな形の `credentials.example.txt` ではなく、`credentials.txt` です。一番下の2行の `ID` と `PASSWORD` を書き換えて、保存します。前後の `"` は残してください。このファイルを使う場合は、両方を書き換えるまで、カメラに接続しません。

   ```text
   User name / ユーザー名: "ID"
   Password / パスワード: "PASSWORD"
   ```

   ユーザー名とパスワードがカメラごとに違う場合は、`.local/credentials.json` にも設定できます。カメラごとの設定、`credentials.json` の共通の設定、`credentials.txt` の順に探し、最初に見つかったものだけを使います。本物のユーザー名が `ID`、またはパスワードが `PASSWORD` の場合も、`credentials.json` に書いてください。

   ```json
   {
     "username": "共通のユーザー名",
     "password": "共通のパスワード",
     "cameras": {
       "camera2": { "username": "camera2のユーザー名", "password": "camera2のパスワード" }
     }
   }
   ```

   このアプリの動作は、カメラの管理者（Administrator）のユーザーで確かめました。一般ユーザー（User）では試していません。[Reolinkの説明](https://support.reolink.com/articles/900000605423-Introduction-to-Admin-Account-and-User-Account/)によると、一般ユーザーは、ライブと再生を使えますが、カメラの設定は変えられません。権限は機種によって少し違い、電池式カメラには、一般ユーザーを使えない機種もあります。通信に使うreolink_aioの説明では、管理者でないと一部が動きません。動かない機能があるときは、管理者のユーザーで試してください。

5. 電池式カメラでは、UIDを `.local/camera2.uid` のように、カメラごとの名前のファイルに1行で保存します。UIDは、大文字の英字と数字の16文字です。カメラ本体のラベルにあるQRコードの下か、純正アプリでカメラの歯車のアイコンから開く機器の情報（Device Info）で確認できます（[Reolinkの説明](https://support.reolink.com/articles/900005185523-How-to-Find-the-UID-for-Your-Reolink-Device/)）。UIDは、パスワードと同じように、ほかの人に見せないでください。PC側ではUDPのポート48217番を使います。電池式が複数ある場合は、書いた順に48218番、48219番と続きます。そのほかのカメラはTCPのポート9000で接続します。そのほかのカメラのUIDは、最初につながったときにアプリが読み取り、同じ形式で保存します。

6. ビルドしたアプリを起動します。

   ```powershell
   .\app\ReolinkManager.exe
   .\app\ReolinkManager.exe --lang en
   ```

   引数なしは日本語表示、`--lang en` は英語表示です。

   録画の日時は、カメラの時計の時刻をそのまま表示します。日付の検索も同じです。「今日」と直近24時間は、PCの時計で決めます。カメラとPCは、同じ地域の時刻に合わせてください。日本以外の時間帯は、模擬のカメラだけで確かめました。夏時間が終わって時計が戻る時刻をまたぐ録画は、再生も保存もできません。

## カメラのIPアドレスが変わったら

設定を直す必要はありません。カメラのIPアドレスはルーターが割り当てるため、変わることがあります。このアプリは、UIDを使ってLAN内のカメラを探し、同じカメラだと確かめてから接続します。

- **電池式カメラ：** 接続するたびに、UIDで探します。眠っている場合があるため、返事がなければ、LAN内の各アドレスにも順に呼びかけます。
- **そのほかのカメラ：** いつものIPアドレスにつながらないときに、UIDで探します。UIDを保存するため、IPアドレスが変わる前に、一度つながっている必要があります。

見つけたIPアドレスは `.local/camera1.address` のように、カメラごとのファイルに保存します。`cameras.json` は書き換えません。`cameras.json` の `ip` を直すと、そちらを優先します。

カメラが見つからない場合は、カメラの電源と、PCと同じネットワークにつながっているかを確認してください。ゲスト用Wi-Fiなど、機器どうしの通信を止めるネットワークでは見つかりません。ルーターを交換した場合は、PCとカメラの両方を新しいルーターにつないでください。VPNなどでPCが複数のネットワークにつながっていると、見つかりにくいことがあります。そのときは、VPNを切って試してください。

カメラを別の本体に交換したときは、`.local` にある、そのカメラの `.uid` と `.address` のファイルを消してください。電池式カメラでは、新しいUIDで `.uid` を作り直します。

## Windowsファイアウォール

このアプリは、Windowsの設定を変更しません。Windowsファイアウォールの許可も、ふつうは必要ありません。

0.11.1までの版では、電池式カメラのために、UDPのポート48217番の許可が必要な場合がありました。自分で登録した許可は、この版で電池式カメラにつながることを確かめてから、消してもかまいません。

## 対応機種

動作を確認した機種は **RLC-810WA** と **Argus 3 Ultra** です。

そのほかの機種も設定できますが、動作は未確認です。画面に「動作未確認」と表示します。一部の機能が動かない場合や、接続できない場合があります。

## 主な操作

- カードの**静止画を更新**で、そのカメラの静止画を取得します。電池式カメラは、起こす回数を減らすため、静止画・機器情報・直近24時間の録画一覧をまとめて取得します。右上の**〇台を更新**は、静止画・機器情報・録画一覧をまとめて取得します。上部の一括操作に電池式カメラを含めることもできます。
- 眠っている電池式カメラは、答えるまでに時間がかかることがあります。接続中は経過秒数を表示し、最大120秒まで試し続けます。電池式カメラのライブ表示は、映像が出てから3分で停止します。
- カードの画像をクリックすると、ライブを大きな画面で表示します。高画質を取得できる電池式以外のカメラでは、大きな画面が自動で高画質になります。同じカメラを複数の端末で見ているときなど、高画質を受け取れない場合は、標準画質で表示し、画面のタイトルに「（標準画質）」と出します。カードの画像の右クリックで、静止画を開く・静止画を更新・機器情報を選べます。電波強度の数字は、強さに応じて緑・黄・赤で表示します。
  - 大きな画面の映像の上でマウスホイールを回すと、マウスの位置を中心に、最大8倍まで拡大・縮小します。拡大中は、ドラッグで見る場所を動かします。ライブは縮小した映像を表示するため、4Kのカメラでは、細かい所は録画の高画質再生のほうがよく見えます。
- 録画は、▶、ダブルクリック、Enterで再生します。再生画面では、映像のクリックで一時停止と再開、Fキーで再生画面の最大化と元に戻すができます。スペースキーで一時停止と再開、左右の矢印キーで1秒ずつ戻る・進む、ピリオド（.）キーで1コマ進めます（一時停止したまま）。Escで再生画面を閉じます。
  - 映像の上でマウスホイールを回すと、マウスの位置を中心に、最大8倍まで拡大・縮小します。拡大中は、ドラッグで見る場所を動かします。
  - 映像を右クリックして**画像を保存**を選ぶと、見えているコマをPNGの画像で保存します。拡大中は、見えている範囲だけを保存します。狙ったコマを保存するときは、先に一時停止してください。保存先は、録画の保存と同じフォルダです。保存した画像の色合いは、再生画面とわずかに異なる場合があります。
- 録画一覧の**◀**と**▶**で、1日ずつ前や後の録画を表示します。真ん中の日付のボタンを押すと、カレンダーから日を選べます。どちらも、選んでいるカメラの録画をすぐに検索します。電池式カメラも検索します。過ぎた日の一覧をカメラに聞くのは、1日に1回だけです。カレンダーで録画がないと分かっている日は、聞かずに0件と表示します。
- カレンダーでは、録画のある日が緑になります。開いた月の分を、電池式以外のカメラから自動で調べます。電池式カメラの分は、カレンダーの**〇〇も調べる**を押すと調べます。
- 録画を選ぶと高画質から再生を試し、必要に応じて標準画質へ切り替えます。
- 録画一覧の上の**表示中の録画を保存**で、一覧にある録画をまとめてPCに保存します。1本だけ保存するときは、録画を右クリックして**保存**を選びます。最初に保存するときに、保存先のフォルダを選びます。あとから変えるときは、保存の画面の**保存先を変更**を使います。
  - カメラが録画したときの画質のまま、映像と音声を再圧縮せずにMP4で保存します。カメラのSDカードにある録画は変わりません。
  - ファイル名は `2026-12-24_11-37-34_玄関.mp4` のように、録画の開始日時（カメラの時計の時刻）とカメラ名です。カメラ名が重なっているときは、`cameras.json` の `camera1` などの名前も付けます。
  - 同じ名前のファイルが保存先にある録画は、保存済みとして飛ばします。上書きはしません。カメラ名を変えたり、保存したファイルの名前を変えたりすると、同じ録画をもう一度保存します。
  - 録画の境目を判定できないことを検出した場合は、保存せずに失敗と表示します。短い録画がほぼ切れ目なく続く場合は、次の録画の映像が混ざることがあります。RLC-810WAとArgus 3 Ultraで試した録画では、混入は確認されませんでした。
- カードの**機器情報**は主要な項目を表示します。「主要な項目だけ表示」を外すと、ほかの項目も表示します。各項目で、元の項目名、意味、現在値、純正アプリなどからの変更可否を確認できます。元の項目名や現在値で検索できます。純正アプリに説明のない項目にも、公開資料と実機の値から読み解いた意味を付けています。推測した意味には「（推定）」、カメラが対応していない機能の初期値には「［ひな形］」、意味のない数字には「［無効な値］」と表示します。これらの項目と、意味が分からない項目は、最初は隠れています。「ひな形・無効・不明な項目を隠す」も外すと、すべての項目を表示します。
- 機器情報の画面には、純正アプリに出ない情報も表示します。取得時のCPU負荷、接続中のユーザー、自動再起動の予定、選べる解像度、検知範囲の割合などです。表示できる項目は機種によって異なります。
- 電池式カメラの機器情報の画面にある**電波強度を確認**で、接続中の電波と、周辺にある同じ名前の電波の強度を調べます。カードには接続中の強度を表示し、取得できない場合は「周辺」と付けて範囲を表示します。

## 電池式カメラがつながらないように見えるとき

眠っている電池式カメラは、故障や切断ではなくても、返事が遅いことがあります。次の結果は、**Argus 3 Ultra**（ファームウェア `v3.0.0.6395_26042702`）1台を、2026年12月にLAN内で測ったものです。

- 起きているときは、0.1秒ほどで返事がありました。
- しばらく接続していないときは、ブロードキャストへの返事に、6秒かかったときと、52秒かかったときがありました。
- 最後の接続から20秒ほどあけて、2つの方法を4回ずつ比べました。ブロードキャストだけでは、返事は1回だけで、93秒かかりました。残りの3回は、120秒待っても返事がありませんでした。LAN内の各IPアドレスへ直接（ユニキャストで）呼びかける方法を加えると、4回とも約5秒で返事がありました。ただし、PCが以前の通信でカメラのMACアドレスを覚えていて、有利な条件だった可能性があります。
- 別のときには、直接の接続を約10秒試しても、返事を受け取れませんでした。

そのため、すぐにつながらないときは、まず接続の結果が出るまで待ってください。このアプリは、最大120秒まで試し続けます。最初はブロードキャストと、最後に分かっているIPアドレスへの呼びかけを使います。返事が遅いときは、探すLANがはっきりしていて、広すぎなければ、LAN内の各IPアドレスにも呼びかけます。カメラを起こすために、Reolinkのサーバーは使いません。同じようなソフトを作る場合は、10秒ほどで切断と判断しないことをおすすめします。

測定は1台だけで、回数も少なく、返事が遅れる原因は分かっていません。測ったときにカメラが本当に眠っていたかも、直接は確かめていません。ほかの機種やファームウェアでは、結果が違う可能性があります。

## 同じようなソフトを作る人へ

RLC-810WA 2台とArgus 3 Ultra 1台で開発したときに、分かったことです。ほかの機種では違う可能性があります。

- **ファイアウォール：** 起きている電池式カメラで、Windowsファイアウォールの既存の許可の対象外にした受信ポートを使って、1台のPCで試しました。カメラのIPアドレスへ直接呼びかけると、2回とも、20秒待っても返事を受け取れませんでした。UIDを入れてブロードキャストで呼びかけると、受け取れました。カメラが、呼びかけた先とは別のUDPポートから返事をすることも観測しました。これが理由だと考えていますが、確定はしていません。UIDを入れたブロードキャストは、同じLAN内のほかの機器も受信できます。呼びかけの処理は、`camera.py` の `UidConnection` にあります。
- **UDPの受信：** 使われていないUDPポートへ送ると、Windows版Pythonのasyncio（`ProactorEventLoop`）が、そのソケットの受信をやめることがあります。Pythonには2つの問題が報告されています。[1つ目](https://github.com/python/cpython/issues/91227)は3.11.9、3.12.3、3.13.0で、[2つ目](https://github.com/python/cpython/issues/127057)は3.13.16と3.14.8で修正されました。3.14.2を使ってPCの中だけで試すと、2つ以上続けて送ったときに受信が止まりました。ソケットの `SIO_UDP_CONNRESET` と `SIO_UDP_NETRESET` を無効にすると、止まりませんでした。このアプリも、カメラの探索と電池式カメラとの通信に使うUDPソケットで、この2つを無効にしています（`camera.py` の `keep_receiving`）。
- **設定の値：** カメラは、対応していない機能の初期値や、意味のない数字も返します。たとえば、純正アプリに5 GHzで接続中と表示されたRLC-810WAでも、カメラが返すWi-Fiチャンネル（`Wifi.channel`）は `1` でした。値をそのまま設定として表示しないほうが安全です。このアプリは、見分けられたものに印を付けて表示します（`camera.py` の `assess_settings`）。
- **録画の長さ：** 3台の録画22本を調べると、実際の長さは、カメラが返す一覧の秒数より0.03〜1.98秒長くなっていました。一覧にある終わりの時刻までを頼むと、最後の部分が届かないことがあります。このアプリは、録画を保存するとき、終わりを4秒延ばして受け取り、前後の録画の部分を除きます（`camera.py` の `RecordingPicker`）。

### コードの一部を使うとき

次の部品は、その部分だけをコピーして使えます。ファイルの先頭にある `import` や `using` のうち、部品が使うものも必要です。場所は、ファイルの中を関数の名前で検索すると見つかります。

| やりたいこと | 場所 | 一緒にコピーするもの | 使い方の例 |
|---|---|---|---|
| 検知範囲が画面の何%かを、カメラが返すBase64の表から計算する | [`extra_settings.py`](extra_settings.py) の `area_percent` | なし | [`test_camera.py`](test_camera.py) の `test_detection_area_ignores_padding_and_rejects_unexpected_tables` |
| UIDからLAN内のカメラのIPアドレスを調べる | [`camera.py`](camera.py) の `keep_receiving` から `find_by_uid` まで | 定数 `EVERYONE`、`WIRED_PORT`、`SWEEP_FIRST`、`SWEEP_EVERY`、`SWEEP_LARGEST`、`SEARCH_LIMIT` | [`camera.py`](camera.py) の `open_battery`（接続してログインする）、`connect_wired`（IPアドレスを探す）。[`test_camera.py`](test_camera.py) の `test_greeting_reaches_every_address_and_continues_with_the_one_that_answers` |
| 受け取ったデータから、目的の録画1本を取り出す | [`camera.py`](camera.py) の `RecordingPicker` | 例外 `ClipUnavailable`、`ClipUnclear` | [`camera.py`](camera.py) の `save_clip`。[`test_camera.py`](test_camera.py) の `test_whole_recording_is_taken_out_from_between_its_neighbours` |
| WPFの画像を、ホイールで拡大し、ドラッグで動かす | [`Viewer/LiveZoom.cs`](Viewer/LiveZoom.cs) の全体 | なし。プロジェクトの `ImplicitUsings` が無効なら、`using System;` と `using System.Linq;` を足す | [`Viewer/CameraPanel.xaml.cs`](Viewer/CameraPanel.xaml.cs) の `OpenLiveWindow` |

一番上の部品は、カメラがなくても試せます。リポジトリの一番上のフォルダでPythonを開き、次のコードを実行してください。2×2の検知範囲のうち、上の2マスだけが有効な見本です。`wAAA` はその表をBase64にしたもので、結果の `50` は画面の50%を表します。

```python
from extra_settings import area_percent

print(area_percent("wAAA", width=2, height=2))  # 50
```

- `camera.py` は、importせずに、必要な部分をコピーしてください。importすると、`.local/cameras.json` を読み、そのプログラム全体のログ出力（Pythonの `logging`）を止めます。
- UIDで探す部品は、Windows専用です。reolink_aioの内部用の関数を置き換えているため、ほかの版では動かない可能性があります。`camera.py` の2つの部品を試したのは、reolink_aio 0.23.4だけです。
- コピーしたコードを公開・配布するときは、[LICENSE](LICENSE) の著作権表示と許諾の文も一緒に入れてください。`camera.py` の2つの部品には、reolink_aioのコードを元にした所があるので、[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) も入れてください。

## ローカルデータと開発

認証情報、UID、接続設定、静止画、録画はローカルに保存されます。設定ファイルは平文です。`credentials.txt`、`.local/`、`output/` を共有対象から外してください。一時再生ファイルの保存先は `.local/playback/` です。録画の保存先は `.local/viewer.json` に、保存に失敗した日時と種類は `.local/save-errors.log` に記録します。カメラとのやり取りに失敗した日時、操作、段階、エラーの名前は `.local/errors.log` に記録します。IPアドレス、UID、パスワードは書きません。録画を保存するフォルダがOneDriveなどで同期されていると、映像がクラウドにも送られます。

設定ファイルは暗号化されていないため、フォルダを読める人は、カメラのパスワードとUIDも読めます。

- Cドライブの直下に作ったフォルダは、ふつうは同じPCのほかのアカウントからも読み書きできます。
- 自分のユーザーフォルダの中は、ふつうはほかの一般のアカウントから読めません。PCの管理者は読めます。
- OneDriveなどで同期されるフォルダに置くと、パスワードとUIDもクラウドに送られます。

カメラの設定や実機がなくてもテストを実行できます。

```powershell
.\.venv\Scripts\python.exe -m unittest -v test_camera
```

このテストで確かめるのは、おもにPythonのコードです。`Viewer/` の画面には、自動テストがほとんどありません。画面を直したときは、次のコマンドでビルドできることを確かめてから、実際に動かして確かめてください。

```powershell
dotnet build .\Viewer\ReolinkManager.csproj -c Release
```

`Viewer/` を直した結果は、「準備」の手順2の `dotnet publish` をもう一度実行するまで、`app` のアプリに入りません。`camera.py` を直した結果は、保存するとすぐ、`app` のアプリにも効きます。

`ReolinkManager.exe` には、`--verify` で始まる、開発中の確認用の指定があります。`--verify` だけはカメラにつながりませんが、`--verify-live` のように続きがあるものは、本物のカメラにつながることがあります。電池式カメラを起こすものもあります。

## ファイルの役割

コードを読む人や直す人のための一覧です。画面はC#、カメラとの通信はPythonです。画面はカメラと直接通信せず、`camera.py` を別のプロセスとして起動します。`camera.py` には、カメラの設定を変える命令を入れていません。

| ファイル | 役割 |
|---|---|
| `camera.py` | カメラとの通信。カメラを探す、ログイン、静止画、ライブ、録画の検索と受け取り、機器情報 |
| `extra_settings.py` | 純正アプリに出ない機器情報の読み取り。`camera.py` が使います |
| `test_camera.py` | `camera.py` と `extra_settings.py` のテスト |
| `Viewer/App` | アプリの起動と、共通の見た目 |
| `Viewer/CameraService.cs` | `camera.py` の起動と、結果の読み込み |
| `Viewer/MainWindow`、`CameraPanel`、`DayPicker` | メイン画面、カメラのカード、カレンダー |
| `Viewer/LargeLive.cs`、`LiveZoom.cs` | 大きなライブ画面の高画質と、拡大 |
| `Viewer/PlayerWindow` | 録画の再生 |
| `Viewer/SaveWindow`、`SaveFiles.cs` | 録画と画像の保存 |
| `Viewer/SettingsWindow`、`SettingFields.cs`、`SettingMeanings.cs` | 機器情報の画面、元の項目名と変更可否、項目の意味 |
| `Viewer/FailureLog.cs` | `.local/errors.log` への記録 |
| `Viewer/Ui.cs` | 画面の日本語に対応する英語。画面の文を足すときは、ここに訳も足します |

`.cs` を付けていない名前は、画面の配置（`.xaml`）と動き（`.xaml.cs`）の2つのファイルです。

困ったときに、最初に読む場所の例です。左から順にたどります。

| 症状 | 読む順番 |
|---|---|
| カメラとのやり取りで、エラーの文が出る | `.local/errors.log` の日時、操作、段階 → `CameraService.cs` の `FriendlyError`、`LoginProblem` → `camera.py` の `error_code`、`explain` |
| 機器情報の項目が「未取得」になる | `camera.py` の `read_settings` → `SettingsWindow.xaml.cs` の `ShowSettings`。元の項目名は `SettingFields.cs`、細かい項目の意味は `SettingMeanings.cs` |
| 日を変えたとき、録画が出ない | `MainWindow.xaml.cs` の `ShowDay`、`SearchFreeCameras` → `CameraPanel.xaml.cs` の `ShowKnownDay`、`SearchHistoryAsync` → `CameraService.cs` の `FetchedDay`、`SearchDay` → `camera.py` の `recordings` |
| 録画をまとめて保存すると、途中で止まる | `SaveWindow.xaml.cs` の `SaveAsync` → `CameraPanel.xaml.cs` の `FetchToSave` → `CameraService.cs` の `Download` → `camera.py` の `playback`、`save_clip`、`error_code`。保存先への移動と失敗の記録は `SaveFiles.cs` |

## ライセンス

このリポジトリの独自コードは [MITライセンス](LICENSE) です。外部の依存ライブラリやツールには各プロジェクトのライセンスが適用されます。カメラとの通信には [reolink_aio](https://github.com/starkillerOG/reolink_aio) を使い、ライブ受信の実装時に [Neolink](https://github.com/thirtythreeforty/neolink) のプロトコル実装を参照しました。`camera.py` の一部は、reolink_aioのコードを元にしています（[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)）。
