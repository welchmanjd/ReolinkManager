// SPDX-License-Identifier: MIT
// Copyright (c) 2026 welchmanjd. Source: https://github.com/welchmanjd/ReolinkManager
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace ReolinkManager;

/// <summary>The sound of one camera's live view. camera.py sends it with the card's picture, so it needs no further
/// connection. It is played only while the large window is open. A problem with the sound never disturbs the picture.</summary>
internal sealed class LiveSound
{
    private const int Piece = Speaker.Rate * 2 * 64 / 1000; // bytes of 64 ms, as the cameras send them
    private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(3);
    private volatile TaskCompletionSource? _window; // Only while the large window is open. Completed when it closes.

    internal void WindowOpened() => _window = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Stops what is being played, on another thread, even if no more sound arrives.</summary>
    internal void WindowClosed()
    {
        var closed = _window;
        _window = null; // First, or a new speaker could be opened for the closed window.
        closed?.TrySetResult();
    }

    /// <summary>A new pipe for camera.py. Only programs of this Windows user can write to it.</summary>
    internal static NamedPipeServerStream OpenPipe(out string name)
    {
        name = "ReolinkManager-" + Guid.NewGuid().ToString("N");
        return new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    /// <summary>Reads until the sound ends or token is cancelled. It also reads what is not played, so that camera.py does
    /// not have to wait. Never fails; noSpeaker tells that the PC could not play it. The speaker belongs to this call alone:
    /// if an audio driver hangs, the live view can start again while this call is still closing its own.</summary>
    internal async Task Play(NamedPipeServerStream pipe, Action noSpeaker, CancellationToken token)
    {
        var piece = new byte[Piece];
        Speaker? speaker = null;
        TaskCompletionSource? window = null; // The window that speaker plays for.
        long failed = 0; // The Stopwatch time when the speaker could not be used. Zero: not since the last success.
        void Silence()
        {
            speaker?.Dispose();
            speaker = null;
            failed = 0;
        }
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            while (true)
            {
                var reading = pipe.ReadExactlyAsync(piece, token).AsTask();
                // The next sound can take long, or never come. Closing the window must not wait for it.
                if (speaker != null && await Task.WhenAny(reading, window!.Task).ConfigureAwait(false) != reading) Silence();
                await reading.ConfigureAwait(false);
                var open = _window;
                if (open != window)
                {
                    Silence();
                    window = open;
                }
                // The PC can have no speaker, or lose it. Then try again now and then.
                if (window == null || failed != 0 && Stopwatch.GetElapsedTime(failed) < RetryAfter) continue;
                speaker ??= new Speaker();
                if (speaker.Add(piece)) continue;
                Silence();
                failed = Stopwatch.GetTimestamp();
                noSpeaker();
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { Silence(); }
    }
}

/// <summary>Plays 16-bit mono sound that arrives unevenly. It starts with a little in store, because the cameras were seen
/// to be up to 0.3 seconds early or late. Every instance has its own output, and Windows mixes them. For one thread at a time.</summary>
internal sealed class Speaker : IDisposable
{
    internal const int Rate = 16000; // Keep in step with SOUND_RATE in camera.py.
    private const int Store = 300, Most = 700; // ms
    private static readonly TimeSpan Stuck = TimeSpan.FromSeconds(3);
    private static readonly int HeaderSize = Marshal.SizeOf<Header>();
    private readonly nint _device;
    private readonly bool _open;
    private readonly Queue<nint> _waiting = new();
    private bool _playing;
    private int _stored; // bytes
    private long _advanced; // The Stopwatch time when a piece was last finished, or the start.
    internal int StoredMs => _stored / (Rate * 2 / 1000);
    internal int Interruptions { get; private set; }
    internal int LeftOut { get; private set; }

    internal Speaker()
    {
        var format = new Format { Tag = 1, Channels = 1, Rate = Rate, BytesPerSecond = Rate * 2, Align = 2, Bits = 16 };
        _open = waveOutOpen(out _device, DefaultDevice, format, 0, 0, 0) == 0;
        if (_open) waveOutPause(_device);
    }

    /// <summary>False if the output cannot be used. Then dispose this one.</summary>
    internal bool Add(byte[] pcm)
    {
        if (!_open) return false;
        while (_waiting.TryPeek(out var first) && Marshal.PtrToStructure<Header>(first) is var played && (played.Flags & Done) != 0)
        {
            _stored -= played.Length;
            Free(_waiting.Dequeue());
            _advanced = Stopwatch.GetTimestamp();
        }
        if (_playing && _stored == 0)
        {
            // Nothing is left. Collect again before it goes on, or it would be interrupted again and again.
            _playing = false;
            ++Interruptions;
            if (waveOutPause(_device) != 0) return false;
        }
        if (_playing && Stopwatch.GetElapsedTime(_advanced) > Stuck) return false;
        if (StoredMs >= Most)
        {
            ++LeftOut; // The clock of the camera runs a little faster, or many pieces came at once. Do not fall behind.
            return true;
        }
        // Windows reads the header and the sound behind it until the piece has been played, so they must not move.
        nint header = Marshal.AllocHGlobal(HeaderSize + pcm.Length);
        Marshal.StructureToPtr(new Header { Data = header + HeaderSize, Length = pcm.Length }, header, false);
        Marshal.Copy(pcm, 0, header + HeaderSize, pcm.Length);
        if (waveOutPrepareHeader(_device, header, HeaderSize) != 0 || waveOutWrite(_device, header, HeaderSize) != 0)
        {
            Free(header);
            return false;
        }
        _waiting.Enqueue(header);
        _stored += pcm.Length;
        if (_playing || StoredMs < Store) return true;
        _playing = true;
        _advanced = Stopwatch.GetTimestamp();
        return waveOutRestart(_device) == 0;
    }

    private void Free(nint header)
    {
        // An error means that Windows may still read it. Then it is safer to leave the memory alone.
        if (waveOutUnprepareHeader(_device, header, HeaderSize) == 0) Marshal.FreeHGlobal(header);
    }

    public void Dispose()
    {
        if (!_open) return;
        waveOutReset(_device); // Stops at once and gives every piece back.
        while (_waiting.TryDequeue(out var header)) Free(header);
        waveOutClose(_device);
    }

    private const uint DefaultDevice = uint.MaxValue;
    private const int Done = 1;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Format
    {
        public short Tag, Channels;
        public int Rate, BytesPerSecond;
        public short Align, Bits, Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public nint Data;
        public int Length, Recorded;
        public nint User;
        public int Flags, Loops;
        public nint Next, Reserved;
    }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out nint device, uint id, in Format format, nint callback, nint instance, int flags);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(nint device, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(nint device, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(nint device, nint header, int size);
    [DllImport("winmm.dll")] private static extern int waveOutPause(nint device);
    [DllImport("winmm.dll")] private static extern int waveOutRestart(nint device);
    [DllImport("winmm.dll")] private static extern int waveOutReset(nint device);
    [DllImport("winmm.dll")] private static extern int waveOutClose(nint device);
}
