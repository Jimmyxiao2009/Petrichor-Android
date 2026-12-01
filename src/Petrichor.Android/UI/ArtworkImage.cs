using Android.Graphics.Drawables;
using Android.Widget;
using Google.Android.Material.ImageView;
using Google.Android.Material.Shape;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;
using IImage = Microsoft.Maui.IImage;

namespace Petrichor.Mobile.UI;

internal sealed class ArtworkImage : Image
{
    internal static readonly BindableProperty PlaceholderColorProperty = BindableProperty.Create(
        nameof(PlaceholderColor), typeof(Color), typeof(ArtworkImage), Colors.Transparent);

    internal ArtworkImage(double radius, bool circular)
    {
        CornerRadius = radius;
        Circular = circular;
        Aspect = Aspect.AspectFill;
        InputTransparent = true;
        SetDynamicResource(PlaceholderColorProperty, "SurfaceContainerHighest");
    }

    internal double CornerRadius { get; }
    internal bool Circular { get; }
    internal Color PlaceholderColor => (Color)GetValue(PlaceholderColorProperty);
}

internal sealed class ArtworkImageHandler : ImageHandler
{
    private static readonly IPropertyMapper<IImage, IImageHandler> ArtworkMapper =
        new PropertyMapper<IImage, IImageHandler>(ImageHandler.Mapper)
        {
            [nameof(IView.Background)] = MapPlaceholder,
            [nameof(ArtworkImage.PlaceholderColor)] = MapPlaceholder
        };

    public ArtworkImageHandler() : base(ArtworkMapper) { }

    protected override ImageView CreatePlatformView()
    {
        var artwork = (ArtworkImage)VirtualView;
        var density = Context.Resources!.DisplayMetrics!.Density;
        var builder = ShapeAppearanceModel.InvokeBuilder();
        var radius = (float)(artwork.CornerRadius * density);
        if (artwork.Circular) builder.SetAllCornerSizes(new RelativeCornerSize(.5f));
        else builder.SetAllCornerSizes(radius);

        // The Material view masks the actual drawable as it is loaded and resized.
        // Use the same shape for the tonal background visible before an image loads.
        var native = new ShapeableImageView(Context) { ShapeAppearanceModel = builder.Build() };
        using var fill = new GradientDrawable();
        if (artwork.Circular) fill.SetShape(ShapeType.Oval);
        else fill.SetCornerRadius(radius);
        fill.SetColor(artwork.PlaceholderColor.ToPlatform());
        native.Background = fill;
        return native;
    }

    private static void MapPlaceholder(IImageHandler handler, IImage image)
    {
        if (image is ArtworkImage artwork && handler.PlatformView?.Background is GradientDrawable fill)
            fill.SetColor(artwork.PlaceholderColor.ToPlatform());
    }
}
