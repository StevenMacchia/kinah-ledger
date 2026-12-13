using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using KinahLedger.Data;
using KinahLedger.Ocr;
using KinahLedger.Update;
using KinahLedger.Upload;

namespace KinahLedger.Session;

/// <summary>
/// `accuracy-test`: the accuracy pipeline's own checks (2026-10-23), beside parse-test. Reading health counters, the
/// misread names and what may leave the PC, the remote config's safe ranges and the staged rollout, layout fractions and
/// hints, crowd aliases, the rare-drop rule (always counted, second read, proof), the miscount pictures that may be sent
/// (never the chat), and the replay bank. Writes only to a scratch folder.
/// </summary>
public static class AccuracyTests
{
    public static int Run(Settings settings)
    {
        CrashLog.DirOverride = TestTemp.Path("KinahLedger-accuracy-test");
        Directory.CreateDirectory(CrashLog.DirOverride);
        RemoteConfig.PathOverride = Path.Combine(CrashLog.DirOverride, "remote-config.json");
        RemoteConfig.Current = RemoteConfig.BuiltIn;
        int fails = 0;
        void Check(string what, string got, string expect)
        {
            bool ok = got == expect;
            if (!ok) fails++;
            Console.WriteLine($"  {what,-62} -> {(got.Length > 48 ? got[..48] + "…" : got),-50} {(ok ? "ok" : "MISMATCH (expected " + expect + ")")}");
        }
        var items = ItemDictionary.LoadOrEmpty(settings.ItemsFile);

        Console.WriteLine("Names that may leave the PC:");
        Check("a misread item name", Accuracy.SafeName("Orichalcurn  Ore ") ?? "null", "orichalcurn ore");
        Check("a chat name in brackets", Accuracy.SafeName("[Bob] hello there") ?? "null", "null");
        Check("a message with a colon", Accuracy.SafeName("Bob: wts gear") ?? "null", "null");
        Check("a link", Accuracy.SafeName("www kinah shop com") ?? "null", "null");
        Check("too many words", Accuracy.SafeName("one two three four five six seven eight") ?? "null", "null");
        Check("too long", Accuracy.SafeName(new string('a', 49)) ?? "null", "null");
        Check("an item with an apostrophe and brackets", Accuracy.SafeName("Artisan's Refining Stone (Bound)") ?? "null", "artisan's refining stone (bound)");

        Console.WriteLine("Health counters and names, taken and put back:");
        Accuracy.Reset();
        Accuracy.Add("chat_reads", 10); Accuracy.Add("guessed"); Accuracy.AddReading(61.7);
        Accuracy.Name("Orichalcurn Ore", 610620013, "snapped"); Accuracy.Name("Orichalcurn Ore", 610620013, "snapped"); Accuracy.Name("[Bob] hi", null, "unknown");
        Accuracy.Layout(new LayoutReport(2560, 1440, 18, new[] { 0.01, 0.6, 0.2, 0.3 }, "found", false, false, "b1"));
        var rep = Accuracy.Take();
        Check("counters taken", $"{rep.Health.GetValueOrDefault("chat_reads")} {rep.Health.GetValueOrDefault("guessed")} {rep.Health.GetValueOrDefault("reading_s")}", "10 1 61");
        Check("names: one entry, counted twice, the chat line left out", string.Join(",", rep.Names.Select(n => $"{n.read}|{n.item}|{n.how}|{n.n}")), "orichalcurn ore|610620013|snapped|2");
        Check("the layout goes once", $"{rep.Layout != null} {Accuracy.Take().Layout != null}", "True False");
        Check("taken means started over", $"{Accuracy.Get("chat_reads")}", "0");
        Accuracy.Restore(rep);
        Check("a failed send puts it back", $"{Accuracy.Get("chat_reads")} {Accuracy.Take().Names.Count}", "10 1");
        Accuracy.Muted = true; Accuracy.Add("guessed"); Accuracy.Name("Fresh Frult", 1, "snapped"); Accuracy.Muted = false;
        Check("a second read's look-ups count nothing", $"{Accuracy.Get("guessed")} {Accuracy.Take().Names.Count}", "0 0");
        var payload = JsonSerializer.Serialize(AccuracyPayload.From(new AccuracyReport(new() { ["pickups"] = 3 }, new(), null), "abc"));
        Check("the payload: version, install, counters, nothing else", Regex(payload, "\"(\\w+)\":"), "app,install,health,pickups");
        OcrMemoryTests(Check);
        GridScaleTests.Run(Check, items);
        CaptureCardTests(Check);
        MeterTests(Check);

        Console.WriteLine("The parser and the dictionary report what they couldn't read exactly:");
        Accuracy.Reset();
        var p = new ChatParser(items);
        _ = p.Parse("Acquired Flarble Wossname.", DateTime.UtcNow).ToList();
        var r1 = Accuracy.Take();
        Check("a name no item is near: counted as unknown, not sent", $"{r1.Health.GetValueOrDefault("unknown")} {r1.Names.Count}", "1 0");
        _ = p.Parse("Orichalcurn Ore acquired.", DateTime.UtcNow).ToList();
        var r2 = Accuracy.Take();
        Check("a misread that snaps: reported with its item", string.Join(",", r2.Names.Select(n => $"{n.read}|{n.item}|{n.how}")), "orichalcurn ore|610620013|snapped");
        Check("...and counted", $"{r2.Health.GetValueOrDefault("snapped")}", "1");
        // 2026-10-25: "snapped 3586" in one report, one recipe name looked up by the window on every refresh
        var clock = new DateTime(2026, 10, 25, 20, 0, 0, DateTimeKind.Utc);
        Accuracy.Clock = () => clock;
        try
        {
            Accuracy.Reset();
            for (int i = 0; i < 40; i++) { _ = items.IdOf("Orichalcurn Ore"); _ = p.Parse("Orichalcurn Ore acquired.", clock).ToList(); clock = clock.AddSeconds(0.25); }
            var r3 = Accuracy.Take();
            Check("the same misread looked up 80 times in 10 s (a line still on screen): one line", $"{r3.Health.GetValueOrDefault("snapped")} {string.Join(",", r3.Names.Select(n => n.n))}", "1 1");
            clock = clock.AddSeconds(Accuracy.SameLineSeconds + 1);
            _ = items.IdOf("Orichalcurn Ore");
            Check("...and again after a pause: a new line", $"{Accuracy.Take().Health.GetValueOrDefault("snapped")}", "1");
        }
        finally { Accuracy.Clock = () => DateTime.UtcNow; }

        Console.WriteLine("Rare drops (Steven, 2026-10-23):");
        Check("an Epic item is rare", $"{RareGate.IsRare(items, 514310110, false)}", "True");
        Check("a Legend material is rare (the rule as written)", $"{RareGate.IsRare(items, 610511001, false)}", "True");
        RemoteConfig.Current = RemoteConfig.Parse("{\"rare\":{\"legend_materials\":false}}");
        Check("...unless the config keeps Legend for gear", $"{RareGate.IsRare(items, 610511001, false)} {RareGate.IsRare(items, 110140002, false)}", "False True");
        RemoteConfig.Current = RemoteConfig.BuiltIn;
        Check("a Common item isn't", $"{RareGate.IsRare(items, 610620013, false)}", "False");
        Check("...and no synthetic id is", $"{RareGate.IsRare(items, -5, true)}", "False");
        const string cut = "ctral Greatsword acquired.";
        var gp = new ChatParser(items) { Fighting = () => new[] { "Abandoned Daeva" }, Rare = _ => false };
        Check("a guess no table backs, not rare: held back as before", Item(gp.Parse(cut, DateTime.UtcNow), items), "nothing");
        gp.Rare = id => RareGate.IsRare(items, id, false);
        Check("the same guess at a Unique weapon: never held back", Item(gp.Parse(cut, DateTime.UtcNow), items), "Spectral Greatsword (guessed)");
        var guess = new ItemAcquired(DateTime.UtcNow, 110130007, 1, false) { Via = "chat · guessed" };
        var pend = new RareGate.Pending(guess, "chat", cut, DateTime.UtcNow);
        Check("second read agrees: confirmed", D(RareGate.Decide(pend, new RareGate.Second(110130007, "Spectral Greatsword acquired.", null), items), items), "Spectral Greatsword confirmed=True unconfirmed=False");
        Check("second read names another item exactly: that one", D(RareGate.Decide(pend, new RareGate.Second(110120001, "x", null), items), items), "Noble Dragon Lord Greatsword confirmed=True unconfirmed=False");
        Check("second read can't tell: counted as read, unconfirmed", D(RareGate.Decide(pend, new RareGate.Second(null, "", null), items), items), "Spectral Greatsword confirmed=False unconfirmed=True");
        Check("no picture to read again: the same", D(RareGate.Decide(pend, null, items), items), "Spectral Greatsword confirmed=False unconfirmed=True");
        var exact = new RareGate.Pending(guess with { Via = "chat" }, "chat", "", DateTime.UtcNow);
        Check("an exact read is never second-guessed", D(RareGate.Decide(exact, new RareGate.Second(110120001, "x", null), items), items), "Spectral Greatsword confirmed=True unconfirmed=False");

        // the session holds a rare pickup until its second read, and a replay (no picture) counts it at the next step
        Accuracy.Reset();
        var s = new TrackerSession(null, settings, items, "Test");
        var t0 = DateTime.UtcNow;
        // the first read of a session is what was already on screen; the pickup arrives in the reads after it
        s.ProcessChat(new List<string> { "Acquired 120 Kina." }, t0);
        for (int i = 1; i <= 4; i++) s.ProcessChat(new List<string> { "Acquired 120 Kina.", "Noble Dragon Lord Greatsword acquired." }, t0.AddSeconds(i * 0.4));
        s.FlushVotes(t0.AddSeconds(2));
        Check("an Epic pickup in the chat: counted once", $"{s.Engine.Items.Where(kv => items.NameOf(kv.Key) == "Noble Dragon Lord Greatsword").Sum(kv => kv.Value)} {s.RareCounted} {s.Rare.Waiting}", "1 1 0");
        var h = Accuracy.Take().Health;
        Check("...and in the health numbers", $"{h.GetValueOrDefault("rare_seen")} {h.GetValueOrDefault("pickups")}", "1 1");
        Check("a loot list row confirmed by a second read isn't 'unconfirmed'", $"{new ItemAcquired(t0, 1, 1, false) { Via = "loot list · confirmed by a second read" }.Unconfirmed}", "False");
        var proofDir = Path.Combine(CrashLog.DirOverride, "proof-test"); Directory.CreateDirectory(proofDir);
        File.WriteAllBytes(Path.Combine(proofDir, "20200101-000000-000-list-Old.png"), new byte[10]);
        File.SetLastWriteTime(Path.Combine(proofDir, "20200101-000000-000-list-Old.png"), DateTime.Now.AddDays(-90));
        File.WriteAllBytes(Path.Combine(proofDir, "notes.png"), new byte[10]);
        Check("old proof pictures go, other files stay", $"{RareGate.Prune(proofDir, DateTime.Now)} {File.Exists(Path.Combine(proofDir, "notes.png"))}", "1 True");
        var crop = RareGate.CropAround(new Rectangle(1100, 520, 200, 30), new Point(1000, 500), new Size(400, 300), withIcon: true);
        Check("a list row's proof holds its icon", $"{crop.X} {crop.Width}", "22 288");

        Console.WriteLine("Remote config: safe ranges, defaults, settings.json wins:");
        var c = RemoteConfig.Parse("{\"id\":\"c1\",\"ocr\":{\"scale\":99,\"target_text_px\":5,\"interval_ms\":\"fast\"},\"regions\":{\"id\":\"r2\",\"loot\":{\"left\":0.1,\"right\":-0.5}},\"words\":{\"craft_panel\":[]},\"kill\":{\"nameplates\":true,\"rm -rf\":true},\"rollout\":{\"version\":\"0.8.12\",\"percent\":250}}");
        Check("numbers held to their ranges", $"{c.Scale} {c.TargetTextPx} {c.IntervalMs}", "4 20 700");
        Check("a loot band turned inside out: the built-in one", $"{c.LootLeft} {c.LootRight}", "-0.42 -0.02");
        Check("an empty word list keeps the built-in words", string.Join(",", c.CraftPanelWords), "Crafting");
        Check("only known readers can be switched off", string.Join(",", c.Killed), "nameplates");
        Check("a percent over 100 is 100", $"{c.RolloutPercent}", "100");
        Check("the built-in config is what the tracker did before", $"{RemoteConfig.BuiltIn.Scale} {RemoteConfig.BuiltIn.TargetTextPx} {RemoteConfig.BuiltIn.IntervalMs} {RemoteConfig.BuiltIn.FightIntervalMs} {RemoteConfig.BuiltIn.LootLeft} {RemoteConfig.BuiltIn.LootBottom} {RemoteConfig.BuiltIn.Killed.Count}", "2 36 700 300 -0.42 0.3 0");
        var cfgS = new Settings();
        RemoteConfig.Parse("{\"ocr\":{\"scale\":3,\"target_text_px\":40}}").ApplyTo(cfgS, "{ \"ocr\": { \"Scale\": 2 } }");
        Check("settings.json's own value wins, the rest follow the site", $"{cfgS.Ocr.Scale} {cfgS.Ocr.TargetTextPx}", "2 40");
        File.WriteAllText(RemoteConfig.PathOverride, "not json");
        Check("a broken kept copy: the built-in config", RemoteConfig.LoadKept().Id, "built-in");
        Check("the config address follows upload.endpoint", RemoteConfig.UrlFor(new UploadSettings()) + " | " + RemoteConfig.UrlFor(new UploadSettings { Endpoint = "" }), "https://kinahledger.com/v1/config | ");

        Console.WriteLine("Staged rollout:");
        var v = new Version(0, 8, 12);
        Check("built in (no site): every update installs", $"{RemoteConfig.BuiltIn.AutoInstall(v, "x").Auto}", "True");
        Check("held: none installs on its own", $"{RemoteConfig.Parse("{\"rollout\":{\"version\":\"0.8.12\",\"percent\":50,\"hold\":true,\"reason\":\"unaligned reads up\"}}").AutoInstall(v, "x").Auto}", "False");
        var ten = RemoteConfig.Parse("{\"rollout\":{\"version\":\"0.8.12\",\"percent\":10}}");
        int inTen = Enumerable.Range(0, 2000).Count(i => ten.AutoInstall(v, "install-" + i).Auto);
        Check("10%: about a tenth of 2,000 installs", inTen is > 140 and < 260 ? "about a tenth" : inTen.ToString(), "about a tenth");
        Check("the same install, the same answer", $"{RemoteConfig.Bucket("abc", v) == RemoteConfig.Bucket("abc", v)} {RemoteConfig.Bucket("abc", v) is >= 0 and < 100}", "True True");
        Check("a version the site doesn't know yet: the default percent", $"{RemoteConfig.Parse("{\"rollout\":{\"version\":\"0.8.11\",\"percent\":10,\"default_percent\":0}}").AutoInstall(v, "x").Auto}", "False");
        Check("a rollout already past this version: installs", $"{RemoteConfig.Parse("{\"rollout\":{\"version\":\"0.8.13\",\"percent\":0}}").AutoInstall(v, "x").Auto}", "True");

        Console.WriteLine("Layout profiles:");
        var game = new Rectangle(100, 50, 2560, 1440);
        var chat = new Rectangle(130, 900, 600, 400);
        var fr = LayoutProfile.Fractions(chat, game);
        Check("fractions and back", $"{string.Join(",", fr)} -> {LayoutProfile.ToRect(fr, game)}", "0.0117,0.5903,0.2344,0.2778 -> {X=130,Y=900,Width=600,Height=400}");
        Check("a box in the top right is no chat", $"{LayoutProfile.Plausible(new[] { 0.7, 0.05, 0.2, 0.2 })} {LayoutProfile.Plausible(fr)}", "False True");
        Check("the text size key", $"{LayoutProfile.UiKey(24, 1440)} {LayoutProfile.UiKey(null, 1440)}", "18 0");
        var hints = AccuracyClient.ParseHints("{\"chat\":[{\"ui\":18,\"box\":[0.01,0.6,0.2,0.3],\"installs\":4},{\"ui\":20,\"box\":[0.9,0.9,0.5,0.5],\"installs\":9},{\"ui\":16,\"box\":[0.02,0.58,0.22,0.3],\"installs\":2}]}");
        Check("hints: impossible boxes dropped", $"{hints.Count}", "2");
        Check("the hint closest to this text size", $"{LayoutProfile.Best(hints, 17)?.Ui} {LayoutProfile.Best(hints, 0)?.Installs}", "18 4");
        Check("layout routes follow upload.endpoint", AccuracyClient.Url(new UploadSettings(), "layout"), "https://kinahledger.com/v1/layout");

        Console.WriteLine("Crowd aliases:");
        var al = ItemDictionary.LoadOrEmpty(settings.ItemsFile);
        al.LoadAliases(new MemoryStream(Encoding.UTF8.GetBytes("{\"aliases\":{\"orichalkum ore\":610620013,\"orichalcum ore\":110120001,\"zzzz qqqq\":424242424242}}")));
        Accuracy.Reset();
        Check("an alias counts as its item", al.NameOf(al.IdOf("Orichalkum Ore")), "Orichalcum Ore");
        Check("...and isn't reported as a misread", $"{Accuracy.Take().Names.Count}", "0");
        Check("a real name is never taken over", al.NameOf(al.IdOf("Orichalcum Ore")), "Orichalcum Ore");
        Check("an alias isn't an exact name, an unknown id is skipped", $"{al.IsExact("Orichalkum Ore")} {al.AliasCount}", "False 1");
        Check("the built-in alias list loads", $"{items.AliasCount >= 0}", "True");
        Check("the alias file is a data update", $"{DataFiles.Names.Contains("aliases.json")} {DataFiles.LooksRight("aliases.json", Encoding.UTF8.GetBytes("{\"aliases\":{\"a b c\":1}}"))}", "True True");

