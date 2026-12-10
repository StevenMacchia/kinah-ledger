using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

/// <summary>
/// One member of a fight as a theme's meter shows them: the same figures the Parser's rows (Ui/ParserRows.cs) show, worked
/// out the same way, for a row the theme draws in its own style (Steven, 2026-11-16, of the first pass that reused the
/// Parser's rows: "you put the top different and copy pasted the old parser on it").
/// </summary>
/// <param name="Figure">The DPS ("4.1K"; "–" before it is known), or the Combat Power before any damage (<see cref="CpOnly"/>).</param>
/// <param name="Share">The member's share of the group's damage, 0 to 1: the bar's length (33% fills a third).</param>
/// <param name="ShareText">"32.0%"; "CP" before any damage; empty without either.</param>
/// <param name="Cp">Combat Power beside the name once there is damage ("38.2K"), else empty.</param>
/// <param name="Heal">A healer's healing a second that landed ("1.1K/s"), else empty; <see cref="HealShare"/> their share of the group's.</param>
/// <param name="Damage">The member's damage ("1.27M"), shown when the meter is expanded (<see cref="MeterContext.Expanded"/>).</param>
/// <param name="Crit">The crit rate ("34%") and back attacks, when the record has them and the meter is expanded; else empty.</param>
public sealed record MeterMember(Fighter F, int Rank, bool You, bool Pinned, string Name, string Class, Color ClassColor, Color NameColor,
    string Figure, double FigureValue, double Share, string ShareText, string Cp, int Deaths, bool TopDps, bool TopHeals,
    string Heal, double HealShare, string Damage, string Crit, string Back, bool CpOnly)
{
    public long Id => F.Id;
    /// <summary>A row of the PvP panel (Parser/PvpKills.cs): <see cref="Cp"/> says who landed an assist's kill, never Combat Power.</summary>
    public bool Pvp => ClassArt.IsPvp(Class);
    /// <summary>The PvP panel's "Killed by" row: no rank of its own, <see cref="DiedMark"/> in the rank's place.</summary>
    public bool Died => Class == ClassArt.PvpDeath;
    /// <summary>What a look's rank slot says: the rank (<paramref name="format"/>, "00" for "06"), or × on the "Killed by" row.</summary>
    public string RankText(string format = "") => Died ? DiedMark : Rank.ToString(format, CultureInfo.InvariantCulture);
    public const string DiedMark = "×";
}

/// <summary>What a row is drawn in: the fight, its moment, whether effects play, the meter's mode and the key for its motion.</summary>
/// <param name="Key">A key unique to this meter, this fight and this member's row: for Motion.Slide and friends.</param>
public sealed record MeterContext(Encounter E, DateTime Now, bool Moves, bool Expanded, int Count, string Key);

/// <summary>A theme's row: built once per member, then set again each draw (keep its parts, change them in place).</summary>
public interface IThemeRow
{
    FrameworkElement Root { get; }
    /// <param name="fresh">The row was just built (no motion from an old value).</param>
    void Set(MeterMember m, MeterContext c, bool fresh);
}

/// <summary>
/// A theme's meter rows: the members of the fight as the Parser's rows rank and show them (a party of five at most, ten when
/// expanded; you pinned last when ranked lower), each in a row the look builds (<see cref="IThemeRow"/>). Rows are kept per
/// member between draws, so a bar can slide and a row glides to its new rank. Each row opens the member's skills card
/// (ParserRows.HoverCard) on hover, and on a rest of the pointer with clicks going through (<see cref="Peek"/>).
/// </summary>
public sealed class ThemeRows : Grid
{
    readonly Func<MeterMember, IThemeRow> _make;
    double _rowH;
    readonly double _gapH;
    readonly Func<int, FrameworkElement>? _makeGap;
    readonly string _key = "theme-rows|" + Guid.NewGuid().ToString("N")[..8] + "|";
    sealed class Slot { public required IThemeRow Row; public required TranslateTransform Shift; public required string Key; public double Y = double.NaN; public int Rank; }
    readonly Dictionary<long, Slot> _rows = new();
    string _fightId = "";
    bool _expanded;
    Encounter? _shownE;
    DateTime _shownAt;
    /// <summary>The PB ghost (Parser/PbGhost.cs): its line and chip over your row (Ui/GhostMarks.cs), adding no height.</summary>
    readonly GhostMarks.LineArt _ghostLine = new() { VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed };
    /// <summary>For the tests and renders: your pace as the rows show it now (null: no ghost shown).</summary>
    public GhostPace? PaceShown { get; private set; }
    internal GhostMarks.LineArt GhostLineForTest => _ghostLine;

