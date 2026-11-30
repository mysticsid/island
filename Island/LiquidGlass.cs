using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Island;

/// <summary>
/// Apple-style liquid / frosted glass for the island.
///
/// Windows can't hand a window the pixels behind it, so the island hides itself from screen capture
/// (SetWindowDisplayAffinity WDA_EXCLUDEFROMCAPTURE) and copies the small screen area under it a few
/// times a second. A GPU pixel shader then bends that copy at the rim like thick glass (refraction),
/// splits colours slightly at the edge (dispersion), frosts it (blur), dims it adaptively so white text
/// stays readable, and lights the rim (specular highlights). The copy never leaves memory.
///
/// Side effect, by design of Windows: while a glass style is on, the island doesn't appear in
/// screenshots, recordings or screen sharing.
/// </summary>
public sealed class LiquidGlassLayer : IDisposable
{
    public enum Look { Liquid, Frost }

    readonly Window _window;
    readonly FrameworkElement _root;   // the island's inner area (clipped to its rounded shape)
    readonly Image _image;             // shows the captured backdrop, with the glass shader on it
    readonly LiquidGlassEffect _fx = new();
    readonly Backdrop _backdrop = new();
    readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    IntPtr _hwnd;
    bool _on, _frozen, _forScreenshot;
    ScreenshotKeys? _keys;
    // Windows applies "hide from capture" a frame or two late; capturing sooner would photograph the island itself.
    DateTime _captureAfter;
    int _debugTicks;
    readonly bool _debug = Environment.GetEnvironmentVariable("ISLAND_GLASS_DEBUG") == "1";

    /// <summary>Corner radius (DIP) and notch flag, set by the island as it morphs.</summary>
    public double Radius { get; set; }
    public bool Notch { get; set; }
    /// <summary>Faster refresh while the island is open or changing shape.</summary>
    public Func<bool> Busy { get; set; } = () => false;
    /// <summary>The island's overall scale (Small/Medium/Large), applied on top of Windows' DPI.</summary>
    public double Scale { get; set; } = 1;

