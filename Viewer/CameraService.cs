using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReolinkManager;

internal record Clip(DateTimeOffset Start, DateTimeOffset End, long Seconds, long Bytes, string File)
{
    public string Location { get; set; } = "";
    public string Key { get; set; } = "";
    public DateOnly? RecordingDay { get; set; }
    public string Length => TimeSpan.FromSeconds(Seconds).ToString(@"hh\:mm\:ss");
    public string Size => $"{Bytes / 1_000_000d:0.0} MB";
}

internal record RecordingIndex(DateTimeOffset End, Clip[] Clips);
internal record Summary(int? Signal, Storage[]? Storage, int? Battery, string? Type);
internal record Storage(bool Mounted, long Capacity, long Free);
internal record CameraInfo(string Key, string Label, string Name, string Model, bool Battery);
internal record RecordingCalendar(Dictionary<string, DateOnly[]> Months, string[]? Unavailable);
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
    internal bool CanTryOtherQuality => code is "ClipUnavailable" or "NoDataError" or "UnexpectedDataError";
}

internal static class CameraService
{
    internal static readonly string Root = ResolveRoot();
    private static readonly JsonSerializerOptions Defaults = new() { PropertyNameCaseInsensitive = true };
    // Models tested with this program, and whether each one runs on a battery. Keep in step with camera.py.
    internal static readonly Dictionary<string, bool> SupportedModels = new() { ["RLC-810WA"] = false, ["Argus 3 Ultra"] = true };
    internal static readonly CameraInfo[] Cameras = LoadCameras();

