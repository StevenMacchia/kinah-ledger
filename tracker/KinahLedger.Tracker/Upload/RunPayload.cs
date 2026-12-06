using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KinahLedger.Data;
using KinahLedger.Session;
using L = KinahLedger.Ui.L;

namespace KinahLedger.Upload;

/// <summary>A random ID per install, used only so the site can drop duplicate or spam uploads. `reset-id` replaces it.</summary>
public static class InstallId
{
    static string PathFor()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinahLedger");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "install.id");
    }

    public static string Get()
    {
        var p = PathFor();
        if (File.Exists(p)) { var v = File.ReadAllText(p).Trim(); if (v.Length >= 16) return v; }
        var id = Guid.NewGuid().ToString("N");
        File.WriteAllText(p, id);
        return id;
    }

    public static void Reset() { var p = PathFor(); if (File.Exists(p)) File.Delete(p); }

    /// <summary>
    /// A short form of the install ID a player can paste into their profile on the site, so this PC's runs show up there.
    /// Optional: without it runs stay anonymous. It says nothing about who the player is.
    /// </summary>
    public static string LinkCode() { var id = Get(); return $"KL-{id.Substring(0, 4).ToUpperInvariant()}-{id.Substring(4, 2).ToUpperInvariant()}"; }
}

/// <summary>
/// Exactly what leaves the PC when a run is shared: the server it was played on (as chosen in the window, so the site
/// can keep drops per server) and the totals the public tables need. No account, level, chat text or screenshots.
/// Since 0.10.55 the character it was played on (<see cref="CharacterPayload"/>: its slot and its name), which only the
/// profile it is linked to shows. Since 0.7: the change in the Kinah balance over the run (rounded, never the balance
/// itself) and craft and enchant outcome counts. Since 0.7.2: the expedition and event runs that finished meanwhile
/// (area, length, Kinah, kills, tradeable items), each sent once. Since 2026-11-15, only with Options › Sharing › Show my
/// boss bests on my kinahledger.com profile on (off by default): the player's own best boss kills (<see cref="BossBestPayload"/>),
/// never another player's numbers.
/// </summary>
public sealed record RunPayload(
    string app,
    string region,
    string server_key,
    string activity,
    string kind,
    string? zone,
    string gear,
    int minutes,
    int kills,
    int nodes,
    long kinah,
    long kinah_bound,
    Dictionary<string, int> items,
    Dictionary<string, int> items_bound,
    Dictionary<string, int> pets,
    Dictionary<string, ZoneRun> zones,
    string install,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? kinah_net = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OddsPayload? odds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<MobRun>? mobs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<InstanceRunPayload>? instance_runs = null,
    // since 0.8.12: max(K, G) / (K + G) over the distinct minutes with a kill (K) and with a gather (G), rounded to 0.05;
    // the site leaves runs under 0.8 out of its per-hour figures (farming and gathering at once). Absent with neither
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? focus = null,
    // since 0.8.24: true on a send that carries only finished expedition, Transcendence and event runs, sent the moment
    // each ends; it holds no farming (no minutes, zones, kills or Kinah), so the site files only the runs
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? runs_only = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<QuestDonePayload>? quests = null,
    // since 0.10.55: which of the player's characters ran it (CharacterPayload), so the profile on the site can show each
    // apart; absent before the first character was seen. A site from before ignores it
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CharacterPayload? character = null,
    // since 0.10.79: what the Abyss paid and cost (SessionEngine: Abyss Points, Rank Points earned and lost on deaths), and
    // the kills split into players and monsters with the deaths beside them (0.10.72), so the profile can show them. Each
    // is absent when zero; a site from before ignores them
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? abyss_points = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? rank_points = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? rank_lost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? pvp_kills = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? mob_kills = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? deaths = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? deaths_pvp = null,
    // since 2026-11-15, opt-in (Options › Sharing › Show my boss bests on my kinahledger.com profile, off by default): the
    // player's OWN best kill per boss and their last pull of it, for the character in `character` (BossBests.cs). Never
    // anything about the rest of the group. Absent unless the switch is on and the list changed; [] once after it goes off
    // (the site then forgets them). A site from before ignores it
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<BossBestPayload>? boss_bests = null)
{
    static long? Nz(long v) => v > 0 ? v : null;
    static int? Nz(int v) => v > 0 ? v : null;
    /// <summary>The completed quests the next batch should carry (the window keeps them, Ui/MainWindow.QuestsPage.cs); null for none or with quests off.</summary>
    public static Func<List<QuestDonePayload>?>? QuestsPending { get; set; }
    /// <summary>A batch the site took, with the character it was sent for (its slot, null before any was seen) and the quests it carried: the window marks them sent in that character's log.</summary>
    public static Action<string?, List<QuestDonePayload>>? QuestsCarried { get; set; }
    /// <summary>Another character's waiting quests, the oldest first, with its own server's label (Session/QuestBacklog.cs); null when none waits, in a render or with quests off.</summary>
    public static Func<(CharacterPayload Who, string Server, List<QuestDonePayload> Quests)?>? QuestsBacklog { get; set; }

    /// <summary>
    /// The quests of a character not played now, on their own and under that character (2026-11-17: the alts' backlog waited
    /// until each was played again). No runs, no boss bests: those are the current character's.
    /// </summary>
    public static RunPayload QuestsFor(string region, string server, CharacterPayload who, List<QuestDonePayload> quests) =>
        new(AppVersion, region, ServerKeys.Build(region, server), "Runs", "Expedition", null, Gear,
            0, 0, 0, 0, 0, new(), new(), new(), new(), InstallId.Get(), instance_runs: new(), runs_only: true, character: who, quests: quests);

    /// <summary>
    /// A send of finished runs alone, with no farming in it (RunSync), and the completed quests waiting (Steven, 2026-11-16:
    /// "Quests are completely broken": they rode only with farming, so a day of dungeons sent none; 1,716 waited). With no
    /// runs it is the quests' own send (TrackerSession.SendQuestsAsync).
    /// </summary>
    public static RunPayload RunsOnly(string region, string server, ItemDictionary? dict, List<InstanceRunPayload> runs)
    {
        var who = CharacterPayload.Now();
        return new(AppVersion, region, ServerKeys.Build(region, server), "Runs", runs.Count > 0 ? runs[0].kind : "Expedition", null, Gear,
            0, 0, 0, 0, 0, new(), new(), new(), new(), InstallId.Get(), instance_runs: runs, runs_only: true, character: who, quests: QuestsPending?.Invoke(),
            boss_bests: BossBests.Pending(who?.id ?? "", DateTime.UtcNow));
    }

    /// <summary>The site keeps this many completed quests a batch (quests.maxPerUpload); a batch carries no more, so none is marked sent that wasn't kept.</summary>
    public const int QuestsMaxPerUpload = 50;

    /// <summary>A batch the site took: the quests it carried are marked sent (every kind of send, not the farming one alone).</summary>
    public static void Took(RunPayload p) { if (p.quests is { Count: > 0 } q) QuestsCarried?.Invoke(p.character?.id, q); }

    /// <summary>The gear the runs are shared under: "gs:1400-1599" from the player's gear score (Options), "unknown" until it is set (Data.GearScore).</summary>
    public static string Gear { get; set; } = "unknown";

    public static string AppVersion => typeof(RunPayload).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    /// <summary>Most keys per odds map, as the site accepts them; the most-tried recipes and steps are kept.</summary>
    public const int MaxOddsKeys = 100;
    /// <summary>Most enemies per run, as the site accepts them; the ones that paid the most Kinah are kept.</summary>
    public const int MaxMobs = 60;

    /// <param name="region">The chosen server's region key ("na_e"); the settings' region when none was chosen.</param>
    /// <param name="server">The chosen server's label ("Siel (Elyos)"); empty files the run under the region alone.</param>
    /// <param name="instances">Expedition and event runs that finished while this run or chunk counted (InstanceLog.TakeUnshared).</param>
    public static RunPayload Build(SessionEngine s, Settings cfg, string kind, string activity, string region, string server, ItemDictionary? dict = null, IEnumerable<InstanceRun>? instances = null)
    {
        var zones = Shareable(s.ZoneSnapshot());
        var main = zones.Where(kv => kv.Key != SessionEngine.UnknownZone).OrderByDescending(kv => kv.Value.Seconds).Select(kv => kv.Key).FirstOrDefault();
        long? net = s.NetKinah is long n && s.Elapsed.TotalMinutes >= 5 ? RoundNet(n) : null;
        string Key(long id) => dict?.KeyOf(id) ?? id.ToString();
        // a drop the player flagged "Something looks wrong" never leaves this PC, in any list
        bool Off(long id) => KinahLedger.Session.ReportedDrops.Has(s.ItemName(id));
        bool Bound(long id) => dict?.BoundId(id) == true;
        int Flagged(SessionEngine.ZoneStats z) => z.Items.Where(x => Off(x.Key)).Sum(x => x.Value) + z.ItemsBound.Where(x => Off(x.Key)).Sum(x => x.Value);
        var quests = QuestsPending?.Invoke();
        var who = CharacterPayload.Now();
        return new(
            AppVersion,
            region,
            ServerKeys.Build(region, server),
            activity,
            kind,
            main,
            Gear,
            // farming minutes, not wall minutes: time within a minute of a loot, kill or gather line. The site's per-hour
            // rates divide by this; drop rates per kill and per attempt don't depend on it. At least one minute once anything happened.
            Math.Max(s.Events > 0 ? 1 : 0, (int)Math.Round(s.Active.TotalMinutes)),
            s.Kills,
            s.Nodes,
            s.Kinah,
            s.KinahBound,
            // an item bound by its own id goes with the bound ones however it was counted (gear binds on equip, so a piece
            // with a tradable id is sold like any drop; Steven, 2026-11-17)
            Merge(s.Items, Key, id => Off(id) || Bound(id)),
            Merge(s.ItemsBound, Key, Off, s.Items.Where(x => Bound(x.Key) && !Off(x.Key))),
            s.PetSnapshot(),
            // each zone carries its own items, so the site files them under the zone they dropped in, never all under the main one
            zones.Where(kv => kv.Value.Active >= 30 || kv.Value.Kills > 0 || kv.Value.Pets > 0 || kv.Value.Items.Count > 0 || kv.Value.ItemsBound.Count > 0 || kv.Value.AbyssPoints > 0 || kv.Value.Deaths > 0)
                 .ToDictionary(kv => kv.Key, kv => new ZoneRun((int)Math.Round(kv.Value.Active / 60), kv.Value.Kills, kv.Value.Nodes, kv.Value.Kinah, Math.Max(0, kv.Value.Drops - Flagged(kv.Value)), kv.Value.Pets, kv.Value.PetsByName, Merge(kv.Value.Items, Key, id => Off(id) || Bound(id)), Merge(kv.Value.ItemsBound, Key, Off, kv.Value.Items.Where(x => Bound(x.Key) && !Off(x.Key))),
                     Nz(kv.Value.AbyssPoints), Nz(kv.Value.RankPoints), Nz(kv.Value.RankLost), Nz(kv.Value.PlayerKills), Nz(kv.Value.MonsterKills), Nz(kv.Value.Deaths))),
            InstallId.Get(),
            net,
            OddsPayload.From(s),
            MobRun.From(s, Key, Off),
            InstanceRunPayload.From(instances, Key, Off, Bound),
            s.Focus,
            quests: quests is { Count: > 0 } ? quests : null,
            character: who,
            abyss_points: Nz(s.AbyssPoints), rank_points: Nz(s.RankPoints), rank_lost: Nz(s.RankPointsLost),
            pvp_kills: Nz(s.PlayerKills), mob_kills: Nz(s.MonsterKills), deaths: Nz(s.Deaths), deaths_pvp: Nz(s.DeathsToPlayers),
            boss_bests: BossBests.Pending(who?.id ?? "", DateTime.UtcNow));
    }

    /// <summary>The net is rounded to the nearest 100 so the figure says nothing exact about the player's purse.</summary>
    public static long RoundNet(long n) => (long)Math.Round(n / 100.0, MidpointRounding.AwayFromZero) * 100;

    /// <summary>Counts keyed the way the site reads them; two synthetic IDs that carry the same name add up.</summary>
    static Dictionary<string, int> Merge(Dictionary<long, int> counts, Func<long, string> key, Func<long, bool>? off = null, IEnumerable<KeyValuePair<long, int>>? more = null)
    {
        var d = new Dictionary<string, int>();
        foreach (var (id, n) in more == null ? counts : counts.Concat(more)) { if (off?.Invoke(id) == true) continue; var k = key(id); d[k] = d.GetValueOrDefault(k) + n; }
        return d;
    }

    /// <summary>How an item is keyed in what is shared: its real id, or its name when the name wasn't in the item list (the site resolves either).</summary>
    public static string ItemKey(SessionEngine s, long id) => id > 0 ? id.ToString() : s.ItemName(id);

    static Dictionary<string, int> Keyed(SessionEngine s, Dictionary<long, int> counts)
    {
        var outp = new Dictionary<string, int>();
        foreach (var (id, c) in counts) { var k = ItemKey(s, id); outp[k] = outp.GetValueOrDefault(k) + c; }
        return outp;
    }

    /// <summary>
    /// What leaves this PC names only zones the tracker is sure of: a known name or one with a place word. A label it
    /// read off the minimap title but couldn't verify stays in the window here and is shared as "Unknown zone", so a
    /// stray caption can't become a spot on the site.
    /// </summary>
    public static Dictionary<string, SessionEngine.ZoneStats> Shareable(Dictionary<string, SessionEngine.ZoneStats> zones)
    {
        var outp = new Dictionary<string, SessionEngine.ZoneStats>();
        foreach (var (key, v) in zones)
        {
            var k = key == SessionEngine.UnknownZone || KinahLedger.Ocr.ZoneLocator.IsVerified(key) ? key : SessionEngine.UnknownZone;
            if (!outp.TryGetValue(k, out var z)) { outp[k] = z = new SessionEngine.ZoneStats(); }
            z.Seconds += v.Seconds; z.Active += v.Active; z.Kinah += v.Kinah; z.KinahDrops += v.KinahDrops; z.CurrencyLines += v.CurrencyLines; z.KillsSeen += v.KillsSeen;
            z.Defeated += v.Defeated; z.Xp += v.Xp; z.Pets += v.Pets; z.Drops += v.Drops; z.Nodes += v.Nodes;
            z.AbyssPoints += v.AbyssPoints; z.RankPoints += v.RankPoints; z.RankLost += v.RankLost; z.PlayerKills += v.PlayerKills; z.MonsterKills += v.MonsterKills; z.Deaths += v.Deaths;
            foreach (var (n, c) in v.PetsByName) z.PetsByName[n] = z.PetsByName.GetValueOrDefault(n) + c;
            foreach (var (id, c) in v.Items) z.Items[id] = z.Items.GetValueOrDefault(id) + c;
            foreach (var (id, c) in v.ItemsBound) z.ItemsBound[id] = z.ItemsBound.GetValueOrDefault(id) + c;
        }
        return outp;
    }
}

