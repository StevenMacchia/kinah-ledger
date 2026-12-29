using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace KinahLedger.Ocr;

/// <summary>A recognized word and where it sits on screen, in screen pixels.</summary>
public sealed record OcrWordBox(string Text, Rectangle Box);

/// <summary>A recognized line and where it sits on screen, in screen pixels. Words carry their own boxes, so a table row can be split into columns.</summary>
public sealed record OcrLineBox(string Text, Rectangle Box, IReadOnlyList<OcrWordBox>? Words = null);

/// <summary>
/// Reads text from one rectangle of the screen using the text recognition built into Windows 10/11.
/// Nothing but that rectangle is captured, and nothing touches the game.
/// </summary>
public sealed class ScreenReader
{
    static OcrEngine? _shared;
    static OcrEngine NewEngine() { _extra++; return OcrEngine.TryCreateFromLanguage(new Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages() ?? Engine; }
    static int _extra;
    /// <summary>Recognizers made so far (copy-load --ocr --threads).</summary>
    public static int Engines => (_shared != null ? 1 : 0) + _extra;
    static OcrEngine Engine => _shared ??= OcrEngine.TryCreateFromLanguage(new Language("en-US"))
        ?? OcrEngine.TryCreateFromUserProfileLanguages()
        ?? throw new InvalidOperationException("Windows text recognition isn't available. In Settings > Time & language > Language, add English (United States) with the optional features.");

    readonly Rectangle _region;
    readonly int _scale;
    readonly TextScale? _auto;
    readonly object _lock = new();
    Bitmap? _thumb;
    bool _germanChat;

    public Rectangle Region => _region;

    /// <summary>A small copy of the last capture, so the window can show exactly what's being read.</summary>
    public Bitmap? Thumb { get { lock (_lock) return _thumb == null ? null : (Bitmap)_thumb.Clone(); } }

    /// <param name="auto">When given, the chat is enlarged by its factor (sized to the text on this screen) instead of
    /// <paramref name="scale"/>, and each read's word heights go back to it. Shared across readers, since a re-found chat
    /// keeps its text size.</param>
    public ScreenReader(Rectangle region, int scale, TextScale? auto = null)
    {
        if (region.Width < 20 || region.Height < 10) throw new ArgumentException("the chat region is too small; detect or pick it again");
        _region = region;
        _scale = Math.Clamp(scale, 1, 4);
        _auto = auto;
        _ = Engine;
    }

    /// <summary>The factor the next read enlarges the chat by.</summary>
    public double Factor => _auto?.Factor ?? _scale;

    /// <summary>
    /// The colour of each line's item name in the last read (its words other than the verb, counts and Kina), as the game
    /// drew it, for lines where one could be measured. The parser takes a garbled name's grade from it (GradeColours).
    /// </summary>
    public IReadOnlyList<(string Text, Color Accent)> LastAccents { get; private set; } = Array.Empty<(string, Color)>();

    /// <summary>
    /// The pixels of a screen rectangle: cut from the game window's own frames when window capture runs (so a window on
    /// top of the game is never read), else copied from the screen. Settings: ocr.windowCapture (on by default).
    /// </summary>
    public static Bitmap Capture(Rectangle region)
    {
        if (UseWindowCapture)
        {
            WindowCapture.Track(GameWindow.Handle);
            if (WindowCapture.TryCapture(region) is { } fromGame) return fromGame;
        }
        var bmp = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(region.Location, Point.Empty, region.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    public Bitmap Capture() => Capture(_region);

    /// <summary>Read the game window's own pixels when Windows allows it (Ocr/WindowCapture.cs). Off: copy the screen.</summary>
    public static bool UseWindowCapture { get; set; } = true;

    /// <summary>The enlarged picture's size and the factor used: <paramref name="scale"/>, kept within the recognizer's size limit and the aspect ratio.</summary>
    static (int W, int H, double F) SizeFor(Bitmap src, double scale)
    {
        double max = OcrEngine.MaxImageDimension;
        int sw = src.Width, sh = src.Height;
        double f = Math.Min(scale, Math.Min(max / sw, max / sh));
        return (Math.Max(1, (int)(sw * f)), Math.Max(1, (int)(sh * f)), f);
    }

    /// <summary>Upscale with smooth interpolation into <paramref name="dst"/>, filling it.</summary>
    static void Enlarge(Bitmap src, Bitmap dst)
    {
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(src, new Rectangle(0, 0, dst.Width, dst.Height));
    }

    /// <summary>
    /// <paramref name="src"/> enlarged by <paramref name="scale"/> and recognized, with the factor used. The enlarged picture
    /// is drawn straight into the recognizer's own bitmap (WindowCapture.DrawSoftware). Until 2026-12-10 it was drawn into
    /// a new 32-bit bitmap and copied over: the same bytes, but a second picture of up to 24 MB (the loot list at 3x on a
    /// 2160-high screen) allocated, filled and copied on every read.
    /// </summary>
    static async Task<(OcrResult Result, double Factor)> RecognizeAt(Bitmap src, double scale)
    {
        var (w, h, f) = SizeFor(src, scale);
        // a bitmap of this size kept from an earlier read is drawn over (WindowCapture.DrawKept), and goes back once recognized
        var soft = WindowCapture.DrawKept(w, h, dst => Enlarge(src, dst));
        OcrResult result;
        try { result = await Recognize(soft); }
        catch { soft.Dispose(); throw; }
        WindowCapture.GiveBack(soft);
        return (result, f);
    }

    /// <summary>parse-test: the recognizer's bytes for <paramref name="src"/> at <paramref name="scale"/>, drawn the old way (a new bitmap, copied) and the new way.</summary>
    internal static unsafe (byte[] Old, byte[] New) EnlargedForTest(Bitmap src, double scale)
    {
        var (w, h, _) = SizeFor(src, scale);
        static byte[] Bytes(SoftwareBitmap s)
        {
            var buf = new Windows.Storage.Streams.Buffer((uint)(s.PixelWidth * s.PixelHeight * 4));
            s.CopyToBuffer(buf);
            return System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(buf);
        }
        using var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        Enlarge(src, dst);
        var old = new byte[w * h * 4];
        var data = dst.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { for (int y = 0; y < h; y++) System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, old, y * w * 4, w * 4); }
        finally { dst.UnlockBits(data); }
        // drawn the way reads draw it: into a kept bitmap that last held another picture of this size (a mirror image and a
        // grey field over it), which must come out the same as a fresh one
        using (var other = new Bitmap(src)) { other.RotateFlip(RotateFlipType.RotateNoneFlipX); using (var g = Graphics.FromImage(other)) g.FillRectangle(Brushes.Gray, 0, 0, other.Width / 2, other.Height / 2); WindowCapture.GiveBack(WindowCapture.DrawKept(w, h, d => Enlarge(other, d))); }
        int reused = WindowCapture.SoftReused;
        var soft = WindowCapture.DrawKept(w, h, d => Enlarge(src, d));
        try { return (old, WindowCapture.SoftReused > reused ? Bytes(soft) : Array.Empty<byte>()); }
        finally { WindowCapture.GiveBack(soft); }
    }

    /// <summary>
    /// Makes coloured chat text readable: each pixel becomes its brightest channel (so green, blue and yellow
    /// item names are as bright as white text), the contrast is stretched, and the result is inverted to
    /// dark text on a light field, which the recognizer handles best.
    /// </summary>
    public static unsafe Bitmap Boost(Bitmap src)
    {
        // the size asked once: Width and Height are calls into GDI+ each time, and they were asked for every pixel
        int w = src.Width, h = src.Height;
        var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        var rect = new Rectangle(0, 0, w, h);
        var rs = src.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var ds = dst.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
        try
        {
            fixed (byte* lut = BoostLut)
                for (int y = 0; y < h; y++)
                {
                    byte* s = (byte*)rs.Scan0 + y * rs.Stride;
                    byte* d = (byte*)ds.Scan0 + y * ds.Stride;
                    for (int x = 0; x < w; x++, s += 4, d += 3)
                    {
                        byte m = s[0] > s[1] ? s[0] : s[1];
                        byte o = lut[s[2] > m ? s[2] : m];
                        d[0] = o; d[1] = o; d[2] = o;
                    }
                }
        }
        finally { src.UnlockBits(rs); dst.UnlockBits(ds); }
        return dst;
    }

    /// <summary>Boost's output for each brightest-channel value: stretched from 70..235 to 0..255, clamped, inverted.</summary>
    static readonly byte[] BoostLut = Enumerable.Range(0, 256).Select(v0 =>
    {
        const int lo = 70, hi = 235;
        int v = (v0 - lo) * 255 / (hi - lo);
        v = v < 0 ? 0 : v > 255 ? 255 : v;
        return (byte)(255 - v);
    }).ToArray();

    /// <summary>
    /// The target bar's enemy name is gold or yellow, often over a bright, busy sky or rock where plain brightness has no
    /// contrast. This keeps only warm, saturated, bright pixels (the name; white UI text and the scenery drop out) as
    /// black on white for the recognizer.
    /// </summary>
    public static unsafe Bitmap NameMask(Bitmap src)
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
                    int b = s[0], g = s[1], r = s[2];
                    bool gold = r >= 190 && g >= 140 && b <= 110 && r - b >= 110 && g - b >= 70;
                    byte o = gold ? (byte)0 : (byte)255;
                    d[0] = o; d[1] = o; d[2] = o;
                }
            }
        }
        finally { src.UnlockBits(rs); dst.UnlockBits(ds); }
        return dst;
    }

    /// <summary>Recognizes a bitmap the way the live reader does: optional boost, then upscale.</summary>
    public static async Task<List<string>> ReadBitmapAsync(Bitmap raw, bool boost, double scale)
    {
        using var src = boost ? Boost(raw) : (Bitmap)raw.Clone();
        var (result, _) = await RecognizeAt(src, scale);
        return result.Lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0).ToList();
    }

    // up to three recognitions at once, each on its own recognizer: the chat and the loot list beside the character are
    // read side by side, so a pass takes the time of the slower one instead of both (2026-10-22: rows up for three seconds
    // were read once during fast kills). The Market loop takes a free one like the others.
    static readonly SemaphoreSlim Gate = new(3, 3);
    static long _recognitions;
    /// <summary>Recognitions run so far, by every reader (parse-test: a read that stands on an earlier one runs none).</summary>
    public static long Recognitions => Interlocked.Read(ref _recognitions);
    static readonly System.Collections.Concurrent.ConcurrentBag<OcrEngine> Pool = new();

    /// <summary>
    /// The recognizer's picture, its pixels drawn straight in (WindowCapture.DrawSoftware). Until 2026-11-20 each read
    /// saved the bitmap as a BMP into a MemoryStream and decoded it back through a WinRT stream: every read pinned that
    /// stream's array (megabytes at 2-4x upscale) under handles Windows never let go of, so the arrays could be neither
    /// freed nor moved and the tracker grew past 1 GB within minutes on a 5120x2160 screen (Steven's "700 MB of RAM").
    /// </summary>
    static async Task<OcrResult> Recognize(SoftwareBitmap soft)
    {
        Interlocked.Increment(ref _recognitions);
        await Gate.WaitAsync();
        var eng = Pool.TryTake(out var free) ? free : _shared == null ? Engine : NewEngine();
        try { return await eng.RecognizeAsync(soft); }
        finally { Pool.Add(eng); Gate.Release(); }
    }

    /// <summary>Loads an image file (PNG, JPEG, WebP where Windows has the codec) into a 32-bit bitmap.</summary>
    public static async Task<Bitmap> LoadAsync(string path)
    {
        using var fs = File.OpenRead(path);
        using var ras = fs.AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(ras);
        using var soft = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var bmp = new Bitmap(soft.PixelWidth, soft.PixelHeight, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var buffer = new Windows.Storage.Streams.Buffer((uint)(data.Stride * bmp.Height));
            soft.CopyToBuffer(buffer);
            var bytes = System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(buffer);
            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, Math.Min(bytes.Length, data.Stride * bmp.Height));
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    /// <summary>Handed each capture before it is read (the miscount report keeps the last minute of them, when the player said yes).</summary>
    public Action<Bitmap>? Tap { get; set; }

    /// <summary>Handed each capture once it has been read, to keep (the caller then owns and disposes it): a rare drop's second read uses it.</summary>
    public Action<Bitmap>? Keep { get; set; }

    public async Task<List<string>> ReadAsync(string? savePng = null)
    {
        var raw = Capture();
        try
        {
            if (savePng != null) raw.Save(savePng, ImageFormat.Png);
            try { Tap?.Invoke(raw); } catch (Exception ex) { CrashLog.Write("report picture", ex); }
            return await ReadCaptureAsync(raw);
        }
        finally
        {
            if (Keep != null) { try { Keep(raw); } catch (Exception) { raw.Dispose(); } }
            else raw.Dispose();
        }
    }

    /// <summary>
    /// Reads a capture of the chat the way every live read does (boost, enlarge, recognize, name colours, text size). Also
    /// how report-replay reads a saved picture again.
    /// </summary>
    public async Task<List<string>> ReadCaptureAsync(Bitmap raw)
    {
        var k = Math.Min(1.0, Math.Min(166.0 / raw.Width, 76.0 / raw.Height));
        var small = new Bitmap(raw, new Size(Math.Max(1, (int)(raw.Width * k)), Math.Max(1, (int)(raw.Height * k))));
        lock (_lock) { _thumb?.Dispose(); _thumb = small; }
        using var boosted = Boost(raw);
        CaptureReads++;
        // the same pixels as the last read, at the same size: the recognizer would say the same again, so its answer stands
        // (ocr.chat_skip_same): no enlarging, no recognition, no name colours measured again
        bool skip = SkipSame?.Invoke() == true;
        ulong hash = skip ? PixelHash(boosted) : 0;
        double factor = Factor;
        if (skip && _same is { } last && last.Hash == hash && last.Factor == factor && last.Size == raw.Size)
        {
            SameSkips++;
            // the text size sees the same words again, as a read would have shown them
            if (_auto != null && _auto.Observe(last.Heights)) CrashLog.Note($"the chat's text is {_auto.TextPx:0} px tall on this screen: now read at {_auto.Factor:0.##}x (was {factor:0.##}x)");
            return new List<string>(last.Lines);
        }
        {
            var (result, f) = await RecognizeAt(boosted, factor);
            try { LastAccents = Accents(raw, result, f); }
            catch (Exception ex) { LastAccents = Array.Empty<(string, Color)>(); CrashLog.Write("name colours", ex); }
            if (NameSpans != null)
                try { NameSpans(raw, Spans(result, f)); } catch (Exception ex) { CrashLog.Write("name spans", ex); }
            var heights = result.Lines.SelectMany(l => l.Words).Where(w => w.Text.Count(char.IsLetter) >= 3).Select(w => w.BoundingRect.Height / f).ToList();
            if (_auto != null)
            {
                double was = _auto.Factor;
                if (_auto.Observe(heights)) CrashLog.Note($"the chat's text is {_auto.TextPx:0} px tall on this screen: now read at {_auto.Factor:0.##}x (was {was:0.##}x)");
            }
            var lines = result.Lines.Select(l => l.Text.Trim()).Where(t => t.Length > 0).ToList();
            _germanChat |= lines.Any(l => GermanChat.Signature().IsMatch(ChatParser.StripAccents(l)));
            // A newly located chat can have no legible words in the normal read yet.
            if (_germanChat || CaptureReads == 1 && !lines.Any(Reread.VerbWhole))
            {
                var gold = await ReadGoldChatAsync(raw, Point.Empty, Math.Max(factor, 3));
                var german = gold.Where(l => GermanChat.Currency(ChatParser.StripAccents(l.Text), default) != null).ToList();
                _germanChat |= german.Count >= 2;
                if (_germanChat && german.Count > 0) lines = MergeGermanChat(BoxesOf(result, Point.Empty, f), german);
            }
            _same = skip ? new SameRead(hash, factor, raw.Size, lines, heights) : null;
            return lines;
        }
    }

    internal static async Task<List<OcrLineBox>> ReadGoldChatAsync(Bitmap raw, Point origin, double scale)
    {
        using var mask = NameMask(raw);
        return await BoxesOf(mask, origin, scale);
    }

    internal static List<string> MergeGermanChat(List<OcrLineBox> normal, IReadOnlyList<OcrLineBox> goldRows)
    {
        foreach (var row in goldRows)
        {
            int middle = row.Box.Top + row.Box.Height / 2;
            bool SameRow(OcrLineBox line) => middle >= line.Box.Top && middle < line.Box.Bottom;
            if (normal.Any(l => SameRow(l) && GermanChat.Currency(ChatParser.CleanSystemLine(l.Text), default) != null)) continue;
            normal.RemoveAll(l => SameRow(l) && Math.Abs(l.Box.Left - row.Box.Left) < row.Box.Height * 2);
            normal.Add(row);
        }
        return normal.OrderBy(l => l.Box.Top).Select(l => l.Text).ToList();
    }

    /// <summary>The last recognized read, by its boosted pixels' fingerprint, for ocr.chat_skip_same.</summary>
    sealed record SameRead(ulong Hash, double Factor, Size Size, List<string> Lines, List<double> Heights);
    SameRead? _same;

    /// <summary>When set and true, a capture whose pixels match the last read's exactly isn't recognized again (ocr.chat_skip_same).</summary>
    public Func<bool>? SkipSame { get; set; }
    /// <summary>Captures read, and those of them skipped as unchanged, since this reader was made (the audit line).</summary>
    public int CaptureReads { get; private set; }
    public int SameSkips { get; private set; }

    /// <summary>A fingerprint of every pixel of a 24-bit picture (FNV-1a over each pixel's three bytes): any change shows.</summary>
    internal static unsafe ulong PixelHash(Bitmap bmp)
    {
        int w = bmp.Width, ht = bmp.Height;
        var data = bmp.LockBits(new Rectangle(0, 0, w, ht), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            ulong h = 14695981039346656037;
            for (int y = 0; y < ht; y++)
            {
                byte* row = (byte*)data.Scan0 + y * data.Stride;
                for (int x = 0; x < w; x++, row += 3) { h ^= (uint)(row[0] | row[1] << 8 | row[2] << 16); h *= 1099511628211; }
            }
            return h ^ (ulong)(w * 65537 + ht);
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>
    /// Handed each read's item-name spans (the line, its name words, their box in the capture) with the capture, before
    /// the capture is disposed: the name decoder's shadow crops them (Ocr/NameDecoder.cs). Unset: nothing is measured.
    /// </summary>
    public Action<Bitmap, IReadOnlyList<(string Line, string Name, Rectangle Box)>>? NameSpans { get; set; }

    /// <summary>Each line's name words (TextColour.NameWord) as one span, in the capture's pixels.</summary>
    static List<(string Line, string Name, Rectangle Box)> Spans(OcrResult result, double f)
    {
        var list = new List<(string, string, Rectangle)>();
        foreach (var line in result.Lines)
        {
            var words = line.Words.Where(w => TextColour.NameWord(w.Text)).ToList();
            if (words.Count == 0) continue;
            double l = words.Min(w => w.BoundingRect.X), t = words.Min(w => w.BoundingRect.Y);
            double r = words.Max(w => w.BoundingRect.X + w.BoundingRect.Width), b = words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);
            // a verb-first line ("Acquired Odyle x7."): its count follows the name, so the crop runs to the line's end and,
            // when OCR read no count, a little past it (the count's pixels are there even when OCR lost them, 2026-10-24
            // 13:07: "Acquired Odyle" for x7): the decoder reads the count with the name. A name-first line ends in its verb.
            var all = line.Words.ToList();
            int lastName = all.FindLastIndex(w => TextColour.NameWord(w.Text));
            bool verbAfter = all.Skip(lastName + 1).Any(w => System.Text.RegularExpressions.Regex.IsMatch(w.Text, @"^\W*acqu", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
            if (!verbAfter && lastName >= 0)
            {
                double lineRight = all.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
                bool count = all.Skip(lastName + 1).Any(w => System.Text.RegularExpressions.Regex.IsMatch(w.Text, @"^[x×*]", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
                double h = b - t;
                r = Math.Max(r, lineRight + (count ? 0 : h * 2.5));
            }
            var box = Rectangle.FromLTRB((int)(l / f), (int)(t / f), (int)Math.Ceiling(r / f), (int)Math.Ceiling(b / f));
            list.Add((line.Text.Trim(), string.Join(' ', words.Select(w => w.Text.Trim())), box));
        }
        return list;
    }

    /// <summary>Each line's item name colour, from the capture before it was turned grey (TextColour, NameWord).</summary>
    static unsafe List<(string Text, Color Accent)> Accents(Bitmap raw, OcrResult result, double f)
    {
        var list = new List<(string, Color)>();
        if (result.Lines.Count == 0) return list;
        var rect = new Rectangle(0, 0, raw.Width, raw.Height);
        var data = raw.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            // the capture's own pixels, read in place: no copy of the chat per read
            var px = new ReadOnlySpan<byte>((void*)data.Scan0, stride * raw.Height);
            foreach (var line in result.Lines)
            {
                long r = 0, g = 0, b = 0, n = 0;
                foreach (var w in line.Words)
                {
                    if (!TextColour.NameWord(w.Text)) continue;
                    var wb = w.BoundingRect;
                    var box = Rectangle.FromLTRB((int)(wb.X / f), (int)(wb.Y / f), (int)Math.Ceiling((wb.X + wb.Width) / f), (int)Math.Ceiling((wb.Y + wb.Height) / f));
                    if (TextColour.Of(px, stride, raw.Width, raw.Height, box) is not { } c) continue;
                    r += (long)c.Colour.R * c.Pixels; g += (long)c.Colour.G * c.Pixels; b += (long)c.Colour.B * c.Pixels; n += c.Pixels;
                }
                var text = line.Text.Trim();
                if (n > 0 && text.Length > 0) list.Add((text, Color.FromArgb((int)(r / n), (int)(g / n), (int)(b / n))));
            }
        }
        finally { raw.UnlockBits(data); }
        return list;
    }

    /// <summary>The whole game frame, scaled down, with the detected areas outlined: what the player sees as the live preview.</summary>
    public static Bitmap Frame(Rectangle game, int maxWidth, params (Rectangle box, Color color)[] marks)
    {
        using var raw = Capture(game);
        double k = Math.Min(1.0, maxWidth / (double)raw.Width);
        var bmp = new Bitmap(Math.Max(1, (int)(raw.Width * k)), Math.Max(1, (int)(raw.Height * k)), PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
        g.DrawImage(raw, new Rectangle(0, 0, bmp.Width, bmp.Height));
        foreach (var (box, color) in marks)
        {
            if (box.IsEmpty) continue;
            using var pen = new Pen(color, 2f);
            using var fill = new SolidBrush(Color.FromArgb(40, color));
            var r = new Rectangle((int)((box.X - game.X) * k), (int)((box.Y - game.Y) * k), Math.Max(3, (int)(box.Width * k)), Math.Max(3, (int)(box.Height * k)));
            g.FillRectangle(fill, r);
            g.DrawRectangle(pen, r);
        }
        return bmp;
    }

    /// <summary>Reads any screen rectangle and returns each line with its position, for finding the chat, the zone label and the Market.</summary>
    public static async Task<List<OcrLineBox>> ReadBoxesAsync(Rectangle region, int scale, bool boost = false)
    {
        using var raw = Capture(region);
        return await ReadBoxesAsync(raw, region.Location, scale, boost);
    }

    /// <summary>The same for a bitmap already in hand (a crop of a screenshot, in tests); origin is where its top-left sits on screen.</summary>
    public static async Task<List<OcrLineBox>> ReadBoxesAsync(Bitmap raw, Point origin, double scale, bool boost = false)
    {
        using var src = boost ? Boost(raw) : (Bitmap)raw.Clone();
        return await BoxesOf(src, origin, scale);
    }

    /// <summary>
    /// A boosted read (as <c>ReadBoxesAsync(raw, origin, scale, boost: true)</c>) that stands on the last recognized read's
    /// lines when the boosted pixels, place and size are exactly that read's and <paramref name="same"/> allows it (the loot
    /// list, ocr.list_skip_same). <paramref name="changedAt"/>: when another reader last saw the screen change.
    /// </summary>
    public static async Task<List<OcrLineBox>> ReadBoxesAsync(Bitmap raw, Point origin, double scale, SameBand<OcrLineBox> same, DateTime now, DateTime changedAt)
    {
        using var src = Boost(raw);
        ulong hash = PixelHash(src);
        if (same.Same(hash, origin, raw.Size, scale, now, changedAt) is { } kept) return kept;
        var lines = await BoxesOf(src, origin, scale);
        same.Recognized(hash, origin, raw.Size, scale, now, lines);
        return lines;
    }

    /// <summary>The picture as the recognizer reads it (enlarged by <paramref name="scale"/>), each line with its box on screen.</summary>
    static async Task<List<OcrLineBox>> BoxesOf(Bitmap src, Point origin, double scale)
    {
        var (result, f) = await RecognizeAt(src, scale);
        return BoxesOf(result, origin, f);
    }

    static List<OcrLineBox> BoxesOf(OcrResult result, Point origin, double f)
    {
        var list = new List<OcrLineBox>();
        foreach (var line in result.Lines)
        {
            double l = double.MaxValue, t = double.MaxValue, r = 0, b = 0;
            var words = new List<OcrWordBox>();
            foreach (var w in line.Words)
            {
                var wb = w.BoundingRect;
                l = Math.Min(l, wb.X); t = Math.Min(t, wb.Y); r = Math.Max(r, wb.X + wb.Width); b = Math.Max(b, wb.Y + wb.Height);
                var wt = w.Text.Trim();
                if (wt.Length > 0) words.Add(new OcrWordBox(wt, Rectangle.FromLTRB(origin.X + (int)(wb.X / f), origin.Y + (int)(wb.Y / f), origin.X + (int)Math.Ceiling((wb.X + wb.Width) / f), origin.Y + (int)Math.Ceiling((wb.Y + wb.Height) / f))));
            }
            if (r <= 0) continue;
            var box = Rectangle.FromLTRB(origin.X + (int)(l / f), origin.Y + (int)(t / f), origin.X + (int)Math.Ceiling(r / f), origin.Y + (int)Math.Ceiling(b / f));
            var text = line.Text.Trim();
            if (text.Length > 0) list.Add(new OcrLineBox(text, box, words));
        }
        return list;
    }
}

/// <summary>A picked rectangle (the chat, or the Market), kept per user so choosing it is a one-time step.</summary>
public static class RegionStore
{
    public const string ChatFile = "chat-region.json", MarketFile = "market-region.json";

    static string PathFor(string file)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KinahLedger");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, file);
    }

    public static Rectangle? Load(string file = ChatFile)
    {
        var p = PathFor(file);
        if (!File.Exists(p)) return null;
        var r = JsonSerializer.Deserialize<int[]>(File.ReadAllText(p));
        return r is { Length: 4 } ? new Rectangle(r[0], r[1], r[2], r[3]) : null;
    }

    public static void Save(Rectangle r, string file = ChatFile) => File.WriteAllText(PathFor(file), JsonSerializer.Serialize(new[] { r.X, r.Y, r.Width, r.Height }));
    public static void Clear(string file = ChatFile) { var p = PathFor(file); if (File.Exists(p)) File.Delete(p); }

    public static Rectangle? Parse(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var parts = s.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 4 && parts.All(x => int.TryParse(x, out _)) ? new Rectangle(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3])) : null;
    }
}
