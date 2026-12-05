using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KinahLedger.Parser;

/// <summary>
/// Your records, one per fight: a boss in one instance in one of the instance's modes ("Necromancer Duanka · Ferocious Horn
/// Den · Conquest"), never the same boss elsewhere (Steven, 2026-11-16: the best and record pop-ups "ONLY pop up on a per fight
/// basis. Save your records per fight"). Kept per character in records.json beside the fights, so a record outlives the
/// fights read back (EncounterStore.ReadMax); built from every kept fight the first time. Your own figures only, from kills.
/// </summary>
public sealed class FightRecord
{
    public string Key { get; set; } = "";
    public string Boss { get; set; } = "";
    public long BossId { get; set; }
    public string Instance { get; set; } = "";
    public string GameMode { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Kills { get; set; }
    /// <summary>Your best DPS on a kill, the fight it came in, and the best before it (what that fight was measured against).</summary>
    public double BestDps { get; set; }
    public string BestDpsFight { get; set; } = "";
    public DateTime BestDpsAt { get; set; }
    public double PrevBestDps { get; set; }
    /// <summary>Your best healing a second on a kill (0 for one who never healed), as the DPS.</summary>
    public double BestHps { get; set; }
    public string BestHpsFight { get; set; } = "";
    public DateTime BestHpsAt { get; set; }
    public double PrevBestHps { get; set; }
    /// <summary>The fastest kill (seconds), and your biggest hit.</summary>
    public double FastestSeconds { get; set; }
    public DateTime FastestAt { get; set; }
    public long BiggestHit { get; set; }
    public DateTime BiggestHitAt { get; set; }
    public DateTime LastKillAt { get; set; }
    /// <summary>
    /// Your best DPS kill as it went, second by second (the PB ghost races it, Parser/PbGhost.cs); null in a record kept before
    /// 1.0.38 until its best fight is found among the fights kept (<see cref="FightRecords.GhostFor"/>) or a new best is set.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public GhostCurve? Ghost { get; set; }
    /// <summary>Fights already counted in (a fight saved twice counts once).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public List<string>? Seen { get; set; }

    /// <summary>Your best DPS before <paramref name="fightId"/>: the record, unless that fight set it (then the one it beat).</summary>
    public double DpsBefore(string fightId) => BestDpsFight == fightId ? PrevBestDps : BestDps;
    public double HpsBefore(string fightId) => BestHpsFight == fightId ? PrevBestHps : BestHps;
}

public sealed class FightRecords
{
    /// <summary>
    /// records4.json since 1.0.70: built afresh from the fights without the kills that were an elite's (BossParser.Elites: a
    /// 720K enemy kept as Red Spark Ignus in 10 s on 2026-12-04 held Steven's Ignus best DPS, a PB no real pull could beat).
    /// records3.json since 1.0.7: built afresh from the fights, the old files left. records2.json (0.10.128, healing a second)
    /// was keyed by the boss's id, which is the spawn's (Talisra of the Void came as 19650, 28131 and 45221 on 2026-11-17), so
    /// each of Steven's 75 records held one kill and none was ever beaten.
    /// </summary>
    public const string FileName = "records4.json";
    /// <summary>A fight's Seen list keeps this many ids (enough to never count a fight saved twice).</summary>
    const int SeenKept = 64;

    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    readonly object _gate = new();
    readonly Func<string> _dir;
    readonly Func<string, IEnumerable<Encounter>> _seed;
    Dictionary<string, FightRecord>? _byKey;
    string _dirLoaded = "";

    /// <param name="dir">The character's folder (asked each time, so a switch moves with it).</param>
    /// <param name="seed">Every kept fight in a folder, oldest first: the records built from them when the folder has none yet.</param>
    public FightRecords(Func<string> dir, Func<string, IEnumerable<Encounter>> seed) { _dir = dir; _seed = seed; }

