using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using KinahLedger.Parser;
using KinahLedger.Session;
using static KinahLedger.Ui.HudKit;

namespace KinahLedger.Ui;

/// <summary>
/// A look that draws the timers due and the fight itself (the Capsule, the Meter, the Float), in place of the window's
/// timer line and Parser section stacked above the Kinah line (Ui/HudWindow.Timers.cs, Ui/HudWindow.Parser.cs).
/// </summary>
public interface IHudStackLook
{
    /// <summary>The watched timers due within the minutes set, soonest first; none hides them.</summary>
    void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now);
    /// <summary>The Parser's record under way or just ended, or null to put the fight away.</summary>
    void ShowFight(Encounter? e, DateTime now);
}

/// <summary>A look whose fight goes above it, in the window's own slot that grows upward (Auto): the panel to show, or null for none.</summary>
public interface IHudFightAbove
{
    FrameworkElement? FightAbove(Encounter? e, DateTime now);
}

/// <summary>
/// The three looks of the overlay's design pass (2026-11-14, Steven of the three redesigns: "I love all of them can we
/// just make them options for people in the settings"), picked in Options › In game › Panel look. Their shared parts:
/// the figures from the window's values, the ring of your best, a fight's member rows.
/// </summary>
abstract partial class HudStackLook : IHudLook, IHudStackLook
{
    public bool Still { get; set; }
    public abstract FrameworkElement Root { get; }
    public virtual Thickness Inset => new(0);
    public virtual double Corner => HudGlass.Radius;
    public abstract void SetOpacity(double opacity);
    public abstract void Update(IReadOnlyDictionary<string, string> values);
    public abstract void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now);
    public abstract void ShowFight(Encounter? e, DateTime now);

    protected string _acc = "";
    protected bool _accCheck;

    /// <summary>
    /// In a dungeon the meter replaces the Kinah line (Steven, 2026-11-14: "the parser should REPLACE the kinah tracker and that
    /// should be hidden during expeditions"): the look hides its Kinah figures, and a timer due moves into the meter so no
    /// alert is lost. Off again when the player leaves the instance.
    /// </summary>
    public virtual void HideKinah(bool on) => KinahHidden = on;
    protected bool KinahHidden;

    /// <summary>
    /// The meter's width at 100% (Steven, 2026-11-14: "maybe an option to make it wider?"): one figure for every look and
    /// the separate overlay, set by dragging the meter's left or right edge or by Settings › In game › Parser › Width.
    /// The rows and names stretch with it; the figures stay right-aligned.
    /// </summary>
    public static double FightWidth { get => _fightWidth; set => _fightWidth = Math.Round(Math.Clamp(double.IsFinite(value) ? value : FightWidthDefault, FightWidthMin, FightWidthMax)); }
    static double _fightWidth = FightWidthDefault;
    public const double FightWidthDefault = KinahLedger.Parser.ParserPrefs.DefaultWidth, FightWidthMin = 300, FightWidthMax = 640;

    /// <summary>The fight's frame whose left and right edges widen it, or null while no fight shows.</summary>
    public virtual FrameworkElement? FightFrame => null;

    /// <summary>The fight drawn again at <see cref="FightWidth"/>.</summary>
    public virtual void ApplyWidth() { }
    protected Encounter? _lastFight;
    protected DateTime _lastNow;
    /// <summary>This look's own place for the boss HP's red chunk (Motion.HpGhost).</summary>
    protected readonly string _hpPlace = Motion.HpPlace();
    public void SetAccuracy(string? text, bool toCheck) { _acc = text ?? ""; _accCheck = toCheck; }

    /// <summary>A meter's figure (DPS, a share, a clock): tabular digits, so a figure that changes as hits land never shifts its column.</summary>
    protected static TextBlock Num(string s, double size, Brush fg, FontWeight? w = null)
    {
        var t = Tx(s, size, fg, w);
        System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        return t;
    }

    /// <summary>The line a dungeon's ready card shows where the members will be.</summary>
    protected const string ReadyLine = "Waiting for the first pull";

    /// <summary>A dungeon's ready card with a party formed (two or more members): the rows go under the ready line.</summary>
    internal static bool PartyWaiting(Encounter e) => e.Waiting && e.Roster.Count(f => !f.Other) >= 2;

    protected static TextBlock Tx(string s, double size, Brush fg, FontWeight? w = null) => new()
    {
        Text = s, FontSize = size, Foreground = fg, FontWeight = w ?? FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>A figure and its word: "1.27M /h", the word a third smaller and muted.</summary>
    protected static StackPanel Fig(string big, string unit, Brush fg, double size)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var t = Tx(big, size, fg, FontWeights.Bold);
        System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        sp.Children.Add(t);
        if (unit.Length > 0) { var u = Tx(unit, Math.Round(size * 0.68, 1), Muted, FontWeights.Medium); u.Margin = new Thickness(4, Math.Round(size * 0.18), 0, 0); sp.Children.Add(u); }
        return sp;
    }

    protected static Border Rule(double h = 14, double m = 10) => new() { Width = 1, Height = h, Background = B(0xFFFFFF, .12), Margin = new Thickness(m, 0, m, 0), VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The ring of your best here: a fine gold arc (mint once beaten) on a faint track, the share inside.</summary>
    protected static Grid BestRing(double size, double stroke, double share, bool beat, double fontSize)
    {
        var g = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        g.Children.Add(new Ellipse { Width = size - stroke, Height = size - stroke, StrokeThickness = stroke, Stroke = B(0xFFFFFF, .10), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        var tone = beat ? Mint : Gold;
        double s = Math.Clamp(share, 0, 1);
        if (s >= 0.999) g.Children.Add(new Ellipse { Width = size - stroke, Height = size - stroke, StrokeThickness = stroke, Stroke = tone, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        else if (s > 0.004)
        {
            double c = size / 2, r = (size - stroke) / 2, a = 2 * Math.PI * s;
            var fig = new PathFigure { StartPoint = new Point(c, c - r) };
            fig.Segments.Add(new ArcSegment(new Point(c + r * Math.Sin(a), c - r * Math.Cos(a)), new Size(r, r), 0, a > Math.PI, SweepDirection.Clockwise, true));
            var geo = new PathGeometry(); geo.Figures.Add(fig); geo.Freeze();
            g.Children.Add(new System.Windows.Shapes.Path { Data = geo, Stroke = tone, StrokeThickness = stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
        }
        var t = Tx(beat ? "★" : $"{Math.Round(s * 100):0}", fontSize, Ink, FontWeights.Bold); t.HorizontalAlignment = HorizontalAlignment.Center; t.TextTrimming = TextTrimming.None;
        g.Children.Add(t);
        return g;
    }

    /// <summary>A thin bar on a faint track, <paramref name="share"/> of its width.</summary>
    protected static Grid Bar(double share, Brush fill, double h, Thickness m)
    {
        var g = new Grid { Height = h, Margin = m };
        g.Children.Add(new Border { Background = HudGlass.Track, CornerRadius = new CornerRadius(h / 2) });
        var f = new Border { Background = fill, CornerRadius = new CornerRadius(h / 2), HorizontalAlignment = HorizontalAlignment.Left };
        double frac = Math.Clamp(double.IsFinite(share) ? share : 0, 0, 1);
        g.SizeChanged += (_, _) => f.Width = frac <= 0 ? 0 : Math.Max(h, g.ActualWidth * frac);
        g.Children.Add(f);
        return g;
    }

    /// <summary>The glass round a part: the fill, the inner edge, the dark outer hairline (Ui/HudGlass.cs).</summary>
    protected static (Border Ring, Border Frame) Glass(UIElement child, Thickness pad, double radius)
    {
        var frame = new Border { Child = child, Padding = pad };
        HudGlass.Apply(frame, 0.94, new CornerRadius(radius));
        frame.BorderBrush = GlassEdge;
        return (HudGlass.Ring(frame, new CornerRadius(radius)), frame);
    }

    /// <summary>The glass's own edge, whatever variant the design pass's switch is on.</summary>
    protected static readonly Brush GlassEdge = MakeEdge();
    static Brush MakeEdge()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF), 0));
        b.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 1));
        b.Freeze();
        return b;
    }

    // ---- the window's values

    /// <param name="Abyss">In the Abyss (HudKit.Abyss): Rate is the Abyss Points hour and Total the points so far, then Stats (kills, deaths, Kinah) and the points' art (Icon).</param>
    protected sealed record Figures(bool Counted, bool Warm, string Rate, string Total, double Share, string ToBest, bool Beat, string Zone, string Clock, string Note, Brush NoteTone,
        bool Abyss, IReadOnlyList<(string Figure, string Word, Brush Tone)> Stats, string Icon, string Idle = "", string? StatsTip = null, bool Today = false)
    {
        /// <summary>A sign of the figures, for a look's redraw check.</summary>
        public string Sig => $"{Counted}|{Today}|{Warm}|{Rate}|{Total}|{Math.Round(Share, 2)}|{Beat}|{Note}|{Abyss}|{string.Join(",", Stats.Select(s => s.Figure + s.Word))}|{StatsTip}|{Icon}|{(Counted && Rate.Length > 0 ? "" : Idle)}";
        /// <summary>The hour's colour: gold for Kinah, ink for Abyss Points.</summary>
        public Brush Tone => Abyss ? Ink : Gold;
        /// <summary>The hour's word: "/h", or "AP/h" for Abyss Points; none while it warms up.</summary>
        public string Unit => Warm ? "" : Abyss ? L.T("AP/h") : L.T("/h");
        /// <summary>The session's word: "session", "today" for today's figures before the first count, or "AP" for the points so far.</summary>
        public string TotalWord => Abyss ? "AP" : Today ? L.T("today") : L.T("session");
    }

    /// <summary>The Abyss's stats as one small line ("9 PvP · 2 deaths · 266.5K Kinah"), figures in their colour, words muted.</summary>
    protected static TextBlock StatsLine(Figures f, double size)
    {
        var t = Tx("", size, Muted, FontWeights.SemiBold);
        if (f.StatsTip != null) t.ToolTip = f.StatsTip;   // the PvP kills' assists, on the hover
        foreach (var (fig, word, tone) in f.Stats)
        {
            if (t.Inlines.Count > 0) t.Inlines.Add(new System.Windows.Documents.Run("  ·  ") { Foreground = Faint });
            t.Inlines.Add(new System.Windows.Documents.Run(fig) { Foreground = tone, FontWeight = FontWeights.Bold });
            t.Inlines.Add(new System.Windows.Documents.Run(" " + word));
        }
        return t;
    }

    protected Figures Read(IReadOnlyDictionary<string, string> v)
    {
        _values = v;
        string V(string k) => v.TryGetValue(k, out var s) ? s : "";
        var (run, clock) = Time(V("time"));
        bool counted = run || V("total") is not ("" or "0") || Picks(v).Count > 0;
        var (share, words, beat) = Chase(v);
        bool abyss = Abyss(v);
        // before this count's first figure, the whole Buddy with today's figures (Steven, 2026-11-21); the idle line only with none today
        bool today = !counted && !abyss && V("todayTotal").Length > 0 && V("todayRate").Length > 0;
        if (abyss) { share = -1; words = ""; }   // the ring of your best is a Kinah hour's: not beside the points
        string note; Brush tone;
        if (V("paused").Length > 0) { note = V("paused"); tone = Warn; }
        else if (V("flash").Length > 0) { note = V("flash"); tone = Ink; }
        else if (V("notice").Length > 0) { note = V("notice"); tone = Gold; }
        else if (V("flag").Length > 0) { note = V("flag") + L.T(" · fix in tracker"); tone = Gold; }
        else if (_acc.Length > 0) { note = _acc; tone = _accCheck ? Warn : Mint; }
        else { note = ""; tone = Muted; }
        _idle = V("idle");
        // the note pops out for a few seconds and tucks away again, never a box left under the Buddy (Steven, 2026-11-22:
        // "these little boxes in the bottom have to go"); a pause stays said. No info line of the time, the chase or the newest
        // pickup any more: the tracker shows the first two and the pickups have their own pop-up ("just get rid of it").
        note = Gate(note, V("paused").Length > 0);
        if (today)
            return _figsNow = new Figures(true, false, V("todayRate"), V("todayTotal"), -1, "", false, V("zone"), "", note, tone, false, Array.Empty<(string, string, Brush)>(), "", _idle, null, Today: true);
        // the themes' looks show what the Classic card does in their note line when it has nothing else to say (Steven,
        // 2026-11-21: "some buddies just do not have any info at all... so tiny now"): the time counted, the chase of your
        // best and the newest pickup with its worth, each only where the look doesn't draw it already
        return _figsNow = new Figures(counted, V("warm") == "1", V("rate"), V("total"), counted ? share : -1, counted ? words : "", beat, V("zone"), counted ? clock : "", note, tone,
            abyss, abyss && counted ? AbyssStats(v) : new(), abyss ? V("abIcon") : "", _idle, abyss && counted ? AbyssTip(v) : null);
    }

    // ---- the note's pop-out

    /// <summary>How long a note shows (seconds), and how often a note still standing is said again.</summary>
    internal const double PopSeconds = 5, SayAgainEvery = 90;
    string _popKey = "";
    DateTime _popAt = DateTime.MinValue;
    bool _popSticky;

    /// <summary>
    /// The note as it shows now: a new or changed note for <see cref="PopSeconds"/>, again every <see cref="SayAgainEvery"/>
    /// while it stands, otherwise nothing. A pause (<paramref name="sticky"/>) stays. A still render (<see cref="Still"/>)
    /// shows it whole.
    /// </summary>
    string Gate(string note, bool sticky)
    {
        _popSticky = sticky;
        if (sticky || note.Length == 0 || Still) { _popKey = note; return note; }
        var now = DateTime.UtcNow;
        if (note != _popKey || (now - _popAt).TotalSeconds >= SayAgainEvery) { _popKey = note; _popAt = now; }
        return (now - _popAt).TotalSeconds >= PopSeconds ? "" : note;
    }

    /// <summary>The element a look shows its note in (shown and hidden by the look), for its pop-out; none: no motion.</summary>
    protected virtual UIElement? NoteHost => null;
    UIElement? _poppedHost;
    DateTime _poppedAt;

    /// <summary>
    /// The note's pop-out on <paramref name="host"/>: it slides in from the left and fades up, holds, and slips away by the end
    /// of its <see cref="PopSeconds"/>, picked up where it is when the look draws a new host. Opacity and a translate only (the
    /// motion rules). Not for a pause, a still render (unless held at a render's point, <paramref name="force"/>) or with motion off.
    /// </summary>
    protected void PopNote(UIElement? host, bool force = false)
    {
        if (host == null) return;
        bool moves = host.Visibility == Visibility.Visible && !_popSticky && Motion.On && (!Still || force);
        if (!moves)
        {
            if (_poppedHost == host) { Motion.Halt(host); PopAt(host, PopSeconds / 2); _poppedHost = null; }
            return;
        }
        if (!force && _poppedHost == host && _poppedAt == _popAt) return;
        _poppedHost = host; _poppedAt = _popAt;
        double from = force ? 0 : Math.Clamp((DateTime.UtcNow - _popAt).TotalSeconds, 0, PopSeconds);
        if (host.RenderTransform == null || host.RenderTransform == Transform.Identity) host.RenderTransform = new TranslateTransform();
        Motion.Play(host, (PopSeconds - from) * 1000, p => PopAt(host, from + p * (PopSeconds - from)), fps: 60);
    }

    /// <summary>The pop-out <paramref name="t"/> seconds in: in over .4 s (a slight overshoot), held, out over the last .5 s.</summary>
    static void PopAt(UIElement host, double t)
    {
        double inP = Math.Clamp(t / .42, 0, 1), outP = Math.Clamp((t - (PopSeconds - .6)) / .5, 0, 1);
        double back = 1 + 2.2 * Math.Pow(inP - 1, 3) + 1.2 * Math.Pow(inP - 1, 2);   // ease out with a small overshoot
        host.Opacity = Motion.Out(Math.Clamp(t / .3, 0, 1)) * (1 - outP * outP);
        if (host.RenderTransform is TranslateTransform tt) tt.X = -16 * (1 - back) + 10 * outP * outP;
    }

    /// <summary>A word with its first letter capital ("Today"), for a look whose labels are in title case.</summary>
    protected static string Cap1(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The window's idle line as last read (the "idle" value), for <see cref="Waiting(bool)"/>.</summary>
    string _idle = "";

    // ---- the pickup strip (Ui/HudPickStrip.cs)

    /// <summary>The window's values and their figures as last read, for the pickup strip.</summary>
    protected IReadOnlyDictionary<string, string> _values = new Dictionary<string, string>();
    protected Figures? _figsNow;
    string _stripSig = "";

    /// <summary>
    /// The Kinah line shows an hour: counting, outside the Abyss and a dungeon's meter (a fight beside the line or not). Only
    /// then the pickup strip; the idle line and the Abyss keep what they showed before it.
    /// </summary>
    protected bool Farming => _figsNow is { } f && f.Counted && f.Rate.Length > 0 && !f.Abyss && !KinahHidden;

    /// <summary>
    /// The pickup strip, the best drop and the last three always whole (Steven, 2026-11-19: "it need to show up on ALL
    /// buddies"): in <paramref name="host"/> when it fits the room the look has free there (<paramref name="room"/>, read with
    /// the hosts empty), else in <paramref name="under"/>, the look's own line for it under the figures; with no
    /// <paramref name="under"/>, in <paramref name="host"/> all the same (the look grows by the tiles). Off (Settings › Buddy ›
    /// More › Pickup icons) or not <paramref name="on"/>, both are collapsed and take no room. <paramref name="rule"/>: the
    /// look's hairline before the strip beside the figures.
    /// </summary>
    protected void PlaceStrip(Panel host, PickStrip.Look look, bool on, string roomSig, Func<double> room, bool rule = false, Panel? under = null)
    {
        on = on && PickStrip.Shown;
        var sig = on ? $"{PickStrip.Sig(_values, look)}|{roomSig}|{FightWidth}" : "";
        if (sig == _stripSig) return;
        _stripSig = sig;
        host.Children.Clear();
        host.Visibility = Visibility.Collapsed;
        if (under != null) { under.Children.Clear(); under.Visibility = Visibility.Collapsed; }
        if (!on || PickStrip.Of(_values, look) is not { } strip) return;
        var hair = rule ? Rule() : null;
        double free = room() - host.Margin.Left - host.Margin.Right - (hair == null ? 0 : hair.Width + hair.Margin.Left + hair.Margin.Right);
        if (under != null && Wants(strip) > free + .5)
        {
            under.Children.Add(strip);
            under.Visibility = Visibility.Visible;
            return;
        }
        if (hair != null) host.Children.Add(hair);
        host.Children.Add(strip);
        host.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// An element's width as it would lay out with all the room it wants, now: every part under it is measured again (a
    /// part just shown or changed only marks its parents at the next layout pass, so the element's own measure would be stale).
    /// </summary>
    protected static double Wants(UIElement e)
    {
        Dirty(e);
        e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return e.DesiredSize.Width;
        static void Dirty(DependencyObject d)
        {
            if (d is UIElement u) u.InvalidateMeasure();
            for (int i = 0, n = VisualTreeHelper.GetChildrenCount(d); i < n; i++) Dirty(VisualTreeHelper.GetChild(d, i));
        }
    }

    /// <summary>
    /// The line where the hour waits: the window's idle line (where you are and what you made there, MainWindow.HudIdleLines),
    /// else the old words. Every look of this family and the themes' call this one, ahead of HudKit's.
    /// </summary>
    protected string Waiting(bool abyss) => HudKit.Waiting(abyss, _idle);

    // ---- a fight

    protected static string Clock(TimeSpan t) => BossParser.Clock(t);
    /// <summary>The meter head's clock for a record (none on the PvP panel: Encounter.ClockText).</summary>
    protected static string Clock(Encounter e, DateTime now) => e.ClockText(now);

    protected static double Top(Encounter e) => e.TopMeasure();

    /// <summary>A member's name in their class's colour (the bar's, the emblem ring's), you marked by the gold YOU chip.</summary>
    protected static FrameworkElement MemberName(Fighter f, double size)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
        var nm = Tx(ParserRows.NameOf(f), size, f.Name.Length > 0 || f.You ? ClassArt.NameBrush(f.Class) : Muted, FontWeights.SemiBold);
        sp.Children.Add(nm);
        if (f.You) { var yc = HudGlass.YouChip(); if (yc.Child is TextBlock yt) yt.Text = L.T(yt.Text); sp.Children.Add(yc); }
        return sp;
    }

    /// <summary>"47% · 1.82M left" after a boss's name, or null when its HP isn't known or the fight is over.</summary>
    protected static TextBlock? Hp(Encounter e, double size)
    {
        if (!e.Live || e.BossHpLeft is not { } hp) return null;
        return ParserPanel.HpText(e, size, hp < .34 ? B(RecC) : Ink, Muted);
    }

    /// <summary>The fight's sign: a fight's id, its second, its damage and its HP, so each hit draws once.</summary>
    // the time to a tenth of a second: a live DPS moves as the meter's clock runs, not once a second (Steven, 2026-11-15)
    // (2026-12-10: a key of values compared, no longer a string built and compared: the meter asks up to 35 times a second)
    protected static FightKey FightSig(Encounter? e, DateTime now)
    {
        if (e == null) return default;
        long damage = 0, healing = 0, healEff = 0, healEst = 0; int deaths = 0;
        foreach (var f in e.Roster)
        {
            damage += f.Damage; deaths += f.Deaths; healEff += f.HealingEffective; healEst += f.HealingEstimated;
            if (!f.Other) healing += f.Healing;   // Encounter.GroupHealing
        }
        int prefs = (ParserRows.ExpandedPref ? 1 : 0) | (ParserRows.HealBarsPref ? 2 : 0) | (Encounter.ActiveBasis ? 4 : 0) | (Encounter.BossOnly ? 8 : 0);
        return new FightKey(e.Id, (int)(e.Duration(now).TotalSeconds * 10), e.Outcome, damage, e.BossHp, e.Roster.Count, e.Boss, deaths, prefs,
            e.BigHits is { Count: > 0 } bh ? bh[^1].Seq : null, healing, healEff, healEst, EnergyMark.Value, PbGhost.Key);
    }

    /// <summary>
    /// What <see cref="FightSig"/> says of a fight: its id, its tenth of a second, its damage, HP, members, deaths, heals, the
    /// meter's switches, the newest big hit, the Odyle Energy figure and the PB ghost's switches; default for none.
    /// </summary>
    protected readonly record struct FightKey(string Id, int Tenths, string Outcome, long Damage, long BossHp, int Count, string Boss, int Deaths, int Prefs,
        long? BigHit, long Healing, long HealEffective, long HealEstimated, int? Energy, int Ghost);

    protected static (string Text, Brush Tone)? TimerChip(IReadOnlyList<TimerBoard.Item> items, DateTime now)
    {
        var i = items.FirstOrDefault();
        if (i?.AtPc == null) return null;
        // as the badges say it (Ui/TimerBadge.cs): an event's entry open in green, "Shugo ENTER 2:41"
        var tone = TimerBadge.Of(i, now).Tone;
        return (TimerBadge.Text(i, now), tone == TimerBadge.Tone.On ? Mint : tone == TimerBadge.Tone.Soon ? Gold : Ink);
    }
}

// ================================================================ Capsule

/// <summary>
/// Capsule: one pill. The ring of your best, the hour in gold and the session (in the Abyss the points' hour, the points, the
/// kills, deaths and Kinah); the next watched timer as
/// a gold chip at the pill's end. A fight drops a slim meter under the pill: the boss, its clock, its HP as a hairline, and
/// the members with a meter in their class's colour. A notice sits under the pill in its own small line.
/// </summary>
sealed partial class HudCapsule : HudStackLook
{
    readonly ParserRows _prows = new();
    readonly StackPanel _root = new() { HorizontalAlignment = HorizontalAlignment.Left };
    readonly Border _pill, _pillFrame;
    readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _note = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(14, 4, 0, 0), Visibility = Visibility.Collapsed, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 380 };
    readonly Border _meter, _meterFrame;
    readonly StackPanel _meterBody = new();
    readonly Border _chip = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 2, 9, 3), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed };
    readonly TextBlock _chipText = new() { FontSize = 11.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
    /// <summary>
    /// The pickup strip at the pill's end, after a hairline, before the timer's chip (Ui/HudPickStrip.cs). It never sets the
    /// pill's height: its tiles reach into the pill's padding (a pill warming up, without the ring, is a pixel lower than them).
    /// </summary>
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -3, 0, -3), Visibility = Visibility.Collapsed };
    static readonly PickStrip.Look StripLook = new(24, 5, true, B(0xFFFFFF, .16));
    string _figSig = "";
    FightKey _fightSig;

    public HudCapsule()
    {
        _chip.Child = _chipText;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { _row, _strip, _chip } };
        (_pill, _pillFrame) = Glass(row, new Thickness(6, 5, 12, 5), 19);
        (_meter, _meterFrame) = Glass(new StackPanel { Children = { _meterBody, _meterTimer } }, new Thickness(12, 8, 12, 6), 12);
        _meter.Margin = new Thickness(10, 4, 0, 0); _meter.Width = MeterWidth; _meter.HorizontalAlignment = HorizontalAlignment.Left; _meter.Visibility = Visibility.Collapsed;
        _prows.Margin = new Thickness(-6, 0, -6, 0);   // the bars out into the frame's padding, as on the Parser's own panel: the rows' room is the meter's

        _root.Children.Add(_pill); _root.Children.Add(_note); _root.Children.Add(_meter);
    }

    public override FrameworkElement Root => _root;
    public override double Corner => 19;
    public override void SetOpacity(double opacity) { _pillFrame.Background = HudGlass.Fill(opacity); _meterFrame.Background = HudGlass.Fill(opacity); }

    public override void Update(IReadOnlyDictionary<string, string> values)
    {
        var f = Read(values);
        _runRaw = RunBuddy.Of(values);
        if (RunStep()) return;   // in a dungeon run: the run's clock, splits and verdict on the pill (Ui/HudStackLooks.Run.cs)
        Draw(f); PlaceStrip();
    }

    /// <summary>Auto's fight above the pill (Auto draws it, not the pill): the pill keeps what it showed before the strip.</summary>
    internal bool FightAbove { get => _fightAbove; set { _fightAbove = value; PlaceStrip(); } }
    bool _fightAbove;

    /// <summary>
    /// The best drop and the last three at the pill's end (Steven, 2026-11-18), whole, with the hour, a fight under the pill
    /// or above it or not (2026-11-19: "it need to show up on ALL buddies"): everything stays on the one pill, so where the
    /// timer's chip takes the room the pill grows by the tiles.
    /// </summary>
    void PlaceStrip()
    {
        if (RunStep()) return;   // a run places its own strip beside its words
        var f = _figsNow;
        PlaceStrip(_strip, StripLook, Farming,
            $"{_chip.Visibility}|{_chipText.Text.Length}|{f?.Rate.Length}|{f?.Total.Length}|{f?.Share >= 0}|{f?.Warm}",
            () => FightWidth - Wants(_pill), rule: true);
    }

    void Draw(Figures f)
    {
        var sig = f.Sig;
        if (sig == _figSig) return;
        _figSig = sig;
        _row.Children.Clear();
        bool mark = f.Abyss && f.Counted && f.Icon.Length > 0;
        if (mark) _row.Children.Add(AbyssMark(f.Icon, 24));
        if (!f.Counted || f.Rate.Length == 0)
        {
            var w = Tx(Waiting(f.Abyss), 12.5, Faint, FontWeights.SemiBold); w.Margin = new Thickness(8, 4, 0, 4);
            _row.Children.Add(w);
        }
        else
        {
            if (f.Share >= 0 && !f.Warm) _row.Children.Add(BestRing(26, 2.5, f.Share, f.Beat, 9.5));
            var figs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(f.Share >= 0 && !f.Warm ? 10 : 8, 0, 0, 0) };
            var rate = Fig(f.Rate, f.Unit, f.Tone, 17); rate.Opacity = f.Warm ? .55 : 1;
            figs.Children.Add(rate);
            if (f.Total.Length > 0) { figs.Children.Add(Rule()); figs.Children.Add(Fig(f.Total, f.TotalWord, Ink, 13)); }
            _row.Children.Add(figs);
        }
        // the Abyss's kills, deaths and Kinah after the points, each its own figure on the pill
        foreach (var (fig, word, tone) in f.Stats) { _row.Children.Add(Rule()); _row.Children.Add(Fig(fig, word, tone, 13)); }
        _note.Text = f.Note; _note.Foreground = f.NoteTone;
        _note.Visibility = f.Note.Length > 0 && !KinahHidden ? Visibility.Visible : Visibility.Collapsed;
        PopNote(_note);
    }

    /// <summary>The next timer due inside the meter, while the pill is away in a dungeon.</summary>
    readonly TextBlock _meterTimer = new() { FontSize = 11.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    (IReadOnlyList<TimerBoard.Item> Items, DateTime Now)? _timersNow;

    public override void HideKinah(bool on)
    {
        base.HideKinah(on);
        _pill.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) _note.Visibility = Visibility.Collapsed; else _figSig = "";
        _meter.Margin = new Thickness(on ? 0 : 10, on ? 0 : 4, 0, 0);
        if (_timersNow is { } t) ShowTimers(t.Items, t.Now);
        PlaceStrip();
    }

    public override void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now)
    {
        _timersNow = (items, now);
        var tc = TimerChip(items, now);
        _meterTimer.Visibility = KinahHidden && tc != null ? Visibility.Visible : Visibility.Collapsed;
        if (tc is { } mt) { _meterTimer.Text = mt.Text; _meterTimer.Foreground = mt.Tone; }
        if (tc is not { } c) { _chip.Visibility = Visibility.Collapsed; PlaceStrip(); return; }
        bool gold = ReferenceEquals(c.Tone, Gold), on = ReferenceEquals(c.Tone, Mint);
        _chipText.Text = c.Text; _chipText.Foreground = c.Tone;
        _chip.Background = B(on ? MintC : gold ? GoldC : 0xFFFFFF, on || gold ? .14 : .06); _chip.BorderBrush = B(on ? MintC : gold ? GoldC : 0xFFFFFF, on || gold ? .45 : .14);
        _chip.Visibility = Visibility.Visible;
        PlaceStrip();
    }

    public override FrameworkElement? FightFrame => _meter.Visibility == Visibility.Visible ? _meter : null;

    /// <summary>The slim meter under the pill: the meter's width as set (it was 30 px short of it, and the rows' figures ran out of room).</summary>
    static double MeterWidth => FightWidth;

    public override void ApplyWidth()
    {
        _meter.Width = MeterWidth;
        _fightSig = default; ShowFight(_lastFight, _lastNow);
    }

    public override void ShowFight(Encounter? e, DateTime now)
    {
        _lastFight = e; _lastNow = now;
        PlaceStrip();
        var sig = FightSig(e, now);
        if (sig == _fightSig) return;
        _fightSig = sig;
        _meterBody.Children.Clear();
        if (e == null) { _meter.Visibility = Visibility.Collapsed; return; }
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition()); head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Tx(e.Title, 13.5, Ink, FontWeights.Bold));
        var clk = e.Waiting ? Tx(L.T("Ready"), 12.5, Muted, FontWeights.SemiBold) : Num(Clock(e, now), 14.5, e.Live ? Gold : Ink, FontWeights.Bold); clk.Margin = new Thickness(10, 0, 0, 0); Grid.SetColumn(clk, 2); head.Children.Add(clk);
        _meterBody.Children.Add(head);
        if (e.Waiting)
        {
            var w = Tx(e.ReadyText, 12.5, Faint, FontWeights.SemiBold); w.Margin = new Thickness(0, 6, 0, 2); _meterBody.Children.Add(w);
            if (PartyWaiting(e)) { ParserRows.Detach(_prows); _meterBody.Children.Add(_prows); _prows.Show(e, now); }
            _meter.Visibility = Visibility.Visible; return;
        }
        if (e.BossHpLeft is { } hp && e.Live)
        {
            // the HP as a hairline with "47% · 1.82M left" at its end
            var hpRow = new Grid { Margin = new Thickness(0, 4, 0, 6) };
            hpRow.ColumnDefinitions.Add(new ColumnDefinition()); hpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var hb = Bar(hp, hp < .34 ? B(RecC) : Gold, 3, new Thickness(0)); hb.VerticalAlignment = VerticalAlignment.Center; hpRow.Children.Add(hb);
            Motion.HpGhost(hb, _hpPlace, e.Id, hp, now);
            hb.Children.Add(HudKit.HpTicks());
            if (Hp(e, 11) is { } hpText) { hpText.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(hpText, 1); hpRow.Children.Add(hpText); }
            _meterBody.Children.Add(hpRow);
        }
        else _meterBody.Children.Add(new Border { Height = 6 });
        // the rows (Parser v2, Ui/ParserRows.cs): kept between draws, so a change moves
        ParserRows.Detach(_prows); _meterBody.Children.Add(_prows);
        _prows.Show(e, now);
        var outcome = !e.Live && e.Outcome.Length > 0
            ? Tx(L.T(e.Outcome == "kill" ? "Killed" : e.Outcome == "wipe" ? "Wiped" : e.Outcome == "cleared" ? "Cleared" : "Over"), 12.5, e.Outcome is "kill" or "cleared" ? Mint : e.Outcome == "wipe" ? B(RecC) : Muted, FontWeights.Bold)
            : null;
        // the foot: the fight's total and the group's DPS (the outcome before them once it's over); held, the average, badged
        if (e.HasDamage) { var foot = ParserFoot.Line(e, now, 12, outcome); foot.Margin = new Thickness(0, 5, 0, 1); _meterBody.Children.Add(foot); }
        else if (outcome != null) _meterBody.Children.Add(outcome);
        _meter.Visibility = Visibility.Visible;
    }
}