/// <summary>One zone's share of a run: how long, and what came out of it. This is what the "best spot per hour" tables are built from.</summary>
/// Since 0.10.79 an Abyss zone also carries its Abyss Points, Rank Points earned and lost, kills of players and of monsters and
/// deaths, each absent when zero.
public sealed record ZoneRun(int minutes, int kills, int nodes, long kinah, int drops, int pets, Dictionary<string, int> pets_by_name, Dictionary<string, int> items, Dictionary<string, int> items_bound,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? abyss_points = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? rank_points = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? rank_lost = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? pvp_kills = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? mob_kills = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? deaths = null);

/// <summary>
/// Kinah by enemy, a best guess: what came within a few seconds of the target bar showing this enemy. Only names on the
/// enemy list (data/mobs.txt) are ever credited, and only zones on the zone list are sent. The site labels it a guess.
/// </summary>
public sealed record MobRun(string name, string zone, int kills, long kinah, Dictionary<string, int> drops, int crystals)
{
    public static List<MobRun>? From(SessionEngine s, Func<long, string> key, Func<long, bool>? off = null)
    {
        var list = s.MobSnapshot()
            .Where(m => m.Zone != SessionEngine.UnknownZone && (m.Kills > 0 || m.Kinah > 0))
            .Take(RunPayload.MaxMobs)
            .Select(m =>
            {
                var d = new Dictionary<string, int>();
                foreach (var (id, n) in m.Drops) { if (off?.Invoke(id) == true) continue; var k = key(id); d[k] = d.GetValueOrDefault(k) + n; }
                return new MobRun(m.Name, m.Zone, m.Kills, m.Kinah, d, m.Crystals);
            }).ToList();
        return list.Count > 0 ? list : null;
    }
}

