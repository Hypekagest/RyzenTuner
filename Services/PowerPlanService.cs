using System.Runtime.InteropServices;
using System.Text;

namespace RyzenTuner.Services;

public sealed class WindowsPowerPlan
{
    public Guid SchemeGuid { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsActive { get; set; }

    public override string ToString() => IsActive ? $"{Name} (Attivo)" : Name;
}

public sealed class SystemMemorySnapshot
{
    public double TotalRamGB { get; init; }
    public double UsedRamGB { get; init; }
    public uint MemoryLoadPercent { get; init; }
    public TimeSpan Uptime { get; init; }
}

/// <summary>
/// Native Windows Power Plan enumerator & switcher via powrprof.dll + RAM/Uptime snapshot via kernel32.dll.
/// Zero external drivers, 100% Defender/HVCI safe.
/// </summary>
public sealed class PowerPlanService
{
    private const uint AccessScheme = 16;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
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

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public List<WindowsPowerPlan> GetPowerPlans()
    {
        var plans = new List<WindowsPowerPlan>();
        Guid activeGuid = GetActiveSchemeGuid();

        uint index = 0;
        uint guidSize = (uint)Marshal.SizeOf<Guid>();
        IntPtr buffer = Marshal.AllocHGlobal((int)guidSize);
        try
        {
            while (true)
            {
                uint size = guidSize;
                uint status = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                if (status != 0)
                {
                    break;
                }

                Guid scheme = Marshal.PtrToStructure<Guid>(buffer);
                string name = ReadFriendlyName(scheme);
                plans.Add(new WindowsPowerPlan
                {
                    SchemeGuid = scheme,
                    Name = string.IsNullOrWhiteSpace(name) ? scheme.ToString() : name,
                    IsActive = scheme == activeGuid
                });
                index++;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return plans;
    }

    public bool SetActivePowerPlan(Guid schemeGuid)
    {
        uint status = PowerSetActiveScheme(IntPtr.Zero, ref schemeGuid);
        return status == 0;
    }

    public static SystemMemorySnapshot GetMemoryAndUptime()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double usedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            return new SystemMemorySnapshot
            {
                TotalRamGB = totalGb,
                UsedRamGB = usedGb,
                MemoryLoadPercent = mem.dwMemoryLoad,
                Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64)
            };
        }

        return new SystemMemorySnapshot
        {
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64)
        };
    }

    private static Guid GetActiveSchemeGuid()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
        {
            try
            {
                return Marshal.PtrToStructure<Guid>(ptr);
            }
            finally
            {
                LocalFree(ptr);
            }
        }

        return Guid.Empty;
    }

    private static string ReadFriendlyName(Guid schemeGuid)
    {
        uint size = 0;
        PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size == 0) return string.Empty;

        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0)
            {
                return Marshal.PtrToStringUni(buf)?.TrimEnd('\0') ?? string.Empty;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        return string.Empty;
    }
}
