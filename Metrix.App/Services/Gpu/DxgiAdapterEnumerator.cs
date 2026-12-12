using Vortice.DXGI;

namespace Metrix.App.Services.Gpu;

// Authoritative adapter identity for GpuMetricsService's per-adapter grouping. The WMI
// performance counters (Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine/GPUAdapterMemory)
// tag each instance with a "phys_N" segment that the rest of this codebase used to assume was a
// stable per-physical-adapter index. Confirmed wrong on a dual-dGPU laptop (internal GPU +
// Thunderbolt eGPU): every single counter instance from BOTH real adapters reported "phys_0" --
// the OS's GPU scheduler didn't split them by phys_N at all there. The part of those same
// instance names that DOES differ per adapter is the LUID segment (e.g.
// "..._luid_0x00000000_0x007E0B00_phys_0_..."), and DXGI's AdapterLuid is exactly that value --
// so this enumerates adapters via DXGI once and keys everything downstream by LUID instead.
// DXGI's DedicatedVideoMemory is also already a real 64-bit size, unlike
// Win32_VideoController.AdapterRAM (32-bit, wraps past ~4GB), so this replaces the old registry
// VRAM-size lookup too.
public static class DxgiAdapterEnumerator
{
    public readonly record struct Adapter(long Luid, string Name, double TotalVramMb);

    public static IReadOnlyList<Adapter> EnumerateAdapters()
    {
        var result = new List<Adapter>();
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            if (factory is null)
            {
                return result;
            }

            for (uint index = 0; ; index++)
            {
                if (factory.EnumAdapters1(index, out IDXGIAdapter1 adapter).Failure)
                {
                    break;
                }

                using var _ = adapter;
                var desc = adapter.Description1;

                // Skip Microsoft's software/WARP adapter -- not a physical GPU.
                if ((desc.Flags & AdapterFlags.Software) != 0)
                {
                    continue;
                }

                var luid = ((long)desc.Luid.HighPart << 32) | (uint)desc.Luid.LowPart;
                result.Add(new Adapter(luid, desc.Description, desc.DedicatedVideoMemory / 1024.0 / 1024.0));
            }
        }
        catch
        {
            // Any COM/driver failure -- caller treats an empty list as "LUID identity unavailable".
        }

        return result;
    }
}
