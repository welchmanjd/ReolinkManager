// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace ReolinkManager;

/// <summary>Notes in .local/errors.log when an exchange with a camera failed and how far it got, to find the cause later.
/// Only plain names, numbers and times are written, never a text that could hold an address.</summary>
internal sealed class FailureLog
{
    internal static string Current => Path.Combine(CameraService.Root, ".local", "errors.log");
    internal static string Older => Path.Combine(CameraService.Root, ".local", "errors.old.log");
    private const int Largest = 256 * 1024; // bytes. Then a new file is started, and one older file is kept.
    private static readonly Lock Writing = new();
    private readonly List<string> _steps = [];
    private readonly long _started = Stopwatch.GetTimestamp();

    /// <summary>Remembers a step, with the seconds since the start. Of the same step in a row it keeps the first, but with
    /// progress the last.</summary>
    internal void Step(string name, int? progress = null)
    {
        lock (_steps)
        {
            if (_steps.Count > 0 && _steps[^1].StartsWith(name + " "))
            {
                if (progress == null) return;
                _steps.RemoveAt(_steps.Count - 1);
            }
            string text = progress is int percent ? $"{name} {percent}%" : name;
            _steps.Add(string.Create(CultureInfo.InvariantCulture, $"{text} {Stopwatch.GetElapsedTime(_started).TotalSeconds:0.0}s"));
        }
    }

    /// <summary>A step that camera.py reported: one word, or failed and the kinds of the errors.</summary>
    internal void Reported(string step) =>
        Step(step.StartsWith("failed ") ? "failed " + Plain(step["failed ".Length..]) : Plain(step));

    internal void Write(string key, string action, params string[] codes)
    {
        string steps;
        lock (_steps) steps = string.Join(", ", _steps);
        double seconds = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        string line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{key}\t{action}\t{string.Join(' ', codes.Select(Plain))}\t{seconds:0.0}s\t{steps}{Environment.NewLine}");
        try
        {
            lock (Writing)
            {
                if (File.Exists(Current) && new FileInfo(Current).Length > Largest) File.Move(Current, Older, overwrite: true);
                File.AppendAllText(Current, line);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Lets only names through, such as timeout, snapshot=timeout or ApiError:400&lt;TimeoutError. Of a longer text
    /// it keeps the first word if a colon follows, because Python's own errors begin with their name.</summary>
    internal static string Plain(string code)
    {
        if (Regex.IsMatch(code, @"\A[A-Za-z_]{1,40}([=<][A-Za-z_]{1,40}|:-?[0-9]{1,6}){0,8}\z")) return code;
        return Regex.Match(code, @"\A[A-Za-z_]{1,40}(?=: )") is { Success: true } name ? name.Value : "other";
    }
}
