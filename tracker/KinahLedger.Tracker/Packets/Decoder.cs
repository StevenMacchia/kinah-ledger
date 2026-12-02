using System.Runtime.InteropServices;

namespace KinahLedger.Packets;

/// <summary>The currencies counted from the game's traffic.</summary>
/// <summary>The currencies counted from the game's traffic. Rank Points (0.10.76) come with the player's fights (interface version 3), not from <see cref="IGameDecoder.Next"/>.</summary>
public enum CurrencyKind { Kinah = 0, BoundKinah = 1, AbyssPoints = 2, RankPoints = 3 }

/// <summary>A change of a currency: how much, the amount now, and whether it is the first seen on a connection (a baseline, no change known).</summary>
public sealed record CurrencyChange(DateTime At, CurrencyKind What, long Delta, long Amount, bool First);

/// <summary>What happened to a stack of an item in the inventory.</summary>
public enum ItemOp { NewStack = 0, Changed = 1, Gone = 2 }

/// <summary>
/// A change of one stack of an item: the game's item id (the item list's), how much the stack changed and what it holds now.
/// First: the stack's earlier amount isn't known (the first change seen of it on a connection), so neither is the change.
/// Batch: the game's update it came in; the changes of one update came together (a craft's materials, a stack moved),
/// BatchRows of them, and BatchFell when something in that update went down.
/// </summary>
public sealed record ItemChange(DateTime At, long ItemId, ItemOp Op, long StackId, long Delta, long Total, bool First, int Batch, int BatchRows, bool BatchFell);

/// <summary>How a gathering attempt ended: it worked, its upgrade roll won (the better grade of the material), or it failed.</summary>
public enum GatherEnd { Worked = 0, Upgrade = 1, Failed = 2 }

/// <summary>
/// One gathering attempt of the player's, from the game's messages: the node (its id on this connection; a new node has a
/// new id), its kind when its appearance was seen (0 when not), how the attempt ended, what it gave and how many (0 on a
/// fail; the item is then what the node gives), and the attempt's number on that node (1 to 3, 0 when not seen).
/// </summary>
public sealed record GatherResult(DateTime At, long NodeId, long NodeKind, GatherEnd Outcome, long ItemId, int Count, int Attempt);

/// <summary>
/// A field boss as the game's world map lists it (the decoder's interface version 5). Key: which boss, the same every time
/// (opaque). Name, Place, Region: as the decoder knows them ("" when it doesn't). Time: for a dead boss its next spawn, for a
/// live one when it spawned, on the game server's clock; ServerNow: the server's clock when the list came (null when not
/// known yet), so the time left is Time minus ServerNow, whatever this PC's clock says.
/// </summary>
public sealed record BossSighting(DateTime At, DateTime? ServerNow, string Key, string Name, string Place, string Region, BossSighting.Kind State, DateTime? Time, bool First)
{
    public enum Kind { Dead = 0, Alive = 1, NoTimer = 2 }
}

/// <summary>
/// A timed event as the game's event server tells it (the decoder's interface version 6), or a sample of the game server's
/// clock. Clock: only ServerNow says anything (the server's clock at At; it comes on any server, a minute apart). Phase: a
/// part of the event opened (or was open when the player arrived), with PhaseStart its start on the server's clock when
/// known. Over: the event is over (its rewards come next). Closed: the part closed, the player left it; ServerMoved when the
/// tracker saw the game leave the event's server without being told. Family and Name: the event as the tracker's list names it
/// ("Shugo Festival", "Defend Shugo Merchants"), "" when not known. Code: the game's own name for the part, for the log when
/// the event isn't known yet.
/// </summary>
public sealed record AreaEvent(DateTime At, DateTime? ServerNow, AreaEvent.Kind What, AreaEvent.Stage Phase, DateTime? PhaseStart, string Family, string Name, string Code, uint Id, bool ServerMoved = false)
{
    public enum Kind { Clock = 0, Phase = 1, Over = 2, Closed = 3 }
    /// <summary>Where the event stands: getting ready (the lobby's countdown), under way, over.</summary>
    public enum Stage { Unknown = 0, Preparing = 1, UnderWay = 2, Over = 3 }
    /// <summary>The event's name to show: the game, else its family, else "".</summary>
    public string Label => Name.Length > 0 ? Name : Family;
}

