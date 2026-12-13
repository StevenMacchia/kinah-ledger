using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

public static partial class WpfApp
{
    /// <summary>The Modern, Overdrive, Tactical and Wacky looks, which set a fight in place too (after Hype and the looks in <see cref="InPlaceLooks"/>).</summary>
    static readonly string[] MoreInPlaceLooks =
    {
        HudThemes.ModernGlass, HudThemes.ModernMono, HudThemes.ModernLine, HudThemes.ModernFade,
        HudThemes.Versus, HudThemes.Manga, HudThemes.Dragon, HudThemes.Aura,
        HudThemes.Fighter, HudThemes.Scorebug, HudThemes.Studio, HudThemes.Holo,
        HudThemes.Sticker, HudThemes.Neon, HudThemes.Goo, HudThemes.Arcade,
    };

    /// <summary>
    /// options-test (in ParserChecks): a hit and 7 s of clock (then the boss under a third and the clock past ten minutes) set
    /// each meter that does it (<see cref="InPlaceLooks"/>, <see cref="MoreInPlaceLooks"/>) in place (none built again); what it then shows is word for word what a look
    /// made anew for the same moment shows, and its panel (all but the rows) is pixel for pixel the panel the same look builds
    /// again for that moment, its rows too (2026-12-13: the rows were left out while how many times they had been set could leave
    /// pixels of their own apart: Arcade's art drew from its words' columns before they were laid out, so a heal figure that
    /// changed width shaded a partly lit LED cell from where it had been). Left out of the rows: the PB ghost's chip, which
    /// ThemeRows draws over them, its words drawn the same yet rasterized a pixel apart once the rows are moved to a panel built
    /// again (Sticker). A look made anew has none of the look's own state (Broadcast's), so its pixels are only reported.
    /// </summary>
    static void InPlaceLookChecks(ParserOverlay o, Encounter sample, Action<bool, string> check)
    {
        var at0 = new DateTime(2026, 11, 13, 21, 30, 0, DateTimeKind.Utc);
        List<string> Words() => FindTexts((DependencyObject)o.Content).Where(t => t.IsVisible).Select(BlockText).Where(x => x.Trim().Length > 0).ToList();
        byte[] Pixels(out int w, out int h)
        {
            var root = (FrameworkElement)o.Content;
            w = Math.Max(1, (int)Math.Ceiling(root.ActualWidth)); h = Math.Max(1, (int)Math.Ceiling(root.ActualHeight));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(root);
            var px = new byte[w * h * 4];
            rtb.CopyPixels(px, w * 4, 0);
            return px;
        }
        // where the rows are drawn (the look's own, or the Parser's), in the picture's pixels
        Int32Rect RowsBox()
        {
            var root = (FrameworkElement)o.Content;
            var rows = FindAll<ThemeRows>(root).Cast<FrameworkElement>().Concat(FindAll<ParserRows>(root)).FirstOrDefault(r => r.IsVisible);
            if (rows == null) return Int32Rect.Empty;
            var b = rows.TransformToAncestor(root).TransformBounds(new Rect(0, 0, rows.ActualWidth, rows.ActualHeight));
            int x = (int)Math.Floor(b.X), y = (int)Math.Floor(b.Y);
            return new Int32Rect(x, y, (int)Math.Ceiling(b.Right) - x, (int)Math.Ceiling(b.Bottom) - y);
        }
        // the PB ghost's chip over the rows (GhostMarks), in the picture's pixels: left out of the rows' comparison
        Int32Rect GhostChip()
        {
            var root = (FrameworkElement)o.Content;
            var line = FindAll<ThemeRows>(root).FirstOrDefault(r => r.IsVisible)?.GhostLineForTest;
            if (line is not { IsVisible: true, ChipRect: { } cr }) return Int32Rect.Empty;
            var b = line.TransformToAncestor(root).TransformBounds(cr);
            int x = (int)Math.Floor(b.X) - 1, y = (int)Math.Floor(b.Y) - 1;
            return new Int32Rect(x, y, (int)Math.Ceiling(b.Right) + 1 - x, (int)Math.Ceiling(b.Bottom) + 1 - y);
        }
        string Said(int off, string box, int rowsOff, int w, int h, int wo, int ho) =>
            off < 0 ? $"size {w}x{h} vs {wo}x{ho}" : (off > 0 ? $"{off} px differ in {box}" : "the same") + (rowsOff > 0 ? $", rows {rowsOff} px" : "");
        // a hit and 7 s of clock; then the boss under a third (the HP's low tone) and the clock past ten minutes (a wider clock:
        // Versus's box, Dragon's and Fighter's titles fitted to the room it leaves)
        var all = InPlaceLooks.Concat(MoreInPlaceLooks).ToList();   // every look that sets its fight in place: one check for them all
        foreach (var (lk, low) in all.Select(l => (l, false)).Concat(all.Select(l => (l, true))))
        {
            var hit = BossParser.Copy(sample);
            o.Look = lk; o.Draw(hit, at0); DoEvents();
            int built0 = HudThemeLook.FightsBuilt, set0 = HudThemeLook.FightsSet;
            foreach (var f in hit.Roster.Where(f => !f.Other && f.Damage > 0)) { f.Damage += 1_234_567; f.BossDamage += 1_234_567; }
            if (hit.BossMaxHp > 0) hit.BossHp = Math.Max(1, low ? hit.BossMaxHp / 5 : hit.BossHp - hit.BossMaxHp / 7);
            var at1 = at0.AddSeconds(low ? 600 - hit.Duration(at0).TotalSeconds + 2.4 : 7.3);
            o.Draw(hit, at1); DoEvents();
            int built = HudThemeLook.FightsBuilt - built0, set = HudThemeLook.FightsSet - set0;
            var inPlace = Words();
            var px0 = Pixels(out int w0, out int h0);
            var rowsBox = RowsBox();
            var chip = GhostChip();
            // the same look builds its panel again for the same moment (its rows kept, as between a fight's draws)
            o.ApplyFightWidth(); DoEvents();
            var pxB = Pixels(out int wB, out int hB);
            var (offB, boxB, rowsB) = Differ(px0, w0, h0, pxB, wB, hB, rowsBox, chip);
            // a look made anew (new rows too) for the same moment
            o.Look = "prism"; o.Look = lk; o.Draw(hit, at1); DoEvents();
            var fresh = Words();
            var px1 = Pixels(out int w1, out int h1);
            var (offF, boxF, rowsF) = Differ(px0, w0, h0, px1, w1, h1, rowsBox, chip);
            var diff = inPlace.Except(fresh).Concat(fresh.Except(inPlace)).Take(6).ToList();
            // KL_INPLACE_DUMP=<dir>: the pictures of a look that differs, to see where
            if ((offB != 0 || offF != 0 || rowsB > 0 || rowsF > 0) && Environment.GetEnvironmentVariable("KL_INPLACE_DUMP") is { Length: > 0 } dump)
                foreach (var (px, pw, ph, name) in new[] { (px0, w0, h0, "set"), (pxB, wB, hB, "built"), (px1, w1, h1, "fresh") })
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Pbgra32, null, px, pw * 4)));
                    using var fs = System.IO.File.Create(System.IO.Path.Combine(dump, $"{lk}-{(low ? "low" : "hit")}-{name}.png"));
                    enc.Save(fs);
                }
            check(set >= 1 && built == 0 && inPlace.SequenceEqual(fresh) && offB == 0 && rowsB == 0 && !rowsBox.IsEmpty && hit.BossHpLeft is not null,
                $"Parser: {(low ? "the boss under a third at " + InPlaceClock(hit, at1) : "a hit and 7 s of clock")} set the {lk} meter in place ({set} set, {built} built): it reads as a look made anew ({inPlace.Count} words{(diff.Count > 0 ? "; differ: " + string.Join(" | ", diff) : "")}) " +
                $"and its panel looks as one built again ({Said(offB, boxB, rowsB, w0, h0, wB, hB)}) (a look made anew: {Said(offF, boxF, rowsF, w0, h0, w1, h1)})");
        }
        o.Look = ParserPrefs.StandardLook; o.Draw(sample, at0); DoEvents();
    }

    /// <summary>Every element of a type under <paramref name="root"/> (the visual tree).</summary>
    static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T t) yield return t;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var c in FindAll<T>(VisualTreeHelper.GetChild(root, i))) yield return c;
    }

    /// <summary>
    /// Pixels that differ between two pictures (by more than 2 in a channel) outside <paramref name="rows"/>, and where; those
    /// inside it apart, but for those in <paramref name="skip"/>. -1 for pictures of different sizes.
    /// </summary>
    static (int Off, string Box, int Rows) Differ(byte[] a, int wa, int ha, byte[] b, int wb, int hb, Int32Rect rows, Int32Rect skip = default)
    {
        if (wa != wb || ha != hb) return (-1, "", 0);
        int off = 0, inRows = 0, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        for (int i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > 2 || Math.Abs(a[i + 1] - b[i + 1]) > 2 || Math.Abs(a[i + 2] - b[i + 2]) > 2 || Math.Abs(a[i + 3] - b[i + 3]) > 2)
            {
                int x = i / 4 % wa, y = i / 4 / wa;
                if (x >= rows.X && x < rows.X + rows.Width && y >= rows.Y && y < rows.Y + rows.Height)
                {
                    if (!(x >= skip.X && x < skip.X + skip.Width && y >= skip.Y && y < skip.Y + skip.Height)) inRows++;
                    continue;
                }
                off++;
                x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
            }
        return (off, off > 0 ? $"{x0},{y0}-{x1},{y1}" : "", inRows);
    }

    static string InPlaceClock(Encounter e, DateTime now) => e.ClockText(now);
}
