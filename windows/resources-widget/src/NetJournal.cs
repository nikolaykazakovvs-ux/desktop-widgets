using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ResourcesWidget
{
    // Сеть за один календарный день (по местному времени).
    sealed class DayPeaks
    {
        public DateTime Day;                        // 00:00 этого дня
        public double Down, Up;                     // наибольшая скорость за такт опроса (секунду), байт/с
        public DateTime DownAt, UpAt;
        public double MinuteDown, MinuteUp;         // наибольшая средняя скорость за минуту — устойчивая нагрузка
        public DateTime MinuteDownAt, MinuteUpAt;
        public double BytesDown, BytesUp;           // трафик за день, пока работал виджет
        public double Seconds;                      // сколько секунд виджет считал в этот день
        public long LinkMin, LinkMax;               // скорость соединения адаптера за день, бит/с
        public string Adapter;
        public string AdapterGuid;                  // физический GUID активного адаптера
        public string TransportKind;                // wired, usb, wifi, hotspot, wwan, vpn
        public string Isp;                          // провайдер за день
        public string IspRouteSignature;            // сигнатура маршрута, для которой сохранён Isp
        public long PeakChannelBps;                 // скорость соединения в момент суточного пика, бит/с
        public long WiredLinkMin, WiredLinkMax;     // скорость строго проводного адаптера за день, бит/с
        public string WiredAdapterGuid;             // физический GUID проводного адаптера для WiredLinkMin/Max
        public Dictionary<string, long> LinkMaxByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> WiredMinByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> WiredMaxByKey = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public double TestDown, TestUp, TestPingMs; // лучший результат встроенного замера скорости за день
        public DateTime TestAt;
        public int PingSent, PingLost;              // пинг до интернета (pingHost)
        public double PingSum, PingMax;             // мс, по ответившим
        public int GwSent, GwLost;                  // пинг до роутера (основной шлюз)
        public int Outages;                         // обрывы: нет связи с интернетом или с роутером
        public double OutageSeconds;
        public int Lags, Disconnects, LinkChanges;  // долгий высокий пинг, отключения сети, смены скорости соединения

        public double PingAvg { get { return PingSent - PingLost > 0 ? PingSum / (PingSent - PingLost) : 0; } }
        public double PingLossPercent { get { return PingSent > 0 ? 100.0 * PingLost / PingSent : 0; } }
        public int Problems { get { return Outages + Lags + Disconnects + LinkChanges; } }
        public int RealOutages { get { return Outages + Disconnects; } }

        public static string KeyFor(NetInfo n)
        {
            if (n == null) return "";
            return !string.IsNullOrEmpty(n.AdapterGuid) ? "guid:" + n.AdapterGuid : ("name:" + (n.Name ?? ""));
        }

        public long GetLinkMaxFor(NetInfo n)
        {
            if (n == null) return 0;
            string key = KeyFor(n);
            long v;
            if (!string.IsNullOrEmpty(key) && LinkMaxByKey != null && LinkMaxByKey.TryGetValue(key, out v) && v > 0)
                return v;
            if (LinkMaxByKey != null && LinkMaxByKey.Count > 0)
                return 0;
            if (!string.IsNullOrEmpty(n.AdapterGuid))
            {
                if (!string.IsNullOrEmpty(AdapterGuid))
                    return string.Equals(AdapterGuid, n.AdapterGuid, StringComparison.OrdinalIgnoreCase) ? LinkMax : 0;
                return string.Equals(Adapter, n.Name, StringComparison.Ordinal) ? LinkMax : 0;
            }
            return string.Equals(Adapter, n.Name, StringComparison.Ordinal) ? LinkMax : 0;
        }

        public long GetWiredLinkMaxFor(NetInfo n)
        {
            if (n == null) return 0;
            string key = KeyFor(n);
            long v;
            if (!string.IsNullOrEmpty(key) && WiredMaxByKey != null && WiredMaxByKey.TryGetValue(key, out v) && v > 0)
                return v;
            if (WiredMaxByKey != null && WiredMaxByKey.Count > 0)
                return 0;
            if (!string.IsNullOrEmpty(n.AdapterGuid))
            {
                if (!string.IsNullOrEmpty(WiredAdapterGuid))
                    return string.Equals(WiredAdapterGuid, n.AdapterGuid, StringComparison.OrdinalIgnoreCase) ? WiredLinkMax : 0;
                if (!string.IsNullOrEmpty(AdapterGuid))
                    return string.Equals(AdapterGuid, n.AdapterGuid, StringComparison.OrdinalIgnoreCase) ? WiredLinkMax : 0;
                // Fallback на имя адаптера только для исторических записей без GUID
                if (string.Equals(Adapter, n.Name, StringComparison.Ordinal))
                {
                    if (WiredLinkMax > 0) return WiredLinkMax;
                    if (TransportKind == "wired" || (string.IsNullOrEmpty(TransportKind) && (n.TransportKind == NetTransportKind.WiredEthernet || n.TransportKind == NetTransportKind.Unknown) && LinkMax >= 100000000 && LinkMax != 425984000))
                        return LinkMax;
                }
                return 0;
            }
            if (string.Equals(Adapter, n.Name, StringComparison.Ordinal))
            {
                if (WiredLinkMax > 0) return WiredLinkMax;
                if (TransportKind == "wired" || (string.IsNullOrEmpty(TransportKind) && (n.TransportKind == NetTransportKind.WiredEthernet || n.TransportKind == NetTransportKind.Unknown) && LinkMax >= 100000000 && LinkMax != 425984000))
                    return LinkMax;
            }
            return 0;
        }

        public DayPeaks Clone()
        {
            var c = (DayPeaks)MemberwiseClone();
            c.LinkMaxByKey = LinkMaxByKey != null ? new Dictionary<string, long>(LinkMaxByKey, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            c.WiredMinByKey = WiredMinByKey != null ? new Dictionary<string, long>(WiredMinByKey, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            c.WiredMaxByKey = WiredMaxByKey != null ? new Dictionary<string, long>(WiredMaxByKey, StringComparer.OrdinalIgnoreCase) : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            return c;
        }
    }

    // Событие связи: смена скорости соединения, отключение сети, обрыв, высокий пинг, замер скорости.
    sealed class NetEvent
    {
        public DateTime Start, End;
        public string Kind;     // link, down, resume, internet, gateway, lag, adapter, speedtest
        public bool Bad;
        public string Text;
    }

    // Состояние связи для карточки.
    sealed class NetHealth
    {
        public string PingHost, Gateway;
        public double? PingMs, GatewayMs;   // последний ответ; null — не отвечает или пинг выключен
        public bool PingOn;
        public DateTime? PingMeasuredAtUtc, GatewayMeasuredAtUtc;
        public int ProbeIntervalMs;
        public DateTime? ObservationAtUtc;
        public DateTime WindowStartUtc, WindowEndUtc;
        public NetEvent Ongoing;            // идущий сейчас обрыв или высокий пинг
        public long LinkMaxSeen;            // самая высокая скорость соединения этого адаптера в журнале
        public long WiredLinkMaxSeen;       // самая высокая скорость проводного соединения этого адаптера
    }

    // Поминутная запись дня (график в журнале).
    sealed class DayDetail
    {
        public const int Minutes = 1440;
        public readonly double[] AvgDown = Nan(), AvgUp = Nan(), MaxDown = Nan(), MaxUp = Nan(), Ping = Nan(), PingMax = Nan(), GwPing = Nan();
        public readonly int[] Lost = new int[Minutes], GwLost = new int[Minutes];
        public readonly long[] Link = new long[Minutes];

        static double[] Nan()
        {
            var a = new double[Minutes];
            for (int i = 0; i < a.Length; i++) a[i] = double.NaN;
            return a;
        }
    }

    // Журнал сети в папке network-log рядом с exe:
    //   days.json        — итоги по дням (пики, трафик, пинг, число перебоев), 400 дней;
    //   yyyy-MM-dd.csv   — поминутно: средняя и пиковая скорость, скорость соединения, пинг и потери; 400 дней;
    //   events.csv       — события: смена скорости соединения, отключения, обрывы связи, высокий пинг, замеры скорости.
    // Пинг идёт в своём потоке раз в pingIntervalSec до основного шлюза (роутера) и до pingHost (интернет):
    // если не отвечает только интернет — сбой у провайдера, если и роутер — в домашней сети.
    sealed class NetJournal : IDisposable
    {
        const int KeepDays = 400;
        const double MinuteSeconds = 60;
        const int FailsForOutage = 3, SlowForLag = 3, NormalForLagClose = 3;
        const double LagMergeGapSeconds = 30.0;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string MinuteHeader = "time;avgDownBps;avgUpBps;maxDownBps;maxUpBps;linkBps;pingSent;pingLost;pingAvgMs;pingMaxMs;gwSent;gwLost;gwAvgMs";

        readonly string dir;
        readonly bool readOnly;
        readonly Config cfg;
        readonly object gate = new object();
        readonly List<DayPeaks> days = new List<DayPeaks>();   // от старых к новым
        readonly List<NetEvent> events = new List<NetEvent>();
        DayPeaks today;
        DateTime lastSave = DateTime.Now;
        bool dirty, peakChanged;

        // скользящая минута для «пика за минуту»
        readonly Queue<double[]> window = new Queue<double[]>();
        double winDown, winUp, winSec;

        // текущая минута для поминутной записи
        DateTime minuteStart;
        double mDown, mUp, mSec, mActiveSec, mMaxDown, mMaxUp, mPingSum, mPingMax, mGwSum;
        long mLink;
        int mSent, mLost, mGwSent, mGwLost;

        // адаптер и эпизоды
        string lastAdapter;
        string lastAdapterGuid;
        long lastLink;
        NetInfo lastNetInfo;
        bool wasDown;
        bool downAcrossSleep;
        DateTime downSince;
        DateTime resumeUntil = DateTime.MinValue;
        int fails, slow, lagOk;
        DateTime firstFail, firstSlow, lastLagEnd;
        DateTime lastTickAt;   // время последнего учтённого такта: до него шли наблюдения перед паузой
        NetEvent outage, lag;
        double lagMax;
        int outageGwFails, outageGwOk;
        double? lastPing, lastGw;
        DateTime lastPingAt, lastGwAt;

        // пинг
        readonly Pinger pinger;
        DateTime nextGatewayLookup = DateTime.MinValue;
        long lastSpeedtestSeq = SpeedtestRunner.CurrentActivitySeq;
        bool speedtestActiveInTick;
        DateTime lastSpeedtestTickAt = DateTime.MinValue;

        bool IsSpeedtestActiveOrQueued()
        {
            return speedtestActiveInTick
                || SpeedtestRunner.IsActive
                || SpeedtestRunner.HasPendingBoundary
                || SpeedtestRunner.CurrentActivitySeq != lastSpeedtestSeq;
        }

        bool IsProbeInSpeedtestWindow(Pinger.Result r)
        {
            return (r != null && r.DuringSpeedtest)
                || IsSpeedtestActiveOrQueued()
                || (r != null && lastSpeedtestTickAt != DateTime.MinValue && r.At <= lastSpeedtestTickAt);
        }

        // path — папка журнала; null — только в памяти. readOnly — читать, но не писать и не пинговать (--dump, --render).
        public NetJournal(string dir, bool readOnly, Config cfg)
        {
            this.dir = dir;
            this.readOnly = readOnly;
            this.cfg = cfg;
            LoadDays();
            LoadEvents();
            if (!readOnly && !string.IsNullOrEmpty(cfg.PingHost)) pinger = new Pinger(cfg.PingHost, cfg.PingIntervalSec);
        }

        public string Dir { get { return dir; } }

        // Активный адаптер и скорость его соединения (0 — сеть отключена или опроса ещё не было).
        public void Current(out string adapter, out long link)
        {
            lock (gate)
            {
                adapter = lastAdapter;
                link = wasDown ? 0 : lastLink;
            }
        }

        // Атомарный снимок состояния журнала под одним замком (для окна «Сеть по дням»).
        public void GetStateSnapshot(out List<DayPeaks> daysCopy, out string adapter, out long link, out NetInfo netInfo)
        {
            lock (gate)
            {
                daysCopy = new List<DayPeaks>(days.Count);
                for (int i = days.Count - 1; i >= 0; i--) daysCopy.Add(days[i].Clone());
                adapter = lastAdapter;
                link = wasDown ? 0 : lastLink;
                netInfo = lastNetInfo;
            }
        }

        // Записать результат встроенного замера скорости в сегодняшний день и журнал событий.
        public void RecordSpeedtest(double downBps, double upBps, double pingMs, double jitterMs, double usedMb, string connLabel, DateTime at)
        {
            if (downBps <= 0 && upBps <= 0) return;
            lock (gate)
            {
                var now = at != default(DateTime) ? at : DateTime.Now;
                if (today == null || today.Day != now.Date) NewDay(now);
                if (downBps > today.TestDown) today.TestDown = downBps;
                if (upBps > today.TestUp) today.TestUp = upBps;
                if (pingMs > 0 && (today.TestPingMs <= 0 || pingMs < today.TestPingMs)) today.TestPingMs = pingMs;
                today.TestAt = now;
                string text = "Замер скорости: ↓ " + Fmt.NetRate(downBps, cfg.NetworkBits)
                    + ", ↑ " + Fmt.NetRate(upBps, cfg.NetworkBits)
                    + ", пинг " + Fmt.Num(pingMs, 0) + Fmt.Nbsp + "мс"
                    + (jitterMs > 0 ? " (джиттер " + Fmt.Num(jitterMs, 1) + Fmt.Nbsp + "мс)" : "")
                    + (!string.IsNullOrEmpty(connLabel) ? " — " + connLabel : "")
                    + (usedMb > 0 ? " [" + Fmt.Num(usedMb, 1) + Fmt.Nbsp + "МБ]" : "");
                Add(new NetEvent
                {
                    Start = now,
                    End = now,
                    Kind = "speedtest",
                    Bad = false,
                    Text = text,
                });
                SaveDays(now);
            }
        }

        // Учесть такт опроса; возвращает копию сегодняшнего дня и состояние связи.
        public DayPeaks Update(NetInfo n, DateTime now, double seconds, out NetHealth health)
        {
            lock (gate)
            {
                long curSeq = SpeedtestRunner.CurrentActivitySeq;
                bool boundary = SpeedtestRunner.ConsumeBoundaryFlag();
                bool activeNow = SpeedtestRunner.IsActive;
                speedtestActiveInTick = activeNow || boundary || (curSeq != lastSpeedtestSeq);
                lastSpeedtestSeq = curSeq;
                if (speedtestActiveInTick)
                {
                    if (now > lastSpeedtestTickAt) lastSpeedtestTickAt = now;
                    if (lag == null) slow = 0;
                }
                try
                {
                    if (today == null || today.Day != now.Date) NewDay(now);
                    if (minuteStart == default(DateTime)) minuteStart = Minute(now);
                    else if (Minute(now) != minuteStart) FlushMinute(Minute(now));

                    if (seconds > 5)
                    {
                        // Проснулись после сна или долгой паузы: не считать переподключение адаптера за аварию
                        resumeUntil = now.AddSeconds(120);
                        if (wasDown) downAcrossSleep = true;
                        // Идущие обрыв и высокий пинг закрыть временем последнего наблюдения до паузы, а не терять.
                        CloseEpisodesAtPause(now);
                        fails = slow = lagOk = 0;
                        window.Clear();
                        winDown = winUp = winSec = 0;
                        if (pinger != null)
                        {
                            Pinger.Result drop;
                            while (pinger.Results.TryDequeue(out drop)) { }
                        }
                    }

                    Adapter(n, now);
                    if (n != null && seconds > 0)
                    {
                        Traffic(n, now, seconds);
                    }
                    else if (n == null && seconds > 0 && seconds <= 5)
                    {
                        // R05 (NET-07): учитывать бодрствующие секунды при отключённом адаптере в делителе минуты
                        mSec += seconds;
                        if (window.Count > 0)
                        {
                            window.Enqueue(new[] { 0.0, 0.0, seconds });
                            winSec += seconds;
                            while (window.Count > 1 && winSec - window.Peek()[2] >= MinuteSeconds - 0.5)
                            {
                                var old = window.Dequeue();
                                winDown -= old[0];
                                winUp -= old[1];
                                winSec -= old[2];
                            }
                        }
                    }
                    if (pinger != null) DrainPings(n);

                    double since = (now - lastSave).TotalSeconds;
                    if (dirty && (since >= 300 || (peakChanged && since >= 60))) SaveDays(now);
                    health = Health(n, now);
                    // Calendar boundaries are converted independently, preserving 23/25-hour DST days.
                    health.WindowStartUtc = DateTime.SpecifyKind(today.Day, DateTimeKind.Local).ToUniversalTime();
                    health.WindowEndUtc = DateTime.SpecifyKind(today.Day.AddDays(1), DateTimeKind.Local).ToUniversalTime();
                    health.ObservationAtUtc = now.ToUniversalTime();
                    return today.Clone();
                }
                finally
                {
                    if (now > lastTickAt) lastTickAt = now;
                    speedtestActiveInTick = false;
                }
            }
        }

        static DateTime Minute(DateTime t)
        {
            return new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0);
        }

        // ---------- адаптер: отключения и скорость соединения ----------

        void Adapter(NetInfo n, DateTime now)
        {
            lastNetInfo = n;
            if (n == null)
            {
                if (!wasDown && lastAdapter != null)
                {
                    wasDown = true;
                    downSince = now;
                    downAcrossSleep = now <= resumeUntil;
                    CloseEpisodesOnDown(now);
                }
                return;
            }
            if (wasDown)
            {
                wasDown = false;
                var dur = now - downSince;
                bool isResume = downAcrossSleep || now <= resumeUntil || downSince <= resumeUntil;
                downAcrossSleep = false;
                if (isResume)
                {
                    Add(new NetEvent
                    {
                        Start = downSince,
                        End = now,
                        Kind = "resume",
                        Bad = false,
                        Text = "После сна или паузы связь восстановилась (" + Fmt.Duration(dur) + ", " + (lastAdapter ?? n.Name) + ")",
                    });
                }
                else
                {
                    Add(new NetEvent
                    {
                        Start = downSince,
                        End = now,
                        Kind = "down",
                        Bad = true,
                        Text = "Сеть отключалась на " + Fmt.Duration(dur) + " (" + lastAdapter + ")",
                    });
                    var downDay = DayFor(downSince);
                    if (downDay != null) downDay.Disconnects++;
                }
            }
            bool samePhysicalAdapter = lastAdapter != null
                && n.Name == lastAdapter
                && (string.IsNullOrEmpty(lastAdapterGuid) || string.IsNullOrEmpty(n.AdapterGuid) || string.Equals(n.AdapterGuid, lastAdapterGuid, StringComparison.OrdinalIgnoreCase));

            if (lastAdapter != null && !samePhysicalAdapter)
            {
                Add(new NetEvent
                {
                    Start = now,
                    End = now,
                    Kind = "adapter",
                    Bad = false,
                    Text = "Сеть идёт через «" + n.Name + "» вместо «" + lastAdapter + "»",
                });
            }
            else if (samePhysicalAdapter && lastLink > 0 && n.LinkBps > 0 && n.LinkBps != lastLink)
            {
                bool isWired = n.TransportKind == NetTransportKind.WiredEthernet || n.TransportKind == NetTransportKind.Unknown;
                bool worse = isWired && n.LinkBps < lastLink;
                if (isWired)
                {
                    Add(new NetEvent
                    {
                        Start = now,
                        End = now,
                        Kind = "link",
                        Bad = worse,
                        Text = "Скорость соединения " + Fmt.LinkSpeed(lastLink) + " → " + Fmt.LinkSpeed(n.LinkBps) + " (" + n.Name + ")"
                            + (worse ? ": адаптер договорился о меньшей скорости — кабель, разъём или порт роутера" : ""),
                    });
                    var linkDay = DayFor(now);
                    if (linkDay != null) linkDay.LinkChanges++;
                }
            }
            if (!samePhysicalAdapter) nextGatewayLookup = DateTime.MinValue;
            lastAdapter = n.Name;
            if (!string.IsNullOrEmpty(n.AdapterGuid)) lastAdapterGuid = n.AdapterGuid;
            if (n.LinkBps > 0) lastLink = n.LinkBps;
            if (pinger != null && now >= nextGatewayLookup)
            {
                pinger.Gateway = FindGateway(n.Name);
                nextGatewayLookup = now.AddSeconds(30);
            }
        }

        static string FindGateway(string alias)
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.Name != alias) continue;
                    foreach (var g in ni.GetIPProperties().GatewayAddresses)
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)) return g.Address.ToString();
                }
            }
            catch (NetworkInformationException)
            {
            }
            return null;
        }

        // ---------- скорость и трафик ----------

        void Traffic(NetInfo n, DateTime now, double seconds)
        {
            var d = today;
            bool activeTest = IsSpeedtestActiveOrQueued();
            if (!activeTest)
            {
                if (n.DownBps > d.Down)
                {
                    d.Down = n.DownBps;
                    d.DownAt = now;
                    if (n.LinkBps > 0 && n.DownBps >= d.Up) d.PeakChannelBps = n.LinkBps;
                    peakChanged = true;
                }
                if (n.UpBps > d.Up)
                {
                    d.Up = n.UpBps;
                    d.UpAt = now;
                    if (n.LinkBps > 0 && n.UpBps > d.Down) d.PeakChannelBps = n.LinkBps;
                    peakChanged = true;
                }
            }
            if (d.PeakChannelBps <= 0 && n.LinkBps > 0) d.PeakChannelBps = n.LinkBps;

            string key = DayPeaks.KeyFor(n);
            if (n.LinkBps > 0)
            {
                if (d.LinkMin == 0 || n.LinkBps < d.LinkMin) d.LinkMin = n.LinkBps;
                if (n.LinkBps > d.LinkMax) d.LinkMax = n.LinkBps;
                if (!string.IsNullOrEmpty(key))
                {
                    long prevMax;
                    if (!d.LinkMaxByKey.TryGetValue(key, out prevMax) || n.LinkBps > prevMax)
                        d.LinkMaxByKey[key] = n.LinkBps;
                }
                if (n.TransportKind == NetTransportKind.WiredEthernet)
                {
                    bool switchedWiredGuid = !string.IsNullOrEmpty(n.AdapterGuid)
                        && !string.IsNullOrEmpty(d.WiredAdapterGuid)
                        && !string.Equals(d.WiredAdapterGuid, n.AdapterGuid, StringComparison.OrdinalIgnoreCase);

                    if (!string.IsNullOrEmpty(key))
                    {
                        long wMin, wMax;
                        if (!d.WiredMinByKey.TryGetValue(key, out wMin) || wMin == 0 || n.LinkBps < wMin)
                            wMin = n.LinkBps;
                        if (!d.WiredMaxByKey.TryGetValue(key, out wMax) || n.LinkBps > wMax)
                            wMax = n.LinkBps;
                        d.WiredMinByKey[key] = wMin;
                        d.WiredMaxByKey[key] = wMax;
                        d.WiredLinkMin = wMin;
                        d.WiredLinkMax = wMax;
                    }
                    else if (switchedWiredGuid)
                    {
                        d.WiredLinkMin = n.LinkBps;
                        d.WiredLinkMax = n.LinkBps;
                    }
                    else
                    {
                        if (d.WiredLinkMin == 0 || n.LinkBps < d.WiredLinkMin) d.WiredLinkMin = n.LinkBps;
                        if (n.LinkBps > d.WiredLinkMax) d.WiredLinkMax = n.LinkBps;
                    }
                    if (!string.IsNullOrEmpty(n.AdapterGuid))
                        d.WiredAdapterGuid = n.AdapterGuid;
                }
            }
            d.Adapter = n.Name;
            if (!string.IsNullOrEmpty(n.AdapterGuid)) d.AdapterGuid = n.AdapterGuid;
            string tk = NetTransportClassifier.ToCode(n.TransportKind);
            if (!string.IsNullOrEmpty(tk)) d.TransportKind = tk;
            if (!string.IsNullOrEmpty(n.IspName))
            {
                d.Isp = n.IspName;
                d.IspRouteSignature = n.RouteSignature ?? "";
            }
            dirty = true;
            if (seconds > 5)
            {
                // сон или долгая пауза: скорость за этот промежуток — среднее, в пики и минуту не идёт
                window.Clear();
                winDown = winUp = winSec = 0;
                return;
            }
            d.BytesDown += n.DownBps * seconds;
            d.BytesUp += n.UpBps * seconds;
            d.Seconds += seconds;

            mSec += seconds;
            mActiveSec += seconds;
            if (n.LinkBps > 0) mLink = mLink == 0 ? n.LinkBps : Math.Min(mLink, n.LinkBps);

            // R04: трафик во время активного замера Speedtest не попадает в органические минутные и секундные пики
            if (!activeTest)
            {
                mDown += n.DownBps * seconds;
                mUp += n.UpBps * seconds;
                mMaxDown = Math.Max(mMaxDown, n.DownBps);
                mMaxUp = Math.Max(mMaxUp, n.UpBps);

                // средняя за последние 60 с
                window.Enqueue(new[] { n.DownBps * seconds, n.UpBps * seconds, seconds });
                winDown += n.DownBps * seconds;
                winUp += n.UpBps * seconds;
                winSec += seconds;
                while (window.Count > 1 && winSec - window.Peek()[2] >= MinuteSeconds - 0.5)
                {
                    var old = window.Dequeue();
                    winDown -= old[0];
                    winUp -= old[1];
                    winSec -= old[2];
                }
                if (winSec < MinuteSeconds - 1.5) return;   // минута ещё не набралась
                double down = winDown / winSec, up = winUp / winSec;
                if (down > d.MinuteDown) { d.MinuteDown = down; d.MinuteDownAt = now; peakChanged = true; }
                if (up > d.MinuteUp) { d.MinuteUp = up; d.MinuteUpAt = now; peakChanged = true; }
            }
        }

        // ---------- пинг: обрывы и высокий пинг ----------

        void DrainPings(NetInfo n)
        {
            Pinger.Result r;
            while (pinger.Results.TryDequeue(out r)) ApplyProbe(n, r);
        }

        internal void ApplyProbe(NetInfo n, Pinger.Result r)
        {
            if (r == null || n == null || wasDown) return;   // сеть отключена — это уже событие «отключение»
            // A queued previous-day response can still be a fresh RTT at midnight, but it is not
            // an observation in the new day's counters. Keep its original time and skip only its counts.
            if (r.At.Date != today.Day)
            {
                if (r.Gateway) { lastGw = r.Ms >= 0 ? (double?)r.Ms : null; if (r.Ms >= 0) lastGwAt = r.At; }
                else { lastPing = r.Ms >= 0 ? (double?)r.Ms : null; if (r.Ms >= 0) lastPingAt = r.At; }
                return;
            }
            if (r.At <= resumeUntil) return;
            if (r.Gateway)
            {
                mGwSent++;
                today.GwSent++;
                if (r.Ms < 0) { mGwLost++; today.GwLost++; lastGw = null; }
                else { mGwSum += r.Ms; lastGw = r.Ms; lastGwAt = r.At; }
                if (outage != null) { if (r.Ms < 0) outageGwFails++; else outageGwOk++; }
                return;
            }
            mSent++;
            today.PingSent++;
            dirty = true;
            if (r.Ms < 0)
            {
                mLost++;
                today.PingLost++;
                lastPing = null;
                slow = 0;
                if (fails++ == 0) firstFail = r.At;
                if (fails >= FailsForOutage && outage == null)
                {
                    outage = new NetEvent { Start = firstFail, Kind = "internet", Bad = true };
                    outageGwFails = outageGwOk = 0;
                    if (lag != null)
                    {
                        // Если до обрыва уже успел прийти нормальный ответ — завершить прошлый эпизод лага;
                        // если же высокие пинги сразу перешли в потерю пакетов — поглотить лаг обрывом.
                        if (lagOk > 0) CloseLag(lastLagEnd != default(DateTime) ? lastLagEnd : firstFail);
                        else { lag = null; lagMax = 0; lagOk = 0; }
                    }
                }
                return;
            }
            lastPing = r.Ms;
            lastPingAt = r.At;
            mPingSum += r.Ms;
            mPingMax = Math.Max(mPingMax, r.Ms);
            today.PingSum += r.Ms;
            today.PingMax = Math.Max(today.PingMax, r.Ms);
            fails = 0;
            if (outage != null) CloseOutage(r.At);
            if (r.Ms > cfg.PingWarnMs)
            {
                lagOk = 0;
                if (!IsProbeInSpeedtestWindow(r))
                {
                    if (slow++ == 0) firstSlow = r.At;
                    if (slow >= SlowForLag && lag == null)
                    {
                        if (!TryReopenRecentLag(firstSlow))
                        {
                            lag = new NetEvent { Start = firstSlow, Kind = "lag", Bad = true };
                            lagMax = 0;
                        }
                    }
                    if (lag != null)
                    {
                        lagMax = Math.Max(lagMax, r.Ms);
                        lastLagEnd = r.At;
                    }
                }
                else if (lag == null)
                {
                    slow = 0;
                }
            }
            else
            {
                slow = 0;
                if (lag != null)
                {
                    if (r.Ms <= cfg.PingWarnMs * 0.9)
                    {
                        if (lagOk == 0) lastLagEnd = r.At;
                        lagOk++;
                        if (lagOk >= NormalForLagClose) CloseLag(lastLagEnd);
                    }
                    else
                    {
                        lagOk = 0;
                        lastLagEnd = r.At;
                    }
                }
            }
        }

        DayPeaks DayFor(DateTime eventStart)
        {
            DateTime d = eventStart.Date;
            if (today != null && today.Day == d) return today;
            for (int i = days.Count - 1; i >= 0; i--)
                if (days[i].Day == d) return days[i];
            return today;
        }

        // Если новый всплеск пинга начался менее чем через 30 с после закрытия предыдущего — склеить их в один эпизод
        // (но не через промежуточные события internet, gateway, down или resume).
        bool TryReopenRecentLag(DateTime newStart)
        {
            if (outage != null || wasDown) return false;
            for (int i = events.Count - 1; i >= 0; i--)
            {
                var prev = events[i];
                if (prev.Start.Date != newStart.Date) break;
                if (prev.Kind == "internet" || prev.Kind == "gateway" || prev.Kind == "down" || prev.Kind == "resume")
                    return false;
                if (prev.Kind != "lag") continue;
                if ((newStart - prev.End).TotalSeconds <= LagMergeGapSeconds)
                {
                    for (int j = i + 1; j < events.Count; j++)
                    {
                        var b = events[j];
                        if ((b.Kind == "internet" || b.Kind == "gateway" || b.Kind == "down" || b.Kind == "resume")
                            && b.End >= prev.Start && b.Start <= newStart)
                            return false;
                    }
                    events.RemoveAt(i);
                    var d = DayFor(prev.Start);
                    if (d != null && d.Lags > 0) d.Lags--;
                    lag = prev;
                    RewriteEventsFile();
                    return true;
                }
                break;
            }
            return false;
        }

        void CloseOutage(DateTime end)
        {
            var e = outage;
            outage = null;
            e.End = end;
            bool local = outageGwFails > outageGwOk;
            e.Kind = local ? "gateway" : "internet";
            string gw = pinger != null ? pinger.Gateway : null;
            e.Text = local
                ? "Нет связи с роутером " + Fmt.Duration(e.End - e.Start) + (gw != null ? " (" + gw + " не отвечал)" : "") + " — сбой в домашней сети"
                : "Нет интернета " + Fmt.Duration(e.End - e.Start) + " (" + cfg.PingHost + " не отвечал" + (gw != null ? ", роутер отвечал" : "") + ") — сбой у провайдера или роутера";
            Add(e);
            var d = DayFor(e.Start);
            if (d != null)
            {
                d.Outages++;
                d.OutageSeconds += (e.End - e.Start).TotalSeconds;
            }
        }

        void CloseLag(DateTime end)
        {
            var e = lag;
            lag = null;
            lagOk = 0;
            e.End = end >= e.Start ? end : e.Start;
            e.Text = "Высокий пинг до " + lagMax.ToString("0", Inv) + Fmt.Nbsp + "мс " + Fmt.Duration(e.End - e.Start) + " (порог " + cfg.PingWarnMs + Fmt.Nbsp + "мс)";
            Add(e);
            var d = DayFor(e.Start);
            if (d != null) d.Lags++;
        }

        void CloseEpisodesOnDown(DateTime now)
        {
            if (outage != null) CloseOutage(now);
            if (lag != null)
            {
                if (lagOk > 0) CloseLag(lastLagEnd != default(DateTime) ? lastLagEnd : now);
                else { lag = null; lagMax = 0; lagOk = 0; }
            }
            fails = slow = lagOk = 0;
        }

        // Пауза опроса (сон, долгая задержка): эпизоды заканчиваются на последнем наблюдении до паузы.
        void CloseEpisodesAtPause(DateTime now)
        {
            DateTime last = lastTickAt != default(DateTime) && lastTickAt < now ? lastTickAt : now;
            if (outage != null) CloseOutage(last >= outage.Start ? last : outage.Start);
            if (lag != null)
            {
                DateTime end = lastLagEnd != default(DateTime) && lastLagEnd >= lag.Start ? lastLagEnd : last;
                CloseLag(end);
            }
            lag = null;
            lagMax = 0;
            lagOk = 0;
        }

        void CloseEpisodes(DateTime now)
        {
            if (outage != null) CloseOutage(now);
            if (lag != null) CloseLag(lastLagEnd != default(DateTime) && lastLagEnd >= lag.Start ? lastLagEnd : now);
            fails = slow = lagOk = 0;
        }

        NetHealth Health(NetInfo n, DateTime now)
        {
            var h = new NetHealth { PingOn = pinger != null, PingHost = cfg.PingHost };
            h.ProbeIntervalMs = cfg.PingIntervalSec * 1000;
            if (pinger != null)
            {
                h.Gateway = pinger.Gateway;
                double stale = Math.Max(5, cfg.PingIntervalSec * 3);
                if (lastPing.HasValue && (now - lastPingAt).TotalSeconds < stale) h.PingMs = lastPing;
                if (lastGw.HasValue && (now - lastGwAt).TotalSeconds < stale) h.GatewayMs = lastGw;
                if (h.PingMs.HasValue) h.PingMeasuredAtUtc = lastPingAt.ToUniversalTime();
                if (h.GatewayMs.HasValue) h.GatewayMeasuredAtUtc = lastGwAt.ToUniversalTime();
            }
            if (outage != null) h.Ongoing = new NetEvent { Start = outage.Start, Kind = "internet", Bad = true, Text = "Нет связи с интернетом " + Fmt.Duration(now - outage.Start) };
            else if (lag != null) h.Ongoing = new NetEvent { Start = lag.Start, Kind = "lag", Bad = true, Text = "Высокий пинг " + Fmt.Duration(now - lag.Start) };
            if (n != null)
            {
                foreach (var d in days)
                {
                    long lMax = d.GetLinkMaxFor(n);
                    if (lMax > h.LinkMaxSeen) h.LinkMaxSeen = lMax;
                    long wMax = d.GetWiredLinkMaxFor(n);
                    if (wMax > h.WiredLinkMaxSeen) h.WiredLinkMaxSeen = wMax;
                }
            }
            return h;
        }

        // ---------- поминутная запись ----------

        void FlushMinute(DateTime next)
        {
            if (mSec > 0 || mSent > 0 || mGwSent > 0)
            {
                double avgDown = mSec > 0 ? mDown / mSec : 0;
                double avgUp = mSec > 0 ? mUp / mSec : 0;
                if (mSec >= 30.0 && today != null && today.Day == minuteStart.Date && !IsSpeedtestActiveOrQueued())
                {
                    if (avgDown > today.MinuteDown) { today.MinuteDown = avgDown; today.MinuteDownAt = next; peakChanged = dirty = true; }
                    if (avgUp > today.MinuteUp) { today.MinuteUp = avgUp; today.MinuteUpAt = next; peakChanged = dirty = true; }
                }
                var sb = new StringBuilder();
                sb.Append(minuteStart.ToString("HH:mm", Inv)).Append(';')
                  .Append(R(avgDown)).Append(';').Append(R(avgUp)).Append(';')
                  .Append(R(mMaxDown)).Append(';').Append(R(mMaxUp)).Append(';').Append(mLink).Append(';')
                  .Append(mSent).Append(';').Append(mLost).Append(';')
                  .Append(mSent - mLost > 0 ? (mPingSum / (mSent - mLost)).ToString("0.0", Inv) : "").Append(';')
                  .Append(mSent - mLost > 0 ? mPingMax.ToString("0", Inv) : "").Append(';')
                  .Append(mGwSent).Append(';').Append(mGwLost).Append(';')
                  .Append(mGwSent - mGwLost > 0 ? (mGwSum / (mGwSent - mGwLost)).ToString("0.0", Inv) : "");
                AppendLine(Path.Combine(dir ?? "", minuteStart.ToString("yyyy-MM-dd", Inv) + ".csv"), sb.ToString(), MinuteHeader);
            }
            minuteStart = next;
            mDown = mUp = mSec = mActiveSec = mMaxDown = mMaxUp = mPingSum = mPingMax = mGwSum = 0;
            mLink = 0;
            mSent = mLost = mGwSent = mGwLost = 0;
        }

        static string R(double v)
        {
            return Math.Round(v).ToString("0", Inv);
        }

        void AppendLine(string path, string line, string header)
        {
            if (readOnly || string.IsNullOrEmpty(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                bool fresh = !File.Exists(path);
                File.AppendAllText(path, (fresh && header != null ? header + "\r\n" : "") + line + "\r\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.Write("network-log: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Поминутные данные дня для графика (из файла; сегодняшняя неполная минута не входит).
        public DayDetail ReadDay(DateTime day)
        {
            var res = new DayDetail();
            string path = Path.Combine(dir ?? "", day.ToString("yyyy-MM-dd", Inv) + ".csv");
            if (string.IsNullOrEmpty(dir) || !File.Exists(path)) return res;
            try
            {
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var f = line.Split(';');
                    TimeSpan t;
                    if (f.Length < 13 || !TimeSpan.TryParseExact(f[0], @"hh\:mm", Inv, out t)) continue;
                    int i = (int)t.TotalMinutes;
                    if (i < 0 || i >= DayDetail.Minutes) continue;
                    res.AvgDown[i] = D(f[1]);
                    res.AvgUp[i] = D(f[2]);
                    res.MaxDown[i] = D(f[3]);
                    res.MaxUp[i] = D(f[4]);
                    long link;
                    long.TryParse(f[5], NumberStyles.Integer, Inv, out link);
                    res.Link[i] = link;
                    int lost;
                    int.TryParse(f[7], NumberStyles.Integer, Inv, out lost);
                    res.Lost[i] = lost;
                    res.Ping[i] = D(f[8]);
                    res.PingMax[i] = D(f[9]);
                    int.TryParse(f[11], NumberStyles.Integer, Inv, out lost);
                    res.GwLost[i] = lost;
                    res.GwPing[i] = D(f[12]);
                }
            }
            catch (Exception ex)
            {
                Log.Write("network-log: " + ex.Message);
            }
            return res;
        }

        static double D(string s)
        {
            double v;
            return double.TryParse(s, NumberStyles.Float, Inv, out v) ? v : double.NaN;
        }

        // ---------- события ----------

        static string FormatEventCsvLine(NetEvent e)
        {
            return e.Start.ToString("yyyy-MM-dd HH:mm:ss", Inv) + ";"
                + e.End.ToString("yyyy-MM-dd HH:mm:ss", Inv) + ";"
                + e.Kind + ";"
                + (e.Bad ? 1 : 0) + ";"
                + (e.Text ?? "").Replace(';', ',').Replace('\n', ' ');
        }

        void Add(NetEvent e)
        {
            events.Add(e);
            AppendLine(Path.Combine(dir ?? "", "events.csv"), FormatEventCsvLine(e), "start;end;kind;bad;text");
            dirty = peakChanged = true;
        }

        void RewriteEventsFile()
        {
            if (readOnly || string.IsNullOrEmpty(dir)) return;
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "events.csv"), tmp = path + ".tmp";
                var sb = new StringBuilder();
                sb.Append("start;end;kind;bad;text\r\n");
                for (int i = 0; i < events.Count; i++)
                    sb.Append(FormatEventCsvLine(events[i])).Append("\r\n");
                File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Log.Write("events.csv: " + ex.Message);
            }
        }

        void LoadEvents()
        {
            string path = Path.Combine(dir ?? "", "events.csv");
            if (string.IsNullOrEmpty(dir) || !File.Exists(path)) return;
            try
            {
                DateTime from = DateTime.Today.AddDays(-KeepDays);
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var f = line.Split(new[] { ';' }, 5);
                    DateTime s, e;
                    if (f.Length < 5 || !DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out s)
                        || !DateTime.TryParseExact(f[1], "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out e) || s < from) continue;
                    events.Add(new NetEvent { Start = s, End = e, Kind = f[2], Bad = f[3] == "1", Text = f[4] });
                }
            }
            catch (Exception ex)
            {
                Log.Write("events.csv не прочитан: " + ex.Message);
            }
        }

        // События дня (или все, если day = null), от новых к старым; идущий сейчас эпизод — первым.
        public List<NetEvent> Events(DateTime? day)
        {
            lock (gate)
            {
                var res = new List<NetEvent>();
                var now = DateTime.Now;
                if (outage != null && (day == null || outage.Start.Date == day.Value)) res.Add(new NetEvent { Start = outage.Start, End = now, Kind = "internet", Bad = true, Text = "Сейчас: нет связи с интернетом " + Fmt.Duration(now - outage.Start) });
                if (lag != null && (day == null || lag.Start.Date == day.Value)) res.Add(new NetEvent { Start = lag.Start, End = now, Kind = "lag", Bad = true, Text = "Сейчас: высокий пинг " + Fmt.Duration(now - lag.Start) });
                for (int i = events.Count - 1; i >= 0; i--)
                    if (day == null || events[i].Start.Date == day.Value) res.Add(events[i]);
                return res;
            }
        }

        // ---------- итоги по дням ----------

        void NewDay(DateTime now)
        {
            if (today != null)
            {
                if (minuteStart != default(DateTime)) FlushMinute(Minute(now));
                if (dirty) SaveDays(now);
            }
            var last = days.Count > 0 ? days[days.Count - 1] : null;
            if (last != null && last.Day == now.Date) today = last;
            else
            {
                today = new DayPeaks { Day = now.Date };
                days.Add(today);
                while (days.Count > KeepDays) days.RemoveAt(0);
                if (!readOnly) Prune(now.Date);
            }
        }

        // Поминутные файлы старше 400 дней удаляются.
        void Prune(DateTime todayDate)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try
            {
                foreach (var f in Directory.GetFiles(dir, "????-??-??.csv"))
                {
                    DateTime d;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(f), "yyyy-MM-dd", Inv, DateTimeStyles.None, out d) && d < todayDate.AddDays(-KeepDays))
                        File.Delete(f);
                }
            }
            catch (Exception ex)
            {
                Log.Write("network-log: " + ex.Message);
            }
        }

        // Копии дней, от новых к старым.
        public List<DayPeaks> Snapshot()
        {
            lock (gate)
            {
                var res = new List<DayPeaks>(days.Count);
                for (int i = days.Count - 1; i >= 0; i--) res.Add(days[i].Clone());
                return res;
            }
        }

        void SaveDays(DateTime now)
        {
            lastSave = now;
            dirty = peakChanged = false;
            if (readOnly || string.IsNullOrEmpty(dir)) return;
            var list = new List<object>();
            foreach (var d in days)
            {
                var o = new Dictionary<string, object>();
                o["day"] = d.Day.ToString("yyyy-MM-dd", Inv);
                o["downBps"] = Math.Round(d.Down);
                o["downAt"] = Time(d.DownAt, d.Down);
                o["upBps"] = Math.Round(d.Up);
                o["upAt"] = Time(d.UpAt, d.Up);
                o["minuteDownBps"] = Math.Round(d.MinuteDown);
                o["minuteDownAt"] = Time(d.MinuteDownAt, d.MinuteDown);
                o["minuteUpBps"] = Math.Round(d.MinuteUp);
                o["minuteUpAt"] = Time(d.MinuteUpAt, d.MinuteUp);
                o["bytesDown"] = Math.Round(d.BytesDown);
                o["bytesUp"] = Math.Round(d.BytesUp);
                o["seconds"] = Math.Round(d.Seconds);
                o["linkMinBps"] = d.LinkMin;
                o["linkMaxBps"] = d.LinkMax;
                o["adapter"] = d.Adapter;
                if (!string.IsNullOrEmpty(d.AdapterGuid)) o["adapterGuid"] = d.AdapterGuid;
                if (!string.IsNullOrEmpty(d.TransportKind)) o["transportKind"] = d.TransportKind;
                if (!string.IsNullOrEmpty(d.Isp)) o["isp"] = d.Isp;
                if (!string.IsNullOrEmpty(d.IspRouteSignature)) o["ispRouteSignature"] = d.IspRouteSignature;
                if (d.PeakChannelBps > 0) o["peakChannelBps"] = d.PeakChannelBps;
                if (d.WiredLinkMin > 0) o["wiredLinkMinBps"] = d.WiredLinkMin;
                if (d.WiredLinkMax > 0) o["wiredLinkMaxBps"] = d.WiredLinkMax;
                if (!string.IsNullOrEmpty(d.WiredAdapterGuid)) o["wiredAdapterGuid"] = d.WiredAdapterGuid;
                if (d.LinkMaxByKey != null && d.LinkMaxByKey.Count > 0) o["linkMaxByKey"] = ToJsonDict(d.LinkMaxByKey);
                if (d.WiredMinByKey != null && d.WiredMinByKey.Count > 0) o["wiredMinByKey"] = ToJsonDict(d.WiredMinByKey);
                if (d.WiredMaxByKey != null && d.WiredMaxByKey.Count > 0) o["wiredMaxByKey"] = ToJsonDict(d.WiredMaxByKey);
                if (d.TestDown > 0 || d.TestUp > 0)
                {
                    o["testDownBps"] = Math.Round(d.TestDown);
                    o["testUpBps"] = Math.Round(d.TestUp);
                    o["testPingMs"] = Math.Round(d.TestPingMs, 1);
                    o["testAt"] = Time(d.TestAt, d.TestDown + d.TestUp);
                }
                o["pingSent"] = d.PingSent;
                o["pingLost"] = d.PingLost;
                o["pingSumMs"] = Math.Round(d.PingSum);
                o["pingMaxMs"] = Math.Round(d.PingMax);
                o["gwSent"] = d.GwSent;
                o["gwLost"] = d.GwLost;
                o["outages"] = d.Outages;
                o["outageSeconds"] = Math.Round(d.OutageSeconds);
                o["lags"] = d.Lags;
                o["disconnects"] = d.Disconnects;
                o["linkChanges"] = d.LinkChanges;
                list.Add(o);
            }
            var root = new Dictionary<string, object>();
            root["_help"] = "Итоги сети по дням (виджет «Системные ресурсы»): пики за секунду и за минуту (байт/с), трафик (байт), скорость соединения (бит/с), пинг (мс) и перебои.";
            root["days"] = list;
            try
            {
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "days.json"), tmp = path + ".tmp";
                File.WriteAllText(tmp, Json.Serialize(root, true), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                Log.Write("days.json: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        static string Time(DateTime t, double value)
        {
            return value > 0 ? t.ToString("HH:mm:ss", Inv) : null;
        }

        void LoadDays()
        {
            string path = Path.Combine(dir ?? "", "days.json");
            if (string.IsNullOrEmpty(dir) || !File.Exists(path)) return;
            try
            {
                var arr = Json.Arr(Json.Get(Json.TryParse(File.ReadAllText(path, Encoding.UTF8)), "days"));
                if (arr == null) return;
                foreach (var item in arr)
                {
                    DateTime day;
                    if (!DateTime.TryParseExact(Json.Str(Json.Get(item, "day")) ?? "", "yyyy-MM-dd", Inv, DateTimeStyles.None, out day)) continue;
                    var d = new DayPeaks { Day = day.Date };
                    d.Down = Num(item, "downBps");
                    d.DownAt = At(day, item, "downAt");
                    d.Up = Num(item, "upBps");
                    d.UpAt = At(day, item, "upAt");
                    d.MinuteDown = Num(item, "minuteDownBps");
                    d.MinuteDownAt = At(day, item, "minuteDownAt");
                    d.MinuteUp = Num(item, "minuteUpBps");
                    d.MinuteUpAt = At(day, item, "minuteUpAt");
                    d.BytesDown = Num(item, "bytesDown");
                    d.BytesUp = Num(item, "bytesUp");
                    d.Seconds = Num(item, "seconds");
                    d.LinkMin = (long)Num(item, "linkMinBps");
                    d.LinkMax = (long)Num(item, "linkMaxBps");
                    d.Adapter = Json.Str(Json.Get(item, "adapter"));
                    d.AdapterGuid = Json.Str(Json.Get(item, "adapterGuid")) ?? "";
                    d.TransportKind = Json.Str(Json.Get(item, "transportKind")) ?? "";
                    d.Isp = Json.Str(Json.Get(item, "isp")) ?? "";
                    d.IspRouteSignature = Json.Str(Json.Get(item, "ispRouteSignature")) ?? "";
                    d.PeakChannelBps = (long)Num(item, "peakChannelBps");
                    d.WiredLinkMin = (long)Num(item, "wiredLinkMinBps");
                    d.WiredLinkMax = (long)Num(item, "wiredLinkMaxBps");
                    d.WiredAdapterGuid = Json.Str(Json.Get(item, "wiredAdapterGuid")) ?? "";
                    LoadLongDict(item, "linkMaxByKey", d.LinkMaxByKey);
                    LoadLongDict(item, "wiredMinByKey", d.WiredMinByKey);
                    LoadLongDict(item, "wiredMaxByKey", d.WiredMaxByKey);
                    d.TestDown = Num(item, "testDownBps");
                    d.TestUp = Num(item, "testUpBps");
                    d.TestPingMs = Num(item, "testPingMs");
                    d.TestAt = At(day, item, "testAt");

                    // Обратная совместимость для исторических записей без новых полей
                    if (string.IsNullOrEmpty(d.TransportKind))
                    {
                        if (d.LinkMax == 425984000L || d.LinkMin == 425984000L)
                            d.TransportKind = "usb";
                        else if (d.Adapter != null && d.Adapter.StartsWith("Ethernet", StringComparison.OrdinalIgnoreCase) && d.LinkMax >= 100000000L)
                            d.TransportKind = "wired";
                    }
                    if (d.WiredLinkMax <= 0 && d.TransportKind == "wired")
                    {
                        d.WiredLinkMin = d.LinkMin;
                        d.WiredLinkMax = d.LinkMax;
                    }
                    if (d.PeakChannelBps <= 0 && d.LinkMax > 0)
                    {
                        double peakBits = Math.Max(d.Down, d.Up) * 8.0;
                        if (peakBits > d.LinkMax * 1.05 && peakBits <= 1000000000.0)
                            d.PeakChannelBps = 1000000000L;
                        else
                            d.PeakChannelBps = d.LinkMax;
                    }

                    d.PingSent = (int)Num(item, "pingSent");
                    d.PingLost = (int)Num(item, "pingLost");
                    d.PingSum = Num(item, "pingSumMs");
                    d.PingMax = Num(item, "pingMaxMs");
                    d.GwSent = (int)Num(item, "gwSent");
                    d.GwLost = (int)Num(item, "gwLost");
                    d.Outages = (int)Num(item, "outages");
                    d.OutageSeconds = Num(item, "outageSeconds");
                    d.Lags = (int)Num(item, "lags");
                    d.Disconnects = (int)Num(item, "disconnects");
                    d.LinkChanges = (int)Num(item, "linkChanges");
                    days.Add(d);
                }
                days.Sort((a, b) => a.Day.CompareTo(b.Day));
            }
            catch (Exception ex)
            {
                Log.Write("days.json не прочитан: " + ex.Message);
            }
        }

        static Dictionary<string, object> ToJsonDict(Dictionary<string, long> map)
        {
            var res = new Dictionary<string, object>(StringComparer.Ordinal);
            var keys = new List<string>(map.Keys);
            keys.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var k in keys)
                if (!string.IsNullOrEmpty(k) && map[k] > 0)
                    res[k] = map[k];
            return res;
        }

        static void LoadLongDict(object item, string key, Dictionary<string, long> target)
        {
            var obj = Json.Obj(Json.Get(item, key));
            if (obj == null) return;
            foreach (var kv in obj)
            {
                var num = Json.Num(kv.Value);
                if (!string.IsNullOrEmpty(kv.Key) && num.HasValue && num.Value > 0)
                    target[kv.Key] = (long)num.Value;
            }
        }

        static double Num(object item, string key)
        {
            var v = Json.Num(Json.Get(item, key));
            return v.HasValue && v.Value > 0 ? v.Value : 0;
        }

        static DateTime At(DateTime day, object item, string key)
        {
            TimeSpan t;
            string s = Json.Str(Json.Get(item, key));
            return s != null && TimeSpan.TryParseExact(s, @"hh\:mm\:ss", Inv, out t) ? day.Date + t : day.Date;
        }

        // Сброс итогов дня на диск без остановки журнала (завершение сеанса может быть отменено): эпизоды не закрываются.
        public void Flush()
        {
            lock (gate)
            {
                if (readOnly) return;
                SaveDays(DateTime.Now);
            }
        }

        // Выход: дописать текущую минуту, закрыть идущие эпизоды, сохранить итоги.
        public void Dispose()
        {
            if (pinger != null) pinger.Dispose();
            lock (gate)
            {
                if (readOnly) return;
                var now = DateTime.Now;
                if (outage != null || lag != null) CloseEpisodes(now);
                if (minuteStart != default(DateTime)) FlushMinute(Minute(now));
                SaveDays(now);
            }
        }
    }

    // Пинг в своём потоке: роутер (основной шлюз) и узел в интернете. Результаты забирает журнал в потоке опроса.
    sealed class Pinger : IDisposable
    {
        public sealed class Result
        {
            public DateTime At;
            public bool Gateway;
            public double Ms;   // -1 — нет ответа
            public bool DuringSpeedtest;

            public Result()
            {
                DuringSpeedtest = SpeedtestRunner.IsActive;
            }
        }

        public readonly System.Collections.Concurrent.ConcurrentQueue<Result> Results = new System.Collections.Concurrent.ConcurrentQueue<Result>();
        public volatile string Gateway;
        readonly string host;
        readonly int intervalMs;
        readonly ManualResetEvent stop = new ManualResetEvent(false);
        readonly Thread thread;

        public Pinger(string host, int intervalSec)
        {
            this.host = host;
            intervalMs = Math.Max(1, intervalSec) * 1000;
            thread = new Thread(Loop) { IsBackground = true, Name = "pinger", Priority = ThreadPriority.BelowNormal };
            thread.Start();
        }

        void Loop()
        {
            Ping ping = null;
            try
            {
                ping = new Ping();
                var buffer = new byte[32];
                var pace = System.Diagnostics.Stopwatch.StartNew();
                long next = intervalMs;
                // по расписанию, а не «интервал после ответа»: долгие ответы и таймауты не сдвигают замеры
                while (!stop.WaitOne((int)Math.Max(0, next - pace.ElapsedMilliseconds)))
                {
                    next += intervalMs;
                    if (next < pace.ElapsedMilliseconds) next = pace.ElapsedMilliseconds + intervalMs;   // после сна не догонять
                    Send(ping, host, false, buffer);
                    if (stop.WaitOne(0)) break;
                    string gw = Gateway;
                    if (gw != null) Send(ping, gw, true, buffer);
                    while (Results.Count > 600)   // журнал не забирает (поток опроса стоит) — не копить
                    {
                        Result drop;
                        Results.TryDequeue(out drop);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (ping != null)
                {
                    try { ping.Dispose(); }
                    catch { }
                }
            }
        }

        void Send(Ping ping, string target, bool gateway, byte[] buffer)
        {
            bool activeBefore = SpeedtestRunner.IsActive || SpeedtestRunner.HasPendingBoundary;
            long seqBefore = SpeedtestRunner.CurrentActivitySeq;
            double ms = -1;
            try
            {
                var reply = ping.Send(target, 1000, buffer);
                if (reply != null && reply.Status == IPStatus.Success) ms = reply.RoundtripTime;
            }
            catch (PingException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            bool activeAfter = SpeedtestRunner.IsActive || SpeedtestRunner.HasPendingBoundary;
            long seqAfter = SpeedtestRunner.CurrentActivitySeq;
            Results.Enqueue(new Result
            {
                At = DateTime.Now,
                Gateway = gateway,
                Ms = ms,
                DuringSpeedtest = activeBefore || activeAfter || (seqBefore != seqAfter)
            });
        }

        public void Dispose()
        {
            stop.Set();
            if (thread != null && thread != Thread.CurrentThread)
                thread.Join(1500);
        }
    }
}
