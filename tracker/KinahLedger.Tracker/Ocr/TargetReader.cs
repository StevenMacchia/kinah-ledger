using System.Drawing;
using System.Text.RegularExpressions;

namespace KinahLedger.Ocr;

/// <summary>
/// Reads the target bar at the top-centre of the game: the name of the enemy being fought. What it says is a best
/// guess about who paid the Kinah that lands a moment later. With several enemies on the player the bar shows one of
/// them, so every figure credited this way is marked as a guess, here and on the site. A name has to be read twice
/// in a row before it is trusted, and the last trusted name keeps its time, so a pickup within the grace window after
/// the bar emptied (the enemy died) still goes to it.
/// </summary>
public sealed partial class TargetReader
{
    /// <summary>The top-centre band that holds the target's name and health bar.</summary>
    public static Rectangle Strip(Rectangle game) =>
        new(game.Left + (int)(game.Width * 0.33), game.Top, (int)(game.Width * 0.34), Math.Max(40, (int)(game.Height * 0.11)));

    /// <summary>A name: capitalized words, letters, apostrophes and hyphens; no digits, no brackets.</summary>
    [GeneratedRegex(@"^[A-Z][A-Za-z'’\- ]{2,39}$")]
    private static partial Regex Shape();

    /// <summary>Level tags, percentages and bracketed bits beside the name.</summary>
    [GeneratedRegex(@"\b(?:lv|lvl|level)\.?\s*\d+\b|\d+\s*%|\[[^\]]*\]|\bhp\b", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();

    /// <summary>
    /// The game's own notices, which pop up in the same top-centre band as the target bar ("Title acquired", "Quest
    /// completed"): a line with one of these words is a notice, never an enemy, and isn't even noted as an unlisted name.
    /// </summary>
    [GeneratedRegex(@"\b(?:acquired|obtained|completed?|unlocked|learned|registered|received|gained|achieved|achievement|reached|succeeded|has been|you have)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex Notice();

    // the tracker's own panel labels and a few UI words that can land in the band
    static readonly HashSet<string> Not = new(StringComparer.OrdinalIgnoreCase)
    {
        "Kinah", "Kinah Ledger", "Target", "Elite", "Boss", "Normal", "Hero", "Legendary", "Total Estimated Value", "Drops Value", "Kinah Hr",
    };

    /// <summary>
    /// Enemy names as the game prints them on the target bar: data/mobs.txt, built into the exe. The whitelist for Kinah
    /// by enemy, the same file the site reads: a name not on it, exactly or as a close misread, is never credited or sent.
    /// </summary>
    public static readonly string[] Known = LoadMobs();

    static string[] LoadMobs()
    {
        try
        {
            using var stream = KinahLedger.Data.DataFiles.Open("mobs.txt");
            if (stream == null) return Array.Empty<string>();
            using var r = new StreamReader(stream);
            var names = new List<string>();
            while (r.ReadLine() is { } line) { var t = line.Trim(); if (t.Length > 0 && !t.StartsWith('#')) names.Add(t); }
            return names.ToArray();
        }
        catch (Exception) { return Array.Empty<string>(); }
    }

    /// <summary>
    /// Lower case, with "rn" read as "m" on both sides: the recognizer often reads an m as rn ("Kalgolern" for Kalgolem),
    /// which is two edits and more than the misread allowance for a short name. No two names on the list collide this way.
    /// </summary>
    static string Norm(string s) => s.ToLowerInvariant().Replace("rn", "m");
    static readonly string[] KnownNorm = Known.Select(Norm).ToArray();

    /// <summary>The list's spelling of a name read off the bar, allowing a letter of misread per seven; null when it isn't on the list.</summary>
    public static string? Match(string read)
    {
        var low = Norm(read.Trim());
        for (int i = 0; i < Known.Length; i++) if (KnownNorm[i] == low) return Known[i];
        // the closest name within its misread allowance, not the first in the list: "Aullaeu Forest Giant Sparkie" sits before
        // "Aullaeu Forest Sparkie" alphabetically, and a first hit would fold one into the other (2026-10-24). A tie goes to
        // the longer name
        int best = -1, bestD = int.MaxValue;
        for (int i = 0; i < Known.Length; i++)
        {
            int max = Math.Max(1, KnownNorm[i].Length / 7);
            if (Math.Abs(KnownNorm[i].Length - low.Length) > max) continue;
            int d = Edit(KnownNorm[i], low);
            if (d <= max && (d < bestD || (d == bestD && Known[i].Length > Known[best].Length))) { best = i; bestD = d; }
        }
        if (best >= 0) return Known[best];
        // the bar cut the name short ("Drana Processing Mainte"): the one enemy whose name starts with what was read
        if (low.Length >= 10)
        {
            string? only = null;
            for (int i = 0; i < Known.Length; i++)
                if (KnownNorm[i].StartsWith(low, StringComparison.Ordinal)) { if (only != null && only != Known[i]) return null; only = Known[i]; }
            return only;
        }
        return null;
    }

    /// <summary>
    /// The enemy a Soul Points line names. The line gives the kind ("Drakan Probe"); the enemy list may hold it under a
    /// longer name ("Snowfield Drakan Probe"). In order: an enemy just on the target bar whose name is or ends with the
    /// kind, the kind itself on the list, the one enemy on the list ending with it, else the kind as read, tidied.
    /// </summary>
    public static string EnemyForSoul(string kind, IEnumerable<string> recentTargets, IEnumerable<string>? zoneEnemies = null)
    {
        var k = System.Text.RegularExpressions.Regex.Replace(kind, @"[^A-Za-z' ]+", " ");
        k = System.Text.RegularExpressions.Regex.Replace(k, @"\s+", " ").Trim();
        if (k.Length < 3) return "";
        // who can have this soul: enemies whose loot table lists it, and enemies whose name is it or ends with it
        var can = new HashSet<string>(KinahLedger.Data.LootBook.Current.EnemiesWithSoul(k), StringComparer.OrdinalIgnoreCase);
        foreach (var n in Known) if (string.Equals(n, k, StringComparison.OrdinalIgnoreCase) || n.EndsWith(" " + k, StringComparison.OrdinalIgnoreCase)) can.Add(n);
        bool Fits(string n) => can.Contains(n) || string.Equals(n, k, StringComparison.OrdinalIgnoreCase) || n.EndsWith(" " + k, StringComparison.OrdinalIgnoreCase);
        // 1. the HP bar just showed one of them  2. one already killed here  3. the only one  4. the soul's own name, never a guess
        foreach (var t in recentTargets) if (Fits(t)) return t;
        // an enemy already killed here, only when no other enemy of its area on the list has this soul too: "Sparkie" fits
        // both Aullaeu Forest Sparkie and Aullaeu Forest Giant Sparkie, and the one killed first took every later Sparkie
        // kill, giants included (Steven, 2026-10-24: "Giant Sparkie and Sparkie really fucked up"). Then the soul is named
        // as read, never folded into a look-alike
        if (zoneEnemies != null)
            foreach (var z in zoneEnemies)
            {
                if (!Fits(z)) continue;
                var area = z.Split(' ')[0];
                if (can.Count(c => c.StartsWith(area + " ", StringComparison.OrdinalIgnoreCase)) <= 1) return z;
                break;
            }
        if (can.Count == 1) return can.First();
        return System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(k.ToLowerInvariant());
    }

    // ---- gathering nodes on the bar (2026-10-24) ----
    // A targeted node shows its name where an enemy's would, read in pieces ("Orichalcum", then "Ore"; "Kukuru", then
    // "Vege", "Vegetable", "Ftable"). Those were logged as enemies not on the list; they name the node being gathered.
    static readonly HashSet<string> MobWords = Known.SelectMany(n => System.Text.RegularExpressions.Regex.Split(n.ToLowerInvariant(), "[^a-z]+")).Where(w => w.Length >= 4).ToHashSet();

    /// <summary>The gathering node the bar last named, and when; null before any.</summary>
    public KinahLedger.Data.GatheringCatalog.GatherNode? Node { get; private set; }
    public DateTime NodeAt { get; private set; } = DateTime.MinValue;
    DateTime _nodeNoted = DateTime.MinValue;

    /// <summary>
    /// Text on the bar that names no enemy on the list: a gathering node when it matches one (logged "node: …" when the node
    /// changes or a minute on), true then. Also what replay feeds (ReplayBank's "target" reads).
    /// </summary>
    internal bool SeeNode(string text, DateTime now)
    {
        if (Match(text.Trim()) != null || KinahLedger.Data.GatheringCatalog.MatchNode(text, MobWords.Contains) is not { } node) return false;
        if (Node?.Name != node.Name || (now - _nodeNoted).TotalSeconds > 60) { CrashLog.Note($"node: {node.Name} (target bar read \"{text.Trim()}\"), credited to gathering"); _nodeNoted = now; }
        // a piece that names only the skill ("Log") keeps a fuller name of the same skill read just before
        if (node.Material == null && Node is { Material: not null } prev && prev.Family == node.Family && (now - NodeAt).TotalSeconds <= 60) node = prev;
        Node = node; NodeAt = now;
        return true;
    }

    static int Edit(string a, string b)
    {
        var prev = new int[b.Length + 1]; var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++) cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    // ---- reward screens ----
    // The same top-centre band shows the title of the Daeva Pass, a shop or a reward window while one is open ("Daeva
    // Pass", "Pass Shop", "Daeva Pass Level Reward", "Trade Shop", "Quna Shop"). Kinah and items that land while one is
    // open, and for RewardGraceSeconds after its title was last seen, are rewards: never farming Kinah, never drops.
    public const double RewardGraceSeconds = 3;

    [GeneratedRegex(@"\b(?:pass|shop|shops|reward|rewards)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RewardWord();

    /// <summary>A pass, shop or reward window's title, and not an enemy's name.</summary>
    public static bool IsRewardTitle(string text) => RewardWord().IsMatch(text) && Match(text.Trim()) == null;

    // ---- the crafting window ----
    // Open, it lists the crafting skills along the top of the screen, in the same band. While it is open the chat
    // underneath is mostly hidden, so "Successfully crafted" is often never read: the item line alone says what was made.
    public const double CraftGraceSeconds = 10;
    /// <summary>
    /// How long after the crafting window's last sign (its skill tabs in the band, its "Show acquired designs only" over
    /// the chat) it still counts as open. A queue of crafts runs for minutes with the chat hidden, and the loot list beside
    /// the character shows each result well after the last sign (16:52, a longsword 16 s and 40 s after): 60 s, and only
    /// after the sign, never before it (Steven, 2026-10-22: crafting is read from the window and the loot list, not chat).
    /// </summary>
    public const double CraftHoldSeconds = 60;
    public static bool CraftOpen(DateTime at, DateTime t) => (t - at).TotalSeconds is >= -CraftGraceSeconds and <= CraftHoldSeconds;
    static readonly string[] CraftTabs = { "Weaponsmithing", "Blacksmithing", "Armorsmithing", "Handicrafting", "Alchemy", "Cooking", "Cookinq" };
    /// <summary>A crafting skill tab: the line alone, or two tab names on one line (the read can join the row).</summary>
    public static bool IsCraftTab(string text)
    {
        var t = text.Trim();
        if (CraftTabs.Any(c => t.Equals(c, StringComparison.OrdinalIgnoreCase))) return true;
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Count(w => CraftTabs.Any(c => w.Equals(c, StringComparison.OrdinalIgnoreCase))) >= 2;
    }
    /// <summary>When the crafting window's skill tabs were last seen in the band.</summary>
    public DateTime CraftAt { get; private set; } = DateTime.MinValue;
    bool _craftSeen;
    public void MarkCraft(DateTime t) => CraftAt = t;

    /// <summary>When a reward screen's title was last seen in the band.</summary>
    public DateTime RewardAt { get; private set; } = DateTime.MinValue;
    bool _rewardSeen;
    public void MarkReward(DateTime t) { Opened(t); RewardAt = t; }
    /// <summary>For replay: a reward screen recorded open at <paramref name="t"/> with this title.</summary>
    internal void MarkReward(DateTime t, string title) { Opened(t); RewardAt = t; RewardTitle = title; }
    /// <summary>When the reward screen now open (or last open) first showed: its opening, not its last read.</summary>
    public DateTime RewardFrom { get; private set; } = DateTime.MinValue;
    void Opened(DateTime t) { if ((t - RewardAt).TotalSeconds > RewardGraceSeconds) RewardFrom = t; }
    /// <summary>
    /// A reward screen that opened between <paramref name="from"/> (a second's slack) and <paramref name="to"/>, and is open at
    /// <paramref name="to"/>: the window that covered the chat while its reads didn't line up.
    /// </summary>
    public bool RewardOpenedIn(DateTime from, DateTime to) => RewardOpen(to) && RewardFrom >= from.AddSeconds(-1) && RewardFrom <= to;
    /// <summary>The reward screen's title as last read ("Victory Reward", "Trade Shop").</summary>
    public string RewardTitle { get; private set; } = "";
    /// <summary>True while a reward screen is open, or was seen within the last <see cref="RewardGraceSeconds"/>.</summary>
    public bool RewardOpen(DateTime t) => (t - RewardAt).TotalSeconds is >= -1 and <= RewardGraceSeconds;

    /// <summary>The last name-shaped text on the bar that isn't on the list, so a missing enemy can be named and added.</summary>
    public string Unlisted { get; private set; } = "";
    /// <summary>When <see cref="Unlisted"/> was last read: the window only mentions it while it is recent, not for the rest of the session.</summary>
    public DateTime UnlistedAt { get; private set; } = DateTime.MinValue;
    readonly HashSet<string> _noted = new(StringComparer.OrdinalIgnoreCase);

    string? _pending;
    ulong _hash;
    public long Reads { get; private set; }
    /// <summary>The last trusted target name, and when it was last seen on the bar.</summary>
    public string? Name { get; private set; }
    public DateTime NameAt { get; private set; }

    /// <summary>
    /// One look at the band. <paramref name="names"/> false (the game's data names the enemies): the name-colour read, which
    /// is there for gold enemy names, is left out, and only the brightness read runs, for the reward, shop and crafting
    /// windows' titles (white text); enemy names it happens to read still count as before.
    /// </summary>
    public async Task TickAsync(Rectangle game, bool names = true)
    {
        var strip = Strip(game);
        using var raw = ScreenReader.Capture(strip);
        var h = Hash(raw);
        if (h == _hash && Reads > 0)
        {
            // the same pixels: the bar hasn't changed, so the name it showed is still the target, and a reward screen is still open
            if (Name != null && _pending == Name) NameAt = DateTime.UtcNow;
            if (_rewardSeen) RewardAt = DateTime.UtcNow;
            if (_craftSeen) CraftAt = DateTime.UtcNow;
            return;
        }
        _hash = h;
        var lines = await ReadStripAsync(raw, strip.Location, KinahLedger.Update.RemoteConfig.Current.TargetSized, names: names);
        Reads++;
        bool was = _craftSeen;
        _craftSeen = lines.Any(l => IsCraftTab(l.Text));
        if (_craftSeen) CraftAt = DateTime.UtcNow;
        // logged, so a craft counted wrong can be checked against when the window was really seen
        if (_craftSeen != was) CrashLog.Note(_craftSeen ? "crafting window seen (its skill tabs at the top)" : "crafting window's tabs gone");
        var title = _craftSeen ? null : lines.Select(l => l.Text.Trim()).FirstOrDefault(IsRewardTitle);
        bool wasReward = _rewardSeen;
        _rewardSeen = title != null;
        if (title != null)
        {
            if ((DateTime.UtcNow - RewardAt).TotalSeconds > RewardGraceSeconds)
            {
                CrashLog.Note($"reward screen open ({title}): its Kinah and items are rewards, not farming");
                KinahLedger.Session.ReadTrace.Signal(DateTime.UtcNow, "reward", title);
                RewardFrom = DateTime.UtcNow;
            }
            RewardAt = DateTime.UtcNow;
            RewardTitle = title;
        }
        else if (wasReward) KinahLedger.Session.ReadTrace.Signal(DateTime.UtcNow, "reward", "");
        var found = FindName(lines.Select(l => (l.Box.Top, l.Text)), out var unlisted);
        // a gathering node on the bar ("Orichalcum", "Ore", "Vege…"): gathering's, never an unlisted enemy
        if (found == null && unlisted.Length > 0 && SeeNode(unlisted, DateTime.UtcNow)) { _pending = null; return; }
        if (found == null && unlisted.Length > 0)
        {
            Unlisted = unlisted; UnlistedAt = DateTime.UtcNow;
            if (_noted.Count < 200 && _noted.Add(unlisted)) CrashLog.Note($"target bar: not an enemy on the list, not credited: {unlisted}");
        }
        if (found == null)
        {
            // a garbled read of the enemy already on the bar ("Hgrcl Kalgolem", or a bare "Kalgolem", while fighting Hard
            // Kalgolems) keeps it: farming one kind of mob, the bar names the same enemy, and one clean read says which
            if (Name != null && unlisted.Length > 0 && Close(unlisted, Name)) { NameAt = DateTime.UtcNow; _pending = Name; return; }
            _pending = null; return;   // nothing targeted: the last name keeps its time for the grace window
        }
        // a name on the enemy list is trusted on its first read: the list is the guard against garbage, and a mob that
        // dies in two seconds was never read twice (Steven, 2026-10-21: 8 kills, 1 credited)
        Name = found; NameAt = DateTime.UtcNow; _pending = found;
    }

    // ---- sizing the band's reads (ocr.target_sized, 2026-10-24) ----
    // On a 5120x2160 window the band is 1740x237 and both reads ran at 3x: two recognitions of 5220x711 once a second in
    // fights. Sized, each read is cut to the extent of its own text (the gold pixels for the name-colour read, the dark
    // pixels of the boosted band for the brightness read, a margin of an eighth of the band's height around them; no text
    // at all: no recognition, since a blank page reads as nothing) and enlarged from the band's own measured text height
    // (TextScale): 3x until five words have been measured and for text under 18 px, else aimed at 36 px but never under
    // 2x. The bench's 48 drawn bands (bench --sizing --sweep target) read every enemy right at 1.5x and 2x, and missed one
    // at 1.25x; drawn chats read worse at 1.25x than at 2x, so the band keeps a margin.

    /// <summary>The band's enlarging factor, measured from its own words (3x until five words have been read).</summary>
    readonly TextScale _scale = new(3, 36) { ToTarget = () => true, Least = 2 };
    /// <summary>The factor the band's next sized read uses.</summary>
    public double Factor => _scale.Factor;
    /// <summary>The band text's height on screen, once measured.</summary>
    public double? TextPx => _scale.TextPx;
    /// <summary>The pixels the last read recognized, before enlarging (for the bench).</summary>
    public long LastPixels { get; private set; }

    /// <summary>The last recognized cut of the name-colour read [0] and of the brightness read [1]: its pixels' fingerprint, place on screen, factor and lines.</summary>
    sealed record Cut(ulong Hash, Rectangle At, double F, IReadOnlyList<OcrLineBox> Lines);
    readonly Cut?[] _cuts = new Cut?[2];
    /// <summary>Forgets the last cuts, so the next read recognizes afresh (the bench times recognitions, not the cache).</summary>
    internal void ForgetCuts() => Array.Clear(_cuts);

    /// <summary>
    /// The lines in a capture of the band, from both reads: the name-colour read (gold over bright scenery, where the
    /// brightness read has no contrast) and the brightness read (names drawn in white, reward titles, the crafting tabs).
    /// <paramref name="sized"/> false: the whole band, 3x, both reads, as before 2026-10-24.
    /// </summary>
    public async Task<List<OcrLineBox>> ReadStripAsync(Bitmap raw, Point origin, bool sized, double? factor = null, bool names = true)
    {
        if (!sized)
        {
            LastPixels = (names ? 2L : 1L) * raw.Width * raw.Height;
            var all = new List<OcrLineBox>();
            if (names) { using var g0 = ScreenReader.NameMask(raw); all.AddRange(await ScreenReader.ReadBoxesAsync(g0, origin, 3)); }
            all.AddRange(await ScreenReader.ReadBoxesAsync(raw, origin, 3, boost: true));
            return all;
        }
        using var gold = names ? ScreenReader.NameMask(raw) : null;
        using var bright = ScreenReader.Boost(raw);
        double f = factor ?? _scale.Factor;
        int margin = Math.Max(8, raw.Height / 8);
        var lines = new List<OcrLineBox>();
        long px = 0;
        var both = new[] { gold, bright };
        for (int k = 0; k < both.Length; k++)
        {
            var bw = both[k];
            if (bw == null || InkBox(bw, margin) is not { } box) continue;
            px += (long)box.Width * box.Height;
            using var cut = box.Size == bw.Size ? (Bitmap)bw.Clone() : bw.Clone(box, bw.PixelFormat);
            var at = new Rectangle(origin.X + box.X, origin.Y + box.Y, box.Width, box.Height);
            // the same black-and-white pixels at the same place and factor as this read's last recognition: the recognizer
            // would say the same again (the gold name holds still while the scenery behind the band moves), so its lines stand
            ulong hash = ScreenReader.PixelHash(cut);
            if (_cuts[k] is { } last && last.Hash == hash && last.At == at && last.F == f) { lines.AddRange(last.Lines); continue; }
            // the brightness read's picture is already boosted (Boost works pixel by pixel, so a cut of it is the cut's boost)
            var read = await ScreenReader.ReadBoxesAsync(cut, at.Location, f);
            _cuts[k] = new Cut(hash, at, f, read);
            lines.AddRange(read);
        }
        LastPixels = px;
        var heights = lines.SelectMany(l => l.Words ?? Array.Empty<OcrWordBox>()).Where(w => w.Text.Count(char.IsLetter) >= 3).Select(w => (double)w.Box.Height).ToList();
        if (factor == null && _scale.Observe(heights)) CrashLog.Note($"target bar: its text is {_scale.TextPx:0} px tall on this screen: now read at {_scale.Factor:0.##}x (was {f:0.##}x)");
        return lines;
    }

    /// <summary>
    /// The extent of the dark pixels in a black-on-white picture (rows and columns with two or more), grown by
    /// <paramref name="margin"/> and kept inside the picture; the whole picture when that covers nine tenths of it; null
    /// when it has no dark pixels at all.
    /// </summary>
    internal static unsafe Rectangle? InkBox(Bitmap bw, int margin)
    {
        int w = bw.Width, h = bw.Height;
        var rows = new int[h]; var cols = new int[w];
        var data = bw.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* p = (byte*)data.Scan0 + y * data.Stride;
                for (int x = 0; x < w; x++, p += 3)
                    if (p[0] < 128) { rows[y]++; cols[x]++; }
            }
        }
        finally { bw.UnlockBits(data); }
        int top = Array.FindIndex(rows, n => n >= 2), bottom = Array.FindLastIndex(rows, n => n >= 2);
        int left = Array.FindIndex(cols, n => n >= 2), right = Array.FindLastIndex(cols, n => n >= 2);
        if (top < 0 || left < 0) return null;
        var box = Rectangle.FromLTRB(Math.Max(0, left - margin), Math.Max(0, top - margin), Math.Min(w, right + 1 + margin), Math.Min(h, bottom + 1 + margin));
        return (long)box.Width * box.Height >= 0.9 * w * h ? new Rectangle(0, 0, w, h) : box;
    }

    /// <summary>
    /// True when a read that matched nothing is a garbled read of <paramref name="name"/>: within about a third of its
    /// letters, or ending in its last word ("Kalgolem" for "Hard Kalgolem") when that word is five letters or more.
    /// </summary>
    internal static bool Close(string read, string name)
    {
        string r = Norm(read.Trim()), n = Norm(name);
        if (r.Length < 4) return false;
        int max = Math.Max(2, (int)(n.Length * 0.35));
        if (Math.Abs(r.Length - n.Length) <= max && Edit(r, n) <= max) return true;
        var last = n.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        return last.Length >= 5 && r.EndsWith(last, StringComparison.Ordinal);
    }

    /// <summary>
    /// The enemy named on the bar, from the lines read in the band. The game prints the level first and the distance
    /// after ("45 Highland Karnif 1m"), and the enemy's own target can share the line ("45 Swoly"), so words with digits
    /// are dropped and the name is looked for in the whole line, then in any run of two or more of its words.
    /// <paramref name="unlisted"/> is the first name-shaped text that isn't on the list, for the log.
    /// </summary>
    public static string? FindName(IEnumerable<(int Top, string Text)> lines, out string unlisted)
    {
        unlisted = "";
        foreach (var (_, text) in lines.OrderBy(l => l.Top))
        {
            if (Notice().IsMatch(text)) continue;   // "Title acquired": a game notice in the band, not a name
            var words = Noise().Replace(text, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim('.', ',', ':', ';', '|', '(', ')'))
                .Where(w => w.Length >= 2 && !w.Any(char.IsDigit))
                .ToList();
            if (words.Count == 0) continue;
            var t = string.Join(' ', words);
            if (t.Length < 3 || Not.Contains(t) || ZoneLocator.Known.Contains(t, StringComparer.OrdinalIgnoreCase)) continue;
            if (Match(t) is { } whole) return whole;
            for (int len = words.Count - 1; len >= 2; len--)
                for (int at = 0; at + len <= words.Count; at++)
                    if (Match(string.Join(' ', words.Skip(at).Take(len))) is { } part) return part;
            if (unlisted.Length == 0 && Shape().IsMatch(t)) unlisted = t;
        }
        return null;
    }

    /// <summary>A cheap fingerprint of the strip from a grid of sampled pixels, so an unchanged bar isn't recognized again.</summary>
    static ulong Hash(Bitmap b)
    {
        ulong h = 14695981039346656037;
        int sx = Math.Max(1, b.Width / 48), sy = Math.Max(1, b.Height / 8);
        for (int y = 0; y < b.Height; y += sy)
            for (int x = 0; x < b.Width; x += sx)
            {
                var c = b.GetPixel(x, y);
                h ^= (ulong)((c.R >> 3) << 10 | (c.G >> 3) << 5 | (c.B >> 3)); h *= 1099511628211;
            }
        return h;
    }
}
