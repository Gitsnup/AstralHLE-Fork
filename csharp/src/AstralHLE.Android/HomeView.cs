// AstralHLE (C#): home screen, grid of imported games, page dots and glass dock.
// Port of app/src/main/java/com/astralhle/app/HomeView.kt.
using System;
using System.Collections.Generic;
using System.Linq;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Views.Animations;
using Path = Android.Graphics.Path;

namespace AstralHLE.Android;

public sealed class HomeView : View
{
    public interface Listener
    {
        void OnOpenGame(Game g, RectF iconRect);
        void OnAddIpa();
        void OnOpenSettings(RectF iconRect);
        void OnDeleteRequest(Game g);
    }

    public Listener listener;

    private enum Kind { Game, Add, Settings, Recent }

    private sealed class Item
    {
        public readonly Kind kind;
        public readonly Game game;
        public readonly string label;
        public readonly RectF rect = new RectF();
        public int page = 0;
        public bool pressed = false;
        public Item(Kind kind, Game game, string label) { this.kind = kind; this.game = game; this.label = label; }
    }

    private readonly float d;
    private readonly float sd;
    private readonly int slop;
    private readonly Paint bg = new Paint(PaintFlags.FilterBitmap);
    private readonly Paint dim = new Paint();
    private readonly Paint bmpPaint = new Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmap);
    private readonly Paint art = new Paint(PaintFlags.AntiAlias);
    private readonly Paint label = new Paint(PaintFlags.AntiAlias);
    private readonly Paint dot = new Paint(PaintFlags.AntiAlias);

    private List<Game> games = new List<Game>();
    private Game recent = null;
    private readonly Dictionary<string, Bitmap> bitmaps = new Dictionary<string, Bitmap>();
    private List<Item> gameItems = new List<Item>();
    private List<Item> dockItems = new List<Item>();
    private readonly RectF dockRect = new RectF();
    private int perPage = 20;
    private int page = 0;
    private int pageCount = 1;
    private float dragX = 0f;

    private float introP = 1f;
    private Item pressedItem = null;
    private float downX = 0f;
    private float downY = 0f;
    private bool moved = false;
    private bool longPressed = false;
    private readonly UiRunnable longPress;
    private ValueAnimator settleAnim = null;
    private readonly UiRunnable tick;

    public HomeView(Context ctx) : base(ctx)
    {
        d = ctx.Resources.DisplayMetrics.Density;
        sd = ctx.Resources.DisplayMetrics.ScaledDensity;
        slop = ViewConfiguration.Get(ctx).ScaledTouchSlop;
        dim.Color = Color.Argb(40, 0, 0, 10);
        label.Color = Color.White;
        label.TextSize = 11.5f * sd;
        label.TextAlign = Paint.Align.Center;
        label.SetTypeface(Typeface.Create("sans-serif-medium", TypefaceStyle.Normal));
        label.SetShadowLayer(3 * d, 0f, 1 * d, Color.Argb(160, 0, 0, 0));
        longPress = new UiRunnable(() =>
        {
            Item it = pressedItem;
            if (it != null && !moved && it.kind == Kind.Game && it.game != null)
            {
                longPressed = true; it.pressed = false; pressedItem = null; Invalidate();
                listener?.OnDeleteRequest(it.game);
            }
        });
        tick = new UiRunnable(() => { Invalidate(); PostDelayed(tick, 15000); });
    }

    protected override void OnAttachedToWindow()
    {
        base.OnAttachedToWindow();
        Post(tick);
    }

    protected override void OnDetachedFromWindow()
    {
        RemoveCallbacks(tick);
        RemoveCallbacks(longPress);
        base.OnDetachedFromWindow();
    }

    public void SetData(List<Game> list, Game recentGame)
    {
        games = list ?? new List<Game>();
        recent = recentGame;
        bitmaps.Clear();
        foreach (Game g in games)
            if (g.hasIcon) bitmaps[g.id] = BitmapFactory.DecodeFile(Library.IconFile(Context, g).Path);
        LayoutItems();
        Invalidate();
    }

    /** Icons pop in one after another (used after unlocking). */
    public void PlayIntro()
    {
        ValueAnimator a = ValueAnimator.OfFloat(0f, 1f);
        a.SetDuration(780);
        a.SetInterpolator(new DecelerateInterpolator(1f));
        a.AddUpdateListener(new UpdateListener(va => { introP = Anim.F(va); Invalidate(); }));
        a.Start();
    }

    public RectF IconRectOf(Game game)
    {
        foreach (Item it in gameItems) if (it.game != null && it.game.id == game.id) return new RectF(it.rect);
        foreach (Item it in dockItems) if (it.kind == Kind.Recent) return new RectF(it.rect);
        return null;
    }

    public RectF SettingsRect()
    {
        Item it = dockItems.FirstOrDefault(x => x.kind == Kind.Settings);
        return new RectF(it != null ? it.rect : new RectF());
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        LayoutItems();
    }

    private void LayoutItems()
    {
        float w = Width;
        float h = Height;
        if (w <= 0f || h <= 0f) return;
        float cellW = w / 4f;
        float iconSize = Math.Min(cellW * 0.68f, 72 * d);
        float topPad = 78 * d;
        float rowH = iconSize + 38 * d;
        float dockAreaH = iconSize + 48 * d + 48 * d;
        int rows = (int)((h - topPad - dockAreaH) / rowH);
        rows = Math.Clamp(rows, 2, 6);
        perPage = 4 * rows;
        pageCount = Math.Max(1, (int)Math.Ceiling(games.Count / (float)perPage));
        page = Math.Min(page, pageCount - 1);
        List<Item> gi = new List<Item>();
        for (int i = 0; i < games.Count; i++)
        {
            Game g = games[i];
            Item it = new Item(Kind.Game, g, g.name);
            it.page = i / perPage;
            int idx = i % perPage;
            float left = (idx % 4) * cellW + (cellW - iconSize) / 2f;
            float top = topPad + (idx / 4) * rowH;
            it.rect.Set(left, top, left + iconSize, top + iconSize);
            gi.Add(it);
        }
        gameItems = gi;
        List<Item> items = new List<Item>();
        items.Add(new Item(Kind.Add, null, "Add IPA"));
        items.Add(new Item(Kind.Settings, null, "Settings"));
        if (recent != null) items.Add(new Item(Kind.Recent, recent, recent.name));
        float slotW = cellW * 0.92f;
        float panelW = items.Count * slotW + 30 * d;
        float panelH = iconSize + 52 * d;
        dockRect.Set((w - panelW) / 2f, h - 22 * d - panelH, (w + panelW) / 2f, h - 22 * d);
        for (int i = 0; i < items.Count; i++)
        {
            Item it = items[i];
            float cx = dockRect.Left + 15 * d + slotW * (i + 0.5f);
            it.rect.Set(cx - iconSize / 2f, dockRect.Top + 18 * d, cx + iconSize / 2f, dockRect.Top + 18 * d + iconSize);
        }
        dockItems = items;
    }

    private (float scale, float alpha) IntroScale(int index, int total)
    {   // (scale, alpha)
        if (introP >= 1f) return (1f, 1f);
        float t = Math.Clamp((introP * (1f + total * 0.045f)) - index * 0.045f, 0f, 1f);
        float e = 1f - (1f - t) * (1f - t);
        return (1.3f - 0.3f * e, e);
    }

    protected override void OnDraw(Canvas c)
    {
        float w = Width;
        float h = Height;
        c.DrawBitmap(Wallpaper.Cover(Context, Width, Height), 0f, 0f, bg);
        c.DrawRect(0f, 0f, w, h, dim);
        StatusBar.Draw(c, Context, w, Clock.TimeText(Context));
        if (games.Count == 0)
        {
            label.TextSize = 15 * sd;
            c.DrawText("No games yet", w / 2, h * 0.38f, label);
            label.TextSize = 12.5f * sd;
            c.DrawText("Tap Add IPA below to import one", w / 2, h * 0.38f + 24 * d, label);
            label.TextSize = 11.5f * sd;
        }
        int total = gameItems.Count + dockItems.Count;
        for (int i = 0; i < gameItems.Count; i++)
        {
            Item it = gameItems[i];
            float dx = (it.page - page) * w + dragX;
            if (dx > -w && dx < w) DrawItem(c, it, dx, i, total);
        }
        if (pageCount > 1)
        {
            float gap = 15 * d;
            float x0 = w / 2 - gap * (pageCount - 1) / 2f;
            float y = dockRect.Top - 18 * d;
            for (int i = 0; i < pageCount; i++)
            {
                float near = 1f - Math.Min(1f, Math.Abs(page - i - dragX / w));
                dot.Color = Color.Argb((int)(90 + 150 * near), 255, 255, 255);
                c.DrawCircle(x0 + i * gap, y, 3.4f * d, dot);
            }
        }
        var intro = IntroScale(gameItems.Count, total);
        float da = intro.alpha;
        if (da < 1f) c.SaveLayerAlpha((RectF)null, (int)(255 * da));
        Glass.Panel(c, this, dockRect, 34 * d, 46);
        if (da < 1f) c.Restore();
        for (int i = 0; i < dockItems.Count; i++) DrawItem(c, dockItems[i], 0f, gameItems.Count + i, total);
    }

    private void DrawItem(Canvas c, Item item, float dx, int index, int total)
    {
        var intro = IntroScale(index, total);
        float s = intro.scale * (item.pressed ? 0.92f : 1f);
        float a = intro.alpha;
        RectF r = new RectF(item.rect);
        r.Offset(dx, 0f);
        float cx = r.CenterX();
        float cy = r.CenterY();
        c.Save();
        c.Scale(s, s, cx, cy);
        if (a < 1f)
            c.SaveLayerAlpha(new RectF(r.Left - 20 * d, r.Top - 20 * d, r.Right + 20 * d, r.Bottom + 50 * d), (int)(255 * a));
        Glass.DrawShadow(c, r, d);
        Path path = Glass.Squircle(r);
        c.Save();
        c.ClipPath(path);
        switch (item.kind)
        {
            case Kind.Game:
            case Kind.Recent:
                Bitmap bmp = null;
                if (item.game != null)
                {
                    Game g = item.game;
                    bitmaps.TryGetValue(g.id, out bmp);
                    if (bmp == null && g.hasIcon)
                    {
                        bmp = BitmapFactory.DecodeFile(Library.IconFile(Context, g).Path);
                        bitmaps[g.id] = bmp;
                    }
                }
                if (bmp != null) c.DrawBitmap(bmp, null, r, bmpPaint); else DrawNeutral(c, r);
                break;
            case Kind.Add:
                DrawAdd(c, r);
                break;
            case Kind.Settings:
                DrawGear(c, r);
                break;
        }
        c.Restore();
        Glass.IconOverlay(c, r, path, d);
        if (a < 1f) c.Restore();
        c.Restore();
        string text = global::Android.Text.TextUtils.Ellipsize(item.label,
            new global::Android.Text.TextPaint(label), r.Width() + 18 * d, global::Android.Text.TextUtils.TruncateAt.End) ?? "";
        if (a >= 0.99f) c.DrawText(text, cx, r.Bottom + 17 * d, label);
    }

    private void Gradient(RectF r, int c0, int c1)
    {
        // Pass Color, not int: int args bind to the API 29+ (long,long) ColorLong overload.
        art.SetShader(new LinearGradient(0f, r.Top, 0f, r.Bottom, new Color(c0), new Color(c1), Shader.TileMode.Clamp));
        art.SetStyle(Paint.Style.Fill);
    }

    private void DrawNeutral(Canvas c, RectF r)
    {   // game without an icon: calm glass tile, no letters
        Gradient(r, Color.Rgb(74, 84, 120), Color.Rgb(30, 34, 58));
        c.DrawRect(r, art);
        art.SetShader(null);
        art.Color = Color.Argb(200, 255, 255, 255);
        Path p = new Path();
        float cx = r.CenterX(), cy = r.CenterY(), s = r.Width() * 0.17f;
        p.MoveTo(cx - s * 0.7f, cy - s); p.LineTo(cx + s * 1.1f, cy); p.LineTo(cx - s * 0.7f, cy + s); p.Close();
        c.DrawPath(p, art);
    }

    private void DrawAdd(Canvas c, RectF r)
    {
        Gradient(r, Color.Rgb(96, 208, 156), Color.Rgb(22, 118, 112));
        c.DrawRect(r, art);
        art.SetShader(null);
        art.Color = Color.White;
        art.SetStyle(Paint.Style.Stroke);
        art.StrokeWidth = r.Width() * 0.1f;
        art.StrokeCap = Paint.Cap.Round;
        float cx = r.CenterX(), cy = r.CenterY(), s = r.Width() * 0.22f;
        c.DrawLine(cx - s, cy, cx + s, cy, art);
        c.DrawLine(cx, cy - s, cx, cy + s, art);
        art.SetStyle(Paint.Style.Fill);
        art.StrokeCap = Paint.Cap.Butt;
    }

    private void DrawGear(Canvas c, RectF r)
    {
        Gradient(r, Color.Rgb(206, 209, 217), Color.Rgb(110, 114, 126));
        c.DrawRect(r, art);
        art.SetShader(null);
        float cx = r.CenterX(), cy = r.CenterY(), s = r.Width();
        art.Color = Color.Rgb(52, 54, 62);
        for (int i = 0; i < 12; i++)
        {
            c.Save();
            c.Rotate(i * 30f, cx, cy);
            c.DrawRoundRect(new RectF(cx - s * 0.055f, cy - s * 0.40f, cx + s * 0.055f, cy - s * 0.23f), s * 0.02f, s * 0.02f, art);
            c.Restore();
        }
        c.DrawCircle(cx, cy, s * 0.29f, art);
        art.Color = Color.Rgb(150, 154, 164);
        c.DrawCircle(cx, cy, s * 0.12f, art);
    }

    // ---------------------------------------------------------------- touch
    private Item Hit(float x, float y)
    {
        foreach (Item it in dockItems)
        {
            RectF r = new RectF(it.rect);
            r.Inset(-10 * d, -10 * d);
            r.Bottom += 18 * d;
            if (r.Contains(x, y)) return it;
        }
        foreach (Item it in gameItems)
        {
            if (it.page != page) continue;
            RectF r = new RectF(it.rect);
            r.Inset(-8 * d, -6 * d);
            r.Bottom += 20 * d;
            if (r.Contains(x - dragX, y)) return it;
        }
        return null;
    }

    public override bool OnTouchEvent(MotionEvent e)
    {
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                settleAnim?.Cancel();
                downX = e.GetX(); downY = e.GetY(); moved = false; longPressed = false;
                pressedItem = Hit(e.GetX(), e.GetY());
                if (pressedItem != null) pressedItem.pressed = true;
                Invalidate();
                PostDelayed(longPress, 520);
                break;
            case MotionEventActions.Move:
                float dx = e.GetX() - downX;
                if (!moved && Math.Abs(dx) > slop * 1.5f && Math.Abs(dx) > Math.Abs(e.GetY() - downY))
                {
                    moved = true;
                    RemoveCallbacks(longPress);
                    if (pressedItem != null) pressedItem.pressed = false;
                    pressedItem = null;
                }
                if (moved)
                {
                    float t = dx;
                    if ((page == 0 && t > 0) || (page == pageCount - 1 && t < 0)) t *= 0.35f;   // rubber band at the ends
                    dragX = t;
                    Invalidate();
                }
                break;
            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                RemoveCallbacks(longPress);
                Item upItem = pressedItem;
                if (moved) Settle();
                else if (!longPressed && upItem != null && e.ActionMasked == MotionEventActions.Up && ReferenceEquals(Hit(e.GetX(), e.GetY()), upItem))
                {
                    upItem.pressed = false; pressedItem = null; Invalidate(); Click(upItem);
                    return true;
                }
                if (upItem != null) upItem.pressed = false;
                pressedItem = null;
                Invalidate();
                break;
        }
        return true;
    }

    private void Click(Item it)
    {
        switch (it.kind)
        {
            case Kind.Game:
            case Kind.Recent:
                if (it.game != null) listener?.OnOpenGame(it.game, new RectF(it.rect));
                break;
            case Kind.Add:
                listener?.OnAddIpa();
                break;
            case Kind.Settings:
                listener?.OnOpenSettings(new RectF(it.rect));
                break;
        }
    }

    private void Settle()
    {
        float w = Width;
        int old = page;
        if (dragX < -w / 5 && page < pageCount - 1) page++;
        else if (dragX > w / 5 && page > 0) page--;
        dragX += (page - old) * w;   // keep the picture continuous after the page index changed
        ValueAnimator a = ValueAnimator.OfFloat(dragX, 0f);
        a.SetDuration(320);
        a.SetInterpolator(new PathInterpolator(0.2f, 0f, 0f, 1f));
        a.AddUpdateListener(new UpdateListener(va => { dragX = Anim.F(va); Invalidate(); }));
        settleAnim = a;
        a.Start();
    }
}
