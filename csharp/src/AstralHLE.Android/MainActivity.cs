// Port of MainActivity.kt: lock screen, home screen, settings window and launch animation.
using System;
using System.Threading;
using Android.Animation;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using AResource = Android.Resource;

namespace AstralHLE.Android;

/// <summary>Clips a view to rounded corners (used while the Settings window grows out of its icon).</summary>
public static class Round
{
    private sealed class RoundOutline : ViewOutlineProvider
    {
        private readonly float radius;
        public RoundOutline(float radius) { this.radius = radius; }
        public override void GetOutline(View view, Outline o) { o.SetRoundRect(0, 0, view.Width, view.Height, radius); }
    }

    public static void Set(View v, float radius)
    {
        v.OutlineProvider = new RoundOutline(radius);
        v.ClipToOutline = true; v.InvalidateOutline();
    }
    public static void Clear(View v) { v.ClipToOutline = false; v.OutlineProvider = ViewOutlineProvider.Background; }

    public static void set(View v, float radius) => Set(v, radius);
    public static void clear(View v) => Clear(v);
}

/// <summary>The game "opens out of" its icon: a squircle grows from the icon to the full screen and fades to black.</summary>
public class LaunchOverlay : View
{
    private readonly RectF icon;
    private readonly Bitmap bmp;
    private float e_ = 0f;
    public float e { get => e_; set { e_ = value; Invalidate(); } }
    private readonly float d;
    private readonly Paint p = new Paint(PaintFlags.AntiAlias);
    private readonly Paint bp = new Paint(PaintFlags.AntiAlias | PaintFlags.FilterBitmapFlag);

    public LaunchOverlay(Context ctx, RectF icon, Bitmap bmp) : base(ctx)
    {
        this.icon = icon; this.bmp = bmp;
        d = ctx.Resources.DisplayMetrics.Density;
    }

    protected override void OnDraw(Canvas c)
    {
        if (e <= 0.001f) return;
        var full = new RectF(0f, 0f, Width, Height);
        var r = new RectF(icon.Left + (full.Left - icon.Left) * e, icon.Top + (full.Top - icon.Top) * e,
                          icon.Right + (full.Right - icon.Right) * e, icon.Bottom + (full.Bottom - icon.Bottom) * e);
        var path = Glass.Squircle(r);
        c.Save(); c.ClipPath(path);
        p.Color = Color.Black; p.Alpha = (int)(255 * Math.Min(1f, e * 2.2f)); c.DrawRect(r, p);
        if (bmp != null)
        {
            int a = (int)(255 * (1f - Math.Min(1f, e * 1.6f)));
            if (a > 0) { bp.Alpha = a; c.DrawBitmap(bmp, null, r, bp); }
        }
        c.Restore();
    }
}

[Activity(Name = "com.astralhle.app.MainActivity", Exported = true, Theme = "@style/AppTheme",
          ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden,
          ScreenOrientation = ScreenOrientation.Portrait)]
