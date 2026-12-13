using System.Globalization;

using System.Text.Json;

using System.Windows;

using System.Windows.Controls;

using System.Windows.Documents;

using System.Windows.Input;

using System.Windows.Media;

using System.Windows.Media.Effects;

using System.Windows.Shapes;

using Path = System.Windows.Shapes.Path;

using KinahLedger.Data;

using KinahLedger.Session;



namespace KinahLedger.Ui;



/// <summary>

/// The Events part (0.8.31, kinah-bench/mock-events-v2.html, Steven 2026-10-25: "build it as shown"): one card per place,

/// drawn in the window's own look (Daylight is white cards on a light page; the old cards were fixed dark and sat as navy

/// slabs on white, "awful, especially in light mode"). The band names the place and its kind and where its run stands;

/// four labelled figures (an hour, a run, how long a run takes, the best run); a run's sheet when one was clicked in ALL

/// RUNS (a flagged run's fix, any other's details and Remove); then the loot of the counted runs as an inventory row and

/// three folded groups. Only the item icons keep the game's dark slots. Until 0.10.10 the card also carried Now (the last

/// five feed lines and the run's steps) and a table of the runs behind "Show all N runs": both said again what ALL RUNS

/// over the cards and the band's pill already say (Steven, 2026-11-06: "far too much information").

/// </summary>

public partial class MainWindow

{

    /// <summary>The groups open ("place|Materials", "place|loot").</summary>

    readonly HashSet<string> _runsOpen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The place a layout render shows as in progress.</summary>

    string? _demoLive;

    /// <summary>The card's width (the window's ledger column).</summary>

    double PlaceCardWidth => _column - 2;   // 660 at the designed width; as wide as the player dragged the window (1.0.18, Ui/MainWindow.Fit.cs)

    /// <summary>The runs the cards were last built from, as JSON (ShowInstances).</summary>
    readonly JsonChange _runsJson = new();



    void ShowInstances()

    {

        var log = _watcher.Chat?.Instances ?? _demoInst;

        var all = log?.Snapshot() ?? new List<InstanceRun>();

        // a Clear or a Remove that can still be undone: those runs look gone (Ui/MainWindow.Undo.cs)

        if (_hiddenRuns.Count > 0) all = all.Where(r => !_hiddenRuns.Contains(RunKey(r.Start, r.Zone))).ToList();

        // the flags the player cleared with Keep as one stay off (RunFixes); a sheet reads the kept reward screens afresh

        RunFixes.ApplyKept(all);

        EventsShareBtn.IsEnabled = all.Any(r => r.LastLoot != null);   // Share: the last run finished (Ui/MainWindow.Share.cs)

        _screenLines = null;

        if (_demo && _demoInst != null && _demoScreens == null && _uiState?.Runs == null) DemoScreens(all);   // the merged record's screens belong to the demo's own runs, not a state's

        // this session's runs; earlier ones kept on this PC only on request, so yesterday's trip doesn't sit there all day

        // (Steven, 2026-10-22: "it says last run 14 hr ago")

        var since = _watcher.ChatSince == default ? DateTime.UtcNow : _watcher.ChatSince;

        var live = _demoInst != null ? _demoLive : log?.InProgress;

        bool Now(InstanceRun r) => (r.LastLoot ?? r.Start) >= since || live == r.Zone;

        var runs = _eventsAll || _demoInst != null ? all : all.Where(Now).ToList();

        int earlier = all.Count(r => !Now(r));

        // the switch shows once there is something earlier to switch to (a render shows it with the demo's runs)

        InstScope.Visibility = earlier > 0 || _demoInst != null ? Visibility.Visible : Visibility.Collapsed;

        bool allShown = _eventsAll || _demoInst != null;

        InstSessionBtn.Style = (Style)FindResource(allShown ? "SegOff" : "SegOn");

        InstEarlierBtn.Style = (Style)FindResource(allShown ? "SegOn" : "SegOff");

        InstEarlierBtn.Content = L.T("All time");

        // the panel over the game says so when a run of this session just closed flagged

        var flagged = runs.Where(r => r.OutOfAverages && r.LastLoot is { } l && (DateTime.UtcNow - l).TotalMinutes < 2).OrderByDescending(r => r.LastLoot).FirstOrDefault();

        _hudFlag = flagged == null ? "" : flagged.Suspect == "looks like several runs" ? L.F("{0} record looks like several runs", flagged.Zone) : L.F("{0} run: {1}", flagged.Zone, FlagReason(flagged, 0).ToLowerInvariant());

        // the cards are built again only when what they show has changed: the runs themselves, which is live, what is

        // folded open, or the view. Between changes a tick only moves the open run's clock (2026-10-25: rebuilding every

        // card, shadows and all, twice a second was most of the UI thread)

        // the runs as JSON are compared in place, never built as a string (Ui/JsonChange.cs); both checks run every time so
        // each keeps its last value
        var sig = $"{live}|{allShown}|{since:O}|{PlaceCardWidth}|{string.Join(",", _runsOpen)}|{_placePick}|{RunsSortMode}|{_runListAll}|{_runListShown}|{LootSortMode}|{string.Join(",", _todayAll)}|{_fixOpen}|{_runsView}|{_bestDropsSort}";
        bool viewChanged = Changed("runs", sig);
        bool runsChanged = _runsJson.Changed(runs);

        if (!viewChanged && !runsChanged)

        {

            if (_liveOpen is { LastLoot: null } o)

            {

                var el = DateTime.UtcNow - o.Start;

                if (_livePill != null) _livePill.Text = RunPillText(o);

                TickRun(o, el.TotalSeconds);   // the ring, the chase bar and the Runs row (Ui/MainWindow.QuestRuns.cs)

            }

            return;

        }

        InstHost.Children.Clear(); _placeOfCard.Clear();

        _eventsRate = "";

        _livePill = null; _liveOpen = null;

        long made = 0; int counted = 0;

        _shownRuns = RunsOrder.Sorted(runs, RunsSortMode, RunValue);   // Save as CSV, in the runs box's order

        // one box (Steven, 2026-11-06: "1 box for expeditions and events where you can select which event or expedition you

        // want from a dropdown and it shows you, similar to Today's tab, what you got, but you can sort it by this session and

        // all time"): the place picked from its band's dropdown, the place being run (or the last run) until one is, its loot

        // laid out as the TODAY strip's. Every run on its line is a second box, from the ⋯ menu (Ui/MainWindow.RunList.cs)

        var groups = runs.GroupBy(r => r.Zone, StringComparer.OrdinalIgnoreCase)

            .OrderByDescending(g => string.Equals(g.Key, live, StringComparison.OrdinalIgnoreCase))

            .ThenByDescending(g => g.Max(r => r.LastLoot ?? r.Start))

            .Select(g => (Zone: g.Key, Runs: g.ToList())).ToList();

        _placesShown = groups.Select(g => g.Zone).ToList();

        if (groups.Count > 0)

        {

            var picked = PickedPlace(_placesShown, live);

            var list = groups.First(g => string.Equals(g.Zone, picked, StringComparison.OrdinalIgnoreCase)).Runs;

            bool here = string.Equals(live, picked, StringComparison.OrdinalIgnoreCase);

            // the first place's rate is the page's (the place being run, or the last run), whichever place is up

            var card = BuildPlaceBox(picked, list, here, PlaceCardWidth, ShowInstances, withNow: string.Equals(picked, groups[0].Zone, StringComparison.OrdinalIgnoreCase),

                pickPlace: groups.Count > 1 ? () => PlaceEntries(groups, picked, live, ShowInstances) : null);

            card.Tag = "open";

            _placeOfCard[card] = picked;

            InstHost.Children.Add(card);

            if (_runListShown) { var every = BuildRunList(runs, ShowInstances); every.Margin = new Thickness(0, 16, 0, 0); InstHost.Children.Add(every); }

        }

        foreach (var r in runs.Where(r => !r.OutOfAverages)) { counted++; made += RunValue(r); }

        // with one place, Paid out here's head says what was made (UI audit 2026-11-08: the same total twice); with several, this is their sum

        InstWhat.Text = InstHost.Children.Count > 0 ? (_placesShown.Count > 1 ? L.F("{0} · {1} made", RunsN(runs.Count), Fk(made)) : RunsN(runs.Count)) : "";

        InstWhat.ToolTip = InstHost.Children.Count > 0 ? L.F("Made: Kinah plus loot and gear at the lowest Market price, {0}, over the counted runs. Bound items add nothing.", CutT) : null;

        InstEmpty.Visibility = InstHost.Children.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

    }



