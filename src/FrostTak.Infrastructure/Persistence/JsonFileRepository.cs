using System.Text.Json;

namespace FrostTak.Infrastructure.Persistence;

/// <summary>
/// Minimal disk-backed collection store: the whole list lives in one JSON file
/// under the data dir. Used for the update-server package index and device
/// profiles so adding those contexts needs no database migration — EnsureCreated
/// cannot add tables to an existing database, and these collections are tiny and
/// admin-paced. Thread-safe via a single gate; every mutation rewrites the file.
/// </summary>
public sealed class JsonFileRepository<T>(string path)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private readonly Lock _gate = new();

    public IReadOnlyList<T> List()
    {
        lock (_gate)
        {
            return [.. Load()];
        }
    }

    public void Add(T item)
    {
        lock (_gate)
        {
            var all = Load();
            all.Add(item);
            Save(all);
        }
    }

    /// <summary>Remove every item matching <paramref name="predicate"/>; true when something was removed.</summary>
    public bool Remove(Predicate<T> predicate)
    {
        lock (_gate)
        {
            var all = Load();
            var removed = all.RemoveAll(predicate) > 0;
            if (removed)
            {
                Save(all);
            }

            return removed;
        }
    }

    /// <summary>Replace the first item matching <paramref name="predicate"/>; true when found.</summary>
    public bool Update(Predicate<T> predicate, Func<T, T> mutate)
    {
        lock (_gate)
        {
            var all = Load();
            var index = all.FindIndex(predicate);
            if (index < 0)
            {
                return false;
            }

            all[index] = mutate(all[index]);
            Save(all);
            return true;
        }
    }

    // Read-through on purpose: several endpoint groups hold their own instance
    // over the same file, so an in-memory cache would go stale across writers.
    // The collections are tiny and admin-paced; rereading is cheap and correct.
    private List<T> Load() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? []
            : [];

    private void Save(List<T> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(all, Options));
    }
}
