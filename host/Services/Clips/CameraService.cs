using OpenCvSharp;

namespace BayControl.Host.Services.Clips;

public sealed class CameraService : IDisposable
{
    private readonly SettingsService _settings;
    private readonly AppState? _state;
    private readonly object _gate = new();
    private readonly Dictionary<string, CameraCaptureSession> _sessions = new();

    public CameraService(SettingsService settings, AppState? state = null)
    {
        _settings = settings;
        _state = state;
    }

    public event Action? Changed;

    public IReadOnlyList<VideoDeviceInfo> EnumerateDevices()
    {
        var dshow = DirectShowDevices.Enumerate();
        if (dshow.Count > 0)
        {
            var nameCounts = dshow.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            return dshow
                .Where(d => !d.IsVirtual)
                .Select(d => new VideoDeviceInfo(
                    Id: nameCounts[d.Name] > 1 ? $"{d.Name} #{d.Index}" : d.Name,
                    Name: d.IsVirtual ? $"{d.Name} (virtual)" : $"{d.Name}  [{d.Index}]",
                    Index: d.Index))
                .ToList();
        }

        return ProbeIndices();
    }

    private IReadOnlyList<VideoDeviceInfo> ProbeIndices()
    {
        HashSet<int> activeIndices;
        lock (_gate)
        {
            activeIndices = _sessions.Values
                .Select(s => s.Index)
                .Where(idx => idx >= 0)
                .ToHashSet();
        }

        var list = new List<VideoDeviceInfo>();
        // Probe indices 0..7 — avoid reopening indices already held by an active session.
        for (var i = 0; i < 8; i++)
        {
            if (activeIndices.Contains(i))
            {
                list.Add(new VideoDeviceInfo(Id: i.ToString(), Name: $"Camera {i}", Index: i));
                continue;
            }

            try
            {
                using var cap = new VideoCapture(i, VideoCaptureAPIs.DSHOW);
                if (!cap.IsOpened())
                {
                    cap.Open(i, VideoCaptureAPIs.MSMF);
                }

                if (!cap.IsOpened())
                {
                    continue;
                }

                list.Add(new VideoDeviceInfo(Id: i.ToString(), Name: $"Camera {i}", Index: i));
                cap.Release();
            }
            catch
            {
                // skip
            }
        }

        return list;
    }

