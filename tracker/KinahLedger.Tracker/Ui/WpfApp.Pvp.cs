using System.IO;
using System.Windows;
using System.Windows.Media;
using KinahLedger.Packets;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

/// <summary>
/// ui-shot --parser pvp: the PvP panel (Parser/PvpKills.cs) in every meter look, compact and expanded (pvp/ui-pvp-LOOK.png,
/// ui-pvp-LOOK-compact.png), gone while its list is empty and back with the first kill (ui-pvp-gone-*.png, ShotPvpGone), and a row's skills card
/// (ui-pvp-card*.png). Each frame's spill and cut-off figures go to pvp/spill.txt. The kills are a made-up sample run through
/// the panel's own rules (PvpSample); nothing is tracked, saved or sent.
/// </summary>
public static partial class WpfApp
{
    /// <summary>
    /// Five kills through the real rules, newest first: a kill of Kaelith (your hits over 14 s), an assist on Veyra that Tilly
    /// landed (your hits 6 s before), a kill of Morrigan (a longer fight), an assist on Doran that Brakk landed, a kill of
    /// Seraphine; then your death at Nyx's hand (the "Killed by" row). Combat Power known for Kaelith, Veyra, Doran and Nyx,
    /// not for Morrigan and Seraphine. Your class is a Templar's, so the skills are named.
    /// </summary>
    internal static PvpKills PvpSample(DateTime now, bool death = true)
    {
        var cps = new Dictionary<string, long> { ["Kaelith"] = 178_340, ["Veyra"] = 142_960, ["Doran"] = 96_410, ["Nyx"] = 231_550 };
        var p = new PvpKills { Self = () => ("", "Templar"), Place = "Abyss", CpOf = (_, n) => cps.TryGetValue(n, out var v) ? v : 0 };
        var rnd = new Random(7);
        int[] skills = { 12090000, 12040000, 12100000, 12010000, 12060003 };
        void Fight(uint victim, string name, DateTime end, int seconds, int hitsEach, int lo, int hi)
        {
            for (int s = 0; s < seconds; s++)
                for (int k = 0; k < hitsEach; k++)
                {
                    int sk = skills[(s + k) % skills.Length];
                    p.Take(new FightEvent(end.AddSeconds(-seconds + s + k * 0.3), FightKind.Hit, FightFlags.VictimPlayer | FightFlags.VictimEnemy, victim, 1, (uint)sk, rnd.Next(lo, hi), 0, name, ""));
                }
        }
        var t5 = now.AddMinutes(-14); Fight(3005, "Seraphine", t5, 22, 2, 9_000, 21_000);
        p.Take(new FightEvent(t5, FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 3005, 1, 0, 0, 0, "Seraphine", ""));
        var t4 = now.AddMinutes(-9); Fight(3004, "Doran", t4.AddSeconds(-3), 9, 1, 7_000, 15_000);
        p.Take(new FightEvent(t4, FightKind.Kill, FightFlags.OtherKiller | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 3004, 4005, 0, 0, 0, "Doran", "Brakk"));
        var t3 = now.AddMinutes(-6); Fight(3003, "Morrigan", t3, 38, 2, 9_000, 26_000);
        p.Take(new FightEvent(t3, FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 3003, 1, 0, 0, 0, "Morrigan", ""));
        var t2 = now.AddMinutes(-2); Fight(3002, "Veyra", t2.AddSeconds(-6), 7, 1, 8_000, 19_000);
        p.Take(new FightEvent(t2, FightKind.Kill, FightFlags.OtherKiller | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 3002, 4004, 0, 0, 0, "Veyra", "Tilly"));
        var t1 = now.AddSeconds(-20); Fight(3001, "Kaelith", t1, 14, 2, 10_000, 24_000);
        p.Take(new FightEvent(t1, FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 3001, 1, 0, 0, 0, "Kaelith", ""));
        if (!death) return p;
        var t0 = now.AddSeconds(-6); Fight(3006, "Nyx", t0.AddSeconds(-1), 5, 1, 8_000, 18_000);
        p.Take(new FightEvent(t0, FightKind.Kill, FightFlags.VictimMe | FightFlags.VictimPlayer, 1, 3006, 0, 0, 0, "", "Nyx"));
        return p;
    }

