using System.Drawing;
using KinahLedger.Data;
using KinahLedger.Ocr;
using L = KinahLedger.Ui.L;

namespace KinahLedger.Session;

/// <summary>
/// Runs for as long as the window is open. Every few seconds it looks for the game; while the game is there it keeps
/// the always-on chat reader going (drops, gathers and Soul Crystals are counted whether or not a run is on) and gives
/// the Market reader its turn. What the always-on reader counts goes to the site in anonymous chunks every
/// <see cref="FlushMinutes"/> and is then forgotten here. "Start farming" puts a second count on top of the same
/// events, timed and labelled by the player, which is what the window shows and what their history keeps.
/// </summary>
public sealed class GameWatcher
{
    readonly Settings _settings;
    readonly ItemDictionary _items;
    readonly CancellationTokenSource _cts = new();
    Task? _loop;
    DateTime _gameAt = DateTime.MinValue, _chatTryAt = DateTime.MinValue, _flushAt = DateTime.UtcNow;

    public MarketCapture Market { get; }
    /// <summary>The always-on chat reader; null until the game and its chat have been found.</summary>
    public TrackerSession? Chat { get; private set; }
    /// <summary>A chat area the player chose by hand; null means the chat is found on its own.</summary>
    public Rectangle? ManualChat { get; set; }
    public string ChatNote { get; private set; } = "";
    public DateTime ChatSince { get; private set; }
    /// <summary>The farming run on top of the always-on count, from Start farming until Stop.</summary>
    public SessionEngine? Farm { get; private set; }
    public string FarmKind { get; private set; } = "Open world";
    public bool Farming => Farm != null;
    /// <summary>Where the game window was last seen; null while the game isn't running or is minimized.</summary>
    public Rectangle? GameRect { get; private set; }
    /// <summary>True while a game process runs, window or not: what "open when the game starts" and "hide when it closes" follow.</summary>
    public bool GameRunning { get; private set; }
    public string LastError { get; private set; } = "";
    public bool Running => _loop != null && !_loop.IsCompleted;
    /// <summary>The player's region key and server label, stamped on everything shared.</summary>
    public string RegionKey { get; set; } = "";
    public string Server { get; set; } = "";
    /// <summary>How often the always-on count is shared and restarted.</summary>
    public int FlushMinutes { get; set; } = 15;
    public int Flushed { get; private set; }
    public string FlushNote { get; private set; } = "";

    /// <summary>Chunks the site did not take, oldest first, sent again with the next flush. A day's worth (96 at 15 minutes); beyond that the oldest are let go.</summary>
    readonly List<Upload.RunPayload> _unsent = new();
    const int MaxUnsent = 96;
    readonly SemaphoreSlim _sendGate = new(1, 1);
    /// <summary>When the site last took a chunk (local time); null until one has gone.</summary>
    public DateTime? LastSharedAt { get; private set; }
    /// <summary>The last send did not reach the site; the chunks wait here for the next flush.</summary>
    public bool ShareFailing { get; private set; }
    public int ChunksWaiting { get { lock (_unsent) return _unsent.Count; } }

    /// <summary>The one line the window shows for sharing: "Sharing: last sent 12:04", "Sharing: couldn't reach the site, will retry", or off.</summary>
    public string ShareLine =>
        !_settings.Upload.Enabled ? L.T("Sharing: off")
        : ShareFailing ? L.T("Sharing: couldn't reach the site, will retry")
        : LastSharedAt is { } at ? L.F("Sharing: last sent {0}", at.ToString("HH:mm"))
        : L.T("Sharing: nothing sent yet");

    /// <summary>The currency counter at the top-left, read every <see cref="BalanceEverySec"/> while the game is open.</summary>
    public BalanceReader Balance { get; } = new();
    /// <summary>Packet reading beside the screen (Packets/PacketReader.cs): the Kinah balance from the game's own messages, set against the chat's count in packets.log. Changes no count yet.</summary>
    public KinahLedger.Packets.PacketReader Packets { get; } = new();
    /// <summary>The local recording of the game's traffic for diagnosis (Packets/PacketLog.cs): off unless this PC asked for it.</summary>
    public KinahLedger.Packets.PacketLog PacketLog { get; } = new();
    readonly RelogDetector _relog = new();
    DateTime _screenScanAt = DateTime.MinValue; bool _screenLogged;
    /// <summary>Another character is in the world (the reason, for the status line); the window closes the run and starts fresh.</summary>
    public event Action<string>? CharacterChanged;
    /// <summary>The reader counted something from the game's messages: the window redraws now, not at its next tick (0.10.70).</summary>
    public event Action? PacketCounted;
    /// <summary>Something was counted (a pickup, a kill, a gather, from the chat or the game's messages): the figures and the Buddy redraw now, not at the next tick.</summary>
    public event Action? Counted;
    public int BalanceEverySec { get; set; } = 3;

