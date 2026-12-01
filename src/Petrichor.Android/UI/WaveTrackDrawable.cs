using Android.Animation;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using Microsoft.Maui.Platform;
using Paint = Android.Graphics.Paint;
using Path = Android.Graphics.Path;
using Petrichor.Mobile.Services;

namespace Petrichor.Mobile.UI;

// The native SeekBar owns the handle, gesture tracking and accessibility range.
internal sealed class WaveTrackDrawable(SeekBar owner, MusicSlider slider) : Drawable
{
    private const float Thickness = 4, HandleGap = 6, WaveAmplitude = 3, Wavelength = 40, WaveSpeed = 20;
    private const float StopRadius = 2;
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private readonly Path path = new();
    private float phase;
    private float waveAmount;
    private long lastFrame;
    private int alpha = 255;

    public override int Opacity => (int)Format.Translucent;
    public override void SetAlpha(int value) { alpha = value; InvalidateSelf(); }
    public override void SetColorFilter(ColorFilter? filter) { paint.SetColorFilter(filter); InvalidateSelf(); }
    protected override bool OnLevelChange(int level) { InvalidateSelf(); return true; }

    public override void Draw(Canvas canvas)
    {
        var bounds = Bounds;
        var width = bounds.Width();
        if (width <= 0) return;

        var density = owner.Resources!.DisplayMetrics!.Density;
        var halfThickness = Thickness * density / 2;
        var center = bounds.ExactCenterY();
        var fraction = Math.Clamp((owner.Progress - owner.Min) / (float)Math.Max(1, owner.Max - owner.Min), 0, 1);
        // SeekBar already mirrors the drawable canvas in RTL.
        var handleX = bounds.Left + width * fraction;
        var halfHandle = owner.Thumb is MusicThumbDrawable handle ? handle.WidthPixels / 2 : MusicSlider.HandleWidth * density / 2;
        var gap = halfHandle + HandleGap * density;
        var inactiveStart = handleX + gap;
        var activeEnd = handleX - gap;

        var playback = AppServices.Playback;
        var visible = playback.IsUiActive && owner.IsShown && owner.WindowVisibility == ViewStates.Visible;
        var moving = visible && owner.Enabled && playback.AnimateProgress && !owner.Pressed && !slider.TouchActive;
        var motionEnabled = ValueAnimator.AreAnimatorsEnabled();
        var now = SystemClock.UptimeMillis();
        var seconds = lastFrame == 0 ? 0 : Math.Clamp((now - lastFrame) / 1000f, 0, .05f);
        lastFrame = now;
        var target = moving ? 1f : 0f;
        waveAmount = motionEnabled ? waveAmount + Math.Clamp(target - waveAmount, -seconds * 5, seconds * 5) : target;
        var wavelength = Wavelength * density;
        if (moving && motionEnabled) phase = (phase + seconds * WaveSpeed * density) % wavelength;

        var disabledColor = Ui.Color("OnSurface");
        paint.SetStyle(Paint.Style.Fill);
        paint.Color = (owner.Enabled ? slider.MaximumTrackColor ?? Ui.Color("SecondaryContainer") : disabledColor).ToPlatform();
        paint.Alpha = owner.Enabled ? alpha : (int)(alpha * .12f);
        DrawRail(canvas, inactiveStart, bounds.Right, center, halfThickness);

        paint.Color = (owner.Enabled ? slider.MinimumTrackColor ?? Ui.Color("Primary") : disabledColor).ToPlatform();
        paint.Alpha = owner.Enabled ? alpha : (int)(alpha * .38f);
        if (waveAmount > 0 && activeEnd - bounds.Left > 2 * halfThickness)
            DrawWave(canvas, bounds.Left, activeEnd, center, halfThickness, wavelength, density);
        else
            DrawRail(canvas, bounds.Left, activeEnd, center, halfThickness);

        // Keep the stop marker inside the unplayed rail, clear of the handle gap.
        var stopRadius = StopRadius * density;
        var stopX = bounds.Right - stopRadius - density;
        if (stopX - stopRadius >= inactiveStart)
        {
            paint.SetStyle(Paint.Style.Fill);
            paint.Color = (owner.Enabled ? slider.StopColor ?? Ui.Color("OnSecondaryContainer") : disabledColor).ToPlatform();
            paint.Alpha = owner.Enabled ? alpha : (int)(alpha * .38f);
            canvas.DrawCircle(stopX, center, stopRadius, paint);
        }

        if (visible && motionEnabled && (moving || waveAmount != target))
            owner.PostInvalidateOnAnimation();
    }

    private void DrawRail(Canvas canvas, float start, float end, float center, float halfThickness)
    {
        if (end <= start) return;
        var radius = Math.Min(halfThickness, (end - start) / 2);
        canvas.DrawRoundRect(start, center - halfThickness, end, center + halfThickness, radius, radius, paint);
    }

    private void DrawWave(Canvas canvas, float start, float end, float center, float halfThickness, float wavelength, float density)
    {
        // Use endpoints inset by the stroke radius, keeping the caps in the rail bounds.
        start += halfThickness;
        end -= halfThickness;
        var amplitude = WaveAmplitude * density * waveAmount;
        var taper = wavelength / 2;
        path.Rewind();
        path.MoveTo(start, center);
        var step = Math.Max(1, density);
        for (var x = start + step; x < end; x += step)
        {
            var envelope = Math.Clamp(Math.Min(x - start, end - x) / taper, 0, 1);
            envelope = envelope * envelope * (3 - 2 * envelope);
            var angle = MathF.Tau * (x - start - phase) / wavelength;
            path.LineTo(x, center + MathF.Sin(angle) * amplitude * envelope);
        }
        path.LineTo(end, center);
        paint.SetStyle(Paint.Style.Stroke);
        paint.StrokeCap = Paint.Cap.Round;
        paint.StrokeJoin = Paint.Join.Round;
        paint.StrokeWidth = 2 * halfThickness;
        canvas.DrawPath(path, paint);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { paint.Dispose(); path.Dispose(); }
        base.Dispose(disposing);
    }
}
