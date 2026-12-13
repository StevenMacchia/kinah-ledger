using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using KinahLedger.Parser;
using static KinahLedger.Ui.PK;

namespace KinahLedger.Ui;

/// <summary>
/// The Parser page's fight under way, set in place (2026-12-13). A live fight redraws the page up to four times a second;
/// building the strip and the group's table anew each time and laying them out from nothing took the window ~60 ms a redraw
/// in a boss pull, and the meter's redraws queued behind it (capture to screen: 95th percentile ~80 ms against a ~9 ms
/// median). Now the strip and the table are built once and remember the elements their figures are in; a redraw of the same
/// fight with the same shape (the same members in the same order, the same columns, the same tags) only sets those figures,
/// and WPF lays out just what changed. Anything else about it changed: that part is built again, exactly as before.
/// </summary>
static partial class ParserCommand
{
    // ================================================================ the strip

    /// <summary>The strip's figures, as <see cref="Strip"/> drew them, and the shape they were drawn in.</summary>
    internal sealed class StripRefs
    {
        public string Shape = "";
        public TextBlock? Clock, HpPct, Big, YouDps, YouPlace, Against, HpLeft;
        public Run? Damage;
        public string AgainstKey = "";
    }

    /// <summary>"You · 2nd of 8": your place in the group.</summary>
    static string YouPlace(FightView v, MemberView you) => L.F("You  ·  {0} of {1}", Rank(you.Rank), v.Members.Count(m => m.Damage > 0));

    /// <summary>The strip's line against your best kill of this boss and your last pull of it, or your share of the damage without them.</summary>
    static void FillAgainst(TextBlock cmp, FightView v, MemberView you)
    {
        cmp.Inlines.Clear();
        if (v.Best != null) { double d = you.Dps / v.Best.Dps - 1; cmp.Inlines.Add(R(Signed(d), 11, C(d >= 0 ? Mint : Coral), FontWeights.Bold)); cmp.Inlines.Add(R(L.T(" best"), 11, Muted)); }
        if (v.Last != null) { double d = you.Dps / v.Last.Dps - 1; if (v.Best != null) cmp.Inlines.Add(R("  ·  ", 11, Faint)); cmp.Inlines.Add(R(Signed(d), 11, C(d >= 0 ? Mint : Coral), FontWeights.Bold)); cmp.Inlines.Add(R(L.T(" last"), 11, Muted)); }
        if (v.Best == null && v.Last == null) cmp.Inlines.Add(R(L.F("{0} of the group's damage", Pct(you.Share)), 11, Muted));
    }

    /// <summary>What <see cref="FillAgainst"/> writes, as a key: the same key, the same line.</summary>
    static string AgainstKey(FightView v, MemberView you) =>
        (v.Best != null ? Signed(you.Dps / v.Best.Dps - 1) : "") + "|" + (v.Last != null ? Signed(you.Dps / v.Last.Dps - 1) : "") + "|" + (v.Best == null && v.Last == null ? Pct(you.Share) : "");

    /// <summary>
    /// Everything about the strip but its moving figures: two strips of the same shape differ only in the clock, the boss's HP,
    /// the group's DPS and damage, your DPS, place and line against your best (<see cref="UpdateStrip"/> sets those).
    /// </summary>
    static string StripShape(FightView v, CommandCtx ctx, bool live, bool extras, string? when)
    {
        var e = v.E;
        var you = v.HasDamage && v.You is { Damage: > 0 } y ? y : null;
        int near = e.Kills.Count(k => !k.Boss && !k.Yours);
        bool fights = e.ModeKind == ParserMode.Fights;
        var sb = new StringBuilder();
        sb.Append(e.Id).Append('|').Append(e.Title).Append('|').Append(e.ModeKind).Append('|').Append(live).Append(extras).Append('|').Append(when)
          .Append('|').Append(e.Tone).Append(':').Append(e.OutcomeLabel).Append('|').Append(Where(e))
          .Append('|').Append(string.Join(",", Tabs(v))).Append(':').Append(ctx.Tab).Append(ctx.Share)
          .Append('|').Append(v.HasDamage).Append(e.BossView).Append(e.TargetsSplit).Append(v.GroupDpsOrNull == null)
          .Append('|').Append(you != null).Append(you?.DpsOrNull == null).Append(v.Best != null).Append(v.Last != null)
          .Append(v.Best?.Dps).Append(v.Best?.When.Ticks).Append(':').Append(v.Last?.Dps).Append(v.Last?.When.Ticks).Append(e.Boss)
          .Append('|').Append(e.ModeKind == ParserMode.Bosses && e.BossHpLeft != null && e.BossMaxHp > 0).Append(e.Outcome == "wipe" ? $"{Math.Round((e.BossHpLeft ?? 0) * 100):0}" : "")
          .Append('|').Append(v.Deaths > 0 && (ctx.Deaths || fights) ? v.Deaths : 0).Append(',').Append(ctx.Kills && near > 0 && !fights ? near : 0)
          .Append(',').Append(fights && e.YourKills > 0 ? $"{e.YourKills}/{e.PlayerKills}" : "")
          .Append(',').Append(!v.HasDamage && ctx.Details && e.Members.Any(f => f.CombatPower > 0) ? ((int)Math.Round(e.Members.Where(f => f.CombatPower > 0).Average(f => f.CombatPower))).ToString(CultureInfo.InvariantCulture) : "")
          .Append('|').Append(e.Partial).Append(e.Partial ? WhyText(e) : "").Append('|').Append(Dark);
        return sb.ToString();
    }