    /* ---------------- which character (Session/Characters.cs) ---------------- */

    /// <summary>The class icon between the health and mana bars, read every <see cref="BadgeEverySec"/>; which character it is.</summary>
    public CharacterSpotter Spotter { get; } = new();
    /// <summary>A steady icon that is not the character counted for now (another one, or one never seen); the window switches.</summary>
    public event Action<CharacterSpotter.Verdict>? CharacterSeen;
    public int BadgeEverySec { get; set; } = 5;
    DateTime _badgeAt = DateTime.MinValue;
    volatile bool _characterBusy;
    /// <summary>When the medallion was last read (the icon is working on this screen); null before.</summary>
    public DateTime? BadgeSeenAt { get; private set; }

    /// <summary>The window is done with the last <see cref="CharacterSeen"/>: the icon is watched afresh.</summary>
    public void CharacterHandled() { Spotter.Clear(); _characterBusy = false; }

    void TickBadge(Rectangle game)
    {
        var now = DateTime.UtcNow;
        if ((now - _badgeAt).TotalSeconds < BadgeEverySec || _characterBusy || Update.RemoteConfig.Current.Off("characters")) return;
        _badgeAt = now;
        var band = CharacterBadge.Band(game);
        if ((WindowCapture.Active ? null : GameWindow.Covered(band, _settings.ProcessHints)) != null) return;
        string? print = null;
        using (var bmp = ScreenReader.Capture(band)) print = CharacterBadge.Read(bmp, game.Height)?.Print;
        if (print != null) BadgeSeenAt = now;
        var v = Spotter.Observe(now, print, Server, Characters.All, Characters.Current?.Id);
        if (v is not { } verdict) return;
        if (verdict.Kind == CharacterSpotter.Kind.Same) { Characters.Learn(verdict.Character!, verdict.Print); return; }
        _characterBusy = true;
        CrashLog.Note(verdict.Kind == CharacterSpotter.Kind.New ? "character: a class icon not seen before is in the world"
            : $"character: {Characters.Label(verdict.Character!)}'s class icon is in the world (counting for {(Characters.Current is { } cur ? Characters.Label(cur) : "nobody yet")})");
        try { CharacterSeen?.Invoke(verdict); } catch (Exception ex) { CrashLog.Write("character seen", ex); _characterBusy = false; }
    }

    /// <summary>The nameplate read gave the character counted for a name (Characters.VoteName); the header shows it.</summary>
    public event Action? CharacterNamed;
    DateTime _nameAt = DateTime.MinValue;
    /// <summary>How often the nameplate is read: every 6 s while the character has no name, every minute once one was read (it may still be corrected), never once the player typed one.</summary>
    public int NameEverySec { get; set; } = 6;

    async Task TickNameAsync(Rectangle game)
    {
        var now = DateTime.UtcNow;
        if (_characterBusy || Update.RemoteConfig.Current.Off("characters") || Characters.Current is not { } c || !Characters.WantsName(c)) return;
        // only while the icon says it is this character: a switch half-seen must not lend one character's name to another
        if (Spotter.PrintAt is not { } seen || (now - seen).TotalSeconds > 30 || Characters.Alike(c, Spotter.Print ?? "") < CharacterBadge.SameIcon) return;
        if ((now - _nameAt).TotalSeconds < (Characters.HasReadName(c) ? 60 : NameEverySec)) return;
        _nameAt = now;
        var region = CharacterName.Region(game);
        if ((WindowCapture.Active ? null : GameWindow.Covered(region, _settings.ProcessHints)) != null) return;
        string? name;
        using (var bmp = ScreenReader.Capture(region)) name = await CharacterName.ReadAsync(bmp, game.Width, game.Height);
        if (name != null && Characters.VoteName(c, name)) { try { CharacterNamed?.Invoke(); } catch (Exception ex) { CrashLog.Write("character named", ex); } }
    }

    /// <summary>Today's count written to the current character's today.json (before a switch).</summary>
    public void SaveDay() { try { if (DayView.Events > 0 || File.Exists(DayStore.PathFor())) DayStore.Save(DayView, _dayKey); } catch (Exception ex) { CrashLog.Write("today save", ex); } }

