using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KinahLedger.Parser;
using static KinahLedger.Ui.HudKit;

namespace KinahLedger.Ui;

sealed partial class HudModernFade
{
    /// <summary>A name of up to this many characters always shows whole (the crowding rule's floor).</summary>
    const int NameKeep = 10;

    /// <summary>A text's width in a block's own face, size and weight (a figure column sized for its widest form).</summary>
    static double TextW(TextBlock like, string s)
    {
        var probe = new TextBlock { Text = s, FontFamily = like.FontFamily, FontSize = like.FontSize, FontWeight = like.FontWeight, FontStretch = like.FontStretch, Padding = like.Padding };
        TextOptions.SetTextFormattingMode(probe, TextFormattingMode.Display);
        System.Windows.Documents.Typography.SetNumeralAlignment(probe, FontNumeralAlignment.Tabular);
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Ceiling(probe.DesiredSize.Width);
    }

    /// <summary>A figure column's width: the widest of <paramref name="forms"/>, the block's margins and a pixel of air.</summary>
    static double FigCol(TextBlock fig, params string[] forms) => forms.Max(f => TextW(fig, f)) + fig.Margin.Left + fig.Margin.Right + 1;

    /// <summary>A member's bar, 0 to 1, against the fight's top (by Combat Power before any damage).</summary>
    static double BarOf(MeterMember m, MeterContext c) => c.E.BarOf(m.F);   // against the top member's: the top bar full, the rest in proportion (2026-11-20)

