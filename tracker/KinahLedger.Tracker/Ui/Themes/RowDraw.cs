using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace KinahLedger.Ui;

/// <summary>
/// What a theme row's <see cref="IThemeRow.Set"/> compares to set only what changed (2026-12-13, the pattern of Hype's rows in
/// 1.0.74): a row is set up to 25 times a second, and its marks, its crowding rule's measures and its art's redraw were each
/// made again on every set though they depend on things that change a few times a fight.
/// </summary>
static class RowDraw
{
    /// <summary>Two figures that lay out as wide: as long, their digits where each other's are (tabular), every other character the same.</summary>
    public static bool SameShape(string? a, string? b)
    {
        if (a == null || b == null) return a == b;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i] && !(char.IsAsciiDigit(a[i]) && char.IsAsciiDigit(b[i]))) return false;
        return true;
    }

    static readonly Dictionary<(FontFamily, FontWeight, FontStyle, FontStretch, double, FontNumeralAlignment), bool> TabularOf = new();

    /// <summary>
    /// Whether <paramref name="t"/>'s digits are all as wide (its face, weight, size and numeral alignment; measured once for
    /// each): then two figures of the same shape (<see cref="SameShape"/>) lay out as wide.
    /// </summary>
    /// <param name="probe">As a look's TextW probe lays it out: tabular numerals asked for, whatever <paramref name="t"/> asks.</param>
    public static bool Tabular(TextBlock t, bool probe = false)
    {
        var na = probe ? FontNumeralAlignment.Tabular : Typography.GetNumeralAlignment(t);
        var key = (t.FontFamily, t.FontWeight, t.FontStyle, t.FontStretch, t.FontSize, na);
        if (TabularOf.TryGetValue(key, out var on)) return on;
        var p = new TextBlock { FontFamily = t.FontFamily, FontWeight = t.FontWeight, FontStyle = t.FontStyle, FontStretch = t.FontStretch, FontSize = t.FontSize };
        Typography.SetNumeralAlignment(p, na);
        double w0 = double.NaN;
        on = true;
        for (char d = '0'; d <= '9' && on; d++)
        {
            p.Text = new string(d, 4);
            p.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            if (double.IsNaN(w0)) w0 = p.DesiredSize.Width;
            else on = Math.Abs(p.DesiredSize.Width - w0) < .01;
        }
        return TabularOf[key] = on;
    }

    /// <summary>A text's width in <paramref name="like"/>'s face, size and weight, as its own digits lay out (no numeral alignment asked).</summary>
    public static double TextW(TextBlock like, string s)
    {
        if (s.Length == 0) return 0;
        var face = new Typeface(like.FontFamily, like.FontStyle, like.FontWeight, like.FontStretch);
        return new FormattedText(s, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, like.FontSize, Brushes.Black, 1.0).WidthIncludingTrailingWhitespace;
    }

    /// <summary>The marks a row, as one number: ★ DPS, ✚ heals, YOU, the deaths.</summary>
    public static int Marks(MeterMember m) => (m.TopDps ? 1 : 0) | (m.TopHeals ? 2 : 0) | (m.You ? 4 : 0) | (Math.Max(0, m.Deaths) << 3);
}

/// <summary>The figures a row's crowding rule measures (<see cref="FitInputs.Changed"/>): those it does not are not compared.</summary>
[Flags]
enum RowWords { None = 0, Figure = 1, Share = 2, Heal = 4, Detail = 8, All = Figure | Share | Heal | Detail }

/// <summary>
/// The words a row's crowding rule measures, as last measured: <see cref="Changed"/> says whether any of them changed (a figure
/// only when it changes shape where the face's digits are tabular, so "4.1K" and "9.8K" are as wide; else when its width
/// does, or letter for letter). The row's width is not in it: a row fits itself again when its size changes (its SizeChanged).
/// </summary>
sealed class FitInputs
{
    string? _name, _cp, _figure, _share, _heal, _damage, _crit;
    double _figureW = double.NaN, _healW = double.NaN, _damageW = double.NaN, _critW = double.NaN;
    int _marks = -1, _rank = int.MinValue;
    bool _expanded, _cpOnly;
    double _extra = double.NaN;