    /// <summary>Today's count of the character counted for now (after a switch), read from its today.json.</summary>
    public void LoadDay()
    {
        var d = DayStore.Load(_items); d.SetZone(Chat?.Zone);
        DayView = d; _dayKey = DayStore.Today; _daySavedAt = DateTime.UtcNow;
        if (Chat != null) Chat.DayView = d;
        try { DayHistory.Seed(_items); } catch (Exception ex) { CrashLog.Write("days seed", ex); }
    }
    DateTime _balanceTickAt = DateTime.MinValue;
    DateTime? _balanceApplied;

    public GameWatcher(Settings s, ItemDictionary items, Rectangle? marketRegion, Rectangle? manualChat, string server)
    {
        _settings = s; _items = items; ManualChat = manualChat;
        Market = new MarketCapture(s, items, marketRegion, server);
        AllView = new SessionEngine(items);
        _dayKey = DayStore.Today;
        DayView = DayStore.Load(items);
    }

    /// <summary>
    /// Every zone since the tracker started: the same lines as the zone view, never shared, never restarted by a zone change
    /// or by the 15-minute chunks (the ⋯ menu's All zones showed the always-on chunk, which starts over every 15 minutes).
    /// Clear everything and a run started from zero start it over. Lives here, not on the reader, so a reader restarted mid-session keeps it.
    /// </summary>
    public SessionEngine AllView { get; private set; }
    /// <summary>Every zone since midnight on this PC, carried across restarts in today.json (DayStore): the Today strip.</summary>
    public SessionEngine DayView { get; private set; }
    string _dayKey;
    DateTime _daySavedAt = DateTime.UtcNow;

    /// <summary>Starts the all-zones count over (Clear everything, Start run).</summary>
    public void ResetAllView()
    {
        var a = new SessionEngine(_items); a.SetZone(Chat?.Zone);
        AllView = a;
        if (Chat != null) Chat.AllView = a;
    }

    /// <summary>
    /// Once a loop: at midnight the day's count is saved and a fresh one starts; otherwise today.json is written once a
    /// minute, so a crash loses at most a minute of Today.
    /// </summary>
    void DayTick(bool final = false)
    {
        var key = DayStore.Today;
        // the old day's last save is its final figure in days.json (DayHistory), the Week side's yesterday
        if (DayStore.Roll(DayView, _dayKey, key) is { } d)
        {
            d.SetZone(Chat?.Zone);
            DayView = d; _dayKey = key;
            if (Chat != null) Chat.DayView = d;
            CrashLog.Note("a new day: Today starts over");
        }
        if (final || (DateTime.UtcNow - _daySavedAt).TotalSeconds >= 60)
        {
            _daySavedAt = DateTime.UtcNow;
            if (DayView.Events > 0 || File.Exists(DayStore.PathFor())) DayStore.Save(DayView, _dayKey);
        }
    }

    /// <summary>
    /// The balance now: the game's own Kinah while the game reader counts it, else the counter just read, when it was
    /// trusted in the last 20 seconds (an older one may predate Kina spent or picked up since).
    /// </summary>
    long? FreshBalance => Chat?.GameKinahNow(DateTime.UtcNow) is long g ? g
        : Balance.Tracker.Balance is long b && Balance.Tracker.BalanceAt is DateTime at && (DateTime.UtcNow - at).TotalSeconds <= 20 ? b : null;

    /// <summary>The Kinah balance for the status line: the game's own while it counts Kinah, else the counter's last good read.</summary>
    public long? KinahBalance => _gameBalance ?? Balance.Tracker.Balance;
    long? _gameBalance, _gameBalanceApplied;
    int _snapshotSeen;
    DateTime _switchedAt = DateTime.MinValue;

    /// <summary>
    /// Another character, from either witness (the game's data at a new connection, the counter on screen after the
    /// interface was gone): the window starts fresh, once. The class icon, when it is working, says which character it is,
    /// so then it is only logged. A second one within a minute and a half is the same switch seen twice.
    /// </summary>
    void Switch(string why)
    {
        if (BadgeSeenAt is { } seen && (DateTime.UtcNow - seen).TotalMinutes < 30 && !Update.RemoteConfig.Current.Off("characters"))
        {
            CrashLog.Note("the Kinah counter changed while the game's interface was gone (" + why + "); the class icon says which character it is");
            return;
        }
        if ((DateTime.UtcNow - _switchedAt).TotalSeconds < 90) { CrashLog.Note("character switch: " + why + " (the same switch, seen again)"); return; }
        _switchedAt = DateTime.UtcNow;
        CrashLog.Note("character switch: " + why);
        try { CharacterChanged?.Invoke(why); } catch (Exception ex) { CrashLog.Write("character switch", ex); }
    }

