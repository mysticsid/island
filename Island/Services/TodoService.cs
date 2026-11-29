using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Island.Services;

public sealed class TodoItem : INotifyPropertyChanged
{
    public string Text { get; set; } = "";
    bool _done;
    public bool Done
    {
        get => _done;
        set { if (_done == value) return; _done = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Done))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Tiny to-do list for the Widgets tab, saved in data\todos.json.</summary>
public sealed class TodoService
{
    static string JsonPath => Path.Combine(ClipboardService.DataDir, "todos.json");

    public ObservableCollection<TodoItem> Items { get; } = new();

    public TodoService()
    {
        try
        {
            if (File.Exists(JsonPath))
                foreach (var t in JsonSerializer.Deserialize<List<TodoItem>>(File.ReadAllText(JsonPath)) ?? new())
                    Add(t, save: false);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        Add(new TodoItem { Text = text.Trim() }, save: true);
    }

    void Add(TodoItem t, bool save)
    {
        t.PropertyChanged += (_, _) => Save();
        Items.Add(t);
        if (save) Save();
    }

    public void Remove(TodoItem t)
    {
        Items.Remove(t);
        Save();
    }

    public void ClearDone()
    {
        foreach (var t in Items.Where(t => t.Done).ToList()) Items.Remove(t);
        Save();
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(ClipboardService.DataDir);
            File.WriteAllText(JsonPath, JsonSerializer.Serialize(Items.ToList()));
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