/// <summary>
/// One trip into an expedition or event area, entry to the last loot: how long it took, the Kinah, the kills and the
/// tradeable items. Only areas on the instance list (data/instances.txt) are sent; nothing else about the run or the player.
/// The site shows these per run and per hour inside runs. An event is filed under its family ("Shugo Festival"), the
/// same on every send; <c>event</c> names the game itself ("Hidden Lugi") when it was read and <c>family</c> repeats the
/// family, both left out when empty (since 0.8.12; the site files by <c>zone</c> and ignores fields it doesn't know).
/// Since 2026-10-24: <c>partly_read</c> (true on a run whose reward cards were read only in part: sent, but the site should
/// show it as partly read and leave it out of its averages), <c>not_read</c> (how many slots weren't read), <c>unknown</c>
/// (pieces the picture showed that couldn't be named: "Unknown item" and "Unknown gear", each a count of pieces) and
/// <c>notes</c> (what each piece of unknown gear may be, "Legend gear, one of Elder Gloves / Relic Collector Gloves");
/// each left out when empty. Since the accuracy card (2026-10-24): <c>acc</c>, the run's accuracy from the game's own
/// numbers (<see cref="RunAccuracy"/>: status, kina_confirmed, rows_confirmed, unsure, not_read, partly_read, delay_ms,
/// ver, since 2026-10-25 checked, matched and not_checked, and note when it applies), left out when nothing in the run
/// was judged.
/// </summary>
/// <summary>
/// The character a run was played on (since 0.10.55, Steven 2026-11-11: the site's profile shows each character apart):
/// its slot here (<c>c1</c>, the folder its numbers are kept in), the name it was given or read off the nameplate when it
/// has one, and the class when the tracker knows it (it tells characters apart by the class icon, it doesn't name the
/// class yet, so this is left out). Null before the first character was seen.
/// </summary>
public sealed record CharacterPayload(
    string id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? @class = null)
{
    /// <summary>The character counted for now, as sent; null before any was seen.</summary>
    public static CharacterPayload? Now() => From(Characters.Current);

    public static CharacterPayload? From(Character? c)
    {
        if (c == null || c.Id.Length == 0) return null;
        var name = c.Name.Trim();
        return new CharacterPayload(c.Id, name.Length > 0 ? (name.Length > 24 ? name[..24] : name) : null);
    }
}

