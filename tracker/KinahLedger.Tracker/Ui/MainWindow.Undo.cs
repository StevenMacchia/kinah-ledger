using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using KinahLedger.Session;

namespace KinahLedger.Ui;

/// <summary>
/// Undo instead of "Are you sure?" (2026-10-25 audit): Clear everything, Start run with counts on the tables (0.9.13),
/// Clear on Events, Start over on Crafting, Remove on a run and Stop run from the window each happen on screen at once, with an Undo bar for <see cref="UndoSeconds"/>
/// seconds. Nothing under Session/ can put a count back once it is gone, so the window holds the action instead: the
/// tables, crafts or runs only look cleared, and the real clear (which shares what was counted, as before) happens when
/// the bar goes. A stop works the same way: the run keeps counting underneath until the bar goes, so Undo carries on
/// with the same run. One action waits at a time; a second makes the first final. Closing the window makes it final too.
/// </summary>
public partial class MainWindow
{
    const int UndoSeconds = 8;

    /// <summary>The action waiting behind the bar: what it is ("tables", "fresh", "crafts", "runs", "run", "stop"), its words, how to put it back, and how to make it final.</summary>
    sealed record PendingUndo(string Kind, string Text, Action Undo, Func<Task> Commit);
    PendingUndo? _pendingUndo;
    readonly DispatcherTimer _undoTimer = new() { Interval = TimeSpan.FromSeconds(UndoSeconds) };

    /// <summary>The Farming tables while a clear can still be undone: an empty count in the same zone, shown in place of the real one.</summary>
    SessionEngine? _clearedView;
    /// <summary>The Crafting part while Start over can still be undone: an empty count shown in place of the real one.</summary>
    SessionEngine? _craftCleared;
    /// <summary>Runs hidden while a Clear or a Remove can still be undone, by <see cref="RunKey"/>.</summary>
    readonly HashSet<string> _hiddenRuns = new();
    /// <summary>True while Stop run from the window can still be undone: the run is still counting underneath.</summary>
    bool _stopPending;

    /// <summary>A run on as the window shows it: false the moment Stop is pressed, though the run only ends when its Undo bar goes.</summary>
    bool RunOn => Farming && !_stopPending;
    /// <summary>The run's count as the window shows it (null while its stop can still be undone).</summary>
    SessionEngine? RunEngine => _stopPending ? null : _watcher.Farm;
    /// <summary>The crafting count the Crafting part shows.</summary>
    SessionEngine? CraftShown => _craftCleared ?? _watcher.Chat?.CraftView;

    static string RunKey(DateTime start, string zone) => $"{start.Ticks}|{zone.ToLowerInvariant()}";

    /// <summary>A run hidden by a Clear or a Remove that can still be undone; no key is built while none is (the ticks ask for every run).</summary>
    bool HiddenRun(InstanceRun r) => _hiddenRuns.Count > 0 && _hiddenRuns.Contains(RunKey(r.Start, r.Zone));

