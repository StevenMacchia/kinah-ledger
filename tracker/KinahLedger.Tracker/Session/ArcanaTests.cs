using KinahLedger.Data;
using KinahLedger.Ocr;

namespace KinahLedger.Session;

/// <summary>
/// parse-test: Arcana (Tav, 2026-12-13, 1.0.75). A Transcendence in Shattered Arkanis paid its rewards in Arcana, and none
/// counted: the item list (the site's and the copy built into the exe) had no Arcana, so the chat's lines were "not in
/// the item list, counted for the run by its name" and the game's own item data named four items it didn't know. Now
/// data/extra-items.json and the site's list hold every Arcana by the game's ids (four grades under one name), and a
/// card ("Parchment of Magic acquired."), which only comes from using its "Arcana: ... (Bound)", is never a pickup of its
/// own. Built from Tav's exact chat reads (trace.jsonl 22:27:00 to 22:27:31 local).
/// </summary>
public static class ArcanaTests
{
    public static bool Run(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-62} -> {(got.Length > 60 ? got[..60] + "…" : got),-40} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nArcana: every one on the item list by the game's ids, a card never a pickup (Tav, 2026-12-13):");
        string Info(long id) => items.Get(id) is { } i ? $"{i.Name} {i.Grade}{(items.BoundId(id) ? " bound" : "")}" : "unknown";

        // 1. the game's ids: 5351TG00S, slot T (Chalice, Parchment, Compass, Bell, Mirror), grade G (3 Unique, 4 Legend,
        // 5 Rare, 6 Common), set S (Vigor, Magic); each one used gives its card, 810TG0SSS
        int arcana = 0, cards = 0;
        for (int t = 1; t <= 5; t++) for (int g = 3; g <= 6; g++) for (int s = 1; s <= 2; s++)
        {
            if (items.Get(535_100_000 + t * 10_000 + g * 1000 + s) is { Category: "Arcana" } a && items.BoundId(a.Id)) arcana++;
            if (items.Get(810_000_000 + t * 100_000 + g * 10_000 + s) is { } c && items.FromUse(c.Id) != null) cards++;
        }
        Check("Arcana items on the list, bound (5 slots x 4 grades x 2 sets)", arcana.ToString(), "40");
        Check("...their cards, each from using its item", cards.ToString(), "40");
        Check("535123002: the Unique Parchment of Magic", Info(535123002), "Arcana: Parchment of Magic (Bound) Unique bound");
        Check("535155001: the Rare Mirror of Vigor", Info(535155001), "Arcana: Mirror of Vigor (Bound) Rare bound");
        Check("the name stands for its lowest grade (no false rare drop)", Info(items.IdOf("Arcana: Parchment of Magic (Bound)")), "Arcana: Parchment of Magic (Bound) Common bound");
        Check("810550001: a card, from its item", $"{Info(810550001)} · {items.FromUse(810550001)}", "Mirror of Vigor Rare bound · Arcana: Mirror of Vigor (Bound)");
        Check("Training Arcana: 535106001, and 565106001 the game's other copy", $"{Info(535106001)} · {Info(items.FromGame(565106001))}", "Lesser Training Arcana (Bound) Common bound · Lesser Training Arcana (Bound) Common bound");
        Check("the season's Silver Medal of Merit by the game's 930100013", Info(items.FromGame(930100013)), "Silver Medal of Merit Unique bound");
        Check("Clash Rune Enhance Scroll (Bound): 531110003", Info(531110003), "Clash Rune Enhance Scroll (Bound) Special bound");

