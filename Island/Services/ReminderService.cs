using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Island.Services;

public enum Repeat { None, Daily, Weekdays, Weekly, Interval }

public sealed class Reminder : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Text { get; set; } = "";
    DateTime _due;
    public DateTime Due
    {
        get => _due;
        set { _due = value; Raise(nameof(Due)); Raise(nameof(WhenText)); }
    }
    public Repeat Repeat { get; set; }
    public int EveryMinutes { get; set; }   // for Repeat.Interval ("every 2 hours")

    [JsonIgnore] public string WhenText => ReminderService.FormatWhen(Due);
    [JsonIgnore] public bool Repeats => Repeat != Repeat.None;
    [JsonIgnore] public string RepeatText => ReminderService.RepeatLabel(Repeat, EveryMinutes);

    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>Problem: something that looked like a time but can't be one ("25pm"), shown instead of guessing.</summary>
public sealed record ParseResult(string Text, DateTime? When, Repeat Repeat, int EveryMinutes = 0, string? Problem = null);

/// <summary>Reminders that understand plain English ("call mom at 6pm", "stretch every day 4pm", "in 20 min").</summary>
public sealed class ReminderService
{
    static string JsonPath => Path.Combine(ClipboardService.DataDir, "reminders.json");
    static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public ObservableCollection<Reminder> Items { get; } = new();
    readonly HashSet<string> _alerting = new();

    public ReminderService() => Load();

    public Reminder Add(string text, DateTime due, Repeat repeat, int everyMinutes = 0)
    {
        var r = new Reminder { Text = text, Due = due, Repeat = repeat, EveryMinutes = everyMinutes };
        Items.Add(r);
        Sort();
        Save();
        return r;
    }

    /// <summary>Reminders that are due now and not already showing.</summary>
    public List<Reminder> TakeDue(DateTime now)
    {
        var due = Items.Where(r => r.Due <= now && !_alerting.Contains(r.Id)).ToList();
        foreach (var r in due) _alerting.Add(r.Id);
        return due;
    }

    public void Snooze(Reminder r, TimeSpan by)
    {
        _alerting.Remove(r.Id);
        r.Due = DateTime.Now + by;
        Sort();
        Save();
    }

    public void Done(Reminder r)
    {
        _alerting.Remove(r.Id);
        if (r.Repeat == Repeat.None) Items.Remove(r);
        else
        {
            var next = r.Due;
            if (r.Repeat == Repeat.Interval) next = DateTime.Now.AddMinutes(Math.Max(1, r.EveryMinutes)); // counts from when you tick it
            else do next = NextOccurrence(next, r.Repeat); while (next <= DateTime.Now);
            r.Due = next;
            Sort();
        }
        Save();
    }

    public void Delete(Reminder r)
    {
        _alerting.Remove(r.Id);
        Items.Remove(r);
        Save();
    }

    public IEnumerable<Reminder> On(DateTime day) => Items.Where(r => r.Due.Date == day.Date);