/// <summary>A quest completed, as the site reads it (the contract in the design note quest-score-design.md, v1): the tracker's key and once-per-scope key, the points after the cap and the worth before it, when it was reached.</summary>
public sealed record QuestDonePayload(string key, string kind, string horizon, string subject, long target, int tier, int points, int worth, long have, string done_at, string scope);

public sealed record InstanceRunPayload(string zone, string kind, int seconds, long kinah, int kills, Dictionary<string, int> items,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? @event = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? family = null,
    // 2026-10-24: only on a run sent again after the gear repair (InstanceLog.RepairGear); an ordinary run never has it
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunCorrection? correction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? partly_read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? not_read = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? unknown = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? notes = null,
    // since 2026-10-24: how much of the run the game's own numbers backed up (AccuracyScore.ForRun); absent with nothing judged
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunAccuracy? acc = null,
    // 2026-11-04 (Steven): the bound ones among items, so the site shows them and never values them; items keeps every reward as before
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, int>? items_bound = null)
{
    /// <summary>Most notes per run, as sent.</summary>
    public const int MaxNotes = 20;

    /// <summary>Most runs per payload, and the longest run, as the site accepts them.</summary>
    public const int MaxRuns = 50;
    public const int MaxSeconds = 4 * 3600;

    /// <param name="boundId">An item bound by its own id (<see cref="ItemDictionary.BoundId"/>): among items_bound however it was counted.</param>
    public static List<InstanceRunPayload>? From(IEnumerable<InstanceRun>? runs, Func<long, string> key, Func<long, bool>? off = null, Func<long, bool>? boundId = null)
    {
        if (runs == null) return null;
        var list = runs
            // a run whose Kinah wasn't read isn't sent: the site would average it in as the little the chat saw (since 0.8.24).
            // A partly read run is (2026-10-24): what its cards showed counts, flagged partly_read for the site
            .Where(r => r.LastLoot != null && KindOf(r) != null && r.Seconds >= 1 && r.Seconds <= MaxSeconds && !r.KinahUnknown)
            .OrderByDescending(r => r.Start).Take(MaxRuns)
            .Select(r =>
            {
                var d = new Dictionary<string, int>();
                // every reward of the run, bound ones too: the site tracks how often each comes, sellable or not (Steven, 2026-10-23)
                foreach (var (id, n) in r.Items.Concat(r.BoundItems)) { if (off?.Invoke(id) == true) continue; var k = key(id); d[k] = d.GetValueOrDefault(k) + n; }
                r.FileUnderFamily();
                var unknown = new Dictionary<string, int>();
                if (r.UnknownItems > 0) unknown["Unknown item"] = r.UnknownItems;
                if (r.UnknownGear > 0) unknown["Unknown gear"] = r.UnknownGear;
                // a correction is no new run: it goes with 0 seconds, which a site from before corrections refuses, so there
                // it can never count twice; the run stays marked and is sent again later
                var fix = RunCorrection.Of(r, key, off);
                var bound = new Dictionary<string, int>();
                foreach (var (id, n) in r.BoundItems) { if (off?.Invoke(id) == true) continue; var k = key(id); bound[k] = bound.GetValueOrDefault(k) + n; }
                // a reward bound by its own id (a reward table's bound copy of a piece of gear): bound on the site too, never valued
                if (boundId != null)
                    foreach (var (id, n) in r.Items) { if (n <= 0 || off?.Invoke(id) == true || !boundId(id)) continue; var k = key(id); bound[k] = bound.GetValueOrDefault(k) + n; }
                return new InstanceRunPayload(r.Zone, KindOf(r)!, fix != null ? 0 : (int)Math.Round(r.Seconds), r.Kinah, r.Kills, d,
                    r.Event.Length > 0 && r.Event != r.Zone ? r.Event : null, r.Family.Length > 0 ? r.Family : null, fix,
                    // a count in doubt (InstanceRun.SlotDoubts) keeps the run out of the site's averages the same way
                    r.PartlyRead || r.SlotDoubts.Count > 0 ? true : null, r.SlotsUnread > 0 ? r.SlotsUnread : null, unknown.Count > 0 ? unknown : null,
                    r.GearNotes.Count > 0 ? r.GearNotes.Take(MaxNotes).ToList() : null, r.Acc, items_bound: bound.Count > 0 ? bound : null);
            }).ToList();
        return list.Count > 0 ? list : null;
    }

    /// <summary>
    /// A run's kind as sent: the instance list's for an area, "Transcendence" for an expedition run at a Transcendence stage, "World Boss" for a boss's loot (its zone is the boss's name,
    /// on no area list; the site keeps it as its own loot table, never Kinah/hr or an event). Null: not sent.
    /// </summary>
    static string? KindOf(InstanceRun r) => r.Kind == InstanceLog.WorldBoss ? InstanceLog.WorldBoss
        // a Transcendence (0.10.8): the same area as its expedition at a higher stage, so the list alone can't tell them
        // apart (Steven, 2026-11-05: "Transcendence didn't even sync"); the run's own kind goes, for a listed expedition only
        : r.Kind == InstanceLog.Transcendence && KinahLedger.Ocr.ZoneLocator.KindOf(r.Zone) == "Expedition" ? InstanceLog.Transcendence
        : KinahLedger.Ocr.ZoneLocator.KindOf(r.Zone);
}

