using OpenCvSharp;

namespace BayControl.Host.Services.Clips;

public static class CameraOrientation
{
    public const int Landscape = 0;
    public const int PortraitRight = 90;
    public const int UpsideDown = 180;
    public const int PortraitLeft = 270;

    public static int Normalize(int degrees)
    {
        var normalized = degrees % 360;
        if (normalized < 0)
        {
            normalized += 360;
        }

        return normalized switch
        {
            90 => PortraitRight,
            180 => UpsideDown,
            270 => PortraitLeft,
            _ => Landscape
        };
    }

    public static bool SwapsSides(int degrees)
    {
        var normalized = Normalize(degrees);
        return normalized is PortraitRight or PortraitLeft;
    }

    public static (int Width, int Height) OutputSize(int width, int height, int degrees) =>
        SwapsSides(degrees) ? (height, width) : (width, height);

    public static string Label(int degrees) => Normalize(degrees) switch
    {
        PortraitRight => "Portrait, rotate right",
        PortraitLeft => "Portrait, rotate left",
        UpsideDown => "Upside down",
        _ => "Landscape"
    };

    public static void Apply(Mat frame, int degrees)
    {
        switch (Normalize(degrees))
        {
            case PortraitRight:
                Cv2.Rotate(frame, frame, RotateFlags.Rotate90Clockwise);
                break;
            case UpsideDown:
                Cv2.Rotate(frame, frame, RotateFlags.Rotate180);
                break;
            case PortraitLeft:
                Cv2.Rotate(frame, frame, RotateFlags.Rotate90Counterclockwise);
                break;
        }
    }
}
