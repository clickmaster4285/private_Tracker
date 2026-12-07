#if FACE_WINFORMS_LOCKER
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.Versioning;
using System.Windows.Forms;

namespace client.Services.FaceVerify.WinForms;

/// <summary>Lock-screen typefaces (design spec: Montserrat for the brand + alert title, Inter for the rest).</summary>
internal enum Ty
{
    /// <summary>Montserrat Bold 700 — "PAKISTAN CUSTOMS", "CAU".</summary>
    MontBold,
    /// <summary>Montserrat ExtraBold 800 — the alert title ("UNKNOWN PERSON DETECTED").</summary>
    MontExtraBold,
    /// <summary>Inter Regular 400 — security messages.</summary>
    InterRegular,
    /// <summary>Inter Medium 500 — camera information.</summary>
    InterMedium,
    /// <summary>Inter SemiBold 600 — section headings.</summary>
    InterSemiBold,
    /// <summary>Inter Bold 700 — digital clock.</summary>
    InterBold,
    /// <summary>Georgia Italic — the slogan.</summary>
    SerifItalic,
}

/// <summary>
/// Montserrat + Inter, embedded in client.dll (Assets/lock/fonts, SIL OFL 1.1) and loaded into a private
/// font collection, so the lock screens look the same on every PC without installing fonts.
/// Falls back to Segoe UI when a font cannot be loaded.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CiisFonts
{
    // One collection PER FILE: Inter Regular and Inter Bold both call themselves "Inter", and in a
    // shared collection GDI+ then picks either file for either weight (regular text came out bold).
    private static readonly Dictionary<string, FontFamily?> Families = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<PrivateFontCollection> Keep = new();
    private static readonly object Gate = new();

    private static FontFamily? Family(string file)
    {
        lock (Gate)
        {
            if (Families.TryGetValue(file, out var cached)) return cached;
            FontFamily? fam = null;
            try
            {
                using var s = typeof(CiisFonts).Assembly.GetManifestResourceStream("client.lock.fonts." + file);
                if (s is not null)
                {
                    var bytes = new byte[s.Length];
                    s.ReadExactly(bytes);
                    // GDI+ reads the font from this memory for as long as the process runs: never freed.
                    var mem = System.Runtime.InteropServices.Marshal.AllocCoTaskMem(bytes.Length);
                    System.Runtime.InteropServices.Marshal.Copy(bytes, 0, mem, bytes.Length);
                    var pc = new PrivateFontCollection();
                    pc.AddMemoryFont(mem, bytes.Length);
                    Keep.Add(pc);
                    fam = pc.Families.FirstOrDefault();
                }
            }
            catch { /* that face falls back to Segoe UI */ }
            Families[file] = fam;
            return fam;
        }
    }

    public static Font Create(Ty face, float px)
    {
        // style = the file's own style (Bold only for the files whose subfamily is "Bold"), so GDI+
        // never synthesises a fake weight.
        var (file, style, fallback, fallbackStyle) = face switch
        {
            Ty.MontBold => ("Montserrat-Bold.ttf", FontStyle.Bold, "Segoe UI", FontStyle.Bold),
            Ty.MontExtraBold => ("Montserrat-ExtraBold.ttf", FontStyle.Regular, "Segoe UI Black", FontStyle.Regular),
            Ty.InterMedium => ("Inter-Medium.ttf", FontStyle.Regular, "Segoe UI Semibold", FontStyle.Regular),
            Ty.InterSemiBold => ("Inter-SemiBold.ttf", FontStyle.Regular, "Segoe UI Semibold", FontStyle.Regular),
            Ty.InterBold => ("Inter-Bold.ttf", FontStyle.Bold, "Segoe UI", FontStyle.Bold),
            Ty.SerifItalic => ("", FontStyle.Italic, "Georgia", FontStyle.Italic),
            _ => ("Inter-Regular.ttf", FontStyle.Regular, "Segoe UI", FontStyle.Regular),
        };
        if (file.Length > 0 && Family(file) is { } fam && fam.IsStyleAvailable(style))
            return new Font(fam, px, style, GraphicsUnit.Pixel);
        try
        {
            return new Font(fallback, px, fallbackStyle, GraphicsUnit.Pixel);
        }
        catch
        {
            return new Font("Segoe UI", px, FontStyle.Regular, GraphicsUnit.Pixel);
        }
    }
}

/// <summary>
/// What one CIIS lock screen shows. The face lock and the ScreenGuard warning fill it in; the
/// <see cref="CiisLockSurface"/> paints the same branded layout for both, on every monitor.
/// </summary>
internal sealed class CiisLockView
{
    /// <summary>Red banner title; its last word is painted yellow ("UNKNOWN PERSON <b>DETECTED</b>").</summary>
    public string BannerTitle = "SCREEN LOCKED";
    public string BannerDetail = "";
    /// <summary>true = red warning banner, false = blue information banner.</summary>
    public bool BannerWarning = true;
    /// <summary>0..1 brightness pulse of the banner (ScreenGuard "breathing" warning).</summary>
    public double Pulse;

    /// <summary>Live camera picture. Null = <see cref="CenterTitle"/> / <see cref="CenterBody"/> instead.</summary>
    public Image? Camera;
    public string CameraLabel = "Camera: " + Environment.MachineName;
    public string CameraBadge = "";
    public bool CameraBadgeRed = true;
    public Image? Reference;

