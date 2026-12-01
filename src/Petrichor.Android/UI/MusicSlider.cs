using Android.Views;
using Android.Widget;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using Petrichor.Mobile.Services;
namespace Petrichor.Mobile.UI;

internal sealed class MusicSlider : Slider
{
    internal const double TouchHeight = 48;
    internal const float HandleWidth = 4, HandleHeight = 44;
    internal static readonly BindableProperty StopColorProperty = BindableProperty.Create(
        nameof(StopColor), typeof(Color), typeof(MusicSlider));

    public bool GestureCancelled {get;internal set;}
    public bool WaitingForSeek {get;set;}
    public bool TouchActive {get;internal set;}
    internal Color? StopColor => (Color?)GetValue(StopColorProperty);

    internal double HandleCenter => Handler?.PlatformView is SeekBar { Thumb: { } thumb } native
        ? (native.PaddingLeft + thumb.Bounds.ExactCenterX() - native.ThumbOffset) / native.Resources!.DisplayMetrics!.Density
        : Width / 2;
}

internal sealed class MusicSliderHandler : SliderHandler
{
    private static readonly IPropertyMapper<ISlider, ISliderHandler> MusicMapper = new PropertyMapper<ISlider, ISliderHandler>(SliderHandler.Mapper)
    {
        [nameof(ISlider.MinimumTrackColor)] = InvalidateAppearance,
        [nameof(ISlider.MaximumTrackColor)] = InvalidateAppearance,
        [nameof(ISlider.ThumbColor)] = InvalidateAppearance,
        [nameof(MusicSlider.StopColor)] = InvalidateAppearance
    };

    public MusicSliderHandler() : base(MusicMapper) { }

    private static void InvalidateAppearance(ISliderHandler handler, ISlider slider) => handler.PlatformView?.Invalidate();

    protected override SeekBar CreatePlatformView()
    {
        var slider = (MusicSlider)VirtualView;
        var native = new MusicSeekBar(Context, slider)
        {
            DuplicateParentStateEnabled = false,
            Max = (int)SliderExtensions.PlatformMaxValue,
            SplitTrack = false,
            Background = null,
            ProgressTintList = null,
            ProgressBackgroundTintList = null,
            ThumbTintList = null
        };
        var density = native.Resources!.DisplayMetrics!.Density;
        var edgePadding = (int)Math.Round(12 * density);
        native.SetPadding(edgePadding, 0, edgePadding, 0);
        native.SetMinimumHeight((int)Math.Round(MusicSlider.TouchHeight * density));
        native.ProgressDrawable = new WaveTrackDrawable(native, slider);
        var thumb = new MusicThumbDrawable(native, slider);
        native.SetThumb(thumb);
        native.ThumbOffset = thumb.IntrinsicWidth / 2;
        return native;
    }

    private sealed class MusicSeekBar(global::Android.Content.Context context,MusicSlider slider):SeekBar(context)
    {
        private float downX,downY;
        private bool horizontal,consume;
        public override bool OnTouchEvent(MotionEvent? e)
        {
            if(e==null)return false;
            if(!Enabled)return base.OnTouchEvent(e);
            if(e.ActionMasked==MotionEventActions.Down){downX=e.GetX();downY=e.GetY();horizontal=false;consume=false;slider.GestureCancelled=false;slider.TouchActive=true;Parent?.RequestDisallowInterceptTouchEvent(true);}
            if(consume){if(e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel){slider.TouchActive=false;Parent?.RequestDisallowInterceptTouchEvent(false);}return true;}
            var dx=e.GetX()-downX;var dy=e.GetY()-downY;var slop=ViewConfiguration.Get(Context!)!.ScaledTouchSlop;
            if(e.ActionMasked==MotionEventActions.PointerDown||e.ActionMasked==MotionEventActions.Move&&!horizontal&&Math.Abs(dy)>slop&&Math.Abs(dy)>Math.Abs(dx)*1.25f){
                slider.GestureCancelled=true;consume=true;using var cancel=MotionEvent.Obtain(e)!;cancel.Action=MotionEventActions.Cancel;base.OnTouchEvent(cancel);Pressed=false;Invalidate();return true;
            }
            if(e.ActionMasked==MotionEventActions.Move&&Math.Abs(dx)>slop)horizontal=true;
            if(e.ActionMasked==MotionEventActions.Cancel)slider.GestureCancelled=true;
            var handled=base.OnTouchEvent(e);
            if(e.ActionMasked is MotionEventActions.Up or MotionEventActions.Cancel){slider.TouchActive=false;Parent?.RequestDisallowInterceptTouchEvent(false);}
            return handled;
        }
        protected override void OnDraw(global::Android.Graphics.Canvas canvas)
        {
            // Keep playback movement native; do not measure MAUI layouts every frame.
            var playback=AppServices.Playback;
            if(!slider.TouchActive&&!slider.WaitingForSeek&&playback.AnimateProgress&&playback.DisplayDurationMs>0)
                Progress=(int)(Math.Clamp(playback.DisplayPositionMs/playback.DisplayDurationMs,0,1)*Max);
            base.OnDraw(canvas);
        }
        public override bool OnKeyDown(global::Android.Views.Keycode keyCode,KeyEvent? e)
        {
            var duration=AppServices.Playback.Duration.TotalMilliseconds;
            if(duration>0)KeyProgressIncrement=Math.Max(1,(int)(Max*1000d/duration));
            return base.OnKeyDown(keyCode,e);
        }
        protected override void OnDetachedFromWindow(){slider.GestureCancelled=true;slider.TouchActive=false;Parent?.RequestDisallowInterceptTouchEvent(false);base.OnDetachedFromWindow();}
    }
}
