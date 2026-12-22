using System.Runtime.InteropServices;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class NativeTelemetryService : IDisposable
{
    private const int ProcessorInformationLevel = 11;
    private const int SystemProcessorPerformanceInformationClass = 8;
    private const int SystemProcessorPerformanceDistributionClass = 100;
    private const uint PdhFmtDouble = 0x00000200;

    private readonly object _sampleLock = new();
    private long _lastSampleTickMs;
    private (double[] CurrentMHz, double[] MaxMHz, double[] LoadPercent)? _lastSampleResult;
    private SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[]? _previousPerf;
    private (long S0, long S1)[]? _previousDist;
    private double[]? _lastValidBoostMHz;
    private int _logicalCount;

    // PDH live counters (exact same source as Windows Task Manager)
    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr[]? _pdhPerfCounters;
    private bool _pdhInitialized;
    private bool _pdhAvailable;

    [StructLayout(LayoutKind.Explicit)]
    private struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(IntPtr dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESSOR_POWER_INFORMATION
    {
        public uint Number;
        public uint MaxMhz;
        public uint CurrentMhz;
        public uint MhzLimit;
        public uint MaxIdleState;
        public uint CurrentIdleState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GROUP_AFFINITY
    {
        public UIntPtr Mask;
        public ushort Group;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CACHE_DESCRIPTOR_EX
    {
        public byte Level;
        public byte Associativity;
        public ushort LineSize;
        public uint CacheSize;
        public uint Type;
        public unsafe fixed byte Reserved[20];
        public GROUP_AFFINITY GroupMask;
    }

    private enum LOGICAL_PROCESSOR_RELATIONSHIP : uint
    {
        RelationProcessorCore = 0,
        RelationNumaNode = 1,
        RelationCache = 2,
        RelationProcessorPackage = 3,
        RelationGroup = 4,
        RelationAll = 0xffff
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint CallNtPowerInformation(
        int informationLevel,
        IntPtr inputBuffer,
        uint inputBufferLength,
        IntPtr outputBuffer,
        uint outputBufferLength);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        LOGICAL_PROCESSOR_RELATIONSHIP relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    public CpuTopologyInfo DetectTopology()
    {
        var info = new CpuTopologyInfo
        {
            LogicalProcessors = Environment.ProcessorCount
        };
        _logicalCount = info.LogicalProcessors;

        ReadRegistryCpuInfo(info);
        ReadCoreAndCacheTopology(info);

        if (info.CoreMappings.Count == 0)
        {
            // Fallback if Win32 topology query fails
            int phys = Math.Max(1, info.LogicalProcessors / 2);
            info.PhysicalCores = phys;
            for (int c = 0; c < phys; c++)
            {
                var logicals = new List<int> { c * 2 };
                if (c * 2 + 1 < info.LogicalProcessors)
                {
                    logicals.Add(c * 2 + 1);
                }
                info.CoreMappings.Add(new CoreMapping
                {
                    PhysicalCoreIndex = c,
                    CcdIndex = c / 8,
                    LogicalProcessorIndices = logicals
                });
            }
            info.CcdCount = Math.Max(1, (int)Math.Ceiling(phys / 8.0));
        }

        info.Generation = DetectRyzenGenerationEnum(info.ProcessorName, info.IsAmdRyzen);
        // Zen 2 (Matisse) has 2 CCX L3 caches per CCD, so raw l3Groups count is CCX count (not CCD count!)
        if (info.Generation == RyzenGeneration.Zen2Matisse && info.CcdCount > 1)
        {
            int trueCcdCount = Math.Max(1, (int)Math.Ceiling(info.PhysicalCores / 8.0));
            if (info.CcdCount != trueCcdCount)
            {
                info.CcdCount = trueCcdCount;
                foreach (var m in info.CoreMappings)
                {
                    m.CcdIndex = m.PhysicalCoreIndex / Math.Max(1, (int)Math.Ceiling(info.PhysicalCores / (double)trueCcdCount));
                }
            }
        }
        info.SafetyEnvelope = RyzenSafetyEnvelope.ForGeneration(info.Generation, info.PhysicalCores, info.ProcessorName);
        info.ArchitectureNote = info.SafetyEnvelope.GenerationLabel;
        return info;
    }

    public (double[] CurrentMHz, double[] MaxMHz, double[] LoadPercent) SamplePerLogicalProcessor()
    {
        lock (_sampleLock)
        {
            long nowMs = Environment.TickCount64;
            // Rate-limit concurrent callers (1s UI timer + 150ms Auto-Tuner) so delta counters never collapse to 0% load!
            if (_lastSampleResult.HasValue && (nowMs - _lastSampleTickMs) < 80)
            {
                var cached = _lastSampleResult.Value;
                return ((double[])cached.CurrentMHz.Clone(), (double[])cached.MaxMHz.Clone(), (double[])cached.LoadPercent.Clone());
            }

            int count = Math.Max(1, _logicalCount > 0 ? _logicalCount : Environment.ProcessorCount);
            double[] currentMhz = new double[count];
            double[] maxMhz = new double[count];
            double[] loads = new double[count];

            SamplePowerInfo(count, currentMhz, maxMhz);
            SampleCpuLoads(count, loads);
            ApplyLiveBoostFrequencies(count, currentMhz, maxMhz);

            _lastSampleTickMs = nowMs;
            _lastSampleResult = ((double[])currentMhz.Clone(), (double[])maxMhz.Clone(), (double[])loads.Clone());
            return (currentMhz, maxMhz, loads);
        }
    }

    private void ApplyLiveBoostFrequencies(int count, double[] currentMhz, double[] maxMhz)
    {
        _lastValidBoostMHz ??= new double[count];

        // 1. Primary: Windows PDH "% Processor Performance" (exact same boost calculation as Windows Task Manager)
        if (!_pdhInitialized)
        {
            InitializePdhCounters(count);
        }

        if (_pdhAvailable && _pdhQuery != IntPtr.Zero && _pdhPerfCounters != null)
        {
            if (PdhCollectQueryData(_pdhQuery) == 0)
            {
                bool anyValid = false;
                for (int i = 0; i < Math.Min(count, _pdhPerfCounters.Length); i++)
                {
                    if (_pdhPerfCounters[i] == IntPtr.Zero) continue;
                    if (PdhGetFormattedCounterValue(_pdhPerfCounters[i], PdhFmtDouble, out _, out var val) == 0 &&
                        val.CStatus == 0 &&
                        val.DoubleValue > 10.0 &&
                        val.DoubleValue < 220.0)
                    {
                        double baseMhz = maxMhz[i] > 500 ? maxMhz[i] : currentMhz[i];
                        if (baseMhz > 500)
                        {
                            double live = baseMhz * (val.DoubleValue / 100.0);
                            currentMhz[i] = live;
                            _lastValidBoostMHz[i] = live;
                            anyValid = true;
                        }
                    }
                }

                if (anyValid)
                {
                    return;
                }
            }
        }

        // 2. Fallback: Direct Windows Kernel APERF/MPERF via NtQuerySystemInformation(100)
        SampleKernelPerformanceDistribution(count, currentMhz, maxMhz);
    }

    private void InitializePdhCounters(int count)
    {
        _pdhInitialized = true;
        try
        {
            if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _pdhQuery) != 0 || _pdhQuery == IntPtr.Zero)
            {
                return;
            }

            _pdhPerfCounters = new IntPtr[count];
            int added = 0;
            for (int i = 0; i < count; i++)
            {
                string path = $@"\Processor Information(0,{i})\% Processor Performance";
                if (PdhAddEnglishCounterW(_pdhQuery, path, IntPtr.Zero, out IntPtr counter) == 0 && counter != IntPtr.Zero)
                {
                    _pdhPerfCounters[i] = counter;
                    added++;
                }
            }

            if (added > 0)
            {
                PdhCollectQueryData(_pdhQuery); // Prime initial sample
                _pdhAvailable = true;
            }
        }
        catch
        {
            _pdhAvailable = false;
        }
    }

    private void SampleKernelPerformanceDistribution(int count, double[] currentMhz, double[] maxMhz)
    {
        int len = 0;
        NtQuerySystemInformation(SystemProcessorPerformanceDistributionClass, IntPtr.Zero, 0, out len);
        if (len <= 0) return;

        IntPtr buffer = Marshal.AllocHGlobal(len);
        try
        {
            if (NtQuerySystemInformation(SystemProcessorPerformanceDistributionClass, buffer, len, out _) != 0)
            {
                return;
            }

            int procCount = Math.Min(count, Marshal.ReadInt32(buffer, 0));
            var currentDist = new (long S0, long S1)[procCount];

            for (int i = 0; i < procCount; i++)
            {
                int off = Marshal.ReadInt32(buffer, 4 + i * 4);
                if (off <= 0 || off + 32 > len) continue;
                int stateCount = Marshal.ReadInt32(buffer, off + 4);
                if (stateCount >= 2)
                {
                    long s0 = Marshal.ReadInt64(buffer, off + 8);
                    long s1 = Marshal.ReadInt64(buffer, off + 24);
                    currentDist[i] = (s0, s1);
                }
            }

            if (_previousDist != null && _previousDist.Length == procCount)
            {
                for (int i = 0; i < procCount; i++)
                {
                    long dActual = currentDist[i].S0 - _previousDist[i].S0;
                    long dNominal = currentDist[i].S1 - _previousDist[i].S1;
                    double baseMhz = maxMhz[i] > 500 ? maxMhz[i] : currentMhz[i];

                    if (dNominal > 2500 && dActual > 0 && baseMhz > 500)
                    {
                        double ratio = Math.Clamp((double)dActual / dNominal, 0.30, 1.33);
                        double rawLive = baseMhz * ratio;
                        // Smooth tiny kernel sampling jitter
                        double live = _lastValidBoostMHz![i] > 500
                            ? (_lastValidBoostMHz[i] * 0.4 + rawLive * 0.6)
                            : rawLive;
                        currentMhz[i] = live;
                        _lastValidBoostMHz[i] = live;
                    }
                    else if (_lastValidBoostMHz![i] > 500)
                    {
                        currentMhz[i] = _lastValidBoostMHz[i];
                    }
                }
            }

            _previousDist = currentDist;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        lock (_sampleLock)
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
                _pdhAvailable = false;
            }
        }
    }

    private static void ReadRegistryCpuInfo(CpuTopologyInfo info)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key != null)
            {
                info.ProcessorName = (key.GetValue("ProcessorNameString") as string)?.Trim() ?? info.ProcessorName;
                info.VendorIdentifier = (key.GetValue("VendorIdentifier") as string)?.Trim() ?? string.Empty;
                if (key.GetValue("~MHz") is int mhz)
                {
                    info.BaseClockMHz = mhz;
                }
            }
        }
        catch
        {
            // Ignore registry access error
        }

        info.IsAmdRyzen = info.ProcessorName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase)
            || info.VendorIdentifier.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase);
    }

    private static void ReadCoreAndCacheTopology(CpuTopologyInfo info)
    {
        var coreMasks = QueryMasks(LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore, out _);
        var l3Groups = new List<ulong>();
        int l2PerCoreKb = 0;
        long totalL3Bytes = 0;

        QueryCacheInfo(l3Groups, ref l2PerCoreKb, ref totalL3Bytes);

        info.L2CacheKBPerCore = l2PerCoreKb;
        info.L3CacheMBTotal = (int)(totalL3Bytes / (1024 * 1024));
        info.CcdCount = Math.Max(1, l3Groups.Count);

        if (coreMasks.Count > 0)
        {
            info.PhysicalCores = coreMasks.Count;
            for (int i = 0; i < coreMasks.Count; i++)
            {
                ulong mask = coreMasks[i];
                var logicals = ExtractBitIndices(mask);
                int ccd = 0;
                for (int g = 0; g < l3Groups.Count; g++)
                {
                    if ((l3Groups[g] & mask) != 0)
                    {
                        ccd = g;
                        break;
                    }
                }

                info.CoreMappings.Add(new CoreMapping
                {
                    PhysicalCoreIndex = i,
                    CcdIndex = ccd,
                    LogicalProcessorIndices = logicals
                });
            }
        }
    }

    private static List<ulong> QueryMasks(LOGICAL_PROCESSOR_RELATIONSHIP relationship, out int count)
    {
        var masks = new List<ulong>();
        count = 0;
        uint length = 0;
        GetLogicalProcessorInformationEx(relationship, IntPtr.Zero, ref length);
        if (length == 0)
        {
            return masks;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(relationship, buffer, ref length))
            {
                return masks;
            }

            long offset = 0;
            while (offset < length)
            {
                IntPtr ptr = IntPtr.Add(buffer, (int)offset);
                uint rel = (uint)Marshal.ReadInt32(ptr, 0);
                uint size = (uint)Marshal.ReadInt32(ptr, 4);
                if (size == 0) break;

                if (rel == (uint)LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore)
                {
                    // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX header (8 bytes)
                    // PROCESSOR_RELATIONSHIP: Flags(1) + EfficiencyClass(1) + Reserved(20) + GroupCount(2) + GroupMask[0]
                    ushort groupCount = (ushort)Marshal.ReadInt16(ptr, 8 + 22);
                    if (groupCount >= 1)
                    {
                        var ga = Marshal.PtrToStructure<GROUP_AFFINITY>(IntPtr.Add(ptr, 8 + 24));
                        masks.Add(ga.Mask.ToUInt64());
                        count++;
                    }
                }

                offset += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return masks;
    }

    private static void QueryCacheInfo(List<ulong> l3Groups, ref int l2Kb, ref long totalL3Bytes)
    {
        uint length = 0;
        GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationCache, IntPtr.Zero, ref length);
        if (length == 0) return;

        IntPtr buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationCache, buffer, ref length))
            {
                return;
            }

            long offset = 0;
            while (offset < length)
            {
                IntPtr ptr = IntPtr.Add(buffer, (int)offset);
                uint rel = (uint)Marshal.ReadInt32(ptr, 0);
                uint size = (uint)Marshal.ReadInt32(ptr, 4);
                if (size == 0) break;

                if (rel == (uint)LOGICAL_PROCESSOR_RELATIONSHIP.RelationCache)
                {
                    var cache = Marshal.PtrToStructure<CACHE_DESCRIPTOR_EX>(IntPtr.Add(ptr, 8));
                    if (cache.Level == 2 && l2Kb == 0)
                    {
                        l2Kb = (int)(cache.CacheSize / 1024);
                    }
                    else if (cache.Level == 3)
                    {
                        totalL3Bytes += cache.CacheSize;
                        ulong mask = cache.GroupMask.Mask.ToUInt64();
                        if (mask != 0 && !l3Groups.Contains(mask))
                        {
                            l3Groups.Add(mask);
                        }
                    }
                }

                offset += size;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<int> ExtractBitIndices(ulong mask)
    {
        var list = new List<int>();
        for (int bit = 0; bit < 64; bit++)
        {
            if ((mask & (1UL << bit)) != 0)
            {
                list.Add(bit);
            }
        }
        return list;
    }

    private static void SamplePowerInfo(int count, double[] currentMhz, double[] maxMhz)
    {
        int structSize = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>();
        int totalSize = structSize * count;
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            uint status = CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, buffer, (uint)totalSize);
            if (status == 0)
            {
                for (int i = 0; i < count; i++)
                {
                    var item = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(IntPtr.Add(buffer, i * structSize));
                    currentMhz[i] = item.CurrentMhz;
                    maxMhz[i] = item.MaxMhz;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void SampleCpuLoads(int count, double[] loads)
    {
        int structSize = Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
        int totalSize = structSize * count;
        IntPtr buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            int status = NtQuerySystemInformation(SystemProcessorPerformanceInformationClass, buffer, totalSize, out _);
            if (status != 0)
            {
                return;
            }

            var current = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[count];
            for (int i = 0; i < count; i++)
            {
                current[i] = Marshal.PtrToStructure<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>(IntPtr.Add(buffer, i * structSize));
            }

            if (_previousPerf != null && _previousPerf.Length == count)
            {
                for (int i = 0; i < count; i++)
                {
                    long idleDelta = current[i].IdleTime - _previousPerf[i].IdleTime;
                    long kernelDelta = current[i].KernelTime - _previousPerf[i].KernelTime;
                    long userDelta = current[i].UserTime - _previousPerf[i].UserTime;
                    long totalDelta = kernelDelta + userDelta;
                    if (totalDelta > 0)
                    {
                        double busy = 100.0 * (1.0 - ((double)idleDelta / totalDelta));
                        loads[i] = Math.Clamp(busy, 0.0, 100.0);
                    }
                }
            }

            _previousPerf = current;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static RyzenGeneration DetectRyzenGenerationEnum(string name, bool isRyzen)
    {
        if (!isRyzen) return RyzenGeneration.Unknown;

        // Ryzen 9000 Series (Zen 5 - Granite Ridge incl. 9850X3D / 9600X3D / 9950X3D)
        if (ContainsAny(name, "9955", "9950", "9900", "9850", "9800", "9700", "9600", "9500"))
            return RyzenGeneration.Zen5GraniteRidge;

        // Ryzen 7000 / 8000 Desktop Series (Zen 4 - Raphael / Phoenix incl. 7600X3D / 7800X3D / 7950X3D)
        if (ContainsAny(name, "8700", "8600", "8500", "8400", "8300", "7950", "7900", "7800", "7700", "7600", "7500"))
            return RyzenGeneration.Zen4Raphael;

        // Ryzen 5000 Series (Zen 3 - Vermeer / Cezanne incl. 5500X3D / 5600X3D / 5700X3D / 5800X3D)
        if (ContainsAny(name, "5950", "5900", "5800", "5700", "5600", "5500", "5400", "5300"))
            return RyzenGeneration.Zen3Vermeer;

        // Ryzen 3000 / 4000 Series (Zen 2 - Matisse / Renoir)
        if (ContainsAny(name, "4700", "4600", "4500", "4300", "4100", "3950", "3900", "3800", "3700", "3600", "3500", "3300", "3100"))
            return RyzenGeneration.Zen2Matisse;

        return RyzenGeneration.Unknown;
    }

    private static bool ContainsAny(string text, params string[] tokens)
    {
        foreach (string t in tokens)
        {
            if (text.Contains(t, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