    /// <summary>
    /// The balance from the game's own data while the game reader counts Kinah (Steven, 2026-12-13: "anywhere packets can
    /// be used it should instead of OCR"): the counter strip isn't read (about 37 ms every 3 s), and the game's amount goes
    /// where the counter's reading went: the count's check, the runs' first and last balance, the relog detector's balance.
    /// A character switch is the inventory the game sends at a new connection holding other Kinah and another bag
    /// (RelogDetector.GameSnapshot). True when the game's data stood for the counter this tick.
    /// </summary>
    bool GameBalanceTick(TrackerSession c)
    {
        var now = DateTime.UtcNow;
        if (Packets.ReadsBag && Packets.Bag.LastReconnect is { } snap && snap.Serial != _snapshotSeen)
        {
            _snapshotSeen = snap.Serial;
            if (!Update.RemoteConfig.Current.Off("packets_first") && RelogDetector.GameSnapshot(snap.KinahBefore, snap.Kinah, snap.SameItems) is { } why)
            {
                _relog.Switched(snap.Kinah);
                Switch(why);
                _gameBalance = null; _gameBalanceApplied = null;
                return true;   // the old character's balance mustn't reach the new count
            }
        }
        if (c.GameKinahNow(now) is not long k) { _gameBalance = null; return false; }
        _gameBalance = k;
        _relog.GameBalance(k);
        // each tick a reading of the game's amount now, as each read of the counter was
        c.CheckBalance(k, now);
        if (_gameBalanceApplied != k)
        {
            _gameBalanceApplied = k;
            c.Engine.SetBalance(k);
            Farm?.SetBalance(k);
            c.ZoneView.SetBalance(k);
        }
        return true;
    }

    async Task TickBalanceAsync(Rectangle game)
    {
        var c = Chat; if (c == null) return;
        if ((DateTime.UtcNow - _balanceTickAt).TotalSeconds < BalanceEverySec) return;
        _balanceTickAt = DateTime.UtcNow;
        if (GameBalanceTick(c)) return;
        // only the game's own counter is read: another window over the top-left corner is skipped, like the chat and the Market
        if ((WindowCapture.Active ? null : GameWindow.Covered(BalanceReader.Strip(game), _settings.ProcessHints)) != null) return;
        // read around the numbers once they have held still (anchors phase two, layout.anchor.balance), else the fixed strip
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // held against the Kina the chat has read (counted, or waiting for the counter): BalanceTracker
        await Balance.TickAsync(game, c.KinahRead, c.Anchors.BalanceCrop.Crop(game, Update.RemoteConfig.Current.AnchorBalance));
        c.Times.Add("balance", sw.Elapsed.TotalMilliseconds);
        // the numbers' place: the Kinah counter strip's anchor, its first number (three reads without it over 10 s drop the anchored crop)
        c.Anchors.ObserveBalance(game, Balance.LastBoxes, Balance.LastBoxesAt);
        // another character in the world: the run closes and counting starts fresh (RelogDetector, MainWindow.StartFresh)
        if (_relog.Observe(DateTime.UtcNow, Balance.Tracker.CounterSeen, Balance.Tracker.Balance, Balance.Tracker.BalanceAt, c.ZoneSeenAt) is { } switched)
        {
            // the class icon is read on this screen: it says which character this is (a switch it sees, the window makes);
            // the counter alone took a loading screen with Kinah paid out in it for another character (reads.log
            // 2026-11-11 09:53 to 10:38: six "switches" 1 to 200,000 Kinah apart, the balance climbing all along)
            Switch(switched);
            return;   // the old character's balance mustn't reach the new count
        }
        // the interface gone a while: a read of the whole window tells the character screen from a loading screen
        var nowT = DateTime.UtcNow;
        if (_relog.AbsentFor(nowT) is double away && away >= 8 && (nowT - _screenScanAt).TotalSeconds >= 5)
        {
            _screenScanAt = nowT;
            try
            {
                var texts = (await ScreenReader.ReadBoxesAsync(game, 1)).Select(b => b.Text).ToList();
                if (RelogDetector.IsCharacterScreen(texts) && _relog.CharacterScreen(nowT) is { } why)
                {
                    CrashLog.Note("character switch: " + why + " (" + string.Join(" | ", RelogDetector.MenuLines(texts)) + ")");
                    try { CharacterChanged?.Invoke(why); } catch (Exception ex) { CrashLog.Write("character switch", ex); }
                    return;
                }
                if (away >= 20 && !_screenLogged) { _screenLogged = true; CrashLog.Note("the game's interface is gone " + away.ToString("0") + " s; the window shows: " + string.Join(" | ", RelogDetector.MenuLines(texts))); }
            }
            catch (Exception ex) { CrashLog.Write("character screen", ex); }
        }
        else if (_relog.AbsentFor(nowT) == null) _screenLogged = false;
        // the counter against the count, on every tick: a gap has to hold a few seconds before it is judged
        // each reading at its own time: the Kina witness counts readings, so a stale one must never pass for a new one
        if (Balance.Tracker.Balance is long bal && Balance.Tracker.BalanceAt is DateTime bat && (DateTime.UtcNow - bat).TotalSeconds <= 60) c.CheckBalance(bal, bat);
        // a new trusted value goes to the always-on count and the farming run; each keeps its first and last
        if (Balance.Tracker.BalanceAt is DateTime at && at != _balanceApplied)
        {
            _balanceApplied = at;
            c.Engine.SetBalance(Balance.Tracker.Balance);
            Farm?.SetBalance(Balance.Tracker.Balance);
            c.ZoneView.SetBalance(Balance.Tracker.Balance);
        }
    }

