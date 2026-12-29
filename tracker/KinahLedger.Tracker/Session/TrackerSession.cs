using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
using KinahLedger.Data;
using KinahLedger.Ocr;
using KinahLedger.Upload;

namespace KinahLedger.Session;

/// <summary>
/// One farming run: find the chat (or use a chosen area), read, parse, count, track the zone, and at the end optionally share.
/// The Market reader is not part of a run; it lives in <see cref="GameWatcher"/> and runs whenever the window is open.
/// </summary>
public sealed partial class TrackerSession
{
    readonly Settings _settings;
    readonly ItemDictionary _items;
    readonly ChatParser _parser;
    /// <summary>The chat's enlarging factor, sized to its text on this screen (ocr.autoScale); kept across re-found chats.</summary>
    readonly TextScale? _textScale;
    public TextScale? TextScale => _textScale;
    public ChatParser Parser => _parser;
    /// <summary>Each item grade's colour as printed on this PC (GradeColours), kept beside the logs.</summary>
    static string ColoursPath => Path.Combine(CrashLog.Dir, "grade-colours.json");
    int _coloursSaved;

    /// <summary>
    /// The open-world enemies being fought now: the target bar's (read in the last 15 s) and the nameplates around the
    /// character. Nothing inside events and expeditions, where loot comes from chests and rewards no table lists.
    /// </summary>
    IReadOnlyCollection<string> Fighting()
    {
        if (ZoneLocator.KindOf(Zone) != null) return Array.Empty<string>();
        var list = Engaged.Concat(GameEnemiesNow(DateTime.UtcNow)).ToList();
        if (Target.Name is { } tn && (DateTime.UtcNow - Target.NameAt).TotalSeconds <= 15) list.Add(tn);
        return list.Distinct().ToList();
    }

    // ---- the candidate sets a misread name is settled among (brief item 1, 2026-10-24) ----
    // the time of the read being handled (a replay's own clock), and the enemies lately on the target bar
    DateTime _ctxNow = DateTime.MinValue;
    readonly List<(string Name, DateTime At)> _recentTargets = new();
    public const double RecentTargetSeconds = 60, GatheringContextSeconds = 60;

    /// <summary>
    /// What a misread could be right now, in the order tried: the loot tables of the enemy on the target bar, those lately
    /// on it and those whose nameplates show ("target-table"); the gathering materials while gathering ("zone-gather": the
    /// item list has no zone-by-zone gathering table, so a gather in the last minute stands for "gathering here"); the open
    /// recipe's outputs ("recipe"); this run's items ("run"). Closed (a misread fitting none of them may be refused) only in
    /// the open world while fighting an enemy whose loot table is known: the same condition as a guess held back.
    /// </summary>
    /// <summary>
    /// The soul a cut loot row is a piece of ("…rubiel (Bound) x1"), among the souls on the loot tables of the enemies of the
    /// moment (the target bar's lately, and those engaged): LootCrossCheck.SoulPieceOf. Null with no enemy known.
    /// </summary>
    string? SoulPieceNow(string rowName)
    {
        var souls = NameContextNow().Sets.Where(s => s.Source == NameMatch.TargetTable).SelectMany(s => s.Names)
            .Where(n => n.StartsWith("Soul:", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return souls.Count == 0 ? null : LootCrossCheck.SoulPieceOf(rowName, souls);
    }

    internal NameContext NameContextNow()
    {
        var now = _ctxNow == DateTime.MinValue ? DateTime.UtcNow : _ctxNow;
        if (Target.Name is { } tn && Target.NameAt != DateTime.MinValue)
        {
            _recentTargets.RemoveAll(x => x.Name == tn);
            _recentTargets.Add((tn, Target.NameAt));
        }
        _recentTargets.RemoveAll(x => (now - x.At).TotalSeconds > RecentTargetSeconds || (x.At - now).TotalSeconds > 5);
        if (_recentTargets.Count > 4) _recentTargets.RemoveRange(0, _recentTargets.Count - 4);
        var enemies = _recentTargets.Select(x => x.Name).Concat(Engaged).Concat(GameEnemiesNow(now)).Distinct(StringComparer.Ordinal).ToList();
        bool outdoors = ZoneLocator.KindOf(Zone) == null && !InRun;
        var book = LootBook.Current;
        var ctx = new NameContext { Closed = outdoors && enemies.Any(book.Knows) };
        ctx.Add(NameMatch.TargetTable, enemies.SelectMany(e => book.TableOf(e).Select(x => x.Item)));
        bool gathering = (now - _lastGatherAt).TotalSeconds <= GatheringContextSeconds;
        lock (_gatherTokens) gathering |= _gatherTokens.Any(t => (now - t.At).TotalSeconds <= GatheringContextSeconds && (t.At - now).TotalSeconds <= 5);
        if (gathering) ctx.Add(NameMatch.ZoneGather, GatheringCatalog.All.Select(g => g.Name));
        if (_panelRecipe.Length >= 2 && (_panelUp || CraftView.CraftPanelActive(now)))
        {
            var r = RecipeBook.ForOutput(_panelRecipe);
            ctx.Add(NameMatch.Recipe, new[] { _panelRecipe }.Concat(r?.GreatOutcomes.Select(g => g.Item) ?? Enumerable.Empty<string>()));
        }
        ctx.Add(NameMatch.Run, Engine.ItemRows().Select(x => x.Name));
        return ctx;
    }

    /// <summary>A loot list row's name, settled the same way; a rare item is never refused (it goes to its second read).</summary>
    NameMatchResult ResolveName(string name)
    {
        var m = _items.Match(name, NameContextNow());
        return m.Source == NameMatch.Refused && m.Id is long r && IsRare(r) ? m with { Source = NameMatch.Full } : m;
    }

    /// <summary>A reader for the chat at <paramref name="r"/>: sized to its text, its captures handed to the miscount report.</summary>
    ScreenReader NewReader(System.Drawing.Rectangle r) =>
        new(r, _settings.Ocr.Scale, _textScale) { Tap = b => Report.Picture("chat", b, r.Location, DateTime.UtcNow), Keep = b => KeepChatShot(b, r.Location), NameSpans = NameDecoder.Present || Labels.Enabled ? ShadowChatNames : null, SkipSame = () => Update.RemoteConfig.Current.ChatSkipSame };

    /// <summary>
    /// The name decoder's shadow on the chat (counts nothing): each pickup line's item name cropped from the capture it was
    /// read from, with what OCR plus NameMatch made of the same name (<see cref="ResolveName"/>), for the decoder's thread.
    /// </summary>
    /// <summary>The count OCR read on a chat pickup line (1 when none), for the decoder's count beside it; null when the line names no item.</summary>
    int? ChatCount(string line) => _parser.Meaning(line).Key is { Length: > 0 } k && k.StartsWith("i:") ? Math.Max(1, CountWatch.CountOf(k)) : null;

    void ShadowChatNames(System.Drawing.Bitmap raw, IReadOnlyList<(string Line, string Name, System.Drawing.Rectangle Box)> spans)
    {
        LabelChatSpans(raw, spans);   // Help improve counting: the item words of own pickup lines, never the line
        if (!NameDecoder.Present) return;
        foreach (var s in spans)
            if (NameDecoder.PickupLine(s.Line))
                NameDecoder.Shadow("chat", NameDecoder.Crop(raw, s.Box), s.Name, ResolveName(s.Name).Id, ChatCount(s.Line));
    }

    /// <summary>
    /// The name decoder's shadow on the loot list (counts nothing): each item row cropped from this read's picture, with
    /// what OCR plus NameMatch made of it. Skipped where the list isn't read (a reward screen, the crafting panel or window).
    /// </summary>
    void ShadowListNames(System.Drawing.Bitmap raw, System.Drawing.Point origin, List<OcrLineBox> boxes, List<(int Top, string Text)> lines, DateTime now)
    {
        if (Target.RewardOpen(now) || CraftView.CraftPanelActive(now) || TargetReader.CraftOpen(Target.CraftAt, now)) return;
        for (int i = 0; i < lines.Count && i < boxes.Count; i++)
        {
            if (LootPopup.Rows(new[] { lines[i] }).FirstOrDefault() is not { IsKinah: false } row) continue;
            var box = boxes[i].Box;
            box.Offset(-origin.X, -origin.Y);
            NameDecoder.Shadow("list", NameDecoder.Crop(raw, box), lines[i].Text, ResolveName(row.Name).Id);
        }
    }

    // ---- rare drops: held for a second read of the picture they came from (RareGate) ----
    readonly RareGate _rare = new();
    public RareGate Rare => _rare;
    // the last chat capture, for a rare pickup's second read and its proof picture; this PC only, replaced every read
    System.Drawing.Bitmap? _chatShot; System.Drawing.Point _chatShotAt;
    readonly object _chatShotLock = new();
    void KeepChatShot(System.Drawing.Bitmap b, System.Drawing.Point at)
    {
        // the reader hands the capture over once read (no copy); the one before it goes
        lock (_chatShotLock) { _chatShot?.Dispose(); _chatShot = b; _chatShotAt = at; }
    }
    /// <summary>A world boss is being fought or looted now: its gear counts as rare.</summary>
    bool BossNow => _boss != null || (Instances.Open is { } open && WorldBossOf(open, _learnedBosses) != null);
    bool IsRare(long id) => RareGate.IsRare(_items, id, BossNow);
    /// <summary>Rare pickups: counted, read a second time, and confirmed (for the audit line).</summary>
    public int RareCounted { get; private set; }
    public int RareConfirmed { get; private set; }

    /// <summary>The last minute of reads, pickups and (when the player said yes) pictures, for "Report a miscount"; pinned pictures wait on disk.</summary>
    public ReportBuffer Report { get; } = new() { PinRoot = () => CrashLog.Dir };

    /// <summary>
    /// Saves the last minute (ReportBuffer) with the tracker's state to a new folder under reports/ and returns it.
    /// <paramref name="why"/> is what the player flagged, or "" for the button.
    /// </summary>
    public string WriteReport(string why, DateTime? focus = null)
    {
        var now = DateTime.UtcNow;
        var t = Engine.Totals();
        var bc = _balanceCheck;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Kinah Ledger {Upload.RunPayload.AppVersion} · miscount report · {now.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        if (why.Length > 0) sb.AppendLine($"Flagged: {why}");
        var fighting = string.Join(", ", Fighting());
        var factor = _reader?.Factor ?? _settings.Ocr.Scale;
        var textPx = _textScale?.TextPx is double px ? $"{px:0} px tall" : "height not measured yet";
        sb.AppendLine($"Zone: {Zone ?? "unknown"} · fighting: {(fighting.Length > 0 ? fighting : "nobody seen")} · target bar: {Target.Name ?? "none"}");
        // what the tracker thought was going on, and how it changed over the last ten minutes
        sb.AppendLine($"Doing now: {Doing.Current.Label} (since {Doing.Current.Since.ToLocalTime():HH:mm:ss})" + (Instances.Pending is { } pend ? $" · the chat says {pend} is starting" : ""));
        sb.AppendLine("Activity, last 10 minutes: " + string.Join(" → ", Doing.Since(now.AddMinutes(-10)).Select(a => $"{a.Since.ToLocalTime():HH:mm:ss} {a.Label}")));
        if (Instances.Snapshot().LastOrDefault() is { } lastRun) sb.AppendLine($"Last run: {lastRun.Kind} · {lastRun.Label}, {lastRun.Start.ToLocalTime():HH:mm:ss} to {lastRun.LastLoot?.ToLocalTime():HH:mm:ss}{(lastRun.Ended.Length > 0 ? $", closed: {lastRun.Ended}" : ", open")} · seen by {lastRun.Witnesses}");
        sb.AppendLine($"Chat area: {Region} ({(ManualRegion ? "chosen by hand" : "found by itself")}) · read at {factor:0.##}x · text {textPx}");
        sb.AppendLine($"Counted this session: {t.Kinah:N0} Kinah · {t.Kills} kills · {Engine.Items.Values.Sum()} drops");
        sb.AppendLine($"Checks: Kinah counter agreed {bc.Agreed}×, over {bc.Over:N0}, under {bc.Under:N0} · quest kills {QuestKillsGame}, counted {QuestKillsCounted} · loot list added {_cross.Added}, matched {_cross.Matched}, chat repeats skipped {_cross.Duplicates}");
        sb.AppendLine($"Names: settled by colour {_parser.ColourPicks}, by loot table {_parser.TablePicks}, guesses no table backs {_parser.HeldUnlisted}, by a candidate set {_parser.ContextPicks}, refused as on no nearby table {_parser.Refused + _cross.Refused}, loot list rows named by icon {IconNamed}, lines changed by the vote {_voter.Changed}, reads that didn't line up {_tracker.Unaligned}");
        if (_parser.Colours is { } book) sb.AppendLine("Grade colours learned: " + (book.Learned() is { Count: > 0 } l ? string.Join(", ", l.Select(g => $"{g.Grade} {g.Colour.R},{g.Colour.G},{g.Colour.B} ({g.Seen})")) : "none yet"));
        sb.AppendLine($"Rare drops: {RareCounted} counted, {RareConfirmed} read exactly or confirmed by a second read; {_rare.Waiting} waiting · aliases loaded {_items.AliasCount} · remote config {Update.RemoteConfig.Current.Id}");
        sb.AppendLine($"Settings: autoScale {_settings.Ocr.AutoScale} (target {_settings.Ocr.TargetTextPx} px, scale {_settings.Ocr.Scale}) · nameColours {_settings.Ocr.NameColours} · lootIcons {_settings.Ocr.LootIcons} · window capture {WindowCapture.Active} · pictures kept {ReportBuffer.KeepFrames}");
        IEnumerable<string> tail = Array.Empty<string>();
        // reads.log may have just been turned over: the end of reads.old.log fills up to 600 lines (CrashLog.ReadsTail)
        tail = CrashLog.ReadsTail(600);
        var dir = Report.Write(CrashLog.Dir, sb.ToString(), tail, now, focus);
        // where the game window sat, so the pictures' places can be made relative to it (AccuracyClient.BuildFrames)
        if (GameRect is { } gr) try { File.WriteAllText(Path.Combine(dir, "game.json"), JsonSerializer.Serialize(new { x = gr.X, y = gr.Y, w = gr.Width, h = gr.Height })); } catch (Exception) { }
        CrashLog.Note($"miscount report saved: {dir}" + (why.Length > 0 ? $" ({why})" : ""));
        return dir;
    }

    /// <summary>Saves the grade colours when names taught it something since the last save.</summary>
    void SaveColours()
    {
        if (_parser.Colours is not { } book || book.Observed == _coloursSaved) return;
        _coloursSaved = book.Observed;
        book.Save(ColoursPath);
    }
    readonly LineTracker _tracker = new();
    readonly CancellationTokenSource _cts = new();
    readonly int _interval;
    ScreenReader? _reader;
    Task? _loop;
    DateTime _zoneAt = DateTime.MinValue;

    public SessionEngine Engine { get; private set; }
    /// <summary>
    /// What the window shows unless the player keeps the tables across zones: the same events, started over whenever the
    /// zone changes (and when a run starts). Only shown, never shared; what is shared comes from the other counts, split by zone.
    /// </summary>
    public SessionEngine ZoneView { get; private set; }
    /// <summary>
    /// The Crafting part of the window: the same events, never rotated and never reset by a zone change, so the crafting
    /// ledger runs for as long as the tracker does (or until the player starts it over). Only shown, never shared.
    /// </summary>
    public SessionEngine CraftView { get; private set; }
    /// <summary>Runs in expeditions and events, entry to last loot, kept across restarts.</summary>
    public InstanceLog Instances { get; } = new();
    public void ResetCraftView() => CraftView = new SessionEngine(_items);
    /// <summary>
    /// Every zone since the last break (GameWatcher.AllView): fed like the zone view, never reset by a zone change. Held while a
    /// run is under way (<see cref="Secondary"/>): one set while it is, is held from the start.
    /// </summary>
    public SessionEngine? AllView { get => _all; set { _all = value; if (_secondary != null) value?.Pause(); } }
    SessionEngine? _all;
    /// <summary>A break: this long with nothing farmed, and the next farming line starts the overall count over.</summary>
    public const double BreakMinutes = 15;
    /// <summary>Back from a break (<see cref="BreakMinutes"/>), or into or out of the Abyss: the watcher starts the overall count over.</summary>
    public event Action<DateTime>? OverallRestart;
    /// <summary>A zone of the open world on the list: not an instance, not an area left alone, not unknown.</summary>
    static bool OpenWorld(string? zone) => zone != null && zone != SessionEngine.UnknownZone && ZoneLocator.KindOf(zone) == null;
    /// <summary>The last farming sign's own time (a line's, not the clock's), for telling a break.</summary>
    DateTime? _farmSignAt;
    /// <summary>Every zone since midnight (GameWatcher.DayView): fed like the zone view, carried across restarts by the watcher.</summary>
    public SessionEngine? DayView { get; set; }
    /// <summary>The window's own counts, fed every line and never shared: the zone view, and the watcher's all-zones and Today counts.</summary>
    IEnumerable<SessionEngine> Views()
    {
        yield return ZoneView;
        // the all-zones count is held while a run is under way: the run's loot and time are the run's (Secondary)
        if (AllView is { } a && _secondary == null) yield return a;
        if (DayView is { } d) yield return d;
        if (HeldZone is { } hz) yield return hz;
        if (HeldAll is { } ha) yield return ha;
        // a move to another place, held until it is steady (SteadyDue)
        if (_moveZone is { } pz) yield return pz;
        if (_moveAll is { } pa && _secondary == null) yield return pa;
    }
    /// <summary>Starts the zone view over in the zone the player is in now.</summary>
    public void ResetZoneView() { var z = new SessionEngine(_items); z.SetZone(Engine.Zone); ZoneView = z; }
    /// <summary>
    /// The zone and all-zones counts from before a run started from zero (0.9.13), still fed every line while that start can
    /// be undone, so Undo puts them back with nothing missing. Null otherwise (GameWatcher.HoldViews).
    /// </summary>
    public SessionEngine? HeldZone { get; set; }
    public SessionEngine? HeldAll { get; set; }
    /// <summary>Undo of a run started from zero: the held zone view goes back on screen.</summary>
    public void RestoreZoneView(SessionEngine z) => ZoneView = z;

    /// <summary>The zone view's stay, offered as the zone's best hour on this server (kept only past ten minutes and a better rate).</summary>
    public void OfferBest() { try { BestRuns.Offer(Server, ZoneView); } catch (Exception ex) { CrashLog.Write("best runs", ex); } }
    /// <summary>The target bar at the top-centre: which enemy is being fought, for Kinah by enemy (a best guess).</summary>
    public TargetReader Target { get; } = new();
    /// <summary>Why the target bar can't be read right now ("the panel sits over it"); empty while it is read.</summary>
    public string TargetNote { get; private set; } = "";
    public string Kind { get; set; }
    /// <summary>
    /// A second engine fed the same events: the farming run that sits on top of the always-on reader. While one is under way the
    /// all-zones count is held (Steven, 2026-11-15: "switching to a run should stop the tracker's kinah per hour in a zone"):
    /// no line of the run goes into it and its clocks stop; it goes on when the run stops, with none of the run's time in it.
    /// </summary>
    public SessionEngine? Secondary
    {
        get => _secondary;
        set
        {
            bool was = _secondary != null;
            _secondary = value;
            if (!was && value != null) { _all?.Pause(); CrashLog.Note("a run started: the all-zones count is held until it stops"); }
            else if (was && value == null) { _all?.ResumeFresh(); CrashLog.Note("the run stopped: the all-zones count goes on"); }
        }
    }
    SessionEngine? _secondary;
    public Rectangle? Region { get; private set; }
    public bool ManualRegion { get; }
    public string? Zone => Engine.Zone;
    /// <summary>When the minimap's zone name was last read (RelogDetector: the interface is gone when this goes stale).</summary>
    public DateTime ZoneSeenAt { get; private set; } = DateTime.UtcNow;
    /// <summary>Seconds spent per detected zone, so the run can be attributed to where most of it happened.</summary>
    public Dictionary<string, double> ZoneSeconds => Engine.ZoneSnapshot().Where(kv => kv.Key != SessionEngine.UnknownZone).ToDictionary(kv => kv.Key, kv => kv.Value.Seconds);
    public long Reads { get; private set; }
    /// <summary>When a read last found any line in the chat (the reader's start counts), for the window's "Nothing read for 2 min" nudge.</summary>
    public DateTime LastLinesAt { get; private set; } = DateTime.UtcNow;
    public int Unaligned => _tracker.Unaligned;
    public int Empty => _tracker.Empty;
    public string LastError { get; private set; } = "";
    public string LastLine { get; private set; } = "";
    public string DetectNote { get; private set; } = "";
    /// <summary>What the last zone read saw when it found no zone on the list ("top-right text isn't a zone on the list: …"); empty once one is read.</summary>
    public string ZoneNote { get; private set; } = "";
    /// <summary>Why nothing is being read right now ("chrome covers the chat"); empty while reading.</summary>
    public string Paused { get; private set; } = "";
    public bool Running => _loop != null && !_loop.IsCompleted;
    public bool Eligible => Engine.Elapsed.TotalMinutes >= 5 && Engine.Events > 0;
    public Bitmap? Thumb => _reader?.Thumb;
    public Rectangle? GameRect { get; private set; }

    public static readonly Color ChatColor = Color.FromArgb(76, 195, 245), ZoneColor = Color.FromArgb(241, 208, 140);

    /// <summary>The whole game with the chat and map areas outlined, plus any extra marks (the Market table); falls back to the chat crop when the game window isn't known.</summary>
    public Bitmap? Frame(int maxWidth, params (Rectangle box, Color color)[] extra)
    {
        var game = GameRect ?? GameWindow.Find(_settings.ProcessHints);
        if (game == null || Region == null) return Thumb;
        GameRect = game;
        var marks = new List<(Rectangle, Color)> { (Region.Value, ChatColor), (ZoneLocator.Strip(game.Value), ZoneColor) };
        marks.AddRange(extra);
        try { return ScreenReader.Frame(game.Value, maxWidth, marks.ToArray()); }
        catch (Exception) { return Thumb; }
    }

    /// <summary>The kind plus the zone most of the run happened in, e.g. "Open world · Western Cantas Valley".</summary>
    public string Activity => ActivityOf(Engine, Kind);

    public static string ActivityOf(SessionEngine e, string kind)
    {
        // the label is shared with the run, so only a zone the tracker is sure of goes into it
        var zs = e.ZoneSnapshot().Where(kv => kv.Key != SessionEngine.UnknownZone && ZoneLocator.IsVerified(kv.Key)).ToList();
        var z = zs.Count > 0 ? zs.MaxBy(kv => kv.Value.Seconds).Key : (e.Zone is { } cur && ZoneLocator.IsVerified(cur) ? cur : null);
        return z != null ? $"{kind} · {z}" : kind;
    }

    /// <summary>Starts a fresh engine for the always-on reader and hands back the finished one, with the zone carried over.</summary>
    public SessionEngine Rotate()
    {
        var old = Engine;
        var fresh = new SessionEngine(_items);
        fresh.SetZone(old.Zone);
        Engine = fresh;
        old.Finish();
        // the audit counts kills across chunks: the finished engine's go with it (KillsSoFar)
        Interlocked.Add(ref _killsRotated, old.Totals().Kills);
        return old;
    }

    public event Action<string>? LootLine;
    public event Action? Updated;
    /// <summary>Every event read from the chat, as it is counted: the Market reader takes the player's own sales from here.</summary>
    public event Action<GameEvent>? Parsed;

    long _kinahPicked;
    /// <summary>All tradeable Kina picked up since the reader started, across chunks: what the balance counter is checked against.</summary>
    public long KinahPicked => Interlocked.Read(ref _kinahPicked);
    long _kinahBound;
    /// <summary>The pace of reading while fighting, and how long after the last loot it lasts (measured 2026-10-22: a chat and loot list pass takes about 260 ms).</summary>
    public const int FightIntervalMs = 300;
    public const double FightSeconds = 10;
    DateTime _lastActivity = DateTime.MinValue;

    // ---- the balance counter as a check on the count ----
    readonly BalanceCheck _balanceCheck = new() { Log = CrashLog.Note };
    public BalanceCheck BalanceCheck => _balanceCheck;
    /// <summary>
    /// The Kina the chat has read: counted, and the lines waiting for the Kinah counter to rise for them (KinaWitness).
    /// What the counter is held against (BalanceTracker): while the witness is live a line waits for the counter, so the
    /// count alone lags the counter by the very rise being checked.
    /// </summary>
    public long KinahRead => KinahPicked + _kina.PendingSum;
    /// <summary>
    /// The game's Kinah counter, read every few seconds, against the Kinah counted. A rise the count lacks, of exactly an
    /// amount the loot list showed in one read only, is that pickup: two sources agree, and it is counted. Any other gap
    /// is written to reads.log and left alone, since a sale, mail or purchase moves the counter too.
    /// </summary>
    public void CheckBalance(long balance, DateTime at)
    {
        // the counter moved: the next loot list capture is recognized whatever its pixels (ocr.list_skip_same)
        if (Interlocked.Exchange(ref _balanceSeen, balance) != balance) ScreenChanged(at);
        if (Update.RemoteConfig.Current.Off("balance")) return;
        lock (_balanceHist) { if (_balanceHist.Count == 0 || _balanceHist[^1].Balance != balance) _balanceHist.Add((at, balance)); _balanceHist.RemoveAll(b => (at - b.At).TotalMinutes > 3); }
        // each new trusted reading goes to the Kina witness (the same reading handed again adds nothing)
        bool fresh = at > _kinaFedAt;
        if (fresh && !Update.RemoteConfig.Current.Off("kina_witness")) { _kinaFedAt = at; SettleKina(_kina.Observe(balance, at), at); }
        if (!fresh) return;
        // what is counted by now (the witness has just settled this reading): a line still waiting isn't counted yet
        Score.Reading(balance, KinahPicked + Interlocked.Read(ref _kinahBound), at);
        // bound Kina apart: the counter the tracker finds doesn't hold it (BalanceCheck)
        long gap = _balanceCheck.Observe(balance, KinahRead, Interlocked.Read(ref _kinahBound), at);
        if (gap == 0) return;
        // the witness counts what the counter shows and no line claims; the old rule (a row the list showed once) is its fallback
        if (KinaWitnessOn(at)) return;
        if (gap > 0 && gap <= BalanceCheck.MaxPickupGap && !InBase && _cross.TakeSingleKinah(gap, at))
        {
            var ev = new KinahChanged(at, gap, false) { Via = "loot list · balance" };
            if (PacketsHave(ev)) return;
            Feed(ev, Count(ev));
            Interlocked.Add(ref _kinahPicked, gap);
            _balanceCheck.Observe(balance, KinahRead, Interlocked.Read(ref _kinahBound), at);   // the count matches the counter again
            CrashLog.Note($"the Kinah counter rose {gap:N0} more than counted, and the loot list showed {gap:N0} Kina once: counted from the two");
            BalanceAdded++;
            try { Parsed?.Invoke(ev); } catch (Exception ex) { CrashLog.Write("parsed event", ex); }
            return;
        }
        CrashLog.Note(gap > 0
            ? $"the Kinah counter rose {gap:N0} more than counted (a missed pickup, or a sale or mail the chat didn't show); not counted"
            : $"the Kinah counter rose {-gap:N0} less than counted (Kinah spent, or a pickup counted twice)");
    }
    public int BalanceAdded { get; private set; }

    // ---- how much of the count the game's own numbers backed up (AccuracyScore, the Accuracy card, 2026-10-24) ----
    /// <summary>The session's accuracy: each pickup and what backed it, the things to check, the counter's reconciliation.</summary>
    public AccuracyScore Score { get; } = new();
    // the second witness known when the next pickup is counted ("counter", "race", "second read", "unjudged"), set around Commit
    string? _scoreWitness;
    void WireScore()
    {
        _cross.RowMatched = (key, at) => Score.RowMatched(key, at);
        _cross.LateConfirmed = (key, at) => Score.RowConfirmed(key, at);
        _voter.Measured = (at, s) => Score.Delay(at, s);
        // a thing to check keeps the miscount report's pictures and reads around its moment, for its Report button
        Score.Added += c => { if (!c.Handle.StartsWith("run:")) Report.Pin(c.At); };
    }
    void CommitWith(GameEvent ev, string witness) { _scoreWitness = witness; try { Commit(ev); } finally { _scoreWitness = null; } }
    /// <summary>The Accuracy card's figures now: this session's pickups and the runs counted since it started.</summary>
    public AccuracyScore.Summary AccuracySummary() =>
        Score.Snapshot(Instances.Snapshot().Where(r => r.Start >= Engine.Started.AddMinutes(-1)), ListUnsure, ListNotRow + _rows.ShortLived + _rows.LongLived, Accuracy.Shadows());

    // ---- the Kinah counter as the deciding witness for Kina (KinaWitness, 2026-10-24) ----
    readonly KinaWitness _kina = new();
    public KinaWitness Kina => _kina;
    DateTime _kinaFedAt = DateTime.MinValue;
    /// <summary>Kina lines refused because the counter didn't rise for them (a re-read, a scrolled line, a misread amount).</summary>
    public int KinaRefused { get; private set; }

    /// <summary>The counter is read and trusted lately, and the remote switch "kina_witness" isn't off.</summary>
    bool KinaWitnessOn(DateTime now) => _kina.Live(now) && !Update.RemoteConfig.Current.Off("kina_witness");

    /// <summary>What the witness decided: confirmed and unjudged lines count, refused ones are logged, a rise no line claims counts from the counter.</summary>
    void SettleKina(KinaWitness.Outcome o, DateTime now)
    {
        if (!o.Any) return;
        foreach (var n in o.Notes) CrashLog.Note(n);
        foreach (var c in o.Confirmed) if (c.Tag is GameEvent ev) { CommitWith(ev, "counter"); LabelKina(c); }
        foreach (var c in o.Unjudged) if (c.Tag is GameEvent ev) CommitWith(ev, "unjudged");
        foreach (var c in o.Absorbed) CrashLog.Note($"{c.Line}: counted already from the Kinah counter's rise before this line was read: once");
        foreach (var c in o.Refused)
        {
            KinaRefused++;
            Score.Refused(c.At, c.Line, c.Amount);
            CrashLog.Note($"{c.Line}: the Kinah counter didn't rise by {c.Amount:N0} for it (a line read again, pushed up by a scroll, or misread): not counted");
        }
        foreach (var (amount, line, at) in o.FromCounter)
        {
            bool row = _cross.TakeSingleKinah(amount, now);
            if (InBase)
            {
                CrashLog.Note($"the Kinah counter rose {amount:N0} in a base ({Zone}) that no line claimed: a reward, a sale or the mail, never farming; not counted");
                continue;
            }
            // dated when the chat first showed it, else when the counter rose: that is when the kill was
            var ev = new KinahChanged(at == default || at > now ? now : at, amount, false) { Via = line != null ? "chat · unaligned · counter" : row ? "loot list · counter" : "counter" };
            CrashLog.Note(line != null
                ? $"{line}: never counted (garbled, or in a read that didn't line up), and the Kinah counter rose by {amount:N0} that no line claimed: counted (unaligned)"
                : row ? $"the Kinah counter rose {amount:N0} that no chat line claimed, and the loot list showed {amount:N0} Kina: counted from the two"
                      : $"the Kinah counter rose {amount:N0} that no chat line claimed: counted as Kina from the counter");
            if (row) BalanceAdded++;
            CommitWith(ev, "counter");
        }
    }
    // the Kinah counter's readings of the last few minutes, for confirming a reward table's coin slot
    readonly List<(DateTime At, long Balance)> _balanceHist = new();
    /// <summary>True when the Kinah counter rose by exactly <paramref name="amount"/> between two readings within a minute of <paramref name="t"/>.</summary>
    internal bool BalanceRose(long amount, DateTime t)
    {
        lock (_balanceHist)
        {
            var near = _balanceHist.Where(b => Math.Abs((b.At - t).TotalSeconds) <= 60).OrderBy(b => b.At).ToList();
            for (int i = 0; i < near.Count; i++) for (int j = i + 1; j < near.Count; j++) if (near[j].Balance - near[i].Balance == amount) return true;
            return false;
        }
    }
    /// <summary>
    /// The Kinah counter's rise that agrees with a reward slot's <paramref name="amount"/> within 1%: from any reading of the
    /// last minute to one taken within <paramref name="seconds"/> of <paramref name="t"/>, the closest to the amount. Null when
    /// none agrees. A table shows "600.0K"; the counter says exactly what came.
    /// </summary>
    internal long? BalanceRoseNear(long amount, DateTime t, double seconds = 10, double tolerance = 0.01)
    {
        if (amount < 1000) return null;
        lock (_balanceHist)
        {
            var near = _balanceHist.Where(b => (t - b.At).TotalSeconds <= 60 && (b.At - t).TotalSeconds <= seconds).OrderBy(b => b.At).ToList();
            long? best = null;
            for (int j = 1; j < near.Count; j++)
            {
                if (Math.Abs((near[j].At - t).TotalSeconds) > seconds) continue;
                for (int i = 0; i < j; i++)
                {
                    long rise = near[j].Balance - near[i].Balance;
                    if (rise > 0 && Math.Abs(rise - amount) <= amount * tolerance && (best == null || Math.Abs(rise - amount) < Math.Abs(best.Value - amount))) best = rise;
                }
            }
            return best;
        }
    }
    /// <summary>For tests: a Kinah counter reading.</summary>
    internal void SeedBalance(DateTime at, long balance) { lock (_balanceHist) _balanceHist.Add((at, balance)); }

    public TrackerSession(Rectangle? manualRegion, Settings s, ItemDictionary items, string kind, int? intervalMs = null)
    {
        _settings = s;
        _items = items;
        Instances.UseNames(items);   // synthetic ids keep their names across restarts (InstanceRun.Names)
        _parser = new ChatParser(items);
        // a partly hidden name is guessed among this run's items and the current enemy's loot table first
        // a partly hidden or close name is settled among this run's items and the loot tables of the enemies being fought:
        // the one on the target bar and those whose nameplates show around the character (2026-10-23)
        _parser.InRun = () => InRun;
        // the playing character's name, for its own Force-loot lines printed with it
        _parser.OwnName = () => Characters.Current is { NameRead: true } me ? me.Name : null;
        _parser.Likely = () => Engine.ItemRows().Select(r => r.Name)
            .Concat(new[] { Target.Name }.Concat(Engaged).Concat(GameEnemiesNow(DateTime.UtcNow)).Where(e => e != null).Distinct().SelectMany(e => LootBook.Current.TableOf(e!).Select(x => x.Item))).ToList();
        _parser.Fighting = Fighting;
        _parser.Rare = IsRare;
        // a misread settled by the candidate sets of the moment, and refused when it fits none of them (brief item 1)
        _parser.Context = NameContextNow;
        // a chat line whose count was lost takes it from the loot list's row for the same item (2026-10-24 13:07, Odyle x7)
        _parser.ListCount = ListCount;
        if (s.Ocr.NameColours) _parser.Colours = GradeColours.Load(ColoursPath);
        _textScale = s.Ocr.AutoScale ? new TextScale(s.Ocr.Scale, s.Ocr.TargetTextPx) { ToTarget = () => Update.RemoteConfig.Current.ChatScaleToTarget } : null;
        Engine = new SessionEngine(items);
        ZoneView = new SessionEngine(items);
        _cross = new LootCrossCheck(items) { Resolve = ResolveName };
        _cross.Gathered = GatherWitnessFor;
        _cross.SoulPiece = SoulPieceNow;
        _voter.Confirmed = l => FastChatOn && ListShows(_parser.Meaning(l).Key, _ctxNow);
        WireScore();
        _rows = new LootRows(items) { NewGather = (canon, first) => IsGatherName(canon) && GatherRaceAfter(first), NotARow = (obj, why) => { _repeats.Withdraw(obj); _cross.Withdraw(obj, why); } };
        // the item-name decoder, shadow only: a look for its model files now, the model itself on first use (NameDecoder)
        NameDecoder.Start(items);
        CraftView = new SessionEngine(items);
        Kind = kind;
        Region = manualRegion;
        ManualRegion = manualRegion != null;
        _interval = Math.Clamp(intervalMs ?? s.Ocr.IntervalMs, 250, 5000);
    }

    /// <summary>Locates the chat when no area was chosen, reads the zone once, and starts the loop. Throws with a plain message when the chat can't be found.</summary>
    public async Task StartAsync()
    {
        var game = GameWindow.Find(_settings.ProcessHints);
        GameRect = game;
        if (Region == null)
        {
            if (game == null) throw new InvalidOperationException("The game window wasn't found. Start the game (borderless or windowed), or choose the chat yourself.");
            // the chat isn't needed to start (Steven, 2026-10-22: the crafting screen hides it): the crafting panel, the loot
            // list, the zone and the target bar are read without it, and the chat is looked for every ten seconds
            Rectangle? region = null; string note = "";
            if (Cover(ChatLocator.Corner(game.Value)) is null) (region, note) = await ChatLocator.DetectAsync(game.Value);
            DetectNote = note;
            if (region is { } found) LastChat.Save(game.Value, found);
            else if (LastChat.For(game.Value) is { } last) { region = last; _chatKept = true; DetectNote = "where the chat was last found (it's hidden now)"; CrashLog.Note($"chat not visible at start: reading from its last place {last}"); }
            // nothing found and nothing kept (a frameless chat has no input box): where other trackers with this screen size found it
            if (region == null && await HintedChatAsync(game.Value) is { } hinted) { region = hinted; _chatKept = true; DetectNote = "found where other trackers with this screen size found the chat"; }
            if (region == null) { CrashLog.Note("chat not in view at start: reading the crafting panel, the loot list and the zone meanwhile, and looking for the chat every 10 seconds"); _chatTryAt = DateTime.UtcNow; }
            else { Region = region; _anchor = game; }
        }
        if (Region is { } r0) _reader = NewReader(r0);
        ReportLayout();
        if (game != null && Cover(ZoneLocator.Strip(game.Value)) == null) await ReadZone(game.Value);
        _loop ??= Task.Run(() => Loop(_cts.Token));
    }

    /// <summary>
    /// The chat area other trackers found on a game window of this size (/v1/layout), when a read there shows chat
    /// lines; null otherwise. Only ever a first place to look: the reading itself is the same as anywhere.
    /// </summary>
    async Task<Rectangle?> HintedChatAsync(Rectangle game)
    {
        try
        {
            var hints = await AccuracyClient.LayoutAsync(_settings.Upload, game.Width, game.Height);
            if (hints == null || hints.Count == 0) return null;
            var best = LayoutProfile.Best(hints, 0);
            if (best == null) return null;
            var r = LayoutProfile.ToRect(best.Box, game);
            var lines = await ScreenReader.ReadBoxesAsync(r, 2, boost: true);
            if (!ChatLocator.LooksLikeChat(lines)) { CrashLog.Note($"the chat area other trackers use on {game.Width}x{game.Height} shows no chat lines here"); return null; }
            CrashLog.Note($"chat found where {best.Installs} other tracker(s) on {game.Width}x{game.Height} found it");
            return r;
        }
        catch (Exception ex) { CrashLog.Write("layout hint", ex); return null; }
    }

    string? _pendingZone; string? _unlistedTitle;

    /// <summary>Two reads of the same title, allowing the recognizer a letter or two.</summary>
    static bool Close(string a, string b)
    {
        a = a.ToLowerInvariant(); b = b.ToLowerInvariant();
        if (a == b) return true;
        int max = Math.Max(1, Math.Min(a.Length, b.Length) / 6);
        if (Math.Abs(a.Length - b.Length) > max) return false;
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length] <= max;
    } DateTime _zoneNoteAt = DateTime.MinValue;

    async Task ReadZone(Rectangle game)
    {
        try
        {
            var (zone, note) = await ZoneLocator.DetectAsync(game);
            ZoneNote = zone == null ? note : "";
            if (zone != null) ZoneSeenAt = DateTime.UtcNow;
            if (zone != null && !ZoneLocator.IsVerified(zone))
            {
                // an unfamiliar label becomes the zone only when two reads in a row agree; a stray read (a button, a tooltip) keeps the last zone
                if (!string.Equals(_pendingZone, zone, StringComparison.Ordinal)) { _pendingZone = zone; zone = null; }
            }
            else _pendingZone = null;
            // the minimap names a place on no list, twice in a row (an expedition's inner area, an event area): from now on
            // the count goes under Unknown zone, never under the last zone that was read (Steven, 2026-10-21: refining
            // stones from an expedition landed on Eastern Cantas Valley)
            if (zone == null && ZoneLocator.LastUnlisted is { } u)
            {
                if (_unlistedTitle != null && Close(_unlistedTitle, u) && Engine.Zone != SessionEngine.UnknownZone)
                {
                    zone = SessionEngine.UnknownZone;
                    CrashLog.Note($"zone: \"{u}\" is on no list, so this counts under Unknown zone, not under {Engine.Zone ?? "the last zone"}");
                }
                _unlistedTitle = u;
            }
            else if (zone != null) _unlistedTitle = null;
            if (zone == null && Engine.Zone == null && (DateTime.UtcNow - _zoneNoteAt).TotalSeconds >= 60) { _zoneNoteAt = DateTime.UtcNow; CrashLog.Note($"zone read: {note}"); }
            ApplyZone(zone, DateTime.UtcNow);
        }
        catch (Exception ex) { CrashLog.Write("zone", ex); }
        _zoneAt = DateTime.UtcNow;
    }

    /// <summary>
    /// A zone read, after the checks above (null: nothing new to say). Also what replay feeds the recorded zone reads
    /// through, so a run's edges are measured on what the minimap really showed.
    /// </summary>
    internal void ApplyZone(string? zone, DateTime now)
    {
        // every area of the Abyss is one zone, "Abyss" (Steven, 2026-11-13: "count all abyss as 1 zone for tracking"): moving
        // from Sulfur Tree Island to Devastated Remnants ends nothing and starts nothing; the area is only said in the log
        if (zone != null && zone != ZoneLocator.Abyss && ZoneLocator.IsAbyss(zone))
        {
            if (!string.Equals(zone, _abyssArea, StringComparison.OrdinalIgnoreCase))
                CrashLog.Note($"zone: {zone} ({ZoneLocator.AbyssRegion(zone) ?? "Reshanta"}), counted as the Abyss");
            _abyssArea = zone;
            zone = ZoneLocator.Abyss;
        }
        else if (zone != null && zone != SessionEngine.UnknownZone) _abyssArea = null;
        if (zone != null && zone != Engine.Zone)
        {
            if (zone != SessionEngine.UnknownZone) CrashLog.Note($"zone: {zone}" + (ZoneLocator.KindOf(zone) is { } kind ? $" ({kind})" : ""));
            // the trace keeps every zone change beside the chat, so a replay knows where each read happened
            ReadTrace.Signal(now, "zone", zone);
            Report.Lines("zone", new[] { zone }, now);
        }
        Engine.SetZone(zone);
        Secondary?.SetZone(zone);
        Instances.Zone(zone, now);
        // the zone view and the overall count follow the place the player is in for real, not each read (Place)
        SteadyDue(zone, now);
        ZoneView.SetZone(zone); _moveZone?.SetZone(zone); _moveAll?.SetZone(zone);
        // the all-zones and Today counts only move on: a zone change never starts them over
        AllView?.SetZone(zone); DayView?.SetZone(zone); HeldZone?.SetZone(zone); HeldAll?.SetZone(zone);
    }

    // ---- the place, steadily (0.10.70) ----
    // Steven, 2026-11-13: "we gotta stop switching between zones its really fucking everything up for farming", "dont restart
    // the area every time u go somewhere else". Until 0.10.70 every zone read that differed started the zone view over, and a
    // read across the Abyss's edge started the overall count over: on his log of that day 18 zone-view restarts an hour, and
    // the overall count 10 times in one hour of flying between the Abyss's areas.

    /// <summary>How long a new place must be read before the player is taken to be there (no loading screen, no instance's edge).</summary>
    public const double SteadySeconds = 60;
    string? _place, _placeZone;
    (string Place, string Zone, DateTime Since)? _placeNext;
    SessionEngine? _moveZone, _moveAll;
    DateTime _loadedAt = DateTime.MinValue;

    /// <summary>
    /// The place the player is farming: an expedition's areas are one place (its name, ZoneLocator.RunName), and a new place
    /// counts only once it was read for <see cref="SteadySeconds"/>, or right away behind a loading screen (a teleport, a
    /// portal) or across an instance's edge. A walk into a neighbouring zone and back, or a misread, moves nothing. What the
    /// window's "here" and the zone view are about; null before any zone was read.
    /// </summary>
    public string? Place => _place;
    /// <summary>A place on the zone's whole: an expedition's areas are the expedition.</summary>
    public static string? PlaceOf(string? zone) => zone == null || zone == SessionEngine.UnknownZone ? zone : ZoneLocator.RunName(zone);
    /// <summary>A loading screen was up (the scene reader, or replay's "scene Loading" note): a zone read after it is a real move.</summary>
    internal void LoadingSeen(DateTime at) { if (at > _loadedAt) _loadedAt = at; }
    /// <summary>
    /// Kinah paid out of the Market (the game's messages): a teleport's fee, most often. A teleport in the open world shows no
    /// loading screen, so a new zone read in the <see cref="FeeMoveSeconds"/> after the fee is the move it paid for, made at once
    /// (Steven, 2026-11-25: the "here" figures stayed on the old zone a minute after each teleport, 10:13:55 180,000 Kinah).
    /// </summary>
    internal void FeePaid(DateTime at) { if (at > _feeAt) _feeAt = at; }
    DateTime _feeAt = DateTime.MinValue;
    internal const double FeeMoveSeconds = 30;

    void SteadyDue(string? zone, DateTime now)
    {
        if (Scene.Current == KinahLedger.Session.Scene.Loading) LoadingSeen(now);
        // a move held long enough is made first: the read that comes after it is judged from there
        if (_placeNext is { } held && (now - held.Since).TotalSeconds >= SteadySeconds) MoveTo(held.Place, held.Zone, held.Since.AddSeconds(SteadySeconds), $"read for {SteadySeconds:0} s", held.Since);
        string? place = PlaceOf(zone);
        if (place != null && place != SessionEngine.UnknownZone)
        {
            if (_place == null) { _place = place; _placeZone = zone; }
            else if (place == _place)
            {
                if (_placeNext is { } back) CrashLog.Note($"place: back in {_place} after {(now - back.Since).TotalSeconds:0} s in {back.Place}: nothing starts over");
                _placeNext = null; _moveZone = null; _moveAll = null;
            }
            else if ((now - _loadedAt).TotalSeconds is >= 0 and <= 30) MoveTo(place, zone!, now, "after a loading screen");
            else if ((now - _feeAt).TotalSeconds is >= -2 and <= FeeMoveSeconds) MoveTo(place, zone!, now, "after a teleport's fee");
            else if (ZoneLocator.KindOf(zone) != null || ZoneLocator.KindOf(_place) != null) MoveTo(place, zone!, now, "an instance's edge");
            else if (_placeNext?.Place != place)
            {
                // the counts from this read on, held in case the move is real: the zone view, and the overall count if it crosses the Abyss's edge
                bool crossing = OpenWorld(_placeZone) && OpenWorld(zone) && ZoneLocator.IsAbyss(_placeZone) != ZoneLocator.IsAbyss(zone);
                if (_moveZone == null) { _moveZone = new SessionEngine(_items); _moveZone.SetZone(zone); }
                if (crossing && AllView != null) { if (_moveAll == null) { _moveAll = new SessionEngine(_items); _moveAll.SetZone(zone); } }
                else _moveAll = null;
                _placeNext = (place, zone!, _placeNext?.Since ?? now);
            }
        }
    }

    /// <param name="from">When the move began: its first read when it was held for <see cref="SteadySeconds"/>, else <paramref name="now"/>.</param>
    void MoveTo(string place, string zone, DateTime now, string why, DateTime? from = null)
    {
        string? was = _place, wasZone = _placeZone;
        _place = place; _placeZone = zone; _placeNext = null;
        PlaceMoves++;
        // the PvP panel's kills belong to one visit to a place (Steven, 2026-12-02: "THE PvP KILL LIST SHOULD NOT CARRY OVER
        // EITHER - LEAVING AND COMING BACK TO THE ZONE STARTS IT ANEW"): a real move empties it, of what came before the move's
        // first read only. A misread or a short walk out and back never gets here, so it never wipes the list.
        int pvpGone = _pvp?.Clear(from ?? now) ?? 0;
        if (pvpGone > 0) CrashLog.Note($"pvp: {pvpGone} kill{(pvpGone == 1 ? "" : "s")} put away ({was} → {place})");
        // into a dungeon: the people who applied to the group before it are no longer waiting (Steven, 2026-12-02: the list
        // "SHOULD DISAPPEAR AFTER YOU GO IN A DUNGEON"); the reader does it at once from the game's own entry, this when it missed it
        if (ZoneLocator.KindOf(zone) == "Expedition") _packets?.ApplicantsGone(now, "into " + place);
        // a new place starts the zone view over (its tables are this place's alone), from the move's first read when it was held
        OfferBest();
        var z = _moveZone;
        if (z == null) { z = new SessionEngine(_items); z.SetZone(zone); }
        ZoneView = z; _moveZone = null;
        // into the Abyss from the world, or back out (Steven, 2026-11-11: "switching to Abyss from normal world should change
        // it, though it shouldn't persist there"): another kind of farming, so the overall count starts over, but only on a real move
        bool crossing = AllView != null && OpenWorld(wasZone) && OpenWorld(zone) && ZoneLocator.IsAbyss(wasZone) != ZoneLocator.IsAbyss(zone);
        CrashLog.Note($"place: {was} → {place} ({why})" + (crossing ? $": {(ZoneLocator.IsAbyss(zone) ? "into the Abyss" : "out of the Abyss")}, so the overall count starts over" : ""));
        if (crossing) { _freshAll = _moveAll; OverallRestart?.Invoke(now); _freshAll = null; }
        _moveAll = null;
    }
    SessionEngine? _freshAll;
    /// <summary>Moves to another place since the session started: the zone view started over this often (replay's console says it).</summary>
    public int PlaceMoves { get; private set; }
    /// <summary>For the watcher's <see cref="OverallRestart"/>: the overall count held since the move's first read, when there is one (else null: a new one).</summary>
    public SessionEngine? FreshAll => _freshAll;

    int _emptyReads;
    /// <summary>The Abyss area the minimap last named (the zone is "Abyss" for all of them): for the log only.</summary>
    string? _abyssArea;

    // the game window as it was when the chat area was found (auto mode): the area is kept relative to it, so the game
    // moving (a tab out and back, a drag) moves the area with it, and the game changing size (fullscreen to windowed,
    // a resolution change) finds the chat again at once instead of after twenty empty reads
    Rectangle? _anchor;
    DateTime _refindAt = DateTime.MinValue;

    /// <summary>Keeps the chat area on the game: shifted when the game moved, found again when the game changed size.</summary>
    /// <summary>True once the chat has been found; until then the rest of the game's screen is read without it.</summary>
    public bool ChatFound => Region != null;
    DateTime _chatTryAt = DateTime.MinValue;

    /// <summary>With no chat yet, looks for it every ten seconds; found, it is read from then on and its place kept for next time.</summary>
    async Task FindChatAsync()
    {
        if (ManualRegion || (DateTime.UtcNow - _chatTryAt).TotalSeconds < 10) return;
        _chatTryAt = DateTime.UtcNow;
        if (GameWindow.Find(_settings.ProcessHints) is not { } g) return;
        GameRect = g;
        if (Cover(ChatLocator.Corner(g)) != null) return;
        var (region, note) = await ChatLocator.DetectAsync(g);
        if (region is not { } r) return;
        Region = r; _anchor = g; _reader = NewReader(r); DetectNote = note;
        _tracker.Rebase();
        LastChat.Save(g, r);
        CrashLog.Note($"chat found: {r.Width} x {r.Height} at {r.X}, {r.Y}");
        ReportLayout();
    }

    // the chat area in use came from where it was found last time or from other trackers' hint, because the chat wasn't in
    // view at start: it is looked for on screen again until it is found by its input box (RefindKeptChatAsync)
    bool _chatKept;
    DateTime _keptTryAt = DateTime.MinValue;
    /// <summary>How often a kept chat area is checked against the screen.</summary>
    public const double KeptRetrySeconds = 30;

    /// <summary>
    /// A kept chat area can be wrong for today's chat (2026-10-24, Steven's 5120x2160 screen: every start since the 23rd
    /// read "its last place", whose bottom sat three lines above the chat's newest line, so a line was read only once three
    /// more had pushed it up: pickups counted 2.3 to 9.4 s after they showed, and in a quiet chat not until it scrolled).
    /// Reads that show lines never trigger the empty-read re-find, so this looks for the chat every
    /// <see cref="KeptRetrySeconds"/> while the area is a kept one, and once its input box is found the area becomes the
    /// found one and is saved. No rebase: the lines below the old area's bottom were never read, so the next read's lines
    /// after the overlap count as new, once.
    /// </summary>
    async Task RefindKeptChatAsync()
    {
        if (!_chatKept || ManualRegion || (DateTime.UtcNow - _keptTryAt).TotalSeconds < KeptRetrySeconds) return;
        _keptTryAt = DateTime.UtcNow;
        try
        {
            if (GameWindow.Find(_settings.ProcessHints) is not { } g || Cover(ChatLocator.Corner(g)) != null) return;
            var (found, note) = await ChatLocator.DetectAsync(g);
            // only the input row is sure; a guess from the lines on screen is no better than the kept place
            if (found is not { } r || !note.Contains("input box", StringComparison.OrdinalIgnoreCase)) return;
            _chatKept = false;
            LastChat.Save(g, r);
            if (Region is { } was && was == r) { CrashLog.Note("chat found on screen where it was kept"); return; }
            CrashLog.Note($"chat found on screen at {r.X}, {r.Y} ({r.Width} x {r.Height}); the kept area was {Region}: reading the found one now ({note})");
            Region = r; _anchor = g; _reader = NewReader(r); DetectNote = note;
            ReportLayout();
        }
        catch (System.ComponentModel.Win32Exception) { throw; }
        catch (Exception ex) { CrashLog.Write("chat re-find", ex); }
    }

    /// <summary>
    /// Where the chat was last found automatically, per game window size, in %LOCALAPPDATA%\KinahLedger\chat-last.json
    /// (relative to the game window), so a start while the chat is hidden still reads it once it shows.
    /// </summary>
    static class LastChat
    {
        static string PathOf => Path.Combine(CrashLog.Dir, "chat-last.json");

        public static void Save(Rectangle game, Rectangle chat)
        {
            try { File.WriteAllText(PathOf, System.Text.Json.JsonSerializer.Serialize(new[] { game.Width, game.Height, chat.X - game.X, chat.Y - game.Y, chat.Width, chat.Height })); }
            catch (Exception ex) { CrashLog.Write("chat last place", ex); }
        }

        public static Rectangle? For(Rectangle game)
        {
            try
            {
                if (!File.Exists(PathOf)) return null;
                var v = System.Text.Json.JsonSerializer.Deserialize<int[]>(File.ReadAllText(PathOf));
                if (v is not { Length: 6 } || v[0] != game.Width || v[1] != game.Height) return null;
                return new Rectangle(game.X + v[2], game.Y + v[3], v[4], v[5]);
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>An item picked up in a base that isn't Odyle: the only thing farmed in a base (Steven, 2026-10-22).</summary>
    bool InBaseNotOdyle(GameEvent ev) => ev is ItemAcquired a && ZoneLocator.IsBase(Zone) && !_items.NameOf(a.ItemId).Contains("Odyle", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Kina that comes in a base: never farming, since no enemy is fought there; it is a reward, a sale or the mail (Steven,
    /// 2026-10-28: a Daeva Pass level reward's 9,000 Kina, claimed in Dawn Legion Base at 09:18:53 as its window closed, was
    /// counted as farming Kinah and a kill, and Today's Farming strip showed "0:02 farming · 1 kill · 9K" on a day with no
    /// farming). Such a line is a reward (bound Kina: tracked, never farming); a rise of the Kinah counter no line claims is
    /// left out.
    /// </summary>
    bool InBaseKina(GameEvent ev) => ev is KinahChanged { Bound: false, Delta: > 0 } && InBase;
    bool InBase => ZoneLocator.IsBase(Zone);

    async Task FollowGameAsync()
    {
        if (ManualRegion || _anchor is not { } a) return;
        var game = GameWindow.Find(_settings.ProcessHints);
        if (game is not { } g) return;   // minimized or gone: the cover check pauses, and the area waits where it was
        GameRect = g;
        if (g == a) return;
        if (g.Size == a.Size)
        {
            // same window, new place: the chat sits where it did inside it
            var moved = Region!.Value; moved.Offset(g.X - a.X, g.Y - a.Y);
            Region = moved; _reader = NewReader(moved); _anchor = g;
            DetectNote = "the chat area moved with the game";
            return;
        }
        if ((DateTime.UtcNow - _refindAt).TotalSeconds < 5 || Cover(ChatLocator.Corner(g)) != null) return;
        _refindAt = DateTime.UtcNow;
        var (again, note) = await ChatLocator.DetectAsync(g);
        if (again == null) return;   // the chat may be faded: the empty-read rule keeps trying
        Region = again; _reader = NewReader(again.Value); _anchor = g;
        _tracker.Rebase();
        DetectNote = "re-found after the game changed size: " + note;
        ReportLayout();
    }

    async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var t0 = DateTime.UtcNow;
            bool reading = false, backup = false, idle = false;
            Housekeeping.PassStarted();   // the folder's cleaning waits until the pass is over
            try
            {
                await FollowGameAsync();
                DrainPackets();   // what the game's own messages said since the last pass (TrackerSession.Packets.cs)
                DrainFights();    // ...about boss fights, for the Parser (TrackerSession.Parser.cs)
                // while the packets count items and Kinah the screen is their backup: no loot list, a slow pace (TrackerSession.Packets.cs)
                backup = ScreenBackup(KinahLedger.Packets.PacketClock.Now);
                await PartyFrameDue();   // the party list's classes for the Parser, now and then (TrackerSession.Parser.cs)
                // nothing on screen to pick up (a loading screen, the disconnect dialog, for 30 s): the scene alone, every 2 s,
                // until a frame that isn't such a screen, which this same pass then reads in full (SceneState.Idle)
                bool sceneDone = false;
                if (Scene.Idle)
                {
                    var p0 = DateTime.UtcNow;
                    await ScenePassAsync(p0);
                    sceneDone = true;
                    if (Scene.Idle)
                    {
                        idle = true; reading = true; Paused = "";
                        IdlePass(p0);
                        WindowCapture.TrimKept(all: true);   // nothing is recognized while idle: the kept bitmaps go
                        NotePass((DateTime.UtcNow - p0).TotalMilliseconds); _idlePasses++;
                        Audit();
                    }
                }
                if (!idle && Region == null) await FindChatAsync();
                if (idle) { }   // read nothing else this pass
                else if (Region == null)
                {
                    // no chat yet: everything else on the game's screen is still read
                    if (GameWindow.Find(_settings.ProcessHints) is { } gw) GameRect = gw;
                    Paused = "";
                    var p0 = DateTime.UtcNow;
                    var off = Update.RemoteConfig.Current;
                    // what is on screen, first: every reader below asks it (SceneState, Prompt 9); done already when the pass began idle
                    if (!sceneDone) await ScenePassAsync(p0);
                    var listGate = Verdict("loot_list");
                    var list = off.Off("loot_list") || listGate == Gate.Skip || backup ? NoListRead() : Times.Time("list", () => LootReadAsync());
                    if (listGate == Gate.Skip || backup) _rows.Reset();
                    if (!off.Off("target") && Runs("target")) await Times.Time("target", TargetDueAsync);
                    if (!off.Off("craft_panel")) await Times.Time("craft", CraftPanelDue);
                    var listRead = await list;
                    await Times.Time("list", () => LootGated(listRead, listGate));
                    if (!off.Off("reward_grid") && Runs("reward_grid")) await Times.Time("grid", RewardGridDue);
                    Times.Time("anchors", AnchorsDue);
                    LivePass((DateTime.UtcNow - p0).TotalMilliseconds, backup);
                    Accuracy.Add("list_only", _cross.Added - _accAdded); _accAdded = _cross.Added;
                    Accuracy.Add("list_matched", _cross.Matched - _accMatched); _accMatched = _cross.Matched;
                    // the game is read, but not its chat: chat-not-found time for the health numbers
                    reading = true; Accuracy.AddChatLost((DateTime.UtcNow - t0).TotalSeconds);
                    Audit();
                }
                // only the game is read: while it is minimized or another window sits over the chat, nothing is read and the clocks stop
                else if (Cover(Region.Value) is { } cover)
                {
                    Engine.Pause(); Secondary?.Pause(); foreach (var v in Views()) v.Pause();
                    Paused = cover.StartsWith("the game") ? cover : cover + " covers the chat";
                    LastError = "";
                    WindowCapture.TrimKept(all: true);   // minimized or covered: nothing is recognized, the kept bitmaps go
                }
                else
                {
                    // Clear a cover as soon as the game is readable, even when the scene delays the next chat read.
                    if (Paused.Length > 0) { Paused = ""; _tracker.Rebase(); }
                    // the loot list is read beside the chat, not after it: a pass takes the slower of the two
                    var p0 = DateTime.UtcNow;
                    var off = Update.RemoteConfig.Current;
                    // what is on screen, first: every reader below asks it (SceneState, Prompt 9); done already when the pass began idle
                    if (!sceneDone) await ScenePassAsync(p0);
                    PacketsDue();   // the game's messages between the readers too (0.10.70): a pass of half a second holds no count
                    var listGate = Verdict("loot_list");
                    var list = off.Off("loot_list") || listGate == Gate.Skip || backup ? NoListRead() : Times.Time("list", () => LootReadAsync());
                    if (listGate == Gate.Skip || backup) _rows.Reset();
                    var chatGate = Verdict("chat");
                    if (chatGate != Gate.Skip) await Times.Time("chat", () => ReadOnce(chatGate, () => PeekList(list)));
                    PacketsDue();
                    await RefindKeptChatAsync();
                    if (!off.Off("target") && Runs("target")) await Times.Time("target", TargetDueAsync);
                    PacketsDue();
                    if (!off.Off("craft_panel")) await Times.Time("craft", CraftPanelDue);
                    var listRead = await list;
                    PacketsDue();
                    await Times.Time("list", () => LootGated(listRead, listGate));
                    PacketsDue();
                    Times.Time("grid", RewardShot);
                    if (!off.Off("reward_grid") && Runs("reward_grid")) await Times.Time("grid", RewardGridDue);
                    // not while the game's data names the enemies here (TrackerSession.Enemies.cs)
                    if (!off.Off("nameplates") && Runs("nameplates") && !GameNamesEnemies(DateTime.UtcNow)) await Times.Time("nameplates", PlatesDue);
                    if (Runs("header")) await Times.Time("header", HeaderDue);
                    Times.Time("anchors", AnchorsDue);
                    LivePass((DateTime.UtcNow - p0).TotalMilliseconds, backup);
                    // the loot list's part in the health numbers: pickups only it saw, and rows that matched a chat line
                    Accuracy.Add("list_only", _cross.Added - _accAdded); _accAdded = _cross.Added;
                    Accuracy.Add("list_matched", _cross.Matched - _accMatched); _accMatched = _cross.Matched;
                    reading = true;
                    Audit();
                }
                if (!Update.RemoteConfig.Current.Off("zone")) await ZoneDueAsync();
                UpdateDoing(DateTime.UtcNow);
                // a reward picture filed a few seconds ago, judged once its chat lines are in
                TableWitnessDue(DateTime.UtcNow);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // the screen can't be copied: the session is locked, a secure prompt is up, or a display is switching. Wait, like a cover.
                Engine.Pause(); Secondary?.Pause(); foreach (var v in Views()) v.Pause();
                Paused = "the screen can't be read right now (locked, or a system prompt is up)";
                LastError = "";
            }
            catch (Exception ex) { LastError = ex.Message; CrashLog.Write("read loop", ex); }
            Housekeeping.PassEnded();
            Housekeeping.RunIfDue(DateTime.Now);   // at most hourly, on its own thread
            WindowCapture.TrimKept();   // recognizer bitmaps unused for a while go, also on passes that recognize nothing
            Updated?.Invoke();

            int spent = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
            // during a fight (loot, a kill or a loot list row in the last FightSeconds) about three reads a second, so a line
            // or a row up for a moment is read more than once; idle, the usual pace, since back-to-back reading costs a CPU core
            int every = (DateTime.UtcNow - _lastActivity).TotalSeconds <= FightSeconds ? Math.Min(_interval, Update.RemoteConfig.Current.FightIntervalMs) : _interval;
            // as the packets' backup, a slow pace and a capped share of a core (PassWait). The wait ends early for the game's
            // messages, which are counted as they come (TrackerSession.Packets.cs)
            // idle (nothing on screen to pick up): the scene check alone, every IdlePassMs
            int wait = idle ? SceneState.IdlePassMs - spent : PassWait(spent, every, backup);
            if (wait > 0) await WaitWithPacketsAsync(wait, ct);
            else PacketsDue();
            // reading time for the health numbers: the passes the game was read, wait included
            if (reading) Accuracy.AddReading((DateTime.UtcNow - t0).TotalSeconds);
        }
        _probe?.Dispose(); _probe = null;
        SaveColours();
        Engine.Finish();
        CrashLog.FlushHeld();   // the counts of lines repeated in the last minute
    }

    // ---- what is on screen (SceneState, Prompt 9) ----
    /// <summary>The scene classifier: one state per pass, which every reader in <see cref="Loop"/> asks before it runs.</summary>
    public SceneState Scene { get; } = new();
    /// <summary>What the gate says to <paramref name="reader"/> this pass (everything runs before the first frame: replays, the bank).</summary>
    internal Gate Verdict(string reader) => Scene.GateFor(reader);
    bool Runs(string reader) => Verdict(reader) == Gate.Run;
    /// <summary>How long the Kinah counter's numbers and the chat box's lines stand for "the HUD is up".</summary>
    public const double HudAnchorSeconds = 25, ChatAnchorSeconds = 30;

    /// <summary>
    /// The scene's part of a pass, before any reader: the crafting panel's locator, a thumbnail of the game window, the
    /// readers' signs, the classifier, then the reads held while the scene was Unknown, released or dropped.
    /// </summary>
    async Task ScenePassAsync(DateTime now)
    {
        _probe?.Dispose(); _probe = null;
        // the crafting panel's locator is the craft reader's time; the thumbnail, the classifier and the held reads the scene's
        if (!Update.RemoteConfig.Current.Off("craft_panel") && !Scene.Idle && CraftProbeDue(now))
        {
            _probe = await Times.Time("craft", CraftProbeAsync);
            if (_probe is { Sample.Visible: true }) _probeCadence.Seen(now);
        }
        var scene = System.Diagnostics.Stopwatch.StartNew();
        System.Drawing.Bitmap? thumb = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { if (GameRect is { } g) thumb = FrameThumb.Capture(g, _settings.ProcessHints); }
        catch (Exception ex) { CrashLog.Write("scene picture", ex); }
        if (thumb != null) Scene.AddPictureMs(sw.Elapsed.TotalMilliseconds);
        using (thumb) ScenePass(thumb, SignalsNow(now), now);
        await SettleHeldAsync(now);
        Times.Add("scene", scene.Elapsed.TotalMilliseconds);
    }

    /// <summary>
    /// What an idle pass (<see cref="SceneState.Idle"/>) does besides the scene: no reader runs, and the loot list's rows
    /// start over as when the scene skips the list. Also what a replay with --idle does for each read the idle loop leaves out.
    /// </summary>
    internal void IdlePass(DateTime now) => ListGated(new List<LootLine>(), now, Gate.Skip);
    int _idlePasses;

    /// <summary>One pass of the classifier (also what the tests feed their synthetic frames through).</summary>
    internal bool ScenePass(System.Drawing.Bitmap? thumb, SceneSignals signals, DateTime now) => Loaded(Scene.Observe(thumb, signals, now), now);
    internal bool ScenePass(FrameStats? stats, SceneSignals signals, DateTime now) => Loaded(Scene.Observe(stats, signals, now), now);
    /// <summary>
    /// A loading screen seen by the scene pass marks the move behind it (<see cref="LoadingSeen"/>) at once: the zone read after
    /// it comes when the minimap is back, and SteadyDue only runs on a read, so it never saw the Loading scene itself (Steven,
    /// 2026-11-25 11:21:49: a loading screen into the Abyss, the minimap read the Abyss at 11:21:57, the place moved 70 s later)
    /// </summary>
    bool Loaded(bool changed, DateTime now) { if (Scene.Current == KinahLedger.Session.Scene.Loading) LoadingSeen(now); return changed; }

    /// <summary>The readers' signs this pass, from what they last saw.</summary>
    SceneSignals SignalsNow(DateTime now) => new()
    {
        CraftPanel = _probe is { Sample.Visible: true } && _panelIsCraft,
        CraftWindow = Target.CraftAt != DateTime.MinValue && (now - Target.CraftAt).TotalSeconds is >= -1 and <= SceneSignals.WindowSeconds,
        Market = MarketOpen?.Invoke(now) == true,
        RewardTitle = Target.RewardOpen(now),
        RewardTable = _gridSeenAt != DateTime.MinValue && (now - _gridSeenAt).TotalSeconds <= SceneSignals.WindowSeconds,
        EventCards = _eventScreenUp && (now - _eventScreenAt).TotalSeconds <= SceneSignals.WindowSeconds,
        CounterStrip = Anchors.SeenWithin("kinah-strip", now, HudAnchorSeconds),
        ChatBox = Region != null && _chatLinesAt != DateTime.MinValue && (now - _chatLinesAt).TotalSeconds <= ChatAnchorSeconds,
    };

    // ---- reads held while the scene is Unknown ----
    sealed record HeldRead(string Reader, DateTime At, List<string>? Chat, List<LootLine>? List);
    readonly List<HeldRead> _held = new();
    /// <summary>Held reads older than this, or past this many, are dropped while the scene stays Unknown.</summary>
    public const double HoldSeconds = 20; public const int HoldMax = 60;
    /// <summary>Reads held, released into a settled state that allows them, and dropped, since the start.</summary>
    public int SceneHeld { get; private set; }
    public int SceneReleased { get; private set; }
    public int SceneDropped { get; private set; }
    bool _holdOverflowNoted;

    void HoldRead(string reader, DateTime at, List<string>? chat, List<LootLine>? list)
    {
        _held.Add(new HeldRead(reader, at, chat, list));
        SceneHeld++;
        int old = _held.RemoveAll(h => (at - h.At).TotalSeconds > HoldSeconds);
        if (_held.Count > HoldMax) { old += _held.Count - HoldMax; _held.RemoveRange(0, _held.Count - HoldMax); }
        if (old > 0)
        {
            SceneDropped += old;
            if (!_holdOverflowNoted) { _holdOverflowNoted = true; CrashLog.Note($"scene still Unknown: held reads older than {HoldSeconds:0} s dropped ({Scene.Explain()})"); }
        }
    }

    /// <summary>For tests: how many reads are held now.</summary>
    internal int HeldNow => _held.Count;

    /// <summary>
    /// Once the scene settles (or the gate is off), each held read goes where the settled state says: counted, in the
    /// order read, at the time it was read, when its reader is valid there; dropped otherwise. One log line either way.
    /// </summary>
    internal async Task SettleHeldAsync(DateTime now)
    {
        if (_held.Count == 0 || (Scene.Enabled && !Scene.Settled)) return;
        var held = _held.ToList();
        _held.Clear(); _holdOverflowNoted = false;
        var go = held.Where(h => Verdict(h.Reader) == Gate.Run).ToList();
        var drop = held.Except(go).ToList();
        SceneReleased += go.Count; SceneDropped += drop.Count;
        string Readers(List<HeldRead> l) => string.Join(",", l.Select(h => h.Reader).Distinct());
        CrashLog.Note($"scene {Scene.Current}: {go.Count} read(s) held while Unknown released" + (go.Count > 0 ? $" ({Readers(go)})" : "") +
            (drop.Count > 0 ? $"; {drop.Count} dropped ({Readers(drop)}): not valid in {Scene.Current}" : ""));
        foreach (var h in go)
        {
            if (h.Chat != null)
            {
                ProcessChat(h.Chat, h.At);
                if (_rare.Waiting > 0) await ResolveRareAsync("chat", null, default);   // its picture is gone: counted as read, unconfirmed
            }
            else if (h.List != null)
            {
                ProcessList(h.List, h.At);
                if (_rare.Waiting > 0) await ResolveRareAsync("list", null, default);
            }
        }
    }

    /// <summary>
    /// One read of the chat (the game is in view there): count the new lines, re-find a lost chat, re-read the zone when
    /// due. <paramref name="gate"/> Hold (the scene is Unknown): the lines are read and held, not counted (ChatGated).
    /// </summary>
    async Task ReadOnce(Gate gate = Gate.Run, Action? beforeCount = null)
    {
        Engine.Resume(); Secondary?.Resume(); foreach (var v in Views()) v.Resume();
        var lines = await _reader!.ReadAsync();
        _parser.NoteAccents(_reader.LastAccents);
        if (lines.Count > 0) { LastLinesAt = DateTime.UtcNow; ReadTrace.Chat(DateTime.UtcNow, lines); Report.Lines("chat", lines, DateTime.UtcNow); QuestCounter(lines); }
        Reads++;
        Accuracy.Add("chat_reads");
        var readAt = DateTime.UtcNow;
        // chat-not-found time: from a re-find that found nothing until a read shows lines again
        if (lines.Count > 0) _chatLost = false;
        else if (_chatLost && _lastChatReadAt != DateTime.MinValue) Accuracy.AddChatLost((readAt - _lastChatReadAt).TotalSeconds);
        _lastChatReadAt = readAt;
        // the chat moved or the UI was toggled: after a stretch of empty reads, find it again (auto mode only)
        _emptyReads = lines.Count == 0 ? _emptyReads + 1 : 0;
        if (!ManualRegion && _emptyReads >= 20)
        {
            _emptyReads = 0;
            var g = GameWindow.Find(_settings.ProcessHints);
            if (g != null && Cover(ChatLocator.Corner(g.Value)) == null)
            {
                // around the chat's anchor once it has held still (layout.anchor.chat), else the whole bottom-left quarter
                var near = Anchors.ChatCrop.Crop(g.Value, Update.RemoteConfig.Current.AnchorChat);
                var (again, note) = await ChatLocator.DetectAsync(g.Value, near);
                // not there: the whole quarter for this one look, the lock kept (2026-10-24: one miss dropped it and the next
                // pass took it again, 13:07:23 to 13:07:41, the chat on screen throughout). Only a miss in the whole quarter
                // too counts against the anchor; found elsewhere, the next sighting moves it (AnchoredCrop drops it then)
                if (again == null && near != null)
                {
                    (again, note) = await ChatLocator.DetectAsync(g.Value);
                    if (again == null) Anchors.ChatCrop.Missing(g.Value, "the chat wasn't found around its anchor or in the corner");
                }
                if (again != null && again != Region) { Region = again; _reader = NewReader(again.Value); _anchor = g; DetectNote = "re-found: " + note; ReportLayout(); }
                _chatLost = again == null;
            }
        }
        if (gate != Gate.Run) { ChatGated(lines, DateTime.UtcNow, gate); return; }
        beforeCount?.Invoke();   // the loot list read beside it, when it is in already (PeekList)
        ProcessChat(lines, DateTime.UtcNow);
        // a rare drop in this read: the same picture read again, then counted (RareGate)
        if (_rare.Waiting > 0)
        {
            System.Drawing.Bitmap? shot; System.Drawing.Point at;
            lock (_chatShotLock) { shot = _chatShot; at = _chatShotAt; _chatShot = null; }
            using (shot) await ResolveRareAsync("chat", shot, at);
        }
    }
    bool _chatLost; DateTime _lastChatReadAt = DateTime.MinValue;
    int _accAdded, _accMatched;

    // ---- rare drops: second read and commit ----

    ChatParser? _secondParser;

    /// <summary>
    /// Reads the picture a held rare pickup came from a second time (larger, boosted, by the row's icon on the loot list)
    /// and counts each pickup as <see cref="RareGate.Decide"/> says, keeping the crop of its line as proof.
    /// </summary>
    async Task ResolveRareAsync(string source, System.Drawing.Bitmap? shot, System.Drawing.Point origin)
    {
        var held = _rare.Take(source);
        if (held.Count == 0) return;
        List<OcrLineBox>? again = null;
        if (shot != null)
        {
            try { again = await ScreenReader.ReadBoxesAsync(shot, origin, source == "list" ? 4 : 3, boost: true); }
            catch (Exception ex) { CrashLog.Write("rare second read", ex); }
        }
        foreach (var p in held)
        {
            RareGate.Second? s = null;
            if (shot != null && again != null)
                try { s = SecondRead(p, shot, origin, again); } catch (Exception ex) { CrashLog.Write("rare second read", ex); }
            CommitRare(p, s, attempted: shot != null && again != null);
        }
    }

    /// <summary>The line of the second read that is the held pickup's, what it names exactly, and its crop.</summary>
    RareGate.Second SecondRead(RareGate.Pending p, System.Drawing.Bitmap shot, System.Drawing.Point origin, List<OcrLineBox> again)
    {
        var target = p.Source == "list" && p.Event is ItemAcquired li ? _items.NameOf(li.ItemId) : p.Raw;
        var line = again.Select(l => (L: l, S: Similarity(l.Text, target))).Where(x => x.S >= 0.45).OrderByDescending(x => x.S).Select(x => x.L).FirstOrDefault();
        if (line == null) return new RareGate.Second(null, "", null);
        long? id = null;
        Accuracy.Muted = true;
        try
        {
            if (p.Source == "list")
            {
                var row = LootPopup.Rows(new[] { (line.Box.Top, line.Text) }).FirstOrDefault();
                if (row != null && !row.IsKinah && _items.IsExact(row.Name)) id = _items.IdOf(row.Name);
                else if (_settings.Ocr.LootIcons)
                {
                    // only the icon naming it (alone where the text left it open, or with the text) is a reading of its own;
                    // the text's snap over a disagreeing icon is the same text again, no second witness (2026-10-25)
                    var look = PopupIcons.Name(_items, shot, origin, line);
                    var named = LootPopup.Rows(new[] { (line.Box.Top, look.Text) }).FirstOrDefault();
                    if (look.By is "icon" or "agree" && look.Text != line.Text && named != null && _items.IsExact(named.Name)) id = _items.IdOf(named.Name);
                }
            }
            else
            {
                // parsed the way a chat line is, with no hints: only a name the line spells out counts as exact
                _secondParser ??= new ChatParser(_items);
                foreach (var ev in _secondParser.Parse(line.Text, p.At))
                    if (ev is ItemAcquired a && ev.Via.Length == 0 && Contains(line.Text, _items.NameOf(a.ItemId))) { id = a.ItemId; break; }
            }
        }
        finally { Accuracy.Muted = false; }
        var crop = RareGate.CropAround(line.Box, origin, shot.Size, withIcon: p.Source == "list");
        var bmp = crop.Width > 4 && crop.Height > 4 ? shot.Clone(crop, shot.PixelFormat) : null;
        return new RareGate.Second(id, line.Text, bmp);
    }

    /// <summary>True when <paramref name="line"/> spells <paramref name="name"/> (letters and digits only, "(Bound)" aside).</summary>
    static bool Contains(string line, string name)
    {
        static string K(string s) => Regex.Replace(Regex.Replace(s, @"\(bound\)", "", RegexOptions.IgnoreCase).ToLowerInvariant(), @"[^a-z0-9]", "");
        var n = K(name);
        return n.Length >= 3 && K(line).Contains(n);
    }

    /// <summary>How alike two texts are, 0 to 1 (letters and digits only, case aside).</summary>
    static double Similarity(string a, string b)
    {
        static string K(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^a-z0-9]", "");
        string x = K(a), y = K(b);
        if (x.Length == 0 || y.Length == 0) return 0;
        if (x.Contains(y) || y.Contains(x)) return Math.Min(x.Length, y.Length) / (double)Math.Max(x.Length, y.Length) * 0.5 + 0.5;
        var prev = new int[y.Length + 1]; var cur = new int[y.Length + 1];
        for (int j = 0; j <= y.Length; j++) prev[j] = j;
        for (int i = 1; i <= x.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= y.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return 1 - prev[y.Length] / (double)Math.Max(x.Length, y.Length);
    }

    /// <summary>One held rare pickup decided and counted, its proof kept, the audit and the health counters told.</summary>
    void CommitRare(RareGate.Pending p, RareGate.Second? s, bool attempted)
    {
        var (ev, ok, note) = RareGate.Decide(p, s, _items);
        bool unsure = p.Event.Unconfirmed;
        // loot list rows count only with a second witness (chat-confirmed only, 2026-10-23): for a rare one only the list
        // showed, the second read is that witness; unconfirmed, its proof is kept and it isn't counted
        if (p.Source == "list" && !ok && !_settings.Ocr.LootListAdds)
        {
            string? kept = null;
            if (s?.Crop is { } c0) { using (c0) kept = RareGate.SaveProof(c0, ev is ItemAcquired ka ? _items.NameOf(ka.ItemId) : "item", p.Source, p.At); }
            CrashLog.Note("rare drop only the loot list showed, and the second read didn't confirm it: not counted" + (kept != null ? $" (proof: {Path.GetFileName(kept)})" : ""));
            if (unsure) Accuracy.Add("rare_second_read");
            return;
        }
        Accuracy.Add("rare_seen"); RareCounted++;
        if (unsure && attempted) Accuracy.Add("rare_second_read");
        if (ok) { RareConfirmed++; if (unsure) Accuracy.Add("rare_confirmed"); }
        string? proof = null;
        if (s?.Crop is { } crop) { using (crop) proof = RareGate.SaveProof(crop, ev is ItemAcquired a ? _items.NameOf(a.ItemId) : "item", p.Source, p.At); }
        CrashLog.Note("rare drop: " + note + (proof != null ? $" (proof: {Path.GetFileName(proof)})" : ""));
        if (ok) CommitWith(ev, "second read"); else Commit(ev);
    }

    /// <summary>Held rare pickups with no picture to read again (a replay, a stop): counted as read.</summary>
    internal void CommitHeld()
    {
        foreach (var p in _rare.Take()) CommitRare(p, null, attempted: false);
    }

    /// <summary>One pickup counted everywhere it goes: the run, the window, the crafting part, the balance check, listeners.</summary>
    void Commit(GameEvent ev, bool inferKillPay = true)
    {
        ChatKinaSeen(ev);   // the pet crystal line after a Kina line is that kill's (TrackerSession.Enemies.cs)
        // Kinah, bound Kinah and Abyss Points come from the game's own messages while the packets count them (TrackerSession.Packets.cs)
        if (PacketsHave(ev)) return;
        ev = KillLine(ev);
        if (inferKillPay) ev = KillPaid(ev);
        // counted where it belongs, and stamped with where that was (the activity: a run, farming, a reward screen)
        Feed(ev, Count(ev));
        // a line in the seconds around a reward picture is its second witness (TrackerSession.Witness.cs)
        WitnessChat(ev);
        // crafting is fed by the crafting panel's races alone (CraftPanelDue), never by a pickup or a chat line
        if (ev is KinahChanged { Bound: false } kc) Interlocked.Add(ref _kinahPicked, kc.Delta);
        else if (ev is KinahChanged { Bound: true, Delta: > 0 } kb)
        {
            Interlocked.Add(ref _kinahBound, kb.Delta);
            // reward or payment Kina raises the counter too: it explains that rise, so it is never counted again from it
            if (KinaWitnessOn(ev.Time)) SettleKina(_kina.Offer(new KinaWitness.Candidate(kb.Delta, ev.Time, "", null), ev.Time), ev.Time);
        }
        if (ev.Via.Contains("guessed")) Accuracy.Add("guessed");
        LabelCommitted(ev);   // a count a second witness confirmed becomes a training pair (Help improve counting)
        try { Parsed?.Invoke(ev); } catch (Exception ex) { CrashLog.Write("parsed event", ex); }
    }

    // ---- layout reports (LayoutProfile) ----
    bool _lootSeen, _craftSeen;

    /// <summary>Where the chat is (and whether the loot list and the panel showed where they were looked for), for the next accuracy report.</summary>
    void ReportLayout()
    {
        try
        {
            if (GameRect is not { } g || g.Width < 200 || g.Height < 200) return;
            var chat = Region is { } r ? LayoutProfile.Fractions(r, g) : null;
            if (chat != null && !LayoutProfile.Plausible(chat)) chat = null;
            Accuracy.Layout(new LayoutReport(g.Width, g.Height, LayoutProfile.UiKey(_textScale?.TextPx, g.Height), chat, ManualRegion ? "chosen" : "found", _lootSeen, _craftSeen, Update.RemoteConfig.Current.RegionsId));
        }
        catch (Exception ex) { CrashLog.Write("layout report", ex); }
    }

    /// <summary>One read of the chat, counted: lined up with the last, parsed, checked against the loot list and applied. Also what replay feeds a recorded fight through.</summary>
    internal void ProcessChat(List<string> lines, DateTime now)
    {
        _ctxNow = now;
        ChatSeen(lines, now);   // new chat lines: the next loot list capture is recognized (ocr.list_skip_same)
        GatherTick(now);
        Seen(now);
        // the crafting window's recipe list over the chat ("Can craft" under each recipe): a queue's panel may be under it
        if (lines.Any(IsCraftWindowLine)) CraftWindowSign(now);
        // rare pickups still waiting from an earlier step that had no picture to read again (a replay): counted as read
        CommitHeld();
        try { ProcessChatCore(lines, now); }
        finally { ReleasePayouts(now); ReleaseRepeats(now); ReleaseAwaiting(now); foreach (var e in new[] { Engine, Secondary }.Concat(Views())) e?.SettleQuest(now); Score.Tick(now); }
    }

    void ProcessChatCore(List<string> lines, DateTime now)
    {
        // Kina lines waiting for the counter: judged when old enough, released as read when the counter went quiet
        if (_kina.Readings > 0) SettleKina(_kina.Tick(now), now);
        int unaligned = _tracker.Unaligned, emptyBefore = _tracker.Empty;
        // the Daeva Pass window over the chat, read as its own words ("Membershil | Grants Ac | Max Odyl"): it opened now. Its
        // title in the top band is read a moment later, and on 2026-11-11 15:13:06 that was 0.1 s after the chat settled and
        // counted the pass's Battle Enhance Scroll and Odyle Energy as pickups (Steven: "daeva pass reward counted towards my
        // gathered loot in the bag"). Marked here, the settle's lines fall inside the window's opening (RewardOpenedIn).
        if (PickupCheck.IsPassWindowRead(lines))
        {
            if (!Target.RewardOpen(now)) CrashLog.Note("the Daeva Pass window covers the chat (its own words read there): what the chat shows after it is its reward");
            Target.MarkReward(now, "Daeva Pass");
        }
        var fresh = _tracker.NewLines(lines);
        // the chat's own word on an event: "joined event" in its lobby, its NPC's lines (EventWitness). A lobby filling up
        // scrolls the chat faster than reads line up (11:33:16 today, ten "joined event" lines at once): from such a read, the
        // lines not seen in the last ten minutes
        var witnessed = _tracker.Unaligned > unaligned ? Reread.Unseen(_recent, lines, now) : fresh;
        foreach (var (src, name) in EventWitness.Read(witnessed)) Instances.Witness(src, name, now, Zone);
        // the chat's own word on an expedition's room (RoomWitness, 2026-10-25): "Left Urugugu Canyon Dungeon room." ends the
        // run there at once, "Starting in 10s." is a run beginning. A line first on screen 20 s ago or more is one read again
        foreach (var l in witnessed)
        {
            if (RoomWitness.LeftRoom(l) is { } place) { if (NewLine(l, now)) Instances.RoomLeft(place, now); }
            else if (RoomWitness.StartLine(l) && NewLine(l, now)) Instances.StartLine(now);
        }
        bool afterFade = _tracker.LastAfterFade;
        // a read that couldn't be lined up with the last one counts nothing; the log says so, so a missed line can be traced
        if (_tracker.LastFromAnchor) CrashLog.Note($"the last read was a stray line, so this one was lined up with the last full read of the chat ({fresh.Count} new)");
        if (_tracker.Unaligned > unaligned)
        {
            Accuracy.Add("unaligned");
            CrashLog.Note($"couldn't line this read up with the last one, so only a burst or the lines after the overlap can count from it ({lines.Count} lines; last: {lines[^1]})");
            // both reads in full, so a lost burst of kills can be traced line by line
            CrashLog.Note("   before: " + string.Join("  |  ", _prevRead));
            CrashLog.Note("   now:    " + string.Join("  |  ", lines));
        }
        _prevRead = lines;
        // ---- a Market buy (Steven, 2026-11-06 10:56: "I bought Wrathful from the Market and it appeared as loot in the open world") ----
        // The Market prints only the item's own "acquired" line for a buy, no "Purchase complete.", and its window covers the
        // chat: Wrathful Mind x2, two more and Fine Thick Balaur Horn x22 were first read three minutes after it closed, once
        // the crafting window after it had left the chat, and Wrathful Mind is a rare, so no kill was asked for. So with the
        // Market open now, or open at any time since the chat last lined up, what lands in this read was bought, and in the
        // next few seconds (the vote) too
        bool marketNow = MarketOpen?.Invoke(now) == true;
        // (not before the chat was first read: what is on screen then is history, and a replay's cut starts the same way)
        if (marketNow || (_chatLinedAt != DateTime.MinValue && _marketAt > _chatLinedAt))
        {
            if (now > _boughtUntil) CrashLog.Note($"the Market was open ({(marketNow ? "now" : "since the chat was last read")}): what lands with it was bought, not dropped");
            _boughtUntil = now.AddSeconds(RewardWindowSeconds);
        }
        // a read that lined up (or the first, or the same again): the chat is read up to here
        if (_tracker.Unaligned == unaligned && _tracker.Empty == emptyBefore && !_tracker.LastPanel) _chatLinedAt = now;
        // the enemy on the target bar, as last read, goes with this read's events (Kinah by enemy, a best guess)
        if (fresh.Count > 0) ScreenTargetToEngines(now);   // not while the game's data names the enemies (TrackerSession.Enemies.cs)
        // parsed as one batch: a payment line claims the Kinah lines just before it in the same read
        // a Daeva Pass, shop or reward window open in the band: what lands now is a reward, not farming
        // a reward screen open turns what lands into rewards, except inside an event or expedition: there everything is the
        // run's, and a level-up popup mid-event must not set the event's loot aside (Accursed Sword, 2026-10-22 14:35)
        bool reward = Target.RewardOpen(now) && !(ZoneLocator.KindOf(Zone) is { } rk && rk != ZoneLocator.Ignored);
        // the crafting window: its skill tabs in the band, or its own "Show acquired designs" box over the chat
        if (lines.Any(l => Update.RemoteConfig.HasAny(l, Update.RemoteConfig.Current.CraftWindowWords)))
        {
            // (a burst: 98 of these in 36 minutes on 2026-10-24; written once a minute, then counted)
            if ((now - Target.CraftAt).TotalSeconds > 5) CrashLog.NoteBurst("crafting window seen (its \"Show acquired designs only\" over the chat)");
            Target.MarkCraft(now);
        }
        foreach (var e in new[] { Engine, Secondary, CraftView }.Concat(Views())) e?.SetCraftWindow(Target.CraftAt);
        bool crafting = TargetReader.CraftOpen(Target.CraftAt, now);
        // ---- the pickup check (PickupCheck; Steven, 2026-10-23: "you need some type of quality assurance check") ----
        // the player's own inventory at work (storage, Quick Register, an exchange) or the wardrobe unlocking skins: what
        // prints with it, and in the next few seconds, moved or unlocked; it didn't drop (16:09: Enhance Stone x446)
        // The window runs from when the line first showed, never from each read that still shows it: a line stays on screen
        // for many seconds (2026-10-27 15:37: "Stored item(s) in Storage." showed from :03 to :16, each read set the window
        // again, and a Comet Cloak that dropped at :26 with its kill and its loot list row was set aside)
        // another player's message wrapped onto lines without its name is never the inventory or a box (PickupCheck.PlayerText)
        var playerText = PickupCheck.PlayerText(lines);
        foreach (var invLine in lines.Where((l, i) => !playerText[i] && (PickupCheck.IsInventoryLine(l) || PickupCheck.IsSkinUnlock(l)) && NewLine(l, now)))
        {
            var until = WindowFrom(invLine, now);
            if (until <= _inventoryUntil) continue;
            if (now > _inventoryUntil && until > now) CrashLog.Note($"the inventory at work (\"{invLine}\"): what prints with it is not a drop");
            _inventoryUntil = until;
        }
        // a box obtained in this read, out in the world: what prints with it is its contents, even the lines read before its own
        if (!InRun && _boss == null)
            // a find from any node ("Poko's Skin Bundle (Bound) acquired.") is picked up, not opened: what follows is no box's
            foreach (var boxLine in lines.Where((l, i) => !playerText[i] && PickupCheck.IsBoxLine(l) && !GatheringCatalog.IsFindLine(l) && NewLine(l, now)))
            {
                var until = WindowFrom(boxLine, now);
                if (until > _boxOpenedUntil) _boxOpenedUntil = until;
                if (until <= _boxUntil) continue;
                if (now > _boxUntil && until > now) CrashLog.Note($"a box (\"{boxLine}\"): what prints with it is its contents, not drops");
                _boxUntil = until;
            }
        // a Force's loot being handed out ("Yarie acquired Soul: Ursus (Bound) through Force distribution."): a world boss
        // died, and for a while the panel beside the character shows the boss's loot table, not the player's pickups
        // A boss's loot chest ("Pnyn Loot Chest (Bound) acquired.") shows its loot table in the same place (2026-10-22 18:39)
        if (lines.Any(l => Regex.IsMatch(l, @"distri\S*|through\s+Fo\S*ce|loot\s*chest", RegexOptions.IgnoreCase) || Update.RemoteConfig.HasAny(Regex.Replace(l, @"\s+", " "), Update.RemoteConfig.Current.DistributionWords)))
        {
            if ((now - _distributionAt).TotalSeconds > DistributionSeconds) CrashLog.Note("a Force is handing out loot or a loot chest came: rows beside the character count only when the chat says they are yours");
            _distributionAt = now;
            if (_boss != null) BossTick(now, died: true);
        }
        // a Transcendence: the dungeon at a stage ("Shattered Arkanis [Stage 1] | Transcendence", "Set to Stage 1")
        if (lines.Any(IsTranscendenceLine)) Instances.MarkTranscendence(now);
        // the stage the chat says (the room's line, or a stage's clear): the Parser's mode for a Transcendence whose code
        // doesn't say it; a clear names its place, so the run in it is a Transcendence too
        foreach (var l in fresh)
            if (StageLine(l) is { } sl)
            {
                Fights.StageSaid(sl.Stage, now.Kind == DateTimeKind.Local ? now.ToUniversalTime() : now);
                if (sl.Instance != null) Instances.MarkTranscendence(now, sl.Instance);
            }
        // "[Force Recruitment] WB Bloodfang": a world boss's name, learned for this session
        foreach (var l in lines)
            if (Regex.Match(l, @"\bWB\s+([A-Z][A-Za-z']{3,})") is { Success: true } wb && _learnedBosses.Add(wb.Groups[1].Value))
                CrashLog.Note($"world boss named in the chat: {wb.Groups[1].Value}");
        // loot lines that were read garbled while they faded in, now read cleanly at the same place: one more parse each
        var reread = _reread.Take(lines, fresh.Count, now);
        // more loot than the chat can show at once (an expedition's rewards, a box opened): the read shares no line with
        // the last one, so nothing lines up. Its loot lines unseen in the last ten minutes are new, and are counted
        if (_tracker.Unaligned > unaligned)
        {
            var burst = Reread.Burst(_lastLines, lines, _recent, now);
            if (burst.Count > 0) { CrashLog.Note($"a burst of {burst.Count} loot line(s) arrived faster than the chat could show; counted from the read anyway"); reread.AddRange(burst); }
            else
            {
                // it shares lines with the last read but no run of them lined up: what follows the last shared line is new
                var after = Reread.AfterOverlap(_lastLines, lines);
                // a line counted moments ago, read again below the overlap (the reads garbled it differently): the same line,
                // each counted line standing for one (2026-10-24 13:12:08: Refining Stone and 408 Kina came back this way)
                if (after.Count > 0)
                    lock (_countedLines)
                    {
                        var recentCounted = _countedLines.Where(x => (now - x.At).TotalSeconds <= RecountSeconds).Select(x => ChatKey(x.Line)).ToList();
                        after = after.Where(l =>
                        {
                            // a line read with glyphs the chat never prints was read while fading in: a looser likeness to a
                            // counted line is enough (bench 131029 at 13:11:48: "Acquired 2362 Kinar-••-•••" for 236 Kina)
                            bool junky = Reread.Junky(l);
                            int c = recentCounted.FindIndex(x => junky ? Reread.GarbleOf(x, ChatKey(l)) : Reread.Same(x, ChatKey(l)));
                            if (c < 0) return true;
                            recentCounted.RemoveAt(c);
                            CrashLog.Note($"{l}: below the overlap of a read that didn't line up, but counted {RecountSeconds:0} s ago or less{(junky ? " (a garble of it)" : "")}: the same line, not again");
                            return false;
                        }).ToList();
                    }
                if (after.Count > 0) { CrashLog.Note($"counted {after.Count} loot line(s) below the last line this read shares with the last one: {string.Join(" | ", after)}"); reread.AddRange(after); }
            }
        }
        // a loot line first shown by a read that couldn't be lined up, and read the same in the next reads, is a line no
        // path may count (it sits above the overlap or is that read's last line): watched until three reads agree on it
        // (2026-10-24 13:11:38: "Acquired 665 Kina." was the last line of such a read, read clean twice after, never counted)
        if (_tracker.Unaligned > unaligned)
            foreach (var l in lines)
            {
                if (l.TrimStart().StartsWith('[') || !Reread.LooksLikeLoot(l)) continue;
                var m = _parser.Meaning(l);
                if (!m.Exact || m.Key.Length == 0 || _unalignedSeen.ContainsKey(m.Key)) continue;
                if (_keySeen.TryGetValue(m.Key, out var ks0) && (now - ks0).TotalMinutes <= LedgerMinutes) continue;
                _unalignedSeen[m.Key] = (now, 0, l.Trim());
            }
        // garbled reads in a row (a reward burst fading in): once the chat settles, the clean read's loot lines count
        var settled = new List<string>();
        IReadOnlyList<string> settledRead = lines;   // the read the settled lines are taken from (for a wrapped tail under one)
        DateTime settledAt = now; bool settledAny = false, settledAchievement = false;
        if (_tracker.Unaligned > unaligned)
        {
            _garbledLast = now; _garbledNext = default;
            if (_garbledSince == null)
            {
                _garbledSince = now;
                _beforeGarbled = new HashSet<string>(_recent.Where(kv => (now - kv.Value).TotalMinutes <= 10).Select(kv => kv.Key));
                _countedGarbled.Clear();
                // what any path counted just before the garbling began is counted too: read a little differently then, the
                // settle took it for new (the noisy synthetic fights: "Acquired Spiritstone x4." counted twice)
                lock (_countedLines) _countedGarbled.AddRange(_countedLines.Where(x => (now - x.At).TotalSeconds <= 30).Select(x => x.Line));
            }
        }
        else if (_garbledSince is { } gs && lines.Count > 0 && !_tracker.LastPanel)
        {
            // garbled reads can line up with each other: the watch stays open until a clean read gives something, or time is up:
            // SettleBoundSeconds of chat read after the first clean read (2026-10-25: it stayed open up to 42 s and took new
            // lines from the vote, dated when the garbling began). Clean: no loot line still garbled (2026-10-23: "Acquire d
            // Fine OJy1e" two reads running, lined up with each other, before the clean read 5 s later)
            if (_garbledNext == default && !lines.Any(GarbledLoot)) _garbledNext = now;
            if ((now - gs).TotalSeconds > SettleSeconds || (_garbledNext != default && (_chatLinesAt - _garbledNext).TotalSeconds > SettleBoundSeconds))
            {
                _garbledSince = null;
                CrashLog.NoteBurst("the chat has read clean for a while since the reads that didn't line up: the settle closed, lines count as they come");
            }
            else
            {
                settled = Reread.Settled(_lastLines, lines, _beforeGarbled, _countedGarbled, out settledAchievement); settledAt = gs; settledRead = _lastLines;
                // only what was on screen by the last read that didn't line up: a line that came after is the vote's, and counts
                // at its own time (16:38:31: 157 Kina taken from the vote and dated 13 s back, before the zone changed)
                foreach (var l in settled.Where(SettleLate).ToList()) { settled.Remove(l); CrashLog.NoteBurst($"{l.Trim()}: first on screen after the reads lined up again, left to the vote"); }
            }
        }
        Reread.NoteFirstSeen(_firstSeen, lines, now);
        NoteSeenItems(lines);
        // every Kina amount this read shows, counted or not: a rise of the counter no line claims is named after them
        if (KinaWitnessOn(now)) foreach (var l in lines) if (_parser.Meaning(l) is { Exact: true } km && km.Key.StartsWith("k:") && long.TryParse(km.Key[2..], out var ka)) _kina.Seen(ka, l.Trim(), now);
        Reread.Remember(_recent, lines, now);
        // an empty read (the chat fading out) is not the last read: the settle needs the last read that showed lines
        // (Steven, 2026-10-23 11:07: all 21 event rewards lost when the chat faded right after the clean read)
        // ...nor is a game window over the chat (LineTracker.Panel): the burst, the overlap and the settle look at the last real read
        if (_tracker.LastPanel) CrashLog.NoteBurst("a game window over the chat (numbers, no line the chat prints): not a read of the chat, skipped");
        else if (lines.Count > 0) { _lastLines = lines; _chatLinesAt = now; }
        bool batchAchievement = false;
        // a reward-sized Soul Crystal line in the lines being counted (RewardCrystalLine): their other crystal lines are its reward
        bool batchCrystals = false;
        bool Apply(IEnumerable<GameEvent> events, string raw, string via = "chat", ChatVoter.Out? meta = null)
        {
            bool any = false;
            int kept = 0, skipped = 0;
            _lastRepeatOnly = false;
            _applied.Clear();
            foreach (var p0 in events)
            {
                // a kill's line read, before any witness holds it (a Kina line waits for the counter): what a crystal just after
                // it is judged by (KillJustBefore)
                if (p0 is KinahChanged { Bound: false, Delta: > 0 } or MobKilled or XpGained || (p0 is CurrencyGained kg && kg.Name.EndsWith("Soul Points", StringComparison.OrdinalIgnoreCase)))
                {
                    if (p0.Time > _killLineAt) _killLineAt = p0.Time;
                    PayoutKill(p0.Time);
                }
                var parsed = p0 with { Via = p0.Via.Length > 0 ? via + " · " + p0.Via : via };
                // the loot list beside the character already added this pickup (this chat line came late): it counts once
                if (_cross.Chat(parsed, now)) { any = true; continue; }
                // with the crafting window open, an item a recipe makes is a craft, never a reward or a drop
                bool made = crafting && parsed is ItemAcquired ia && RecipeBook.ForOutput(_items.NameOf(ia.ItemId)) != null;
                // inside the run, or (a run being left) landing on the Farming page, where the open world's checks apply
                bool inRun = InRunFor(parsed);
                // an achievement's reward or a box's contents is never a drop (Steven, 2026-10-23)
                var why = (parsed is ItemAcquired || parsed is PetCrystal) && !made ? (batchAchievement ? "an achievement's reward" : RewardWhy(parsed.Time, parsed is ItemAcquired bx && BoxName.IsMatch(_items.NameOf(bx.ItemId)), parsed is ItemAcquired ri ? ri.ItemId : 0, SeenFirst(raw, now), parsed is PetCrystal pcr ? pcr.Name : null, inRun)) : null;
                // ...except a gather the panel or its bar just produced (GatherAttempts)
                if (parsed is ItemAcquired gx) why = NotForGather(why, gx.ItemId, gx.Count, parsed.Time);
                // the loot list beside the character shows a row of it: a pickup off the ground, whatever the player's inventory
                // printed around it (bench 110725 at 11:08:23: Riverside Gloves set aside as the wardrobe's, 3 s after five skins
                // unlocked; the skins and the Enhance Stone x863 printed with them had no row)
                if (why != null && why.StartsWith("the inventory at work", StringComparison.Ordinal) && parsed is ItemAcquired rowed && _cross.RowWaiting(rowed, now)) { CrashLog.NoteBurst($"{_items.NameOf(rowed.ItemId)} x{rowed.Count}: {why}, but the loot list shows a row of it: a pickup"); why = null; }
                // a stack no enemy drops, out in the world (a gathering material is a gather, an event's grid is the run's)
                if (why == null && !made && parsed is ItemAcquired big && !inRun && !IsGatherMaterial(big.ItemId) && !PickupCheck.IsKillPoints(_items.NameOf(big.ItemId))) why = PickupCheck.TooMany(big.Count);
                if (why == null && parsed is PetCrystal bigc && !inRun) why = PickupCheck.TooManyCrystals(bigc.Count) ?? (batchCrystals ? "printed with a reward's Soul Crystals (a chest, a quest)" : null);
                // a kill's own crystal (one or two, a kill counted just before it) is the kill's, whatever achievement, box or
                // reward window is open: quests complete every few kills while farming and each one's window set aside the
                // crystals of the kills around it (2026-10-29 13:11 to 13:15: five Fera and Natura crystals in four minutes).
                // A quest's or reward's crystals come in big amounts ("Special Soul Crystals" x200) and stay rewards
                if (why != null && parsed is PetCrystal kc && !inRun && kc.Count <= KillCrystalMax && KillJustBefore(parsed.Time))
                {
                    CrashLog.NoteBurst($"{kc.Name} x{kc.Count}: {why} window open, but a kill came just before it: counted with the kills");
                    why = null;
                }
                // Soul Crystals from a quest or a reward are not crystals from kills: left out, so the per hour stays the kills'
                if (why != null && parsed is PetCrystal wp) { CrashLog.Note($"{wp.Name} x{wp.Count}: {why}, not counted with the kills"); any = true; continue; }
                if (why != null && parsed is ItemAcquired wa) CrashLog.Note($"{_items.NameOf(wa.ItemId)} x{wa.Count}: {why}, not a drop");
                // Kinah taken out of storage is the player's own, never income (2026-11-10 15:06: "Acquired 32,914,369 Kina." over
                // its "Retrieved item(s) from Storage.", filed as a reward's bound Kinah; a smaller sum would have counted as
                // farmed). Told by its place, the withdrawal's line right under it (PickupCheck.TakenOut), not by the inventory's
                // window: a kill's Kina 4 s after the wardrobe's skins is a kill's (bench 110725 at 58.9 s). The Kinah counter
                // is told, so its rise isn't counted from the counter instead
                if (!made && parsed is KinahChanged { Delta: > 0 } ik && (meta is { } km ? km.Read : lines) is { } kread
                    && kread.ToList().FindLastIndex(x => x.Trim() == raw.Trim()) is int kat and >= 0 && PickupCheck.TakenOut(kread, kat))
                {
                    CrashLog.Note($"{ik.Delta:N0} Kina: taken out of storage (the withdrawal's line under it), not income");
                    if (KinaWitnessOn(now)) SettleKina(_kina.Offer(new KinaWitness.Candidate(ik.Delta, now, raw.Trim(), null), now), now);
                    any = true; continue;
                }
                // in a base only Odyle is farmed: anything else there is a buy, mail or a reward, never a drop
                bool baseKina = InBaseKina(parsed);
                if (baseKina) CrashLog.Note($"{((KinahChanged)parsed).Delta:N0} Kina in a base ({Zone}): a reward, a sale or the mail, never farming");
                // a gather the panel or its bar produced while a reward window is up is still a gather (2026-11-11 16:24:17: an
                // Orichalcum Ore x2 with its race, read as the Daeva Pass window opened)
                bool gathered = reward && why == null && parsed is ItemAcquired gw && GatherVouched(gw.ItemId, parsed.Time);
                var ev = (reward && !gathered || why != null || InBaseNotOdyle(parsed) || baseKina) && !made ? _parser.AsReward(parsed) : parsed;
                // an item line set aside (bought at the Market, a reward, the inventory at work) is handled all the same: the
                // repeat guard keeps it as a copy, so the chat showing it again after a window over it is never a drop
                // (Steven, 2026-11-13 18:35: two Wrathful Ego bought, then counted as rare drops after the crafting window);
                // and a set-aside line that is such a copy itself is left out, not set aside twice
                if (parsed is ItemAcquired asideItem && ev is not ItemAcquired && !via.Contains("count read again")
                    && AsideLine(asideItem, raw, why ?? (reward ? "a reward window was open" : "set aside"), meta, lines, meta?.At ?? parsed.Time, now)) { any = true; skipped++; continue; }
                // counted as one from a line that showed no count: that one is no witness of a reward picture's count
                if (ev is ItemAcquired or RewardReceived && !via.Contains("count read again") && _parser.CountUnsure(raw)) MarkAssumed(ev);
                // an item that is a reward only because a window was open doesn't open a new one: a window would chain on
                // and take the next kill's drop (a payout's item, then a Spiritstone 10 s later, 2026-10-23)
                bool payoutWaiting = why == null && NoteReward(ev, now, reward || baseKina);
                any = true; _lastActivity = DateTime.UtcNow;
                if (payoutWaiting) continue;
                if (ev is ItemAcquired pending && !made && !inRun && _boss == null
                    && PayoutAt(pending.Time) is { } payout && !BoxName.IsMatch(_items.NameOf(pending.ItemId))
                    && !GatherJustProduced(pending.ItemId, pending.Time))
                {
                    payout.Pickups.Add(new(pending, p0, raw, meta, lines));
                    _applied.Add((p0, ItemRepeatGuard.Verdict.Wait));
                    kept++;
                    continue;
                }
                // the Kinah counter is the deciding witness for Kina while it is read (KinaWitness): the line waits for its rise
                if (ev is KinahChanged { Bound: false, Delta: > 0 } kw && KinaWitnessOn(now)) { SettleKina(_kina.Offer(new KinaWitness.Candidate(kw.Delta, now, raw.Trim(), ev), now), now); continue; }
                // a rare drop waits for the second read of this chat picture (ReadOnce, the same pass) before it counts
                // an item line the chat shows again after a scroll is no second pickup without a witness of one (ItemRepeatGuard)
                if (ev is ItemAcquired rq && !via.Contains("count read again"))
                {
                    bool nw = NeedsWitness(rq, made, crafting);
                    // a line whose count was lost ("Acquired Kukuru") may be any of the item's lines read cut (2026-10-25 11:34:31)
                    bool unsure = _parser.CountUnsure(raw);
                    var rkey = ItemLineKey(_items.NameOf(rq.ItemId), rq.Count);
                    var screen = ScreenOf(rkey, raw, meta is { } mr ? mr.Read : lines, meta?.At ?? now, unsure);
                    var place = meta is { } mp ? new ItemRepeatGuard.Place(mp.FromBottom, mp.Read.Count, mp.Above1, mp.Above2) : null;
                    var verdict = RepeatCheck(rq, ev, p0, raw, meta?.At ?? parsed.Time, place, screen, nw, unsure, now);
                    _applied.Add((p0, verdict));
                    if (verdict == ItemRepeatGuard.Verdict.Repeat) { skipped++; continue; }
                    kept++;
                    if (verdict == ItemRepeatGuard.Verdict.Count) FinishChatItem(ev, raw, nw, now);
                    continue;
                }
                kept++;
                if (ev is ItemAcquired ra && IsRare(ra.ItemId)) { _rare.Hold(new RareGate.Pending(ev, "chat", raw, now)); continue; }
                // no single-signal counting: out in the world, an item is a drop only with a kill or a gather around it
                if (ev is ItemAcquired wi && NeedsWitness(wi, made, crafting)) { lock (_awaiting) _awaiting.Add((ev, now)); continue; }
                Commit(ev);
            }
            _lastRepeatOnly = skipped > 0 && kept == 0;
            return any;
        }
        // each new line is voted on across the next reads before it counts (ChatVoter); lines come out in order
        var voted = Vote ? _voter.Push(fresh, lines, now, _parser.Meaning) : fresh;
        var voteMeta = Vote ? _voter.LastOut.ToList() : new List<ChatVoter.Out>();
        // how many loot lines land at once: three or more are a run's rewards coming in (InstanceLog.Route, Loot). A kill's own
        // payout (Kina under a thousand, Rank or Abyss Points under a thousand: three lines per kill in the Abyss Corridor) is
        // never rewards coming in (reads.log 2026-11-06 09:26 to 09:32: "its rewards came in" on every kill, ten runs of 10 s)
        _batch = voted.Count(l => Reread.LooksLikeLoot(l) && !_parser.IsKillPay(l)) + reread.Count(l => Reread.LooksLikeLoot(l) && !_parser.IsKillPay(l)) + settled.Count(l => !_parser.IsKillPay(l));
        // an achievement line among them: the items printed with it are its reward, and those in the next few seconds too
        // only an achievement line that is new: one that stays on screen is read a little differently each time
        batchAchievement = voted.Any(l => Reread.IsAchievement(l) && NewLine(l, now));
        batchCrystals = voted.Any(RewardCrystalLine);
        if (batchAchievement) { _achieveUntil = now.AddSeconds(RewardWindowSeconds); CrashLog.Note($"achievement: {voted.First(Reread.IsAchievement)}; its rewards are not drops"); }
        var thisRead = new List<string>();   // lines the vote and the read-again count in this read, for the settle below
        // ---- counts lost on a line's first read (2026-10-24 13:07: "Acquired Odyle" for x7) ----
        // a pickup counted as one from a line with no readable count: provisional until its place in the reads after it
        // shows one count twice (CountWatch), then amended to that count; never a second pickup
        foreach (var (wp, wn, wline, when) in _counts.Look(lines, fresh.Count, now, _parser.Meaning, ChatParser.HasCount))
        {
            if (wn == 0) { CountAssumed(wp.Raw); continue; }
            var wname = wp.Event switch { ItemAcquired a => _items.NameOf(a.ItemId), RewardReceived r => r.Name, _ => wp.Item };
            var twice = string.Join(" and ", when.Select(w => w.ToLocalTime().ToString("HH:mm:ss.f")));
            _repeats.Settle(wname, wn);
            if (wn == 1) { CrashLog.Note($"\"{wp.Raw}\": its count read twice in later reads as x1 ({twice})"); continue; }
            // the pickup's own time: it is the same pickup, amended, so the kill or gather that stood behind it still does
            // (a settle can come up to 15 s later, past a kill's witness window)
            GameEvent? delta = wp.Event switch { ItemAcquired a => a with { Count = wn - 1 }, RewardReceived r => r with { Count = wn - 1 }, _ => null };
            if (delta == null) continue;
            bool dany = Apply(new[] { delta }, wline, "chat · count read again");
            CrashLog.Read($"{wline}    (the count the first read of \"{wp.Raw}\" lost: x{wn}, {wn - 1} more counted)", dany);
            CrashLog.Note($"{wname}: quantity settled x{wn} (was 1 assumed), read twice at {twice}");
            Accuracy.Add("qty_recovered");
        }
        void WatchCount(string l, List<GameEvent> events)
        {
            if (!_parser.CountUnsure(l)) return;
            var ev = events.FirstOrDefault(e => e is ItemAcquired or RewardReceived);
            if (ev == null) return;
            // what the repeat guard did with it: a line it left out counted nothing, so there is nothing to watch or assume;
            // one it holds is watched, and settles or is assumed only once it counts (2026-10-25 11:34:32: "Acquired
            // Kukuru", the second Kukuru line read cut, was "1 assumed" the moment it came)
            var ap = _applied.FirstOrDefault(x => ReferenceEquals(x.Src, ev));
            var verdict = ap.Src != null ? ap.V : ItemRepeatGuard.Verdict.Count;
            if (verdict == ItemRepeatGuard.Verdict.Repeat) return;
            bool held = verdict == ItemRepeatGuard.Verdict.Wait;
            var item = CountWatch.ItemOf(_parser.Meaning(l).Key);
            int at = lines.Count - 1;
            while (at >= 0 && lines[at].Trim() != l.Trim()) at--;
            // the vote's chosen reading can come from an earlier read than this one, which shows the line read another way:
            // then its place is the lowest line of the item this read shows without a count
            if (at < 0 && item.Length > 0)
            {
                at = lines.Count - 1;
                while (at >= 0 && !(CountWatch.ItemOf(_parser.Meaning(lines[at]).Key) == item && !ChatParser.HasCount(lines[at]))) at--;
            }
            if (item.Length == 0 || at < 0)
            {
                // nowhere to look: one, now, or once the guard counts it
                if (held) _counts.Watch(l, item, ev, -1, now, held: true); else CountAssumed(l);
                return;
            }
            _counts.Watch(l, item, ev, lines.Count - 1 - at, now, held);
        }
        // a line the settle just counted shows up again as new once the reads line up: the same pickup, counted once
        // (Steven, 2026-10-23 16:22: 200 Natura Soul Crystals and 50,000 Kina counted twice)
        lock (_settledCounted)
        {
            _settledCounted.RemoveAll(x => (now - x.At).TotalSeconds > SettledDupSeconds);
            if (_settledCounted.Count > 0)
                voted = voted.Where(l =>
                {
                    // ...or the settled line with its count cut off ("Acquired Ulmus Oil (Bound)" for "... x201.", 2026-11-05 18:31:30)
                    int i = _settledCounted.FindIndex(x => Reread.Same(x.Line, l.Trim()) || Reread.CountLost(x.Line, l.Trim()));
                    if (i < 0) return true;
                    _settledCounted.RemoveAt(i);
                    CrashLog.Note($"{l}: counted already when the chat settled, not again");
                    return false;
                }).ToList();
        }
        foreach (var (l, events) in _parser.ParseBatch(voted, now))
        {
            // where the line came in (ChatVoter.LastOut), for telling a scrolled copy from a new line
            int mi = voteMeta.FindIndex(m => m.Text == l);
            ChatVoter.Out? meta = mi >= 0 ? voteMeta[mi] : null;
            if (mi >= 0) voteMeta.RemoveAt(mi);
            bool any = Apply(events, l, meta: meta);
            CrashLog.Read(l, any && !_lastRepeatOnly, afterFade);
            if (any) WatchCount(l, events);
            // while the chat is garbled, what the vote counts is remembered too, so the settle doesn't count it again
            if (any) { LastLine = l; LootLine?.Invoke(l); if (_garbledSince != null) _countedGarbled.Add(l); NoteCounted(l, now); thisRead.Add(l.Trim()); }
        }
        batchAchievement = reread.Concat(fresh).Any(l => Reread.IsAchievement(l) && NewLine(l, now));
        batchCrystals = reread.Any(RewardCrystalLine);
        // parsed one line at a time, so a wrapped "(Bound) x9." tail is joined to the line above it first (ChatParser.JoinWrappedTails)
        foreach (var (l, parts) in _parser.JoinWrappedTails(reread, lines, now))
        {
            bool any = false;
            // still garbled where it was read again, its verb broken and digits in it ("? quired 756 Kina" for 156 Kina,
            // reads.log 2026-11-06 09:30:08.0: 756 counted, then 156 from the clean read): a fading read misreads digits too,
            // so it waits for a clean read of its line, which counts as itself
            if (!Reread.VerbWhole(l) && l.Any(char.IsDigit)) { CrashLog.Read(l + "    (read again, still garbled with digits in it: not counted until a read shows it clean)", false); continue; }
            foreach (var (_, events) in _parser.ParseBatch(new List<string> { l }, now, wrap: false)) { bool a1 = Apply(events, l, "chat · recovered"); any |= a1; if (a1) WatchCount(l, events); }
            CrashLog.Read(l + "    (read again: it was garbled while fading in)", any && !_lastRepeatOnly);
            // still nothing, and loot-shaped: look at its place once more in the next read (Reread.Take); the vote can't,
            // since it never sees a line of a read that didn't line up
            if (!any && Reread.LooksLikeLoot(l) && lines.LastIndexOf(l) is int ri and >= 0) _reread.Remember(l, lines.Count - 1 - ri, now);
            // a joined line is remembered by its halves too, as the settle and the ledger see them
            if (any) foreach (var x in parts.Count > 1 ? parts.Prepend(l) : parts) { LastLine = l; if (_garbledSince != null) _countedGarbled.Add(x); NoteCounted(x, now); thisRead.Add(x.Trim()); }
            if (any) LootLine?.Invoke(l);
        }
        // dated when the garbling began, which is when they landed (an event's rewards: inside its time for rewards)
        // only an achievement line that first showed with the garbled reads: one that sat in the chat before is an old one
        if (settledAchievement) settledAchievement = _lastLines.Any(l => Reread.IsAchievement(l) && (Reread.FirstSeen(l, _firstSeen) is not DateTime f || f >= settledAt.AddSeconds(-5)));
        batchAchievement = settledAchievement;
        batchCrystals = settled.Any(RewardCrystalLine);
        if (settledAchievement) { _achieveUntil = settledAt.AddSeconds(RewardWindowSeconds); CrashLog.Note("the settled lines came with an achievement: they are its reward, not drops"); }
        // dated when the garbling began, the settled lines may predate the reward window that garbled the chat: it counts for them
        _settleSpan = settled.Count > 0 ? (settledAt, now) : null;
        try {
        foreach (var (l, parts) in _parser.JoinWrappedTails(settled, settledRead, settledAt))
        {
            // the vote or the read-again in this same read just counted it: the settle picked its lines before they ran
            int dup = thisRead.FindIndex(x => Reread.Same(x, l.Trim()));
            if (dup < 0 && parts.Count > 1) dup = thisRead.FindIndex(x => Reread.Same(x, parts[0].Trim()));
            if (dup >= 0) { thisRead.RemoveAt(dup); CrashLog.Read(l + "    (counted already in this read, not again)", false); continue; }
            bool any = false;
            foreach (var (_, events) in _parser.ParseBatch(new List<string> { l }, settledAt, wrap: false)) { bool a1 = Apply(events, l, "chat · recovered"); any |= a1; if (a1) WatchCount(l, events); }
            CrashLog.Read(l + "    (counted once the chat settled)", any && !_lastRepeatOnly);
            if (any) { LastLine = l; LootLine?.Invoke(l); settledAny = true; foreach (var x in parts.Count > 1 ? parts.Prepend(l) : parts) { lock (_settledCounted) _settledCounted.Add((x.Trim(), now)); NoteCounted(x, now); } }
            // a line first on screen after the reads lined up again was the vote's, not the settle's (the replay bank's chat_settled_late)
            if (any && SettleLate(parts[0])) SettledLate++;
        }
        } finally { _settleSpan = null; }
        if (settledAny)
        {
            CrashLog.Note($"the chat settled after {(now - settledAt).TotalSeconds:0} s of reads that didn't line up; its loot lines counted from the clean read: {string.Join(" | ", settled)}");
            _garbledSince = null;
        }
        // ---- lines first shown by a read that didn't line up: three exact reads and nothing counted it, it counts ----
        if (_unalignedSeen.Count > 0)
        {
            var present = lines.Select(l => _parser.Meaning(l)).Where(m => m.Exact).Select(m => m.Key).ToHashSet();
            foreach (var (key, v) in _unalignedSeen.ToList())
            {
                if ((now - v.First).TotalSeconds > UnalignedWatchSeconds) { _unalignedSeen.Remove(key); continue; }
                if (!present.Contains(key)) continue;
                int reads = v.Reads + 1;
                bool counted;
                // counted already as this meaning, or as this line with its count ("Acquired Fine Odyle x4." counted from the
                // burst, then "Acquired Fine Odyle" cut at the chat's edge in the reads after: 2026-11-05 14:35:15, one more Fine Odyle)
                lock (_countedLines) counted = _countedLines.Any(x => (now - x.At).TotalSeconds <= 60 && x.At >= v.First.AddSeconds(-10) && (_parser.Meaning(x.Line).Key == key || Reread.CountLost(x.Line, v.Line)));
                if (counted) { _unalignedSeen.Remove(key); continue; }
                // two reads are enough while the loot list holds a row of it waiting for its line: the row is the third
                // witness (reads.log 2026-11-06 09:30:51.8: 165 Kina's row waited and expired while its line was read twice)
                bool rowWaits = RowWaitsFor(key, now);
                if (reads < (rowWaits ? 2 : UnalignedReads)) { _unalignedSeen[key] = (v.First, reads, v.Line); continue; }
                _unalignedSeen.Remove(key);
                bool any = false;
                foreach (var (_, events) in _parser.ParseBatch(new List<string> { v.Line }, v.First, wrap: false)) any |= Apply(events, v.Line, "chat · unaligned");
                CrashLog.Read(v.Line + $"    (unaligned: first shown by a read that didn't line up, read the same {reads} times, never counted{(rowWaits ? "; the loot list's row for it waiting" : "")})", any);
                if (any) { LastLine = v.Line; LootLine?.Invoke(v.Line); NoteCounted(v.Line, now); }
            }
        }
        // ---- a loot line read exactly that no path took, while the loot list waits on a row of it: two witnesses ----
        // Killing fast, the chat fades in garbled and scrolls on quickly (2026-10-27 17:07:57: "Raw Leather acquired." read
        // whole once, right after a read that showed it as "acquired." and couldn't be lined up, so no path took it as new:
        // the unaligned watch follows only lines the garbled read had whole, and the ledger wants two exact reads in a row.
        // It scrolled away, and the loot list's Raw Leather x1 row, waiting for a chat line, was lost). The chat's exact line
        // and the list's row are two pictures of one pickup: it counts once, through the chat, which pairs it with the row.
        // A line counts only while the read shows more lines of its item than any path took in the last half minute
        {
            var shownNow = new Dictionary<string, int>();
            foreach (var l in lines)
            {
                if (PickupCheck.PlayerChat(l) || !Reread.LooksLikeLoot(l)) continue;
                var m = _parser.Meaning(l);
                if (!m.Exact || m.Key.Length == 0) continue;
                shownNow[m.Key] = shownNow.GetValueOrDefault(m.Key) + 1;
                int taken;
                lock (_countedLines) taken = _countedLines.Count(x => (now - x.At).TotalSeconds <= TwoWitnessSeconds && _parser.Meaning(x.Line).Key == m.Key);
                if (taken >= shownNow[m.Key]) continue;
                var batches = _parser.ParseBatch(new List<string> { l }, now, wrap: false).ToList();
                // a gathering material has its own second witness, the gathering bar's race, and while gathering the chat is
                // only a cross-check that adds nothing (LootCrossCheck.Chat): never this path (the bank's Kukuru and Odyle cases).
                // A Kina line with its row waiting the same way (reads.log 2026-11-06 09:30:51.8: 165 Kina, and three kills'
                // Kina at 09:29:56, each in a read that couldn't be lined up, their rows waiting unmatched)
                var parsedHere = batches.SelectMany(b => b.Events).ToList();
                // ...only a Kina line this read is the first to show: one on screen since before the row came is history (the
                // bank's kinah-counter-lag: "Acquired 52 Kina." on screen at the start, its row still up, counted)
                bool firstShownNow = _firstSeen.TryGetValue(ChatKey(l), out var fsn) && fsn.First >= now.AddSeconds(-0.5);
                if (!parsedHere.OfType<ItemAcquired>().Any(a => !IsGatherMaterial(a.ItemId) && _cross.RowWaiting(a, now))
                    && !(firstShownNow && parsedHere.OfType<KinahChanged>().Any(k => !k.Bound && _cross.RowWaiting(k, now)))) continue;
                // its vote is still open: it counts when the vote is over, not here as well (bench 110725 at 11:08:23: "Riverside
                // Gloves acquired." taken here with the list's row, then once more by its vote a read later)
                if (Vote && _voter.Holds(m.Key, _parser.Meaning)) { CrashLog.Note($"{l}: read whole, the loot list's row waiting, but its vote is still open: it counts there"); continue; }
                bool any = false;
                foreach (var (_, events) in batches) any |= Apply(events, l, "chat · with the loot list's row");
                CrashLog.Read(l + "    (read whole but taken by no path; the loot list's row for it is the second witness)", any);
                if (any) { LastLine = l; LootLine?.Invoke(l); NoteCounted(l, now); }
            }
        }
        // ---- the loot ledger: a loot line no read in ten minutes showed, that nothing counted, is new wherever it sits ----
        // Lining reads up finds new lines at the bottom. A line one read lost and the next showed sits between lines
        // already seen, and was never counted (the synthetic fights; 497 Kina at 16:16 on 2026-10-23). Read exactly, in
        // two reads in a row, in a read that lined up, and at most two at once (more is history scrolled back into view).
        {
            // what any path took in the last few seconds, by meaning and by text: a garbled copy still waiting for its vote
            // is the same line as the clean one the ledger sees (the noisy synthetic fights counted those twice)
            foreach (var l in fresh.Concat(reread).Concat(settled)) _recentHandled.Add((l.Trim(), _parser.Meaning(l).Key, now));
            _recentHandled.RemoveAll(x => (now - x.At).TotalSeconds > HandledSeconds);
            var handled = new HashSet<string>(_recentHandled.Select(x => x.Key).Where(k => k.Length > 0));
            bool Handled(string line) => _recentHandled.Any(x => Reread.Same(x.Line, line.Trim()));
            var keyed = lines.Select(l => (Line: l, M: _parser.Meaning(l))).Where(x => x.M.Key.Length > 0).ToList();
            if (!_ledgerPrimed) { foreach (var x in keyed) _keySeen[x.M.Key] = now; _ledgerPrimed = true; }
            var unseen = keyed.Where(x => !handled.Contains(x.M.Key) && !(_keySeen.TryGetValue(x.M.Key, out var ks) && (now - ks).TotalMinutes <= LedgerMinutes)).ToList();
            bool aligned = _tracker.Unaligned == unaligned;
            if (aligned && unseen.Count is > 0 and <= 2 && Update.RemoteConfig.Current.Ledger)
                foreach (var (l, m) in unseen.GroupBy(x => x.M.Key).Select(g => g.First()))
                {
                    if (!m.Exact || Handled(l)) continue;
                    int c = _keyCandidate.GetValueOrDefault(m.Key) + 1;
                    if (c < 2) { _keyCandidate[m.Key] = c; continue; }
                    _keyCandidate.Remove(m.Key);
                    bool any = false;
                    foreach (var (_, events) in _parser.ParseBatch(new List<string> { l }, now, wrap: false)) any |= Apply(events, l, "chat · ledger");
                    CrashLog.Read(l + "    (between lines already seen: no read had shown it)", any);
                    if (any) { LastLine = l; LootLine?.Invoke(l); }
                    _keySeen[m.Key] = now;
                }
            var present = keyed.Select(x => x.M.Key).ToHashSet();
            foreach (var k in _keyCandidate.Keys.Where(k => !present.Contains(k)).ToList()) _keyCandidate.Remove(k);
            foreach (var k in present) if (!_keyCandidate.ContainsKey(k)) _keySeen[k] = now;
            foreach (var k in _keySeen.Where(kv => (now - kv.Value).TotalMinutes > LedgerMinutes).Select(kv => kv.Key).ToList()) _keySeen.Remove(k);
        }
        _batch = 1;
        UpdateDoing(now);
        LastError = "";
    }

    // ---- what the player is doing (Activity) ----
    /// <summary>What the player is doing now, as one state; every change is in reads.log. See <see cref="Activity"/>.</summary>
    public ActivityTracker Doing { get; } = new();
    /// <summary>True while the Market's listings are being read (set by the watcher, which runs the Market reader).</summary>
    public Func<DateTime, bool>? MarketOpen { get; set; }
    /// <summary>When the Market's purchase dialog was last read over the loot list (wall clock): the watcher keeps a picture when the Market's table was never found.</summary>
    public DateTime MarketDialogAt { get; private set; } = DateTime.MinValue;
    // the last farming sign in the open world (a kill, a drop, a gather, an enemy on the bar or around the character)
    DateTime _farmAt = DateTime.MinValue;
    /// <summary>Farming stops being the activity this long after its last sign.</summary>
    public const double FarmingIdleSeconds = 120;
    // how many loot lines are landing at once (set per read): three or more are a run's rewards
    int _batch = 1;
    // the last read of the game, for telling a pause from reading (InstanceLog.Away)
    DateTime _seenAt = DateTime.MinValue;

    /// <summary>A read happened at <paramref name="now"/>: a long gap since the last one closes an event that can't still be on.</summary>
    void Seen(DateTime now)
    {
        if (_seenAt != DateTime.MinValue && Instances.Away(_seenAt, now))
        {
            // the zone read before the pause isn't known to hold: Unknown zone until the minimap is read again
            if (ZoneLocator.KindOf(Zone) is { } k && k != ZoneLocator.Ignored) { Engine.SetZone(SessionEngine.UnknownZone); Secondary?.SetZone(SessionEngine.UnknownZone); _zoneAt = DateTime.MinValue; }
        }
        if (now > _seenAt) _seenAt = now;
    }

    // ---- crafting, from a finished craft (0.10.87) ----
    // Steven, 2026-11-14: "crafting session shouldn't open on tracker until a craft is complete. Farming should always switch
    // back on gather or kill". Until then the crafting window alone made the activity Crafting, so browsing recipes flipped
    // the window to Crafting (2026-11-13 18:35:55, a minute of it with nothing crafted), and Crafting held while he gathered
    // (18:24:53 to 18:25:57, eight gathers under it).

    /// <summary>When the last craft finished (the panel's race, or the craft counted from the game), by its own time.</summary>
    DateTime _craftDoneAt = DateTime.MinValue;
    /// <summary>When the crafting window or panel came up this time (gaps under <see cref="CraftGapSeconds"/> are one stretch), and when it was last up.</summary>
    DateTime _craftUpSince = DateTime.MinValue, _craftUpAt = DateTime.MinValue;
    /// <summary>The crafting window or panel gone this long ends a stretch: the next opening needs a finished craft again.</summary>
    const double CraftGapSeconds = 30;
    /// <summary>A craft finished just before the panel was seen (the race read as the panel came into view) is still this stretch's.</summary>
    const double CraftEarlySeconds = 10;

    /// <summary>A craft finished at <paramref name="at"/>: what lets the activity be Crafting.</summary>
    void CraftDone(DateTime at) { if (at > _craftDoneAt) _craftDoneAt = at; }

    /// <summary>
    /// Crafting: the crafting window or panel is up, a craft finished since it came up, and no kill or gather came after
    /// that craft. Opening the window, browsing recipes or a queue still waiting never makes it Crafting; a kill or a
    /// gather ends it at once (the next count's UpdateDoing).
    /// </summary>
    bool CraftingNow(DateTime now)
    {
        bool up = CraftView.CraftPanelActive(now) || (TargetReader.CraftOpen(Target.CraftAt, now) && now >= Target.CraftAt);
        if (up)
        {
            if ((now - _craftUpAt).TotalSeconds > CraftGapSeconds) _craftUpSince = now;
            if (now > _craftUpAt) _craftUpAt = now;
        }
        if (!up || _craftDoneAt == DateTime.MinValue || _craftDoneAt < _craftUpSince.AddSeconds(-CraftEarlySeconds)) return false;
        var farmed = _lastKillAt > _lastGatherAt ? _lastKillAt : _lastGatherAt;
        return farmed <= _craftDoneAt;
    }

    /// <summary>Works out the activity from every signal (InstanceLog, the boss, crafting, the Market, reward screens, farming signs, the zone) and logs a change.</summary>
    internal void UpdateDoing(DateTime now)
    {
        Activity next;
        string why;
        var zone = Zone;
        // a left run whose time for rewards is over closes here, every pass, not only when the next pickup or zone change
        // comes (2026-10-30: 31 idle minutes as "rewards landing" after Defend Shugo Merchants)
        Instances.RewardsOver(now);
        // the Market open: what the chat shows next was bought (MarketSeen), whatever activity wins below
        if (MarketOpen?.Invoke(now) == true) MarketSeen(now, "its listings");
        if (_boss != null) { next = new Activity(ActivityKind.WorldBoss, _boss); why = _bossDeadAt == DateTime.MinValue ? "on the target bar" : "its loot window"; }
        else if (Instances.Current is { } run && run.Kind != InstanceLog.WorldBoss && !(run.Leaving && Target.RewardOpen(now) && Target.RewardTitle.Length > 0))
        {
            var kind = run.Kind switch { "Event" => ActivityKind.Event, "Arena" => ActivityKind.Arena, "Legion" => ActivityKind.Legion, _ => ActivityKind.Expedition };
            next = new Activity(kind, run.Zone, run.Event, run.Family, Leaving: run.Leaving);
            why = run.Leaving ? $"the minimap names {zone}" : "the run";
        }
        else if (CraftingNow(now)) { next = new Activity(ActivityKind.Crafting); why = "a craft finished"; }
        else if (MarketOpen?.Invoke(now) == true) { next = new Activity(ActivityKind.Market); why = "the Market's listings"; }
        else if (Target.RewardOpen(now) && Target.RewardTitle.Length > 0) { next = new Activity(ActivityKind.RewardScreen, Target.RewardTitle); why = "its title at the top"; }
        else if (zone == null) { next = new Activity(ActivityKind.NotRead); why = "no zone read"; }
        else if (((now - _farmAt).TotalSeconds <= FarmingIdleSeconds || (Target.Name != null && (now - Target.NameAt).TotalSeconds is >= 0 and <= 15)) && !ZoneLocator.IsBase(zone)) { next = new Activity(ActivityKind.Farming, zone); why = "kills and drops"; }
        else if (ZoneLocator.IsBase(zone)) { next = new Activity(ActivityKind.Town, zone); why = "a base"; }
        else { next = new Activity(ActivityKind.Idle, zone == SessionEngine.UnknownZone ? "" : zone); why = $"nothing farmed for {FarmingIdleSeconds / 60:0} min"; }
        if (Instances.Pending is { } p && next.Kind is not ActivityKind.Event) why += $"; the chat says {p} is starting";
        Doing.Set(next, now, why);
    }

    /// <summary>The event header under the minimap (EventHeader), read or replayed: a witness for the run.</summary>
    internal void EventHeaderSeen(string name, DateTime t)
    {
        if (!string.Equals(name, _headerSaid, StringComparison.OrdinalIgnoreCase)) { CrashLog.Note($"event header: {name}"); ReadTrace.Signal(t, "header", name); Report.Lines("header", new[] { name }, t); _headerSaid = name; }
        Instances.Witness("header", name, t, Zone);
    }
    string? _headerSaid;
    DateTime _headerAt = DateTime.MinValue;

    // the event the game's own messages said the player is in (a part of it opened, not closed yet), on this connection
    bool _eventHeard;
    int _eventHeardConn = -1;

    /// <summary>
    /// True while the game's own messages told the event the player is in on this connection (its part opened and hasn't
    /// closed): the run starts, is named and ends from them (InstanceLog.GameSaid), so the header under the minimap isn't
    /// read. A new connection, the part closing, or the game reader stopping reads it again.
    /// </summary>
    internal bool HeaderFromGame => _eventHeard && GameReaderLive(p => p.Connection == _eventHeardConn);

    /// <summary>One of the game's event messages: whether it says the player is in a listed event now (HeaderFromGame).</summary>
    void EventHeard(KinahLedger.Packets.AreaEvent area, KinahLedger.Packets.PacketReader p)
    {
        var name = area.Label.Length > 0 ? ZoneLocator.MatchEvent(area.Label) ?? area.Label : "";
        var fam = name.Length > 0 ? ZoneLocator.FamilyOf(name) : "";
        // named as closely as the header would: the event itself, not only its family (the header names a Festival's game)
        if (area.What is KinahLedger.Packets.AreaEvent.Kind.Phase or KinahLedger.Packets.AreaEvent.Kind.Over && name.Length > 0 && ZoneLocator.KindOf(name) == "Event"
            && (fam.Length == 0 || !string.Equals(fam, name, StringComparison.OrdinalIgnoreCase)))
        { _eventHeard = true; _eventHeardConn = p.Connection; }
        // a part getting ready that closes as the event begins is no leaving (InstanceLog.GameSaid)
        else if (area.What == KinahLedger.Packets.AreaEvent.Kind.Closed && (area.ServerMoved || area.Phase != KinahLedger.Packets.AreaEvent.Stage.Preparing)) _eventHeard = false;
    }

    /// <summary>
    /// The event header, every 3 s while an event is open or the chat says one is starting, and every 5 s while the zone
    /// is unknown; never while a reward screen is open (the Festival Shop lists the games) and never otherwise in the open
    /// world (its quest list can show a game's countdown in the same place).
    /// </summary>
    async Task HeaderDue()
    {
        var now = DateTime.UtcNow;
        if (GameRect is not { } g || Target.RewardOpen(now) || HeaderFromGame) return;
        bool inEvent = Instances.Current is { Kind: "Event", Leaving: false };
        bool due = inEvent || Instances.Pending != null ? (now - _headerAt).TotalSeconds >= 3 : Zone == SessionEngine.UnknownZone && (now - _headerAt).TotalSeconds >= 5;
        if (!due) return;
        _headerAt = now;
        try
        {
            var region = EventHeader.Region(g);
            if (Cover(region) is { } cover && !cover.StartsWith("Kinah Ledger")) return;
            using var bmp = ScreenReader.Capture(region);
            var (name, _) = await EventHeader.ReadAsync(bmp, region.Location);
            if (name != null) EventHeaderSeen(name, now);
        }
        catch (System.ComponentModel.Win32Exception) { throw; }
        catch (Exception ex) { CrashLog.Write("event header", ex); }
    }

    readonly Dictionary<string, DateTime> _keySeen = new();
    readonly Dictionary<string, int> _keyCandidate = new();
    readonly List<(string Line, string Key, DateTime At)> _recentHandled = new();
    const double HandledSeconds = 8;
    bool _ledgerPrimed;
    const double LedgerMinutes = 10;
    // loot lines first shown by a read that couldn't be lined up: by meaning, when, in how many reads since, the line
    readonly Dictionary<string, (DateTime First, int Reads, string Line)> _unalignedSeen = new();
    /// <summary>Reads that must show such a line the same way before it counts, and how long it is watched.</summary>
    public const int UnalignedReads = 3;

    /// <summary>Whether the loot list holds a row waiting for a line that means this (a ChatParser.Meaning key: "k:165", "i:abyss pointsx183").</summary>
    bool RowWaitsFor(string key, DateTime now)
    {
        if (key.StartsWith("k:")) return long.TryParse(key[2..], out var amt) && _cross.RowWaiting(new KinahChanged(now, amt, false), now);
        var item = CountWatch.ItemOf(key); int n = CountWatch.CountOf(key);
        return item.Length > 2 && n > 0 && _cross.RowWaiting(new ItemAcquired(now, _items.IdOf(item[2..]), n, false), now);
    }
    /// <summary>A chat line and a waiting loot list row count as two witnesses while no more lines of the item than the read shows were taken in this long (a line stays on screen about this long when kills are fast).</summary>
    public const double TwoWitnessSeconds = 30;
    public const double UnalignedWatchSeconds = 20;

    DateTime _targetAt = DateTime.MinValue;
    /// <summary>Lines the settle counted, for the next reads not to count them again (each once).</summary>
    readonly List<(string Line, DateTime At)> _settledCounted = new();
    const double SettledDupSeconds = 15;
    readonly ChatVoter _voter = new();
    internal bool Vote = true;   // off only for replay --novote, to measure what voting changes
    public ChatVoter Voter => _voter;

    /// <summary>
    /// What covers part of the game, or null. While the game is read from its own frames (WindowCapture), a window over it
    /// hides nothing, so reading goes on (0.8.1); otherwise the old check: another window over the area pauses its read.
    /// </summary>
    string? Cover(Rectangle r) => WindowCapture.Active ? null : GameWindow.Covered(r, _settings.ProcessHints);

    // ---- the enemies fighting the player, from their nameplates ----
    // In the open world, once a second while fighting (every 3 s otherwise), the game's picture is searched for the red
    // health bars around the character and the names above them (Nameplates). The counts tell which enemy's bar just went
    // when its loot lands; see SessionEngine.SetEngaged. Inside events and expeditions loot is the run's, so it's skipped.
    DateTime _platesAt = DateTime.MinValue;
    public IReadOnlyList<string> Engaged { get; private set; } = Array.Empty<string>();
    async Task PlatesDue()
    {
        try
        {
            var now = DateTime.UtcNow;
            if (GameRect is not { } g || ZoneLocator.KindOf(Zone) != null) return;
            double every = (now - _lastActivity).TotalSeconds <= 60 ? 1 : 3;
            if ((now - _platesAt).TotalSeconds < every) return;
            _platesAt = now;
            if (Cover(g) is { } cover && !cover.StartsWith("Kinah Ledger")) return;
            using var frame = ScreenReader.Capture(g);
            var plates = await Nameplates.ReadAsync(frame);
            // one plate read as two bars a little apart is one enemy
            var kept = new List<Nameplates.Plate>();
            foreach (var p in plates)
                if (!kept.Any(k => k.Enemy == p.Enemy && Math.Abs(k.Bar.Y - p.Bar.Y) < frame.Height * 0.02 && Math.Abs(k.Bar.X - p.Bar.X) < frame.Height * 0.06)) kept.Add(p);
            var names = kept.Select(p => p.Enemy).ToList();
            if (!names.SequenceEqual(Engaged)) CrashLog.Note("fighting: " + (names.Count == 0 ? "nobody" : string.Join(", ", names)));
            Engaged = names;
            if (names.Count > 0) _farmAt = now;
            foreach (var e in new[] { Engine, Secondary }.Concat(Views())) e?.SetEngaged(names, now);
        }
        catch (Exception ex) { CrashLog.Write("nameplates", ex); }
    }

    // ---- the reward table at the end of an expedition or event ----
    // "Obtained Items / Reward collected." lists every reward as an icon with a count; the chat shows only the last few
    // lines of it (2026-10-22, Urugugu Canyon). Inside an expedition or event, once a second, the top of the screen is
    // checked for "Reward collected."; when it is there the grid is read once (RewardGrid, the other session's reader).
    // A slot the chat already counted (same item, same count, last 20 s) is skipped; a slot named as exactly one item is
    // added to the run alone; a slot that names only a family of items, or nothing, is written to reads.log, never guessed.
    DateTime _gridAt = DateTime.MinValue, _gridSeenAt = DateTime.MinValue, _asideNoteAt = DateTime.MinValue; bool _gridDone;
    public const double GridSureDistance = 70;
    /// <summary>
    /// A match past <see cref="GridSureDistance"/> still names its slot when it leads clearly: within this, and every other
    /// icon at least <see cref="GridClearLead"/> times as far (measured over Steven's 87 tables, 2026-11-16: gold and blue
    /// gear 70 to 80 with the next icon 1.3 to 1.8 times as far, Corrupted Judicator, Black Claw Earrings, Fera Necklace;
    /// the wrong ones the reader ever had were 82 and over, and the slots it can't tell lead by a few points).
    /// </summary>
    public const double GridClearDistance = 80, GridClearLead = 1.3;

    /// <summary>The slot's closest icon is named: close (<see cref="GridSureDistance"/>), or leading clearly (<see cref="GridClearDistance"/>, <see cref="GridClearLead"/>).</summary>
    internal static bool CloseEnough(RewardGrid.Slot sl, string key, double d) =>
        d <= GridSureDistance || (d <= GridClearDistance && sl.Icons.Count > 0 && sl.Icons[0].Key == key && (sl.Icons.Count < 2 || sl.Icons[1].Distance >= d * GridClearLead));
    static string Unbound(string name) => System.Text.RegularExpressions.Regex.Replace(name, @"\s*\(bound\)\s*$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
    Dictionary<string, List<ItemInfo>>? _byIcon;
    // Assumed: counted as one from a line with no count; Settle: the rest of such a count, read again (TableWitness.AddLine)
    // Bound: the chat line said "(Bound)": the table's slot can't (the icon is the same), so the chat decides (Steven, 2026-11-04:
    // bound materials and gear show, and never count as Kinah; an Exploration's refining stones and materials are bound since Nov 4)
    readonly List<(DateTime At, string Name, int Count, bool Assumed, bool Settle, bool Bound)> _runPickups = new();
    // the chat's "(Bound)" item lines of the last minute, whatever route they took (a reward line is never filed as a pickup):
    // the reward table's witness that a slot's item came bound
    readonly List<(DateTime At, string Name)> _boundLines = new();
    // the reward table's Kina, for the chat line that may print the same amount after it
    readonly List<(DateTime At, long Amount)> _gridKina = new();

    bool _gridSkipNoted;

    async Task RewardGridDue()
    {
        try
        {
            var now = DateTime.UtcNow;
            if (GameRect is not { } g || ZoneLocator.KindOf(Zone) is not ("Expedition" or "Event")) { _gridDone = false; FlushEventCards(now, "the event was left"); return; }
            if ((now - _gridAt).TotalSeconds < 1) return;
            // an event run whose rewards came in the game's own item data: its reward cards are not read (the run takes the
            // game's rewards in place of the picture's slots, InstanceLog.UseGameLocked), nor the band over them
            if (ZoneLocator.KindOf(Zone) == "Event" && Instances.EventPaidByGame && GameReaderLive(p => p.ReadsItemsAt(now)))
            {
                if (!_gridSkipNoted) { _gridSkipNoted = true; CrashLog.Note("event reward screen: not read (the run's rewards came in the game's own item data)"); }
                return;
            }
            _gridSkipNoted = false;
            _gridAt = now;
            if (Cover(g) is { } cover && !cover.StartsWith("Kinah Ledger")) return;
            using var frame = ScreenReader.Capture(g);
            var band = new Rectangle(frame.Width / 4, 0, frame.Width / 2, frame.Height / 3);
            using var bandBmp = frame.Clone(band, frame.PixelFormat);
            var lines = await ScreenReader.ReadBoxesAsync(bandBmp, band.Location, 1);
            var rc = CollectedLine(lines, frame.Width);
            if (rc == null && lines.FirstOrDefault(l => IsRewardCollected(l.Text)) is { } aside && (now - _asideNoteAt).TotalSeconds > 30)
            { _asideNoteAt = now; CrashLog.Note($"reward table: \"{aside.Text}\" is off to one side ({(aside.Box.X + aside.Box.Width / 2.0) / frame.Width:0.00} of the width), a tooltip or another window, not the table's line"); }
            // an event's reward screen (Shugo Festival "Jump Jump": "Rewards have been sent to your cube.", "Can select 0 time(s)",
            // five cards, the received ones bright with a card icon): its rewards are the run's and come from this picture,
            // never the chat (Steven, 2026-10-23). The picture is kept (a few, a second or two apart), and once the cards are
            // face up ("sent to your cube") they are read (EventCards); a layout the reader doesn't know leaves the run's
            // rewards not read, as before
            // the cards' own frames count too: a banner over the title (the Daeva Pass's, 2026-10-24) must not hide the screen
            bool titled = rc == null && lines.Any(l => IsEventRewardTitle(l.Text));
            bool framed = false;
            if (rc == null && !titled && ZoneLocator.KindOf(Zone) == "Event" && (now - _cardsProbeAt).TotalSeconds >= 2)
            {
                // a quick look every 2 s, every read while they show
                framed = EventCards.LooksLikeCards(frame) && EventCards.Locate(frame, out _) != null;
                _cardsProbeAt = framed ? DateTime.MinValue : now;
            }
            if (titled || framed)
            {
                if (!_eventScreenUp) { _eventScreenUp = true; _eventShots = 0; CrashLog.Note("event reward screen up: its cards are the run's rewards"); }
                _eventScreenAt = now;
                Instances.EventRewardScreen(now);
                RewardScreenSeen(now);
                if (_eventShots < 6 && (now - _eventShotAt).TotalSeconds >= 1.5) { _eventShotAt = now; _eventShots++; SaveShot(frame, "event-rewards"); }
                if (framed && !_cardsByFrames) { _cardsByFrames = true; CrashLog.Note("event cards: found by their frames (the screen's title wasn't read)"); }
                // read once turned face up: "sent to your cube", or, found by the frames alone, slots on every received card
                if (framed || lines.Any(l => IsEventCardsUp(l.Text))) await EventCardsRead(frame, now);
                return;
            }
            _eventScreenUp = false;
            FlushEventCards(now, "the screen closed");
            if (rc == null) { if ((now - _gridSeenAt).TotalSeconds > 5) _gridDone = false; return; }
            // "Reward collected." heads the Daeva Pass level reward too (2026-11-04 11:25:00, two Odyle Energy slots inside
            // Ferocious Horn Den: read as the run's table, the run closed, a phantom run opened, the Odyle filed as its loot).
            // The band's title says whose screen it is, and it is read now, not at the target reader's once-a-second pace:
            // at 11:33:33 the grid was counted 0.2 s before the title landed
            // refused, nothing is marked done: the run's own table can follow the pass's screen within seconds (the pass
            // levels up on the run's XP), and it is read the pass after that title is gone
            if (!_gridDone && await ScreenOverTable(g, now)) return;
            _gridSeenAt = now;
            RewardScreenSeen(now);
            if (_gridDone) return;
            _gridDone = true;
            int top = rc.Box.Bottom + (int)(frame.Height * 0.016);
            var reads = new List<List<RewardGrid.Slot>> { await RewardGrid.ReadAsync(frame, top) };
            // the picture the run is counted from, kept (Steven, 2026-10-23: no frame of the Urugugu table existed to check)
            SaveShot(frame, "reward-table");
            // The table fades and slides in after "Reward collected." shows: read it again every 300 ms, up to 3 s, until two
            // reads in a row agree with every slot surely matched (2026-10-23 Urugugu: one early read, 5 slots 80 to 112, no
            // counts; the 10-22 table read right, 23 to 60). The last read is kept as a picture too.
            var started = DateTime.UtcNow;
            System.Drawing.Bitmap? lastRead = null; bool lastSaved = false;
            try
            {
                while (!RewardGrid.Settled(reads, GridSureDistance) && (DateTime.UtcNow - started).TotalSeconds < 3)
                {
                    await Task.Delay(300);
                    try
                    {
                        using var again = ScreenReader.Capture(g);
                        // the table slides in: its header is found again in each frame, never taken from the first (2026-10-23 20:53,
                        // Vakron: every read after the first was off the slots, every grade Common, the 600.0K coin not named)
                        // no header: the table has closed (2026-10-23 21:11 Vakron, about a second after it opened). What was read
                        // stands; the world where the table was is never read as slots, and no settle is waited for
                        if (await TableTop(again) is not int t2) { CrashLog.Note("reward table: closed before it settled; counted from the cleanest read"); break; }
                        top = t2;
                        reads.Add(await RewardGrid.ReadAsync(again, top));
                        lastSaved = false;
                        if (RewardGrid.Settled(reads, GridSureDistance) || (DateTime.UtcNow - started).TotalSeconds >= 3) { SaveShot(again, "reward-table-settled"); lastSaved = true; }
                        lastRead?.Dispose(); lastRead = (System.Drawing.Bitmap)again.Clone();
                    }
                    catch (Exception ex) { CrashLog.Write("reward table again", ex); break; }
                }
                // closed before it settled (all nine tables of 2026-10-25): the last frame read is kept beside the first, so
                // every frame the slots were voted from can be looked at and read again (the bank, replay-bank)
                if (lastRead != null && !lastSaved) SaveShot(lastRead, "reward-table-settled");
            }
            finally { lastRead?.Dispose(); }
            var slots = RewardGrid.Vote(reads, GridSureDistance);
            // a slot the vote left not read, read surely and alike in other frames of this table, whatever slot count they
            // saw (the grid fills row by row from the same top, so a place is the same place in every read): filled from
            // them; a slot the vote read is never changed
            slots = RewardGrid.FillUnread(slots, reads, GridSureDistance, out var filledFrom);
            foreach (var f in filledFrom) CrashLog.Note($"reward table: {f}");
            CrashLog.Note($"reward table: {reads.Count} reads in {(DateTime.UtcNow - started).TotalSeconds:0.0} s ({string.Join(", ", reads.Select(r => r.Count))} slots, {(RewardGrid.Settled(reads, GridSureDistance) ? "settled" : "never settled")}), voted slot by slot: " +
                string.Join(" | ", slots.Select(s => $"{s.Grade} x{s.CountText} {(s.Icons.Count > 0 ? s.Icons[0].Key + " " + s.Icons[0].Distance.ToString("0") : "no icon")}")));
            ApplyGrid(slots, now);
        }
        catch (Exception ex) { CrashLog.Write("reward table", ex); }
    }

    DateTime _overTableNoteAt = DateTime.MinValue;

    /// <summary>
    /// The top band read now (past the target reader's once-a-second pace; the same pixels cost nothing), and whether a
    /// screen that isn't the run's (<see cref="NotTheRunsScreen"/>: the Daeva Pass's level reward, an achievement's, a shop)
    /// is up over a "Reward collected." table. True: its slots are that screen's rewards, and the run is left as it was.
    /// </summary>
    async Task<bool> ScreenOverTable(Rectangle g, DateTime now)
    {
        try
        {
            var cover = Cover(TargetReader.Strip(g));
            if (cover == null || cover.StartsWith("Kinah Ledger")) await Target.TickAsync(g);
        }
        catch (Exception ex) { CrashLog.Write("target bar", ex); }
        if (!OtherRewardScreenUp(DateTime.UtcNow)) return false;
        if ((now - _overTableNoteAt).TotalSeconds > 10) { _overTableNoteAt = now; CrashLog.Note($"reward table under the {Target.RewardTitle} screen: its rewards, not the run's; nothing read from it"); }
        return true;
    }

    /// <summary>The reward table's slots into the run: each named item once, skipping what the chat already counted.</summary>
    /// <summary>Where a frame's reward table starts: just under its "Reward collected." line, or null when the line isn't there.</summary>
    static async Task<int?> TableTop(System.Drawing.Bitmap frame)
    {
        var band = new System.Drawing.Rectangle(frame.Width / 4, 0, frame.Width / 2, frame.Height / 3);
        using var bandBmp = frame.Clone(band, frame.PixelFormat);
        var lines = await ScreenReader.ReadBoxesAsync(bandBmp, band.Location, 1);
        var rc = CollectedLine(lines, frame.Width);
        return rc == null ? null : rc.Box.Bottom + (int)(frame.Height * 0.016);
    }

    /// <summary>A slot's closest icon is sure: close (right ones 23 to 60, wrong ones 82 to 114), clearly closer than the next, and of the slot's grade.</summary>
    /// <summary>
    /// The slot's sure item among its closest icons, judged against the others of the slot's own grade (2026-10-23
    /// Urugugu: the class gear's runner-up was the same art at another tier, e.g. a bow at 49 against 54, dual swords at 37
    /// against 39, so no gear for another class was ever named). The closest icon with items of the slot's grade wins when
    /// it is close, clearly closer than the next icon of that grade that names something else, and not far behind the
    /// closest icon of any grade (a much closer icon of another grade says the grade or the list is wrong). Null: not sure.
    /// </summary>
    internal static (string Key, double Distance, List<ItemInfo> Graded)? GradedPick(RewardGrid.Slot sl, Dictionary<string, List<ItemInfo>> byIcon, Func<string, bool>? prefer = null)
    {
        var cands = new List<(string Key, double Distance, List<ItemInfo> Graded, HashSet<string> Names)>();
        foreach (var (key, d) in sl.Icons)
        {
            if (key == null || !byIcon.TryGetValue(key, out var its)) continue;
            var g = its.Where(i => string.Equals(i.Grade, sl.Grade, StringComparison.OrdinalIgnoreCase)).ToList();
            if (g.Count > 0) cands.Add((key, d, g, g.Select(i => Unbound(i.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase)));
        }
        if (cands.Count == 0) return null;
        var c0 = cands[0];
        if (!CloseEnough(sl, c0.Key, c0.Distance)) return null;
        if (sl.Icons.Count > 0 && c0.Distance > sl.Icons[0].Distance * 1.25) return null;
        var rival = cands.Skip(1).FirstOrDefault(c => !c.Names.SetEquals(c0.Names));
        if (rival.Key != null && rival.Distance < c0.Distance * 1.25)
        {
            // too close to call by the picture: when exactly one of the close ones belongs to a set this table names surely, or
            // came in this expedition's runs before, it is that one (Steven, 2026-10-23: the bow and the earrings tied at 54
            // and 68, Divine Canyon among Divine Canyon pieces; the dagger 49 to 61, Earth among Earth pieces)
            if (prefer == null) return null;
            var liked = cands.Where(c => c.Distance <= GridSureDistance && c.Distance < c0.Distance * 1.25 && c.Names.Count == 1 && prefer(c.Names.First()))
                             .GroupBy(c => c.Names.First(), StringComparer.OrdinalIgnoreCase).ToList();
            if (liked.Count != 1) return null;
            var w = liked[0].OrderBy(c => c.Distance).First();
            return (w.Key, w.Distance, w.Graded);
        }
        return (c0.Key, c0.Distance, c0.Graded);
    }

    /// <summary>A gear set's name: the item's name less its last word ("Divine Canyon Orb" is of "Divine Canyon").</summary>
    internal static string? SetOf(string name)
    {
        var w = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return w.Length >= 2 && string.Join(" ", w[..^1]).Length >= 3 ? string.Join(" ", w[..^1]) : null;
    }

    /// <summary>
    /// What a table's own sure names say about its close calls: an item of a set another slot names surely (expedition tables
    /// give out sets), or one this expedition gave before (<paramref name="history"/>).
    /// </summary>
    internal static Func<string, bool> SetMates(IEnumerable<RewardGrid.Slot> slots, Dictionary<string, List<ItemInfo>> byIcon, IEnumerable<string>? history = null)
    {
        var sets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in slots)
            if (s.Count > 0 && GradedPick(s, byIcon) is { } p && p.Graded.Select(i => Unbound(i.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: 1 } n && SetOf(n[0]) is { } set)
                sets.Add(set);
        var seen = new HashSet<string>(history ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return name => seen.Contains(name) || (SetOf(name) is { } set && sets.Contains(set));
    }

    /// <summary>For the replay's report: the slot's closest icons that hold items of its grade, with the names they hold.</summary>
    internal static List<(string Key, double Distance, string Names)> GradedCandidates(ItemDictionary items, RewardGrid.Slot sl)
    {
        var byIcon = items.AllWithIcons().Where(i => i.Icon.Length > 0).GroupBy(i => IconIndex.KeyOf(i.Icon)).ToDictionary(x => x.Key, x => x.ToList());
        var res = new List<(string, double, string)>();
        foreach (var (key, d) in sl.Icons)
            if (key != null && byIcon.TryGetValue(key, out var its) && its.Where(i => string.Equals(i.Grade, sl.Grade, StringComparison.OrdinalIgnoreCase)).Select(i => Unbound(i.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } n)
                res.Add((key, d, string.Join(" / ", n)));
        return res;
    }

    internal static bool SureMatch(RewardGrid.Slot sl, int gradedCount) =>
        sl.Icons.Count > 0 && CloseEnough(sl, sl.Icons[0].Key, sl.Icons[0].Distance) && (sl.Icons.Count < 2 || sl.Icons[1].Distance >= sl.Icons[0].Distance * 1.25) && gradedCount > 0;

    /// <summary>
    /// The item a slot names, the way ApplyGrid takes it (the replay bank scores the reader with it): the gold coin as "Kina",
    /// a sure match of one name, or null (not read: unsure, or one of several names).
    /// </summary>
    internal static string? SlotName(ItemDictionary items, RewardGrid.Slot sl, Func<string, bool>? prefer = null)
    {
        if (sl.Count <= 0) return null;
        var byIcon = ByIcon(items);
        var best = sl.Icons.FirstOrDefault();
        if (best.Key == null || !byIcon.TryGetValue(best.Key, out var its)) return null;
        if (its.Any(i => string.Equals(Unbound(i.Name), "Kina", StringComparison.OrdinalIgnoreCase)) && best.Distance <= 100 && sl.Count >= 1000) return "Kina";
        if (GradedPick(sl, byIcon, prefer) is not { } pick) return null;
        var names = pick.Graded.Select(i => Unbound(i.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count == 1 ? names[0] : null;
    }

    static Dictionary<string, List<ItemInfo>>? _byIconAll;
    static ItemDictionary? _byIconOf;
    /// <summary>The item list's items by icon key (kept while the list is the same).</summary>
    internal static Dictionary<string, List<ItemInfo>> ByIcon(ItemDictionary items)
    {
        if (_byIconAll == null || !ReferenceEquals(_byIconOf, items))
        { _byIconAll = items.AllWithIcons().Where(i => i.Icon.Length > 0).GroupBy(i => IconIndex.KeyOf(i.Icon)).ToDictionary(x => x.Key, x => x.ToList()); _byIconOf = items; }
        return _byIconAll;
    }

    /// <summary>
    /// What a table slot's item can count, from its figures: gear never stacks, so a piece is one whatever the corner shows
    /// (2026-10-24 14:12 Urugugu: two Pauldrons slots read "x1K" made 2,000 items; the event cards force the same); a K or
    /// M count only on what stacks by the thousand (materials, currencies: Enhance Stone x4.0K is 4,000), while a potion, a
    /// box, food or a skin keeps the figures without the suffix. <paramref name="clamped"/> says what was changed, or null.
    /// </summary>
    internal static int TableCount(ItemDictionary items, IReadOnlyList<ItemInfo> graded, RewardGrid.Slot sl, out string? clamped)
    {
        clamped = null;
        int n = (int)Math.Clamp(sl.Count, 1, 99999);
        if (graded.Count > 0 && graded.All(i => items.IsGear(i.Id)))
        {
            if (n != 1) clamped = $"gear never stacks: x{sl.CountText} counts 1";
            return 1;
        }
        if (graded.Count > 0 && Regex.IsMatch(sl.CountText ?? "", @"\d\s*[KkMm]") && !graded.All(i => StacksByThousands(i.Category)))
        {
            int bare = (int)Math.Clamp(RewardGrid.ParseCount(Regex.Replace(sl.CountText ?? "", "[KkMm]", "")), 1, 999);
            clamped = $"a {graded[0].Category} doesn't stack by the thousand: x{sl.CountText} counts {bare}";
            return bare;
        }
        return n;
    }

    /// <summary>Materials and currencies stack by the thousand; an item of no known group is left as read.</summary>
    internal static bool StacksByThousands(string category) =>
        category.Length == 0 || Regex.IsMatch(category, "Resource|Material|Currency|Gather", RegexOptions.IgnoreCase);

    /// <summary>A reward table read while another reward screen's title is up (a pass, a shop, attendance): that screen, not the run's table.</summary>
    // the table is read again for up to 3 s after now, so a title seen during those reads counts too
    internal bool OtherRewardScreenUp(DateTime now) =>
        (now - Target.RewardAt).TotalSeconds is >= -5 and <= TargetReader.RewardGraceSeconds && Target.RewardTitle.Length > 0 && !IsRewardCollected(Target.RewardTitle)
        && !Target.RewardTitle.Contains("Obtained", StringComparison.OrdinalIgnoreCase);

    internal void ApplyGrid(List<RewardGrid.Slot> slots, DateTime now, IReadOnlyList<string>? moreNotRead = null, bool kinahHidden = false, string what = "reward table", IReadOnlyList<string>? places = null)
    {
        // another reward screen is up (2026-10-24 14:03:29: the Daeva Pass Level Reward, read as a 5-slot table 4 s after
        // the minimap named Urugugu Village, paid a 10 s run with 1,008 items): it isn't the run's table, nothing is filed
        if (what == "reward table" && slots.Count > 0 && OtherRewardScreenUp(now))
        {
            CrashLog.Note($"reward table refused: the {Target.RewardTitle} screen is up, so these {slots.Count} slot(s) are that screen's, not the run's table");
            return;
        }
        // the Daeva Pass level reward with its title not read in time (2026-11-04 11:25:00, Ferocious Horn Den): a small table
        // showing Odyle Energy is the pass's. The pass pays Odyle Energy; no expedition's or event's table does
        if (what == "reward table" && slots.Count <= 6 && slots.Any(s => s.Icons.Count > 0 && s.Icons[0].Key != null && s.Icons[0].Key.Contains("Odenergy", StringComparison.OrdinalIgnoreCase)))
        {
            CrashLog.Note($"reward table refused: {slots.Count} slot(s) with Odyle Energy among them, the Daeva Pass's level reward, not the run's table");
            return;
        }
        // a read of one slot or none, with nothing on it surely matched, is no reward table (2026-10-23 21:12:30: a Daeva Pass
        // screen read 11 times, 0 to 1 slot): it can't start, split or pay a run. A lone coin (a K or M count) still counts
        if (slots.Count <= 1 && !slots.Any(s => (s.Icons.Count > 0 && s.Icons[0].Distance <= GridSureDistance)
                                               || (s.Count >= 1000 && System.Text.RegularExpressions.Regex.IsMatch(s.CountText ?? "", "[KkMm]"))))
        {
            if (slots.Count > 0) CrashLog.Note($"{what}: one slot, nothing on it surely matched; not a reward table, the run is left as it was");
            return;
        }
        // a table of several slots where nothing is surely named and no coin shows is no run's table (2026-10-24 19:03:54: the
        // open bag after leaving the dungeon, 13 slots, none named, filed as a run with no Kinah); a run's table always shows
        // its coin or names something
        if (what == "reward table" && !slots.Any(s => (s.Icons.Count > 0 && s.Icons[0].Distance <= GridSureDistance)
                                                      || (s.Count >= 1000 && System.Text.RegularExpressions.Regex.IsMatch(s.CountText ?? "", "[KkMm]"))))
        {
            CrashLog.Note($"{what}: {slots.Count} slot(s), none surely matched and no coin: not a reward table, the run is left as it was");
            return;
        }
        // a second table in a run that was paid already is the next run's; one sooner than another run could end is no run's
        if (!Instances.TableStarting(now)) return;
        _byIcon ??= _items.AllWithIcons().Where(i => i.Icon.Length > 0).GroupBy(i => IconIndex.KeyOf(i.Icon)).ToDictionary(x => x.Key, x => x.ToList());
        // the chat's lines of the last seconds, before any is matched to a slot below, and each slot as filed: the chat is
        // judged against them once its lines are in (TrackerSession.Witness.cs)
        var chatBefore = WitnessChatBefore(now);
        var witness = new List<TableWitness.Slot>();
        int added = 0, known = 0, unnamed = 0;
        var fromGrid = new List<GameEvent>();   // every slot the picture names, counted from the chat or not: the run's rewards
        // a close call is settled by the table's own sets, or by what this expedition gave in runs before (GradedPick)
        var history = Instances.Snapshot().Where(r => string.Equals(r.Zone, Instances.Open, StringComparison.OrdinalIgnoreCase)).SelectMany(r => r.Items.Keys.Concat(r.BoundItems.Keys)).Select(id => _items.NameOf(id)).ToList();
        var setMates = SetMates(slots, _byIcon!, history);
        // ...and by the chat: an item the chat said was acquired with this table (its reward lines, the last 30 s) is the one of
        // two lookalike icons it names (Steven, 2026-11-13 12:11 Fire Temple: "Wrathful Ego acquired." in the chat, its slot 48
        // from Wrathful Ego's icon with Wrathful Mind's and Will's within a quarter, so it was named nothing and counted nowhere)
        var chatNamed = _runPickups.Where(p => (now - p.At).TotalSeconds is >= -5 and <= 30 && p.Name != "Kina").Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Func<string, bool> prefer = n => setMates(n) || chatNamed.Contains(Unbound(n));
        var notRead = new List<string>();       // every slot it can't name, as "Rare x14 (picture)": shown as Unknown item, never dropped
        var gearNotes = new List<string>();     // gear whose icon two items share: one piece of unknown gear each ("Legend gear, one of A / B")
        int unknownItems = 0;                   // visible slots not named: one unknown item each, never dropped
        // a slot not read that shows a K or M count, or whose closest icon is the coin, leaves the run's Kinah not known
        bool kinahUnread = false, bigUnread = false;   // the second: a K or M slot not read, Kinah unknown unless the table's coin was read
        void NotRead(RewardGrid.Slot s)
        {
            unknownItems++;
            notRead.Add($"{s.Grade} x{(s.Count > 0 ? s.Count.ToString() : "?")}{(_gridShot.Length > 0 ? " · " + _gridShot : "")}");
            bool coinLike = s.Icons.Count > 0 && s.Icons[0].Key is { } k && _byIcon!.TryGetValue(k, out var ci) && ci.Any(i => string.Equals(Unbound(i.Name), "Kina", StringComparison.OrdinalIgnoreCase));
            if (coinLike) kinahUnread = true;
            else if (System.Text.RegularExpressions.Regex.IsMatch(s.CountText ?? "", @"\d\s*[KkMm]")) bigUnread = true;
        }
        var pictureCounts = new List<string>();   // "place|item id|bound|count" of each named stackable slot (InstanceRun.PictureCounts)
        var shown = new List<string>();           // every name a slot was surely read as, twins included (RewardPictureFiled)
        int si = -1;
        foreach (var sl in slots)
        {
            si++;
            // figures on the slot the reader couldn't tell: its count isn't known, so the slot is not read (never one assumed)
            if (sl.Count <= 0) { unnamed++; NotRead(sl); CrashLog.Note($"{what}: a {sl.Grade} slot's count couldn't be read (\"{sl.CountText}\"){(sl.Icons.Count == 0 ? ", only ever seen cut" : "")}: counted as one unknown item, count not read"); continue; }
            var best = sl.Icons.FirstOrDefault();
            bool kCount = sl.Count >= 1000 && System.Text.RegularExpressions.Regex.IsMatch(sl.CountText ?? "", "[KkMm]");
            bool coinIcon = best.Key != null && _byIcon.TryGetValue(best.Key, out var its0) && best.Distance <= 100
                            && its0.Any(i => string.Equals(Unbound(i.Name), "Kina", StringComparison.OrdinalIgnoreCase));
            // a K or M count the Kinah counter agrees with is the coin, whatever its picture matched (2026-10-23 21:11 Vakron:
            // the 600.0K coin at 115, read as 605.0K, so the run lost its Kinah). The counter's rise is what counts, and only
            // when the slot's count agrees with it within 1%: the counter alone never makes Kinah
            if (kCount && !coinIcon && GradedPick(sl, _byIcon, prefer) == null && BalanceRoseNear(sl.Count, now) is long rose)
            {
                int kseen2 = _runPickups.FindIndex(p => (now - p.At).TotalSeconds <= 20 && p.Name == "Kina" && p.Count == rose);
                if (kseen2 >= 0) { _runPickups.RemoveAt(kseen2); known++; fromGrid.Add(new KinahChanged(now, rose, false) { Via = "reward table" }); continue; }
                CrashLog.Note($"reward table: a slot x{sl.CountText} (closest {best.Distance:0}) is Kinah: the Kinah counter rose {rose:N0} with it");
                Instances.Loot(new KinahChanged(now, rose, false) { Via = "reward table" }); _gridKina.Add((now, rose));
                FeedWitnessed(new KinahChanged(now, rose, false) { Via = "reward table" }, RunWhere(), "counter");
                fromGrid.Add(new KinahChanged(now, rose, false) { Via = "reward table" });
                added++;
                continue;
            }
            if (best.Key == null || !_byIcon.TryGetValue(best.Key, out var its)) { unnamed++; NotRead(sl); CrashLog.Note($"reward table: a {sl.Grade} slot x{sl.CountText} with no item to its icon; not counted"); continue; }
            // the gold coin: Kinah when the Kinah counter rose by exactly the slot's amount around then (2026-10-22, Urugugu:
            // 17,889 to 617,889 for the 600.0K slot). The coin's picture on the item list differs a little from the game's
            // (closest 84), so the counter, not the picture alone, makes it sure; without it the slot isn't counted.
            if (its.Any(i => string.Equals(Unbound(i.Name), "Kina", StringComparison.OrdinalIgnoreCase)) && best.Distance <= 100 && sl.Count >= 1000)
            {
                long amt = Math.Min(sl.Count, 1_000_000_000);
                int kseen = _runPickups.FindIndex(p => (now - p.At).TotalSeconds <= 20 && p.Name == "Kina" && p.Count == amt);
                if (kseen >= 0) { _runPickups.RemoveAt(kseen); known++; fromGrid.Add(new KinahChanged(now, amt, false) { Via = "reward table" }); continue; }
                // a clear match to the coin as the game draws it is sure on its own; a closer call needs the counter to agree.
                // The next icon that is a coin too (the bound coin beside the plain one) is no lookalike: an Exploration's Kina
                // is bound since the Nov 4 patch, so its coin (closest 51, 2026-11-04 Ferocious Horn Den) never moves the Kinah
                // counter, and every run read "not confirmed", 0 Kinah, not sent
                bool IsCoin((string Key, double Distance) ic) => ic.Key != null && _byIcon.TryGetValue(ic.Key, out var oth) && oth.Any(i => string.Equals(Unbound(i.Name), "Kina", StringComparison.OrdinalIgnoreCase));
                var nextOther = sl.Icons.Skip(1).FirstOrDefault(ic => !IsCoin(ic));
                bool clearCoin = best.Distance <= GridSureDistance && (nextOther.Key == null || nextOther.Distance >= best.Distance * 1.25);
                // the counter's rise within 1% of the slot is the amount (a 600.0K coin read as 605.0K, 2026-10-23)
                long? rise = BalanceRoseNear(amt, now);
                bool counterRose = rise != null || BalanceRose(amt, now);
                if (!clearCoin && !counterRose) { unnamed++; NotRead(sl); CrashLog.Note($"reward table: a coin slot x{sl.CountText} (closest {best.Distance:0}) the Kinah counter didn't confirm; not counted"); continue; }
                if (clearCoin && !counterRose) CrashLog.Note($"reward table: the coin slot x{sl.CountText} (closest {best.Distance:0}) counted from its picture; the Kinah counter didn't move, so it is bound Kina (an Exploration's since Nov 4)");
                if (rise is long r1 && r1 != amt) { CrashLog.Note($"reward table: the coin slot read {amt:N0}, the Kinah counter rose {r1:N0}: the counter's amount counts"); amt = r1; }
                Instances.Loot(new KinahChanged(now, amt, false) { Via = "reward table" }); _gridKina.Add((now, amt));
                FeedWitnessed(new KinahChanged(now, amt, false) { Via = "reward table" }, RunWhere(), counterRose ? "counter" : "picture");
                fromGrid.Add(new KinahChanged(now, amt, false) { Via = "reward table" });
                added++;
                continue;
            }
            // a sure match only: close (measured on the Urugugu table: right ones 23 to 60, wrong ones 82 to 114), clearly
            // closer than the next icon of the slot's own grade that names something else (GradedPick); anything else is the
            // event's own item the list lacks, or a twin too close to call
            var pick = GradedPick(sl, _byIcon, prefer);
            if (pick != null && GradedPick(sl, _byIcon) == null) CrashLog.Note($"reward table: a {sl.Grade} slot too close to call by its picture, named {_items.NameOf(pick.Value.Graded[0].Id)} by the table's set or this expedition's runs");
            var graded = pick?.Graded ?? new List<ItemInfo>();
            bool sure = pick != null;
            if (!sure) { unnamed++; NotRead(sl); CrashLog.Note($"reward table: a {sl.Grade} slot x{sl.CountText} matches no item surely (closest {best.Key}, {best.Distance:0}); not counted"); continue; }
            // the bound and tradeable copies of an item are the same item
            var names = graded.Select(i => Unbound(i.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            shown.AddRange(names);
            // gear whose icon the other faction's twin shares (Forgotten Helm / Shade Helm, one picture): the player's faction
            // says which, when the list knows the faction of every name (Data/GearFactions.cs; 2026-10-24: 31 of the 35
            // pieces of unknown gear, and the chat named the Elyos one every time). The chat's lines are judged against it after
            var twins = names;
            if (names.Count > 1 && graded.All(i => _items.IsGear(i.Id)) && FactionTwin(names) is { } mine)
            {
                CrashLog.Note($"{what}: a {sl.Grade} slot is one of {string.Join(" / ", names)}: {mine}, the {Faction} one (server {Server})");
                graded = graded.Where(i => string.Equals(Unbound(i.Name), mine, StringComparison.OrdinalIgnoreCase)).ToList();
                names = new List<string> { mine };
            }
            bool slotGear = graded.Count > 0 && graded.All(i => _items.IsGear(i.Id));
            string slotNote = $"{sl.Grade} x{(sl.Count > 0 ? sl.Count.ToString() : "?")}{(_gridShot.Length > 0 ? " · " + _gridShot : "")}";
            // the gold coin is Kinah, not an item (600.0K on the Urugugu table): the run's Kinah, bound when the list says so
            if (names.Count == 1 && string.Equals(names[0], "Kina", StringComparison.OrdinalIgnoreCase))
            {
                long amt = Math.Clamp(sl.Count, 1, 1_000_000_000);
                int kseen = _runPickups.FindIndex(p => (now - p.At).TotalSeconds <= 20 && p.Name == "Kina" && p.Count == amt);
                if (kseen >= 0) { _runPickups.RemoveAt(kseen); known++; continue; }
                bool bnd = graded.All(i => i.Name.Contains("(Bound)", StringComparison.OrdinalIgnoreCase));
                Instances.Loot(new KinahChanged(now, amt, bnd) { Via = "reward table" }); _gridKina.Add((now, amt));
                FeedWitnessed(new KinahChanged(now, amt, bnd) { Via = "reward table" }, RunWhere(), BalanceRoseNear(amt, now) != null ? "counter" : "picture");
                added++;
                continue;
            }
            int count = TableCount(_items, graded, sl, out var clamped);
            if (clamped != null) CrashLog.Note($"{what}: a {sl.Grade} slot named {names[0]}: {clamped}");
            int seen = _runPickups.FindIndex(p => (now - p.At).TotalSeconds <= 20 && p.Count == count && names.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
            // bound when every item behind the icon is, or when the chat called this item bound in the last seconds (the picture
            // can't tell a bound Refining Stone from a plain one; the chat line can)
            bool boundSlot = graded.All(i => i.Name.Contains("(Bound)", StringComparison.OrdinalIgnoreCase))
                || _runPickups.Any(p => (now - p.At).TotalSeconds <= 20 && p.Bound && names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                || _boundLines.Any(b => (now - b.At).TotalSeconds is >= -2 and <= 20 && names.Contains(b.Name, StringComparer.OrdinalIgnoreCase));
            // of two ids that are one piece of gear (Black Claw Bow 110440046, tradable, and 110440048, not), a reward's is the
            // one that isn't tradable: the chat names that one (2026-11-16, the site saw the two disagree), so the game's own id
            // says this piece is bound and it adds nothing (gear otherwise binds on equip and sells; Steven, 2026-11-17)
            var gridItem = graded.OrderBy(i => i.Name.Contains("(Bound)", StringComparison.OrdinalIgnoreCase)).ThenBy(i => _items.IsGear(i.Id) && i.Tradable).First();
            // every slot ends counted or not read: here a chat line doesn't decide between the names a picture leaves open;
            // the chat's lines of those seconds are judged together once they are all in (TableWitness), one line one piece
            if (names.Count == 1 && !slotGear && places != null && si < places.Count) pictureCounts.Add($"{places[si]}|{gridItem.Id}|{boundSlot}|{count}");
            if (seen >= 0 && names.Count == 1)
            {
                _runPickups.RemoveAt(seen); known++; fromGrid.Add(new ItemAcquired(now, gridItem.Id, count, boundSlot) { Via = "reward table" });
                witness.Add(new TableWitness.Slot(witness.Count, sl.Grade, names[0], count, gridItem.Id, boundSlot, slotGear, twins, slotNote));
                continue;
            }
            // gear whose icon two items share (Elder Gloves / Relic Collector Gloves): a piece of gear all the same, counted as
            // one piece of unknown gear with what it may be, never dropped (Steven, 2026-10-24)
            if (names.Count != 1 && graded.All(i => _items.IsGear(i.Id)))
            {
                var maybe = $"{sl.Grade} gear, one of {string.Join(" / ", names.Take(3))}{(names.Count > 3 ? " …" : "")}";
                gearNotes.Add(maybe);
                witness.Add(new TableWitness.Slot(witness.Count, sl.Grade, "", 1, 0, false, true, names, maybe, TwinIds(graded)));
                CrashLog.Note($"{what}: a {sl.Grade} slot is one of {string.Join(" / ", names.Take(3))}{(names.Count > 3 ? " …" : "")}: counted as one piece of unknown gear");
                continue;
            }
            if (names.Count != 1) { unnamed++; NotRead(sl); CrashLog.Note($"{what}: a {sl.Grade} slot x{sl.CountText} is one of {string.Join(" / ", names.Take(3))}{(names.Count > 3 ? " …" : "")}: counted as one unknown item"); continue; }
            var item = gridItem;
            Instances.Loot(new ItemAcquired(now, item.Id, count, boundSlot) { Via = "reward table" });
            Feed(new ItemAcquired(now, item.Id, count, boundSlot) { Via = "reward table" }, RunWhere());
            fromGrid.Add(new ItemAcquired(now, item.Id, count, boundSlot) { Via = "reward table" });
            witness.Add(new TableWitness.Slot(witness.Count, sl.Grade, names[0], count, item.Id, boundSlot, slotGear, twins, slotNote));
            added++;
        }
        // the run is counted from the picture alone (Steven: expeditions, dungeons and events come from the reward pictures,
        // never the chat): what the chat put in the run gives way to the table's slots, and a slot it can't name is kept as
        // a slot not read, never filled in from the chat
        // places the picture never showed (an event card's list past its window): each one more slot not read, and the run's
        // Kinah not known, since a coin may be among them
        if (moreNotRead != null) { notRead.AddRange(moreNotRead); unnamed += moreNotRead.Count; }
        // an event's cards with places not read are a partly read run: what was read is filed and sent, the run flagged and
        // kept out of the averages; its Kinah isn't marked unknown (that would park it unsent, 2026-10-24 16:02 Hidden Lugi)
        bool cards = what == "event cards", partly = cards && unnamed > 0;
        bool kinahFlag = !cards && (kinahHidden || kinahUnread || (bigUnread && !fromGrid.OfType<KinahChanged>().Any()));
        if (slots.Count > 0) RewardPictureFiled(shown, now);
        if (slots.Count > 0) Instances.RewardTable(now, fromGrid, unnamed, notRead, kinahFlag, unknownItems, gearNotes, partly, cards ? slots.Count : 0, pictureCounts);
        if (slots.Count > 0) WitnessFiled(now, what, witness, chatBefore);
        CrashLog.Note($"{what} read: {slots.Count} slots, {known} already counted from the chat, {added} added to the run, {gearNotes.Count} unknown gear, {unnamed} not named{(partly ? $": partly read, {unnamed} slot(s) not read" : "")}");
    }

    /// <summary>
    /// Where a pickup counts. Inside an expedition, event, arena or legion area it belongs to that run alone: never the
    /// Farming page's drops, kills or Kinah by enemy, and never the site's farming numbers (Steven, 2026-10-22: events and
    /// expeditions never on the Farming page; the Urugugu Canyon reward cube's loot was counted as drops from kills). The
    /// run is shared on its own. Everywhere else it counts as farming, and the run log sees it too.
    /// </summary>
    // ---- world bosses ----
    // Steven, 2026-10-22, at a world boss: "when a world boss is seen for the top enemy health bar just stop parsing for
    // anything but world boss until its killed" and "dont count world boss toward actual farming". So once the target bar
    // names a world boss, nothing counts (the adds dying around it, their Kinah and drops: set aside, logged). When it dies
    // (the Force's distribution lines, or its bar gone for BossGoneSeconds), what lands in the next BossLootSeconds is its
    // loot: a run of its own on the Events tab and the site (kind "World Boss"), never Kinah/hr.
    // the ones seen so far; the Force recruitment lines ("[Force Recruitment] WB Bloodfang") add more as they are read
    static readonly string[] WorldBosses = { "Saursus", "Bloodfang", "Pnyn", "Kutar" };
    readonly HashSet<string> _learnedBosses = new(StringComparer.OrdinalIgnoreCase);
    public const double BossGoneSeconds = 20, BossLootSeconds = 30, BossGiveUpSeconds = 120;
    string? _boss; DateTime _bossSeenAt, _bossDeadAt = DateTime.MinValue; int _bossSetAside;
    // a Force handing out loot: for this long after its last line, the panel beside the character may show a loot table
    public const double DistributionSeconds = 60;
    DateTime _distributionAt = DateTime.MinValue;

    /// <summary>The world boss a target bar's name is, or null: a boss's name with or without its title ("Furious Saursus").</summary>
    public static string? WorldBossOf(string? name, IEnumerable<string>? more = null) =>
        name == null ? null : WorldBosses.Concat(more ?? Enumerable.Empty<string>()).FirstOrDefault(b => Regex.IsMatch(name, $@"\b{Regex.Escape(b)}\b", RegexOptions.IgnoreCase));

    /// <summary>What the boss state is, for the window: "", "fighting X", "X's loot".</summary>
    public string BossNote => _boss == null ? "" : _bossDeadAt == DateTime.MinValue ? $"world boss: {_boss} (nothing counts until it dies)" : $"world boss down: {_boss}'s loot";

    void BossTick(DateTime now, bool died = false)
    {
        var seen = (now - Target.NameAt).TotalSeconds <= 3 ? WorldBossOf(Target.Name, _learnedBosses) : null;
        if (_boss == null)
        {
            if (seen == null || Instances.Open != null) return;
            _boss = seen; _bossSeenAt = now; _bossDeadAt = DateTime.MinValue; _bossSetAside = 0;
            CrashLog.Note($"world boss on the target bar: {seen}. Nothing counts toward farming until it dies");
            return;
        }
        if (_bossDeadAt == DateTime.MinValue)
        {
            if (seen != null) _bossSeenAt = now;
            if (died || (now - _bossSeenAt).TotalSeconds >= BossGoneSeconds)
            {
                _bossDeadAt = now;
                bool run = Instances.StartBoss(_boss, now);
                CrashLog.Note($"world boss down ({(died ? "the Force's loot was handed out" : $"its bar gone {BossGoneSeconds:0} s")}): {_boss}; {_bossSetAside} pickup(s) set aside during the fight; the next {BossLootSeconds:0} s are its loot{(run ? "" : " (inside a run: kept by that run)")}");
            }
            else if ((now - _bossSeenAt).TotalSeconds >= BossGiveUpSeconds) EndBoss("left the fight");
            return;
        }
        if ((now - _bossDeadAt).TotalSeconds >= BossLootSeconds) EndBoss("loot window over");
    }

    void EndBoss(string why)
    {
        CrashLog.Note($"world boss mode off ({why}): {_boss}");
        Instances.EndBoss();
        _boss = null; _bossDeadAt = DateTime.MinValue;
    }

    /// <summary>True when the world boss took this event: set aside during the fight, or kept as its loot after.</summary>
    bool BossTakes(GameEvent ev)
    {
        if (_boss == null) return false;
        if (_bossDeadAt == DateTime.MinValue)
        {
            // a rare drop (boss gear, Legend, Unique, Epic) is never set aside, fight or not (Steven, 2026-10-23)
            if (ev is ItemAcquired ra && IsRare(ra.ItemId))
            {
                CrashLog.Note($"world boss fight: {Describe(ev)} is a rare drop, so it counts");
                return false;
            }
            if (ev is ItemAcquired or KinahChanged or MobKilled or CurrencyGained or EnemySoul or XpGained or PetCrystal)
            {
                _bossSetAside++;
                CrashLog.Note($"world boss fight: {Describe(ev)} set aside, not farming");
            }
            return true;
        }
        Instances.Loot(ev);
        return true;
    }

    string Describe(GameEvent ev) => ev switch
    {
        ItemAcquired a => $"{_items.NameOf(a.ItemId)} x{a.Count}",
        KinahChanged k => $"{k.Delta:N0} Kina",
        CurrencyGained c => c.Name,
        EnemySoul s => "the soul of " + s.Kind,
        _ => ev.GetType().Name,
    };

    // ---- achievement rewards and box contents: never drops (Steven, 2026-10-23) ----
    /// <summary>After an achievement line, or a reward or box line out in the world, what lands this long after is a reward.</summary>
    public const double RewardWindowSeconds = 10;
    /// <summary>After a bound Kina payout, what lands this long after is the payout's: short, so a kill just after it still counts.</summary>
    public const double PayoutWindowSeconds = 3;
    /// <summary>How long after a kill of the player's a bound Kina line of a kill's size is that kill's, not a payout.</summary>
    const double KillKinaSeconds = 6;

    /// <summary>
    /// Bound Kina of a kill's size (<see cref="SessionEngine.AbyssKillKinaMax"/>) out of a run, with a kill of the player's within
    /// <see cref="PacketNearSeconds"/> of it either way (the game can tell the kill a few seconds after its pay): that kill's Kina, marked <see cref="KinahChanged.KillPay"/> so it counts as farming Kinah. A quest's or a pass's bound
    /// Kina, with no kill beside it or more than a kill pays, stays set aside.
    /// </summary>
    GameEvent KillPaid(GameEvent ev) =>
        ev is KinahChanged { Bound: true, KillPay: false, Delta: > 0 and <= SessionEngine.AbyssKillKinaMax } k && Instances.Current == null && _boss == null
            && Math.Abs((k.Time - _lastKillAt).TotalSeconds) <= PacketNearSeconds
            ? k with { KillPay = true } : ev;
    /// <summary>A loot list row out in the world with no kill or gather this long before it is a box or a reward.</summary>
    public const double NoKillSeconds = 15;
    /// <summary>A Soul Crystal line of at most this many, with a kill counted at most <see cref="KillCrystalSeconds"/> s before it, is the kill's (0.8.61).</summary>
    public const int KillCrystalMax = 2;
    public const double KillCrystalSeconds = 3;
    /// <summary>Whether a kill (its Kinah, Soul Points, soul row or XP) was counted or read at most <see cref="KillCrystalSeconds"/> s before <paramref name="t"/>.</summary>
    bool KillJustBefore(DateTime t)
    {
        var at = _lastKillAt > _killLineAt ? _lastKillAt : _killLineAt;
        return at != DateTime.MinValue && (t - at).TotalSeconds is >= -1 and <= KillCrystalSeconds;
    }
    /// <summary>When the chat last showed a kill's line (Kinah, Soul Points, XP), counted yet or not.</summary>
    DateTime _killLineAt = DateTime.MinValue;
    DateTime _achieveUntil = DateTime.MinValue, _boxUntil = DateTime.MinValue, _lastKillAt = DateTime.MinValue, _lastGatherAt = DateTime.MinValue;
    static readonly Regex BoxName = new(@"\b(?:chest|box|pouch|bundle|cube|coffer|crate|package|parcel)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static HashSet<string>? _gatherNames;
    /// <summary>
    /// Inside an expedition or event: the minimap names one, or a run is open while the minimap names no listed zone, or
    /// the run was just left and its rewards may still land (InstanceLog.Route decides those). The open world's checks
    /// (box contents, oversized stacks, a kill to witness a drop) don't apply there: Urugugu Canyon's payout, Enhance
    /// Stone x470 37 s after leaving, is the run's, not a claim (2026-10-22).
    /// </summary>
    bool InRun => (ZoneLocator.KindOf(Zone) is { } rk && rk != ZoneLocator.Ignored)
        || (Instances.Current is { } cur && cur.Kind != InstanceLog.WorldBoss && (cur.Leaving || Zone == null || Zone == SessionEngine.UnknownZone || Instances.InsideByGame));

    /// <summary>
    /// <see cref="InRun"/> for one pickup (0.8.62). While a run is being left (its rewards landing, the minimap naming the
    /// open world), only what the run takes (InstanceLog.Route) is inside it: the rest lands on the Farming page, so the open
    /// world's checks apply to it (2026-10-29 13:36, 75 s after Odylium Repository was left: a chest's 125 Natura and 130
    /// Varian Soul Crystals and a delivery's Enhance Stone, its count lost, all counted as farming).
    /// </summary>
    bool InRunFor(GameEvent ev) =>
        (ZoneLocator.KindOf(Zone) is { } rk && rk != ZoneLocator.Ignored)
        || (Instances.Current is { } cur && cur.Kind != InstanceLog.WorldBoss
            && (cur.Leaving ? Instances.WouldTake(ev, _batch, Target.RewardOpen(ev.Time)) : Zone == null || Zone == SessionEngine.UnknownZone || Instances.InsideByGame));

    /// <summary>
    /// A line of more Soul Crystals than a kill gives ("Obtained 125 Natura Soul Crystals."): a chest's, a quest's or a
    /// reward's. The crystal lines printed with it are the same reward, a count read or not (2026-10-29 13:36:00, a chest's
    /// Cogni line read "Obtained ZI IO 'icogni Soul crystals." beside its Natura and Varian).
    /// </summary>
    internal static bool RewardCrystalLine(string line)
    {
        var m = RewardCrystalRx.Match(ChatParser.StripAccents(line));
        return m.Success && int.TryParse(m.Groups["n"].Value.Replace(",", "").Replace(".", ""), out var n) && n > Update.RemoteConfig.Current.MaxOneCrystal;
    }
    static readonly Regex RewardCrystalRx = new(@"\bob\w{0,2}ain\w*\W+(?<n>\d[\d,.]*)\D[^\n]*?cr[yv]?st", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Why a pickup at <paramref name="t"/> is a reward, or null: an achievement's (anywhere), a box's or a reward's (out in the world).</summary>
    // inRun: the pickup's own answer (InRunFor), for a pickup while a run is being left; the session's (InRun) otherwise
    string? RewardWhy(DateTime t, bool isBox = false, long itemId = 0, DateTime? firstSeen = null, string? crystal = null, bool? inRun = null) =>
        RewardWhyIn(inRun ?? InRun, t, isBox, itemId, firstSeen, crystal);
    string? RewardWhyIn(bool inRun, DateTime t, bool isBox, long itemId, DateTime? firstSeen, string? crystal) =>
        // an Arcana card is what using its "Arcana:" item gives, and that item counted when it came (Tav, 2026-12-13)
        itemId != 0 && _items.FromUse(itemId) is { } giver ? $"what using {giver} gives (that counted when it came)"
        : t <= _achieveUntil ? "an achievement's reward"
        // the Market was open, now or since the chat last lined up: what landed was bought (2026-11-06, Wrathful Mind)
        : t <= _boughtUntil ? "bought at the Market (its window was open)"
        // an event's or expedition's reward screen was up: what lands for a minute after is its rewards, from the picture,
        // never farming or gathering, even once its run is closed or removed (Steven, 2026-10-24 10:07: "2 odyle just randomly
        // entered my gathering" from Hidden Lugi's rewards, read again 40 s later). A gather under way is still a gather, and
        // a drop is still a drop (DropAfterScreen)
        : !inRun && t <= _rewardScreenUntil && !(itemId != 0 && GatheringNow(itemId, t)) && !DropAfterScreen(itemId, t, firstSeen, crystal) ? "an event's or expedition's reward (its reward screen was up)"
        : t <= _inventoryUntil ? "the inventory at work (storage, Quick Register, the wardrobe)"
        : !inRun && !isBox && (t <= _boxUntil || crystal != null && PayoutAt(t) is { Kill: false }) ? PayoutReward : null;
    /// <summary>Until when what lands is an event's or expedition's reward: a minute after its reward screen was last seen.</summary>
    DateTime _rewardScreenUntil = DateTime.MinValue;
    public const double RewardScreenSeconds = 60;
    /// <summary>While the settle counts its lines: from when the garbling began to the read that settled it.</summary>
    (DateTime From, DateTime To)? _settleSpan;
    /// <summary>For replay and tests: an event's or expedition's reward screen seen now.</summary>
    internal void RewardScreenSeen(DateTime t) { var u = t.AddSeconds(RewardScreenSeconds); if (u > _rewardScreenUntil) _rewardScreenUntil = u; }

    // what the last reward picture filed showed (ApplyGrid): every name a slot was surely read as, gear twins included
    readonly HashSet<string> _pictureNames = new(StringComparer.OrdinalIgnoreCase);
    DateTime _pictureAt = DateTime.MinValue;
    /// <summary>A reward picture filed now, its slots surely read as these names (ApplyGrid; tests).</summary>
    internal void RewardPictureFiled(IEnumerable<string> names, DateTime at)
    {
        _pictureNames.Clear();
        foreach (var n in names) _pictureNames.Add(Unbound(n));
        _pictureAt = at;
    }
    /// <summary>A line that first showed this long after the reward screen was last seen came after it.</summary>
    public const double AfterScreenSeconds = 5;
    /// <summary>A drop comes with its kill: a kill line (Kinah, Soul Points, a soul) at most this long before it.</summary>
    public const double DropKillSeconds = 10;
    /// <summary>The screen's picture is the one filed at most this long before the screen was last seen (a screen stays up a minute or so after its cards are filed).</summary>
    public const double PictureBeforeScreenSeconds = 120;

    /// <summary>
    /// A drop in the minute after a reward screen, not its reward: the line first showed after the screen was last seen, a
    /// kill came with it, and the screen's picture, filed, didn't show the item (2026-10-27 15:35:55: Order Greaves, 50 s
    /// after the Beritra Air Raid cards, right after a kill, on none of them, set aside as the event's reward). An item the
    /// picture showed stays its reward for the minute (2026-10-24 10:07, Hidden Lugi's Odyle read again 40 s later), and
    /// with no picture filed for the screen nothing changes.
    /// </summary>
    // Soul Crystals from kills too (crystal: their name, no item id): 2026-10-27 17:07:37 and :47, Fera Soul Crystals from
    // the first kills after Hidden Lugi's cards were set aside as the event's reward
    bool DropAfterScreen(long itemId, DateTime t, DateTime? firstSeen, string? crystal = null)
    {
        if ((itemId == 0 && crystal == null) || firstSeen is not DateTime f) return false;
        var name = crystal ?? _items.NameOf(itemId);
        var screenLast = _rewardScreenUntil.AddSeconds(-RewardScreenSeconds);
        if (_pictureAt < screenLast.AddSeconds(-PictureBeforeScreenSeconds)) return false;
        if (f < screenLast.AddSeconds(AfterScreenSeconds)) return false;
        if ((t - _lastKillAt).TotalSeconds is < -1 or > DropKillSeconds) return false;
        if (_pictureNames.Contains(Unbound(name)) || (crystal != null && _pictureNames.Any(n => n.StartsWith(crystal, StringComparison.OrdinalIgnoreCase)))) return false;
        CrashLog.Note($"{name}: in the minute after a reward screen, but its line came after the screen, with a kill, and the screen's picture didn't show it: a drop");
        return true;
    }

    // what the gathering panel named lately (its node's item line), for telling a gather from a reward that lands meanwhile
    DateTime _gatherPanelAt = DateTime.MinValue;
    readonly HashSet<string> _gatherPanelItems = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The gathering panel named this item (or the item it upgrades: "Fine Odyle" from "Odyle") in the last 15 s.</summary>
    bool GatheringNow(long itemId, DateTime t)
    {
        if ((t - _gatherPanelAt).TotalSeconds > 15 || (_gatherPanelAt - t).TotalSeconds > 5) return false;
        var name = _items.NameOf(itemId);
        return _gatherPanelItems.Any(p => name.Equals(p, StringComparison.OrdinalIgnoreCase) || name.EndsWith(" " + p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Until when what lands is the player's own inventory at work (PickupCheck.IsInventoryLine, IsSkinUnlock).</summary>
    DateTime _inventoryUntil = DateTime.MinValue;
    // the Market's listings last seen open; the last chat read that lined up; until when what lands was bought (ProcessChatCore)
    DateTime _marketAt = DateTime.MinValue, _chatLinedAt = DateTime.MinValue, _boughtUntil = DateTime.MinValue;
    /// <summary>
    /// The Market seen open at <paramref name="t"/>: its listings (each pass), or its purchase dialog over the loot list
    /// (ProcessList); replay and tests. The live read (<paramref name="why"/> given) notes it and writes it to the trace once
    /// per opening.
    /// </summary>
    internal void MarketSeen(DateTime t, string? why = null)
    {
        if (why != null && (_marketAt == DateTime.MinValue || (t - _marketAt).TotalSeconds > 15))
        {
            ReadTrace.Signal(t, "market", "open");
            CrashLog.Note($"the Market is open ({why}): what lands while it is, and in the first read of the chat after it, was bought");
        }
        if (t > _marketAt) _marketAt = t;
    }

    /// <summary>Open a reward window, or hold a kill-sized bound Kinah payout for the later kill line.</summary>
    bool NoteReward(GameEvent ev, DateTime now, bool rewardContext)
    {
        if (InRunFor(ev) || _boss != null) return false;
        // a Kina payout marked (Bound) (a quest, a pass or a claim): an item printed with it, in the same read or the next
        // few seconds, is the payout's too (Steven, 2026-10-23 12:39: 11,000 Kina (Bound) and a refining stone, counted as a drop)
        if (ev is KinahChanged { Bound: true, Delta: > 0 } kb)
        {
            // in the Abyss every kill's Kina is bound: a kill's is no payout, and the drops printed with it are drops (Steven,
            // 2026-11-13 18:44: Earth Spellbook, Earth Greaves and the soul crystals beside each kill's bound Kina were set aside)
            if (SessionEngine.IsAbyssKillKina(kb.Delta, Zone)) return false;
            // ...and out of it, where some maps pay a kill's Kina bound too (2026-11-20 11:07 to 11:16, Western Altamia: every
            // kill's Kina bound, so a Spiritstone dropped among the kills at 11:16:25 was "a box's or a reward's contents"):
            // bound Kina of a kill's size with a kill of the player's just before it is that kill's
            if (kb.KillPay || kb.Delta <= SessionEngine.AbyssKillKinaMax && (ev.Time - _lastKillAt).TotalSeconds is >= -1 and <= KillKinaSeconds) return false;
            var until = now.AddSeconds(PayoutWindowSeconds);
            if (!rewardContext && kb.Delta <= SessionEngine.AbyssKillKinaMax && ev.Time > _boxUntil && Packets?.CountingItems(ev.Time) != true)
            {
                // Only while the chat is what counts items: the game's own data needs no kill line to tell a drop.
                // The currency's existing lookback is longer than the item filter's. Keep its original
                // credit when that lookback already vouched for it, and wait only on the items.
                bool deferCurrency = KillPaid(kb) is KinahChanged { KillPay: false };
                _waitingPayouts.Add(new(kb.Time, until, deferCurrency ? kb : null));
                return deferCurrency;
            }
            if (until > _boxUntil) _boxUntil = until;
            return false;
        }
        string? name = ev switch { RewardReceived r => r.Name, ItemAcquired a => _items.NameOf(a.ItemId), _ => null };
        if (name == null || name.Contains("Loot Chest", StringComparison.OrdinalIgnoreCase)) return false;
        bool box = BoxName.IsMatch(name) && GatheringCatalog.Find(name) is not { AnyNode: true };
        if (ev is RewardReceived || box) _boxUntil = now.AddSeconds(RewardWindowSeconds);
        if (box) _boxOpenedUntil = now.AddSeconds(RewardWindowSeconds);
        return false;
    }

    /// <summary>
    /// Until when a box's own line ("Acquired Ascension Binding Chest (Bound) x7.", a box obtained) says what lands is its
    /// contents. Unlike <see cref="_boxUntil"/>, never opened by a bound Kina "payout" or by a line set aside as a reward:
    /// the Abyss's misread Kina ("Acquired 6142 Kina (Bound)." for 614) opened that one on 2026-11-16 16:45, and the game's
    /// data, which says exactly what came, then lost a Spiritstone (Bound) dropped among kills.
    /// </summary>
    DateTime _boxOpenedUntil = DateTime.MinValue;

    /// <summary>
    /// Why a bound item the game's data shows coming, with no pickup line for it, is a quest's or a box's reward, or null:
    /// an achievement's, a box opened, the inventory at work (storage, the wardrobe). With none of these and a kill around
    /// it, it dropped (Steven, 2026-11-17: bound drops "counted apart", never lost).
    /// </summary>
    string? BoundRewardWhy(DateTime t) =>
        t <= _achieveUntil ? "an achievement's reward"
        : t <= _boxOpenedUntil ? "a box opened"
        : t <= _inventoryUntil ? "the inventory at work" : null;

    /// <summary>
    /// The crafting panel's title, read the way the recognizer reads it: "Crafting in Progress", but also "Grafting
    /// Progress", "Gråfting in Progresso" and "•raftingQsin Progresso" (Steven, 2026-10-23 17:12: both Superior Courage
    /// Scrolls were left to the chat because the title came back garbled, so a batch counted only after it ended).
    /// </summary>
    /// <summary>
    /// A Transcendence's own system lines, never an item or a notice that happens to hold the word: the room's stage line
    /// ("Set to Stage 1.") and the room title ("Shattered Arkanis [Stage 1] | Transcendence").
    /// </summary>
    public static bool IsTranscendenceLine(string line) =>
        !PickupCheck.PlayerChat(line)
        && (Regex.IsMatch(line.Trim(), @"^\W*set\s*to\s*stage\s*\d{1,2}\W*$", RegexOptions.IgnoreCase)
            || Regex.IsMatch(line, @"\[\s*stage\s*\d{1,2}\s*\]\s*\W{0,3}\s*transcend", RegexOptions.IgnoreCase));

    /// <summary>
    /// The stage a Transcendence's own line says, and the instance when it names one, else null: the room's ("Set to Stage
    /// 4."), its title ("Shattered Arkanis [Stage 1] | Transcendence"), and a stage's clear ("Shattered Arkanis Stage 4 I
    /// achieved.", read "Stage 4 1" or "Stage 4/1" on 2026-11-17), for an instance on the boss list only. Never a player's
    /// line ("[Tyson] last bos stage 3 deus").
    /// </summary>
    public static (int Stage, string? Instance)? StageLine(string line)
    {
        if (PickupCheck.PlayerChat(line)) return null;
        var t = line.Trim();
        if (Regex.Match(t, @"^\W*set\s*to\s*stage\s*([1-9])\W*$", RegexOptions.IgnoreCase) is { Success: true } set) return (set.Groups[1].Value[0] - '0', null);
        if (Regex.Match(t, @"^\W*(.+?)\s*\[\s*stage\s*([1-9])\s*\]\s*\W{0,3}\s*transcend", RegexOptions.IgnoreCase) is { Success: true } title
            && KinahLedger.Parser.BossBook.Shared.KindOf(title.Groups[1].Value) != KinahLedger.Packets.ContentKind.Other)
            return (title.Groups[2].Value[0] - '0', KinahLedger.Parser.BossBook.Strip(title.Groups[1].Value.Trim()));
        if (Regex.Match(t, @"^\W*([A-Z][A-Za-z' :-]{2,40}?)\s+stage\s*([1-9])\b[^A-Za-z]{0,6}achieved\W*$", RegexOptions.IgnoreCase) is { Success: true } clear
            && KinahLedger.Parser.BossBook.Shared.KindOf(clear.Groups[1].Value) == KinahLedger.Packets.ContentKind.Expedition)
            return (clear.Groups[2].Value[0] - '0', clear.Groups[1].Value.Trim());
        return null;
    }

    bool _eventScreenUp; int _eventShots; DateTime _eventShotAt = DateTime.MinValue, _eventScreenAt = DateTime.MinValue;

    // ---- the event reward cards (Ocr/EventCards.cs) ----
    // Read once a second while "sent to your cube" shows, each read placed in the cards' lists and voted. Filed into the run
    // through ApplyGrid, like an expedition's table, as soon as the last two reads agree and every received card's whole
    // list has been seen; otherwise when the screen closes, the event is left, after MaxCardReads reads or CardsSeconds.
    // Filed once per screen (a screen back within CardsRearmSeconds is the same one).
    EventCards.Merger? _cards; DateTime _cardsFirst, _cardsProbeAt = DateTime.MinValue; bool _cardsFiled, _cardsByFrames; int _cardsUnknownLayout; string _cardsWhy = "";
    public const int MaxCardReads = 12;
    /// <summary>Said once a session when a screen's cards weren't all read to their ends (reads.log; the HUD's hint when it shows one).</summary>
    public const string CardsHint = "event cards: hold the reward screen open and scroll each card for a full read";
    bool _cardsHintSaid;
    public const double CardsSeconds = 20, CardsRearmSeconds = 10, CardsGoneSeconds = 2.5;
    /// <summary>What the last filed event screen held, card by card, for the replay bank: received, its list as voted, whether its list ran past what was seen.</summary>
    internal List<(int Card, bool Received, List<RewardGrid.Slot> Slots, bool More)>? LastEventCards { get; private set; }
    /// <summary>The last filed event screen's picks, card by card: how many times each received card was picked (its list counted that many times), 0 when not known or not received.</summary>
    internal int[]? LastEventPicks { get; private set; }

    /// <summary>One read of the event reward screen's cards (live from RewardGridDue, or a kept picture in the replay bank).</summary>
    internal async Task EventCardsRead(System.Drawing.Bitmap frame, DateTime now)
    {
        try
        {
            if (_cardsFiled) return;   // this screen's cards are in
            var m = _cards ??= new EventCards.Merger(GridSureDistance);
            var (screen, why) = await EventCards.ReadAsync(frame, m.Cache);
            if (screen == null)
            {
                if (_cardsUnknownLayout++ == 0) CrashLog.Note($"event cards: a read not recognised, left out ({why})");
                _cardsWhy = why;
                return;
            }
            if (!screen.FaceUp) return;   // still face down, or a card mid-flip
            if (m.Reads == 0) _cardsFirst = now;
            int replaced = m.Replaced;
            if (!m.Add(screen, frame)) { CrashLog.Note("event cards: a read with other cards received than the ones before; held aside (a card mid-flip, or the screen settled since: a second such read replaces the ones before)"); return; }
            if (m.Replaced > replaced) CrashLog.Note("event cards: two reads in a row saw other cards received than the reads before; the screen settled there, so those reads replace the earlier ones (a card mid-flip)");
            CrashLog.Note($"event cards read {m.Reads}: " + string.Join(" | ", screen.Cards.Select(c => !c.Received ? $"card {c.Index + 1} not received"
                : $"card {c.Index + 1} {c.Slots.Count(x => !x.Clipped)} slots{(c.Slots.Any(x => x.Clipped) ? $" + {c.Slots.Count(x => x.Clipped)} cut" : "")}{(c.Scrolled ? " scrolled" : "")}{(c.End ? ", end shows" : "")}{(c.Covered ? ", covered" : "")}{(c.Picks == 1 ? "" : c.Picks == 0 ? ", picks not read" : $", picked {c.Picks} times")}"))
                + (m.Unaligned > 0 ? $" ({m.Unaligned} card read(s) couldn't be placed in their lists)" : ""));
            if ((m.Settled() && m.Complete) || m.Reads >= MaxCardReads || (now - _cardsFirst).TotalSeconds >= CardsSeconds)
                FileEventCards(now, m.Settled() && m.Complete ? "settled, every list seen to its end" : m.Reads >= MaxCardReads ? $"{MaxCardReads} reads" : $"{CardsSeconds:0} s");
        }
        catch (Exception ex) { CrashLog.Write("event cards", ex); }
    }

    /// <summary>The screen closed or the event was left: what was read of its cards is filed; with no read, a layout the reader didn't know is said once.</summary>
    internal void FlushEventCards(DateTime now, string why, bool force = false)
    {
        // the title missed for one read isn't the screen closing: it must have been gone a few seconds
        bool gone = force || why == "the event was left" || (now - _eventScreenAt).TotalSeconds >= CardsGoneSeconds;
        if (_cards != null && !_cardsFiled && gone)
        {
            if (_cards.Reads > 0) FileEventCards(now, why);
            else
            {
                if (_cardsUnknownLayout > 0) CrashLog.Note($"event cards: layout not recognised, pictures kept ({_cardsUnknownLayout} read(s), nothing read; the run's rewards stay not read: {_cardsWhy})");
                _cards.Dispose(); _cards = null; _cardsUnknownLayout = 0;
            }
        }
        if (_cardsFiled && ((now - _eventScreenAt).TotalSeconds > CardsRearmSeconds || why == "the event was left")) { _cardsFiled = false; _cardsUnknownLayout = 0; _cardsByFrames = false; }
    }

    /// <summary>
    /// Files the cards read as the run's rewards: every received card's list as voted, in order, through ApplyGrid (each
    /// slot named surely, or kept as an unknown item with its crop; never guessed, never dropped). A card not received is
    /// logged, never counted. A card whose list may run past what was seen adds one place not read, and the run's Kinah is
    /// then not known.
    /// </summary>
    void FileEventCards(DateTime now, string why)
    {
        var m = _cards; if (m == null) return;
        _cardsFiled = true;
        try
        {
            // the screen closed on reads that saw other cards received than the ones before them: the later screen is the
            // settled one (a gold frame seen after an early "received" is that card's flip ending), never the first read
            int before = m.Reads;
            if (m.TakeLater()) CrashLog.Note($"event cards: the last read(s) saw other cards received than the {before} before; filed from the last (the cards flip open, the early reads caught one mid-flip)");
            var all = new List<RewardGrid.Slot>(); var more = new List<string>(); var report = new List<(int, bool, List<RewardGrid.Slot>, bool)>();
            var picksOut = new int[EventCards.CardCount];
            var places = new List<string>();   // each slot's card and place ("c2.3"), for a read again of the pictures to compare with
            var byIcon = ByIcon(_items);
            for (int i = 0; i < EventCards.CardCount; i++)
            {
                if (m.Received[i] != true) { CrashLog.Note($"event cards: card {i + 1} not received (gold frame, no card icon): not counted"); report.Add((i, false, new List<RewardGrid.Slot>(), false)); continue; }
                // gear never stacks: a piece's slot shows no count, so figures read on it are its art (2026-10-24: greaves "x11",
                // pauldrons "x5"). A slot whose sure icon holds only gear is one piece
                var list = m.Voted(i).Select(x => x.Icons.Count > 0 && x.Icons[0].Distance <= GridSureDistance && byIcon.TryGetValue(x.Icons[0].Key, out var its) && its.All(it => _items.IsGear(it.Id)) && x.Count != 1
                    ? x with { Count = 1, CountText = "" } : x).ToList();
                // a card filed from a read that couldn't be placed in its list (EventCards.Merger.Loose): where it starts isn't known
                bool open = !m.Cards.TryGetValue(i, out var cl) || cl.Length == null || cl.FromLoose;
                if (cl?.FromLoose == true) CrashLog.Note($"event cards: card {i + 1}: no read of it could be placed in its list (scrolled in each), so it is counted from its fullest read");
                int cut = list.Count(x => x.Count <= 0 && x.Icons.Count == 0);
                CrashLog.Note($"event cards: card {i + 1} received, {list.Count} slot(s){(cut > 0 ? $", {cut} only ever seen cut by the card's window (count not shown: not read)" : "")}{(open ? ", and its list may run on past what was seen" : "")}: "
                    + string.Join(" | ", list.Select(x => $"{x.Grade} x{(x.Count > 0 ? x.CountText.Length > 0 ? x.CountText : "1" : "?")} {(x.Icons.Count > 0 ? $"{x.Icons[0].Key} {x.Icons[0].Distance:0} → {SlotName(_items, x) ?? "not sure"}" : "cut")}")));
                // each pick gives the card's whole list again (Steven, 2026-10-27: a card can be picked up to four times, Hidden
                // Lugi 15:06 card 3 picked twice was counted once). A figure no read was sure of counts the list once and adds a
                // place not read, so the run is one to look at, never a guess
                int picks = m.Picks(i);
                picksOut[i] = picks;
                if (picks > 1) CrashLog.Note($"event cards: card {i + 1} picked {picks} times (the figure under its card icon): its list counted {picks} times");
                if (picks == 0)
                {
                    CrashLog.Note($"event cards: card {i + 1}: the figure under its card icon (how many times it was picked) wasn't read surely in {m.PickReads.GetValueOrDefault(i)?.Count ?? 0} read(s): its list counted once, one place not read");
                    more.Add($"card {i + 1}: picked how many times not read, its list counted once{(_gridShot.Length > 0 ? " · " + _gridShot : "")}");
                }
                for (int p = 1; p <= Math.Max(1, picks); p++)
                {
                    all.AddRange(list);
                    // the first pick's places as before ("c2.3"); a further pick's carry its number ("c2.3*2"), so two reads of the
                    // screen compare pick by pick
                    places.AddRange(Enumerable.Range(0, list.Count).Select(at => p == 1 ? $"c{i + 1}.{at}" : $"c{i + 1}.{at}*{p}"));
                    if (open) more.Add($"card {i + 1}: partly read, {list.Count} slot(s) seen, more below what the screen showed{(picks > 1 ? $" (pick {p} of {picks})" : "")}{(_gridShot.Length > 0 ? " · " + _gridShot : "")}");
                }
                report.Add((i, true, list, open));
                // the crop of each slot that can't be named, kept beside the logs
                if (cl != null)
                    for (int at = 0; at < list.Count; at++)
                        if (SlotName(_items, list[at]) == null && m.CropAt(i, at) is { } crop)
                            RareGate.SaveProof(crop, $"card{i + 1}-slot{at + 1}-{list[at].Grade}", "event", now);
            }
            LastEventCards = report; LastEventPicks = picksOut;
            foreach (var d in m.Disagreed) CrashLog.Note($"event cards: {d}: the reads of this screen disagree on the count, so neither is taken: not read, one to look at");
            CrashLog.Note($"event cards: filed after {m.Reads} read(s) ({why}){(m.Unaligned > 0 ? $"; {m.Unaligned} card read(s) left out, not placeable in their lists" : "")}");
            // a list cut, running on or never placed: once a session, how to give the reader a full read (the HUD can show it)
            if ((more.Count > 0 || all.Any(x => x.Icons.Count == 0)) && !_cardsHintSaid) { _cardsHintSaid = true; CrashLog.Note(CardsHint); }
            // no received card read at all (not one slot named or matched): the run's rewards stay not read, never filed as empty
            if (!all.Any(x => x.Icons.Count > 0)) { CrashLog.Note($"event cards: no card read ({m.Reads} read(s), {all.Count} slot(s) seen only cut or not at all): the run's rewards stay not read"); return; }
            LabelCards(m, report, now);   // Help improve counting: sure slots and their crops
            ApplyGrid(all, now, more, what: "event cards", places: places);
            Instances.CardsReceived(string.Join(",", report.Where(c => c.Item2).Select(c => c.Item1 + 1)));
        }
        catch (Exception ex) { CrashLog.Write("event cards filing", ex); }
        finally { m.Dispose(); _cards = null; }
    }

    /// <summary>An event's reward screen by its words: "Rewards have been sent to your cube.", "Can select 0 time(s)".</summary>
    /// <summary>
    /// The expedition table's "Reward collected." line as the recognizer reads it: "Reward cooectedo" too (the CI reader on
    /// the 2026-10-23 Urugugu table). The word alone was missed, and with it the whole table.
    /// </summary>
    /// An item's "Reward Chest" is never the line (2026-10-24 19:03:54: the bag's tooltip "Special Reward Chest" matched the
    /// pattern, so the open bag was read as a 13-slot table).
    public static bool IsRewardCollected(string line) =>
        !Regex.IsMatch(line, @"rew[a-z]{0,2}r?d\W{0,2}ch[e3]st", RegexOptions.IgnoreCase)
        && (Update.RemoteConfig.HasAny(line, Update.RemoteConfig.Current.RewardCollectedWords)
            || Regex.IsMatch(line, @"rew[a-z]{0,2}r?d\W{0,2}c[a-z]{1,6}t", RegexOptions.IgnoreCase));

    /// <summary>How far from the frame's middle the "Reward collected." line may sit, as a share of its width.</summary>
    public const double CollectedOffCentre = 0.10;

    /// <summary>
    /// The table's "Reward collected." line among the top band's lines: its words, centred in the frame as the game draws it
    /// under "Obtained Items" (at 0.50 of the width on the 5120x2160 Urugugu tables). A line far to one side is a tooltip or
    /// another window (the bag's item tooltip sat at 0.69). Null when there is none.
    /// </summary>
    public static OcrLineBox? CollectedLine(IEnumerable<OcrLineBox> lines, int frameWidth) =>
        lines.FirstOrDefault(l => IsRewardCollected(l.Text) && Math.Abs(l.Box.X + l.Box.Width / 2.0 - frameWidth / 2.0) <= frameWidth * CollectedOffCentre);

    public static bool IsEventRewardTitle(string line) =>
        Regex.IsMatch(line, @"sent\s*to\s*your\s*cube|can\s*select\s*\d+\s*time", RegexOptions.IgnoreCase);

    /// <summary>
    /// The event reward screen with its cards turned face up: "Rewards have been sent to your cube." ("Can select 0 time(s)"
    /// shows during the pick too, over cards still face down: "Obtain rewards by clicking the Selection Complete button.").
    /// </summary>
    public static bool IsEventCardsUp(string line) => Regex.IsMatch(line, @"sent\s*to\s*your\s*c[uo]be", RegexOptions.IgnoreCase);

    public static bool IsCraftTitle(string line) =>
        Update.RemoteConfig.HasAny(line, Update.RemoteConfig.Current.CraftPanelWords)
        || Regex.IsMatch(line, @"r[aåäà4]ft(?:ing|in|ng)\b|r[aåäà4]fting", RegexOptions.IgnoreCase);

    // ---- the gathering bar as a witness (Steven's plan, step 1, 2026-10-23) ----
    // The gathering panel is the crafting panel's widget: one race per gather, Success or Fail, and when the game rolls an
    // upgrade (the panel turns blue, an "x3" badge) a second race on the same gather. Each base race that ends on Success
    // is one gather that happened; a chat line for a gathering material claims it, and a loot list row the chat missed
    // may only count by claiming one. A stopped gather never finishes its race, so it leaves nothing to claim.
    public const double GatherTokenSeconds = 10;
    readonly List<(DateTime At, bool Upgraded, bool Used)> _gatherTokens = new();

    /// <summary>One finished race of the gathering bar (also what tests feed).</summary>
    internal void GatherOutcome(DateTime at, bool ok, bool upgradeRoll)
    {
        // the crafting panel showed crafting a moment ago and nothing names a node: a craft's bars, never a gather, and no
        // token a loot list row could count on (2026-10-25 20:25: 19 "unknown node" attempts from a Wind Serum queue)
        if (CraftBarsNear(at)) { CrashLog.NoteBurst("a Success/Fail race just after the crafting panel, with no gathering panel or node named: not a gather attempt"); return; }
        lock (_gatherTokens)
        {
            if (upgradeRoll) { if (_gatherTokens.Count > 0) _gatherTokens[^1] = _gatherTokens[^1] with { Upgraded = ok }; }
            else
            {
                if (ok) _gatherTokens.Add((at, false, false));
                _gatherTokens.RemoveAll(t => (at - t.At).TotalSeconds > 60);
            }
        }
        // every race is one gathering attempt, whatever it was for (GatherAttempts)
        GatherRace(at, ok, upgradeRoll);
    }

    /// <summary>Claims the latest unclaimed successful gather of the last few seconds; false when there is none.</summary>
    /// With <paramref name="near"/> (a loot list row's first sight), the race nearest it: back-to-back gathers each keep
    /// their own (Steven's Kukuru, 2026-10-24: a row judged at 10:01:07 would otherwise take the race of the gather after it).
    bool TakeGatherToken(DateTime now, string by, DateTime? near = null)
    {
        lock (_gatherTokens)
        {
            int best = -1;
            for (int i = _gatherTokens.Count - 1; i >= 0; i--)
            {
                var t = _gatherTokens[i];
                if (t.Used || (now - t.At).TotalSeconds > GatherTokenSeconds || (now - t.At).TotalSeconds < -2) continue;
                if (near is not DateTime n) { best = i; break; }
                if (best < 0 || Math.Abs((t.At - n).TotalSeconds) < Math.Abs((_gatherTokens[best].At - n).TotalSeconds)) best = i;
            }
            if (best < 0) return false;
            _gatherTokens[best] = _gatherTokens[best] with { Used = true };
            return true;
        }
    }

    /// <summary>Whether an unclaimed successful gather of the last few seconds is there to claim (TakeGatherToken's rule), without claiming it.</summary>
    bool HasGatherToken(DateTime now)
    {
        lock (_gatherTokens) return _gatherTokens.Any(t => !t.Used && (now - t.At).TotalSeconds <= GatherTokenSeconds && (now - t.At).TotalSeconds >= -2);
    }

    /// <summary>Whether a gathering bar race finished on Success more than a second after <paramref name="since"/> (the next gather's).</summary>
    bool GatherRaceAfter(DateTime since)
    {
        lock (_gatherTokens) return _gatherTokens.Any(t => (t.At - since).TotalSeconds > 1);
    }

    bool IsGatherMaterial(long id)
    {
        _gatherNames ??= GatheringCatalog.All.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _gatherNames.Contains(_items.NameOf(id));
    }

    bool IsGatherName(string name)
    {
        _gatherNames ??= GatheringCatalog.All.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _gatherNames.Contains(name.Trim());
    }

    // ---- the gathering panel's item line: which item is being gathered (2026-10-24) ----
    // The bar race says a gather finished on Success; it doesn't say what. The panel's own lines name the node ("Aria |
    // Profes | Success", "Orich | Proficiency | Orichalcum Ore | Success"), so a gathering material the panel didn't name
    // isn't this gather's. Its "Success" and "Fail" are the bars' fixed labels, on every panel: never an outcome.
    (string Item, DateTime At) _panelItem = ("", DateTime.MinValue);
    public const double PanelItemSeconds = 15;

    /// <summary>A gathering material's base name, its tier aside ("Fresh Aria" → "aria", "Fine Orichalcum Ore" → "orichalcum ore").</summary>
    internal static string GatherBase(string name) =>
        Regex.Replace(name.Trim(), @"^(?:fine|pure|radiant|fresh)\s+", "", RegexOptions.IgnoreCase).ToLowerInvariant();

    /// <summary>The gathering material the panel's lines name, by its base name ("" when none is read).</summary>
    internal static string PanelItemOf(IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            var t = Regex.Replace(l.ToLowerInvariant(), @"x\d+\s*$", "");
            t = Regex.Replace(t, "[^a-z]", "");
            if (t.Length < 4) continue;
            // nodes only: a gemstone rides along with ore and is never what the panel is gathering
            foreach (var g in GatheringCatalog.All.Where(x => x.IsNode).Select(x => GatherBase(x.Name)).Distinct())
            {
                var whole = g.Replace(" ", ""); var first = g.Split(' ')[0];
                // the line is the name, holds it, or is its start cut short ("Orich" for Orichalcum)
                if (t == whole || t == first || (first.Length >= 4 && t.Contains(first)) || (t.Length >= 5 && first.StartsWith(t))) return g;
            }
        }
        return "";
    }

    /// <summary>False when the panel named another gathering material in the last few seconds: then this row isn't that gather's.</summary>
    bool PanelAgrees(string itemName, DateTime now)
    {
        if (_panelItem.Item.Length == 0 || (now - _panelItem.At).TotalSeconds > PanelItemSeconds) return true;
        var b = GatherBase(itemName);
        return b == _panelItem.Item || b.StartsWith(_panelItem.Item + " ") || _panelItem.Item.StartsWith(b + " ");
    }

    /// <summary>Whether a gathering bar race stands behind a loot list row of this item now (the cross-check's question).</summary>
    bool GatherWitnessFor(string itemName, DateTime now) =>
        IsGatherName(itemName) && PanelAgrees(itemName, now) && HasGatherToken(now);

    /// <summary>
    /// Counts one event where it belongs and says where that was, as the activity's label ("Event · Hidden Lugi (Shugo
    /// Festival)", "Farming · Eastern Cantas Valley", "World boss · Bloodfang"): the stamp each pickup carries.
    /// <para>Inside a run (the minimap names an instance, or names no zone on the list while a run is open) everything is
    /// the run's. Just out of one, InstanceLog.Route decides: what looks like its rewards is the run's, loose Kina and kills
    /// are the open world's and close it. Everywhere else it is farming.</para>
    /// </summary>
    internal string Count(GameEvent ev)
    {
        // a move held long enough is made before this count lands (the zone is read only every few seconds)
        if (_placeNext != null) SteadyDue(null, ev.Time);
        // a "(Bound)" item line, a reward out of a run or a bound pickup inside one: the item came bound (the table's witness)
        if (ev is RewardReceived or ItemAcquired { Bound: true })
        {
            _boundLines.Add((ev.Time, Unbound(ev is RewardReceived bl ? bl.Name : _items.NameOf(((ItemAcquired)ev).ItemId))));
            if (_boundLines.Count > 50) _boundLines.RemoveRange(0, _boundLines.Count - 50);
        }
        // a gathering result or failure line for the attempt tally (GatherAttempts)
        bool gathered = GatherSeen(ev);
        // a chat line for a gathering material claims the gathering bar's success, so the loot list can't count it again
        if (ev is ItemAcquired cg0 && !ev.Via.Contains("loot list") && IsGatherMaterial(cg0.ItemId)) TakeGatherToken(ev.Time, "the chat");
        // what a kill or a gather looks like, for telling a box's contents in the loot list from a drop
        if (ev is MobKilled or EnemySoul or XpGained || ev is CurrencyGained { Enemy.Length: > 0 } || (ev is CurrencyGained cg && cg.Name.EndsWith("Soul Points", StringComparison.OrdinalIgnoreCase)) || ev is KinahChanged { Bound: false, Delta: > 0 })
        { _lastKillAt = ev.Time; Witness(ev.Time); _repeats.Kill(ev.Time, ev.GetType().Name); }
        if (ev is PetCrystal) Witness(ev.Time);
        if (ev is GatherFailed) { _lastGatherAt = ev.Time; Witness(ev.Time); }
        else if (ev is ItemAcquired ga)
        {
            _gatherNames ??= GatheringCatalog.All.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_gatherNames.Contains(_items.NameOf(ga.ItemId))) { _lastGatherAt = ev.Time; Witness(ev.Time); }
        }
        if (ev is not CraftResult && BossTakes(ev)) return _boss is { } b ? $"World boss · {b}" : "World boss";
        // dated inside a run that "Left … Dungeon room." closed already (a line the vote or the rare gate let through after it:
        // 2026-10-24, the cube's Divine Canyon Cloak of 14:12:48 after the 14:12:53 line): that run's, which counts nothing from
        // the chat; never farming
        if (ev is not CraftResult && Instances.LeftRunOf(ev.Time) is { } leftRun)
        {
            CrashLog.Note($"{Describe(ev)}: dated {ev.Time.ToLocalTime():HH:mm:ss}, inside the {leftRun.Zone} run before its room was left: that run's, not counted, not farming");
            return new Activity(leftRun.Kind == "Event" ? ActivityKind.Event : ActivityKind.Expedition, leftRun.Zone).Label;
        }
        var kind = ZoneLocator.KindOf(Zone);
        // after "Left … Dungeon room." the minimap may name the expedition for minutes with no run open (InstanceLog.HeldHere):
        // what lands then is inside with no run, counted nowhere, as ever (2026-10-24 14:13:12, 10,000 Kina (Bound) 19 s after
        // the line; 14:15:57, an achievement's 9,000; none of it farming)
        bool inside = kind != null && kind != ZoneLocator.Ignored;
        // out of an event already (its rewards came, then the open world's Kina or a kill), the minimap a read behind
        if (inside && kind == "Event" && Instances.OutAfterRewards(ev))
        {
            inside = false; kind = null;
            Engine.SetZone(SessionEngine.UnknownZone); Secondary?.SetZone(SessionEngine.UnknownZone); foreach (var v in Views()) v.SetZone(SessionEngine.UnknownZone);
            _zoneAt = DateTime.MinValue;
        }
        if (!inside && kind == null && Instances.Current is { } run && run.Kind != InstanceLog.WorldBoss && ev is not CraftResult)
        {
            // an inner area the list lacks (Unknown zone), or no zone read yet, while a run is open: the run's. So is everything
            // while the game itself says the player is in the event, whatever zone the minimap was last read as (2026-12-22
            // 16:06: "Zumion Village" stood all through a Shugo Festival, and its 15 gear, 3,150 Enhance Stones and 225
            // Centuryroot Tokens counted as farming there as well as in the run)
            if (!run.Leaving && (Zone == null || Zone == SessionEngine.UnknownZone || Instances.InsideByGame)) inside = true;
            // just out of it: its rewards may still be landing
            else if (run.Leaving) inside = Instances.Route(ev, _batch, Target.RewardOpen(ev.Time)) == RunRoute.Run;
        }
        // a gather the panel or its bar just produced inside an open run is that run's loot, counted at once (its reward picture
        // never shows it): the dungeon's, not the zone you return to (Steven, 2026-11-11). With no run open, in a zone the minimap
        // calls an instance, it is gathering, as before (2026-10-24 15:21: Odyle gathered in Auldor's Sanctum)
        if (inside && gathered)
        {
            if (ev is ItemAcquired ga && Instances.Gathered(ga))
            {
                var gwhere = RunWhere();
                CrashLog.Note($"{_items.NameOf(ga.ItemId)} x{ga.Count}: gathered inside the run, counted as its loot, not farming's");
                Landed?.Invoke(ev, gwhere);
                return gwhere;
            }
            inside = false; CrashLog.Note($"{_items.NameOf(((ItemAcquired)ev).ItemId)}: gathered here, counted with gathering, not the run's loot");
        }
        // a reward screen that isn't the run's own over it (the Daeva Pass's level reward, attendance, an achievement, a shop,
        // the mail): what lands with it is that screen's reward, never the run's, and never says the run's rewards came in
        // (2026-10-29 13:02:27: the Daeva Pass level reward in Defend Shugo Merchants' lobby marked the run paid, so 20 s of
        // the lobby were kept as "event rewards" and read again as its cards: Abyss Points 1,100 became 780)
        // A line the settle counts is dated when the chat's garbling began, which can be the moment that screen covered it:
        // the screen, read a second later, still counts for it (Steven, 2026-11-11 09:34:28: the Daeva Pass Level Reward's
        // "Acquired Unknown Fissure Challenge Ticket (Bound) x2." filed as Accursed Sword's loot, its x1 line set aside)
        // A gather the gathering panel or its bar just produced stays a gather (the replay of 2026-11-11 16:24:17: an Orichalcum
        // Ore x2 the bar had made, read as the Daeva Pass window opened)
        if (inside && ev is not CraftResult && (Target.RewardOpen(ev.Time) || _settleSpan is { } sp && Target.RewardOpenedIn(sp.From, sp.To)) && NotTheRunsScreen(Target.RewardTitle)
            && !(ev is ItemAcquired gpi && GatherVouched(gpi.ItemId, gpi.Time)))
        {
            inside = false;
            CrashLog.NoteBurst($"{Describe(ev)}: the {Target.RewardTitle} screen's reward, not the run's");
            // and filed as that screen's reward, as out in the world: never farming's loot (the same morning, the x1 line went
            // to "Farming · Accursed Sword" as a bound drop and showed in LOOT; a day's replay had the pass's Shop Coin x5,000 and
            // Life Crystals in farming's loot too). Items only: loose Kina with the window open came with kills (the Abyss's
            // Rank Point lines, 2026-11-10 16:51) and goes where it went before
            if (ev is ItemAcquired) ev = _parser.AsReward(ev);
        }
        if (inside)
        {
            // the reward table's coin slot, read first, then the same Kina in the chat: once
            if (ev is KinahChanged { Delta: > 0 } dup && _gridKina.FindIndex(g => (ev.Time - g.At).TotalSeconds is >= 0 and <= 90 && g.Amount == dup.Delta) is int gi and >= 0)
            {
                _gridKina.RemoveAt(gi);
                CrashLog.Note($"{dup.Delta:N0} Kina in the chat was the reward table's, already counted");
                return RunWhere();
            }
            var where = RunWhere();
            Instances.Loot(ev, _batch);
            Landed?.Invoke(ev, where);
            // kept a while, so the reward table read after it doesn't count the same items again
            if (ev is ItemAcquired ra) _runPickups.Add((ev.Time, Unbound(_items.NameOf(ra.ItemId)), ra.Count, IsAssumed(ev), IsCountSettle(ev), ra.Bound));
            // a reward line is an item line whose "(Bound)" made it a reward (ChatParser): bound, whatever the name reads
            else if (ev is RewardReceived rr) _runPickups.Add((ev.Time, Unbound(rr.Name), rr.Count, IsAssumed(ev), IsCountSettle(ev), true));
            else if (ev is KinahChanged { Delta: > 0 } rk) _runPickups.Add((ev.Time, "Kina", (int)Math.Min(rk.Delta, int.MaxValue), false, false, rk.Bound));
            if (_runPickups.Count > 60) _runPickups.RemoveAt(0);
            return where;
        }
        // a farming sign: the activity is farming in this zone for a while
        bool farmSign = ev is MobKilled or EnemySoul or GatherFailed or XpGained or CurrencyGained or ItemAcquired { Bound: false } or KinahChanged { Bound: false, Delta: > 0 } && kind != ZoneLocator.Ignored && !ZoneLocator.IsBase(Zone);
        // back from a break: the overall count, which goes on across zones, starts over with this line (Steven, 2026-11-11:
        // "stay active and stop resetting the timer until you've taken a break")
        if (farmSign && AllView != null && _farmSignAt is { } lastFarm && (ev.Time - lastFarm).TotalMinutes >= BreakMinutes)
        {
            CrashLog.Note($"back from a break: nothing farmed since {lastFarm.ToLocalTime():HH:mm:ss} ({(ev.Time - lastFarm).TotalMinutes:0} min), so the overall count starts over");
            OverallRestart?.Invoke(ev.Time);
        }
        Engine.Apply(ev); Secondary?.Apply(ev); foreach (var v in Views()) v.Apply(ev);
        if (farmSign) { _farmAt = ev.Time; if (_farmSignAt is not { } fs || ev.Time > fs) _farmSignAt = ev.Time; }
        UpdateDoing(ev.Time);
        var label = FarmWhere(ev);
        Landed?.Invoke(ev, label);
        return label;
    }

    /// <summary>
    /// Whether a reward screen's title is one that pays for something other than the run (0.8.62): the Daeva Pass and its
    /// level rewards, attendance, an achievement, a shop or the mail. A run's own screens (its reward table, an event's cards)
    /// are none of these.
    /// </summary>
    internal static bool NotTheRunsScreen(string title) =>
        title.Length > 0 && Regex.IsMatch(ChatParser.StripAccents(title), @"\bpass\b|attendance|achiev|\bshop\b|\bstore\b|\bmail\b|login|check-?in", RegexOptions.IgnoreCase);

    /// <summary>The open run as an activity label, for a pickup that went to it.</summary>
    string RunWhere()
    {
        if (Instances.Current is not { } r) return "Event or expedition";
        var kind = r.Kind switch { "Event" => ActivityKind.Event, "Arena" => ActivityKind.Arena, "Legion" => ActivityKind.Legion, InstanceLog.WorldBoss => ActivityKind.WorldBoss, _ => ActivityKind.Expedition };
        return new Activity(kind, r.Zone, r.Event, r.Family, Leaving: r.Leaving).Label;
    }

    /// <summary>Where a pickup that didn't go to a run landed: farming in the zone, a reward screen, crafting, a base.</summary>
    string FarmWhere(GameEvent ev)
    {
        var a = Doing.Current;
        // only a craft from the panel is Crafting; a pickup while crafting is what it is (a drop, a town pickup), never a craft
        if (ev is CraftResult) return "Crafting";
        if (a.Kind == ActivityKind.Crafting) return ZoneLocator.IsBase(Zone) ? $"Town · {Zone}" : $"Farming · {Zone ?? "no zone"}";
        if (ev is RewardReceived or KinahChanged { Bound: true }) return a.Kind == ActivityKind.RewardScreen ? a.Label : $"Reward · {Zone ?? "no zone"}";
        if (a.Kind is ActivityKind.RewardScreen or ActivityKind.Market or ActivityKind.Town) return a.Label;
        return $"Farming · {Zone ?? "no zone"}";
    }

    /// <summary>For replay: each counted event and where it landed ("run: Shugo Festival", "farming: Eastern Cantas Valley").</summary>
    internal Action<GameEvent, string>? Landed;

    // ---- the audit: how the count holds up, once a minute in reads.log ----
    // The quest tracker's "Defeat … (n/20)" lines count kills of quest enemies exactly, so where every enemy fought is a
    // quest enemy, the kills counted should rise as fast as the counter. Pass times say how often the screen is read.
    int _passes; double _passMs; DateTime _auditAt = DateTime.UtcNow; int _auditKills = -1, _questSteps, _auditAdded, _auditDups;
    /// <summary>Kills counted in the engines Rotate handed back (the finished chunks).</summary>
    int _killsRotated;
    /// <summary>Kills counted since this session began: the finished chunks' and the current engine's.</summary>
    internal int KillsSoFar => Volatile.Read(ref _killsRotated) + Engine.Totals().Kills;
    readonly Dictionary<int, int> _questMax = new();
    /// <summary>A new quest number seen once, waiting for the next read to agree (and when it was first seen).</summary>
    readonly Dictionary<int, (int N, DateTime At)> _questPending = new();
    /// <summary>Steps of the quest tracker's kill counters seen since the start: kills of quest enemies, counted by the game.</summary>
    public int QuestStepsTotal { get; private set; }
    /// <summary>For the accuracy meter: in the minutes the quest counter moved, the kills it counted and the kills the tracker counted.</summary>
    public int QuestKillsGame { get; private set; }
    public int QuestKillsCounted { get; private set; }
    internal void QuestCounter(IReadOnlyList<string> lines, DateTime? at = null)
    {
        var t = at ?? DateTime.UtcNow;
        var best = new Dictionary<int, int>();
        for (int i = 0; i < lines.Count; i++)
        {
            var m = System.Text.RegularExpressions.Regex.Match(lines[i], @"\((\d{1,3})\s*/\s*(\d{1,3})\)\s*$");
            if (!m.Success) continue;
            // the counter line, or its wrapped half, follows a "Defeat …" line
            bool quest = lines[i].Contains("Defeat", StringComparison.OrdinalIgnoreCase) || (i > 0 && lines[i - 1].Contains("Defeat", StringComparison.OrdinalIgnoreCase));
            if (!quest) continue;
            int n = int.Parse(m.Groups[1].Value), of = int.Parse(m.Groups[2].Value);
            if (n > of || of < 2) continue;
            best[of] = Math.Max(best.GetValueOrDefault(of), n);
        }
        foreach (var (of, n) in best)
        {
            bool known = _questMax.TryGetValue(of, out var was);
            if (known && n > was && n - was <= 5)
            {
                // two reads agree on the new number before it counts: one misread "(24/25)" is not three kills
                if (!(_questPending.TryGetValue(of, out var p) && p.N == n)) { _questPending[of] = (n, t); continue; }
                _questPending.Remove(of);
                int steps = n - was;
                _questSteps += steps; QuestStepsTotal += steps;
                // each step is a kill the game counted: evidence for the kill count, joining the kill its Kinah or Soul
                // line showed, or a kill of its own when those were lost (Steven, 2026-10-23: 25 kills counted as 20)
                for (int s = 0; s < steps; s++) foreach (var e in new[] { Engine, Secondary }.Concat(Views())) e?.QuestStep(p.At);
                Witness(p.At);
            }
            else _questPending.Remove(of);
            if (!known || n > was || n < was - 3) _questMax[of] = n;
        }
    }
    /// <summary>Where each pass's time went, region by region, for the audit line (PassTimes).</summary>
    public PassTimes Times { get; } = new();
    double _decoderMsAt;
    int _chatSameAt, _chatReadsAt; ScreenReader? _chatCounted;
    /// <summary>The audit's note on chat reads whose pixels hadn't changed and so weren't recognized again (ocr.chat_skip_same).</summary>
    string ChatSameNote()
    {
        if (_reader is not { } r) return "";
        if (!ReferenceEquals(r, _chatCounted)) { _chatCounted = r; _chatSameAt = 0; _chatReadsAt = 0; }   // a new reader since the last line
        int same = r.SameSkips - _chatSameAt, reads = r.CaptureReads - _chatReadsAt;
        _chatSameAt = r.SameSkips; _chatReadsAt = r.CaptureReads;
        return $", {same} of {reads} reads unchanged and not recognized again";
    }

    /// <summary>One pass's time into the audit (the read loop; tests).</summary>
    internal void NotePass(double ms) { _passes++; _passMs += ms; }
    /// <summary>A pass of the read loop: into the audit, and into the meter's health numbers with whether the screen was the backup.</summary>
    internal void LivePass(double ms, bool backup) { NotePass(ms); MeterHealth.Pass(ms, backup); }

    /// <summary>
    /// The once-a-minute audit line. Written every minute the game was read (2026-10-24: it was written only in minutes
    /// with a kill or a quest step, so a run of events, the arena or a market stop left no audit and no pass times at all,
    /// 12:47 to 13:08), and from passes that read the game without its chat too.
    /// </summary>
    internal void Audit(DateTime? at = null)
    {
        var now = at ?? DateTime.UtcNow;
        if (_auditKills < 0) { _auditKills = KillsSoFar; _auditAdded = _cross.Added; _auditDups = _cross.Duplicates; }
        if ((now - _auditAt).TotalSeconds < 60) return;
        var sameNote = ChatSameNote() + ListSameNote();
        // the decoder runs on its own thread: its time over the minute goes in at the same per-pass rate
        double dec = NameDecoder.TotalMs; Times.Add("decoder", dec - _decoderMsAt); _decoderMsAt = dec;
        SaveColours();
        ReportLayout();   // the text size is known by now: the layout's key gets it
        // kills since the session began, across the 15-minute chunks (Rotate): the engine's own total starts over at each
        // chunk, and the audit subtracting it read "kills counted +-234" at 14:56 on 2026-10-25 (an audit artefact; the
        // kills went with their chunk). An unexplained drop counts from zero, never below
        int kills = KillsSoFar;
        if (kills < _auditKills) _auditKills = 0;
        // the minutes when the quest counter moved: what the game counted against what the tracker counted, for the meter
        if (_questSteps > 0 && kills >= _auditKills) { QuestKillsGame += _questSteps; QuestKillsCounted += kills - _auditKills; }
        if (_passes > 0)
            CrashLog.Note($"audit: last {(now - _auditAt).TotalSeconds:0} s · kills counted +{kills - _auditKills} · quest counter +{_questSteps} · from the loot list +{_cross.Added - _auditAdded} · chat repeats skipped {_cross.Duplicates - _auditDups} · Kinah counter agreed {_balanceCheck.Agreed}×, over {_balanceCheck.Over:N0}, under {_balanceCheck.Under:N0} so far · {PassTimes.AuditPart(_passes, _passMs, Times)}{(_idlePasses > 0 ? $", {_idlePasses} of them idle (the scene alone: nothing on screen to pick up)" : "")}{(_screenBackup ? ", the screen as the game reader's backup" : "")}{GameEnemiesAudit()} · names settled by colour {_parser.ColourPicks}, by loot table {_parser.TablePicks}, guesses no table backs {_parser.HeldUnlisted}, by a candidate set {_parser.ContextPicks}, refused as on no nearby table {_parser.Refused + _cross.Refused}, loot list rows named by icon {IconNamed} · chat read at {_reader?.Factor ?? 0:0.##}x{sameNote} · {AccuracyScore.AuditClause(AccuracySummary())}");
        _auditAt = now; _auditKills = kills; _questSteps = 0; _passes = 0; _passMs = 0; _idlePasses = 0; Times.Reset(); _auditAdded = _cross.Added; _auditDups = _cross.Duplicates;
    }

    /// <summary>One pickup as counted, for the recent pickups strip: when, what, and how it was read.</summary>
    /// <param name="Where">The activity it landed in ("Event · Hidden Lugi (Shugo Festival)", "Farming · Eastern Cantas Valley").</param>
    public sealed record Pickup(DateTime At, string What, string Via, bool Unconfirmed, string Where = "");
    readonly List<Pickup> _pickups = new();
    /// <summary>The last pickups counted, newest first: items and Kinah only, rewards and bound Kinah left out.</summary>
    public List<Pickup> RecentPickups(int n) { lock (_pickups) return _pickups.TakeLast(n).Reverse().ToList(); }
    /// <summary>
    /// A reward screen's coin fed as <see cref="Feed"/> does, with what backed it for the accuracy score (0.8.60): "counter"
    /// when the Kinah counter rose by it, "picture" when only the screen's picture did (no chat line the counter could have
    /// confirmed, so it stays out of the run's Kina share instead of counting against it).
    /// </summary>
    void FeedWitnessed(GameEvent ev, string where, string witness)
    {
        var was = _scoreWitness; _scoreWitness = witness;
        try { Feed(ev, where); } finally { _scoreWitness = was; }
    }

    void Feed(GameEvent ev, string where = "")
    {
        // Kina is money, never an item: a loot list row the icon named Kina, its amount cut off ("Vana" read as "Kina x1"),
        // landed in Drops from kills (Steven, 2026-10-23 16:17). The amount is unknown, so nothing counts from it
        if (ev is ItemAcquired km && PickupCheck.IsKina(_items.NameOf(km.ItemId)))
        {
            CrashLog.Note($"Kina x{km.Count} as an item ({ev.Via}): Kina is money, not a drop, and its amount wasn't read; not counted");
            return;
        }
        // Abyss Points in the Abyss's zones are counted like Kinah (SessionEngine.AbyssPoints) and show in the feed and the last
        // pickups; they take no part in the loot-list and Kina cross-checks, which know nothing of them
        if (ev is CurrencyGained { Amount: > 0 } ap && SessionEngine.IsAbyssPoints(ap.Name))
        {
            if (!ZoneLocator.IsAbyss(Engine.Zone)) return;
            var apText = $"Abyss Points ×{ap.Amount:N0}";
            Report.Counted(ev.Time, apText, ev.Via, where);
            lock (_pickups) { _pickups.Add(new Pickup(ev.Time, apText, ev.Via, ev.Unconfirmed, where)); if (_pickups.Count > 50) _pickups.RemoveRange(0, _pickups.Count - 50); }
            Live.Add(new FeedLine(ev.Time, LiveFeed.TabOf(where), "item", "Abyss Points", ap.Amount, Via: ev.Via, Where: where, ItemId: _items.IdOf("Abyss Points")));
            return;
        }
        string? what = ev switch
        {
            ItemAcquired a => $"{_items.NameOf(a.ItemId)} ×{a.Count}" + (a.Bound ? " (bound)" : ""),
            KinahChanged { Bound: false, Delta: > 0 } k => $"{k.Delta:N0} Kinah",
            _ => null,
        };
        if (what == null) return;
        Accuracy.Add("pickups");
        Score.Counted(ev.Time, what, ev is KinahChanged, _cross.KeyOf(ev), _scoreWitness, ev is KinahChanged && KinaWitnessOn(ev.Time));
        Report.Counted(ev.Time, what, ev.Via, where);
        lock (_pickups) { _pickups.Add(new Pickup(ev.Time, what, ev.Via, ev.Unconfirmed, where)); if (_pickups.Count > 50) _pickups.RemoveRange(0, _pickups.Count - 50); }
        // the live feed at the top of each tab (0.8.30): the same pickup, on the tab its activity belongs to; Kinah with the enemy it was credited to
        Live.Add(ev is ItemAcquired li
            ? new FeedLine(ev.Time, LiveFeed.TabOf(where), "item", _items.NameOf(li.ItemId), li.Count, Via: ev.Via, Where: where, ItemId: li.ItemId, Bound: li.Bound)
            : new FeedLine(ev.Time, LiveFeed.TabOf(where), "kinah", "", ((KinahChanged)ev).Delta, Engine.CreditedTo(ev.Time, ((KinahChanged)ev).Delta) ?? "", Via: ev.Via, Where: where));
    }

    /// <summary>What was counted lately, by tab, for the live feed at the top of each tab (Session/LiveFeed.cs).</summary>
    public LiveFeed Live { get; } = new();

    /// <summary>The chat and the loot list beside the character, checked against each other: see <see cref="LootCrossCheck"/>.</summary>
    readonly LootCrossCheck _cross;
    public LootCrossCheck CrossCheck => _cross;

    /// <summary>
    /// One read of the loot list beside the character, every pass while the game is in view. Its rows wait for the chat;
    /// a row the chat never matched is counted from the list, through the same rules as a chat line (reward screens too).
    /// </summary>
    /// <summary>One read of the loot list beside the character, started before the chat read so the two run side by side. Null when it can't be read.</summary>
    async Task<(List<OcrLineBox> Lines, System.Drawing.Bitmap Raw, System.Drawing.Point Origin)?> LootReadAsync()
    {
        if (GameRect is not { } g) return null;
        var region = LootPopup.Region(g);
        System.Drawing.Bitmap? raw = null;
        try
        {
            if (Cover(region) != null) return null;   // something over it: nothing read, nothing added
            // the picture is kept for the read's rows' icons (PopupIcons); the caller disposes it
            raw = ScreenReader.Capture(region);
            // the same boosted pixels as the last recognized read: its lines stand, and every row is still measured on this
            // picture (ocr.list_skip_same; recognized again every 2 s and after the chat, target or Kinah counter changed)
            if (Update.RemoteConfig.Current.ListSkipSame)
                return (await ScreenReader.ReadBoxesAsync(raw, region.Location, 3, _listSame, DateTime.UtcNow, ScreenChangedAt), raw, region.Location);
            _listSame.Forget();
            return (await ScreenReader.ReadBoxesAsync(raw, region.Location, 3, boost: true), raw, region.Location);
        }
        catch (Exception ex) { raw?.Dispose(); CrashLog.Write("loot list", ex); return null; }
    }

    /// <summary>Loot list rows named by their icon (PopupIcons), for the audit line.</summary>
    public int IconNamed { get; private set; }

    // ---- the loot list's unchanged check (ocr.list_skip_same, 2026-10-26) ----
    /// <summary>The last recognized loot list read and its fingerprint (live captures).</summary>
    readonly SameBand<OcrLineBox> _listSame = new();
    /// <summary>The same check over a replay's list reads that carry a fingerprint ("p"), standing on their LootLines.</summary>
    readonly SameBand<LootLine> _traceSame = new();
    long _screenChangedTicks = DateTime.MinValue.Ticks;
    List<string> _chatSeen = new();
    string? _targetSeen; long _balanceSeen = -1;

    /// <summary>When a reader last saw the screen change (new chat lines, another target, the Kinah counter moved).</summary>
    internal DateTime ScreenChangedAt => new(Interlocked.Read(ref _screenChangedTicks), DateTimeKind.Utc);

    /// <summary>A reader saw the screen change at <paramref name="at"/>: the next loot list capture is recognized whatever its pixels.</summary>
    internal void ScreenChanged(DateTime at)
    {
        long t = at.ToUniversalTime().Ticks, was;
        do { was = Interlocked.Read(ref _screenChangedTicks); if (t <= was) return; }
        while (Interlocked.CompareExchange(ref _screenChangedTicks, t, was) != was);
    }

    /// <summary>A chat read's lines: a change from the last read's is a change on screen.</summary>
    void ChatSeen(List<string> lines, DateTime at)
    {
        if (lines.SequenceEqual(_chatSeen)) return;
        _chatSeen = new List<string>(lines);
        ScreenChanged(at);
    }

    /// <summary>
    /// A replay's loot list read with its band's fingerprint (<paramref name="print"/>): what the live read does with
    /// ocr.list_skip_same, on the trace's lines. The same fingerprint as the last recognized read, under 2 s after it and
    /// with no change on screen since, stands on that read's lines; any other is "recognized" (its own lines kept).
    /// </summary>
    internal List<LootLine> TraceListRead(string print, List<LootLine> lines, DateTime at)
    {
        if (!Update.RemoteConfig.Current.ListSkipSame) { _traceSame.Forget(); return lines; }
        ulong h = 14695981039346656037;
        foreach (char ch in print) { h ^= ch; h *= 1099511628211; }
        if (_traceSame.Same(h, default, default, 0, at, ScreenChangedAt) is { } kept) return kept;
        _traceSame.Recognized(h, default, default, 0, at, lines);
        return lines;
    }

    /// <summary>A replay's target bar text: another one than the last is a change on screen, as live (TargetDueAsync).</summary>
    internal void TraceTarget(string text, DateTime at)
    {
        if (text == _targetSeen) return;
        _targetSeen = text; ScreenChanged(at);
    }

    /// <summary>Loot list captures, and those of them not recognized again as unchanged, since the start (live and replay).</summary>
    internal int ListSameReads => _listSame.Reads + _traceSame.Reads;
    internal int ListSameSkips => _listSame.Skips + _traceSame.Skips;
    int _listSameAt, _listReadsAt, _craftPassesAt, _craftLooksAt;

    /// <summary>The audit's note on loot list reads not recognized again (ocr.list_skip_same) and the crafting panel's looks (ocr.craft_probe_slow).</summary>
    string ListSameNote()
    {
        int same = ListSameSkips - _listSameAt, reads = ListSameReads - _listReadsAt;
        int passes = _probeCadence.Passes - _craftPassesAt, looks = _probeCadence.Looks - _craftLooksAt;
        _listSameAt = ListSameSkips; _listReadsAt = ListSameReads; _craftPassesAt = _probeCadence.Passes; _craftLooksAt = _probeCadence.Looks;
        return (reads > 0 ? $" · loot list {same} of {reads} reads unchanged and not recognized again" : "")
            + (looks < passes ? $" · crafting panel looked for on {looks} of {passes} passes" : "");
    }

    /// <summary>One loot list picture read and counted the way a live pass does it (text, icons, the rare drops' second read): replays and the replay bank.</summary>
    internal async Task ReplayListFrameAsync(System.Drawing.Bitmap raw, System.Drawing.Point origin, DateTime t)
    {
        // with the live read's unchanged check (ocr.list_skip_same): a picture the same as the last recognized one stands on its lines
        var lines = Update.RemoteConfig.Current.ListSkipSame
            ? await ScreenReader.ReadBoxesAsync(raw, origin, 3, _listSame, t, ScreenChangedAt)
            : await ScreenReader.ReadBoxesAsync(raw, origin, 3, boost: true);
        // through the scene gate as a live pass is: a bank picture is a crop, never a whole frame, so nothing is gated
        await LootGated((lines, (System.Drawing.Bitmap)raw.Clone(), origin), Verdict("loot_list"), t);   // disposes its picture
    }

    static Task<(List<OcrLineBox>, System.Drawing.Bitmap, System.Drawing.Point)?> NoListRead() => Task.FromResult<(List<OcrLineBox>, System.Drawing.Bitmap, System.Drawing.Point)?>(null);

    /// <summary>
    /// One loot list read under the scene gate: counted (Run), measured and held without its picture (Hold: the scene is
    /// Unknown; a rare drop released from hold counts without its second read, tagged unconfirmed), or dropped (Skip).
    /// </summary>
    async Task LootGated((List<OcrLineBox> Lines, System.Drawing.Bitmap Raw, System.Drawing.Point Origin)? read, Gate gate, DateTime? at = null)
    {
        if (read is not { } r) return;
        if (gate == Gate.Run) { await LootProcess(read, at); return; }
        var now = at ?? DateTime.UtcNow;
        using (r.Raw) ListGated(gate == Gate.Hold ? LootMeasure(r, now) : new List<LootLine>(), now, gate);
    }

    /// <summary>A loot list read as lines, under the gate: what the live pass and the replay bank's text cases both go through.</summary>
    internal void ListGated(List<LootLine> lines, DateTime now, Gate gate)
    {
        GatherTick(now);
        if (gate == Gate.Run) { ProcessList(lines, now); return; }
        if (gate == Gate.Hold) { HoldRead("loot_list", now, null, lines); return; }
        _rows.Reset();   // not read in this scene: the rows start over, as the crafting panel's exclusion does
    }

    /// <summary>A chat read under the gate: counted (Run), held (Hold), or dropped (Skip: the chat box keeps its lines, so they count from the next read that shows them).</summary>
    internal void ChatGated(List<string> lines, DateTime now, Gate gate)
    {
        if (gate != Gate.Run) ChatSeen(lines, now);   // ProcessChat notes a counted read's lines itself
        GatherTick(now);
        if (gate == Gate.Run) { ProcessChat(lines, now); return; }
        if (gate == Gate.Hold && lines.Count > 0) HoldRead("chat", now, lines, null);   // an empty read has nothing to hold
    }

    async Task LootProcess((List<OcrLineBox> Lines, System.Drawing.Bitmap Raw, System.Drawing.Point Origin)? read, DateTime? at = null)
    {
        if (read is not { } r) return;
        var now = at ?? DateTime.UtcNow;
        using (r.Raw)
        {
            ProcessList(LootMeasure(r, now), now);
            // a rare drop only the list showed: this picture read again before it counts (RareGate)
            if (_rare.Waiting > 0) await ResolveRareAsync("list", r.Raw, r.Origin);
        }
    }

    /// <summary>A loot list picture's lines, each named by its icon where the text isn't an item, with its contrast and icon hash (LootRows).</summary>
    List<LootLine> LootMeasure((List<OcrLineBox> Lines, System.Drawing.Bitmap Raw, System.Drawing.Point Origin) r, DateTime now)
    {
        {
            var lines = r.Lines.Select(l => (l.Box.Top, l.Text)).ToList();
            // the list's picture for the miscount report, when it shows rows (at most once a second: the world moves behind it)
            if (ReportBuffer.Keeps("loot") && LootPopup.Rows(lines).Count > 0)
                try { Report.Picture("loot", r.Raw, r.Origin, now, minGapSeconds: 1); } catch (Exception ex) { CrashLog.Write("report picture", ex); }
            var looks = new PopupIcons.Look?[r.Lines.Count];
            if (_settings.Ocr.LootIcons && !Update.RemoteConfig.Current.Off("loot_icons") && r.Lines.Count > 0)
            {
                // a row whose text is cut off or garbled is named by the icon beside it, when one icon is clearly it and the
                // text doesn't clearly name another item (PopupIcons.Settle): one line per decision, with both candidates
                for (int i = 0; i < r.Lines.Count; i++)
                {
                    try
                    {
                        var look = PopupIcons.Name(_items, r.Raw, r.Origin, r.Lines[i]);
                        if (look.Verdict != null) looks[i] = look;
                        if (look.Unsure) { CrashLog.Note($"loot list: \"{r.Lines[i].Text}\": {look.Note}"); continue; }
                        if (look.Text == r.Lines[i].Text) continue;
                        lines[i] = (lines[i].Top, look.Text);
                        if (look.By != "text") IconNamed++;
                        CrashLog.Note($"loot list: \"{r.Lines[i].Text}\" read as \"{look.Text}\": {look.Note}");
                    }
                    catch (Exception ex) { CrashLog.Write("loot list icon", ex); }
                }
            }
            // how settled each line's text looks and its icon, measured on this picture: rows are tracked by them (LootRows)
            var measured = new List<LootLine>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                (double c, ulong h, double bg, double sp) = (-1, 0, -1, -1);
                try { (c, h, bg, sp) = LootRows.MeasureAll(r.Raw, r.Origin, r.Lines[i].Box); } catch (Exception ex) { CrashLog.Write("loot list contrast", ex); }
                // what the icon made of it, for the trace (so a replay settles it again) and for the row's vote (an unsure read doesn't vote)
                var lk = looks[i];
                measured.Add(new LootLine(lines[i].Top, lines[i].Text, c, h, bg, sp, r.Lines[i].Box.Left,
                    lk != null ? r.Lines[i].Text : "", lk?.Trace ?? "", lk?.Unsure == true));
            }
            // the name decoder's shadow read of the rows (logs only, counts nothing), on the picture while it is here
            if (NameDecoder.Present) try { ShadowListNames(r.Raw, r.Origin, r.Lines, lines, now); } catch (Exception ex) { CrashLog.Write("name decoder", ex); }
            LabelListPicture(r.Raw, r.Origin, r.Lines, lines, now);   // Help improve counting: name and icon crops only
            return measured;
        }
    }

    /// <summary>Loot list reads that reached the counting path (the scene tests: none while the gate skips the list).</summary>
    internal int ListReadsCounted { get; private set; }

    /// <summary>The loot list's rows as tracked objects (LootRows): a row is its place in the stack, its icon and its name, not its y or its text.</summary>
    readonly LootRows _rows;
    public LootRows Rows => _rows;
    /// <summary>Loot list rows that went before their text settled: unsure, logged, never counted.</summary>
    public int ListUnsure => _rows.Unsure;
    /// <summary>The replay bank's view of the loot list (set by it; null live): each tracked item row shown to the cross-check, by its last name.</summary>
    internal Dictionary<int, string>? ListRows { get; set; }

    /// <summary>Lines in the loot list's band that aren't rows (a nameplate, a zone's name, text over the world): dropped before LootRows.</summary>
    internal LootNotRow NotRow => _notRow ??= new LootNotRow(_items);
    LootNotRow? _notRow;
    /// <summary>Those drops as logged and counted (list_notrow): once per text per minute.</summary>
    public int ListNotRow => _notRow?.Logged ?? 0;

    /// <summary>
    /// The names on screen that the loot list's band can catch, for LootNotRow: the nameplates around the character, the
    /// target bar's name (an enemy on the list, or the last name-shaped read that isn't, 8 letters or more), the zone.
    /// </summary>
    void NoteScreenNames(DateTime now)
    {
        var nr = NotRow;
        foreach (var e in Engaged.Concat(GameEnemiesNow(now))) nr.See(e, now, LootNotRow.Plate);
        if (Target.Name is { } tn && (DateTime.UtcNow - Target.NameAt).TotalSeconds <= LootNotRow.NameSeconds) nr.See(tn, now, LootNotRow.Plate);
        if (Target.Unlisted.Count(char.IsLetter) >= 8 && (DateTime.UtcNow - Target.UnlistedAt).TotalSeconds <= LootNotRow.NameSeconds) nr.See(Target.Unlisted, now, LootNotRow.Plate);
        if (Zone is { } z && z != SessionEngine.UnknownZone) nr.See(z, now, LootNotRow.Zone);
        if (ZoneLocator.LastUnlisted is { } u && u.Count(char.IsLetter) >= 8) nr.See(u, now, LootNotRow.Zone);
    }

    // ---- a chat line the loot list already shows (2026-10-24) ----
    /// <summary>
    /// A new chat line waits for three reads or a second before it counts (ChatVoter), so a misread can be outvoted. When
    /// the loot list beside the character shows a row with its icon that means exactly the same pickup (the same Kinah
    /// amount, the same item and count; an "Obtained 2" line and two x1 rows of it in one read), the two reads agree and the
    /// line counts on the read it came in. Off with the remote "chat_fast" switch, or <see cref="FastChat"/> (replays).
    /// </summary>
    internal bool FastChat = true;
    bool FastChatOn => FastChat && !Update.RemoteConfig.Current.Off("chat_fast");
    /// <summary>How long a list row's pickup stands for this: a row is up 2.5 s, and its chat line comes 0.1 to 0.2 s before it.</summary>
    public const double ListKeySeconds = 4;
    readonly List<(string Key, DateTime At, int Read)> _listKeys = new();
    int _listKeyRead;

    /// <summary>The pickup a list row means, as the chat's lines are keyed (ChatParser.Meaning): "k:463", "i:raw leather x1"; null for a soul, an unknown name or Kinah under 10.</summary>
    string? ListKey(LootPopup.Row row)
    {
        if (row.IsKinah) return row.Amount >= LootCrossCheck.MinKinah ? "k:" + row.Amount : null;
        if (LootCrossCheck.SoulOf(row.Name) != null) return null;
        var name = Regex.Replace(row.Name, @"\s*\(bound\)\s*", " ", RegexOptions.IgnoreCase).Trim();
        bool was = Accuracy.Muted;
        Accuracy.Muted = true;   // asking the item list isn't a misread
        try { return name.Length >= 2 && _items.Knows(name) ? "i:" + _items.NameOf(_items.IdOf(name)).ToLowerInvariant() + "x" + row.Count : null; }
        finally { Accuracy.Muted = was; }
    }

    /// <summary>The pickups this list read shows on rows with an icon beside them, kept <see cref="ListKeySeconds"/>.</summary>
    void NoteListKeys(IEnumerable<LootLine> lines, DateTime now)
    {
        int read = ++_listKeyRead;
        foreach (var l in lines)
        {
            if (l.Icon <= 1 || (l.Spread >= 0 && l.Spread < LootNotRow.VouchSpread)) continue;
            if (LootPopup.Rows(new[] { (l.Top, l.Text) }).FirstOrDefault() is not { } row || ListKey(row) is not { } key) continue;
            _listKeys.Add((key, now, read));
        }
        _listKeys.RemoveAll(x => Math.Abs((now - x.At).TotalSeconds) > ListKeySeconds);
    }

    /// <summary>
    /// The count of the loot list's row for this item, read with its icon within <see cref="ListCountSeconds"/> of
    /// <paramref name="now"/> (the newest), for a chat line that lost its own (ChatParser.ListCount); null when none.
    /// </summary>
    int? ListCount(long id, DateTime now)
    {
        var prefix = "i:" + _items.NameOf(id).ToLowerInvariant() + "x";
        var hit = _listKeys.Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal) && Math.Abs((now - x.At).TotalSeconds) <= ListCountSeconds).OrderByDescending(x => x.At).FirstOrDefault();
        return hit.Key != null && int.TryParse(hit.Key[prefix.Length..], out var n) && n >= 1 ? n : null;
    }
    public const double ListCountSeconds = 3;

    /// <summary>Whether the list showed this pickup lately: the same key, or for "i:name x2" two "i:name x1" rows in one read.</summary>
    bool ListShows(string key, DateTime now)
    {
        if (key.Length == 0 || _listKeys.Count == 0) return false;
        var recent = _listKeys.Where(x => Math.Abs((now - x.At).TotalSeconds) <= ListKeySeconds).ToList();
        if (recent.Any(x => x.Key == key)) return true;
        int xi = key.LastIndexOf('x');
        if (!key.StartsWith("i:") || xi < 0 || !int.TryParse(key[(xi + 1)..], out var n) || n < 2) return false;
        var one = key[..xi] + "x1";
        return recent.Where(x => x.Key == one).GroupBy(x => x.Read).Any(g => g.Count() == n);
    }

    /// <summary>
    /// The loot list's picture of this pass, when its read is in before the chat's is counted: its rows with an icon are
    /// noted, so a chat line in this very read that the list shows needn't wait for the vote (live passes only).
    /// </summary>
    void PeekList(Task<(List<OcrLineBox> Lines, System.Drawing.Bitmap Raw, System.Drawing.Point Origin)?> list)
    {
        if (!FastChatOn || !list.IsCompletedSuccessfully || list.Result is not { } r) return;
        var lines = new List<LootLine>(r.Lines.Count);
        foreach (var l in r.Lines)
        {
            try { var m = LootRows.MeasureAll(r.Raw, r.Origin, l.Box); lines.Add(new LootLine(l.Box.Top, l.Text, m.Contrast, m.Icon, m.Background, m.Spread)); }
            catch (Exception ex) { CrashLog.Write("loot list peek", ex); }
        }
        NoteListKeys(lines, DateTime.UtcNow);
    }

    /// <summary>One read of the loot list as text only (a trace, a test): no contrast, no icons, every read counts.</summary>
    internal void ProcessList(List<(int Top, string Text)> lines, DateTime now) => ProcessList(lines.Select(l => new LootLine(l.Top, l.Text)).ToList(), now);

    /// <summary>
    /// One read of the loot list, checked against the chat, each line with its contrast and icon when the picture gave
    /// them. Also what replay feeds a recorded fight through.
    /// </summary>
    internal void ProcessList(List<LootLine> lines, DateTime now)
    {
        ListReadsCounted++;
        _ctxNow = now;
        GatherTick(now);
        // the Market's purchase dialog over the band ("Total Amount Due", with "Funds" and "Cancel"): the Market is open, even
        // when its listings never showed (Steven, 2026-11-06 11:32: Pure Odyle x7, x2 and x5 bought from the dialog came in a
        // burst two seconds after it and counted as rare drops; no Market scene that whole stretch)
        if (lines.Any(l => PickupCheck.IsMarketDialog(l.Text))) { MarketDialogAt = DateTime.UtcNow; MarketSeen(now, "its purchase dialog over the loot list"); }
        try
        {
            CommitHeld();   // anything a step without a picture left waiting (a replay) counts as read first
            // a shop or reward screen covers the place the loot list shows: nothing there is loot
            if (Target.RewardOpen(now)) { _rows.Reset(); return; }
            // a queue crafting under the crafting window: the list is read for its recipe's own pop-ups alone (HiddenCraftRows)
            if (HiddenCraftRows(lines, now)) return;
            // the crafting panel or window covers the place the loot list shows (its title read as a row, "Expert's Orichalcum
            // Cloak", 2026-10-23 21:17:53), and a craft's output is the panel's alone: nothing on the list is a pickup while
            // either is up, nor for the panel's tail after it goes. The queue's own pop-up with its count is read, for the
            // combo that makes two (PanelPopups)
            if (CraftView.CraftPanelActive(now) || TargetReader.CraftOpen(Target.CraftAt, now))
            {
                if (LootPopup.Rows(lines.Select(l => (l.Top, l.Text))).Count > 0 && (now - _craftListNoteAt).TotalSeconds > 30) { _craftListNoteAt = now; CrashLog.Note("loot list: no pickups while the crafting panel or window is up; the queue's own pop-ups alone are read, for their count"); }
                PanelPopups(lines, now);
                return;
            }
            // the scene still says Crafting but neither sign is fresh (the window left open past CraftHoldSeconds): nothing in
            // its band is a pickup, as the gate's skip had it before the list ran while crafting (0.9.17)
            if (Scene.Current == KinahLedger.Session.Scene.Crafting) { _rows.Reset(); return; }
            // the gathering panel ("Orichalcum · Proficiency · Orichalcum Ore x1 · Success") sits at the bottom of the band:
            // its lines are what is being gathered, never a pickup (Steven, 2026-10-23 11:28)
            var uncut = lines;
            // a line already known not to be a row (the player's title standing in the band, a nameplate) is no panel line
            // either: "Vangt | Sapphire Gemstone | Success" took the title for the panel's first line (2026-10-24 13:11)
            NoteScreenNames(now);
            if (GatherPanelCut(lines.Where(l => !NotRow.Ignorable(l, now)).Select(l => (l.Top, l.Text)).ToList(), now) is int cut) lines = lines.Where(l => l.Top < cut).ToList();
            // lines that aren't loot list rows at all (a nameplate or the zone's name standing in the band, text over the
            // world with no icon and no dark strip behind it, static text) go before they become rows (LootNotRow,
            // 2026-10-24); the trace keeps them, so a replay drops them the same way
            lines = NotRow.Filter(lines, now);
            NoteListKeys(lines, now);
            // the rows as read, for the trace (with each one's place and contrast, so a replay tracks them the same way).
            // The trace keeps the gathering panel's lines too, before the cut: a replay cuts them again, and can see which
            // item the panel named (2026-10-24: the panel's lines weren't kept, so a gathering miscount couldn't be replayed)
            var read = new List<(LootPopup.Row Row, LootLine Line)>();
            foreach (var l in lines.OrderBy(l => l.Top)) if (LootPopup.Rows(new[] { (l.Top, l.Text) }).FirstOrDefault() is { } rr) read.Add((rr, l));
            var readAll = new List<(LootPopup.Row Row, LootLine Line)>();
            foreach (var l in uncut.OrderBy(l => l.Top)) if (LootPopup.Rows(new[] { (l.Top, l.Text) }).FirstOrDefault() is { } rr) readAll.Add((rr, l));
            if (read.Count > 0) _lastActivity = DateTime.UtcNow;
            if (read.Count > 0 && !_lootSeen) { _lootSeen = true; ReportLayout(); }
            if (readAll.Count > 0)
            {
                var traced = readAll.Select(x => x.Row.IsKinah ? $"{x.Row.Amount} Kina" : $"{x.Row.Name} x{x.Row.Count}").ToList();
                bool measuredAll = readAll.All(x => x.Line.Contrast >= 0);
                ReadTrace.List(now, traced, readAll.Select(x => x.Line.Top).ToList(), measuredAll ? readAll.Select(x => Math.Round(x.Line.Contrast, 3)).ToList() : null,
                    measuredAll && readAll.Any(x => x.Line.Background >= 0) ? readAll.Select(x => Math.Round(x.Line.Background, 3)).ToList() : null,
                    measuredAll && readAll.Any(x => x.Line.Spread >= 0) ? readAll.Select(x => Math.Round(x.Line.Spread, 3)).ToList() : null,
                    measuredAll && readAll.Any(x => x.Line.Icon != 0) ? readAll.Select(x => x.Line.Icon.ToString("x")).ToList() : null,
                    readAll.Any(x => x.Line.Left >= 0) ? readAll.Select(x => x.Line.Left).ToList() : null,
                    readAll.Any(x => x.Line.IconScores.Length > 0) ? readAll.Select(x => x.Line.Before).ToList() : null,
                    readAll.Any(x => x.Line.IconScores.Length > 0) ? readAll.Select(x => x.Line.IconScores).ToList() : null);
                Report.Lines("list", traced, now);
            }
            Seen(now);
            // each row tracked as an object in the list's stack: shown once its text has settled, one row one pickup, a change in place one item
            // with its final text (LootRows); a row that went before it settled is unsure and never shown
            var rows = _rows.Feed(lines, now);
            if (ListRows != null) foreach (var rw in rows) if (!rw.IsKinah && rw.Obj > 0) ListRows[rw.Obj] = rw.Name.Trim();
            // each row a witness of a pickup of its item, from when it first showed (ItemRepeatGuard)
            RepeatRows(rows, now);
            LabelListRead(lines, now);   // Help improve counting: the rows a chat line or a race may confirm
            var add = _cross.Popup(rows, now);
            if (add.Count == 0) { UpdateDoing(now); return; }
            _batch = add.Count;
            bool reward = Target.RewardOpen(now);
            foreach (var e in new[] { Engine, Secondary, CraftView }.Concat(Views())) e?.SetCraftWindow(Target.CraftAt);
            ScreenTargetToEngines(now);
            foreach (var p0 in add)
            {
                var parsed = p0 with { Via = "loot list" };
                // a Force handing out a boss's loot: the panel lists the loot table (Steven, 2026-10-22: "i didnt get the
                // helm or the greaves... that was just showing us the loot table"). Only the chat can say an item is the player's
                if ((now - _distributionAt).TotalSeconds <= DistributionSeconds && parsed is ItemAcquired dist)
                {
                    CrashLog.Note($"a Force is handing out loot: {_items.NameOf(dist.ItemId)} x{dist.Count} beside the character set aside, the chat never said it was yours");
                    continue;
                }
                bool made = false;   // a craft's output never comes from the list (0.8.24)
                // loot list rows count only with a chat line (Steven, 2026-10-23: "chat-confirmed only"); an enemy's soul row
                // is a kill, not a pickup
                // ...except a gather the chat missed: a gathering material, with a gathering bar that finished on Success in
                // the last few seconds that no chat line has claimed (step 1 of Steven's plan, 2026-10-23): two witnesses
                // While gathering the chat is only a cross-check (2026-10-24): its pickup lines come 6 to 11 s after the row,
                // when they come at all (world chat buried them), so the row counts on the race and a late chat line for it
                // adds nothing (LootCrossCheck.Chat). The panel's item line has to agree when it was read (PanelAgrees).
                bool race = false;
                if (!made && !_settings.Ocr.LootListAdds && parsed is ItemAcquired gl && IsGatherMaterial(gl.ItemId) && PanelAgrees(_items.NameOf(gl.ItemId), now) && (race = TakeGatherToken(now, "the loot list", gl.Time)))
                    CrashLog.Note(gl.Count >= 5
                        ? $"gathering: {_items.NameOf(gl.ItemId)} x{gl.Count} counted as shown, the gathering bar's Success race is the second witness"
                        : $"gathering: {_items.NameOf(gl.ItemId)} x{gl.Count} counted, the gathering bar's Success race is the second witness (no chat line yet)");
                // a rare drop is the other exception: it goes to its second read, and counts when that read confirms it (CommitRare)
                else if (!made && !_settings.Ocr.LootListAdds && parsed is ItemAcquired or KinahChanged && !(parsed is ItemAcquired rl && IsRare(rl.ItemId)))
                {
                    var what = parsed is ItemAcquired na ? $"{_items.NameOf(na.ItemId)} x{na.Count}" : $"{((KinahChanged)parsed).Delta:N0} Kina";
                    CrashLog.Note(parsed is ItemAcquired ng && IsGatherMaterial(ng.ItemId)
                        ? (PanelAgrees(_items.NameOf(ng.ItemId), now)
                            ? $"loot list: {what} not counted yet: no gathering bar race finished on Success for it and no chat line; a chat line for it within {LootCrossCheck.MatchSeconds:0} s counts it"
                            : $"loot list: {what} not counted yet: the gathering panel names {_panelItem.Item}, not it; a chat line for it within {LootCrossCheck.MatchSeconds:0} s counts it")
                        : $"loot list: {what} not counted yet: no chat line confirmed it; one within {LootCrossCheck.MatchSeconds:0} s counts it");
                    _cross.Declined(parsed, now);
                    Score.RowWaiting(now, parsed is ItemAcquired sw ? $"{_items.NameOf(sw.ItemId)} ×{sw.Count}" : $"{((KinahChanged)parsed).Delta:N0} Kinah", _cross.KeyOf(parsed));
                    continue;
                }
                // in a base, a loot-list row the chat never confirmed that isn't Odyle is left out entirely
                if (!made && (InBaseNotOdyle(parsed) || InBaseKina(parsed)))
                {
                    CrashLog.Note($"in a base, so not counted from the loot list: {(parsed is ItemAcquired bi ? _items.NameOf(bi.ItemId) : $"{((KinahChanged)parsed).Delta:N0} Kina")}");
                    _cross.Declined(parsed, now); continue;
                }
                // an achievement's reward or a box's contents shows in the list too; out in the world, a row with no kill or
                // gather around it is one (a box opened in town). Never a drop (Steven, 2026-10-23)
                if (!made && parsed is ItemAcquired lr)
                {
                    if (!InRun && PayoutAt(now) is { Kill: false } && !GatherJustProduced(lr.ItemId, now))
                    {
                        // Its chat line will wait for the same payout decision. Let it claim this row if it arrives.
                        _cross.Declined(parsed, now);
                        continue;
                    }
                    var why = NotForGather(RewardWhy(now, false, lr.ItemId), lr.ItemId, lr.Count, now);
                    // a gathering material is a gather itself (the chat may have missed its line), never a box's contents
                    _gatherNames ??= GatheringCatalog.All.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    bool gathered = _gatherNames.Contains(_items.NameOf(lr.ItemId));
                    if (why == null && !gathered && !InRun && (now - _lastKillAt).TotalSeconds > NoKillSeconds && (now - _lastGatherAt).TotalSeconds > NoKillSeconds) why = $"no kill or gather in the last {NoKillSeconds:0} s, so a box or a reward";
                    if (why == null && !gathered && !InRun && !PickupCheck.IsKillPoints(_items.NameOf(lr.ItemId))) why = PickupCheck.TooMany(lr.Count);
                    if (why != null) { CrashLog.Note($"loot list: {_items.NameOf(lr.ItemId)} x{lr.Count} set aside: {why}"); continue; }
                }
                var ev = reward && !made ? _parser.AsReward(parsed) : parsed;
                // a rare drop only the list showed waits for its second read (LootProcess, this pass)
                if (ev is ItemAcquired ra && IsRare(ra.ItemId)) { _rare.Hold(new RareGate.Pending(ev, "list", _items.NameOf(ra.ItemId), now)); continue; }
                if (race) CommitWith(ev, "race"); else Commit(ev);
            }
            _batch = 1;
            UpdateDoing(now);
        }
        catch (Exception ex) { CrashLog.Write("loot list", ex); }
        // item lines waiting for a witness of a second pickup: this pass's rows may be it
        finally { try { ReleaseRepeats(now); } catch (Exception ex) { CrashLog.Write("chat repeats", ex); } }
    }
    /// <summary>The previous read as it came, for the log when a read can't be lined up with it.</summary>
    List<string> _prevRead = new();
    DateTime _craftListNoteAt = DateTime.MinValue;
    readonly Reread _reread = new();
    // pickups counted as one from a line whose count was lost, looked for in the next reads (Reread.CountWatch)
    readonly CountWatch _counts = new();

    /// <summary>A pickup whose count no read showed: one is counted, and the log and the health counters say so.</summary>
    void CountAssumed(string raw)
    {
        CrashLog.Note($"\"{raw.Trim()}\": quantity unsure, 1 assumed (no count in the line, on the loot list or in the next reads)");
        Accuracy.Add("qty_assumed");
        CountsAssumed++;
        Score.CountAssumed(_ctxNow == default ? DateTime.UtcNow : _ctxNow, raw);
    }
    /// <summary>Pickups counted as one because no read showed their count (the log says "quantity unsure, 1 assumed").</summary>
    public int CountsAssumed { get; private set; }
    // when each line was first on screen: an achievement line that stays up is read a little differently each time, and
    // only a new one makes the items with it its reward
    readonly Dictionary<string, (DateTime First, DateTime Last)> _firstSeen = new();
    bool NewLine(string line, DateTime now) => SeenFirst(line, now) is not DateTime f || (now - f).TotalSeconds <= 20;
    /// <summary>The end of a window a line opens (an inventory line, a box): <see cref="RewardWindowSeconds"/> after the line first showed (now when it shows for the first time).</summary>
    DateTime WindowFrom(string line, DateTime now) => (SeenFirst(line, now) is DateTime f && f <= now ? f : now).AddSeconds(RewardWindowSeconds);
    /// <summary>
    /// When this line was first on screen, for NewLine, WindowFrom and RewardWhy: not counting a line off screen for ten
    /// minutes, nor a line the loose match takes for this one that says something else:
    /// - another of the inventory's lines ("Retrieved item(s) from Storage." is not "Stored item(s) in Storage." read again;
    ///   2026-11-10 15:06, PickupCheck.InventoryKind);
    /// - another room or party line ("Left Fire Temple Dungeon room." is not "Joined Fire Temple Dungeon room.";
    ///   RoomWitness.RoomKind);
    /// - another item, each read clean ("Earth Boots acquired." is not "Earth Cloak acquired.").
    /// A line whose verb or item didn't read matches any, as a misread of it.
    /// </summary>
    DateTime? SeenFirst(string line, DateTime now)
    {
        var inv = PickupCheck.InventoryKind(line);
        var room = RoomWitness.RoomKind(line) != null;
        var item = ItemRead(line);
        if (inv == null && !room && item.Length == 0) return Reread.FirstSeen(line, _firstSeen, now);
        return Reread.FirstSeen(line, _firstSeen, now, key =>
            !(inv != null && PickupCheck.InventoryKind(key) is { } k2 && k2 != inv)
            && !(room && RoomWitness.SaysOther(line, key))
            && !(item.Length > 0 && _seenItem.TryGetValue(key, out var i2) && i2.Length > 0 && !string.Equals(i2, item, StringComparison.OrdinalIgnoreCase)));
    }
    /// <summary>The item a line names, read clean ("" for any other line, or one read with a guess).</summary>
    string ItemRead(string line) => _parser.Meaning(line) is { Exact: true } m && m.Key.StartsWith("i:") ? CountWatch.ItemOf(m.Key) : "";
    // the item each first-seen key was read as (ItemRead), so SeenFirst can tell two items apart by their keys
    readonly Dictionary<string, string> _seenItem = new();
    void NoteSeenItems(IReadOnlyList<string> lines)
    {
        foreach (var l in lines) { var k = Reread.KeyOf(l); if (k.Length > 0 && !_seenItem.ContainsKey(k)) _seenItem[k] = ItemRead(l); }
        if (_seenItem.Count > _firstSeen.Count + 200) foreach (var k in _seenItem.Keys.Where(k => !_firstSeen.ContainsKey(k)).ToList()) _seenItem.Remove(k);
    }
    // reads that couldn't be lined up, in a row: since when, the lines seen before them, what was counted meanwhile
    DateTime? _garbledSince; HashSet<string> _beforeGarbled = new(); readonly List<string> _countedGarbled = new();
    /// <summary>Every chat line counted in the last minute, by any path, for the settle not to count it again.</summary>
    readonly List<(string Line, DateTime At)> _countedLines = new();
    /// <summary>A line counted this lately and read again below the overlap of a read that didn't line up is the same line.</summary>
    public const double RecountSeconds = 10;
    static string ChatKey(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    void NoteCounted(string l, DateTime now) { lock (_countedLines) { _countedLines.Add((l, now)); _countedLines.RemoveAll(x => (now - x.At).TotalSeconds > 60); } }
    /// <summary>Garbled reads longer than this before the chat settles aren't one burst; nothing is taken from the settled read.</summary>
    public const double SettleSeconds = 45;
    // ---- the settle's bound (2026-10-25: "the chat settled after 39 s"; 157 Kina at 16:38:31 taken from the vote and dated
    // 13 s back, before the zone changed) ----
    /// <summary>When the last read that couldn't be lined up came, and the first clean read of the chat after it (default: none yet).</summary>
    DateTime _garbledLast, _garbledNext;
    /// <summary>
    /// A line the settle may take was on screen by the first clean read of the chat after the last one that didn't line up
    /// (a chat fading in can show its lines whole only seconds later: the 2026-10-23 event rewards, 5 s), or this soon
    /// after the last one that didn't.
    /// </summary>
    public const double SettleSlackSeconds = 1.5;
    /// <summary>The settle looks at this much chat after the first clean read, then closes; lines count as they come.</summary>
    public const double SettleBoundSeconds = 6;
    /// <summary>A loot line whose verb didn't read whole ("Acquire d Fine OJy1e"): the chat is still fading in.</summary>
    static bool GarbledLoot(string l) => Reread.LooksLikeLoot(l) && !l.TrimStart().StartsWith('[')
        && !Regex.IsMatch(ChatParser.CleanSystemLine(l), @"(?:^|[\s(])(?:acquired|obtained)(?:[\s.!,]|$)", RegexOptions.IgnoreCase);
    /// <summary>Lines the settle counted that were first on screen after the reads lined up again (the replay bank's chat_settled_late).</summary>
    public int SettledLate { get; private set; }
    /// <summary>
    /// True when <paramref name="line"/> was first on screen (the same digits, a letter or two apart) more than
    /// <see cref="SettleSlackSeconds"/> after the last read that didn't line up: it came after the garbling, not during it.
    /// </summary>
    bool SettleLate(string line)
    {
        var k = ChatKey(line);
        DateTime? first = null;
        foreach (var (key, v) in _firstSeen) if ((key == k || Reread.Same(key, k)) && (first == null || v.First < first)) first = v.First;
        var by = _garbledLast.AddSeconds(SettleSlackSeconds);
        if (_garbledNext > by) by = _garbledNext;
        return first is DateTime f && f > by;
    }
    // every line of the last ten minutes of reads, for telling a burst's new lines from history
    readonly Dictionary<string, DateTime> _recent = new();
    List<string> _lastLines = new();
    DateTime _chatLinesAt = DateTime.MinValue, _chatSightedAt = DateTime.MinValue;

    // ---- anchors, shadow only (brief item 4, 2026-10-24) ----
    /// <summary>Where the interface really is, from anchors, logged beside the fixed-fraction crops; changes nothing read.</summary>
    public Anchors Anchors { get; } = new();

    /// <summary>
    /// On its own 2 s timer (Anchors.Tick): the chat box counts as an anchor while reads of it show lines; template anchors
    /// are looked for when there are any; a minute line per region goes to reads.log.
    /// </summary>
    void AnchorsDue()
    {
        try
        {
            if (GameRect is not { } g) return;
            var now = DateTime.UtcNow;
            // a sighting only when a read showed lines since the last one: the same box handed over again on every pass is no
            // new evidence (2026-10-24 it re-took the lock a second after a drop)
            if (Region is { } chat && (now - _chatLinesAt).TotalSeconds <= 30)
            {
                if (_chatLinesAt != _chatSightedAt) { _chatSightedAt = _chatLinesAt; Anchors.ObserveChat(g, chat, DetectNote, ManualRegion, _chatLinesAt); }
            }
            else Anchors.ChatCrop.Missing(g, "no chat lines in 30 s", now);
            Anchors.Tick(g, now, r => ScreenReader.Capture(r));
        }
        catch (Exception ex) { CrashLog.Write("anchors", ex); }
    }

    /// <summary>
    /// The target bar every 2 seconds while the chat is read. Unlike the minimap, the panel isn't hidden for it: a read every
    /// 2 seconds would make it flicker. It is read through instead, and the window asks to move it only when nothing is read.
    /// </summary>
    // ---- reward screens, kept as pictures ----
    // Events and expeditions pay out on their own screens (cards picked at the end of an event, the big reward table at
    // the end of an expedition), not in the chat (Steven, 2026-10-22). To learn to read them, a picture of the game window
    // is kept each time one opens: a few seconds apart while it stays open, on this PC only, in reward-shots beside the
    // logs. Inside an event or expedition a picture every 30 s too, since a card pick may show no title to recognise.
    // Nothing else on screen is captured, nothing is sent anywhere, and it only happens when the reward-shots folder
    // exists (made by hand on a PC that helps build the reader; never by the app).
    // Each kind has its own budget a day (ShotBudget): on 2026-10-24 crafting frames, one every 2 s, filled the one shared
    // limit of 300 in nine minutes (19:13 to 19:22, 203 pictures, 267 MB) and no reward table or event card could be kept
    // after that. Crafting frames are now 20 a day, 40 s apart (they only feed `craft-test`, a by-hand tuning of the panel
    // reader; the reader itself works on live frames and a miscount report carries its own strip pictures); a run's end has
    // 200 of its own.
    // The folder cleans itself (Housekeeping: at the start of the app and then hourly, on its own thread, never during a read
    // pass; Steven, 2026-10-22: 212 pictures, 472 MB in a day): in-run pictures go after a day, shop screens after two, other
    // reward screens after a week, a run's end after two weeks, and past RewardShotsMaxMB the oldest go first, in-run ones
    // before reward screens. Fight pictures stopped once the nameplate reader was built from them.
    bool _craftShotNoted;
    public const long RewardShotsMaxMB = 400;
    DateTime _rewardShotAt = DateTime.MinValue, _craftShotAt = DateTime.MinValue; int _rewardShotsOpen;

    /// <summary>A picture of the game kept in reward-shots (only where that folder exists, within its kind's budget for the day), named for the zone and what it shows.</summary>
    string _gridShot = "";
    /// <summary>For a read of a kept picture (Session/RunRecount.cs): the picture its slots not read are noted with, as live.</summary>
    internal string GridShot { set => _gridShot = value; }
    void SaveShot(System.Drawing.Bitmap bmp, string title)
    {
        _gridShot = "";
        try
        {
            var dir = Path.Combine(CrashLog.Dir, "reward-shots");
            if (!Directory.Exists(dir)) return;
            if (!ShotBudget.Room(dir, DateTime.Now, title)) return;
            var zoneName = new string((Zone ?? "").Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim().Replace(' ', '-');
            var jpg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var ps = new System.Drawing.Imaging.EncoderParameters(1);
            // a run's end is what recovery and replay read again: full size, quality 90, as always
            ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 90L);
            var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{zoneName}-{title}.jpg");
            bmp.Save(file, jpg, ps);
            ShotBudget.Took(dir, DateTime.Now, title);
            _gridShot = Path.GetFileName(file);
            CrashLog.Note($"{title.Replace('-', ' ')} kept as a picture: {Path.GetFileName(file)}");
        }
        catch (Exception ex) { CrashLog.Write("picture", ex); }
    }

    /// <summary>Deletes old pictures from reward-shots (see above). Only ever .jpg files the tracker named itself.</summary>
    /// <summary>
    /// What a kept picture is, for how long it stays and what goes first when the folder is too big: a run's end (the
    /// expedition table, an event's reward screen) the runs are counted from and replayed against; a shop or trade screen
    /// (most of the folder, 2 to 3 MB each); a picture taken every few seconds (in a run, crafting, a fight, a world boss);
    /// another reward screen (the Daeva Pass, attendance).
    /// </summary>
    internal enum ShotKind { RunEnd, Shop, Frequent, Screen }
    internal static ShotKind KindOfShot(string name) =>
        Regex.IsMatch(name, @"-(?:reward-table(?:-settled)?|event-rewards)\.jpg$", RegexOptions.IgnoreCase) ? ShotKind.RunEnd
        : Regex.IsMatch(name, @"shop\.jpg$|-shop-", RegexOptions.IgnoreCase) ? ShotKind.Shop
        : Regex.IsMatch(name, @"-(?:in-run|fight|crafting|worldboss)\.jpg$", RegexOptions.IgnoreCase) ? ShotKind.Frequent
        : ShotKind.Screen;

    /// <summary>
    /// Keeps reward-shots small without losing what runs are counted from (Steven, 2026-10-23: the Urugugu and Shugo ends
    /// were deleted within minutes, 452 pictures at a time, while a week of shop screens stayed). A run's end stays 14 days
    /// (2026-10-25; it was 7) and its last 7 days are never trimmed for size; shop screens 2 days, then the first to go;
    /// pictures taken every few seconds a day. Past <paramref name="maxBytes"/> (400 MB) the oldest non-run pictures go
    /// first, and only then run ends older than a week, oldest first.
    /// </summary>
    /// <param name="idle">Called before each delete: Housekeeping waits there while a read pass runs.</param>
    internal static int PruneRewardShots(string dir, DateTime now, long? maxBytes = null, Action? idle = null)
    {
        int gone = 0;
        var files = new DirectoryInfo(dir).GetFiles("2*-*.jpg")
            .Where(f => Regex.IsMatch(f.Name, @"^\d{8}-\d{6}-"))
            .Select(f => (F: f, K: KindOfShot(f.Name)))
            .ToList();
        void Drop((FileInfo F, ShotKind K) x) { idle?.Invoke(); try { x.F.Delete(); gone++; } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        double Days(ShotKind k) => k switch { ShotKind.RunEnd => 14, ShotKind.Shop => 2, ShotKind.Frequent => 1, _ => 7 };
        foreach (var x in files.Where(x => (now - x.F.LastWriteTime).TotalDays > Days(x.K)).ToList()) { Drop(x); files.Remove(x); }
        long total = files.Sum(x => x.F.Length), max = maxBytes ?? RewardShotsMaxMB * 1024 * 1024;
        int Order(ShotKind k) => k switch { ShotKind.Shop => 0, ShotKind.Frequent => 1, _ => 2 };
        foreach (var x in files.Where(x => x.K != ShotKind.RunEnd).OrderBy(x => Order(x.K)).ThenBy(x => x.F.LastWriteTime).ToList())
        {
            if (total <= max) break;
            total -= x.F.Length; Drop(x);
        }
        // still too big: a run's end from before the last week, oldest first (the last week's stay whatever the size)
        foreach (var x in files.Where(x => x.K == ShotKind.RunEnd && (now - x.F.LastWriteTime).TotalDays > 7).OrderBy(x => x.F.LastWriteTime).ToList())
        {
            if (total <= max) break;
            total -= x.F.Length; Drop(x);
        }
        return gone;
    }
    void RewardShot()
    {
        try
        {
            var now = DateTime.UtcNow;
            var dir = Path.Combine(CrashLog.Dir, "reward-shots");
            if (GameRect is not { } g || !Directory.Exists(dir)) return;
            // (the folder's cleaning is Housekeeping's, on its own thread: it is not done here, in the middle of a pass)
            bool reward = Target.RewardOpen(now), inside = ZoneLocator.KindOf(Zone) is "Event" or "Expedition" || Zone == SessionEngine.UnknownZone;
            // the crafting window, only to tune the panel's reader by hand: one picture every ShotBudget.CraftingGapSeconds, 20 a day
            bool crafting = !reward && TargetReader.CraftOpen(Target.CraftAt, now) && now >= Target.CraftAt;
            if (!reward) _rewardShotsOpen = 0;
            bool due = reward ? _rewardShotsOpen < 6 && (now - _rewardShotAt).TotalSeconds >= 2
                     : crafting ? (now - _craftShotAt).TotalSeconds >= ShotBudget.CraftingGapSeconds
                     : inside && (now - _rewardShotAt).TotalSeconds >= (Instances.EventPaidWithin(now, 20) ? 2 : 30);
            if (!due) return;
            var title = crafting ? "crafting" : !reward ? (Instances.EventPaidWithin(now, 20) ? "event-rewards" : "in-run") : new string(Target.RewardTitle.Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim().Replace(' ', '-');
            if (!ShotBudget.Room(dir, DateTime.Now, title)) return;   // this kind's budget for the day is used; the other kinds' are not
            if (Cover(g) is { } cover && !cover.StartsWith("Kinah Ledger")) return;   // only the game, never a window over it
            // and only while the game is the active window: Alt+Tab's switcher, the Start menu or a notification sit over it
            // without counting as a window over it, and Alt+Tab shows thumbnails of everything open (2026-10-22 15:07)
            if (!GameWindow.InFront(_settings.ProcessHints)) return;
            if (crafting) _craftShotAt = now; else _rewardShotAt = now;
            if (reward) _rewardShotsOpen++;
            var zoneName = new string((Zone ?? "").Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim().Replace(' ', '-');
            using var bmp = ScreenReader.Capture(g);
            var jpg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
            using var ps = new System.Drawing.Imaging.EncoderParameters(1);
            // full size and quality 85 as always: a run's end (the event reward screens) is read again from these
            ps.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            var file = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{zoneName}-{title}.jpg");
            bmp.Save(file, jpg, ps);
            ShotBudget.Took(dir, DateTime.Now, title);
            if (_rewardShotsOpen == 1 || (crafting && !_craftShotNoted)) CrashLog.Note($"{(crafting ? "crafting window" : "reward screen")} kept as a picture: {Path.GetFileName(file)}");
            _craftShotNoted = crafting;
        }
        catch (Exception ex) { CrashLog.Write("reward picture", ex); }
    }

    // ---- the crafting panel ----
    // While crafts run, the crafting window is closed and the chat may never show a craft (Steven, 2026-10-22: "you can
    // queue like 100 crafts and never see the chat"). The panel at the bottom centre races a Success bar against a Fail
    // bar for each craft; see CraftPanel. Its strip is read every pass (pixels only; a race lasts about five seconds), its
    // recipe line by OCR when the panel opens and every few seconds after, and each race's outcome is one craft.
    readonly CraftPanelTracker _panel = new() { MinSeconds = CraftPanelTracker.MinRaceSeconds };
    // the same Success/Fail bars when a node is gathered: each race's outcome, for the audit and the loot list's gathers
    readonly CraftPanelTracker _gatherBar = new();
    readonly List<(DateTime At, bool Ok)> _gatherRaces = new();
    /// <summary>Gathers the bar finished, ok and failed, since the start (the panel's own count).</summary>
    public int GatherBarOk { get; private set; }
    public int GatherBarFailed { get; private set; }
    /// <summary>Gathering attempts counted toward the game's daily limit (GatherDay) since the session started, for replay's totals.</summary>
    public int GatherDayAdds { get; private set; }

    /// <summary>One gathering attempt toward the game's daily limit. Only attempts on the live clock count: a replay's times are the recording's.</summary>
    void GatherDayAdd(DateTime at)
    {
        GatherDayAdds++;
        var utc = at.ToUniversalTime();
        if (Math.Abs((utc - DateTime.UtcNow).TotalMinutes) < 10) GatherDay.Add(Server, utc);
    }

    // ---- the loot list band: the gathering panel, and rows that change in place ----
    DateTime _gatherPanelNoted = DateTime.MinValue;

    /// <summary>
    /// The lines of a loot list read without the gathering panel's: a "Success" or "Fail" bar label (or "Proficiency")
    /// marks it, and its block (title, proficiency, item, bars) runs from about three lines above that label down.
    /// </summary>
    internal List<(int Top, string Text)> WithoutGatherPanel(List<(int Top, string Text)> lines, DateTime now) =>
        GatherPanelCut(lines, now) is int cut ? lines.Where(l => l.Top < cut).ToList() : lines;

    /// <summary>Where the gathering panel's block starts in a read (lines from there down are the panel's), or null when it isn't there.</summary>
    int? GatherPanelCut(List<(int Top, string Text)> lines, DateTime now)
    {
        if (lines.Count == 0) return null;
        // "Succe" and "P rofes" too: read cut short, the panel's title came through as a row ("Aria x1" over "Succe x1",
        // 2026-10-24 09:58:21 and :23, a gather counted that never happened)
        var marks = lines.Where(l => LootPopup.PanelMark(l.Text)).ToList();
        if (marks.Count == 0) return null;
        // the panel's block: from the lines just above its first marker (the node's name, its proficiency) to the bottom,
        // by the panel's own spacing (LootPopup.PanelCut)
        int cut = LootPopup.PanelCut(lines.Select(l => l.Top).ToList(), marks.Min(m => m.Top));
        // which item the panel names: what the gathering bar's race is for (its Success and Fail are labels, not outcomes)
        var named = PanelItemOf(lines.Where(l => l.Top >= cut).Select(l => l.Text));
        if (named.Length > 0)
        {
            if (named != _panelItem.Item) CrashLog.Note($"gathering panel: {named}");
            _panelItem = (named, now);
        }
        if ((now - _gatherPanelNoted).TotalSeconds > 20)
        {
            _gatherPanelNoted = now;
            CrashLog.Note($"the gathering panel shows at the bottom of the loot list's place: its lines aren't pickups ({string.Join(" | ", lines.Where(l => l.Top >= cut).Select(l => l.Text))})");
        }
        // the item the node gives, as the panel names it ("Aria", "Kukuru"): a gather under way, not a reward landing
        _gatherNames ??= GatheringCatalog.All.Select(g => g.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, text) in lines.Where(l => l.Top >= cut))
        {
            var name = System.Text.RegularExpressions.Regex.Replace(text, @"\s*x\d+\s*$", "").Trim();
            if (_gatherNames.Contains(name)) { if ((now - _gatherPanelAt).TotalSeconds > 15) _gatherPanelItems.Clear(); _gatherPanelItems.Add(name); _gatherPanelAt = now; }
        }
        return cut;
    }

    int _panelLevel;
    string _panelRecipe = ""; DateTime _panelTextAt = DateTime.MinValue; bool _panelUp, _panelIsCraft;

    /// <summary>The crafting panel's locator's look this pass: its strip's picture and sample, kept for the readers after the scene pass.</summary>
    sealed record CraftProbe(System.Drawing.Bitmap Bmp, Rectangle Region, CraftPanel.Sample Sample, DateTime At) : IDisposable
    {
        public void Dispose() => Bmp.Dispose();
    }
    CraftProbe? _probe;

    /// <summary>How often the locator below looks (ocr.craft_probe_slow; every pass while the switch is off).</summary>
    readonly ProbeCadence _probeCadence = new();
    /// <summary>A gathering sign this recent keeps the locator looking every pass with ocr.craft_probe_slow on.</summary>
    public const double GatherSignSeconds = 60;

    /// <summary>
    /// Whether the crafting panel's locator looks this pass (<see cref="ProbeCadence"/>): every pass while the panel is up or
    /// was seen within its hold, the scene is Crafting or not settled, the crafting window was seen lately, or anything about
    /// gathering was (a node on the target bar, the gathering panel's lines in the loot list's place, a gathering bar race),
    /// since a race's outcome is read only when a look saw both bars low at its start (CraftPanelTracker).
    /// </summary>
    bool CraftProbeDue(DateTime now)
    {
        bool slowOn = Update.RemoteConfig.Current.CraftProbeSlow;
        string? why = null;
        if (slowOn)
        {
            DateTime gather = new[] { Target.NodeAt, _gatherPanelAt, _panelItem.At, _gatherRaces.Count > 0 ? _gatherRaces[^1].At : DateTime.MinValue }.Max();
            why = _panelUp ? "the panel is up"
                : Scene.Current == global::KinahLedger.Session.Scene.Crafting ? "the scene is Crafting"
                : Scene.Enabled && !Scene.Settled ? "the scene isn't settled"
                : Target.CraftAt != DateTime.MinValue && (now - Target.CraftAt).TotalSeconds is >= -1 and <= GatherSignSeconds ? "the crafting window was seen"
                : gather != DateTime.MinValue && (now - gather).TotalSeconds is >= -1 and <= GatherSignSeconds ? "a gathering sign was seen"
                : null;
        }
        bool look = _probeCadence.Due(now, slowOn, why, out var note);
        if (note != null) CrashLog.Note(note);
        return look;
    }

    /// <summary>
    /// The crafting panel's locator, every pass before the scene is worked out (it is one of the scene's signs): the
    /// strip's labels measured (pixels only), and its title read when it opens and every few seconds after, which says
    /// crafting or a gathering bar. Counts nothing: what the bars finish is counted by <see cref="CraftPanelDue"/>, behind
    /// the gate. Null when the panel isn't up.
    /// </summary>
    async Task<CraftProbe?> CraftProbeAsync()
    {
        if (GameRect is not { } g) return null;
        System.Drawing.Bitmap? bmp = null;
        try
        {
            var region = CraftPanel.Region(g);
            if (Cover(region) is { } cover && !cover.StartsWith("Kinah Ledger")) return null;
            bmp = ScreenReader.Capture(region);
            var now = DateTime.UtcNow;
            var s = CraftPanel.Measure(bmp, region, g);
            if (!s.Visible)
            {
                // a gathering bar waiting for its bars to stop when the panel went: scored as it stood (the crafting panel's is
                // flushed in PanelLook)
                if (!_panelIsCraft && Runs("gather_bar") && !GatherBarOff(now) && _gatherBar.Flush(now) is { } gf) GatherBarRace(now, gf.Ok, gf.Combo, "the panel went with a bar full");
                // a loading screen, a reward, shop or event window, death or a cutscene ends a queue at once
                PanelLook(now, false, false, null, sceneLeft: Scene.Current is KinahLedger.Session.Scene.Loading or KinahLedger.Session.Scene.Reward or KinahLedger.Session.Scene.Market
                    or KinahLedger.Session.Scene.EventCards or KinahLedger.Session.Scene.Death or KinahLedger.Session.Scene.Cutscene);
                bmp.Dispose();
                return null;
            }
            List<string>? read = null;
            // read when it opens, when it comes back from a pass or two away (crafting held over the gap), and every 5 s
            if (!_panelUp || _panelGonePasses > 0 || (now - _panelTextAt).TotalSeconds >= 5)
            {
                _panelTextAt = now;
                read = await CraftPanel.ReadTextAsync(bmp, region, g) is null ? new List<string>() : CraftPanel.LastLines.ToList();
            }
            PanelLook(now, true, s.Raised, read);
            var probe = new CraftProbe(bmp, region, s, now);
            bmp = null;
            return probe;
        }
        catch (System.ComponentModel.Win32Exception) { bmp?.Dispose(); throw; }
        catch (Exception ex) { bmp?.Dispose(); CrashLog.Write("crafting panel", ex); return null; }
    }

    /// <summary>
    /// One look of the crafting panel's locator, which says crafting or a gathering bar: <paramref name="visible"/> when
    /// the strip's labels are in place, <paramref name="raised"/> for the gathering panel above the skill bar, and the
    /// lines its text read gave this pass (null when the text wasn't read). Also what replay's "panel" reads feed.
    /// <para>
    /// 2026-10-25 20:24 to 20:39, Steven crafting 21 Wind Serums: the panel went for a pass after each craft (it does
    /// between two crafts of a queue), "not crafting" came with it, and the title read when it came back was garbled ("4
    /// /z:iT,", "C+afting ProgYéSs"), so the bars went to the gathering reader: 19 "unknown node" gather attempts in four
    /// minutes, the serums on the loot list left waiting for a chat line. Now the recipe line under the title ("Wind Serum
    /// (Novice Lv. 10)", <see cref="CraftPanel.IsRecipeLine"/>) is a second witness of crafting; crafting lasts through
    /// passes without the panel until it has been away <see cref="PanelGonePasses"/> passes and <see cref="PanelGoneSeconds"/>
    /// s (or the scene left: a loading screen, a reward window); and a panel seen within <see cref="PanelCraftGraceSeconds"/>
    /// s of crafting is still crafting. The raised gathering panel is never crafting, whatever came before.
    /// </para>
    /// </summary>
    internal void PanelLook(DateTime now, bool visible, bool raised, IReadOnlyList<string>? lines, bool sceneLeft = false)
    {
        QueueTick(now);
        if (!visible)
        {
            if (!_panelUp) return;
            _panelGonePasses++;
            // a pass or two without the panel between two crafts is the same queue
            if (_panelIsCraft && !sceneLeft && (_panelGonePasses < PanelGonePasses || (now - _panelSeenAt).TotalSeconds < PanelGoneSeconds)) return;
            if (_panelIsCraft)
            {
                // a race waiting for its bars to stop when the panel went: scored as it stood
                if (_panel.Flush(now) is { } fo) CraftBarRace(now, fo.Ok, fo.Combo, "the panel went with a bar full");
                CrashLog.NoteBurst("crafting panel gone"); Accuracy.Add("craft_batches"); QueueEnd(now, "the panel went");
            }
            _panelUp = false; _panelIsCraft = false; _panelGonePasses = 0;
            return;
        }
        _panelGonePasses = 0; _panelSeenAt = now;
        // the raised panel above the skill bar is the gathering panel, never crafting, and ends any grace of a craft before
        if (raised)
        {
            if (_panelIsCraft) { CrashLog.NoteBurst("crafting panel gone: the gathering panel is up"); QueueEnd(now, "the gathering panel came up"); }
            _panelIsCraft = false; _panelCraftAt = DateTime.MinValue;
        }
        bool graced = _panelCraftAt != DateTime.MinValue && (now - _panelCraftAt).TotalSeconds is >= 0 and <= PanelCraftGraceSeconds;
        if (lines != null)
        {
            // the same Success/Fail bars run when an Odyle cube is opened or a node gathered (2026-10-22 19:26): only a
            // panel headed "Crafting in Progress", or showing a recipe line with its mastery level, is crafting; any other
            // is left alone, and its loot stays loot. Once seen as crafting it stays so until the panel has gone (a later
            // read can come back garbled)
            bool title = lines.Any(CraftPanel.IsTitleLine), recipeLine = lines.Any(CraftPanel.IsRecipeLine);
            bool craft = !raised && (title || recipeLine || (_panelUp && _panelIsCraft) || graced);
            // up and gone alternated 250 times in 36 minutes on 2026-10-24: written once a minute each, then counted
            if (craft != _panelIsCraft || !_panelUp)
                CrashLog.NoteBurst(!craft ? $"Success/Fail bars that aren't crafting (read: {string.Join(" | ", lines)}): not counted"
                    : title ? "crafting panel up"
                    : recipeLine ? "crafting panel up: its recipe line shows, the title read garbled"
                    : "crafting panel up: crafting a moment ago, the title read garbled");
            if (_panelIsCraft && !craft) QueueEnd(now, "the panel isn't crafting");
            if (craft && !_queueOpen) QueueStart(now);
            _panelIsCraft = craft;
            var text = CraftPanel.Parse(lines);
            // a title the panel cut short ("Splendent Orichalcum Longsword (Novice Lv...", 2026-10-26) or read wrong settled
            // against the recipe book, this queue's recipe and what the loot list or chat showed made (CraftPanel.Settle);
            // what the read means for the queue's recipe is QueueRead's
            if (craft && text is { } t)
            {
                var st = CraftPanel.Settle(t.Recipe, _queueName, Engine.RecentOutputs(now));
                if (st.Note.Length > 0) CrashLog.NoteBurst($"crafting panel: \"{t.Recipe}\" {st.Note}");
                if (st.Recipe.Length >= 2) QueueRead(now, st.Recipe, st.Level, CraftPanel.Sure(t.Recipe, st.Recipe), lines);
                RaceSigns(now, t);
            }
        }
        else if (!raised && !_panelIsCraft && graced)
        {
            CrashLog.NoteBurst("crafting panel up: crafting a moment ago");
            _panelIsCraft = true;
            if (!_queueOpen) QueueStart(now);
        }
        if (_panelIsCraft) _panelCraftAt = now;
        // the panel crafting in sight again: its bars count, not the pop-ups
        if (_panelIsCraft) EndHidden(now, "the crafting panel is back");
        _panelUp = true;
    }

    // ---- one queue, one recipe (Steven, 2026-10-28: "make sure crafting is fixed for all crafting not just a specific
    // craft it shouldnt happen every time i try a new recipe") ----
    // A queue runs from the panel coming up crafting to its going for good (PanelGonePasses and PanelGoneSeconds away, the
    // gathering panel, a scene that ends it). Every craft in it is the same recipe. Until a read names that recipe for
    // certain (CraftPanel.Sure: the recipe book has it as read whole), or the same name the book doesn't have is read twice,
    // the queue's races are held, then filed under it. Before 0.8.52 each craft went under the latest read, so the first
    // read of a new recipe, garbled ("tvQewa Potion" for Mana Potion, 2026-10-27), was a row of its own until the next
    // clean read, and a near miss of the recipe before could be taken for it. A queue whose title stays unread past
    // QueueHoldSeconds is filed under its best guess so the window keeps up, and its crafts move to the recipe a later read
    // names (CraftLedger.Move). A queue's recipe changes only when another recipe is read whole twice in a row (a new queue
    // started within PanelGoneSeconds); a single read of another name is a misread and is kept out.

    /// <summary>How long a queue's crafts wait for its recipe to be read before they are filed under the best guess.</summary>
    public const double QueueHoldSeconds = 30;

    int _queueId;
    bool _queueOpen, _queueSure, _queueGuessed;
    string _queueName = ""; int _queueLevel;
    string _switchTo = ""; int _switchLevel;
    readonly List<(string Name, int Level, bool Sure, DateTime At)> _queueReads = new();
    readonly List<(DateTime At, bool Ok, bool Combo, int Unseen, string Why)> _heldRaces = new();

    // ---- the queue as it runs, for the HUD and the Crafting page (Steven, 2026-11-04: he found the day's misses by reading
    // reads.log afterwards; a queue's count beside what was counted shows a miss while it happens) ----

    /// <summary>
    /// One queue as the window shows it: open or over, its recipe, its size as the panel's count reads it (0 unread), the
    /// crafts the count says have finished, the crafts counted, how many worked and won a combo, and the crafts not settled
    /// yet (held for the recipe, or passed by the count and not counted).
    /// </summary>
    public sealed record CraftQueueView(bool Open, string Recipe, int Of, int Done, int Counted, int Worked, int Combos, int Unsure, DateTime Since, DateTime? EndedAt)
    {
        /// <summary>"3 of 10 · 2 worked · 1 combo · 1 unsure" while it runs, "Done: 10 of 10 · 8 worked · 2 combos" after; parts at zero left out.</summary>
        public string Text
        {
            get
            {
                var parts = new List<string> { Of > 0 ? $"{Done} of {Of}" : $"{Done} done" };
                if (Worked > 0) parts.Add($"{Worked} worked");
                if (Combos > 0) parts.Add($"{Combos} combo{(Combos == 1 ? "" : "s")}");
                if (Unsure > 0) parts.Add($"{Unsure} unsure");
                var t = string.Join(" · ", parts);
                return !Open && EndedAt != null ? "Done: " + t : t;
            }
        }
    }

    int _queueOk, _queueCombo;
    DateTime _queueSince;
    DateTime? _queueEndedAt;
    volatile CraftQueueView? _queueView;

    /// <summary>The queue under way, or the last one (EndedAt set) once it is over; null before any this session. Safe from any thread: a snapshot swapped whole.</summary>
    public CraftQueueView? CraftQueue => _queueView;

    void QueueViewNow()
    {
        if (_queueId == 0) return;
        // the count reads the craft under way ("Crafting in Progress 3 / 10" while the third runs), so two have finished
        // while the queue runs; once it is over the last count read has finished too (QueueEnd's own reading)
        int read = _queueOpen ? Math.Max(0, _raceCount - 1) : _raceCount;
        int done = Math.Max(read, _queueCrafts);
        var recipe = _queueName.Length >= 2 ? _queueName : PanelShows;
        _queueView = new CraftQueueView(_queueOpen, recipe, _queueOf, done, _queueCrafts, _queueOk, _queueCombo,
            _heldRaces.Count + Math.Max(0, read - _queueCrafts), _queueSince, _queueOpen ? null : _queueEndedAt);
    }

    void QueueStart(DateTime now)
    {
        EndHidden(now, "a new queue's panel came up");
        if (_queueOpen) QueueEnd(now, "a new queue began");
        _queueId++; _queueOpen = true; _queueSure = false; _queueGuessed = false;
        _queueName = ""; _queueLevel = 0; _switchTo = ""; _switchLevel = 0;
        _queueReads.Clear(); _heldRaces.Clear();
        _queueOf = 0; _queueCrafts = 0; _ofReads.Clear(); _raceReadsFrom = now; _raceCount = 0; _raceUpgradeTitle = _raceBaseTitle = false;
        _queueOk = 0; _queueCombo = 0; _queueSince = now; _queueEndedAt = null;
        _panel.NewQueue();
        QueueViewNow();
    }

    // ---- which race is an upgrade roll (Steven's 2026-11-03 13:23 queue of ten Orichalcum Longswords: 13 races, three of
    // them the upgrade roll after a craft; the one pixel that told the blue roll panel sat over sunlit grass and said none
    // was, and the title naming the upgrade, read three times, was kept as a recipe of its own: 13 plain crafts, no
    // Splendent). The game's own count says it first: "Crafting in Progress d / N" shows the craft under way and stays at d
    // through that craft's upgrade roll, so a race during which a read showed d with d crafts already counted is the roll,
    // and a queue of N holds N crafts, so a race past them is one too. Then the title: the panel names the recipe's upgrade
    // ("Splendent Orichalcum Longsword") only for the roll. Last the panel's blue tint (CraftPanelTracker's vote), only
    // when neither the count nor the title was read during the race. A roll credits the craft before it (CraftLedger).

    /// <summary>A read this soon after a race ended may still show that race's panel: it says nothing of the next race.</summary>
    public const double RaceReadMargin = 1.0;
    /// <summary>The queue's size as its count reads (the most read "N" of "d / N"), 0 while unread; the crafts its races counted (not the rolls).</summary>
    int _queueOf, _queueCrafts;
    readonly Dictionary<int, int> _ofReads = new();
    /// <summary>From when a read speaks for the race under way; the count read during it (0 none); the title naming the upgrade, or the recipe itself, during it.</summary>
    DateTime _raceReadsFrom = DateTime.MinValue;
    int _raceCount;
    bool _raceUpgradeTitle, _raceBaseTitle;

    /// <summary>One read of the panel while crafting, as it speaks for the race under way: the queue's count and what the title names.</summary>
    void RaceSigns(DateTime now, (int Done, int Of, string Recipe) t)
    {
        if (now < _raceReadsFrom) return;
        if (t.Of > 0 && t.Done >= 1 && t.Done <= t.Of)
        {
            // the queue's size is the N read most; a tie keeps the size it had (2026-11-13 18:17:51, Steven's queue of 15 Wind
            // Serum: one read of "3 / 45" took over from one "1 / 15" as the latest, the crafts counted went back to 0, and the
            // next craft's count of 3 made 2 crafts "not seen" where one was)
            _ofReads[t.Of] = _ofReads.GetValueOrDefault(t.Of) + 1;
            int of = _ofReads.OrderByDescending(kv => kv.Value).ThenByDescending(kv => _queueOf > 0 ? kv.Key == _queueOf : kv.Key == t.Of).First().Key;
            if (_queueOf > 0 && of != _queueOf)
            {
                // a size one digit off the one before is a misread of it (15 / 45, 10 / 16), not a new queue: the crafts stay
                bool misread = OneDigitOff(of, _queueOf);
                CrashLog.Note($"crafting panel: the queue's count reads {t.Done} / {t.Of} after {_queueOf}: a queue of {of}" + (misread ? " (one digit off: the size misread before, the crafts counted kept)" : ""));
                if (!misread) _queueCrafts = 0;
            }
            _queueOf = of;
            // the craft's number counts from a read whose size is the queue's or one digit off it ("3 / 45" in a queue of 15)
            if (t.Of == of || OneDigitOff(t.Of, of) && t.Done <= of) _raceCount = t.Done;
            QueueViewNow();
        }
        var cur = _queueName.Length >= 2 ? _queueName : PanelShows;
        if (t.Recipe.Length < 3 || cur.Length < 2) return;
        if (CraftPanel.NamesUpgrade(t.Recipe, cur)) _raceUpgradeTitle = true;
        else if (CraftPanel.IsRecipeLine(t.Recipe) && string.Equals(CraftPanel.Settle(t.Recipe, cur).Recipe, cur, StringComparison.OrdinalIgnoreCase)) _raceBaseTitle = true;
    }

    /// <summary>Two counts of as many digits that differ in one of them (15 and 45): the panel's small digits misread.</summary>
    internal static bool OneDigitOff(int a, int b)
    {
        string x = a.ToString(System.Globalization.CultureInfo.InvariantCulture), y = b.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return x.Length == y.Length && x.Length > 1 && x.Zip(y).Count(p => p.First != p.Second) == 1;
    }

    /// <summary>
    /// Whether the race that just finished is the upgrade roll after a craft, and why (for the reads log): the queue's
    /// count, then the title, then the tint (<paramref name="tint"/>, CraftPanelTracker's vote). Starts the next race's reads.
    /// Unseen: crafts the queue's count jumped past without a race of theirs being seen (a queue of 27 whose first race
    /// read "2 / 27" ran one before it, 2026-11-03): they happened, they are counted as nothing, and the card says so.
    /// </summary>
    (bool Roll, int Unseen, string Why) RaceKind(DateTime now, bool tint)
    {
        int c = _queueCrafts, unseen = 0;
        (bool Roll, string Why) k;
        if (_raceCount > 0)
        {
            if (_raceCount == 1 && c >= 2) { c = 0; k = (false, $"the queue's count back at 1 / {_queueOf}: a new queue"); }
            else if (_raceCount <= c) k = (true, $"the queue's count stayed at {_raceCount} / {_queueOf}, {c} craft{(c == 1 ? "" : "s")} counted");
            else
            {
                unseen = _raceCount - 1 - c;
                c = _raceCount - 1;
                k = (false, $"the queue's count at {_raceCount} / {_queueOf}" + (unseen > 0 ? $", {unseen} craft{(unseen == 1 ? "" : "s")} before it not seen" : ""));
            }
        }
        else if (_queueOf > 0 && c >= _queueOf) k = (true, $"past the queue's {_queueOf} craft{(_queueOf == 1 ? "" : "s")}");
        else if (_raceUpgradeTitle) k = (true, "the panel's title named the upgrade");
        // the title naming the recipe says "not the roll" only when the roll's title would name an upgrade item; a dish's or
        // a serum's roll keeps the recipe's title (2026-11-13 18:19:09, Steven's Wind Serum: the blue roll after a craft, its
        // title the recipe, was taken for a craft, and its x2 pop-up then credited to it)
        else if (_raceBaseTitle && RecipeBook.ForOutput(_queueName.Length >= 2 ? _queueName : PanelShows) is not { Combo: not RecipeBook.ComboMakes.Upgrade })
            k = (false, tint ? "the panel's title named the recipe, its blue tint left out" : "");
        else if (tint) k = (true, "the panel's blue tint");
        else k = (false, "");
        if (!k.Roll) c++;
        _queueCrafts = c;
        _raceReadsFrom = now.AddSeconds(RaceReadMargin); _raceCount = 0; _raceUpgradeTitle = _raceBaseTitle = false;
        return (k.Roll, unseen, k.Why);
    }

    /// <summary>The queue is over: crafts still waiting for its recipe are filed under the best guess (or the recipe read whole that was taking over).</summary>
    void QueueEnd(DateTime now, string why)
    {
        if (!_queueOpen) return;
        // the queue's last craft finished in an instant: the count read past the crafts counted, a quick success since the last race
        if (_raceCount > _queueCrafts && _quickRaces.Count > 0)
        {
            int left = CreditQuick(_lastBarRaceAt, now, _raceCount - _queueCrafts, why);
            _queueCrafts = _raceCount - left;
        }
        _quickRaces.Clear();
        if (_heldRaces.Count > 0)
        {
            if (_switchTo.Length > 0) SwitchQueue(now, $"{why}, the crafts after it held");
            else if (!_queueSure) QueueGuess(now, why);
        }
        _queueOpen = false; _switchTo = "";
        _queueEndedAt = now;
        QueueViewNow();
    }

    /// <summary>Crafts held past <see cref="QueueHoldSeconds"/>: filed under the best guess (or the recipe read whole that was taking over), so the window keeps up.</summary>
    void QueueTick(DateTime now)
    {
        if (!_queueOpen || _heldRaces.Count == 0 || (now - _heldRaces[0].At).TotalSeconds < QueueHoldSeconds) return;
        if (_switchTo.Length > 0) SwitchQueue(now, $"its crafts held {QueueHoldSeconds:0} s");
        else if (!_queueSure && !_queueGuessed) QueueGuess(now, $"its title unread for {QueueHoldSeconds:0} s");
    }

    /// <summary>The recipe this queue's reads point to most: a sure read counts three, a name the book has wins a tie, then the latest. With no read, the recipe before (crafting held over a short gap).</summary>
    (string Name, int Level)? QueueBest()
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        if (_queueReads.Count == 0)
        {
            if (_panelRecipe.Length < 2) return null;
            return (_panelRecipe, _panelLevel);
        }
        var best = _queueReads.GroupBy(r => r.Name, cmp)
            .Select(g => (Name: g.Key, Score: g.Sum(r => r.Sure ? 3 : 1) + (RecipeBook.ForOutput(g.Key) != null ? 0.5 : 0), Last: g.Max(r => r.At), Level: g.Select(r => r.Level).LastOrDefault(l => l > 0)))
            .OrderByDescending(x => x.Score).ThenByDescending(x => x.Last).First();
        return (best.Name, best.Level);
    }

    void QueueGuess(DateTime now, string why)
    {
        var guess = QueueBest();
        _queueGuessed = true;
        _queueName = guess?.Name ?? ""; _queueLevel = guess?.Level ?? 0;
        _panelRecipe = _queueName; _panelLevel = _queueLevel;
        CrashLog.Note($"crafting panel: {(_queueName.Length > 0 ? _queueName : "an unread recipe")}, this queue's best guess ({why}; reads: {string.Join(" | ", _queueReads.Select(r => r.Name + (r.Sure ? "" : "?")))})");
        FileHeld(now);
        QueueViewNow();
    }

    void Confirm(DateTime now, string name, int level, string why)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        if (_queueName.Length >= 2 && !cmp.Equals(_queueName, name))
        {
            // its crafts went under a guess, or a name the book doesn't have: they move to the recipe read now, in every
            // count that filed them
            int? makes = RecipeBook.YieldFor(name, level);
            int moved = 0;
            foreach (var e in new[] { Engine, Secondary, CraftView }.Concat(Views())) if (e?.CraftMove(_queueId, name, makes) == true) moved++;
            CrashLog.Note($"crafting panel: this queue's crafts filed under {_queueName} moved to {name}, read later ({moved} counts)");
        }
        _queueSure = true; _queueGuessed = false;
        _queueName = name; _queueLevel = level;
        _panelRecipe = name; _panelLevel = level;
        CrashLog.Note($"crafting panel: {name}, this queue's recipe ({why})");
        FileHeld(now);
        QueueViewNow();
    }

    /// <summary>Another recipe read whole twice in a row while the queue's was settled: a new queue from the first of those reads.</summary>
    void SwitchQueue(DateTime now, string why)
    {
        var (name, level) = (_switchTo, _switchLevel);
        var held = _heldRaces.ToList(); _heldRaces.Clear();
        CrashLog.Note($"crafting panel: {name} read whole after {_queueName} ({why}): a new queue");
        _queueOpen = false;
        QueueStart(now);
        _heldRaces.AddRange(held);
        _queueReads.Add((name, level, true, now));
        Confirm(now, name, level, "read whole, taking over from the recipe before");
    }

    /// <summary>Whether two names are one recipe: the same, or one the other's upgrade (the blue combo panel names the upgrade).</summary>
    static bool SameRecipe(string a, string b)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        if (cmp.Equals(a, b)) return true;
        return RecipeBook.ForOutput(a)?.GreatOutcomes.Any(g => cmp.Equals(g.Item, b)) == true || RecipeBook.ForOutput(b)?.GreatOutcomes.Any(g => cmp.Equals(g.Item, a)) == true;
    }

    /// <summary>Whether one name may be a misread or a cut of the other: one begins the other, or they are within four letters in ten.</summary>
    static bool Near(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2) return false;
        if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase)) return true;
        var (x, y) = (a.ToLowerInvariant(), b.ToLowerInvariant());
        return NameMatch.Distance(x, y, Math.Max(x.Length, y.Length) * 4) != int.MaxValue;
    }

    /// <summary>One read of the panel's title, as settled: what it says of the queue's recipe.</summary>
    void QueueRead(DateTime now, string name, int level, bool sure, IReadOnlyList<string> lines)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        if (!_queueOpen) QueueStart(now);
        _queueReads.Add((name, level, sure, now));
        if (_queueReads.Count > 40) _queueReads.RemoveAt(0);
        if (_queueSure)
        {
            if (SameRecipe(_queueName, name))
            {
                if (_switchTo.Length > 0) { CrashLog.Note($"crafting panel: {_queueName} read again, {_switchTo} was a misread"); _switchTo = ""; FileHeld(now); }
                if (cmp.Equals(_queueName, name) && level > 0 && sure) { _queueLevel = level; _panelLevel = level; }
                return;
            }
            // settled on a name the book doesn't have (a title the panel cut short, read the same twice): the book's recipe
            // it stands for, once a read names it whole or a near miss of it settles there, takes its crafts
            if (RecipeBook.ForOutput(_queueName) == null && RecipeBook.ForOutput(name) != null && Near(_queueName, name))
            {
                Confirm(now, name, level, $"the recipe book's name for {_queueName}");
                return;
            }
            if (!sure) { CrashLog.NoteBurst($"crafting panel: \"{name}\" read for {_queueName}, kept (one queue, one recipe)"); return; }
            // another recipe read whole: a new queue started within seconds, or a misread; twice in a row, it is the new one
            if (cmp.Equals(_switchTo, name)) { SwitchQueue(now, "read whole twice in a row"); return; }
            _switchTo = name; _switchLevel = level;
            CrashLog.Note($"crafting panel: {name} read whole in a queue of {_queueName}: crafts held until a second read says which (read: {string.Join(" | ", lines)})");
            return;
        }
        if (sure) { Confirm(now, name, level, $"read whole: {string.Join(" | ", lines)}"); return; }
        // a name the book doesn't have, read the same twice: a recipe the book lacks
        if (RecipeBook.ForOutput(name) == null && _queueReads.Count(r => cmp.Equals(r.Name, name)) >= 2) { Confirm(now, name, level, "a name the recipe book doesn't have, read the same twice"); return; }
        if (_queueGuessed) return;
        CrashLog.NoteBurst($"crafting panel: \"{name}\" read, not sure yet: this queue's crafts wait for its recipe (read: {string.Join(" | ", lines)})");
    }

    /// <summary>The crafts held for the queue's recipe, filed under it now, at their own times.</summary>
    void FileHeld(DateTime now)
    {
        if (_heldRaces.Count == 0) return;
        var held = _heldRaces.ToList(); _heldRaces.Clear();
        CrashLog.Note($"crafting panel: {held.Count} craft{(held.Count == 1 ? "" : "s")} held for this queue's recipe filed under {(_panelRecipe.Length > 0 ? _panelRecipe : "an unread recipe")}");
        foreach (var (at, ok, combo, unseen, why) in held) PanelRace(_panelRecipe, ok, combo, at, _panelLevel, _queueId, unseen: unseen, why: "held until the queue's recipe was read; " + why);
    }

    /// <summary>Whether this queue's crafts wait for its recipe: not settled yet, or another recipe read whole that may be taking over.</summary>
    bool QueueHolds => _queueOpen && ((!_queueSure && !_queueGuessed) || _switchTo.Length > 0);

    /// <summary>The recipe the panel is likely making now, for telling its output from a drop: the queue's, else its best guess so far.</summary>
    string PanelShows => QueueHolds && _switchTo.Length == 0 && QueueBest() is { } b && b.Name.Length >= 2 && RecipeBook.ForOutput(b.Name) != null ? b.Name : _panelRecipe;

    /// <summary>A stop or the end of a replay: crafts still held for the queue's recipe are filed under the best guess.</summary>
    internal void FlushCraftQueue(DateTime now) => QueueEnd(now, "the count stopped");

    // ---- crafts under the crafting window (Steven, 2026-10-29: "orichalcum ingot x10 crafted 2x, it counted as a single
    // craft ONE time") ----
    // Opening the crafting window while a queue runs hides the panel; the queue goes on with its bars out of sight. That
    // day, 16:34:47 to 16:35:04: two Orichalcum Ingot crafts of ×10, the first race read at 16:34:55, the window back at
    // 16:34:58 to set up the next recipe, the second craft finished under it, and the queue was taken as over. While the
    // window hides a queue, a pop-up beside the character of that queue's own item, with its count read, is one of its
    // crafts that worked, made as many as the pop-up says (Steven's pick, 2026-10-29: "Count the pop-up"). Only that
    // recipe, only while the window hides the queue; a craft that failed under the window shows nothing and isn't counted.

    /// <summary>The window's sign this soon after the panel last showed crafting: the queue went under it.</summary>
    public const double HiddenStartSeconds = 6;
    /// <summary>The hidden queue lasts this long after the window's last sign (its last craft's pop-up), and this long at most.</summary>
    public const double HiddenGraceSeconds = 15, HiddenMaxSeconds = 1200;
    /// <summary>A pop-up first seen this soon after a craft counted from its bars (or from a pop-up) is that craft's own (a pop-up is up about 2.5 s).</summary>
    public const double OwnPopupSeconds = 4;

    string _hiddenRecipe = ""; int _hiddenLevel, _hiddenQueue, _hiddenCounted;
    DateTime _hiddenSince = DateTime.MinValue, _hiddenSignAt = DateTime.MinValue, _hiddenLastOk = DateTime.MinValue, _lastBarRaceAt = DateTime.MinValue;
    readonly HashSet<int> _hiddenObjs = new();

    /// <summary>The crafting window's recipe list as the chat's reader sees it over the chat: "Can craft" (or "Cannot craft") under a recipe, "Show acquired designs only".</summary>
    internal static bool IsCraftWindowLine(string line) =>
        Regex.IsMatch(ChatParser.StripAccents(line).Trim(), @"^(?:can(?:not|'?t)?\s*cr[a4]f[t1l]|show\s+acquired\s+designs(?:\s+only)?)\W{0,3}$", RegexOptions.IgnoreCase);

    /// <summary>The crafting window seen over the chat: a queue crafting a moment ago, its panel out of sight now, goes on under it.</summary>
    internal void CraftWindowSign(DateTime now)
    {
        if (_hiddenRecipe.Length > 0) { if (now > _hiddenSignAt) _hiddenSignAt = now; return; }
        if (_panelCraftAt == DateTime.MinValue || (now - _panelCraftAt).TotalSeconds is < 0 or > HiddenStartSeconds) return;
        // the panel still in sight: the window isn't over it, and its bars count
        if (_panelUp && _panelIsCraft && _panelGonePasses == 0) return;
        var recipe = _queueName.Length >= 2 && (_queueSure || _queueGuessed) ? _queueName : QueueBest()?.Name ?? _panelRecipe;
        if (recipe.Length < 2) return;
        _hiddenRecipe = recipe; _hiddenLevel = _queueLevel > 0 ? _queueLevel : _panelLevel; _hiddenQueue = _queueId;
        // the pop-ups counted before are kept: the window opened twice over one queue doesn't count a pop-up still up twice
        _hiddenSince = _hiddenSignAt = now; _hiddenCounted = 0;
        CrashLog.Note($"crafting window over a queue of {recipe}: its crafts go on out of sight; a pop-up of {recipe} with its count is one that worked");
    }

    void EndHidden(DateTime now, string why)
    {
        if (_hiddenRecipe.Length == 0) return;
        CrashLog.Note($"crafting window over the queue of {_hiddenRecipe} over ({why}): {_hiddenCounted} craft(s) counted from its pop-ups");
        _hiddenRecipe = "";
    }

    /// <summary>
    /// One read of the loot list while the crafting window hides a queue: the rows of the queue's own item (or its upgrade),
    /// with their count read, each one craft that worked; everything else is left alone, as the list always is while the
    /// window is up. False when no queue is hidden (the list goes its usual way).
    /// </summary>
    bool HiddenCraftRows(List<LootLine> lines, DateTime now)
    {
        if (_hiddenRecipe.Length == 0) return false;
        if ((now - _hiddenSignAt).TotalSeconds > HiddenGraceSeconds || (now - _hiddenSince).TotalSeconds > HiddenMaxSeconds)
        {
            EndHidden(now, (now - _hiddenSince).TotalSeconds > HiddenMaxSeconds ? $"{HiddenMaxSeconds / 60:0} minutes" : "the crafting window went");
            return false;
        }
        // the list's own checks first: the window's text in the band (its recipe's name at the window's place, no icon, static)
        // is no row
        NoteScreenNames(now);
        var rows = _rows.Feed(NotRow.Filter(lines, now), now);
        var cmp = StringComparer.OrdinalIgnoreCase;
        var recipe = Unbound(_hiddenRecipe);
        var ups = RecipeBook.ForOutput(_hiddenRecipe)?.GreatOutcomes.Select(g => Unbound(g.Item)).Where(u => !cmp.Equals(u, recipe)).ToHashSet(cmp) ?? new HashSet<string>(cmp);
        foreach (var r in rows)
        {
            if (r.IsKinah || r.Obj <= 0 || _hiddenObjs.Contains(r.Obj)) continue;
            var name = Unbound(_items.Find(r.Name) is long fid ? _items.NameOf(fid) : r.Name);
            bool own = cmp.Equals(name, recipe), up = !own && ups.Contains(name);
            if (!own && !up) continue;
            _hiddenObjs.Add(r.Obj); if (_hiddenObjs.Count > 200) _hiddenObjs.Remove(_hiddenObjs.Min());
            var at = r.First ?? now;
            if (r.NoCount || r.Count <= 0) { CrashLog.Note($"crafting window over the queue: \"{r.Text.Trim()}\" beside the character, its count not read: not counted"); continue; }
            if ((at - _lastBarRaceAt).TotalSeconds is >= -1 and < OwnPopupSeconds || (at - _hiddenLastOk).TotalSeconds is >= -1 and < OwnPopupSeconds)
            {
                CrashLog.Note($"crafting window over the queue: {name} x{r.Count} at {at.ToLocalTime():HH:mm:ss.f} is the pop-up of the craft just counted, not another");
                continue;
            }
            _hiddenLastOk = at; _hiddenCounted++;
            // what it made: the pop-up's count, the book's yield when the two disagree (a count read cut); an upgrade's, the book's
            int? yield = RecipeBook.YieldFor(_hiddenRecipe, _hiddenLevel);
            int? makes = up ? null : yield is int y && y != r.Count ? y : r.Count;
            CrashLog.Note($"crafting window over the queue: {name} x{r.Count} beside the character at {at.ToLocalTime():HH:mm:ss.f}: a craft of {_hiddenRecipe} that worked, its bars out of sight{(up ? " (its upgrade)" : makes != r.Count ? $" (the recipe makes {makes})" : "")}");
            PanelRace(_hiddenRecipe, true, false, at, _hiddenLevel, _hiddenQueue, makes,
                why: $"{name} x{r.Count} beside the character while the crafting window hid the queue: a craft that worked, its bars out of sight{(up ? " (its upgrade)" : makes != r.Count ? $" (the recipe makes {makes})" : "")}");
        }
        return true;
    }

    /// <summary>
    /// The loot list while the crafting panel or window is up: nothing on it is a pickup, but a pop-up of the queue's own
    /// item with its count is the game's word on what the craft just counted made (Steven, 2026-11-04: "it says x2 when I'm
    /// doing it and it shows up as 2 in the icon with the number"). Twice the craft's yield is its combo, credited once
    /// (CraftLedger.PopupSays), whether or not the roll's blue race was seen: that day a Cypri combo's race read as lost,
    /// and a pasta combo's was dropped as too quick, and the second dish went uncounted both times.
    /// </summary>
    void PanelPopups(List<LootLine> lines, DateTime now)
    {
        var recipe = _queueName.Length >= 2 && (_queueSure || _queueGuessed) ? _queueName : QueueBest()?.Name ?? _panelRecipe;
        if (recipe.Length < 2) { _rows.Reset(); return; }
        // the list's own checks first: the panel's text in the band (its recipe's name with the level, no icon, static) is no row
        NoteScreenNames(now);
        var rows = _rows.Feed(NotRow.Filter(lines, now), now);
        var cmp = StringComparer.OrdinalIgnoreCase;
        var own = Unbound(recipe);
        foreach (var r in rows)
        {
            if (r.IsKinah || r.Obj <= 0 || r.NoCount || r.Count <= 1 || _hiddenObjs.Contains(r.Obj)) continue;
            var name = Unbound(_items.Find(r.Name) is long fid ? _items.NameOf(fid) : r.Name);
            if (!cmp.Equals(name, own)) continue;
            var at = r.First ?? now;
            if (!CraftView.CraftPopupSays(recipe, r.Count, at)) continue;
            _hiddenObjs.Add(r.Obj); if (_hiddenObjs.Count > 200) _hiddenObjs.Remove(_hiddenObjs.Min());
            if (PacketsHaveCraft(at, $"{name} x{r.Count} beside the character (a combo)")) continue;
            CrashLog.Note($"crafting panel: {name} x{r.Count} beside the character at {at.ToLocalTime():HH:mm:ss.f}: the craft just counted made two, its combo, credited");
            var ev = new CraftResult(at, recipe, true, true) { Via = SessionEngine.CraftPanelVia, Popup = r.Count, Queue = _queueId };
            Count(ev);
            CraftView.Apply(ev);
            Accuracy.Add("craft_panel");
            Report.Counted(at, $"craft combo (the pop-up's count): {recipe} x{r.Count}", ev.Via);
            if (_queueOpen && _queueId > 0) { _queueCombo++; QueueViewNow(); }
            // the line already drawn for that craft is corrected as well (Steven, 2026-11-04: the feed should say why): a roll
            // read as lost turns won, and is the combo line already; a craft whose roll wasn't seen shows the two dishes it
            // made, and the combo's own line still lands after it, gold on the panel (0.9.17, "it didn't tell me I got 2x").
            // Same window as CraftLedger.PopupSays.
            const string said = "the x2 pop-up said the combo was won";
            bool Mine(FeedLine l) => l.Tab == FeedTab.Crafting && l.Kind == "craft" && cmp.Equals(l.Name, recipe)
                && at >= l.At.AddSeconds(-CraftLedger.PopupLeadSeconds) && (at - l.At).TotalSeconds <= CraftLedger.PanelSeconds;
            var newest = Live.Recent(FeedTab.Crafting, LiveFeed.Keep).FirstOrDefault(Mine);
            bool flipped = newest is { Combo: true, Ok: false }
                && Live.Amend(Mine, l => l with { Ok = true, Why = Join(l.Why, $"{said}, not lost: the roll's tally follows") });
            if (newest is { Combo: false, Ok: true })
                Live.Amend(Mine, l => l with { Amount = r.Count, Makes = r.Count, Why = Join(l.Why, $"{said}: the second dish credited") });
            if (!flipped) Live.Add(new FeedLine(at, FeedTab.Crafting, "craft", recipe, 1, Ok: true, Via: ev.Via, Where: "Crafting", Combo: true, Why: $"{name} x{r.Count} beside the character: {said}"));
            static string Join(string a, string b) => a.Length > 0 ? $"{a}; {b}" : b;
            try { Parsed?.Invoke(ev); } catch (Exception ex) { CrashLog.Write("parsed event", ex); }
        }
    }

    /// <summary>Passes and seconds the crafting panel must be away before its queue is over (between two crafts it goes for about a second).</summary>
    public const int PanelGonePasses = 3;
    public const double PanelGoneSeconds = 4;
    /// <summary>How long after the panel last showed crafting its bars are still a craft's, never a gathering bar's.</summary>
    public const double PanelCraftGraceSeconds = 8;
    int _panelGonePasses;
    DateTime _panelSeenAt = DateTime.MinValue, _panelCraftAt = DateTime.MinValue;

    /// <summary>
    /// A race at <paramref name="at"/> that the crafting panel's bars likely ran: the panel showed crafting within the
    /// grace, and nothing names a node being gathered (the gathering panel's item line or its lines in the loot list's band,
    /// a node on the target bar). Such a race is logged, never a gather attempt (2026-10-25 20:25).
    /// </summary>
    bool CraftBarsNear(DateTime at)
    {
        if (_panelCraftAt == DateTime.MinValue || (at - _panelCraftAt).TotalSeconds is < -1 or > PanelCraftGraceSeconds) return false;
        if (_panelItem.Item.Length > 0 && (at - _panelItem.At).TotalSeconds is >= -1 and <= PanelRaceSeconds) return false;
        if ((at - _gatherPanelAt).TotalSeconds is >= -2 and <= PanelItemSeconds) return false;
        if (Target.Node != null && (at - Target.NodeAt).TotalSeconds is >= -1 and <= TargetNodeSeconds) return false;
        return true;
    }

    /// <summary>
    /// A race the panel's bars finished, routed as <see cref="CraftPanelDue"/> routes it: a craft while the panel is
    /// crafting (craft_panel), else the gathering bar's race (gather_bar). What replay's "bar" reads feed.
    /// </summary>
    internal void PanelBars(DateTime now, bool ok, bool combo)
    {
        if (!_panelIsCraft) { if (Runs("gather_bar") && !GatherBarOff(now)) GatherBarRace(now, ok, combo, "as traced"); return; }
        if (!Runs("craft_panel")) return;
        CraftingPass(now);
        CraftBarRace(now, ok, combo, "as traced");
    }

    /// <summary>
    /// One look at the crafting panel's bars while it is crafting (CraftPanelDue, and the tests): a race they finish is a
    /// craft or the upgrade roll after one; a race quicker than any real one is logged and left out.
    /// </summary>
    internal void PanelSample(DateTime now, CraftPanel.Sample s)
    {
        var o = _panel.Feed(now, s);
        if (_panel.Dropped is { } why)
        {
            CrashLog.Note($"crafting panel: {why} (success bar {s.Success:P0}, fail bar {s.Fail:P0})");
            // kept: the queue's count passing a craft says it was one (CreditQuick). A race the panel caught at first sight
            // once only: the queue starting after the panel's first sample asks the tracker to look again
            if (_panel.DroppedOk && !_quickRaces.Any(q => Math.Abs((now - q.At).TotalSeconds) < 2)) { _quickRaces.Add((now, _panel.Caught)); if (_quickRaces.Count > 8) _quickRaces.RemoveAt(0); }
        }
        if (o == null) return;
        CraftBarRace(now, o.Ok, o.Combo, $"success bar {s.Success:P0}, fail bar {s.Fail:P0}");
    }

    // ---- crafts that finish in an instant (Steven, 2026-11-04: "if it's a crit success and completes instantly it's not
    // shown in the tracker") ----
    // A critical success fills the Success bar at once: 1.6 to 1.9 s from both bars empty on the 14:13 Orichalcum Guard
    // queue, under MinRaceSeconds, so each was dropped as the flicker a panel opening shows, and the next race read "1 craft
    // before it not seen". The flicker and the instant craft tell apart by the queue's count: it passes a craft, never a
    // flicker. A quick success is kept, and when the count jumps past a craft since the last race (RaceKind's unseen, or the
    // count read past the crafts counted when the queue ends), it was that craft, a success, counted at its own time.
    // Caught: the panel found with the race already run or under way (CraftPanelTracker, 2026-11-06 12:40), kept the same way.
    readonly List<(DateTime At, bool Caught)> _quickRaces = new();

    /// <summary>Quick successes since <paramref name="prevRace"/>, up to <paramref name="unseen"/>, counted as crafts that worked; the unseen left over.</summary>
    int CreditQuick(DateTime prevRace, DateTime now, int unseen, string why)
    {
        _quickRaces.RemoveAll(q => q.At <= prevRace);
        int used = 0;
        foreach (var (q, caught) in _quickRaces.Where(q => q.At < now).OrderBy(q => q.At).ToList())
        {
            if (used >= unseen) break;
            _quickRaces.Remove((q, caught)); used++;
            CrashLog.Note(caught
                ? $"crafting panel: the success bar full as the panel came into view at {q.ToLocalTime():HH:mm:ss.f} was a craft that ran before the panel was found: counted, the queue's count passed it ({why})"
                : $"crafting panel: the success bar full in an instant at {q.ToLocalTime():HH:mm:ss.f} was a craft (a critical success): counted, the queue's count passed it ({why})");
            var qwhy = caught
                ? $"the success bar was full as the panel came into view (a craft that ran before the panel was found); the queue's count passed it, so it was a craft ({why})"
                : $"the success bar filled in an instant (a critical success); the queue's count passed it, so it was a craft ({why})";
            if (QueueHolds) _heldRaces.Add((q, true, false, 0, qwhy));
            else PanelRace(_panelRecipe, true, false, q, _panelLevel, _queueId, why: qwhy);
        }
        return unseen - used;
    }

    /// <summary>A pass with the panel up while crafting, behind the gate (also what replay's "panel" reads feed while crafting).</summary>
    internal void CraftingPass(DateTime now)
    {
        // the crafting window's hold and its pictures last as long as the queue runs, and the passes keep a fight's pace
        Target.MarkCraft(now); _lastActivity = now;
        PanelUp(PanelShows, now);
    }

    /// <summary>Whether the panel is crafting now (replay asks, to do a crafting pass's part for a "panel" read).</summary>
    internal bool PanelCrafting => _panelUp && _panelIsCraft;

    /// <summary>
    /// True while the gathering bar isn't read: the game's data counts the gathering attempts (GatherResult, DrainGathers)
    /// and the items they give, so the bar's race adds nothing; the chat's result and failure lines stay the agreement
    /// check's witnesses. When either stops, the bar is read again from the next pass. One log line at each switch.
    /// </summary>
    bool GatherBarOff(DateTime now)
    {
        bool off = GameReaderLive(p => p.ReadsGathers) && Packets is { } p && p.CountingGathers(now) && p.CountingItems(now);
        if (off != _gatherBarOff) { _gatherBarOff = off; CrashLog.Note(off ? "gathering bar: not read (the game reader counts gathering)" : "gathering bar: read again"); _gatherBar.Flush(now); }
        return off;
    }
    bool _gatherBarOff;

    void GatherBarRace(DateTime now, bool ok, bool combo, string bars)
    {
        _gatherRaces.Add((now, ok)); if (_gatherRaces.Count > 50) _gatherRaces.RemoveAt(0);
        if (ok) GatherBarOk++; else GatherBarFailed++;
        // the game's daily limit counts every attempt (patch notes 2026-10-28: "the number of times players can gather"), a failed one
        // too: nothing says a failed gather is free. Only races on the live clock count: a replay's times are the recording's.
        // While the game's data counts gathering, each attempt it tells is the count (DrainGathers) and the race isn't.
        if (Packets?.CountingGathers(now) != true) GatherDayAdd(now);
        CrashLog.Note($"gathering bar: {(combo ? "upgrade roll " : "")}{(ok ? "success" : "fail")} ({bars})");
        GatherOutcome(now, ok, combo);
    }

    // combo: the panel's blue tint, the third sign of an upgrade roll (RaceKind)
    void CraftBarRace(DateTime now, bool ok, bool tint, string bars)
    {
        var prevRace = _lastBarRaceAt;
        _lastBarRaceAt = now;
        QueueTick(now);
        if (!_queueOpen) QueueStart(now);
        var (combo, unseen, why) = RaceKind(now, tint);
        // a craft the count passed that finished in an instant (a critical success) is counted before this one
        if (unseen > 0) { int left = CreditQuick(prevRace, now, unseen, why); if (left != unseen) { why = $"{why}; {unseen - left} of them a critical success, counted"; unseen = left; } }
        if (why.Length > 0) bars += "; " + why;
        if (QueueHolds)
        {
            // the queue's recipe isn't settled yet: the craft waits for it (one queue, one recipe)
            _heldRaces.Add((now, ok, combo, unseen, bars));
            CrashLog.Note($"crafting panel: {(combo ? "combo roll " : "")}{(ok ? "success" : "fail")}, held until this queue's recipe is read ({bars})");
            QueueViewNow();
            return;
        }
        CrashLog.Note($"crafting panel: {(combo ? "combo roll " : "")}{(ok ? "success" : "fail")} for {(_panelRecipe.Length > 0 ? _panelRecipe : "an unread recipe")} ({bars})");
        PanelRace(_panelRecipe, ok, combo, now, _panelLevel, _queueId, unseen: unseen, why: bars);
    }

    /// <summary>
    /// What the crafting panel's bars finish this pass, behind the scene gate: a crafting panel's race is a craft
    /// (craft_panel: the Crafting scene only), any other panel's is a gathering bar (gather_bar: the world).
    /// </summary>
    Task CraftPanelDue()
    {
        if (_probe is not { } p) return Task.CompletedTask;
        var (bmp, region, s, now) = (p.Bmp, p.Region, p.Sample, p.At);
        try
        {
            if (!_panelIsCraft)
            {
                if (!Runs("gather_bar") || GatherBarOff(now)) return Task.CompletedTask;
                // a node being gathered: its bar's outcome, for the audit (a stopped gather's bar never fills: no outcome)
                if (_gatherBar.Feed(now, s) is { } go) GatherBarRace(now, go.Ok, go.Combo, $"success bar {s.Success:P0}, fail bar {s.Fail:P0}");
                return Task.CompletedTask;
            }
            if (!Runs("craft_panel")) return Task.CompletedTask;
            if (!_craftSeen) { _craftSeen = true; ReportLayout(); }
            // the panel's picture for a miscount report (the panel's own strip only, at most once a second)
            if (ReportBuffer.Keeps("craft")) try { Report.Picture("craft", bmp, region.Location, now, minGapSeconds: 1); } catch (Exception ex) { CrashLog.Write("report picture", ex); }
            CraftingPass(now);
            PanelSample(now, s);
        }
        catch (Exception ex) { CrashLog.Write("crafting panel", ex); }
        return Task.CompletedTask;
    }

    /// <summary>The crafting panel is on screen, making this recipe (also what replay and the tests feed).</summary>
    internal void PanelUp(string recipe, DateTime now)
    {
        foreach (var e in new[] { Engine, Secondary, CraftView }.Concat(Views())) e?.CraftPanelSeen(recipe, now);
    }

    /// <summary>
    /// One finished race of the panel's Success and Fail bars: the only way a craft is counted (Steven, 2026-10-23: "if u
    /// dont see the crafting bars why the fuck are u adding it to a craft window"). Also what replay and the tests feed.
    /// </summary>
    // makes: what the craft made when something other than the recipe book says it (a hidden craft's pop-up, HiddenCraftRows);
    // why: the reads log's reason, carried on the feed line so its card can say it (Steven, 2026-11-04)
    // fromPackets: told by the game's traffic (TrackerSession.Packets.cs); while that counts crafts, the panel's own races are left out
    internal void PanelRace(string recipe, bool ok, bool combo, DateTime now, int level = 0, int queue = 0, int? makes = null, int unseen = 0, string why = "", bool fromPackets = false)
    {
        // a craft finished, on screen or in the game's word: the activity may be Crafting now (CraftingNow), whichever counts it
        CraftDone(now);
        if (!fromPackets) UpdateDoing(now);   // the game's craft is told a little after it happened: the next pass's look picks it up
        if (!fromPackets && PacketsHaveCraft(now, $"{(combo ? "combo roll " : "")}{(ok ? "success" : "fail")} for {(recipe.Length > 0 ? recipe : "an unread recipe")}")) return;
        // this queue's tallies for the live line on the HUD and the Crafting page (CraftQueue)
        if (queue > 0 && queue == _queueId && _queueOpen) { if (ok && !combo) _queueOk++; if (ok && combo) _queueCombo++; QueueViewNow(); }
        PanelUp(recipe, now);
        var ev = new CraftResult(now, recipe, ok, combo) { Via = SessionEngine.CraftPanelVia, Makes = makes ?? (recipe.Length >= 2 ? RecipeBook.YieldFor(recipe, level) : null), Queue = queue, Unseen = unseen };
        Count(ev);
        CraftView.Apply(ev);
        Accuracy.Add("craft_panel");
        Report.Counted(now, $"craft {(ok ? "success" : "fail")}{(combo ? " (combo)" : "")}: {(recipe.Length > 0 ? recipe : "?")}", ev.Via);
        // the line's amount is what the craft made (10 for a ×10 Orichalcum Ingot), as its Makes says; never a flat 1
        Live.Add(new FeedLine(now, FeedTab.Crafting, "craft", recipe, ok && !combo && ev.Makes is int mk && mk > 0 ? mk : 1, Ok: ok, Via: ev.Via, Where: "Crafting", Makes: ev.Makes ?? 0, Combo: combo, Why: why));
        try { Parsed?.Invoke(ev); } catch (Exception ex) { CrashLog.Write("parsed event", ex); }
    }

    async Task TargetDueAsync()
    {
        if ((DateTime.UtcNow - _targetAt).TotalSeconds < 1) return;   // every second: a fast kill is over in two or three
        _targetAt = DateTime.UtcNow;
        if (GameRect is not { } g) return;
        try
        {
            var cover = Cover(TargetReader.Strip(g));
            bool own = cover != null && cover.StartsWith("Kinah Ledger");
            // the panel (or this window) over part of the band is read through: its own labels are never on the enemy list.
            // Only when no enemy has been read for a minute does the window ask to drag it aside.
            if (cover == null || own)
            {
                // while the game's data names the enemies, the band is read for window titles only (TrackerSession.Enemies.cs)
                await Target.TickAsync(g, names: !GameNamesEnemies(DateTime.UtcNow));
                // another target: the next loot list capture is recognized whatever its pixels (ocr.list_skip_same)
                if (Target.Name != _targetSeen) { _targetSeen = Target.Name; ScreenChanged(DateTime.UtcNow); }
                BossTick(DateTime.UtcNow);
                TargetNote = own && (Target.Name == null || (DateTime.UtcNow - Target.NameAt).TotalSeconds > 60) ? "the panel sits over the target bar; drag it aside if enemies don't show" : "";
            }
            else TargetNote = cover!.StartsWith("the game") ? "" : cover + " covers the target bar";
        }
        catch (Exception ex) { CrashLog.Write("target bar", ex); }
    }

    /// <summary>
    /// The zone on its own clock, whether or not the chat can be read: every ZoneEverySec while a zone is known, every
    /// 30 seconds while none is ("not read yet"), as long as nothing covers the minimap corner.
    /// </summary>
    bool _rewardWasOpen;
    async Task ZoneDueAsync()
    {
        int every = Engine.Zone == null ? 5 : _settings.Ocr.ZoneEverySec;   // no zone yet (a menu, a loading screen): try again every 5 s, as long as it takes
        // inside an event or expedition, every 3 s: when it ends the game moves the player on, and what drops there must
        // never land in the event (Steven, 2026-10-22). A reward screen closing is read at once (below).
        if (ZoneLocator.KindOf(Engine.Zone) != null) every = Math.Min(every, 3);
        bool rewardNow = Target.RewardOpen(DateTime.UtcNow);
        if (_rewardWasOpen && !rewardNow) _zoneAt = DateTime.MinValue;
        _rewardWasOpen = rewardNow;
        if ((DateTime.UtcNow - _zoneAt).TotalSeconds < every) return;
        var game = GameWindow.Find(_settings.ProcessHints);
        GameRect = game ?? GameRect;
        if (game is not { } g) { _zoneAt = DateTime.UtcNow; return; }
        // the panel over the game steps aside for the read when it sits on the minimap corner; the minimap then has its own
        // cover check: another window over it alone keeps the last zone and lets the chat be read
        // read from the game's own frames, the panel isn't in the picture: no stepping aside, no flicker
        async Task Read() { if (Cover(ZoneLocator.Strip(g)) == null) await ReadZone(g); else _zoneAt = DateTime.UtcNow; }
        if (WindowCapture.Active) await Read();
        else await Ui.HudWindow.HiddenIfOver(ZoneLocator.Strip(g), Read);
    }

    public async Task StopAsync()
    {
        OfferBest();   // the window closing ends the stay in this zone too
        _cts.Cancel();
        if (_loop != null) { try { await _loop; } catch (Exception) { /* loop ended */ } }
        FlushVotes();   // lines still waiting for their vote count as read, before the run closes
        CommitHeld();   // and a rare pickup still waiting for its second read
        TableWitnessDue(DateTime.UtcNow, force: true);   // and a reward picture waiting for its chat, on what came
        lock (_chatShotLock) { _chatShot?.Dispose(); _chatShot = null; }
        Instances.Close();
        Engine.Finish();
    }

    /// <summary>
    /// Counts the lines still waiting for a vote (a stop, the end of a replay): the last read once more, just after the
    /// vote's time is up, so they go through the same path as any other line, reward screen and crafting window included.
    /// </summary>
    internal void FlushVotes(DateTime? at = null)
    {
        var t = (at ?? DateTime.UtcNow).AddSeconds(ChatVoter.MaxSeconds + 0.1);
        if (_voter.Waiting > 0 && _prevRead.Count > 0) ProcessChat(new List<string>(_prevRead), t);
        ReleasePayouts(t, final: true);
        if (_kina.Readings > 0) SettleKina(_kina.Flush(t), t);
        CommitHeld();
        ReleaseRepeats(t.AddSeconds(ItemRepeatGuard.HoldSeconds), final: true);   // item lines still waiting for a second pickup's witness
        // pickups whose count no read showed twice: one each, logged. After the repeat guard's last word, so a line it left
        // out (its watch dropped) is never "1 assumed"
        foreach (var w in _counts.Flush()) CountAssumed(w.Raw);
        ReleaseAwaiting(t.AddSeconds(WitnessWaitSeconds), final: true);   // a stop or the end of a replay: decided now
        foreach (var e in new[] { Engine, Secondary }.Concat(Views())) e?.SettleQuest(t, final: true);
        FlushCraftQueue(at ?? DateTime.UtcNow);   // crafts still waiting for their queue's recipe, under its best guess
    }

    // ---- two witnesses for a drop (Steven's rule: no single-signal counting; the audit of 2026-10-23) ----
    // Claims, cubes, mail, storage, quest items and wardrobe unlocks print "acquired" like a drop, and new ones turn up
    // with every patch. What they never have is a kill or a gather: an enemy's Kinah, Soul Points or Soul Crystal line, a
    // soul row, the quest counter moving, or a gather. So out in the world an item line waits up to a few seconds for one,
    // either side of it, and without one it is a reward, not a drop. Rare drops keep their own rule (always counted).
    readonly List<(GameEvent Ev, DateTime At)> _awaiting = new();
    readonly List<DateTime> _witnessAt = new();
    static double WitnessSeconds => Update.RemoteConfig.Current.WitnessSeconds;
    const double WitnessWaitSeconds = 8;

    bool NeedsWitness(ItemAcquired a, bool made, bool crafting) =>
        WitnessSeconds > 0 && !InRunFor(a) && _boss == null && !made && !IsGatherMaterial(a.ItemId) && !IsRare(a.ItemId) && !RunTakes(a);

    /// <summary>
    /// The open run takes this pickup on its own rules, with no kill or gather to witness it: inside it while the minimap
    /// names no listed zone, or just out of it when it looks like the run's reward (InstanceLog.Route). Hidden Lugi's and
    /// Urugugu Canyon's rewards print after the game has moved the player out (2026-10-22/23).
    /// </summary>
    bool RunTakes(GameEvent ev) =>
        Instances.Current is { } r && r.Kind != InstanceLog.WorldBoss && ZoneLocator.KindOf(Zone) == null
        && (r.Leaving ? Instances.WouldTake(ev, _batch, Target.RewardOpen(ev.Time)) : Zone == null || Zone == SessionEngine.UnknownZone);

    void Witness(DateTime t) { lock (_witnessAt) { _witnessAt.Add(t); _witnessAt.RemoveAll(w => (t - w).TotalSeconds > 120); } }

    bool Witnessed(DateTime t) { lock (_witnessAt) return _witnessAt.Any(w => Math.Abs((w - t).TotalSeconds) <= WitnessSeconds); }

    /// <summary>Items waiting for a kill or a gather: counted once one is seen, a reward once the wait is over.</summary>
    internal void ReleaseAwaiting(DateTime now, bool final = false)
    {
        List<(GameEvent Ev, DateTime At)> due;
        lock (_awaiting)
        {
            if (_awaiting.Count == 0) return;
            due = _awaiting.Where(x => final || Witnessed(x.Ev.Time) || (now - x.At).TotalSeconds > WitnessWaitSeconds).ToList();
            foreach (var d in due) _awaiting.Remove(d);
        }
        foreach (var (ev, _) in due)
        {
            if (Witnessed(ev.Time)) { Commit(ev); continue; }
            if (ev is ItemAcquired a) CrashLog.Note($"{_items.NameOf(a.ItemId)} x{a.Count}: no kill or gather within {WitnessSeconds:0} s of it, so a claim, a box or the inventory; not a drop");
            Commit(_parser.AsReward(ev));
        }
    }

    /// <summary>The player's region key and server label ("na_e", "Siel (Elyos)"), sent with the run so the site can keep drops per server.</summary>
    public string RegionKey { get; set; } = "";
    public string Server { get; set; } = "";

    public Task<bool> UploadAsync(Settings s) => UploadAsync(s, Engine, Kind, Activity);

    /// <summary>
    /// A chunk of the always-on count as it would be sent, with the finished runs that were waiting taken along. The caller
    /// sends it (GameWatcher keeps it for the next try when the site isn't reached), so the runs are not put back here.
    /// </summary>
    public RunPayload BuildChunk(Settings s, SessionEngine e, string kind, string activity) =>
        RunPayload.Build(e, s, kind, activity, RegionKey.Length > 0 ? RegionKey : s.Region, Server, _items, KeepUnread(Instances.TakeUnshared(e.Started)));

    /// <summary>
    /// Sends the runs that finished since the last send, on their own, when the site takes that (RemoteConfig.RunSync):
    /// each expedition, Transcendence and event reaches the profile the moment it ends, not with the next farming chunk.
    /// A send that doesn't reach the site puts them back for the next try. False when nothing went.
    /// </summary>
    public async Task<bool> SendRunsAsync(Settings s)
    {
        // a run that closed with its rewards not read is read once more from its kept pictures, in the background, before
        // it is sent or parked (and on the first pass after a start, the last session's within RunsSendHours)
        RetryUnreadRuns(s);
        await SendCorrectionsAsync(s);
        await SendQuestsAsync(s);
        if (!Update.RemoteConfig.Current.RunSync || !s.Upload.Enabled || string.IsNullOrWhiteSpace(s.Upload.Endpoint) || Instances.UnsharedCount == 0) return false;
        if ((DateTime.UtcNow - _runsSentAt).TotalSeconds < 30) return false;
        _runsSentAt = DateTime.UtcNow;
        var runs = KeepUnread(Instances.TakeUnshared(DateTime.UtcNow.AddHours(-RunsSendHours)));
        var pay = InstanceRunPayload.From(runs, id => _items.KeyOf(id), id => ReportedDrops.Has(_items.NameOf(id)), _items.BoundId);
        if (pay == null)
        {
            if (runs.Count > 0) CrashLog.Note($"runs not sent: {string.Join(", ", runs.Select(r => $"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}"))}: in no listed area, or under a second or over {InstanceRunPayload.MaxSeconds / 3600} h");
            return false;
        }
        var batch = RunPayload.RunsOnly(RegionKey.Length > 0 ? RegionKey : s.Region, Server, _items, pay);
        bool ok = await Uploader.SendAsync(batch, s.Upload);
        if (!ok) Instances.Restore(runs);
        else { RunPayload.Took(batch); _questsSentAt = DateTime.UtcNow; }
        CrashLog.Note(ok ? $"runs sent on their own: {string.Join(", ", pay.Select(r => r.zone))}{(batch.quests is { Count: > 0 } q ? $", with {q.Count} quest(s)" : "")}" : "runs not sent: the site didn't answer; kept for the next try");
        return ok;
    }
    DateTime _runsSentAt = DateTime.MinValue;

    /// <summary>How long completed quests wait for another send to ride with before they go on their own.</summary>
    public const double QuestsAloneMinutes = 10;
    DateTime _questsSentAt = DateTime.UtcNow;

    /// <summary>
    /// The completed quests on their own, when some wait and nothing has carried any for <see cref="QuestsAloneMinutes"/>: a
    /// runs-only batch with no runs (a day of dungeons sends no farming, 2026-11-13 to 16). 50 a send; the next goes after
    /// the same wait, so a backlog drains without flooding the site.
    /// </summary>
    async Task SendQuestsAsync(Settings s)
    {
        if (!Update.RemoteConfig.Current.RunSync || !s.Upload.Enabled || string.IsNullOrWhiteSpace(s.Upload.Endpoint)) return;
        await SendBacklogAsync(s);
        if ((DateTime.UtcNow - _questsSentAt).TotalMinutes < QuestsAloneMinutes) return;
        if (RunPayload.QuestsPending?.Invoke() is not { Count: > 0 }) return;
        _questsSentAt = DateTime.UtcNow;
        var batch = RunPayload.RunsOnly(RegionKey.Length > 0 ? RegionKey : s.Region, Server, _items, new List<InstanceRunPayload>());
        bool ok = await Uploader.SendAsync(batch, s.Upload);
        if (ok) RunPayload.Took(batch);
        CrashLog.Note(ok ? $"quests sent on their own: {batch.quests?.Count ?? 0}" : $"quests not sent: {Uploader.LastError}; tried again in {QuestsAloneMinutes:0} minutes");
    }

    /// <summary>
    /// The other characters' completed quests (Session/QuestBacklog.cs), each batch under its own character: the one whose
    /// oldest waiting quest is the oldest, 50 a send, one send every <see cref="QuestsAloneMinutes"/>. Its own clock, so the
    /// current character's sends (with farming, runs or alone) never hold it back. Steven, 2026-11-17: Swoles had 117
    /// waiting and SwolyDaBooly 134, sent only once each was played again.
    /// </summary>
    async Task SendBacklogAsync(Settings s)
    {
        if ((DateTime.UtcNow - _backlogSentAt).TotalMinutes < QuestsAloneMinutes) return;
        _backlogSentAt = DateTime.UtcNow;   // the folders are read once a wait, whether or not anything is in them
        if (RunPayload.QuestsBacklog?.Invoke() is not { } next || next.Quests.Count == 0) return;
        // filed under its own server when it has one (a character on another server is another character)
        var batch = RunPayload.QuestsFor(RegionKey.Length > 0 ? RegionKey : s.Region, next.Server.Length > 0 ? next.Server : Server, next.Who, next.Quests);
        bool ok = await Uploader.SendAsync(batch, s.Upload);
        if (ok) RunPayload.Took(batch);
        CrashLog.Note(ok ? $"quests of {next.Who.name ?? next.Who.id} (not played now) sent: {next.Quests.Count}" : $"quests of {next.Who.name ?? next.Who.id} not sent: {Uploader.LastError}; tried again in {QuestsAloneMinutes:0} minutes");
    }
    /// <summary>The first look waits a minute after a start, so the window has loaded its characters.</summary>
    DateTime _backlogSentAt = DateTime.UtcNow.AddMinutes(1 - QuestsAloneMinutes);

    /// <summary>
    /// Sends the runs the gear repair changed (InstanceLog.RepairGear) once more, each marked as a correction of the copy
    /// the site already holds, so the site takes the old counts back instead of adding a second run. A send the site doesn't
    /// take (unreachable, or a site from before corrections, which refuses a run of 0 seconds) is tried again half an hour
    /// later; one it takes clears the mark in instances.jsonl.
    /// </summary>
    async Task SendCorrectionsAsync(Settings s)
    {
        if (!Update.RemoteConfig.Current.RunSync || !s.Upload.Enabled || string.IsNullOrWhiteSpace(s.Upload.Endpoint)) return;
        if ((DateTime.UtcNow - _correctionsAt).TotalMinutes < 30) return;
        // a run whose only change is counts the re-read raised waits for a site that takes corrections that add
        var todo = Instances.Resends.Where(r => r.RepairedFrom.Count > 0 || RunCorrection.AddsTaken).Take(InstanceRunPayload.MaxRuns).ToList();
        if (todo.Count == 0) return;
        _correctionsAt = DateTime.UtcNow;
        var pay = InstanceRunPayload.From(todo, id => _items.KeyOf(id), id => ReportedDrops.Has(_items.NameOf(id)), _items.BoundId)?.Where(p => p.correction != null).ToList();
        if (pay == null || pay.Count == 0)
        {
            foreach (var r in todo) Instances.Resent(r);
            CrashLog.Note($"corrected runs not sent again: {string.Join(", ", todo.Select(r => $"{r.Label} {r.Start.ToLocalTime():MMM d HH:mm}"))}: in no listed area, or nothing left to correct");
            return;
        }
        var fixBatch = RunPayload.RunsOnly(RegionKey.Length > 0 ? RegionKey : s.Region, Server, _items, pay);
        bool ok = await Uploader.SendAsync(fixBatch, s.Upload);
        if (ok) { foreach (var r in todo) Instances.Resent(r); RunPayload.Took(fixBatch); }
        CrashLog.Note(ok ? $"corrected runs sent again: {string.Join(", ", todo.Select(r => $"{r.Label} {r.Start.ToLocalTime():MMM d HH:mm}"))}" : $"corrected runs not sent: {Uploader.LastError}; tried again in half an hour");
    }
    DateTime _correctionsAt = DateTime.MinValue;

    /// <summary>How old a finished run may be and still go to the site from the queue.</summary>
    public const double RunsSendHours = 6;

    // ---- runs whose rewards were not read (2026-10-24) ----
    // InstanceRunPayload.From leaves out a run whose rewards or coin weren't read; such a run used to leave the queue with
    // the rest and vanish. Now: an event run among them is first read once more from the pictures kept of its reward screen
    // (EventShotRecovery, in the background, so the reading loop never waits on it); read, it goes up like any run. Not
    // read, or not an event, it is parked (InstanceLog.Park: a log line, runs_unsent, instances.jsonl) for
    // `replay-event-shots`. On a start, the last session's unread event runs get the same one retry.
    Task? _retryTask;
    bool _retriedOnStart;

    /// <summary>Starts the one background retry of unread event runs, when there are any and none is running.</summary>
    void RetryUnreadRuns(Settings s)
    {
        if (_retryTask is { IsCompleted: false }) return;
        var since = _retriedOnStart ? DateTime.MaxValue : DateTime.UtcNow.AddHours(-RunsSendHours);
        _retriedOnStart = true;
        var todo = Instances.ToRetry(since);
        if (todo.Count == 0) return;
        _retryTask = Task.Run(async () =>
        {
            foreach (var r in todo)
            {
                var pics = EventShotRecovery.PicturesFor(r);
                try
                {
                    // no pictures: a partly read run goes up as it was read; one not read is parked below
                    if (pics.Count == 0) { if (!r.KinahUnknown) Instances.Requeue(r); continue; }
                    var res = await EventShotRecovery.ReadKeptAsync(r, s, _items, server: Server);
                    if (!res.Read) { CrashLog.Note($"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}: read again from {pics.Count} kept picture(s), still not read"); if (!r.KinahUnknown) Instances.Requeue(r); continue; }
                    // a partly read run: the pictures' read replaces the live one only when it reads more slots (or the same with fewer not read)
                    if (TakeReread(r, res.Run))
                        CrashLog.Note($"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}: read again from {pics.Count} kept picture(s): {res.Slots} slot(s), {res.Unknown} not read, {res.AbyssPoints:N0} Abyss Points{(r.PartlyRead ? " (still partly read)" : "")}");
                    else CrashLog.Note($"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}: read again from {pics.Count} kept picture(s): {res.Slots} slot(s), {res.Unknown} not read; the live read ({r.PictureSlots} slot(s), {r.SlotsUnread} not read) is kept");
                    if (!r.KinahUnknown) Instances.Requeue(r);
                }
                catch (Exception ex) { CrashLog.Write("unread run retry", ex); }
                finally
                {
                    r.Pictures = pics; r.Retried = true; Instances.Save(r);
                    // still not read: one in the queue is parked by the next send; one from the last session, here
                    if (r.KinahUnknown && !Instances.Queued(r)) Instances.Park(r, pics);
                }
            }
        });
    }

    /// <summary>
    /// A read of a run's kept pictures onto the run: always for one whose rewards weren't read; for a partly read one only
    /// when it read more slots than the live read, or as many with fewer not read. Either way when the two disagree on
    /// which event cards were received: the read of the pictures saw the whole screen to its end, the live read may have
    /// filed early or from a card mid-flip (2026-10-30 11:04 Defend Shugo Merchants: live, card 5 received, 54 slots; the
    /// pictures, card 5 gold, 40; the 54 were kept for being more, 14 slots of a card the player never got). True when taken.
    /// </summary>
    internal static bool TakeReread(InstanceRun r, InstanceRun read)
    {
        // its rewards are the game's own item data (2026-11-15): no read of a picture replaces them
        if (!read.FromPicture || r.FromGame) return false;
        bool otherCards = r.CardsReceived.Length > 0 && read.CardsReceived.Length > 0 && r.CardsReceived != read.CardsReceived;
        bool better = otherCards || r.KinahUnknown || !r.FromPicture || read.PictureSlots > r.PictureSlots || (read.PictureSlots == r.PictureSlots && read.SlotsUnread < r.SlotsUnread);
        if (otherCards) CrashLog.Note($"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}: the live read had cards {r.CardsReceived} received, the read of its kept pictures cards {read.CardsReceived}: the pictures' read is taken (the whole screen, to its end)");
        // a place both reads named as the same item with another count (2026-10-25 18:06: Abyss Points x340 live, x320 from
        // the pictures at 18:07:41): the later read doesn't replace the earlier, and the earlier doesn't stand either. Two
        // reads with other cards received hold other lists: nothing to compare
        var differ = otherCards ? new List<(string Place, long Id, bool Bound, int A, int B)>() : CountsDiffer(r.PictureCounts, read.PictureCounts);
        if (better) r.TakeRewardsFrom(read);
        foreach (var (place, id, bound, mine, theirs) in differ) PlaceNotRead(r, place, id, bound, better ? theirs : mine, better ? mine : theirs);
        return better;
    }

    /// <summary>The places two reads of one screen named as the same item with different counts: (place, item, bound, count in the first, in the second).</summary>
    internal static List<(string Place, long Id, bool Bound, int A, int B)> CountsDiffer(IEnumerable<string> a, IEnumerable<string> b)
    {
        static (string Place, long Id, bool Bound, int N)? P(string s)
        {
            var p = s.Split('|');
            return p.Length == 4 && long.TryParse(p[1], out var id) && bool.TryParse(p[2], out var bd) && int.TryParse(p[3], out var n) ? (p[0], id, bd, n) : null;
        }
        static string Card(string place) => place.Split('.')[0];
        var mine = a.Select(P).Where(x => x != null).Select(x => x!.Value).ToList();
        var theirs = b.Select(P).Where(x => x != null).Select(x => x!.Value).ToList();
        // a card is compared only when its places line up: every place both reads named holds the same item in both. And a
        // count the other read shows for the same item elsewhere on the card is a list placed differently, not a misread (a
        // list one row off sets a Centuryroot Token x30 where the other read has its x20 neighbour)
        var lined = mine.Select(m => Card(m.Place)).Distinct()
            .Where(c => mine.Where(m => Card(m.Place) == c).All(m => theirs.FirstOrDefault(x => x.Place == m.Place) is var o && (o.Place == null || o.Id == m.Id)))
            .ToHashSet();
        var res = new List<(string, long, bool, int, int)>();
        foreach (var m in mine.Where(m => lined.Contains(Card(m.Place))))
        {
            var t = theirs.FirstOrDefault(x => x.Place == m.Place && x.Id == m.Id);
            if (t.Place == null || t.N == m.N) continue;
            if (theirs.Any(x => Card(x.Place) == Card(m.Place) && x.Id == m.Id && x.N == m.N) || mine.Any(x => Card(x.Place) == Card(m.Place) && x.Id == m.Id && x.N == t.N)) continue;
            res.Add((m.Place, m.Id, m.Bound, m.N, t.N));
        }
        return res;
    }

    /// <summary>One place of a run's picture not read after all: its count (<paramref name="kept"/>) out of the run, one slot not read to look at.</summary>
    static void PlaceNotRead(InstanceRun r, string place, long id, bool bound, int kept, int other)
    {
        var into = bound ? r.BoundItems : r.Items;
        if (into.GetValueOrDefault(id) >= kept) { if ((into[id] -= kept) == 0) into.Remove(id); if (bound) r.Bound -= kept; }
        r.SlotsUnread++; r.UnknownItems++;
        r.UnknownSlots.Add($"{place} · x{kept} or x{other}: two reads of the screen disagreed");
        r.PictureCounts.RemoveAll(s => s.StartsWith(place + "|", StringComparison.Ordinal));
        if (r.Kind == "Event") r.PartlyRead = true;
        CrashLog.Note($"{r.Label} {r.Start.ToLocalTime():HH:mm:ss}: {place} read x{kept} and x{other} in two reads of its reward screen: neither is taken, the slot is not read");
    }

    /// <summary>
    /// The runs to send, without those whose rewards were not read: an event run not yet read again from its pictures goes
    /// back in the queue for that (<see cref="RetryUnreadRuns"/>); any other is parked, one log line each.
    /// </summary>
    internal List<InstanceRun> KeepUnread(List<InstanceRun> runs)
    {
        var send = new List<InstanceRun>(); var wait = new List<InstanceRun>();
        foreach (var r in runs)
        {
            // a partly read event run waits for its one read again from its pictures too, then goes up flagged (never parked)
            if (r.Kind == "Event" && !r.Retried && (r.KinahUnknown || r.PartlyRead)) wait.Add(r);
            else if (!r.KinahUnknown) send.Add(r);
            else Instances.Park(r, r.Pictures.Count > 0 ? r.Pictures : EventShotRecovery.PicturesFor(r));
        }
        if (wait.Count > 0) Instances.Restore(wait);
        // how much of each run the game's own numbers backed up, worked out as it goes (the payload's acc)
        foreach (var r in send) { try { r.Acc ??= Score.ForRun(r); } catch (Exception ex) { CrashLog.Write("run accuracy", ex); } }
        return send;
    }

    /// <summary>
    /// Shares one engine's totals (a farming run, or a chunk of the always-on count) under the given kind, with the
    /// expedition and event runs that finished meanwhile. Under five minutes or empty: nothing is sent. A send that
    /// doesn't reach the site puts the runs back for the next one; with sharing off they are let go, never sent later.
    /// </summary>
    public async Task<bool> UploadAsync(Settings s, SessionEngine e, string kind, string activity)
    {
        if (e.Elapsed.TotalMinutes < 5 || e.Events == 0) return false;
        var runs = KeepUnread(Instances.TakeUnshared(e.Started));
        var payload = RunPayload.Build(e, s, kind, activity, RegionKey.Length > 0 ? RegionKey : s.Region, Server, _items, runs);
        bool ok = await Uploader.SendAsync(payload, s.Upload);
        if (!ok && s.Upload.Enabled && !string.IsNullOrWhiteSpace(s.Upload.Endpoint)) Instances.Restore(runs);
        if (ok) RunPayload.Took(payload);   // the completed quests the batch carried (phase 2)
        // the reading health since the last report goes with the run (numbers, item names as read, the layout)
        try { await AccuracyClient.SendAsync(s.Upload); } catch (Exception ex) { CrashLog.Write("accuracy report", ex); }
        return ok;
    }
}

/// <summary>What the window remembers between runs, kept per user.</summary>
public sealed class UserPrefs
{
    public string Activity { get; set; } = "Open world";
    public string Place { get; set; } = "";
    public bool Hud { get; set; } = true;
    /// <summary>How solid the panel over the game is, 0.3 to 1.</summary>
    public double HudOpacity { get; set; } = 0.9;
    public bool Share { get; set; } = true;
    /// <summary>Keep the last minute of chat and loot list pictures for miscount reports (ReportBuffer). Off until the player says yes: they can show other players' names.</summary>
    public bool ReportFrames { get; set; }
    /// <summary>Send a miscount report's loot list and crafting panel pictures (never the chat) to the site, where they become replay tests. Off until the player turns it on.</summary>
    public bool SendReportFrames { get; set; }
    /// <summary>Help improve counting (Options › Sharing): confirmed reads and small item crops become training pairs (Session/LabelWriter.cs). On by default, said once on first run.</summary>
    public bool HelpImproveCounting { get; set; } = true;
    /// <summary>Options › Sharing › Show my boss bests on my kinahledger.com profile (2026-11-15, Upload/BossBests.cs): your own best kill per boss goes to your signed-in profile. Off until the player turns it on.</summary>
    public bool ShareBossBests { get; set; }
    /// <summary>The switch above went off and the site hasn't been told to forget the bests yet: the next upload tells it.</summary>
    public bool BossBestsClearPending { get; set; }
    /// <summary>Options › Reading › Show accuracy details (0.8.34): the Accuracy chip, its counts and the panel and Discord lines. Off, a player sees only things to look at.</summary>
    public bool ShowAccuracy { get; set; }
    /// <summary>Share (0.9.3): the character name on the picture. Off until the player turns it on; the name is the one they typed in the sheet.</summary>
    public bool ShareShowName { get; set; }
    public string ShareName { get; set; } = "";
    /// <summary>True once the one-time "Help improve counting" notice was answered.</summary>
    public bool CountingNoticeSeen { get; set; }
    /// <summary>True once the player chose the chat by hand; auto-detection then stays off until they switch back.</summary>
    public bool ManualChat { get; set; }
    /// <summary>No longer used: the window is always the live count, with setup in Options. Kept so older ui.json files load.</summary>
    public bool Compact { get; set; }
    /// <summary>The Drops and Gathered sections both show at once; each folds to its header on a click, and stays folded.</summary>
    public bool DropsOpen { get; set; } = true;
    public bool GatherOpen { get; set; } = true;
    public bool MobsOpen { get; set; } = true;
    /// <summary>Soul Crystals sit folded at the bottom until opened.</summary>
    public bool PetsOpen { get; set; }
    /// <summary>
    /// Always on since 0.10.70 (Steven, 2026-11-13: "i dont like the 'this zone' toggle - just have it be a sub number of the
    /// greater number and have one screen"): the window counts across zones until a break, and says the place's share beside
    /// each figure. Kept so an older ui.json still reads; what it says is ignored.
    /// </summary>
    public bool AllZones { get => true; set { } }
    /// <summary>True once AllZones took its 0.10.43 default: a ui.json from before has it off only because off was the old default.</summary>
    public bool AllZonesDefaulted { get; set; }
    /// <summary>The Today strip over Farming and Events (0.8.50) opened to its loot; folded to its one line until opened.</summary>
    public bool TodayOpen { get; set; }
    /// <summary>The Odds column as a percentage ("4.9%") instead of "1 in 21"; a click on its header switches.</summary>
    public bool OddsAsPercent { get; set; }
    /// <summary>How the loot slots are ordered, on LOOT and the Events page's TODAY strip: "worth" (the default), "amount" or "quality" (Session/TodayLoot.cs, LootOrder).</summary>
    public string LootSort { get; set; } = LootOrder.Worth;
    /// <summary>The order of the runs on the Expeditions and events page: "newest" (the default), "best", "place" or "longest" (Session/TodayLoot.cs, RunsOrder).</summary>
    public string RunsSort { get; set; } = RunsOrder.Newest;
    /// <summary>No longer read since 0.8.55: the window always opens on Farming. Kept so older ui.json files load.</summary>
    public string Part { get; set; } = "Farming";
    /// <summary>Options › General › Switch pages to what I'm doing (0.8.55): the window shows Farming, Crafting or Events as the activity changes (Session/PageFollow.cs). Off: it stays on the page the player picks.</summary>
    public bool FollowActivity { get; set; } = true;
    /// <summary>Options › General › Quests (2026-11-08): the quest rows on Next up, the Quests page, the points and their upload. On by default.</summary>
    public bool Quests { get; set; } = true;
    /// <summary>Options › General › Compare zones and runs (0.9.3, Session/Compare.cs): Days | Zones and Days | Places on the Week sides, your usual here, a run against your runs there. Off by default: the base app stays light.</summary>
    public bool CompareZones { get; set; }
    /// <summary>Options › General › Show amounts before the Market fee (0.9.9): every figure is the sale's gross, not what the seller keeps. Off by default.</summary>
    public bool ShowGross { get; set; }
    /// <summary>
    /// Options › General › Show a recap when a run ends (Steven, 2026-11-04): a card with the run's time, Kinah, loot and
    /// best drop when a farming run stops or an expedition or event closes (Ui/MainWindow.Recap.cs). On by default.
    /// </summary>
    public bool RunRecap { get; set; } = true;
    /// <summary>
    /// Options › Game reading › Explain each count (Steven, 2026-11-04: "Explain this should be an option you can turn on, in
    /// dev mode or something"): a counted line's card says why it was counted and a recipe's last tries carry their reasons
    /// (FeedLine.Why). Off by default: it is for checking the reading. The reasons are kept either way.
    /// </summary>
    public bool ExplainCounts { get; set; }
    /// <summary>
    /// Options › Game reading › Inventory details (2026-11-14, Steven: minimal by default): the Inventory window also says what is
    /// bound, what has no price and the change since the start, and the items' prices on hover. Off by default: the window
    /// shows the worth and the items.
    /// </summary>
    public bool InventoryDetails { get; set; }
    /// <summary>
    /// Options › Game reading › Read the game's network traffic (2026-11-13, Packets/PacketReader.cs): the Kinah balance from
    /// the game server's own messages, beside the screen, logged against the chat's count. On by default; it changes no
    /// count yet, and with neither Npcap nor administrator it is simply off.
    /// </summary>
    public bool PacketReading { get; set; } = true;
    /// <summary>
    /// The first-session checklist on the Farming feed is done or skipped (Steven, 2026-11-04, Ui/MainWindow.Onboard.cs).
    /// Set at once for a player with saved runs, so nobody who already farms sees it.
    /// </summary>
    public bool OnboardDone { get; set; }
    /// <summary>The checklist's "Market read once": kept, since the Market's own counts start over with each start.</summary>
    public bool OnboardMarketRead { get; set; }
    /// <summary>Where to farm now (0.9.9): false (the default) pools every region, true is the player's own server only.</summary>
    public bool WhereYourServer { get; set; }
    /// <summary>Market prices: read and share the listings while the Market is open. On by default; off keeps everything else working.</summary>
    public bool ShareMarket { get; set; } = true;
    /// <summary>True once the player chose the Market area by hand; the title-and-headers search then stays off until they switch back.</summary>
    public bool ManualMarket { get; set; }
    /// <summary>The chosen server's label ("Siel (Elyos)"), sent with prices and runs so they land on the right board. Nothing is shared without it.</summary>
    public string Server { get; set; } = "";
    /// <summary>The chosen server's region key ("na_e"); empty means settings.json's region.</summary>
    public string Region { get; set; } = "";
    /// <summary>True once the first-run screen (region, faction, server, look) has been completed.</summary>
    public bool Welcomed { get; set; }
    /// <summary>The look: night, abyss or daylight.</summary>
    public string Skin { get; set; } = "night";
    /// <summary>Install a newer version on its own (downloaded in the background, swapped in when the window closes). Off: the window asks first.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Starting with Windows was turned on once by default (0.9.19, Steven, 2026-11-04); from then on Options › Startup decides, and a switch-off there holds.</summary>
    public bool StartupDefaulted { get; set; }
    /// <summary>The version that last opened the window, so the first start after an update can say so.</summary>
    public string LastVersion { get; set; } = "";
    /// <summary>The version whose What's new card was put away with Got it (0.9.12, Ui/MainWindow.WhatsNew.cs); the card shows once for each newer one.</summary>
    public string WhatsNewSeen { get; set; } = "";
    /// <summary>When the game starts while the tracker waits in the tray: "open" shows the window, "tray" stays in the tray. Reading starts either way.</summary>
    public string OnGameStart { get; set; } = "open";
    /// <summary>Hide to the tray once the game has been closed for a few seconds (never during a run).</summary>
    public bool HideWhenGameCloses { get; set; }
    /// <summary>The window's close button hides it to the tray; Quit in the tray menu ends the tracker. On for new installs since 0.7.6, so a habit close doesn't stop the count.</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>Minimizing always hides to the tray, not only during a run. On for new installs since 0.7.6.</summary>
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>What the panel over the game shows, in this order: time, rate, kinah, loot, total, best, last (HudFields.All). The player picks in Options › In game.</summary>
    public string HudFields { get; set; } = Ui.HudFields.Default;
    /// <summary>Full view: the window doubles in width with every table beside the summary. Off (Compact, the default since 0.7.6): the run card and the summary only.</summary>
    public bool FullView { get; set; }
    /// <summary>Window size (0.10.11, Options › General, Ctrl+= and Ctrl+-): the window drawn at this scale, 0.8 to 1.5; 1 is its designed size. The screen caps it (Ui/MainWindow.Fit.cs).</summary>
    public double WindowScale { get; set; } = 1;
    /// <summary>
    /// The window's size by dragging (1.0.18, Ui/MainWindow.Fit.cs), in its design units (before Window size draws it bigger or
    /// smaller): the most room its pages get under the header (0: as tall as the page, up to the screen), and the one-column
    /// pages' width (0: the designed 662). A drag gives the pages room; it never zooms.
    /// </summary>
    public double WindowRoom { get; set; }
    public double WindowWidth { get; set; }
    /// <summary>Keep the window above other windows (0.10.26, Options › General and the ⋯ menu): Topmost, for a windowed game on one screen. Off by default.</summary>
    public bool AlwaysOnTop { get; set; }
    /// <summary>The player's gear score, typed on the first-run screen or in Options; 0 is not set. Runs are compared with players at the same bracket (Data.GearScore).</summary>
    public int GearScore { get; set; }
    /// <summary>The start/stop shortcut, as "Ctrl+Shift+K"; empty is off.</summary>
    public string Hotkey { get; set; } = Platform.Hotkey.Default;
    public int? WinX { get; set; }
    public int? WinY { get; set; }
    /// <summary>Where the over-game panel was last dragged to.</summary>
    public double? HudX { get; set; }
    public double? HudY { get; set; }

    static string PathFor()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinahLedger");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "ui.json");
    }

    public static UserPrefs Load()
    {
        try
        {
            var p = PathFor();
            if (File.Exists(p))
            {
                var u = JsonSerializer.Deserialize<UserPrefs>(File.ReadAllText(p)) ?? new UserPrefs();
                // overall became the default in 0.10.43 (Steven, 2026-11-11): once, every window starts on it
                if (!u.AllZonesDefaulted) { u.AllZones = true; u.AllZonesDefaulted = true; }
                return u;
            }
        }
        catch (Exception) { /* corrupt prefs: start fresh */ }
        return new UserPrefs { AllZonesDefaulted = true };
    }

    /// <summary>
    /// A layout render's or a self-test's prefs (MainWindow with watch off): a new install's defaults, never read from the
    /// player's ui.json and never written to it, whatever the window does with them. Steven ticked Always on top in 0.10.43
    /// and options-test and every ui-shot render took it from his ui.json (2026-11-11).
    /// </summary>
    public static UserPrefs Defaults() => new() { AllZonesDefaulted = true, _detached = true };

    /// <summary>True for <see cref="Defaults"/>: Save does nothing. A field, so it is never in ui.json.</summary>
    bool _detached;

    public void Save() { if (_detached) return; try { File.WriteAllText(PathFor(), JsonSerializer.Serialize(this)); } catch (Exception) { /* read-only profile */ } }
}
