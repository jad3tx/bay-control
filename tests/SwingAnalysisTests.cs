using BayControl.Host.Models;
using BayControl.Host.Services.Clips;
using OpenCvSharp;

namespace BayControl.Tests;

public class SwingAnalysisTests
{
    [Fact]
    public void DetectPhases_finds_top_before_impact()
    {
        var frames = new List<PoseFrame>();
        for (var i = 0; i <= 40; i++)
        {
            var t = i * 50;
            float handY;
            if (t < 400) handY = 0.72f;
            else if (t < 1400) handY = 0.72f - (t - 400) / 1000f * 0.35f;
            else if (t < 1900) handY = 0.37f + (t - 1400) / 500f * 0.32f;
            else handY = 0.40f;
            frames.Add(Frame(t, handY));
        }

        var phases = SwingGeometry.DetectPhases(frames, impactMs: 1900, durationMs: 2400);
        var top = phases.Single(p => p.Name == "top");
        var takeaway = phases.Single(p => p.Name == "takeaway");
        Assert.InRange(top.TimeMs, 1200, 1600);
        Assert.True(takeaway.TimeMs < top.TimeMs);
        Assert.Equal(1900, phases.Single(p => p.Name == "impact").TimeMs);
    }

    [Fact]
    public void DetectPhases_falls_back_when_hands_barely_move()
    {
        var frames = Enumerable.Range(0, 20).Select(i => Frame(i * 50, 0.70f)).ToList();
        var phases = SwingGeometry.DetectPhases(frames, impactMs: 600, durationMs: 1000);
        var fallback = SwingGeometry.FallbackPhases(600, 1000);
        Assert.Equal(fallback.Select(p => p.TimeMs), phases.Select(p => p.TimeMs));
    }

    [Fact]
    public void Coach_leads_with_start_line_and_states_limits()
    {
        var shot = new BayShot(
            "shot1",
            DateTimeOffset.UtcNow,
            "nova",
            null,
            1,
            new BallMetrics(70, 14, 4.2, 2400, 1.0),
            CarryMeters: 160);

        var review = SwingCoach.Review("shot1", shot, null, null);
        Assert.Contains("right", review.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(review.Limits, line => line.Contains("face", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("local", review.Source);
    }

    [Fact]
    public void ClipStore_deletes_analysis_with_the_clip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bayclip-swing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new ClipStore(dir);
            var temp = Path.Combine(dir, "src.mp4");
            File.WriteAllBytes(temp, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 });
            var entry = store.Register("shotA", CameraRoles.FaceOn, temp, 6000, 3000, null);
            store.WriteAnalysis(new SwingAnalysis { ClipId = entry.Id, ShotId = "shotA", Status = "ready" });
            Assert.True(store.TryReadAnalysis(entry.Id, out var saved));
            Assert.Equal("ready", saved!.Status);

            Assert.True(store.Delete(entry.Id));
            Assert.False(store.TryReadAnalysis(entry.Id, out _));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void Analyzer_reads_a_short_clip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bayclip-swing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string? video = null;
        try
        {
            var frames = new List<ClipRingBuffer.FrameItem>();
            var t0 = DateTimeOffset.UtcNow;
            using (var mat = new Mat(180, 320, MatType.CV_8UC3, new Scalar(30, 90, 40)))
            {
                Cv2.ImEncode(".jpg", mat, out var jpeg);
                for (var i = 0; i < 12; i++)
                {
                    frames.Add(new ClipRingBuffer.FrameItem(t0.AddMilliseconds(i * 33), jpeg, 320, 180));
                }
            }

            video = ClipEncoder.EncodeToTempMp4(frames, fps: 30, width: 320, height: 180);
            using var pose = new PoseEstimator();
            var analyzer = new SwingAnalyzer(pose);
            var clip = new ClipManifestEntry("clip1", "shot1", CameraRoles.FaceOn, DateTimeOffset.Now, 400, 1000, 200, "clip.mp4");
            var analysis = analyzer.Analyze(video, clip);
            Assert.Equal("ready", analysis.Status);
            Assert.True(analysis.Fps > 1);
            Assert.Contains(analysis.Phases, p => p.Name == "impact");
        }
        finally
        {
            if (video is not null)
            {
                try { File.Delete(video); } catch { /* ignore */ }
            }

            try { Directory.Delete(dir, true); } catch { /* ignore */ }
        }
    }

    private static PoseFrame Frame(int timeMs, float handY)
    {
        var joints = new PoseKeypoint[17];
        for (var i = 0; i < joints.Length; i++)
        {
            joints[i] = new PoseKeypoint { X = 0.5f, Y = 0.5f, Score = 0.9f };
        }

        joints[SwingGeometry.LeftWrist] = new PoseKeypoint { X = 0.46f, Y = handY, Score = 0.95f };
        joints[SwingGeometry.RightWrist] = new PoseKeypoint { X = 0.54f, Y = handY, Score = 0.95f };
        joints[SwingGeometry.LeftShoulder] = new PoseKeypoint { X = 0.42f, Y = 0.38f, Score = 0.95f };
        joints[SwingGeometry.RightShoulder] = new PoseKeypoint { X = 0.58f, Y = 0.38f, Score = 0.95f };
        joints[SwingGeometry.LeftHip] = new PoseKeypoint { X = 0.44f, Y = 0.62f, Score = 0.95f };
        joints[SwingGeometry.RightHip] = new PoseKeypoint { X = 0.56f, Y = 0.62f, Score = 0.95f };
        return new PoseFrame { TimeMs = timeMs, Joints = joints };
    }
}
