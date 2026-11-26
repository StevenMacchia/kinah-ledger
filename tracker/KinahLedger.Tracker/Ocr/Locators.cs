using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace KinahLedger.Ocr;

/// <summary>
/// Where the game window is, in screen pixels, and whether a part of it can be seen. Borderless and windowed modes both
/// report a real rectangle. The tracker reads the screen, not the game, so it only reads a part of the game nothing covers.
/// </summary>
public static class GameWindow
{
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint key, out byte alpha, out uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out RECT value, int size);

    const uint GW_HWNDPREV = 3, GW_OWNER = 4, LWA_ALPHA = 2;
    const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000, DWMWA_EXTENDED_FRAME_BOUNDS = 9, DWMWA_CLOAKED = 14;

    /// <summary>The game's window and every process id that belongs to the game, from the last successful <see cref="Find"/>.</summary>
    sealed record Found(IntPtr Handle, HashSet<uint> Pids);
    static volatile Found? _found;
    /// <summary>The game window's handle from the last successful <see cref="Find"/> (for window capture); zero when none.</summary>
    public static IntPtr Handle => _found?.Handle ?? IntPtr.Zero;

    /// <summary>True when the last <see cref="Find"/> saw a game process, window or not (still loading, minimized).</summary>
    public static bool ProcessSeen { get; private set; }
    /// <summary>The game's process ids at the last <see cref="Find"/>, window or not: the packet reader finds the game's server connection by them.</summary>
    public static IReadOnlyCollection<uint> Pids { get; private set; } = Array.Empty<uint>();

    // ---- the window found is kept (2026-12-10): every pass asked for it, and each ask listed every process on the PC (a few
    // hundred Process objects, ~0.15 MB/s of garbage and the CPU to fill them). While the window found last is still the
    // game's, shown and big enough, its place is read from it; the processes are listed again when it is gone or minimized,
    // when another list of names is asked for, and every FullScanSeconds all the same (a game process started beside it). ----
    static readonly object ScanGate = new();
    static string _scanHints = "";
    static long _scanAt, _missAt;
    /// <summary>How long the window found is trusted before the processes are listed again anyway.</summary>
    const double FullScanSeconds = 30;
    /// <summary>After a listing that found no window, how long Find answers "none" before listing again.</summary>
    const double MissSeconds = 2;
    /// <summary>For the tests: process listings so far.</summary>
    internal static int Scans;

    public static Rectangle? Find(IEnumerable<string> processHints)
    {
        var hints = processHints.Select(h => h.ToLowerInvariant()).ToArray();
        var key = string.Join("\n", hints);
        lock (ScanGate)
        {
            if (key == _scanHints && _scanAt != 0 && Stopwatch.GetElapsedTime(_scanAt).TotalSeconds < FullScanSeconds)
            {
                if (_found is { } f && Usable(f) is { } kept) return kept;
                if (_missAt != 0 && Stopwatch.GetElapsedTime(_missAt).TotalSeconds < MissSeconds) return null;
            }
            return Scan(hints, key);
        }
    }

    /// <summary>The window found last, where it is now: null when it is gone, minimized, too small, no longer a main window, or another process's.</summary>
    static Rectangle? Usable(Found f)
    {
        var h = f.Handle;
        if (!IsWindow(h) || IsIconic(h) || !IsWindowVisible(h) || GetWindow(h, GW_OWNER) != IntPtr.Zero || !GetWindowRect(h, out var r)) return null;
        GetWindowThreadProcessId(h, out var pid);
        if (!f.Pids.Contains(pid)) return null;
        var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        return rect.Width >= 640 && rect.Height >= 360 ? rect : null;
    }

    static Rectangle? Scan(string[] hints, string key)
    {
        Scans++;
        var pids = new HashSet<uint>();
        Rectangle? found = null; var handle = IntPtr.Zero;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (!hints.Any(h => p.ProcessName.ToLowerInvariant().Contains(h))) continue;
                pids.Add((uint)p.Id);
                if (found != null) continue;
                var h = p.MainWindowHandle;
                if (h == IntPtr.Zero || IsIconic(h) || !GetWindowRect(h, out var r)) continue;
                var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                if (rect.Width >= 640 && rect.Height >= 360) { found = rect; handle = h; }
            }
            catch (Exception) { /* process went away */ }
            finally { p.Dispose(); }
        }
        if (found != null) _found = new Found(handle, pids);
        ProcessSeen = pids.Count > 0;
        Pids = pids;
        _scanHints = key; _scanAt = Stopwatch.GetTimestamp();
        _missAt = found == null ? _scanAt : 0;
        return found;
    }

    /// <summary>True while the game is the window the player is using.</summary>
    public static bool InFront(IEnumerable<string> processHints)
    {
        var f = Current(processHints);
        if (f == null) return false;
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return f.Pids.Contains(pid);
    }

    /// <summary>
    /// What keeps this part of the game from being read, in a few words ("chrome", "the game is closed or minimized"), or
    /// null when it can be read. A window on top of the game would otherwise be read as if it were the game: its text
    /// could be counted as loot. Windows that let clicks through (frame counters, recording badges), fully transparent
    /// ones, windows on another desktop and the game's own windows don't count.
    /// </summary>
    public static string? Covered(Rectangle area, IEnumerable<string> processHints)
    {
        var f = Current(processHints);
        if (f == null) return "the game is closed or minimized";
        int n = 0;
        for (var h = GetWindow(f.Handle, GW_HWNDPREV); h != IntPtr.Zero && n < 5000; h = GetWindow(h, GW_HWNDPREV), n++)
        {
            if (!IsWindowVisible(h) || IsIconic(h)) continue;
            GetWindowThreadProcessId(h, out var pid);
            if (f.Pids.Contains(pid)) continue;
            long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
            // a click-through window: a screen-wide overlay (a GPU tool's) is let through, since it would stop reading
            // for good; a small one is a pop-up over the game (a browser's tab preview put browser text in the chat read,
            // 2026-10-22 14:41), so it covers like any window. Our own panel is let through: it is read through on purpose.
            if ((ex & WS_EX_TRANSPARENT) != 0)
            {
                GetWindowThreadProcessId(h, out var tpid);
                var tb = Bounds(h);
                var gb = Bounds(f.Handle);
                bool screenWide = tb.Width >= gb.Width * 0.8 && tb.Height >= gb.Height * 0.8;
                if (screenWide || tpid == (uint)Environment.ProcessId || !tb.IntersectsWith(area)) continue;
                return NameOf(tpid);
            }
            if ((ex & WS_EX_LAYERED) != 0 && GetLayeredWindowAttributes(h, out _, out var alpha, out var how) && (how & LWA_ALPHA) != 0 && alpha == 0) continue;
            if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            var r = Bounds(h);
            if (r.Width <= 0 || r.Height <= 0 || !r.IntersectsWith(area)) continue;
            return NameOf(pid);
        }
        return null;
    }

    static Found? Current(IEnumerable<string> processHints)
    {
        var f = _found;
        if (f != null && IsWindow(f.Handle) && !IsIconic(f.Handle)) return f;
        return Find(processHints) != null ? _found : null;
    }

    static Rectangle Bounds(IntPtr h)
    {
        // what is drawn: GetWindowRect also counts the invisible resize border around ordinary windows
        if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT d, Marshal.SizeOf<RECT>()) == 0) return Rectangle.FromLTRB(d.Left, d.Top, d.Right, d.Bottom);
        return GetWindowRect(h, out var r) ? Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : Rectangle.Empty;
    }

    static string NameOf(uint pid)
    {
        if (pid == (uint)Environment.ProcessId) return "Kinah Ledger's own window";
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch (Exception) { return "another window"; }
    }
}