    public LiquidGlassLayer(Window window, FrameworkElement root, Image image)
    {
        _window = window;
        _root = root;
        _image = image;
        _image.Effect = _fx;
        _image.Stretch = Stretch.Fill;
        _image.IsHitTestVisible = false;
        _image.Visibility = Visibility.Collapsed;
        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.NearestNeighbor);
        _timer.Tick += (_, _) => Refresh();
    }

    // Small pill vs open panel: like Apple, the big panel gets more frost and body so its text stays easy to read.
    double _frostSmall, _frostBig, _tintSmall, _tintBig;

    public void SetLook(Look look)
    {
        if (look == Look.Liquid)
        {
            // Clear glass: the world stays visible through the pill, softened on the panel.
            (_frostSmall, _frostBig, _tintSmall, _tintBig) = (0.35, 0.94, 0.18, 0.28);
            _fx.Adapt = 0.42; _fx.Lift = 0.09; _fx.Refraction = 14; _fx.Bezel = 16; _fx.Dispersion = 0.06; _fx.Rim = 1.0;
        }
        else
        {
            // Frosted glass: strong blur everywhere, a little more body.
            (_frostSmall, _frostBig, _tintSmall, _tintBig) = (1.0, 1.0, 0.26, 0.32);
            _fx.Adapt = 0.38; _fx.Lift = 0.13; _fx.Refraction = 9; _fx.Bezel = 14; _fx.Dispersion = 0.03; _fx.Rim = 0.85;
        }
    }
    public void Enable(bool on)
    {
        if (on == _on) return;
        _on = on;
        if (_hwnd == IntPtr.Zero) _hwnd = new System.Windows.Interop.WindowInteropHelper(_window).Handle;
        SetWindowDisplayAffinity(_hwnd, on ? WDA_EXCLUDEFROMCAPTURE : 0u);
        _captureAfter = DateTime.Now.AddMilliseconds(250);
        _image.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) { Refresh(); _timer.Start(); _keys ??= new ScreenshotKeys(ShowForScreenshot); }
        else { _timer.Stop(); _image.Source = null; _fx.Blurred = null; _backdrop.Release(); _keys?.Dispose(); _keys = null; _forScreenshot = false; }
    }

    /// <summary>Largest the island ever gets (DIP): the open panel. The backdrop is always captured at this size.</summary>
    public Size MaxSize { get; set; } = new(602, 224);

    /// <summary>The shape or position changed: move the glass to match (re-captures only if the island left the captured area).</summary>
    public void Invalidate()
    {
        if (_on) Refresh(capture: false);
    }

    int _cx, _cy, _cw, _ch; // the area last captured (physical px)

    void Refresh(bool capture = true)
    {
        // 30 fps while open or animating, 10 fps when closed; nothing while hidden.
        var interval = TimeSpan.FromMilliseconds(Busy() ? 33 : 100);
        if (_timer.Interval != interval) _timer.Interval = interval;
        if (!_on || !_window.IsVisible || _root.ActualWidth < 4 || _root.ActualHeight < 4) return;
        if (_debug && ++_debugTicks % 5 == 0) CheckDebugFreeze();
        if (_frozen || _forScreenshot || DateTime.Now < _captureAfter) return;

        try
        {
            var dpi = VisualTreeHelper.GetDpi(_window);
            double k = dpi.DpiScaleX * Scale;
            // The inner area on screen, in physical pixels (PointToScreen includes DPI and the scale transform).
            Point a = _root.PointToScreen(new Point(0, 0)), b = _root.PointToScreen(new Point(_root.ActualWidth, _root.ActualHeight));
            int ix = (int)Math.Round(a.X), iy = (int)Math.Round(a.Y), iw = (int)Math.Round(b.X - a.X), ih = (int)Math.Round(b.Y - a.Y);
            // Grab a margin around it: the rim bends in what's just outside the glass.
            int m = (int)Math.Ceiling(_fx.Refraction * 1.6 + 4);
            // One fixed area, big enough for the open island, centred under it and starting at its top. While the island
            // grows or shrinks it stays the same, so nothing is re-allocated or swapped mid-animation (that flickered):
            // each frame only moves the glass shape over the same picture.
            int fw = (int)Math.Ceiling(Math.Max(MaxSize.Width * k, iw)) + 2 * m;
            int fh = (int)Math.Ceiling(Math.Max(MaxSize.Height * k, ih)) + 2 * m;
            var screen = System.Windows.Forms.SystemInformation.VirtualScreen;
            int cx = Math.Max(screen.Left, ix + iw / 2 - fw / 2), cy = Math.Max(screen.Top, iy - m);
            int cr = Math.Min(screen.Right, cx + fw), cb = Math.Min(screen.Bottom, cy + fh);
            int cw = cr - cx, ch = cb - cy;
            if (cw < 8 || ch < 8) return;

            // Rounding wobbles the centre by a pixel while the width animates; only a real move counts.
            bool moved = Math.Abs(cx - _cx) > 2 || Math.Abs(cy - _cy) > 2 || cw != _cw || ch != _ch;
            if (!moved) { cx = _cx; cy = _cy; cr = cx + cw; cb = cy + ch; }
            if (capture || moved || _backdrop.Sharp == null)
            {
                _backdrop.Grab(cx, cy, cw, ch);
                (_cx, _cy, _cw, _ch) = (cx, cy, cw, ch);
            }
            if (_image.Source != _backdrop.Sharp) _image.Source = _backdrop.Sharp;
            if (_fx.Blurred is not ImageBrush ib || ib.ImageSource != _backdrop.Blur)
                _fx.Blurred = new ImageBrush(_backdrop.Blur);

            // Place the image so its pixels line up 1:1 with the screen behind.
            var margin = new Thickness(-(ix - cx) / k, -(iy - cy) / k, -(cr - (ix + iw)) / k, -(cb - (iy + ih)) / k);
            if (!Near(_image.Margin, margin)) _image.Margin = margin;

            _fx.TexW = cw; _fx.TexH = ch;
            _fx.OffX = ix - cx; _fx.OffY = iy - cy;
            _fx.InnerW = iw; _fx.InnerH = ih;
            _fx.CornerRadius = Math.Min(Radius * k, Math.Min(iw, ih) / 2.0);
            _fx.SquareTop = Notch ? 1 : 0;
            // Blend from pill to panel by height, so the frost eases in as the island opens.
            double big = Math.Clamp((ih / k - 60) / 120, 0, 1);
            _fx.Frost = Math.Round(_frostSmall + (_frostBig - _frostSmall) * big, 3);
            _fx.Tint = Math.Round(_tintSmall + (_tintBig - _tintSmall) * big, 3);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>
    /// A screenshot is being taken: freeze the glass as it is and let the island be captured; then hide it again.
    /// </summary>
    void ShowForScreenshot(bool show)
    {
        if (!_on) return;
        _forScreenshot = show;
        SetWindowDisplayAffinity(_hwnd, show || _frozen ? 0u : WDA_EXCLUDEFROMCAPTURE);
        if (!show) _captureAfter = DateTime.Now.AddMilliseconds(250);
    }

    static bool Near(Thickness x, Thickness y) =>
        Math.Abs(x.Left - y.Left) < 0.01 && Math.Abs(x.Top - y.Top) < 0.01 && Math.Abs(x.Right - y.Right) < 0.01 && Math.Abs(x.Bottom - y.Bottom) < 0.01;

    /// <summary>
    /// Test hook (ISLAND_GLASS_DEBUG=1 only): while glass-freeze.flag exists next to the exe, capture stops and the island
    /// becomes visible to screenshots, so the glass can be checked in a screenshot without it capturing itself.
    /// </summary>
    void CheckDebugFreeze()
    {
        bool want = File.Exists(Path.Combine(AppContext.BaseDirectory, "glass-freeze.flag"));
        if (want == _frozen) return;
        _frozen = want;
        SetWindowDisplayAffinity(_hwnd, want ? 0u : WDA_EXCLUDEFROMCAPTURE);
        _captureAfter = DateTime.Now.AddMilliseconds(250);
    }

    public void Dispose()
    {
        _timer.Stop();
        _keys?.Dispose();
        _backdrop.Release();
    }

    const uint WDA_EXCLUDEFROMCAPTURE = 0x11;
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);
}

