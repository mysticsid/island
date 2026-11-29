using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Island.Services;
using Microsoft.Web.WebView2.Core;

namespace Island;

/// <summary>
/// A small browser that drops down under the island (ChatGPT, search, translate…).
/// Uses the Edge engine built into Windows; its cookies and cache live in data\webview on D:.
/// </summary>
public partial class WebDrawer : Window
{
    static WebDrawer? _current;
    bool _ready;
    string? _pending;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Open(string url)
    {
        _current ??= new WebDrawer();
        _current.ShowAt(url);
    }

    public static void CloseIfOpen() => _current?.Hide();

    readonly System.Windows.Threading.DispatcherTimer _release = new() { Interval = TimeSpan.FromMinutes(5) };

    WebDrawer()
    {
        InitializeComponent(); // a normal window, so typing just works (no island keyboard mode needed)
        foreach (var entry in Host.Settings.WebSites)
        {
            var parts = entry.Split('|', 2);
            if (parts.Length != 2) continue;
            var b = new Button { Content = parts[0], Style = (Style)FindResource("TextButton"), Margin = new Thickness(0, 0, 6, 0), Tag = parts[1] };
            b.Click += (_, _) => Navigate((string)b.Tag);
            Sites.Children.Add(b);
        }
        // Hidden for a while: free the browser's memory (it reopens in a second).
        _release.Tick += (_, _) => { _release.Stop(); if (!IsVisible) Close(); };
        Closed += (_, _) => { if (_current == this) _current = null; };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int round = 2; // Windows 11 rounded corners
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        };
        _ = InitAsync();
    }

    async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(ClipboardService.DataDir, "webview"));
            await Web.EnsureCoreWebView2Async(env);
            // Phone-sized pages fit the drawer much better.
            Web.CoreWebView2.Settings.UserAgent =
                "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";
            Web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            // Ask sites for their dark theme so pages (and their scrollbars) match the dark drawer.
            Web.CoreWebView2.Profile.PreferredColorScheme = CoreWebView2PreferredColorScheme.Dark;
            Web.CoreWebView2.SourceChanged += (_, _) => { if (!Address.IsKeyboardFocused) Address.Text = Web.Source?.ToString() ?? ""; };
            // Links that open new windows stay in the drawer.
            Web.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; Web.CoreWebView2.Navigate(e.Uri); };
            _ready = true;
            if (_pending != null) { Web.CoreWebView2.Navigate(_pending); _pending = null; }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            WebError.Text = "The Edge WebView2 engine isn't available on this PC.\nInstall \"Microsoft Edge WebView2 Runtime\" from Microsoft and try again.";
            WebError.Visibility = Visibility.Visible;
        }
    }

    void ShowAt(string url)
    {
        _release.Stop();
        var wa = SystemParameters.WorkArea;
        Left = wa.Left + (wa.Width - Width) / 2 + Host.Settings.OffsetX;
        Top = wa.Top + 64;
        Show();
        Activate();
        if (!string.IsNullOrWhiteSpace(url)) Navigate(url);
    }

    void Navigate(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return;
        string url = input.Contains("://") ? input
                   : input.Contains('.') && !input.Contains(' ') ? "https://" + input
                   : "https://www.google.com/search?q=" + Uri.EscapeDataString(input);
        Address.Text = url;
        if (_ready) Web.CoreWebView2.Navigate(url);
        else _pending = url;
    }

    void Address_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        Navigate(Address.Text);
        Web.Focus();
        e.Handled = true;
    }

    void Address_Focus(object sender, KeyboardFocusChangedEventArgs e) => Address.SelectAll();

    void Back_Click(object sender, RoutedEventArgs e) { if (_ready && Web.CanGoBack) Web.GoBack(); }
    void Forward_Click(object sender, RoutedEventArgs e) { if (_ready && Web.CanGoForward) Web.GoForward(); }
    void Reload_Click(object sender, RoutedEventArgs e) { if (_ready) Web.Reload(); }

    void External_Click(object sender, RoutedEventArgs e)
    {
        var url = Web.Source?.ToString();
        if (string.IsNullOrEmpty(url)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception ex) { App.Log(ex); }
        HideDrawer();
    }

    void Close_Click(object sender, RoutedEventArgs e) => HideDrawer();

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { HideDrawer(); e.Handled = true; }
    }

    void HideDrawer()
    {
        Hide();
        _release.Start();
    }

    void Bar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