    /// <param name="rowHeight">Each row's pitch (its height plus the space under it).</param>
    /// <param name="make">A new row for a member.</param>
    /// <param name="gapHeight">The room for the line between the party and you pinned below it ("2 more").</param>
    /// <param name="makeGap">The line itself, given how many are left out; a faint rule by default.</param>
    public ThemeRows(double rowHeight, Func<MeterMember, IThemeRow> make, double gapHeight = 12, Func<int, FrameworkElement>? makeGap = null)
    {
        _rowH = rowHeight; _make = make; _gapH = gapHeight; _makeGap = makeGap;
        VerticalAlignment = VerticalAlignment.Top;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
    }

    /// <summary>The look's skills card for a member (Ui/Themes/MemberCard.cs); null opens the Parser's.</summary>
    public Func<MemberCard, FrameworkElement>? Card { get; set; }
    /// <summary>For the tests and renders: the card a member's row opens now (null: none).</summary>
    internal FrameworkElement? CardForTest(long id) { var t = new ToolTip(); if (!Fill(t, id)) return null; var c = t.Content as FrameworkElement; t.Content = null; return c; }
    /// <summary>Effects play (the look's Moves): a bar slides, a row glides. Off: everything set where it ends.</summary>
    public bool Moves { get; set; }
    /// <summary>The members shown in the last draw, top first.</summary>
    public IReadOnlyList<MeterMember> Members { get; private set; } = Array.Empty<MeterMember>();
    /// <summary>The rows shown (for a look's own layout and the tests).</summary>
    public int Shown => Members.Count;
    /// <summary>A member's row as built, for a look's moment (a kill's glint over the top row, say).</summary>
    public IThemeRow? RowOf(long id) => _rows.TryGetValue(id, out var s) ? s.Row : null;
    /// <summary>Each row's pitch, for a look whose rows grow when the meter is expanded (the Holo card's detail line).</summary>
    public double Pitch { get => _rowH; set => _rowH = value; }

    /// <summary>The members of a fight as the rows show them (the Parser's rules), without drawing anything.</summary>
    public static List<MeterMember> Of(Encounter e, DateTime now, bool expanded) => Of(e, now, expanded, out _);

