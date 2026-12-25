using System.Collections.Concurrent;

namespace BayControl.Host.Services.Clips;

public sealed class SwingAnalysisService : IDisposable
{
    private readonly ClipStore _store;
    private readonly PoseEstimator _pose;
    private readonly SwingAnalyzer _analyzer;
    private readonly ConcurrentDictionary<string, byte> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _worker;

    public event Action<object>? AnalysisEvent;

    public SwingAnalysisService(ClipStore store)
    {
        _store = store;
        _pose = new PoseEstimator();
        _analyzer = new SwingAnalyzer(_pose);
        _worker = Task.Run(WorkerLoop);
    }

    public bool PoseAvailable => _pose.IsAvailable;

    public void Enqueue(string clipId)
    {
        if (string.IsNullOrWhiteSpace(clipId))
        {
            return;
        }

        if (_store.TryReadAnalysis(clipId, out var existing) &&
            existing is not null &&
            string.Equals(existing.Status, "ready", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_queued.TryAdd(clipId, 0))
        {
            _store.WriteAnalysisStatus(clipId, "pending");
            _queue.Enqueue(clipId);
            _signal.Set();
        }
    }

    public SwingAnalysis? GetOrQueue(string clipId)
    {
        if (_store.TryReadAnalysis(clipId, out var existing) && existing is not null)
        {
            if (string.Equals(existing.Status, "ready", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(existing.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                return existing;
            }
        }

        Enqueue(clipId);
        return existing ?? new SwingAnalysis { ClipId = clipId, Status = "pending" };
    }

    public string StatusOf(string clipId)
    {
        if (_queued.ContainsKey(clipId))
        {
            return "pending";
        }

        if (_store.TryReadAnalysis(clipId, out var existing) && existing is not null)
        {
            return existing.Status;
        }

        return "none";
    }

    public SwingReview BuildReview(string shotId)
    {
        var clips = _store.ListForShot(shotId);
        foreach (var clip in clips)
        {
            GetOrQueue(clip.Id);
        }

        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (DateTime.UtcNow < deadline &&
               clips.Any(clip =>
               {
                   var status = StatusOf(clip.Id);
                   return status is "pending" or "none";
               }))
        {
            Thread.Sleep(250);
        }

        SwingAnalysis? face = null;
        SwingAnalysis? dtl = null;
        BayControl.Host.Models.BayShot? shot = null;

        foreach (var clip in clips)
        {
            shot ??= _store.TryReadShot(clip.Id);
            if (!_store.TryReadAnalysis(clip.Id, out var analysis) || analysis is null || analysis.Status != "ready")
            {
                continue;
            }

            if (clip.CameraRole == CameraRoles.FaceOn)
            {
                face = analysis;
            }
            else if (clip.CameraRole == CameraRoles.DownTheLine)
            {
                dtl = analysis;
            }
        }

        var review = SwingCoach.Review(shotId, shot, face, dtl);
        _store.WriteReview(review);
        return review;
    }

    public SwingReview? ReadReview(string shotId) => _store.TryReadReview(shotId);

    private void WorkerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            _signal.WaitOne(500);
            while (_queue.TryDequeue(out var clipId))
            {
                if (_cts.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    AnalyzeNow(clipId);
                }
                catch (Exception ex)
                {
                    _store.WriteAnalysis(new SwingAnalysis
                    {
                        ClipId = clipId,
                        Status = "failed",
                        Error = ex.Message
                    });
                    AnalysisEvent?.Invoke(new { type = "analysis.failed", clipId, error = ex.Message });
                }
                finally
                {
                    _queued.TryRemove(clipId, out _);
                }
            }
        }
    }

    private void AnalyzeNow(string clipId)
    {
        var clip = _store.Get(clipId);
        var path = _store.GetVideoPath(clipId);
        if (clip is null || path is null)
        {
            return;
        }

        AnalysisEvent?.Invoke(new { type = "analysis.started", clipId, shotId = clip.ShotId });
        var analysis = _analyzer.Analyze(path, clip);
        _store.WriteAnalysis(analysis);
        AnalysisEvent?.Invoke(new
        {
            type = analysis.Status == "ready" ? "analysis.ready" : "analysis.failed",
            clipId,
            shotId = clip.ShotId,
            cameraRole = clip.CameraRole,
            error = analysis.Error
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        _signal.Set();
        try { _worker.Wait(2000); } catch { /* ignore */ }
        _pose.Dispose();
        _cts.Dispose();
        _signal.Dispose();
    }
}