    /// <summary>
    /// The fight a record is kept for: the boss by its name (by the game's id only for one with no name: the id is the
    /// spawn's, every run another), the instance and the instance's mode (a Transcendence's its stage, "transcendence" while
    /// not known, so it is never the expedition's; a Nightmare boss's its stage; an Ascension Trial's its difficulty, else the
    /// tier its map code gave, "#04"). A world boss by its name and place too.
    /// </summary>
    public static string KeyOf(Encounter e)
    {
        var name = e.Boss.Trim();
        var boss = name.Length > 0 && (name != BossParser.UnnamedBoss || e.BossId <= 0) ? name.ToLowerInvariant() : e.BossId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var mode = e.GameMode.Trim().ToLowerInvariant();
        if (mode.Length == 0 && Encounter.KindOf(e.Kind) == KinahLedger.Packets.ContentKind.Transcendence) mode = "transcendence";
        if (mode.Length == 0 && e.ModeCode is { Length: > 0 } code) mode = "#" + code.Trim().ToLowerInvariant();
        return $"{boss}|{BossBook.Strip(e.Instance).Trim().ToLowerInvariant()}|{mode}";
    }

    /// <summary>
    /// A fight that counts toward a record: a boss kill with your damage in it. A Nightmare boss's only at a known stage, an
    /// Ascension Trial's only at a known difficulty or tier (Steven, 2026-11-19: "each nightmare boss and tier"): Stage 4 and
    /// Stage 6 of one boss are two records, and a kill whose stage isn't known is never measured against either.
    /// </summary>
    public static bool Counts(Encounter e) => e.ModeKind == ParserMode.Bosses && !e.Live && !e.Wave && e.Outcome == "kill"
        && (e.Boss.Length > 0 || e.BossId > 0) && e.You is { Damage: > 0 } && TierKnown(e)
        // a kill seen only in part is no fastest kill nor best DPS (2026-11-17 23:24: Gadioton, 7.6M of 18.576M seen, in 36 s)
        && !e.PartialWhy.Contains(BossParser.KillUnseenWhy);

    /// <summary>A Nightmare pull's stage ("Stage 4") or an Ascension Trial's difficulty or tier is known; any other kind needs none.</summary>
    public static bool TierKnown(Encounter e) => Encounter.KindOf(e.Kind) switch
    {
        KinahLedger.Packets.ContentKind.Nightmare => BossBook.StageOfMode(e.GameMode) > 0 || e.GameMode.Trim().Equals("Stage 10", StringComparison.OrdinalIgnoreCase),
        KinahLedger.Packets.ContentKind.AscensionTrial => e.GameMode.Trim().Length > 0 || e.ModeCode is { Length: > 0 },
        _ => true,
    };

    /// <summary>The record of this fight (null before your first kill of it).</summary>
    public FightRecord? Of(Encounter e) { lock (_gate) return Load().TryGetValue(KeyOf(e), out var r) ? r : null; }

    /// <summary>
    /// The PB ghost of this fight: the curve of your best kill before it (null with none, or when this fight set the best: the
    /// ghost it raced was asked for while it ran). A record from before 1.0.38 gets its curve from its best fight when that is
    /// still among <paramref name="kept"/> (saved once found).
    /// </summary>
    public GhostCurve? GhostFor(Encounter e, Func<IEnumerable<Encounter>> kept)
    {
        if (e.ModeKind != ParserMode.Bosses || (e.Boss.Length == 0 && e.BossId <= 0)) return null;
        string key = KeyOf(e), bestId;
        lock (_gate)
        {
            var map = Load();
            if (!map.TryGetValue(key, out var r) || r.BestDps <= 0 || r.BestDpsFight == e.Id) return null;
            if (r.Ghost is { } g && g.Fight == r.BestDpsFight) return g;
            bestId = r.BestDpsFight;
        }
        // the fights kept are looked through outside this lock: the store takes its own lock and then this one (EncounterStore.Add
        // notes each fight kept here), so asking for them while holding this one could leave both waiting on each other for good
        // (1.0.40: the meter asks on the window's thread at a pull's first draw while the session keeps the fight that ended)
        Encounter? best = null;
        try { best = kept().FirstOrDefault(p => p.Id == bestId && !p.Live); } catch (Exception ex) { CrashLog.Write("parser: finding the best fight", ex); }
        if (best == null || GhostCurve.Of(best) is not { } made) return null;
        lock (_gate)
        {
            var map = Load();
            if (!map.TryGetValue(key, out var r)) return null;
            // a new best set meanwhile brought its own curve
            if (r.BestDpsFight != bestId) return r.Ghost is { } g && g.Fight == r.BestDpsFight && r.BestDpsFight != e.Id ? g : null;
            if (r.Ghost is { } had && had.Fight == bestId) return had;
            r.Ghost = made;
            Save(map);
            return made;
        }
    }

