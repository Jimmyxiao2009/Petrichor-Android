using Android.Animation;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Widget;
using Microsoft.Maui.Platform;
using Paint = Android.Graphics.Paint;

namespace Petrichor.Mobile.UI;

internal sealed class MusicThumbDrawable(SeekBar owner, MusicSlider slider) : Drawable
{
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private float from = MusicSlider.HandleWidth;
    private float target = MusicSlider.HandleWidth;
    private long changedAt;
    private int alpha = 255;
    private float Density => owner.Resources!.DisplayMetrics!.Density;
    public override int IntrinsicWidth => (int)Math.Round(MusicSlider.HandleWidth * Density);
    public override int IntrinsicHeight => (int)Math.Round(MusicSlider.HandleHeight * Density);
    public override bool IsStateful => true;
    public override int Opacity => (int)Format.Translucent;

    public float WidthPixels
    {
        get
        {
            var desired = owner.Enabled && (owner.Pressed || owner.HasFocus) ? 2f : MusicSlider.HandleWidth;
            var now = SystemClock.UptimeMillis();
            float WidthAtTime()
            {
                var remaining = 1 - Math.Clamp((now - changedAt) / 140f, 0, 1);
                return target + (from - target) * remaining * remaining * remaining;
            }
            if (desired != target)
            {
                from = WidthAtTime();
                target = desired;
                changedAt = now;
            }
            return (ValueAnimator.AreAnimatorsEnabled() ? WidthAtTime() : target) * Density;
        }
    }

    protected override bool OnStateChange(int[]? state) { InvalidateSelf(); return true; }

    public override void Draw(Canvas canvas)
    {
        var width = WidthPixels;
        var x = Bounds.ExactCenterX();
        var y = Bounds.ExactCenterY();
        paint.Color = (owner.Enabled ? slider.ThumbColor ?? Ui.Color("Primary") : Ui.Color("OnSurface")).ToPlatform();
        paint.Alpha = owner.Enabled ? alpha : (int)(alpha * .38f);
        canvas.DrawRoundRect(x - width / 2, y - IntrinsicHeight / 2f,
            x + width / 2, y + IntrinsicHeight / 2f, width / 2, width / 2, paint);
        if (owner.IsShown && Math.Abs(width / Density - target) > .01f) owner.PostInvalidateOnAnimation();
    }

    public override void SetAlpha(int value) { alpha = value; InvalidateSelf(); }
    public override void SetColorFilter(ColorFilter? filter) { paint.SetColorFilter(filter); InvalidateSelf(); }

    protected override void Dispose(bool disposing)
    {
        if (disposing) paint.Dispose();
        base.Dispose(disposing);
    }
}
