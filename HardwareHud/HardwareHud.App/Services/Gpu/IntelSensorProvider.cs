namespace HardwareHud.App.Services.Gpu;

/// <summary>
/// Placeholder for Intel GPUs (integrated or Arc). Intel's user-mode monitoring path is the
/// Graphics Control Library (igcl, "ControlLib.dll", shipped with the Intel driver) exposing
/// Level-Zero Sysman temperature/fan queries. It is far less standardized across driver
/// versions than AMD ADL or NVIDIA NVAPI, so rather than guess at an unverifiable binding,
/// this reports "unavailable" until it can be implemented and tested against real Intel
/// hardware (integrated Intel GPUs usually share cooling with the CPU and have no fan of
/// their own anyway).
/// </summary>
public sealed class IntelSensorProvider : IGpuSensorProvider
{
    public GpuVendor Vendor => GpuVendor.Intel;

    public bool TryInitialize() => false;

    public GpuSensorReading Read() => new(null, null);

    public void Dispose()
    {
    }
}