    /// <summary>
    /// The strip of a fight under way set to <paramref name="v"/> in place: true when it was (the same shape), false when the
    /// strip must be built again (<see cref="Strip"/>). Kept fights are never set in place.
    /// </summary>
    internal static bool UpdateStrip(StripRefs r, FightView v, CommandCtx ctx, bool live)
    {
        if (!live || r.Clock == null || StripShape(v, ctx, live, extras: false, when: null) != r.Shape) return false;
        var e = v.E;
        var clockText = BossParser.Clock(e.Duration(v.Now));
        if (SetText(r.Clock, clockText)) AutomationProperties.SetName(r.Clock, "Time " + clockText);
        if (r.HpPct != null && e.BossHpLeft is { } hp)
        {
            if (SetText(r.HpPct, $"{Math.Round(hp * 100):0}%") | SetInk(r.HpPct, hp < 0.34 ? C(Coral) : Ink))
                AutomationProperties.SetName(r.HpPct, $"Boss HP {Math.Round(hp * 100):0}%, {Amounts.Short(Math.Max(0, e.BossHp))} left of {Amounts.Short(e.BossMaxHp)}");
        }
        if (r.Big != null && v.GroupDpsOrNull is { } g1)
        {
            Motion.Number(r.Big, $"parser|gdps|{e.Id}", g1, x => Int(x), tintRise: -1);
            AutomationProperties.SetName(r.Big, $"{Int(g1)} group DPS");
        }
        if (r.Damage != null) { var t = Amounts.Short(v.Members.Sum(m => m.Damage)); if (r.Damage.Text != t) r.Damage.Text = t; }
        if (v.HasDamage && v.You is { Damage: > 0 } you)
        {
            if (r.YouDps != null) SetText(r.YouDps, you.DpsOrNull is { } yv ? Int(yv) : "–");
            if (r.YouPlace != null) SetText(r.YouPlace, YouPlace(v, you));
            if (r.Against != null && AgainstKey(v, you) is var k && k != r.AgainstKey) { r.AgainstKey = k; FillAgainst(r.Against, v, you); }
        }
        if (r.HpLeft is { Inlines.Count: 2 } hl && hl.Inlines.FirstInline is Run fig && hl.Inlines.LastInline is Run word)
        {
            var f = Amounts.Short(Math.Max(0, e.BossHp));
            if (fig.Text != f) fig.Text = f;
            var w = " " + L.F("of {0} HP left", Amounts.Short(e.BossMaxHp));
            if (word.Text != w) word.Text = w;
        }
        return true;
    }

    /// <summary>A figure's text, set only when it differs (an unchanged figure lays nothing out again); true when it changed.</summary>
    static bool SetText(TextBlock t, string s) { if (t.Text == s) return false; t.Text = s; return true; }

    /// <summary>A figure's ink, set only when its colour differs; true when it changed.</summary>
    static bool SetInk(TextBlock t, Brush b)
    {
        if (ReferenceEquals(t.Foreground, b) || (t.Foreground is SolidColorBrush a && b is SolidColorBrush c && a.Color == c.Color && a.Opacity == c.Opacity)) return false;
        t.Foreground = b;
        return true;
    }

