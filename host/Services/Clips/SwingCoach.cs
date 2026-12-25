using BayControl.Host.Models;

namespace BayControl.Host.Services.Clips;

public static class SwingCoach
{
    public static SwingReview Review(
        string shotId,
        BayShot? shot,
        SwingAnalysis? faceOn,
        SwingAnalysis? downTheLine)
    {
        var review = new SwingReview
        {
            ShotId = shotId,
            CreatedAt = DateTimeOffset.Now,
            Source = "local"
        };

        review.Limits.Add("This review stays on the sim PC. It uses the launch monitor for ball flight and the cameras for timing and large body moves.");
        review.Limits.Add("Video does not reliably measure club face, and the drawn club path is not a launch-monitor path.");
        review.Limits.Add("Angles assume a right-handed golfer. Treat small differences as noise.");

        var observations = new List<string>();
        if (shot is not null)
        {
            observations.Add(DescribeShot(shot));
        }
        else
        {
            observations.Add("No launch-monitor numbers were stored with this swing.");
        }

        AddBodyNotes(observations, faceOn, "Face-on");
        AddBodyNotes(observations, downTheLine, "Down-the-line");
        review.Observations = observations;

        var fault = PickFault(shot, faceOn, downTheLine);
        review.Headline = fault.Headline;
        review.Primary = fault.Primary;
        review.Why = fault.Why;
        review.TryNext = fault.TryNext;
        return review;
    }

    private static (string Headline, string Primary, string Why, string TryNext) PickFault(
        BayShot? shot,
        SwingAnalysis? faceOn,
        SwingAnalysis? downTheLine)
    {
        var body = faceOn?.Metrics.BodyTracked == true ? faceOn : downTheLine;
        var head = faceOn?.Metrics.HeadMovePct ?? downTheLine?.Metrics.HeadMovePct;
        var spine = downTheLine?.Metrics.SpineChangeDeg ?? faceOn?.Metrics.SpineChangeDeg;
        var tempoSource = faceOn?.Metrics.PhasesFromPose == true ? faceOn : downTheLine?.Metrics.PhasesFromPose == true ? downTheLine : null;
        var tempo = tempoSource?.Metrics.TempoRatio;
        var hip = faceOn?.Metrics.HipShiftPct ?? downTheLine?.Metrics.HipShiftPct;

        if (shot is not null && Math.Abs(shot.Ball.HlaDeg) >= 3.0)
        {
            var start = shot.Ball.HlaDeg > 0 ? "right" : "left";
            var curve = shot.Ball.SpinAxisDeg > 2 ? "and the spin axis tilted right" :
                shot.Ball.SpinAxisDeg < -2 ? "and the spin axis tilted left" :
                "with little axis tilt";
            return (
                $"The ball started {start}.",
                $"Start line is the clearest result on this shot: HLA {shot.Ball.HlaDeg:+0.0;-0.0}°.",
                $"The launch monitor says the ball left {start} of the target line {curve}. Face angle at impact is the usual reason a ball starts offline. The cameras here cannot confirm the face.",
                "Hit three shots and watch only start direction. If the start line repeats, check face aim and strike location before changing the swing shape.");
        }

        if (shot is not null && Math.Abs(shot.Ball.SpinAxisDeg) >= 6.0)
        {
            var curve = shot.Ball.SpinAxisDeg > 0 ? "right" : "left";
            return (
                $"The ball curved {curve}.",
                $"Spin axis is {shot.Ball.SpinAxisDeg:+0.0;-0.0}°, so the curve is the main pattern.",
                "Curve comes from face-to-path. These cameras can show a club-head trace, but they cannot separate face and path well enough to name which one caused the curve.",
                "Compare the next shot's spin axis with this one. Keep the same club and target, and change one thing only if the curve repeats.");
        }

        if (head is >= 18)
        {
            return (
                "The head moved a lot.",
                $"Head travel from address to impact was about {head:0}% of shoulder width.",
                "A large head move makes low-point and strike harder to repeat. This is a camera estimate, so use it when the same move shows up on more than one swing.",
                "On the next swing, keep the head quiet through impact and check whether strike improves. Do not chase a perfectly frozen head.");
        }

        if (spine is not null && Math.Abs(spine.Value) >= 8)
        {
            return (
                "Posture changed into impact.",
                $"Spine angle changed about {Math.Abs(spine.Value):0}° from address to impact.",
                "A big posture change often means the chest or hips stood up. The measurement is only as good as the shoulder and hip tracking on this clip.",
                "Film the next swing from the same camera and see whether the spine line stays closer to the address angle.");
        }

        if (tempo is < 2.2 or > 4.2)
        {
            return (
                "Tempo was outside a typical range.",
                $"Backswing to downswing time ratio was about {tempo:0.0} to 1.",
                "Tour tempo is often near 3 to 1, but a useful tempo is one you can repeat. This ratio comes from hand height on the video.",
                "Make the next backswing a little smoother if the ratio was low, or start down without a pause if it was high. Judge it by strike, not by matching 3.0 exactly.");
        }

        if (hip is >= 22)
        {
            return (
                "The hips shifted a lot.",
                $"Hip travel from address to impact was about {hip:0}% of torso length.",
                "Some shift is normal. A large move can change low point. The camera sees on-screen motion, which is not the same as target-line sway.",
                "Watch the hip line on the replay and see whether the same shift shows up with a poor strike.");
        }

        if (body is null || body.Metrics.BodyTracked != true)
        {
            return (
                "The numbers are clearer than the video.",
                "Body tracking did not lock on well enough to name a swing fault.",
                "Lighting, framing, or a fast move can hide joints and the club head. The launch-monitor shot is still the better record of what the ball did.",
                "Check that the golfer fills the frame, then hit another shot and review start line and curve first.");
        }

        return (
            "No single fault stood out.",
            "Start line, curve, head motion, posture, and tempo all stayed in a modest range on this swing.",
            "That does not mean the swing is perfect. It means this clip and these numbers do not support picking one change.",
            "Hit the same shot again. Look for a pattern across several swings before changing anything.");
    }

    private static void AddBodyNotes(List<string> notes, SwingAnalysis? analysis, string label)
    {
        if (analysis is null)
        {
            notes.Add($"{label}: no clip.");
            return;
        }

        if (analysis.Status != "ready")
        {
            notes.Add($"{label}: analysis did not finish.");
            return;
        }

        var m = analysis.Metrics;
        if (m.PhasesFromPose && m.TempoRatio is double tempo)
        {
            notes.Add($"{label}: tempo about {tempo:0.0} to 1.");
        }

        if (m.HeadMovePct is double head)
        {
            notes.Add($"{label}: head moved about {head:0}% of shoulder width from address to impact.");
        }

        if (m.SpineChangeDeg is double spine)
        {
            notes.Add($"{label}: spine angle changed about {spine:+0.0;-0.0}° from address to impact.");
        }

        if (m.ClubTrackPct is double club)
        {
            notes.Add($"{label}: club head tracked on about {club:0}% of sampled frames.");
        }
    }

    private static string DescribeShot(BayShot shot)
    {
        var carry = shot.CarryMeters is double meters
            ? $", carry {meters * 1.0936133:0} yd"
            : "";
        return $"Ball speed {shot.Ball.SpeedMps * 2.236936:0.0} mph, launch {shot.Ball.VlaDeg:0.0}°, start {shot.Ball.HlaDeg:+0.0;-0.0}°, spin {shot.Ball.TotalSpinRpm:0} rpm, axis {shot.Ball.SpinAxisDeg:+0.0;-0.0}°{carry}.";
    }
}
