using System.Text.Json;

namespace KinahLedger.Data;

/// <summary>
/// Which enemy a kill was, by the game's own monster number (2026-12-13, Steven: the game's own data first wherever it can
/// be, the screen's reading only as its backup). The number is the enemy's kind, the same for every one of them
/// (a Cairn Tog is 2100006 whichever Cairn Tog it is), and the same number MetaBot gives each monster. Two sources, as
/// Parser/ClassNumbers.cs pairs class numbers:
/// <list type="bullet">
/// <item>the table built into the exe (data/enemy-ids.txt, "number|name"), from MetaBot's monster pages and the
///   tracker's recordings, names on data/mobs.txt only;</item>
/// <item>pairs learnt on this PC: a kill of a number the table lacks while the target bar named an enemy is one vote;
///   a name is taken once <see cref="MinAgree"/> votes agree and it holds <see cref="MinShare"/> of the number's votes,
///   and dropped again if later votes say otherwise. Kept in enemy-ids.json beside the logs, merged across sessions.</item>
/// </list>
/// The built-in table wins over a learnt pair; a learnt vote for another name than the table's is logged and ignored.
/// </summary>
public static class EnemyIds
{
    public const int MinAgree = 3;
    public const double MinShare = 0.75;

    static readonly object Gate = new();
    static Dictionary<uint, string>? _shipped;
    static Learnt? _learnt;
    static string _learntPath = "";
    static int _unsaved;

    /// <summary>Tests point this elsewhere.</summary>
    public static string? PathOverride { get; set; }
    static string PathNow => PathOverride ?? Path.Combine(CrashLog.Dir, "enemy-ids.json");

    /// <summary>What this PC learnt: each number's votes by name, and the name taken from them.</summary>
    public sealed class Learnt
    {
        public Dictionary<uint, string> Names { get; set; } = new();
        public Dictionary<uint, Dictionary<string, int>> Votes { get; set; } = new();
    }

    static Dictionary<uint, string> Shipped
    {
        get
        {
            if (_shipped != null) return _shipped;
            var map = new Dictionary<uint, string>();
            try
            {
                using var s = DataFiles.Open("enemy-ids.txt");
                if (s != null) Parse(new StreamReader(s), map);
            }
            catch (Exception) { /* no table: every number is learnt */ }
            return _shipped = map;
        }
    }

    /// <summary>"number|name" lines ('#' comments) into <paramref name="map"/>; the first name of a number is kept.</summary>
    public static void Parse(TextReader r, Dictionary<uint, string> map)
    {
        while (r.ReadLine() is { } line)
        {
            var t = line.Trim();
            if (t.Length == 0 || t[0] == '#') continue;
            int bar = t.IndexOf('|');
            if (bar <= 0 || !uint.TryParse(t[..bar], out var id) || id == 0) continue;
            var name = t[(bar + 1)..].Trim();
            if (name.Length > 0) map.TryAdd(id, name);
        }
    }

    static Learnt Mine
    {
        get
        {
            if (_learnt != null && _learntPath == PathNow) return _learnt;
            _learntPath = PathNow; _unsaved = 0;
            try { _learnt = File.Exists(PathNow) ? JsonSerializer.Deserialize<Learnt>(File.ReadAllText(PathNow)) ?? new() : new(); }
            catch (Exception) { _learnt = new(); }
            return _learnt;
        }
    }

    /// <summary>The enemy a monster number is ("Cairn Tog"): the built-in table's, else a pair learnt here; null when not known.</summary>
    public static string? Name(uint id)
    {
        if (id == 0) return null;
        lock (Gate) return Shipped.TryGetValue(id, out var n) ? n : Mine.Names.TryGetValue(id, out var l) ? l : null;
    }

    /// <summary>Numbers the built-in table names.</summary>
    public static int ShippedCount { get { lock (Gate) return Shipped.Count; } }
    /// <summary>Numbers named by pairs learnt on this PC.</summary>
    public static int LearntCount { get { lock (Gate) return Mine.Names.Count; } }

    /// <summary>
    /// A kill of monster number <paramref name="id"/> while the target bar named <paramref name="name"/>: one vote. Returns
    /// the number's name after it (null while not decided). A number the built-in table names takes no votes.
    /// </summary>
    public static string? Vote(uint id, string name)
    {
        if (id == 0 || string.IsNullOrWhiteSpace(name)) return null;
        lock (Gate)
        {
            if (Shipped.TryGetValue(id, out var fixedName))
            {
                if (!string.Equals(fixedName, name, StringComparison.OrdinalIgnoreCase)) CrashLog.NoteBurst($"enemies: monster {id} is {fixedName} by the built-in table; the target bar said {name} at its kill (the table kept)");
                return fixedName;
            }
            var m = Mine;
            if (!m.Votes.TryGetValue(id, out var votes)) m.Votes[id] = votes = new(StringComparer.OrdinalIgnoreCase);
            votes[name] = votes.GetValueOrDefault(name) + 1;
            int total = votes.Values.Sum();
            var (best, n) = votes.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).First();
            string? now = n >= MinAgree && n >= MinShare * total ? best : null;
            m.Names.TryGetValue(id, out var had);
            bool changed = !string.Equals(had, now, StringComparison.Ordinal);
            if (changed)
            {
                if (now != null) m.Names[id] = now; else m.Names.Remove(id);
                CrashLog.Note(now != null
                    ? $"enemies: monster {id} is {now} ({n} of {total} target bar reads at its kills{(had != null ? $"; was {had}" : "")}), kept on this PC"
                    : $"enemies: monster {id} no longer taken for {had}: the target bar's reads at its kills disagree ({string.Join(", ", votes.Select(kv => $"{kv.Key} {kv.Value}"))})");
            }
            if (changed || ++_unsaved >= 5) Save(m);
            return now;
        }
    }

    static void Save(Learnt m)
    {
        _unsaved = 0;
        try { Directory.CreateDirectory(Path.GetDirectoryName(_learntPath)!); File.WriteAllText(_learntPath, JsonSerializer.Serialize(m)); }
        catch (Exception ex) { CrashLog.Write("enemy ids", ex); }
    }

    /// <summary>For tests: this table instead of the built-in one (null: the built-in one again).</summary>
    internal static void TableForTest(Dictionary<uint, string>? map) { lock (Gate) _shipped = map; }

    /// <summary>Forgets what was loaded (tests; another <see cref="PathOverride"/>).</summary>
    public static void Reset() { lock (Gate) { if (_learnt != null && _unsaved > 0) Save(_learnt); _learnt = null; _learntPath = ""; } }
}
