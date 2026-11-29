using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// "Send to phone": a tiny web page served on your Wi-Fi only while you're sharing.
/// The phone opens it from a QR code; the link has a random secret, only devices on your
/// local network are answered, and sharing stops by itself after 15 quiet minutes.
/// Phones can download shelf files and send files or text back to the PC.
/// </summary>
public sealed class PhoneServer
{
    public sealed record SharedFile(string Path, string Name, bool IsFolder);

    readonly Func<IReadOnlyList<SharedFile>> _files;
    TcpListener? _listener;
    CancellationTokenSource? _cts;
    Timer? _idle;
    string _token = "";
    DateTime _last;

    public bool Running { get; private set; }
    public string Url { get; private set; } = "";
    public string Error { get; private set; } = "";

    /// <summary>Fires on a background thread.</summary>
    public event Action? Changed;
    /// <summary>A file arrived (full path). Background thread.</summary>
    public event Action<string>? FileReceived;
    /// <summary>Text arrived. Background thread.</summary>
    public event Action<string>? TextReceived;

    public static string ReceivedDir => Path.Combine(ClipboardService.DataDir, "received");

    /// <summary>PC Deck button pressed on the phone (UI thread). Returns false for unknown actions.</summary>
    public Func<string, bool>? DeckAction { get; set; }

    /// <summary>Names of pinned apps shown on the deck (UI thread snapshot).</summary>
    public Func<IReadOnlyList<string>>? DeckApps { get; set; }

    const string Nav = "<nav><a href=\"./\" class=\"{F}\">Files</a><a href=\"deck\" class=\"{D}\">PC Deck</a></nav>";
    const string NavCss = "nav{display:flex;gap:6px;background:#161616;border-radius:12px;padding:4px;margin:4px 0 6px}nav a{flex:1;text-align:center;padding:9px;border-radius:9px;color:#aaa;text-decoration:none;font-weight:600}nav a.on{background:#2c2c2e;color:#fff}";

    string DeckPage()
    {
        var apps = new StringBuilder();
        IReadOnlyList<string> names = Array.Empty<string>();
        try { names = DeckApps != null ? System.Windows.Application.Current.Dispatcher.Invoke(DeckApps) : names; } catch { }
        foreach (var n in names.Take(12))
            apps.Append($"<button class=\"k app\" data-a=\"app:{Esc(Uri.EscapeDataString(n))}\"><span>{Esc(n.Length > 0 ? n[..1] : "?")}</span>{Esc(n)}</button>");
        if (names.Count == 0) apps.Append("<p class=\"empty\">Pin apps in the island's Apps tab to launch them from here.</p>");

        return """
<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,user-scalable=no">
<title>PC Deck</title><style>
:root{color-scheme:dark}body{margin:0;background:#000;color:#fff;font:15px -apple-system,system-ui,Segoe UI,Roboto,sans-serif;-webkit-user-select:none;user-select:none}
main{max-width:560px;margin:0 auto;padding:16px 14px 40px}h1{font-size:22px;margin:6px 0 10px}
h2{font-size:13px;color:#888;text-transform:uppercase;letter-spacing:.06em;margin:22px 0 10px}
.g{display:grid;grid-template-columns:repeat(3,1fr);gap:10px}.g4{grid-template-columns:repeat(4,1fr)}
.k{border:0;border-radius:18px;background:#1c1c1e;color:#fff;font:600 13px inherit;padding:16px 6px;display:flex;flex-direction:column;align-items:center;gap:8px;cursor:pointer;transition:transform .08s,background .15s}
.k i{font-style:normal;font-size:24px;line-height:1}.k:active{transform:scale(.94);background:#2c2c2e}.k.big{background:#0a84ff}
.app span{width:34px;height:34px;border-radius:10px;background:#2c2c2e;display:grid;place-items:center;font-size:16px}
.empty{color:#888;grid-column:1/-1}#st{position:fixed;left:50%;bottom:22px;transform:translateX(-50%);background:#2c2c2e;padding:9px 16px;border-radius:20px;opacity:0;transition:opacity .2s}
""" + NavCss + """
</style></head><body><main>
<h1>Island</h1>
""" + Nav.Replace("{F}", "").Replace("{D}", "on") + """
<h2>Media</h2>
<div class="g"><button class="k" data-a="prev"><i>⏮</i>Previous</button><button class="k big" data-a="play"><i>⏯</i>Play / Pause</button><button class="k" data-a="next"><i>⏭</i>Next</button>
<button class="k" data-a="voldown"><i>🔉</i>Vol −</button><button class="k" data-a="mute"><i>🔇</i>Mute</button><button class="k" data-a="volup"><i>🔊</i>Vol +</button></div>
<h2>PC</h2>
<div class="g"><button class="k" data-a="mic"><i>🎙️</i>Mic on/off</button><button class="k" data-a="desktop"><i>🖥️</i>Show desktop</button><button class="k" data-a="snip"><i>✂️</i>Screenshot</button>
<button class="k" data-a="lock"><i>🔒</i>Lock PC</button><button class="k" data-a="taskview"><i>🗂️</i>Task view</button><button class="k" data-a="focus"><i>⏱️</i>Focus 25</button></div>
<h2>Apps</h2>
<div class="g g4">
""" + apps + """
</div>
</main><div id="st"></div><script>
const st=document.getElementById('st');let t;
function say(m,ok){st.textContent=m;st.style.color=ok?'#fff':'#ff453a';st.style.opacity=1;clearTimeout(t);t=setTimeout(()=>st.style.opacity=0,1100);}
document.querySelectorAll('[data-a]').forEach(b=>b.onclick=async()=>{
 if(b.dataset.a==='lock'&&!confirm('Lock your PC?'))return;
 if(navigator.vibrate)navigator.vibrate(12);
 try{const r=await fetch('act?a='+encodeURIComponent(b.dataset.a),{method:'POST'});say(r.ok?'Done':'Not available',r.ok);}catch(_){say('PC not reachable',false);}});
</script></body></html>
""";
    }

