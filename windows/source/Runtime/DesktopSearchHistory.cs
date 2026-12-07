using System.Text.Json;
using EmbyDesktop.Core.Models;

namespace Yingyu.Update;

internal static class DesktopSearchHistory
{
    const int MaxItems = 16;
    static readonly object Sync = new();
    static Dictionary<string, List<string>>? store;

    static string FilePath => Path.Combine(CachePaths.UserDataRoot, "search-history.json");

    static string Scope(EmbySession? session)
        => session is null ? "default" : $"{session.ServerId}|{session.UserId}";

    static Dictionary<string, List<string>> Load()
    {
        if (store is not null) return store;
        try
        {
            if (File.Exists(FilePath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(File.ReadAllText(FilePath));
                if (data is not null)
                    return store = new Dictionary<string, List<string>>(data, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return store = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    }

    static void Persist(Dictionary<string, List<string>> data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, FilePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static IReadOnlyList<string> Read(EmbySession? session)
    {
        if (!DesktopTheme.Options.SearchHistoryEnabled) return Array.Empty<string>();
        lock (Sync)
        {
            var data = Load();
            return data.TryGetValue(Scope(session), out var list) ? list.ToArray() : Array.Empty<string>();
        }
    }

    internal static void Record(EmbySession? session, string? query)
    {
        if (!DesktopTheme.Options.SearchHistoryEnabled) return;
        string term = (query ?? "").Trim();
        if (term.Length == 0 || term.Length > 100) return;
        lock (Sync)
        {
            var data = Load();
            string key = Scope(session);
            if (!data.TryGetValue(key, out var list))
            {
                list = [];
                data[key] = list;
            }
            list.RemoveAll(existing => string.Equals(existing, term, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, term);
            if (list.Count > MaxItems) list.RemoveRange(MaxItems, list.Count - MaxItems);
            Persist(data);
        }
    }

    internal static void Remove(EmbySession? session, string term)
    {
        lock (Sync)
        {
            var data = Load();
            if (data.TryGetValue(Scope(session), out var list)
                && list.RemoveAll(existing => string.Equals(existing, term, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Persist(data);
            }
        }
    }

    internal static void Clear(EmbySession? session = null)
    {
        lock (Sync)
        {
            var data = Load();
            if (session is null) data.Clear();
            else data.Remove(Scope(session));
            Persist(data);
        }
    }
}
