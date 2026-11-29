using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using KinahLedger.Parser;

namespace KinahLedger.Ui;

public static partial class WpfApp
{
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr ResizeTestExStyle(IntPtr hWnd, int index);

    /// <summary>
    /// options-test, KL_OPTIONS_ONLY=resize (Steven, 2026-11-29: "allow me to drag and resize dps meter in all directions"): the
    /// Parser's own window resizes from each of its four edges and four corners, the edges across from the ones held staying
    /// where they were; left and right set its width, top and bottom its size; within their limits; at the overlays' 100%,
    /// 110% and Steven's 135%, with click-through on (the window still lets clicks through); in every meter look.
    /// </summary>
    static void MeterResizeChecks(Action<bool, string> check)
    {
        var at = new DateTime(2026, 11, 13, 21, 30, 0, DateTimeKind.Utc);
        var (_, sample) = ParserDemo.Sample(at);
        double w0 = HudStackLook.FightWidth;
        var o = new ParserOverlay(still: true) { Left = -12000, Top = -12000 };
        try
        {
            o.Draw(sample!, at); o.Show(); DoEvents();
            var h = new WindowInteropHelper(o).Handle;
            int widths = 0, sizes = 0, drops = 0;
            o.FightWidthSet += _ => widths++;
            o.SizeSet += _ => sizes++;
            o.Dropped += (_, _, _) => drops++;
            const ParserOverlay.Grip L = ParserOverlay.Grip.Left, R = ParserOverlay.Grip.Right, T = ParserOverlay.Grip.Top, B = ParserOverlay.Grip.Bottom;
            var grips = new[] { L, R, T, B, L | T, R | T, L | B, R | B };
            void Reset(double scale)
            {
                o.SetScale(scale); o.Zoom = 1;
                HudStackLook.FightWidth = 420; o.ApplyFightWidth(); DoEvents();
                Native.MoveTo(h, -12000, -11000); DoEvents();
            }

            // where a press resizes: each edge and corner of the meter's frame, never its middle or a little way in
            string? GripsWrong()
            {
                var f = o.FrameInForTest;
                if (f.IsEmpty || f.Width < 40 || f.Height < 40) return $"frame {f}";
                double mx = f.Left + f.Width / 2, my = f.Top + f.Height / 2;
                var want = new (Point P, ParserOverlay.Grip G)[]
                {
                    (new(f.Left + 2, my), L), (new(f.Right - 2, my), R), (new(mx, f.Top + 2), T), (new(mx, f.Bottom - 2), B),
                    (new(f.Left + 3, f.Top + 3), L | T), (new(f.Right - 3, f.Top + 3), R | T), (new(f.Left + 3, f.Bottom - 3), L | B), (new(f.Right - 3, f.Bottom - 3), R | B),
                    (new(f.Left + 12, f.Top + 2), L | T), (new(f.Right - 2, f.Bottom - 12), R | B),   // a corner is a little longer than an edge is deep
                    (new(mx, my), 0), (new(f.Left + 12, my), 0), (new(mx, f.Top + 12), 0), (new(f.Right - 12, my), 0), (new(mx, f.Bottom - 12), 0),
                    (new(f.Left - 3, my), 0), (new(f.Right + 3, my), 0),
                };
                var bad = want.Where(x => o.GripAt(x.P) != x.G && !(x.G is T or B && o.OverControl(x.P) && o.GripAt(x.P) == 0)).Select(x => $"{x.G} at {x.P.X:0},{x.P.Y:0} reads {o.GripAt(x.P)}").ToList();
                return bad.Count == 0 ? null : string.Join("; ", bad);
            }

            // one drag: the held edges follow the pointer, the others stay; what it saves
            string? Drag(ParserOverlay.Grip g, int dx, int dy, bool shrinkToLimit = false)
            {
                var f0 = o.FrameOnScreenForTest;
                widths = sizes = drops = 0;
                if (!o.ResizeForTest(g, dx, dy)) return "no resize started";
                DoEvents();
                var f1 = o.FrameOnScreenForTest;
                double tolW = 3, tolH = Math.Max(4, f0.Height * 0.015);
                var bad = new List<string>();
                // the edges across from the ones held stay where they were
                if (g.HasFlag(L)) { if (Math.Abs(f1.Right - f0.Right) > 2) bad.Add($"right edge moved {f0.Right:0}->{f1.Right:0}"); }
                else if (Math.Abs(f1.Left - f0.Left) > 2) bad.Add($"left edge moved {f0.Left:0}->{f1.Left:0}");
                if (g.HasFlag(T)) { if (Math.Abs(f1.Bottom - f0.Bottom) > 2) bad.Add($"bottom edge moved {f0.Bottom:0}->{f1.Bottom:0}"); }
                else if (Math.Abs(f1.Top - f0.Top) > 2) bad.Add($"top edge moved {f0.Top:0}->{f1.Top:0}");
                if (!shrinkToLimit)
                {
                    // the held edges are where the pointer took them; a side not held keeps its length
                    double wantW = f0.Width + (g.HasFlag(L) ? -dx : g.HasFlag(R) ? dx : 0), wantH = f0.Height + (g.HasFlag(T) ? -dy : g.HasFlag(B) ? dy : 0);
                    if (Math.Abs(f1.Width - wantW) > tolW) bad.Add($"width {f0.Width:0}->{f1.Width:0}, wanted {wantW:0}");
                    if (Math.Abs(f1.Height - wantH) > tolH) bad.Add($"height {f0.Height:0}->{f1.Height:0}, wanted {wantH:0}");
                    bool hz = (g & (L | R)) != 0, vt = (g & (T | B)) != 0;
                    if (hz && widths != 1) bad.Add($"width saved {widths}x");
                    if (sizes != (vt ? 1 : 0)) bad.Add($"size saved {sizes}x");
                    if (drops != 1) bad.Add($"place saved {drops}x");
                }
                return bad.Count == 0 ? null : $"{g}: {string.Join(", ", bad)}";
            }

            foreach (var (scale, ct) in new[] { (1.0, false), (1.1, false), (1.35, true), (1.35, false) })
            {
                Reset(scale);
                o.SetClickThrough(ct); DoEvents();
                string? grip = GripsWrong();
                check(grip == null, $"Parser: the meter's 4 edges and 4 corners take a press to resize it, its middle doesn't (Size {scale:0.##}, click-through {(ct ? "on" : "off")}){(grip == null ? "" : ": " + grip)}");
                var wrong = new List<string>();
                foreach (var g in grips)
                {
                    // out from each edge, then back in
                    int dx = g.HasFlag(L) ? -40 : g.HasFlag(R) ? 40 : 0, dy = g.HasFlag(T) ? -30 : g.HasFlag(B) ? 30 : 0;
                    Reset(scale);
                    if (Drag(g, dx, dy) is { } a) wrong.Add("out " + a);
                    if (Drag(g, -dx / 2, -dy / 2) is { } b) wrong.Add("in " + b);
                }
                check(wrong.Count == 0, $"...dragged from each of them it grows and shrinks with the pointer, the edges across staying put, its width and size and place saved (Size {scale:0.##}){(wrong.Count == 0 ? "" : ": " + string.Join(" | ", wrong))}");
                // all the way in: the smallest it goes, still a meter (the width's limit, the size's), the edges across still put
                Reset(scale);
                var tiny = new List<string>();
                if (Drag(R | B, -2000, -2000, shrinkToLimit: true) is { } c) tiny.Add(c);
                double smallest = ParserOverlay.ScaleOf(scale, ParserPrefs.MinSize);
                if (HudStackLook.FightWidth != HudStackLook.FightWidthMin || Math.Abs(o.ScaleForTest - smallest) > 0.01) tiny.Add($"width {HudStackLook.FightWidth}, drawn at {o.ScaleForTest:0.##}");
                Reset(scale);
                if (Drag(L | T, 3000, 3000, shrinkToLimit: true) is { } d) tiny.Add(d);
                Reset(scale);
                if (Drag(L | T, -3000, -3000, shrinkToLimit: true) is { } e) tiny.Add(e);
                if (HudStackLook.FightWidth != HudStackLook.FightWidthMax || Math.Abs(o.ScaleForTest - ParserOverlay.ScaleOf(scale, ParserPrefs.MaxSize)) > 0.01) tiny.Add($"at its biggest: width {HudStackLook.FightWidth}, drawn at {o.ScaleForTest:0.##}");
                check(tiny.Count == 0, $"...and no smaller than {HudStackLook.FightWidthMin:0} wide at {ParserPrefs.MinSize:0.#}x, no bigger than {HudStackLook.FightWidthMax:0} at {ParserPrefs.MaxSize:0.#}x, the edges across still put (Size {scale:0.##}){(tiny.Count == 0 ? "" : ": " + string.Join(" | ", tiny))}");
                if (ct)
                {
                    long ex = ResizeTestExStyle(h, -20).ToInt64();
                    check((ex & Native.ExTransparent) != 0 && !o.OverEdgeForTest, "...with click-through on the window still lets clicks through after a resize (only an edge under the pointer takes it)");
                }
                o.SetClickThrough(false);
            }

            // every look the meter's window can wear: its edges and corners, and a resize from two opposite corners
            Reset(1.35);
            var looks = HudThemes.All.SelectMany(t => OptionsWindow.ParserLooksOf(t.Key)).Distinct().ToList();
            var lookBad = new List<string>();
            foreach (var look in looks)
            {
                o.Look = look; o.Draw(sample!, at); Reset(1.35);
                if (GripsWrong() is { } gw) { lookBad.Add($"{look}: {gw}"); continue; }
                if (Drag(R | B, 30, 24) is { } a) lookBad.Add($"{look}: {a}");
                Reset(1.35);
                if (Drag(L | T, -30, -24) is { } b) lookBad.Add($"{look}: {b}");
            }
            o.Look = ParserPrefs.StandardLook; o.Draw(sample!, at);
            check(looks.Count >= 30 && lookBad.Count == 0, $"...in every look ({looks.Count}), at Size 1.35: its edges and corners where the meter's frame is, a corner drag following the pointer{(lookBad.Count == 0 ? "" : ": " + string.Join(" | ", lookBad))}");

            // the meter's own size is kept in parser.json, within its limits
            var p = new ParserPrefs { Size = 1.25 };
            var back = System.Text.Json.JsonSerializer.Deserialize<ParserPrefs>(System.Text.Json.JsonSerializer.Serialize(p));
            check(back?.Size == 1.25 && new ParserPrefs().Size == 1 && new ParserPrefs { Size = 9 }.Size == ParserPrefs.MaxSize && new ParserPrefs { Size = double.NaN }.Size == 1,
                $"...its size is saved with the Parser's settings (1.25 back as {back?.Size}), 1 by default, within {ParserPrefs.MinSize}-{ParserPrefs.MaxSize}");
        }
        finally
        {
            o.Close();
            HudStackLook.FightWidth = w0;
        }
    }
}
