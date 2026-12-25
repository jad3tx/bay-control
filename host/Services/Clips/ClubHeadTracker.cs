using OpenCvSharp;

namespace BayControl.Host.Services.Clips;

/// <summary>
/// Tracks the club head from frame-to-frame motion outside the body.
/// The path breaks when the head cannot be followed confidently.
/// </summary>
public sealed class ClubHeadTracker
{
    private Mat? _prevGray;
    private float? _lastX;
    private float? _lastY;
    private int _misses;

    public ClubSample? Observe(Mat bgr, int timeMs, PoseKeypoint[]? joints)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new OpenCvSharp.Size(5, 5), 0);

        if (_prevGray is null || _prevGray.Size() != gray.Size())
        {
            _prevGray?.Dispose();
            _prevGray = gray.Clone();
            return null;
        }

        using var diff = new Mat();
        Cv2.Absdiff(gray, _prevGray, diff);
        _prevGray.Dispose();
        _prevGray = gray.Clone();

        Cv2.Threshold(diff, diff, 22, 255, ThresholdTypes.Binary);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(3, 3));
        Cv2.MorphologyEx(diff, diff, MorphTypes.Open, kernel);

        MaskBody(diff, joints);

        Cv2.FindContours(diff, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var width = bgr.Width;
        var height = bgr.Height;
        var minArea = Math.Max(6, width * height / 80000.0);
        var maxArea = width * height / 80.0;

        float? bodyX = null;
        float? bodyY = null;
        float handReach = 0;
        if (joints is not null &&
            SwingGeometry.TryMid(joints, SwingGeometry.LeftShoulder, SwingGeometry.RightShoulder, out var sx, out var sy))
        {
            bodyX = sx;
            bodyY = sy;
            if (SwingGeometry.TryHands(joints, out var hx, out var hy))
            {
                handReach = (float)SwingGeometry.Distance(sx, sy, hx, hy);
            }
        }

        (float X, float Y, double Score)? best = null;
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea || area > maxArea)
            {
                continue;
            }

            var moments = Cv2.Moments(contour);
            if (Math.Abs(moments.M00) < 1e-3)
            {
                continue;
            }

            var x = (float)(moments.M10 / moments.M00 / width);
            var y = (float)(moments.M01 / moments.M00 / height);
            var score = area;

            if (bodyX is float bx && bodyY is float by)
            {
                var fromBody = SwingGeometry.Distance(x, y, bx, by);
                if (fromBody < 0.06)
                {
                    continue;
                }

                // Prefer motion farther from the torso than the hands, which is where the head usually is.
                if (handReach > 0.02 && fromBody + 0.01 < handReach * 0.85)
                {
                    score *= 0.25;
                }
                else
                {
                    score *= 1.0 + fromBody;
                }
            }

            if (_lastX is float lx && _lastY is float ly)
            {
                var jump = SwingGeometry.Distance(x, y, lx, ly);
                if (jump > 0.22)
                {
                    continue;
                }

                score *= 1.0 / (0.04 + jump);
            }

            if (best is null || score > best.Value.Score)
            {
                best = (x, y, score);
            }
        }

        if (best is null)
        {
            _misses++;
            if (_misses > 4)
            {
                _lastX = null;
                _lastY = null;
            }

            return null;
        }

        _misses = 0;
        _lastX = best.Value.X;
        _lastY = best.Value.Y;
        return new ClubSample { TimeMs = timeMs, X = best.Value.X, Y = best.Value.Y };
    }

    public void Reset()
    {
        _prevGray?.Dispose();
        _prevGray = null;
        _lastX = null;
        _lastY = null;
        _misses = 0;
    }

    private static void MaskBody(Mat motion, PoseKeypoint[]? joints)
    {
        if (joints is null)
        {
            return;
        }

        var xs = new List<int>();
        var ys = new List<int>();
        for (var i = 0; i < joints.Length; i++)
        {
            if (joints[i].Score < SwingGeometry.MinScore)
            {
                continue;
            }

            xs.Add((int)(joints[i].X * motion.Width));
            ys.Add((int)(joints[i].Y * motion.Height));
        }

        if (xs.Count < 4)
        {
            return;
        }

        var padX = Math.Max(8, motion.Width / 28);
        var padY = Math.Max(8, motion.Height / 28);
        var x0 = Math.Clamp(xs.Min() - padX, 0, motion.Width - 1);
        var y0 = Math.Clamp(ys.Min() - padY, 0, motion.Height - 1);
        var x1 = Math.Clamp(xs.Max() + padX, 0, motion.Width - 1);
        var y1 = Math.Clamp(ys.Max() + padY, 0, motion.Height - 1);
        if (x1 <= x0 || y1 <= y0)
        {
            return;
        }

        // Keep a margin so the club, which often leaves the body box, is not erased.
        var insetX = Math.Max(2, (x1 - x0) / 8);
        var insetTop = Math.Max(2, (y1 - y0) / 10);
        Cv2.Rectangle(
            motion,
            new Rect(x0 + insetX, y0 + insetTop, Math.Max(1, x1 - x0 - insetX * 2), Math.Max(1, (y1 - y0) * 2 / 3)),
            Scalar.All(0),
            -1);
    }
}
