using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace BayControl.Host.Services.Clips;

public sealed record DirectShowDevice(int Index, string Name, string DevicePath)
{
    public bool IsVirtual =>
        Name.Contains("Virtual Camera", StringComparison.OrdinalIgnoreCase)
        || DevicePath.Contains("@device_sw_", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Lists DirectShow video input devices in the same order OpenCV's DirectShow backend uses for indices.
/// Enumeration reads names without opening the cameras.
/// </summary>
public static class DirectShowDevices
{
    private static readonly Guid VideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    private static readonly Guid PropertyBagId = new("55272A00-42CB-11CE-8135-00AA004BB851");

    public static IReadOnlyList<DirectShowDevice> Enumerate()
    {
        var result = new List<DirectShowDevice>();
        object? devEnum = null;
        IEnumMoniker? enumMoniker = null;
        try
        {
            devEnum = new SystemDeviceEnum();
            var category = VideoInputDeviceCategory;
            var hr = ((ICreateDevEnum)devEnum).CreateClassEnumerator(ref category, out enumMoniker, 0);
            if (hr != 0 || enumMoniker is null)
            {
                return result;
            }

            var monikers = new IMoniker[1];
            var index = 0;
            while (enumMoniker.Next(1, monikers, IntPtr.Zero) == 0)
            {
                var moniker = monikers[0];
                try
                {
                    var name = ReadFriendlyName(moniker) ?? $"Camera {index}";
                    var path = "";
                    try
                    {
                        moniker.GetDisplayName(null!, null!, out path);
                    }
                    catch
                    {
                        // path is optional
                    }

                    result.Add(new DirectShowDevice(index, name, path ?? ""));
                    index++;
                }
                finally
                {
                    Marshal.ReleaseComObject(moniker);
                }
            }
        }
        catch
        {
            // Caller falls back to probing indices.
        }
        finally
        {
            if (enumMoniker is not null)
            {
                Marshal.ReleaseComObject(enumMoniker);
            }

            if (devEnum is not null)
            {
                Marshal.ReleaseComObject(devEnum);
            }
        }

        return result;
    }

    private static string? ReadFriendlyName(IMoniker moniker)
    {
        object? bagObj = null;
        try
        {
            var iid = PropertyBagId;
            moniker.BindToStorage(null!, null!, ref iid, out bagObj);
            if (bagObj is IPropertyBag bag && bag.Read("FriendlyName", out var value, IntPtr.Zero) == 0)
            {
                return value as string;
            }
        }
        catch
        {
            // unnamed device
        }
        finally
        {
            if (bagObj is not null)
            {
                Marshal.ReleaseComObject(bagObj);
            }
        }

        return null;
    }

    [ComImport]
    [Guid("62BE5D10-60EB-11D0-BD3B-00A0C911CE86")]
    private class SystemDeviceEnum
    {
    }

    [ComImport]
    [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig]
        int CreateClassEnumerator([In] ref Guid type, out IEnumMoniker? enumMoniker, [In] int flags);
    }

    [ComImport]
    [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read(
            [MarshalAs(UnmanagedType.LPWStr)] string propName,
            [MarshalAs(UnmanagedType.Struct)] out object value,
            IntPtr errorLog);

        [PreserveSig]
        int Write([MarshalAs(UnmanagedType.LPWStr)] string propName, [MarshalAs(UnmanagedType.Struct)] ref object value);
    }
}
