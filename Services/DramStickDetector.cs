using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

/// <summary>
/// Identifies physical RAM sticks &amp; underlying DRAM IC die (Samsung B-Die, SK Hynix CJR/DJR/A-Die/M-Die,
/// Micron Rev.E/B) from:
/// 1) Live PawnIO SMBus SPD EEPROM data (ZenStates-Core Ddr4SpdInfo / Ddr5SpdInfo / MemoryModule)
/// 2) Zero-WinRing0 Windows SMBIOS Type 17 Firmware Table fallback (GetSystemFirmwareTable 'RSMB')
/// Automatically maps the detected IC to the optimal safe daily preset ID!
/// </summary>
public static class DramStickDetector
{
    private const uint FirmwareTableRsmb = 0x52534D42; // 'RSMB'

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint providerSig, uint tableId, byte[]? buffer, uint bufferSize);

    public static DramStickIdentity ClassifyFromMetadata(
        bool isDdr5,
        string source,
        int stickCount,
        string moduleManufacturer,
        string partNumber,
        string dramChipManufacturer,
        int dieDensityMbit,
        int dramStepping,
        int ranks,
        bool hasXmp,
        bool hasExpo,
        int liveTcl = 0,
        double liveTrfcNs = 0)
    {
        string modMfg = Clean(moduleManufacturer);
        string pn = Clean(partNumber);
        string chipMfg = Clean(dramChipManufacturer);
        string pnUp = pn.ToUpperInvariant();
        string chipUp = chipMfg.ToUpperInvariant();
        string modUp = modMfg.ToUpperInvariant();

        // Infer chip manufacturer from PartNumber when SMBIOS doesn't carry SPD DRAM Mfg ID
        if (string.IsNullOrEmpty(chipMfg) || chipUp == "UNKNOWN" || chipUp == "-")
        {
            if (modUp.Contains("CRUCIAL") || pnUp.StartsWith("BL2K") || pnUp.StartsWith("BLS") || pnUp.StartsWith("CT"))
                chipMfg = "Micron";
            else if (pnUp.Contains("C14D") || pnUp.Contains("3200C14") || pnUp.Contains("3600C14") || pnUp.Contains("3600C15"))
                chipMfg = "Samsung";
            else if (pnUp.StartsWith("M378") || pnUp.StartsWith("M323"))
                chipMfg = "Samsung";
            else if (pnUp.StartsWith("HMA") || pnUp.StartsWith("HMC"))
                chipMfg = "SK Hynix";
            chipUp = chipMfg.ToUpperInvariant();
        }

        DramDieType dieType;
        string dieLabel;
        string presetId;
        string confidence;

        if (isDdr5)
        {
            if (chipUp.Contains("HYNIX"))
            {
                // 24Gb (24576 Mbit) or older stepping M-Die vs 16Gb A-Die (allow density==0 on SMBIOS/partial SPD)
                bool likelyADie = (dieDensityMbit == 16384 || dieDensityMbit == 0) && (dramStepping >= 0x41 || pnUp.Contains("C28") || pnUp.Contains("6400") || pnUp.Contains("6800") || pnUp.Contains("7200") || (liveTrfcNs > 100 && liveTrfcNs < 145));
                if (likelyADie)
                {
                    dieType = DramDieType.Ddr5HynixADie;
                    dieLabel = "SK Hynix 16Gb A-Die (DDR5)";
                    presetId = "ddr5_buildzoid_adie_6000";
                    confidence = "Alta (SPD + Densità)";
                }
                else
                {
                    dieType = DramDieType.Ddr5HynixMDie;
                    dieLabel = dieDensityMbit >= 24000 ? "SK Hynix 24Gb M-Die (DDR5)" : "SK Hynix 16Gb M-Die (DDR5)";
                    presetId = "ddr5_buildzoid_mdie_6000";
                    confidence = "Alta (SPD + Densità)";
                }
            }
            else if (chipUp.Contains("SAMSUNG"))
            {
                dieType = DramDieType.Ddr5SamsungBDie;
                dieLabel = "Samsung B-Die (DDR5)";
                presetId = "ddr5_samsung_6000_cl30";
                confidence = "Alta (SPD)";
            }
            else if (chipUp.Contains("MICRON") || chipUp.Contains("SPEC") || modUp.Contains("CRUCIAL"))
            {
                dieType = DramDieType.Ddr5MicronSafe;
                dieLabel = "Micron Rev.A / Rev.D (DDR5)";
                presetId = "ddr5_micron_5600_safe";
                confidence = "Alta (SPD)";
            }
            else
            {
                dieType = DramDieType.Ddr5HynixMDie;
                dieLabel = "DDR5 Generico (Consigliato EXPO 6000)";
                presetId = "ddr5_expo_6000_cl30";
                confidence = "Media (PartNumber/EXPO)";
            }
        }
        else
        {
            // DDR4 IC Die Classification
            if (chipUp.Contains("SAMSUNG"))
            {
                bool likelyBDie = (dieDensityMbit == 8192 || dieDensityMbit == 0) &&
                                  (pnUp.Contains("C14") || pnUp.Contains("C15") ||
                                   (liveTcl > 0 && liveTcl <= 15) ||
                                   (liveTrfcNs > 100 && liveTrfcNs <= 210));
                if (likelyBDie)
                {
                    dieType = DramDieType.Ddr4SamsungBDie;
                    dieLabel = "Samsung 8Gb B-Die (DDR4)";
                    presetId = "ddr4_bdie_3600_cl14";
                    confidence = "Alta (SPD + Timing)";
                }
                else
                {
                    dieType = DramDieType.Ddr4UniversalSafe;
                    dieLabel = "Samsung C-Die / D-Die (DDR4 — Sensibile a VDIMM > 1.38V)";
                    presetId = "ddr4_xmp_3600_safe";
                    confidence = "Alta (SPD — Protezione C-Die)";
                }
            }
            else if (chipUp.Contains("HYNIX"))
            {
                // 16Gb or stepping >= 0x44 / high rated speed -> DJR; 8Gb -> CJR
                bool likelyDjr = dieDensityMbit >= 16384 || dramStepping >= 0x44 || pnUp.Contains("4000") || pnUp.Contains("4400") || pnUp.Contains("3800");
                if (likelyDjr)
                {
                    dieType = DramDieType.Ddr4HynixDjr;
                    dieLabel = "SK Hynix DJR / JJR (DDR4)";
                    presetId = "ddr4_djr_3800_cl16";
                    confidence = "Alta (SPD + Stepping)";
                }
                else
                {
                    dieType = DramDieType.Ddr4HynixCjr;
                    dieLabel = "SK Hynix 8Gb CJR (DDR4)";
                    presetId = "ddr4_cjr_3600_cl16";
                    confidence = "Alta (SPD + Densità)";
                }
            }
            else if (chipUp.Contains("MICRON") || chipUp.Contains("SPEC") || modUp.Contains("CRUCIAL"))
            {
                dieType = DramDieType.Ddr4MicronRevE;
                dieLabel = dieDensityMbit >= 16384 ? "Micron 16Gb Rev.B (DDR4)" : "Micron 8Gb Rev.E (DDR4)";
                presetId = "ddr4_revE_3800_cl16";
                confidence = "Alta (SPD / Crucial)";
            }
            else
            {
                dieType = DramDieType.Ddr4UniversalSafe;
                dieLabel = "DDR4 Standard (Consigliato Sub-Timing Sicuro)";
                presetId = "ddr4_xmp_3600_safe";
                confidence = "Media (SMBIOS / PartNumber)";
            }
        }

        string rankStr = ranks switch
        {
            1 => "Single-Rank (1R)",
            2 => "Dual-Rank (2R)",
            _ => "Rank N/D"
        };

        string xmpExpoTag = (hasExpo && hasXmp) ? "EXPO + XMP" : (hasExpo ? "AMD EXPO" : (hasXmp ? "Intel XMP" : "JEDEC/Auto"));
        string mfgDisplay = string.IsNullOrWhiteSpace(modMfg) ? "Modulo RAM" : modMfg;
        string pnDisplay = string.IsNullOrWhiteSpace(pn) ? "-" : pn;
        string sticksPrefix = stickCount > 0 ? $"{stickCount}× " : string.Empty;

        string summary = $"Rilevato ({source}): {sticksPrefix}{mfgDisplay} [{pnDisplay}] • Chip: {dieLabel} • {rankStr} • {xmpExpoTag}";

        return new DramStickIdentity
        {
            IsDetected = true,
            DetectionSource = source,
            StickCount = stickCount,
            ModuleManufacturer = mfgDisplay,
            PartNumber = pnDisplay,
            DramChipManufacturer = string.IsNullOrWhiteSpace(chipMfg) ? "N/D" : chipMfg,
            DieDensityMbit = dieDensityMbit,
            DramStepping = dramStepping,
            RankLabel = rankStr,
            HasXmp = hasXmp,
            HasExpo = hasExpo,
            DetectedDieType = dieType,
            DetectedDieLabel = dieLabel,
            RecommendedPresetId = presetId,
            ConfidenceLabel = confidence,
            Summary = summary
        };
    }

    /// <summary>
    /// Zero-WinRing0 fallback: parses Windows SMBIOS Type 17 (Memory Device) table via GetSystemFirmwareTable('RSMB')
    /// to read physical RAM stick manufacturer, part number, rank count, and speed even without PawnIO!
    /// </summary>
    public static DramStickIdentity DetectFromSmbiosFallback(bool isDdr5, int liveTcl = 0, double liveTrfcNs = 0)
    {
        try
        {
            uint size = GetSystemFirmwareTable(FirmwareTableRsmb, 0, null, 0);
            if (size < 32 || size > 4 * 1024 * 1024)
            {
                return new DramStickIdentity { IsDetected = false };
            }

            byte[] raw = new byte[size];
            if (GetSystemFirmwareTable(FirmwareTableRsmb, 0, raw, size) < 32)
            {
                return new DramStickIdentity { IsDetected = false };
            }

            return ParseSmbiosRawTable(raw, isDdr5, liveTcl, liveTrfcNs);
        }
        catch
        {
            return new DramStickIdentity { IsDetected = false };
        }
    }

    public static DramStickIdentity ParseSmbiosRawTable(byte[] raw, bool isDdr5, int liveTcl = 0, double liveTrfcNs = 0)
    {
        if (raw == null || raw.Length < 16) return new DramStickIdentity { IsDetected = false };

        // RawSMBIOSData header is 8 bytes
        int offset = 8;
        int stickCount = 0;
        string firstMfg = string.Empty;
        string firstPn = string.Empty;
        int firstRanks = 0;

        while (offset + 4 < raw.Length)
        {
            byte type = raw[offset];
            byte length = raw[offset + 1];
            if (length < 4 || offset + length > raw.Length) break;

            var strings = new List<string>();
            int sPos = offset + length;
            if (sPos + 1 < raw.Length && raw[sPos] == 0 && raw[sPos + 1] == 0)
            {
                sPos += 2;
            }
            else
            {
                while (sPos < raw.Length)
                {
                    if (raw[sPos] == 0) { sPos++; break; }
                    int start = sPos;
                    while (sPos < raw.Length && raw[sPos] != 0) sPos++;
                    strings.Add(Encoding.ASCII.GetString(raw, start, sPos - start).Trim());
                    if (sPos < raw.Length) sPos++;
                }
            }

            // Type 17 = Memory Device
            if (type == 17 && length >= 0x1B)
            {
                ushort sizeField = BitConverter.ToUInt16(raw, offset + 0x0C);
                if (sizeField > 0 && sizeField != 0xFFFF)
                {
                    stickCount++;
                    byte mfgIdx = raw[offset + 0x17];
                    byte pnIdx = raw[offset + 0x1A];
                    string mfg = (mfgIdx >= 1 && mfgIdx <= strings.Count) ? strings[mfgIdx - 1] : string.Empty;
                    string pn = (pnIdx >= 1 && pnIdx <= strings.Count) ? strings[pnIdx - 1] : string.Empty;
                    int ranks = (length > 0x1B) ? (raw[offset + 0x1B] & 0x0F) : 0;

                    if (string.IsNullOrWhiteSpace(firstPn) && !string.IsNullOrWhiteSpace(pn) && !pn.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        firstMfg = mfg;
                        firstPn = pn;
                        firstRanks = ranks;
                    }
                }
            }

            offset = sPos;
        }

        if (stickCount > 0)
        {
            return ClassifyFromMetadata(
                isDdr5: isDdr5,
                source: "SMBIOS Type 17",
                stickCount: stickCount,
                moduleManufacturer: firstMfg,
                partNumber: firstPn,
                dramChipManufacturer: string.Empty,
                dieDensityMbit: 0,
                dramStepping: 0,
                ranks: firstRanks,
                hasXmp: false,
                hasExpo: false,
                liveTcl: liveTcl,
                liveTrfcNs: liveTrfcNs);
        }

        return new DramStickIdentity { IsDetected = false };
    }

    private static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        string t = Regex.Replace(s.Trim(), @"\s+", " ");
        if (t.Equals("0000", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("Undefined", StringComparison.OrdinalIgnoreCase) ||
            t.Equals("To Be Filled By O.E.M.", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        return t;
    }
}
