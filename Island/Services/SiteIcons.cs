using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace Island.Services;

/// <summary>
/// Real icons for the Web tab. Each site's own icon is fetched from that site (no third-party icon service),
/// the largest one it offers, then kept in data\favicons so it's only downloaded once.
/// </summary>
public static class SiteIcons
{
    static readonly HttpClient Http = CreateClient();
    static readonly Dictionary<string, Task<BitmapSource?>> Pending = new(StringComparer.OrdinalIgnoreCase);
    static string Dir => Path.Combine(ClipboardService.DataDir, "favicons");

    static HttpClient CreateClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromSeconds(8) };
        // Some sites only answer browsers.
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        return c;
    }

    /// <summary>UI thread. Returns null if the site has no usable icon (the letter tile stays).</summary>
    public static Task<BitmapSource?> GetAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Task.FromResult<BitmapSource?>(null);
        string key = uri.Host;
        if (!Pending.TryGetValue(key, out var t)) Pending[key] = t = LoadAsync(uri);
        return t;
    }

    static async Task<BitmapSource?> LoadAsync(Uri site)
    {
        string file = Path.Combine(Dir, site.Host + ".img");
        try
        {
            if (File.Exists(file)) return Decode(await File.ReadAllBytesAsync(file));
            var bytes = await Task.Run(() => Fetch(site));
            if (bytes == null) return null;
            var img = Decode(bytes);
            if (img == null) return null;
            Directory.CreateDirectory(Dir);
            await File.WriteAllBytesAsync(file, bytes);
            return img;
        }
        catch (Exception ex) { App.Log($"Icon for {site.Host}: {ex.Message}"); return null; }
    }

    static async Task<byte[]?> Fetch(Uri site)
    {
        var candidates = new List<(Uri url, int size)>();
        // 1. What the page itself says (largest first).
        try
        {
            string html = await Http.GetStringAsync(site);
            foreach (Match m in Regex.Matches(html, @"<link\b[^>]*>", RegexOptions.IgnoreCase))
            {
                string tag = m.Value;
                string rel = Attr(tag, "rel").ToLowerInvariant();
                if (!rel.Contains("icon")) continue;
                string href = System.Net.WebUtility.HtmlDecode(Attr(tag, "href"));
                if (href.Length == 0 || href.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || href.StartsWith("data:")) continue;
                int size = 0;
                var sm = Regex.Match(Attr(tag, "sizes"), @"(\d+)x\d+");
                if (sm.Success) size = int.Parse(sm.Groups[1].Value);
                else if (rel.Contains("apple-touch")) size = 180;
                else size = 32;
                if (Uri.TryCreate(site, href, out var u)) candidates.Add((u, size));
            }
        }
        catch { /* page blocked: fall back to the usual places */ }
        // 2. The usual places.
        candidates.Add((new Uri(site, "/apple-touch-icon.png"), 120));
        candidates.Add((new Uri(site, "/favicon.ico"), 16));

        foreach (var (url, _) in candidates.OrderByDescending(c => c.size > 256 ? 100 : c.size))
        {
            try
            {
                using var resp = await Http.GetAsync(url);
                if (!resp.IsSuccessStatusCode) continue;
                var type = resp.Content.Headers.ContentType?.MediaType ?? "";
                if (type.Contains("html") || type.Contains("svg")) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                if (bytes.Length > 64 && bytes.Length < 2_000_000 && Decode(bytes) != null) return bytes;
            }
            catch { }
        }
        return null;
    }

    static string Attr(string tag, string name)
    {
        var m = Regex.Match(tag, $@"\b{name}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
        return m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value) : "";
    }

    /// <summary>PNG, JPEG, ICO (largest frame), WebP if Windows has the codec.</summary>
    static BitmapSource? Decode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = dec.Frames.OrderByDescending(f => f.PixelWidth).First();
            if (frame.PixelWidth < 16) return null;
            frame.Freeze();
            return frame;
        }
        catch { return null; }
    }
}
