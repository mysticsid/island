using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Island.Services;

public enum AgentState { Working, Waiting, Done }

public sealed class AgentSession
{
    public string File { get; init; } = "";
    public string Tool { get; init; } = "";
    public string Project { get; set; } = "";
    public AgentState State { get; set; }
    public DateTime Since { get; set; } = DateTime.Now;
    public DateTime LastWrite { get; set; }
    public bool Dirty { get; set; } = true;
    public DateTime LastRead { get; set; }
    public string Last { get; set; } = ""; // last entry kind, for the state guess

    public string StateText => State switch
    {
        AgentState.Working => "Working",
        AgentState.Waiting => "May need you",
        _ => "Done",
    };

    public string Elapsed
    {
        get
        {
            var t = DateTime.Now - Since;
            return t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds}s" : t.TotalHours < 1 ? $"{(int)t.TotalMinutes}m" : $"{(int)t.TotalHours}h {t.Minutes}m";
        }
    }
}

/// <summary>
/// Notices when AI coding agents (Claude Code, Codex) are working, waiting for you, or finished,
/// by watching their local session logs. Nothing is sent anywhere; files are only read.
/// </summary>
public sealed class AgentMonitor : IDisposable
{
    readonly List<FileSystemWatcher> _watchers = new();
    readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    readonly object _lock = new();
    bool _primed;

    /// <summary>Called on the UI thread from Tick.</summary>
    public event Action<AgentSession>? Finished;
    public event Action<AgentSession>? NeedsYou;

