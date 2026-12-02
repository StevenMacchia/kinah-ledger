using KinahLedger.Data;
using KinahLedger.Packets;

namespace KinahLedger.Session;

/// <summary>
/// parse-test's part for two lists that belong to one place (Steven, 2026-12-02: "THE LIST OF PEOPLE APPLYING SHOULD DISAPPEAR
/// AFTER YOU GO IN A DUNGEON AND START FRESH WHENEVER YOU MAKE A NEW ONE. THE PvP KILL LIST SHOULD NOT CARRY OVER EITHER -
/// LEAVING AND COMING BACK TO THE ZONE STARTS IT ANEW"), driven through the session's zone reads as the minimap gives them:
/// the PvP panel keeps its kills while the player stays (the Abyss's areas, a misread, a short walk out and back), and starts
/// empty after a real move (a loading screen, a minute elsewhere) and on the way back; the applicants are put away when the
/// place moves into a dungeon, not when it moves in the open world. Writes only to a scratch folder.
/// </summary>
public static class FreshListsTests
{
    const FightFlags Enemy = FightFlags.VictimPlayer | FightFlags.VictimEnemy;
    static FightEvent Hit(DateTime at, uint victim, string name, long dmg) => new(at, FightKind.Hit, Enemy, victim, 1, 12010000, dmg, 0, name, "");
    static FightEvent Mine(DateTime at, uint victim, string name) => new(at, FightKind.Kill, FightFlags.Mine | Enemy, victim, 1, 0, 0, 0, name, "");

    public static bool Run(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-62} -> {got,-40} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nFresh lists: the PvP kills belong to one visit, the applicants end at a dungeon's door (1.0.68):");
        var keepDir = CrashLog.DirOverride;
        var dir = TestTemp.Path("kl-fresh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = dir;
        try
        {
            var reader = new PacketReader();
            var s = new TrackerSession(null, settings, items, "Test") { Packets = reader };
            var t = DateTime.UtcNow.AddHours(-1);
            string Kills() => string.Join(",", s.Pvp.Last.Select(k => k.Name).Reverse());

            // in the Abyss: two kills
            s.ApplyZone("Abyss", t);
            s.Pvp.Take(Hit(t.AddSeconds(10), 901, "Aldo", 20_000)); s.Pvp.Take(Mine(t.AddSeconds(11), 901, "Aldo"));
            s.Pvp.Take(Hit(t.AddSeconds(20), 902, "Brin", 30_000)); s.Pvp.Take(Mine(t.AddSeconds(21), 902, "Brin"));
            Check("two kills in the Abyss", $"{Kills()} {s.Place}", "Aldo,Brin Abyss");

            // staying: flying between the Abyss's areas, a misread of another zone for 30 s and back: the list stays
            s.ApplyZone("Archipelago of Siel's Wings - Siel's Heart", t.AddSeconds(30));
            s.ApplyZone("Western Cantas Valley", t.AddSeconds(40));
            s.ApplyZone("Abyss", t.AddSeconds(70));
            s.Pvp.Take(Hit(t.AddSeconds(80), 903, "Cass", 9_000)); s.Pvp.Take(Mine(t.AddSeconds(81), 903, "Cass"));
            Check("...the Abyss's areas and a 30 s misread keep them, and count on", $"{Kills()} {s.Place}", "Aldo,Brin,Cass Abyss");

            // leaving: a loading screen into the world, the list is put away at once; back in, still empty, then counts anew
            s.LoadingSeen(t.AddSeconds(120)); s.ApplyZone("Western Cantas Valley", t.AddSeconds(124));
            Check("...out of the Abyss behind a loading screen: empty", $"{s.Pvp.Last.Count} {s.Pvp.Empty} {s.Place}", "0 True Western Cantas Valley");
            s.LoadingSeen(t.AddSeconds(300)); s.ApplyZone("Abyss", t.AddSeconds(304));
            Check("...back in the Abyss: it starts empty, nothing from before", $"{s.Pvp.Last.Count} {s.Pvp.LastDeath == null} {s.Place}", "0 True Abyss");
            s.Pvp.Take(Hit(t.AddSeconds(310), 904, "Doro", 12_000)); s.Pvp.Take(Mine(t.AddSeconds(311), 904, "Doro"));
            Check("...and the new visit's kill is its first", $"{Kills()} {s.Pvp.Last[0].Damage}", "Doro 12000");

            // a move with no loading screen holds a minute: kills from before its first read go, the minute's own stay
            s.ApplyZone("Western Cantas Valley", t.AddSeconds(400));
            s.Pvp.Take(Hit(t.AddSeconds(420), 905, "Eber", 15_000)); s.Pvp.Take(Mine(t.AddSeconds(421), 905, "Eber"));
            Check("...a walk out, held for its minute: the list waits", $"{Kills()} {s.Place}", "Doro,Eber Abyss");
            s.ApplyZone("Western Cantas Valley", t.AddSeconds(400 + TrackerSession.SteadySeconds + 1));
            Check("...the minute passed: the move counts from its first read", $"{Kills()} {s.Place}", "Eber Western Cantas Valley");

            // the applicants: an open-world move keeps them, the place moving into a dungeon puts them away
            PartyApplication A(double at, string key, string name) => new(t.AddSeconds(at), PartyApplication.Kind.Applied, key, name, "Cleric", 45, 2_651, 110_000, "Zikel", null, "7101");
            reader.ApplicantForTest(A(500, "21", "Halvric")); reader.ApplicantForTest(A(505, "22", "Iona"));
            s.LoadingSeen(t.AddSeconds(510)); s.ApplyZone("Eastern Cantas Valley", t.AddSeconds(514));
            int openWorld = reader.Applicants.Pending(t.AddSeconds(515)).Count;
            s.ApplyZone("Fire Corridor", t.AddSeconds(600));   // an expedition's area: an instance's edge, at once
            int inDungeon = reader.Applicants.Pending(t.AddSeconds(601)).Count;
            Check("applicants: kept on an open-world move, put away into a dungeon", $"{openWorld} {inDungeon} {s.Place}", "2 0 Fire Temple");

            // nothing from the last visit comes back with a new session (a restart): its panel starts empty
            var s2 = new TrackerSession(null, settings, items, "Test");
            Check("a new session's PvP panel and applicants start empty", $"{s2.Pvp.Empty} {new PacketReader().Applicants.Pending(t).Count}", "True 0");
        }
        finally
        {
            CrashLog.DirOverride = keepDir;
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        return ok;
    }
}