    /// <param name="all">How many the rows could show (the members shown, not only the rows': the "2 more" line's count).</param>
    static List<MeterMember> Of(Encounter e, DateTime now, bool expanded, out int all)
    {
        // (2026-12-10: in loops, no lists made twice over, and no FightView for the crit and back figures alone: up to 25 a second)
        var shown = new List<Fighter>(8);
        foreach (var f in e.Shown(now)) if (!f.Other) shown.Add(f);
        all = shown.Count;
        int max = expanded ? ParserRows.ExpandedRows : ParserRows.CompactRows;
        int take = Math.Min(max, shown.Count);
        Fighter? you = null;
        foreach (var f in shown) if (f.You) { you = f; break; }
        bool pin = you != null && shown.IndexOf(you) >= take;
        // the PvP panel's "Killed by" row is its last, kept when the kills fill the rows
        var died = shown.Count > 0 && shown[^1] is { Class: ClassArt.PvpDeath } d0 ? d0 : null;
        // the rows: the top ones; you pinned last when ranked lower; the "Killed by" row last when the kills fill them
        var visible = new List<Fighter>(Math.Max(1, take));
        for (int i = 0; i < take - (pin ? 1 : 0); i++) visible.Add(shown[i]);
        if (pin) visible.Add(you!);
        if (died != null && !visible.Contains(died)) { visible.Clear(); for (int i = 0; i < Math.Min(max - 1, shown.Count); i++) visible.Add(shown[i]); visible.Add(died); }
        bool dmg = e.HasDamage;
        bool depth = expanded && dmg;
        long topDps = e.TopDps(now)?.Id ?? long.MinValue, topHeals = e.TopHealer(now)?.Id ?? long.MinValue;
        long healAll = 0;
        foreach (var m in e.Roster) if (!m.Other) healAll += m.HealingEffective;
        var list = new List<MeterMember>(visible.Count);
        foreach (var f in visible)
        {
            int rank = shown.IndexOf(f) + 1;
            // the PvP panel (Parser/PvpKills.cs): your damage on that player, Kill or Assist, who landed an assist's kill
            if (e.PvpOf(f) is { } pk)
            {
                list.Add(new MeterMember(f, rank, false, false, ParserRows.NameOf(f), f.Class, ClassArt.ColorOf(f.Class), ClassArt.NameColor(f.Class),
                    Encounter.PvpFigure(pk), pk.Damage, e.BarOf(f), Encounter.PvpWord(pk), Encounter.PvpBy(pk), 0, false, false, "", 0, "", "", "", false));
                continue;
            }
            string figure; double value; string shareText;
            if (dmg)
            {
                var d = e.DpsOf(f, now);
                figure = d is { } x ? Amounts.Meter(x) : "–"; value = d ?? double.NaN;
                shareText = Encounter.Pct(e.Share(f));
            }
            else
            {
                figure = f.CombatPower > 0 ? f.CombatPower.ToString("N0", CultureInfo.InvariantCulture) : ""; value = f.CombatPower;
                shareText = f.CombatPower > 0 ? L.T("CP") : "";
            }
            string heal = "";
            // only real healing: a self-heal that all went over full read "+0/s" (Steven, 2026-11-21)
            if (dmg && f.Healing > 0) heal = e.HpsOf(f, now) is { } h ? (h >= 1 ? L.F("{0}/s", Amounts.Meter(h)) : "") : f.HealingEffective >= 1 ? Amounts.Meter(f.HealingEffective) : "";
            var (crit, back) = depth ? FightView.CritBack(f) : (null, null);
            list.Add(new MeterMember(f, rank, f.You, pin && f.You, ParserRows.NameOf(f), f.Class, ClassArt.ColorOf(f.Class), ClassArt.NameColor(f.Class),
                figure, value, dmg ? e.Share(f) : 0, shareText, dmg && f.CombatPower > 0 ? Amounts.Meter(f.CombatPower) : "", f.Deaths,
                f.Id == topDps, f.Id == topHeals, heal, healAll > 0 && f.Healing > 0 ? Math.Clamp((double)f.HealingEffective / healAll, 0, 1) : 0,
                dmg ? Amounts.Short(e.Figure(f)) : "", crit is { } c ? $"{c * 100:0}%" : "", back is { } b ? $"{b * 100:0}%" : "", !dmg));
        }
        return list;
    }

    readonly List<long> _gone = new();
    /// <summary>The row the ghost's line reads its bar from (its reader made again only for another row).</summary>
    IThemeRow? _ghostRow;
    /// <summary>The line between the party and you below it: its host kept, its line made again only when the count it says changes.</summary>
    Grid? _gapHost;
    int _gapLeft = -1;

