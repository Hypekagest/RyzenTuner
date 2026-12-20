using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Reads Microsoft-Windows-WHEA-Logger entries directly via native wevtapi.dll
/// (zero third-party drivers, zero NuGet dependencies, 100% Defender/HVCI compatible).
/// </summary>
public sealed class WheaMonitorService
{
    private const uint EvtQueryChannelPath = 0x1;
    private const uint EvtQueryReverseDirection = 0x200;
    private const uint EvtRenderEventXml = 1;

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(
        IntPtr session,
        string path,
        string query,
        uint flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(
        IntPtr resultSet,
        uint eventsSize,
        [Out] IntPtr[] events,
        uint timeout,
        uint flags,
        out uint returned);

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EvtRender(
        IntPtr context,
        IntPtr fragment,
        uint flags,
        uint bufferSize,
        [Out] StringBuilder? buffer,
        out uint bufferUsed,
        out uint propertyCount);

    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtClose(IntPtr handle);

    public List<WheaEventEntry> QueryRecentWheaEvents(
        CpuTopologyInfo topology,
        DateTime? sinceUtc = null,
        int maxEvents = 50)
    {
        var results = new List<WheaEventEntry>();
        string xPath = "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (EventID=18 or EventID=19 or EventID=20 or EventID=46 or EventID=47)]]";

        IntPtr queryHandle = EvtQuery(IntPtr.Zero, "System", xPath, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (queryHandle == IntPtr.Zero)
        {
            return results;
        }

        try
        {
            var handles = new IntPtr[16];
            while (results.Count < maxEvents &&
                   EvtNext(queryHandle, (uint)handles.Length, handles, 1000, 0, out uint returned) &&
                   returned > 0)
            {
                try
                {
                    for (int i = 0; i < returned; i++)
                    {
                        string? xml = RenderXml(handles[i]);
                        if (!string.IsNullOrEmpty(xml))
                        {
                            var parsed = ParseWheaEventXml(xml, topology);
                            if (parsed != null)
                            {
                                if (sinceUtc.HasValue && parsed.Timestamp.ToUniversalTime() < sinceUtc.Value)
                                {
                                    // Reverse order means older events follow; we can stop scanning
                                    return results;
                                }
                                results.Add(parsed);
                                if (results.Count >= maxEvents)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    // Always close ALL returned EVT_HANDLEs even on early return/break (prevents native handle leak!)
                    for (int j = 0; j < returned; j++)
                    {
                        if (handles[j] != IntPtr.Zero)
                        {
                            EvtClose(handles[j]);
                            handles[j] = IntPtr.Zero;
                        }
                    }
                }
            }
        }
        finally
        {
            EvtClose(queryHandle);
        }

        return results;
    }

    public static WheaEventEntry? ParseWheaEventXml(string xml, CpuTopologyInfo topology)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

            var system = doc.Root?.Element(ns + "System");
            if (system == null) return null;

            int eventId = int.TryParse(system.Element(ns + "EventID")?.Value, out int eid) ? eid : 0;
            int levelNum = int.TryParse(system.Element(ns + "Level")?.Value, out int lvl) ? lvl : 0;
            string level = levelNum switch
            {
                1 => "Critico",
                2 => "Errore",
                3 => "Avviso",
                _ => "Info"
            };

            string? timeStr = system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
            DateTime timestamp = DateTime.TryParse(timeStr, out var dt) ? dt.ToLocalTime() : DateTime.Now;

            var eventData = doc.Root?.Element(ns + "EventData");
            int? apicId = null;
            string errorType = string.Empty;
            string bank = string.Empty;

            if (eventData != null)
            {
                foreach (var data in eventData.Elements(ns + "Data"))
                {
                    string name = data.Attribute("Name")?.Value ?? string.Empty;
                    string val = data.Value.Trim();

                    if (name.Equals("ApicId", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int parsedApic))
                    {
                        apicId = parsedApic;
                    }
                    else if (name.Equals("ErrorType", StringComparison.OrdinalIgnoreCase))
                    {
                        errorType = DecodeErrorType(val);
                    }
                    else if (name.Equals("Bank", StringComparison.OrdinalIgnoreCase))
                    {
                        bank = $"Bank {val}";
                    }
                }
            }

            int? mappedCore = MapApicIdToPhysicalCore(apicId, topology);

            string summary = eventId switch
            {
                18 => $"Errore hardware fatale (Cache Hierarchy / Bus) - tipico di Curve Optimizer troppo negativo",
                19 => $"Errore hardware corretto (WHEA-19) - margine tensione/CO insufficiente",
                20 => $"Errore hardware Northbridge / Memory Controller",
                _ => $"Evento WHEA #{eventId}"
            };

            return new WheaEventEntry
            {
                Timestamp = timestamp,
                EventId = eventId,
                Level = level,
                ApicId = apicId,
                MappedPhysicalCore = mappedCore,
                ErrorType = string.IsNullOrEmpty(errorType) ? $"Event {eventId}" : errorType,
                Bank = string.IsNullOrEmpty(bank) ? "-" : bank,
                Summary = summary
            };
        }
        catch
        {
            return null;
        }
    }

    public static int? MapApicIdToPhysicalCore(int? apicId, CpuTopologyInfo topology)
    {
        if (!apicId.HasValue || apicId.Value < 0) return null;

        foreach (var mapping in topology.CoreMappings)
        {
            if (mapping.LogicalProcessorIndices.Contains(apicId.Value))
            {
                return mapping.PhysicalCoreIndex;
            }
        }

        // Standard Ryzen APIC mapping fallback (2 logical threads per physical core when SMT is enabled)
        int core = topology.SmtEnabled ? apicId.Value / 2 : apicId.Value;
        return core < topology.PhysicalCores ? core : null;
    }

    private static string DecodeErrorType(string raw) => raw switch
    {
        "9" => "Cache Hierarchy Error (9)",
        "10" => "TLB Error (10)",
        "11" => "Internal Timer / Bus Error (11)",
        _ => string.IsNullOrEmpty(raw) ? "Hardware Error" : $"Code {raw}"
    };

    private static string? RenderXml(IntPtr eventHandle)
    {
        EvtRender(IntPtr.Zero, eventHandle, EvtRenderEventXml, 0, null, out uint bufferUsed, out _);
        if (bufferUsed == 0) return null;

        int charCapacity = (int)(bufferUsed / 2) + 2;
        var sb = new StringBuilder(charCapacity);
        if (!EvtRender(IntPtr.Zero, eventHandle, EvtRenderEventXml, bufferUsed, sb, out _, out _))
        {
            return null;
        }

        return sb.ToString();
    }
}