    /// <summary>The fight's foot under its hairline: "Total 622.4M" at the left, the group's word and figure at the right, the AVG mark on a held average.</summary>
    FrameworkElement Foot(Encounter e, DateTime now)
    {
        var (total, word, group, held) = FootOf(e, now);
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        System.Windows.Documents.Run? figRun = null;
        TextBlock Pair(string w, string fig)
        {
            var t = new TextBlock { FontFamily = Mod.Face, FontSize = 11, FontWeight = FontWeights.Medium, Foreground = Frozen(Mod.A(Colors.White, .86)), VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
            t.Inlines.Add(new System.Windows.Documents.Run(w + " "));
            t.Inlines.Add(figRun = new System.Windows.Documents.Run(fig) { FontWeight = FontWeights.Bold, Foreground = White, FontSize = 12 });
            return t;
        }
        var tp = Pair(L.T("Total"), total);
        var totalRun = figRun!;
        EnergyMark.After(tp, 11, Frozen(Mod.A(Colors.White, .72)));   // Odyle Energy (Ui/EnergyMark.cs)
        g.Children.Add(tp);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        System.Windows.Documents.Run? groupRun = null;
        if (word.Length > 0) { right.Children.Add(Pair(word, group)); groupRun = figRun; }
        if (held)
        {
            var avg = Mark(L.T("AVG"), size: 8.5); avg.Tag = "avg-badge"; avg.ToolTip = L.T(Encounter.AvgBadge); avg.Margin = new Thickness(5, 0, 0, 0);
            right.Children.Add(avg);
        }
        Grid.SetColumn(right, 1); g.Children.Add(right);
        return _footIn.Drawn(AsFoot(Lit(g), e, now), e, now, s => FightInPlace.Put(totalRun, s), groupRun == null ? null : s => FightInPlace.Put(groupRun, s));
    }

    /// <summary>The line between the party and you pinned below it: "2 MORE", small and quiet.</summary>
    static FrameworkElement GapLine(int left)
    {
        var t = Tt(left > 0 ? L.F("{0} more", left).ToUpperInvariant() : "·", 9, Frozen(Mod.A(Colors.White, .82)), FontWeights.SemiBold);
        t.HorizontalAlignment = HorizontalAlignment.Center;
        var lit = Lit(t);
        lit.HorizontalAlignment = HorizontalAlignment.Center;
        return lit;
    }

    /// <summary>
    /// One member as a soft class wash fading out to the right (the mock-up's Fade row): the wash runs from the row's left for
    /// the member's part of the top (rounded at its left, ~62% colour, ~38% at 70% of its length, then gone). On it, straight
    /// over the game in shaded white: the rank, the class's art in a thin white ring, the name, Combat Power small, the marks
    /// (★ DPS, a healer's ✚, deaths, YOU), a healer's healing a second in mint, the DPS big and the share small at the right.
    /// You: a thin white bar at the row's left edge. Short of room the CP goes first, then the share; a name keeps at least
    /// ten characters; a figure is never cut (Mod.Fit).
    /// </summary>
    sealed class FadeRow : IThemeRow, IThemeBarSpan
    {
        public const double H = 29, Pitch = 32;
        const double Pad = 8;
        readonly Grid _root = new() { Height = H };
        readonly TacSketch _wash;
        readonly Grid _words = new() { Margin = new Thickness(Pad, 0, Pad, 0) };
        readonly TextBlock _rank = Tt("", 12, White, FontWeights.Bold), _name = Tt("", 13, White, FontWeights.Bold), _cp = Tt("", 9.5, Frozen(Mod.A(Colors.White, .74)), FontWeights.SemiBold),
            _heal = Tt("", 11, Mint2, FontWeights.Bold), _dps = Tt("", 16.5, White, FontWeights.Bold), _share = Tt("", 10.5, Frozen(Mod.A(Colors.White, .88)), FontWeights.SemiBold),
            _dmg = Tt("", 11, Soft, FontWeights.SemiBold), _crit = Tt("", 10.5, Soft, FontWeights.SemiBold);
        readonly StackPanel _line = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        readonly Border _iconHost = new() { Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        readonly List<FrameworkElement> _marks = new();
        readonly double _dpsW, _shareW, _dmgW, _critW;
        string _cls = "\0";
        MeterMember? _m;
        double _bar;
        bool _expanded, _shareOn = true;

        public FrameworkElement Root => _root;

        /// <summary>The wash runs the whole width and height of its art (Draw: s.Width * bar).</summary>
        public (FrameworkElement On, Rect Track)? BarTrack => _wash.ActualWidth <= 0 ? null : (_wash, new Rect(0, 0, _wash.ActualWidth, _wash.ActualHeight));

        public FadeRow()
        {
            _dps.Tag = "row-dps"; _share.Tag = "row-share"; _heal.Tag = "heal-figures"; _cp.Tag = "cp";
            _dps.HorizontalAlignment = _share.HorizontalAlignment = _dmg.HorizontalAlignment = _crit.HorizontalAlignment = HorizontalAlignment.Right;
            _share.Margin = new Thickness(0, 2, 0, 0); _dmg.Margin = new Thickness(0, 1, 0, 0); _crit.Margin = new Thickness(0, 1, 0, 0);
            _heal.Margin = new Thickness(6, 1, 0, 0);
            // the columns: rank, the class art, the name's line (the rest), heal, the DPS, the share; expanded, the damage and the crit rate
            _dpsW = FigCol(_dps, "888.8K") + 4; _shareW = FigCol(_share, "88.8%", "100%", L.T("CP")) + 6;
            _dmgW = FigCol(_dmg, "888.88M") + 8; _critW = FigCol(_crit, "88%") + 8;
            foreach (var w in new[] { 17.0, 25, double.NaN, 0, _dpsW, _shareW, 0, 0 })
                _words.ColumnDefinitions.Add(new ColumnDefinition { Width = double.IsNaN(w) ? new GridLength(1, GridUnitType.Star) : w == 0 ? GridLength.Auto : new GridLength(w) });
            _words.ColumnDefinitions[6].Width = new GridLength(0); _words.ColumnDefinitions[7].Width = new GridLength(0);
            _wash = new TacSketch(Draw);
            _root.Children.Add(_wash);
            _rank.HorizontalAlignment = HorizontalAlignment.Center;
            Put(_rank, 0); Put(_iconHost, 1); Put(_line, 2); Put(_heal, 3); Put(_dps, 4); Put(_share, 5); Put(_dmg, 6); Put(_crit, 7);
            _name.TextTrimming = TextTrimming.CharacterEllipsis;
            _cp.Margin = new Thickness(5, 2, 0, 0);
            _line.Children.Add(_name); _line.Children.Add(_cp);
            _root.Children.Add(Lit(_words));
            _root.SizeChanged += (_, _) => Fit();
        }

        void Put(FrameworkElement el, int col) { Grid.SetColumn(el, col); _words.Children.Add(el); }

        // what this row last set (2026-12-13: a set sets only what changed; the marks, the figure column's width and the
        // crowding rule's measures were made again on every set, up to 25 a second)
        readonly FitInputs _fitIn = new();
        int _marksAt = -1;
        readonly FigureWidth _dpsFig = new();
        (Color Tone, bool You)? _artAt;
        Action<double>? _applyBar;
        string? _barKey, _barKeyOf;

        public void Set(MeterMember m, MeterContext c, bool fresh)
        {
            _m = m;
            if (_expanded != c.Expanded)
            {
                _expanded = c.Expanded;
                _words.ColumnDefinitions[6].Width = new GridLength(c.Expanded ? _dmgW : 0);
                _words.ColumnDefinitions[7].Width = new GridLength(c.Expanded ? _critW : 0);
            }
            _rank.Text = m.RankText();
            if (m.Class != _cls)
            {
                _cls = m.Class;
                var icon = ThemeText.Icon(m.Class, 17, m.Name);
                if (icon is Border b) { b.BorderBrush = Frozen(Mod.A(Colors.White, .75)); b.BorderThickness = new Thickness(1); }
                _iconHost.Child = icon;
            }
            _name.Text = m.Name;
            _cp.Text = m.Cp;
            // the marks after the name: ★ DPS, a healer's ✚, deaths, YOU (kept whole: the name and the CP give way first); made
            // again only when they change
            int marks = RowDraw.Marks(m);
            if (marks != _marksAt)
            {
                _marksAt = marks;
                foreach (var mk in _marks) _line.Children.Remove(mk);
                _marks.Clear();
                void Add(FrameworkElement el) { el.Margin = new Thickness(5, 0, 0, 0); _line.Children.Add(el); _marks.Add(el); }
                if (m.TopDps) { var t = Mark("★ " + L.T("DPS")); t.Tag = "top-dps"; t.ToolTip = L.T("Top DPS"); Add(t); }
                if (m.TopHeals) { var t = Mark("✚", MarkMint, MarkMintC); t.Tag = "top-heals"; t.ToolTip = L.T("Top heals"); Add(t); }
                if (m.Deaths > 0) { var d = Tt($"✕{m.Deaths}", 10, Coral, FontWeights.Bold); d.Tag = "deaths"; Add(d); }
                if (m.You) { var y = Mark(L.T("YOU"), filled: true); y.Tag = "you"; Add(y); }
            }
            _heal.Text = m.Heal.Length > 0 ? "+" + m.Heal : "";
            _heal.Visibility = m.Heal.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _dps.Text = m.Figure;
            // a wider figure (Combat Power before the first hit, "167,548") widens its column: never a digit cut (measured again
            // only for a figure of another shape: TextW lays digits out tabular)
            double col = Math.Max(_dpsW, _dpsFig.Of(_dps, m.Figure, TextW) + 4);
            if (_words.ColumnDefinitions[4].Width.Value != col) _words.ColumnDefinitions[4].Width = new GridLength(col);
            _share.Text = m.ShareText;
            _dmg.Text = c.Expanded ? m.Damage : "";
            _crit.Text = c.Expanded ? m.Crit : "";
            // the crowding rule, worked out again only when what it measures changed (the row's width calls it itself)
            if (_fitIn.Changed(m, c.Expanded, col, RowDraw.Tabular(_heal), RowWords.Heal, healLike: _heal))
            {
                if (_root.ActualWidth <= 0) _fitIn.Forget();
                Fit();
            }
            if (!ReferenceEquals(_barKeyOf, c.Key)) { _barKeyOf = c.Key; _barKey = c.Key + "|bar"; }
            _applyBar ??= v => { if (v == _bar) return; _bar = v; _wash.InvalidateVisual(); };
            double share = BarOf(m, c);
            if (c.Moves) Motion.Slide(_wash, _barKey!, share, _applyBar); else _applyBar(share);   // (ModernLook.SlideBar, its key kept)
            // the wash drawn again for what it shows besides its length (the slide draws that)
            var art = (m.ClassColor, m.You);
            if (_artAt != art) { _artAt = art; _wash.InvalidateVisual(); }
        }

        /// <summary>The crowding rule (Mod.Fit): the CP goes first, then the share; the name keeps at least ten characters.</summary>
        void Fit()
        {
            double total = _root.ActualWidth;
            if (total <= 0) return;
            var cols = _words.ColumnDefinitions;
            double heal = _heal.Visibility == Visibility.Visible ? Mod.W(_heal) + _heal.Margin.Left : 0;
            double room = total - 2 * Pad - cols[0].Width.Value - cols[1].Width.Value - heal - cols[4].Width.Value - cols[6].Width.Value - cols[7].Width.Value - 2;
            double min = _name.Text.Length <= NameKeep ? TextW(_name, _name.Text) : TextW(_name, _name.Text[..NameKeep] + "…") + 1;
            var (cp, share) = Mod.Fit(_name, room, _cp.Text.Length > 0 ? _cp : null, _marks, _shareW, min);
            _cp.Visibility = cp ? Visibility.Visible : Visibility.Collapsed;
            if (share != _shareOn || cols[5].Width.Value != (share ? _shareW : 0))
            {
                _shareOn = share;
                cols[5].Width = new GridLength(share ? _shareW : 0);
            }
            _share.Visibility = share ? Visibility.Visible : Visibility.Collapsed;
        }

        void Draw(DrawingContext dc, Size s)
        {
            if (_m is not { } m || s.Width < 20) return;
            double fx = s.Width * Math.Clamp(_bar, 0, 1);
            var c = m.ClassColor;
            // the wash: the class's colour from the left, fading out by the end of the member's part
            if (fx > .5) Wash(dc, new Rect(0, 0, fx, s.Height), c, .62, .38, 6);
            // you: a thin white bar at the row's left edge, inside the wash's rounded corner
            if (m.You)
            {
                dc.PushClip(new RectangleGeometry(new Rect(0, 0, Math.Max(fx, 12) + 6, s.Height), 6, 6));
                dc.DrawRectangle(White, null, new Rect(0, 0, 3, s.Height));
                dc.Pop();
            }
        }
    }
}