/// <summary>
/// One record of the inventory's snapshot (the game sends the whole inventory at the start of each connection to its
/// server): Begin (Count: the stacks the game says it holds), Stack (an item's stack: its id on this connection, the amount,
/// the container; Currency when it is Kinah, bound Kinah or Abyss Points; Level a piece of gear's enhancement level, 0 for
/// anything else), End (Count: the stacks read).
/// </summary>
public sealed record BagRecord(DateTime At, int Kind, int Count, long ItemId, long StackId, long Amount, int Container, int Slot, CurrencyKind? Currency, int Level = 0)
{
    public const int Begin = 0, Stack = 1, End = 2;
}

/// <summary>
/// The party finder, as the leader of a recruit sees it (the decoder's interface version 11): someone applied to the
/// player's group (Applied, with what the application shows: name, class, level, item level, Combat Power, home server),
/// joined it (Accepted), was taken off the list (Removed), or every application went at once (Cleared: the recruit closed,
/// or the player went into another group; no applicant then). Key: the applicant, the same in every event of theirs
/// (opaque). AppliedAt: when they applied, on the game server's clock (null when not read); At is when it arrived. Listing:
/// the recruitment they applied to (opaque, "" when not known): another one than the last means a new recruitment.
/// </summary>
public sealed record PartyApplication(DateTime At, PartyApplication.Kind What, string Key, string Name, string Class, int Level, int ItemLevel, long CombatPower, string Server, DateTime? AppliedAt, string Listing = "")
{
    public enum Kind { Applied = 1, Accepted = 2, Removed = 3, Cleared = 4 }
}

/// <summary>
/// The character's Odyle Energy (the decoder's interface version 15): the pool that refills by itself (Natural: 15 every
/// three hours, up to the character's cap) and the pool the Odyle Energy items charged (Extra, up to 2,000). The character
/// has their sum; a run's final reward takes from the natural pool first. Why: List, the whole list at login, a character
/// switch or a move to another server (each instance's entry and exit); Refill, the timed refill; Spent; Charged, by an
/// item (ChargedBy how much).
/// </summary>
public sealed record OdyleReading(DateTime At, int Natural, int Extra, OdyleReading.Why Reason, int ChargedBy = 0)
{
    public enum Why { Other = 0, List = 1, Refill = 2, Spent = 3, Charged = 4 }
    public int Total => Natural + Extra;
}

/// <summary>
/// The decoder's boss parser row (klnet.dll version 4) before it becomes a <see cref="BossEvent"/>. Kind: 1 instance entered,
/// 2 left, 3 boss seen, 4 pull started, 5 pull ended, 6 group member, 7 member left, 8 damage, 9 boss HP, 10 a death, 11 the instance's mode.
/// </summary>
internal sealed record BossRow(DateTime At, int Kind, int Content, string Zone, int Pull, string Boss, long BossEntity, int Outcome,
    long Entity, string Name, string Class, bool Self, long CombatPower, long ItemLevel, long Amount, long Max, int Skill = 0);

/// <summary>Turns the decoder's boss rows into the Parser's events: keeps the roster (GroupChanged is the whole list) and the instance serial.</summary>
internal sealed class BossMapper
{
    readonly Dictionary<long, GroupMember> _group = new();
    long _instance;
    /// <summary>A death row carries its killer and killing skill (interface version 10); before, those fields meant nothing.</summary>
    public bool Killers { get; init; }
    /// <summary>
    /// Inside an instance (between its entered and left rows). There a damage row or hit with no pull (encounter 0) is trash's:
    /// a monster that is no boss's and no wave's, sent for the live meter (Steven, 2026-11-17: "this needs to track the dps
    /// but only LOG the bosses"); a decoder from before sends none.
    /// </summary>
    public bool Inside { get; private set; }

    public void Reset() { _group.Clear(); Inside = false; }

