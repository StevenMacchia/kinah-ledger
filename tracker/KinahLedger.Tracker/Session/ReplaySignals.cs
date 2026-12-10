using System.Globalization;
using System.Text.RegularExpressions;

namespace KinahLedger.Session;

/// <summary>One thing the tracker read besides the chat and the loot list, for replay: a zone, a reward screen, an event header.</summary>
public sealed record ReplaySignal(DateTime At, string Kind, string Value);

/// <summary>
/// The zone and reward screen reads a replay needs to put each pickup where the live tracker would have (2026-10-23).
/// Traces written since then carry them as "zone", "reward" and "header" lines; older ones only have chat and loot list
/// reads, so for those the same facts are taken from reads.log's notes ("zone: Hidden Lugi (Event)", "reward screen open
/// (Trade Shop)", "scene Market since 10:52:14"). reads.log keeps the time of day only: its days are told apart where the clock runs backwards, and the
/// last day is the day the file was last written (or <c>--reads-date</c>).
/// </summary>
public static class ReplaySignals
{
    static readonly Regex Line = new(@"^(\d{2}):(\d{2}):(\d{2})(?:\.(\d))?\s+\S+\s+(.*)$", RegexOptions.Compiled);
    static readonly Regex ZoneNote = new(@"^zone: (?!read:)(?!"")(.+?)(?: \((?:Expedition|Event|Arena|Legion|Ignored)\))?$", RegexOptions.Compiled);
    static readonly Regex Unlisted = new(@"^zone: "".+"" is on no list", RegexOptions.Compiled);
    static readonly Regex Reward = new(@"^reward screen open \((.+?)\):", RegexOptions.Compiled);
    static readonly Regex Header = new(@"^event header: (.+?)(?: \(|$)", RegexOptions.Compiled);
    // the Market's listings seen, or its purchase dialog over the loot list (traces before 0.10.12 never recorded either;
    // the scene note has since 0.10.0, the dialog's row is in the list reads since 2026-10-24)
    static readonly Regex Market = new(@"^scene Market since|^loot list: ""Total Amount Due""", RegexOptions.Compiled);

    /// <summary>
    /// The signals in reads.log, in order, with local times turned into UTC. <paramref name="olderPath"/> is reads.old.log, the
    /// file reads.log was turned over from (2026-10-25): read first, so a trace from before the turn-over still finds its zones.
    /// </summary>
    public static List<ReplaySignal> FromReadsLog(string path, DateTime? lastDay = null, string? olderPath = null)
    {
        var raw = new List<(TimeSpan T, string Kind, string Value)>();
        var days = new List<int>();
        int day = 0; TimeSpan prev = TimeSpan.Zero; bool any = false;
        var lines = olderPath != null && File.Exists(olderPath) ? File.ReadLines(olderPath).Concat(File.ReadLines(path)) : File.ReadLines(path);
        foreach (var l in lines)
        {
            var m = Line.Match(l);
            if (!m.Success) continue;
            var t = new TimeSpan(0, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Success ? int.Parse(m.Groups[4].Value) * 100 : 0);
            // the clock running back by more than two hours is a new day (a read a little out of order isn't)
            if (any && t < prev && (prev - t).TotalHours > 2) day++;
            prev = t; any = true;
            var text = m.Groups[5].Value.Trim();
            if (Unlisted.IsMatch(text)) { raw.Add((t, "zone", SessionEngine.UnknownZone)); days.Add(day); }
            else if (ZoneNote.Match(text) is { Success: true } z) { raw.Add((t, "zone", z.Groups[1].Value.Trim())); days.Add(day); }
            else if (Reward.Match(text) is { Success: true } r) { raw.Add((t, "reward", r.Groups[1].Value.Trim())); days.Add(day); }
            else if (Header.Match(text) is { Success: true } h) { raw.Add((t, "header", h.Groups[1].Value.Trim())); days.Add(day); }
            else if (Market.IsMatch(text)) { raw.Add((t, "market", "open")); days.Add(day); }
            else if (text.StartsWith("scene Loading")) { raw.Add((t, "loading", "")); days.Add(day); }
        }
        var last = (lastDay ?? File.GetLastWriteTime(path)).Date;
        var list = new List<ReplaySignal>();
        for (int i = 0; i < raw.Count; i++)
        {
            var local = last.AddDays(days[i] - day).Add(raw[i].T);
            list.Add(new ReplaySignal(DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime(), raw[i].Kind, raw[i].Value));
        }
        return list;
    }

