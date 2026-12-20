using KinahLedger.Packets;

namespace KinahLedger.Parser;

/// <summary>
/// parser-test's checks of an enemy the game marks a boss that isn't one (BossParser.Hold, 1.0.70), from Steven's Fire Temple
/// runs: 2026-12-04 21:52 UTC (Hard, a 720K elite marked a boss 13 s into Silver Blade Rotan's 22.8M), 2026-11-18 18:15 UTC
/// (Conquest, a 570K elite 18 s into Rotan's 8.2M), and three runs in one copy on 2026-12-04 19:36 UTC (each ended by its
/// room going over right after Black Smoke Murute died). Ids, HP and times are the recordings' own.
/// </summary>
static class TrashBossTests
{
    static readonly GroupMember Tilly = new(7963, "TheTilly", "Gladiator", 0, 0, false);
    static readonly GroupMember Swoly = new(6726, "Swoly", "Templar", 0, 0, true);

    public static void Run(Action<bool, string> check)
    {
        var book = BossBook.Shared;
        (BossParser P, List<Encounter> Kept) New() { var kept = new List<Encounter>(); return (new BossParser(book) { Ended = kept.Add, Quiet = true }, kept); }
        // a hit and the boss's HP after it, as the game sends them
        void Hit(BossParser p, DateTime at, GroupMember who, long target, long amount, long hp, long max)
        {
            p.Take(new DamageDealt(at, who.Id, target, amount, who.Name, who.You, Skill: 11100000, Hits: 1));
            p.Take(new BossHealth(at, target, hp, max));
        }
        // into Fire Temple as the game does it since Nov 16: no name, then its map event names it (Hard)
        void Enter(BossParser p, DateTime at, string mode = "Hard")
        {
            p.Take(new InstanceEntered(at, ContentKind.Other, "", 3));
            p.Take(new GroupChanged(at, new[] { Tilly, Swoly }));
            p.Take(new InstanceMode(at.AddSeconds(5), "Temple"));
            p.MapEvent($"Fire_Temple_{mode}_BossRoom_MapEvent", at.AddSeconds(5));
        }
        // a whole boss fight: engaged unnamed, hit down from max to 0 over the seconds, killed
        void Boss(BossParser p, DateTime at, long id, long max, int seconds)
        {
            p.Take(new BossEngaged(at, "", id));
            for (int s = 0; s <= seconds; s++) Hit(p, at.AddSeconds(s), s % 2 == 0 ? Tilly : Swoly, id, max / (seconds + 1), max - max / (seconds + 1) * (s + 1), max);
            p.Take(new BossHealth(at.AddSeconds(seconds), id, 0, max));
            p.Take(new BossEnded(at.AddSeconds(seconds), id, BossOutcome.Kill));
        }
        const long Rotan = 22_809_600, Murute = 29_779_200;

        // 2026-12-04 21:52 UTC: the elite (23944, 720K) marked a boss 13 s into Rotan (24929): before 1.0.70 Rotan ended "left"
        // after 0:13, the elite was kept as "Red Spark Ignus" killed in 0:10, Ignus as Black Smoke Murute, Murute as Kromede's Desire
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 4, 21, 52, 25, DateTimeKind.Utc);
            Enter(p, t);
            var r0 = t.AddSeconds(54);   // 21:53:19
            p.Take(new BossEngaged(r0, "", 24929));
            long hp = Rotan;
            for (int s = 0; s < 13; s++) { hp -= 480_000; Hit(p, r0.AddSeconds(s), s % 2 == 0 ? Tilly : Swoly, 24929, 480_000, hp, Rotan); }
            var e0 = r0.AddSeconds(13.4);   // 21:53:32.4
            p.Take(new BossEngaged(e0, "", 23944));
            p.Take(new DamageDealt(e0, Swoly.Id, 23944, 19_730, Swoly.Name, true, Skill: 12040000, Hits: 1));
            p.Take(new BossHealth(e0, 23944, 700_270, 720_000));
            check(p.Live is { Boss: "Silver Blade Rotan", BossId: 24929 }, $"Fire Temple 2026-12-04: a 720K enemy the game marks a boss 13 s into Rotan's 22.8M is no pull, Rotan's goes on ({p.Live?.Boss})");
            // the elite and Rotan hit side by side; the elite dies (the game says a kill of it), then Rotan
            for (int s = 0; s < 10; s++)
            {
                Hit(p, e0.AddSeconds(s + 0.2), Swoly, 23944, 70_000, Math.Max(0, 700_270 - 70_000 * (s + 1)), 720_000);
                hp -= 300_000; Hit(p, e0.AddSeconds(s + 0.3), Tilly, 24929, 300_000, hp, Rotan);
            }
            p.Take(new BossHealth(e0.AddSeconds(10.2), 23944, 0, 720_000));
            p.Take(new UnitDied(e0.AddSeconds(10.3), 23944, "", true));
            p.Take(new BossEnded(e0.AddSeconds(10.2), 23944, BossOutcome.Kill));
            check(kept.Count == 0 && p.Live is { Boss: "Silver Blade Rotan" } live && live.Roster.Sum(f => f.BossDamage) == Rotan - hp,
                $"...the elite's kill ends nothing and its 720K is in no pull: Rotan's figures are Rotan's ({kept.Count} kept, {p.Live?.Roster.Sum(f => f.BossDamage):N0} on Rotan)");
            for (int s = 0; hp > 0; s++) { long d = Math.Min(hp, 1_000_000); hp -= d; Hit(p, e0.AddSeconds(11 + s), s % 2 == 0 ? Tilly : Swoly, 24929, d, hp, Rotan); }
            var r1 = new DateTime(2026, 12, 4, 21, 53, 59, 200, DateTimeKind.Utc);
            p.Take(new BossEnded(r1, 24929, BossOutcome.Kill));
            check(kept.Count == 1 && kept[0] is { Boss: "Silver Blade Rotan", Outcome: "kill" } k && Math.Abs(k.Duration(k.End!.Value).TotalSeconds - 40.2) < 0.5 && k.Roster.Sum(f => f.Damage) == Rotan,
                $"...Rotan is one kill of 0:40 with all of its 22.8M and nothing else (was \"left\" at 0:13): {kept.FirstOrDefault()?.Boss} {kept.FirstOrDefault()?.Outcome} {kept.FirstOrDefault()?.Roster.Sum(f => f.Damage):N0}");
            Boss(p, new DateTime(2026, 12, 4, 21, 54, 16, DateTimeKind.Utc), 16806, Rotan, 43);
            Boss(p, new DateTime(2026, 12, 4, 21, 55, 30, DateTimeKind.Utc), 26788, Murute, 109);
            check(kept.Select(e => e.Boss).SequenceEqual(new[] { "Silver Blade Rotan", "Red Spark Ignus", "Black Smoke Murute" }),
                $"...the bosses after it keep their own names (were Black Smoke Murute and Kromede's Desire): {string.Join(", ", kept.Select(e => e.Boss))}");
            // the room over at Murute's kill, closed, open again: the next run, its first boss Rotan
            var m1 = new DateTime(2026, 12, 4, 21, 57, 19, DateTimeKind.Utc);
            p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m1, over: true);
            p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m1.AddSeconds(43), closed: true);
            p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m1.AddSeconds(46));
            Boss(p, new DateTime(2026, 12, 4, 21, 59, 2, DateTimeKind.Utc), 26114, Rotan, 40);
            check(kept.Count == 4 && kept[3].Boss == "Silver Blade Rotan", $"...Murute's kill and the room over end the run: the next run starts at Rotan ({kept.LastOrDefault()?.Boss})");
        }

        // three runs in one copy (2026-12-04 19:36 UTC): each run ends at Murute (the room over right after it), never at the
        // list's Kromede's Desire; before 1.0.70 the second run's Rotan was kept as Kromede's Desire and the third run's Murute
        // (2:44) as Silver Blade Rotan
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 4, 19, 36, 14, DateTimeKind.Utc);
            Enter(p, t);
            var at = t.AddSeconds(52);
            for (int run = 0; run < 3; run++)
            {
                Boss(p, at, 25580 + run * 10, Rotan, 50); at = at.AddSeconds(75);
                Boss(p, at, 28768 + run * 10, Rotan, 55); at = at.AddSeconds(90);
                Boss(p, at, 23859 + run * 10, Murute, 128); at = at.AddSeconds(128);
                p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", at.AddSeconds(1), over: true);
                p.MapEvent("Fire_Temple_Hard_MapEvent", at.AddSeconds(3), over: true);
                p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", at.AddSeconds(57), closed: true);
                p.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", at.AddSeconds(60));
                at = at.AddSeconds(114);
            }
            var names = kept.Select(e => e.Boss).ToList();
            check(names.Count == 9 && Enumerable.Range(0, 9).All(i => names[i] == new[] { "Silver Blade Rotan", "Red Spark Ignus", "Black Smoke Murute" }[i % 3])
                && kept.All(e => e.Boss != "Black Smoke Murute" || e.BossMaxHp == Murute),
                $"three Fire Temple runs in one copy: each Rotan, Ignus, Murute (Murute's room over ends the run): {string.Join(", ", names.Select(n => n.Split(' ')[^1]))}");
            // a mid-boss's kill is no run's end: no room over follows it
            var (q, qk) = New();
            Enter(q, t);
            Boss(q, t.AddSeconds(52), 25580, Rotan, 50);
            q.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", t.AddSeconds(52 + 50 + 30), over: true);   // 30 s after: not its kill's
            q.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", t.AddSeconds(52 + 50 + 40), closed: true);
            q.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", t.AddSeconds(52 + 50 + 45));
            Boss(q, t.AddSeconds(52 + 75), 28768, Rotan, 55);
            check(qk.Count == 2 && qk[1].Boss == "Red Spark Ignus", $"...a room event long after a kill doesn't end the run: the next boss is still the next on the list ({qk.LastOrDefault()?.Boss})");
            // the map events come from their own server: the room's over can come a moment before the kill it follows
            var (o, ok) = New();
            Enter(o, t);
            Boss(o, t.AddSeconds(52), 25580, Rotan, 50);
            Boss(o, t.AddSeconds(127), 28768, Rotan, 55);
            var m0 = t.AddSeconds(217);
            o.Take(new BossEngaged(m0, "", 23859));
            for (int s = 0; s < 128; s++) Hit(o, m0.AddSeconds(s), s % 2 == 0 ? Tilly : Swoly, 23859, Murute / 128, Murute - Murute / 128 * (s + 1), Murute);
            o.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m0.AddSeconds(127.5), over: true);
            o.Take(new BossEnded(m0.AddSeconds(128), 23859, BossOutcome.Kill));
            o.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m0.AddSeconds(180), closed: true);
            o.MapEvent("Fire_Temple_Hard_BossRoom_MapEvent", m0.AddSeconds(183));
            Boss(o, m0.AddSeconds(240), 31567, Rotan, 49);
            check(ok.Count == 4 && ok[2].Boss == "Black Smoke Murute" && ok[3].Boss == "Silver Blade Rotan",
                $"...the room's over a moment before Murute's kill ends the run as well: the next is Rotan ({string.Join(", ", ok.Select(e => e.Boss.Split(' ')[^1]))})");
        }

        // 2026-11-18 18:15 UTC, Conquest: a 570K elite marked a boss 18 s into Rotan's 8.2M (Rotan was kept "left" after 0:18,
        // the elite as Red Spark Ignus killed in 0:28)
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 11, 18, 18, 15, 0, DateTimeKind.Utc);
            Enter(p, t, "Normal");
            var r0 = t.AddSeconds(53);
            const long small = 8_208_000;
            p.Take(new BossEngaged(r0, "", 16871));
            long hp = small;
            for (int s = 0; s < 18; s++) { hp -= 180_000; Hit(p, r0.AddSeconds(s), Tilly, 16871, 180_000, hp, small); }
            p.Take(new BossEngaged(r0.AddSeconds(18), "", 27336));
            Hit(p, r0.AddSeconds(18.1), Swoly, 27336, 50_000, 520_000, 570_000);
            for (int s = 18; hp > 0; s++) { long d = Math.Min(hp, 250_000); hp -= d; Hit(p, r0.AddSeconds(s + 0.5), Tilly, 16871, d, hp, small); }
            p.Take(new BossEnded(r0.AddSeconds(44), 16871, BossOutcome.Kill));
            check(kept.Count == 1 && kept[0] is { Boss: "Silver Blade Rotan", Outcome: "kill", GameMode: "Conquest" } && kept[0].Roster.Sum(f => f.Damage) == small,
                $"Fire Temple 2026-11-18: a 570K enemy marked a boss inside Rotan's 8.2M: Rotan one kill with its own damage ({kept.FirstOrDefault()?.Boss} {kept.FirstOrDefault()?.Outcome} {kept.FirstOrDefault()?.Roster.Sum(f => f.Damage):N0})");
        }

        // an elite marked a boss before the first boss of a copy (none fought, none killed here yet): the bosses known from
        // the fights kept (KnowBosses) measure it, and the first boss keeps the first name
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
            p.KnowBosses(new[]
            {
                new Encounter { Mode = "boss", Kind = "Expedition", Instance = "Fire Temple", GameMode = "Hard", Boss = "Silver Blade Rotan", Outcome = "kill", BossMaxHp = Rotan },
                new Encounter { Mode = "boss", Kind = "Expedition", Instance = "Fire Temple", GameMode = "Hard", Boss = "Black Smoke Murute", Outcome = "kill", BossMaxHp = Murute },
                // an elite kept as a boss before 1.0.70 (2026-12-04's 720K "Red Spark Ignus"): left out of the measure
                new Encounter { Mode = "boss", Kind = "Expedition", Instance = "Fire Temple", GameMode = "Hard", Boss = "Red Spark Ignus", Outcome = "kill", BossMaxHp = 720_000 },
            });
            Enter(p, t);
            p.Take(new BossEngaged(t.AddSeconds(20), "", 40001));
            for (int s = 0; s < 8; s++) Hit(p, t.AddSeconds(20 + s), Swoly, 40001, 90_000, 720_000 - 90_000 * (s + 1), 720_000);
            p.Take(new BossEnded(t.AddSeconds(28), 40001, BossOutcome.Kill));
            check(kept.Count == 0 && p.Live == null, $"an elite marked a boss before any boss of the copy: no pull, measured against the Hard bosses kept before ({kept.Count} kept)");
            Boss(p, t.AddSeconds(40), 40002, Rotan, 40);
            check(kept.Count == 1 && kept[0] is { Boss: "Silver Blade Rotan" } k0 && Math.Abs((k0.Start - t.AddSeconds(40)).TotalSeconds) < 0.1 && k0.Roster.Sum(f => f.Damage) == Rotan - Rotan % 41,
                $"...and the first boss is Rotan, from its own start, with none of the elite's damage ({kept.FirstOrDefault()?.Boss}, {kept.FirstOrDefault()?.Roster.Sum(f => f.Damage):N0})");
            check(BossParser.SmallestBoss(new long[] { 720_000, Rotan, Rotan, Murute }) == Rotan && BossParser.SmallestBoss(new long[] { 5_220_000, 9_860_000 }) == 5_220_000 && BossParser.SmallestBoss(Array.Empty<long>()) == 0,
                "...the bosses' measure leaves out a kept elite (720K among 22.8M) and keeps a place's small bosses (Vakron Conquest 5.2M beside 9.9M)");
        }

        // the kills kept before 1.0.70 that were an elite's: out of the records built afresh (records4.json) and the profile's bests
        {
            var t = new DateTime(2026, 12, 4, 19, 0, 0, DateTimeKind.Utc);
            Encounter Kill(string id, string boss, long max, int seconds, long yours, int at)
            {
                var e = new Encounter { Id = id, Mode = "boss", Kind = "Expedition", Instance = "Fire Temple", GameMode = "Hard", Boss = boss, Outcome = "kill", BossMaxHp = max,
                    Start = t.AddMinutes(at), End = t.AddMinutes(at).AddSeconds(seconds), LastAt = t.AddMinutes(at).AddSeconds(seconds), HasDamage = true, TargetsSplit = true };
                e.Roster.Add(new Fighter { Id = Swoly.Id, Name = "Swoly", You = true, Damage = yours, BossDamage = yours });
                return e;
            }
            var fights = new List<Encounter>
            {
                Kill("i1", "Red Spark Ignus", Rotan, 45, 5_091_698, 0), Kill("r1", "Silver Blade Rotan", Rotan, 39, 5_029_758, 5), Kill("m1", "Black Smoke Murute", Murute, 99, 5_562_047, 10),
                // 21:53 UTC: the 720K elite kept as Red Spark Ignus, 1.45M of yours in 10 s (145K/s against the real pull's 113K/s)
                Kill("elite", "Red Spark Ignus", 720_000, 10, 1_449_052, 20),
            };
            var elites = BossParser.Elites(fights);
            var dir = Path.Combine(Path.GetTempPath(), "kl-trash-records-" + Environment.ProcessId);
            try
            {
                Directory.CreateDirectory(dir);
                var rec = new FightRecords(() => dir, _ => fights).Of(fights[0]);
                var bests = KinahLedger.Upload.BossBests.From(fights);
                check(elites.SetEquals(new[] { "elite" }) && rec is { Kills: 1, BestDpsFight: "i1" } && File.Exists(Path.Combine(dir, FightRecords.FileName))
                    && bests.Count(b => b.boss == "Red Spark Ignus") == 1 && bests.First(b => b.boss == "Red Spark Ignus").kills == 1,
                    $"an elite's 10 s kill kept as Red Spark Ignus before 1.0.70: out of the records built afresh ({FightRecords.FileName}: {rec?.Kills} kill, best {rec?.BestDpsFight}) and the profile's bests");
            }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
        }

        // nothing to measure by (a place with no boss killed and none known): a pull at once, as before
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc);
            Enter(p, t);
            p.Take(new BossEngaged(t.AddSeconds(20), "", 50001));
            check(p.Live is { Boss: "Silver Blade Rotan", BossId: 50001 }, $"an unnamed boss with nothing known to measure it by is a pull at once, named by the list ({p.Live?.Boss})");
        }

        // a boss-sized engage while a pull is fought is another boss: the pull under way ends, as before
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 5, 22, 0, 0, DateTimeKind.Utc);
            Enter(p, t);
            p.Take(new BossEngaged(t.AddSeconds(20), "", 60001));
            for (int s = 0; s < 10; s++) Hit(p, t.AddSeconds(20 + s), Tilly, 60001, 500_000, Rotan - 500_000 * (s + 1), Rotan);
            p.Take(new BossEngaged(t.AddSeconds(30), "", 60002));
            Hit(p, t.AddSeconds(30.1), Swoly, 60002, 100_000, Rotan - 100_000, Rotan);
            check(kept.Count == 1 && kept[0] is { Boss: "Silver Blade Rotan", Outcome: "left" } && p.Live is { Boss: "Red Spark Ignus", BossId: 60002 } l && l.Roster.Sum(f => f.Damage) == 100_000,
                $"...an engage of a boss's size during a pull is the next boss: the pull before ends, the new one has its first hit ({kept.FirstOrDefault()?.Outcome}, {p.Live?.Boss})");
        }

        // no HP said: a held engage hit for 3 s is decided without it: trash while a boss pull was being fought
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 5, 23, 0, 0, DateTimeKind.Utc);
            Enter(p, t);
            p.Take(new BossEngaged(t.AddSeconds(20), "", 70001));
            for (int s = 0; s < 10; s++) Hit(p, t.AddSeconds(20 + s), Tilly, 70001, 500_000, Rotan - 500_000 * (s + 1), Rotan);
            p.Take(new BossEngaged(t.AddSeconds(30), "", 70002));
            for (int s = 0; s < 5; s++)
            {
                p.Take(new DamageDealt(t.AddSeconds(30 + s), Swoly.Id, 70002, 40_000, Swoly.Name, true, Skill: 1, Hits: 1));
                Hit(p, t.AddSeconds(30.5 + s), Tilly, 70001, 500_000, Rotan - 500_000 * (11 + s), Rotan);
            }
            p.Tick(t.AddSeconds(36));
            check(kept.Count == 0 && p.Live is { Boss: "Silver Blade Rotan", BossId: 70001 } l && l.Roster.Sum(f => f.Damage) == 500_000 * 15,
                $"...with no HP said for 3 s of hits, an engage during a fought pull is trash: the pull goes on with its own damage only ({p.Live?.Boss}, {p.Live?.Roster.Sum(f => f.Damage):N0})");
        }

        // a boss the game names and the list has for the place is never held: a pull at once
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 6, 1, 0, 0, DateTimeKind.Utc);
            p.Take(new InstanceEntered(t, ContentKind.Expedition, "Fire Temple", 9));
            p.Take(new BossEngaged(t.AddSeconds(5), "Silver Blade Rotan", 80001));
            Hit(p, t.AddSeconds(5), Tilly, 80001, 1_000_000, Rotan - 1_000_000, Rotan);
            Hit(p, t.AddSeconds(12), Tilly, 80001, 1_000_000, Rotan - 2_000_000, Rotan);
            p.Take(new BossEngaged(t.AddSeconds(15), "Red Spark Ignus", 80002));
            check(kept.Count == 1 && kept[0].Boss == "Silver Blade Rotan" && p.Live is { Boss: "Red Spark Ignus" },
                $"a boss the game names and the list has is a pull at once, never held ({p.Live?.Boss})");
        }

        // Cradle of Nihility on Hard, 2026-12-20 06:09 UTC (1.0.81): the first boss's HP came with its max (62.7M), the next ones'
        // with a max of 1 under HP of 62.7M and 77M; on 1.0.78-1.0.80 the hold took them for 1 HP and so for trash, and only
        // Multiverse Veltiras was kept. Ids, HP and times are the recording's own.
        {
            var (p, kept) = New();
            var t = new DateTime(2026, 12, 20, 6, 8, 28, DateTimeKind.Utc);
            p.Take(new InstanceEntered(t, ContentKind.Expedition, "Cradle of Nihility", 2));
            p.Take(new GroupChanged(t, new[] { Tilly, Swoly }));
            // a pull, its HP said with the max given (0 for a max of 1 throughout), hit down to hpLeft, then its end
            void Pull(DateTime at, long id, long hp0, long max, int seconds, long hpLeft, BossOutcome end)
            {
                p.Take(new BossEngaged(at, "", id));
                p.Take(new BossHealth(at, id, hp0, max));
                long step = (hp0 - hpLeft) / (seconds + 1), hp = hp0;
                for (int s = 0; s <= seconds; s++) { hp = s == seconds ? hpLeft : hp - step; Hit(p, at.AddSeconds(s), s % 2 == 0 ? Tilly : Swoly, id, step, hp, max); }
                p.Take(new BossEnded(at.AddSeconds(seconds), id, end));
            }
            Pull(t.AddSeconds(76), 141221, 62_700_000, 62_700_000, 137, 0, BossOutcome.Kill);                  // 06:09:44 Veltiras
            // trash the game marks a boss, its HP also with a max of 1: still trash, never a pull
            p.Take(new BossEngaged(t.AddSeconds(240), "", 90001));
            for (int s = 0; s < 4; s++) Hit(p, t.AddSeconds(240 + s), Swoly, 90001, 100_000, 600_000 - 100_000 * (s + 1), 1);
            p.Tick(t.AddSeconds(250));
            check(kept.Count == 1 && p.Live?.BossId != 90001,
                $"Cradle of Nihility 2026-12-20: an enemy of 600K marked a boss whose HP comes with a max of 1 is still trash ({kept.Count} kept, live {p.Live?.Boss})");
            Pull(t.AddSeconds(357), 102549, 62_689_090, 1, 99, 30_000_000, BossOutcome.Wipe);                  // 06:14:25 Valkan wipe
            Pull(t.AddSeconds(462), 102549, 62_700_000, 1, 164, 0, BossOutcome.Kill);                         // 06:16:10 Valkan kill
            Pull(t.AddSeconds(664), 128628, 77_052_953, 1, 239, 0, BossOutcome.Kill);                         // 06:19:32 Bakarma
            var got = kept.Select(e => $"{e.Boss} {e.Outcome} {e.BossMaxHp / 1_000_000.0:0.#}M").ToList();
            check(kept.Select(e => (e.Boss, e.Outcome)).SequenceEqual(new[] { ("Multiverse Veltiras", "kill"), ("Solemn Valkan", "wipe"), ("Solemn Valkan", "kill"), ("Afflicted Bakarma", "kill") })
                && kept[1].BossMaxHp >= 62_000_000 && kept[3].BossMaxHp == 77_052_953,
                $"...the bosses whose HP comes with a max of 1 are pulls, named by the list, with their real HP (were trash: only Veltiras kept): {string.Join(", ", got)}");
        }
    }
}
