namespace Kanawanagasaki.LlmPlaysScreeps.App.Infrastructure;

using System.Runtime.InteropServices;
using System.Management;

public static class GpuCapability
{
    private static GpuInfo? _cached;

    public static GpuInfo Detect()
    {
        if (_cached is not null)
            return _cached;

        var info = new GpuInfo();

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            info.Available = false;
            info.Reason = "Not running on Windows";
            _cached = info;
            return info;
        }

        var adapterInfo = QueryGpuAdapters();
        if (0 < adapterInfo.Count)
        {
            info.GpuAdapterName = adapterInfo[0].Name;
            info.GpuVendor = adapterInfo[0].Vendor;
        }

        var hr = TryCreateDevice(D3DDriverType.Hardware, out var featureLevel);
        if (hr == S_OK)
        {
            info.Available = true;
            info.IsHardwareAccelerated = true;
            info.FeatureLevel = featureLevel;
            info.Reason = string.IsNullOrEmpty(info.GpuAdapterName)
                ? $"D3D11 hardware device created (Feature Level {FeatureLevelToString(featureLevel)})"
                : $"D3D11 hardware device created: {info.GpuAdapterName} (Feature Level {FeatureLevelToString(featureLevel)})";
            _cached = info;
            return info;
        }

        var hardwareError = hr;

        hr = TryCreateDevice(D3DDriverType.Warp, out featureLevel);
        if (hr == S_OK)
        {
            info.Available = true;
            info.IsHardwareAccelerated = false;
            info.IsWarpFallback = true;
            info.FeatureLevel = featureLevel;
            info.Reason = $"D3D11 WARP device created (Feature Level {FeatureLevelToString(featureLevel)}). Hardware D3D11 failed: 0x{hardwareError:X8}";
            _cached = info;
            return info;
        }

        info.Available = false;
        info.Reason = $"D3D11 device creation failed: hardware=0x{hardwareError:X8}, WARP=0x{hr:X8}";
        _cached = info;
        return info;
    }

    public static bool IsGpuAvailable()
        => Detect().Available;

    private static List<(string Name, GpuVendor Vendor)> QueryGpuAdapters()
    {
        var result = new List<(string Name, GpuVendor Vendor)>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, AdapterCompatibility FROM Win32_VideoController");

            foreach (var obj in searcher.Get())
            {
                var name = obj["Name"]?.ToString() ?? "";
                var vendorStr = obj["AdapterCompatibility"]?.ToString() ?? "";

                var vendor = vendorStr.ToLowerInvariant() switch
                {
                    "nvidia" => GpuVendor.Nvidia,
                    "nvidia corporation" => GpuVendor.Nvidia,
                    "advanced micro devices, inc." => GpuVendor.AMD,
                    "amd" => GpuVendor.AMD,
                    "ati technologies inc." => GpuVendor.AMD,
                    "intel corporation" => GpuVendor.Intel,
                    "intel" => GpuVendor.Intel,
                    "microsoft" => GpuVendor.Microsoft,
                    "microsoft corporation" => GpuVendor.Microsoft,
                    _ => GpuVendor.Unknown
                };

                if (!string.IsNullOrEmpty(name))
                {
                    result.Add((name, vendor));
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[GpuCapability] WMI query failed (non-critical): {ex.Message}");
        }

        result.Sort((a, b) =>
        {
            var priority = new Dictionary<GpuVendor, int>
            {
                [GpuVendor.Nvidia] = 0,
                [GpuVendor.AMD] = 1,
                [GpuVendor.Intel] = 2,
                [GpuVendor.Microsoft] = 3,
                [GpuVendor.Unknown] = 4,
            };
            return priority.GetValueOrDefault(a.Vendor, 5) - priority.GetValueOrDefault(b.Vendor, 5);
        });

        return result;
    }

    private static int TryCreateDevice(D3DDriverType driverType, out int featureLevel)
    {
        featureLevel = 0;

        try
        {
            var hr = D3D11CreateDevice(
                IntPtr.Zero,                       // Default adapter
                driverType,
                IntPtr.Zero,                       // No software rasterizer module
                0,                                 // No creation flags
                IntPtr.Zero,                       // Default feature levels
                0,                                 // Default feature level count
                D3D11SdkVersion,
                out IntPtr device,
                out featureLevel,
                out IntPtr immediateContext);

            if (hr == S_OK)
            {
                if (device != IntPtr.Zero)
                    Marshal.Release(device);
                if (immediateContext != IntPtr.Zero)
                    Marshal.Release(immediateContext);
            }

            return hr;
        }
        catch (DllNotFoundException)
        {
            featureLevel = 0;
            return -1; // d3d11.dll not found
        }
        catch (EntryPointNotFoundException)
        {
            featureLevel = 0;
            return -1; // D3D11CreateDevice not found
        }
    }

    private static string FeatureLevelToString(int fl)
    {
        return fl switch
        {
            0xC600 => "12_2",
            0xC100 => "12_1",
            0xC000 => "12_0",
            0xB100 => "11_1",
            0xB000 => "11_0",
            0xA100 => "10_1",
            0xA000 => "10_0",
            0x9300 => "9_3",
            0x9200 => "9_2",
            0x9100 => "9_1",
            _ => $"0x{fl:X8}"
        };
    }

    #region P/Invoke

    [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice")]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        D3DDriverType DriverType,
        IntPtr Software,
        int Flags,
        IntPtr pFeatureLevels,
        int FeatureLevels,
        int SDKVersion,
        out IntPtr ppDevice,
        out int pFeatureLevel,
        out IntPtr ppImmediateContext);

    #endregion

    private const int S_OK = 0;
    private const int D3D11SdkVersion = 7;

    private enum D3DDriverType
    {
        Unknown = 0,
        Hardware = 1,  // D3D_DRIVER_TYPE_HARDWARE
        Reference = 2,
        Null = 3,
        Software = 4,  // D3D_DRIVER_TYPE_SOFTWARE
        Warp = 5,      // D3D_DRIVER_TYPE_WARP
    }
}

public enum GpuVendor
{
    Unknown,
    Nvidia,
    AMD,
    Intel,
    Microsoft,
}

public sealed class GpuInfo
{
    public bool Available { get; set; }
    public bool IsHardwareAccelerated { get; set; }
    public bool IsWarpFallback { get; set; }
    public int FeatureLevel { get; set; }
    public string Reason { get; set; } = "Not yet detected";
    public string? GpuAdapterName { get; set; }
    public GpuVendor GpuVendor { get; set; }

    public override string ToString()
    {
        var mode = !Available ? "Unavailable" :
                   IsHardwareAccelerated ? "Hardware" :
                   IsWarpFallback ? "WARP" : "Unknown";
        return $"GPU: {mode} - {Reason}";
    }
}
