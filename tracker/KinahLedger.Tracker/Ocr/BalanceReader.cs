using System.Drawing;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;

namespace KinahLedger.Ocr;

/// <summary>A number read off the currency strip and where it starts on screen.</summary>
public sealed record CounterRead(long Value, int Left);

/// <summary>
/// Reads the currency counters at the top-left of the game (four numbers side by side) every few seconds, only when
/// the strip's pixels changed. Which counter is Kinah isn't assumed: <see cref="BalanceTracker"/> works it out from the
/// chat, as the one that grows by exactly the Kina the chat says was picked up.
/// </summary>
public sealed partial class BalanceReader
{
    /// <summary>The top-left corner that holds the currency counters. The HUD scales with the window's height, so the width follows the height too.</summary>
    public static Rectangle Strip(Rectangle game) =>
        new(game.Left, game.Top, (int)Math.Min(game.Width * 0.35, game.Height * 0.6), Math.Max(24, (int)(game.Height * 0.045)));

    [GeneratedRegex(@"^[0-9OoIl][0-9OoIl,\.]*$")]
    private static partial Regex NumberShape();

    ulong _hash;
    List<CounterRead> _last = new();
    DateTime _wordsAt = DateTime.MinValue;
    // how many numbers the last reads found: a read with fewer is read a second way (ReadStripAsync)
    readonly Queue<int> _counts = new();

    /// <summary>
    /// The strip's numbers (<see cref="ReadNumbersAsync"/>), and when that found fewer than <paramref name="expected"/>
    /// (the most of the last 20 reads), a second read at 1.5x filling the counters the first skipped (<see cref="Fill"/>):
    /// on the 131029 pictures the two reads together found what either found, and a Kinah figure is never read wrong
    /// by one of them, only skipped.
    /// </summary>
    public static async Task<List<OcrLineBox>> ReadStripAsync(Bitmap raw, Point origin, int expected)
    {
        var lines = await ReadNumbersAsync(raw, origin);
        if (Counters(lines).Count >= expected) return lines;
        return Fill(lines, await ReadNumbersAsync(raw, origin, 160, 1.5));
    }

    public long Reads { get; private set; }
    /// <summary>Where the numbers were on screen in the last read (an anchor for the strip, Ocr.Anchors), and when.</summary>
    public IReadOnlyList<Rectangle> LastBoxes { get; private set; } = Array.Empty<Rectangle>();
    public DateTime LastBoxesAt { get; private set; } = DateTime.MinValue;
    public long Skipped { get; private set; }
    public BalanceTracker Tracker { get; } = new();

    /// <summary>One read: capture the strip, skip recognition when it looks the same as last time, and hand the counters to the tracker.</summary>
    /// <param name="crop">The strip around its numbers once they held still (Anchors.BalanceCrop); null: the fixed strip.</param>
    public async Task TickAsync(Rectangle game, long pickupsTotal, Rectangle? crop = null)
    {
        var strip = crop ?? Strip(game);
        using var raw = ScreenReader.Capture(strip);
        var h = Hash(raw);
        if (h == _hash && Reads > 0) { Skipped++; LastBoxesAt = DateTime.UtcNow; Tracker.Observe(_last, pickupsTotal, samePixels: true); return; }
        _hash = h;
        var lines = await ReadStripAsync(raw, strip.Location, _counts.Count == 0 ? 0 : _counts.Max());
        Reads++;
        _last = Counters(lines);
        _counts.Enqueue(_last.Count); if (_counts.Count > 20) _counts.Dequeue();
        LastBoxes = NumberBoxes(lines); LastBoxesAt = DateTime.UtcNow;
        // once a minute, what the recognizer saw on the strip and which numbers came of it: reads.log kept no strip reads
        // before 2026-10-26, so why the counter went unread all of 2026-10-25 could only be inferred
        if ((LastBoxesAt - _wordsAt).TotalSeconds >= 60)
        {
            _wordsAt = LastBoxesAt;
            var words = lines.SelectMany(l => l.Words ?? new[] { new OcrWordBox(l.Text, l.Box) }).Select(w => $"{w.Text}@{w.Box.Left - strip.Left}");
            CrashLog.Note($"balance strip ({(crop == null ? "fixed" : "anchored")} {strip.Width}x{strip.Height}): words {string.Join(" ", words)} -> numbers {string.Join(" ", _last.Select(c => $"{c.Value:N0}@{c.Left - strip.Left}"))}");
        }
        Tracker.Observe(_last, pickupsTotal, samePixels: false);
    }

