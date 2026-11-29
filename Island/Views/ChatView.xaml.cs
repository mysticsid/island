using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Island.Services;

namespace Island.Views;

public partial class ChatView : UserControl
{
    public sealed record Row(string User, string Text, Brush Brush);

    TwitchChat? _chat;
    readonly ObservableCollection<Row> _rows = new();

    static readonly Color[] Palette =
    {
        Color.FromRgb(0xFF, 0x6B, 0x6B), Color.FromRgb(0x4E, 0xC9, 0xFF), Color.FromRgb(0x7C, 0xE3, 0x8B), Color.FromRgb(0xFF, 0xC8, 0x57),
        Color.FromRgb(0xC7, 0x8B, 0xFF), Color.FromRgb(0xFF, 0x8F, 0xC7), Color.FromRgb(0x5E, 0xE6, 0xD0),
    };

    public ChatView()
    {
        InitializeComponent();
        Host.MakeTypable(ChannelInput);
        List.ItemsSource = _rows;
    }

    public void Bind(TwitchChat chat)
    {
        _chat = chat;
        chat.Message += m => Dispatcher.InvokeAsync(() => Add(m));
        chat.StatusChanged += () => Dispatcher.InvokeAsync(UpdateStatus);
        ChannelInput.Text = Host.Settings.TwitchChannel;
        UpdateStatus();
    }

    void Add(ChatMessage m)
    {
        bool atBottom = Scroll.VerticalOffset >= Scroll.ScrollableHeight - 4;
        _rows.Add(new Row(m.User, m.Text, BrushFor(m)));
        while (_rows.Count > 120) _rows.RemoveAt(0);
        Empty.Visibility = Visibility.Collapsed;
        if (atBottom) Dispatcher.InvokeAsync(Scroll.ScrollToBottom, System.Windows.Threading.DispatcherPriority.Background);
    }

    static Brush BrushFor(ChatMessage m)
    {
        Color c;
        try { c = m.Color.Length == 7 ? (Color)ColorConverter.ConvertFromString(m.Color) : Palette[Math.Abs(m.User.GetHashCode()) % Palette.Length]; }
        catch { c = Palette[0]; }
        // Very dark name colours are unreadable on black: lift them.
        double lum = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255;
        if (lum < 0.45) c = Color.FromRgb((byte)(c.R + (255 - c.R) * 0.5), (byte)(c.G + (255 - c.G) * 0.5), (byte)(c.B + (255 - c.B) * 0.5));
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    void UpdateStatus()
    {
        if (_chat == null) return;
        bool on = _chat.Channel.Length > 0;
        ToggleBtn.Content = on ? "Stop" : "Watch";
        StatusText.Text = on ? _chat.Status : "";
        Empty.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (on && _rows.Count == 0) Empty.Text = _chat.Connected ? $"Connected to {_chat.Channel}. Waiting for messages…\nQuiet for long? The stream may be offline." : _chat.Status;
    }

    void Start()
    {
        if (_chat == null) return;
        var ch = NormalizeChannel(ChannelInput.Text);
        if (ch.Length == 0) return;
        if (!System.Text.RegularExpressions.Regex.IsMatch(ch, "^[a-z0-9_]{3,25}$"))
        {
            // Twitch names are 3–25 letters, digits or _. Joining anything else "works" but never shows a message.
            Empty.Text = $"“{ChannelInput.Text.Trim()}” isn't a Twitch channel name. Use letters, numbers or _, or paste the twitch.tv link.";
            Empty.Visibility = Visibility.Visible;
            ChannelInput.Focus();
            ChannelInput.SelectAll();
            return;
        }
        ChannelInput.Text = ch;
        _rows.Clear();
        _chat.Start(ch);
        Host.Settings.TwitchChannel = ch;
        Host.Settings.Save();
        UpdateStatus();
    }

    /// <summary>"https://www.twitch.tv/Shroud?x=1", "@shroud", "#shroud" → "shroud".</summary>
    static string NormalizeChannel(string raw)
    {
        var s = raw.Trim();
        int i = s.IndexOf("twitch.tv/", StringComparison.OrdinalIgnoreCase);
        if (i >= 0) s = s[(i + 10)..];
        s = s.TrimStart('@', '#').Split('/', '?', '#')[0];
        return s.Trim().ToLowerInvariant();
    }

    void Channel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Start(); e.Handled = true; }
    }

    void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (_chat == null) return;
        if (_chat.Channel.Length > 0) { _chat.Stop(); Empty.Text = "Follow a Twitch chat while you stream or watch. Read-only, no login needed."; UpdateStatus(); }
        else Start();
    }
}
