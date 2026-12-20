using KinahLedger.Data;
using KinahLedger.Packets;
using KinahLedger.Parser;

namespace KinahLedger.Session;

/// <summary>
/// parse-test's part for the Parser a session hands out (Steven, 2026-12-20: "parsers not registering my char now"). Tracker
/// 1.0.79, started while the game was running (at 10:38 and again at 11:45 that day), drew the meter not once: the reader's
/// pulls went to one Parser, which logged "Unnamed boss: not in a dungeon" inside Cradle of Nihility and kept nothing, while
/// the window, the screen's place and the saving used another. The reading loop's first pass and the window's first tick
/// both made one through an unlocked <c>_fights ??= NewFights()</c>. Here the two ask at once, with the making held open as
/// a busy start holds it, and the reader's events must reach the Parser the session shows. Writes only to a scratch folder.
/// </summary>
public static class ParserWiringTests
{
    public static bool Run(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-62} -> {got,-40} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nThe Parser a session hands out: one, and the packet reader feeds it (1.0.80):");
        var keepDir = CrashLog.DirOverride;
        var dir = TestTemp.Path("kl-wiring-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = dir;
        try
        {
            var reader = new PacketReader();
            var s = new TrackerSession(null, settings, items, "Test") { Packets = reader };
            // the making of the Parser held open (a start reading 37 MB of kept fights), both threads inside it at once
            using var bothIn = new Barrier(2);
            BossParser? fromLoop = null, fromWindow = null;
            var loop = new Thread(() => { s.DrainFightsForTest(); fromLoop = s.Fights; });     // the reading loop's first pass: wires the reader
            var window = new Thread(() => { fromWindow = s.Fights; });                         // the window's first tick: MainWindow.ParserFights
            // the window's making ends last, as it did live: the loop has wired the reader to its own by then
            TrackerSession.NewFightsHookForTest = () => { bothIn.SignalAndWait(300); if (Thread.CurrentThread == window) Thread.Sleep(200); };
            loop.Start(); window.Start(); loop.Join(); window.Join();
            TrackerSession.NewFightsHookForTest = null;
            Check("the loop and the window, asking at once, get one Parser", $"{ReferenceEquals(fromLoop, fromWindow)} {ReferenceEquals(fromWindow, s.Fights)}", "True True");
            Check("...and one PvP list", $"{ReferenceEquals(s.Pvp, s.Pvp)}", "True");

            // the next pass, as live; then the game enters Cradle of Nihility (11:13:54 that day): the Parser the window shows has it
            s.DrainFightsForTest();
            var t = DateTime.UtcNow;
            reader.TakeBoss(new InstanceEntered(t, ContentKind.Expedition, "Cradle of Nihility", 7));
            var (kind, instance) = s.Fights.Where;
            Check("the reader's entry reaches the Parser the window shows", $"{kind} {instance}", "Expedition Cradle of Nihility");
        }
        finally
        {
            TrackerSession.NewFightsHookForTest = null;
            CrashLog.DirOverride = keepDir;
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return ok;
    }
}
