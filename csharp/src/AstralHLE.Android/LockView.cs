// AstralHLE (C#): lock screen with glass clock, date and swipe-up-to-unlock gesture.
// Port of app/src/main/java/com/astralhle/app/LockView.kt.
using System;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;

namespace AstralHLE.Android;

public sealed class LockView : View
{
    public interface Listener
    {
        void OnDrag(float p);      // 0..1 while the finger drags
        void OnUnlock(float p);    // released far enough: continue with the unlock animation
        void OnCancel();           // released too early: lock screen springs back
    }

    public Listener listener;

    private readonly float d;
    private readonly float sd;
    private readonly Paint bg = new Paint(PaintFlags.FilterBitmap);
    private readonly Paint dim = new Paint();
    private readonly Paint datePaint = new Paint(PaintFlags.AntiAlias);
    private readonly Paint clockFill = new Paint(PaintFlags.AntiAlias);
    private readonly Paint clockEdge = new Paint(PaintFlags.AntiAlias);
    private readonly Paint bar = new Paint(PaintFlags.AntiAlias);

    private float intro = 1f;
    private float startY = 0f;
    private float lastY = 0f;
    private long lastT = 0L;
    private float velocity = 0f;   // px per ms, positive = upward
    private bool dragging = false;
    private ValueAnimator springAnim;
    private readonly UiRunnable tick;

    public LockView(Context ctx) : base(ctx)
    {
        d = ctx.Resources.DisplayMetrics.Density;
        sd = ctx.Resources.DisplayMetrics.ScaledDensity;
        dim.Color = Color.Argb(34, 0, 0, 10);
        datePaint.Color = Color.White;
        datePaint.TextAlign = Paint.Align.Center;
        datePaint.TextSize = 19 * sd;
        datePaint.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
        datePaint.SetShadowLayer(6 * d, 0f, 1 * d, Color.Argb(90, 0, 0, 0));
        clockFill.TextAlign = Paint.Align.Center;
        clockFill.TextSize = 128 * sd;
        clockFill.SetTypeface(Typeface.Create("sans-serif-thin", TypefaceStyle.Normal));
        clockFill.SetStyle(Paint.Style.FillAndStroke);
        clockFill.StrokeWidth = 2.5f * d;
        clockEdge.TextAlign = Paint.Align.Center;
        clockEdge.TextSize = 128 * sd;
        clockEdge.SetTypeface(Typeface.Create("sans-serif-thin", TypefaceStyle.Normal));
        clockEdge.SetStyle(Paint.Style.Stroke);
        clockEdge.StrokeWidth = 1.4f * d;
        bar.Color = Color.White;
        tick = new UiRunnable(() => { Invalidate(); PostDelayed(tick, 10000); });
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        Post(tick);
    }

    protected override void OnDetachedFromWindow()
    {
        RemoveCallbacks(tick);
        springAnim?.Cancel();
        base.OnDetachedFromWindow();
    }

    public void PlayIntro()
    {
        ValueAnimator a = ValueAnimator.OfFloat(0f, 1f);
        a.SetDuration(900);
        a.SetInterpolator(new PathInterpolator(0.2f, 0f, 0f, 1f));
        a.AddUpdateListener(new UpdateListener(va => { intro = Anim.F(va); Invalidate(); }));
        a.Start();
    }

    public void ResetState()
    {
        springAnim?.Cancel();
        ApplyProgress(0f);
        dragging = false;
    }

    public void ApplyProgress(float p)
    {
        TranslationY = -p * Height * 0.22f;
        Alpha = 1f - 0.75f * p;
        ScaleX = 1f + 0.03f * p;
        ScaleY = 1f + 0.03f * p;
    }

    protected override void OnDraw(Canvas c)
    {
        float w = Width;
        float h = Height;
        c.DrawBitmap(Wallpaper.Cover(Context, Width, Height), 0f, 0f, bg);
        c.DrawRect(0f, 0f, w, h, dim);
        StatusBar.Draw(c, Context, w, "AstralHLE");
        int a = (int)(255 * intro);
        float dy = (1f - intro) * -24 * d;
        datePaint.Alpha = a;
        c.DrawText(Clock.DateText(Context), w / 2, 100 * d + dy, datePaint);
        // glass clock: translucent body with a lighter edge
        string text = Clock.TimeText(Context);
        float y = 235 * d + dy;
        clockFill.SetShader(new LinearGradient(0f, y - 110 * d, 0f, y,
            Color.Argb((int)(120 * intro), 255, 255, 255), Color.Argb((int)(40 * intro), 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawText(text, w / 2, y, clockFill);
        clockEdge.SetShader(new LinearGradient(0f, y - 110 * d, 0f, y,
            Color.Argb((int)(220 * intro), 255, 255, 255), Color.Argb((int)(90 * intro), 255, 255, 255), Shader.TileMode.Clamp));
        c.DrawText(text, w / 2, y, clockEdge);
        bar.Alpha = 215;
        c.DrawRoundRect(new RectF(w / 2 - 66 * d, h - 20 * d, w / 2 + 66 * d, h - 15 * d), 3 * d, 3 * d, bar);
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                springAnim?.Cancel();
                startY = e.RawY; lastY = e.RawY; lastT = e.EventTime; dragging = true; velocity = 0f;
                break;
            case MotionEventActions.Move:
                if (dragging)
                {
                    float dy = Math.Max(0f, startY - e.RawY);
                    long dt = Math.Max(1L, e.EventTime - lastT);
                    velocity = (lastY - e.RawY) / dt;
                    lastY = e.RawY; lastT = e.EventTime;
                    float p = Math.Min(1f, dy / (Height * 0.5f));
                    ApplyProgress(p);
                    listener?.OnDrag(p);
                }
                break;
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (dragging)
                {
                    dragging = false;
                    float dy = Math.Max(0f, startY - e.RawY);
                    float p = Math.Min(1f, dy / (Height * 0.5f));
                    if (e.ActionMasked == MotionEventActions.Up && (p > 0.3f || (velocity > 1.2f && p > 0.06f)))
                        listener?.OnUnlock(p);
                    else
                        SpringBack(p);
                }
                break;
        }
        return true;
    }

    private void SpringBack(float from)
    {
        ValueAnimator a = ValueAnimator.OfFloat(from, 0f);
        a.SetDuration((long)(260 + 320 * from));
        a.SetInterpolator(new DecelerateInterpolator(1.8f));
        bool cancelled = false;
        a.AddUpdateListener(new UpdateListener(va =>
        {
            float p = Anim.F(va);
            ApplyProgress(p);
            listener?.OnDrag(p);
        }));
        a.AddListener(new EndListener(ea => { if (!cancelled) listener?.OnCancel(); }, ea => { cancelled = true; }));
        springAnim = a;
        a.Start();
    }
}
