using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ResourcesWidget
{
    // Считаются только физические адаптеры (с разъёмом, не фильтры): трафик VPN и виртуальных
    // коммутаторов уже входит в их счётчики и дважды не складывается.
    //
    // Защита от ложных выбросов счётчиков NDIS (NET-01) и переключений адаптеров (NET-06):
    // 1. Беззнаковая проверка NDIS_LINK_SPEED_UNKNOWN (0xFFFFFFFFFFFFFFFF -> 0).
    // 2. Разница счётчиков начисляется только со 2-го устойчивого такта в состоянии Up при неизменной скорости линка.
    // 3. Мгновенная скорость ограничивается физическим потолком linkBps / 8.0.
    // 4. Активный адаптер выбирается по текущему трафику и маршруту по умолчанию GetBestInterface(1.1.1.1),
    //    а TotalDown/TotalUp берутся строго от выбранного активного адаптера.
    sealed class NetSensor
    {
        public sealed class AdapterCandidate
        {
            public long Luid;
            public int IfIndex;
            public Guid Guid;
            public string Name;
            public string Description;
            public int IfType;
            public int PhysicalMedium;
            public long LinkBps;
            public long Rx, Tx;
            public long DeltaRx, DeltaTx;
            public bool HadRecentTraffic;
        }

        sealed class Counters
        {
            public long Rx, Tx;
            public long LinkBps;
            public bool Up;
            public int UpTicks;
            public DateTime LastTrafficAtUtc;
        }

        readonly Dictionary<long, Counters> prev = new Dictionary<long, Counters>();
        int glitchesLogged;
        DateTime nextRouteCheckUtc = DateTime.MinValue;
        int cachedBestIfIndex = -1;

        // Преобразует сырую 64-битную скорость NDIS в знаковую скорость линка (0, если NDIS_LINK_SPEED_UNKNOWN).
        public static long NormalizeLinkSpeed(ulong rawSpeed)
        {
            if (rawSpeed == Native.NdisLinkSpeedUnknown || rawSpeed == 0 || rawSpeed > (ulong)long.MaxValue)
                return 0;
            return (long)rawSpeed;
        }

        // Вычисляет безопасную разность байтов между тактами с отсечением скачков при (пере)подключении; смена скорости линка трафик не отбрасывает.
        public static long ComputeSafeDelta(
            long wasBytes,
            long nowBytes,
            bool wasUp,
            bool isUp,
            int wasUpTicks,
            long wasLinkBps,
            long nowLinkBps,
            double seconds,
            out bool glitch)
        {
            glitch = false;
            if (!wasUp || !isUp || wasUpTicks < 2 || seconds <= 0) return 0;
            if (nowBytes < wasBytes) return 0;
            long delta = nowBytes - wasBytes;
            if (delta == 0) return 0;
            // Если скорость линка неизвестна (0), используется консервативный потолок 10 Гбит/с вместо 100 Гбит/с.
            // Скорость линка (Wi-Fi) может меняться между тактами: потолок считается по большей из двух скоростей.
            long linkForLimit = Math.Max(wasLinkBps, nowLinkBps);
            double effectiveLinkBps = linkForLimit > 0 ? (double)linkForLimit : 10e9;
            double limit = (effectiveLinkBps / 8.0) * seconds * 1.25 + 256 * 1024;
            if (delta <= limit) return delta;
            glitch = true;
            return 0;
        }

        // Счётчик тактов подряд в состоянии Up. Сбрасывается только при переходе Down→Up (и для нового адаптера);
        // смена скорости линка (например, Wi-Fi) счётчик не трогает.
        public static int NextUpTicks(bool hadPrevious, bool wasUp, int wasUpTicks, bool isUp)
        {
            if (!isUp) return 0;
            if (hadPrevious && wasUp) return Math.Min(1000, wasUpTicks + 1);
            return 1;
        }

        // Клэмпинг рассчитанной скорости (байт/с) к физической пропускной способности линка (linkBps / 8.0).
        public static double ClampRateToLink(double bytesPerSecond, long linkBps)
        {
            if (bytesPerSecond <= 0 || double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond)) return 0;
            if (linkBps > 0)
            {
                double maxBps = linkBps / 8.0;
                if (bytesPerSecond > maxBps) return maxBps;
            }
            return bytesPerSecond;
        }

        // Выбор активного физического адаптера: приоритет у адаптера с текущим/недавним трафиком и маршрутом по умолчанию.
        public static AdapterCandidate SelectActiveAdapter(IList<AdapterCandidate> candidates, int bestIfIndex)
        {
            if (candidates == null || candidates.Count == 0) return null;
            if (candidates.Count == 1) return candidates[0];

            AdapterCandidate best = null;
            long bestScore = long.MinValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                long delta = c.DeltaRx + c.DeltaTx;
                long score = 0;
                if (bestIfIndex > 0 && c.IfIndex == bestIfIndex) score += 1000000000000L;
                if (delta > 0) score += 500000000000L + Math.Min(delta, 100000000000L);
                else if (c.HadRecentTraffic) score += 200000000000L;
                if (c.LinkBps > 0) score += Math.Min(c.LinkBps / 1000, 10000000L);
                if (best == null || score > bestScore || (score == bestScore && c.Rx + c.Tx > best.Rx + best.Tx))
                {
                    best = c;
                    bestScore = score;
                }
            }
            return best;
        }

        public NetInfo Read(double seconds)
        {
            IntPtr table;
            if (Native.GetIfTable2(out table) != 0) return null;
            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                int bestIfIndex = GetBestRouteIfIndex(nowUtc);
                int rows = Marshal.ReadInt32(table);
                IntPtr row = table + Native.IfTableFirstRow;
                var seen = new HashSet<long>();
                var candidates = new List<AdapterCandidate>();
                bool isVpn = false;
                string vpnName = null;

                for (int i = 0; i < rows; i++, row += Native.IfRowSize)
                {
                    byte flags = Marshal.ReadByte(row, Native.IfFlags);
                    if ((flags & Native.IfFlagFilter) != 0) continue;
                    bool isUp = Marshal.ReadInt32(row, Native.IfOperStatus) == Native.IfOperStatusUp;
                    int ifType = Marshal.ReadInt32(row, Native.IfType);
                    string alias = Marshal.PtrToStringUni(row + Native.IfAlias);
                    string desc = Marshal.PtrToStringUni(row + Native.IfDescription);

                    // Проверка параллельного активного туннеля VPN (без удвоения его трафика в сумму байтов)
                    if (isUp && (flags & Native.IfFlagConnector) == 0 && NetTransportClassifier.IsVpnInterface(ifType, alias, desc, null))
                    {
                        long vpnRx = Marshal.ReadInt64(row, Native.IfInOctets);
                        long vpnTx = Marshal.ReadInt64(row, Native.IfOutOctets);
                        if (vpnRx + vpnTx > 0)
                        {
                            isVpn = true;
                            if (vpnName == null) vpnName = NetTransportClassifier.FormatVpnName(alias, desc);
                        }
                    }

                    if ((flags & Native.IfFlagConnector) == 0) continue;

                    long luid = Marshal.ReadInt64(row, Native.IfLuid);
                    int ifIndex = Marshal.ReadInt32(row, Native.IfIndex);
                    int physMedium = Marshal.ReadInt32(row, Native.IfPhysicalMediumType);
                    long rx = Marshal.ReadInt64(row, Native.IfInOctets);
                    long tx = Marshal.ReadInt64(row, Native.IfOutOctets);
                    long rxLink = NormalizeLinkSpeed((ulong)Marshal.ReadInt64(row, Native.IfReceiveLinkSpeed));
                    long txLink = NormalizeLinkSpeed((ulong)Marshal.ReadInt64(row, Native.IfTransmitLinkSpeed));
                    long linkBps = rxLink > 0 ? rxLink : txLink;

                    seen.Add(luid);
                    Counters was;
                    prev.TryGetValue(luid, out was);

                    long dRx = 0, dTx = 0;
                    if (was != null && seconds > 0)
                    {
                        bool glitchRx, glitchTx;
                        dRx = ComputeSafeDelta(was.Rx, rx, was.Up, isUp, was.UpTicks, was.LinkBps, linkBps, seconds, out glitchRx);
                        dTx = ComputeSafeDelta(was.Tx, tx, was.Up, isUp, was.UpTicks, was.LinkBps, linkBps, seconds, out glitchTx);
                        if (glitchRx) LogGlitch(luid, "приём", rx - was.Rx, seconds, linkBps);
                        if (glitchTx) LogGlitch(luid, "отдача", tx - was.Tx, seconds, linkBps);
                    }

                    DateTime lastTrafficAt = (dRx + dTx > 0) ? nowUtc : (was != null ? was.LastTrafficAtUtc : DateTime.MinValue);
                    int upTicks = NextUpTicks(was != null, was != null && was.Up, was != null ? was.UpTicks : 0, isUp);
                    prev[luid] = new Counters
                    {
                        Rx = rx,
                        Tx = tx,
                        LinkBps = linkBps,
                        Up = isUp,
                        UpTicks = upTicks,
                        LastTrafficAtUtc = lastTrafficAt
                    };

                    if (!isUp) continue;

                    byte[] guidBytes = new byte[16];
                    Marshal.Copy(row + Native.IfGuid, guidBytes, 0, 16);
                    candidates.Add(new AdapterCandidate
                    {
                        Luid = luid,
                        IfIndex = ifIndex,
                        Guid = new Guid(guidBytes),
                        Name = alias,
                        Description = desc,
                        IfType = ifType,
                        PhysicalMedium = physMedium,
                        LinkBps = linkBps,
                        Rx = rx,
                        Tx = tx,
                        DeltaRx = dRx,
                        DeltaTx = dTx,
                        HadRecentTraffic = lastTrafficAt != DateTime.MinValue && (nowUtc - lastTrafficAt).TotalSeconds <= 5.0
                    });
                }

                foreach (long gone in new List<long>(prev.Keys))
                    if (!seen.Contains(gone)) prev.Remove(gone);

                var active = SelectActiveAdapter(candidates, bestIfIndex);
                if (active == null) return null;

                var info = new NetInfo
                {
                    Name = active.Name,
                    IfIndex = active.IfIndex,
                    Description = active.Description,
                    LinkBps = active.LinkBps,
                    TotalDown = active.Rx,
                    TotalUp = active.Tx,
                    IsVpn = isVpn,
                    VpnName = vpnName
                };
                if (seconds > 0.05)
                {
                    info.DownBps = ClampRateToLink(active.DeltaRx / seconds, active.LinkBps);
                    info.UpBps = ClampRateToLink(active.DeltaTx / seconds, active.LinkBps);
                }
                NetTransportClassifier.Enrich(info, active.IfType, active.PhysicalMedium, active.Guid);
                return info;
            }
            finally
            {
                Native.FreeMibTable(table);
            }
        }

        int GetBestRouteIfIndex(DateTime nowUtc)
        {
            if (nowUtc < nextRouteCheckUtc) return cachedBestIfIndex;
            nextRouteCheckUtc = nowUtc.AddSeconds(3);
            try
            {
                uint idx;
                if (Native.GetBestInterface(0x01010101u, out idx) == 0 && idx > 0)
                    cachedBestIfIndex = (int)idx;
                else
                    cachedBestIfIndex = -1;
            }
            catch
            {
                cachedBestIfIndex = -1;
            }
            return cachedBestIfIndex;
        }

        void LogGlitch(long luid, string what, long delta, double seconds, long linkBps)
        {
            if (glitchesLogged >= 20) return;
            glitchesLogged++;
            Log.Write("net: пропущен скачок счётчика (" + what + ", адаптер " + luid.ToString("X") + "): " + delta + " байт за "
                + seconds.ToString("0.00") + " с при соединении " + (linkBps / 1000000) + " Мбит/с");
        }
    }
}