    // ================================================================ the group's table

    /// <summary>One row of the group's table: the elements its figures are in.</summary>
    internal sealed class RowRefs
    {
        public long Id;
        public bool You;
        public int Rank;
        /// <summary>The row as the table holds it (your gold frame, or the plain row), and its rank chip.</summary>
        public FrameworkElement? Wrapper, Chip;
        public Action<double>? Bar;
        public TextBlock? Damage, Dps, Share, Crit, Max;
        public Grid? Row;
        public FrameworkElement? Spark;
        public int SparkCol;
        public string SparkSig = "";
    }

    /// <summary>The group's table, as <see cref="GroupBody"/> drew it: its shape, its rows' figures and its foot (the coverage line).</summary>
    internal sealed class GroupRefs
    {
        public string Shape = "";
        public Panel? Body;
        /// <summary>The hairlines between rows.</summary>
        public List<FrameworkElement> Rules = new();
        /// <summary>The rows in the order shown, and where the first sits in the table (after the head's lines).</summary>
        public List<RowRefs> Rows = new();
        public int RowsStart;
        public FrameworkElement? Foot;
    }

    /// <summary>The columns the table draws at a width: damage, its own column, crit, max hit, the DPS over time (the least needed going first).</summary>
    static (bool Dmg, bool DmgCol, bool Crit, bool Max, bool Spark) GroupCols(FightView v, CommandCtx ctx, bool detail, double width)
    {
        bool dmg = v.HasDamage, dmgCol = dmg && (detail || ctx.Details), crit = v.HasCrit, max = v.HasMax, spark = v.HasTimeline;
        double Need() => 20 + 30 + 38 + GroupNameMin + (dmgCol ? 70 : 0) + (dmg ? 126 : 0) + (crit ? 52 : 0) + (max ? 62 : 0) + (spark ? 80 : 0) + 18;
        if (Need() > width) spark = false;
        if (Need() > width) max = false;
        if (Need() > width) crit = false;
        if (Need() > width) dmgCol = false;
        return (dmg, dmgCol, crit, max, spark);
    }

    /// <summary>The table's rows: a live pull's members with damage (all of them before any member's hit lands: an empty Max threw and blanked the page, 2026-11-18).</summary>
    static List<MemberView> GroupRows(FightView v, bool live, bool dmg)
    {
        var rows = (live && dmg ? v.Members.Where(m => m.Damage > 0) : v.Members).ToList();
        if (rows.Count == 0) rows = v.Members.ToList();
        return rows;
    }

    static double GroupTop(List<MemberView> rows, bool dmg) => Math.Max(1, rows.Select(m => dmg ? (double)m.Damage : m.F.CombatPower).DefaultIfEmpty(0).Max());
    static double SparkMax(List<MemberView> rows) => rows.Select(m => m.PerSecond is { Count: > 0 } p ? Smooth(p.Select(x => (double)x).ToList()).Max() : 0).DefaultIfEmpty(0).Max();

    static string DpsTip(FightView v, MemberView m)
    {
        var e = v.E;
        return L.F("{0} damage in {1}{2}{3}", Amounts.Short(m.Damage), BossParser.Clock(TimeSpan.FromSeconds(e.DpsSeconds(m.F, v.Now))), Encounter.ActiveBasis ? L.T(" active") : "", e.BossView ? L.T(", to the boss") : "");
    }

    /// <summary>A row's DPS over time: its seconds smoothed, on the scale of the group's highest.</summary>
    static FrameworkElement RowSpark(MemberView m, List<long> ps, double smax)
    {
        var sp = Spark(Smooth(ps.Select(x => (double)x).ToList()), 72, 26, m.You ? Gold : ClassArt.ColorOf(m.F.Class), smax, m.You ? 1.8 : 1.3, glow: m.You);
        sp.HorizontalAlignment = HorizontalAlignment.Right;
        return sp;
    }

    /// <summary>What a row's sparkline is drawn from: its seconds (they only ever grow) and the scale.</summary>
    static string SparkSig(List<long> ps, double smax)
    {
        long sum = 0;
        foreach (var x in ps) sum += x;
        return $"{ps.Count}:{sum}:{smax.ToString("R", CultureInfo.InvariantCulture)}";
    }

