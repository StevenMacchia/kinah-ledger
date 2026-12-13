using System.Collections.Concurrent;
using System.Text;
using KinahLedger.Session;

namespace KinahLedger.Packets;

/// <summary>
/// Packet reading (Steven, 2026-11-13, after the AION 2 moderators allowed it): a copy of the game server's messages to this
/// PC, turned into Kinah, bound Kinah and Abyss Points changes by the release build's decoder (Packets/Decoder.cs; not part
/// of this source). Since 0.10.66 those three count from here (Session/TrackerSession.Packets.cs), the screen's reading of
/// them set aside while they do; packets.log says each change and, once a minute, how the screen's reading compared.
///
/// It only listens: the copy comes from Npcap or a raw socket (Packets/Sources.cs), filtered to the game's own server
/// connection, found from the game's process id in Windows' connection table. Nothing is sent, the game is never touched,
/// and no packet is kept: only the decoded changes go to the log (a PC that asked for a local recording keeps one, Packets/PacketLog.cs).
/// </summary>
public sealed class PacketReader : IDisposable, IBossFeed
{
    /// <summary>Options › Game reading › Read the game's network traffic. On by default; with neither Npcap nor admin it just says why it is off.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>One line for Options: what packet reading is doing.</summary>
    public string State { get; private set; } = "Waiting for the game";
    /// <summary>True while a capture runs on the game's connection.</summary>
    public bool On => _testOn || _thread is { IsAlive: true };
    /// <summary>True while the game watcher sees the game running.</summary>
    public bool GameRunning => _pids is { Count: > 0 };
    /// <summary>
    /// Since when the game has run with no server connection the reader can follow (a ping booster or VPN between the game
    /// and its server, typically: the connection then goes to this PC itself or through the booster's own port); null while
    /// it has one, or the game isn't running.
    /// </summary>
    public DateTime? NoServerSince { get; private set; }
    /// <summary>
    /// Tries the capture again at the next look (a quarter second while the game is connected) instead of after the minute's
    /// wait: Npcap was just installed (Ui/MainWindow.MeterBlock.cs). Nothing else needs a restart: wpcap.dll is loaded the
    /// first time a capture opens.
    /// </summary>
    public void RetryNow() => _failedAt = DateTime.MinValue;
    bool _testOn;
    /// <summary>For packet-test: reading as if a capture ran, the messages handed in by hand.</summary>
    internal void ReadingForTest() { _testOn = true; _testItems = true; _packetAt = PacketClock.Now; }
    bool _testItems;
    /// <summary>For packet-test: item changes as the decoder would report them (cut into updates by their batch).</summary>
    internal void ItemsForTest(params ItemChange[] changes) { _packetAt = PacketClock.Now; TakeItems(changes); }
    internal void AgreeItemsForTest(DateTime now) { lock (_gate) AgreeItems(now); }
    readonly Dictionary<CurrencyKind, long> _testAmounts = new();
    /// <summary>For packet-test: an amount as the decoder would report it (the change from the last one, or a baseline).</summary>
    internal void AmountForTest(CurrencyKind k, long amount, DateTime at)
    {
        _packetAt = DateTime.UtcNow;
        bool first = !_testAmounts.TryGetValue(k, out var was);
        _testAmounts[k] = amount;
        if (first || amount != was) Take(new CurrencyChange(at, k, first ? 0 : amount - was, amount, first));
    }
    internal void AgreeForTest() => Agree();

    /// <summary>
    /// For replay --pcap: one thing a recording's decoder gave (a currency change, one data chunk's item changes, a fight, a
    /// gather, an event's part), handed in at its own time as the capture thread would, so a replay of the trace counts with
    /// the game's data beside it as the live tracker did.
    /// </summary>
    internal void ReplayFeed(object ev, DateTime at)
    {
        _testOn = true; _testItems = true; _testFights = true; _testGathers = true; _packetAt = at;
        switch (ev)
        {
            case CurrencyChange c: Take(c); break;
            case IReadOnlyList<ItemChange> rows: TakeItems(rows); break;
            case FightEvent f:
                if (f.Kind == FightKind.RankPoints) Take(new CurrencyChange(f.At, CurrencyKind.RankPoints, f.Delta, f.Total, f.Delta == 0));
                TakeFight(f);
                break;
            case GatherResult g: TakeGather(g); break;
            case AreaEvent a: TakeArea(a); break;
        }
    }
    /// <summary>For replay --live-clock: the connection still sending at <paramref name="at"/>, as a live capture always is between the changes it decodes.</summary>
    internal void AliveForReplay(DateTime at) { if (at > _packetAt) _packetAt = at; }
    public string Kind { get; private set; } = "";
    public long Packets => Interlocked.Read(ref _packets);
    /// <summary>Messages and bundles the decoder read, its resyncs and its currency messages, for the log.</summary>
    public (long Messages, long Bundles, int Resyncs, int CurrencyMessages) DecoderStats => _decoder?.Stats ?? default;
    volatile SelfState? _self;
    DateTime _selfAt = DateTime.MinValue;
    /// <summary>The meter's health numbers: this connection's first data, whether its own id was told yet; the last tick while on.</summary>
    DateTime _connDataAt = DateTime.MinValue, _onTickAt = DateTime.MinValue;
    bool _connSelfTold;
    /// <summary>The decoder's last view of the player (interface 13; null before it or while not reading): diagnostics and the self-check.</summary>
    public SelfState? Self => On ? _self : null;
    /// <summary>When the current connection started being read (DateTime.MaxValue when not reading).</summary>
    public DateTime ReadingFrom { get { lock (_gate) return _readingSince; } }
    /// <summary>
    /// World boss timers from the game's world map (the decoder's version 5, Session/BossTimers.cs): filled while the map is
    /// open, saved, counted down in between. Read from any thread.
    /// </summary>
    public BossTimers Bosses { get; } = new(BossTimers.DefaultPath);
    /// <summary>
    /// Timed event timers (the decoder's version 6, Session/EventTimers.cs): the game's clock for the schedule's countdowns,
    /// and the event the player is in, from the event's own server. Read from any thread.
    /// </summary>
    public EventTimers Timers { get; } = new();
    /// <summary>
    /// The people asking to join the group the player leads (the decoder's version 11, Session/PartyApplicants.cs), for the
    /// Applicants window. Read from any thread; emptied when the game closes, when the player goes into a dungeon
    /// (<see cref="ApplicantsGone"/>) and when applications start coming to a new recruitment.
    /// </summary>
    public PartyApplicants Applicants { get; } = new();
    /// <summary>True while the reader gets the party finder's applications from the game (a decoder of interface version 11).</summary>
    public bool ReadsApplicants => On && _decoder?.ReadsApplicants == true;

    /// <summary>
    /// The player went into a dungeon (Steven, 2026-12-02: the applicants list "SHOULD DISAPPEAR AFTER YOU GO IN A DUNGEON"):
    /// the reader's own instance entry, or the session's place moving into one. Logged when anyone was on the list.
    /// </summary>
    public void ApplicantsGone(DateTime at, string why)
    {
        int n = Applicants.Clear(at);
        if (n > 0) Log($"{Local(at)}  party: {n} request{(n == 1 ? "" : "s")} put away ({why})");
    }

    /// <summary>Instances whose entry puts the applicants away: the dungeons, raids and trials, not the open world or an arena.</summary>
    internal static bool IsDungeon(ContentKind k) => k is ContentKind.Transcendence or ContentKind.Expedition or ContentKind.Sanctuary or ContentKind.Nightmare or ContentKind.AscensionTrial;

    /// <summary>A party finder event: into the Applicants list, logged.</summary>
    void TakeApplicant(PartyApplication a)
    {
        int older = Applicants.Take(a);
        if (older > 0) Log($"{Local(a.At)}  party: a new recruitment: {older} request{(older == 1 ? "" : "s")} to the last one put away");
        Log($"{Local(a.At)}  party: " + a.What switch
        {
            PartyApplication.Kind.Applied => $"{a.Name} asked to join ({(a.Class.Length > 0 ? a.Class : "class not known")}, level {a.Level}, item level {a.ItemLevel:N0}, Combat Power {a.CombatPower:N0}{(a.Server.Length > 0 ? ", " + a.Server : "")})",
            PartyApplication.Kind.Accepted => $"{a.Name} joined the group",
            PartyApplication.Kind.Removed => $"{a.Name}'s request went away",
            _ => "every request went away (the recruit closed, or you joined another group)",
        });
    }
    /// <summary>For packet-test: party finder events as the decoder would report them.</summary>
    internal void ApplicantForTest(PartyApplication a) => TakeApplicant(a);