    static readonly Regex SceneNote = new(@"^scene (\w+)(?: \(log-only\))? since ", RegexOptions.Compiled);
    static readonly Regex DarkUnknown = new(@"no HUD and no rule fits \(\d of 3 HUD places drawn, mean (\d+\.\d+)\)", RegexOptions.Compiled);

    /// <summary>
    /// For a replay with --idle: the stretches when the read loop would have been idle (<see cref="SceneState.Idle"/>), from
    /// reads.log's scene notes, in UTC. A stretch of notes saying Loading, or Unknown with a mean of 0.08 or less,
    /// is idle from <see cref="SceneState.IdleAfterSeconds"/> after its first note (less 2 s: the first dark pass comes a pass
    /// before the note) until a pass after the next other note (<see cref="SceneState.IdlePassMs"/>). The live rule asks
    /// more (no HUD in any place, no anchor read lately, every pass dark), so these stretches hold every read it leaves out,
    /// and some it doesn't. A build with the gate logs "screen reads paused" and "screen reads resumed": those are taken as
    /// they are.
    /// </summary>
    public static List<(DateTime From, DateTime To)> IdleWindows(string path, DateTime? lastDay = null, string? olderPath = null)
    {
        var raw = new List<(TimeSpan From, int FromDay, TimeSpan To, int ToDay)>();
        int day = 0; TimeSpan prev = TimeSpan.Zero; bool any = false;
        (TimeSpan T, int Day)? darkAt = null, pausedAt = null;
        var lines = olderPath != null && File.Exists(olderPath) ? File.ReadLines(olderPath).Concat(File.ReadLines(path)) : File.ReadLines(path);
        TimeSpan lead = TimeSpan.FromSeconds(SceneState.IdleAfterSeconds - 2), tail = TimeSpan.FromMilliseconds(SceneState.IdlePassMs);
        void Close(TimeSpan t, int d)
        {
            if (darkAt is { } a && (t - a.T + TimeSpan.FromDays(d - a.Day)) > lead) raw.Add((a.T + lead, a.Day, t + tail, d));
            darkAt = null;
        }
        foreach (var l in lines)
        {
            var m = Line.Match(l);
            if (!m.Success) continue;
            var t = new TimeSpan(0, int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Success ? int.Parse(m.Groups[4].Value) * 100 : 0);
            if (any && t < prev && (prev - t).TotalHours > 2) day++;
            prev = t; any = true;
            var text = m.Groups[5].Value.Trim();
            if (text.StartsWith("screen reads paused")) { pausedAt = (t, day); continue; }
            if (text.StartsWith("screen reads resumed")) { if (pausedAt is { } p) raw.Add((p.T, p.Day, t + tail, day)); pausedAt = null; continue; }
            if (SceneNote.Match(text) is not { Success: true } s) continue;
            bool dark = s.Groups[1].Value == "Loading"
                || (s.Groups[1].Value == "Unknown" && DarkUnknown.Match(text) is { Success: true } u && double.Parse(u.Groups[1].Value, CultureInfo.InvariantCulture) <= SceneState.IdleMean);
            if (dark) darkAt ??= (t, day);
            else Close(t, day);
        }
        if (darkAt != null) Close(prev, day);
        var last = (lastDay ?? File.GetLastWriteTime(path)).Date;
        DateTime Utc(TimeSpan t, int d) => DateTime.SpecifyKind(last.AddDays(d - day).Add(t), DateTimeKind.Local).ToUniversalTime();
        return raw.Select(w => (Utc(w.From, w.FromDay), Utc(w.To, w.ToDay))).OrderBy(w => w.Item1).ToList();
    }

    /// <summary>A date given as yyyy-MM-dd, or null.</summary>
    public static DateTime? Date(string? s) => s != null && DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