    void Sort()
    {
        var sorted = Items.OrderBy(r => r.Due).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            int at = Items.IndexOf(sorted[i]);
            if (at != i) Items.Move(at, i);
        }
    }

    static DateTime NextOccurrence(DateTime d, Repeat r) => r switch
    {
        Repeat.Daily => d.AddDays(1),
        Repeat.Weekly => d.AddDays(7),
        Repeat.Weekdays => d.DayOfWeek switch
        {
            DayOfWeek.Friday => d.AddDays(3),
            DayOfWeek.Saturday => d.AddDays(2),
            _ => d.AddDays(1),
        },
        _ => d,
    };

    void Load()
    {
        try
        {
            if (!File.Exists(JsonPath)) return;
            var list = JsonSerializer.Deserialize<List<Reminder>>(File.ReadAllText(JsonPath), Json);
            if (list != null) foreach (var r in list.OrderBy(r => r.Due)) Items.Add(r);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(ClipboardService.DataDir);
            File.WriteAllText(JsonPath, JsonSerializer.Serialize(Items.ToList(), Json));
        }
        catch (Exception ex) { App.Log(ex); }
    }

    // ---------------- text formatting ----------------

    public static string FormatWhen(DateTime d)
    {
        var today = DateTime.Today;
        string time = d.ToString("h:mm tt", CultureInfo.InvariantCulture);
        if (d.Date == today) return $"Today {time}";
        if (d.Date == today.AddDays(1)) return $"Tomorrow {time}";
        if (d.Date < today) return $"{d:ddd d MMM} {time}";
        if (d.Date < today.AddDays(7)) return $"{d:dddd} {time}";
        return $"{d:ddd d MMM} {time}";
    }

    public static string RepeatLabel(Repeat r, int everyMinutes = 0) => r switch
    {
        Repeat.Daily => "every day",
        Repeat.Weekdays => "weekdays",
        Repeat.Weekly => "every week",
        Repeat.Interval => everyMinutes % 60 == 0
            ? (everyMinutes == 60 ? "every hour" : $"every {everyMinutes / 60} hours")
            : $"every {everyMinutes} min",
        _ => "",
    };

    static readonly string[] Months = { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" };
    const string MonthPattern = @"(jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?";
    static int MonthFrom(string s) => Array.FindIndex(Months, m => s.ToLowerInvariant().StartsWith(m)) + 1;

    /// <summary>The next date with this day (and month, if given), today included.</summary>
    static DateTime? NextDate(DateTime today, int day, int month)
    {
        if (day < 1 || day > 31) return null;
        for (int i = 0; i < 24; i++)
        {
            var first = new DateTime(today.Year, today.Month, 1).AddMonths(i);
            if (month > 0 && first.Month != month) continue;
            if (day > DateTime.DaysInMonth(first.Year, first.Month)) continue; // "31st" skips short months
            var d = first.AddDays(day - 1);
            if (d >= today) return d;
        }
        return null;
    }

    // ---------------- plain-English parser ----------------

    const RegexOptions I = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly string[] DayNames = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };
    const string DayPattern = @"(sun|mon|tue|tues|wed|thu|thur|thurs|fri|sat)(?:day|nesday|rsday|urday|sday)?";

    static DayOfWeek DayFrom(string s) => (DayOfWeek)Array.FindIndex(DayNames, d => s.ToLowerInvariant().StartsWith(d));

    public static ParseResult Parse(string input, DateTime now)
    {
        string s = " " + input.Trim() + " ";
        Repeat repeat = Repeat.None;
        DateTime? date = null, absolute = null;
        int? hour = null, minute = null;
        bool? pm = null;
        bool tonight = false;

        bool Take(string pattern, out Match m)
        {
            m = Regex.Match(s, pattern, I);
            if (!m.Success) return false;
            s = s.Remove(m.Index, m.Length).Insert(m.Index, " ");
            return true;
        }

        int everyMin = 0;
        string? problem = null;

        // repeats
        if (Take(@"\bevery\s+(\d+)\s*(m|min|mins|minute|minutes|h|hr|hrs|hour|hours)\b", out var iv))
        {
            int n = int.Parse(iv.Groups[1].Value);
            everyMin = char.ToLowerInvariant(iv.Groups[2].Value[0]) == 'h' ? n * 60 : n;
            if (everyMin < 1 || everyMin > 24 * 60) { problem = $"“{iv.Value.Trim()}” is too often or too rare"; everyMin = 0; }
            else repeat = Repeat.Interval;
        }
        else if (Take(@"\b(every\s+hour|hourly)\b", out _)) { repeat = Repeat.Interval; everyMin = 60; }
        else if (Take(@"\bevery\s+half\s+(an\s+)?hour\b", out _)) { repeat = Repeat.Interval; everyMin = 30; }
        else if (Take(@"\b(every\s*day|daily|everyday|roz)\b", out _)) repeat = Repeat.Daily;
        else if (Take(@"\b(every\s*weekday|weekdays|on\s+weekdays)\b", out _)) repeat = Repeat.Weekdays;
        else if (Take(@"\bevery\s+" + DayPattern + @"\b", out var ed))
        {
            repeat = Repeat.Weekly;
            date = NextDay(now.Date, DayFrom(ed.Groups[1].Value), true);
        }
        else if (Take(@"\b(every\s*week|weekly)\b", out _)) repeat = Repeat.Weekly;

        // relative: in 20 min / in 2 hours / in an hour
        if (Take(@"\bin\s+(\d+(?:\.\d+)?)\s*(m|min|mins|minute|minutes|h|hr|hrs|hour|hours|d|day|days)\b", out var rel))
        {
            double n = double.Parse(rel.Groups[1].Value, CultureInfo.InvariantCulture);
            char u = char.ToLowerInvariant(rel.Groups[2].Value[0]);
            if (n <= 0 || (u == 'd' && n > 3650)) problem = $"“{rel.Value.Trim()}” isn't a time in the future";
            else absolute = u == 'm' ? now.AddMinutes(n) : u == 'h' ? now.AddHours(n) : now.AddDays(n);
        }
        else if (Take(@"\bin\s+half\s+an?\s+hour\b", out _)) absolute = now.AddMinutes(30);
        else if (Take(@"\bin\s+(an|a|one)\s+hour\b", out _)) absolute = now.AddHours(1);

        // days
        if (Take(@"\btomorrow\b|\btmrw\b|\bkal\b", out _)) date = now.Date.AddDays(1);
        else if (Take(@"\btonight\b", out _)) { date = now.Date; tonight = true; }
        else if (Take(@"\btoday\b|\baaj\b", out _)) date = now.Date;
        else if (Take(@"\b(?:on\s+)?(next\s+)?" + DayPattern + @"\b", out var dm))
            date = NextDay(now.Date, DayFrom(dm.Groups[2].Value), false);

        // dates: "on 31st", "5 dec", "dec 5", "the 3rd of jan"
        if (date == null)
        {
            bool dateWords = true;
            if (Take(@"\b(?:on\s+)?(?:the\s+)?(\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?" + MonthPattern + @"(?=\s)", out var dmy))
                date = NextDate(now.Date, int.Parse(dmy.Groups[1].Value), MonthFrom(dmy.Groups[2].Value));
            else if (Take(@"\b(?:on\s+)?" + MonthPattern + @"\s+(\d{1,2})(?:st|nd|rd|th)?\b", out var mdy))
                date = NextDate(now.Date, int.Parse(mdy.Groups[2].Value), MonthFrom(mdy.Groups[1].Value));
            else if (Take(@"\b(?:on\s+)?(?:the\s+)?(\d{1,2})(st|nd|rd|th)\b", out var dth))
                date = NextDate(now.Date, int.Parse(dth.Groups[1].Value), 0);
            else dateWords = false;
            if (date == null && dateWords) problem = "That date doesn't exist";
        }

        // times (impossible ones like "25pm" are reported, not guessed)
        bool ValidTime(int h, int m, bool twelveHour) => m is >= 0 and < 60 && (twelveHour ? h is >= 1 and <= 12 : h is >= 0 and <= 23);
        if (Take(@"\b(?:at\s+)?(\d{1,2})(?::|\.)?(\d{2})?\s*(am|pm|a\.m\.|p\.m\.)", out var tm))
        {
            int h = int.Parse(tm.Groups[1].Value), mi = tm.Groups[2].Success ? int.Parse(tm.Groups[2].Value) : 0;
            if (ValidTime(h, mi, true)) { hour = h; minute = mi; pm = tm.Groups[3].Value.ToLowerInvariant().StartsWith("p"); }
            else problem = $"“{tm.Value.Trim()}” isn't a time";
        }
        else if (Take(@"\b(\d{1,2})(?:[:.](\d{2}))?\s*baje\b", out var bj))
        {
            int h = int.Parse(bj.Groups[1].Value), mi = bj.Groups[2].Success ? int.Parse(bj.Groups[2].Value) : 0;
            if (ValidTime(h, mi, false)) { hour = h; minute = mi; } else problem = $"“{bj.Value.Trim()}” isn't a time";
        }
        else if (Take(@"\bat\s+(\d{1,2})(?::|\.)(\d{2})\b|\bat\s+(\d{1,2})\b", out var at))
        {
            int h = int.Parse(at.Groups[1].Success ? at.Groups[1].Value : at.Groups[3].Value), mi = at.Groups[2].Success ? int.Parse(at.Groups[2].Value) : 0;
            if (ValidTime(h, mi, false)) { hour = h; minute = mi; } else problem = $"“{at.Value.Trim()}” isn't a time";
        }
        else if (Take(@"\b(\d{1,2}):(\d{2})\b", out var hm))
        {
            int h = int.Parse(hm.Groups[1].Value), mi = int.Parse(hm.Groups[2].Value);
            if (ValidTime(h, mi, false)) { hour = h; minute = mi; } else problem = $"“{hm.Value.Trim()}” isn't a time";
        }
        else if (Take(@"\bnoon\b", out _)) { hour = 12; minute = 0; pm = true; }
        else if (Take(@"\bmidnight\b", out _)) { hour = 0; minute = 0; pm = false; date ??= now.Date.AddDays(1); }
        else if (Take(@"\b(in\s+the\s+)?morning\b|\bsubah\b", out _)) { hour = 9; minute = 0; pm = false; }
        else if (Take(@"\b(in\s+the\s+)?afternoon\b", out _)) { hour = 3; minute = 0; pm = true; }
        else if (Take(@"\b(in\s+the\s+)?evening\b|\bshaam\b", out _)) { hour = 6; minute = 0; pm = true; }
        else if (Take(@"\bdopahar\b", out _)) { hour = 2; minute = 0; pm = true; }
        else if (Take(@"\braat\b|\bat\s+night\b", out _)) { hour = 9; minute = 0; pm = true; }

        // a part of the day next to a clock time: "kal subah 9 baje", "7 in the evening"
        if (hour != null && pm == null && hour is >= 1 and <= 12)
        {
            if (Take(@"\b(in\s+the\s+)?morning\b|\bsubah\b", out _)) pm = false;
            else if (Take(@"\b(in\s+the\s+)?(afternoon|evening)\b|\bshaam\b|\bdopahar\b|\braat\b|\bat\s+night\b", out _)) pm = true;
        }
        Take(@"\bko\b", out _); // Hinglish filler: "kal ko"

        if (problem != null) return new ParseResult(Tidy(s), null, repeat, everyMin, problem);

        DateTime? when = absolute;
        if (when == null && repeat == Repeat.Interval && date == null && hour == null) when = now.AddMinutes(everyMin);
        if (when == null && (date != null || hour != null))
        {
            var day = date ?? now.Date;
            if (hour == null) { hour = tonight ? 20 : 9; minute = 0; pm = null; }
            int h = hour.Value % 24;
            if (pm == true && h < 12) h += 12;
            if (pm == false && h == 12) h = 0;
            var candidate = day.AddHours(h).AddMinutes(minute ?? 0);
            if (pm == null && hour is >= 1 and <= 11)
            {
                // "at 5": pick the next 5 o'clock that makes sense
                if (tonight || hour <= 6) candidate = candidate.AddHours(12);
                else if (date == null && candidate <= now && candidate.AddHours(12) > now) candidate = candidate.AddHours(12);
            }
            if (date == null && candidate <= now) candidate = candidate.AddDays(1);
            when = candidate;
        }

        return new ParseResult(Tidy(s), when, repeat, everyMin);
    }

    /// <summary>What's left once the time words are taken out becomes the reminder's title.</summary>
    static string Tidy(string s)
    {
        string text = Regex.Replace(s, @"^\s*(please\s+)?(remind\s+me\s+(to\s+)?|reminder\s*:?\s*|to\s+)", "", I);
        text = Regex.Replace(text, @"\s+(at|on|in|by|for|the)\s*$", "", I);
        text = Regex.Replace(text, @"\s{2,}", " ").Trim(' ', ',', '.', '-');
        if (text.Length > 0) text = char.ToUpper(text[0]) + text[1..];
        return text;
    }

    static DateTime NextDay(DateTime from, DayOfWeek day, bool allowToday)
    {
        int diff = ((int)day - (int)from.DayOfWeek + 7) % 7;
        if (diff == 0 && !allowToday) diff = 7;
        return from.AddDays(diff);
    }
}
