namespace BayControl.Host.Services.Clips;

public sealed class PoseKeypoint
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Score { get; set; }
}

public sealed class PoseFrame
{
    public int TimeMs { get; set; }
    public PoseKeypoint[] Joints { get; set; } = Array.Empty<PoseKeypoint>();
}

public sealed class ClubSample
{
    public int TimeMs { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
}

public sealed class SwingPhase
{
    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public int TimeMs { get; set; }
}

public sealed class SwingMetrics
{
    public double? TempoRatio { get; set; }
    public double? BackswingMs { get; set; }
    public double? DownswingMs { get; set; }
    public double? HeadMovePct { get; set; }
    public double? SpineAddressDeg { get; set; }
    public double? SpineImpactDeg { get; set; }
    public double? SpineChangeDeg { get; set; }
    public double? HipShiftPct { get; set; }
    public double? ShoulderTiltAddressDeg { get; set; }
    public double? ClubTrackPct { get; set; }
    public double? ClubPathCameraDeg { get; set; }
    public bool BodyTracked { get; set; }
    public bool PhasesFromPose { get; set; }
}

public sealed class SwingAnalysis
{
    public string ClipId { get; set; } = "";
    public string ShotId { get; set; } = "";
    public string CameraRole { get; set; } = "";
    public string Status { get; set; } = "ready";
    public string? Error { get; set; }
    public double Fps { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int DurationMs { get; set; }
    public int ImpactOffsetMs { get; set; }
    public string Handedness { get; set; } = "right";
    public List<SwingPhase> Phases { get; set; } = new();
    public SwingMetrics Metrics { get; set; } = new();
    public List<PoseFrame> Frames { get; set; } = new();
    public List<ClubSample> ClubPath { get; set; } = new();
    public List<string> Notes { get; set; } = new();
}

public sealed class SwingReview
{
    public string ShotId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Headline { get; set; } = "";
    public string Primary { get; set; } = "";
    public string Why { get; set; } = "";
    public string TryNext { get; set; } = "";
    public List<string> Observations { get; set; } = new();
    public List<string> Limits { get; set; } = new();
    public string Source { get; set; } = "local";
}
