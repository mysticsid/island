using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Island.Views;

/// <summary>Web tab: quick sites and a search box; everything opens in the web drawer.</summary>
public partial class WebTabView : UserControl
{
    static readonly Color[] Tints =
    {
        Color.FromRgb(0x10, 0xA3, 0x7F), Color.FromRgb(0xD9, 0x77, 0x57), Color.FromRgb(0x42, 0x85, 0xF4),
        Color.FromRgb(0x1A, 0x73, 0xE8), Color.FromRgb(0xFF, 0x00, 0x33), Color.FromRgb(0x34, 0xA8, 0x53),
        Color.FromRgb(0xBF, 0x5A, 0xF2), Color.FromRgb(0xFF, 0x9F, 0x0A),
    };

    public WebTabView()
    {
        InitializeComponent();
        Host.MakeTypable(Search);
    }

    public void Build()
    {
        Sites.Children.Clear();
        int i = 0;
        foreach (var entry in Host.Settings.WebSites)
        {
            var parts = entry.Split('|', 2);
            if (parts.Length != 2) continue;
            var tint = Tints[i++ % Tints.Length];
            var letter = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(tint),
                Child = new TextBlock
                {
                    Text = parts[0][..1].ToUpperInvariant(), FontSize = 15, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var label = new TextBlock { Text = parts[0], FontSize = 11, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center, Foreground = new SolidColorBrush(Color.FromArgb(0xD9, 255, 255, 255)) };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(letter);
            stack.Children.Add(label);
            var bg = new Border { CornerRadius = new CornerRadius(12), Background = Brushes.Transparent };
            var tile = new Grid { Width = 80, Height = 72, Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand, ToolTip = parts[1], Background = Brushes.Transparent };
            tile.Children.Add(bg);
            tile.Children.Add(stack);
            tile.MouseEnter += (_, _) => bg.Background = (Brush)FindResource("Tile");
            tile.MouseLeave += (_, _) => bg.Background = Brushes.Transparent;
            string url = parts[1];
            tile.MouseLeftButtonUp += (_, _) => Open(url);
            Sites.Children.Add(tile);
            _ = LoadIcon(letter, url);
        }
    }

    /// <summary>Swaps the letter for the site's real icon once it's loaded (the letter stays if there isn't one).</summary>
    static async System.Threading.Tasks.Task LoadIcon(Border tile, string url)
    {
        var img = await Services.SiteIcons.GetAsync(url);
        if (img == null) return;
        var image = new Image { Source = img, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        // Big app-style icons fill the tile; small favicons sit on a soft light tile like an app icon.
        bool large = img.PixelWidth >= 96;
        tile.Background = large ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(0xF2, 0xF5, 0xF5, 0xF7));
        tile.Padding = large ? new Thickness(0) : new Thickness(7);
        tile.ClipToBounds = true;
        tile.Child = large
            ? new Border { CornerRadius = new CornerRadius(10), Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill } }
            : image;
    }

    static void Open(string url)
    {
        Host.CloseIsland?.Invoke();
        WebDrawer.Open(url);
    }

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Search.Text.Trim().Length == 0) return;
        var q = Search.Text;
        Search.Text = "";
        Open(q);
        e.Handled = true;
    }
}
