using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

/// <summary>
/// The parts of a look's fight panel that a hit or the clock's tick sets where they are (HudThemeLook.RefreshFight), kept by
/// the look's DrawFight as it builds them: the clock, the boss's HP bar (a part that paints itself from <see cref="Hp"/>) and
/// its words, the foot's two figures. The look asks <see cref="Fits"/> first; where the panel has no place for what the fight
/// now shows (no HP bar for an HP now known, a foot with other words), it is built anew.
/// </summary>
sealed class FightInPlace
{
    public TextBlock? Clock;
    /// <summary>The HP bar's track (the ghost's host) and the part that paints the fill from <see cref="Hp"/>.</summary>
    public Grid? HpTrack;
    public UIElement? HpBar;
    public double Hp;
    public TextBlock? HpText;

    string _hpKey = "";
    TextBlock? _hpKeyOn;
    Run? _total, _group, _last;
    string _word = "";
    bool _held;
    FrameworkElement? _foot;

    /// <summary>A new panel: nothing of the last one is set in place.</summary>
    public void Clear() { Clock = null; HpTrack = null; HpBar = null; HpText = null; _foot = null; _total = _group = _last = null; }

    /// <summary>A foot figure's run as it is made (the pair's figure): <see cref="Foot"/> keeps the last two.</summary>
    public Run Fig(Run r) => _last = r;

    /// <summary>The run <see cref="Fig"/> took last (the total's, then the group's).</summary>
    public Run? Last => _last;

    /// <summary>The foot built (null: none in this panel).</summary>
    public FrameworkElement? FootElement => _foot;

    /// <summary>The foot built: its element, the total's and group's runs, the words it says.</summary>
    public T Foot<T>(T foot, Run? total, Run? group, string word, bool held) where T : FrameworkElement
    {
        _foot = foot; _total = total; _group = group; _word = word; _held = held;
        return foot;
    }

    /// <summary>
    /// The panel built can show the fight now with its figures set in place: not the ready card, a clock, an HP bar exactly
    /// when there is HP, and a foot with the same words (<paramref name="word"/>, <paramref name="held"/>) when there is damage.
    /// </summary>
    public bool Fits(Encounter e, double? hp, string word, bool held)
    {
        if (e.Waiting || Clock == null || (hp != null) != (HpTrack != null)) return false;
        if (!e.HasDamage) return true;
        return _foot != null && _total != null && word == _word && held == _held && (word.Length > 0) == (_group != null);
    }

    public void SetClock(string s) { if (Clock != null && Clock.Text != s) Clock.Text = s; }

    /// <summary>The fill's share: the bar paints itself again only when it moved.</summary>
    public void SetHp(double h) { if (h != Hp) { Hp = h; HpBar?.InvalidateVisual(); } }

    /// <summary>Whether the HP words on <paramref name="hl"/> change (<paramref name="key"/>: their text and tone); the caller then sets them.</summary>
    public bool HpChanged(TextBlock hl, string key)
    {
        if (ReferenceEquals(hl, _hpKeyOn) && key == _hpKey) return false;
        _hpKeyOn = hl; _hpKey = key;
        return true;
    }

    /// <summary>The foot's total and group figure set in place, and its words for a screen reader.</summary>
    public void SetFoot(string total, string group, Encounter e, DateTime now)
    {
        if (_total != null && _total.Text != total) _total.Text = total;
        if (_group != null && _group.Text != group) _group.Text = group;
        if (_foot != null) System.Windows.Automation.AutomationProperties.SetName(_foot, e.FootText(now));
    }

    // ---- the Modern, Overdrive, Tactical and Wacky looks' setters (each look keeps its own parts; these set them)

    /// <summary>The block's text, set only when it changed (no layout pass for the same words).</summary>
    public static void Put(TextBlock? t, string s) { if (t != null && t.Text != s) t.Text = s; }
    public static void Put(Run? r, string s) { if (r != null && r.Text != s) r.Text = s; }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, string> Said = new();

