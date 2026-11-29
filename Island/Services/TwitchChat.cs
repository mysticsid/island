using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Island.Services;

public sealed record ChatMessage(string User, string Text, string Color, DateTime When);

/// <summary>
/// Read-only Twitch chat for one channel, using Twitch's anonymous chat login (no account, no key).
/// It can't send messages; it only listens.
/// </summary>
public sealed class TwitchChat
{
    CancellationTokenSource? _cts;

    public string Channel { get; private set; } = "";
    public bool Connected { get; private set; }
    public string Status { get; private set; } = "";

    /// <summary>Background thread.</summary>
    public event Action<ChatMessage>? Message;
    public event Action? StatusChanged;

    public void Start(string channel)
    {
        Stop();
        channel = channel.Trim().TrimStart('#').ToLowerInvariant();
        if (channel.StartsWith("https://", StringComparison.Ordinal) || channel.Contains("twitch.tv/"))
            channel = channel[(channel.LastIndexOf('/') + 1)..];
        if (channel.Length == 0) return;
        Channel = channel;
        _cts = new CancellationTokenSource();
        _ = Run(channel, _cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts = null;
        Connected = false;
        Channel = "";
        SetStatus("");
    }

    void SetStatus(string s)
    {
        Status = s;
        StatusChanged?.Invoke();
    }

    async Task Run(string channel, CancellationToken ct)
    {
        int backoff = 2;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                SetStatus("Connecting…");
                using var tcp = new TcpClient();
                await tcp.ConnectAsync("irc.chat.twitch.tv", 6697, ct);
                using var ssl = new SslStream(tcp.GetStream());
                await ssl.AuthenticateAsClientAsync("irc.chat.twitch.tv");
                using var reader = new StreamReader(ssl, Encoding.UTF8);
                using var writer = new StreamWriter(ssl, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("CAP REQ :twitch.tv/tags");
                await writer.WriteLineAsync("PASS SCHMOOPIIE");
                await writer.WriteLineAsync($"NICK justinfan{Random.Shared.Next(10000, 99999)}");
                await writer.WriteLineAsync($"JOIN #{channel}");
                Connected = true;
                backoff = 2;
                SetStatus($"Connected to {channel}");

                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    if (line.StartsWith("PING", StringComparison.Ordinal)) { await writer.WriteLineAsync("PONG" + line[4..]); continue; }
                    var msg = Parse(line);
                    if (msg != null) Message?.Invoke(msg);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { App.Log("Twitch chat: " + ex.Message); }
            Connected = false;
            if (ct.IsCancellationRequested) break;
            SetStatus("Reconnecting…");
            try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch { break; }
            backoff = Math.Min(backoff * 2, 60);
        }
    }

    /// <summary>"@tags :nick!nick@nick.tmi.twitch.tv PRIVMSG #chan :text"</summary>
    static ChatMessage? Parse(string line)
    {
        string tags = "";
        if (line.StartsWith('@'))
        {
            int sp = line.IndexOf(' ');
            if (sp < 0) return null;
            tags = line[1..sp];
            line = line[(sp + 1)..];
        }
        int priv = line.IndexOf(" PRIVMSG ", StringComparison.Ordinal);
        if (priv < 0 || !line.StartsWith(':')) return null;
        int bang = line.IndexOf('!');
        string nick = bang > 1 ? line[1..bang] : "";
        int colon = line.IndexOf(" :", priv, StringComparison.Ordinal);
        if (colon < 0) return null;
        string text = line[(colon + 2)..];
        if (text.StartsWith("\u0001ACTION ") && text.EndsWith('\u0001')) text = text[8..^1];

        string display = nick, color = "";
        foreach (var kv in tags.Split(';'))
        {
            int eq = kv.IndexOf('=');
            if (eq < 0) continue;
            var k = kv[..eq];
            var v = kv[(eq + 1)..];
            if (k == "display-name" && v.Length > 0) display = v;
            else if (k == "color") color = v;
        }
        return new ChatMessage(display, text, color, DateTime.Now);
    }
}
