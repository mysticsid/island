using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace Island.Services;

/// <summary>
/// Weather from Open-Meteo (free, no account, no key). Nothing is sent until you type a city;
/// after that only the city's coordinates are sent, at most every 30 minutes.
/// </summary>
public sealed class WeatherService
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public sealed record Now(double Temp, double Feels, int Code, double High, double Low, bool IsDay = true);

    public Now? Current { get; private set; }
    DateTime _fetched;

    public static async Task<(string name, double lat, double lon)?> GeocodeAsync(string city)
    {
        try
        {
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=en&format=json";
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            if (!doc.RootElement.TryGetProperty("results", out var res) || res.GetArrayLength() == 0) return null;
            var r = res[0];
            string name = r.GetProperty("name").GetString() ?? city;
            return (name, r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble());
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    public async Task<Now?> RefreshAsync(Settings s, bool force = false)
    {
        if (s.WeatherCity.Length == 0) return null;
        if (!force && Current != null && DateTime.Now - _fetched < TimeSpan.FromMinutes(30)) return Current;
        try
        {
            string lat = s.WeatherLat.ToString(CultureInfo.InvariantCulture), lon = s.WeatherLon.ToString(CultureInfo.InvariantCulture);
            var url = $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}" +
                      "&current=temperature_2m,apparent_temperature,weather_code,is_day" +
                      "&daily=temperature_2m_max,temperature_2m_min&forecast_days=1&timezone=auto";
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
            var cur = doc.RootElement.GetProperty("current");
            var daily = doc.RootElement.GetProperty("daily");
            Current = new Now(
                cur.GetProperty("temperature_2m").GetDouble(),
                cur.GetProperty("apparent_temperature").GetDouble(),
                cur.GetProperty("weather_code").GetInt32(),
                daily.GetProperty("temperature_2m_max")[0].GetDouble(),
                daily.GetProperty("temperature_2m_min")[0].GetDouble(),
                !cur.TryGetProperty("is_day", out var day) || day.GetInt32() == 1);
            _fetched = DateTime.Now;
        }
        catch (Exception ex) { App.Log(ex); }
        return Current;
    }

    /// <summary>WMO weather code → words + an icon from the Segoe icon font.</summary>
    /// <summary>At night a clear sky shows the moon, not the sun.</summary>
    public static (string text, string glyph) Describe(int code, bool isDay) =>
        !isDay && code is 0 or 1 ? (code == 0 ? "Clear night" : "Mostly clear", "") : Describe(code);

    public static (string text, string glyph) Describe(int code) => code switch
    {
        0 => ("Clear", ""),
        1 => ("Mostly clear", ""),
        2 => ("Partly cloudy", ""),
        3 => ("Cloudy", ""),
        45 or 48 => ("Fog", ""),
        >= 51 and <= 57 => ("Drizzle", ""),
        >= 61 and <= 67 => ("Rain", ""),
        >= 71 and <= 77 => ("Snow", ""),
        >= 80 and <= 82 => ("Showers", ""),
        >= 95 => ("Thunderstorm", ""),
        _ => ("—", ""),
    };
}
