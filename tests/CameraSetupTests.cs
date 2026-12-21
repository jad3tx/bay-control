using System.Diagnostics;
using BayControl.Host.Services.Clips;

namespace BayControl.Tests;

public class CameraSetupTests
{
    [Fact]
    public void MjpegSplitter_splits_concatenated_150fps_stream()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bay_mjpeg_{Guid.NewGuid():N}.bin");
        var ffmpeg = FfmpegLocator.Find();
        if (ffmpeg is null)
        {
            return;
        }

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = $"-hide_banner -loglevel error -f lavfi -i testsrc=size=1280x720:rate=150 -t 2 -c:v mjpeg -f mjpeg -y \"{path}\"",
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            proc.WaitForExit(30000);
            Assert.True(File.Exists(path));

            var data = File.ReadAllBytes(path);
            var splitter = new MjpegSplitter();
            var frames = new List<byte[]>();
            const int chunk = 7000;
            for (var offset = 0; offset < data.Length; offset += chunk)
            {
                var length = Math.Min(chunk, data.Length - offset);
                frames.AddRange(splitter.Push(data.AsSpan(offset, length)));
            }

            Assert.Equal(300, frames.Count);
            foreach (var frame in frames)
            {
                Assert.Equal(0xFF, frame[0]);
                Assert.Equal(0xD8, frame[1]);
                Assert.Equal(0xFF, frame[^2]);
                Assert.Equal(0xD9, frame[^1]);
                Assert.Equal((1280, 720), MjpegSplitter.ReadJpegSize(frame));
            }
        }
        finally
        {
            try { File.Delete(path); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void ResolveDevice_accepts_friendly_name_and_skips_virtual_camera_for_index()
    {
        var devices = new List<DirectShowDevice>
        {
            new(0, "OBS Virtual Camera", "@device_sw_{860BB310}"),
            new(1, "OBSBOT Meet SE 2 StreamCamera", "@device_pnp_\\\\?\\usb#vid_3564&pid_ff09"),
            new(2, "OBSBOT Meet SE StreamCamera", "@device_pnp_\\\\?\\usb#vid_3564&pid_fefe"),
        };

        Assert.True(devices[0].IsVirtual);
        Assert.False(devices[1].IsVirtual);

        var byName = CameraService.ResolveDevice("OBSBOT Meet SE StreamCamera", devices);
        Assert.Equal((2, "OBSBOT Meet SE StreamCamera"), byName);

        var byIndex = CameraService.ResolveDevice("0", devices);
        Assert.Equal((1, "OBSBOT Meet SE 2 StreamCamera"), byIndex);

        var second = CameraService.ResolveDevice("1", devices);
        Assert.Equal((1, "OBSBOT Meet SE 2 StreamCamera"), second);

        Assert.Null(CameraService.ResolveDevice("Missing Camera", devices));
    }
}