    /// <summary>The fight now: each member's row set again in place and moved to their rank.</summary>
    public void Show(Encounter e, DateTime now)
    {
        _shownE = e; _shownAt = now;
        bool expanded = ParserRows.ExpandedPref;
        if (e.Id != _fightId || expanded != _expanded)
        {
            foreach (var s in _rows.Values) Children.Remove(s.Row.Root);
            _rows.Clear();
            _fightId = e.Id; _expanded = expanded;
        }
        var members = Of(e, now, expanded, out int all);
        Members = members;
        // the rows of members no longer shown go
        _gone.Clear();
        foreach (var id in _rows.Keys)
        {
            bool kept = false;
            foreach (var m in members) if (m.Id == id) { kept = true; break; }
            if (!kept) _gone.Add(id);
        }
        foreach (var id in _gone) { Children.Remove(_rows[id].Row.Root); _rows.Remove(id); }
        bool pin = false;
        foreach (var m in members) if (m.Pinned) { pin = true; break; }
        for (int i = 0; i < members.Count; i++)
        {
            var m = members[i];
            double y = i * _rowH + (m.Pinned ? _gapH : 0);
            bool fresh = !_rows.TryGetValue(m.Id, out var s);
            if (fresh)
            {
                var row = _make(m);
                s = new Slot { Row = row, Shift = new TranslateTransform(), Key = $"{_key}{e.Id}|{m.Id}" };
                row.Root.VerticalAlignment = VerticalAlignment.Top;
                row.Root.RenderTransform = s.Shift;
                Hover(row.Root, m.Id);
                _rows[m.Id] = s;
                Children.Add(row.Root);
            }
            var slot = s!;
            slot.Row.Set(m, new MeterContext(e, now, Moves, expanded, members.Count, slot.Key), fresh);
            // the row's place: set at once when new, else it glides there (a rank won or lost)
            if (double.IsNaN(slot.Y) || fresh || !Moves) { if (slot.Y != y || fresh) { slot.Y = y; slot.Row.Root.Margin = new Thickness(0, y, 0, 0); } slot.Shift.Y = 0; }
            else if (Math.Abs(slot.Y - y) > 0.5)
            {
                double from = slot.Y + slot.Shift.Y - y;
                slot.Y = y; slot.Row.Root.Margin = new Thickness(0, y, 0, 0);
                var sh = slot.Shift; sh.Y = from;
                Motion.Play(slot.Row.Root, 320, p => sh.Y = from * (1 - Motion.Out(p)), () => sh.Y = 0);
            }
            slot.Rank = m.Rank;
        }
        // the line between the party and you below it
        if (pin)
        {
            int left = Math.Max(0, all - members.Count);
            if (_gapHost == null) { _gapHost = new Grid { Height = _gapH, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false }; Children.Add(_gapHost); }
            if (left != _gapLeft || _gapHost.Children.Count == 0)
            {
                _gapLeft = left;
                _gapHost.Children.Clear();
                _gapHost.Children.Add(_makeGap?.Invoke(left) ?? new Border { Height = 1, Background = HudKit.B(0xFFFFFF, .14), VerticalAlignment = VerticalAlignment.Center });
            }
            var at = new Thickness(0, (members.Count - 1) * _rowH, 0, 0);
            if (_gapHost.Margin != at) _gapHost.Margin = at;
            _gapHost.Visibility = Visibility.Visible;
        }
        else if (_gapHost != null) _gapHost.Visibility = Visibility.Collapsed;
        double height = members.Count == 0 ? 0 : (members.Count - 1) * _rowH + (pin ? _gapH : 0) + _rowH;
        if (Height != height) Height = height;
        ShowGhost(e, now, members);
    }

