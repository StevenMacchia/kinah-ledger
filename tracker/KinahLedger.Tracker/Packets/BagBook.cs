namespace KinahLedger.Packets;

/// <summary>
/// The character's whole inventory from the game's messages (Steven, 2026-11-13: "bag value"): the game sends every stack
/// it holds once at the start of each connection to its server (login, a teleport to another server, the Abyss), never in
/// between, and every change after that. So the inventory is known from the first such moment the reader sees, and stays
/// exact with each change; until then, or after the reading began in the middle of a connection, it is unknown.
///
/// Stacks are kept by their id (the game gives them out again at each login, so totals are by item, never by stack across
/// connections). Kinah, bound Kinah and Abyss Points are kept apart: the decoder says which rows they are.
///
/// The totals are the bag's only (Steven, 2026-11-14: "it should only show what's on my character in my bag"): the game's
/// container 1, its Cube. On 2026-11-13 22:18 it held 73 stacks with the ten currencies the Cube shows in its first rows, and
/// with the one new stack of 22:19 the 74 of 80 slots Steven's screenshot shows; the other containers (materials, the second
/// tab, storage) are left out, and the gear worn is its own list. A new stack lands in the bag.
/// Thread-safe: the reading thread writes, the window reads copies.
/// </summary>
public sealed class BagBook
{
    readonly object _gate = new();
    readonly Dictionary<long, (long ItemId, long Amount, int Container)> _stacks = new();
    readonly Dictionary<CurrencyKind, long> _money = new();
    readonly List<(long ItemId, int Slot, int Level)> _worn = new();
    List<BagRecord>? _filling;
    int _said;

    /// <summary>When the inventory became known on this connection (its snapshot), null while it isn't.</summary>
    public DateTime? KnownAt { get; private set; }
    /// <summary>The first snapshot since the tracker started, and the items then: "since the session started".</summary>
    public DateTime? FirstAt { get; private set; }
    Dictionary<long, long> _first = new();
    /// <summary>Snapshots taken in so far.</summary>
    public int Snapshots { get; private set; }
    /// <summary>The rows of the last snapshot: the game's count and the rows read.</summary>
    public (int Said, int Read) LastRows { get; private set; }

    /// <summary>A new connection: the inventory is unknown until its snapshot comes.</summary>
    public void Unknown()
    {
        lock (_gate)
        {
            // what the last connection ended with, for the next snapshot to be held against (Reconnect)
            if (KnownAt != null) { _beforeKinah = _money.TryGetValue(CurrencyKind.Kinah, out var k) ? k : null; _beforeItems = TotalsLocked(); }
            KnownAt = null; _stacks.Clear(); _money.Clear(); _worn.Clear(); _filling = null;
        }
    }
    long? _beforeKinah; Dictionary<long, long>? _beforeItems;

    /// <summary>
    /// A snapshot against what the inventory held before it (the last connection's end, or this connection's own state):
    /// Serial, the snapshot's number; KinahBefore and Kinah, the Kinah then and now (null when not known); SameItems, the
    /// share of item kinds both hold (null when there was nothing to hold it against). A character switch shows as other
    /// Kinah with another bag; a move to another server (a teleport, the Abyss) as the same of both.
    /// </summary>
    public sealed record Reconnect(int Serial, DateTime At, long? KinahBefore, long? Kinah, double? SameItems);
    /// <summary>The last snapshot held against what came before it, null before the first.</summary>
    public Reconnect? LastReconnect { get { lock (_gate) return _reconnect; } }
    Reconnect? _reconnect;

    /// <summary>The share of item kinds two inventories both hold (of the larger one's kinds); 1 for two empty ones.</summary>
    public static double SameItems(IReadOnlyDictionary<long, long> a, IReadOnlyDictionary<long, long> b)
    {
        int most = Math.Max(a.Count, b.Count);
        return most == 0 ? 1 : (double)a.Keys.Count(b.ContainsKey) / most;
    }