    /// <summary>
    /// The numbers on the strip, left to right. The recognizer sometimes splits "23,501" into "23," and "501", so a
    /// piece that ends or starts with a separator, or a three-digit piece right after another number, is joined back.
    /// Icons and anything else that isn't digits are dropped.
    /// </summary>
    public static List<CounterRead> Counters(IEnumerable<OcrLineBox> lines) =>
        Merged(lines).Select(m => new CounterRead(ChatParser.Digits(m.Text), m.Box.Left)).Where(c => c.Value >= 0 && c.Value <= 1_000_000_000_000).ToList();

    /// <summary>The numbers' boxes on screen, left to right, joined the way <see cref="Counters"/> joins them.</summary>
    public static List<Rectangle> NumberBoxes(IEnumerable<OcrLineBox> lines) => Merged(lines).Select(m => m.Box).ToList();

    /// <summary>A few characters that aren't digits in front of a number: the counter's icon read as part of it.</summary>
    [GeneratedRegex(@"^[^0-9]{1,3}(?=[0-9][0-9,\.]*$)")]
    private static partial Regex IconInFront();

    /// <summary>A word with the icon in front of its number read as letters ("@29,281,753") is that number.</summary>
    static string WithoutIcon(string t) => NumberShape().IsMatch(t) ? t : IconInFront().Match(t) is { Success: true } m ? t[m.Length..] : t;

    static List<(string Text, Rectangle Box)> Merged(IEnumerable<OcrLineBox> lines)
    {
        var words = lines.SelectMany(l => l.Words ?? new[] { new OcrWordBox(l.Text, l.Box) })
            .Select(w => (Text: WithoutIcon(w.Text.Trim('(', ')', '[', ']', '|', ' ', ':', ';')), w.Box))
            .Where(w => w.Text.Length > 0 && NumberShape().IsMatch(w.Text) && w.Text.Any(char.IsDigit))
            .OrderBy(w => w.Box.Left).ToList();
        var merged = new List<(string Text, Rectangle Box)>();
        foreach (var w in words)
        {
            if (merged.Count > 0)
            {
                var p = merged[^1];
                int gap = w.Box.Left - p.Box.Right;
                bool joins = gap <= Math.Max(4, p.Box.Height * 0.6) &&
                             (p.Text.EndsWith(',') || p.Text.EndsWith('.') || w.Text.StartsWith(',') || w.Text.StartsWith('.') || (w.Text.Length == 3 && w.Text.All(char.IsDigit)));
                if (joins) { merged[^1] = (p.Text + w.Text, Rectangle.Union(p.Box, w.Box)); continue; }
            }
            merged.Add(w);
        }
        // a lone digit is an icon read as one (the strip's bag of coins read "0" at its left, 2026-10-24 pictures), never Kinah worth checking
        return merged.Where(m => m.Text.Count(c => char.IsDigit(c) || c is 'O' or 'o' or 'I' or 'l') >= 2).ToList();
    }