        Console.WriteLine("Miscount pictures that may be sent:");
        var rd = Path.Combine(CrashLog.DirOverride, "report-test"); if (Directory.Exists(rd)) Directory.Delete(rd, true);
        Directory.CreateDirectory(Path.Combine(rd, "frames"));
        using (var b = new Bitmap(20, 10)) foreach (var f in new[] { "chat-1.png", "loot-1.png", "craft-1.png" }) b.Save(Path.Combine(rd, "frames", f), System.Drawing.Imaging.ImageFormat.Png);
        File.WriteAllLines(Path.Combine(rd, "frames.jsonl"), new[]
        {
            "{\"t\":\"2026-10-23T10:00:00Z\",\"k\":\"chat\",\"f\":\"frames/chat-1.png\",\"x\":110,\"y\":900}",
            "{\"t\":\"2026-10-23T10:00:01Z\",\"k\":\"loot\",\"f\":\"frames/loot-1.png\",\"x\":1300,\"y\":700}",
            "{\"t\":\"2026-10-23T10:00:02Z\",\"k\":\"craft\",\"f\":\"frames/craft-1.png\",\"x\":1500,\"y\":1200}",
            "{\"t\":\"2026-10-23T10:00:03Z\",\"k\":\"loot\",\"f\":\"../../outside.png\",\"x\":0,\"y\":0}",
        });
        File.WriteAllText(Path.Combine(rd, "game.json"), "{\"x\":100,\"y\":50,\"w\":2560,\"h\":1440}");
        File.WriteAllText(Path.Combine(rd, "counted.jsonl"), "{\"t\":\"2026-10-23T10:00:01Z\",\"what\":\"Orichalcum Ore ×2\",\"via\":\"loot list\"}\n");
        var fp = AccuracyClient.BuildFrames(rd, "Report a miscount")!;
        Check("only the loot list and the panel, never the chat", string.Join(",", fp.frames.Select(f => f.k)), "loot,craft");
        Check("places relative to the game window", string.Join(",", fp.frames.Select(f => $"{f.x}:{f.y}")), "1200:650,1400:1150");
        Check("nothing outside the report folder", $"{fp.frames.Count} {fp.game["w"]}x{fp.game["h"]} {fp.counted.Count}", "2 2560x1440 1");

        Console.WriteLine("Replay bank:");
        var bank = Path.Combine(CrashLog.DirOverride, "replays"); if (Directory.Exists(bank)) Directory.Delete(bank, true);
        Directory.CreateDirectory(bank);
        var seeded = ReplayBank.Seed(bank);
        var results = ReplayBank.Run(bank, settings);
        foreach (var rr in results) Console.WriteLine($"    {rr.Case}: {rr.Status} {rr.Detail}");
        Check("generated crafting cases pass", string.Join(",", results.Where(x => x.Case.StartsWith("seed-craft")).Select(x => x.Status)), "pass,pass");
        Check("the loot list case passes (or is skipped without text recognition)", results.First(x => x.Case == "seed-loot-row").Status is "pass" or "skipped" ? "ok" : results.First(x => x.Case == "seed-loot-row").Detail, "ok");
        var caseFile = Path.Combine(bank, "seed-craft-1920x1080", "case.json");
        File.WriteAllText(caseFile, File.ReadAllText(caseFile).Replace("\"craft_fail\": 1", "\"craft_fail\": 2"));
        Check("a case that counts differently fails", ReplayBank.Run(bank, settings).First(x => x.Case == "seed-craft-1920x1080").Status, "FAIL");
        File.WriteAllText(caseFile, File.ReadAllText(caseFile).Replace("\"pending\": false", "\"pending\": true"));
        Check("...unless nobody has checked it yet (pending)", ReplayBank.Run(bank, settings).First(x => x.Case == "seed-craft-1920x1080").Status, "pending");
        ReplayBank.Run(bank, settings, record: "seed-craft-1920x1080");
        Check("--record writes what this version counts", ReplayBank.Run(bank, settings).First(x => x.Case == "seed-craft-1920x1080").Status, "pass");
        Check("compare: an item counted that nobody expected", string.Join(";", ReplayBank.Compare(JsonNode.Parse("{\"items\":{}}")!.AsObject(), JsonNode.Parse("{\"items\":{\"X\":1}}")!.AsObject())), "X: not expected, counted 1");

