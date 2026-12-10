using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

/// <summary>
/// What a look's <see cref="HudThemeLook"/> RefreshFight sets its fight with in place (1.0.72's in-place path, Hype first;
/// the Modern, Overdrive, Tactical and Wacky looks after it): a figure's text set only when it changed, a block's words
/// built again only when they say something new, and the foot's figures where the look's foot put them.
/// </summary>
static class FightInPlace
{
    /// <summary>The block's text, set only when it changed (no layout pass for the same words).</summary>
    public static void Put(TextBlock? t, string s) { if (t != null && t.Text != s) t.Text = s; }
    public static void Put(Run? r, string s) { if (r != null && r.Text != s) r.Text = s; }

    static readonly ConditionalWeakTable<DependencyObject, string> Said = new();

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
    /// The foot's figures a hit or the clock sets in place: where the look's foot put the fight's total and the group's figure
    /// (the Parser's foot: <see cref="ParserFoot.Right"/>), and the words it was drawn with. A foot whose words would change
    /// (the group's word, the held average) is drawn again with the panel.
    /// </summary>
    public sealed class Foot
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
