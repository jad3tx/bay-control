using OpenCvSharp;

namespace BayControl.Host.Services.Clips;

public sealed class SwingAnalyzer
{
    private readonly PoseEstimator _pose;

    public SwingAnalyzer(PoseEstimator pose)
    {
        _pose = pose;
    }

    public SwingAnalysis Analyze(string videoPath, ClipManifestEntry clip)
    {
        var analysis = new SwingAnalysis
        {
            ClipId = clip.Id,
            ShotId = clip.ShotId,
            CameraRole = clip.CameraRole,
            ImpactOffsetMs = clip.ImpactOffsetMs,
            DurationMs = clip.DurationMs,
            Status = "ready"
        };

        if (!_pose.IsAvailable)
        {
            analysis.Notes.Add(_pose.LoadError ?? "Body tracking model is unavailable.");
        }

        try
        {
            using var capture = new VideoCapture(videoPath);
            if (!capture.IsOpened())
            {
                analysis.Status = "failed";
                analysis.Error = "Could not open the clip.";
                return analysis;
            }

            var fps = capture.Fps;
            if (fps < 1 || double.IsNaN(fps))
            {
                fps = 30;
            }

            analysis.Fps = fps;
            analysis.Width = capture.FrameWidth;
            analysis.Height = capture.FrameHeight;

            var poseStride = Math.Max(1, (int)Math.Round(fps / 30.0));
            var clubStride = Math.Max(1, (int)Math.Round(fps / 75.0));
            var tracker = new ClubHeadTracker();
            PoseKeypoint[]? lastPose = null;
            var frameIndex = 0;
            var sampled = 0;

            using var frame = new Mat();
            while (capture.Read(frame))
            {
                if (frame.Empty())
                {
                    break;
                }

                var timeMs = (int)Math.Round(frameIndex * 1000.0 / fps);
                if (frameIndex % poseStride == 0)
                {
                    var joints = _pose.Estimate(frame);
                    if (joints is not null)
                    {
                        lastPose = joints;
                        analysis.Frames.Add(new PoseFrame { TimeMs = timeMs, Joints = joints });
                    }
                }

                if (frameIndex % clubStride == 0)
                {
                    sampled++;
                    var club = tracker.Observe(frame, timeMs, lastPose);
                    if (club is not null)
                    {
                        analysis.ClubPath.Add(club);
                    }
                }

                frameIndex++;
            }

            tracker.Reset();

            if (frameIndex > 1)
            {
                analysis.DurationMs = (int)Math.Round((frameIndex - 1) * 1000.0 / fps);
            }

            analysis.Phases = SwingGeometry.DetectPhases(analysis.Frames, clip.ImpactOffsetMs, analysis.DurationMs);
            var fallback = SwingGeometry.FallbackPhases(clip.ImpactOffsetMs, analysis.DurationMs);
            var posePhases = analysis.Phases.Count == fallback.Count &&
                             analysis.Phases.Zip(fallback).Any(pair => pair.First.TimeMs != pair.Second.TimeMs);

            analysis.Metrics = SwingGeometry.Measure(
                analysis.Frames,
                analysis.ClubPath,
                analysis.Phases,
                clip.ImpactOffsetMs,
                posePhases);

            if (sampled > 0)
            {
                analysis.Metrics.ClubTrackPct = analysis.ClubPath.Count * 100.0 / sampled;
            }

            if (!analysis.Metrics.BodyTracked)
            {
                analysis.Notes.Add("Body lines are incomplete on this clip. Angles use only the frames where the joints were clear.");
            }

            if ((analysis.Metrics.ClubTrackPct ?? 0) < 35)
            {
                analysis.Notes.Add("The club head was lost for much of the swing. The drawn path stops wherever tracking dropped.");
            }

            analysis.Notes.Add("Club path is the tracked head on this camera. It is not a launch-monitor path or face angle.");
            analysis.Notes.Add("Body angles assume a right-handed golfer and a square camera.");
            return analysis;
        }
        catch (Exception ex)
        {
            analysis.Status = "failed";
            analysis.Error = ex.Message;
            return analysis;
        }
    }
}