    /// <summary>
    /// The PB ghost: on your row (where it is drawn), the ghost's line at the length its bar would have at your best's pace, the
    /// gap lit along the foot and the chip beside it; nothing added to the rows' height.
    /// </summary>
    void ShowGhost(Encounter e, DateTime now, IReadOnlyList<MeterMember> members)
    {
        var pace = PbGhost.Of(e, now);
        MeterMember? you = null;
        foreach (var m in members) if (m.You) { you = m; break; }
        PaceShown = you != null ? pace : null;
        if (_ghostLine.Parent == null) { Panel.SetZIndex(_ghostLine, 50); Children.Add(_ghostLine); }
        if (pace != null && you != null && _rows.TryGetValue(you.Id, out var slot))
        {
            var root = slot.Row.Root;
            double h = root.ActualHeight > 0 ? root.ActualHeight : !double.IsNaN(root.Height) ? root.Height : Math.Max(12, _rowH - 3);
            var at = new Thickness(0, slot.Y, 0, 0);
            if (_ghostLine.Margin != at) _ghostLine.Margin = at;
            if (_ghostLine.Height != h) _ghostLine.Height = h;
            _ghostLine.RenderTransform = slot.Shift;   // it glides with the row
            // the look's bar where it says (IThemeBarSpan), in the line's coordinates (the row's: both at the rows' left, at its top)
            var row = slot.Row;
            if (!ReferenceEquals(row, _ghostRow))
            {
                _ghostRow = row;
                _ghostLine.Bar = () => row is IThemeBarSpan { BarTrack: { } bt } && bt.On.IsVisible && row.Root.IsAncestorOf(bt.On)
                    ? new Rect(bt.On.TranslatePoint(bt.Track.TopLeft, row.Root), bt.On.TranslatePoint(bt.Track.BottomRight, row.Root)) : null;
            }
            _ghostLine.Row = row.Root;   // its words: the line never crosses them
            _ghostLine.Set(pace, you.CpOnly ? 0 : e.BarOf(you.F));
        }
        else _ghostLine.Set(null, 0);
    }

    // ---- the member's card (as the Parser's rows open it)

    void Hover(FrameworkElement root, long fid)
    {
        var card = new ToolTip { Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), HasDropShadow = false, Placement = System.Windows.Controls.Primitives.PlacementMode.Right, HorizontalOffset = 6 };
        root.ToolTip = card;
        ToolTipService.SetInitialShowDelay(root, 350);
        ToolTipService.SetShowDuration(root, 60_000);
        root.ToolTipOpening += (_, ev) =>
        {
            if (Window.GetWindow(this) is ParserOverlay { ClickThroughNow: true }) { ev.Handled = true; return; }
            if (!Fill(card, fid)) ev.Handled = true;
        };
    }

    bool Fill(ToolTip card, long fid)
    {
        var e = _shownE;
        var f = e?.Roster.FirstOrDefault(x => x.Id == fid && !x.Other);
        if (e == null || f == null) return false;
        // the look's own card (IThemeCard), else the Parser's
        FrameworkElement? content = Card != null ? (MemberCard.Of(e, f, _shownAt) is { } mc ? Card(mc) : null) : ParserRows.HoverCard(e, f, _shownAt);
        if (content == null) return false;
        card.Content = content;
        return true;
    }

    long _peekId;
    DateTime _peekSince;
    ToolTip? _peekCard;

    /// <summary>With clicks going through to the game: the pointer resting on a row opens its card, moving off closes it (ParserRows.Peek's rule).</summary>
    internal void Peek(Point? at)
    {
        long id = 0;
        if (at is { } p)
            foreach (var (fid, s) in _rows)
            {
                var r = s.Row.Root;
                if (r.Visibility != Visibility.Visible || r.ActualWidth <= 0) continue;
                var tl = r.TranslatePoint(new Point(0, 0), this);
                if (p.X >= tl.X && p.X < tl.X + r.ActualWidth && p.Y >= tl.Y && p.Y < tl.Y + r.ActualHeight) { id = fid; break; }
            }
        if (id != _peekId)
        {
            if (_peekCard is { } c) { c.IsOpen = false; _peekCard = null; }
            _peekId = id; _peekSince = DateTime.UtcNow;
            return;
        }
        if (id == 0 || _peekCard != null || (DateTime.UtcNow - _peekSince).TotalMilliseconds < ParserRows.PeekMs) return;
        if (_rows.TryGetValue(id, out var row) && row.Row.Root.ToolTip is ToolTip card && Fill(card, id))
        {
            card.PlacementTarget = row.Row.Root;
            if (!ParserRows.PeekNoPopupForTest) card.IsOpen = true;
            _peekCard = card;
        }
    }
}