    public AgentMonitor()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Watch(Path.Combine(home, ".claude", "projects"), "Claude Code");
        Watch(Path.Combine(home, ".codex", "sessions"), "Codex");
    }

    void Watch(string dir, string tool)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            // Existing recent sessions, so the island knows about them right away.
            foreach (var f in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.AllDirectories))
            {
                var t = System.IO.File.GetLastWriteTime(f);
                if (DateTime.Now - t < TimeSpan.FromMinutes(30)) Touch(f, tool, t);
            }
            var w = new FileSystemWatcher(dir, "*.jsonl")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            };
            w.Changed += (_, e) => Touch(e.FullPath, tool, DateTime.Now);
            w.Created += (_, e) => Touch(e.FullPath, tool, DateTime.Now);
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    void Touch(string file, string tool, DateTime when)
    {
        // Sub-agent logs belong to their parent session; showing them separately is just noise.
        if (file.Contains(Path.DirectorySeparatorChar + "subagents" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        lock (_lock)
        {
            if (!_sessions.TryGetValue(file, out var s))
            {
                s = new AgentSession { File = file, Tool = tool, State = AgentState.Working, Since = when };
                _sessions[file] = s;
            }
            s.LastWrite = when;
            s.Dirty = true;
        }
    }

    /// <summary>Re-evaluates states once a second (UI thread).</summary>
    public void Tick(DateTime now)
    {
        List<AgentSession> list;
        lock (_lock) list = _sessions.Values.ToList();
        foreach (var s in list)
        {
            if (s.Dirty && now - s.LastRead >= TimeSpan.FromSeconds(2)) // a busy log is re-read at most every 2 s
            {
                s.Dirty = false;
                s.LastRead = now;
                ReadTail(s);
            }
            var idle = now - s.LastWrite;
            AgentState next;
            if (s.Tool != "Claude Code") next = idle < TimeSpan.FromSeconds(20) ? AgentState.Working : AgentState.Done;
            else if (idle < TimeSpan.FromSeconds(4)) next = AgentState.Working;
            else next = s.Last switch
            {
                "end" => AgentState.Done,
                // Running a tool. Only a long silence suggests a permission prompt is waiting
                // (a long build looks the same, so this stays cautious).
                "tool" => idle > TimeSpan.FromSeconds(45) ? AgentState.Waiting : AgentState.Working,
                "user" => AgentState.Working,   // the model is thinking (nothing is written until it answers)
                _ => idle > TimeSpan.FromMinutes(2) ? AgentState.Done : AgentState.Working,
            };
            // A "thinking" session that has been silent for ages has most likely been closed.
            if (next == AgentState.Working && idle > TimeSpan.FromMinutes(10)) next = AgentState.Done;

            if (next != s.State)
            {
                var prev = s.State;
                s.State = next;
                s.Since = now;
                if (_primed && prev == AgentState.Working && next == AgentState.Done) Finished?.Invoke(s);
                if (_primed && next == AgentState.Waiting) NeedsYou?.Invoke(s);
            }
        }
        _primed = true;
        lock (_lock)
            foreach (var old in _sessions.Values.Where(x => now - x.LastWrite > TimeSpan.FromHours(1)).Select(x => x.File).ToList())
                _sessions.Remove(old);
    }

    /// <summary>Sessions worth showing: active ones, and ones that finished in the last 15 minutes.</summary>
    public List<AgentSession> Visible(DateTime now)
    {
        lock (_lock)
            return _sessions.Values
                .Where(s => s.State != AgentState.Done || now - s.Since < TimeSpan.FromMinutes(15))
                .OrderBy(s => s.State == AgentState.Done).ThenByDescending(s => s.LastWrite).ToList();
    }

    /// <summary>The one to show on the closed island: waiting beats working.</summary>
    public AgentSession? Headline(DateTime now) =>
        Visible(now).Where(s => s.State != AgentState.Done)
                    .OrderBy(s => s.State == AgentState.Waiting ? 0 : 1).ThenByDescending(s => s.LastWrite).FirstOrDefault();

    // Busy sessions write many times a second, so the log is scanned as plain text (no JSON parsing):
    // quotes inside JSON string values are escaped, so "type":"assistant" with bare quotes only matches the real field.
    static void ReadTail(AgentSession s)
    {
        try
        {
            using var fs = new FileStream(s.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long start = Math.Max(0, fs.Length - 32 * 1024);
            fs.Seek(start, SeekOrigin.Begin);
            var bytes = new byte[fs.Length - start];
            int read = fs.Read(bytes, 0, bytes.Length);
            string text = Encoding.UTF8.GetString(bytes, 0, read);

            if (s.Project.Length == 0)
            {
                string cwd = Field(text, "\"cwd\":\"");
                if (cwd.Length == 0 && start > 0)
                {
                    // Codex writes the folder once, on the first line; long sessions push it out of the tail.
                    fs.Seek(0, SeekOrigin.Begin);
                    var head = new byte[(int)Math.Min(16 * 1024, fs.Length)];
                    int hn = fs.Read(head, 0, head.Length);
                    cwd = Field(Encoding.UTF8.GetString(head, 0, hn), "\"cwd\":\"");
                }
                if (cwd.Length > 0) s.Project = Path.GetFileName(cwd.Replace("\\\\", "\\").TrimEnd('\\', '/'));
            }

            if (s.Tool != "Claude Code")
            {
                int lastNl = text.TrimEnd().LastIndexOf('\n');
                s.Last = Field(text[(lastNl + 1)..], "\"type\":\"");
            }
            else
            {
                int a = text.LastIndexOf("\"type\":\"assistant\"", StringComparison.Ordinal);
                int u = text.LastIndexOf("\"type\":\"user\"", StringComparison.Ordinal);
                if (u > a) s.Last = "user";
                else if (a >= 0)
                {
                    // stop_reason sits on the same line as the assistant entry.
                    int lineStart = text.LastIndexOf('\n', a) + 1;
                    int lineEnd = text.IndexOf('\n', a);
                    string line = lineEnd < 0 ? text[lineStart..] : text[lineStart..lineEnd];
                    string stop = Field(line, "\"stop_reason\":\"");
                    s.Last = stop == "tool_use" ? "tool" : stop.Length > 0 ? "end" : "user";
                }
                // neither found in the tail (a giant tool result filled it): keep the previous guess
            }
            if (s.Project.Length == 0) s.Project = FolderProject(s.File);
        }
        catch (IOException) { }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Value of the last occurrence of a "key":"value" pair, or "".</summary>
    static string Field(string text, string keyWithQuote)
    {
        int i = text.LastIndexOf(keyWithQuote, StringComparison.Ordinal);
        if (i < 0) return "";
        i += keyWithQuote.Length;
        int j = i;
        while (j < text.Length && !(text[j] == '"' && text[j - 1] != '\\')) j++;
        return j <= text.Length ? text[i..Math.Min(j, text.Length)] : "";
    }

    static string FolderProject(string file)
    {
        var dir = Path.GetFileName(Path.GetDirectoryName(file) ?? "") ?? "";
        int cut = dir.LastIndexOf("--", StringComparison.Ordinal);
        return (cut >= 0 ? dir[(cut + 2)..] : dir).Replace('-', ' ');
    }

    public void Dispose()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }
}