        Console.WriteLine("A site without the accuracy routes (the live one until its update):");
        using (var site = new NotFoundSite())
        {
            var u = new UploadSettings { Endpoint = $"http://127.0.0.1:{site.Port}/v1/runs" };
            RemoteConfig.Current = RemoteConfig.BuiltIn;
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var fetched = RemoteConfig.FetchAsync(http, RemoteConfig.UrlFor(u)).GetAwaiter().GetResult();
            Check("remote config: no answer, the built-in settings stay", $"{fetched == null} {RemoteConfig.Current.Id}", "True built-in");
            Check("...and updates install as before (nothing held back)", $"{RemoteConfig.Current.AutoInstall(new Version(0, 8, 13), "x").Auto}", "True");
            Accuracy.Reset(); Accuracy.Add("chat_reads", 5);
            var sent = AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            // (2026-10-25: not put back in the counters, which would add it to every later report; it is kept apart, below)
            Check("health report: not sent, and not put back in the counters", $"{sent} {Accuracy.Get("chat_reads")}", "False 0");
            var noHints = AccuracyClient.LayoutAsync(u, 1234, 777).GetAwaiter().GetResult();
            Check("layout hints: none", $"{noHints == null}", "True");
            var (fok, fnote) = AccuracyClient.SendFramesAsync(u, rd, "test").GetAwaiter().GetResult();
            Check("report pictures: not sent, said plainly", $"{fok} {fnote}", "False the site answered 404");
            Check("the site was asked each time", $"{site.Requests >= 4}", "True");

            // ---- the report the site had no route for is kept, not dropped (2026-10-25) ----
            Console.WriteLine("...and the report it could not take is kept for the next send:");
            Check("the 404'd report waits in accuracy-queue.json", $"{AccuracyClient.QueuedCount()} {File.Exists(Path.Combine(CrashLog.Dir, "accuracy-queue.json"))}", "1 True");
            int req0 = site.Requests;
            Accuracy.Add("chat_reads", 7);
            var sent2 = AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            Check("a second report, the site still without the route: kept too", $"{sent2} {AccuracyClient.QueuedCount()} {Accuracy.Get("chat_reads")}", "False 2 0");
            Check("...and only the oldest kept report was tried (one request)", $"{site.Requests - req0}", "1");
            // the site gets the route: the kept reports go first, oldest first, then this one
            site.Answer = 200;
            while (site.Bodies.TryDequeue(out _)) { }
            Accuracy.Add("chat_reads", 3);
            var sent3 = AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            var order = string.Join(",", site.Bodies.Select(b => JsonNode.Parse(b)!["health"]!["chat_reads"]!.ToString()));
            Check("the site answers: kept reports first (5, 7), then the new one (3)", $"{sent3} {AccuracyClient.QueuedCount()} {order}", "True 0 5,7,3");
            Check("...each under the version that read it", string.Join(",", site.Bodies.Select(b => JsonNode.Parse(b)!["app"]!.ToString()).Distinct()), RunPayload.AppVersion);
            // the queue is bounded: the oldest of 50 go first
            site.Answer = 404;
            for (int i = 1; i <= 55; i++) { Accuracy.Add("chat_reads", i); AccuracyClient.SendAsync(u).GetAwaiter().GetResult(); }
            var qfile = JsonNode.Parse(File.ReadAllText(Path.Combine(CrashLog.Dir, "accuracy-queue.json")))!.AsArray();
            Check("55 reports kept at most 50, the newest", $"{AccuracyClient.QueuedCount()} first {qfile[0]!["Report"]!["Health"]!["chat_reads"]} last {qfile[^1]!["Report"]!["Health"]!["chat_reads"]}", "50 first 6 last 55");
            // a shape the site refuses would be refused again: dropped, the kept ones with it
            site.Answer = 400;
            Accuracy.Add("chat_reads", 1);
            var sent4 = AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            Check("refused for its shape (400): dropped, kept ones too", $"{sent4} {AccuracyClient.QueuedCount()} {Accuracy.Get("chat_reads")}", "False 0 0");
            // a server error may pass: the counters take it back, as before
            site.Answer = 500;
            Accuracy.Add("chat_reads", 4);
            AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            Check("a server error: back into the counters (not kept apart)", $"{Accuracy.Get("chat_reads")} {AccuracyClient.QueuedCount()}", "4 0");
            // sharing off: nothing is kept to send later
            site.Answer = 404; Accuracy.Reset(); Accuracy.Add("chat_reads", 2);
            AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            var off = new UploadSettings { Endpoint = u.Endpoint, Enabled = false };
            Accuracy.Add("chat_reads", 2);
            AccuracyClient.SendAsync(off).GetAwaiter().GetResult();
            Check("sharing off: the kept reports are let go", $"{AccuracyClient.QueuedCount()} {File.Exists(Path.Combine(CrashLog.Dir, "accuracy-queue.json"))}", "0 False");

            // ---- the meter's counts (1.0.22) ride the same report and start over the same way ----
            Console.WriteLine("...and the meter's counts go with it, and start over the same way:");
            site.Answer = 200; while (site.Bodies.TryDequeue(out _)) { }
            Accuracy.Reset(); MeterHealth.Reader("on"); MeterHealth.Hit(true); MeterHealth.Hit(false); MeterHealth.Pass(100, true);
            var ms1 = AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            var mb = site.Bodies.Select(b => JsonNode.Parse(b)!).LastOrDefault();
            Check("the meter goes beside health, its counts in it", $"{ms1} {mb?["meter"]?["reader"]} {mb?["meter"]?["own_hits"]} {mb?["meter"]?["other_hits"]} {mb?["meter"]?["backup_passes"]}", "True on 1 1 1");
            var after = Accuracy.Take().Meter;
            Check("...and starts over once the site took it (the reader's word stays)", $"{after?.reader} {after?.own_hits} {after?.other_hits} {after?.passes} {after?.backup_passes}", "on 0 0 0 0");
            site.Answer = 500; MeterHealth.Hit(true); MeterHealth.Hit(true);
            AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            Check("a server error: the meter's counts go back in too", $"{Accuracy.Take().Meter?.own_hits}", "2");
            site.Answer = 404; MeterHealth.Hit(true); MeterHealth.FullscreenSeen();
            AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            var mq = JsonNode.Parse(File.ReadAllText(Path.Combine(CrashLog.Dir, "accuracy-queue.json")))!.AsArray();
            Check("a site without the route: the meter waits in the kept report", $"{mq[^1]!["Report"]!["Meter"]?["own_hits"]} {mq[^1]!["Report"]!["Meter"]?["fullscreen"]} {Accuracy.Take().Meter?.own_hits}", "1 1 0");
            site.Answer = 200; while (site.Bodies.TryDequeue(out _)) { }
            AccuracyClient.SendAsync(u).GetAwaiter().GetResult();
            Check("...and goes when the site has it", $"{site.Bodies.Select(b => JsonNode.Parse(b)!["meter"]?["own_hits"]?.ToString()).FirstOrDefault()} {AccuracyClient.QueuedCount()}", "1 0");
            int mreq = site.Requests;
            MeterHealth.Hit(true);
            AccuracyClient.SendAsync(off).GetAwaiter().GetResult();
            Check("sharing off: no meter sent, its counts let go", $"{site.Requests - mreq} {Accuracy.Take().Meter?.own_hits}", "0 0");
            Accuracy.Reset();
        }

        ReportUploadTests(Check);

