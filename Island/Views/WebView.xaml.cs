using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Island.Services;

namespace Island.Views;

/// <summary>
/// Quick-launch tab: your everyday apps and sites. A site opens in its installed app when you have one (ChatGPT, Claude…),
/// otherwise in your normal browser, where you're already signed in. Drag apps or links here to add them; right-click to remove.
/// Entries are "Name|https://…" for sites and "Name|app:&lt;program path or Start-menu app name&gt;" for apps.
/// </summary>
public partial class WebTabView : UserControl
{
    static readonly Color[] Tints =
    {
        Color.FromRgb(0x10, 0xA3, 0x7F), Color.FromRgb(0xD9, 0x77, 0x57), Color.FromRgb(0x42, 0x85, 0xF4),
        Color.FromRgb(0x1A, 0x73, 0xE8), Color.FromRgb(0xFF, 0x00, 0x33), Color.FromRgb(0x34, 0xA8, 0x53),
        Color.FromRgb(0xBF, 0x5A, 0xF2), Color.FromRgb(0xFF, 0x9F, 0x0A),
    };

    const string AppPrefix = "app:";

    public WebTabView()
    {
        InitializeComponent();
        Host.MakeTypable(Search);
    }

    public void Build()
    {
        Sites.Children.Clear();
        int i = 0;
        foreach (var entry in Host.Settings.WebSites.ToList())
        {
            var parts = entry.Split('|', 2);
            if (parts.Length != 2 || parts[0].Length == 0) continue;
            string name = parts[0], target = parts[1];
            var tint = Tints[i++ % Tints.Length];
            var letter = new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(tint),
                Child = new TextBlock
                {
                    Text = name[..1].ToUpperInvariant(), FontSize = 15, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var label = new TextBlock
            {
                Text = name, FontSize = 11, Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 76, Foreground = new SolidColorBrush(Color.FromArgb(0xD9, 255, 255, 255)),
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(letter);
            stack.Children.Add(label);
            var bg = new Border { CornerRadius = new CornerRadius(12), Background = Brushes.Transparent };
            var tile = new Grid { Width = 80, Height = 72, Margin = new Thickness(0, 0, 4, 4), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            tile.ToolTip = target.StartsWith(AppPrefix) ? name : target;
            tile.Children.Add(bg);
            tile.Children.Add(stack);
            tile.MouseEnter += (_, _) => bg.Background = (Brush)FindResource("Tile");
            tile.MouseLeave += (_, _) => bg.Background = Brushes.Transparent;
            tile.MouseLeftButtonUp += (_, _) => Open(name, target);

            var menu = new ContextMenu();
            var remove = new MenuItem { Header = "Remove" };
            remove.Click += (_, _) => { Host.Settings.WebSites.Remove(entry); Host.Settings.Save(); Build(); };
            menu.Items.Add(remove);
            tile.ContextMenu = menu;

            Sites.Children.Add(tile);
            if (target.StartsWith(AppPrefix)) SetIcon(letter, AppIcon(target[AppPrefix.Length..]));
            else _ = LoadIcon(letter, target);
        }
        Hint.Visibility = Visibility.Visible;
    }

    // ---------------- opening ----------------

    void Open(string name, string target)
    {
        Host.CloseIsland?.Invoke();
        try
        {
            if (target.StartsWith(AppPrefix)) { OpenApp(target[AppPrefix.Length..]); return; }
            // A site that's also installed as an app (ChatGPT, Claude, a browser web-app…): open the app.
            // (Not Windows' own apps: the "Maps" tile is Google Maps, not Windows Maps.)
            var app = Host.Apps?.All.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                                       !a.Path.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase));
            if (app != null) { AppCatalog.Launch(app); return; }
            // Otherwise your normal browser, where you're already signed in.
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    static void OpenApp(string what)
    {
        if (File.Exists(what)) { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(what) ?? "" }); return; }
        var app = Host.Apps?.All.FirstOrDefault(a => a.Name.Equals(what, StringComparison.OrdinalIgnoreCase));
        if (app != null) AppCatalog.Launch(app);
    }

    // ---------------- icons ----------------

    BitmapSource? AppIcon(string what)
    {
        string? parsing = File.Exists(what) ? what
            : Host.Apps?.All.FirstOrDefault(a => a.Name.Equals(what, StringComparison.OrdinalIgnoreCase)) is { } app ? @"shell:AppsFolder\" + app.Path : null;
        if (parsing == null) return null;
        var big = ShellIcons.GetNative(parsing, 256);
        if (big == null) return null;
        int px = (int)Math.Round(34 * VisualTreeHelper.GetDpi(this).DpiScaleX * Host.Settings.Scale);
        return Shrink(big, Math.Max(16, px));
    }

    static void SetIcon(Border tile, BitmapSource? img)
    {
        if (img == null) return;
        var image = new Image { Source = img, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        tile.Background = Brushes.Transparent;
        tile.Child = image;
    }

    /// <summary>High-quality downscale in halving steps, so app icons stay sharp at tile size.</summary>
    static BitmapSource Shrink(BitmapSource src, int size)
    {
        BitmapSource cur = src;
        while (cur.PixelWidth / 2 >= size) cur = Draw(cur, cur.PixelWidth / 2);
        if (cur.PixelWidth != size) cur = Draw(cur, size);
        cur.Freeze();
        return cur;
    }

    static BitmapSource Draw(BitmapSource src, int size)
    {
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.Fant);
        using (var dc = dv.RenderOpen()) dc.DrawImage(src, new Rect(0, 0, size, size));
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        return rtb;
    }

    /// <summary>Swaps the letter for the site's real icon once it's loaded (the letter stays if there isn't one).</summary>
    static async System.Threading.Tasks.Task LoadIcon(Border tile, string url)
    {
        var img = await SiteIcons.GetAsync(url);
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

    // ---------------- adding by drag and drop ----------------

    /// <summary>True if the drag holds something this tab can add (an app or a web link).</summary>
    public static bool CanAdd(IDataObject data) =>
        Host.Apps != null && (AppDrop.Read(data, Host.Apps).Length > 0 || AppDrop.Url(data) != null);

    static readonly Brush DropBrush = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));