/// <summary>
/// Copies a screen rectangle (GDI BitBlt) into a sharp bitmap, plus a small blurred copy for the frost.
/// GDI does the downscale (HALFTONE averages pixels), so the blur itself only runs on a tiny image.
/// </summary>
sealed class Backdrop
{
    const int Down = 6; // frost texture is 1/6 size
    IntPtr _screenDC, _memDC, _dib, _bits, _smallDC, _smallDib, _smallBits;
    int _w, _h, _sw, _sh;
    int[] _blurA = Array.Empty<int>(), _blurB = Array.Empty<int>();
    long _lastHash;
    public WriteableBitmap? Sharp { get; private set; }
    public WriteableBitmap? Blur { get; private set; }

    /// <summary>Returns true if the picture changed.</summary>
    public bool Grab(int x, int y, int w, int h)
    {
        if (_screenDC == IntPtr.Zero) _screenDC = GetDC(IntPtr.Zero);
        if (w != _w || h != _h) Resize(w, h);

        // No CAPTUREBLT: it makes Windows hide and re-show the mouse cursor on every grab, so the pointer flickered
        // while hovering the island. With desktop composition the plain copy already includes see-through windows.
        BitBlt(_memDC, 0, 0, w, h, _screenDC, x, y, SRCCOPY);

        // Cheap change check on a sparse grid: a still desktop costs only the BitBlt.
        long hash = 17;
        int n = w * h;
        for (int i = 0; i < n; i += 61) hash = hash * 31 + Marshal.ReadInt32(_bits, i * 4);
        if (hash == _lastHash && Sharp != null) return false;
        _lastHash = hash;

        Sharp!.WritePixels(new Int32Rect(0, 0, w, h), _bits, w * h * 4, w * 4);

        SetStretchBltMode(_smallDC, 4 /* HALFTONE */);
        SetBrushOrgEx(_smallDC, 0, 0, IntPtr.Zero);
        StretchBlt(_smallDC, 0, 0, _sw, _sh, _memDC, 0, 0, w, h, SRCCOPY);
        Marshal.Copy(_smallBits, _blurA, 0, _sw * _sh);
        // Three box passes each way ≈ a smooth Gaussian (no blocky grid when scaled back up).
        for (int pass = 0; pass < 3; pass++)
        {
            BoxH(_blurA, _blurB, _sw, _sh, 3);
            BoxV(_blurB, _blurA, _sw, _sh, 3);
        }
        Blur!.WritePixels(new Int32Rect(0, 0, _sw, _sh), _blurA, _sw * 4, 0);
        return true;
    }

    void Resize(int w, int h)
    {
        FreeDibs();
        _w = w; _h = h;
        _sw = Math.Max(2, (w + Down - 1) / Down); _sh = Math.Max(2, (h + Down - 1) / Down);
        _memDC = CreateCompatibleDC(_screenDC);
        _dib = MakeDib(_memDC, w, h, out _bits);
        _smallDC = CreateCompatibleDC(_screenDC);
        _smallDib = MakeDib(_smallDC, _sw, _sh, out _smallBits);
        _blurA = new int[_sw * _sh]; _blurB = new int[_sw * _sh];
        Sharp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        Blur = new WriteableBitmap(_sw, _sh, 96, 96, PixelFormats.Bgr32, null);
        _lastHash = 0;
    }

