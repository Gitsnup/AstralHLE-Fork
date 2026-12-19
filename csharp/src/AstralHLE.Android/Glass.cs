// AstralHLE (C#): wallpaper, frosted glass helpers, blur effect and status bar.
// Port of app/src/main/java/com/astralhle/app/Glass.kt.
using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Path = Android.Graphics.Path;

namespace AstralHLE.Android;

// Runs a C# action as a Java Runnable (View.Post, PostDelayed, WithEndAction).
internal sealed class UiRunnable : Java.Lang.Object, Java.Lang.IRunnable
{
    private readonly Action action;
    public UiRunnable(Action action) { this.action = action; }
    public void Run() { action(); }
}

/** Wallpaper (cover-cropped to the screen) and a pre-blurred copy used behind glass panels. */
public static class Wallpaper
{
    private static Bitmap cover;
    private static Bitmap blurred;
    private static int cw = 0;
    private static int ch = 0;

    private static void Build(Context ctx, int w, int h)
    {
        if (cover != null && cw == w && ch == h) return;
        Bitmap src = BitmapFactory.DecodeResource(ctx.Resources, Resource.Drawable.wallpaper);
        float s = Math.Max(w / (float)src.Width, h / (float)src.Height);
        Bitmap outBmp = Bitmap.CreateBitmap(w, h, Bitmap.Config.Argb8888);
        Matrix m = new Matrix();
        m.PostScale(s, s);
        m.PostTranslate((w - src.Width * s) / 2f, (h - src.Height * s) / 2f);
        new Canvas(outBmp).DrawBitmap(src, m, new Paint(PaintFlags.FilterBitmap));
        if (!ReferenceEquals(src, outBmp)) src.Recycle();
        cover = outBmp; cw = w; ch = h;

        // blurred copy: shrink, box-blur a few times, enlarge; slightly brighter and more saturated like glass
        int sw = Math.Max(8, w / 10);
        int sh = Math.Max(8, h / 10);
        Bitmap small = Bitmap.CreateScaledBitmap(outBmp, sw, sh, true);
        int[] px = new int[sw * sh];
        small.GetPixels(px, 0, sw, 0, 0, sw, sh);
        for (int i = 0; i < 3; i++) BoxBlur(px, sw, sh, 3);
        Bitmap blurSmall = Bitmap.CreateBitmap(sw, sh, Bitmap.Config.Argb8888);
        blurSmall.SetPixels(px, 0, sw, 0, 0, sw, sh);
        ColorMatrix cm = new ColorMatrix();
        cm.SetSaturation(1.2f);
        ColorMatrix br = new ColorMatrix(new float[]
        {
            1.25f, 0f, 0f, 0f, 6f,
            0f, 1.25f, 0f, 0f, 6f,
            0f, 0f, 1.25f, 0f, 6f,
            0f, 0f, 0f, 1f, 0f
        });
        cm.PostConcat(br);
        Bitmap tinted = Bitmap.CreateBitmap(sw, sh, Bitmap.Config.Argb8888);
        Paint fp = new Paint();
        fp.SetColorFilter(new ColorMatrixColorFilter(cm));
        new Canvas(tinted).DrawBitmap(blurSmall, 0f, 0f, fp);
        blurred = Bitmap.CreateScaledBitmap(tinted, w, h, true);
    }

    public static Bitmap Cover(Context ctx, int w, int h) { Build(ctx, w, h); return cover; }
    public static Bitmap Blurred(Context ctx, int w, int h) { Build(ctx, w, h); return blurred; }

    private static void BoxBlur(int[] px, int w, int h, int r)
    {
        int[] tmp = new int[px.Length];
        for (int y = 0; y < h; y++) BlurLine(px, tmp, y * w, 1, w, r);
        for (int x = 0; x < w; x++) BlurLine(tmp, px, x, w, h, r);
    }

    private static void BlurLine(int[] src, int[] dst, int start, int step, int n, int r)
    {
        int sa = 0, sr = 0, sg = 0, sb = 0;
        int div = 2 * r + 1;
        for (int i = -r; i <= r; i++)
        {
            int p = src[start + step * Math.Min(Math.Max(i, 0), n - 1)];
            sa += (int)((uint)p >> 24); sr += (p >> 16) & 255; sg += (p >> 8) & 255; sb += p & 255;
        }
        for (int i = 0; i < n; i++)
        {
            dst[start + step * i] = ((sa / div) << 24) | ((sr / div) << 16) | ((sg / div) << 8) | (sb / div);
            int add = src[start + step * Math.Min(i + r + 1, n - 1)];
            int rem = src[start + step * Math.Max(i - r, 0)];
            sa += (int)((uint)add >> 24) - (int)((uint)rem >> 24);
            sr += ((add >> 16) & 255) - ((rem >> 16) & 255);
            sg += ((add >> 8) & 255) - ((rem >> 8) & 255);
            sb += (add & 255) - (rem & 255);
        }
    }
}