    public void SetDragHighlight(bool on) => DropZone.BorderBrush = on ? DropBrush : Brushes.Transparent;

    /// <summary>Adds the dragged apps / link. Returns how many were added.</summary>
    public int Add(IDataObject data)
    {
        if (Host.Apps == null) return 0;
        var s = Host.Settings;
        int added = 0;
        bool Has(string target) => s.WebSites.Any(e => e.Split('|', 2) is { Length: 2 } p && p[1].Equals(target, StringComparison.OrdinalIgnoreCase));
        foreach (var what in AppDrop.Read(data, Host.Apps))
        {
            string target = AppPrefix + what;
            if (Has(target)) continue;
            string name = File.Exists(what) ? AppDrop.NameOf(what) : what;
            s.WebSites.Add($"{name.Replace("|", " ")}|{target}");
            added++;
        }
        if (added == 0 && AppDrop.Url(data) is { } url && !Has(url))
        {
            s.WebSites.Add($"{AppDrop.SiteName(url)}|{url}");
            added++;
        }
        if (added > 0) { s.Save(); Build(); }
        return added;
    }

    void Search_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Search.Text.Trim().Length == 0) return;
        var q = Search.Text.Trim();
        Search.Text = "";
        Host.CloseIsland?.Invoke();
        // Your normal browser: a link opens as is, anything else is a search.
        string url = Uri.TryCreate(q, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") ? u.ToString()
            : q.Contains('.') && !q.Contains(' ') ? "https://" + q
            : "https://www.google.com/search?q=" + Uri.EscapeDataString(q);
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
        e.Handled = true;
    }
}