    /// <summary>

    /// A run's worth: its Kinah plus the loot that can be sold at the lowest Market price, after the Market's cut. Gear counts

    /// like any loot: all gear binds on equip, not on the drop (Steven, 2026-11-17); a bound copy by its own id adds nothing.

    /// </summary>

    long RunValue(InstanceRun r)

    {

        double v = r.Kinah;

        foreach (var (id, count) in r.Items)

            if (!_items.BoundId(id) && PriceBook.Price(_items.NameOf(id)) is long p) v += p * count * PriceBook.SellerKeeps;

        return (long)Math.Round(v);

    }



    /* ---------------- pieces in the window's look ---------------- */



    /// <summary>Text in one of the look's brushes ("Ink", "Muted", "Faint", "Gold", "SecGold"...), so a change of look repaints it.</summary>

    static TextBlock PT(string text, string brush, double size = 13, FontWeight? weight = null, string? font = null)

    {

        var t = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

        t.SetResourceReference(TextBlock.ForegroundProperty, brush);

        if (weight is { } w) t.FontWeight = w;

        if (font != null) t.SetResourceReference(TextBlock.FontFamilyProperty, font);
        if (font == "DisplayFont") t.SetResourceReference(EffectProperty, "DisplayFx");   // the look's mark on a big figure (Ui/Skins.cs)

        return t;

    }



    /// <summary>A run of text in one of the look's brushes.</summary>

    static Run PR(string text, string brush, FontWeight? weight = null)

    {

        var r = new Run(text);

        r.SetResourceReference(TextElement.ForegroundProperty, brush);

        if (weight is { } w) r.FontWeight = w;

        return r;

    }



    /// <summary>A section label: "RUNS" in the muted heading tone (gold until the colour pass), a faint word after it, and a rule fading out to the right.</summary>

    static Grid PSection(string text, string note = "")

    {

        var g = new Grid { Margin = new Thickness(0, 4, 0, 10) };

        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        g.ColumnDefinitions.Add(new ColumnDefinition());

        var t = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };

        t.Inlines.Add(PR(text, "Muted", FontWeights.SemiBold));

        if (note.Length > 0) { var n = PR("  " + note, "Faint"); n.FontSize = 12; t.Inlines.Add(n); }

        g.Children.Add(t);