/// <summary>
/// What marks a run sent again after the gear repair (2026-10-24): the site already holds it with the counts it had before
/// (<c>was</c>, keyed like <c>items</c>), filed when it arrived, shortly after the run ended (<c>ended</c>, UTC). The site
/// takes the difference back from the rows it filed then and adds no second run. The run's <c>items</c> carry the repaired counts.
/// </summary>
public sealed record RunCorrection(string ended, Dictionary<string, int> was)
{
    /// <summary>
    /// The site takes corrections that add (the re-read's gear named now, 0.10.134): its config says so ("runs":
    /// {"correctionsAdd": true}). Off: a run with only raised counts waits, still marked, for a site that takes them.
    /// </summary>
    public static bool AddsTaken => Update.RemoteConfig.Current.CorrectionsAdd;

    public static RunCorrection? Of(InstanceRun r, Func<long, string> key, Func<long, bool>? off = null)
    {
        if (!r.Resend || r.LastLoot is not DateTime ended) return null;
        bool adds = r.RaisedFrom.Count > 0 && AddsTaken;
        if (r.RepairedFrom.Count == 0 && !adds) return null;
        var was = new Dictionary<string, int>();
        foreach (var (id, n) in r.RepairedFrom) { if (off?.Invoke(id) == true) continue; var k = key(id); was[k] = was.GetValueOrDefault(k) + n; }
        // what went up: its count before (0 for an item new to the run), so the site adds the difference to the sender's own rows
        if (adds) foreach (var (id, n) in r.RaisedFrom) { if (off?.Invoke(id) == true) continue; var k = key(id); was[k] = was.GetValueOrDefault(k) + n; }
        return was.Count > 0 ? new RunCorrection(ended.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), was) : null;
    }
}

