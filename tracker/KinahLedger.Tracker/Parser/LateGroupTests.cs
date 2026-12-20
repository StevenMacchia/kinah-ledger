using KinahLedger.Packets;

namespace KinahLedger.Parser;

/// <summary>
/// parser-test's checks of a pull kept before the game named the group (BossParser.GroupAfterPulls, 1.0.81), from Steven's
/// recording of 2026-12-20 17:26 UTC: the tracker restarted inside Submerged Life Temple, Deep Sea Pydeon pulled 17 s later,
/// the group named one member at a time from 61 s after the kill. 1.0.80 kept it with two members "Unnamed", six Cleric's
/// servants and a Spiritmaster's spirit as rows of their own, and a servant named "gysn" (the party list's "Sgysn" with its
/// first letter cut). Ids, skills and damage are the recording's own.
/// </summary>
static class LateGroupTests
{
    public static void Run(Action<bool, string> check)
    {
        var kept = new List<Encounter>();
        var p = new BossParser(BossBook.Shared) { Ended = kept.Add, Quiet = true };
        var t = new DateTime(2026, 12, 20, 17, 26, 40, DateTimeKind.Utc);
        const long Boss = 57123, Max = 64_800_000;
        // (id, damage over the pull, a skill of its class); you are 595
        var members = new (long Id, long Damage, int Skill)[]
        {
            (3115, 19_391_553, 16010000), (5276, 13_996_217, 16010000), (595, 13_458_928, 12090000), (12748, 12_945_389, 11190000), (3666, 4_319_291, 17010000),
        };
        var summons = new (long Id, long Damage, int Skill)[]
        {
            (100124, 129_764, 16100000), (32735, 104_956, 17150000), (159410, 109_947, 17150000), (132975, 106_948, 17150000),
            (159545, 93_770, 17150000), (118376, 89_952, 17150000), (88373, 49_659, 17150000),
        };
        p.Take(new InstanceEntered(t, ContentKind.Transcendence, "Submerged Life Temple", 1));
        p.ScreenParty(new[] { ("", "templar", true), ("iTheTilly", "gladiator", false), ("Thelurion", "spiritmaster", false), ("Cornilios", "spiritmaster", false), ("Sgysn", "cleric", false) });
        var b0 = t.AddSeconds(17);
        p.Take(new BossEngaged(b0, "Deep Sea Pydeon", Boss));
        long hp = Max;
        const int Seconds = 166;
        for (int s = 0; s < Seconds; s++)
        {
            foreach (var (id, dmg, skill) in members.Concat(summons))
            {
                long d = dmg / Seconds + (s == Seconds - 1 ? dmg % Seconds : 0);
                p.Take(new DamageDealt(b0.AddSeconds(s), id, Boss, d, "", id == 595, Skill: skill, Hits: 1));
                hp -= d;
            }
            p.Take(new BossHealth(b0.AddSeconds(s), Boss, Math.Max(0, hp), Max));
            // 3 s in the party list is read (Sgysn the only Cleric: her row takes her name), 2:20 in again with Sgysn's first letter cut off
            if (s == 3) p.ScreenParty(new[] { ("", "templar", true), ("iTheTilly", "gladiator", false), ("Thelurion", "spiritmaster", false), ("Cornilios", "spiritmaster", false), ("Sgysn", "cleric", false) });
            if (s == 140) p.ScreenParty(new[] { ("", "templar", true), ("iTheTilly", "gladiator", false), ("Thelurion", "spiritmaster", false), ("Cornilios", "spiritmaster", false), ("gysn", "cleric", false) });
        }
        check(p.Live is { } live && !live.Roster.Any(f => f.Name == "gysn") && live.Roster.Count(f => f.Name == "Sgysn") == 1,
            $"Submerged Life Temple 2026-12-20: the party list's \"gysn\" (Sgysn cut off) is the Sgysn on the meter, never a second Cleric's name for a servant: {string.Join(", ", p.Live?.Roster.Where(f => f.Name.Length > 0).Select(f => f.Name) ?? Array.Empty<string>())}");
        var end = b0.AddSeconds(Seconds);
        p.Take(new BossHealth(end, Boss, 0, Max));
        p.Take(new BossEnded(end, Boss, BossOutcome.Kill));
        var first = kept.SingleOrDefault();
        check(first != null && first.Roster.Count(f => !f.Other) == 12,
            $"...the kill is kept at once as the hits gave it, the group not named yet ({first?.Roster.Count(f => !f.Other)} rows)");
        int restated = p.Restated;

        // the group as the game named it after the kill, one member at a time
        var you = new GroupMember(595, "Swoly", "", 0, 0, true);
        var sg = new GroupMember(3666, "Sgysn", "", 0, 0, false);
        var th = new GroupMember(5276, "Thelurion", "", 0, 0, false);
        var co = new GroupMember(3115, "Cornilios", "", 0, 0, false);
        var ti = new GroupMember(12748, "TheTilly", "", 0, 0, false);
        p.Take(new GroupChanged(end.AddSeconds(25), new[] { you }));
        p.Take(new GroupChanged(end.AddSeconds(26), new[] { you, sg }));
        check(kept.Count == 1, $"...a group still coming isn't kept yet ({kept.Count} kept)");
        p.Take(new GroupChanged(end.AddSeconds(49), new[] { you, sg, th }));
        p.Take(new GroupChanged(end.AddSeconds(85), new[] { you, sg, th, co }));
        p.Take(new GroupChanged(end.AddSeconds(87), new[] { you, sg, th, co, ti }));
        var again = kept.Count == 2 ? kept[1] : null;
        var rows = again?.Roster.Where(f => !f.Other).OrderByDescending(f => f.Damage).Select(f => $"{f.Name} {f.Damage / 1e6:0.00}M").ToList() ?? new();
        long servants = summons.Where(x => x.Skill / 1_000_000 == 17).Sum(x => x.Damage), spirit = summons.Where(x => x.Skill / 1_000_000 == 16).Sum(x => x.Damage);
        check(again != null && again.Id == first!.Id
            && again.Roster.Where(f => !f.Other).Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal).SequenceEqual(new[] { "Cornilios", "Sgysn", "Swoly", "TheTilly", "Thelurion" })
            && again.Roster.First(f => f.Name == "Sgysn").Damage == 4_319_291 + servants
            && again.Roster.First(f => f.Name == "Cornilios").Damage == 19_391_553 && again.Uncredited == spirit,
            $"...once the whole group is named the pull is kept again: five rows by name, the Cleric's servants in Sgysn's, the spirit of one of two Spiritmasters in no one's ({string.Join(", ", rows)}; {again?.Uncredited:N0} not credited)");
        check(p.Restated > restated && p.LastEnded is { } le && le.Id == first!.Id && le.Roster.Count(f => !f.Other) == 5 && p.EndedNow(first.Id)?.Roster.Count(f => !f.Other) == 5,
            $"...the result the meter holds takes the names at once ({p.LastEnded?.Roster.Count(f => !f.Other)} rows, re-read {p.EndedNow(first!.Id)?.Roster.Count(f => !f.Other)})");

        // a pull fought with the group known keeps no row of a summon's (none comes: the game credits the owner) and is kept once
        var (q, qk) = (new BossParser(BossBook.Shared) { Quiet = true }, new List<Encounter>());
        q.Ended = qk.Add;
        q.Take(new InstanceEntered(t, ContentKind.Transcendence, "Submerged Life Temple", 1));
        q.Take(new GroupChanged(t, new[] { you, sg, th, co, ti }));
        q.Take(new BossEngaged(b0, "Deep Sea Pydeon", Boss));
        foreach (var (id, dmg, skill) in members) q.Take(new DamageDealt(b0.AddSeconds(1), id, Boss, dmg, "", id == 595, Skill: skill, Hits: 1));
        q.Take(new BossEnded(b0.AddSeconds(30), Boss, BossOutcome.Kill));
        q.Take(new GroupChanged(b0.AddSeconds(60), new[] { you, sg, th, co, ti }));
        check(qk.Count == 1 && qk[0].Roster.Count(f => !f.Other) == 5, $"...a pull fought with the group known is kept once, as it was ({qk.Count} kept)");
    }
}
