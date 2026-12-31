using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RyzenTuner.SmuHost
{
    internal static class Program
    {
        private static object _cpu;
        private static Type _cpuType;
        private static Assembly _zenAsm;
        private static bool _isSvi3;
        // Fail-closed hardware safety defaults: locked & conservative until verified known non-X3D CPU + explicit bridge flags!
        private static bool _manualOcLocked = true;
        private static uint _maxSafeMv = 1150u;
        private static string _codename = "Unknown";
        private static DateTime _lastPmResolveAttemptUtc = DateTime.MinValue;
        private static bool _pmTableResolved;
        private static int _pmResolveFailures;
        private static bool _pmTableUnsupported;
        private static int _pmEmptyTicks;

        private struct ActiveCoreSlot
        {
            public uint Mask;
            public uint Ccd;
            public uint Ccx;
            public uint SiliconCore;
        }

        private static System.Collections.Generic.List<ActiveCoreSlot> _activeCoreSlots = new System.Collections.Generic.List<ActiveCoreSlot>();
        private static string _coreMapDiag = "UNINIT";

        private static int Main(string[] args)
        {
            if (args == null || args.Length == 0 || !File.Exists(args[0]))
            {
                WriteLine("READY|ERR|ZenStates-Core.dll path missing or not found.");
                return 1;
            }

            try
            {
                // Security confinement: only load ZenStates-Core.dll located within RyzenTuner's own directory tree
                // (prevents arbitrary elevated assembly loading via args[0] tampering!)
                string dllPath = Path.GetFullPath(args[0]);
                string hostDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
                if (!hostDir.EndsWith("\\", StringComparison.Ordinal)) hostDir += "\\";
                string dllName = Path.GetFileName(dllPath);
                if (!string.Equals(dllName, "ZenStates-Core.dll", StringComparison.OrdinalIgnoreCase) ||
                    !dllPath.StartsWith(hostDir, StringComparison.OrdinalIgnoreCase))
                {
                    WriteLine("READY|ERR|Blocked untrusted assembly path outside RyzenTuner directory.");
                    return 6;
                }

                // Supply-chain binary integrity check (TOCTOU-free): read DLL bytes once, verify exact pinned SHA-256
                // (never accepting arbitrary third-party Authenticode certificates!), and load from those verified bytes.
                string dllSha256;
                byte[] verifiedDllBytes;
                if (!VerifyPinnedZenStatesCoreDllBytes(dllPath, out verifiedDllBytes, out dllSha256))
                {
                    WriteLine("READY|ERR|Blocked untrusted or tampered ZenStates-Core.dll (SHA-256=" + dllSha256 + " not in pinned allowlist).");
                    return 7;
                }

                // Parse authoritative safety flags from RyzenSmuBridge (args[1..n]: SVI3=1, X3D_LOCKED=0|1, MAX_MV=1195)
                // Defaults stay fail-closed (_manualOcLocked = true, _maxSafeMv = 1150) unless explicitly unlocked on a verified CPU!
                bool svi3HintProvided = false;
                bool explicitUnlockRequested = false;
                for (int a = 1; a < args.Length; a++)
                {
                    string arg = args[a] ?? string.Empty;
                    if (arg.Equals("SVI3=1", StringComparison.OrdinalIgnoreCase)) { _isSvi3 = true; svi3HintProvided = true; }
                    else if (arg.Equals("SVI3=0", StringComparison.OrdinalIgnoreCase)) { _isSvi3 = false; svi3HintProvided = true; }
                    else if (arg.Equals("X3D_LOCKED=1", StringComparison.OrdinalIgnoreCase)) { _manualOcLocked = true; explicitUnlockRequested = false; }
                    else if (arg.Equals("X3D_LOCKED=0", StringComparison.OrdinalIgnoreCase)) { explicitUnlockRequested = true; }
                    else if (arg.StartsWith("MAX_MV=", StringComparison.OrdinalIgnoreCase))
                    {
                        uint parsedMv;
                        if (uint.TryParse(arg.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedMv) && parsedMv >= 900u && parsedMv <= 1350u)
                        {
                            _maxSafeMv = parsedMv;
                        }
                    }
                }

                _zenAsm = Assembly.Load(verifiedDllBytes);
                _cpuType = _zenAsm.GetType("ZenStates.Core.Cpu");
                if (_cpuType == null)
                {
                    WriteLine("READY|ERR|Type ZenStates.Core.Cpu not found in DLL.");
                    return 2;
                }

                Type optionsType = _zenAsm.GetType("ZenStates.Core.CoreOptions");
                ConstructorInfo ctor = optionsType != null
                    ? _cpuType.GetConstructor(new Type[] { optionsType })
                    : null;

                if (ctor != null && optionsType != null)
                {
                    object opts = Activator.CreateInstance(optionsType);
                    PropertyInfo inpOutProp = optionsType.GetProperty("LoadInpOutDriver");
                    if (inpOutProp != null && opts != null)
                    {
                        inpOutProp.SetValue(opts, false, null);
                    }
                    _cpu = ctor.Invoke(new object[] { opts });
                }
                else
                {
                    _cpu = Activator.CreateInstance(_cpuType);
                }

                if (_cpu == null)
                {
                    WriteLine("READY|ERR|Failed to create ZenStates.Core.Cpu instance.");
                    return 3;
                }

                PropertyInfo statusProp = _cpuType.GetProperty("Status");
                object statusObj = statusProp != null ? statusProp.GetValue(_cpu, null) : null;
                string statusStr = statusObj != null ? statusObj.ToString() : "OK";

                PropertyInfo errProp = _cpuType.GetProperty("LastError");
                Exception lastErr = errProp != null ? errProp.GetValue(_cpu, null) as Exception : null;

                if (!string.Equals(statusStr, "OK", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(statusStr, "PARTIALLY_OK", StringComparison.OrdinalIgnoreCase))
                {
                    string errDetail = lastErr != null ? Sanitize(lastErr.GetBaseException().Message) : "Unknown error";
                    DisposeCpu();
                    WriteLine("READY|ERR|Status=" + statusStr + " (" + errDetail + ")");
                    return 4;
                }

                string codename = "Unknown";
                string cpuName = string.Empty;
                CaptureBaselineFmaxIfAvailable();
                try
                {
                    FieldInfo infoField = _cpuType.GetField("info", BindingFlags.Public | BindingFlags.Instance);
                    object infoObj = infoField != null ? infoField.GetValue(_cpu) : null;
                    if (infoObj != null)
                    {
                        FieldInfo cnField = infoObj.GetType().GetField("codeName", BindingFlags.Public | BindingFlags.Instance);
                        object cnVal = cnField != null ? cnField.GetValue(infoObj) : null;
                        if (cnVal != null) codename = Sanitize(cnVal.ToString());

                        FieldInfo nameField = infoObj.GetType().GetField("cpuName", BindingFlags.Public | BindingFlags.Instance);
                        object nameVal = nameField != null ? nameField.GetValue(infoObj) : null;
                        if (nameVal != null) cpuName = Sanitize(nameVal.ToString());
                    }
                    _codename = codename;
                    bool isGraniteRidge = codename.IndexOf("Granite", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!svi3HintProvided)
                    {
                        _isSvi3 = codename.IndexOf("Raphael", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  isGraniteRidge ||
                                  codename.IndexOf("Phoenix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Strix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Hawk", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Dragon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("FireRange", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Krackan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Genoa", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Turin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("StormPeak", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Shimada", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  codename.IndexOf("Medusa", StringComparison.OrdinalIgnoreCase) >= 0;
                    }

                    // Independent host-side X3D & unknown-CPU fail-closed protection:
                    // Even if caller passes X3D_LOCKED=0, NEVER unlock Manual OC on unknown CPUs or Zen 3/4 X3D!
                    bool isKnownCodename = !string.IsNullOrWhiteSpace(codename) &&
                                           !codename.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
                                           !codename.Equals("Unsupported", StringComparison.OrdinalIgnoreCase) &&
                                           !codename.Equals("Ryzen", StringComparison.OrdinalIgnoreCase);
                    bool isX3dCpu = cpuName.IndexOf("X3D", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isLockedX3d = isX3dCpu && !isGraniteRidge;

                    if (explicitUnlockRequested && isKnownCodename && !isLockedX3d)
                    {
                        _manualOcLocked = false;
                        if (isX3dCpu && isGraniteRidge && _maxSafeMv > 1195u) _maxSafeMv = 1195u;
                    }
                    else
                    {
                        _manualOcLocked = true;
                        if (_maxSafeMv > 1150u && (!isKnownCodename || isLockedX3d)) _maxSafeMv = 1150u;
                    }
                }
                catch
                {
                    _manualOcLocked = true;
                    _maxSafeMv = 1150u;
                }

                InitializeActiveCoreMap();

                WriteLine("READY|OK|" + codename);

                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    line = line.Trim();
                    if (line.Length == 0) continue;

                    string[] parts = line.Split('|');
                    string cmd = parts[0].ToUpperInvariant();

                    if (cmd == "QUIT")
                    {
                        WriteLine("OK|BYE");
                        break;
                    }

                    try
                    {
                        if (cmd == "SENSORS")
                        {
                            HandleSensors();
                        }
                        else if (cmd == "PBO" && parts.Length >= 4)
                        {
                            HandlePbo(parts);
                        }
                        else if (cmd == "CO" && parts.Length >= 4)
                        {
                            HandleCo(parts);
                        }
                        else if (cmd == "OC" || cmd == "OC_CCD" || cmd == "OC_CORE" || cmd == "IGPU_SET")
                        {
                            WriteLine("ERR|Raw VID commands disabled in SmuHost for hardware safety; use *_MV commands.");
                        }
                        else if (cmd == "OC_MV" && parts.Length >= 3)
                        {
                            HandleOcMv(parts);
                        }
                        else if (cmd == "RESET" && parts.Length >= 4)
                        {
                            HandleReset(parts);
                        }
                        else if (cmd == "BIOS_SYNC" && parts.Length >= 2)
                        {
                            HandleBiosSync(parts);
                        }
                        else if (cmd == "CPPC_CCD" && parts.Length >= 2)
                        {
                            HandleCppcCcd(parts);
                        }
                        else if (cmd == "MEM_INFO")
                        {
                            HandleMemInfo();
                        }
                        else if (cmd == "MEM_SPD")
                        {
                            HandleMemSpd();
                        }
                        else if (cmd == "CURVE_SHAPER_GET")
                        {
                            HandleCurveShaperGet();
                        }
                        else if (cmd == "CURVE_SHAPER_SET" && parts.Length >= 5)
                        {
                            HandleCurveShaperSet(parts);
                        }
                        else if (cmd == "OC_CCD_MV" && parts.Length >= 4)
                        {
                            HandleOcCcdMv(parts);
                        }
                        else if (cmd == "OC_CORE_MV" && parts.Length >= 6)
                        {
                            HandleOcCoreMv(parts);
                        }
                        else if (cmd == "IGPU_GET")
                        {
                            HandleIgpuGet();
                        }
                        else if (cmd == "IGPU_SET_MV" && parts.Length >= 4)
                        {
                            HandleIgpuSetMv(parts);
                        }
                        else if (cmd == "DIAG_RAW")
                        {
                            HandleDiagRaw();
                        }
                        else if (cmd == "EXIT_OC")
                        {
                            OcModeState ocState = TryExitManualOcMode();
                            WriteLine(ocState == OcModeState.Disabled ? "OK|0" : (ocState == OcModeState.Active ? "OK|1" : "ERR|OC_STATE_UNKNOWN"));
                        }
                        else if (cmd == "MCA_CHECK")
                        {
                            HandleMcaCheck();
                        }
                        else
                        {
                            WriteLine("ERR|Unknown or malformed command");
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLine("ERR|" + Sanitize(ex.GetBaseException().Message));
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("READY|ERR|" + Sanitize(ex.GetBaseException().Message));
                return 5;
            }
            finally
            {
                DisposeCpu();
            }

            return 0;
        }

        private static void HandleSensors()
        {
            double? temp = ReadCpuTemperature();
            double? vcore = null;
            double? vid = null;
            double? ppt = null;
            double? tdc = null;
            double? edc = null;
            double? vsoc = null;
            double? fclk = null;
            double? uclk = null;
            double? mclk = null;
            double? vrmTemp = null;

            // 1. Native PawnIO PM Table via cpu.RyzenSmu (works with LoadInpOutDriver=false on Zen 2/3/4/5!)
            ReadFromPawnIoPmTable(ref temp, ref vcore, ref vid, ref ppt, ref tdc, ref edc, ref vsoc, ref fclk, ref uclk, ref mclk, ref vrmTemp);

            // 2. Direct PawnIO SVI2 TFN register read (cpu.info.svi2 + RyzenSmu.SmuReadReg) for real Vcore & VSoC
            ReadFromSvi2Registers(ref vcore, ref vsoc);

            // 3. Direct CPU Requested HW VID (cpu.GetCurrentHwVid / MSR) ONLY for VID telemetry (true VID - Vcore Vdroop!)
            if (!vid.HasValue)
            {
                vid = ReadRequestedHwVidVoltage();
            }

            // 4. Fallback to cpu.powerTable ONLY when core sensors are still missing (avoids stalling IPC every second!)
            if (!temp.HasValue || !vcore.HasValue || !ppt.HasValue)
            {
                InvokeOptional("RefreshPowerTable");
                FieldInfo ptField = _cpuType.GetField("powerTable", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo ptProp = _cpuType.GetProperty("powerTable", BindingFlags.Public | BindingFlags.Instance);
                object pt = ptField != null ? ptField.GetValue(_cpu) : (ptProp != null ? ptProp.GetValue(_cpu, null) : null);

                if (pt != null)
                {
                    Type ptType = pt.GetType();
                    if (!vcore.HasValue) vcore = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VOLTAGE", "VDDCR_VDD1_VOLTAGE");
                    if (!vid.HasValue) vid = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VID", "VDDCR_VDD1_VID");

                    double? vddCurrent = ReadFloatProperty(pt, ptType, "VDDCR_VDD_CURRENT", "VDDCR_VDD1_CURRENT");
                    if (!vsoc.HasValue) vsoc = ReadFloatProperty(pt, ptType, "VDDCR_SOC_VOLTAGE", "VDDCR_SOC");
                    if (!fclk.HasValue) fclk = ReadFloatProperty(pt, ptType, "FCLK");
                    if (!uclk.HasValue) uclk = ReadFloatProperty(pt, ptType, "UCLK");
                    if (!mclk.HasValue) mclk = ReadFloatProperty(pt, ptType, "MCLK");
                    if (!vrmTemp.HasValue) vrmTemp = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VRM_TEMP", "VDDCR_SOC_VRM_TEMP");

                    PropertyInfo tableProp = ptType.GetProperty("Table");
                    float[] tableObj = tableProp != null ? tableProp.GetValue(pt, null) as float[] : null;
                    bool isVermeerOrMatisse = !_isSvi3 &&
                        (_codename.IndexOf("Vermeer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         _codename.IndexOf("Matisse", StringComparison.OrdinalIgnoreCase) >= 0);
                    if (isVermeerOrMatisse && tableObj != null && tableObj.Length >= 10)
                    {
                        if (!ppt.HasValue && tableObj[1] > 1.0f && tableObj[1] < 400.0f) ppt = tableObj[1];
                        if (!tdc.HasValue && tableObj[3] > 0.5f && tableObj[3] < 300.0f) tdc = tableObj[3];
                        if (!edc.HasValue && tableObj[9] > 0.5f && tableObj[9] < 350.0f) edc = tableObj[9];
                    }

                    if (!ppt.HasValue && vcore.HasValue && vddCurrent.HasValue && vddCurrent.Value > 0.5)
                        ppt = vcore.Value * vddCurrent.Value;
                    if (!tdc.HasValue && vddCurrent.HasValue)
                        tdc = vddCurrent.Value;
                    if (!edc.HasValue && vddCurrent.HasValue)
                        edc = vddCurrent.Value;
                }
            }

            // CRITICAL FIX (Ryzen 5 5500 Cezanne): report HONESTLY whether vcore is a real SVI2/PM reading (1)
            // or merely a fallback requested P-State VID (0), so we NEVER mislabel 1.394V VID req as real Vcore!
            bool vcoreIsActual = vcore.HasValue;
            if (!vcore.HasValue && vid.HasValue) vcore = vid;

            WriteLine("OK|" + Fmt(temp) + "|" + Fmt(vcore) + "|" + Fmt(ppt) + "|" + Fmt(tdc) + "|" + Fmt(edc) +
                      "|" + Fmt(vid) + "|" + Fmt(vsoc) + "|" + Fmt(fclk) + "|" + Fmt(uclk) + "|" + Fmt(mclk) + "|" + Fmt(vrmTemp) +
                      "|" + (vcoreIsActual ? "1" : "0"));
        }

        private static void ReadFromPawnIoPmTable(
            ref double? temp, ref double? vcore, ref double? vid,
            ref double? ppt, ref double? tdc, ref double? edc,
            ref double? vsoc, ref double? fclk, ref double? uclk, ref double? mclk, ref double? vrmTemp)
        {
            try
            {
                PropertyInfo smuProp = _cpuType.GetProperty("RyzenSmu", BindingFlags.Public | BindingFlags.Instance);
                object ryzenSmu = smuProp != null ? smuProp.GetValue(_cpu, null) : null;
                if (ryzenSmu == null) return;

                Type smuType = ryzenSmu.GetType();

                // Ensure PawnIO PM Table layout & DRAM base are resolved — with cooldown!
                // BUG FIX (Cezanne / Ryzen 5 5500): previously retried TryResolvePmTable(500) on EVERY 1s tick,
                // stalling the IPC pipe and causing continuous "Installa PawnIO" flapping!
                PropertyInfo pendingProp = smuType.GetProperty("IsPmTableResolvePending", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo verProp = smuType.GetProperty("PmTableVersion", BindingFlags.Public | BindingFlags.Instance);
                bool resolvePending = pendingProp != null && pendingProp.GetValue(ryzenSmu, null) is bool && (bool)pendingProp.GetValue(ryzenSmu, null);
                uint pmVer = verProp != null && verProp.GetValue(ryzenSmu, null) is uint ? (uint)verProp.GetValue(ryzenSmu, null) : 0u;
                if (pmVer != 0u)
                {
                    _pmTableResolved = true;
                }
                else if (!_pmTableResolved && (resolvePending || _pmResolveFailures < 3))
                {
                    double secsSince = (DateTime.UtcNow - _lastPmResolveAttemptUtc).TotalSeconds;
                    if (secsSince >= 30.0)
                    {
                        _lastPmResolveAttemptUtc = DateTime.UtcNow;
                        MethodInfo resolveMethod = smuType.GetMethod("TryResolvePmTable", new Type[] { typeof(int) });
                        if (resolveMethod != null)
                        {
                            resolveMethod.Invoke(ryzenSmu, new object[] { 350 });
                            pmVer = verProp != null && verProp.GetValue(ryzenSmu, null) is uint ? (uint)verProp.GetValue(ryzenSmu, null) : 0u;
                            if (pmVer != 0u) _pmTableResolved = true;
                            else _pmResolveFailures++;
                        }
                    }
                }

                MethodInfo getStruct = smuType.GetMethod("GetPmTableStructure", Type.EmptyTypes);
                System.Collections.IDictionary dict = getStruct != null ? getStruct.Invoke(ryzenSmu, null) as System.Collections.IDictionary : null;

                // Universal Idle-Safe optimization (ALL Ryzen 3000/4000/5000/7000/8000G/9000):
                // If this CPU's PM table version is unsupported (no named structure AND 3 empty reads),
                // stop hammering UpdatePmTable() every 1s in idle and rely on lightweight SVI2/Tctl reads!
                if (_pmTableUnsupported && (dict == null || dict.Count == 0))
                {
                    return;
                }

                MethodInfo updMethod = smuType.GetMethod("UpdatePmTable", Type.EmptyTypes);
                if (updMethod != null) updMethod.Invoke(ryzenSmu, null);

                MethodInfo getPm = smuType.GetMethod("GetPmTable", Type.EmptyTypes);
                float[] pm = getPm != null ? getPm.Invoke(ryzenSmu, null) as float[] : null;
                if (pm == null || pm.Length < 8)
                {
                    if (dict == null || dict.Count == 0)
                    {
                        _pmEmptyTicks++;
                        if (_pmEmptyTicks >= 3) _pmTableUnsupported = true;
                    }
                    return;
                }

                bool populatedAny = false;
                if (dict != null && dict.Count > 0)
                {
                    foreach (System.Collections.DictionaryEntry entry in dict)
                    {
                        if (!(entry.Key is uint)) continue;
                        uint rawKey = (uint)entry.Key;
                        int idx = (rawKey < (uint)pm.Length) ? (int)rawKey : (int)(rawKey / 4u);
                        if (idx < 0 || idx >= pm.Length) continue;

                        object def = entry.Value;
                        if (def == null) continue;
                        Type defType = def.GetType();
                        PropertyInfo nameProp = defType.GetProperty("Name");
                        PropertyInfo typeProp = defType.GetProperty("Type");
                        PropertyInfo scaleProp = defType.GetProperty("Scale");
                        string name = nameProp != null ? (nameProp.GetValue(def, null) as string ?? "") : "";
                        string stype = typeProp != null && typeProp.GetValue(def, null) != null
                            ? typeProp.GetValue(def, null).ToString().ToUpperInvariant()
                            : "";
                        float scale = 1.0f;
                        if (scaleProp != null)
                        {
                            object scObj = scaleProp.GetValue(def, null);
                            if (scObj is float && (float)scObj > 0f) scale = (float)scObj;
                        }

                        double val = pm[idx] * scale;
                        if (double.IsNaN(val) || double.IsInfinity(val) || val <= 0.001) continue;
                        string n = name.ToUpperInvariant().Trim();

                        if (!ppt.HasValue && (stype == "POWER" || stype == "") && (n.Contains("PPT") || n == "TOTAL POWER" || n.Contains("SOCKET")))
                        {
                            if (val >= 1.0 && val <= 450.0) ppt = val;
                        }
                        else if (!tdc.HasValue && (stype == "CURRENT" || stype == "") && n.Contains("TDC") && !n.Contains("LIMIT") && !n.Contains("SOC"))
                        {
                            if (val >= 0.5 && val <= 350.0) tdc = val;
                        }
                        else if (!edc.HasValue && (stype == "CURRENT" || stype == "") && n.Contains("EDC") && !n.Contains("LIMIT") && !n.Contains("SOC"))
                        {
                            if (val >= 0.5 && val <= 400.0) edc = val;
                        }
                        else if (!temp.HasValue && (stype == "TEMPERATURE" || stype == "") && (n == "PACKAGE" || n.Contains("TCTL") || n.Contains("THM") || n.Contains("PACKAGE_TEMP") || n.Contains("CPU_TEMP")))
                        {
                            if (val >= 10.0 && val <= 115.0) temp = val;
                        }
                        else if (!vcore.HasValue && (stype == "VOLTAGE" || stype == "") &&
                                 !n.Contains("VID") && !n.Contains("PEAK") && !n.Contains("LIMIT") &&
                                 !n.Contains("MAX") && !n.Contains("MIN") && !n.Contains("SET") &&
                                 !n.Contains("REQ") && !n.Contains("TARGET") && !n.Contains("SOC") && !n.Contains("MISC") &&
                                 (n == "VDDCR" || n == "VCORE" || n == "CORE_VOLTAGE" || n == "VDDCR_VDD" ||
                                  n == "VDDCR_VDD_VOLTAGE" || n.Contains("SVI_VDD") || n.Contains("CORE_VOLT") ||
                                  (n.Contains("VDDCR_VDD") && n.Contains("VOLT"))))
                        {
                            if (val >= 0.50 && val <= 1.65) vcore = val;
                        }
                        else if (!vid.HasValue && (stype == "VOLTAGE" || stype == "") && n.Contains("VID") && !n.Contains("SOC") && !n.Contains("MISC"))
                        {
                            if (val >= 0.50 && val <= 1.65) vid = val;
                        }
                        else if (!vsoc.HasValue && (stype == "VOLTAGE" || stype == "") && (n.Contains("SOC") || n == "VSOC"))
                        {
                            if (val >= 0.50 && val <= 1.50) vsoc = val;
                        }
                        else if (!fclk.HasValue && (stype == "CLOCK" || stype == "FREQUENCY" || stype == "") && (n == "FABRIC" || n.Contains("FCLK")))
                        {
                            if (val >= 400.0 && val <= 3500.0) fclk = val;
                        }
                        else if (!uclk.HasValue && (stype == "CLOCK" || stype == "FREQUENCY" || stype == "") && (n == "UNCORE" || n.Contains("UCLK")))
                        {
                            if (val >= 400.0 && val <= 4000.0) uclk = val;
                        }
                        else if (!mclk.HasValue && (stype == "CLOCK" || stype == "FREQUENCY" || stype == "") && (n == "MEMORY" || n.Contains("MCLK")))
                        {
                            if (val >= 400.0 && val <= 5000.0) mclk = val;
                        }
                        else if (!vrmTemp.HasValue && (stype == "TEMPERATURE" || stype == "") && n.Contains("VRM"))
                        {
                            if (val >= 15.0 && val <= 130.0) vrmTemp = val;
                        }
                    }
                }

                // Fallback positional indices ONLY for Vermeer/Matisse PM Table (never Cezanne/Renoir/Zen4/Zen5 where layout differs!)
                bool isVermeerMatissePm = !_isSvi3 &&
                    (_codename.IndexOf("Vermeer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     _codename.IndexOf("Matisse", StringComparison.OrdinalIgnoreCase) >= 0);
                if (isVermeerMatissePm)
                {
                    if (!ppt.HasValue && pm.Length > 1 && pm[1] >= 3.0f && pm[1] <= 350.0f) { ppt = pm[1]; populatedAny = true; }
                    if (!tdc.HasValue && pm.Length > 3 && pm[3] >= 0.5f && pm[3] <= 300.0f) { tdc = pm[3]; populatedAny = true; }
                    if (!edc.HasValue && pm.Length > 9 && pm[9] >= 0.5f && pm[9] <= 350.0f) { edc = pm[9]; populatedAny = true; }
                }
                if ((dict == null || dict.Count == 0) && !populatedAny)
                {
                    _pmEmptyTicks++;
                    if (_pmEmptyTicks >= 3) _pmTableUnsupported = true;
                }
            }
            catch { }
        }

        private static void ReadFromSvi2Registers(ref double? vcore, ref double? vsoc)
        {
            if (vcore.HasValue && vsoc.HasValue) return;
            try
            {
                FieldInfo infoField = _cpuType.GetField("info", BindingFlags.Public | BindingFlags.Instance);
                object infoObj = infoField != null ? infoField.GetValue(_cpu) : null;
                if (infoObj == null) return;

                FieldInfo sviField = infoObj.GetType().GetField("svi2", BindingFlags.Public | BindingFlags.Instance);
                object sviObj = sviField != null ? sviField.GetValue(infoObj) : null;
                if (sviObj == null) return;

                Type sviType = sviObj.GetType();
                uint coreAddr = (uint)sviType.GetField("coreAddress").GetValue(sviObj);
                uint socAddr = (uint)sviType.GetField("socAddress").GetValue(sviObj);

                if (coreAddr == 0u)
                {
                    FieldInfo cnField = infoObj.GetType().GetField("codeName", BindingFlags.Public | BindingFlags.Instance);
                    MethodInfo getSvi2 = _cpuType.GetMethod("GetSVI2Info");
                    if (cnField != null && getSvi2 != null)
                    {
                        object resolved = getSvi2.Invoke(_cpu, new object[] { cnField.GetValue(infoObj) });
                        if (resolved != null)
                        {
                            coreAddr = (uint)sviType.GetField("coreAddress").GetValue(resolved);
                            socAddr = (uint)sviType.GetField("socAddress").GetValue(resolved);
                        }
                    }
                }

                if (!vcore.HasValue && coreAddr != 0u)
                {
                    uint raw;
                    if (TryReadSmnDword(coreAddr, out raw) && raw != 0u && raw != 0xFFFFFFFFu)
                    {
                        uint vidBits = (raw >> 16) & 0xFFu;
                        double v = DecodeVidVoltage(vidBits, false);
                        if (v >= 0.55 && v <= 1.55) vcore = v;
                    }
                }

                if (!vsoc.HasValue && socAddr != 0u)
                {
                    uint raw;
                    if (TryReadSmnDword(socAddr, out raw) && raw != 0u && raw != 0xFFFFFFFFu)
                    {
                        uint vidBits = (raw >> 16) & 0xFFu;
                        double v = DecodeVidVoltage(vidBits, false);
                        if (v >= 0.55 && v <= 1.45) vsoc = v;
                    }
                }
            }
            catch { }
        }

        private static bool TryReadSmnDword(uint addr, out uint value)
        {
            value = 0u;
            try
            {
                PropertyInfo smuProp = _cpuType.GetProperty("RyzenSmu", BindingFlags.Public | BindingFlags.Instance);
                object ryzenSmu = smuProp != null ? smuProp.GetValue(_cpu, null) : null;
                if (ryzenSmu != null)
                {
                    MethodInfo readReg = ryzenSmu.GetType().GetMethod("SmuReadReg", new Type[] { typeof(uint), typeof(uint).MakeByRefType() });
                    if (readReg != null)
                    {
                        object[] args = new object[] { addr, 0u };
                        object okObj = readReg.Invoke(ryzenSmu, args);
                        if (okObj is bool && (bool)okObj)
                        {
                            value = (uint)args[1];
                            if (value != 0u && value != 0xFFFFFFFFu) return true;
                        }
                    }
                }
            }
            catch { }

            try
            {
                MethodInfo readEx = _cpuType.GetMethod("ReadDwordEx", new Type[] { typeof(uint), typeof(uint).MakeByRefType(), typeof(int) });
                if (readEx != null)
                {
                    object[] args = new object[] { addr, 0u, 10 };
                    object okObj = readEx.Invoke(_cpu, args);
                    if (okObj is bool && (bool)okObj)
                    {
                        value = (uint)args[1];
                        if (value != 0u && value != 0xFFFFFFFFu) return true;
                    }
                }
            }
            catch { }

            return false;
        }

        private static double? ReadRequestedHwVidVoltage()
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetCurrentHwVid", Type.EmptyTypes);
                if (m != null)
                {
                    object res = m.Invoke(_cpu, null);
                    if (res is int && (int)res > 0)
                    {
                        double v = DecodeVidVoltage((uint)(int)res, _isSvi3);
                        if (v >= 0.55 && v <= 1.55) return v;
                    }
                }
            }
            catch { }

            // Fallback: read AMD Hardware P-State Status MSR 0xC0010293 via PawnIO (CpuVid = bits [21:14])
            try
            {
                MethodInfo readMsr = _cpuType.GetMethod("ReadMsr", new Type[] { typeof(uint), typeof(uint).MakeByRefType(), typeof(uint).MakeByRefType() });
                if (readMsr != null)
                {
                    object[] args = new object[] { 0xC0010293u, 0u, 0u };
                    object okObj = readMsr.Invoke(_cpu, args);
                    if (okObj is bool && (bool)okObj)
                    {
                        uint eax = (uint)args[1];
                        uint vidBits = (eax >> 14) & 0xFFu;
                        if (vidBits > 0u && vidBits < 255u)
                        {
                            double v = DecodeVidVoltage(vidBits, _isSvi3);
                            if (v >= 0.55 && v <= 1.55) return v;
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private static double DecodeVidVoltage(uint vid, bool svi3)
        {
            try
            {
                Type utilsType = _zenAsm != null ? _zenAsm.GetType("ZenStates.Core.Utils") : null;
                if (utilsType != null)
                {
                    MethodInfo m = utilsType.GetMethod(svi3 ? "VidToVoltageSVI3" : "VidToVoltage", new Type[] { typeof(uint) });
                    if (m != null)
                    {
                        object res = m.Invoke(null, new object[] { vid });
                        if (res is double) return (double)res;
                    }
                }
            }
            catch { }
            return svi3 ? (0.245 + 0.005 * vid) : (1.550 - 0.00625 * vid);
        }

        private static void HandleDiagRaw()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            try
            {
                string codename = "?";
                string cpuName = "?";
                uint coreAddr = 0u, socAddr = 0u;
                uint coreRaw = 0u, socRaw = 0u;
                FieldInfo infoField = _cpuType.GetField("info", BindingFlags.Public | BindingFlags.Instance);
                object infoObj = infoField != null ? infoField.GetValue(_cpu) : null;
                if (infoObj != null)
                {
                    FieldInfo cnField = infoObj.GetType().GetField("codeName", BindingFlags.Public | BindingFlags.Instance);
                    FieldInfo nmField = infoObj.GetType().GetField("cpuName", BindingFlags.Public | BindingFlags.Instance);
                    if (cnField != null && cnField.GetValue(infoObj) != null) codename = Sanitize(cnField.GetValue(infoObj).ToString());
                    if (nmField != null && nmField.GetValue(infoObj) != null) cpuName = Sanitize(nmField.GetValue(infoObj).ToString());
                    FieldInfo sviField = infoObj.GetType().GetField("svi2", BindingFlags.Public | BindingFlags.Instance);
                    object sviObj = sviField != null ? sviField.GetValue(infoObj) : null;
                    if (sviObj != null)
                    {
                        Type st = sviObj.GetType();
                        coreAddr = (uint)st.GetField("coreAddress").GetValue(sviObj);
                        socAddr = (uint)st.GetField("socAddress").GetValue(sviObj);
                    }
                }

                if (coreAddr != 0u) TryReadSmnDword(coreAddr, out coreRaw);
                if (socAddr != 0u) TryReadSmnDword(socAddr, out socRaw);
                double? hwVid = ReadRequestedHwVidVoltage();
                double? tctl = ReadCpuTemperature();

                sb.Append("CPU=").Append(cpuName);
                sb.Append(";CODE=").Append(codename);
                sb.Append(";SVI3=").Append(_isSvi3 ? "1" : "0");
                sb.Append(";TCTL=").Append(Fmt(tctl));
                sb.Append(";HWVID=").Append(Fmt(hwVid));
                sb.Append(";SVI2_CORE=0x").Append(coreAddr.ToString("X")).Append(":0x").Append(coreRaw.ToString("X")).Append(":").Append(coreRaw != 0u ? DecodeVidVoltage((coreRaw >> 16) & 0xFFu, false).ToString("F3", CultureInfo.InvariantCulture) : "");
                sb.Append(";SVI2_SOC=0x").Append(socAddr.ToString("X")).Append(":0x").Append(socRaw.ToString("X")).Append(":").Append(socRaw != 0u ? DecodeVidVoltage((socRaw >> 16) & 0xFFu, false).ToString("F3", CultureInfo.InvariantCulture) : "");

                PropertyInfo smuProp = _cpuType.GetProperty("RyzenSmu", BindingFlags.Public | BindingFlags.Instance);
                object ryzenSmu = smuProp != null ? smuProp.GetValue(_cpu, null) : null;
                if (ryzenSmu != null)
                {
                    Type smuType = ryzenSmu.GetType();
                    PropertyInfo verProp = smuType.GetProperty("PmTableVersion", BindingFlags.Public | BindingFlags.Instance);
                    uint pmVer = verProp != null && verProp.GetValue(ryzenSmu, null) is uint ? (uint)verProp.GetValue(ryzenSmu, null) : 0u;
                    MethodInfo getPm = smuType.GetMethod("GetPmTable", Type.EmptyTypes);
                    float[] pm = getPm != null ? getPm.Invoke(ryzenSmu, null) as float[] : null;
                    sb.Append(";PMVER=0x").Append(pmVer.ToString("X"));
                    sb.Append(";PMLEN=").Append(pm != null ? pm.Length.ToString(CultureInfo.InvariantCulture) : "0");
                    if (!string.IsNullOrEmpty(_coreMapDiag))
                    {
                        sb.Append(";COREMAP=").Append(Sanitize(_coreMapDiag));
                    }

                    MethodInfo getStruct = smuType.GetMethod("GetPmTableStructure", Type.EmptyTypes);
                    System.Collections.IDictionary dict = getStruct != null ? getStruct.Invoke(ryzenSmu, null) as System.Collections.IDictionary : null;
                    if (dict != null && pm != null)
                    {
                        sb.Append(";VOLTS=");
                        int count = 0;
                        foreach (System.Collections.DictionaryEntry entry in dict)
                        {
                            if (!(entry.Key is uint)) continue;
                            uint rawKey = (uint)entry.Key;
                            int idx = (rawKey < (uint)pm.Length) ? (int)rawKey : (int)(rawKey / 4u);
                            if (idx < 0 || idx >= pm.Length) continue;
                            object def = entry.Value;
                            if (def == null) continue;
                            Type dt = def.GetType();
                            string name = dt.GetProperty("Name") != null ? (dt.GetProperty("Name").GetValue(def, null) as string ?? "") : "";
                            string stype = dt.GetProperty("Type") != null && dt.GetProperty("Type").GetValue(def, null) != null ? dt.GetProperty("Type").GetValue(def, null).ToString().ToUpperInvariant() : "";
                            string nu = name.ToUpperInvariant();
                            if (stype == "VOLTAGE" || nu.Contains("VOLT") || nu.Contains("VID") || nu.Contains("VCORE") || nu.Contains("VDD"))
                            {
                                if (count > 0) sb.Append(",");
                                sb.Append(idx).Append(":").Append(Sanitize(name)).Append("=").Append(pm[idx].ToString("F3", CultureInfo.InvariantCulture));
                                count++;
                                if (count >= 28) break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sb.Append(";ERR=").Append(Sanitize(ex.GetBaseException().Message));
            }
            WriteLine("OK|" + sb.ToString());
        }

        /// <summary>
        /// Safe read-only check of AMD SMCA (Scalable Machine Check Architecture) status MSRs (0xC0002001..0xC0002171)
        /// across all Zen 2/3/4/5 CPUs. On warm hard-reboots where Windows failed to flush WHEA-18,
        /// bit 63 (Val) in MCA_STATUS often survives the reboot and exposes the exact hardware fault!
        /// </summary>
        private static void HandleMcaCheck()
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            try
            {
                MethodInfo readMsr = _cpuType.GetMethod("ReadMsr", new Type[] { typeof(uint), typeof(uint).MakeByRefType(), typeof(uint).MakeByRefType() });
                if (readMsr != null)
                {
                    int hits = 0;
                    for (uint bank = 0u; bank < 24u; bank++)
                    {
                        uint msrStatus = 0xC0002001u + (bank * 0x10u);
                        object[] args = new object[] { msrStatus, 0u, 0u };
                        object okObj = readMsr.Invoke(_cpu, args);
                        if (okObj is bool && (bool)okObj)
                        {
                            uint eax = (uint)args[1];
                            uint edx = (uint)args[2];
                            // Bit 63 (Val = 0x80000000 in EDX) indicates a valid logged MCA error
                            if ((edx & 0x80000000u) != 0u && (eax != 0xFFFFFFFFu || edx != 0xFFFFFFFFu))
                            {
                                if (hits > 0) sb.Append(',');
                                sb.Append("B").Append(bank.ToString(CultureInfo.InvariantCulture))
                                  .Append("=0x").Append(edx.ToString("X8")).Append(eax.ToString("X8"));
                                hits++;
                                if (hits >= 6) break;
                            }
                        }
                    }
                }
            }
            catch { }
            WriteLine("OK|" + (sb.Length > 0 ? sb.ToString() : "NONE"));
        }

        private enum OcModeState
        {
            Unknown = 0,
            Disabled = 1,
            Active = 2
        }

        private static OcModeState ReadOcModeState()
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetOcMode", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is bool) return ((bool)r) ? OcModeState.Active : OcModeState.Disabled;
                }
            }
            catch { }
            return OcModeState.Unknown;
        }

        /// <summary>
        /// Safely exits AMD SMU Manual All-Core OC mode so Precision Boost 2 / PBO2 + CO resumes dynamic clocks.
        /// Returns an explicit 3-state hardware verification result (Disabled / Active / Unknown) — NEVER assumes
        /// Disabled when GetOcMode() throws or is unavailable!
        /// </summary>
        private static OcModeState TryExitManualOcMode()
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    InvokeOptional("DisableOcMode");
                    InvokeOptional("StopBtcMode");
                }
                catch { }

                System.Threading.Thread.Sleep(50);
                OcModeState state = ReadOcModeState();
                if (state == OcModeState.Disabled)
                {
                    return OcModeState.Disabled;
                }
            }

            return ReadOcModeState();
        }

        /// <summary>
        /// Strictly validates millivolts against SmuHost's hardware safety ceiling (_maxSafeMv, max 1350 mV)
        /// and REJECTS out-of-range requests (never silently clamping!) before encoding to SVI2/SVI3 VID.
        /// </summary>
        private static bool TryEncodeMillivoltsToVid(uint mv, uint? customMaxMv, out uint vid, out string error)
        {
            vid = 0u;
            error = string.Empty;
            uint ceiling = _maxSafeMv;
            if (customMaxMv.HasValue && customMaxMv.Value < ceiling) ceiling = customMaxMv.Value;
            if (ceiling > 1350u) ceiling = 1350u;

            if (mv < 800u || mv > ceiling)
            {
                error = "Voltage " + mv.ToString(CultureInfo.InvariantCulture) + " mV outside SmuHost safety bounds (800.." + ceiling.ToString(CultureInfo.InvariantCulture) + " mV)";
                return false;
            }

            double volts = mv / 1000.0;

            try
            {
                Type utilsType = _zenAsm != null ? _zenAsm.GetType("ZenStates.Core.Utils") : null;
                if (utilsType != null)
                {
                    string methodName = _isSvi3 ? "VoltageToVidSVI3" : "VoltageToVid";
                    MethodInfo m = utilsType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(double) }, null);
                    if (m != null)
                    {
                        object r = m.Invoke(null, new object[] { volts });
                        if (r is uint && (uint)r > 0u) { vid = (uint)r; return true; }
                        if (r is int && (int)r > 0) { vid = (uint)(int)r; return true; }
                    }
                }
            }
            catch { }

            if (_isSvi3)
            {
                int vid3 = (int)Math.Round((volts - 0.245) / 0.005);
                if (vid3 < 0x6F) vid3 = 0x6F;
                if (vid3 > 0xDD) vid3 = 0xDD;
                vid = (uint)vid3;
                return true;
            }
            else
            {
                int vid2 = (int)Math.Round((1.550 - volts) / 0.00625);
                if (vid2 < 0x20) vid2 = 0x20;
                if (vid2 > 0x78) vid2 = 0x78;
                vid = (uint)vid2;
                return true;
            }
        }

        /// <summary>
        /// Builds the exact active silicon core mask table at startup, skipping fused-off/dead cores on
        /// 6-core (5600/5600X/7600X/9600X) and 12-core (5900X/7900X/9900X) Ryzen CPUs:
        /// 1. AM5 APOB (MakeCoreMaskForLogicalCore) when populated
        /// 2. Live read-only SMU probe via GetPsmMarginSingleCore (100% ground truth on Zen 3/4/5)
        /// 3. info.topology.coreDisableMap[] + ccdEnableMap fallback (Zen 2 &amp; non-CO CPUs)
        /// </summary>
        private static void InitializeActiveCoreMap()
        {
            _activeCoreSlots.Clear();
            _coreMapDiag = "FALLBACK";
            try
            {
                int expectedCores = 0;
                uint ccdsPresent = 1u;
                uint ccdEnableMap = 0u;
                uint ccdDisableMap = 0u;
                uint coresPerCcx = 8u;
                uint ccxs = 1u;
                uint[] coreDisableMap = null;
                bool isZen2OrOlder = false;

                FieldInfo infoField = _cpuType.GetField("info", BindingFlags.Public | BindingFlags.Instance);
                object infoObj = infoField != null ? infoField.GetValue(_cpu) : null;
                if (infoObj != null)
                {
                    Type infoType = infoObj.GetType();
                    FieldInfo famField = infoType.GetField("family", BindingFlags.Public | BindingFlags.Instance);
                    object famVal = famField != null ? famField.GetValue(infoObj) : null;
                    if (famVal != null)
                    {
                        int famInt = Convert.ToInt32(famVal, CultureInfo.InvariantCulture);
                        if (famInt <= 0x17) isZen2OrOlder = true;
                    }

                    FieldInfo topoField = infoType.GetField("topology", BindingFlags.Public | BindingFlags.Instance);
                    object topoObj = topoField != null ? topoField.GetValue(infoObj) : null;
                    if (topoObj != null)
                    {
                        Type tt = topoObj.GetType();
                        FieldInfo fCores = tt.GetField("cores");
                        FieldInfo fPhys = tt.GetField("physicalCores");
                        FieldInfo fTpc = tt.GetField("threadsPerCore");
                        FieldInfo fCcds = tt.GetField("ccdsPresent");
                        FieldInfo fCcdEn = tt.GetField("ccdEnableMap");
                        FieldInfo fCcdDis = tt.GetField("ccdDisableMap");
                        FieldInfo fCpc = tt.GetField("coresPerCcx");
                        FieldInfo fCcxs = tt.GetField("ccxs");
                        FieldInfo fCoreDis = tt.GetField("coreDisableMap");

                        uint threadsPerCore = (fTpc != null && fTpc.GetValue(topoObj) is uint && (uint)fTpc.GetValue(topoObj) > 0u)
                            ? (uint)fTpc.GetValue(topoObj)
                            : 2u;
                        int osEnabledCores = Math.Max(1, Environment.ProcessorCount / (int)threadsPerCore);
                        int topoEnabledCores = (fCores != null && fCores.GetValue(topoObj) is uint) ? (int)(uint)fCores.GetValue(topoObj) : 0;
                        int topoDieCores = (fPhys != null && fPhys.GetValue(topoObj) is uint) ? (int)(uint)fPhys.GetValue(topoObj) : 0;

                        // CRITICAL: On 6-core (5600/7600X/9600X) & 12-core (5900X/7900X/9900X) Ryzen CPUs,
                        // ZenStates topology.physicalCores reports the raw die capacity (8 or 16), NOT the enabled core count (6 or 12)!
                        // Always prefer topology.cores / OS enabled physical core count!
                        if (topoEnabledCores > 0 && topoEnabledCores <= osEnabledCores) expectedCores = topoEnabledCores;
                        else if (osEnabledCores > 0) expectedCores = osEnabledCores;
                        else expectedCores = topoDieCores;

                        if (fCcds != null && fCcds.GetValue(topoObj) is uint && (uint)fCcds.GetValue(topoObj) > 0u) ccdsPresent = (uint)fCcds.GetValue(topoObj);
                        if (fCcdEn != null && fCcdEn.GetValue(topoObj) is uint) ccdEnableMap = (uint)fCcdEn.GetValue(topoObj);
                        if (fCcdDis != null && fCcdDis.GetValue(topoObj) is uint) ccdDisableMap = (uint)fCcdDis.GetValue(topoObj);
                        if (fCpc != null && fCpc.GetValue(topoObj) is uint && (uint)fCpc.GetValue(topoObj) > 0u) coresPerCcx = (uint)fCpc.GetValue(topoObj);
                        if (fCcxs != null && fCcxs.GetValue(topoObj) is uint && (uint)fCcxs.GetValue(topoObj) > 0u) ccxs = (uint)fCcxs.GetValue(topoObj);
                        if (fCoreDis != null) coreDisableMap = fCoreDis.GetValue(topoObj) as uint[];
                    }
                }

                if (expectedCores <= 0) expectedCores = Math.Max(1, Environment.ProcessorCount / 2);
                if (expectedCores > 64) expectedCores = 64;

                string cdisHex = "none";
                if (coreDisableMap != null && coreDisableMap.Length > 0)
                {
                    System.Text.StringBuilder csb = new System.Text.StringBuilder();
                    for (int k = 0; k < coreDisableMap.Length && k < 4; k++)
                    {
                        if (k > 0) csb.Append(",");
                        csb.Append("0x").Append(coreDisableMap[k].ToString("X"));
                    }
                    cdisHex = csb.ToString();
                }

                MethodInfo makeLogical = _cpuType.GetMethod("MakeCoreMaskForLogicalCore", new Type[] { typeof(int) });
                MethodInfo makeMask = _cpuType.GetMethod("MakeCoreMask", new Type[] { typeof(uint), typeof(uint), typeof(uint) });
                MethodInfo getCoMask = _cpuType.GetMethod("GetPsmMarginSingleCore", new Type[] { typeof(uint) });

                // Layer 1: Native APOB mapping (AM5 Zen 4/5)
                if (makeLogical != null)
                {
                    System.Collections.Generic.List<ActiveCoreSlot> apobSlots = new System.Collections.Generic.List<ActiveCoreSlot>();
                    System.Collections.Generic.HashSet<uint> seen = new System.Collections.Generic.HashSet<uint>();
                    bool allOk = true;
                    for (int i = 0; i < expectedCores; i++)
                    {
                        object mr = makeLogical.Invoke(_cpu, new object[] { i });
                        if (mr is uint)
                        {
                            uint m = (uint)mr;
                            if (seen.Add(m))
                            {
                                ActiveCoreSlot sl = new ActiveCoreSlot();
                                sl.Mask = m;
                                sl.Ccd = (m >> 28) & 0xFu;
                                sl.Ccx = isZen2OrOlder ? ((m >> 24) & 0x1u) : 0u;
                                sl.SiliconCore = (m >> 20) & 0x7u;
                                apobSlots.Add(sl);
                                continue;
                            }
                        }
                        allOk = false;
                        break;
                    }
                    if (allOk && apobSlots.Count == expectedCores)
                    {
                        _activeCoreSlots = apobSlots;
                        _coreMapDiag = FormatCoreMapDiag("APOB", _activeCoreSlots, cdisHex);
                        return;
                    }
                }

                // Determine active physical CCD list (handles 1-CCD, 2-CCD, or non-zero CCD index)
                System.Collections.Generic.List<uint> activeCcds = new System.Collections.Generic.List<uint>();
                if (ccdEnableMap != 0u)
                {
                    for (uint d = 0u; d < 8u; d++)
                    {
                        if ((ccdEnableMap & (1u << (int)d)) != 0u) activeCcds.Add(d);
                    }
                }
                if (activeCcds.Count == 0)
                {
                    uint maxCcd = Math.Max(ccdsPresent, expectedCores > 8 ? 2u : 1u);
                    for (uint d = 0u; d < maxCcd && d < 8u; d++)
                    {
                        if (ccdDisableMap == 0u || (ccdDisableMap & (1u << (int)d)) == 0u) activeCcds.Add(d);
                    }
                }
                if (activeCcds.Count == 0) activeCcds.Add(0u);

                // Layer 2: Live hardware read-only SMU probe via GetPsmMarginSingleCore (100% ground truth on Zen 3/4/5!)
                if (!isZen2OrOlder && makeMask != null && getCoMask != null)
                {
                    System.Collections.Generic.List<ActiveCoreSlot> probedSlots = new System.Collections.Generic.List<ActiveCoreSlot>();
                    for (int ci = 0; ci < activeCcds.Count; ci++)
                    {
                        uint d = activeCcds[ci];
                        for (uint c = 0u; c < 8u; c++)
                        {
                            object mr = makeMask.Invoke(_cpu, new object[] { c, d, 0u });
                            if (!(mr is uint)) continue;
                            uint mask = (uint)mr;
                            object r = null;
                            try { r = getCoMask.Invoke(_cpu, new object[] { mask }); } catch { r = null; }
                            if (r != null)
                            {
                                ActiveCoreSlot sl = new ActiveCoreSlot();
                                sl.Mask = mask;
                                sl.Ccd = d;
                                sl.Ccx = 0u;
                                sl.SiliconCore = c;
                                probedSlots.Add(sl);
                            }
                        }
                    }

                    if (probedSlots.Count > 0 && (probedSlots.Count == expectedCores || (probedSlots.Count < 8 && expectedCores == 8 && cdisHex != "none")))
                    {
                        _activeCoreSlots = probedSlots;
                        _coreMapDiag = FormatCoreMapDiag("PROBE", _activeCoreSlots, cdisHex);
                        return;
                    }
                }

                // Layer 3: info.topology.coreDisableMap[] fallback (Zen 2 or CPUs without live CO readback)
                if (makeMask != null)
                {
                    System.Collections.Generic.List<ActiveCoreSlot> fuseSlots = new System.Collections.Generic.List<ActiveCoreSlot>();
                    for (int ci = 0; ci < activeCcds.Count; ci++)
                    {
                        uint d = activeCcds[ci];
                        uint disMask = (coreDisableMap != null && (int)d < coreDisableMap.Length)
                            ? coreDisableMap[d]
                            : ((coreDisableMap != null && ci < coreDisableMap.Length) ? coreDisableMap[ci] : 0u);

                        for (uint c = 0u; c < 8u; c++)
                        {
                            if ((disMask & (1u << (int)c)) != 0u) continue;
                            uint ccxArg = (isZen2OrOlder && coresPerCcx <= 4u && ccxs >= 2u) ? (c / 4u) : 0u;
                            uint coreArg = (isZen2OrOlder && coresPerCcx <= 4u && ccxs >= 2u) ? (c % 4u) : c;
                            object mr = makeMask.Invoke(_cpu, new object[] { coreArg, d, ccxArg });
                            if (mr is uint)
                            {
                                ActiveCoreSlot sl = new ActiveCoreSlot();
                                sl.Mask = (uint)mr;
                                sl.Ccd = d;
                                sl.Ccx = ccxArg;
                                sl.SiliconCore = c;
                                fuseSlots.Add(sl);
                                if (fuseSlots.Count >= expectedCores) break;
                            }
                        }
                        if (fuseSlots.Count >= expectedCores) break;
                    }

                    if (fuseSlots.Count > 0 && (fuseSlots.Count == expectedCores || cdisHex != "none"))
                    {
                        _activeCoreSlots = fuseSlots;
                        _coreMapDiag = FormatCoreMapDiag("FUSE", _activeCoreSlots, cdisHex);
                        return;
                    }
                }

                _coreMapDiag = "DEFAULT(exp=" + expectedCores + ",cdis=" + cdisHex + ")";
            }
            catch (Exception ex)
            {
                _coreMapDiag = "ERR:" + Sanitize(ex.GetBaseException().Message);
            }
        }

        private static string FormatCoreMapDiag(string mode, System.Collections.Generic.List<ActiveCoreSlot> slots, string cdisHex)
        {
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append(mode).Append("(").Append(slots.Count).Append(",cdis=").Append(cdisHex).Append("):");
            for (int i = 0; i < slots.Count && i < 16; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(i).Append("->").Append(slots[i].Ccd).Append(".").Append(slots[i].SiliconCore);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Resolves the true SMU hardware core mask skipping fused-off cores on 6-core (5600/7600X/9600X)
        /// and 12-core dual-CCD (5900X/7900X/9900X) Ryzen CPUs via our 3-layer ActiveCoreSlots table
        /// (APOB -> Live Read-Only SMU Probe -> coreDisableMap fuse table).
        /// </summary>
        private static uint? ResolveCoreMask(int logicalCoreIndex, uint coreInCcd, uint ccd)
        {
            try
            {
                if (logicalCoreIndex >= 0 && logicalCoreIndex < _activeCoreSlots.Count)
                {
                    return _activeCoreSlots[logicalCoreIndex].Mask;
                }

                if (logicalCoreIndex >= 0)
                {
                    MethodInfo makeLogical = _cpuType.GetMethod("MakeCoreMaskForLogicalCore", new Type[] { typeof(int) });
                    if (makeLogical != null)
                    {
                        object mr = makeLogical.Invoke(_cpu, new object[] { logicalCoreIndex });
                        if (mr is uint) return (uint)mr;
                    }
                }

                MethodInfo makeMask = _cpuType.GetMethod("MakeCoreMask", new Type[] { typeof(uint), typeof(uint), typeof(uint) });
                if (makeMask != null)
                {
                    object mr = makeMask.Invoke(_cpu, new object[] { coreInCcd, ccd, 0u });
                    if (mr is uint) return (uint)mr;
                }
            }
            catch { }
            return null;
        }

        private static int? ReadCorePsmMargin(uint coreInCcd, uint ccd, int logicalCoreIndex)
        {
            try
            {
                MethodInfo getCoMask = _cpuType.GetMethod("GetPsmMarginSingleCore", new Type[] { typeof(uint) });
                MethodInfo getCoCcd = _cpuType.GetMethod("GetPsmMarginSingleCore", new Type[] { typeof(uint), typeof(uint), typeof(uint) });

                object r = null;
                uint? resolvedMask = ResolveCoreMask(logicalCoreIndex, coreInCcd, ccd);
                if (resolvedMask.HasValue && getCoMask != null)
                {
                    r = getCoMask.Invoke(_cpu, new object[] { resolvedMask.Value });
                }
                if (r == null && _activeCoreSlots.Count == 0 && getCoCcd != null)
                {
                    r = getCoCcd.Invoke(_cpu, new object[] { coreInCcd, ccd, 0u });
                }

                if (r is uint)
                {
                    // ZenStates-Core returns Nullable<uint> holding two's complement signed CO offset (e.g. 0xFFFFFFEC or 0xFFEC = -20)
                    int signedVal = (int)(short)((uint)r & 0xFFFFu);
                    if (signedVal >= -60 && signedVal <= 60) return signedVal;
                }
                else if (r is int)
                {
                    int iv = (int)r;
                    if (iv >= -60 && iv <= 60) return iv;
                }
            }
            catch { }
            return null;
        }

        private static void HandlePbo(string[] parts)
        {
            uint pptW = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint tdcA = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint edcA = uint.Parse(parts[3], CultureInfo.InvariantCulture);
            uint tctlMaxC = parts.Length >= 5 ? uint.Parse(parts[4], CultureInfo.InvariantCulture) : 0u;
            uint pboScalar = parts.Length >= 6 ? uint.Parse(parts[5], CultureInfo.InvariantCulture) : 0u;
            uint fmaxMHz = parts.Length >= 7 ? uint.Parse(parts[6], CultureInfo.InvariantCulture) : 0u;

            // Host-side hard safety bounds (prevents uint32 overflow on * 1000u and unsafe VRM limits!)
            if (pptW < 45u || pptW > 300u || tdcA < 35u || tdcA > 220u || edcA < 45u || edcA > 300u)
            {
                WriteLine("ERR|PBO limits out of SmuHost hard safety bounds (PPT 45..300W, TDC 35..220A, EDC 45..300A)");
                return;
            }

            // Reliably exit any Manual / Ryzen Master fixed OC mode first so PBO2 dynamic clocks take full control!
            bool ocExited = TryExitManualOcMode() == OcModeState.Disabled;

            bool okPpt = InvokeSmuStatusUint("SetPPTLimit", pptW * 1000u);
            bool okTdc = InvokeSmuStatusUint("SetTDCVDDLimit", tdcA * 1000u);
            bool okEdc = InvokeSmuStatusUint("SetEDCVDDLimit", edcA * 1000u);
            bool okThm = tctlMaxC >= 60u && tctlMaxC <= 95u && InvokeSmuStatusUint("SetTctlMax", tctlMaxC);
            bool okScalar = pboScalar >= 1u && pboScalar <= 10u && InvokeSmuStatusUint("SetPBOScalar", pboScalar * 100u);
            bool okFmax = fmaxMHz >= 2500u && fmaxMHz <= 6200u && InvokeBoolUint("SetFMax", fmaxMHz);
            if (okFmax) _fmaxWasModified = true;

            // Re-verify OC mode stayed OFF after PBO limits were written
            if (!ocExited) ocExited = TryExitManualOcMode() == OcModeState.Disabled;

            WriteLine("OK|" + (okPpt ? "1" : "0") + "|" + (okTdc ? "1" : "0") + "|" + (okEdc ? "1" : "0") +
                      "|" + (okThm ? "1" : "0") + "|" + (okScalar ? "1" : "0") + "|" + (okFmax ? "1" : "0") +
                      "|" + (ocExited ? "1" : "0"));
        }

        private static void HandleCo(string[] parts)
        {
            uint coreInCcd = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint ccd = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            int margin = int.Parse(parts[3], CultureInfo.InvariantCulture);
            int logicalCore = parts.Length >= 5 ? int.Parse(parts[4], CultureInfo.InvariantCulture) : -1;

            if (margin < -50 || margin > 30 || coreInCcd > 15u || ccd > 7u)
            {
                WriteLine("ERR|CO margin or core index out of SmuHost hard safety bounds (-50..+30)");
                return;
            }

            MethodInfo setSingleMask = _cpuType.GetMethod("SetPsmMarginSingleCore", new Type[] { typeof(uint), typeof(int) });
            MethodInfo setSingleCcd = _cpuType.GetMethod("SetPsmMarginSingleCore", new Type[] { typeof(uint), typeof(uint), typeof(uint), typeof(int) });
            uint? resolvedMask = ResolveCoreMask(logicalCore, coreInCcd, ccd);

            bool ok = false;
            for (int attempt = 0; attempt < 2 && !ok; attempt++)
            {
                if (attempt > 0) System.Threading.Thread.Sleep(25);

                // Prefer MakeCoreMaskForLogicalCore mask FIRST so fused-off cores on 6-core (5600/7600X/9600X)
                // and 12-core dual-CCD (5900X/7900X/9900X) are automatically skipped!
                if (resolvedMask.HasValue && setSingleMask != null)
                {
                    object res = setSingleMask.Invoke(_cpu, new object[] { resolvedMask.Value, margin });
                    ok = res is bool && (bool)res;
                }
                // Only fall back to raw (coreInCcd, ccd) if no verified active core map exists
                // (never blindly write to a fused-off/shifted silicon core when ActiveCoreSlots is populated!)
                if (!ok && _activeCoreSlots.Count == 0 && setSingleCcd != null)
                {
                    object res = setSingleCcd.Invoke(_cpu, new object[] { coreInCcd, ccd, 0u, margin });
                    ok = res is bool && (bool)res;
                }
            }

            if (ok)
            {
                int? readback = ReadCorePsmMargin(coreInCcd, ccd, logicalCore);
                WriteLine(readback.HasValue ? ("OK|" + readback.Value.ToString(CultureInfo.InvariantCulture)) : "OK");
            }
            else
            {
                string maskHex = resolvedMask.HasValue ? ("0x" + resolvedMask.Value.ToString("X8")) : "null";
                WriteLine("ERR|SetPsmMarginSingleCore returned false (core=" + coreInCcd + ",ccd=" + ccd + ",log=" + logicalCore + ",mask=" + maskHex + ",map=" + Sanitize(_coreMapDiag) + ")");
            }
        }

        private static void HandleOcMv(string[] parts)
        {
            if (_manualOcLocked)
            {
                WriteLine("ERR|Manual OC blocked by SmuHost X3D/safety hardware lock");
                return;
            }
            uint freqMHz = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            if (freqMHz < 2500u || freqMHz > 5700u)
            {
                WriteLine("ERR|Frequency out of SmuHost hard safety bounds");
                return;
            }
            uint mv = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint vid;
            string vidErr;
            if (!TryEncodeMillivoltsToVid(mv, null, out vid, out vidErr))
            {
                WriteLine("ERR|" + vidErr);
                return;
            }

            // P0-08 Transactional OC: abort IMMEDIATELY if voltage write fails — NEVER send frequency after rejected VID!
            InvokeOptional("EnableOcMode");
            bool okVolt = InvokeSmuStatusUint("SetOverclockCpuVid", vid);
            if (!okVolt)
            {
                TryExitManualOcMode();
                WriteLine("ERR|OC aborted: SetOverclockCpuVid rejected before frequency write (vid=0x" + vid.ToString("X2") + ")");
                return;
            }
            bool okFreq = InvokeBoolUint("SetFrequencyAllCore", freqMHz);

            if (okFreq)
            {
                WriteLine("OK|0x" + vid.ToString("X2"));
            }
            else
            {
                // Safety: never leave OC half-applied!
                TryExitManualOcMode();
                WriteLine("ERR|OC rejected (freqOk=0,voltOk=1,freq=" + freqMHz + ",vid=0x" + vid.ToString("X2") + ")");
            }
        }

        private static uint _baselineFmaxMHz;
        private static bool _fmaxWasModified;

        private static void CaptureBaselineFmaxIfAvailable()
        {
            if (_baselineFmaxMHz > 0u) return;
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetFMax", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is uint && (uint)r >= 2500u && (uint)r <= 6500u)
                    {
                        _baselineFmaxMHz = (uint)r;
                    }
                }
            }
            catch { }
        }

        private static void HandleReset(string[] parts)
        {
            uint pptW = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint tdcA = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint edcA = uint.Parse(parts[3], CultureInfo.InvariantCulture);
            uint tctlMaxC = parts.Length >= 5 ? uint.Parse(parts[4], CultureInfo.InvariantCulture) : 90u;

            if (pptW < 45u) pptW = 45u; else if (pptW > 300u) pptW = 300u;
            if (tdcA < 35u) tdcA = 35u; else if (tdcA > 220u) tdcA = 220u;
            if (edcA < 45u) edcA = 45u; else if (edcA > 300u) edcA = 300u;
            if (tctlMaxC < 75u) tctlMaxC = 75u; else if (tctlMaxC > 95u) tctlMaxC = 95u;

            OcModeState ocState = TryExitManualOcMode();
            bool okPpt = InvokeSmuStatusUint("SetPPTLimit", pptW * 1000u);
            bool okTdc = InvokeSmuStatusUint("SetTDCVDDLimit", tdcA * 1000u);
            bool okEdc = InvokeSmuStatusUint("SetEDCVDDLimit", edcA * 1000u);

            // P0-08: Reset TctlMax, PBO Scalar, and FMax (if modified) AND require all supported fields for OK!
            bool hasThm = _cpuType.GetMethod("SetTctlMax", new Type[] { typeof(uint) }) != null;
            bool okThm = !hasThm || InvokeSmuStatusUint("SetTctlMax", tctlMaxC);

            bool hasScalar = _cpuType.GetMethod("SetPBOScalar", new Type[] { typeof(uint) }) != null;
            bool okScalar = !hasScalar || InvokeSmuStatusUint("SetPBOScalar", 100u);

            bool okFmax = true;
            if (_fmaxWasModified)
            {
                if (_baselineFmaxMHz >= 2500u && _cpuType.GetMethod("SetFMax", new Type[] { typeof(uint) }) != null)
                {
                    okFmax = InvokeBoolUint("SetFMax", _baselineFmaxMHz);
                    if (okFmax) _fmaxWasModified = false;
                }
                else
                {
                    okFmax = false;
                }
            }

            bool okCo = false;
            MethodInfo setAll = _cpuType.GetMethod("SetPsmMarginAllCores", new Type[] { typeof(int) });
            if (setAll != null)
            {
                object res = setAll.Invoke(_cpu, new object[] { 0 });
                okCo = res is bool && (bool)res;
            }

            bool allRequiredOk = ocState == OcModeState.Disabled && okPpt && okTdc && okEdc && okCo && okThm && okScalar && okFmax;
            if (allRequiredOk)
            {
                WriteLine("OK");
            }
            else
            {
                bool anyOk = okPpt || okTdc || okEdc || okCo || okThm || okScalar;
                string prefix = anyOk ? "PARTIAL|RESET_INCOMPLETE(" : "ERR|RESET_UNVERIFIED(";
                WriteLine(prefix + "oc=" + ocState.ToString() +
                          ",ppt=" + (okPpt ? "1" : "0") +
                          ",tdc=" + (okTdc ? "1" : "0") +
                          ",edc=" + (okEdc ? "1" : "0") +
                          ",co=" + (okCo ? "1" : "0") +
                          ",thm=" + (okThm ? "1" : "0") +
                          ",scalar=" + (okScalar ? "1" : "0") +
                          ",fmax=" + (okFmax ? "1" : "0") + ")");
            }
        }

        private static void HandleBiosSync(string[] parts)
        {
            int coreCount = int.Parse(parts[1], CultureInfo.InvariantCulture);
            if (coreCount < 1) coreCount = 1;
            if (coreCount > 64) coreCount = 64;

            uint fmax = 0u;
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetFMax", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is uint) fmax = (uint)r;
                }
            }
            catch { }

            double? scalar = null;
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetPBOScalar", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is float && (float)r > 0f && (float)r <= 20f) scalar = (float)r;
                }
            }
            catch { }

            int fusedPpt = 0, fusedTdc = 0, fusedEdc = 0;
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetPboFusedLimits", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r != null)
                    {
                        Type rt = r.GetType();
                        FieldInfo fp = rt.GetField("PowerLimit");
                        FieldInfo ft = rt.GetField("VrmVddTdcCurrent");
                        FieldInfo ff = rt.GetField("FastLimit");
                        if (fp != null && fp.GetValue(r) is int) fusedPpt = (int)fp.GetValue(r);
                        if (ft != null && ft.GetValue(r) is int) fusedTdc = (int)ft.GetValue(r);
                        if (ff != null && ff.GetValue(r) is int) fusedEdc = (int)ff.GetValue(r);
                    }
                }
            }
            catch { }

            bool ocMode = false;
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetOcMode", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is bool) ocMode = (bool)r;
                }
            }
            catch { }

            string prochot = "";
            try
            {
                MethodInfo m = _cpuType.GetMethod("IsProchotEnabled", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is bool) prochot = ((bool)r) ? "1" : "0";
                }
            }
            catch { }

            System.Text.StringBuilder coSb = new System.Text.StringBuilder();
            // Optional comma-separated logical core indices in parts[2] (e.g. "0,2,4,6,8,10")
            int[] logicalCores = null;
            if (parts.Length >= 3 && !string.IsNullOrEmpty(parts[2]))
            {
                string[] lp = parts[2].Split(',');
                logicalCores = new int[lp.Length];
                for (int k = 0; k < lp.Length; k++)
                {
                    int parsed;
                    logicalCores[k] = int.TryParse(lp[k], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : k;
                }
            }
            for (int i = 0; i < coreCount; i++)
            {
                uint ccd = (uint)(i / 8);
                uint coreInCcd = (uint)(i % 8);
                int logCore = (logicalCores != null && i < logicalCores.Length) ? logicalCores[i] : i;
                int? margin = ReadCorePsmMargin(coreInCcd, ccd, logCore);

                if (margin.HasValue && margin.Value >= -60 && margin.Value <= 60)
                {
                    if (coSb.Length > 0) coSb.Append(',');
                    coSb.Append(i.ToString(CultureInfo.InvariantCulture));
                    coSb.Append(':');
                    coSb.Append(margin.Value.ToString(CultureInfo.InvariantCulture));
                }
            }

            WriteLine("OK|" + fmax.ToString(CultureInfo.InvariantCulture) + "|" + Fmt(scalar) + "|" +
                      fusedPpt.ToString(CultureInfo.InvariantCulture) + "|" +
                      fusedTdc.ToString(CultureInfo.InvariantCulture) + "|" +
                      fusedEdc.ToString(CultureInfo.InvariantCulture) + "|" +
                      (ocMode ? "1" : "0") + "|" + prochot + "|" + coSb.ToString());
        }

        private static void HandleCppcCcd(string[] parts)
        {
            int coreCount = int.Parse(parts[1], CultureInfo.InvariantCulture);
            if (coreCount < 1) coreCount = 1;
            if (coreCount > 64) coreCount = 64;

            double? ccd0Temp = ReadSingleCcdTemp(0u);
            double? ccd1Temp = ReadSingleCcdTemp(1u);

            MethodInfo getPerf = _cpuType.GetMethod("GetCorePerformanceData", new Type[] { typeof(uint) });
            MethodInfo getPstate = _cpuType.GetMethod("GetHwPstateStatus", new Type[] { typeof(int) });
            MethodInfo getClock = _cpuType.GetMethod("GetCoreClockMhz", new Type[] { typeof(int), typeof(double) });

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < coreCount; i++)
            {
                int cppc = 0;
                double vidV = 0.0;
                double mhz = 0.0;

                try
                {
                    if (getPerf != null)
                    {
                        object r = getPerf.Invoke(_cpu, new object[] { (uint)i });
                        if (r is int && (int)r > 0) cppc = (int)r;
                    }
                }
                catch { }

                try
                {
                    if (getPstate != null)
                    {
                        object st = getPstate.Invoke(_cpu, new object[] { i });
                        if (st != null)
                        {
                            PropertyInfo vidProp = st.GetType().GetProperty("CurCpuVid");
                            if (vidProp != null)
                            {
                                object vObj = vidProp.GetValue(st, null);
                                if (vObj is byte && (byte)vObj > 0 && (byte)vObj < 255)
                                {
                                    double v = DecodeVidVoltage((uint)(byte)vObj, _isSvi3);
                                    if (v >= 0.55 && v <= 1.55) vidV = v;
                                }
                            }
                        }
                    }
                }
                catch { }

                try
                {
                    if (getClock != null)
                    {
                        object cObj = getClock.Invoke(_cpu, new object[] { i, 100.0 });
                        if (cObj is double && (double)cObj >= 400.0 && (double)cObj <= 7000.0) mhz = (double)cObj;
                    }
                }
                catch { }

                if (sb.Length > 0) sb.Append(',');
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(cppc.ToString(CultureInfo.InvariantCulture));
                sb.Append(':');
                sb.Append(vidV > 0.0 ? vidV.ToString("F3", CultureInfo.InvariantCulture) : "");
                sb.Append(':');
                sb.Append(mhz > 0.0 ? mhz.ToString("F0", CultureInfo.InvariantCulture) : "");
            }

            WriteLine("OK|" + Fmt(ccd0Temp) + "|" + Fmt(ccd1Temp) + "|" + sb.ToString());
        }

        private static double? ReadSingleCcdTemp(uint ccd)
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetSingleCcdTemperature", new Type[] { typeof(uint) });
                if (m != null)
                {
                    object r = m.Invoke(_cpu, new object[] { ccd });
                    if (r is float && !float.IsNaN((float)r) && (float)r > 5f && (float)r < 120f) return (float)r;
                    if (r is double && !double.IsNaN((double)r) && (double)r > 5.0 && (double)r < 120.0) return (double)r;
                }
            }
            catch { }
            return null;
        }

        private static void HandleMemInfo()
        {
            string memType = "";
            string capacity = "";
            string expo = "";
            double freq = 0.0;
            int cl = 0, rcdrd = 0, rcdwr = 0, rp = 0, ras = 0, rc = 0, rfc = 0, rrds = 0, rrdl = 0, faw = 0, refi = 0;
            double rfcNs = 0.0;
            bool gdm = false;
            string cmd2t = "";

            try
            {
                MethodInfo mExpo = _cpuType.GetMethod("IsExpoProfileActive", Type.EmptyTypes);
                if (mExpo != null)
                {
                    object r = mExpo.Invoke(_cpu, null);
                    if (r is bool) expo = ((bool)r) ? "1" : "0";
                }
            }
            catch { }

            try
            {
                MethodInfo mMem = _cpuType.GetMethod("GetMemoryConfig", Type.EmptyTypes);
                object mc = mMem != null ? mMem.Invoke(_cpu, null) : null;
                if (mc != null)
                {
                    Type mcType = mc.GetType();
                    PropertyInfo pType = mcType.GetProperty("Type");
                    if (pType != null && pType.GetValue(mc, null) != null) memType = Sanitize(pType.GetValue(mc, null).ToString());
                    PropertyInfo pCap = mcType.GetProperty("TotalCapacity");
                    if (pCap != null && pCap.GetValue(mc, null) != null) capacity = Sanitize(pCap.GetValue(mc, null).ToString());

                    PropertyInfo pTimings = mcType.GetProperty("Timings");
                    System.Collections.IEnumerable timingsList = pTimings != null ? pTimings.GetValue(mc, null) as System.Collections.IEnumerable : null;
                    if (timingsList != null)
                    {
                        foreach (object kv in timingsList)
                        {
                            if (kv == null) continue;
                            PropertyInfo valProp = kv.GetType().GetProperty("Value");
                            object t = valProp != null ? valProp.GetValue(kv, null) : null;
                            if (t == null) continue;

                            Type tt = t.GetType();
                            cl = ReadIntProp(t, tt, "CL");
                            if (cl <= 0) continue;

                            freq = ReadDoubleProp(t, tt, "Frequency");
                            rcdrd = ReadIntProp(t, tt, "RCDRD");
                            rcdwr = ReadIntProp(t, tt, "RCDWR");
                            rp = ReadIntProp(t, tt, "RP");
                            ras = ReadIntProp(t, tt, "RAS");
                            rc = ReadIntProp(t, tt, "RC");
                            rfc = ReadIntProp(t, tt, "RFC");
                            rfcNs = ReadDoubleProp(t, tt, "RFCns");
                            rrds = ReadIntProp(t, tt, "RRDS");
                            rrdl = ReadIntProp(t, tt, "RRDL");
                            faw = ReadIntProp(t, tt, "FAW");
                            refi = ReadIntProp(t, tt, "REFI");

                            PropertyInfo pGdm = tt.GetProperty("GDM");
                            if (pGdm != null && pGdm.GetValue(t, null) is bool) gdm = (bool)pGdm.GetValue(t, null);

                            PropertyInfo pCmd = tt.GetProperty("Cmd2T");
                            if (pCmd != null && pCmd.GetValue(t, null) != null) cmd2t = Sanitize(pCmd.GetValue(t, null).ToString());
                            break;
                        }
                    }
                }
            }
            catch { }

            WriteLine("OK|" + memType + "|" + capacity + "|" + expo + "|" +
                      freq.ToString("F1", CultureInfo.InvariantCulture) + "|" +
                      cl.ToString(CultureInfo.InvariantCulture) + "|" +
                      rcdrd.ToString(CultureInfo.InvariantCulture) + "|" +
                      rcdwr.ToString(CultureInfo.InvariantCulture) + "|" +
                      rp.ToString(CultureInfo.InvariantCulture) + "|" +
                      ras.ToString(CultureInfo.InvariantCulture) + "|" +
                      rc.ToString(CultureInfo.InvariantCulture) + "|" +
                      rfc.ToString(CultureInfo.InvariantCulture) + "|" +
                      rfcNs.ToString("F1", CultureInfo.InvariantCulture) + "|" +
                      rrds.ToString(CultureInfo.InvariantCulture) + "|" +
                      rrdl.ToString(CultureInfo.InvariantCulture) + "|" +
                      faw.ToString(CultureInfo.InvariantCulture) + "|" +
                      refi.ToString(CultureInfo.InvariantCulture) + "|" +
                      (gdm ? "1" : "0") + "|" + cmd2t);
        }

        private static void HandleMemSpd()
        {
            int stickCount = 0;
            string modMfg = "";
            string partNum = "";
            string dramMfg = "";
            int density = 0;
            int stepping = 0;
            int ranks = 0;
            bool hasXmp = false;
            bool hasExpo = false;

            try
            {
                MethodInfo mMem = _cpuType.GetMethod("GetMemoryConfig", Type.EmptyTypes);
                object mc = mMem != null ? mMem.Invoke(_cpu, null) : null;
                if (mc != null)
                {
                    Type mcType = mc.GetType();
                    try
                    {
                        MethodInfo waitSpd = mcType.GetMethod("WaitForSpdInfo", new Type[] { typeof(int) });
                        if (waitSpd != null) waitSpd.Invoke(mc, new object[] { 1200 });
                    }
                    catch { }

                    // 1. Try DDR4 SPD Dictionary
                    PropertyInfo pDdr4 = mcType.GetProperty("Ddr4Spd");
                    System.Collections.IDictionary d4 = pDdr4 != null ? pDdr4.GetValue(mc, null) as System.Collections.IDictionary : null;
                    if (d4 != null && d4.Count > 0)
                    {
                        foreach (System.Collections.DictionaryEntry entry in d4)
                        {
                            object info = entry.Value;
                            if (info == null) continue;
                            Type it = info.GetType();
                            FieldInfo fValid = it.GetField("IsValid");
                            if (fValid != null && fValid.GetValue(info) is bool && !(bool)fValid.GetValue(info)) continue;

                            stickCount++;
                            if (string.IsNullOrEmpty(dramMfg) && string.IsNullOrEmpty(partNum))
                            {
                                modMfg = ReadStringField(info, it, "ModuleManufacturer");
                                partNum = ReadStringField(info, it, "ModulePartNumber");
                                dramMfg = ReadStringField(info, it, "DramManufacturer");
                                density = ReadIntField(info, it, "DieDensityMbit");
                                stepping = ReadIntField(info, it, "DramStepping");
                                ranks = ReadIntField(info, it, "PackageRanks");
                                hasXmp = ReadBoolField(info, it, "HasXmp");
                            }
                        }
                    }

                    // 2. Try DDR5 SPD Dictionary (SpdInfo)
                    if (stickCount == 0)
                    {
                        PropertyInfo pDdr5 = mcType.GetProperty("SpdInfo");
                        System.Collections.IDictionary d5 = pDdr5 != null ? pDdr5.GetValue(mc, null) as System.Collections.IDictionary : null;
                        if (d5 != null && d5.Count > 0)
                        {
                            foreach (System.Collections.DictionaryEntry entry in d5)
                            {
                                object info = entry.Value;
                                if (info == null) continue;
                                Type it = info.GetType();
                                FieldInfo fValid = it.GetField("IsValid");
                                if (fValid != null && fValid.GetValue(info) is bool && !(bool)fValid.GetValue(info)) continue;

                                stickCount++;
                                if (string.IsNullOrEmpty(dramMfg) && string.IsNullOrEmpty(partNum))
                                {
                                    modMfg = ReadStringField(info, it, "ModuleManufacturer");
                                    partNum = ReadStringField(info, it, "ModulePartNumber");
                                    dramMfg = ReadStringField(info, it, "DramManufacturer");
                                    density = ReadIntField(info, it, "FirstDieDensityMbit");
                                    stepping = ReadIntField(info, it, "DramStepping");
                                    ranks = ReadIntField(info, it, "RanksPerChannel");
                                    hasXmp = ReadBoolField(info, it, "HasXmp");
                                    hasExpo = ReadBoolField(info, it, "HasExpo");
                                }
                            }
                        }
                    }

                    // 3. Fallback to MemoryConfig.Modules list (SMBIOS / APOB populated)
                    if (stickCount == 0)
                    {
                        PropertyInfo pMods = mcType.GetProperty("Modules");
                        System.Collections.IEnumerable mods = pMods != null ? pMods.GetValue(mc, null) as System.Collections.IEnumerable : null;
                        if (mods != null)
                        {
                            foreach (object mod in mods)
                            {
                                if (mod == null) continue;
                                stickCount++;
                                if (string.IsNullOrEmpty(partNum))
                                {
                                    Type mt = mod.GetType();
                                    PropertyInfo pMfg = mt.GetProperty("Manufacturer");
                                    PropertyInfo pPn = mt.GetProperty("PartNumber");
                                    PropertyInfo pRk = mt.GetProperty("Rank");
                                    if (pMfg != null && pMfg.GetValue(mod, null) != null) modMfg = Sanitize(pMfg.GetValue(mod, null).ToString());
                                    if (pPn != null && pPn.GetValue(mod, null) != null) partNum = Sanitize(pPn.GetValue(mod, null).ToString());
                                    if (pRk != null && pRk.GetValue(mod, null) != null)
                                    {
                                        string rkStr = pRk.GetValue(mod, null).ToString();
                                        if (rkStr.IndexOf("SR", StringComparison.OrdinalIgnoreCase) >= 0 || rkStr == "1") ranks = 1;
                                        else if (rkStr.IndexOf("DR", StringComparison.OrdinalIgnoreCase) >= 0 || rkStr == "2") ranks = 2;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            WriteLine("OK|" + stickCount.ToString(CultureInfo.InvariantCulture) + "|" +
                      Sanitize(modMfg) + "|" + Sanitize(partNum) + "|" + Sanitize(dramMfg) + "|" +
                      density.ToString(CultureInfo.InvariantCulture) + "|" +
                      stepping.ToString(CultureInfo.InvariantCulture) + "|" +
                      ranks.ToString(CultureInfo.InvariantCulture) + "|" +
                      (hasXmp ? "1" : "0") + "|" + (hasExpo ? "1" : "0"));
        }

        private static string ReadStringField(object obj, Type t, string name)
        {
            try
            {
                FieldInfo f = t.GetField(name);
                if (f != null && f.GetValue(obj) != null) return Sanitize(f.GetValue(obj).ToString());
            }
            catch { }
            return "";
        }

        private static int ReadIntField(object obj, Type t, string name)
        {
            try
            {
                FieldInfo f = t.GetField(name);
                if (f == null) return 0;
                object v = f.GetValue(obj);
                if (v is int) return (int)v;
                if (v is byte) return (int)(byte)v;
            }
            catch { }
            return 0;
        }

        private static bool ReadBoolField(object obj, Type t, string name)
        {
            try
            {
                FieldInfo f = t.GetField(name);
                if (f != null && f.GetValue(obj) is bool) return (bool)f.GetValue(obj);
            }
            catch { }
            return false;
        }

        private static void HandleCurveShaperGet()
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetAllCurveShaperMargins", Type.EmptyTypes);
                if (m == null)
                {
                    WriteLine("ERR|GetAllCurveShaperMargins non disponibile");
                    return;
                }
                uint[] arr = m.Invoke(_cpu, null) as uint[];
                if (arr == null || arr.Length == 0)
                {
                    WriteLine("ERR|Curve Shaper non supportato da questa CPU");
                    return;
                }
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                for (int i = 0; i < arr.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    // Proper 16-bit signed decoding (0xFFF6 -> -10, NEVER +65526 -> +30 overvolt!)
                    int signed = (int)(short)(arr[i] & 0xFFFFu);
                    if (signed < -50) signed = -50;
                    if (signed > 30) signed = 30;
                    sb.Append(signed.ToString(CultureInfo.InvariantCulture));
                }
                WriteLine("OK|" + sb.ToString());
            }
            catch (Exception ex)
            {
                WriteLine("ERR|" + Sanitize(ex.GetBaseException().Message));
            }
        }

        private static void HandleCurveShaperSet(string[] parts)
        {
            int tier = int.Parse(parts[1], CultureInfo.InvariantCulture);
            int marginHigh = int.Parse(parts[2], CultureInfo.InvariantCulture);
            int marginMed = int.Parse(parts[3], CultureInfo.InvariantCulture);
            int marginLow = int.Parse(parts[4], CultureInfo.InvariantCulture);

            if (tier < 0 || tier > 4 ||
                marginHigh < -50 || marginHigh > 30 ||
                marginMed < -50 || marginMed > 30 ||
                marginLow < -50 || marginLow > 30)
            {
                WriteLine("ERR|Curve Shaper tier/margins out of SmuHost hard safety bounds (tier 0..4, margins -50..+30)");
                return;
            }

            MethodInfo m = _cpuType.GetMethod("SetCurveShaperMargin", new Type[] { typeof(int), typeof(int), typeof(int), typeof(int) });
            if (m == null)
            {
                WriteLine("ERR|SetCurveShaperMargin non disponibile");
                return;
            }
            object res = m.Invoke(_cpu, new object[] { marginHigh, marginMed, marginLow, tier });
            bool ok = res != null && string.Equals(res.ToString(), "OK", StringComparison.OrdinalIgnoreCase);
            WriteLine(ok ? "OK" : "ERR|SMU Curve Shaper rejected (" + (res != null ? Sanitize(res.ToString()) : "null") + ")");
        }

        private static void HandleOcCcdMv(string[] parts)
        {
            if (_manualOcLocked)
            {
                WriteLine("ERR|CCD Manual OC blocked by SmuHost X3D/safety hardware lock");
                return;
            }
            uint ccdIdx = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint freqMHz = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            if (freqMHz < 2500u || freqMHz > 5700u || ccdIdx > 7u)
            {
                WriteLine("ERR|CCD frequency or index out of SmuHost hard safety bounds");
                return;
            }
            uint mv = uint.Parse(parts[3], CultureInfo.InvariantCulture);
            uint vid;
            string vidErr;
            if (!TryEncodeMillivoltsToVid(mv, null, out vid, out vidErr))
            {
                WriteLine("ERR|" + vidErr);
                return;
            }

            // P0-08: Abort before writing CCD frequency if VID was rejected!
            InvokeOptional("EnableOcMode");
            bool okVolt = InvokeSmuStatusUint("SetOverclockCpuVid", vid);
            if (!okVolt)
            {
                TryExitManualOcMode();
                WriteLine("ERR|SetFrequencyCCD aborted: SetOverclockCpuVid rejected");
                return;
            }
            MethodInfo setCcd = _cpuType.GetMethod("SetFrequencyCCD", new Type[] { typeof(uint), typeof(uint) });
            uint? ccdMask = ResolveCoreMask(-1, 0u, ccdIdx);
            uint maskArg = ccdMask.HasValue ? ccdMask.Value : (ccdIdx << 28);
            bool okFreq = false;
            if (setCcd != null)
            {
                object r = setCcd.Invoke(_cpu, new object[] { maskArg, freqMHz });
                okFreq = r is bool && (bool)r;
            }
            if (okFreq && okVolt)
            {
                WriteLine("OK");
            }
            else
            {
                TryExitManualOcMode();
                WriteLine("ERR|SetFrequencyCCD rejected (freqOk=" + (okFreq ? "1" : "0") + ",voltOk=" + (okVolt ? "1" : "0") + ")");
            }
        }

        private static void HandleOcCoreMv(string[] parts)
        {
            if (_manualOcLocked)
            {
                WriteLine("ERR|Per-Core Manual OC blocked by SmuHost X3D/safety hardware lock");
                return;
            }
            int logicalCore = int.Parse(parts[1], CultureInfo.InvariantCulture);
            uint coreInCcd = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint ccdIdx = uint.Parse(parts[3], CultureInfo.InvariantCulture);
            uint freqMHz = uint.Parse(parts[4], CultureInfo.InvariantCulture);
            if (freqMHz < 2500u || freqMHz > 5700u || coreInCcd > 15u || ccdIdx > 7u)
            {
                WriteLine("ERR|Single-core frequency or index out of SmuHost hard safety bounds");
                return;
            }
            uint mv = uint.Parse(parts[5], CultureInfo.InvariantCulture);
            uint vid;
            string vidErr;
            if (!TryEncodeMillivoltsToVid(mv, null, out vid, out vidErr))
            {
                WriteLine("ERR|" + vidErr);
                return;
            }

            // NOTE: SetOverclockCpuVid sets a global package VID in Manual OC mode (bypassing AMD FIT).
            // P0-08: Abort before writing single-core frequency if VID was rejected!
            InvokeOptional("EnableOcMode");
            bool okVolt = InvokeSmuStatusUint("SetOverclockCpuVid", vid);
            if (!okVolt)
            {
                TryExitManualOcMode();
                WriteLine("ERR|SetFrequencySingleCore aborted: SetOverclockCpuVid rejected");
                return;
            }
            MethodInfo setSingleMask = _cpuType.GetMethod("SetFrequencySingleCore", new Type[] { typeof(uint), typeof(uint) });
            MethodInfo setSingleCcd = _cpuType.GetMethod("SetFrequencySingleCore", new Type[] { typeof(uint), typeof(uint), typeof(uint), typeof(uint) });
            bool okFreq = false;
            uint? resolvedMask = ResolveCoreMask(logicalCore, coreInCcd, ccdIdx);
            if (resolvedMask.HasValue && setSingleMask != null)
            {
                object r = setSingleMask.Invoke(_cpu, new object[] { resolvedMask.Value, freqMHz });
                okFreq = r is bool && (bool)r;
            }
            if (!okFreq && _activeCoreSlots.Count == 0 && setSingleCcd != null)
            {
                object r = setSingleCcd.Invoke(_cpu, new object[] { coreInCcd, ccdIdx, 0u, freqMHz });
                okFreq = r is bool && (bool)r;
            }
            if (okFreq && okVolt)
            {
                WriteLine("OK");
            }
            else
            {
                TryExitManualOcMode();
                WriteLine("ERR|SetFrequencySingleCore rejected (freqOk=" + (okFreq ? "1" : "0") + ",voltOk=" + (okVolt ? "1" : "0") + ")");
            }
        }

        private static void HandleIgpuGet()
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetGpuPsmMargin", Type.EmptyTypes);
                if (m != null)
                {
                    object r = m.Invoke(_cpu, null);
                    if (r is uint)
                    {
                        int signedVal = (int)(short)((uint)r & 0xFFFFu);
                        if (signedVal >= -60 && signedVal <= 60)
                        {
                            WriteLine("OK|" + signedVal.ToString(CultureInfo.InvariantCulture));
                            return;
                        }
                    }
                    else if (r is int)
                    {
                        WriteLine("OK|" + ((int)r).ToString(CultureInfo.InvariantCulture));
                        return;
                    }
                }
                WriteLine("ERR|iGPU SMU non presente o non supportata");
            }
            catch (Exception ex)
            {
                WriteLine("ERR|" + Sanitize(ex.GetBaseException().Message));
            }
        }

        private static void HandleIgpuSetMv(string[] parts)
        {
            int coMargin = int.Parse(parts[1], CultureInfo.InvariantCulture);
            uint gfxFreq = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint rawVolt = uint.Parse(parts[3], CultureInfo.InvariantCulture);

            if (coMargin < -30 || coMargin > 0)
            {
                WriteLine("ERR|iGPU CO margin out of SmuHost hard safety bounds (-30..0)");
                return;
            }

            uint gfxVid = 0u;
            if (rawVolt > 0u)
            {
                string vidErr;
                if (!TryEncodeMillivoltsToVid(rawVolt, 1180u, out gfxVid, out vidErr))
                {
                    WriteLine("ERR|iGPU " + vidErr);
                    return;
                }
            }

            bool okCo = false;
            try
            {
                MethodInfo mCo = _cpuType.GetMethod("SetGpuPsmMargin", new Type[] { typeof(int) });
                if (mCo != null)
                {
                    object r = mCo.Invoke(_cpu, new object[] { coMargin });
                    okCo = r is bool && (bool)r;
                }
            }
            catch { }

            bool okGfx = false;
            if (!_manualOcLocked && gfxFreq >= 400u && gfxFreq <= 2800u && gfxVid > 0u)
            {
                try
                {
                    MethodInfo mGfx = _cpuType.GetMethod("SetGfxClkOverdrive", new Type[] { typeof(uint), typeof(uint) });
                    if (mGfx != null)
                    {
                        object r = mGfx.Invoke(_cpu, new object[] { gfxFreq, gfxVid });
                        okGfx = r != null && string.Equals(r.ToString(), "OK", StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { }
            }

            WriteLine((okCo || okGfx) ? ("OK|" + (okCo ? "1" : "0") + "|" + (okGfx ? "1" : "0")) : "ERR|iGPU SMU command rejected (CPU senza iGPU o blocco BIOS)");
        }

        private static int ReadIntProp(object obj, Type t, string name)
        {
            try
            {
                PropertyInfo p = t.GetProperty(name);
                if (p == null) return 0;
                object v = p.GetValue(obj, null);
                if (v is int) return (int)v;
                if (v is uint) return (int)(uint)v;
                if (v is short) return (short)v;
                if (v is ushort) return (ushort)v;
                if (v is byte) return (byte)v;
            }
            catch { }
            return 0;
        }

        private static double ReadDoubleProp(object obj, Type t, string name)
        {
            try
            {
                PropertyInfo p = t.GetProperty(name);
                if (p == null) return 0.0;
                object v = p.GetValue(obj, null);
                if (v is double) return (double)v;
                if (v is float) return (float)v;
                if (v is uint) return (uint)v;
                if (v is int) return (int)v;
            }
            catch { }
            return 0.0;
        }

        private static double? ReadCpuTemperature()
        {
            try
            {
                MethodInfo m = _cpuType.GetMethod("GetCpuTemperature", Type.EmptyTypes);
                if (m != null)
                {
                    object res = m.Invoke(_cpu, null);
                    if (res is float)
                    {
                        float f = (float)res;
                        if (!float.IsNaN(f) && f > 5f && f < 120f) return f;
                    }
                    else if (res is double)
                    {
                        double d = (double)res;
                        if (!double.IsNaN(d) && d > 5.0 && d < 120.0) return d;
                    }
                }
            }
            catch { }
            return null;
        }

        private static void InvokeOptional(string methodName)
        {
            MethodInfo m = _cpuType.GetMethod(methodName, Type.EmptyTypes);
            if (m != null) m.Invoke(_cpu, null);
        }

        private static bool InvokeSmuStatusUint(string methodName, uint value)
        {
            MethodInfo m = _cpuType.GetMethod(methodName, new Type[] { typeof(uint) });
            if (m == null) return false;
            object res = m.Invoke(_cpu, new object[] { value });
            return res != null && string.Equals(res.ToString(), "OK", StringComparison.OrdinalIgnoreCase);
        }

        private static bool InvokeBoolUint(string methodName, uint value)
        {
            MethodInfo m = _cpuType.GetMethod(methodName, new Type[] { typeof(uint) });
            if (m == null) return false;
            object res = m.Invoke(_cpu, new object[] { value });
            return res is bool && (bool)res;
        }

        private static double? ReadFloatProperty(object obj, Type type, params string[] names)
        {
            foreach (string name in names)
            {
                PropertyInfo prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null)
                {
                    object val = prop.GetValue(obj, null);
                    if (val is float)
                    {
                        float f = (float)val;
                        if (!float.IsNaN(f) && f > 0.01f) return f;
                    }
                    else if (val is double)
                    {
                        double d = (double)val;
                        if (!double.IsNaN(d) && d > 0.01) return d;
                    }
                }
            }
            return null;
        }

        private static string Fmt(double? val)
        {
            return val.HasValue ? val.Value.ToString("F3", CultureInfo.InvariantCulture) : string.Empty;
        }

        private static string Sanitize(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/');
        }

        private static void WriteLine(string line)
        {
            Console.WriteLine(line);
            Console.Out.Flush();
        }

        private static readonly string[] TrustedZenStatesCoreSha256 = new string[]
        {
            // Official SignPath-signed ZenStates-Core.dll bundled with RyzenTuner
            "f918def302a1375afcc47ef6a780f136ad28c96621893c60f1adb9b671668e7e",
            // Official SignPath-signed ZenStates-Core.dll from irusanov/ZenTimings v144.797
            "113dfe1d8865b97872cb1186a80cedd04251468b4d032716c562211760e6d8e7"
        };

        /// <summary>
        /// Reads ZenStates-Core.dll bytes ONCE and verifies an exact pinned SHA-256 hash match
        /// (eliminates both arbitrary-publisher Authenticode bypass and TOCTOU race before Assembly.Load).
        /// </summary>
        private static bool VerifyPinnedZenStatesCoreDllBytes(string dllPath, out byte[] verifiedBytes, out string computedHash)
        {
            verifiedBytes = null;
            computedHash = string.Empty;
            try
            {
                // Reject reparse points / symlinks on the target DLL
                FileAttributes attrs = File.GetAttributes(dllPath);
                if ((attrs & FileAttributes.ReparsePoint) != 0) return false;

                byte[] bytes = File.ReadAllBytes(dllPath);
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] hashBytes = sha.ComputeHash(bytes);
                    computedHash = BitConverter.ToString(hashBytes).Replace("-", string.Empty).ToLowerInvariant();
                }

                for (int i = 0; i < TrustedZenStatesCoreSha256.Length; i++)
                {
                    if (string.Equals(computedHash, TrustedZenStatesCoreSha256[i], StringComparison.OrdinalIgnoreCase))
                    {
                        verifiedBytes = bytes;
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void DisposeCpu()
        {
            IDisposable disp = _cpu as IDisposable;
            if (disp != null)
            {
                try { disp.Dispose(); } catch { }
            }
            _cpu = null;
        }
    }
}
