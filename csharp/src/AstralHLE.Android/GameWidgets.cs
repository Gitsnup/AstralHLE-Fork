// AstralHLE (C#): game screen widgets - letterbox, splash, floating button, glass label, game picture view.
// Port of app/src/main/java/com/astralhle/app/GameWidgets.kt.
using System;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Path = Android.Graphics.Path;

namespace AstralHLE.Android;

/** Keeps the game picture in its original 3:2 shape (Minimal) or fills the screen (Full). */
public sealed class Letterbox : ViewGroup
{
    private readonly bool full;
    private readonly bool portrait;

    public Letterbox(Context ctx, bool full, bool portrait) : base(ctx)
    {
        this.full = full;
        this.portrait = portrait;
    }

    protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
    {
        int w = MeasureSpec.GetSize(widthMeasureSpec);
        int h = MeasureSpec.GetSize(heightMeasureSpec);
        SetMeasuredDimension(w, h);
        View c = GetChildAt(0);
        if (c == null) return;
        int cw = w;
        int ch = h;
        if (!full)
        {
            float aspect = portrait ? 2f / 3f : 1.5f;   // width / height of the original iPhone screen
            cw = w;
            ch = (int)(w / aspect);
            if (ch > h) { ch = h; cw = (int)(h * aspect); }
        }
        c.Measure(MeasureSpec.MakeMeasureSpec(cw, MeasureSpecMode.Exactly),
                  MeasureSpec.MakeMeasureSpec(ch, MeasureSpecMode.Exactly));
    }

    protected override void OnLayout(bool changed, int l, int t, int r, int b)
    {
        View c = GetChildAt(0);
        if (c == null) return;
        int x = ((r - l) - c.MeasuredWidth) / 2;
        int y = ((b - t) - c.MeasuredHeight) / 2;
        c.Layout(x, y, x + c.MeasuredWidth, y + c.MeasuredHeight);
    }
}

/** Game screen background: the game's own launch image (or its icon) and a thin moving bar while the core works. */
public sealed class SplashView : View
{
    public Bitmap splash = null;
    public bool finished = false;
    public Bitmap Splash { get => splash; set => splash = value; }
    public bool Finished { get => finished; set => finished = value; }

    private readonly Bitmap iconBmp;
    private readonly Action onFrame;
    private readonly float d;
    private readonly Paint p = new Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
    private readonly long start;

    public SplashView(Context ctx, Bitmap iconBmp, Action onFrame) : base(ctx)
    {
        this.iconBmp = iconBmp;
        this.onFrame = onFrame;
        d = ctx.Resources.DisplayMetrics.Density;
        start = Java.Lang.JavaSystem.NanoTime();
    }

    protected override void OnDraw(Canvas c)
    {
        float w = Width;
        float h = Height;
        p.SetShader(new LinearGradient(0f, 0f, 0f, h, Color.Rgb(16, 18, 36), Color.Rgb(6, 7, 16), Shader.TileMode.Clamp));
        c.DrawRect(0f, 0f, w, h, p);
        p.SetShader(null);
        Bitmap s = splash;
        if (s != null)
        {
            float k = Math.Min(w / s.Width, h / s.Height);
            float dw = s.Width * k;
            float dh = s.Height * k;
            c.DrawBitmap(s, null, new RectF((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2), p);
        }
        else if (iconBmp != null)
        {
            float side = Math.Min(w, h) * 0.34f;
            RectF r = new RectF(w / 2 - side / 2, h / 2 - side / 2 - 10 * d, w / 2 + side / 2, h / 2 + side / 2 - 10 * d);
            Path path = Glass.Squircle(r);
            c.Save();
            c.ClipPath(path);
            c.DrawBitmap(iconBmp, null, r, p);
            c.Restore();
            Glass.IconOverlay(c, r, path, d);
        }
        if (!finished)
        {   // a thin bar so the screen visibly lives while the core works
            float t = (float)(((Java.Lang.JavaSystem.NanoTime() - start) / 1.0e9) % 1.6 / 1.6);
            float bw = w * 0.5f;
            float x = -bw + (w + bw) * t;
            p.Color = Color.Argb(200, 130, 195, 255);
            c.DrawRoundRect(new RectF(Math.Max(0f, x), h - 6 * d, Math.Min(w, x + bw), h - 3 * d), 3 * d, 3 * d, p);
        }
        onFrame?.Invoke();
        PostInvalidateOnAnimation();
    }
}

/** Small round glass button (like AssistiveTouch). Drag it anywhere; tap it to get the Close option. */
public sealed class FloatingButton : View
{
    private readonly Action onTap;
    private readonly Action onMoved;
    private readonly float d;
    private readonly Paint p = new Paint(PaintFlags.AntiAlias);
    private float downX = 0f, downY = 0f, startX = 0f, startY = 0f;
    private bool dragged = false;

    public FloatingButton(Context ctx, Action onTap, Action onMoved) : base(ctx)
    {
        this.onTap = onTap;
        this.onMoved = onMoved;
        d = ctx.Resources.DisplayMetrics.Density;
    }

