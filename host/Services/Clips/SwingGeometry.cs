namespace BayControl.Host.Services.Clips;

public static class SwingGeometry
{
    public const int Nose = 0;
    public const int LeftShoulder = 5;
    public const int RightShoulder = 6;
    public const int LeftElbow = 7;
    public const int RightElbow = 8;
    public const int LeftWrist = 9;
    public const int RightWrist = 10;
    public const int LeftHip = 11;
    public const int RightHip = 12;
    public const int LeftKnee = 13;
    public const int RightKnee = 14;
    public const int LeftAnkle = 15;
    public const int RightAnkle = 16;

    public const float MinScore = 0.25f;

    public static bool TryPoint(PoseKeypoint[] joints, int index, out PoseKeypoint point)
    {
        point = joints.Length > index ? joints[index] : new PoseKeypoint();
        return joints.Length > index && joints[index].Score >= MinScore;
    }

    public static bool TryMid(PoseKeypoint[] joints, int a, int b, out float x, out float y)
    {
        x = 0;
        y = 0;
        if (!TryPoint(joints, a, out var pa) || !TryPoint(joints, b, out var pb))
        {
            return false;
        }

        x = (pa.X + pb.X) * 0.5f;
        y = (pa.Y + pb.Y) * 0.5f;
        return true;
    }

