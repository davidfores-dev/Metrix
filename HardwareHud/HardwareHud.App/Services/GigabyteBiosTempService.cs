using System.Management;

namespace HardwareHud.App.Services;

/// <summary>
/// CPU temperature read directly from a Gigabyte motherboard's own BIOS/EC firmware, via the
/// WMI method it exposes for exactly this purpose: the same interface Gigabyte Control Center
/// itself uses. No driver, no third-party app running, no process access -- just a standard WMI
/// method call into a vendor-published class.
///
/// Confirmed empirically (2026-12-03) on a real Gigabyte X570 I AORUS PRO WIFI: returned 70C,
/// a plausible load temperature, as opposed to the generic ACPI thermal zone
/// (MSAcpi_ThermalZoneTemperature) which reported 17C on the same machine -- that generic
/// class is wired to whatever the board's ACPI tables expose, which is frequently not the CPU
/// at all. This Gigabyte-specific class is different: it is the vendor's own, purpose-built
/// interface for this exact reading.
///
/// Reimplemented from this app's own prior work in a separate project
/// (github.com/davidfores-dev/fancontrol, fancontrol/gigabyte.py), which reverse-engineered the
/// exact method/parameter names against Gigabyte Control Center's own behavior.
///
/// Only works on Gigabyte boards that publish this WMI class; returns null everywhere else
/// (most other vendors don't expose anything equivalent -- there is no general standard for
/// this, each motherboard vendor that bothers to expose it does so differently).
/// </summary>
public sealed class GigabyteBiosTempService : IDisposable
{
    private const byte CpuTempInputId = 2;
    private const double MinValidCelsius = 1.0;
    private const double MaxValidCelsius = 125.0;

    private readonly ManagementObject? _instance;
    private readonly bool _available;

    public GigabyteBiosTempService()
    {
        try
        {
            using var cls = new ManagementClass("root\\WMI", "GSA1_ACPIMethod", null);
            foreach (ManagementObject inst in cls.GetInstances())
            {
                _instance = inst;
                break;
            }

            _available = _instance is not null;
        }
        catch
        {
            _available = false;
        }
    }

    public double? ReadCpuTemperatureCelsius()
    {
        if (!_available || _instance is null)
        {
            return null;
        }

        try
        {
            using var inParams = _instance.GetMethodParameters("ZFCGetCurrentTemp");
            inParams["id"] = CpuTempInputId;

            using var outParams = _instance.InvokeMethod("ZFCGetCurrentTemp", inParams, null);
            if (outParams?["value"] is not { } raw)
            {
                return null;
            }

            var celsius = (double)Convert.ToInt32(raw);
            return celsius is > MinValidCelsius and < MaxValidCelsius ? celsius : null;
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _instance?.Dispose();
    }
}
