using Microsoft.UI.Xaml.Media.Imaging;

namespace AirPodsUtility;

public sealed partial class HudBuds : UserControl
{
    private static readonly Dictionary<string, BitmapImage> Images = new();

    public HudBuds() => InitializeComponent();

    internal HudBuds(string model, bool caseBattery, bool light) : this()
    {
        int id = model switch
        {
            "AirPods 1" => 8194,
            "AirPods 2" => 8207,
            "AirPods 3" => 8211,
            "AirPods 4" or "AirPods 4 (ANC)" or "AirPods 5" => 8246,
            "AirPods Pro 1" => 8206,
            "AirPods Pro 2" => 8212,
            "AirPods Max 1" or "AirPods Max 2" or "max" => 8202,
            _ => 8231
        };
        string key = caseBattery && id != 8202 ? $"{id}-case-{(light ? "light" : "dark")}" : id.ToString();
        if (!Images.TryGetValue(key, out var image))
        {
            using var png = typeof(HudBuds).Assembly.GetManifestResourceStream($"HudBuds.{key}.png")!;
            using var stream = png.AsRandomAccessStream();
            image = new BitmapImage();
            image.SetSource(stream);
            Images[key] = image;
        }
        Artwork.Source = image;
    }
}