public static class Glass
{
    private static readonly int[] loc = new int[2];
    private static readonly Paint bmpPaint = new Paint(PaintFlags.FilterBitmap);
    private static readonly Paint fill = new Paint(PaintFlags.AntiAlias);
    private static readonly Paint stroke = new Paint(PaintFlags.AntiAlias);
    private static readonly Path unit;

    static Glass()
    {
        stroke.SetStyle(Paint.Style.Stroke);
        unit = new Path();
        const double n = 5.0;
        const int steps = 72;
        for (int i = 0; i <= steps; i++)
        {
            double t = 2.0 * Math.PI * i / steps;
            double c = Math.Cos(t), s = Math.Sin(t);
            double x = (c >= 0 ? 1.0 : -1.0) * Math.Pow(Math.Abs(c), 2.0 / n);
            double y = (s >= 0 ? 1.0 : -1.0) * Math.Pow(Math.Abs(s), 2.0 / n);
            if (i == 0) unit.MoveTo((float)x, (float)y); else unit.LineTo((float)x, (float)y);
        }
        unit.Close();
    }

    public static Path Squircle(RectF rect)
    {
        Matrix m = new Matrix();
        m.PostScale(rect.Width() / 2f, rect.Height() / 2f);
        m.PostTranslate(rect.CenterX(), rect.CenterY());
        Path outPath = new Path();
        unit.Transform(m, outPath);
        return outPath;
    }

    private static LinearGradient RimShader(RectF r, int a1, int a2, int a3)
    {
        return new LinearGradient(
            r.Left, r.Top, r.Right, r.Bottom,
            new int[] { Color.Argb(a1, 255, 255, 255), Color.Argb(a2, 255, 255, 255), Color.Argb(a3, 255, 255, 255) },
            new float[] { 0f, 0.5f, 1f }, Shader.TileMode.Clamp);
    }

