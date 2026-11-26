using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using KinahLedger.Data;
using KinahLedger.Ocr;
using KinahLedger.Platform;
using KinahLedger.Session;
using DRect = System.Drawing.Rectangle;
using WF = System.Windows.Forms;

namespace KinahLedger.Ui;

/// <summary>One table row. Icon is the item's icon slot (filled as the file arrives) and Initial the letter shown until then; both empty on a header row.</summary>
/// <param name="Tip">How the row was read or worked out, shown on hover only; the line under the name gets a ⓘ when there is one.</param>
/// <param name="Worth">The row's tradeable copies at the lowest Market price, before the fee: what Top drops and the Discord card rank by.</param>
public sealed record DropRow(string Name, string Drops, string DropPct, string PerHour, bool Header = false, string Grade = "", IconSlot? Icon = null, string Initial = "", string Price = "", string Value = "", string Sub = "", string Tone = "", string Key = "", bool Child = false, string Report = "", bool Reported = false, string Tip = "", long Worth = 0, string PriceTone = "", string PriceTip = "", bool Mat = false, string Under = "")
{
    /// <summary>The row's report link: "Report" flags the drop so the site never gets it; "Undo" takes the flag off.</summary>
    public string ReportText => Reported ? L.T("Undo") : L.T("Report");
    /// <summary>The words before the link: the hint "Looks wrong?", or "Reported ·" on a flagged row.</summary>
    public string ReportHint => Reported ? L.T("Reported ·") : L.T("Looks wrong?");
    /// <summary>The line under the name, with a ⓘ when hovering the row tells more.</summary>
    public string SubShown => Tip.Length == 0 || Header ? Sub : Sub.Length > 0 ? Sub + "  ⓘ" : "ⓘ";
}

public partial class MainWindow : Window
{
    // dungeons and raids are out for now: a boss kill drops more lines at once than any chat window shows
    // Soul Crystals are still counted and shared (the site's Pets page needs them); the window shows them as a count only
    // open world or gathering is worked out from what the chat shows (0.7.6: the picker is gone); a run is saved and shared
    // under what it turned out to be (GameWatcher.DominantKind)
    /// <summary>Mixed: kills and gathers both in the last few minutes (SessionEngine.MixedAt), the tiles show both.</summary>
    enum Mode { Open, Gather, Mixed }
    public const string RepoUrl = "https://github.com/StevenMacchia/kinah-ledger";
    public const string SiteUrl = "https://kinahledger.com";
    public const string SupportUrl = "https://ko-fi.com/swoly";
    /// <summary>The Kinah Ledger Discord (never expires): #tracker-help, #bugs-and-feedback, #announcements (every release posts there).</summary>
    public const string DiscordUrl = "https://discord.gg/fjHMYAABca";
    const int HotkeyId = 1;

    readonly Settings _settings;
    /// <summary>The player's ui.json; for a layout render or a self-test (watch off), a new install's defaults that are never saved.</summary>
    readonly UserPrefs _prefs;
    readonly ItemDictionary _items;
    /// <summary>Runs from the moment the window opens: finds the game and reads the Market whenever it is open. Start tracking is only for farming runs.</summary>
    readonly GameWatcher _watcher;
    /// <summary>The farming run just stopped, shown for a while before the live count takes the window back.</summary>
    SessionEngine? _lastRun; DateTime _lastRunUntil;
    bool Farming => _watcher.Farming;
    static Mode ModeOf(SessionEngine e) => GameWatcher.DominantKind(e) == "Gathering" ? Mode.Gather : Mode.Open;
    HudWindow? _hud;
    /// <summary>The panel's lock and size (hud.json).</summary>
    readonly HudPrefs _hudPrefs;
    DRect? _region = RegionStore.Load();
    DRect? _marketRegion = RegionStore.Load(RegionStore.MarketFile);
    bool _quitting, _balloonShown, _trayHintShown, _demo, _watcherStopped;
    /// <summary>The Options window while it is open.</summary>
    OptionsWindow? _options;
    /// <summary>The last frame of the game with the chat, zone and Market outlined, for the Options window's preview.</summary>
    public System.Windows.Media.Imaging.BitmapSource? PreviewSource { get; private set; }

    readonly WF.NotifyIcon _tray = new();
    readonly WF.ToolStripMenuItem _trayToggle = new(L.T("Start run"));
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    int _packetTickQueued;
    // ---- a count's redraw (CountDue): queued once, at most every CountRefreshMs, nothing at all while nothing is counted ----
    const int CountRefreshMs = 100;
    readonly DispatcherTimer _countTimer = new(DispatcherPriority.Render);
    int _countQueued;
    long _countAskedTicks, _tickStartTicks;
    DateTime _countDrawnAt = DateTime.MinValue;

    /// <summary>
    /// A count came (GameWatcher.Counted): the figures (FillNumbers) and the Buddy (UpdateHud) redraw now rather than at the
    /// next 500 ms tick, at most every <see cref="CountRefreshMs"/> so a burst of pickups is one redraw. A tick that began
    /// after the count already drew it.
    /// </summary>
    void CountDue()
    {
        double wait = CountRefreshMs - (DateTime.UtcNow - _countDrawnAt).TotalMilliseconds;
        if (wait > 1) { _countTimer.Interval = TimeSpan.FromMilliseconds(wait); _countTimer.Start(); return; }
        Interlocked.Exchange(ref _countQueued, 0);
        // a full refresh began after the count, or one is queued (a count from the game's messages): it draws it
        if (Interlocked.Read(ref _tickStartTicks) >= Interlocked.Read(ref _countAskedTicks) || Volatile.Read(ref _packetTickQueued) == 1) return;
        _countDrawnAt = DateTime.UtcNow;
        try
        {
            if (_demo || _moving) return;
            var show = Shown();
            if (show != null && (RunEngine != null || show != _lastRun)) FillNumbers(show, show.Active);
            UpdateHud();
        }
        catch (Exception ex) { if (DateTime.UtcNow - _tickLoggedAt >= TimeSpan.FromMinutes(1)) { _tickLoggedAt = DateTime.UtcNow; CrashLog.Write("count redraw", ex); } }
    }
    bool _framing; int _ticks;