    /// <summary>
    /// Each character's Odyle Energy (the decoder's version 15, Session/OdyleEnergy.cs), for the meter. The tracker's own
    /// unless a test hands in another.
    /// </summary>
    public OdyleEnergy Energy { get => _energy ?? OdyleEnergy.Shared; set => _energy = value; }
    OdyleEnergy? _energy;
    /// <summary>The character the tracker counts for now ("" before any was seen): a reading is kept for it.</summary>
    public Func<string> CharacterNow { get; set; } = () => Characters.Current?.Id ?? "";

    /// <summary>An Odyle Energy reading: kept for the character counted for, logged.</summary>
    void TakeEnergy(OdyleReading r)
    {
        Energy.Take(r, CharacterNow());
        Log($"{Local(r.At)}  Odyle Energy {r.Total:N0} ({r.Natural:N0} + {r.Extra:N0} charged; {r.Reason switch
        {
            OdyleReading.Why.List => "the list at a login or a server move",
            OdyleReading.Why.Refill => "the timed refill",
            OdyleReading.Why.Spent => "spent",
            OdyleReading.Why.Charged => $"charged by {r.ChargedBy:N0}",
            _ => "changed",
        }})");
    }
    /// <summary>For packet-test: Odyle Energy readings as the decoder would report them.</summary>
    internal void EnergyForTest(OdyleReading r) => TakeEnergy(r);
    /// <summary>Where the decoder comes from: the release build's native one; a test hands in its own.</summary>
    public static Func<IGameDecoder?> Decoders { get; set; } = NativeDecoder.TryOpen;

    IGameDecoder? _decoder;
    /// <summary>The character's whole inventory from the game's messages (Packets/BagBook.cs): unknown until a connection's snapshot.</summary>
    public BagBook Bag { get; } = new();
    /// <summary>True while the reader gets the inventory from the game (a decoder of interface version 8).</summary>
    public bool ReadsBag => On && (_testBag || _decoder?.ReadsBag == true);
    bool _testBag;
    /// <summary>For packet-test: inventory records as the decoder would report them.</summary>
    internal void BagForTest(params BagRecord[] rs) { _testBag = true; foreach (var r in rs) TakeBag(r); }

    void TakeBag(BagRecord r)
    {
        Bag.Take(r);
        if (r.Kind == BagRecord.End) Log($"{Local(r.At)}  the inventory: {r.Count:N0} stacks, from the game's message");
    }
    readonly ConcurrentQueue<CurrencyChange> _changes = new();
    readonly ConcurrentQueue<ItemBatch> _items = new();
    readonly ConcurrentQueue<FightEvent> _fights = new();
    readonly ConcurrentQueue<BossEvent> _bosses = new();
    const int MaxBosses = 20_000;   // a tracker that never drains them doesn't grow without end
    readonly ConcurrentQueue<AreaEvent> _areas = new();
    readonly ConcurrentQueue<object> _uncovered = new();
    readonly ConcurrentQueue<GatherResult> _gathers = new();
    readonly ConcurrentQueue<object> _uncoveredGathers = new();
    TcpStream _down = new();
    TcpTable.Link? _link;
    IPacketSource? _source;
    Thread? _thread;
    volatile bool _stop;
    DateTime _failedAt = DateTime.MinValue, _minuteAt = DateTime.UtcNow, _packetAt = DateTime.MinValue;
    long _packets;
    readonly object _gate = new();
    // per currency: when its baseline came (the first amount after a connection), and when the packets stopped agreeing
    readonly Dictionary<CurrencyKind, DateTime> _baseAt = new();
    readonly Dictionary<CurrencyKind, string> _broken = new();
    // the screen's readings set aside, and the packets' own changes, for the agreement check and the minute's line
    readonly List<(CurrencyKind K, long Amount, DateTime At)> _screen = new();
    readonly List<(CurrencyKind K, long Delta, DateTime At)> _seen = new();
    // per currency: the misses of the last five minutes (one currency's misses never stop another's count)
    readonly Dictionary<CurrencyKind, List<DateTime>> _misses = new();
    // a currency, or items, stopped: the screen's pickups still go through the check (the screen counts them), and a run
    // of them the packets all showed hands the count back (Recover)
    readonly List<(CurrencyKind K, long Amount, DateTime At)> _probation = new();
    readonly List<(long Id, DateTime At)> _itemProbation = new();
    readonly Dictionary<CurrencyKind, (int Agreed, DateTime Since)> _streak = new();
    (int Agreed, DateTime Since) _itemStreak;
    // items and crafts: the item changes seen (a rise, or a stack's first sight), the screen's item pickups and crafting
    // races set aside for the agreement check, the misses, and why either stopped
    readonly List<(long Id, long Delta, bool First, DateTime At)> _itemSeen = new();
    readonly List<(long Id, int Count, DateTime At, bool Late, object? Tag)> _screenItems = new();
    readonly List<(long Id, DateTime At)> _screenItemsAll = new();
    readonly List<DateTime> _craftSeen = new(), _screenCrafts = new(), _itemMisses = new(), _craftMisses = new();
    string? _itemsBroken, _craftsBroken;
    DateTime _readingSince = DateTime.MaxValue;
    /// <summary>What packets.log calls an item: the session's item list.</summary>
    public Func<long, string>? NameOf { get; set; }
    /// <summary>For the agreement check: whether crafting was under way at a time (a chat item line then is the craft's item).</summary>
    public Func<DateTime, bool>? CraftingAt { get; set; }

    /// <summary>Connections to the game's server read since the tracker started (login, a move to another server, the Abyss): 0 before the first.</summary>
    public int Connection { get; private set; }

    /// <summary>The player's Kinah as the game last said it (a change, or a connection's first amount) and when, null before any.</summary>
    public (long Amount, DateTime At)? Kinah { get { lock (_gate) return _kinah; } }
    (long Amount, DateTime At)? _kinah;

    /// <summary>A change the decoder found: kept for the agreement check, queued for counting, logged.</summary>
    void Take(CurrencyChange c)
    {
        Bag.Take(c);
        if (c.What == CurrencyKind.Kinah) lock (_gate) _kinah = (c.Amount, c.At);
        lock (_gate)
        {
            if (c.First) _baseAt[c.What] = c.At;
            else _seen.Add((c.What, c.Delta, c.At));
        }
        _changes.Enqueue(c); Arrived();
        Log($"{Local(c.At)}  {Name(c.What)} {(c.First ? "now" : Signed(c.Delta))} · {c.Amount:N0}");
    }

    /// <summary>A field boss from the world map's list: into the timers, and a line in packets.log when its state or spawn changed.</summary>
    void TakeBoss(BossSighting b)
    {
        if (!Bosses.Take(b)) return;
        string name = b.Name.Length > 0 ? b.Name : "a boss not named yet";
        string what = b.State switch
        {
            BossSighting.Kind.Alive => "up" + (b.Time is { } t1 ? $" since {Local(t1 + (b.ServerNow is { } s1 ? b.At - s1 : TimeSpan.Zero))}" : ""),
            BossSighting.Kind.Dead => b.Time is { } t2 && b.ServerNow is { } s2 ? $"spawns in {BossTimers.Countdown(t2 - s2)}" : "waiting",
            _ => "no timer",
        };
        Log($"{Local(b.At)}  world boss: {name}{(b.Place.Length > 0 ? $" ({b.Place})" : "")} {what}");
    }

    /// <summary>The next change for the tracker to count (TrackerSession.DrainPackets), null when there is none.</summary>
    public CurrencyChange? Next() => _changes.TryDequeue(out var c) ? c : null;

    // set when a change or an update is queued: the session's wait between screen passes ends on it, so a pickup's amount is
    // counted as it comes, not at the next pass (Steven, 2026-11-13: "if we're using packets these numbers should be instantaneous")
    readonly SemaphoreSlim _arrived = new(0, 1);
    void Arrived() { if (_arrived.CurrentCount == 0) try { _arrived.Release(); } catch (SemaphoreFullException) { } }
    /// <summary>Waits up to <paramref name="ms"/> for a change or an update to be queued; true when one was.</summary>
    public async Task<bool> WaitArrivedAsync(int ms, CancellationToken ct)
    {
        try { return await _arrived.WaitAsync(ms, ct); }
        catch (OperationCanceledException) { return false; }
    }
    /// <summary>True when changes or updates wait to be drained.</summary>
    public bool Pending => !_changes.IsEmpty || !_items.IsEmpty || !_fights.IsEmpty || !_areas.IsEmpty || !_gathers.IsEmpty;

    /// <summary>Item changes the decoder found, cut into the game's updates: kept for the agreement check, queued, logged.</summary>
    void TakeItems(IReadOnlyList<ItemChange> rows)
    {
        foreach (var r in rows) Bag.Take(r);
        // the session's id for each: an extra the item list lacks under the game's own id (Enhance Stone, Soul Codex, Oath
        // Coin...) is the extra the chat names, so its line and its rise are one pickup (2026-11-17: an auto-dismantle's
        // "Acquired Enhance Stone x23." was called a pickup the game never showed, and counted from the chat)
        if (FromGame is { } map) rows = rows.Select(r => map(r.ItemId) is var m && m != r.ItemId ? r with { ItemId = m } : r).ToList();
        foreach (var b in ItemBatch.Cut(rows))
        {
            lock (_gate) foreach (var r in b.Rows) _itemSeen.Add((r.ItemId, r.Delta, r.First, r.At));
            _items.Enqueue(b); Arrived();
            Log($"{Local(b.At)}  {string.Join(", ", b.Rows.Select(r => $"{ItemName(r.ItemId)} {(r.First ? "now" : Signed(r.Delta))} · {r.Total:N0}"))}{(b.Rows.Count > 1 ? $" (one update{(b.Fell ? ", something went down" : "")})" : "")}");
        }
    }
    string ItemName(long id) { try { return NameOf?.Invoke(id) ?? $"item {id}"; } catch (Exception) { return $"item {id}"; } }

    /// <summary>The session's id for the game's item id (ItemDictionary.FromGame); unset, the game's id.</summary>
    public Func<long, long>? FromGame { get; set; }

    /// <summary>
    /// One item or its bound twin: the chat's line names "Artisan's Refining Stone" for the game's "Artisan's Refining Stone
    /// (Bound)" (it reads "(Bound)" off, or guesses the plain name), and both are the same pickup (2026-11-17 12:41:40: the
    /// bound stone's rise found no line of its own id, the line found no rise of its own, and the drop was lost).
    /// </summary>
    bool Twin(long a, long b)
    {
        if (a == b) return true;
        string na = ItemName(a), nb = ItemName(b);
        return !na.StartsWith("item ", StringComparison.Ordinal) && string.Equals(UnboundName(na), UnboundName(nb), StringComparison.OrdinalIgnoreCase);
    }
    static string UnboundName(string n) => n.EndsWith(" (Bound)", StringComparison.OrdinalIgnoreCase) ? n[..^8] : n;

    /// <summary>The next boss parser event (klnet.dll version 4), null when there is none: only inside Transcendence, Expedition and Sanctuary, and a FeedGap when traffic was lost or a connection began.</summary>
    public BossEvent? NextBossEvent() => _bosses.TryDequeue(out var b) ? b : null;
    /// <summary>True when the decoder reads boss fights (the release build's klnet.dll, version 4).</summary>
    public bool ReadsBosses => _decoder?.ReadsBosses == true;
    /// <summary>
    /// Where the Parser takes its events as they are decoded, on this reader's own thread (Steven, 2026-11-14: "the parser
    /// needs to be SUPER low delay ... it needs to register in real time"): set by the session, they skip the queue and the
    /// session's pass. Unset (a test, before the session is up), they queue for <see cref="NextBossEvent"/>.
    /// </summary>
    public Action<BossEvent>? BossSink { get; set; }
    /// <summary>The kill events as they are decoded, for the Parser's runs and fights (the kill tally's queue still gets them too).</summary>
    public Action<FightEvent>? FightSink { get; set; }

    /// <summary>A boss parser event: to the Parser at once when it is listening, else queued; instance and pull edges logged.</summary>
    internal void TakeBoss(BossEvent b)
    {
        // the meter's health numbers (Session/Accuracy.cs, MeterHealth): a hit row with damage, the player's or another's
        if (b is DamageDealt { SourceId: not 0, Amount: > 0 } dd) MeterHealth.Hit(dd.SourceIsYou);
        // into a dungeon: the applicants to the group that went in are no longer waiting
        if (b is InstanceEntered { } entered && IsDungeon(entered.Kind)) ApplicantsGone(entered.At, $"into {(entered.Name.Length > 0 ? entered.Name : "a dungeon")}");
        if (BossSink is { } sink) { try { sink(b); } catch (Exception ex) { CrashLog.Write("parser", ex); } }
        else
        {
            while (_bosses.Count >= MaxBosses) _bosses.TryDequeue(out _);
            _bosses.Enqueue(b);
        }
        string? line = b switch
        {
            InstanceEntered e => $"into {e.Name} ({e.Kind})",
            InstanceLeft => "out of the instance",
            BossEngaged e => $"pull: {(e.Boss.Length > 0 ? e.Boss : "a boss")}",
            BossEnded e => $"pull ended: {e.Outcome}",
            _ => null,
        };
        if (line != null) Log($"{Local(b.At)}  boss parser: {line}");
    }

    int _pvpHits, _pvpOthers;
    readonly HashSet<uint> _pvpHitTargets = new();
    DateTime _pvpSince, _pvpLogged;

    /// <summary>A kill the player is in, a death or a Rank Points change: queued for the tracker, logged.</summary>
    void TakeFight(FightEvent f)
    {
        _fights.Enqueue(f); Arrived();
        if (FightSink is { } sink) { try { sink(f); } catch (Exception ex) { CrashLog.Write("parser", ex); } }
        if (_fights.Count > 4096) _fights.TryDequeue(out _);
        // the player's hits on enemy players and others' kills of players (version 12, the assists') come by the dozen: one
        // summary line a minute at most, never a line each
        if (f.Kind == FightKind.Hit || f.Flags.HasFlag(FightFlags.OtherKiller))
        {
            if (f.Kind == FightKind.Hit) { _pvpHits++; _pvpHitTargets.Add(f.VictimId); } else _pvpOthers++;
            if (_pvpSince == default) _pvpSince = f.At;
            if ((f.At - _pvpLogged).TotalSeconds >= 60)
            {
                Log($"{Local(f.At)}  since {Local(_pvpSince)}: {_pvpHits} hits of yours on {_pvpHitTargets.Count} enemy players, {_pvpOthers} players' deaths by others' hands");
                _pvpLogged = f.At; _pvpSince = default; _pvpHits = _pvpOthers = 0; _pvpHitTargets.Clear();
            }
            return;
        }
        Log($"{Local(f.At)}  " + (f.Kind == FightKind.RankPoints ? $"Rank Points {(f.Delta == 0 ? "now" : Signed(f.Delta))} · {f.Total:N0}"
            : f.Flags.HasFlag(FightFlags.VictimMe) ? $"died{(f.KillerName.Length > 0 ? " to " + f.KillerName : "")}{CpNote(f.KillerCp)}"
            : $"{(f.Flags.HasFlag(FightFlags.Mine) ? "killed" : "a kill naming no killer:")} {(f.Flags.HasFlag(FightFlags.VictimPlayer) ? "the player " + f.VictimName + CpNote(f.VictimCp) : f.Flags.HasFlag(FightFlags.VictimMonster) ? $"monster {f.MonsterId}" : "something")}"));
        static string CpNote(long cp) => cp > 0 ? $" (CP {cp:N0})" : "";
    }

    /// <summary>
    /// A timed event's part from its server, or a sample of the game's clock: into the timers; a part is queued for the
    /// session (an event run starts and ends from it, InstanceLog.GameSaid) and logged.
    /// </summary>
    void TakeArea(AreaEvent a)
    {
        Timers.Take(a);
        if (a.What == AreaEvent.Kind.Clock) return;
        _areas.Enqueue(a); Arrived();
        if (_areas.Count > 256) _areas.TryDequeue(out _);
        string name = a.Label.Length > 0 ? a.Label : $"an event the tracker doesn't know yet ({a.Code})";
        string what = a.What switch
        {
            AreaEvent.Kind.Phase => (a.Phase == AreaEvent.Stage.Preparing ? "getting ready" : a.Phase == AreaEvent.Stage.Over ? "over" : "under way")
                + (a.PhaseStart is { } ps && a.ServerNow is { } sv ? $" since {Local(ps + (a.At - sv))}" : ""),
            AreaEvent.Kind.Over => "over",
            _ => a.ServerMoved ? "left (the game moved to another server)" : "left",
        };
        Log($"{Local(a.At)}  event: {name} {what}");
    }

    /// <summary>The next part of a timed event for the tracker (TrackerSession.DrainPackets), null when there is none.</summary>
    public AreaEvent? NextArea() => _areas.TryDequeue(out var a) ? a : null;
    internal void AreaForTest(AreaEvent a) => TakeArea(a);

    /// <summary>The next fight event for the tracker (TrackerSession.DrainPackets), null when there is none.</summary>
    public FightEvent? NextFight() => _fights.TryDequeue(out var f) ? f : null;
    /// <summary>True while the reader gets the player's kills and deaths from the game (a decoder of interface version 3).</summary>
    public bool ReadsFights => On && (_testFights || _decoder?.ReadsFights == true);
    bool _testFights;
    internal void FightsForTest(FightEvent f) { _testFights = true; if (f.Kind == FightKind.RankPoints) Take(new CurrencyChange(f.At, CurrencyKind.RankPoints, f.Delta, f.Total, f.Delta == 0)); _fights.Enqueue(f); }

    // ---- gathering (interface version 7) ----
    // the attempts the traffic showed, the screen's attempts set aside for the agreement check, its misses, and why it stopped
    readonly List<DateTime> _gatherSeen = new();
    readonly HashSet<DateTime> _gatherTaken = new();
    readonly List<(DateTime At, bool Ok, object? Tag)> _screenGathers = new();
    readonly List<DateTime> _gatherMisses = new();
    string? _gathersBroken;
    bool _testGathers;

    /// <summary>A gathering attempt of the player's: kept for the agreement check, queued for counting, logged.</summary>
    void TakeGather(GatherResult g)
    {
        lock (_gate) { _gatherSeen.Add(g.At); }
        _gathers.Enqueue(g); Arrived();
        if (_gathers.Count > 4096) _gathers.TryDequeue(out _);
        string how = g.Outcome switch { GatherEnd.Upgrade => "the upgrade roll won", GatherEnd.Failed => "failed", _ => "worked" };
        Log($"{Local(g.At)}  gathered: {how}, {ItemName(g.ItemId)}{(g.Outcome == GatherEnd.Failed ? "" : $" x{g.Count}")}{(g.Attempt > 0 ? $" (try {g.Attempt} on this node)" : "")}");
    }
    /// <summary>For packet-test: gathering attempts as the decoder would report them.</summary>
    internal void GathersForTest(params GatherResult[] gs) { _testGathers = true; _packetAt = PacketClock.Now; foreach (var g in gs) TakeGather(g); }
    internal void AgreeGathersForTest(DateTime now) { lock (_gate) AgreeGathers(now); }

    /// <summary>The next gathering attempt for the tracker (TrackerSession.DrainPackets), null when there is none.</summary>
    public GatherResult? NextGather() => _gathers.TryDequeue(out var g) ? g : null;
    /// <summary>True while the reader gets the player's gathering from the game (a decoder of interface version 7).</summary>
    public bool ReadsGathers => On && (_testGathers || _decoder?.ReadsGathers == true);
    /// <summary>Whether the packets count gathering attempts at <paramref name="at"/>: reading them on a live connection since a while before, and not stopped.</summary>
    public bool CountingGathers(DateTime at)
    {
        if (!ReadsGathers || (PacketClock.Now - _packetAt).TotalSeconds > 15) return false;
        lock (_gate) return _gathersBroken == null && at > (_testGathers ? DateTime.MinValue : _readingSince).AddSeconds(4);
    }
    /// <summary>Why the packets stopped counting gathering, or null while they count.</summary>
    public string? GathersBroken { get { lock (_gate) return _gathersBroken; } }
    /// <summary>A gathering attempt the screen read (a bar race, a result whose race went unseen, a failure line) while the packets count them, for the agreement check. Tag: the attempt, handed back by <see cref="NextUncoveredGather"/> when the traffic didn't show it.</summary>
    public void ScreenSawGather(DateTime at, bool ok, object? tag) { lock (_gate) _screenGathers.Add((at, ok, tag)); }
    /// <summary>A screen attempt the agreement check found the traffic didn't show: the screen's to count after all.</summary>
    public object? NextUncoveredGather() => _uncoveredGathers.TryDequeue(out var o) ? o : null;
    /// <summary>For packet-test: what the agreement check decided for each screen attempt it judged ("covered", "not shown").</summary>
    public List<string> GatherVerdicts { get; } = new();

    /// <summary>
    /// The agreement check for gathering (under _gate): a screen attempt 15 s old or more is covered by an attempt of the
    /// traffic's from 10 s before it to 3 s after (the bar's race lands a moment after the game's result, a failure line up to
    /// 2 s, a result read late is dated by the result), each covering one; nothing there is a miss, and the screen's attempt
    /// counts after all. Three misses in five minutes and gathering goes back to the screen.
    /// </summary>
    void AgreeGathers(DateTime now)
    {
        foreach (var s in _screenGathers.Where(s => (now - s.At).TotalSeconds >= 15).ToList())
        {
            _screenGathers.Remove(s);
            var own = _gatherSeen.Where(g => (s.At - g).TotalSeconds is >= -3 and <= 10 && !_gatherTaken.Contains(g)).OrderBy(g => Math.Abs((s.At - g).TotalSeconds)).ToList();
            if (own.Count > 0) { _gatherTaken.Add(own[0]); GatherVerdicts.Add("covered"); continue; }
            GatherVerdicts.Add("not shown");
            if (s.Tag != null) _uncoveredGathers.Enqueue(s.Tag);
            _gatherMisses.Add(now); _gatherMisses.RemoveAll(m => (now - m).TotalMinutes > 5);
            Log($"{Local(now)}  the screen read a gathering attempt ({(s.Ok ? "worked" : "failed")}) at {Local(s.At)} that the game's messages didn't show: counted from the screen");
            if (_gatherMisses.Count >= 3 && _gathersBroken == null)
            {
                _gathersBroken = "the screen read three gathering attempts in five minutes that the game's messages didn't show";
                Log($"{Local(now)}  gathering: {_gathersBroken}; the screen counts it again");
                CrashLog.Note($"packets: {_gathersBroken}; the screen counts it again");
            }
        }
        _gatherSeen.RemoveAll(g => (now - g).TotalMinutes > 2);
        _gatherTaken.RemoveWhere(g => (now - g).TotalMinutes > 2);
    }

    /// <summary>The next inventory update for the tracker (TrackerSession.DrainPackets), null when there is none.</summary>
    public ItemBatch? NextItems() => _items.TryDequeue(out var b) ? b : null;

    /// <summary>A screen pickup the agreement check found the traffic didn't count (never showed it, or showed only a stack's first sight): the screen's to count after all.</summary>
    public object? NextUncovered() => _uncovered.TryDequeue(out var o) ? o : null;

    /// <summary>True while the decoder reads item changes on a live connection (the release build's klnet.dll, version 2).</summary>
    bool ItemsOn => On && (PacketClock.Now - _packetAt).TotalSeconds <= 15 && (_testItems || _decoder?.ReadsItems == true);
    DateTime ReadingSince => _testItems ? DateTime.MinValue : _readingSince;

    /// <summary>Whether the packets count item pickups at <paramref name="at"/>: reading items since a while before, and not stopped.</summary>
    public bool CountingItems(DateTime at) { if (!ItemsOn) return false; lock (_gate) return _itemsBroken == null && at > ReadingSince.AddSeconds(4); }

    /// <summary>Whether the packets read the inventory's updates at <paramref name="at"/>, counting farming's pickups or not (an event's rewards are read either way).</summary>
    public bool ReadsItemsAt(DateTime at) => ItemsOn && at > ReadingSince.AddSeconds(4);

    /// <summary>Whether the packets count crafts at <paramref name="at"/>: what each craft made, and the tries that made nothing.</summary>
    public bool CountingCrafts(DateTime at) { if (!ItemsOn) return false; lock (_gate) return _craftsBroken == null && at > ReadingSince.AddSeconds(4); }

    /// <summary>Why the packets stopped counting items, or crafts; null while they count.</summary>
    public string? ItemsBroken { get { lock (_gate) return _itemsBroken; } }
    public string? CraftsBroken { get { lock (_gate) return _craftsBroken; } }

    /// <summary>An item pickup the screen read and the packets count instead, for the agreement check. Late: a chat line, counted from the screen if the traffic didn't count it (<see cref="NextUncovered"/>).</summary>
    public void ScreenSawItem(long id, int count, DateTime at, bool late, object? tag)
    {
        lock (_gate)
        {
            _screenItems.Add((id, count, at, late, tag));
            _screenItemsAll.Add((id, at)); _screenItemsAll.RemoveAll(s => (at - s.At).TotalMinutes > 2);
            if (tag != null) { _chatItemsAll.Add((id, at)); _chatItemsAll.RemoveAll(s => (at - s.At).TotalMinutes > 2); }
        }
    }
    readonly List<(long Id, DateTime At)> _chatItemsAll = new();
    /// <summary>Whether the chat (not the loot list) said a pickup of the item, or of its bound twin, within <paramref name="seconds"/> of <paramref name="at"/>: its say on the pickup is in.</summary>
    public bool ChatNearItem(long id, DateTime at, double seconds) { lock (_gate) return _chatItemsAll.Any(s => Math.Abs((s.At - at).TotalSeconds) <= seconds && Twin(s.Id, id)); }

    /// <summary>Whether the screen read a pickup of the item, or of its bound twin, within <paramref name="seconds"/> of <paramref name="at"/>.</summary>
    public bool ScreenNearItem(long id, DateTime at, double seconds) { lock (_gate) return _screenItemsAll.Any(s => Math.Abs((s.At - at).TotalSeconds) <= seconds && Twin(s.Id, id)); }

    /// <summary>The traffic showed a craft's materials or its item at <paramref name="at"/>.</summary>
    public void CraftSeen(DateTime at) { lock (_gate) { _craftSeen.Add(at); _craftSeen.RemoveAll(c => (at - c).TotalMinutes > 2); } }

    // when the traffic lost bytes (TcpStream gave up on a hole), the last two minutes
    readonly List<DateTime> _gapsAt = new();
    DateTime _dataAt = DateTime.MinValue;
    /// <summary>Whether the traffic lost bytes between <paramref name="from"/> and <paramref name="to"/>.</summary>
    public bool GapBetween(DateTime from, DateTime to) { lock (_gate) return _gapsAt.Any(g => g >= from.AddSeconds(-1) && g <= to.AddSeconds(1)); }
    /// <summary>For packet-test: the traffic lost bytes at <paramref name="at"/>.</summary>
    internal void GapForTest(DateTime at) { lock (_gate) _gapsAt.Add(at); }

    /// <summary>A race the crafting panel finished while the packets count crafts, for the agreement check.</summary>
    public void ScreenSawCraft(DateTime at) { lock (_gate) _screenCrafts.Add(at); }

    /// <summary>
    /// Whether the packets count <paramref name="k"/> at <paramref name="at"/>: reading now, its baseline in a while before
    /// (a line within 4 s after the baseline is the pickup that baseline came with: the chat's), and not broken.
    /// </summary>
    public bool Counting(CurrencyKind k, DateTime at)
    {
        if (!On || (PacketClock.Now - _packetAt).TotalSeconds > 15) return false;
        lock (_gate) return !_broken.ContainsKey(k) && _baseAt.TryGetValue(k, out var b) && at > b.AddSeconds(4);
    }

    /// <summary>Why the packets stopped counting <paramref name="k"/>, or null.</summary>
    public string? Broken(CurrencyKind k) { lock (_gate) return _broken.GetValueOrDefault(k); }

    /// <summary>A pickup the screen read (a chat line, the counter, the loot list) and the packets count instead: kept for the agreement check.</summary>
    public void ScreenSaw(CurrencyKind k, long amount, DateTime at) { lock (_gate) { _screen.Add((k, amount, at)); _screenAll.Add((k, at)); _screenAll.RemoveAll(s => (at - s.At).TotalMinutes > 2); } }
    // every screen reading set aside, kept two minutes (the agreement check takes its own copy off _screen)
    readonly List<(CurrencyKind K, DateTime At)> _screenAll = new();

    /// <summary>
    /// A stopped count comes back after this many of the screen's pickups in a row that the packets showed, the first at
    /// least <see cref="RecoverMinutes"/> before (2026-12-01: a stop lasted until the tracker restarted, and the screen read
    /// everything at full pace for a day, about a quarter of a core; Kinah, bound Kinah, Abyss Points, Rank Points and items
    /// had each stopped once or more in two days, most from a burst of misread lines).
    /// </summary>
    public const int RecoverAgreed = 8;
    public const double RecoverMinutes = 3;

    /// <summary>
    /// Whether the packets showed a change of <paramref name="k"/> around a screen pickup at <paramref name="at"/>. The chat
    /// can drop "(Bound)" from a misread line, so a change of the other Kinah of the same amount covers it too (2026-11-30
    /// 12:53: three kills' "Kina (Bound)" lines read as plain Kina stopped the Kinah count).
    /// </summary>
    bool Showed(CurrencyKind k, long amount, DateTime at)
    {
        bool Around(DateTime t) => (t - at).TotalSeconds is var d && d <= 10 && d >= -10 - ScreenLagSeconds;
        CurrencyKind? twin = k switch { CurrencyKind.Kinah => CurrencyKind.BoundKinah, CurrencyKind.BoundKinah => CurrencyKind.Kinah, _ => null };
        return _seen.Any(p => Around(p.At) && (p.K == k || p.K == twin && p.Delta == amount));
    }

    /// <summary>
    /// A pickup the screen read and counts itself because the packets stopped counting <paramref name="k"/>: still checked
    /// against the packets, and a run of <see cref="RecoverAgreed"/> they all showed hands the count back.
    /// </summary>
    public void ScreenSawWhileStopped(CurrencyKind k, long amount, DateTime at) { lock (_gate) if (_broken.ContainsKey(k)) _probation.Add((k, amount, at)); }

    /// <summary>An item pickup the chat read while the packets stopped counting items: the same check, for the count to come back.</summary>
    public void ScreenSawItemWhileStopped(long id, DateTime at) { lock (_gate) if (_itemsBroken != null) _itemProbation.Add((id, at)); }

    /// <summary>Whether the screen read a pickup of <paramref name="k"/> within <paramref name="seconds"/> of <paramref name="at"/> (and the packets count it instead).</summary>
    public bool ScreenNear(CurrencyKind k, DateTime at, double seconds) { lock (_gate) return _screenAll.Any(s => s.K == k && Math.Abs((s.At - at).TotalSeconds) <= seconds); }

    /// <summary>Every few seconds from the game watcher: follows the game's server connection, checks agreement, writes the minute's line.</summary>
    public void Tick(IReadOnlyCollection<uint> gamePids, SessionEngine? chat)
    {
        _pids = gamePids;
        // the meter's health numbers: the seconds the reader was on, tick to tick
        var tickAt = DateTime.UtcNow;
        if (On && _onTickAt != DateTime.MinValue) MeterHealth.ReaderOn((tickAt - _onTickAt).TotalSeconds);
        _onTickAt = On ? tickAt : DateTime.MinValue;
        try { lock (_tickGate) TickCore(gamePids); Agree(); Minute(); }
        catch (Exception ex) { CrashLog.Write("packet reading", ex); State = "Off: " + ex.Message; StopCapture(); }
        _watch ??= new Timer(_ => Watch(), null, WatchMs, WatchMs);
    }

    // the game sends the whole inventory a second or two after it connects to a server (18:49:42.4 for a connection opened
    // at 18:49:40.8 on 2026-11-13), and the watcher's tick comes every 5 s: so a quarter-second look at the game's
    // connections between ticks, which starts reading a new one at once
    const int WatchMs = 250;
    Timer? _watch;
    IReadOnlyCollection<uint>? _pids;
    readonly object _tickGate = new();
    void Watch()
    {
        if (!Enabled || _pids is not { Count: > 0 } pids || _testOn) return;
        try
        {
            if (!Monitor.TryEnter(_tickGate)) return;
            try
            {
                var game = TcpTable.GameServer(TcpTable.Of(pids));
                if (game != null && game != _link) TickCore(pids);
            }
            finally { Monitor.Exit(_tickGate); }
        }
        catch (Exception ex) { CrashLog.Write("packet reading (the quick look)", ex); }
    }

    void TickCore(IReadOnlyCollection<uint> gamePids)
    {
        if (!Enabled) { StopCapture(); NoServerSince = null; State = "Off in Options"; return; }
        if (gamePids.Count == 0) { StopCapture(); NoServerSince = null; Applicants.Clear(); State = "Waiting for the game"; return; }
        var game = TcpTable.GameServer(TcpTable.Of(gamePids));
        if (game == null) { StopCapture(); NoServerSince ??= DateTime.UtcNow; State = "Waiting for the game to connect to its server"; return; }
        NoServerSince = null;
        // another server (an event, the Abyss, a relog): a new stream; the amounts carry on across it
        if (_link != null && game != _link)
        {
            var now = DateTime.UtcNow;
            Log($"{Local(now)}  the game moved to {game.Remote}:{game.RemotePort}");
            StopCapture();
            // off the event's server without its "closed": the event is left all the same
            if (Timers.Current(now) is { LeftAt: null } live) TakeArea(new AreaEvent(now, null, AreaEvent.Kind.Closed, live.Stage, null, live.Family, live.Name, "", 0, ServerMoved: true));
        }
        if (!On && (DateTime.UtcNow - _failedAt).TotalSeconds >= 60) StartCapture(game);
    }

    void StartCapture(TcpTable.Link game)
    {
        // this build reads no traffic without the decoder (a build from the public source): the screen counts, as before
        _decoder ??= Decoders();
        if (_decoder == null) { State = "Off: this build can't read the game's traffic (the downloaded tracker can)"; _failedAt = DateTime.UtcNow; return; }
        var src = PacketSources.Open(game, out var why);
        if (src == null)
        {
            _failedAt = DateTime.UtcNow;
            string was = State;
            State = PacketSources.NpcapInstalled ? "Off: " + why : "Off: install Npcap (npcap.com) to count from the game's traffic";
            if (State != was) Log($"{Local(DateTime.UtcNow)}  packet reading off: {why}");
            return;
        }
        _source = src; _link = game; Kind = src.Kind;
        // a new connection starts from a fresh amount: the chat counted while nothing was read, so the first message is a baseline
        var dec = _decoder;
        dec.Reset(); lock (_gate) { _baseAt.Clear(); _readingSince = DateTime.UtcNow; }
        _self = null; _selfAt = DateTime.MinValue;
        _connDataAt = DateTime.MinValue; _connSelfTold = false;
        Connection++;
        MeterHealth.Connection();
        if (dec.ReadsBosses) TakeBoss(new FeedGap(DateTime.UtcNow));   // a new connection: the Parser's pull, if any, doesn't continue
        Bag.Unknown();
        var rows = new List<ItemChange>();
        _down = new TcpStream
        {
            OnData = (d, at) =>
            {
                _dataAt = at;
                if (_connDataAt == DateTime.MinValue) _connDataAt = at;
                dec.Feed(d, at);
                while (dec.NextBag() is { } bg) TakeBag(bg);
                while (dec.Next() is { } ch) Take(ch);
                rows.Clear();
                while (dec.NextItem() is { } it) rows.Add(it);
                if (rows.Count > 0) TakeItems(rows);
                while (dec.NextBoss() is { } boss) TakeBoss(boss);
                while (dec.NextAreaEvent() is { } area) TakeArea(area);
                while (dec.NextGather() is { } gr) TakeGather(gr);
                while (dec.NextApplicant() is { } ap) TakeApplicant(ap);
                while (dec.NextEnergy() is { } en) TakeEnergy(en);
                while (dec.NextFight() is { } f)
                {
                    // Rank Points are a currency too (0.10.76): counted, checked against the chat and logged like Abyss Points
                    if (f.Kind == FightKind.RankPoints) Take(new CurrencyChange(f.At, CurrencyKind.RankPoints, f.Delta, f.Total, f.Delta == 0));
                    TakeFight(f);
                }
                while (dec.NextBossEvent() is { } b) TakeBoss(b);
                while (dec.NextHit() is { } h) TakeBoss(h);   // the hit stream: the Parser's depth (never logged line by line)
                // who the decoder takes the player to be, a snapshot a second (read here, on the thread that feeds it)
                if ((at - _selfAt).TotalSeconds >= 1 || at < _selfAt) { _self = dec.Self; _selfAt = at; SelfHealth(_self, at); }
            },
            OnGap = () =>
            {
                dec.Gap();
                if (dec.ReadsBosses) TakeBoss(new FeedGap(_dataAt == DateTime.MinValue ? DateTime.UtcNow : _dataAt));
                lock (_gate) { var at = _dataAt == DateTime.MinValue ? DateTime.UtcNow : _dataAt; _gapsAt.Add(at); _gapsAt.RemoveAll(g => (at - g).TotalMinutes > 2); }
            },
        };
        _stop = false;
        _thread = new Thread(Run) { IsBackground = true, Name = "packet reading", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
        State = $"On ({Kind}): counting Kinah, bound Kinah, Abyss Points{(dec.ReadsItems ? ", item pickups and crafts" : "")}{(dec.ReadsFights ? ", your kills and deaths" : "")}{(dec.ReadsGathers ? ", your gathering" : "")}{(dec.ReadsBag ? ", your inventory" : "")} from the game's server {game.Remote}:{game.RemotePort}";
        Log($"{Local(DateTime.UtcNow)}  reading {game.Remote}:{game.RemotePort} → {game.Local}:{game.LocalPort} with {Kind}");
    }

    void Run()
    {
        var src = _source!; var link = _link!;
        try
        {
            while (!_stop)
            {
                if (src.Next() is not { } p) continue;
                if (TcpSegment.Parse(p.Ip) is not { } s) continue;
                // the server's messages to this PC only (what this PC sends looked encrypted, and says nothing we need)
                if (s.SrcPort != link.RemotePort || s.DstPort != link.LocalPort || !s.Src.Equals(link.Remote)) continue;
                Interlocked.Increment(ref _packets);
                _packetAt = DateTime.UtcNow;
                _down.Add(s.Seq, s.Payload, p.At, s.Syn);
            }
        }
        catch (Exception ex) when (!_stop)
        {
            CrashLog.Write("packet reading", ex);
            State = "Off: " + ex.Message;
            _failedAt = DateTime.UtcNow;
        }
        finally { try { src.Dispose(); } catch (Exception) { } }
    }

    /// <summary>
    /// The meter's health numbers from the once-a-second look at the player: the own id known, and on the connection's first
    /// look that knows it, the wait from the connection's first data (to the decoder's own "since" when it falls in between).
    /// </summary>
    internal void SelfHealth(SelfState? s, DateTime at)
    {
        if (s is not { Known: true }) return;
        MeterHealth.SelfSeen();
        if (_connSelfTold) return;
        _connSelfTold = true;
        var first = _connDataAt == DateTime.MinValue ? at : _connDataAt;
        var known = s.Since is { } since && since >= first && since <= at ? since : at;
        MeterHealth.SelfFound((known - first).TotalSeconds);
    }
    /// <summary>For the self-test: a new connection whose first data came at <paramref name="firstData"/>.</summary>
    internal void ConnectionForTest(DateTime firstData) { _connDataAt = firstData; _connSelfTold = false; MeterHealth.Connection(); }

    void StopCapture()
    {
        _stop = true;
        _thread?.Join(1000);
        _thread = null; _source = null; _link = null;
    }

    /// <summary>
    /// The agreement check: a pickup the screen read 15 s ago or more, of a currency the packets count, that the packets show
    /// no change of within 10 s either side, is a miss. Three misses of one currency in five minutes and the packets stop
    /// counting it (the message changed, a patch): the screen counts it again, and packets.log says so.
    /// </summary>
    void Agree()
    {
        var now = PacketClock.Now;
        lock (_gate)
        {
            foreach (var s in _screen.Where(s => (now - s.At).TotalSeconds >= 15).ToList())
            {
                _screen.Remove(s);
                if (Showed(s.K, s.Amount, s.At)) continue;
                if (!_misses.TryGetValue(s.K, out var misses)) _misses[s.K] = misses = new();
                misses.Add(now);
                misses.RemoveAll(m => (now - m).TotalMinutes > 5);
                if (misses.Count >= 3 && !_broken.ContainsKey(s.K))
                {
                    _broken[s.K] = $"the chat read {Name(s.K)} three times in five minutes that the game's messages didn't show";
                    _streak[s.K] = (0, now);
                    Log($"{Local(now)}  {Name(s.K)}: {_broken[s.K]}; the screen counts it again");
                    CrashLog.Note($"packets: {_broken[s.K]}; the screen counts it again");
                }
            }
            foreach (var s in _probation.Where(s => (now - s.At).TotalSeconds >= 15).ToList())
            {
                _probation.Remove(s);
                if (!_broken.ContainsKey(s.K)) continue;
                (int Agreed, DateTime Since) st = _streak.TryGetValue(s.K, out var was) ? was : (0, now);
                _streak[s.K] = st = Showed(s.K, s.Amount, s.At) ? (st.Agreed + 1, st.Since) : (0, now);
                if (st.Agreed >= RecoverAgreed && (now - st.Since).TotalMinutes >= RecoverMinutes)
                {
                    _broken.Remove(s.K); _misses.Remove(s.K); _streak.Remove(s.K);
                    _probation.RemoveAll(x => x.K == s.K);
                    Log($"{Local(now)}  {Name(s.K)}: the game's messages showed the chat's last {st.Agreed} pickups; they count it again");
                    CrashLog.Note($"packets: {Name(s.K)} agreed {st.Agreed} times in a row since it stopped; the game's messages count it again");
                }
            }
            _seen.RemoveAll(p => (now - p.At).TotalMinutes > 2);
            AgreeItems(now);
            AgreeGathers(now);
            _itemSeen.RemoveAll(p => (now - p.At).TotalMinutes > 2);
            _risesTaken.RemoveWhere(r => (now - r.At).TotalMinutes > 2);
        }
    }

    /// <summary>How near a screen pickup an item rise covers it: the game's update lands about 1.5 s before the chat line (up to 4.5 s), never much after.</summary>
    const double ItemBefore = 8, ItemAfter = 0.5;
    /// <summary>How long before its rise a chat line may be dated: the settle dates a line from when its reads began to garble.</summary>
    const double BackdatedSeconds = 15;
    /// <summary>
    /// How much later than usual the screen may date a pickup line: while it is the backup (TrackerSession.ScreenBackup) the
    /// chat is read every few seconds, and a line a busy chat scrolled past one read is counted from the next reads that show
    /// it, up to 20 s after it came. A change that long before still covers that line (each item rise still covers one line).
    /// </summary>
    public double ScreenLagSeconds { get; set; }
    readonly HashSet<(long Id, DateTime At)> _risesTaken = new();

    /// <summary>
    /// How long before a chat line a rise of its item that already covered a line still covers this one (the same line read
    /// again: a window over the chat, then the chat shown once more), and how long a rise the tracker didn't count (the
    /// Market open, a reward screen, a base) covers the item's lines: a window over the chat can hide a bought item's line
    /// for minutes, and when it shows it is no pickup (Steven, 2026-11-13 18:35: two Wrathful Ego bought, counted as drops
    /// 23 s later).
    /// </summary>
    public const double RereadSeconds = 60, ExcludedSeconds = 300;
    readonly List<(long Id, DateTime At, string Why)> _itemExcluded = new();

    /// <summary>
    /// The session counted a stack's first sight itself (a gather's own report said what it gave): the item's lines are
    /// covered by that count as by any rise, and none is counted again from the chat.
    /// </summary>
    public void CountedFirstSight(long id, long n, DateTime at) { lock (_gate) _itemSeen.Add((id, n, false, at)); }

    /// <summary>
    /// Whether <paramref name="id"/> went up again after <paramref name="after"/> and by <paramref name="upTo"/>, by the
    /// game's own time, drained by the session or not yet: a chat line read after that rise is the next pickup's.
    /// </summary>
    public bool RoseAfter(long id, DateTime after, DateTime upTo)
    {
        lock (_gate) return _itemSeen.Any(p => p.Id == id && !p.First && p.Delta > 0 && p.At > after && p.At <= upTo);
    }

    /// <summary>
    /// Whether the traffic showed <paramref name="id"/>'s stack only for the first time just before <paramref name="at"/>
    /// (its earlier amount not known, so the update couldn't say how many came) and nothing counted it: a chat line for it
    /// then is that pickup, and counts at once, not after the agreement check's 15 s.
    /// </summary>
    public bool FirstSightNear(long id, DateTime at)
    {
        lock (_gate)
            return _itemSeen.Any(p => p.Id == id && p.First && (p.At - at).TotalSeconds is >= -ItemBefore and <= ItemAfter)
                && !_itemSeen.Any(p => p.Id == id && !p.First && p.Delta > 0 && (p.At - at).TotalSeconds is >= -ItemBefore and <= ItemAfter);
    }

    /// <summary>A rise of an item the tracker didn't count as a pickup (<paramref name="why"/>: with the Market open, ...): it covers that item's chat lines for <see cref="ExcludedSeconds"/>.</summary>
    public void ItemExcluded(long id, DateTime at, string why)
    {
        lock (_gate) { _itemExcluded.Add((id, at, why)); _itemExcluded.RemoveAll(x => (at - x.At).TotalSeconds > ExcludedSeconds * 2); }
    }

    /// <summary>
    /// How long a rise an event run took as its reward covers its item's chat line. The reward screen holds the chat unread
    /// while it is up (as long as the player keeps it open), and a long reward list then scrolls by for 10 to 15 s: on
    /// 2026-11-15 the 16 items of Defend Shugo Merchants came in one update at 11:04:59.0 and their lines were read at
    /// 11:05:11.4, past <see cref="ItemBefore"/>. Seven of them were called misses and items went back to the screen.
    /// </summary>
    public const double RunRewardSeconds = ExcludedSeconds;
    sealed class RunRise { public long Id; public string Name = ""; public DateTime At; public long Left; public DateTime TakenAt = DateTime.MinValue; }
    readonly List<RunRise> _runRises = new();

    /// <summary>
    /// A rise an event run took as its reward from the game's item data (TrackerSession.GameRewards): it covers its item's
    /// chat lines up to <paramref name="count"/>, however late they show (<see cref="RunRewardSeconds"/>). Such a line is no
    /// pickup and no miss: the rise was counted. A line of another item, or past what the reward gave, is judged as any.
    /// A line names its item, and gear of one name has several ids (the chat's "Ethereal Helm" is not the id the game gave,
    /// 2026-11-15 07:05): a line of the rise's name is its item.
    /// </summary>
    public void RunTook(long id, string name, long count, DateTime at)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            _runRises.Add(new RunRise { Id = id, Name = name, At = at, Left = count });
            _runRises.RemoveAll(r => (at - r.At).TotalSeconds > RunRewardSeconds * 2);
        }
    }

    /// <summary>A run's reward rise of the item that covers a line read at <paramref name="lineAt"/> (null when none), its count taken down by the line's.</summary>
    RunRise? TakeRunRise(long id, int count, DateTime lineAt, DateTime? riseAt = null)
    {
        string name = ItemName(id);
        var r = _runRises.FirstOrDefault(x => Same(x, id, name) && x.Left > 0 && (riseAt is { } ra ? Math.Abs((x.At - ra).TotalSeconds) <= ItemAfter
            : (lineAt - x.At).TotalSeconds is >= -ItemAfter and <= RunRewardSeconds));
        if (r == null) return null;
        r.Left -= Math.Max(1, Math.Min(count, r.Left)); r.TakenAt = lineAt;
        return r;
    }
    static bool Same(RunRise r, long id, string name) => r.Id == id || (r.Name.Length > 0 && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>For packet-test: what the agreement check decided for each screen pickup it judged, oldest first ("covered", "covered: ...", "first sight", "not shown").</summary>
    public List<string> Verdicts { get; } = new();

    /// <summary>
    /// The agreement check for items and crafts (under _gate). A screen pickup 15 s old or more is covered by a rise of that
    /// item the traffic showed around it (left out: the traffic counted it); during a craft it is the craft's item (left
    /// out); a rise an event run took as its reward covers its line however late (<see cref="RunTook"/>); a first sight of
    /// that item's stack around it is the pickup the traffic couldn't count, and the screen counts
    /// it after all; another item's rise around it covers it too (a line that misread the name); nothing at all is a miss,
    /// and the screen counts it after all too. Three misses in five minutes and
    /// items go back to the screen. A crafting race the traffic showed nothing of within 12 s is a miss for crafts.
    /// </summary>
    void AgreeItems(DateTime now)
    {
        foreach (var s in _screenItems.Where(s => (now - s.At).TotalSeconds >= 15).ToList())
        {
            _screenItems.Remove(s);
            bool crafting = false;
            try { crafting = CraftingAt?.Invoke(s.At) == true; } catch (Exception) { }
            if (crafting) continue;
            double before = ItemBefore + ScreenLagSeconds;
            bool Near((long Id, long Delta, bool First, DateTime At) p) => (p.At - s.At).TotalSeconds is var d && d >= -before && d <= ItemAfter;
            // the item's own rise (each covers one line: the latest before it not taken yet); its stack's first sight (the
            // screen's to count, no miss); another item's rise (the line misread its name)
            var own = _itemSeen.Where(p => Near(p) && !p.First && p.Delta > 0 && Twin(p.Id, s.Id) && !_risesTaken.Contains((p.Id, p.At))).OrderByDescending(p => p.At).ThenBy(p => p.Id == s.Id ? 0 : 1).ToList();
            // ...else the first one soon after it: a line the settle dated from when its reads began to garble, before the rise
            // it is (2026-11-20 16:46: "Acquired Oricha", dated 16:46:01.0, the gather's +2 at 16:46:07.2; 12:22:37.5, an Odyle
            // line before three gathers' rises at 45 to 57 s: each counted a fourth time "the game's messages didn't show")
            if (own.Count == 0)
                own = _itemSeen.Where(p => (p.At - s.At).TotalSeconds is var d && d > ItemAfter && d <= BackdatedSeconds && !p.First && p.Delta > 0 && Twin(p.Id, s.Id) && !_risesTaken.Contains((p.Id, p.At)))
                    .OrderBy(p => p.At).ToList();
            if (own.Count > 0)
            {
                _risesTaken.Add((own[0].Id, own[0].At)); Verdicts.Add("covered");
                TakeRunRise(s.Id, s.Count, s.At, own[0].At);   // a run's reward read in time: that reward's line is in
                continue;
            }
            // an event run's reward from the game's update, its line read late (the reward screen over the chat, a long list
            // scrolling by): that line, counted with the rise, never a pickup or a miss. Its count used up, the same line read
            // again within a minute is that line still
            if (TakeRunRise(s.Id, s.Count, s.At) is { } rr)
            {
                Verdicts.Add("covered: the run's reward");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)}: the run's reward from the game's update at {Local(rr.At)}, {(s.At - rr.At).TotalSeconds:F1} s before: not counted again");
                continue;
            }
            if (_runRises.Any(x => Same(x, s.Id, ItemName(s.Id)) && x.Left <= 0 && (s.At - x.TakenAt).TotalSeconds is >= 0 and <= RereadSeconds))
            {
                Verdicts.Add("covered: the run's reward read again");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)} again: the run's reward, its line already in; not counted");
                continue;
            }
            // a rise the tracker didn't count (bought, a reward, in a base) before the line: the line is that item's, read
            // now, never a pickup, however late the chat showed it
            if (_itemExcluded.LastOrDefault(x => (s.At - x.At).TotalSeconds is >= -ItemAfter and <= ExcludedSeconds && Twin(x.Id, s.Id)) is { Why: not null } ex)
            {
                Verdicts.Add($"covered: {ex.Why}");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)}: the game's update of it at {Local(ex.At)} wasn't a pickup ({ex.Why}): not counted");
                continue;
            }
            // a rise of the item that already covered a line, a little before this one, and no new rise: the same line read
            // again (the chat covered by a window, then shown once more), not a second pickup
            if (_itemSeen.Any(p => !p.First && p.Delta > 0 && _risesTaken.Contains((p.Id, p.At)) && (s.At - p.At).TotalSeconds is >= 0 and <= RereadSeconds && Twin(p.Id, s.Id)))
            {
                Verdicts.Add("covered: read again");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)} again: its update was taken by an earlier line; not counted");
                continue;
            }
            if (_itemSeen.Any(p => Near(p) && p.Id == s.Id && p.First))
            {
                Verdicts.Add("first sight");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)}: the game's messages showed its stack only for the first time, so the screen counts it");
                if (s.Late && s.Tag != null) _uncovered.Enqueue(s.Tag);
                continue;
            }
            // another item's rise no line took (the line misread the name): it takes that rise. One gather that gives two
            // items (an ore and a Poko's Skin Bundle, 2026-11-14 13:09:57) is two rises, each its own line's: the ore's rise,
            // taken by the ore's line, never covered the bundle's line as well
            var other = _itemSeen.Where(p => Near(p) && p.Id != s.Id && !p.First && p.Delta > 0 && !_risesTaken.Contains((p.Id, p.At))).OrderByDescending(p => p.At).FirstOrDefault();
            if (other.At != default)
            {
                _risesTaken.Add((other.Id, other.At));
                Verdicts.Add("covered: another item");
                Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)}: taken as a misread of {ItemName(other.Id)}'s rise at {Local(other.At)}, which no line had: not counted again");
                continue;
            }
            Verdicts.Add("not shown");
            if (s.Late && s.Tag != null) _uncovered.Enqueue(s.Tag);
            if (!s.Late) continue;   // the loot list alone: no miss, nothing counted
            _itemMisses.Add(now); _itemMisses.RemoveAll(m => (now - m).TotalMinutes > 5);
            Log($"{Local(now)}  the screen read {ItemName(s.Id)} x{s.Count} at {Local(s.At)} that the game's messages didn't show: counted from the screen");
            if (_itemMisses.Count >= 3 && _itemsBroken == null)
            {
                _itemsBroken = "the chat read three item pickups in five minutes that the game's messages didn't show";
                _itemStreak = (0, now);
                Log($"{Local(now)}  items: {_itemsBroken}; the screen counts them again");
                CrashLog.Note($"packets: {_itemsBroken}; the screen counts them again");
            }
        }
        // items stopped: the chat's item lines still checked, and a run of them the packets all showed hands items back
        foreach (var s in _itemProbation.Where(s => (now - s.At).TotalSeconds >= 15).ToList())
        {
            _itemProbation.Remove(s);
            if (_itemsBroken == null) continue;
            double before = ItemBefore + ScreenLagSeconds;
            bool shown = _itemSeen.Any(p => p.Delta > 0 && Twin(p.Id, s.Id) && (p.At - s.At).TotalSeconds is var d && d >= -before && d <= ItemAfter);
            _itemStreak = shown ? (_itemStreak.Agreed + 1, _itemStreak.Since) : (0, now);
            if (_itemStreak.Agreed >= RecoverAgreed && (now - _itemStreak.Since).TotalMinutes >= RecoverMinutes)
            {
                Log($"{Local(now)}  items: the game's messages showed the chat's last {_itemStreak.Agreed} item pickups; they count them again");
                CrashLog.Note($"packets: items agreed {_itemStreak.Agreed} times in a row since they stopped; the game's messages count them again");
                _itemsBroken = null; _itemMisses.Clear(); _itemProbation.Clear(); _itemStreak = default;
                break;
            }
        }
        foreach (var c in _screenCrafts.Where(c => (now - c).TotalSeconds >= 15).ToList())
        {
            _screenCrafts.Remove(c);
            if (_craftSeen.Any(p => Math.Abs((p - c).TotalSeconds) <= 12)) continue;
            _craftMisses.Add(now); _craftMisses.RemoveAll(m => (now - m).TotalMinutes > 5);
            if (_craftMisses.Count >= 3 && _craftsBroken == null)
            {
                _craftsBroken = "the crafting panel finished three crafts in five minutes that the game's messages didn't show";
                Log($"{Local(now)}  crafts: {_craftsBroken}; the panel counts them again");
                CrashLog.Note($"packets: {_craftsBroken}; the panel counts them again");
            }
        }
    }

    void Minute()
    {
        var now = DateTime.UtcNow;
        if ((now - _minuteAt).TotalSeconds < 60) return;
        var from = _minuteAt; _minuteAt = now;
        List<string> parts;
        lock (_gate)
        {
            parts = Enum.GetValues<CurrencyKind>().Select(k =>
            {
                long pk = _seen.Where(p => p.K == k && p.At >= from && p.Delta > 0).Sum(p => p.Delta);
                int n = _seen.Count(p => p.K == k && p.At >= from && p.Delta > 0);
                long sc = _screen.Where(s => s.K == k && s.At >= from).Sum(s => s.Amount);
                return pk == 0 && sc == 0 ? "" : $"{Name(k)} +{pk:N0} in {n} (the screen read +{sc:N0}{(pk == sc ? ": agree" : "")})";
            }).Where(s => s.Length > 0).ToList();
            var rises = _itemSeen.Where(p => p.At >= from && !p.First && p.Delta > 0).ToList();
            if (rises.Count > 0) parts.Add($"items +{rises.Sum(p => p.Delta):N0} in {rises.Count} rises");
            int gathers = _gatherSeen.Count(g => g >= from);
            if (gathers > 0) parts.Add($"{gathers} gathering attempt{(gathers == 1 ? "" : "s")}");
        }
        if (!On && parts.Count == 0) return;
        Log($"{Local(now)}  minute: {(parts.Count == 0 ? "nothing picked up" : string.Join("; ", parts))} · {Packets:N0} packets, {DecoderStats.Messages:N0} messages, {_down.Gaps} gaps, {DecoderStats.Resyncs} resyncs");
    }

    static string Name(CurrencyKind k) => k switch { CurrencyKind.Kinah => "Kinah", CurrencyKind.BoundKinah => "bound Kinah", CurrencyKind.RankPoints => "Rank Points", _ => "Abyss Points" };

    /* ---------------- packets.log ---------------- */

    public static string LogPath => Path.Combine(CrashLog.Dir, "packets.log");
    const long LogMax = 2_000_000;
    static readonly object LogGate = new();

    internal static void Log(string line)
    {
        try
        {
            lock (LogGate)
            {
                var path = LogPath;
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > LogMax) File.Move(path, Path.Combine(CrashLog.Dir, "packets.old.log"), true);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch (Exception) { /* the log is for checking: never a reason to stop reading */ }
    }

    internal static string Local(DateTime utc) => utc.ToLocalTime().ToString("HH:mm:ss.f");
    static string Signed(long v) => v >= 0 ? $"+{v:N0}" : $"−{-v:N0}";

    public void Dispose() { _watch?.Dispose(); _watch = null; StopCapture(); _decoder?.Dispose(); _decoder = null; Bosses.Save(); }
}
