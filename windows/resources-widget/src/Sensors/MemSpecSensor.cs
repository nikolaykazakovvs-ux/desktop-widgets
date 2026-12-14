using System;
using System.Collections.Generic;
using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ResourcesWidget
{
    // Модули памяти: тип, частота, объём, напряжение — из SMBIOS через WMI (Win32_PhysicalMemory), без прав
    // администратора; читаются один раз при запуске.
    // Тайминги из контроллера памяти Windows обычным программам не отдаёт. Источники по порядку:
    //   1) HWiNFO (общая память) — текущие тайминги, как их выставил BIOS;
    //   2) LibreHardwareMonitor — паспорт модулей (SPD) в наносекундах; из него тайминги считаются в тактах
    //      для текущей частоты так же, как это делает BIOS в режиме Auto (без XMP и ручной настройки).
    sealed class MemSpecSensor
    {
        static readonly Regex Rated = new Regex(@"(?<!\d)(\d{4})C(\d{2})(?!\d)", RegexOptions.Compiled);
        readonly LhmClient lhm;
        MemSpec spec;
        bool specRead;
        MemTimings timings;
        DateTime nextTimings = DateTime.MinValue;

        public MemSpecSensor(LhmClient lhm)
        {
            this.lhm = lhm;
        }

        public MemSpec Spec
        {
            get
            {
                if (!specRead)
                {
                    specRead = true;
                    try { spec = ReadSpec(); }
                    catch (Exception ex) { Log.Write("memory spec: " + ex.GetType().Name + ": " + ex.Message); }
                }
                return spec;
            }
        }

        // Тайминги меняются только в BIOS — опрос раз в 10 с.
        public MemTimings Timings
        {
            get
            {
                if (DateTime.UtcNow < nextTimings) return timings;
                nextTimings = DateTime.UtcNow.AddSeconds(10);
                try { timings = FromHwinfo() ?? FromSpd(lhm != null ? lhm.Root : null, Spec); }
                catch (Exception ex)
                {
                    timings = null;
                    Log.Write("memory timings: " + ex.GetType().Name + ": " + ex.Message);
                }
                return timings;
            }
        }

        static MemSpec ReadSpec()
        {
            var s = new MemSpec();
            using (var searcher = new ManagementObjectSearcher("SELECT Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, MemoryType, PartNumber, Manufacturer, ConfiguredVoltage FROM Win32_PhysicalMemory"))
            using (var found = searcher.Get())
                foreach (ManagementBaseObject mo in found)
                    using (mo)
                    {
                        s.Modules++;
                        long size = Convert.ToInt64(mo["Capacity"] ?? 0L, CultureInfo.InvariantCulture);
                        s.TotalBytes += size;
                        s.ModuleBytes = s.ModuleBytes == 0 || s.ModuleBytes == size ? size : -1;   // -1 — модули разного объёма
                        int configured = Convert.ToInt32(mo["ConfiguredClockSpeed"] ?? 0, CultureInfo.InvariantCulture);
                        int speed = Convert.ToInt32(mo["Speed"] ?? 0, CultureInfo.InvariantCulture);
                        int mts = configured > 0 ? configured : speed;
                        if (mts > 0 && (s.SpeedMTs == 0 || mts < s.SpeedMTs)) s.SpeedMTs = mts;   // канал работает на частоте самого медленного
                        if (s.Type == null) s.Type = TypeName(Convert.ToInt32(mo["SMBIOSMemoryType"] ?? 0, CultureInfo.InvariantCulture), Convert.ToInt32(mo["MemoryType"] ?? 0, CultureInfo.InvariantCulture));
                        int mv = Convert.ToInt32(mo["ConfiguredVoltage"] ?? 0, CultureInfo.InvariantCulture);
                        if (mv > 0) s.Volts = mv / 1000.0;
                        string part = (mo["PartNumber"] as string ?? "").Trim();
                        if (s.Part == null && part.Length > 0) s.Part = part;
                        string maker = (mo["Manufacturer"] as string ?? "").Trim();
                        if (s.Maker == null && maker.Length > 0 && !maker.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) s.Maker = maker;
                    }
            if (s.Modules == 0) return null;
            if (s.Maker == null && s.Part != null && (s.Part.StartsWith("F4-", StringComparison.Ordinal) || s.Part.StartsWith("F5-", StringComparison.Ordinal))) s.Maker = "G.Skill";
            // «F4-3000C15-8GRBB», «CMK16GX4M2B3200C16»: паспортная частота XMP и CL — в номере модели
            var m = s.Part != null ? Rated.Match(s.Part) : Match.Empty;
            if (m.Success)
            {
                s.RatedMTs = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                s.RatedCL = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            return s;
        }

        // SMBIOS type 17, поле Memory Type; MemoryType — старое поле WMI для систем до SMBIOS 2.8
        static string TypeName(int smbios, int legacy)
        {
            switch (smbios)
            {
                case 18: return "DDR";
                case 19: return "DDR2";
                case 24: return "DDR3";
                case 26: return "DDR4";
                case 27: return "LPDDR";
                case 28: return "LPDDR2";
                case 29: return "LPDDR3";
                case 30: return "LPDDR4";
                case 34: return "DDR5";
                case 35: return "LPDDR5";
            }
            switch (legacy)
            {
                case 20: return "DDR";
                case 21: return "DDR2";
                case 24: return "DDR3";
                case 26: return "DDR4";
            }
            return null;
        }

        // ---------- HWiNFO: текущие тайминги ----------

        static readonly string[] HwinfoNames = { "Tcas", "Trcd", "Trp", "Tras", "Trc", "Command Rate" };

        static MemTimings FromHwinfo()
        {
            IntPtr map = Native.OpenFileMapping(Native.FILE_MAP_READ, false, "Global\\HWiNFO_SENS_SM2");
            if (map == IntPtr.Zero) return null;
            try
            {
                IntPtr view = Native.MapViewOfFile(map, Native.FILE_MAP_READ, 0, 0, UIntPtr.Zero);
                if (view == IntPtr.Zero) return null;
                try { return ParseHwinfo(view); }
                finally { Native.UnmapViewOfFile(view); }
            }
            finally
            {
                Native.CloseHandle(map);
            }
        }

        // Показание: тип, номер датчика, id, исходная подпись [128] @12, подпись пользователя [128], единица [16], значение @284.
        public static MemTimings ParseHwinfo(IntPtr view)
        {
            if ((uint)Marshal.ReadInt32(view, 0) != 0x53695748) return null;   // "HWiS"
            int offset = Marshal.ReadInt32(view, 32), size = Marshal.ReadInt32(view, 36), count = Marshal.ReadInt32(view, 40);
            if (offset <= 0 || size < 292 || count <= 0 || count > 100000) return null;
            var found = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                IntPtr r = view + offset + i * size;
                string name = Marshal.PtrToStringAnsi(r + 12);
                if (name == null || Array.IndexOf(HwinfoNames, name.Trim()) < 0 || found.ContainsKey(name.Trim())) continue;
                double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(r, 284));
                if (v > 0 && v < 1000) found[name.Trim()] = v;
            }
            double cl, rcd, rp, ras, rc, cr;
            if (!found.TryGetValue("Tcas", out cl) || !found.TryGetValue("Trcd", out rcd) || !found.TryGetValue("Trp", out rp) || !found.TryGetValue("Tras", out ras)) return null;
            var t = new MemTimings { CL = (int)Math.Round(cl), RCD = (int)Math.Round(rcd), RP = (int)Math.Round(rp), RAS = (int)Math.Round(ras), Actual = true, Source = "HWiNFO" };
            if (found.TryGetValue("Trc", out rc)) t.RC = (int)Math.Round(rc);
            if (found.TryGetValue("Command Rate", out cr)) t.CR = (int)Math.Round(cr);
            return t;
        }

        // ---------- LibreHardwareMonitor: паспорт модулей (SPD) ----------

        // Датчики «/memory/dimm/N/timing/…»: tAA, tRCD, tRP, tRAS, tRC в наносекундах. Для частоты F МТ/с такт
        // tCK = 2000 / F нс; в такты — с округлением вверх и допуском 0,01 такта, как в алгоритме JEDEC.
        public static MemTimings FromSpd(object root, MemSpec spec)
        {
            if (root == null || spec == null || spec.SpeedMTs <= 0) return null;
            var ns = new Dictionary<string, double>();
            WalkSpd(root, ns);
            double aa, rcd, rp, ras, rc;
            if (!ns.TryGetValue("tAA", out aa) || !ns.TryGetValue("tRCD", out rcd) || !ns.TryGetValue("tRP", out rp) || !ns.TryGetValue("tRAS", out ras)) return null;
            double tck = 2000.0 / spec.SpeedMTs;
            var t = new MemTimings { CL = Cycles(aa, tck), RCD = Cycles(rcd, tck), RP = Cycles(rp, tck), RAS = Cycles(ras, tck), Source = "LibreHardwareMonitor · SPD" };
            if (ns.TryGetValue("tRC", out rc)) t.RC = Cycles(rc, tck);
            return t;
        }

        static int Cycles(double ns, double tck)
        {
            return (int)Math.Ceiling(ns / tck - 0.01);
        }

        // Берётся первый модуль: в двухканальном режиме BIOS выставляет общие тайминги по самому медленному,
        // а у одинаковых модулей паспорта совпадают.
        static void WalkSpd(object node, Dictionary<string, double> ns)
        {
            var d = Json.Obj(node);
            if (d == null) return;
            string id = Json.Str(Json.Get(d, "SensorId"));
            if (id != null && id.StartsWith("/memory/dimm/", StringComparison.Ordinal) && id.Contains("/timing/"))
            {
                string text = Json.Str(Json.Get(d, "Text")) ?? "";
                int space = text.IndexOf(' ');
                string key = space > 0 ? text.Substring(0, space) : text;   // "tAA (CAS Latency Time)" -> "tAA"
                double v;
                if (!ns.ContainsKey(key) && Lhm.TryValue(d, out v) && v > 0) ns[key] = v;
                return;
            }
            var kids = Json.Arr(Json.Get(d, "Children"));
            if (kids != null)
                foreach (var k in kids) WalkSpd(k, ns);
        }
    }
}
