using KinahLedger.Data;

namespace KinahLedger.Session;

/// <summary>
/// parse-test: expedition and Transcendence rewards from the game's own item data (1.0.75). Tav's Shattered Arkanis run of
/// 2026-12-13 (its reward table read 0 slots in 9 reads, so the run was never counted), Steven's Ferocious Horn Den runs of
/// 2026-12-11 (the table's coin slot read 1 where the game paid 1,440,000; the table showed gear the game broke down at
/// once), and the runs the game's data must not take from: one left before its rewards, an open-world drop after leaving.
/// </summary>
public static class GameRewardTests
{
    public static bool Run(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-62} -> {got,-40} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nExpedition and Transcendence rewards from the game's own item data (1.0.75):");
        var keepDir = CrashLog.DirOverride;
        var dir = TestTemp.Path("kl-gamerewards-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = dir;
        try
        {
            (long, long, bool, bool, bool, string) Listed(string name, long n) => (items.IdOf(name), n, name.EndsWith("(Bound)", StringComparison.OrdinalIgnoreCase), true, false, name);
            (long, long, bool, bool, bool, string) Unlisted(long id, long n) => (id, n, false, false, false, $"item {id}");
            // the runs kept by one log since a time (the logs share the test's folder, and each loads the runs before it)
            InstanceRun? Since(InstanceLog l, DateTime from) => l.Snapshot().LastOrDefault(r => r.Start >= from);
            InstanceRun? Closed(InstanceLog l, DateTime at, DateTime from)
            {
                l.Zone("Eastern Cantas Valley", at);
                l.Zone("Eastern Cantas Valley", at.AddSeconds(InstanceLog.RewardGraceSeconds + 1));
                return Since(l, from);
            }
            string Say(InstanceRun? r) => r == null ? "no run" : $"{r.Kind}, {r.Kinah:N0} Kinah, {(r.RewardsNotRead ? "rewards not read" : r.FromGame ? "from the game" : r.FromPicture ? "from the table" : "nothing")}{(r.PartlyRead ? ", partly read" : "")}{(r.KinahUnknown ? ", Kinah unknown" : "")}";
            string Pieces(InstanceRun? r) => r == null ? "" : string.Join(", ", r.Items.Concat(r.BoundItems).OrderBy(kv => items.NameOf(kv.Key)).Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}"));

            // 1. Tav, 2026-12-13 22:18:53 to 22:27:40: a Transcendence in Shattered Arkanis; the game paid 1,440,000 Kinah at
            // 22:27:06.6 with its rewards (four Arcana items the item list lacks), the table's header was read but 0 slots, the
            // chat's nine item lines were set aside for the table. Was: "no reward picture was read, so its rewards are marked
            // not read", never counted
            var t0 = new DateTime(2026, 12, 13, 15, 18, 53, DateTimeKind.Utc);
            var tav = new InstanceLog();
            tav.MarkTranscendence(t0, "Shattered Arkanis");
            tav.Zone("Shattered Floating Temple", t0.AddSeconds(5));
            var paid = t0.AddSeconds(493.6);
            tav.GameCurrency(paid, 1_440_000);
            tav.GameLoot(paid, new[] { Unlisted(-9101, 3), Unlisted(-9102, 1), Unlisted(-9103, 1), Unlisted(-9104, 2) });
            tav.Loot(new ItemAcquired(paid.AddSeconds(0.3), items.IdOf("Arcana: Parchment of Magic"), 3, true) { Via = "unlisted" }, 3);
            var tr = Closed(tav, t0.AddSeconds(527), t0.AddMinutes(-1));
            Check("Tav's Transcendence, no table read: counted from the game's data", Say(tr), "Transcendence, 1,440,000 Kinah, from the game, partly read");
            Check("...its rewards the item list lacks: each an unknown item", $"{tr?.UnknownItems} unknown, {tr?.ChatItemsSetAside} chat item(s) set aside", "4 unknown, 3 chat item(s) set aside");

            // 2. Steven, 2026-12-11 15:10:10 Ferocious Horn Den: the game's update (Enhance Stone, gear, the payout), then the
            // table read 1 Kinah on its coin and showed four cloaks the game broke down at once. The table's slots stand; the
            // run's Kinah is the game's
            var f0 = new DateTime(2026, 12, 11, 20, 3, 2, DateTimeKind.Utc);
            var fh = new InstanceLog();
            fh.Zone("Ferocious Horn Den", f0); fh.StartLine(f0.AddSeconds(3));
            var fp = f0.AddSeconds(428);
            fh.GameCurrency(fp, 1_440_000);
            fh.GameLoot(fp, new[] { Listed("Enhance Stone", 6000), Listed("Earth Helm", 1), Listed("Black Claw Orb", 3) });
            fh.Loot(new KinahChanged(fp.AddSeconds(3), 1, false) { Via = "reward table" });
            fh.RewardTable(fp.AddSeconds(3), new GameEvent[]
            {
                new ItemAcquired(fp.AddSeconds(3), items.IdOf("Enhance Stone"), 6000, false), new ItemAcquired(fp.AddSeconds(3), items.IdOf("Earth Helm"), 1, false),
                new ItemAcquired(fp.AddSeconds(3), items.IdOf("Black Claw Orb"), 3, false), new ItemAcquired(fp.AddSeconds(3), items.IdOf("Earth Cloak"), 4, false),
            }, 0);
            var fr = Closed(fh, f0.AddSeconds(530), f0);
            Check("a table read with its coin misread: the game's payout is its Kinah", Say(fr), "Expedition, 1,440,000 Kinah, from the table");
            Check("...and the table's slots stand (gear the game broke down too)", Pieces(fr), "Black Claw Orb x3, Earth Cloak x4, Earth Helm x1, Enhance Stone x6000");

            // 3. the table read its coin right and the payout came after it: one payout, never two
            var g0 = f0.AddHours(1);
            var gh = new InstanceLog();
            gh.Zone("Ferocious Horn Den", g0); gh.StartLine(g0.AddSeconds(3));
            var gp = g0.AddSeconds(428);
            gh.GameLoot(gp, new[] { Listed("Enhance Stone", 6000), Listed("Earth Helm", 1), Listed("Black Claw Orb", 3) });
            gh.Loot(new KinahChanged(gp.AddSeconds(1), 1_440_000, false) { Via = "reward table" });
            gh.RewardTable(gp.AddSeconds(1), new GameEvent[] { new ItemAcquired(gp.AddSeconds(1), items.IdOf("Earth Helm"), 1, false) }, 0);
            gh.GameCurrency(gp.AddSeconds(1.5), 1_440_000);
            Check("the table's coin and the game's payout alike: counted once", Say(Closed(gh, g0.AddSeconds(530), g0)), "Expedition, 1,440,000 Kinah, from the table");

            // 4. left before its rewards: a gather inside, then two open-world drops after leaving. No reward came, so nothing is
            // taken from the game's data and the run stays not read, as before
            var h0 = f0.AddHours(2);
            var hl = new InstanceLog();
            hl.Zone("Ferocious Horn Den", h0); hl.StartLine(h0.AddSeconds(3));
            hl.GameLoot(h0.AddSeconds(120), new[] { Listed("Odyle", 1) });
            hl.Loot(new ItemAcquired(h0.AddSeconds(150), items.IdOf("Refining Stone"), 1, false) { Via = "chat" });
            hl.Zone("Eastern Cantas Valley", h0.AddSeconds(200));
            bool tookDrop = hl.GameLoot(h0.AddSeconds(210), new[] { Listed("Refining Stone", 1), Listed("Earth Helm", 1) });
            hl.Zone("Eastern Cantas Valley", h0.AddSeconds(200 + InstanceLog.RewardGraceSeconds + 1));
            var hr = Since(hl, h0);
            Check("left before its rewards: not read, the open-world drops not taken", $"{Say(hr)}; drop taken {tookDrop}; game items {hr?.GameItems.Count}", "Expedition, 0 Kinah, rewards not read, Kinah unknown; drop taken False; game items 1");

            // 5. its rewards in, then left: an open-world update of three items within the time for rewards is farming's
            var j0 = f0.AddHours(3);
            var jl = new InstanceLog();
            jl.MarkTranscendence(j0, "Shattered Arkanis"); jl.Zone("Shattered Floating Temple", j0.AddSeconds(5));
            var jp = j0.AddSeconds(400);
            jl.GameCurrency(jp, 1_440_000);
            jl.GameLoot(jp, new[] { Listed("Enhance Stone", 6000), Listed("Earth Helm", 1), Listed("Black Claw Orb", 3) });
            jl.Zone("Eastern Cantas Valley", jp.AddSeconds(20));
            bool tookBox = jl.GameLoot(jp.AddSeconds(30), new[] { Listed("Refining Stone", 2), Listed("Odyle", 1), Listed("Earth Gloves", 1) });
            jl.Zone("Eastern Cantas Valley", jp.AddSeconds(20 + InstanceLog.RewardGraceSeconds + 1));
            var jr = Since(jl, j0.AddMinutes(-1));
            Check("after its rewards and leaving, a later update is not the run's", $"{tookBox}; {Pieces(jr)}", "False; Black Claw Orb x3, Earth Helm x1, Enhance Stone x6000");

            // 6. Tav, 2026-12-14 02:21 Urugugu Canyon: the table's Wrathful Will slot kept as bound (its icon is the bound
            // copy's too, and a "(Bound)" line was near), while the game gave the tradable Wrathful Will (610511014); the same
            // table's Wrathful Mind was right. The game's id decides bound or not, whichever came first
            foreach (bool gameFirst in new[] { true, false })
            {
                var k0 = f0.AddHours(gameFirst ? 4 : 5);
                var kl = new InstanceLog(); kl.UseNames(items);
                kl.Zone("Urugugu Canyon", k0); kl.StartLine(k0.AddSeconds(3));
                var kp = k0.AddSeconds(330);
                var game = new[] { Listed("Wrathful Will", 1), Listed("Wrathful Mind", 1), Listed("Refining Stone", 8), Listed("Refining Stone (Bound)", 6) };
                if (gameFirst) kl.GameLoot(kp, game);
                kl.RewardTable(kp.AddSeconds(2), new GameEvent[]
                {
                    new ItemAcquired(kp.AddSeconds(2), items.IdOf("Wrathful Will (Bound)"), 1, true), new ItemAcquired(kp.AddSeconds(2), items.IdOf("Wrathful Mind"), 1, false),
                    new ItemAcquired(kp.AddSeconds(2), items.IdOf("Refining Stone"), 8, false), new ItemAcquired(kp.AddSeconds(2), items.IdOf("Refining Stone"), 6, false),
                }, 0);
                if (!gameFirst) kl.GameLoot(kp.AddSeconds(3), game);
                var kr = Closed(kl, k0.AddSeconds(500), k0);
                string Side(Dictionary<long, int>? d) => d == null ? "" : string.Join(", ", d.OrderBy(kv => items.NameOf(kv.Key)).Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}"));
                Check($"a table slot's bound flag by the game's id ({(gameFirst ? "game first" : "table first")}): sells", Side(kr?.Items), "Refining Stone x8, Wrathful Mind x1, Wrathful Will x1");
                Check("...and what the game gave as bound is bound", $"{Side(kr?.BoundItems)}; {kr?.Bound} bound", "Refining Stone (Bound) x6; 6 bound");
            }
        }
        finally { CrashLog.DirOverride = keepDir; try { Directory.Delete(dir, true); } catch (Exception) { } }
        return ok;
    }
}