    protected override void OnDraw(Canvas c)
    {
        RectF r = new RectF(0f, 0f, Width, Height);
        Glass.Panel(c, this, r, Width / 2f, 48);
        p.SetStyle(Paint.Style.Fill);
        p.Color = Color.Argb(120, 255, 255, 255);
        c.DrawCircle(Width / 2f, Height / 2f, Width * 0.26f, p);
        p.SetStyle(Paint.Style.Stroke);
        p.StrokeWidth = 1.5f * d;
        p.Color = Color.Argb(220, 255, 255, 255);
        c.DrawCircle(Width / 2f, Height / 2f, Width * 0.26f, p);
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        View parentView = Parent as View;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                downX = e.RawX; downY = e.RawY; startX = GetX(); startY = GetY(); dragged = false;
                Animate().ScaleX(0.92f).ScaleY(0.92f).SetDuration(90).Start();
                break;
            case MotionEventActions.Move:
                if (!dragged && (Math.Abs(e.RawX - downX) > 8 * d || Math.Abs(e.RawY - downY) > 8 * d)) dragged = true;
                if (dragged)
                {
                    SetX(Math.Clamp(startX + e.RawX - downX, 0f, (float)(parentView.Width - Width)));
                    SetY(Math.Clamp(startY + e.RawY - downY, 0f, (float)(parentView.Height - Height)));
                    onMoved?.Invoke();
                }
                break;
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                Animate().ScaleX(1f).ScaleY(1f).SetDuration(140).Start();
                if (!dragged && e.ActionMasked == MotionEventActions.Up) onTap?.Invoke(); else onMoved?.Invoke();
                break;
        }
        return true;
    }
}

public sealed class GlassLabel : View
{
    private readonly string text;
    private readonly Action onClick;
    private readonly float d;
    private readonly Paint p = new Paint(PaintFlags.AntiAlias);

    public GlassLabel(Context ctx, string text, Action onClick) : base(ctx)
    {
        this.text = text;
        this.onClick = onClick;
        d = ctx.Resources.DisplayMetrics.Density;
        p.Color = Color.White;
        p.TextAlign = Paint.Align.Center;
        p.TextSize = 15 * ctx.Resources.DisplayMetrics.ScaledDensity;
        p.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
    }

    protected override void OnDraw(Canvas c)
    {
        Glass.Panel(c, this, new RectF(0f, 0f, Width, Height), Height / 2f, 52);
        c.DrawText(text, Width / 2f, Height / 2f + 5 * d, p);
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        if (e.ActionMasked == MotionEventActions.Up) onClick?.Invoke();
        return true;
    }
}

/** Shows the core's own picture (the UIKit view tree) and sends touches back to the game. */
public sealed class GameView : View
{
    private volatile Bitmap bmp = null;
    private int gw = 0;
    private int gh = 0;
    private readonly Paint paint = new Paint(PaintFlags.FilterBitmap);
    private readonly RectF dst = new RectF();
    public Action<float, float> onDown = null;
    public Action<float, float> onMove = null;
    public Action<float, float> onUp = null;
    public Action<float, float> OnDown { get => onDown; set => onDown = value; }
    public Action<float, float> OnMove { get => onMove; set => onMove = value; }
    public Action<float, float> OnUp { get => onUp; set => onUp = value; }

    public GameView(Context ctx) : base(ctx) { }

    public void SetSize(int w, int h)
    {
        if (w <= 0 || h <= 0 || (w == gw && h == gh)) return;
        gw = w; gh = h;
        bmp = Bitmap.CreateBitmap(w, h, Bitmap.Config.Argb8888);
        Invalidate();
    }

    public void DrawPixels(int[] src)
    {
        Bitmap b = bmp;
        if (b == null) return;
        if (src.Length < gw * gh) return;
        lock (b) { b.SetPixels(src, 0, gw, 0, 0, gw, gh); }
        // The game loop calls this from its own thread, so ask for a repaint the
        // thread-safe way.
        PostInvalidateOnAnimation();
    }

    /** A copy of the current game picture, with none of the app's controls in it. */
    public Bitmap Snapshot()
    {
        Bitmap b = bmp;
        if (b == null) return null;
        lock (b) { return b.Copy(Bitmap.Config.Argb8888, false); }
    }

    private RectF Fit()
    {
        float w = Width;
        float h = Height;
        if (gw <= 0 || gh <= 0 || w <= 0f || h <= 0f)
        {
            dst.Set(0f, 0f, w, h);
            return dst;
        }
        float k = Math.Min(w / gw, h / gh);
        float dw = gw * k;
        float dh = gh * k;
        dst.Set((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2);
        return dst;
    }

    protected override void OnDraw(Canvas c)
    {
        c.DrawColor(Color.Black);
        Bitmap b = bmp;
        if (b == null) return;
        RectF r = Fit();
        lock (b) { c.DrawBitmap(b, null, r, paint); }
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        // Send down, move and up as separate events, so the game can drag a tile.
        if (gw <= 0 || gh <= 0) return true;
        RectF r = Fit();
        if (r.Width() <= 0f || r.Height() <= 0f) return true;
        float x = (e.GetX() - r.Left) / r.Width() * gw;
        float y = (e.GetY() - r.Top) / r.Height() * gh;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                if (r.Contains(e.GetX(), e.GetY())) onDown?.Invoke(x, y);
                break;
            case MotionEventActions.Move:
                onMove?.Invoke(x, y);
                break;
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                onUp?.Invoke(x, y);
                break;
        }
        return true;
    }
}
