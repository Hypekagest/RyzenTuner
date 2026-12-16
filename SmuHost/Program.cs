using System;
using System.Globalization;
using System.IO;
using System.Reflection;

namespace RyzenTuner.SmuHost
{
    internal static class Program
    {
        private static object _cpu;
        private static Type _cpuType;
        private static Assembly _zenAsm;
        private static bool _isSvi3;

        private static int Main(string[] args)
        {
            if (args == null || args.Length == 0 || !File.Exists(args[0]))
            {
                WriteLine("READY|ERR|ZenStates-Core.dll path missing or not found.");
                return 1;
            }

            try
            {
                string dllPath = Path.GetFullPath(args[0]);
                _zenAsm = Assembly.LoadFrom(dllPath);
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

                string codename = "Ryzen";
                try
                {
                    FieldInfo infoField = _cpuType.GetField("info", BindingFlags.Public | BindingFlags.Instance);
                    object infoObj = infoField != null ? infoField.GetValue(_cpu) : null;
                    if (infoObj != null)
                    {
                        FieldInfo cnField = infoObj.GetType().GetField("codeName", BindingFlags.Public | BindingFlags.Instance);
                        object cnVal = cnField != null ? cnField.GetValue(infoObj) : null;
                        if (cnVal != null) codename = Sanitize(cnVal.ToString());
                    }
                    _isSvi3 = codename.IndexOf("Raphael", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              codename.IndexOf("Granite", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              codename.IndexOf("Phoenix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              codename.IndexOf("Strix", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              codename.IndexOf("Hawk", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch { }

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
                        else if (cmd == "OC" && parts.Length >= 3)
                        {
                            HandleOc(parts);
                        }
                        else if (cmd == "RESET" && parts.Length >= 4)
                        {
                            HandleReset(parts);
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

            // 3. Direct CPU Requested HW VID (cpu.GetCurrentHwVid / GetHwPstateStatus) for true (VID - Vcore) Vdroop
            if (!vid.HasValue)
            {
                vid = ReadRequestedHwVidVoltage();
            }

            // 4. Fallback to cpu.powerTable properties (if populated)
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
                if (tableObj != null && tableObj.Length >= 8)
                {
                    if (!ppt.HasValue && tableObj[1] > 1.0f && tableObj[1] < 400.0f) ppt = tableObj[1];
                    if (!tdc.HasValue && tableObj[3] > 0.5f && tableObj[3] < 300.0f) tdc = tableObj[3];
                    if (!edc.HasValue && tableObj[5] > 0.5f && tableObj[5] < 350.0f && (!temp.HasValue || Math.Abs(tableObj[5] - temp.Value) > 5.0)) edc = tableObj[5];
                    if (!temp.HasValue && tableObj[5] > 15.0f && tableObj[5] < 115.0f) temp = tableObj[5];
                }

                if (!ppt.HasValue && vcore.HasValue && vddCurrent.HasValue && vddCurrent.Value > 0.5)
                    ppt = vcore.Value * vddCurrent.Value;
                if (!tdc.HasValue && vddCurrent.HasValue)
                    tdc = vddCurrent.Value;
                if (!edc.HasValue && vddCurrent.HasValue)
                    edc = vddCurrent.Value;
            }

            if (!vcore.HasValue && vid.HasValue) vcore = vid;

            WriteLine("OK|" + Fmt(temp) + "|" + Fmt(vcore) + "|" + Fmt(ppt) + "|" + Fmt(tdc) + "|" + Fmt(edc) +
                      "|" + Fmt(vid) + "|" + Fmt(vsoc) + "|" + Fmt(fclk) + "|" + Fmt(uclk) + "|" + Fmt(mclk) + "|" + Fmt(vrmTemp));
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

                // Ensure PawnIO PM Table layout & DRAM base are resolved before reading
                PropertyInfo pendingProp = smuType.GetProperty("IsPmTableResolvePending", BindingFlags.Public | BindingFlags.Instance);
                PropertyInfo verProp = smuType.GetProperty("PmTableVersion", BindingFlags.Public | BindingFlags.Instance);
                bool resolvePending = pendingProp != null && pendingProp.GetValue(ryzenSmu, null) is bool && (bool)pendingProp.GetValue(ryzenSmu, null);
                uint pmVer = verProp != null && verProp.GetValue(ryzenSmu, null) is uint ? (uint)verProp.GetValue(ryzenSmu, null) : 0u;
                if (resolvePending || pmVer == 0u)
                {
                    MethodInfo resolveMethod = smuType.GetMethod("TryResolvePmTable", new Type[] { typeof(int) });
                    if (resolveMethod != null) resolveMethod.Invoke(ryzenSmu, new object[] { 500 });
                }

                MethodInfo updMethod = smuType.GetMethod("UpdatePmTable", Type.EmptyTypes);
                if (updMethod != null) updMethod.Invoke(ryzenSmu, null);

                MethodInfo getPm = smuType.GetMethod("GetPmTable", Type.EmptyTypes);
                float[] pm = getPm != null ? getPm.Invoke(ryzenSmu, null) as float[] : null;
                if (pm == null || pm.Length < 8) return;

                MethodInfo getStruct = smuType.GetMethod("GetPmTableStructure", Type.EmptyTypes);
                System.Collections.IDictionary dict = getStruct != null ? getStruct.Invoke(ryzenSmu, null) as System.Collections.IDictionary : null;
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
                        else if (!vcore.HasValue && (stype == "VOLTAGE" || stype == "") && (n == "VDDCR" || n.Contains("VCORE") || n.Contains("VDDCR_VDD") || n.Contains("CORE_VOLT") || n.Contains("PEAK_VOLT") || n.Contains("SVI_VDD")))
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

                // Fallback positional indices for common Vermeer/Zen3 PM Table if structure names didn't cover PPT/TDC/EDC
                if (!ppt.HasValue && pm.Length > 1 && pm[1] >= 3.0f && pm[1] <= 350.0f) ppt = pm[1];
                if (!tdc.HasValue && pm.Length > 3 && pm[3] >= 0.5f && pm[3] <= 300.0f) tdc = pm[3];
                if (!edc.HasValue && pm.Length > 9 && pm[9] >= 0.5f && pm[9] <= 350.0f) edc = pm[9];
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

        private static void HandlePbo(string[] parts)
        {
            uint pptW = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint tdcA = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint edcA = uint.Parse(parts[3], CultureInfo.InvariantCulture);
            uint tctlMaxC = parts.Length >= 5 ? uint.Parse(parts[4], CultureInfo.InvariantCulture) : 0u;
            uint pboScalar = parts.Length >= 6 ? uint.Parse(parts[5], CultureInfo.InvariantCulture) : 0u;
            uint fmaxMHz = parts.Length >= 7 ? uint.Parse(parts[6], CultureInfo.InvariantCulture) : 0u;

            // Exit any manual/Ryzen Master fixed OC mode first so PBO2 limits take full control
            InvokeOptional("DisableOcMode");

            bool okPpt = InvokeSmuStatusUint("SetPPTLimit", pptW * 1000u);
            bool okTdc = InvokeSmuStatusUint("SetTDCVDDLimit", tdcA * 1000u);
            bool okEdc = InvokeSmuStatusUint("SetEDCVDDLimit", edcA * 1000u);
            bool okThm = tctlMaxC >= 60u && tctlMaxC <= 95u && InvokeSmuStatusUint("SetTctlMax", tctlMaxC);
            bool okScalar = pboScalar >= 1u && pboScalar <= 10u && InvokeSmuStatusUint("SetPBOScalar", pboScalar * 100u);
            bool okFmax = fmaxMHz >= 2500u && fmaxMHz <= 6200u && InvokeBoolUint("SetFMax", fmaxMHz);

            WriteLine("OK|" + (okPpt ? "1" : "0") + "|" + (okTdc ? "1" : "0") + "|" + (okEdc ? "1" : "0") +
                      "|" + (okThm ? "1" : "0") + "|" + (okScalar ? "1" : "0") + "|" + (okFmax ? "1" : "0"));
        }

        private static void HandleCo(string[] parts)
        {
            uint coreInCcd = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint ccd = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            int margin = int.Parse(parts[3], CultureInfo.InvariantCulture);

            MethodInfo setSingleCcd = _cpuType.GetMethod("SetPsmMarginSingleCore", new Type[] { typeof(uint), typeof(uint), typeof(uint), typeof(int) });
            MethodInfo setSingleMask = _cpuType.GetMethod("SetPsmMarginSingleCore", new Type[] { typeof(uint), typeof(int) });
            MethodInfo makeMask = _cpuType.GetMethod("MakeCoreMask", new Type[] { typeof(uint), typeof(uint), typeof(uint) });

            bool ok = false;
            if (setSingleCcd != null)
            {
                object res = setSingleCcd.Invoke(_cpu, new object[] { coreInCcd, ccd, 0u, margin });
                ok = res is bool && (bool)res;
            }
            else if (setSingleMask != null)
            {
                uint mask = coreInCcd;
                if (makeMask != null)
                {
                    object mRes = makeMask.Invoke(_cpu, new object[] { coreInCcd, ccd, 0u });
                    if (mRes is uint) mask = (uint)mRes;
                }
                object res = setSingleMask.Invoke(_cpu, new object[] { mask, margin });
                ok = res is bool && (bool)res;
            }

            WriteLine(ok ? "OK" : "ERR|SetPsmMarginSingleCore returned false");
        }

        private static void HandleOc(string[] parts)
        {
            uint freqMHz = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint vid = uint.Parse(parts[2], CultureInfo.InvariantCulture);

            InvokeOptional("EnableOcMode");
            bool okVolt = InvokeSmuStatusUint("SetOverclockCpuVid", vid);
            bool okFreq = InvokeBoolUint("SetFrequencyAllCore", freqMHz);

            WriteLine((okFreq || okVolt) ? "OK" : "ERR|OC command rejected");
        }

        private static void HandleReset(string[] parts)
        {
            uint pptW = uint.Parse(parts[1], CultureInfo.InvariantCulture);
            uint tdcA = uint.Parse(parts[2], CultureInfo.InvariantCulture);
            uint edcA = uint.Parse(parts[3], CultureInfo.InvariantCulture);

            InvokeOptional("DisableOcMode");
            InvokeSmuStatusUint("SetPPTLimit", pptW * 1000u);
            InvokeSmuStatusUint("SetTDCVDDLimit", tdcA * 1000u);
            InvokeSmuStatusUint("SetEDCVDDLimit", edcA * 1000u);

            MethodInfo setAll = _cpuType.GetMethod("SetPsmMarginAllCores", new Type[] { typeof(int) });
            if (setAll != null)
            {
                setAll.Invoke(_cpu, new object[] { 0 });
            }

            WriteLine("OK");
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
