using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace BayControl.Host.Services.Clips;

public sealed class PoseEstimator : IDisposable
{
    public const string ModelFileName = "movenet-lightning.onnx";
    public const string ExpectedSha256 = "1AD4F8D6C2F776A9967DB3993C9CA740BC350104F9D37C151DC183FC29A464AD";
    private const int InputSize = 192;

    private readonly object _gate = new();
    private InferenceSession? _session;
    private bool _disposed;

    public bool IsAvailable => _session is not null;
    public string? LoadError { get; private set; }

    public PoseEstimator(string? modelPath = null)
    {
        var path = modelPath ?? FindModel();
        if (path is null || !File.Exists(path))
        {
            LoadError = "Pose model is not installed.";
            return;
        }

        try
        {
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            if (!string.Equals(hash, ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                LoadError = "Pose model hash does not match the bundled MoveNet file.";
                return;
            }

            var options = new SessionOptions
            {
                InterOpNumThreads = 1,
                IntraOpNumThreads = 2,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };
            _session = new InferenceSession(path, options);
        }
        catch (Exception ex)
        {
            LoadError = ex.Message;
            _session = null;
        }
    }

    public PoseKeypoint[]? Estimate(Mat bgr)
    {
        if (_session is null || bgr.Empty())
        {
            return null;
        }

        var width = bgr.Width;
        var height = bgr.Height;
        var scale = Math.Min(InputSize / (float)width, InputSize / (float)height);
        var scaledW = Math.Max(1, (int)Math.Round(width * scale));
        var scaledH = Math.Max(1, (int)Math.Round(height * scale));
        var padX = (InputSize - scaledW) / 2;
        var padY = (InputSize - scaledH) / 2;

        using var rgb = new Mat();
        Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
        using var resized = new Mat();
        Cv2.Resize(rgb, resized, new OpenCvSharp.Size(scaledW, scaledH));
        using var canvas = new Mat(InputSize, InputSize, MatType.CV_8UC3, Scalar.All(0));
        resized.CopyTo(canvas[new Rect(padX, padY, scaledW, scaledH)]);

        var tensor = new DenseTensor<int>(new[] { 1, InputSize, InputSize, 3 });
        for (var y = 0; y < InputSize; y++)
        {
            for (var x = 0; x < InputSize; x++)
            {
                var pixel = canvas.At<Vec3b>(y, x);
                tensor[0, y, x, 0] = pixel.Item0;
                tensor[0, y, x, 1] = pixel.Item1;
                tensor[0, y, x, 2] = pixel.Item2;
            }
        }

        float[] output;
        lock (_gate)
        {
            if (_session is null)
            {
                return null;
            }

            using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor("input", tensor) });
            output = results.First().AsEnumerable<float>().ToArray();
        }

        if (output.Length < 17 * 3)
        {
            return null;
        }

        var joints = new PoseKeypoint[17];
        for (var i = 0; i < 17; i++)
        {
            var yNorm = output[i * 3];
            var xNorm = output[i * 3 + 1];
            var score = output[i * 3 + 2];
            var xPx = xNorm * InputSize;
            var yPx = yNorm * InputSize;
            var xImg = (xPx - padX) / scale;
            var yImg = (yPx - padY) / scale;
            joints[i] = new PoseKeypoint
            {
                X = Math.Clamp(xImg / width, 0f, 1f),
                Y = Math.Clamp(yImg / height, 0f, 1f),
                Score = score
            };
        }

        return joints;
    }

    public static string? FindModel()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Assets", "models", ModelFileName),
            Path.Combine(AppContext.BaseDirectory, "models", ModelFileName)
        };

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir is not null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "host", "Assets", "models", ModelFileName));
            candidates.Add(Path.Combine(dir.FullName, "Assets", "models", ModelFileName));
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            _session?.Dispose();
            _session = null;
        }
    }
}
