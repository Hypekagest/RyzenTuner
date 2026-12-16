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
                Assembly asm = Assembly.LoadFrom(dllPath);
                _cpuType = asm.GetType("ZenStates.Core.Cpu");
                if (_cpuType == null)
                {
                    WriteLine("READY|ERR|Type ZenStates.Core.Cpu not found in DLL.");
                    return 2;
                }

                Type optionsType = asm.GetType("ZenStates.Core.CoreOptions");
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
                    MethodInfo codeMethod = _cpuType.GetMethod("GetCodeName", Type.EmptyTypes);
                    if (codeMethod != null)
                    {
                        object codeRes = codeMethod.Invoke(_cpu, null);
                        if (codeRes != null) codename = Sanitize(codeRes.ToString());
                    }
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
            InvokeOptional("RefreshPowerTable");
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

            FieldInfo ptField = _cpuType.GetField("powerTable", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo ptProp = _cpuType.GetProperty("powerTable", BindingFlags.Public | BindingFlags.Instance);
            object pt = ptField != null ? ptField.GetValue(_cpu) : (ptProp != null ? ptProp.GetValue(_cpu, null) : null);

            if (pt != null)
            {
                Type ptType = pt.GetType();
                vcore = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VOLTAGE", "VDDCR_VDD1_VOLTAGE");
                vid = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VID", "VDDCR_VDD1_VID");
                if (!vcore.HasValue) vcore = vid;

                double? vddCurrent = ReadFloatProperty(pt, ptType, "VDDCR_VDD_CURRENT", "VDDCR_VDD1_CURRENT");
                vsoc = ReadFloatProperty(pt, ptType, "VDDCR_SOC_VOLTAGE", "VDDCR_SOC");
                fclk = ReadFloatProperty(pt, ptType, "FCLK");
                uclk = ReadFloatProperty(pt, ptType, "UCLK");
                mclk = ReadFloatProperty(pt, ptType, "MCLK");
                vrmTemp = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VRM_TEMP", "VDDCR_SOC_VRM_TEMP");

                PropertyInfo tableProp = ptType.GetProperty("Table");
                float[] tableObj = tableProp != null ? tableProp.GetValue(pt, null) as float[] : null;
                if (tableObj != null && tableObj.Length >= 8)
                {
                    if (tableObj[1] > 1.0f && tableObj[1] < 400.0f) ppt = tableObj[1];
                    if (tableObj[3] > 0.5f && tableObj[3] < 300.0f) tdc = tableObj[3];
                    if (tableObj[5] > 0.5f && tableObj[5] < 350.0f && (!temp.HasValue || Math.Abs(tableObj[5] - temp.Value) > 5.0)) edc = tableObj[5];
                    if (!temp.HasValue && tableObj[5] > 15.0f && tableObj[5] < 115.0f) temp = tableObj[5];
                }

                if (!ppt.HasValue && vcore.HasValue && vddCurrent.HasValue && vddCurrent.Value > 0.5)
                {
                    ppt = vcore.Value * vddCurrent.Value;
                }
                if (!tdc.HasValue && vddCurrent.HasValue)
                {
                    tdc = vddCurrent.Value;
                }
                if (!edc.HasValue && vddCurrent.HasValue)
                {
                    edc = vddCurrent.Value;
                }
            }

            WriteLine("OK|" + Fmt(temp) + "|" + Fmt(vcore) + "|" + Fmt(ppt) + "|" + Fmt(tdc) + "|" + Fmt(edc) +
                      "|" + Fmt(vid) + "|" + Fmt(vsoc) + "|" + Fmt(fclk) + "|" + Fmt(uclk) + "|" + Fmt(mclk) + "|" + Fmt(vrmTemp));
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
