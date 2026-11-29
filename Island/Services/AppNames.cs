using System.IO;

namespace Island.Services;

/// <summary>Turns process names / app ids into names people recognise.</summary>
public static class AppNames
{
    public static string Friendly(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var n = Path.GetFileNameWithoutExtension(raw);
        return n.ToLowerInvariant() switch
        {
            "chrome" => "Chrome",
            "msedge" => "Edge",
            "brave" => "Brave",
            "firefox" => "Firefox",
            "opera" => "Opera",
            "explorer" => "File Explorer",
            "code" => "VS Code",
            "winword" => "Word",
            "excel" => "Excel",
            "powerpnt" => "PowerPoint",
            "outlook" or "olk" => "Outlook",
            "notepad" => "Notepad",
            "windowsterminal" => "Terminal",
            "powershell" or "pwsh" or "powershell_ise" => "PowerShell",
            "cmd" => "Command Prompt",
            "applicationframehost" => "Windows app",
            "telegram" => "Telegram",
            "spotify" => "Spotify",
            "vlc" => "VLC",
            "obs64" or "obs" => "OBS",
            "acrobat" or "acrord32" => "Acrobat",
            "devenv" => "Visual Studio",
            "idea64" => "IntelliJ IDEA",
            "notion" => "Notion",
            "zoom" => "Zoom",
            "msteams" or "ms-teams" or "teams" => "Teams",
            "slack" => "Slack",
            "discord" => "Discord",
            "whatsapp" or "whatsapp.root" => "WhatsApp",
            "figma" => "Figma",
            "claude" => "Claude",
            "chatgpt" => "ChatGPT",
            "snippingtool" or "screenclippinghost" => "Snipping Tool",
            "resolve" => "DaVinci Resolve",
            "photoshop" => "Photoshop",
            _ => n.Length > 0 ? char.ToUpperInvariant(n[0]) + n[1..] : n,
        };
    }
}
