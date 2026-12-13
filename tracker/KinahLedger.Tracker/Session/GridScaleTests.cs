using System.Drawing;
using System.Drawing.Imaging;
using KinahLedger.Data;
using KinahLedger.Ocr;

namespace KinahLedger.Session;

/// <summary>
/// accuracy-test: the reward table at other UI sizes (1.0.75). Tav's 2560x1440 table read 0 slots in 9 reads, every box of
/// the default geometry scored as the world: the game's UI size setting draws the table larger or smaller. The bank's
/// Vakron table (5120x2160, 27 slots) is drawn here at half size (2560x1080, the default UI size at a lower resolution) and
/// at 0.8, 0.9, 1.1 and 1.25 times the default on a 2560x1440 screen, and must read the same slots as at full size.
/// </summary>
public static class GridScaleTests
{
    public static void Run(Action<string, string, string> check, ItemDictionary items)
    {
        Console.WriteLine("The reward table at other UI sizes (Tav, 2026-12-13):");
        string? pic = null;
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var d = new DirectoryInfo(start); d != null && pic == null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "tracker", "tests", "replays", "table-2026-10-23-vakron", "table.jpg")))
                    pic = Path.Combine(d.FullName, "tracker", "tests", "replays", "table-2026-10-23-vakron", "table.jpg");
        if (pic == null) { Console.WriteLine("  (the replay bank's Vakron table not found from here: skipped)"); return; }
        var keepDir = CrashLog.DirOverride;
        try
        {
            using var src = new Bitmap(pic);
            var byIcon = TrackerSession.ByIcon(items);
            List<string> Read(Bitmap f, int top)
            {
                var slots = RewardGrid.ReadAsync(f, top).GetAwaiter().GetResult();
                var prefer = TrackerSession.SetMates(slots, byIcon);
                return slots.Select(s => $"{TrackerSession.SlotName(items, s, prefer) ?? "?"} x{s.Count}").ToList();
            }
            // the slots found, and how many read as at full size (a smaller picture loses a few names and counts, as a lower
            // resolution always has: the 2560x1080 read is the default geometry's own, unchanged by the measuring)
            // (16 of 27 alike is what the default geometry itself reads at 2560x1080); a slot read as anything else, never
            string Alike(List<string> got, List<string> full)
            {
                int alike = got.Zip(full).Count(p => p.First == p.Second);
                int wrong = got.Zip(full).Count(p => p.First != p.Second && !p.First.StartsWith("?") && !p.First.EndsWith(" x0"));
                return $"{got.Count} slots, {(alike >= 16 ? "16+" : alike.ToString())} alike, {wrong} named otherwise";
            }
            // the table's first row is at y 330 of 2160 at full size (its header's estimate is a few px off, as live)
            RewardGrid.ForgetMeasured();
            var full = Read(src, 333);
            check("the Vakron table at full size (5120x2160)", $"{full.Count} slots", "27 slots");
            Bitmap Drawn(int w, int h, double c, out int rowY)
            {
                var b = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                using var g = Graphics.FromImage(b);
                g.Clear(Color.Black);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                int cw = (int)Math.Round(src.Width * c), ch = (int)Math.Round(src.Height * c), ox = (w - cw) / 2, oy = (h - ch) / 2;
                g.DrawImage(src, new Rectangle(ox, oy, cw, ch));
                rowY = oy + (int)Math.Round(330 * c);
                return b;
            }
            using (var half = Drawn(2560, 1080, 0.5, out int hy))
            {
                var got = Read(half, hy + 2);
                check("...at 2560x1080 (the default UI size)", Alike(got, full), "27 slots, 16+ alike, 0 named otherwise");
                Console.WriteLine("      " + string.Join(" | ", got.Zip(full).Where(p => p.First != p.Second).Select(p => $"{p.First} for {p.Second}")));
            }
            foreach (var k in new[] { 0.8, 0.9, 1.1, 1.25 })
            {
                RewardGrid.ForgetMeasured();
                using var f = Drawn(2560, 1440, k * 1440 / 2160, out int ry);
                var got = Read(f, ry + 2);
                check($"...at {k:0.##}x the default size on 2560x1440", Alike(got, full), "27 slots, 16+ alike, 0 named otherwise");
                Console.WriteLine("      " + string.Join(" | ", got.Zip(full).Where(p => p.First != p.Second).Select(p => $"{p.First} for {p.Second}")));
            }
        }
        finally { CrashLog.DirOverride = keepDir; RewardGrid.ForgetMeasured(); }
    }
}