    static IntPtr MakeDib(IntPtr dc, int w, int h, out IntPtr bits)
    {
        var bi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var dib = CreateDIBSection(dc, ref bi, 0, out bits, IntPtr.Zero, 0);
        SelectObject(dc, dib);
        return dib;
    }

    static void BoxH(int[] src, int[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            int sr = 0, sg = 0, sb = 0;
            for (int i = -r; i <= r; i++) { int c = src[row + Math.Clamp(i, 0, w - 1)]; sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255; }
            for (int x = 0; x < w; x++)
            {
                dst[row + x] = ((int)(sr * inv) << 16) | ((int)(sg * inv) << 8) | (int)(sb * inv);
                int cOut = src[row + Math.Max(x - r, 0)], cIn = src[row + Math.Min(x + r + 1, w - 1)];
                sr += ((cIn >> 16) & 255) - ((cOut >> 16) & 255);
                sg += ((cIn >> 8) & 255) - ((cOut >> 8) & 255);
                sb += (cIn & 255) - (cOut & 255);
            }
        }
    }

    static void BoxV(int[] src, int[] dst, int w, int h, int r)
    {
        float inv = 1f / (2 * r + 1);
        for (int x = 0; x < w; x++)
        {
            int sr = 0, sg = 0, sb = 0;
            for (int i = -r; i <= r; i++) { int c = src[Math.Clamp(i, 0, h - 1) * w + x]; sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255; }
            for (int y = 0; y < h; y++)
            {
                dst[y * w + x] = ((int)(sr * inv) << 16) | ((int)(sg * inv) << 8) | (int)(sb * inv);
                int cOut = src[Math.Max(y - r, 0) * w + x], cIn = src[Math.Min(y + r + 1, h - 1) * w + x];
                sr += ((cIn >> 16) & 255) - ((cOut >> 16) & 255);
                sg += ((cIn >> 8) & 255) - ((cOut >> 8) & 255);
                sb += (cIn & 255) - (cOut & 255);
            }
        }
    }

    void FreeDibs()
    {
        if (_memDC != IntPtr.Zero) DeleteDC(_memDC);
        if (_dib != IntPtr.Zero) DeleteObject(_dib);
        if (_smallDC != IntPtr.Zero) DeleteDC(_smallDC);
        if (_smallDib != IntPtr.Zero) DeleteObject(_smallDib);
        _memDC = _dib = _smallDC = _smallDib = _bits = _smallBits = IntPtr.Zero;
        _w = _h = 0;
    }

    public void Release()
    {
        FreeDibs();
        if (_screenDC != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, _screenDC); _screenDC = IntPtr.Zero; }
        Sharp = Blur = null;
    }

    const int SRCCOPY = 0x00CC0020;
    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER { public int biSize, biWidth, biHeight; public short biPlanes, biBitCount; public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant; }
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(IntPtr dc, int x, int y, IntPtr old);
}

