namespace Ferry.Core;

/// <summary>The files a phone has chosen to let this PC view: names and sizes only, until some are copied.</summary>
sealed class SharedFiles
{
    public sealed record Item(string Path, long Size, long Changed);
    sealed record Known(int Batch, int Index, long Size, long Changed);

    readonly Lock _lock = new();
    readonly SortedDictionary<string, Known> _files = new(StringComparer.Ordinal);
    int _batch;
    public int Version { get; private set; }

    /// <summary>Adds one selection. Choosing the same folder again replaces it.</summary>
    public int Add(Item[] items)
    {
        lock (_lock)
        {
            var batch = ++_batch;
            var paths = items.Select(i => Names.Segments(i.Path)).ToList();
            var folders = paths.Where(p => p.Length > 1).Select(p => p[0] + "/").ToHashSet();
            foreach (var old in _files.Keys.Where(k => folders.Contains(k[..(k.IndexOf('/') + 1)])).ToList()) _files.Remove(old);
            for (var i = 0; i < items.Length; i++)
            {
                var path = string.Join('/', paths[i]);
                // Phones often give different photos the same name.
                var (stem, ext) = (path[..^Path.GetExtension(path).Length], Path.GetExtension(path));
                for (var n = 2; _files.TryGetValue(path, out var same) && (same.Batch == batch || same.Size != items[i].Size || same.Changed != items[i].Changed); n++) path = $"{stem} ({n}){ext}";
                _files[path] = new(batch, i, items[i].Size, items[i].Changed);
            }
            Version++;
            return batch;
        }
    }

    public List<PhoneEntry> List(string folder)
    {
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var (files, folders) = (new List<PhoneEntry>(), new Dictionary<string, (long Size, long Changed)>());
        lock (_lock)
            foreach (var (path, f) in _files)
            {
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var cut = path.IndexOf('/', prefix.Length);
                if (cut < 0) { files.Add(new(path[prefix.Length..], path, false, f.Size, f.Changed)); continue; }
                var name = path[prefix.Length..cut];
                var sum = folders.GetValueOrDefault(name);
                folders[name] = (sum.Size + f.Size, Math.Max(sum.Changed, f.Changed));
            }
        return [.. folders.Select(f => new PhoneEntry(f.Key, prefix + f.Key, true, f.Value.Size, f.Value.Changed)), .. files];
    }

    /// <summary>The files in a selection, where each goes on this PC, and where the phone's page can find it.</summary>
    public List<(string Relative, long Size, long Changed, int Batch, int Index)> Resolve(IEnumerable<string> chosen)
    {
        var (found, used) = (new List<(string, long, long, int, int)>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (_lock)
            foreach (var path in chosen)
            {
                var plain = path[(path.LastIndexOf('/') + 1)..];
                var isFile = _files.ContainsKey(path);
                var name = plain;
                for (var n = 2; !used.Add(name); n++) name = isFile ? $"{Path.GetFileNameWithoutExtension(plain)} ({n}){Path.GetExtension(plain)}" : $"{plain} ({n})";
                if (isFile) { var f = _files[path]; found.Add((name, f.Size, f.Changed, f.Batch, f.Index)); }
                else foreach (var (p, f) in _files)
                    if (p.StartsWith(path + "/", StringComparison.Ordinal)) found.Add((name + p[path.Length..], f.Size, f.Changed, f.Batch, f.Index));
            }
        return found;
    }
}