    public static bool TryHands(PoseKeypoint[] joints, out float x, out float y)
    {
        var left = TryPoint(joints, LeftWrist, out var lw);
        var right = TryPoint(joints, RightWrist, out var rw);
        if (left && right)
        {
            x = (lw.X + rw.X) * 0.5f;
            y = (lw.Y + rw.Y) * 0.5f;
            return true;
        }

        if (left)
        {
            x = lw.X;
            y = lw.Y;
            return true;
        }

        if (right)
        {
            x = rw.X;
            y = rw.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    public static double Distance(float x1, float y1, float x2, float y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Degrees from vertical. Positive leans toward image right.</summary>
    public static double? SpineAngleDeg(PoseKeypoint[] joints)
    {
        if (!TryMid(joints, LeftShoulder, RightShoulder, out var sx, out var sy) ||
            !TryMid(joints, LeftHip, RightHip, out var hx, out var hy))
        {
            return null;
        }

        var dx = sx - hx;
        var dy = hy - sy;
        if (Math.Abs(dx) < 1e-5 && Math.Abs(dy) < 1e-5)
        {
            return null;
        }

        return Math.Atan2(dx, dy) * 180.0 / Math.PI;
    }

    public static double? LineTiltDeg(PoseKeypoint[] joints, int left, int right)
    {
        if (!TryPoint(joints, left, out var a) || !TryPoint(joints, right, out var b))
        {
            return null;
        }

        return Math.Atan2(b.Y - a.Y, b.X - a.X) * 180.0 / Math.PI;
    }

    public static List<SwingPhase> DetectPhases(IReadOnlyList<PoseFrame> frames, int impactMs, int durationMs)
    {
        var samples = new List<(int TimeMs, float X, float Y)>();
        foreach (var frame in frames)
        {
            if (TryHands(frame.Joints, out var x, out var y))
            {
                samples.Add((frame.TimeMs, x, y));
            }
        }

        if (samples.Count < 6)
        {
            return FallbackPhases(impactMs, durationMs);
        }

        var beforeImpact = samples.Where(s => s.TimeMs <= impactMs + 40).ToList();
        if (beforeImpact.Count < 6)
        {
            return FallbackPhases(impactMs, durationMs);
        }

        var travel = beforeImpact.Max(s => s.Y) - beforeImpact.Min(s => s.Y);
        if (travel < 0.08f)
        {
            return FallbackPhases(impactMs, durationMs);
        }

        var speeds = new double[samples.Count];
        for (var i = 1; i < samples.Count; i++)
        {
            var dt = Math.Max(1, samples[i].TimeMs - samples[i - 1].TimeMs) / 1000.0;
            speeds[i] = Distance(samples[i - 1].X, samples[i - 1].Y, samples[i].X, samples[i].Y) / dt;
        }

        var ordered = speeds.Skip(1).OrderBy(v => v).ToArray();
        var quiet = ordered.Length == 0 ? 0.08 : Math.Max(0.06, ordered[ordered.Length / 3] * 1.8);

        var impactIndex = Nearest(samples, impactMs);
        var searchStart = Math.Max(0, impactIndex - Math.Max(4, samples.Count / 2));
        var topIndex = searchStart;
        var bestY = float.MaxValue;
        for (var i = searchStart; i <= impactIndex; i++)
        {
            if (samples[i].Y < bestY)
            {
                bestY = samples[i].Y;
                topIndex = i;
            }
        }

        var takeawayIndex = 0;
        for (var i = topIndex; i >= 1; i--)
        {
            if (speeds[i] <= quiet && samples[i].TimeMs < samples[topIndex].TimeMs - 80)
            {
                takeawayIndex = i;
                break;
            }
        }

        var addressIndex = takeawayIndex;
        for (var i = takeawayIndex; i >= 0; i--)
        {
            if (speeds[Math.Max(1, i)] <= quiet)
            {
                addressIndex = i;
            }
            else if (takeawayIndex - i > 2)
            {
                break;
            }
        }

        var finishIndex = samples.Count - 1;
        var finishY = float.MaxValue;
        for (var i = Math.Min(samples.Count - 1, impactIndex + 1); i < samples.Count; i++)
        {
            if (samples[i].Y < finishY)
            {
                finishY = samples[i].Y;
                finishIndex = i;
            }
        }

        if (samples[topIndex].TimeMs >= samples[impactIndex].TimeMs - 80 ||
            samples[topIndex].TimeMs <= samples[takeawayIndex].TimeMs + 40)
        {
            return FallbackPhases(impactMs, durationMs);
        }

        return
        [
            Phase("address", "Address", samples[addressIndex].TimeMs),
            Phase("takeaway", "Takeaway", samples[takeawayIndex].TimeMs),
            Phase("top", "Top", samples[topIndex].TimeMs),
            Phase("impact", "Impact", impactMs),
            Phase("finish", "Finish", samples[finishIndex].TimeMs)
        ];
    }

    public static List<SwingPhase> FallbackPhases(int impactMs, int durationMs)
    {
        int Clamp(int value) => Math.Clamp(value, 0, Math.Max(0, durationMs));
        return
        [
            Phase("address", "Address", Clamp(impactMs - 1800)),
            Phase("takeaway", "Takeaway", Clamp(impactMs - 1400)),
            Phase("top", "Top", Clamp(impactMs - 450)),
            Phase("impact", "Impact", Clamp(impactMs)),
            Phase("finish", "Finish", Clamp(impactMs + 900))
        ];
    }

    public static SwingMetrics Measure(
        IReadOnlyList<PoseFrame> frames,
        IReadOnlyList<ClubSample> club,
        IReadOnlyList<SwingPhase> phases,
        int impactMs,
        bool phasesFromPose)
    {
        var metrics = new SwingMetrics { PhasesFromPose = phasesFromPose };
        var tracked = frames.Count(f => SpineAngleDeg(f.Joints) is not null);
        metrics.BodyTracked = frames.Count > 0 && tracked >= Math.Max(3, frames.Count / 3);

        var address = PhaseTime(phases, "address");
        var takeaway = PhaseTime(phases, "takeaway");
        var top = PhaseTime(phases, "top");
        var impact = PhaseTime(phases, "impact") ?? impactMs;

        if (takeaway is int take && top is int topMs && impact > topMs && topMs > take)
        {
            metrics.BackswingMs = topMs - take;
            metrics.DownswingMs = impact - topMs;
            metrics.TempoRatio = metrics.BackswingMs / Math.Max(1, metrics.DownswingMs.Value);
        }

        var addressFrame = NearestFrame(frames, address ?? 0);
        var impactFrame = NearestFrame(frames, impact);
        if (addressFrame is not null && impactFrame is not null)
        {
            metrics.SpineAddressDeg = SpineAngleDeg(addressFrame.Joints);
            metrics.SpineImpactDeg = SpineAngleDeg(impactFrame.Joints);
            if (metrics.SpineAddressDeg is double a && metrics.SpineImpactDeg is double b)
            {
                metrics.SpineChangeDeg = b - a;
            }

            metrics.ShoulderTiltAddressDeg = LineTiltDeg(addressFrame.Joints, LeftShoulder, RightShoulder);

            if (TryPoint(addressFrame.Joints, Nose, out var head0) &&
                TryPoint(impactFrame.Joints, Nose, out var head1) &&
                TryPoint(addressFrame.Joints, LeftShoulder, out var ls) &&
                TryPoint(addressFrame.Joints, RightShoulder, out var rs))
            {
                var width = Distance(ls.X, ls.Y, rs.X, rs.Y);
                if (width > 0.02)
                {
                    metrics.HeadMovePct = Distance(head0.X, head0.Y, head1.X, head1.Y) / width * 100.0;
                }
            }

            if (TryMid(addressFrame.Joints, LeftHip, RightHip, out var hipX0, out var hipY0) &&
                TryMid(impactFrame.Joints, LeftHip, RightHip, out var hipX1, out var hipY1) &&
                TryMid(addressFrame.Joints, LeftShoulder, RightShoulder, out var shX, out var shY))
            {
                var torso = Distance(shX, shY, hipX0, hipY0);
                if (torso > 0.02)
                {
                    metrics.HipShiftPct = Distance(hipX0, hipY0, hipX1, hipY1) / torso * 100.0;
                }
            }
        }

        if (club.Count > 0)
        {
            // Coverage is filled in by the analyzer once the sampled window is known.
            metrics.ClubTrackPct = Math.Min(100, club.Count);
        }

        metrics.ClubPathCameraDeg = ClubPathNearImpact(club, impact);
        return metrics;
    }

    public static double? ClubPathNearImpact(IReadOnlyList<ClubSample> club, int impactMs)
    {
        ClubSample? before = null;
        ClubSample? at = null;
        foreach (var sample in club)
        {
            if (sample.TimeMs <= impactMs - 20 && sample.TimeMs >= impactMs - 120)
            {
                before = sample;
            }

            if (Math.Abs(sample.TimeMs - impactMs) <= 40)
            {
                at = sample;
            }
        }

        if (before is null || at is null)
        {
            return null;
        }

        var dx = at.X - before.X;
        var dy = at.Y - before.Y;
        if (Math.Abs(dx) < 0.002 && Math.Abs(dy) < 0.002)
        {
            return null;
        }

        return Math.Atan2(-dy, dx) * 180.0 / Math.PI;
    }

    private static int? PhaseTime(IReadOnlyList<SwingPhase> phases, string name) =>
        phases.FirstOrDefault(p => p.Name == name)?.TimeMs;

    private static PoseFrame? NearestFrame(IReadOnlyList<PoseFrame> frames, int timeMs)
    {
        if (frames.Count == 0)
        {
            return null;
        }

        return frames.OrderBy(f => Math.Abs(f.TimeMs - timeMs)).First();
    }

    private static int Nearest(List<(int TimeMs, float X, float Y)> samples, int timeMs)
    {
        var best = 0;
        var bestDelta = int.MaxValue;
        for (var i = 0; i < samples.Count; i++)
        {
            var delta = Math.Abs(samples[i].TimeMs - timeMs);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                best = i;
            }
        }

        return best;
    }

    private static SwingPhase Phase(string name, string label, int timeMs) => new()
    {
        Name = name,
        Label = label,
        TimeMs = timeMs
    };
}