    public string CenterTitle = "";
    public string CenterBody = "";
    public string CenterAccent = "";
    public string CenterFooter = "";

    public (string Line1, string Line2)[] Status =
    {
        ("AI SURVEILLANCE", "ACTIVE"),
        ("SCREEN LOCKED", "FOR SECURITY"),
        ("AUTHORIZED", "PERSON REQUIRED"),
    };

    public string InfoPrefix = "Please ensure only ";
    public string InfoHighlight = "authorized personnel";
    public string InfoSuffix = " are in front of the screen.";
    public string InfoLine2 = "The screen will unlock automatically when your face is detected.";

    /// <summary>Small grey line under the info bar (e.g. the administrator key). Empty = none.</summary>
    public string Hint = "";

    /// <summary>Null = no bar. Negative = indeterminate (moving) bar.</summary>
    public double? Progress;
}

/// <summary>
/// Full-screen CIIS / Alpha Monitoring lock design. Scales to any monitor with no gaps: every area
/// is laid out as a fraction of the window's own width and height (design base 1672 × 941).
/// Static artwork is rendered once per size into a cached bitmap, so the ~15 fps camera preview
/// only repaints the camera, banner and clock.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CiisLockSurface : Control
{
    private const float BaseW = 1672f, BaseH = 941f;

    private static readonly Color Navy0 = Color.FromArgb(7, 24, 52);
    private static readonly Color Navy1 = Color.FromArgb(3, 12, 30);
    private static readonly Color Gold = Color.FromArgb(232, 186, 86);
    private static readonly Color GoldDark = Color.FromArgb(150, 108, 40);
    private static readonly Color Yellow = Color.FromArgb(255, 205, 40);
    private static readonly Color PanelLine = Color.FromArgb(70, 110, 170);
    private static readonly Color Green = Color.FromArgb(40, 200, 90);

    private static readonly Lazy<Image?> Logo = new(() => LoadArt("ciis_logo.png"));
    private static readonly Lazy<Image?> Building = new(() => LoadArt("customs_building.png"));
    private static readonly Lazy<Image?> Masjid = new(() => LoadArt("faisal_masjid.png"));

    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _anim = new() { Interval = 60 };
    private Bitmap? _static;
    private Size _staticSize;
    private string _staticKey = "";

    public CiisLockView View { get; } = new();

    public CiisLockSurface()
    {
        Dock = DockStyle.Fill;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Opaque, true);
        _clock.Tick += (_, _) => Invalidate(R(1380, 24, 270, 84));
        _clock.Start();
        // Moving (indeterminate) progress bar: repaint only the bar, only while it is shown.
        _anim.Tick += (_, _) => { if (View.Progress < 0) Invalidate(R(190, 890, 980, 16)); };
        _anim.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clock.Dispose();
            _anim.Dispose();
            _static?.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Repaint only the warning banner (pulse animation).</summary>
    public void InvalidateBanner() => Invalidate(R(0, 130, BaseW, 116));

    /// <summary>Repaint only the camera box (new preview frame).</summary>
    public void InvalidateCamera() => Invalidate(R(320, 262, 1032, 516));

    private static Image? LoadArt(string name)
    {
        try
        {
            using var s = typeof(CiisLockSurface).Assembly.GetManifestResourceStream("client.lock." + name);
            if (s is null) return null;
            using var tmp = Image.FromStream(s);
            return new Bitmap(tmp); // detach from the stream
        }
        catch
        {
            return null; // the lock must never fail because of artwork
        }
    }

    // ── Layout helpers: design coordinates → this window ──────────────────────────────────────
    private float Sx => Width / BaseW;
    private float Sy => Height / BaseH;
    private float Sf => Math.Min(Sx, Sy);
    private Rectangle R(float x, float y, float w, float h) =>
        Rectangle.FromLTRB((int)(x * Sx), (int)(y * Sy), (int)Math.Ceiling((x + w) * Sx), (int)Math.Ceiling((y + h) * Sy));
    private RectangleF RF(float x, float y, float w, float h) => new(x * Sx, y * Sy, w * Sx, h * Sy);
    /// <summary>Like RF but keeps the shape (circles stay round, the shield keeps its proportions).</summary>
    private RectangleF RS(float x, float y, float w, float h)
    {
        var cx = (x + w / 2) * Sx;
        var cy = (y + h / 2) * Sy;
        return new RectangleF(cx - w * Sf / 2, cy - h * Sf / 2, w * Sf, h * Sf);
    }

    private Font F(float size, Ty face) => CiisFonts.Create(face, Math.Max(6f, size * Sf));

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width < 50 || Height < 50) return;
        var g = e.Graphics;
        var key = string.Join("|", View.Status.Select(s => s.Line1 + s.Line2));
        if (_static is null || _staticSize != Size || _staticKey != key)
        {
            _static?.Dispose();
            _static = new Bitmap(Width, Height);
            _staticSize = Size;
            _staticKey = key;
            using var sg = Graphics.FromImage(_static);
            Quality(sg);
            PaintStatic(sg);
        }
        g.DrawImageUnscaled(_static, 0, 0);
        Quality(g);
        PaintClock(g);
        PaintBanner(g);
        PaintCenter(g);
        PaintInfo(g);
    }

    private static void Quality(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    // ── Static artwork ────────────────────────────────────────────────────────────────────────
    private void PaintStatic(Graphics g)
    {
        var all = new Rectangle(0, 0, Width, Height);
        using (var bg = new LinearGradientBrush(all, Navy0, Navy1, LinearGradientMode.Vertical))
            g.FillRectangle(bg, all);
        // Soft diagonal light streaks.
        using (var streak = new SolidBrush(Color.FromArgb(14, 120, 170, 255)))
        {
            foreach (var x0 in new[] { 0f, 120f, 1450f, 1560f })
            {
                var p = new[] { new PointF(x0 * Sx, 0), new PointF((x0 + 60) * Sx, 0), new PointF((x0 - 160) * Sx, Height), new PointF((x0 - 220) * Sx, Height) };
                g.FillPolygon(streak, p);
            }
        }

        // Header.
        using (var hdr = new LinearGradientBrush(R(0, 0, BaseW, 130), Color.FromArgb(8, 28, 60), Color.FromArgb(4, 16, 38), LinearGradientMode.Vertical))
            g.FillRectangle(hdr, R(0, 0, BaseW, 130));
        DrawImageFit(g, Logo.Value, RF(28, 10, 182, 110));
        using (var gp = new Pen(Gold, Math.Max(2f, 3 * Sf))) g.DrawLine(gp, 222 * Sx, 28 * Sy, 222 * Sx, 108 * Sy);
        float titleRight;
        using (var f = F(38, Ty.MontBold))
        {
            DrawText(g, "PAKISTAN CUSTOMS", f, Color.White, 248, 30);
            titleRight = 248 + TextWidth(g, "PAKISTAN CUSTOMS", f) / Sx;
        }
        using (var f = F(15, Ty.InterMedium))
        {
            var govRight = DrawSpaced(g, "GOVERNMENT OF PAKISTAN", f, Color.FromArgb(220, 228, 240), 251, 82, 4.6f);
            titleRight = Math.Max(titleRight, govRight);
        }

        // Slogan sits close to the title (small left gap), never into the CAU block.
        using (var f = F(19, Ty.SerifItalic))
        {
            const string slogan = "Secure Borders  Prosperous Pakistan";
            var w = TextWidth(g, slogan, f) / Sx;
            var x = Math.Min(titleRight + 34, 1066 - w);
            DrawText(g, slogan, f, Color.FromArgb(235, 238, 245), x, 46);
            DrawSwoosh(g, RF(x + w * 0.15f, 78, w * 0.7f, 16));
        }

        DrawEye(g, RS(1080, 44, 58, 40));
        using (var f = F(30, Ty.MontBold)) DrawText(g, "CAU", f, Color.White, 1148, 30);
        using (var f = F(12, Ty.InterMedium)) DrawText(g, "Powered by Alpha AI Monitoring", f, Color.FromArgb(205, 215, 232), 1150, 74);

        using (var path = Round(RF(1380, 24, 268, 84), 12 * Sf))
        using (var fill = new SolidBrush(Color.FromArgb(120, 5, 18, 42)))
        using (var pen = new Pen(Color.FromArgb(120, 150, 200), Math.Max(1f, 1.5f * Sf)))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        using (var red = new SolidBrush(Color.FromArgb(235, 30, 40))) g.FillEllipse(red, RS(1409, 41, 18, 18));
        using (var f = F(19, Ty.InterSemiBold)) DrawText(g, "LIVE SCREEN", f, Color.White, 1444, 37);
        DrawClockIcon(g, RS(1408, 73, 20, 20));

        // Left panel: Pakistan Customs building + CIIS.
        if (Building.Value is { } b)
        {
            var dst = RF(0, 262, 310, 378);
            var sc = Math.Max(dst.Width / b.Width, dst.Height / b.Height);
            var srcW = dst.Width / sc;
            var srcH = dst.Height / sc;
            g.DrawImage(b, dst, new RectangleF((b.Width - srcW) / 2, (b.Height - srcH) / 2, srcW, srcH), GraphicsUnit.Pixel);
        }
        using (var f = F(31, Ty.MontBold))
        {
            DrawCentered(g, "PAKISTAN", f, Color.White, RF(0, 624, 310, 38));
            DrawCentered(g, "CUSTOMS", f, Color.White, RF(0, 660, 310, 38));
        }
        using (var f = F(12.5f, Ty.InterSemiBold)) DrawCentered(g, "INTEGRITY  •  FACILITATION  •  SECURITY", f, Color.FromArgb(220, 228, 240), RF(0, 704, 310, 22));
        DrawSwoosh(g, RF(40, 732, 230, 14));

        // Right panel: shield with logo + status rows.
        var panel = RF(1370, 270, 286, 482);
        using (var path = Round(panel, 14 * Sf))
        using (var fill = new LinearGradientBrush(panel, Color.FromArgb(10, 32, 70), Color.FromArgb(5, 18, 44), LinearGradientMode.Vertical))
        using (var pen = new Pen(PanelLine, Math.Max(1f, 1.5f * Sf)))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        DrawShield(g, RS(1432, 292, 162, 196));
        using (var sep = new Pen(Color.FromArgb(60, 90, 140), Math.Max(1f, Sf)))
            g.DrawLine(sep, 1380 * Sx, 510 * Sy, 1646 * Sx, 510 * Sy);
        for (var i = 0; i < View.Status.Length && i < 3; i++)
        {
            var y = 523 + i * 80;
            DrawIconCircle(g, RS(1388, y, 60, 60), i);
            using var f = F(15, Ty.InterSemiBold);
            using (var dot = new SolidBrush(Green))
            {
                g.FillEllipse(dot, RS(1465, y + 15, 9, 9));
                g.FillEllipse(dot, RS(1465, y + 38, 9, 9));
            }
            DrawText(g, View.Status[i].Line1, f, Color.White, 1478, y + 9);
            DrawText(g, View.Status[i].Line2, f, Color.White, 1478, y + 32);
            if (i < 2)
                using (var sep = new Pen(Color.FromArgb(50, 80, 130), Math.Max(1f, Sf)))
                    g.DrawLine(sep, 1380 * Sx, (y + 72) * Sy, 1646 * Sx, (y + 72) * Sy);
        }

        // Gold sweep in the bottom-right corner.
        using (var sweep = new LinearGradientBrush(RF(1100, 760, 572, 181), Color.FromArgb(0, Gold), Gold, 20f))
        {
            var p = new[] { new PointF(1100 * Sx, 941 * Sy), new PointF(1672 * Sx, 770 * Sy), new PointF(1672 * Sx, 790 * Sy), new PointF(1220 * Sx, 941 * Sy) };
            g.FillPolygon(sweep, p);
        }
        // Bottom info bar.
        var bar = RF(32, 810, 1612, 98);
        using (var path = Round(bar, 14 * Sf))
        using (var fill = new SolidBrush(Color.FromArgb(150, 4, 16, 38)))
        using (var pen = new Pen(Color.FromArgb(110, 140, 190), Math.Max(1f, 1.5f * Sf)))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        using (var y = new SolidBrush(Yellow)) g.FillEllipse(y, RS(78, 834, 50, 50));
        using (var f = F(32, Ty.MontExtraBold)) DrawCentered(g, "i", f, Color.FromArgb(20, 24, 36), RS(78, 834, 50, 50));
        using (var gp = new Pen(Gold, Math.Max(2f, 2.5f * Sf)))
        {
            g.DrawLine(gp, 167 * Sx, 830 * Sy, 167 * Sx, 888 * Sy);
            g.DrawLine(gp, 1169 * Sx, 830 * Sy, 1169 * Sx, 888 * Sy);
        }
        DrawImageFit(g, Masjid.Value, RF(1190, 812, 451, 94));
    }

    // ── Dynamic parts ─────────────────────────────────────────────────────────────────────────
    private void PaintClock(Graphics g)
    {
        var now = DateTime.Now;
        using var f = F(15.5f, Ty.InterBold);
        DrawText(g, $"{now:MMM dd, yyyy}  |  {now:HH:mm:ss}", f, Color.White, 1444, 72);
    }

    private void PaintBanner(Graphics g)
    {
        var r = RF(0, 133, BaseW, 110);
        var t = Math.Clamp(View.Pulse, 0, 1);
        Color a, b;
        if (View.BannerWarning)
        {
            a = Mix(Color.FromArgb(110, 8, 16), Color.FromArgb(170, 20, 30), t);
            b = Mix(Color.FromArgb(175, 18, 28), Color.FromArgb(225, 36, 46), t);
        }
        else
        {
            a = Color.FromArgb(10, 44, 96);
            b = Color.FromArgb(22, 82, 160);
        }
        using (var br = new LinearGradientBrush(r, a, b, LinearGradientMode.Horizontal))
        {
            br.SetBlendTriangularShape(0.5f);
            g.FillRectangle(br, r);
        }
        var glow = View.BannerWarning ? Color.FromArgb(255, 120, 60) : Color.FromArgb(90, 170, 255);
        using (var edge = new Pen(glow, Math.Max(2f, 3 * Sf)))
        {
            g.DrawLine(edge, 0, r.Top, Width, r.Top);
            g.DrawLine(edge, 0, r.Bottom, Width, r.Bottom);
        }

        DrawWarningTriangle(g, RS(300, 150, 100, 82), View.BannerWarning);
        using (var div = new Pen(Color.FromArgb(220, 255, 255, 255), Math.Max(2f, 2.5f * Sf)))
            g.DrawLine(div, 462 * Sx, 156 * Sy, 462 * Sx, 222 * Sy);

        var title = (View.BannerTitle ?? "").Trim();
        var cut = title.LastIndexOf(' ');
        var first = cut > 0 ? title[..(cut + 1)] : "";
        var last = cut > 0 ? title[(cut + 1)..] : title;
        var area = RF(480, 146, 1150, 62);
        var size = 46f;
        Font tf;
        while (true)
        {
            tf = F(size, Ty.MontExtraBold);
            if (g.MeasureString(title, tf, PointF.Empty, StringFormat.GenericTypographic).Width <= area.Width || size <= 22) break;
            tf.Dispose();
            size -= 2;
        }
        using (tf)
        {
            var y = area.Top + (area.Height - tf.GetHeight(g)) / 2;
            var accent = View.BannerWarning ? Yellow : Color.FromArgb(120, 200, 255);
            // Measure once off-screen to centre, then draw.
            var full = g.MeasureString(title, tf, PointF.Empty, Typo).Width;
            var x = area.Left + Math.Max(0, (area.Width - full) / 2);
            DrawRuns(g, tf, x, y, (first, Color.White), (last, accent));
        }
        using (var df = F(17, Ty.InterRegular)) DrawCentered(g, View.BannerDetail ?? "", df, Color.FromArgb(245, 240, 240), RF(480, 204, 1150, 36));
    }

    private void PaintCenter(Graphics g)
    {
        var box = RF(325, 268, 1021, 504);
        using var path = Round(box, 8 * Sf);
        using (var fill = new SolidBrush(Color.FromArgb(4, 10, 22))) g.FillPath(fill, path);

        if (View.Camera is { } cam && cam.Width > 0 && cam.Height > 0)
        {
            var state = g.Save();
            g.SetClip(path);
            g.InterpolationMode = InterpolationMode.Bilinear; // ~15 fps: speed over quality
            // Cover the box (crop, no bars): the camera fills it edge to edge.
            var scale = Math.Max(box.Width / cam.Width, box.Height / cam.Height);
            var w = cam.Width * scale;
            var h = cam.Height * scale;
            g.DrawImage(cam, box.Left + (box.Width - w) / 2, box.Top + (box.Height - h) / 2, w, h);
            if (View.Reference is { } refImg)
            {
                var rr = RF(1196, 610, 140, 152);
                g.DrawImage(refImg, rr);
                using var rp = new Pen(Gold, Math.Max(1f, 2 * Sf));
                g.DrawRectangle(rp, rr.X, rr.Y, rr.Width, rr.Height);
                using var lf = F(12, Ty.InterMedium);
                DrawText(g, "Reference", lf, Color.White, 1200, 592);
            }
            g.Restore(state);
        }
        else
        {
            using (var glow = new SolidBrush(Color.FromArgb(30, 60, 110, 190))) g.FillPath(glow, path);
            var y = 380f;
            if (!string.IsNullOrWhiteSpace(View.CenterTitle))
            {
                using var f = F(34, Ty.InterSemiBold);
                DrawCentered(g, View.CenterTitle, f, Color.White, RF(365, y - 60, 941, 60));
            }
            if (!string.IsNullOrWhiteSpace(View.CenterBody))
            {
                using var f = F(20, Ty.InterRegular);
                DrawCentered(g, View.CenterBody, f, Color.FromArgb(220, 228, 240), RF(385, y + 6, 901, 120), wrap: true);
            }
            if (!string.IsNullOrWhiteSpace(View.CenterAccent))
            {
                using var f = F(26, Ty.InterSemiBold);
                DrawCentered(g, View.CenterAccent, f, Yellow, RF(365, y + 136, 941, 46));
            }
            if (!string.IsNullOrWhiteSpace(View.CenterFooter))
            {
                using var f = F(20, Ty.InterBold);
                DrawCentered(g, View.CenterFooter, f, Color.White, RF(365, y + 192, 941, 40));
            }
        }

        using (var pen = new Pen(Color.FromArgb(200, 215, 235), Math.Max(2f, 3 * Sf))) g.DrawPath(pen, path);

        // Camera label (top-left) and badge (top-right).
        using (var lf = F(17, Ty.InterMedium))
        {
            var lw = g.MeasureString(View.CameraLabel, lf).Width / Sx + 62;
            var lr = RF(333, 277, lw, 40);
            using (var lp = Round(lr, 6 * Sf))
            using (var lb = new SolidBrush(Color.FromArgb(225, 8, 22, 46)))
                g.FillPath(lb, lp);
            DrawCameraIcon(g, RS(345, 287, 30, 20));
            DrawText(g, View.CameraLabel, lf, Color.White, 390, 285);
        }
        if (!string.IsNullOrWhiteSpace(View.CameraBadge))
        {
            using var bf = F(16, Ty.InterMedium);
            var bw = Math.Min(560, g.MeasureString(View.CameraBadge, bf).Width / Sx + 54);
            var br = RF(1338 - bw, 277, bw, 40);
            using (var bp = Round(br, 6 * Sf))
            using (var bb = new SolidBrush(View.CameraBadgeRed ? Color.FromArgb(215, 20, 30) : Color.FromArgb(22, 92, 180)))
                g.FillPath(bb, bp);
            using (var w = new SolidBrush(Color.White)) g.FillEllipse(w, RS(1338 - bw + 16, 290, 14, 14));
            DrawText(g, View.CameraBadge, bf, Color.White, 1338 - bw + 38, 286);
        }
    }

    private void PaintInfo(Graphics g)
    {
        using var f1 = F(23, Ty.InterSemiBold);
        DrawRuns(g, f1, 200f * Sx, 832f * Sy,
            (View.InfoPrefix ?? "", Color.White), (View.InfoHighlight ?? "", Yellow), (View.InfoSuffix ?? "", Color.White));
        // Second line shrinks to fit (long messages such as the Face Gate's Shift countdown).
        var line2 = View.InfoLine2 ?? "";
        var line2Box = RF(200, 864, 955, 30);
        var size2 = 20f;
        var f2 = F(size2, Ty.InterRegular);
        while (size2 > 12 && TextWidth(g, line2, f2) > line2Box.Width)
        {
            f2.Dispose();
            size2 -= 1;
            f2 = F(size2, Ty.InterRegular);
        }
        using (f2)
        using (var b = new SolidBrush(Color.FromArgb(225, 232, 242)))
        using (var sf = new StringFormat(StringFormat.GenericTypographic) { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            g.DrawString(line2, f2, b, line2Box, sf);
        if (!string.IsNullOrWhiteSpace(View.Hint))
            using (var hf = F(12, Ty.InterRegular))
                DrawText(g, View.Hint, hf, Color.FromArgb(130, 150, 180), 40, 916);

        // Company branding, centred under the info bar.
        using (var bf = F(12.5f, Ty.InterRegular))
        using (var bb = F(12.5f, Ty.InterSemiBold))
        {
            const string pre = "Developed by ";
            const string name = "Clickmasters";
            var w = TextWidth(g, pre, bf) + TextWidth(g, name, bb);
            var bx = (Width - w) / 2;
            var by = 916 * Sy;
            using var grey = new SolidBrush(Color.FromArgb(150, 170, 200));
            using var gold = new SolidBrush(Gold);
            DrawRun(g, pre, bf, grey, bx, by);
            DrawRun(g, name, bb, gold, bx + TextWidth(g, pre, bf), by);
        }

        if (View.Progress is { } p)
        {
            var track = RF(200, 896, 950, 6);
            using (var tb = new SolidBrush(Color.FromArgb(60, 255, 255, 255))) g.FillRectangle(tb, track);
            float start, len;
            if (p < 0)
            {
                var t = (float)(Environment.TickCount64 % 1600 / 1600.0);
                len = track.Width * 0.25f;
                start = track.Left + (track.Width + len) * t - len;
            }
            else
            {
                start = track.Left;
                len = track.Width * (float)Math.Clamp(p, 0, 1);
            }
            var s = Math.Max(track.Left, start);
            var e = Math.Min(track.Right, start + len);
            if (e > s)
                using (var gb = new SolidBrush(Gold)) g.FillRectangle(gb, s, track.Top, e - s, track.Height);
        }
    }

    // ── Drawing helpers ───────────────────────────────────────────────────────────────────────
    /// <summary>GenericTypographic, but trailing spaces count (so "PERSON " + "DETECTED" keeps its gap).</summary>
    private static readonly StringFormat Typo = new(StringFormat.GenericTypographic)
    {
        FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap,
    };

    /// <summary>Width of <paramref name="text"/>; leading / trailing spaces are counted explicitly.</summary>
    private static float TextWidth(Graphics g, string text, Font f)
    {
        var core = text.Trim();
        var spaces = text.Length - core.Length;
        var space = g.MeasureString("a a", f, PointF.Empty, Typo).Width - g.MeasureString("aa", f, PointF.Empty, Typo).Width;
        var w = core.Length == 0 ? 0 : g.MeasureString(core, f, PointF.Empty, Typo).Width;
        return w + spaces * space;
    }

    /// <summary>
    /// Draws coloured runs of ONE line in one font. Each run's x comes from measuring the whole line
    /// (MeasureCharacterRanges), so the spaces between runs are exactly the font's own spacing.
    /// Returns the line width.
    /// </summary>
    private static float DrawRuns(Graphics g, Font f, float x, float y, params (string Text, Color Color)[] runs)
    {
        var full = string.Concat(runs.Select(r => r.Text));
        if (full.Length == 0) return 0;
        using var sf = new StringFormat(Typo);
        var ranges = new List<CharacterRange>();
        var pos = 0;
        foreach (var r in runs)
        {
            var lead = r.Text.Length - r.Text.TrimStart().Length;
            var core = r.Text.Trim().Length;
            if (core > 0) ranges.Add(new CharacterRange(pos + lead, core));
            pos += r.Text.Length;
        }
        sf.SetMeasurableCharacterRanges(ranges.Take(32).ToArray());
        var layout = new RectangleF(x, y, 100_000, f.GetHeight(g) * 2);
        var regions = g.MeasureCharacterRanges(full, f, layout, sf);
        var bounds = regions.Select(r => r.GetBounds(g)).ToArray();
        // The whole line is drawn once per colour, clipped to that run's words (cut half-way between
        // runs), so every gap is the font's own spacing from a single layout.
        var colored = runs.Where(r => r.Text.Trim().Length > 0).ToArray();
        var right = x;
        for (var i = 0; i < colored.Length && i < bounds.Length; i++)
        {
            var left = i == 0 ? x - 1000 : (bounds[i - 1].Right + bounds[i].Left) / 2;
            var rightCut = i == bounds.Length - 1 ? bounds[i].Right + 1000 : (bounds[i].Right + bounds[i + 1].Left) / 2;
            var state = g.Save();
            g.SetClip(new RectangleF(left, y - layout.Height, rightCut - left, layout.Height * 3), CombineMode.Intersect);
            using var b = new SolidBrush(colored[i].Color);
            g.DrawString(full, f, b, x, y, Typo);
            g.Restore(state);
            right = Math.Max(right, bounds[i].Right);
        }
        foreach (var reg in regions) reg.Dispose();
        return right - x;
    }

    /// <summary>Draws a text run whose leading spaces push it right (GDI+ drops them).</summary>
    private static void DrawRun(Graphics g, string text, Font f, Brush b, float x, float y)
    {
        var lead = text.Length - text.TrimStart().Length;
        if (lead > 0) x += TextWidth(g, new string(' ', lead), f);
        g.DrawString(text.Trim(), f, b, x, y, Typo);
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    private void DrawText(Graphics g, string text, Font f, Color c, float x, float y)
    {
        using var b = new SolidBrush(c);
        g.DrawString(text, f, b, x * Sx, y * Sy, StringFormat.GenericTypographic);
    }

    private static void DrawCentered(Graphics g, string text, Font f, Color c, RectangleF r, bool wrap = false)
    {
        using var b = new SolidBrush(c);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisWord,
            FormatFlags = wrap ? 0 : StringFormatFlags.NoWrap,
        };
        g.DrawString(text, f, b, r, sf);
    }

    /// <summary>Letter-spaced text; returns its right edge in design units.</summary>
    private float DrawSpaced(Graphics g, string text, Font f, Color c, float x, float y, float spacing)
    {
        using var b = new SolidBrush(c);
        var px = x * Sx;
        foreach (var ch in text)
        {
            var s = ch.ToString();
            g.DrawString(s, f, b, px, y * Sy, StringFormat.GenericTypographic);
            px += g.MeasureString(s == " " ? "n" : s, f, PointF.Empty, StringFormat.GenericTypographic).Width + spacing * Sf;
        }
        return px / Sx;
    }

    private static void DrawImageFit(Graphics g, Image? img, RectangleF box)
    {
        if (img is null) return;
        var scale = Math.Min(box.Width / img.Width, box.Height / img.Height);
        var w = img.Width * scale;
        var h = img.Height * scale;
        g.DrawImage(img, box.Left + (box.Width - w) / 2, box.Top + (box.Height - h) / 2, w, h);
    }

    private static GraphicsPath Round(RectangleF r, float radius)
    {
        var d = Math.Max(1f, radius * 2);
        var p = new GraphicsPath();
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    private void DrawSwoosh(Graphics g, RectangleF r)
    {
        using var p = new GraphicsPath();
        p.AddBezier(r.Left, r.Bottom, r.Left + r.Width * 0.3f, r.Top, r.Left + r.Width * 0.7f, r.Top, r.Right, r.Top + r.Height * 0.2f);
        p.AddBezier(r.Right, r.Top + r.Height * 0.2f, r.Left + r.Width * 0.7f, r.Top + r.Height * 0.55f, r.Left + r.Width * 0.3f, r.Top + r.Height * 0.55f, r.Left, r.Bottom);
        using var b = new LinearGradientBrush(r, Color.FromArgb(0, Gold), Gold, LinearGradientMode.Horizontal);
        g.FillPath(b, p);
    }

    private void DrawEye(Graphics g, RectangleF r)
    {
        using var pen = new Pen(Color.White, Math.Max(2f, 4 * Sf));
        using var p = new GraphicsPath();
        p.AddBezier(r.Left, r.Top + r.Height / 2, r.Left + r.Width * 0.3f, r.Top - r.Height * 0.15f, r.Right - r.Width * 0.3f, r.Top - r.Height * 0.15f, r.Right, r.Top + r.Height / 2);
        p.AddBezier(r.Right, r.Top + r.Height / 2, r.Right - r.Width * 0.3f, r.Bottom + r.Height * 0.15f, r.Left + r.Width * 0.3f, r.Bottom + r.Height * 0.15f, r.Left, r.Top + r.Height / 2);
        g.DrawPath(pen, p);
        var c = r.Height * 0.62f;
        g.DrawEllipse(pen, r.Left + (r.Width - c) / 2, r.Top + (r.Height - c) / 2, c, c);
        using var w = new SolidBrush(Color.White);
        var d = r.Height * 0.3f;
        g.FillEllipse(w, r.Left + (r.Width - d) / 2, r.Top + (r.Height - d) / 2, d, d);
    }

    private void DrawClockIcon(Graphics g, RectangleF r)
    {
        using var pen = new Pen(Color.White, Math.Max(1.5f, 2 * Sf));
        g.DrawEllipse(pen, r);
        var cx = r.Left + r.Width / 2;
        var cy = r.Top + r.Height / 2;
        g.DrawLine(pen, cx, cy, cx, r.Top + r.Height * 0.22f);
        g.DrawLine(pen, cx, cy, r.Left + r.Width * 0.75f, cy);
    }

    private void DrawCameraIcon(Graphics g, RectangleF r)
    {
        using var w = new SolidBrush(Color.White);
        using (var body = Round(new RectangleF(r.Left, r.Top, r.Width * 0.7f, r.Height), 3 * Sf)) g.FillPath(w, body);
        g.FillPolygon(w, new[]
        {
            new PointF(r.Left + r.Width * 0.72f, r.Top + r.Height * 0.5f),
            new PointF(r.Right, r.Top + r.Height * 0.1f),
            new PointF(r.Right, r.Bottom - r.Height * 0.1f),
        });
        using var dark = new SolidBrush(Color.FromArgb(8, 22, 46));
        var d = r.Height * 0.5f;
        g.FillEllipse(dark, r.Left + r.Width * 0.35f - d / 2, r.Top + (r.Height - d) / 2, d, d);
    }

    private void DrawWarningTriangle(Graphics g, RectangleF r, bool warning)
    {
        var pts = new[] { new PointF(r.Left + r.Width / 2, r.Top), new PointF(r.Right, r.Bottom), new PointF(r.Left, r.Bottom) };
        using (var glow = new Pen(Color.FromArgb(110, 255, 80, 60), Math.Max(4f, 12 * Sf)) { LineJoin = LineJoin.Round })
            if (warning) g.DrawPolygon(glow, pts);
        using (var pen = new Pen(Color.White, Math.Max(3f, 7 * Sf)) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, pts);
        using var w = new SolidBrush(Color.White);
        var cx = r.Left + r.Width / 2;
        var bw = r.Width * 0.09f;
        g.FillRectangle(w, cx - bw / 2, r.Top + r.Height * 0.33f, bw, r.Height * 0.34f);
        g.FillEllipse(w, cx - bw * 0.65f, r.Top + r.Height * 0.74f, bw * 1.3f, bw * 1.3f);
    }

    private void DrawShield(Graphics g, RectangleF r)
    {
        using var p = new GraphicsPath();
        p.AddLine(r.Left + r.Width / 2, r.Top, r.Right, r.Top + r.Height * 0.12f);
        p.AddBezier(r.Right, r.Top + r.Height * 0.12f, r.Right, r.Top + r.Height * 0.62f, r.Left + r.Width * 0.75f, r.Top + r.Height * 0.85f, r.Left + r.Width / 2, r.Bottom);
        p.AddBezier(r.Left + r.Width / 2, r.Bottom, r.Left + r.Width * 0.25f, r.Top + r.Height * 0.85f, r.Left, r.Top + r.Height * 0.62f, r.Left, r.Top + r.Height * 0.12f);
        p.CloseFigure();
        using (var fill = new LinearGradientBrush(r, Color.FromArgb(18, 44, 92), Color.FromArgb(6, 18, 42), LinearGradientMode.Vertical))
            g.FillPath(fill, p);
        using (var gold = new LinearGradientBrush(r, Gold, GoldDark, LinearGradientMode.Vertical))
        using (var pen = new Pen(gold, Math.Max(3f, 7 * Sf)) { LineJoin = LineJoin.Round })
            g.DrawPath(pen, p);
        DrawImageFit(g, Logo.Value, new RectangleF(r.Left + r.Width * 0.04f, r.Top + r.Height * 0.16f, r.Width * 0.92f, r.Height * 0.6f));
    }

    private void DrawIconCircle(Graphics g, RectangleF r, int kind)
    {
        using (var pen = new Pen(Gold, Math.Max(1.5f, 2 * Sf))) g.DrawEllipse(pen, r);
        var inner = new RectangleF(r.Left + r.Width * 0.24f, r.Top + r.Height * 0.24f, r.Width * 0.52f, r.Height * 0.52f);
        using var gold = new SolidBrush(Gold);
        switch (kind)
        {
            case 0: // CCTV camera
                g.FillPolygon(gold, new[]
                {
                    new PointF(inner.Left, inner.Top + inner.Height * 0.15f),
                    new PointF(inner.Right, inner.Top + inner.Height * 0.35f),
                    new PointF(inner.Right - inner.Width * 0.1f, inner.Top + inner.Height * 0.62f),
                    new PointF(inner.Left - inner.Width * 0.05f, inner.Top + inner.Height * 0.42f),
                });
                g.FillRectangle(gold, inner.Left + inner.Width * 0.1f, inner.Top + inner.Height * 0.55f, inner.Width * 0.1f, inner.Height * 0.35f);
                g.FillRectangle(gold, inner.Left - inner.Width * 0.05f, inner.Bottom - inner.Height * 0.12f, inner.Width * 0.35f, inner.Height * 0.12f);
                break;
            case 1: // padlock
                using (var pen = new Pen(Gold, Math.Max(2f, 3.5f * Sf)))
                    g.DrawArc(pen, inner.Left + inner.Width * 0.22f, inner.Top, inner.Width * 0.56f, inner.Height * 0.7f, 180, 180);
                using (var body = Round(new RectangleF(inner.Left + inner.Width * 0.08f, inner.Top + inner.Height * 0.38f, inner.Width * 0.84f, inner.Height * 0.62f), 3 * Sf))
                    g.FillPath(gold, body);
                using (var dark = new SolidBrush(Color.FromArgb(8, 22, 46)))
                    g.FillEllipse(dark, inner.Left + inner.Width * 0.42f, inner.Top + inner.Height * 0.56f, inner.Width * 0.16f, inner.Height * 0.16f);
                break;
            default: // two people
                g.FillEllipse(gold, inner.Left + inner.Width * 0.08f, inner.Top + inner.Height * 0.05f, inner.Width * 0.36f, inner.Height * 0.36f);
                g.FillPie(gold, inner.Left - inner.Width * 0.05f, inner.Top + inner.Height * 0.45f, inner.Width * 0.62f, inner.Height * 0.9f, 180, 180);
                g.FillEllipse(gold, inner.Left + inner.Width * 0.55f, inner.Top + inner.Height * 0.12f, inner.Width * 0.3f, inner.Height * 0.3f);
                g.FillPie(gold, inner.Left + inner.Width * 0.45f, inner.Top + inner.Height * 0.48f, inner.Width * 0.55f, inner.Height * 0.8f, 180, 180);
                break;
        }
    }
}
#endif