    private static CameraInfo[] LoadCameras()
    {
        var cameras = new List<CameraInfo>();
        try
        {
            using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, ".local", "cameras.json")));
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
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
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
        var start = new ProcessStartInfo(Path.Combine(Root, ".venv", "Scripts", "python.exe"))
        {
            WorkingDirectory = Root,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false,
            ArgumentList = { "-I", Path.Combine(Root, "camera.py"), action, "--camera", key }
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException();
    }

    private static string FriendlyError(string message) => message switch
    {
        "authentication" => Ui.T("認証エラー。入力ファイルを確認してください"),
        "credentials_file" => Ui.T("認証ファイルが見つからないか形式が違います"),
        "camera_config" => Ui.T(".local/cameras.json のカメラ設定を確認してください"),
        "wrong_device" => Ui.T("機種またはカメラ名が一致しません"),
        "missing_uid" => Ui.T("電池式カメラのUIDファイルを確認してください"),
        "busy" => Ui.T("電池式カメラへの別の接続を終了してください"),
        "battery_unavailable" => Ui.T("電池式カメラから応答なし。Wi-Fiと受信許可を確認してください"),
        "connection" => Ui.T("カメラに接続できません"),
        "timeout" => Ui.T("応答がありません"),
        "ClipUnavailable" => Ui.T("録画を取得できません。一覧を更新するか、別の画質をお試しください。"),
        "ClipNotIndexed" => Ui.T("録画一覧を更新してから、もう一度録画を選んでください。"),
        "FileNotFoundError" => Ui.T("FFmpegの配置を確認してください"),
        _ => Ui.T("取得できませんでした")
    };

    internal static async Task<string> Download(Clip clip, bool main, Action<int> progress, CancellationToken token)
    {
        string ticket = Guid.NewGuid().ToString("N");
        string path = Path.Combine(Root, ".local", "playback", ticket + ".mp4");
        string[] arguments = ["--watch", "--profile", main ? "main" : "sub",
            "--ticket", ticket, "--start", clip.Start.ToUnixTimeSeconds().ToString(),
            "--end", clip.End.ToUnixTimeSeconds().ToString()];
        if (clip.RecordingDay is DateOnly day) arguments = [.. arguments, "--date", DayKey(day)];
        using var process = Start("playback", clip.Key, arguments);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(215));
        try
        {
            var error = process.StandardError.ReadToEndAsync();
            using var registration = deadline.Token.Register(() => {
                try { process.StandardInput.Close(); } catch (IOException) { }
            });
            while (await process.StandardOutput.ReadLineAsync(deadline.Token) is string line)
                if (int.TryParse(line, out int pct)) progress(pct);
            await process.WaitForExitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(path))
            {
                var code = (await error).Trim();
                throw new PlaybackDownloadException(code, FriendlyError(code));
            }
            return path;
        }
        catch
        {
            await CloseAsync(process);
            File.Delete(path);
            throw;
        }
    }

    private static string DayKey(DateOnly day) => day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    internal static RecordingCalendar? CachedCalendar(string key) =>
        Load<RecordingCalendar>(Path.Combine(Root, "output", key), "recording-days.json");

    internal static Task<RecordingCalendar> SearchCalendar(string key, DateOnly start, CancellationToken token) =>
        ReadResult<RecordingCalendar>("calendar", key, token, "--date", DayKey(start));

    internal static Task<DeviceSettings> ReadSettings(string key, CancellationToken token) =>
        ReadResult<DeviceSettings>("settings", key, token);

    internal static Task<WifiScan> ScanWifi(string key, CancellationToken token) =>
        ReadResult<WifiScan>("wifi-scan", key, token);

    private static async Task<T> ReadResult<T>(string action, string key, CancellationToken token, params string[] args) where T : class
    {
        using var process = Start(action, key, args);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(105));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidDataException(FriendlyError((await error).Trim()));
            return JsonSerializer.Deserialize<T>(await output, Defaults)
                ?? throw new InvalidDataException(Ui.T("取得結果を読み込めませんでした"));
        }
        finally { await CloseAsync(process); }
    }

    internal static async Task<Clip[]> SearchDay(string key, DateOnly day, CancellationToken token)
    {
        string date = DayKey(day);
        using var process = Start("history", key, "--date", date);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        try
        {
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new InvalidDataException(FriendlyError((await error).Trim()));
            var index = Load<RecordingIndex>(Path.Combine(Root, "output", key), $"recordings-{date}.json");
            return index?.Clips ?? throw new InvalidDataException(Ui.T("検索結果を読み込めませんでした"));
        }
        finally { await CloseAsync(process); }
    }

    private static async Task CloseAsync(Process process)
    {
        if (process.HasExited) return;
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception e) when (e is TimeoutException or IOException or InvalidOperationException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }

    internal static async Task<string?> Refresh(string key, CancellationToken token)
    {
        using var process = Start("refresh", key);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var text = await process.StandardOutput.ReadToEndAsync(deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode == 0) return null;
            using var doc = JsonDocument.Parse(text);
            var data = doc.RootElement.GetProperty(key);
            if (data.TryGetProperty("error", out var error)) return FriendlyError(error.GetString() ?? "");
            var errors = data.GetProperty("errors");
            if (errors.TryGetProperty("snapshot", out _) && errors.TryGetProperty("recordings", out _)) return Ui.T("静止画と録画一覧を更新できません");
            if (errors.TryGetProperty("snapshot", out _)) return Ui.T("静止画を更新できません");
            if (errors.TryGetProperty("recordings", out _)) return Ui.T("録画一覧を更新できません");
            return Ui.T("一部の機器情報を取得できません");
        }
        finally { await CloseAsync(process); }
    }

    internal static (int Width, int Height) FrameSize(bool battery) => battery ? (896, 512) : (640, 360);

    internal static async Task<string?> Play(CameraInfo camera, Action<byte[]> onFrame, CancellationToken token)
    {
        using var process = Start("view", camera.Key);
        var (width, height) = FrameSize(camera.Battery);
        var frame = new byte[width * height * 3];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(camera.Battery ? 35 : 20));
                await process.StandardOutput.BaseStream.ReadExactlyAsync(frame, deadline.Token).ConfigureAwait(false);
                // Wait until the UI has copied this frame before reusing its buffer.
                if (!token.IsCancellationRequested) onFrame(frame);
            }
        }
        catch (EndOfStreamException)
        {
            var code = await process.StandardError.ReadToEndAsync(deadline.Token);
            return FriendlyError(code.Trim());
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return Ui.T("ライブ映像の応答がありません"); }
        finally { await CloseAsync(process); }
        return null;
    }
}
