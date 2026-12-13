using System.Diagnostics;
using System.IO;
using System.Windows;
using KinahLedger.Packets;
using KinahLedger.Parser;
using KinahLedger.Session;

namespace KinahLedger.Ui;

public static partial class WpfApp
{
    /// <summary>
    /// parser-latency &lt;capture.pcapng&gt;... [--mode boss|run|fight] [--minutes N]: the Parser's capture-to-screen time over
    /// recordings played back at their own speed. Each recording's server stream goes through this build's decoder on a
    /// thread of its own, as the packet reader runs live: as fast as it can until its first fight event (so the decoder is
    /// in step), then at the recording's pace, each piece stamped with the moment it is fed (its "capture"). The events go
    /// to a Parser exactly as live (BossSink's path, the kill events' own); the window shows the Parser page and the overlay
    /// over it, and redraws as it does live. Prints how many events came and the median, 95th percentile and worst of
    /// capture to screen. Needs a decoder of interface version 4 or later beside the exe. <paramref name="from"/>: the local
    /// time of day (the capture's own day) the recording's pace starts at; before it, it goes through as fast as it can (a
    /// slow stretch an hour into a recording is reached at once). <paramref name="tab"/>: the Parser page's tab to time.
    /// </summary>
    /// <summary>The CPU the calling thread (the window's) has used, in seconds.</summary>
    static double WindowThreadCpu() => UiThreadMs() / 1000;