/// <summary>The glass pixel shader (HLSL, compiled once at startup with Windows' own d3dcompiler_47.dll).</summary>
public sealed class LiquidGlassEffect : ShaderEffect
{
    const string Hlsl = @"
sampler2D sharp   : register(s0);
sampler2D blurred : register(s1);
float texW : register(c0);  float texH : register(c1);
float offX : register(c2);  float offY : register(c3);
float innerW : register(c4); float innerH : register(c5);
float radius : register(c6); float squareTop : register(c7);
float bezel : register(c8);  float refraction : register(c9);
float dispersion : register(c10); float frost : register(c11);
float tintAmt : register(c12); float rim : register(c13); float adapt : register(c14);
float lift : register(c15);

float sdBox(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return length(max(q, 0)) + min(max(q.x, q.y), 0) - r;
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 tex = float2(texW, texH);
    float2 px = uv * tex;
    float2 hs = float2(innerW, innerH) * 0.5;
    float2 c = float2(offX, offY) + hs;
    // Notch: the top edge runs off the screen, so stretch the shape upward and the top corners vanish.
    if (squareTop > 0.5) { c.y -= radius; hs.y += radius; }
    float2 p = px - c;
    float d = sdBox(p, hs, radius);
    float e = -d;                                  // distance inside the edge (px)
    if (e < -1) return float4(0, 0, 0, 0);

    float2 h = float2(1, 0);
    float2 n = float2(sdBox(p + h.xy, hs, radius) - sdBox(p - h.xy, hs, radius),
                      sdBox(p + h.yx, hs, radius) - sdBox(p - h.yx, hs, radius));
    n = n / max(length(n), 1e-4);                  // outward normal

    // Thick-glass rim: a rounded (circular) bevel. Its slope bends rays, pulling in what's just outside the edge.
    float t = saturate(e / bezel);
    float x = 1 - t;
    float slope = x / sqrt(max(1 - x * x, 0.04));
    float bend = refraction * saturate(slope * 0.5) * x;
    float2 off = n * bend;

    float2 uvG = (px + off) / tex;
    float2 uvR = (px + off * (1 + dispersion * 6)) / tex;
    float2 uvB = (px + off * (1 - dispersion * 6)) / tex;
    float3 s = float3(tex2D(sharp, uvR).r, tex2D(sharp, uvG).g, tex2D(sharp, uvB).b);
    float3 f = float3(tex2D(blurred, uvR).r, tex2D(blurred, uvG).g, tex2D(blurred, uvB).b);
    float3 col = lerp(s, f, frost);

    // Keep white text readable: dim more over bright backgrounds, plus a light smoky tint.
    float3 bg = tex2D(blurred, uv).rgb;
    float lum = dot(bg, float3(0.299, 0.587, 0.114));
    col *= 1 - adapt * lum;
    col = lerp(col, float3(0.05, 0.05, 0.07), tintAmt);
    // Over dark backgrounds real glass reads as a faint milky body (it scatters a little light), so lift it.
    col = lerp(col, float3(1, 1, 1), lift * (1 - lum) * (1 - lum));

    // Light: a soft glow inside the bevel, and a crisp specular line on the rim, brightest where it faces
    // the light (top-left) and again on the opposite corner, like light passing through.
    float2 L = normalize(float2(-0.55, -0.83));
    float facing = saturate(dot(n, L));
    float back = saturate(dot(n, -L));
    float edgeLine = 1 - smoothstep(0.0, 2.2, e);
    float spec = edgeLine * (0.30 + 0.70 * facing * facing + 0.55 * back * back);
    float glow = pow(x, 2.2) * (0.07 + 0.16 * facing + 0.06 * back);
    col += (spec * 0.95 + glow) * rim;

    float a = saturate(e + 1);
    return float4(col * a, a);
}";

    static PixelShader? _shader;

    static PixelShader Shader()
    {
        if (_shader != null) return _shader;
        var bytes = Compile(Hlsl, "main", "ps_3_0");
        _shader = new PixelShader();
        _shader.SetStreamSource(new MemoryStream(bytes));
        return _shader;
    }

