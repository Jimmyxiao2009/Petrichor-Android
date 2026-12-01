using AndroidX.Core.View;

namespace Petrichor.Mobile.UI;

// Edge-to-edge Android 15 can keep the MAUI page at full window height even
// with adjustResize. Inset only the portion actually covered by the keyboard.
// While the keyboard is open the navigation bar and mini player step aside.
internal sealed class KeyboardAvoidance(ContentPage page,View body)
{
    private global::Android.Views.View? decor;
    private double bottom;
    public void Attach()
    {
        Detach();decor=MainActivity.Instance?.Window?.DecorView;
        if(decor?.ViewTreeObserver is{} observer)observer.GlobalLayout+=Layout;
    }
    public void Detach()
    {
        if(decor?.ViewTreeObserver is{IsAlive:true} observer)observer.GlobalLayout-=Layout;
        decor=null;bottom=0;body.Margin=new Thickness(0);NavigationBar.SetImeVisible(false);
    }
    private void Layout(object? sender,EventArgs e)
    {
        if(decor==null||page.Content?.Handler?.PlatformView is not global::Android.Views.View root)return;
        using var visible=new global::Android.Graphics.Rect();decor.GetWindowVisibleDisplayFrame(visible);
        var density=decor.Resources!.DisplayMetrics!.Density;
        var location=new int[2];
        decor.GetLocationOnScreen(location);
        var windowBottom=location[1]+decor.Height;
        var insets=ViewCompat.GetRootWindowInsets(decor);
        var imeVisible=insets?.IsVisible(WindowInsetsCompat.Type.Ime())==true||
            (visible.Bottom>visible.Top&&windowBottom-visible.Bottom>120*density);
        NavigationBar.SetImeVisible(imeVisible);

        var next=0d;
        if(imeVisible&&visible.Bottom>visible.Top)
        {
            root.GetLocationOnScreen(location);
            // Measuring the page can be in progress during GlobalLayout. Never feed
            // that transient size back into the layout as additional keyboard padding.
            var pageBottom=Math.Min(location[1]+root.Height,windowBottom);
            var navigation=insets?.GetInsets(WindowInsetsCompat.Type.SystemBars())?.Bottom??0;
            next=Math.Max(0,pageBottom-visible.Bottom-navigation)/density;
        }
        if(Math.Abs(next-bottom)<1)return;
        bottom=next;body.Margin=new Thickness(0,0,0,next);
    }
}