/// <summary>Successes and failures for one recipe or enchant step.</summary>
public sealed record OddsCount(int ok, int fail);

/// <summary>
/// Craft and enchant outcomes seen in chat: crafts by item, enchants by "item|from|to". Results the line didn't tie
/// to an item are counted in the window but not shared; they say nothing about any recipe.
/// </summary>
public sealed record OddsPayload(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, OddsCount>? crafts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, OddsCount>? enchants)
{
    public static OddsPayload? From(SessionEngine s)
    {
        var (crafts, enchants) = s.OddsSnapshot();
        Dictionary<string, OddsCount>? Pick(Dictionary<string, SessionEngine.Odds> m, Func<string, bool> keep)
        {
            var d = m.Where(kv => keep(kv.Key) && kv.Value.Attempts > 0)
                     .OrderByDescending(kv => kv.Value.Attempts).Take(RunPayload.MaxOddsKeys)
                     .ToDictionary(kv => kv.Key, kv => new OddsCount(Math.Min(kv.Value.Ok, 10_000), Math.Min(kv.Value.Fail, 10_000)));
            return d.Count > 0 ? d : null;
        }
        var c = Pick(crafts, k => k != "?" && k.Length <= 64);
        var e = Pick(enchants, k => !k.StartsWith("?|") && k.Length <= 64);
        return c == null && e == null ? null : new OddsPayload(c, e);
    }
}