    /// <summary>Forget the records read (the fights were rewritten): read or built again at the next ask.</summary>
    public void Reset() { lock (_gate) { _byKey = null; _dirLoaded = ""; } }

    /// <summary>Every record, the newest kill first.</summary>
    public List<FightRecord> All() { lock (_gate) return Load().Values.OrderByDescending(r => r.LastKillAt).ToList(); }

    /// <summary>A fight just kept: into its record, and the file saved when it changed.</summary>
    public void Note(Encounter e)
    {
        if (!Counts(e)) return;
        lock (_gate)
        {
            var map = Load();
            if (Fold(map, e)) Save(map);
        }
    }

    /// <summary>Folds one fight into its record; true when it changed.</summary>
    static bool Fold(Dictionary<string, FightRecord> map, Encounter e)
    {
        if (!Counts(e)) return false;
        string key = KeyOf(e);
        if (!map.TryGetValue(key, out var r)) map[key] = r = new FightRecord { Key = key };
        r.Seen ??= new();
        if (r.Seen.Contains(e.Id)) return false;
        r.Seen.Add(e.Id);
        if (r.Seen.Count > SeenKept) r.Seen.RemoveRange(0, r.Seen.Count - SeenKept);
        var end = e.End ?? e.LastAt;
        var you = e.You!;
        r.Boss = e.Boss; r.BossId = e.BossId; r.Instance = BossBook.Strip(e.Instance); r.GameMode = e.GameMode; r.Kind = e.Kind;
        r.Kills++;
        if (end > r.LastKillAt) r.LastKillAt = end;
        double dps = e.Dps(you, end);
        if (dps > r.BestDps) { r.PrevBestDps = r.BestDps; r.BestDps = dps; r.BestDpsFight = e.Id; r.BestDpsAt = end; r.Ghost = GhostCurve.Of(e); }
        if (e.HpsOf(you, end) is { } hps && hps > r.BestHps) { r.PrevBestHps = r.BestHps; r.BestHps = hps; r.BestHpsFight = e.Id; r.BestHpsAt = end; }
        double secs = e.Duration(end).TotalSeconds;
        if (secs > 0 && (r.FastestSeconds <= 0 || secs < r.FastestSeconds)) { r.FastestSeconds = secs; r.FastestAt = end; }
        long big = you.Abilities.Select(a => a.Max ?? 0).DefaultIfEmpty(0).Max();
        if (big > r.BiggestHit) { r.BiggestHit = big; r.BiggestHitAt = end; }
        return true;
    }

    /// <summary>Built from fights alone (tests, the replay): the records as the file would hold them.</summary>
    public static Dictionary<string, FightRecord> From(IEnumerable<Encounter> fights)
    {
        var map = new Dictionary<string, FightRecord>();
        foreach (var e in fights.OrderBy(x => x.Start)) Fold(map, e);
        return map;
    }

    Dictionary<string, FightRecord> Load()
    {
        string dir = _dir();
        if (_byKey != null && _dirLoaded == dir) return _byKey;
        var path = Path.Combine(dir, FileName);
        Dictionary<string, FightRecord>? map = null;
        try
        {
            if (File.Exists(path)) map = (JsonSerializer.Deserialize<List<FightRecord>>(File.ReadAllText(path), Json) ?? new()).Where(r => r.Key.Length > 0).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());
        }
        catch (Exception ex) { CrashLog.Write("parser: reading the records", ex); map = null; }
        if (map == null)
        {
            // none yet: every fight kept here, oldest first (the store's whole file, not only the newest it reads back), but an
            // elite's kill kept as a boss's before 1.0.70
            map = new();
            try
            {
                var all = _seed(dir).ToList();
                var elites = BossParser.Elites(all);
                foreach (var e in all) if (!elites.Contains(e.Id)) Fold(map, e);
                if (elites.Count > 0) CrashLog.Note($"parser: {elites.Count} kills kept as a boss's that were an elite's left out of the records");
            }
            catch (Exception ex) { CrashLog.Write("parser: building the records", ex); }
            if (map.Count > 0) Save(map, dir);
        }
        _byKey = map; _dirLoaded = dir;
        return map;
    }

    void Save(Dictionary<string, FightRecord> map, string? dir = null)
    {
        try
        {
            dir ??= _dir();
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, FileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(map.Values.OrderBy(r => r.Key).ToList(), Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) { CrashLog.Write("parser: saving the records", ex); }
    }
}
