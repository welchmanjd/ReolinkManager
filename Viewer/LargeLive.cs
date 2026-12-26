// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ReolinkManager;

/// <summary>Hands pictures from the reader to the screen, so that neither waits for the other. Three buffers take turns:
/// one is being read, one is the newest complete picture, and one is being drawn. Pictures in between are dropped.</summary>
internal sealed class NewestPicture(int size)
{
    private readonly Lock _swap = new();
    private byte[] _reading = new byte[size], _newest = new byte[size], _drawing = new byte[size];
    private long _arrived; // The Stopwatch time of the picture in _newest.
    private bool _waiting;
    internal byte[] Reading => _reading;

    /// <summary>The picture in Reading is complete. True if no earlier one waits, so that a drawing has to be requested.</summary>
    internal bool Publish(long arrived)
    {
        lock (_swap)
        {
            (_reading, _newest) = (_newest, _reading);
            _arrived = arrived;
            return !_waiting && (_waiting = true);
        }
    }

    /// <summary>The newest picture and when it arrived. The picture stays unchanged until the next Take.</summary>
    internal byte[]? Take(out long arrived)
    {
        lock (_swap)
        {
            arrived = _arrived;
            if (!_waiting) return null;
            _waiting = false;
            (_newest, _drawing) = (_drawing, _newest);
            return _drawing;
        }
    }
}

/// <summary>The high-quality picture of one large live window. It is a second connection to a wired camera, next to the
/// standard one of the card. Whenever it has nothing new to show, the window shows the card's picture instead.
/// Everything except Arrived runs on the thread of the window.</summary>
internal sealed class LargeLive
{
    // The clock on the picture follows the card's live view. So a high-quality picture that stands still would look live.
    internal static TimeSpan Stale { get; set; } = TimeSpan.FromSeconds(2);
    internal static TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(10);
    // After this long without such a gap, earlier failures no longer count.
    internal static TimeSpan Steady { get; set; } = TimeSpan.FromSeconds(60);
    internal const int MostFailures = 3;

    private readonly CameraInfo _camera;
    private readonly Action<ImageSource?, bool> _show;
    private readonly CancellationTokenSource _stop;
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly NewestPicture _pictures;
    private readonly WriteableBitmap _video;
    private readonly Int32Rect _area;
    private long _arrived, _steadySince; // Stopwatch times. Zero: no picture on this connection yet.
    private bool _shown;

    internal int Failures { get; private set; }
    internal int Received { get; private set; }
    internal int Drawn { get; private set; }
    /// <summary>Ends after the last connection has logged out. Never fails.</summary>
    internal Task Finished { get; }

    /// <summary>previous is the earlier large view of the same camera. show gets the picture, or null for the card's own
    /// picture, and then whether that is because the high quality failed.</summary>
    internal LargeLive(CameraInfo camera, Task previous, Action<ImageSource?, bool> show, CancellationToken closing)
    {
        var (width, height) = CameraService.LargeSize;
        _camera = camera;
        _show = show;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(closing);
        _pictures = new NewestPicture(width * height * 3);
        _video = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr24, null);
        _area = new Int32Rect(0, 0, width, height);
        _watch.Tick += (_, _) => { if (_shown && !Fresh(Volatile.Read(ref _arrived))) ShowStandard(); };
        Finished = Run(previous);
    }

    internal void Stop()
    {
        _watch.Stop();
        if (!Finished.IsCompleted) _stop.Cancel();
    }

    private static bool Fresh(long arrived) => arrived != 0 && Stopwatch.GetElapsedTime(arrived) < Stale;

    private async Task Run(Task previous)
    {
        var token = _stop.Token;
        try
        {
            // A camera sends its high quality to few viewers at a time, so the earlier connection has to be gone.
            await previous;
            _watch.Start();
            while (!token.IsCancellationRequested)
            {
                try { await CameraService.PlayLarge(_camera, _pictures, Arrived, token); }
                catch (Exception) { } // Why it ended makes no difference here. The card reports what is wrong with the camera.
                if (token.IsCancellationRequested) break;
                Volatile.Write(ref _arrived, 0); // A drawing that is still requested must not bring the old picture back.
                ShowStandard();
                if (++Failures >= MostFailures) break;
                await Task.Delay(RetryAfter, token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _watch.Stop();
            _stop.Dispose();
        }
    }

    /// <summary>A picture is complete. Runs on the thread that reads, so a busy screen does not look like a gap.</summary>
    private void Arrived()
    {
        long now = Stopwatch.GetTimestamp(), last = _arrived;
        Volatile.Write(ref _arrived, now);
        if (last == 0 || Stopwatch.GetElapsedTime(last, now) >= Stale) _steadySince = now;
        else if (Stopwatch.GetElapsedTime(_steadySince, now) >= Steady) Failures = 0;
        ++Received;
        if (_pictures.Publish(now)) _watch.Dispatcher.BeginInvoke(DispatcherPriority.Render, Draw);
    }

    private void Draw()
    {
        // Take the picture in any case. Otherwise no further drawing would be requested. Its own time counts: after a gap,
        // this can still be the last picture from before it, while a newer one is arriving.
        if (_pictures.Take(out long arrived) is not { } picture || _stop.IsCancellationRequested
            || Volatile.Read(ref _arrived) == 0 || !Fresh(arrived)) return;
        _video.WritePixels(_area, picture, _area.Width * 3, 0);
        ++Drawn;
        if (_shown) return;
        _shown = true;
        _show(_video, false);
    }

    private void ShowStandard()
    {
        _shown = false;
        _show(null, true);
    }
}