    public BossEvent? Map(BossRow r)
    {
        switch (r.Kind)
        {
            case 1:
                _group.Clear(); Inside = true;
                return new InstanceEntered(r.At, r.Content is >= 1 and <= 3 ? (ContentKind)r.Content : ContentKind.Other, r.Zone, ++_instance);
            case 2: _group.Clear(); Inside = false; return new InstanceLeft(r.At);
            case 4: return new BossEngaged(r.At, r.Boss, r.BossEntity);
            case 5: return new BossEnded(r.At, r.BossEntity, r.Outcome switch { 1 => BossOutcome.Kill, 2 => BossOutcome.Wipe, _ => BossOutcome.Left });
            case 6:
                _group[r.Entity] = new GroupMember(r.Entity, r.Name, r.Class, (int)Math.Clamp(r.CombatPower, 0, int.MaxValue), (int)Math.Clamp(r.ItemLevel, 0, int.MaxValue), r.Self, r.Boss);   // a member row's boss field is its server
                return new GroupChanged(r.At, _group.Values.ToList());
            case 7: return _group.Remove(r.Entity) ? new GroupChanged(r.At, _group.Values.ToList()) : null;
            case 11: return r.Boss.Length > 0 ? new InstanceMode(r.At, r.Boss) : null;   // the mode rides in the boss field
            // a damage row: ItemLevel carries the hits (0 = not counted), Outcome, on a share with no source (source 0), the
            // reason it has none (0: not said)
            case 8: return new DamageDealt(r.At, r.Entity, r.BossEntity, r.Amount, r.Name, r.Self, r.Skill, (int)Math.Clamp(r.ItemLevel, 0, int.MaxValue), Reason: r.Entity == 0 ? r.Outcome : 0, Trash: Inside && r.Pull == 0);
            case 9: return new BossHealth(r.At, r.BossEntity, r.Amount, r.Max);
            case 10: return new UnitDied(r.At, r.Entity, r.Boss.Length > 0 ? r.Boss : r.Name, r.Amount == 1, Killers ? r.CombatPower : 0, Killers ? r.Skill : 0);   // version 10: killer and skill
            default: return null;   // a boss seen (its HP comes with the pull), or a kind this build doesn't know
        }
    }
}

/// <summary>
/// What turns the game server's stream into currency changes. The decoder is not part of this source: release builds carry
/// it as a native library (klnet.dll), and a build without it reads no traffic (the screen counts, as before).
/// </summary>
public interface IGameDecoder : IDisposable
{
    /// <summary>A new connection: the next amount of each currency is a baseline.</summary>
    void Reset();
    /// <summary>Bytes were lost: what follows doesn't continue what came before.</summary>
    void Gap();
    /// <summary>The server's stream, in order: one segment's bytes and when they came.</summary>
    void Feed(byte[] data, DateTime at);
    /// <summary>The next change found, or null.</summary>
    CurrencyChange? Next();
    /// <summary>True when this decoder reads item changes too (klnet.dll's interface version 2).</summary>
    bool ReadsItems => false;
    /// <summary>The next item change found, or null (always null for a decoder that reads no items).</summary>
    ItemChange? NextItem() => null;
    /// <summary>The next field boss from the world map's boss list, or null (always null for a decoder without it).</summary>
    BossSighting? NextBoss() => null;
    /// <summary>The next timed event's part or clock sample, or null (always null for a decoder without them).</summary>
    AreaEvent? NextAreaEvent() => null;
    /// <summary>True when this decoder reads the player's kills and deaths too (klnet.dll's interface version 3).</summary>
    bool ReadsFights => false;
    /// <summary>The next fight event found, or null (always null for a decoder that reads no fights).</summary>
    FightEvent? NextFight() => null;
    /// <summary>True when this decoder reads boss fights too (klnet.dll's interface version 4).</summary>
    bool ReadsBosses => false;
    /// <summary>The next boss parser event, or null (always null for a decoder that reads no boss fights).</summary>
    BossEvent? NextBossEvent() => null;
    /// <summary>The next row of the hit stream (klnet.dll's interface version 10) as a Parser event, or null (always null for a decoder without it).</summary>
    BossEvent? NextHit() => null;
    /// <summary>True when this decoder reads the inventory's snapshot too (klnet.dll's interface version 8).</summary>
    bool ReadsBag => false;
    /// <summary>The next record of an inventory snapshot, or null (always null for a decoder that reads none).</summary>
    BagRecord? NextBag() => null;
    /// <summary>True when this decoder reads the player's gathering too (klnet.dll's interface version 7).</summary>
    bool ReadsGathers => false;
    /// <summary>The next gathering attempt found, or null (always null for a decoder that reads none).</summary>
    GatherResult? NextGather() => null;
    /// <summary>True when this decoder reads the party finder's applications too (klnet.dll's interface version 11).</summary>
    bool ReadsApplicants => false;
    /// <summary>The next party finder event, or null (always null for a decoder that reads none).</summary>
    PartyApplication? NextApplicant() => null;
    /// <summary>True when this decoder reads the character's Odyle Energy too (klnet.dll's interface version 15).</summary>
    bool ReadsEnergy => false;
    /// <summary>The next Odyle Energy reading, or null (always null for a decoder that reads none).</summary>
    OdyleReading? NextEnergy() => null;
    (long Messages, long Bundles, int Resyncs, int CurrencyMessages) Stats { get; }
    /// <summary>Who the decoder takes the player to be and the last minute of hits (klnet.dll's interface version 13), or null.</summary>
    SelfState? Self => null;
}

