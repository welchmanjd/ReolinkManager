// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReolinkManager;

/// <summary>Start and End are the times that the camera's own clock showed. Never convert them to another time zone.</summary>
internal record Clip([property: JsonConverter(typeof(CameraTime))] DateTime Start, [property: JsonConverter(typeof(CameraTime))] DateTime End,
    long Seconds, long Bytes, string File)
{
    public string Location { get; set; } = "";
    public string Key { get; set; } = "";
    public DateOnly? RecordingDay { get; set; }
    public string Length => TimeSpan.FromSeconds(Seconds).ToString(@"hh\:mm\:ss");
    public string Size => $"{Bytes / 1_000_000d:0.0} MB";
    // The list shows only the file's own name. The whole path on the SD card is in its tooltip.
    public string FileName => File[(File.LastIndexOf('/') + 1)..];
}

/// <summary>Lists of version 0.16.0 and earlier have a time zone behind the time. Without this, it would be converted to the PC's.</summary>
internal sealed class CameraTime : JsonConverter<DateTime>
{
    public override DateTime Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.GetDateTimeOffset().DateTime;
    public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>End is when the list was fetched, or the end of its day, by the clock of the PC.</summary>
internal record RecordingIndex(DateTime End, Clip[] Clips);
internal record Summary(int? Signal, Storage[]? Storage, int? Battery, string? Type);
internal record Storage(bool Mounted, long Capacity, long Free);
internal record CameraInfo(string Key, string Label, string Name, string Model, bool Battery);
/// <summary>The days with recordings of the months asked for so far, and when each month was asked for.</summary>
internal record RecordingCalendar(Dictionary<string, DateOnly[]> Months, string[]? Unavailable, Dictionary<string, DateOnly>? Checked = null)
{
    internal static string Key(DateOnly month) => month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
    internal DateOnly? CheckedOn(DateOnly month) => Months.ContainsKey(Key(month)) && Checked != null
        && Checked.TryGetValue(Key(month), out var day) ? day : null;
    /// <summary>Every month is worth asking for once a day, because a full SD card loses its oldest recordings.</summary>
    internal bool Knows(DateOnly month, DateOnly today) => CheckedOn(month) == today;
}
internal record DeviceSettings([property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt,
    Dictionary<string, JsonElement> Values, Dictionary<string, string> Errors,
    Dictionary<string, Dictionary<string, JsonElement>>? Uninterpreted, SettingsAssessment? Assessment);
internal record SettingsAssessment(Dictionary<string, string[]> Abilities, string[] Template, string[] Invalid);
internal record WifiScan(string Ssid, int Count, [property: JsonPropertyName("min_dbm")] int? MinDbm,
    [property: JsonPropertyName("max_dbm")] int? MaxDbm, [property: JsonPropertyName("checked_at")] DateTimeOffset CheckedAt,
    [property: JsonPropertyName("connected_dbm")] int? ConnectedDbm = null)
{
    public string? Range => Count > 0 && MinDbm is int min && MaxDbm is int max && min <= max
        ? (min == max ? $"{min} dBm" : $"{min}〜{max} dBm") : null;
}
internal sealed class PlaybackDownloadException(string code, string message) : IOException(message)
{
    internal string Code => code;
    internal bool CanTryOtherQuality => code is "ClipUnavailable" or "NoDataError" or "UnexpectedDataError";
    // The next recording of the same camera would fail in the same way.
    internal bool EndsCamera => code is "connection" or "battery_unavailable" or "busy" or "wrong_device" or "missing_uid"
        or "authentication" or "credentials_file" or "credentials_unedited" or "camera_config";
}

internal static class CameraService
{
    internal static readonly string Root = ResolveRoot();
    private static readonly JsonSerializerOptions Defaults = new() { PropertyNameCaseInsensitive = true };
    // Models tested with this program, and whether each one runs on a battery. Keep in step with camera.py.
    internal static readonly Dictionary<string, bool> SupportedModels = new() { ["RLC-810WA"] = false, ["Argus 3 Ultra"] = true };
    /// <summary>Without any camera: what is wrong with cameras.json. LoadCameras sets it.</summary>
    internal static string NoCamerasText { get; private set; } = "";
    /// <summary>The name of the login file, without its folder, if cameras.json names another one. LoadCameras sets it.</summary>
    private static string? OtherLoginFile { get; set; }
    private static string LoginFile => OtherLoginFile ?? "credentials.txt";
    internal static readonly CameraInfo[] Cameras = LoadCameras();
    // Keep in step with WAKE_LIMIT in camera.py. The viewer waits a little longer, so camera.py reports first.
    internal const int WakeSeconds = 120;
    private static readonly TimeSpan WakeAllowance = TimeSpan.FromSeconds(WakeSeconds + 20);

    private static bool IsBattery(string key) => Cameras.Any(c => c.Key == key && c.Battery);

    /// <summary>Reads camera.py's error output. A line that starts with @ reports how far it got. Only for a battery camera,
    /// stage gets connecting, waiting and connected. Connected means that the camera answered, before the login. The other
    /// reports are for the log of failures. Any other line is the error code.</summary>
    private sealed class Progress
    {
        private readonly List<string> _lines = [];
        private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _reading;
        private string? _code, _loginProblem;
        internal Task Connected => _connected.Task;
        internal FailureLog Log { get; } = new();
        /// <summary>The first reason why a live view had no sound. Its picture goes on, so this is not an error of the action.</summary>
        internal string? NoSound { get; private set; }

        internal Progress(Process process, Action<string>? stage) => _reading = Read(process, stage);

        private async Task Read(Process process, Action<string>? stage)
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is string line)
                {
                    if (line.StartsWith('@'))
                    {
                        var name = line[1..].Trim();
                        Log.Reported(name);
                        if (name.StartsWith("sound_")) NoSound ??= name;
                        if (Regex.Match(name, @"\Afailed CredentialsFormatError=([a-z_]+)") is { Success: true } login) _loginProblem = login.Groups[1].Value;
                        if (name == "connected") _connected.TrySetResult();
                        if (name is "connecting" or "waiting" or "connected") stage?.Invoke(name);
                    }
                    else if (line.Trim().Length > 0) lock (_lines) _lines.Add(line.Trim());
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        }

        internal void NoSpeaker()
        {
            Log.Step("sound_speaker");
            NoSound ??= "sound_speaker";
        }

        internal async Task<string> Error()
        {
            try { await _reading.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (TimeoutException) { }
            lock (_lines) return _code = _lines.LastOrDefault() ?? "";
        }

        /// <summary>The text for the code from Error. For a login that cannot be read, it tells what to correct.</summary>
        internal string Message(string code) => code == "credentials_file" ? LoginProblem(_loginProblem) : FriendlyError(code);

        /// <summary>Notes a failure in the log, unless the user stopped it or the app is closing.</summary>
        internal void Failed(string key, string action, Exception e, CancellationToken token)
        {
            if (!token.IsCancellationRequested)
                Log.Write(key, action, _code ?? (e is OperationCanceledException ? "time_limit" : e.GetType().Name));
        }

        /// <summary>Until a battery camera is connected, allow time to wake it. After that, the action's own limit applies.</summary>
        internal void Limit(CancellationTokenSource deadline, bool battery, TimeSpan afterConnect)
        {
            deadline.CancelAfter(battery ? WakeAllowance : afterConnect);
            if (battery) Connected.ContinueWith(_ =>
            {
                try { deadline.CancelAfter(afterConnect); }
                catch (ObjectDisposedException) { }
            }, TaskScheduler.Default);
        }
    }

    private static CameraInfo[] LoadCameras()
    {
        var cameras = new List<CameraInfo>();
        NoCamerasText = Ui.T(".local/cameras.json に、使えるカメラの設定がありません。READMEの例と見比べて直し、アプリを起動し直してください。");
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, ".local", "cameras.json")));
            if (config.RootElement.ValueKind == JsonValueKind.Object && config.RootElement.TryGetProperty("credentials_file", out var login)
                && login.ValueKind == JsonValueKind.String && login.GetString() is not "credentials.txt" and var path
                && Path.GetFileName(path) is { Length: > 0 } file) OtherLoginFile = file;
            if (config.RootElement.ValueKind != JsonValueKind.Object || !config.RootElement.TryGetProperty("cameras", out var entries)
                || entries.ValueKind != JsonValueKind.Object) return [];
            foreach (var entry in entries.EnumerateObject())
            {
                if (!Regex.IsMatch(entry.Name, @"\A[A-Za-z0-9_-]{1,32}\z") || entry.Value.ValueKind != JsonValueKind.Object
                    || cameras.Any(c => c.Key == entry.Name)) continue;
                string Text(string field) => entry.Value.TryGetProperty(field, out var value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
                string model = Text("model");
                bool battery = entry.Value.TryGetProperty("battery", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? flag.GetBoolean() : SupportedModels.GetValueOrDefault(model);
                cameras.Add(new CameraInfo(entry.Name, Text("label"), Text("name"), model, battery));
            }
        }
        catch (JsonException e)
        {
            NoCamerasText = Ui.F($".local/cameras.json の書き方に間違いがあります。{(e.LineNumber ?? 0) + 1}行目か、その前の行で、カンマ、かっこ、引用符を確かめて直し、アプリを起動し直してください。");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            NoCamerasText = Ui.T("カメラが設定されていません。READMEの手順で .local/cameras.json を作り、アプリを起動し直してください。");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            NoCamerasText = Ui.T(".local/cameras.json を読み込めませんでした。ほかのアプリで開いていないかを確かめて、アプリを起動し直してください。");
        }
        return [.. cameras];
    }

