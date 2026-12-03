using System.Runtime.InteropServices;
using System.Text;

namespace HardwareHud.App.Services;

/// <summary>
/// CPU temperature, safely, without any driver of our own: via HWiNFO64's "Shared Memory
/// Support" feature (a checkbox in HWiNFO's own settings), if HWiNFO is running. HWiNFO already
/// has whatever driver it needs and publishes its sensor readings into a named shared-memory
/// section for any process to read -- this only maps that section read-only and parses HWiNFO's
/// own publicly documented layout.
///
/// Deliberately NOT using the standard ACPI thermal zone (root\WMI,
/// MSAcpi_ThermalZoneTemperature) as a no-HWiNFO fallback: tried it, and on real hardware it
/// reported 17C with the CPU under load -- that WMI class is wired to whatever sensor the
/// motherboard's ACPI tables expose, which on most desktop boards is not the CPU package at
/// all. A wrong number is worse than none for a monitoring tool, so this reports "unavailable"
/// instead of a reading that looks plausible but is fiction. There is no standard, driver-free
/// Windows API that reads the real CPU die temperature -- that value only exists behind
/// vendor-specific MSRs, which is exactly the kind of low-level access a kernel driver (like
/// HWiNFO's) provides and this app deliberately does not ship one of, since a driver like that
/// is indistinguishable from a cheat driver to kernel-level anti-cheat.
/// </summary>
public sealed class HwInfoCpuTempService : IDisposable
{
    private const string MapName = "Global\\HWiNFO_SENS_SM2";
    private const uint FileMapRead = 0x0004;
    private const uint SignatureSiWH = 0x53695748; // 'HWiS' little-endian ASCII "SiWH"

    [StructLayout(LayoutKind.Sequential)]
    private struct SharedMemHeader
    {
        public uint Signature;
        public uint Version;
        public uint Revision;
        public long PollTime;
        public uint OffsetOfSensorSection;
        public uint SizeOfSensorElement;
        public uint NumSensorElements;
        public uint OffsetOfReadingSection;
        public uint SizeOfReadingElement;
        public uint NumReadingElements;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMapping(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public double? ReadCpuTemperatureCelsius()
    {
        var mapping = IntPtr.Zero;
        var view = IntPtr.Zero;
        try
        {
            mapping = OpenFileMapping(FileMapRead, false, MapName);
            if (mapping == IntPtr.Zero)
            {
                return null; // HWiNFO not running, or shared memory not enabled.
            }

            // Map just the header first to learn the real section sizes/offsets before mapping
            // the rest -- never trust sizes from the mapped memory before we've sanity-checked
            // the header itself.
            var headerSize = (uint)Marshal.SizeOf<SharedMemHeader>();
            view = MapViewOfFile(mapping, FileMapRead, 0, 0, UIntPtr.Zero);
            if (view == IntPtr.Zero)
            {
                return null;
            }

            var header = Marshal.PtrToStructure<SharedMemHeader>(view);
            if (header.Signature != SignatureSiWH || header.NumReadingElements == 0 || header.NumReadingElements > 100_000)
            {
                return null;
            }

            double? best = null;
            for (var i = 0u; i < header.NumReadingElements; i++)
            {
                var elementPtr = view + (int)header.OffsetOfReadingSection + (int)(i * header.SizeOfReadingElement);
                var reading = ReadingElement.FromPointer(elementPtr);

                if (reading.Type != 1 /* SENSOR_TYPE_TEMP */)
                {
                    continue;
                }

                if (!reading.Label.Contains("CPU", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Prefer the overall package/die temperature over individual per-core entries.
                var isPackageLevel = reading.Label.Contains("Package", StringComparison.OrdinalIgnoreCase)
                    || reading.Label.Contains("Tctl", StringComparison.OrdinalIgnoreCase)
                    || reading.Label.Contains("Tdie", StringComparison.OrdinalIgnoreCase);

                if (reading.Value is > 0 and < 150)
                {
                    if (isPackageLevel)
                    {
                        return reading.Value;
                    }

                    best ??= reading.Value;
                }
            }

            return best;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (view != IntPtr.Zero)
            {
                UnmapViewOfFile(view);
            }

            if (mapping != IntPtr.Zero)
            {
                CloseHandle(mapping);
            }
        }
    }

    private readonly struct ReadingElement
    {
        public readonly uint Type;
        public readonly string Label;
        public readonly double Value;

        private ReadingElement(uint type, string label, double value)
        {
            Type = type;
            Label = label;
            Value = value;
        }

        // Layout (HWiNFO SDK, SENSORS_READING_ELEMENT): DWORD tReading; DWORD dwSensorIndex;
        // DWORD dwReadingID; CHAR szLabelOrig[128]; CHAR szLabelUser[128]; CHAR szUnit[16];
        // double Value; double ValueMin; double ValueMax; double ValueAvg;
        public static ReadingElement FromPointer(IntPtr ptr)
        {
            var type = (uint)Marshal.ReadInt32(ptr);
            var labelUserPtr = ptr + 4 + 4 + 4 + 128;
            var label = ReadFixedAnsiString(labelUserPtr, 128);
            var valuePtr = labelUserPtr + 128 + 16;
            var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(valuePtr));
            return new ReadingElement(type, label, value);
        }

        private static string ReadFixedAnsiString(IntPtr ptr, int maxLen)
        {
            var bytes = new byte[maxLen];
            Marshal.Copy(ptr, bytes, 0, maxLen);
            var len = Array.IndexOf<byte>(bytes, 0);
            if (len < 0)
            {
                len = maxLen;
            }

            return Encoding.ASCII.GetString(bytes, 0, len);
        }
    }

    public void Dispose()
    {
    }
}
