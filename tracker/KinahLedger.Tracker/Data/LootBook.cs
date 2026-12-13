using System.Text.Json;

namespace KinahLedger.Data;

/// <summary>
/// Each enemy's loot table: what it can drop and the listed chance per kill. data/loot-tables.json, from MetaBot.GG's
/// monster pages, built into the exe when present. It turns "drops per kill" into "drops per kill of an enemy that can
/// drop it" (Raw Leather never comes from a rock Kalgolem, so Kalgolem kills don't dilute its odds), and it keeps the
/// best guess of Kinah by enemy honest: a drop never goes to an enemy whose table doesn't have it.
/// </summary>
public sealed class LootBook
{
    public const string CreditUrl = "https://metabot.gg/en/aion-2/monsters";

    public sealed record Entry(string Item, long? Id, double? Chance)
    {
        string? _key;
        /// <summary>
        /// The item's name as <see cref="Norm"/> makes it, kept: Find made every entry's afresh on each call (~0.2 MB/s of
        /// garbage from the window's tick, 2026-12-10). Set once, shared, when the tables are read.
        /// </summary>
        internal string Key { get => _key ??= Norm(Item); init => _key = value; }
        // equal as before: by the item, id and chance (the key is the item's)
        public bool Equals(Entry? other) => other is not null && Item == other.Item && EqualityComparer<long?>.Default.Equals(Id, other.Id) && EqualityComparer<double?>.Default.Equals(Chance, other.Chance);
        public override int GetHashCode() => HashCode.Combine(Item, Id, Chance);
    }

    readonly Dictionary<string, List<Entry>> _tables = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, List<string>> _sourcesByItem = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Items that are never a kill drop, whatever a table says (2026-10-25). Enhance Stone comes from expedition reward
    /// screens; MetaBot.GG lists it at 18% on 14 open-world enemies (Cemetery Mutated Sura, Hungry Dead, Rafflesia and the
    /// like). Left in, it would let a chat drop be credited to a nearby enemy and keep "check this" quiet on a stone no enemy
    /// dropped. Dropped at load time so data/loot-tables.json stays as fetched and the next fetch can't bring them back.
    /// </summary>
    static readonly HashSet<string> NeverKillDrop = new(StringComparer.OrdinalIgnoreCase) { "Enhance Stone" };
    // declared before Current: static initializers run in order, and LoadEmbedded reads this set

    /// <summary>The tables built into the exe; empty when the file wasn't there at build time.</summary>
    public static LootBook Current { get; set; } = LoadEmbedded();

    public int Count => _tables.Count;

    static LootBook LoadEmbedded()
    {
        try
        {
            using var s = KinahLedger.Data.DataFiles.Open("loot-tables.json");
            if (s == null) return new LootBook();
            using var r = new StreamReader(s);
            return FromJson(r.ReadToEnd());
        }
        catch (Exception) { return new LootBook(); }
    }