    public void Start() { _loop ??= Task.Run(() => Loop(_cts.Token)); }

    DateTime _boardAt = DateTime.MinValue;
    /// <summary>
    /// Every 15 minutes, the community price board for the player's server from the site the runs go to (a public page,
    /// read like a browser would; nothing is sent but the server's name in the address). Does not follow the Share switch:
    /// sharing off stops what leaves the PC, not what comes in, so the prices stay fresh either way (2026-11-03).
    /// </summary>
    async Task FetchBoardAsync()
    {
        if ((DateTime.UtcNow - _boardAt).TotalMinutes < 15 || string.IsNullOrWhiteSpace(Market.Server)) return;
        _boardAt = DateTime.UtcNow;
        if (!Uri.TryCreate(_settings.Upload.Endpoint, UriKind.Absolute, out var u)) return;
        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KinahLedger/" + Upload.RunPayload.AppVersion);
        var r = await http.GetAsync($"{u.Scheme}://{u.Authority}/prices/{Market.ServerKey}.json");
        // every item with where its price is from, its readings and age (the site's price pick), unsure ones included for display
        if (r.IsSuccessStatusCode) PriceBook.SetBoardQuotes(PriceBook.ParseQuotes(await r.Content.ReadAsStringAsync(), _items));
        await FetchRegionBoardsAsync(http, $"{u.Scheme}://{u.Authority}");
        // the community's drop rates for this server's zones and the listed drop chances, for the card a click on a drop opens
        await SiteData.RefreshAsync(http, $"{u.Scheme}://{u.Authority}", Market.ServerKey);
        // the server's best crafts today and where players farm (the Crafting part, the run card, Full view)
        await PlayerBoards.RefreshAsync(http, $"{u.Scheme}://{u.Authority}", Market.ServerKey);
    }

    DateTime _regionAt = DateTime.MinValue; string _regionFor = "";
    /// <summary>
    /// Once an hour (or when the server changes), the boards of the other servers in the player's region and faction, for
    /// the item card's "Other servers" line. Never a price: only the player's own server values anything (2026-11-09).
    /// About 20 KB each, compressed.
    /// </summary>
    async Task FetchRegionBoardsAsync(HttpClient http, string site)
    {
        var me = Data.Servers.Find(RegionKey, Server);
        if (me == null) return;
        if (_regionFor == me.Key && (DateTime.UtcNow - _regionAt).TotalMinutes < 60) return;
        _regionAt = DateTime.UtcNow; _regionFor = me.Key;
        var boards = new List<Dictionary<string, long>>();
        foreach (var other in Data.Servers.In(RegionKey).Where(x => x.Faction == me.Faction && x.Key != me.Key))
        {
            try
            {
                var r = await http.GetAsync($"{site}/prices/{other.Key}.json");
                if (r.IsSuccessStatusCode) boards.Add(PriceBook.ParseBoard(await r.Content.ReadAsStringAsync(), _items, sureOnly: true));
            }
            catch (Exception) { /* one server's board missing is fine */ }
        }
        if (boards.Count > 0) PriceBook.SetRegionBoards(boards);
    }