/// <summary>
/// The decoder's view of the player (interface version 13): the player's id on this connection (0 not known yet), where it
/// came from (1 the stats, 2 the character sheet, 3 a first-person line; 0 none), since when, the times another id was named;
/// the last minute of hits with damage: the player's own (theirs and their summons'), anyone else's, those on the player, and
/// the damage that counted as the player's; the totals and the last hit of each. For diagnostics and the self-check.
/// </summary>
public sealed record SelfState(uint OwnId, int From, DateTime? Since, int Conflicts, int Mine, int Others, int OnMe, long YoursDamage,
    DateTime? LastAt, long MineTotal, long OthersTotal, DateTime? LastMine, DateTime? LastOthers)
{
    public bool Known => OwnId != 0;
    public string FromWord => From switch { 1 => "stats", 2 => "character sheet", 3 => "first-person line", _ => "none" };
}

/// <summary>The release build's decoder, klnet.dll, through its C interface.</summary>
public sealed unsafe class NativeDecoder : IGameDecoder
{
    [StructLayout(LayoutKind.Sequential)] struct KlChange { public int Kind; public int First; public long Delta; public long Amount; public long AtUtcTicks; }
    [StructLayout(LayoutKind.Sequential)] struct KlItem { public long AtUtcTicks; public uint ItemId; public int Op; public long StackId; public long Delta; public long Total; public int First; public int Batch; public int BatchRows; public int BatchFell; }
    [StructLayout(LayoutKind.Sequential)]
    struct KlFight
    {
        public long AtUtcTicks; public int Kind, Content, Encounter, Outcome, Self, Skill;
        public long BossEntity, Entity, CombatPower, ItemLevel, Amount, Max;
        public fixed byte Zone[64]; public fixed byte Boss[64]; public fixed byte Name[32]; public fixed byte Class[16];
    }
    [StructLayout(LayoutKind.Sequential)] struct KlBoss
    {
        public long AtUtcTicks; public long ServerUtcMs; public long TimeUtcMs; public uint MapId; public uint BossId; public int State; public int Flags;
        public float X, Y, Z; public int Reserved;
        public fixed byte Name[48]; public fixed byte Place[48]; public fixed byte Region[24];
    }
    [StructLayout(LayoutKind.Sequential)] struct KlAreaEvent
    {
        public long AtUtcTicks; public long ServerUtcMs; public long StartUtcMs; public uint Id; public int Kind; public int Stage; public int State; public int Flags; public int Reserved;
        public fixed byte Tag[48]; public fixed byte Family[32]; public fixed byte Name[48];
    }
    [StructLayout(LayoutKind.Sequential)] struct KlEvent { public long AtUtcTicks; public int Kind; public int Flags; public uint OwnId; public uint VictimId; public uint KillerId; public uint MonsterId; public long Delta; public long Total; public fixed byte VictimName[32]; public fixed byte KillerName[32]; }
    [StructLayout(LayoutKind.Sequential)] struct KlBagRow { public long AtUtcTicks; public int Kind; public int Count; public uint ItemId; public int Container; public int Slot; public int Gear; public int Currency; public int Reserved; public long StackId; public long Amount; }
    [StructLayout(LayoutKind.Sequential)] struct KlGather { public long AtUtcTicks; public uint NodeId; public uint TemplateId; public uint ItemId; public int Result; public int Count; public int Attempt; public int Flags; public float X, Y, Z; }
    /// <summary>A hit row (interface version 10): 88 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)] struct KlHit
    {
        public long AtUtcTicks; public int Kind, Encounter; public long Source, Actor, Target, Amount, Raw;
        public uint SkillId; public int Skill; public ushort RowFlags, Marks; public byte Result, Cast, Multi, Why; public int N, Flags; public long Extra;
    }
    /// <summary>A party finder event (interface version 11): 128 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)] struct KlApplicant
    {
        public long AtUtcTicks, AppliedUtcMs, CombatPower; public uint Listing, CharId; public int Kind, Reason, ClassNo, Level, ItemLevel, Server;
        public fixed byte Name[32]; public fixed byte Class[16]; public fixed byte ServerName[24];
    }
    /// <summary>An Odyle Energy reading (interface version 15): 32 bytes.</summary>
    [StructLayout(LayoutKind.Sequential)] struct KlEnergy { public long AtUtcTicks; public int Natural, Extra, Reason, ChargedBy; public long Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct KlStats { public long Messages; public long Bundles; public int Resyncs; public int CurrencyMessages; }

    [DllImport("klnet", EntryPoint = "kl_abi")] static extern int Abi();
    [DllImport("klnet", EntryPoint = "kl_open")] static extern nint Open();
    [DllImport("klnet", EntryPoint = "kl_close")] static extern void Close(nint h);
    [DllImport("klnet", EntryPoint = "kl_reset")] static extern void ResetN(nint h);
    [DllImport("klnet", EntryPoint = "kl_gap")] static extern void GapN(nint h);
    [DllImport("klnet", EntryPoint = "kl_feed")] static extern void FeedN(nint h, byte* data, int len, long atUtcTicks);
    [DllImport("klnet", EntryPoint = "kl_next")] static extern int NextN(nint h, KlChange* change);
    [DllImport("klnet", EntryPoint = "kl_stats")] static extern int StatsN(nint h, KlStats* stats);
    [StructLayout(LayoutKind.Sequential)]
    struct KlSelf
    {
        public uint OwnId; public int OwnFrom; public long OwnSinceTicks; public int Conflicts; public int Mine; public int Others; public int OnMe;
        public long YoursDamage; public long LastAtTicks; public long MineTotal; public long OthersTotal; public long LastMineTicks; public long LastOthersTicks;
    }
    [DllImport("klnet", EntryPoint = "kl_self")] static extern int SelfN(nint h, KlSelf* s);
    [DllImport("klnet", EntryPoint = "kl_next_item")] static extern int NextItemN(nint h, KlItem* item);
    [DllImport("klnet", EntryPoint = "kl_next_boss")] static extern int NextBossN(nint h, KlBoss* boss);
    [DllImport("klnet", EntryPoint = "kl_next_event")] static extern int NextEventN(nint h, KlEvent* ev);
    [DllImport("klnet", EntryPoint = "kl_next_fight")] static extern int NextBossEventN(nint h, KlFight* fight);
    [DllImport("klnet", EntryPoint = "kl_next_area_event")] static extern int NextAreaN(nint h, KlAreaEvent* ev);
    [DllImport("klnet", EntryPoint = "kl_next_bag")] static extern int NextBagN(nint h, KlBagRow* row);
    [DllImport("klnet", EntryPoint = "kl_next_gather")] static extern int NextGatherN(nint h, KlGather* g);
    [DllImport("klnet", EntryPoint = "kl_next_hit")] static extern int NextHitN(nint h, KlHit* x);
    [DllImport("klnet", EntryPoint = "kl_next_applicant")] static extern int NextApplicantN(nint h, KlApplicant* a);
    [DllImport("klnet", EntryPoint = "kl_next_energy")] static extern int NextEnergyN(nint h, KlEnergy* e);

    static int? _abi;
    /// <summary>klnet.dll's interface version: 0 when this build has none, 1 for currencies only, 2 with item changes, 5 with the field boss list; later versions only add exports.</summary>
    public static int Version
    {
        get
        {
            if (_abi is int v) return v;
            // a later version only adds exports (every one of 1 and 2 stays as it is): it reads what this build knows
            try { int a = Abi(); _abi = a >= 1 && a < 100 ? a : 0; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { _abi = 0; }
            return _abi.Value;
        }
    }
    /// <summary>True when this build carries the decoder (klnet.dll, any interface version).</summary>
    public static bool Available => Version > 0;

    /// <summary>A decoder, or null when this build has none.</summary>
    public static IGameDecoder? TryOpen()
    {
        if (!Available) return null;
        var h = Open();
        return h == 0 ? null : new NativeDecoder(h);
    }

    nint _h;
    NativeDecoder(nint h) => _h = h;

    public void Reset() { if (_h != 0) ResetN(_h); _bosses.Reset(); }
    public void Gap() { if (_h != 0) GapN(_h); }
    public void Feed(byte[] data, DateTime at)
    {
        if (_h == 0 || data.Length == 0) return;
        fixed (byte* p = data) FeedN(_h, p, data.Length, at.ToUniversalTime().Ticks);
    }
    public CurrencyChange? Next()
    {
        if (_h == 0) return null;
        KlChange c;
        if (NextN(_h, &c) != 1 || c.Kind is < 0 or > 2) return null;
        return new CurrencyChange(new DateTime(c.AtUtcTicks, DateTimeKind.Utc), (CurrencyKind)c.Kind, c.Delta, c.Amount, c.First != 0);
    }
    public bool ReadsItems => Version >= 2;
    public ItemChange? NextItem()
    {
        if (_h == 0 || Version < 2) return null;
        KlItem c;
        if (NextItemN(_h, &c) != 1 || c.Op is < 0 or > 2) return null;
        return new ItemChange(new DateTime(c.AtUtcTicks, DateTimeKind.Utc), c.ItemId, (ItemOp)c.Op, c.StackId, c.Delta, c.Total, c.First != 0, c.Batch, c.BatchRows, c.BatchFell != 0);
    }
    readonly BossMapper _bosses = new() { Killers = Version >= 10 };
    /// <summary>The hit row's size (88 bytes: a check for the tests).</summary>
    internal static int HitRecordSize => sizeof(KlHit);
    // a dll that says 10 or more but was built without the hit stream: asked once, then the Parser goes on without its depth
    static bool _noHits;
    public bool ReadsHits => Version >= 10 && !_noHits;
    /// <summary>The next row of the hit stream as the Parser's event (hits, hits taken, casts, effects), or null.</summary>
    public BossEvent? NextHit()
    {
        if (_h == 0 || !ReadsHits) return null;
        KlHit x;
        while (true)
        {
            int got;
            try { got = NextHitN(_h, &x); }
            catch (EntryPointNotFoundException) { _noHits = true; return null; }
            if (got != 1) return null;
            if (MapHit(x) is { } e) return e;
        }
    }
    BossEvent? MapHit(in KlHit x)
    {
        var at = new DateTime(x.AtUtcTicks, DateTimeKind.Utc);
        return x.Kind switch
        {
            1 => new HitDealt(at, x.Source, x.Actor, x.Target, x.Amount, x.Skill, x.Cast, x.N, (x.Flags & 2) != 0, (x.Flags & 4) != 0, x.Result, x.Marks, x.Multi, x.Why, x.SkillId,
                Trash: _bosses.Inside && x.Encounter == 0),
            2 => new HitTaken(at, x.Source, x.Target, x.Amount, x.Skill, x.Extra),
            3 => new CastMade(at, x.Source, x.Actor, x.Skill, x.Cast),
            4 or 5 => new EffectChanged(at, x.Target, x.N, x.Skill, x.Kind == 4, x.Extra),
            // a heal (a later klnet at the same interface version; an older one sends none): raw as dealt, amount the effective part
            6 => new HealDone(at, x.Source, x.Target, x.Raw, x.Amount, x.Skill, (x.Flags & 4) != 0, (x.Flags & 8) != 0, (x.Flags & 16) != 0, (x.Flags & 32) != 0),
            _ => null,   // a kind this build doesn't know
        };
    }
    // a dll of version 4 or later without kl_next_fight (one built from a branch that took a later number first): no boss
    // fights, found once, and packet reading goes on
    static bool _noBossExport;
    public bool ReadsBosses => Version >= 4 && !_noBossExport;
    public BossEvent? NextBossEvent()
    {
        if (_h == 0 || !ReadsBosses) return null;
        KlFight f;
        while (true)
        {
            int got;
            try { got = NextBossEventN(_h, &f); }
            catch (EntryPointNotFoundException) { _noBossExport = true; return null; }
            if (got != 1) break;
            var row = new BossRow(new DateTime(f.AtUtcTicks, DateTimeKind.Utc), f.Kind, f.Content, Text(f.Zone, 64), f.Encounter, Text(f.Boss, 64), f.BossEntity,
                f.Outcome, f.Entity, Text(f.Name, 32), Text(f.Class, 16), f.Self != 0, f.CombatPower, f.ItemLevel, f.Amount, f.Max, f.Skill);
            if (_bosses.Map(row) is { } e) return e;
        }
        return null;
    }
    /// <summary>A NUL-padded UTF-8 field.</summary>
    internal static string Text(byte* p, int size)
    {
        int n = 0; while (n < size && p[n] != 0) n++;
        return n == 0 ? "" : System.Text.Encoding.UTF8.GetString(p, n);
    }
    /// <summary>The interface's boss event record is 256 bytes (a check for the tests).</summary>
    internal static int BossRecordSize => sizeof(KlFight);
    // a dll that says 5 or more but was built without the boss list (versions are numbered as branches merge): asked once
    static bool _noBosses;
    public BossSighting? NextBoss()
    {
        if (_h == 0 || Version < 5 || _noBosses) return null;
        KlBoss b;
        try { if (NextBossN(_h, &b) != 1 || b.State is < 0 or > 2) return null; }
        catch (EntryPointNotFoundException) { _noBosses = true; return null; }
        static string Str(byte* p, int n) { int len = 0; while (len < n && p[len] != 0) len++; return System.Text.Encoding.UTF8.GetString(p, len); }
        static DateTime? Ms(long ms) => ms > 0 && ms < 4_102_444_800_000 ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;
        return new BossSighting(new DateTime(b.AtUtcTicks, DateTimeKind.Utc), Ms(b.ServerUtcMs), $"{b.MapId}:{b.BossId}",
            Str(b.Name, 48), Str(b.Place, 48), Str(b.Region, 24), (BossSighting.Kind)b.State, Ms(b.TimeUtcMs), (b.Flags & 1) != 0);
    }
    // as for the bosses: a dll that says 6 or more but was built without the events, asked once
    static bool _noAreas;
    public AreaEvent? NextAreaEvent()
    {
        if (_h == 0 || Version < 6 || _noAreas) return null;
        KlAreaEvent e;
        try { if (NextAreaN(_h, &e) != 1 || e.Kind is < 0 or > 3 || e.Stage is < 0 or > 3) return null; }
        catch (EntryPointNotFoundException) { _noAreas = true; return null; }
        static string Str(byte* p, int n) { int len = 0; while (len < n && p[len] != 0) len++; return System.Text.Encoding.UTF8.GetString(p, len); }
        static DateTime? Ms(long ms) => ms > 0 && ms < 4_102_444_800_000 ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;
        return new AreaEvent(new DateTime(e.AtUtcTicks, DateTimeKind.Utc), Ms(e.ServerUtcMs), (AreaEvent.Kind)e.Kind, (AreaEvent.Stage)e.Stage, Ms(e.StartUtcMs),
            Str(e.Family, 32), Str(e.Name, 48), Str(e.Tag, 48), e.Id);
    }
    public bool ReadsFights => Version >= 3;
    public FightEvent? NextFight()
    {
        if (_h == 0 || Version < 3) return null;
        KlEvent e;
        // kind 3 (version 12): the player's own hits on the other faction's players, for the assists; a kind this build
        // doesn't know is passed over, so the events after it still come
        do { if (NextEventN(_h, &e) != 1) return null; } while (e.Kind is < 1 or > 3 || (e.Kind == 3 && Version < 12));
        static string Text(byte* b) { int n = 0; while (n < 32 && b[n] != 0) n++; return System.Text.Encoding.UTF8.GetString(b, n); }
        // version 16: a kill carries the victim's and the killer's Combat Power (0 unknown) where the Rank Points carry their totals
        static long Cp(long v) => v is > 0 and < 100_000_000 ? v : 0;
        bool cps = e.Kind == 1 && Version >= 16;
        return new FightEvent(new DateTime(e.AtUtcTicks, DateTimeKind.Utc), (FightKind)e.Kind, (FightFlags)e.Flags, e.VictimId, e.KillerId, e.MonsterId,
            cps ? 0 : e.Delta, cps ? 0 : e.Total, Text(e.VictimName), Text(e.KillerName), cps ? Cp(e.Delta) : 0, cps ? Cp(e.Total) : 0);
    }
    // a dll that says 8 or more but was built without the inventory export (the interface numbers are shared between
    // branches): asked once, then never again, and the inventory stays unknown
    static bool _noBag;
    public bool ReadsBag => Version >= 8 && !_noBag;
    public BagRecord? NextBag()
    {
        if (_h == 0 || !ReadsBag) return null;
        KlBagRow r;
        try { if (NextBagN(_h, &r) != 1 || r.Kind is < 0 or > 2) return null; }
        catch (EntryPointNotFoundException) { _noBag = true; return null; }
        // the gear's enhancement level (confirmed against the game's window on 2026-11-13 for +1 to +12)
        return new BagRecord(new DateTime(r.AtUtcTicks, DateTimeKind.Utc), r.Kind, r.Count, r.ItemId, r.StackId, r.Amount, r.Container, r.Slot, r.Currency is >= 0 and <= 2 ? (CurrencyKind)r.Currency : null, r.Gear is > 0 and < 100 ? r.Gear : 0);
    }
    // a dll that says 7 or more but was built without the gathering export (the interface numbers are shared between
    // branches): asked once, then never again, and gathering stays the screen's
    static bool _noGathers;
    public bool ReadsGathers => Version >= 7 && !_noGathers;
    public GatherResult? NextGather()
    {
        if (_h == 0 || !ReadsGathers) return null;
        KlGather g;
        try { if (NextGatherN(_h, &g) != 1 || g.Result is < 0 or > 2 || g.Count is < 0 or > 1000) return null; }
        catch (EntryPointNotFoundException) { _noGathers = true; return null; }
        return new GatherResult(new DateTime(g.AtUtcTicks, DateTimeKind.Utc), g.NodeId, (g.Flags & 1) != 0 ? g.TemplateId : 0, (GatherEnd)g.Result, g.ItemId, g.Count, (g.Flags & 2) != 0 ? g.Attempt : 0);
    }
    // a dll that says 11 or more but was built without the party finder's export (the interface numbers are shared between
    // branches): asked once, then never again
    static bool _noApplicants;
    public bool ReadsApplicants => Version >= 11 && !_noApplicants;
    /// <summary>The party finder event record's size (128 bytes: a check for the tests).</summary>
    internal static int ApplicantRecordSize => sizeof(KlApplicant);
    public PartyApplication? NextApplicant()
    {
        if (_h == 0 || !ReadsApplicants) return null;
        KlApplicant a;
        while (true)
        {
            int got;
            try { got = NextApplicantN(_h, &a); }
            catch (EntryPointNotFoundException) { _noApplicants = true; return null; }
            if (got != 1) return null;
            if (a.Kind is < 1 or > 4) continue;   // a kind this build doesn't know
            DateTime? applied = a.AppliedUtcMs > 0 && a.AppliedUtcMs < 4_102_444_800_000 ? DateTime.UnixEpoch.AddMilliseconds(a.AppliedUtcMs) : null;
            return new PartyApplication(new DateTime(a.AtUtcTicks, DateTimeKind.Utc), (PartyApplication.Kind)a.Kind, a.CharId == 0 ? "" : a.CharId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Text(a.Name, 32), Text(a.Class, 16), a.Level, a.ItemLevel, a.CombatPower, Text(a.ServerName, 24), applied,
                a.Listing == 0 ? "" : a.Listing.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
    // a dll that says 15 or more but lacks the export (the numbers are shared between branches): asked once, then never again
    static bool _noEnergy;
    public bool ReadsEnergy => Version >= 15 && !_noEnergy;
    /// <summary>The Odyle Energy record's size (32 bytes: a check for the tests).</summary>
    internal static int EnergyRecordSize => sizeof(KlEnergy);
    public OdyleReading? NextEnergy()
    {
        if (_h == 0 || !ReadsEnergy) return null;
        KlEnergy e;
        while (true)
        {
            int got;
            try { got = NextEnergyN(_h, &e); }
            catch (EntryPointNotFoundException) { _noEnergy = true; return null; }
            if (got != 1) return null;
            // a figure no character can hold (the charged pool stops at 2,000) is a reading gone wrong: skipped
            if (e.Natural is < 0 or > 10_000 || e.Extra is < 0 or > 10_000) continue;
            var why = e.Reason is >= 0 and <= 4 ? (OdyleReading.Why)e.Reason : OdyleReading.Why.Other;
            return new OdyleReading(new DateTime(e.AtUtcTicks, DateTimeKind.Utc), e.Natural, e.Extra, why, Math.Max(0, e.ChargedBy));
        }
    }
    public (long Messages, long Bundles, int Resyncs, int CurrencyMessages) Stats
    {
        get { KlStats s = default; if (_h != 0) StatsN(_h, &s); return (s.Messages, s.Bundles, s.Resyncs, s.CurrencyMessages); }
    }
    static bool _noSelf;
    /// <summary>The decoder's own record's size (80 bytes: a check for the tests).</summary>
    internal static int SelfRecordSize => sizeof(KlSelf);
    public SelfState? Self
    {
        get
        {
            if (_h == 0 || Version < 13 || _noSelf) return null;
            KlSelf k;
            try { if (SelfN(_h, &k) != 1) return null; }
            catch (EntryPointNotFoundException) { _noSelf = true; return null; }
            static DateTime? T(long ticks) => ticks > 0 && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
            return new SelfState(k.OwnId, k.OwnFrom, T(k.OwnSinceTicks), k.Conflicts, k.Mine, k.Others, k.OnMe, k.YoursDamage, T(k.LastAtTicks),
                k.MineTotal, k.OthersTotal, T(k.LastMineTicks), T(k.LastOthersTicks));
        }
    }
    public void Dispose() { if (_h != 0) { Close(_h); _h = 0; } }
}
