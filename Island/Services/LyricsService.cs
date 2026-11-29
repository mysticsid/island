using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// Time-synced lyrics from lrclib.net (free, open, no account).
/// Only the song title, artist and length are sent, and only after you switch lyrics on.
/// Found lyrics are cached in data\lyrics so a song is looked up once.
/// </summary>
public sealed class LyricsService
{
    static readonly HttpClient Http = CreateClient();
    static string CacheDir => Path.Combine(ClipboardService.DataDir, "lyrics");
    const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Island/0.4 (personal desktop app)");
        return h;
    }

    public sealed record Line(TimeSpan At, string Text);

    sealed class Cached
    {
        public string? Synced { get; set; }
        public string? Plain { get; set; }
    }

    readonly Dictionary<string, Cached?> _memory = new();
    string _key = "";
    int _request;

    /// <summary>Synced lines for the current song, or null.</summary>
    public IReadOnlyList<Line>? Lines { get; private set; }
    public string? Plain { get; private set; }
    public bool Loading { get; private set; }
    public bool HasSynced => Lines is { Count: > 0 };

    /// <summary>Fires on a background thread.</summary>
    public event Action? Changed;

    public void Clear()
    {
        _key = "";
        _request++;
        Lines = null;
        Plain = null;
        Loading = false;
        Changed?.Invoke();
    }

    /// <summary>Loads lyrics for the song unless they're already loaded.</summary>
    public async Task EnsureAsync(string title, string artist, TimeSpan duration)
    {
        if (title.Length == 0) { Clear(); return; }
        var (t, a) = Clean(title, artist);
        string key = (a + "|" + t).ToLowerInvariant();
        if (key == _key) return;
        _key = key;
        int req = ++_request;
        Lines = null;
        Plain = null;
        Loading = true;
        Changed?.Invoke();

        var found = await FindAsync(key, t, a, duration);
        if (req != _request) return; // song changed while we were looking
        Lines = found?.Synced != null ? ParseLrc(found.Synced) : null;
        Plain = found?.Plain;
        Loading = false;
        Changed?.Invoke();
    }

    /// <summary>Index of the line being sung at this position (-1 before the first line).</summary>
    public int IndexAt(TimeSpan pos)
    {
        var lines = Lines;
        if (lines == null || lines.Count == 0) return -1;
        pos += TimeSpan.FromMilliseconds(250); // tiny lead feels more in time
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (lines[mid].At <= pos) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        return ans;
    }

    async Task<Cached?> FindAsync(string key, string title, string artist, TimeSpan duration)
    {
        if (_memory.TryGetValue(key, out var mem)) return mem;
        string file = Path.Combine(CacheDir, Hash(key) + ".json");
        try
        {
            if (File.Exists(file))
            {
                var c = JsonSerializer.Deserialize<Cached>(await File.ReadAllTextAsync(file));
                _memory[key] = c;
                return c;
            }
        }
        catch (Exception ex) { App.Log(ex); }

        Cached? best = null;
        try
        {
            var queries = new List<string>();
            if (artist.Length > 0)
                queries.Add($"track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}");
            queries.Add($"q={Uri.EscapeDataString((artist + " " + title).Trim())}");
            if (artist.Length > 0) queries.Add($"q={Uri.EscapeDataString(title)}"); // channel name wasn't the artist
            foreach (var q in queries)
            {
                best = Pick(await Http.GetStringAsync("https://lrclib.net/api/search?" + q), duration);
                if (best?.Synced != null) break;
            }
        }
        catch (Exception ex)
        {
            App.Log("Lyrics lookup failed: " + ex.Message);
            return null; // not cached, so it retries next time
        }

        _memory[key] = best;
        if (best != null)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                await File.WriteAllTextAsync(file, JsonSerializer.Serialize(best));
            }
            catch (Exception ex) { App.Log(ex); }
        }
        return best;
    }

    static Cached? Pick(string json, TimeSpan duration)
    {
        using var doc = JsonDocument.Parse(json);
        Cached? plainOnly = null;
        double bestScore = double.MaxValue;
        Cached? best = null;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            string? synced = r.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            string? plain = r.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            double dur = r.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0;
            if (string.IsNullOrWhiteSpace(synced))
            {
                if (!string.IsNullOrWhiteSpace(plain)) plainOnly ??= new Cached { Plain = plain };
                continue;
            }
            // Closest length wins; a wildly different length is probably another version of the song.
            double diff = duration > TimeSpan.Zero && dur > 0 ? Math.Abs(dur - duration.TotalSeconds) : 0;
            if (duration > TimeSpan.Zero && dur > 0 && diff > 8) continue;
            if (diff < bestScore) { bestScore = diff; best = new Cached { Synced = synced, Plain = plain }; }
        }
        return best ?? plainOnly;
    }

    static readonly Regex Tag = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);

    static List<Line> ParseLrc(string lrc)
    {
        var lines = new List<Line>();
        foreach (var raw in lrc.Split('\n'))
        {
            var ms = Tag.Matches(raw);
            if (ms.Count == 0) continue;
            string text = Tag.Replace(raw, "").Trim();
            foreach (Match m in ms)
            {
                double sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                lines.Add(new Line(TimeSpan.FromMinutes(int.Parse(m.Groups[1].Value)) + TimeSpan.FromSeconds(sec), text));
            }
        }
        return lines.OrderBy(l => l.At).ToList();
    }

    /// <summary>Strips YouTube-style noise: "(Official Video)", "| Movie name", "ft. X", "Artist - Song".</summary>
    public static (string title, string artist) Clean(string title, string artist)
    {
        string t = Regex.Replace(title, @"\s*[\(\[][^\)\]]*(official|video|audio|lyric|visuali[sz]er|\bhd\b|4k|remaster|\bmv\b|m/v|full song|music)[^\)\]]*[\)\]]", "", I);
        t = Regex.Replace(t, @"\s*[|｜].*$", "");
        t = Regex.Replace(t, @"\s+[\(\[]?(ft\.?|feat\.?|featuring)\s+[^\)\]]*[\)\]]?", "", I);
        string a = Regex.Replace(artist, @"\s*-\s*Topic$|VEVO$|\s*Official$", "", I).Trim();

        t = Regex.Replace(t, @"\s+-\s+[^-]*(remaster|version|edit|live|mono|stereo|mix)[^-]*$", "", I);
        int dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            string left = t[..dash].Trim(), right = t[(dash + 3)..].Trim();
            // "Artist - Song" on YouTube, where the "artist" is just the channel name.
            if (a.Length == 0 || left.Contains(a, StringComparison.OrdinalIgnoreCase) || a.Contains(left, StringComparison.OrdinalIgnoreCase))
            {
                a = left;
                t = right;
            }
        }
        a = Regex.Replace(a, @"\s*(,|&| x | and ).*$", "", I).Trim(); // first artist is enough
        return (t.Trim(' ', '-', '"'), a);
    }

    static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s)))[..16];
}