/// <summary>
/// Finds the chat without anyone dragging a box: the chat's lines sit directly above the "Enter your message" input
/// at the bottom-left of the game, so reading that corner once gives both the position and the line height.
/// </summary>
public static class ChatLocator
{
    static readonly Regex Input = new(@"enter\s+your\s+messag|your\s+message", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex GermanInput = new(@"\bdiesem\s+tab\s+nicht\s+verf[üu]gbar\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // what a chat line looks like on its own: "[Name] text" from a player, or one of the game's own messages
    static readonly Regex ChatLine = new(@"^\[[^\]]{2,20}\]\s|joined event|acquired|Kina|defeated|Obtained|failed|has logged in", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The chat window's width at the least: about 40 characters, where the game wraps a chat line, in screen heights so
    /// it holds on any screen. Sizing the area only from the lines on screen at the moment it was found cut every longer
    /// line after that ("Sapphire Gemstone acq", a green armor's name, 2026-10-21 16:56) when those happened to be short.
    /// </summary>
    public static int MinChatWidth(Rectangle game) => (int)(game.Height * 0.40);

    /// <summary>The bottom-left quarter that holds the chat and its input box.</summary>
    public static Rectangle Corner(Rectangle game) => new(game.Left, game.Top + game.Height / 2, game.Width / 2, game.Height / 2);

    /// <param name="area">Where to look: the bottom-left quarter (null), or the area around the chat's anchor once it has
    /// held still (Anchors.ChatCrop, layout.anchor.chat), a quarter of the pixels on a 5120x2160 window.</param>
    public static Task<(Rectangle? region, string note)> DetectAsync(Rectangle game, Rectangle? area = null)
        => DetectAsync(game, area, (r, scale, boost) => ScreenReader.ReadBoxesAsync(r, scale, boost), async (r, scale, _) =>
        {
            using var raw = ScreenReader.Capture(r);
            return await ScreenReader.ReadGoldChatAsync(raw, r.Location, scale);
        });

    /// <summary>Reads the text boxes of a part of the window: the screen live, or a saved picture of the window (the bench).</summary>
    public delegate Task<List<OcrLineBox>> BoxReader(Rectangle area, int scale, bool boost);

    /// <summary>The same detection with the reads taken from <paramref name="read"/>, so a recording can be located offline (BenchReplay).</summary>
    public static async Task<(Rectangle? region, string note)> DetectAsync(Rectangle game, Rectangle? area, BoxReader read, BoxReader? readGold = null)
    {
        var corner = area ?? Corner(game);
        var lines = await read(corner, 1, false);
        var input = lines.FirstOrDefault(l => Input.IsMatch(l.Text) || GermanInput.IsMatch(l.Text));
        if (input == null && lines.Any(l => GermanChat.Signature().IsMatch(l.Text)))
        {
            // In the German System tab the disabled input is drawn in small, dark text below the gold chat lines.
            var inputArea = Rectangle.Intersect(corner, new Rectangle(game.Left, game.Bottom - game.Height / 6, MinChatWidth(game) + 64, game.Height / 6));
            if (!inputArea.IsEmpty)
            {
                var inputLines = await read(inputArea, 2, false);
                input = inputLines.FirstOrDefault(l => GermanInput.IsMatch(l.Text));
                if (input != null) lines.AddRange(inputLines.Where(l => l.Box.Top >= input.Box.Top - 6));
            }
        }
        if (input == null) return await FromLines(game, lines, corner, read, readGold);

        // the input row starts with the channel tab ("Common"); the chat's left edge is there, not where the placeholder text starts
        int rowMid = input.Box.Top + input.Box.Height / 2;
        var row = lines.Where(l => l.Box.Top <= rowMid && l.Box.Bottom >= rowMid && l.Box.Left <= input.Box.Left).ToList();
        int rowLeft = row.Count > 0 ? row.Min(l => l.Box.Left) : input.Box.Left;
        if (GermanInput.IsMatch(input.Text))
        {
            // The channel tab can be too dark to read. Use the left edge of the nearby system messages as well.
            int leftLimit = rowLeft - game.Height / 8;
            rowLeft = lines.Where(l => l.Box.Left >= leftLimit && l.Box.Left < rowLeft && l.Box.Bottom <= input.Box.Top
                    && input.Box.Top - l.Box.Bottom < game.Height * 0.4 && GermanChat.Signature().IsMatch(l.Text))
                .Select(l => l.Box.Left).DefaultIfEmpty(rowLeft).Min();
        }

        var above = lines
            .Where(l => l != input && l.Box.Bottom <= input.Box.Top + 4
                        && l.Box.Left >= rowLeft - 40 && l.Box.Left <= rowLeft + Math.Max(300, input.Box.Width)
                        && input.Box.Top - l.Box.Bottom < game.Height * 0.4)
            .OrderByDescending(l => l.Box.Top).ToList();

        int lineH = above.Count > 0 ? (int)Math.Round(above.Take(8).Average(l => l.Box.Height) * 1.45) : (int)Math.Round(input.Box.Height * 1.2);
        lineH = Math.Max(lineH, 14);
        int left = Math.Max(game.Left, Math.Min(rowLeft, above.Count > 0 ? above.Min(l => l.Box.Left) : rowLeft) - 12);
        int right = Math.Min(game.Left + (int)(game.Width * 0.55), Math.Max(Math.Max(above.Count > 0 ? above.Max(l => l.Box.Right) : 0, input.Box.Right) + 40, left + MinChatWidth(game)));
        int bottom = input.Box.Top - 4;
        int top = Math.Max(game.Top, bottom - lineH * 12);            // room for twelve lines: the chat grows upward
        var region = Rectangle.FromLTRB(left, top, right, bottom);
        return (region, $"chat found above the input box: {above.Count} line(s) visible, ~{lineH}px per line");
    }

    /// <summary>
    /// The frameless chat: its lines float over the world at the bottom-left with no frame and no input box, and fade out
    /// when idle, so there is no input row to anchor on. The lines are left-aligned, so two or more chat-shaped lines that
    /// share a left edge give the position; the box is sized the way the input-row path sizes it.
    /// </summary>
    static async Task<(Rectangle? region, string note)> FromLines(Rectangle game, List<OcrLineBox> lines, Rectangle area, BoxReader read, BoxReader? readGold)
    {
        var chat = ChatLines(lines);
        bool boosted = false;
        if (chat.Count < 2)
        {
            // floating text over the world is faint: read the corner again with the contrast boost the live reader uses
            lines = await read(area, 2, true);
            chat = ChatLines(lines);
            boosted = true;
        }
        // In frameless chat, bright scenery can obscure the words in both reads. Check the gold system text alone.
        if (readGold != null && (chat.Count < 2 || !chat.Any(l => Reread.VerbWhole(l.Text)) || chat.Any(l => GermanChat.Signature().IsMatch(l.Text))))
        {
            var goldArea = Rectangle.Intersect(area, new Rectangle(game.Left, area.Top, MinChatWidth(game) + 64, area.Height));
            if (!goldArea.IsEmpty)
            {
                var gold = await readGold(goldArea, 3, false);
                var system = ChatLines(gold.Where(l => GermanChat.HasLootVerb(ChatParser.StripAccents(l.Text))).ToList());
                if (system.Count >= 2) chat = system;
            }
        }
        if (chat.Count < 2) return (null, $"couldn't see the chat input box or any chat lines in the bottom-left corner ({lines.Count} lines read)");

        int lineH = Math.Max(14, (int)Math.Round(chat.Average(l => l.Box.Height) * 1.45));
        int left = Math.Max(game.Left, chat.Min(l => l.Box.Left) - 12);
        int right = Math.Min(game.Left + (int)(game.Width * 0.55), Math.Max(chat.Max(l => l.Box.Right) + 40, left + MinChatWidth(game)));
        int bottom = Math.Min(game.Bottom, chat.Max(l => l.Box.Bottom) + lineH);   // room for the next line, which arrives below
        int top = Math.Max(game.Top, bottom - lineH * 12);
        var region = Rectangle.FromLTRB(left, top, right, bottom);
        return (region, $"chat found from its lines; the input box isn't shown ({chat.Count} lines{(boosted ? ", boosted read" : "")})");
    }

    /// <summary>Two or more chat-shaped lines sharing a left edge: what a read of a chat area shows (used to check a layout hint).</summary>
    public static bool LooksLikeChat(List<OcrLineBox> lines) => ChatLines(lines).Count >= 2;

    /// <summary>Chat-shaped lines that share the most common left edge (within 40 px): the chat is left-aligned, stray UI text isn't.</summary>
    static List<OcrLineBox> ChatLines(List<OcrLineBox> lines)
    {
        var shaped = lines.Where(l => ChatLine.IsMatch(l.Text.Trim()) || GermanChat.Signature().IsMatch(l.Text.Trim())).ToList();
        if (shaped.Count < 2) return shaped;
        var anchor = shaped
            .OrderByDescending(a => shaped.Count(b => Math.Abs(b.Box.Left - a.Box.Left) <= 40))
            .ThenBy(a => a.Box.Left)
            .First();
        return shaped.Where(l => Math.Abs(l.Box.Left - anchor.Box.Left) <= 40).ToList();
    }
}

/// <summary>Reads the zone name shown above the minimap at the top-right, so sessions know where they happened.</summary>
public static class ZoneLocator
{
    // what a zone label looks like: a few capitalized words, no digits, no brackets. "!" and "?" are allowed for the
    // Shugo Festival games ("Up! Up! Up!", "Not This Tile?")
    static readonly Regex Shape = new(@"^[A-Z][A-Za-z'’\-!?]+(?:\s+(?:of|the|and|[A-Z][A-Za-z'’\-!?]+)){1,5}$", RegexOptions.Compiled);
    static readonly string[] Blocklist = { "Ask", "Gemini", "Copilot", "Google", "Search", "Chrome", "Edge", "Firefox", "Discord", "Steam", "Spotify", "Twitch", "YouTube", "Enter", "Type", "Message", "Reply", "File", "Edit", "Help", "Home", "Back", "Next", "Download", "Share", "Save", "Cancel", "Window", "Minimize", "Bookmarks", "History", "Extensions", "Profile", "Account", "Notifications", "Update", "New", "Sign", "Open", "Close", "Change", "Show", "Must", "Waiting", "Evasion", "Sprint", "Jump", "Mount", "Rest", "Auto", "Hide", "Ground", "Fly", "Level", "Quest", "View", "Menu", "Map", "Options", "Settings", "Inventory", "Chat", "Party", "Legion", "Friends", "Mail", "Shop" };
    // words that appear in place names; a candidate needs one of these or a known-name match, so UI labels never pass
    static readonly string[] PlaceWords = { "Valley", "Highland", "Highlands", "Canyon", "Hill", "Hills", "Sanctum", "Ruins", "Garden", "Forest", "Plains", "Plain", "Cave", "Caves", "Cavern", "Fortress", "Village", "Lake", "Coast", "Shore", "Pass", "Road", "Gate", "Temple", "Swamp", "Marsh", "Desert", "Island", "Isle", "Abyss", "Outpost", "Camp", "Field", "Fields", "Ridge", "Peak", "Mountain", "Mountains", "Basin", "Plateau", "Woods", "Grove", "Gorge", "Hollow", "Ravine", "Cliff", "Cliffs", "Falls", "Spring", "Springs", "River", "Bridge", "Tower", "Citadel", "Stronghold", "Fort", "Shrine", "Sanctuary", "Crypt", "Tomb", "Mine", "Mines", "Quarry", "Den", "Nest", "Lair", "Harbor", "Port", "Bay", "Oasis", "Steppe", "Wasteland", "Tundra", "Crater", "Dunes", "Lowlands", "Vale", "Meadow", "Prairie", "Orchard", "Farm", "Mill", "Crossroads", "Square", "District", "Town", "City", "Palace", "Castle", "Keep", "Hall", "Prison", "Arena", "Academy", "Library", "Observatory", "Laboratory", "Workshop", "Foundry", "Forge", "Market", "Cemetery", "Graveyard", "Catacombs", "Altar", "Portal", "Rift", "Gateway", "Frontier", "Border", "Coastline", "Beach", "Glade", "Thicket", "Jungle", "Volcano", "Furnace", "Wall", "Walls", "Rampart", "Battlefield", "Front", "Encampment", "Garrison", "Barracks", "Landing", "Ascent", "Descent", "Depths", "Heights", "Summit", "Hideout", "Refuge", "Haven", "Hamlet", "Settlement", "Colony", "Waystation", "Station" };

    /// <summary>
    /// Zone and area names as the game prints them on the minimap: data/zones.txt, built into the exe (about 330 names,
    /// both factions and the Abyss). The whitelist for zones; a name not here counts as Unknown zone. The site reads the same file.
    /// </summary>
    public static readonly string[] Known = LoadZones().Concat(LoadInstances().Keys).Concat(LoadAbyss().Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// A zone of the Abyss: "Abyss", the one zone all of them count under (<see cref="Abyss"/>), an area of Reshanta
    /// (data/abyss.txt: "Sulfur Tree Island", "Devastated Remnants", the minimap's names, which never say "Reshanta"), and any
    /// name with "Reshanta" in it. The only open-world zones
    /// where Abyss Points are an income of their own, shown like Kinah, and where a kill's Kina is bound and still the kill's.
    /// Elsewhere the points come from quests and events, which aren't farming. Until 0.10.69 only names with "Reshanta" in
    /// them were the Abyss, so Steven's Abyss Points and bound Kina in Sulfur Tree Island counted nowhere (2026-11-13).
    /// A name used outside the Abyss too ("Contaminated Marsh", also in Verteron) is the Abyss when the last area
    /// <see cref="SawZone"/> was told that isn't shared was.
    /// </summary>
    public static bool IsAbyss(string? zone)
    {
        if (zone == null) return false;
        if (string.Equals(zone.Trim(), Abyss, StringComparison.OrdinalIgnoreCase)) return true;
        if (AbyssAreas.TryGetValue(zone.Trim(), out var a)) return !a.Shared || _lastSureAbyss;
        // (until 0.10.69 "Destroyed Abyss Gate" was too; it is a field of Verteron, MetaBot's map says, not of the Abyss)
        return zone.Contains("Reshanta", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The one zone every Abyss area counts under (TrackerSession.ApplyZone): runs, tallies, rates and uploads.</summary>
    public const string Abyss = "Abyss";

    /// <summary>The part of Reshanta an Abyss area lies in ("Chaotic Lower Reshanta"), or null for a zone that isn't the Abyss.</summary>
    public static string? AbyssRegion(string? zone) =>
        zone == null || !IsAbyss(zone) ? null
        : AbyssAreas.TryGetValue(zone.Trim(), out var a) ? a.Region
        : zone.Contains("Reshanta", StringComparison.OrdinalIgnoreCase) ? zone.Trim() : null;

    /// <summary>A zone the player is in now (the session's zone changing): what a shared Abyss name means follows the last unshared one.</summary>
    public static void SawZone(string? zone)
    {
        if (zone == null || zone == "Unknown zone") return;
        if (AbyssAreas.TryGetValue(zone.Trim(), out var a) && a.Shared) return;
        if (Instances.ContainsKey(zone.Trim())) return;   // an instance is reached from either side
        _lastSureAbyss = IsAbyss(zone);
    }
    static volatile bool _lastSureAbyss;

    /// <summary>The Abyss's areas and their region, from data/abyss.txt ("Area|Region[|shared]").</summary>
    public static readonly Dictionary<string, (string Region, bool Shared)> AbyssAreas = LoadAbyss();

    static Dictionary<string, (string Region, bool Shared)> LoadAbyss()
    {
        var d = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = KinahLedger.Data.DataFiles.Open("abyss.txt");
            if (stream == null) return d;
            using var r = new StreamReader(stream);
            while (r.ReadLine() is { } line)
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                var parts = t.Split('|');
                if (parts.Length >= 2 && parts[0].Trim().Length > 0)
                    d[parts[0].Trim()] = (parts[1].Trim(), parts.Length >= 3 && string.Equals(parts[2].Trim(), "shared", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (Exception) { /* without the list only names with "Reshanta" in them are the Abyss, as before 0.10.69 */ }
        return d;
    }

    /// <summary>Instanced areas (dungeons, trials, arenas, event areas) and the kind a run in one is filed under: data/instances.txt.</summary>
    public static readonly Dictionary<string, string> Instances = LoadInstances();

    /// <summary>
    /// The expedition an area belongs to (instances.txt "Area|Kind|Expedition"): one expedition has several areas, each
    /// with its own minimap title, and a run through them is one run under the expedition's name (Steven, 2026-10-22).
    /// </summary>
    public static readonly Dictionary<string, string> Parents = LoadParents();
    /// <summary>The name a run in this area is filed under: its expedition's, or its own.</summary>
    public static string RunName(string zone) => Parents.TryGetValue(zone, out var p) ? p : zone;

    /// <summary>
    /// An event's family ("Hidden Lugi" → "Shugo Festival"), the family itself for a family's own name ("Shugo Festival"),
    /// or "" for an event in no family and for anything that isn't an event.
    /// </summary>
    public static string FamilyOf(string? name)
    {
        if (name == null || KindOf(name) != "Event") return "";
        if (Parents.TryGetValue(name, out var p)) return p;
        return Parents.Values.Any(v => string.Equals(v, name, StringComparison.OrdinalIgnoreCase)) ? name : "";
    }

    /// <summary>Every event name on the list, families included.</summary>
    public static readonly string[] EventNames = Instances.Where(kv => kv.Value == "Event").Select(kv => kv.Key).ToArray();

    /// <summary>The event on the list a piece of text names (a header, an NPC's line): exactly, or within a letter per seven of a name.</summary>
    public static string? MatchEvent(string read)
    {
        var low = Regex.Replace(read.Trim().ToLowerInvariant(), @"\s+", " ");
        string? best = null; int bestD = int.MaxValue;
        foreach (var k in EventNames)
        {
            var kl = k.ToLowerInvariant();
            if (kl == low) return k;
            int d = Edit(kl, low);
            if (d <= Math.Max(1, k.Length / 7) && d < bestD) { best = k; bestD = d; }
        }
        return best;
    }

    /// <summary>The first event on the list named anywhere inside <paramref name="text"/> ("Welcome to the Jump Jump tournament"), the longest name first.</summary>
    public static string? EventIn(string text)
    {
        var low = Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9'!? ]+", " ");
        low = Regex.Replace(low, @"\s+", " ");
        return EventNames.OrderByDescending(n => n.Length).FirstOrDefault(n => Regex.IsMatch(low, $@"(?:^|\s){Regex.Escape(n.ToLowerInvariant())}(?:\s|$|[!?])"));
    }

    static Dictionary<string, string> LoadParents()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = typeof(ZoneLocator).Assembly.GetManifestResourceStream("instances.txt");
            if (stream == null) return d;
            using var r = new StreamReader(stream);
            while (r.ReadLine() is { } line)
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                var parts = t.Split('|');
                if (parts.Length >= 3 && parts[2].Trim().Length > 0) d[parts[0].Trim()] = parts[2].Trim();
            }
        }
        catch (Exception) { /* without parents every area is its own run, as before */ }
        return d;
    }

    /// <summary>The kind of an area the tracker knows but leaves alone: nothing in it is counted (Nightmare, whose rewards never change).</summary>
    public const string Ignored = "Ignored";

    /// <summary>"Expedition", "Event", "Arena", "Legion" or "Ignored" for an instanced area; null for an open-world zone or none.</summary>
    /// <summary>
    /// A base ("Dawn Legion Base", "Andsha Forward Base"): the only farming there is the zone's Odyle (Steven, 2026-10-22),
    /// so other pickups in a base are shop buys, mail, rewards or crafts, never drops.
    /// </summary>
    public static bool IsBase(string? zone) => zone != null && zone.TrimEnd().EndsWith(" Base", StringComparison.OrdinalIgnoreCase);

    public static string? KindOf(string? zone) => zone != null && Instances.TryGetValue(zone, out var k) ? k : null;

    /// <summary>
    /// Instanced areas whose loot prints in the chat kill by kill and that show no reward picture (instances.txt "Name|Kind||chat":
    /// the Abyss Corridor, where every kill pays Rank Points, Kina and Abyss Points in three lines). A run there is counted
    /// from the chat, like an arena; in every other event or expedition the chat's lines are set aside for the reward picture.
    /// </summary>
    public static readonly HashSet<string> ChatLoot = LoadChatLoot();

    static HashSet<string> LoadChatLoot()
    {
        var d = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = KinahLedger.Data.DataFiles.Open("instances.txt");
            if (stream == null) return d;
            using var r = new StreamReader(stream);
            while (r.ReadLine() is { } line)
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                var parts = t.Split('|');
                if (parts.Length >= 4 && string.Equals(parts[3].Trim(), "chat", StringComparison.OrdinalIgnoreCase)) d.Add(parts[0].Trim());
            }
        }
        catch (Exception) { /* without the flag such a run is picture-only, as before */ }
        return d;
    }

    static Dictionary<string, string> LoadInstances()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = KinahLedger.Data.DataFiles.Open("instances.txt");
            if (stream == null) return d;
            using var r = new StreamReader(stream);
            while (r.ReadLine() is { } line)
            {
                var t = line.Trim();
                if (t.Length == 0 || t.StartsWith('#')) continue;
                var parts = t.Split('|');
                if (parts.Length < 2 || parts[0].Trim().Length == 0) continue;
                d[parts[0].Trim()] = parts[1].Trim();
            }
        }
        catch (Exception) { /* without the list, instances read as unlisted titles and count under Unknown zone */ }
        return d;
    }

    /// <summary>
    /// The minimap title read last, when it was name-shaped but on no list (an expedition's inner area, an event area the
    /// list doesn't have yet); null when the last read found a zone or no title at all.
    /// </summary>
    public static string? LastUnlisted { get; private set; }

    static string[] LoadZones()
    {
        try
        {
            using var stream = KinahLedger.Data.DataFiles.Open("zones.txt");
            if (stream != null)
            {
                using var r = new StreamReader(stream);
                var names = new List<string>();
                while (r.ReadLine() is { } line) { var t = line.Trim(); if (t.Length > 0 && !t.StartsWith('#')) names.Add(t); }
                if (names.Count > 0) return names.ToArray();
            }
        }
        catch (Exception) { /* fall back to the few names below */ }
        return new[] { "Western Altamia Highland", "Eastern Altamia Highland", "Southern Altamia Highland", "Altamia Canyon", "Contaminated Sanctum", "Rock Tomb Hill", "Garden of the Illusion God", "Altamia Highland Ruins", "Western Cantas Valley", "Eastern Cantas Valley", "Cantas Valley", "Dawn Legion Base" };
    }

    /// <summary>The top-right corner that holds the minimap and its title.</summary>
    public static Rectangle Strip(Rectangle game) => new(game.Right - (int)(game.Width * 0.24), game.Top, (int)(game.Width * 0.24), (int)(game.Height * 0.14));

    /// <summary>A name from the known list, or one carrying a place word: trusted on a single read. Anything else needs to be read twice in a row.</summary>
    public static bool IsVerified(string zone) =>
        Known.Any(k => string.Equals(k, zone, StringComparison.OrdinalIgnoreCase))
        || zone.Split(' ').Any(w => PlaceWords.Contains(w.Trim('\'', '’'), StringComparer.OrdinalIgnoreCase));

    public static async Task<(string? zone, string note)> DetectAsync(Rectangle game)
    {
        var strip = Strip(game);
        var lines = await ScreenReader.ReadBoxesAsync(strip, 2);
        var candidates = lines
            .Select(l => (l, title: Title(l.Text)))
            .Select(x => (x.l, text: x.title.Text, cut: x.title.Cut))
            // an instance or event on the list is never a UI label, even when it starts like one ("Jump Jump")
            .Where(x => Candidate(x.text))
            .OrderBy(x => x.l.Box.Top).ToList();
        LastUnlisted = null;
        if (candidates.Count == 0) return (null, $"no zone-shaped text in the top-right corner ({lines.Count} lines read{(lines.Count > 0 ? ": " + string.Join(" | ", lines.Take(3).Select(l => Clean(l.Text))) : "")})");
        // the known list is the whitelist: a name on it wins even misread. Anything else is some other label, or a zone the
        // list doesn't have yet; either way the count stays under "Unknown zone" rather than under a misread name.
        foreach (var c in candidates)
        {
            // the closest name, not the first one close enough: "Southern Tolbas Forest" is two letters from "Northern
            // Tolbas Forest", and the first on the list won (2026-10-22 15:10)
            var hit = Match(c.text) ?? (c.cut ? MatchCut(c.text) : null);
            if (hit != null) return (hit, c.cut ? "zone matched a known name from its cut-off title" : "zone matched a known name");
        }
        // the top line of the corner is the minimap's title: name-shaped and on no list, it is a place the list lacks
        if (candidates[0].l.Box.Top - strip.Top < strip.Height * 0.5) LastUnlisted = candidates[0].text;
        return (null, $"top-right text isn't a zone on the list: {string.Join(" | ", candidates.Take(3).Select(c => c.text))}");
    }

    /// <summary>Whether a line read in the corner looks like a place name and not a UI label. An instance or event on the list always does, even one that starts like a label ("Jump Jump").</summary>
    public static bool Candidate(string text) =>
        text.Length >= 6 && text.Length <= 40 && Shape.IsMatch(text) && (Instances.ContainsKey(text) || !Blocklist.Any(b => text.StartsWith(b + " ") || text == b));

    /// <summary>The zone on the list a minimap title names: exactly, else the closest within a letter per seven, else none.</summary>
    public static string? Match(string read)
    {
        var low = read.ToLowerInvariant();
        string? best = null; int bestD = int.MaxValue;
        foreach (var k in Known)
        {
            var kl = k.ToLowerInvariant();
            if (kl == low) return k;
            int d = Edit(kl, low);
            if (d <= Math.Max(1, k.Length / 7) && d < bestD) { best = k; bestD = d; }
        }
        return best;
    }

    static string Clean(string s) => Regex.Replace(s.Trim(), @"\s+", " ").TrimEnd('.', ',', ':');

    /// <summary>
    /// A line of the corner as a minimap title. A timer the game shows beside the title in some places is read into the same
    /// line ("@01 :22 La Miren Fortress Southern...") and is dropped: no place name has a digit. A title too long for the
    /// minimap is cut off with "..." (Cut), so it can only be matched by how a name on the list begins (Steven, 2026-12-05:
    /// in La Miren Fortress Southern Remnants no zone was read, so the Abyss went uncounted as the Abyss and Buddy stayed on Kinah).
    /// </summary>
    public static (string Text, bool Cut) Title(string raw)
    {
        var t = Regex.Replace(raw.Trim(), @"\s+", " ");
        bool cut = t.EndsWith("...") || t.EndsWith('…');
        t = Regex.Replace(t, @"^(?:\S*\d\S*\s+|[^\p{L}\s]+\s+)+", "");
        return (Clean(t.TrimEnd('…', '.')), cut);
    }

    /// <summary>
    /// The name on the list a cut-off title begins (a letter per seven allowed): the one name, or, when several begin alike
    /// and every one is an area of the Abyss (all one zone), the first; else none. Eight letters at least.
    /// </summary>
    public static string? MatchCut(string read)
    {
        if (read.Count(char.IsLetter) < 8) return null;
        var low = read.ToLowerInvariant();
        int max = Math.Max(1, read.Length / 7);
        var near = Known.Where(k => k.Length > read.Length).Select(k => (k, d: Edit(k[..read.Length].ToLowerInvariant(), low))).Where(x => x.d <= max).ToList();
        if (near.Count == 0) return null;
        // the closest beginning only: "Northern Tolbas" is two letters from "Southern Tolbas"
        var hits = near.Where(x => x.d == near.Min(y => y.d)).Select(x => x.k).ToList();
        if (hits.Count == 1) return hits[0];
        return hits.Count > 1 && hits.All(IsAbyss) ? hits[0] : null;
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
}