// ================================================================ Meter

/// <summary>
/// Meter: a raid meter. The header carries the context: the place and the run's clock while farming, or the boss, its
/// HP (the header's own fill, red) and its clock in a fight; the next watched timer is a gold tab on its right. A fight's
/// members are rows in their class's colour from the left, ranked. The Kinah line is the foot: the ring, the hour and the
/// session; in the Abyss the points' hour, the points, and the kills, deaths and Kinah under the hour.
/// </summary>
sealed partial class HudMeter : HudStackLook
{
    readonly ParserRows _prows = new();
    static double W => FightWidth;
    readonly Border _ring, _frame;
    readonly StackPanel _body = new();
    readonly Grid _head = new() { Height = 32 };
    /// <summary>The boss HP's thirds, on the header's HP line (a notch a little taller than the line).</summary>
    readonly Grid _hpTicks = HudKit.HpTicks(6);
    readonly Border _hpFill = new() { HorizontalAlignment = HorizontalAlignment.Left, Width = 0 }, _hpLine = new() { Height = 2, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
    readonly TextBlock _title = new() { FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _hpPct = new() { FontSize = 12.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
    /// <summary>
    /// The HP words' line under the header, used while a timer's tab takes the header's room (the boss's name would be cut
    /// to a word): "47% · 1.82M left" there instead of beside the name.
    /// </summary>
    readonly TextBlock _hpBelow = new() { FontSize = 11.5, FontWeight = FontWeights.Bold, Margin = new Thickness(10, 5, 10, 0), Visibility = Visibility.Collapsed };
    (string Pct, string Left, bool Words)? _hpNow;
    readonly TextBlock _clock = new() { FontSize = 15, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _tab = new() { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
    readonly TextBlock _tabText = new() { FontSize = 10.5, FontWeight = FontWeights.Bold };
    /// <summary>The pickup strip in the header while farming, between the place and the timer's tab and clock (Ui/HudPickStrip.cs).</summary>
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, -2, 10, 0), Visibility = Visibility.Collapsed };   // a little up: the count badges clear the header's rule
    static readonly PickStrip.Look StripLook = new(22, 5, true, B(0xFFFFFF, .16));
    /// <summary>
    /// The strip's own line under the Kinah foot, where the header has no room for it (a long place, the timer's tab) or a
    /// fight has the header: the best drop and the last three are never dropped (Steven, 2026-11-19).
    /// </summary>
    readonly StackPanel _footStrip = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(10, -2, 10, 9), Visibility = Visibility.Collapsed };
    readonly StackPanel _right;
    readonly StackPanel _rows = new() { Visibility = Visibility.Collapsed };
    readonly Grid _foot = new();
    readonly TextBlock _note = new() { FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(10, 0, 10, 7), Visibility = Visibility.Collapsed, TextTrimming = TextTrimming.CharacterEllipsis };
    Figures? _figs;
    bool _fight;
    string _figSig = "";
    FightKey _fightSig;

    /// <summary>False: the header and the members only, no Kinah foot (Auto puts it above the Capsule's pill).</summary>
    readonly bool _withFoot = true;

    public HudMeter(bool withFoot = true) : this((byte)0) { _withFoot = withFoot; if (!withFoot) { _foot.Visibility = Visibility.Collapsed; _note.Visibility = Visibility.Collapsed; } }

    HudMeter(byte _)
    {
        var body = _body; body.Width = W;
        _head.Children.Add(new Border { Background = B(0xFFFFFF, .05) });
        var hb = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        hb.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0xF2, 0x6D, 0x6D), 0)); hb.GradientStops.Add(new GradientStop(Color.FromArgb(0x55, 0xF2, 0x6D, 0x6D), 1)); hb.Freeze();
        _hpFill.Background = hb; _hpLine.Background = B(RecC);
        _head.Children.Add(_hpFill); _head.Children.Add(_hpLine); _head.Children.Add(_hpTicks);
        var hg = new Grid { Margin = new Thickness(10, 0, 10, 0) };
        hg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); hg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new Grid();
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(_title);
        Grid.SetColumn(_hpPct, 1); title.Children.Add(_hpPct);
        System.Windows.Documents.Typography.SetNumeralAlignment(_clock, FontNumeralAlignment.Tabular); System.Windows.Documents.Typography.SetNumeralAlignment(_hpPct, FontNumeralAlignment.Tabular);
        hg.Children.Add(title);
        _tab.Child = _tabText;
        var right = _right = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 0), Children = { _strip, _tab, _clock } };
        Grid.SetColumn(right, 1); hg.Children.Add(right);
        _head.Children.Add(hg);
        body.Children.Add(_head);
        body.Children.Add(new Border { Height = 1, Background = HudGlass.Rule });
        System.Windows.Documents.Typography.SetNumeralAlignment(_hpBelow, FontNumeralAlignment.Tabular);
        body.Children.Add(_hpBelow);
        body.Children.Add(_rows);
        body.Children.Add(_foot);
        body.Children.Add(_footStrip);
        body.Children.Add(_note);
        _frame = new Border { Child = body, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = GlassEdge, Background = HudGlass.Fill(0.94), ClipToBounds = true };
        _ring = HudGlass.Ring(_frame, new CornerRadius(8));
    }

    public override FrameworkElement Root => _ring;
    public override double Corner => 8;
    public override void SetOpacity(double opacity) => _frame.Background = HudGlass.Fill(opacity);

    public override void Update(IReadOnlyDictionary<string, string> values)
    {
        _runRaw = _withFoot ? RunBuddy.Of(values) : null;
        if (_runRaw != null && !KinahHidden) Read(values);
        if (RunStep()) return;   // in a dungeon run: the dungeon in the header, the run's clock and splits in the foot (Ui/HudStackLooks.Run.cs)
        DrawFigures(values);
        PlaceStrip();
    }

    /// <summary>
    /// The best drop and the last three in the header while farming (Steven, 2026-11-18: the header's empty middle), right of
    /// the place and left of the timer's tab and clock; on their own line under the foot when a long place name or the tab
    /// takes the header's room, or a fight has the header (2026-11-19: always whole, on ALL buddies).
    /// </summary>
    void PlaceStrip()
    {
        if (RunStep()) return;   // a run places its own strip in the header
        PlaceStrip(_strip, StripLook, _withFoot && Farming,
            $"{_title.Text}|{_clock.Text.Length}|{_tab.Visibility}|{_tabText.Text.Length}|{_fight}",
            () => _fight ? -1 : W - 20 - Wants(_title) - Wants(_right), under: _footStrip);
    }

    void DrawFigures(IReadOnlyDictionary<string, string> values)
    {
        var f = Read(values);
        _figs = f;
        var sig = $"{f.Sig}|{f.Zone}|{f.Clock}|{f.ToBest}|{_fight}";
        if (sig == _figSig) return;
        _figSig = sig;
        if (!_fight) { _title.Text = f.Zone.Length > 0 ? f.Zone : "Kinah Ledger"; _clock.Text = f.Clock; _clock.Foreground = Muted; }
        DrawFoot(f);
        _note.Text = f.Note; _note.Foreground = f.NoteTone;
        _note.Visibility = f.Note.Length > 0 && _withFoot && !KinahHidden ? Visibility.Visible : Visibility.Collapsed;
        PopNote(_note);
    }

    public override void HideKinah(bool on)
    {
        base.HideKinah(on);
        if (!_withFoot) return;
        _foot.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) _note.Visibility = Visibility.Collapsed; else _figSig = "";
        PlaceStrip();
    }

    void DrawFoot(Figures f)
    {
        if (!_withFoot) return;
        _foot.Children.Clear(); _foot.ColumnDefinitions.Clear();
        _foot.Margin = new Thickness(10, _fight ? 6 : 9, 10, _fight ? 7 : 9);
        _foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); _foot.ColumnDefinitions.Add(new ColumnDefinition()); _foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bool mark = f.Abyss && f.Counted && f.Icon.Length > 0;
        if (mark) _foot.Children.Add(AbyssMark(f.Icon, _fight ? 22 : 32));
        var mid = new StackPanel { Margin = new Thickness(mark ? 10 : 0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(mid, 1); _foot.Children.Add(mid);
        if (!f.Counted || f.Rate.Length == 0) mid.Children.Add(Tx(Waiting(f.Abyss), 12.5, Faint, FontWeights.SemiBold));
        else
        {
            bool ring = f.Share >= 0 && !f.Warm;
            if (ring) { _foot.Children.Add(BestRing(_fight ? 22 : 34, _fight ? 2.2 : 3, f.Share, f.Beat, _fight ? 8.5 : 10.5)); mid.Margin = new Thickness(10, 0, 0, 0); }
            var rate = Fig(f.Rate, f.Unit, f.Tone, _fight ? 14 : 19); rate.Opacity = f.Warm ? .55 : 1;
            mid.Children.Add(rate);
            if (!_fight && f.ToBest.Length > 0) { var tb = Tx((f.Beat ? "★ " : "") + f.ToBest, 11, Muted, FontWeights.Medium); tb.Margin = new Thickness(0, 1, 0, 0); mid.Children.Add(tb); }
        }
        // the Abyss's kills, deaths and Kinah under the points' hour (not while a fight's rows take the room)
        if (!_fight && f.Stats.Count > 0) { var st = StatsLine(f, 11); st.Margin = new Thickness(0, 1, 0, 0); mid.Children.Add(st); }
        var side = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        if (f.Counted && f.Total.Length > 0) { var s1 = Fig(f.Total, f.TotalWord, Ink, 12); s1.HorizontalAlignment = HorizontalAlignment.Right; side.Children.Add(s1); }
        Grid.SetColumn(side, 2); _foot.Children.Add(side);
    }

    public override void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now)
    {
        if (TimerChip(items, now) is not { } c) { _tab.Visibility = Visibility.Collapsed; PlaceHp(); PlaceStrip(); return; }
        bool gold = ReferenceEquals(c.Tone, Gold), on = ReferenceEquals(c.Tone, Mint);
        _tabText.Text = c.Text; _tabText.Foreground = c.Tone;
        _tab.Background = B(on ? MintC : gold ? GoldC : 0xFFFFFF, on || gold ? .16 : .07);
        _tab.Visibility = Visibility.Visible;
        PlaceHp();
        PlaceStrip();
    }

    public override FrameworkElement? FightFrame => _fight ? _ring : null;

    public override void ApplyWidth()
    {
        _body.Width = W;
        _fightSig = default; ShowFight(_lastFight, _lastNow);
    }

    public override void ShowFight(Encounter? e, DateTime now)
    {
        DrawFight(e, now);
        PlaceStrip();
    }

    void DrawFight(Encounter? e, DateTime now)
    {
        _lastFight = e; _lastNow = now;
        var sig = FightSig(e, now);
        if (sig == _fightSig) return;
        _fightSig = sig;
        bool was = _fight;
        _fight = e != null;
        if (was != _fight) _runSig = "";   // a run draws its header and foot again as a fight comes or goes
        _rows.Children.Clear();
        if (e == null)
        {
            _rows.Visibility = Visibility.Collapsed;
            _hpFill.Width = _hpLine.Width = 0; _hpNow = null; PlaceHp();
            if (_figs is { } f0) { _title.Text = f0.Zone.Length > 0 ? f0.Zone : "Kinah Ledger"; _clock.Text = f0.Clock; _clock.Foreground = Muted; if (was) DrawFoot(f0); }
            _figSig = "";
            return;
        }
        _title.Text = e.Title;
        if (e.Waiting)
        {
            // a dungeon before its first pull: its name, Ready, and where the members will be
            _clock.Text = L.T("Ready"); _clock.Foreground = Muted;
            _hpFill.Width = _hpLine.Width = 0; _hpNow = null; PlaceHp();
            var w = Tx(e.ReadyText, 12.5, Faint, FontWeights.SemiBold); w.Margin = new Thickness(10, 7, 10, 8);
            _rows.Children.Add(w);
            if (PartyWaiting(e)) { ParserRows.Detach(_prows); _rows.Children.Add(_prows); _prows.Show(e, now); }
            _rows.Children.Add(new Border { Height = 1, Background = HudGlass.Rule });
            _rows.Visibility = Visibility.Visible;
            if (_figs is { } fw && !was) { DrawFoot(fw); _figSig = ""; }
            return;
        }
        _clock.Text = Clock(e, now); _clock.Foreground = e.Live ? Gold : Ink;
        double hp = e.BossHpLeft is { } h && e.Live ? h : 0;
        _hpFill.Width = _hpLine.Width = W * hp;
        _hpTicks.Visibility = hp > 0 ? Visibility.Visible : Visibility.Collapsed;
        // a big drop: a red chunk in the header from the old HP to the new, shrinking onto the fill
        if (hp > 0) Motion.HpGhost(_head, _hpPlace, e.Id, hp, now, 0, 0.42);
        // "47% · 1.82M left" (Steven, 2026-11-14: the HP left beside the boss's %)
        _hpNow = hp > 0 ? ($"{Math.Round(hp * 100):0}%", ParserPanel.HpLeft(e), true) : (!e.Live && e.Outcome == "kill" ? L.T("Killed") : !e.Live && e.Outcome == "wipe" ? L.T("Wiped") : "", "", false);
        _hpPct.Tag = !e.Live && e.Outcome == "kill";
        PlaceHp();
        // the rows (Parser v2, Ui/ParserRows.cs): kept between draws, so a change moves
        _prows.Margin = new Thickness(4, 4, 4, 2);
        ParserRows.Detach(_prows); _rows.Children.Add(_prows);
        _prows.Show(e, now);
        if (e.HasDamage)
        {
            // the fight's total and the group's DPS; held, the fight's average with its badge (the outcome is in the header)
            var gl = ParserFoot.Line(e, now, 12); gl.Margin = new Thickness(10, 5, 10, 6);
            _rows.Children.Add(gl);
        }
        _rows.Children.Add(new Border { Height = 1, Background = HudGlass.Rule });
        _rows.Visibility = Visibility.Visible;
        if (_figs is { } f1 && !was) { DrawFoot(f1); _figSig = ""; }
    }

    /// <summary>The HP words beside the boss's name, or on their own line under the header while a timer's tab is there.</summary>
    void PlaceHp()
    {
        _hpPct.Inlines.Clear(); _hpBelow.Inlines.Clear();
        _hpBelow.Visibility = Visibility.Collapsed;
        if (_hpNow is not { } h || h.Pct.Length == 0) return;
        if (!h.Words) { _hpPct.Inlines.Add(new System.Windows.Documents.Run(h.Pct) { Foreground = _hpPct.Tag is true ? Mint : B(RecC) }); return; }
        bool below = _tab.Visibility == Visibility.Visible;
        var host = below ? _hpBelow : _hpPct;
        host.Inlines.Add(new System.Windows.Documents.Run(h.Pct) { Foreground = B(RecC) });
        host.Inlines.Add(new System.Windows.Documents.Run($" · {h.Left}") { Foreground = Muted, FontWeight = FontWeights.SemiBold });
        if (below) _hpBelow.Visibility = Visibility.Visible;
    }

}