/// <summary>One Market listing as seen on screen: what, how many, the price per unit, when. Never who listed it.</summary>
public sealed record PriceAsk(string item, long unit_price, int qty, string seen_at);

/// <summary>One of the player's own sales, from the chat: what, how many, the price per unit, when, and how long it was listed when this PC saw the listing too. Never who bought it.</summary>
public sealed record PriceSale(string item, int qty, long unit_price, string sold_at, double? hours_listed);

/// <summary>One of the player's own listings that expired unsold.</summary>
public sealed record PriceExpired(string item, int qty, string expired_at);

/// <summary>
/// Exactly what leaves the PC while the Market is open: the server the player typed, the asks read since the last
/// batch, the app version and the install ID. No character name, no account, no seller names, no screenshots.
/// Since 0.7 the player's own sales and expired listings ride along (item, quantity, price, time). Posted to the /v1/prices route.
/// </summary>
public sealed record PriceBatch(
    string app, string server_key, string install, List<PriceAsk> asks,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<PriceSale>? sales = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<PriceExpired>? expired = null);

/// <summary>Region plus the server as typed, slugged: "na_e" and "Siel (Elyos)" give "na_e-siel-elyos". Same-named servers exist in every region, so both parts matter.</summary>
public static class ServerKeys
{
    public static string Build(string region, string server)
    {
        var slug = Regex.Replace((server ?? "").ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? region : $"{region}-{slug}";
    }

    /// <summary>
    /// The World Market the server's players share (from 2026-11-25 every server of a region and faction trades there): the
    /// site's reserved key "na_e-world-elyos" for "na_e" and "Siel (Elyos)". Its prices are filed there and never as the
    /// server's. Null when the server names no faction.
    /// </summary>
    public static string? World(string region, string server)
    {
        var m = Regex.Match(Build(region, server), @"-(elyos|asmodian)$");
        return m.Success && !string.IsNullOrWhiteSpace(region) ? $"{region}-world-{m.Groups[1].Value}" : null;
    }
}

public static class Uploader
{
    public static async Task<bool> SendAsync(RunPayload p, UploadSettings u) => (await SendResultAsync(p, u)).Ok;