    /// <summary>
    /// The strip's white digits alone, dark on light: a coloured pixel (max channel minus min channel over
    /// <paramref name="satMax"/>) is background, any other keeps its darkest channel, stretched from <paramref name="lo"/>
    /// to <paramref name="hi"/>. The counters' icons are gold and blue: gone, they can't be read into the numbers.
    /// </summary>
    public static unsafe Bitmap WhiteText(Bitmap src, int satMax = 60, int lo = 90, int hi = 230)
    {
        int w = src.Width, h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var rect = new Rectangle(0, 0, w, h);
        var rs = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var ds = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* s = (byte*)rs.Scan0 + y * rs.Stride;
                byte* d = (byte*)ds.Scan0 + y * ds.Stride;
                for (int x = 0; x < w; x++, s += 4, d += 3)
                {
                    int mx = Math.Max(s[0], Math.Max(s[1], s[2])), mn = Math.Min(s[0], Math.Min(s[1], s[2]));
                    int v = mx - mn > satMax ? 0 : (mn - lo) * 255 / (hi - lo);
                    v = v < 0 ? 0 : v > 255 ? 255 : v;
                    byte o = (byte)(255 - v);
                    d[0] = o; d[1] = o; d[2] = o;
                }
            }
        }
        finally { src.UnlockBits(rs); dst.UnlockBits(ds); }
        return dst;
    }

    /// <summary>
    /// The counters' cuts recognized lately, by their pixels' fingerprint, place and factor (the last few, newest first):
    /// the strip is read every 10 s and its numbers rarely change between two reads.
    /// </summary>
    static class Recent
    {
        const int Keep = 12;
        static readonly List<((ulong, Rectangle, double) Key, List<OcrLineBox> Lines)> Reads = new();

        public static List<OcrLineBox>? Get((ulong, Rectangle, double) key)
        {
            lock (Reads)
            {
                int i = Reads.FindIndex(r => r.Key == key);
                if (i < 0) return null;
                var hit = Reads[i]; Reads.RemoveAt(i); Reads.Insert(0, hit);
                return new List<OcrLineBox>(hit.Lines);
            }
        }

        public static void Put((ulong, Rectangle, double) key, List<OcrLineBox> lines)
        {
            lock (Reads)
            {
                Reads.RemoveAll(r => r.Key == key);
                Reads.Insert(0, (key, new List<OcrLineBox>(lines)));
                if (Reads.Count > Keep) Reads.RemoveRange(Keep, Reads.Count - Keep);
            }
        }
    }

    /// <summary>
    /// The strip read one number at a time (2026-10-26). Read whole and boosted, the recognizer skipped both Kinah figures
    /// on most reads: in the three 131029 pictures (tests/replays/strip-2026-10-24-131029) it gave "0 7,811 011.8254",
    /// "0 7,811 11" and "0 7,811", the bag icon as a 0, the blue icon glued to 11,825 and the 29-million figures not at
    /// all, which is the 124 px strip anchor of 2026-10-25 and why the counter was never found that day. Here the icons go
    /// (<see cref="WhiteText"/>, the white digits alone, cut at <paramref name="lo"/>), the strip is cut into runs of
    /// columns with ink (a gap wider than a seventh of its height ends one), and each run is read on its own at
    /// <paramref name="scale"/>. Of 32 ways tried on those pictures, cut at 160 and read at 2x read the most Kinah figures
    /// (5 of 6, never a wrong one) and 7,811 and 11,825 right every time. When no run gives a number, the strip is read
    /// whole as before.
    /// </summary>
    public static async Task<List<OcrLineBox>> ReadNumbersAsync(Bitmap raw, Point origin, int lo = 160, double scale = 2)
    {
        using var wt = WhiteText(raw, 60, lo, lo + 1);
        // each run cut to its ink rows; one narrower than 0.4 of the strip's height is what's left of an icon's white
        // letter, not a counter (a counter under 100 isn't Kinah worth checking)
        var parts = InkRuns(wt).Where(r => r.Width >= wt.Height * 0.4).Select(r => Rows(wt, r)).Where(r => r.Height > 0).ToList();
        var found = new List<OcrLineBox>();
        foreach (var p in parts)
        {
            using var one = wt.Clone(p, wt.PixelFormat);
            var at = new Point(origin.X + p.X, origin.Y + p.Y);
            // a counter cut to the very pixels of one read lately (same place, same factor): the recognizer would say the
            // same again, so its lines stand. The cut is white text alone, cut at one level, so it holds still while the
            // scenery behind the strip moves, until the number itself changes
            var key = (ScreenReader.PixelHash(one), new Rectangle(at, p.Size), scale);
            if (Recent.Get(key) is { } kept) { found.AddRange(kept); continue; }
            var read = await ScreenReader.ReadBoxesAsync(one, at, scale);
            Recent.Put(key, read);
            found.AddRange(read);
        }
        if (Counters(found).Count > 0) return found;
        return await ScreenReader.ReadBoxesAsync(raw, origin, 3, boost: true);
    }

    /// <summary>
    /// <paramref name="lines"/> with the numbers of <paramref name="more"/> (another read of the same strip) added where
    /// <paramref name="lines"/> has none within <paramref name="tolerance"/> px: a second read fills a counter the first
    /// skipped, and never replaces one it read.
    /// </summary>
    public static List<OcrLineBox> Fill(List<OcrLineBox> lines, List<OcrLineBox> more, int tolerance = 40)
    {
        var have = NumberBoxes(lines);
        var gaps = Merged(more).Where(m => !have.Any(b => Math.Abs(b.Left - m.Box.Left) <= tolerance)).ToList();
        return gaps.Count == 0 ? lines : lines.Concat(gaps.Select(g => new OcrLineBox(g.Text, g.Box, new[] { new OcrWordBox(g.Text, g.Box) }))).ToList();
    }

    /// <summary>The rows of <paramref name="run"/> with ink, padded a little: the run cut to its text.</summary>
    static unsafe Rectangle Rows(Bitmap wt, Rectangle run)
    {
        int top = -1, bottom = -1;
        var data = wt.LockBits(new Rectangle(0, 0, wt.Width, wt.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = run.Top; y < run.Bottom; y++)
            {
                byte* row = (byte*)data.Scan0 + y * data.Stride;
                bool any = false;
                for (int x = run.Left; x < run.Right && !any; x++) any = row[x * 3] < 100;
                if (any) { if (top < 0) top = y; bottom = y; }
            }
        }
        finally { wt.UnlockBits(data); }
        if (top < 0) return Rectangle.Empty;
        int pad = Math.Max(2, (bottom - top) / 6);
        int t = Math.Max(run.Top, top - pad), b = Math.Min(run.Bottom, bottom + 1 + pad);
        return new Rectangle(run.X, t, run.Width, b - t);
    }

    /// <summary>The strip's runs of columns with dark (text) pixels in a <see cref="WhiteText"/> picture, padded, left to right, full height.</summary>
    public static unsafe List<Rectangle> InkRuns(Bitmap wt)
    {
        int w = wt.Width, h = wt.Height, gap = Math.Max(4, h / 7), pad = Math.Max(3, h / 12);
        var ink = new bool[w];
        var data = wt.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int x = 0; x < w; x++)
            {
                int n = 0;
                for (int y = 0; y < h && n < 2; y++) if (((byte*)data.Scan0 + y * data.Stride)[x * 3] < 100) n++;
                ink[x] = n >= 2;
            }
        }
        finally { wt.UnlockBits(data); }
        var runs = new List<Rectangle>();
        int start = -1, last = -1;
        for (int x = 0; x <= w; x++)
        {
            bool on = x < w && ink[x];
            if (on) { if (start < 0) start = x; last = x; continue; }
            if (start >= 0 && (x == w || x - last > gap))
            {
                if (last - start + 1 >= Math.Max(4, h / 12))
                {
                    int l = Math.Max(0, start - pad), r = Math.Min(w, last + 1 + pad);
                    runs.Add(new Rectangle(l, 0, r - l, h));
                }
                start = -1;
            }
        }
        return runs;
    }

    /// <summary>A cheap fingerprint of the strip (every fourth pixel), so an unchanged strip isn't recognized again.</summary>
    static unsafe ulong Hash(Bitmap bmp)
    {
        int w = bmp.Width, ht = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, ht), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            ulong h = 14695981039346656037;
            for (int y = 0; y < ht; y += 2)
            {
                uint* row = (uint*)((byte*)data.Scan0 + y * data.Stride);
                for (int x = 0; x < w; x += 4) { h ^= row[x] & 0xF0F0F0; h *= 1099511628211; }
            }
            return h;
        }
        finally { bmp.UnlockBits(data); }
    }
}