    // a timer tick after the window closed (the off-screen renders) finds no theme: grey rather than a crash
    Brush B(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    /// <param name="watch">False for layout renders and self-tests, so no screen is read while the window exists off-screen
    /// and the player's ui.json, hud.json and watch.txt are neither read nor written: they start from the defaults
    /// (UserPrefs.Defaults, HudPrefs.Defaults, an empty watch list).</param>
    public MainWindow(Settings settings, bool watch = true)
    {
        _prefs = watch ? UserPrefs.Load() : UserPrefs.Defaults();
        UseWatchList(player: watch);   // watch.txt the same way (Ui/MainWindow.Alerts.cs)
        InitializeComponent();
        // the window's own words in the player's language (Ui/Lang.cs); text set later goes through L.T where it is set
        L.Apply(this);
        // the layer the click cards are drawn on, over the window's content and never past its edges (InCard, 2026-11-06)
        var layer = new System.Windows.Controls.Canvas { ClipToBounds = true };
        var host = new System.Windows.Controls.Grid();
        Content = null;
        host.Children.Add(Root); host.Children.Add(layer);
        Content = host;
        InCard.Layer = layer;
        // the hover tips too, on the same layer (HoverTip, 2026-11-07)
        HoverTip.Host = this;
        HoverTip.Hook();
        PreviewMouseDown += (_, e) => { HoverTip.Hide(); InCard.Outside(e.OriginalSource); };
        PreviewMouseWheel += (_, e) => { HoverTip.Hide(); InCard.Outside(e.OriginalSource); };
        Deactivated += (_, _) => { HoverTip.Hide(); InCard.Away(); };
        SizeChanged += (_, _) => { HoverTip.Hide(); InCard.Away(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled && InCard.Current != null && InCard.Escape()) e.Handled = true; };
        _settings = settings;
        _items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
        IconCache.Enabled = settings.Ui.Icons;
        Data.PriceBook.ShowGross = _prefs.ShowGross;
        Upload.RunPayload.Gear = GearScore.Payload(_prefs.GearScore);   // runs are shared under the player's gear bracket, or "unknown"
        if (!_prefs.ManualMarket) _marketRegion = null;
        _settings.Upload.Enabled = _prefs.Share;
        // the site's item list, so drops are shared under real ids and show their icons; one conditional request per start
        if (watch && (settings.Ui.Icons || _settings.Upload.Enabled)) _ = DictionaryCache.RefreshAsync(_items);
        _watcher = new GameWatcher(settings, _items, _marketRegion, _prefs.ManualChat ? _region : null, _prefs.Server) { RegionKey = _prefs.Region, Server = _prefs.Server };
        // packet reading beside the screen (Packets/PacketReader.cs): only a watching window reads; a layout render or test never does
        _watcher.Packets.Enabled = watch && _prefs.PacketReading;
        _watcher.PacketLog.Allowed = watch;   // the local recording of the traffic, when this PC asked for it (Packets/PacketLog.cs)
        // another character in the world: close the run and start fresh (MainWindow.Shell.cs)
        _watcher.CharacterChanged += why => Dispatcher.BeginInvoke(() => { _ = StartFresh(why.Contains("character screen") ? "Logged off" : "Another character"); });
        InitCharacters();   // which character: the class icon between the health and mana bars (Ui/MainWindow.Characters.cs)
        InitRecount(watch);   // once: old reward tables read again with the fixed reader (Ui/MainWindow.Recount.cs)
        // the Market is read for this PC whatever the Share switch says; only sending follows it (MarketCapture.Sharing)
        _watcher.Market.Enabled = settings.Market.Enabled;
        Icon = Native.AppIconSource();
        // the panel over the game shows the newest feed line and the rate since 0.8.30: the old default set moves to it once
        if (_prefs.HudFields == HudFields.OldDefault) _prefs.HudFields = HudFields.Default;
        // the panel's lock and size: locked for a new install, left draggable for one that used the tracker before; a render or
        // a self-test starts from the defaults, as with ui.json, so the player's look (hud.json) never changes what it draws
        _hudPrefs = watch ? HudPrefs.Load(existingInstall: _prefs.Welcomed || _prefs.LastVersion.Length > 0) : HudPrefs.Defaults();
        PickStrip.Shown = _hudPrefs.PickIcons;   // Settings › Buddy › More › Pickup icons
        RegisterKinahOverlay();   // the header's Overlays group: Kinah first, then Timers (Ui/MainWindow.Overlays.cs)
        InitTimers(watch);   // the timers overlay and its chime (Ui/MainWindow.Timers.cs); the Timers page is Ui/MainWindow.TimersPage.cs
        InitApplicants(watch);   // the people asking to join the group you lead (Ui/MainWindow.Applicants.cs)
        InitCompanion(watch);   // Buddy 2.0, the companion that reacts to the session (Ui/MainWindow.Companion.cs)
        InitMeterBlock(watch);   // what keeps the DPS meter off, Npcap missing first (Ui/MainWindow.MeterBlock.cs)
        // starting with Windows is on by default since 0.9.19 (Steven, 2026-11-04: "run on by default when you start Windows"):
        // the installed tracker waits in the tray from sign-in. Set once per install, so a switch-off in Options › Startup holds;
        // never for a build run from its folder (the self-tests, dotnet run), which Windows must not start
        if (!_prefs.StartupDefaulted && _exe != null && Platform.Installer.IsInstalled)
        {
            _prefs.StartupDefaulted = true;
            if (Platform.AutoStart.Set(true, _exe, out var startErr)) CrashLog.Note("start with Windows: on by default (Options › Startup turns it off)");
            else CrashLog.Note("start with Windows: Windows refused the default (" + startErr + ")");
            _prefs.Save();
        }

        // off by default: the tables start over on a new zone. The site gets each zone's own numbers either way.
        // every start: the drops table open; Gathered, each gathering skill, Kinah by enemy and Soul Crystals folded into one line
        // each under it (Steven, 2026-10-24, the approved farming mock)
        _prefs.DropsOpen = true; _prefs.GatherOpen = _prefs.MobsOpen = _prefs.PetsOpen = false;
        // All zones, clearing the tables and the shortcut live in the "…" menu beside the run's buttons
        MoreBtn.Click += (_, _) => ShowMoreMenu();
        if (_prefs.WinX is int x && _prefs.WinY is int y && x > SystemParameters.VirtualScreenLeft - 50 && y > SystemParameters.VirtualScreenTop - 50
            && x < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 200 && y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 200)
        { WindowStartupLocation = WindowStartupLocation.Manual; Left = x; Top = y; }

        if (!_prefs.ManualChat) _region = null;   // auto mode: the chat is found at start, not remembered
        StartBtn.Click += async (_, _) => await Toggle(fromWindow: true);
        // everything that can be set is in the Options window, so the ledger never moves or grows for it
        OptionsBtn.Click += (_, _) => OpenOptions();
        SiteLink.Click += (_, _) => Open(SiteUrl);
        OverlaysBtn.Click += (_, _) => OpenOverlaysMenu();
        CharChip.Click += (_, _) => ShowCharacterMenu();   // the character chip and the server line open the switcher (Ui/MainWindow.Characters.cs)
        ServerChip.MouseLeftButtonUp += (_, _) => ShowCharacterMenu();
        FixLink.Click += (_, _) => OpenOptions(OptionsWindow.Page.Reading);
        ReadingLine.MouseLeftButtonUp += (_, _) => OpenOptions(OptionsWindow.Page.Reading);   // the reading line and its dot (0.9.10)
        Version.Text = "v" + Upload.RunPayload.AppVersion;
        // the server: everything shared is per server, so it is chosen first (welcome screen or Options) and remembered
        _watcher.Market.Region = RegionKey; _watcher.Market.Server = Server?.Label ?? "";

        InitShare();   // Share: the sheet with the picture to paste (Ui/MainWindow.Share.cs)
        InitRecap();   // the card when a run ends (Ui/MainWindow.Recap.cs)
        if (watch) OnboardAtStart();   // a player with saved runs never sees the first-session checklist (Ui/MainWindow.Onboard.cs)
        InitShortcuts();   // Ctrl+, Ctrl+N (Clear everything), Ctrl+Shift+C and the buttons' tooltips (Ui/MainWindow.Shortcuts.cs)
        // the miscount report keeps pictures only once the player said yes (Options › Sharing, or the question on its first use)
        ReportBuffer.KeepFrames = _prefs.ReportFrames;
        ReportBuffer.KeepUiFrames = _prefs.SendReportFrames;
        MiscountLink.Click += (_, _) => ReportMiscount();
        DiscordLink.Click += (_, _) => Open(DiscordUrl);
        // a click on ODDS switches "1 in 21" and "4.9%" (and doesn't fold the section under it)
        OddsAsPct = _prefs.OddsAsPercent; ShowOddsHeader();
        PctHeader.MouseLeftButtonUp += (_, ev) => { ev.Handled = true; OddsAsPct = _prefs.OddsAsPercent = !_prefs.OddsAsPercent; if (!_demo) _prefs.Save(); ShowOddsHeader(); Redraw(); };
        // "show all" / "show fewer" under the drops; the sections, the feed's hints and the chips' tables (Ui/MainWindow.Live.cs)
        DropsMoreLink.Click += (_, _) => { if (!_allRows.Remove("Drops")) _allRows.Add("Drops"); Redraw(); };
        InitLive();
        InitToday();
        InitLoot();   // LOOT's This zone / Today switch (Ui/MainWindow.Loot.cs)
        InitGoals(watch);   // the player's goals, from goals.json (Ui/MainWindow.Goals.cs); a render or a self-test has none
        InitQuests(watch);   // the completed quests and the points, from quests.json (Ui/MainWindow.Quests.cs)
        InitQuestUpload();   // the completed quests ride the upload batch (Ui/MainWindow.QuestsPage.cs)
        InitBossBests();   // your own boss bests ride it too, when you turned that on (Ui/MainWindow.BossBests.cs)
        InitParser(watch);   // the Parser page, its overlay and its shortcut (Ui/MainWindow.Parser.cs)
        InitPopOuts(watch);   // the DPS meter and Applicants in windows of their own, for a second screen (Ui/MainWindow.PopOuts.cs)
        // a click on a drop or gathered row opens its card: this run, the price, the site, the listed chances
        Rows.MouseLeftButtonUp += ItemRowClick; MatRows.MouseLeftButtonUp += ItemRowClick; GatherRows.MouseLeftButtonUp += ItemRowClick;
        // a click on a recipe opens its breakdown: materials, what a craft costs, what it makes (Ui/MainWindow.CraftCard.cs)
        CraftRows.MouseLeftButtonUp += CraftRowClick;
        InstSessionBtn.Click += (_, _) => { _eventsAll = false; ShowInstances(); };
        InstEarlierBtn.Click += (_, _) => { _eventsAll = true; ShowInstances(); };
        EventsMoreBtn.Click += (_, _) => ShowMenu(EventsMoreBtn, EventsMoreEntries());
        // a click on an enemy opens or closes its loot table
        MobRows.MouseLeftButtonUp += (_, ev) =>
        {
            if (RowOf((ev.OriginalSource as FrameworkElement)?.DataContext) is { Key.Length: > 0 } r)
            {
                if (!_openMobs.Remove(r.Key)) _openMobs.Add(r.Key);
                Redraw();
            }
        };
        // Farming, Crafting and Events are three parts of the window; crafting never shows in the farming tables. A click is a
        // page picked by hand: it stays until the activity moves on (Session/PageFollow.cs)
        FarmTab.Click += (_, _) => ShowPart("Farming");
        CraftTab.Click += (_, _) => ShowPart("Crafting");
        EventsTab.Click += (_, _) => ShowPart("Events");
        TimersTab.Click += (_, _) => ShowPart("Timers");
        Loaded += (_, _) => StartTimersTick();
        ContentRendered += (_, _) => WarmKeptFights();   // the kept fights read once the window is up, never on its thread
        CraftCreditLink.Click += (_, _) => Open("https://metabot.gg/en/aion-2/crafting");
        MobCreditLink.Click += (_, _) => Open(MobImages.CreditUrl);
        // no "Are you sure?": they happen at once with an Undo bar, and become final when it goes (Ui/MainWindow.Undo.cs)
        CraftResetLink.Click += async (_, _) => await StartCraftOver();
        CraftCsvLink.Click += (_, _) => SaveCraftsCsv();
        InstClearBtn.Click += async (_, _) => await ClearRuns();
        WireUndo();
        _mode = Mode.Open;
        ApplyModeLabels(); ResetTiles();
        BuildTray();
        _timer.Tick += (_, _) => Tick();
        // a count from the game's messages shows at once (Steven, 2026-11-13: "these numbers should be instantaneous"): one
        // redraw queued at a time, so a burst of pickups is one redraw, not one each
        _watcher.PacketCounted += () =>
        {
            if (Interlocked.Exchange(ref _packetTickQueued, 1) == 1) return;
            Dispatcher.BeginInvoke(() => { Interlocked.Exchange(ref _packetTickQueued, 0); Tick(); }, DispatcherPriority.Render);
        };
        // every count (a chat line's too): the figures and the Buddy redraw at once, at most every 100 ms (CountDue)
        _watcher.Counted += () =>
        {
            Interlocked.Exchange(ref _countAskedTicks, DateTime.UtcNow.Ticks);
            if (Interlocked.Exchange(ref _countQueued, 1) == 1) return;
            Dispatcher.BeginInvoke(CountDue, DispatcherPriority.Render);
        };
        _countTimer.Tick += (_, _) => { _countTimer.Stop(); CountDue(); };
        _timer.Start();
        SourceInitialized += OnSourceInitialized;
        WatchBalance();
        StateChanged += OnStateChanged;
        StateChanged += (_, _) => OnShownAgain();
        IsVisibleChanged += (_, ev) => { if (ev.NewValue is true) OnShownAgain(); };
        Closing += OnClosingWindow;

        // the tables grow with what's farmed and the window with them, never scrolling while it fits; 0.7.6 (Steven): the
        // window is never taller than the screen, so past that, one scroll area below the summary holds the pickups and
        // every table (they no longer scroll on their own). A wheel over a table scrolls the whole area.
        _screenMax = ScreenArea.Work.Height; ApplyMaxHeight();
        foreach (var inner in new[] { DropsScroll, CraftScroll })
            inner.PreviewMouseWheel += (_, ev) =>
            {
                ev.Handled = true;
                LowerScroll.RaiseEvent(new MouseWheelEventArgs(ev.MouseDevice, ev.Timestamp, ev.Delta) { RoutedEvent = MouseWheelEvent, Source = LowerScroll });
            };
        // Ctrl+wheel steps the window size (0.10.11, Ui/MainWindow.Fit.cs), as Ctrl+= and Ctrl+- do; a plain wheel scrolls as before
        PreviewMouseWheel += (_, ev) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0 || ev.Delta == 0) return;
            ev.Handled = true;
            StepWindowScale(ev.Delta > 0 ? 1 : -1);
        };
        Topmost = _prefs.AlwaysOnTop; TopmostBox.IsChecked = _prefs.AlwaysOnTop;   // Keep above other windows (0.10.26, Ui/MainWindow.Shell.cs)
        ShowPart(PageFollow.Farming, byHand: false);   // always Farming at the start, whatever page it closed on (0.8.55)
        SizeChanged += (_, _) => KeepOnScreen();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(RefitIfNeeded);   // the screen's scaling changed, or a screen with another one
        ShowTable(null);
        ServerRowState();
        InitWelcome();
        InitWhatsNew(watch);   // after an update, this version's notes once at the top (Ui/MainWindow.WhatsNew.cs)
        InitCounting(watch);   // Help improve counting: the choice applied, the one-time notice
        if (!HasServer) Say(L.T("Choose your region and server first: prices and drops are kept per server."), "Warn");
        else Say(L.T("Reading the chat whenever the game is open. Start run times a run."), "Faint");
        // the data folder's clean-up: pictures and miscount reports past their time, on its own thread, then hourly (Housekeeping)
        if (watch) Housekeeping.RunIfDue(DateTime.Now);
        // miscount reports the site couldn't take before (no connection, the route not deployed yet) go now, when the backoff allows
        if (watch) { var up = _settings.Upload; _ = Task.Run(async () => { try { await Upload.ReportClient.FlushAsync(up); } catch (Exception ex) { CrashLog.Write("miscount report upload", ex); } }); }
        if (watch) _watcher.Start();
        // the heartbeat: every 5 minutes while open and sharing, idle or not, so the site can tell an open tracker from a closed one (Upload/Heartbeat.cs)
        if (watch) Upload.Heartbeat.Start(_settings.Upload, () => (Upload.Heartbeat.StateOf(_watcher.GameRunning, _watcher.Chat != null), Upload.CharacterPayload.Now()?.id));
    }

    /// <summary>
    /// Once the chat and the zone have been found, steps 1 and 2 go behind the Settings button and the window
    /// shrinks to the mode picker, the tiles and the table. Settings brings the setup card back at any time.
    /// </summary>


    /// <summary>The main window is the live count only; everything that needs setting is in Options. Kept for layout renders.</summary>
    public void ShowCompact() => SetView(false);
    /// <summary>Full view, for layout renders.</summary>
    public void ShowFull() => SetView(true);






    /* ---------------- actions ---------------- */

    /// <summary>The label a run starts under; it is saved and shared under what it turned out to be.</summary>
    string ActivityName() => _mode == Mode.Gather ? "Gathering" : "Open world";

    /// <summary>
    /// Open world rates drops per kill. Gathering has no Kinah and no kills: the unit is the node. Which one is read from
    /// the chat (kills or gathers in the last few minutes), so the stats follow what the player is doing.
    /// Soul Crystals never enter either table; the summary line counts them.
    /// </summary>
    Mode _mode;

    void ApplyModeLabels()
    {
        var m = _mode;
        // three stats (the approved mock): the hour's Kinah is in the line under the big figure, so it isn't one of them
        (Tile1Label.Text, Tile2Label.Text, Tile3Label.Text, Tile4Label.Text) = m switch
        {
            Mode.Gather => (L.T("attempts an hour"), L.T("items an hour"), L.T("items a try"), ""),
            Mode.Mixed => ("", L.T("Kinah a kill"), L.T("kills an hour"), L.T("attempts an hour")),
            _ => ("", L.T("Kinah a kill"), L.T("kills an hour"), L.T("drops a kill")),
        };
        Tile1.Visibility = m == Mode.Gather ? Visibility.Visible : Visibility.Collapsed;
        Tile4.Visibility = m == Mode.Gather ? Visibility.Collapsed : Visibility.Visible;
        // the fifth tile: what the hour is worth if the tradeable items are sold on the Market (plus the Kinah, in open world)
        Tile5Label.Text = m == Mode.Gather ? L.T("value/hr") : L.T("total/hr");
        if (!Farming && _watcher.Chat == null && !_demo) ShowTable(null);
    }


    /// <summary>Redraws the table for the count on screen: the run, the run just stopped, or the live count.</summary>
    /// <summary>"Looks wrong? Report" on a drop or gathered row: flags the item so nothing about it is sent to the site; "Undo" takes the flag off.</summary>
    void ReportClick(object sender, RoutedEventArgs e)
    {
        if (RowOf((sender as FrameworkContentElement)?.DataContext) is not { } r || r.Report.Length == 0) return;
        ToggleReport(r);
    }

    /// <summary>Report, or its Undo, for a drop or gathered item: from its row's link, or the card a click on its LOOT slot opens.</summary>
    void ToggleReport(DropRow r)
    {
        if (r.Report.Length == 0) return;
        bool on = ReportedDrops.Toggle(r.Report);
        CrashLog.Note(on ? $"reported: {r.Report} (not sent to the site)" : $"report undone: {r.Report}");
        // a flagged drop also keeps the last minute of what was read, so the misread can be found and fixed
        string? saved = null;
        if (on && _watcher.Chat is { } c) { try { saved = c.WriteReport(r.Report); } catch (Exception ex) { CrashLog.Write("miscount report", ex); } }
        Say(on ? L.F("{0} won't be sent to the site. Thanks for flagging it.", r.Report) + (saved != null ? " " + L.T("The last minute is saved in your reports folder.") : "") : L.F("{0} counts again.", r.Report), "Faint");
        if (saved != null) Status.ToolTip = saved;
        if (saved != null) _ = SendReportPictures(saved, "Looks wrong? on " + r.Report);
        Redraw();
    }

    /// <summary>
    /// A saved report's loot list and crafting panel pictures go to the site when the player turned that on (Options ›
    /// Sharing, off by default) and sharing is on; never the chat. The status line says how it went.
    /// </summary>
    async Task SendReportPictures(string dir, string why)
    {
        if (!_prefs.SendReportFrames || !_prefs.Share) return;
        try
        {
            var (ok, note) = await Upload.AccuracyClient.SendFramesAsync(_settings.Upload, dir, why);
            CrashLog.Note($"miscount pictures: {(ok ? "sent" : "not sent")} ({note})");
            // a failed send is final, so the folder is marked: the clean-up keeps it for the player to attach by hand
            if (!ok && ReportBuffer.HasSendablePictures(dir)) ReportBuffer.MarkUnsent(dir, note); else ReportBuffer.ClearUnsent(dir);
            Say(ok ? L.F("Report saved and its pictures sent ({0}). Thanks: they become tests the tracker must pass.", note) : L.F("Report saved on this PC; its pictures weren't sent ({0}).", note), ok ? "Good" : "Faint");
        }
        catch (Exception ex) { CrashLog.Write("miscount pictures", ex); }
    }

    /// <summary>
    /// "Report a miscount": the last minute of what the tracker read and counted (ReportBuffer), saved to a folder on this
    /// PC as before, and since 0.9.0 sent to the site's report table in the background (Upload/ReportClient.cs; Steven,
    /// 2026-10-30: reports should arrive by themselves, not wait for a zip on Discord). Other players' chat is taken out
    /// before it goes; no pictures go with it. The first time, while pictures are off, it asks whether to keep them (on
    /// this PC). The status line says "Report sent", or that it waits for the site, and nothing more.
    /// </summary>
    void ReportMiscount()
    {
        var c = _watcher.Chat;
        // not reading the game yet: a diagnostics report instead (Ui/MainWindow.Diagnostics.cs), so the cause can be seen
        if (c == null) { if (!_demo) ReportDiagnostics(); else Say(L.T("Nothing to report yet: the last minute is kept once the tracker is reading the game."), "Warn"); return; }
        // no question box (2026-11-18: a friend's game crashed as he sent a report): a modal box takes the focus from a
        // fullscreen game. Pictures stay as Options › Sharing has them; the report goes at once.
        const bool asked = false;
        try
        {
            var dir = c.WriteReport("");
            AppendDiagnostics(dir);   // the overlays' state too, so a meter that doesn't show can be told from the report (Ui/MainWindow.Diagnostics.cs)
            Status.ToolTip = dir;
            _ = SendReportPictures(dir, "Report a miscount");
            Say(L.T("Sending the report…") + (asked ? " " + L.T("Pictures are kept on this PC from now on.") : ""), "Faint");
            _ = UploadReport(dir, "Report a miscount", "");
        }
        catch (Exception ex) { CrashLog.Write("miscount report", ex); Say(L.F("Couldn't save the report: {0}", ex.Message), "Bad"); }
    }

    /// <summary>
    /// A saved report folder to the site (ReportClient), built and sent on a worker thread so neither the window nor the
    /// reader waits for it; then one short line in the status bar, no figures.
    /// </summary>
    async Task UploadReport(string dir, string why, string flagged)
    {
        var server = Upload.ServerKeys.Build(RegionKey, Server?.Label ?? "");
        var u = _settings.Upload;
        try
        {
            var o = await Task.Run(() => Upload.ReportClient.SendAsync(u, dir, why, flagged, server));
            Say(o switch
            {
                Upload.ReportClient.Outcome.Sent => L.T("Report sent. Thanks: it helps fix the count."),
                Upload.ReportClient.Outcome.Queued => L.T("Report saved; it will send when the site answers."),
                _ => L.T("Report saved on this PC."),
            }, o == Upload.ReportClient.Outcome.Sent ? "Good" : "Faint");
        }
        catch (Exception ex) { CrashLog.Write("miscount report upload", ex); Say(L.T("Report saved on this PC."), "Faint"); }
    }

    void Redraw()
    {
        var e = Shown();
        if (_demo && _demoEngine != null) { FillNumbers(_demoEngine, _demoElapsed); FillLive(); FillAccuracyCard(); FillToday(); BalanceFull(); return; }   // a layout render keeps its sample
        if (e != null) FillNumbers(e, e.Active); else { ShowTable(null); _hasSummary = false; _lootHere = null; FillLoot(); }
        FillLive();
        FillAccuracyCard();
        FillToday();
        BalanceFull();   // Full view: Just dropped and Where to farm in the column that evens the two out (Ui/MainWindow.QuestFull.cs)
    }

    /// <summary>One line of the recent pickups strip; Tip says, in plain words, how it was read (on hover).</summary>
    public sealed record PickupRow(string Time, string What, string Tip);

    /// <summary>The reader's "chat · recovered" and the like, as a sentence a player can use.</summary>
    static string ViaTip(string via)
    {
        var parts = new List<string>();
        foreach (var v in via.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            parts.Add(v switch
            {
                "chat" => L.T("Read in the chat."),
                "recovered" => L.T("Read again after the line scrolled away or came out blurred."),
                "guessed" => L.T("Part of the name was hidden, so it was matched to the closest item. Hover the item's row and press Report if it's not right."),
                "loot list" => L.T("Only the loot list beside your character showed it; the chat didn't."),
                _ => char.ToUpperInvariant(v[0]) + v[1..] + ".",
            });
        return string.Join(" ", parts);
    }

    /// <summary>
    /// The count the window shows: this zone since you arrived (or since the run started), unless All zones is on; then the
    /// run, or the live count. A run just stopped shows for a few seconds either way.
    /// </summary>
    SessionEngine? Shown()
    {
        if (_clearedView != null) return _clearedView;   // Clear everything, while it can still be undone
        var chat = _watcher.Chat; var farm = RunEngine;
        if (farm == null && _lastRun != null && DateTime.UtcNow < _lastRunUntil) return _lastRun;
        // one screen (0.10.70): the run, or every zone since the last break (GameWatcher.AllView), with the place's share
        // beside each figure (HereOf). It showed the always-on count before 0.8.50, which is shared and started over every
        // 15 minutes, so the overall count emptied itself on its own
        return farm ?? (chat != null ? _watcher.AllView : null);
    }

    string ViewTitle() => RunEngine != null ? "this run" : "every zone since your last break";   // English keys: shown through L.T

    void ResetTiles() { KinahHr.Text = "0"; KinahKill.Text = _mode != Mode.Gather ? "" : "0"; KillsHr.Text = "0"; DropsHr.Text = "0"; ValueHr.Text = ""; }

    /// <param name="fromWindow">True for the window's Start/Stop button; the shortcut and the tray pass false.</param>
    async Task Toggle(bool fromWindow = false)
    {
        if (_welcome) { Say(L.T("Choose your server first."), "Warn"); return; }
        // Start while a stop can still be undone: that stop becomes final (saved and shared), and a new run starts
        if (_stopPending) { await CommitPending(); await StartTracking(); return; }
        if (!Farming) await StartTracking();
        // the window's own Stop gets the Undo bar; the shortcut and the tray stop at once, as before
        else if (fromWindow) await StopFromWindow();
        else await StopTracking();
    }

    /// <summary>Says something in the status line and on the Options window's reading page when it is open.</summary>
    void Report(string text, string tone)
    {
        Say(text, tone);
        _options?.ShowNote(text, tone);
    }

    /// <summary>Drag a box around the chat by hand. The Options window hides itself around this.</summary>
    public void PickChat()
    {
        bool was = IsVisible;
        Hide();
        try { var r = RegionPickerWindow.Pick(); if (r != null) { _region = r; _prefs.ManualChat = true; RegionStore.Save(r.Value); _watcher.ManualChat = r; _ = _watcher.ResetChatAsync(); SetPreview(null); } }
        finally { if (was) { Show(); Activate(); } }
        if (_region != null && _prefs.ManualChat) Report(L.T("Chat area chosen by hand. The zone is still read from the minimap if the game window is found. Press Test read, then Start."), "Good");
    }

    /// <summary>The step-by-step setup check (first run, and Options › Game reading › Check the setup).</summary>
    public CalibrationWindow OpenCalibration(Window owner)
    {
        var w = new CalibrationWindow(_settings, _items.Knows, () => _prefs.ManualChat ? _region : null, PickChat, () => HotkeyText) { Owner = owner };
        w.Show();
        return w;
    }

    /// <summary>Back to finding the chat on its own.</summary>
    public void ResetChat()
    {
        _region = null; _prefs.ManualChat = false; RegionStore.Clear(); _watcher.ManualChat = null; _ = _watcher.ResetChatAsync();
        SetPreview(null);
        Report(L.T("Back to automatic: the chat is found when you start."), "Faint");
    }

    /// <summary>Finds the game, the chat and the zone right now and shows what it found, without starting a run.</summary>
    public async Task DetectNow()
    {
        Report(L.T("Looking for the game window, the chat and the zone…"), "Faint");
        try
        {
            var game = GameWindow.Find(_settings.ProcessHints);
            if (game == null) { Report(L.T("The game window wasn't found. Start the game in borderless or windowed mode, or choose the chat yourself."), "Warn"); return; }
            if (_hud != null) { _hud.Hide(); }   // never read our own panel
            if (GameWindow.Covered(ChatLocator.Corner(game.Value), _settings.ProcessHints) is { } cover)
            {
                Report(L.F("The chat corner of the game is out of view: {0} is over it. Move it off the bottom-left of the game, then Detect again.", cover), "Warn");
                return;
            }
            var (region, note) = await Task.Run(() => ChatLocator.DetectAsync(game.Value));
            var (zone, _) = await Task.Run(() => ZoneLocator.DetectAsync(game.Value));
            ZoneLbl.Text = L.F("Zone: {0}", zone ?? L.T("not read yet"));
            var g = game.Value;
            var marks = region != null ? new[] { (region.Value, TrackerSession.ChatColor), (ZoneLocator.Strip(g), TrackerSession.ZoneColor) } : new[] { (ZoneLocator.Strip(g), TrackerSession.ZoneColor) };
            SetPreview(await Task.Run(() => ScreenReader.Frame(g, 480, marks)));
            if (region == null)
            {
                Report(L.F("Couldn't see the chat ({0}). Open the chat so its input box shows (press Enter once, or pin the chat window in the game's chat settings), then Detect again, or choose the chat yourself.", note), "Warn");
                return;
            }
            bool wasManual = _watcher.ManualChat != null;
            _region = region; _prefs.ManualChat = false; RegionStore.Clear(); _watcher.ManualChat = null;
            if (wasManual) await _watcher.ResetChatAsync();
            ShowFix(false);
            Report(zone != null ? L.F("Found the chat ({0}) and the zone. Press Start whenever you're ready.", note) : L.F("Found the chat ({0}). Press Start whenever you're ready.", note), "Good");
        }
        catch (Exception ex) { Report(ex.Message, "Bad"); }
    }

    public async Task TestRead()
    {
        if (_region == null) { await DetectNow(); if (_region == null) return; }
        Report(L.T("Reading…"), "Faint");
        try
        {
            if (GameWindow.Covered(_region.Value, _settings.ProcessHints) is { } cover)
            {
                Report(cover.StartsWith("the game") ? L.F("The chat is out of view: {0}. Only the game is read; bring it into view, then Test read again.", cover) : L.F("The chat is out of view: {0} is over it. Only the game is read; bring it into view, then Test read again.", cover), "Warn");
                return;
            }
            var reader = new ScreenReader(_region.Value, _settings.Ocr.Scale);
            var parser = new ChatParser(_items);
            var lines = await Task.Run(() => reader.ReadAsync());
            var game = GameWindow.Find(_settings.ProcessHints);
            SetPreview(game is { } gw ? await Task.Run(() => ScreenReader.Frame(gw, 480, (_region.Value, TrackerSession.ChatColor), (ZoneLocator.Strip(gw), TrackerSession.ZoneColor))) : reader.Thumb);
            var engine = new SessionEngine(_items);
            int hits = 0;
            foreach (var l in lines) foreach (var ev in parser.Parse(l, DateTime.UtcNow)) { engine.Apply(ev); hits++; }
            TableTitle.Text = L.T("TEST READ · WHAT'S ON SCREEN NOW");
            ShowTable(engine, TimeSpan.FromHours(1));
            Summary.Text = L.F("{0} lines read · {1} loot or kill lines", lines.Count, hits);
            if (lines.Count == 0) Report(L.T("Nothing recognized. Use borderless or windowed mode and make sure the box covers the chat text."), "Warn");
            else if (hits == 0) Report(L.F("{0} line(s) read but none look like loot. Loot something first, or try a bigger chat font or a tighter box.", lines.Count), "Warn");
            else Report(L.F("Reads fine: {0} loot or kill line(s) out of {1}. Ready to start.", hits, lines.Count), "Good");
        }
        catch (Exception ex) { Report(ex.Message, "Bad"); }
    }

    async Task StartTracking()
    {
        SavePrefs();
        if (Server is not { } server) { Say(L.T("Choose your region and server first: prices and drops are kept per server."), "Warn"); ServerRowState(); return; }
        StartBtn.IsEnabled = false;
        Say(_watcher.Chat == null ? L.T("Finding the chat and the zone…") : L.T("Starting…"), "Faint");
        try
        {
            _settings.Upload.Enabled = _prefs.Share;
            var chat = await _watcher.EnsureChatAsync();
            _region = chat.Region;
            // Start run is the fresh start (0.9.13): counts on the tables start over with it, held so Undo can bring them back
            await CommitPending();
            bool fromZero = HasCounts();
            if (fromZero) _watcher.HoldViews();
            var farm = _watcher.StartFarm(ActivityName());
            _lastRun = null;
            ZoneLbl.Text = chat.Zone ?? L.T("Zone not read yet");
            EnsureHud();
            _tableWhat = ViewTitle();
            Redraw();
            SetTrackingUi(true);
            ShowFix(false);
            var zoneNow = chat.Zone ?? L.T("zone not read yet");
            Say(HotkeyText.Length > 0
                ? (fromZero ? L.F("Run started from zero · {0}. Minimize this window; the panel and {1} keep working.", zoneNow, HotkeyText) : L.F("Run started · {0}. Minimize this window; the panel and {1} keep working.", zoneNow, HotkeyText))
                : (fromZero ? L.F("Run started from zero · {0}. Minimize this window; the panel and the tray keep working.", zoneNow) : L.F("Run started · {0}. Minimize this window; the panel and the tray keep working.", zoneNow)), "Faint");
            FlashHud(fromZero ? L.T("Run started from zero") : L.T("Run started"));   // the shortcut pressed in the game shows it took
            if (fromZero) await OfferFromZero();
        }
        catch (Exception ex)
        {
            StartBtn.IsEnabled = true;
            ShowFix(true);   // the fix is one click away, in Options › Game reading
            Say(HudKit.Say(ex.Message), "Warn");
        }
    }

    /// <param name="fromWindow">
    /// True for the window's own Stop button: the window comes forward to show the result. The shortcut, the tray, the game
    /// closing and a character change leave the windows where they are, so a stop mid-fight never pops the tracker over the game.
    /// </param>
    async Task StopTracking(bool fromWindow = false)
    {
        // a stop from anywhere else (the shortcut, the tray, the game closing, an update) makes the window's waiting one final
        if (_pendingUndo?.Kind == "stop") EndUndo();
        // a run started from zero that is stopped before its bar goes: the start is final first (the old counts are not coming back)
        if (_pendingUndo?.Kind == "fresh") await CommitPending();
        _stopPending = false;
        var e = _watcher.StopFarm(); if (e == null) return;
        // shared and saved under what the run turned out to be, not the label picked before it started
        var chat = _watcher.Chat; var kind = e.Events > 0 ? GameWatcher.DominantKind(e) : _watcher.FarmKind; var activity = TrackerSession.ActivityOf(e, kind);
        StartBtn.IsEnabled = false; Say(L.T("Stopping…"), "Faint");
        long worth = BestRuns.Value(e);
        KeepShareRun(e);   // Share's Last run
        // the zone's best as it was before this run is offered to it, for the recap's "Your best here"
        var bestBefore = BestRuns.For(Server?.Label ?? "", e.Zone);
        FlashHud(worth > 0 ? L.F("Run stopped · {0} this run", Fk(worth)) : L.T("Run stopped"));
        if (fromWindow)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Show(); Activate();
        }
        // the window goes straight back to the live count (the player's call: Stop must not look like counting stopped);
        // the run's result stays on the status line for a few seconds and in the history
        _lastRun = null; _lastRunUntil = DateTime.MinValue;
        var t = e.Totals();
        string ran = $"{e.Elapsed:hh\\:mm\\:ss}" + (t.Kinah > 0 ? L.F(" · {0} Kinah", Fk(t.Kinah)) : "") + (t.Kills > 0 ? L.F(" · {0} kills", t.Kills) : "") + (t.Nodes > 0 ? L.F(" · {0} attempts", t.Nodes) : "") + (t.Drops > 0 ? L.F(" · {0} items", t.Drops) : "");
        string msg, tone = "Faint"; bool shared = false; bool eligible = e.Elapsed.TotalMinutes >= 5 && e.Events > 0;
        if (!eligible) msg = L.F("Run stopped ({0}). Under 5 minutes or no loot seen, so it isn't shared.", ran);
        else if (!_prefs.Share) msg = L.F("Run stopped ({0}). Sharing is off, so it stays on this PC.", ran);
        else if (string.IsNullOrWhiteSpace(_settings.Upload.Endpoint)) msg = L.F("Run stopped ({0}). No sharing address in settings.json, so it stays on this PC.", ran);
        else if (chat != null && await chat.UploadAsync(_settings, e, kind, activity)) { msg = L.F("Run stopped ({0}) and shared anonymously.", ran); tone = "Good"; shared = true; }
        else { msg = L.F("Run stopped ({0}). Not shared: {1}. Kept on this PC.", ran, Upload.Uploader.LastError.Length > 0 ? Upload.Uploader.LastErrorShown : L.T("couldn't reach the site")); tone = "Warn"; }
        if (e.Events > 0)
        {
            SessionStore.Append(e, _items, activity, _settings, shared, Server?.Label ?? "");
            try { BestRuns.OfferRun(Server?.Label ?? "", e, _items); } catch (Exception ex) { CrashLog.Write("best runs", ex); }
            msg += " " + L.F("Saved to your history ({0} runs). Still counting.", SessionStore.Count());
        }
        SetTrackingUi(false);
        SayOnLine(msg, tone);   // a result to read, so on the line for 15 s, not a passing toast
        _statusHoldUntil = DateTime.UtcNow.AddSeconds(15);
        Tick();
        RecapFarm(e, worth, bestBefore);   // the run-end card (Ui/MainWindow.Recap.cs)
    }

    /// <summary>A message the live status line mustn't overwrite yet (a stopped run's result).</summary>
    DateTime _statusHoldUntil;

    void SetTrackingUi(bool on)
    {
        StartBtn.Content = on ? L.T("Stop run") : L.T("Start run");
        StartBtn.SetResourceReference(ForegroundProperty, on ? "Coral" : "Ink");   // coral while a run is on (the quiet pill, 2026-11-07)
        StartBtn.SetResourceReference(BorderBrushProperty, on ? "Coral" : "CardLineHover");
        StartBtn.IsEnabled = on || HasServer;
        _trayToggle.Text = on ? L.T("Stop run") : L.T("Start run");
        UpdateStartHint(on);
        UpdateTrayTip();
    }

    /// <summary>The tray icon's hover text: what the tracker is doing now (a notify icon's text is at most 63 characters).</summary>
    void UpdateTrayTip()
    {
        var chat = _watcher.Chat;
        string what = Farming ? "farming"
            : _watcher.GameRect == null ? "waiting for the game"
            : chat == null ? "looking for the chat"
            : chat.Paused.Length > 0 ? "paused"
            : chat.LastError.Length > 0 ? "read problem"
            : "reading";
        var tip = "Kinah Ledger · " + L.T(what) + (UpdateReady ? " · " + L.T("update ready") : "");
        if (tip != _trayTip) { _trayTip = tip; try { _tray.Text = tip; } catch (Exception) { /* a text over the limit must not stop the tick */ } }
        // the icon says it too, with a dot: red for a read problem, amber for paused, teal for an update ready; none while all is well
        var dot = what == "read problem" ? System.Drawing.Color.FromArgb(0xFF, 0x6B, 0x5E) : what == "paused" ? System.Drawing.Color.FromArgb(0xF3, 0xB4, 0x5E)
            : UpdateReady ? System.Drawing.Color.FromArgb(0x3D, 0xD6, 0x8C) : System.Drawing.Color.Empty;
        if (dot != _trayDot)
        {
            _trayDot = dot;
            try { _tray.Icon = dot.IsEmpty ? Native.AppIcon() : Native.AppIconWithDot(dot); } catch (Exception ex) { CrashLog.Write("tray icon", ex); }
        }
    }
    string _trayTip = "";
    System.Drawing.Color _trayDot = System.Drawing.Color.Empty;

    /// <summary>
    /// The 500 ms refresh. An exception in it used to reach the app's handler every half second, a dialog each time: now it is
    /// logged (at most once a minute) and the status line says so (at most once every few minutes); the next tick tries again.
    /// </summary>
    void Tick()
    {
        try { TickCore(); }
        catch (Exception ex)
        {
            var now = DateTime.UtcNow;
            if (now - _tickLoggedAt >= TimeSpan.FromMinutes(1)) { _tickLoggedAt = now; CrashLog.Write("refresh", ex); }
            if (now - _tickSaidAt >= TimeSpan.FromMinutes(5))
            {
                _tickSaidAt = now;
                Say(L.T("Something went wrong, see log"), "Warn");
                Status.ToolTip = L.F("The window's refresh hit an error and carries on. Details are in {0}", CrashLog.CrashPath);
            }
        }
    }
    DateTime _tickLoggedAt = DateTime.MinValue, _tickSaidAt = DateTime.MinValue;

    /// <summary>
    /// Reads the kept fights (EncounterStore.All, tens of MB) on a low-priority thread of its own, once, as soon as the window
    /// is up: before 2026-12-13 the first read came from whoever asked first, and opening the Parser page before the game's
    /// session had asked held the window's thread for the whole read (2.1 s with 469 fights). Later asks get the kept copy.
    /// </summary>
    void WarmKeptFights()
    {
        if (_fightsWarm || _demo) return;
        _fightsWarm = true;
        new Thread(() => { try { TrackerSession.FightStore.All(); } catch (Exception ex) { CrashLog.Write("parser: reading the fights", ex); } })
            { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "kept fights" }.Start();
    }
    bool _fightsWarm;

    /// <summary>
    /// The window is out of sight: hidden to the tray (also a start in the tray, which never shows it) or minimized. Its pages
    /// are not drawn then (2026-12-13): every half second they were built for nobody. A window that never got a handle (a
    /// test's, a render's) is never away, and neither is a layout render's.
    /// </summary>
    bool Away => _hasHandle && !_demo && (!IsVisible || WindowState == WindowState.Minimized);
    bool _hasHandle;

    /// <summary>The window shows again (from the tray, or restored): everything it skipped is drawn at once.</summary>
    void OnShownAgain()
    {
        if (Away) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Away || _demo) return;
            try { Redraw(); } catch (Exception ex) { CrashLog.Write("refresh", ex); }   // also a count no tick draws (a run that ended while away, no game)
            Tick();
        }, DispatcherPriority.Render);
    }
    readonly DateTime _builtAt = DateTime.UtcNow;

    void TickCore()
    {
        if (_demo || _moving) return;
        if (!_fightsWarm && DateTime.UtcNow - _builtAt >= TimeSpan.FromSeconds(5)) WarmKeptFights();   // a window started in the tray is never rendered
        Interlocked.Exchange(ref _tickStartTicks, DateTime.UtcNow.Ticks);   // the counts in by now are drawn by this tick (CountDue)
        WatchGame();
        var chat = _watcher.Chat; var farm = RunEngine;
        HookRunClosed(chat);   // an expedition's recap (Ui/MainWindow.Recap.cs)
        var show = Shown();
        if (show != null && (farm != null || show != _lastRun))
        {
            // the tiles follow what the player is doing now (kills or gathers in the last few minutes), in a run or not:
            // a stretch of gathering shows attempts per hour, mob farming Kinah per hour
            // both at once (a node between mobs): one mixed set that holds until one of them has stopped for a few minutes
            var dom = show.MixedAt(DateTime.UtcNow) ? Mode.Mixed : show.RecentKind is { } rk ? (rk == "Gathering" ? Mode.Gather : Mode.Open) : show.Events > 0 ? ModeOf(show) : _mode;
            if (dom != _mode) { _mode = dom; ApplyModeLabels(); }
            if (show != _lastRun) _tableWhat = ViewTitle();
            FillNumbers(show, show.Active);
        }
        else if (chat == null) { TableTitle.Text = _watcher.GameRect == null ? L.T("Reading starts once the game is open") : L.T("Looking for the chat"); Motion.Blank(HeadRate, "hero", " "); HeadRateUnit.Visibility = Visibility.Collapsed; }
        FillReading(chat, show);
        UpdateTrayTip();
        // the live dot: the game is being read right now
        LiveMark.Visibility = chat != null && chat.Paused.Length == 0 && chat.LastError.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (farm?.Paused == true && !TableTitle.Text.EndsWith(L.T(" · paused"))) TableTitle.Text += L.T(" · paused");
        // the zone is the run card's title, as the site's "best place" card names its zone
        ZoneLbl.Text = chat?.Zone ?? (_watcher.GameRect == null ? L.T("Waiting for the game") : L.T("Zone not read yet"));
        // with no zone on the list, what the minimap corner said, so a zone the list doesn't have yet can be named and added
        ZoneLbl.ToolTip = chat?.Zone == null && chat?.ZoneNote is { Length: > 0 } zn ? zn + "\n\n" + L.T("A zone has to be on the tracker's zone list to count. Send the name shown here to have it added.") : null;
        if (DateTime.UtcNow < _statusHoldUntil) { /* a stopped run's result is still showing */ }
        else if (chat == null) Tell(_watcher.GameRect == null ? L.T("Waiting for the game. Reading starts on its own once the game is open.") : L.F("Looking for the chat… {0}", HudKit.Say(_watcher.ChatNote)), "Faint");
        else if (chat.LastError.Length > 0) Tell(L.F("Read problem: {0}", HudKit.Say(chat.LastError)), "Bad");
        else if (chat.Paused.Length > 0) Tell(L.F("Paused: {0}. Only the game is read, so reading picks up when the chat is in view again · {1}", HudKit.Say(chat.Paused), MarketShort()), "Warn");
        else
        {
            // one plain line; the reader's details (reads, Market, the Kinah counter, uploads) are on hover
            // the footer (the approved mock): "Tracking Western Cantas Valley · last: Spiritstone acquired"; read counts on hover
            var line = !chat.ChatFound ? L.T("Reading the game: crafting, loot and zone. The chat is picked up as soon as it shows.")
                : chat.LastLine.Length > 0 ? L.F("Last: {0}", chat.LastLine) : chat.Zone is { Length: > 0 } tz ? L.F("Tracking {0}", tz) : L.T("Reading the chat");
            _lastRead = chat.ChatFound ? line : "";
            // the Farming page says nothing here while all is well (2026-10-28, the calm page): the last line read is in ⋯
            // sharing that isn't getting through is the one thing that line does say
            if (_part == "Farming" && chat.ChatFound && _watcher.ShareFailing && _settings.Upload.Enabled) Tell(_watcher.ShareLine, "Warn");
            else Tell(_part == "Farming" && chat.ChatFound ? "" : line, "Faint");
        }
        if (chat != null && _options is { WantsPreview: true } && ++_ticks % 4 == 0 && !_framing)
        {
            // the whole game with the chat, map and (when open) Market outlined, refreshed every couple of seconds off the UI thread
            _framing = true;
            var marks = MarketMarks();
            _ = Task.Run(() => chat.Frame(480, marks)).ContinueWith(t => Dispatcher.Invoke(() => { _framing = false; if (t.Status == TaskStatus.RanToCompletion) SetPreview(t.Result); }));
        }
        // the panel over the game shows whenever its switch is on and the chat is being read: the run while one is on, the
        // always-on count otherwise. It was a farming-run thing before 0.7.1, which left the overlay missing most of the time.
        // the panel over the game can't stop the rest of the refresh (the Crafting table, the pickups) if it fails to open
        if (HudWanted && chat != null) { try { EnsureHud(); } catch (Exception ex) { if (!_hudFailed) { _hudFailed = true; CrashLog.Write("panel over the game", ex); } } }
        PlacementGuideTick();   // once after the first run's setup check, when the game is in front (Ui/MainWindow.Overlay.cs)
        if (chat != null) FollowActivity(chat.Doing.Current.Kind, DateTime.UtcNow);   // Farming, Crafting or Events, as the player is doing
        // out of sight (in the tray, minimized) the window's own pages wait: they are drawn afresh when it shows (OnShownAgain).
        // The overlay, alerts, quests, goals and the Parser's overlay below keep running, and so does what feeds them
        bool away = Away;
        if (_part == "Crafting" && !away) FillCraft(CraftShown);
        if (!away) { FillLive(); FillAccuracyCard(); }
        if (!away || _part == "Farming") FillToday();   // the Today strip over Farming and Events (Ui/MainWindow.Today.cs); on Farming it keeps the quests' counts (FillLoot)
        AlertTick();
        ShareTick();   // the Share sheet's preview follows the count (Ui/MainWindow.Share.cs)
        GoalTick();   // a goal reached is said once, on the panel and in the status line (Ui/MainWindow.Goals.cs)
        QuestTick();   // a quest reached is credited and said once (Ui/MainWindow.Quests.cs)
        if (_part == "Quests" && !away) FillQuestsPage();   // the page follows the counts (Ui/MainWindow.QuestsPage.cs)
        ParserTick();   // the Parser page and the fight overlay (Ui/MainWindow.Parser.cs)
        PriceAlertTick();
        UpdateHud();
    }

    /// <summary>The figures the panel over the game can show, from the last FillNumbers, so the panel and the window always agree.</summary>
    readonly Dictionary<string, string> _hudValues = new();

    /// <summary>The panel over the game, with the figures the window worked out last.</summary>
    void UpdateHud()
    {
        if (_hud == null) return;
        _hudValues["show"] = HudPresence();
        _hudValues["unlocked"] = HudMoving ? "move" : (_hudPreview?.HudLocked ?? _hudPrefs.Locked) ? "" : "1";   // a lock being tried in Options shows at once
        HudRunValues();
        _hudValues["last"] = _demo ? "Spiritstone ×1" : _watcher.Chat?.RecentPickups(1).FirstOrDefault()?.What ?? "";
        HudFeed();
        _hudValues["notice"] = HudNotice();   // a price alert, the shortcut's problem or a waiting update (Ui/MainWindow.Notices.cs)
        _hudValues["noticeClock"] = HudNoticeClock();   // the That was wrong notice's gold line, while it counts down
        _hud.Update(_hudValues);
        _hud.SetAccuracy(HudAccuracy, HudAccuracyToLook);   // only with Show accuracy details on (MainWindow.AccuracyCard.cs)
    }

    /// <summary>The panel's figures, for layout renders of the panel.</summary>
    public IReadOnlyDictionary<string, string> HudValues => _hudValues;

    /// <summary>The Kinah balance counter in a few words for the status line: still looking for it, or the last good read.</summary>
    string BalanceShort()
    {
        var b = _watcher.Balance.Tracker;
        return _watcher.KinahBalance is long v ? L.F("Kinah {0:N0}", v) : b.KinahLeft != null ? L.T("Kinah counter found") : L.T("Kinah counter: pick up Kina to find it");
    }

    /// <summary>The Market in a few words for the status line.</summary>
    string MarketShort()
    {
        var m = _watcher.Market;
        if (!m.Enabled) return L.T("Market: off with sharing");
        if (m.Detected) return L.F("Market: open · {0:N0} asks", m.AsksSeen);
        return m.AsksSeen > 0 ? L.F("Market: {0:N0} asks · {1:N0} shared", m.AsksSeen, m.Shared) : L.T("Market: watching");
    }

    /// <param name="Value">What the tradeable items would sell for on the Market, after its cut; bound items can't be sold.</param>
    /// <param name="Priced">Tradeable items with a price; <paramref name="Unpriced"/> those without, left out of the value.</param>
    /// <param name="Unsure">Items with only an unsure price (one listing, or too old): shown dimmed with "~", not in the value, and not counted as unpriced.</param>
    /// <param name="Gross">What the priced tradeable items sell for before the Market's fee and tax.</param>
    sealed record Tables(List<DropRow> Drops, List<DropRow> Gathered, long DropCount, long GatherCount, long Value, int Priced, int Unpriced, List<DropRow> Mobs, long Gross = 0, List<DropRow>? Pets = null, List<SkillBox>? Skills = null, int DropsUnpriced = 0, int Unsure = 0, int DropsUnsure = 0);

    /// <summary>
    /// A gathering skill's own box under the drops: its attempts, how many failed or came plentiful, the pace and what its
    /// items are worth; from the game's messages also the nodes they were on and the upgrade rolls won (0 when the screen
    /// counted), the worth an hour, and a line per kind of node.
    /// </summary>
    sealed record SkillBox(string Name, int Attempts, int Failed, int Plentiful, double PerHour, long Value, int Nodes = 0, int Upgrades = 0, double ValuePerHour = 0, List<NodeKindLine>? Kinds = null);

    /// <summary>One kind of node under a skill (an Orichalcum Ore node): its attempts, the nodes, upgrades won, fails and the attempts an hour.</summary>
    sealed record NodeKindLine(string Node, int Attempts, int Nodes, int Upgrades, int Failed, double PerHour);

    /// <summary>A crafting material (the item list's "Craft Resource" or "Crafting Material"): listed under its own sub-line in the drops.</summary>
    static bool IsMaterial(string category) => category.Contains("Craft", StringComparison.OrdinalIgnoreCase) || category.Contains("Material", StringComparison.OrdinalIgnoreCase);

    // what the card's head says after the activity and the clock: "this run", "this zone", ...
    string _tableWhat = "counted while the game is open";

    /// <summary>
    /// Splits the session into mob drops (rated per kill) and gathered materials grouped by skill (each skill rated
    /// against its own attempts). Soul Crystals stay out of both: the summary line counts them.
    /// </summary>
    Tables Build(SessionEngine e, double hours, int kills)
    {
        var drops = new List<DropRow>(); long dc = 0, gc = 0, value = 0, gross = 0; int priced = 0, unpriced = 0, dropsUnpriced = 0, unsure = 0, dropsUnsure = 0;
        // the enemies fought in this view and their loot tables: odds count only kills of enemies that can drop the item
        var ms = e.MobSnapshot();
        _lastMobKinah = ms.Sum(m => (long)m.Kinah);
        var book = LootBook.Current;
        var tabled = ms.Where(m => book.Knows(m.Name)).ToList();
        var bySkill = new Dictionary<GatherFamily, List<(string name, int total)>>();
        var bySkillGrade = new Dictionary<string, string>();
        var worth = new Dictionary<string, string>();
        var worthN = new Dictionary<string, long>();
        var keptN = new Dictionary<string, long>();
        foreach (var r in e.ItemRows())
        {
            int total = r.Count + r.Bound;
            // a row's value is its tradeable copies at the lowest Market price, after the Market's cut, so the rows add up to
            // the Session's "Loot, after the Market's 12%" (2026-10-25: they were before it; the CI render's Thick hide read
            // 45,100, which is 39,688 after the cut). Worth stays before the cut: Top drops and the Discord card rank by it,
            // and the card says "at the lowest Market ask". Bound copies can't be sold. A missing price is a blank cell,
            // said once in the section line ("6 have no price yet")
            string rowValue = "";
            if (r.Count > 0)
            {
                if (PriceBook.QuoteOf(r.Name) is { Price: > 0 } q)
                {
                    long g0 = q.Price * r.Count, kept = (long)Math.Round(g0 * PriceBook.SellerKeeps); gross += g0; value += kept; priced++; worthN[r.Name] = g0; keptN[r.Name] = kept;
                    rowValue = Amounts.Short(kept);
                    // a thin price (one listing, a day old: ~) or the other servers' (≈) counts too, marked (0.10.33: every item has some price)
                    if (!q.Sure) { unsure++; if (GatheringCatalog.Find(r.Name) == null) dropsUnsure++; rowValue = (q.From == PriceBook.From.Region ? "≈" : "~") + rowValue; }
                }
                else { unpriced++; if (GatheringCatalog.Find(r.Name) == null) dropsUnpriced++; }
            }
            worth[r.Name] = rowValue;
            var g = GatheringCatalog.Find(r.Name);
            var grade = g?.Grade ?? _items.Get(r.Id)?.Grade ?? "";
            if (g != null) { gc += total; if (!bySkill.TryGetValue(g.Skill, out var list)) bySkill[g.Skill] = list = new(); list.Add((r.Name, total)); bySkillGrade[r.Name] = grade; }
            else
            {
                dc += total;
                // under the name, what kind of item it is, as the site shows it ("Drop" when the item list has no category)
                var cat = _items.Get(r.Id)?.Category is { Length: > 0 } c ? c : L.T("Drop");
                // under the name only what it is; where it came from and how it was read are on hover (0.7.6)
                var sub = r.Count == 0 ? L.F("{0} · bound", cat) : r.Bound > 0 ? L.F("{0} · {1} bound", cat, r.Bound) : cat;
                var tips = new List<string>();
                var odds = Odds(total, kills); var tone = "";
                if (tabled.Count > 0)
                {
                    // the kills of every enemy fought that can drop the item, pooled (LootBook.Pool): leather doesn't come
                    // from a rock, so rocks don't count; two enemies that both drop Fresh Raw Meat both do
                    var (eligible, from, listed) = book.Pool(ms.Select(m => (m.Name, m.Kills, m.Drops.ContainsKey(r.Id))), r.Name, r.Id);
                    if (from.Count > 0 && eligible > 0)
                    {
                        odds = Odds(total, eligible);
                        var names = string.Join(", ", from.Take(3)) + (from.Count > 3 ? L.T(" and others") : "");
                        tips.Add((eligible == 1 ? L.F("Drops from {0}. The odds count only their {1:N0} kill.", names, eligible) : L.F("Drops from {0}. The odds count only their {1:N0} kills.", names, eligible)) + (listed is double lc ? " " + L.F("The game lists it at {0}.", OneIn(lc)) : ""));
                    }
                    else if (tabled.Count == ms.Count && book.SourcesOf(r.Name).Count > 0)
                    {
                        // every enemy fought has a table, none lists it, and some other enemy's does: a misread, or a drop
                        // credited to the wrong fight. An item on no table at all is one the tables don't cover: no warning
                        odds = "";
                        tips.Add(L.T("None of the enemies you fought here lists this item. It may have been misread, or come from another fight. Press Report to keep it off the site."));
                    }
                }
                bool flagged = ReportedDrops.Has(r.Name);
                // copies the chat never confirmed (the loot list beside the character, or a guessed name): counted, and said on hover
                if (e.Unconfirmed(r.Id) is int unc && unc > 0) tips.Add(L.F("{0} of these came from the loot list beside your character or a partly hidden name, not a clear chat line.", unc));
                if (flagged) { sub = L.T("Reported · not sent to the site"); tone = "Warn"; }
                // no line under the name any more (the approved mock): bound copies and a report are said on hover
                if (r.Bound > 0) tips.Insert(0, r.Count == 0 ? L.T("Bound: can't be sold, so it has no value here.") : L.F("{0} of these are bound and have no value here.", r.Bound));
                if (flagged) tips.Insert(0, L.T("Reported: not sent to the site."));
                drops.Add(new DropRow(r.Name, total.ToString("N0"), odds, Whole(total / hours), Grade: grade, Icon: Slot(r.Id), Initial: InitialOf(r.Name), Price: PriceCell(r.Name).Text, PriceTone: PriceCell(r.Name).Tone, PriceTip: PriceCell(r.Name).Tip, Value: rowValue, Sub: sub, Tone: tone, Report: r.Name, Reported: flagged,
                    Tip: string.Join("\n\n", tips), Worth: worthN.GetValueOrDefault(r.Name), Mat: IsMaterial(cat)));
            }
        }
        // most valuable first (the approved mock), then the most picked up
        static int Qty(DropRow d) => int.TryParse(d.Drops, System.Globalization.NumberStyles.AllowThousands, null, out var n) ? n : 0;
        drops = drops.OrderByDescending(d => d.Worth).ThenByDescending(Qty).ToList();
        // Soul Crystals come from kills too: their own section at the bottom, never mixed into the item rows or the drop count
        var petRows = new List<DropRow>();
        foreach (var (name, n) in e.PetSnapshot().OrderByDescending(x => x.Value))
            petRows.Add(new DropRow(name, n.ToString("N0"), "", Whole(n / hours), Initial: InitialOf(name), Sub: "Soul Crystal"));
        var gathered = new List<DropRow>(); var skills = new List<SkillBox>();
        var stats = e.SkillSnapshot();
        var nodeStats = e.NodeSnapshot();
        foreach (var skill in GatherSkills.Order)
        {
            if (!bySkill.TryGetValue(skill, out var items) && !stats.ContainsKey(skill)) continue;
            var st = stats.GetValueOrDefault(skill) ?? new SessionEngine.SkillStats();
            int ok = st.Nodes - st.Failed;
            // the skill, its attempts and the hour's pace; failed and plentiful gathers on hover
            // the skill gets its own box (attempts, failed, plentiful, the pace); its items list under Gathered with the rest
            // the skill's worth after the Market's cut, like the rows under it
            long skillValue = (items ?? new()).Sum(x => keptN.GetValueOrDefault(x.name));
            var kinds = nodeStats.Where(kv => kv.Value.Family == skill && kv.Value.Attempts > 0).OrderByDescending(kv => kv.Value.Attempts)
                .Select(kv => new NodeKindLine(kv.Key, kv.Value.Attempts, kv.Value.Visits, kv.Value.Upgrades, kv.Value.Failed, kv.Value.Attempts / hours)).ToList();
            skills.Add(new SkillBox(GatherSkills.Label(skill), st.Nodes, st.Failed, ok > 0 ? st.Plentiful : 0, st.Nodes / hours, skillValue, st.Visits, st.Upgrades, skillValue / hours, kinds));
            foreach (var (name, total) in (items ?? new()).OrderByDescending(x => x.total))
            {
                bool rep = ReportedDrops.Has(name);
                var gtips = new List<string>();
                if (e.Unconfirmed(_items.IdOf(name)) is int gu && gu > 0) gtips.Add(L.F("{0} of these came from the loot list beside your character or a partly hidden name, not a clear chat line.", gu));
                gathered.Add(new DropRow(name, total.ToString("N0"), st.Nodes > 0 ? Pct(total / (double)st.Nodes) : "", Whole(total / hours), Grade: bySkillGrade.GetValueOrDefault(name, ""), Icon: Slot(_items.IdOf(name)), Initial: InitialOf(name), Price: PriceCell(name).Text, PriceTone: PriceCell(name).Tone, PriceTip: PriceCell(name).Tip, Value: worth.GetValueOrDefault(name, ""),
                    Sub: rep ? L.T("Reported · not sent to the site") : skill == GatherFamily.Find ? L.T("Rare find · from any node") : L.T("Gathering material"), Tone: rep ? "Warn" : "", Report: name, Reported: rep, Tip: string.Join("\n\n", gtips), Worth: worthN.GetValueOrDefault(name)));
            }
        }
        // Kinah by enemy, a best guess: most Kinah first. The zone goes under the name when the view spans more than one.
        var mobs = new List<DropRow>();
        bool zonesToo = ms.Select(m => m.Zone).Distinct().Count() > 1;
        foreach (var m in ms)
        {
            var key = m.Zone + "|" + m.Name;
            bool open = _openMobs.Contains(key), known = book.Knows(m.Name);
            var where = zonesToo && m.Zone is { Length: > 0 } mz ? mz + " · " : "";
            // every enemy opens: its loot table when one is known, and always what it dropped for you
            mobs.Add(new DropRow(m.Name, m.Kills.ToString("N0"), m.Kills > 0 ? Fk(m.Kinah / (double)m.Kills) : "", Fk(m.Kinah / hours), Initial: InitialOf(m.Name), Icon: IconCache.Get(MobImages.Url(m.Name)), Value: Amounts.Short(m.Kinah),
                Sub: where + (open ? L.T("hide drops") : L.T("show drops")), Key: key,
                Tip: open ? L.T("A best guess: the Kinah that landed just after the target bar named this enemy. Click to hide its drops.") : L.T("A best guess: the Kinah that landed just after the target bar named this enemy. Click to show its drops.")));
            if (!open) continue;
            // what you got against the listed chance, what hasn't dropped yet last; then drops the table doesn't list
            var table = known ? book.TableOf(m.Name).ToList() : new();
            bool OnTable(long id) => table.Any(en => (en.Id is long tid && tid == id) || string.Equals(_items.NameOf(id), en.Item, StringComparison.OrdinalIgnoreCase));
            var rows = table.Select(en =>
            {
                int got = m.Drops.Where(d => (en.Id is long id && id == d.Key) || string.Equals(_items.NameOf(d.Key), en.Item, StringComparison.OrdinalIgnoreCase)).Sum(d => d.Value);
                return (en, got);
            }).OrderByDescending(x => x.got > 0).ThenByDescending(x => x.en.Chance ?? 0).ToList();
            foreach (var (en, got) in rows)
            {
                long iid = en.Id ?? _items.IdOf(en.Item);
                mobs.Add(new DropRow(en.Item, got > 0 ? got.ToString("N0") : "", got > 0 ? Odds(got, m.Kills) : L.T("not yet"), "", Grade: _items.Get(iid)?.Grade ?? "", Icon: Slot(iid), Initial: InitialOf(en.Item),
                    Sub: en.Chance is double c && c > 0 ? L.F("listed {0}", OneIn(c)) : L.T("listed"), Child: true));
            }
            foreach (var (id, got) in m.Drops.Where(d => !OnTable(d.Key)).OrderByDescending(d => d.Value))
            {
                var name = _items.NameOf(id);
                mobs.Add(new DropRow(name, got.ToString("N0"), Odds(got, m.Kills), "", Grade: _items.Get(id)?.Grade ?? "", Icon: Slot(id), Initial: InitialOf(name),
                    Sub: known ? L.T("not on its listed table") : L.T("dropped for you"), Child: true));
            }
            if (m.Crystals > 0)
                mobs.Add(new DropRow("Soul Crystals", m.Crystals.ToString("N0"), Odds(m.Crystals, m.Kills), "", Initial: "S", Sub: L.T("from this enemy"), Child: true));
            if (!known && m.Drops.Count == 0 && m.Crystals == 0)
                mobs.Add(new DropRow(L.T("No item drops yet"), "", "", "", Sub: L.T("only Kinah so far · its loot table isn't in the list yet"), Child: true));
        }
        return new Tables(drops, gathered, dc, gc, value, priced, unpriced, mobs, gross, petRows, skills, dropsUnpriced, unsure, dropsUnsure);
    }

    /// <summary>Sections showing every row, by name ("Drops", "Gather", "Mob", "Pet"); the others show their top rows.</summary>
    readonly HashSet<string> _allRows = new();

    /// <summary>
    /// A section's rows as shown: the first <paramref name="top"/> rows that count (not group headers, not an open loot
    /// table's rows), with the headers and loot-table rows that belong to them, unless "show all" is on. The link under
    /// the section says how many more there are, or offers to show fewer.
    /// </summary>
    List<DropRow> TopRows(string section, List<DropRow> rows, int top, System.Windows.Controls.TextBlock link, System.Windows.Documents.Run text)
    {
        int counted = rows.Count(r => !r.Header && !r.Child);
        bool all = _allRows.Contains(section);
        link.Visibility = counted > top ? Visibility.Visible : Visibility.Collapsed;
        text.Text = all ? L.T("Show fewer") : L.F("Show all {0}", counted);
        if (all || counted <= top) return rows;
        var shown = new List<DropRow>(); int n = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            if (!r.Header && !r.Child) { if (n == top) break; n++; }
            shown.Add(r);
        }
        // a group header left with nothing under it is dropped
        while (shown.Count > 0 && shown[^1].Header) shown.RemoveAt(shown.Count - 1);
        return shown;
    }

    /// <summary>Enemy rows whose loot table is open, by "zone|name"; a click on the row opens or closes it.</summary>
    readonly HashSet<string> _openMobs = new();

    /// <summary>A listed chance as the Odds column reads: 0.2 → "1 in 5", or "20%" with the column switched to percentages.</summary>
    static string OneIn(double chance) => chance >= 1 ? L.T("every kill") : OddsAsPct ? Pct(chance) : L.F("1 in {0:N0}", Math.Max(1, Math.Round(1 / chance)));

    /// <summary>True when the Odds column reads as percentages; the header switches it (UserPrefs.OddsAsPercent).</summary>
    static bool OddsAsPct;

    void ShowOddsHeader()
    {
        PctHeader.Text = L.T("Odds");   // the numbers themselves show which way it reads
        PctHeader.ToolTip = OddsAsPct
            ? L.T("Drops per kill as a percentage, counting only kills of enemies that can drop the item. Click to show it as \"1 in x\".")
            : L.T("How many kills one drop takes, counting only kills of enemies that can drop the item. Click to show it as a percentage.");
    }

    // the drops' Market value and how many items carried a price, from the last FillNumbers, for the panel over the game
    long _lastValue; int _lastPriced;
    /// <summary>The Kinah by enemy adds up to, from the last Build, for its folded box.</summary>
    long _lastMobKinah;

    /// <summary>The count on screen is too young for an hour's rate to mean much (FillNumbers); BestRuns.MinMinutes is separate.</summary>
    bool _rateWarming;
    // Steven, 2026-11-15: "why is warming up taking so long it took 18 items": 2 minutes of farming came to 18 pickups at a
    // gathering node every 10 s. Now 30 s and 6 things counted, and never past 2 minutes once 3 are
    static readonly TimeSpan RateWarmup = TimeSpan.FromSeconds(30), RateWarmupMost = TimeSpan.FromMinutes(2);
    const int RateWarmupCounts = 6, RateWarmupFewest = 3;

    /// <summary>The hour's figure is still warming up: under 30 s of farming or 6 things counted, and under 2 minutes or 3.</summary>
    internal static bool RateWarm(TimeSpan farming, int counted) =>
        farming < RateWarmup || counted < RateWarmupFewest || (farming < RateWarmupMost && counted < RateWarmupCounts);
    /// <summary>The panel's rate while it warms up.</summary>
    static string WarmingUp => L.T("warming up");

    void FillNumbers(SessionEngine e, TimeSpan elapsed)
    {
        double h = Math.Max(elapsed.TotalHours, 1.0 / 3600);
        // the first moments' hour swings wildly (one pickup 20 s in reads as millions an hour): until 30 s and 6 counts (or 2
        // minutes and 3), the window dims its figure and the panel says it is warming up
        _rateWarming = RateWarm(elapsed, e.Events);
        var t = e.Totals(); long kinah = t.Kinah;   // farming Kinah only; bound Kinah is reward money
        // in the Abyss every Kinah drop is bound (Steven, 2026-11-13: "kinah and abyss points are not being properly tracked"):
        // its Kinah figures count the bound Kinah too; out of it bound Kinah stays reward money, left out
        bool inAbyss = ZoneLocator.IsAbyss(_demo ? _demoZone : e.Zone ?? _watcher.Chat?.ZoneView?.Zone);
        // no warming up in the Abyss, its Kinah and loot either (Steven, 2026-11-22: "stop the warm up in the abyss")
        if (inAbyss) _rateWarming = false;
        // (the engine counts a kill's bound Kina as Kinah in the Abyss's zones since 0.10.69: SessionEngine.IsAbyssKillKina)
        _boundInKinah = inAbyss && e.AbyssBoundKinah > 0;
        _killBoundInKinah = !_boundInKinah && e.KillBoundKinah > 0;
        var s = Build(e, h, t.Kills);
        _here = HereOf(e, inAbyss);
        string worth = s.Value > 0 ? $" · worth {Fk(s.Value)} ({Fk(s.Value / h)}/hr)" : "";
        // quest and payment rewards: bound Kinah, a payment line, or one line far above what the mobs pay. Never farming income.
        // said in ⋯ since 2026-10-28, not on the page: the player doesn't need it while counting goes right
        _leftOut = t.Rewards > 0 ? (t.Rewards == 1 ? L.F("{0} reward line", t.Rewards) : L.F("{0} reward lines", t.Rewards)) + (e.KinahSkipped > 0 ? L.F(" ({0} Kinah)", Fk(e.KinahSkipped)) : "") : "";
        string crystals = t.Pets > 0 ? $" · {t.Pets} soul crystal{(t.Pets == 1 ? "" : "s")}" : "";
        // the clock is farming time; a minute or more of readable time with no loot is idle, said in ⋯
        _idleNote = e.Idle >= TimeSpan.FromMinutes(1) ? L.F("{0} idle, not counted in any rate", TodayLoot.Dur(e.Idle.TotalSeconds)) : "";
        switch (_mode)
        {
            case Mode.Gather:
            {
                KinahHr.Text = Fk(t.Nodes / h);
                KinahKill.Text = Fk(s.GatherCount / h);
                KillsHr.Text = t.Nodes > 0 ? (s.GatherCount / (double)t.Nodes).ToString("0.00") : "";
                DropsHr.Text = Fk(t.Bonus / h);
                int ok = t.Nodes - t.Failed;
                string plent = ok > 0 ? $" · plentiful {Math.Round(100.0 * t.Plentiful / ok)}%" : "";
                string fails = t.Failed > 0 ? $" ({t.Failed} failed)" : "";
                _ = fails; _ = plent; _ = worth; _ = crystals;
                break;
            }
            case Mode.Mixed:
                // Kinah, the whole hour (Kinah plus the drops and the gathered items after the Market's cut), kills and attempts
                KinahHr.Text = Fk(kinah / h);
                KinahKill.Text = t.Kills > 0 ? Fk(kinah / (double)t.Kills) : "";
                KillsHr.Text = Fk(t.Kills / h);
                DropsHr.Text = Fk(t.Nodes / h);
                break;
            default:
                KinahHr.Text = Fk(kinah / h);
                KinahKill.Text = t.Kills > 0 ? Fk(kinah / (double)t.Kills) : "";
                KillsHr.Text = Fk(t.Kills / h);
                // drops a kill (the approved mock): 0.7, not 159 an hour
                DropsHr.Text = t.Kills <= 0 ? "" : s.DropCount / (double)t.Kills is var dk && dk >= 0.1 ? dk.ToString("0.0") : dk.ToString("0.00");
                _ = worth; _ = crystals;
                break;
        }
        // the hour's worth if the tradeable items are sold at the lowest Market price, after the Market's cut; open world adds the Kinah
        _lastValue = s.Value; _lastPriced = s.Priced;
        long worthHr = (long)((s.Value + (_mode == Mode.Gather ? 0 : kinah)) / h);
        ValueHr.Text = s.Priced > 0 || (_mode != Mode.Gather && kinah > 0) ? Fk(worthHr) : "";
        ValueTile.ToolTip = (s.Priced + s.Unsure + s.Unpriced == 0 ? L.T("No tradeable items yet.")
                : s.Priced == 0 ? L.T("No Market price yet for any of these items. Open the Market in the game once: the prices you see there value your drops, and the site's price board fills in the rest.")
                : L.F("{0} of {1} tradeable items priced, at the lowest Market price, {2}. Bound items can't be sold and aren't counted.", s.Priced, s.Priced + s.Unsure + s.Unpriced, L.T(PriceBook.Fee))
                  + (s.Unsure > 0 ? " " + (s.Unsure == 1 ? L.F("{0} of them has a thin price (~, or ≈ the other servers'), counted.", s.Unsure) : L.F("{0} of them have a thin price (~, or ≈ the other servers'), counted.", s.Unsure)) : "")
                  + (s.Unpriced > 0 ? " " + L.T("Open the Market and look at the others to price them too.") : ""))
            + (_mode == Mode.Gather ? "" : " " + L.T("Kinah per hour is included."));
        // the card's head: what and how long ("Open world · 42 min"), in the one way the page writes time (2026-10-28: it was
        // "farming 5:19", minutes and seconds, under a Today line whose "0:21" was hours and minutes); what it covers on hover
        var verb = _mode == Mode.Gather ? L.T("gathering · ") : "";
        // in the Abyss the zone beside it already says "Abyss": the head is its time alone
        TableTitle.Text = (ZoneLocator.KindOf(e.Zone) ?? (inAbyss ? null : L.T("Open world"))) is { } kindWord ? $"{kindWord} · {verb}{TodayLoot.Dur(elapsed.TotalSeconds)}" : $"{verb}{TodayLoot.Dur(elapsed.TotalSeconds)}";
        TableTitle.ToolTip = _tableWhat.Length > 0 ? L.F("Counting {0}.", L.T(_tableWhat)) : null;
        long totalNow = kinah + s.Value;
        // the live card's right side: the hour's worth, its line since the start, kills and Kinah a kill, best here, the health line
        // in the Abyss's zones the hour is in Abyss Points, Kinah and loot on a ticket under it (FillRate)
        FillRate(e, h, _mode == Mode.Gather ? 0 : kinah, s.Value, s.Priced, t.Kills, t.Nodes, t.Nodes > 0 ? s.GatherCount / (double)t.Nodes : 0, e.AbyssPoints, inAbyss);
        Summary.Visibility = Visibility.Collapsed;   // idle and skipped reward lines: in ⋯ (ShowMoreMenu)

        // LOOT's first side (Ui/MainWindow.Loot.cs): what this count picked up and its total, with how it adds up on hover.
        // It replaced the SESSION line (2026-10-28), which was this same count; only what happened: gathering doesn't say "0 kills"
        _hasSummary = e.Events > 0;
        _shareReady = true;   // the sheet says what each of its sides waits for (Share is in the Farming ⋯ menu)
        var sums = new List<string>();
        if (kinah > 0 || _mode != Mode.Gather) sums.Add(t.Kills == 1 ? L.F("Kinah picked up: {0:N0}, from {1:N0} kill. Quest rewards and bound Kinah are left out.", kinah, t.Kills) : L.F("Kinah picked up: {0:N0}, from {1:N0} kills. Quest rewards and bound Kinah are left out.", kinah, t.Kills));
        if (s.Priced > 0) { sums.Add(L.F("Loot at the lowest Market price: {0:N0}.", s.Gross)); if (!PriceBook.ShowGross) sums.Add(L.F("Market fee and tax, {0:P0}: −{1:N0}.", 1 - PriceBook.SellerKeeps, s.Gross - s.Value)); }
        if (s.Unsure > 0) sums.Add(s.Unsure == 1 ? L.F("{0} item has a thin price (~ or ≈), counted.", s.Unsure) : L.F("{0} items have a thin price (~ or ≈), counted.", s.Unsure));
        if (s.Unpriced > 0) sums.Add(s.Unpriced == 1 ? L.F("{0} item has no price yet and adds nothing.", s.Unpriced) : L.F("{0} items have no price yet and add nothing.", s.Unpriced));
        sums.Add(L.F("Total, {0}: {1:N0}.", L.T(PriceBook.Fee), totalNow));
        if (PlayersHereLine(_watcher.Chat?.ZoneView?.Zone ?? _demoZone ?? e.Zone) is { Length: > 0 } players) sums.Add(players);
        var byEnemy = e.MobSnapshot().Where(m => m.Kinah > 0).GroupBy(m => m.Name).Select(g => (Where: g.Key, Count: g.Sum(m => m.Kinah))).OrderByDescending(x => x.Count).ToList();
        _lootHere = new LootHere(s, kinah, t.Kills, elapsed, totalNow, string.Join("\n", sums), byEnemy, e.AbyssPoints);
        bool away = Away;
        if (!away)
        {
            FillChips(e, kinah, s, t.Kills, elapsed, totalNow, t.Nodes);   // the three chips under the hero (Ui/MainWindow.QuestFarm.cs)
            FillQuestRight(s, kinah, t.Kills, elapsed);   // Full view's second column (Ui/MainWindow.QuestFull.cs)
        }
        FillLoot();
        var top = s.Drops.Concat(s.Gathered).Where(r => !r.Header && r.Worth > 0).OrderByDescending(r => r.Worth).ToList();
        _topRows = top;

        // the player's best hour in this zone (the panel's "best"); this stay's own rate is the zone view's, whatever the window shows
        ShowBest(e);
        if (!away) FillWhere(_watcher.Chat?.ZoneView?.Zone ?? _demoZone ?? e.Zone);

        // the panel over the game shows these same figures: its rate is the window's big number (gathering leaves Kinah out
        // of it, as FillRate does), and loot an hour shows only when the rate has Kinah in it too. 2026-10-25: gathering
        // showed "779K / hr" and "779K loot / hr" side by side, the same figure twice
        long rateTotal = (_mode == Mode.Gather ? 0 : kinah) + s.Value;
        bool rateHasKinah = _mode != Mode.Gather && kinah > 0;
        _hudValues["time"] = Clock(elapsed);
        _hudValues["warm"] = _rateWarming ? "1" : "";
        _hudValues["rate"] = rateTotal <= 0 ? "" : _rateWarming ? WarmingUp : Fk(rateTotal / h);
        _hudValues["kinah"] = _rateWarming ? "" : Fk(kinah / h);
        _hudValues["loot"] = s.Priced > 0 && rateHasKinah && !_rateWarming ? Fk(s.Value / h) : "";
        _hudValues["total"] = Fk(totalNow);
        // in the Abyss the overlay follows the hero: Abyss Points an hour, the points so far, kills, deaths and Kinah (Ui/MainWindow.HudLooks.cs)
        HudAbyssValues(e, h, kinah, t.Kills, inAbyss && _mode != Mode.Gather);
        // the Share picture's This session: this count's zone, time and total (Ui/MainWindow.Share.cs)
        SetShareSession(e, elapsed, totalNow);
        ShowTable(e, elapsed, s);
    }

    /// <summary>True once the count on screen has something in it: LOOT's first side shows it from then on.</summary>
    bool _hasSummary;
    /// <summary>The Kinah figures on screen count bound Kinah too (the Abyss, where every Kinah drop is bound).</summary>
    bool _boundInKinah, _killBoundInKinah;

    /// <summary>
    /// What the Farming page stopped saying while all is well (2026-10-28), kept for the ⋯ menu: the reward lines left out
    /// of the count, the idle time, and the last line read ("Last: Spiritstone acquired").
    /// </summary>
    string _leftOut = "", _idleNote = "", _lastRead = "";

    /// <summary>Every priced drop and gathered item, most valuable first, from the last FillNumbers (Top drops shows three, the Discord card five).</summary>
    List<DropRow> _topRows = new();

    /// <summary>The run card's "Your best here" line and the panel's "best" figure.</summary>
    void ShowBest(SessionEngine shown)
    {
        var zoneView = _watcher.Chat?.ZoneView;
        var zone = zoneView?.Zone ?? shown.Zone;
        ShowFarmLine(zone);
        var best = _demo ? new BestRuns.Best(1_400_000, 48, "2026-10-19") : BestRuns.For(Server?.Label ?? "", zone);
        // this stay: the zone view when it is live, else what the window shows (a layout render)
        var stay = zoneView != null && !_demo ? zoneView : shown;
        double hrs = stay.ActiveHours;
        long rate = stay.Active.TotalMinutes >= 1 ? (long)(BestRuns.Value(stay) / hrs) : 0;
        bool counts = stay.Active.TotalMinutes >= BestRuns.MinMinutes;
        if (best == null)
        {
            BestLine.Visibility = Visibility.Collapsed;
            _hudValues["best"] = counts && rate > 0 ? "first" : "";
            JoinCompare();
            return;
        }
        BestLine.Visibility = Visibility.Visible;
        // one grey line under the hour (the approved mock): "Your best here 1.40M · players at your gear 1.46M"
        if (counts && rate > best.PerHr)
        {
            BestLine.Text = L.F("Best here yet · beats {0}", Fk(best.PerHr));
            BestLine.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Good");
            _hudValues["best"] = "new best";
        }
        else
        {
            BestLine.Text = L.F("Your best here {0}", Fk(best.PerHr));
            BestLine.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "Faint");
            _hudValues["best"] = Fk(best.PerHr);
        }
        JoinCompare();
        BestLine.ToolTip = L.F("Your best hour in {0} on {1}: {2:N0} Kinah plus loot after tax, over {3} minutes on {4}. A stay counts once it has {5} minutes here; loot is valued at today's prices.", zone, Server?.LabelShown ?? L.T("this server"), best.PerHr, best.Minutes, best.At, BestRuns.MinMinutes);
    }

    /// <summary>The comparison line: a dot between your best and the players' figure when both show, the first word capitalised.</summary>
    void JoinCompare()
    {
        bool best = BestLine.Visibility == Visibility.Visible, farm = FarmLine.Visibility == Visibility.Visible;
        CompareSep.Visibility = best && farm ? Visibility.Visible : Visibility.Collapsed;
        if (farm && FarmLine.Text.Length > 0) FarmLine.Text = (best ? char.ToLowerInvariant(FarmLine.Text[0]) : char.ToUpperInvariant(FarmLine.Text[0])) + FarmLine.Text[1..];
        CompareLine.Visibility = best || farm ? Visibility.Visible : Visibility.Collapsed;
    }

    /* ---------------- crafting ---------------- */

    string _part = "Farming";
    /// <summary>The page following what the player is doing (Session/PageFollow.cs).</summary>
    readonly PageFollow _follow = new();

    /// <summary>
    /// Shows one part of the window: Farming (the run bar, the stats, the loot tables), Crafting (the crafting ledger) or
    /// Expeditions and events (each trip, never on the Farming page). <paramref name="byHand"/>: the player clicked it, so
    /// the page stays until the activity moves on. Since 0.8.55 the page isn't remembered: the window opens on Farming.
    /// </summary>
    /// <summary>The working area's height on the window's screen (set at start and by FitMaxHeight): the window is never taller.</summary>
    double _screenMax = double.PositiveInfinity;
    /// <summary>
    /// The Farming page's height, taken when leaving it once it has been laid out, so the Quests page can keep it (0.10.28). In
    /// the window's design units since 1.0.18 (before Window size draws it bigger or smaller), so a zoom doesn't leave it stale.
    /// </summary>
    double _farmHeight;
    /// <summary>The Quests page's scroll area is capped at this before the Farming page has been measured (a demo render).</summary>
    const double QuestsScrollFallback = 720;

    void ShowPart(string part, bool byHand = true)
    {
        var was = _part;
        if (byHand) Motion.PickedByHand();   // the tab's light slides to a page the player picked, not to one the page follow picked
        // a Farming page that has been laid out (the demo's first switch happens before any layout, when the window is still small)
        if (_part == "Farming" && !_welcome && IsLoaded && LeftCol.ActualHeight > 0 && ActualHeight >= 500) _farmHeight = FitHost.ActualHeight;
        _part = part is "Crafting" or "Events" or "Timers" or "Parser" ? part : part == "Quests" && _prefs.Quests ? part : "Farming";
        bool craft = _part == "Crafting";
        // the page being left, as a picture for the cross-fade, before the new page's parts show (Ui/MainWindow.PageTurn.cs)
        var leaving = byHand && was != _part ? LeavingPage() : null;
        ApplyView();
        // another page starts at its top: the page area is one scroll shared by the pages, and the last page's scroll used to
        // carry over, the new page's top hidden above it under the header (1.0.18, Ui/MainWindow.Fit.cs)
        if (was != _part) LowerScroll.ScrollToTop();
        FarmTab.Style = (Style)FindResource(_part == "Farming" ? "NavOn" : "SegOff");
        CraftTab.Style = (Style)FindResource(craft ? "NavOn" : "SegOff");
        EventsTab.Style = (Style)FindResource(_part == "Events" ? "NavOn" : "SegOff");
        TimersTab.Style = (Style)FindResource(_part == "Timers" ? "NavOn" : "SegOff");
        ParserTab.Style = (Style)FindResource(_part == "Parser" ? "NavOn" : "SegOff");
        if (_part == "Parser") RedrawParserPage();
        if (_part == "Events") ShowInstances();
        FillTimersPage();
        if (_part == "Quests") RedrawQuestsPage();
        if (byHand) _follow.Picked();
        if (craft && !_demo) FillCraft(CraftShown);
        if (leaving is { } l) TurnPage(l);
    }

    /// <summary>
    /// The page follows what the player is doing (Options › General › Switch pages to what I'm doing, on by default), from
    /// the window's tick with the session's activity: never on the first-run screen, and only once a change has held.
    /// </summary>
    void FollowActivity(Session.ActivityKind kind, DateTime now)
    {
        // the Parser page stays while it shows: a boss fight is an expedition's, and the page would follow it away
        if (_follow.Step(kind, now, _prefs.FollowActivity && !_welcome) is { } page && page != _part && _part != "Parser") ShowPart(page, byHand: false);
    }

    /// <summary>For the options self-test: one tick of the page following an activity, and the page showing.</summary>
    internal void FollowForTest(Session.ActivityKind kind, DateTime now) => FollowActivity(kind, now);
    internal string PartForTest => _part;

    /// <summary>Compact or Full view, remembered; the window grows to the right, or to the left near the screen's edge.</summary>
    void SetView(bool full)
    {
        _prefs.FullView = full;
        if (!_demo) _prefs.Save();
        _fullAsked = full;   // a screen too narrow for it says so now, not only the first time
        ApplyView();
        _fullAsked = false;
    }
    bool _fullAsked;

    /// <summary>
    /// What shows where, for the part (Farming or Crafting), the view (Compact or Full) and the first-run screen.
    /// Compact (Steven, 0.7.6): one 662px column, the run card, a slim session total, then the tables at three rows each;
    /// no recent pickups. Full: double width, the run card, the summary with top drops and the pickups on the left, the
    /// tables at six rows each on the right. Crafting is its own table in one column, whatever the view.
    /// </summary>
    void ApplyView()
    {
        bool craft = _part == "Crafting" && !_welcome, events = _part == "Events" && !_welcome, quests = _part == "Quests" && !_welcome, timers = _part == "Timers" && !_welcome, parser = _part == "Parser" && !_welcome, farm = !craft && !events && !quests && !timers && !parser && !_welcome;
        // Full view scaled to the screen it is on, or Compact when even scaled it can't fit (Ui/MainWindow.Fit.cs)
        FitFull(farm && _prefs.FullView, _fullAsked);
        bool full = farm && FullShown;
        LeftCol.Visibility = craft || events || quests || timers || parser ? Visibility.Collapsed : Visibility.Visible;
        ParserPage.Visibility = parser ? Visibility.Visible : Visibility.Collapsed;   // Ui/MainWindow.Parser.cs
        TimersPage.Visibility = timers ? Visibility.Visible : Visibility.Collapsed;
        QuestsPage.Visibility = quests ? Visibility.Visible : Visibility.Collapsed;   // in the ledger column, as the Crafting and Events pages are
        SessionCard.Visibility = farm ? Visibility.Visible : Visibility.Collapsed;
        if (!farm) SummaryCard.Visibility = Visibility.Collapsed;   // LOOT shows itself on Farming (FillLoot)
        if (!farm) GoalsCard.Visibility = Visibility.Collapsed;     // GOALS too (FillGoals)
        // the tables only in Full view since 2026-10-28 (the calm Farming page, mock C): Compact is the live card and LOOT
        TablesCard.Visibility = Visibility.Collapsed;   // its rows still fill (ShowTable); the Quest right column shows the bag, Who pays and the odds (2026-11-07)
        QuestRight.Visibility = full ? Visibility.Visible : Visibility.Collapsed;
        PlaceWhatsNew();   // What's new on Farming only, in both views (0.9.12)
        CraftCard.Visibility = craft ? Visibility.Visible : Visibility.Collapsed;

        EventsCard.Visibility = events ? Visibility.Visible : Visibility.Collapsed;
        LowerScroll.Visibility = full || craft || events || quests || timers || parser ? Visibility.Visible : Visibility.Collapsed;
        // the Quests page never grows the window (Steven, 2026-11-08: "it shouldn't expand the thing to the size of my screen"):
        // the window keeps the Farming page's height and the page scrolls inside it; before Farming has been measured (a demo
        // render), the scroll area is capped instead
        ApplyMaxHeight();
        LowerScroll.MaxHeight = (quests || timers || parser) && _farmHeight <= 0 ? QuestsScrollFallback : double.PositiveInfinity;
        // rows: 2 (the one that fills, and scrolls) for the left column and the tables, both columns in Full (1.0.18: the left
        // column scrolls too, in a window shorter than it)
        LeftScroll.Visibility = LeftCol.Visibility;
        LeftScroll.Margin = full ? new Thickness(0, 0, -12, 0) : new Thickness(0, 0, -20, 0);   // the bar in the gap between the columns, or the right padding
        System.Windows.Controls.Grid.SetRow(LowerScroll, 2);
        System.Windows.Controls.Grid.SetColumn(LowerScroll, full ? 1 : 0);
        LowerScroll.Margin = full ? new Thickness(16, 0, -20, 0) : new Thickness(0, 0, -20, 0);
        // fixed column widths: an Auto column would take half the header's width from the span and leave a gap; one column
        // as wide as the player dragged it, two at their designed width (Ui/MainWindow.Fit.cs ApplyColumn)
        ApplyColumn();
        // the feed and the rate with LOOT and Where to farm now under them and the footer closing that card, in both views;
        // Full view adds the drops and the chips on the right
        // Full view: the bag heads the second column; Just dropped and Where to farm go to whichever column evens the two out (BalanceFull)
        if (full) { MoveTo(SummaryCard, QuestRight, 0); _fullSides = null; }
        else
        {
            MoveTo(SummaryCard, LeftCol, LeftCol.Children.IndexOf(BagStrip) + 1);
            MoveTo(FeedCard, LeftCol, LeftCol.Children.IndexOf(GoalsCard) + 1);
            MoveTo(WhereSection, LeftCol, LeftCol.Children.IndexOf(FeedCard) + 1);
        }
        if (!farm || full) BagStrip.Visibility = Visibility.Collapsed;
        MoveTo(StatusBar, full ? LeftCol : LedgerCol, -1);
        if (!farm) { HeroStats.Visibility = Visibility.Collapsed; ChipPanel.Visibility = Visibility.Collapsed; }
        System.Windows.Controls.Grid.SetRow(StatusBar, 3); System.Windows.Controls.Grid.SetColumnSpan(StatusBar, 2);
        // Session and Where to farm now open in Full view, folded in Compact, until the player opens or folds them
        _secUser.Remove("Session"); _secUser.Remove("Where");
        ApplyPlayerView(craft, farm, full);
        FillLive();
        Redraw();
        JoinCards();
    }

    /// <summary>Puts an element into another panel (at <paramref name="index"/>, or the end), leaving it where it is when it is there already.</summary>
    static void MoveTo(FrameworkElement el, System.Windows.Controls.Panel to, int index)
    {
        if (ReferenceEquals(el.Parent, to)) return;
        (el.Parent as System.Windows.Controls.Panel)?.Children.Remove(el);
        if (index < 0 || index > to.Children.Count) to.Children.Add(el); else to.Children.Insert(index, el);
    }

    /// <summary>Rows per table before "Show all": three in Compact, six in Full view.</summary>
    int TableRows => FullShown ? 6 : 3;

    /// <summary>A layout render's sample count and clock, so switching views in a render redraws the same sample.</summary>
    SessionEngine? _demoEngine; TimeSpan _demoElapsed;

    /// <summary>
    /// The Crafting part (direction C): the last five crafts beside the session's profit, then This session, per recipe the
    /// tries, how many worked, what every try cost at Market prices (materials from the recipe book; a failed try uses them
    /// too), what came out at the lowest Market price after the Market's cut, and the profit. A material with no price yet
    /// makes the cost "at least" the priced part and the profit "at most", said once in the section line; materials ticked
    /// "I have these" cost nothing. A missing figure is a blank cell.
    /// </summary>
    /// <summary>
    /// Bound copies picked up, from the session and the runs, into the bound stock the crafting costs go by (PriceBook.BoundHeld):
    /// a bound Lesser Manastone picked up makes the Manastone crafts it goes into cost nothing. Live only (never a render or the
    /// self-test, which must not write the player's list); a new one is noted once in reads.log.
    /// </summary>
    void NoteBoundPickups()
    {
        if (_demo || _watcher.Chat is not { } s) return;
        try
        {
            var names = new List<string>();
            void From(IEnumerable<KeyValuePair<long, int>> items, bool allBound)
            {
                foreach (var (id, n) in items)
                    if (n > 0 && _items.NameOf(id) is { Length: > 0 } nm && (allBound || nm.EndsWith("(Bound)", StringComparison.OrdinalIgnoreCase))) names.Add(nm);
            }
            From(s.Engine.ItemsBound.ToList(), true);
            From(s.Engine.Items.ToList(), false);
            // a run's pickups: its bound ones, and the chat's lines (where a dungeon's "Lesser Manastone (Bound)" lands)
            foreach (var r in s.Instances.Snapshot()) { From(r.BoundItems.ToList(), true); From(r.Items.ToList(), false); From(r.ChatItems.ToList(), false); }
            var added = PriceBook.NoteBoundHeld(names);
            if (added.Count > 0) CrashLog.Note($"crafting: bound {string.Join(", ", added.Take(8))} picked up: crafts made with them don't charge for them");
        }
        catch (InvalidOperationException) { /* a count changed while read: the next refresh takes it */ }
    }

    void FillCraft(SessionEngine? e)
    {
        var rows = new List<DropRow>();
        long spent = 0, worth = 0; int noBook = 0, noPrice = 0, tries = 0, ok = 0, recipes = 0, itemsMade = 0;
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _craftPerRecipe.Clear();
        NoteBoundPickups();
        foreach (var r in e?.CraftSnapshot() ?? new())
        {
            tries += r.Attempts; ok += r.Ok; itemsMade += r.MadeCount;
            long? cost = RecipeBook.CostOfTries(r.Name, r.Tries, out int unpricedMats, out int vendorMats, out int farmedMats, missing);
            // vendor materials with no NPC price are unpriced too: the cost is then the least a try costs
            int gaps = unpricedMats + vendorMats;
            // made with your bound stock: the bound materials cost nothing (CostOfTries); what came out is not bound and sells
            // as usual (2026-11-13, Steven's Orichalcum Guards from bound Refining Stones: "The guard shouldn't be bound")
            bool fromBound = RecipeBook.MadeFromBound(r.Name);
            long made = 0; bool madeKnown = r.MadeUnknown == 0;
            foreach (var (item, n) in r.Made)
            {
                if (PriceBook.Price(item) is long p) made += (long)Math.Round(p * n * PriceBook.SellerKeeps); else madeKnown = false;
            }
            if (cost != null) spent += cost.Value; else noBook++;
            if (madeKnown) worth += made; else noPrice++;
            long? profit = cost != null && madeKnown ? made - cost.Value : null;
            if (profit is long pr) _craftPerRecipe.Add((r.Name, pr, r.Ok));
            var spentCell = cost is not long cv ? "" : gaps == 0 ? Fk(cv) : cv == 0 && farmedMats == 0 ? "" : "≥ " + Fk(cv);
            var profitCell = profit is not long pv ? "" : gaps == 0 ? Signed(pv) : "≤ " + Signed(pv);
            var sellsCell = PriceCell(r.Name);
            var book = RecipeBook.ForOutput(r.Name);
            // what came out and what it sells for, so a loss reads against the whole yield (Steven, 2026-11-05: 40 ingots from
            // 4 crafts of the ×10 recipe, "shows as if only 4 were made with a loss of 151k")
            var tip = L.T("Click for the materials, what a craft costs and what it makes.")
                + (fromBound ? "\n" + L.F("Made with your bound {0}: it costs nothing here, since it can't be sold. What it makes isn't bound and is valued at the Market's price.", RecipeBook.BoundMain(r.Name)) : "")
                + "\n" + L.F("{0:N0} worked, {1:N0} failed.", r.Ok, r.Fail)
                + (r.MadeCount > 0 ? "\n" + (madeKnown && made > 0 ? L.F("{0:N0} made, selling for {1} at the lowest Market ask, {2}.", r.MadeCount, Fk(made), L.T(PriceBook.Cut)) : L.F("{0:N0} made.", r.MadeCount)) : "")
                + (book?.SuccessRate is double sr ? "\n" + L.F("Listed success {0:P0}.", sr) : "")
                + (r.Upgraded + r.NotUpgraded > 0 ? $"\n{Session.CraftLedger.ComboRollsLabel(r.Name)}: " + L.F("{0} of {1} won.", r.Upgraded, r.Upgraded + r.NotUpgraded) : "")
                + (r.MadeUnknown > 0 ? "\n" + (r.MadeUnknown == 1 ? L.F("{0} success whose yield the panel didn't show.", r.MadeUnknown) : L.F("{0} successes whose yield the panel didn't show.", r.MadeUnknown)) : "")
                + (r.Unseen > 0 ? "\n" + Session.CraftLedger.UnseenNote(r) + "." : "");
            rows.Add(new DropRow(r.Name, r.Attempts.ToString("N0"), r.Ok.ToString("N0"), spentCell,
                Initial: InitialOf(r.Name), Icon: Slot(_items.IdOf(r.Name)), Grade: _items.Get(_items.IdOf(r.Name))?.Grade ?? "", Key: "craft:" + r.Name, Tip: tip, Under: Session.CraftLedger.MadeLine(r),
                Price: madeKnown && made > 0 ? Fk(made) : "", PriceTone: sellsCell.Tone, PriceTip: sellsCell.Tip, Value: profitCell, Tone: profit is long t ? (t >= 0 ? "Good" : "Bad") : ""));
            recipes++;
            rows.AddRange(UpgradeRows(r, book));
        }
        SyncRows(CraftRows, rows);
        _crafted = e?.CraftSnapshot() ?? new();
        FillBestCrafts();
        // the feed: the last five crafts, worked or failed, with what each made or cost
        DrawFeed(CraftFeedHost, CraftEmpty, FeedFor(FeedTab.Crafting), FeedTab.Crafting, CraftValue, QCraftIcon);
        // the queue under way above it, as the HUD shows it, and its final figures for a moment after (MainWindow.HudCraft.cs)
        var queue = _demo ? "" : _watcher.Chat?.CraftQueue is { } q && (q.Open || q.EndedAt is DateTime end && (DateTime.UtcNow - end).TotalSeconds <= Session.CraftLedger.PanelSeconds) ? q.Text : "";
        if (CraftQueueNow.Text != queue) CraftQueueNow.Text = queue;
        CraftQueueNow.Visibility = queue.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FillHealth(CraftHealthText, CraftHealthMark, hideOk: true);
        // with nothing crafted yet, the feed's one sentence and Best crafts: no empty table, nothing to start over
        var some = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CraftHead.Visibility = CraftResetText.Visibility = some;
        long net = worth - spent;
        CraftProfit.Text = spent > 0 || worth > 0 ? Signed(net) : " ";
        _craftNet = spent > 0 || worth > 0 ? Signed(net) : "";
        // the colour is the Quest hero's (FillCraftQuest): mint for a profit, coral for a loss
        CraftProfitNote.Text = spent > 0 || worth > 0 ? (missing.Count + noBook > 0 ? L.T("profit this session, at most") : L.T("profit this session")) : L.T("profit shows with the first craft");
        CraftWhat.Inlines.Clear();
        void Fig(string text) { var run = new Run(text); run.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont"); run.SetResourceReference(TextElement.ForegroundProperty, "Ink"); CraftWhat.Inlines.Add(run); }
        if (tries > 0)
        {
            Fig(tries.ToString("N0")); CraftWhat.Inlines.Add(new Run(tries == 1 ? L.T(" craft · ") : L.T(" crafts · "))); Fig(ok.ToString("N0")); CraftWhat.Inlines.Add(new Run(L.T(" worked")));
            // what came out, when it isn't one item a craft (a ×10 craft is one craft, ten made)
            if (itemsMade > ok) { CraftWhat.Inlines.Add(new Run(" · ")); Fig(itemsMade.ToString("N0")); CraftWhat.Inlines.Add(new Run(L.T(" made"))); }
            if (spent > 0) { CraftWhat.Inlines.Add(new LineBreak()); Fig(Fk(spent)); CraftWhat.Inlines.Add(new Run(L.T(" spent"))); }
            if (worth > 0) { CraftWhat.Inlines.Add(new LineBreak()); Fig(Fk(worth)); CraftWhat.Inlines.Add(new Run(L.T(" sells for"))); }
        }
        CraftWhat.Visibility = Visibility.Collapsed;   // the chips say it (Quest)
        // This session's line: the recipes, the cut, and the gaps said once
        var gapNote = missing.Count > 0 ? (missing.Count == 1 ? L.F("{0} material has no price yet", missing.Count) : L.F("{0} materials have no price yet", missing.Count)) : "";
        var noBookNote = noBook > 0 ? (noBook == 1 ? L.F("{0} recipe not in the recipe book", noBook) : L.F("{0} recipes not in the recipe book", noBook)) : "";
        CraftSpentNote.Text = (recipes == 1 ? L.F("{0} recipe · {1}", recipes, L.T(PriceBook.Fee)) : L.F("{0} recipes · {1}", recipes, L.T(PriceBook.Fee)));
        CraftSpent.Text = "";   // the hero says the profit (Quest)
        CraftSpent.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, net >= 0 ? "Gold" : "Faint");
        CraftMadeNote.Text = string.Join(" · ", new[] { gapNote, noBookNote, noPrice > 0 ? L.F("{0} with no Market price for what came out", noPrice) : "" }.Where(x => x.Length > 0));
        CraftMadeNote.Visibility = CraftMadeNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CraftNote.Text = Server?.Name is { } sn ? L.F("Lowest Market price on {0}", sn) : L.T("Lowest Market price on your server");
        FillCraftQuest(tries, ok, itemsMade, spent, worth, net, rows.Count > 0, missing.Count + noBook > 0, rows);   // Ui/MainWindow.QuestCraft.cs
        ApplySections();
    }

    /// <summary>
    /// A recipe's upgrades, as rows under it (Steven, 2026-10-26): each item a won upgrade roll made instead of the base
    /// ("Splendent Orichalcum Longsword" under Orichalcum Longsword), with how many, its icon, what they sell for and what
    /// they added over the base items they replaced. An upgrade has no tries of its own: those cells show "—". The recipe's
    /// row keeps every try, its cost, everything that came out and the profit; these rows only show where the value came from.
    /// </summary>
    List<DropRow> UpgradeRows(Session.CraftLedger.Recipe r, RecipeBook.Recipe? book)
    {
        var rows = new List<DropRow>();
        // what one craft of the recipe made as this session crafted it (Orichalcum Ingot: ×1 at Lv. 1, ×10 at Lv. 25), not the
        // book's first variant
        int tried = r.Tries.Where(kv => kv.Key > 0).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        int baseYield = Math.Max(1, tried > 0 ? tried : book?.OutputQty ?? 1);
        foreach (var (item, n) in r.Made.Where(m => m.Value > 0 && !string.Equals(m.Key, r.Name, StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(m => m.Value).ThenBy(m => m.Key, StringComparer.Ordinal))
        {
            var great = book?.GreatOutcomes.FirstOrDefault(g => string.Equals(g.Item, item, StringComparison.OrdinalIgnoreCase));
            int rolls = great is { Qty: > 0 } ? Math.Max(1, n / great.Qty) : n;
            long? sells = PriceBook.Price(item) is long up ? (long)Math.Round(up * n * PriceBook.SellerKeeps) : null;
            // what the same crafts would have sold for as the base item, after the Market's cut
            long? extra = sells is long sv && PriceBook.Price(r.Name) is long bp ? sv - (long)Math.Round(bp * (double)rolls * baseYield * PriceBook.SellerKeeps) : null;
            var cell = PriceCell(item);
            var tip = (rolls == 1 ? L.F("An upgrade of {0}: {1:N0} made by {2:N0} won upgrade roll, counted in the recipe's row above.", r.Name, n, rolls) : L.F("An upgrade of {0}: {1:N0} made by {2:N0} won upgrade rolls, counted in the recipe's row above.", r.Name, n, rolls))
                + (sells is long s1 ? "\n" + L.F("Sells for {0} {1}.", Fk(s1), L.T(PriceBook.Cut)) : "\n" + L.T("No Market price for it yet."))
                + (extra is long e1 ? "\n" + L.F("{0} against {1:N0} {2} at its price.", Signed(e1), rolls * baseYield, r.Name) : "");
            rows.Add(new DropRow(item, "—", "—", "", Child: true, Sub: "  ×" + n.ToString("N0"),
                Initial: InitialOf(item), Icon: Slot(_items.IdOf(item)), Grade: _items.Get(_items.IdOf(item))?.Grade ?? "", Key: "craft:" + r.Name, Tip: tip,
                Price: sells is long s2 && s2 > 0 ? Fk(s2) : "", PriceTone: cell.Tone, PriceTip: cell.Tip,
                Value: extra is long e2 ? Signed(e2) : "", Tone: extra is long e3 ? (e3 >= 0 ? "Good" : "Bad") : ""));
        }
        return rows;
    }

    static string Signed(double v) => (v >= 0 ? "+" : "−") + Fk(Math.Abs(v));

    void ShowTable(SessionEngine? e, TimeSpan? elapsed = null, Tables? pre = null)
    {
        // out of sight: the tables, chips and run cards wait until the window shows (OnShownAgain); the gathering limit's
        // warning is still said when it comes
        if (Away) { ShowGatherLimit(); return; }
        var drops = new List<DropRow>(); var gathered = new List<DropRow>(); var mobs = new List<DropRow>(); var pets = new List<DropRow>(); var skills = new List<SkillBox>();
        int kills = 0, nodes = 0;
        if (e != null)
        {
            double h = Math.Max((elapsed ?? e.Active).TotalHours, 1.0 / 3600);
            var t = e.Totals(); kills = t.Kills; nodes = t.Nodes;
            var s = pre ?? Build(e, h, kills);
            drops = s.Drops; gathered = s.Gathered; mobs = s.Mobs; pets = s.Pets ?? new(); skills = s.Skills ?? new();
        }
        else _lastMobKinah = 0;
        // this zone's view: an empty section says what came in other zones, so nothing looks lost after a zone change
        // (Steven, 2026-10-21: the Soul Crystals from Eternal Isle "not showing" in Crimson Isle)
        // (not while a clear can still be undone: the counts it hides aren't "other zones")
        var allE = !_prefs.AllZones && e != null && _clearedView == null && _watcher.Chat != null && _watcher.AllView is { } ce && !ReferenceEquals(ce, e) ? ce : null;
        var allRows = allE?.ItemRows() ?? new();
        int allPets = allE?.PetSnapshot().Values.Sum() ?? 0, allMobs = allE?.MobSnapshot().Count ?? 0;
        int allGather = allRows.Where(r => GatheringCatalog.Find(r.Name) != null).Sum(r => r.Count + r.Bound);
        int allDrops = allRows.Where(r => GatheringCatalog.Find(r.Name) == null).Sum(r => r.Count + r.Bound);
        // a section with nothing in it is hidden
        DropsSection.Visibility = drops.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // what came in other zones, for the sections empty here: one line instead of a header each (Steven, 0.7.6)
        var elsewhere = new List<string>();
        if (drops.Count == 0 && allDrops > 0) elsewhere.Add(allDrops == 1 ? L.F("{0:N0} drop", allDrops) : L.F("{0:N0} drops", allDrops));
        if (gathered.Count == 0 && allGather > 0) elsewhere.Add(L.F("{0:N0} gathered", allGather));
        if (mobs.Count == 0 && allMobs > 0) elsewhere.Add(allMobs == 1 ? L.F("{0:N0} enemy", allMobs) : L.F("{0:N0} enemies", allMobs));
        if (pets.Count == 0 && allPets > 0) elsewhere.Add(allPets == 1 ? L.F("{0:N0} Soul Crystal", allPets) : L.F("{0:N0} Soul Crystals", allPets));
        bool nothingHere = drops.Count + gathered.Count + mobs.Count + pets.Count == 0;
        OtherZones.Text = elsewhere.Count == 0 ? "" : nothingHere ? L.F("Nothing here yet · {0} in other zones", string.Join(", ", elsewhere)) : L.F("Other zones · {0}", string.Join(", ", elsewhere));
        OtherZones.Visibility = elsewhere.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool none = nothingHere && elsewhere.Count == 0;
        TablesEmpty.Visibility = none && !(_watcher.Chat?.Instances.Snapshot().Count > 0) ? Visibility.Visible : Visibility.Collapsed;

        // Drops from kills: one aligned table, the crafting materials under their own sub-line; the top rows of each (three in
        // Compact, six in Full) until "Show all". The section line says how many kinds, and how many have no price, once
        var plain = drops.Where(r => !r.Mat).ToList(); var mats = drops.Where(r => r.Mat).ToList();
        bool allDropsShown = _allRows.Contains("Drops");
        SyncRows(Rows, allDropsShown ? plain : plain.Take(TableRows).ToList());
        SyncRows(MatRows, allDropsShown ? mats : mats.Take(TableRows).ToList());
        MatHead.Visibility = mats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MatTitle.Text = L.F("CRAFTING MATERIALS · {0}", mats.Count);
        DropsMore.Visibility = plain.Count > TableRows || mats.Count > TableRows ? Visibility.Visible : Visibility.Collapsed;
        DropsMoreRun.Text = allDropsShown ? L.T("Show fewer") : L.F("Show all {0}", drops.Count);
        int noPriceRows = pre?.DropsUnpriced ?? drops.Count(r => r.Value.Length == 0 && r.Worth == 0);
        int unsureRows = pre?.DropsUnsure ?? drops.Count(r => r.Value.StartsWith('~') || r.Value.StartsWith('≈'));
        DropsNote.Text = drops.Count == 0 ? "" : (drops.Count == 1 ? L.F("{0} kind", drops.Count) : L.F("{0} kinds", drops.Count)) + (unsureRows > 0 ? " · " + (unsureRows == 1 ? L.F("{0} has a thin price (~)", unsureRows) : L.F("{0} have a thin price (~)", unsureRows)) : "") + (noPriceRows > 0 ? " · " + (noPriceRows == 1 ? L.F("{0} has no price yet", noPriceRows) : L.F("{0} have no price yet", noPriceRows)) : "");
        TableEmpty.Visibility = drops.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TableEmpty.Text = e == null ? L.T("Drops show here as they're read, with the odds and how many come an hour.") : L.T("No drops yet.");

        // Also this session: a chip each for Gathered, the gathering skills, Soul Crystals and Kinah by enemy (Ui/MainWindow.Live.cs)
        var target = _watcher.Chat?.TargetNote ?? "";
        FillExtras(gathered, skills, pets, mobs, e?.Totals().Kinah ?? 0);
        ShowGatherLimit();
        ApplySections();
        ShowInstances();

        var notes = new List<string>();
        if (drops.Count > 0 && kills == 0) notes.Add(L.T("Odds appear once kills are counted. Kills come from Kinah or Soul Point pickups, one per mob."));
        if (_extraOpen == "Gather" && gathered.Count > 0 && nodes == 0) notes.Add(L.T("Per-try rates appear once a gather is counted: every ore, log, Odyle, herb or food line counts as one attempt, failed ones too."));
        bool noPrice = drops.Any(r => !r.Header && r.Value.Length == 0);
        if (_extraOpen == "Mob" && mobs.Count > 0 && target.Length > 0) notes.Add(L.F("Target bar: {0}.", target));
        if (_watcher.Chat?.Target is { Unlisted: { Length: > 0 } un } tg && (DateTime.UtcNow - tg.UnlistedAt).TotalSeconds < 30 && mobs.Count == 0) notes.Add(L.F("The target bar shows \"{0}\", which isn't on the enemy list yet, so it isn't counted.", un));
        if (noPrice && !PriceBook.Any) notes.Add(L.T("No Market prices for this server yet. Open the Market in the game once with the tracker running, and the site's price board fills in the rest."));
        TableNote.Text = string.Join(" ", notes);
        TableNote.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Rows per section at the last redraw, so a section that just got its first row can open itself.</summary>
    readonly Dictionary<string, int> _rowsBefore = new();

    /// <summary>True when a section went from no rows to some since the last redraw.</summary>
    bool Opened(string section, int rows)
    {
        int before = _rowsBefore.GetValueOrDefault(section);
        _rowsBefore[section] = rows;
        return before == 0 && rows > 0;
    }

    /// <summary>The icon slot for an item: cached or fetched by the cache, a lettered tile until then.</summary>
    IconSlot Slot(long id) => IconCache.Get(_items.IconUrl(id));
    static string InitialOf(string name) { foreach (var c in name) if (char.IsLetter(c)) return char.ToUpperInvariant(c).ToString(); return "·"; }

    /// <summary>A drop's odds as the site's item page says them: "1 in 6 kills" (here "1 in 6", or "17%" with the column switched), or "2.3 a kill" for more than one per kill.</summary>
    static string Odds(long drops, int kills) => drops <= 0 || kills <= 0 ? "" : drops >= kills ? L.F("{0:0.0} a kill", drops / (double)kills) : OddsAsPct ? Pct(drops / (double)kills) : L.F("1 in {0:0}", Math.Round(kills / (double)drops));

    /// <summary>True when Events shows every run kept on this PC, not only this session's.</summary>
    bool _eventsAll;
    bool _hudFailed;
    InstanceLog? _demoInst;
    internal static int GradeRank(string g) => g switch { "Epic" => 4, "Unique" => 3, "Legend" => 2, "Rare" => 1, _ => 0 };

    static string Ago(DateTime utc)
    {
        var d = DateTime.UtcNow - utc;
        return d.TotalMinutes < 1 ? L.T("just now") : d.TotalHours < 1 ? L.F("{0} min ago", (int)d.TotalMinutes) : d.TotalDays < 1 ? L.F("{0} h ago", (int)d.TotalHours) : L.F("{0} d ago", (int)d.TotalDays);
    }

    /// <summary>"42:17" under an hour, "1:42:17" past it, as the site's timer shows it.</summary>
    static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    static string Pct(double p) => p >= 1 ? p.ToString("0.0") + "×" : p >= .1 ? (p * 100).ToString("0") + "%" : p >= .01 ? (p * 100).ToString("0.0") + "%" : (p * 100).ToString("0.00") + "%";
    static string Rate(double v) => v >= 100 ? v.ToString("0") : v >= 10 ? v.ToString("0.0") : v.ToString("0.00");
    /// <summary>A figure in the window's one format (<see cref="Amounts.Short"/>): "474", "9,500", "123.5K", "4.26M"; exactly nothing is "0" (the HUD said "0.00 Kinah / hr", the Events feed "paid 0.00").</summary>
    static string Fk(double v) => Amounts.Short(v);

    /// <summary>A new frame for the Options window's preview; null clears it (the chat area changed).</summary>
    void SetPreview(System.Drawing.Bitmap? bmp)
    {
        if (bmp == null) { PreviewSource = null; _options?.RefreshPreview(); return; }
        using (bmp) PreviewSource = Native.ToSource(bmp);
        _options?.RefreshPreview();
    }

    /// <summary>The status row's link to Options › Game reading, shown while a reading problem stands.</summary>
    void ShowFix(bool on) => FixText.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    void CloseHud() { _hud?.Close(); _hud = null; }

    /// <summary>The draggable panel over the game, where it was last left; created once and kept until its switch goes off.</summary>
    void EnsureHud()
    {
        if (_hud != null || !HudWanted) return;
        // what Options is trying, while it is open (Ui/MainWindow.Shell.cs PreviewHudLook), else the saved choices
        _hud = new HudWindow(HudFields.Parse(_hudPreview?.HudFields ?? _prefs.HudFields), HudLook) { Owner = this };   // the look waits for Save
        _hud.SetOpacity(_hudPreview?.HudOpacity ?? _prefs.HudOpacity);
        _hud.SetScale(_hudPreview?.HudScale ?? _hudPrefs.Scale);
        // where the player left it, kept on a screen that is still there; else the top centre of the game's monitor
        if (!_hudSpotPreview && SavedHudSpot() is { } spot) { _hud.Left = spot.X; _hud.Top = spot.Y; } else PlaceHudDefault();
        _hud.FightWidthSet += w => { _parserPrefs.Width = w - MeterExtraWidth; _parserPrefs.WidthPicked = true; _parserPrefs.Save(); };
        _hud.ShareAsked += () => ShareMeter(_meterOnOverlay, fromOverlay: true);   // Share under the Kinah overlay's meter (Ui/HudWindow.Share.cs)
        _hud.FightClicked += ToggleMeterExpanded;   // the meter's edge dragged (Ui/HudWindow.Width.cs)
        _hud.Dragged += () => { if (_hud != null) RememberHudSpot(_hud.Left, _hud.AnchorTop); };   // the Kinah line's spot, the timer line and the Parser's section left out   // the Ticker's spot is its own (never in a render)
        // it follows the game from the start: created while the game is behind another window, it waits out of sight
        UpdateHud();
        if (_hudValues.GetValueOrDefault("show", "") != "hidden") _hud.Show();
    }

    /// <summary>When the window grows past the bottom of the screen it's on, it moves up instead (main screen only; elsewhere it's left where the player put it).</summary>
    void KeepOnScreen()
    {
        var wa = ScreenArea.Work;
        if (WindowState != WindowState.Normal || double.IsNaN(Top) || Left < wa.Left || Left >= wa.Right) return;
        if (Top + ActualHeight > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - ActualHeight);
        // Full view doubles the width: near the right edge the window moves left to stay on the screen
        if (Left + ActualWidth > wa.Right) Left = Math.Max(wa.Left, wa.Right - ActualWidth);
    }
    /// <summary>
    /// A message to read. A "done" in the good tone (copied, set, saved, put back) shows in the toast over the page
    /// (Ui/MainWindow.Toast.cs, 0.9.10), where it is seen; the rest (working, warnings, problems) on the status line, where
    /// it stays about 6 s (a warning or problem 30 s) before the live status takes the line back, the whole text on hover.
    /// </summary>
    void Say(string text, string tone)
    {
        if (tone == "Good") { ShowToast(text); return; }
        SayOnLine(text, tone);
    }
    /// <summary>On the status line whatever the tone: a stopped run's result, and a saved report whose folder is on the line's hover.</summary>
    void SayOnLine(string text, string tone)
    {
        // a warning or a problem holds the live status off the line for 30 s (the player may be in the game and tab back later);
        // anything said on purpose still replaces it at once (a click's answer must show), and gentler lines hold 6 s
        bool strong = tone is "Warn" or "Bad";
        var now = DateTime.UtcNow;
        Tell(text, tone); Status.ToolTip = text;
        var until = now.AddSeconds(strong ? SayHoldStrongSeconds : SayHoldSeconds);
        if (strong || until > _statusHoldUntil) _statusHoldUntil = until;
    }
    const double SayHoldSeconds = 6, SayHoldStrongSeconds = 30;
    /// <summary>The live status line, rewritten each tick: in the look's own colour, so a change of look repaints it.</summary>
    void Tell(string text, string tone) { Status.Text = text; Status.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, tone); Status.ToolTip = null; }
    void Restore() { Show(); WindowState = WindowState.Normal; Activate(); }
    public static void Open(string url) { if (OpenForTest != null) { OpenForTest(url); return; } try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { } }
    /// <summary>Set by the options self-test: takes the address instead of starting a browser.</summary>
    internal static Action<string>? OpenForTest;

    /// <summary>The privacy statement in the code signing policy, in this repository.</summary>
    public const string PrivacyUrl = "https://github.com/StevenMacchia/kinah-ledger/blob/main/CODE_SIGNING_POLICY.md#privacy";

    public void WhatsSent(Window? owner = null) => MessageBox.Show(owner ?? this,
        L.T("These totals go to the public tables:") + "\n\n" +
        L.T("•  your server (region and world, as chosen above), what you're farming and where, gear score bracket\n•  run length in minutes and kill count\n•  Kinah picked up, tradeable and bound\n•  drop counts per item, Soul Crystal counts per zone, minutes per zone\n•  app version and a random install ID used only to stop spam") + "\n\n" +
        L.T("Never your account, level, chat text or screenshots.") + "\n" +
        L.T("If you paste the profile link code into your profile on the site, the runs from this PC show up there too; nobody else can see them unless you make the profile public.") + "\n" +
        L.T("With each run, which of your characters played it: its number here and the name it has in the window, so your profile can show each character apart. Only your own signed-in profile shows the names, never a public profile or a leaderboard.") + "\n\n" +
        L.T("The totals go to kinahledger.com (https://kinahledger.com/v1/runs) in small batches: every 15 minutes while the game is being read, once more when you close the tracker, and when you press Stop on a farming run. A 15-minute batch the site can't take is kept on this PC (up to a day's worth) and sent with the next one; the window says when sharing last worked. A stopped run the site can't take stays in your history here and isn't sent later. The Share switch (Options › Sharing) turns all of this off, and anything still waiting is let go.") + "\n\n" +
        L.T("Market prices: while the Market is open, the listings on your screen (item, quantity and unit price, never seller names) go to kinahledger.com (https://kinahledger.com/v1/prices) for your server's price board.") + " " + L.T("World Market listings go there as your region's World Market prices, never as your server's.") + "\n\n" +
        L.T("Item icons: each is fetched once from NCSOFT's own image server by file name, the way a browser does on their site, and kept in a small cache on this PC. Nothing about you goes with it. ui.icons in settings.json turns this off.") + "\n\n" +
        L.T("Updates: at start and every 10 minutes the tracker asks GitHub which release is newest; only the app version goes with that request. A newer version is downloaded from that release and checked against the checksum in its notes before it's installed. update.check in settings.json turns the check off.") + "\n\n" +
        L.T("Open check: while the tracker is open and sharing is on, every 5 minutes it tells kinahledger.com (https://kinahledger.com/v1/beat) that it's open, with the app version, the install ID, whether the game is open, and which of your characters is counted (its number here, never its name). It goes while the game is closed too, so the site knows how many trackers are open; the Share switch turns it off.") + "\n\n" +
        L.T("Reading checks: with each shared run, counts of how reading went (reads that didn't line up, names guessed or not found, pickups only the loot list saw, crafting panel counts), the item names the tracker couldn't read exactly (names only, never chat), and where the chat sits as fractions of the game window with the window's size go to kinahledger.com (https://kinahledger.com/v1/accuracy) with the app version and the install ID. At start and every six hours the tracker also reads small reading settings and the staged rollout of new versions from kinahledger.com/v1/config; only the app version goes with that request.") + "\n\n" +
        L.T("DPS meter checks: with the reading checks, whether the DPS meter ran or what kept it off, whether your own hits were recognized and how quickly, how many fights showed your damage, whether the game was in exclusive fullscreen, and how often the screen was read. Counts only, never names, IDs or chat.") + "\n\n" +
        L.T("Help improve counting (on unless you turn it off in Options › Sharing, and only while sharing is on): when two of the tracker's own checks agree on a pickup (a chat line and the loot list, a Kina line and the Kinah counter, a gather and the gathering bar, an event card's icon and its grade), what it read and what it settled on go to kinahledger.com (https://kinahledger.com/v1/labels) with the app version, the install ID, the window size and the text height, plus small pictures of that item's name words, icon or reward slot (at most 60 an hour, https://kinahledger.com/v1/label-crops). Never the chat box, never a chat line that isn't your own pickup, never anyone's name, never a whole screenshot. The pictures are deleted after 90 days. Turned off, nothing is written or sent for it and what was waiting on this PC is deleted.") + "\n\n" +
        L.T("Report pictures stay on this PC unless you turn on Send report pictures."),
        L.T("What's shared"), MessageBoxButton.OK, MessageBoxImage.Information);

    /* ---------------- server (everything shared is per server) ---------------- */

    public string RegionKey => Servers.Region(_prefs.Region)?.Key ?? Servers.Region(_settings.Region)?.Key ?? Servers.Regions[0].Key;
    public GameServer? Server => Servers.Find(RegionKey, _prefs.Server);
    bool HasServer => Server != null;


    /// <summary>A chosen server goes to the readers at once and into the prefs; Start waits until there is one.</summary>
    void ApplyServer(string regionKey, string label)
    {
        _prefs.Region = regionKey; _prefs.Server = label;
        var s = Server;
        _watcher.Market.Region = RegionKey; _watcher.Market.Server = s?.Label ?? "";
        _watcher.RegionKey = RegionKey; _watcher.Server = s?.Label ?? "";
        if (_watcher.Chat is { } ch) { ch.RegionKey = RegionKey; ch.Server = s?.Label ?? ""; }
        if (!_demo) _prefs.Save();
        ServerRowState();
    }

    /// <summary>The server under the name in the header; until one is chosen it says so in orange and Start stays off (a run or a price with no server would skew the site).</summary>
    void ServerRowState()
    {
        bool ok = HasServer;
        // on the Welcome card Options is out of reach, so the way to a server is the card's own chips
        // the character counted for, then the server (Ui/MainWindow.Characters.cs)
        FillServerChip(Server is { } s ? $"{s.LabelShown} · {s.Region.Shown}" : _welcome ? L.T("No server chosen · pick yours below") : L.T("No server chosen · pick one in Options"));
        ServerChip.Foreground = B(ok ? "Muted" : "Warn");
        if (!Farming) StartBtn.IsEnabled = ok;
    }

    /* ---------------- market prices (always on while the window is open; not part of a run) ---------------- */

    void MarketSwitch(bool on)
    {
        _settings.Upload.Enabled = on;
        // the Market is still read with sharing off: the player's own asks price their drops on this PC (2026-10-23);
        // only sending follows the switch (MarketCapture.Sharing)
        _watcher.Market.Enabled = _settings.Market.Enabled;
    }

    /// <summary>Drag a box around the Market's rows by hand. The Options window hides itself around this.</summary>
    public void PickMarket()
    {
        bool was = IsVisible;
        Hide();
        try
        {
            var r = RegionPickerWindow.Pick(L.T("Drag a box around the Market's listings: the rows with item, quantity and unit price."));
            if (r != null) { _marketRegion = r; _prefs.ManualMarket = true; RegionStore.Save(r.Value, RegionStore.MarketFile); _watcher.Market.UseRegion(r); }
        }
        finally { if (was) { Show(); Activate(); } }
        if (_prefs.ManualMarket && _marketRegion != null) Report(L.T("Market area chosen by hand and in use now. Each row is read as one line and split by its numbers."), "Good");
    }

    /// <summary>
    /// Share Market prices: reads what the Market shows right now and sends it at once. The site lists a player's prices as
    /// the server's current ones, ahead of scraped data, for two hours or until someone shares newer ones.
    /// </summary>
    public async void ShareMarketNow()
    {
        if (!_prefs.Share) { Say(L.T("Sharing is off. Turn on Share runs and Market prices first."), "Warn"); return; }
        if (!HasServer) { Say(L.T("Choose your server first, so the prices land on the right board."), "Warn"); return; }
        var game = GameWindow.Find(_settings.ProcessHints);
        if (game == null) { Say(L.T("The game isn't open. Open the Market in the game, then press Share."), "Warn"); return; }
        Say(L.T("Reading the Market on your screen…"), "Faint");
        bool hidden = false;
        try
        {
            // this window may sit over the Market: step aside for the read, like choosing an area does
            if (GameWindow.Covered(game.Value, _settings.ProcessHints) == "Kinah Ledger's own window") { Hide(); hidden = true; await Task.Delay(250); }
            var (asks, items, sent, note) = await _watcher.Market.ShareNowAsync(game.Value, _settings.Ocr.Scale);
            if (hidden) { Show(); Activate(); hidden = false; }
            if (asks == 0) Say(note, "Warn");
            else if (!sent) Say(items == 1 ? L.F("Read {0} prices for {1} item, but {2}. They go out with the next batch.", asks, items, note) : L.F("Read {0} prices for {1} items, but {2}. They go out with the next batch.", asks, items, note), "Warn");
            // a note on a sent share: it was the World Market, filed as the region's World Market and not as this server's prices
            else if (note.Length > 0) Say((items == 1 ? L.F("Shared {0} World Market prices for {1} item.", asks, items) : L.F("Shared {0} World Market prices for {1} items.", asks, items)) + " " + note, "Good");
            else Say(items == 1 ? L.F("Shared {0} prices for {1} item. They're {2}'s current prices on the site now.", asks, items, Server?.LabelShown) : L.F("Shared {0} prices for {1} items. They're {2}'s current prices on the site now.", asks, items, Server?.LabelShown), "Good");
        }
        catch (Exception ex) { CrashLog.Write("share market", ex); Say(L.F("Couldn't read the Market: {0}", ex.Message), "Bad"); }
        finally { if (hidden) { Show(); Activate(); } }
    }

    /// <summary>Back to finding the Market by its title and column headers.</summary>
    public void ResetMarket()
    {
        _marketRegion = null; _prefs.ManualMarket = false; RegionStore.Clear(RegionStore.MarketFile); _watcher.Market.UseRegion(null);
        Report(L.T("Back to automatic: the Market window is found by its title and column headers."), "Faint");
    }

    public bool MarketManual => _prefs.ManualMarket && _marketRegion != null;
    public bool ChatManual => _prefs.ManualChat && _region != null;

    /// <summary>What the Market reader is doing right now, run or no run.</summary>
    public string MarketLine()
    {
        var m = _watcher.Market;
        if (_demoMarket.Length > 0) return _demoMarket;
        if (!m.Enabled) return L.T("Sharing is off, so the Market isn't read either. Turn sharing back on (Options › Sharing) and it resumes.");
        if (_watcher.GameRect == null) return L.T("Waiting for the game. While the game and this window are open, the Market is read whenever you open it; Start tracking is only for farming runs.");
        return m.Status + (m.Manual && _marketRegion is DRect r ? L.F(" · chosen area {0} x {1} px", r.Width, r.Height) : "");
    }

    /// <summary>The Market table's outline for the preview, when it is being read.</summary>
    (DRect, System.Drawing.Color)[] MarketMarks()
    {
        var m = _watcher.Market;
        return m.Enabled && m.Layout is { } l && (m.Detected || m.Manual) ? new[] { (l.Outline, MarketCapture.MarkColor) } : Array.Empty<(DRect, System.Drawing.Color)>();
    }

    public void WhatsRead(Window? owner = null) => MessageBox.Show(owner ?? this,
        L.T("Whenever this window and the game are open (not only during a run), the tracker watches for the Market window. While the Market is open, the listings on your screen are read about once a second, the same way the chat is:") + "\n\n" +
        L.T("•  item name, stack size and unit price of each ask\n•  your server, as chosen above, so prices land on the right board\n•  app version and the random install ID used only to stop spam") + "\n\n" +
        L.T("Never seller names, your character, chat text or screenshots. The same ask isn't sent twice within 15 minutes.") + "\n" +
        L.T("Nothing is clicked or typed in the game. It follows the Share switch in Options › Sharing: with sharing off, the Market isn't read at all.") + "\n\n" +
        L.T("Asks go to kinahledger.com (https://kinahledger.com/v1/prices) in small batches as they are read. If the site can't be reached, the batch is tried again a few seconds later; whatever is still unsent when this window closes is dropped. Prices are never stored on this PC."),
        L.T("What's read from the Market"), MessageBoxButton.OK, MessageBoxImage.Information);

    /* ---------------- tray, hotkey, window state ---------------- */

    WF.ContextMenuStrip? _trayMenu;

    void ToggleFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized && !_quitting) HideToTray(); else Restore();
    }

    /// <summary>The tray menu in the look now chosen: its colours are taken again (a menu's colours are not WPF resources, so they don't follow on their own).</summary>
    void RepaintTray()
    {
        if (_trayMenu == null) return;
        var pal = TrayPalette.Current();
        _trayMenu.BackColor = pal.Bg; _trayMenu.ForeColor = pal.Ink;
        _trayMenu.Renderer = new TrayMenuRenderer(pal);
        _trayMenu.Invalidate();
    }

    void BuildTray()
    {
        var pal = TrayPalette.Current();
        var menu = new WF.ContextMenuStrip { BackColor = pal.Bg, ForeColor = pal.Ink, ShowImageMargin = false, Font = new System.Drawing.Font("Segoe UI", 9.75f) };
        menu.Renderer = new TrayMenuRenderer(pal); _trayMenu = menu;
        var open = new WF.ToolStripMenuItem(L.T("Open Kinah Ledger")) { Font = new System.Drawing.Font("Segoe UI", 9.75f, System.Drawing.FontStyle.Bold) };
        open.Click += (_, _) => Restore();
        _trayToggle.Click += async (_, _) => await Toggle();
        // no key beside Options, Clear everything or Copy share picture: theirs work only in the window, so from the tray they
        // did nothing (Steven, 2026-11-04); Start run keeps the in-game one, which works anywhere. They're listed in Options › Shortcuts & tips
        var options = new WF.ToolStripMenuItem(L.T("Options…")); options.Click += (_, _) => OpenOptions();
        var movePanel = new WF.ToolStripMenuItem(L.T("Move the panel")); movePanel.Click += (_, _) => MoveHudForAWhile();
        var placePanel = new WF.ToolStripMenuItem(L.T("Place the panel…")); placePanel.Click += (_, _) => { if (OpenPlacementGuide() is { } why) _tray.ShowBalloonTip(4000, L.T("Place the panel"), why, WF.ToolTipIcon.Info); };
        var updates = new WF.ToolStripMenuItem(L.T("Check for updates")); updates.Click += async (_, _) => { OpenOptions(OptionsWindow.Page.Updates); await CheckForUpdate(manual: true); };
        // Clear everything and the share picture (0.9.10; New session until 0.9.13): Clear everything brings the window up, so
        // its Undo bar is seen; the picture is copied where the window is, and said by the tray when the window is out of sight
        var clearAll = new WF.ToolStripMenuItem(L.T(ClearAllText));
        clearAll.Click += async (_, _) => { Restore(); await ClearAllFromKey(); };
        var copyPic = new WF.ToolStripMenuItem(L.T("Copy share picture"));
        copyPic.Click += (_, _) =>
        {
            bool away = !IsVisible || WindowState == WindowState.Minimized;
            bool copied = CopySharePictureNow();
            if (away) _tray.ShowBalloonTip(3000, copied ? L.T("Picture copied") : L.T("Nothing to share yet"), copied ? L.T("Paste it in Discord or anywhere with Ctrl+V.") : L.T("Kill or gather something and the picture fills in."), WF.ToolTipIcon.Info);
        };
        // the rows say what they would do now: Stop run while a run is on, and off (greyed) when they can't
        menu.Opening += (_, _) =>
        {
            _trayToggle.Text = RunOn ? L.T("Stop run") : L.T("Start run");
            _trayToggle.ShortcutKeyDisplayString = HotkeyText;   // the in-game key, when one is set
            _trayToggle.Enabled = Farming || (HasServer && !_welcome);
            clearAll.Enabled = !RunOn && !_welcome;
            copyPic.Enabled = _shareReady && !_welcome;
        };
        var site = new WF.ToolStripMenuItem("kinahledger.com"); site.Click += (_, _) => Open(SiteUrl);
        var support = new WF.ToolStripMenuItem(L.T("Support on Ko-fi")); support.Click += (_, _) => Open(SupportUrl);
        var quit = new WF.ToolStripMenuItem(L.T("Quit Kinah Ledger")); quit.Click += (_, _) => { _quitting = true; Close(); };
        menu.Items.AddRange(new WF.ToolStripItem[] { open, _trayToggle, clearAll, copyPic, new WF.ToolStripSeparator(), movePanel, placePanel, new WF.ToolStripSeparator(), options, updates, site, support, new WF.ToolStripSeparator(), quit });
        // the tray icon (and so its notices) only for the tracker itself, never a test or render command's window
        _tray.Icon = Native.AppIcon(); _tray.Text = "Kinah Ledger"; _tray.ContextMenuStrip = menu; _tray.Visible = Platform.SingleInstance.Held;
        _tray.DoubleClick += (_, _) => Restore();
        // one left click toggles the window: shown (and not minimized) goes to the tray, else it comes up
        _tray.MouseClick += (_, e) => { if (e.Button == WF.MouseButtons.Left) ToggleFromTray(); };
        _tray.BalloonTipClicked += (_, _) => Restore();
    }

    void OnSourceInitialized(object? sender, EventArgs e)
    {
        var h = new WindowInteropHelper(this).Handle;
        _hasHandle = true;
        Native.DarkTitleBar(h, Skins.IsDark(_prefs.Skin));
        HwndSource.FromHwnd(h)?.AddHook(WndProc);
        NoMaximize(h);   // resizable by its edges (Ui/MainWindow.Fit.cs), never maximized
        RefitIfNeeded();   // Full view against the screen the window opened on, now that it has one
        // the shortcuts (only the tracker itself registers them: Platform/Hotkey.cs Register); one that's off is a quiet line
        // beside it in Options › Shortcuts, never a notice (Steven, 2026-11-14: test runs and a second copy popped them up)
        ApplyHotkey();
        ApplyMarkWrongKey();
        _foregroundWatch ??= Native.WatchForeground(HudFollowGame);   // the panel fades with an alt-tab, not a tick later
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (ScreenArea.Test != null && ScreenArea.RaiseMaxTrack(msg, lParam, VisualTreeHelper.GetDpi(this).DpiScaleX, VisualTreeHelper.GetDpi(this).DpiScaleY)) return IntPtr.Zero;   // a test's bigger screen (Ui/ScreenArea.cs)
        if (msg == Native.WM_HOTKEY && wParam.ToInt32() == HotkeyId) { _ = Toggle(); handled = true; }
        else if (msg == Native.WM_HOTKEY && wParam.ToInt32() == Hotkey.MarkWrongId) { MarkLastLineWrong(); handled = true; }   // Ui/MainWindow.MarkWrong.cs
        else if (msg == WM_SIZING) { OnSizing(wParam, lParam); handled = true; return new IntPtr(1); }   // an edge dragged: the window's size (Ui/MainWindow.Fit.cs)
        else if (OnSizeMove(msg) && msg == WM_EXITSIZEMOVE) { EndSizing(); Dispatcher.BeginInvoke(RefitIfNeeded); }   // dropped on another screen: Full view fitted to it
        return IntPtr.Zero;
    }

    void OnStateChanged(object? sender, EventArgs e)
    {
        // a minimize goes to the tray while farming, or always when Options › General says so
        if (WindowState != WindowState.Minimized || !(Farming || _prefs.MinimizeToTray)) return;
        Hide();
        if (Farming && !_balloonShown) { _balloonShown = true; _tray.ShowBalloonTip(4000, L.T("Kinah Ledger is still counting"), L.T("It's in the tray by the clock. Double-click the icon to bring the window back."), WF.ToolTipIcon.Info); }
    }

    void OnClosingWindow(object? sender, CancelEventArgs e)
    {
        SavePrefs();
        // Options › General: the close button keeps the tracker in the tray, so it can open with the game; Quit is in the tray menu
        if (_prefs.CloseToTray && !_quitting && !_demo) { e.Cancel = true; HideToTray(); return; }
        // an action behind the Undo bar becomes final first (a stopped run saved, a removed run gone), then the window closes
        if (_pendingUndo != null && !_demo)
        {
            e.Cancel = true;
            _ = CommitPending().ContinueWith(_ => Dispatcher.Invoke(Close));
            return;
        }
        if (Farming && !_quitting)
        {
            var r = MessageBox.Show(this, L.T("You're still farming. Stop the run and quit?") + "\n\n" + L.T("Yes stops the run and closes Kinah Ledger.") + "\n" + L.T("No keeps it running and leaves this window open."), "Kinah Ledger", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.No) { e.Cancel = true; return; }
            e.Cancel = true; _quitting = true;
            _ = StopTracking().ContinueWith(_ => Dispatcher.Invoke(Close));
            return;
        }
        if (_watcher.Running && !_watcherStopped)
        {
            // let the Market reader send what it still holds (a few seconds at most), then close for real
            e.Cancel = true; _watcherStopped = true;
            _ = _watcher.StopAsync().ContinueWith(_ => Dispatcher.Invoke(Close));
            return;
        }
        var h = new WindowInteropHelper(this).Handle;
        if (h != IntPtr.Zero) { Native.UnregisterHotKey(h, HotkeyId); Native.UnregisterHotKey(h, Hotkey.MarkWrongId); }
        _options?.Discard();
        _foregroundWatch?.Dispose(); _foregroundWatch = null;
        CloseHud();
        _tray.Visible = false; _tray.Dispose();
        InstallUpdateOnClose();   // last: a downloaded update takes the exe's place now that nothing else needs it
    }

    void SavePrefs()
    {
        if (_demo) return;   // a layout render must not overwrite the player's saved choices
        _prefs.Activity = ActivityName();
        if (_prefs.ManualChat && _region is DRect mr) RegionStore.Save(mr);
        if (_prefs.ManualMarket && _marketRegion is DRect mm) RegionStore.Save(mm, RegionStore.MarketFile);
        if (WindowState == WindowState.Normal && !double.IsNaN(Left)) { _prefs.WinX = (int)Left; _prefs.WinY = (int)Top; }
        _prefs.Save();
        _hudPrefs.Save();
    }

    /// <summary>Where the chat is read from, for Options › Game reading.</summary>
    public string ChatAreaText() =>
        _prefs.ManualChat && _region is DRect m ? L.F("Chosen by hand: {0} × {1} px at {2}, {3}. Back to automatic undoes it.", m.Width, m.Height, m.X, m.Y)
        : _region is DRect r ? L.F("Found automatically: {0} × {1} px at {2}, {3}. The zone is read from the minimap while you play.", r.Width, r.Height, r.X, r.Y)
        : L.T("Found automatically when the game is open: the chat above the input box, and the zone from the minimap. If it can't find the chat, choose it yourself.");

    public void ForceClose() { _quitting = true; Close(); }

    /// <summary>Windows is signing out or shutting down: close for real, whatever the close button is set to do.</summary>
    public void PrepareForExit() => _quitting = true;

    /// <summary>Runs start → wait → stop exactly as the buttons would, for catching crashes without a desktop session.</summary>
    public async Task<string> DebugCycle(DRect? region, int ms)
    {
        _demo = true; Motion.Still = true;
        _region = region; _prefs.ManualChat = region != null; _watcher.ManualChat = region;
        if (!HasServer) { ApplyServer("na_e", "Siel (Elyos)"); }
        await StartTracking();
        if (!Farming) throw new InvalidOperationException("start failed: " + Status.Text);
        var chat = _watcher.Chat!; var found = chat.Region; var zone = chat.Zone;
        await Task.Delay(ms);
        var reads = chat.Reads;
        await StopTracking();
        return $"{reads} reads, chat {found}, zone {zone ?? "none"}, status: {Status.Text}";
    }

    /// <summary>Fills the window with a sample session (open world, gathering, pets, or open world with the Market open) so its layout can be reviewed without the game.</summary>
    /// <param name="state">A review sweep's state (Ui/MainWindow.UiStates.cs): its own runs on the Events page, its strip; null for the plain sample.</param>
    public void ShowDemo(string kind = "Open world", UiState? state = null)
    {
        _demo = true; Motion.Still = true; _uiState = state;
        _demoCharacter = state?.Character ?? DemoCharacterName;   // the header's character (Ui/MainWindow.Characters.cs)
        bool market = kind == "Market";
        _region = new DRect(96, 1664, 1338, 384); _prefs.ManualChat = false;
        ZoneLbl.Text = "Western Cantas Valley";
        ApplyServer("na_e", "Siel (Elyos)");
        LoadPlayerDemo(_items); _demoZone = "Western Cantas Valley";   // best crafts and where to farm, sample boards
        _demoDay = DemoDay();   // the Today strip's sample day: three zones of farming (Ui/MainWindow.Today.cs)
        _demoDays = DemoDays();   // the Week side's six days before it (Ui/MainWindow.Week.cs)
        LoadDemoFeed(kind);   // the live feed's sample lines and rate line (Ui/MainWindow.Live.cs)
        SetWelcome(false);   // a layout render of the main window, not of the first-run screen
        if (kind == "Events")
        {
            // sample runs (never the player's own, Ui/MainWindow.RunsCard.cs), for a layout render
            _demoInst = state?.Runs != null ? StateRuns(state) : DemoRuns();
            // and four days more for the strip's Week side; a state's week is its own runs, so an empty state is empty
            _demoWeekRuns = state?.Runs != null ? _demoInst.Snapshot() : DemoWeekRuns(_demoInst);
            ShowPart("Events", byHand: false); SetTrackingUi(false);
            Say(L.T("Reading the chat"), "Faint");
            if (Environment.GetEnvironmentVariable("KL_SHOT_TODAY") == "1" || (state != null && state.Strip != "closed")) OpenTodaySample();
            return;
        }
        if (kind == "Quests")
        {
            // the Quests page from the farming sample's counts (Ui/MainWindow.QuestsPage.cs), for a layout render
            ShowDemo("Open world", state);
            ShowPart("Quests", byHand: false);
            // KL_QUESTS_TALL=1: the whole page without its scroll cap, for a look below the fold (Your goals, Done)
            if (Environment.GetEnvironmentVariable("KL_QUESTS_TALL") == "1") LowerScroll.MaxHeight = double.PositiveInfinity;
            // KL_QUESTS_SCROLL=end: the page scrolled to its foot, for a look at how it ends
            if (Environment.GetEnvironmentVariable("KL_QUESTS_SCROLL") == "end") Dispatcher.BeginInvoke(() => LowerScroll.ScrollToEnd(), System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }
        if (kind == "CraftingEmpty")
        {
            // the Crafting part before anything is crafted: the one sentence and Best crafts, for a layout render
            _demoFeed.RemoveAll(l => l.Tab == Session.FeedTab.Crafting);
            ShowPart("Crafting", byHand: false);
            FillCraft(new SessionEngine(_items));
            SetTrackingUi(false);
            Say(L.T("Reading the chat"), "Faint");
            return;
        }
        if (kind == "CraftingUpgrades")
        {
            // a recipe's upgrades as rows under it (Steven, 2026-10-26), for a layout render (example figures): 13 tries of
            // Orichalcum Longsword with two upgrade rolls won, and Expert's Orichalcum Longsword with one. The combo rolls
            // come named by the upgrade, as the blue panel names them, and still land on the recipe being crafted
            var ue = new SessionEngine(_items); var u0 = DateTime.UtcNow.AddMinutes(-20);
            PriceBook.SetBoard(new() { ["Orichalcum Longsword"] = 30_000, ["Splendent Orichalcum Longsword"] = 139_998, ["Orichalcum Ingot"] = 2_000, ["Refining Stone"] = 899, ["Odyle"] = 3_480,
                ["Expert's Orichalcum Longsword"] = 260_000, ["Expert's Splendent Orichalcum Longsword"] = 400_000, ["Expert's Refining Stone"] = 20_000, ["Fine Orichalcum Ore"] = 9_800, ["Fine Odyle"] = 3_098 });
            int us = 0;
            void Race(string recipe, bool ok, bool combo = false)
            {
                var at = u0.AddSeconds(us += 12);
                ue.CraftPanelSeen(recipe, at);
                ue.Apply(new CraftResult(at, recipe, ok, Combo: combo) { Via = SessionEngine.CraftPanelVia, Makes = combo ? null : RecipeBook.ForOutput(recipe)?.OutputQty ?? 1 });
            }
            const string sword = "Orichalcum Longsword", expert = "Expert's Orichalcum Longsword";
            foreach (var (ok, roll) in new (bool, string)[] { (true, ""), (true, ""), (false, ""), (true, "won"), (true, ""), (true, "lost"), (false, ""), (true, ""), (true, "won"),
                         (true, ""), (false, ""), (true, "lost"), (true, "") })
            {
                Race(sword, ok);
                if (roll.Length > 0) Race("Splendent Orichalcum Longsword", roll == "won", combo: true);
            }
            Race(expert, true); Race("Expert's Splendent Orichalcum Longsword", true, combo: true); Race(expert, false); Race(expert, true);
            ShowPart("Crafting", byHand: false);
            FillCraft(ue);
            SetTrackingUi(false);
            Say(L.F("Last: {0}", "Expert's Orichalcum Longsword acquired"), "Faint");
            return;
        }
        if (kind == "Crafting")
        {
            // the Crafting part with a morning's crafts from the crafting panel, priced, for a layout render (example figures)
            var ce = new SessionEngine(_items); var t0 = DateTime.UtcNow.AddMinutes(-30);
            PriceBook.SetBoard(new() { ["Sapphire Powder"] = 9_999, ["Sapphire Gemstone"] = 1_790, ["Diamond Powder"] = 4_150, ["Diamond Gemstone"] = 1_500,
                ["Orichalcum Greaves"] = 200_000, ["Orichalcum Ingot"] = 2_000, ["Strong Leather"] = 9_929, ["Refining Stone"] = 899, ["Odyle"] = 3_480 });
            int s = 0;
            void Craft(string recipe, bool ok)
            {
                var at = t0.AddSeconds(s += 90);
                ce.CraftPanelSeen(recipe, at);
                ce.Apply(new CraftResult(at, recipe, ok) { Via = SessionEngine.CraftPanelVia, Makes = RecipeBook.ForOutput(recipe)?.OutputQty ?? 1 });
            }
            Craft("Sapphire Powder", true); Craft("Sapphire Powder", true); Craft("Orichalcum Greaves", true); Craft("Orichalcum Greaves", false); Craft("Diamond Powder", true);
            ShowPart("Crafting", byHand: false);
            FillCraft(ce);
            SetTrackingUi(false);
            Say(L.F("Last: {0}", "Diamond Powder acquired"), "Faint");
            return;
        }
        ShowPart("Farming", byHand: false);   // a farming render, whichever part the player left open (options-test checks the views on it)
        // KL_QUEST_OPEN=chart,who|bag|kills,goals,where,tree,done (Quest, 2026-11-07): a render with those panels open, for a look at the depth
        if (Environment.GetEnvironmentVariable("KL_QUEST_OPEN") is { Length: > 0 } qo)
        {
            // tree (quests, 2026-11-08): the first material quest's tree open; done: the Done fold open
            foreach (var k in qo.Split(',')) { if (k is "who" or "bag" or "kills") _qChip = k; else if (k == "where") _secUser["Where"] = true; else if (k == "tree") _qTreeWanted = true; else if (k == "done") _qOpen["quests-done"] = true; else _qOpen[k] = true; }
            foreach (var k in new[] { "chips", "loot", "goals", "where", "ring" }) _drawnSig.Remove(k);
            Redraw();
        }
        var e = new SessionEngine(_items); var t = DateTime.UtcNow;
        // a price board for the layout render, as the site would send it, so the value tile shows a figure
        PriceBook.SetBoard(new() { ["Raw Leather"] = 1_100, ["Spiritstone"] = 7_499, ["Power Shard"] = 4_200, ["Orichalcum Ore"] = 1_950, ["Fine Orichalcum Ore"] = 9_800, ["Sapphire Gemstone"] = 12_000, ["Ruby Gemstone"] = 12_000, ["Odyle"] = 2_300, ["Kukuru"] = 900 });
        void Drop(string n, int c, bool b = false) { for (int i = 0; i < c; i++) e.Apply(new ItemAcquired(t, _items.IdOf(n), 1, b)); }
        void Kills(int n, int kinah) { for (int i = 0; i < n; i++) { e.Apply(new KinahChanged(t, kinah + (i % 7) * 40, false)); e.Apply(new CurrencyGained(t, "Oculazen Soul Points", 1)); } }
        void Pet(string n, int c) { for (int i = 0; i < c; i++) e.Apply(new PetCrystal(t, n + " Soul Crystal", 1)); }
        _mode = kind == "Gathering" ? Mode.Gather : kind == "Mixed" ? Mode.Mixed : Mode.Open;
        switch (_mode)
        {
            case Mode.Mixed:
                // a layout render of farming and gathering at once: mobs and nodes in the same stretch
                e.CreditZone("Western Cantas Valley", 42 * 60 + 17);
                e.SetTarget("Abyss Drakan Scout", t); Kills(61, 3690);
                Drop("Raw Leather", 22); Drop("Spiritstone", 14);
                Drop("Orichalcum Ore", 38); Drop("Sapphire Gemstone", 4); Drop("Odyle", 12);
                for (int i = 0; i < 5; i++) e.Apply(new GatherFailed(t, "Essence Extraction"));
                break;
            case Mode.Gather when Environment.GetEnvironmentVariable("KL_DEMO_GATHER") == "packets":
            {
                // a layout render of gathering counted from the game's messages (0.10.80): every attempt with its node, upgrade
                // rolls and fails, the items as the inventory said them
                e.CreditZone("Ellun River Midstream", 42 * 60 + 17);
                e.AttemptsFromTally = true;
                Drop("Orichalcum Ore", 61); Drop("Fine Orichalcum Ore", 9); Drop("Pure Orichalcum Ore", 2); Drop("Sapphire Gemstone", 5);
                Drop("Odyle", 33); Drop("Fine Odyle", 3); Drop("Kukuru", 8);
                void Node(GatherFamily f, string node, int tries, int up, int fail)
                {
                    for (int i = 0; i < tries; i++) e.GatherAttempt(t, f, node, i >= tries - fail, up > 0 && i < up, i % 3 == 0);
                }
                Node(GatherFamily.Ore, "Orichalcum Ore", 75, 11, 3);
                Node(GatherFamily.Odyle, "Odyle", 36, 3, 0);
                Node(GatherFamily.Food, "Kukuru", 9, 0, 1);
                break;
            }
            case Mode.Gather:
                e.CreditZone("Western Cantas Valley", 42 * 60 + 17);
                Drop("Orichalcum Ore", 82); for (int i = 0; i < 14; i++) e.Apply(new ItemAcquired(t, _items.IdOf("Orichalcum Ore"), 2, false));
                Drop("Fine Orichalcum Ore", 14); Drop("Pure Orichalcum Ore", 2); Drop("Sapphire Gemstone", 9); Drop("Ruby Gemstone", 6); Drop("Diamond Gemstone", 4); Drop("Fine Sapphire Gemstone", 1);
                Drop("Kukuru", 23); Drop("Conide", 11); Drop("Odyle", 31); Drop("Fine Odyle", 3);
                for (int i = 0; i < 11; i++) e.Apply(new GatherFailed(t, "Essence Extraction"));
                break;
            case Mode.Open when kind == "Abyss":
                // a layout render of the Abyss (2026-11-13): kills that pay bound Kinah (all the Abyss pays) and Abyss Points, so the hero is the points'
                // hour and the Kinah ticket shows under it (FillHeroTicket)
                _demoZone = ZoneLbl.Text = ZoneLocator.Abyss;   // every Abyss area is the one zone "Abyss" (0.10.71)
                e.CreditZone(_demoZone, 42 * 60 + 17);
                e.SetTarget("Shadowclaw Mauler", t);
                for (int i = 0; i < 118; i++) { e.Apply(new KinahChanged(t, 2_140 + (i % 5) * 60, true)); e.Apply(new CurrencyGained(t, "Shadowclaw Mauler Soul Points", 1)); e.Apply(new CurrencyGained(t, "Abyss Points", 180 + (i % 4) * 20)); }
                Drop("Lesser Abyssal Manastone", 6); Drop("Spiritstone", 9); Drop("Power Shard", 5); Drop("Refining Stone", 3);
                // the game's messages tell the kills apart (0.10.72): 9 of the 118 were players; two deaths, one to a player
                for (int i = 0; i < 118; i++) e.Apply(new FightCounted(t, i < 9, false, ""));
                e.Apply(new FightCounted(t, true, true, "Nana")); e.Apply(new FightCounted(t, false, true, ""));
                // Rank Points (0.10.76): 13 to 18 a monster, 46 a player, 32 lost at each death
                for (int i = 0; i < 118; i++) e.Apply(new CurrencyGained(t, "Rank Points", i < 9 ? 46 : 13 + i % 6));
                e.Apply(new RankPointsLost(t, 32)); e.Apply(new RankPointsLost(t, 32));
                break;
            default:
                // two zones (0.10.70, one screen): the first half hour next door, then here, so each figure has its "here"
                e.SetZone("Eastern Cantas Valley"); e.CreditZone("Eastern Cantas Valley", 27 * 60 + 40);
                // Kinah by enemy: the target bar named these while their Kinah landed
                e.SetTarget("Abyss Drakan Scout", t); Kills(94, 3690);
                Drop("Raw Leather", 25); Drop("Spiritstone", 12);
                e.SetZone("Western Cantas Valley"); e.CreditZone("Western Cantas Valley", 14 * 60 + 37);
                e.SetTarget("Abyss Drakan Striker", t); Kills(52, 4120);
                e.SetTarget("Abyss Drakan Striker", t.AddMinutes(-5)); Kills(15, 3500);   // the bar went quiet: nobody's
                Drop("Raw Leather", 16); Drop("Spiritstone", 14); Drop("Fresh Fruit", 19); Drop("Power Shard", 8); Drop("Superior Power Shard", 7); Drop("Abyssal Power Shard", 3); Drop("Lesser Abyssal Manastone", 1);
                Drop("Orichalcum Ore", 6); Drop("Sapphire Gemstone", 1);
                // on both Drakans' tables: their odds pool the kills of the two
                Drop("Soft Balaur Meat", 3); Drop("Refining Stone", 4);
                Pet("Natura", 3);
                // 0.7: the balance counter, a few crafts and a sale, so the extra line shows in layout renders
                e.SetBalance(1_204_300); e.SetBalance(1_784_900);
                e.Apply(new CraftResult(t, "Orichalcum Ingot", true)); e.Apply(new CraftResult(t, "Orichalcum Ingot", true)); e.Apply(new CraftResult(t, "Orichalcum Ingot", false));
                e.Apply(new MarketSold(t, "Spiritstone", 10, 75_200));
                break;
        }
        // KL_DEMO_BAG=known|unknown: a sample inventory for the character card's gear (Ui/MainWindow.Inventory.cs, CharacterGear)
        if (Environment.GetEnvironmentVariable("KL_DEMO_BAG") is { Length: > 0 } demoBag) DemoInventory(demoBag);
        // KL_DEMO_DROP=Radiant Orichalcum Ore:3 (0.10.30): drops added to the sample, to render a rarer grade's quest row
        if (Environment.GetEnvironmentVariable("KL_DEMO_DROP") is { Length: > 0 } dd)
            foreach (var kv in dd.Split(',').Select(p => p.Split(':')).Where(kv => kv.Length == 2)) if (int.TryParse(kv[1], out var c)) Drop(kv[0].Trim(), c);
        ApplyModeLabels();
        _tableWhat = "this zone";   // no run on, as a player mostly has it (KL_SHOT_STATE=run draws one)
        if (_mode == Mode.Open) _extraOpen = "Mob";   // the mock opens Kinah by enemy in place
        _demoEngine = e; _demoElapsed = TimeSpan.FromMinutes(42) + TimeSpan.FromSeconds(17);
        // the quests' look from ShowPart above saw no counts and is kept for a second: drop it, so Next up and the Quests page read the sample
        _questIn = null;
        LoadAccuracyDemo();
        FillNumbers(e, _demoElapsed);
        FillLive();
        FillAccuracyCard();
        _hudValues["last"] = "Spiritstone ×1";
        using (var b = new System.Drawing.Bitmap(480, 203))
        using (var g = System.Drawing.Graphics.FromImage(b))
        {
            // a stand-in for the game frame: dark field, chat box bottom-left, map strip top-right
            g.Clear(System.Drawing.Color.FromArgb(18, 30, 24));
            using var ground = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(34, 52, 40));
            g.FillRectangle(ground, 0, 120, 480, 83);
            using var chatPen = new System.Drawing.Pen(TrackerSession.ChatColor, 2); using var zonePen = new System.Drawing.Pen(TrackerSession.ZoneColor, 2);
            g.DrawRectangle(chatPen, 10, 148, 62, 44); g.DrawRectangle(zonePen, 364, 0, 116, 28);
            using var f = new System.Drawing.Font("Consolas", 5f);
            string[] lines = { "Orichalcum Ore acquired.", "Acquired 436 Kina.", "Kukuru acquired." };
            for (int i = 0; i < lines.Length; i++) g.DrawString(lines[i], f, System.Drawing.Brushes.Khaki, 12, 152 + i * 9);
            if (market)
            {
                // the Market panel in the middle of the frame, its table outlined like the live preview does
                using var panel = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(16, 18, 23));
                using var marketPen = new System.Drawing.Pen(MarketCapture.MarkColor, 2);
                g.FillRectangle(panel, 120, 30, 240, 120);
                g.DrawString("Market", f, System.Drawing.Brushes.White, 126, 34);
                g.DrawString("Item              Qty   Unit price    Total", f, System.Drawing.Brushes.Gray, 126, 46);
                string[] rows = { "Spiritstone        x1       7,499     7,499", "Spiritstone       x10       7,520    75,200", "Spiritstone        x5       7,600    38,000", "Raw Leather       x20      14,949   298,980" };
                for (int i = 0; i < rows.Length; i++) g.DrawString(rows[i], f, System.Drawing.Brushes.Gainsboro, 126, 58 + i * 9);
                g.DrawRectangle(marketPen, 122, 32, 236, 116);
            }
            SetPreview((System.Drawing.Bitmap)b.Clone());
        }
        SetTrackingUi(false);
        LiveMark.Visibility = Visibility.Visible;
        // all is well, so the footer says nothing on Farming (2026-10-28); the last line read is in ⋯
        _lastRead = _mode == Mode.Gather ? L.F("Last: {0}", "Sapphire Gemstone acquired") : L.F("Last: {0}", "Spiritstone acquired");
        Tell("", "Faint");
        if (market)
        {
            _demoMarket = $"{L.T("Market open")} · {L.F("{0} {1} read · {2} {3} · {4} shared", "318", L.T("asks", "count"), "41", L.T("items", "count"), "318")} · {L.F("last read {0}", L.F("{0} s ago", 12))}";
        }
        // KL_SHOT_UNDO=1: a render with the Undo bar up, as it shows just after Clear the tables (Ui/MainWindow.Undo.cs)
        if (Environment.GetEnvironmentVariable("KL_SHOT_UNDO") == "1") ShowUndoSample();
        // KL_SHOT_TODAY=1: the Today strip opened to its slots (0.8.50)
        FillToday();
        if (Environment.GetEnvironmentVariable("KL_SHOT_TODAY") == "1") OpenTodaySample();
    }
}