// ================================================================ Float

/// <summary>
/// Float: no panel. The figures straight over the game with a dark halo round every letter: the timers due on one line, a
/// fight's boss with its clock, a red hairline of its HP and the members on hairline meters, then the ring, the hour in gold
/// and the session, and the chase under them (in the Abyss the points' hour and the points, then the kills, deaths and
/// Kinah). The panel's opacity is the halo's.
/// </summary>
sealed partial class HudFloat : HudStackLook
{
    readonly ParserRows _prows = new(ParserRows.Kind.Bare);
    readonly Border _host;
    readonly StackPanel _body = new() { HorizontalAlignment = HorizontalAlignment.Left };
    readonly StackPanel _timers = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6), Visibility = Visibility.Collapsed };
    readonly StackPanel _fight = new() { Visibility = Visibility.Collapsed };
    readonly StackPanel _line = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _note = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 380 };
    readonly DropShadowEffect _halo = new() { Color = Colors.Black, BlurRadius = 7, ShadowDepth = 0, Opacity = 0.95, RenderingBias = RenderingBias.Quality };
    /// <summary>The pickup strip after the figures, straight over the game like them (Ui/HudPickStrip.cs).</summary>
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0), Visibility = Visibility.Collapsed };
    static readonly PickStrip.Look StripLook = new(24, 5, true, B(0xFFFFFF, .30));
    /// <summary>The strip's own line under the figures, where the meter's width leaves no room beside them (never dropped, 2026-11-19).</summary>
    readonly StackPanel _stripUnder = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
    string _figSig = "";
    FightKey _fightSig;

    public HudFloat()
    {
        _body.Children.Add(_timers); _body.Children.Add(_fight); _body.Children.Add(_line); _body.Children.Add(_stripUnder); _body.Children.Add(_note);
        _host = new Border { Child = _body, Padding = new Thickness(10), Effect = _halo, Background = Brushes.Transparent };
    }

    public override FrameworkElement Root => _host;
    public override Thickness Inset => new(10);
    public override double Corner => 6;
    public override void SetOpacity(double opacity) => _halo.Opacity = Math.Clamp(0.55 + opacity * 0.45, 0.6, 1);

    public override void Update(IReadOnlyDictionary<string, string> values)
    {
        var f = Read(values);
        _runRaw = RunBuddy.Of(values);
        if (RunStep()) return;   // in a dungeon run: the run's clock, splits and verdict over the game (Ui/HudStackLooks.Run.cs)
        DrawLine(f);
        PlaceStrip();
    }

    /// <summary>
    /// The best drop and the last three after the figures (Steven, 2026-11-18), in the room up to the meter's width; on
    /// their own line under the figures when the figures take it (2026-11-19: always whole, a fight up or not).
    /// </summary>
    void PlaceStrip()
    {
        if (RunStep()) return;   // a run places its own strip after its words
        var f = _figsNow;
        PlaceStrip(_strip, StripLook, Farming,
            $"{f?.Rate.Length}|{f?.Total.Length}|{f?.ToBest.Length}|{f?.Share >= 0}|{f?.Warm}",
            () => FightWidth - 10 - Wants(_line), under: _stripUnder);   // the fight's rows' own width (FightWidth - 10, in the halo's padding)
    }

    void DrawLine(Figures f)
    {
        var sig = $"{f.Sig}|{f.ToBest}";
        if (sig == _figSig) return;
        _figSig = sig;
        _line.Children.Clear();
        bool mark = f.Abyss && f.Counted && f.Icon.Length > 0;
        if (mark) _line.Children.Add(AbyssMark(f.Icon, 28));
        var figs = new StackPanel { Margin = new Thickness(mark ? 10 : 0, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (!f.Counted || f.Rate.Length == 0) figs.Children.Add(Tx(Waiting(f.Abyss), 13, Muted, FontWeights.SemiBold));
        else
        {
            bool ring = f.Share >= 0 && !f.Warm;
            if (ring) { _line.Children.Add(BestRing(30, 2.5, f.Share, f.Beat, 10)); figs.Margin = new Thickness(10, 0, 0, 0); }
            var top = new StackPanel { Orientation = Orientation.Horizontal };
            var rate = Fig(f.Rate, f.Unit, f.Tone, 20); rate.Opacity = f.Warm ? .6 : 1;
            top.Children.Add(rate);
            if (f.Total.Length > 0) { var r = Tx($"   {f.Total} {f.TotalWord}", 12, Ink, FontWeights.SemiBold); r.Margin = new Thickness(0, 4, 0, 0); top.Children.Add(r); }
            figs.Children.Add(top);
            if (f.ToBest.Length > 0) figs.Children.Add(Tx((f.Beat ? "★ " : "") + f.ToBest, 11, Muted, FontWeights.Medium));
        }
        // the Abyss's kills, deaths and Kinah under the points
        if (f.Stats.Count > 0) figs.Children.Add(StatsLine(f, 11.5));
        _line.Children.Add(figs);
        _line.Children.Add(_strip);
        _note.Text = f.Note; _note.Foreground = f.NoteTone;
        _note.Visibility = f.Note.Length > 0 && !KinahHidden ? Visibility.Visible : Visibility.Collapsed;
        PopNote(_note);
    }

    public override void HideKinah(bool on)
    {
        base.HideKinah(on);
        _line.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) _note.Visibility = Visibility.Collapsed; else _figSig = "";
        // the meter's rows end the overlay: no gap left under them for the line
        _fight.Margin = new Thickness(0, 0, 0, on ? -8 : 0);
        PlaceStrip();
    }

    public override void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now)
    {
        // badges (Steven, 2026-11-16: not "black boxes w/ yellow text")
        TimerBadge.Fill(_timers, items.Where(i => i.AtPc != null), now, 11, HudWindow.TimerLineMax);
        _timers.Visibility = _timers.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    StackPanel? _rowsNow;
    public override FrameworkElement? FightFrame => _fight.Visibility == Visibility.Visible ? _rowsNow : null;

    public override void ApplyWidth() { _fightSig = default; ShowFight(_lastFight, _lastNow); }

    public override void ShowFight(Encounter? e, DateTime now)
    {
        _lastFight = e; _lastNow = now;
        PlaceStrip();
        var sig = FightSig(e, now);
        if (sig == _fightSig) return;
        _fightSig = sig;
        _fight.Children.Clear();
        if (e == null) { _fight.Visibility = Visibility.Collapsed; return; }
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(Tx(e.Title, 14, Ink, FontWeights.Bold));
        if (Hp(e, 12) is { } hpText) { hpText.Margin = new Thickness(8, 1, 0, 0); head.Children.Add(hpText); }
        head.Children.Add(e.Waiting ? Tx(L.T("  Ready"), 12.5, Muted, FontWeights.SemiBold) : Num("  " + Clock(e, now), 14.5, e.Live ? Gold : Ink, FontWeights.Bold));
        if (!e.Live && e.Outcome is "kill" or "wipe" or "cleared")
            head.Children.Add(Tx(L.T(e.Outcome == "wipe" ? "  Wiped" : e.Outcome == "cleared" ? "  Cleared" : "  Killed"), 12, e.Outcome == "wipe" ? B(RecC) : Mint, FontWeights.Bold));
        _fight.Children.Add(head);
        if (e.BossHpLeft is { } hp && e.Live) { var bar = Bar(hp, B(RecC), 2, new Thickness(0, 4, 0, 6)); bar.Width = FightWidth - 40; bar.HorizontalAlignment = HorizontalAlignment.Left; _fight.Children.Add(bar); Motion.HpGhost(bar, _hpPlace, e.Id, hp, now); bar.Children.Add(HudKit.HpTicks()); }
        else _fight.Children.Add(new Border { Height = 6 });
        // the rows the meter's width as set (they were 50 px short of it: the figures and names ran out of room)
        var rows = _rowsNow = new StackPanel { Width = FightWidth - 10, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
        if (e.Waiting)
        {
            rows.Children.Add(Tx(e.ReadyText, 12.5, Muted, FontWeights.SemiBold));
            if (PartyWaiting(e)) { ParserRows.Detach(_prows); rows.Children.Add(_prows); _prows.Show(e, now); }
        }
        else
        {
            ParserRows.Detach(_prows); rows.Children.Add(_prows); _prows.Show(e, now);
            // the foot straight over the game too: the total and the group's DPS (held: the average, badged)
            if (e.HasDamage) { var foot = ParserFoot.Line(e, now, 12); foot.Margin = new Thickness(4, 4, 4, 0); rows.Children.Add(foot); }
        }
        _fight.Children.Add(rows);
        _fight.Visibility = Visibility.Visible;
    }
}

// ================================================================ Auto

/// <summary>
/// Auto, the default since the design pass (2026-11-14, the command center's mix of Steven's two favourites): the Capsule's
/// pill while there is no fight; in a boss fight or a run, the Meter's header (the boss, its HP as the header's red fill,
/// the timer tab, the clock) and its class-coloured rows open above the pill, which stays where it is as their foot. The
/// window grows upward for them (the Parser's slot, Ui/HudWindow.Parser.cs) and they fade in and out in 120 ms.
/// </summary>
sealed class HudAuto : HudStackLook, IHudFightAbove
{
    readonly HudCapsule _pill = new();
    readonly HudMeter _meter = new(withFoot: false);

    public HudAuto() { _meter.Root.Margin = new Thickness(0, 0, 0, 4); }

    public override FrameworkElement Root => _pill.Root;
    public override double Corner => _pill.Corner;
    public override void SetOpacity(double opacity) { _pill.SetOpacity(opacity); _meter.SetOpacity(opacity); }
    public override void Update(IReadOnlyDictionary<string, string> values) { _pill.Update(values); _meter.Update(values); }
    (IReadOnlyList<TimerBoard.Item> Items, DateTime Now)? _timersNow;
    public override void ShowTimers(IReadOnlyList<TimerBoard.Item> items, DateTime now)
    {
        _timersNow = (items, now);
        // the pill's chip says it once; in a dungeon the pill is away, and the meter's header tab says it
        _pill.ShowTimers(KinahHidden ? System.Array.Empty<TimerBoard.Item>() : items, now);
        _meter.ShowTimers(KinahHidden ? items : System.Array.Empty<TimerBoard.Item>(), now);
    }

    public override void HideKinah(bool on)
    {
        base.HideKinah(on);
        _meter.Root.Margin = new Thickness(0, 0, 0, on ? 0 : 4);
        if (_timersNow is { } t) ShowTimers(t.Items, t.Now);
    }
    public override FrameworkElement? FightFrame => _meter.FightFrame;
    public override void ApplyWidth() => _meter.ApplyWidth();

    /// <summary>A fight comes through FightAbove; the pill never draws one of its own.</summary>
    public override void ShowFight(Encounter? e, DateTime now) => FightAbove(e, now);

    public FrameworkElement? FightAbove(Encounter? e, DateTime now)
    {
        _pill.FightAbove = e != null;   // under a fight the pill keeps what it showed before the pickup strip
        _meter.ShowFight(e, now);
        return e == null ? null : _meter.Root;
    }
}