/// <summary>
/// Works out which counter on the strip is the Kinah balance and keeps its last trustworthy value. The counter that
/// rose by exactly the Kina the chat counted, between two steady readings, twice, is Kinah. A value is trusted when it
/// moved by exactly the pickups since the last read, or when the strip read the same twice in a row; a misread digit is
/// neither, so it never becomes the balance. Pure logic, so the self-test can drive it.
///
/// Why steady readings (2026-10-26): the counter changes in the frame its chat line appears (kinah-bench timing.md) and
/// the chat count follows 0.8 to 1.9 s later (median 1.1 s over 2026-10-25's 1,395 Kina lines after 12:25: the line's
/// first read, then the vote), while the strip is read every 3 s. In a fight a line is in flight at most reads, so two
/// consecutive reads seldom differ by exactly the Kina counted between them. A counter read the same twice has held
/// still for a read's interval, long enough for the chat to have counted what raised it; two such readings bound a
/// window whose rise is compared with the Kina counted in it. A fall is Kinah spent (the Market's cut, a repair, a
/// teleport): never a match, never forced. Each window judged is one line in reads.log. (The day's 0x itself had a
/// plainer cause: the strip's Kinah figures weren't read at all, <see cref="BalanceReader.ReadNumbersAsync"/>. Rebuilt
/// from the chat, the old rule would have matched in about a third of the reads that moved, but not in a busy fight:
/// tests/replays/text-2026-10-25-kinah-counter-lag.)
/// </summary>
public sealed class BalanceTracker
{
    /// <summary>How far, in screen pixels, a counter's left edge may move between reads (a growing number, a recognizer wobble).</summary>
    public int Tolerance { get; init; } = 40;
    /// <summary>Matches needed before a counter is taken to be Kinah.</summary>
    public int VotesToLock { get; init; } = 2;
    /// <summary>Two steady readings further apart than this aren't compared (the strip wasn't read steadily in between: a loading screen, a menu).</summary>
    public double MaxWindowSeconds { get; init; } = 120;
    /// <summary>Where each window's decision goes (reads.log; the self-test catches them).</summary>
    public Action<string>? Log { get; set; } = CrashLog.Note;

