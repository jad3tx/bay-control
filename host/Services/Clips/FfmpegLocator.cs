namespace BayControl.Host.Services.Clips;

public static class FfmpegLocator
{
    private static string? _cached;
    private static bool _searched;
    private static readonly object Gate = new();

    public static string? Find()
    {
        lock (Gate)
        {
            if (_searched)
            {
                return _cached;
            }

            _searched = true;
            _cached = Locate();
            return _cached;
        }
    }

    private static string? Locate()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"),
        };

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                candidates.Add(Path.Combine(dir.Trim().Trim('"'), "ffmpeg.exe"));
            }
            catch
            {
                // invalid PATH entry
            }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var winget = Path.Combine(local, "Microsoft", "WinGet", "Packages");
        if (Directory.Exists(winget))
        {
            try
            {
                candidates.AddRange(Directory.EnumerateFiles(winget, "ffmpeg.exe", SearchOption.AllDirectories));
            }
            catch
            {
                // ignore unreadable folders
            }
        }

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
        {
            try
            {
                candidates.AddRange(Directory.EnumerateFiles(downloads, "ffmpeg.exe", SearchOption.AllDirectories)
                    .Take(20));
            }
            catch
            {
                // ignore unreadable folders
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }
}

/// <summary>Splits a concatenated MJPEG byte stream into individual JPEG images.</summary>
public sealed class MjpegSplitter
{
    private readonly List<byte> _buffer = new(256 * 1024);

    public IEnumerable<byte[]> Push(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            _buffer.Add(b);
        }

        var frames = new List<byte[]>();
        while (true)
        {
            var start = FindMarker(0, 0xD8);
            if (start < 0)
            {
                // Keep a trailing 0xFF that may be the first half of a start marker.
                if (_buffer.Count > 1)
                {
                    var keep = _buffer[^1] == 0xFF ? 1 : 0;
                    var last = _buffer[^1];
                    _buffer.Clear();
                    if (keep == 1)
                    {
                        _buffer.Add(last);
                    }
                }

                break;
            }

            if (start > 0)
            {
                _buffer.RemoveRange(0, start);
            }

            var end = FindImageEnd();
            if (end < 0)
            {
                break;
            }

            var length = end + 2;
            frames.Add(_buffer.GetRange(0, length).ToArray());
            _buffer.RemoveRange(0, length);
        }

        return frames;
    }

    /// <summary>
    /// Returns the index of the 0xFF of the EOI marker for the image starting at buffer index 0.
    /// Walks marker segments by length so an embedded thumbnail inside metadata cannot end the frame early.
    /// </summary>
    private int FindImageEnd()
    {
        var i = 2;
        var inScan = false;
        while (i + 1 < _buffer.Count)
        {
            if (inScan)
            {
                if (_buffer[i] != 0xFF)
                {
                    i++;
                    continue;
                }

                var next = _buffer[i + 1];
                if (next == 0x00 || next == 0xFF || (next >= 0xD0 && next <= 0xD7))
                {
                    i += 2;
                    continue;
                }

                if (next == 0xD9)
                {
                    return i;
                }

                inScan = false;
                continue;
            }

            if (_buffer[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = _buffer[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }

            if (marker == 0xD9)
            {
                return i;
            }

            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
            {
                i += 2;
                continue;
            }

            if (i + 3 >= _buffer.Count)
            {
                return -1;
            }

            var segmentLength = (_buffer[i + 2] << 8) | _buffer[i + 3];
            if (segmentLength < 2)
            {
                return -1;
            }

            if (marker == 0xDA)
            {
                inScan = true;
            }

            i += 2 + segmentLength;
        }

        return -1;
    }

    private int FindMarker(int from, byte marker)
    {
        for (var i = Math.Max(from, 0); i < _buffer.Count - 1; i++)
        {
            if (_buffer[i] == 0xFF && _buffer[i + 1] == marker)
            {
                return i;
            }
        }

        return -1;
    }

    public static (int Width, int Height) ReadJpegSize(byte[] jpeg)
    {
        var i = 2;
        while (i + 9 < jpeg.Length)
        {
            if (jpeg[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = jpeg[i + 1];
            if (marker == 0xFF)
            {
                i++;
                continue;
            }

            if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }

            var segmentLength = (jpeg[i + 2] << 8) | jpeg[i + 3];
            var isSof = marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC);
            if (isSof)
            {
                var height = (jpeg[i + 5] << 8) | jpeg[i + 6];
                var width = (jpeg[i + 7] << 8) | jpeg[i + 8];
                return (width, height);
            }

            if (marker == 0xDA)
            {
                break;
            }

            i += 2 + segmentLength;
        }

        return (0, 0);
    }
}