    /// <summary>
    /// Whether <paramref name="host"/>'s words (a block's runs or a panel's parts) must be made again to say <paramref name="sig"/>:
    /// false when they say it already; true (and the sign kept) when the look should fill it anew. A look's DrawFight fills it
    /// through the same call, so a set and a build say the same.
    /// </summary>
    public static bool Fresh(DependencyObject host, string sig)
    {
        if (Said.TryGetValue(host, out var s) && s == sig) return false;
        Said.AddOrUpdate(host, sig);
        return true;
    }

    /// <summary>The HP words' sign: the whole percent, what's left and the low tone (what a look's words are drawn from).</summary>
    public static string HpSig(Encounter e, double hp) => $"{Math.Round(hp * 100):0}|{ParserPanel.HpLeft(e)}|{hp < .34}";

    /// <summary>
    /// The foot's figures a hit or the clock sets in place, for a look whose figures are runs or blocks of their own: where
    /// the look's foot put the fight's total and the group's figure (the Parser's foot: <see cref="ParserFoot.Right"/>), and
    /// the words it was drawn with. A foot whose words would change (the group's word, the held average) is drawn again.
    /// </summary>
    public sealed class FootSet
    {
        FrameworkElement? _foot;
        Action<string>? _total, _group;
        string _word = "";
        bool _held;
        (string Word, string Value, bool Held) _right;

        /// <summary>No foot drawn (a DrawFight starting).</summary>
        public void Clear() { _foot = null; _total = _group = null; }

        /// <summary>The foot as drawn for <paramref name="e"/> at <paramref name="now"/>: where its total and its group figure (null: none drawn) go.</summary>
        public T Drawn<T>(T foot, Encounter e, DateTime now, Action<string> total, Action<string>? group) where T : FrameworkElement
        {
            var (word, _, held) = ParserFoot.Right(e, now);
            _foot = foot; _total = total; _group = group; _word = word; _held = held;
            return foot;
        }

        /// <summary>The foot drawn says the same words as the fight now (only its figures move): it can be set in place.</summary>
        public bool Fits(Encounter e, DateTime now)
        {
            if (_foot == null || _total == null) return false;
            _right = ParserFoot.Right(e, now);
            return _right.Word == _word && _right.Held == _held && (_right.Word.Length > 0) == (_group != null);
        }

        /// <summary>The total and the group's figure set in place (after <see cref="Fits"/> said true for the same moment).</summary>
        public void Set(Encounter e, DateTime now)
        {
            _total?.Invoke(Amounts.Meter(e.Credited));
            _group?.Invoke(_right.Value);
            if (_foot != null) System.Windows.Automation.AutomationProperties.SetName(_foot, e.FootText(now));
        }

        /// <summary>
        /// The Parser's own foot (<see cref="ParserFoot.Line"/>, the Wacky looks'): its total is the run after "Total ", its
        /// group figure the second run of the block marked "foot-right".
        /// </summary>
        public Grid DrawnLine(Grid line, Encounter e, DateTime now)
        {
            Run? total = null, group = null;
            if (line.Children.Count > 0 && line.Children[0] is TextBlock left)
            {
                var runs = left.Inlines.OfType<Run>().ToList();
                int i = runs.FindIndex(r => r.Text == L.T("Total "));
                if (i >= 0 && i + 1 < runs.Count) total = runs[i + 1];
            }
            if (line.Children.Count > 1 && line.Children[1] is Panel right && right.Children.OfType<TextBlock>().FirstOrDefault(t => Equals(t.Tag, "foot-right")) is { } gt)
                group = gt.Inlines.OfType<Run>().Skip(1).FirstOrDefault();
            if (total == null) { Clear(); return line; }
            return Drawn(line, e, now, s => Put(total, s), group == null ? null : s => Put(group, s));
        }
    }
}