    /// <summary>The bar's button, its timer and Ctrl+Z, wired once from the constructor.</summary>
    void WireUndo()
    {
        _undoTimer.Tick += async (_, _) => await CommitPending();
        UndoBtn.Click += (_, _) => UndoPending();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Z || Keyboard.Modifiers != ModifierKeys.Control || _pendingUndo == null || Keyboard.FocusedElement is System.Windows.Controls.TextBox) return;
            e.Handled = true;
            UndoPending();
        };
    }

    /// <summary>
    /// Does <paramref name="apply"/> now (what the player sees) and shows the bar; <paramref name="commit"/> runs when the bar
    /// goes, <paramref name="undo"/> on Undo. An action already waiting is made final first. <paramref name="bar"/> false
    /// keeps the bar down for an action that shows its own Undo (a line marked wrong, under its feed); <paramref name="seconds"/>
    /// is how long Undo stays possible.
    /// </summary>
    async Task Offer(string kind, string text, Action apply, Action undo, Func<Task> commit, bool bar = true, double seconds = UndoSeconds)
    {
        await CommitPending();
        apply();
        _pendingUndo = new PendingUndo(kind, text, undo, commit);
        UndoText.Text = text;
        UndoBar.Visibility = bar ? Visibility.Visible : Visibility.Collapsed;
        UndoTimeScale.BeginAnimation(ScaleTransform.ScaleXProperty, _demo || !bar ? null : new DoubleAnimation(1, 0, TimeSpan.FromSeconds(seconds)));
        _undoTimer.Stop();
        _undoTimer.Interval = TimeSpan.FromSeconds(seconds);
        if (!_demo) _undoTimer.Start();   // a layout render keeps the bar up
        CrashLog.Note($"undo bar: {kind} ({text})");
    }

    /// <summary>The waiting action made final (the bar ran out, another action came, or the window is closing).</summary>
    async Task CommitPending()
    {
        var p = _pendingUndo; if (p == null) return;
        EndUndo();
        try { await p.Commit(); }
        catch (Exception ex) { CrashLog.Write("undo bar: " + p.Kind, ex); }
    }

    /// <summary>Undo: the waiting action put back as if it never happened.</summary>
    void UndoPending()
    {
        var p = _pendingUndo; if (p == null) return;
        EndUndo();
        try { p.Undo(); CrashLog.Note($"undone: {p.Kind}"); }
        catch (Exception ex) { CrashLog.Write("undo: " + p.Kind, ex); }
    }

    void EndUndo()
    {
        _pendingUndo = null;
        _undoTimer.Stop();
        UndoTimeScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        UndoTimeScale.ScaleX = 1;
        UndoBar.Visibility = Visibility.Collapsed;
    }

    /* ---------------- the actions ---------------- */

    /// <summary>Start over on the Crafting part: the recipes, tries and profit go, with Undo.</summary>
    Task StartCraftOver() => Offer("crafts", L.T("Crafting started over"),
        apply: () => { _craftCleared = new SessionEngine(_items); FillCraft(CraftShown); },
        undo: () => { _craftCleared = null; FillCraft(CraftShown); Say(L.T("Crafting is back as it was."), "Good"); },
        commit: () => { _watcher.Chat?.ResetCraftView(); _craftCleared = null; FillCraft(CraftShown); return Task.CompletedTask; });

    /// <summary>Clear on the Events part: the runs shown go, with Undo; runs not sent to the site yet are still sent, and the one under way stays.</summary>
    async Task ClearRuns()
    {
        if (_watcher.Chat?.Instances is not { } il) return;
        var open = il.Current is { } cur ? RunKey(cur.Start, cur.Zone) : "";
        var keys = il.Snapshot().Select(r => RunKey(r.Start, r.Zone)).Where(k => k != open).ToList();
        if (keys.Count == 0) return;
        await Offer("runs", L.T("Expedition and event runs cleared"),
            apply: () => { _hiddenRuns.UnionWith(keys); ShowInstances(); },
            undo: () => { _hiddenRuns.Clear(); ShowInstances(); },
            commit: () => { _hiddenRuns.Clear(); il.ClearShown(); ShowInstances(); return Task.CompletedTask; });
    }

    /// <summary>Stop run from the window's button: the window shows the run stopped at once; it ends for real (saved and shared) when the bar goes.</summary>
    Task StopFromWindow() => Offer("stop", L.T("Run stopped"),
        apply: () => { _stopPending = true; SetTrackingUi(false); Say(L.T("Run stopped. It's saved in a few seconds; Undo carries on with the same run."), "Faint"); Tick(); },
        undo: () => { _stopPending = false; SetTrackingUi(true); FlashHud(L.T("Run resumed")); Say(L.T("Run resumed: the same run carries on."), "Good"); Tick(); },
        commit: async () => { _stopPending = false; await StopTracking(); });

    /// <summary>
    /// True when the tables hold a count that Start run would start over (0.9.13): this zone's or every zone's since the
    /// tracker started (or since the last clear). The Today strip is never part of it.
    /// </summary>
    bool HasCounts() => _demo ? _demoFromZero == null && (_demoEngine?.Events ?? 0) > 0
        : _watcher.Chat is { } c && (c.ZoneView.Events > 0 || _watcher.AllView.Events > 0);

    /// <summary>A layout render's or the self-test's run started from zero, while its Undo bar is up: the sample count it hides.</summary>
    SessionEngine? _demoFromZero;

    /// <summary>
    /// Start run with counts on the tables (0.9.13, Steven: a player who presses Start run has already said "fresh start"):
    /// the run is already on and its tables start at zero, the old counts held underneath (GameWatcher.HoldViews). Undo puts
    /// the counts back and cancels the run, as if Start run was never pressed: the run's first seconds are in the held counts
    /// too, so nothing is lost, and nothing of the cancelled run is saved or shared. When the bar goes, what was counted is
    /// shared and the always-on count starts over, as Clear everything does; the run carries on.
    /// </summary>
    Task OfferFromZero() => Offer("fresh", L.T("Run started from zero"),
        apply: () => { if (_demo) { _demoFromZero = _demoEngine; _demoEngine = new SessionEngine(_items); Redraw(); } },
        undo: () =>
        {
            if (_demo) { if (_demoFromZero != null) _demoEngine = _demoFromZero; _demoFromZero = null; }
            else { _watcher.StopFarm(); _watcher.RestoreHeld(); }
            _lastRun = null;
            SetTrackingUi(false);
            FlashHud(L.T("Run undone"));
            Say(L.T("No run started: the counts are back as they were."), "Good");
            Redraw(); Tick();
        },
        commit: async () => { _demoFromZero = null; if (!_demo) await _watcher.CommitHeldAsync(); });

    /// <summary>For layout renders (KL_SHOT_UNDO=1): the bar as it shows two seconds after Clear everything.</summary>
    void ShowUndoSample()
    {
        _ = Offer("tables", L.T("Everything cleared"), () => { }, () => { }, () => Task.CompletedTask);
        UndoTimeScale.ScaleX = 0.75;
    }

    /// <summary>For the options self-test: the bar's words while it shows, else null.</summary>
    internal string? UndoShowing => UndoBar.Visibility == Visibility.Visible ? UndoText.Text : null;
    /// <summary>For the options self-test: Undo pressed.</summary>
    internal void PressUndo() => UndoPending();
    /// <summary>For the options self-test: the ⋯ menu's Clear everything.</summary>
    internal Task ClearTablesForTest() => ClearFarmTables();
    /// <summary>For the options self-test: Start run pressed on a sample count (the run itself needs the game; this is its window side).</summary>
    internal async Task StartFromZeroForTest() { if (HasCounts()) { SetTrackingUi(true); await OfferFromZero(); } }
    /// <summary>For the options self-test: the sample count's events as the tables show it now.</summary>
    internal int ShownEventsForTest => _demoEngine?.Events ?? 0;
    /// <summary>For the options self-test: true while the tables only look cleared (the clear can still be undone).</summary>
    internal bool TablesClearedForUndo => _clearedView != null;
}
