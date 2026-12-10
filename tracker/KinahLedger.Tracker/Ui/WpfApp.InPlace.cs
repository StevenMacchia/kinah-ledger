using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

public static partial class WpfApp
{
    /// <summary>The looks that set a fight in place (HudThemeLook.RefreshFight) besides Hype: Modern, Overdrive, Tactical and Wacky.</summary>
    static readonly string[] InPlaceLooks =
    {
        HudThemes.ModernGlass, HudThemes.ModernMono, HudThemes.ModernLine, HudThemes.ModernFade,
        HudThemes.Versus, HudThemes.Manga, HudThemes.Dragon, HudThemes.Aura,
        HudThemes.Fighter, HudThemes.Scorebug, HudThemes.Studio, HudThemes.Holo,
        HudThemes.Sticker, HudThemes.Neon, HudThemes.Goo, HudThemes.Arcade,
    };

    /// <summary>
    /// options-test (in ParserChecks): a hit and 7 s of clock (then the boss under a third and the clock past ten minutes) set
    /// each of <see cref="InPlaceLooks"/>' meters in place (none built again); what it then shows is word for word what a look
    /// made anew for the same moment shows, and pixel for pixel the panel the same look builds again for that moment. (A look
    /// made anew has new rows: Arcade's partly lit LED cell can differ there by a shade, kept rows or not, so its pixels are
    /// only reported.)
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
        // a hit and 7 s of clock; then the boss under a third (the HP's low tone) and the clock past ten minutes (a wider clock:
        // Versus's box, Dragon's and Fighter's titles fitted to the room it leaves)
        foreach (var (lk, low) in InPlaceLooks.Select(l => (l, false)).Concat(InPlaceLooks.Select(l => (l, true))))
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
            // the same look builds its panel again for the same moment (its rows are kept between draws, as in a fight): the
            // panel set in place must be that picture exactly
            o.ApplyFightWidth(); DoEvents();
            var pxB = Pixels(out int wB, out int hB);
            var (offB, boxB) = Differ(px0, w0, h0, pxB, wB, hB);
            // a look made anew (new rows too) for the same moment: word for word the same
            o.Look = "prism"; o.Look = lk; o.Draw(hit, at1); DoEvents();
            var fresh = Words();
            var px1 = Pixels(out int w1, out int h1);
            var (offF, _) = Differ(px0, w0, h0, px1, w1, h1);
            var diff = inPlace.Except(fresh).Concat(fresh.Except(inPlace)).Take(6).ToList();
            // KL_INPLACE_DUMP=<dir>: the pictures of a look that differs, to see where
            if ((offB != 0 || offF != 0) && Environment.GetEnvironmentVariable("KL_INPLACE_DUMP") is { Length: > 0 } dump)
                foreach (var (px, pw, ph, name) in new[] { (px0, w0, h0, "set"), (pxB, wB, hB, "built"), (px1, w1, h1, "fresh") })
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(BitmapSource.Create(pw, ph, 96, 96, PixelFormats.Pbgra32, null, px, pw * 4)));
                    using var fs = System.IO.File.Create(System.IO.Path.Combine(dump, $"{lk}-{(low ? "low" : "hit")}-{name}.png"));
                    enc.Save(fs);
                }
            check(set >= 1 && built == 0 && inPlace.SequenceEqual(fresh) && offB == 0 && hit.BossHpLeft is not null,
                $"Parser: {(low ? "the boss under a third at " + InPlaceClock(hit, at1) : "a hit and 7 s of clock")} set the {lk} meter in place ({set} set, {built} built): it reads as a look made anew ({inPlace.Count} words{(diff.Count > 0 ? "; differ: " + string.Join(" | ", diff) : "")}) " +
                $"and looks as the panel built again ({(offB < 0 ? $"size {w0}x{h0} vs {wB}x{hB}" : offB > 0 ? $"{offB} pixels differ in {boxB}" : $"{w0}x{h0} the same")}; a look made anew: {(offF < 0 ? "another size" : $"{offF} px apart")})");
        }
        o.Look = ParserPrefs.StandardLook; o.Draw(sample, at0); DoEvents();
    }

    /// <summary>Pixels that differ between two pictures (by more than 2 in a channel), and where; -1 for pictures of different sizes.</summary>
    static (int Off, string Box) Differ(byte[] a, int wa, int ha, byte[] b, int wb, int hb)
    {
        if (wa != wb || ha != hb) return (-1, "");
        int off = 0, x0 = int.MaxValue, y0 = int.MaxValue, x1 = -1, y1 = -1;
        for (int i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > 2 || Math.Abs(a[i + 1] - b[i + 1]) > 2 || Math.Abs(a[i + 2] - b[i + 2]) > 2 || Math.Abs(a[i + 3] - b[i + 3]) > 2)
            {
                off++;
                int x = i / 4 % wa, y = i / 4 / wa;
                x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y);
            }
        return (off, off > 0 ? $"{x0},{y0}-{x1},{y1}" : "");
    }

    static string InPlaceClock(Encounter e, DateTime now) => e.ClockText(now);
}
