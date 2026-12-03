using System.Runtime.InteropServices;

namespace HardwareHud.App.Services;

/// <summary>
/// RAM usage via GlobalMemoryStatusEx — the standard public WinAPI Task Manager itself
/// uses. User mode, no driver, no process access.
/// </summary>
public sealed class MemoryMetricsService
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public (double usedMb, double totalMb) ReadUsage()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return (0, 0);
        }

        var totalMb = status.ullTotalPhys / 1024.0 / 1024.0;
        var availMb = status.ullAvailPhys / 1024.0 / 1024.0;
        return (totalMb - availMb, totalMb);
    }
}