    /** Frosted glass panel: blurred wallpaper + tint + edge light + top highlight. */
    public static void Panel(Canvas c, View v, RectF rect, float radius, int tint = 40, Path path = null)
    {
        float d = v.Resources.DisplayMetrics.Density;
        View root = v.RootView;
        int sw = root.Width > 0 ? root.Width : v.Resources.DisplayMetrics.WidthPixels;
        int sh = root.Height > 0 ? root.Height : v.Resources.DisplayMetrics.HeightPixels;
        Bitmap blur = Wallpaper.Blurred(v.Context, sw, sh);
        v.GetLocationInWindow(loc);
        Path shape = path;
        if (shape == null)
        {
            shape = new Path();
            shape.AddRoundRect(rect, radius, radius, Path.Direction.Cw);
        }
        c.Save();
        c.ClipPath(shape);
        c.DrawBitmap(blur, null, new RectF(-loc[0], -loc[1], -loc[0] + sw, -loc[1] + sh), bmpPaint);
        fill.SetShader(null);
        fill.Color = Color.Argb(tint, 232, 232, 255);
        c.DrawRect(rect, fill);
        float bandH = Math.Min(rect.Height() * 0.5f, 64 * d);
        fill.SetShader(new LinearGradient(0f, rect.Top, 0f, rect.Top + bandH,
            Color.Argb(52, 255, 255, 255), Color.Argb(0, 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawRect(rect.Left, rect.Top, rect.Right, rect.Top + bandH, fill);
        fill.SetShader(new LinearGradient(0f, rect.Bottom - bandH * 0.6f, 0f, rect.Bottom,
            Color.Argb(0, 255, 255, 255), Color.Argb(18, 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawRect(rect.Left, rect.Bottom - bandH * 0.6f, rect.Right, rect.Bottom, fill);
        fill.SetShader(null);
        // soft inner glow along the edge
        float[] widths = { 10f, 6f, 3f };
        int[] alphas = { 10, 18, 30 };
        for (int i = 0; i < widths.Length; i++)
        {
            int a = alphas[i];
            stroke.SetShader(RimShader(rect, a * 3, a / 2, a * 2));
            stroke.StrokeWidth = widths[i] * d;
            c.DrawPath(shape, stroke);
        }
        c.Restore();
        stroke.SetShader(RimShader(rect, 215, 26, 130));
        stroke.StrokeWidth = 1.3f * d;
        c.DrawPath(shape, stroke);
        stroke.SetShader(null);
    }

    /** Glass edge, glow and highlight drawn on top of an app icon. */
    public static void IconOverlay(Canvas c, RectF rect, Path path, float d)
    {
        c.Save();
        c.ClipPath(path);
        fill.SetShader(new LinearGradient(0f, rect.Top, 0f, rect.Top + rect.Height() * 0.5f,
            Color.Argb(66, 255, 255, 255), Color.Argb(0, 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawRect(rect.Left, rect.Top, rect.Right, rect.Top + rect.Height() * 0.5f, fill);
        fill.SetShader(new LinearGradient(0f, rect.Bottom - rect.Height() * 0.3f, 0f, rect.Bottom,
            Color.Argb(0, 255, 255, 255), Color.Argb(34, 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawRect(rect.Left, rect.Bottom - rect.Height() * 0.3f, rect.Right, rect.Bottom, fill);
        fill.SetShader(null);
        float[] widths = { 8f, 4f, 2f };
        int[] alphas = { 12, 24, 40 };
        for (int i = 0; i < widths.Length; i++)
        {
            int a = alphas[i];
            stroke.SetShader(RimShader(rect, a * 3, a / 2, a * 2));
            stroke.StrokeWidth = widths[i] * d;
            c.DrawPath(path, stroke);
        }
        c.Restore();
        stroke.SetShader(RimShader(rect, 230, 30, 150));
        stroke.StrokeWidth = 1.4f * d;
        c.DrawPath(path, stroke);
        stroke.SetShader(null);
    }

    public static void DrawShadow(Canvas c, RectF rect, float d)
    {
        fill.SetShader(null);
        fill.Color = Color.Argb(70, 0, 0, 0);
        RectF r = new RectF(rect.Left, rect.Top + 4 * d, rect.Right, rect.Bottom + 4 * d);
        c.DrawPath(Squircle(r), fill);
    }
}

/** Real-time blur on Android 12+ (older versions just fade and zoom). */
public static class Fx
{
    public static void Blur(View v, float radius)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(31)) return;
        if (radius < 0.5f) v.SetRenderEffect(null);
        else v.SetRenderEffect(RenderEffect.CreateBlurEffect(radius, radius, Shader.TileMode.Clamp));
    }
}

public static class StatusBar
{
    private static readonly Paint p = new Paint(PaintFlags.AntiAlias);
    private static readonly Paint line = new Paint(PaintFlags.AntiAlias);
    private static readonly Paint fillP = new Paint(PaintFlags.AntiAlias);

    static StatusBar()
    {
        p.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
        line.SetStyle(Paint.Style.Stroke);
    }

    public static void Draw(Canvas c, Context ctx, float w, string left)
    {
        float d = ctx.Resources.DisplayMetrics.Density;
        float sd = ctx.Resources.DisplayMetrics.ScaledDensity;
        float cy = 22 * d;
        p.Color = Color.White;
        p.TextSize = 14 * sd;
        p.TextAlign = Paint.Align.Left;
        c.DrawText(left, 20 * d, cy + 5 * d, p);
        (int pct, bool charging) = BatteryInfo.Read(ctx);
        float bw = 25 * d, bh = 12 * d, right = w - 18 * d, x0 = right - bw;
        line.Color = Color.Argb(200, 255, 255, 255);
        line.StrokeWidth = 1.2f * d;
        c.DrawRoundRect(new RectF(x0, cy - bh / 2, right, cy + bh / 2), 3.5f * d, 3.5f * d, line);
        fillP.Color = charging ? Color.Rgb(90, 220, 120) : (pct <= 20 ? Color.Rgb(255, 90, 80) : Color.White);
        c.DrawRoundRect(new RectF(x0 + 1.8f * d, cy - bh / 2 + 1.8f * d,
            x0 + 1.8f * d + (bw - 3.6f * d) * pct / 100f, cy + bh / 2 - 1.8f * d), 2f * d, 2f * d, fillP);
        fillP.Color = Color.Argb(200, 255, 255, 255);
        c.DrawRoundRect(new RectF(right + 1.5f * d, cy - 2.5f * d, right + 3f * d, cy + 2.5f * d), 1f * d, 1f * d, fillP);
        p.TextAlign = Paint.Align.Right;
        p.TextSize = 13 * sd;
        p.Color = Color.White;
        c.DrawText($"{pct}%", x0 - 6 * d - (charging ? 10 * d : 0f), cy + 4.5f * d, p);
        if (charging)
        {   // small lightning bolt
            float bx = x0 - 9 * d;
            Path path = new Path();
            path.MoveTo(bx + 3 * d, cy - 6 * d); path.LineTo(bx - 2 * d, cy + 1 * d); path.LineTo(bx + 1 * d, cy + 1 * d);
            path.LineTo(bx - 1 * d, cy + 7 * d); path.LineTo(bx + 4.5f * d, cy - 1 * d); path.LineTo(bx + 1.5f * d, cy - 1 * d);
            path.Close();
            fillP.Color = Color.Rgb(90, 220, 120);
            c.DrawPath(path, fillP);
        }
        p.TextAlign = Paint.Align.Left;
    }
}