    static string Norm(string s) => string.Join(' ', s.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether <paramref name="s"/> made by <see cref="Norm"/> is <paramref name="key"/>, without making it: the same answer, no garbage.</summary>
    static bool NormIs(string s, string key)
    {
        int k = 0;
        bool gap = false;
        foreach (char c in s)
        {
            if (c == ' ') { gap = k > 0; continue; }
            // lower-casing a surrogate pair is the string's business: the plain way for any name that has one
            if (char.IsSurrogate(c)) return Norm(s) == key;
            if (gap) { if (k >= key.Length || key[k] != ' ') return false; k++; gap = false; }
            if (k >= key.Length || key[k] != char.ToLowerInvariant(c)) return false;
            k++;
        }
        return k == key.Length;
    }

    /// <summary>Reads {"tables": {"enemy": {"drops": [{"item", "id", "chance"}]}}}.</summary>
    /// <summary>
    /// The enemies whose table lists "Soul: <kind>": the soul a Soul Points line or a loot list row names is a kind, not
    /// always the enemy's name ("Drakan Probe" souls also come from the Drana Processing Maintenance Machine).
    /// </summary>
    public IReadOnlyList<string> EnemiesWithSoul(string kind) => _sourcesByItem.TryGetValue(Norm("Soul: " + kind + " (Bound)"), out var a) ? a
        : _sourcesByItem.TryGetValue(Norm("Soul: " + kind), out var b) ? b : Array.Empty<string>();

    public static LootBook FromJson(string json)
    {
        var b = new LootBook();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("tables", out var tables) || tables.ValueKind != JsonValueKind.Object) return b;
        // one copy of each name: an item is on many tables and an enemy is named once per item it drops (98,605 rows held
        // ~12 MB of copies of the same few thousand names in Steven's 1.0.73, 2026-12-10)
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        string One(string s) => names.TryGetValue(s, out var had) ? had : names[s] = s;
        foreach (var t in tables.EnumerateObject())
        {
            var enemy = One(t.Name);
            if (!t.Value.TryGetProperty("drops", out var drops) || drops.ValueKind != JsonValueKind.Array) continue;
            var list = new List<Entry>();
            foreach (var d in drops.EnumerateArray())
            {
                var item = d.TryGetProperty("item", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
                if (item.Length < 2 || NeverKillDrop.Contains(item.Trim())) continue;
                long? id = d.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var v) && v > 0 ? v : null;
                double? chance = d.TryGetProperty("chance", out var c) && c.ValueKind == JsonValueKind.Number ? Math.Clamp(c.GetDouble(), 0, 1) : null;
                var name = One(item.Trim());
                list.Add(new Entry(name, id, chance) { Key = One(Norm(name)) });
                var key = One(Norm(item));
                if (!b._sourcesByItem.TryGetValue(key, out var src)) b._sourcesByItem[key] = src = new List<string>();
                if (!src.Contains(enemy, StringComparer.OrdinalIgnoreCase)) src.Add(enemy);
            }
            // an empty table says nothing (a page that lists no drops, or one not read yet): unknown, never "drops nothing"
            if (list.Count > 0) { list.TrimExcess(); b._tables[enemy] = list; }
        }
        return b;
    }

    /// <summary>True when the book has this enemy's table (so "not on its table" means something).</summary>
    public bool Knows(string enemy) => _tables.ContainsKey(enemy);

    public IReadOnlyList<Entry> TableOf(string enemy) => _tables.TryGetValue(enemy, out var t) ? t : Array.Empty<Entry>();

    /// <summary>The listed entry for an item on an enemy's table, matched by item id when both have one, else by name; null when it isn't there.</summary>
    public Entry? Find(string enemy, string itemName, long itemId = 0)
    {
        if (!_tables.TryGetValue(enemy, out var t)) return null;
        if (itemId > 0) foreach (var e in t) if (e.Id == itemId) return e;
        foreach (var e in t) if (NormIs(itemName, e.Key)) return e;
        return null;
    }

    /// <summary>Whether an enemy can drop the item. Null when the book has no table for it (unknown, so not a no).</summary>
    public bool? CanDrop(string enemy, string itemName, long itemId = 0) => Knows(enemy) ? Find(enemy, itemName, itemId) != null : null;

    /// <summary>
    /// The kills an item's odds are counted against, pooled over every enemy fought that can drop it: each one whose table
    /// lists it (two enemies that both drop Fresh Raw Meat both count), and each one with no table yet that dropped it for
    /// you. Listed is what the tables expect for that mix: each listed chance weighted by how many of that enemy you killed.
    /// </summary>
    public (int Kills, List<string> From, double? Listed) Pool(IEnumerable<(string Name, int Kills, bool Dropped)> fought, string itemName, long itemId = 0)
    {
        var from = fought.Where(m => CanDrop(m.Name, itemName, itemId) == true || (!Knows(m.Name) && m.Dropped)).ToList();
        var listed = from.Select(m => (m.Kills, Chance: Find(m.Name, itemName, itemId)?.Chance)).Where(x => x.Chance > 0 && x.Kills > 0).ToList();
        int lk = listed.Sum(x => x.Kills);
        return (from.Sum(m => m.Kills), from.OrderByDescending(m => m.Kills).Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                lk > 0 ? listed.Sum(x => x.Kills * x.Chance!.Value) / lk : null);
    }

    /// <summary>Every enemy whose table lists the item.</summary>
    public IReadOnlyList<string> SourcesOf(string itemName) => _sourcesByItem.TryGetValue(Norm(itemName), out var s) ? s : Array.Empty<string>();
}