    /// <summary>
    /// Resolves a saved camera id, which may be a DirectShow index ("0") or a device name
    /// ("OBSBOT Meet SE 2 StreamCamera"), to the current DirectShow index and friendly name.
    /// </summary>
    public static (int Index, string? Name)? ResolveDevice(string deviceId, IReadOnlyList<DirectShowDevice> devices)
    {
        var id = deviceId.Trim();
        if (devices.Count == 0)
        {
            return int.TryParse(id, out var raw) ? (raw, null) : null;
        }

        if (int.TryParse(id, out var index))
        {
            var byIndex = devices.FirstOrDefault(d => d.Index == index);
            if (byIndex is null)
            {
                return (index, null);
            }

            // A numeric index can land on a software virtual camera when enumeration order shifts.
            // Prefer the physical camera at the same position among hardware devices.
            if (byIndex.IsVirtual)
            {
                var hardware = devices.Where(d => !d.IsVirtual).ToList();
                if (index < hardware.Count)
                {
                    var replacement = hardware[index];
                    return (replacement.Index, replacement.Name);
                }
            }

            return (byIndex.Index, byIndex.Name);
        }

        var duplicateSuffix = id.LastIndexOf(" #", StringComparison.Ordinal);
        if (duplicateSuffix > 0 && int.TryParse(id[(duplicateSuffix + 2)..], out var dupIndex))
        {
            var dupName = id[..duplicateSuffix];
            var dup = devices.FirstOrDefault(d => d.Index == dupIndex && d.Name.Equals(dupName, StringComparison.OrdinalIgnoreCase));
            if (dup is not null)
            {
                return (dup.Index, dup.Name);
            }

            id = dupName;
        }

        var match = devices.FirstOrDefault(d => d.Name.Equals(id, StringComparison.OrdinalIgnoreCase))
                    ?? devices.FirstOrDefault(d => d.Name.Contains(id, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : (match.Index, match.Name);
    }

    public IReadOnlyDictionary<string, CameraCaptureSession> Sessions
    {
        get
        {
            lock (_gate)
            {
                return _sessions.ToDictionary(kv => kv.Key, kv => kv.Value);
            }
        }
    }

    public void ApplySettingsAndRestart()
    {
        StopAll();
        if (!_settings.Current.ClipCaptureEnabled)
        {
            Changed?.Invoke();
            return;
        }

        var keepMs = _settings.Current.ClipPreRollMs + _settings.Current.ClipPostRollMs + 1500;
        var width = _settings.Current.ClipWidth;
        var height = _settings.Current.ClipHeight;
        var fps = _settings.Current.ClipFps;
        var devices = DirectShowDevices.Enumerate();

        TryStart(CameraRoles.FaceOn, _settings.Current.CameraFaceOnDeviceId, keepMs, width, height, fps, devices);
        TryStart(CameraRoles.DownTheLine, _settings.Current.CameraDtlDeviceId, keepMs, width, height, fps, devices);
        TryStart(CameraRoles.ClubFace, _settings.Current.CameraClubFaceDeviceId, keepMs, width, height, fps, devices);
        Changed?.Invoke();
    }

    public void StopAll()
    {
        lock (_gate)
        {
            foreach (var s in _sessions.Values)
            {
                s.Dispose();
            }

            _sessions.Clear();
        }

        Changed?.Invoke();
    }

    public string StatusSummary()
    {
        lock (_gate)
        {
            if (!_settings.Current.ClipCaptureEnabled)
            {
                return "clips off";
            }

            if (_sessions.Count == 0)
            {
                return "no cameras selected";
            }

            var now = DateTimeOffset.UtcNow;
            var parts = _sessions.Values.Select(s =>
            {
                var name = CameraRoles.DisplayName(s.Role);
                if (s.IsRunning && s.FramesCaptured > 0)
                {
                    var ageSec = s.LastFrameUtc.HasValue ? (now - s.LastFrameUtc.Value).TotalSeconds : 99;
                    if (ageSec >= 3.0)
                    {
                        return $"{name} (stalled)";
                    }

                    var fps = s.MeasuredFps;
                    var dropped = s.DroppedFrames > 0 ? $", dropped {s.DroppedFrames}" : "";
                    return fps >= 1 ? $"{name}✓ {fps:0}fps{dropped}" : $"{name}✓";
                }

                return string.IsNullOrEmpty(s.LastError) ? $"{name}…" : $"{name}✗";
            });
            return string.Join(" · ", parts);
        }
    }

    private void TryStart(
        string role,
        string? deviceId,
        int keepMs,
        int width,
        int height,
        int fps,
        IReadOnlyList<DirectShowDevice> devices)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        var resolved = ResolveDevice(deviceId, devices);
        if (resolved is null)
        {
            _state?.LogAction($"cam:{role}:device \"{deviceId}\" not found");
            return;
        }

        var (index, name) = resolved.Value;
        if (name is not null && !string.Equals(name, deviceId, StringComparison.OrdinalIgnoreCase) && int.TryParse(deviceId, out _))
        {
            _state?.LogAction($"cam:{role}:index {deviceId} -> \"{name}\" (index {index})");
        }

        var session = new CameraCaptureSession(
            role, deviceId, index, width, height, fps, keepMs,
            msg => _state?.LogAction(msg),
            name);
        lock (_gate)
        {
            _sessions[role] = session;
        }

        session.Start();
    }

    public void Dispose() => StopAll();
}
