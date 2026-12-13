using System.Windows;
using System.Windows.Controls;
using KinahLedger.Packets;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

/// <summary>
/// The Parser page kept between redraws (2026-12-13). The page used to be cleared and built anew on every redraw that changed
/// anything, up to four times a second in a fight: the head, the strip, the graphs' card and the table under them, the kept
/// pulls' list, all laid out again from nothing (~10 ms to build, ~50 ms to lay out in a boss pull), while the meter's own
/// redraws waited behind it. Now each part of the page stays while what it shows stays: the head and a kept fight's view are
/// built again only when their key changes, the list only when its own does (HistoryKept), and the fight under way is set in
/// place: its strip's figures and the table's rows (Ui/ParserCommand.Live.cs), the graphs as they always were (ParserGraphs).
/// A click that changes the view (a tab, a member, a filter) still builds the whole page again (RedrawParserPage).
/// </summary>
public partial class MainWindow
{
    /// <summary>The fight under way as the page shows it, kept: its key, the view, the strip's figures, the group's table.</summary>
    sealed class LiveFightKept
    {
        public string Key = "";
        public StackPanel Page = null!;
        public ParserCommand.StripRefs Strip = null!;
        public ParserCommand.LiveGroup? Group;
    }
    LiveFightKept? _liveKept;
    (string Key, FrameworkElement El)? _keptFight;
    (string Key, FrameworkElement El, TextBlock? FarmNow)? _headKept;

    /// <summary>Forgets the kept parts: the next fill builds the whole page (a click that changes the view).</summary>
    void ForgetPageParts() { _liveKept = null; _keptFight = null; _headKept = null; }

    /// <summary>The meter's settings as a key: a change in any of them builds the fight's view again (they decide what it shows and how).</summary>
    string PrefsKey() => System.Text.Json.JsonSerializer.Serialize(_parserPrefs);

    /// <summary>
    /// The page's parts in order (the meter's block or the self-check, the head, the fight or the waiting card, the list): each
    /// part already in its place stays, a new one goes in, one no longer shown goes. A part that stays is not laid out again
    /// unless something in it changed.
    /// </summary>
    void SetPageParts(List<UIElement> parts)
    {
        var ch = ParserPage.Children;
        bool moved = false;
        for (int i = 0; i < parts.Count; i++)
        {
            if (i < ch.Count && ReferenceEquals(ch[i], parts[i])) continue;
            moved = true;
            if (i < ch.Count && !parts.Contains(ch[i])) { ch.RemoveAt(i); i--; continue; }
            switch ((parts[i] as FrameworkElement)?.Parent)
            {
                case Panel p: p.Children.Remove(parts[i]); break;
                case Decorator d: d.Child = null; break;
                case ContentControl c: c.Content = null; break;
            }
            ch.Insert(i, parts[i]);
        }
        while (ch.Count > parts.Count) { ch.RemoveAt(ch.Count - 1); moved = true; }
        // the graphs fit the room under what sits above them: a part above that came, went or grew moves their top
        if (moved) RefitGraphsSoon();
    }