    readonly List<(int Left, int Votes)> _candidates = new();
    // per counter on the strip, its last steady reading: the value, the Kina counted then, and when
    sealed class Steady { public int Left; public long Value; public long Pickups; public DateTime At; }
    readonly List<Steady> _steady = new();
    List<CounterRead>? _prev;
    long _prevPickups;
    long? _lastRaw;
    long _trustedPickups;   // the Kina the chat had read when Balance was last trusted

    /// <summary>Windows between steady readings whose rise was exactly the Kina counted in them (the votes), that didn't match, and that fell.</summary>
    public int WindowsAgreed { get; private set; }
    public int WindowsMismatched { get; private set; }
    public int WindowsFell { get; private set; }

    /// <summary>Where the Kinah counter starts on screen once found; null while it's still being worked out.</summary>
    public int? KinahLeft { get; private set; }
    /// <summary>The last trusted balance; null until the counter is found and read cleanly.</summary>
    public long? Balance { get; private set; }
    public DateTime? BalanceAt { get; private set; }
    public string Note { get; private set; } = "looking for the Kinah counter: pick up some Kina";
    /// <summary>The Kinah counter showed on the strip in the last read (false while it isn't found yet, or the interface is gone).</summary>
    public bool CounterSeen { get; private set; }

    /// <summary>
    /// A move off the last trusted value this large, or one that changes how many digit groups the figure has, is a jump:
    /// it becomes the balance only once read the same way <see cref="JumpReads"/> times over <see cref="JumpSeconds"/>.
    /// Why (2026-10-29, reads.log): the recognizer dropped the Kinah figure's leading "1," ("1@285 ,@300 280,557@309",
    /// a million low and 24 px right, still inside <see cref="Tolerance"/>) and joined a stray copy of its last group
    /// back on ("1,051839@233 839@318" read as 1,051,839,839). Read the same way twice running, each was trusted: the Kina
    /// witness took a million Kinah spent (its pool started again, the lines waiting counted unchecked), then the way
    /// back as a million no line claims, and the minute audit's "over" grew by a million each time (1,405,413 to
    /// 3,482,201 in six minutes) until it said nothing. The old rules stand for everything else, a spend of a few
    /// thousand included. While a jump is held no new trusted reading comes, so after 15 s the witness lets its lines
    /// count as read (KinaWitness.Tick): the chat's own rules, never a refusal on a reading the counter isn't sure of.
    /// A real jump (a purchase, a sale, a mail claim, another character) is the balance 20 s later, once the figure has
    /// been recognized afresh three times and moved only by the Kina picked up in between; the same pixels again add
    /// nothing, since they are the same recognition.
    /// </summary>
    public const long JumpKinah = 100_000;
    public const int JumpReads = 3;
    public const double JumpSeconds = 20;
    sealed class Held { public long Value, Pickups; public int Reads; public DateTime Since; }
    Held? _jump;

