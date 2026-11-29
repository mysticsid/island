using System;

namespace Island.Services;

/// <summary>Focus / break countdown. Ticked once a second by the island.</summary>
public sealed class FocusService
{
    DateTime _endsAt;

    public bool Running { get; private set; }
    public bool Paused { get; private set; }
    public bool IsBreak { get; private set; }
    public TimeSpan Total { get; private set; } = TimeSpan.FromMinutes(25);
    public TimeSpan Remaining { get; private set; } = TimeSpan.FromMinutes(25);

    public double Progress => Total.TotalSeconds > 0 ? 1 - Remaining.TotalSeconds / Total.TotalSeconds : 0;
    public string Label => IsBreak ? "Break" : "Focus";

    public event Action? Changed;
    public event Action? Finished;

    public void Start(int minutes, bool isBreak)
    {
        Total = Remaining = TimeSpan.FromMinutes(minutes);
        _endsAt = DateTime.Now + Total;
        IsBreak = isBreak;
        Running = true;
        Paused = false;
        Changed?.Invoke();
    }

    public void Pause()
    {
        if (!Running || Paused) return;
        Remaining = _endsAt - DateTime.Now;
        Paused = true;
        Changed?.Invoke();
    }

    public void Resume()
    {
        if (!Running || !Paused) return;
        _endsAt = DateTime.Now + Remaining;
        Paused = false;
        Changed?.Invoke();
    }

    public void Stop(int resetMinutes)
    {
        Running = Paused = false;
        Total = Remaining = TimeSpan.FromMinutes(resetMinutes);
        Changed?.Invoke();
    }

    public void Tick()
    {
        if (!Running || Paused) return;
        Remaining = _endsAt - DateTime.Now;
        if (Remaining <= TimeSpan.Zero)
        {
            Remaining = TimeSpan.Zero;
            Running = false;
            Changed?.Invoke();
            Finished?.Invoke();
            return;
        }
        Changed?.Invoke();
    }

    public static string Fmt(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
}