    // the watcher's retry and Start farming can both ask for the reader at once; without this, both started one and the
    // loser kept reading on its own (every line written to reads.log twice)
    readonly SemaphoreSlim _chatGate = new(1, 1);

    /// <summary>Finds the chat now (or uses the chosen area) and starts reading. Throws with a plain message when it can't. Only one reader ever runs.</summary>
    public async Task<TrackerSession> EnsureChatAsync()
    {
        await _chatGate.WaitAsync();
        try
        {
            var c = Chat;
            if (c != null && c.Running) return c;
            var s = new TrackerSession(ManualChat, _settings, _items, "Passive") { RegionKey = RegionKey, Server = Server, AllView = AllView, DayView = DayView, Packets = Packets };
            s.Parsed += ev => { if (ev is MarketSold or MarketListed or MarketExpired) Market.OnChatEvent(ev); Counted?.Invoke(); };
            s.OverallRestart += _ => { var a = s.FreshAll ?? new SessionEngine(_items); if (s.FreshAll == null) a.SetZone(s.Zone); AllView = a; s.AllView = a; };
            s.MarketOpen = t => (t - Market.SeenAt).TotalSeconds is >= -2 and <= 10;
            s.PacketCounted += () => PacketCounted?.Invoke();
            await s.StartAsync();
            Chat = s; ChatSince = DateTime.UtcNow; ChatNote = s.DetectNote; _flushAt = DateTime.UtcNow;
            return s;
        }
        finally { _chatGate.Release(); }
    }

    /// <summary>Drops the reader (the area was reset or re-chosen); the next tick finds the chat again. A farming run moves over to the new reader.</summary>
    public async Task ResetChatAsync()
    {
        var c = Chat; Chat = null; _chatTryAt = DateTime.MinValue;
        if (c != null) { c.Secondary = null; await c.StopAsync(); }
    }

    public SessionEngine StartFarm(string kind)
    {
        var e = new SessionEngine(_items);
        e.SetZone(Chat?.Zone);
        e.SetBalance(FreshBalance);
        Farm = e; FarmKind = kind;
        // the zone view starts over with the run, so its tables are this run in this zone
        if (Chat != null) { Chat.Secondary = e; Chat.ResetZoneView(); Chat.ZoneView.SetBalance(FreshBalance); }
        return e;
    }

    public SessionEngine? StopFarm()
    {
        var e = Farm; if (e == null) return null;
        if (Chat != null) Chat.Secondary = null;
        e.Finish(); Farm = null;
        return e;
    }

    /// <summary>Which mode a count looks like, from what it holds: gathers, Soul Crystals, kills, or (with none of those) crafting and enchanting.</summary>
    public static string DominantKind(SessionEngine e)
    {
        // most of the time in an expedition, an arena or an event area: that is what the run was, kills or gathers alike
        var main = e.ZoneSnapshot().Where(kv => kv.Key != SessionEngine.UnknownZone).OrderByDescending(kv => kv.Value.Seconds).Select(kv => kv.Key).FirstOrDefault();
        if (Ocr.ZoneLocator.KindOf(main) is { } instance) return instance;
        var t = e.Totals();
        if (t.Nodes > t.Kills) return "Gathering";
        if (t.Pets > 0 && t.Pets * 5 >= Math.Max(1, t.Kills)) return "Pets";
        var o = e.OddsTotals();
        if (t.Kills == 0 && t.Kinah == 0 && o.Crafts + o.Enchants > 0) return "Crafting";
        return "Open world";
    }

    /// <summary>True when a count holds something the public tables can use: kills, Kinah, gathers, Soul Crystals, or craft and enchant results.</summary>
    public static bool Worth(SessionEngine e)
    {
        var t = e.Totals(); var o = e.OddsTotals();
        return t.Kills > 0 || t.Kinah > 0 || t.Nodes > 0 || t.Pets > 0 || o.Crafts + o.Enchants > 0;
    }

