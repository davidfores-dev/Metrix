namespace Metrix.App.Services.Gpu;

public readonly record struct GpuSensorReading(double? TemperatureCelsius, double? FanRpm, double? CoreClockMhz = null);

/// <summary>
/// One implementation per GPU vendor, each wrapping only that vendor's own public, user-mode
/// monitoring API (the same DLL already installed by the graphics driver). None of these need
/// -- or are allowed to add -- a kernel driver of their own.
/// </summary>
public interface IGpuSensorProvider : IDisposable
{
    GpuVendor Vendor { get; }

    /// <summary>Attempts to initialize against the installed driver. False if unavailable (wrong vendor, API missing, call failed).</summary>
    bool TryInitialize();

    GpuSensorReading Read();
}