        // 2. Tav's lines, one at a time: none unlisted; a card's name read bound is its item ("Arcana:" wrapped above)
        {
            var p = new ChatParser(items) { InRun = () => true };
            string P(string line)
            {
                var evs = p.Parse(line, DateTime.UtcNow).ToList();
                return evs.Count == 0 ? "(nothing)" : string.Join("; ", evs.Select(e => e is ItemAcquired a ? $"{items.NameOf(a.ItemId)} x{a.Count}{(a.Bound ? " bound" : "")}{(a.Via.Length > 0 ? " " + a.Via : "")}" : e.GetType().Name));
            }
            Check("\"Acquired Arcana: Parchment of Magic (Bound) x3.\"", P("Acquired Arcana: Parchment of Magic (Bound) x3."), "Arcana: Parchment of Magic (Bound) x3 bound");
            Check("\"Acquired Arcana: Parchment of Vigor (Bound)\"", P("Acquired Arcana: Parchment of Vigor (Bound)"), "Arcana: Parchment of Vigor (Bound) x1 bound");
            Check("\"Arcana: Chalice of Magic (Bound) acquired.\"", P("Arcana: Chalice of Magic (Bound) acquired."), "Arcana: Chalice of Magic (Bound) x1 bound");
            Check("\"Acquired Arcana: Chalice of Magic (Bound)\"", P("Acquired Arcana: Chalice of Magic (Bound)"), "Arcana: Chalice of Magic (Bound) x1 bound");
            Check("\"Parchment of Magic acquired.\": the card, on the list", P("Parchment of Magic acquired."), "Parchment of Magic x1");
            Check("\"Chalice of Magic acquired.\": the card, on the list", P("Chalice of Magic acquired."), "Chalice of Magic x1");
            Check("\"Parchment of Magic (Bound) acquired.\": its item, wrapped", P("Parchment of Magic (Bound) acquired."), "Arcana: Parchment of Magic (Bound) x1 bound");
        }

