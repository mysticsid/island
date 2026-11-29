using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// Keeps Island up to date from its public GitHub page (Releases). Checks a minute after start and then every few hours,
/// downloads a newer version in the background, and swaps it in when Island restarts.
///
/// Only the program files are in the download, so settings.json, data\ and the log next to the exe are never touched.
/// Nothing about you is sent: it's one anonymous request to GitHub asking "what's the latest version?".
/// </summary>
public sealed class UpdateService
{
    /// <summary>GitHub "owner/repo" the releases come from.</summary>
    public const string Repo = "mysticsid/island";
    const string AssetName = "Island-win-x64.zip";

    static string Dir => Path.Combine(AppContext.BaseDirectory, "update");
    static string NewDir => Path.Combine(Dir, "new");
    static string ReadyFlag => Path.Combine(Dir, "ready.txt");

    public static Version Current => typeof(App).Assembly.GetName().Version ?? new Version(0, 0, 0);

    /// <summary>A newer version is downloaded and will be used from the next start.</summary>
    public event Action<string>? Ready;
    public string? ReadyVersion { get; private set; }
    public string Status { get; private set; } = "";

    readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(4) };
    bool _busy;

    public void Start()
    {
        if (Repo.StartsWith("OWNER/")) return; // not hooked up to a GitHub page
        if (File.Exists(ReadyFlag)) ReadyVersion = File.ReadAllText(ReadyFlag).Trim();
        _timer.Tick += (_, _) => _ = CheckAsync();
        _timer.Start();
        _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => CheckAsync());
    }

    public async Task CheckAsync()
    {
        if (_busy || Repo.StartsWith("OWNER/")) return;
        _busy = true;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Island-updater");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= Current)
            {
                Status = $"Up to date ({Current.ToString(3)})";
                return;
            }
            string ver = latest.ToString(3);
            if (ReadyVersion == ver) return; // already downloaded

            var asset = doc.RootElement.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString() == AssetName);
            if (asset.ValueKind == JsonValueKind.Undefined) return;
            var url = asset.GetProperty("browser_download_url").GetString()!;

            Status = $"Downloading {ver}…";
            Directory.CreateDirectory(Dir);
            var zip = Path.Combine(Dir, "Island.zip");
            await using (var src = await http.GetStreamAsync(url))
            await using (var dst = File.Create(zip))
                await src.CopyToAsync(dst);

            if (Directory.Exists(NewDir)) Directory.Delete(NewDir, true);
            ZipFile.ExtractToDirectory(zip, NewDir);
            File.Delete(zip);
            if (!File.Exists(Path.Combine(NewDir, "Island.exe"))) { Directory.Delete(NewDir, true); return; }

            File.WriteAllText(ReadyFlag, ver);
            ReadyVersion = ver;
            Status = $"Version {ver} ready — restart Island to use it";
            Ready?.Invoke(ver);
        }
        catch (Exception ex) { Status = "Couldn't check for updates"; App.Log("Update check: " + ex.Message); }
        finally { _busy = false; }
    }

    /// <summary>
    /// If an update is waiting: hand over to a tiny script that waits for Island to close, copies the new program files
    /// over the old ones (data files aren't in the update, so they stay), and starts Island again. Returns true if it did.
    /// </summary>
    public static bool ApplyPending()
    {
        try
        {
            if (!File.Exists(ReadyFlag) || !File.Exists(Path.Combine(NewDir, "Island.exe"))) return false;
            var script = Path.Combine(Dir, "apply.cmd");
            File.WriteAllText(script,
                "@echo off\r\n" +
                ":wait\r\n" +
                $"tasklist /FI \"PID eq {Environment.ProcessId}\" | find \"{Environment.ProcessId}\" >nul && (timeout /t 1 /nobreak >nul & goto wait)\r\n" +
                "robocopy \"%~dp0new\" \"%~dp0..\" /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul\r\n" +
                "if %ERRORLEVEL% GEQ 8 goto start\r\n" +
                "rmdir /s /q \"%~dp0new\"\r\n" +
                "del \"%~dp0ready.txt\"\r\n" +
                ":start\r\n" +
                "start \"\" \"%~dp0..\\Island.exe\" --updated\r\n");
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Dir,
            });
            return true;
        }
        catch (Exception ex) { App.Log(ex); return false; }
    }
}