    static int Groups(long v) => Math.Abs(v).ToString().Length is var n ? (n + 2) / 3 : 1;
    static bool Jump(long value, long expected)
    {
        long d = Math.Abs(value - expected);
        return d >= JumpKinah || (d >= 1_000 && Groups(value) != Groups(expected));
    }

    /// <summary>One more reading of a jump: true once it has been read the same way (moved only by the Kina picked up) enough times, long enough.</summary>
    bool HoldJump(CounterRead k, bool samePixels, long pickups, DateTime t, long trusted)
    {
        if (_jump == null || k.Value - _jump.Value != pickups - _jump.Pickups)
        {
            _jump = new Held { Value = k.Value, Pickups = pickups, Reads = 1, Since = t };
            Log?.Invoke($"Kinah counter: read {k.Value:N0} at x {k.Left}, {k.Value - trusted:+#,0;-#,0} off the last trusted {trusted:N0} (a digit group dropped or added, or another number): held until read the same way {JumpReads} times over {JumpSeconds:0} s");
            return false;
        }
        if (!samePixels) _jump.Reads++;
        _jump.Value = k.Value; _jump.Pickups = pickups;
        if (_jump.Reads < JumpReads || (t - _jump.Since).TotalSeconds < JumpSeconds) return false;
        Log?.Invoke($"Kinah counter: {k.Value:N0} read the same way {_jump.Reads} times since {_jump.Since.ToLocalTime():HH:mm:ss}: taken as the balance (it was {trusted:N0})");
        _jump = null;
        return true;
    }

    public void Observe(List<CounterRead> cur, long pickupsTotal, bool samePixels, DateTime? now = null)
    {
        var t = now ?? DateTime.UtcNow;
        long picked = _prev == null ? 0 : pickupsTotal - _prevPickups;
        if (KinahLeft == null)
        {
            Windows(cur, pickupsTotal, samePixels, t);
            var best = _candidates.OrderByDescending(x => x.Votes).FirstOrDefault();
            // two counters that rise with every pickup alike (the strip's 2nd and 3rd figures, 2026-10-24: both +15,660 over a
            // farming run, so neither ever won and the counter check never compared once): the rightmost of the tied is taken,
            // the one that doesn't move when Kinah is spent (kinah-bench kinah-counter.md: only the 2nd fell 38,000 on a spend)
            var tied = _candidates.Where(x => x.Votes == best.Votes && x.Votes >= VotesToLock).ToList();
            if (tied.Count > 1 && best.Votes >= VotesToLock + 1) best = tied.OrderByDescending(x => x.Left).First();
            if (best.Votes >= VotesToLock && (_candidates.Count(x => x.Votes >= VotesToLock) == 1 || tied.Count > 1 && best.Votes >= VotesToLock + 1))
            {
                KinahLeft = best.Left;
                // this read is a steady one that just matched the pickups (the same value as the last read), so it counts
                _lastRaw = _prev == null ? null : Near(_prev, best.Left)?.Value;
                Note = "Kinah counter found";
                Log?.Invoke($"Kinah counter found: the number at x {best.Left}, its rise agreed with the chat's Kina in {best.Votes} windows between steady readings");
            }
            else if (_candidates.Count > 0) Note = "Kinah counter: one match so far, waiting for another pickup";
        }
        if (KinahLeft is int left && Near(cur, left) is { } k)
        {
            KinahLeft = k.Left;   // follow the left edge as the number grows a digit
            // the same pixels, or a move of exactly the Kina picked up since the last read (none: the same value twice)
            // ...or the same value read twice running: the Kina witness (Session/KinaWitness.cs) needs readings while the count
            // lags the counter (a Kina line waits for it), and a misread digit is seldom read the same way twice
            // ...or (2026-10-26) a move since the last trusted value of exactly the Kina the chat has read since then: in a
            // fight the counter changes between most reads and the same value twice is rare, so the Kina witness went
            // without a trusted reading for 15 s and let its lines count unchecked
            bool trusted = samePixels || (_lastRaw is long r && _prev != null && picked >= 0 && k.Value - r == picked) || (_lastRaw is long r2 && k.Value == r2)
                || (Balance is long b && k.Value != b && k.Value - b == pickupsTotal - _trustedPickups);
            // a jump off the last trusted value by a digit group (2026-10-29) is held until it is read the same way again
            if (Balance is long tb && Jump(k.Value, tb + pickupsTotal - _trustedPickups))
                trusted = trusted && HoldJump(k, samePixels, pickupsTotal, t, tb);
            else _jump = null;   // back on the trusted value's track: whatever was held was a misread
            if (trusted) { Balance = k.Value; BalanceAt = t; _trustedPickups = pickupsTotal; Note = "Kinah balance read"; }
            _lastRaw = k.Value;
        }
        CounterSeen = KinahLeft is int seenLeft && Near(cur, seenLeft) != null;
        _prev = cur; _prevPickups = pickupsTotal;
    }