    /// <summary>
    /// ui-shot --parser pvp with KL_PVP_REPLAY=a.pcapng,b.pcapng and KL_PVP_AT=13:23:30,13:40:00 (local times): the panel as a
    /// recording's own fight events, through the decoder and the panel's rules, left it at each of those times (pvp/ui-pvp-replay-
    /// HHmmss-LOOK.png in the Parser's own look and Modern Glass, and replay.txt with each row's name, word and Combat Power).
    /// Needs the decoder (klnet.dll beside the exe).
    /// </summary>
    static bool ShotPvpReplay(string sub)
    {
        var files = (Environment.GetEnvironmentVariable("KL_PVP_REPLAY") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0) return false;
        var ev = PacketTests.Decode(files).Select(x => x.Ev).OfType<FightEvent>().OrderBy(f => f.At).ToList();
        var day = ev.Count > 0 ? ev[0].At.ToLocalTime().Date : DateTime.Today;
        var ats = (Environment.GetEnvironmentVariable("KL_PVP_AT") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => TimeSpan.TryParse(s, out var ts) ? (DateTime?)DateTime.SpecifyKind(day + ts, DateTimeKind.Local).ToUniversalTime() : null).OfType<DateTime>().ToList();
        if (ats.Count == 0 && ev.Count > 0) ats.Add(ev[^1].At.AddSeconds(1));
        var lines = new List<string> { $"{files.Length} files, {ev.Count} fight events (decoder {NativeDecoder.Version})" };
        // every kill of a player's, death at a player's hand and other-faction death by another's hand, with the CP it carried
        foreach (var f in ev.Where(f => f.Kind == FightKind.Kill && (f.Flags.HasFlag(FightFlags.VictimMe) ? f.KillerName.Length > 0
            : f.Flags.HasFlag(FightFlags.VictimPlayer) && (f.Flags.HasFlag(FightFlags.Mine) || f.Flags.HasFlag(FightFlags.OtherKiller) && f.Flags.HasFlag(FightFlags.VictimEnemy)))))
            lines.Add(f.Flags.HasFlag(FightFlags.VictimMe) ? $"  {f.At.ToLocalTime():MM-dd HH:mm:ss} died to {f.KillerName}, cp {f.KillerCp:N0}"
                : $"  {f.At.ToLocalTime():MM-dd HH:mm:ss} {(f.Flags.HasFlag(FightFlags.Mine) ? "killed" : $"{(f.KillerName.Length > 0 ? f.KillerName : "a monster or object")} killed")} {f.VictimName}, cp {f.VictimCp:N0}");
        // the hits the panel's damage comes from (FightKind.Hit), by target, and each kill's victim id beside them
        var hitsBy = ev.Where(f => f.Kind == FightKind.Hit).GroupBy(f => f.VictimId).ToList();
        lines.Add($"hits: {hitsBy.Sum(g => g.Count())} on {hitsBy.Count} targets" + string.Concat(hitsBy.OrderByDescending(g => g.Count()).Take(8).Select(g => $"; id {g.Key} x{g.Count()} {g.Sum(h => h.Delta):N0} '{g.First().VictimName}' {g.First().Flags}")));
        foreach (var f in ev.Where(f => f.Kind == FightKind.Kill && f.Flags.HasFlag(FightFlags.VictimPlayer)))
            lines.Add($"  kill {f.At.ToLocalTime():HH:mm:ss} victim id {f.VictimId} '{f.VictimName}' killer id {f.KillerId} '{f.KillerName}' {f.Flags}");
        bool exp0 = ParserRows.ExpandedPref, still0 = Motion.Still;
        double width0 = HudStackLook.FightWidth;
        try
        {
            Motion.Still = true;
            foreach (var at in ats)
            {
                var p = new PvpKills { Self = () => ("", ""), Place = "Abyss" };
                foreach (var f in ev.TakeWhile(f => f.At <= at)) p.Take(f);
                var board = p.Board(at);
                string stamp = at.ToLocalTime().ToString("HHmmss");
                lines.Add($"at {at.ToLocalTime():HH:mm:ss}:");
                foreach (var k in board.Pvp ?? new List<PvpKill>())
                    lines.Add($"  {k.At.ToLocalTime():HH:mm:ss} {(k.Death ? "Killed by " : "")}{k.Name}  {Encounter.PvpWord(k)}  damage {k.Damage:N0}  \"{Encounter.PvpBy(k)}\"  cp {k.Cp:N0}");
                foreach (var look in new[] { ParserPrefs.StandardLook, HudThemes.ModernGlass })
                    foreach (var expanded in new[] { true, false })
                    {
                        ParserRows.ExpandedPref = expanded; HudStackLook.FightWidth = width0 + (expanded ? 70 : 0);
                        var name = $"ui-pvp-replay-{stamp}-{look}{(expanded ? "" : "-compact")}.png";
                        Save(PvpFrame(board, at, look, sub, name), Path.Combine(sub, name), 0, ShotGround);
                    }
            }
        }
        finally { Motion.Still = still0; ParserRows.ExpandedPref = exp0; HudStackLook.FightWidth = width0; }
        File.WriteAllLines(Path.Combine(sub, "replay.txt"), lines);
        foreach (var l in lines) Console.WriteLine(l);
        Console.WriteLine($"wrote {Path.GetFullPath(sub)}");
        return true;
    }