        var rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center, OpacityMask = new LinearGradientBrush(Colors.Black, Colors.Transparent, 0) };

        rule.SetResourceReference(Border.BackgroundProperty, "PlaceBandLine");

        Grid.SetColumn(rule, 1); g.Children.Add(rule);

        return g;

    }



    /// <summary>The place's tile: a drawn glyph by its kind (a gate for an expedition, a star for an event...) in a lit gold slot.</summary>

    static FrameworkElement PlaceTile(string kind, double size = 48)

    {

        string path = kind switch

        {

            "Event" => "M12,3.2 L14.5,8.5 L20.3,9.2 L16,13.2 L17.1,19 L12,16.2 L6.9,19 L8,13.2 L3.7,9.2 L9.5,8.5 Z",

            InstanceLog.Transcendence => "M12,3 L19,10 H15 V21 H9 V10 H5 Z",

            "Arena" => "M4,4 L14,14 M20,4 L10,14 M6,18 L9,15 M18,18 L15,15 M4.5,19.5 L7,17 M19.5,19.5 L17,17",

            _ => "M5,21 V7 L12,3 L19,7 V21 Z M9.5,21 V14.5 A2.5,2.5 0 0 1 14.5,14.5 V21",

        };

        var p = new Path

        {

            Data = Geometry.Parse(path), Stroke = Ck(CkGold), StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,

            Stretch = Stretch.Uniform, Margin = new Thickness(size * 0.24),

        };

        return new Border

        {

            Width = size, Height = size, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5), BorderBrush = Ck(CkGoldRule), VerticalAlignment = VerticalAlignment.Center, Child = p,

            Background = new RadialGradientBrush(Color.FromArgb(0x60, CkGold.R, CkGold.G, CkGold.B), CkSlot) { Center = new Point(0.5, 0.4), GradientOrigin = new Point(0.5, 0.4), RadiusX = 0.78, RadiusY = 0.78 },

            Effect = new DropShadowEffect { Color = CkGoldRule, BlurRadius = 14, ShadowDepth = 0, Opacity = 0.25 },

        };

    }



    /// <summary>A small rounded label in the band: "● Paid · 8:11 in" while a run is open (ink, the live dot green), "● last 18:02" after (faint). A status, not money.</summary>

    static Border PPill(string text, bool on)

    {

        var sp = new StackPanel { Orientation = Orientation.Horizontal };

        var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 1, 7, 0), VerticalAlignment = VerticalAlignment.Center };

        dot.SetResourceReference(Shape.FillProperty, on ? "Good" : "Faint");

        sp.Children.Add(dot);

        sp.Children.Add(PT(text, on ? "Ink" : "Muted", 12, on ? FontWeights.Normal : null));

        var b = new Border { Child = sp, CornerRadius = Skins.Corner(12), BorderThickness = new Thickness(1), Padding = new Thickness(10, 3, 11, 4), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 4, 0, 0) };

        b.SetResourceReference(Border.BorderBrushProperty, on ? "CardLineHover" : "Line");

        if (on) b.SetResourceReference(Border.BackgroundProperty, "Card2");

        return b;

    }



    /* ---------------- a place's card ---------------- */



    /// <summary>

    /// One place's card. Figures count only the runs not flagged (<see cref="InstanceRun.OutOfAverages"/>). With

    /// <paramref name="withNow"/> (the place being run, or the last one run) it shows its loot open; the others fold their

    /// loot behind one line.

    /// </summary>

    /// <param name="foldCard">On the page, a click on the band folds the card to one line (Ui/MainWindow.RunList.cs); a render of the card alone has none.</param>

    /// <summary>

    /// A place's band: its tile, "Urugugu Canyon · Expedition", its runs under it, and where its run stands (the open run's

    /// clock, or when it was last run). With <paramref name="pickPlace"/>, a dropdown of the places: a chevron after the name

    /// and a click opens the menu under it.

    /// </summary>

    Border PlaceBand(string zone, List<InstanceRun> runs, bool live, string kind, InstanceRun? open, InstanceRun? newest, Func<List<MenuEntry>>? pickPlace)

    {

        // the band: the place's tile, "Urugugu Canyon · Expedition", a line under it, and where its run stands

        var band = new Grid();

        band.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        band.ColumnDefinitions.Add(new ColumnDefinition());

        band.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        band.Children.Add(PlaceTile(kind));

        var titles = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };

        var title = new TextBlock { FontSize = 19, FontWeight = FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis };

        title.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");

        title.Inlines.Add(PR(zone, "Gold"));

        if (kind.Length > 0) title.Inlines.Add(PR(" · " + KindT(kind), "Faint", FontWeights.Normal));

        titles.Children.Add(title);

        var meta = RunsN(runs.Count);

        if (open != null) meta = L.F("{0} · run {1} open since {2:HH:mm}", meta, runs.OrderBy(r => r.Start).ToList().IndexOf(open) + 1, open.Start.ToLocalTime());

        var ml = PT(meta, "Muted", 12.5); ml.Margin = new Thickness(0, 3, 0, 0);

        titles.Children.Add(ml);

        Grid.SetColumn(titles, 1); band.Children.Add(titles);

        if (open != null)

        {

            int at = StepOf(open);

            var pill = PPill(L.F("{0} · {1} in", L.T(RunSteps[Math.Max(0, at)]), Clock((open.LastLoot ?? DateTime.UtcNow) - open.Start)), true);

            pill.ToolTip = L.T("A run is open here now.");

            Grid.SetColumn(pill, 2); band.Children.Add(pill);

            if (live && pill.Child is StackPanel ps && ps.Children.Count > 1 && ps.Children[1] is TextBlock pt) { _livePill = pt; _liveOpen = open; }

        }

        else if (newest != null)

        {

            var last = (newest.LastLoot ?? newest.Start).ToLocalTime();

            var pill = PPill(L.F("last {0}", last.Date == DateTime.Today ? last.ToString("HH:mm", CultureInfo.InvariantCulture) : DayShort(last)), false);

            Grid.SetColumn(pill, 2); band.Children.Add(pill);

        }

        var bandBox = new Border { Child = band, Padding = new Thickness(20, 16, 20, 14), BorderThickness = new Thickness(0, 0, 0, 1), CornerRadius = new CornerRadius(9, 9, 0, 0) };

        bandBox.SetResourceReference(Border.BackgroundProperty, "PlaceBand");

        bandBox.SetResourceReference(Border.BorderBrushProperty, "PlaceBandLine");

        // the band as a dropdown of the places (pickPlace): a chevron after the name, a click opens the menu under the band

        if (pickPlace != null)

        {

            title.Inlines.Add(PR("  ⌄", "Muted", FontWeights.Normal));

            bandBox.Cursor = Cursors.Hand; bandBox.ToolTip = L.T("Click to pick another place: its figures, its runs and their loot."); ToolTipService.SetInitialShowDelay(bandBox, 500);

            bandBox.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShowMenu(bandBox, pickPlace()); };

        }

        return bandBox;

    }



    /// <summary>

    /// The one box of the Expeditions and events page (Steven, 2026-11-06: "1 box for expeditions and events where you can

    /// select which event or expedition you want from a dropdown and it shows you, similar to Today's tab, what you got, but

    /// you can sort it by this session and all time"; of the page before it: "look at how much info is on the screen"). The

    /// place's band as a dropdown of the places, one line of figures, a run's sheet when one is open (or a line to the runs

    /// to look at), then LOOT laid out as the TODAY strip lays its slots out. Every run on its line is a box of its own,

    /// from the ⋯ menu (BuildRunList).

    /// </summary>

    Border BuildPlaceBox(string zone, List<InstanceRun> runs, bool live, double width, Action redraw, bool withNow, Func<List<MenuEntry>>? pickPlace)

    {

        // the Quest look (2026-11-07, Ui/MainWindow.QuestRuns.cs): the box is a transparent column of cards, so the page is the cards

        var body = new StackPanel { Width = width };

        var card = new Border { Child = body, Background = Brushes.Transparent };

        var counted = runs.Where(r => !r.OutOfAverages).ToList();

        int n = counted.Count;

        double secs = counted.Sum(r => r.Seconds);

        long value = counted.Sum(RunValue);

        var newest = runs.OrderByDescending(r => r.LastLoot ?? r.Start).FirstOrDefault();

        var kind = newest?.Kind ?? "";

        var open = live ? runs.OrderBy(r => r.Start).LastOrDefault() : null;

        bool known = n > 0 && (value > 0 || counted.Any(r => r.Kinah > 0));



        // the top card (Steven, 2026-11-14): the latest run on its own by default, or the place's runs together (All runs);

        // a small switch in its corner turns one into the other (Ui/MainWindow.LatestRun.cs)

        var latest = LatestRunOf(runs, open);
        _liveK = open != null ? runs.OrderBy(r => r.Start).ToList().IndexOf(open) + 1 : 0;   // the open run's number, for the runs' list (the hero sets it too)

        if (_runsView == "latest" && latest != null)

            body.Children.Add(QLatestRun(zone, runs, counted, latest, open, kind, pickPlace, redraw));

        else

            body.Children.Add(QRunHero(zone, runs, counted, live, kind, open, newest, pickPlace, redraw, corner: latest != null ? RunsViewSwitch(redraw) : null));
        // the run's boss pulls, each one click from its Parser view (Parser v2, Ui/MainWindow.ParserJump.cs)
        if (RunBossFights(latest ?? newest, open != null && (latest ?? newest) == open) is { } bossFights) body.Children.Add(bossFights);

        if (withNow && known && secs > 10) _eventsRate = Fk(value / secs * 3600);



        // a run's sheet (a click on a run): the details, a fix if it needs one, Remove; a flagged run's question is a lilac card

        double med = Median(counted.Select(r => r.Seconds));

        if (_fixOpen != null && runs.FirstOrDefault(r => _fixOpen == RunKey(r)) is { } picked)

        {

            var why = FlagReason(picked, med);

            var sheet = why.Length > 0 ? FixSheet(picked, med, redraw) : RunSheet(picked, redraw);

            sheet.Margin = new Thickness(0, 8, 0, 0);

            body.Children.Add(sheet);

        }

        else if (runs.Where(r => FlagReason(r, med).Length > 0).OrderByDescending(r => r.LastLoot ?? r.Start).ToList() is { Count: > 0 } flagged)

            body.Children.Add(QFlaggedLine(flagged, med, redraw));



        // Paid out here: what the counted runs here paid, the Kinah's slot, then the rewards in the picked order, two rows and Show all

        var tr = TodayLoot.Runs(counted, _items, IsCurrency);

        body.Children.Add(QPaidOut(zone, n, tr, SortSlots(tr.Items), redraw));

        // Best drops: every item the runs here brought, folded until opened, sortable

        if (QBestDrops(zone, counted, redraw) is { } bestDrops) body.Children.Add(bestDrops);



        // the last three runs on their lines; every run is the box under this one (the ⋯ menu, or "earlier runs")

        // folded to one line until opened (Steven, 2026-11-14: "CONCISE"); a run's sheet keeps it open
        if (runs.Count > 0 && !_runListShown) body.Children.Add(QRunsFold(zone, runs, open, med, redraw));

        // Next up (quests, phase 1, Ui/MainWindow.Quests.cs): the runs here today and this week, beating the best run here

        RefreshQuests();

        if (QuestNextCard(q => q.Kind is QuestKind.Runs or QuestKind.BestRun && string.Equals(q.Subject, zone, StringComparison.OrdinalIgnoreCase), redraw) is { } nextUp) body.Children.Add(nextUp);

        return card;

    }



    Border BuildRunsCard(string zone, List<InstanceRun> runs, bool live, double width, Action redraw, bool withNow = false, Func<List<MenuEntry>>? pickPlace = null)

    {

        var body = new StackPanel { Width = width - 2 };

        var card = new Border { Child = body, CornerRadius = Skins.Corner(10), BorderThickness = new Thickness(1), Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 2, Opacity = 0.14, Direction = 270 } };

        card.SetResourceReference(Border.BackgroundProperty, "Card");

        card.SetResourceReference(Border.BorderBrushProperty, "LineStrong");

        var counted = runs.Where(r => !r.OutOfAverages).ToList();

        int n = counted.Count;

        double secs = counted.Sum(r => r.Seconds);

        long value = counted.Sum(RunValue);

        var order = runs.OrderByDescending(r => r.LastLoot ?? r.Start).ToList();

        var newest = order.FirstOrDefault();

        var kind = newest?.Kind ?? "";

        // the open run is the place's last one while the place is in progress (as the live card had it)

        var open = live ? runs.OrderBy(r => r.Start).LastOrDefault() : null;



        body.Children.Add(PlaceBand(zone, runs, live, kind, open, newest, pickPlace));



        // the four figures, each with its label under it

        body.Children.Add(Figures(zone, runs, counted, secs, value, redraw));

        if (withNow && secs > 10) _eventsRate = Fk(value / secs * 3600);

        // Compare (0.9.3, Ui/MainWindow.Compare.cs): the last closed run against your runs there, with Compare on

        if (withNow && open == null && newest != null && _prefs.CompareZones && RunVsCard(zone, newest, runs) is { } vs) body.Children.Add(vs);



        // the run clicked in ALL RUNS, when it is one of this place's: its sheet (a flagged run's fix, or any other run's

        // details and Remove) under a line that names it

        if (_fixOpen != null && runs.FirstOrDefault(r => _fixOpen == RunKey(r)) is { } picked)

        {

            var sec = new StackPanel { Margin = new Thickness(20, 14, 20, 6) };

            var local = picked.Start.ToLocalTime();

            var when = local.Date == DateTime.Today ? local.ToString("HH:mm", CultureInfo.InvariantCulture) : DayHm(local);

            sec.Children.Add(PSection(L.T("RUN"), $"{when} · {Clock(TimeSpan.FromSeconds(picked.Seconds))}"));

            double med = Median(counted.Select(r => r.Seconds));

            sec.Children.Add(FlagReason(picked, med).Length > 0 ? FixSheet(picked, med, redraw) : RunSheet(picked, redraw));

            body.Children.Add(sec);

        }



        // what the counted runs brought: open on the first card, one line to open it on the others

        var lootKey = zone + "|loot";

        if (withNow || _runsOpen.Contains(lootKey)) body.Children.Add(LootSection(zone, counted, redraw, foldable: !withNow));

        else if (n > 0)

        {

            var fold = new Grid { Margin = new Thickness(20, 8, 20, 16), Height = 40, Background = Brushes.Transparent, Cursor = Cursors.Hand };

            fold.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); fold.ColumnDefinitions.Add(new ColumnDefinition()); fold.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chev = new Path { Data = Geometry.Parse("M0,0 L4,4 L0,8"), StrokeThickness = 1.5, Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 10, 0) };

            chev.SetResourceReference(Shape.StrokeProperty, "Faint");

            fold.Children.Add(chev);

            var ft = PT(L.T("Loot"), "Ink", 13.5, FontWeights.Normal); Grid.SetColumn(ft, 1); fold.Children.Add(ft);

            var fs = PT(L.T(n == 1 ? "from the run here" : "from the runs here"), "Muted", 12.5); fs.Margin = new Thickness(0, 0, 14, 0); Grid.SetColumn(fs, 2); fold.Children.Add(fs);

            var fb = new Border { Child = fold, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(20, 4, 20, 18) };

            fold.Margin = new Thickness(0);

            fb.SetResourceReference(Border.BorderBrushProperty, "Line"); fb.SetResourceReference(Border.BackgroundProperty, "Card2");

            fb.MouseLeftButtonUp += (_, _) => { _runsOpen.Add(lootKey); redraw(); };

            body.Children.Add(fb);

        }

        else body.Children.Add(new Border { Height = 10 });

        return card;

    }



    /// <summary>Where an open run stands: 0 entered, 1 in the run (loot came), 2 its reward screen, 3 paid.</summary>

    static readonly string[] RunSteps = { "Entered", "In the run", "Reward screen", "Paid" };



    /// <summary>

    /// The hero band's line: the runs here, and when the open run started. The run's number and its clock are the ring's

    /// (UI audit 2026-11-08: the clock was drawn three times, in the pill, the ring and here).

    /// </summary>

    static string RunBandLine(List<InstanceRun> runs, InstanceRun? open) =>

        open != null ? L.F("{0} · open since {1:HH:mm}", RunsN(runs.Count), open.Start.ToLocalTime()) : RunsN(runs.Count);



    /// <summary>The open run's pill: its step alone; the ring beside it carries the clock.</summary>

    static string RunPillText(InstanceRun open) => L.T(RunSteps[Math.Max(0, StepOf(open))]);



    /// <summary>The open run's clock pill and the run it times, from the last card build; a tick moves the clock in place.</summary>

    TextBlock? _livePill; InstanceRun? _liveOpen;



    static int StepOf(InstanceRun r) => r.PaidAt != null ? 3 : r.Tables > 0 ? 2 : r.LastLoot != null ? 1 : 0;



    /// <summary>

    /// The four figures: an hour, a run (Kinah and loot, or loot for a place that pays no Kinah), how long a run takes, and

    /// the best run here.

    /// </summary>

    FrameworkElement Figures(string zone, List<InstanceRun> runs, List<InstanceRun> counted, double secs, long value, Action redraw)

    {

        int n = counted.Count;

        var g = new Grid();

        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        g.ColumnDefinitions.Add(new ColumnDefinition());

        g.ColumnDefinitions.Add(new ColumnDefinition());

        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });

        void Cell(int col, FrameworkElement v, FrameworkElement l)

        {

            var sp = new StackPanel(); sp.Children.Add(v); l.Margin = new Thickness(0, 5, 0, 0); sp.Children.Add(l);

            var b = new Border { Child = sp, Padding = new Thickness(20, 14, 12, 13), BorderThickness = new Thickness(0, 0, col < 3 ? 1 : 0, 0) };

            b.SetResourceReference(Border.BorderBrushProperty, "Line");

            Grid.SetColumn(b, col); g.Children.Add(b);

        }

        TextBlock Big(string text, double size)

        {

            var t = PT(text, "Ink", size, FontWeights.Light, "DisplayFont"); t.TextTrimming = TextTrimming.None;

            return t;

        }

        if (n == 0)

        {

            // nothing counted yet: one line instead of four empty boxes

            var why = L.T(runs.Count == 0 ? "No run here yet." : "No run counted yet.");

            var t = PT(why, "Muted", 13); t.TextWrapping = TextWrapping.Wrap; t.TextTrimming = TextTrimming.None;

            var b0 = new Border { Child = t, Padding = new Thickness(20, 14, 20, 14), BorderThickness = new Thickness(0, 0, 0, 1) };

            b0.SetResourceReference(Border.BorderBrushProperty, "Line");

            return b0;

        }

        bool paysKinah = counted.Any(r => r.Kinah > 0);

        // nothing priced and no Kinah is not "0 an hour": what it's worth isn't known yet (a misread is "not read", never 0)

        bool known = value > 0 || paysKinah;

        TextBlock Worth(string text, double size) => known ? Big(text, size) : PT(L.T("no prices yet"), "Muted", 15);

        Cell(0, Worth(secs > 10 ? Fk(value / secs * 3600) : "0", 30), PT(L.T("an hour"), "Muted", 12));

        var runL = new TextBlock { FontSize = 12 }; runL.Inlines.Add(PR(L.T("a run"), "Muted")); runL.Inlines.Add(PR(" · " + L.T(paysKinah ? "Kinah + loot" : "loot"), "Faint"));

        Cell(1, Worth(Fk(value / (double)n), 26), runL);

        Cell(2, Big(Clock(TimeSpan.FromSeconds(secs / n)), 26), PT(L.T("a run"), "Muted", 12));

        // the fourth box is the best run here (2026-10-31): no "9 of 11 counted" or "why 2 aren't", players see no accuracy

        // figures; flagged runs still show in the runs table below with their fix

        long best = counted.Max(RunValue);

        Cell(3, Worth(Fk(best), 26), PT(L.T("best run"), "Muted", 12));

        var box = new Border { Child = g, BorderThickness = new Thickness(0, 0, 0, 1) };

        box.SetResourceReference(Border.BorderBrushProperty, "Line");

        box.ToolTip = L.F("Over the counted runs: Kinah plus loot and gear at the lowest Market price, {0}. Bound items add nothing. Flagged runs are left out.", CutT);

        return box;

    }



    /// <summary>"6 pieces · 19 gear" (InstanceRun.Pieces: gear apart, each other item once), or "Kinah only". For logs and sheets.</summary>

    string PiecesText(InstanceRun r)

    {

        // currencies are amounts, never pieces (the 16:02 Hidden Lugi run read as "3,740 items": its Abyss Points and stones);

        // gear is counted apart from the loot's pieces, so a run says how many it brought (GearRow; 2026-11-10, Fire Temple's 19)

        var (gearN, other) = r.Pieces(_items.IsGear, IsCurrency, withUnknown: true);

        int pcs = other + r.UnknownItems;

        var gearText = gearN > 0 ? L.F("{0} gear", gearN) : "";

        if (pcs == 0) return gearN > 0 ? gearText : r.RewardsNotRead ? L.T("rewards not read") : L.T("Kinah only");

        return gearN > 0 ? L.F("{0} · {1}", L.F(pcs == 1 ? "{0} piece" : "{0} pieces", pcs), gearText) : L.F(pcs == 1 ? "{0} piece" : "{0} pieces", pcs);

    }



    /// <summary>Why a run is left out, in three words: "5 runs merged", "Kinah not read", "Rewards not read", "Not a run"; "" when it counts.</summary>

    static string FlagReason(InstanceRun r, double medianSecs)

    {

        if (r.Suspect == "looks like several runs")

        {

            int k = medianSecs > 0 ? (int)Math.Round(r.Seconds / medianSecs) : 0;

            return k >= 2 ? L.F("{0} runs merged", k) : L.T("Several runs merged");

        }

        if (r.Suspect == "not a run") return L.T("Not a run");

        if (r.Suspect.Length > 0) return char.ToUpperInvariant(r.Suspect[0]) + string.Join(' ', r.Suspect.Split(' ').Take(3))[1..];

        if (r.RewardsNotRead) return L.T("Rewards not read");

        if (r.KinahNotRead || r.OldUnread) return L.T("Kinah not read");

        // a partly read run counts with what was read (2026-11-01): no flag, only its "unnamed" count

        return "";

    }



    /// <summary>A currency (Abyss Points, Enhance Stone, a token): an amount, never a piece.</summary>

    bool IsCurrency(long id) => _items.Get(id)?.Category == "Currency";



    /* ---------------- loot ---------------- */



    /// <summary>

    /// The loot of the counted runs: an inventory row of the best of it (the Kinah first, then materials by value, gear by

    /// grade, currencies), then three folded groups: Materials (with their value), Gear (with its value: gear binds on equip,

    /// not on the drop; Steven, 2026-11-17), and Not named yet.

    /// </summary>

    FrameworkElement LootSection(string zone, List<InstanceRun> counted, Action redraw, bool foldable)

    {

        int n = counted.Count;

        var mats = new Dictionary<long, (int Count, int Runs, long Value, bool Priced)>(); var gear = new Dictionary<long, (int Count, int Bound, long Value, bool Priced)>(); int unread = 0, unknownGear = 0;

        // currencies (Abyss Points, Enhance Stone, tokens) are amounts, not pieces: a group of their own

        var curr = new Dictionary<long, long>();

        long kinah = 0;

        foreach (var r in counted)

        {

            kinah += r.Kinah;

            unknownGear += r.UnknownGear;

            foreach (var (id, c) in r.Currencies(IsCurrency)) curr[id] = curr.GetValueOrDefault(id) + c;

            foreach (var (id, c) in r.Items.Where(x => x.Value > 0))

            {

                if (IsCurrency(id)) continue;

                // bound by its own id (a reward table's bound copy): counted, no value

                var p = _items.BoundId(id) ? null : PriceBook.Price(_items.NameOf(id));

                if (_items.IsGear(id))

                {

                    var g = gear.GetValueOrDefault(id);

                    gear[id] = (g.Count + c, g.Bound + (_items.BoundId(id) ? c : 0), g.Value + (p is long gp ? (long)Math.Round(gp * c * PriceBook.SellerKeeps) : 0), g.Priced || p != null);

                    continue;

                }

                var o = mats.GetValueOrDefault(id);

                mats[id] = (o.Count + c, o.Runs, o.Value + (p is long pp ? (long)Math.Round(pp * c * PriceBook.SellerKeeps) : 0), o.Priced || p != null || _items.BoundId(id));

            }

            foreach (var (id, c) in r.BoundItems.Where(x => x.Value > 0))

            {

                if (IsCurrency(id)) continue;

                if (_items.IsGear(id)) { var g = gear.GetValueOrDefault(id); gear[id] = (g.Count + c, g.Bound + c, g.Value, g.Priced); continue; }

                var o = mats.GetValueOrDefault(id);

                mats[id] = (o.Count + c, o.Runs, o.Value, o.Priced);

            }

            foreach (var id in r.Items.Where(x => x.Value > 0).Select(x => x.Key).Concat(r.BoundItems.Where(x => x.Value > 0).Select(x => x.Key)).Distinct().Where(id => !_items.IsGear(id) && !IsCurrency(id)))

                mats[id] = mats[id] with { Runs = mats[id].Runs + 1 };

            unread += r.SlotsUnread;

        }

        var sec = new StackPanel { Margin = new Thickness(20, 8, 20, 18) };

        var head = PSection(L.T("LOOT"), L.T(n == 1 ? "from the run here" : "from the runs here"));

        if (foldable) { head.Cursor = Cursors.Hand; head.Background = Brushes.Transparent; head.MouseLeftButtonUp += (_, _) => { _runsOpen.Remove(zone + "|loot"); redraw(); }; head.ToolTip = L.T("Fold the loot"); }

        sec.Children.Add(head);



        // the inventory row, nine slots at most: the Kinah, the most valuable materials (five at most), the best gear, then

        // whatever is left (more materials, the currencies)

        var pick = new List<FrameworkElement>();

        if (kinah > 0) pick.Add(WithBadge(CoinTile(46), CountBadge(kinah), L.F("Kinah: {0} ({1})", Fk(kinah), Amounts.Full(kinah))));

        var matSlots = mats.OrderByDescending(x => x.Value.Value).ThenByDescending(x => x.Value.Count)

            .Select(x => Tip(CkIcon(_items.NameOf(x.Key), 46, FrameOf(x.Key), badge: CountBadge(x.Value.Count)), _items.NameOf(x.Key) + (x.Value.Value > 0 ? $": {Fk(x.Value.Value)} {CutT}" : ""))).ToList();

        var currSlots = curr.OrderByDescending(x => x.Value)

            .Select(x => Tip(CkIcon(_items.NameOf(x.Key), 46, FrameOf(x.Key), badge: CountBadge(x.Value)), _items.NameOf(x.Key))).ToList();

        // gear has no slot of its own in the row: its group below says each piece and what it sells for

        pick.AddRange(matSlots.Concat(currSlots).Take(Math.Max(0, 9 - pick.Count)));

        if (pick.Count > 0)

        {

            var inv = new WrapPanel { Margin = new Thickness(0, 2, 0, 12) };

            foreach (var sl in pick) { sl.Margin = new Thickness(0, 0, 14, 8); inv.Children.Add(sl); }

            sec.Children.Add(inv);

        }



        if (mats.Count > 0)

        {

            long mv = mats.Values.Sum(x => x.Value);

            var sum = new List<Inline> { PR(L.F(mats.Count == 1 ? "{0} kind" : "{0} kinds", mats.Count), "Muted") };

            sum.Add(PR(" · ", "Faint"));

            if (mv > 0) { var v = PR(Fk(mv), "Gold"); v.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont"); sum.Add(v); sum.Add(PR(" " + CutT, "Muted")); }

            else sum.Add(PR(L.T("no prices yet"), "Faint"));

            sec.Children.Add(RunsGroup(zone, "Materials", sum, () =>

            {

                var sp = new StackPanel();

                foreach (var (id, x) in mats.OrderByDescending(x => x.Value.Value).ThenByDescending(x => x.Value.Count))

                    sp.Children.Add(RunsItem(_items.NameOf(id), x.Count, L.F("in {0} of {1} runs", x.Runs, n), x.Value > 0 ? Fk(x.Value) : "", x.Value > 0 ? "" : L.T(x.Priced ? "bound" : "no price yet")));

                return sp;

            }, redraw));

        }

        if (curr.Count > 0)

        {

            sec.Children.Add(RunsGroup(zone, "Currencies", new List<Inline> { PR(L.F(curr.Count == 1 ? "{0} kind" : "{0} kinds", curr.Count), "Muted") }, () =>

            {

                var sp = new StackPanel();

                foreach (var (id, c) in curr.OrderByDescending(x => x.Value))

                    sp.Children.Add(RunsItem(_items.NameOf(id), (int)Math.Min(c, int.MaxValue), "", "", ""));

                return sp;

            }, redraw));

        }

        if (gear.Count > 0 || unknownGear > 0)

        {

            // apart from the loot, a count per piece and what it sells for (GearRow): gear binds on equip, so a drop is tradable

            int pieces = gear.Values.Sum(x => x.Count) + unknownGear;

            long gv = gear.Values.Sum(x => x.Value); int gb = gear.Values.Sum(x => x.Bound);

            var sum = new List<Inline> { PR(L.F(pieces == 1 ? "{0} piece" : "{0} pieces", pieces), "Muted"), PR(" · ", "Faint") };

            if (gv > 0) { var v = PR(Fk(gv), "Gold"); v.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont"); sum.Add(v); sum.Add(PR(" " + CutT, "Muted")); }

            else sum.Add(PR(gb >= pieces ? L.T("bound, no value") : L.T("no prices yet"), "Faint"));

            if (gb > 0 && gb < pieces) sum.Add(PR(L.F(" · {0} bound", gb), "Faint"));

            sec.Children.Add(RunsGroup(zone, "Gear", sum, () =>

            {

                var sp = new StackPanel();

                foreach (var (id, x) in gear.OrderByDescending(x => x.Value.Value).ThenByDescending(x => GradeRank(_items.Get(x.Key)?.Grade ?? "")).ThenByDescending(x => x.Value.Count))

                    sp.Children.Add(RunsItem(_items.NameOf(id), x.Count, x.Bound > 0 && x.Bound < x.Count ? L.F("{0} bound", x.Bound) : "", x.Value > 0 ? Fk(x.Value) : "", x.Value > 0 ? "" : x.Bound >= x.Count ? L.T("bound") : L.T("no price yet")));

                // a piece whose icon two items share: gear all the same, its name not known

                if (unknownGear > 0) sp.Children.Add(RunsItem(L.T("Unknown gear"), unknownGear, L.T("its icon is shared by two items"), "", "", unknown: true));

                return sp;

            }, redraw));

        }

        if (unread > 0)

        {

            sec.Children.Add(RunsGroup(zone, "Not named yet", new List<Inline> { PR(L.F(unread == 1 ? "{0:N0} slot seen, not named" : "{0:N0} slots seen, not named", unread), "Faint") }, () =>

            {

                var sp = new StackPanel();

                var note = PT(L.T("Slots on the reward screens the tracker saw but couldn't name. They aren't guessed, and they aren't in the value."), "Faint", 12);

                note.TextWrapping = TextWrapping.Wrap; note.TextTrimming = TextTrimming.None; note.Margin = new Thickness(0, 8, 0, 4);

                sp.Children.Add(note);

                sp.Children.Add(RunsItem(L.T("Unknown item"), unread, "", "", "", unknown: true));

                return sp;

            }, redraw));

        }

        if (mats.Count + curr.Count + gear.Count + unknownGear + unread == 0 && kinah == 0)

            sec.Children.Add(PT(L.T(n == 0 ? "Nothing counted yet." : "Nothing named on the reward screens yet."), "Faint", 12.5));

        return sec;

    }



    /// <summary>An item's grade colour for its slot frame; the plain frame for common items.</summary>

    Color FrameOf(long id) => _items.Get(id)?.Grade is { Length: > 0 } g && g != "Common" ? GradeColor(g) : CkFrame;



    /// <summary>A stack count for a slot's badge: "14", "140", "6.01M", "40K".</summary>

    static string CountBadge(long c) => c < 1000 ? c.ToString("N0", CultureInfo.InvariantCulture) : Fk(c);



    static FrameworkElement Tip(FrameworkElement e, string tip) { e.ToolTip = tip; ToolTipService.SetInitialShowDelay(e, 250); return e; }



    /// <summary>A tile with a count badge at its bottom right (the coin has no icon of its own to carry one).</summary>

    static FrameworkElement WithBadge(FrameworkElement tile, string badge, string tip)

    {

        var g = new Grid { Width = 52, Height = 52, ToolTip = tip };

        tile.HorizontalAlignment = HorizontalAlignment.Left; tile.VerticalAlignment = VerticalAlignment.Top;

        g.Children.Add(tile);

        g.Children.Add(new Border

        {

            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 0, 5, 1),

            Background = Ck(CkSlot), BorderBrush = Ck(CkFrame), BorderThickness = new Thickness(1),

            Child = new TextBlock { Text = badge, FontSize = 11, FontWeight = FontWeights.Medium, Foreground = Brushes.White },

        });

        return g;

    }



    // the group a click just opened, for its one move (RunsGroup)

    string? _runsMoved;



    /// <summary>A folded group under Loot: one line (name, its summary) until a click opens it; it opens and folds smoothly.</summary>

    FrameworkElement RunsGroup(string zone, string name, List<Inline> summary, Func<FrameworkElement> content, Action redraw)

    {

        var key = zone + "|" + name;

        bool open = _runsOpen.Contains(key);

        var sp = new StackPanel();

        var box = new Border { Child = sp, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 8) };

        box.SetResourceReference(Border.BorderBrushProperty, open ? "LineStrong" : "Line");

        box.SetResourceReference(Border.BackgroundProperty, "Card2");

        var head = new Grid { Height = 42, Margin = new Thickness(14, 0, 14, 0), Background = Brushes.Transparent, Cursor = Cursors.Hand };

        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        head.ColumnDefinitions.Add(new ColumnDefinition());

        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chev = new Path

        {

            Data = Geometry.Parse("M0,0 L4,4 L0,8"), StrokeThickness = 1.5, Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center,

            RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform(open ? 90 : 0),

        };

        chev.SetResourceReference(Shape.StrokeProperty, open ? "Link" : "Faint");

        // the group a click just opened: drawn open, it opens (Motion.Open) as its chevron turns

        bool justOpened = open && _runsMoved == key;

        if (justOpened) { _runsMoved = null; Motion.Turn(chev, 0, 90); }

        head.Children.Add(chev);

        var nm = PT(L.T(name), "Ink", 13.5, FontWeights.Normal); nm.Margin = new Thickness(12, 0, 0, 0); Grid.SetColumn(nm, 1); head.Children.Add(nm);

        var sum = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center }; sum.Inlines.AddRange(summary); Grid.SetColumn(sum, 2); head.Children.Add(sum);

        head.MouseEnter += (_, _) => head.SetResourceReference(Panel.BackgroundProperty, "HoverTint");

        head.MouseLeave += (_, _) => head.Background = Brushes.Transparent;

        Border? inner = null;

        head.MouseLeftButtonUp += (_, _) =>

        {

            if (inner != null && Motion.Playing(inner)) return;

            // folding: the body folds away and the chevron turns back, then the card is drawn folded

            if (open && inner != null && Motion.On) { Motion.Turn(chev, 90, 0); Motion.Close(inner, () => { _runsOpen.Remove(key); redraw(); }); return; }

            if (!_runsOpen.Remove(key)) { _runsOpen.Add(key); _runsMoved = key; }

            redraw();

        };

        sp.Children.Add(head);

        if (open)

        {

            inner = new Border { Child = content(), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(14, 2, 14, 10) };

            inner.SetResourceReference(Border.BorderBrushProperty, "Line");

            sp.Children.Add(inner);

            if (justOpened) Motion.Open(inner);

        }

        return box;

    }



    /// <summary>An item in a group: its icon with the count, its name (and, for materials, in how many runs it came), its value.</summary>

    FrameworkElement RunsItem(string name, int count, string sub, string value, string noValue, bool unknown = false)

    {

        var g = new Grid { Margin = new Thickness(0, 6, 0, 6) };

        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });

        g.ColumnDefinitions.Add(new ColumnDefinition());

        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon;

        if (unknown)

        {

            var box = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), BorderBrush = Ck(CkFrame, 200), Background = Ck(Color.FromRgb(0x19, 0x1B, 0x22)),

                Child = new TextBlock { Text = "?", FontSize = 13, FontWeight = FontWeights.Medium, Foreground = Ck(CkMuted), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };

            var wrap = new Grid { Width = 40, Height = 40 }; box.HorizontalAlignment = HorizontalAlignment.Left; box.VerticalAlignment = VerticalAlignment.Top; wrap.Children.Add(box);

            wrap.Children.Add(new Border { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(8), Padding = new Thickness(5, 0, 5, 1),

                Background = Ck(CkSlot), BorderBrush = Ck(CkFrame), BorderThickness = new Thickness(1), Child = new TextBlock { Text = count.ToString("N0"), FontSize = 11.5, FontWeight = FontWeights.Medium, Foreground = Brushes.White } });

            icon = wrap;

        }

        else icon = CkIcon(name, 34, FrameOf(_items.IdOf(name)), badge: count.ToString("N0"));

        icon.VerticalAlignment = VerticalAlignment.Center;

        g.Children.Add(icon);

        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };

        names.Children.Add(PT(name, "Ink", 13.5, FontWeights.Normal));

        if (sub.Length > 0) { var s = PT(sub, "Faint", 12); s.Margin = new Thickness(0, 1, 0, 0); names.Children.Add(s); }

        Grid.SetColumn(names, 1); g.Children.Add(names);

        var v = value.Length > 0 ? PT(value, "Gold", 13, null, "MonoFont") : PT(noValue, "Faint", 12.5);

        v.HorizontalAlignment = HorizontalAlignment.Right; Grid.SetColumn(v, 2); g.Children.Add(v);

        return g;

    }



    /// <summary>

    /// A wrong run, removed on the player's say (Steven, 2026-10-23): it leaves the list and won't be sent to the site. It

    /// goes from the list at once, with Undo; it leaves the history file when the bar goes (Ui/MainWindow.Undo.cs).

    /// </summary>

    void RemoveRun(InstanceRun r, Action redraw)

    {

        if (_watcher.Chat?.Instances is not { } il || _demoInst != null) return;

        var key = RunKey(r.Start, r.Zone); var start = r.Start; var zone = r.Zone;

        _ = Offer("run", L.F("Removed: {0}, {1}", zone, DayHm(start.ToLocalTime())),

            apply: () => { _hiddenRuns.Add(key); _fixOpen = null; redraw(); },

            undo: () => { _hiddenRuns.Remove(key); ShowInstances(); },

            commit: () =>

            {

                _hiddenRuns.Remove(key);

                if (il.Remove(start, zone)) Say(L.F("Removed: {0}, {1}. A copy is kept aside in instances.removed.jsonl.", zone, DayHm(start.ToLocalTime())), "Good");

                ShowInstances();

                return Task.CompletedTask;

            });

    }



    static double Median(IEnumerable<double> xs)

    {

        var l = xs.OrderBy(x => x).ToList();

        if (l.Count == 0) return 0;

        return l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;

    }



    /* ---------------- layout renders ---------------- */



    /// <summary>

    /// Sample runs for a layout render: eleven Urugugu Canyon expeditions (nine counted, one that is five runs saved as one,

    /// one whose Kinah wasn't read) and three Shugo Festival events (one partly read), written to a scratch folder and loaded

    /// the way the tracker loads its own, so the flags come from the same rules. Never the player's runs. Example figures.

    /// </summary>

    InstanceLog DemoRuns()

    {

        PriceBook.SetBoard(DemoBoard());

        var today = DateTime.Today; var yday = today.AddDays(-1); var before = today.AddDays(-2);

        var runs = new List<InstanceRun>();

        // the runs themselves are SampleRun's (Ui/MainWindow.UiStates.cs), shared with the states a review sweep renders

        void Run(DateTime startLocal, int secs, long kinah, (string Name, int N)[] items, string[]? gearNames = null, bool kinahNotRead = false, int unread = 0, string zone = "Urugugu Canyon", string kind = "Expedition", bool partly = false)

            => runs.Add(SampleRun(startLocal, secs, kinah, items, gearNames, kinahNotRead, unread, zone, kind, partly));

        const string A = "Amplify Stone Fragment (Unique)", S = "Spiritstone Powder", R = "Artisan's Ultimate Refining Stone", P = "Sapphire Powder", M = "Magic Crystal", D = "Diamond Powder";

        Run(before.AddHours(18).AddMinutes(2), 7 * 60 + 41, 512_000, new[] { (S, 18), (P, 9), (M, 6) }, new[] { "Elder Breastplate", "Defender Breastplate" });

        Run(before.AddHours(18).AddMinutes(14), 6 * 60 + 55, 548_300, new[] { (A, 6), (S, 21), (M, 5) }, new[] { "Illusion Breastplate" }, unread: 1);

        Run(before.AddHours(18).AddMinutes(26), 8 * 60 + 12, 590_000, new[] { (S, 19), (P, 8), (D, 6) }, new[] { "Temple Guardian Breastplate", "Pragmatist Breastplate" });

        Run(before.AddHours(18).AddMinutes(39), 7 * 60 + 5, 476_800, new[] { (A, 5), (P, 9), (M, 7) }, new[] { "Elder Breastplate" }, unread: 1);

        Run(before.AddHours(19).AddMinutes(51), 7 * 60 + 30, 621_000, new[] { (S, 20), (R, 1), (P, 10) }, new[] { "Destruction Breastplate", "Relic Collector Breastplate" });

        Run(yday.AddHours(16).AddMinutes(58), 6 * 60 + 40, 534_500, new[] { (A, 7), (S, 22), (M, 6), (D, 6) }, new[] { "Illusion Breastplate" });

        Run(yday.AddHours(17).AddMinutes(20), 8 * 60 + 2, 557_900, new[] { (S, 20), (P, 8), (M, 6) }, new[] { "Whispering Oblivion Breastplate" });

        Run(yday.AddHours(17).AddMinutes(48), 8 * 60 + 27, 0, new[] { (S, 17), (P, 6) }, new[] { "Elder Breastplate" }, kinahNotRead: true);

        Run(yday.AddHours(18).AddMinutes(26), 37 * 60 + 4, 3_390_000, new[] { (A, 22), (S, 90), (P, 41), (M, 30) }, new[] { "Defender Breastplate", "Elder Breastplate", "Illusion Breastplate", "Pragmatist Breastplate", "Temple Guardian Breastplate" });

        Run(yday.AddHours(19).AddMinutes(45), 9 * 60 + 2, 702_000, new[] { (S, 20), (P, 10), (M, 8) }, new[] { "Elder Breastplate" });

        Run(today.AddHours(14).AddMinutes(7), 5 * 60 + 48, 603_500, new[] { (A, 7), (P, 10), (M, 7) }, new[] { "Temple Guardian Breastplate", "Defender Breastplate" });

        // three Shugo Festival events: no Kinah (their cards give items and currencies), one partly read

        const string Od = "Odyle", Fo = "Fine Odyle", Rs = "Refining Stone";

        Run(today.AddHours(11).AddMinutes(2), 4 * 60 + 51, 0, new[] { (Rs, 6), (Od, 8), (Fo, 1) }, zone: "Shugo Festival", kind: "Event");

        Run(today.AddHours(12).AddMinutes(2), 3 * 60 + 58, 0, new[] { (Rs, 6), (Od, 5), (Fo, 2) }, zone: "Shugo Festival", kind: "Event", unread: 4, partly: true);

        Run(today.AddHours(13).AddMinutes(2), 5 * 60 + 4, 0, new[] { (Rs, 6), (Od, 8), (Fo, 1) }, zone: "Shugo Festival", kind: "Event");

        _demoLive = "Urugugu Canyon";

        return LoadSampleRuns(runs, "KinahLedger-demo-runs");

    }



    /// <summary>

    /// ui-shot --events --mine: the Events page drawn from this PC's own runs, so a layout can be checked against real data

    /// without driving the window. The run log is read from a copy in a scratch folder: the loading pass can note and repair

    /// records, and the tracker running beside this render owns the real file. Nothing is tracked, saved or sent.

    /// </summary>

    public void ShowMineRuns()

    {

        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "KinahLedger-mine-runs");

        Directory.CreateDirectory(dir);

        var src = System.IO.Path.Combine(Characters.DataDir, "instances.jsonl");

        if (File.Exists(src)) File.Copy(src, System.IO.Path.Combine(dir, "instances.jsonl"), overwrite: true);

        var keep = CrashLog.DirOverride;

        InstanceLog log;

        try

        {

            CrashLog.DirOverride = dir;

            log = new InstanceLog();

            log.UseNames(_items);

        }

        finally { CrashLog.DirOverride = keep; }

        _demoInst = log; _demoLive = log.InProgress;

        SetWelcome(false);   // a render starts from a new install's prefs, which would show the first-run screen

        ShowPart("Events", byHand: false); SetTrackingUi(false);

    }



    /// <summary>The Runs card alone for a layout render: as it opens, and with Materials open (ui-runs-card.png, ui-runs-card-materials.png).</summary>

    internal void ShotRunsCards(string dir)

    {

        var log = _demoInst ?? DemoRuns();

        var all = log.Snapshot();

        var runs = all.Where(r => r.Zone == "Urugugu Canyon").ToList();

        if (runs.Count == 0) return;

        void Save(string file)

        {

            var card = BuildRunsCard("Urugugu Canyon", runs, true, PlaceCardWidth, () => { }, withNow: true);

            card.Margin = new Thickness(10);

            var frame = new Border { Child = card, Padding = new Thickness(12) };   // the page under the card, in the look

            frame.SetResourceReference(Border.BackgroundProperty, "Bg");

            IconCache.Drain(TimeSpan.FromSeconds(8));

            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            SaveCard(frame, System.IO.Path.Combine(dir, file));

        }

        _runsOpen.Clear();

        var fix = _fixOpen; _fixOpen = null;

        Save("ui-runs-card.png");

        _runsOpen.Add("Urugugu Canyon|Materials");

        Save("ui-runs-card-materials.png");

        _runsOpen.Clear();

        // the merged record's fix sheet open: Split at the reward screens, Keep as one, Remove

        _fixOpen = fix;

        if (_fixOpen != null) Save("ui-runs-card-fix.png");

        // a place not being run: its loot folded to one line (ui-runs-card-event.png, the Shugo Festival sample)

        var ev = all.Where(r => r.Zone == "Shugo Festival").ToList();

        if (ev.Count > 0)

        {

            var keepFix = _fixOpen; _fixOpen = null;

            var card = BuildRunsCard("Shugo Festival", ev, false, PlaceCardWidth, () => { }, withNow: false);

            card.Margin = new Thickness(10);

            var frame = new Border { Child = card, Padding = new Thickness(12) };

            frame.SetResourceReference(Border.BackgroundProperty, "Bg");

            IconCache.Drain(TimeSpan.FromSeconds(8));

            Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            SaveCard(frame, System.IO.Path.Combine(dir, "ui-runs-card-event.png"));

            _fixOpen = keepFix;

        }

    }

}