        // 3. Tav's run: a Transcendence in Shattered Arkanis from 22:18:53; the game paid 1,440,000 Kinah with its rewards at
        // 22:27:06.6 (the report has the payout but not the items' ids: these are the chat's items, their grades made up);
        // then the chat's exact reads. The run is counted from the game's data, every reward named, nothing unknown; the
        // three card lines (22:27:16 and two at :22) are set aside as what using the items gave
        var keepDir = CrashLog.DirOverride;
        var dir = TestTemp.Path("kl-arcana-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = dir;
        try
        {
            var s = new TrackerSession(null, settings, items, "Test") { Vote = false };
            var t0 = new DateTime(2026, 12, 13, 15, 18, 53, DateTimeKind.Utc);
            s.Instances.MarkTranscendence(t0, "Shattered Arkanis");
            s.Instances.Zone("Shattered Floating Temple", t0.AddSeconds(5));
            var paid = t0.AddSeconds(493.6);
            s.Instances.GameCurrency(paid, 1_440_000);
            (long, long, bool, bool, bool, string) G(long id, long n) => (id, n, true, items.Get(id) != null, false, items.NameOf(id));
            s.Instances.GameLoot(paid, new[] { G(535125002, 3), G(535126002, 1), G(535124001, 1), G(535115002, 1), G(535116002, 1) });
            var reads = new (double At, string[] L)[]
            {
                (487.11, new[] { "Dismounting. Entered Do-mount zone.", "Dismounting. Entered n07mount zone." }),
                (487.46, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (487.75, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no—mount zone." }),
                (489.26, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered n07mount zone." }),
                (489.58, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (491.14, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no—mount zone." }),
                (491.48, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no—mount zone." }),
                (491.76, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (492.05, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (492.37, new[] { "Dismounting. Entered no-mount zone.." }),
                (492.66, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (493.00, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (493.31, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone." }),
                (493.66, new[] { "Dismounting. Entered no-mount zone.", "Dismounting. Entered no-mount zone" }),
                (493.91, new[] { "acquired.", "Acquired Arcana: Parchment of Magic", "Acquired Arcana: Parchment of Vigor (Bound)", "acquired." }),
                (494.21, new[] { "acquired.", "Acquired Arcana: Parchment of Magic", "Acquired Arcana: Parchment of Vigor (Bound)", "acquired." }),
                (494.53, new[] { "acquired.", "Acquired Arcana: Parchment of Magic", "Acquired Arcana: Parchment of Vigor (Bound)", "acquired." }),
                (497.89, new[] { "acquired.", "Acquired Arcana: Parchment of Magic", "Acquired Arcana: Parchment of Vigor (Bound)", "acquired." }),
                (498.20, new[] { "Acquired Arcana: Parchment of Magic", "Acquired ArcanavParchment of Vigor (Bound)", "acquired." }),
                (499.46, Array.Empty<string>()),
                (499.74, new[] { "Acquired Arcana: Parchment of Vigor (Bound)", "acquired." }),
                (500.05, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (500.37, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (500.69, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (501.00, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Boun'd)" }),
                (501.30, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (501.61, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (501.92, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)" }),
                (503.16, new[] { "acquired.", "Acquired Arcana: Chalice of Magic (Bound)", "Parchment of Magic acquired." }),
                (508.50, Array.Empty<string>()),
                (508.77, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (509.09, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired. C" }),
                (509.42, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (509.72, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (510.01, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (510.38, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (510.70, new[] { "Chalice of Magic acquired..", "Chalice of Magic acquired." }),
                (510.95, new[] { "Chalice of Magic acquired.-", "Chalice of Magic acquired." }),
                (511.88, new[] { "Chalice of Magic acquired.", "Chalice of Magic acquired." }),
                (513.76, new[] { "Chalice of Magic acquired." }),
                (514.05, new[] { "'...nauce 01 acquireu.", "Chalice of Magic acquired." }),
                (514.35, new[] { "Chalice of Magic acquired." }),
                (514.67, new[] { "cnauce 01 acquireu.", "Chalice of Magic acquired." }),
                (515.00, new[] { "cnauce 01 acquiteu.'", "Chalice of Magic acquired." }),
                (516.23, Array.Empty<string>()),
                (516.52, Array.Empty<string>()),
                (516.85, Array.Empty<string>()),
                (517.14, Array.Empty<string>()),
                (517.49, Array.Empty<string>()),
                (517.78, Array.Empty<string>()),
                (518.30, Array.Empty<string>())
            };
            foreach (var (at, l) in reads) s.ProcessChat(l.ToList(), t0.AddSeconds(at));
            s.FlushVotes(t0.AddSeconds(540));
            s.Instances.Zone("Altgard Legion Airship", t0.AddSeconds(527));
            s.Instances.Zone("Altgard Legion Airship", t0.AddSeconds(527 + InstanceLog.RewardGraceSeconds + 1));
            var run = s.Instances.Snapshot().LastOrDefault(r => r.Start >= t0.AddMinutes(-1) && r.Start < t0.AddMinutes(1));
            string Say(InstanceRun? r) => r == null ? "no run" : $"{r.Kind}, {r.Kinah:N0} Kinah, {(r.RewardsNotRead ? "rewards not read" : r.FromGame ? "from the game" : "from the chat")}, {r.UnknownItems} unknown";
            Check("Tav's run: counted from the game's data, nothing unknown", Say(run), "Transcendence, 1,440,000 Kinah, from the game, 0 unknown");
            string Pieces(Dictionary<long, int>? d) => d == null ? "" : string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => $"{Info(kv.Key)} x{kv.Value}"));
            Check("...its rewards: the five Arcana, bound, by grade", Pieces(run?.BoundItems),
                "Arcana: Chalice of Magic (Bound) Rare bound x1, Arcana: Chalice of Magic (Bound) Common bound x1, Arcana: Parchment of Vigor (Bound) Legend bound x1, Arcana: Parchment of Magic (Bound) Rare bound x3, Arcana: Parchment of Magic (Bound) Common bound x1");
            Check("...no tradable item, so no value", Pieces(run?.Items), "");
            var log = File.Exists(CrashLog.ReadsPath) ? File.ReadAllLines(CrashLog.ReadsPath) : Array.Empty<string>();
            Check("none of the chat's lines \"not in the item list\"", log.Count(l => l.Contains("not in the item list")).ToString(), "0");
            Check("the card lines set aside as what using the items gave", log.Count(l => l.Contains(": what using Arcana:")).ToString(), "3");
            Check("...and no card counted anywhere", $"{s.Engine.Items.Keys.Count(id => items.FromUse(id) != null)} {(run?.ChatItems ?? new()).Keys.Count(id => items.FromUse(id) != null)}", "0 0");
        }
        finally { CrashLog.DirOverride = keepDir; try { Directory.Delete(dir, true); } catch (Exception) { } }
        return ok;
    }
}
