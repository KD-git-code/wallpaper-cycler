using System.IO;

namespace WallpaperCycle.Services;

internal sealed class WallpaperLibrary
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".jfif", ".webp", ".tif", ".tiff"
    };

    private const int MaxHistory = 50;

    private readonly AppSettings _settings;
    private readonly object _gate = new();
    private List<string> _folderFiles = [];
    private List<string> _files = [];
    private Queue<string> _shuffleBag = new();
    private string[] _shuffleBagSignature = [];
    private string? _shuffleBagBucket;
    private readonly List<string> _history = new();

    public WallpaperLibrary(AppSettings settings)
    {
        _settings = settings;
        Refresh();
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _files.Count;
        }
    }

    public void Refresh()
    {
        var folder = _settings.WallpaperFolder;
        var folderFiles = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                folderFiles.AddRange(Directory.EnumerateFiles(folder)
                    .Where(path => Extensions.Contains(Path.GetExtension(path)))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to enumerate wallpapers", ex);
        }

        List<string> activeFiles = folderFiles;
        var activeBucketName = _settings.ActiveBucketName;
        if (!string.IsNullOrWhiteSpace(activeBucketName) && _settings.Buckets is not null)
        {
            var bucket = _settings.Buckets.FirstOrDefault(b =>
                string.Equals(b.Name, activeBucketName, StringComparison.OrdinalIgnoreCase));
            if (bucket is not null)
            {
                activeFiles = bucket.Paths
                    .Where(p => !string.IsNullOrWhiteSpace(p)
                                && Extensions.Contains(Path.GetExtension(p))
                                && File.Exists(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        lock (_gate)
        {
            _folderFiles = folderFiles;
            _files = activeFiles;

            var bucketChanged = !string.Equals(_shuffleBagBucket, activeBucketName, StringComparison.OrdinalIgnoreCase);
            var setChanged = _shuffleBagSignature.Length != activeFiles.Count
                             || !_shuffleBagSignature.SequenceEqual(activeFiles, StringComparer.OrdinalIgnoreCase);
            if (bucketChanged || setChanged)
            {
                _shuffleBag.Clear();
                _shuffleBagSignature = [];
                _shuffleBagBucket = activeBucketName;
            }
        }
    }

    public void ResetShuffleBag()
    {
        lock (_gate)
        {
            _shuffleBag.Clear();
            _shuffleBagSignature = [];
        }
    }

    public IReadOnlyList<string> GetAll()
    {
        Refresh();
        lock (_gate)
            return _files.ToList();
    }

    public IReadOnlyList<string> GetAllInFolder()
    {
        Refresh();
        lock (_gate)
            return _folderFiles.ToList();
    }

    public string? PickNext(string? currentPath)
    {
        Refresh();
        lock (_gate)
        {
            if (_files.Count == 0)
                return null;

            if (_files.Count == 1)
                return _files[0];

            if (_settings.Shuffle)
            {
                var attempts = 0;
                while (attempts++ < 2)
                {
                    if (_shuffleBag.Count == 0)
                        RefillShuffleBagLocked(_files, currentPath);

                    while (_shuffleBag.Count > 0)
                    {
                        var next = _shuffleBag.Dequeue();
                        if (!PathsEqual(next, currentPath))
                            return next;
                    }
                }

                var fallback = _files.FirstOrDefault(p => !PathsEqual(p, currentPath));
                return fallback ?? _files[0];
            }

            var index = 0;
            if (!string.IsNullOrWhiteSpace(currentPath))
            {
                var current = _files.FindIndex(path => PathsEqual(path, currentPath));
                index = current >= 0 ? (current + 1) % _files.Count : 0;
                return _files[index];
            }

            return _files[index];
        }
    }

    public string? PickNextExcluding(string? currentPath, IReadOnlyCollection<string> exclude)
    {
        Refresh();
        lock (_gate)
        {
            if (_files.Count == 0)
                return null;

            if (_files.Count == 1)
                return _files[0];

            var candidates = _files
                .Where(p => !PathsEqual(p, currentPath) && !exclude.Any(ex => PathsEqual(p, ex)))
                .ToList();

            if (candidates.Count == 0)
            {
                candidates = _files.Where(p => !PathsEqual(p, currentPath)).ToList();
                if (candidates.Count == 0)
                    return _files[0];
            }

            if (_settings.Shuffle)
                return candidates[Random.Shared.Next(candidates.Count)];

            return candidates[0];
        }
    }

    public void RecordShown(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        lock (_gate)
        {
            if (_history.Count > 0 && PathsEqual(_history[^1], path))
                return;

            _history.Add(path);
            while (_history.Count > MaxHistory)
                _history.RemoveAt(0);
        }
    }

    public string? PickPrevious(string? currentPath)
    {
        lock (_gate)
        {
            while (_history.Count > 0)
            {
                var candidate = _history[^1];
                _history.RemoveAt(_history.Count - 1);

                if (PathsEqual(candidate, currentPath))
                    continue;

                if (File.Exists(candidate))
                    return candidate;
            }

            return null;
        }
    }

    private void RefillShuffleBagLocked(List<string> snapshot, string? currentPath)
    {
        var list = snapshot.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }

        if (list.Count > 1 && PathsEqual(list[0], currentPath))
            (list[0], list[^1]) = (list[^1], list[0]);

        _shuffleBag = new Queue<string>(list);
        _shuffleBagSignature = snapshot.ToArray();
        _shuffleBagBucket = _settings.ActiveBucketName;
    }

    public static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
