using BayControl.Host.Models;

namespace BayControl.Host.Services.Clips;

public sealed class ClipPipeline
{
    private readonly CameraService _cameras;
    private readonly ClipStore _store;
    private readonly SettingsService _settings;
    private readonly AppState _state;
    private readonly SwingAnalysisService? _analysis;

    public event Action<object>? ClipEvent;

    public ClipPipeline(
        CameraService cameras,
        ClipStore store,
        SettingsService settings,
        AppState state,
        SwingAnalysisService? analysis = null)
    {
        _cameras = cameras;
        _store = store;
        _settings = settings;
        _state = state;
        _analysis = analysis;
    }

    public void OnShotReceived(BayShot shot)
    {
        if (!_settings.Current.ClipCaptureEnabled)
        {
            return;
        }

        var sessions = _cameras.Sessions;
        if (sessions.Count == 0)
        {
            ClipEvent?.Invoke(new
            {
                type = "clip.failed",
                shotId = shot.Id,
                error = "no_camera"
            });
            return;
        }

        foreach (var session in sessions.Values.ToArray())
        {
            _ = Task.Run(() => FinalizeForCameraAsync(shot, session));
        }
    }

    private int RotationFor(string role) => role switch
    {
        CameraRoles.FaceOn => _settings.Current.CameraFaceOnRotation,
        CameraRoles.DownTheLine => _settings.Current.CameraDtlRotation,
        CameraRoles.ClubFace => _settings.Current.CameraClubFaceRotation,
        _ => 0
    };

    /// <summary>
    /// Where impact falls in the saved clip. It is earlier than the pre-roll setting when the
    /// camera had not been running long enough to fill the whole pre-roll.
    /// </summary>
    public static int ImpactOffsetMs(DateTimeOffset impact, DateTimeOffset firstFrame, int durationMs) =>
        (int)Math.Clamp((impact - firstFrame).TotalMilliseconds, 0, durationMs);

    /// <summary>QA helper — synthesize a shot-timed clip from current buffers.</summary>
    public void TestCapture()
    {
        var fake = new BayShot(
            Id: Guid.NewGuid().ToString("N"),
            ReceivedAt: DateTimeOffset.UtcNow,
            Source: "manual",
            DeviceId: "test_clip",
            SourceShotNumber: null,
            Ball: new BallMetrics(0, 0, 0, 0, 0));
        OnShotReceived(fake);
    }

    private async Task FinalizeForCameraAsync(BayShot shot, CameraCaptureSession session)
    {
        var pre = Math.Max(500, _settings.Current.ClipPreRollMs);
        var post = Math.Max(500, _settings.Current.ClipPostRollMs);
        var impact = shot.ReceivedAt;
        var from = impact - TimeSpan.FromMilliseconds(pre);
        var to = impact + TimeSpan.FromMilliseconds(post);

        try
        {
            // Wait for post-roll frames to accumulate.
            var waitUntil = to + TimeSpan.FromMilliseconds(200);
            var delay = waitUntil - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            var frames = session.Ring.Snapshot(from, to);
            if (frames.Count < 5)
            {
                ClipEvent?.Invoke(new
                {
                    type = "clip.failed",
                    shotId = shot.Id,
                    cameraRole = session.Role,
                    error = "camera_busy"
                });
                _state.LogAction(
                    $"clip.fail:{session.Role}:few_frames(got={frames.Count},total={session.FramesCaptured},err={session.LastError ?? "none"})");
                return;
            }

            var rotation = RotationFor(session.Role);
            var sourceWidth = frames[0].Width > 0 ? frames[0].Width : _settings.Current.ClipWidth;
            var sourceHeight = frames[0].Height > 0 ? frames[0].Height : _settings.Current.ClipHeight;
            var (width, height) = CameraOrientation.OutputSize(sourceWidth, sourceHeight, rotation);
            var spanSec = (frames[^1].Timestamp - frames[0].Timestamp).TotalSeconds;
            var fps = spanSec >= 0.5
                ? Math.Clamp((int)Math.Round((frames.Count - 1) / spanSec), CameraCaptureSession.MinFps, CameraCaptureSession.MaxFps)
                : Math.Clamp(_settings.Current.ClipFps, CameraCaptureSession.MinFps, CameraCaptureSession.MaxFps);
            var temp = ClipEncoder.EncodeToTempMp4(frames, fps, width, height, rotation);
            try
            {
                var durationMs = (int)(frames[^1].Timestamp - frames[0].Timestamp).TotalMilliseconds;
                if (durationMs < 500)
                {
                    durationMs = pre + post;
                }

                var entry = _store.Register(
                    shot.Id,
                    session.Role,
                    temp,
                    durationMs,
                    impactOffsetMs: ImpactOffsetMs(impact, frames[0].Timestamp, durationMs),
                    shot);

                _store.EnforceRetention(
                    _settings.Current.ClipRetentionCount,
                    _settings.Current.ClipMaxTotalMb);

                ClipEvent?.Invoke(new
                {
                    type = "clip.ready",
                    clipId = entry.Id,
                    shotId = shot.Id,
                    cameraRole = entry.CameraRole,
                    durationMs = entry.DurationMs,
                    impactOffsetMs = entry.ImpactOffsetMs
                });
                _analysis?.Enqueue(entry.Id);
                _state.LogAction($"clip.ready:{session.Role}:{entry.Id}");
            }
            finally
            {
                try { File.Delete(temp); } catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            ClipEvent?.Invoke(new
            {
                type = "clip.failed",
                shotId = shot.Id,
                cameraRole = session.Role,
                error = ex.Message
            });
            _state.LogAction($"clip.fail:{session.Role}:{ex.Message}");
        }
    }
}