    async Task Loop(CancellationToken ct)
    {
        int interval = Math.Clamp(_settings.Market.IntervalMs, 1000, 10000);
        // the day history (0.9): days.json starts here the first time, and a today.json from an earlier day becomes that day's
        // entry, before the day's first save writes today.json over (DayHistory.Seed)
        try { DayHistory.Seed(_items); } catch (Exception ex) { CrashLog.Write("days seed", ex); }
        while (!ct.IsCancellationRequested)
        {
            var t0 = DateTime.UtcNow;
            try
            {
                // the game window is looked up every few seconds; without it there is nothing to read and the loop just waits
                if ((t0 - _gameAt).TotalSeconds >= 5) { GameRect = GameWindow.Find(_settings.ProcessHints); GameRunning = GameWindow.ProcessSeen; _gameAt = t0; Packets.Tick(GameWindow.Pids, Chat?.Engine); PacketLog.Tick(GameWindow.Pids); }
                if (GameRect is { } game)
                {
                    // the chat reader starts as soon as the game is there and is retried every 20 s while the chat can't be seen
                    if ((Chat == null || !Chat.Running) && (t0 - _chatTryAt).TotalSeconds >= 20)
                    {
                        _chatTryAt = t0;
                        try { var c = await EnsureChatAsync(); if (Farm != null) { c.Secondary = Farm; } }
                        catch (Exception ex) { ChatNote = ex.Message; }
                    }
                    if (Market.Enabled && !Update.RemoteConfig.Current.Off("market") && MarketInView()) await Market.TickAsync(game, _settings.Ocr.Scale);
                    if (Market.Enabled && Chat is { } mc && (DateTime.UtcNow - mc.MarketDialogAt).TotalSeconds < 5) Market.MissedOpening(game);
                    try { await TickBalanceAsync(game); } catch (Exception ex) { CrashLog.Write("balance", ex); }
                    try { TickBadge(game); } catch (Exception ex) { CrashLog.Write("class icon", ex); }
                    try { await TickNameAsync(game); } catch (Exception ex) { CrashLog.Write("nameplate", ex); }
                }
                if (Market.FlushDue) await Market.FlushAsync();
                await FlushPassiveAsync(false);
                DayTick();
                // each finished run goes up on its own the moment it ends, when the site takes that (RemoteConfig.RunSync)
                if (Chat is { } rc) try { await rc.SendRunsAsync(_settings); } catch (Exception ex) { CrashLog.Write("run sync", ex); }
                try { await FetchBoardAsync(); } catch (Exception ex) { CrashLog.Write("price board", ex); }
                LastError = "";
            }
            catch (Exception ex) { LastError = ex.Message; Market.LastError = ex.Message; CrashLog.Write("watcher", ex); }
            int spent = (int)(DateTime.UtcNow - t0).TotalMilliseconds;
            if (spent < interval) { try { await Task.Delay(interval - spent, ct); } catch (TaskCanceledException) { } }
        }
        // what was read in the last minutes still goes out when the window closes
        DayTick(final: true);
        try
        {
            while (Market.Pending > 0 && await Market.FlushAsync()) { }
            await FlushPassiveAsync(true);
        }
        catch (Exception ex) { CrashLog.Write("watcher flush", ex); }
    }

    /// <summary>The Market is read only where it can be seen: a found table nothing covers, or, while looking for it, the game in front.</summary>
    bool MarketInView() => Market.Layout is { } l
        ? (WindowCapture.Active ? null : GameWindow.Covered(l.Table, _settings.ProcessHints)) == null
        : GameWindow.InFront(_settings.ProcessHints);

    /// <summary>
    /// Every FlushMinutes (and once at close) the always-on count is shared as one anonymous chunk under the kind it
    /// looks like, then restarted. A chunk under five minutes or with nothing in it is just restarted. A chunk the site
    /// doesn't take waits here (up to a day's worth) and goes with the next flush; with sharing off they are let go.
    /// </summary>
    public async Task FlushPassiveAsync(bool final)
    {
        var c = Chat; if (c == null) return;
        if (!final && (DateTime.UtcNow - _flushAt).TotalMinutes < FlushMinutes) return;
        _flushAt = DateTime.UtcNow;
        var e = c.Engine;
        if (!_settings.Upload.Enabled) { lock (_unsent) _unsent.Clear(); ShareFailing = false; }
        if (e.Elapsed.TotalMinutes < 5 || e.Events == 0) { if (e.Elapsed.TotalMinutes >= FlushMinutes) RotateChat(c); }
        else
        {
            var old = RotateChat(c);
            if (!_settings.Upload.Enabled) FlushNote = "sharing is off";
            // time in town with a stray line or two isn't farming: sharing it would add a zero to some zone's Kinah per hour
            else if (!Worth(old)) FlushNote = "nothing farmed in the last chunk, so nothing shared";
            else
            {
                var kind = DominantKind(old);
                var chunk = c.BuildChunk(_settings, old, kind, TrackerSession.ActivityOf(old, kind));
                lock (_unsent) { _unsent.Add(chunk); while (_unsent.Count > MaxUnsent) _unsent.RemoveAt(0); }
                _lastChunkNote = $"shared {old.Events} lines as {kind.ToLowerInvariant()}";
            }
        }
        await SendWaitingAsync();
    }
    string _lastChunkNote = "";

