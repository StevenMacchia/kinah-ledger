using KinahLedger.Data;
using KinahLedger.Ocr;
using KinahLedger.Session;
using KinahLedger.Ui;
using KinahLedger.Upload;

namespace KinahLedger;

internal static class Program
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AllocConsole();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);

    [STAThread]
    static int Main(string[] args)
    {
        // an offline test mode works in a folder of its own (TestTemp), kept and named only when the run fails
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "";
        if (!TestTemp.IsTestMode(mode)) return Run(args);
        TestTemp.Begin(mode);
        int rc = 2;
        try { rc = Run(args); return rc; }
        finally { TestTemp.End(rc == 0); }
    }

    static int Run(string[] args)
    {
        // the installer's own runs (install, update, uninstall) end inside; a normal start returns at once
        Platform.Installer.RunHooks();
        var settings = Settings.Load();
        Ocr.ScreenReader.UseWindowCapture = settings.Ocr.WindowCapture;
        // a kinahledger:// link from the site opens (or brings up) the window
        if (args.Length > 0 && Platform.Installer.IsLink(args[0])) args = Array.Empty<string>();
        // the app's language (Ui/Lang.cs): the player's pick for the window; English for a command (tests and renders), unless
        // KL_LANG names one (a render in Korean)
        bool window = args.Length == 0 || args[0] is Platform.AutoStart.BackgroundArg or Ui.MainWindow.AfterUpdateArg;
        Ui.L.Init(window ? null : Environment.GetEnvironmentVariable("KL_LANG") ?? "en");
        if (!window) Ui.LangCheck.FromEnvironment();   // KL_LANG_AUDIT=file: the English left in a render (Ui/LangCheck.cs)
        if (args.Length == 0 || args[0] is Platform.AutoStart.BackgroundArg or Ui.MainWindow.AfterUpdateArg)
        {
            // double-clicked, started with Windows (in the tray), or restarted by an update: open the window.
            // The site's reading settings as last fetched (Update/RemoteConfig.cs) apply first; settings.json's own values win.
            Update.RemoteConfig.Current = Update.RemoteConfig.LoadKept();
            try { var sp = Path.Combine(AppContext.BaseDirectory, "settings.json"); Update.RemoteConfig.Current.ApplyTo(settings, File.Exists(sp) ? File.ReadAllText(sp) : null); }
            catch (Exception ex) { CrashLog.Write("remote config", ex); }
            return WpfApp.Run(settings, background: args.Contains(Platform.AutoStart.BackgroundArg), afterUpdate: args.Contains(Ui.MainWindow.AfterUpdateArg));
        }
        // command line: write to the terminal that started us; if there's none and no pipe either, open one
        if (!AttachConsole(-1) && GetStdHandle(-11) == IntPtr.Zero) AllocConsole();
        var cmd = args[0].ToLowerInvariant();
        var (opts, pos) = ParseArgs(args.Skip(1));
        if (opts.TryGetValue("process", out var hints))
            settings.ProcessHints = hints.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // test and measuring commands log to a temp folder, never into the player's own reads.log
        // (options-test, ui-shot and accuracy-test too: their demo windows wrote "Goal reached", "Marked … as wrong" and undo-bar
        // notes into Steven's reads.log, 160 lines on 2026-11-11, and their counts beside it)
        if (cmd is "data-update" or "data-check" or "capture-test" or "calib-shot" or "bench" or "replay-bank" or "log-mine" or "market-test"
                or "options-test" or "ui-shot" or "accuracy-test" or "packet-test" or "parser-test" or "parser-latency" or "meter-load" or "copy-load" or "event-age" or "parser-replay" or "parser-bench" or "packet-replay" or "packet-live" or "packet-record" or "repair-categories")
        {
            CrashLog.DirOverride = TestTemp.Path("KinahLedger-test-logs");
            KinahLedger.Ui.AppFonts.DirOverride = TestTemp.Path("KinahLedger-test-fonts");   // the Inter copy too (Ui/AppFonts.cs)
        }
        // ...and count with the data files this build carries, never the player's kept copies from the site (2026-11-06: a
        // change to instances.txt was invisible to parse-test and the replays while a kept copy of the old file was up to date)
        // ...and the demo windows count with the item list built into this exe, never the copy the site keeps on the player's PC
        // (2026-11-13: that copy names a category "Conversion Resource" where the built-in list says "Substance Morph Material", so the
        // sample had four plain drops on Steven's PC and three on CI, and two Full view checks failed there only)
        if (cmd is "meter-load") KinahLedger.Ui.Native.NoHotkeys = true;
        if (cmd is "options-test" or "ui-shot")
        {
            KinahLedger.Data.DictionaryCache.DirOverride = TestTemp.Path("KinahLedger-test-items");
            KinahLedger.Ui.Native.NoHotkeys = true;   // ...and their windows take no shortcut from the player's PC
            KinahLedger.Ui.ScreenArea.EnableFromEnvironment();   // ...and may be given a screen to fit (KL_TEST_WORKAREA, Ui/ScreenArea.cs)
            // ...and the meter's Odyle Energy is never the player's own: none, or KL_ODYLE's figure for a render (Ui/EnergyMark.cs)
            KinahLedger.Ui.EnergyMark.Fixed = int.TryParse(Environment.GetEnvironmentVariable("KL_ODYLE"), out var odyle) && odyle >= 0 ? odyle : -1;
        }
        if (cmd is "parse-test" or "replay" or "replay-bank" or "bench" or "log-mine")
            KinahLedger.Data.DataFiles.DirOverride ??= TestTemp.Path("KinahLedger-test-data");
        try
        {
            switch (cmd)
            {
                case "pick": return Pick();
                case "locate": return Locate(settings);
                case "data-check":
                {
                    // each built-in data file's hash beside data/manifest.json's (path as the first argument): equal means a
                    // tracker with this build downloads nothing until the data changes
                    var man = KinahLedger.Data.DataFiles.Parse(File.ReadAllText(pos.FirstOrDefault() ?? "data/manifest.json"));
                    int bad = 0;
                    foreach (var n in KinahLedger.Data.DataFiles.Names)
                    {
                        var b = KinahLedger.Data.DataFiles.BuiltInHash(n); var m = man.Files.GetValueOrDefault(n);
                        Console.WriteLine($"{n,-22} {(b == m ? "same" : "DIFFERENT")}  built-in {b?[..12]}  manifest {m?[..12]}");
                        if (b != m) bad++;
                    }
                    return bad == 0 ? 0 : 1;
                }
                case "data-update":
                {
                    // one data update against another address and folder (a local test server): what came, and what is read after
                    if (opts.TryGetValue("from", out var from)) KinahLedger.Data.DataFiles.FileUrl = from.TrimEnd('/') + "/";
                    if (opts.TryGetValue("dir", out var ddir)) KinahLedger.Data.DataFiles.DirOverride = ddir;
                    using var dhttp = new HttpClient();
                    var got = Task.Run(() => KinahLedger.Data.DataFiles.UpdateAsync(dhttp)).GetAwaiter().GetResult();
                    Console.WriteLine("updated: " + (got.Count == 0 ? "nothing" : string.Join(", ", got)));
                    using var zs = KinahLedger.Data.DataFiles.Open("zones.txt");
                    using var zr = new StreamReader(zs!);
                    var zl = zr.ReadToEnd().Split((char)10).Select(x => x.Trim()).Where(x => x.Length > 0 && !x.StartsWith('#')).ToList();
                    Console.WriteLine($"zones.txt now read: {zl.Count} names, last: {zl.LastOrDefault()}");
                    return 0;
                }
                case "calib-shot": { var cdir = pos.FirstOrDefault() ?? "."; WpfApp.ShotCalibration(settings, cdir); Console.WriteLine($"wrote {Path.GetFullPath(cdir)}"); return 0; }
                case "capture-test":
                {
                    // the chat area two ways: a screen copy (what is on top) and the game window's own pixels
                    var cg = GameWindow.Find(settings.ProcessHints) ?? throw new InvalidOperationException("game window not found");
                    var cr = Task.Run(() => ChatLocator.DetectAsync(cg)).GetAwaiter().GetResult().region ?? new System.Drawing.Rectangle(cg.Left + 100, cg.Bottom - 700, 860, 600);
                    var cdir2 = pos.FirstOrDefault() ?? ".";
                    using (var sc = ScreenReader.Capture(cr)) sc.Save(Path.Combine(cdir2, "capture-screen.png"));
                    WindowCapture.Track(GameWindow.Handle);
                    System.Drawing.Bitmap? wc = null;
                    for (int i = 0; i < 40 && wc == null; i++) { Thread.Sleep(100); wc = WindowCapture.TryCapture(cr); }
                    if (wc == null) { Console.WriteLine("window capture: no frame"); return 1; }
                    var sw3 = System.Diagnostics.Stopwatch.StartNew(); int n3 = 0;
                    while (sw3.ElapsedMilliseconds < 2000) { using var x = WindowCapture.TryCapture(cr); n3++; }
                    wc.Save(Path.Combine(cdir2, "capture-window.png"));
                    Console.WriteLine($"window capture works: {cr.Width}x{cr.Height} crops at {n3 / 2.0:0} a second; images in {Path.GetFullPath(cdir2)}");
                    WindowCapture.Stop();
                    return 0;
                }
                case "bench": return opts.ContainsKey("enemies") ? Platform.BenchSizing.Enemies(opts) : opts.ContainsKey("sizing") ? Platform.BenchSizing.Run(settings, opts) : Platform.Bench.Run(settings, int.TryParse(pos.FirstOrDefault(), out var bn) ? bn : 15);
                case "in-view": return InView(settings);
                case "ocr-file": return OcrFile(pos, opts);
                case "badge-file": return BadgeFile(pos, opts);
                case "name-file": return NameFile(pos, opts);
                case "character-sort": return CharacterSortCmd(pos, opts);
                case "ui-shot": return UiShot(settings, opts, pos);
                case "ui-cycle": return WpfApp.Cycle(settings, opts.ContainsKey("auto") ? null : RegionFor(opts), int.TryParse(opts.GetValueOrDefault("ms"), out var ms) ? ms : 4000);
                case "ui-live": return WpfApp.Live(settings, opts.ContainsKey("auto") ? null : RegionFor(opts), int.TryParse(opts.GetValueOrDefault("ms"), out var lms) ? lms : 4000);
                case "parse-test": return ParseTest(settings);
                // the boss bests the profile gets with its switch on (Upload/BossBests.cs), on made-up fights; part of parse-test too
                case "boss-bests-test": return Upload.BossBestTests.Run() ? 0 : 1;
                case "accuracy-test": return Session.AccuracyTests.Run(settings);
                case "accuracy-sample": return Session.AccuracyTests.Sample(settings, pos, opts);
                case "replay-bank": return ReplayBankCmd(settings, pos, opts);
                case "replay-event-shots": return ReplayEventShots(settings, opts);
                case "recount-runs": return RecountRuns(settings, pos, opts);
                case "repair-categories": return RepairCategories(pos, opts);
                case "balance-test": return BalanceTest(settings, opts);
                case "options-test": return WpfApp.OptionsSelfTest(settings);
                // what the companion costs idling and reacting (Ui/WpfApp.Companion.cs); run it under tests\hidden-run.ps1
                case "companion-bench": return WpfApp.BenchCompanion(pos.Count > 0 && int.TryParse(pos[0], out var bs) ? bs : 60, opts.ContainsKey("on-screen"));
                // packet reading (Packets/): its parts on made-up bytes, and the reader over a saved capture
                case "packet-test": return KinahLedger.Packets.PacketTests.Run(settings);
                // the boss-fight Parser (Parser/): its rules on made-up fight events
                case "parser-test": return KinahLedger.Parser.ParserTests.Run(settings);
                // a recording through the decoder and the Parser at full speed: each record and its members' shares (Parser/ParserTests.cs)
                case "parser-bench": if (pos.Count == 0 || !opts.ContainsKey("truth")) { Console.WriteLine("parser-bench <capture.pcapng> --truth truth.json [--baseline baseline.json --run name] [--record]"); return 2; } return KinahLedger.Parser.ParserTests.ParserBench(pos[0], opts["truth"], opts.GetValueOrDefault("baseline"), opts.GetValueOrDefault("run"), opts.ContainsKey("record"));
                case "parser-replay": if (pos.Count == 0) { Console.WriteLine("parser-replay <capture.pcapng> [--mode boss|run|fight] [--port 13328] [--save records.jsonl] [--crit] [--always]"); return 2; } return KinahLedger.Parser.ParserTests.ParserReplay(pos[0], opts.GetValueOrDefault("mode") ?? "boss", int.TryParse(opts.GetValueOrDefault("port"), out var prp) ? prp : 13328, opts.GetValueOrDefault("save"), opts.ContainsKey("crit"), opts.ContainsKey("always"));
                // the party list's classes over a folder of game pictures (Ocr/PartyFrame.cs): totals by class, --rows for each picture's
                case "party-scan": if (pos.Count == 0) { Console.WriteLine("party-scan <folder of pictures> [--rows]"); return 2; } return KinahLedger.Parser.ParserTests.PartyScan(pos[0], opts.ContainsKey("rows") || opts.ContainsKey("names"), opts.ContainsKey("names"));
                // the Parser's capture-to-screen time over recordings replayed at their own speed (Ui/WpfApp.Parser.cs)
                case "parser-latency": if (pos.Count == 0) { Console.WriteLine("parser-latency <capture.pcapng>...|synthetic [--mode boss|run|fight] [--minutes N] [--port 13328] [--from HH:MM (local, the capture's day)] [--tab Timeline|Group|...]"); return 2; }
                    return Ui.WpfApp.ParserLatencyReplay(settings, pos, opts.GetValueOrDefault("mode") ?? "fight", double.TryParse(opts.GetValueOrDefault("minutes"), out var plm) ? plm : 0, int.TryParse(opts.GetValueOrDefault("port"), out var plp) ? plp : 13328,
                        TimeSpan.TryParse(opts.GetValueOrDefault("from"), out var plf) ? plf : null, opts.GetValueOrDefault("tab"));
                // the live meter's CPU per thread, a party pull fed at real time (Ui/WpfApp.MeterLoad.cs)
                case "meter-load": return Ui.WpfApp.MeterLoad(settings, opts);
                // a 4K frame's copy as the window capture makes it, per thread (Ui/WpfApp.MeterLoad.cs); event-age: the Parser's events' age on arrival
                case "copy-load": return Ui.WpfApp.CopyLoad(opts);
                case "event-age": if (pos.Count == 0) { Console.WriteLine("event-age <capture.pcapng> [--port 13328]"); return 2; } return Ui.WpfApp.EventAge(pos[0], int.TryParse(opts.GetValueOrDefault("port"), out var eap) ? eap : 13328);
                case "packet-live": return KinahLedger.Packets.PacketTests.Live(settings.ProcessHints, int.TryParse(opts.GetValueOrDefault("seconds"), out var psec) ? psec : 30);
                case "packet-replay": if (pos.Count == 0) { Console.WriteLine("packet-replay <capture.pcapng> [more.pcapng ...] [--port 13328]"); return 2; } return KinahLedger.Packets.PacketTests.Replay(pos[0], int.TryParse(opts.GetValueOrDefault("port"), out var pport) ? pport : 13328, settings, pos.Skip(1).ToList());
                case "packet-record": return KinahLedger.Packets.PacketRecord.Run(settings.ProcessHints, opts);
                case "packet-log": return KinahLedger.Packets.PacketLog.Command(pos.Count > 0 ? pos[0] : null, settings.ProcessHints, int.TryParse(opts.GetValueOrDefault("seconds"), out var lsec) ? lsec : 40);
                case "market-test": return MarketTest(settings, opts);
                case "market-shot": opts["demo"] = "true"; opts["market"] = "true"; return UiShot(settings, opts, pos);
                case "market-watch": return MarketWatch(settings, opts);
                case "ocr-test": return OcrTest(settings, opts);
                case "target-test": return TargetTest(opts);
                case "popup-test":
                {
                    // a screenshot of the whole game (--image): the loot list's region and the rows read from it
                    using var bmp = Task.Run(() => ScreenReader.LoadAsync(opts["image"])).GetAwaiter().GetResult();
                    var game = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
                    // --crop: the image is the list's region already
                    var reg = opts.ContainsKey("crop") ? game : LootPopup.Region(game);
                    using var crop = bmp.Clone(reg, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    if (opts.ContainsKey("save")) crop.Save("popup-crop.png");
                    int sc = int.TryParse(opts.GetValueOrDefault("scale"), out var scv) ? scv : 3; var sw = System.Diagnostics.Stopwatch.StartNew(); var lines = Task.Run(() => ScreenReader.ReadBoxesAsync(crop, reg.Location, sc, boost: true)).GetAwaiter().GetResult(); Console.WriteLine($"read in {sw.ElapsedMilliseconds} ms at scale {sc}");
                    Console.WriteLine($"region {reg}");
                    foreach (var l in lines.OrderBy(l => l.Box.Top)) Console.WriteLine($"  read: {l.Text}");
                    foreach (var r in LootPopup.Rows(lines.Select(l => (l.Box.Top, l.Text)))) Console.WriteLine($"  row: {(r.IsKinah ? "Kinah " + r.Amount : r.Name + " x" + r.Count)}");
                    PopupIconsReport(ItemDictionary.LoadOrEmpty(settings.ItemsFile), crop, reg.Location, lines);
                    return 0;
                }
                case "header-test":
                {
                    // the event header under the minimap, on whole-game pictures: header-test <picture>... (or --dir <folder>)
                    var files = pos.Concat(opts.TryGetValue("dir", out var hd) ? Directory.GetFiles(hd, opts.GetValueOrDefault("glob") ?? "*.jpg").OrderBy(p => p) : Enumerable.Empty<string>()).ToList();
                    foreach (var hf in files)
                    {
                        using var hb = Task.Run(() => ScreenReader.LoadAsync(hf)).GetAwaiter().GetResult();
                        var hg = new System.Drawing.Rectangle(0, 0, hb.Width, hb.Height);
                        var hr = EventHeader.Region(hg);
                        using var hcrop = hb.Clone(hr, hb.PixelFormat);
                        var (hname, hlines) = Task.Run(() => EventHeader.ReadAsync(hcrop, hr.Location)).GetAwaiter().GetResult();
                        Console.WriteLine($"{Path.GetFileName(hf)}  ->  {hname ?? "no event"}   [{string.Join(" | ", hlines.Take(8))}]");
                    }
                    return 0;
                }
                case "replay": return Replay(settings, pos, opts);
                case "enemy-kills": return EnemyKills(pos, opts);
                case "report-replay": return ReportReplay(settings, pos);
                case "bench-replay": return Session.BenchReplay.Run(settings, pos, opts);
                case "log-mine": return Session.LogMine.Run(settings, pos, opts);
                case "icon-index-add":
                {
                    // adds to the index without fetching every icon again: icon-index-add [index.bin] --url <icon url> ... (comma
                    // separated) and every line of data/icon-slots.txt whose key and picture the index lacks
                    var bin = pos.Count > 0 ? pos[0] : Path.Combine("..", "..", "data", "icon-index.bin");
                    var have = new List<IconIndex.Entry>();
                    using (var fs = File.OpenRead(bin)) using (var br = new BinaryReader(fs)) { int c = br.ReadInt32(); for (int i = 0; i < c; i++) have.Add(new IconIndex.Entry(br.ReadString(), br.ReadBytes(16 * 16 * 4))); }
                    var add = new List<IconIndex.Entry>();
                    var urls = (opts.GetValueOrDefault("url") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    if (urls.Count > 0)
                    {
                        var tmp = Path.Combine(Path.GetTempPath(), "kinah-icon-add.bin");
                        IconIndex.BuildAsync(urls, Path.Combine(Path.GetTempPath(), "kinah-icons"), tmp).GetAwaiter().GetResult();
                        using var fs = File.OpenRead(tmp); using var br = new BinaryReader(fs); int c = br.ReadInt32();
                        for (int i = 0; i < c; i++) { var e = new IconIndex.Entry(br.ReadString(), br.ReadBytes(16 * 16 * 4)); if (!have.Any(h => h.Key == e.Key)) add.Add(e); }
                    }
                    var slotsFile = Path.Combine(Path.GetDirectoryName(bin) ?? ".", "icon-slots.txt");
                    if (File.Exists(slotsFile))
                        foreach (var line in File.ReadAllLines(slotsFile).Where(l => l.Trim().Length > 0 && !l.StartsWith('#') && !l.StartsWith('\uFEFF')))
                        {
                            var parts = line.Split('|'); var xy = parts[2].Split(',').Select(int.Parse).ToArray();
                            var pic = Path.Combine(Path.GetDirectoryName(slotsFile) ?? ".", parts[1].Trim());
                            if (!File.Exists(pic)) { Console.Error.WriteLine($"no picture for {parts[0]}: {pic}"); continue; }
                            using var bmpPic = new System.Drawing.Bitmap(pic);
                            var e = IconIndex.FromSlot(parts[0].Trim(), bmpPic, new System.Drawing.Rectangle(xy[0], xy[1], xy[2], xy[2]));
                            if (!have.Any(h => h.Key == e.Key && h.Rgba.SequenceEqual(e.Rgba))) add.Add(e);
                        }
                    using (var fs = File.Create(bin)) using (var bw = new BinaryWriter(fs)) { bw.Write(have.Count + add.Count); foreach (var e in have.Concat(add)) { bw.Write(e.Key); bw.Write(e.Rgba); } }
                    Console.WriteLine($"added {add.Count} ({string.Join(", ", add.Select(e => e.Key))}); {have.Count + add.Count} in {Path.GetFullPath(bin)}");
                    return 0;
                }
                case "icon-index":
                {
                    // every distinct item icon, fingerprinted for the reward grid: icon-index [tw-items.json] [out.bin] [cache dir]
                    var src = pos.Count > 0 ? pos[0] : Path.Combine("..", "..", "data", "tw-items.json");
                    var outBin = pos.Count > 1 ? pos[1] : Path.Combine("..", "..", "data", "icon-index.bin");
                    var cache = pos.Count > 2 ? pos[2] : Path.Combine(Path.GetTempPath(), "kinah-icons");
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(src));
                    var arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? doc.RootElement : doc.RootElement.GetProperty("items");
                    var urls = arr.EnumerateArray().Select(e => e.TryGetProperty("icon", out var ic) ? ic.GetString() ?? "" : "").Where(u => u.Length > 0).ToList();
                    // the currencies and reward items the list lacks (data/extra-items.json), when it is there
                    var extra = opts.GetValueOrDefault("extra", Path.Combine(Path.GetDirectoryName(src) ?? ".", "extra-items.json"));
                    if (File.Exists(extra))
                    {
                        using var xdoc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(extra));
                        urls.AddRange(xdoc.RootElement.GetProperty("items").EnumerateArray().Select(e => e.TryGetProperty("icon", out var ic) ? ic.GetString() ?? "" : "").Where(u => u.Length > 0));
                    }
                    // reward slots as the game draws them, from saved pictures: data/icon-slots.txt, "key|picture|x,y,size" per line
                    var slotRefs = new List<IconIndex.Entry>();
                    var slotsFile = Path.Combine(Path.GetDirectoryName(src) ?? ".", "icon-slots.txt");
                    if (File.Exists(slotsFile))
                        foreach (var line in File.ReadAllLines(slotsFile).Where(l => l.Trim().Length > 0 && !l.StartsWith('#')))
                        {
                            var parts = line.Split('|'); var xy = parts[2].Split(',').Select(int.Parse).ToArray();
                            var pic = Path.Combine(Path.GetDirectoryName(slotsFile) ?? ".", parts[1].Trim());   // pictures kept beside the list, in data/icon-slots/
                            if (!File.Exists(pic)) { Console.Error.WriteLine($"no picture for {parts[0]}: {pic}"); continue; }
                            using var bmpPic = new System.Drawing.Bitmap(pic);
                            slotRefs.Add(IconIndex.FromSlot(parts[0].Trim(), bmpPic, new System.Drawing.Rectangle(xy[0], xy[1], xy[2], xy[2])));
                        }
                    int n = IconIndex.BuildAsync(urls, cache, outBin, slotRefs).GetAwaiter().GetResult();
                    Console.WriteLine($"wrote {n} icons to {Path.GetFullPath(outBin)}");
                    return 0;
                }
                case "plate-test":
                {
                    // plate-test <frame> [frame ...]: the enemies with a health bar in each saved game frame
                    foreach (var fp in pos)
                    {
                        using var pf = new System.Drawing.Bitmap(fp);
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        var bars = Nameplates.FindBars(pf); var found = sw.ElapsedMilliseconds;
                        var plates = Nameplates.ReadAsync(pf).GetAwaiter().GetResult();
                        Console.WriteLine($"{Path.GetFileName(fp)}: {bars.Count} bars ({found} ms), {plates.Count} enemies ({sw.ElapsedMilliseconds} ms): " + string.Join(" | ", plates.Select(x => $"{x.Enemy} @{x.Bar.X},{x.Bar.Y} [{x.Read}]")) + (bars.Count > plates.Count ? "   unnamed bars: " + string.Join(" ", bars.Where(b => !plates.Any(x => x.Bar == b)).Select(b => $"{b.X},{b.Y} {b.Width}x{b.Height}")) : ""));
                    }
                    return 0;
                }
                case "grid-run":
                {
                    // grid-run --image <file> --zone <expedition> [chat lines...]: the reward table into a fresh run, after the chat lines given
                    var gi = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
                    CrashLog.DirOverride = Path.Combine(Path.GetTempPath(), "kinah-grid-run"); Directory.CreateDirectory(CrashLog.DirOverride);
                    File.WriteAllText(Path.Combine(CrashLog.DirOverride, "reads.log"), ""); File.Delete(Path.Combine(CrashLog.DirOverride, "instances.jsonl"));
                    var gs = new TrackerSession(null, settings, gi, "Test"); var zone = opts.GetValueOrDefault("zone", "Urugugu Canyon"); var g0 = DateTime.UtcNow;
                    gs.Engine.SetZone(zone); gs.ZoneView.SetZone(zone); gs.Instances.Zone(zone, g0);
                    if (opts.TryGetValue("balance", out var bal)) { var bv = bal.Split(',').Select(long.Parse).ToArray(); gs.SeedBalance(g0, bv[0]); gs.SeedBalance(g0.AddSeconds(2), bv[1]); }
                    gs.ProcessChat(new List<string> { "[x] start" }, g0);
                    if (pos.Count > 0) gs.ProcessChat(new List<string> { "[x] start" }.Concat(pos).ToList(), g0.AddSeconds(1));
                    using var gf = new System.Drawing.Bitmap(opts["image"]);
                    var gband = new System.Drawing.Rectangle(gf.Width / 4, 0, gf.Width / 2, gf.Height / 3);
                    using var gbb = gf.Clone(gband, gf.PixelFormat);
                    var glines = ScreenReader.ReadBoxesAsync(gbb, gband.Location, 1).GetAwaiter().GetResult();
                    // --top: the grid's first row in the picture, when "Reward collected." isn't read from it
                    int gtop = opts.TryGetValue("top", out var gt) ? int.Parse(gt) : glines.First(l => l.Text.Contains("collected", StringComparison.OrdinalIgnoreCase)).Box.Bottom + (int)(gf.Height * 0.016);
                    // --profile: each line around the estimate, its eight boxes' top and bottom edges (where the first row is)
                    if (opts.ContainsKey("profile"))
                    {
                        int ph = gf.Height, ps = (int)Math.Round(RewardGrid.SlotH * ph), pp = (int)Math.Round(RewardGrid.PitchH * ph), px = gf.Width / 2 - 4 * pp + (pp - ps) / 2;
                        for (int y = gtop - 40; y <= gtop + 40; y += 2)
                        {
                            double te = 0, be = 0;
                            for (int c = 0; c < 8; c++) { var bx = new System.Drawing.Rectangle(px + c * pp, y, ps, ps); te += RewardGrid.TopEdge(gf, bx); be += RewardGrid.BottomEdge(gf, bx); }
                            Console.WriteLine($"  y {y}: top {te / 8:0} bottom {be / 8:0}");
                        }
                        for (int c = 0; c < 8; c++) { var bx = new System.Drawing.Rectangle(px + c * pp, gtop, ps, ps); Console.WriteLine($"  box {c} at y {gtop}: border {RewardGrid.Border(gf, bx):0} top {RewardGrid.TopEdge(gf, bx):0} bottom {RewardGrid.BottomEdge(gf, bx):0} flat {RewardGrid.Flat(gf, bx)} contrast {RewardGrid.Contrast(gf, bx):0.00}"); }
                        return 0;
                    }
                    gs.ApplyGrid(RewardGrid.ReadAsync(gf, gtop).GetAwaiter().GetResult(), g0.AddSeconds(3));
                    var grun = gs.Instances.Snapshot().LastOrDefault();
                    Console.WriteLine($"run {grun?.Zone}: {grun?.Kinah:N0} Kinah; " + string.Join(", ", (grun?.Items ?? new()).Select(kv => $"{gi.NameOf(kv.Key)} x{kv.Value}")));
                    foreach (var l in File.ReadAllLines(Path.Combine(CrashLog.DirOverride, "reads.log")).Where(l => l.Contains("reward table"))) Console.WriteLine("  " + l);
                    return 0;
                }
                case "grid-sweep":
                {
                    // grid-sweep --dir <reward-shots> [--glob *reward-table*.jpg] [--tops <file>] [--truth <file>] [--draw <folder>]: each saved table
                    // picture's slot count, found without reading the slots (fast). --tops keeps each picture's header estimate
                    // ("name y" lines), so the header is read once; --draw saves the grid's area with the counted slots outlined
                    var sdir = opts["dir"];
                    var topsFile = opts.GetValueOrDefault("tops");
                    var tops = new Dictionary<string, int>();
                    if (topsFile != null && File.Exists(topsFile))
                        foreach (var l in File.ReadAllLines(topsFile)) { var sp = l.Split(' '); if (sp.Length == 2) tops[sp[0]] = int.Parse(sp[1]); }
                    var draw = opts.GetValueOrDefault("draw"); if (draw != null) Directory.CreateDirectory(draw);
                    // --truth: "name count" lines, each picture's slots counted by eye (kinah-bench\reward-tables\truth.txt)
                    var truth = new Dictionary<string, int>();
                    if (opts.TryGetValue("truth", out var truthFile))
                        foreach (var l in File.ReadAllLines(truthFile)) { var sp = l.Split(' '); if (sp.Length >= 2 && int.TryParse(sp[1], out int tc)) truth[sp[0]] = tc; }
                    int right = 0, over = 0, overSlots = 0, under = 0;
                    CrashLog.DirOverride = Path.Combine(Path.GetTempPath(), "kinah-grid-sweep"); Directory.CreateDirectory(CrashLog.DirOverride);
                    foreach (var fp in Directory.GetFiles(sdir, opts.GetValueOrDefault("glob", "*reward-table*.jpg")).OrderBy(x => x))
                    {
                        var name = Path.GetFileName(fp);
                        using var sf = new System.Drawing.Bitmap(fp);
                        if (!tops.TryGetValue(name, out int st))
                        {
                            var band = new System.Drawing.Rectangle(sf.Width / 4, 0, sf.Width / 2, sf.Height / 3);
                            using var bb = sf.Clone(band, sf.PixelFormat);
                            // at the reader's own scale first, as the tracker does; a header over a glare is read larger
                            OcrLineBox? rc = null;
                            foreach (var (sc, boost) in new[] { (1, false), (2, false), (1, true), (2, true) }) if ((rc = ScreenReader.ReadBoxesAsync(bb, band.Location, sc, boost).GetAwaiter().GetResult().FirstOrDefault(l => l.Text.Contains("collected", StringComparison.OrdinalIgnoreCase))) != null) break;
                            st = rc == null ? -1 : rc.Box.Bottom + (int)(sf.Height * 0.016);
                            tops[name] = st;
                            if (topsFile != null) File.AppendAllText(topsFile, $"{name} {st}\n");
                        }
                        if (st < 0) { Console.WriteLine($"{name} - no header"); continue; }
                        var lay = RewardGrid.Find(sf, st);
                        string mark = "";
                        if (truth.TryGetValue(name, out int tn))
                        {
                            int got = lay.Boxes.Count;
                            mark = got == tn ? " right" : got > tn ? $" OVER (truth {tn})" : $" under (truth {tn})";
                            if (got == tn) right++; else if (got > tn) { over++; overSlots += got - tn; } else under++;
                        }
                        Console.WriteLine($"{name} {lay.Boxes.Count}{mark} | {lay.Said}");
                        if (draw != null)
                        {
                            int sp = (int)Math.Round(RewardGrid.PitchH * sf.Height);
                            var area = new System.Drawing.Rectangle(sf.Width / 2 - 5 * sp, Math.Max(0, st - 160), 10 * sp, Math.Min(sf.Height - Math.Max(0, st - 160), 7 * sp + 40));
                            using var crop = new System.Drawing.Bitmap(area.Width / 3, area.Height / 3);
                            using (var g = System.Drawing.Graphics.FromImage(crop))
                            {
                                g.DrawImage(sf, new System.Drawing.Rectangle(0, 0, crop.Width, crop.Height), area, System.Drawing.GraphicsUnit.Pixel);
                                using var pen = new System.Drawing.Pen(System.Drawing.Color.Red, 2);
                                foreach (var b in lay.Boxes) g.DrawRectangle(pen, (b.X - area.X) / 3 + 2, (b.Y - area.Y) / 3 + 2, b.Width / 3 - 4, b.Height / 3 - 4);
                                using var font = new System.Drawing.Font("Arial", 16, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                                g.FillRectangle(System.Drawing.Brushes.Black, 0, 0, crop.Width, 22);
                                g.DrawString($"{name.Substring(0, 15)} {lay.Boxes.Count}", font, System.Drawing.Brushes.Yellow, 2, 2);
                            }
                            crop.Save(Path.Combine(draw, Path.ChangeExtension(name, ".png")), System.Drawing.Imaging.ImageFormat.Png);
                        }
                    }
                    if (truth.Count > 0) Console.WriteLine($"against the truth: {right} right, {over} over ({overSlots} slots too many), {under} under");
                    return 0;
                }
                case "grid-test":
                {
                    // the expedition reward grid in a saved picture: grid-test --image <file> [--top <y>]
                    if (!opts.TryGetValue("image", out var gimg)) { Console.Error.WriteLine("grid-test --image <file>"); return 1; }
                    using var frame = new System.Drawing.Bitmap(gimg);
                    int top;
                    if (opts.TryGetValue("top", out var ts)) top = int.Parse(ts);
                    else
                    {
                        var band = new System.Drawing.Rectangle(frame.Width / 4, 0, frame.Width / 2, frame.Height / 3);
                        using var bandBmp = frame.Clone(band, frame.PixelFormat);
                        var lines = ScreenReader.ReadBoxesAsync(bandBmp, band.Location, 1).GetAwaiter().GetResult();
                        var rc = lines.FirstOrDefault(l => l.Text.Contains("collected", StringComparison.OrdinalIgnoreCase));
                        if (rc == null) { Console.WriteLine("no \"Reward collected\" in the top third: " + string.Join(" | ", lines.Select(l => l.Text))); return 1; }
                        top = rc.Box.Bottom + (int)(frame.Height * 0.016);
                    }
                    var gitems = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
                    var byIcon = gitems.AllWithIcons().GroupBy(i => IconIndex.KeyOf(i.Icon)).ToDictionary(g => g.Key, g => g.ToList());
                    if (opts.ContainsKey("flat")) RewardGrid.GradientBacking = false;
                    var slots = RewardGrid.ReadAsync(frame, top).GetAwaiter().GetResult();
                    Console.WriteLine($"{slots.Count} slots from y {top} ({IconIndex.All.Count} icons in the index)");
                    foreach (var sl in slots)
                    {
                        var best = sl.Icons.FirstOrDefault();
                        var names = best.Key != null && byIcon.TryGetValue(best.Key, out var its) ? its.Where(i => i.Grade == sl.Grade).Select(i => i.Name).Distinct().Take(3).ToList() : new List<string>();
                        if (names.Count == 0 && best.Key != null && byIcon.TryGetValue(best.Key, out var any)) names = any.Select(i => i.Name + " [" + i.Grade + "]").Distinct().Take(2).ToList();
                        Console.WriteLine($"  {sl.Grade,-8} x{sl.Count,-8} [{sl.CountText,-7}] {best.Key} ({best.Distance:0.0}; next {(sl.Icons.Count > 1 ? sl.Icons[1].Distance : 0):0.0})  {string.Join(" / ", names)}");
                        if (opts.ContainsKey("verbose")) Console.WriteLine($"           box {sl.Box.X},{sl.Box.Y},{sl.Box.Width}  " + string.Join("  ", sl.Icons.Take(6).Select(x => $"{x.Key} {x.Distance:0.0}")));
                    }
                    return 0;
                }
                case "craft-test":
                {
                    // the crafting panel over saved pictures, in name order: craft-test --dir <folder> [--glob *crafting.jpg]
                    if (!opts.TryGetValue("dir", out var cdir)) { Console.Error.WriteLine("craft-test --dir <folder> [--glob <pattern>]"); return 1; }
                    var ctr = new CraftPanelTracker(); bool cread = false;
                    foreach (var cf in Directory.GetFiles(cdir, opts.TryGetValue("glob", out var cg) ? cg : "*.jpg").OrderBy(p => p))
                    {
                        using var cfull = new System.Drawing.Bitmap(cf);
                        // as the session reads it: only the panel's strip, cut from a game window placed off the screen's origin
                        var cgame = new System.Drawing.Rectangle(100, 50, cfull.Width, cfull.Height);
                        var carea = CraftPanel.Region(cgame);
                        using var cbmp = cfull.Clone(new System.Drawing.Rectangle(carea.X - cgame.X, carea.Y - cgame.Y, carea.Width, carea.Height), cfull.PixelFormat);
                        var cs = CraftPanel.Measure(cbmp, carea, cgame);
                        var co = ctr.Feed(File.GetLastWriteTime(cf), cs);
                        string cnote = co == null ? "" : $"  => {(co.Ok ? "SUCCESS" : "FAIL")}{(co.Combo ? " (combo)" : "")}";
                        if (cs.Visible && (!cread || co != null))
                        {
                            var ct = CraftPanel.ReadTextAsync(cbmp, carea, cgame).GetAwaiter().GetResult();
                            Console.WriteLine("  read: " + string.Join(" | ", CraftPanel.LastLines));
                            if (ct != null) { cnote += $"  [{ct.Value.Done} / {ct.Value.Of}, {CraftPanel.ItemOf(ct.Value.Recipe)}]"; cread = true; }
                        }
                        Console.WriteLine($"{Path.GetFileName(cf)}  up={cs.Visible,-5} success={cs.Success:0.00} fail={cs.Fail:0.00} combo={cs.Combo}{cnote}");
                    }
                    return 0;
                }
                case "parse-lines":
                {
                    // each argument is one chat line: what the parser makes of it, for checking a line from reads.log
                    var pitems = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
                    var pp = new ChatParser(pitems);
                    foreach (var line in pos)
                    {
                        var evs = pp.Parse(line, DateTime.UtcNow).Select(e => Describe(e, pitems)).ToList();
                        Console.WriteLine($"{line,-45} -> {(evs.Count == 0 ? "(nothing)" : string.Join("; ", evs))}   [cleaned: {ChatParser.CleanSystemLine(line)}]");
                    }
                    return 0;
                }
                case "watch": return Watch(settings, opts);
                case "update": return UpdateCmd(settings, opts);
                case "reset-id":
                    InstallId.Reset();
                    Console.WriteLine("Install ID removed. A new one is created on the next upload.");
                    return 0;
                case "help": Help(); return 0;
                default:
                    Console.Error.WriteLine($"unknown command '{cmd}'");
                    Help();
                    return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("error: " + ex.Message);
            Console.Error.WriteLine(ex.StackTrace);
            return 2;
        }
    }

    static void Help() => Console.WriteLine(
$@"Kinah Ledger tracker {RunPayload.AppVersion}

Screen reading (works today; the chat, the zone and the Market are found on their own):
  locate                        find the game window, the chat, the zone and the Market; saves an annotated frame
  in-view                       which parts of the game can be read now, and which window covers the others (reads nothing)
  pick                         drag a box around the chat's loot lines; remembered for next time
  ocr-test [--save]             read the box once and show what was recognized (--save keeps a PNG)
  ocr-test --scales [--image p] read the chat (or a saved picture of it) at each enlarging factor, to see which reads best
  bench --sizing [--n 7] [--chat dir] [--frames dir] [--verbose]  the OCR sizing switches off and on, offline, on drawn 5120x2160 pictures (and real ones from the folders)
  popup-test --image shot.png   read the loot list beside the character in a game picture, with each row's icon match (--crop, --save, --scale n)
  replay [trace.log]            count a recorded fight's reads again (a miscount report's trace.jsonl too; --from/--to HH:mm, --novote)
  report-replay <folder>        read a miscount report's pictures again with this version's reader, beside what was counted then
  bench-replay <frames folder>  read a recording's frames once (cached), count them as live, score them against its truth CSV (tracker/tests/bench)
        --start ""yyyy-MM-dd HH:mm:ss.f"" [--truth f.csv] [--reads reads.log] [--baseline b.json --run name [--record]] [--fresh] [--scale-to WxH]
  log-mine [folder|reads.log]   the places a day's reads.log shows the tracker unsure (votes, rescues, garbles, lines set aside, lines
        with no event, repeats, reads that didn't line up), each with trace.log's chat reads around it as a LineTracker test (tools/log-mine.md)
        [--kinds vote,rescue,...] [--max 20 | --all] [--from HH:mm --to HH:mm] [--at HH:mm:ss] [--before 4 --after 2] [--date yyyy-MM-dd] [--out report.md]
  ocr-file <image> [--scale 2]  run recognition on a screenshot, plain and boosted
  watch [--activity name]       a farming run in the console, with the Market reader beside it; Ctrl+C to stop
        [--region x,y,w,h] [--interval 700] [--server ""Siel (Elyos)""] [--no-market]
  market-watch [--server ..]    only the Market reader, as the window runs it in the background; Ctrl+C to stop
  parse-test                    self-test of the chat-line parser, the 0.7 reads and the balance counter logic
  boss-bests-test               self-test of the boss bests sent to your profile when you turn that on (made-up fights)
  balance-test [--save]         read the currency counters at the top-left once and list the numbers (--save keeps the crop)
  options-test                  self-test of the Options window: changes, Save, Cancel (saves nothing)
  market-test                   self-test of the Market row parser
  market-test --image shot.png  find the Market in a screenshot and read its rows
        [--game x,y,w,h] [--region x,y,w,h]
  ui-shot [dir] [--demo] [--gathering|--market|--crafting [--empty|--upgrades]|--events [--mine]|--quests] [--compact|--full] [--tall] [--welcome] [--skin night|abyss|daylight|wacky|tactical|glitch]
                                render the window to PNG files for layout review (--options: every Options page;
                                --events --mine: the Events page from this PC's own runs, read from a copy)
        --state <name>          one review state (tracker/tests/ui/states/<name>.json): ""<page>-<state>.png"", whole, with
                                the figures check beside an Events render (tools/ui-review.md)
        --sweep [events|all]    every state on the Events page, or on every page; exit 1 if a render fails or a figure is off
        --timers-page           the Timers page in the window: live, none (timers-page-*.png)
        --timers                the timers' window (events and world bosses): live, getting ready, an hour old, none
                                (timers-*.png); --bosses is the same
        --inventory             the Inventory window: this session's drops, the bag, the bag not known yet, each with details (inventory-*.png)
        --wrapped week|day      the Week wrapped or Day wrapped sheet (with --state, over that state; KL_MOTION_AT holds its sequence)
        --recap                 the run-end recap card in each of its states (ui-recap-<state>.png); with KL_MOTION_AT=0..1,
                                held at that point of its opening
        [--states-dir folder]   the states folder, when it isn't found from here
  market-shot [dir]             the window with the Market card in its tracking state
  replay-event-shots [--since 2026-10-24] [--send] [--dir folder] [--verbose]
                                event runs whose rewards were not read, read again from their kept reward pictures; prints
                                what each reads (--send uploads the ones read and marks them sent; --dir: a copy of the
                                KinahLedger folder with instances.jsonl and reward-shots)
  recount-runs <data dir> [--dry-run] [--shots folder] [--before 2026-11-12T03:06:47Z] [--report file] [--verbose]
                                the one-time re-count of expedition runs counted before 0.10.54 (the reader that took the
                                floor for slots): each run's kept table pictures read again; a run that surely reads fewer
                                slots takes the new read (instances.pre-recount.jsonl kept beside each file changed).
                                --dry-run writes nothing; run it on a copy of the KinahLedger folder
Network reading (a copy of the game server's traffic through Npcap, npcap.com; only listens, needs no admin):
  packet-test                   self-test of the packet reader's parts and its counting (made-up packets)
  parser-test                   self-test of the boss-fight Parser's rules (made-up fight events)
  packet-live [--seconds 30]    the packet reader against the game running now, each change as it comes
  packet-replay <capture.pcapng> [--port 13328]  the packet reader over a saved capture
  packet-record [--minutes 10] [--out folder]  record the game server's traffic for a few minutes, with reads.log's lines
                                for them, into capture-<date-time>\ (capture.pcapng, chat.log, info.json); Ctrl+C stops
                                early and still saves. --out defaults to kinah-bench\packets beside the repo, else
                                Documents\KinahLedger captures; --seconds n for a short one; --self-test writes made-up packets
  packet-log on|off|status      while on, the running tracker keeps a local recording of the game server's traffic, one
                                file an hour in %LOCALAPPDATA%\KinahLedger\packets (48 hours, 2 GB at most; never uploaded).
                                Off by default; KL_PACKET_LOG=1 turns it on too
  reset-id                      replace the random install ID used for uploads
  update [--check]              install the newest version from kinahledger.com now (--check only says whether there is one)
        [--manifest url]        read another version file (a local test server)

The tracker only reads: the screen, and with Npcap a copy of the game server's traffic. It never reads game memory or sends input to the game.

options: --process aion[,other]");

    static (Dictionary<string, string>, List<string>) ParseArgs(IEnumerable<string> args)
    {
        var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var p = new List<string>();
        string? key = null;
        foreach (var s in args)
        {
            if (s.StartsWith("--")) { if (key != null) o[key] = "true"; key = s[2..]; }
            else if (key != null) { o[key] = s; key = null; }
            else p.Add(s);
        }
        if (key != null) o[key] = "true";
        return (o, p);
    }

    /// <summary>The window's update, from the command line: check, download, verify, swap. The new version runs from the next start.</summary>
    static int UpdateCmd(Settings s, Dictionary<string, string> o)
    {
        var manifest = o.GetValueOrDefault("manifest") is { Length: > 0 } m && m != "true" ? m : s.Update.Manifest;
        var r = Task.Run(() => Update.Updater.CheckAsync(manifest)).GetAwaiter().GetResult();
        Console.WriteLine(r.Ok ? r.Note : "Couldn't check: " + r.Note);
        if (!r.Ok) return 1;
        if (r.Newer == null || o.ContainsKey("check")) return 0;
        var exe = Update.Updater.ExePath ?? throw new InvalidOperationException("not running as KinahLedger.exe, so there is nothing to replace");
        Console.WriteLine($"Downloading {r.Newer.Url}");
        int shown = -1;
        var progress = new Progress<double>(f => { int p = (int)(f * 10); if (p > shown) { shown = p; Console.Write($" {p * 10}%"); } });
        try
        {
            var staged = Task.Run(() => Update.Updater.DownloadAsync(r.Newer, exe, progress)).GetAwaiter().GetResult();
            Console.WriteLine();
            Update.Updater.Apply(staged, exe);
        }
        catch (Update.UpdateException ex) { Console.WriteLine(); Console.Error.WriteLine("Update failed: " + ex.Message); return 1; }
        Console.WriteLine($"Updated to {Update.Updater.Show(r.Newer.Version)}, checksum verified. Start Kinah Ledger again to use it.");
        return 0;
    }

    /* ---------------- screen reading ---------------- */

    static int Pick()
    {
        Console.WriteLine("Drag a box around the chat lines that show loot and Kinah. Esc cancels.");
        var r = WpfApp.PickRegion();
        if (r == null) { Console.WriteLine("Cancelled."); return 1; }
        RegionStore.Save(r.Value);
        Console.WriteLine($"Saved chat region {r.Value.X},{r.Value.Y},{r.Value.Width},{r.Value.Height}. Next: `ocr-test` to check it reads, then `watch`.");
        return 0;
    }

    /// <summary>
    /// `repair-categories &lt;data dir&gt; [--dry-run]`: the one-time repair of fights and runs kept in the wrong category
    /// (Session/CategoryRepair.cs) on the folder given, a copy of the KinahLedger folder; prints every change. Without
    /// --dry-run the files there are written (each copied beside it first) and characters.json is left as it was.
    /// </summary>
    static int RepairCategories(List<string> pos, Dictionary<string, string> o)
    {
        if (pos.Count < 1 || !Directory.Exists(pos[0])) { Console.Error.WriteLine("usage: repair-categories <data dir> [--dry-run]"); return 1; }
        var res = Session.CategoryRepair.Run(Path.GetFullPath(pos[0]), dryRun: o.ContainsKey("dry-run"));
        foreach (var l in res.Log) Console.WriteLine(l);
        return 0;
    }

    /// <summary>
    /// `recount-runs &lt;data dir&gt; [--dry-run]`: the one-time re-count of old reward tables (Session/RunRecount.cs) on the
    /// folder given, a copy of the KinahLedger folder. Its notes go to a temp folder, never the folder's reads.log; without
    /// --dry-run the runs files there are written (each copied to instances.pre-recount.jsonl first) and characters.json
    /// marked Recounted, so a tracker started on that folder doesn't count them again.
    /// </summary>
    static int RecountRuns(Settings settings, List<string> pos, Dictionary<string, string> o)
    {
        if (pos.Count < 1 || !Directory.Exists(pos[0])) { Console.Error.WriteLine("usage: recount-runs <data dir> [--dry-run] [--shots folder] [--before utc time] [--report file] [--verbose]"); return 1; }
        var dataDir = Path.GetFullPath(pos[0]);
        bool dry = o.ContainsKey("dry-run"), verbose = o.ContainsKey("verbose"), reread = o.ContainsKey("reread");
        var shots = o.GetValueOrDefault("shots") ?? Path.Combine(dataDir, "reward-shots");
        // --reread: the runs with slots not read, read again with the reader that sees the slot's backing (0.10.134), tables read before now
        var before = o.TryGetValue("before", out var bs) ? DateTime.Parse(bs, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal) : reread ? DateTime.UtcNow : RunRecount.FixedReaderAt;
        var keepDir = CrashLog.DirOverride;
        // the reads' own notes and the session they are read in: a folder of their own, never the data folder's
        CrashLog.DirOverride = TestTemp.Path("KinahLedger-recount-runs"); Directory.CreateDirectory(CrashLog.DirOverride); Characters.Reset();
        try
        {
            var items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Console.WriteLine($"recount-runs {(dry ? "(dry run) " : "")}on {dataDir}, pictures from {shots}, tables read before {before:yyyy-MM-dd HH:mm:ss}Z");
            var plan = RunRecount.PlanAsync(dataDir, shots, settings, items, before, RunRecount.ServersOf(dataDir), say: verbose ? Console.WriteLine : null, reread: reread).GetAwaiter().GetResult();
            var report = RunRecount.Report(plan, items).ToList();
            if (o.TryGetValue("report", out var rp))
            {
                var detail = new List<string>(report);
                foreach (var c in plan.Changes) { detail.Add(""); detail.Add($"== {c.Before.Label} {c.Before.Start.ToLocalTime():yyyy-MM-dd HH:mm:ss}"); detail.AddRange(c.Notes); }
                File.WriteAllLines(rp, detail);
            }
            foreach (var l in report) Console.WriteLine(l);
            Console.WriteLine();
            Console.WriteLine($"{plan.Summary} in {sw.Elapsed.TotalSeconds:0} s");
            if (dry) { Console.WriteLine("dry run: nothing written"); return 0; }
            int n = RunRecount.Apply(plan);
            var book = Path.Combine(dataDir, "characters.json");
            var node = File.Exists(book) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(book))!.AsObject() : new System.Text.Json.Nodes.JsonObject();
            node["Recounted"] = true;
            File.WriteAllText(book, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{n} run(s) written; {Path.GetFileName(book)} marked Recounted");
            return 0;
        }
        finally { CrashLog.DirOverride = keepDir; Characters.Reset(); }
    }

    /// <summary>Runs recognition on an image file, plain and boosted, to compare what each sees. For tuning against real screenshots.</summary>
    /// <summary>
    /// What the first character's take-over and the sort of old runs would do, on a copy: character-sort &lt;copy of the
    /// KinahLedger folder&gt; &lt;a picture of the character in the world now&gt; [--shots dir] [--server "Siel (Elyos)"]. Works only
    /// in the folder given (CrashLog.DirOverride); never on the live one unless that is the folder given.
    /// </summary>
    static int CharacterSortCmd(List<string> pos, Dictionary<string, string> o)
    {
        if (pos.Count < 1) { Console.Error.WriteLine("usage: character-sort <folder copy> [picture of the character now, when it has no characters.json] [--shots dir] [--server label]"); return 1; }
        CrashLog.DirOverride = Path.GetFullPath(pos[0]); Session.Characters.Reset();
        var server = o.GetValueOrDefault("server") ?? "Siel (Elyos)";
        if (Session.Characters.Current == null)
        {
            if (pos.Count < 2) { Console.Error.WriteLine("no characters.json there: give a picture of the character in the world"); return 1; }
            using var now = new System.Drawing.Bitmap(pos[1]);
            using var b = now.Clone(Ocr.CharacterBadge.Band(new System.Drawing.Rectangle(0, 0, now.Width, now.Height)), now.PixelFormat);
            if (Ocr.CharacterBadge.Read(b, now.Height) is not { } r) { Console.Error.WriteLine("no class icon in that picture"); return 1; }
            Session.Characters.Adopt(Session.Characters.Add(r.Print, server));
        }
        var adopter = Session.Characters.Adopter!;
        var shotsDir = o.GetValueOrDefault("shots") ?? Path.Combine(CrashLog.DirOverride, "reward-shots");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var shots = Session.CharacterSort.ReadShots(shotsDir);
        Console.WriteLine($"{shots.Count} pictures with the icon, {shots.Count(x => x.Name != null)} with a name read, in {sw.Elapsed.TotalSeconds:0} s; the history is with {Session.Characters.Label(adopter)} ({adopter.Id})");
        foreach (var g in Session.CharacterSort.Group(shots))
            Console.WriteLine($"  a group of {g.Count}: {g[0].Local:MMM d HH:mm} to {g[^1].Local:MMM d HH:mm}; names read: {string.Join(", ", g.Where(x => x.Name != null).GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Count()).Take(4).Select(x => $"{x.Key} {x.Count()}"))}");
        var outcome = Session.CharacterSort.Place(adopter, server, shots);
        Console.WriteLine($"moved {outcome.Moved} run(s): {string.Join(", ", outcome.To.Select(x => $"{x.Runs} to {Session.Characters.Label(x.Who)}"))}; history moved: {outcome.HistoryMoved} (main {(outcome.Main is { } m ? Session.Characters.Label(m) : "-")}); named: {string.Join(", ", outcome.Named.Select(x => x.Name))}");
        foreach (var c in Session.Characters.All)
        {
            var f = Path.Combine(Session.Characters.DirOf(c), "instances.jsonl");
            Console.WriteLine($"  {c.Id} {Session.Characters.Label(c)}: {(File.Exists(f) ? File.ReadAllLines(f).Length : 0)} runs, {string.Join(" ", Directory.Exists(Session.Characters.DirOf(c)) ? Directory.GetFiles(Session.Characters.DirOf(c)).Select(Path.GetFileName) : Array.Empty<string>())}");
        }
        return 0;
    }

    /// <summary>
    /// The character's name over its head (Ocr/CharacterName.cs): name-file [whole-window pictures...] [--save dir]. With
    /// no pictures, the live game a few times (--n), as the watcher reads it.
    /// </summary>
    static int NameFile(List<string> pos, Dictionary<string, string> o)
    {
        var dir = o.GetValueOrDefault("save");
        void One(System.Drawing.Bitmap frame, int gw, int gh, string label)
        {
            var px = Ocr.CharacterBadge.Pixels(frame, out int w, out int h);
            var bar = Ocr.CharacterName.FindBar(px, w, h, gw);
            string got = "no plate";
            if (bar is { } b)
            {
                using var strip = Ocr.CharacterName.NameStrip(px, w, h, b, gh);
                if (strip == null) got = $"plate at {b.Left}-{b.Right}, row {b.Top}; no name line";
                else
                {
                    if (dir != null) { Directory.CreateDirectory(dir); strip.Save(Path.Combine(dir, Path.GetFileNameWithoutExtension(label) + "-name.png")); }
                    var lines = Task.Run(() => ScreenReader.ReadBitmapAsync(strip, false, 1)).GetAwaiter().GetResult();
                    got = $"plate at {b.Left}-{b.Right}: OCR [{string.Join(" | ", lines)}] -> {Ocr.CharacterName.Clean(lines.Count == 1 ? lines[0] : null) ?? "-"}";
                }
            }
            Console.WriteLine($"{label}: {got}");
        }
        if (pos.Count == 0)
        {
            var game = GameWindow.Find(new Settings().ProcessHints);
            if (game == null) { Console.WriteLine("Game window not found."); return 1; }
            int n = int.TryParse(o.GetValueOrDefault("n"), out var nn) ? nn : 6;
            for (int i = 0; i < n; i++)
            {
                using var bmp = ScreenReader.Capture(Ocr.CharacterName.Region(game.Value));
                One(bmp, game.Value.Width, game.Value.Height, $"live-{i}");
                Thread.Sleep(1500);
            }
            return 0;
        }
        foreach (var f in pos)
        {
            using var full = new System.Drawing.Bitmap(f);
            var r = Ocr.CharacterName.Region(new System.Drawing.Rectangle(0, 0, full.Width, full.Height));
            using var mid = full.Clone(r, full.PixelFormat);
            One(mid, full.Width, full.Height, Path.GetFileName(f));
        }
        return 0;
    }

    /// <summary>The character badge (Ocr/CharacterBadge.cs) in pictures: where it was found, its fingerprint, and how alike each pair is. --save dir writes each icon box.</summary>
    static int BadgeFile(List<string> pos, Dictionary<string, string> o)
    {
        var prints = new List<(string File, string? Print)>();
        if (pos.Count == 0)
        {
            // no pictures: the live game's band, captured as the watcher captures it (GameWatcher.TickBadge)
            var game = GameWindow.Find(new Settings().ProcessHints);
            if (game == null) { Console.WriteLine("Game window not found."); return 1; }
            using var live = ScreenReader.Capture(Ocr.CharacterBadge.Band(game.Value));
            var read = Ocr.CharacterBadge.Read(live, game.Value.Height);
            Console.WriteLine($"game {game.Value.Width} x {game.Value.Height}: {(read is { } rr ? $"row {rr.Place.Row}, gap {rr.Place.Left}-{rr.Place.Right}" : "no medallion")}");
            if (read is { } known)
                foreach (var c in Session.Characters.All) Console.WriteLine($"  {Session.Characters.Label(c)}: {Session.Characters.Alike(c, known.Print):0.00}");
            if (o.TryGetValue("save", out var sd)) { Directory.CreateDirectory(sd); live.Save(Path.Combine(sd, "live-band.png")); }
            return 0;
        }
        foreach (var f in pos)
        {
            using var bmp = new System.Drawing.Bitmap(f);
            var px = Ocr.CharacterBadge.Pixels(bmp, out int w, out int h);
            var p = Ocr.CharacterBadge.Find(px, w, h, int.TryParse(o.GetValueOrDefault("game-height"), out var gh) ? gh : h);
            var print = p is { } pp ? Ocr.CharacterBadge.Fingerprint(px, w, h, pp) : null;
            Console.WriteLine($"{Path.GetFileName(f)}: {(p is { } q ? $"row {q.Row}, gap {q.Left}-{q.Right} ({q.Gap})" : "no medallion")}  {print ?? "-"}");
            if (p is { } s && o.TryGetValue("save", out var dir))
            {
                Directory.CreateDirectory(dir);
                var box = Ocr.CharacterBadge.IconBox(s, w, h);
                using var c = new System.Drawing.Bitmap(box.Width, box.Height);
                for (int y = 0; y < box.Height; y++) for (int x = 0; x < box.Width; x++)
                    c.SetPixel(x, y, Ocr.CharacterBadge.InDiamond(s, box.X + x, box.Y + y) ? System.Drawing.Color.FromArgb((int)(px[(box.Y + y) * w + box.X + x] | 0xFF000000)) : System.Drawing.Color.Black);
                c.Save(Path.Combine(dir, Path.GetFileNameWithoutExtension(f) + "-icon.png"));
            }
            prints.Add((Path.GetFileName(f), print));
        }
        for (int i = 0; i < prints.Count; i++)
            Console.WriteLine($"{i,2} " + string.Join(" ", prints.Select(x => Ocr.CharacterBadge.Alike(prints[i].Print, x.Print).ToString("0.00"))) + "  " + prints[i].File);
        return 0;
    }

    static int OcrFile(List<string> pos, Dictionary<string, string> o)
    {
        if (pos.Count == 0) throw new ArgumentException("usage: ocr-file <image> [--scale 2]");
        int scale = int.TryParse(o.GetValueOrDefault("scale"), out var sc) ? sc : 2;
        using var bmp = Task.Run(() => ScreenReader.LoadAsync(pos[0])).GetAwaiter().GetResult();
        Console.WriteLine($"{pos[0]}: {bmp.Width} × {bmp.Height}");
        foreach (var boost in new[] { false, true })
        {
            var lines = Task.Run(() => ScreenReader.ReadBitmapAsync(bmp, boost, scale)).GetAwaiter().GetResult();
            Console.WriteLine($"== {(boost ? "boosted" : "plain")}: {lines.Count} line(s)");
            foreach (var l in lines) Console.WriteLine("  " + l);
        }
        if (o.ContainsKey("save")) { using var b = ScreenReader.Boost(bmp); b.Save("boosted.png", System.Drawing.Imaging.ImageFormat.Png); Console.WriteLine("boosted image saved to boosted.png"); }
        return 0;
    }

    /// <summary>Finds the game window, the chat area and the zone label, and prints what it saw. The live test for auto-detection.</summary>
    static int Locate(Settings s)
    {
        var game = GameWindow.Find(s.ProcessHints);
        if (game == null) { Console.WriteLine("Game window not found (is it running and not minimized?)."); return 1; }
        Console.WriteLine($"Game window: {game.Value.Width} × {game.Value.Height} at {game.Value.X}, {game.Value.Y}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var chat = Task.Run(() => ChatLocator.DetectAsync(game.Value)).GetAwaiter().GetResult();
        Console.WriteLine($"Chat: {(chat.region is { } r ? $"{r.Width} × {r.Height} at {r.X}, {r.Y}" : "not found")}  ({chat.note}, {sw.ElapsedMilliseconds} ms)");
        sw.Restart();
        var zone = Task.Run(() => ZoneLocator.DetectAsync(game.Value)).GetAwaiter().GetResult();
        Console.WriteLine($"Zone: {zone.zone ?? "not found"}  ({zone.note}, {sw.ElapsedMilliseconds} ms)");
        sw.Restart();
        var market = Task.Run(() => MarketLocator.DetectAsync(game.Value)).GetAwaiter().GetResult();
        Console.WriteLine($"Market: {(market.layout != null ? market.layout.ToString() : "not open")}  ({market.note}, {sw.ElapsedMilliseconds} ms)");
        if (chat.region is { } rr)
        {
            var reader = new ScreenReader(rr, s.Ocr.Scale);
            var lines = Task.Run(() => reader.ReadAsync()).GetAwaiter().GetResult();
            Console.WriteLine($"Chat area reads {lines.Count} line(s):");
            foreach (var l in lines.TakeLast(8)) Console.WriteLine("  " + l);
        }
        if (market.layout is { } ml)
        {
            var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
            var parser = new MarketParser(items);
            var rows = Task.Run(() => MarketReader.ReadRowsAsync(ml, s.Ocr.Scale)).GetAwaiter().GetResult();
            Console.WriteLine($"Market table reads {rows.Count} row(s):");
            foreach (var row in rows.Take(12)) Console.WriteLine($"  {row.Flat,-60} -> {parser.Parse(row)?.ToString() ?? "(ignored)"}");
        }
        var marks = new List<(System.Drawing.Rectangle, System.Drawing.Color)> { (ZoneLocator.Strip(game.Value), TrackerSession.ZoneColor) };
        if (chat.region is { } cr) marks.Add((cr, TrackerSession.ChatColor));
        if (market.layout is { } mk) marks.Add((mk.Outline, MarketCapture.MarkColor));
        using (var frame = ScreenReader.Frame(game.Value, 1280, marks.ToArray())) frame.Save("locate-frame.png", System.Drawing.Imaging.ImageFormat.Png);
        Console.WriteLine("Annotated frame saved to locate-frame.png");
        return 0;
    }

    /// <summary>Which parts of the game the tracker would read right now; for each one that's covered, the window over it. Captures nothing.</summary>
    static int InView(Settings s)
    {
        var game = GameWindow.Find(s.ProcessHints);
        if (game == null) { Console.WriteLine("Game window not found (is it running and not minimized?)."); return 1; }
        var g = game.Value;
        Console.WriteLine($"Game window: {g.Width} × {g.Height} at {g.X}, {g.Y} · {(GameWindow.InFront(s.ProcessHints) ? "in front" : "not the active window")}");
        void Show(string name, System.Drawing.Rectangle r) =>
            Console.WriteLine($"  {name,-14} {(GameWindow.Covered(r, s.ProcessHints) is { } c ? "covered by " + c : "in view")}");
        Show("chat corner", ChatLocator.Corner(g));
        if (RegionStore.Load() is { } chosen) Show("chosen chat", chosen);
        Show("minimap", ZoneLocator.Strip(g));
        Show("Market area", MarketLocator.Area(g));
        return 0;
    }

    static System.Drawing.Rectangle RegionFor(Dictionary<string, string> o) =>
        RegionStore.Parse(o.GetValueOrDefault("region")) ?? RegionStore.Load()
        ?? throw new InvalidOperationException("no chat region yet: run `pick` first, or pass --region x,y,w,h");

    static int OcrTest(Settings s, Dictionary<string, string> o)
    {
        var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
        if (o.ContainsKey("scales")) return ScalesTest(s, items, o);
        var auto = s.Ocr.AutoScale ? new TextScale(s.Ocr.Scale, s.Ocr.TargetTextPx) { ToTarget = () => Update.RemoteConfig.Current.ChatScaleToTarget } : null;
        var reader = new ScreenReader(RegionFor(o), s.Ocr.Scale, auto);
        var parser = new ChatParser(items);
        string? png = o.ContainsKey("save") ? $"ocr-test-{DateTime.Now:HHmmss}.png" : null;
        var lines = Task.Run(() => reader.ReadAsync(png)).GetAwaiter().GetResult();
        Console.WriteLine($"Region {reader.Region}: {lines.Count} line(s) recognized" + (png != null ? $", capture saved to {png}" : ""));
        foreach (var l in lines)
        {
            var evs = parser.Parse(l, DateTime.UtcNow).ToList();
            Console.WriteLine($"  {l}");
            foreach (var ev in evs) Console.WriteLine($"      -> {Describe(ev, items)}");
        }
        if (lines.Count == 0) Console.WriteLine("Nothing recognized. Make sure the game is in borderless or windowed mode and the box covers the chat text.");
        if (auto?.TextPx is { } tpx) Console.WriteLine($"Text is {tpx:0} px tall: read at {s.Ocr.Scale}x this time, {auto.Factor:0.##}x from the next read on (target {s.Ocr.TargetTextPx} px).");
        foreach (var (t, c) in reader.LastAccents) Console.WriteLine($"  name colour {c.R,3},{c.G,3},{c.B,3}  {t}");
        return 0;
    }

    /// <summary>
    /// The chat (or --image, a saved picture of it) read at each enlarging factor: how many lines came out and how many of
    /// them are pickups the parser knows. The factor with the most known pickups is the one to aim ocr.targetTextPx at.
    /// </summary>
    static int ScalesTest(Settings s, ItemDictionary items, Dictionary<string, string> o)
    {
        var parser = new ChatParser(items);
        using var raw = o.TryGetValue("image", out var img) ? Task.Run(() => ScreenReader.LoadAsync(img)).GetAwaiter().GetResult() : ScreenReader.Capture(RegionFor(o));
        Console.WriteLine($"{raw.Width}x{raw.Height} px of chat:");
        foreach (var f in new[] { 1.0, 1.5, 2.0, 2.5, 3.0, 3.5, 4.0 })
        {
            var lines = Task.Run(() => ScreenReader.ReadBitmapAsync(raw, true, f)).GetAwaiter().GetResult();
            int known = lines.Count(l => parser.Meaning(l).Key.Length > 0), exact = lines.Count(l => parser.Meaning(l).Exact);
            Console.WriteLine($"  {f:0.0}x  {lines.Count,3} lines  {known,3} pickups  {exact,3} read exactly");
        }
        return 0;
    }

    /// <summary>
    /// What each loot list row's icon says (PopupIcons), for popup-test: the text it would be counted by, why, and the
    /// closest icons with their distances. For checking the icon's place beside the text and the sure distance on real pictures.
    /// </summary>
    static void PopupIconsReport(ItemDictionary items, System.Drawing.Bitmap crop, System.Drawing.Point origin, List<OcrLineBox> lines)
    {
        Console.WriteLine("icons:");
        foreach (var l in lines.OrderBy(l => l.Box.Top))
        {
            var look = PopupIcons.Name(items, crop, origin, l);
            Console.WriteLine($"  {l.Text,-36} -> {look.Text}" + (look.Note.Length > 0 ? $"   ({look.Note})" : ""));
            foreach (var (n, d) in look.Scores.Take(4)) Console.WriteLine($"      {d,5:0}  {n}");
        }
    }

    /// <summary>Reads a saved image of the target bar (--image file.png) the way the tracker reads the band, and prints what it finds.</summary>
    static int TargetTest(Dictionary<string, string> o)
    {
        if (!o.TryGetValue("image", out var image)) { Console.WriteLine("target-test --image <png of the target bar>"); return 1; }
        using var whole = Task.Run(() => ScreenReader.LoadAsync(image)).GetAwaiter().GetResult();
        // --strip: a whole game picture, cut to the band the tracker reads
        using var bmp = o.ContainsKey("strip") ? whole.Clone(TargetReader.Strip(new System.Drawing.Rectangle(0, 0, whole.Width, whole.Height)), whole.PixelFormat) : (System.Drawing.Bitmap)whole.Clone();
        var lines = new List<OcrLineBox>();
        foreach (var (label, img, scale) in new (string, System.Drawing.Bitmap, int)[] { ("plain", bmp, 3), ("boost", ScreenReader.Boost(bmp), 3), ("name colour", ScreenReader.NameMask(bmp), 3) })
        {
            var got = Task.Run(() => ScreenReader.ReadBoxesAsync(img, new System.Drawing.Point(0, 0), scale)).GetAwaiter().GetResult();
            foreach (var l in got.OrderBy(l => l.Box.Top)) Console.WriteLine($"  {label}: {l.Text}");
            lines.AddRange(got);
        }
        Console.WriteLine($"crafting window: {lines.Any(l => TargetReader.IsCraftTab(l.Text))}");
        var name = TargetReader.FindName(lines.Select(l => (l.Box.Top, l.Text)), out var unlisted);
        Console.WriteLine(name != null ? $"Enemy: {name}" : $"No enemy on the list" + (unlisted.Length > 0 ? $" (name-shaped text: {unlisted})" : ""));
        return name != null ? 0 : 1;
    }

    /// <summary>
    /// A miscount report's pictures (frames.jsonl, in order) read again with this version's reader and counted as a live run
    /// counts them, printed beside what was counted when the report was saved (counted.jsonl). A reader fix is measured
    /// here on what the screen really showed (2026-10-23).
    /// </summary>
    static int ReportReplay(Settings settings, List<string> pos)
    {
        var dir = pos.FirstOrDefault();
        var index = dir == null ? "" : Path.Combine(dir, "frames.jsonl");
        if (dir == null || !File.Exists(index)) { Console.Error.WriteLine("report-replay <a miscount report folder with pictures (frames.jsonl)>"); return 1; }
        CrashLog.DirOverride = Path.Combine(Path.GetTempPath(), "kinah-report-replay");   // the replay's own notes, never the player's logs
        Directory.CreateDirectory(CrashLog.DirOverride);
        File.WriteAllText(Path.Combine(CrashLog.DirOverride, "reads.log"), "");
        var items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
        var s = new TrackerSession(null, settings, items, "Replay");
        var auto = settings.Ocr.AutoScale ? new TextScale(settings.Ocr.Scale, settings.Ocr.TargetTextPx) { ToTarget = () => Update.RemoteConfig.Current.ChatScaleToTarget } : null;
        ScreenReader? reader = null;
        int chats = 0, lists = 0; DateTime? last = null;
        foreach (var raw in File.ReadLines(index))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                var r = doc.RootElement;
                var t = DateTime.Parse(r.GetProperty("t").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                var origin = new System.Drawing.Point(r.GetProperty("x").GetInt32(), r.GetProperty("y").GetInt32());
                using var bmp = Task.Run(() => ScreenReader.LoadAsync(Path.Combine(dir, r.GetProperty("f").GetString()!))).GetAwaiter().GetResult();
                if (r.GetProperty("k").GetString() == "chat")
                {
                    reader ??= new ScreenReader(new System.Drawing.Rectangle(origin, bmp.Size), settings.Ocr.Scale, auto);
                    var lines = Task.Run(() => reader.ReadCaptureAsync(bmp)).GetAwaiter().GetResult();
                    s.Parser.NoteAccents(reader.LastAccents);
                    s.QuestCounter(lines, t); s.ProcessChat(lines, t); chats++;
                }
                else
                {
                    var boxes = Task.Run(() => ScreenReader.ReadBoxesAsync(bmp, origin, 3, boost: true)).GetAwaiter().GetResult();
                    var rows = boxes.Select(l => (l.Box.Top, l.Text)).ToList();
                    if (settings.Ocr.LootIcons) for (int i = 0; i < boxes.Count; i++) rows[i] = (rows[i].Top, PopupIcons.Name(items, bmp, origin, boxes[i]).Text);
                    // each line's contrast and icon measured as the live read measures them, so rows are tracked the same way
                    s.ProcessList(rows.Select((x, i) => { var (c, h) = Session.LootRows.Measure(bmp, origin, boxes[i].Box); return new LootLine(x.Top, x.Text, c, h); }).ToList(), t); lists++;
                }
                last = t;
            }
            catch (Exception ex) { Console.Error.WriteLine("skipped a picture: " + ex.Message); }
        }
        if (last != null) s.FlushVotes(last.Value);
        var e = s.Engine; var tot = e.Totals();
        Console.WriteLine($"Read {chats} chat and {lists} loot list pictures again with {Upload.RunPayload.AppVersion}" + (auto?.TextPx is double px ? $" (chat text {px:0} px, read at {auto.Factor:0.##}x)" : "") + ":");
        Console.WriteLine($"  Kinah {tot.Kinah:N0} · kills {tot.Kills} · drops {e.Items.Values.Sum()}");
        foreach (var (id, n) in e.Items.OrderByDescending(kv => kv.Value).Take(20)) Console.WriteLine($"    {items.NameOf(id)} ×{n}");
        var counted = Path.Combine(dir, "counted.jsonl");
        if (File.Exists(counted))
        {
            var then = File.ReadLines(counted).Select(l => { using var d = System.Text.Json.JsonDocument.Parse(l); return (What: d.RootElement.GetProperty("what").GetString() ?? "", Via: d.RootElement.GetProperty("via").GetString() ?? ""); }).ToList();
            Console.WriteLine($"When the report was saved, {then.Count} pickups were counted in that minute:");
            foreach (var (what, via) in then) Console.WriteLine($"    {what}" + (via.Length > 0 ? $"   ({via})" : ""));
        }
        var notes = File.ReadAllLines(Path.Combine(CrashLog.DirOverride, "reads.log"));
        Console.WriteLine($"  reads that didn't line up: {notes.Count(n => n.Contains("couldn't line"))} · names settled by colour {s.Parser.ColourPicks}, by loot table {s.Parser.TablePicks} · guesses held {s.Parser.HeldUnlisted}");
        CrashLog.DirOverride = null;
        return 0;
    }

    /// <summary>
    /// Feeds a recorded fight (trace.log: every chat and loot list read, as the tracker saw it) through the same counting
    /// as a live run, and prints what it counted beside the game's own quest counter. A fix is measured here, on what the
    /// screen really showed, before it ships. --from/--to take local times (HH:mm) to cut the trace to one fight.
    /// </summary>
    static int Replay(Settings settings, List<string> pos, Dictionary<string, string> opts)
    {
        var path = pos.Count > 0 ? pos[0] : Path.Combine(CrashLog.Dir, "trace.log");
        if (!File.Exists(path)) { Console.Error.WriteLine($"no trace at {path}"); return 1; }
        TimeSpan? from = opts.TryGetValue("from", out var f) && TimeSpan.TryParse(f, out var ft) ? ft : null;
        TimeSpan? to = opts.TryGetValue("to", out var tt0) && TimeSpan.TryParse(tt0, out var tt) ? tt : null;
        var real = CrashLog.Dir;
        CrashLog.DirOverride = Path.Combine(Path.GetTempPath(), "kinah-replay");   // the replay's own notes, never the player's logs
        Directory.CreateDirectory(CrashLog.DirOverride);
        File.WriteAllText(Path.Combine(CrashLog.DirOverride, "reads.log"), "");
        // runs closed by an earlier replay are not this one's
        try { File.Delete(Path.Combine(CrashLog.DirOverride, "instances.jsonl")); } catch (Exception) { }
        var items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
        // --pcap a.pcapng,b.pcapng: the game's data recorded beside the trace (the tracker's packets folder), fed in at its own
        // times, so the replay counts items, Kinah and kills from it as the live tracker did (2026-11-17: bound drops lost
        // between the chat and the game's data could only be proved with both)
        var feed = new List<(DateTime At, object Ev)>();
        KinahLedger.Packets.PacketReader? reader = null;
        if (opts.TryGetValue("pcap", out var pcaps) && pcaps.Length > 0)
        {
            feed.AddRange(KinahLedger.Packets.PacketTests.Decode(pcaps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            feed = feed.OrderBy(x => x.At).ToList();
            if (feed.Count == 0) { Console.Error.WriteLine("--pcap: nothing decoded (this build has no decoder, or the recording is empty)"); return 1; }
            reader = new KinahLedger.Packets.PacketReader { FromGame = items.FromGame, NameOf = items.NameOf };
            Console.WriteLine($"Game data: {feed.Count:N0} decoded changes, {feed[0].At.ToLocalTime():HH:mm:ss} to {feed[^1].At.ToLocalTime():HH:mm:ss}.");
        }
        var s = new TrackerSession(null, settings, items, "Replay") { Packets = reader };
        if (opts.ContainsKey("enemies")) s.Engine.CreditLog = new();
        // the window's overall count, so a replay says how often it would have started over (0.10.70: how steady a day was)
        s.AllView = new SessionEngine(items);
        s.OverallRestart += _ => { var a = s.FreshAll ?? new SessionEngine(items); if (s.FreshAll == null) a.SetZone(s.Zone); s.AllView = a; };
        s.Vote = !opts.ContainsKey("novote");
        var landed = new List<(DateTime At, string What, string Where)>();
        s.Landed = (ev, where) =>
        {
            string? what = ev switch
            {
                ItemAcquired a => $"{items.NameOf(a.ItemId)} x{a.Count}" + (a.Bound ? " (bound)" : ""),
                KinahChanged { Delta: > 0 } k => $"{k.Delta:N0} Kina" + (k.Bound ? " (bound)" : ""),
                RewardReceived rr => $"{rr.Name} x{rr.Count} (reward)",
                _ => null,
            };
            if (what != null) landed.Add((ev.Time, what, where));
        };
        // the zone and reward screen reads: from the trace when it has them, else from the notes in reads.log beside it
        var records = new List<(DateTime T, string K, List<string> L)>();
        foreach (var raw in File.ReadLines(path))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                var r = doc.RootElement;
                var t = DateTime.Parse(r.GetProperty("t").GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
                records.Add((t, r.GetProperty("k").GetString() ?? "", r.GetProperty("l").EnumerateArray().Select(x => x.GetString() ?? "").ToList()));
            }
            catch (Exception ex) { Console.Error.WriteLine("skipped a trace line: " + ex.Message); }
        }
        var signals = records.Where(x => x.K is "zone" or "reward" or "header" or "market").Select(x => new ReplaySignal(x.T, x.K, x.L.FirstOrDefault() ?? "")).ToList();
        var readsPath = opts.GetValueOrDefault("reads") ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "reads.log");
        if (!opts.ContainsKey("noreads") && File.Exists(readsPath))
        {
            // reads.log fills in what the trace didn't record yet (traces before 2026-10-23 have no zone lines)
            var firstTraced = signals.Count > 0 ? signals.Min(x => x.At) : DateTime.MaxValue;
            // beside it, reads.old.log when reads.log has been turned over (not with an explicit --reads: that file stands alone)
            var olderReads = opts.ContainsKey("reads") ? null : Path.Combine(Path.GetDirectoryName(readsPath)!, "reads.old.log");
            // and the Market's openings, which traces before 0.10.12 never recorded, from the scene notes
            bool tracedMarket = signals.Any(x => x.Kind == "market");
            var fromLog = ReplaySignals.FromReadsLog(readsPath, ReplaySignals.Date(opts.GetValueOrDefault("reads-date")), olderReads).Where(x => x.At < firstTraced || (x.Kind == "market" && !tracedMarket) || x.Kind == "loading").ToList();   // loading screens: traces never record them
            signals.AddRange(fromLog.Select(x => x.Kind == "reward" ? x with { Kind = "reward-once" } : x));
            Console.WriteLine($"Zone and reward screen reads: {signals.Count(x => x.Kind == "zone")} zone changes, {signals.Count(x => x.Kind.StartsWith("reward"))} reward screens ({fromLog.Count} from {Path.GetFileName(readsPath)}).");
        }
        signals = signals.OrderBy(x => x.At).ToList();
        // --idle: the reads the live loop leaves out while idle (SceneState.Idle: nothing on screen to pick up), from the scene
        // notes in reads.log, are left out here too, each as an idle pass; a replay with and one without must count the same
        var idleWindows = new List<(DateTime From, DateTime To)>();
        if (opts.ContainsKey("idle"))
        {
            if (!File.Exists(readsPath)) { Console.Error.WriteLine($"--idle needs the scene notes in {readsPath}"); return 1; }
            idleWindows = ReplaySignals.IdleWindows(readsPath, ReplaySignals.Date(opts.GetValueOrDefault("reads-date")), opts.ContainsKey("reads") ? null : Path.Combine(Path.GetDirectoryName(readsPath)!, "reads.old.log"));
        }
        int wi = 0, idleChats = 0, idleLists = 0; var idleUsed = new HashSet<int>();
        int si = 0, headersSkipped = 0; string? zoneNow = null; string rewardNow = ""; DateTime tickAt = DateTime.MinValue, rewardUntil = DateTime.MinValue, clock = DateTime.MinValue;
        // the replay's notes carry the replayed reads' times, so they line up with the player's own reads.log
        CrashLog.Clock = () => clock == DateTime.MinValue ? DateTime.Now : clock.ToLocalTime();
        // the farming clock on the replayed reads' times too, so the farming time and the hours (--zones) are the day's
        s.Engine.FarmClock = () => clock == DateTime.MinValue ? DateTime.UtcNow : clock;
        if (reader != null) KinahLedger.Packets.PacketClock.Fixed = () => clock == DateTime.MinValue ? DateTime.UtcNow : clock;
        // the game's data up to a time, each piece drained as it came (the live loop drains on every arrival), the agreement
        // check every 2 s. Before the cut only the currencies' amounts are kept, as baselines, so the cut counts what is in it
        int fi = 0; DateTime agreedAt = DateTime.MinValue, drainedAt = DateTime.MinValue; bool fedBase = false, liveClock = opts.ContainsKey("live-clock");
        void FeedUntil(DateTime t)
        {
            if (reader == null) return;
            if (!fedBase)
            {
                fedBase = true;
                var start = t.AddSeconds(-30);
                var lastAmount = new Dictionary<KinahLedger.Packets.CurrencyKind, (DateTime At, long Amount)>();
                for (; fi < feed.Count && feed[fi].At < start; fi++)
                    if (feed[fi].Ev is KinahLedger.Packets.CurrencyChange c0) lastAmount[c0.What] = (c0.At, c0.Amount);
                    else if (feed[fi].Ev is KinahLedger.Packets.FightEvent { Kind: KinahLedger.Packets.FightKind.RankPoints } r0) lastAmount[KinahLedger.Packets.CurrencyKind.RankPoints] = (r0.At, r0.Total);
                foreach (var (k, (at0, amount)) in lastAmount) { clock = at0; reader.ReplayFeed(new KinahLedger.Packets.CurrencyChange(at0, k, 0, amount, true), at0); }
            }
            while (fi < feed.Count && feed[fi].At <= t)
            {
                var (at, ev) = feed[fi++];
                // what is held is looked at again every quarter second, as the live loop's wait does (WaitWithPacketsAsync)
                if (drainedAt != DateTime.MinValue) for (var x = drainedAt.AddMilliseconds(250); x < at && x < drainedAt.AddSeconds(30); x = x.AddMilliseconds(250)) { clock = x; s.DrainPacketsForTest(); }
                drainedAt = at;
                clock = at;
                reader.ReplayFeed(ev, at);
                s.DrainPacketsForTest();
                if ((at - agreedAt).TotalSeconds >= 2) { reader.AgreeForTest(); agreedAt = at; }
            }
            if (drainedAt != DateTime.MinValue && t > drainedAt)
            {
                for (var x = drainedAt.AddMilliseconds(250); x < t && x < drainedAt.AddSeconds(30); x = x.AddMilliseconds(250)) { clock = x; s.DrainPacketsForTest(); }
                drainedAt = t;
            }
            clock = t;
            // --live-clock: between the changes it decodes, the connection is taken as sending, as it is live (a capture sees
            // the server's messages every second); without it the game's data counts only within 15 s of a decoded change
            if (liveClock && feed.Count > 0 && t >= feed[0].At && t <= feed[^1].At) reader.AliveForReplay(t);
            s.DrainPacketsForTest();
        }
        // the live tracker reads the minimap every few seconds (3 s in an instance): the replay repeats the last zone as often
        void SignalsUntil(DateTime t)
        {
            while (true)
            {
                var nextTick = zoneNow == null ? DateTime.MaxValue : tickAt.AddSeconds(3);
                var nextSig = si < signals.Count ? signals[si].At : DateTime.MaxValue;
                var next = nextTick < nextSig ? nextTick : nextSig;
                if (next > t) return;
                if (nextTick <= nextSig)
                {
                    tickAt = nextTick; clock = nextTick;
                    s.ApplyZone(zoneNow, nextTick);
                    if (rewardNow.Length > 0) s.Target.MarkReward(nextTick, rewardNow);
                    // reads.log noted only that a reward screen opened: it is taken as open for 10 s, as a typical one stays
                    else if (nextTick <= rewardUntil) s.Target.MarkReward(nextTick, s.Target.RewardTitle);
                    s.UpdateDoing(nextTick);
                    continue;
                }
                var sg = signals[si++];
                clock = sg.At;
                switch (sg.Kind)
                {
                    case "zone": zoneNow = sg.Value; tickAt = sg.At; s.ApplyZone(sg.Value, sg.At); break;
                    case "reward": rewardNow = sg.Value; if (sg.Value.Length > 0) s.Target.MarkReward(sg.At, sg.Value); break;
                    case "reward-once": s.Target.MarkReward(sg.At, sg.Value); rewardUntil = sg.At.AddSeconds(10); break;
                    // the live loop doesn't read the header while the game's own messages told the event (HeaderFromGame)
                    case "header": if (!s.HeaderFromGame) s.EventHeaderSeen(sg.Value, sg.At); else headersSkipped++; break;
                    case "market": s.MarketSeen(sg.At); break;
                    case "loading": s.LoadingSeen(sg.At); break;
                }
            }
        }
        int chats = 0, lists = 0, backupSkipped = 0; DateTime? first = null, last = null;
        // --backup [ms]: as the live loop reads while the packets count (1.0.20): no loot list, and a chat read at most every
        // ms (TrackerSession.BackupPassMs by default), so a replay says what screen reading as the backup leaves out
        int backupMs = opts.TryGetValue("backup", out var bk) ? (int.TryParse(bk, out var bms) && bms > 0 ? bms : TrackerSession.BackupPassMs) : 0;
        if (backupMs > 0 && reader == null) { Console.Error.WriteLine("--backup needs --pcap: without the game's data the screen reads everything"); return 1; }
        DateTime chatTakenAt = DateTime.MinValue;
        foreach (var (t, k, lines) in records)
        {
            if (k is not ("chat" or "list")) continue;
            try
            {
                var local = t.ToLocalTime().TimeOfDay;
                if ((from != null && local < from) || (to != null && local > to)) continue;
                // the zone as it was when the cut begins, without the runs of the hours before it
                if (first == null) { while (si < signals.Count && signals[si].At <= t) { var sg = signals[si++]; if (sg.Kind == "zone") zoneNow = sg.Value; } if (zoneNow != null) { tickAt = t; s.ApplyZone(zoneNow, t); } }
                // a pause in the reads (the game covered, the tracker stopped): the live tracker reads the minimap afresh after it,
                // so the replay stops repeating the old zone until the next zone read it has
                if (last is { } prevT && (t - prevT).TotalSeconds > 60) zoneNow = null;
                SignalsUntil(t);
                FeedUntil(t);
                clock = t;
                first ??= t; last = t;
                while (wi < idleWindows.Count && idleWindows[wi].To < t) wi++;
                if (wi < idleWindows.Count && t >= idleWindows[wi].From)
                {
                    idleUsed.Add(wi);
                    if (k == "chat") idleChats++; else { idleLists++; s.IdlePass(t); }
                    continue;
                }
                if (backupMs > 0)
                {
                    if (s.ScreenBackup(t) && (k == "list" || (t - chatTakenAt).TotalMilliseconds < backupMs)) { backupSkipped++; continue; }
                    if (k == "chat") chatTakenAt = t;
                }
                if (k == "chat") { s.QuestCounter(lines, t); s.ProcessChat(lines, t); chats++; }
                else
                {
                    // the trace keeps list rows as "463 Kina" and "Name x2"; the list's own form is "Kina x463"
                    var rows = lines.Select((x, i) => (i * 20, System.Text.RegularExpressions.Regex.Replace(x, @"^(\d+) Kina$", "Kina x$1"))).ToList();
                    s.ProcessList(rows, t); lists++;
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("skipped a trace line: " + ex.Message); }
        }
        if (last != null) { s.FlushVotes(last.Value); SignalsUntil(last.Value.AddSeconds(ReplayTailSeconds)); }
        // the game's data to the end of the cut, then held items and the agreement check let run out
        if (last != null && reader != null)
        {
            FeedUntil(last.Value.AddSeconds(2));
            for (int i = 1; i <= 20; i++) { clock = last.Value.AddSeconds(2 + i); s.DrainPacketsForTest(); reader.AgreeForTest(); s.DrainPacketsForTest(); }
        }
        s.Instances.Close();
        var e = s.Engine; var tot = e.Totals();
        Console.WriteLine($"Replayed {chats} chat reads and {lists} loot list reads, {first?.ToLocalTime():HH:mm:ss} to {last?.ToLocalTime():HH:mm:ss}." + (backupMs > 0 ? $" As the backup ({backupMs} ms): {backupSkipped} reads left out." : ""));
        if (opts.ContainsKey("idle"))
        {
            // the stretches the cut reached: how long, and the loot list reads (one a pass) against the idle loop's pace
            var used = idleUsed.Select(i => idleWindows[i]).ToList();
            double mins = used.Sum(w => ((w.To < last ? w.To : last!.Value) - (w.From > first ? w.From : first!.Value)).TotalMinutes);
            Console.WriteLine($"  idle (--idle): {used.Count} of {idleWindows.Count} stretches in the cut, {mins / 60:0.00} h; left out {idleChats} chat and {idleLists} loot list reads ({(mins > 0 ? idleLists / mins : 0):0.0} list reads a minute there; idle passes {60000.0 / SceneState.IdlePassMs:0} a minute)");
        }
        Console.WriteLine($"  kills counted        {tot.Kills}   (evidence: {e.KillsSeen} · Kinah pickups {e.KinahDrops} · Soul Points lines {e.CurrencyLines})");
        Console.WriteLine($"  kills by kind        monsters {e.MonsterKills} · players {e.PlayerKills} · deaths {e.Deaths} · defeated lines {e.KillsDefeated} · experience lines {e.KillsXp}");
        Console.WriteLine($"  quest counter steps  {s.QuestStepsTotal}   (kills of quest enemies, counted by the game)");
        if (headersSkipped > 0) Console.WriteLine($"  event header reads left out (the game's own messages told the event): {headersSkipped}");
        Console.WriteLine($"  gathering            {tot.Nodes} attempts · {tot.Failed} failed · {tot.Plentiful} plentiful · daily-limit count +{s.GatherDayAdds}");
        Console.WriteLine($"  Kinah                {tot.Kinah:N0}");
        Console.WriteLine($"  drops                {e.Items.Values.Sum()} items · crafts kept out of drops {e.CraftedSkipped}");
        // --items: every item's count, tradeable and bound, and what was set aside as rewards (to compare two builds' replays)
        if (opts.ContainsKey("items"))
        {
            foreach (var (n, c) in e.Items.Select(kv => ("item " + items.NameOf(kv.Key), (long)kv.Value)).Concat(e.ItemsBound.Select(kv => ("bound " + items.NameOf(kv.Key), (long)kv.Value)))
                .Concat(e.RewardSnapshot().Select(kv => ("reward " + kv.Key, kv.Value))).OrderBy(x => x.Item1, StringComparer.Ordinal))
                Console.WriteLine($"    {n} = {c}");
        }
        // --landed: every pickup counted, with its time and where it landed (to diff two builds' replays pickup by pickup)
        if (opts.ContainsKey("landed")) foreach (var (at, what, where) in landed.OrderBy(x => x.At)) Console.WriteLine($"    landed {at.ToLocalTime():HH:mm:ss.f}  {what}  -> {where}");
        // --zones: each zone's farming time and its Kinah and loot an hour over it, as the window shows them
        if (opts.ContainsKey("zones"))
        {
            Console.WriteLine($"  farming time {e.Active.TotalSeconds:0} s of {(last - first)?.TotalSeconds ?? 0:0} s replayed");
            foreach (var (zn, z) in e.ZoneSnapshot().Where(kv => kv.Value.Active > 0 || kv.Value.Kinah > 0 || kv.Value.Drops > 0).OrderByDescending(kv => kv.Value.Active))
            {
                long worth = z.Items.Sum(kv => PriceBook.Price(items.NameOf(kv.Key)) is long p ? (long)Math.Round(p * kv.Value * PriceBook.SellerKeeps) : 0);
                Console.WriteLine($"    {zn,-32} farmed {z.Active,6:0.0} s  {z.Kills,3} kills  {z.Drops,3} drops  {z.Kinah:N0} Kinah + {worth:N0} loot  = {(z.Active > 0 ? (z.Kinah + worth) / (z.Active / 3600) : 0):N0}/h");
            }
        }
        Console.WriteLine($"  loot list            {s.CrossCheck.Matched} matched the chat · {s.CrossCheck.Added} added (chat missed) · {s.CrossCheck.Duplicates} chat repeats skipped");
        Console.WriteLine("  by enemy:");
        foreach (var m in e.MobSnapshot().Take(12)) Console.WriteLine($"    {m.Name,-36} {m.Kills,4} kills  {m.Kinah,9:N0} Kinah");
        // --enemies: every enemy's row (zone, kills, Kinah, drops) and every pickup's credit, to diff two builds' replays enemy by enemy
        if (opts.ContainsKey("enemies"))
        {
            Console.WriteLine($"  kills the game named: {s.GameNamedKills} of {s.GameNamedKills + s.GameUnnamedKills} monster kills");
            foreach (var m in e.MobSnapshot().OrderBy(m => m.Zone, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal))
                Console.WriteLine($"    enemy {m.Zone} | {m.Name}: {m.Kills} kills ({m.KinahDrops} Kinah pickups, {m.CurrencyLines} soul lines), {m.Kinah:N0} Kinah, {m.Crystals} crystals; drops: {string.Join(", ", m.Drops.OrderBy(d => items.NameOf(d.Key), StringComparer.Ordinal).Select(d => $"{items.NameOf(d.Key)} x{d.Value}"))}");
            foreach (var (at, what, mob) in e.CreditLog ?? new()) Console.WriteLine($"    credit {at.ToLocalTime():HH:mm:ss.f}  {what}  -> {mob ?? "nobody"}");
        }
        var notes = File.ReadAllLines(Path.Combine(CrashLog.DirOverride, "reads.log"));
        Console.WriteLine($"  reads that didn't line up: {notes.Count(n => n.Contains("couldn't line"))}");
        Console.WriteLine($"  place moves (the zone view started over): {s.PlaceMoves} · overall count started over: {notes.Count(n => n.Contains("so the overall count starts over"))} at a zone change, {notes.Count(n => n.Contains("back from a break"))} after a break");
        PrintRuns(s, items, landed, first, signals);
        if (opts.TryGetValue("notes", out var notesOut)) File.Copy(Path.Combine(CrashLog.DirOverride, "reads.log"), notesOut, true);
        CrashLog.DirOverride = null; CrashLog.Clock = null; KinahLedger.Packets.PacketClock.Fixed = null; _ = real;
        return 0;
    }

    /// <summary>
    /// enemy-kills &lt;recording.pcapng&gt;...: the player's monster kills in a recording of the game's data, by monster number,
    /// with the enemy Data/EnemyIds.cs names for it (built-in table and this PC's pairs) and the soul each kill gave; --each
    /// prints every kill ("kill HH:mm:ss.f number flags souls"), for pairing numbers with the logs' names (data/enemy-ids.txt).
    /// </summary>
    static int EnemyKills(List<string> pos, Dictionary<string, string> opts)
    {
        if (pos.Count == 0) { Console.WriteLine("enemy-kills <recording.pcapng> [more.pcapng ...] [--each]"); return 2; }
        var feed = KinahLedger.Packets.PacketTests.Decode(pos).OrderBy(x => x.At).ToList();
        if (feed.Count == 0) { Console.Error.WriteLine("nothing decoded (this build has no decoder, or the recording is empty)"); return 1; }
        var kills = new List<(DateTime At, uint Id, KinahLedger.Packets.FightFlags Flags, List<long> Souls)>();
        // --gaps: how far each Kinah rise is from the nearest kill of the player's (for SessionEngine.GameKillAfter)
        if (opts.ContainsKey("gaps"))
        {
            var ks = feed.Where(x => x.Ev is KinahLedger.Packets.FightEvent { Kind: KinahLedger.Packets.FightKind.Kill } kf && kf.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine)).Select(x => x.At).ToList();
            var gaps = new List<double>();
            foreach (var (at, ev) in feed)
                if (ev is KinahLedger.Packets.CurrencyChange { First: false, Delta: > 0 } c && c.What is KinahLedger.Packets.CurrencyKind.Kinah or KinahLedger.Packets.CurrencyKind.BoundKinah && ks.Count > 0)
                    gaps.Add(ks.Select(k => (k - c.At).TotalMilliseconds).OrderBy(Math.Abs).First());
            foreach (var g in gaps.GroupBy(g => Math.Round(g / 50) * 50).OrderBy(g => g.Key)) Console.WriteLine($"gap {g.Key,8:0} ms (kill minus Kinah): {g.Count()}");
        }
        // --pair: each Kinah rise with the player's kill it goes with by SessionEngine's rule (the last at or before it, GameKillAfter), to check a replay's credits
        if (opts.ContainsKey("pair"))
        {
            var ks = feed.Where(x => x.Ev is KinahLedger.Packets.FightEvent { Kind: KinahLedger.Packets.FightKind.Kill } kf && kf.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine)
                && !kf.Flags.HasFlag(KinahLedger.Packets.FightFlags.VictimMe) && kf.Flags.HasFlag(KinahLedger.Packets.FightFlags.VictimMonster)).Select(x => (x.At, ((KinahLedger.Packets.FightEvent)x.Ev).MonsterId)).ToList();
            foreach (var (at, ev) in feed)
                if (ev is KinahLedger.Packets.CurrencyChange { First: false, Delta: > 0 } c && c.What is KinahLedger.Packets.CurrencyKind.Kinah or KinahLedger.Packets.CurrencyKind.BoundKinah)
                {
                    var k = ks.LastOrDefault(x => (x.At - c.At).TotalSeconds <= Session.SessionEngine.GameKillAfter);
                    // and the nearest monster kill of anyone's (a party's kill pays its share in the same moment)
                    var any = feed.Where(x => x.Ev is KinahLedger.Packets.FightEvent { Kind: KinahLedger.Packets.FightKind.Kill } af && af.Flags.HasFlag(KinahLedger.Packets.FightFlags.VictimMonster) && Math.Abs((x.At - c.At).TotalSeconds) <= 1)
                        .OrderBy(x => Math.Abs((x.At - c.At).TotalMilliseconds)).Select(x => (x.At, (KinahLedger.Packets.FightEvent)x.Ev)).FirstOrDefault();
                    Console.WriteLine($"kinah {c.At.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} +{c.Delta} " + (k.At == default || (c.At - k.At).TotalSeconds > Session.SessionEngine.TargetGraceSeconds ? "no kill"
                        : $"kill {k.At.ToLocalTime():HH:mm:ss.fff} ({(k.At - c.At).TotalMilliseconds:+0;-0} ms) {k.MonsterId} {EnemyIds.Name(k.MonsterId) ?? "not known"}")
                        + (any.Item2 == null ? "" : $" · any kill {(any.At - c.At).TotalMilliseconds:+0;-0} ms {any.Item2.MonsterId} {any.Item2.Flags}"));
                }
                // an item's rise and the monster souls in the same update: a soul is its kill's, so it says whose drop came with it
                else if (ev is List<KinahLedger.Packets.ItemChange> rows && rows.Any(r => !ItemDictionary.IsMonsterSoul(r.ItemId) && (r.First || r.Delta > 0)))
                {
                    var souls = rows.Where(r => ItemDictionary.IsMonsterSoul(r.ItemId) && (r.First || r.Delta > 0)).Select(r => r.ItemId).Distinct();
                    var k = ks.LastOrDefault(x => (x.At - at).TotalSeconds <= Session.SessionEngine.GameKillAfter);
                    Console.WriteLine($"items {at.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} {string.Join(", ", rows.Where(r => !ItemDictionary.IsMonsterSoul(r.ItemId) && (r.First || r.Delta > 0)).Select(r => $"{r.ItemId}+{(r.First ? r.Total : r.Delta)}"))} · souls {string.Join(",", souls)}"
                        + (k.At == default || (at - k.At).TotalSeconds > Session.SessionEngine.TargetGraceSeconds ? "" : $" · last kill {k.At.ToLocalTime():HH:mm:ss.fff} {k.MonsterId} {EnemyIds.Name(k.MonsterId) ?? "not known"}"));
                }
        }
        for (int i = 0; i < feed.Count; i++)
        {
            if (feed[i].Ev is not KinahLedger.Packets.FightEvent { Kind: KinahLedger.Packets.FightKind.Kill } f || !f.Flags.HasFlag(KinahLedger.Packets.FightFlags.VictimMonster) || f.MonsterId == 0) continue;
            if (!f.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine) && !f.Flags.HasFlag(KinahLedger.Packets.FightFlags.NoKiller)) continue;
            // the soul that came with it: a monster soul going up in the next second and a half
            var souls = new List<long>();
            for (int j = i + 1; j < feed.Count && (feed[j].At - f.At).TotalSeconds <= 1.5; j++)
                if (feed[j].Ev is List<KinahLedger.Packets.ItemChange> rows)
                    souls.AddRange(rows.Where(r => ItemDictionary.IsMonsterSoul(r.ItemId) && (r.First || r.Delta > 0)).Select(r => r.ItemId));
            kills.Add((f.At, f.MonsterId, f.Flags, souls.Distinct().ToList()));
            if (opts.ContainsKey("each")) Console.WriteLine($"kill {f.At.ToLocalTime():yyyy-MM-dd HH:mm:ss.f} {f.MonsterId} {(f.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine) ? "mine" : "nokiller")} {string.Join(",", souls.Distinct())}");
        }
        foreach (var g in kills.GroupBy(k => k.Id).OrderByDescending(g => g.Count()))
            Console.WriteLine($"monster {g.Key}: {g.Count()} kills ({g.Count(k => k.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine))} named the player) · {EnemyIds.Name(g.Key) ?? "not known"} · souls {string.Join(",", g.SelectMany(k => k.Souls).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => $"{x.Key}x{x.Count()}"))}");
        int mine = kills.Count(k => k.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine));
        int named = kills.Count(k => k.Flags.HasFlag(KinahLedger.Packets.FightFlags.Mine) && EnemyIds.Name(k.Id) != null);
        Console.WriteLine($"{kills.Count} monster kills ({mine} named the player), {kills.Select(k => k.Id).Distinct().Count()} monster numbers; the player's kills named: {named} of {mine}");
        return 0;
    }

    /// <summary>A replay's tail: how long after the last read the zone keeps being read, so a run left at the end closes as it would live.</summary>
    const double ReplayTailSeconds = 60;

    /// <summary>
    /// The expedition and event runs the replay counted, each with what it holds, and every pickup counted from a minute
    /// before an instance was entered to two minutes after it was left, with where it landed: a drop of the run that
    /// landed in farming (or the other way round) shows here.
    /// </summary>
    static void PrintRuns(TrackerSession s, ItemDictionary items, List<(DateTime At, string What, string Where)> landed, DateTime? first, List<ReplaySignal> signals)
    {
        var runs = s.Instances.Snapshot().Where(r => first == null || r.Start >= first.Value.AddMinutes(-1)).ToList();
        Console.WriteLine($"  runs kept: {runs.Count}");
        foreach (var r in runs)
        {
            var what = r.Items.Select(kv => (Name: items.NameOf(kv.Key), N: kv.Value)).Concat(r.BoundItems.Select(kv => (Name: items.NameOf(kv.Key) + " (bound)", N: kv.Value)))
                .OrderBy(x => x.Name).Select(x => $"{x.Name} x{x.N}");
            Console.WriteLine($"    {r.Kind} · {RunLabel(r)}  {r.Start.ToLocalTime():HH:mm:ss}–{r.LastLoot?.ToLocalTime():HH:mm:ss}  {(r.Seconds >= 3600 ? TimeSpan.FromSeconds(r.Seconds).ToString(@"h\:mm\:ss") : TimeSpan.FromSeconds(r.Seconds).ToString(@"m\:ss"))}  {r.Kinah:N0} Kinah · {r.Items.Values.Sum() + r.Bound} items");
            Console.WriteLine($"        {string.Join(", ", what)}");
            if (r.Witnesses.Length > 0 || r.Ended.Length > 0) Console.WriteLine($"        seen by: {r.Witnesses} · closed: {r.Ended}");
        }
        // the instance windows, from the zone reads: entered, left
        var windows = new List<(DateTime In, DateTime Out, string Zone)>();
        DateTime? enteredAt = null; string inZone = "";
        foreach (var sg in signals.Where(x => x.Kind == "zone"))
        {
            bool inst = KinahLedger.Ocr.ZoneLocator.KindOf(sg.Value) is { } k && k != KinahLedger.Ocr.ZoneLocator.Ignored;
            if (inst && enteredAt == null) { enteredAt = sg.At; inZone = sg.Value; }
            else if (!inst && sg.Value != SessionEngine.UnknownZone && enteredAt != null) { windows.Add((enteredAt.Value, sg.At, inZone)); enteredAt = null; }
        }
        if (enteredAt != null) windows.Add((enteredAt.Value, DateTime.MaxValue, inZone));
        foreach (var w in windows)
        {
            var near = landed.Where(x => x.At >= w.In.AddSeconds(-60) && (w.Out == DateTime.MaxValue || x.At <= w.Out.AddSeconds(120))).ToList();
            if (near.Count == 0) continue;
            Console.WriteLine($"  in and around {KinahLedger.Ocr.ZoneLocator.RunName(w.Zone)} ({w.In.ToLocalTime():HH:mm:ss} to {(w.Out == DateTime.MaxValue ? "the end" : w.Out.ToLocalTime().ToString("HH:mm:ss"))}):");
            foreach (var x in near) Console.WriteLine($"    {x.At.ToLocalTime():HH:mm:ss}  {x.What,-40} -> {x.Where}");
        }
    }

    static string RunLabel(InstanceRun r) => r.Label;


    /// <summary>
    /// The replay test bank (Session/ReplayBank.cs): `replay-bank <dir>` runs every case and fails on a miscount (the
    /// release workflow runs it before publishing); `--record <case>` writes what this version counts into that case;
    /// `--seed` writes the generated cases into <dir>.
    /// </summary>
    static int ReplayBankCmd(Settings settings, List<string> pos, Dictionary<string, string> opts)
    {
        var dir = pos.FirstOrDefault() ?? Path.Combine("..", "tests", "replays");
        if (opts.ContainsKey("seed-full")) { Console.WriteLine($"wrote {Session.ReplayBank.SeedFullFrames(dir)} whole-window crafting pictures to {Path.GetFullPath(dir)}"); return 0; }
        if (opts.ContainsKey("seed")) { Directory.CreateDirectory(dir); foreach (var c in Session.ReplayBank.Seed(dir)) Console.WriteLine($"wrote {c}"); return 0; }
        if (!Directory.Exists(dir)) { Console.Error.WriteLine($"no replay bank at {Path.GetFullPath(dir)}"); return 1; }
        var results = Session.ReplayBank.Run(dir, settings, opts.GetValueOrDefault("record"));
        foreach (var r in results) Console.WriteLine($"{r.Status,-9} {r.Case}  {r.Detail}");
        int failed = results.Count(r => r.Status == "FAIL");
        // the chat's vote, first read to counted (the loot list showing the same pickup lets a line count on its first read)
        static string Lat(List<double> l, int fast) { var s = l.OrderBy(x => x).ToList(); return s.Count == 0 ? "no loot lines" : $"{s.Count} loot lines, mean {s.Average():0.00} s, median {s[s.Count / 2]:0.00} s, max {s[^1]:0.00} s, {fast} on their first read by the loot list"; }
        Console.WriteLine("chat vote, first read to counted: " + Lat(Session.ReplayBank.ChatLatencies, Session.ReplayBank.ChatFast));
        if (opts.ContainsKey("latency"))
        {
            // the same bank with the loot list's agreement off, for the before-and-after (the counts must not change)
            var keepOut = Console.Out;
            Console.SetOut(TextWriter.Null);
            List<Session.ReplayBank.Result> off;
            try { off = Session.ReplayBank.Run(dir, settings, fastChat: false); }
            finally { Console.SetOut(keepOut); }
            Console.WriteLine("...with it off: " + Lat(Session.ReplayBank.ChatLatencies, Session.ReplayBank.ChatFast));
            int same = results.Zip(off).Count(p => p.First.Case == p.Second.Case && p.First.Status == p.Second.Status && p.First.Detail == p.Second.Detail);
            Console.WriteLine($"...counts the same with it off: {same}/{results.Count}");
        }
        Console.WriteLine($"replay bank: {results.Count(r => r.Status == "pass")} passed, {failed} failed, {results.Count(r => r.Status == "pending")} pending, {results.Count(r => r.Status == "skipped")} skipped" + (Session.ReplayBank.OcrAvailable() ? "" : " (no text recognition here)"));
        return failed > 0 || results.Count == 0 ? 1 : 0;
    }

    /// <summary>
    /// `replay-event-shots`: every run not sent because its rewards were not read (parked, or kept from before parking
    /// existed), started since --since (a week back by default, as long as reward pictures are kept), read again from its
    /// kept event-rewards pictures through the bank's own feeding (EventShotRecovery). Prints what each reads; with --send,
    /// a run now read goes up through the normal sender and is marked sent in instances.jsonl. Without --send nothing is
    /// written to the folder (the reading's notes go to a temp log).
    /// </summary>
    static int ReplayEventShots(Settings settings, Dictionary<string, string> opts)
    {
        var dir = opts.GetValueOrDefault("dir") is { Length: > 0 } d0 && d0 != "true" ? Path.GetFullPath(d0) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinahLedger");
        bool send = opts.ContainsKey("send"), verbose = opts.ContainsKey("verbose");
        var since = opts.GetValueOrDefault("since") is { } sv && DateTime.TryParse(sv, null, System.Globalization.DateTimeStyles.AssumeLocal, out var sd) ? sd.ToUniversalTime() : DateTime.UtcNow.AddDays(-7);
        if (!File.Exists(Path.Combine(dir, "instances.jsonl"))) { Console.Error.WriteLine($"no instances.jsonl in {dir}"); return 1; }
        var shots = Path.Combine(dir, "reward-shots");
        CrashLog.DirOverride = dir;
        var log = new InstanceLog();
        // only a send writes to the folder; a look leaves it as it was
        if (!send) { CrashLog.DirOverride = Path.Combine(Path.GetTempPath(), "KinahLedger-replay-event-shots"); Directory.CreateDirectory(CrashLog.DirOverride); }
        var items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
        var runs = log.Unsent(since);
        Console.WriteLine($"{runs.Count} run(s) not sent since {since.ToLocalTime():yyyy-MM-dd HH:mm} ({log.Parked.Count} parked), from {dir}" + (send ? "" : "; printing only (--send uploads)"));
        string region = "", server = "";
        if (send)
        {
            Update.RemoteConfig.Current = Update.RemoteConfig.LoadKept();
            var prefs = UserPrefs.Load();
            region = prefs.Region.Length > 0 ? prefs.Region : settings.Region; server = prefs.Server;
            RunPayload.Gear = GearScore.Payload(prefs.GearScore);
            if (!settings.Upload.Enabled || string.IsNullOrWhiteSpace(settings.Upload.Endpoint)) { Console.Error.WriteLine("sharing is off in settings.json: nothing can be sent"); return 1; }
            if (!Update.RemoteConfig.Current.RunSync) Console.WriteLine("note: the site's config doesn't take runs on their own (run sync off); sending anyway");
        }
        // the server the window keeps, for gear twins settled by the faction (Data/GearFactions.cs), whether or not this sends
        var looked = server.Length > 0 ? server : UserPrefs.Load().Server;
        int read = 0, sent = 0;
        foreach (var run in runs)
        {
            var names = run.Pictures.Count > 0 ? run.Pictures : EventShotRecovery.PicturesFor(run, shots);
            Console.WriteLine($"\n{run.Label} {run.Start.ToLocalTime():yyyy-MM-dd HH:mm:ss}, {TimeSpan.FromSeconds(run.Seconds):m\\:ss}, ended \"{run.Ended}\"{(run.Unsent ? ", parked" : "")}: {names.Count} event-rewards picture(s) kept");
            if (run.Kind != "Event" || names.Count == 0) { Console.WriteLine("  no event-card pictures to read: left as it is"); continue; }
            Console.WriteLine("  " + string.Join(", ", names));
            var res = EventShotRecovery.ReadKeptAsync(run, settings, items, shots, verbose ? Console.WriteLine : null, looked).GetAwaiter().GetResult();
            foreach (var (ci, rec, sl, more) in res.Cards)
                Console.WriteLine($"  card {ci + 1}: " + (!rec ? "not received" : $"{sl.Count} slot(s){(more ? ", its list may run on" : "")}: " + string.Join(" | ", sl.Select(x => $"{TrackerSession.SlotName(items, x) ?? "?"} x{(x.Count > 0 ? x.Count.ToString() : "?")}"))));
            if (!res.Read) { Console.WriteLine($"  not read from {res.Pictures} picture(s): {(res.Cards.Count == 0 ? "no face-up card screen recognised" : "nothing filed")}"); continue; }
            read++;
            var top = res.Run.Items.Concat(res.Run.BoundItems).GroupBy(kv => items.NameOf(kv.Key).Replace(" (Bound)", "")).Select(g => (Name: g.Key, N: g.Sum(kv => kv.Value))).OrderByDescending(x => x.N);
            Console.WriteLine($"  read: {res.Slots} slot(s), {res.Named} named, {res.Unknown} not read, {res.AbyssPoints:N0} Abyss Points, Kinah {(res.Run.KinahNotRead ? "not read" : res.Run.Kinah.ToString("N0"))}");
            Console.WriteLine("  items: " + string.Join(", ", top.Select(x => $"{x.Name} {x.N:N0}")));
            if (!send) continue;
            run.TakeRewardsFrom(res.Run); run.Pictures = names; run.Retried = true;
            var pay = InstanceRunPayload.From(new[] { run }, id => items.KeyOf(id), id => ReportedDrops.Has(items.NameOf(id)));
            if (pay == null) { log.Park(run, names); Console.WriteLine($"  not sendable ({(run.KinahUnknown ? "its Kinah still isn't known" : "no listed area, or too short or long")}): kept, parked"); continue; }
            bool ok = Uploader.SendAsync(RunPayload.RunsOnly(region, server, items, pay), settings.Upload).GetAwaiter().GetResult();
            if (ok) { log.SentLater(run, DateTime.UtcNow); sent++; Console.WriteLine($"  sent to {settings.Upload.Endpoint} as {ServerKeys.Build(region, server)}; marked sent"); CrashLog.Note($"run sent late: {run.Label} {run.Start.ToLocalTime():HH:mm:ss}, read again from {names.Count} kept picture(s)"); }
            else { log.Park(run, names); log.Save(run); Console.WriteLine($"  not sent: {Uploader.LastError}; kept with what was read, parked"); }
        }
        Console.WriteLine($"\nreplay-event-shots: {runs.Count} run(s), {read} read from their pictures" + (send ? $", {sent} sent" : ""));
        return 0;
    }

    /// <summary>
    /// A run whose rewards were not read is never lost (2026-10-24): parked with a log line and a tally, kept across a save
    /// and a load, and read again from its event card pictures (the bank's Hidden Lugi 13:06 case) into the run.
    /// </summary>
    static bool UnsentRunsTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nRuns whose rewards were not read: parked, kept, recovered (2026-10-24):");
        var keepDir = CrashLog.DirOverride;
        var dir = Path.Combine(Path.GetTempPath(), "kl-unsent-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = dir;
        try
        {
            var t0 = new DateTime(2026, 10, 24, 17, 2, 8, DateTimeKind.Utc);
            var s = new TrackerSession(null, settings, items, "Test");
            s.Engine.SetZone("Hidden Lugi"); s.Instances.Zone("Hidden Lugi", t0);
            s.Instances.Loot(new ItemAcquired(t0.AddMinutes(5), items.IdOf("Odyle"), 6, false), 3);
            s.Instances.Close();
            var run = s.Instances.Snapshot().Single();
            Check("an event closed with no reward picture: rewards not read", $"{run.RewardsNotRead} {run.ChatItemsSetAside}", "True 6");
            Check("...and the payload leaves it out", $"{InstanceRunPayload.From(new[] { run }, id => id.ToString())?.Count ?? 0}", "0");
            // the game's gathering day rolls at midnight Pacific (the daily limit of 1,000 a server, patch notes 2026-10-28)
            Check("the game's day: 07:59 UTC on 4 Nov is still the 3rd in Pacific time", Session.GatherDay.DayKeyOf(new DateTime(2026, 11, 4, 7, 59, 0, DateTimeKind.Utc)), "2026-11-03");
            Check("...and 08:00 UTC is the 4th", Session.GatherDay.DayKeyOf(new DateTime(2026, 11, 4, 8, 0, 0, DateTimeKind.Utc)), "2026-11-04");
            Check("...in October, with daylight saving, the roll is an hour earlier", Session.GatherDay.DayKeyOf(new DateTime(2026, 10, 28, 6, 59, 0, DateTimeKind.Utc)) + " " + Session.GatherDay.DayKeyOf(new DateTime(2026, 10, 28, 7, 0, 0, DateTimeKind.Utc)), "2026-10-27 2026-10-28");
            var gdPath = Path.Combine(Path.GetTempPath(), "kl-gathers-test-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var gd0 = new DateTime(2026, 11, 4, 9, 0, 0, DateTimeKind.Utc);
                Session.GatherDay.Add("Siel (Elyos)", gd0, gdPath); Session.GatherDay.Add("Siel (Elyos)", gd0.AddMinutes(1), gdPath); Session.GatherDay.Add("Israphel (Asmodian)", gd0, gdPath);
                Check("gathers are counted per server", $"{Session.GatherDay.Count("Siel (Elyos)", gd0, gdPath)} {Session.GatherDay.Count("Israphel (Asmodian)", gd0, gdPath)} {Session.GatherDay.Count("Other", gd0, gdPath)}", "2 1 0");
                Check("a restart keeps the day's count", Session.GatherDay.Count("Siel (Elyos)", gd0.AddHours(5), gdPath).ToString(), "2");
                Check("the line says how many of 1,000 and when it resets", Session.GatherDay.Line("Siel (Elyos)", gd0, gdPath).StartsWith("2 of 1,000 gathers today · resets 00:00 Pacific (") ? "ok" : Session.GatherDay.Line("Siel (Elyos)", gd0, gdPath), "ok");
                Check("...and is empty with no gathers", Session.GatherDay.Line("Other", gd0, gdPath), "");
                Check("at midnight Pacific the count starts fresh", Session.GatherDay.Count("Siel (Elyos)", new DateTime(2026, 11, 5, 8, 0, 0, DateTimeKind.Utc), gdPath).ToString(), "0");
                Check("...and the new day counts from one", Session.GatherDay.Add("Siel (Elyos)", new DateTime(2026, 11, 5, 8, 0, 0, DateTimeKind.Utc), gdPath).ToString(), "1");
                for (int i = 0; i < 899; i++) Session.GatherDay.Add("Siel (Elyos)", gd0.AddDays(1), gdPath);
                var gd1 = gd0.AddDays(1);
                Check("900 gathers say so once", (Session.GatherDay.Warning("Siel (Elyos)", gd1, gdPath) ?? "none") + " | " + (Session.GatherDay.Warning("Siel (Elyos)", gd1, gdPath) ?? "none"), "900 of 1,000 gathers today: 100 left before the game's daily limit | none");
                for (int i = 0; i < 100; i++) Session.GatherDay.Add("Siel (Elyos)", gd1, gdPath);
                Check("1,000 gathers say the limit is reached, once", (Session.GatherDay.Warning("Siel (Elyos)", gd1, gdPath) ?? "none") + " | " + (Session.GatherDay.Warning("Siel (Elyos)", gd1, gdPath) ?? "none"), "Daily gathering limit reached (1,000 a server): gathers fail until 00:00 Pacific | none");
            }
            finally { try { File.Delete(gdPath); } catch { } }
            var trueDragon = RecipeBook.Outputs.FirstOrDefault(o => o.Contains("True Dragon", StringComparison.OrdinalIgnoreCase) && RecipeBook.ForOutput(o)?.SuccessRate is < 1) ?? "";
            Check("a True Dragon gear recipe below 100% gets the safe-recipe note", Session.CraftLedger.SafeRecipeNote(trueDragon).StartsWith("A safe recipe for this gear exists since Nov 4") ? "note" : "none (" + trueDragon + ")", "note");
            Check("...a Star Dragon one too", Session.CraftLedger.SafeRecipeNote("Star Dragon Lord Longsword").Length > 0 ? "note" : "none", "note");
            Check("...a food recipe gets none", Session.CraftLedger.SafeRecipeNote("Artisan's Steamed Cypri"), "");
            long before = Accuracy.Get("runs_unsent");
            // first pass: an event run waits in the queue for its one read again from its pictures
            var send1 = s.KeepUnread(s.Instances.TakeUnshared(t0));
            Check("first pass: nothing sent, the event waits for its retry", $"{send1.Count} queued {s.Instances.UnsharedCount} parked {s.Instances.Parked.Count}", "0 queued 1 parked 0");
            run.Retried = true;   // the retry found no pictures
            var send2 = s.KeepUnread(s.Instances.TakeUnshared(t0));
            var logText = File.ReadAllText(CrashLog.ReadsPath);
            string line = $"run not sent: Hidden Lugi (Shugo Festival) {t0.ToLocalTime():HH:mm:ss}: rewards not read (kept; 0 picture(s) saved)";
            Check("after it: parked, out of the queue", $"{send2.Count} queued {s.Instances.UnsharedCount} parked {s.Instances.Parked.Count}", "0 queued 0 parked 1");
            Check("one log line says so", logText.Contains(line) ? "logged" : logText.Split('\n').LastOrDefault(l => l.Contains("not sent")) ?? "no line", "logged");
            Check("runs_unsent tallied", $"{Accuracy.Get("runs_unsent") - before}", "1");
            s.KeepUnread(new List<InstanceRun> { run });
            Check("parked once, never twice", $"{s.Instances.Parked.Count} {Accuracy.Get("runs_unsent") - before}", "1 1");
            // an expedition read nowhere is parked at once: there are no cards to read again
            var ex = new InstanceRun { Zone = "Urugugu Canyon", Kind = "Expedition", Start = t0.AddHours(1), LastLoot = t0.AddHours(1).AddMinutes(7), RewardsNotRead = true };
            s.KeepUnread(new List<InstanceRun> { ex });
            Check("an expedition not read is parked at once", $"{s.Instances.Parked.Count} {ex.Unsent}", "2 True");
            // the parked list is in instances.jsonl: one line per run, rewritten in place, and back after a load
            var file = Path.Combine(dir, "instances.jsonl");
            var loaded = new InstanceLog();
            Check("instances.jsonl: one line per run, the flag in it", $"{File.ReadAllLines(file).Length} {File.ReadAllText(file).Contains("\"Unsent\":true")}", "2 True");
            Check("the parked list survives a save and a load", string.Join(" | ", loaded.Parked.Select(r => $"{r.Label} {r.Start:HH:mm:ss} {r.Unsent}")), $"Hidden Lugi (Shugo Festival) 17:02:08 True | Urugugu Canyon 18:02:08 True");
            Check("...and is not retried every tick", $"{loaded.ToRetry(DateTime.MinValue).Count} {loaded.UnsharedCount}", "0 0");
            Check("replay-event-shots finds both", $"{loaded.Unsent(t0.AddMinutes(-1)).Count}", "2");

            // recovery: the bank's Hidden Lugi 13:06 pictures read into a parked run through the bank's own feeding
            string? bank = null;
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
                for (var d = new DirectoryInfo(start); d != null && bank == null; d = d.Parent)
                    if (Directory.Exists(Path.Combine(d.FullName, "tracker", "tests", "replays"))) bank = Path.Combine(d.FullName, "tracker", "tests", "replays");
            var caseDir = bank == null ? null : Path.Combine(bank, "event-2026-10-24-hidden-lugi-1306");
            if (caseDir == null || !Directory.Exists(caseDir) || !ReplayBank.OcrAvailable()) Console.WriteLine("  (recovery: the bank's event case or text recognition isn't here; the replay-bank step reads the same pictures)");
            else
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(caseDir, "case.json")))!;
                var pics = (node["frames"] as System.Text.Json.Nodes.JsonArray)!.Select(f => (Path: Path.Combine(caseDir, f!["f"]!.GetValue<string>()),
                    T: DateTime.Parse(f["t"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime())).ToList();
                var parked = loaded.Parked[0];
                parked.LastLoot = new DateTime(2026, 10, 24, 17, 7, 59, DateTimeKind.Utc);
                var res = EventShotRecovery.ReadAsync(parked, pics, settings, items).GetAwaiter().GetResult();
                Check("recovery: the four pictures read as the bank reads them", $"{res.Pictures} pictures, {res.Slots} slots, {res.AbyssPoints:N0} Abyss Points", "4 pictures, 45 slots, 2,080 Abyss Points");
                Check("...filed into the run as the live path files them", $"{res.Read} {res.Run.FromPicture} {res.Run.RewardsNotRead} {res.Run.Items.Values.Sum() + res.Run.BoundItems.Values.Sum()}", "True True False 5487");
                Check("...the run itself untouched until the caller takes it", $"{parked.FromPicture} {parked.Items.Count}", "False 0");
                parked.TakeRewardsFrom(res.Run);
                Check("taken: the run is sendable, its times kept", $"{InstanceRunPayload.From(new[] { parked }, id => id.ToString())?.Count ?? 0} {parked.LastLoot:HH:mm:ss}", "1 17:07:59");
                loaded.SentLater(parked, DateTime.UtcNow);
                var again = new InstanceLog();
                Check("sent: off the parked list, still kept, never offered again", $"{again.Parked.Count} {again.Snapshot().Count} {again.Unsent(t0.AddMinutes(-1)).Count}", "1 2 1");
            }

            // a partly read event run (2026-10-24 16:02 Hidden Lugi: cards read, 5 slots not): sent with its flag and its unknown
            // pieces, counted with what was read, never parked; it waits once for its read again from its pictures, which replaces the
            // live read only when it reads more
            var ps = new TrackerSession(null, settings, items, "Test");
            var pr = new InstanceRun { Zone = "Shugo Festival", Kind = "Event", Event = "Hidden Lugi", Family = "Shugo Festival", Start = t0.AddHours(2), LastLoot = t0.AddHours(2).AddMinutes(4),
                FromPicture = true, PartlyRead = true, SlotsUnread = 5, UnknownGear = 9, UnknownItems = 4, PictureSlots = 46, GearNotes = { "Legend gear, one of Elder Gloves / Relic Collector Gloves" } };
            pr.Items[items.IdOf("Abyss Points")] = 2120; pr.Items[items.IdOf("Enhance Stone")] = 3200; pr.Items[items.IdOf("Odyle")] = 7; pr.BoundItems[items.IdOf("Soul Codex (Bound)")] = 3;
            Check("partly read: its own flag, not rewards or Kinah not read; counted with what was read", $"{pr.PartlyRead} {pr.RewardsNotRead} {pr.KinahUnknown} {pr.OutOfAverages}", "True False False False");
            var pp = InstanceRunPayload.From(new[] { pr }, id => items.KeyOf(id));
            Check("...the payload keeps it and carries the flag, the slots not read, the unknown pieces and what the gear may be",
                pp == null ? "dropped" : System.Text.Json.JsonSerializer.Serialize(new { pp[0].partly_read, pp[0].not_read, pp[0].unknown, pp[0].notes }),
                "{\"partly_read\":true,\"not_read\":5,\"unknown\":{\"Unknown item\":4,\"Unknown gear\":9},\"notes\":[\"Legend gear, one of Elder Gloves / Relic Collector Gloves\"]}");
            Check("...a run read in full carries none of it", System.Text.Json.JsonSerializer.Serialize(InstanceRunPayload.From(new[] { new InstanceRun { Zone = "Shugo Festival", Kind = "Event", Start = t0, LastLoot = t0.AddMinutes(4), FromPicture = true, Items = { [items.IdOf("Odyle")] = 2 } } }, id => items.KeyOf(id))![0]).Contains("partly") ? "flagged" : "plain", "plain");
            bool Cur(long id) => items.Get(id)?.Category == "Currency";
            Check("pieces: currencies are amounts, never pieces; unknown gear counts as gear", $"{pr.Pieces(items.IsGear, Cur, withUnknown: true)} · currencies {string.Join(", ", pr.Currencies(Cur).OrderBy(kv => items.NameOf(kv.Key)).Select(kv => $"{items.NameOf(kv.Key)} {kv.Value}"))} · as before {pr.Pieces(items.IsGear)}",
                "(9, 2) · currencies Abyss Points 2120, Enhance Stone 3200 · as before (0, 4)");
            var w1 = ps.KeepUnread(new List<InstanceRun> { pr });
            Check("...first pass: it waits for its read again from its pictures, not parked", $"{w1.Count} queued {ps.Instances.Queued(pr)} parked {pr.Unsent}", "0 queued True parked False");
            pr.Retried = true;
            var w2 = ps.KeepUnread(ps.Instances.TakeUnshared(t0));
            Check("...after it: sent", $"{w2.Count(r => r == pr)} parked {pr.Unsent}", "1 parked False");
            var fewer = pr.Clone(); fewer.PictureSlots = 40; fewer.SlotsUnread = 2;
            var more = pr.Clone(); more.PictureSlots = 48; more.SlotsUnread = 1; more.PartlyRead = true; more.UnknownGear = 10;
            var keep = pr.Clone();
            Check("a read again from the pictures replaces a partly read run only when it reads more slots",
                $"{TrackerSession.TakeReread(keep, fewer)} {keep.PictureSlots} · {TrackerSession.TakeReread(keep, more)} {keep.PictureSlots} {keep.SlotsUnread} {keep.UnknownGear}", "False 46 · True 48 1 10");
            // 2026-10-30 11:04 Defend Shugo Merchants: the live read had card 5 received (mid-flip), 54 slots; the pictures' read
            // had it gold, 40 slots. Other cards received: the pictures' read is taken though it has fewer slots
            var live = pr.Clone(); live.PictureSlots = 54; live.SlotsUnread = 33; live.CardsReceived = "2,3,4,5";
            var fromPics = pr.Clone(); fromPics.PictureSlots = 40; fromPics.SlotsUnread = 5; fromPics.CardsReceived = "2,3,4";
            var same = pr.Clone(); same.PictureSlots = 40; same.SlotsUnread = 5; same.CardsReceived = "2,3,4,5";
            var live2 = live.Clone();
            Check("...and replaces it with fewer slots when the two saw other cards received; with the same cards, more slots still win",
                $"{TrackerSession.TakeReread(live, fromPics)} {live.PictureSlots} {live.CardsReceived} · {TrackerSession.TakeReread(live2, same)} {live2.PictureSlots}", "True 40 2,3,4 · False 54");
        }
        finally { CrashLog.DirOverride = keepDir; try { Directory.Delete(dir, true); } catch (Exception) { } }
        return ok;
    }

    /// <summary>Renders the window (and the panel) off-screen to PNG files, so the layout can be reviewed without a desktop session.</summary>
    static int UiShot(Settings s, Dictionary<string, string> o, List<string> pos)
    {
        var dir = pos.Count > 0 ? pos[0] : ".";
        if (o.ContainsKey("options")) { WpfApp.ShotOptions(s, dir, o.GetValueOrDefault("skin")); Console.WriteLine($"wrote {Path.GetFullPath(dir)}"); return 0; }
        if (o.TryGetValue("parser", out var parserState)) return WpfApp.ShotParser(s, dir, parserState, o.GetValueOrDefault("skin"));   // Ui/WpfApp.Parser.cs
        if (o.ContainsKey("inventory")) { WpfApp.ShotInventory(s, dir, o.GetValueOrDefault("skin")); Console.WriteLine($"wrote {Path.GetFullPath(dir)}"); return 0; }
        if (o.ContainsKey("timers-page")) { WpfApp.ShotTimersPage(s, dir, o.GetValueOrDefault("skin")); Console.WriteLine($"wrote {Path.GetFullPath(dir)}"); return 0; }
        if (o.ContainsKey("bosses") || o.ContainsKey("timers")) { WpfApp.ShotBosses(s, dir, o.GetValueOrDefault("skin")); Console.WriteLine($"wrote {Path.GetFullPath(dir)}"); return 0; }
        if (o.ContainsKey("recap")) { WpfApp.ShotRecap(s, dir, o.GetValueOrDefault("skin")); Console.WriteLine($"wrote {Path.GetFullPath(dir)}"); return 0; }
        if (o.ContainsKey("npcap")) return WpfApp.ShotNpcap(s, dir);   // what keeps the DPS meter off, every case and place (Ui/WpfApp.Npcap.cs); KL_LANG for ko, zh-TW
        if (o.ContainsKey("simplify")) return WpfApp.ShotSimplify(s, dir);   // the Parser page's copy buttons, Settings › DPS meter, the Overlays menu (Ui/WpfApp.SettingsSimplify.cs); KL_LANG for ko, zh-TW
        if (o.ContainsKey("popouts")) return WpfApp.ShotPopOuts(s, dir);   // the DPS meter and Applicants pop-out windows, sizes, skins, three languages (Ui/WpfApp.PopOuts.cs)
        if (o.ContainsKey("resize")) return WpfApp.ShotResize(s, dir);   // the main window dragged and zoomed on Farm, Parser and Runs (Ui/WpfApp.Resize.cs)
        if (o.ContainsKey("companion")) return WpfApp.ShotCompanion(s, dir);   // the companion: moods, every reaction in every theme at 1x/2x/110%, frame by frame, ko + zh-TW (Ui/WpfApp.Companion.cs)
        if (o.ContainsKey("applicants")) return WpfApp.ShotApplicants(s, dir);   // the Applicants window, every theme, 1/4/10 waiting, three languages (Ui/WpfApp.Applicants.cs)
        // the review loop's states (tools/ui-review.md): one state, or the sweep over every state file
        var statesDir = Ui.UiState.FindDir(o.GetValueOrDefault("states-dir"));
        if (o.TryGetValue("sweep", out var sweep))
        {
            if (statesDir == null) { Console.WriteLine("states folder not found (tracker/tests/ui/states); pass --states-dir <folder>"); return 2; }
            return WpfApp.Sweep(s, dir, sweep == "true" ? "events" : sweep.ToLowerInvariant(), statesDir, o.GetValueOrDefault("skin"));
        }
        Ui.UiState? state = null;
        if (o.TryGetValue("state", out var stateName))
        {
            var f = Path.Combine(statesDir ?? ".", stateName + ".json");
            if (!File.Exists(f)) { Console.WriteLine($"no state file {f}"); return 2; }
            state = Ui.UiState.Load(f);
            KinahLedger.Data.PriceBook.PathOverride = Path.Combine(Path.GetTempPath(), "KinahLedger-state-runs", "prices.json");   // the state's prices, never this PC's
            KinahLedger.Data.PriceBook.Reset();
        }
        // Week wrapped and Day wrapped (Ui/MainWindow.Wrapped.cs): the recap sheet, over the sample or a state
        if (o.TryGetValue("wrapped", out var wrapped)) return WpfApp.ShotWrapped(s, dir, wrapped.ToLowerInvariant(), state, o.GetValueOrDefault("skin"));
        var kind = o.ContainsKey("market") ? "Market" : o.ContainsKey("crafting") ? (o.ContainsKey("empty") ? "CraftingEmpty" : o.ContainsKey("upgrades") ? "CraftingUpgrades" : "Crafting") : o.ContainsKey("events") ? "Events" : o.ContainsKey("quests") ? "Quests" : o.ContainsKey("pets") ? "Pets" : o.ContainsKey("gathering") ? "Gathering" : o.ContainsKey("mixed") ? "Mixed" : o.ContainsKey("abyss") ? "Abyss" : "Open world";
        var problems = WpfApp.Shot(s, dir, o.ContainsKey("demo") || state != null, kind, o.ContainsKey("compact"), o.ContainsKey("welcome"), o.GetValueOrDefault("skin"), o.ContainsKey("full"), o.ContainsKey("tall") || state != null, o.ContainsKey("mine"), state);
        Console.WriteLine($"wrote {Path.GetFullPath(dir)}");
        if (problems.Count > 0) { Console.WriteLine("figures check: " + string.Join(" | ", problems)); return 1; }
        return 0;
    }

    /// <summary>Feeds typical chat lines (including recognition slips) through the parser and the new-line tracker.</summary>
    static int ParseTest(Settings s)
    {
        // the test's made-up lines and notes go to a scratch log, never the player's reads.log
        CrashLog.DirOverride = TestTemp.Path("KinahLedger-parse-test");
        var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
        var parser = new ChatParser(items);
        string[] lines =
        {
            "[21:14] Acquired 9,000 Kina (Bound).",
            "Acquired 2,790 Kina.",
            "Acquired 1,24O Kina.",
            "Acquired Drakan hide ×2.",
            "Acquired Drakan hide x2",
            "Acquired Aether shard *3.",
            "Acquired Greater manastone.",
            "Acquired Radiant Odyle (Bound) ×4.",
            "Spiritstone acquired.",
            "Fresh Fruit acquirea.",
            "Orichalcum Ore acquired.",
            "Orichalcum Ore x2 acquired.",
            "Acquired Fine Odyle x2.",
            "Odyle acquired.",
            "Kukuru acquired.",
            "Essence Extraction failed",
            "Fine Orichalcum Ore x2 acquired.",
            "Ruby Gemstone acquired.",
            "Orichalcurn Ore acquired.",
            "Fresh Fruit x3 acquired.",
            "Obtained 1 Oculazen Soul Points.",
            "Orichalcum Ore acquiréd.i",
            "Fresh Fruit acquirea.",
            "Acquiredn521 Kina?",
            "Obtained 1 Natura Soul Crystals.",
            "Acquired .107 Kina.",
            "-obtained papis soul poin!s.",
            "Obtained n Papis Soul Points.",
            "Obtained 2-Varian Soul Crystals.",
            "Obtained 1 Papis Soul",
            "Obtained-I Papis SouUPoints.",
            "Obtained fPapis Soul-Points.",
            "Acquired LesserSoulstone (Bound)lx10.",
            "Obtained IfVarian Sput Crystals.",
            "Obtained 15 SouUCrystals.",
            "Obtained Varian Soul Crystals.",
            "Acquired Flarble Wossname.",
            "Obtained 1 Zorbo Soul Crystals.",
            "Obtained 1 Papls Soul Points.",
            "Acquired Lesser Soulstone x3.",
            "Obtained 2 Fera Soul Crystals.",
            "Obtained 2 Fera Soul Crystals;",
            "Obtained 1 Ivera Soul Crystal:",
            "Increased Pet Insight Level Oculazen.",
            "Acquired 520 Kina.",
            "Acquired 13,000 Kina (Bound).",
            "Acquired Artisan's Refining Stone (Bound) x3.",
            "Title Acquired: Extracting in My Sleep",
            "[Sakukun] the eastern altamia hig8hland",
            "You defeated Flame Sprite.",
            "Flame Sprite dealt 1,204 damage to you.",
            "[Vina] where did the filthy asmos go",
            "[CharlieNyerk] [Force Recruitment] COME",
            "Guild chat: anyone selling Odyle?"
        };
        Console.WriteLine("Parser:");
        foreach (var l in lines)
        {
            var evs = parser.Parse(l, DateTime.UtcNow).Select(e => Describe(e, items)).ToList();
            Console.WriteLine($"  {l,-44} -> {(evs.Count == 0 ? "(ignored)" : string.Join("; ", evs))}");
        }

        Console.WriteLine("\nNew-line tracker (what each read counts as new):");
        var t = new LineTracker();
        var frames = new[]
        {
            new List<string> { "a", "b", "c" },
            new List<string> { "b", "c", "d" },
            new List<string> { "b", "c", "d" },
            new List<string> { "c", "d", "d" },
            new List<string> { "x", "y", "z" },
            new List<string> { "y", "z", "w" },
            new List<string> { "a", "b", "c" },
            new List<string>(),                      // the chat faded out: nothing new, and the baseline stays
            new List<string> { "a", "b", "c", "d" }, // it came back with one more line, and only that one counts
            new List<string> { "b", "c", "d", "Targena" },               // world text behind the frameless chat shows up at the bottom
            new List<string> { "b", "c", "d", "Odyle acquired." },        // it's gone and a loot line arrived: the loot line counts
            new List<string> { "c", "d", "Odyle acquired.", "Kukur" },
            new List<string> { "c", "d", "Odyle acquirea.", "Ore" }       // a misread copy of a line already seen isn't new; Ore is
        };
        string[] expect = { "", "d", "", "d", "", "w", "", "", "d", "Targena", "Odyle acquired.", "Kukur", "Ore" };
        bool ok = true;
        for (int i = 0; i < frames.Length; i++)
        {
            var got = string.Join(",", t.NewLines(frames[i]));
            ok &= got == expect[i];
            Console.WriteLine($"  read {i + 1} [{string.Join(",", frames[i])}] -> new: [{got}]  expected [{expect[i]}] {(got == expect[i] ? "ok" : "MISMATCH")}");
        }
        // a read that garbles the bottom lines, then a clean one: the garbled lines were seen, so nothing in the clean read is new
        // (taken from a live reads.log, 2026-10-20 15:08, where they were counted twice)
        var g = new LineTracker();
        var garbled = new[]
        {
            new List<string> { "Odyle acquired.", "[Theo] next", "Fresh Aria acquired.", "[Carahx3] radiant mat proc chance", "Fresh Aria acquired." },
            new List<string> { "Odyle acquired.", "[Theo] next", "Fresh Aria acquircd.", "[Carahx3] radlant mat proc chanee", "Fresh Arla acquired.", "mria acquired." },
            new List<string> { "Odyle acquired.", "[Theo] next", "Fresh Aria acquired.", "[Carahx3] radiant mat proc chance", "Fresh Aria acquired.", "Aria acquired." },
        };
        string[] gExpect = { "", "mria acquired.", "" };
        // a read of nothing but a stray number from the world is skipped, not made the baseline (15:11:10 in the same log)
        garbled = garbled.Append(new List<string> { "99" })
                         .Append(new List<string> { "Odyle acquired.", "[Theo] next", "Fresh Aria acquired.", "[Carahx3] radiant mat proc chance", "Fresh Aria acquired.", "Aria acquired.", "Acquired 420 Kina." }).ToArray();
        gExpect = gExpect.Append("").Append("Acquired 420 Kina.").ToArray();
        for (int i = 0; i < garbled.Length; i++)
        {
            var got = string.Join(",", g.NewLines(garbled[i]));
            ok &= got == gExpect[i];
            Console.WriteLine($"  garbled read {i + 1} -> new: [{got}]  expected [{gExpect[i]}] {(got == gExpect[i] ? "ok" : "MISMATCH")}");
        }
        // two identical drops in a row while the chat isn't full: the second is new (live reads.log, 2026-10-21 16:25)
        var dup = new LineTracker();
        var dupFrames = new[]
        {
            new List<string> { "[Ririchiyo] wait you cant make new chars", "Acquired 128 Kina." },
            new List<string>(),
            new List<string> { "Raw Leather acquired." },
            new List<string> { "Raw Leather acquired.", "Raw Leather acquired." },
            new List<string> { "Raw Leather acquired.", "Raw Leather acquired.", "Acquired 444 Kina." },
            new List<string> { "Raw Leather acquired.", "Raw Leather acquired.", "Acquired 444 Kina." },
        };
        string[] dupExpect = { "", "", "Raw Leather acquired.", "Raw Leather acquired.", "Acquired 444 Kina.", "" };
        for (int i = 0; i < dupFrames.Length; i++)
        {
            var got = string.Join(",", dup.NewLines(dupFrames[i]));
            ok &= got == dupExpect[i];
            Console.WriteLine($"  same drop twice, read {i + 1} -> new: [{got}]  expected [{dupExpect[i]}] {(got == dupExpect[i] ? "ok" : "MISMATCH")}");
        }
        // lines the recognizer garbled around the words that matter (live reads.log, 2026-10-21)
        {
            var gp = new ChatParser(items);
            foreach (var (gline, gexpect) in new[] { ("Raw Leather *acquired.«", "Raw Leather ×1"), ("Raw Leatheracquired.", "Raw Leather ×1"), ("Spiritstone acquired:-", "Spiritstone ×1"),
                                                   ("SpiritStone—acquired.", "Spiritstone ×1"), ("Orichalcum Ore acquiréd.i", "Orichalcum Ore ×1"), ("cquired 347 Kina.", "Kinah +347"), ("Acquiréd 169 Kina.", "Kinah +169"), ("Acquired 31>2. Kina.", "Kinah +312"), ("Obtained 2 Stigma Shard points.", "Stigma Shard points +2"), ("AcquireÖ 212 Kina.", "Kinah +212"), ("Raw Leather acquíred.", "Raw Leather ×1"), ("Restored Recon Team (Helm) Skin acquired.", "(nothing)"), ("Dawn Frost (Cloak) Skin acquired.", "(nothing)"), ("Forbidden Ritual (Orb) Skin acquired.", "(nothing)"), ("[Theo] Raw Leatheracquired lol", "(nothing)") })
            {
                var gevs = gp.Parse(gline, DateTime.UtcNow).Select(e => Describe(e, items)).ToList();
                var ggot = gevs.Count == 0 ? "(nothing)" : string.Join("; ", gevs);
                ok &= ggot == gexpect;
                Console.WriteLine($"  garbled loot line {gline,-30} -> {ggot}  {(ggot == gexpect ? "ok" : "MISMATCH, expected " + gexpect)}");
            }
        }
        // a Kina line whose word the read lost ("Acquired 89 (Bound).", 2026-12-11 15:02:21 while a run was being left): no name, no item
        {
            var gp0 = new ChatParser(items) { InRun = () => true };
            var nevs = gp0.Parse("Acquired 89 (Bound).", DateTime.UtcNow).Select(e => Describe(e, items)).ToList();
            var ngot = nevs.Count == 0 ? "(nothing)" : string.Join("; ", nevs);
            ok &= ngot == "(nothing)";
            Console.WriteLine($"  a line with no name in a run    Acquired 89 (Bound). -> {ngot}  {(ngot == "(nothing)" ? "ok" : "MISMATCH, expected (nothing)")}");
        }
        // a name partly hidden (something over the chat, the line cut at the edge): its closest item, when only one fits
        {
            var gp2 =new ChatParser(items) { Likely = () => new[] { "Spiritstone", "Raw Leather" } };
            string G(string line) { var evs = gp2.Parse(line, DateTime.UtcNow).ToList(); return evs.Count == 0 ? "(nothing)" : string.Join("; ", evs.Select(e2 => Describe(e2, items) + (e2.Via.Length > 0 ? " [" + e2.Via + "]" : ""))); }
            foreach (var (gname, gline, gwant) in new[] {
                ("end hidden, a likely item", "Spiritst acquired.", "Spiritstone ×1 [guessed]"),
                ("start hidden, a likely item", "itstone acquired.", "Spiritstone ×1 [guessed]"),
                ("middle garbled, a likely item", "Raw Lxathxr acquired.", "Raw Leather ×1 [guessed]"),
                ("too little left to tell", "Spi acquired.", "(nothing)"),
                ("a plain read is not a guess", "Spiritstone acquired.", "Spiritstone ×1") })
            {
                var ggot2 = G(gline).Replace("x1", "×1");
                ok &= ggot2 == gwant;
                Console.WriteLine($"  guess: {gname,-36} -> {ggot2}  {(ggot2 == gwant ? "ok" : "MISMATCH, expected " + gwant)}");
            }
        }
        // a read that shares lines with the last one but doesn't line up (the quest tracker garbled differently): the
        // reads of 2026-10-21 17:51, where a Spiritstone, 1,192 Kina and 3 Soul Crystals were lost
        {
            var ovPrev = new[] { "asmos doing daily/feather runs. Got big bro", "holding the skies for ya", "Acquired 412 Kina.", "Defeat Kerubar and Kerubian", "Acquired 415 Kina.", "Acquired 223 Kina.", "Defeat Kerubar and Kerubian", "Defeat Kerubar and Kerubian", "Acquired 431 Kina.", "Defeat Kerubar and Kerubian", "(8/15)", "(9/15)", "(10/15)", "(11/15)" };
            var now2 = new[] { "Acquired 415 Kina.", "Acquired 223 Kina.", "Defeat Kerubar and Kerubian (9/15)", "Defeat Kerubar and Kerubian (10/15)", "Acquired 431 Kina.", "Defeat Kerubar and Kerubian (11/15)", "Spiritstone acquired.", "Obtained 3 Cogni Soul Crystals.", "Obtained 1 Kerubian Soul Points.", "Acquired 1,192 Kina." };
            var ovGot = Reread.AfterOverlap(ovPrev, now2);
            void Ov(string what, string got2, string want) { ok &= got2 == want; Console.WriteLine($"  {what,-58} -> {got2}  {(got2 == want ? "ok" : "MISMATCH, expected " + want)}"); }
            Ov("unaligned but overlapping: the lines after the last shared one", string.Join(" | ", ovGot), "Spiritstone acquired. | Obtained 3 Cogni Soul Crystals. | Obtained 1 Kerubian Soul Points. | Acquired 1,192 Kina.");
            Ov("unaligned, nothing new below the shared line: nothing", Reread.AfterOverlap(now2, now2.Take(8).ToArray()).Count.ToString(), "0");
            Ov("a new Kinah amount is never taken for an old one", string.Join(" | ", Reread.AfterOverlap(new[] { "Acquired 431 Kina.", "Raw Leather acquired." }, new[] { "Raw Leather acquired.", "Acquired 413 Kina." })), "Acquired 413 Kina.");
            // a line read garbled while fading in, below the overlap, for one counted moments before (bench 131029, 13:11:48)
            static string K(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
            Ov("a fading soul line is the counted one (letters apart, count lost)", Reread.GarbleOf(K("Obtained 1 Cogni Soul Crystals."), K("•Obtained*l CognieSöül C/ysta€:•••., --")).ToString(), "True");
            Ov("a fading Kina line with a stray digit on the end is the counted one", Reread.GarbleOf(K("Acquired 236 Kina."), K("Acquired 2362 Kinar-••-•••")).ToString(), "True");
            Ov("a different amount is never a garble of the counted one", Reread.GarbleOf(K("Acquired 431 Kina."), K("Acquired 413 Kina•")).ToString(), "False");
            Ov("a different item is never a garble of the counted one", Reread.GarbleOf(K("Obtained 1 Cogni Soul Crystals."), K("Obtained 1 Kerubian Soul Points•")).ToString(), "False");
            Ov("a count where the counted line had none is a new line", Reread.GarbleOf(K("Acquired Odyle."), K("Acquired Odyle x60•")).ToString(), "False");
            Ov("a shorter amount is a new line, not a garble", Reread.GarbleOf(K("Acquired 236 Kina."), K("Acquired 23 Kina•")).ToString(), "False");
            Ov("two digits more is a new line, not one stray glyph", Reread.GarbleOf(K("Acquired Odyle x1."), K("Acquired Odyle x120•")).ToString(), "False");
            Ov("a different verb is never a garble", Reread.GarbleOf(K("Acquired 236 Kina."), K("Obtained 236 Kina•")).ToString(), "False");
            Ov("only a line with glyphs the chat never prints is a fading read", $"{Reread.Junky("Acquired 2362 Kinar-••-•••")} {Reread.Junky("Acquired 2,362 Kina.")} {Reread.Junky("[Qinghe] did you get the statue yet?")}", "True False False");
            // the chat came back from a fade with a whole event reward at once (Accursed Sword, 2026-10-22 14:35): the loot lines
            // not seen in the last ten minutes are new, from the bottom up; history shown by a hover ends with a seen line
            {
                var rec = new Dictionary<string, DateTime>(); var r0 = DateTime.UtcNow;
                for (int i2 = 0; i2 < 25; i2++) Reread.Remember(rec, new[] { $"[P{i2}] chat line {i2}", "Acquired 431 Kina." }, r0.AddMinutes(-3));
                var reward = new[] { "[P3] chat line 3", "Forgotten Bow acquired.", "Riverside Helm acquired.", "Acquired Odyle x6." };
                var history = new[] { "Forgotten Bow acquired.", "Riverside Helm acquired.", "Acquired 431 Kina." };
                Ov("a burst after a fade counts; history from a hover doesn't", $"{string.Join(" | ", Reread.Burst(Array.Empty<string>(), reward, rec, r0))} · [{string.Join(" | ", Reread.Burst(Array.Empty<string>(), history, rec, r0))}]", "Forgotten Bow acquired. | Riverside Helm acquired. | Acquired Odyle x6. · []");
            }
        }
        // the chat wraps a line at about 40 characters: a long item name comes as two lines (2026-10-21, a green armor drop lost)
        {
            string Batches(params string[][] reads)
            {
                var wp = new ChatParser(items); var t = DateTime.UtcNow; var got = new List<string>();
                foreach (var r in reads) { foreach (var (_, evs) in wp.ParseBatch(r, t)) got.AddRange(evs.Select(e => Describe(e, items))); t = t.AddSeconds(1); }
                return got.Count == 0 ? "(nothing)" : string.Join("; ", got);
            }
            foreach (var (wname, wgot, wexpect) in new[] {
                ("a long item name split over two lines", Batches(new[] { "Artisan's Orichalcum", "Longsword acquired." }), "Artisan's Orichalcum Longsword ×1"),
                ("the verb alone, the amount on the next line", Batches(new[] { "Acquired", "169 Kina." }), "Kinah +169"),
                ("the split falls between two reads", Batches(new[] { "Raw Leather acquired.", "Artisan's Orichalcum" }, new[] { "Longsword acquired." }), "Raw Leather ×1; Artisan's Orichalcum Longsword ×1"),
                ("a stray line above a drop never changes it", Batches(new[] { "lol nice", "Raw Leather acquired." }), "Raw Leather ×1"),
                ("a wrapped quest line is nothing", Batches(new[] { "Defeat Gravi, specters, spirits, and Papis", "(4/20)", "Raw Leather acquired." }), "Raw Leather ×1"),
                ("player chat is never joined", Batches(new[] { "[Theo] look at my Artisan's Orichalcum", "Longsword acquired." }), "(nothing)") })
            {
                ok &= wgot == wexpect;
                Console.WriteLine($"  wrapped: {wname,-44} -> {wgot}  {(wgot == wexpect ? "ok" : "MISMATCH, expected " + wexpect)}");
            }
        }
        // the crafting window's "Show acquired designs" over the chat became the baseline after a fade, and the next read,
        // holding the craft and its item line, was dropped as unaligned (live reads.log, 2026-10-21 09:38)
        var h = new List<string> { "[Masu] only way is to swipe", "[Drogo] i only swipe for cosmetics", "Acquired 144 Kina.", "Obtained 1 Karnif Soul Points.", "[Drogo] we're wumbo" };
        var cw = new LineTracker();
        var craftFrames = new[]
        {
            h,
            new List<string>(),
            new List<string> { "Odyle acquired." },
            new List<string>(),
            new List<string> { "Show acquired designs" },
            h.Concat(new[] { "Odyle acquired.", "Successfully crafted Orichalcum Ingot.", "Orichalcum Ingot acquired." }).ToList(),
            h.Concat(new[] { "Odyle acquired.", "Successfully crafted Orichalcum Ingot.", "Orichalcum Ingot acquired.", "Acquired 150 Kina." }).ToList(),
        };
        string[] craftExpect = { "", "", "Odyle acquired.", "", "Show acquired designs", "Successfully crafted Orichalcum Ingot.,Orichalcum Ingot acquired.", "Acquired 150 Kina." };
        for (int i = 0; i < craftFrames.Length; i++)
        {
            var got = string.Join(",", cw.NewLines(craftFrames[i]));
            ok &= got == craftExpect[i];
            Console.WriteLine($"  crafting window read {i + 1} -> new: [{got}]  expected [{craftExpect[i]}] {(got == craftExpect[i] ? "ok" : "MISMATCH")}");
        }
        Console.WriteLine("\nZones in what is shared (unverified names fold into Unknown zone):");
        var ze = new KinahLedger.Session.SessionEngine(items);
        ze.CreditZone("Ask Gemini", 600); ze.CreditZone("Altamia Canyon", 300); ze.CreditZone("Sunlit Grove", 120); ze.CreditZone("Some Caption", 60);
        var shared = RunPayload.Shareable(ze.ZoneSnapshot());
        var sharedKeys = string.Join(", ", shared.Keys.OrderBy(k => k));
        bool zok = !shared.ContainsKey("Ask Gemini") && !shared.ContainsKey("Some Caption") && shared.ContainsKey("Altamia Canyon") && shared.ContainsKey("Sunlit Grove")
            && Math.Abs(shared[KinahLedger.Session.SessionEngine.UnknownZone].Seconds - 660) < 5;
        var act = KinahLedger.Session.TrackerSession.ActivityOf(ze, "Open world");
        zok &= act == "Open world · Altamia Canyon";
        Console.WriteLine($"  shared zones: [{sharedKeys}]  activity: {act}  {(zok ? "ok" : "MISMATCH")}");
        ok &= zok;
        Console.WriteLine("\nItem list shapes (crawler and site) and the keys drops are shared under:");
        var tmpList = TestTemp.Path("kl-items-test.json");
        File.WriteAllText(tmpList, "{\"items\":[{\"id\":610531002,\"n\":\"Fresh Fruit\",\"g\":\"Common\",\"t\":1,\"c2\":\"CraftResource\",\"i\":\"Icon_A.png\"},{\"id\":110120001,\"name\":\"Noble Dragon Lord Greatsword\",\"grade\":\"Epic\",\"tradable\":true,\"categoryName\":\"Greatsword\",\"icon\":\"https://assets.playnccdn.com/x/Icon_B.png\"}]}");
        var dict = new ItemDictionary();
        long before = dict.IdOf("Fresh Fruit");                      // read before the list arrived: a synthetic id
        int merged = dict.Merge(tmpList);
        long after = dict.IdOf("Fresh Fruit"), sword = dict.IdOf("Noble Dragon Lord Greatsword"), odd = dict.IdOf("Zzyzx Shard");
        var de = new KinahLedger.Session.SessionEngine(dict);
        bool dok = merged == 2 && before < 0 && after == 610531002 && sword == 110120001 && odd < 0
            && dict.IconUrl(after) == ItemDictionary.IconBase + "Icon_A.png" && dict.IconUrl(sword).EndsWith("Icon_B.png")
            && RunPayload.ItemKey(de, after) == "610531002" && RunPayload.ItemKey(de, odd) == "Zzyzx Shard";
        Console.WriteLine($"  merged {merged}, Fresh Fruit {before} -> {after}, sword {sword}, unknown {odd} -> key \"{RunPayload.ItemKey(de, odd)}\"  {(dok ? "ok" : "MISMATCH")}");
        try { File.Delete(tmpList); } catch (Exception) { }
        ok &= dok;
        ok &= TradeTest(items);
        ok &= BestTest(items);
        ok &= AccuracyTest(items);
        ok &= NameMatchTest();
        ok &= Ocr.NameDecoderTests.Run(items, s);
        ok &= LootRowsTest(items);
        ok &= LootNotRowTest(items);
        ok &= AnchorsTest();
        ok &= SceneTest(items, s);
        ok &= AuditLineTest(items, s);
        ok &= RelogTest();
        ok &= Session.ChatAlignTests.Run(items, s);
        ok &= MixedTest(items, s);
        ok &= EventRewardsTest(items, s);
        ok &= EventActivityTest(items, s);
        ok &= Ocr.ChatCountTests.Run(items, s);
        ok &= Session.LogMine.SelfTest();
        ok &= UnsentRunsTest(items, s);
        ok &= Session.RunDataTests.Run(items, s);
        ok &= Session.GameRewardTests.Run(items);   // expedition and Transcendence rewards from the game's own item data (1.0.75)
        ok &= Session.ArcanaTests.Run(items, s);   // every Arcana on the item list, a card never a pickup (Tav, 2026-12-13)
        ok &= Session.TodayTests.Run(items, s);
        ok &= Session.FreshListsTests.Run(items, s);   // the PvP kills belong to one visit, the applicants end at a dungeon's door
        ok &= Session.ParserWiringTests.Run(items, s);   // one Parser a session, the one the reader feeds (Steven, 2026-12-20)
        ok &= Session.CsvExportTests.Run(items, s);
        ok &= Session.GoalsTests.Run(items, s);
        ok &= Session.QuestsTests.Run(items, s);
        ok &= Session.HistoryTests.Run(items, s);
        ok &= Session.CharacterTests.Run(items, s);
        ok &= Upload.BossBestTests.Run();
        ok &= Session.CompareTests.Run(items, s);
        ok &= Session.RunSplitsTests.Run();
        ok &= Session.WrappedTests.Run(items, s);
        ok &= Session.LiveFeedTests.Run(items, s);
        ok &= Session.AccuracyScoreTests.Run(items, s);
        ok &= Session.LabelWriterTests.Run(items, s);
        ok &= Session.TableWitnessTests.Run(items, s);
        ok &= Session.RunRecountTests.Run(items, s);
        ok &= Session.ReliabilityTests.Run(items, s);
        ok &= Session.QtySettleTests.Run(items, s);
        ok &= Session.NotDropTests.Run(items, s);
        ok &= Session.PassCostTests.Run(items, s);
        ok &= Session.PageFollowTests.Run();
        ok &= Session.CraftActivityTests.Run(items, s);
        ok &= SharePictureTest();
        Console.WriteLine(ok ? "\nAll parser, tracker and 0.7 cases passed." : "\nMismatch, see above.");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Share (0.9.3, ShareA): the picture's words for each side. The character name is off by default and nowhere on the
    /// picture or its text while off, even when one is typed; on, it sits in the head line. This session, the last run and
    /// the week each give the right time, kills, Kinah an hour and what was made; the five icons keep the best drop; a count
    /// under a minute has no hour's rate. No accuracy figures and no "to look at" counts, ever.
    /// </summary>
    static bool SharePictureTest()
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nShare: the picture's words (0.9.3):");
        Func<double, string> fk = MainWindow.FkForTest;
        var day = new DateTime(2026, 10, 31, 22, 41, 0);
        var drops = new List<ShareDrop>
        {
            new("Ruby", "Rare", 1, 40_000), new("Spiritstone", "", 30, 90_000), new("Thick Hide", "", 12, 24_000),
            new("Iron Ore", "", 8, 16_000), new("Gold Dust", "", 5, 10_000), new("Fine Powder", "", 3, 3_000),
        };
        var session = new ShareFacts(SharePicture.Session, day, "Siel · NA East", "Northern Tolbas Forest", "of farming", 72 * 60, 722, "kill", 269_000, drops);

        // 1. the name: off by default, so nowhere; typed but off, still nowhere; on, in the head line; blank, nothing
        var off = SharePicture.Compose(session, showName: new UserPrefs().ShareShowName, name: "Aerin", fk);
        Check("a new install: Show my character name is off", $"{new UserPrefs().ShareShowName} '{new UserPrefs().ShareName}'", "False ''");
        Check("off: the head line has no name", off.Head, "Sat 31 Oct · Siel · NA East");
        Check("off: the name is nowhere on the picture or the text", SharePicture.Text(off).Contains("Aerin") || off.Title.Contains("Aerin") || off.Sub.Contains("Aerin") ? "named" : "no name", "no name");
        var on = SharePicture.Compose(session, true, "  Aerin ", fk);
        Check("on: the name in the head line", on.Head, "Sat 31 Oct · Aerin · Siel · NA East");
        Check("on with nothing typed: no name, no empty dot", SharePicture.Compose(session, true, "   ", fk).Head, "Sat 31 Oct · Siel · NA East");

        // 2. This session: 269K made over 1 h 12 min is 224K an hour; the top five by worth, the best drop by grade
        Check("session: title and the line under it", $"{off.Title} | {off.Sub}", "Northern Tolbas Forest | 1 h 12 min of farming · 722 kills");
        Check("session: Kinah an hour, made after the cut", $"{off.Rate} {off.RateLabel} · {off.Made} {off.MadeLabel}", "224.2K Kinah an hour · 269K made, after the Market's cut");
        Check("session: the five icons, most worth first", string.Join(",", off.Icons.Select(i => i.Name)), "Spiritstone,Ruby,Thick Hide,Iron Ore,Gold Dust");
        Check("session: the best drop is the rarest", off.Best, "best drop: Ruby");
        Check("Copy as text: the same words, a line each", SharePicture.Text(off).Replace("\n", " | "),
            "Kinah Ledger · Sat 31 Oct · Siel · NA East | Northern Tolbas Forest | 1 h 12 min of farming · 722 kills | 224.2K Kinah an hour · 269K made, after the Market's cut | top drops: Spiritstone ×30 90,000 · Ruby ×1 40,000 · Thick Hide ×12 24,000 · Iron Ore ×8 16,000 · Gold Dust ×5 10,000 | best drop: Ruby | kinahledger.com");
        var withRing = drops.Append(new ShareDrop("Ancient Ring", "Legend", 1, 0)).ToList();
        var ring = SharePicture.Compose(session with { Drops = withRing }, false, null, fk);
        Check("a bound Legend drop worth nothing still shows, in fifth place", $"{string.Join(",", ring.Icons.Select(i => i.Name))} | {ring.Best}", "Spiritstone,Ruby,Thick Hide,Iron Ore,Ancient Ring | best drop: Ancient Ring");

        // 3. Last run: an expedition of 7 min 41 s that made 512K is 4.00M an hour
        var run = new ShareFacts(SharePicture.Run, day, "Siel · NA East", "Urugugu Canyon", "Expedition", 7 * 60 + 41, 18, "kill", 512_000,
            new List<ShareDrop> { new("Spiritstone Powder", "", 18, 59_940), new("Elder Breastplate", "Epic", 1, 0), new("Magic Crystal", "Rare", 6, 27_300) });
        var rp = SharePicture.Compose(run, false, "Aerin", fk);
        Check("run: title and the line under it", $"{rp.Title} | {rp.Sub}", "Urugugu Canyon | Expedition · 7 min · 18 kills");
        Check("run: Kinah an hour, made after the cut", $"{rp.Rate} · {rp.Made}", "4M · 512K");
        Check("run: icons and the best drop", $"{string.Join(",", rp.Icons.Select(i => i.Name))} | {rp.Best}", "Spiritstone Powder,Magic Crystal,Elder Breastplate | best drop: Elder Breastplate");

        // 4. This week: 3.10M over 9 h 40 min is 321K an hour; no items kept, so its best day and zone in their place
        var note = SharePicture.WeekNote(new DateTime(2026, 10, 29), 1_200_000, "Northern Tolbas Forest", fk);
        var week = new ShareFacts(SharePicture.Week, day, "Siel · NA East", "This week", "of farming", 9 * 3600 + 40 * 60, 4_120, "kill", 3_100_000, new List<ShareDrop>(), note);
        var wp = SharePicture.Compose(week, false, null, fk);
        Check("week: the line under the title", wp.Sub, "9 h 40 min of farming · 4,120 kills");
        Check("week: Kinah an hour, made after the cut", $"{wp.Rate} · {wp.Made}", "320.7K · 3.1M");
        Check("week: no icons, its best day and zone instead", $"{wp.Icons.Count} | {wp.Best}", "0 | best day: Thu 29, 1.2M · most made in Northern Tolbas Forest");

        // 5. under a minute: no hour's rate; one kill is "1 kill"
        var young = SharePicture.Compose(session with { Seconds = 40, Count = 1 }, false, null, fk);
        Check("under a minute: no rate, one kill", $"{young.Rate} | {young.Sub}", "– | under a minute of farming · 1 kill");

        // 6. never an accuracy figure or a count to look at
        var all = string.Join("\n", new[] { off, on, rp, wp, young }.Select(SharePicture.Text));
        Check("no accuracy figures, nothing to look at", all.Contains('%') || all.Contains("look at", StringComparison.OrdinalIgnoreCase) || all.Contains("accura", StringComparison.OrdinalIgnoreCase) ? "found" : "none", "none");
        Check("Save picture's file name", SharePicture.FileName(SharePicture.Week, day), "kinah-ledger-2026-10-31-2241-week.png");

        // 7. the richer picture (0.10.67, Steven: "way better and more informative"): Today, the side over the title, the rate,
        // time and kills, Kinah against loot, the top drops with count and worth (a bound Legend in fifth, "bound"), the zones
        var today = new ShareFacts(SharePicture.Today, day, "Siel · NA East", "3 zones · most in Northern Tolbas Forest", "of farming", 2 * 3600 + 41 * 60, 413, "kill", 2_130_000,
            withRing.Select(d => d.Name == "Ancient Ring" ? d with { Bound = 1 } : d).ToList())
        {
            Kinah = 1_550_000,
            Zones = new List<ShareZone> { new("Northern Tolbas Forest", 900_000, 3600), new("Altamia", 800_000, 3000), new("Eastern Cantas Valley", 430_000, 2000), new("Town", 0, 60) },
        };
        var tp = SharePicture.Compose(today, false, null, fk);
        Check("today: the side over the title", tp.Kicker, "TODAY · FARMING");
        Check("today: rate, time, kills", string.Join(" | ", tp.Stats.Select(x => $"{x.Fig} {x.Label}")), "793.8K Kinah an hour | 2h 41m farming | 413 kills");
        Check("today: Kinah against loot", $"{tp.Split?.Loot} {tp.Split?.Kinah} {tp.Split?.LootShare:0.00}", "580K 1.55M 0.27");
        Check("today: the panel", $"{tp.RowsHead} | {tp.RowsSide} | " + string.Join(" / ", tp.Rows.Select(r => $"{r.Name} {r.Count} {r.Fig}{(r.Best ? " best" : "")}{(r.Dim ? " dim" : "")}")), "TOP DROPS | top 5 of 7 kinds | Spiritstone ×30 90,000 / Ruby ×1 40,000 / Thick Hide ×12 24,000 / Iron Ore ×8 16,000 / Ancient Ring ×1 bound best dim");
        Check("today: two zones, then how many more (none made nothing)", tp.Zones, "Northern Tolbas Forest 900K · Altamia 800K · +1 more");
        Check("today: the foot is the zones, the best drop kept for the text", $"{tp.BestLine} | {tp.Best}", "Best drop: Ancient Ring ×1 · Legend | best drop: Ancient Ring");
        Check("today: Copy as text", SharePicture.Text(tp).Replace("\n", " | "),
            "Kinah Ledger · Sat 31 Oct · Siel · NA East | 3 zones · most in Northern Tolbas Forest | 2 h 41 min of farming · 413 kills | 793.8K Kinah an hour · 2.13M made, after the Market's cut | loot 580K · Kinah 1.55M | top drops: Spiritstone ×30 90,000 · Ruby ×1 40,000 · Thick Hide ×12 24,000 · Iron Ore ×8 16,000 · Ancient Ring ×1 bound | zones: Northern Tolbas Forest 900K · Altamia 800K · +1 more | best drop: Ancient Ring | kinahledger.com");
        Check("session (no zones, no Kinah known): no split, the best drop at the foot", $"{off.Split == null} | {off.Zones} | {off.BestLine}", "True |  | Best drop: Ruby ×1 · Rare");
        Check("a run: its kind over the title, run time", $"{rp.Kicker} | {rp.Stats[1].Label}", "LAST RUN · EXPEDITION | run time");
        Check("short times for the figures", string.Join(" ", new[] { 30.0, 42 * 60, 2 * 3600, 2 * 3600 + 41 * 60 }.Select(SharePicture.Short)), "<1 min 42 min 2h 2h 41m");

        // 8. This week: a line a day, today named, the best day marked, a day off dimmed
        var wdays = Enumerable.Range(0, 7).Select(i => new ShareDay(day.Date.AddDays(i - 6), i == 3 ? 0 : (i + 1) * 100_000, i == 6)).ToList();
        var wk = SharePicture.Compose(week with { Days = wdays, Kinah = 1_000_000 }, false, null, fk);
        Check("week: the panel", $"{wk.RowsHead} | {wk.RowsSide} | " + string.Join(" / ", wk.Rows.Select(r => $"{r.Name} {r.Fig} {r.Bar:0.00}{(r.Best ? " best" : "")}{(r.Dim ? " dim" : "")}")), "BY DAY | 6 of 7 days farmed | Sun 25 100K 0.14 / Mon 26 200K 0.29 / Tue 27 300K 0.43 / Wed 28 – 0.00 dim / Thu 29 500K 0.71 / Fri 30 600K 0.86 / Today 700K 1.00 best");
        Check("week: its best day and zone at the foot", wk.BestLine, "Best day: Thu 29, 1.2M · most made in Northern Tolbas Forest");
        // 9. the Abyss (Steven, 2026-11-16): the points an hour and the points lead, Rank Points and PvP under them, the
        // Abyss's drops (the facts carry only those), no Kinah-and-loot split, no zones line
        var ab = SharePicture.Compose(session with { Seconds = 3600, Title = "Lower Abyss", Abyss = new ShareAbyss(18_420, 4_210, 380, 3, 96, 2), Kinah = 120_000 }, false, null, fk);
        Check("the Abyss: its figures and words", $"{ab.Kicker} | {ab.Rate} {ab.RateLabel} | {ab.Made} {ab.MadeLabel} | {string.Join(", ", ab.Stats.Select(x => $"{x.Fig} {x.Label}"))} | {ab.RowsHead} | split {(ab.Split == null ? "none" : "shown")} | zones [{ab.Zones}]",
            "THIS SESSION · ABYSS | 18,420 Abyss Points an hour | 18,420 Abyss Points in 1h | 18,420 AP an hour, 4,210 Rank Points, 3 PvP kills | ABYSS DROPS | split none | zones []");
        var all2 = string.Join("\n", new[] { tp, wk, ab }.Select(SharePicture.Text));
        Check("still no accuracy figures", all2.Contains('%') || all2.Contains("accura", StringComparison.OrdinalIgnoreCase) ? "found" : "none", "none");
        return ok;
    }

    /// <summary>Reads the currency strip once, the way the window does every ten seconds, and lists the numbers with where each starts.</summary>
    static int BalanceTest(Settings s, Dictionary<string, string> o)
    {
        var game = GameWindow.Find(s.ProcessHints);
        if (game == null) { Console.WriteLine("Game window not found (is it running and not minimized?)."); return 1; }
        var strip = BalanceReader.Strip(game.Value);
        if (GameWindow.Covered(strip, s.ProcessHints) is { } cover) { Console.WriteLine($"The top-left corner isn't readable now: {cover}."); return 1; }
        using var raw = ScreenReader.Capture(strip);
        if (o.ContainsKey("save")) { raw.Save("balance-strip.png", System.Drawing.Imaging.ImageFormat.Png); Console.WriteLine("Strip saved to balance-strip.png"); }
        var lines = Task.Run(() => ScreenReader.ReadBoxesAsync(raw, strip.Location, 3, boost: true)).GetAwaiter().GetResult();
        Console.WriteLine($"Strip {strip.Width} × {strip.Height} at {strip.X}, {strip.Y}: {lines.Count} line(s) read");
        foreach (var l in lines) Console.WriteLine("  " + l.Text);
        var counters = BalanceReader.Counters(lines);
        Console.WriteLine(counters.Count == 0 ? "No numbers found." : "Numbers, left to right: " + string.Join("   ", counters.Select(c => $"{c.Value:N0} (x {c.Left})")));
        Console.WriteLine("Which one is Kinah is worked out while you play: the counter that grows by exactly the Kina the chat shows.");
        return counters.Count > 0 ? 0 : 1;
    }

    /// <summary>
    /// 0.7.6: the region's middle price stands in where the server's board has none (and says so), the best hour per zone
    /// is kept only past ten minutes and a better rate, and the panel's field list always has one figure in panel order.
    /// Everything runs on temporary files, never the player's own.
    /// </summary>
    /// <summary>
    /// The OCR-aware distance and the candidate sets (brief item 1, 2026-10-24), on a small item list of their own so the
    /// answers don't move with the game's list: each confusion pair, a read the plain distance can't reach, the same read
    /// settled differently under two targets, a read on no nearby table refused, an exact name never second-guessed.
    /// </summary>
    static bool NameMatchTest()
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nNames: the OCR-aware distance and the candidate sets (2026-10-24):");
        var tmp = TestTemp.Path("kl-namematch-test.json");
        File.WriteAllText(tmp, "{\"items\":[" + string.Join(",", new[]
        {
            (900001, "Silver Ore"), (900002, "Silver Orb"), (900003, "Bold Leather"), (900004, "Wolf Pelt"), (900005, "Odyle Shard"),
            (900006, "Orichalcum Ore"), (900007, "Gold Shield"), (900008, "Iron Ingot"), (900009, "Sapphire Gem"), (900010, "Brass Bolt"),
        }.Select(x => $"{{\"id\":{x.Item1},\"n\":\"{x.Item2}\",\"g\":\"Common\",\"t\":1}}")) + "]}");
        var d = new ItemDictionary(); d.Merge(tmp);
        try { File.Delete(tmp); } catch (Exception) { }
        string N(long? id) => id is long v ? d.NameOf(v) : "none";

        // each confusion pair: a third of an edit for the usual slips, half for the next ones, two letters for one
        foreach (var (read, name, cost) in new[]
        {
            ("lron ingot", "iron ingot", 3), ("1ron ingot", "iron ingot", 3), ("odyle 5hard", "odyle shard", 3), ("0dyle shard", "odyle shard", 3),
            ("8rass bolt", "brass bolt", 3), ("qdyle shard", "odyle shard", 5), ("sapphire 9em", "sapphire gem", 5), ("orichalcurn ore", "orichalcum ore", 3),
            ("gold shielcl", "gold shield", 3), ("vvolf pelt", "wolf pelt", 3), ("odyle shard", "odyle shard", 0), ("iron ingoz", "iron ingot", 10),
        })
            Check($"distance \"{read}\" ~ \"{name}\"", $"{NameMatch.Distance(read, name, 100)}", $"{cost}");
        // three slips the plain distance counts as four edits (over the old budget of two): now within it
        Check("\"0richalcurn 0re\" snaps to Orichalcum Ore", N(d.IdOf("0richalcurn 0re")), "Orichalcum Ore");
        Check("\"Vvolf Pelt\" snaps to Wolf Pelt", N(d.IdOf("Vvolf Pelt")), "Wolf Pelt");

        // the same read, two targets: "Silver Or" is as close to Silver Ore as to Silver Orb
        var ore = new NameContext { Closed = true }.Add(NameMatch.TargetTable, new[] { "Silver Ore", "Wolf Pelt" });
        var orb = new NameContext { Closed = true }.Add(NameMatch.TargetTable, new[] { "Silver Orb", "Brass Bolt" });
        var m1 = d.Match("Silver Or", ore); var m2 = d.Match("Silver Or", orb);
        Check("\"Silver Or\" under the ore enemy", $"{N(m1.Id)} ({m1.Source})", "Silver Ore (target-table)");
        Check("\"Silver Or\" under the orb enemy", $"{N(m2.Id)} ({m2.Source})", "Silver Orb (target-table)");
        Check("\"Silver Or\" with no context: the whole list", d.Match("Silver Or").Source, "full");
        // a set tried later only when the earlier ones say nothing; a gathering set settles a gather's misread
        var two = new NameContext().Add(NameMatch.TargetTable, new[] { "Wolf Pelt" }).Add(NameMatch.ZoneGather, new[] { "Orichalcum Ore" });
        var m3 = d.Match("Orichalcurn 0re", two);
        Check("a gather's misread: from the gathering set", $"{N(m3.Id)} ({m3.Source})", "Orichalcum Ore (zone-gather)");
        // out of every nearby table and two edits off: refused when the context is closed, the list's closest when it isn't
        var m4 = d.Match("Bxld Leathex", ore);
        Check("on no nearby table, two edits off: refused", $"{N(m4.Id)} ({m4.Source})", "Bold Leather (refused)");
        Check("...the same read with the context open", d.Match("Bxld Leathex", new NameContext().Add(NameMatch.TargetTable, new[] { "Wolf Pelt" })).Source, "full");
        Check("...a slip or two off is never refused", d.Match("Bold Lcathcr", ore).Source, "full");
        Check("...a gathering material is never refused", d.Match("0richalcurn 0rc", ore).Source, "full");
        Check("...and on the enemy's table it is that item", d.Match("Bxld Leathex", new NameContext { Closed = true }.Add(NameMatch.TargetTable, new[] { "Bold Leather" })).Source, "target-table");
        // an exact name is never second-guessed, on a table or not
        var m5 = d.Match("Bold Leather", ore);
        Check("an exact name off every table: itself", $"{N(m5.Id)} ({m5.Source})", "Bold Leather (exact)");

        // the chat parser with a context: the same paths end to end
        var p = new ChatParser(d);
        var t0 = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        string Got(string line) => string.Join(",", p.Parse(line, t0).OfType<ItemAcquired>().Select(a => d.NameOf(a.ItemId)));
        p.Context = () => ore;
        Check("chat: \"Silver Or acquired.\" under the ore enemy", Got("Silver Or acquired."), "Silver Ore");
        p.Context = () => orb;
        Check("chat: \"Silver Or acquired.\" under the orb enemy", Got("Silver Or acquired."), "Silver Orb");
        Check("chat: a read on no nearby table is not counted", $"{Got("Bxld Leathex acquired.")}|{p.Refused}", "|1");
        Check("chat: an exact name off every table counts", Got("Bold Leather acquired."), "Bold Leather");
        p.Rare = _ => true;
        Check("chat: a rare item is never refused", Got("Bxld Leathex acquired."), "Bold Leather");
        p.Rare = null; p.Context = null;
        Check("chat: without a context, the list's closest as before", Got("Bxld Leathex acquired."), "Bold Leather");

        // the first reading reports from players (2026-10-29): one tracker filed 79 different cut-off reads as Ink (Bound),
        // 161 times, each snap a letter or two from a misread snapped before it ("inc", "in", "n", "an", "ion", "ona",
        // "atona", "dratona"…): pieces of soul rows (Eternal Kerubiel, Kerubian, Kerubar) and of Tinkerer (Bound) scrolling
        // past in the loot list; and "Wisdom Stone", missing from the list, as Wisdom Staff, a Unique weapon. The whole list
        // and the extras, fed in the order that used to chain
        var fd = ItemDictionary.LoadOrEmpty(TestTemp.Path("kl-no-items-here.json"));
        string F(string read) => fd.NameOf(fd.IdOf(read));
        var cutReads = new[]
        {
            "In (Bound)", "n (Bound)", "an (Bound)", "ion (Bound)", "ona (Bound)", "atona (Bound)", "dratona (Bound)", "i (Bound)",
            "tr (Bound)", "bian (Bound)", "jbian (Bound)", "erubiel (Bound)", "9rubiel (Bound)", "biel (Bound)", "dar (Bound)",
            "jar (Bound)", "oar (Bound)", "el (Bound)", "e' el (Bound)", "shard (Bound)", "3r (Bound)", "jr (Bound)", "lb (Bound)",
            "jbar (Bound)", "kerubar (Bound) x", "kerubar (Bound) xt", "Tinkerer (Bound) x1", "inkerer (Bound) x1",
            "I Tinkerer (Bound) x1", "e (Bound)", "tone (Bound)",
        };
        Check("names: a letter misread in a short name still snaps (\"Inc (Bound)\" is Ink)", F("Inc (Bound)"), "Ink (Bound)");
        var wrong = cutReads.Select(r => (r, F(r))).Where(x => x.Item2 is "Ink (Bound)" or "Salt (Bound)" or "Wisdom Staff").Select(x => $"{x.r} -> {x.Item2}").ToList();
        Check($"names: none of {cutReads.Length} cut-off reads from the reports is Ink (Bound), Salt (Bound) or Wisdom Staff, however they chain",
            wrong.Count == 0 ? "none" : string.Join("; ", wrong), "none");
        Check("names: Wisdom Stone is its own item, never Wisdom Staff; Wisdom Staff is still itself",
            $"{F("Wisdom Stone")} | {F("Wisdom Stone (Bound)")} | {F("Wisdom Staff")}", "Wisdom Stone (Bound) | Wisdom Stone (Bound) | Wisdom Staff");
        // the same with Ink on the run's items (the context matcher allows two edits on a name this short)
        var inkRun = new NameContext().Add(NameMatch.Run, new[] { "Ink (Bound)" });
        Check("names: with Ink (Bound) on the run, a cut piece is still not Ink; a letter misread still is",
            $"{(fd.Match("n (Bound)", inkRun).Id is long ni ? fd.NameOf(ni) : "none")} | {(fd.Match("ion (Bound)", inkRun).Id is long oi ? fd.NameOf(oi) : "none")} | {(fd.Match("Inc (Bound)", inkRun).Id is long ii ? fd.NameOf(ii) : "none")}",
            "none | none | Ink (Bound)");
        Check("names: what a name's own words are", string.Join("|", new[] { "ink (bound)", "kerubar (bound) x", "tinkerer (bound) x1", "odyle x12.", "wisdom stone" }.Select(ItemDictionary.Stem)),
            "ink|kerubar|tinkerer|odyle|wisdom stone");

        // cut soul rows (0.8.60): those pieces were soul rows of the enemies fought (Eternal Isle's Kerubiel, Kerubian and
        // Kerubar, a Kuru Tinkerer), so a piece that fits one soul of the moment is that soul, a kill
        var souls = new[] { "Soul: Kerubiel (Bound)", "Soul: Kerubian (Bound)", "Soul: Kerubar (Bound)", "Soul: Kuru Tinkerer (Bound)", "Soul: Dratona (Bound)", "Soul: Elite Dratona (Bound)" };
        string SP(string r, IEnumerable<string>? s = null) => LootCrossCheck.SoulPieceOf(r, s ?? souls) ?? "-";
        Check("loot list: cut soul rows from the reports are the enemy's soul",
            string.Join(" | ", new[] { "erubiel (Bound)", "9rubiel (Bound)", "biel (Bound)", "bian (Bound)", "jbian (Bound)", "kerubar (Bound) xt", "Tinkerer (Bound) x1", "I Tinkerer (Bound) x1" }.Select(r => SP(r))),
            "Kerubiel | Kerubiel | Kerubiel | Kerubian | Kerubian | Kerubar | Kuru Tinkerer | Kuru Tinkerer");
        Check("...never too short, without (Bound), another item, or when two souls fit",
            string.Join(" | ", new[] { "n (Bound)", "e' el (Bound)", "Kerubiel", "Odyle (Bound) x2", "dratona (Bound)" }.Select(r => SP(r))) + " · " + SP("dratona (Bound)", new[] { "Soul: Dratona (Bound)" }),
            "- | - | - | - | - · Dratona");
        var sx = new LootCrossCheck(fd) { SoulPiece = r => LootCrossCheck.SoulPieceOf(r, souls) };
        var sx0 = new DateTime(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
        var sxe = sx.Popup(new() { new("erubiel (Bound) x1", "erubiel (Bound)", 0, 1, false) }, sx0).Concat(sx.Popup(new(), sx0.AddSeconds(6))).ToList();
        Check("loot list: a cut soul row read is a kill of that kind, nothing else",
            string.Join(",", sxe.Select(e => e is EnemySoul es ? "soul " + es.Kind : e.GetType().Name)), "soul Kerubiel");

        // bound-only items (0.8.60): the chat parser takes "(Bound)" off before it looks a name up, so an item the list has only
        // bound ("Sealed Wing Featherdown (Bound)") was never found; it is known by its plain name now, and a line that lost
        // its "(Bound)" (a wrap, a cut) is still bound: a reward, as the whole line would have been
        Check("names: an item the list has only bound is known by its plain name",
            $"{F("Sealed Wing Featherdown")} | {fd.BoundOnly("Sealed Wing Featherdown")} | {fd.BoundOnly("Odyle")}", "Sealed Wing Featherdown (Bound) | True | False");
        var bp = new ChatParser(fd);
        var bt = new DateTime(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);
        string Kinds(string line) => string.Join(",", bp.Parse(line, bt).Select(e => e switch { RewardReceived r => "reward " + r.Name, ItemAcquired a => (a.Bound ? "bound " : "") + fd.NameOf(a.ItemId), _ => e.GetType().Name }));
        Check("chat: a bound-only item with its (Bound) or without it: a reward by its name either way",
            $"{Kinds("Acquired Sealed Wing Featherdown (Bound) x2.")} | {Kinds("Acquired Sealed Wing Featherdown x2.")}", "reward Sealed Wing Featherdown | reward Sealed Wing Featherdown");
        return ok;
    }

    /// <summary>Anchors, shadow only (brief item 4, 2026-10-24): the template matcher, the anchored crops, "layout not found", the cost.</summary>
    static bool AnchorsTest()
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nLayout anchors, shadow only (2026-10-24):");
        // the matcher: a patch cut from noise is found where it was, also in a dimmer, flatter copy; a flat template finds nothing
        var rng = new Random(7);
        int iw = 200, ih = 100;
        var img = new float[iw * ih]; for (int i = 0; i < img.Length; i++) img[i] = (float)rng.NextDouble();
        int tw = 24, th = 16; var tpl = new float[tw * th];
        for (int y = 0; y < th; y++) for (int x = 0; x < tw; x++) tpl[y * tw + x] = img[(21 + y) * iw + 37 + x];
        var (at, score) = TemplateMatch.Find(img, iw, ih, tpl, tw, th);
        Check("a patch is found where it was cut", $"{at.X},{at.Y} {score:0.00}", "37,21 1.00");
        var dim = img.Select(v => v * 0.5f + 0.2f).ToArray();
        var (at2, score2) = TemplateMatch.Find(dim, iw, ih, tpl, tw, th);
        Check("...in a dimmer, flatter picture too", $"{at2.X},{at2.Y} {score2:0.00}", "37,21 1.00");
        Check("a flat template scores nothing", $"{TemplateMatch.Find(img, iw, ih, new float[tw * th], tw, th).Score:0.00}", "0.00");

        // the free anchors: the counter strip's numbers and the chat box, against their fixed crops
        var game = new System.Drawing.Rectangle(100, 50, 2560, 1440);
        var t0 = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        var an = new Anchors(new List<AnchorTemplate>());
        an.Tick(game, t0, _ => null);
        Check("no anchor at first: not judged before a minute", $"{an.LayoutNotFound}", "False");
        an.Tick(game, t0.AddSeconds(61), _ => null);
        Check("a minute without any: layout not found", $"{an.LayoutNotFound}", "True");
        an.ObserveBalance(game, new[] { new System.Drawing.Rectangle(160, 60, 80, 20), new System.Drawing.Rectangle(260, 60, 60, 20), new System.Drawing.Rectangle(340, 60, 70, 20) }, t0.AddSeconds(62));
        an.ObserveChat(game, new System.Drawing.Rectangle(112, 1000, 1000, 400), "chat found above the input box: 9 line(s) visible", false, t0.AddSeconds(62));
        an.Tick(game, t0.AddSeconds(64), _ => null);
        Check("an anchor again: layout found", $"{an.LayoutNotFound}", "False");
        var lay = an.Layout(game, t0.AddSeconds(64));
        var bal = lay["balance"]; var (bdx, bdy) = Anchors.Delta("balance", bal.Fixed, bal.Anchored!.Value);
        Check("the strip from its numbers", $"{bal.Anchored} dx={bdx} dy={bdy} conf={bal.Conf:0.00}", "{X=155,Y=55,Width=260,Height=30} dx=55 dy=5 conf=0.75");
        var ch = lay["chat"]; var (cdx, cdy) = Anchors.Delta("chat", ch.Fixed, ch.Anchored!.Value);
        Check("the chat by its bottom-left", $"dx={cdx} dy={cdy} conf={ch.Conf:0.00}", "dx=12 dy=-90 conf=1.00");
        Check("a region with no anchor yet: none", $"{lay["loot"].Anchored?.ToString() ?? "none"}", "none");

        // a template anchor: a patch drawn 12 px right and 8 px down of where its reference frame had it
        using var frame = new System.Drawing.Bitmap(game.Width, game.Height);
        using var patch = new System.Drawing.Bitmap(40, 32);
        var prng = new Random(3);
        for (int y = 0; y < 32; y++) for (int x = 0; x < 40; x++) { int v = prng.Next(256); patch.SetPixel(x, y, System.Drawing.Color.FromArgb(v, 255 - v, (v * 7) % 256)); }
        using (var g = System.Drawing.Graphics.FromImage(frame))
        {
            g.Clear(System.Drawing.Color.FromArgb(30, 34, 40));
            g.DrawImageUnscaled(patch, (int)(0.40 * game.Width) + 12, (int)(0.55 * game.Height) + 8);
        }
        var tmpl = new AnchorTemplate { Name = "test", Region = "loot", Where = new System.Drawing.RectangleF(0.40f, 0.55f, 0, 0), RefHeight = game.Height, Search = 0.02, Picture = new System.Drawing.Bitmap(patch) };
        var at3 = new Anchors(new List<AnchorTemplate> { tmpl });
        System.Drawing.Bitmap Crop(System.Drawing.Rectangle r) => frame.Clone(new System.Drawing.Rectangle(r.X - game.X, r.Y - game.Y, r.Width, r.Height), frame.PixelFormat);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        at3.Tick(game, t0, Crop);
        double ms = sw.Elapsed.TotalMilliseconds;
        var loot = at3.Layout(game, t0)["loot"];
        var (ldx, ldy) = loot.Anchored is { } la ? Anchors.Delta("loot", loot.Fixed, la) : (0, 0);
        Check("a template anchor moves its region's crop", $"dx={ldx} dy={ldy} conf>0.9 {loot.Conf > 0.9}", "dx=12 dy=8 conf>0.9 True");
        var sw2 = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++) at3.Tick(game, t0.AddSeconds(2 * (i + 1)), Crop);
        Console.WriteLine($"  (one template: first check {ms:0.0} ms, then {sw2.Elapsed.TotalMilliseconds / 10:0.0} ms each; none shipped yet, so 0 today)");
        ok &= AnchoredCropTest();
        return ok;
    }

    /// <summary>
    /// Anchors phase two (2026-10-24): the chat's search area and the Kinah strip read from their anchors once those held
    /// still; the crops from Steven's 5120x2160 evidence, the three-steady-checks gate, every way back to the fixed crop,
    /// the built-in switches, the per-region pass times in the audit line, and the unchanged-chat fingerprint.
    /// </summary>
    static bool AnchoredCropTest()
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nAnchors phase two: chat and Kinah strip read from their anchors (2026-10-24):");
        var keepCfg = Update.RemoteConfig.Current;
        Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
        try
        {
            // the switches: on in code, so a site that answers 404 still has them; the site can turn each off
            var b = Update.RemoteConfig.BuiltIn;
            var empty = Update.RemoteConfig.Parse("{}");
            var offCfg = Update.RemoteConfig.Parse("""{"layout": {"anchor": {"chat": false, "balance": false}}, "ocr": {"chat_skip_same": false}}""");
            Check("switches on by default (built in, empty config)", $"{b.AnchorChat} {b.AnchorBalance} {b.ChatSkipSame} / {empty.AnchorChat} {empty.AnchorBalance} {empty.ChatSkipSame}", "True True True / True True True");
            Check("...the site can turn each off", $"{offCfg.Flag("layout.anchor.chat")} {offCfg.Flag("layout.anchor.balance")} {offCfg.Flag("ocr.chat_skip_same")}", "False False False");
            Check("...a value that isn't false leaves it on", $"{Update.RemoteConfig.Parse("""{"layout": {"anchor": {"chat": 0}}}""").AnchorChat}", "True");

            // the crops, from the anchors Steven's window logged three sessions running (5120x2160, 2026-10-24)
            var game = new System.Drawing.Rectangle(0, 0, 5120, 2160);
            var strip = new System.Drawing.Rectangle(94, 1, 124, 54);          // anchor balance dx=94 dy=1, size 124x54
            var chatBox = new System.Drawing.Rectangle(105, 2160 - 258 - 504, 864, 504);   // anchor chat dx=105 dy=-258, size 864x504
            Check("the strip's crop: 3 heights left of its first number to the strip's end", $"{AnchoredCrop.BalanceFrom(game, strip)} of {BalanceReader.Strip(game).Width}x{BalanceReader.Strip(game).Height}", "{X=0,Y=0,Width=1296,Height=73} of 1296x97");
            var cc = AnchoredCrop.ChatFrom(game, chatBox);
            Check("the chat's area: the box, a line up, 3 down for the input", $"{cc}", "{X=21,Y=1356,Width=1074,Height=672}");
            Check("...holds the box and the row below it", $"{cc.Contains(chatBox)} {cc.Bottom - chatBox.Bottom >= 2 * (chatBox.Height / 12)}", "True True");
            var corner = ChatLocator.Corner(game);
            Check("...a quarter of the corner's pixels or less", $"{(double)cc.Width * cc.Height / (corner.Width * corner.Height) <= 0.27}", "True");
            // a small window: never outside the fixed crop
            var small = new System.Drawing.Rectangle(0, 0, 1280, 720);
            Check("never outside the fixed strip or corner", $"{BalanceReader.Strip(small).Contains(AnchoredCrop.BalanceFrom(small, new System.Drawing.Rectangle(2, 0, 60, 20)))} {ChatLocator.Corner(small).Contains(AnchoredCrop.ChatFrom(small, new System.Drawing.Rectangle(0, 500, 288, 168)))}", "True True");

            // the gate: three sightings within 4 px lock it; one more than 4 px off, a lower confidence, a gap, the switch or a
            // new window size each go back to the fixed crop at once, logged once each way
            var log = new List<string>();
            var crop = new AnchoredCrop("balance", AnchoredCrop.BalanceFrom, 0.25) { Log = log.Add };
            System.Drawing.Rectangle At(int dx, int dy) => new(strip.X + dx, strip.Y + dy, strip.Width, strip.Height);
            crop.Observe(game, At(0, 0), 0.5, true);
            crop.Observe(game, At(3, -1), 0.5, true);
            Check("two steady sightings: still the fixed crop", $"{crop.Crop(game, true)?.ToString() ?? "fixed"}", "fixed");
            crop.Observe(game, At(1, 2), 0.5, true);
            Check("the third within 4 px: read from the anchor", $"{crop.Active} {crop.Crop(game, true)?.Size}", "True {Width=1296, Height=75}");
            Check("...logged once", $"{log.Count} {(log.LastOrDefault() ?? "").StartsWith("anchor balance: reading around the anchor now, 1296x75")}", "1 True");
            crop.Observe(game, At(3, 2), 0.5, true);
            Check("a sighting 2 px off keeps it, and logs nothing", $"{crop.Active} {log.Count}", "True 1");
            crop.Observe(game, At(9, 2), 0.5, true);
            Check("8 px off: back to the fixed crop, logged", $"{crop.Crop(game, true)?.ToString() ?? "fixed"} {log.Count} {log.Last()}", "fixed 2 anchor balance: back to the fixed crop (the anchor moved 8 px)");
            var spread = new AnchoredCrop("balance", AnchoredCrop.BalanceFrom, 0.25) { Log = _ => { } };
            spread.Observe(game, At(0, 0), 0.5, true); spread.Observe(game, At(4, 0), 0.5, true); spread.Observe(game, At(8, 0), 0.5, true);
            Check("three sightings drifting 4 px each: no lock (8 apart)", $"{spread.Active}", "False");
            crop.Observe(game, At(9, 2), 0.5, true); crop.Observe(game, At(9, 2), 0.5, true);
            Check("steady again in its new place: anchored again", $"{crop.Active} {crop.On} {crop.Off}", "True 2 1");
            crop.Observe(game, At(9, 2), 0.25, true);
            Check("confidence below what it locked at: fixed", $"{crop.Active} {log.Last()}", "False anchor balance: back to the fixed crop (the anchor's confidence fell from 0.50 to 0.25)");
            for (int i = 0; i < 3; i++) crop.Observe(game, At(9, 2), 0.5, true);
            crop.Missing(game, "a read of the strip showed no numbers");
            Check("the anchor missing: fixed at once", $"{crop.Crop(game, true)?.ToString() ?? "fixed"} {log.Last()}", "fixed anchor balance: back to the fixed crop (a read of the strip showed no numbers)");
            crop.Missing(game, "again");
            Check("...and logged once, not on every miss", $"{log.Count(l => l.Contains("back to the fixed"))}", "3");
            for (int i = 0; i < 3; i++) crop.Observe(game, At(9, 2), 0.5, true);
            Check("the switch off: fixed", $"{crop.Crop(game, false)?.ToString() ?? "fixed"} {crop.Active}", "fixed False");
            for (int i = 0; i < 3; i++) crop.Observe(game, At(9, 2), 0.5, false);
            Check("...and nothing locks while it is off", $"{crop.Active}", "False");
            for (int i = 0; i < 3; i++) crop.Observe(game, At(9, 2), 0.5, true);
            Check("a new window size: fixed", $"{crop.Crop(new System.Drawing.Rectangle(0, 0, 3840, 1620), true)?.ToString() ?? "fixed"} {crop.Active}", "fixed False");
            var low = new AnchoredCrop("chat", AnchoredCrop.ChatFrom, 0.4) { Log = _ => { } };
            for (int i = 0; i < 3; i++) low.Observe(game, chatBox, 0.3, true);
            Check("sightings under the floor never lock", $"{low.Active}", "False");
            for (int i = 0; i < 3; i++) low.Observe(game, chatBox, 0.4, true);
            Check("the chat at Steven's conf 0.40 locks", $"{low.Crop(game, true)}", "{X=21,Y=1356,Width=1074,Height=672}");

            // through the anchors themselves: the strip's numbers three reads running, then a read with none
            var an = new Anchors(new List<AnchorTemplate>());
            an.BalanceCrop.Log = _ => { }; an.ChatCrop.Log = _ => { };
            var nums = new[] { new System.Drawing.Rectangle(103, 10, 50, 36), new System.Drawing.Rectangle(163, 10, 46, 36) };
            var t0 = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 3; i++) an.ObserveBalance(game, nums, t0.AddSeconds(10 * i));
            Check("Anchors: the strip's numbers, three reads: anchored on the first", $"{an.BalanceCrop.Active} {an.BalanceCrop.Anchor}", "True {X=94,Y=1,Width=68,Height=54}");
            // 2026-10-25: the reads alternated between the first number alone and more of the strip, and the union's 115 px
            // jumps dropped the lock 1,818 times; the first number is the anchor, whatever else is read beside it
            an.ObserveBalance(game, new[] { nums[0], nums[1], new System.Drawing.Rectangle(400, 10, 150, 36), new System.Drawing.Rectangle(620, 10, 150, 36) }, t0.AddSeconds(23));
            Check("...all four numbers read: still in place", $"{an.BalanceCrop.Active} {an.BalanceCrop.Misses}", "True 0");
            an.ObserveBalance(game, new[] { nums[1] }, t0.AddSeconds(26));
            Check("...a read without the first number: one miss, held", $"{an.BalanceCrop.Active} {an.BalanceCrop.Misses}", "True 1");
            an.ObserveBalance(game, new[] { new System.Drawing.Rectangle(103, 10, 66, 36) }, t0.AddSeconds(29));
            Check("...the first number a digit wider: in place, the misses start again", $"{an.BalanceCrop.Active} {an.BalanceCrop.Misses}", "True 0");
            an.ObserveBalance(game, Array.Empty<System.Drawing.Rectangle>(), t0.AddSeconds(30));
            Check("...a read with no numbers: held", $"{an.BalanceCrop.Active}", "True");
            an.ObserveBalance(game, Array.Empty<System.Drawing.Rectangle>(), t0.AddSeconds(35));
            an.ObserveBalance(game, Array.Empty<System.Drawing.Rectangle>(), t0.AddSeconds(41));
            Check("...three in a row over 10 s: fixed", $"{an.BalanceCrop.Active}", "False");
            for (int i = 0; i < 3; i++) an.ObserveBalance(game, nums, t0.AddSeconds(50 + 3 * i));
            an.ObserveBalance(game, new[] { new System.Drawing.Rectangle(60, 10, 30, 36), nums[0] }, t0.AddSeconds(60));
            Check("...an icon read as a number left of it: the first number is still in its place", $"{an.BalanceCrop.Active} {an.BalanceCrop.Misses}", "True 0");
            an.ObserveBalance(game, nums.Select(n => new System.Drawing.Rectangle(n.X, n.Y + 20, n.Width, n.Height)).ToArray(), t0.AddSeconds(63));
            Check("...the row 20 px lower: the strip moved, fixed at once", $"{an.BalanceCrop.Active}", "False");
            for (int i = 0; i < 3; i++) an.ObserveChat(game, chatBox, "chosen", true, t0);
            Check("Anchors: a chat chosen by hand never anchors", $"{an.ChatCrop.Active}", "False");
            for (int i = 0; i < 3; i++) an.ObserveChat(game, chatBox, "chat found above the input box: 9 line(s) visible", false, t0.AddSeconds(2 * i));
            Check("...a found one does", $"{an.ChatCrop.Active}", "True");
            Update.RemoteConfig.Current = offCfg;
            an.ObserveBalance(game, nums, t0.AddSeconds(40));
            Check("layout.anchor.balance off from the site: nothing locks", $"{an.BalanceCrop.Active} {an.BalanceCrop.Crop(game, Update.RemoteConfig.Current.AnchorBalance)?.ToString() ?? "fixed"}", "False fixed");
            Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;

            // the chat's hysteresis (2026-10-24: one failed look around the anchor dropped it, and the same box re-took it a
            // second later, back and forth while the chat was on screen): three misses in a row over 10 s drop it, sightings
            // count 1.5 s apart, a switch is logged at most once a minute
            var hl = new List<string>();
            var hc = new AnchoredCrop("chat", AnchoredCrop.ChatFrom, 0.4) { Hold = new(), Log = hl.Add };
            var h0 = new DateTime(2026, 10, 24, 13, 7, 0, DateTimeKind.Utc);
            hc.Observe(game, chatBox, 1.0, true, h0); hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(0.5)); hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(1));
            Check("hysteresis: three sightings in 1 s are one: no lock", $"{hc.Active}", "False");
            hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(2)); hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(4));
            Check("...three stable observations 2 s apart: anchored, logged", $"{hc.Active} {hl.Count}", "True 1");
            bool kept = hc.Missing(game, "the chat wasn't found around its anchor", h0.AddSeconds(10));
            Check("a single miss keeps the anchored crop", $"{kept} {hc.Active} {hc.Misses} {hl.Count}", "True True 1 1");
            hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(12));
            Check("...a sighting in its place starts the count again", $"{hc.Misses}", "0");
            for (int i = 0; i < 3; i++) hc.Missing(game, "the chat wasn't found around its anchor", h0.AddSeconds(20 + 2 * i));
            Check("three misses within 4 s: still anchored", $"{hc.Active} {hc.Misses}", "True 3");
            hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(27));
            hc.Missing(game, "the chat wasn't found around its anchor", h0.AddSeconds(30));
            hc.Missing(game, "the chat wasn't found around its anchor", h0.AddSeconds(35));
            hc.Missing(game, "the chat wasn't found around its anchor", h0.AddSeconds(40));
            Check("three misses in a row over 10 s: the fixed crop", $"{hc.Active} {hc.Crop(game, true)?.ToString() ?? "fixed"} {hc.Off}", "False fixed 1");
            Check("...a switch within a minute of the last line isn't logged", $"{hl.Count} {hc.Unlogged}", "1 1");
            hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(41)); hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(43));
            Check("...two sightings after it: still the fixed crop", $"{hc.Active}", "False");
            hc.Observe(game, chatBox, 1.0, true, h0.AddSeconds(45));
            Check("the lock re-taken after three stable observations", $"{hc.Active} {hc.On}", "True 2");
            var movedBox = new System.Drawing.Rectangle(chatBox.X + 40, chatBox.Y, chatBox.Width, chatBox.Height);
            hc.Observe(game, movedBox, 1.0, true, h0.AddSeconds(70));
            Check("the anchor moving drops it at once, the line says what wasn't logged", $"{hc.Active} {hl.Count} {hl.Last().Contains("the anchor moved 40 px")} {hl.Last().Contains("(2 switch(es) since the last line not logged)")}", "False 2 True True");
            var noHold = new AnchoredCrop("balance", AnchoredCrop.BalanceFrom, 0.25) { Log = _ => { } };
            for (int i = 0; i < 3; i++) noHold.Observe(game, strip, 0.5, true);
            Check("without hysteresis a miss still drops at once", $"{noHold.Missing(game, "no numbers")} {noHold.Active}", "False False");

            // the audit line's pass part: each region's ms per pass over the minute
            var times = new KinahLedger.Session.PassTimes();
            times.Add("chat", 57 * 310); times.Add("list", 57 * 180); times.Add("target", 57 * 95.4); times.Add("scene", 57 * 40); times.Add("nowhere", 999);
            Check("the audit's pass part", KinahLedger.Session.PassTimes.AuditPart(57, 57 * 1016, times),
                "57 passes, 1016 ms each (per pass: chat 310 · list 180 · target 95 · balance 0 · craft 0 · grid 0 · nameplates 0 · header 0 · anchors 0 · scene 40 · decoder 0 ms)");
            times.Time("anchors", () => System.Threading.Thread.Sleep(2));
            bool timed = times.Total("anchors") >= 1; times.Reset();
            Check("...a timed region counts, a reset clears it", $"{timed} {times.Total("chat")} {times.Total("anchors")}", "True 0 0");
            Check("...no passes: zeros, not a division by zero", KinahLedger.Session.PassTimes.AuditPart(0, 0, times), "0 passes, 0 ms each (per pass: chat 0 · list 0 · target 0 · balance 0 · craft 0 · grid 0 · nameplates 0 · header 0 · anchors 0 · scene 0 · decoder 0 ms)");

            // the unchanged-chat fingerprint: the same pixels the same, one pixel different
            using var pic = new System.Drawing.Bitmap(864, 504, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(pic)) { g.Clear(System.Drawing.Color.White); g.DrawString("[Steven] Acquired Raw Leather.", new System.Drawing.Font("Arial", 18), System.Drawing.Brushes.Black, 10, 400); }
            ulong h1 = ScreenReader.PixelHash(pic), h2 = ScreenReader.PixelHash(pic);
            pic.SetPixel(500, 10, System.Drawing.Color.FromArgb(254, 255, 255));
            Check("chat fingerprint: same pixels same, one pixel off not", $"{h1 == h2} {ScreenReader.PixelHash(pic) != h1}", "True True");

            // the pass's cost (2026-12-10): the same pixels for the recognizer as before, made with less work
            using (var col = new System.Drawing.Bitmap(173, 61, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                var rnd = new Random(7);
                for (int y = 0; y < col.Height; y++) for (int x = 0; x < col.Width; x++) col.SetPixel(x, y, System.Drawing.Color.FromArgb(255, rnd.Next(256), rnd.Next(256), rnd.Next(256)));
                using (var g = System.Drawing.Graphics.FromImage(col)) g.DrawString("Acquired Kinah x1,250.", new System.Drawing.Font("Arial", 14), System.Drawing.Brushes.Gold, 4, 20);
                // Boost's table against its formula, pixel by pixel
                using var boosted = ScreenReader.Boost(col);
                int wrong = 0;
                for (int y = 0; y < col.Height; y++)
                    for (int x = 0; x < col.Width; x++)
                    {
                        var c = col.GetPixel(x, y);
                        int v = (Math.Max(c.R, Math.Max(c.G, c.B)) - 70) * 255 / 165;
                        int o = 255 - (v < 0 ? 0 : v > 255 ? 255 : v);
                        var bp = boosted.GetPixel(x, y);
                        if (bp.R != o || bp.G != o || bp.B != o) wrong++;
                    }
                Check("boost: every pixel its brightest channel stretched and inverted, as the formula says", $"{wrong}", "0");
                // the enlarged picture drawn straight into the recognizer's bitmap: byte for byte the old new-bitmap-and-copy
                string Same(System.Drawing.Bitmap src, double k) { var (o, n) = ScreenReader.EnlargedForTest(src, k); return $"{o.Length == n.Length && o.AsSpan().SequenceEqual(n)}"; }
                Check("enlarging into the recognizer's own bitmap: the same bytes at 2x, 3x and 1.5x, colour and boosted",
                    $"{Same(col, 2)} {Same(col, 3)} {Same(col, 1.5)} {Same(boosted, 2)} {Same(boosted, 3)} {Same(boosted, 2.37)}", "True True True True True True");
                // the kept bitmaps go when reads stop: unused ones after a while, all of them when the loop reads nothing
                var keptBefore = WindowCapture.KeptForTest;
                WindowCapture.TrimKept();
                var keptYoung = WindowCapture.KeptForTest;
                WindowCapture.TrimKept(all: true);
                Check("kept recognizer bitmaps: young ones stay through a trim, all go when reads stop",
                    $"{keptBefore.Count > 0} {keptYoung.Count == keptBefore.Count} {WindowCapture.KeptForTest}", "True True (0, 0)");
            }
            if (ReplayBank.OcrAvailable())
            {
                // the target bar's cuts and the Kinah counter's numbers: the very pixels of the last read stand on its lines
                using var band = new System.Drawing.Bitmap(1740, 237, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(band)) { g.Clear(System.Drawing.Color.FromArgb(40, 60, 90)); g.DrawString("45 Hard Kalgolem", new System.Drawing.Font("Arial", 26, System.Drawing.FontStyle.Bold), new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(240, 200, 60)), 600, 40); g.DrawString("Elite", new System.Drawing.Font("Arial", 20), System.Drawing.Brushes.White, 700, 120); }
                var tr = new TargetReader();
                long r0 = ScreenReader.Recognitions;
                var t1 = Task.Run(() => tr.ReadStripAsync(band, new System.Drawing.Point(1700, 0), true, 2)).GetAwaiter().GetResult();
                long r1 = ScreenReader.Recognitions;
                var t2 = Task.Run(() => tr.ReadStripAsync(band, new System.Drawing.Point(1700, 0), true, 2)).GetAwaiter().GetResult();
                long r2 = ScreenReader.Recognitions;
                var t3 = Task.Run(() => tr.ReadStripAsync(band, new System.Drawing.Point(1700, 4), true, 2)).GetAwaiter().GetResult();
                long r3 = ScreenReader.Recognitions;
                string L(List<OcrLineBox> ls) => string.Join("|", ls.Select(l => l.Text + "@" + l.Box));
                Check("target bar: the same band again stands on the last read's lines, moved it is read again",
                    $"{r1 - r0} {r2 - r1} {L(t1) == L(t2)} {r3 - r2} {t3.Count == t1.Count}", "2 0 True 2 True");
                // the sizing bench times recognitions: with the cuts forgotten the same band is read again (BenchSizing)
                tr.ForgetCuts();
                long r4 = ScreenReader.Recognitions;
                var t4 = Task.Run(() => tr.ReadStripAsync(band, new System.Drawing.Point(1700, 4), true, 2)).GetAwaiter().GetResult();
                Check("...and after ForgetCuts the same band is recognized afresh, to the same lines", $"{ScreenReader.Recognitions - r4} {L(t4) == L(t3)}", "2 True");
                using var counter = new System.Drawing.Bitmap(1300, 97, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(counter)) { g.Clear(System.Drawing.Color.FromArgb(30, 34, 40)); g.DrawString("29,281,753", new System.Drawing.Font("Arial", 30), System.Drawing.Brushes.White, 120, 20); g.DrawString("1,250", new System.Drawing.Font("Arial", 30), System.Drawing.Brushes.White, 620, 20); }
                long b0 = ScreenReader.Recognitions;
                var n1 = Task.Run(() => BalanceReader.ReadStripAsync(counter, new System.Drawing.Point(0, 0), 2)).GetAwaiter().GetResult();
                long b1 = ScreenReader.Recognitions;
                var n2 = Task.Run(() => BalanceReader.ReadStripAsync(counter, new System.Drawing.Point(0, 0), 2)).GetAwaiter().GetResult();
                long b2 = ScreenReader.Recognitions;
                string N(List<OcrLineBox> ls) => string.Join(" ", BalanceReader.Counters(ls).Select(c => c.Value));
                Check("Kinah counter: the same numbers again stand on the last read's", $"{b1 - b0 > 0} {b2 - b1} {L(n1) == L(n2)} {N(n1) == N(n2)} {N(n2).StartsWith("29281753")}", "True 0 True True True");
            }
            if (ReplayBank.OcrAvailable())
            {
                // a reader skipping a capture it has just read: the same lines, no second recognition
                using var raw = new System.Drawing.Bitmap(864, 504, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (var g = System.Drawing.Graphics.FromImage(raw)) { g.Clear(System.Drawing.Color.FromArgb(20, 22, 28)); g.DrawString("Acquired Raw Leather x3.", new System.Drawing.Font("Arial", 22), System.Drawing.Brushes.White, 10, 440); }
                var rd = new ScreenReader(new System.Drawing.Rectangle(0, 0, 864, 504), 2) { SkipSame = () => true };
                var first = Task.Run(() => rd.ReadCaptureAsync(raw)).GetAwaiter().GetResult();
                var second = Task.Run(() => rd.ReadCaptureAsync(raw)).GetAwaiter().GetResult();
                Check("an unchanged chat capture isn't recognized again", $"{string.Join("|", first) == string.Join("|", second)} {rd.SameSkips} of {rd.CaptureReads}", "True 1 of 2");
                var noSkip = new ScreenReader(new System.Drawing.Rectangle(0, 0, 864, 504), 2) { SkipSame = () => false };
                Task.Run(() => noSkip.ReadCaptureAsync(raw)).GetAwaiter().GetResult(); Task.Run(() => noSkip.ReadCaptureAsync(raw)).GetAwaiter().GetResult();
                Check("...ocr.chat_skip_same off: read every time", $"{noSkip.SameSkips} of {noSkip.CaptureReads}", "0 of 2");
            }
            else Console.WriteLine("  (no text recognition here: the unchanged-chat read is checked where Windows OCR is installed)");
        }
        finally { Update.RemoteConfig.Current = keepCfg; }
        return ok;
    }

    /// <summary>
    /// The scene classifier (Prompt 9, 2026-10-24): synthetic frames drawn here for each state classify right; a World,
    /// Crafting, Crafting, World run keeps the loot list off throughout and lets the craft panel reader run only in
    /// Crafting; a one-pass flicker changes nothing; Unknown holds reads and the next settled state releases or drops
    /// them; scene.gate off gates nothing; the classifier stays under 3 ms; the replay bank counts the same through the gate.
    /// </summary>
    /// <summary>
    /// The once-a-minute audit line from a session (2026-10-24: 12:47 to 13:08 had none, because it was written only in
    /// minutes with a kill or a quest step): a simulated minute of passes with no kill writes it, with the per-region times.
    /// </summary>
    static bool AuditLineTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nThe audit line, once a minute in reads.log (2026-10-24):");
        string[] AuditLines() { try { return File.ReadAllLines(CrashLog.ReadsPath).Where(l => l.Contains("  ??  audit: ")).ToArray(); } catch (Exception) { return Array.Empty<string>(); } }
        var s = new TrackerSession(null, settings, items, "Test") { Vote = false };
        var a0 = DateTime.UtcNow;
        int before = AuditLines().Length;
        s.Audit(a0);   // the first call takes the counts it measures from
        for (int i = 0; i < 50; i++) { s.NotePass(900); s.Times.Add("chat", 240); s.Times.Add("list", 500); }
        s.Audit(a0.AddSeconds(30));
        Check("half a minute: no line yet", $"{AuditLines().Length - before}", "0");
        s.Audit(a0.AddSeconds(61));
        var got = AuditLines().Skip(before).ToArray();
        Check("a minute of passes with no kill: one audit line", $"{got.Length}", "1");
        string line = got.LastOrDefault() ?? "";
        Check("...kills +0, the passes and each region's time", $"{line.Contains("kills counted +0")} {line.Contains("50 passes, 900 ms each (per pass: chat 240 · list 500 · target 0")}", "True True");
        s.Audit(a0.AddSeconds(122));
        Check("a minute with no pass (covered, minimized): no line", $"{AuditLines().Length - before}", "1");
        s.NotePass(800);
        s.Audit(a0.AddSeconds(183));
        Check("...the next minute read writes one again", $"{AuditLines().Length - before}", "2");
        return ok;
    }

    static bool SceneTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nScene state: one classifier per frame, readers gated by it (Prompt 9, 2026-10-24):");
        const int W = 2560, H = 1080;
        var game = new System.Drawing.Rectangle(0, 0, W, H);
        using var dim = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(215, 14, 16, 22));
        using var light = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(225, 225, 230));
        // the world: a field of blocks of every size and colour, so it has edges everywhere, as a real scene does
        void World(System.Drawing.Graphics g, int seed = 11)
        {
            g.Clear(System.Drawing.Color.FromArgb(70, 95, 70));
            var rng = new Random(seed);
            for (int i = 0; i < 3000; i++)
            {
                using var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40 + rng.Next(140), 60 + rng.Next(140), 40 + rng.Next(110)));
                int sz = 8 + rng.Next(40);
                g.FillRectangle(b, rng.Next(W), rng.Next(H), sz, sz);
            }
        }
        // words of text: blocks a word wide, a line apart (what a 256 px picture of a line of text looks like)
        void Text(System.Drawing.Graphics g, int x0, int y0, int x1, int y1, int seed)
        {
            var rng = new Random(seed);
            for (int y = y0; y + 14 <= y1; y += 32)
                for (int x = x0 + rng.Next(10); x < x1 - 60; x += 16 + rng.Next(12)) { int ww = 20 + rng.Next(40); g.FillRectangle(light, x, y, ww, 14); x += ww; }
        }
        // the HUD: the Kinah counter strip top-left, the minimap top-right, the skill bar, the chat box bottom-left
        void Hud(System.Drawing.Graphics g)
        {
            g.FillRectangle(dim, 0, 0, 700, 48);
            for (int k = 0; k < 4; k++) for (int d = 0; d < 6; d++) g.FillRectangle(light, 30 + k * 170 + d * 18, 12, 10, 24);
            using var ring = new System.Drawing.Pen(System.Drawing.Color.FromArgb(200, 190, 150), 8);
            g.FillEllipse(dim, W - 330, 20, 300, 300); g.DrawEllipse(ring, W - 330, 20, 300, 300);
            for (int i = 0; i < 12; i++) { g.FillRectangle(dim, W / 2 - 600 + i * 100, H - 110, 80, 80); g.FillRectangle(light, W / 2 - 590 + i * 100, H - 100, 30, 30); }
            g.FillRectangle(dim, 20, H - 420, 820, 380);
            Text(g, 40, H - 400, 800, H - 60, 5);
        }
        System.Drawing.Bitmap Frame(Action<System.Drawing.Graphics> draw)
        {
            var b = new System.Drawing.Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = System.Drawing.Graphics.FromImage(b);
            draw(g);
            return b;
        }
        using var world = Frame(g => { World(g); Hud(g); });
        // the crafting panel where its locator looks: its dark backing, the Success and Fail labels, the two bars
        using var crafting = Frame(g =>
        {
            World(g); Hud(g);
            var region = CraftPanel.Region(game);
            using var panel = ReplayBank.DrawPanel(region, game, (0.4, 0.2));
            g.DrawImageUnscaled(panel, region.X, region.Y);
        });
        using var loading = Frame(g =>
        {
            g.Clear(System.Drawing.Color.FromArgb(4, 4, 6));
            g.FillRectangle(System.Drawing.Brushes.DimGray, (int)(W * 0.3), H - 60, (int)(W * 0.4), 8);
            Text(g, (int)(W * 0.35), H - 140, (int)(W * 0.65), H - 90, 9);
        });
        // death: a red-tinted frame, the HUD gone, a dark vignette, a prompt in the centre
        using var death = Frame(g =>
        {
            var rng = new Random(13);
            g.Clear(System.Drawing.Color.FromArgb(80, 14, 14));
            for (int i = 0; i < 2500; i++) { using var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(60 + rng.Next(60), 8 + rng.Next(18), 8 + rng.Next(18))); int sz = 8 + rng.Next(40); g.FillRectangle(b, rng.Next(W), rng.Next(H), sz, sz); }
            using var shade = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(200, 10, 2, 2));
            g.FillRectangle(shade, 0, 0, (int)(W * 0.2), H); g.FillRectangle(shade, (int)(W * 0.8), 0, (int)(W * 0.2), H);
            Text(g, (int)(W * 0.40), (int)(H * 0.45), (int)(W * 0.60), (int)(H * 0.55), 51);
        });
        // a red world (the autumn forest of Kraka Footpath, compare-131029): red foliage everywhere, the HUD up, alive
        using var redWorld = Frame(g =>
        {
            var rng = new Random(53);
            g.Clear(System.Drawing.Color.FromArgb(90, 20, 16));
            for (int i = 0; i < 3000; i++) { using var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(70 + rng.Next(90), 10 + rng.Next(25), 8 + rng.Next(20))); int sz = 8 + rng.Next(40); g.FillRectangle(b, rng.Next(W), rng.Next(H), sz, sz); }
            Hud(g);
        });
        using var cutscene = Frame(g =>
        {
            World(g, 17);
            g.FillRectangle(System.Drawing.Brushes.Black, 0, 0, W, 130);
            g.FillRectangle(System.Drawing.Brushes.Black, 0, H - 130, W, 130);
        });
        using var bag = Frame(g =>
        {
            World(g); Hud(g);
            int x0 = (int)(W * 0.60), y0 = (int)(H * 0.10), x1 = (int)(W * 0.97), y1 = (int)(H * 0.88);
            using var back = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(25, 28, 35));
            using var slot = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(32, 35, 43));
            using var edge = new System.Drawing.Pen(System.Drawing.Color.FromArgb(150, 140, 110), 4);
            g.FillRectangle(back, x0, y0, x1 - x0, y1 - y0); g.DrawRectangle(edge, x0, y0, x1 - x0, y1 - y0);
            var rng = new Random(21);
            for (int r = 0; r < 8; r++) for (int c = 0; c < 8; c++)
            {
                int sx = x0 + 30 + c * 110, sy = y0 + 40 + r * 100;
                g.FillRectangle(slot, sx, sy, 96, 88);
                if (rng.Next(6) == 0) { using var ic = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(120 + rng.Next(130), 80 + rng.Next(120), 40 + rng.Next(120))); g.FillRectangle(ic, sx + 12, sy + 10, 70, 66); }
            }
        });
        using var chatx = Frame(g =>
        {
            World(g); Hud(g);
            using var back = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(20, 22, 28));
            g.FillRectangle(back, 10, (int)(H * 0.12), (int)(W * 0.37), (int)(H * 0.83));
            Text(g, 30, (int)(H * 0.14), (int)(W * 0.36), (int)(H * 0.93), 7);
        });
        using var blank = Frame(g => g.Clear(System.Drawing.Color.FromArgb(128, 128, 128)));
        // the normal chat with its lines showing, as an opaque dark panel stretched up to 0.45 of the height (Steven's sits at
        // 0.70 to 0.93): a flat dark panel with text rows above the chat box's usual top, never the top of the left column
        using var chatTall = Frame(g =>
        {
            World(g); Hud(g);
            using var back = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(20, 22, 28));
            g.FillRectangle(back, 20, (int)(H * 0.45), 820, (int)(H * 0.51));
            Text(g, 40, (int)(H * 0.46), 800, H - 60, 23);
        });
        // a dark full-screen window with the Kinah counter up (the event's card screen, where the old rule fired): near-black,
        // five lit cards across the middle, a title and buttons as text; no chat anywhere
        using var cards = Frame(g =>
        {
            g.Clear(System.Drawing.Color.FromArgb(8, 10, 16));
            using var card = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 80, 120));
            using var rim = new System.Drawing.Pen(System.Drawing.Color.FromArgb(150, 200, 230), 6);
            for (int i = 0; i < 5; i++) { int x = (int)(W * (0.235 + i * 0.109)); g.FillRectangle(card, x, (int)(H * 0.28), (int)(W * 0.095), (int)(H * 0.46)); g.DrawRectangle(rim, x, (int)(H * 0.28), (int)(W * 0.095), (int)(H * 0.46)); }
            Text(g, (int)(W * 0.40), (int)(H * 0.06), (int)(W * 0.60), (int)(H * 0.16), 29);
            Text(g, 20, 20, (int)(W * 0.12), 60, 31);
            for (int k = 0; k < 4; k++) for (int d = 0; d < 6; d++) g.FillRectangle(light, (int)(W * 0.74) + k * 120 + d * 16, 30, 10, 22);
            Text(g, (int)(W * 0.02), (int)(H * 0.20), (int)(W * 0.10), (int)(H * 0.50), 37);   // a few labels down the left edge
            // the event's rank panel, dark and text-filled, on the right (compare-130149: the "flat dark panel on the right")
            using var rank = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(22, 24, 30));
            g.FillRectangle(rank, (int)(W * 0.78), (int)(H * 0.08), (int)(W * 0.10), (int)(H * 0.20));
            Text(g, (int)(W * 0.785), (int)(H * 0.09), (int)(W * 0.875), (int)(H * 0.27), 41);
        });
        // the plain world in the Hidden Lugi event (compare-130149, 13:03:11 and 13:05:06): dark violet grass over the right,
        // the event's rank panel top right, the normal chat bottom left. The old Bag rule took the grass for a panel
        using var lugi = Frame(g =>
        {
            World(g); Hud(g);
            var rng = new Random(43);
            int x0 = (int)(W * 0.55), y0 = (int)(H * 0.10), x1 = W, y1 = (int)(H * 0.88);
            using (var grass = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(60, 15, 120))) g.FillRectangle(grass, x0, y0, x1 - x0, y1 - y0);
            for (int i = 0; i < 400; i++)
            {
                using var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(50 + rng.Next(25), 10 + rng.Next(12), 105 + rng.Next(35)));
                g.FillRectangle(b, x0 + rng.Next(x1 - x0), y0 + rng.Next(y1 - y0), 10 + rng.Next(30), 6 + rng.Next(14));
            }
            using var rank = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(22, 24, 30));
            g.FillRectangle(rank, (int)(W * 0.78), (int)(H * 0.08), (int)(W * 0.10), (int)(H * 0.20));
            Text(g, (int)(W * 0.785), (int)(H * 0.09), (int)(W * 0.875), (int)(H * 0.27), 47);
        });

        FrameStats Stats(System.Drawing.Bitmap f) { using var t = FrameThumb.Shrink(f); return FrameStats.Of(t); }
        var sw0 = System.Diagnostics.Stopwatch.StartNew();
        var sWorld = Stats(world);
        double shrinkMs = sw0.Elapsed.TotalMilliseconds;
        var all = new (string Name, System.Drawing.Bitmap F)[] { ("world", world), ("crafting", crafting), ("loading", loading), ("death", death), ("cutscene", cutscene), ("bag", bag), ("chatx", chatx), ("chattall", chatTall), ("cards", cards), ("lugi", lugi), ("redworld", redWorld), ("blank", blank) }
            .ToDictionary(x => x.Name, x => (Frame: x.F, Stats: Stats(x.F), Signs: SceneSignals.FromFrame(x.F)));

        // each frame on its own (a scene that has seen the HUD, as a running tracker has)
        var sc = new SceneState();
        sc.Observe(sWorld, new SceneSignals(), DateTime.UtcNow);
        string Cls(string name, SceneSignals? extra = null)
        {
            var (st, why) = sc.Classify(all[name].Stats, extra ?? all[name].Signs);
            return st.ToString();
        }
        Check("the world: the HUD over a scene", Cls("world"), "World");
        Check("the crafting panel's labels where its locator looks", Cls("crafting"), "Crafting");
        Check("a near-black frame with no HUD: loading", Cls("loading"), "Loading");
        Check("a dark red frame, HUD gone, vignette: death", Cls("death"), "Death");
        Check("a red world with the HUD up: World (the old rule said death)", $"{Cls("redworld")} {Cls("redworld", new SceneSignals { CounterStrip = true })} (old rule {(all["redworld"].Stats.RedShare >= 0.5 && all["redworld"].Stats.Mean < 0.3 ? "Death" : "no")})", "World World (old rule Death)");
        Check("black bands top and bottom: a cutscene", Cls("cutscene"), "Cutscene");
        Check("a flat dark panel on the right: the bag", Cls("bag"), "Bag");
        Check("a flat dark panel with text rows top-left: chat expanded", Cls("chatx"), "ChatExpanded");
        Check("nothing a rule explains, after the HUD was seen: Unknown", Cls("blank"), "Unknown");
        Check("the normal chat, dark, lines up, stretched tall: the world", Cls("chattall"), "World");
        var cardSigns = new SceneSignals { CounterStrip = true };
        string Old(FrameStats st) => st.ExpandedChatOld ? "ChatExpanded" : st.BagPanelOld ? "Bag" : "no";
        Check("the card screen with its rank panel, picture only: not Bag/ChatX", $"{Cls("cards", cardSigns) is not ("Bag" or "ChatExpanded")} (old rule {Old(all["cards"].Stats)})", "True (old rule ChatExpanded)");
        Check("...with its title sign: EventCards, or Reward for a reward title", $"{Cls("cards", new SceneSignals { CounterStrip = true, EventCards = true })} {Cls("cards", new SceneSignals { CounterStrip = true, RewardTitle = true })}", "EventCards Reward");
        Check("the plain world in the event, normal chat, violet grass: World", $"{Cls("lugi", cardSigns)} (old rule {Old(all["lugi"].Stats)})", "World (old rule Bag)");
        Check("...and the bag itself still the bag", Cls("bag"), "Bag");

        // leaving a reward screen: a banner over the card screen for two passes doesn't relabel it (compare-130149: a Daeva
        // Pass banner at 289.0 to 289.5 s named the card screen); a reward window that stays 3 s does; the world, two passes
        {
            var lv = new SceneState();
            var l0 = new DateTime(2026, 10, 24, 13, 6, 30, DateTimeKind.Utc);
            var cardSt = all["cards"].Stats;
            var onCards = new SceneSignals { CounterStrip = true, EventCards = true };
            var banner = new SceneSignals { CounterStrip = true, RewardTitle = true };
            lv.Observe(cardSt, onCards, l0); lv.Observe(cardSt, onCards, l0.AddSeconds(0.3));
            Check("leave hysteresis: the card screen settles", $"{lv.Current}", "EventCards");
            lv.Observe(cardSt, banner, l0.AddSeconds(0.6)); lv.Observe(cardSt, banner, l0.AddSeconds(0.9));
            Check("...a banner for two passes: still EventCards", $"{lv.Current}", "EventCards");
            lv.Observe(cardSt, onCards, l0.AddSeconds(1.2));
            Check("...and the cards again: EventCards, nothing switched", $"{lv.Current} {lv.Since == l0.AddSeconds(0.3)}", "EventCards True");
            for (int i = 0; i <= 11; i++) lv.Observe(cardSt, banner, l0.AddSeconds(1.5 + 0.3 * i));
            Check("...a reward window that stays 3 s: Reward", $"{lv.Current}", "Reward");
            lv.Observe(all["world"].Stats, new SceneSignals(), l0.AddSeconds(6)); lv.Observe(all["world"].Stats, new SceneSignals(), l0.AddSeconds(6.3));
            Check("...the world after it: two passes, as before", $"{lv.Current}", "World");
        }
        // real frames: KL_SCENE_FILES=<folder of game screenshots> prints each one's measures and verdict (counter taken as read)
        if (Environment.GetEnvironmentVariable("KL_SCENE_FILES") is { } shots && Directory.Exists(shots))
            foreach (var file in Directory.GetFiles(shots).Where(p => p.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).OrderBy(p => p))
            {
                using var shot = new System.Drawing.Bitmap(file);
                var st = Stats(shot);
                var (v, vwhy) = sc.Classify(st, new SceneSignals { CounterStrip = true });
                Console.WriteLine($"    {Path.GetFileName(file)}: {v} (old rule {(st.ExpandedChatOld ? "ChatExpanded" : "no")}) · {st}");
            }
        Check("...and before any HUD was seen: the world, as before", new SceneState().Classify(all["blank"].Stats, new SceneSignals()).State.ToString(), "World");
        Check("the Market reader's table: Market", Cls("world", new SceneSignals { Market = true }), "Market");
        Check("a reward window's title or the reward table: Reward", $"{Cls("world", new SceneSignals { RewardTitle = true })} {Cls("world", new SceneSignals { RewardTable = true })}", "Reward Reward");
        Check("an event's reward screen: EventCards", Cls("world", new SceneSignals { EventCards = true }), "EventCards");
        Check("the crafting window's sign: Crafting", Cls("world", new SceneSignals { CraftWindow = true }), "Crafting");
        Check("a reader's sign beats the picture (a dark crafting window)", Cls("loading", new SceneSignals { CraftWindow = true }), "Crafting");
        Check("the HUD anchors alone make a plain frame the world", Cls("blank", new SceneSignals { CounterStrip = true }), "World");
        foreach (var (name, v) in all) if (Environment.GetEnvironmentVariable("KL_SCENE_STATS") == "1") Console.WriteLine($"    {name}: {v.Stats}");

        // the cost: one thumbnail's measures and the rules, the part that runs every pass
        using (var thumb = FrameThumb.Shrink(world))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 50; i++) sc.Classify(FrameStats.Of(thumb), new SceneSignals());
            double each = sw.Elapsed.TotalMilliseconds / 50;
            Check("the classifier (measures and rules) under 3 ms a pass", each < 3 ? "under 3 ms" : $"{each:0.00} ms", "under 3 ms");
            Console.WriteLine($"  (classifier {each:0.000} ms a pass on a {thumb.Width}x{thumb.Height} thumbnail; shrinking a {W}x{H} test frame {shrinkMs:0.0} ms, done by window capture live)");
            // the scene pass writes each pass's pixels over the last pass's arrays: the same measures as fresh ones
            var fresh = FrameStats.Of(thumb);
            using var other = FrameThumb.Shrink(all["loading"].Frame);
            var before = FrameStats.Of(other);
            var into = FrameStats.Of(thumb, before.Rgb, before.Luma);
            Check("scene measures into the last pass's arrays: the same as fresh, in the same arrays",
                $"{into.ToString() == fresh.ToString()} {into.Rgb.AsSpan().SequenceEqual(fresh.Rgb)} {into.Luma.AsSpan().SequenceEqual(fresh.Luma)} {ReferenceEquals(into.Rgb, before.Rgb) == (before.Rgb.Length == fresh.Rgb.Length)}",
                "True True True True");
        }

        // the validity table: one cell per state, hold only where the scene is Unknown
        Check("every reader has a cell per state; holds only in Unknown", SceneState.Table.All(t => t.Cells.Length == SceneState.Columns.Length && t.Cells.Select((c, i) => c != 'h' || SceneState.Columns[i] == Scene.Unknown).All(b => b) && t.Cells.All(c => c is '+' or '-' or 'h')) ? "yes" : "no", "yes");

        // a run through TrackerSession, the gate as Loop asks it
        var keepCfg = Update.RemoteConfig.Current;
        Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
        var t0 = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        var tt = t0;
        var row = new List<LootLine> { new(500, "Orichalcum Ore x1") };
        var ts = new TrackerSession(null, settings, items, "Test") { Vote = false };
        string Pass(string name, TrackerSession? on = null)
        {
            var x = on ?? ts;
            tt = tt.AddMilliseconds(300);
            x.ScenePass(all[name].Stats, all[name].Signs, tt);
            x.SettleHeldAsync(tt).GetAwaiter().GetResult();
            var lg = x.Verdict("loot_list");
            int before = x.ListReadsCounted;
            x.ListGated(row, tt, lg);   // what Loop does with a loot list read this pass
            return $"{x.Scene.Current}: list {lg}{(x.ListReadsCounted > before ? " read" : "")}, craft {x.Verdict("craft_panel")}";
        }
        string Skipped(TrackerSession x) { var s = SceneState.Table.Where(r => x.Verdict(r.Reader) != Gate.Run).Select(r => $"{r.Reader} {x.Verdict(r.Reader)}").ToList(); return s.Count == 0 ? "nothing" : string.Join(", ", s); }
        Check("before any frame nothing is gated (replays, the bank)", $"{ts.Verdict("loot_list")} {ts.Verdict("craft_panel")} {ts.Verdict("chat")}", "Run Run Run");
        Check("first frame: World seen once (Unknown before it holds nothing)", Pass("world"), "Unknown: list Run read, craft Skip");
        Check("second: World settles", Pass("world"), "World: list Run read, craft Skip");
        var seq = new[] { "crafting", "crafting", "world", "world" }.Select(n => Pass(n)).ToList();
        // the list runs while crafting too since 0.9.17 (the queue's own pop-ups, PanelPopups); the craft panel runs only once Crafting settles
        Check("World→Crafting: seen once, the craft panel not yet", seq[0], "World: list Run read, craft Skip");
        Check("Crafting settles: list on for the queue's pop-ups, craft panel on", seq[1], "Crafting: list Run read, craft Run");
        Check("→World once: the craft panel off at once", seq[2], "Crafting: list Run read, craft Skip");
        Check("World again: list back, craft panel off", seq[3], "World: list Run read, craft Skip");
        var since = ts.Scene.Since;
        Check("a one-pass flicker into Crafting", Pass("crafting"), "World: list Run read, craft Skip");
        Check("...doesn't change the state", Pass("world") + $" since unchanged {ts.Scene.Since == since}", "World: list Run read, craft Skip since unchanged True");
        Check("the log line on a change", ts.Scene.ChangeLine().StartsWith("scene World since ") && ts.Scene.ChangeLine().Contains("; skipped craft_panel") ? "scene World since <t>; skipped craft_panel..." : ts.Scene.ChangeLine(), "scene World since <t>; skipped craft_panel...");
        // Unknown holds only after a gating state (Crafting, Market, Reward, EventCards); after World it gates nothing
        Check("Unknown after World: nothing held, the list read", Pass("blank") + $" held {ts.HeldNow}", "World: list Run read, craft Skip held 0");
        Pass("world"); Pass("crafting"); Pass("crafting");
        Pass("blank");
        Check("Unknown once after Crafting: the chat's read held", $"chat {ts.Verdict("chat")}", "chat Hold");
        ts.ChatGated(new List<string> { "[Player] hello" }, tt, ts.Verdict("chat"));
        int rel = ts.SceneReleased;
        Pass("world"); Pass("world");
        Check("World settles: the held chat and list reads released", $"{ts.Scene.Current} held {ts.HeldNow} released {ts.SceneReleased - rel}", "World held 0 released 2");
        Pass("crafting"); Pass("crafting"); Pass("blank"); Pass("blank");
        Check("Unknown settles after Crafting: list reads held", $"{ts.Scene.Current} list {ts.Verdict("loot_list")} held {ts.HeldNow}", "Unknown list Hold held 2");
        rel = ts.SceneReleased;
        Pass("loading");
        Check("Loading (log-only) settles: the held reads released", Pass("loading") + $" released {ts.SceneReleased - rel}", "Loading: list Run read, craft Run released 3");
        Check("a Loading frame with the default list skips nothing", Skipped(ts), "nothing");
        Check("...and logs itself log-only", ts.Scene.ChangeLine().StartsWith("scene Loading (log-only) since ") ? "scene Loading (log-only) since <t>..." : ts.Scene.ChangeLine(), "scene Loading (log-only) since <t>...");
        {
            // a loading screen the scene pass saw makes the next zone read a move at once, though no zone was read during it
            // (2026-11-25 11:21:49 into the Abyss: the place moved 70 s after the minimap named it)
            var lz = new TrackerSession(null, settings, items, "Test") { Vote = false };
            lz.ApplyZone("Eastern Cantas Valley", tt.AddSeconds(-90));
            Pass("loading", lz); Pass("loading", lz);
            lz.ApplyZone("Western Cantas Valley", tt.AddSeconds(6));
            Check("a loading screen the scene pass saw: the zone read after it moves the place at once", lz.Place ?? "none", "Western Cantas Valley");
        }
        Check("Explain says which features decided", ts.Scene.Explain().StartsWith("Loading: near-black") ? "Loading: near-black ..." : ts.Scene.Explain(), "Loading: near-black ...");
        Check("every picture-only state logs only by default", string.Join(" ", new[] { Scene.Bag, Scene.Loading, Scene.Death, Scene.Cutscene, Scene.ChatExpanded }.Select(s => SceneState.Gates(s) ? "gates" : "log")), "log log log log log");
        // Loading added to scene.gate.states: it skips the chat and the loot list, and drops what Unknown held
        Update.RemoteConfig.Current = Update.RemoteConfig.Parse("""{"scene": {"gate": {"states": ["Crafting", "Market", "Reward", "EventCards", "Loading"]}}}""");
        var ld = new TrackerSession(null, settings, items, "Test") { Vote = false };
        foreach (var n in new[] { "world", "world", "loading", "loading" }) Pass(n, ld);
        Check("with Loading in the list: chat and loot list skipped", $"{ld.Scene.Current}: chat {ld.Verdict("chat")}, list {ld.Verdict("loot_list")}", "Loading: chat Skip, list Skip");
        foreach (var n in new[] { "world", "world", "crafting", "crafting", "blank", "blank" }) Pass(n, ld);
        int dropped = ld.SceneDropped;
        Pass("loading", ld);
        Check("...and Unknown's held reads dropped when Loading settles", Pass("loading", ld) + $" held {ld.HeldNow} dropped {ld.SceneDropped - dropped}", "Loading: list Skip, craft Skip held 0 dropped 2");
        Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
        var wcw = new TrackerSession(null, settings, items, "Test") { Vote = false };
        Check("World, Crafting, World with the default list gates as before", string.Join(" | ", new[] { "world", "world", "crafting", "crafting", "world", "world" }.Select(n => Pass(n, wcw)).ToList().Skip(1)),   // ToList: Skip on a Select over an array never runs the skipped pass
            "World: list Run read, craft Skip | World: list Run read, craft Skip | Crafting: list Run read, craft Run | Crafting: list Run read, craft Skip | World: list Run read, craft Skip");
        Check("scene.gate.states: built-in list, unknown names ignored", $"{string.Join(",", Update.RemoteConfig.BuiltIn.SceneGateStates.OrderBy(x => x))} / {string.Join(",", Update.RemoteConfig.Parse("""{"scene": {"gate": {"states": ["loading", "Nowhere"]}}}""").SceneGateStates)}", "Crafting,EventCards,Market,Reward / Loading");

        // scene.gate off: the state is still worked out and logged, nothing gated
        Update.RemoteConfig.Current = Update.RemoteConfig.Parse("""{"scene": {"gate": false}}""");
        var off = new TrackerSession(null, settings, items, "Test") { Vote = false };
        tt = t0;
        foreach (var n in new[] { "world", "world", "crafting", "crafting" }) { tt = tt.AddMilliseconds(300); off.ScenePass(all[n].Stats, all[n].Signs, tt); }
        Check("scene.gate off: Crafting worked out, nothing gated", $"{off.Scene.Current}: list {off.Verdict("loot_list")}, craft {off.Verdict("craft_panel")}, chat {off.Verdict("chat")}", "Crafting: list Run, craft Run, chat Run");
        Check("...and the log says what it would skip", off.Scene.ChangeLine().Contains("scene.gate off; would skip gather_bar") ? "would skip gather_bar..." : off.Scene.ChangeLine(), "would skip gather_bar...");
        Check("scene.gate: on by default, on with an empty config", $"{Update.RemoteConfig.BuiltIn.SceneGate} {Update.RemoteConfig.Parse("{}").SceneGate} {Update.RemoteConfig.Current.SceneGate}", "True True False");

        // idle: a near-black frame with no HUD for 30 s (a loading screen, the disconnect dialog the game sits on for hours)
        // stops the readers; the first pass that isn't one starts them again (2026-12-10)
        Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
        using (var disconnect = Frame(g =>
        {
            // the dialog over a near-black screen: a panel in the middle, two lines of text, two buttons
            g.Clear(System.Drawing.Color.FromArgb(6, 6, 9));
            using var panel = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(34, 36, 44));
            g.FillRectangle(panel, (int)(W * 0.36), (int)(H * 0.40), (int)(W * 0.28), (int)(H * 0.20));
            Text(g, (int)(W * 0.38), (int)(H * 0.43), (int)(W * 0.62), (int)(H * 0.50), 61);
            g.FillRectangle(light, (int)(W * 0.42), (int)(H * 0.54), (int)(W * 0.06), (int)(H * 0.03)); g.FillRectangle(light, (int)(W * 0.52), (int)(H * 0.54), (int)(W * 0.06), (int)(H * 0.03));
        }))
        {
            var dc = Stats(disconnect);
            string Dark(FrameStats f, SceneSignals sg) => SceneState.NothingToRead(f, sg, sc.Classify(f, sg).State) ? "dark" : "no";
            Check("nothing to read: loading, the disconnect dialog; not the world, a plain frame, the card screen", string.Join(" ", new[] { Dark(all["loading"].Stats, new()), Dark(dc, new()), Dark(sWorld, new()), Dark(all["blank"].Stats, new()), Dark(all["cards"].Stats, new() { CounterStrip = true }) }), "dark dark no no no");
            Check("...not with a reader's sign or an anchor read lately", string.Join(" ", new[] { Dark(dc, new() { EventCards = true }), Dark(dc, new() { CounterStrip = true }), Dark(dc, new() { ChatBox = true }) }), "no no no");
            var id = new SceneState();
            var i0 = new DateTime(2026, 12, 10, 3, 0, 0, DateTimeKind.Utc);
            id.Observe(sWorld, new SceneSignals(), i0); id.Observe(sWorld, new SceneSignals(), i0.AddSeconds(0.3));
            for (double sec = 1; sec < 30.5; sec += 0.7) id.Observe(sec < 15 ? all["loading"].Stats : dc, new SceneSignals(), i0.AddSeconds(sec));
            Check("dark 29 s: still reading", $"{id.Idle}", "False");
            id.Observe(dc, new SceneSignals(), i0.AddSeconds(31.2));
            Check("dark 30 s: idle", $"{id.Idle}", "True");
            id.Observe(dc, new SceneSignals(), i0.AddSeconds(33.2));
            id.Observe(sWorld, new SceneSignals(), i0.AddSeconds(35.2));
            Check("one pass of the world: reading again at once (before the state settles)", $"{id.Idle} {id.Current != Scene.World}", "False True");
            id.Observe(dc, new SceneSignals(), i0.AddSeconds(35.9));
            Check("...and dark again starts the 30 s over", $"{id.Idle}", "False");
            id.Observe((FrameStats?)null, new SceneSignals(), i0.AddSeconds(70)); id.Observe(dc, new SceneSignals(), i0.AddSeconds(70.7));
            Check("a pass with no frame is never idle", $"{id.Idle}", "False");
            Update.RemoteConfig.Current = Update.RemoteConfig.Parse("""{"scene": {"idle": false}}""");
            var noIdle = new SceneState();
            for (double sec = 0; sec < 40; sec += 0.7) noIdle.Observe(dc, new SceneSignals(), i0.AddSeconds(sec));
            Check("scene.idle off: never idle; on by default", $"{noIdle.Idle} {Update.RemoteConfig.BuiltIn.SceneIdle} {Update.RemoteConfig.Parse("{}").SceneIdle}", "False True True");
            Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
            // the replay's idle stretches from reads.log's scene notes (a replay with --idle leaves their reads out)
            var notes = Path.Combine(Path.GetTempPath(), $"kl-idle-notes-{Environment.ProcessId}.log");
            File.WriteAllLines(notes, new[]
            {
                "02:59:00.0  ··  scene World since 02:59:00; skipped craft_panel (the Kinah counter read)",
                "03:00:00.0  ··  scene Loading (log-only) since 03:00:00; gates nothing, not in scene.gate.states (near-black (90% dark, mean 0.06) and no HUD where the counter and minimap sit)",
                "03:00:20.0  ··  scene Unknown (log-only) since 03:00:20; gates nothing, not in scene.gate.states (no HUD and no rule fits (0 of 3 HUD places drawn, mean 0.06))",
                "03:10:00.0  ··  scene World since 03:10:00; skipped craft_panel (the Kinah counter read)",
                "03:11:00.0  ··  scene Loading (log-only) since 03:11:00; gates nothing, not in scene.gate.states (near-black (90% dark, mean 0.06) and no HUD where the counter and minimap sit)",
                "03:11:10.0  ··  scene World since 03:11:10; skipped craft_panel (the Kinah counter read)",
                "03:12:00.0  ··  scene Unknown (log-only) since 03:12:00; gates nothing, not in scene.gate.states (no HUD and no rule fits (0 of 3 HUD places drawn, mean 0.22))",
                "03:13:00.0  ··  scene World since 03:13:00; skipped craft_panel (the Kinah counter read)",
                "03:20:00.0  ··  screen reads paused: near-black with no HUD since 03:19:30 (mean 0.05, Loading); the scene is looked at every 2 s",
                "03:25:00.0  ··  screen reads resumed after 5.0 min: World, mean 0.40, the HUD drawn in 3 of 3 places",
            });
            var wins = ReplaySignals.IdleWindows(notes, new DateTime(2026, 12, 10));
            File.Delete(notes);
            Check("idle stretches from the notes: dark 10 min yes, 10 s and a lit Unknown no, paused/resumed as logged",
                string.Join(" | ", wins.Select(w => $"{w.From.ToLocalTime():HH:mm:ss}-{w.To.ToLocalTime():HH:mm:ss}")), "03:00:28-03:10:02 | 03:20:00-03:25:02");
        }
        Update.RemoteConfig.Current = keepCfg;

        // the replay bank through the gate: a case has no frame, so it counts exactly as before, gate on or off
        string? bank = null;
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); d != null && bank == null; d = d.Parent)
                if (Directory.Exists(Path.Combine(d.FullName, "tracker", "tests", "replays"))) bank = Path.Combine(d.FullName, "tracker", "tests", "replays");
        if (bank == null) Console.WriteLine("  (replay bank not found from here: its parity is checked by the replay-bank step)");
        else
        {
            var keepDir = CrashLog.DirOverride;
            var keepOut = Console.Out;
            Console.SetOut(TextWriter.Null);   // the table cases print their slots as they read; the bank step shows them
            List<ReplayBank.Result> on, gateOff;
            try
            {
                Update.RemoteConfig.Current = Update.RemoteConfig.BuiltIn;
                on = ReplayBank.Run(bank, settings);
                Update.RemoteConfig.Current = Update.RemoteConfig.Parse("""{"scene": {"gate": false}}""");
                gateOff = ReplayBank.Run(bank, settings);
            }
            finally { Console.SetOut(keepOut); Update.RemoteConfig.Current = keepCfg; CrashLog.DirOverride = keepDir; }
            int same = on.Zip(gateOff).Count(p => p.First.Case == p.Second.Case && p.First.Status == p.Second.Status && p.First.Detail == p.Second.Detail);
            Check("replay bank: every case passes through the gate", $"{on.Count(r => r.Status is "pass" or "skipped")}/{on.Count}", $"{on.Count}/{on.Count}");
            // which ones, and how they counted: the bank's own step never runs when this check fails the parse-test
            foreach (var r in on.Where(r => r.Status is not ("pass" or "skipped"))) Console.WriteLine($"    {r.Case}: {r.Status}: {r.Detail}");
            Check("...and counts the same JSON with scene.gate off", $"{same}/{on.Count} identical", $"{on.Count}/{on.Count} identical");
        }
        return ok;
    }

    /// <summary>The loot list's rows as tracked objects (brief item 2, 2026-10-24): settling, slots, changes in place, the contrast measure.</summary>
    static bool LootRowsTest(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nLoot list rows tracked by their slot (2026-10-24):");
        var t0 = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
        string Show(List<LootPopup.Row> rows) => string.Join(" | ", rows.Select(r => r.IsKinah ? $"{r.Amount} Kina" : $"{r.Name}#{r.Obj}"));
        // fading in: held back until the contrast stops rising, then shown with its object
        var lr = new Session.LootRows(items);
        var a = Show(lr.Feed(new() { new(400, "Raw Leather x1", 0.30) }, t0));
        var b = Show(lr.Feed(new() { new(400, "Raw Leather x1", 0.85) }, t0.AddSeconds(0.7)));
        var c = Show(lr.Feed(new() { new(400, "Raw Leather x1", 0.86) }, t0.AddSeconds(1.4)));
        Check("held while fading in, shown once settled", $"[{a}] [{b}] [{c}]", "[] [] [Raw Leather#1]");
        // Kinah rows pass through as read (two reads agreeing is their own rule)
        Check("a Kinah row passes through", Show(lr.Feed(new() { new(380, "Kina x463", 0.2), new(400, "Raw Leather x1", 0.85) }, t0.AddSeconds(2.1))), "463 Kina | Raw Leather#1");
        // the list moving up as the top row expires: the same rows, the same objects
        var mv = new Session.LootRows(items);
        mv.Feed(new() { new(100, "Raw Leather x1"), new(130, "Spiritstone x1") }, t0);
        Check("the list moves up a slot: same objects", Show(mv.Feed(new() { new(100, "Spiritstone x1") }, t0.AddSeconds(0.7))), "Spiritstone#2");
        // no contrast (a trace, a test): every read counts and the first is shown at once, as before
        var lg = new Session.LootRows(items);
        Check("no contrast: shown on its first read", Show(lg.Feed(new() { new(100, "Raw Leather x1") }, t0)), "Raw Leather#1");
        // a change in place lasting two reads wins; one stray read doesn't
        var ch = new Session.LootRows(items);
        foreach (var (s, txt) in new[] { (0.0, "Orichalcum Ore x1"), (0.7, "Orichalcum Ore x1"), (1.4, "Fine Orichalcum Ore x1") }) ch.Feed(new() { new(200, txt) }, t0.AddSeconds(s));
        var one = Show(ch.Feed(new() { new(200, "Orichalcum Ore x1") }, t0.AddSeconds(2.1)));
        foreach (var s in new[] { 2.8, 3.5 }) ch.Feed(new() { new(200, "Fine Orichalcum Ore x1") }, t0.AddSeconds(s));
        var two = Show(ch.Feed(new() { new(200, "Fine Orichalcum Ore x1") }, t0.AddSeconds(4.2)));
        Check("one stray read: the row's text stands", one, "Orichalcum Ore#1");
        Check("a change lasting two reads: the final text, same row", two, "Fine Orichalcum Ore#1");
        // a row that goes before it settles is unsure
        var un = new Session.LootRows(items);
        un.Feed(new() { new(300, "Raw Leather x1", 0.2) }, t0);
        foreach (var s in new[] { 0.7, 1.4, 2.1 }) un.Feed(new(), t0.AddSeconds(s));
        Check("gone before it settled: unsure", $"{un.Unsure}", "1");

        // the list as the 2026-10-24 footage shows it: a new row takes the bottom slot (1195) and pushes the older ones up a
        // slot (73 px); nothing moves down; a row is up 2.5 s; icons and contrast as measured on real rows
        Console.WriteLine("Loot list rows as a stack, by order and icon (2026-10-24 footage):");
        const ulong IcA = 0xaa55aa55aa55aa55, IcB = 0x00ff00ff00ff00ff, IcC = 0x0f1f3f7ffefcf8f0, IcD = 0x3c7effffff7e3c18;
        LootLine R(int y, string text, ulong icon, double c = 0.6) => new(y, text, c, icon, 0.2, 0.13);
        string Ids(List<LootPopup.Row> rows) => string.Join(" ", rows.Select(r => r.IsKinah ? $"k{r.Amount}" : $"{r.Name}#{r.Obj}"));
        var st = new Session.LootRows(items);
        st.Feed(new() { R(1122, "Raw Leather x1", IcA), R(1195, "Spiritstone x1", IcB) }, t0);
        st.Feed(new() { R(1049, "Raw Leather x1", IcA), R(1122, "Spiritstone x1", IcB), R(1195, "Fresh Fruit x1", IcC) }, t0.AddSeconds(0.5));
        var pushed = Ids(st.Feed(new() { R(976, "Raw Leather x1", IcA), R(1049, "Spiritstone x1", IcB), R(1122, "Fresh Fruit x1", IcC), R(1195, "Riverside Gloves x1", IcD) }, t0.AddSeconds(1.0)));
        Check("a new row pushes three older rows up: the same objects", $"{pushed} · shifted {st.Shifted}", "Raw Leather#1 Spiritstone#2 Fresh Fruit#3 Riverside Gloves#4 · shifted 5");
        // a row that expires leaves the rows below it where they are
        var stay = Ids(st.Feed(new() { R(1049, "Spiritstone x1", IcB), R(1122, "Fresh Fruit x1", IcC), R(1195, "Riverside Gloves x1", IcD) }, t0.AddSeconds(1.5)));
        Check("the top row expires: nothing below moves", stay, "Spiritstone#2 Fresh Fruit#3 Riverside Gloves#4");
        // two identical drops: the new one is the one at the bottom, the old one moved up
        var tw = new Session.LootRows(items);
        tw.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0);
        tw.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(0.5));
        tw.Feed(new() { R(1122, "Spiritstone x1", IcB), R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(1.0));
        var twin = Ids(tw.Feed(new() { R(1122, "Spiritstone x1", IcB), R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(1.5)));
        Check("two identical rows: the new one below, the old one moved up", twin, "Spiritstone#1 Spiritstone#2");
        // a row a slot lower than a row was is never that row moved down
        var dn = new Session.LootRows(items);
        dn.Feed(new() { R(1122, "Spiritstone x1", IcB) }, t0);
        dn.Feed(new() { R(1122, "Spiritstone x1", IcB) }, t0.AddSeconds(0.5));
        dn.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(1.0));
        var down = Ids(dn.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(1.5)));
        Check("a row lower than one was: another row, never it moved down", down, "Spiritstone#2");
        // a Soul row's name scrolls for its whole life: slices of one name are one row and no change of text
        var mq = new Session.LootRows(items);
        foreach (var (s, txt) in new[] { (0.0, "l: Starturtle (Bound) x1"), (0.5, "Starturtle (Bound) x1"), (1.0, "rturtle (Bound) x1"), (1.5, "turtle (Bound) x1"), (2.0, "le (Bound) x1") })
            mq.Feed(new() { R(1195, txt, IcC) }, t0.AddSeconds(s));
        foreach (var s in new[] { 2.5, 3.0, 3.5, 4.0, 4.5 }) mq.Feed(new(), t0.AddSeconds(s));
        Check("a marquee's slices: one row, never \"the final text\"", $"changed {mq.Changed} unsure {mq.Unsure} brief {mq.ShortLived} long {mq.LongLived}", "changed 0 unsure 0 brief 0 long 0");
        // once one read shows "Soul:", every slice of it passes as that soul
        var so = new Session.LootRows(items);
        var souls = new List<string>();
        foreach (var (s, txt) in new[] { (0.0, "Soul: Starturtle (Bound) x1"), (0.5, "l: Starturtle (Bound) x1"), (1.0, "turtle (Bound) x1") })
            souls.Add(Ids(so.Feed(new() { R(1195, txt, IcC) }, t0.AddSeconds(s))));
        Check("a soul row's slices pass as its soul", string.Join(" | ", souls), "Soul: Starturtle (Bound)#0 | Soul: Starturtle (Bound)#0 | Soul: Starturtle (Bound)#0");
        // a long item name scrolling, with its icon: a slice that is part of one item's name names that item
        {
            string? longName = null, slice = null;
            foreach (var it in items.AllItems().Select(i => i.Name).Where(n => n.Length >= 22 && !n.Contains('(') && !n.Contains(':')).Distinct().OrderBy(n => n, StringComparer.Ordinal))
            {
                var tail = it[^13..].TrimStart();
                if (!char.IsLetter(tail[0]) || char.IsUpper(tail[0])) continue;   // a cut word, as a marquee shows it
                var holders = items.Fragment(tail, 40).Where(x => ItemDictionary.Norm(x.Name).Contains(ItemDictionary.Norm(tail))).Select(x => x.Name.ToLowerInvariant()).Distinct().ToList();
                if (holders.Count == 1 && !items.Knows(tail)) { longName = it; slice = tail; break; }
            }
            if (longName == null) Console.WriteLine("  (no long item name on this item list to scroll: skipped)");
            else
            {
                var ln = new Session.LootRows(items);
                var a1 = Ids(ln.Feed(new() { R(1195, slice + " x1", IcA, 0.6) }, t0));
                var a2 = Ids(ln.Feed(new() { R(1195, slice![2..] + " x1", IcA, 0.6) }, t0.AddSeconds(0.5)));
                Check($"\"{slice} x1\" with its icon: {longName}", $"{a1} | {a2}", $"{longName}#1 | {longName}#1");
            }
        }
        // the player's title in the band for a minute: one object, not a row once it has been up 6 s; never unsure every second
        var ti = new Session.LootRows(items);
        var shownTitle = new List<string>();
        string[] tt = { "Vang(", "Vangi", "Vangt", "Vangi", "Vanc", "Vangu" };
        for (int i = 0; i < 60; i++) if (i % 4 != 3) shownTitle.Add(Ids(ti.Feed(new() { new(975 - i % 2, tt[i % tt.Length], 0.3, 0x5a5a5a5a00000000, 0.35, 0.05) }, t0.AddSeconds(i))));
        foreach (var s in new[] { 61, 63, 66 }) ti.Feed(new(), t0.AddSeconds(s));
        Check("the title for 60 s: up over 6 s, not a row, once", $"long {ti.LongLived} unsure {ti.Unsure} brief {ti.ShortLived} shown after 10 s: {shownTitle.Skip(8).Count(x => x.Length > 0)}", "long 1 unsure 0 brief 0 shown after 10 s: 0");
        // read once at full contrast and gone: shown (settled), then not a row: the cross-check is told
        var br = new Session.LootRows(items);
        var told = new List<int>();
        br.NotARow = (obj, why) => told.Add(obj);
        foreach (var (y, txt, ic) in new[] { (1195, "Raw Leather x1", IcA), (1122, "Spiritstone x1", IcB), (1049, "Fresh Fruit x1", IcC) })
        {
            br.Feed(new() { R(y, txt, ic) }, t0); br.Feed(new() { R(y, txt, ic) }, t0.AddSeconds(0.5));
            foreach (var s in new[] { 1.0, 2.5, 4.0 }) br.Feed(new(), t0.AddSeconds(s));
            t0 = t0.AddSeconds(5);
        }
        // read once with its icon: a row (a pass can take over a second, so a real 2.5 s row can be read once; 2026-10-24)
        var once = Ids(br.Feed(new() { R(1195, "Riverside Gloves x1", IcD, 0.6) }, t0));
        foreach (var s in new[] { 0.5, 1.0, 2.0 }) br.Feed(new(), t0.AddSeconds(s));
        Check("read once with its icon: a row all the same", $"{once} · brief {br.ShortLived} unsure {br.Unsure} told {string.Join(",", told)}", "Riverside Gloves#4 · brief 0 unsure 0 told ");
        // read once with no icon, and missing from the read 0.5 s later, the read before 1.5 s earlier: up under 2.5 s, not a row
        t0 = t0.AddSeconds(5);
        br.Feed(new(), t0.AddSeconds(-1.5));
        var flat = Ids(br.Feed(new() { new(1195, "Riverside Gloves x1", 0.6, IcD, 0.2, 0.02) }, t0));
        foreach (var s in new[] { 0.5, 1.0, 2.0 }) br.Feed(new(), t0.AddSeconds(s));
        Check("read once, no icon, up under 2.5 s: not a row, told", $"{flat} · brief {br.ShortLived} unsure {br.Unsure} told {string.Join(",", told)}", "Riverside Gloves#5 · brief 1 unsure 0 told 5");
        // the same with passes 1.3 s apart: it may have been up 2.5 s, so it is a row (time since the read before, not reads)
        t0 = t0.AddSeconds(5);
        br.Feed(new(), t0.AddSeconds(-1.3));
        br.Feed(new() { new(1195, "Riverside Gloves x1", 0.6, IcD, 0.2, 0.02) }, t0);
        foreach (var s in new[] { 1.3, 2.6, 4.0 }) br.Feed(new(), t0.AddSeconds(s));
        Check("read once, no icon, passes 1.3 s apart: a row", $"brief {br.ShortLived} unsure {br.Unsure}", "brief 1 unsure 0");
        // covered by a full-screen window and back: the same row, its time covered not counted
        var cv = new Session.LootRows(items);
        cv.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0);
        cv.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(0.5));
        cv.Reset();
        var back = Ids(cv.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(5.0)));
        var back2 = Ids(cv.Feed(new() { R(1195, "Spiritstone x1", IcB) }, t0.AddSeconds(5.5)));
        Check("covered 4 s and back: the same row", $"{back} {back2} · resumed {cv.Resumed} long {cv.LongLived}", "Spiritstone#1 Spiritstone#1 · resumed 1 long 0");

        // the contrast measure: the same text drawn faint and full; a faint read measures lower, a blank one about nothing
        double Draw(int alpha)
        {
            using var bmp = new System.Drawing.Bitmap(400, 40);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.FromArgb(40, 44, 52));
                using var f = new System.Drawing.Font("Segoe UI", 18, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                using var br = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(alpha, 240, 240, 240));
                g.DrawString("Raw Leather x1", f, br, 80, 8);
            }
            return Session.LootRows.Measure(bmp, new System.Drawing.Point(1000, 500), new System.Drawing.Rectangle(1080, 506, 200, 28)).Contrast;
        }
        double faint = Draw(70), full = Draw(255), none = Draw(0);
        Check("contrast: faint < full, blank ~ 0", $"{faint < full * 0.6} {none < 0.05} {full > 0.3}", "True True True");
        // a row on the picture's bottom edge, well right of its left edge: the old Stride x Height copy read past the
        // bitmap's end here (the 2026-10-24 access violation); the row-by-row copy must measure it like any other row
        {
            using var edge = new System.Drawing.Bitmap(1600, 300);
            using (var g = System.Drawing.Graphics.FromImage(edge))
            {
                g.Clear(System.Drawing.Color.FromArgb(40, 44, 52));
                using var f = new System.Drawing.Font("Segoe UI", 18, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                g.DrawString("Raw Leather x1", f, System.Drawing.Brushes.White, 1380, 272);
            }
            var bottomRight = Session.LootRows.Measure(edge, new System.Drawing.Point(0, 0), new System.Drawing.Rectangle(1380, 272, 220, 28));
            var topLeft = Session.LootRows.Measure(edge, new System.Drawing.Point(0, 0), new System.Drawing.Rectangle(0, 0, 220, 28));
            Check("bottom-right row measured, not an overrun", $"{bottomRight.Contrast > 0.3} {topLeft.Contrast < 0.05}", "True True");
            var feats = Ocr.TemplateMatch.Gray(edge, new System.Drawing.Rectangle(1200, 200, 400, 100), 4, out int fw, out int fh);
            Check("anchor features on a bottom-right rectangle", $"{feats.Length == fw * fh} {fw > 0}", "True True");
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) Draw(255);
        Console.WriteLine($"  (50 draws and measures in {sw.ElapsedMilliseconds} ms)");
        return ok;
    }

    /// <summary>
    /// Lines in the loot list's band that aren't rows (LootNotRow, 2026-10-24): names on screen by the fuzzy rules, and drawn
    /// frames measured the way the live read measures them: a nameplate with no icon and no dark strip is dropped; a real
    /// row with an icon on the strip, a faint one fading in, a cut-off long name, Kinah and bound rows all pass.
    /// </summary>
    static bool LootNotRowTest(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nLoot list lines that aren't rows (2026-10-24):");
        var t0 = new DateTime(2026, 10, 24, 14, 53, 0, DateTimeKind.Utc);
        string Kept(Session.LootNotRow nr, IEnumerable<string> texts, DateTime t) =>
            string.Join(" | ", nr.Filter(texts.Select((x, i) => new LootLine(975 + i * 73, x)).ToList(), t).Select(l => l.Text));

        // (a) names on screen: the nameplate cut by the band's edge, the zone and its campsite's banner
        var na = new Session.LootNotRow(items);
        na.See("Vanguard of Atreia", t0, Session.LootNotRow.Plate);
        na.See("Withered Fairy", t0, Session.LootNotRow.Plate);
        na.See("Pond Starturtle", t0, Session.LootNotRow.Plate);
        na.See("Kraka Footpath", t0, Session.LootNotRow.Zone);
        Check("nameplate fragments go, rows stay", Kept(na, new[] { "Vangi", "Vangt", "Vang(", "Vanc", "Withered Fairy", "Spiritstone x1" }, t0), "Spiritstone x1");
        Check("the zone's campsite banner goes", Kept(na, new[] { "Kraka Footpath Campsite", "Kraka Footpath hmpsite", "Kina x222" }, t0.AddSeconds(1)), "Kina x222");
        Check("bound, soul and cut-off rows of a nameplate's enemy stay",
            Kept(na, new[] { "Starturtle (Bound) x1", "turtle (Bound) x1", "<Soul: Starturtle (Bound)> x1", "itstone x1", "Raw Leather x1" }, t0.AddSeconds(2)),
            "Starturtle (Bound) x1 | turtle (Bound) x1 | <Soul: Starturtle (Bound)> x1 | itstone x1 | Raw Leather x1");
        Check("logged once per text per minute", $"{na.Dropped} {na.Logged}", "7 7");
        Kept(na, new[] { "Vangi", "Kraka Footpath Campsite" }, t0.AddSeconds(8));
        Check("...the same texts again within the minute: dropped, not logged", $"{na.Dropped} {na.Logged}", "9 7");
        // a nameplate last seen more than ten seconds ago is no longer on screen: its name drops nothing
        Check("an old nameplate's name drops nothing", Kept(na, new[] { "Vangi" }, t0.AddSeconds(25)), "Vangi");
        Check("fuzzy: zone whole and starts-with, plate prefix", $"{Session.LootNotRow.Like("Kraka Footpath eampsite", "Kraka Footpath Campsite", false, false)} {Session.LootNotRow.Like("Kraka Footpath Campsite", "Kraka Footpath", false, true)} {Session.LootNotRow.Like("Vangu", "Vanguard of Atreia", true, false)} {Session.LootNotRow.Like("Spiritstone", "Spirit Guardian", true, false)}", "True True True False");

        // drawn frames: a bright world with nameplates over it, the list's translucent dark strip with rows and icons
        using var frame = new System.Drawing.Bitmap(1100, 560, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var origin = new System.Drawing.Point(1500, 900);
        using var font = new System.Drawing.Font("Segoe UI", 28, System.Drawing.FontStyle.Regular, System.Drawing.GraphicsUnit.Pixel);
        // where the recognizer would put each line's box: its ink, measured on the text drawn alone
        System.Drawing.Rectangle Ink(string text, float x, float y, int clipLeft)
        {
            using var solo = new System.Drawing.Bitmap(1100, 560, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g2 = System.Drawing.Graphics.FromImage(solo)) { g2.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit; g2.DrawString(text, font, System.Drawing.Brushes.White, x, y); }
            int l = 9999, t = 9999, r = -1, b = -1;
            for (int yy = 0; yy < solo.Height; yy++) for (int xx = Math.Max(0, clipLeft); xx < solo.Width; xx++) if (solo.GetPixel(xx, yy).A > 60) { l = Math.Min(l, xx); t = Math.Min(t, yy); r = Math.Max(r, xx); b = Math.Max(b, yy); }
            return new System.Drawing.Rectangle(origin.X + l, origin.Y + t, r - l + 1, b - t + 1);
        }
        var boxes = new List<(string Text, System.Drawing.Rectangle Box)>();
        using (var g = System.Drawing.Graphics.FromImage(frame))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            // the world: a smooth bright evening sky on top, a textured bright field lower down
            using (var sky = new System.Drawing.Drawing2D.LinearGradientBrush(new System.Drawing.Rectangle(0, 0, 1100, 560), System.Drawing.Color.FromArgb(150, 160, 170), System.Drawing.Color.FromArgb(120, 140, 120), 90f))
                g.FillRectangle(sky, 0, 0, 1100, 560);
            var rnd = new Random(7);
            for (int i = 0; i < 400; i++)
            {
                int v = rnd.Next(80, 200);
                using var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, v, Math.Min(255, v + 10), v - 20));
                g.FillEllipse(b, rnd.Next(0, 1100), rnd.Next(300, 560), rnd.Next(6, 30), rnd.Next(6, 30));
            }
            // the list's strip: translucent dark, over the field, rows 73 px apart as on Steven's screen
            using (var strip = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(185, 12, 14, 20)))
                g.FillRectangle(strip, 120, 150, 640, 380);
            void Row(string text, int x, int y, int alpha, bool clip = false)
            {
                // the icon: an item's art, textured, in a darker frame
                var icon = new System.Drawing.Rectangle(x - 12 - 42, y + 2, 42, 42);
                using (var frameB = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(alpha, 60, 50, 40))) g.FillRectangle(frameB, icon);
                using (var art1 = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(alpha, 210, 180, 90)))
                using (var art2 = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(alpha, 90, 140, 200)))
                {
                    g.FillEllipse(art1, icon.X + 6, icon.Y + 6, 22, 26);
                    g.FillRectangle(art2, icon.X + 24, icon.Y + 18, 12, 16);
                }
                using var br = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(alpha, 245, 245, 240));
                var state = g.Save();
                // a long name scrolling sideways: its start is cut off by the text area's left edge
                if (clip) g.SetClip(new System.Drawing.Rectangle(x, y - 10, 600, 60));
                float dx = clip ? -70 : 0;
                g.DrawString(text, font, br, x + dx, y);
                g.Restore(state);
                boxes.Add((text, Ink(text, x + dx, y, clip ? x : -1)));
            }
            // a nameplate standing in the band over the sky: no icon, no strip
            using (var gold = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 255, 245, 200)))
                g.DrawString("Vangi", font, gold, 560, 40);
            boxes.Add(("Vangi", Ink("Vangi", 560, 40, -1)));
            // a nameplate over the textured field, off the strip (the field isn't flat, so only its background tells)
            using (var gold = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 255, 245, 200)))
                g.DrawString("Withe", font, gold, 880, 470);
            boxes.Add(("Withe", Ink("Withe", 880, 470, -1)));
            Row("Spiritstone x1", 220, 160, 255);
            Row("Kina x222", 220, 233, 255);
            Row("itstone Fragment x1", 220, 306, 255, clip: true);
            Row("Raw Leathe x1", 220, 379, 80);   // fading in: icon and text at a third of their strength
            Row("Withered Fairy x1", 220, 452, 255);   // an enemy's soul row cut at the left: the enemy's name, on the strip
        }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lines = boxes.Select(b0 => { var m = Session.LootRows.MeasureAll(frame, origin, b0.Box); return new LootLine(b0.Box.Top, b0.Text, m.Contrast, m.Icon, m.Background, m.Spread); }).ToList();
        long ms = sw.ElapsedMilliseconds;
        foreach (var l in lines) Console.WriteLine($"    {l.Text,-22} y {l.Top,4}  contrast {l.Contrast:0.00}  background {l.Background:0.00}  spread {l.Spread:0.000}");
        var nb = new Session.LootNotRow(items);
        Check("drawn: nameplates go, rows on the strip stay", string.Join(" | ", nb.Filter(lines, t0).Select(l => l.Text)), "Spiritstone x1 | Kina x222 | itstone Fragment x1 | Raw Leathe x1 | Withered Fairy x1");
        string Why(string text) { var l = lines.First(x => x.Text == text); var row = LootPopup.Rows(new[] { (l.Top, l.Text) }).First(); return nb.Why(l, row, 0.1, out var d) is { } w ? $"{w} ({d})" : "a row"; }
        Console.WriteLine($"    Vangi: {Why("Vangi")}; Withe: {Why("Withe")}");
        var vangi = lines.First(x => x.Text == "Vangi"); var withe = lines.First(x => x.Text == "Withe");
        Check("the sky: flat, no icon; the field: not flat, off the strip", $"{vangi.Spread <= Session.LootNotRow.FlatSpread} {withe.Spread > Session.LootNotRow.FlatSpread} {withe.Background > 0.3}", "True True True");
        var faint = lines.First(x => x.Text == "Raw Leathe x1"); var full = lines.First(x => x.Text == "Spiritstone x1");
        Check("the faint row: fainter than the full one, still an icon", $"{faint.Contrast < full.Contrast * 0.6} {faint.Spread > Session.LootNotRow.FlatShare * faint.Contrast}", "True True");
        // with no sure row in the read, the strip learned a moment ago stands
        var nc = new Session.LootNotRow(items);
        var kina = lines.First(x => x.Text == "Kina x222");
        nc.Filter(new() { kina, kina with { Top = 300 } }, t0);
        Check("learned strip: a lone nameplate read later goes", string.Join(" | ", nc.Filter(new() { withe, full }, t0.AddSeconds(5)).Select(l => l.Text)), "Spiritstone x1");
        // no strip known at all: only a very bright background is off it; rows with icons stay
        var nd = new Session.LootNotRow(items);
        Check("no strip known: rows with icons stay", string.Join(" | ", nd.Filter(lines.Where(x => x.Text != "Kina x222" && x.Text != "Withe").ToList(), t0).Select(l => l.Text)), "Spiritstone x1 | itstone Fragment x1 | Raw Leathe x1 | Withered Fairy x1");
        // the enemy's nameplate on screen: its name off the strip goes, the same name on the strip with an icon stays
        var ne = new Session.LootNotRow(items);
        ne.See("Withered Fairy", t0, Session.LootNotRow.Plate);
        Check("a nameplate's name on the strip with an icon stays", string.Join(" | ", ne.Filter(lines.Where(x => x.Text is "Withe" or "Withered Fairy x1" or "Kina x222").ToList(), t0).Select(l => l.Text)), "Kina x222 | Withered Fairy x1");
        var ns = new Session.LootNotRow(items);
        ns.See("Drakan Guard Dog", t0, Session.LootNotRow.Plate);
        Check("a soul row with (Bound) read badly stays", Kept(ns, new[] { "Drakan Guard Dog (Boc x1", "Drakan Guard Dog" }, t0), "Drakan Guard Dog (Boc x1");

        // ---- the thresholds against Steven's trace.log of 2026-10-24 12:47 to 13:25 (1,209 title reads, 131 real rows) ----
        {
            var nt = new Session.LootNotRow(items);
            string W(LootLine l) { var row = LootPopup.Rows(new[] { (l.Top, l.Text) }).First(); return nt.Why(l, row, 0.12, out _) ?? "a row"; }
            // real rows at their extremes: spread 0.112 (the least), 0.23 of the contrast (the least), background 0.29 (the most)
            var rowLow = new LootLine(1197, "Orichalcum Orc x1", 0.48, 0x70f070701010101, 0.29, 0.112);
            var rowFaint = new LootLine(1197, "Sapphire Gemstohe x1", 0.69, 0x7070707070f0f07, 0.25, 0.16);
            // the title at its median (spread 0.028, contrast 0.54, background 0.10) and at the (b) edge
            var title = new LootLine(974, "Vangt x1", 0.541, 0xe0fccfe1f0, 0.102, 0.028);
            var edge = new LootLine(974, "Vangi x1", 0.40, 0xe0fccfe1f0, 0.10, 0.05);
            Check("tuned (b)/(c): real rows' extremes stay, the title's median goes", $"{W(rowLow)} | {W(rowFaint)} | {W(title)} | {W(edge)}", "a row | a row | not on the list | not on the list");
            Check("margins: rows' least spread over (b), most background under (c)", $"{0.112 / Session.LootNotRow.FlatSpread:0.0}x {0.23 / Session.LootNotRow.FlatShare:0.0}x {0.12 + Session.LootNotRow.OffStripGap - 0.29:0.00}", "2.2x 1.5x 0.05");
        }

        // ---- (d) static text: the title at one y for seconds, whatever its text and whatever the world behind it ----
        {
            var nd2 = new Session.LootNotRow(items);
            string[] tt = { "Vangi x1", "Vangt x1", "Vqng( x1", "Yang( x1", "Vanga x1", "Vang x1", "Vangu x1" };
            var kept = new List<string>();
            for (int i = 0; i < tt.Length; i++)
            {
                // spread 0.17 (grass behind it: neither flat nor off the strip), a Kina row in the bottom slot
                var read = new List<LootLine> { new(974 + i % 3 - 1, tt[i], 0.5, 0x3fcf4dcf8f070180, 0.10, 0.17), new(1197, "Kina x" + (200 + i), 0.6, 0x7070f0f0f070707, 0.12, 0.27) };
                kept.Add(string.Join("+", nd2.Filter(read, t0.AddSeconds(i * 1.5)).Select(l => l.Text.Split(' ')[0])));
            }
            Check("static: kept until 3 reads over 6 s, then dropped at once", string.Join(" ", kept), "Vangi+Kina Vangt+Kina Vqng(+Kina Yang(+Kina Vanga+Kina Kina Kina");
            Check("...logged once, counted as static", $"{nd2.StaticDropped} {nd2.Logged}", "2 1");
            // a real row moving up into the band from the slot below, its text not an item's own: a row
            var up1 = nd2.Filter(new() { new(1051, "Raw Leathe x1", 0.6, 0xaa55aa55aa55aa55, 0.12, 0.15), new(1124, "Kina x300", 0.6, 0x7070f0f0f070707, 0.12, 0.27) }, t0.AddSeconds(11));
            var up2 = nd2.Filter(new() { new(978, "Raw Leathe x1", 0.6, 0xaa55aa55aa55aa55, 0.12, 0.15), new(1051, "Kina x300", 0.6, 0x7070f0f0f070707, 0.12, 0.27) }, t0.AddSeconds(11.6));
            Check("static: a row moved up into the band stays", string.Join(" | ", up2.Select(l => l.Text)), "Raw Leathe x1 | Kina x300");
            // where rows sit (the bottom slot), a line with its icon stays even when no-icon text stood there for seconds
            var ns2 = new Session.LootNotRow(items);
            for (int i = 0; i < 8; i++)
                ns2.Filter(new() { new(1124, "Kina x300", 0.6, 0x7070f0f0f070707, 0.12, 0.27), i % 2 == 0 ? new(1197, "Kina x" + (500 + i), 0.6, 0x7070f0f0f070707, 0.12, 0.27) : new(1197, "Press F to talk x1", 0.5, 0, 0.10, 0.01) }, t0.AddSeconds(i * 1.5));
            var bottom = ns2.Filter(new() { new(1124, "Kina x300", 0.6, 0x7070f0f0f070707, 0.12, 0.27), new(1197, "Sapphire Gemstohe x1", 0.6, 0x7070707070f0f07, 0.12, 0.16), new(1198, "Talk x1", 0.5, 0, 0.10, 0.01) }, t0.AddSeconds(11.5));
            Check("static in a row slot: the icon row stays, the flat text goes", string.Join(" | ", bottom.Select(l => l.Text)), "Kina x300 | Sapphire Gemstohe x1");

            // the gathering panel's parse skips the title: the panel's item line is its first, and a row above it is kept
            var title = new LootLine(974, "Vangt x1", 0.5, 0x3fcf4dcf8f070180, 0.10, 0.17);
            Check("the panel's parse: the title is ignorable, its labels never", $"{nd2.Ignorable(title, t0.AddSeconds(12))} {nd2.Ignorable(new LootLine(1687, "Success x1", 0.95, 0xf0f0f0f0f0f0f0f, 0.02, 0.13), t0.AddSeconds(12))}", "True False");
            Check("panel cut: by the panel's own spacing, never over the list's rows",
                $"{LootPopup.PanelCut(new[] { 974, 1621, 1687 }, 1687)} {LootPopup.PanelCut(new[] { 1197, 1531, 1687 }, 1531)} {LootPopup.PanelCut(new[] { 1197, 1530, 1621, 1687 }, 1530)} {LootPopup.PanelCut(new[] { 100, 130, 160, 190 }, 160)} {LootPopup.PanelCut(new[] { 100, 130 }, 130)}",
                "1588 1453 1497 85 85");
        }

        // ---- (e) far right of the rows' text column: the player's own nameplate at screen centre ----
        {
            var np = new Session.LootNotRow(items);
            for (int i = 0; i < 3; i++)
                np.Filter(new() { new(1124, "Kina x" + (300 + i), 0.6, 0x7070f0f0f070707, 0.12, 0.27, 1920), new(1197, "Kina x" + (400 + i), 0.6, 0x7070f0f0f070707, 0.12, 0.27, 1920) }, t0.AddSeconds(i));
            var pos = np.Filter(new()
            {
                new(974, "Vangi x1", 0.55, 0x3fcf4dcf8f070180, 0.10, 0.17, 2437),          // the title: 517 px, 7.1 pitches right
                new(1051, "Raw Leathe x1", 0.6, 0xaa55aa55aa55aa55, 0.12, 0.15, 2220),     // 300 px right (a row sliding in): stays
                new(1197, "Sapphire Gemstohe x1", 0.44, 0x3f3f371b3e2e2c18, 0.25, 0.165, 1921),
            }, t0.AddSeconds(3));
            Check("position: the title 7 pitches right of the rows' text goes, rows stay", $"{np.Column} {np.Pitch} | {string.Join(" | ", pos.Select(l => l.Text))}", "1920 73 | Raw Leathe x1 | Sapphire Gemstohe x1");
            var np2 = new Session.LootNotRow(items);
            Check("position: no column known yet, nothing dropped by it", string.Join(" | ", np2.Filter(new() { new(974, "Vangi x1", 0.55, 0x3fcf4dcf8f070180, 0.10, 0.17, 2437) }, t0).Select(l => l.Text)), "Vangi x1");
        }
        Console.WriteLine($"  ({lines.Count} lines measured in {ms} ms)");
        return ok;
    }

    /// <summary>Text sizing, name colours, the name chooser, loot tables against guesses, the loot list's icon verdict (2026-10-23).</summary>
    static bool AccuracyTest(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nText size, name colours, loot tables and icons (2026-10-23):");

        // ---- the chat's enlarging factor from its text height ----
        var ts = new TextScale(2, 36);
        Check("fewer than five words: the configured scale", $"{ts.Observe(new[] { 12.0, 12, 12 })} {ts.Factor}", "False 2");
        Check("12 px text on a 1080p screen: read at 3x", $"{ts.Observe(new[] { 12.0, 12, 12, 13, 11 })} {ts.Factor}", "True 3");
        Check("a small drift in the measure: no change", $"{ts.Observe(new[] { 12.5, 12.5, 12.5, 12.5 })} {ts.Factor}", "False 3");
        var big = new TextScale(2, 36);
        Check("25 px text: never below the configured 2x", $"{big.Observe(Enumerable.Repeat(25.0, 8))} {big.Factor}", "False 2");
        var tiny = new TextScale(2, 36);
        Check("7 px text: no more than 4x", $"{tiny.Observe(Enumerable.Repeat(7.0, 8))} {tiny.Factor}", "True 4");
        // ocr.chat_scale_to_target (2026-10-24): the floor only under 18 px, text at or past the target at most 1.25x
        TextScale Sized() => new(2, 36) { ToTarget = () => true };
        var hi = Sized();
        Check("to target: 29 px chat on 5120x2160 read at 1.25x", $"{hi.Observe(Enumerable.Repeat(29.0, 8))} {hi.Factor}", "True 1.25");
        var k4 = Sized();
        Check("to target: 25 px text read at 1.5x, under the old 2x floor", $"{k4.Observe(Enumerable.Repeat(25.0, 8))} {k4.Factor}", "True 1.5");
        var lo = Sized();
        Check("to target: 12 px text keeps the floor and reads at 3x", $"{lo.Observe(Enumerable.Repeat(12.0, 8))} {lo.Factor}", "True 3");
        var s17 = Sized();
        Check("to target: 17 px text, under 18 px, keeps the 2x floor", $"{s17.Observe(Enumerable.Repeat(17.0, 8))} {s17.Factor}", "False 2");
        var huge = Sized();
        Check("to target: 40 px text read at 1.25x, never more", $"{huge.Observe(Enumerable.Repeat(40.0, 8))} {huge.Factor}", "True 1.25");
        Check("to target: 1.25x at or above the target, quarter steps up", $"{Sized().Want(36)} {Sized().Want(60)} {Sized().Want(32)} {Sized().Want(24.01)} {Sized().Want(19)} {Sized().Want(15)}", "1.25 1.25 1.25 1.5 2 2.5");
        var offTs = new TextScale(2, 36) { ToTarget = () => false };
        Check("switch off: 29 px text keeps the 2x floor", $"{offTs.Observe(Enumerable.Repeat(29.0, 8))} {offTs.Factor}", "False 2");
        var band = new TextScale(3, 36) { ToTarget = () => true, Least = 2 };
        Check("target band: 3x until measured, 2x for 29 px, 3x under 18 px", $"{band.Factor} {band.Want(29)} {band.Want(40)} {band.Want(14)}", "3 2 2 3");

        // ---- OCR sizing switches and their pixel work (2026-10-24; the timed comparison is bench --sizing) ----
        {
            var b0 = Update.RemoteConfig.BuiltIn;
            var e0 = Update.RemoteConfig.Parse("{}");
            var flip = Update.RemoteConfig.Parse("""{"ocr": {"chat_scale_to_target": true, "target_sized": false, "plates_half": false}}""");
            Check("sizing switches: chat off, target and plates on, built in", $"{b0.ChatScaleToTarget} {b0.TargetSized} {b0.PlatesHalf} / {e0.ChatScaleToTarget} {e0.TargetSized} {e0.PlatesHalf}", "False True True / False True True");
            Check("...the site can flip each", $"{flip.Flag("ocr.chat_scale_to_target")} {flip.Flag("ocr.target_sized")} {flip.Flag("ocr.plates_half")}", "True False False");
            // the ink box: the extent of dark pixels with a margin, the whole picture when it covers most of it, none when blank
            using var bw = new System.Drawing.Bitmap(400, 100, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(bw)) { g.Clear(System.Drawing.Color.White); g.FillRectangle(System.Drawing.Brushes.Black, 150, 40, 60, 20); }
            Check("ink box: dark pixels and a margin", $"{TargetReader.InkBox(bw, 10)}", "{X=140,Y=30,Width=80,Height=40}");
            using (var g = System.Drawing.Graphics.FromImage(bw)) g.Clear(System.Drawing.Color.White);
            Check("ink box: a blank picture has none (no recognition)", $"{TargetReader.InkBox(bw, 10)?.ToString() ?? "none"}", "none");
            using (var g = System.Drawing.Graphics.FromImage(bw)) { g.FillRectangle(System.Drawing.Brushes.Black, 2, 2, 3, 3); g.FillRectangle(System.Drawing.Brushes.Black, 395, 95, 3, 3); }
            Check("ink box: dark at both corners is the whole picture", $"{TargetReader.InkBox(bw, 10)}", "{X=0,Y=0,Width=400,Height=100}");
            // the nameplate bars: the half search finds exactly the full scan's bars on a drawn 5120x2160 frame (bars, a
            // plate with no bar, the player's bar, a tall red banner and red specks), dark and bright
            foreach (var bright in new[] { false, true })
            {
                using var fr = KinahLedger.Platform.BenchSizing.DrawFrame(5120, 2160, bright, out _, out _);
                var full = Nameplates.FindBars(fr, false).OrderBy(r => r.Y).ThenBy(r => r.X).ToList();
                var halfBars = Nameplates.FindBars(fr, true);
                Check($"nameplates, {(bright ? "bright" : "dark")} 5120x2160: half search = full scan", $"{halfBars.Count} {full.SequenceEqual(halfBars)}", "5 True");
            }
            // and on random frames at four window sizes: red boxes of every size around the bar limits (0.4% to 1.2% of the
            // height tall), touching, stacked, cut at the area's edge, odd and even places, plus near-red that isn't
            int frames = 0, agree = 0, barsSeen = 0;
            var rr = new Random(2024);
            foreach (var (fw, fh) in new[] { (1920, 1080), (2560, 1440), (3840, 2160), (5120, 2160) })
                for (int k = 0; k < 10; k++)
                {
                    using var fr = new System.Drawing.Bitmap(fw, fh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var g = System.Drawing.Graphics.FromImage(fr))
                    {
                        g.Clear(System.Drawing.Color.FromArgb(40 + k * 10, 60, 50));
                        using var red = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(241, 54, 82));
                        using var near = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(200, 100, 90));
                        for (int i = 0; i < 120; i++)
                        {
                            int bh = rr.Next(1, (int)(fh * 0.016) + 2), bwid = rr.Next(1, (int)(fh * 0.12));
                            int x = rr.Next((int)(fw * 0.08), (int)(fw * 0.92)), y = rr.Next((int)(fh * 0.02), (int)(fh * 0.84));
                            g.FillRectangle(i % 7 == 0 ? near : red, x, y, bwid, bh);
                            // a ragged row under some: runs that start a pixel or two off
                            if (i % 5 == 0) g.FillRectangle(red, x + rr.Next(-3, 4), y + bh, bwid, rr.Next(1, 4));
                        }
                    }
                    var full = Nameplates.FindBars(fr, false).OrderBy(r => r.Y).ThenBy(r => r.X).ToList();
                    var halfBars = Nameplates.FindBars(fr, true);
                    frames++; barsSeen += full.Count;
                    if (full.SequenceEqual(halfBars)) agree++;
                    else Console.WriteLine($"    {fw}x{fh} #{k}: full {string.Join(" ", full)} / half {string.Join(" ", halfBars)}");
                }
            Check($"nameplates, {frames} random frames ({barsSeen} bars): half search = full scan", $"{agree}", $"{frames}");
        }

        // ---- a word's colour from its brightest pixels ----
        int w = 20, h = 10, stride = w * 4;
        var px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4) { px[i] = 30; px[i + 1] = 20; px[i + 2] = 20; px[i + 3] = 255; }   // the chat's dark backing (BGRA)
        for (int y = 3; y < 7; y++) for (int x = 4; x < 16; x++) { int i = y * stride + x * 4; px[i] = 60; px[i + 1] = 180; px[i + 2] = 230; }   // gold letters
        var tc = TextColour.Of(px, stride, w, h, new System.Drawing.Rectangle(0, 0, w, h));
        Check("gold letters on the dark backing", tc is { } t1 ? $"{t1.Colour.R},{t1.Colour.G},{t1.Colour.B}" : "none", "230,180,60");
        Check("a box with no letters in it", TextColour.Of(px, stride, w, h, new System.Drawing.Rectangle(0, 0, 3, 3)) is null ? "none" : "some", "none");
        Check("name words: the verb, counts and Kina are not", string.Join(",", new[] { "Spiritstone", "acquired.", "x2", "1,240", "Kina.", "(Bound)", "Raw" }.Where(TextColour.NameWord)), "Spiritstone,Raw");

        // ---- each grade's colour, learned from names read exactly ----
        var gold = System.Drawing.Color.FromArgb(230, 180, 60); var blue = System.Drawing.Color.FromArgb(80, 140, 240); var white = System.Drawing.Color.FromArgb(225, 225, 225);
        var book = new GradeColours();
        Check("nothing learned: the colour says nothing", $"{book.Agrees("Unique", gold)?.ToString() ?? "null"}", "null");
        var rnd = new Random(7);
        System.Drawing.Color Jitter(System.Drawing.Color c, int d) => System.Drawing.Color.FromArgb(Math.Clamp(c.R + rnd.Next(-d, d + 1), 0, 255), Math.Clamp(c.G + rnd.Next(-d, d + 1), 0, 255), Math.Clamp(c.B + rnd.Next(-d, d + 1), 0, 255));
        for (int i = 0; i < 8; i++) { book.Observe("Unique", Jitter(gold, 12)); book.Observe("Legend", Jitter(blue, 12)); book.Observe("Common", Jitter(white, 8)); }
        Check("gold is Unique, not Legend; white is Common", $"{book.Agrees("Unique", gold)} {book.Agrees("Legend", gold)} {book.Agrees("Common", white)} {book.Agrees("Legend", white)}", "True False True False");
        Check("a dim gold is still gold", $"{book.Agrees("Unique", System.Drawing.Color.FromArgb(150, 117, 39))}", "True");
        Check("a grade not learned yet says nothing", $"{book.Agrees("Rare", gold)?.ToString() ?? "null"}", "null");
        var again = GradeColours.FromJson(book.ToJson());
        Check("kept and read back", $"{again.Learned().Count} {again.Agrees("Unique", gold)}", "3 True");

        // ---- the name chooser: "Kasra Breastplate" is one letter from Kaira (Unique) and Kasia (Legend) ----
        var cp = new ChatParser(items);
        string Item(IEnumerable<KinahLedger.Session.GameEvent> evs) => evs.OfType<KinahLedger.Session.ItemAcquired>().Select(a => items.NameOf(a.ItemId) + (a.Via.Length > 0 ? " (" + a.Via + ")" : "")).FirstOrDefault() ?? "nothing";
        const string misread = "Kasra Breastplate acquired.";
        string snap = Item(cp.Parse(misread, DateTime.UtcNow));
        Check("the two names are as close as each other", string.Join(" | ", items.Near("Kasra Breastplate", 2).Select(c => $"{c.Name} {c.Grade} {c.Distance}")), "Kaira Breastplate Unique 1 | Kasia Breastplate Legend 1");
        cp.Colours = book;
        cp.NoteAccents(new[] { (misread, gold) });
        Check("printed in gold: the Unique one", Item(cp.Parse(misread, DateTime.UtcNow)), "Kaira Breastplate");
        cp.NoteAccents(new[] { (misread, blue) });
        Check("printed in blue: the Legend one", Item(cp.Parse(misread, DateTime.UtcNow)), "Kasia Breastplate");
        var cp2 = new ChatParser(items);
        Check("no colour, nothing else known: the list's closest, as before", Item(cp2.Parse(misread, DateTime.UtcNow)), snap);
        cp2.Likely = () => new[] { "Kasia Breastplate" };
        Check("the enemy's loot table holds one of them: that one", Item(cp2.Parse(misread, DateTime.UtcNow)), "Kasia Breastplate");
        cp2.Likely = () => new[] { "Kaira Breastplate" };
        Check("...and the other way round", Item(cp2.Parse(misread, DateTime.UtcNow)), "Kaira Breastplate");
        var cp3 = new ChatParser(items) { Colours = book };
        cp3.NoteAccents(new[] { ("Kaira Breastplate acquired.", gold) });
        int seenBefore = book.Observed;
        Check("an exact name is never second-guessed", Item(cp3.Parse("Kaira Breastplate acquired.", DateTime.UtcNow)), "Kaira Breastplate");
        Check("...and teaches its grade's colour", $"{book.Observed - seenBefore}", "1");

        // ---- a guess no loot table backs, while fighting enemies whose tables are known ----
        const string cut = "ctral Greatsword acquired.";
        var gp = new ChatParser(items);
        Check("a name cut at the start is guessed", Item(gp.Parse(cut, DateTime.UtcNow)), "Spectral Greatsword (guessed)");
        gp.Fighting = () => new[] { "Abandoned Daeva" };
        Check("fighting an enemy whose table lacks it: held back", $"{Item(gp.Parse(cut, DateTime.UtcNow))} {gp.HeldUnlisted}", "nothing 1");
        gp.Fighting = () => new[] { "Advisor Resana" };
        Check("fighting one whose table has it: counted", Item(gp.Parse(cut, DateTime.UtcNow)), "Spectral Greatsword (guessed)");
        gp.Fighting = () => new[] { "Nobody We Know" };
        Check("an enemy with no table known: counted, as before", Item(gp.Parse(cut, DateTime.UtcNow)), "Spectral Greatsword (guessed)");

        // ---- the loot list's icon verdict ----
        string V(PopupIcons.Verdict? v) => v == null ? "none" : $"{v.Name} {v.Distance:0}";
        Check("one icon clearly closest: named", V(PopupIcons.Decide(new[] { (1L, "Spiritstone", "IconA", 40.0), (2L, "Raw Leather", "IconB", 80.0) })), "Spiritstone 40");
        Check("two icons nearly as close: no answer", V(PopupIcons.Decide(new[] { (1L, "Spiritstone", "IconA", 40.0), (2L, "Raw Leather", "IconB", 45.0) })), "none");
        Check("the closest isn't close enough: no answer", V(PopupIcons.Decide(new[] { (1L, "Spiritstone", "IconA", 90.0) })), "none");
        Check("two items share the icon: no answer", V(PopupIcons.Decide(new[] { (1L, "Fine Odyle", "IconA", 30.0), (2L, "Pure Odyle", "IconA", 30.0) })), "none");
        Check("a tradable and a bound copy share the art: the row's own kind", $"{V(PopupIcons.Decide(new[] { (1L, "Spiritstone", "IconA", 30.0), (2L, "Spiritstone (Bound)", "IconA", 30.0) }))} | {V(PopupIcons.Decide(new[] { (1L, "Spiritstone", "IconA", 30.0), (2L, "Spiritstone (Bound)", "IconA", 30.0) }, bound: true))}", "Spiritstone 30 | Spiritstone (Bound) 30");
        Check("a scrolled name's letters find their item first", items.Fragment("itstone", PopupIcons.MaxCandidates).FirstOrDefault()?.Name ?? "none", "Spiritstone");

        // ---- the text against the icon (2026-10-25: "Accursed or" renamed Accursed Bow by its icon about 105 times) ----
        // scores as trace.log keeps them ("id:distance"), each item's own icon file; what the live read logged that day
        string Sc(params (string Name, double D)[] s) => string.Join(",", s.Select(x => $"{items.Find(x.Name)}:{x.D.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        string L(PopupIcons.Look l) => $"{l.Text} [{(l.By.Length > 0 ? l.By : "as read")}]";
        Check("Accursed Orb and Accursed Bow have icons of their own", $"{IconIndex.KeyOf(items.IconUrl(items.Find("Accursed Orb") ?? 0))} {IconIndex.KeyOf(items.IconUrl(items.Find("Accursed Bow") ?? 0))}", "Icon_WP_OR_0004_T02 Icon_WP_BW_0004_T02");
        Check("a cut name one letter from its item: the text wins over the icon", L(PopupIcons.Replay(items, "Accursed or", Sc(("Accursed Bow", 66), ("Accursed Orb", 95)))), "Accursed Orb x1 [text]");
        Check("...and one slip from its start, two edits from the icon's", L(PopupIcons.Replay(items, "Accursed on", Sc(("Accursed Bow", 68), ("Accursed Orb", 93)))), "Accursed Orb x1 [text]");
        Check("...and the icon agreeing changes nothing", L(PopupIcons.Replay(items, "Accursed or", Sc(("Accursed Orb", 50), ("Accursed Bow", 90)))), "Accursed or [as read]");
        Check("a slice inside one name, the icon on a shorter one: the text wins", L(PopupIcons.Replay(items, "ne Hard Balaur Horn x1", Sc(("Hard Balaur Horn", 69), ("Fine Hard Balaur Horn", 85)))), "Fine Hard Balaur Horn x1 [text]");
        Check("a slice of many names: the icon settles it, as before", L(PopupIcons.Replay(items, "Unbou", Sc(("Unbound Midnight Sun's Rimebow", 56)))), "Unbound Midnight Sun's Rimebow x1 [icon]");
        Check("letters as near two items: the icon settles it", L(PopupIcons.Replay(items, "Accursed on x1", Sc(("Accursed Bow", 60), ("Accursed Orb", 90)))), "Accursed Bow x1 [icon]");
        Check("the icon on an item the text is far from, the text not sure: unsure", L(PopupIcons.Replay(items, "Orichalcum Ore SY", Sc(("Fine Orichalcum Ore", 30), ("Orichalcum Ore", 80)))), "Orichalcum Ore SY [unsure]");
        Check("no sure icon: the text as read", L(PopupIcons.Replay(items, "Accursed or", Sc(("Accursed Bow", 66), ("Accursed Orb", 70)))), "Accursed or [as read]");

        // ---- the miscount report: the last minute only, in trace.log's own form ----
        var rb = new ReportBuffer();
        var r0 = new DateTime(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc);
        rb.Lines("chat", new[] { "Spiritstone acquired." }, r0);
        rb.Counted(r0, "Spiritstone ×1", "chat");
        rb.Lines("chat", new[] { "Acquired 463 Kina." }, r0.AddSeconds(70));
        rb.Lines("list", new[] { "463 Kina" }, r0.AddSeconds(71));
        rb.Counted(r0.AddSeconds(70), "463 Kinah", "chat");
        Check("only the last minute is held", $"{rb.Held.Reads} reads, {rb.Held.Counted} counted", "2 reads, 1 counted");
        var rtmp = TestTemp.Path("kl-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rdir = rb.Write(rtmp, "state", new[] { "a log line" }, r0.AddSeconds(72));
            var traced = File.ReadAllLines(Path.Combine(rdir, "trace.jsonl"));
            using var first = System.Text.Json.JsonDocument.Parse(traced[0]);
            Check("trace.jsonl reads like trace.log", $"{traced.Length} {first.RootElement.GetProperty("k").GetString()} {first.RootElement.GetProperty("l")[0].GetString()}", "2 chat Acquired 463 Kina.");
            Check("no pictures unless the player said yes", $"{Directory.Exists(Path.Combine(rdir, "frames"))} {File.Exists(Path.Combine(rdir, "counted.jsonl"))} {File.Exists(Path.Combine(rdir, "README.txt"))}", "False True True");
        }
        finally { try { Directory.Delete(rtmp, true); } catch { } }
        return ok;
    }

    /// <summary>
    /// What the player is doing, which event and family, the run's edges and where each pickup lands (2026-10-23).
    /// Modelled on Steven's reads of 2026-10-22 and 23 (Accursed Sword, Incursion of the Spirits, Jump Jump, Hidden Lugi,
    /// Urugugu Canyon), other players' names and lines replaced.
    /// </summary>
    static bool EventActivityTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-62} -> {got,-48} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nWhat the player is doing, which event, the run's edges (2026-10-23):");
        try { File.Delete(Path.Combine(CrashLog.Dir, "instances.jsonl")); } catch (Exception) { }
        int n(SessionEngine e, string name) => e.Items.Where(kv => items.NameOf(kv.Key) == name).Sum(kv => kv.Value);
        // where a run's items went: the run (its chat items are set aside since 0.8.18, the reward picture counts them)
        int ri(InstanceRun? r, string name) => r == null ? 0 : r.Items.Concat(r.BoundItems).Concat(r.ChatItems).Where(kv => items.NameOf(kv.Key) == name).Sum(kv => kv.Value);
        string notes() { try { return File.ReadAllText(CrashLog.ReadsPath); } catch (Exception) { return ""; } }
        string Local(DateTime t) => t.ToLocalTime().ToString("HH:mm:ss");
        // a chat window that scrolls: each read shows the last ten lines, so every read lines up with the one before
        (TrackerSession S, Action<DateTime, string[]> Say) Session(DateTime t, string zone)
        {
            var s = new TrackerSession(null, settings, items, "Test") { Vote = false };
            var window = new List<string> { "[Player1] hello", "[Player4] hi" };
            var last = t;
            // the live tracker reads the chat several times a second: the same window is read again every 30 s up to each new line
            void Say(DateTime at, params string[] lines) { while ((at - last).TotalSeconds > 30) { last = last.AddSeconds(30); s.ProcessChat(new List<string>(window), last); } last = at; window.AddRange(lines); if (window.Count > 10) window.RemoveRange(0, window.Count - 10); s.ProcessChat(new List<string>(window), at); }
            s.ApplyZone(zone, t);
            Say(t);   // the first read is history
            return (s, Say);
        }

        // the chat's witnesses, as read (garbled ones from the logs)
        Check("\"joined event\" read garbled still counts", string.Join(" ", new[] { "Hellfire joined event:", "SorkyxA joified event.", "Nesrynn Jodned evento", "Gizmojoined event.", "Regent joined event.-" }.Select(l => EventWitness.Joined(l) ? "y" : "n")), "y y y y y");
        Check("...a player's chat and party lines don't", string.Join(" ", new[] { "[Player5] i joined event", "Ghostt joined the party.", "Joined party.", "Party leadership has been reassigned to" }.Select(l => EventWitness.Joined(l) ? "y" : "n")), "n n n n");
        Check("an event's NPC, read garbled", $"{EventWitness.Npc("[Lugi;Manager] Transform into a Lugi or")?.Event} / {EventWitness.Npc("[Shugo FestivaVManager] Welcome-to the")?.Family} / {EventWitness.Npc("[Storage Manager] I can promise you")?.Npc ?? "none"}", "Hidden Lugi / Shugo Festival / none");
        var said = EventWitness.Read(new[] { "[Player6] go siege soon", "[Shugo Festival Manager] Wel€oms»-the", "Jump Jump tournameng, nyerk!", "[Player7] yippee." });
        Check("the Shugo Festival Manager's words name the game", string.Join(" | ", said.Select(x => $"{x.Source}: {x.Name}")), "chat: Shugo Festival Manager names it: Jump Jump");
        // the header under the minimap, as read on Steven's pictures
        Check("event header: name, then its clock", $"{EventHeader.Find(new[] { (10, "Hidden Lugi"), (40, "Until Event Start"), (60, "01:12") })} / {EventHeader.Find(new[] { (10, "Accursed Sword"), (40, "@ 09:44"), (60, "(0) Remove all Wraith Tombs") })}", "Hidden Lugi / Accursed Sword");
        Check("...not the open world's list of games, nor an expedition", $"{EventHeader.Find(new[] { (10, "Shugo Festival"), (40, "01:15"), (60, "Enter") }) ?? "none"} / {EventHeader.Find(new[] { (10, "Urugugu Canyon"), (40, "Urugugu Canyon") }) ?? "none"} / {EventHeader.Find(new[] { (10, "pants"), (40, "Time Limit") }) ?? "none"}", "none / none / none");

        // Accursed Sword, 2026-10-22 14:31: "joined event" 9 s before the minimap; its rewards at 14:35; out at 14:43
        var a0 = new DateTime(2026, 10, 22, 18, 32, 7, DateTimeKind.Utc);
        var (sa, sayA) = Session(a0.AddMinutes(-2), "Northern Tolbas Forest");
        sayA(a0.AddSeconds(-9), new[] { "Player2 joined event." });
        Check("\"joined event\" alone opens no run", $"{sa.Instances.Open ?? "none"} / {sa.Instances.Pending}", "none / an event");
        sa.ApplyZone("Accursed Sword", a0); sa.UpdateDoing(a0);
        var runA = sa.Instances.Current;
        Check("the minimap names it: the event, its family", $"{runA?.Zone} / {runA?.Event} / {runA?.Family}", "Dimensional Invasion / Accursed Sword / Dimensional Invasion");
        Check("doing now", sa.Doing.Current.Label, "Event · Accursed Sword (Dimensional Invasion)");
        sayA(a0.AddSeconds(183), new[] { "Forgotten Bow acquired.", "Forgotten Pauldrons acquired.", "Riverside Helm acquired.", "Ethereal Cloak acquired.", "Acquired Fine Odyle x4.", "Acquired Odyle x6." });
        sayA(a0.AddSeconds(653), new[] { "Acquired 498 Kina." });
        var keptA = sa.Instances.Snapshot().LastOrDefault();
        Check("its rewards in the run, which starts at the first witness", $"{Local(keptA?.Start ?? default)} {ri(keptA, "Forgotten Bow")} {ri(keptA, "Odyle")} {keptA?.Kinah}", $"{Local(a0.AddSeconds(-9))} 1 6 0");
        Check("then loose Kina before the minimap changed: farming", $"{sa.Engine.Totals().Kinah} / {sa.Instances.Open ?? "closed"} / {sa.Zone}", $"498 / closed / {SessionEngine.UnknownZone}");
        sa.ApplyZone("Northern Tolbas Forest", a0.AddSeconds(655));
        sayA(a0.AddSeconds(670), new[] { "Acquired 236 Kina.", "Refining Stone acquired." });
        Check("...and after it: farming in the zone", $"{sa.Engine.Totals().Kinah} {n(sa.Engine, "Refining Stone")} {sa.Doing.Current.Label}", "734 1 Farming · Northern Tolbas Forest");
        Check("each pickup carries where it landed", sa.RecentPickups(1).FirstOrDefault()?.Where ?? "", "Farming · Northern Tolbas Forest");
        // the rare-drop chime: out in the world only, never a run's reward (Steven, 2026-10-29: every Epic on an event's cards dinged)
        Check("a run's reward doesn't chime, the open world's drop does", string.Join(" ", new[] { "Farming · Northern Tolbas Forest", "Event · Defend Shugo Merchants (Shugo Festival)", "Expedition · Urugugu Canyon · rewards landing", "World boss · Saursus", "Reward screen · Rewards Collected", "Event or expedition", "" }.Select(w => Activity.IsRunLabel(w) ? "run" : "world")), "world run run run run run world");

        // a Daeva Pass level reward over an event's lobby (2026-10-29 13:02:25, Defend Shugo Merchants): its items are the
        // pass's reward, not the run's, and the run's rewards haven't come in, so the lobby is no "event rewards" picture
        var dp0 = new DateTime(2026, 10, 29, 17, 1, 0, DateTimeKind.Utc);
        var (sdp, sayDp) = Session(dp0.AddMinutes(-2), "Destroyed Temple Site");
        sayDp(dp0.AddSeconds(-9), new[] { "Player2 joined event." });
        sdp.ApplyZone("Defend Shugo Merchants", dp0); sdp.UpdateDoing(dp0);
        sdp.Target.MarkReward(dp0.AddSeconds(85), "Daevä Pass Level Reward");
        sayDp(dp0.AddSeconds(87), new[] { "Small Odyle Energy (Bound) acquired.", "Odyle Energy (Bound) acquired.", "Acquired Fine Odyle x2." });
        var runDp = sdp.Instances.CurrentRun;
        Check("a Daeva Pass reward in an event's lobby is the pass's: not the run's items, the run not paid, no event-rewards pictures",
            $"{runDp?.Label} · items {(runDp == null ? -1 : runDp.Items.Values.Sum() + runDp.BoundItems.Values.Sum())} · paid {runDp?.PaidAt != null} · {sdp.Instances.EventPaidWithin(dp0.AddSeconds(90), 20)}",
            "Defend Shugo Merchants (Shugo Festival) · items 0 · paid False · False");
        Check("...the screens that pay for something else", string.Join(" ", new[] { "Daevä Pass Level Reward", "Attendance Rewards", "Achievement Reward", "Quna Shop", "Victory Reward", "" }.Select(t => TrackerSession.NotTheRunsScreen(t) ? "y" : "n")), "y y y y n n");
        {
            // the Daeva Pass level reward opened inside an expedition (2026-11-04 11:25:00, Ferocious Horn Den): its "Reward
            // collected." table of two Odyle Energy slots was read as the run's, the run closed, a phantom run opened, the Odyle
            // filed as its loot. With the title read, the table is the pass's; with the title missed, Odyle Energy on a small
            // table says the same
            var pt0 = new DateTime(2026, 11, 4, 16, 17, 51, DateTimeKind.Utc);
            var pbox = new System.Drawing.Rectangle(0, 0, 10, 10);
            var ode = new List<RewardGrid.Slot>
            {
                new(pbox, "Special", "1", 1, new() { ("Icon_Item_Odenergy_A_002", 69.0), ("Other", 98.0) }),
                new(pbox, "Special", "1", 1, new() { ("Icon_Item_Odenergy_A_001", 66.0), ("Other", 97.0) }),
            };
            // the runs closed or with loot, and whether the open one was paid: a refused table changes none of it
            static string RunsOf(TrackerSession s) => $"{s.Instances.Snapshot().Count} run(s) closed or with loot · open {s.Instances.CurrentRun?.Label ?? "none"} · paid {s.Instances.CurrentRun?.PaidAt != null}";
            var pt = new TrackerSession(null, new Settings(), items, "Test");
            pt.Engine.SetZone("Ferocious Horn Den"); pt.Instances.Zone("Ferocious Horn Den", pt0);
            var ptBefore = RunsOf(pt);
            pt.Target.MarkReward(pt0.AddSeconds(30), "Daeva Pass Level Reward");
            pt.ApplyGrid(ode, pt0.AddSeconds(31));
            Check("a Daeva Pass level reward's table inside an expedition is the pass's: the run goes on unpaid, no phantom run", $"{pt.OtherRewardScreenUp(pt0.AddSeconds(31))} · {(RunsOf(pt) == ptBefore ? "unchanged" : RunsOf(pt))} · {ptBefore}", "True · unchanged · 1 run(s) closed or with loot · open Ferocious Horn Den · paid False");
            var pu = new TrackerSession(null, new Settings(), items, "Test");
            pu.Engine.SetZone("Ferocious Horn Den"); pu.Instances.Zone("Ferocious Horn Den", pt0);
            var puBefore = RunsOf(pu);
            pu.ApplyGrid(ode, pt0.AddSeconds(31));
            Check("...and with its title missed, Odyle Energy on a small table says the same", RunsOf(pu) == puBefore ? "unchanged" : RunsOf(pu), "unchanged");
        }
        {
            // the Daeva Pass Level Reward opened over Accursed Sword's rewards (Steven, 2026-11-11 09:34:27): its window garbled
            // the chat a second before its title was read, the settle dated its "Acquired Unknown Fissure Challenge Ticket
            // (Bound) x2." from the garbling and filed it as the run's loot, and the x1 line, set aside as the pass's, went to
            // farming's loot. Both are the pass's reward: neither the run's nor a drop (the reads as traced)
            var fx0 = new DateTime(2026, 11, 11, 14, 32, 50, DateTimeKind.Utc);
            var (sfx, sayFx) = Session(fx0.AddMinutes(-1), "Dawn Legion Base");
            sfx.ApplyZone("Accursed Sword", fx0); sfx.UpdateDoing(fx0);
            sayFx(fx0.AddSeconds(80), new[] { "[Player1] about PvP, without telling me you know", "nothing." });
            var fr = fx0.AddSeconds(96);   // 09:34:26.8
            string[] chatFx = { "Riverside Orb acquired.", "Forgotten Pauldrons acquired.", "Forgotten Gloves acquired.", "Acquired Radiant Odyle x2.", "Pure Odyle acquired.", "Acquired Fine Odyle x2.", "Acquired Odyle x6.", "Acquired Refining Stone x6.", "[Milet] we are g etting there", "[Natty] role play?" };
            sfx.ProcessChat(chatFx.ToList(), fr);
            sfx.ProcessChat(chatFx.ToList(), fr.AddSeconds(0.4));
            sfx.ProcessChat(new List<string> { "IMembersh", "Grants A", "Grants Ac", "Max Odyl", "Grants A" }, fr.AddSeconds(0.9));
            sfx.ProcessChat(new List<string> { "Membershil", "Grants Ac", "Grants Ac", "Max Odyl", "Grants Ac" }, fr.AddSeconds(1.1));
            sfx.Target.MarkReward(fr.AddSeconds(1.95), "Daeva Pass Level Reward");
            var clean = new List<string> { "Acquired Fine Odyle x2.", "Acquired Odyle x6.", "Acquired Refining Stone x6.", "[Milet] we are g etting there", "[Natty] role play?", "[Blembly] \"inflated cp\" what", "Unknown Fissure Challenge Ticket (Bound)", "acquired.", "Acquired Unknown Fissure Challenge Ticket", "(Bound) x2." };
            foreach (var dt in new[] { 2.33, 2.58, 2.88, 3.19, 3.48 }) { sfx.Target.MarkReward(fr.AddSeconds(dt), "Daeva Pass Level Reward"); sfx.ProcessChat(new List<string>(clean), fr.AddSeconds(dt)); }
            sfx.ProcessChat(clean.Skip(1).Append("[HimiTosi] any one can kill any one in pvp").ToList(), fr.AddSeconds(4.45));
            sfx.FlushVotes(fr.AddSeconds(6));
            const string ticket = "Unknown Fissure Challenge Ticket";
            int InRun(InstanceRun? r) => r == null ? -1 : r.Items.Concat(r.BoundItems).Concat(r.ChatItems).Where(kv => Unbound(items.NameOf(kv.Key)) == ticket).Sum(kv => kv.Value);
            int Farmed() => sfx.Engine.Items.Concat(sfx.Engine.ItemsBound).Where(kv => Unbound(items.NameOf(kv.Key)) == ticket).Sum(kv => kv.Value);
            var fxRun = sfx.Instances.CurrentRun ?? sfx.Instances.Snapshot().LastOrDefault(r => r.Event == "Accursed Sword");
            Check("a Daeva Pass reward that garbled the chat over an event: not the run's, not a drop, still the pass's",
                $"run {InRun(fxRun)} · farming {Farmed()} · run's Pure Odyle {fxRun?.Items.Concat(fxRun.ChatItems).Where(kv => items.NameOf(kv.Key) == "Pure Odyle").Sum(kv => kv.Value)}",
                "run 0 · farming 0 · run's Pure Odyle 1");
            static string Unbound(string n) => n.EndsWith(" (Bound)") ? n[..^8] : n;
        }
        {
            // the overall count goes on across zones and starts over only after a break (Steven, 2026-11-11: "stay active and
            // stop resetting the timer until you've taken a break")
            var bk0 = new DateTime(2026, 11, 11, 14, 0, 0, DateTimeKind.Utc);
            var (sbk, sayBk) = Session(bk0.AddMinutes(-1), "Southern Tolbas Forest");
            sbk.AllView = new SessionEngine(items); sbk.AllView.SetZone("Southern Tolbas Forest");
            int breaks = 0;
            sbk.OverallRestart += _ => { breaks++; var a = sbk.FreshAll ?? new SessionEngine(items); if (sbk.FreshAll == null) a.SetZone(sbk.Zone); sbk.AllView = a; };
            sayBk(bk0, new[] { "Acquired 111 Kina." });
            sbk.ApplyZone("Eastern Tolbas Forest", bk0.AddMinutes(2));
            sayBk(bk0.AddMinutes(10), new[] { "Acquired 188 Kina." });
            string at10 = $"{breaks} {sbk.AllView.Kinah} {sbk.ZoneView.Kinah}";
            sayBk(bk0.AddMinutes(10 + TrackerSession.BreakMinutes + 1), new[] { "Acquired 239 Kina." });
            Check("the overall count: across a zone change and 8 min idle it goes on; after a break it starts over",
                $"{at10} · {breaks} {sbk.AllView.Kinah}", "0 299 188 · 1 239");
            // into the Abyss and back out: each crossing starts it over; a town in between is still the world
            var ab = bk0.AddMinutes(30);
            sbk.ApplyZone("Chaotic Middle Reshanta", ab);
            sayBk(ab.AddMinutes(1), new[] { "Acquired 500 Kina." });
            string inAbyss = $"{breaks} {sbk.AllView.Kinah}";
            sbk.ApplyZone("Chaotic Upper Reshanta", ab.AddMinutes(2));
            // 0.10.70: a crossing counts once it holds a minute (Steven, 2026-11-13: "we gotta stop switching between zones");
            // a few seconds over the edge and back starts nothing over
            sbk.ApplyZone("Southern Tolbas Forest", ab.AddMinutes(4));
            sayBk(ab.AddMinutes(4.2), new[] { "Acquired 70 Kina." });
            sbk.ApplyZone("Chaotic Upper Reshanta", ab.AddMinutes(4.4));
            string flicker = $"{breaks} {sbk.AllView.Kinah}";
            sbk.ApplyZone("Southern Tolbas Forest", ab.AddMinutes(6));
            sayBk(ab.AddMinutes(6.5), new[] { "Acquired 90 Kina." });
            sbk.ApplyZone("Southern Tolbas Forest", ab.AddMinutes(7.1));
            Check("...into the Abyss it starts over, within it it goes on, a moment over the edge and back nothing, back out for a minute it starts over (from the first read out)",
                $"{inAbyss} · {flicker} · {breaks} {sbk.AllView.Kinah}", "2 500 · 2 570 · 3 90");
            // the Abyss's areas, as the minimap names them (Steven, 2026-11-13: 0.10.68 knew none of them), are one zone, "Abyss":
            // walking from one to the next starts nothing over and the count and the zone view say "Abyss"
            var ab2 = ab.AddMinutes(10);
            sbk.ApplyZone("Sulfur Tree Island", ab2);
            sayBk(ab2.AddMinutes(1), new[] { "Acquired 501 Kina (Bound)." });
            sbk.ApplyZone("Devastated Remnants", ab2.AddMinutes(2));
            sayBk(ab2.AddMinutes(3), new[] { "Acquired 631 Kina (Bound)." });
            sbk.ApplyZone("Black Fragments Area - Lonely Island", ab2.AddMinutes(4));
            Check("...every Abyss area is the zone Abyss: one count, its kills' bound Kina in it",
                $"{breaks} {sbk.Zone} {sbk.ZoneView.Zone} {sbk.AllView.Kinah} {sbk.ZoneView.Kinah} | {string.Join(",", sbk.Engine.ZoneSnapshot().Keys.Where(k => k.Contains("Sulfur") || k.Contains("Remnants") || k.Contains("Fragments")))}",
                "4 Abyss Abyss 1132 1132 | ");
        }
        {
            // Poko's Skin Bundle from an Orichalcum Ore node (reads.log 2026-11-11 13:51:36, Steven: "ayyy at least i got a poko
            // bundle"; "the item has no value but its coveted"): it was taken for a box and for a name no list knows, so it
            // never counted. Now a rare find on Gathering: counted, not a node, not a box being opened, rare though unpriced.
            var pk0 = new DateTime(2026, 11, 11, 18, 51, 20, DateTimeKind.Utc);
            var (spk, _) = Session(pk0.AddMinutes(-1), "Western Cantas Valley");
            // the chat as it grew over three reads (each read the whole box, the new lines under the old)
            var pkChat = new List<string> { "[EffyG] I'm tired of these fkn bots coming to", "the odyle I'm farming", "Orichalcum Ore acquired." };
            spk.ProcessChat(new List<string>(pkChat), pk0);
            pkChat.Add("Poko's Skin Bundle (Bound) acquired.");
            spk.ProcessChat(new List<string>(pkChat), pk0.AddSeconds(16));
            pkChat.AddRange(new[] { "[EffyG] instead of the one right next to me", "that's not touched", "Orichalcum Ore acquired." });
            spk.ProcessChat(new List<string>(pkChat), pk0.AddSeconds(17.5));
            spk.FlushVotes(pk0.AddSeconds(25));
            long pid = items.IdOf("Poko's Skin Bundle (Bound)");
            var find = GatheringCatalog.Find(items.NameOf(pid));
            long bundles = spk.Engine.Items.GetValueOrDefault(pid) + spk.Engine.ItemsBound.GetValueOrDefault(pid);
            var finds = spk.Engine.SkillSnapshot().GetValueOrDefault(GatherFamily.Find);
            {
                // Wrathful Ego's table slot, as the live read voted it (2026-11-13 12:11 Fire Temple): its own icon closest at 48, the
                // lookalike icons of Wrathful Will and Mind within a quarter, so the picture alone can't call it; the chat named it
                static RewardGrid.Slot EgoSlot() => new(new System.Drawing.Rectangle(0, 0, 135, 135), "Unique", "", 1,
                    new() { ("Icon_Item_Material_Craft_Draconic_L_lv3_04", 48), ("Icon_Item_Material_Craft_Draconic_L_lv2_04", 52), ("Icon_Item_Material_Craft_Draconic_L_lv1_04", 55) });
                var alone = TrackerSession.SlotName(items, EgoSlot());
                var byChat = TrackerSession.SlotName(items, EgoSlot(), n => n == "Wrathful Ego");
                // ...and the whole way: the chat's line in a Fire Temple run, then its table with that slot: the run has its Wrathful Ego
                var we0 = new DateTime(2026, 11, 13, 17, 10, 0, DateTimeKind.Utc);
                var (swe, _) = Session(we0.AddMinutes(-6), "Fire Temple");
                swe.ApplyZone("Fire Temple", we0.AddMinutes(-5)); swe.UpdateDoing(we0.AddMinutes(-5));
                var weChat = new List<string> { "[Player1] pull", "Wrathful Ego acquired." };
                for (int i = 0; i < 3; i++) swe.ProcessChat(new List<string>(weChat), we0.AddSeconds(i * 0.4));
                swe.FlushVotes(we0.AddSeconds(2));
                swe.ApplyGrid(new List<RewardGrid.Slot> { EgoSlot() }, we0.AddSeconds(4));
                var weRun = swe.Instances.CurrentRun ?? swe.Instances.Snapshot().LastOrDefault();
                long egoId = items.IdOf("Wrathful Ego");
                long egoInRun = weRun == null ? -1 : weRun.Items.Concat(weRun.BoundItems).Where(kv => items.NameOf(kv.Key).StartsWith("Wrathful Ego")).Sum(kv => kv.Value);
                Check("a table slot two lookalike icons can't call, which the chat named with the table (Wrathful Ego): named by the chat, counted once",
                    $"{alone ?? "none"} | {byChat ?? "none"} | run {egoInRun}", "none | Wrathful Ego | run 1");
            }
            Check("Poko's Skin Bundle from a node: one, a rare find (not a node), rare though unpriced, its icon from the extras",
                $"{bundles} {find?.AnyNode} {finds?.Items} {finds?.Nodes} {RareGate.IsRare(items, pid, false)} {items.Get(pid)?.Icon.Length > 0} {GatheringCatalog.IsFindLine("Poko's Skin Bundle (Bound) acquired.")}",
                "1 True 1 0 True True True");
        }
        {
            // the 2026-11-25 patch names (data/extra-items.json): each resolves from its name, to its own name
            string[] names = { "Growth Pet Chest (Bound)", "Skin Chest (10 times) (Bound)", "Sync Stone (Unique) (Bound)", "Customization Voucher (Bound)",
                "Appearance Change Voucher (7 Days) (Bound)", "Wrathful Material Selection Chest (Bound)", "Corroded Decontamination Facility Coin" };
            var got = names.Select(n => items.NameOf(items.IdOf(n))).ToArray();
            Check("the 2026-11-25 patch's items resolve to their own names", string.Join(" | ", got), string.Join(" | ", names));
        }
        {
            // the 2026-12-16 patch names (data/extra-items.json): each resolves from its name, to its own name
            string[] names = { "Festive Bell (Event)", "Snowflake Crystal (Event)", "Transfer Stone (Heroic) (Bound)", "Oath Coin: Season 2", "Daeva Pass Shop Coin: Season 2", "Ancient Treasure Selection Chest (Bound)", "Ancient Spirit Armor Selection Chest I (Bound)", "Ancient Spirit Weapon Selection Chest (Bound)", "Hidden Radiant Snowflake Key (Event)", "Key: Hidden Cube (Bound)", "Small Odyle Energy of Gratitude (Bound)", "Wrath Materials Selection Chest (Bound)", "Devotion Rune Chest (Bound)", "Exciting First Step Coin", "Slow But Steady Coin", "Taking Flight Coin", "Fighting Spirit Belt Enhance Scroll (Bound)", "Happy Holidays Firecrackers (Bound)", "Mysterious Crystal (Bound)", "Mysterious Odyle Bundle (Bound)", "Emote: Jingle Bells (Bound)", "Emote: Sparkling Winter Night (Bound)", "Holiday Gift Pouch Wings (Bound)", "Festive Ribbon Wings (Bound)", "Wool Felt Reindeer Wings (Bound)", "Sweet Dreamy Cloud Wings (Bound)", "Appearance Change Voucher (Bound)", "Sync Stone (Bound)" };
            var got = names.Select(n => items.NameOf(items.IdOf(n))).ToArray();
            Check("the 2026-12-16 patch's items resolve to their own names", string.Join(" | ", got), string.Join(" | ", names));
        }
        {
            // the 2026-12-23 patch (data/extra-items.json): Dying Dramata's Nest's own rewards and the Ancient Spirit weapons
            string[] names = { "Ancient Spirit Guard", "Ancient Spirit Greatsword", "Ancient Spirit Longsword", "Ancient Spirit Dagger", "Ancient Spirit Bow", "Ancient Spirit Spellbook", "Ancient Spirit Orb", "Ancient Spirit Mace", "Ancient Spirit Staff", "Sealed Dramata Nest Wings", "Artwork: Wrathful Dying Dramata's Nest", "Marchutan Fragment: Dying Dramata's Nest (Bound)", "Substance Change Voucher: Dying Dramata's Nest (Bound)" };
            var got = names.Select(n => items.NameOf(items.IdOf(n))).ToArray();
            Check("the 2026-12-23 patch's items resolve to their own names", string.Join(" | ", got), string.Join(" | ", names));
            // ...and the rest of the patch: the new chests, the ticket and the Brawler's weapon (extras), and the pieces the
            // built-in list already knows by the game's ids (Ancient Spirit Helm/Greaves, the Noble/Horned/Celestial/Demonic
            // Dragon Lord guards, helms and greaves, Durvati's guard and armor, Superior Life Potion)
            string[] more = { "Dying Dramata's Nest: Armor Selection Chest (Bound)", "Ancient Spirit Armor Selection Chest (Bound)", "Dying Dramata's Nest Exploration Challenge Ticket (Bound)", "Ancient Spirit Fist",
                "Ancient Spirit Helm", "Ancient Spirit Greaves", "Noble Dragon Lord Guard", "Noble Dragon Lord Helm", "Noble Dragon Lord Greaves", "Horned Dragon Lord Guard", "Horned Dragon Lord Helm", "Horned Dragon Lord Greaves",
                "Celestial Dragon Lord Guard", "Celestial Dragon Lord Helm", "Demonic Dragon Lord Greaves", "Durvati Guard", "Durvati Breastplate", "Durvati Helm", "Superior Life Potion (Bound)" };
            Check("the rest of the 2026-12-23 patch's items resolve to their own names", string.Join(" | ", more.Select(n => items.NameOf(items.IdOf(n)))), string.Join(" | ", more));
            Check("...the gear the built-in list knows has its game ids", string.Join(" ", more.Skip(4).Where(n => items.IdOf(n) <= 0)), "");
            // an Ancient Spirit weapon is never the Ancient Spirit Ring (2026-12-22's loot list: "Ancient Spirit Fist" is three
            // letters from "Ancient Spirit Ring", inside the snap budget, so the Brawler's weapon was counted as the ring), and a
            // one-letter misread of one finds the weapon
            long ring = items.IdOf("Ancient Spirit Ring");
            string[] weapons = { "Ancient Spirit Fist", "Ancient Spirit Orb", "Ancient Spirit Bow", "Ancient Spirit Mace", "Ancient Spirit Staff", "Ancient Spirit Guard", "Ancient Spirit Dagger" };
            Check("an Ancient Spirit weapon never snaps to the Ancient Spirit Ring", string.Join(" ", weapons.Where(n => items.IdOf(n) == ring)), "");
            string[] misreads = { "Ancient Spirit Flst", "Ancient Spirit 0rb", "Ancient Spirit Mace.", "Ancient Spirlt Staff" };
            Check("...and a misread of one is the weapon", string.Join(" | ", misreads.Select(m => items.Match(m).Id is long mid ? items.NameOf(mid) : "none")),
                "Ancient Spirit Fist | Ancient Spirit Orb | Ancient Spirit Mace | Ancient Spirit Staff");
        }
        {
            // the 2026-12-30 patch names (data/extra-items.json, data/skins.json), and two from November and early December: each resolves from its name, to its own name,
            // and the Middle Abyss stone is never the Lower Abyss one
            string[] names = { "Middle Abyss Rift Stone", "Middle Abyss Rift Stone (Bound)", "Wanderer's Coin", "Instant Clear Ticket: Ascension Trial (Bound)",
                "Happy New Year Combat Support Chest (Event)", "Happy New Year Growth Support Chest (Event)", "2027 Party Glasses (Skin: Eyes) (Bound)",
                "Rare Theostone Selection Chest (Bound)", "Creepy Night Cat Wings (Bound)" };
            var got = names.Select(n => items.NameOf(items.IdOf(n))).ToArray();
            Check("the 2026-12-30 patch's items resolve to their own names", string.Join(" | ", got), string.Join(" | ", names));
            Check("...and a Middle Abyss Rift Stone is not a Lower Abyss one", (items.IdOf("Middle Abyss Rift Stone") == items.IdOf("Lower Abyss Rift Stone")).ToString(), "False");
        }
        {
            // Season 2 (2026-12-16): its new rewards resolve to their own names, and an item the game renamed ("was") is the
            // same item under either name, with the id it had before (so runs saved before the rename still name it)
            string[] s2 = { "Marchutan Fragment: Cradle of Nihility (Bound)", "Substance Change Voucher: Submerged Life Temple (Bound)", "Ancient Treasure Selection Chest (Bound)",
                "Small Odyle Energy of Gratitude (Bound)", "Arcana: Scales of Punishment (Bound)", "Wrathful Curse (Bound)", "Rampaging Fearsome Mind (Bound)", "Ancient Spirit Breastplate", "Afflicted Bakarma Gauntlet" };
            Check("Season 2's rewards resolve to their own names", string.Join(" | ", s2.Select(n => items.NameOf(items.IdOf(n)))), string.Join(" | ", s2));
            long now = items.IdOf("Substance Change Voucher: Cradle of Nihility (Bound)"), before = items.IdOf("Gear Change Voucher: Cradle of Nihility (Bound)");
            Check("a renamed reward: the new name and the old one are one item, named the new way",
                $"{now == before} {items.NameOf(before)} {items.Get(now)?.Tradable}",
                "True Substance Change Voucher: Cradle of Nihility (Bound) False");
            // a new Arcana card comes from using its "Arcana:" item, never a pickup of its own
            Check("a Season 2 Arcana card comes from using its Arcana item", items.UsedFrom("Scales of Indomitability") ?? "none", "Arcana: Scales of Indomitability (Bound)");
        }
        {
            // the Daeva Pass window over the chat, its title read only after the chat settled (reads.log 2026-11-11 15:13:05 to
            // 15:13:06.8; Steven: "daeva pass reward counted towards my gathered loot in the bag"): its own words in the chat's
            // place open it, so the settle's Battle Enhance Scroll and Odyle Energy are the pass's
            var pw0 = new DateTime(2026, 11, 11, 20, 12, 59, DateTimeKind.Utc);
            var (spw, _) = Session(pw0.AddMinutes(-1), "Western Cantas Valley");
            var pwChat = new List<string> { "[Ashivera] stone", "Acquired Orichalcum Ore x2.", "[2C] ill be sticking with this for a awhile", "[CharlieNyerk] ye", "[LaJoker] [+15 Splendent Wise Dragon Lord", "Staff]", "[CharlieNyerk] We wont be getting next tier", "for atleast 1+ month from now" };
            spw.ProcessChat(new List<string>(pwChat), pw0);
            spw.ProcessChat(new List<string>(pwChat), pw0.AddSeconds(3));
            var pwGarble = new List<string> { "Membershil", "Grants Ac", "Grants Ac", "Max Odyl", "Grants Ac" };
            spw.ProcessChat(new List<string>(pwGarble), pw0.AddSeconds(6.2));
            var pwAfter = pwChat.Skip(3).Concat(new[] { "Acquired Orichalcum Ore x2.", "Battle Enhance Scroll (Bound) acquired.", "Odyle Energy (Bound) acquired." }).ToList();
            spw.ProcessChat(new List<string>(pwAfter), pw0.AddSeconds(7.1));
            spw.ProcessChat(new List<string>(pwAfter), pw0.AddSeconds(7.7));
            spw.Target.MarkReward(pw0.AddSeconds(7.8), "Daeva PassLevel Reward 0");
            spw.ProcessChat(new List<string>(pwAfter), pw0.AddSeconds(8.0));
            spw.FlushVotes(pw0.AddSeconds(12));
            int PwFarmed(string n) => spw.Engine.Items.Concat(spw.Engine.ItemsBound).Where(kv => items.NameOf(kv.Key).StartsWith(n)).Sum(kv => kv.Value);
            Check("a Daeva Pass reward settled before the window's title was read: the pass's, not farming",
                $"scroll {PwFarmed("Battle Enhance Scroll")} · energy {PwFarmed("Odyle Energy")} · window read {PickupCheck.IsPassWindowRead(pwGarble)} · chat {PickupCheck.IsPassWindowRead(new[] { "[Bob] Membership", "Grants Ac" })}",
                "scroll 0 · energy 0 · window read True · chat False");
        }
        {
            // the Kills panel (a click on "kills" on Farming): an enemy killed with no named drop crashed it (crash.log 2026-11-11
            // 14:53:19, NullReferenceException in BuildKills: the empty drop's name was null)
            var none = new SessionEngine.MobStats { Name = "Gentle Papis", KinahDrops = 4, Kinah = 1_200 };
            var unnamed = new SessionEngine.MobStats { Name = "Cairn Tog", KinahDrops = 3, Kinah = 900, Drops = new() { [999_999_999] = 2 } };
            var some = new SessionEngine.MobStats { Name = "Abyss Drakan Striker", KinahDrops = 8, Kinah = 9_536, Drops = new() { [1] = 2 } };
            string? NameOf(long id) => id == 1 ? "Thick hide" : null;
            Check("the Kills panel's small print: no drop, an unnamed drop, a named one",
                $"{MainWindow.KillsSub(none, NameOf)} | {MainWindow.KillsSub(unnamed, NameOf)} | {MainWindow.KillsSub(some, NameOf)}",
                "300 Kinah a kill | 300 Kinah a kill | 1,192 Kinah a kill · drops Thick hide 1 in 4");
        }

        // out of an event, then nothing for half an hour (2026-10-30 11:05:23, Defend Shugo Merchants: "rewards that land in the
        // next 45 s are still its own", and it stayed "rewards landing" until the next event closed it at 11:36:34). The time
        // for rewards runs out on the clock, with no pickup or zone change to notice it, and what is picked up after is farming
        // dated before the other cases: runs are kept on disk across sessions, and theirs pick runs by date
        var ql = new DateTime(2026, 10, 1, 15, 3, 0, DateTimeKind.Utc);
        var (sql, sayQl) = Session(ql.AddMinutes(-2), "Northern Tolbas Forest");
        sayQl(ql.AddSeconds(-9), new[] { "Player2 joined event." });
        sql.ApplyZone("Defend Shugo Merchants", ql); sql.UpdateDoing(ql);
        sayQl(ql.AddSeconds(100), new[] { "Forgotten Bow acquired.", "Riverside Helm acquired.", "Acquired Fine Odyle x4." });
        var qLeft = ql.AddSeconds(140);
        sql.ApplyZone("Northern Tolbas Forest", qLeft); sql.UpdateDoing(qLeft);
        Check("out of the event: its rewards may still land", sql.Doing.Current.Label, "Event · Defend Shugo Merchants (Shugo Festival) · rewards landing");
        sayQl(qLeft.AddMinutes(10), Array.Empty<string>());
        Check("ten idle minutes later the run is closed by the clock, not left open for the next pickup", $"{sql.Instances.Open ?? "closed"} / {sql.Instances.Snapshot().LastOrDefault()?.Ended} / {sql.Doing.Current.Label.Contains("rewards landing")}", "closed / time for rewards over / False");
        sayQl(qLeft.AddMinutes(10).AddSeconds(20), new[] { "Acquired 236 Kina.", "Refining Stone acquired." });
        Check("...and the open world's pickups after it are farming", $"{sql.Engine.Totals().Kinah} {n(sql.Engine, "Refining Stone")} {sql.Doing.Current.Label} / {sql.RecentPickups(1).FirstOrDefault()?.Where}", "236 1 Farming · Northern Tolbas Forest / Farming · Northern Tolbas Forest");

        // Hidden Lugi with a minimap that can't be read: the chat opens the run, the drops are the run's, not farming
        var h0 = new DateTime(2026, 10, 23, 15, 1, 3, DateTimeKind.Utc);
        var (sh, sayH) = Session(h0.AddMinutes(-2), "Ruin Exploration Campsite");
        sayH(h0.AddSeconds(-5), new[] { "Player3 joined event." });
        sh.ApplyZone(SessionEngine.UnknownZone, h0);
        sayH(h0.AddSeconds(50), new[] { "[Lugi Manager] Transform into a Lugi or", "Shugo, and weed out the fakes, nyerk!" });
        Check("Unknown zone: the event's NPC opens the run", $"{sh.Instances.Current?.Label} / {sh.Instances.Current?.Kind}", "Hidden Lugi (Shugo Festival) / Event");
        sayH(h0.AddSeconds(300), new[] { "Forgotten Cloak acquired.", "Acquired Fine Odyle x2.", "Acquired Odyle x9." });
        var runH = sh.Instances.Snapshot().LastOrDefault();
        Check("...its drops land in the run, never farming", $"{ri(runH, "Odyle")} {n(sh.Engine, "Odyle")} {Local(runH?.Start ?? default)}", $"9 0 {Local(h0.AddSeconds(-5))}");
        Check("...and say so", sh.RecentPickups(1).FirstOrDefault()?.Where ?? "", "Event · Hidden Lugi (Shugo Festival)");
        sh.ApplyZone("Hidden Lugi", h0.AddSeconds(310));
        sh.EventHeaderSeen("Jump Jump", h0.AddSeconds(320));
        Check("the header disagrees with the minimap: logged, minimap kept", $"{sh.Instances.Current?.Event} / {(notes().Contains("witnesses disagree: the minimap says Hidden Lugi, header says Jump Jump") ? "logged" : "not logged")}", "Hidden Lugi / logged");
        Check("every witness kept with the run", runH?.Witnesses ?? "", $"chat: joined event {Local(h0.AddSeconds(-5))} · chat: Lugi Manager {Local(h0.AddSeconds(50))} · minimap {Local(h0.AddSeconds(310))}");

        // a minimap title that names only the family: the NPC's words name the game
        var j0 = new DateTime(2026, 10, 23, 14, 2, 23, DateTimeKind.Utc);
        var (sj, sayJ) = Session(j0.AddMinutes(-1), "Ruin Exploration Campsite");
        sj.ApplyZone("Shugo Festival", j0);
        sayJ(j0.AddSeconds(22), new[] { "[Shugo FestivaVManager] Welcome-to the", "Jump Jump tournameng, nyerk!" });
        Check("the family on the minimap, the game from the NPC", sj.Instances.Current?.Label ?? "", "Jump Jump (Shugo Festival)");

        // Urugugu Canyon, 2026-10-22 19:19: out at :56, its end payout 37 s later, in again at 19:20:39
        var u0 = new DateTime(2026, 10, 22, 23, 11, 41, DateTimeKind.Utc);
        var (su, sayU) = Session(u0.AddMinutes(-1), "Ruin Exploration Campsite");
        su.ApplyZone("Urugugu Village", u0);
        su.ApplyZone("Ellun River Midstream", u0.AddSeconds(300)); su.ApplyZone("Urugugu Temple", u0.AddSeconds(303));
        Check("an open-world name on the minimap for one read: the same run", $"{su.Instances.Current?.Label} {su.Instances.Current?.Leaving} {Local(su.Instances.Current?.Start ?? default)}", $"Urugugu Canyon False {Local(u0)}");
        sayU(u0.AddSeconds(467), new[] { "Divine Canyon Gloves acquired.", "Earth Cloak acquired.", "Earth Pauldrons acquired." });
        var leftU = u0.AddSeconds(495);
        su.ApplyZone("Ellun River Midstream", leftU);
        sayU(leftU.AddSeconds(37), new[] { "Acquired Enhance Stone x470.", "Acquired 20,000 Kina (Bound)." });
        // the next read (a rare item waits for one, RareGate; live it comes in the same pass)
        sayU(leftU.AddSeconds(38), Array.Empty<string>());
        su.ApplyZone("Urugugu Village", leftU.AddSeconds(43));
        var runsU = su.Instances.Snapshot().Where(r => r.Start >= u0.AddSeconds(-1)).ToList();
        // the payout after leaving goes with the run, never farming; since 2026-10-25 its Kina is set aside, not the run's Kinah
        // (a run's Kinah is its table's coin). That day's trace prints it 89 s after "Urugugu Canyon Conquest Clear IV achieved."
        // (19:19:04) and 34 s after "Left Urugugu Canyon Dungeon room." (19:19:59); on 10-23 bound payouts came after leaving
        // the room the same way (19:05:16, 29,000; 19:43:44, 13,000), each after that run's Conquest Clear achievement (V at
        // 18:56:05, VI at 19:41:35). Was "470 20000 0"
        Check("the late payout goes with the run (set aside), not farming", $"{ri(runsU.FirstOrDefault(), "Enhance Stone")} {runsU.FirstOrDefault()?.Kinah} {runsU.FirstOrDefault()?.ChatKinahSetAside} {n(su.Engine, "Enhance Stone")}", "470 0 20000 0");
        if (ri(runsU.FirstOrDefault(), "Enhance Stone") != 470)
            foreach (var nl in File.ReadLines(CrashLog.ReadsPath).TakeLast(30)) Console.WriteLine("      note: " + nl);
        Check("in again 43 s after leaving: a new run", $"{runsU.Count} closed: {runsU.FirstOrDefault()?.Ended} / open: {su.Instances.Open}", "1 closed: left, then a new entry / open: Urugugu Canyon");

        // a chest opened while a run's rewards are still landing, then a quest's pay (2026-10-29 13:36, 26 s and 74 s after
        // Odylium Repository was left): the run takes neither, so they get the open world's checks. 125 and 130 Soul Crystals
        // are a reward, and so is the Cogni line printed with them (its count garbled); an Enhance Stone whose count the read
        // lost, no kill near it, is a reward too. A kill's Kina and crystal after them still count. Was "True 256" and "1 257"
        var o0 = new DateTime(2026, 10, 29, 17, 30, 0, DateTimeKind.Utc);
        var (so, sayO) = Session(o0.AddMinutes(-1), "Ruin Exploration Campsite");
        so.ApplyZone("Urugugu Village", o0);
        sayO(o0.AddSeconds(200), new[] { "Divine Canyon Gloves acquired." });
        var leftO = o0.AddSeconds(240);
        so.ApplyZone("Northern Tolbas Forest", leftO);
        sayO(leftO.AddSeconds(26), new[] { "Obtained ZI IO 'icogni Soul crystals.-", "Obtained 125'Nat-ura Soul Crystals.", "Obtained 130 Varian Soul Crystals." });
        Check("a chest's Soul Crystals while a run's rewards land: not farming", $"{so.Instances.Current?.Leaving} {so.Engine.PetCrystals}", "True 0");
        sayO(leftO.AddSeconds(74), new[] { "Acquired Enhance 4tone", "Acquired 380 Abyss Point(s).", "Delivered 101 supply items.", "Delivery complete." });
        sayO(leftO.AddSeconds(90), new[] { "Acquired 236 Kina.", "Obtained 1 Natura Soul Crystals." });
        so.FlushVotes(leftO.AddSeconds(100));
        Check("...a quest's stone, its count lost, neither; a kill after them counts", $"{n(so.Engine, "Enhance Stone")} {so.Engine.PetCrystals} {so.Engine.Totals().Kinah}", "0 1 236");
        Check("a reward-sized crystal line, read garbled", string.Join(" ", new[] { "Obtained 125'Nat-ura Soul Crystals.", "Obtained 1,200 Special Soul Crystals.", "Obtained 2 Fera Soul Crystals.", "Obtained 10 Natura Soul Crystals.", "Obtained 130 Soul Points." }.Select(l => TrackerSession.RewardCrystalLine(l) ? "y" : "n")), "y y n n n");

        // Urugugu Canyon, 15:23: out, then a Daeva Pass screen pays out: that is the screen's, not the run's
        var v0 = new DateTime(2026, 10, 22, 19, 13, 46, DateTimeKind.Utc);
        var (sv, sayV) = Session(v0.AddMinutes(-1), "Eastern Cantas Valley");
        sv.ApplyZone("Urugugu Village", v0);
        sayV(v0.AddSeconds(530), new[] { "Earth Gloves acquired.", "Vagabond Gloves acquired.", "Acquired Refining Stone x5." });
        sv.ApplyZone("Eastern Cantas Valley", v0.AddSeconds(591));
        sv.Target.MarkReward(v0.AddSeconds(620), "Daeva Pass");
        sayV(v0.AddSeconds(623), new[] { "Acquired 100,000 Kina (Bound)." });
        sv.UpdateDoing(v0.AddSeconds(623));
        Check("a reward screen after leaving: not the run's", $"{sv.Instances.Current?.Label} {sv.Instances.Snapshot().LastOrDefault()?.Kinah} / {sv.Doing.Current.Label}", "Urugugu Canyon 0 / Reward screen · Daeva Pass");
        sayV(v0.AddSeconds(630), new[] { "Acquired 312 Kina." });
        Check("loose Kina after leaving closes the run: farming", $"{sv.Instances.Open ?? "closed"} {sv.Engine.Totals().Kinah}", "closed 312");

        // Incursion of the Spirits, 2026-10-22: the reader away 52 minutes with the event open; skins claimed after
        var w0 = new DateTime(2026, 10, 22, 19, 32, 48, DateTimeKind.Utc);
        var (sw, sayW) = Session(w0.AddMinutes(-1), "Southern Tolbas Forest");
        sw.ApplyZone("Incursion of the Spirits", w0);
        sayW(w0.AddSeconds(205), new[] { "Temple Guardian Breastplate acquired.", "Rainy Forest Helm acquired.", "Acquired Odyle x8." });
        // read until 4 minutes in, then nothing for 52 minutes (the game covered), then the skins
        sayW(w0.AddMinutes(4), Array.Empty<string>());
        sw.ProcessChat(new List<string> { "[Player1] hello", "[Player4] hi", "Temple Guardian Breastplate acquired.", "Rainy Forest Helm acquired.", "Acquired Odyle x8.", "Dawn Frost (Breastplate) Skin acquired.", "Dawn Frost (Helm) Skin acquired.", "Dawn Frost (Boots) Skin acquired." }, w0.AddMinutes(56));
        var runW = sw.Instances.Snapshot().LastOrDefault();
        Check("an event open across a long pause closes where it was", $"{runW?.Items.Values.Sum() + runW?.ChatItems.Values.Sum()} {sw.Instances.Open ?? "closed"} {sw.Zone}", $"10 closed {SessionEngine.UnknownZone}");
        Check("...saying why", runW?.Ended.StartsWith("the reader was away 52 min") == true ? "yes" : runW?.Ended ?? "", "yes");

        // a lobby filling up scrolls the chat past what lines up (Accursed Sword, 2026-10-23 11:33:16): those lines still count
        var q0 = new DateTime(2026, 10, 23, 15, 33, 16, DateTimeKind.Utc);
        var (sq, _) = Session(q0.AddMinutes(-1), "Ellun River Midstream");
        sq.ProcessChat(new List<string> { "Player10 joined event.", "Player11 joined event.", "Player12 joined event.", "Player13 joined event.", "Player14 joined event.", "Player15 joined event." }, q0);
        sq.ApplyZone("Accursed Sword", q0.AddSeconds(8));
        Check("\"joined event\" in a read that didn't line up: the run starts there", $"{sq.Unaligned} {Local(sq.Instances.Current?.Start ?? default)}", $"1 {Local(q0)}");

        // a "joined event" that leads nowhere is let go
        var p0 = new DateTime(2026, 10, 23, 12, 0, 0, DateTimeKind.Utc);
        var (sp, sayP) = Session(p0.AddMinutes(-1), "Eastern Cantas Valley");
        sayP(p0, new[] { "Player8 joined event." });
        sp.ApplyZone("Eastern Cantas Valley", p0.AddSeconds(150));
        Check("\"joined event\" and no event in 2 minutes: no run", $"{sp.Instances.Open ?? "none"} {sp.Instances.Pending ?? "none"} {(notes().Contains("no event followed") ? "logged" : "")}", "none none logged");

        // shared: filed under the family, the game beside it; a run from before families files under its family too
        var old = new InstanceRun { Zone = "Odyle Flight Frenzy", Kind = "Event", Start = p0, LastLoot = p0.AddMinutes(5), Kinah = 8000 };
        var lugi = new InstanceRun { Zone = "Shugo Festival", Kind = "Event", Event = "Hidden Lugi", Family = "Shugo Festival", Start = p0, LastLoot = p0.AddMinutes(6) };
        var urug = new InstanceRun { Zone = "Urugugu Canyon", Kind = "Expedition", Start = p0, LastLoot = p0.AddMinutes(8), Kinah = 600_000 };
        var json = System.Text.Json.JsonSerializer.Serialize(InstanceRunPayload.From(new[] { old, lugi, urug }, id => id.ToString()));
        Check("shared: an old run's event files under its family", json.Contains("\"zone\":\"Shugo Festival\",\"kind\":\"Event\",\"seconds\":300,\"kinah\":8000,\"kills\":0,\"items\":{},\"event\":\"Odyle Flight Frenzy\",\"family\":\"Shugo Festival\"") ? "yes" : json, "yes");
        Check("shared: the game and its family beside the zone", json.Contains("\"seconds\":360,\"kinah\":0,\"kills\":0,\"items\":{},\"event\":\"Hidden Lugi\",\"family\":\"Shugo Festival\"") ? "yes" : json, "yes");
        var ro = System.Text.Json.JsonSerializer.Serialize(RunPayload.RunsOnly("na_e", "Siel (Elyos)", null, InstanceRunPayload.From(new[] { urug }, id => id.ToString())!));
        Check("a run sent on its own: runs only, no farming", $"{ro.Contains("\"runs_only\":true")} {ro.Contains("\"minutes\":0,\"kills\":0")} {ro.Contains("\"zone\":\"Urugugu Canyon\",\"kind\":\"Expedition\",\"seconds\":480,\"kinah\":600000")}", "True True True");
        Check("shared: an expedition sends no event or family", json.Contains("\"zone\":\"Urugugu Canyon\",\"kind\":\"Expedition\",\"seconds\":480,\"kinah\":600000,\"kills\":0,\"items\":{}}") ? "yes" : json, "yes");
        // a Transcendence is the expedition's own area at a stage: the list says Expedition, the run's kind is what goes (0.10.8)
        var trans = new InstanceRun { Zone = "Shattered Arkanis", Kind = InstanceLog.Transcendence, Start = p0, LastLoot = p0.AddMinutes(8), Kinah = 720_000 };
        var tj = System.Text.Json.JsonSerializer.Serialize(InstanceRunPayload.From(new[] { trans }, id => id.ToString()));
        Check("shared: a Transcendence run goes as a Transcendence, not its area's expedition", tj.Contains("\"zone\":\"Shattered Arkanis\",\"kind\":\"Transcendence\",\"seconds\":480,\"kinah\":720000") ? "yes" : tj, "yes");

        // the miscount report says what the tracker thought was going on, and where each pickup landed (it keeps the last minute)
        var r0 = DateTime.UtcNow.AddSeconds(-20);
        var (sr, sayR) = Session(r0, "Eastern Cantas Valley");
        sayR(r0.AddSeconds(5), new[] { "Player9 joined event." });
        sr.ApplyZone("Accursed Sword", r0.AddSeconds(8));
        sayR(r0.AddSeconds(10), new[] { "Forgotten Bow acquired.", "Riverside Helm acquired.", "Acquired Odyle x6." });
        sr.ApplyZone("Northern Tolbas Forest", r0.AddSeconds(12));
        sayR(r0.AddSeconds(15), new[] { "Acquired 236 Kina." });
        var dir = sr.WriteReport("test");
        var summary = File.ReadAllText(Path.Combine(dir, "summary.txt"));
        var counted = File.ReadAllText(Path.Combine(dir, "counted.jsonl"));
        Check("report: doing now, the activity's changes, the last run", $"{summary.Contains("Doing now: Farming · Northern Tolbas Forest")} {summary.Contains("Event · Accursed Sword (Dimensional Invasion) →")} {summary.Contains("Last run: Event · Accursed Sword (Dimensional Invasion)")}", "True True True");
        var wheres = File.ReadAllLines(Path.Combine(dir, "counted.jsonl")).Where(l => l.Length > 2).Select(l => { using var d = System.Text.Json.JsonDocument.Parse(l); return d.RootElement.GetProperty("where").GetString(); });
        Check("report: each pickup with where it landed", string.Join(" | ", wheres.Distinct()), "Event · Accursed Sword (Dimensional Invasion) | Farming · Northern Tolbas Forest");
        try { Directory.Delete(dir, true); } catch (Exception) { }
        return ok;
    }

    /// <summary>
    /// Steven, 2026-10-23, Hidden Lugi: the event's rewards printed 11 s after the game moved him out, while the chat faded
    /// in garbled, and none of them counted, toward the event or anywhere. Modelled on that trace (other players' lines
    /// replaced): the rewards count once the chat settles, dated when they landed, and go to the event run just left.
    /// </summary>
    static bool EventRewardsTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nAn event's rewards after leaving it, read while the chat fades in (2026-10-23):");
        var t0 = new DateTime(2026, 10, 23, 15, 1, 0, DateTimeKind.Utc);
        int n(SessionEngine e, string name) => e.Items.Where(kv => items.NameOf(kv.Key) == name).Sum(kv => kv.Value);
        // the same reads twice: as they came (an achievement line printed with the items), and without that line
        foreach (bool achievement in new[] { false, true })
        {
            var tb = t0.AddHours(achievement ? 1 : 0);   // its own run, apart from the first pass's, kept on disk
            string ach = achievement ? "One-of-a-Kind Gear III achieved." : "[Player5] gg";
            var s = new TrackerSession(null, settings, items, "Test");
            InstanceRun? run() => s.Instances.Snapshot().LastOrDefault(x => x.Zone == "Shugo Festival" && x.Start == tb);
            int r(string name) => (run()?.Items ?? new()).Concat(run()?.ChatItems ?? new()).Where(kv => items.NameOf(kv.Key) == name).Sum(kv => kv.Value);
            s.Engine.SetZone("Hidden Lugi"); s.Instances.Zone("Hidden Lugi", tb);
            if (!achievement) Check("Hidden Lugi opens a Shugo Festival run", s.Instances.Open ?? "none", "Shugo Festival");
            var before = new List<string> { "Player1 (Shugo) found Player2 (Lugi).", "Player3 (Shugo) found Player1 (Lugi)." };
            s.ProcessChat(before, tb.AddSeconds(300));
            s.ProcessChat(before, tb.AddSeconds(301));
            // the game moves the player out; the minimap names the campsite
            var left = tb.AddSeconds(383);
            s.Engine.SetZone("Ruin Exploration Campsite"); s.Instances.Zone("Ruin Exploration Campsite", left);
            if (!achievement) Check("left the event: its run stays open for its rewards", $"{s.Instances.Open} {s.Instances.Ending(left.AddSeconds(11))} {s.Instances.Ending(left.AddSeconds(InstanceLog.RewardGraceSeconds + 5))}", "Shugo Festival True False");
            // the rewards fade in garbled three ways, then a clean read, then one that lines up with it
            s.ProcessChat(new List<string> { "Forgotten Hatquired.", "Forgotten", "Illusion", "AcquirGdylO", "Codex (Bomd)", ach }, left.AddSeconds(11));
            s.ProcessChat(new List<string> { "rorgotten Cloak", "Acquire d Fine OJy1e", "*quire d", "Odyle", "Acquire d Refining stone", "Acquire d soul codex (BoulJ) x]", "One-" }, left.AddSeconds(12.2));
            s.ProcessChat(new List<string> { "• vrgotten Cloak", "Acquire d F•", "acquired", "Acquire d", "Ine Odyle", "Acquire d Refining stone", "Acquire d soul codex (Bounjl", "One-" }, left.AddSeconds(13.5));
            s.ProcessChat(new List<string> { "SEA", "Forgotten Cloak acquired.", "Acquired Fine Odyle x2.", "Acquired Odyle x9.", "Acquired Refining Stone", "Acquired Soul Codex (Bound) x3", ach, "[Player4] a chat line" }, left.AddSeconds(18.5));
            var settled = new List<string> { "Acquired Fine Odyle x2.", "Acquired Odyle x9.", "Acquired Refining Stone x6.", "Acquired Soul Codex (Bound) x3.", ach, "[Player4] a chat line" };
            for (int i = 0; i < 4; i++) s.ProcessChat(settled, left.AddSeconds(29 + i));
            s.FlushVotes(left.AddSeconds(33));
            if (!achievement)
            {
                Check("the rewards count once the chat settles, in the run", $"{r("Forgotten Cloak")} {r("Fine Odyle")} {r("Odyle")} {r("Refining Stone")}", "1 2 9 6");
                Check("...and not as farming in the campsite", $"{n(s.Engine, "Odyle")} {n(s.Engine, "Refining Stone")}", "0 0");
                s.ProcessChat(settled, left.AddSeconds(40));
                Check("read again later: counted once", $"{r("Odyle")}", "9");
                s.Instances.Zone("Ruin Exploration Campsite", left.AddSeconds(InstanceLog.RewardGraceSeconds + 5));
                Check("its time for rewards over: the run closes, kept (the bound Soul Codex x3 is the run's too since 0.8.18)", $"{s.Instances.Open ?? "none"} {run()?.Items.Values.Sum() + run()?.ChatItems.Values.Sum()}", "none 21");
            }
            else
            {
                // Steven, 2026-10-23: achievement rewards never count; items printed with an achievement line are its reward
                Check("printed with an achievement line: its reward, not drops", $"{r("Forgotten Cloak")} {r("Odyle")} {n(s.Engine, "Odyle")} {n(s.Engine, "Refining Stone")}", "0 0 0 0");
                s.Instances.Zone("Ruin Exploration Campsite", left.AddSeconds(InstanceLog.RewardGraceSeconds + 5));
                Check("...so the run has no loot and isn't kept", $"{s.Instances.Open ?? "none"} {run() == null}", "none True");
            }
        }
        // ---- achievement rewards and box contents: never drops (Steven, 2026-10-23) ----
        int List(TrackerSession ss, DateTime at, params string[] rows)
        {
            // a row up for two seconds, read four times, then gone; the chat never shows it
            for (int i = 0; i < 4; i++) ss.ProcessList(rows.Select((r0, k) => (k * 20, r0)).ToList(), at.AddSeconds(i * 0.5));
            foreach (var dt in new[] { 5.0, 9.0 }) ss.ProcessList(new List<(int, string)>(), at.AddSeconds(dt));
            return 0;
        }
        var b0 = new DateTime(2026, 10, 23, 16, 0, 0, DateTimeKind.Utc);
        // with list-only adds off (the default since 2026-10-23), a row the chat never names counts nothing
        var s0 = new TrackerSession(null, settings, items, "Test");
        s0.Engine.SetZone("Ruin Exploration Campsite");
        List(s0, b0, "Spiritstone x1");
        Check("loot list row the chat never names: not counted (chat-confirmed only)", $"{n(s0.Engine, "Spiritstone")}", "0");
        // the reward rules below hold for when list-only adds are switched back on (ocr.lootListAdds)
        bool addsWere = settings.Ocr.LootListAdds; settings.Ocr.LootListAdds = true;
        var sb = new TrackerSession(null, settings, items, "Test");
        sb.Engine.SetZone("Ruin Exploration Campsite");
        List(sb, b0, "Spiritstone x1");
        Check("loot list, no kill or gather around it: a box's contents, set aside", $"{n(sb.Engine, "Spiritstone")}", "0");
        List(sb, b0.AddSeconds(60), "Orichalcum Ore x1");
        Check("...but a gathering material is a gather, counted", $"{n(sb.Engine, "Orichalcum Ore")}", "1");
        sb.ProcessChat(new List<string> { "[Player1] hi" }, b0.AddSeconds(120));
        for (int i = 1; i <= 4; i++) sb.ProcessChat(new List<string> { "[Player1] hi", "Acquired 300 Kina." }, b0.AddSeconds(120 + i * 0.4));
        sb.FlushVotes(b0.AddSeconds(122));
        List(sb, b0.AddSeconds(123), "Spiritstone x1");
        Check("a row right after a kill: a drop the chat missed, counted", $"{n(sb.Engine, "Spiritstone")}", "1");
        sb.ProcessChat(new List<string> { "[Player1] hi", "Acquired 300 Kina.", "Acquired Growth Pet Chest (Bound) x2." }, b0.AddSeconds(130));
        for (int i = 1; i <= 3; i++) sb.ProcessChat(new List<string> { "[Player1] hi", "Acquired 300 Kina.", "Acquired Growth Pet Chest (Bound) x2." }, b0.AddSeconds(130 + i * 0.4));
        sb.FlushVotes(b0.AddSeconds(132));
        sb.ProcessChat(new List<string> { "[Player1] hi", "Acquired 300 Kina.", "Acquired Growth Pet Chest (Bound) x2.", "Acquired 520 Kina." }, b0.AddSeconds(133));
        List(sb, b0.AddSeconds(133.5), "Spiritstone x1");
        Check("a row just after a box or reward line, even near a kill: set aside", $"{n(sb.Engine, "Spiritstone")}", "1");
        settings.Ocr.LootListAdds = addsWere;
        var sa = new TrackerSession(null, settings, items, "Test");
        sa.Engine.SetZone("Ruin Exploration Campsite");
        sa.ProcessChat(new List<string> { "[Player1] hi" }, b0);
        var achLines = new List<string> { "[Player1] hi", "Acquired 300 Kina.", "Spiritstone acquired.", "Fortress Guardian Notun III achieved.", "Lesser Manastone (Bound) acquired." };
        for (int i = 1; i <= 5; i++) sa.ProcessChat(achLines, b0.AddSeconds(i * 0.4));
        sa.FlushVotes(b0.AddSeconds(3));
        Check("items printed with an achievement line: its reward, not drops", $"{n(sa.Engine, "Spiritstone")} {n(sa.Engine, "Lesser Manastone")} {sa.Engine.Totals().Kinah}", "0 0 300");
        // the achievement line stays on screen, read a little differently now and then; a drop two minutes later is a drop
        var later = new List<string> { "Acquired 300 Kina.", "Spiritstone acquired.", "Fortress Guardian Notun Ill achieved.", "Lesser Manastone (Bound) acquired.", "Acquired 410 Kina.", "Lesser Soulstone acquired." };
        for (int i = 0; i < 5; i++) sa.ProcessChat(later, b0.AddSeconds(120 + i * 0.4));
        sa.FlushVotes(b0.AddSeconds(123));
        Check("an old achievement line still on screen: a new drop counts", $"{n(sa.Engine, "Lesser Soulstone")}", "1");

        // ---- a reward line wrapped in two (Steven, 2026-10-23 12:39, Ellun River Midstream, his miscount report) ----
        // "Acquired Artisan's Ultimate Refining Stone" read as a whole name, so the "(Bound) x2." under it was left out and
        // one stone counted as a drop; the 11,000 Kina (Bound) printed with it is a payout, and so is what comes with it
        var wp = new ChatParser(items);
        var wrapped = wp.ParseBatch(new List<string> { "Acquired 11,000 Kina (Bound).", "Acquired Artisan's Ultimate Refining Stone", "(Bound) x2." }, b0);
        Check("a wrapped \"(Bound) x2.\" joins the line above: a reward of 2", string.Join(" | ", wrapped.Select(x => string.Join(",", x.Events.Select(e => e switch { RewardReceived r => $"reward {r.Name} x{r.Count}", KinahChanged k => $"{k.Delta} Kina{(k.Bound ? " bound" : "")}", ItemAcquired a => $"drop {items.NameOf(a.ItemId)} x{a.Count}", _ => e.GetType().Name })))), "11000 Kina bound | reward Artisan's Ultimate Refining Stone x2 | ");
        var countTail = wp.ParseBatch(new List<string> { "Acquired Fine Odyle", "x2." }, b0.AddMinutes(1));
        Check("...and a wrapped count alone gives the line its count", string.Join(" | ", countTail.Select(x => string.Join(",", x.Events.Select(e => e is ItemAcquired a ? $"{items.NameOf(a.ItemId)} x{a.Count}" : e.GetType().Name)))), "Fine Odyle x2 | ");
        var sw2 = new TrackerSession(null, settings, items, "Test");
        sw2.Engine.SetZone("Ellun River Midstream");
        var wrapAt = b0.AddMinutes(10);
        sw2.ProcessChat(new List<string> { "[Player1] hi" }, wrapAt);
        var wrapLines = new List<string> { "[Player1] hi", "Acquired 11,000 Kina (Bound).", "Acquired Artisan's Ultimate Refining Stone", "(Bound) x2." };
        for (int i = 1; i <= 5; i++) sw2.ProcessChat(wrapLines, wrapAt.AddSeconds(i * 0.4));
        sw2.FlushVotes(wrapAt.AddSeconds(3));
        Check("as read live: the stone is a reward, not a drop from a kill", $"{n(sw2.Engine, "Artisan's Ultimate Refining Stone")}", "0");
        // a bound Kina payout with an item that didn't wrap: the item is the payout's; a drop seconds later is a drop
        var sp2 = new TrackerSession(null, settings, items, "Test");
        sp2.Engine.SetZone("Ellun River Midstream");
        var payAt = b0.AddMinutes(20);
        sp2.ProcessChat(new List<string> { "[Player1] hi" }, payAt);
        var payLines = new List<string> { "[Player1] hi", "Acquired 11,000 Kina (Bound).", "Spiritstone acquired." };
        for (int i = 1; i <= 5; i++) sp2.ProcessChat(payLines, payAt.AddSeconds(i * 0.4));
        sp2.FlushVotes(payAt.AddSeconds(3));
        Check("an item printed with a bound Kina payout: the payout's", $"{n(sp2.Engine, "Spiritstone")}", "0");
        var payLater = new List<string> { "[Player1] hi", "Acquired 11,000 Kina (Bound).", "Spiritstone acquired.", "Acquired 300 Kina.", "Spiritstone acquired." };
        for (int i = 0; i < 5; i++) sp2.ProcessChat(payLater, payAt.AddSeconds(10 + i * 0.4));
        sp2.FlushVotes(payAt.AddSeconds(13));
        Check("...a kill's drop 10 s later: a drop", $"{n(sp2.Engine, "Spiritstone")}", "1");
        if (n(sp2.Engine, "Spiritstone") != 1)
            foreach (var nl in File.ReadLines(CrashLog.ReadsPath).TakeLast(40)) Console.WriteLine("      note: " + nl);
        // a map that pays a kill's Kina bound (2026-11-20 11:16:20 to 25, Western Altamia, Steven's log): the kill's soul line,
        // then its bound Kina and a Spiritstone that dropped with it. The kill's Kina is no payout, so the stone is a drop
        var sk = new TrackerSession(null, settings, items, "Test");
        sk.Engine.SetZone("Western Altamia Highland");
        var skAt = b0.AddMinutes(30);
        sk.ProcessChat(new List<string> { "[Player1] hi" }, skAt);
        var skLines = new List<string> { "[Player1] hi", "Obtained 1 Dracuni Herbalist Soul Points.", "Defeat Dracuni, Krall Processing Maintenance", "Machines, and Distorted Spirits (16/20)" };
        for (int i = 1; i <= 3; i++) sk.ProcessChat(skLines, skAt.AddSeconds(i * 0.4));
        var skLines2 = skLines.Concat(new[] { "Acquired 142 Kina (Bound).", "Spiritstone acquired." }).ToList();
        for (int i = 0; i < 5; i++) sk.ProcessChat(skLines2, skAt.AddSeconds(2.5 + i * 0.4));
        sk.FlushVotes(skAt.AddSeconds(6));
        Check("a kill's own bound Kina (a map that pays it bound) is no payout: the Spiritstone with it is a drop", $"{n(sk.Engine, "Spiritstone")}", "1");

        // ---- gathering (Steven, 2026-10-23 11:28-11:29, Orichalcum: "like a 25% accuracy") ----
        // the loot list band read the gathering panel (node, proficiency, item, Success) as rows; the game upgraded the ore
        // to Fine in place; one chat line came, late; then a gather he stopped showed the panel again and "failed"
        var so = new TrackerSession(null, settings, items, "Test");
        so.Engine.SetZone("Ruin Exploration Campsite");
        var g0 = new DateTime(2026, 10, 23, 15, 28, 40, DateTimeKind.Utc);
        List<(int, string)> L(params string[] r) => r.Select((x, k) => (100 + k * 30, x)).ToList();
        var chatBase = new List<string> { "[Player1] a chat line", "Cannot end flight in current state." };
        so.ProcessChat(chatBase, g0);
        so.ProcessList(L("Orich x1", "Profes x1", "Orichalcum Ore x1", "Success x1"), g0.AddSeconds(11.7));
        so.ProcessList(L("Orich x1", "AProfes x1", "Fine Orichalcum Ore x1", "Success x1"), g0.AddSeconds(12.4));
        so.ProcessList(L("Orich x1", "APrdfes x1", "Fine Orichalcum Ore x1", "Success x1"), g0.AddSeconds(13.3));
        so.ProcessList(L("Orich x1", "Fihe Orichalcum Ore x1", "Success x1"), g0.AddSeconds(15.0));
        so.ProcessList(L("Orich x1", "EPFOfes x1", "Success x1"), g0.AddSeconds(16.1));
        var chatOre = new List<string> { "[Player1] a chat line", "Cannot end flight in current state.", "Fine Orichalcum Ore acquired." };
        for (int i = 0; i < 4; i++) so.ProcessChat(chatOre, g0.AddSeconds(16.8 + i));
        so.ProcessList(L("Fine Orichalcum x1"), g0.AddSeconds(17.2));
        so.ProcessList(L("Orichal x1", "Pero(eS x1", "Orichalcum Ore x1", "Success x1"), g0.AddSeconds(18.3));
        for (int i = 0; i < 6; i++) so.ProcessList(L("Vangt x1", "Orichalcum x1", "Orichalcum Ore x1", "Success x1"), g0.AddSeconds(19.4 + i));
        var chatFail = new List<string> { "Cannot end flight in current state.", "Fine Orichalcum Ore acquired.", "Essence Extraction failed" };
        for (int i = 0; i < 4; i++) so.ProcessChat(chatFail, g0.AddSeconds(24.1 + i));
        foreach (var dt in new[] { 30.0, 34.0, 40.0 }) so.ProcessList(new List<(int, string)>(), g0.AddSeconds(dt));
        so.FlushVotes(g0.AddSeconds(41));
        Check("one gather, upgraded in place, then a stopped one: one Fine ore", $"{n(so.Engine, "Fine Orichalcum Ore")} {n(so.Engine, "Orichalcum Ore")}", "1 0");
        Check("...the failed gather is an attempt, not an item", $"{so.Engine.Totals().Nodes}", "2");
        // an event's rewards read again from the chat after its reward screen, its run removed: rewards, never gathering;
        // a gather the panel names meanwhile is still a gather (Steven, 2026-10-24 10:07, Hidden Lugi's Odyle)
        var ev2 = new TrackerSession(null, settings, items, "Test");
        ev2.Engine.SetZone("Forest of Exiles"); ev2.ZoneView.SetZone("Forest of Exiles");
        var e0 = new DateTime(2026, 10, 24, 14, 6, 38, DateTimeKind.Utc);
        ev2.ProcessChat(new List<string> { "[Player1] hi" }, e0.AddSeconds(-5));
        ev2.RewardScreenSeen(e0);
        ev2.ProcessChat(new List<string> { "[Player1] hi", "Pure Odyle acquired.", "Fine Odyle acquired." }, e0.AddSeconds(13));
        ev2.ProcessList(new List<(int, string)> { (0, "Kukuru"), (30, "Profes"), (60, "Success") }, e0.AddSeconds(50));
        for (int i = 0; i < 3; i++) ev2.ProcessChat(new List<string> { "[Player1] hi", "Pure Odyle acquired.", "Fine Odyle acquired.", "Odyle acquired.", "Kukuru acquired." }, e0.AddSeconds(53 + i));
        ev2.FlushVotes(e0.AddSeconds(56));
        Check("after an event's reward screen: its Odyle are rewards, a gather the panel names still counts",
            $"{n(ev2.Engine, "Pure Odyle")} {n(ev2.Engine, "Fine Odyle")} {n(ev2.Engine, "Odyle")} {n(ev2.Engine, "Kukuru")}", "0 0 0 1");
        // ...but a drop in that minute is a drop: its line came after the screen, a kill with it, and the screen's picture
        // didn't show it. The screen's own item, read then with a kill, stays its reward; a drop with no kill near stays
        // set aside (Steven, 2026-10-27 15:35:55: Order Greaves 50 s after the Beritra Air Raid cards, on none of them)
        {
            var dr = new TrackerSession(null, settings, items, "Test");
            dr.Engine.SetZone("Contaminated Sanctum"); dr.ZoneView.SetZone("Contaminated Sanctum");
            var d0 = new DateTime(2026, 10, 27, 19, 35, 5, DateTimeKind.Utc);
            var dChat = new List<string> { "[Player1] hi" };
            dr.ProcessChat(dChat, d0.AddSeconds(-5));
            dr.RewardScreenSeen(d0);
            dr.RewardPictureFiled(new[] { "Ethereal Gloves", "Chaos Gloves", "Riverside Cloak", "Phantasm Cloak", "Pure Odyle" }, d0.AddSeconds(-1));
            dChat.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Order Greaves acquired." });
            for (int i = 0; i < 3; i++) dr.ProcessChat(dChat, d0.AddSeconds(50 + i * 0.4));
            dChat.AddRange(new[] { "Obtained 2 Agrint Soul Points.", "Riverside Cloak acquired." });
            for (int i = 0; i < 3; i++) dr.ProcessChat(dChat, d0.AddSeconds(53 + i * 0.4));
            dr.FlushVotes(d0.AddSeconds(56));
            var dn = new TrackerSession(null, settings, items, "Test");
            dn.Engine.SetZone("Contaminated Sanctum"); dn.ZoneView.SetZone("Contaminated Sanctum");
            dn.ProcessChat(new List<string> { "[Player1] hi" }, d0.AddSeconds(-5));
            dn.RewardScreenSeen(d0);
            dn.RewardPictureFiled(new[] { "Pure Odyle" }, d0.AddSeconds(-1));
            for (int i = 0; i < 3; i++) dn.ProcessChat(new List<string> { "[Player1] hi", "Order Greaves acquired." }, d0.AddSeconds(50 + i * 0.4));
            dn.FlushVotes(d0.AddSeconds(56));
            Check("after a reward screen: a drop with its kill, on no card, counts; the card's own item and a drop with no kill don't",
                $"{n(dr.Engine, "Order Greaves")} {n(dr.Engine, "Riverside Cloak")} {n(dn.Engine, "Order Greaves")}", "1 0 0");
        }
        // ...and a drop named like the screen's item is still a drop: the loose match took "Order Greaves acquired." for the
        // "Order Gloves acquired." of the screen, so its line looked older than the screen (2026-11-10, Earth Boots read as the
        // Earth Cloak line minutes before)
        {
            var dg = new TrackerSession(null, settings, items, "Test");
            dg.Engine.SetZone("Contaminated Sanctum"); dg.ZoneView.SetZone("Contaminated Sanctum");
            var og0 = new DateTime(2026, 10, 27, 19, 35, 5, DateTimeKind.Utc);
            var ogChat = new List<string> { "[Player1] hi" };
            dg.ProcessChat(ogChat, og0.AddSeconds(-5));
            dg.RewardScreenSeen(og0);
            dg.RewardPictureFiled(new[] { "Order Gloves", "Pure Odyle" }, og0.AddSeconds(-1));
            ogChat.Add("Order Gloves acquired.");
            for (int i = 0; i < 3; i++) dg.ProcessChat(ogChat, og0.AddSeconds(1 + i * 0.4));
            ogChat.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Order Greaves acquired." });
            for (int i = 0; i < 3; i++) dg.ProcessChat(ogChat, og0.AddSeconds(50 + i * 0.4));
            dg.FlushVotes(og0.AddSeconds(56));
            Check("after a reward screen: a drop named like the screen's item (Order Greaves, Order Gloves on the card) counts",
                $"{n(dg.Engine, "Order Gloves")} {n(dg.Engine, "Order Greaves")}", "0 1");
        }
        // room and party lines that say different things are never one line misread
        Check("RoomKind: left or joined, room or party",
            string.Join(" | ", new[] { "Left Fire Temple Dungeon room.", "Joined Fire Temple Dungeon room.", "TillyT left the party.", "Riziy[ARI] joined the room.", "Created a room for Urugugu Canyon Dungeon.", "Joined Fire Temple Dungeonxoom.", "Fine Orichalcum Ore acquired." }.Select(l => RoomWitness.RoomKind(l) ?? "-")),
            "left room | joined room | left party | joined room | created room | joined | -");
        Check("...says another thing: another verb, or another noun where both read",
            string.Join(" ", new[] { ("Left Fire Temple Dungeon room.", "Joined Fire Temple Dungeonxoom."), ("TillyT left the party.", "TillyT left the room."), ("Left Fire Temple Dungeon room.", "Left Fire Temple Dungeon rpom."), ("Left Fire Temple Dungeon room.", "Lefe Fire Temple Dungeon room.") }.Select(p => RoomWitness.SaysOther(p.Item1, p.Item2))),
            "True True False False");
        // "Left Fire Temple Dungeon room." five minutes after "Joined Fire Temple Dungeon room." is the room left, not the join
        // read again (2026-11-10: the loose match took it for the join, so none of the day's four Fire Temple runs closed on it)
        {
            var rl = new TrackerSession(null, settings, items, "Test");
            var r0 = new DateTime(2026, 11, 10, 18, 14, 18, DateTimeKind.Utc);
            var rChat = new List<string> { "[Player1] hi", "Joined Fire Temple Dungeon room." };
            rl.ProcessChat(new List<string> { "[Player1] hi", "Joined Fire Temple Dungeonxoom." }, r0.AddSeconds(-0.4));
            for (int i = 0; i < 3; i++) rl.ProcessChat(rChat, r0.AddSeconds(i * 0.4));
            for (int m = 1; m <= 5; m++) rl.ProcessChat(new List<string>(rChat) { $"[Player2] wave {m}" }, r0.AddMinutes(m));
            rChat.AddRange(new[] { "[Player2] wave 5", "Left Fire Temple Dungeon room." });
            var rAt = r0.AddMinutes(5).AddSeconds(10);
            for (int i = 0; i < 3; i++) rl.ProcessChat(rChat, rAt.AddSeconds(i * 0.4));
            int saidLeft = File.ReadAllText(CrashLog.ReadsPath).Split('\n').Count(l => l.Contains($"the chat says the Fire Temple room was left ({rAt.ToLocalTime():HH:mm:ss})"));
            Check("a room left minutes after it was joined: the chat's room line is seen", $"{saidLeft > 0}", "True");
        }
        // the inventory at work sets aside what prints for 10 s from when its line first showed, not from each read that still
        // shows it (Steven, 2026-10-27 15:37: "Stored item(s) in Storage." on screen 14 s, then a Comet Cloak dropped 23 s
        // after it, with its kill and its loot list row, was set aside)
        {
            var iw = new TrackerSession(null, settings, items, "Test");
            iw.Engine.SetZone("Contaminated Sanctum"); iw.ZoneView.SetZone("Contaminated Sanctum");
            var i0 = new DateTime(2026, 10, 27, 19, 37, 3, DateTimeKind.Utc);
            var iChat = new List<string> { "[Player1] hi", "Stored item(s) in Storage." };
            iw.ProcessChat(iChat, i0);
            iChat.Add("Riverside Boots acquired.");   // moved with it: not a drop
            for (double s = 3; s <= 14; s += 0.5) iw.ProcessChat(iChat, i0.AddSeconds(s));
            iChat.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Comet Cloak acquired." });   // a kill and its drop, 23 s on
            for (int i = 0; i < 3; i++) iw.ProcessChat(iChat, i0.AddSeconds(23.5 + i * 0.4));
            iw.FlushVotes(i0.AddSeconds(30));
            Check("the inventory's window runs from its line's first sight: a drop 23 s on counts, the move with it doesn't",
                $"{n(iw.Engine, "Riverside Boots")} {n(iw.Engine, "Comet Cloak")}", "0 1");
        }
        // a withdrawal is not the deposit before it read again (Steven, 2026-11-10 15:06: "pulling things out of storage chests
        // should never trigger something ... happened with my dragon sword"). reads.log: "Stored item(s) in Storage." at
        // 15:05:58, the Storage window over the chat for 44 s, then one read with the sword and 32,914,369 Kina above their
        // "Retrieved item(s) from Storage." lines. The read-twice check took the withdrawal's line for the deposit's (10
        // letters apart in 25, its limit 10), first seen 44 s before: no window opened, and both counted (the Kinah as a
        // reward's bound Kinah, being so big; a small sum counted as farmed, and the window never covered Kinah). And an older
        // withdrawal 15 minutes before, still in the table of lines seen, must not make this one an old line either (the table
        // forgets a line off screen for ten minutes only once it holds 800)
        foreach (var wdOlder in new double?[] { null, -15 * 60 })
        {
            var wdS = new TrackerSession(null, settings, items, "Test");
            wdS.Engine.SetZone("Verteron Fortress Ruins"); wdS.ZoneView.SetZone("Verteron Fortress Ruins");
            var wd0 = new DateTime(2026, 11, 10, 20, 5, 58, DateTimeKind.Utc);
            if (wdOlder is double o)
            {
                var wdChat = new List<string> { "[Player1] hi", "Acquired Wrathful Mind x6.", "Retrieved item(s) from Storage." };
                for (int i = 0; i < 3; i++) wdS.ProcessChat(wdChat, wd0.AddSeconds(o + i * 0.5));
                // the chat goes on: a player line every 30 s scrolls the withdrawal off screen
                for (double t = o + 30; t < 0; t += 30)
                {
                    wdChat.Add($"[Player2] still here {t:0}");
                    if (wdChat.Count > 10) wdChat.RemoveAt(0);
                    for (int i = 0; i < 2; i++) wdS.ProcessChat(wdChat, wd0.AddSeconds(t + i * 0.5));
                }
            }
            var wdDeposit = new List<string> { "Acquired Enhance Stone x454.", "Added Quick Register items to the list.", "Stored item(s) in Storage.", "No registered items.", "Added Quick Register items to the list.", "Stored item(s) in Storage." };
            if (wdOlder == null) for (int i = 0; i < 3; i++) wdS.ProcessChat(wdDeposit, wd0.AddSeconds(i * 0.5));
            var wdOut = new List<string> { "x104.", "Acquired Kukuru Fried Meat x31.", "Forgotten Cloak acquired.", "White Dragon Lord Longsword acquired.", "Retrieved item(s) from Storage.", "[Nobleborz] [Map Pin-18] cube", "Acquired 32,914,369 Kina.", "Retrieved item(s) from Storage.", "Acquired 4,200 Kina.", "Retrieved item(s) from Storage.", "[Baaaan] [+15 Splendent Wise Dragon Lord", "Spellbook] finally rolled everything right" };
            long wdKinah = wdS.Engine.Kinah, wdBound = wdS.Engine.KinahBound;
            for (int i = 0; i < 6; i++) wdS.ProcessChat(wdOut, wd0.AddSeconds(44 + i * 0.5));
            wdS.FlushVotes(wd0.AddSeconds(48));
            var wdLabel = wdOlder == null ? " (a deposit 44 s before, the chat covered between)" : " (another withdrawal 15 min before)";
            Check($"taken out of storage: not a drop, nor Kinah earned, big or small{wdLabel}",
                $"{n(wdS.Engine, "White Dragon Lord Longsword")} {wdS.Engine.Kinah - wdKinah} {wdS.Engine.KinahBound - wdBound}", "0 0 0");
            wdOut.Add("[Player3] ok");   // the chat goes on, read as usual
            for (int i = 0; i < 3; i++) wdS.ProcessChat(wdOut, wd0.AddSeconds(55 + i * 0.5));
            wdOut.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Comet Cloak acquired." });   // a kill and its drop, 30 s on
            for (int i = 0; i < 4; i++) wdS.ProcessChat(wdOut, wd0.AddSeconds(74 + i * 0.4));
            wdS.FlushVotes(wd0.AddSeconds(78));
            Check($"...and a kill's drop 30 s later counts{wdLabel}", $"{n(wdS.Engine, "Comet Cloak")}", "1");
        }
        Check("the inventory's lines by kind: a withdrawal, a deposit, Quick Register, none",
            $"{PickupCheck.InventoryKind("Retrieved item(s) from Storage.")} {PickupCheck.InventoryKind("Stored item(s) in Storage.")} {PickupCheck.InventoryKind("Added Quick Register items to the list.")} {PickupCheck.InventoryKind("White Dragon Lord Longsword acquired.") ?? "-"}",
            "retriev stor quick -");
        {
            var tr = new List<string> { "White Dragon Lord Longsword acquired.", "Retrieved item(s) from Storage.", "[Nobleborz] [Map Pin-18] cube", "Acquired 32,914,369 Kina.", "[Baaaan] hi", "Retrieved item(s) from Storage.", "Acquired 344 Kina.", "Obtained 2 Poison Blood Soul Points.", "Acquired 425 Kina." };
            Check("taken out of storage by its place: the withdrawal's line under it (players' lines skipped); a kill's Kina, the last line, a deposit's: not",
                $"{PickupCheck.TakenOut(tr, 0)} {PickupCheck.TakenOut(tr, 3)} {PickupCheck.TakenOut(tr, 6)} {PickupCheck.TakenOut(tr, 8)} {PickupCheck.TakenOut(new List<string> { "Acquired 500 Kina.", "Stored item(s) in Storage." }, 0)}",
                "True True False False False");
        }
        // a Market buy prints only the item's own "acquired" line, and the Market's window covers the chat (Steven, 2026-11-06
        // 10:56: "I bought Wrathful from the Market and it appeared as loot in the open world": Wrathful Mind x2, two more and
        // Fine Thick Balaur Horn x22, first read three minutes after the Market closed, once the crafting window after it had
        // left the chat; Wrathful Mind is a rare, so no kill was asked for)
        {
            var mb = new TrackerSession(null, settings, items, "Test");
            mb.Engine.SetZone("Garden of the Illusion God"); mb.ZoneView.SetZone("Garden of the Illusion God");
            var m0 = new DateTime(2026, 11, 6, 15, 49, 48, DateTimeKind.Utc);
            var mChat = new List<string> { "[Player1] hi", "Obtained items attached to mail." };
            mb.ProcessChat(mChat, m0);
            mb.MarketSeen(m0.AddSeconds(150));   // 10:52:14 to 10:53:09, the chat under its window
            mChat.AddRange(new[] { "Acquired Wrathful Mind x2.", "Wrathful Mind acquired.", "Wrathful Mind acquired.", "[Yogi] they changed it", "Acquired Fine Thick Balaur Horn x22." });
            for (int i = 0; i < 4; i++) mb.ProcessChat(mChat, m0.AddSeconds(391 + i * 0.4));   // 10:56:19, the first read that lined up since
            mb.FlushVotes(m0.AddSeconds(394));
            Check("the Market open since the chat last lined up: what lands was bought, the rare too",
                $"{n(mb.Engine, "Wrathful Mind")} {n(mb.Engine, "Fine Thick Balaur Horn")} skipped {mb.Engine.RewardsSkipped}", "0 0 skipped 4");
            mChat.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Comet Cloak acquired." });   // a kill and its drop a minute on
            for (int i = 0; i < 4; i++) mb.ProcessChat(mChat, m0.AddSeconds(455 + i * 0.4));
            mb.FlushVotes(m0.AddSeconds(458));
            Check("...a kill's drop a minute later counts", $"{n(mb.Engine, "Comet Cloak")}", "1");
            // the Market open while the chat stays in view: the buy in that read, and a drop 20 s on
            mb.MarketSeen(m0.AddSeconds(500));
            mChat.Add("Wrathful Mind acquired.");
            for (int i = 0; i < 4; i++) mb.ProcessChat(mChat, m0.AddSeconds(501 + i * 0.4));
            mb.FlushVotes(m0.AddSeconds(504));
            mChat.AddRange(new[] { "Obtained 1 Agrint Soul Points.", "Riverside Boots acquired." });
            for (int i = 0; i < 4; i++) mb.ProcessChat(mChat, m0.AddSeconds(521 + i * 0.4));
            mb.FlushVotes(m0.AddSeconds(524));
            Check("the Market open as the chat is read: bought; a kill's drop 20 s on counts", $"{n(mb.Engine, "Wrathful Mind")} {n(mb.Engine, "Riverside Boots")}", "0 1");
            // the purchase dialog over the loot list, its listings never seen (11:32: Pure Odyle x7, x2, x5 in a burst two seconds on)
            mb.ProcessList(new List<(int Top, string Text)> { (1240, "Total Amount Due") }, m0.AddSeconds(600));
            mChat.AddRange(new[] { "Acquired Pure Odyle x7.", "Acquired Pure Odyle x2.", "Acquired Pure Odyle x5." });
            for (int i = 0; i < 4; i++) mb.ProcessChat(mChat, m0.AddSeconds(602 + i * 0.4));
            mb.FlushVotes(m0.AddSeconds(605));
            Check("the Market's purchase dialog over the loot list, no listings seen: bought", $"{n(mb.Engine, "Pure Odyle")}", "0");
        }
        // the gathering bar as the second witness for a gather the chat missed (step 1)
        var sg = new TrackerSession(null, settings, items, "Test");
        sg.Engine.SetZone("Ellun River Midstream");
        var w0 = new DateTime(2026, 10, 23, 16, 30, 0, DateTimeKind.Utc);
        List(sg, w0, "Orichalcum Ore x1");
        Check("loot list gather, no gathering bar seen: not counted", $"{n(sg.Engine, "Orichalcum Ore")}", "0");
        sg.GatherOutcome(w0.AddSeconds(20), true, false);
        List(sg, w0.AddSeconds(21), "Orichalcum Ore x1");
        Check("...the bar finished on Success: counted", $"{n(sg.Engine, "Orichalcum Ore")}", "1");
        sg.GatherOutcome(w0.AddSeconds(40), false, false);
        List(sg, w0.AddSeconds(41), "Orichalcum Ore x1");
        Check("...the bar ended on Fail: not counted", $"{n(sg.Engine, "Orichalcum Ore")}", "1");
        sg.GatherOutcome(w0.AddSeconds(60), true, false);
        sg.ProcessChat(new List<string> { "[Player1] hi" }, w0.AddSeconds(59));
        for (int i = 0; i < 4; i++) sg.ProcessChat(new List<string> { "[Player1] hi", "Orichalcum Ore acquired." }, w0.AddSeconds(60.5 + i * 0.4));
        sg.FlushVotes(w0.AddSeconds(62.5));
        List(sg, w0.AddSeconds(61), "Orichalcum Ore x1");
        Check("...a gather the chat named: once, not twice", $"{n(sg.Engine, "Orichalcum Ore")}", "2");
        // a stack gathered with its race behind it: counted as shown, the chat a cross-check only (2026-10-24)
        sg.GatherOutcome(w0.AddSeconds(80), true, false);
        List(sg, w0.AddSeconds(80.3), "Orichalcum Ore x3");
        Check("...a stack row with a race behind it: counted as shown", $"{n(sg.Engine, "Orichalcum Ore")}", "5");
        // the crafting panel's decision (2026-10-25 20:25, a Wind Serum queue taken for gathering): the recipe line is a
        // witness under a garbled title, crafting lasts through a pass or two without the panel and ends after 3 passes and
        // 4 s away, a race just after it with no node named is no gather, and the raised gathering panel is never crafting
        var cps = new TrackerSession(null, settings, items, "Test");
        cps.Engine.SetZone("Ellun River Midstream");
        var c0 = new DateTime(2026, 10, 26, 0, 25, 15, DateTimeKind.Utc);
        cps.PanelLook(c0, true, false, new[] { "4 /z:iT,", "Wind Serum (Novice Lv. 10)" });
        bool cpa = cps.PanelCrafting;
        cps.PanelLook(c0.AddSeconds(0.4), false, false, null); cps.PanelLook(c0.AddSeconds(0.8), false, false, null);
        bool cpb = cps.PanelCrafting;
        for (int i = 0; i < 12; i++) cps.PanelLook(c0.AddSeconds(1.2 + i * 0.4), false, false, null);
        bool cpc = cps.PanelCrafting;
        cps.GatherOutcome(c0.AddSeconds(7), true, false);
        int cpn = cps.Engine.SkillSnapshot().Values.Sum(st => st.Nodes);
        cps.PanelLook(c0.AddSeconds(20), true, true, new[] { "Wind Serum (Novice Lv. 10)" });
        bool cpd = cps.PanelCrafting;
        cps.GatherOutcome(c0.AddSeconds(25), true, false);
        int cpm = cps.Engine.SkillSnapshot().Values.Sum(st => st.Nodes);
        Check("crafting panel: recipe line a witness, a pass away kept, 4 s away ended, no gather just after, raised never crafting, a gather after it counts",
            $"{cpa} {cpb} {cpc} {cpn} {cpd} {cpm}", "True True False 0 False 1");
        // crafts under the crafting window (2026-10-29 16:34:47 to 16:35:04, Steven: "orichalcum ingot x10 crafted 2x, it
        // counted as a single craft ONE time"): the first craft's bars read, then the window over the chat ("Can craft") hid
        // the panel and the second craft finished under it. Its pop-up beside the character counts as that craft (Steven's
        // pick); the first craft's own pop-up, still up, doesn't count again; the next recipe's panel ends it. Was "1/0 made 10, 0 unknown"
        Check("the crafting window's lines over the chat", string.Join(" ", new[] { "Can craft", "Cannot craft", "Can crafl", "Show acquired designs only", "[Player] can craft", "Can craft this?", "Orichalcum Ingot" }.Select(l => TrackerSession.IsCraftWindowLine(l) ? "y" : "n")), "y y y y n n n");
        string Ingots(TrackerSession s) => s.CraftView.CraftSnapshot().Where(r => r.Name == "Orichalcum Ingot").Select(r => $"{r.Ok}/{r.Fail} made {r.Made.GetValueOrDefault("Orichalcum Ingot")}, {r.MadeUnknown} unknown").FirstOrDefault() ?? "none";
        var hw = new TrackerSession(null, settings, items, "Test");
        hw.Engine.SetZone("Zumion Village");
        var hw0 = new DateTime(2026, 10, 29, 20, 34, 47, DateTimeKind.Utc);
        hw.PanelLook(hw0, true, false, new[] { "Cråfting in Progress 1 / 2", "Orichalcum Ingot (Novice Lv. 25)" });
        hw.PanelLook(hw0.AddSeconds(0.2), true, false, new[] { "Crafting in Progress 1 / 2", "Orichalcum Ingot (Novice Lv. 25)" });
        for (int i = 1; i <= 21; i++) hw.PanelLook(hw0.AddSeconds(i * 0.4), true, false, null);
        hw.PanelBars(hw0.AddSeconds(8.7), true, false);
        for (int i = 0; i < 40; i++) hw.PanelLook(hw0.AddSeconds(9.1 + i * 0.4), false, false, null);
        for (int i = 0; i < 30; i++) hw.ProcessChat(new List<string> { "Fine Thick Balaur Horn", "Can craft" }, hw0.AddSeconds(9.5 + i));
        // the first craft's pop-up, up when the list is read again: that craft's own
        for (int i = 0; i < 6; i++) hw.ProcessList(new List<(int, string)> { (1100, "Orichalcum Ingot x10") }, hw0.AddSeconds(9.9 + i * 0.4));
        for (int i = 0; i < 4; i++) hw.ProcessList(new List<(int, string)>(), hw0.AddSeconds(12.5 + i * 0.5));
        // the second craft, finished under the window
        for (int i = 0; i < 6; i++) hw.ProcessList(new List<(int, string)> { (1100, "Orichalcum Ingot x10") }, hw0.AddSeconds(17.5 + i * 0.4));
        for (int i = 0; i < 4; i++) hw.ProcessList(new List<(int, string)>(), hw0.AddSeconds(20.5 + i * 0.5));
        string hwa = Ingots(hw);
        // the next recipe's panel: the window's gone, so is the hidden queue; that recipe's pop-up is its own
        hw.PanelLook(hw0.AddSeconds(41), true, false, new[] { "Crafting in Progress 1 / 1", "Orichalcum Longsword (Novice Lv. 3)" });
        for (int i = 0; i < 6; i++) hw.ProcessList(new List<(int, string)> { (1100, "Orichalcum Ingot x10") }, hw0.AddSeconds(43 + i * 0.4));
        // the window open with no queue: an ingot beside the character is no craft
        var hn = new TrackerSession(null, settings, items, "Test");
        hn.Engine.SetZone("Zumion Village");
        for (int i = 0; i < 5; i++) hn.ProcessChat(new List<string> { "Orichalcum Ingot", "Can craft" }, hw0.AddSeconds(i));
        for (int i = 0; i < 6; i++) hn.ProcessList(new List<(int, string)> { (1100, "Orichalcum Ingot x10") }, hw0.AddSeconds(2 + i * 0.4));
        Check("a craft finished under the crafting window counts from its pop-up, once; the first craft's pop-up isn't another; nothing after the next panel or with no queue",
            $"{hwa} · after the next panel {Ingots(hw)} · no queue {Ingots(hn)}", "2/0 made 20, 0 unknown · after the next panel 2/0 made 20, 0 unknown · no queue none");
        // the ×10 recipe and the ×1 under one name (reads.log 2026-11-05 08:09, Steven: "the counter missed a ton of orichalcum
        // crafts and the x10 didnt show up in the tracker for this session at all.. just in the feed"): one craft of
        // "Orichalcum Ingot (Novice Lv. 25)" in a queue of 1, then a queue of five of "Orichalcum Ingot (Novice Lv. 1)". The
        // ledger had 15 made under 6 crafts, and the Crafting tab showed the 6: the made count is a figure of its own now
        var tn = new TrackerSession(null, settings, items, "Test");
        tn.Engine.SetZone("Dawn Legion Base");
        var tn0 = new DateTime(2026, 11, 5, 13, 9, 5, DateTimeKind.Utc);
        tn.PanelLook(tn0, true, false, new[] { "Crafting in Progress 1 / 1", "Orichalcum Ingot (Novice Lv. 25)" });
        for (int i = 1; i <= 10; i++) tn.PanelLook(tn0.AddSeconds(i * 0.4), true, false, new[] { "Crafting in Progress 1 / 1", "Orichalcum Ingot (Novice Lv. 25)" });
        tn.PanelBars(tn0.AddSeconds(4.0), true, false);
        for (int i = 0; i < 15; i++) tn.PanelLook(tn0.AddSeconds(6.0 + i * 0.4), false, false, null);
        tn.PanelLook(tn0.AddSeconds(12.4), true, false, new[] { "Crafting in Progress O / 5", "Orichalcum Ingot (Novice Lv. 1)" });
        for (int k = 1; k <= 5; k++)
        {
            double t = 12.4 + k * 7.0;
            for (int i = 0; i < 8; i++) tn.PanelLook(tn0.AddSeconds(t - 4 + i * 0.4), true, false, new[] { $"Crafting in Progress {k} / 5", "Orichalcum Ingot (Novice Lv. 1)" });
            tn.PanelBars(tn0.AddSeconds(t), true, false);
        }
        var tnRow = tn.CraftView.CraftSnapshot().FirstOrDefault(r => r.Name == "Orichalcum Ingot");
        var tnFeed = string.Join(" | ", tn.Live.Recent(FeedTab.Crafting, 10).Select(l => l.Text));
        Check("one craft of the ×10 ingot and five of the ×1: 6 crafts, 15 made, the tab's line says so",
            $"{Ingots(tn)} · {tnRow?.MadeCount} · tries {string.Join(",", (tnRow?.Tries ?? new()).OrderBy(kv => kv.Key).Select(kv => $"×{kv.Key}:{kv.Value}"))} · \"{(tnRow == null ? "" : CraftLedger.MadeLine(tnRow))}\"",
            "6/0 made 15, 0 unknown · 15 · tries ×1:5,×10:1 · \"15 made · 1 craft of ×10\"");
        Check("...and the feed carries the ten on its line", tnFeed, "Orichalcum Ingot worked | Orichalcum Ingot worked | Orichalcum Ingot worked | Orichalcum Ingot worked | Orichalcum Ingot worked | Orichalcum Ingot ×10 worked");
        Check("a recipe that makes one a craft has no made line", CraftLedger.MadeLine(new CraftLedger.Recipe { Name = "Orichalcum Guard", Ok = 4, Tries = { [1] = 4 }, Made = { ["Orichalcum Guard"] = 3, ["Splendent Orichalcum Guard"] = 1 } }), "");
        // the loot slots' order (Steven, 2026-11-05: "u should be able to choose if organize by amount or quality"): by worth
        // they stay as the side ranked them; by amount the most picked up first; by quality the best grade first, worth then
        // amount breaking the ties; a saved choice that isn't a mode is worth
        var lo = new[] { ("Fine Hide", 12L, 9000L, "Common"), ("Epic Blade", 1L, 0L, "Epic"), ("Rare Orb", 3L, 9000L, "Rare"), ("Greater Mana", 40L, 2000L, "") };
        string Lo(string mode) => string.Join(",", LootOrder.Sorted(lo, mode, x => x.Item2, x => x.Item3, x => x.Item4, x => x.Item1).Select(x => x.Item1));
        Check("loot order: worth as it came, amount most first, quality best grade first (worth, then amount, break ties)",
            $"{Lo(LootOrder.Worth)} · {Lo(LootOrder.Amount)} · {Lo(LootOrder.Quality)} · {LootOrder.Of("by size")},{LootOrder.Of(null)},{LootOrder.Of("quality")}",
            "Fine Hide,Epic Blade,Rare Orb,Greater Mana · Greater Mana,Fine Hide,Rare Orb,Epic Blade · Epic Blade,Rare Orb,Fine Hide,Greater Mana · worth,worth,quality");
        // a row refused for no second witness, then its chat line late: the line counts, once (Steven's Kukuru, 2026-10-24:
        // the cross-check took the late line for the refused row's duplicate and the pickup counted zero times)
        var sl = new TrackerSession(null, settings, items, "Test");
        sl.Engine.SetZone("Ellun River Midstream");
        var l0 = new DateTime(2026, 10, 24, 14, 0, 0, DateTimeKind.Utc);
        sl.ProcessChat(new List<string> { "[Player1] hi" }, l0);
        for (int i = 0; i < 4; i++) sl.ProcessList(new List<(int, string)> { (0, "Kina x480") }, l0.AddSeconds(i * 0.5));
        sl.ProcessList(new List<(int, string)>(), l0.AddSeconds(5));
        Check("a Kinah row the chat hadn't named yet: not counted", $"{sl.Engine.Totals().Kinah}", "0");
        for (int i = 0; i < 4; i++) sl.ProcessChat(new List<string> { "[Player1] hi", "Acquired 480 Kina." }, l0.AddSeconds(7 + i * 0.4));
        sl.FlushVotes(l0.AddSeconds(9));
        sl.ProcessList(new List<(int, string)>(), l0.AddSeconds(10));
        Check("...its chat line 7 s later: counted once, not swallowed", $"{sl.Engine.Totals().Kinah}", "480");

        // ---- gathering attempts (Steven, 2026-10-24: "you're not logging the mining attempts") ----
        // the target bar reads a node's name in pieces: matched to the catalog, never an enemy not on the list
        string Nd(string text) => Data.GatheringCatalog.MatchNode(text)?.Name ?? "-";
        Check("node fragments: Orichalcum | Ore | Orjchalcum | Orishalcum'", $"{Nd("Orichalcum")}|{Nd("Ore")}|{Nd("Orjchalcum")}|{Nd("Orishalcum'")}", "Orichalcum Ore|Orichalcum Ore|Orichalcum Ore|Orichalcum Ore");
        Check("...Kukuru | Vege | Veq | Vegetable | Ftable: the vegetable node that gives Kukuru", $"{Nd("Kukuru")}|{Nd("Vege")}|{Nd("Veq")}|{Nd("Vegetable")}|{Nd("Ftable")}", "Kukuru|Kukuru|Kukuru|Kukuru|Kukuru");
        Check("...Odyle | Qdyle | Odyle Energy Cube | Gem", $"{Nd("Odyle")}|{Nd("Qdyle")}|{Nd("Odyle Energy Cube")}|{Nd("Gem")}", "Odyle|Odyle|Odyle|Gemstone");
        Check("...not nodes: Moe | Idk | Divine Auldor | Swoly | Cap", $"{Nd("Moe")}|{Nd("Idk")}|{Nd("Divine Auldor")}|{Nd("Swoly")}|{Nd("Commer")}", "-|-|-|-|-");
        var gt = new TrackerSession(null, settings, items, "Test");
        var n0 = new DateTime(2026, 10, 24, 19, 59, 0, DateTimeKind.Utc);
        Check("...an enemy's name holding a node word is the enemy's (Red Cap Fungen, a misread Aullaeu Forest Odyle Spidr)", $"{gt.Target.SeeNode("Red Cap Fungen", n0)} {gt.Target.SeeNode("Aullaeu Forest Odyle Spidr", n0)}", "False False");
        Check("...\"Vege\" on the bar: a node, credited to gathering", $"{gt.Target.SeeNode("Vege", n0)} {gt.Target.Node?.Name}", "True Kukuru");
        // every race is an attempt; a result with no race around it is a race between passes; a fail line and the bar's Fail
        // race 1 s apart are one failed attempt; an upgrade roll is the same gather's
        var ga = new TrackerSession(null, settings, items, "Test");
        ga.Engine.SetZone("Eastern Cantas Valley");
        string Att(TrackerSession ss) => string.Join(" ", ss.Engine.NodeSnapshot().OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value.Ok}/{kv.Value.Failed}"));
        var chatG = new List<string> { "[Player1] hi" };
        void ChatG(DateTime at, string? line)
        {
            if (line != null) chatG.Add(line);
            for (int i = 0; i < 4; i++) ga.ChatGated(new List<string>(chatG), at.AddSeconds(i * 0.4), Gate.Run);
            ga.FlushVotes(at.AddSeconds(1.6));
        }
        ChatG(n0, null);
        ga.ProcessList(L("Orich x1", "Profes x1", "Orichalcum Ore x1", "Success x1"), n0.AddSeconds(2));
        ga.GatherOutcome(n0.AddSeconds(5), true, false);
        ChatG(n0.AddSeconds(5.5), "Orichalcum Ore acquired.");
        Check("a bar race on Success with its chat line: one Orichalcum Ore attempt, named by the panel", Att(ga), "Orichalcum Ore=1/0");
        ga.GatherOutcome(n0.AddSeconds(11), true, true);
        Check("...its upgrade roll: the same attempt", Att(ga), "Orichalcum Ore=1/0");
        ga.ProcessList(L("Orich x1", "Profes x1", "Orichalcum Ore x1", "Success x1"), n0.AddSeconds(16));
        ChatG(n0.AddSeconds(20), "Orichalcum Ore acquired.");
        ga.GatherTick(n0.AddSeconds(30));
        Check("...a result 15 s on with no race seen: counted from the result", Att(ga), "Orichalcum Ore=2/0");
        Check("...and logged", File.ReadLines(CrashLog.ReadsPath).Any(l => l.Contains("gather: race not seen, counted from the result")) ? "logged" : "not logged", "logged");
        ga.GatherOutcome(n0.AddSeconds(40), false, false);
        ChatG(n0.AddSeconds(40.8), "Essence Extraction failed");
        Check("...the bar's Fail race and its \"Essence Extraction failed\" 0.8 s later: one failed attempt, mining's (not Odyle's)", Att(ga) + " " + string.Join(" ", ga.Engine.SkillSnapshot().OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Nodes}/{kv.Value.Failed}")), "Orichalcum Ore=2/1 Ore=3/1");
        // Odyle gathered inside a dungeon run is that run's loot, its attempt not farming's (Steven, 2026-11-11: "the odyle inside
        // of a dungeon is farmed inside of the dungeon and should count as a drop there - not the zone u return to")
        {
            var gd = new TrackerSession(null, settings, items, "Test");
            var d0 = n0.AddMinutes(30);
            gd.ApplyZone("Fire Temple", d0); gd.UpdateDoing(d0);
            var chatD = new List<string> { "[Player1] hi" };
            void ChatD(DateTime at, string line)
            {
                chatD.Add(line);
                for (int i = 0; i < 4; i++) gd.ChatGated(new List<string>(chatD), at.AddSeconds(i * 0.4), Gate.Run);
                gd.FlushVotes(at.AddSeconds(1.6));
            }
            ChatD(d0.AddSeconds(5), "[Player2] pull");
            gd.ProcessList(L("Profes x1", "Odyle x1", "Success x1"), d0.AddSeconds(20));
            gd.GatherOutcome(d0.AddSeconds(23), true, false);
            ChatD(d0.AddSeconds(23.5), "Odyle acquired.");
            var dRun = gd.Instances.CurrentRun;
            long odyle = items.IdOf("Odyle");
            Check("Odyle gathered inside a dungeon run: the run's loot, not farming's, its attempt not farming's either",
                $"run {(dRun == null ? -1 : dRun.Items.GetValueOrDefault(odyle) + dRun.BoundItems.GetValueOrDefault(odyle))} · farming {gd.Engine.Items.GetValueOrDefault(odyle)} · attempts {gd.Engine.SkillSnapshot().Values.Sum(k => k.Nodes)}",
                "run 1 · farming 0 · attempts 0");
        }
        // a race nobody named: still an attempt, under "unknown node"
        var gu = new TrackerSession(null, settings, items, "Test");
        gu.Engine.SetZone("Eastern Cantas Valley");
        gu.GatherOutcome(n0, true, false);
        gu.GatherOutcome(n0.AddSeconds(8), false, false);
        Check("races with no name anywhere: attempts all the same", Att(gu), "unknown node=1/1");
        // ...the target bar's node names them, and its result renames one the bar named loosely
        var gn = new TrackerSession(null, settings, items, "Test");
        gn.Engine.SetZone("Eastern Cantas Valley");
        gn.Target.SeeNode("Ore", n0);
        gn.GatherOutcome(n0.AddSeconds(4), false, false);
        gn.GatherOutcome(n0.AddSeconds(9), true, false);
        Check("races on a node the target bar read as \"Ore\": Orichalcum Ore's", Att(gn), "Orichalcum Ore=1/1");

        // garbled reads over lines that were already on screen: nothing more
        var s2 = new TrackerSession(null, settings, items, "Test");
        var old = new List<string> { "Acquired Odyle x3.", "[Player1] hello" };
        s2.ProcessChat(new List<string> { "[Player2] hi" }, t0);
        s2.ProcessChat(new List<string> { "[Player2] hi", "Acquired Odyle x3.", "[Player1] hello" }, t0.AddSeconds(1));
        for (int i = 2; i < 5; i++) s2.ProcessChat(new List<string> { "[Player2] hi", "Acquired Odyle x3.", "[Player1] hello" }, t0.AddSeconds(i));
        int counted = n(s2.Engine, "Odyle");
        s2.ProcessChat(new List<string> { "xqzv", "Acqu ired 0dyle x3", "pl ayerl hel" }, t0.AddSeconds(6));
        s2.ProcessChat(new List<string> { "Acquired Odyle x3.", "[Player1] hello", "[Player5] new" }, t0.AddSeconds(7));
        s2.ProcessChat(new List<string> { "Acquired Odyle x3.", "[Player1] hello", "[Player5] new" }, t0.AddSeconds(8));
        s2.FlushVotes(t0.AddSeconds(9));
        Check("a line already on screen before the garble: not again", $"{counted} {n(s2.Engine, "Odyle")}", "3 3");
        return ok;
    }

    /// <summary>
    /// Farming and gathering at once (Steven, 2026-10-23): the tiles show one mixed set while both happened in the last
    /// five minutes, and the run says how focused it was (focus), which the site's per-hour figures go by.
    /// </summary>
    static bool MixedTest(ItemDictionary items, Settings settings)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nFarming and gathering at once (2026-10-23):");
        var t0 = new DateTime(2026, 10, 23, 18, 0, 0, DateTimeKind.Utc);
        var e = new SessionEngine(items);
        Check("nothing yet: no focus, not mixed", $"{e.Focus?.ToString() ?? "none"} {e.MixedAt(t0)}", "none False");
        // twelve minutes of mobs, one a minute
        for (int i = 0; i < 12; i++) { e.Apply(new KinahChanged(t0.AddMinutes(i), 300, false)); e.Apply(new CurrencyGained(t0.AddMinutes(i), "Papis Soul Points", 1, "Papis")); }
        Check("mobs only: focus 1, not mixed", $"{e.Focus} {e.MixedAt(t0.AddMinutes(11.5))}", "1 False");
        // then a node between the mobs
        e.Apply(new ItemAcquired(t0.AddMinutes(12), items.IdOf("Orichalcum Ore"), 1, false));
        Check("a node among the mobs: mixed", $"{e.MixedAt(t0.AddMinutes(12.2))}", "True");
        e.Apply(new KinahChanged(t0.AddMinutes(13), 300, false));
        Check("mobs again, four minutes on: still mixed (no flip back)", $"{e.MixedAt(t0.AddMinutes(16))}", "True");
        Check("five minutes and more of mobs alone: back to farming", $"{e.MixedAt(t0.AddMinutes(17.5))}", "False");
        // as many minutes gathering as farming
        for (int i = 0; i < 12; i++) e.Apply(new ItemAcquired(t0.AddMinutes(20 + i), items.IdOf("Orichalcum Ore"), 1, false));
        Check("13 kill minutes, 13 gather minutes: focus 0.5", $"{e.Focus}", "0.5");
        var json = System.Text.Json.JsonSerializer.Serialize(RunPayload.Build(e, settings, "run", "Open world", "na_e", "", items));
        Check("the run carries its focus", System.Text.RegularExpressions.Regex.Match(json, "\"focus\":[0-9.]+").Value, "\"focus\":0.5");
        Check("...and a run with neither carries none", System.Text.Json.JsonSerializer.Serialize(RunPayload.Build(new SessionEngine(items), settings, "run", "Open world", "na_e", "", items)).Contains("focus") ? "focus" : "absent", "absent");
        return ok;
    }

    /// <summary>Another character in the world (Steven, 2026-10-23: log off or switch character, close the run and start fresh).</summary>
    static bool RelogTest()
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nLogging off and another character (2026-10-23):");
        var t0 = new DateTime(2026, 10, 23, 18, 0, 0, DateTimeKind.Utc);
        // one tick: whether the counter shows, the balance it was last trusted at (and when), when the zone was last read
        string Tick(RelogDetector d, double s, bool counter, long? bal, double? trustedAt, double zoneAt) =>
            d.Observe(t0.AddSeconds(s), counter, bal, trustedAt is double ta ? (DateTime?)t0.AddSeconds(ta) : null, t0.AddSeconds(zoneAt)) ?? "none";
        var d1 = new RelogDetector();
        Tick(d1, 0, true, 500_000, 0, 0); Tick(d1, 10, true, 500_000, 10, 10);
        // a loading screen: both gone a while, the same balance after
        Tick(d1, 20, false, 500_000, 10, 10); Tick(d1, 30, false, 500_000, 10, 10); Tick(d1, 40, false, 500_000, 10, 10);
        Check("a loading screen (same balance after): nothing", $"{Tick(d1, 50, true, 500_000, 50, 50)}", "none");
        // a window over the counter while the zone still reads, and a sale meanwhile: nothing
        var d2 = new RelogDetector();
        Tick(d2, 0, true, 500_000, 0, 0);
        for (int s = 10; s <= 60; s += 10) Tick(d2, s, false, 500_000, 0, s);
        Check("the counter hidden, the zone still read, a sale: nothing", $"{Tick(d2, 70, true, 650_000, 70, 70)}", "none");
        // the character screen, then another character: both gone 40 s, then a new balance read twice
        var d3 = new RelogDetector();
        Tick(d3, 0, true, 500_000, 0, 0);
        for (int s = 10; s <= 50; s += 10) Tick(d3, s, false, 500_000, 0, 0);
        Check("...back with a balance not yet read twice: wait", $"{Tick(d3, 60, true, 500_000, 0, 60)}", "none");
        Check("another character (a new balance, read twice): reset", Tick(d3, 70, true, 1_250_000, 70, 70).Contains("another character") ? "reset" : "none", "reset");
        Check("...and not again on the next read", $"{Tick(d3, 80, true, 1_250_000, 80, 80)}", "none");
        // the same character logging back in: the same balance, nothing
        var d4 = new RelogDetector();
        Tick(d4, 0, true, 777, 0, 0);
        for (int s = 10; s <= 60; s += 10) Tick(d4, s, false, 777, 0, 0);
        Check("the same character back (the same balance): nothing", $"{Tick(d4, 70, true, 777, 70, 70)}", "none");
        // a short blink of both (under 20 s) with a changed balance is not a log-off
        var d5 = new RelogDetector();
        Tick(d5, 0, true, 1000, 0, 0); Tick(d5, 5, false, 1000, 0, -30);
        Check("both gone under 20 s: nothing", $"{Tick(d5, 15, true, 2000, 15, 15)}", "none");
        // the character screen and back on the same character (Steven: "same as a switch: save and start fresh")
        var d6 = new RelogDetector();
        Tick(d6, 0, true, 900, 0, 0);
        for (int s = 10; s <= 40; s += 10) Tick(d6, s, false, 900, 0, 0);
        Check("the character screen while the interface is gone: reset", d6.CharacterScreen(t0.AddSeconds(40)) != null ? "reset" : "none", "reset");
        Check("...seen again on the same visit: nothing", d6.CharacterScreen(t0.AddSeconds(45)) != null ? "reset" : "none", "none");
        Check("...back on the same character: nothing more", $"{Tick(d6, 60, true, 900, 60, 60)}", "none");
        Check("...and with the interface showing it can't be the screen", new RelogDetector().CharacterScreen(t0) != null ? "reset" : "none", "none");
        Check("the character screen's words; a loading tip isn't them",
            $"{RelogDetector.IsCharacterScreen(new[] { "Create Character", "Siel" })} {RelogDetector.IsCharacterScreen(new[] { "Loading...", "Tip: enter the world of Atreia" })} {RelogDetector.IsCharacterScreen(new[] { "Enter World", "Log Out" })}",
            "True False True");
        return ok;
    }

    static bool BestTest(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nRegion prices, best hour per zone, the panel's figures (0.7.6):");
        var tmp = TestTemp.Path("kl-best-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var oldPrices = PriceBook.PathOverride; var oldDir = BestRuns.DirOverride;
        try
        {
            PriceBook.PathOverride = Path.Combine(tmp, "prices.json"); BestRuns.DirOverride = tmp; BestRuns.Reset();
            PriceBook.SetBoard(new() { ["Spiritstone"] = 7_000 });
            PriceBook.SetRegionBoards(new[] { new Dictionary<string, long> { ["Thick hide"] = 1_000, ["Spiritstone"] = 9_000 }, new Dictionary<string, long> { ["Thick hide"] = 1_400 }, new Dictionary<string, long> { ["Thick hide"] = 1_100 } });
            // 2026-11-09 (Steven: "they should be based on ur charcters server in real time"): the server's own board first, sure or
            // not; then (Steven, later that day: "everything need SOME type of price") the other servers' middle, unsure, for
            // an item the server has none of; it never costs a craft
            Check("the server's own board first; the other servers' middle only for what it lacks, unsure, never a craft cost", $"{PriceBook.Price("Spiritstone")} {PriceBook.SourceOf("Spiritstone")} {PriceBook.Price("thick hide")?.ToString() ?? "none"} {PriceBook.SourceOf("Thick hide")} {PriceBook.QuoteOf("Thick hide")?.Sure} {PriceBook.CostPrice("Thick hide")?.ToString() ?? "none"} {PriceBook.SourceOf("Manastone")}", "7000 Server 1100 Region False none None");
            {
                // 2026-11-03: Siel's Artisan's Steamed Cypri, 44,994 with 57 listings, was dropped as 3x a region middle two lone
                // asks (14,000 and 1,000) had sunk to 14,000, and the card said 12.3K. The site's pick stands (it was judged against
                // the region already); an older board's lowest ask 3x the region still gives way; lone asks never make the middle
                PriceBook.SetBoardQuotes(new() { ["Artisan's Steamed Cypri"] = new PriceBook.BoardQuote(44_994, PriceBook.From.Feed, 57, true, null, Picked: true), ["Odd Sword"] = new PriceBook.BoardQuote(45_000, PriceBook.From.Feed, 1, false, null) });
                PriceBook.SetRegionBoards(new long[] { 1_000, 14_000, 14_000, 19_975, 26_000, 52_000 }.Select(p => new Dictionary<string, long> { ["Artisan's Steamed Cypri"] = p, ["Odd Sword"] = p }));
                Check("the site's pick is never an outlier here; an older board's lone ask 3x the region gives way to it", $"{PriceBook.Price("Artisan's Steamed Cypri")} {PriceBook.SourceOf("Artisan's Steamed Cypri")} · {PriceBook.QuoteOf("Odd Sword")?.Price.ToString() ?? "none"} {PriceBook.SourceOf("Odd Sword")}", "44994 Feed · 14000 Region");
                var sure = PriceBook.ParseBoard("""{"items":[{"item":"Artisan's Steamed Cypri","price":14000,"price_from":"feed","readings":1,"sure":false},{"item":"Cypri","price":6499,"price_from":"feed","readings":23,"sure":true}]}""", null, sureOnly: true);
                Check("the region middle takes only sure prices from a board", string.Join(",", sure.Select(kv => kv.Key + "=" + kv.Value)), "Cypri=6499");
            }
            {
                // 2026-11-08: the Crafting card showed Intermediate Manastone costing 269,905 a craft: 5 Lesser Manastone at Siel's
                // 53,333 (6 listings) + 3 Spiritstone Powder at 280 + 2 Professional Ink (Bound) at the NPC's 1,200, for one stone
                // that sells for 80,000. The price stands (it is Siel's market) but the profit is unsure; with Siel showing none,
                // the other servers' 80,000 middle no longer prices it; a day-old board price is unsure (real time)
                var now = DateTime.UtcNow;
                Dictionary<string, PriceBook.BoardQuote> Siel(int lesserListings, DateTime? lesserAt = null) => new()
                {
                    ["Lesser Manastone"] = new(53_333, PriceBook.From.Feed, lesserListings, true, lesserAt ?? now, Picked: true),
                    ["Spiritstone Powder"] = new(280, PriceBook.From.Feed, 9, true, now, Picked: true),
                    ["Intermediate Manastone"] = new(80_000, PriceBook.From.Feed, 40, true, now, Picked: true),
                    ["Superior Manastone"] = new(720_000, PriceBook.From.Feed, 69, true, now, Picked: true),
                };
                var im = RecipeBook.For("Intermediate Manastone", 0)!;
                string Thin() => CraftMath.ThinWords(CraftMath.Thin(im, PriceBook.QuoteOf, PriceBook.Farmed)) is { Length: > 0 } w ? w : "not thin";
                PriceBook.SetBoardQuotes(Siel(6));
                Check("Intermediate Manastone: Siel's cost, Lesser flagged thin", $"{RecipeBook.CostPerTry("Intermediate Manastone", out int u1):N0} unpriced {u1} · {Thin()}", "269,905 unpriced 0 · Lesser Manastone on 6 listings");
                PriceBook.SetBoardQuotes(Siel(12));
                Check("on 12 listings it is the market: not thin", Thin(), "not thin");
                PriceBook.SetBoardQuotes(Siel(6));
                PriceBook.SetFarmed("Lesser Manastone", true);
                Check("ticked I have these: free, never thin", $"{RecipeBook.CostPerTry("Intermediate Manastone", out _):N0} · {Thin()}", "3,240 · not thin");
                PriceBook.SetFarmed("Lesser Manastone", false);
                PriceBook.SetTyped("Lesser Manastone", 9_000, now);
                Check("a typed price is the player's own: never thin", $"{RecipeBook.CostPerTry("Intermediate Manastone", out _):N0} · {Thin()}", "48,240 · not thin");
                PriceBook.SetTyped("Lesser Manastone", 0, now);
                var noLesser = Siel(6); noLesser.Remove("Lesser Manastone");
                PriceBook.SetBoardQuotes(noLesser);
                PriceBook.SetRegionBoards(Enumerable.Range(0, 7).Select(_ => new Dictionary<string, long> { ["Lesser Manastone"] = 80_000 }));
                Check("none on Siel: the other servers' 80,000 shows (≈) but is not the cost", $"{PriceBook.QuoteOf("Lesser Manastone")?.Price.ToString() ?? "none"} {PriceBook.SourceOf("Lesser Manastone")} · cost {RecipeBook.CostPerTry("Intermediate Manastone", out int u2):N0} unpriced {u2} · {Thin()}", "80000 Region · cost 3,240 unpriced 1 · not thin");
                PriceBook.SetBoardQuotes(Siel(40, now.AddHours(-30)));
                Check("a Siel price last seen 30 h ago is unsure but still the cost", $"{PriceBook.QuoteOf("Lesser Manastone")?.Sure} · unpriced {(RecipeBook.CostPerTry("Intermediate Manastone", out int u3) is not null ? u3 : -1)}", "False · unpriced 0");
                // 2026-11-09: Siel's Inina Pasta, 2 asks at 8,500 the site set aside against a 2,221 middle: the server's asks stand, unsure
                var inina = PriceBook.ParseQuotes("""{"items":[{"item":"Inina Pasta","price":null,"price_from":null,"readings":0,"sure":false,"listings":2,"lowest_seen_at":"2026-11-09T23:07:58Z","region_price":2221,"region_servers":3,"dropped":{"price":8500,"why":"region"}},{"item":"Inina","price":5550,"price_from":"feed","readings":1,"sure":false}]}""", null);
                Check("an ask the site set aside is still the server's price, unsure; a lone listing stands too", string.Join(", ", inina.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} {kv.Value.Price} {kv.Value.Readings} {(kv.Value.Sure ? "sure" : "unsure")}")), "Inina 5550 1 unsure, Inina Pasta 8500 2 unsure");
                // 2026-11-21: Siel's Forgotten Gloves, one ask at 10,000,999 the site set aside against 1,000 on 2 servers: a joke, no price
                var gloves = PriceBook.ParseQuotes("""{"items":[{"item":"Forgotten Gloves","price":null,"price_from":null,"readings":0,"sure":false,"listings":1,"lowest_seen_at":"2026-11-21T21:07:58Z","region_price":1000,"region_servers":2,"dropped":{"price":10000999,"why":"own"}}]}""", null);
                Check("a set-aside ask over 5x the region's middle is a joke listing: no price", gloves.ContainsKey("Forgotten Gloves") ? $"priced {gloves["Forgotten Gloves"].Price}" : "none", "none");
                // 2026-11-21: Siel's Shade Helm, one ask at 30,000,013 the site set aside, no other server's price: no price (it
                // would have counted about 26.4M). The same ask with a week of readings under it stands, unsure
                var helm = PriceBook.ParseQuotes("""{"items":[{"item":"210360021","lowest_ask":30000013,"lowest_seen_at":"2026-11-21T23:07:59Z","stale":false,"last_ask":30000013,"median_7d":30000013,"median_24h":30000013,"change_24h":0,"n_obs":1,"listings":1,"name":"Shade Helm","price":null,"price_from":null,"readings":0,"sure":false,"dropped":{"price":30000013,"why":"own"}},{"item":"Shade Boots","median_7d":40000,"n_obs":5,"listings":1,"price":null,"price_from":null,"readings":0,"sure":false,"lowest_seen_at":"2026-11-21T23:07:59Z","dropped":{"price":45000,"why":"own"}},{"item":"Shade Gloves","median_7d":40000,"n_obs":5,"listings":1,"price":null,"price_from":null,"readings":0,"sure":false,"lowest_seen_at":"2026-11-21T23:07:59Z","dropped":{"price":9000000,"why":"own"}}]}""", null);
                Check("a set-aside ask with no region price: none, unless a week of 2+ readings backs it", string.Join(", ", new[] { "210360021", "Shade Boots", "Shade Gloves" }.Select(k => helm.TryGetValue(k, out var q) ? $"{k} {q.Price} {(q.Sure ? "sure" : "unsure")}" : $"{k} none")), "210360021 none, Shade Boots 45000 unsure, Shade Gloves none");
                // a gear recipe's Splendent input on plenty of listings costs more than the output by design: never thin
                PriceBook.SetBoardQuotes(new() { ["Expert's Splendent Orichalcum Greatsword"] = new(1_749_998, PriceBook.From.Feed, 24, true, now, Picked: true), ["Artisan's Orichalcum Greatsword"] = new(199_960, PriceBook.From.Feed, 43, true, now, Picked: true) });
                var gs = RecipeBook.For("Artisan's Orichalcum Greatsword", 0);
                Check("an Expert's Splendent input on 24 listings is not thin", gs == null ? "no recipe" : CraftMath.Thin(gs, PriceBook.QuoteOf, PriceBook.Farmed).Count.ToString(), "0");
                PriceBook.SetRegionBoards(Array.Empty<Dictionary<string, long>>());
            }
            {
                PriceBook.SetBoard(new() { ["Spiritstone"] = 7_000, ["Thick hide"] = 1_100 });
            }

            var t0 = DateTime.UtcNow;
            long hide = items.IdOf("Thick hide");
            var stay = new SessionEngine(items);
            stay.SetZone("Western Cantas Valley");
            for (int i = 0; i < 10; i++) stay.Apply(new KinahChanged(t0, 5_000, false));   // ten mobs (one 50,000 line would be a quest reward)
            stay.Apply(new ItemAcquired(t0, hide, 10, false));
            Check("a stay's value: Kinah plus loot after the cut", BestRuns.Value(stay).ToString(), (50_000 + (long)Math.Round(11_000 * PriceBook.SellerKeeps)).ToString());
            Check("under ten minutes doesn't count", BestRuns.Offer("Siel (Elyos)", "Western Cantas Valley", 100_000, 9 * 60).ToString(), "False");
            Check("twenty minutes sets the best", $"{BestRuns.Offer("Siel (Elyos)", "Western Cantas Valley", 100_000, 20 * 60)} {BestRuns.For("Siel (Elyos)", "Western Cantas Valley")?.PerHr}", "True 300000");
            Check("a slower stay leaves it", $"{BestRuns.Offer("Siel (Elyos)", "Western Cantas Valley", 100_000, 40 * 60)} {BestRuns.For("Siel (Elyos)", "Western Cantas Valley")?.PerHr}", "False 300000");
            Check("kept per server", (BestRuns.For("Nezekan (Elyos)", "Western Cantas Valley") == null).ToString(), "True");
            BestRuns.Reset();
            Check("read back from best.json", BestRuns.For("Siel (Elyos)", "Western Cantas Valley")?.PerHr.ToString() ?? "none", "300000");
            // the recap's "vs your average here" (2026-11-11): the zone's earlier saved stays on the server, the run just saved left out
            File.WriteAllLines(Path.Combine(tmp, "sessions.jsonl"), new[]
            {
                """{"started":"2026-11-01 20:00","server":"Siel (Elyos)","zones":{"Western Cantas Valley":{"minutes":30,"kinah":300000}}}""",
                """{"started":"2026-11-02 20:00","server":"Siel (Elyos)","zones":{"Western Cantas Valley":{"minutes":5,"kinah":50000},"Kraka Footpath":{"minutes":20,"kinah":100000}}}""",
                """{"started":"2026-11-03 20:00","server":"Nezekan (Elyos)","zones":{"Western Cantas Valley":{"minutes":30,"kinah":900000}}}""",
                "not json",
                """{"started":"2026-11-04 20:00","server":"Siel (Elyos)","zones":{"western cantas valley":{"minutes":60,"kinah":500000}}}""",
                """{"started":"2026-11-05 20:00","server":"Siel (Elyos)","zones":{"Western Cantas Valley":{"minutes":20,"kinah":200000}}}""",
            });
            Check("a zone's earlier stays: this server, ten minutes or more, not the run just saved", string.Join(" ", BestRuns.Stays("Siel (Elyos)", "Western Cantas Valley", "2026-11-05 20:00").Select(x => $"{x.Value}/{x.Seconds}")), "300000/1800 500000/3600");
            // the lines are skipped unread unless they name the server and the zone, as the file's JSON writes them (an apostrophe escaped)
            File.AppendAllText(Path.Combine(tmp, "sessions.jsonl"), """{"started":"2026-11-06 20:00","server":"Siel (Elyos)","zones":{"Ara's Rest":{"minutes":30,"kinah":90000}}}""" + "\n");
            Check("a zone named with an apostrophe is still found in the file", string.Join(" ", BestRuns.Stays("Siel (Elyos)", "Ara's Rest", "").Select(x => $"{x.Value}/{x.Seconds}")), "90000/1800");

            Check("panel fields in panel order", string.Join(",", Ui.HudFields.Parse("total, rate,time,nope")), "time,rate,total");
            Check("an empty choice keeps the clock", string.Join(",", Ui.HudFields.Parse("")), "time");

            // the 0.7.7 test work, ported: bases, short loot-list names, vendor costs
            Check("a base is a base, a field isn't", $"{ZoneLocator.IsBase("Dawn Legion Base")} {ZoneLocator.IsBase("Andsha Forward Base")} {ZoneLocator.IsBase("Western Cantas Valley")}", "True True False");
            Check("a short name counts only read exactly", $"{items.KnowsExactly("Aria")} {items.KnowsExactly("Aryia")}", "True False");
            var pepper = RecipeBook.ForOutput("Artisan's Fruit Salad")?.Materials.FirstOrDefault(m => m.Item.Contains("(Bound)"))?.Item;
            if (pepper != null)
            {
                PriceBook.SetBoard(new() { ["Fresh Fruit"] = 900 });
                // the pepper's NPC price ships in data/vendor-prices.json (880): a full cost with nothing typed
                var before = RecipeBook.CostPerTry("Artisan's Fruit Salad", out _, out int vendorBefore);
                Check("a shipped NPC price joins the recipe's cost", $"{PriceBook.ShippedVendorPrice(pepper)} {before} vendor {vendorBefore}", "880 6260 vendor 0");
                PriceBook.SetVendorPrice(pepper, 150);
                var after = RecipeBook.CostPerTry("Artisan's Fruit Salad", out _, out int vendorAfter);
                PriceBook.SetVendorPrice(pepper, 0);
                Check("a typed NPC cost wins over the shipped one", $"{after} vendor {vendorAfter} -> {RecipeBook.CostPerTry("Artisan's Fruit Salad", out _, out _)}", "4800 vendor 0 -> 6260");
                // "I have these": a farmed material costs nothing and isn't unpriced; unticked, its price is back
                PriceBook.SetFarmed("Fresh Fruit", true);
                var free = RecipeBook.CostPerTry("Artisan's Fruit Salad", out int unpFree, out int venFree, out int farmedN);
                PriceBook.Reset();
                bool kept = PriceBook.Farmed("fresh  fruit");
                PriceBook.SetFarmed("Fresh Fruit", false);
                var back = RecipeBook.CostPerTry("Artisan's Fruit Salad", out int unpBack, out _, out int farmedBack);
                Check("a farmed material counts zero, not as unpriced", $"{free} unpriced {unpFree} vendor {venFree} farmed {farmedN} kept {kept}", "1760 unpriced 0 vendor 0 farmed 1 kept True");
                Check("unticked, the farmed material is priced again", $"{back} unpriced {unpBack} farmed {farmedBack}", "6260 unpriced 0 farmed 0");
                // a material with no price: the cost is the priced part, at least, and the material is counted
                PriceBook.SetBoard(new());
                var missing = new List<string>();
                var least = RecipeBook.CostPerTry("Artisan's Fruit Salad", out int unpLeast, out int venLeast, out _, missing);
                Check("one unpriced material: the cost of the priced part", $"{least} unpriced {unpLeast} vendor {venLeast} missing {string.Join(",", missing)}", "1760 unpriced 1 vendor 0 missing Fresh Fruit");
                // a null shipped price is no price: the vendor material is unpriced, typed or not
                PriceBook.SetBoard(new() { ["Fresh Fruit"] = 900 });
                PriceBook.SetShippedVendor(new() { [pepper] = null });
                var noShip = RecipeBook.CostPerTry("Artisan's Fruit Salad", out _, out int venNoShip);
                PriceBook.SetShippedVendor(null);
                Check("a null shipped NPC price leaves the material unpriced", $"{noShip} vendor {venNoShip}", "4500 vendor 1");
            }
            PriceBook.SetShippedVendor(new() { ["Made-up Spice (Bound)"] = null, ["Made-up Salt (Bound)"] = 300 });
            var shippedSalt = PriceBook.VendorPrice("Made-up Salt (Bound)");
            PriceBook.SetVendorPrice("Made-up Salt (Bound)", 450);
            var typedSalt = PriceBook.VendorPrice("Made-up Salt (Bound)");
            PriceBook.SetVendorPrice("Made-up Salt (Bound)", 0);
            Check("shipped NPC price, typed wins, null is no price", $"{shippedSalt} {typedSalt} {PriceBook.VendorPrice("Made-up Salt (Bound)")} {PriceBook.VendorPrice("Made-up Spice (Bound)")?.ToString() ?? "none"}", "300 450 300 none");
            PriceBook.SetShippedVendor(null);
        }
        finally
        {
            PriceBook.PathOverride = oldPrices; BestRuns.DirOverride = oldDir; BestRuns.Reset();
            PriceBook.SetBoard(new()); PriceBook.SetRegionBoards(Array.Empty<Dictionary<string, long>>()); PriceBook.SetShippedVendor(null);
            try { Directory.Delete(tmp, true); } catch (Exception) { }
        }
        return ok;
    }

    /// <summary>
    /// The 0.7 reads: Market sale, listing and expiry lines, craft and enchant results, how the engine counts them,
    /// what the run payload carries, and how the balance counter is found and trusted. Only "Successfully crafted …" is a
    /// confirmed wording; the rest are the likely ones and get replaced by the client's own lines once they're collected.
    /// </summary>
    static bool TradeTest(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect)
        {
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {what,-58} -> {got,-46} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        var parser = new ChatParser(items);
        string One(string line) { var evs = parser.Parse(line, DateTime.UtcNow).Select(e => Describe(e, items)).ToList(); return evs.Count == 0 ? "(ignored)" : string.Join("; ", evs); }

        Console.WriteLine("\nMarket, craft and enchant lines (0.7):");
        (string line, string expect)[] lines =
        {
            ("Your Spiritstone x10 sold for 75,200 Kina.", "sold: Spiritstone ×10 for 75,200"),
            ("Spiritstone x10 has been sold for 75,200 Kina.", "sold: Spiritstone ×10 for 75,200"),
            ("Sold Raw Leather x20 for 298,980 Kina.", "sold: Raw Leather ×20 for 298,980"),
            ("The Market sold your Fine Odyle x2 for 37,8OO Kina.", "sold: Fine Odyle ×2 for 37,800"),
            ("Registered Spiritstone x10 on the Market for 75,200 Kina.", "listed: Spiritstone ×10 for 75,200"),
            ("Spiritstone x5 has been registered on the Market.", "listed: Spiritstone ×5"),
            ("Join request registered.", "(ignored)"),
            ("Listing for Spiritstone x10 has expired.", "expired: Spiritstone ×10"),
            // the World Market (from 2026-11-25): read, and marked so it never prices this server
            ("Your Spiritstone x10 sold on the World Market for 75,200 Kina.", "sold: Spiritstone ×10 for 75,200 (World Market)"),
            ("Spiritstone x10 has been registered on the World Market for 75,200 Kina.", "listed: Spiritstone ×10 for 75,200 (World Market)"),
            ("Registered Spiritstone x10 on the Server Market for 75,200 Kina.", "listed: Spiritstone ×10 for 75,200"),
            ("Your Raw Leather World Market listing has expired.", "expired: Raw Leather ×1 (World Market)"),
            ("Your Raw Leather listing has expired.", "expired: Raw Leather ×1"),
            ("Blessing of Rock has expired.", "(ignored)"),
            ("Successfully crafted Orichalcum Ingot.", "craft ok: Orichalcum Ingot"),
            ("Successfully crafted Orichalcl", "craft ok: Orichalcl"),
            ("Great success! Successfully crafted Orichalcum Ingot x2.", "craft ok: Orichalcum Ingot"),
            ("Crafting failed.", "craft failed: ?"),
            ("Failed to craft Orichalcum Ingot.", "craft failed: Orichalcum Ingot"),
            ("Orichalcum Ingot crafting failed.", "craft failed: Orichalcum Ingot"),
            ("Enchantment succeeded: Tahabata's Sword +11", "enchant ok: Tahabata's Sword +10 → +11"),
            ("Successfully enchanted Tahabata's Sword to +11.", "enchant ok: Tahabata's Sword +10 → +11"),
            ("Enchantment failed. Tahabata's Sword +10", "enchant failed: Tahabata's Sword +10 → +11"),
            ("Failed to enchant Tahabata's Sword +10.", "enchant failed: Tahabata's Sword +10 → +11"),
            ("Enchanting failed. The level dropped to +9.", "enchant failed: ? +? → +?"),
            ("Enchantment Stone acquired.", "(ignored)"),
            ("Acquired 67,676 Kina from the Market.", "reward: Market proceeds ×1 (skipped)"),
            ("Acquired 520 Kina.", "Kinah +520"),
            ("[ZenBytez] Crafted a Chalice cause my first", "(ignored)"),
        };
        foreach (var (line, expect) in lines) Check(line, One(line), expect);

        Console.WriteLine("\nEngine (0.7):");
        var e = new SessionEngine(items); var t0 = DateTime.UtcNow;
        long ingot = items.IdOf("Orichalcum Ingot");
        e.CraftPanelSeen("Orichalcum Ingot", t0);
        e.Apply(new CraftResult(t0, "Orichalcum Ingot", true) { Via = SessionEngine.CraftPanelVia });
        e.Apply(new ItemAcquired(t0.AddSeconds(1), ingot, 1, false));                // the craft's own item line
        e.Apply(new CraftResult(t0.AddSeconds(20), "", false) { Via = SessionEngine.CraftPanelVia });   // the next race failed: same recipe
        e.Apply(new ItemAcquired(t0.AddSeconds(40), ingot, 1, false));               // later, the panel long gone: a drop
        e.Apply(new EnchantResult(t0, "Tahabata's Sword", 10, 11, false));
        e.Apply(new EnchantResult(t0, "Tahabata's Sword", 10, 11, true));
        e.Apply(new EnchantResult(t0, "", -1, -1, false));
        var (crafts, enchants) = e.OddsSnapshot();
        var ingotKey = items.KeyOf(ingot);
        Check("craft output not a drop, later pickup is", $"skipped {e.CraftedSkipped}, drops {e.Items.GetValueOrDefault(ingot)}", "skipped 1, drops 1");
        Check("unnamed craft failure goes to the last recipe", crafts.TryGetValue(ingotKey, out var co) ? $"{co.Ok} ok, {co.Fail} failed" : "missing", "1 ok, 1 failed");
        Check("enchant step key", string.Join(" ", enchants.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value.Ok}/{k.Value.Attempts}")), "?|?|?=0/1 Tahabata's Sword|10|11=1/2");
        var odds = OddsPayload.From(e);
        Check("shared odds leave out unknown items", $"crafts {odds?.crafts?.Count ?? 0}, enchants {string.Join(",", odds?.enchants?.Keys ?? Enumerable.Empty<string>())}", "crafts 1, enchants Tahabata's Sword|10|11");
        Check("synthetic item ids go out as names", items.KeyOf(items.IdOf("Some Unlisted Thing")), "Some Unlisted Thing");
        Check("net Kinah rounded to 100", $"{RunPayload.RoundNet(123_449)} {RunPayload.RoundNet(-1_250)} {RunPayload.RoundNet(49)}", "123400 -1300 0");
        var board = PriceBook.ParseBoard("""{"items":[{"item":"Spiritstone","lowest_ask":7499,"stale":false,"median_24h":7600},{"item":"Raw Leather","lowest_ask":15000,"stale":true,"median_24h":null,"median_7d":14900},{"item":"Fine Odyle","lowest_ask":null,"ref_price":18900,"ref_source":"a2"}]}""", items);
        Check("price board: fresh ask, else medians, else the reference", string.Join(" ", board.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")), "Fine Odyle=18900 Raw Leather=14900 Spiritstone=7499");
        var idle = new SessionEngine(items); idle.Apply(new CraftResult(t0, "Orichalcum Ingot", true) { Via = SessionEngine.CraftPanelVia });
        Check("a craft-only count is shared as Crafting", GameWatcher.DominantKind(idle), "Crafting");
        var town = new SessionEngine(items); town.Apply(new ItemAcquired(t0, ingot, 1, false));
        Check("a stray pickup in town is not worth sharing", GameWatcher.Worth(town).ToString(), "False");

        Console.WriteLine("\nQuest rewards, zones and Kinah by enemy (0.7.1):");
        Check("payment line, then its Kinah", One("A total payment of 34,916 Kina has been") + " | " + One("Acquired 34,916 Kina."), "(ignored) | Kinah +34,916 (bound)");
        Check("a later pickup of another amount is a drop", One("Acquired 512 Kina."), "Kinah +512");
        Check("a Kinah line naming a quest", One("Acquired 20,000 Kina (Quest reward)."), "Kinah +20,000 (bound)");
        var qe = new SessionEngine(items);
        foreach (var amt in new long[] { 430, 452, 466, 501, 519, 523 }) qe.Apply(new KinahChanged(t0, amt, false));
        qe.Apply(new KinahChanged(t0, 34_916, false));   // an unmarked quest reward
        qe.Apply(new KinahChanged(t0, 2_400, false));    // an elite: well above the median, still a mob
        Check("one line far above the mobs' Kinah is a reward", $"farmed {qe.Kinah:N0}, skipped {qe.KinahSkipped:N0}, kills {qe.Kills}", "farmed 5,291, skipped 34,916, kills 7");
        var qe2 = new SessionEngine(items);
        qe2.Apply(new KinahChanged(t0, 30_000, false)); qe2.Apply(new KinahChanged(t0, 3_000, false));
        Check("before five pickups, over 25,000 is a reward", $"farmed {qe2.Kinah:N0}, skipped {qe2.KinahSkipped:N0}", "farmed 3,000, skipped 30,000");

        var ze = new SessionEngine(items);
        long hide = items.IdOf("Thick hide"), stone = items.IdOf("Spiritstone");
        ze.SetZone("Western Cantas Valley");
        ze.Apply(new KinahChanged(t0, 450, false)); ze.Apply(new ItemAcquired(t0, hide, 2, false));
        ze.SetZone("Altamia Canyon");
        ze.Apply(new KinahChanged(t0, 470, false)); ze.Apply(new ItemAcquired(t0, stone, 1, false)); ze.Apply(new ItemAcquired(t0, stone, 1, true));
        var zp = RunPayload.Build(ze, new Settings(), "Open world", "Open world", "na_e", "", items);
        string ZoneItems(string z) => zp.zones.TryGetValue(z, out var zr) ? string.Join(",", zr.items.Select(kv => $"{(long.TryParse(kv.Key, out var iid) ? items.NameOf(iid) : kv.Key)}={kv.Value}")) + "/" + string.Join(",", zr.items_bound.Select(kv => $"{(long.TryParse(kv.Key, out var iid) ? items.NameOf(iid) : kv.Key)}={kv.Value}")) : "missing";
        Check("each zone sends its own items", $"{ZoneItems("Western Cantas Valley")} | {ZoneItems("Altamia Canyon")}", $"{items.NameOf(hide)}=2/ | {items.NameOf(stone)}=1/{items.NameOf(stone)}=1");
        // "Looks wrong?" on a row keeps that item out of everything sent to the site (Steven, 2026-10-21)
        ReportedDrops.Toggle(items.NameOf(stone));
        var rp2 = RunPayload.Build(ze, new Settings(), "Open world", "Open world", "na_e", "", items);
        string Has(Dictionary<string, int> d) => d.Keys.Any(k => long.TryParse(k, out var iid) && iid == stone) ? "sent" : "not sent";
        Check("a reported drop is not sent: run, zone, bound", $"{Has(rp2.items)} {Has(rp2.zones["Altamia Canyon"].items)} {Has(rp2.zones["Altamia Canyon"].items_bound)} · other drops {(rp2.zones["Western Cantas Valley"].items.Count > 0 ? "sent" : "missing")}", "not sent not sent not sent · other drops sent");
        ReportedDrops.Toggle(items.NameOf(stone));
        Check("undo: it is sent again", Has(RunPayload.Build(ze, new Settings(), "Open world", "Open world", "na_e", "", items).items), "sent");
        // the card a click on a drop opens reads two site files: the zones snapshot and the listed drops
        {
            var zj = "{\"publish_rule\":{\"min_runs\":5},\"windows\":{\"7d\":[{\"zone\":\"Altamia Canyon\",\"activity\":\"pets\",\"n_runs\":9,\"rates\":{}},{\"zone\":\"Altamia Canyon\",\"activity\":\"open-world\",\"n_runs\":7,\"rates\":{\"kina_hr\":1},\"drops\":{\"" + stone + "\":{\"per_kill\":0.04,\"per_hour\":12.5,\"n_runs\":6}}},{\"zone\":\"Kraka Footpath\",\"activity\":\"open-world\",\"n_runs\":2,\"rates\":null}]}}";
            var lj = "{\"items\":{\"" + stone + "\":{\"name\":\"Spiritstone\",\"url\":\"https://metabot.gg/en/aion-2/items/spiritstone\",\"sources\":[{\"monster\":\"Stonebeak\",\"chance\":0.02,\"zone\":\"Altamia Canyon\",\"map\":\"Altamia\",\"level\":12},{\"monster\":\"Far Away\",\"chance\":0.5,\"zone\":\"Elsewhere\"}]}}}";
            SiteData.Load(zj, lj);
            var sz = SiteData.Zone("Altamia Canyon"); var kz = SiteData.Zone("Kraka Footpath");
            Check("site card: the open-world bucket, its rate for the item", sz != null && sz.Drops.TryGetValue(stone.ToString(), out var sr) ? $"{sz.Activity} {sz.Runs} runs · {sr.PerKill} per kill · {sr.PerHour}/hr" : "missing", "open-world 7 runs · 0.04 per kill · 12.5/hr");
            Check("site card: a zone under the publish rule says so", kz == null ? "missing" : $"published {kz.Published} · {kz.Runs} of {SiteData.MinRuns}", "published False · 2 of 5");
            var sl = SiteData.ListedFor(stone, "Spiritstone");
            Check("site card: listed chances with their zone", sl == null ? "missing" : string.Join(", ", sl.Sources.Select(x => $"{x.Monster}@{x.Zone}={x.Chance}")), "Stonebeak@Altamia Canyon=0.02, Far Away@Elsewhere=0.5");
            SiteData.Load("{}", "{}");
        }
        // a drop that looks like a normal drop is that drop: accents and stray marks don't make a new item
        Check("accents and marks snap to the real item", $"{items.IdOf("Raw Léather") == items.IdOf("Raw Leather")} {items.IdOf("Raw Leather~") == items.IdOf("Raw Leather")} {items.Knows("Spiritstöne")}", "True True True");

        var me = new SessionEngine(items);
        me.SetZone("Western Cantas Valley");
        me.SetTarget("Test Lizard", t0);
        me.Apply(new KinahChanged(t0.AddSeconds(2), 500, false));
        me.Apply(new ItemAcquired(t0.AddSeconds(3), hide, 1, false));
        me.Apply(new PetCrystal(t0.AddSeconds(4), "Natura Soul Crystal", 1));
        me.Apply(new KinahChanged(t0.AddSeconds(12), 480, false));   // past the 8-second grace: nobody's
        me.SetTarget("Test Lizard", t0.AddSeconds(20));
        me.Apply(new KinahChanged(t0.AddSeconds(21), 520, false));
        me.SetZone("Altamia Canyon");
        me.Apply(new KinahChanged(t0.AddSeconds(22), 510, false));   // same name, new zone: its own row
        var mobs = me.MobSnapshot().OrderBy(m => m.Zone).Select(m => $"{m.Name}@{m.Zone}: {m.Kills} kills {m.Kinah} Kinah {m.Drops.Values.Sum()} drops {m.Crystals} crystals");
        Check("Kinah by enemy, 8-second grace, by zone", string.Join(" | ", mobs), "Test Lizard@Altamia Canyon: 1 kills 510 Kinah 0 drops 0 crystals | Test Lizard@Western Cantas Valley: 2 kills 1020 Kinah 1 drops 1 crystals");
        var mp = RunPayload.Build(me, new Settings(), "Open world", "Open world", "na_e", "", items);
        Check("mobs go out with their zone", string.Join(" | ", (mp.mobs ?? new()).OrderBy(m => m.zone).Select(m => $"{m.name}/{m.zone}/{m.kills}/{m.kinah}")), "Test Lizard/Altamia Canyon/1/510 | Test Lizard/Western Cantas Valley/2/1020");
        Check("a run with no target bar sends no mobs", RunPayload.Build(ze, new Settings(), "Open world", "Open world", "na_e", "", items).mobs == null ? "none" : "some", "none");
        Check("enemy list built in", TargetReader.Known.Length > 0 ? "yes" : "no (data/mobs.txt missing)", "yes");
        {
            // kills from the evidence that agrees on them: a kill's Kinah and its Soul Points line are one kill; a kill
            // whose Kinah line was lost still counts from its Soul Points line; two kills at once are two
            var ke = new SessionEngine(items); var k0 = DateTime.UtcNow;
            void Pick(double s2, long amt) => ke.Apply(new KinahChanged(k0.AddSeconds(s2), amt, false));
            void Soul(double s2, string kind) => ke.Apply(new CurrencyGained(k0.AddSeconds(s2), kind + " Soul Points", 1, kind));
            Pick(0, 400); Soul(0.6, "Drakan Probe");                       // one kill
            Pick(5, 300); Pick(5, 310); Soul(5.8, "Drakan Probe"); Soul(5.8, "Kerubian");   // two at once
            Soul(12, "Drakan Probe");                                      // its Kinah line was lost
            Pick(20, 250);                                                 // an enemy with no Soul Points
            // the loot list's "Soul: <enemy>" row: a kill of that enemy, joined to the same kill's Kinah and Soul Points line
            Check("soul rows in the loot list", $"{LootCrossCheck.SoulOf("Soul: Papis (Bound)")} | {LootCrossCheck.SoulOf("Soul: Drakan Probe")} | {LootCrossCheck.SoulOf("Cogni Soul Crystals") ?? "none"} | {LootCrossCheck.SoulOf("Raw Leather") ?? "none"} | {LootCrossCheck.SoulOf("Soul: Papis (Boundj'")} | [{LootCrossCheck.SoulOf("Soul")}]", "Papis | Drakan Probe | none | none | Papis | []");
            var se2 = new SessionEngine(items); var q0 = DateTime.UtcNow;
            se2.Apply(new KinahChanged(q0, 400, false)); se2.Apply(new EnemySoul(q0.AddSeconds(0.5), "Drakan Probe")); se2.Apply(new CurrencyGained(q0.AddSeconds(0.8), "Drakan Probe Soul Points", 1, "Drakan Probe"));
            se2.Apply(new EnemySoul(q0.AddSeconds(6), "Kerubian"));          // the chat lost this kill's lines; the list's soul row names it
            Check("a kill seen three ways is one; a soul row alone is a kill", $"{se2.Totals().Kills} kills · " + string.Join(" | ", se2.MobSnapshot().OrderBy(m => m.Name).Select(m => $"{m.Name}: {m.Kills} kills {m.Kinah}")), "2 kills · Drakan Probe: 1 kills 400 | Kerubian: 1 kills 0");
            Check("kills from Kinah and Soul Points together", $"{ke.Totals().Kills} kills ({ke.KillsSeen} seen, {ke.KinahDrops} Kinah, {ke.CurrencyLines} Soul Points)", "5 kills (5 seen, 4 Kinah, 4 Soul Points)");
        }
        {
            // each kill prints "Obtained 1 <kind> Soul Points.": that names the enemy, whatever the target bar read
            // (2026-10-22 11:01: three kinds killed, the bar misread as "Drana Processing Mainte", "Dtana Proc", "Medil")
            var sp = new ChatParser(items); var se = new SessionEngine(items); var s0 = DateTime.UtcNow;
            se.SetZone("Western Cantas Valley");
            void L(int sec, string line) { foreach (var ev in sp.Parse(line, s0.AddSeconds(sec))) se.Apply(ev); }
            se.SetTarget("Medil", s0);                                                   // a misread that is no enemy: nothing should go to it
            L(1, "Acquired 400 Kina."); L(1, "Obtained 1 Dracuni Herbalist Soul Points.");
            L(8, "Acquired 486 Kina."); L(9, "Obtained 1 Drakan Probe Soul Points.");
            se.SetTarget("Eternal Kerubian", s0.AddSeconds(14));
            L(15, "Acquired 352 Kina."); L(16, "Obtained 1 Kerubian Soul Points.");
            L(30, "Acquired 300 Kina."); L(30, "Obtained 1 Dracunt Herbalist Soul Points.");   // the same kind, misread
            var rows = se.MobSnapshot().OrderBy(m => m.Name).Select(m => $"{m.Name}: {m.Kills} kills {m.Kinah}");
            Check("Soul Points name the enemy killed", string.Join(" | ", rows), "Dracuni Herbalist: 2 kills 700 | Drakan Probe: 1 kills 486 | Eternal Kerubian: 1 kills 352");
            // the soul names a kind, not always the enemy (2026-10-22 15:00: "Fossa Soul Points" fighting Astin Mercenaries)
            // Giant Sparkie and Sparkie (Steven, 2026-10-24 10:37 Aullaeu Forest): the closest name wins, never the first in the
            // list, and a soul both could have goes to the bar's enemy, else is named as read, never folded into the one killed first
            Check("target bar: the closest name, Giant kept apart",
                $"{TargetReader.Match("Aullaeu Forest Giant Sparkle")} | {TargetReader.Match("Aullaeu Forest Sparkle")} | {TargetReader.Match("Aullaeu Forest Giant Sparkie")}",
                "Aullaeu Forest Giant Sparkie | Aullaeu Forest Sparkie | Aullaeu Forest Giant Sparkie");
            Check("a Sparkie soul: the bar's enemy, else as read, never the Sparkie killed first",
                $"{TargetReader.EnemyForSoul("Sparkie", new[] { "Aullaeu Forest Giant Sparkie" }, new[] { "Aullaeu Forest Sparkie" })} | {TargetReader.EnemyForSoul("Sparkie", Array.Empty<string>(), new[] { "Aullaeu Forest Sparkie" })}",
                "Aullaeu Forest Giant Sparkie | Sparkie");
            Check("a soul kind and who has it", $"{TargetReader.EnemyForSoul("Fossa", new[] { "Astin Mercenaries Fossa" })} | {TargetReader.EnemyForSoul("Fossa", Array.Empty<string>())} | {TargetReader.EnemyForSoul("Fossa", Array.Empty<string>(), new[] { "Patrolling Fossa" })}", "Astin Mercenaries Fossa | Fossa | Patrolling Fossa");
            {
                // the nameplates: the enemy whose red bar goes as its loot lands is the one that died, whatever soul it gives
                // (2026-10-22 16:39, Southern Tolbas Forest: Astin enemies counted as Tolbas Slink from their "Slink" souls)
                var ne2 = new SessionEngine(items); var n0 = DateTime.UtcNow; ne2.SetZone("Southern Tolbas Forest");
                ne2.SetEngaged(new[] { "Astin Mercenaries Watcher", "Astin Mercenaries Fighter" }, n0);
                ne2.SetEngaged(new[] { "Astin Mercenaries Fighter" }, n0.AddSeconds(1));        // the Watcher's bar went
                ne2.Apply(new KinahChanged(n0.AddSeconds(1.5), 300, false));
                ne2.Apply(new CurrencyGained(n0.AddSeconds(2), "Slink Soul Points", 1, "Slink"));
                ne2.SetEngaged(Array.Empty<string>(), n0.AddSeconds(6));                       // the Fighter's too
                ne2.Apply(new KinahChanged(n0.AddSeconds(6.4), 410, false));
                Check("the enemy whose bar went is the kill", string.Join(" | ", ne2.MobSnapshot().OrderBy(m => m.Name).Select(m => $"{m.Name}: {m.Kills} kills {m.Kinah}")), "Astin Mercenaries Fighter: 1 kills 410 | Astin Mercenaries Watcher: 1 kills 300");
            }
            Check("a target bar cut short is its one enemy", TargetReader.Match("Drana Processing Mainte") ?? "none", "Drana Processing Maintenance Machine");
        }
        string Bar(params string[] ls) => TargetReader.FindName(ls.Select((l, i) => (i, l)), out var un) ?? (un.Length > 0 ? "none, unlisted: " + un : "none");
        Check("target bar: level first, distance after", Bar("45 Highland Karnif 1m"), "Highland Karnif");
        Check("target bar: the enemy's own target on the line", Bar("45 Highland Karnif 1m 45 Swoly"), "Highland Karnif");
        Check("target bar: a misread letter", Bar("45 Highland Kamif"), "Highland Karnif");
        Check("target bar: a gathering node is no enemy", Bar("Orichalcum", "Ore"), "none, unlisted: Orichalcum");
        Check("target bar: the tag under the bar alone", Bar("Fera"), "none, unlisted: Fera");
        Check("target bar: rn read for m", Bar("Hard Kalgolern"), "Hard Kalgolem");
        Check("target bar: rn for m, level and distance", Bar("45 Hard Kalgolern 2m"), "Hard Kalgolem");
        Check("target bar: a bare Kalgolem fits 26 names, so none", Bar("Kalgolern"), "none, unlisted: Kalgolern");
        Check("target bar: a name with a real rn still matches", Bar("45 Abyss Karnif"), "Abyss Karnif");
        Check("target bar: a game notice in the band is no name", Bar("Title acquired"), "none");
        Check("target bar: a notice above the enemy doesn't hide it", Bar("Quest completed", "45 Highland Karnif 1m"), "Highland Karnif");
        Check("target bar: an enemy named Failed is still an enemy", Bar("45 Failed Drana Mutant 3m"), "Failed Drana Mutant");
        {
            // a loot line read while it faded in is looked at again at its place in the next read
            var rr = new Reread(); var r0 = DateTime.UtcNow;
            rr.Remember("ria acquired", 0, r0);
            Check("fading line: read clean at the same place next time", string.Join("|", rr.Take(new[] { "Odyle acquired.", "Aria acquired." }, 0, r0.AddSeconds(1))), "Aria acquired.");
            rr.Remember("»eqwacquired.", 0, r0);
            Check("fast second gather: garbled, then clean, one line further up", string.Join("|", rr.Take(new[] { "Aria acquired.", "Aria acquired.", "Orichalcum Ore acquired." }, 1, r0.AddSeconds(1))), "Aria acquired.");
            rr.Remember("ria acquired", 0, r0);
            Check("a different line in that place is not taken", string.Join("|", rr.Take(new[] { "Acquired 436 Kina." }, 0, r0.AddSeconds(1))), "");
            rr.Remember("ria acquired", 0, r0);
            Check("still garbled: one more look", string.Join("|", rr.Take(new[] { "ria acquired" }, 0, r0.AddSeconds(1))) + "/" + string.Join("|", rr.Take(new[] { "Aria acquired." }, 0, r0.AddSeconds(2))), "/Aria acquired.");
            var rec = new Dictionary<string, DateTime>(); var b0 = DateTime.UtcNow;
            Reread.Remember(rec, new[] { "Orichalcum Ore acquired.", "Acquired 436 Kina.", "[Bob] hi" }, b0.AddMinutes(-1));
            Check("burst: a read sharing nothing with the last counts its unseen loot", string.Join("|", Reread.Burst(new[] { "Acquired 436 Kina.", "[Bob] hi" },
                new[] { "Lesser Refining Stone acquired.", "Acquired Fine Odyle x2.", "Spiritstone acquired.", "[Amy] gg" }, rec, b0)), "Lesser Refining Stone acquired.|Acquired Fine Odyle x2.|Spiritstone acquired.");
            Check("burst: a read that overlaps the last is no burst", string.Join("|", Reread.Burst(new[] { "Acquired 436 Kina.", "[Bob] hi" },
                new[] { "Acquired 436 Kina.", "Spiritstone acquired.", "Odyle acquired." }, rec, b0)), "");
            Check("burst: loot seen in the last ten minutes is history, not new", string.Join("|", Reread.Burst(new[] { "Acquired 436 Kina.", "[Bob] hi" },
                new[] { "Orichalcum Ore acquired.", "Orichalcum Ore acquirad.", "Spiritstone acquired." }, rec, b0)), "Spiritstone acquired.");
            Check("instances: an expedition area has a kind", ZoneLocator.KindOf("Auldor's Sanctum") ?? "none", "Expedition");
            Check("instances: an event area too", ZoneLocator.KindOf("Defend Shugo Merchants") ?? "none", "Event");
            {
                // inside an expedition, loot is the run's alone: the Urugugu Canyon reward cube's items were counted as drops
                // from kills (2026-10-22 15:22). Never on the Farming page, never the site's farming numbers.
                var ts = new TrackerSession(null, new Settings(), items, "Test"); var u0 = DateTime.UtcNow;
                ts.Engine.SetZone("Urugugu Canyon"); ts.ZoneView.SetZone("Urugugu Canyon"); ts.Instances.Zone("Urugugu Canyon", u0);
                ts.ProcessChat(new List<string> { "[Theo] gg" }, u0);
                ts.ProcessChat(new List<string> { "[Theo] gg", "Refining Stone acquired.", "Acquired 600 Kina." }, u0.AddSeconds(1));
                ts.ProcessChat(new List<string> { "[Theo] gg", "Refining Stone acquired.", "Acquired 600 Kina." }, u0.AddSeconds(2.2));   // the vote's next read
                var run = ts.Instances.Snapshot().LastOrDefault(r => r.Zone == "Urugugu Canyon" && r.Start >= u0.AddSeconds(-1));
                // since 2026-10-25 the chat's Kina is set aside with its items: the run's Kinah is its table's coin (no enemy in an
                // Urugugu run dropped Kina on 2026-10-23 or 24; every chat Kina there was an achievement's or a claim). Was "600 Kinah"
                Check("inside an expedition, loot is the run's alone", $"farming: {ts.Engine.Items.Count} items {ts.Engine.Kinah} Kinah · run: {(run?.Items.Values.Sum() ?? 0) + (run?.ChatItems.Values.Sum() ?? 0)} items {run?.Kinah ?? 0} Kinah, {run?.ChatKinahSetAside ?? 0} set aside", "farming: 0 items 0 Kinah · run: 1 items 0 Kinah, 600 set aside");
            }
            {
                // the reward table at the end of an expedition: a slot the chat already counted is skipped, a sure one is added
                // to the run, an unsure one (an event item the list lacks, measured 82 and up) is never guessed
                var rs = items.AllItems().First(i => i.Name == "Refining Stone");
                var key = IconIndex.KeyOf(rs.Icon);
                var gt = new TrackerSession(null, new Settings(), items, "Test"); var gt0 = DateTime.UtcNow;
                gt.Engine.SetZone("Urugugu Canyon"); gt.ZoneView.SetZone("Urugugu Canyon"); gt.Instances.Zone("Urugugu Canyon", gt0);
                gt.ProcessChat(new List<string> { "[x] a" }, gt0);
                gt.ProcessChat(new List<string> { "[x] a", "Acquired Refining Stone x5." }, gt0.AddSeconds(1));
                var box = new System.Drawing.Rectangle(0, 0, 10, 10);
                gt.ApplyGrid(new List<RewardGrid.Slot> {
                    new(box, rs.Grade, "5", 5, new() { (key, 39.6), ("Other", 98.7) }),
                    new(box, rs.Grade, "3", 3, new() { (key, 41.0), ("Other", 99.0) }),
                    new(box, "Common", "6", 6, new() { ("Icon_GM_0030_T04_Shoulder", 82.2), ("Other", 85.1) }) }, gt0.AddSeconds(3));
                var grun2 = gt.Instances.Snapshot().LastOrDefault();
                // the chat called the stones bound ("Acquired Refining Stone (Bound) x4.", Ferocious Horn Den Exploration, 2026-11-04):
                // the slot the picture can't tell apart is bound too, shown and never valued
                var gb = new TrackerSession(null, new Settings(), items, "Test"); var gb0 = DateTime.UtcNow;
                gb.Engine.SetZone("Ferocious Horn Den"); gb.ZoneView.SetZone("Ferocious Horn Den"); gb.Instances.Zone("Ferocious Horn Den", gb0);
                gb.ProcessChat(new List<string> { "[x] a" }, gb0);
                gb.ProcessChat(new List<string> { "[x] a", "Acquired Refining Stone (Bound) x4." }, gb0.AddSeconds(1));
                gb.ProcessChat(new List<string> { "[x] a", "Acquired Refining Stone (Bound) x4." }, gb0.AddSeconds(2));   // the chat settles on the second read
                gb.ApplyGrid(new List<RewardGrid.Slot> { new(box, rs.Grade, "4", 4, new() { (key, 39.6), ("Other", 98.7) }), new(box, rs.Grade, "3", 3, new() { (key, 41.0), ("Other", 99.0) }) }, gb0.AddSeconds(3));
                var gbRun = gb.Instances.Snapshot().LastOrDefault();
                Check("a table slot the chat called bound is bound: shown, never valued", $"bound {gbRun?.BoundItems.Values.Sum() ?? -1} · tradeable {gbRun?.Items.Values.Sum() ?? -1}", "bound 7 · tradeable 0");
                // the gold coin counts as Kinah only when the Kinah counter rose by exactly its amount (Urugugu: 17,889 to 617,889)
                var coin = IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina (Bound)").Icon);
                Slot600(out var withCounter, true); Slot600(out var without, false);
                void Slot600(out string got, bool counter)
                {
                    var cs = new TrackerSession(null, new Settings(), items, "Test"); var c0 = DateTime.UtcNow;
                    cs.Engine.SetZone("Urugugu Canyon"); cs.Instances.Zone("Urugugu Canyon", c0);
                    if (counter) { cs.SeedBalance(c0, 17_889); cs.SeedBalance(c0.AddSeconds(2), 617_889); }
                    cs.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "600.0K", 600_000, new() { (coin, 84.4), ("Other", 103.7) }) }, c0.AddSeconds(3));
                    got = $"{cs.Instances.Snapshot().LastOrDefault(r => r.Start >= c0.AddSeconds(-1))?.Kinah ?? 0:N0}";
                }
                Check("a coin slot is Kinah when the counter agrees", $"{withCounter} · {without}", "600,000 · 0");
                // the plain coin at 51 with the bound coin next at 55 (2026-11-04, Ferocious Horn Den Exploration, whose Kina is bound
                // since the Nov 4 patch and never moves the counter): the coin beside a coin is a clear coin, counted from its picture
                var boundCoin = IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina (Bound)").Icon);
                var plainCoin = IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina").Icon);
                var cb = new TrackerSession(null, new Settings(), items, "Test"); var cb0 = DateTime.UtcNow;
                cb.Engine.SetZone("Ferocious Horn Den"); cb.Instances.Zone("Ferocious Horn Den", cb0);
                cb.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "800.0K", 800_000, new() { (plainCoin, 51.0), (boundCoin, 55.0), ("Other", 103.7) }) }, cb0.AddSeconds(3));
                Check("a coin beside the bound coin is a clear coin without the counter (an Exploration's bound Kina)", $"{cb.Instances.Snapshot().LastOrDefault(r => r.Start >= cb0.AddSeconds(-1))?.Kinah ?? 0:N0}", "800,000");
                var cn = new TrackerSession(null, new Settings(), items, "Test"); var cn0 = DateTime.UtcNow;
                cn.Engine.SetZone("Ferocious Horn Den"); cn.Instances.Zone("Ferocious Horn Den", cn0);
                cn.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "800.0K", 800_000, new() { (plainCoin, 51.0), ("Other", 56.0) }) }, cn0.AddSeconds(3));
                Check("...a lookalike that isn't a coin next to it still needs the counter", $"{cn.Instances.Snapshot().LastOrDefault(r => r.Start >= cn0.AddSeconds(-1))?.Kinah ?? 0:N0}", "0");
                // a clear match to the coin as the game draws it (Icon_gold, 4.4 against 84.4) needs no counter
                var cs2 = new TrackerSession(null, new Settings(), items, "Test"); var cz = DateTime.UtcNow;
                cs2.Engine.SetZone("Urugugu Canyon"); cs2.Instances.Zone("Urugugu Canyon", cz);
                cs2.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "600.0K", 600_000, new() { (IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina").Icon), 4.4), (coin, 84.4) }) }, cz.AddSeconds(1));
                Check("a clear coin match is Kinah without the counter", $"{cs2.Instances.Snapshot().LastOrDefault(r => r.Start >= cz.AddSeconds(-1))?.Kinah ?? 0:N0}", "600,000");
                // the counter as the coin's second witness (2026-10-23 21:11 Vakron: the coin at 115, read as 605.0K): a K count the
                // counter's rise agrees with within 1% is Kinah, the counter's amount; the counter alone never makes Kinah
                string CoinBy(string text, long count, double dist, bool counter)
                {
                    var vs = new TrackerSession(null, new Settings(), items, "Test"); var v0 = DateTime.UtcNow;
                    vs.Engine.SetZone("Vakron Sky Island"); vs.Instances.Zone("Vakron Sky Island", v0);
                    if (counter) { vs.SeedBalance(v0, 17_889); vs.SeedBalance(v0.AddSeconds(2), 617_889); }
                    vs.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", text, count, new() { (IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina").Icon), dist), ("Other", 120) }) }, v0.AddSeconds(3));
                    var vr = vs.Instances.CurrentRun;
                    return $"{vr?.Kinah ?? 0:N0} {(vr?.KinahUnknown == true ? "not read" : "read")}";
                }
                Check("a 605.0K slot the counter saw rise 600,000 is 600,000 Kinah, its picture at 115",
                    $"{CoinBy("605.0K", 605_000, 115, true)} · {CoinBy("605.0K", 605_000, 115, false)} · {CoinBy("4.0K", 4_000, 115, true)}",
                    "600,000 read · 0 not read · 0 not read");
                // a lone slot with nothing sure on it (a Daeva Pass screen, 21:12:30) is no reward table: the run stays as it was
                var ds = new TrackerSession(null, new Settings(), items, "Test"); var d0 = DateTime.UtcNow;
                ds.Engine.SetZone("Vakron Sky Island"); ds.Instances.Zone("Vakron Sky Island", d0);
                ds.ApplyGrid(new List<RewardGrid.Slot> { new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "", 1, new() { ("Icon_GM_0044_T06_Gloves", 114) }) }, d0.AddSeconds(3));
                Check("a lone unsure slot doesn't pay or split the run", $"{ds.Instances.CurrentRun?.FromPicture} {ds.Instances.CurrentRun?.PaidAt == null}", "False True");
                // the averages leave out a run whose Kinah wasn't read, never count it as 0
                var unknownRun = new InstanceRun { Zone = "Vakron Sky Island", Kind = "Expedition", Start = DateTime.UtcNow, LastLoot = DateTime.UtcNow.AddMinutes(9), KinahNotRead = true };
                Check("a run whose Kinah wasn't read isn't uploaded", $"{InstanceRunPayload.From(new[] { unknownRun }, id => id.ToString())?.Count ?? 0}", "0");
                Check("the reward table into the run", string.Join(", ", (grun2?.Items ?? new()).Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}")), "Refining Stone x8");
                // counted from the picture alone (Steven, 2026-10-23 Urugugu): what the chat put in the run gives way to the slots
                var pt = new TrackerSession(null, new Settings(), items, "Test"); var pt0 = DateTime.UtcNow;
                pt.Engine.SetZone("Urugugu Canyon"); pt.ZoneView.SetZone("Urugugu Canyon"); pt.Instances.Zone("Urugugu Canyon", pt0);
                pt.ProcessChat(new List<string> { "[x] a" }, pt0);
                for (int i = 1; i <= 3; i++) pt.ProcessChat(new List<string> { "[x] a", "Spiritstone acquired.", "Spiritstone acquired." }, pt0.AddSeconds(i * 0.6));
                pt.ApplyGrid(new List<RewardGrid.Slot> {
                    new(box, rs.Grade, "4", 4, new() { (key, 30.0), ("Other", 98.7) }),
                    new(box, "Rare", "", 0, new() { ("Icon_GM_0044_T06_Cape", 112), ("Other", 113) }) }, pt0.AddSeconds(3));
                for (int i = 1; i <= 3; i++) pt.ProcessChat(new List<string> { "[x] a", "Spiritstone acquired.", "Spiritstone acquired.", "Riverside Helm acquired." }, pt0.AddSeconds(4 + i * 0.6));
                pt.FlushVotes(pt0.AddSeconds(8));
                var prun = pt.Instances.Snapshot().LastOrDefault();
                Check("the reward table is the run's count: the chat's items give way, a later chat line adds nothing",
                    $"{string.Join(", ", (prun?.Items ?? new()).Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}"))} · picture {prun?.FromPicture} · unread {prun?.SlotsUnread}",
                    "Refining Stone x4 · picture True · unread 1");
                // no reward table read: its items are marked not read, never filled in from the chat, and its Kinah too since
                // 2026-10-25 (the 15:12 Oct 24 run parked as not read showed 6,000 Kina, "I Have Exceptional Skill II achieved."'s
                // reward): the chat's Kina is set aside. Was "0 True 600 1", the chat's Kina kept as the run's
                var nt = new TrackerSession(null, new Settings(), items, "Test"); var nt0 = DateTime.UtcNow;
                nt.Engine.SetZone("Urugugu Canyon"); nt.Instances.Zone("Urugugu Canyon", nt0);
                nt.ProcessChat(new List<string> { "[x] a" }, nt0);
                for (int i = 1; i <= 3; i++) nt.ProcessChat(new List<string> { "[x] a", "Divine Canyon Greaves acquired.", "Acquired 600 Kina." }, nt0.AddSeconds(i * 0.6));
                nt.FlushVotes(nt0.AddSeconds(4));
                nt.Instances.Close();
                var nrun = nt.Instances.Snapshot().LastOrDefault();
                Check("no reward picture read: items not read, the chat's items and Kina set aside",
                    $"{nrun?.Items.Count} {nrun?.RewardsNotRead} {nrun?.Kinah} {nrun?.ChatItemsSetAside} {nrun?.ChatKinahSetAside}", "0 True 0 1 600");
                // a Transcendence: its stage set in town ("Set to Stage 1."), then the dungeon: its own kind
                var tt = new TrackerSession(null, new Settings(), items, "Test"); var tt0 = DateTime.UtcNow;
                tt.ProcessChat(new List<string> { "[x] a" }, tt0);
                tt.ProcessChat(new List<string> { "[x] a", "Joined Shattered Arkanis Dungeon room.", "Set to Stage 1." }, tt0.AddSeconds(1));
                tt.Engine.SetZone("Shattered Floating Temple"); tt.Instances.Zone("Shattered Floating Temple", tt0.AddSeconds(30));
                Check("a stage set in town makes the next Shattered Arkanis run a Transcendence", $"{tt.Instances.Open}", "Shattered Arkanis");
                Check("...of its own kind", $"{tt.Instances.CurrentKind}", "Transcendence");
                // Steven, 2026-11-17: the stage was set at 15:42 and the Transcendence entered at 16:31, so the chat said nothing near
                // it and the run was filed as an expedition. The game's own mark (the Parser's "G") makes it one, for that place only
                {
                    var markS = new TrackerSession(null, new Settings(), items, "Test"); var mark0 = DateTime.UtcNow;
                    markS.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markS.Instances.MarkTranscendence(mark0.AddSeconds(5), "Shattered Arkanis");   // entered, no run open yet: the next one of this place
                    markS.Engine.SetZone("Shattered Floating Temple"); markS.Instances.Zone("Shattered Floating Temple", mark0.AddSeconds(20));
                    Check("the game's own mark makes the run a Transcendence, no stage line near it", $"{markS.Instances.Open} {markS.Instances.CurrentKind}", "Shattered Arkanis Transcendence");
                    var markX = new TrackerSession(null, new Settings(), items, "Test");
                    markX.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markX.Instances.MarkTranscendence(mark0.AddSeconds(5), "Deus Research Base");   // another place's mark
                    markX.Engine.SetZone("Shattered Floating Temple"); markX.Instances.Zone("Shattered Floating Temple", mark0.AddSeconds(20));
                    markX.Instances.MarkTranscendence(mark0.AddSeconds(25), "Deus Research Base");
                    Check("...never another place's run", $"{markX.Instances.Open} {markX.Instances.CurrentKind}", "Shattered Arkanis Expedition");
                    // a stage's clear in the chat ("Shattered Arkanis Stage 4 I achieved.", read "Stage 4 1"): the open run is one
                    var markC = new TrackerSession(null, new Settings(), items, "Test");
                    markC.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markC.Engine.SetZone("Shattered Floating Temple"); markC.Instances.Zone("Shattered Floating Temple", mark0.AddSeconds(20));
                    markC.ProcessChat(new List<string> { "[x] a", "Shattered Arkanis Stage 4 1 achieved." }, mark0.AddSeconds(600));
                    Check("...a stage's clear in the chat makes the open run one too", $"{markC.Instances.Open} {markC.Instances.CurrentKind}", "Shattered Arkanis Transcendence");
                    // Season 2 (2026-12-16): Submerged Life Temple is a Transcendence only (Stages 1-3): one with no stage line or mark
                    var markN = new TrackerSession(null, new Settings(), items, "Test");
                    markN.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markN.Engine.SetZone("Submerged Life Temple"); markN.Instances.Zone("Submerged Life Temple", mark0.AddSeconds(20));
                    Check("Submerged Life Temple is a Transcendence with no stage line", $"{markN.Instances.Open} {markN.Instances.CurrentKind}", "Submerged Life Temple Transcendence");
                    // ...and Cradle of Nihility, the new expedition, an expedition
                    var markE = new TrackerSession(null, new Settings(), items, "Test");
                    markE.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markE.Engine.SetZone("Cradle of Nihility"); markE.Instances.Zone("Cradle of Nihility", mark0.AddSeconds(20));
                    Check("Cradle of Nihility is an expedition", $"{markE.Instances.Open} {markE.Instances.CurrentKind}", "Cradle of Nihility Expedition");
                    // Dying Dramata's Nest (the 2026-12-23 patch, Normal and Hard): an expedition, entered at its first room
                    // (Dratona Hatchery, MetaBot's room list), its bosses in route order and Decaying Durvati the last
                    var markDn = new TrackerSession(null, new Settings(), items, "Test");
                    markDn.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markDn.Engine.SetZone("Dratona Hatchery"); markDn.Instances.Zone("Dratona Hatchery", mark0.AddSeconds(20));
                    var dnBook = KinahLedger.Parser.BossBook.Shared;
                    Check("Dying Dramata's Nest is an expedition", $"{markDn.Instances.Open} {markDn.Instances.CurrentKind}", "Dying Dramata's Nest Expedition");
                    Check("...its bosses in route order, Decaying Durvati the last",
                        $"{string.Join(", ", dnBook.BossesOf("Dying Dramata's Nest").Select(b => b.Name + (b.Final ? " (final)" : "")))} {dnBook.KindOf("Dying Dramata's Nest")}",
                        "Broodkeeper Nayatman, Manager Nasium, Decaying Durvati (final) Expedition");
                    // Deus Research Base at Season 2's Stage 2 (it has Stages 1-2 now): set in town, the next run a Transcendence
                    var markD = new TrackerSession(null, new Settings(), items, "Test");
                    markD.ProcessChat(new List<string> { "[x] a" }, mark0);
                    markD.ProcessChat(new List<string> { "[x] a", "Joined Deus Research Base Dungeon room.", "Set to Stage 2." }, mark0.AddSeconds(1));
                    markD.Engine.SetZone("Aerial Research Center Ruins"); markD.Instances.Zone("Aerial Research Center Ruins", mark0.AddSeconds(30));
                    Check("Deus Research Base at Stage 2 is a Transcendence", $"{markD.Instances.Open} {markD.Instances.CurrentKind}", "Deus Research Base Transcendence");
                }
                // a table still fading in: two early reads (the wrong icons at 80 to 112, no counts) then two clean ones. Not settled
                // until the clean pair; only sure reads vote, so the two early ones can't outvote the clean ones
                var fade = new List<RewardGrid.Slot> { new(box, "Common", "", 0, new() { ("Icon_GM_0072_T05_Helmet", 88) }), new(box, "Rare", "", 0, new() { ("Icon_GM_0044_T06_Cape", 112) }) };
                var clean = new List<RewardGrid.Slot> { new(box, "Legend", "1", 1, new() { ("Greaves", 31) }), new(box, "Unique", "14", 14, new() { ("Silentium", 27) }) };
                var fadeReads = new List<List<RewardGrid.Slot>> { fade, fade };
                bool early = RewardGrid.Settled(fadeReads, TrackerSession.GridSureDistance);
                fadeReads.Add(clean); bool one = RewardGrid.Settled(fadeReads, TrackerSession.GridSureDistance);
                fadeReads.Add(clean); bool two = RewardGrid.Settled(fadeReads, TrackerSession.GridSureDistance);
                var sv = RewardGrid.Vote(fadeReads, TrackerSession.GridSureDistance);
                Check("a table fading in: settled only once two clean reads agree", $"{early} {one} {two}", "False False True");
                Check("...and the early reads don't outvote the clean ones", string.Join(" | ", sv.Select(s => $"{s.Icons[0].Key} {s.Grade} x{s.Count}")), "Greaves Legend x1 | Silentium Unique x14");
                // a table that closes fast (2026-10-23 21:11 Vakron: 14, then six reads of 3 off the world, then 0): the clean read stands
                var closing = new List<List<RewardGrid.Slot>> { clean };
                for (int i = 0; i < 6; i++) closing.Add(new List<RewardGrid.Slot> { new(box, "Common", "", 1, new() { ("Icon_GM_0044_T06_Gloves", 114) }) });
                closing.Add(new List<RewardGrid.Slot>()); closing.Add(new List<RewardGrid.Slot>());
                Check("a table that closes fast: its one clean read stands against the later ones off the world",
                    string.Join(" | ", RewardGrid.Vote(closing, TrackerSession.GridSureDistance).Select(s => $"{s.Icons[0].Key} x{s.Count}")), "Greaves x1 | Silentium x14");
                Check("Transcendence from its own lines only, never an item's name",
                    $"{TrackerSession.IsTranscendenceLine("Set to Stage 1.")} {TrackerSession.IsTranscendenceLine("Shattered Arkanis [Stage 1] | Transcendence")} {TrackerSession.IsTranscendenceLine("Transcendence Stone acquired.")} {TrackerSession.IsTranscendenceLine("[Kael] transcendence stage 2 lfg")}",
                    "True True False False");
                // every reward of an event run counts and uploads, sellable or not (Steven, 2026-10-23); the same lines while farming don't
                var rewardLines = new List<string> { "Acquired Soul Codex (Bound) x3.", "Acquired 1,000 Abyss Point(s).", "Acquired Candy Key Fragment (Event) x6." };
                var et = new TrackerSession(null, new Settings(), items, "Test"); var et0 = DateTime.UtcNow;
                et.Engine.SetZone("Shugo Festival"); et.ZoneView.SetZone("Shugo Festival"); et.Instances.Zone("Shugo Festival", et0);
                et.ProcessChat(new List<string> { "[x] a" }, et0);
                for (int i = 1; i <= 3; i++) et.ProcessChat(new List<string> { "[x] a" }.Concat(rewardLines).ToList(), et0.AddSeconds(i * 0.6));
                et.FlushVotes(et0.AddSeconds(4)); et.Instances.Close();
                var erun = et.Instances.Snapshot().LastOrDefault();
                string RunList(InstanceRun? r) => r == null ? "none" : string.Join(", ", r.Items.Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}").Concat(r.BoundItems.Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value} bound")).OrderBy(x => x));
                // events are counted from their reward screen's picture (Steven, 2026-10-23); until its cards can be read the run's
                // rewards are not read: the chat's lines (a bound item, a currency, an item the list lacks) are only set aside, by name
                string Aside(InstanceRun? r) => r == null ? "none" : string.Join(", ", r.ChatItems.Select(kv => $"{items.NameOf(kv.Key)} x{kv.Value}").OrderBy(x => x));
                Check("an event run: the chat's rewards set aside by name, the run not read", $"{RunList(erun)} | {Aside(erun)} | not read {erun?.RewardsNotRead}",
                    " | Abyss Points x1000, Candy Key Fragment (Event) x6, Soul Codex (Bound) x3 | not read True");
                var epay = InstanceRunPayload.From(new[] { erun! }, id => items.KeyOf(id));
                Check("...and nothing from the chat uploads", $"{epay?[0].items.Count ?? 0}", "0");
                Check("an event's reward screen by its words", $"{TrackerSession.IsEventRewardTitle("Rewards have been sent to your cube.")} {TrackerSession.IsEventRewardTitle("Can select 0 time(s)")} {TrackerSession.IsEventRewardTitle("Reward collected.")}", "True True False");
                Check("kept pictures by kind", string.Join(" ", new[] { "x-reward-table.jpg", "x-event-rewards.jpg", "x-Quna-Shop.jpg", "x-in-run.jpg", "x-Daeva-Pass.jpg" }.Select(n => TrackerSession.KindOfShot(n).ToString())), "RunEnd RunEnd Shop Frequent Screen");
                // the event reward cards (Ocr/EventCards.cs), on a drawn 5120x2160 screen with Hidden Lugi's geometry: five frames,
                // received ones blue with the card icon's cyan "1", the others gold; slots three to a row in each card's window
                // the figure under a received card's card icon (how many times it was picked): its "1" and "2" copied pixel by
                // pixel from Hidden Lugi 2026-10-27 15:06:52 at 5120x2160 ('#' the bright cyan, '+' its edge), its 3 and 4
                // drawn in Arial Bold at the same height (no picture shows one yet); -1 a blot no figure reads from
                const string GameOne = "..........#####|........+######|.......########|.....+#########|....+##########|...+###########|..#############|+##############|########+######|.######..######|.+###+...######|..+#.....######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######|.........######";
                const string GameTwo = "......+##########+......|....+##############.....|...+################+...|..+##################+..|..####################..|.+######+......+######+.|.#######........#######.|+######..........######+|#######..........######+|######+..........#######|..+++#...........+######|.................+######|.................######+|.................######+|................#######.|...............+#######.|...............#######+.|..............########..|.............########...|............+#######+...|...........+#######+....|..........+#######+.....|.........+########......|........+########.......|.......+########........|.......########.........|......########..........|.....########+..........|....########+...........|...########+............|..########+.............|.#########..............|+#######################|########################|########################|########################|########################";
                void DrawPick(System.Drawing.Graphics g, int l, int n)
                {
                    if (n == -1) { using var blot = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 230, 240)); g.FillRectangle(blot, l + 415, 616 + 111, 22, 35); return; }
                    if (n is 1 or 2)
                    {
                        var rows = (n == 1 ? GameOne : GameTwo).Split('|'); int x0 = l + (n == 1 ? 416 : 415);
                        using var ink = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 230, 240));
                        using var edge = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(25, 140, 160));
                        for (int y = 0; y < rows.Length; y++)
                            for (int x = 0; x < rows[y].Length; x++)
                                if (rows[y][x] != '.') g.FillRectangle(rows[y][x] == '#' ? ink : edge, x0 + x, 725 + y, 1, 1);
                        return;
                    }
                    var hint = g.TextRenderingHint;
                    g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                    using var font = new System.Drawing.Font("Arial", 52, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Pixel);
                    using var cyan = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(40, 230, 240));
                    g.DrawString(n.ToString(), font, cyan, l + 405, 715);
                    g.TextRenderingHint = hint;
                }
                System.Drawing.Bitmap DrawCards(bool[] received, int[] slots, int cards = 5, bool[]? noOne = null, int[]? picks = null)
                {
                    var b = new System.Drawing.Bitmap(5120, 2160, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using var g = System.Drawing.Graphics.FromImage(b);
                    g.Clear(System.Drawing.Color.FromArgb(6, 8, 12));
                    void Fill(int x, int y, int w, int h, int r, int gg, int bb) { using var br = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(r, gg, bb)); g.FillRectangle(br, x, y, w, h); }
                    var rng = new Random(7);
                    for (int i = 0; i < cards; i++)
                    {
                        int l = 2560 + (int)Math.Round(-1355.25 + i * 556.5), r = l + 484;
                        bool rec = received[i];
                        Fill(l, 616, 484, 1000, rec ? 10 : 8, rec ? 20 : 12, rec ? 40 : 19);
                        Fill(l, 615, 484, 6, rec ? 240 : 170, rec ? 240 : 152, rec ? 250 : 113);
                        Fill(l, 620, 4, 990, rec ? 184 : 133, rec ? 222 : 131, rec ? 222 : 121); Fill(r - 3, 620, 4, 990, rec ? 184 : 133, rec ? 222 : 131, rec ? 222 : 121);
                        if (rec && noOne?[i] != true) DrawPick(g, l, picks != null && i < picks.Length ? picks[i] : 1);
                        for (int n = 0; n < slots[i]; n++)
                        {
                            int x = l + 32 + (n % 3) * 144, y = 787 + (n / 3) * 146;
                            if (y >= 1482) break;
                            int h = Math.Min(135, 1482 - y);
                            Fill(x, y, 133, h, 37, 37, 39); Fill(x + 3, y + 3, 127, Math.Max(0, h - 6), 27, 27, 27);
                            // a little art, no count (an item the list doesn't have)
                            for (int k = 0; k < 6; k++) Fill(x + 20 + rng.Next(80), y + 20 + rng.Next(Math.Max(1, Math.Min(80, h - 40))), 14, 14, 60 + rng.Next(120), 40 + rng.Next(100), 30 + rng.Next(90));
                        }
                    }
                    // the rows under the window's lower edge are hidden, as the game hides them
                    for (int i = 0; i < cards; i++) { int l = 2560 + (int)Math.Round(-1355.25 + i * 556.5); Fill(l + 4, 1482, 476, 120, received[i] ? 10 : 8, received[i] ? 20 : 12, received[i] ? 40 : 19); }
                    return b;
                }
                string Kinds(EventCards.Screen? sc) => sc == null ? "none" : string.Join(" ", sc.Cards.Select(c => c.Received ? "R" : "N"));
                using (var cardsShot = DrawCards(new[] { true, true, true, false, false }, new[] { 4, 15, 0, 6, 6 }))
                {
                    Check("event cards: received (blue, card icon) and not (gold)", Kinds(EventCards.Locate(cardsShot, out _)), "R R R N N");
                    Check("event cards: found by their frames alone", $"{EventCards.LooksLikeCards(cardsShot)}", "True");
                    var (sc, _) = EventCards.ReadAsync(cardsShot).GetAwaiter().GetResult();
                    string Card(int i) { var c = sc!.Cards[i]; return $"{c.Slots.Count(x => !x.Clipped)}+{c.Slots.Count(x => x.Clipped)}{(c.End ? " end" : "")}"; }
                    Check("event cards: slots in each window (full + cut), and where a list's end shows", $"{Card(0)} | {Card(1)} | face up {sc!.FaceUp}", "4+0 end | 12+3 | face up False");
                }
                using (var faceDown = DrawCards(new[] { true, true, true, false, false }, new[] { 0, 0, 0, 0, 0 }))
                    Check("event cards: face down (the pick) isn't read", $"{EventCards.ReadAsync(faceDown).GetAwaiter().GetResult().Screen?.FaceUp}", "False");
                using (var four = DrawCards(new[] { true, true, true, false, false }, new[] { 3, 3, 3, 0, 0 }, cards: 4))
                {
                    var none4 = EventCards.Locate(four, out var why4);
                    Check("event cards: four cards is a layout not recognised", $"{Kinds(none4)} | {why4.StartsWith("card 5's frame")}", "none | True");
                }
                using (var mixed = DrawCards(new[] { true, true, true, false, false }, new[] { 3, 3, 3, 0, 0 }, noOne: new[] { false, true, false, false, false }))
                    Check("event cards: a blue frame without the card icon's 1 is not recognised", $"{Kinds(EventCards.Locate(mixed, out var whyM))} | {whyM.Contains("card 2")}", "none | True");
                using (var black = new System.Drawing.Bitmap(5120, 2160))
                    Check("event cards: a black frame is no cards", $"{EventCards.LooksLikeCards(black)}", "False");
                // how many times each card was picked (Steven, 2026-10-27: up to four, each pick its whole list again): the game's
                // 1 and 2, a 3 and a 4 drawn, a blot no figure reads from (not sure: 0); and the same screen at half the size
                using (var picked = DrawCards(new[] { true, true, true, true, true }, new[] { 3, 3, 3, 3, 3 }, picks: new[] { 1, 2, 3, 4, -1 }))
                {
                    Check("event cards: how many times each card was picked, the figure under its card icon",
                        string.Join(" ", EventCards.Locate(picked, out var whyP)?.Cards.Select(c => c.Picks) ?? Array.Empty<int>()) + whyP, "1 2 3 4 0");
                    using var half = new System.Drawing.Bitmap(2560, 1080, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var hg = System.Drawing.Graphics.FromImage(half)) { hg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic; hg.DrawImage(picked, 0, 0, 2560, 1080); }
                    Check("...at half the size (1080 high)",
                        string.Join(" ", Enumerable.Range(0, 5).Select(i => EventCards.PicksOf(half, 1280 + (int)Math.Round((-1355.25 + i * 556.5) * 0.5)))), "1 2 3 4 0");
                }
                // a list longer than its window, scrolled by the player between reads: placed by its slots, every place once
                {
                    RewardGrid.Slot Sl(int k) => new(new System.Drawing.Rectangle(0, 0, 10, 10), "Common", "1", 1, new() { ($"key{k}", 30.0), ("Other", 99.0) });
                    EventCards.Card CardOf(int firstTop, bool scrolled, bool end, IEnumerable<(int Row, int Col, int K, bool Cut)> sl) =>
                        new(0, new System.Drawing.Rectangle(0, 0, 10, 10), true, firstTop, scrolled, sl.Select(x => new EventCards.CardSlot(x.Row, x.Col, x.Cut ? Sl(-1) with { Count = 0, Icons = new() } : Sl(x.K), x.Cut)).ToList(), end, false, 1);
                    EventCards.Screen ScreenOf(EventCards.Card c) => new(new List<EventCards.Card> { c }.Concat(Enumerable.Range(1, 4).Select(i => new EventCards.Card(i, default, false, 0, false, new(), false, false, 0))).ToList());
                    var mg = new EventCards.Merger(70);
                    using var dummy = new System.Drawing.Bitmap(20, 20);
                    // unscrolled: rows 0 to 3 full (places 0 to 11), row 4 cut
                    mg.Add(ScreenOf(CardOf(787, false, false, Enumerable.Range(0, 12).Select(n => (n / 3, n % 3, n, false)).Concat(new[] { (4, 0, -1, true), (4, 1, -1, true), (4, 2, -1, true) }))), dummy);
                    // scrolled a row and a bit: a cut row 0, then rows 1 to 4 = places 6 to 16 (17 in all, the last row two), the end showing
                    mg.Add(ScreenOf(CardOf(700, true, true, new[] { (0, 0, -1, true), (0, 1, -1, true), (0, 2, -1, true) }.Concat(Enumerable.Range(6, 11).Select(n => (n / 3 - 1, n % 3, n, false))))), dummy);
                    var mvoted = mg.Voted(0);
                    Check("event cards: a scrolled read placed by its slots, the list put together",
                        $"{mvoted.Count} {string.Join(",", mvoted.Select(v => v.Icons.Count > 0 ? v.Icons[0].Key.Replace("key", "") : "?"))} complete {mg.Complete} unplaced {mg.Unaligned}",
                        "17 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16 complete True unplaced 0");
                    // a scrolled read that agrees with nothing it holds is left out, never guessed into place
                    mg.Add(ScreenOf(CardOf(700, true, false, Enumerable.Range(0, 6).Select(n => (n / 3 + 1, n % 3, 100 + n, false)))), dummy);
                    Check("event cards: a scrolled read that fits nowhere is left out", $"{mg.Voted(0).Count} unplaced {mg.Unaligned}", "17 unplaced 1");
                    // 2026-10-24 16:06: the scrolled read came first and the top one second: the first is placed once the second is in
                    var mf = new EventCards.Merger(70);
                    mf.Add(ScreenOf(CardOf(700, true, true, new[] { (0, 0, -1, true), (0, 1, -1, true), (0, 2, -1, true) }.Concat(Enumerable.Range(6, 11).Select(n => (n / 3 - 1, n % 3, n, false))))), dummy);
                    string before = $"unplaced {mf.Unaligned}";
                    mf.Add(ScreenOf(CardOf(787, false, false, Enumerable.Range(0, 12).Select(n => (n / 3, n % 3, n, false)).Concat(new[] { (4, 0, -1, true), (4, 1, -1, true), (4, 2, -1, true) }))), dummy);
                    Check("event cards: a scrolled read first is placed by the top read after it",
                        $"{before} then {mf.Voted(0).Count} complete {mf.Complete} unplaced {mf.Unaligned}", "unplaced 1 then 17 complete True unplaced 0");
                    // scrolled in every read (card 3 at 16:06): nothing placed, so the card is its fullest read, counted once, never empty
                    var ml = new EventCards.Merger(70);
                    ml.Add(ScreenOf(CardOf(774, true, false, new[] { (0, 0, -1, true), (0, 1, -1, true), (0, 2, -1, true) }.Concat(Enumerable.Range(3, 12).Select(n => (n / 3, n % 3, n, false))))), dummy);
                    ml.Add(ScreenOf(CardOf(774, true, false, new[] { (0, 0, -1, true), (0, 1, -1, true), (0, 2, -1, true) }.Concat(Enumerable.Range(3, 9).Select(n => (n / 3, n % 3, n, false))))), dummy);
                    var lv = ml.Voted(0);
                    Check("event cards: a card no read of which can be placed is its fullest read",
                        $"{lv.Count} slots, {lv.Count(v => v.Icons.Count > 0)} read, loose {ml.Cards[0].FromLoose}, unplaced {ml.Unaligned}", "15 slots, 12 read, loose True, unplaced 2");
                    // 2026-10-30 11:04 Defend Shugo Merchants: the first read caught card 5 mid-flip and took it for received, the
                    // reads after it saw it gold. Two later reads that agree replace the first; one still standing when the screen
                    // closes does too (TakeLater); a lone odd read between agreeing ones is dropped
                    var c0 = CardOf(787, false, true, Enumerable.Range(0, 6).Select(n => (n / 3, n % 3, n, false)));
                    EventCards.Screen Set(bool second) => new(new List<EventCards.Card> { c0, second ? c0 with { Index = 1 } : new EventCards.Card(1, default, false, 0, false, new(), false, false, 0) }
                        .Concat(Enumerable.Range(2, 3).Select(i => new EventCards.Card(i, default, false, 0, false, new(), false, false, 0))).ToList());
                    var mx = new EventCards.Merger(70);
                    string sx = $"{mx.Add(Set(true), dummy)} {mx.Add(Set(false), dummy)} held {mx.HeldAside} {mx.Add(Set(false), dummy)} held {mx.HeldAside}";
                    Check("event cards: two later reads that agree on other cards received replace the read before them",
                        $"{sx} · card 2 {mx.Received[1]}, {mx.Reads} reads, lists {mx.Cards.Count}", "True False held 1 True held 0 · card 2 False, 2 reads, lists 1");
                    var my = new EventCards.Merger(70);
                    my.Add(Set(true), dummy); my.Add(Set(false), dummy);
                    Check("...one later read still standing when the screen closes replaces it too", $"{my.TakeLater()} card 2 {my.Received[1]}, {my.Reads} read", "True card 2 False, 1 read");
                    var mz = new EventCards.Merger(70);
                    mz.Add(Set(true), dummy); mz.Add(Set(false), dummy); mz.Add(Set(true), dummy);
                    Check("...and a lone odd read between two that agree is dropped", $"held {mz.HeldAside} {mz.TakeLater()} card 2 {mz.Received[1]}, {mz.Reads} reads", "held 0 False card 2 True, 2 reads");
                    mx.Dispose(); my.Dispose(); mz.Dispose();
                }
                // the unknown-item path: received cards whose slots the item list can't name are filed as unknown items with the
                // run's rewards, never dropped and never guessed; a list running past the window adds a place not read and leaves
                // the run's Kinah unknown; a card not received isn't counted
                {
                    int Hints() => File.Exists(CrashLog.ReadsPath) ? File.ReadAllText(CrashLog.ReadsPath).Split('\n').Count(l => l.Contains(TrackerSession.CardsHint)) : 0;
                    int hintsBefore = Hints();
                    var es = new TrackerSession(null, new Settings(), items, "Test"); var e0 = DateTime.UtcNow;
                    es.Engine.SetZone("Hidden Lugi"); es.Instances.Zone("Hidden Lugi", e0.AddMinutes(-5));
                    using var shot = DrawCards(new[] { true, true, false, false, false }, new[] { 4, 15, 6, 6, 6 });
                    es.EventCardsRead(shot, e0).GetAwaiter().GetResult();
                    es.EventCardsRead(shot, e0.AddSeconds(1)).GetAwaiter().GetResult();
                    es.FlushEventCards(e0.AddSeconds(5), "the screen closed", force: true);
                    var er2 = es.Instances.CurrentRun;
                    // since 2026-10-24 such a run is partly read, not Kinah unknown: filed, sent, flagged, out of the averages; the
                    // drawn gear whose icon two items share is unknown gear (11 pieces), no longer slots not read
                    Check("event cards: unknown slots filed as unknown items, the cut ones too, the open list marked",
                        $"{string.Join(" ", (es.LastEventCards ?? new()).Select(c => c.Received ? $"R{c.Slots.Count}{(c.More ? "+" : "")}" : "N"))} | items {er2?.Items.Count} | unread {er2?.SlotsUnread} | unknown {er2?.UnknownSlots.Count} more {er2?.UnknownSlots.Count(u => u.Contains("more below"))} | from picture {er2?.FromPicture} | Kinah unknown {er2?.KinahUnknown} | partly read {er2?.PartlyRead} | out of averages {er2?.OutOfAverages} | unknown gear {er2?.UnknownGear}",
                        "R4 R15+ N N N | items 0 | unread 9 | unknown 9 more 1 | from picture True | Kinah unknown False | partly read True | out of averages False | unknown gear 11");
                    Check("...the hint to hold the screen and scroll each card, said once",
                        $"{Hints() - hintsBefore}", "1");
                }
                // a card picked more than once (2026-10-27): its list is counted once per pick, and a list running on past the
                // window adds a place not read per pick; a figure no read is sure of counts the list once and adds a place not
                // read. Pieces here are the slots not read plus the unknown gear (the drawn slots name nothing)
                {
                    (int Pieces, string Picks) Filed(int[] picks)
                    {
                        var ps = new TrackerSession(null, new Settings(), items, "Test"); var p0 = DateTime.UtcNow;
                        ps.Engine.SetZone("Hidden Lugi"); ps.Instances.Zone("Hidden Lugi", p0.AddMinutes(-5));
                        using var pshot = DrawCards(new[] { true, true, false, false, false }, new[] { 4, 15, 6, 6, 6 }, picks: picks);
                        ps.EventCardsRead(pshot, p0).GetAwaiter().GetResult();
                        ps.EventCardsRead(pshot, p0.AddSeconds(1)).GetAwaiter().GetResult();
                        ps.FlushEventCards(p0.AddSeconds(5), "the screen closed", force: true);
                        var pr = ps.Instances.CurrentRun;
                        return ((pr?.SlotsUnread ?? 0) + (pr?.UnknownGear ?? 0), string.Join(" ", ps.LastEventPicks ?? Array.Empty<int>()));
                    }
                    Check("event cards: each pick counts the card's whole list again (4 and 15 slots, and one place past card 2's window, per pick)",
                        string.Join(" | ", new[] { new[] { 1, 1 }, new[] { 2, 1 }, new[] { 1, 3 }, new[] { -1, 1 } }.Select(p => { var f = Filed(p); return $"{f.Picks}: {f.Pieces}"; })),
                        "1 1 0 0 0: 20 | 2 1 0 0 0: 24 | 1 3 0 0 0: 52 | 0 1 0 0 0: 21");
                }
                var ft = new TrackerSession(null, new Settings(), items, "Test"); var ft0 = DateTime.UtcNow;
                ft.Engine.SetZone("Ellun River Midstream"); ft.ZoneView.SetZone("Ellun River Midstream");
                ft.ProcessChat(new List<string> { "[x] a" }, ft0);
                for (int i = 1; i <= 3; i++) ft.ProcessChat(new List<string> { "[x] a" }.Concat(rewardLines).ToList(), ft0.AddSeconds(i * 0.6));
                ft.FlushVotes(ft0.AddSeconds(4));
                Check("...the same lines while farming, no kill: nothing counts", $"{ft.Engine.Items.Count} {ft.Engine.Totals().Drops}", "0 0");
                Check("the reward table's line, garbled", $"{TrackerSession.IsRewardCollected("Reward collected.")} {TrackerSession.IsRewardCollected("Reward cooectedo ///////;")} {TrackerSession.IsRewardCollected("Rewards have been sent to your cube.")}", "True True False");
                // three reads of one table, voted slot by slot: an empty count and a glare on one read are outvoted
                var v1 = new List<RewardGrid.Slot> { new(box, "Rare", "", 0, new() { ("A", 40) }), new(box, "Common", "6", 6, new() { ("B", 35) }) };
                var v2 = new List<RewardGrid.Slot> { new(box, "Rare", "2", 2, new() { ("A", 44) }), new(box, "Common", "6", 6, new() { ("Z", 90) }) };
                var v3 = new List<RewardGrid.Slot> { new(box, "Rare", "2", 2, new() { ("A", 38) }), new(box, "Common", "6", 6, new() { ("B", 33) }) };
                var voted = RewardGrid.Vote(new() { v1, v2, v3 });
                Check("reward table reads voted slot by slot", string.Join(" | ", voted.Select(s => $"{s.Icons[0].Key} {s.Icons[0].Distance:0} x{s.Count}")), "A 38 x2 | B 33 x6");
                // five Urugugu runs back to back (Steven, 2026-10-23 18:26 to 19:04): village, valley, temple, sanctum, the table, and
                // back to the village. Five runs, each with its own table, never one of 37:04. Each run's countdown ("Starting in
                // 10s.", in the village: 18:27:01, 18:34:51, 18:42:04, 18:50:10, 18:57:21 in that day's trace) is the second
                // witness the move back to the village needs since 2026-10-25
                var fv = new TrackerSession(null, new Settings(), items, "Test"); var fv0 = DateTime.UtcNow.AddHours(-1);
                string[] areas = { "Urugugu Village", "Windy Valley", "Urugugu Temple", "Auldor's Sanctum" };
                for (int r = 0; r < 5; r++)
                {
                    var rt = fv0.AddMinutes(r * 8);
                    for (int a = 0; a < areas.Length; a++) { fv.Engine.SetZone(areas[a]); fv.Instances.Zone(areas[a], rt.AddSeconds(a * 90)); if (a == 0) fv.Instances.StartLine(rt.AddSeconds(8)); }
                    fv.ApplyGrid(new List<RewardGrid.Slot> { new(box, rs.Grade, "5", 5, new() { (key, 30.0), ("Other", 98.7) }) }, rt.AddSeconds(400));
                    fv.Instances.Zone("Auldor's Sanctum", rt.AddSeconds(410));
                    if (r == 3) fv.ApplyGrid(new List<RewardGrid.Slot>(), rt.AddSeconds(450));   // an empty read (18:57:25): nothing opens or closes
                }
                fv.Engine.SetZone("Urugugu Canyon"); fv.Instances.Zone("Urugugu Canyon", fv0.AddMinutes(40));
                fv.Engine.SetZone("Pilgrim's Ridge"); fv.Instances.Zone("Pilgrim's Ridge", fv0.AddMinutes(41)); fv.Instances.Zone("Pilgrim's Ridge", fv0.AddMinutes(42));
                var five = fv.Instances.Snapshot().Where(r => r.Zone == "Urugugu Canyon" && r.Start >= fv0.AddMinutes(-1) && r.Start <= fv0.AddMinutes(45)).ToList();
                Check("five Urugugu runs back to back: five runs, each its own table",
                    $"{five.Count} · {string.Join(" ", five.Select(r => r.Items.Values.Sum()))} · longest {(five.Count > 0 ? five.Max(r => r.Seconds) : 0):0} s", "5 · 5 5 5 5 5 · longest 400 s");
                // the player removes one run as wrong: it leaves the list, the others stay, and it can't be removed twice
                if (five.Count == 5)
                {
                    var wrong = five[2];
                    bool removed = fv.Instances.Remove(wrong.Start, wrong.Zone), again = fv.Instances.Remove(wrong.Start, wrong.Zone);
                    var left = fv.Instances.Snapshot().Count(r => r.Zone == "Urugugu Canyon" && r.Start >= fv0.AddMinutes(-1) && r.Start <= fv0.AddMinutes(45));
                    Check("a run removed as wrong: gone from the list, the other four stay", $"{removed} {again} {left}", "True False 4");
                }
                // today's exact times: tables at 18:33:57, 18:41:01, 18:48:56, 18:56:35, 19:04:02 (each with the 600.0K coin), an empty
                // read at 18:57:25; a flicker of "Urugugu Canyon" for one read after the second table; a late bound payout 25 s
                // after the first table, once he was back in the village, and the next run's first Kinah after it. Each run's
                // countdown as that day's trace read it (18:27:01, then 54, 63, 74 and 46 s after each table), the second witness
                // of each run back to back since 2026-10-25; the valley 90 s after each table, after the countdown, as on
                // 2026-10-24 (17:48:57 the village, 17:49:42 the countdown, 17:52:00 Windy Valley).
                // Since 2026-10-25 the payout and the kill's Kina are set aside: a run's Kinah is its table's coin. That day's
                // trace has neither (no Kina line in any of the five runs; the record holds 3,000,000, five coins), and every bound
                // payout around an Urugugu run on 2026-10-22 to 24 was an achievement's or a claim's (10-22 19:20:33, 20,000 after
                // "Urugugu Canyon Conquest Clear IV achieved."; 10-23 19:48:58, 3,000 after "Totem Destroyer achieved."; 10-24
                // 14:15:57, 9,000 after "Soulful Unique Gear I achieved."). Was "620000 600300", first ending at the payout
                var kinaKey = IconIndex.KeyOf(items.AllWithIcons().First(i => i.Name == "Kina").Icon);
                RewardGrid.Slot Coin() => new(box, "Common", "600.0K", 600_000, new() { (kinaKey, 4.4), ("Other", 84.4) });
                var ex = new TrackerSession(null, new Settings(), items, "Test");
                var day = DateTime.SpecifyKind(DateTime.UtcNow.Date.AddDays(-1), DateTimeKind.Utc);
                DateTime At(string hms) => day + TimeSpan.Parse(hms);
                void Area(string a, DateTime t) { ex.Engine.SetZone(a); ex.Instances.Zone(a, t); }
                var tables = new[] { "18:33:57", "18:41:01", "18:48:56", "18:56:35", "19:04:02" }.Select(At).ToArray();
                var countdowns = new[] { "18:27:01", "18:34:51", "18:42:04", "18:50:10", "18:57:21" }.Select(At).ToArray();
                var entry = At("18:26:57");
                for (int r = 0; r < 5; r++)
                {
                    var tb = tables[r];
                    if (r == 0) { Area("Urugugu Village", entry); ex.Instances.StartLine(countdowns[0]); Area("Windy Valley", entry.AddSeconds(90)); }
                    Area("Urugugu Temple", tb.AddSeconds(-180)); Area("Auldor's Sanctum", tb.AddSeconds(-90));
                    if (r == 1) { Area("Urugugu Canyon", tb.AddSeconds(3)); Area("Auldor's Sanctum", tb.AddSeconds(5)); }   // a flicker
                    ex.ApplyGrid(new List<RewardGrid.Slot> { Coin() }, tb);
                    Area("Auldor's Sanctum", tb.AddSeconds(4));
                    if (r == 3) ex.ApplyGrid(new List<RewardGrid.Slot>(), At("18:57:25"));   // the empty read
                    Area("Urugugu Village", tb.AddSeconds(20)); Area("Urugugu Village", tb.AddSeconds(22));
                    if (r == 0) ex.Instances.Loot(new KinahChanged(tb.AddSeconds(25), 20_000, true));   // a late payout: set aside
                    if (r < 4) ex.Instances.StartLine(countdowns[r + 1]);                                 // the next run's countdown
                    if (r == 0) ex.Instances.Loot(new KinahChanged(tb.AddSeconds(60), 300, false));    // a kill in the next run: set aside
                    Area("Windy Valley", tb.AddSeconds(90));
                }
                Area("Pilgrim's Ridge", At("19:05:00")); Area("Pilgrim's Ridge", At("19:06:00"));
                ex.Instances.Close();
                var today = ex.Instances.Snapshot().Where(r => r.Zone == "Urugugu Canyon" && r.Start >= entry.AddMinutes(-1) && r.Start <= At("19:10:00")).OrderBy(r => r.Start).ToList();
                Check("today's five runs, exact times: five runs, each its own 600K, the late payout and the next run's Kina set aside, the flicker nothing",
                    $"{today.Count} · {string.Join(" ", today.Select(r => r.Kinah.ToString()))} · first ends {(today.Count > 0 ? today[0].LastLoot?.ToString("HH:mm:ss") : "-")}",
                    $"5 · 600000 600000 600000 600000 600000 · first ends {tables[0]:HH:mm:ss}");
                Check("...the payout set aside in the first run, the 300 in the second, each next run from the move into the village",
                    $"{string.Join(" ", today.Select(r => r.ChatKinahSetAside))} · {string.Join(" ", today.Select(r => r.Start.ToString("HH:mm:ss")))}",
                    $"20000 300 0 0 0 · 18:26:57 {string.Join(" ", tables.Take(4).Select(t => t.AddSeconds(20).ToString("HH:mm:ss")))}");
                // a second table with no change of area between: the next run's, never added onto the first
                var sv2 = new TrackerSession(null, new Settings(), items, "Test"); var sv0 = DateTime.UtcNow.AddHours(-5);
                sv2.Engine.SetZone("Auldor's Sanctum"); sv2.Instances.Zone("Auldor's Sanctum", sv0);
                sv2.ApplyGrid(new List<RewardGrid.Slot> { new(box, rs.Grade, "5", 5, new() { (key, 30.0), ("Other", 98.7) }) }, sv0.AddSeconds(300));
                sv2.ApplyGrid(new List<RewardGrid.Slot> { new(box, rs.Grade, "3", 3, new() { (key, 30.0), ("Other", 98.7) }) }, sv0.AddSeconds(780));
                sv2.Instances.Close();
                var twoRuns = sv2.Instances.Snapshot().Where(r => r.Zone == "Urugugu Canyon" && r.Start >= sv0.AddMinutes(-1) && r.Start <= sv0.AddMinutes(30)).ToList();
                Check("a second reward table in one run: two runs", $"{twoRuns.Count} · {string.Join(" ", twoRuns.Select(r => r.Items.Values.Sum()))}", "2 · 5 3");
            }
            {
                // Nightmare is known but left alone: its rewards never change, so nothing there is counted
                var ne = new SessionEngine(items); ne.SetZone("Nightmare");
                ne.Apply(new KinahChanged(DateTime.UtcNow, 5000, false)); ne.Apply(new ItemAcquired(DateTime.UtcNow, items.IdOf("Raw Leather"), 1, false));
                Check("Nightmare: known, never counted", $"{ZoneLocator.KindOf("Nightmare")} · {ne.Kinah} Kinah · {ne.Items.Count} items · {ne.Events} events", "Ignored · 0 Kinah · 0 items · 0 events");
            }
            {
                // Sealed Dungeons and Forts are open-world quest areas, never expeditions (Steven, 2026-10-26): no run, nothing counted
                var sealedNames = new[] { "Mysterious Mushroom Cave", "Poacher's Den", "Marsh Library", "Fortress Jail", "Fissure Cave" };
                Check("Sealed Dungeons: known, never counted", string.Join(",", sealedNames.Select(z => ZoneLocator.KindOf(z) ?? "none")), "Ignored,Ignored,Ignored,Ignored,Ignored");
                var se = new SessionEngine(items); se.SetZone("Cave of the Desperate");
                se.Apply(new KinahChanged(DateTime.UtcNow, 5000, false)); se.Apply(new ItemAcquired(DateTime.UtcNow, items.IdOf("Raw Leather"), 1, false));
                Check("...nothing in one counts as farming", $"{se.Kinah} Kinah · {se.Items.Count} items · {se.Events} events", "0 Kinah · 0 items · 0 events");
                var sl = new InstanceLog(); var s0 = DateTime.UtcNow.AddHours(-7);
                sl.Zone("Spirit Flower Cave", s0);
                sl.Loot(new KinahChanged(s0.AddMinutes(2), 5_000, false));
                sl.Zone("Eastern Cantas Valley", s0.AddMinutes(4));
                sl.Zone("Eastern Cantas Valley", s0.AddMinutes(4).AddSeconds(InstanceLog.RewardGraceSeconds + 1));
                Check("...and no run", $"{sl.TakeUnshared(s0.AddMinutes(-1)).Count(r => r.Start >= s0.AddMinutes(-1))}", "0");
                var oldSealed = new InstanceRun { Zone = "Marsh Library", Kind = "Expedition", Start = s0, LastLoot = s0.AddMinutes(3) };
                Check("...an old saved run in one is left out on load, an expedition's is not",
                    $"{InstanceLog.LeftAlone(oldSealed)} {InstanceLog.LeftAlone(new InstanceRun { Zone = "Urugugu Canyon", Kind = "Expedition" })}", "True False");
            }
            Check("instances: an open-world zone has none", ZoneLocator.KindOf("Eastern Cantas Valley") ?? "none", "none");
            Check("instances: they are on the zone list", ZoneLocator.Known.Contains("Urugugu Canyon") ? "yes" : "no", "yes");
            Check("timed events: Shugo Festival games and invasions", string.Join(",", new[] { "Odyle Flight Frenzy", "Jump Jump", "Up! Up! Up!", "Not This Tile?", "Incursion of the Spirits", "Beritra Air Raid" }.Select(z => ZoneLocator.KindOf(z) ?? "none")), "Event,Event,Event,Event,Event,Event");
            Check("an expedition's areas file under it", $"{ZoneLocator.RunName("Auldor's Sanctum")} | {ZoneLocator.RunName("Urugugu Village")} | {ZoneLocator.RunName("Urugugu Canyon")} | {ZoneLocator.KindOf("Auldor's Sanctum")}", "Urugugu Canyon | Urugugu Canyon | Urugugu Canyon | Expedition");
            Check("the closest zone, not the first close enough", $"{ZoneLocator.Match("Southern Tolbas Forest")} | {ZoneLocator.Match("Nortnern Tolbas Forest")}", "Southern Tolbas Forest | Northern Tolbas Forest");
            Check("event titles pass the label filter, UI labels don't", $"{ZoneLocator.Candidate("Jump Jump")} {ZoneLocator.Candidate("Up! Up! Up!")} {ZoneLocator.Candidate("Not This Tile?")} {ZoneLocator.Candidate("Jump Higher")}", "True True True False");
            {
                // Steven, 2026-12-05, in the Abyss: the minimap's timer read into the title's line, and the title cut off
                static string Z(string raw) { var (t, cut) = ZoneLocator.Title(raw); return !ZoneLocator.Candidate(t) ? "none" : ZoneLocator.Match(t) ?? (cut ? ZoneLocator.MatchCut(t) : null) ?? "none"; }
                Check("a cut-off minimap title behind a timer is still its zone, and the Abyss",
                    $"{Z("@01 :22 La Miren Fortress Southern...")} | {Z("01:43:12 La Miren Fortress Northern…")} | {Z("La Miren Fortress...")} {ZoneLocator.IsAbyss(Z("La Miren Fortress..."))} | {Z("La Miren Fortress Southern")} | {Z("Ellun River Midstream")} | {Z("Northern Tolbas...")} | {Z("Jump Jump")}",
                    "La Miren Fortress Southern Remnants | La Miren Fortress Northern Remnants | La Miren Fortress Northern Remnants True | none | Ellun River Midstream | Northern Tolbas Forest | Jump Jump");
            }
            {
                var r = new InstanceRun { Zone = "Urugugu Canyon", Kind = "Expedition", Start = b0 };
                r.LastLoot = b0.AddMinutes(7);
                Check("an expedition run lasts from entry to the last loot", TimeSpan.FromSeconds(r.Seconds).ToString(@"m\:ss"), "7:00");
                var none = new InstanceRun { Zone = "Shugo Festival", Kind = "Event", Start = b0 };
                Check("a run with no loot has no length", none.Seconds.ToString("0"), "0");
            }
            {
                // instance runs ride along with a run: listed areas only, items keyed like the rest of the payload
                var a = new InstanceRun { Zone = "Auldor's Sanctum", Kind = "Expedition", Start = b0, LastLoot = b0.AddSeconds(545), Kinah = 120_000, Kills = 31 };
                a.Items[hide] = 2;
                var off = new InstanceRun { Zone = "Eastern Cantas Valley", Kind = "Expedition", Start = b0, LastLoot = b0.AddMinutes(5), Kinah = 9 };
                var open = new InstanceRun { Zone = "Shugo Festival", Kind = "Event", Start = b0 };
                var ip = RunPayload.Build(ze, new Settings(), "Open world", "Open world", "na_e", "", items, new[] { a, off, open });
                Check("instance runs: listed areas with loot only, keyed like the rest", string.Join(" | ", (ip.instance_runs ?? new()).Select(r => $"{r.zone}/{r.kind}/{r.seconds}/{r.kinah}/{r.kills}/{string.Join(",", r.items.Select(kv => $"{(long.TryParse(kv.Key, out var iid) ? items.NameOf(iid) : kv.Key)}={kv.Value}"))}")), $"Auldor's Sanctum/Expedition/545/120000/31/{items.NameOf(hide)}=2");
                Check("instance runs: none, no field sent", System.Text.Json.JsonSerializer.Serialize(zp).Contains("instance_runs") ? "sent" : "absent", "absent");
                var json = System.Text.Json.JsonSerializer.Serialize(ip);
                Check("instance runs: only the run's own figures leave the PC", json.Contains("\"kind\":\"Expedition\",\"seconds\":545,\"kinah\":120000,\"kills\":31,\"items\":{") ? "yes" : json[json.IndexOf("instance_runs", StringComparison.Ordinal)..], "yes");
                // each finished run is handed over once (the farming run and the chunk both share), back after a failed send, let go when old
                var log = new InstanceLog();
                log.Zone("Auldor's Sanctum", b0);
                log.Loot(new KinahChanged(b0.AddMinutes(3), 50_000, false));
                log.Zone("Eastern Cantas Valley", b0.AddMinutes(4));
                // out in the open world, the run takes its rewards for InstanceLog.RewardGraceSeconds, then closes
                log.Zone("Eastern Cantas Valley", b0.AddMinutes(4).AddSeconds(InstanceLog.RewardGraceSeconds + 1));
                var first = log.TakeUnshared(b0); var second = log.TakeUnshared(b0);
                log.Restore(first); var third = log.TakeUnshared(b0);
                log.Restore(third); var stale = log.TakeUnshared(b0.AddHours(1));
                Check("instance runs: handed over once, back after a failed send, let go when old", $"{first.Count}/{second.Count}/{third.Count}/{stale.Count}", "1/0/1/0");
                log.Zone("Shugo Festival", b0.AddMinutes(10));
                log.Loot(new KinahChanged(b0.AddMinutes(12), 40_000, false));
                Check("instance runs: a run still open isn't handed over", log.TakeUnshared(b0).Count.ToString(), "0");
                // Krao Cave back to back in one copy (Steven's log, 2026-11-20 11:40 to 11:54): the room opened again after the last
                // boss with no entry, move or countdown, so only the next table split the runs (13:47 for a 7-minute run), and its
                // table's coin slot went unread while the game's data counted the 960,000 Kinah it paid: kept as 0 Kinah
                var kl = new InstanceLog(); var k0 = b0.AddHours(3);
                kl.Zone("Krao Cave", k0); kl.StartLine(k0.AddSeconds(15));
                kl.RunAgain(k0.AddMinutes(3), "Krao Cave");   // a wipe's retry before the table: the same run
                kl.GameCurrency(k0.AddSeconds(410), 960_000);
                kl.RewardTable(k0.AddSeconds(413), new GameEvent[] { new ItemAcquired(k0.AddSeconds(413), items.IdOf("Earth Helm"), 1, false) }, 1, kinahUnread: true);
                kl.RunAgain(k0.AddSeconds(428), "Krao Cave");
                var krao = kl.TakeUnshared(b0);
                Check("a run's room opening again after its table: the run closes there, its Kinah the payout the game's data counted with the table",
                    krao.Count == 1 ? $"{krao[0].Seconds:0} s, {krao[0].Kinah:N0} Kinah, Kinah {(krao[0].KinahNotRead ? "not read" : "known")}; the next from +{(kl.Current!.Value.Start - k0).TotalSeconds:0} s" : $"{krao.Count} runs closed",
                    "413 s, 960,000 Kinah, Kinah known; the next from +428 s");
            }
            Check("player chat is not loot-shaped", Reread.LooksLikeLoot("[Drogo] bro i live between 1984 and 2008") ? "yes" : "no", "no");
        }
        Check("target bar: a garbled read keeps the enemy on the bar", TargetReader.Close("Hgrcl Kalgolem", "Hard Kalgolem") ? "yes" : "no", "yes");
        Check("target bar: a bare species keeps it too", TargetReader.Close("Kalgolern", "Hard Kalgolem") ? "yes" : "no", "yes");
        Check("target bar: another enemy doesn't", TargetReader.Close("Abyss Drakan Scout", "Hard Kalgolem") ? "yes" : "no", "no");
        Check("target bar: a UI word doesn't", TargetReader.Close("Trade Shop", "Hard Kalgolem") ? "yes" : "no", "no");
        Check("target bar: and its rn misread as m too", Bar("Abyss Kamif"), "Abyss Karnif");

        Console.WriteLine("\nCrafting and Market settlements (2026-10-21 log):");
        {
            var cp = new ChatParser(items); var ce = new SessionEngine(items); ce.SetZone("Eastern Altamia Highland");
            void Feed(params string[] ls) { foreach (var (_, evs) in cp.ParseBatch(ls, DateTime.UtcNow)) foreach (var ev in evs) ce.Apply(ev); }
            Feed("Successfully crafted Artisan's Orichalcum", "Longsword.");
            Check("a chat craft line makes no craft: no bars, no craft", $"{ce.CraftSnapshot().Count}", "0");
            // the crafting window hides the chat: only the item line is read (2026-10-21 16:37). With the window seen
            // open, an item a recipe makes is a craft; with it closed, the same line is a pickup as before
            var cw2 = new SessionEngine(items); var cwt = DateTime.UtcNow;
            cw2.SetCraftWindow(cwt);
            cw2.Apply(new ItemAcquired(cwt.AddSeconds(2), items.IdOf("Artisan's Orichalcum Longsword"), 1, false));
            Check("crafting window open, no bars: a recipe's item is no craft and no drop", $"crafts {cw2.CraftSnapshot().Count} · drops {cw2.Items.Count}", "crafts 0 · drops 0");
            var cw3 = new SessionEngine(items);
            cw3.Apply(new ItemAcquired(cwt, items.IdOf("Artisan's Orichalcum Longsword"), 1, false));
            Check("crafting window not seen: a pickup as before", $"crafts {cw3.CraftSnapshot().Count} · drops {cw3.Items.Count}", "crafts 0 · drops 1");
            Check("the crafting window's skill tabs", $"{TargetReader.IsCraftTab("Armorsmithing")} {TargetReader.IsCraftTab("Cookinq")} {TargetReader.IsCraftTab("Highland Karnif")}", "True True False");
            Feed("Crafting failed.");
            Check("a chat failure line makes no craft either", $"{ce.CraftSnapshot().Count}", "0");
            Feed("Acquired 44,998 Kina.", "A total payment of 61,765 Kina has been", "completed.", "Acquired 16,767 Kina.");
            Check("a settlement paid out before and after its total line", $"farmed {ce.Kinah:N0}, skipped {ce.KinahSkipped:N0}", "farmed 0, skipped 61,765");
            Feed("Acquired 512 Kina.");
            Check("the next pickup is loot again", $"farmed {ce.Kinah:N0}", "farmed 512");
            Check("recipe book: the Longsword's materials", RecipeBook.ForOutput("Artisan's Orichalcum Longsword") is { } rb ? string.Join(", ", rb.Materials.Select(m => $"{m.Qty} {m.Item}")) : "missing", "1 Expert's Splendent Orichalcum Longsword, 5 Artisan's Refining Stone, 8 Pure Orichalcum Ore, 4 Pure Odyle");
            PriceBook.SetBoard(new() { ["Expert's Splendent Orichalcum Longsword"] = 400_000, ["Artisan's Refining Stone"] = 20_000, ["Pure Orichalcum Ore"] = 5_000, ["Pure Odyle"] = 6_000 });
            Check("cost of one try at Market prices", $"{RecipeBook.CostPerTry("Artisan's Orichalcum Longsword", out var unp):N0} ({unp} unpriced)", "564,000 (0 unpriced)");
            {
                // Orichalcum Ingot is made by a x1 recipe (2 Ore, 1 Solvent) and a x10 one (20 Ore, 10 Solvent): a try costs what its own recipe uses
                PriceBook.SetBoard(new() { ["Orichalcum Ore"] = 100 });
                PriceBook.SetVendorPrice("Orichalcum Solvent (Bound)", 50);
                var oe = new SessionEngine(items); var ot = DateTime.UtcNow;
                oe.CraftPanelSeen("Orichalcum Ingot", ot);
                for (int i = 0; i < 3; i++) oe.Apply(new CraftResult(ot.AddSeconds(i * 10), "Orichalcum Ingot", i != 1) { Via = SessionEngine.CraftPanelVia, Makes = 10 });
                oe.Apply(new CraftResult(ot.AddSeconds(40), "Orichalcum Ingot", true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                var orow = oe.CraftSnapshot().Single();
                Check("a x10 craft costs ten times the x1: tries by what one success makes", $"x1 {RecipeBook.CostPerTry("Orichalcum Ingot", 1, out _, out _, out _)} x10 {RecipeBook.CostPerTry("Orichalcum Ingot", 10, out _, out _, out _)} | {string.Join(",", orow.Tries.OrderBy(k => k.Key).Select(k => $"{k.Key}:{k.Value}"))} | session {RecipeBook.CostOfTries("Orichalcum Ingot", orow.Tries, out _, out _, out _)}", "x1 250 x10 2500 | 1:1,10:3 | session 7750");
                PriceBook.SetVendorPrice("Orichalcum Solvent (Bound)", 0);
            }
            {
                // Abyss Points are an income of their own only in the Abyss's zones, per zone and carried across a restart like Kinah
                var ae = new SessionEngine(items); var at0 = DateTime.UtcNow;
                ae.SetZone("Altam"); ae.Apply(new CurrencyGained(at0, "Abyss Points", 50));
                ae.SetZone("Chaotic Upper Reshanta"); ae.Apply(new CurrencyGained(at0.AddSeconds(5), "Abyss Points", 360)); ae.Apply(new CurrencyGained(at0.AddSeconds(9), "Abyss Point", 40));
                var back = new SessionEngine(items); back.Seed(ae.ToCarry(DayStore.Today));
                // the Abyss's areas (data/abyss.txt) and only them: Destroyed Abyss Gate is a field of Verteron; Contaminated Marsh is
                // in both, so it goes with the last area that is in one only
                ZoneLocator.SawZone("Sulfur Tree Island"); bool marshInAbyss = ZoneLocator.IsAbyss("Contaminated Marsh");
                ZoneLocator.SawZone("Contaminated Sanctum"); bool marshInWorld = ZoneLocator.IsAbyss("Contaminated Marsh");
                Check("the Abyss's areas are the Abyss, with their region; the world's aren't",
                    string.Join(" | ", new[] { "Sulfur Tree Island", "Devastated Remnants", "Black Fragments Area", "Latesran Western Root", "Steel Titan's Grave", "Krotan Fortress", "Chaotic Outer Reshanta", "Abyss", "Destroyed Abyss Gate", "Eternal Isle", "Ellun River Midstream", "Abyss Corridor" }.Select(z => $"{z}: {ZoneLocator.AbyssRegion(z) ?? (ZoneLocator.IsAbyss(z) ? "Abyss" : "no")}")) + $" | Marsh {marshInAbyss} {marshInWorld}",
                    "Sulfur Tree Island: Chaotic Lower Reshanta | Devastated Remnants: Chaotic Lower Reshanta | Black Fragments Area: Chaotic Lower Reshanta | Latesran Western Root: Chaotic Lower Reshanta | Steel Titan's Grave: Chaotic Middle Reshanta | Krotan Fortress: Chaotic Upper Reshanta | Chaotic Outer Reshanta: Chaotic Outer Reshanta | Abyss: Abyss | Destroyed Abyss Gate: no | Eternal Isle: no | Ellun River Midstream: no | Abyss Corridor: no | Marsh True False");
                // in the Abyss a kill's bound Kina is its Kinah (a kill drops 100 to 2,100); a bigger bound sum is a quest's, set aside
                var bk = new SessionEngine(items); bk.SetZone("Abyss");
                bk.Apply(new KinahChanged(at0, 1_245, true)); bk.Apply(new KinahChanged(at0.AddSeconds(2), 380, true)); bk.Apply(new KinahChanged(at0.AddSeconds(4), 8_000, true));
                var bw = new SessionEngine(items); bw.SetZone("Ellun River Midstream"); bw.Apply(new KinahChanged(at0, 1_245, true));
                Check("a kill's bound Kina in the Abyss is Kinah, by zone; a quest's isn't, nor bound Kina out of it",
                    $"{bk.Kinah} {bk.AbyssBoundKinah} {bk.KinahBound} {bk.ZoneSnapshot()["Abyss"].Kinah} {bk.Kills} | {bw.Kinah} {bw.KinahBound}", "1625 1625 8000 1625 2 | 0 1245");
                // out of the Abyss a kill's bound Kina (the session marks it KillPay: a kill beside it) is its Kinah too, by zone; a
                // quest's bigger sum isn't (Steven, 2026-11-25 10:45, Crimson Isle: "Acquired 284 Kina (Bound)" after each kill, Kinah/h still)
                var bp = new SessionEngine(items); bp.SetZone("Crimson Isle");
                bp.Apply(new KinahChanged(at0, 284, true) { KillPay = true }); bp.Apply(new KinahChanged(at0.AddSeconds(2), 161, true) { KillPay = true });
                bp.Apply(new KinahChanged(at0.AddSeconds(4), 8_000, true) { KillPay = true }); bp.Apply(new KinahChanged(at0.AddSeconds(6), 500, true));
                Check("a kill's bound Kina out of the Abyss is Kinah, by zone; a quest's and one with no kill beside it aren't",
                    $"{bp.Kinah} {bp.KillBoundKinah} {bp.AbyssBoundKinah} {bp.KinahBound} {bp.ZoneSnapshot()["Crimson Isle"].Kinah}", "445 445 0 8500 445");
                Check("Abyss Points count only in an Abyss zone, by zone, and carry over", $"{ae.AbyssPoints} | {ae.ZoneSnapshot().GetValueOrDefault("Altam")?.AbyssPoints} {ae.ZoneSnapshot().GetValueOrDefault("Chaotic Upper Reshanta")?.AbyssPoints} | {back.AbyssPoints} | {TodayLoot.Farm(ae, items, "Chaotic Upper Reshanta").Abyss}", "400 | 0 400 | 400 | 400");
                // the farming clock runs on the kills the game's messages tell and the bound Kina they pay: Steven's 2026-11-21
                // 12:51:18.7 to 12:52:41.5 in Destroyed Temple Site (seconds from its start), 20 kills and 18 bound Kina, no chat
                // kill line, two drops. Only the drops ran the clock: 14 s of the 83 s there, 3.9M/h for about 0.67M/h. And the
                // gap after a zone's last line is that zone's: the walk on to Ellun River Midstream, where a quest's XP line came,
                // was credited there (120 s of farming for 27 s there, nothing farmed)
                {
                    var fe = new SessionEngine(items); var f0 = DateTime.UtcNow.AddMinutes(-10); var fnow = f0;
                    fe.FarmClock = () => fnow;
                    var evs = new List<(double At, GameEvent Ev)>();
                    foreach (var (sec, kina) in new[] { (0.1, 421L), (0.6, 367L), (2.2, 671L), (3.1, 443L), (3.4, 326L), (10.3, 364L), (12.9, 482L), (17.9, 178L), (18.5, 321L), (19.9, 518L), (20.3, 222L), (21.1, 484L), (22.2, 493L), (23.4, 242L), (25.1, 447L), (28.1, 505L), (29.0, 320L), (29.7, 500L) })
                        evs.Add((sec, new KinahChanged(f0.AddSeconds(sec), kina, true) { Via = "packets" }));
                    foreach (var sec in new[] { 0.5, 1.6, 3, 4, 5, 5.5, 6.3, 12.0, 14.5, 17.0, 21.0, 21.6, 22.9, 26.5, 28, 29.5, 31, 32, 33, 76.1 })
                        evs.Add((sec, new FightCounted(f0.AddSeconds(sec), false, false, "") { Via = "packets" }));
                    evs.Add((22.4, new ItemAcquired(f0.AddSeconds(22.4), items.IdOf("Refining Stone"), 1, false) { Via = "packets" }));
                    evs.Add((32.7, new ItemAcquired(f0.AddSeconds(32.7), items.IdOf("Sapphire Gemstone"), 1, false) { Via = "packets" }));
                    fe.SetZone("Destroyed Temple Site");
                    foreach (var (sec, ev) in evs.OrderBy(x => x.At)) { fnow = f0.AddSeconds(sec); fe.Apply(ev); }
                    fnow = f0.AddSeconds(82.8);
                    double temple = fe.ZoneSnapshot()["Destroyed Temple Site"].Active;
                    fe.SetZone("Ellun River Midstream");
                    fnow = f0.AddSeconds(120); fe.Apply(new XpGained(fnow, 5_000));
                    var fz = fe.ZoneSnapshot();
                    Check("the game's kills and their bound Kina run the farming clock; the gap after a zone's last line is that zone's",
                        $"{temple:0.0} {fe.MonsterKills} | {fz["Destroyed Temple Site"].Active:0.0} {fz.GetValueOrDefault("Ellun River Midstream")?.Active ?? 0:0.0} {fe.Active.TotalSeconds:0.0}",
                        "82.7 20 | 119.9 0.0 119.9");
                }
                // 0.10.79: the upload carries the Abyss's figures, in all and per zone, each only when there is any, so the profile
                // on the site can show them; a run out of the Abyss sends none of them
                ae.Apply(new CurrencyGained(at0.AddSeconds(12), "Rank Points", 120)); ae.Apply(new RankPointsLost(at0.AddSeconds(14), 30));
                ae.Apply(new FightCounted(at0.AddSeconds(15), true, false, "Asmodian")); ae.Apply(new FightCounted(at0.AddSeconds(16), false, false, "Krall"));
                ae.Apply(new FightCounted(at0.AddSeconds(17), false, false, "Krall")); ae.Apply(new FightCounted(at0.AddSeconds(18), true, true, "Asmodian"));
                var ap = RunPayload.Build(ae, new Settings(), "Abyss", "Abyss", "na_e", "", items);
                var apz = ap.zones.GetValueOrDefault("Chaotic Upper Reshanta");
                var apj = System.Text.Json.JsonSerializer.Serialize(RunPayload.Build(bw, new Settings(), "Open world", "Open world", "na_e", "", items));
                Check("the upload carries the Abyss's points, ranks, kills and deaths, by zone too; a run out of it none",
                    $"{ap.abyss_points} {ap.rank_points} {ap.rank_lost} {ap.pvp_kills} {ap.mob_kills} {ap.deaths} {ap.deaths_pvp} | {apz?.abyss_points} {apz?.rank_points} {apz?.rank_lost} {apz?.pvp_kills} {apz?.mob_kills} {apz?.deaths} | {(new[] { "abyss_points", "rank_points", "rank_lost", "pvp_kills", "mob_kills", "deaths" }.Any(apj.Contains) ? "some" : "none")}",
                    "400 120 30 1 2 1 1 | 400 120 30 1 2 1 | none");
            }
            {
                // Diamond Powder: x3 at mastery 20 (1 Gemstone), x30 at 45 (10); the panel's "(Novice Lv. 45)" says which was crafted
                PriceBook.SetBoard(new() { ["Diamond Gemstone"] = 1_500 });
                Check("Diamond Powder at Lv. 45 makes x30 for ten Gemstones, at Lv. 20 x3 for one",
                    $"{RecipeBook.YieldFor("Diamond Powder", 45)} {RecipeBook.CostPerTry("Diamond Powder", 30, out _, out _, out _)} | {RecipeBook.YieldFor("Diamond Powder", 20)} {RecipeBook.CostPerTry("Diamond Powder", 3, out _, out _, out _)} | level unread {RecipeBook.YieldFor("Diamond Powder", 0)?.ToString() ?? "unknown"}",
                    "30 15000 | 3 1500 | level unread unknown");
            }
            PriceBook.SetBoard(new());
        }

        Console.WriteLine("\nDaeva Pass, shops and purchases (2026-10-21 log):");
        {
            Check("pass, shop and reward titles", string.Join(" ", new[] { "Daeva Pass", "Pass Shop", "Daeva Pass Level Reward", "Trade Shop", "Quna Shop", "Highland Karnif", "Orichalcum", "Status" }.Select(x => TargetReader.IsRewardTitle(x) ? "R" : "-")), "R R R R R - - -");
            var tr = new TargetReader(); var rt = DateTime.UtcNow;
            tr.MarkReward(rt);
            Check("a reward screen stays open 3 s after its title", $"{tr.RewardOpen(rt.AddSeconds(2.9))} {tr.RewardOpen(rt.AddSeconds(5))}", "True False");
            var rp = new ChatParser(items); var re = new SessionEngine(items);
            void Batch(bool open, params string[] ls) { foreach (var (_, evs) in rp.ParseBatch(ls, DateTime.UtcNow)) foreach (var ev in evs) re.Apply(open ? rp.AsReward(ev) : ev); }
            Batch(true, "Acquired 5,000 Kina.", "Fine Odyle acquired.", "Odyle (Bound) acquired.");
            Check("in a reward screen: Kinah and items are rewards", $"farmed {re.Kinah:N0}, drops {re.Items.Count + re.ItemsBound.Count}, skipped {re.RewardsSkipped} lines ({re.KinahSkipped:N0} Kinah), farming {re.Active.TotalSeconds:0}s", "farmed 0, drops 0, skipped 3 lines (5,000 Kinah), farming 0s");
            Batch(false, "Acquired 200 Kina.", "Obtained 1 Karnif Soul Points.");
            Check("the kill 5 s later still counts", $"farmed {re.Kinah:N0}, kills {re.Kills}", "farmed 200, kills 1");
            var pp = new ChatParser(items); var pe = new SessionEngine(items);
            void Buy(params string[] ls) { foreach (var (_, evs) in pp.ParseBatch(ls, DateTime.UtcNow)) foreach (var ev in evs) pe.Apply(ev); }
            Buy("Acquired 300 Kina.", "Purchase complete.", "Fine Odyle acquired.");
            Buy("Odyle acquired.");
            Check("bought items, this read and the next, are not drops", $"drops {pe.Items.Values.Sum()}, skipped {pe.RewardsSkipped}, farmed {pe.Kinah}", "drops 0, skipped 2, farmed 300");
            Buy("Odyle acquired.");
            Check("the read after that counts again", $"drops {pe.Items.Values.Sum()}", "drops 1");
            Check("parse-test writes to a scratch log", CrashLog.Dir.Contains("parse-test") ? "scratch" : CrashLog.Dir, "scratch");
            // the panel over the game never takes focus, locked or not (2026-11-06: an unlocked Ticker, clicked, brought the tracker's
            // window up over the game); locked it is click-through as well, and either way it stays out of Alt+Tab
            string Ex(long ex) => $"{((ex & KinahLedger.Ui.Native.ExNoActivate) != 0 ? "noactivate" : "activates")} {((ex & KinahLedger.Ui.Native.ExTransparent) != 0 ? "through" : "clicks")} {((ex & KinahLedger.Ui.Native.ExToolWindow) != 0 ? "tool" : "alt-tab")}";
            Check("the panel's window style: locked", Ex(KinahLedger.Ui.Native.PanelExStyle(0, true)), "noactivate through tool");
            Check("...unlocked: draggable, still never focused", Ex(KinahLedger.Ui.Native.PanelExStyle(0, false)), "noactivate clicks tool");
            Check("...locking again from unlocked, and back", Ex(KinahLedger.Ui.Native.PanelExStyle(KinahLedger.Ui.Native.PanelExStyle(0, false), true)) + " | " + Ex(KinahLedger.Ui.Native.PanelExStyle(KinahLedger.Ui.Native.PanelExStyle(0, true), false)), "noactivate through tool | noactivate clicks tool");
            Check("not an enemy: a quest step", TargetReader.Match("Pass through the narrow gap") ?? "none", "none");
        }

        Console.WriteLine("\nLoot tables (which enemy can drop what):");
        {
            var keep = LootBook.Current;
            LootBook.Current = LootBook.FromJson("""
                {"tables": {
                  "Stonebeak": {"drops": [{"item": "Raw Leather", "chance": 0.2}, {"item": "Spiritstone", "chance": 0.0667}]},
                  "Hard Kalgolem": {"drops": [{"item": "Lesser Abyssal Manastone", "chance": 0.1}]}
                }}
                """);
            var lb = LootBook.Current;
            Check("leather from a Stonebeak, never from a rock", $"{lb.CanDrop("Stonebeak", "Raw Leather")} {lb.CanDrop("Hard Kalgolem", "Raw Leather")} {lb.CanDrop("Highland Karnif", "Raw Leather")?.ToString() ?? "unknown"}", "True False unknown");
            Check("who drops Raw Leather", string.Join(",", lb.SourcesOf("raw leather")), "Stonebeak");
            {
                // odds pool every enemy that can drop the item: two tables listing meat both count, a rock doesn't, an enemy with
                // no table counts once it dropped it; the listed chance is weighted by kills (100 × 5% + 50 × 20%) / 150 = 10%
                var mb = LootBook.FromJson("""
                    {"tables": {
                      "Coradon": {"drops": [{"item": "Fresh Raw Meat", "chance": 0.05}]},
                      "Karnif": {"drops": [{"item": "Fresh Raw Meat", "chance": 0.2}]},
                      "Hard Kalgolem": {"drops": [{"item": "Lesser Abyssal Manastone", "chance": 0.1}]}
                    }}
                    """);
                var (pk, pf, pl) = mb.Pool(new[] { ("Coradon", 100, false), ("Karnif", 50, true), ("Hard Kalgolem", 80, false), ("Tog", 30, true), ("Ursus", 40, false) }, "Fresh Raw Meat");
                Check("odds: every enemy that can drop it, pooled", $"{pk} kills from {string.Join(",", pf)}, listed {pl:0.###}", "180 kills from Coradon,Karnif,Tog, listed 0.1");
            }
            var le = new SessionEngine(items); var l0 = DateTime.UtcNow;
            le.SetZone("Eastern Altamia Highland");
            le.SetTarget("Stonebeak", l0); le.SetTarget("Hard Kalgolem", l0.AddSeconds(1));   // two on the player; the bar shows the rock last
            le.Apply(new KinahChanged(l0.AddSeconds(2), 400, false));
            le.Apply(new ItemAcquired(l0.AddSeconds(2), items.IdOf("Raw Leather"), 1, false));
            le.Apply(new ItemAcquired(l0.AddSeconds(2), items.IdOf("Lesser Abyssal Manastone"), 1, false));
            le.Apply(new ItemAcquired(l0.AddSeconds(2), items.IdOf("Spiritstone"), 1, false));
            string Got(string mob) => string.Join(",", le.MobSnapshot().Where(m => m.Name == mob).SelectMany(m => m.Drops.Select(d => items.NameOf(d.Key))).OrderBy(x => x));
            Check("the leather goes to the Stonebeak, the manastone stays with the rock", $"Stonebeak [{Got("Stonebeak")}] · Kalgolem [{Got("Hard Kalgolem")}]", "Stonebeak [Raw Leather,Spiritstone] · Kalgolem [Lesser Abyssal Manastone]");
            Check("moved and unplaced drops are counted", $"{le.ReassignedDrops} moved, {le.UnplacedDrops} unplaced, {le.Items.Values.Sum()} drops", "2 moved, 0 unplaced, 3 drops");
            le.SetTarget("Hard Kalgolem", l0.AddSeconds(30));
            le.Apply(new ItemAcquired(l0.AddSeconds(30), items.IdOf("Raw Leather"), 1, false));   // only the rock is near: nobody can have dropped it
            Check("a drop no enemy near can drop is a drop, credited to nobody", $"{le.UnplacedDrops} unplaced, Kalgolem [{Got("Hard Kalgolem")}], {le.Items.Values.Sum()} drops", "1 unplaced, Kalgolem [Lesser Abyssal Manastone], 4 drops");
            LootBook.Current = keep;
            // Enhance Stone is never a kill drop (it comes from expedition reward screens), though MetaBot lists it at 18% on 14 open-world tables
            Check("Enhance Stone is never a kill drop: not in the built-in table, CanDrop is not true",
                $"{keep.CanDrop("Cemetery Mutated Sura", "Enhance Stone", 0)?.ToString() ?? "unknown"}, in table {keep.TableOf("Cemetery Mutated Sura").Any(x => x.Item == "Enhance Stone")}, sources {keep.SourcesOf("Enhance Stone").Count}",
                "False, in table False, sources 0");
            // the tables built into the exe (data/loot-tables.json, every enemy on mobs.txt tried, 2026-10-21)
            Check("loot tables built in", keep.Knows("Highland Karnif") ? $"Highland Karnif: Raw Leather {keep.CanDrop("Highland Karnif", "Raw Leather")}, listed {keep.Find("Highland Karnif", "Raw Leather")?.Chance:0.####}" : "no (data/loot-tables.json missing)", "Highland Karnif: Raw Leather True, listed 0.0389");
        }

        Console.WriteLine("\nThe loot list beside the character, checked against the chat:");
        {
            LootPopup.Row K(long a) => new($"Kina x{a}", "Kina", a, 1, true);
            LootPopup.Row I(string n, int c = 1) => new($"{n} x{c}", n, 0, c, false);
            var x0 = DateTime.UtcNow;
            string Desc(List<GameEvent> evs) => evs.Count == 0 ? "nothing" : string.Join(", ", evs.Select(e => Describe(e, items)));

            var c1 = new LootCrossCheck(items);
            c1.Chat(new KinahChanged(x0, 404, false), x0);
            var a1 = c1.Popup(new() { K(404) }, x0.AddSeconds(0.5)).Concat(c1.Popup(new() { K(404) }, x0.AddSeconds(1))).Concat(c1.Popup(new(), x0.AddSeconds(6))).ToList();
            Check("a row the chat read is matched, nothing added", $"{Desc(a1)} · {c1.Matched} matched", "nothing · 1 matched");

            var c2 = new LootCrossCheck(items);
            var a2 = c2.Popup(new() { I("Raw Leather") }, x0).Concat(c2.Popup(new() { I("Raw Leather") }, x0.AddSeconds(0.7))).Concat(c2.Popup(new(), x0.AddSeconds(3.5))).Concat(c2.Popup(new(), x0.AddSeconds(5))).ToList();
            Check("a row the chat missed is added once, after the wait", Desc(a2), "Raw Leather ×1");

            var c3 = new LootCrossCheck(items);
            c3.Chat(new ItemAcquired(x0, items.IdOf("Raw Leather"), 1, false), x0);
            var a3 = new List<GameEvent>();
            a3.AddRange(c3.Popup(new() { I("Raw Leather") }, x0.AddSeconds(0.3)));
            a3.AddRange(c3.Popup(new() { I("Raw Leather") }, x0.AddSeconds(1.0)));
            a3.AddRange(c3.Popup(new() { I("Raw Leather"), I("Raw Leather") }, x0.AddSeconds(1.7)));
            a3.AddRange(c3.Popup(new() { I("Raw Leather"), I("Raw Leather") }, x0.AddSeconds(2.4)));
            a3.AddRange(c3.Popup(new(), x0.AddSeconds(8)));
            Check("two identical drops, the chat read one: the other is added", Desc(a3), "Raw Leather ×1");

            var c4 = new LootCrossCheck(items);
            c4.Popup(new() { K(483) }, x0); c4.Popup(new() { K(483) }, x0.AddSeconds(0.7));
            var a4 = c4.Popup(new(), x0.AddSeconds(5));
            bool skip = c4.Chat(new KinahChanged(x0.AddSeconds(6), 483, false), x0.AddSeconds(6));
            Check("the chat line for an added row comes late: skipped, counted once", $"{Desc(a4)} · late line skipped {skip}", "Kinah +483 · late line skipped True");

            var c5 = new LootCrossCheck(items);
            var a5 = new List<GameEvent>();
            a5.AddRange(c5.Popup(new() { K(250), K(1), I("Oracle") }, x0));                              // a Kinah amount seen once, a 1-Kina misread, a name plate
            a5.AddRange(c5.Popup(new() { K(1), I("Oracle") }, x0.AddSeconds(0.7)));
            a5.AddRange(c5.Popup(new() { K(1), I("Oracle") }, x0.AddSeconds(6)));
            Check("Kinah seen once, Kina under 10 and names off the item list never count", Desc(a5), "nothing");

            // a shop window where the list shows (the Festival Shop's "Radiant Odyle (Bound) x1" beside "Sold Out x1",
            // 2026-10-22 14:48), and any row that stays up longer than a loot row does: never loot
            var c14 = new LootCrossCheck(items);
            var a14 = new List<GameEvent>();
            for (int i = 0; i < 6; i++) a14.AddRange(c14.Popup(new() { I("Raw Leather"), I("Sold Out") }, x0.AddSeconds(i)));
            a14.AddRange(c14.Popup(new(), x0.AddSeconds(9)));
            var c15 = new LootCrossCheck(items);
            var a15 = new List<GameEvent>();
            for (int i = 0; i <= 8; i++) a15.AddRange(c15.Popup(new() { I("Raw Leather") }, x0.AddSeconds(i)));
            a15.AddRange(c15.Popup(new(), x0.AddSeconds(12)));
            Check("a shop window, and a row that stays up, are never loot", $"{Desc(a14)} · {Desc(a15)}", "nothing · nothing");

            // the chat misread the list's 463 as 460 (2026-10-22 11:02): the same pickup, not a second one
            var c10 = new LootCrossCheck(items);
            c10.Chat(new KinahChanged(x0, 460, false), x0);
            var a10 = c10.Popup(new() { K(463) }, x0.AddSeconds(0.5)).Concat(c10.Popup(new() { K(463) }, x0.AddSeconds(1.2))).Concat(c10.Popup(new(), x0.AddSeconds(7))).ToList();
            Check("a Kinah amount one digit off is the same pickup", Desc(a10), "nothing");

            // the chat counted one Kinah line twice; the list showed it once (2026-10-22 11:01, 352 Kina)
            var c11 = new LootCrossCheck(items);
            bool first = c11.Chat(new KinahChanged(x0, 352, false), x0);
            c11.Popup(new() { K(352) }, x0.AddSeconds(0.9));
            bool second = c11.Chat(new KinahChanged(x0.AddSeconds(1.1), 352, false), x0.AddSeconds(1.1));
            var c12 = new LootCrossCheck(items);
            c12.Chat(new KinahChanged(x0, 352, false), x0);
            c12.Popup(new() { K(352), K(352) }, x0.AddSeconds(0.9));
            bool twoKills = c12.Chat(new KinahChanged(x0.AddSeconds(1.1), 352, false), x0.AddSeconds(1.1));
            Check("the same amount read twice: skipped when the list showed it once, kept when twice", $"{first} {second} {twoKills}", "False True False");

            // the Kinah counter against the count: a gap that holds is judged once; the chat catching up closes it
            var bc = new BalanceCheck(); var b0 = x0;
            long g1 = bc.Observe(10_000, 0, b0);                          // the start
            long g2 = bc.Observe(10_400, 0, b0.AddSeconds(1));            // the counter moved first...
            long g3 = bc.Observe(10_400, 400, b0.AddSeconds(2));          // ...and the chat caught up: agreed
            long g4 = bc.Observe(10_863, 400, b0.AddSeconds(3));          // 463 the count lacks
            long g5 = bc.Observe(10_863, 400, b0.AddSeconds(6));
            long g6 = bc.Observe(10_863, 400, b0.AddSeconds(10));         // held over six seconds: judged
            Check("the Kinah counter against the count", $"{g1} {g2} {g3} {g4} {g5} {g6} · agreed {bc.Agreed}", "0 0 0 0 0 463 · agreed 1");
            // 2026-10-25: each bound Kina pickup (60,000, 70,000, 16,000) became an "under" of exactly its amount, and spends
            // were judged as "under" too; bound Kina is left out (or agrees as a counter that holds it), a fall is no verdict
            var bc2 = new BalanceCheck(); var bl2 = new List<string>(); bc2.Log = bl2.Add;
            bc2.Observe(50_000, 0, 0, b0);
            long h1 = bc2.Observe(50_300, 300, 60_000, b0.AddSeconds(3));     // 300 Kina and 60,000 bound counted, the counter rose 300
            long h2 = bc2.Observe(48_300, 300, 60_000, b0.AddSeconds(6));     // fell 2,000: a repair
            long h3 = bc2.Observe(48_300, 300, 60_000, b0.AddSeconds(20));    // nothing since
            long h4 = bc2.Observe(118_300, 300, 130_000, b0.AddSeconds(23));  // a counter holding bound Kina: rose by the 70,000 bound
            Check("...bound Kina left out, a fall is spending (no verdict), a counter with the bound in agrees too",
                $"{h1} {h2} {h3} {h4} · agreed {bc2.Agreed}, spent {bc2.Spent}, under {bc2.Under} · {bl2.Count(l => l.EndsWith(": agrees"))} {bl2.Count(l => l.Contains("fell 2,000"))}", "0 0 0 0 · agreed 2, spent 1, under 0 · 2 1");
            var c13 = new LootCrossCheck(items);
            c13.Popup(new() { K(463) }, x0); c13.Popup(new(), x0.AddSeconds(1)); c13.Popup(new(), x0.AddSeconds(5));
            Check("a Kinah row read once waits for the counter", $"{c13.TakeSingleKinah(463, x0.AddSeconds(10))} {c13.TakeSingleKinah(463, x0.AddSeconds(10))} {c13.TakeSingleKinah(500, x0.AddSeconds(10))}", "True False False");

            // the list misread a count (x14 for x1, 2026-10-22 14:26): with the chat's line, the same pickup; alone, read once, nothing
            var c16 = new LootCrossCheck(items);
            c16.Chat(new ItemAcquired(x0, items.IdOf("Orichalcum Ore"), 1, false), x0);
            var a16 = c16.Popup(new() { I("Orichalcum Ore", 14) }, x0.AddSeconds(1)).Concat(c16.Popup(new(), x0.AddSeconds(2))).Concat(c16.Popup(new(), x0.AddSeconds(7))).ToList();
            var c17 = new LootCrossCheck(items);
            var a17 = c17.Popup(new() { I("Orichalcum Ore", 14) }, x0).Concat(c17.Popup(new(), x0.AddSeconds(1))).Concat(c17.Popup(new(), x0.AddSeconds(7))).ToList();
            // a row that flickers out of a read or two and comes back is the same row (Ethereal Longsword, 2026-10-22 15:01)
            var c18 = new LootCrossCheck(items);
            c18.Popup(new() { I("Raw Leather") }, x0); c18.Popup(new(), x0.AddSeconds(0.7)); c18.Popup(new(), x0.AddSeconds(2.4));
            c18.Chat(new ItemAcquired(x0.AddSeconds(2.6), items.IdOf("Raw Leather"), 1, false), x0.AddSeconds(2.6));
            var a18 = c18.Popup(new() { I("Raw Leather") }, x0.AddSeconds(3)).Concat(c18.Popup(new(), x0.AddSeconds(4))).Concat(c18.Popup(new(), x0.AddSeconds(9))).ToList();
            Check("a misread count, and a row that flickers back", $"{Desc(a16)} · {Desc(a17)} · {Desc(a18)}", "nothing · nothing · nothing");

            // the loot list's Kinah row read without its amount is no item called "Kina" (0.8.2, 16:39)
            var c19 = new LootCrossCheck(items);
            var a19 = c19.Popup(new() { I("Kina") }, x0).Concat(c19.Popup(new(), x0.AddSeconds(1))).Concat(c19.Popup(new(), x0.AddSeconds(7))).ToList();
            Check("a Kina row without its amount is nothing", Desc(a19), "nothing");

            // multi-frame voting: three reads of one new line, one garbled; the reading most agree on is the one counted
            var vp = new ChatParser(items);
            var v1 = new ChatVoter(); var vt = x0; var vo = new List<string>();
            vo.AddRange(v1.Push(new[] { "Acquired 46&Kina." }, new[] { "Acquired 46&Kina." }, vt, vp.Meaning));
            vo.AddRange(v1.Push(Array.Empty<string>(), new[] { "Acquired 468 Kina." }, vt.AddSeconds(0.33), vp.Meaning));
            vo.AddRange(v1.Push(new[] { "You have acquired [Raw Leather]." }, new[] { "Acquired 468 Kina.", "You have acquired [Raw Leather]." }, vt.AddSeconds(0.66), vp.Meaning));
            vo.AddRange(v1.Flush(vp.Meaning));
            // a line that scrolled away after one read goes as read
            var v2 = new ChatVoter(); var vo2 = new List<string>();
            vo2.AddRange(v2.Push(new[] { "Acquired 352 Kina." }, new[] { "Acquired 352 Kina." }, vt, vp.Meaning));
            vo2.AddRange(v2.Push(new[] { "Acquired 18 Kina." }, new[] { "Acquired 18 Kina." }, vt.AddSeconds(0.33), vp.Meaning));
            // two Kinah lines that differ only in their digits are two pickups, never one line misread (16:53, 531 and 320)
            var v3 = new ChatVoter(); var vo3 = new List<string>();
            vo3.AddRange(v3.Push(new[] { "Acquired 320 Kina.", "Acquired 531 Kina." }, new[] { "Acquired 320 Kina.", "Acquired 531 Kina." }, vt, vp.Meaning));
            vo3.AddRange(v3.Push(Array.Empty<string>(), new[] { "Acquired 320 Kina.", "x" }, vt.AddSeconds(0.33), vp.Meaning));
            vo3.AddRange(v3.Flush(vp.Meaning));
            Check("votes: different amounts are different lines", string.Join(" | ", vo3), "Acquired 320 Kina. | Acquired 531 Kina.");
            // one digit apart is another pickup too (19:00: 486, 153, 386 all real; a read lost the last amount)
            var v4 = new ChatVoter(); var vo4 = new List<string>();
            vo4.AddRange(v4.Push(new[] { "Acquired 386 Kina." }, new[] { "Acquired 486 Kina.", "Acquired 153 Kina.", "Acquired 386 Kina." }, vt, vp.Meaning));
            vo4.AddRange(v4.Push(Array.Empty<string>(), new[] { "Acquired 486 Kina.", "Acquired 153 Kina.", "Kina." }, vt.AddSeconds(0.33), vp.Meaning));
            vo4.AddRange(v4.Push(Array.Empty<string>(), new[] { "Acquired 486 Kina." }, vt.AddSeconds(0.66), vp.Meaning));
            vo4.AddRange(v4.Flush(vp.Meaning));
            Check("votes: a digit apart is another pickup", string.Join(" | ", vo4), "Acquired 386 Kina.");
            Check("votes across reads", $"{vp.Meaning("Acquired 463 Kina.").Key} · {string.Join(" | ", vo)} · {string.Join(" | ", vo2)} · changed {v1.Changed}",
                "k:463 · Acquired 468 Kina. | You have acquired [Raw Leather]. · Acquired 352 Kina. · changed 1");
            // the loot list showing the same pickup: the line counts on its first read, the reading the list agrees with,
            // in order (2026-10-24); a line the list doesn't show still waits for its vote
            var v5 = new ChatVoter { Confirmed = l => vp.Meaning(l).Key == "k:343" };
            var vo5 = new List<string>();
            vo5.AddRange(v5.Push(new[] { "Acquired 343 Kina." }, new[] { "Acquired 343 Kina." }, vt, vp.Meaning));
            var first5 = string.Join(" | ", vo5);
            vo5.AddRange(v5.Push(new[] { "Acquired 18 Kina." }, new[] { "Acquired 343 Kina.", "Acquired 18 Kina." }, vt.AddSeconds(0.33), vp.Meaning));
            var second5 = string.Join(" | ", vo5);
            vo5.AddRange(v5.Flush(vp.Meaning));
            Check("votes: a line the loot list shows counts on its first read", $"[{first5}] [{second5}] fast {v5.Fast} latency {string.Join(",", v5.Latencies)}", "[Acquired 343 Kina.] [Acquired 343 Kina.] fast 1 latency 0");

            // reward-shots cleans itself: in-run pictures after a day, reward screens after a week, never other files
            var rs = TestTemp.Path("kl-rs-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(rs);
            void Pic(string n, double daysOld) { var f = Path.Combine(rs, n); File.WriteAllBytes(f, new byte[10]); File.SetLastWriteTime(f, DateTime.Now.AddDays(-daysOld)); }
            Pic("20261020-101010-Zone-in-run.jpg", 2); Pic("20261022-101010-Zone-in-run.jpg", 0.1);
            Pic("20261020-101010-Zone-Jump-Jump.jpg", 2); Pic("20261012-101010-Zone-Jump-Jump.jpg", 10); Pic("mine.jpg", 30);
            int rsGone = TrackerSession.PruneRewardShots(rs, DateTime.Now);
            var rsLeft = string.Join(" ", Directory.GetFiles(rs).Select(Path.GetFileName).OrderBy(n => n));
            Directory.Delete(rs, true);
            // too big: shop screens go first, then the frequent pictures; a run's end from today never goes (2026-10-23)
            var rs2 = TestTemp.Path("kl-rs-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(rs2);
            void Pic2(string n, double hoursOld) { var f = Path.Combine(rs2, n); File.WriteAllBytes(f, new byte[100]); File.SetLastWriteTime(f, DateTime.Now.AddHours(-hoursOld)); }
            Pic2("20261023-175637-Auldors-Sanctum-reward-table.jpg", 5); Pic2("20261023-180812-Hidden-Lugi-event-rewards.jpg", 4);
            Pic2("20261023-160003-Ellun-River-Midstream-Quna-Shop.jpg", 6); Pic2("20261023-171457-Deserter-Encampment-Trade-Shop.jpg", 5.5);
            Pic2("20261023-175617-Auldors-Sanctum-in-run.jpg", 5.2); Pic2("20261023-100159-Ellun-River-Midstream-Attendance-Rewards.jpg", 12);
            int rs2Gone = TrackerSession.PruneRewardShots(rs2, DateTime.Now, maxBytes: 300);
            var rs2Left = string.Join(" ", Directory.GetFiles(rs2).Select(Path.GetFileName).OrderBy(n => n));
            Directory.Delete(rs2, true);
            Check("reward-shots too big: shops first, then in-run; today's run ends stay", $"{rs2Gone} · {rs2Left}",
                "3 · 20261023-100159-Ellun-River-Midstream-Attendance-Rewards.jpg 20261023-175637-Auldors-Sanctum-reward-table.jpg 20261023-180812-Hidden-Lugi-event-rewards.jpg");
            // a craft queue: the loot list shows each result long after the window's last sign (16:52, 16 s and 40 s);
            // within the 60 s hold a recipe's item is a craft, after it a drop, and a drop before the window opened stays one
            var ce = new SessionEngine(items); var cw = x0;
            ce.SetCraftWindow(cw);
            ce.Apply(new ItemAcquired(cw.AddSeconds(-30), items.IdOf("Orichalcum Longsword"), 1, false));
            ce.Apply(new ItemAcquired(cw.AddSeconds(16), items.IdOf("Orichalcum Longsword"), 1, false));
            ce.Apply(new ItemAcquired(cw.AddSeconds(40), items.IdOf("Orichalcum Longsword"), 1, false));
            ce.Apply(new ItemAcquired(cw.AddSeconds(75), items.IdOf("Orichalcum Longsword"), 1, false));
            // event and expedition gear is bound: only materials carry a run's value (Steven, 2026-10-22)
            // a world boss's loot goes to the site as its own kind; a run in no known area and of no boss kind doesn't
            var wbRuns = new[] {
                new InstanceRun { Zone = "Saursus", Kind = InstanceLog.WorldBoss, Start = x0, LastLoot = x0.AddSeconds(20), Kills = 1, Items = { [items.IdOf("Refining Stone")] = 2 } },
                new InstanceRun { Zone = "Nowhere Known", Kind = "Event", Start = x0, LastLoot = x0.AddSeconds(20) } };
            var wbSent = InstanceRunPayload.From(wbRuns, id => id.ToString()) ?? new();
            Check("a world boss's loot is sent as its own kind", string.Join(" | ", wbSent.Select(r => $"{r.zone} {r.kind} {r.kills} kill {r.items.Values.Sum()} items")), "Saursus World Boss 1 kill 2 items");
            // the bound ones among a run's items go as their own list too (2026-11-04: they show on the site and never count as Kinah)
            var bdRun = new InstanceRun { Zone = "Ferocious Horn Den", Kind = "Expedition", Start = x0, LastLoot = x0.AddSeconds(20), Kinah = 800_000, Items = { [items.IdOf("Refining Stone")] = 2 }, BoundItems = { [items.IdOf("Refining Stone")] = 7, [items.IdOf("Silentium (Bound)")] = 14 } };
            var bdSent = InstanceRunPayload.From(new[] { bdRun }, id => items.NameOf(id)) ?? new();
            Check("a run's bound items are sent as items_bound beside items", string.Join(" | ", bdSent.Select(r => $"items {string.Join(",", r.items.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))} · bound {string.Join(",", (r.items_bound ?? new()).OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))}")),
                "items Refining Stone 9,Silentium (Bound) 14 · bound Refining Stone 7,Silentium (Bound) 14");
            Check("...and none when a run has no bound item", wbSent[0].items_bound == null ? "none" : "some", "none");
            Check("gear from the item list's groups", $"{items.IsGear(items.IdOf("Orichalcum Longsword"))} {items.IsGear(items.IdOf("Holy Spirit Helm"))} {items.IsGear(items.IdOf("Refining Stone"))} {items.IsGear(items.IdOf("Fine Odyle"))}", "True True False False");
            Check("crafting window: its tabs, alone or joined on one line", $"{TargetReader.IsCraftTab("Blacksmithing")} {TargetReader.IsCraftTab("Blacksmithing Armorsmithing Handicrafting")} {TargetReader.IsCraftTab("Cooking Pot")}", "True True False");
            {
                // the crafting panel's bar races, as read from Steven's two Life Serums on 2026-10-22: success, success, combo success
                var cpt = new CraftPanelTracker(); var cp0 = new DateTime(2026, 10, 22, 17, 0, 13);
                var races = new (double S, double F, bool C, bool Up)[] { (0, 0, false, true), (.32, .42, false, true), (.32, .70, false, true), (.99, .70, false, true), (1, .70, false, true),
                    (0, 0, false, false), (0, 0, false, true), (.71, .28, false, true), (1, .28, false, true), (1, .28, false, true),
                    (0, 0, true, true), (.32, .42, true, true), (1, .42, true, true), (1, .42, true, true), (0, 0, false, true), (.1, .98, false, true), (.1, .98, false, true) };
                var outs = races.Select((r, i) => cpt.Feed(cp0.AddSeconds(i), new CraftPanel.Sample(r.Up, r.S, r.F, r.C))).Where(o => o != null).Select(o => (o!.Ok ? "ok" : "fail") + (o.Combo ? "+combo" : ""));
                Check("crafting panel: one outcome per race, the full bar decides", string.Join(" ", outs), "ok ok ok+combo fail");
                // 2026-11-04 09:41:54, Steven's Artisan's Steamed Cypri: "fail (success bar 83%, fail bar 98%)", and it worked. The
                // loser stops just short of full while the winner is still climbing, so a race is scored once the bars stop
                // (or the panel goes, or the next race starts), by the bar that got full
                var ct = new CraftPanelTracker(); var ct0 = new DateTime(2026, 11, 4, 14, 41, 50, DateTimeKind.Utc);
                var close = new (double At, double S, double F, bool Up)[]
                {
                    (0, 0, 0, true), (2, .4, .5, true), (4, .83, .98, true), (4.5, 1, .98, true), (5, 1, .98, true),
                    (10, 0, 0, true), (12, .31, .98, true), (12.5, .31, .98, true),
                    (20, 0, 0, true), (22, .83, .98, true), (22.5, 0, 0, false),
                    (30, 0, 0, true), (32, .83, .98, true), (32.5, 1, .98, true), (33, 0, 0, true), (35, .2, 1, true), (35.5, .2, 1, true),
                };
                var closeOuts = close.Select(x => ct.Feed(ct0.AddSeconds(x.At), new CraftPanel.Sample(x.Up, x.S, x.F, false))).Select((o, i) => o == null ? null : $"{(o.Ok ? "ok" : "fail")}@{close[i].At}").Where(x => x != null);
                Check("crafting panel: a close race is scored once the bars stop, by the bar that got full (the fail bar at 98% can be the loser); a clear one at once", string.Join(" ", closeOuts), "ok@5 fail@12 fail@22.5 ok@33 fail@35");
                // 2026-11-06 12:40:29: the panel found with its queue's first craft already over, the success bar full ("1 / 3" as it came
                // up, "2 / 3" seven seconds later, no race seen: the craft counted as nothing). The bar full at first sight is kept as a
                // race that ran before the panel was found, once; a bar seen climbing from the first sight the same once full; after
                // both bars were seen empty, a quick fill is the flicker it always was, and a real race is scored as before
                string Seen(CraftPanelTracker tr, CraftPanelTracker.Outcome? o, double at) => o != null ? $"{(o.Ok ? "ok" : "fail")}@{at}" : tr.Dropped != null ? $"{(tr.Caught ? "caught" : "quick")}-{(tr.DroppedOk ? "ok" : "fail")}@{at}" : "";
                var cf = new CraftPanelTracker { MinSeconds = CraftPanelTracker.MinRaceSeconds }; cf.NewQueue(); var cf0 = new DateTime(2026, 11, 6, 17, 40, 29, DateTimeKind.Utc);
                var fullFirst = new (double At, double S, double F)[] { (0, 1, 0), (0.5, 1, 0), (1, 1, 0), (6, 0, 0), (8, .5, .2), (12, 1, .3), (12.5, 1, .3), (14, 0, 0), (15.5, 1, 0) };
                var fullOuts = fullFirst.Select(x => Seen(cf, cf.Feed(cf0.AddSeconds(x.At), new CraftPanel.Sample(true, x.S, x.F, false)), x.At)).Where(x => x.Length > 0);
                Check("crafting panel: a bar full at the queue's first sight is a race that ran before the panel was found, once; then races as before", string.Join(" ", fullOuts), "caught-ok@0 ok@12 quick-ok@15.5");
                var cc = new CraftPanelTracker { MinSeconds = CraftPanelTracker.MinRaceSeconds }; cc.NewQueue();
                var climbing = new (double At, double S, double F)[] { (0, .4, .1), (1, .8, .1), (1.5, 1, .1), (2, 1, .1), (5, 0, 0), (6, .3, 1), (6.5, .3, 1) };
                var climbOuts = climbing.Select(x => Seen(cc, cc.Feed(cf0.AddSeconds(x.At), new CraftPanel.Sample(true, x.S, x.F, false)), x.At)).Where(x => x.Length > 0);
                Check("...a bar climbing at first sight the same once full; a fail bar full at first sight is kept as a fail (never credited)", string.Join(" ", climbOuts), "caught-ok@1.5 quick-fail@6");
                Check("crafting panel: the recipe's item", CraftPanel.ItemOf("Life Serum (Bound) (Novice Lv. 1)"), "Life Serum (Bound)");
                // 2026-10-25 07:22:39: the close button read with the title on a great success
                Check("...with the close button's X after the level", $"{CraftPanel.ItemOf("Fine Durable Balaur Horn (Professional Lv. 30) X")} | {CraftPanel.ItemOf("Fine Durable Balaur Horn (Professional Lv. 30) ×")} | {CraftPanel.ItemOf("Orichalcum Ingot (Novice Lv. 25) ~")}", "Fine Durable Balaur Horn | Fine Durable Balaur Horn | Orichalcum Ingot");
                Check("...an X inside the name stays", CraftPanel.ItemOf("Skill Book X (Expert Lv. 12)"), "Skill Book X");
                // 2026-10-25 17:08: the title read garbled four ways went into the feed as four recipes ("Crafting in Br.egress*40")
                Check("crafting panel: a garbled title is the title, never the recipe",
                    string.Join(" ", new[] { "Crafting in Br.egress*40", "Crafting in Rr.egteß+a•", "C åfting in", "Cråfting in Progresö1:'/..4", "Crafting in Progress 1 / 2" }.Select(CraftPanel.IsTitleLine)), "True True True True True");
                Check("...a recipe line is never the title", $"{CraftPanel.IsTitleLine("Crafting Kit (Novice Lv. 3)")} {CraftPanel.IsTitleLine("Orichalcum Ingot (Novice Lv. 25)")} {CraftPanel.IsTitleLine("Life Serum (Bound)")}", "False False False");
                Check("...the recipe under a garbled title is read, with the queue", CraftPanel.Parse(new[] { "Cråfting in Progresö1:'/..4", "Life Serum (Bound) (Novice Lv. 1)" }) is { } cpp ? $"{cpp.Done}/{cpp.Of} {cpp.Recipe}" : "null", "1/4 Life Serum (Bound) (Novice Lv. 1)");
                Check("...a title alone names no recipe", CraftPanel.Parse(new[] { "C åfting in" })?.Recipe ?? "none", "none");
                // 2026-10-25 20:25: the title garbled past every title rule, the recipe line under it read every time
                Check("crafting panel: the line with the level is the recipe, under a title no rule knows",
                    $"{CraftPanel.Parse(new[] { "qaf€ihgfiwprcgté$s 1 m/:ål", "Wind Serum (Novice Lv- 10)" })?.Recipe} | {CraftPanel.Parse(new[] { "4 /z:iT,", "Wind Serum (Novice Lv. 10)" })?.Recipe} | {CraftPanel.Parse(new[] { "13 / Tl" })?.Recipe ?? "none"}",
                    "Wind Serum (Novice Lv- 10) | Wind Serum (Novice Lv. 10) | none");
                Check("...a recipe line read wrong is still one; the bars' labels aren't",
                    string.Join(" ", new[] { "Wind Serum (Novice Lv- 10)", "Wind Serum (Novice Lv. IO)", "Wihd Serum (Novite Lv. 10)", "(Novice Lv. 3)", "Orichalcum LonUFword (iNovice Lv. 3)", "Fail", "Success", "4 /z:iT,", "Aria" }.Select(CraftPanel.IsRecipeLine)),
                    "True True True True True False False False False");
                Check("...its item and level as read", $"{CraftPanel.ItemOf("Wind Serum (Novice Lv- 10)")} {CraftPanel.LevelOf("Wind Serum (Novice Lv- 10)")} | {CraftPanel.ItemOf("Wihd Serum (Novite Lv. 10)")}", "Wind Serum 10 | Wihd Serum");
                // 2026-10-27, Steven's Mana Potions: four rows for one recipe, each misread its own ("no one is gonna use it")
                var manaReads = new[] { "Mana Potion (Novice I-v-40)1 '", "Mana Potion (Novice I-v-40)1", "tvQewa Potion (Novice Lv.€40)l", "Mana Potion (Novice L-v. 40)", "Mana Potion (Novice 1v 40) ~", "Mana Potion (Novice |v.40)" };
                Check("crafting panel: \"Lv\" read as I-v and stray marks after the bracket go with the level",
                    string.Join(" | ", manaReads.Select(x => $"{CraftPanel.ItemOf(x)} {CraftPanel.LevelOf(x)} {CraftPanel.IsRecipeLine(x)}")),
                    "Mana Potion 40 True | Mana Potion 40 True | tvQewa Potion 40 True | Mana Potion 40 True | Mana Potion 40 True | Mana Potion 40 True");
                Check("...and none of them is the title", string.Join(" ", manaReads.Select(CraftPanel.IsTitleLine)), "False False False False False False");
                // 2026-10-26 (0.8.40): the panel cuts a long title with an ellipsis, inside the level's bracket or before it, and
                // the reader drops the rest; every form below was filed as a recipe of its own ("Splendent Orichalcum Longsword
                // (Novice Lv...", "Expert's Orichalcum Longsword (Novice Lv. 1"), with no price, no profit and no icon
                Check("crafting panel: a title cut short loses its cut level bracket and its ellipsis",
                    string.Join(" | ", new[] { "Splendent Orichalcum Longsword (Novice Lv...", "Expert's Orichalcum Longsword (Novice Lv. 1", "Expert's Orichalcum Longsword (Novice Lv. 1..",
                        "Artisan's Orichalcum Longsword (Novice Lv....", "Artisan's Orichalcum Longsword (Novice Lv", "Superior Wind Serum (Professional Lv.", "Superior Wind Serum (Professional Lv-",
                        "Orichalcum Longsword (Novice L", "Orichalcum Longsword (Nov…", "Orichalcum Longsword (", "Orichalcum Longsword (Novice Lv. 3 X", "Splendent Orichalcum Long…", "Orichalcum Longsword..." }.Select(x => CraftPanel.ItemOf(x))),
                    "Splendent Orichalcum Longsword | Expert's Orichalcum Longsword | Expert's Orichalcum Longsword | Artisan's Orichalcum Longsword | Artisan's Orichalcum Longsword | Superior Wind Serum | Superior Wind Serum | "
                    + "Orichalcum Longsword | Orichalcum Longsword | Orichalcum Longsword | Orichalcum Longsword | Splendent Orichalcum Long | Orichalcum Longsword");
                Check("...a recipe named with a bracket keeps it; one cut inside its own bracket keeps what was read",
                    string.Join(" | ", new[] { "Life Serum (Bound) (Novice Lv...", "Life Serum (Bound) (Novice Lv. 1", "Life Serum (Bound) (Nov…", "Life Serum (Bou…", "Life Serum (Bound)" }.Select(x => CraftPanel.ItemOf(x))),
                    "Life Serum (Bound) | Life Serum (Bound) | Life Serum (Bound) | Life Serum (Bou | Life Serum (Bound)");
                Check("...the level from a cut bracket when its digits survived, else none",
                    string.Join(" ", new[] { "Expert's Orichalcum Longsword (Novice Lv. 1", "Expert's Orichalcum Longsword (Novice Lv. 1..", "Splendent Orichalcum Longsword (Novice Lv...", "Superior Wind Serum (Professional Lv.", "Orichalcum Ingot (Novice Lv- 25" }.Select(CraftPanel.LevelOf)),
                    "1 1 0 0 25");
                Check("...a cut recipe line is still the recipe line, never the title",
                    $"{CraftPanel.IsRecipeLine("Splendent Orichalcum Longsword (Novice Lv...")} {CraftPanel.IsTitleLine("Splendent Orichalcum Longsword (Novice Lv...")} {CraftPanel.Parse(new[] { "Crafting in Progress 4 / 10", "Splendent Orichalcum Longsword (Novice Lv..." })?.Recipe}",
                    "True False Splendent Orichalcum Longsword (Novice Lv...");
                // ...and settled against the recipe book: the recipe named whole before the cut; the upgrade the recipe being
                // crafted rolls for (the blue combo panel names it) is that recipe; one recipe starting with what was read;
                // between several, the one being crafted, else the one the loot list or chat showed made, else kept as read
                string Settled(string read, string crafting = "", params string[] made) { var st = CraftPanel.Settle(read, crafting, made); return $"{st.Recipe} {st.Level}"; }
                Check("crafting panel: a cut title settled against the recipe book",
                    string.Join(" | ", Settled("Splendent Orichalcum Longsword (Novice Lv...", "Orichalcum Longsword"), Settled("Expert's Orichalcum Longsword (Novice Lv. 1"), Settled("Expert's Orichalcum Longsword (Novice Lv. 1..", "Orichalcum Longsword"),
                        Settled("Artisan's Orichalcum Long…"), Settled("Life Serum (Bou…"), Settled("Life Serum (Bound) (Novice Lv..."), Settled("Orichalcum Ingot (Novice Lv. 2"), Settled("Orichalcum Ingot (Novice Lv. 1"), Settled("Wind Serum (Novice Lv- 10)", "Orichalcum Longsword")),
                    "Orichalcum Longsword 0 | Expert's Orichalcum Longsword 15 | Expert's Orichalcum Longsword 15 | Artisan's Orichalcum Longsword 0 | Life Serum (Bound) 0 | Life Serum (Bound) 0 | Orichalcum Ingot 25 | Orichalcum Ingot 1 | Wind Serum 10");
                Check("...several recipes start with it: the one being crafted, the one shown made, else kept as read with the count",
                    $"{Settled("Splendent White Dragon Lord G…", "Splendent White Dragon Lord Greaves")} | {Settled("Splendent White Dragon Lord G…", "", "Orichalcum Ore", "Splendent White Dragon Lord Guard")} | {Settled("Splendent White Dragon Lord G…")} | {CraftPanel.Settle("Splendent White Dragon Lord G…", "").Note}",
                    "Splendent White Dragon Lord Greaves 0 | Splendent White Dragon Lord Guard 0 | Splendent White Dragon Lord G 0 | recipe cut by the panel, 4 candidates: kept as read");
                Check("crafting panel: a name read wrong is the recipe being crafted, or the one the loot list showed made, at its level",
                    string.Join(" | ", Settled("tvQewa Potion (Novice Lv.€40)l", "Mana Potion"), Settled("tvQewa Potion (Novice Lv.€40)l", "", "Odyle", "Mana Potion"), Settled("Mana Potion (Novice I-v-40)1 '", "Mana Potion"),
                        Settled("Mana Potion (Novice I-v-40)1"), Settled("Wihd Serum (Novite Lv. 10)"), Settled("Mama Potion (Novice Lv. 40)")),
                    "Mana Potion 40 | Mana Potion 40 | Mana Potion 40 | Mana Potion 40 | Wind Serum 10 | Mana Potion 40");
                Check("...never another level, a stranger name, or a recipe the book has",
                    string.Join(" | ", Settled("tvQewa Potion (Novice Lv. 60)", "Mana Potion"), Settled("tvQewa Potion", ""), Settled("Qwzx Blade (Novice Lv. 3)", "Orichalcum Longsword"), Settled("Superior Healing Potion (Novice Lv. 60)", "Mana Potion"), Settled("Greater Elixir Flask (Novice Lv. 40)", "Mana Potion")),
                    "tvQewa Potion 60 | tvQewa Potion 0 | Qwzx Blade 3 | Superior Healing Potion 60 | Greater Elixir Flask 40");
                Check("...no recipe starts with it and it is no upgrade of the one being crafted: kept as read, never dropped",
                    $"{Settled("Splendent Orichalcum Longsword (Novice Lv...")} | {Settled("Qwzx Blade (Novice Lv...", "Orichalcum Longsword")}", "Splendent Orichalcum Longsword 0 | Qwzx Blade 0");
                {
                    // the combo roll after a craft, filed under the name the blue panel shows (the upgrade's), is that craft's roll
                    var ce2 = new SessionEngine(items); var cu0 = DateTime.UtcNow;
                    ce2.CraftPanelSeen("Orichalcum Longsword", cu0);
                    ce2.Apply(new CraftResult(cu0, "Orichalcum Longsword", true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                    ce2.CraftPanelSeen("Splendent Orichalcum Longsword", cu0.AddSeconds(4));
                    ce2.Apply(new CraftResult(cu0.AddSeconds(5), "Splendent Orichalcum Longsword", true, Combo: true) { Via = SessionEngine.CraftPanelVia });
                    ce2.Apply(new CraftResult(cu0.AddSeconds(12), "Orichalcum Longsword", false) { Via = SessionEngine.CraftPanelVia });
                    Check("crafting: a combo roll named by the recipe's upgrade is the roll for the craft before it",
                        string.Join(" | ", ce2.CraftSnapshot().Select(r => $"{r.Name} {r.Ok}/{r.Attempts} up {r.Upgraded}/{r.Upgraded + r.NotUpgraded} made {string.Join(",", r.Made.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key + " x" + m.Value))}")),
                        "Orichalcum Longsword 1/2 up 1/1 made Splendent Orichalcum Longsword x1");
                }
                // the panel counts the tries; what the loot list shows meanwhile is their output, never a drop; chat craft lines are left out
                var pe = new SessionEngine(items); var pt = DateTime.UtcNow;
                var serum = items.IdOf("Life Serum (Bound)"); var other = items.IdOf("Orichalcum Ore");
                pe.CraftPanelSeen("Life Serum (Bound)", pt);
                pe.Apply(new CraftResult(pt, "Life Serum (Bound)", true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                pe.Apply(new ItemAcquired(pt.AddSeconds(1), serum, 1, true) { Via = "loot list" });
                pe.Apply(new CraftResult(pt.AddSeconds(7), "Life Serum (Bound)", true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                pe.Apply(new CraftResult(pt.AddSeconds(14), "Life Serum (Bound)", true, Combo: true) { Via = SessionEngine.CraftPanelVia });
                pe.Apply(new ItemAcquired(pt.AddSeconds(15), other, 2, false) { Via = "loot list" });
                pe.Apply(new CraftResult(pt.AddSeconds(16), "Crafting failed.", false) { Via = "chat" });
                var pr = pe.CraftSnapshot();
                Check("crafting panel: tries, combo and output (the recipe's yield), the ore a drop", string.Join(" | ", pr.Select(r => $"{r.Name} {r.Ok}/{r.Attempts} up {r.Upgraded}/{r.Upgraded + r.NotUpgraded} made {string.Join(",", r.Made.Select(m => m.Key + " x" + m.Value))}")) + $" · drops {pe.Items.Count + pe.ItemsBound.Count}",
                    "Life Serum (Bound) 2/2 up 1/1 made Life Serum (Bound) x3 · drops 1");
                {
                    // a won combo on a recipe with no upgrade item makes the craft twice over (Steven, 2026-11-03: an Artisan's Steamed
                    // Cypri combo made 2, counted as 1); a lost one makes nothing more; a gear recipe's combo is still its upgrade
                    var cx = new SessionEngine(items); var cx0 = DateTime.UtcNow;
                    void Cook(string recipe, bool ok, bool combo, int s) { cx.CraftPanelSeen(recipe, cx0.AddSeconds(s)); cx.Apply(new CraftResult(cx0.AddSeconds(s), recipe, ok, Combo: combo) { Via = SessionEngine.CraftPanelVia, Makes = combo ? null : 1 }); }
                    Cook("Artisan's Steamed Cypri", true, false, 0); Cook("Artisan's Steamed Cypri", true, true, 6);
                    Cook("Artisan's Steamed Cypri", true, false, 14); Cook("Artisan's Steamed Cypri", false, true, 20);
                    Cook("Artisan's Steamed Cypri", false, false, 28);
                    // a "roll" read after a fail credits nothing (a fail can't roll; 2026-11-03 the Cypri card said 2 won of 1 that worked)
                    Cook("Artisan's Steamed Cypri", true, true, 31);
                    Cook("Mana Potion", true, false, 40); Cook("Mana Potion", true, true, 46);
                    // a craft the queue's count jumped past (its race unseen) is counted as nothing, and said
                    cx.Apply(new CraftResult(cx0.AddSeconds(60), "Mana Potion", true) { Via = SessionEngine.CraftPanelVia, Makes = 1, Unseen = 2 });
                    // gear the book has no upgrade for: a won combo is a won roll, what it made isn't known, nothing more is credited
                    Cook("Chaser Bracelet", true, false, 70); Cook("Chaser Bracelet", true, true, 76);
                    Check("crafting: a won combo on a dish or potion makes two of it; a roll after a fail, nothing; gear with no known upgrade, nothing more",
                        string.Join(" | ", cx.CraftSnapshot().Select(r => $"{r.Name} {r.Ok}/{r.Attempts} up {r.Upgraded}/{r.Upgraded + r.NotUpgraded} made {string.Join(",", r.Made.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key + " x" + m.Value))}{(r.Unseen > 0 ? $" unseen {r.Unseen}" : "")}")),
                        "Artisan's Steamed Cypri 2/3 up 1/2 made Artisan's Steamed Cypri x3 | Mana Potion 2/2 up 1/1 made Mana Potion x3 unseen 2 | Chaser Bracelet 1/1 up 1/1 made Chaser Bracelet x1");
                    Check("recipe book: a combo's outcome by recipe", string.Join(" | ", new[] { "Artisan's Steamed Cypri", "Mana Potion", "Orichalcum Ingot", "Orichalcum Longsword", "Dark Dragon Lord Orb", "Splendent Dark Dragon Lord Orb", "Chaser Bracelet", "Sapphire Powder" }
                        .Select(n => $"{n}: {(RecipeBook.ForOutput(n)?.Upgrade?.Item ?? (Session.CraftLedger.DoublesOnCombo(n) ? "x2" : "?"))}")),
                        "Artisan's Steamed Cypri: x2 | Mana Potion: x2 | Orichalcum Ingot: x2 | Orichalcum Longsword: Splendent Orichalcum Longsword | Dark Dragon Lord Orb: Splendent Dark Dragon Lord Orb | Splendent Dark Dragon Lord Orb: ? | Chaser Bracelet: ? | Sapphire Powder: x2");
                    // Steven, 2026-11-08: a won combo on Intermediate Soulstone made a Superior Soulstone (the panel's title read
                    // "Superior Soulstone (Novice Lv. 25)" for the roll), manastones the same; the tracker had made it two Intermediate.
                    // A serum with a Superior recipe of its own still doubles (Wind Serum, 2026-10-25).
                    Check("recipe book: a manastone or soulstone combo goes up a grade, Abyssal ones too; a serum still doubles",
                        string.Join(" | ", new[] { "Intermediate Soulstone", "Intermediate Manastone", "Intermediate Abyssal Soulstone", "Intermediate Abyssal Manastone", "Wind Serum", "Life Serum (Bound)" }
                            .Select(n => $"{n}: {(RecipeBook.ForOutput(n)?.Upgrade?.Item ?? (Session.CraftLedger.DoublesOnCombo(n) ? "x2" : "?"))}")),
                        "Intermediate Soulstone: Superior Soulstone | Intermediate Manastone: Superior Manastone | Intermediate Abyssal Soulstone: Superior Abyssal Soulstone | Intermediate Abyssal Manastone: Superior Abyssal Manastone | Wind Serum: x2 | Life Serum (Bound): x2");
                    // 17:32:40 to 17:32:51 in Steven's reads.log: a success, the title naming Superior Soulstone, the won roll
                    var se = new SessionEngine(items); var s0 = DateTime.UtcNow;
                    const string ims = "Intermediate Soulstone";
                    se.CraftPanelSeen(ims, s0);
                    se.Apply(new CraftResult(s0, ims, false) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                    se.Apply(new CraftResult(s0.AddSeconds(7), ims, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                    se.Apply(new CraftResult(s0.AddSeconds(16), ims, true, Combo: true) { Via = SessionEngine.CraftPanelVia });
                    se.Apply(new CraftResult(s0.AddSeconds(23), ims, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                    se.Apply(new CraftResult(s0.AddSeconds(30), ims, true, Combo: true) { Via = SessionEngine.CraftPanelVia });
                    se.Apply(new CraftResult(s0.AddSeconds(37), ims, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                    var sr = se.CraftSnapshot().First(x => x.Name == ims);
                    Check("crafting: a won Intermediate Soulstone combo makes one Superior Soulstone, not two Intermediate; the title naming it is the roll's",
                        $"{sr.Ok}/{sr.Attempts} up {sr.Upgraded}/{sr.Upgraded + sr.NotUpgraded} made " + string.Join(", ", sr.Made.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key} x{m.Value}"))
                            + $" · {CraftPanel.NamesUpgrade("Superior Soulstone (Novice Lv. 25)", ims)} {CraftPanel.NamesUpgrade("Intermediate Soulstone (Novice Lv. 25)", ims)} {CraftPanel.NamesUpgrade("Superior Manastone (Novice Lv. 20)", "Intermediate Manastone")} {CraftPanel.NamesUpgrade("Superior Wind Serum (Novice Lv. 55)", "Wind Serum")}",
                        "3/4 up 2/2 made Intermediate Soulstone x1, Superior Soulstone x2 · True False True False");
                }
                // 2026-10-25: a won upgrade roll (the blue combo race after a craft) makes the recipe's upgrade, not its base item;
                // the loot list naming the upgrade right after a craft says the same when the blue race was missed. Neither is a drop.
                var ue = new SessionEngine(items); var ut = DateTime.UtcNow;
                const string bow = "Artisan's Asvata Bow", bowUp = "Artisan's Splendent Asvata Bow";
                ue.CraftPanelSeen(bow, ut);
                ue.Apply(new CraftResult(ut, bow, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                ue.Apply(new CraftResult(ut.AddSeconds(5), bow, true, Combo: true) { Via = SessionEngine.CraftPanelVia });
                ue.Apply(new ItemAcquired(ut.AddSeconds(6), items.IdOf(bowUp), 1, true) { Via = "loot list" });
                ue.Apply(new CraftResult(ut.AddSeconds(20), bow, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                ue.Apply(new CraftResult(ut.AddSeconds(25), bow, false, Combo: true) { Via = SessionEngine.CraftPanelVia });
                ue.Apply(new ItemAcquired(ut.AddSeconds(26), items.IdOf(bow), 1, true) { Via = "loot list" });
                ue.Apply(new CraftResult(ut.AddSeconds(40), bow, true) { Via = SessionEngine.CraftPanelVia, Makes = 1 });
                ue.Apply(new ItemAcquired(ut.AddSeconds(41), items.IdOf(bowUp), 1, true) { Via = "loot list" });
                ue.Apply(new ItemAcquired(ut.AddSeconds(42), items.IdOf(bowUp), 1, true) { Via = "loot list" });   // a second read of the same row renames nothing twice
                var ur = ue.CraftSnapshot().First(x => x.Name == bow);
                Check("crafting panel: a won upgrade roll makes the upgrade, a lost one the base item, the loot list naming the upgrade too; none a drop",
                    $"{ur.Ok}/{ur.Attempts} up {ur.Upgraded}/{ur.Upgraded + ur.NotUpgraded} made " + string.Join(", ", ur.Made.OrderByDescending(m => m.Value).ThenBy(m => m.Key).Select(m => $"{m.Key} x{m.Value}")) + $" · drops {ue.ItemRows().Count}",
                    $"3/3 up 1/2 made {bowUp} x2, {bow} x1 · drops 0");
                // Steven's 2026-10-23 21:17 to 21:23 crafts, as 0.8.22 read them: the panel's races are the crafts; the loot list's
                // rows (one of them the panel's own title read as a Cloak) and the chat's item lines never reach crafting
                var gs2 = new TrackerSession(null, new Settings(), items, "Test"); var g0 = new DateTime(2026, 10, 24, 1, 17, 50, DateTimeKind.Utc);
                gs2.Engine.SetZone("Dawn Legion Base"); gs2.ZoneView.SetZone("Dawn Legion Base");
                gs2.ProcessChat(new List<string> { "[x] a" }, g0);
                const string sword = "Expert's Orichalcum Longsword", ingotN = "Orichalcum Ingot";
                gs2.PanelUp(sword, g0.AddSeconds(1));
                gs2.ProcessList(new List<(int, string)> { (0, "Expert's Orichalcum Cloak x1") }, g0.AddSeconds(3.3));
                gs2.ProcessList(new List<(int, string)> { (0, "Expert's Orichalcum Cloak x1") }, g0.AddSeconds(7.6));
                gs2.PanelRace(sword, true, false, g0.AddSeconds(12));
                gs2.ProcessList(new List<(int, string)> { (0, "Expert's Orichalcum Longsword x1") }, g0.AddSeconds(17.6));
                gs2.ProcessList(new List<(int, string)> { (0, "Expert's Orichalcum Longsword x1") }, g0.AddSeconds(21.8));
                gs2.ProcessChat(new List<string> { "[x] a", "Expert's Orichalcum Longsword acquired." }, g0.AddSeconds(24.9));
                // the Ingots: two races, four loot-list rows of x10 and a chat line (0.8.22 showed 2 tries, made x31)
                var i0 = g0.AddMinutes(3).AddSeconds(43);
                for (int k = 0; k <= 34; k += 4) gs2.PanelUp(ingotN, i0.AddSeconds(k));   // the panel on screen between the races
                gs2.PanelRace(ingotN, true, false, i0, level: 25);
                gs2.ProcessList(new List<(int, string)> { (0, "Orichalcum Ingot x10") }, i0.AddSeconds(2));
                gs2.PanelRace(ingotN, true, false, i0.AddSeconds(34), level: 25);
                foreach (var dt in new[] { 27, 37, 46 }) gs2.ProcessList(new List<(int, string)> { (0, "Orichalcum Ingot x10") }, i0.AddSeconds(dt));
                gs2.ProcessChat(new List<string> { "[x] a", "Expert's Orichalcum Longsword acquired.", "Orichalcum Ingot acquired." }, i0.AddSeconds(46.5));
                var cv = gs2.CraftView;
                Check("crafting from the panel only: one Longsword, two Ingots at the recipe's yield, no Cloak",
                    string.Join(" | ", cv.CraftSnapshot().OrderBy(r => r.Name).Select(r => $"{r.Name} {r.Ok}/{r.Attempts} made x{r.Made.Values.Sum()}")),
                    $"{sword} 1/1 made x1 | {ingotN} 2/2 made x20");
                // the Ingot's two recipes (Steven, 2026-10-23: "theres a 1 craft one and a 10 craft recipe"): the panel's level
                // says which; with no level read the output is "?", never an assumed x1
                Check("recipe variants by the panel's level: Lv. 25 makes 10, Lv. 1 makes 1, no level unknown",
                    $"{CraftPanel.LevelOf("Orichalcum Ingot (Novice Lv. 25)")} {RecipeBook.YieldFor(ingotN, 25)} {RecipeBook.YieldFor(ingotN, 1)} {RecipeBook.YieldFor(ingotN, 0)?.ToString() ?? "?"} {RecipeBook.YieldFor("Sapphire Powder", 0)?.ToString() ?? "?"}",
                    "25 10 1 ? ?");
                var vs2 = new TrackerSession(null, new Settings(), items, "Test"); var w0 = DateTime.UtcNow;
                vs2.PanelRace(ingotN, true, false, w0, level: 1); vs2.PanelRace(ingotN, true, false, w0.AddSeconds(6));
                var vr2 = vs2.CraftView.CraftSnapshot().Single();
                Check("...one Lv. 1 success and one with no level: x1 made, one unknown", $"{vr2.Ok} x{vr2.Made.Values.Sum()} ? {vr2.MadeUnknown}", "2 x1 ? 1");
                // the gate: no pickup ever lands in crafting, and the crafts' output and the misread Cloak are no drops either
                string Held(SessionEngine en) => string.Join(",", en.Items.Concat(en.ItemsBound).Where(kv => kv.Value > 0).Select(kv => items.NameOf(kv.Key)).OrderBy(x => x));
                Check("gate: crafting holds no pickup, and no craft output or Cloak is a drop", $"craft view [{Held(cv)}] · drops [{Held(gs2.Engine)}]", "craft view [] · drops []");
                Check("crafting panel: gone a while, a pickup is a drop again", $"{pe.CraftPanelActive(pt.AddSeconds(31))}", "False");
            }
            {
                // one queue, one recipe, for every recipe in the book (Steven, 2026-10-28: "make sure crafting is fixed for all
                // crafting not just a specific craft it shouldnt happen every time i try a new recipe"). Before 0.8.52 each craft
                // went under the panel's latest read, so a new recipe's first read, garbled ("tvQewa Potion" for Mana Potion,
                // 2026-10-27), was a row of its own until the next clean read. Here one session crafts every recipe in the book,
                // one queue after another (each the recipe before's neighbour in the book), and every queue opens on a read
                // whose first word is junk.
                static string Junk(string word, int seed)
                {
                    const string table = "tvQewazxqjkgh";
                    var sb = new System.Text.StringBuilder();
                    for (int qi = 0; qi < Math.Max(4, word.Length + 1); qi++) sb.Append(table[(seed + qi * 7 + (qi < word.Length ? word[qi] : 3)) % table.Length]);
                    return sb.ToString();
                }
                string[] lvs = { "I-v-", "L-v. ", "1v ", "|v.", "Lv.€", "Lv- ", "Lv. " };
                string[] tails = { "1 '", "1", "l", " ~", "", " X" };
                // the first word turned to junk, "Lv" misread, stray marks after the bracket: no name the book has
                string JunkRead(string name, int level, int seed)
                {
                    var w = name.Split(' ');
                    w[0] = Junk(w[0], seed);
                    return $"{string.Join(" ", w)} (Novice {lvs[seed % lvs.Length]}{level}){tails[seed % tails.Length]}";
                }
                // the name read right, "Lv" and what follows the bracket misread as 0.8.51 cleans them
                string CleanRead(string name, int level, int seed) => $"{name} (Novice {lvs[(seed + 3) % lvs.Length]}{level}){tails[(seed + 2) % tails.Length]}";
                var pairs = RecipeBook.Outputs.OrderBy(x => x, StringComparer.Ordinal)
                    .SelectMany(x => (RecipeBook.MasteriesOf(x) is { Count: > 0 } ms ? ms : new List<int> { 1 }).Select(l => (Name: x, Level: l))).ToList();
                string Wrong(SessionEngine view, Dictionary<string, (int Ok, int Fail)> want)
                {
                    var got = view.CraftSnapshot().ToDictionary(r => r.Name, r => (r.Ok, r.Fail), StringComparer.OrdinalIgnoreCase);
                    var bad = new List<string>();
                    foreach (var (n, w) in want)
                        if (!got.TryGetValue(n, out var g) || g != w) bad.Add($"{n} {(got.TryGetValue(n, out var g2) ? $"{g2.Ok}/{g2.Fail}" : "missing")} (want {w.Ok}/{w.Fail})");
                    foreach (var (n, g) in got) if (!want.ContainsKey(n)) bad.Add($"\"{n}\" {g.Ok}/{g.Fail} (no queue crafted it)");
                    return bad.Count == 0 ? "none" : $"{bad.Count}: " + string.Join("; ", bad.Take(6));
                }
                void Away(TrackerSession s, DateTime from, int passes) { for (int qi = 0; qi < passes; qi++) s.PanelLook(from.AddSeconds(qi * 0.4), false, false, null); }
                var want = new Dictionary<string, (int Ok, int Fail)>(StringComparer.OrdinalIgnoreCase);
                var cq = new TrackerSession(null, new Settings(), items, "Test"); cq.Engine.SetZone("Dawn Legion Base"); cq.ZoneView.SetZone("Dawn Legion Base");
                var cq0 = new DateTime(2026, 10, 28, 1, 0, 0, DateTimeKind.Utc);
                for (int qk = 0; qk < pairs.Count; qk++)
                {
                    var (x, lv) = pairs[qk]; var tk = cq0.AddSeconds(qk * 30);
                    cq.PanelLook(tk, true, false, new[] { "Crafting in Progress 1 / 3", JunkRead(x, lv, qk) });
                    cq.PanelBars(tk.AddSeconds(3), true, false);
                    Away(cq, tk.AddSeconds(3.4), 2);
                    cq.PanelLook(tk.AddSeconds(4.2), true, false, new[] { "Crafting in Progress 2 / 3", CleanRead(x, lv, qk) });
                    cq.PanelBars(tk.AddSeconds(8), true, false);
                    Away(cq, tk.AddSeconds(8.4), 2);
                    cq.PanelLook(tk.AddSeconds(9.2), true, false, new[] { "3 / 3", JunkRead(x, lv, qk + 5) });
                    cq.PanelBars(tk.AddSeconds(13), false, false);
                    Away(cq, tk.AddSeconds(13.4), 14);   // the queue is over
                    var w = want.GetValueOrDefault(x); want[x] = (w.Ok + 2, w.Fail + 1);
                }
                Check($"crafting: every recipe in the book ({pairs.Count} recipes, {want.Count} items) opens its queue on a junk read; its crafts wait and go under it, none under a misread or a neighbour",
                    $"book loaded {want.Count >= 300 && want.Count == RecipeBook.Outputs.Count()} · crafting view wrong: {Wrong(cq.CraftView, want)} · count wrong: {Wrong(cq.Engine, want)}",
                    "book loaded True · crafting view wrong: none · count wrong: none");

                // the same, with the title unread for longer than a queue's crafts wait (QueueHoldSeconds): they go under the best
                // guess so the window keeps up, then move to the recipe once a read names it, the guess's other crafts left alone
                var want2 = new Dictionary<string, (int Ok, int Fail)>(StringComparer.OrdinalIgnoreCase);
                var mq = new TrackerSession(null, new Settings(), items, "Test"); mq.Engine.SetZone("Dawn Legion Base"); mq.ZoneView.SetZone("Dawn Legion Base");
                var mq0 = new DateTime(2026, 10, 28, 9, 0, 0, DateTimeKind.Utc);
                bool[] outcome = { true, true, false, true, true, false, true };
                for (int qk = 0; qk < pairs.Count; qk++)
                {
                    var (x, lv) = pairs[qk]; var tk = mq0.AddSeconds(qk * 60);
                    mq.PanelLook(tk, true, false, new[] { "Crafting in Progress 1 / 8", JunkRead(x, lv, qk * 10) });
                    for (int qi = 0; qi < outcome.Length; qi++)
                    {
                        mq.PanelBars(tk.AddSeconds(3 + 5 * qi), outcome[qi], false);
                        Away(mq, tk.AddSeconds(3.4 + 5 * qi), 2);
                        mq.PanelLook(tk.AddSeconds(4.2 + 5 * qi), true, false, new[] { $"{qi + 2} / 8", JunkRead(x, lv, qk * 10 + qi + 1) });
                    }
                    mq.PanelLook(tk.AddSeconds(39.2), true, false, new[] { "Crafting in Progress 8 / 8", CleanRead(x, lv, qk) });
                    mq.PanelBars(tk.AddSeconds(43), true, false);
                    Away(mq, tk.AddSeconds(43.4), 14);
                    var w = want2.GetValueOrDefault(x); want2[x] = (w.Ok + 6, w.Fail + 2);
                }
                Check("crafting: every recipe's queue unread past the hold goes under a guess, then moves whole to the recipe read later",
                    $"crafting view wrong: {Wrong(mq.CraftView, want2)} · count wrong: {Wrong(mq.Engine, want2)}",
                    "crafting view wrong: none · count wrong: none");

                // Steven's Mana Potion queue as read on 2026-10-27, after a Wind Serum queue, its junk read first; another recipe read
                // whole twice in a row mid-queue is a new queue (crafts after its first read go to it), once is a misread; a recipe
                // the book doesn't have, read the same twice, is its own row; a queue whose title never reads is the recipe before's
                var sq = new TrackerSession(null, new Settings(), items, "Test"); sq.Engine.SetZone("Dawn Legion Base");
                var sq0 = new DateTime(2026, 10, 27, 20, 0, 0, DateTimeKind.Utc);
                string Rows(TrackerSession s) => string.Join(" | ", s.CraftView.CraftSnapshot().OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => $"{r.Name} {r.Ok}/{r.Fail}"));
                // a read without the recipe line shows the queue's count as the game does, the craft under way (until 0.9.12 it
                // said "1 / 2" at every step, which the count now reads as one craft and its upgrade roll)
                void RunQueue(TrackerSession s, DateTime at, params (string Read, bool? Race)[] steps)
                {
                    var t = at; int step = 0;
                    foreach (var (read, race) in steps)
                    {
                        step++;
                        s.PanelLook(t, true, false, read.Length > 0 ? new[] { "Crafting in Progress", read } : new[] { $"Crafting in Progress {step} / {steps.Length}" });
                        if (race is bool ok) { s.PanelBars(t.AddSeconds(2), ok, false); Away(s, t.AddSeconds(2.4), 2); }
                        t = t.AddSeconds(4);
                    }
                    Away(s, t, 14);
                }
                RunQueue(sq, sq0, ("Wind Serum (Novice Lv. 10)", true), ("Wind Serum (Novice Lv- 10)", true));
                RunQueue(sq, sq0.AddMinutes(1), ("tvQewa Potion (Novice Lv.€40)l", true), ("Mana Potion (Novice I-v-40)1", true), ("Mana Potion (Novice I-v-40)1 '", false), ("Mana Potion", true));
                Check("crafting: Steven's Mana Potion queue after Wind Serum, its first read junk: two rows, no misread row", Rows(sq), "Mana Potion 3/1 | Wind Serum 2/0");
                RunQueue(sq, sq0.AddMinutes(2), ("Wind Serum (Novice Lv. 10)", true), ("Mana Potion (Novice Lv. 40)", true), ("Mana Potion (Novice Lv. 40)", true), ("Mana Potion (Novice Lv. 40)", true));
                Check("...another recipe read whole twice mid-queue: the crafts from its first read on are its", Rows(sq), "Mana Potion 6/1 | Wind Serum 3/0");
                RunQueue(sq, sq0.AddMinutes(3), ("Wind Serum (Novice Lv. 10)", true), ("Mana Potion (Novice Lv. 40)", true), ("Wind Serum (Novice Lv. 10)", true));
                Check("...read whole once, then the queue's own again: a misread, its craft stays with the queue", Rows(sq), "Mana Potion 6/1 | Wind Serum 6/0");
                RunQueue(sq, sq0.AddMinutes(4), ("Qwzx Blade (Novice Lv. 3)", true), ("Qwzx Blade (Novice Lv. 3)", true), ("Qwzx Blade (Novice Lv. 3)", false));
                Check("...a recipe the book doesn't have, read the same twice: its own row, every craft in it", Rows(sq), "Mana Potion 6/1 | Qwzx Blade 2/1 | Wind Serum 6/0");
                RunQueue(sq, sq0.AddMinutes(5), ("Wind Serum (Novice Lv. 10)", true));
                RunQueue(sq, sq0.AddMinutes(6), ("", true), ("", true));
                Check("...a queue whose title never reads: the recipe before, once the queue is over", Rows(sq), "Mana Potion 6/1 | Qwzx Blade 2/1 | Wind Serum 9/0");
                sq.PanelLook(sq0.AddMinutes(7), true, false, new[] { "Crafting in Progress 1 / 2", "tvQewa Potion (Novice Lv.€40)l" });
                sq.PanelBars(sq0.AddMinutes(7).AddSeconds(2), true, false);
                sq.FlushVotes(sq0.AddMinutes(7).AddSeconds(3));
                Check("...a stop while a craft waits for its queue's recipe: counted under the best guess, not lost", $"{sq.CraftView.CraftSnapshot().Sum(r => r.Attempts)}", "20");

                // ---- upgrade rolls told from the queue's count and the panel's title, no colour (0.9.12) ----
                // Steven's 2026-11-03 13:23:30 queue of ten Orichalcum Longswords (reads.log; frames 20261103-132348 and
                // -132428): 13 races, three of them the upgrade roll after a craft, to Splendent Orichalcum Longsword (Rare).
                // The one pixel that told the blue roll panel sat over sunlit grass (R111 G114 B85) and said none was; the
                // title naming the upgrade, read three times as "Splendent Orichalcum Longsword (Novice I-VEE.", was kept as a
                // recipe of its own. 0.9.11 counted 13 plain crafts. Here the bars carry no tint at all.
                string Sword(TrackerSession s) => string.Join(" | ", s.CraftView.CraftSnapshot().Select(r =>
                    $"{r.Name} {r.Ok}/{r.Attempts}, up {r.Upgraded}/{r.Upgraded + r.NotUpgraded}, made {string.Join(", ", r.Made.OrderByDescending(m => m.Value).ThenBy(m => m.Key, StringComparer.Ordinal).Select(m => $"{m.Key} x{m.Value}"))}"));
                static DateTime Local(int m, double s) => new DateTime(2026, 11, 3, 18, m, 0, DateTimeKind.Utc).AddSeconds(s);   // 13:mm, UTC-5
                var swordRaces = new[] { Local(23, 35.3), Local(23, 44.4), Local(23, 52.9), Local(24, 0.0), Local(24, 12.6), Local(24, 21.0), Local(24, 28.0),
                    Local(24, 38.3), Local(24, 45.0), Local(24, 59.6), Local(25, 12.8), Local(25, 21.1), Local(25, 35.3) };
                var la = new TrackerSession(null, new Settings(), items, "Test"); la.Engine.SetZone("Eastern Cantas Valley");
                la.PanelLook(Local(23, 30.1), true, false, new[] { "Crafting in Progress 1 / 10", "Orichalcum Longsword (Novice Lv. 3)" });
                var upTitles = new[] { Local(23, 57.7), Local(24, 50.0), Local(24, 59.5) };
                foreach (var (at, title) in swordRaces.Select(r => (r, false)).Concat(upTitles.Select(x => (x, true))).OrderBy(x => x.Item1))
                {
                    if (title) la.PanelLook(at, true, false, new[] { "Splendent Orichalcum Longsword (Novice I-VEE." });
                    else la.PanelBars(at, true, false);
                }
                Away(la, Local(25, 41.8), 14);
                Check("crafting: Steven's queue of 10 Longswords, 13 races: the queue's 10 and the title naming the upgrade tell the 3 upgrade rolls",
                    Sword(la), "Orichalcum Longsword 10/10, up 3/3, made Orichalcum Longsword x7, Splendent Orichalcum Longsword x3");
                Check("...the garbled title is the upgrade, not a recipe kept as read",
                    $"{CraftPanel.ItemOf("Splendent Orichalcum Longsword (Novice I-VEE.")} | {CraftPanel.Settle("Splendent Orichalcum Longsword (Novice I-VEE.", "Orichalcum Longsword").Note} | {CraftPanel.NamesUpgrade("Splendent Orichalcum Longsword (Novice I-VEE.", "Orichalcum Longsword")} {CraftPanel.NamesUpgrade("Splendent Orichalcum Long…", "Orichalcum Longsword")} {CraftPanel.NamesUpgrade("Orichalcum Longsword (Novice Lv. 3)", "Orichalcum Longsword")} {CraftPanel.NamesUpgrade("Expert's Orichalcum Longsword (Novice Lv. 15)", "Orichalcum Longsword")} {CraftPanel.NamesUpgrade("Orichalcum Long…", "Orichalcum Longsword")}",
                    "Splendent Orichalcum Longsword | cut by the panel, the upgrade Orichalcum Longsword rolls for: Orichalcum Longsword | True True False False False");
                // the same queue with only the count read, as the game shows it during each race (3 / 10 at 13:23:48, 5 / 10
                // through the roll at 13:24:28, 8 / 10 at 13:25:10): it stays at a craft's number through that craft's roll
                int[] under = { 1, 2, 3, 3, 4, 5, 5, 6, 7, 7, 8, 9, 10 };
                var lc = new TrackerSession(null, new Settings(), items, "Test"); lc.Engine.SetZone("Eastern Cantas Valley");
                lc.PanelLook(Local(23, 30.1), true, false, new[] { "Crafting in Progress 1 / 10", "Orichalcum Longsword (Novice Lv. 3)" });
                for (int i = 0; i < swordRaces.Length; i++)
                {
                    if (i > 0) lc.PanelLook(swordRaces[i].AddSeconds(-2), true, false, new[] { $"Crafting in Progress {under[i]} / 10" });
                    lc.PanelBars(swordRaces[i], true, false);
                }
                Away(lc, Local(25, 41.8), 14);
                Check("...the count alone tells them too", Sword(lc), "Orichalcum Longsword 10/10, up 3/3, made Orichalcum Longsword x7, Splendent Orichalcum Longsword x3");
                // and a race whose bars carry the blue tint, with the count and the title read and saying a plain craft: the
                // count and the title win (the tint is the third sign)
                var lt = new TrackerSession(null, new Settings(), items, "Test"); lt.Engine.SetZone("Eastern Cantas Valley");
                lt.PanelLook(Local(23, 30.1), true, false, new[] { "Crafting in Progress 1 / 10", "Orichalcum Longsword (Novice Lv. 3)" });
                lt.PanelBars(Local(23, 35.3), true, false);
                lt.PanelLook(Local(23, 40.0), true, false, new[] { "Crafting in Progress 2 / 10", "Orichalcum Longsword (Novice Lv. 3)" });
                lt.PanelBars(Local(23, 44.4), true, true);
                lt.PanelBars(Local(23, 52.9), true, true);
                Away(lt, Local(23, 55), 14);
                Check("...a blue tint the count contradicts is a craft; with nothing read, the tint says the roll", Sword(lt), "Orichalcum Longsword 2/2, up 1/1, made Orichalcum Longsword x1, Splendent Orichalcum Longsword x1");

                // Steven's 2026-11-03 13:23:07 queue of one Orichalcum Ingot at Lv. 25 (×10): the panel came up at 07.6, the
                // bars empty at 08.0 and the Success bar full at 09.8, 2.2 s on, then empty at 15.2 and the real race full at
                // 20.5. 0.9.11 counted 2 tries, 2 worked. A race quicker than CraftPanelTracker.MinRaceSeconds is no race.
                var lb = new TrackerSession(null, new Settings(), items, "Test"); lb.Engine.SetZone("Eastern Cantas Valley");
                static DateTime B(double s) => new DateTime(2026, 11, 3, 18, 23, 0, DateTimeKind.Utc).AddSeconds(s);
                lb.PanelLook(B(7.6), true, false, new[] { "Crafting in Progress 1 / 1", "Orichalcum Ingot (Novice Lv. 25)" });
                foreach (var (at, sb, fb) in new[] { (8.0, 0.0, 0.0), (9.8, 1.0, 0.0), (15.2, 0.0, 0.0), (17.9, 0.5, 0.1), (20.5, 0.99, 0.14), (21.0, 0.99, 0.14) })
                {
                    lb.CraftingPass(B(at));
                    lb.PanelSample(B(at), new CraftPanel.Sample(true, sb, fb, false));
                }
                Away(lb, B(26.6), 14);
                Check("crafting: Steven's 1/1 Orichalcum Ingot at Lv. 25: the bar that flickered full as the panel opened is no try; it made 10",
                    string.Join(" | ", lb.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts}, made {string.Join(", ", r.Made.Select(m => $"{m.Key} x{m.Value}"))}")),
                    "1/1, made Orichalcum Ingot x10");
                Check("...its feed line says what it made", string.Join(" | ", lb.Live.Recent(FeedTab.Crafting).Select(l => $"{l.Text} (amount {l.Amount})")), "Orichalcum Ingot ×10 worked (amount 10)");

                // Steven's 2026-11-13 18:17:37 queue of 15 Wind Serum, as reads.log has it (bars by their samples where a race
                // was dropped as too quick, else as each race ended). The game's own record of his bag that evening: 15 crafts,
                // all worked, three of them combos, 18 serums. 0.10.67 took one read of "3 / 45" for the queue's size (a queue
                // of 45 over one of 15, the crafts counted back to 0), so the next craft's count made a craft "not seen"; and
                // the roll after the craft at 18:19:03.9, its bars blue and its title the recipe (a serum's roll has no upgrade
                // to name), was taken for a craft. What the reader still gets wrong here is the bars themselves: the first
                // craft, 2 s long, is dropped as too quick and the second read as a fail.
                static DateTime W(int m, double s) => new DateTime(2026, 11, 13, 23, m, 0, DateTimeKind.Utc).AddSeconds(s);   // 18:mm, UTC-5
                var ws = new TrackerSession(null, new Settings(), items, "Test"); ws.Engine.SetZone("Ellun River Midstream");
                ws.PanelLook(W(17, 37.9), true, false, new[] { "Crafting in Progress 1 / 15", "Wind Serum (Novice Lv. 10)" });
                void Samples(TrackerSession s, params (DateTime At, double Ok, double Fail, bool Tint)[] ss) { foreach (var (at, sb, fb, tn) in ss) { s.CraftingPass(at); s.PanelSample(at, new CraftPanel.Sample(true, sb, fb, tn)); } }
                // 18:17:40.5 the bar full 1.8 s after both were empty (dropped); 18:17:48.8 the fail
                Samples(ws, (W(17, 38.7), 0, 0, false), (W(17, 40.5), 0.98, 0, false), (W(17, 41.2), 0, 0, false), (W(17, 45.0), 0.2, 0.6, false), (W(17, 48.8), 0.32, 0.98, false));
                // 18:17:51.9 the misread count; 18:17:53.5 the critical success (dropped, credited once the count passes it); 18:18:00.0 the craft with the count at 3
                ws.PanelLook(W(17, 51.9), true, false, new[] { "Crafting in Progress 3 / 45" });
                Samples(ws, (W(17, 51.8), 0, 0, false), (W(17, 53.5), 1.0, 0, false), (W(17, 54.0), 0, 0, false), (W(17, 57.0), 0.5, 0.1, false), (W(18, 0.0), 1.0, 0, false));
                Check("crafting: Steven's 15 Wind Serum: one read of \"3 / 45\" is the queue's 15 misread, no craft \"not seen\"",
                    $"{ws.CraftQueue?.Of} | " + string.Join(" | ", ws.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts}, {r.Unseen} unseen")), "15 | 2/3, 0 unseen");
                // the races as reads.log ended them; 18:18:12.2 the roll told by its blue tint, 18:19:09.2 the roll whose title was read
                ws.PanelBars(W(18, 6.7), true, false);
                ws.PanelBars(W(18, 12.2), true, true);
                foreach (var at in new[] { W(18, 17.6), W(18, 24.6), W(18, 32.0), W(18, 37.1), W(18, 43.6), W(18, 54.6), W(18, 59.4), W(19, 3.9) }) ws.PanelBars(at, true, false);
                ws.PanelLook(W(19, 8.6), true, false, new[] { "Wind Serum (Novice Lv. 10)" });
                ws.PanelBars(W(19, 9.2), true, true);
                foreach (var at in new[] { 9.9, 10.4, 10.9, 11.4 }) ws.ProcessList(new List<(int, string)> { (1197, "Wind Serum x2") }, W(19, at));
                ws.PanelBars(W(19, 14.2), true, false);
                foreach (var at in new[] { 19.4, 19.9, 20.4, 20.9 }) ws.ProcessList(new List<(int, string)> { (1197, "Wind Serum x2") }, W(19, at));
                ws.PanelBars(W(19, 23.6), true, false);
                Away(ws, W(19, 28.3), 14);
                Check("...the blue roll with the serum's title is the roll, not a craft; three combos credited once each",
                    string.Join(" | ", ws.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts}, rolls {r.Upgraded}/{r.Upgraded + r.NotUpgraded}, {r.Unseen} unseen, made {string.Join(", ", r.Made.Select(m => $"{m.Key} x{m.Value}"))}")),
                    "13/14, rolls 3/3, 0 unseen, made Wind Serum x16");
            }
            {
                // Steven's 2026-11-04 09:48 Artisan's Inina Pasta: the combo's "x2" pop-up beside the character while the panel is
                // up ("it says x2 when I'm doing it and it shows up as 2 in the icon"), its blue race dropped as too quick: the
                // pop-up's count is the second dish, credited once however often the row is read
                var pp = new TrackerSession(null, new Settings(), items, "Test"); pp.Engine.SetZone("Eastern Cantas Valley");
                static DateTime P(double s) => new DateTime(2026, 11, 4, 14, 48, 0, DateTimeKind.Utc).AddSeconds(s);
                pp.PanelLook(P(0), true, false, new[] { "Crafting in Progress 1 / 10", "Artisan's Inina Pasta (Novice Lv. 35)" });
                foreach (var (at, sb, fb) in new[] { (1.0, 0.0, 0.0), (4.0, 0.5, 0.2), (7.0, 1.0, 0.3), (7.5, 1.0, 0.3) }) { pp.CraftingPass(P(at)); pp.PanelSample(P(at), new CraftPanel.Sample(true, sb, fb, false)); }
                static string Rolls(TrackerSession s) => string.Join(" | ", s.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts}, rolls {r.Upgraded}/{r.Upgraded + r.NotUpgraded}, made {string.Join(", ", r.Made.Select(m => $"{m.Key} x{m.Value}"))}"));
                Check("crafting: the pasta counted from its bars, one made", Rolls(pp), "1/1, rolls 0/0, made Artisan's Inina Pasta x1");
                // the pop-up read pass after pass (a row is up about 2.5 s), the panel's own lines in the band with it
                foreach (var at in new[] { 8.0, 8.5, 9.0, 9.5, 10.0 }) pp.ProcessList(new List<(int, string)> { (1197, "Artisan's Inina Pasta x2"), (1622, "Artisan's Inina Pasta (Novice Lv. 35)"), (1687, "Success x1") }, P(at));
                Check("crafting: the x2 pop-up beside the character is the craft's combo, credited once", Rolls(pp), "1/1, rolls 1/1, made Artisan's Inina Pasta x2");
                // the craft's own line is corrected to the two dishes, with the pop-up as its reason (2026-11-04: the line says why),
                // and the combo's line still lands after it (gold on the panel, 0.9.17)
                Check("...and the feed says so: the craft's line turns ×2, the combo's line follows", string.Join(" | ", pp.Live.Recent(FeedTab.Crafting).Select(l => l.Text)), "Artisan's Inina Pasta combo won | Artisan's Inina Pasta ×2 worked");
                var ppCraft = pp.Live.Recent(FeedTab.Crafting).FirstOrDefault(l => !l.Combo);
                Check("...its reason names the pop-up", ppCraft?.Why.Contains("the x2 pop-up said the combo was won: the second dish credited") == true ? "yes" : ppCraft?.Why ?? "(no line)", "yes");
                // the roll read as lost off the panel, then the pop-up says x2: the pop-up wins, the tally follows
                var pl = new TrackerSession(null, new Settings(), items, "Test"); pl.Engine.SetZone("Eastern Cantas Valley");
                pl.PanelLook(P(0), true, false, new[] { "Crafting in Progress 1 / 1", "Artisan's Inina Pasta (Novice Lv. 35)" });
                foreach (var (at, sb, fb, tint) in new[] { (1.0, 0.0, 0.0, false), (4.0, 0.5, 0.2, false), (7.0, 1.0, 0.3, false), (7.5, 1.0, 0.3, false), (9.0, 0.0, 0.0, true), (12.0, 0.3, 1.0, true), (12.5, 0.3, 1.0, true) }) { pl.CraftingPass(P(at)); pl.PanelSample(P(at), new CraftPanel.Sample(true, sb, fb, tint)); }
                Check("crafting: a roll read as lost", Rolls(pl), "1/1, rolls 0/1, made Artisan's Inina Pasta x1");
                foreach (var at in new[] { 13.0, 13.5, 14.0, 14.5, 15.0 }) pl.ProcessList(new List<(int, string)> { (1197, "Artisan's Inina Pasta x2") }, P(at));
                Check("...the x2 pop-up says it was won: the second dish credited, the roll won not lost", Rolls(pl), "1/1, rolls 1/1, made Artisan's Inina Pasta x2");
                // the roll's line turns won, not joined by another, and says why
                var plNew = pl.Live.Recent(FeedTab.Crafting, 1).FirstOrDefault();
                Check("...the feed's lost roll turns won, the pop-up its reason", string.Join(" | ", pl.Live.Recent(FeedTab.Crafting).Select(l => l.Text)) + (plNew?.Why.Contains("x2 pop-up") == true ? " (the pop-up)" : $" (why: {plNew?.Why})"),
                    "Artisan's Inina Pasta combo won | Artisan's Inina Pasta worked (the pop-up)");
            }
            {
                // Steven's 2026-11-04 14:13 Orichalcum Guard queue of 10: three crafts finished in an instant (a critical success, the
                // bar full 1.6 to 1.9 s after empty), dropped as flickers, and the next race said "1 craft before it not seen". A quick
                // success the queue's count passes was that craft; the last craft of a queue the same at its end; a flicker the count
                // never passes (the 1/1 Orichalcum Ingot above) stays dropped
                var cs = new TrackerSession(null, new Settings(), items, "Test"); cs.Engine.SetZone("Eastern Cantas Valley");
                static DateTime Q(double s) => new DateTime(2026, 11, 4, 19, 13, 0, DateTimeKind.Utc).AddSeconds(s);
                void Count(double at, int done) => cs.PanelLook(Q(at), true, false, new[] { $"Crafting in Progress {done} / 4", "Orichalcum Longsword (Novice Lv. 3)" });
                void Race(double from, double length, double fail) { foreach (var (dt, sb, fb) in new[] { (0.0, 0.0, 0.0), (length * 0.5, 0.5, fail * 0.5), (length, 1.0, fail) }) { cs.CraftingPass(Q(from + dt)); cs.PanelSample(Q(from + dt), new CraftPanel.Sample(true, sb, fb, false)); } }
                Count(0, 1); Race(1, 8, 0.4);          // craft 1, a race
                Count(12, 2); Race(13, 1.7, 0);        // craft 2 in an instant: dropped for now
                Count(17, 3); Race(18, 8, 0.3);        // craft 3: its count says one was passed
                // the queue as the HUD shows it (2026-11-04): three finished, all three worked (the second, an instant one, credited now)
                Check("crafting: the queue under way, as the HUD shows it", cs.CraftQueue?.Text ?? "(none)", "3 of 4 · 3 worked");
                // each line says why it was counted: the race's bars, the instant one a critical success
                Check("...the newest craft's reason is its bars", cs.Live.Recent(FeedTab.Crafting, 1).FirstOrDefault()?.Why is { } w3 && w3.Contains("success bar") ? "yes" : cs.Live.Recent(FeedTab.Crafting, 1).FirstOrDefault()?.Why ?? "(no line)", "yes");
                Check("...the instant one's reason is a critical success", cs.Live.Recent(FeedTab.Crafting, 10).Count(l => l.Why.StartsWith("the success bar filled in an instant (a critical success)")).ToString(), "1");
                Count(29, 4); Race(30, 1.8, 0);        // craft 4, the last, in an instant
                Count(34, 4);
                for (int qi = 0; qi < 14; qi++) cs.PanelLook(Q(36 + qi * 0.4), false, false, null);
                Check("crafting: a craft that finished in an instant is counted once the queue's count passes it, the last one when the queue ends",
                    string.Join(" | ", cs.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts} unseen {r.Unseen} made {string.Join(", ", r.Made.Select(m => $"{m.Key} x{m.Value}"))}")), "4/4 unseen 0 made Orichalcum Longsword x4");
                Check("...the queue over keeps its last figures", cs.CraftQueue is { } cq ? $"open {cq.Open}, done {cq.Done}, ended {cq.EndedAt != null}: {cq.Text}" : "(none)", "open False, done 4, ended True: Done: 4 of 4 · 4 worked");
                // Steven's 2026-11-06 12:40 Orichalcum Ingot queue of 3 ("it missed 1 of my x10 Orichalcum crafts cause it went so fast"):
                // the panel found at "1 / 3" with craft 1's success bar already full, "2 / 3" seven seconds on, and craft 2's race at
                // +13 s said "1 craft before it not seen". The full bar at first sight is that craft, counted once the count passes it
                var cg = new TrackerSession(null, new Settings(), items, "Test"); cg.Engine.SetZone("Eternal Isle");
                static DateTime G(double s) => new DateTime(2026, 11, 6, 17, 40, 29, DateTimeKind.Utc).AddSeconds(s);
                void GCount(double at, int done) => cg.PanelLook(G(at), true, false, new[] { $"Crafting in Progress {done} / 3", "Orichalcum Ingot (Novice Lv. 25)" });
                void GRace(double from, double length, double fail) { foreach (var (dt, sb, fb) in new[] { (0.0, 0.0, 0.0), (length * 0.5, 0.5, fail * 0.5), (length, 1.0, fail) }) { cg.CraftingPass(G(from + dt)); cg.PanelSample(G(from + dt), new CraftPanel.Sample(true, sb, fb, false)); } }
                GCount(0, 1);
                foreach (var dt in new[] { 0.3, 0.8, 1.3 }) { cg.CraftingPass(G(dt)); cg.PanelSample(G(dt), new CraftPanel.Sample(true, 1.0, 0.0, false)); }   // craft 1's bar full as the panel came up
                GCount(6.7, 2); GRace(7, 6, 0.21);     // craft 2: its count says one was passed
                GCount(13.5, 3); GRace(14, 5, 0);      // craft 3
                Check("crafting: a craft over as the panel came up, its bar full, is counted once the queue's count passes it", cg.CraftQueue?.Text ?? "(none)", "3 of 3 · 3 worked");
                Check("...its reason says the panel found it so", cg.Live.Recent(FeedTab.Crafting, 10).Count(l => l.Why.StartsWith("the success bar was full as the panel came into view")).ToString(), "1");
                Check("...nothing left unseen", string.Join(" | ", cg.CraftView.CraftSnapshot().Select(r => $"{r.Ok}/{r.Attempts} unseen {r.Unseen}")), "3/3 unseen 0");
                // a line with no reason of its own: the card offers the notes written around it, the ones that place the tracker left out
                var nnAt = CrashLog.Clock?.Invoke() ?? CrashLog.Wall();
                CrashLog.Note("crafting panel: a note for NotesNear's check");
                CrashLog.Note("audit: a note NotesNear leaves out");
                var nn = CrashLog.NotesNear(nnAt, 3).Select(n => n.Text).ToList();
                Check("a note just written is offered as a line's reason, an audit: one not", $"{nn.Contains("crafting panel: a note for NotesNear's check")} {nn.Any(n => n.StartsWith("audit:"))}", "True False");
            }
            {
                // a world boss with a Force (Steven, 2026-10-22): other players' shares are never the player's; the player's own share is
                var fp = new ChatParser(items); var ft = DateTime.UtcNow;
                string Got(string l) => string.Join(",", fp.Parse(l, ft).Select(e => e switch { ItemAcquired a => items.NameOf(a.ItemId), KinahChanged k => k.Delta + " Kina", _ => e.GetType().Name }));
                Check("someone else's share of a Force's loot", $"[{Got("Yarie acquired Soul; Ursus (Bound) through")}] [{Got("zMochi acquired Artwork: Furious Saursus")}] [{Got("Kubie acquired Soul: Ursus (Bound) through)")}] [{Got("HePeDawneroacquired Soul: Ursus4(BoÃ¼nd)")}]", "[] [] [] []");
                Check("the player's own lines still count", $"[{Got("Acquired 23 Kina.")}] [{Got("Spiritstone acquired.")}] [{Got("Acquired Spiritstone through Force distribution.")}]", "[23 Kina] [Spiritstone] [Spiritstone]");
                Check("world bosses by name, titled or learned from the chat", $"{TrackerSession.WorldBossOf("Furious Saursus")} {TrackerSession.WorldBossOf("Young Ursus") ?? "-"} {TrackerSession.WorldBossOf("Raging Grimtusk", new[] { "Grimtusk" })}", "Saursus - Grimtusk");
            }
            Check("crafting window: held 60 s after its last sign", $"crafts {ce.CraftedSkipped} · drops {ce.Items.Values.Sum()}", "crafts 2 · drops 2");
            Check("reward-shots cleans itself", $"{rsGone} · {rsLeft}", "2 · 20261020-101010-Zone-Jump-Jump.jpg 20261022-101010-Zone-in-run.jpg mine.jpg");

            // a joke ask on the site's board (one listing, 5,000x its day before) is no price
            var pb = PriceBook.ParseBoard("{\"items\":[{\"item\":\"Ethereal Longsword\",\"lowest_ask\":10000011,\"n_obs\":1,\"change_24h\":4999.0},{\"item\":\"Raw Leather\",\"lowest_ask\":900,\"n_obs\":1,\"change_24h\":0.1}]}", null);
            Check("a one-off price spike from the board is left out", string.Join(",", pb.Select(kv => kv.Key + "=" + kv.Value)), "Raw Leather=900");

            // fast kills: the list is read about once a second and a row is up about three, so a row can be read once only
            var c7 = new LootCrossCheck(items);
            var a7 = c7.Popup(new() { K(431), I("Spiritstone") }, x0).Concat(c7.Popup(new() { K(431) }, x0.AddSeconds(1.2))).Concat(c7.Popup(new(), x0.AddSeconds(6))).ToList();
            Check("a listed item read once counts; Kinah read twice does", Desc(a7), "Spiritstone ×1, Kinah +431");

            // the rows move as new ones come in: the same pickup at another place in the list is not new
            var c8 = new LootCrossCheck(items);
            var a8 = new List<GameEvent>();
            a8.AddRange(c8.Popup(new() { I("Raw Leather"), I("Spiritstone") }, x0));
            a8.AddRange(c8.Popup(new() { I("Spiritstone"), I("Raw Leather"), I("Fresh Fruit") }, x0.AddSeconds(1)));
            a8.AddRange(c8.Popup(new() { I("Fresh Fruit") }, x0.AddSeconds(2)));
            a8.AddRange(c8.Popup(new(), x0.AddSeconds(8)));
            Check("rows that change places are counted once each", Desc(a8), "Raw Leather ×1, Spiritstone ×1, Fresh Fruit ×1");

            // a row the reader missed for one read, then read again: still the same pickup
            var c9 = new LootCrossCheck(items);
            var a9 = new List<GameEvent>();
            a9.AddRange(c9.Popup(new() { I("Raw Leather") }, x0));
            a9.AddRange(c9.Popup(new(), x0.AddSeconds(1)));
            a9.AddRange(c9.Popup(new() { I("Raw Leather") }, x0.AddSeconds(2)));
            a9.AddRange(c9.Popup(new(), x0.AddSeconds(9)));
            Check("a row missed by one read is not counted twice", Desc(a9), "Raw Leather ×1");

            var c6 = new LootCrossCheck(items);
            c6.Chat(new RewardReceived(x0, "Raw Leather", 1), x0);                                     // a purchase or a reward the chat set aside
            c6.Popup(new() { I("Raw Leather") }, x0.AddSeconds(0.5));
            var a6 = c6.Popup(new() { I("Raw Leather") }, x0.AddSeconds(1)).Concat(c6.Popup(new(), x0.AddSeconds(7))).ToList();
            Check("a reward the chat set aside is not added back as a drop", Desc(a6), "nothing");

            var rows = LootPopup.Rows(new[] { (0, "*Kina x212"), (1, "kina x483?"), (2, "Raw Leather x1"), (3, "Soul: Papis (Bound) x1"), (4, "Fresh Raw Meat") });
            Check("rows read from the list", string.Join(" | ", rows.Select(r => r.IsKinah ? "Kinah " + r.Amount : r.Name + " x" + r.Count)), "Kinah 212 | Kinah 483 | Raw Leather x1 | Soul: Papis (Bound) x1 | Fresh Raw Meat x1");
        }

        Console.WriteLine("\nUpdates from the GitHub releases:");
        {
            string Rel(string tag, string asset = "KinahLedger.exe", long size = 72_500_000, string body = "KinahLedger.exe sha256: 3F9A0000000000000000000000000000000000000000000000000000000000AB", bool pre = false) =>
                "{\"tag_name\":\"" + tag + "\",\"draft\":false,\"prerelease\":" + (pre ? "true" : "false") + ",\"html_url\":\"https://github.com/StevenMacchia/kinah-ledger/releases/tag/" + tag + "\",\"body\":" + System.Text.Json.JsonSerializer.Serialize(body) +
                ",\"assets\":[{\"name\":\"" + asset + "\",\"size\":" + size + ",\"browser_download_url\":\"https://github.com/StevenMacchia/kinah-ledger/releases/download/" + tag + "/" + asset + "\"}]}";
            var api = new Uri(KinahLedger.Update.Updater.DefaultManifest);
            string U(string json) => KinahLedger.Update.Updater.Parse(json, api, out var why) is { } r ? $"{KinahLedger.Update.Updater.Show(r.Version)} {r.Size} {r.Sha256[..6]}" : "none: " + why;
            Check("a release with the exe and a sha256 line", U(Rel("v0.7.3")), "0.7.3 72500000 3f9a00");
            Check("a prerelease is never offered", U(Rel("v0.8.0", pre: true)), "none: a prerelease");
            Check("a release without KinahLedger.exe", U(Rel("v0.7.3", asset: "KinahLedger.zip")), "none: no KinahLedger.exe in the release");
            Check("a release without a sha256 line", U(Rel("v0.7.3", body: "Fixes.")), "none: no sha256 line in the release notes");
            Check("the site's manifest still reads", U("{\"version\":\"0.7.3\",\"url\":\"https://kinahledger.com/download/KinahLedger.exe\",\"sha256\":\"" + new string('a', 64) + "\",\"size\":72500000}"), "0.7.3 72500000 aaaaaa");
            // the release's small latest.json, read every 10 minutes (0.8.48): the version it names, or none
            string F(string json) => KinahLedger.Update.Updater.ParseLatestFile(json) is { } lfv ? KinahLedger.Update.Updater.Show(lfv) : "none";
            Check("latest.json as 0.8.47 published it, and what isn't one",
                string.Join(" | ", F("{\n  \"version\": \"0.8.47\",\n  \"url\": \"https://kinahledger.com/download/v0.8.47/KinahLedger.exe\",\n  \"sha256\": \"7685d6653228e6d8991feab53aeb4bbf954d2de815e6e54a1208f0c3151979d1\",\n  \"size\": 80145847,\n  \"notes_url\": \"https://github.com/StevenMacchia/kinah-ledger/releases/tag/v0.8.47\",\n  \"published_at\": \"2026-10-27T20:27:49Z\"\n}"),
                    F("{\"version\":\"v0.9.1\"}"), F("<html>Not Found</html>"), F("{\"version\":\"soon\"}"), F("{\"tag\":\"0.8.47\"}"), F("[]"), F("")),
                "0.8.47 | 0.9.1 | none | none | none | none | none");
            // when a 10-minute tick makes the full check: a newer version named that no check has looked for, or the hour
            bool Due(string? file, string? found, double minutesSinceFull) => KinahLedger.Update.Updater.FullCheckDue(
                file == null ? null : new Version(file), new Version("0.8.47"), found == null ? null : new Version(found), TimeSpan.FromMinutes(minutesSinceFull), TimeSpan.FromHours(1));
            Check("the full check: newer named | same | older | unreadable | already looked for | a newer one still | the hour",
                string.Join(" ", Due("0.8.48", null, 10), Due("0.8.47", null, 10), Due("0.8.46", null, 10), Due(null, null, 10), Due("0.8.48", "0.8.48", 10), Due("0.8.49", "0.8.48", 10), Due(null, null, 60)),
                "True False False False False True True");
        }

        Console.WriteLine("\nBalance counter (0.7): which counter is Kinah, and when a read is trusted:");
        // 2026-10-26: the counter changes in the frame its chat line appears and the chat counts it about a second later, so
        // a read every 3 s mostly catches the counter ahead of the count; the counter is found from windows between steady
        // readings (the same value read twice), never from two consecutive reads
        var btLog = new List<string>();
        var bt = new BalanceTracker { Log = btLog.Add };
        var bt0 = new DateTime(2026, 10, 25, 19, 22, 0, DateTimeKind.Utc);
        List<CounterRead> Strip(long kinah, long other = 2751) => new() { new(7811, 40), new(kinah, 300), new(other, 560), new(15265, 820) };
        (double at, List<CounterRead> read, long picked, bool same, string expect, string why)[] steps =
        {
            (0, Strip(23501), 0, false, "none", "first read: nothing to compare yet"),
            (3, Strip(23501), 0, false, "none", "read the same: a steady reading to compare from"),
            (6, Strip(24021), 0, false, "none", "the counter rose 520 before the chat counted it (the line in flight): moving, not judged"),
            (9, Strip(24021), 520, false, "none", "steady again, the chat has counted the 520: one window agrees"),
            (12, Strip(24457), 520, false, "none", "rose 436, the chat a read behind again"),
            (15, Strip(24457), 956, false, "24457", "steady, the chat caught up: two windows agree, found, and this read counts"),
            (18, Strip(24857), 956, false, "24457", "a misread digit: not trusted"),
            (21, Strip(24457), 956, false, "24457", "back to the right value, once: not yet"),
            (24, Strip(24457), 956, false, "24457", "the same twice: trusted"),
            (27, Strip(20000), 956, false, "24457", "spent on something: one read isn't enough"),
            (30, Strip(20000), 956, true, "20000", "the same pixels again: trusted"),
        };
        foreach (var (at, read, picked, same, expect, why) in steps)
        {
            bt.Observe(read, picked, same, bt0.AddSeconds(at));
            Check(why, bt.Balance?.ToString() ?? "none", expect);
        }
        Check("the counter found", bt.KinahLeft?.ToString() ?? "none", "300");
        Check("...from two windows, each one line, and the line that says so", $"{bt.WindowsAgreed} {btLog.Count(l => l.Contains(": agrees ("))} {btLog.Count(l => l.StartsWith("Kinah counter found: the number at x 300"))}", "2 2 1");
        // the rule it replaces: the counter against the count between two consecutive reads never matched here
        int consecutive = 0;
        for (int i = 1; i < 6; i++) { long d = steps[i].read[1].Value - steps[i - 1].read[1].Value, p = steps[i].picked - steps[i - 1].picked; if (p > 0 && d == p) consecutive++; }
        Check("...where consecutive reads never once differed by the Kina counted between them", $"{consecutive}", "0");
        // a fall is Kinah spent: refused, never a vote; a rise the chat doesn't account for is no match either
        var bfLog = new List<string>();
        var bf = new BalanceTracker { Log = bfLog.Add };
        (double, long, long)[] fallSteps = { (0, 30000, 0), (3, 30000, 0), (6, 28500, 120), (9, 28500, 120), (12, 29000, 120), (15, 29000, 420) };
        foreach (var (at, v, p) in fallSteps) bf.Observe(Strip(v), p, false, bt0.AddSeconds(at));
        Check("a fall between steady readings: refused (Kinah spent); a rise of 500 with 300 counted: no match; nothing found",
            $"{bf.WindowsFell} {bf.WindowsMismatched} {bf.WindowsAgreed} {bf.KinahLeft?.ToString() ?? "none"} {bfLog.Count(l => l.Contains("fell 1,500 (Kinah spent"))}", "1 1 0 none 1");
        // 2026-10-29: a digit group dropped or joined on, read the same way twice, was trusted; now a jump waits for three
        // fresh reads over 20 s that move only by the Kina picked up (BalanceTracker.JumpReads), and a real one gets there
        (double at, long v, long picked, bool same, string expect, string why)[] jumpSteps =
        {
            (33, 20_000_000, 956, false, "20000", "a stray group joined on (20,000 read 20,000,000): moving, not trusted"),
            (36, 20_000_000, 956, false, "20000", "...read the same twice: a jump, held"),
            (39, 20_000_000, 956, true, "20000", "...the same pixels: not a fresh read, still held"),
            (42, 20_000, 956, false, "20000", "back to the real figure: the held jump dropped"),
            (45, 520_000, 956, false, "20000", "a mail claim of 500,000: moving"),
            (48, 520_000, 956, false, "20000", "...the same twice: held (one read)"),
            (54, 520_300, 1256, false, "20000", "...300 picked up and the figure moved 300: two reads"),
            (57, 520_300, 1256, false, "20000", "...three reads, but only 9 s"),
            (69, 520_300, 1256, false, "520300", "...21 s since: taken"),
            (72, 520_500, 1456, false, "520500", "the next pickup: trusted at once"),
        };
        foreach (var (at, v, picked, same, expect, why) in jumpSteps)
        {
            bt.Observe(Strip(v), picked, same, bt0.AddSeconds(at));
            Check(why, bt.Balance?.ToString() ?? "none", expect);
        }
        Check("...one line per jump held, one when taken", $"{btLog.Count(l => l.Contains("held until read the same way"))} {btLog.Count(l => l.Contains(": taken as the balance (it was 20,000)"))}", "2 1");
        var split = BalanceReader.Counters(new[] { new OcrLineBox("x 23, 501 @ 7,811", new System.Drawing.Rectangle(0, 0, 200, 20), new[]
        {
            new OcrWordBox("x", new System.Drawing.Rectangle(0, 0, 10, 20)), new OcrWordBox("23,", new System.Drawing.Rectangle(20, 0, 26, 20)),
            new OcrWordBox("501", new System.Drawing.Rectangle(50, 0, 30, 20)), new OcrWordBox("@", new System.Drawing.Rectangle(110, 0, 12, 20)),
            new OcrWordBox("7,811", new System.Drawing.Rectangle(130, 0, 50, 20))
        }) });
        Check("a number split by the recognizer is joined back", string.Join(" ", split.Select(c => $"{c.Value}@{c.Left}")), "23501@20 7811@130");
        return ok;
    }

    /// <summary>
    /// Feeds typical Market rows (as a chosen area reads them: one line per row, with recognition slips) and column cells
    /// (as the found table gives them) through the Market parser. With --image, finds the Market in a screenshot and reads it instead.
    /// </summary>
    static int MarketTest(Settings s, Dictionary<string, string> o)
    {
        var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
        var parser = new MarketParser(items);
        if (o.TryGetValue("image", out var image)) return MarketImage(s, parser, image, o);

        (string line, string expect)[] lines =
        {
            ("Spiritstone x1 7,499 7,499", "Spiritstone ×1 @ 7,499"),
            ("Spiritstone x10 7,520 75,200", "Spiritstone ×10 @ 7,520"),
            ("Spiritstone ×5 7,600 38,000", "Spiritstone ×5 @ 7,600"),
            ("Raw Leather x20 14,949 298,980", "Raw Leather ×20 @ 14,949"),
            ("Orichalcum Ore 1 1,950 1,950", "Orichalcum Ore ×1 @ 1,950"),
            ("Fine Odyle x2 18,9OO 37,800", "Fine Odyle ×2 @ 18,900"),
            ("Fresh Fruit x3 4,2OO 12,600", "Fresh Fruit ×3 @ 4,200"),
            ("Orichalcurn Ore x3 1,950 5,850", "Orichalcum Ore ×3 @ 1,950"),
            ("Ruby Gemstone x1 12,000 12,000 Kina", "Ruby Gemstone ×1 @ 12,000"),
            ("Expert's Refining Stone x1 71,777 71,777 Zandr 23h", "Expert's Refining Stone ×1 @ 71,777"),
            ("Thick hide x20 1,100 22,000 Sakukun", "Thick hide ×20 @ 1,100"),
            ("Radiant Odyle Lv. 10 x1 45,000 45,000", "Radiant Odyle ×1 @ 45,000"),
            ("Enchantment Stone 15 x1 9,900 9,900", "Enchantment Stone 15 ×1 @ 9,900"),
            ("Spiritstone 7,499 7,499", "Spiritstone ×1 @ 7,499"),
            ("Raw Leather 14,949 298,980", "Raw Leather ×20 @ 14,949"),
            ("Spiritstone 1 500", "Spiritstone ×1 @ 500"),
            ("Spiritstone x10 7,520 75,000", "(ignored)"),
            ("Spiritstone 7,499", "(ignored)"),
            ("Item Quantity Unit Price Total Price", "(ignored)"),
            ("Acquired 1,240 Kina.", "(ignored)"),
            ("[Vina] where did the filthy asmos go", "(ignored)"),
            ("Search x1 7,499 7,499", "(ignored)"),
            ("Market", "(ignored)")
        };
        bool ok = true;
        Console.WriteLine("Market parser, one line per row (a chosen area):");
        foreach (var (line, expect) in lines)
        {
            var got = parser.Parse(line)?.ToString() ?? "(ignored)";
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {line,-50} -> {got,-38} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }

        Console.WriteLine("\nMarket parser, column cells (the found table):");
        (Dictionary<string, string> cells, string expect)[] cells =
        {
            (new() { ["name"] = "Spiritstone", ["qty"] = "x10", ["unit"] = "7,520", ["total"] = "75,200" }, "Spiritstone ×10 @ 7,520"),
            (new() { ["name"] = "Spiritstone", ["qty"] = "x10", ["unit"] = "7,520", ["total"] = "75,000" }, "(ignored)"),
            (new() { ["name"] = "Raw Leather", ["unit"] = "14,949", ["total"] = "298,980" }, "Raw Leather ×20 @ 14,949"),
            (new() { ["name"] = "Orichalcurn Ore", ["qty"] = "3", ["unit"] = "1,95O" }, "Orichalcum Ore ×3 @ 1,950"),
            (new() { ["name"] = "Spiritstone", ["unit"] = "7,499" }, "(ignored)"),
            (new() { ["name"] = "Unit Price", ["qty"] = "Quantity", ["unit"] = "Total" }, "(ignored)")
        };
        foreach (var (c, expect) in cells)
        {
            var got = parser.ParseCells(c)?.ToString() ?? "(ignored)";
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  {string.Join(" | ", c.Select(kv => kv.Key + "=" + kv.Value)),-50} -> {got,-38} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        // whole Market rows read as one name (2026-10-28): the reader's board fold, and the name check behind it
        ok &= MarketReadTests.Run(parser, items);

        Console.WriteLine("\nServer keys:");
        foreach (var (server, expect) in new[] { ("Siel (Elyos)", "na_e-siel-elyos"), ("  Israphel / Asmodian ", "na_e-israphel-asmodian"), ("", "na_e") })
        {
            var got = ServerKeys.Build("na_e", server);
            bool pass = got == expect; ok &= pass;
            Console.WriteLine($"  \"{server}\" -> {got,-28} {(pass ? "ok" : "MISMATCH, expected " + expect)}");
        }
        Console.WriteLine("\nServer roster:");
        var roster = Servers.All.ToList();
        var rosterKeys = roster.Select(x => x.Key).ToList();
        bool rosterOk = roster.Count == 106 && rosterKeys.Distinct().Count() == rosterKeys.Count
                     && rosterKeys.All(k => System.Text.RegularExpressions.Regex.IsMatch(k, @"^[a-z_]+-[a-z]+-(elyos|asmodian)$"))
                     && Servers.Find("na_e", "Siel (Elyos)")?.Key == "na_e-siel-elyos"
                     && Servers.Find("eu", "Tiamat (Elyos)")?.Key == "eu-tiamat-elyos" && Servers.Find("eu", "Indnath (Asmodian)")?.Key == "eu-indnath-asmodian";
        ok &= rosterOk;
        Console.WriteLine($"  {roster.Count} servers in {Servers.Regions.Length} regions, keys {rosterKeys[0]} .. {rosterKeys[^1]}  {(rosterOk ? "ok" : "MISMATCH: expected 106 distinct well-formed keys")}");
        Console.WriteLine("\nPrice uploads (what is queued, and what each answer from the site does to the queue):");
        ok &= PriceUploadTests(items);
        Console.WriteLine("\nPlayer features (best crafts, where to farm, gear score, price alerts):");
        ok &= PlayerTests.Run();
        Console.WriteLine("\nBound crafts (materials you hold bound cost nothing; what they make keeps its value):");
        ok &= BoundCraftTests(items);
        Console.WriteLine(ok ? "\nAll market cases passed." : "\nMarket mismatch, see above.");
        return ok ? 0 : 1;
    }

    /// <summary>
    /// Steven, 2026-11-12: "prices for crafting are still SO off i cant be losing 500m on bound items to make manastones";
    /// "the point is that they cant even be sold". Siel's board that day: Lesser Manastone 55,542, Spiritstone Powder 230,
    /// Intermediate Manastone 51,220, Superior Manastone 900,000; Professional Ink (Bound) 1,200 at the NPC. Once his bound
    /// Lesser Manastones are picked up, the Intermediate Manastone craft costs its powder and ink only. 2026-11-13, Steven:
    /// "The guard shouldn't be bound": his five Orichalcum Guards took his bound Refining Stones and came out tradeable, so
    /// what a craft makes from bound stock keeps its Market value (0.10.59 to 0.10.67 valued it at nothing, as bound).
    /// </summary>
    static bool BoundCraftTests(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, string got, string expect) { bool pass = got == expect; ok &= pass; Console.WriteLine($"  {what,-78} -> {got} {(pass ? "ok" : "MISMATCH, expected " + expect)}"); }
        var keep = PriceBook.PathOverride;
        var tmp = Path.Combine(Path.GetTempPath(), "KinahLedger-bound-crafts-" + Environment.ProcessId);
        try
        {
            Directory.CreateDirectory(tmp);
            PriceBook.PathOverride = Path.Combine(tmp, "prices.json"); PriceBook.Reset();
            PriceBook.SetBoardQuotes(PriceBook.ParseQuotes("{\"items\":[" + string.Join(",", new[] { ("Lesser Manastone", 55542), ("Spiritstone Powder", 230), ("Intermediate Manastone", 51220), ("Superior Manastone", 900000) }
                .Select(p => $"{{\"item\":\"{p.Item1}\",\"price\":{p.Item2},\"price_from\":\"feed\",\"readings\":20,\"sure\":true}}")) + "]}", null));
            string Cost(string output) => RecipeBook.CostPerTry(output, 0, out _, out _, out _) is long c ? c.ToString("N0") : "-";
            Check("before: an Intermediate Manastone try at the Market's prices, not bound", $"{Cost("Intermediate Manastone")} {RecipeBook.MadeFromBound("Intermediate Manastone")}", "280,800 False");
            // a bound powder from a quest: powder is free, but the Manastone isn't a bound craft (its main material is the Manastone)
            var powder = PriceBook.NoteBoundHeld(new[] { "Spiritstone Powder (Bound)" });
            Check("a bound powder alone: powder costs nothing, not made from bound stock", $"{Cost("Intermediate Manastone")} {RecipeBook.MadeFromBound("Intermediate Manastone")} {string.Join(",", powder)}", "280,110 False Spiritstone Powder");
            var added = PriceBook.NoteBoundHeld(new[] { "Lesser Manastone (Bound)", "Lesser Manastone (Bound)", "Spiritstone Powder (Bound)" });
            Check("bound Lesser Manastones picked up: the try costs the NPC's ink, made from bound stock", $"{Cost("Intermediate Manastone")} {RecipeBook.MadeFromBound("Intermediate Manastone")} {string.Join(",", added)}", "2,400 True Lesser Manastone");
            Check("  Superior Manastone stays a Market craft until bound Intermediates are picked up", $"{RecipeBook.MadeFromBound("Superior Manastone")} {RecipeBook.BoundMain("Superior Manastone")}", "False Intermediate Manastone");
            PriceBook.Reset();
            Check("  the bound stock is kept on this PC (read back after a restart)", $"{PriceBook.BoundHeld("Lesser Manastone")} {PriceBook.Farmed("Lesser Manastone")} {File.Exists(Path.Combine(tmp, "bound-held.json"))}", "True True True");
            PriceBook.SetFarmed("Lesser Manastone", false);
            Check("  unticking I have these lets it go: Market price again", $"{Cost("Intermediate Manastone")} {RecipeBook.MadeFromBound("Intermediate Manastone")}", "280,110 False");

            // Steven's 2026-11-13 18:19:58 queue of 5 Orichalcum Guard (reads.log): his bound Refining Stones from the 18:05
            // event cards, noted at 18:20:37 ("crafting: bound Refining Stone picked up"), five races counted. Steven had no
            // guards before the queue and 5 after, none bound. The guards sell: the Crafting part values them at the Market's
            // price, and only the stones cost nothing
            PriceBook.Reset();
            PriceBook.SetBoardQuotes(PriceBook.ParseQuotes("{\"items\":[" + string.Join(",", new[] { ("Orichalcum Guard", 60000), ("Orichalcum Ingot", 3000), ("Refining Stone", 2000), ("Odyle", 1500) }
                .Select(p => $"{{\"item\":\"{p.Item1}\",\"price\":{p.Item2},\"price_from\":\"feed\",\"readings\":20,\"sure\":true}}")) + "]}", null));
            Check("Orichalcum Guard before the bound stones: ingots, stones and Odyle at the Market's prices", $"{Cost("Orichalcum Guard")} {RecipeBook.MadeFromBound("Orichalcum Guard")} {RecipeBook.BoundMain("Orichalcum Guard")}", "22,000 False Refining Stone");
            var gs = new TrackerSession(null, new Settings(), items, "Test"); gs.Engine.SetZone("Ellun River Midstream");
            static DateTime G(int m, double s) => new DateTime(2026, 11, 13, 23, m, 0, DateTimeKind.Utc).AddSeconds(s);   // 18:mm, UTC-5
            gs.PanelLook(G(19, 58.8), true, false, new[] { "Crafting in Progress 1 / 5", "Orichalcum Guard (Novice Lv. 5)" });
            foreach (var at in new[] { G(20, 4.7), G(20, 12.6), G(20, 27.4) }) gs.PanelBars(at, true, false);
            var stones = PriceBook.NoteBoundHeld(new[] { "Refining Stone (Bound)" });
            foreach (var at in new[] { G(20, 38.8), G(20, 46.8) }) gs.PanelBars(at, true, false);
            for (int qi = 0; qi < 14; qi++) gs.PanelLook(G(20, 50.9).AddSeconds(qi * 0.4), false, false, null);
            var sums = MainWindow.SumCrafts(gs.CraftView);
            Check("...the bound stones picked up: they cost nothing, the guard is made from bound stock", $"{Cost("Orichalcum Guard")} {RecipeBook.MadeFromBound("Orichalcum Guard")} {string.Join(",", stones)}", "12,000 True Refining Stone");
            Check("...the five guards are not bound: worth 5 at the Market's price after its cut, spent the ingots and Odyle",
                $"{sums.Ok}/{sums.Tries} spent {sums.Spent:N0} worth {sums.Worth:N0} profit {sums.Worth - sums.Spent:N0}",
                $"5/5 spent 60,000 worth {Math.Round(60000 * 5 * PriceBook.SellerKeeps):N0} profit {Math.Round(60000 * 5 * PriceBook.SellerKeeps) - 60000:N0}");
        }
        finally { PriceBook.PathOverride = keep; PriceBook.Reset(); try { Directory.Delete(tmp, true); } catch (IOException) { } }
        return ok;
    }

    /// <summary>
    /// The price queue against a fake site (2026-10-28): an ask the site can't take is never queued; a 4xx other than 408
    /// and 429 drops its batch for good; a 5xx keeps it for the next try; a 429 keeps it and holds every send for the site's
    /// retry-after. Before, one refused batch stayed at the front of the queue and was resent every ten seconds forever.
    /// </summary>
    static bool PriceUploadTests(ItemDictionary items)
    {
        bool ok = true;
        void Check(string what, bool pass) { ok &= pass; Console.WriteLine($"  {what,-78} {(pass ? "ok" : "MISMATCH")}"); }

        var row = "0 6576 0 6,576 2d 23h 0 6577 0 6,577 2d 22h 0 6577 0 6,577 2d 23h 0 6577 0 6,577 2d 23h";
        Check("a Market row read whole as the name (over 64 characters) can't be shared", !MarketCapture.Shareable(row, 6576, 1));
        Check("a name of 64 characters can", MarketCapture.Shareable(new string('a', 64), 1, 1));
        Check("a price of 0 or over 10^12, a stack of 0 or over 100,000, a control character can't",
            !MarketCapture.Shareable("Spiritstone", 0, 1) && !MarketCapture.Shareable("Spiritstone", 1_000_000_000_001, 1)
            && !MarketCapture.Shareable("Spiritstone", 1, 0) && !MarketCapture.Shareable("Spiritstone", 1, 100_001)
            && !MarketCapture.Shareable("Spirit\u0001stone", 1, 1) && !MarketCapture.Shareable("  ", 1, 1));

        Check("400, 404 and 413 are refused for good; 408, 429, 500 and no connection may pass",
            new SendResult(false, 400, null, "").Refused && new SendResult(false, 404, null, "").Refused && new SendResult(false, 413, null, "").Refused
            && !new SendResult(false, 408, null, "").Refused && !new SendResult(false, 429, null, "").Refused
            && !new SendResult(false, 500, null, "").Refused && !SendResult.NoConnection.Refused && !new SendResult(true, 202, null, "").Refused);
        Check("the field a refusal names is read from its body",
            new SendResult(false, 400, null, "{\"ok\":false,\"error\":\"expected an item name or id\",\"field\":\"asks[3].item\"}").Field == "asks[3].item"
            && new SendResult(false, 400, null, "not json").Field == "" && new SendResult(false, 400, null, "{\"field\":3}").Field == "");
        using (var r429 = new HttpResponseMessage((System.Net.HttpStatusCode)429))
        {
            r429.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(37));
            using var rLong = new HttpResponseMessage((System.Net.HttpStatusCode)429);
            rLong.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(5));
            using var rNone = new HttpResponseMessage((System.Net.HttpStatusCode)429);
            Check("retry-after: 37 s is 37 s, 5 hours is capped at one, none is none",
                Uploader.RetryAfterOf(r429) == TimeSpan.FromSeconds(37) && Uploader.RetryAfterOf(rLong) == Uploader.MaxRetryAfter && Uploader.RetryAfterOf(rNone) == null);
        }

        var answers = new Queue<SendResult>();
        int sends = 0; PriceBatch? last = null;
        var m = new MarketCapture(new Settings(), items, null, "Siel (Elyos)")
        {
            Send = (b, _) => { sends++; last = b; return Task.FromResult(answers.Count > 0 ? answers.Dequeue() : new SendResult(true, 202, null, "{\"ok\":true}")); }
        };
        bool Flush() => Task.Run(() => m.FlushAsync()).GetAwaiter().GetResult();

        m.QueueTyped(row, 6576);
        Check("such a name is counted and never queued", m.Pending == 0 && m.Unshareable == 1);

        m.QueueTyped("Spiritstone", 7499); m.QueueTyped("Raw Leather", 14949);
        answers.Enqueue(new SendResult(false, 400, null, "{\"ok\":false,\"error\":\"expected an item name or id\",\"field\":\"asks[1].item\"}"));
        Check("a 400 drops the batch: nothing is left to send again", !Flush() && m.Pending == 0 && m.Refused == 2 && sends == 1);
        Check("  the window says what the site named", m.LastError.Contains("400 asks[1].item"));
        Check("  the next flush sends nothing", !Flush() && sends == 1);
        m.QueueTyped("Spiritstone", 7500);
        Check("  and the next price goes out alone", Flush() && sends == 2 && last?.asks.Count == 1 && m.Shared == 1 && m.LastError == "");

        m.QueueTyped("Spiritstone", 7501);
        answers.Enqueue(new SendResult(false, 503, null, ""));
        Check("a 503 keeps the batch for the next try", !Flush() && m.Pending == 1 && m.Refused == 2);
        Check("  which sends it", Flush() && m.Pending == 0 && sends == 4 && m.Shared == 2);

        m.QueueTyped("Spiritstone", 7502);
        answers.Enqueue(new SendResult(false, 429, TimeSpan.FromSeconds(30), "{\"ok\":false,\"retry_after\":30}"));
        Check("a 429 keeps the batch", !Flush() && m.Pending == 1 && sends == 5);
        Check("  and nothing goes out until its retry-after is over", !m.FlushDue && !Flush() && sends == 5 && m.LastError.Contains("30 s"));

        // 2026-11-10 (Steven: "opening the market with the tracker running doesn't do anything"): the live read of an item's
        // listings under the main board's headers. They are read, named for the item line above, and queued for the site when
        // within 3x of the board's price; one far off it stays on this PC. The Market counts as open while they show.
        var keepPrices = PriceBook.PathOverride; var listingDir = TestTemp.Path("KinahLedger-market-listing"); Directory.CreateDirectory(listingDir);
        PriceBook.PathOverride = Path.Combine(listingDir, "prices.json"); PriceBook.Reset();
        try
        {
            PriceBook.SetBoardQuotes(PriceBook.ParseQuotes("{\"items\":[{\"item\":\"Raw Leather\",\"price\":16500,\"price_from\":\"feed\",\"readings\":30,\"sure\":true}]}", null));
            var L = (Func<int, int, (string, int, int)[], OcrLineBox>)((y, h, w) => MarketReadTests.Line(y, h, w));
            var screen = new List<OcrLineBox>
            {
                L(200, 20, new[] { ("Grade", 300, 60), ("Item", 420, 40), ("Sales", 900, 50), ("List", 955, 35), ("Lowest", 1150, 60), ("Sale", 1215, 40), ("Price", 1260, 50) }),
                L(360, 20, new[] { ("Raw", 450, 30), ("Leather", 484, 60) }),
                L(400, 20, new[] { ("16,799", 430, 60), ("16,799", 560, 60), ("2d", 700, 20), ("23h", 724, 30) }),
                L(440, 20, new[] { ("16,799", 430, 60), ("537,568", 560, 70), ("2d", 700, 20), ("23h", 724, 30), ("32", 1200, 20) }),
                L(480, 20, new[] { ("17,000", 430, 60), ("34,000", 560, 60), ("2d", 700, 20), ("22h", 724, 30) }),
                L(520, 20, new[] { ("1,500", 430, 60), ("1,500", 560, 60), ("2d", 700, 20), ("21h", 724, 30) }),
            };
            var lm = new MarketCapture(new Settings(), items, null, "Siel (Elyos)") { Send = (b, _) => Task.FromResult(new SendResult(true, 202, null, "{\"ok\":true}")), Read = (r, sc, bo) => Task.FromResult(screen) };
            var frame = new System.Drawing.Rectangle(0, 0, 1920, 1080);
            Task.Run(() => lm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check("an item's listings are read live and queued for the site", lm.Pending == 3 && lm.AsksSeen == 3 && lm.LastAsk.StartsWith("Raw Leather"));
            Check("  one 10x under the board's price stays on this PC", lm.OffBoard == 1);
            Check("  and the Market counts as open", lm.Detected && (DateTime.UtcNow - lm.SeenAt).TotalSeconds < 5);
            Check("  the drops take the lowest of them", PriceBook.QuoteOf("Raw Leather")?.Price == 16_799);
            screen.RemoveAt(1);
            var before = lm.Pending;
            Task.Run(() => lm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check("listings with no item line above them queue nothing, and the Market stays open", lm.Pending == before && lm.Detected);

            // the Main tab's search results (market-shots\20261111-135300.png, Steven: "it just says nothing read yet while im in
            // the market window"; "the lowest price should be what is considered"): headers Item, "Sale Price Per It…", Sale
            // Price, Time Left; each row named, the icon's stack count under the name's start; the names start half a column
            // left of "Item". Only the lowest price per item is sent.
            var mainTab = new List<OcrLineBox>
            {
                L(158, 12, new[] { ("Item", 671, 26), ("Sale", 1160, 30), ("Price", 1193, 36), ("Per", 1232, 22), ("It...", 1257, 26), ("Sale", 1332, 30), ("Price", 1365, 36), ("Time", 1479, 32), ("Left", 1514, 28) }),
                L(220, 14, new[] { ("Fresh", 333, 40), ("Raw", 378, 28), ("Meat", 410, 36), ("643", 1151, 26), ("25,720", 1311, 46), ("2d", 1492, 18), ("19h", 1513, 26) }),
                L(240, 9, new[] { ("40", 308, 14) }),
                L(301, 14, new[] { ("Fresh", 333, 40), ("Raw", 378, 28), ("Meat", 410, 36), ("849", 1151, 26), ("78,108", 1311, 46), ("1d", 1492, 18), ("12h", 1513, 26) }),
                L(321, 9, new[] { ("92", 308, 14) }),
                L(382, 14, new[] { ("Fresh", 333, 40), ("Raw", 378, 28), ("Meat", 410, 36), ("678", 1151, 26), ("80,682", 1311, 46), ("2d", 1492, 18), ("7h", 1513, 20) }),
                L(402, 9, new[] { ("119", 306, 18) }),
            };
            var (mainLayout, mainNote) = MarketLocator.Detect(frame, mainTab);
            var mm = new MarketCapture(new Settings(), items, null, "Siel (Elyos)") { Send = (b, _) => Task.FromResult(new SendResult(true, 202, null, "{\"ok\":true}")), Read = (r, sc, bo) => Task.FromResult(mainTab) };
            Task.Run(() => mm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check($"the Main tab's search results are found ({mainNote})", mainLayout?.Kinds is { } mk && mk.SequenceEqual(new[] { "name", "unit", "total", "time" }) && mainLayout.Table.Left < 333);
            Check($"  each listing is read, only the lowest is sent ({mm.Pending} queued, {mm.LastAsk})", mm.Pending == 1 && mm.AsksSeen == 1 && mm.LastAsk.StartsWith("Fresh Raw Meat") && mm.LastAsk.Contains("643"));
            Check("  and the drops take it", PriceBook.QuoteOf("Fresh Raw Meat")?.Price == 643);
            // the board's headers seen for a moment, then the search results: unnamed listings under the board's layout send
            // the reader to look for the table again, and the next read finds the Main tab's own
            var shown = screen;
            var mh = new MarketCapture(new Settings(), items, null, "Siel (Elyos)") { Send = (b, _) => Task.FromResult(new SendResult(true, 202, null, "{\"ok\":true}")), Read = (r, sc, bo) => Task.FromResult(shown) };
            Task.Run(() => mh.TickAsync(frame, 1)).GetAwaiter().GetResult();
            bool lostBoard = mh.Layout == null && mh.Pending == 0;
            shown = mainTab;
            Task.Run(() => mh.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check($"  a board layout that reads only unnamed listings gives way to the search results ({lostBoard}, {mh.Pending} queued)", lostBoard && mh.Pending == 1 && mh.Layout?.Kinds?.Contains("unit") == true);

            // the World Market (1.0.73; Steven, 2026-12-06: "compare world market vs server prices"): its asks go to the site in a
            // batch of their own under the region and faction's World Market key, and never price this server or the drops
            Check("the World Market's key is the region's and the faction's",
                ServerKeys.World("na_e", "Siel (Elyos)") == "na_e-world-elyos" && ServerKeys.World("eu", "Israphel (Asmodian)") == "eu-world-asmodian" && ServerKeys.World("na_e", "Siel") == null);
            var worldScreen = new List<OcrLineBox>
            {
                L(140, 20, new[] { ("World", 420, 70), ("Market", 494, 90) }),
                L(200, 20, new[] { ("Item", 420, 40), ("Quantity", 900, 80), ("Unit", 1050, 40), ("Price", 1094, 50), ("Total", 1250, 50), ("Price", 1304, 50) }),
                L(240, 20, new[] { ("Raw", 450, 30), ("Leather", 484, 60), ("5", 930, 20), ("15,000", 1080, 60), ("75,000", 1270, 60), ("2d", 1380, 20), ("23h", 1404, 30) }),
                L(280, 20, new[] { ("Raw", 450, 30), ("Leather", 484, 60), ("20", 930, 20), ("15,400", 1080, 60), ("308,000", 1270, 70), ("1d", 1380, 20), ("4h", 1404, 30) }),
            };
            var wsent = new List<PriceBatch>();
            var wm = new MarketCapture(new Settings(), items, null, "Siel (Elyos)") { Send = (b, _) => { wsent.Add(b); return Task.FromResult(new SendResult(true, 202, null, "{\"ok\":true}")); }, Read = (r, sc, bo) => Task.FromResult(worldScreen) };
            var boardBefore = PriceBook.QuoteOf("Raw Leather")?.Price;
            Task.Run(() => wm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check($"World Market listings are read and queued, the lowest per item ({wm.Pending} queued, {wm.WorldRead} read)", wm.Layout?.World == true && wm.Pending == 1 && wm.WorldRead == 1 && wm.Detected);
            Check("  and never price this server's drops", PriceBook.QuoteOf("Raw Leather")?.Price == boardBefore);
            Task.Run(() => wm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            Check("  the same ask seen again is not queued twice", wm.Pending == 1);
            Check("  they go out alone, under the World Market's key",
                Task.Run(() => wm.FlushAsync()).GetAwaiter().GetResult() && wsent.Count == 1 && wsent[0].server_key == "na_e-world-elyos" && wsent[0].asks.Count == 1 && wsent[0].asks[0].unit_price == 15_000 && wm.WorldShared == 1 && wm.Pending == 0);
            wm.QueueTyped("Spiritstone", 7_600);
            Task.Run(() => wm.TickAsync(frame, 1)).GetAwaiter().GetResult();
            var shareWorld = Task.Run(() => wm.ShareNowAsync(frame, 1)).GetAwaiter().GetResult();
            Check($"  a server price and a World Market one in the same flush go in two batches ({string.Join(", ", wsent.Skip(1).Select(b => b.server_key + ":" + b.asks.Count))})",
                wsent.Count == 3 && wsent[1].server_key == "na_e-siel-elyos" && wsent[1].asks.All(a => a.item == "Spiritstone") && wsent[2].server_key == "na_e-world-elyos" && wsent[2].asks.All(a => a.item == "Raw Leather"));
            Check($"  Share on the World Market sends it again and says where it went ({shareWorld.Note})", shareWorld.Sent && shareWorld.Asks == 1 && shareWorld.Note.Contains("World Market"));
        }
        finally { PriceBook.PathOverride = keepPrices; PriceBook.Reset(); }
        return ok;
    }

    /// <summary>Runs the Market locator and reader over a screenshot: what it finds, where, and what each row parses to.</summary>
    static int MarketImage(Settings s, MarketParser parser, string image, Dictionary<string, string> o)
    {
        using var bmp = Task.Run(() => ScreenReader.LoadAsync(image)).GetAwaiter().GetResult();
        var whole = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
        var game = RegionStore.Parse(o.GetValueOrDefault("game")) ?? whole;
        MarketLocator.Reader read = async (region, scale, boost) =>
        {
            var r = System.Drawing.Rectangle.Intersect(region, whole);
            if (r.Width < 2 || r.Height < 2) return new List<OcrLineBox>();
            using var crop = bmp.Clone(r, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            return await ScreenReader.ReadBoxesAsync(crop, r.Location, scale, boost);
        };
        Console.WriteLine($"{image}: {bmp.Width} × {bmp.Height}; game frame {game.Width} × {game.Height} at {game.X}, {game.Y}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (layout, note) = Task.Run(() => MarketLocator.DetectAsync(game, read)).GetAwaiter().GetResult();
        Console.WriteLine($"Locator: {note} ({sw.ElapsedMilliseconds} ms)");
        if (layout == null && RegionStore.Parse(o.GetValueOrDefault("region")) is { } manual) { layout = MarketLayout.FromRegion(manual); Console.WriteLine($"Reading the given area as a chosen one: {layout}"); }
        if (layout == null) { Console.WriteLine("No table to read. Pass --region x,y,w,h to read an area the way a chosen one is read."); return 1; }
        var rows = Task.Run(() => MarketReader.ReadRowsAsync(layout, s.Ocr.Scale, read)).GetAwaiter().GetResult();
        int asks = 0;
        Console.WriteLine($"{rows.Count} row(s):");
        foreach (var row in rows)
        {
            var ask = parser.Parse(row);
            if (ask != null) asks++;
            Console.WriteLine($"  {row.Flat,-60} -> {(ask == null ? "(ignored)" : ask + (ask.Known ? "" : "  (not a known item name)"))}");
        }
        Console.WriteLine($"{asks} ask(s) parsed.");
        return asks > 0 ? 0 : 1;
    }

    static string Describe(GameEvent ev, ItemDictionary items) => ev switch
    {
        KinahChanged k => $"Kinah {(k.Delta >= 0 ? "+" : "")}{k.Delta:N0}{(k.Bound ? " (bound)" : "")}",
        ItemAcquired a => $"{items.NameOf(a.ItemId)} ×{a.Count}{(a.Bound ? " (bound)" : "")}",
        MobKilled => "kill",
        CurrencyGained c => $"{c.Name} +{c.Amount:N0}" + (c.Name.EndsWith("Soul Points", StringComparison.OrdinalIgnoreCase) ? " (counts as a kill, not a drop)" : ""),
        PetCrystal p => $"pet: {p.Name} ×{p.Count} (Pets table, by zone; not a drop)",
        RewardReceived r => $"reward: {r.Name} ×{r.Count} (skipped)",
        GatherFailed f => $"{f.Skill} failed (node attempt, no yield)",
        MarketSold s => $"sold: {s.Item} ×{s.Qty} for {s.Total:N0}" + (s.World ? " (World Market)" : ""),
        MarketListed l => $"listed: {l.Item} ×{l.Qty}" + (l.Price > 0 ? $" for {l.Price:N0}" : "") + (l.World ? " (World Market)" : ""),
        MarketExpired x => $"expired: {x.Item} ×{x.Qty}" + (x.World ? " (World Market)" : ""),
        CraftResult c => $"craft {(c.Ok ? "ok" : "failed")}: {(c.Item.Length > 0 ? c.Item : "?")}",
        EnchantResult en => $"enchant {(en.Ok ? "ok" : "failed")}: {(en.Item.Length > 0 ? en.Item : "?")} +{(en.From >= 0 ? en.From.ToString() : "?")} → +{(en.To >= 0 ? en.To.ToString() : "?")}",
        _ => ev.GetType().Name
    };

    static int Watch(Settings s, Dictionary<string, string> o)
    {
        var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
        var activity = o.GetValueOrDefault("activity") ?? s.Ocr.Activity;
        int? interval = int.TryParse(o.GetValueOrDefault("interval"), out var iv) ? iv : null;
        var manual = RegionStore.Parse(o.GetValueOrDefault("region")) ?? (o.ContainsKey("auto") ? null : RegionStore.Load());
        var session = new TrackerSession(manual, s, items, activity, interval);
        var prefs = UserPrefs.Load();
        session.RegionKey = prefs.Region; session.Server = o.GetValueOrDefault("server") ?? prefs.Server;
        var watcher = MarketWatcher(s, items, o);
        var engine = session.Engine;
        session.StartAsync().GetAwaiter().GetResult();
        watcher.Start();
        Console.WriteLine($"Watching {session.Region} every {interval ?? s.Ocr.IntervalMs} ms. Activity: {activity}. Zone: {session.Zone ?? "not read"}. Items known: {items.Count}. (The on-screen panel is only in the window app.)");
        if (watcher.Market.Enabled) Console.WriteLine(MarketIntro(watcher));
        if (s.Upload.Enabled && !string.IsNullOrWhiteSpace(s.Upload.Endpoint))
            Console.WriteLine($"When you stop, this run's totals go anonymously to {s.Upload.Endpoint}: server {ServerKeys.Build(session.RegionKey.Length > 0 ? session.RegionKey : s.Region, session.Server)}, activity, gear bracket, minutes, kills, kinah, item counts and a random install ID.");
        Console.WriteLine("Ctrl+C to stop.");

        var stop = false;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop = true; };
        var view = new ConsoleView(engine, () => session.Activity, () => $"reads {session.Reads}  skipped {session.Unaligned}  empty {session.Empty}" + (session.LastError.Length > 0 ? "  " + session.LastError : "") + (watcher.Market.Enabled ? $"  market: {watcher.Market.AsksSeen} asks, {watcher.Market.Shared} shared" : ""));
        while (!stop) { view.Render(); Thread.Sleep(1000); }
        session.StopAsync().GetAwaiter().GetResult();
        watcher.StopAsync().GetAwaiter().GetResult();
        view.Render();
        if (watcher.Market.Enabled) Console.WriteLine("Market: " + watcher.Market.Status);

        if (!session.Eligible) { Console.WriteLine("Run too short or empty; nothing uploaded."); return 0; }
        var sent = session.UploadAsync(s).GetAwaiter().GetResult();
        Console.WriteLine((sent ? "Run shared anonymously." : "Run kept on this PC.") + $" Activity: {session.Activity}.");
        return 0;
    }

    /// <summary>The always-on Market reader as the window runs it: the saved switch and area, the server from --server or the saved one.</summary>
    static GameWatcher MarketWatcher(Settings s, ItemDictionary items, Dictionary<string, string> o)
    {
        var prefs = UserPrefs.Load();
        var w = new GameWatcher(s, items, prefs.ManualMarket ? RegionStore.Load(RegionStore.MarketFile) : null, null, o.GetValueOrDefault("server") ?? prefs.Server);
        if (prefs.Region.Length > 0) w.Market.Region = prefs.Region;
        w.Market.Enabled = s.Market.Enabled && prefs.Share && !o.ContainsKey("no-market");
        return w;
    }

    static string MarketIntro(GameWatcher w) =>
        $"Market prices: read whenever the Market is open, server \"{w.Market.Server}\" ({(w.Market.Server.Length == 0 ? "none: asks are read but not sent; pass --server" : w.Market.ServerKey)}). --no-market turns it off.";

    /// <summary>Only the Market reader, no farming run: what the window does in the background, for testing it on its own.</summary>
    static int MarketWatch(Settings s, Dictionary<string, string> o)
    {
        var items = ItemDictionary.LoadOrEmpty(s.ItemsFile);
        var watcher = MarketWatcher(s, items, o);
        if (!watcher.Market.Enabled) { Console.WriteLine("Market reading is off (settings, the Share switch, or --no-market)."); return 1; }
        watcher.Start();
        Console.WriteLine(MarketIntro(watcher));
        Console.WriteLine("Open the Market in the game. Ctrl+C to stop.");
        var stop = false;
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop = true; };
        string last = "";
        while (!stop)
        {
            var line = (watcher.GameRect == null ? "game not found · " : "") + watcher.Market.Status + (watcher.Market.LastAsk.Length > 0 ? " · last: " + watcher.Market.LastAsk : "") + (watcher.Market.Note.Length > 0 && !watcher.Market.Detected ? " · " + watcher.Market.Note : "");
            if (line != last) { Console.WriteLine($"{DateTime.Now:HH:mm:ss}  {line}"); last = line; }
            Thread.Sleep(1000);
        }
        watcher.StopAsync().GetAwaiter().GetResult();
        Console.WriteLine("Market: " + watcher.Market.Status);
        return 0;
    }

    static string Fk(double v) => Math.Abs(v) >= 1e6 ? $"{v / 1e6:0.00}M" : Math.Abs(v) >= 1e3 ? $"{v / 1e3:0}K" : $"{v:0}";
}