    bool _refitQueued;
    void RefitGraphsSoon()
    {
        if (_refitQueued || _graphs == null) return;
        _refitQueued = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { _refitQueued = false; FitGraphs(); });
    }

    /// <summary>The page's head (ParserHead), kept while what it shows stays; the Ready line's rolling DPS (FarmTick) with it.</summary>
    FrameworkElement HeadKept(List<Encounter> past, bool ready, (ContentKind Kind, string Instance) where, Encounter? live, DateTime now)
    {
        var target = CopyFightNow(past);
        bool prompt = _killPrompt != null && DateTime.UtcNow < _killPromptUntil;
        string key = $"{target?.Id}|{_parserTab}|{_parserInspect}|{ready}|{(ready ? ParserStatus(where) : default)}|{(ready && live is { OpenWorld: true, You.Damage: > 0 })}|{(prompt ? _killPrompt!.Id : "")}|{Skins.Current}|{L.Code}|{PrefsKey()}";
        if (_headKept is { } h && h.Key == key)
        {
            if (h.FarmNow != null) { _parserFarmNow = h.FarmNow; FarmTickerWake(); }
            return h.El;
        }
        var head = ParserHead(past, ready ? ParserReadyLine(where, live, now) : null);
        head.SizeChanged += (_, e) => { if (e.HeightChanged) RefitGraphsSoon(); };
        _headKept = (key, head, _parserFarmNow);
        return head;
    }

    /// <summary>
    /// A kept fight's view (one opened from the list, or the last one held until the next boss fight): built again only when
    /// its key changes (the fight itself, the pulls kept, the page's choices and settings), not on each redraw of a fight
    /// under way elsewhere.
    /// </summary>
    FrameworkElement KeptFight(Encounter e, DateTime now, List<Encounter> past, bool held, string pageKey)
    {
        string key = $"{pageKey}|{e.Id}:{e.End?.Ticks}:{e.LastAt.Ticks}:{e.Outcome}:{e.Roster.Count}:{e.Roster.Sum(f => f.Damage)}:{e.Partial}:{e.HasDamage}:{e.Kills.Count}:{e.BossHp}"
            + $"|{held}|{_parserFromRuns}|{_parserCompareWith}:{_parserCompareMember}:{_parserCompareAll}|{Encounter.CritKey}:{Encounter.BackKey}|{ParserViewSample?.GetHashCode()}|{L.Code}|{PrefsKey()}";
        if (_keptFight is { } k && k.Key == key) return k.El;
        var el = FightBlock(e, now, past, live: false, held: held);
        _keptFight = (key, el);
        return el;
    }

    /// <summary>The graphs panel's key: a new panel for another fight, look or language.</summary>
    static string GraphsKey(Encounter e, bool live) => $"{e.Id}|{Skins.Current}|{live}|{L.Code}";

    /// <summary>
    /// The fight under way: a boss pull's Graphs or Group tab set in place each redraw (the strip's figures, the table's rows,
    /// the graphs), built again when its key changes; a run's, the open world's and the other tabs are built each redraw (FightBlock).
    /// </summary>
    FrameworkElement LiveFight(Encounter e, DateTime now, List<Encounter> past)
    {
        if (_parserFromRuns || e.ModeKind == ParserMode.Run || e.OpenWorld) { _liveKept = null; return FightBlock(e, now, past, live: true); }
        var v = ParserViewOf(e, now, past);
        var ctx = ParserCtx();
        bool share = Shareable(e);
        if (share) ctx.Copy = view => CopyButtons(e, v, view);
        var tabs = ParserCommand.Tabs(v);
        if (!tabs.Contains(ctx.Tab)) ctx.Tab = tabs[0];
        if (ctx.Tab is not ("Timeline" or "Group")) { _liveKept = null; return FightBlock(e, now, past, live: true); }
        bool members = v.Members.Count > 0;
        string key = $"{e.Id}|{ctx.Tab}|{string.Join(",", tabs)}|{share}|{members}|{e.Roster.Count > 0}|{e.ModeKind}|{Skins.Current}|{L.Code}|{PrefsKey()}";
        if (_liveKept is { } k && k.Key == key && (ctx.Tab != "Timeline" || _graphs?.Key == GraphsKey(e, true)))
        {
            LiveSetInPlace++;
            if (!ParserCommand.UpdateStrip(k.Strip, v, ctx, live: true))
            {
                LiveStripBuilds++;
                var refs = new ParserCommand.StripRefs();
                var strip = LiveStrip(e, v, ctx, refs);
                k.Page.Children.RemoveAt(0); k.Page.Children.Insert(0, strip);
                k.Strip = refs;
                RefitGraphsSoon();
            }
            if (ctx.Tab == "Timeline") _graphs!.Show(v, true);
            k.Group?.Show(v, ctx);
            return k.Page;
        }
        // built: as FightBlock builds a live boss pull (no way back, nothing under the strip), its parts remembered
        var kept = new LiveFightKept { Key = key, Page = new StackPanel(), Strip = new ParserCommand.StripRefs() };
        kept.Page.Children.Add(LiveStrip(e, v, ctx, kept.Strip));
        FrameworkElement Group()
        {
            if (!members) return ParserCommand.Group(v, ctx, true, detail: false);   // "The group wasn't seen."
            kept.Group = new ParserCommand.LiveGroup(v, ctx, true, detail: false);
            return kept.Group.Root;
        }
        FrameworkElement body;
        if (ctx.Tab == "Timeline")
        {
            // the Graphs tab (GraphsView): the graphs, the group's table under them
            var view = new StackPanel { Tag = "parser-graphs-view" };
            view.Children.Add(GraphsView(e, v, true));
            if (members || e.ModeKind == ParserMode.Bosses)
            {
                var group = Group();
                if (share) ShareOnRightClick(group, e, v, ParserShare.Group);
                view.Children.Add(Margin(group, 0, 12, 0, 0));
            }
            body = view;
        }
        else body = (e.Roster.Count > 0 || e.ModeKind == ParserMode.Bosses) ? Group() : new Border();
        if (share && body is not Border { Child: null }) ShareOnRightClick(body, e, v, ParserShare.ViewOfTab(ctx.Tab));
        kept.Page.Children.Add(Margin(body, 0, 8, 0, 0));
        _liveKept = kept;
        return kept.Page;
    }

    /// <summary>The strip of the fight under way, with its right-click; a change in its height refits the graphs under it.</summary>
    Border LiveStrip(Encounter e, FightView v, CommandCtx ctx, ParserCommand.StripRefs refs)
    {
        var hero = ParserCommand.Strip(v, ctx, true, Array.Empty<FrameworkElement>(), null, refs);
        if (Shareable(e)) ShareOnRightClick(hero, e, v, ParserShare.Hero);
        hero.SizeChanged += (_, ev) => { if (ev.HeightChanged) RefitGraphsSoon(); };
        return hero;
    }

    /// <summary>For parser-latency's profile: redraws of the fight under way set in place, and of those, the strip built again.</summary>
    internal static int LiveSetInPlace, LiveStripBuilds;

    /// <summary>For the options test: the fight under way's view is kept; a redraw as a hit makes it (in place), and one built anew.</summary>
    internal bool LivePageKeptForTest => _liveKept != null;
    internal void FillParserPageForTest() => FillParserPage();
    internal void RedrawParserPageForTest() => RedrawParserPage();
}
