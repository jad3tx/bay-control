using System.Text.Json;
using BayControl.Host.Models;

namespace BayControl.Host.Services.Clips;

public sealed class ClipStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _root;
    private readonly object _gate = new();
    private readonly List<ClipManifestEntry> _manifest = new();

    public ClipStore(string? rootPath = null)
    {
        _root = rootPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BayControl",
            "clips");
        Directory.CreateDirectory(_root);
        LoadManifest();
    }

    public string RootPath => _root;

    public IReadOnlyList<ClipManifestEntry> List(int limit = 20)
    {
        lock (_gate)
        {
            return _manifest
                .Where(x => File.Exists(Path.Combine(_root, x.FileName)))
                .Take(Math.Clamp(limit, 1, 200))
                .ToList();
        }
    }

    public ClipManifestEntry? Get(string id)
    {
        lock (_gate)
        {
            return _manifest.FirstOrDefault(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<ClipManifestEntry> ListForShot(string shotId)
    {
        lock (_gate)
        {
            return _manifest
                .Where(x => string.Equals(x.ShotId, shotId, StringComparison.OrdinalIgnoreCase))
                .Where(x => File.Exists(Path.Combine(_root, x.FileName)))
                .ToList();
        }
    }

    public BayShot? TryReadShot(string clipId)
    {
        var sidecar = SidecarPath(clipId);
        if (sidecar is null || !File.Exists(sidecar))
        {
            return null;
        }

        try
        {
            var doc = JsonSerializer.Deserialize<ClipSidecar>(File.ReadAllText(sidecar), JsonOptions);
            return doc?.Shot;
        }
        catch
        {
            return null;
        }
    }

    public bool TryReadAnalysis(string clipId, out SwingAnalysis? analysis)
    {
        analysis = null;
        var path = AnalysisPath(clipId);
        if (path is null || !File.Exists(path))
        {
            return false;
        }

        try
        {
            analysis = JsonSerializer.Deserialize<SwingAnalysis>(File.ReadAllText(path), JsonOptions);
            return analysis is not null;
        }
        catch
        {
            return false;
        }
    }

    public void WriteAnalysisStatus(string clipId, string status)
    {
        if (TryReadAnalysis(clipId, out var existing) &&
            existing is not null &&
            string.Equals(existing.Status, "ready", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var clip = Get(clipId);
        WriteAnalysis(new SwingAnalysis
        {
            ClipId = clipId,
            ShotId = clip?.ShotId ?? "",
            CameraRole = clip?.CameraRole ?? "",
            Status = status,
            ImpactOffsetMs = clip?.ImpactOffsetMs ?? 0,
            DurationMs = clip?.DurationMs ?? 0
        });
    }

    public void WriteAnalysis(SwingAnalysis analysis)
    {
        var path = AnalysisPath(analysis.ClipId);
        if (path is null)
        {
            return;
        }

        File.WriteAllText(path, JsonSerializer.Serialize(analysis, JsonOptions));
    }

    public SwingReview? TryReadReview(string shotId)
    {
        var path = ReviewPath(shotId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<SwingReview>(File.ReadAllText(path), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void WriteReview(SwingReview review)
    {
        File.WriteAllText(ReviewPath(review.ShotId), JsonSerializer.Serialize(review, JsonOptions));
    }

    public string? GetVideoPath(string id)
    {
        var entry = Get(id);
        if (entry is null)
        {
            return null;
        }

        var path = Path.Combine(_root, entry.FileName);
        return File.Exists(path) ? path : null;
    }

    public ClipManifestEntry Register(
        string shotId,
        string cameraRole,
        string sourcePath,
        int durationMs,
        int impactOffsetMs,
        BayShot? shotSnapshot)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var fileName = $"{stamp}_{id}_{cameraRole}.mp4";
        var dest = Path.Combine(_root, fileName);
        File.Copy(sourcePath, dest, overwrite: true);

        var entry = new ClipManifestEntry(
            Id: id,
            ShotId: shotId,
            CameraRole: cameraRole,
            CreatedAt: DateTimeOffset.Now,
            DurationMs: durationMs,
            SizeBytes: new FileInfo(dest).Length,
            ImpactOffsetMs: impactOffsetMs,
            FileName: fileName);

        var sidecar = Path.Combine(_root, $"{Path.GetFileNameWithoutExtension(fileName)}.json");
        File.WriteAllText(sidecar, JsonSerializer.Serialize(new
        {
            entry.Id,
            entry.ShotId,
            entry.CameraRole,
            entry.CreatedAt,
            entry.DurationMs,
            entry.ImpactOffsetMs,
            shot = shotSnapshot
        }, JsonOptions));

        lock (_gate)
        {
            _manifest.Insert(0, entry);
            SaveManifestUnlocked();
        }

        return entry;
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var entry = _manifest.FirstOrDefault(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return false;
            }

            _manifest.Remove(entry);
            DeleteClipFilesUnlocked(entry);
            SaveManifestUnlocked();
            return true;
        }
    }

    public void EnforceRetention(int maxCount, int maxTotalMb)
    {
        lock (_gate)
        {
            while (_manifest.Count > Math.Max(1, maxCount))
            {
                RemoveOldestUnlocked();
            }

            var budget = Math.Max(64, maxTotalMb) * 1024L * 1024L;
            while (_manifest.Sum(x => x.SizeBytes) > budget && _manifest.Count > 0)
            {
                RemoveOldestUnlocked();
            }

            SaveManifestUnlocked();
        }
    }

    private void RemoveOldestUnlocked()
    {
        var oldest = _manifest[^1];
        _manifest.RemoveAt(_manifest.Count - 1);
        DeleteClipFilesUnlocked(oldest);
    }

    private void DeleteClipFilesUnlocked(ClipManifestEntry entry)
    {
        var stem = Path.GetFileNameWithoutExtension(entry.FileName);
        TryDelete(Path.Combine(_root, entry.FileName));
        TryDelete(Path.Combine(_root, stem + ".json"));
        TryDelete(Path.Combine(_root, stem + ".analysis.json"));
        if (!_manifest.Any(x => string.Equals(x.ShotId, entry.ShotId, StringComparison.OrdinalIgnoreCase)))
        {
            TryDelete(ReviewPath(entry.ShotId));
        }
    }

    private string? SidecarPath(string clipId)
    {
        var entry = Get(clipId);
        return entry is null
            ? null
            : Path.Combine(_root, Path.GetFileNameWithoutExtension(entry.FileName) + ".json");
    }

    private string? AnalysisPath(string clipId)
    {
        var entry = Get(clipId);
        return entry is null
            ? null
            : Path.Combine(_root, Path.GetFileNameWithoutExtension(entry.FileName) + ".analysis.json");
    }

    private string ReviewPath(string shotId)
    {
        var safe = string.Concat(shotId.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'));
        if (string.IsNullOrWhiteSpace(safe))
        {
            safe = "unknown";
        }

        return Path.Combine(_root, "review_" + safe + ".json");
    }

    private sealed class ClipSidecar
    {
        public BayShot? Shot { get; set; }
    }

    private void LoadManifest()
    {
        var path = Path.Combine(_root, "manifest.json");
        if (!File.Exists(path))
        {
            // Rebuild from files on disk.
            foreach (var file in Directory.EnumerateFiles(_root, "*.mp4")
                         .OrderByDescending(File.GetCreationTimeUtc))
            {
                var name = Path.GetFileName(file);
                var id = Guid.NewGuid().ToString("N")[..12];
                var role = CameraRoles.FaceOn;
                var parts = Path.GetFileNameWithoutExtension(name).Split('_');
                if (parts.Length >= 3)
                {
                    id = parts[1];
                    role = parts[^1];
                }

                _manifest.Add(new ClipManifestEntry(
                    Id: id,
                    ShotId: "",
                    CameraRole: role,
                    CreatedAt: new DateTimeOffset(File.GetCreationTime(file)),
                    DurationMs: 6000,
                    SizeBytes: new FileInfo(file).Length,
                    ImpactOffsetMs: 3000,
                    FileName: name));
            }

            SaveManifestUnlocked();
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            var list = JsonSerializer.Deserialize<List<ClipManifestEntry>>(json, JsonOptions);
            if (list is not null)
            {
                var existing = list.Where(x => File.Exists(Path.Combine(_root, x.FileName))).ToList();
                _manifest.AddRange(existing);
                if (existing.Count != list.Count)
                {
                    SaveManifestUnlocked();
                }
            }
        }
        catch
        {
            // ignore corrupt manifest
        }
    }

    private void SaveManifestUnlocked()
    {
        var path = Path.Combine(_root, "manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(_manifest, JsonOptions));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // ignore
        }
    }
}