    /// <summary><see cref="PK.Bar"/>'s bar, its share settable after it is drawn (<paramref name="set"/>).</summary>
    static Grid SetBar(double share, Color c, double h, Brush track, bool glow, out Action<double> set)
    {
        var g = new Grid { Height = h };
        g.Children.Add(new Border { CornerRadius = new CornerRadius(h / 2), Background = track });
        var fill = new Border { CornerRadius = new CornerRadius(h / 2), HorizontalAlignment = HorizontalAlignment.Left, Background = C(c), Effect = glow ? new DropShadowEffect { Color = c, BlurRadius = 8, ShadowDepth = 0, Opacity = 0.55 } : null };
        fill.Child = new Border { CornerRadius = new CornerRadius(h / 2), Margin = new Thickness(1, 1, 1, 0), Background = new LinearGradientBrush(Color.FromArgb(0x55, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90) };
        g.Children.Add(fill);
        double now = share;
        void Apply() => fill.Width = now <= 0.001 ? 0 : Math.Max(h, g.ActualWidth * Math.Clamp(now, 0, 1));
        g.SizeChanged += (_, _) => Apply();
        set = s => { if (s == now) return; now = s; if (g.IsLoaded || g.ActualWidth > 0) Apply(); };
        return g;
    }

    /// <summary>
    /// Everything about the table but its moving figures (each row's damage bar, damage, DPS, share, crit, max hit and DPS over
    /// time) and its order (a swap of places moves the rows, <see cref="Reorder"/>): the width and the columns it gives, the
    /// head's line and buttons, the rows (who, their tags), the foot.
    /// </summary>
    static string GroupShape(FightView v, CommandCtx ctx, bool live, bool detail, double width, FrameworkElement? gh, FrameworkElement? copy, FrameworkElement? foot)
    {
        var (dmg, dmgCol, crit, max, spark) = GroupCols(v, ctx, detail, width);
        var sb = new StringBuilder();
        sb.Append(v.E.Id).Append('|').Append(live).Append(detail).Append(ctx.Details).Append(ctx.Deaths).Append(ctx.Share).Append('|').Append(width.ToString("R", CultureInfo.InvariantCulture))
          .Append('|').Append(dmg).Append(dmgCol).Append(crit).Append(max).Append(spark).Append(Dark)
          .Append('|').Append(gh == null ? "-" : gh is TextBlock gt ? gt.Text : gh.GetType().Name)
          .Append('|').Append(copy == null ? -1 : copy is Panel cp ? cp.Children.Count : 0)
          .Append('|').Append(foot != null);
        var rows = GroupRows(v, live, dmg);
        // the rows by who they are, not their place; two rows of one id (never seen) keep their places in the shape
        bool distinct = rows.Select(m => m.F.Id).Distinct().Count() == rows.Count;
        foreach (var m in distinct ? rows.OrderBy(m => m.F.Id).ToList() : rows)
        {
            sb.Append("|r").Append(m.F.Id).Append(':').Append(ParserRows.NameOf(m.F)).Append(':').Append(m.F.Name.Length > 0).Append(':').Append(m.F.Class).Append(':').Append(m.You).Append(':').Append(distinct ? 0 : m.Rank)
              .Append(':').Append(m.Deaths).Append(':').Append(m.DeathLog.Count).Append(':').Append(m.DeathLog.Sum(d => d.Last.Count))
              .Append(':').Append(m.F.Late).Append(m.F.JoinedAt?.Ticks).Append(':').Append(m.F.Gone).Append(m.F.LeftAt?.Ticks)
              .Append(':').Append(m.Damage <= 0).Append(m.Abilities.Count > 0).Append(m.DpsOrNull == null).Append(m.PerSecond is { Count: > 1 })
              .Append(':').Append(m.F.CombatPower).Append(':').Append(m.F.ItemLevel);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The table of a fight under way set to <paramref name="v"/> in place: true when it was (the same shape), false when it
    /// must be built again (<see cref="GroupBody"/>).
    /// </summary>
    static bool UpdateGroup(GroupRefs r, FightView v, CommandCtx ctx, bool live, bool detail, double width)
    {
        if (!live || r.Body == null) return false;
        var e = v.E;
        var gh = ctx.GroupHead(e);
        var copy = ctx.Share ? null : ctx.Copy(ParserShare.Group);
        var foot = ctx.GroupFoot(e);
        if (GroupShape(v, ctx, live, detail, width, gh, copy, foot) != r.Shape) return false;
        var (dmg, _, _, _, spark) = GroupCols(v, ctx, detail, width);
        var rows = GroupRows(v, live, dmg);
        if (rows.Count != r.Rows.Count) return false;
        if (!rows.Select(m => m.F.Id).SequenceEqual(r.Rows.Select(x => x.Id)) && !Reorder(r, rows, dmg)) return false;
        double top = GroupTop(rows, dmg);
        double smax = spark ? SparkMax(rows) : 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var m = rows[i]; var rr = r.Rows[i];
            rr.Bar?.Invoke(m.Damage / top);
            if (rr.Damage != null) SetText(rr.Damage, Amounts.Short(m.Damage));
            if (rr.Dps != null)
            {
                string dtext = m.DpsOrNull is { } dv ? Int(dv) : "–";
                if (m.DpsOrNull is { } dv2) Motion.Number(rr.Dps, $"parser|dps|{e.Id}|{m.F.Id}", dv2, x => Int(x), tintRise: -1);
                var tip = DpsTip(v, m);
                if (rr.Dps.ToolTip as string != tip) rr.Dps.ToolTip = tip;
                AutomationProperties.SetName(rr.Dps, $"{dtext} DPS, {Pct(m.Share)} of the damage");
            }
            if (rr.Share != null) SetText(rr.Share, Pct(m.Share));
            if (rr.Crit != null) SetText(rr.Crit, m.Crit is { } cr ? Pct(cr) : "–");
            if (rr.Max != null) SetText(rr.Max, m.MaxHit is { } mx ? Amounts.Short(mx) : "–");
            if (rr.Spark != null && rr.Row != null && m.PerSecond is { Count: > 1 } ps && SparkSig(ps, smax) is var sig && sig != rr.SparkSig)
            {
                int at = rr.Row.Children.IndexOf(rr.Spark);
                var sp = Col(RowSpark(m, ps, smax), rr.SparkCol);
                if (at >= 0) { rr.Row.Children.RemoveAt(at); rr.Row.Children.Insert(at, sp); } else rr.Row.Children.Add(sp);
                rr.Spark = sp; rr.SparkSig = sig;
            }
        }
        // the coverage line: a new one where its words, hover or tone moved
        if (foot is TextBlock nf && r.Foot is TextBlock of && (nf.Text != of.Text || nf.ToolTip as string != of.ToolTip as string || !ReferenceEquals(nf.Foreground, of.Foreground)
            || AutomationProperties.GetName(nf) != AutomationProperties.GetName(of)))
        {
            if (r.Body is not RowStack rs || !rs.Replace(of, M(nf, 12, 8, 12, 0))) return false;
            r.Foot = nf;
        }
        else if (foot != null && foot is not TextBlock) return false;
        return true;
    }

    /// <summary>
    /// The rows moved to the group's new order (a swap of places): each row element moved, not built again, its rank chip
    /// redrawn with its new place, the hairlines between rows where the order puts them (none beside your framed row).
    /// </summary>
    static bool Reorder(GroupRefs r, List<MemberView> rows, bool dmg)
    {
        if (r.Body is not RowStack body) return false;
        var byId = r.Rows.ToDictionary(x => x.Id);
        if (rows.Any(m => !byId.ContainsKey(m.F.Id)) || r.Rows.Any(x => x.Wrapper == null)) return false;
        var shown = body.Shown.ToList();
        int first = shown.IndexOf(r.Rows[0].Wrapper!);
        if (first < 0) return false;
        var order = shown.Take(first).ToList();
        var rows2 = new List<RowRefs>(rows.Count);
        int rule = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var m = rows[i]; var rr = byId[m.F.Id];
            if (dmg && rr.Rank != m.Rank && rr.Chip != null && rr.Row != null)
            {
                int ci = rr.Row.Children.IndexOf(rr.Chip);
                var chip = RankChip(m.Rank, m.F.Class, 22, you: m.You);
                if (ci >= 0) { rr.Row.Children.RemoveAt(ci); rr.Row.Children.Insert(ci, chip); } else rr.Row.Children.Insert(0, chip);
                rr.Chip = chip;
            }
            rr.Rank = m.Rank;
            order.Add(rr.Wrapper!);
            if (i < rows.Count - 1 && !m.You && !rows[i + 1].You)
            {
                // the hairlines already there serve again; a new one only when the order needs more
                if (rule == r.Rules.Count) { var nr = RowRule(); r.Rules.Add(nr); body.Children.Add(nr); }
                order.Add(r.Rules[rule++]);
            }
            rows2.Add(rr);
        }
        while (r.Rules.Count > rule) { body.Children.Remove(r.Rules[^1]); r.Rules.RemoveAt(r.Rules.Count - 1); }
        if (r.Foot != null) order.Add(r.Foot);
        body.SetOrder(order);
        r.Rows = rows2;
        Reorders++;
        return true;
    }
    /// <summary>Times the table's rows were moved to a new order (parser-latency's profile).</summary>
    internal static int Reorders;

    /// <summary>
    /// A vertical stack laid out exactly as a StackPanel lays out its children, in an order of its own: the group's rows change
    /// places by a new order (<see cref="SetOrder"/>), never leaving the panel, so a swap lays out nothing again but where
    /// each row sits (a row taken out and put back is measured anew: ~28 ms a swap for 8 rows, 2026-12-13). Its children
    /// collection keeps the order they came in (the rows don't overlap: nothing draws over another).
    /// </summary>
    internal sealed class RowStack : Panel
    {
        List<UIElement>? _order;
        public IEnumerable<UIElement> Shown => _order ?? InternalChildren.Cast<UIElement>();
        /// <summary>The children in the order they show (every child once).</summary>
        public void SetOrder(List<UIElement> order) { _order = order; InvalidateArrange(); }
        /// <summary>One child for another in its place; false when it isn't one.</summary>
        public bool Replace(UIElement old, UIElement now)
        {
            int at = InternalChildren.IndexOf(old);
            if (at < 0) return false;
            InternalChildren.RemoveAt(at); InternalChildren.Insert(at, now);
            if (_order != null) { int o = _order.IndexOf(old); if (o >= 0) _order[o] = now; else _order.Add(now); }
            return true;
        }
        protected override Size MeasureOverride(Size available)
        {
            var slot = new Size(available.Width, double.PositiveInfinity);
            double w = 0, h = 0;
            foreach (UIElement c in InternalChildren) { c.Measure(slot); w = Math.Max(w, c.DesiredSize.Width); h += c.DesiredSize.Height; }
            return new Size(w, h);
        }
        protected override Size ArrangeOverride(Size final)
        {
            double y = 0;
            foreach (var c in Shown) { var d = c.DesiredSize; c.Arrange(new Rect(0, y, Math.Max(final.Width, d.Width), d.Height)); y += d.Height; }
            return final;
        }
    }

    /// <summary>
    /// The group's table of a fight under way, kept between redraws (the Graphs and Group tabs): built once as
    /// <see cref="Group"/> builds it (glass, the table for the width it has, again when that changes), then each redraw sets
    /// its figures in place (<see cref="UpdateGroup"/>), or builds the table again when its shape changed.
    /// </summary>
    internal sealed class LiveGroup
    {
        readonly Border _holder = new();
        readonly bool _live, _detail;
        FightView _v;
        CommandCtx _ctx;
        double _at;
        GroupRefs? _refs;
        public Border Root { get; }
        /// <summary>Times the table was built and set in place (parser-latency's profile).</summary>
        public static int Builds, Updates;

        public LiveGroup(FightView v, CommandCtx ctx, bool live, bool detail)
        {
            _v = v; _ctx = ctx; _live = live; _detail = detail;
            _at = LastWidth.TryGetValue("group", out var known) ? known : double.NaN;
            Build();
            _holder.SizeChanged += (_, e) =>
            {
                double w = Math.Round(e.NewSize.Width);
                if (w < 1 || w == _at) return;
                _at = w; LastWidth["group"] = w;
                Build();
            };
            Root = Glass(_holder, new Thickness(6, 12, 6, 10), 14);
        }

        double Width => double.IsNaN(_at) ? double.PositiveInfinity : _at;

        void Build()
        {
            Builds++;
            var r = new GroupRefs();
            _holder.Child = GroupBody(_v, _ctx, _live, _detail, Width, r);
            _refs = r;
        }

        public void Show(FightView v, CommandCtx ctx)
        {
            _v = v; _ctx = ctx;
            if (_refs != null && UpdateGroup(_refs, v, ctx, _live, _detail, Width)) { Updates++; return; }
            Build();
        }
    }
}
