using LibreHardwareMonitor.Hardware;

namespace Metrix.App.Services;

/// <summary>
/// Real CPU Package temperature via LibreHardwareMonitorLib, backed by PawnIO -- a signed,
/// open-source (GPL/LGPL) kernel driver that only exposes a narrow, whitelisted set of read
/// operations per hardware module (for Intel: just the documented IA32_PACKAGE_THERM_STATUS /
/// MSR_TEMPERATURE_TARGET registers, nothing else). This is an optional, opt-in source: unlike
/// every other sensor in this app, it requires installing a driver, so it is off by default and
/// only enabled from Settings with an explicit prompt (see SettingsWindow).
///
/// Works for both Intel and AMD: LibreHardwareMonitorLib picks the matching PawnIO module
/// (IntelMSR, AMDFamily17, RyzenSMU, ...) for whatever CPU is actually installed.
///
/// Confirmed empirically (2026-12-05) on a real Intel Core i7-7700HQ (Kaby Lake, ASUS GL502VMK):
/// Package temperature moved from 49C at idle to 96C after 8s of full-load across all cores,
/// matching per-core readings and TjMax distance -- a live, CPU-linked value, not the frozen
/// placeholder the generic ACPI thermal zone (MSAcpi_ThermalZoneTemperature) gave on this same
/// machine.
///
/// Reading these registers needs the calling process to be elevated (same as LibreHardwareMonitor
/// itself requires); if Metrix isn't running as Administrator this returns null rather than a
/// stale/wrong value, same "never show an invented reading" rule as every other sensor here.
/// </summary>
public sealed class LibreHardwareMonitorCpuTempService : IDisposable
{
    private const float MinValidCelsius = 1.0f;
    private const float MaxValidCelsius = 125.0f;

    private Computer? _computer;
    private bool _initFailed;

    public double? ReadCpuTemperatureCelsius()
    {
        if (_initFailed || !IsElevated())
        {
            return null;
        }

        try
        {
            // Open() re-enumerates hardware and (re-)establishes the driver session -- calling
            // it on every tick, not just once, raced with the sensor refresh below often enough
            // to read back no value at all that tick (the HUD flickering between a real
            // temperature and "N/D" every ~500ms). Open once, then just Update() from then on,
            // which is the refresh LibreHardwareMonitorLib actually expects per read.
            if (_computer is null)
            {
                _computer = new Computer { IsCpuEnabled = true };
                _computer.Open();
            }

            double? best = null;
            foreach (var hardware in _computer.Hardware)
            {
                if (hardware.HardwareType != HardwareType.Cpu)
                {
                    continue;
                }

                hardware.Update();
                foreach (var sensor in hardware.Sensors)
                {
                    if (sensor.SensorType != SensorType.Temperature || sensor.Value is not { } value)
                    {
                        continue;
                    }

                    if (value is <= MinValidCelsius or >= MaxValidCelsius)
                    {
                        continue;
                    }

                    // "CPU Package" is the one real, vendor-reported die/package temperature;
                    // per-core readings are real too but less representative, so only fall back
                    // to them (the max, since that is what actually limits sustained clocks) if
                    // this particular CPU/module doesn't expose a package-level sensor.
                    if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    {
                        return value;
                    }

                    if (best is null || value > best)
                    {
                        best = value;
                    }
                }
            }

            return best;
        }
        catch
        {
            _initFailed = true;
            return null;
        }
    }

    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    public void Dispose()
    {
        _computer?.Close();
    }
}
