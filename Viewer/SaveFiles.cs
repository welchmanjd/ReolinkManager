// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Microsoft.Win32;

namespace ReolinkManager;

internal enum SaveState { Waiting, Saved, Existing, Failed }

/// <summary>One recording to save. Twin: an earlier recording in the same list already uses this name.</summary>
internal sealed class SaveItem(Clip clip, string name, bool twin)
{
    internal Clip Clip => clip;
    internal string Name => name;
    internal bool Twin => twin;
    internal SaveState State { get; set; }
    internal string Reason { get; set; } = "";
}

/// <summary>Where recordings are saved on this PC, and under which names.</summary>
internal static class SaveFiles
{
    private static readonly string Local = Path.Combine(CameraService.Root, ".local");
    private const string SettingsFile = "viewer.json";
    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private sealed record Settings(string? SaveFolder);
    private static string? _folder;

    /// <summary>Ends when no image is on its way to the folder any more. The app waits for it before it closes,
    /// also for an image from a player window that is closed already.</summary>
    internal static Task ImagesPlaced { get; private set; } = Task.CompletedTask;

    internal static void Track(Task image) =>
        ImagesPlaced = Task.WhenAll(ImagesPlaced, image.ContinueWith(_ => { }, TaskScheduler.Default));

    /// <summary>The folder chosen earlier. Without one, or if it is gone, the user chooses. Null: nothing was chosen.</summary>
    internal static string? CurrentFolder(Window owner)
    {
        _folder ??= CameraService.Load<Settings>(Local, SettingsFile)?.SaveFolder;
        if (string.IsNullOrWhiteSpace(_folder)) return ChooseFolder(owner, Ui.T("保存先のフォルダを選んでください"));
        return Directory.Exists(_folder) ? _folder
            : ChooseFolder(owner, Ui.T("前の保存先が見つかりません。保存先のフォルダを選んでください"));
    }

    internal static string? ChooseFolder(Window owner, string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title,
            InitialDirectory = Directory.Exists(_folder) ? _folder : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)
        };
        if (dialog.ShowDialog(owner) != true) return null;
        _folder = dialog.FolderName;
        try
        {
            Directory.CreateDirectory(Local);
            File.WriteAllText(Path.Combine(Local, SettingsFile), JsonSerializer.Serialize(new Settings(_folder), Readable));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // It still applies until the app closes.
        return _folder;
    }

    /// <summary>Names the recordings to save, oldest first. The whole list is compared before looking into the folder.
    /// Otherwise the second of two recordings with the same name would look saved.</summary>
    internal static SaveItem[] Plan(Clip[] chosen, Clip[] listed, IEnumerable<string> labels)
    {
        var all = labels.ToArray();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var wanted = new HashSet<Clip>(chosen, ReferenceEqualityComparer.Instance);
        return [.. listed.OrderBy(c => c.Start).ThenBy(c => c.Key, StringComparer.Ordinal).ThenBy(c => c.File, StringComparer.Ordinal)
            .Select(clip =>
            {
                string name = Stem(clip, clip.Start, all) + ".mp4";
                return new SaveItem(clip, name, twin: !used.Add(name));
            }).Where(item => wanted.Contains(item.Clip))];
    }

    /// <summary>The file name without its ending: a time in the recording and the camera's label.
    /// Cameras that share a label also get their key.</summary>
    internal static string Stem(Clip clip, DateTime at, IEnumerable<string> labels)
    {
        string label = FileLabel(clip.Location);
        if (labels.Count(other => string.Equals(FileLabel(other), label, StringComparison.OrdinalIgnoreCase)) > 1) label += "_" + clip.Key;
        return FormattableString.Invariant($"{at:yyyy-MM-dd_HH-mm-ss}_{label}");
    }

    /// <summary>Moves an image into the folder under the first free name, because one second of video holds many frames.
    /// The image is gone from its old place afterwards in any case.</summary>
    internal static void PlaceImage(string file, string folder, string stem)
    {
        string target = Path.Combine(folder, stem + ".png");
        for (int number = 2; File.Exists(target); number++) target = Path.Combine(folder, $"{stem}_{number}.png");
        if (!Place(file, target, CancellationToken.None)) throw new IOException();
    }

    private static string FileLabel(string label) => string.Join("_", label.Split(Path.GetInvalidFileNameChars())).Trim();

    /// <summary>Moves a finished file into the folder. It gets its final name last, so a file with that name is complete.
    /// Never overwrites. False: a file with that name is already there. After a stop nothing new gets its final name.
    /// The fetched file is gone afterwards in any case.</summary>
    internal static bool Place(string file, string target, CancellationToken token)
    {
        string part = $"{target}.{Guid.NewGuid().ToString("N")[..8]}.part";
        try
        {
            token.ThrowIfCancellationRequested();
            File.Move(file, part); // To another drive this copies, which can take a while.
            token.ThrowIfCancellationRequested();
            try { File.Move(part, target); }
            catch (IOException) when (File.Exists(target)) { return false; }
            return true;
        }
        finally
        {
            foreach (var left in new[] { part, file })
            {
                try { File.Delete(left); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    internal static string FolderProblem(Exception e) => (e.HResult & 0xFFFF) is 0x27 or 0x70 // disk full
        ? Ui.T("保存先の空き容量が足りません") : Ui.T("保存先に書き込めません");

    /// <summary>Notes a failure for later. Only a plain error name is written, never a text that could hold an address.</summary>
    internal static void Log(Clip clip, string stage, string code)
    {
        if (!Regex.IsMatch(code, @"\A[A-Za-z_]{1,40}\z")) code = "other";
        try
        {
            File.AppendAllText(Path.Combine(Local, "save-errors.log"), string.Create(CultureInfo.InvariantCulture,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{clip.Key}\t{clip.Start:yyyy-MM-dd HH:mm:ss}\t{stage}\t{code}{Environment.NewLine}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