    /// <summary>Sends the waiting chunks oldest first; stops at the first the site can't be reached for (it and the rest stay), drops one the site refuses (the same chunk would be refused again).</summary>
    async Task SendWaitingAsync()
    {
        if (!_settings.Upload.Enabled) return;
        await _sendGate.WaitAsync();
        try
        {
            bool sent = false;
            while (true)
            {
                Upload.RunPayload next;
                lock (_unsent) { if (_unsent.Count == 0) break; next = _unsent[0]; }
                var r = await Upload.Uploader.SendResultAsync(next, _settings.Upload);
                if (!r.Ok && !r.Refused)
                {
                    ShareFailing = true; FlushNote = "couldn't reach the site";
                    CrashLog.Note($"shared chunk not taken ({Upload.Uploader.LastError}); {ChunksWaiting} waiting for the next flush");
                    break;
                }
                lock (_unsent) { if (_unsent.Count > 0 && ReferenceEquals(_unsent[0], next)) _unsent.RemoveAt(0); }
                if (r.Ok) { Flushed++; sent = true; LastSharedAt = DateTime.Now; ShareFailing = false; FlushNote = _lastChunkNote; Upload.RunPayload.Took(next); }
                else CrashLog.Note($"shared chunk refused by the site ({Upload.Uploader.LastError}); dropped");
            }
            // the reading health since the last report goes with what was sent
            if (sent) { try { await Upload.AccuracyClient.SendAsync(_settings.Upload); } catch (Exception ex) { CrashLog.Write("accuracy report", ex); } }
        }
        finally { _sendGate.Release(); }
    }

    /// <summary>
    /// The player's "Clear" on the Farming part: what was counted is shared first, exactly as at the end of a chunk, then
    /// the count and this zone's tables start over. A farming run under way is left alone (Stop ends it).
    /// </summary>
    public async Task ClearFarmingAsync()
    {
        var c = Chat; if (c == null) { ResetAllView(); return; }
        await FlushPassiveAsync(final: true);
        if (c.Engine.Events > 0) RotateChat(c);
        c.ResetZoneView();
        c.ZoneView.SetBalance(FreshBalance);
        ResetAllView();
    }

    /// <summary>
    /// Start run is the fresh start (0.9.13): the zone and all-zones counts start over with the run, the old ones held and
    /// still fed so the window's Undo can put them back. StartFarm starts the zone view over right after.
    /// </summary>
    public void HoldViews()
    {
        var c = Chat; if (c == null) return;
        c.HeldZone = c.ZoneView; c.HeldAll = AllView;
        ResetAllView();
    }

    /// <summary>Undo of a run started from zero: the held counts back, as if the run never started (the window stops the run).</summary>
    public void RestoreHeld()
    {
        var c = Chat; if (c == null) return;
        if (c.HeldZone is { } z) c.RestoreZoneView(z);
        if (c.HeldAll is { } a) { AllView = a; c.AllView = a; }
        c.HeldZone = null; c.HeldAll = null;
    }

    /// <summary>
    /// A run started from zero made final: the held counts go, and what was counted is shared first and the always-on count
    /// starts over, as Clear everything does (ClearFarmingAsync); the run's own zone view and all-zones count stay.
    /// </summary>
    public async Task CommitHeldAsync()
    {
        var c = Chat; if (c == null) return;
        c.HeldZone = null; c.HeldAll = null;
        await FlushPassiveAsync(final: true);
        if (c.Engine.Events > 0) RotateChat(c);
    }

    /// <summary>Restarts the always-on count; the fresh one starts from the balance just read, when there is one.</summary>
    SessionEngine RotateChat(TrackerSession c)
    {
        var old = c.Rotate();
        c.Engine.SetBalance(FreshBalance);
        return old;
    }

    /// <summary>Stops the loop, gives the last batches a few seconds to go out, then stops the chat reader.</summary>
    public async Task StopAsync()
    {
        _cts.Cancel();
        Packets.Dispose();
        PacketLog.Dispose();
        if (_loop != null) { try { await Task.WhenAny(_loop, Task.Delay(6000)); } catch (Exception) { /* loop ended */ } }
        var c = Chat; Chat = null;
        if (c != null) { try { await c.StopAsync(); } catch (Exception) { /* reader ended */ } }
    }
}