    internal static string SignalText(bool battery, int? dbm)
    {
        // The battery camera can report -10 as a placeholder instead of a measurement.
        if (dbm is not int value || value >= 0 || (battery && value == -10))
            return Ui.T("未取得");
        return $"{value} dBm";
    }

    private static string ResolveRoot()
    {
        // A published copy and a development build both use the workspace's camera backend.
        for (var path = new DirectoryInfo(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "camera.py"))) return path.FullName;
        return AppContext.BaseDirectory;
    }

    internal static T? Load<T>(string folder, string file) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(System.IO.File.ReadAllText(Path.Combine(folder, file)), Defaults); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static Process Start(string action, string key, params string[] arguments)
    {
        string python = Path.Combine(Root, ".venv", "Scripts", "python.exe");
        if (!File.Exists(python)) throw new InvalidDataException(PythonProblem);
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = Root,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false,
            ArgumentList = { "-I", Path.Combine(Root, "camera.py"), action, "--camera", key }
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException();
    }

    private static string PythonProblem => Ui.T("Pythonの環境（.venv フォルダ）がないか、壊れています。READMEの「準備」の手順2の、最初の2つのコマンドをもう一度実行してください。py -3.14 が使えない場合は、先に手順1のPython 3.14を入れてください");

    private static string FriendlyError(string message) => message switch
    {
        // The first two come from python.exe in .venv, when Python itself or a part of .venv is gone.
        // The others mean that the libraries are not installed. In every case camera.py could not start.
        _ when message.StartsWith("did not find executable at") || message.StartsWith("failed to locate pyvenv.cfg")
            || message.StartsWith("ModuleNotFoundError") || message.StartsWith("ImportError") => PythonProblem,
        "authentication" => Ui.T("認証エラー。入力ファイルを確認してください"),
        "credentials_unedited" => Ui.T("credentials.txt の ID と PASSWORD を、カメラのユーザー名とパスワードに書き換えてください"),
        "camera_config" => Ui.T(".local/cameras.json のカメラ設定を確認してください"),
        "wrong_device" => Ui.T("登録したカメラと一致しません。カメラを交換したり、名前を変えたりした場合は、READMEを見て設定を直してください"),
        "missing_uid" => Ui.T("電池式カメラのUIDファイルを確認してください"),
        "busy" => Ui.T("電池式カメラへの別の接続を終了してください"),
        "battery_unavailable" => Ui.T("120秒待ちましたが、電池式カメラから応答がありませんでした。しばらくしてから、もう一度試してください。続く場合は、カメラの電源と、PCと同じネットワークにつながっているかを確認してください"),
        "connection" => Ui.T("カメラに接続できません。カメラの電源と、PCと同じネットワークにつながっているかを確認してください"),
        "timeout" => Ui.T("応答がありません。続く場合は、カメラの電源と、PCと同じネットワークにつながっているかを確認してください"),
        "ClipUnavailable" => Ui.T("録画を取得できません。一覧を更新するか、別の画質をお試しください。"),
        "ClipNotIndexed" => Ui.T("録画一覧を更新してから、もう一度録画を選んでください。"),
        "FileNotFoundError" => Ui.T("FFmpegの配置を確認してください"),
        "disk_full" => Ui.T("アプリのあるドライブの空き容量が足りません"),
        _ => Ui.T("取得できませんでした")
    };

    /// <summary>What is wrong with the login, by the name that camera.py gives it. Never shows a part of the file.</summary>
    private static string LoginProblem(string? problem) => problem switch
    {
        "missing" when OtherLoginFile != null => Ui.F($"{LoginFile} がありません。.local/cameras.json の credentials_file に書いた名前と置き場所を確認してください。作り直すときは、credentials.example.txt をコピーして使えます"),
        "missing" => Ui.F($"{LoginFile} がありません。READMEの「準備」の手順4で作ってください"),
        "encoding" => Ui.F($"{LoginFile} の文字コードがUTF-8ではありません。メモ帳で開き、文字コードをUTF-8にして保存し直してください"),
        "unreadable" => Ui.F($"{LoginFile} を読み込めません。ほかのアプリで開いていないかを確かめてください"),
        "user_line" => Ui.F($"{LoginFile} のユーザー名の行を読み取れません。User name / ユーザー名: \"…\" の形で、前後を半角の \" で囲んでください"),
        "password_line" => Ui.F($"{LoginFile} のパスワードの行を読み取れません。Password / パスワード: \"…\" の形で、前後を半角の \" で囲んでください"),
        "both_lines" => Ui.F($"{LoginFile} のユーザー名とパスワードの行を読み取れません。READMEの「準備」の手順4の例と同じ形にしてください"),
        "user_twice" => Ui.F($"{LoginFile} にユーザー名の行が2つ以上あります。1つだけ残してください"),
        "password_twice" => Ui.F($"{LoginFile} にパスワードの行が2つ以上あります。1つだけ残してください"),
        "json" => Ui.T(".local/credentials.json を読み取れません。READMEの「準備」の手順4の例と見比べて直してください"),
        _ => Ui.T("認証ファイルが見つからないか形式が違います")
    };

    /// <summary>Without main or sub, the whole recording is fetched for saving. Its row has to be in the save list.</summary>
    internal static async Task<string> Download(Clip clip, bool? main, Action<int> progress, CancellationToken token,
        Action<string>? stage = null)
    {
        string ticket = Guid.NewGuid().ToString("N");
        string path = Path.Combine(Root, ".local", "playback", ticket + ".mp4");
        string[] arguments = ["--watch", .. main is bool high ? ["--profile", high ? "main" : "sub"] : new[] { "--saving" },
            "--ticket", ticket, "--start", TimeText(clip.Start), "--end", TimeText(clip.End)];
        if (main != null && clip.RecordingDay is DateOnly day) arguments = [.. arguments, "--date", DayKey(day)];
        string action = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"playback {(main switch { true => "main", false => "sub", _ => "saving" })} {clip.Start:yyyy-MM-dd HH:mm:ss}");
        using var process = Start("playback", clip.Key, arguments);
        var watch = new Progress(process, stage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        watch.Limit(deadline, IsBattery(clip.Key), TimeSpan.FromSeconds(215));
        try
        {
            using var registration = deadline.Token.Register(() => {
                try { process.StandardInput.Close(); } catch (IOException) { }
            });
            while (await process.StandardOutput.ReadLineAsync(deadline.Token) is string line)
                if (int.TryParse(line, out int pct))
                {
                    watch.Log.Step("received", pct);
                    progress(pct);
                }
            await process.WaitForExitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(path))
            {
                var code = await watch.Error();
                throw new PlaybackDownloadException(code, watch.Message(code));
            }
            return path;
        }
        catch (Exception e)
        {
            watch.Failed(clip.Key, action, e, token);
            await CloseAsync(process);
            File.Delete(path);
            throw;
        }
    }

    private static string SaveList(string key) => Path.Combine(Root, "output", key, "recordings-saving.json");

    /// <summary>Keeps the rows that are being saved, for camera.py. An update of the list can drop them meanwhile.</summary>
    internal static void KeepSaveList(string key, IEnumerable<Clip> clips)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SaveList(key))!);
        File.WriteAllText(SaveList(key), JsonSerializer.Serialize(new
        {
            clips = clips.Select(clip => new { start = TimeText(clip.Start), end = TimeText(clip.End) })
        }));
    }

    internal static void ForgetSaveList(string key)
    {
        try { File.Delete(SaveList(key)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string DayKey(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static string TimeText(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    internal static RecordingCalendar? CachedCalendar(string key) =>
        Load<RecordingCalendar>(Path.Combine(Root, "output", key), "recording-days.json");

    internal static Task<RecordingCalendar> SearchCalendar(string key, DateOnly month, CancellationToken token, Action<string>? stage = null) =>
        ReadResult<RecordingCalendar>("calendar", key, token, stage, "--date", DayKey(month), "--months", "1");

    internal static Task<DeviceSettings> ReadSettings(string key, CancellationToken token, Action<string>? stage = null) =>
        ReadResult<DeviceSettings>("settings", key, token, stage);

    internal static Task<WifiScan> ScanWifi(string key, CancellationToken token, Action<string>? stage = null) =>
        ReadResult<WifiScan>("wifi-scan", key, token, stage);

    private static async Task<T> ReadResult<T>(string action, string key, CancellationToken token, Action<string>? stage,
        params string[] args) where T : class
    {
        using var process = Start(action, key, ["--watch", .. args]);
        var watch = new Progress(process, stage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        watch.Limit(deadline, IsBattery(key), TimeSpan.FromSeconds(105));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidDataException(watch.Message(await watch.Error()));
            var result = JsonSerializer.Deserialize<T>(await output, Defaults)
                ?? throw new InvalidDataException(Ui.T("取得結果を読み込めませんでした"));
            if (result is RecordingCalendar { Unavailable.Length: > 0 })
            {
                await watch.Error(); // Waits until every reported step has arrived. The reason is among them.
                watch.Log.Write(key, action, "unavailable");
            }
            return result;
        }
        catch (Exception e) { watch.Failed(key, action, e, token); throw; }
        finally { await CloseAsync(process); }
    }

    internal static async Task<Clip[]> SearchDay(string key, DateOnly day, CancellationToken token, Action<string>? stage = null)
    {
        string date = DayKey(day);
        using var process = Start("history", key, "--watch", "--date", date);
        var watch = new Progress(process, stage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        watch.Limit(deadline, IsBattery(key), TimeSpan.FromSeconds(75));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidDataException(watch.Message(await watch.Error()));
            var index = Load<RecordingIndex>(Path.Combine(Root, "output", key), $"recordings-{date}.json");
            return index?.Clips ?? throw new InvalidDataException(Ui.T("検索結果を読み込めませんでした"));
        }
        catch (Exception e) { watch.Failed(key, "history " + date, e, token); throw; }
        finally { await CloseAsync(process); }
    }

    /// <summary>The recordings of a past day, if they were fetched today. A list is good for one day, because a full SD card
    /// loses its oldest recordings.</summary>
    internal static Clip[]? FetchedDay(string key, DateOnly day, DateOnly today)
    {
        string folder = Path.Combine(Root, "output", key), file = $"recordings-{DayKey(day)}.json";
        if (DateOnly.FromDateTime(File.GetLastWriteTime(Path.Combine(folder, file))) != today) return null;
        // A search just before midnight can have written the list of a day that had not ended. A list of an earlier version,
        // with a time zone, can lack recordings if the camera's is another one.
        return Load<RecordingIndex>(folder, file) is { End.Kind: DateTimeKind.Unspecified } index
            && index.End.TimeOfDay >= new TimeSpan(23, 59, 59) ? index.Clips : null;
    }

    /// <summary>With --watch, and always for view, camera.py logs out of the camera and ends when its standard input is closed.
    /// If the camera does not answer, it may need 3 seconds to stop a live stream and 6 to log out.</summary>
    private static async Task CloseAsync(Process process)
    {
        if (process.HasExited) return;
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    /// <summary>stillOnly updates only the snapshot. Otherwise the snapshot, recordings and details are all updated.</summary>
    internal static async Task<string?> Refresh(string key, CancellationToken token, Action<string>? stage = null, bool stillOnly = false)
    {
        string action = stillOnly ? "snapshot" : "refresh";
        using var process = Start(action, key, "--watch");
        var watch = new Progress(process, stage);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        watch.Limit(deadline, IsBattery(key), TimeSpan.FromMinutes(3));
        try
        {
            var text = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode == 0) return null;
            string code = await watch.Error(); // Also waits until every reported step has arrived.
            if (string.IsNullOrWhiteSpace(text))
            {
                watch.Log.Write(key, action, code);
                return watch.Message(code);
            }
            using var doc = JsonDocument.Parse(text);
            var data = doc.RootElement.GetProperty(key);
            if (data.TryGetProperty("error", out var error))
            {
                watch.Log.Write(key, action, error.GetString() ?? "");
                return watch.Message(error.GetString() ?? "");
            }
            var errors = data.GetProperty("errors");
            watch.Log.Write(key, action, [.. errors.EnumerateObject().Select(part => $"{part.Name}={part.Value}")]);
            if (errors.TryGetProperty("snapshot", out _) && errors.TryGetProperty("recordings", out _)) return Ui.T("静止画と録画一覧を更新できません");
            if (errors.TryGetProperty("snapshot", out _)) return Ui.T("静止画を更新できません");
            if (errors.TryGetProperty("recordings", out _)) return Ui.T("録画一覧を更新できません");
            return Ui.T("一部の機器情報を取得できません");
        }
        catch (Exception e) { watch.Failed(key, action, e, token); throw; }
        finally { await CloseAsync(process); }
    }

    // Keep both in step with picture_size in camera.py.
    internal static (int Width, int Height) FrameSize(bool battery) => battery ? (896, 512) : (640, 360);
    internal static readonly (int Width, int Height) LargeSize = (2560, 1440);

    internal static async Task<string?> Play(CameraInfo camera, Action<byte[]> onFrame, LiveSound sound, CancellationToken token,
        Action<string>? stage = null)
    {
        await using var pipe = LiveSound.OpenPipe(out string pipeName);
        using var process = Start("view", camera.Key, "--sound", pipeName);
        var watch = new Progress(process, stage);
        var (width, height) = FrameSize(camera.Battery);
        var frame = new byte[width * height * 3];
        var gap = TimeSpan.FromSeconds(camera.Battery ? 35 : 20);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        watch.Limit(deadline, camera.Battery, gap);
        bool shown = false;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(token);
        var playing = Task.Run(() => sound.Play(pipe, watch.NoSpeaker, ended.Token));
        try
        {
            while (!token.IsCancellationRequested)
            {
                await process.StandardOutput.BaseStream.ReadExactlyAsync(frame, deadline.Token).ConfigureAwait(false);
                deadline.CancelAfter(gap);
                if (!shown) watch.Log.Step("picture");
                shown = true;
                // Wait until the UI has copied this frame before reusing its buffer.
                if (!token.IsCancellationRequested) onFrame(frame);
            }
        }
        catch (EndOfStreamException e)
        {
            string code = await watch.Error();
            watch.Failed(camera.Key, "live", e, token);
            return watch.Message(code);
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            watch.Failed(camera.Key, "live", e, token);
            return Ui.T("ライブ映像の応答がありません");
        }
        finally
        {
            ended.Cancel();
            await Task.WhenAny(playing, Task.Delay(TimeSpan.FromSeconds(2))); // An audio driver that hangs must not keep the app open.
            await CloseAsync(process);
            if (watch.NoSound is string problem) watch.Log.Write(camera.Key, "sound", problem);
        }
        return null;
    }

    /// <summary>Receives a wired camera's high-quality live view for the large window. It ends with an exception: the stream
    /// ended, no picture came in time, or token was cancelled. It always reads on, because camera.py gives up when the
    /// viewer falls behind. arrived is called on the reading thread for each picture in pictures.Reading.</summary>
    internal static async Task PlayLarge(CameraInfo camera, NewestPicture pictures, Action arrived, CancellationToken token)
    {
        using var process = Start("view", camera.Key, "--profile", "main");
        var watch = new Progress(process, null);
        bool shown = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            while (true)
            {
                await process.StandardOutput.BaseStream.ReadExactlyAsync(pictures.Reading, deadline.Token).ConfigureAwait(false);
                // A little longer than camera.py waits for the camera, so camera.py ends first.
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                if (!shown) watch.Log.Step("picture");
                shown = true;
                arrived();
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            if (e is EndOfStreamException) await watch.Error();
            watch.Failed(camera.Key, "live main", e, token);
            throw;
        }
        finally { await CloseAsync(process); }
    }
}
