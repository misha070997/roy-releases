using System.Text.Json;

namespace Roy.Core.Sync;

/// <summary>Запись индекса: один файл (или «надгробие» удалённого файла).</summary>
public sealed class IndexEntry
{
    /// <summary>Относительный путь с разделителем '/'.</summary>
    public string Path { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Время изменения, мс Unix UTC.</summary>
    public long MtimeMs { get; set; }
    /// <summary>SHA-256 содержимого (hex). Пусто у удалённых.</summary>
    public string Hash { get; set; } = "";
    public bool Deleted { get; set; }
    /// <summary>Номер версии (часы Лэмпорта): чем больше, тем новее.</summary>
    public long Version { get; set; }
    /// <summary>Узел, на котором сделано изменение.</summary>
    public string Origin { get; set; } = "";

    /// <summary>Векторные часы: узел → номер его правки (этап 3). Пусто у записей старого формата.</summary>
    public Dictionary<string, long> Vv { get; set; } = new();

    public IndexEntry Clone()
    {
        var c = (IndexEntry)MemberwiseClone();
        c.Vv = new Dictionary<string, long>(Vv);
        return c;
    }

    /// <summary>a новее b? При равной версии побеждает узел с «большим» именем — одинаково на всех узлах.</summary>
    public static bool IsNewer(IndexEntry a, IndexEntry b) =>
        a.Version > b.Version || (a.Version == b.Version && string.CompareOrdinal(a.Origin, b.Origin) > 0);
}

public sealed class FolderIndexData
{
    public string FolderId { get; set; } = "";
    public long Clock { get; set; }
    public List<IndexEntry> Entries { get; set; } = new();
}

/// <summary>Индекс одной папки синхронизации. Хранится в state/&lt;id&gt;.index.json.</summary>
public sealed class FolderIndex
{
    private readonly Dictionary<string, IndexEntry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private long _clock;
    private bool _dirty;

    public string FolderId { get; }
    public string FilePath { get; }

    private FolderIndex(string folderId, string filePath)
    {
        FolderId = folderId;
        FilePath = filePath;
    }

    public static FolderIndex Load(string folderId, string stateDir)
    {
        var idx = new FolderIndex(folderId, System.IO.Path.Combine(stateDir, $"{folderId}.index.json"));
        if (!File.Exists(idx.FilePath)) return idx;
        try
        {
            var data = JsonSerializer.Deserialize(File.ReadAllText(idx.FilePath), RoyJsonContext.Default.FolderIndexData);
            if (data is null) return idx;
            idx._clock = data.Clock;
            foreach (var e in data.Entries) idx._map[e.Path] = e;
        }
        catch (JsonException)
        {
            // Повреждённый индекс: начинаем заново, файлы будут пересчитаны при сканировании.
        }
        return idx;
    }

    public void Save()
    {
        FolderIndexData data;
        lock (_lock)
        {
            if (!_dirty) return;
            data = SnapshotUnlocked();
            _dirty = false;
        }
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, RoyJsonContext.Default.FolderIndexData));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public FolderIndexData Snapshot()
    {
        lock (_lock) return SnapshotUnlocked();
    }

    private FolderIndexData SnapshotUnlocked() => new()
    {
        FolderId = FolderId,
        Clock = _clock,
        Entries = _map.Values.Select(e => e.Clone()).ToList(),
    };

    public IndexEntry? Get(string path)
    {
        lock (_lock) return _map.TryGetValue(path, out var e) ? e.Clone() : null;
    }

    public void Put(IndexEntry e)
    {
        lock (_lock)
        {
            _map[e.Path] = e.Clone();
            if (e.Version > _clock) _clock = e.Version;
            _dirty = true;
        }
    }

    public long NextVersion()
    {
        lock (_lock)
        {
            _dirty = true;
            return ++_clock;
        }
    }

    /// <summary>Учесть часы другого узла, чтобы наши следующие правки были новее.</summary>
    public void Observe(long clock)
    {
        lock (_lock)
        {
            if (clock > _clock) { _clock = clock; _dirty = true; }
        }
    }

    public List<IndexEntry> LiveEntries()
    {
        lock (_lock) return _map.Values.Where(e => !e.Deleted).Select(e => e.Clone()).ToList();
    }

    public int LiveCount
    {
        get { lock (_lock) return _map.Values.Count(e => !e.Deleted); }
    }
}
