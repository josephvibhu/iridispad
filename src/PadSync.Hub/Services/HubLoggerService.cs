using System.Collections.Concurrent;
using PadSync.Hub.Models;

namespace PadSync.Hub.Services;

public sealed class HubLoggerService
{
    private readonly ConcurrentQueue<HubLogEntry> _entries = new();
    private const int MaxEntries = 150;

    public event Action<HubLogEntry>? OnLogAdded;

    public void Log(string level, string category, string message)
    {
        var entry = new HubLogEntry(DateTimeOffset.UtcNow, level, category, message);
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries && _entries.TryDequeue(out _)) { }
        Console.WriteLine($"[{entry.Timestamp:HH:mm:ss}] [{level}] [{category}] {message}");
        OnLogAdded?.Invoke(entry);
    }

    public void Info(string category, string message) => Log("INFO", category, message);
    public void Warn(string category, string message) => Log("WARN", category, message);
    public void Error(string category, string message) => Log("ERROR", category, message);
    public void Success(string category, string message) => Log("OK", category, message);

    public List<HubLogEntry> GetRecent(int count = 60)
    {
        return _entries.Reverse().Take(count).Reverse().ToList();
    }
}
