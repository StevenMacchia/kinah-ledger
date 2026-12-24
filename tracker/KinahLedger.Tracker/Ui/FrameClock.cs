using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;

namespace KinahLedger.Ui;

/// <summary>
/// The one clock everything that moves is drawn by (2026-12-24, Macc: "so insanely fluid that u think its part of the game").
/// Every course (Ui/Motion.cs), rolling figure, ghost line and flame takes its step on the same screen frame, by the time that
/// frame is shown at rather than the time its code happens to run.
/// - The pace follows the screen. From 1.0.72 motion was held to 60 frames a second on any screen; 60 doesn't go into 144 or
///   165, so frames stayed up for two refreshes, then three, and every glide juddered. Now each refresh moves it, and when the
///   PC can't keep that up (<see cref="Watch"/>), every second one: always an even beat, never under 60 on a screen that has it.
/// - A frame that came late moves on by <see cref="LongestStepMs"/> at most: after a hitch a glide carries on from where it
///   was, where it used to jump ahead by all the time lost.
/// Off (no frame asked of WPF) while nothing moves. The window's thread only.
/// </summary>
internal static class FrameClock
{
    /// <summary>The most one frame moves a course on, in ms.</summary>
    public const double LongestStepMs = 50;

    /// <summary>One thing moving: its step (the ms since its last one; false: it is done) and the frames a second it asked for (0: the clock's own).</summary>
    public sealed class Ticker
    {
        internal required Func<double, bool> Step;
        internal int Fps;
        internal double Owed;
        internal bool Gone;
        /// <summary>No step after this one.</summary>
        public void Stop() => Gone = true;
    }

    static readonly List<Ticker> Live = new();
    static bool _running;
    static double _seen = -1, _owed;
    static int _skipped;

    /// <summary>Things moving now.</summary>
    internal static int Moving => Live.Count;

    /// <summary>Calls <paramref name="step"/> each frame until it says false (or its <see cref="Ticker.Stop"/>), from the next frame on.</summary>
    public static Ticker Add(Func<double, bool> step, int fps = 0)
    {
        var t = new Ticker { Step = step, Fps = fps };
        Live.Add(t);
        if (!_running)
        {
            _running = true; _seen = -1; _owed = 0; _skipped = 0;
            ReadScreen();
            CompositionTarget.Rendering += OnFrame;
        }
        return t;
    }

    static void OnFrame(object? sender, EventArgs e)
    {
        double at = ((RenderingEventArgs)e).RenderingTime.TotalMilliseconds;
        if (at == _seen) return;   // WPF can raise it twice for one frame
        double gap = _seen < 0 ? Period : Math.Max(0, at - _seen);
        bool first = _seen < 0;
        _seen = at;
        _owed += Math.Min(gap, LongestStepMs);
        if (!first) Watch(gap);
        if (++_skipped < Stride) return;
        _skipped = 0;
        double dt = Math.Min(_owed, LongestStepMs);
        _owed = 0;
        for (int i = 0, n = Live.Count; i < n; i++)   // one added by a step starts on the next frame
        {
            var t = Live[i];
            if (t.Gone) continue;
            t.Owed += dt;
            if (t.Fps > 0 && t.Owed < 1000.0 / t.Fps - Period / 2) continue;
            double owed = t.Owed; t.Owed = 0;
            // one that throws is dropped, the rest go on
            try { if (!t.Step(owed)) t.Gone = true; }
            catch (Exception ex) { t.Gone = true; CrashLog.Write("motion", ex); }
        }
        Live.RemoveAll(static t => t.Gone);
        if (Live.Count > 0) return;
        _running = false;
        CompositionTarget.Rendering -= OnFrame;
    }

    /* ---------------- the pace: every refresh, or every second one on a PC that can't keep up ---------------- */

    /// <summary>The screen's refresh, in ms (Windows's compositor says it), read again each time the clock starts.</summary>
    internal static double Period { get; private set; } = 1000.0 / 60;
    /// <summary>A step every this many refreshes.</summary>
    internal static int Stride { get; private set; } = 1;
    /// <summary>The most the pace gives way to: still 60 a second or about, so a 60 Hz screen always gets each refresh.</summary>
    internal static int MaxStride(double periodMs) => Math.Max(1, (int)(1000 / periodMs / 58));

    /// <summary>Frames looked at before the pace is judged, and how many of them late make it give way.</summary>
    const int WatchFrames = 90, LateFrames = 18;
    static int _watched, _late;
    static long _gaveWayAt;
    static double _tryAgainMs = 20_000;

    /// <summary>
    /// A frame came <paramref name="gap"/> ms after the last: over a fifth of the last <see cref="WatchFrames"/> late and the
    /// pace gives way by one; after a while with few late it tries the faster one again, waiting longer each time it had to give way.
    /// </summary>
    static void Watch(double gap)
    {
        _watched++;
        if (gap > Period * 1.6) _late++;
        if (_watched < WatchFrames) return;
        int late = _late;
        _watched = _late = 0;
        int max = MaxStride(Period);
        if (late >= LateFrames && Stride < max)
        {
            Stride++;
            if (_gaveWayAt != 0) _tryAgainMs = Math.Min(_tryAgainMs * 2, 600_000);
            _gaveWayAt = Stopwatch.GetTimestamp();
        }
        else if (Stride > 1 && late < LateFrames / 4 && Stopwatch.GetElapsedTime(_gaveWayAt).TotalMilliseconds > _tryAgainMs) Stride--;
    }

    static void ReadScreen()
    {
        double was = Period;
        try
        {
            var info = new TimingInfo { Size = (uint)Marshal.SizeOf<TimingInfo>() };
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, ref info) == 0 && info.RefreshPeriod > 0)
            {
                double ms = info.RefreshPeriod * 1000.0 / Stopwatch.Frequency;
                if (ms is > 1 and < 50) Period = ms;
            }
        }
        catch (Exception) { /* no compositor (a remote session): the last one known */ }
        Stride = Math.Min(Stride, MaxStride(Period));
        if (Math.Abs(was - Period) > 1) { _watched = _late = 0; }
    }

    /// <summary>The start of DWM_TIMING_INFO; the rest of it isn't read here.</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 292)]
    struct TimingInfo { public uint Size; public uint RateRefreshNum, RateRefreshDen; public ulong RefreshPeriod; }

    [DllImport("dwmapi.dll")] static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, ref TimingInfo info);
}