    /// <summary>One record of a snapshot: its start, a stack, its end (which makes it the inventory).</summary>
    public void Take(BagRecord r)
    {
        lock (_gate)
        {
            switch (r.Kind)
            {
                case BagRecord.Begin: _filling = new List<BagRecord>(); _said = r.Count; break;
                case BagRecord.Stack: _filling?.Add(r); break;
                case BagRecord.End when _filling != null:
                    // held against: this connection's own state when it was known, else the last connection's end
                    long? kinahBefore = KnownAt != null ? (_money.TryGetValue(CurrencyKind.Kinah, out var kb) ? kb : null) : _beforeKinah;
                    var itemsBefore = KnownAt != null ? TotalsLocked() : _beforeItems;
                    _stacks.Clear(); _money.Clear(); _worn.Clear();
                    foreach (var s in _filling)
                    {
                        // the gear worn, with its enhancement level (slots past 40 are the game's other worn things, no gear)
                        if (s.Container == Worn && s.Slot is > 0 and < 40) _worn.Add((s.ItemId, s.Slot, s.Level));
                        if (s.Currency is CurrencyKind k) _money[k] = _money.GetValueOrDefault(k) + s.Amount;
                        else _stacks[s.StackId] = (s.ItemId, s.Amount, s.Container);
                    }
                    LastRows = (_said, _filling.Count);
                    _filling = null;
                    KnownAt = r.At; Snapshots++;
                    if (FirstAt == null) { FirstAt = r.At; _first = TotalsLocked(); }
                    _reconnect = new Reconnect(Snapshots, r.At, kinahBefore, _money.TryGetValue(CurrencyKind.Kinah, out var kn) ? kn : null,
                        itemsBefore != null ? SameItems(TotalsLocked(), itemsBefore) : null);
                    break;
            }
        }
    }

    /// <summary>A stack's change (the inventory's update): kept when the inventory is known.</summary>
    public void Take(ItemChange c)
    {
        lock (_gate)
        {
            if (KnownAt == null) return;
            if (c.Op == ItemOp.Gone) _stacks.Remove(c.StackId);
            else
            {
                int box = _stacks.TryGetValue(c.StackId, out var was) ? was.Container : InBag;   // a new stack is a pickup or a craft's: in the bag
                _stacks[c.StackId] = (c.ItemId, c.Total, box);
            }
        }
    }

    /// <summary>A currency's amount now.</summary>
    public void Take(CurrencyChange c) { lock (_gate) if (KnownAt != null && c.What != CurrencyKind.RankPoints) _money[c.What] = c.Amount; }

    /// <summary>The items in the bag now, by item id (stacks added up); every container's with <paramref name="all"/>; null when unknown.</summary>
    public Dictionary<long, long>? Totals(bool all = false) { lock (_gate) return KnownAt == null ? null : TotalsLocked(all); }

    Dictionary<long, long> TotalsLocked(bool all = false)
    {
        var t = new Dictionary<long, long>();
        foreach (var (id, n, box) in _stacks.Values)
            if (n > 0 && (all || box == InBag)) t[id] = t.GetValueOrDefault(id) + n;
        return t;
    }

    /// <summary>The stacks in the bag now, the currencies the Cube shows among them; null when unknown.</summary>
    public int? BagStacks { get { lock (_gate) return KnownAt == null ? null : _stacks.Values.Count(s => s.Container == InBag) + _money.Count; } }

    /// <summary>The bag's items at the first snapshot since the tracker started; empty before one.</summary>
    public Dictionary<long, long> FirstTotals { get { lock (_gate) return new Dictionary<long, long>(_first); } }

    /// <summary>The gear worn at the last snapshot, by slot, with its enhancement level; null when the inventory is unknown.</summary>
    public List<(long ItemId, int Slot, int Level)>? WornGear() { lock (_gate) return KnownAt == null ? null : _worn.OrderBy(w => w.Slot).ToList(); }

    /// <summary>A currency's amount now, null when unknown.</summary>
    public long? Money(CurrencyKind k) { lock (_gate) return KnownAt != null && _money.TryGetValue(k, out var v) ? v : null; }

    /// <summary>The container the game keeps the gear worn in, and the bag's (its Cube).</summary>
    public const int Worn = 11, InBag = 1;
}
