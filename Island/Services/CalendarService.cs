using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Island.Services;

public sealed class CalEvent
{
    public string Title { get; init; } = "";
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    public bool AllDay { get; init; }
    public bool IsReminder { get; init; }
    public string TimeText => AllDay ? "All day" : Start.ToString("h:mm tt", CultureInfo.InvariantCulture);
}

/// <summary>
/// Reads your Google / Outlook calendar from its secret iCal (.ics) link.
/// Fetched every 15 minutes once connected; a copy is cached in data\calendar.ics for offline use.
/// Handles all-day events, time zones and common repeating rules (daily / weekly on days / monthly / yearly).
/// </summary>
public sealed class CalendarService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static string CachePath => Path.Combine(ClipboardService.DataDir, "calendar.ics");

    List<CalEvent> _events = new();
    DateTime _fetched;

    public event Action? Changed;
    public string LastError { get; private set; } = "";
    public bool Connected => Host.Settings.CalendarUrl.Length > 0;

    public CalendarService()
    {
        try { if (File.Exists(CachePath)) _events = Parse(File.ReadAllText(CachePath)); }
        catch (Exception ex) { App.Log(ex); }
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (!Connected) return;
        if (!force && DateTime.Now - _fetched < TimeSpan.FromMinutes(15)) return;
        _fetched = DateTime.Now;
        try
        {
            var url = Host.Settings.CalendarUrl.Trim();
            if (url.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[9..];
            var text = await Http.GetStringAsync(url);
            if (!text.Contains("BEGIN:VCALENDAR")) throw new InvalidDataException("That link isn't an iCal (.ics) calendar.");
            Directory.CreateDirectory(ClipboardService.DataDir);
            File.WriteAllText(CachePath, text);
            _events = Parse(text);
            LastError = "";
        }
        catch (Exception ex)
        {
            LastError = ex is InvalidDataException ? ex.Message : "Couldn't reach the calendar";
            App.Log(ex);
        }
        Changed?.Invoke();
    }

    public void Disconnect()
    {
        _events.Clear();
        try { File.Delete(CachePath); } catch { }
        Changed?.Invoke();
    }

    public IEnumerable<CalEvent> On(DateTime day)
    {
        var d0 = day.Date;
        var d1 = d0.AddDays(1);
        return _events.Where(e => e.Start < d1 && (e.End > d0 || e.Start >= d0))
                      .OrderBy(e => !e.AllDay).ThenBy(e => e.Start);
    }

    public bool HasEvents(DateTime day) => On(day).Any();

    /// <summary>A timed event starting within the window (or started in the last 5 minutes).</summary>
    public CalEvent? NextSoon(DateTime now, TimeSpan within) =>
        _events.Where(e => !e.AllDay && e.Start > now.AddMinutes(-5) && e.Start <= now + within)
               .OrderBy(e => e.Start).FirstOrDefault();

    // ---------------- iCal parsing ----------------

    sealed class Raw
    {
        public Dictionary<string, (string param, string value)> Props = new();
        public List<DateTime> ExDates = new();
    }

    static List<CalEvent> Parse(string ics)
    {
        var raws = new List<Raw>();
        Raw? cur = null;
        foreach (var line in Unfold(ics))
        {
            if (line == "BEGIN:VEVENT") { cur = new Raw(); continue; }
            if (line == "END:VEVENT") { if (cur != null) raws.Add(cur); cur = null; continue; }
            if (cur == null) continue;
            int colon = ColonIndex(line);
            if (colon < 0) continue;
            string head = line[..colon], value = line[(colon + 1)..];
            int semi = head.IndexOf(';');
            string key = (semi < 0 ? head : head[..semi]).ToUpperInvariant();
            string param = semi < 0 ? "" : head[(semi + 1)..];
            if (key == "EXDATE")
            {
                foreach (var v in value.Split(',')) cur.ExDates.Add(ParseDate(param, v).dt);
            }
            else cur.Props[key] = (param, value);
        }

        // Moved/cancelled single occurrences of a repeating event: skip them in the series.
        var overridden = new Dictionary<string, HashSet<DateTime>>();
        foreach (var r in raws.Where(r => r.Props.ContainsKey("RECURRENCE-ID") && r.Props.ContainsKey("UID")))
        {
            var uid = r.Props["UID"].value;
            if (!overridden.TryGetValue(uid, out var set)) overridden[uid] = set = new HashSet<DateTime>();
            var (p, v) = r.Props["RECURRENCE-ID"];
            set.Add(ParseDate(p, v).dt);
        }

        var from = DateTime.Today.AddDays(-40);
        var to = DateTime.Today.AddDays(90);
        var list = new List<CalEvent>();

        foreach (var r in raws)
        {
            if (!r.Props.TryGetValue("DTSTART", out var ds)) continue;
            if (r.Props.TryGetValue("STATUS", out var st) && st.value.Equals("CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;

            var (start, allDay) = ParseDate(ds.param, ds.value);
            DateTime end;
            if (r.Props.TryGetValue("DTEND", out var de)) end = ParseDate(de.param, de.value).dt;
            else if (r.Props.TryGetValue("DURATION", out var du)) end = start + ParseDuration(du.value);
            else end = allDay ? start.AddDays(1) : start.AddHours(1);
            var length = end - start;
            string title = r.Props.TryGetValue("SUMMARY", out var su) ? Unescape(su.value) : "(No title)";

            bool isOverride = r.Props.ContainsKey("RECURRENCE-ID");
            if (r.Props.TryGetValue("RRULE", out var rr) && !isOverride)
            {
                var skip = new HashSet<DateTime>(r.ExDates);
                if (r.Props.TryGetValue("UID", out var uid) && overridden.TryGetValue(uid.value, out var ov)) skip.UnionWith(ov);
                foreach (var occ in Expand(start, rr.value, from, to))
                    if (!skip.Contains(occ))
                        list.Add(new CalEvent { Title = title, Start = occ, End = occ + length, AllDay = allDay });
            }
            else if (end >= from && start <= to)
            {
                list.Add(new CalEvent { Title = title, Start = start, End = end, AllDay = allDay });
            }
        }
        return list;
    }

    static IEnumerable<DateTime> Expand(DateTime start, string rule, DateTime from, DateTime to)
    {
        var parts = rule.Split(';').Select(p => p.Split('=')).Where(p => p.Length == 2)
                        .ToDictionary(p => p[0].ToUpperInvariant(), p => p[1]);
        string freq = parts.GetValueOrDefault("FREQ", "");
        int interval = int.TryParse(parts.GetValueOrDefault("INTERVAL"), out var iv) && iv > 0 ? iv : 1;
        int? count = int.TryParse(parts.GetValueOrDefault("COUNT"), out var c) ? c : null;
        DateTime? until = parts.TryGetValue("UNTIL", out var u) ? ParseDate("", u).dt : null;
        var byDay = parts.TryGetValue("BYDAY", out var bd)
            ? bd.Split(',').Select(d => d.Length >= 2 ? d[^2..] : d).Select(ToDay).Where(d => d != null).Select(d => d!.Value).ToList()
            : new List<DayOfWeek>();

        int produced = 0, step = 0;
        var cursor = start;

        // Jump ahead for long-running daily/weekly series (only safe without COUNT).
        if (count == null && (freq == "DAILY" || freq == "WEEKLY") && start < from)
        {
            int days = freq == "DAILY" ? interval : 7 * interval;
            int jumps = (int)((from - start).TotalDays / days) - 1;
            if (jumps > 0) cursor = start.AddDays((double)jumps * days);
        }

        for (int guard = 0; guard < 2000; guard++)
        {
            IEnumerable<DateTime> candidates;
            if (freq == "WEEKLY" && byDay.Count > 0)
            {
                var monday = cursor.Date.AddDays(-(((int)cursor.DayOfWeek + 6) % 7));
                candidates = byDay.Select(d => monday.AddDays(((int)d + 6) % 7) + start.TimeOfDay)
                                  .Where(x => x >= start).OrderBy(x => x);
            }
            else candidates = new[] { cursor };

            foreach (var occ in candidates)
            {
                if (until != null && occ > until) yield break;
                if (count != null && produced >= count) yield break;
                produced++;
                if (occ > to) yield break;
                if (occ >= from) yield return occ;
            }

            step++;
            cursor = freq switch
            {
                "DAILY" => cursor.AddDays(interval),
                "WEEKLY" => cursor.AddDays(7 * interval),
                "MONTHLY" => start.AddMonths(step * interval),
                "YEARLY" => start.AddYears(step * interval),
                _ => DateTime.MaxValue,
            };
            if (cursor == DateTime.MaxValue) yield break;
        }
    }

    static DayOfWeek? ToDay(string d) => d.ToUpperInvariant() switch
    {
        "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday,
        "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday,
        "SU" => DayOfWeek.Sunday, _ => null,
    };

    static (DateTime dt, bool allDay) ParseDate(string param, string v)
    {
        v = v.Trim();
        bool allDay = param.Contains("VALUE=DATE", StringComparison.OrdinalIgnoreCase) && !param.Contains("DATE-TIME", StringComparison.OrdinalIgnoreCase) || v.Length == 8;
        if (allDay && DateTime.TryParseExact(v[..Math.Min(8, v.Length)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return (d, true);

        bool utc = v.EndsWith("Z");
        var core = utc ? v[..^1] : v;
        if (!DateTime.TryParseExact(core, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return (DateTime.MinValue, false);
        if (utc) return (DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToLocalTime(), false);

        var tzid = param.Split(';').FirstOrDefault(p => p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
        if (tzid != null)
        {
            try
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(tzid);
                return (TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), tz, TimeZoneInfo.Local), false);
            }
            catch { /* unknown zone: treat as local */ }
        }
        return (dt, false);
    }

    static TimeSpan ParseDuration(string v)
    {
        // e.g. PT1H30M, P1D
        var t = TimeSpan.Zero;
        var num = new StringBuilder();
        bool inTime = false;
        foreach (var ch in v.ToUpperInvariant())
        {
            if (char.IsDigit(ch)) { num.Append(ch); continue; }
            if (ch == 'T') { inTime = true; continue; }
            int n = num.Length > 0 ? int.Parse(num.ToString()) : 0;
            num.Clear();
            t += ch switch
            {
                'W' => TimeSpan.FromDays(7 * n),
                'D' => TimeSpan.FromDays(n),
                'H' => TimeSpan.FromHours(n),
                'M' when inTime => TimeSpan.FromMinutes(n),
                'S' => TimeSpan.FromSeconds(n),
                _ => TimeSpan.Zero,
            };
        }
        return t == TimeSpan.Zero ? TimeSpan.FromHours(1) : t;
    }

    static IEnumerable<string> Unfold(string ics)
    {
        var sb = new StringBuilder();
        foreach (var raw in ics.Replace("\r\n", "\n").Split('\n'))
        {
            if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t')) { sb.Append(raw, 1, raw.Length - 1); continue; }
            if (sb.Length > 0) yield return sb.ToString();
            sb.Clear().Append(raw);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    static int ColonIndex(string line)
    {
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return i;
        }
        return -1;
    }

    static string Unescape(string s) =>
        s.Replace("\\n", " ").Replace("\\N", " ").Replace("\\,", ",").Replace("\\;", ";").Replace("\\\\", "\\").Trim();
}