    static void ShotPvp(string dir, MainWindow w)
    {
        var now = new DateTime(2026, 11, 20, 21, 30, 0, DateTimeKind.Utc);
        string sub = Path.Combine(dir, "pvp");
        Directory.CreateDirectory(sub);
        if (ShotPvpReplay(sub)) return;
        try { File.Delete(Path.Combine(sub, "spill.txt")); } catch (IOException) { }
        var board = PvpSample(now).Board(now);
        bool still0 = Motion.Still, exp0 = ParserRows.ExpandedPref;
        double width0 = HudStackLook.FightWidth;
        var only = (Environment.GetEnvironmentVariable("KL_THEME_LOOK") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        try
        {
            Motion.Still = true;
            foreach (var look in MeterLooks.Where(l => only.Length == 0 || only.Contains(l)))
            {
                foreach (var expanded in new[] { true, false })
                {
                    ParserRows.ExpandedPref = expanded; HudStackLook.FightWidth = width0 + (expanded ? 70 : 0);
                    var name = $"ui-pvp-{look}{(expanded ? "" : "-compact")}.png";
                    var shot = PvpFrame(board, now, look, sub, name);
                    Save(shot, Path.Combine(sub, name), 0, ShotGround);
                }
            }
            ParserRows.ExpandedPref = exp0; HudStackLook.FightWidth = width0;
            ShotPvpGone(w, sub, now);
            // a row's skills card: the Parser's own, and a theme's (Modern Glass, the default look)
            var f = board.Roster[0];
            if (ParserRows.HoverCard(board, f, now) is { } card) Save(card, Path.Combine(sub, "ui-pvp-card.png"), 0, ShotGround);
            if (HudThemes.Make(HudThemes.ModernGlass, true) is IThemeCard tc && MemberCard.Of(board, f, now) is { } mc) Save(tc.DrawCard(mc), Path.Combine(sub, "ui-pvp-card-glass.png"), 0, ShotGround);
            var assist = board.Roster[1];
            if (ParserRows.HoverCard(board, assist, now) is { } card2) Save(card2, Path.Combine(sub, "ui-pvp-card-assist.png"), 0, ShotGround);
            if (ParserRows.HoverCard(board, board.Roster[^1], now) is { } card3) Save(card3, Path.Combine(sub, "ui-pvp-card-death.png"), 0, ShotGround);
        }
        finally { Motion.Still = still0; ParserRows.ExpandedPref = exp0; HudStackLook.FightWidth = width0; }
        Console.WriteLine($"wrote {Path.GetFullPath(sub)}");
    }

    /// <summary>
    /// Steven, 2026-12-03: "instead of just being empty if theres nothing it can disappear": the Kinah overlay with the meter
    /// inside it (Settings › DPS meter › In the Kinah overlay) through the window's own rule (MainWindow.WithPvp, Always on):
    /// ui-pvp-gone-plain.png never had the panel, ui-pvp-gone-panel.png has kills on it, ui-pvp-gone-left.png is the same
    /// overlay after leaving the place (the list emptied: the panel goes, no strip left where it was, the same height as
    /// plain), ui-pvp-gone-first.png the first kill after, back. ui-pvp-gone-first-own.png: that first kill in the Parser's own
    /// window (two windows, the default; with nothing on the list that window is not shown at all). The heights go to the console.
    /// </summary>
    static void ShotPvpGone(MainWindow w, string sub, DateTime now)
    {
        var src0 = w.PvpSourceForTest; bool on0 = w.PvpPanelForTest;
        var kinah = w.HudValues.ToDictionary(kv => kv.Key, kv => kv.Value);
        var always = new Encounter { Mode = "fight", Kind = "Abyss", Start = now, End = now, LastAt = now, Waiting = true, Always = true };
        HudWindow? h = null;
        try
        {
            w.PvpPanelForTest = true;
            double Height(HudWindow hw, Encounter? e, string file)
            {
                hw.ShowParser(e, now, e?.ModeKind ?? ParserMode.Fights, details: false);
                DoEvents(); hw.UpdateLayout(); DoEvents();
                var root = (FrameworkElement)hw.Content;
                Save(root, Path.Combine(sub, file), 0, ShotGround);
                return root.ActualHeight;
            }
            h = new HudWindow(null, HudLooks.Strip, still: true) { Left = -12000, Top = -12000, ShowActivated = false };
            h.Update(kinah);
            h.Show(); DoEvents();
            var empty0 = new PvpKills { Place = "Abyss" };
            w.PvpSourceForTest = (empty0, true);
            double plain = Height(h, w.WithPvp(always, now), "ui-pvp-gone-plain.png");
            var kills = PvpSample(now);
            w.PvpSourceForTest = (kills, true);
            double panel = Height(h, w.WithPvp(always, now), "ui-pvp-gone-panel.png");
            kills.Clear(now.AddSeconds(1));   // left the place (TrackerSession.MoveTo)
            var shownLeft = w.WithPvp(always, now);
            double left = Height(h, shownLeft, "ui-pvp-gone-left.png");
            var fresh = new PvpKills { Self = () => ("", "Templar"), Place = "Abyss" };
            w.PvpSourceForTest = (fresh, true);
            fresh.Take(new FightEvent(now.AddSeconds(-9), FightKind.Hit, FightFlags.VictimPlayer | FightFlags.VictimEnemy, 931, 1, 12010000, 24_310, 0, "Orrin", ""));
            fresh.Take(new FightEvent(now.AddSeconds(-6), FightKind.Hit, FightFlags.VictimPlayer | FightFlags.VictimEnemy, 931, 1, 12090000, 31_870, 0, "Orrin", ""));
            fresh.Take(new FightEvent(now.AddSeconds(-5), FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 931, 1, 0, 0, 0, "Orrin", ""));
            var firstShown = w.WithPvp(always, now);
            double first = Height(h, firstShown, "ui-pvp-gone-first.png");
            if (firstShown != null)
            {
                ParserRows.ExpandedPref = true;
                Save(PvpFrame(firstShown, now, ParserPrefs.StandardLook, sub, "ui-pvp-gone-first-own.png"), Path.Combine(sub, "ui-pvp-gone-first-own.png"), 0, ShotGround);
            }
            Console.WriteLine($"PvP panel gone and back, the Kinah overlay's height: plain {plain:0}, with the panel {panel:0}, after leaving {left:0} ({(shownLeft == null ? "nothing shown" : "SHOWN")}{(Math.Abs(left - plain) < 0.5 ? ", no gap" : ", GAP " + (left - plain).ToString("0"))}), first kill {first:0} ({(firstShown?.Pvp?.Count > 0 ? "panel back" : "NOT BACK")})");
        }
        finally { h?.Close(); w.PvpSourceForTest = src0; w.PvpPanelForTest = on0; }
    }

    /// <summary>
    /// options-test (KL_OPTIONS_ONLY=pvp alone): the PvP panel in every meter look, compact and expanded: five rows newest
    /// first, each with its name, its damage, Kill or Assist (an assist's "by Tilly", never as Combat Power), no group DPS
    /// and no clock, nothing spilled or cut; a row's skills card is your fight with that player; and when the window shows it
    /// (in PvP with the switch on, not over a boss pull, before a kill only where the meter shows anyway).
    /// </summary>
    static void PvpChecks(MainWindow w, Action<bool, string> check)
    {
        var now = new DateTime(2026, 11, 20, 21, 30, 0, DateTimeKind.Utc);
        var kills = PvpSample(now);
        var board = kills.Board(now);
        var last = kills.Last;
        check(last.Select(k => k.Name).SequenceEqual(new[] { "Kaelith", "Veyra", "Morrigan", "Doran", "Seraphine" }) && last[1] is { Assist: true, Killer: "Tilly" } && last[3] is { Assist: true, Killer: "Brakk" } && last.All(k => k.Damage > 0),
            $"PvP panel sample: the last five, Kaelith, Veyra (assist, Tilly's kill), Morrigan, Doran (Brakk's), Seraphine, each with damage ({string.Join(", ", last.Select(k => $"{k.Name} {k.Damage:N0}"))})");
        var died = kills.LastDeath;
        check(died is { Name: "Nyx", Cp: 231_550, Death: true } && board.Roster[^1].Class == ClassArt.PvpDeath && board.Roster.Count == 6,
            $"PvP panel sample: then Killed by Nyx (CP {died?.Cp:N0}), the panel's last row ({board.Roster.Count} rows)");
        string killedBy = L.F("Killed by {0}", "Nyx");
        // the CP the panel shows: Kaelith's, Veyra's (with "by Tilly"), Doran's, Nyx's; none for Morrigan or Seraphine
        var cpsShown = board.Pvp!.Where(k => k.Cp > 0).Select(k => Amounts.Meter(k.Cp)).ToList();
        string deathCp = Amounts.Meter(died?.Cp ?? 0);
        var cpGaveWay = new List<string>();
        bool still0 = Motion.Still, exp0 = ParserRows.ExpandedPref;
        double width0 = HudStackLook.FightWidth;
        var wrong = new List<string>();
        int looks = 0;
        try
        {
            Motion.Still = true;
            foreach (var look in MeterLooks)
                foreach (var expanded in new[] { true, false })
                {
                    ParserRows.ExpandedPref = expanded; HudStackLook.FightWidth = width0 + (expanded ? 70 : 0);
                    Motion.ForgetFigures();
                    var o = new ParserOverlay(still: true) { Left = -12000, Top = -12000, Mode = ParserMode.Fights, ShowActivated = false };
                    if (look != ParserPrefs.StandardLook) o.Look = look;
                    o.Draw(board, now);
                    o.Show(); DoEvents();
                    var root = (FrameworkElement)o.Content;
                    var texts = new List<(string S, double Y)>();
                    void Walk(DependencyObject d)
                    {
                        if (d is UIElement u && !u.IsVisible) return;
                        if (d is System.Windows.Controls.TextBlock t && System.Text.RegularExpressions.Regex.Replace(BlockText(t), @"\p{Cf}", "").Trim() is { Length: > 0 } s && t.ActualWidth > 0) texts.Add((s, t.TranslatePoint(new Point(0, 0), root).Y));
                        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
                    }
                    Walk(root);
                    string tag = look + (expanded ? "" : " compact");
                    bool Has(string s) => texts.Any(x => x.S.Contains(s, StringComparison.OrdinalIgnoreCase));
                    double YOf(string s) => texts.Where(x => x.S.Contains(s, StringComparison.OrdinalIgnoreCase)).Select(x => x.Y).DefaultIfEmpty(double.NaN).Min();
                    var miss = new List<string>();
                    // compact: the five rows are the last four kills and the Killed by row (its row is always shown)
                    var shown = expanded ? last : last.Take(ParserRows.CompactRows - 1).ToList();
                    foreach (var k in shown)
                    {
                        if (!Has(k.Name)) miss.Add(k.Name);
                        if (!Has(Encounter.PvpFigure(k))) miss.Add(Encounter.PvpFigure(k));
                    }
                    if (!Has("Kill")) miss.Add("Kill");
                    if (!Has("Assist")) miss.Add("Assist");
                    if (!Has("by Tilly")) miss.Add("by Tilly");
                    if (!Has(killedBy)) miss.Add(killedBy);
                    if (!Has(L.T("Died"))) miss.Add("Died");
                    // a crowded row drops its CP before its name is cut (the meter's rule since 0.10.132): the Killed by row's long
                    // name can leave no room for the killer's CP in a narrow look; noted, failed only if it is more than a few
                    foreach (var cp in cpsShown.Where(x => x != deathCp)) if (!Has(cp)) miss.Add(cp);
                    if (!Has(deathCp)) cpGaveWay.Add(tag);
                    for (int i = 1; i < shown.Count; i++) if (!(YOf(shown[i - 1].Name) < YOf(shown[i].Name))) { miss.Add("newest first"); break; }
                    if (!(YOf(killedBy) > YOf(shown[^1].Name))) miss.Add("Killed by last");
                    if (texts.Any(x => x.S.Contains("Morrigan", StringComparison.OrdinalIgnoreCase) && x.S.Contains(L.T("CP"), StringComparison.Ordinal))) miss.Add("Morrigan's unknown CP shown");
                    if (texts.Any(x => x.S.Contains("Group DPS", StringComparison.OrdinalIgnoreCase) || x.S.Contains("Uptime", StringComparison.OrdinalIgnoreCase))) miss.Add("no group DPS");
                    if (texts.Any(x => x.S.Contains("CP by", StringComparison.OrdinalIgnoreCase) || x.S.Equals("CP", StringComparison.OrdinalIgnoreCase))) miss.Add("no CP word");
                    if (texts.Any(x => System.Text.RegularExpressions.Regex.IsMatch(x.S, @"(^|\s|T\+)\d{1,2}:\d\d(\s|$)"))) miss.Add("no clock");
                    var spill = Spill(root);
                    var cut = CutOffs(root);
                    if (spill.Length > 0) miss.Add("spill " + spill);
                    if (cut.Count > 0) miss.Add("cut " + string.Join("; ", cut.Take(2)));
                    if (miss.Count > 0) wrong.Add($"{tag}: {string.Join(", ", miss)}");
                    looks++;
                    o.Close();
                }
        }
        finally { Motion.Still = still0; ParserRows.ExpandedPref = exp0; HudStackLook.FightWidth = width0; }
        check(looks >= 40 && wrong.Count == 0 && cpGaveWay.Count * 10 <= looks, $"PvP panel in every meter look, compact and expanded ({looks} drawn): names newest first, damage, Kill/Assist, by Tilly, CP where known, Killed by Nyx last, no group DPS, no CP word, no clock, nothing spilled or cut{(cpGaveWay.Count > 0 ? $"; the killer's CP gave way to the name in {cpGaveWay.Count} ({string.Join(", ", cpGaveWay)})" : "")}{(wrong.Count > 0 ? ":\n        " + string.Join("\n        ", wrong.Take(12)) : "")}");

        // a row's skills card: your fight with that player (your damage on them by skill)
        var row = board.Roster[0];
        var card = ParserRows.HoverCard(board, row, now);
        var cardTexts = card == null ? new List<string>() : FindTexts(card).Select(BlockText).ToList();
        var fight = last[0].Fight;
        var top = fight.AbilityRows(fight.You!).First();
        string topName = KinahLedger.Parser.Abilities.Name(top.Skill, "Templar");
        check(card != null && cardTexts.Any(s => s.Contains(Amounts.Short(last[0].Damage))) && cardTexts.Any(s => s.Contains(topName)),
            $"PvP panel: a row's skills card is your fight with that player: {Amounts.Short(last[0].Damage)} and its top skill {topName} ({string.Join(" | ", cardTexts.Take(8))})");
        check(MemberCard.Of(board, row, now) is { Abilities.Count: > 0 } mcard && mcard.Damage == Amounts.Short(last[0].Damage), "...a theme's card the same figures");

        // when the window shows it
        var pvp0 = w.PvpSourceForTest; bool on0 = w.PvpPanelForTest;
        try
        {
            w.PvpPanelForTest = true;
            w.PvpSourceForTest = (kills, true);
            check(w.PvpBoard(null, now) is { Pvp.Count: 6 }, "PvP panel: in PvP with the switch on the meter is the panel, the last five and Killed by");
            var pull = new Encounter { Mode = "boss", Boss = "Abyss Guardian", Kind = "World boss", Start = now, LastAt = now, HasDamage = true };
            check(w.PvpBoard(pull, now) == null, "...a boss pull there keeps the DPS meter");
            var world = new Encounter { Mode = "fight", Kind = "Abyss", Start = now, LastAt = now, HasDamage = true };
            check(w.PvpBoard(world, now) is { Pvp: not null }, "...an Abyss fight (players or monsters) is the panel's place");
            w.PvpSourceForTest = (kills, false);
            check(w.PvpBoard(world, now) == null, "...out of PvP, the DPS meter");
            // before a kill (Steven, 2026-12-03: "instead of just being empty if theres nothing it can disappear"): no panel and no
            // meter in its place, Always on's waiting meter included; a boss pull there still shows; the first kill brings it up
            var fresh = new PvpKills();
            w.PvpSourceForTest = (fresh, true);
            var always = new Encounter { Mode = "fight", Kind = "Abyss", Start = now, End = now, LastAt = now, Waiting = true, Always = true };
            bool gone = w.WithPvp(null, now) == null && w.WithPvp(world, now) == null && w.WithPvp(always, now) == null && w.PvpBoard(world, now) == null;
            bool bossKept = ReferenceEquals(w.WithPvp(pull, now), pull);
            fresh.Take(new FightEvent(now.AddSeconds(-5), FightKind.Hit, FightFlags.VictimPlayer | FightFlags.VictimEnemy, 931, 1, 12010000, 22_000, 0, "Orrin", ""));
            fresh.Take(new FightEvent(now.AddSeconds(-4), FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 931, 1, 0, 0, 0, "Orrin", ""));
            bool first = w.WithPvp(always, now) is { Waiting: false, Pvp: { } up } && up.Any(k => k.Name == "Orrin" && !k.Death) && w.WithPvp(null, now) is { Pvp: not null };
            check(gone && bossKept && first, $"...with nothing on its list the meter disappears (Always on too), a boss pull still shows, the first kill brings the panel up ({gone}, {bossKept}, {first})");
            // back in the place after leaving it (Steven, 2026-12-02: "LEAVING AND COMING BACK TO THE ZONE STARTS IT ANEW"):
            // the list the session emptied is gone from the screen, none of the old rows
            var left = PvpSample(now);
            w.PvpSourceForTest = (left, true);
            bool before = w.PvpBoard(null, now) is { Pvp.Count: > 0 };
            left.Clear(now.AddSeconds(1));
            check(before && w.WithPvp(null, now) == null && w.WithPvp(always, now) == null, "...back after leaving the place: the old kills gone and the panel with them");
            // Steven, 2026-12-03: "it only reappears when u ... get another pvp kill/ killed": a kill from the last visit that comes
            // late keeps it away; being killed now brings it back, the "Killed by" row alone, none of the old rows
            left.Take(new FightEvent(now.AddSeconds(-30), FightKind.Hit, FightFlags.VictimPlayer | FightFlags.VictimEnemy, 941, 1, 12010000, 18_000, 0, "Quill", ""));
            left.Take(new FightEvent(now.AddSeconds(-29), FightKind.Kill, FightFlags.Mine | FightFlags.VictimPlayer | FightFlags.VictimEnemy, 941, 1, 0, 0, 0, "Quill", ""));
            bool lateKept = w.WithPvp(always, now) == null && left.Empty;
            left.Take(new FightEvent(now.AddSeconds(4), FightKind.Kill, FightFlags.VictimMe | FightFlags.VictimPlayer, 1, 3010, 0, 0, 0, "", "Rook"));
            bool killedBack = w.WithPvp(always, now.AddSeconds(5)) is { Waiting: false, Pvp: { } dr } && dr.Count == 1 && dr[0] is { Death: true, Name: "Rook" };
            check(lateKept && killedBack, $"...only a new kill or a new death brings it back: a late kill from the last visit does not ({lateKept}), being killed does, Killed by alone ({killedBack})");
            w.PvpSourceForTest = (kills, true); w.PvpPanelForTest = false;
            check(w.PvpBoard(null, now) == null, "...Settings › DPS meter › More › PvP kills in PvP off: the DPS meter");
        }
        finally { w.PvpSourceForTest = pvp0; w.PvpPanelForTest = on0; }
    }

    /// <summary>The panel in one look of the Parser's own window, still: the picture, its window closed; its spill noted.</summary>
    static FrameworkElement PvpFrame(Encounter e, DateTime at, string look, string dir, string name)
    {
        Motion.ForgetFigures();
        var o = new ParserOverlay(still: true) { Left = -12000, Top = -12000, Mode = ParserMode.Fights };
        if (look != ParserPrefs.StandardLook) o.Look = look;
        o.Draw(e, at);
        o.Show(); DoEvents();
        SpillNote(dir, name, (FrameworkElement)o.Content);
        var shot = Snapshot((FrameworkElement)o.Content);
        o.Close();
        return shot;
    }
}