    public PhoneServer(Func<IReadOnlyList<SharedFile>> files) => _files = files;

    public void Start()
    {
        if (Running) { _last = DateTime.Now; return; }
        Error = "";
        var ip = LanAddress();
        if (ip == null)
        {
            Error = "Connect this PC to Wi-Fi or a network first";
            Changed?.Invoke();
            return;
        }
        try
        {
            try { _listener = new TcpListener(IPAddress.Any, 47800); _listener.Start(); }
            catch (SocketException) { _listener = new TcpListener(IPAddress.Any, 0); _listener.Start(); }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Error = "Couldn't start sharing";
            Changed?.Invoke();
            return;
        }

        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Url = $"http://{ip}:{port}/{_token}/";
        _cts = new CancellationTokenSource();
        _last = DateTime.Now;
        Running = true;
        _idle = new Timer(_ => { if (Running && DateTime.Now - _last > TimeSpan.FromMinutes(15)) Stop(); }, null, 30000, 30000);
        _ = AcceptLoop(_listener, _cts.Token);
        App.Log($"Phone sharing on port {port}");
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (!Running) return;
        Running = false;
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _idle?.Dispose();
        _idle = null;
        _listener = null;
        Url = "";
        Changed?.Invoke();
    }

    async Task AcceptLoop(TcpListener l, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await l.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => Handle(c, ct));
        }
    }

    // ---------------- HTTP ----------------

    sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, byte[] BodyStart);

    async Task Handle(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                var remote = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                if (!IsLocal(remote)) return; // never answer the internet
                var ns = client.GetStream();
                var req = await ReadRequest(ns, ct);
                if (req == null) return;

                string prefix = "/" + _token + "/";
                if (!req.Path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    await Send(ns, 404, "text/plain", "Not found");
                    return;
                }
                _last = DateTime.Now;
                string route = req.Path[prefix.Length..];

                if (route == "" && req.Method == "GET") await Send(ns, 200, "text/html; charset=utf-8", Page());
                else if (route.StartsWith("f/") && req.Method == "GET") await SendFile(ns, route, req.Query.ContainsKey("inline"));
                else if (route == "up" && req.Method is "POST" or "PUT") await Receive(ns, req, ct);
                else if (route == "text" && req.Method == "POST") await ReceiveText(ns, req, ct);
                else if (route == "deck" && req.Method == "GET") await Send(ns, 200, "text/html; charset=utf-8", DeckPage());
                else if (route == "act" && req.Method == "POST" && req.Query.TryGetValue("a", out var act))
                {
                    // Runs on the UI thread: key presses and window changes belong there.
                    bool ok = DeckAction != null && System.Windows.Application.Current.Dispatcher.Invoke(() => DeckAction(act));
                    await Send(ns, ok ? 200 : 400, "text/plain", ok ? "ok" : "unknown");
                }
                else await Send(ns, 404, "text/plain", "Not found");
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    static async Task<Request?> ReadRequest(NetworkStream ns, CancellationToken ct)
    {
        var buf = new byte[16384];
        int len = 0, end = -1;
        while (len < buf.Length)
        {
            int n = await ns.ReadAsync(buf.AsMemory(len, buf.Length - len), ct);
            if (n == 0) return null;
            len += n;
            for (int i = Math.Max(0, len - n - 3); i + 3 < len; i++)
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n') { end = i; break; }
            if (end >= 0) break;
        }
        if (end < 0) return null;

        var lines = Encoding.ASCII.GetString(buf, 0, end).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in lines.Skip(1))
        {
            int c = h.IndexOf(':');
            if (c > 0) headers[h[..c].Trim()] = h[(c + 1)..].Trim();
        }
        string target = first[1];
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int q = target.IndexOf('?');
        if (q >= 0)
        {
            foreach (var kv in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = kv.IndexOf('=');
                string k = Uri.UnescapeDataString(eq < 0 ? kv : kv[..eq]);
                query[k] = eq < 0 ? "" : Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
            }
            target = target[..q];
        }
        var body = buf[(end + 4)..len];
        return new Request(first[0].ToUpperInvariant(), Uri.UnescapeDataString(target), query, headers, body);
    }

    static async Task Send(NetworkStream ns, int code, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        await WriteHead(ns, code, type, bytes.Length);
        await ns.WriteAsync(bytes);
    }

    static async Task WriteHead(NetworkStream ns, int code, string type, long length, string extra = "")
    {
        string status = code switch { 200 => "OK", 404 => "Not Found", 400 => "Bad Request", 413 => "Too Large", _ => "Error" };
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {code} {status}\r\nContent-Type: {type}\r\nConnection: close\r\nCache-Control: no-store\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer\r\n");
        if (length >= 0) sb.Append($"Content-Length: {length}\r\n");
        sb.Append(extra);
        sb.Append("\r\n");
        await ns.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    async Task SendFile(NetworkStream ns, string route, bool inline)
    {
        // f/{index}/{name}: the name must still match, in case the shelf changed.
        var parts = route.Split('/', 3);
        var files = _files();
        if (parts.Length < 3 || !int.TryParse(parts[1], out int i) || i < 0 || i >= files.Count || files[i].Name != parts[2])
        {
            await Send(ns, 404, "text/plain", "That file is no longer on the shelf");
            return;
        }
        var f = files[i];
        string encoded = Uri.EscapeDataString(f.IsFolder ? f.Name + ".zip" : f.Name);
        string disp = $"Content-Disposition: {(inline ? "inline" : "attachment")}; filename*=UTF-8''{encoded}\r\n";

        if (f.IsFolder)
        {
            // Zipped on the fly; the download simply ends when the connection closes.
            await WriteHead(ns, 200, "application/zip", -1, disp);
            using var zip = new ZipArchive(ns, ZipArchiveMode.Create, leaveOpen: true);
            foreach (var file in Directory.EnumerateFiles(f.Path, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var entry = zip.CreateEntry(Path.GetRelativePath(f.Path, file).Replace('\\', '/'), CompressionLevel.Fastest);
                    using var es = entry.Open();
                    using var fs = File.OpenRead(file);
                    await fs.CopyToAsync(es);
                }
                catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return;
        }

        using var stream = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, true);
        await WriteHead(ns, 200, MimeOf(f.Name), stream.Length, disp);
        await stream.CopyToAsync(ns);
    }

    async Task Receive(NetworkStream ns, Request req, CancellationToken ct)
    {
        if (!req.Headers.TryGetValue("Content-Length", out var cl) || !long.TryParse(cl, out long length) || length < 0)
        {
            await Send(ns, 400, "text/plain", "Missing length");
            return;
        }
        if (length > 4L * 1024 * 1024 * 1024) { await Send(ns, 413, "text/plain", "Max 4 GB per file"); return; }

        string name = SafeName(req.Query.TryGetValue("name", out var n) ? n : "file");
        Directory.CreateDirectory(ReceivedDir);
        string path = Unique(Path.Combine(ReceivedDir, name));
        bool ok = false;
        try
        {
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                long left = length;
                int first = (int)Math.Min(left, req.BodyStart.Length);
                await fs.WriteAsync(req.BodyStart.AsMemory(0, first), ct);
                left -= first;
                var buf = new byte[81920];
                while (left > 0)
                {
                    int r = await ns.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, left)), ct);
                    if (r == 0) throw new IOException("Upload cut off");
                    await fs.WriteAsync(buf.AsMemory(0, r), ct);
                    left -= r;
                    _last = DateTime.Now;
                }
            }
            ok = true;
        }
        finally
        {
            if (!ok) try { File.Delete(path); } catch { }
        }
        await Send(ns, 200, "text/plain", "ok");
        FileReceived?.Invoke(path);
    }

    async Task ReceiveText(NetworkStream ns, Request req, CancellationToken ct)
    {
        if (!req.Headers.TryGetValue("Content-Length", out var cl) || !int.TryParse(cl, out int length) || length < 0 || length > 200_000)
        {
            await Send(ns, 400, "text/plain", "Too long");
            return;
        }
        var buf = new byte[length];
        int have = Math.Min(length, req.BodyStart.Length);
        Array.Copy(req.BodyStart, buf, have);
        while (have < length)
        {
            int r = await ns.ReadAsync(buf.AsMemory(have, length - have), ct);
            if (r == 0) break;
            have += r;
        }
        string text = Encoding.UTF8.GetString(buf, 0, have).Trim();
        await Send(ns, 200, "text/plain", "ok");
        if (text.Length > 0) TextReceived?.Invoke(text);
    }

    // ---------------- helpers ----------------

    static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/').Split('/').Last());
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.Trim(' ', '.');
        if (name.Length == 0) name = "file";
        return name.Length > 150 ? name[..150] : name;
    }

    static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, stem = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string p = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(p)) return p;
        }
    }

    static bool IsLocal(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>This PC's address on the home network (Wi-Fi or Ethernet, not virtual adapters).</summary>
    public static IPAddress? LanAddress()
    {
        string[] skip = { "virtual", "vethernet", "vmware", "virtualbox", "hyper-v", "wsl", "bluetooth", "tap-", "tunnel", "loopback", "docker" };
        var candidates = new List<(IPAddress ip, int score)>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
            if (skip.Any(desc.Contains)) continue;
            var props = ni.GetIPProperties();
            bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var u in props.UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork || !IsLocal(u.Address) || IPAddress.IsLoopback(u.Address)) continue;
                if (u.Address.GetAddressBytes()[0] == 169) continue; // no DHCP address
                int score = (gateway ? 10 : 0) + (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 2 : 0) +
                            (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 1 : 0);
                candidates.Add((u.Address, score));
            }
        }
        return candidates.OrderByDescending(c => c.score).Select(c => c.ip).FirstOrDefault();
    }

    static string MimeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".heic" => "image/heic",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".mp3" => "audio/mpeg",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain; charset=utf-8",
        ".zip" => "application/zip",
        _ => "application/octet-stream",
    };

    static string Esc(string s) => WebUtility.HtmlEncode(s);

    static string Size(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1 << 20 ? $"{b / (double)(1 << 20):0.0} MB" : $"{Math.Max(1, b / 1024)} KB";

    string Page()
    {
        var files = _files();
        var rows = new StringBuilder();
        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            string href = $"f/{i}/{Uri.EscapeDataString(f.Name)}";
            string meta = "Folder · downloads as .zip";
            bool pic = false;
            if (!f.IsFolder)
            {
                try { meta = Size(new FileInfo(f.Path).Length); } catch { meta = ""; }
                pic = ShelfService.IsPictureExt(f.Path);
            }
            string thumb = pic ? $"<img src=\"{href}?inline=1\" loading=\"lazy\" alt=\"\">" : $"<span class=\"ic\">{(f.IsFolder ? "📁" : "📄")}</span>";
            rows.Append($"<a class=\"row\" href=\"{href}\" download>{thumb}<span class=\"nm\"><b>{Esc(f.Name)}</b><small>{Esc(meta)}</small></span><span class=\"dl\">↓</span></a>");
        }
        if (files.Count == 0) rows.Append("<p class=\"empty\">The shelf is empty. Drop files on the island on your PC and refresh.</p>");

        return """
<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Island</title><style>
:root{color-scheme:dark}body{margin:0;background:#000;color:#fff;font:15px -apple-system,system-ui,Segoe UI,Roboto,sans-serif}
main{max-width:560px;margin:0 auto;padding:20px 16px 40px}h1{font-size:22px;margin:6px 0 2px}p.sub{color:#999;margin:0 0 18px}
h2{font-size:13px;color:#888;text-transform:uppercase;letter-spacing:.06em;margin:26px 0 10px}
.row{display:flex;align-items:center;gap:12px;padding:10px;border-radius:14px;background:#161616;margin-bottom:8px;color:#fff;text-decoration:none}
.row img{width:46px;height:46px;border-radius:9px;object-fit:cover}.ic{width:46px;height:46px;display:grid;place-items:center;font-size:24px;background:#222;border-radius:9px}
.nm{flex:1;min-width:0}.nm b{display:block;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}.nm small{color:#888}
.dl{width:34px;height:34px;border-radius:50%;background:#0a84ff;display:grid;place-items:center;font-weight:700}
.card{background:#161616;border-radius:16px;padding:14px}button,label.btn{display:block;width:100%;box-sizing:border-box;border:0;border-radius:12px;padding:13px;font:600 15px inherit;background:#0a84ff;color:#fff;text-align:center;cursor:pointer}
textarea{width:100%;box-sizing:border-box;min-height:84px;border-radius:12px;border:0;background:#222;color:#fff;padding:12px;font:15px inherit;margin-bottom:10px;resize:vertical}
#st{color:#30d158;margin-top:10px;min-height:20px}.empty{color:#888}input[type=file]{display:none}
""" + NavCss + """
</style></head><body><main>
<h1>Island</h1>
""" + Nav.Replace("{F}", "on").Replace("{D}", "") + """
<p class="sub">Shared from your PC over Wi-Fi</p>
<h2>On your PC's shelf</h2>
""" + rows + """
<h2>Send to your PC</h2>
<div class="card"><label class="btn" for="f">Choose photos or files</label><input id="f" type="file" multiple>
<div id="st"></div></div>
<h2>Send text</h2>
<div class="card"><textarea id="t" placeholder="Paste a link or note… it lands on your PC's clipboard"></textarea><button id="tb">Send text</button><div id="ts" style="color:#30d158;margin-top:10px"></div></div>
</main><script>
const st=document.getElementById('st');
document.getElementById('f').onchange=async e=>{const fs=[...e.target.files];let n=0;
for(const f of fs){n++;st.textContent=`Sending ${n} of ${fs.length}: ${f.name}…`;
try{const r=await fetch('up?name='+encodeURIComponent(f.name),{method:'POST',body:f});if(!r.ok)throw 0;}catch(_){st.style.color='#ff453a';st.textContent='Failed on '+f.name+'. Is the PC still sharing?';return;}}
st.style.color='#30d158';st.textContent=`Sent ${fs.length} file${fs.length>1?'s':''} ✓ They're on the island's shelf.`;e.target.value='';};
document.getElementById('tb').onclick=async()=>{const t=document.getElementById('t'),s=document.getElementById('ts');if(!t.value.trim())return;
try{const r=await fetch('text',{method:'POST',body:t.value});if(!r.ok)throw 0;s.style.color='#30d158';s.textContent='Copied on your PC ✓';t.value='';}catch(_){s.style.color='#ff453a';s.textContent='Could not reach the PC';}};
</script></body></html>
""";
    }
}