[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLauncher })]
public class MainActivity : Activity
{
    private FrameLayout root;
    private HomeView home;
    private LockView @lock;
    private SettingsView settings = null;
    private LaunchOverlay overlay = null;
    private bool locked = true;
    private bool launching = false;
    private bool returningFromGame = false;
    private RectF lastIconRect = null;
    private Game lastGame = null;
    private const int reqIpa = 11;
    private readonly PathInterpolator smooth = new PathInterpolator(0.2f, 0f, 0f, 1f);
    private float dens => Resources.DisplayMetrics.Density;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Build.VERSION.SdkInt >= (BuildVersionCodes)28)
        {
            var attrs = Window.Attributes;
            attrs.LayoutInDisplayCutoutMode = WindowManagerLayoutParams.LayoutInDisplayCutoutModeShortEdges;
            Window.Attributes = attrs;
        }
        root = new FrameLayout(this); root.SetBackgroundColor(Color.Black); SetContentView(root);
        home = new HomeView(this); @lock = new LockView(this);
        root.AddView(home, new FrameLayout.LayoutParams(-1, -1));
        root.AddView(@lock, new FrameLayout.LayoutParams(-1, -1));
        home.listener = new HomeListener(this);
        @lock.listener = new LockListener(this);
        locked = Prefs.lockScreen(this);
        if (locked) { home.Visibility = ViewStates.Invisible; @lock.PlayIntro(); } else @lock.Visibility = ViewStates.Gone;
        Refresh();
        // After an update, read the saved icons once more (Cut the Rope 1.6 once showed a menu image).
        new Thread(() =>
        {
            if (Library.repairIcons(this)) RunOnUiThread(() => Refresh());
        }) { IsBackground = true }.Start();
    }

    protected override void OnResume()
    {
        base.OnResume(); HideSystemUi(); Refresh();
        if (returningFromGame)
        {
            returningFromGame = false;
            var ov = overlay; var rect = lastIconRect;
            if (ov != null && rect != null)
            {
                var anim = ValueAnimator.OfFloat(1f, 0f);
                anim.SetDuration(420); anim.SetInterpolator(smooth);
                anim.AddUpdateListener(new UpdateListener(a =>
                {
                    ov.e = Anim.F(a);
                    home.ScaleX = 0.94f + 0.06f * (1f - ov.e); home.ScaleY = home.ScaleX;
                    home.Alpha = 0.6f + 0.4f * (1f - ov.e);
                }));
                anim.AddListener(new EndListener(a =>
                {
                    root.RemoveView(ov); overlay = null; launching = false;
                    home.ScaleX = 1f; home.ScaleY = 1f; home.Alpha = 1f; Fx.Blur(home, 0f);
                }));
                anim.Start();
            }
        }
    }

    protected override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus) HideSystemUi();
    }

    private void HideSystemUi()
    {
#pragma warning disable CS0618
        Window.DecorView.SystemUiVisibility = (StatusBarVisibility)(
            SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation |
            SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky);
#pragma warning restore CS0618
    }

    private void Refresh() => home.SetData(Library.list(this), Library.find(this, Prefs.recentId(this)));

    // ---------------------------------------------------------------- lock <-> home
    private void Unlock()
    {
        if (!locked) return;
        locked = false;
        home.Visibility = ViewStates.Visible; home.PlayIntro();
        float a0 = home.Alpha; float s0 = home.ScaleX < 1f ? 1.07f : home.ScaleX;
        float lAlpha = @lock.Alpha; float lTy = @lock.TranslationY; float lSc = @lock.ScaleX;
        var anim = ValueAnimator.OfFloat(0f, 1f);
        anim.SetDuration(620); anim.SetInterpolator(smooth);
        anim.AddUpdateListener(new UpdateListener(a =>
        {
            float e = Anim.F(a);
            home.Alpha = a0 + (1f - a0) * Math.Min(1f, e * 1.4f); home.ScaleX = s0 + (1f - s0) * e; home.ScaleY = home.ScaleX;
            Fx.Blur(home, 26f * (1f - e));
            @lock.Alpha = lAlpha * (1f - Math.Min(1f, e * 1.6f)); @lock.TranslationY = lTy + (-@lock.Height * 0.30f - lTy) * e;
            @lock.ScaleX = lSc + (1.08f - lSc) * e; @lock.ScaleY = @lock.ScaleX;
            Fx.Blur(@lock, 28f * e);
        }));
        anim.AddListener(new EndListener(a =>
        {
            @lock.Visibility = ViewStates.Gone; @lock.ResetState(); Fx.Blur(@lock, 0f); Fx.Blur(home, 0f);
            home.Alpha = 1f; home.ScaleX = 1f; home.ScaleY = 1f;
        }));
        anim.Start();
    }

    private void LockNow()
    {
        if (locked || !Prefs.lockScreen(this)) return;
        locked = true;
        @lock.ResetState(); @lock.Visibility = ViewStates.Visible; @lock.Alpha = 0f; @lock.ScaleX = 0.96f; @lock.ScaleY = 0.96f; @lock.PlayIntro();
        var anim = ValueAnimator.OfFloat(0f, 1f);
        anim.SetDuration(460); anim.SetInterpolator(smooth);
        anim.AddUpdateListener(new UpdateListener(a =>
        {
            float e = Anim.F(a);
            @lock.Alpha = e; @lock.ScaleX = 0.96f + 0.04f * e; @lock.ScaleY = @lock.ScaleX;
            home.Alpha = 1f - e; home.ScaleX = 1f + 0.06f * e; home.ScaleY = home.ScaleX;
        }));
        anim.AddListener(new EndListener(a => { if (locked) home.Visibility = ViewStates.Invisible; }));
        anim.Start();
    }

    // ---------------------------------------------------------------- Settings window
    private void OpenSettings(RectF iconRect)
    {
        if (settings != null) return;
        var s = new SettingsView(this, () => CloseSettings());
        settings = s; root.AddView(s, new FrameLayout.LayoutParams(-1, -1));
        float w = root.Width; float s0 = iconRect.Width() / w;
        s.PivotX = iconRect.CenterX(); s.PivotY = iconRect.CenterY(); s.ScaleX = s0; s.ScaleY = s0; s.Alpha = 0f;
        AnimateSettings(s, iconRect, 0f, 1f, () => { Round.Clear(s); s.ScaleX = 1f; s.ScaleY = 1f; });
    }

    private void CloseSettings()
    {
        var s = settings;
        if (s == null) return;
        settings = null;
        var rect = home.SettingsRect();
        s.PivotX = rect.CenterX(); s.PivotY = rect.CenterY();
        AnimateSettings(s, rect, 1f, 0f, () => { root.RemoveView(s); Fx.Blur(home, 0f); home.ScaleX = 1f; home.ScaleY = 1f; home.Alpha = 1f; Refresh(); });
    }

    private void AnimateSettings(SettingsView s, RectF rect, float from, float to, Action end)
    {
        float w = root.Width; float s0 = rect.Width() / w; float corner = 16 * dens;
        var anim = ValueAnimator.OfFloat(from, to);
        anim.SetDuration(to > from ? 480 : 380); anim.SetInterpolator(smooth);
        anim.AddUpdateListener(new UpdateListener(a =>
        {
            float e = Anim.F(a);
            float sc = s0 + (1f - s0) * e;
            s.ScaleX = sc; s.ScaleY = sc; s.Alpha = Math.Min(1f, e * 3f);
            Round.Set(s, corner * (1f - e) / Math.Max(sc, 0.05f));
            home.ScaleX = 1f - 0.06f * e; home.ScaleY = home.ScaleX; Fx.Blur(home, 18f * e);
        }));
        anim.AddListener(new EndListener(a => end?.Invoke()));
        anim.Start();
    }

    // ---------------------------------------------------------------- games
    private void OpenGame(Game g, RectF iconRect)
    {
        if (launching) return;
        launching = true; lastIconRect = new RectF(iconRect); lastGame = g;
        Prefs.setStr(this, "recent", g.id);
        var bmp = g.hasIcon ? BitmapFactory.DecodeFile(Library.iconFile(this, g).Path) : null;
        var ov = new LaunchOverlay(this, iconRect, bmp); overlay = ov;
        root.AddView(ov, new FrameLayout.LayoutParams(-1, -1));
        var anim = ValueAnimator.OfFloat(0f, 1f);
        anim.SetDuration(420); anim.SetInterpolator(smooth);
        anim.AddUpdateListener(new UpdateListener(a =>
        {
            ov.e = Anim.F(a);
            home.ScaleX = 1f - 0.06f * ov.e; home.ScaleY = home.ScaleX; home.Alpha = 1f - 0.4f * ov.e;
        }));
        anim.AddListener(new EndListener(a =>
        {
            returningFromGame = true;
            StartActivity(new Intent(this, typeof(GameActivity)).PutExtra("id", g.id).PutExtra("name", g.name));
            OverridePendingTransition(0, 0);
        }));
        anim.Start();
    }

    private void ConfirmDelete(Game g)
    {
        new AlertDialog.Builder(this, AResource.Style.ThemeMaterialDialogAlert)
            .SetTitle("Delete \"" + g.name + "\"?")
            .SetMessage("The imported IPA file will be removed from AstralHLE.")
            .SetNegativeButton("Cancel", (EventHandler<DialogClickEventArgs>)null)
            .SetPositiveButton("Delete", (s, e) => { Library.remove(this, g); Refresh(); })
            .Show();
    }

    // ---------------------------------------------------------------- Add IPA
    private void PickIpa()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        StartActivityForResult(intent, reqIpa);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != reqIpa || resultCode != Result.Ok) return;
        var uri = data?.Data;
        if (uri == null) return;
        string fallback = "Game";
        var cursor = ContentResolver.Query(uri, null, null, null, null);
        if (cursor != null)
        {
            using (cursor)
            {
                int idx = cursor.GetColumnIndex("_display_name");
                if (idx >= 0 && cursor.MoveToFirst())
                {
                    string dn = cursor.GetString(idx);
                    if (!string.IsNullOrEmpty(dn)) fallback = dn.EndsWith(".ipa") ? dn.Substring(0, dn.Length - 4) : dn;
                }
            }
        }
        Toast.MakeText(this, "Importing...", ToastLength.Short).Show();
        new Thread(() =>
        {
            try
            {
                var g = Library.import(this, uri, fallback);
                RunOnUiThread(() => { Refresh(); Toast.MakeText(this, "Added " + g.name, ToastLength.Short).Show(); });
            }
            catch (Exception e)
            {
                string msg = string.IsNullOrEmpty(e.Message) ? "Could not import this file" : e.Message;
                RunOnUiThread(() => Toast.MakeText(this, msg, ToastLength.Long).Show());
            }
        }) { IsBackground = true }.Start();
    }

    public override void OnBackPressed()
    {
        if (settings != null) CloseSettings();
        else if (!locked && Prefs.lockScreen(this)) LockNow();
        else base.OnBackPressed();
    }

    private sealed class HomeListener : HomeView.Listener
    {
        private readonly MainActivity a;
        public HomeListener(MainActivity a) { this.a = a; }
        public void OnOpenGame(Game g, RectF iconRect) => a.OpenGame(g, iconRect);
        public void OnAddIpa() => a.PickIpa();
        public void OnOpenSettings(RectF iconRect) => a.OpenSettings(iconRect);
        public void OnDeleteRequest(Game g) => a.ConfirmDelete(g);
    }

    private sealed class LockListener : LockView.Listener
    {
        private readonly MainActivity a;
        public LockListener(MainActivity a) { this.a = a; }
        public void OnDrag(float p)
        {
            if (p > 0.001f)
            {
                a.home.Visibility = ViewStates.Visible; a.home.Alpha = 0.95f * p;
                a.home.ScaleX = 1.07f - 0.07f * p; a.home.ScaleY = a.home.ScaleX;
            }
            else if (a.locked) a.home.Visibility = ViewStates.Invisible;
        }
        public void OnUnlock(float p) => a.Unlock();
        public void OnCancel() { if (a.locked) a.home.Visibility = ViewStates.Invisible; }
    }
}