    /// <summary>
    /// While the Kinah counter isn't known: each counter read the same as last time (or the same pixels) is a steady
    /// reading. Against that counter's previous steady reading, a rise of exactly the Kina counted in between is a vote;
    /// any other rise, a fall or a window too long is not, and each is one line. The same steady value again moves the
    /// window's start up to now: Kina counted while the counter held still was a late count of an earlier rise (or a line
    /// the counter never showed), and belongs to no later window.
    /// </summary>
    void Windows(List<CounterRead> cur, long pickups, bool samePixels, DateTime t)
    {
        foreach (var c in cur)
        {
            var p = _prev == null ? null : Near(_prev, c.Left);
            if (!samePixels && (p == null || p.Value != c.Value)) continue;   // moving, or not read last time: not steady
            var s = _steady.FirstOrDefault(x => Math.Abs(x.Left - c.Left) <= Tolerance);
            if (s == null) { _steady.Add(new Steady { Left = c.Left, Value = c.Value, Pickups = pickups, At = t }); continue; }
            if (s.Value == c.Value) { s.Left = c.Left; s.Pickups = pickups; s.At = t; continue; }
            long rise = c.Value - s.Value, counted = pickups - s.Pickups;
            double secs = (t - s.At).TotalSeconds;
            string window = $"Kinah counter search, the number at x {c.Left}: between steady readings at {s.At.ToLocalTime():HH:mm:ss} and {t.ToLocalTime():HH:mm:ss}";
            if (secs > MaxWindowSeconds) Log?.Invoke($"{window} ({secs:0} s, too long to judge) it went from {s.Value:N0} to {c.Value:N0}: not compared");
            else if (rise < 0)
            {
                WindowsFell++;
                Log?.Invoke($"{window} it fell {-rise:N0} (Kinah spent: the Market's cut, a repair, a teleport) while the chat counted {counted:N0}: no match");
            }
            else if (counted > 0 && rise == counted)
            {
                WindowsAgreed++;
                int i = _candidates.FindIndex(x => Math.Abs(x.Left - c.Left) <= Tolerance);
                if (i < 0) _candidates.Add((c.Left, 1)); else _candidates[i] = (c.Left, _candidates[i].Votes + 1);
                Log?.Invoke($"{window} it rose {rise:N0} and the chat counted {counted:N0}: agrees (vote {_candidates.First(x => Math.Abs(x.Left - c.Left) <= Tolerance).Votes})");
            }
            else
            {
                WindowsMismatched++;
                Log?.Invoke($"{window} it rose {rise:N0} and the chat counted {counted:N0}: no match");
            }
            s.Left = c.Left; s.Value = c.Value; s.Pickups = pickups; s.At = t;
        }
    }

    CounterRead? Near(List<CounterRead> list, int left) => list.Where(c => Math.Abs(c.Left - left) <= Tolerance).OrderBy(c => Math.Abs(c.Left - left)).FirstOrDefault();
}