    public LiquidGlassEffect()
    {
        PixelShader = Shader();
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(BlurredProperty);
        foreach (var dp in new[] { TexWProperty, TexHProperty, OffXProperty, OffYProperty, InnerWProperty, InnerHProperty, CornerRadiusProperty,
                     SquareTopProperty, BezelProperty, RefractionProperty, DispersionProperty, FrostProperty, TintProperty, RimProperty, AdaptProperty, LiftProperty })
            UpdateShaderValue(dp);
    }

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(LiquidGlassEffect), 0, SamplingMode.Bilinear);
    public static readonly DependencyProperty BlurredProperty = RegisterPixelShaderSamplerProperty("Blurred", typeof(LiquidGlassEffect), 1, SamplingMode.Bilinear);
    public Brush? Blurred { get => (Brush?)GetValue(BlurredProperty); set => SetValue(BlurredProperty, value); }

    static DependencyProperty Reg(string name, int reg, double def) =>
        DependencyProperty.Register(name, typeof(double), typeof(LiquidGlassEffect), new UIPropertyMetadata(def, PixelShaderConstantCallback(reg)));

    public static readonly DependencyProperty TexWProperty = Reg(nameof(TexW), 0, 1);
    public static readonly DependencyProperty TexHProperty = Reg(nameof(TexH), 1, 1);
    public static readonly DependencyProperty OffXProperty = Reg(nameof(OffX), 2, 0);
    public static readonly DependencyProperty OffYProperty = Reg(nameof(OffY), 3, 0);
    public static readonly DependencyProperty InnerWProperty = Reg(nameof(InnerW), 4, 1);
    public static readonly DependencyProperty InnerHProperty = Reg(nameof(InnerH), 5, 1);
    public static readonly DependencyProperty CornerRadiusProperty = Reg(nameof(CornerRadius), 6, 0);
    public static readonly DependencyProperty SquareTopProperty = Reg(nameof(SquareTop), 7, 0);
    public static readonly DependencyProperty BezelProperty = Reg(nameof(Bezel), 8, 16);
    public static readonly DependencyProperty RefractionProperty = Reg(nameof(Refraction), 9, 14);
    public static readonly DependencyProperty DispersionProperty = Reg(nameof(Dispersion), 10, 0.05);
    public static readonly DependencyProperty FrostProperty = Reg(nameof(Frost), 11, 0.4);
    public static readonly DependencyProperty TintProperty = Reg(nameof(Tint), 12, 0.2);
    public static readonly DependencyProperty RimProperty = Reg(nameof(Rim), 13, 1);
    public static readonly DependencyProperty AdaptProperty = Reg(nameof(Adapt), 14, 0.4);
    public static readonly DependencyProperty LiftProperty = Reg(nameof(Lift), 15, 0.1);

    public double TexW { get => (double)GetValue(TexWProperty); set => SetIf(TexWProperty, value); }
    public double TexH { get => (double)GetValue(TexHProperty); set => SetIf(TexHProperty, value); }
    public double OffX { get => (double)GetValue(OffXProperty); set => SetIf(OffXProperty, value); }
    public double OffY { get => (double)GetValue(OffYProperty); set => SetIf(OffYProperty, value); }
    public double InnerW { get => (double)GetValue(InnerWProperty); set => SetIf(InnerWProperty, value); }
    public double InnerH { get => (double)GetValue(InnerHProperty); set => SetIf(InnerHProperty, value); }
    public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetIf(CornerRadiusProperty, value); }
    public double SquareTop { get => (double)GetValue(SquareTopProperty); set => SetIf(SquareTopProperty, value); }
    public double Bezel { get => (double)GetValue(BezelProperty); set => SetIf(BezelProperty, value); }
    public double Refraction { get => (double)GetValue(RefractionProperty); set => SetIf(RefractionProperty, value); }
    public double Dispersion { get => (double)GetValue(DispersionProperty); set => SetIf(DispersionProperty, value); }
    public double Frost { get => (double)GetValue(FrostProperty); set => SetIf(FrostProperty, value); }
    public double Tint { get => (double)GetValue(TintProperty); set => SetIf(TintProperty, value); }
    public double Rim { get => (double)GetValue(RimProperty); set => SetIf(RimProperty, value); }
    public double Adapt { get => (double)GetValue(AdaptProperty); set => SetIf(AdaptProperty, value); }
    public double Lift { get => (double)GetValue(LiftProperty); set => SetIf(LiftProperty, value); }

    // Only touch the GPU constant when the value really changes.
    void SetIf(DependencyProperty dp, double v) { if ((double)GetValue(dp) != v) SetValue(dp, v); }

    // ---- runtime HLSL compile (d3dcompiler_47.dll ships with Windows 10/11) ----

    [ComImport, Guid("8BA5FB08-5195-40e2-AC58-0D989C3A0102"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ID3DBlob
    {
        [PreserveSig] IntPtr GetBufferPointer();
        [PreserveSig] IntPtr GetBufferSize();
    }

    [DllImport("d3dcompiler_47.dll", CharSet = CharSet.Ansi)]
    static extern int D3DCompile(byte[] src, IntPtr size, string? name, IntPtr defines, IntPtr include,
        string entry, string target, uint flags1, uint flags2, out ID3DBlob? code, out ID3DBlob? errors);

    static byte[] Compile(string source, string entry, string target)
    {
        var src = Encoding.ASCII.GetBytes(source);
        int hr = D3DCompile(src, (IntPtr)src.Length, "LiquidGlass", IntPtr.Zero, IntPtr.Zero, entry, target,
            1 << 15 /* OPTIMIZATION_LEVEL3 */, 0, out var code, out var errors);
        if (hr < 0 || code == null)
        {
            string msg = errors != null ? Marshal.PtrToStringAnsi(errors.GetBufferPointer()) ?? "" : $"0x{hr:X8}";
            throw new InvalidOperationException("Glass shader didn't compile: " + msg);
        }
        var bytes = new byte[(int)code.GetBufferSize()];
        Marshal.Copy(code.GetBufferPointer(), bytes, 0, bytes.Length);
        return bytes;
    }
}