        // ---- the pickup check (PickupCheck; Steven, 2026-10-23: "you need some type of quality assurance check") ----
        RemoteConfig.Current = RemoteConfig.BuiltIn;
        Check("storage line: the inventory at work", $"{PickupCheck.IsInventoryLine("Stored item(s) in Storage.")} {PickupCheck.IsInventoryLine("Stored item(s) inStorage.")}", "True True");
        Check("Quick Register, read garbled", $"{PickupCheck.IsInventoryLine("\"Added QuickCRegister items to the list.")} {PickupCheck.IsInventoryLine("Added. Quicb Registeritetns-tortlfe4iSt.")}", "True True");
        Check("a failed gather is not the inventory", $"{PickupCheck.IsInventoryLine("Essence Extraction failed")}", "False");
        Check("the Market's purchase dialog over the loot list", $"{PickupCheck.IsMarketDialog("Total Amount Due")} {PickupCheck.IsMarketDialog("T0tal Am0unt Due")} {PickupCheck.IsMarketDialog("Funds")} {PickupCheck.IsMarketDialog("Pure Odyle x1")}", "True True False False");
        Check("the mail's attachments claimed, read garbled too", $"{PickupCheck.IsInventoryLine("Obtained items attached to mail.")} {PickupCheck.IsInventoryLine("Obtained items attached toe maj!\u00F6")} {PickupCheck.IsInventoryLine("You have new mail.")}", "True True False");
        Check("a player saying storage is not the inventory", $"{PickupCheck.IsInventoryLine("[Someone] put it in storage")} {PickupCheck.IsInventoryLine("gmeipuc'ito] storage run")}", "False False");
        Check("wardrobe unlocks, read garbled", $"{PickupCheck.IsSkinUnlock("Dawn Frost (Gloves) Skin acquired.")} {PickupCheck.IsSkinUnlock("Nature Greenwood (Boots) Skimacquired.-")} {PickupCheck.IsSkinUnlock("Netherworld Explorer (Breastplate)'Skin")}", "True True True");
        Check("gear is not a wardrobe unlock", $"{PickupCheck.IsSkinUnlock("Riverside Helm acquired.")} {PickupCheck.IsSkinUnlock("Acquired Silentium (Bound) x2.")}", "False False");
        Check("a box line, read garbled", $"{PickupCheck.IsBoxLine("Obtained Mystic Light Weapon Skin Chest")} {PickupCheck.IsBoxLine("Obtained Mystic LighEWeapon Skin Chess")} {PickupCheck.IsBoxLine("Pnyn Loot Chest (Bound) acquired.")}", "True True False");
        Check("Kina is never an item", $"{PickupCheck.IsKina("Kina")} {PickupCheck.IsKina("Kinah")} {PickupCheck.IsKina("Kina (Bound)")} {PickupCheck.IsKina("Kinah Pouch")}", "True True True False");
        Check("the crafting panel's title, garbled (17:12)", $"{TrackerSession.IsCraftTitle("Grafting Progress 1 /TY")} {TrackerSession.IsCraftTitle("Gråfting in Progresso / TY")} {TrackerSession.IsCraftTitle("•raftingQsin Progresso 2")} {TrackerSession.IsCraftTitle("Crafting in Progress 0 / 2")}", "True True True True");
        Check("...and a gathering or cube panel isn't crafting", $"{TrackerSession.IsCraftTitle("Orichalcum")} {TrackerSession.IsCraftTitle("Proficiency")} {TrackerSession.IsCraftTitle("Orichalcum Ore x1")} {TrackerSession.IsCraftTitle("Success")}", "False False False False");
        Check("Kina read as an item, garbled", $"{PickupCheck.IsKina("Kina (Bognd)")}", "True");
        Check("a quest done is a reward's line; a craft isn't", $"{Reread.IsAchievement("Protect the Odyle Collector completed.")} {Reread.IsAchievement("Crafting completed.")} {Reread.IsAchievement("[Someone] quest completed")}", "True False False");
        Check("200 Soul Crystals at once: a reward; 2 a kill's", $"{PickupCheck.TooManyCrystals(200) != null} {PickupCheck.TooManyCrystals(2) == null}", "True True");
        Check("one pickup's size",$"{PickupCheck.TooMany(446) != null} {PickupCheck.TooMany(6) == null} {PickupCheck.TooMany(100) == null}", "True True True");

        // the 16:09 storage burst, line for line (other players' lines left out): none of it is a drop
        int N(TrackerSession ss, string name) => ss.Engine.Items.Where(kv => items.NameOf(kv.Key) == name).Sum(kv => kv.Value);
        var burst = new List<string> { "Agquired 76 Kina.", "Obtained 1 Sylphen Soul Points.", "\"Added QuickCRegister items to the list.", "Stored item(s) in Storage.",
            "Seed of Detection acquired.-", "Nature Greenwood (Boots) Skimacquired.-", "Dawn Frost (Gloves) Skin acquired.", "Dawn Frost (Cloak) Skin acquired.", "Acquired Enhance Stone x446." };
        var sq = new TrackerSession(null, settings, items, "Test");
        var q0 = DateTime.UtcNow.AddMinutes(-5);
        sq.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 4; i++) sq.ProcessChat(new List<string> { "Acquired 120 Kina." }.Concat(burst).ToList(), q0.AddSeconds(i * 0.5));
        sq.FlushVotes(q0.AddSeconds(3));
        Check("storage burst: no Enhance Stone, no skins", $"{N(sq, "Enhance Stone")} {sq.Engine.Items.Keys.Count(k => items.NameOf(k).Contains("(Skin:"))}", "0 0");
        // ...and a drop well after it counts again
        var later = new List<string> { "Acquired 120 Kina." }.Concat(burst).Append("Riverside Helm acquired.").Append("Acquired 214 Kina.").ToList();
        for (int i = 1; i <= 4; i++) sq.ProcessChat(later, q0.AddSeconds(60 + i * 0.5));
        sq.FlushVotes(q0.AddSeconds(63));
        Check("...a drop a minute later: counted", $"{N(sq, "Riverside Helm")}", "1");

        // another player's message wrapped onto lines without its name: never the inventory (2026-10-27 17:00:18, a player's
        // "...sitting in my storage..." on its second line set a Raw Leather 9 s later aside). The game's own line after a
        // player's still is one
        Check("a player's wrapped lines are theirs; the game's line after them isn't",
            string.Join(" ", PickupCheck.PlayerText(new[] { "Acquired 448 Kina.", "[Someone] i've got a great sword and", "a dagger sitting in my storage i just can't", "afford the mats",
                "Stored item(s) in Storage.", "[Other] hi", "Added Quick Register items to the list.", "Acquired 305 Kina." }).Select(b => b ? "P" : "g")),
            "g P P P g P g g");
        var wq = new TrackerSession(null, settings, items, "Test");
        var wq0 = DateTime.UtcNow.AddMinutes(-4);
        var wqChat = new List<string> { "Acquired 448 Kina.", "[Someone] i've got a great sword and", "a dagger sitting in my storage i just can't", "afford the mats" };
        for (int i = 0; i < 3; i++) wq.ProcessChat(wqChat, wq0.AddSeconds(i * 0.4));
        wqChat.AddRange(new[] { "Obtained 1 Kailin Soul Points.", "Raw Leather acquired." });
        for (int i = 0; i < 3; i++) wq.ProcessChat(wqChat, wq0.AddSeconds(9 + i * 0.4));
        wq.FlushVotes(wq0.AddSeconds(12));
        Check("...so a drop 9 s after a player says storage counts", $"{N(wq, "Raw Leather")}", "1");
        // a kill's Soul Crystals in the minute after a reward screen are the kill's, like its drops (2026-10-27 17:07:37: the
        // first kills after Hidden Lugi's cards, their Fera Soul Crystals set aside as the event's reward)
        var cs = new TrackerSession(null, settings, items, "Test");
        var cs0 = DateTime.UtcNow.AddMinutes(-6);
        cs.ProcessChat(new List<string> { "[Player] hi" }, cs0.AddSeconds(-5));
        cs.RewardScreenSeen(cs0);
        cs.RewardPictureFiled(new[] { "Pure Odyle" }, cs0.AddSeconds(-1));
        for (int i = 0; i < 3; i++) cs.ProcessChat(new List<string> { "[Player] hi", "Obtained 1 Kailin Soul Points.", "Obtained 1 Fera Soul Crystals." }, cs0.AddSeconds(20 + i * 0.4));
        cs.FlushVotes(cs0.AddSeconds(25));
        Check("a kill's Soul Crystals right after a reward screen count with the kills", $"{cs.Engine.PetCrystals}", "1");
        // a kill's crystal inside a reward's or a quest's window is still the kill's (2026-10-29 13:11 to 13:15: quests complete
        // every few kills while farming, and each reward's window set aside the crystals of the kills around it); a reward's
        // own crystals (x200) stay a reward; and Cogni is a pet (37 crystals a day counted without its name)
        var qc = new TrackerSession(null, settings, items, "Test");
        var qc0 = DateTime.UtcNow.AddMinutes(-8);
        qc.ProcessChat(new List<string> { "[Player] hi" }, qc0.AddSeconds(-5));
        var qcChat = new List<string> { "[Player] hi", "Acquired Daevanion Crystal (Bound) x2.", "Acquired 477 Kina.", "Obtained 1 Fera Soul Crystals.", "Obtained 1 Cogni Soul Crystals." };
        for (int i = 0; i < 3; i++) qc.ProcessChat(qcChat, qc0.AddSeconds(i * 0.4));
        qcChat.Add("Obtained 200 Special Soul Crystals.");
        for (int i = 0; i < 3; i++) qc.ProcessChat(qcChat, qc0.AddSeconds(2 + i * 0.4));
        qc.FlushVotes(qc0.AddSeconds(6));
        Check("a kill's crystal in a reward's window counts with the kills; a reward's x200 doesn't; Cogni is a pet",
            $"{qc.Engine.PetCrystals} {string.Join(",", qc.Engine.Pets.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value))}", "2 Cogni Soul Crystal=1,Fera Soul Crystal=1");

        // the same burst arriving all at once, from a read that doesn't line up with the last one (the burst path)
        var sb = new TrackerSession(null, settings, items, "Test");
        sb.ProcessChat(new List<string> { "[Player] chat a1", "[Player] chat a2", "[Player] chat a3" }, q0);
        for (int i = 1; i <= 4; i++) sb.ProcessChat(burst, q0.AddSeconds(i * 0.5));
        sb.FlushVotes(q0.AddSeconds(3));
        Check("...arriving in one unaligned read: still none", $"{N(sb, "Enhance Stone")} {sb.Engine.Items.Keys.Count(k => items.NameOf(k).Contains("(Skin:"))}", "0 0");

        // a small stack taken out of storage is not a drop either (the window, not the size, says so)
        var ss2 = new TrackerSession(null, settings, items, "Test");
        ss2.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 4; i++) ss2.ProcessChat(new List<string> { "Acquired 120 Kina.", "Stored item(s) in Storage.", "Acquired Spiritstone x6." }, q0.AddSeconds(i * 0.5));
        ss2.FlushVotes(q0.AddSeconds(3));
        Check("storage, then Spiritstone x6: not a drop", $"{N(ss2, "Spiritstone")}", "0");

        // the quest tracker as a witness to kills: each step two reads agree on is a kill, even with its Kinah line lost;
        // a number read once ("(7/20)" for "(2/20)") is not five kills
        var sk = new TrackerSession(null, settings, items, "Test");
        void Q(string l, double sec) => sk.QuestCounter(new List<string> { "Defeat Hard Kalgolem", l }, q0.AddSeconds(sec));
        Q("(1/20)", 0); Q("(2/20)", 1); Q("(2/20)", 2); Q("(7/20)", 3); Q("(3/20)", 6); Q("(3/20)", 7);
        sk.FlushVotes(q0.AddSeconds(20));   // steps settle once their kill has had time to show
        Check("quest counter 1 to 3, one misread between: 2 kills", $"{sk.Engine.Totals().Kills}", "2");

        // two witnesses: an item with no kill or gather around it is not a drop (a claim, mail, a cube)...
        var sw = new TrackerSession(null, settings, items, "Test");
        sw.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 4; i++) sw.ProcessChat(new List<string> { "Acquired 120 Kina.", "Riverside Helm acquired." }, q0.AddSeconds(30 + i * 0.5));
        sw.FlushVotes(q0.AddSeconds(33));
        Check("an item with no kill around it: not a drop", $"{N(sw, "Riverside Helm")}", "0");
        // ...but one whose kill's Kinah line comes a read later is
        var sv = new TrackerSession(null, settings, items, "Test");
        sv.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 3; i++) sv.ProcessChat(new List<string> { "Acquired 120 Kina.", "Riverside Helm acquired." }, q0.AddSeconds(30 + i * 0.5));
        for (int i = 1; i <= 4; i++) sv.ProcessChat(new List<string> { "Acquired 120 Kina.", "Riverside Helm acquired.", "Acquired 301 Kina." }, q0.AddSeconds(32 + i * 0.5));
        sv.FlushVotes(q0.AddSeconds(36));
        Check("...its kill's Kinah a read later: a drop", $"{N(sv, "Riverside Helm")}", "1");
        // a wrapped reward line keeps its count: "Acquired Artisan's Ultimate Refining Stone" / "(Bound) x2."
        var wp2 = new ChatParser(items);
        var wrapped = wp2.ParseBatch(new List<string> { "Acquired Spiritstone", "(Bound) x2." }, q0).SelectMany(x => x.Events).Select(w => w switch { ItemAcquired ia => ia.Count, RewardReceived rr => rr.Count, _ => 0 }).Where(n => n > 0).ToList();
        Check("a wrapped (Bound) x2 tail keeps its count", string.Join(",", wrapped), "2");

        // a stack no enemy drops, out in the world, on its own
        var sp = new TrackerSession(null, settings, items, "Test");
        sp.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 4; i++) sp.ProcessChat(new List<string> { "Acquired 120 Kina.", "Acquired Power Shard (Bound) x300." }, q0.AddSeconds(i * 0.5));
        for (int i = 1; i <= 4; i++) sp.ProcessChat(new List<string> { "Acquired 120 Kina.", "Acquired Power Shard (Bound) x300.", "Acquired Spiritstone x6.", "Acquired 88 Kina." }, q0.AddSeconds(30 + i * 0.5));
        sp.FlushVotes(q0.AddSeconds(33));
        Check("x300 out in the world: not a drop; x6 is", $"{N(sp, "Power Shard")} {N(sp, "Spiritstone")}", "0 6");

        // a skin box's contents, the skin read before the box line is clean (16:00)
        var sx = new TrackerSession(null, settings, items, "Test");
        sx.ProcessChat(new List<string> { "Acquired 120 Kina." }, q0);
        for (int i = 1; i <= 4; i++) sx.ProcessChat(new List<string> { "Acquired 120 Kina.", "Obtained Mystic LighEWeapon Skin Chess", "Mystic Light (Longsword) Skin acquired." }, q0.AddSeconds(i * 0.5));
        sx.FlushVotes(q0.AddSeconds(3));
        Check("a skin box: its skin is not a drop", $"{sx.Engine.Items.Keys.Count(k => items.NameOf(k).Contains("(Skin:"))}", "0");

        // ---- the synthetic stress test: scripted fights through a noisy chat box, scored against the truth ----
        RemoteConfig.Current = RemoteConfig.BuiltIn;
        var clean = SyntheticChat.Run(settings, items, seeds: 6, noise: 0);
        var noisy = SyntheticChat.Run(settings, items, seeds: 12, noise: 1);
        var rough = SyntheticChat.Run(settings, items, seeds: 12, noise: 2);
        Console.WriteLine($"Synthetic chat, clean, no quest: {SyntheticChat.Run(settings, items, seeds: 6, noise: 0, quest: false)}");
        RemoteConfig.Current = new RemoteConfig { WitnessSeconds = 0 };
        Console.WriteLine($"Synthetic chat, clean, no witness rule: {SyntheticChat.Run(settings, items, seeds: 6, noise: 0)}");
        Console.WriteLine($"Synthetic chat, noisy, no witness rule: {SyntheticChat.Run(settings, items, seeds: 12, noise: 1)}");
        RemoteConfig.Current = new RemoteConfig { Ledger = false };
        Console.WriteLine($"Synthetic chat, clean, no ledger: {SyntheticChat.Run(settings, items, seeds: 6, noise: 0)}");
        Console.WriteLine($"Synthetic chat, noisy, no ledger: {SyntheticChat.Run(settings, items, seeds: 12, noise: 1)}");
        Console.WriteLine($"Synthetic chat, rough, no ledger: {SyntheticChat.Run(settings, items, seeds: 12, noise: 2)}");
        RemoteConfig.Current = RemoteConfig.BuiltIn;
        for (int sd = 1; sd <= 3; sd++) Console.WriteLine("Synthetic detail: " + SyntheticChat.Diagnose(settings, items, sd, 0, true));
        Console.WriteLine("Synthetic detail: " + SyntheticChat.Diagnose(settings, items, 1, 0, false));
        for (int sd = 1; sd <= 6; sd++) Console.WriteLine("Synthetic detail: " + SyntheticChat.Diagnose(settings, items, sd, 1, true));
        Console.WriteLine($"\nSynthetic chat, clean: {clean}\nSynthetic chat, noisy: {noisy}\nSynthetic chat, rough: {rough}");
        Check("synthetic, clean chat: every Kina, item and kill", $"{clean.KinahCounted == clean.KinahTrue} {clean.Phantom} {clean.Missed} {clean.KillsCounted == clean.KillsTrue}", "True 0 0 True");

        // ---- the heartbeat (1.0.41): every 5 minutes while open and sharing; never with sharing off, and quiet when the site can't take it ----
        Console.WriteLine("Heartbeat:");
        Check("state: the game open, its chat read", Heartbeat.StateOf(true, true), "reading");
        Check("state: the game open, no chat yet", Heartbeat.StateOf(true, false), "game");
        Check("state: no game (a chat reader left over changes nothing)", $"{Heartbeat.StateOf(false, false)} {Heartbeat.StateOf(false, true)}", "idle idle");
        Check("wait: what the site asks for, between 2 minutes and an hour", string.Join(",", new[] { "{\"every\":300}", "{\"every\":5}", "{\"every\":99999}", "{\"ok\":true}", "not json" }.Select(b => Heartbeat.WaitFrom(b)?.TotalSeconds.ToString() ?? "none")), "300,120,3600,none,none");
        using (var site = new NotFoundSite())
        {
            RemoteConfig.Current = RemoteConfig.BuiltIn;
            var u = new UploadSettings { Endpoint = $"http://127.0.0.1:{site.Port}/v1/runs" };
            Check("sent beside /v1/runs", Heartbeat.Url(u), $"http://127.0.0.1:{site.Port}/v1/beat");
            var hbp = Heartbeat.Payload(u, "reading", "c2");
            var pj = JsonSerializer.Serialize(hbp);
            Check("what a beat holds: the install ID, the version, the state and the character slot, nothing else", $"{hbp!.install == InstallId.Get()} {hbp.app == RunPayload.AppVersion} {string.Join(",", JsonNode.Parse(pj)!.AsObject().Select(kv => kv.Key))}", "True True install,app,state,character");
            Check("no character yet: none sent", $"{JsonSerializer.Serialize(Heartbeat.Payload(u, "idle", null)).Contains("character")} {JsonSerializer.Serialize(Heartbeat.Payload(u, "idle", "")).Contains("character")}", "False False");
            int r0 = site.Requests;
            var none = Heartbeat.SendAsync(u, "idle", null).GetAwaiter().GetResult();
            Check("a site without the route: not sent, nothing thrown, the next one in 5 minutes", $"{none.Sent} {none.Next.TotalMinutes} {site.Requests - r0}", "False 5 1");
            site.Answer = 200; while (site.Bodies.TryDequeue(out _)) { }
            var ok = Heartbeat.SendAsync(u, "game", "c1").GetAwaiter().GetResult();
            site.Bodies.TryDequeue(out var sentBody);
            var hbSent = JsonNode.Parse(sentBody ?? "{}")!.AsObject();
            Check("the site takes it: what went", $"{ok.Sent} {hbSent["state"]} {hbSent["character"]} {hbSent["app"]}", $"True game c1 {RunPayload.AppVersion}");
            r0 = site.Requests;
            var off = new UploadSettings { Enabled = false, Endpoint = u.Endpoint };
            Check("sharing off: no beat at all", $"{Heartbeat.Payload(off, "idle", "c1") == null} {Heartbeat.SendAsync(off, "idle", "c1").GetAwaiter().GetResult().Sent} {site.Requests - r0}", "True False 0");
            var blank = new UploadSettings { Endpoint = "" };
            Check("no site address: no beat", $"{Heartbeat.Payload(blank, "idle", null) == null}", "True");
            RemoteConfig.Current = new RemoteConfig { Killed = new(StringComparer.OrdinalIgnoreCase) { "heartbeat" } };
            Check("the site's heartbeat switch: no beat", $"{Heartbeat.Payload(u, "idle", null) == null} {Heartbeat.SendAsync(u, "idle", null).GetAwaiter().GetResult().Sent} {site.Requests - r0}", "True False 0");
            RemoteConfig.Current = RemoteConfig.BuiltIn;
        }

        CrashLog.DirOverride = null; RemoteConfig.PathOverride = null; RemoteConfig.Current = RemoteConfig.BuiltIn; Accuracy.Reset();
        Console.WriteLine(fails == 0 ? "\nAll accuracy cases passed." : $"\n{fails} accuracy case(s) failed.");
        return fails == 0 ? 0 : 1;
    }

    /// <summary>
    /// `accuracy-sample <dir>`: the payloads exactly as this tracker sends them (accuracy.json, frames.json with real
    /// crops), and `accuracy-sample --config <file>` / `--layout <file>`: a site answer read back as the tracker reads it.
    /// For checking the tracker and the backend against each other.
    /// </summary>
    public static int Sample(Settings settings, List<string> pos, Dictionary<string, string> opts)
    {
        if (opts.TryGetValue("config", out var cf))
        {
            var c = RemoteConfig.Parse(File.ReadAllText(cf));
            Console.WriteLine($"id {c.Id} · scale {c.Scale} · text {c.TargetTextPx} · interval {c.IntervalMs}/{c.FightIntervalMs} · loot {c.LootLeft},{c.LootRight},{c.LootTop},{c.LootBottom} ({c.RegionsId}) · words {string.Join("/", c.CraftPanelWords)} {string.Join("/", c.RewardCollectedWords)} {string.Join("/", c.DistributionWords)} {string.Join("/", c.CraftWindowWords)} · off {string.Join(",", c.Killed)} · rollout {c.RolloutVersion} {c.RolloutPercent}% hold={c.RolloutHold} default={c.DefaultPercent} · legend materials rare {c.LegendMaterialsRare} · ttl {c.TtlHours}");
            return 0;
        }
        if (opts.TryGetValue("layout", out var lf))
        {
            foreach (var hnt in AccuracyClient.ParseHints(File.ReadAllText(lf))) Console.WriteLine($"ui {hnt.Ui} · box {string.Join(",", hnt.Box)} · installs {hnt.Installs}");
            return 0;
        }
        var dir = pos.FirstOrDefault() ?? ".";
        Directory.CreateDirectory(dir);
        CrashLog.DirOverride = TestTemp.Path("KinahLedger-accuracy-test");
        Accuracy.Reset();
        foreach (var k in Accuracy.Keys) Accuracy.Add(k, 3);
        for (int i = 0; i < 8; i++) Accuracy.AddReading(450.05);
        Accuracy.AddChatLost(12);
        Accuracy.Name("Orichalcurn Ore", 610620013, "snapped"); Accuracy.Name("ctral Greatsword", 110130007, "guessed"); Accuracy.Name("Orichalcm Oar", null, "unknown");
        Accuracy.Layout(new LayoutReport(2560, 1440, 18, LayoutProfile.Fractions(new Rectangle(130, 900, 600, 400), new Rectangle(100, 50, 2560, 1440)), "found", true, false, "b1"));
        var json = JsonSerializer.Serialize(AccuracyPayload.From(Accuracy.Take(), "0123456789abcdef0123456789abcdef"));
        File.WriteAllText(Path.Combine(dir, "accuracy.json"), json);
        // a report folder with a chat, a loot list and a panel picture, as Report a miscount saves one
        var rd = Path.Combine(dir, "report"); Directory.CreateDirectory(Path.Combine(rd, "frames"));
        var game = new Rectangle(0, 0, 2560, 1440);
        var lr = LootPopup.Region(game); var cr = CraftPanel.Region(game);
        using (var b = ReplayBank.DrawLoot(lr, game, new[] { "Orichalcum Ore x2" })) b.Save(Path.Combine(rd, "frames", "loot-1.png"), System.Drawing.Imaging.ImageFormat.Png);
        using (var b = ReplayBank.DrawPanel(cr, game, (0.4, 0.2))) b.Save(Path.Combine(rd, "frames", "craft-1.png"), System.Drawing.Imaging.ImageFormat.Png);
        using (var b = new Bitmap(300, 200)) b.Save(Path.Combine(rd, "frames", "chat-1.png"), System.Drawing.Imaging.ImageFormat.Png);
        File.WriteAllLines(Path.Combine(rd, "frames.jsonl"), new[]
        {
            JsonSerializer.Serialize(new { t = "2026-10-23T10:00:00.0000000Z", k = "chat", f = "frames/chat-1.png", x = 10, y = 900 }),
            JsonSerializer.Serialize(new { t = "2026-10-23T10:00:01.0000000Z", k = "loot", f = "frames/loot-1.png", x = lr.X, y = lr.Y }),
            JsonSerializer.Serialize(new { t = "2026-10-23T10:00:02.0000000Z", k = "craft", f = "frames/craft-1.png", x = cr.X, y = cr.Y }),
        });
        File.WriteAllText(Path.Combine(rd, "game.json"), "{\"x\":0,\"y\":0,\"w\":2560,\"h\":1440}");
        File.WriteAllText(Path.Combine(rd, "counted.jsonl"), JsonSerializer.Serialize(new { t = "2026-10-23T10:00:01.0000000Z", what = "Orichalcum Ore ×2", via = "loot list" }) + "\n");
        var fp = AccuracyClient.BuildFrames(rd, "Report a miscount")!;
        File.WriteAllText(Path.Combine(dir, "frames.json"), JsonSerializer.Serialize(fp));
        Console.WriteLine($"wrote accuracy.json ({json.Length} bytes) and frames.json ({fp.frames.Count} pictures) to {Path.GetFullPath(dir)}");
        CrashLog.DirOverride = null; Accuracy.Reset();
        return 0;
    }

    /// <summary>A local web server that answers every request 404 (an API that doesn't know a route), for the tests above.</summary>
    /// <summary>
    /// "Report a miscount" sent to the site (0.9.0, Upload/ReportClient.cs): the privacy filter (other players' chat never
    /// leaves; the game's own lines and the tracker's notes do), the body's shape and its 1 MB cap, and the queue: a 404
    /// (the route not deployed yet) or a 429 keeps the report on disk with a backoff, a 202 sends it and the queue empties,
    /// another 4xx drops it.
    /// </summary>
    static void ReportUploadTests(Action<string, string, string> Check)
    {
        Console.WriteLine("Miscount reports sent to the site (no chat from other players):");
        // reads.log: a parsed pickup, an unparsed Kina line, a player's message and the lines it wrapped onto, a bracketed
        // whisper, another player's Force loot, a line of nothing the game prints, and the tracker's own notes
        var log = new List<string>
        {
            "12:00:01.2  ??  zone: Eastern Cantas Valley",
            "12:00:02.0  ok  Acquired 131 Kina.",
            "12:00:02.5  --  Acquired 2367 Kina.    (after a fade)",
            "12:00:03.1  --  [Okay] i've got splendent true dragon and",
            "12:00:03.1  --  artisan dagger sitting in my storage i just can't",
            "12:00:03.1  --  afford the mats",
            "12:00:04.0  --  Spiritstone acquired.",
            "12:00:04.4  --  [Whisper] [Bob]: wts kinah cheap",
            "12:00:05.0  --  Yarie acquired Soul: Ursus (Bound) through Force distribution.",
            "12:00:05.5  --  lol same",
            "12:00:05.7  --  Bob: selling kinah cheap",
            "12:00:06.0  ??  audit: checked 3, matched 3",
            "12:00:06.5  ??  refused '[Bob] hi' as a pickup",
        };
        var kept = ReportClient.FilterLog(log);
        Check("log: other players' chat out, the game's lines and notes kept", string.Join(" | ", kept.Select(l => l[12..])),
            "??  zone: Eastern Cantas Valley | ok  Acquired 131 Kina. | --  Acquired 2367 Kina.    (after a fade) | --  Spiritstone acquired. | ??  audit: checked 3, matched 3");
        Check("...\"Acquired 131 Kina.\" kept, a player line and a [Name] line gone",
            $"{kept.Any(l => l.EndsWith("Acquired 131 Kina."))} {kept.Any(l => l.Contains("splendent") || l.Contains("storage"))} {kept.Any(l => l.Contains("[Bob]") || l.Contains("[Okay]"))}", "True False False");
        var trace = new List<string>
        {
            JsonSerializer.Serialize(new { t = "2026-10-30T12:00:02Z", k = "chat", l = new[] { "Acquired 131 Kina.", "[Okay] hello there", "and more of my message", "Raw Leather acquired." } }),
            JsonSerializer.Serialize(new { t = "2026-10-30T12:00:03Z", k = "list", l = new[] { "463 Kina", "Spiritstone x2" } }),
            JsonSerializer.Serialize(new { t = "2026-10-30T12:00:04Z", k = "chat", l = new[] { "[Bob] wts" } }),
        };
        var tk = ReportClient.FilterTrace(trace).Select(l => string.Join(",", JsonNode.Parse(l)!["l"]!.AsArray().Select(x => x!.GetValue<string>()))).ToList();
        Check("trace: chat reads lose other players' lines, the list keeps its rows", string.Join(" | ", tk), "Acquired 131 Kina.,Raw Leather acquired. | 463 Kina,Spiritstone x2 | ");

        // a report folder as TrackerSession.WriteReport leaves one
        var dir = Path.Combine(CrashLog.Dir, "reports", "20261030-120000");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "summary.txt"), "Kinah Ledger 0.9.0 · miscount report\r\nZone: Eastern Cantas Valley\r\n");
        File.WriteAllText(Path.Combine(dir, "counted.jsonl"), JsonSerializer.Serialize(new { t = "2026-10-30T12:00:02Z", what = "131 Kinah", via = "chat", where = "Farming" }) + "\n");
        File.WriteAllLines(Path.Combine(dir, "trace.jsonl"), trace);
        File.WriteAllText(Path.Combine(dir, "game.json"), JsonSerializer.Serialize(new { x = 0, y = 0, w = 2560, h = 1440 }));
        File.WriteAllLines(Path.Combine(dir, "reads-log.txt"), log);
        var body = ReportClient.BuildBody(dir, new string('w', 900), new string('f', 400), "abcdef0123456789abcdef0123456789", "na_e-siel-elyos", "0.9.0");
        var b = JsonNode.Parse(body)!.AsObject();
        Check("body: the contract's fields, in order", string.Join(",", b.Select(kv => kv.Key)), "v,app,install,why,flagged,server,game,summary,counted,trace,log");
        Check("...v 1, why cut to 500, flagged to 300, the window size",
            $"{b["v"]} {b["app"]} {b["why"]!.ToString().Length} {b["flagged"]!.ToString().Length} {b["server"]} {b["game"]!["w"]}x{b["game"]!["h"]}",
            "1 0.9.0 500 300 na_e-siel-elyos 2560x1440");
        Check("...no other player's chat anywhere in it",
            $"{body.Contains("[Okay]") || body.Contains("[Bob]") || body.Contains("splendent") || body.Contains("hello there")} {b["log"]!.ToString().Contains("Acquired 131 Kina.")}", "False True");
        // the 1 MB cap: a long log loses its oldest lines; the newest (the miscount's moment) stay
        var big = Enumerable.Range(0, 40000).Select(i => $"12:{i / 600 % 60:00}:{i / 10 % 60:00}.{i % 10}  ok  Acquired {i} Kina.").ToList();
        File.WriteAllLines(Path.Combine(dir, "reads-log.txt"), big);
        var fat = ReportClient.BuildBody(dir, "x", "", "abcdef0123456789abcdef0123456789", "", "0.9.0");
        var flog = JsonNode.Parse(fat)!["log"]!.ToString().Split('\n');
        Check("1 MB cap: under it, the log trimmed from its oldest end",
            $"{Encoding.UTF8.GetByteCount(fat) <= ReportClient.MaxBodyBytes} {flog.Length < big.Count} {flog[^1] == big[^1]} {flog[0] != big[0]}", "True True True True");
        File.WriteAllLines(Path.Combine(dir, "reads-log.txt"), log);

        // the queue: 404 (route not deployed), 429 with Retry-After, then 202; another 4xx drops
        using var site = new NotFoundSite();
        var u = new UploadSettings { Endpoint = $"http://127.0.0.1:{site.Port}/v1/runs" };
        Check("the address: /v1/reports beside /v1/runs", ReportClient.Url(u), $"http://127.0.0.1:{site.Port}/v1/reports");
        Check("...none with sharing off in settings.json", ReportClient.Url(new UploadSettings { Endpoint = u.Endpoint, Enabled = false }), "");
        ReportClient.ResetBackoff();
        site.Answer = 404;
        var o1 = ReportClient.SendAsync(u, dir, "Report a miscount", "", "na_e-siel-elyos").GetAwaiter().GetResult();
        Check("404 (not deployed yet): kept on disk to send later", $"{o1} {ReportClient.QueuedCount()} {site.Requests}", "Queued 1 1");
        var o2 = ReportClient.SendAsync(u, dir, "Report a miscount", "", "").GetAwaiter().GetResult();
        Check("...a second report within the backoff: kept, the site not asked", $"{o2} {ReportClient.QueuedCount()} {site.Requests}", "Queued 2 1");
        ReportClient.ResetBackoff();
        site.Answer = 429; site.RetryAfter = 120;
        ReportClient.FlushAsync(u).GetAwaiter().GetResult();
        var bo = JsonNode.Parse(File.ReadAllText(Path.Combine(CrashLog.Dir, "report-queue", "backoff.json")))!;
        var next = DateTime.Parse(bo["NextUtc"]!.ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
        Check("429 with Retry-After 120: both kept, the next try 2 minutes on", $"{ReportClient.QueuedCount()} {Math.Abs((next - DateTime.UtcNow).TotalSeconds - 120) < 15}", "2 True");
        ReportClient.ResetBackoff();
        site.Answer = 202; site.RetryAfter = 0;
        while (site.Bodies.TryDequeue(out _)) { }
        ReportClient.FlushAsync(u).GetAwaiter().GetResult();
        var sent = site.Bodies.ToList();
        Check("the site answers 202: both go, oldest first, the queue empty",
            $"{sent.Count} {ReportClient.QueuedCount()} {JsonNode.Parse(sent[0])!["server"]} {JsonNode.Parse(sent[0])!["v"]}", "2 0 na_e-siel-elyos 1");
        Check("...plain JSON, nothing from other players in what went", $"{sent.All(x => x.TrimStart().StartsWith("{"))} {sent.Any(x => x.Contains("[Okay]") || x.Contains("[Bob]"))}", "True False");
        var o3 = ReportClient.SendAsync(u, dir, "x", "", "").GetAwaiter().GetResult();
        Check("a new report with the site up: sent at once", $"{o3} {ReportClient.QueuedCount()}", "Sent 0");
        site.Answer = 400;
        var o4 = ReportClient.SendAsync(u, dir, "x", "", "").GetAwaiter().GetResult();
        Check("400 (the site will never take it): dropped, not kept", $"{o4} {ReportClient.QueuedCount()}", "Dropped 0");
        // the cap: never more than 30 waiting
        site.Answer = 404;
        for (int i = 0; i < 33; i++) { ReportClient.ResetBackoff(); ReportClient.SendAsync(u, dir, "x", "", "").GetAwaiter().GetResult(); }
        Check("33 reports while the site lacks the route: at most 30 kept", $"{ReportClient.QueuedCount()}", "30");
        foreach (var f in Directory.GetFiles(Path.Combine(CrashLog.Dir, "report-queue"))) File.Delete(f);
    }

    sealed class NotFoundSite : IDisposable
    {
        readonly System.Net.Sockets.TcpListener _l = new(System.Net.IPAddress.Loopback, 0);
        readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        int _requests;
        public int Requests => Volatile.Read(ref _requests);
        /// <summary>What it answers (404 until a test says the route exists), and the body of each request it got.</summary>
        public volatile int Answer = 404;
        /// <summary>A Retry-After header (seconds) to answer with, or 0 for none.</summary>
        public volatile int RetryAfter;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Bodies = new();
        public NotFoundSite()
        {
            _l.Start();
            Port = ((System.Net.IPEndPoint)_l.LocalEndpoint).Port;
            _ = Task.Run(Serve);
        }
        async Task Serve()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var c = await _l.AcceptTcpClientAsync(_cts.Token);
                    using var ns = c.GetStream();
                    // read the headers, then the body the request says it has, so a POST is never cut off mid-send
                    var got = new List<byte>(); var buf = new byte[8192];
                    int end = -1, length = 0;
                    while (end < 0)
                    {
                        int n = await ns.ReadAsync(buf, _cts.Token); if (n <= 0) break;
                        got.AddRange(buf.Take(n));
                        var head = Encoding.ASCII.GetString(got.ToArray());
                        end = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (end >= 0) { var m = System.Text.RegularExpressions.Regex.Match(head[..end], @"content-length:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase); length = m.Success ? int.Parse(m.Groups[1].Value) : 0; }
                    }
                    // the body: Content-Length bytes, or (PostAsJsonAsync sends it chunked) chunks up to the empty one
                    bool chunked = end >= 0 && System.Text.RegularExpressions.Regex.IsMatch(Encoding.ASCII.GetString(got.ToArray(), 0, end), @"transfer-encoding:\s*chunked", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    string text = "";
                    if (chunked)
                        while (!TryDecodeChunked(got, end + 4, out text)) { int n = await ns.ReadAsync(buf, _cts.Token); if (n <= 0) break; got.AddRange(buf.Take(n)); }
                    else
                    {
                        int have = end < 0 ? 0 : got.Count - end - 4;
                        while (have < length) { int n = await ns.ReadAsync(buf, _cts.Token); if (n <= 0) break; have += n; got.AddRange(buf.Take(n)); }
                        if (end >= 0) text = Encoding.UTF8.GetString(got.Skip(end + 4).Take(length).ToArray());
                    }
                    Interlocked.Increment(ref _requests);
                    if (end >= 0) Bodies.Enqueue(text);
                    int status = Answer;
                    var body = status == 200 ? "{\"ok\":true}" : status == 202 ? "{\"id\":\"r1\"}" : "{\"ok\":false,\"error\":\"not found\"}";
                    var reason = status switch { 200 => "OK", 202 => "Accepted", 400 => "Bad Request", 404 => "Not Found", 429 => "Too Many Requests", 500 => "Internal Server Error", _ => "Other" };
                    var resp = $"HTTP/1.1 {status} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n{(RetryAfter > 0 ? $"Retry-After: {RetryAfter}\r\n" : "")}Connection: close\r\n\r\n{body}";
                    await ns.WriteAsync(Encoding.ASCII.GetBytes(resp), _cts.Token);
                }
                catch (Exception) when (!_cts.IsCancellationRequested) { }
                catch (Exception) { return; }
            }
        }
        /// <summary>The chunks of a request body from <paramref name="start"/>, joined; false while the empty chunk that ends it hasn't arrived.</summary>
        static bool TryDecodeChunked(List<byte> got, int start, out string text)
        {
            var raw = got.ToArray(); var data = new List<byte>(); int i = start; text = "";
            while (true)
            {
                int nl = Array.IndexOf(raw, (byte)'\n', i);
                if (nl < 0) return false;
                var line = Encoding.ASCII.GetString(raw, i, nl - i).Trim();
                int semi = line.IndexOf(';'); if (semi >= 0) line = line[..semi];
                if (!int.TryParse(line, System.Globalization.NumberStyles.HexNumber, null, out var size)) return false;
                i = nl + 1;
                if (size == 0) { text = Encoding.UTF8.GetString(data.ToArray()); return true; }
                if (raw.Length < i + size + 2) return false;
                data.AddRange(raw.Skip(i).Take(size)); i += size + 2;
            }
        }
        public void Dispose() { _cts.Cancel(); _l.Stop(); }
    }

    /// <summary>
    /// The health report's "meter" (1.0.22, Steven 2026-11-18: "does it work with everyone?"): the reader's word for each
    /// case the window tells apart, the counts from the reader, the parser and the read loop, the JSON's keys exactly as
    /// the site reads them, and nothing in it that names anyone.
    /// </summary>
    /// <summary>
    /// 2026-11-20 (Steven: "it's using 700 MB of RAM"): a read handed the recognizer its picture through a BMP in a
    /// MemoryStream, and Windows kept every such stream's array pinned, so a tracker on a 5120x2160 screen passed 1 GB in
    /// minutes. Many large reads must leave nothing behind once collected.
    /// </summary>
    static void OcrMemoryTests(Action<string, string, string> Check)
    {
        Console.WriteLine("Reading the screen keeps no memory:");
        if (!ReplayBank.OcrAvailable()) { Console.WriteLine("  (no text recognition on this PC: skipped)"); return; }
        using var raw = new System.Drawing.Bitmap(1400, 420);
        using (var g = System.Drawing.Graphics.FromImage(raw))
        using (var font = new System.Drawing.Font("Segoe UI", 22))
        {
            g.Clear(System.Drawing.Color.FromArgb(20, 22, 28));
            g.DrawString("You have acquired Orichalcum Ore x2", font, System.Drawing.Brushes.White, 20, 40);
        }
        // the first read loads the recognizer; then 40 reads at 3x (4200x1260, ~21 MB each)
        string first = string.Join(" ", Ocr.ScreenReader.ReadBitmapAsync(raw, true, 3).GetAwaiter().GetResult());
        Check("a read still reads", first.Contains("Orichalcum") ? "Orichalcum" : first, "Orichalcum");
        for (int i = 0; i < 40; i++) Ocr.ScreenReader.ReadBitmapAsync(raw, true, 3).GetAwaiter().GetResult();
        // one collection and no finalizers, as the live tracker sees it: the old path's arrays stayed pinned until Windows'
        // decoder objects were finalized, which a running tracker reached only after full collections it rarely makes
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        long loh = info.GenerationInfo[3].SizeAfterBytes;
        Check("40 reads at 3x: large objects left after a collection", loh < 16_000_000 ? "under 16 MB" : $"{loh / 1_000_000} MB", "under 16 MB");
        Check("40 reads at 3x: pinned objects left", info.PinnedObjectsCount < 10 ? "under 10" : $"{info.PinnedObjectsCount}", "under 10");
        Check("the heap compacts gappy large objects (System.GC.ConserveMemory in the csproj)", $"{GC.GetConfigurationVariables().GetValueOrDefault("GCConserveMem")}", "5");
    }

    /// <summary>
    /// The game window's frames are cropped on the graphics card (1.0.31): a read brings back only its rectangle, never
    /// the whole frame (44 MB at 5120x2160, two of them held at once before), with the same pixels the whole-frame way gave.
    /// </summary>
    static unsafe void CaptureCardTests(Action<string, string, string> Check)
    {
        Console.WriteLine("Reading the game window copies only what is read:");
        const int W = 2560, H = 1080;
        using var frame = new System.Drawing.Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var fd = frame.LockBits(new System.Drawing.Rectangle(0, 0, W, H), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        for (int y = 0; y < H; y++)
        {
            uint* row = (uint*)((byte*)fd.Scan0 + (long)y * fd.Stride);
            for (int x = 0; x < W; x++) row[x] = 0xFF000000u | (uint)((x * 7 + y * 3) & 255) << 16 | (uint)((x ^ y) & 255) << 8 | (uint)((x * y) >> 4 & 255);
        }
        frame.UnlockBits(fd);
        var surface = Ocr.WindowCapture.SurfaceForTest(frame);
        if (surface == null) { Console.WriteLine("  (no Direct3D device on this PC: skipped)"); return; }
        string Same(System.Drawing.Bitmap? got, System.Drawing.Bitmap want)
        {
            if (got == null) return "nothing";
            if (got.Size != want.Size) return $"{got.Width}x{got.Height}";
            var a = got.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, got.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var b = want.LockBits(new System.Drawing.Rectangle(System.Drawing.Point.Empty, want.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            int bad = 0;
            for (int y = 0; y < got.Height; y++)
                if (!new ReadOnlySpan<byte>((byte*)a.Scan0 + (long)y * a.Stride, got.Width * 4).SequenceEqual(new ReadOnlySpan<byte>((byte*)b.Scan0 + (long)y * b.Stride, got.Width * 4))) bad++;
            got.UnlockBits(a); want.UnlockBits(b);
            return bad == 0 ? "same pixels" : $"{bad} rows differ";
        }
        var r = new System.Drawing.Rectangle(693, 514, 864, 479);
        try
        {
            Ocr.WindowCapture.ResetForTest();
            Ocr.WindowCapture.OfferForTest(surface);
            using var want = frame.Clone(r, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var got = Ocr.WindowCapture.CropForTest(r)) Check("a chat-sized crop from the card", Same(got, want), "same pixels");
            using (var got = Ocr.WindowCapture.CropForTest(new System.Drawing.Rectangle(2400, 1000, 600, 300))) Check("...a crop past the frame's edge is cut to it", got == null ? "nothing" : $"{got.Width}x{got.Height}", "160x80");
            using var thumbWant = Ocr.FrameThumb.Shrink(frame);
            using (var got = Ocr.WindowCapture.ThumbForTest(new System.Drawing.Rectangle(0, 0, W, H), thumbWant.Width, thumbWant.Height)) Check("the scene thumbnail from the card's rows", Same(got, thumbWant), "same pixels");
            Check("...no whole frame came into memory", $"{Ocr.WindowCapture.Copies} whole, {Ocr.WindowCapture.CardReads} card reads", "0 whole, 3 card reads");
            long thumbBytes = 2L * thumbWant.Height * W * 4;
            Check("...and only the crops' bytes came back", $"{Ocr.WindowCapture.CardBytes}", $"{(long)r.Width * r.Height * 4 + 160 * 80 * 4 + thumbBytes}");
            // a failure is not for good (2026-12-10: Steven's tracker failed once 658 crops in, then copied whole frames for 27 hours)
            Ocr.WindowCapture.FailCardForTest = 1;
            using (var got = Ocr.WindowCapture.CropForTest(r)) Check("a crop the card fails comes from a whole frame", Same(got, want), "same pixels");
            Check("...and the card waits before its next try", $"{Ocr.WindowCapture.CardStateForTest}", "(True, True)");
            using (var got = Ocr.WindowCapture.CropForTest(r)) Check("...a crop while it waits comes from that frame", $"{Same(got, want)}, {Ocr.WindowCapture.Copies} whole", "same pixels, 1 whole");
            Ocr.WindowCapture.CardRetryNowForTest();
            long reads = Ocr.WindowCapture.CardReads;
            using (var got = Ocr.WindowCapture.CropForTest(r)) Check("...once the wait is over the card crops again", $"{Same(got, want)}, {Ocr.WindowCapture.CardReads - reads} card read", "same pixels, 1 card read");
            Check("...and the whole frame is let go", $"{Ocr.WindowCapture.CardStateForTest}", "(False, False)");
            // the way it was, kept for a card that can't crop: the same pixels, one whole frame copied
            Ocr.WindowCapture.ResetForTest();
            Ocr.WindowCapture.NoCardForTest = true;
            Ocr.WindowCapture.OfferForTest(surface);
            using (var got = Ocr.WindowCapture.CropForTest(r)) Check("the whole-frame way gives the same crop", Same(got, want), "same pixels");
            using (var got = Ocr.WindowCapture.ThumbForTest(new System.Drawing.Rectangle(0, 0, W, H), thumbWant.Width, thumbWant.Height)) Check("...and the same thumbnail", Same(got, thumbWant), "same pixels");
            Check("...from one whole frame", $"{Ocr.WindowCapture.Copies} whole, {Ocr.WindowCapture.CardReads} card reads", "1 whole, 0 card reads");
        }
        finally { Ocr.WindowCapture.NoCardForTest = false; Ocr.WindowCapture.ResetForTest(); }
    }

    static void MeterTests(Action<string, string, string> Check)
    {
        Console.WriteLine("The meter's health numbers (beside health, 1.0.22):");
        Accuracy.Reset();
        Check("no window has told the reader's state: no meter in the report", $"{Accuracy.Take().Meter == null}", "True");
        // the reader's word, from the facts the window decides its card on (Ui/MainWindow.MeterBlock.cs)
        string W(bool enabled, bool on, bool installed, bool admin, bool adminOnly, string state, TimeSpan? noServer = null, bool installedThisRun = false) =>
            KinahLedger.Ui.MeterBlocks.ReaderWord(on, KinahLedger.Ui.MeterBlocks.Decide(enabled, on, installed, admin, adminOnly, state, noServer, installedThisRun), state) ?? "null";
        Check("reader: running", W(true, true, true, false, false, "On (Npcap): counting"), "on");
        Check("reader: switched off in Settings", W(false, false, true, false, false, "Off in Options"), "off");
        Check("reader: no Npcap, not administrator", W(true, false, false, false, false, "Off: install Npcap (npcap.com)"), "no_npcap");
        Check("reader: Npcap for administrators only", W(true, false, true, false, true, "Off: Npcap: access denied"), "admins_only");
        Check("reader: no server connection for minutes (a ping booster)", W(true, false, true, false, false, "Waiting for the game to connect to its server", TimeSpan.FromMinutes(4)), "no_server");
        Check("reader: Npcap installed while running (the restart card)", W(true, false, true, false, false, "Off: Npcap: x", installedThisRun: true), "failed");
        Check("reader: any other Off", W(true, false, true, true, false, "Off: something broke"), "failed");
        Check("reader: a build without the reader", W(true, false, true, true, false, "Off: this build can't read"), "failed");
        Check("reader: only waiting for the game: no word (the last one stays)", W(true, false, true, false, false, "Waiting for the game"), "null");
        Check("reader: waiting for its server under the booster's minutes: no word", W(true, false, true, false, false, "Waiting for the game to connect to its server", TimeSpan.FromMinutes(1)), "null");
        MeterHealth.Reader("no_npcap"); MeterHealth.Reader(null); MeterHealth.Reader("bogus");
        Check("a wait keeps the last word; a word the site doesn't know is refused", MeterHealth.ReaderNow ?? "null", "no_npcap");
        MeterHealth.Reader("on");

        // the reader: two connections, the own id known on the first 7.5 s after its first data, never on the second
        var pr = new KinahLedger.Packets.PacketReader();
        var c0 = new DateTime(2026, 11, 18, 20, 0, 0, DateTimeKind.Utc);
        pr.ConnectionForTest(c0);
        pr.SelfHealth(new KinahLedger.Packets.SelfState(0, 0, null, 0, 0, 12, 0, 0, null, 0, 12, null, null), c0.AddSeconds(3));
        var known = new KinahLedger.Packets.SelfState(424242, 2, c0.AddSeconds(7.5), 0, 1, 12, 0, 100, null, 1, 12, null, null);
        pr.SelfHealth(known, c0.AddSeconds(8));
        pr.SelfHealth(known, c0.AddSeconds(9));
        pr.ConnectionForTest(c0.AddMinutes(5));
        for (int i = 0; i < 3; i++) pr.TakeBoss(new KinahLedger.Packets.DamageDealt(c0, 424242, 9, 500, "Myname", SourceIsYou: true));
        for (int i = 0; i < 5; i++) pr.TakeBoss(new KinahLedger.Packets.DamageDealt(c0, 77, 9, 300, "Someone"));
        pr.TakeBoss(new KinahLedger.Packets.DamageDealt(c0, 0, 9, 300, Reason: 2));   // HP lost with no hit to name: no row
        pr.TakeBoss(new KinahLedger.Packets.DamageDealt(c0, 77, 9, 0, "Someone"));    // no damage: no row
        MeterHealth.ReaderOn(61.7); MeterHealth.ReaderOn(500);   // the second is a sleep, not reading
        // the parser: a fight with your damage, one with others' only, one with no damage at all
        KinahLedger.Parser.Fighter F(bool you, long dmg) => new() { You = you, Damage = dmg, Name = you ? "Myname" : "Someone" };
        KinahLedger.Parser.BossParser.FightHealth(new KinahLedger.Parser.Encounter { Roster = { F(true, 10), F(false, 5) } });
        KinahLedger.Parser.BossParser.FightHealth(new KinahLedger.Parser.Encounter { Roster = { F(true, 0), F(false, 5) } });
        KinahLedger.Parser.BossParser.FightHealth(new KinahLedger.Parser.Encounter { Roster = { F(true, 0) } });
        MeterHealth.SelfCheckShown(); MeterHealth.FullscreenSeen();
        MeterHealth.Pass(120, false); MeterHealth.Pass(80.5, true); MeterHealth.Pass(80.5, true); MeterHealth.Pass(-3, true);
        var rep = Accuracy.Take();
        var json = JsonSerializer.Serialize(AccuracyPayload.From(rep with { Health = new() { ["reading_s"] = 62 } }, "abc"));
        Console.WriteLine("    sample: " + json);
        var meter = JsonNode.Parse(json)!["meter"]!.AsObject();
        Check("the payload: health, then meter", string.Join(",", JsonNode.Parse(json)!.AsObject().Select(kv => kv.Key)), "app,install,health,meter");
        Check("meter: exactly the spec's keys, in order", string.Join(",", meter.Select(kv => kv.Key)), string.Join(",", MeterHealth.Keys));
        Check("meter: the counts", string.Join(" ", meter.Select(kv => kv.Value!.ToString())), "on 61 1 7 1 2 3 5 1 1 1 1 3 2 281");
        Check("meter: numbers only, beside the reader's word", string.Join(",", meter.Where(kv => kv.Key != "reader").Select(kv => kv.Value!.GetValueKind()).Distinct()), "Number");
        var mtext = meter.ToJsonString();
        Check("meter: no names, no ids", $"{mtext.Contains("Myname")} {mtext.Contains("Someone")} {mtext.Contains("424242")} {mtext.Contains("abc")}", "False False False False");

        var next = Accuracy.Take().Meter!;
        Check("taken means started over (the part of a second stays)", $"{next.reader} {next.reader_on_s} {next.self_known} {next.conns} {next.own_hits} {next.fights_own} {next.fullscreen} {next.passes}", "on 0 0 0 0 0 0 0");
        Accuracy.Restore(rep);
        var back = Accuracy.Take().Meter!;
        Check("a failed send puts the meter's counts back", $"{back.reader_on_s} {back.self_conns} {back.own_hits} {back.other_hits} {back.fights_none} {back.self_check_shown} {back.pass_ms}", "61 1 3 5 1 1 281");
        MeterHealth.Pass(1e9, false);
        Accuracy.Restore(new AccuracyReport(new(), new(), null, new MeterPayload("on", 20_000_000, 1, 0, 0, 0, 30_000_000, 0, 0, 0, 0, 0, 0, 0, 0)));
        var big = Accuracy.Take().Meter!;
        Check("values held to the site's COUNTER_MAX; a pass of minutes isn't one", $"{big.reader_on_s} {big.own_hits} {big.passes}", "10000000 10000000 0");
        Accuracy.Reset();
    }

    static string Regex(string s, string pattern) => string.Join(",", System.Text.RegularExpressions.Regex.Matches(s, pattern).Select(m => m.Groups[1].Value));

    static string Item(IEnumerable<GameEvent> evs, ItemDictionary items)
    {
        var a = evs.OfType<ItemAcquired>().FirstOrDefault();
        return a == null ? "nothing" : items.NameOf(a.ItemId) + (a.Via.Contains("guessed") ? " (guessed)" : "");
    }

    static string D((GameEvent Event, bool Confirmed, string Note) d, ItemDictionary items) =>
        $"{(d.Event is ItemAcquired a ? items.NameOf(a.ItemId) : "?")} confirmed={d.Confirmed} unconfirmed={d.Event.Unconfirmed}";
}
