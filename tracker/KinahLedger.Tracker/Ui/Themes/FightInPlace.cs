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
}