    /// <summary>Like <see cref="SendAsync"/>, with how the site answered, so a caller can tell a send worth trying again from a refusal.</summary>
    public static async Task<SendResult> SendResultAsync(RunPayload p, UploadSettings u)
    {
        if (!u.Enabled || string.IsNullOrWhiteSpace(u.Endpoint)) return SendResult.NoConnection;
        var r = await PostAsync(u.Endpoint, p);
        // the boss bests it carried: kept by the site (or not linked yet), so the next upload knows whether to carry them again
        if (p.boss_bests != null) BossBests.Took(p, r, DateTime.UtcNow);
        return r;
    }

    /// <summary>Market asks have their own switch in the window; here only the route matters.</summary>
    public static Task<SendResult> SendPricesAsync(PriceBatch p, UploadSettings u) =>
        string.IsNullOrWhiteSpace(u.PricesUrl) ? Task.FromResult(SendResult.NoConnection) : PostAsync(u.PricesUrl, p);

    /// <summary>Why the last send failed, in plain words, so the window can say more than "couldn't reach the site".</summary>
    public static string LastError { get; private set; } = "";
    /// <summary>The same reason as the window says it, in the language in use (<see cref="LastError"/> stays English for the logs and the command line).</summary>
    public static string LastErrorShown { get; private set; } = "";

    /// <summary>The longest wait a site's retry-after is followed for; anything longer is read as this.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    static async Task<SendResult> PostAsync<T>(string url, T payload)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KinahLedger/" + RunPayload.AppVersion);
        try
        {
            using var r = await http.PostAsJsonAsync(url, payload);
            string body = "";
            try { body = (await r.Content.ReadAsStringAsync()).Trim(); } catch (Exception) { /* no body */ }
            if (r.IsSuccessStatusCode) { LastError = LastErrorShown = ""; return new SendResult(true, (int)r.StatusCode, null, body); }
            var said = body.Length > 0 ? ": " + (body.Length > 140 ? body[..140] + "…" : body) : "";
            LastError = $"the site answered {(int)r.StatusCode}" + said;
            LastErrorShown = L.F("the site answered {0}", (int)r.StatusCode) + said;
            return new SendResult(false, (int)r.StatusCode, RetryAfterOf(r), body);
        }
        catch (HttpRequestException ex) { LastError = "no connection: " + ex.Message; LastErrorShown = L.F("no connection: {0}", ex.Message); return SendResult.NoConnection; }
        catch (TaskCanceledException) { LastError = "the site didn't answer within 15 s"; LastErrorShown = L.T("the site didn't answer within 15 s"); return SendResult.NoConnection; }
    }

    /// <summary>The site's retry-after (seconds or a date), from now, at most <see cref="MaxRetryAfter"/>; null when it sent none.</summary>
    public static TimeSpan? RetryAfterOf(HttpResponseMessage r)
    {
        var h = r.Headers.RetryAfter;
        TimeSpan? wait = h?.Delta;
        if (wait == null && h?.Date is { } at) wait = at - DateTimeOffset.UtcNow;
        if (wait is not { } w) return null;
        return w < TimeSpan.Zero ? TimeSpan.Zero : w > MaxRetryAfter ? MaxRetryAfter : w;
    }
}

/// <summary>
/// How the site answered one send. <see cref="Refused"/>: a 4xx other than 408 and 429, which the same payload would get
/// again, so it is dropped, never sent again (2026-10-28: one misread Market name made every batch a 400, and the batch was
/// resent every ten seconds for good). Anything else that isn't <see cref="Ok"/> (no connection, a timeout, a 5xx, a 429)
/// may pass later; <see cref="RetryAfter"/> is how long the site asked to be left alone, when it said.
/// </summary>
public sealed record SendResult(bool Ok, int Status, TimeSpan? RetryAfter, string Body)
{
    public static readonly SendResult NoConnection = new(false, 0, null, "");
    public bool Refused => !Ok && Status is >= 400 and < 500 and not 408 and not 429;
    public bool TooMany => Status == 429;

    /// <summary>The field the site named in a refusal ({"field":"asks[3].item"}), or "".</summary>
    public string Field
    {
        get
        {
            if (Body.Length == 0 || Body[0] != '{') return "";
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(Body);
                return doc.RootElement.TryGetProperty("field", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.String ? f.GetString() ?? "" : "";
            }
            catch (System.Text.Json.JsonException) { return ""; }
        }
    }
}
