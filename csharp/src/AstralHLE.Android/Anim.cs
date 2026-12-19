// Small helpers for the Android animation callbacks (Kotlin lambdas in the original).
using System;
using Android.Animation;

namespace AstralHLE.Android;

internal static class Anim
{
    public static float F(ValueAnimator a) => ((Java.Lang.Float)a.AnimatedValue).FloatValue();
}

internal sealed class UpdateListener : Java.Lang.Object, ValueAnimator.IAnimatorUpdateListener
{
    private readonly Action<ValueAnimator> f;
    public UpdateListener(Action<ValueAnimator> f) { this.f = f; }
    public void OnAnimationUpdate(ValueAnimator animation) { f?.Invoke(animation); }
}

internal sealed class EndListener : AnimatorListenerAdapter
{
    private readonly Action<Animator> end;
    private readonly Action<Animator> cancel;
    public EndListener(Action<Animator> end, Action<Animator> cancel = null) { this.end = end; this.cancel = cancel; }
    public override void OnAnimationEnd(Animator animation) { end?.Invoke(animation); }
    public override void OnAnimationCancel(Animator animation) { cancel?.Invoke(animation); }
}

internal sealed class ActionRunnable : Java.Lang.Object, Java.Lang.IRunnable
{
    private readonly Action action;
    public ActionRunnable(Action action) { this.action = action; }
    public void Run() { action?.Invoke(); }
}