    /// <param name="extra">Anything else the look's rule reads (the meter's width, a size), as a number.</param>
    /// <param name="tabular">The row's figures lay out by shape (<see cref="RowDraw.Tabular"/>); false compares them by width (a
    /// block given for it) or letter for letter.</param>
    /// <param name="measured">The figures the rule measures (the others, in columns of their own, are not compared).</param>
    /// <param name="figureLike">The DPS figure's block, to compare its width when the digits are not tabular.</param>
    /// <param name="healLike">The heal figure's block, likewise.</param>
    /// <param name="detailLike">The damage and crit's block, likewise.</param>
    public bool Changed(MeterMember m, bool expanded, double extra = 0, bool tabular = true, RowWords measured = RowWords.All,
        TextBlock? figureLike = null, TextBlock? healLike = null, TextBlock? detailLike = null)
    {
        int rank = m.Died ? -1 : !tabular ? 1000 + m.Rank : m.Rank < 10 ? 1 : m.Rank < 100 ? 2 : 3;   // the rank's digits (tabular), else the rank
        int marks = RowDraw.Marks(m);
        bool fig = (measured & RowWords.Figure) != 0, share = (measured & RowWords.Share) != 0, heal = (measured & RowWords.Heal) != 0, detail = (measured & RowWords.Detail) != 0;
        double figureW = fig && !tabular && figureLike != null ? RowDraw.TextW(figureLike, m.Figure) : double.NaN;
        double healW = heal && !tabular && healLike != null ? RowDraw.TextW(healLike, m.Heal) : double.NaN;
        double damageW = detail && !tabular && detailLike != null ? RowDraw.TextW(detailLike, m.Damage) : double.NaN;
        double critW = detail && !tabular && detailLike != null ? RowDraw.TextW(detailLike, m.Crit) : double.NaN;
        if (_name == m.Name && _cp == m.Cp && _marks == marks && _expanded == expanded && _cpOnly == m.CpOnly && _extra.Equals(extra) && _rank == rank
            && (!fig || (double.IsNaN(figureW) ? Same(_figure, m.Figure, tabular) : figureW.Equals(_figureW))) && (!share || Same(_share, m.ShareText, tabular))
            && (!heal || (double.IsNaN(healW) ? Same(_heal, m.Heal, tabular) : healW.Equals(_healW)))
            && (!detail || (double.IsNaN(damageW) ? Same(_damage, m.Damage, tabular) && Same(_crit, m.Crit, tabular) : damageW.Equals(_damageW) && critW.Equals(_critW))))
            return false;
        _name = m.Name; _cp = m.Cp; _marks = marks; _expanded = expanded; _cpOnly = m.CpOnly; _extra = extra;
        _rank = rank; _figure = m.Figure; _share = m.ShareText; _heal = m.Heal; _damage = m.Damage; _crit = m.Crit;
        _figureW = figureW; _healW = healW; _damageW = damageW; _critW = critW;
        return true;
    }

    static bool Same(string? a, string b, bool tabular) => tabular ? RowDraw.SameShape(a, b) : a == b;

    /// <summary>The next <see cref="Changed"/> says true (the rule's result was not kept: no room to lay out in yet).</summary>
    public void Forget() => _name = null;
}

/// <summary>
/// A figure column's measure of its figure (a look's TextW: a wider figure, Combat Power before the first hit, widens its
/// column), measured again only for a figure of another shape or size when the face lays digits out tabular.
/// </summary>
sealed class FigureWidth
{
    string? _shape;
    double _size = double.NaN, _w;

    public double Of(TextBlock like, string s, Func<TextBlock, string, double> measure)
    {
        if (_shape != null && like.FontSize == _size && (s == _shape || (RowDraw.SameShape(_shape, s) && RowDraw.Tabular(like, probe: true)))) return _w;
        _shape = s; _size = like.FontSize; _w = measure(like, s);
        return _w;
    }
}