    public static int ParserLatencyReplay(Settings settings, List<string> files, string mode, double minutes, int port, TimeSpan? from = null, string? tab = null)
    {
        if (NativeDecoder.Version < 4) { Console.WriteLine($"this build's decoder reads no fights for the Parser (interface version {NativeDecoder.Version}); put a version 4 klnet.dll beside the exe"); return 1; }
        Ensure();
        var parser = new BossParser();
        var kept = new List<Encounter>();
        parser.Ended = kept.Add;
        parser.SetMode(BossParser.ModeOf(mode), DateTime.UtcNow);
        var w = new MainWindow(settings, watch: false) { WindowStartupLocation = WindowStartupLocation.Manual, Left = -12000, Top = -12000, ShowActivated = false };
        w.Show();
        w.ShowParserReplay(parser, BossParser.ModeOf(mode));
        if (tab != null) w.ParserTabForTest = tab;
        // the Kinah overlay as live, off every screen: the meter in it is drawn and timed (still: no anchoring)
        var hud = new HudWindow(null, HudLooks.Strip, still: true) { Left = -12000, Top = -12000, ShowActivated = false };
        hud.Update(new Dictionary<string, string> { ["feedText"] = "Spiritstone", ["feedValue"] = "+7.5K", ["feedRate"] = "1.27M", ["feedUnit"] = "an hour" });
        hud.Show();
        w.AttachHudForTest(hud);
        MainWindow.ParserLatencyStats.Clear(); MainWindow.MeterDrawStats.Clear();
        MainWindow.PageProfile = Environment.GetEnvironmentVariable("KL_PAGE_PROFILE") == "1";
        // the frames drawn while the meter moves: the gap from one to the next (a frame over ~17 ms late is a dropped one)
        var frameGaps = new ParserLatency();
        TimeSpan lastFrame = TimeSpan.Zero;
        int frames = 0;
        EventHandler onFrame = (_, ev) =>
        {
            var at = ((System.Windows.Media.RenderingEventArgs)ev).RenderingTime;
            if (at == lastFrame) return;
            double gap = (at - lastFrame).TotalMilliseconds;
            if (lastFrame != TimeSpan.Zero && gap < 250) frameGaps.Add(gap);
            lastFrame = at; frames++;
        };
        System.Windows.Media.CompositionTarget.Rendering += onFrame;
        var frameClock = Stopwatch.StartNew();
        int bossEvents = 0, killEvents = 0, gaps = 0;
        double fedSeconds = 0;
        bool done = false;
        var feeder = new Thread(() =>
        {
            try
            {
                // --synthetic: a heavy boss pull at real time (8 members hitting every 0.1 s, the boss's HP after each fall), as the decoder sends a pull
                if (files.Count == 1 && files[0] == "synthetic")
                {
                    var t = DateTime.UtcNow;
                    parser.Take(new InstanceEntered(t, ContentKind.Transcendence, "Shattered Arkanis [Stage 3]", 1));
                    parser.Take(new GroupChanged(t, new[] { "Gladiator", "Cleric", "Templar", "Sorcerer", "Ranger", "Assassin", "Chanter", "Spiritmaster" }
                        .Select((c, i) => new GroupMember(i + 1, "Member" + (i + 1), c, 4_500 + i * 37, 5_600 + i * 5, i == 0)).ToList()));
                    parser.Take(new BossEngaged(DateTime.UtcNow, "Ruthilis of Pain", 99));
                    long hp = 400_000_000; var rnd = new Random(3); var sw2 = Stopwatch.StartNew();
                    double span = (minutes > 0 ? minutes : 2) * 60_000;
                    for (int k = 0; sw2.Elapsed.TotalMilliseconds < span; k++)
                    {
                        while (sw2.Elapsed.TotalMilliseconds < k * 100.0) Thread.Sleep(1);
                        var now = DateTime.UtcNow;
                        for (int m = 1; m <= 8; m++)
                        {
                            long a2 = rnd.Next(9_000, 15_000);
                            // now and then a big hit (about one a second across the group), and its hit in the stream, as the decoder sends it
                            if (rnd.Next(80) == 0) a2 *= 5;
                            hp -= a2; bossEvents++; parser.Take(new DamageDealt(now, m, 99, a2));
                            parser.Take(new HitDealt(now, m, m, 99, a2, 1000 + m, k, 0, false, false, rnd.Next(4) == 0 ? 3 : 1, 0, 0, 0));
                        }
                        bossEvents++; parser.Take(new BossHealth(now, 99, Math.Max(1, hp), 400_000_000));
                        fedSeconds = sw2.Elapsed.TotalSeconds;
                    }
                    return;
                }
                foreach (var file in files)
                {
                    var segs = new List<(DateTime At, TcpSegment S)>();
                    foreach (var (at, frame, link) in Pcapng.Read(file))
                        if (NpcapSource.IpOf(frame, link) is { } ip && TcpSegment.Parse(ip) is { } s && s.SrcPort == port) segs.Add((at, s));
                    foreach (var conn in segs.GroupBy(x => (x.S.Src.ToString(), x.S.DstPort)).OrderBy(g => g.First().At))
                    {
                        using var dec = NativeDecoder.TryOpen()!;
                        bool live = false; DateTime start = default; var sw = new Stopwatch();
                        DateTime? paceAt = from is { } fr && conn.FirstOrDefault().At is var a0 && a0 != default ? a0.ToLocalTime().Date.Add(fr).ToUniversalTime() : null;
                        var st = new TcpStream
                        {
                            OnData = (d, _) =>
                            {
                                var now = DateTime.UtcNow;
                                dec.Feed(d, now);
                                while (dec.Next() is not null) { }
                                while (dec.NextItem() is not null) { }
                                while (dec.NextFight() is { } f) { killEvents++; live = true; TrackerSession.RawFight(parser, f); }
                                while (dec.NextBossEvent() is { } b) { bossEvents++; live = true; parser.Take(b); }
                                while (dec.NextHit() is { } h) parser.Take(h);
                            },
                            OnGap = () => { gaps++; dec.Gap(); parser.Take(new FeedGap(DateTime.UtcNow)); },
                        };
                        foreach (var (at, s) in conn)
                        {
                            if (live && (paceAt == null || at >= paceAt))
                            {
                                if (!sw.IsRunning) { sw.Start(); start = at; }
                                double due = (at - start).TotalMilliseconds;
                                if (minutes > 0 && due > minutes * 60_000) break;
                                // the recording's own pace: sleep to within 2 ms of the piece's time, then wait out the rest
                                while (sw.Elapsed.TotalMilliseconds < due - 2) Thread.Sleep(1);
                                while (sw.Elapsed.TotalMilliseconds < due) Thread.SpinWait(50);
                                fedSeconds = sw.Elapsed.TotalSeconds;
                            }
                            st.Add(s.Seq, s.Payload, DateTime.UtcNow, s.Syn);
                        }
                        Console.WriteLine($"{Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file)))}: {st.Bytes:N0} bytes, played {sw.Elapsed.TotalSeconds:0} s at its own pace");
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine("replay: " + ex.Message); }
            finally { done = true; }
        }) { IsBackground = true, Name = "packet reading (replay)", Priority = ThreadPriority.BelowNormal };
        feeder.Start();
        double cpu0 = WindowThreadCpu(); var wall = Stopwatch.StartNew();
        // the window's own loop runs meanwhile; the session's pass part (the stale check, a fight's end) each second, as live
        var frame = new System.Windows.Threading.DispatcherFrame();
        var tick = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        int ticks = 0;
        tick.Tick += (_, _) => { parser.Tick(DateTime.UtcNow); if (++ticks % 10 == 0) Console.WriteLine($"  {ticks} s: {w.ParserPageStateForTest}"); if (done) { tick.Stop(); frame.Continue = false; } };
        tick.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        DoEvents();
        double cpu = WindowThreadCpu() - cpu0, wallS = wall.Elapsed.TotalSeconds;
        System.Windows.Media.CompositionTarget.Rendering -= onFrame;
        var (p50, p95, max, n) = MainWindow.ParserLatencyStats.Stats();
        Console.WriteLine($"events: {bossEvents:N0} boss events, {killEvents:N0} kill events, {gaps} gaps, over {fedSeconds:0} s at the recordings' pace; {BossParser.Name(parser.Mode)} kept {kept.Count} records");
        Console.WriteLine($"capture to screen (tab and overlay, {n:N0} redraws): median {p50:0} ms, 95th percentile {p95:0} ms, worst {max:0} ms (target under 100 ms)");
        Console.WriteLine($"the Parser said {MainWindow.ParserChangesSeen:N0} changes; the window drew {MainWindow.ParserDraws:N0} frames for them ({MainWindow.ParserDrawsShown:N0} on screen)");
        var (d50, d95, dmax, dn) = MainWindow.MeterDrawStats.Stats();
        var (g50, g95, gmax, gn) = frameGaps.Stats();
        Console.WriteLine($"meter draws ({dn:N0}, the window's own time): median {d50:0.0} ms, 95th percentile {d95:0.0} ms, worst {dmax:0.0} ms; frames: {frames / Math.Max(1, frameClock.Elapsed.TotalSeconds):0} a second, gap median {g50:0.0} ms, 95th percentile {g95:0.0} ms, worst {gmax:0} ms");
        Console.WriteLine($"window thread: {cpu:0.0} s of CPU over {wallS:0} s, {cpu / Math.Max(1, wallS):0.000} cores");
        if (MainWindow.PageProfile)
        {
            int b = Math.Max(1, MainWindow.PageBuilds); var p = MainWindow.PageMs;
            Console.WriteLine($"page builds {MainWindow.PageBuilds:N0}, a build: head {p[0] / b:0.0} ms, fight {p[1] / b:0.0} ms, list {p[2] / b:0.0} ms, layout {p[3] / b:0.0} ms; graphs drawn {ParserGraphs.Draws:N0}x ({ParserGraphs.DrawMs:0} ms), their data {ParserGraphs.DataMs:0} ms; the fight set in place {MainWindow.LiveSetInPlace:N0}x, its strip built {MainWindow.LiveStripBuilds:N0}x, its table built {ParserCommand.LiveGroup.Builds:N0}x and set {ParserCommand.LiveGroup.Updates:N0}x (its rows moved {ParserCommand.Reorders:N0}x)");
        }
        hud.Close();
        w.Close();
        return n > 0 && p95 < 100 ? 0 : 1;
    }
}
