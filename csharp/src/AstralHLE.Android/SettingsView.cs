// AstralHLE (C#): settings screen with liquid glass panels.
// Port of app/src/main/java/com/astralhle/app/SettingsView.kt.
using System;
using System.Collections.Generic;
using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;
using Path = Android.Graphics.Path;

namespace AstralHLE.Android;

public sealed class SettingsView : FrameLayout
{
    private readonly float d;
    private readonly int accent;
    private readonly LinearLayout content;
    private readonly ScrollView scroll;
    private readonly View wall;
    private readonly Action onClose;

    public SettingsView(Context ctx, Action onClose) : base(ctx)
    {
        this.onClose = onClose;
        d = ctx.Resources.DisplayMetrics.Density;
        accent = Color.Rgb(130, 195, 255);
        content = new LinearLayout(ctx);
        content.Orientation = Orientation.Vertical;
        scroll = new ScrollView(ctx);

        wall = new WallView(ctx);

        AddView(wall, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        content.SetPadding((int)(16 * d), (int)(104 * d), (int)(16 * d), (int)(46 * d));
        scroll.AddView(content, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        scroll.VerticalScrollBarEnabled = false;
        AddView(scroll, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        // soft fade behind the title so the content scrolls out smoothly
        AddView(new FadeView(ctx), new LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(118 * d)));
        TextView title = new TextView(ctx);
        title.Text = "Settings";
        title.SetTextColor(Color.White);
        title.TextSize = 18f;
        title.Typeface = Typeface.Create("sans-serif-medium", TypefaceStyle.Normal);
        title.Gravity = GravityFlags.Center;
        LayoutParams tlp = new LayoutParams(ViewGroup.LayoutParams.MatchParent, (int)(44 * d));
        tlp.TopMargin = (int)(34 * d);
        AddView(title, tlp);
        LayoutParams blp = new LayoutParams((int)(44 * d), (int)(44 * d));
        blp.TopMargin = (int)(34 * d);
        blp.LeftMargin = (int)(16 * d);
        AddView(new BackButton(ctx, this), blp);
        Build();
    }

    // ---------------------------------------------------------------- nested views
    private sealed class WallView : View
    {
        private readonly Paint p = new Paint(PaintFlags.FilterBitmap);
        private readonly Paint dim = new Paint();
        public WallView(Context ctx) : base(ctx)
        {
            dim.Color = Color.Argb(96, 0, 0, 14);
        }
        protected override void OnDraw(Canvas c)
        {
            c.DrawBitmap(Wallpaper.Cover(Context, Width, Height), 0f, 0f, p);
            c.DrawRect(0f, 0f, Width, Height, dim);
        }
    }

    private sealed class FadeView : View
    {
        public FadeView(Context ctx) : base(ctx) { }
        protected override void OnDraw(Canvas c)
        {
            Paint p = new Paint();
            p.SetShader(new LinearGradient(0f, 0f, 0f, Height, Color.Argb(225, 4, 4, 14), Color.Argb(0, 4, 4, 14), Shader.TileMode.Clamp));
            c.DrawRect(0f, 0f, Width, Height, p);
        }
    }

    private sealed class GlassCard : LinearLayout
    {
        private readonly SettingsView owner;
        public GlassCard(Context ctx, SettingsView owner) : base(ctx)
        {
            this.owner = owner;
            Orientation = Orientation.Vertical;
            SetWillNotDraw(false);
        }
        protected override void OnDraw(Canvas c)
        {
            Glass.Panel(c, this, new RectF(0f, 0f, Width, Height), 26 * owner.d, 38);
        }
    }

    private sealed class BackButton : View
    {
        private readonly SettingsView owner;
        private readonly Paint p = new Paint(PaintFlags.AntiAlias);
        public BackButton(Context ctx, SettingsView owner) : base(ctx)
        {
            this.owner = owner;
            p.Color = Color.White;
            p.SetStyle(Paint.Style.Stroke);
            p.StrokeWidth = 2.4f * owner.d;
            p.StrokeCap = Paint.Cap.Round;
            p.StrokeJoin = Paint.Join.Round;
        }
        protected override void OnDraw(Canvas c)
        {
            RectF r = new RectF(0f, 0f, Width, Height);
            Glass.Panel(c, this, r, Width / 2f, 44);
            float cx = Width / 2f, cy = Height / 2f;
            Path path = new Path();
            path.MoveTo(cx + 3 * owner.d, cy - 8 * owner.d);
            path.LineTo(cx - 4 * owner.d, cy);
            path.LineTo(cx + 3 * owner.d, cy + 8 * owner.d);
            c.DrawPath(path, p);
        }
        public override bool OnTouchEvent(MotionEvent e)
        {
            if (e.ActionMasked == MotionEventActions.Up) { PerformClick(); owner.onClose?.Invoke(); }
            return true;
        }
    }

    private sealed class Segmented : View
    {
        private readonly SettingsView owner;
        private readonly List<string> options;
        private int selected;
        private readonly Action<int> onSelect;
        private readonly Paint bgP = new Paint(PaintFlags.AntiAlias);
        private readonly Paint line = new Paint(PaintFlags.AntiAlias);
        private readonly Paint text = new Paint(PaintFlags.AntiAlias);

        public Segmented(Context ctx, SettingsView owner, List<string> options, int selected, Action<int> onSelect) : base(ctx)
        {
            this.owner = owner;
            this.options = options;
            this.selected = selected;
            this.onSelect = onSelect;
            line.SetStyle(Paint.Style.Stroke);
            line.StrokeWidth = 1f * owner.d;
            text.Color = Color.White;
            text.TextAlign = Paint.Align.Center;
            text.TextSize = 13f * ctx.Resources.DisplayMetrics.ScaledDensity;
        }

        protected override void OnMeasure(int widthMeasureSpec, int heightMeasureSpec)
        {
            SetMeasuredDimension(MeasureSpec.GetSize(widthMeasureSpec), (int)(40 * owner.d));
        }

        protected override void OnDraw(Canvas c)
        {
            RectF r = new RectF(0f, 0f, Width, Height);
            bgP.Color = Color.Argb(70, 0, 0, 0);
            c.DrawRoundRect(r, Height / 2f, Height / 2f, bgP);
            line.Color = Color.Argb(70, 255, 255, 255);
            c.DrawRoundRect(r, Height / 2f, Height / 2f, line);
            float sw = Width / (float)options.Count;
            RectF s = new RectF(sw * selected + 3 * owner.d, 3 * owner.d, sw * (selected + 1) - 3 * owner.d, Height - 3 * owner.d);
            bgP.Color = Color.Argb(95, 255, 255, 255);
            c.DrawRoundRect(s, s.Height() / 2f, s.Height() / 2f, bgP);
            line.Color = Color.Argb(150, 255, 255, 255);
            c.DrawRoundRect(s, s.Height() / 2f, s.Height() / 2f, line);
            for (int i = 0; i < options.Count; i++)
                c.DrawText(options[i], sw * (i + 0.5f), Height / 2f + 4.5f * owner.d, text);
        }

        public override bool OnTouchEvent(MotionEvent e)
        {
            if (e.ActionMasked == MotionEventActions.Up)
            {
                int i = Math.Clamp((int)(e.GetX() / (Width / (float)options.Count)), 0, options.Count - 1);
                if (i != selected) { selected = i; Invalidate(); onSelect(i); }
                PerformClick();
            }
            return true;
        }
    }

    private sealed class SingleChoiceListener : Java.Lang.Object, IDialogInterfaceOnClickListener
    {
        private readonly SettingsView owner;
        private readonly Action<int> onPick;
        public SingleChoiceListener(SettingsView owner, Action<int> onPick) { this.owner = owner; this.onPick = onPick; }
        public void OnClick(IDialogInterface dialog, int which)
        {
            onPick(which);
            (dialog as AlertDialog)?.Dismiss();
            owner.Build();
        }
    }

    private sealed class DateListener : Java.Lang.Object, DatePickerDialog.IOnDateSetListener
    {
        private readonly SettingsView owner;
        private readonly Context ctx;
        private readonly int theme;
        private readonly Java.Util.Calendar cal;
        public DateListener(SettingsView owner, Context ctx, int theme, Java.Util.Calendar cal)
        {
            this.owner = owner; this.ctx = ctx; this.theme = theme; this.cal = cal;
        }
        public void OnDateSet(DatePicker view, int year, int month, int dayOfMonth)
        {
            TimePickerDialog tp = new TimePickerDialog(ctx, theme, new TimeListener(owner, ctx, year, month, dayOfMonth),
                cal.Get(Java.Util.CalendarField.HourOfDay), cal.Get(Java.Util.CalendarField.Minute), Clock.Is24(ctx));
            tp.Show();
        }
    }

    private sealed class TimeListener : Java.Lang.Object, TimePickerDialog.IOnTimeSetListener
    {
        private readonly SettingsView owner;
        private readonly Context ctx;
        private readonly int year, month, day;
        public TimeListener(SettingsView owner, Context ctx, int year, int month, int day)
        {
            this.owner = owner; this.ctx = ctx; this.year = year; this.month = month; this.day = day;
        }
        public void OnTimeSet(TimePicker view, int hourOfDay, int minute)
        {
            Java.Util.Calendar chosen = Java.Util.Calendar.Instance;
            chosen.Set(year, month, day, hourOfDay, minute, 0);
            Prefs.SetLong(ctx, "timeOffset", chosen.TimeInMillis - Java.Lang.JavaSystem.CurrentTimeMillis());
            owner.Build();
        }
    }

    // ---------------------------------------------------------------- row helpers
    private void Header(string t)
    {
        TextView tv = new TextView(Context);
        tv.Text = t;
        tv.SetTextColor(Color.Argb(160, 255, 255, 255));
        tv.TextSize = 12.5f;
        tv.LetterSpacing = 0.06f;
        tv.SetPadding((int)(10 * d), (int)(22 * d), 0, (int)(8 * d));
        content.AddView(tv);
    }

    private void Footnote(string t)
    {
        TextView tv = new TextView(Context);
        tv.Text = t;
        tv.SetTextColor(Color.Argb(130, 255, 255, 255));
        tv.TextSize = 12f;
        tv.SetPadding((int)(10 * d), (int)(8 * d), (int)(10 * d), 0);
        content.AddView(tv);
    }

    private void Card(List<View> rows)
    {
        GlassCard card = new GlassCard(Context, this);
        for (int i = 0; i < rows.Count; i++)
        {
            card.AddView(rows[i], new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            if (i < rows.Count - 1)
            {
                View sep = new View(Context);
                sep.SetBackgroundColor(Color.Argb(34, 255, 255, 255));
                LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 1);
                lp.LeftMargin = (int)(16 * d);
                card.AddView(sep, lp);
            }
        }
        content.AddView(card, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
    }

    private View BaseRow(string title, string sub, View right, Action click, bool dimmed = false)
    {
        LinearLayout row = new LinearLayout(Context);
        row.Orientation = Orientation.Horizontal;
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding((int)(16 * d), (int)(13 * d), (int)(16 * d), (int)(13 * d));
        LinearLayout col = new LinearLayout(Context);
        col.Orientation = Orientation.Vertical;
        TextView tv = new TextView(Context);
        tv.Text = title;
        tv.TextSize = 16f;
        tv.SetTextColor(dimmed ? Color.Argb(110, 255, 255, 255) : Color.White);
        col.AddView(tv);
        if (sub != null)
        {
            TextView st = new TextView(Context);
            st.Text = sub;
            st.TextSize = 12f;
            st.SetTextColor(Color.Argb(150, 255, 255, 255));
            col.AddView(st);
        }
        row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        if (right != null) row.AddView(right);
        if (click != null) row.Click += (s, e) => click();
        return row;
    }

    private View SwitchRow(string title, string key, bool def, bool rebuild = false)
    {
        Switch sw = new Switch(Context);
        sw.Checked = Prefs.GetBool(Context, key, def);
        int[][] states = new int[][] { new int[] { global::Android.Resource.Attribute.StateChecked }, new int[0] };
        sw.TrackTintList = new ColorStateList(states, new int[] { Color.Rgb(52, 199, 89), Color.Argb(90, 255, 255, 255) });
        sw.ThumbTintList = ColorStateList.ValueOf(Color.White);
        sw.CheckedChange += (s, e) =>
        {
            Prefs.SetBool(Context, key, e.IsChecked);
            if (rebuild) Build();
        };
        return BaseRow(title, null, sw, null);
    }

    private View SegRow(string title, List<string> options, int selected, Action<int> onSelect)
    {
        LinearLayout box = new LinearLayout(Context);
        box.Orientation = Orientation.Vertical;
        box.SetPadding((int)(16 * d), (int)(13 * d), (int)(16 * d), (int)(14 * d));
        TextView tv = new TextView(Context);
        tv.Text = title;
        tv.TextSize = 16f;
        tv.SetTextColor(Color.White);
        box.AddView(tv);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
        lp.TopMargin = (int)(10 * d);
        box.AddView(new Segmented(Context, this, options, selected, onSelect), lp);
        return box;
    }

    private View ValueRow(string title, string value, Action click)
    {
        TextView tv = new TextView(Context);
        tv.Text = value + "  \u25be";
        tv.TextSize = 15f;
        tv.SetTextColor(new Color(accent));
        return BaseRow(title, null, tv, click);
    }

    private void Choose(string title, List<string> items, int selected, Action<int> onPick)
    {
        AlertDialog.Builder builder = new AlertDialog.Builder(Context, global::Android.Resource.Style.ThemeMaterialDialogAlert);
        builder.SetTitle(title);
        builder.SetSingleChoiceItems(items.ToArray(), selected, new SingleChoiceListener(this, onPick));
        builder.SetNegativeButton("Cancel", (EventHandler<DialogClickEventArgs>)null);
        builder.Show();
    }

    // ---------------------------------------------------------------- screen content
    public void Build()
    {
        int keep = scroll.ScrollY;
        content.RemoveAllViews();
        Context c = Context;
        Header("DISPLAY");
        Card(new List<View>
        {
            SegRow("Display mode", new List<string> { "Minimal", "Full" }, Prefs.DisplayFull(c) ? 1 : 0, it => Prefs.SetBool(c, "displayFull", it == 1)),
            SwitchRow("FPS counter", "fps", false),
            SegRow("FPS counter corner", new List<string> { "Top left", "Top right", "Bottom right", "Bottom left" }, Prefs.FpsCorner(c), it => Prefs.SetInt(c, "fpsCorner", it)),
            SwitchRow("Lock screen", "lockScreen", true)
        });
        Footnote("Minimal keeps the original iPhone screen shape. Full fills the phone screen. Display mode and the FPS counter apply the next time you start a game.");

        Header("EMULATION");
        int cap = Prefs.FpsCap(c);
        int capIndex = cap <= 30 ? 0 : (cap < 120 ? 1 : 2);
        Card(new List<View>
        {
            SegRow("Speed", new List<string> { "30 fps", "60 fps", "120 fps" }, capIndex, it => Prefs.SetInt(c, "fpsCap", new int[] { 30, 60, 120 }[it])),
            SwitchRow("Force run", "forceRun", true)
        });
        Footnote("Speed is how many frames a second the emulator draws. 60 matches the original iPhone games. 30 uses less power. 120 is smoother on a fast phone. A game keeps its own speed at all three values. Force run keeps the game running when it calls a function the core does not have yet; that call returns nil and the report lists it.");

        Header("DEVICE");
        Card(new List<View>
        {
            ValueRow("Device model", Options.DeviceNames[Prefs.DeviceIndex(c)], () => Choose("Device model", Options.DeviceNames, Prefs.DeviceIndex(c), it => Prefs.SetInt(c, "device", it)))
        });
        Footnote("The game sees this model name when it asks the system what phone it is running on.");

        Header("TIME & DATE");
        bool auto = Prefs.GetBool(c, "timeAuto", true);
        TextView dateValue = new TextView(c);
        dateValue.Text = Clock.FullText(c);
        dateValue.TextSize = 14f;
        dateValue.SetTextColor(new Color(auto ? Color.Argb(110, 255, 255, 255) : accent));
        Card(new List<View>
        {
            SwitchRow("Set automatically", "timeAuto", true, true),
            SegRow("Time format", new List<string> { "12-hour", "24-hour" }, Clock.Is24(c) ? 1 : 0, it => Prefs.SetBool(c, "time24", it == 1)),
            BaseRow("Set date & time", null, dateValue, () => PickDateTime(auto), auto)
        });
        Footnote("This changes the clock on the AstralHLE home screen and lock screen. It does not change your phone's clock.");

        TextView brand = new TextView(c);
        brand.Text = "AstralHLE";
        brand.SetTextColor(Color.Argb(210, 255, 255, 255));
        brand.TextSize = 15f;
        brand.Typeface = Typeface.Create("sans-serif-medium", TypefaceStyle.Normal);
        brand.Gravity = GravityFlags.Center;
        brand.SetPadding(0, (int)(34 * d), 0, (int)(2 * d));
        content.AddView(brand, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        TextView copyright = new TextView(c);
        copyright.Text = "\u00a9 Copyright reserved by 7.0Transformers Editz";
        copyright.SetTextColor(Color.Argb(130, 255, 255, 255));
        copyright.TextSize = 11f;
        copyright.Gravity = GravityFlags.Center;
        content.AddView(copyright, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        scroll.Post(new UiRunnable(() => scroll.ScrollTo(0, keep)));
    }

    private void PickDateTime(bool auto)
    {
        Context c = Context;
        if (auto)
        {
            Toast.MakeText(c, "Turn off Set automatically first", ToastLength.Short).Show();
            return;
        }
        Java.Util.Calendar cal = Java.Util.Calendar.Instance;
        cal.TimeInMillis = Clock.Now(c);
        int theme = global::Android.Resource.Style.ThemeMaterialDialogAlert;
        DatePickerDialog dp = new DatePickerDialog(c, theme, new DateListener(this, c, theme, cal),
            cal.Get(Java.Util.CalendarField.Year), cal.Get(Java.Util.CalendarField.Month), cal.Get(Java.Util.CalendarField.DayOfMonth));
        dp.Show();
    }
}
