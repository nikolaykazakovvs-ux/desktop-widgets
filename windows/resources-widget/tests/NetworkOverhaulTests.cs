using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopWidgets.Telemetry;
using ResourcesWidget;
using ResourcesWidgetSanitizer;

static class NetworkOverhaulTests
{
    static int totalChecks;

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("Assertion failed: " + message);
        totalChecks++;
    }

    static void Until(Func<bool> check, string id)
    {
        var timer = Stopwatch.StartNew();
        while (!check())
        {
            if (timer.ElapsedMilliseconds > 3500) throw new Exception("Timeout: " + id);
            Thread.Sleep(5);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        string argOut = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(Path.GetTempPath(), "rw-tests");
        string baseOut = Path.Combine(argOut, "run-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
        try
        {
            Directory.CreateDirectory(baseOut);

            RunNetworkJournalContractTests(Path.Combine(baseOut, "journal-contract"));
            RunResourcesPublisherContractTests(Path.Combine(baseOut, "publisher-contract"));
            RunNet01CounterAndClampingTests(Path.Combine(baseOut, "net01"));
            RunNet02ChannelShareTests(Path.Combine(baseOut, "net02"));
            RunNet03AdapterSeparationAndBadgeTests(Path.Combine(baseOut, "net03"));
            RunNet04LagHysteresisAndOutageTests(Path.Combine(baseOut, "net04"));
            RunNet05SleepResumeTests(Path.Combine(baseOut, "net05"));
            RunNet06ActiveAdapterSelectionTests();
            RunNet07MinuteSyncTests(Path.Combine(baseOut, "net07"));
            RunNet08ConcurrencyAndPingerDisposeTests(Path.Combine(baseOut, "net08"));
            RunTransportIspAndSpeedtestTests(Path.Combine(baseOut, "transport-isp-speedtest"));
            RunR01SanitizerAtomicityAndRecoveryTests(Path.Combine(baseOut, "r01-sanitizer"));
            RunReviewerEightProbesTests(Path.Combine(baseOut, "reviewer-probes"));
            RunR07LoopbackHttpAndConcurrencyTests(Path.Combine(baseOut, "r07-loopback"));
            RunR09AndR10SensorAndUiStateTests(Path.Combine(baseOut, "r09-r10-ui"));
            RunReviewerAdditionalNineProbesTests(Path.Combine(baseOut, "additional-probes"));
            RunFinalEdgeProbesTests(Path.Combine(baseOut, "final-edge-probes"));
            RunF01ToF06AndRateSampleTests(Path.Combine(baseOut, "f01-f06-review-fixes"));
            RunPr19ReviewFixTests(Path.Combine(baseOut, "pr19-review-fixes"));

            Console.WriteLine("ALL TESTS PASSED (" + totalChecks + " assertions).");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("TEST FAILURE: " + ex);
            return 1;
        }
    }

    // 1. Адаптированный контрактный тест NetworkJournalTests из Дерева B
    static void RunNetworkJournalContractTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config();
        Check(cfg.PingHost == "1.1.1.1", "Internet ping default was lost");
        Check(cfg.LhmUrl == "http://127.0.0.1:8085/data.json", "Local sensor default was lost");
        cfg.PingHost = "";
        var journal = new NetJournal(output, false, cfg);
        DateTime at = DateTime.Now.Date.AddHours(12);
        var net = new NetInfo
        {
            Name = "Release-test-adapter",
            TransportKind = NetTransportKind.WiredEthernet,
            TransportLabel = "Кабель",
            LinkBps = 1000000000,
            DownBps = 1000000,
            UpBps = 250000
        };
        NetHealth health;
        var firstDay = journal.Update(net, at, 1, out health);
        for (int i = 1; i < 60; i++) firstDay = journal.Update(net, at.AddSeconds(i), 1, out health);
        Check(firstDay.MinuteDown > 0 && firstDay.Down > 0, "Second and minute peaks were not recorded");
        at = at.AddMinutes(1);
        net.LinkBps = 100000000;
        journal.Update(net, at.AddSeconds(1), 1, out health);
        journal.Update(null, at.AddSeconds(2), 1, out health);
        journal.Update(net, at.AddSeconds(4), 1, out health);

        var pinger = (Pinger)FormatterServices.GetUninitializedObject(typeof(Pinger));
        var replies = new ConcurrentQueue<Pinger.Result>();
        typeof(Pinger).GetField("Results").SetValue(pinger, replies);
        pinger.Gateway = "127.0.0.1";
        FieldInfo field = typeof(NetJournal).GetField("pinger", BindingFlags.NonPublic | BindingFlags.Instance);
        field.SetValue(journal, pinger);
        try
        {
            for (int i = 0; i < 3; i++)
            {
                replies.Enqueue(new Pinger.Result { At = at.AddSeconds(5 + i), Gateway = true, Ms = 1 });
                replies.Enqueue(new Pinger.Result { At = at.AddSeconds(5 + i), Ms = -1 });
            }
            replies.Enqueue(new Pinger.Result { At = at.AddSeconds(9), Ms = 10 });
            for (int i = 0; i < 3; i++) replies.Enqueue(new Pinger.Result { At = at.AddSeconds(10 + i), Ms = 250 });
            replies.Enqueue(new Pinger.Result { At = at.AddSeconds(14), Ms = 10 });
            journal.Update(net, at.AddSeconds(15), 1, out health);
            Check(health.PingOn, "Synthetic ping replies were not enabled");
            for (int i = 0; i < 3; i++) replies.Enqueue(new Pinger.Result { At = at.AddSeconds(20 + i), Ms = -1 });
            replies.Enqueue(new Pinger.Result { At = at.AddSeconds(24), Gateway = true, Ms = -1 });
            replies.Enqueue(new Pinger.Result { At = at.AddSeconds(25), Ms = 10 });
            journal.Update(net, at.AddSeconds(26), 1, out health);
            journal.Update(net, at.AddMinutes(1), 1, out health);
        }
        finally
        {
            field.SetValue(journal, null);
            journal.Dispose();
        }
        string events = File.ReadAllText(Path.Combine(output, "events.csv"));
        foreach (string kind in new[] { ";link;", ";down;", ";internet;", ";gateway;", ";lag;" })
            Check(events.Contains(kind), "Missing event: " + kind);
        string minutes = File.ReadAllText(Path.Combine(output, at.ToString("yyyy-MM-dd") + ".csv"));
        Check(minutes.Contains("pingSent;pingLost;pingAvgMs;pingMaxMs;gwSent;gwLost;gwAvgMs"), "Ping columns are missing");
        Check(File.Exists(Path.Combine(output, "days.json")), "Daily network summary was not persisted");
        using (var reloaded = new NetJournal(output, true, cfg))
        {
            string adapter;
            long link;
            reloaded.Current(out adapter, out link);
            Check(!double.IsNaN(reloaded.ReadDay(at).AvgDown[12 * 60]), "Persisted minute history cannot be read");
        }
        Console.WriteLine("PASS: NetworkJournalContractTests");
    }

    // 2. Адаптированный контрактный тест ResourcesPublisherTests из Дерева B
    static DateTime At = new DateTime(2026, 10, 18, 23, 0, 0, DateTimeKind.Utc);

    static Sample FakeSample()
    {
        return new Sample
        {
            Time = At.ToLocalTime(),
            CollectedAtUtc = At,
            Cpu = new CpuInfo { Total = 25, UsageMeasuredAtUtc = At, Temp = 50, TempMeasuredAtUtc = At.AddSeconds(-2), Name = "PRIVATE_CPU" },
            Mem = new MemInfo { Total = 32000, Available = 16000, CommitTotal = 40000, CommitLimit = 100000, MeasuredAtUtc = At },
            Gpu = new GpuInfo { Load = 20, UsageMeasuredAtUtc = At, Temp = 55, TempMeasuredAtUtc = At.AddSeconds(-3), MemTotal = 8000, MemUsed = 2000, MemoryMeasuredAtUtc = At, FullName = "PRIVATE_GPU" },
            Net = new NetInfo
            {
                DownBps = 123,
                UpBps = 45,
                MeasuredAtUtc = At,
                Name = "PRIVATE_ADAPTER",
                IspName = "PRIVATE_ISP",
                WifiSsid = "PRIVATE_SSID",
                VpnName = "PRIVATE_VPN"
            },
            NetworkHealth = new NetHealth
            {
                PingMs = 20,
                GatewayMs = 2,
                PingMeasuredAtUtc = At.AddSeconds(-1),
                GatewayMeasuredAtUtc = At.AddSeconds(-2),
                ProbeIntervalMs = 2000,
                ObservationAtUtc = At,
                WindowStartUtc = At.Date.AddHours(21),
                WindowEndUtc = At.Date.AddDays(1).AddHours(21),
                PingHost = "PRIVATE_HOST"
            },
            NetworkDay = new DayPeaks { Seconds = 100, PingSent = 10, PingLost = 2, GwSent = 10, GwLost = 1, Outages = 1, Disconnects = 0 }
        };
    }

    static IDictionary<string, object> Parse(string json) { return Json.Obj(Json.TryParse(json)); }
    static IDictionary<string, object> Metric(IDictionary<string, object> root, string id) { return Json.Obj(Json.Get(Json.Obj(root["metrics"]), id)); }

    static void RunResourcesPublisherContractTests(string output)
    {
        Directory.CreateDirectory(output);
        var sample = FakeSample();
        sample.NetworkHealth.WindowStartUtc = At.Date.AddHours(21);
        sample.NetworkHealth.WindowEndUtc = At.Date.AddDays(1).AddHours(21);
        var frozen = HardwareTelemetryProjection.Capture(sample, 500, "fixture");
        sample.Mem.Available = 1;
        sample.Cpu.Total = 99;
        sample.NetworkDay.PingLost = 9;
        string text = frozen.Serialize(At.AddSeconds(1));
        var root = Parse(text);
        Check(Json.Num(Metric(root, "ram_available_bytes")["value"]) == 16000, "immutable_memory");
        Check(Json.Num(Metric(root, "cpu_usage_percent")["value"]) == 25, "immutable_cpu");
        Check(Metric(root, "cpu_temperature_celsius")["measured_at"] as string == HardwareTelemetryProjection.Utc(At.AddSeconds(-2)), "thermal_original_time");
        Check(Metric(root, "gateway_rtt_ms")["measured_at"] as string == HardwareTelemetryProjection.Utc(At.AddSeconds(-2)), "rtt_original_time");
        Check(!text.Contains("PRIVATE_"), "allowlisted_projection");

        using (var journal = new NetJournal(null, true, new Config { PingHost = "" }))
        {
            DateTime midnight = new DateTime(2026, 10, 19, 0, 0, 1, DateTimeKind.Local);
            var adapter = new NetInfo { Name = "SYNTHETIC", LinkBps = 1000 };
            NetHealth health;
            journal.Update(adapter, midnight, 0, out health);
            var previous = new Pinger.Result { At = midnight.AddSeconds(-2), Gateway = false, Ms = 25 };
            journal.ApplyProbe(adapter, previous);
            journal.ApplyProbe(adapter, new Pinger.Result { At = midnight, Gateway = false, Ms = 20 });
            journal.ApplyProbe(adapter, new Pinger.Result { At = midnight, Gateway = true, Ms = -1 });
            var counts = journal.Update(adapter, midnight.AddSeconds(1), 0, out health);
            Check(counts.PingSent == 1 && counts.PingLost == 0 && counts.GwSent == 1 && counts.GwLost == 1, "cross_calendar_probe_not_counted_in_new_day");
            var field = typeof(NetJournal).GetField("lastPingAt", BindingFlags.Instance | BindingFlags.NonPublic);
            journal.ApplyProbe(adapter, previous);
            Check((DateTime)field.GetValue(journal) == previous.At, "previous_day_rtt_original_timestamp");
        }

        using (var publisher = new TelemetryPublisher(500, Path.Combine(output, "writer"), "fixture"))
        {
            var entered = new ManualResetEvent(false);
            var release = new ManualResetEvent(false);
            publisher.Writer.Submit(_ => { entered.Set(); release.WaitOne(); return "{}"; });
            Check(entered.WaitOne(3000), "publication_worker_started");
            sample = FakeSample();
            publisher.Submit(sample);
            sample.Cpu.Total = 88;
            sample.NetworkDay.PingSent = 99;
            release.Set();
            Until(() => publisher.Writer.PublishedCount == 2, "post_submit_publish");
            root = Parse(File.ReadAllText(publisher.Writer.TargetPath));
            Check(Json.Num(Metric(root, "cpu_usage_percent")["value"]) == 25, "mutation_after_submit");
            entered.Dispose();
            release.Dispose();
        }

        string sensor;
        DateTime? measured;
        string helper = "{\"schema\":1,\"userSid\":\"S-1-5-21-test\",\"utc\":\"2026-10-18T22:59:58.0000000Z\",\"temperatureC\":50,\"sensor\":\"CPU\",\"status\":\"ok\"}";
        Check(LocalSensorSnapshot.Parse(helper, "S-1-5-21-test", At, out sensor, out measured) == 50 && measured == At.AddSeconds(-2), "helper_timestamp_preserved");
        Console.WriteLine("PASS: ResourcesPublisherContractTests");
    }

    // 3. NET-01: NDIS_LINK_SPEED_UNKNOWN, фильтрация переходных состояний после реконнекта и клэмпинг скорости
    static void RunNet01CounterAndClampingTests(string output)
    {
        Check(NetSensor.NormalizeLinkSpeed(Native.NdisLinkSpeedUnknown) == 0, "NDIS_LINK_SPEED_UNKNOWN must normalize to 0, not -1");
        Check(NetSensor.NormalizeLinkSpeed(1000000000UL) == 1000000000L, "Valid link speed must be preserved");

        // Реконнект адаптера: wasUp == false или wasUpTicks < 2 -> дельта 0 (защита от 106 Гбит/с выброса)
        bool glitch;
        Check(NetSensor.ComputeSafeDelta(0, 13256883744L, false, true, 0, 1000000000L, 1000000000L, 1.0, out glitch) == 0, "Reconnect from down must yield 0 delta");
        Check(NetSensor.ComputeSafeDelta(0, 13256883744L, true, true, 1, 1000000000L, 1000000000L, 1.0, out glitch) == 0, "First tick after Up must yield 0 delta (UpTicks < 2)");
        Check(NetSensor.ComputeSafeDelta(1000000L, 11000000L, true, true, 5, 1000000000L, 1000000000L, 1.0, out glitch) == 10000000L, "Stable tick must return exact 10 MB delta");
        Check(NetSensor.ComputeSafeDelta(1000000L, 11000000L, true, true, 5, 1000000000L, 100000000L, 1.0, out glitch) == 10000000L, "Link speed change must not drop traffic (M1)");

        // Клэмпинг мгновенной скорости к физическому линку (1 Гбит/с = 125 000 000 Б/с)
        double jitteredRate = NetSensor.ClampRateToLink(139331184.0, 1000000000L);
        Check(Math.Abs(jitteredRate - 125000000.0) < 0.1, "Rate above 1 Gbps link must be clamped to 125 MB/s");
        double scale = Card.NiceScale(jitteredRate, true);
        Check(Math.Abs(scale * 8.0 - 1e9) < 1.0, "NiceScale for clamped 1 Gbps rate must be 1 Gbps, not 2 Gbps");
        Console.WriteLine("PASS: NET-01 (NDIS_LINK_SPEED_UNKNOWN, UpTicks >= 2, ClampRateToLink, NiceScale)");
    }

    // 4. NET-02: Расчёт доли канала (% канала) строго от канала того дня, в котором был достигнут пик
    static void RunNet02ChannelShareTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "", InternetMbps = 0 };
        DateTime day1 = new DateTime(2026, 11, 12, 14, 0, 0);
        DateTime day2 = new DateTime(2026, 11, 14, 14, 0, 0);
        using (var journal = new NetJournal(output, false, cfg))
        {
            NetHealth h;
            var cable = new NetInfo
            {
                Name = "Ethernet",
                TransportKind = NetTransportKind.WiredEthernet,
                TransportLabel = "Кабель",
                IspName = "ProviderA",
                LinkBps = 1000000000L,
                DownBps = 108854565, // 870.84 Мбит/с (87 % от 1 Гбит/с, но было бы 204 % от 426 Мбит/с)
                UpBps = 18000000
            };
            var dp1 = journal.Update(cable, day1, 1.0, out h);
            Check(dp1.PeakChannelBps == 1000000000L, "Day 1 PeakChannelBps must be 1 Gbps");

            var usb = new NetInfo
            {
                Name = "Ethernet 2",
                TransportKind = NetTransportKind.UsbTethering,
                TransportLabel = "USB-модем",
                IspName = "ProviderA",
                LinkBps = 425984000L,
                DownBps = 12000000,
                UpBps = 3000000
            };
            journal.Update(usb, day2, 1.0, out h);
        }

        using (var journal = new NetJournal(output, true, cfg))
        {
            var view = new PeakJournal(Theme.Resolve("dark"), cfg, null, journal);
            var shareMethod = typeof(PeakJournal).GetMethod("Share", BindingFlags.Instance | BindingFlags.NonPublic);
            var snap = journal.Snapshot();
            DayPeaks d12 = snap.Find(x => x.Day == day1.Date);
            Check(d12 != null && d12.PeakChannelBps == 1000000000L, "Persisted PeakChannelBps for 12.11 must be 1 Gbps");
            double share12 = (double)shareMethod.Invoke(view, new object[] { d12, Math.Max(d12.Down, d12.Up) });
            Check(Math.Round(share12) == 87, "Channel share for 12.11 must be 87 %, not 204 % (got " + share12 + ")");
        }
        Console.WriteLine("PASS: NET-02 (PeakChannelBps & per-day Share <= 100 %)");
    }

    // 5. NET-03: Разделение проводного адаптера и USB-модема, отсутствие ложной тревоги о кабеле
    static void RunNet03AdapterSeparationAndBadgeTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "" };
        var state = new State();
        using (var journal = new NetJournal(output, false, cfg))
        {
            DateTime t0 = new DateTime(2026, 11, 13, 10, 0, 0);
            NetHealth h;
            var cable = new NetInfo
            {
                Name = "Ethernet",
                AdapterGuid = "{GUID-CABLE}",
                TransportKind = NetTransportKind.WiredEthernet,
                TransportLabel = "Кабель",
                IspName = "ProviderA",
                LinkBps = 1000000000L,
                DownBps = 5000000
            };
            state.UpdateConnection(cable);
            journal.Update(cable, t0, 1.0, out h);

            // Переход на USB-модем в тот же день
            var usb = new NetInfo
            {
                Name = "Ethernet 2",
                AdapterGuid = "{GUID-USB}",
                TransportKind = NetTransportKind.UsbTethering,
                TransportLabel = "USB-модем",
                IspName = "ProviderA",
                LinkBps = 425984000L,
                DownBps = 2000000
            };
            state.UpdateConnection(usb);
            journal.Update(usb, t0.AddMinutes(5), 1.0, out h);

            string badgeText, badgeTip;
            bool isWarn;
            bool hasBadge = NetUi.ResolveChangeBadge(usb, h, state, journal.Snapshot(), out badgeText, out badgeTip, out isWarn);
            Check(hasBadge && !isWarn && badgeText.StartsWith("⇄ ↓"), "Switching to USB tethering must show info switch badge, NOT cable warning");

            // А вот падение скорости на том же проводном кабеле Ethernet до 100 Мбит/с — реальное предупреждение
            var degradedCable = new NetInfo
            {
                Name = "Ethernet",
                AdapterGuid = "{GUID-CABLE}",
                TransportKind = NetTransportKind.WiredEthernet,
                TransportLabel = "Кабель",
                IspName = "ProviderA",
                LinkBps = 100000000L,
                DownBps = 1000000
            };
            journal.Update(degradedCable, t0.AddMinutes(10), 1.0, out h);
            hasBadge = NetUi.ResolveChangeBadge(degradedCable, h, state, journal.Snapshot(), out badgeText, out badgeTip, out isWarn);
            Check(hasBadge && isWarn && badgeText.StartsWith("⚠ ↓"), "Wired Ethernet drop from 1 Gbps to 100 Mbps must show cable warning badge");
        }
        Console.WriteLine("PASS: NET-03 (Wired vs USB separation & change/degradation badges)");
    }

    // 6. NET-04: Гистерезис закрытия lag (3 нормальных пинга), склейка < 30 с, поглощение при outage
    static void RunNet04LagHysteresisAndOutageTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "", PingWarnMs = 150 };
        using (var journal = new NetJournal(output, false, cfg))
        {
            DateTime t0 = new DateTime(2026, 11, 14, 12, 0, 0);
            var net = new NetInfo { Name = "Ethernet 2", TransportKind = NetTransportKind.UsbTethering, LinkBps = 425984000L };
            NetHealth h;
            journal.Update(net, t0, 1.0, out h);

            // 3 высоких пинга -> открывается lag
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(1), Ms = 180 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(2), Ms = 190 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(3), Ms = 210 });
            // 1 одиночный нормальный пинг (120 мс) и снова высокий (185 мс) — НЕ должен дробить эпизод!
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(4), Ms = 120 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(5), Ms = 185 });
            // Теперь 3 нормальных пинга подряд (<= 135 мс) -> закрывает lag
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(6), Ms = 90 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(7), Ms = 85 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(8), Ms = 80 });

            var dp = journal.Update(net, t0.AddSeconds(9), 1.0, out h);
            Check(dp.Lags == 1, "Flapping ping must result in 1 lag episode, not 2 (got " + dp.Lags + ")");

            // Новый всплеск через 10 секунд (< 30 с) -> должен склеиться с предыдущим!
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(14), Ms = 175 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(15), Ms = 195 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(16), Ms = 220 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(17), Ms = 80 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(18), Ms = 80 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(19), Ms = 80 });
            dp = journal.Update(net, t0.AddSeconds(20), 1.0, out h);
            Check(dp.Lags == 1, "Lag episode within 30s must merge into previous episode (got " + dp.Lags + ")");

            // Всплеск через 45 секунд (> 30 с), который без восстановления переходит прямо в потерю пакетов (outage) -> поглощается обрывом!
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(65), Ms = 200 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(66), Ms = 250 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(67), Ms = 300 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(68), Ms = -1 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(69), Ms = -1 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(70), Ms = -1 });
            journal.ApplyProbe(net, new Pinger.Result { At = t0.AddSeconds(71), Ms = 50 });
            dp = journal.Update(net, t0.AddSeconds(72), 1.0, out h);
            Check(dp.Outages == 1 && dp.Lags == 1, "Unrecovered lag going straight into outage must be absorbed by outage");
            Check(dp.RealOutages == 1, "RealOutages must equal Outages + Disconnects (excluding Lags)");
        }
        Console.WriteLine("PASS: NET-04 (Lag hysteresis, <30s merge, outage absorption, RealOutages separation)");
    }

    // 7. NET-05: Корректная обработка сна и пробуждения (resumeUntil)
    static void RunNet05SleepResumeTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "" };
        using (var journal = new NetJournal(output, false, cfg))
        {
            DateTime preSleep = new DateTime(2026, 11, 13, 7, 41, 18);
            var net = new NetInfo { Name = "Ethernet 2", TransportKind = NetTransportKind.UsbTethering, LinkBps = 425984000L };
            NetHealth h;
            journal.Update(net, preSleep, 1.0, out h);
            // За секунду до сна адаптер отключается
            journal.Update(null, preSleep.AddSeconds(1), 1.0, out h);
            // Пробуждение через 8 часов (seconds = 29069 > 5)
            DateTime wakeUp = preSleep.AddSeconds(29070);
            var dp = journal.Update(net, wakeUp, 29069.0, out h);
            Check(dp.Disconnects == 0, "Wake-up after 8-hour sleep must record 'resume', not 'down' disconnect");

            // А реальное отключение спустя 5 минут после пробуждения (после окончания 120-секундного окна resumeUntil) должно считаться за down!
            DateTime realDrop = wakeUp.AddMinutes(5);
            journal.Update(null, realDrop, 1.0, out h);
            dp = journal.Update(net, realDrop.AddSeconds(20), 1.0, out h);
            Check(dp.Disconnects == 1, "Real disconnect outside sleep window must increment Disconnects");
        }
        Console.WriteLine("PASS: NET-05 (Sleep/resume detection without false 8h disconnects)");
    }

    // 8. NET-06: Выбор активного адаптера по реальному трафику и системному маршруту по умолчанию
    static void RunNet06ActiveAdapterSelectionTests()
    {
        var idleCable = new NetSensor.AdapterCandidate
        {
            Name = "Ethernet",
            IfIndex = 12,
            LinkBps = 1000000000L,
            Rx = 50L * 1024 * 1024 * 1024, // 50 ГБ накоплено с момента включения ПК
            Tx = 10L * 1024 * 1024 * 1024,
            DeltaRx = 0,
            DeltaTx = 0,
            HadRecentTraffic = false
        };
        var activeUsb = new NetSensor.AdapterCandidate
        {
            Name = "Ethernet 2",
            IfIndex = 27,
            LinkBps = 425984000L,
            Rx = 15L * 1024 * 1024, // всего 15 МБ с момента подключения телефона
            Tx = 5L * 1024 * 1024,
            DeltaRx = 250000,       // но трафик сейчас идёт через него!
            DeltaTx = 50000,
            HadRecentTraffic = true
        };
        var list = new List<NetSensor.AdapterCandidate> { idleCable, activeUsb };
        var chosen = NetSensor.SelectActiveAdapter(list, 27);
        Check(chosen != null && chosen.Name == "Ethernet 2", "Active USB adapter with current traffic/route must beat idle Ethernet with 50 GB lifetime bytes");
        Console.WriteLine("PASS: NET-06 (Active adapter selection by current traffic & default route)");
    }

    // 9. NET-07: Синхронизация минутного пика при FlushMinute
    static void RunNet07MinuteSyncTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "" };
        using (var journal = new NetJournal(output, false, cfg))
        {
            DateTime t0 = new DateTime(2026, 10, 31, 3, 35, 10);
            var net = new NetInfo { Name = "Ethernet", TransportKind = NetTransportKind.WiredEthernet, LinkBps = 1000000000L, DownBps = 40000000, UpBps = 5000000 };
            NetHealth h;
            // 45 секунд в пределах одной календарной минуты (меньше 58.5 с скользящего окна, но >= 30 с в FlushMinute)
            for (int i = 0; i < 45; i++)
                journal.Update(net, t0.AddSeconds(i), 1.0, out h);
            // Переход на следующую минуту вызывает FlushMinute
            var dp = journal.Update(net, new DateTime(2026, 10, 31, 3, 36, 0), 1.0, out h);
            Check(dp.MinuteDown >= 39000000, "FlushMinute must sync today.MinuteDown when >= 30s of minute elapsed");
        }
        Console.WriteLine("PASS: NET-07 (FlushMinute syncs MinuteDown/MinuteUp)");
    }

    // 10. NET-08: Атомарный снимок состояния и потокобезопасное закрытие Pinger.Dispose
    static void RunNet08ConcurrencyAndPingerDisposeTests(string output)
    {
        Directory.CreateDirectory(output);
        var cfg = new Config { PingHost = "127.0.0.1", PingIntervalSec = 1 };
        using (var journal = new NetJournal(output, false, cfg))
        {
            NetHealth h;
            var net = new NetInfo { Name = "Ethernet", TransportKind = NetTransportKind.WiredEthernet, LinkBps = 1000000000L, DownBps = 1000 };
            journal.Update(net, DateTime.Now, 1.0, out h);
            List<DayPeaks> daysCopy;
            string adapter;
            long link;
            NetInfo lastNet;
            journal.GetStateSnapshot(out daysCopy, out adapter, out link, out lastNet);
            Check(daysCopy != null && daysCopy.Count == 1 && adapter == "Ethernet" && link == 1000000000L && lastNet != null, "Atomic GetStateSnapshot must return consistent state");
        }
        Console.WriteLine("PASS: NET-08 (Atomic GetStateSnapshot & clean Pinger.Dispose)");
    }

    // 11. Классификация транспорта, нормализация провайдеров и изоляция SpeedtestRunner
    static void RunTransportIspAndSpeedtestTests(string output)
    {
        Directory.CreateDirectory(output);

        // Классификация транспорта
        Check(NetTransportClassifier.Classify(6, 0, "Ethernet", "Realtek Gaming GbE Family Controller", "PCI\\VEN_10EC", "rt640x64", 1000000000L, false, null, "192.168.1.1") == NetTransportKind.WiredEthernet, "Realtek PCIe GbE must classify as WiredEthernet");
        Check(NetTransportClassifier.Classify(6, 0, "Ethernet 2", "Remote NDIS based Internet Sharing Device", "USB\\VID_1234", "usb_rndisx", 425984000L, false, null, "192.168.42.129") == NetTransportKind.UsbTethering, "RNDIS must classify as UsbTethering");
        Check(NetTransportClassifier.Classify(6, 0, "Ethernet 2", "Generic Adapter", "", "", 425984000L, false, null, "192.168.42.129") == NetTransportKind.UsbTethering, "425984000 bps USB signature must classify as UsbTethering");
        Check(NetTransportClassifier.Classify(71, 9, "Wi-Fi", "Intel Wi-Fi 6 AX200", "", "Netwtw10", 866700000L, false, "HomeNet", "192.168.1.1") == NetTransportKind.Wifi, "IfType 71 must classify as Wifi");
        Check(NetTransportClassifier.Classify(71, 9, "Wi-Fi", "Intel Wi-Fi 6 AX200", "", "Netwtw10", 144000000L, true, "iPhone", "172.20.10.1") == NetTransportKind.WifiHotspot, "Metered + hotspot Wi-Fi must classify as WifiHotspot");
        Check(NetTransportClassifier.Classify(243, 8, "Cellular", "Generic Mobile Broadband", "", "wmbclass", 150000000L, true, null, null) == NetTransportKind.Wwan, "IfType 243 must classify as Wwan");
        Check(NetTransportClassifier.IsVpnInterface(53, "Tailscale", "Tailscale Tunnel", "Tailscale"), "Tailscale must be detected as VPN");
        Check(NetTransportClassifier.IsVpnInterface(53, "SurfsharkWireGuard", "WireGuard Tunnel", "WireGuard"), "Surfshark WireGuard must be detected as VPN");

        // Нормализация имён провайдеров
        Check(IspResolver.NormalizeIspName("JSC \"ProviderA\"", "ProviderA GSM") == "ProviderA", "JSC ProviderA must normalize to ProviderA");
        Check(IspResolver.NormalizeIspName("VF Ukraine PrJSC", "") == "Vodafone", "VF Ukraine must normalize to Vodafone");
        Check(IspResolver.NormalizeIspName("LLC Lifecell", "") == "lifecell", "LLC Lifecell must normalize to lifecell");
        Check(IspResolver.NormalizeIspName("Lanet Network Ltd", "") == "Lanet", "Lanet Network Ltd must normalize to Lanet");

        // Обратная совместимость State.Load (игнорирование устаревшего lastTestEco) и запись безлимитного замера в журнал
        string compatStatePath = Path.Combine(output, "legacy-eco-state.json");
        File.WriteAllText(compatStatePath, "{\"lastTestDownBps\":120000000,\"lastTestUpBps\":95000000,\"lastTestPingMs\":14,\"lastTestJitterMs\":1.5,\"lastTestUsedMb\":180.4,\"lastTestEco\":true,\"lastTestLabel\":\"Кабель · ProviderA\"}", new UTF8Encoding(false));
        var compatState = State.Load(compatStatePath);
        Check(compatState.LastTestDownBps == 120000000 && compatState.LastTestUpBps == 95000000, "State.Load must read legacy state.json containing lastTestEco without errors");
        compatState.Save();
        string savedStateJson = File.ReadAllText(compatStatePath, Encoding.UTF8);
        Check(!savedStateJson.Contains("lastTestEco"), "State.Save must not serialize removed lastTestEco field");

        var usbNet = new NetInfo { Name = "Ethernet 2", TransportKind = NetTransportKind.UsbTethering, TransportLabel = "USB-модем", IspName = "ProviderA", LinkBps = 425984000L };
        var cfg = new Config { PingHost = "" };
        using (var journal = new NetJournal(output, false, cfg))
        {
            NetHealth h;
            DateTime now = DateTime.Now;
            usbNet.DownBps = 1000000;
            usbNet.UpBps = 500000;
            journal.Update(usbNet, now, 1.0, out h);
            journal.RecordSpeedtest(5000000, 2000000, 34, 4.2, 48.5, "USB-модем · ProviderA", now.AddSeconds(5));
            var snap = journal.Snapshot();
            Check(snap.Count == 1 && snap[0].TestDown == 5000000 && snap[0].TestUp == 2000000, "RecordSpeedtest must persist TestDown/TestUp");
            Check(snap[0].Down == 1000000, "RecordSpeedtest must NOT overwrite passive application peak Down");
            var evs = journal.Events(now.Date);
            Check(evs.Exists(e => e.Kind == "speedtest" && !e.Text.Contains("эко")), "RecordSpeedtest must append a speedtest event without eco label");
        }
        Console.WriteLine("PASS: Transport classification, ISP normalization & Speedtest journal recording");
    }

    // 12. R01: Атомарная подготовка/замена файлов и восстановление из BackupDir при сбое записи days.json
    static void CreateR01Fixture(string dir)
    {
        Directory.CreateDirectory(dir);
        string csv25 = "minute;avgDownBps;avgUpBps;maxDownBps;maxUpBps;linkBps;pingSent;pingLost;pingAvgMs;pingMaxMs;gwSent;gwLost;gwAvgMs\r\n"
                     + "10:10;2948877;1200000;28484321;8687463;1000000000;30;0;22.1;29;30;0;1.2\r\n"
                     + "15:52;976132528;1063406159;13256883744;14448681954;1000000000;18;4;3.8;11;18;4;4.2\r\n";
        string csv26 = "minute;avgDownBps;avgUpBps;maxDownBps;maxUpBps;linkBps;pingSent;pingLost;pingAvgMs;pingMaxMs;gwSent;gwLost;gwAvgMs\r\n"
                     + "14:00;10000000;2000000;139331184;50000000;1000000000;30;0;20.0;25;30;0;1.0\r\n";
        string eventsCsv = "start;end;kind;bad;text\r\n"
                         + "2026-10-25 12:00:00;2026-10-25 12:00:10;internet;1;Нет интернета 10 с\r\n";
        string daysJson = "{\r\n"
                        + "  \"_help\": \"Test\",\r\n"
                        + "  \"days\": [\r\n"
                        + "    {\r\n"
                        + "      \"day\": \"2026-10-25\",\r\n"
                        + "      \"downBps\": 13256883744,\r\n"
                        + "      \"downAt\": \"15:52:14\",\r\n"
                        + "      \"upBps\": 14448681954,\r\n"
                        + "      \"upAt\": \"15:52:14\",\r\n"
                        + "      \"minuteDownBps\": 976132528,\r\n"
                        + "      \"minuteDownAt\": \"15:52:00\",\r\n"
                        + "      \"minuteUpBps\": 1063406159,\r\n"
                        + "      \"minuteUpAt\": \"15:52:00\",\r\n"
                        + "      \"bytesDown\": 40380686858,\r\n"
                        + "      \"bytesUp\": 46889154308,\r\n"
                        + "      \"seconds\": 86400,\r\n"
                        + "      \"linkMinBps\": 1000000000,\r\n"
                        + "      \"linkMaxBps\": 1000000000,\r\n"
                        + "      \"adapter\": \"Ethernet\",\r\n"
                        + "      \"outages\": 1,\r\n"
                        + "      \"outageSeconds\": 10,\r\n"
                        + "      \"lags\": 0,\r\n"
                        + "      \"disconnects\": 0,\r\n"
                        + "      \"linkChanges\": 0\r\n"
                        + "    },\r\n"
                        + "    {\r\n"
                        + "      \"day\": \"2026-10-26\",\r\n"
                        + "      \"downBps\": 139331184,\r\n"
                        + "      \"downAt\": \"14:00:05\",\r\n"
                        + "      \"upBps\": 50000000,\r\n"
                        + "      \"upAt\": \"14:00:10\",\r\n"
                        + "      \"minuteDownBps\": 10000000,\r\n"
                        + "      \"minuteDownAt\": \"14:00:00\",\r\n"
                        + "      \"minuteUpBps\": 2000000,\r\n"
                        + "      \"minuteUpAt\": \"14:00:00\",\r\n"
                        + "      \"bytesDown\": 9567039650,\r\n"
                        + "      \"bytesUp\": 10093173145,\r\n"
                        + "      \"seconds\": 86400,\r\n"
                        + "      \"linkMinBps\": 1000000000,\r\n"
                        + "      \"linkMaxBps\": 1000000000,\r\n"
                        + "      \"adapter\": \"Ethernet\",\r\n"
                        + "      \"outages\": 0,\r\n"
                        + "      \"outageSeconds\": 0,\r\n"
                        + "      \"lags\": 0,\r\n"
                        + "      \"disconnects\": 0,\r\n"
                        + "      \"linkChanges\": 0\r\n"
                        + "    }\r\n"
                        + "  ]\r\n"
                        + "}\r\n";
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(dir, "2026-10-25.csv"), csv25, utf8);
        File.WriteAllText(Path.Combine(dir, "2026-10-26.csv"), csv26, utf8);
        File.WriteAllText(Path.Combine(dir, "events.csv"), eventsCsv, utf8);
        File.WriteAllText(Path.Combine(dir, "days.json"), daysJson, utf8);
    }

    static void RunR01SanitizerAtomicityAndRecoveryTests(string output)
    {
        Directory.CreateDirectory(output);

        // Нормальный прогон и идемпотентность
        string normalLog = Path.Combine(output, "normal-log");
        string normalBackup = Path.Combine(output, "normal-backup");
        CreateR01Fixture(normalLog);
        var rep1 = Parse(NetworkLogSanitizer.Run(normalLog, normalBackup));
        Check((bool)rep1["backupCreatedNow"] && !(bool)rep1["restoredFromIncompleteMigration"], "R01 normal run must create backup");
        Check(!File.Exists(Path.Combine(normalBackup, "migration-in-progress.marker")), "R01 normal run must clear marker on success");
        var rep2 = Parse(NetworkLogSanitizer.Run(normalLog, normalBackup));
        Check(Json.Num(rep2["modifiedFilesCount"]) == 0, "R01 second run must be idempotent (0 modified files)");

        // Fault injection 1: блокировка days.json (FileShare.Read) во время первого запуска
        string lockedLog = Path.Combine(output, "locked-log");
        string lockedBackup = Path.Combine(output, "locked-backup");
        CreateR01Fixture(lockedLog);
        string origCsv25Hash = NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "2026-10-25.csv"));
        string origCsv26Hash = NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "2026-10-26.csv"));
        string origDaysHash = NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "days.json"));

        bool threwOnLockedDays = false;
        using (var fs = File.Open(Path.Combine(lockedLog, "days.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try
            {
                NetworkLogSanitizer.Run(lockedLog, lockedBackup);
            }
            catch (IOException)
            {
                threwOnLockedDays = true;
            }
        }
        Check(threwOnLockedDays, "R01 locked days.json must throw IOException");
        Check(File.Exists(Path.Combine(lockedBackup, "migration-in-progress.marker")), "R01 failed commit must leave migration-in-progress.marker in BackupDir");
        Check(NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "2026-10-25.csv")) == origCsv25Hash, "R01 rollback on failure must leave 2026-10-25.csv untouched");
        Check(NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "2026-10-26.csv")) == origCsv26Hash, "R01 rollback on failure must leave 2026-10-26.csv untouched");
        Check(NetworkLogSanitizer.ComputeSha256(Path.Combine(lockedLog, "days.json")) == origDaysHash, "R01 rollback on failure must leave days.json untouched");

        // Повторный запуск после снятия блокировки
        var retryRep = Parse(NetworkLogSanitizer.Run(lockedLog, lockedBackup));
        Check((bool)retryRep["restoredFromIncompleteMigration"], "R01 retry after marker must set RestoredFromIncompleteMigration");
        Check(!File.Exists(Path.Combine(lockedBackup, "migration-in-progress.marker")), "R01 retry must remove migration-in-progress.marker after commit");
        string retryDaysText = File.ReadAllText(Path.Combine(lockedLog, "days.json"));
        Check(retryDaysText.Contains("\"bytesDown\": 27123803114") && retryDaysText.Contains("\"bytesUp\": 32440472354"),
            "R01 retry after locked days.json must preserve exact FalseBytesDownRemoved/FalseBytesUpRemoved adjustment");

        // Fault injection 2: имитация жёсткого обрыва процесса посреди коммита (CSV уже заменён на очищенный, а days.json остался старым + маркер в BackupDir)
        File.Copy(Path.Combine(normalLog, "2026-10-25.csv"), Path.Combine(lockedLog, "2026-10-25.csv"), true);
        File.Copy(Path.Combine(lockedBackup, "days.json"), Path.Combine(lockedLog, "days.json"), true);
        File.WriteAllText(Path.Combine(lockedBackup, "migration-in-progress.marker"), "2026-11-15T00:00:00Z");
        var hardKillRetry = Parse(NetworkLogSanitizer.Run(lockedLog, lockedBackup));
        Check((bool)hardKillRetry["restoredFromIncompleteMigration"], "R01 hard-kill recovery must restore from verified backup before reading");
        string hardKillDaysText = File.ReadAllText(Path.Combine(lockedLog, "days.json"));
        Check(hardKillDaysText.Contains("\"bytesDown\": 27123803114") && hardKillDaysText.Contains("\"bytesUp\": 32440472354"),
            "R01 hard-kill recovery must restore 2026-10-25.csv from backup and subtract FalseBytesDownRemoved/FalseBytesUpRemoved");

        Console.WriteLine("PASS: R01 (Sanitizer staging, rollback on locked days.json & marker-based recovery)");
    }

    // 13. R02, R03, R04, R05, R06, R08, R12, R13: Все 8 проб независимого ревью из ReviewProbes.cs
    static void SetSpeedtestPhase(SpeedtestPhase p)
    {
        typeof(SpeedtestRunner).GetField("snap", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(SpeedtestRunner.Default, new SpeedtestSnapshot { Phase = p });
    }

    static void RunReviewerEightProbesTests(string output)
    {
        Directory.CreateDirectory(output);
        DateTime T = new DateTime(2026, 11, 14, 12, 0, 0);
        NetHealth h;

        // Probe 1 (R04): Исключение трафика Speedtest из секундных, скользящих и календарных минутных пиков (включая FlushMinute и пограничный такт)
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            for (int i = 0; i < 60; i++)
            {
                bool test = i >= 20 && i < 23;
                SetSpeedtestPhase(test ? SpeedtestPhase.Download : SpeedtestPhase.Idle);
                n.DownBps = test ? 100000000 : 1000;
                j.Update(n, T.AddSeconds(i), 1, out h);
            }
            var d = j.Update(n, T.AddMinutes(1), 1, out h);
            Check(d.MinuteDown <= 1000 && d.Down <= 1000, "R04: speedtest_minute_exclusion failed (MinuteDown=" + d.MinuteDown + ", Down=" + d.Down + ")");
        }
        SetSpeedtestPhase(SpeedtestPhase.Idle);

        // Проверка пограничного такта (boundaryTickPending) после завершения замера
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 50000000 };
            typeof(SpeedtestRunner).GetField("boundaryTickPending", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(SpeedtestRunner.Default, 1);
            var d = j.Update(n, T, 1, out h);
            Check(d.Down == 0 && d.MinuteDown == 0, "R04: boundary tick immediately after speedtest completion must be excluded");
        }

        // Probe 2 (R12): Гистерезис закрытия lag требует 3 ответа подряд <= 0.9 * pingWarnMs (при 140, 130, 130 lag остаётся открытым)
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(n, T, 1, out h);
            for (int i = 1; i <= 3; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 200 });
            j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(4), Ms = 140 });
            j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(5), Ms = 130 });
            j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(6), Ms = 130 });
            var d = j.Update(n, T.AddSeconds(7), 1, out h);
            Check(d.Lags == 0, "R12: lag_three_consecutive_below_hysteresis failed (closedLags=" + d.Lags + " after 140,130,130)");
            j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(8), Ms = 130 });
            d = j.Update(n, T.AddSeconds(9), 1, out h);
            Check(d.Lags == 1, "R12: third consecutive probe <= 135 ms must close lag");
        }

        // Probe 3 (R03): TryReopenRecentLag не склеивает эпизоды lag через промежуточный internet/gateway/down/resume
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(n, T, 1, out h);
            for (int i = 1; i <= 3; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 200 });
            for (int i = 4; i <= 6; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 50 });
            for (int i = 8; i <= 10; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = -1 });
            j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(11), Ms = 50 });
            for (int i = 12; i <= 14; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 220 });
            for (int i = 15; i <= 17; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 50 });
            var d = j.Update(n, T.AddSeconds(18), 1, out h);
            var events = j.Events(T.Date);
            bool overlap = false;
            foreach (var a in events)
                foreach (var b in events)
                    if (a.Kind == "lag" && b.Kind == "internet" && a.Start <= b.End && a.End >= b.Start)
                        overlap = true;
            Check(!overlap && d.Lags == 2 && d.Outages == 1, "R03: lag_must_not_merge_across_outage failed (Lags=" + d.Lags + ", Outages=" + d.Outages + ", overlap=" + overlap + ")");
        }

        // Probe 4 (R02): История проводного линка и предупреждение о деградации кабеля строго по тому же AdapterGuid
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var a = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            var b = new NetInfo { Name = "B", AdapterGuid = "guid-b", LinkBps = 100000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(a, T, 1, out h);
            j.Update(b, T.AddSeconds(1), 1, out h);
            string text, tip;
            bool warning;
            NetUi.ResolveChangeBadge(b, h, null, j.Snapshot(), out text, out tip, out warning);
            Check(!warning && h.WiredLinkMaxSeen == 100000000L, "R02: wired_history_must_be_per_guid failed (warning=" + warning + ", maxSeen=" + h.WiredLinkMaxSeen + ")");
        }

        // Probe 5 (R08): USB Wi-Fi адаптеры классифицируются как Wifi / WifiHotspot, а не UsbTethering
        var wifiKind = NetTransportClassifier.Classify(71, 9, "Wi-Fi", "Realtek 8812BU Wireless LAN 802.11ac USB NIC", "USB\\VID_1234&PID_0001", "RTWlanU", 866700000L, false, "Home", "192.168.1.1");
        Check(wifiKind == NetTransportKind.Wifi, "R08: usb_wifi_is_wifi failed (kind=" + wifiKind + ")");
        var wifiKindIfType6 = NetTransportClassifier.Classify(6, 0, "Беспроводная сеть", "TP-Link Wireless USB Adapter", "USB\\VID_1234&PID_0002", "RTWlanU", 425984000L, false, null, "192.168.1.1");
        Check(wifiKindIfType6 == NetTransportKind.Wifi, "R08: USB wireless adapter with IfType=6 on home router must classify as Wifi");
        var wifiHotspotIfType6 = NetTransportClassifier.Classify(6, 0, "Беспроводная сеть", "TP-Link Wireless USB Adapter", "USB\\VID_1234&PID_0002", "RTWlanU", 425984000L, false, null, "192.168.43.1");
        Check(wifiHotspotIfType6 == NetTransportKind.WifiHotspot, "R08: USB wireless adapter with IfType=6 on phone hotspot must classify as WifiHotspot, not UsbTethering");

        // Probe 6 (R13): NetUi не подставляет state.IspName от чужой IspSignature и не приписывает текущего провайдера прошлым дням без d.Isp
        var oldState = new State { IspName = "OldProvider", IspSignature = "old" };
        var newNet = new NetInfo { Name = "B", AdapterGuid = "guid-b", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Кабель", RouteSignature = "new" };
        string chip = NetUi.FormatConnectionChip(newNet, oldState, null);
        Check(!chip.Contains("OldProvider"), "R13: isp_chip_must_not_reuse_wrong_signature failed (" + chip + ")");
        var oldDay = new DayPeaks { Day = new DateTime(2026, 10, 20), Adapter = "Ethernet", TransportKind = "wired", Isp = null };
        string dayChip = NetUi.FormatDayConnectionChip(oldDay, new State { IspName = "CurrentProvider" });
        Check(!dayChip.Contains("CurrentProvider"), "R13: historical day without d.Isp must not display state.IspName (" + dayChip + ")");

        // Probe 7 (R05): FlushMinute делит на все бодрствующие секунды минуты (включая такты с n == null при отключённом адаптере)
        string gapOut = Path.Combine(output, "minute-gap");
        Directory.CreateDirectory(gapOut);
        using (var j = new NetJournal(gapOut, false, new Config { PingHost = "" }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000000 };
            for (int i = 0; i < 60; i++)
                j.Update(i < 14 ? n : null, T.AddSeconds(i), 1, out h);
            n.DownBps = 0;
            j.Update(n, T.AddMinutes(1), 1, out h);
            double avg = j.ReadDay(T.Date).AvgDown[12 * 60];
            Check(Math.Abs(avg - 14000000.0 / 60.0) < 1.0, "R05: minute_average_includes_disconnected_time failed (avg=" + avg + ")");
        }

        // Probe 8 (R06): События, начавшиеся до полуночи и закрывшиеся после 00:00, начисляются дню Start.Date
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            DateTime start = T.Date.AddHours(23).AddMinutes(59).AddSeconds(50);
            j.Update(n, start, 1, out h);
            for (int i = 1; i <= 3; i++) j.ApplyProbe(n, new Pinger.Result { At = start.AddSeconds(i), Ms = 200 });
            DateTime next = T.Date.AddDays(1);
            j.Update(n, next, 1, out h);
            for (int i = 1; i <= 3; i++) j.ApplyProbe(n, new Pinger.Result { At = next.AddSeconds(i), Ms = 50 });
            var days = j.Snapshot();
            var prev = days.Find(d => d.Day == T.Date);
            var today = days.Find(d => d.Day == next);
            int oldEvents = j.Events(T.Date).FindAll(e => e.Kind == "lag").Count;
            Check(prev.Lags == oldEvents && prev.Lags == 1 && today.Lags == 0,
                "R06: midnight_event_counter_matches_event_day failed (prev.Lags=" + prev.Lags + ", today.Lags=" + today.Lags + ")");
        }

        Console.WriteLine("PASS: Reviewer 8 Probes (R02, R03, R04, R05, R06, R08, R12, R13)");
    }

    // 14. R07: Loopback HTTP пробы для IspResolver (смена маршрута в полёте), SpeedtestRunner (Cancel и завершение по бюджету времени) и конкурентного State.Save
    sealed class LoopbackWebFactory : IWebRequestCreate
    {
        readonly Func<int> portProvider;
        readonly Func<Uri, WebRequest> customFactory;
        public LoopbackWebFactory(Func<int> portProvider, Func<Uri, WebRequest> customFactory = null)
        {
            this.portProvider = portProvider;
            this.customFactory = customFactory;
        }
        public WebRequest Create(Uri uri)
        {
            if (customFactory != null)
            {
                WebRequest customReq = customFactory(uri);
                if (customReq != null) return customReq;
            }
            int port = portProvider();
            var r = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + uri.PathAndQuery);
            r.Proxy = null;
            return r;
        }
    }

    sealed class LoopbackServer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        public readonly ManualResetEvent Arrived = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        readonly Thread thread;
        public readonly int Port;

        public LoopbackServer(string responseBody)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(() =>
            {
                try
                {
                    using (var client = listener.AcceptTcpClient())
                    using (var stream = client.GetStream())
                    {
                        stream.ReadTimeout = 4000;
                        var reader = new StreamReader(stream, Encoding.ASCII);
                        string line;
                        do { line = reader.ReadLine(); } while (!string.IsNullOrEmpty(line));
                        Arrived.Set();
                        Release.WaitOne(4000);
                        byte[] content = Encoding.UTF8.GetBytes(responseBody);
                        byte[] head = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + content.Length + "\r\n\r\n");
                        stream.Write(head, 0, head.Length);
                        stream.Write(content, 0, content.Length);
                    }
                }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            thread.Start();
        }

        public void Dispose()
        {
            Release.Set();
            listener.Stop();
            thread.Join(5000);
            Arrived.Dispose();
            Release.Dispose();
        }
    }

    static int currentIpwhoPort;
    static int currentCloudflarePort;
    static Func<Uri, WebRequest> customCloudflareFactory;
    static bool prefixesRegistered;

    static void EnsureLoopbackPrefixes()
    {
        if (prefixesRegistered) return;
        WebRequest.RegisterPrefix("https://ipwho.is/", new LoopbackWebFactory(() => currentIpwhoPort));
        WebRequest.RegisterPrefix("https://speed.cloudflare.com/", new LoopbackWebFactory(() => currentCloudflarePort, uri => customCloudflareFactory != null ? customCloudflareFactory(uri) : null));
        prefixesRegistered = true;
    }

    static void RunR07LoopbackHttpAndConcurrencyTests(string output)
    {
        Directory.CreateDirectory(output);
        EnsureLoopbackPrefixes();

        // 1. IspResolver: смена маршрута A -> B во время полёта HTTP-запроса A
        using (var server = new LoopbackServer("{\"success\":true,\"country_code\":\"UA\",\"connection\":{\"isp\":\"Provider A\",\"org\":\"Provider A\",\"asn\":123}}"))
        {
            currentIpwhoPort = server.Port;
            using (var resolver = new IspResolver(new State(), false))
            {
                var a = new NetInfo { RouteSignature = "route-A", TransportKind = NetTransportKind.WiredEthernet };
                var b = new NetInfo { RouteSignature = "route-B", TransportKind = NetTransportKind.WiredEthernet };
                resolver.Apply(a);
                Check(server.Arrived.WaitOne(2500), "R07: local ipwho.is request did not arrive");
                resolver.Apply(b);
                server.Release.Set();
                FieldInfo busyField = typeof(IspResolver).GetField("busy", BindingFlags.Instance | BindingFlags.NonPublic);
                Until(() => (int)busyField.GetValue(resolver) == 0, "R07_isp_busy_reset");
                typeof(IspResolver).GetField("pendingSinceUtc", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(resolver, DateTime.UtcNow.AddSeconds(-10));
                resolver.Apply(b);
                DateTime retry = (DateTime)typeof(IspResolver).GetField("nextRetryUtc", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(resolver);
                var cached = (IspResolver.IspResult)typeof(IspResolver).GetField("current", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(resolver);
                bool failed = cached.Signature == "route-A" && retry > DateTime.UtcNow.AddHours(5) && b.IspName == null;
                Check(!failed && cached.Signature != "route-A", "R07: stale response for route-A must not overwrite cache or block route-B for 6h");
            }
        }

        // 2. SpeedtestRunner: мгновенная отмена зависшего HTTP-запроса (Cancel < 50 мс)
        using (var server = new LoopbackServer(""))
        {
            currentCloudflarePort = server.Port;
            var runner = new SpeedtestRunner();
            runner.Start(new NetInfo { TransportKind = NetTransportKind.UsbTethering }, null, null);
            Check(server.Arrived.WaitOne(2500), "R07: local speedtest request did not arrive");
            var sw = Stopwatch.StartNew();
            runner.Cancel();
            double cancelMs = sw.Elapsed.TotalMilliseconds;
            FieldInfo runningField = typeof(SpeedtestRunner).GetField("running", BindingFlags.Instance | BindingFlags.NonPublic);
            Until(() => (int)runningField.GetValue(runner) == 0, "R07_speedtest_cancel_stop");
            Check(cancelMs < 50.0 && runner.Snapshot().Phase == SpeedtestPhase.Cancelled,
                "R07: SpeedtestRunner.Cancel must abort in-flight request cleanly (cancelMs=" + cancelMs.ToString("F2") + ")");
        }

        // 3. SpeedtestRunner: штатное завершение при срабатывании req.Abort() по бюджету времени DlDurationMs/UlDurationMs (Done вместо Error)
        using (var budgetServer = new StreamBudgetServer())
        {
            currentCloudflarePort = budgetServer.Port;
            var runner = new SpeedtestRunner { PingProbeCount = 2, DlDurationMs = 120, UlDurationMs = 120, ParallelStreams = 4, DlChunkBytes = 262144, UlInitialChunkBytes = 65536 };
            runner.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Кабель", IspName = "ProviderA" }, null, null);
            FieldInfo runningField = typeof(SpeedtestRunner).GetField("running", BindingFlags.Instance | BindingFlags.NonPublic);
            Until(() => (int)runningField.GetValue(runner) == 0, "R07_speedtest_budget_done");
            var snap = runner.Snapshot();
            Check(snap.Phase == SpeedtestPhase.Done && snap.DownBps > 0,
                "R07: SpeedtestRunner hitting DlDurationMs time budget must complete as Done, not Error (phase=" + snap.Phase + ", err=" + snap.Error + ")");
        }

        // 4. Конкурентный State.Save из нескольких потоков
        string statePath = Path.Combine(output, "concurrent-state.json");
        var state = State.Load(statePath);
        int errors = 0;
        var threads = new Thread[4];
        for (int t = 0; t < threads.Length; t++)
        {
            int idx = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 15; i++)
                    {
                        state.SaveIsp("ProviderA-" + idx, "AS64500", "UA", false, "sig-" + idx, "2026-11-15T00:00:00Z");
                        state.SaveSpeedtest(50000000 + i, 20000000 + i, 25, 3, 25.5, "Кабель · ProviderA", "2026-11-15T00:00:00Z");
                    }
                }
                catch
                {
                    Interlocked.Increment(ref errors);
                }
            }) { IsBackground = true };
            threads[t].Start();
        }
        for (int t = 0; t < threads.Length; t++) threads[t].Join(5000);
        Check(errors == 0 && File.Exists(statePath), "R07: concurrent State.Save calls must be thread-safe without IOException");
        var reloadedState = State.Load(statePath);
        Check(!string.IsNullOrEmpty(reloadedState.IspName) && reloadedState.LastTestDownBps > 0, "R07: concurrently saved state.json must remain valid JSON");

        Console.WriteLine("PASS: R07 (Loopback IspResolver inflight route switch, Speedtest cancel & budget abort, concurrent State.Save)");
    }

    sealed class StreamBudgetServer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Thread thread;
        volatile bool stopped;
        int upCount;
        public readonly int Port;

        public StreamBudgetServer()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(() =>
            {
                while (!stopped)
                {
                    try
                    {
                        var client = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
                    }
                    catch { break; }
                }
            }) { IsBackground = true };
            thread.Start();
        }

        void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                {
                    stream.ReadTimeout = 4000;
                    stream.WriteTimeout = 4000;
                    var lineBuf = new StringBuilder();
                    string reqLine = null;
                    int contentLen = 0;
                    while (true)
                    {
                        int b = stream.ReadByte();
                        if (b < 0) return;
                        if (b == 10)
                        {
                            string l = lineBuf.ToString().TrimEnd('\r');
                            lineBuf.Length = 0;
                            if (reqLine == null) reqLine = l;
                            else if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                contentLen = int.Parse(l.Substring(15).Trim());
                            if (l.Length == 0) break;
                        }
                        else lineBuf.Append((char)b);
                    }

                    if (reqLine.Contains("bytes=0"))
                    {
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                        stream.Write(head, 0, head.Length);
                    }
                    else if (reqLine.Contains("__down"))
                    {
                        byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\nContent-Length: 2000000\r\n\r\n");
                        stream.Write(head, 0, head.Length);
                        byte[] chunk = new byte[16384];
                        for (int i = 0; i < 40 && !stopped; i++)
                        {
                            stream.Write(chunk, 0, chunk.Length);
                            Thread.Sleep(20);
                        }
                    }
                    else if (reqLine.Contains("__up"))
                    {
                        int idx = Interlocked.Increment(ref upCount);
                        byte[] drain = new byte[16384];
                        int remaining = contentLen;
                        while (remaining > 0 && !stopped)
                        {
                            int n = stream.Read(drain, 0, Math.Min(drain.Length, remaining));
                            if (n <= 0) break;
                            remaining -= n;
                        }
                        if (idx <= 4)
                        {
                            Thread.Sleep(20);
                            byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\nContent-Length: 2\r\n\r\nok");
                            stream.Write(head, 0, head.Length);
                        }
                        else
                        {
                            for (int i = 0; i < 20 && !stopped; i++)
                                Thread.Sleep(20);
                        }
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            stopped = true;
            listener.Stop();
            thread.Join(2000);
        }
    }

    // 15. R09 и R10: Честный MeasuredAtUtc = null для источников без метки времени и явное отображение Cancelled/Error в UI
    static void CollectAllTexts(DependencyObject root, List<string> texts)
    {
        if (root == null) return;
        var tb = root as TextBlock;
        if (tb != null)
        {
            if (!string.IsNullOrEmpty(tb.Text))
                texts.Add(tb.Text);
            if (tb.Inlines != null && tb.Inlines.Count > 0)
            {
                var sb = new StringBuilder();
                foreach (var inl in tb.Inlines)
                {
                    var run = inl as System.Windows.Documents.Run;
                    if (run != null && !string.IsNullOrEmpty(run.Text))
                        sb.Append(run.Text);
                }
                if (sb.Length > 0)
                    texts.Add(sb.ToString());
            }
        }
        var panel = root as Panel;
        if (panel != null)
        {
            foreach (UIElement child in panel.Children)
                CollectAllTexts(child, texts);
            return;
        }
        var border = root as Border;
        if (border != null && border.Child != null)
        {
            CollectAllTexts(border.Child, texts);
            return;
        }
        var sv = root as ScrollViewer;
        if (sv != null && sv.Content is DependencyObject)
        {
            CollectAllTexts((DependencyObject)sv.Content, texts);
            return;
        }
        var cc = root as ContentControl;
        if (cc != null && cc.Content is DependencyObject)
        {
            CollectAllTexts((DependencyObject)cc.Content, texts);
            return;
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            CollectAllTexts(VisualTreeHelper.GetChild(root, i), texts);
    }

    static void RunR09AndR10SensorAndUiStateTests(string output)
    {
        Directory.CreateDirectory(output);

        // R09: В CpuTempSensor источники без собственной метки времени (HWiNFO/AIDA64/Core Temp) не фабрикуют MeasuredAtUtc
        string sensorName;
        DateTime? measuredUtc;
        double? badTemp = LocalSensorSnapshot.Parse("{}", "S-1-5-21-test", At, out sensorName, out measuredUtc);
        Check(badTemp == null && measuredUtc == null, "R09: missing timestamp in LocalSensorSnapshot must yield MeasuredAtUtc == null");

        // R10: Проверка явного отображения SpeedtestPhase.Cancelled и SpeedtestPhase.Error в Card и PeakJournal
        var cfg = new Config { PingHost = "" };
        var state = new State
        {
            LastTestDownBps = 85000000,
            LastTestUpBps = 12000000,
            LastTestPingMs = 35,
            LastTestAtUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")
        };
        using (var journal = new NetJournal(output, false, cfg))
        {
            DateTime now = DateTime.Now;
            var net = new NetInfo
            {
                Name = "Ethernet",
                AdapterGuid = "{GUID-1}",
                TransportKind = NetTransportKind.WiredEthernet,
                TransportLabel = "Кабель",
                IspName = "ProviderA",
                LinkBps = 1000000000L,
                DownBps = 2000000,
                UpBps = 500000
            };
            NetHealth h;
            var td = journal.Update(net, now, 1.0, out h);
            // Даже если за сегодня уже был записан успешный замер в журнал и state.json:
            journal.RecordSpeedtest(85000000, 12000000, 35, 4, 28.8, "Кабель · ProviderA", now);
            td = journal.Update(net, now.AddSeconds(1), 1.0, out h);

            var sample = FakeSample();
            sample.Cpu.Cores = new double[] { 25.0 };
            sample.CpuHistory = new double[] { 25.0 };
            sample.GpuHistory = new double[] { 20.0 };
            sample.NetDownHistory = new double[] { 2000000.0 };
            sample.NetUpHistory = new double[] { 500000.0 };
            net.Today = td;
            net.Health = h;
            sample.Net = net;
            sample.NetworkHealth = h;
            sample.NetworkDay = td;

            // Cancelled с частичным DownBps > 0
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot
            {
                Phase = SpeedtestPhase.Cancelled,
                DownBps = 45000000,
                PingMs = 28,
                UsedMb = 14.4,
                CompletedAt = DateTime.Now
            });

            var actions = new CardActions { Journal = () => journal };
            var card = new Card(sample, Theme.Resolve("dark"), state, cfg, actions, null);
            var cardTexts = new List<string>();
            CollectAllTexts(card.Root, cardTexts);
            Check(cardTexts.Exists(x => x.Contains("Замер остановлен")),
                "R10: Card must explicitly show 'Замер остановлен' when phase is Cancelled even if partial DownBps > 0 and state has previous test");
            Check(!cardTexts.Exists(x => x.IndexOf("эко", StringComparison.OrdinalIgnoreCase) >= 0),
                "Card must not contain any residual Eco-mode mentions");

            var pj = new PeakJournal(Theme.Resolve("dark"), cfg, null, journal, state);
            var pjTexts = new List<string>();
            CollectAllTexts(pj.Root, pjTexts);
            Check(pjTexts.Exists(x => x.Contains("Замер остановлен")),
                "R10: PeakJournal must explicitly show 'Замер остановлен' chip when phase is Cancelled even if td.TestDown > 0");
            Check(!pjTexts.Exists(x => x.IndexOf("эко", StringComparison.OrdinalIgnoreCase) >= 0),
                "PeakJournal must not contain any residual Eco-mode mentions");

            // Error с частичным DownBps > 0
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot
            {
                Phase = SpeedtestPhase.Error,
                DownBps = 30000000,
                Error = "Сервер недоступен",
                CompletedAt = DateTime.Now
            });
            card = new Card(sample, Theme.Resolve("dark"), state, cfg, actions, null);
            cardTexts.Clear();
            CollectAllTexts(card.Root, cardTexts);
            Check(cardTexts.Exists(x => x.Contains("Ошибка замера")),
                "R10: Card must explicitly show 'Ошибка замера' when phase is Error even if partial DownBps > 0");

            var pjErr = new PeakJournal(Theme.Resolve("dark"), cfg, null, journal, state);
            pjTexts.Clear();
            CollectAllTexts(pjErr.Root, pjTexts);
            Check(pjTexts.Exists(x => x.Contains("Ошибка замера")),
                "R10: PeakJournal must explicitly show 'Ошибка замера' chip when phase is Error");

            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Idle });
        }

        Console.WriteLine("PASS: R09 & R10 (CpuTempSensor null timestamp discipline & explicit Cancelled/Error Speedtest UI states)");
    }

    // 16. R02, R04, R05, R13, R17: Все 9 дополнительных граничных проб повторного ревью (AdditionalProbes.cs) + сохранность словарей при санитизации
    sealed class AdditionalProbeServer : IDisposable
    {
        public readonly ManualResetEvent Stall = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Thread thread;
        public readonly int Port;
        public readonly string Mode;
        public int ActiveStreams;
        public int MaxConcurrentStreams;
        public volatile bool SawExpect100Continue;

        public AdditionalProbeServer(string mode)
        {
            Mode = mode;
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var c = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(_ => Handle(c));
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            thread.Start();
        }

        void UpdateMaxStreams(int cur)
        {
            while (true)
            {
                int prev = MaxConcurrentStreams;
                if (cur <= prev || Interlocked.CompareExchange(ref MaxConcurrentStreams, cur, prev) == prev)
                    break;
            }
        }

        void Handle(TcpClient c)
        {
            int curActive = Interlocked.Increment(ref ActiveStreams);
            UpdateMaxStreams(curActive);
            try
            {
                using (c)
                using (var s = c.GetStream())
                {
                    s.ReadTimeout = 10000;
                    var line = new StringBuilder();
                    string request = null;
                    int length = 0;
                    while (true)
                    {
                        int b = s.ReadByte();
                        if (b < 0) return;
                        if (b == 10)
                        {
                            string l = line.ToString().TrimEnd('\r');
                            line.Length = 0;
                            if (request == null) request = l;
                            else if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(l.Substring(15).Trim());
                            else if (l.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase) && l.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                                SawExpect100Continue = true;
                            if (l.Length == 0) break;
                        }
                        else line.Append((char)b);
                    }
                    if (request.Contains("__up"))
                    {
                        byte[] buf = new byte[65536];
                        while (length > 0)
                        {
                            int n = s.Read(buf, 0, Math.Min(length, buf.Length));
                            if (n <= 0) break;
                            length -= n;
                        }
                    }
                    if (Mode == "isp")
                    {
                        Send(s, "{\"success\":true,\"ip\":\"203.0.113.77\",\"country_code\":\"UA\",\"connection\":{\"isp\":\"ProbeProvider\",\"asn\":123}}");
                        return;
                    }
                    if (request.Contains("bytes=0") || request.Contains("__up"))
                    {
                        if (request.Contains("__up") && Mode == "multistream")
                            Thread.Sleep(25);
                        Send(s, "");
                        return;
                    }
                    if (Mode == "stall")
                    {
                        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2000000\r\nConnection: close\r\n\r\n");
                        s.Write(h, 0, h.Length);
                        Stall.Set();
                        Release.WaitOne(10000);
                        return;
                    }
                    if (Mode == "multistream")
                    {
                        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2097152\r\nConnection: close\r\n\r\n");
                        s.Write(h, 0, h.Length);
                        byte[] data = new byte[65536];
                        for (int n = 0; n < 2097152; )
                        {
                            int count = Math.Min(data.Length, 2097152 - n);
                            s.Write(data, 0, count);
                            n += count;
                            Thread.Sleep(4);
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                Interlocked.Decrement(ref ActiveStreams);
            }
        }

        static void Send(Stream s, string body)
        {
            byte[] b = Encoding.UTF8.GetBytes(body);
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + b.Length + "\r\nConnection: close\r\n\r\n");
            s.Write(h, 0, h.Length);
            s.Write(b, 0, b.Length);
        }

        public void Dispose()
        {
            Release.Set();
            listener.Stop();
            thread.Join(1000);
        }
    }

    static NetInfo MakeProbeNet(string guid, long link)
    {
        return new NetInfo
        {
            Name = "Ethernet-" + guid,
            AdapterGuid = guid,
            LinkBps = link,
            DownBps = 1000,
            TransportKind = NetTransportKind.WiredEthernet,
            TransportLabel = "Cable",
            RouteSignature = guid + "-route"
        };
    }

    static void RunReviewerAdditionalNineProbesTests(string output)
    {
        Directory.CreateDirectory(output);
        EnsureLoopbackPrefixes();
        DateTime T = new DateTime(2026, 11, 14, 12, 0, 0);
        var cfg = new Config { PingHost = "", PingWarnMs = 150 };
        NetHealth h;
        var a = MakeProbeNet("A", 1000000000L);
        var b = MakeProbeNet("B", 100000000L);

        // 1. R02_guid_history_survives_restart (+ preservation across NetworkLogSanitizer)
        string guidDir = Path.Combine(output, "guid-restart");
        using (var j = new NetJournal(guidDir, false, cfg))
        {
            j.Update(a, T, 1, out h);
            j.Update(b, T.AddSeconds(1), 1, out h);
        }
        using (var j = new NetJournal(guidDir, false, cfg))
        {
            a.LinkBps = 100000000L;
            j.Update(a, T.AddSeconds(2), 1, out h);
            Check(h.WiredLinkMaxSeen == 1000000000L, "R02_guid_history_survives_restart failed: maxSeen=" + h.WiredLinkMaxSeen);
        }
        // Проверим также, что прогон NetworkLogSanitizer сохраняет словари физических адаптеров в days.json
        string eventsPath = Path.Combine(guidDir, "events.csv");
        if (!File.Exists(eventsPath))
            File.WriteAllText(eventsPath, "start;end;kind;bad;text\r\n", new UTF8Encoding(false));
        NetworkLogSanitizer.Run(guidDir, Path.Combine(output, "guid-restart-backup"));
        using (var j = new NetJournal(guidDir, false, cfg))
        {
            j.Update(a, T.AddSeconds(3), 1, out h);
            Check(h.WiredLinkMaxSeen == 1000000000L, "R02: NetworkLogSanitizer must preserve per-GUID history in days.json (maxSeen=" + h.WiredLinkMaxSeen + ")");
            j.Update(b, T.AddSeconds(4), 1, out h);
            Check(h.WiredLinkMaxSeen == 100000000L && h.LinkMaxSeen == 100000000L, "R02: Adapter B must keep its own 100 Mbps maxSeen after restart & sanitize");
        }

        // 2. R13_same_adapter_new_route
        using (var j = new NetJournal(null, false, cfg))
        {
            var aIsp = MakeProbeNet("A", 1000000000L);
            aIsp.IspName = "OldProvider";
            aIsp.RouteSignature = "old";
            j.Update(aIsp, T, 1, out h);
            var n = MakeProbeNet("A", 100000000L);
            n.RouteSignature = "new";
            var d = j.Update(n, T.AddSeconds(1), 1, out h);
            string chip = NetUi.FormatConnectionChip(n, new State { IspName = "OldProvider", IspSignature = "old" }, d);
            Check(!chip.Contains("OldProvider"), "R13_same_adapter_new_route failed: " + chip);
        }

        // 3. R04_queued_test_rtt_excluded
        using (var j = new NetJournal(null, false, cfg))
        {
            var n = MakeProbeNet("A", 1000000000L);
            j.Update(n, T, 1, out h);
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Download });
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Done });
            for (int i = 1; i <= 3; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 300 });
            for (int i = 4; i <= 6; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 10 });
            var d = j.Update(n, T.AddSeconds(7), 1, out h);
            Check(d.Lags == 0, "R04_queued_test_rtt_excluded failed: closedLags=" + d.Lags);
        }
        SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Idle });

        // 4. R04_cancel_before_worker_finishes
        using (var j = new NetJournal(null, false, cfg))
        {
            var n = MakeProbeNet("cancel-boundary", 1000000000L);
            j.Update(n, T, 1, out h);
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Download });
            SpeedtestRunner.Default.Cancel();
            n.DownBps = 100000000;
            var d = j.Update(n, T.AddSeconds(1), 1, out h);
            Check(d.Down <= 1000, "R04_cancel_before_worker_finishes failed: organicSecondPeak=" + d.Down);
        }
        SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Idle });

        // 5. R05_fully_observed_disconnected_minute
        using (var j = new NetJournal(Path.Combine(output, "idle-minute"), false, cfg))
        {
            for (int i = 0; i <= 60; i++) j.Update(null, T.AddSeconds(i), 1, out h);
            double avg = j.ReadDay(T.Date).AvgDown[720];
            Check(!double.IsNaN(avg) && avg == 0, "R05_fully_observed_disconnected_minute failed: avg=" + avg);
        }

        // 6 & 7. R17: speedtest_download_deadline & cancel_stalled_body (многопоточная отмена < 50 мс)
        FieldInfo runningField = typeof(SpeedtestRunner).GetField("running", BindingFlags.NonPublic | BindingFlags.Instance);
        using (var server = new AdditionalProbeServer("stall"))
        {
            currentCloudflarePort = server.Port;
            var runner = new SpeedtestRunner { PingProbeCount = 2, ParallelStreams = 6, DlDurationMs = 250, UlDurationMs = 250 };
            runner.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            Check(server.Stall.WaitOne(3000), "R17: stall server not reached");
            Until(() => server.MaxConcurrentStreams >= 4, "R17_stall_parallel_streams");
            Thread.Sleep(350);
            var phase = runner.Snapshot().Phase;
            Check(phase != SpeedtestPhase.Download, "R17: speedtest_download_deadline failed (phase=" + phase + ")");
            var sw = Stopwatch.StartNew();
            runner.Cancel();
            double cancelCallMs = sw.Elapsed.TotalMilliseconds;
            Until(() => (int)runningField.GetValue(runner) == 0, "R17_cancel_stalled_body");
            Check(cancelCallMs < 50.0 && sw.ElapsedMilliseconds < 500, "R17: cancel_stalled_body failed (cancelCallMs=" + cancelCallMs.ToString("F2") + ", totalMs=" + sw.ElapsedMilliseconds + ")");
        }

        // 8. R17: Многопоточный безлимитный замер (>= 4 параллельных потоков, Expect100Continue == false, трафик > 5 МБ без старого 3 МБ лимита)
        using (var server = new AdditionalProbeServer("multistream"))
        {
            currentCloudflarePort = server.Port;
            var probeReq = SpeedtestRunner.CreateRequest("https://speed.cloudflare.com/__up", 2000);
            Check(probeReq.KeepAlive && probeReq.ServicePoint != null && !probeReq.ServicePoint.Expect100Continue && !probeReq.ServicePoint.UseNagleAlgorithm && probeReq.ServicePoint.ConnectionLimit >= 24 && probeReq.ServicePoint.ReceiveBufferSize >= 65536,
                "SpeedtestRunner.CreateRequest must configure KeepAlive, Expect100Continue=false, UseNagleAlgorithm=false, ConnectionLimit>=24, ReceiveBufferSize>=65536");

            var runner = new SpeedtestRunner
            {
                PingProbeCount = 3,
                ParallelStreams = 6,
                DlDurationMs = 350,
                UlDurationMs = 350,
                DlChunkBytes = 2097152,
                UlInitialChunkBytes = 262144,
                UlMaxChunkBytes = 2097152
            };
            runner.Start(new NetInfo { TransportKind = NetTransportKind.UsbTethering, TransportLabel = "USB-модем", IspName = "ProviderA" }, null, null);
            Until(() => (int)runningField.GetValue(runner) == 0, "R17_multistream_complete");
            var s = runner.Snapshot();
            Check(s.Phase == SpeedtestPhase.Done && s.DownBps > 0 && s.UpBps > 0 && s.PingMs > 0,
                "R17: multistream speedtest must complete as Done with positive DownBps/UpBps/PingMs (phase=" + s.Phase + ", err=" + s.Error + ")");
            Check(server.MaxConcurrentStreams >= 4,
                "R17: multistream speedtest must use >= 4 parallel connections (maxConcurrent=" + server.MaxConcurrentStreams + ")");
            Check(!server.SawExpect100Continue,
                "R17: POST /__up requests must not send Expect: 100-continue header");
            Check(s.UsedMb * 1024.0 * 1024.0 > 4000000.0,
                "R17: unlimited multistream speedtest must not be capped at legacy 3 MB limit (usedMb=" + s.UsedMb.ToString("F2") + ")");
        }

        // 9. raw_public_ip_not_persisted
        using (var server = new AdditionalProbeServer("isp"))
        {
            currentIpwhoPort = server.Port;
            var state = new State { FilePath = Path.Combine(output, "isp-state.json") };
            FieldInfo busyField = typeof(IspResolver).GetField("busy", BindingFlags.NonPublic | BindingFlags.Instance);
            using (var resolver = new IspResolver(state, false))
            {
                resolver.Apply(MakeProbeNet("canary", 1000000000L));
                Until(() => (int)busyField.GetValue(resolver) == 0, "R17_isp_canary_done");
                string json = File.ReadAllText(state.FilePath);
                Check(!json.Contains("203.0.113.77") && json.Contains("ProbeProvider"),
                    "raw_public_ip_not_persisted failed: json=" + json);
            }
        }

        Console.WriteLine("PASS: Reviewer Additional 9 Probes (R02, R04, R05, R13, R17 & IP privacy)");
    }

    // 17. R04 и R17: Финальные граничные пробы дельта-ревью (FinalEdgeProbes.cs)
    sealed class FinalEdgeProbeServer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Thread thread;
        public readonly ManualResetEvent Arrived = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public readonly int Port;
        public readonly string Mode;
        public long ResponseBytes;
        public long UploadedBytes;
        public long AckedUploadBytes;
        public int Requests;
        public int ActiveDownStreams;
        public int UploadChunksCount;

        public FinalEdgeProbeServer(string mode)
        {
            Mode = mode;
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var c = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(_ => Handle(c));
                    }
                }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true };
            thread.Start();
        }

        void Handle(TcpClient c)
        {
            try
            {
                using (c)
                using (var s = c.GetStream())
                {
                    if (Mode == "network-error")
                    {
                        c.LingerState = new LingerOption(true, 0);
                        return;
                    }
                    s.ReadTimeout = 5000;
                    s.WriteTimeout = 5000;
                    var line = new StringBuilder();
                    string request = null;
                    int length = 0;
                    while (true)
                    {
                        int b = s.ReadByte();
                        if (b < 0) return;
                        if (b == 10)
                        {
                            string l = line.ToString().TrimEnd('\r');
                            line.Length = 0;
                            if (request == null) request = l;
                            else if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(l.Substring(15).Trim());
                            if (l.Length == 0) break;
                        }
                        else line.Append((char)b);
                    }
                    Interlocked.Increment(ref Requests);
                    byte[] buf = new byte[16384];
                    if (request.Contains("__up"))
                    {
                        int ulIdx = Interlocked.Increment(ref UploadChunksCount);
                        int reqLen = length;
                        while (length > 0)
                        {
                            int n = s.Read(buf, 0, Math.Min(length, buf.Length));
                            if (n <= 0) break;
                            length -= n;
                            Interlocked.Add(ref UploadedBytes, n);
                        }
                        if (Mode == "upload-ack-pace")
                        {
                            if (ulIdx <= 4)
                            {
                                Thread.Sleep(160);
                                Interlocked.Add(ref AckedUploadBytes, reqLen);
                            }
                            else
                            {
                                // Следующая волна чанков остаётся неподтверждённой в буфере до дедлайна UlDurationMs
                                Release.WaitOne(2000);
                                return;
                            }
                        }
                    }
                    bool ping = request.Contains("bytes=0");
                    bool up = request.Contains("__up");
                    if (!ping && !up && Mode == "multi-cancel")
                    {
                        byte[] hStall = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 10000000\r\nConnection: close\r\n\r\n");
                        s.Write(hStall, 0, hStall.Length);
                        s.Write(buf, 0, 1024);
                        Interlocked.Increment(ref ActiveDownStreams);
                        try
                        {
                            Arrived.Set();
                            Release.WaitOne(5000);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref ActiveDownStreams);
                        }
                        return;
                    }
                    int size = ping
                        ? (Mode == "ping-large" ? 1000000 : Mode == "ping-trickle" ? 100 : 0)
                        : up ? (Mode == "upload-response-large" ? 4000000 : 0) : 131072;
                    byte[] head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: " + size + "\r\nConnection: close\r\n\r\n");
                    s.Write(head, 0, head.Length);
                    Arrived.Set();
                    for (int sent = 0; sent < size; )
                    {
                        int count = Mode == "ping-trickle" && ping ? 1 : Math.Min(buf.Length, size - sent);
                        s.Write(buf, 0, count);
                        sent += count;
                        Interlocked.Add(ref ResponseBytes, count);
                        if (Mode == "ping-trickle" && ping && Release.WaitOne(100)) break;
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Release.Set();
            listener.Stop();
            thread.Join(1000);
        }
    }

    static void RunFinalEdgeProbesTests(string output)
    {
        Directory.CreateDirectory(output);
        EnsureLoopbackPrefixes();
        DateTime t = new DateTime(2026, 11, 15, 12, 0, 0);
        NetHealth h;
        var n = new NetInfo
        {
            Name = "A",
            AdapterGuid = "A",
            LinkBps = 1000000000,
            DownBps = 1000,
            TransportKind = NetTransportKind.WiredEthernet
        };
        SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Idle });

        // 1. R04_delayed_rtt_after_boundary + штатная детекция реального lag после завершения окна Speedtest
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            j.Update(n, t, 1, out h);
            j.ApplyProbe(n, new Pinger.Result { At = t.AddSeconds(1), Ms = 200 });
            j.ApplyProbe(n, new Pinger.Result { At = t.AddSeconds(2), Ms = 200 });
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Download });
            j.Update(n, t.AddSeconds(3), 1, out h);
            var delayed = new Pinger.Result { At = t.AddSeconds(3.5), Ms = 300 };
            SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Done });
            j.Update(n, t.AddSeconds(4), 1, out h);
            j.ApplyProbe(n, delayed);
            for (int i = 5; i <= 7; i++) j.ApplyProbe(n, new Pinger.Result { At = t.AddSeconds(i), Ms = 10 });
            var d = j.Update(n, t.AddSeconds(8), 1, out h);
            Check(d.Lags == 0, "R04_delayed_rtt_after_boundary failed: closedLags=" + d.Lags);

            // Реальная серия из 3 высоких ответов уже после завершения окна Speedtest должна штатно открывать и закрывать lag
            for (int i = 9; i <= 11; i++) j.ApplyProbe(n, new Pinger.Result { At = t.AddSeconds(i), Ms = 220 });
            for (int i = 12; i <= 14; i++) j.ApplyProbe(n, new Pinger.Result { At = t.AddSeconds(i), Ms = 10 });
            d = j.Update(n, t.AddSeconds(15), 1, out h);
            Check(d.Lags == 1, "R04 post-speedtest genuine 3-high-RTT series must still be detected as lag (closedLags=" + d.Lags + ")");
        }
        SpeedtestRunner.Default.SetSnapshot(new SpeedtestSnapshot { Phase = SpeedtestPhase.Idle });

        // 2 & 3. R17_ping-large & R17_upload-response-large (защитные капы 256 Б на тела ответов ping и upload 200 OK)
        FieldInfo runningField = typeof(SpeedtestRunner).GetField("running", BindingFlags.Instance | BindingFlags.NonPublic);
        foreach (string mode in new[] { "ping-large", "upload-response-large" })
        {
            using (var server = new FinalEdgeProbeServer(mode))
            {
                currentCloudflarePort = server.Port;
                var r = new SpeedtestRunner
                {
                    PingProbeCount = 2,
                    ParallelStreams = 2,
                    DlDurationMs = 120,
                    UlDurationMs = 120,
                    DlChunkBytes = 131072,
                    UlInitialChunkBytes = 65536,
                    UlMaxChunkBytes = 65536
                };
                r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
                var swWait = Stopwatch.StartNew();
                while ((int)runningField.GetValue(r) != 0)
                {
                    if (swWait.ElapsedMilliseconds > 15000) throw new Exception("Timeout: R17_" + mode);
                    Thread.Sleep(5);
                }
                var s = r.Snapshot();
                Check(s.Phase == SpeedtestPhase.Done && s.DownBps > 0 && s.UpBps > 0,
                    "R17_" + mode + " failed: phase=" + s.Phase + ", err=" + s.Error);
            }
        }

        // 4. R17_ping_trickle (завершение фазы Ping по общему дедлайну PingMaxMs)
        using (var server = new FinalEdgeProbeServer("ping-trickle"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner { PingMaxMs = 1500 };
            r.Start(null, null, null);
            Check(server.Arrived.WaitOne(3000), "R17_ping_trickle: ping request did not arrive");
            var sw = Stopwatch.StartNew();
            while (r.Snapshot().Phase == SpeedtestPhase.Ping && sw.ElapsedMilliseconds < 4500)
                Thread.Sleep(25);
            var phase = r.Snapshot().Phase;
            Check(phase != SpeedtestPhase.Ping && sw.ElapsedMilliseconds < 4500,
                "R17_ping_trickle failed: phase remained Ping after " + sw.ElapsedMilliseconds + " ms");
            r.Cancel();
            Until(() => (int)runningField.GetValue(r) == 0, "R17_ping_trickle_stop");
        }

        // 5. Многопоточная отмена Cancel < 50 мс при >= 4 параллельных активных потоках Download
        using (var server = new FinalEdgeProbeServer("multi-cancel"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner { PingProbeCount = 1, ParallelStreams = 6, DlDurationMs = 5000 };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            Until(() => Volatile.Read(ref server.ActiveDownStreams) >= 4, "multi_cancel_4_streams_active");
            var swCancel = Stopwatch.StartNew();
            r.Cancel();
            double cancelElapsedMs = swCancel.Elapsed.TotalMilliseconds;
            Until(() => (int)runningField.GetValue(r) == 0, "multi_cancel_threads_stopped");
            Check(cancelElapsedMs < 50.0 && r.Snapshot().Phase == SpeedtestPhase.Cancelled,
                "Multi-stream Cancel must take < 50 ms and transition to Cancelled (cancelElapsedMs=" + cancelElapsedMs.ToString("F2") + ")");
        }

        // 6. Точность Upload по подтверждённым сервером 200 OK (без завышения от неподтверждённых чанков в SO_SNDBUF)
        using (var server = new FinalEdgeProbeServer("upload-ack-pace"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 4,
                DlDurationMs = 100,
                UlDurationMs = 320,
                DlChunkBytes = 131072,
                UlInitialChunkBytes = 131072,
                UlMaxChunkBytes = 131072
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            Until(() => (int)runningField.GetValue(r) == 0, "upload_ack_pace_done");
            var s = r.Snapshot();
            long acked = Interlocked.Read(ref server.AckedUploadBytes);
            long uploadedRaw = Interlocked.Read(ref server.UploadedBytes);
            // Первая волна (4 * 128 КБ = 524 288 Б) подтверждается через ~160 мс (~3,2 МБ/с), а вторая волна пишется в сокет, но не получает 200 OK до дедлайна
            Check(s.Phase == SpeedtestPhase.Done && acked == 524288 && uploadedRaw > acked,
                "Upload pace test must have 512 KB ACKed and extra unacknowledged bytes in socket (acked=" + acked + ", raw=" + uploadedRaw + ")");
            Check(s.UpBps > 1000000.0 && s.UpBps < 6000000.0,
                "Upload UpBps must be calculated from 200 OK confirmed bytes (~3.2 MB/s), not inflated by unacknowledged SO_SNDBUF writes (got UpBps=" + s.UpBps.ToString("F0") + ")");
        }

        // 7. Явный переход в SpeedtestPhase.Error при сбое сети (обрыв соединения без прогресса)
        using (var server = new FinalEdgeProbeServer("network-error"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner { PingProbeCount = 2, ParallelStreams = 4, DlDurationMs = 200, UlDurationMs = 200 };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            Until(() => (int)runningField.GetValue(r) == 0, "network_error_done");
            var s = r.Snapshot();
            Check(s.Phase == SpeedtestPhase.Error && !string.IsNullOrEmpty(s.Error),
                "Network failure without progress must transition SpeedtestRunner to Error (phase=" + s.Phase + ")");
        }

        Console.WriteLine("PASS: Final Edge Probes (R04_delayed_rtt_after_boundary, R17_ping-large, R17_upload-response-large, R17_ping_trickle, multi-stream Cancel, 200 OK Upload accuracy & Error state)");
    }

    // 18. F01–F06 и синхронизация RateSample: детерминированные loopback-тесты по всем находкам 13-review-speedtest
    sealed class ReviewScenarioServer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly Thread acceptThread;
        readonly List<Thread> workers = new List<Thread>();
        readonly List<TcpClient> clients = new List<TcpClient>();
        public readonly ManualResetEvent Hold = new ManualResetEvent(false);
        public volatile bool Stopped;
        public readonly string Mode;
        public readonly int Port;
        public int DownRequests;
        public int UpRequests;
        public int Acks200;
        public int Failures;
        public long ReceivedUpBytes;

        public ReviewScenarioServer(string mode)
        {
            Mode = mode;
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            acceptThread = new Thread(() =>
            {
                while (!Stopped)
                {
                    try
                    {
                        var c = listener.AcceptTcpClient();
                        var t = new Thread(() => Handle(c)) { IsBackground = true };
                        lock (workers)
                        {
                            clients.Add(c);
                            workers.Add(t);
                        }
                        t.Start();
                    }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }) { IsBackground = true };
            acceptThread.Start();
        }

        static string ReadHeader(NetworkStream s)
        {
            var b = new List<byte>();
            int v;
            while ((v = s.ReadByte()) >= 0)
            {
                b.Add((byte)v);
                int n = b.Count;
                if (n >= 4 && b[n - 4] == 13 && b[n - 3] == 10 && b[n - 2] == 13 && b[n - 1] == 10)
                    break;
                if (n > 16000) throw new IOException("header too large");
            }
            return Encoding.ASCII.GetString(b.ToArray());
        }

        static void SendAscii(NetworkStream s, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            s.Write(bytes, 0, bytes.Length);
        }

        static void SendOk(NetworkStream s)
        {
            SendAscii(s, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
        }

        void Handle(TcpClient c)
        {
            try
            {
                using (c)
                using (var s = c.GetStream())
                {
                    s.ReadTimeout = 6000;
                    s.WriteTimeout = 6000;
                    string h = ReadHeader(s);
                    string line = h.Split('\n')[0];
                    if (line.Contains("bytes=0"))
                    {
                        SendOk(s);
                        return;
                    }
                    if (line.Contains("__down"))
                    {
                        int id = Interlocked.Increment(ref DownRequests);
                        if (Mode == "one-failure" && id == 1)
                        {
                            Interlocked.Increment(ref Failures);
                            SendAscii(s, "HTTP/1.1 503 Busy\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                            return;
                        }
                        if (Mode == "one-failure" && id <= 6)
                            Thread.Sleep(80);
                        if (Mode == "all-fail-after-progress" && id > 6)
                        {
                            Interlocked.Increment(ref Failures);
                            SendAscii(s, "HTTP/1.1 503 Busy\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                            return;
                        }
                        if (Mode == "chunked")
                        {
                            SendAscii(s, "HTTP/1.1 200 OK\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n10000\r\n");
                            s.Write(new byte[65536], 0, 65536);
                            SendAscii(s, "\r\n0\r\n\r\n");
                            Thread.Sleep(8);
                            return;
                        }
                        SendAscii(s, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 65536\r\n\r\n");
                        for (int i = 0; i < 4; i++)
                        {
                            s.Write(new byte[16384], 0, 16384);
                            Thread.Sleep(6);
                        }
                        return;
                    }
                    if (line.Contains("__up"))
                    {
                        int upId = Interlocked.Increment(ref UpRequests);
                        int length = 0;
                        foreach (string x in h.Split('\n'))
                        {
                            if (x.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                length = int.Parse(x.Substring(15).Trim());
                        }
                        byte[] buf = new byte[65536];
                        int got = 0;
                        while (got < length)
                        {
                            int n = s.Read(buf, 0, Math.Min(buf.Length, length - got));
                            if (n <= 0) return;
                            got += n;
                            Interlocked.Add(ref ReceivedUpBytes, n);
                        }
                        if (Mode == "no-ack")
                        {
                            Hold.WaitOne(5000);
                            return;
                        }
                        if (Mode == "one-failure-upload" && upId == 1)
                        {
                            Interlocked.Increment(ref Failures);
                            SendAscii(s, "HTTP/1.1 503 Busy\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                            return;
                        }
                        if (Mode == "one-failure-upload" && upId <= 6)
                            Thread.Sleep(60);
                        if (Mode == "all-fail-after-progress-upload" && upId > 6)
                        {
                            Interlocked.Increment(ref Failures);
                            SendAscii(s, "HTTP/1.1 503 Busy\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                            return;
                        }
                        Thread.Sleep(15);
                        if (Mode == "status-202")
                        {
                            SendAscii(s, "HTTP/1.1 202 Accepted\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
                        }
                        else
                        {
                            SendOk(s);
                            Interlocked.Increment(ref Acks200);
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Stopped = true;
            Hold.Set();
            listener.Stop();
            acceptThread.Join(3000);
            lock (workers)
            {
                foreach (var c in clients)
                {
                    try { c.Close(); } catch { }
                }
                foreach (var t in workers)
                    t.Join(5000);
            }
            Hold.Dispose();
        }
    }

    static void WaitRunner(SpeedtestRunner r, FieldInfo runningField, int maxMs, string label)
    {
        var sw = Stopwatch.StartNew();
        while ((int)runningField.GetValue(r) != 0)
        {
            if (sw.ElapsedMilliseconds > maxMs)
            {
                r.Cancel();
                throw new Exception("Timeout waiting for runner: " + label);
            }
            Thread.Sleep(5);
        }
    }

    static void RunF01ToF06AndRateSampleTests(string output)
    {
        Directory.CreateDirectory(output);
        EnsureLoopbackPrefixes();
        FieldInfo runningField = typeof(SpeedtestRunner).GetField("running", BindingFlags.NonPublic | BindingFlags.Instance);

        // 1. F01 (no-ack): отсутствие 200 OK от сервера при полной отправке в сокет НЕ должно давать Done или ненулевой UpBps
        using (var server = new ReviewScenarioServer("no-ack"))
        {
            currentCloudflarePort = server.Port;
            var st = new State { FilePath = Path.Combine(output, "no-ack-state.json") };
            using (var j = new NetJournal(Path.Combine(output, "no-ack-journal"), false, new Config { PingHost = "" }))
            {
                var r = new SpeedtestRunner
                {
                    PingProbeCount = 1,
                    ParallelStreams = 6,
                    DlDurationMs = 200,
                    UlDurationMs = 350,
                    DlChunkBytes = 65536,
                    UlInitialChunkBytes = 262144,
                    UlMaxChunkBytes = 262144
                };
                r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Кабель", IspName = "ProviderA" }, st, j);
                WaitRunner(r, runningField, 8000, "F01_no_ack");
                var snap = r.Snapshot();
                Check(server.ReceivedUpBytes > 0 && server.Acks200 == 0,
                    "F01 no-ack precondition: server must receive upload bytes with 0 ACKs (received=" + server.ReceivedUpBytes + ")");
                Check(snap.Phase == SpeedtestPhase.Error && snap.UpBps == 0,
                    "F01 no-ack: Upload without 200 OK must finish as Error with UpBps=0 (phase=" + snap.Phase + ", upBps=" + snap.UpBps + ")");
                Check(st.LastTestDownBps == 0 && st.LastTestUpBps == 0 && !File.Exists(st.FilePath),
                    "F01 no-ack: failed speedtest must not persist to state.json");
                Check(!j.Events(DateTime.Now.Date).Exists(e => e.Kind == "speedtest"),
                    "F01 no-ack: failed speedtest must not record speedtest event in NetJournal");
            }
        }

        // 2. F01 (status-202): ответ HTTP 202 Accepted вместо 200 OK НЕ должен засчитываться как подтверждение отдачи
        using (var server = new ReviewScenarioServer("status-202"))
        {
            currentCloudflarePort = server.Port;
            var st = new State { FilePath = Path.Combine(output, "status-202-state.json") };
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 200,
                UlDurationMs = 250,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, st, null);
            WaitRunner(r, runningField, 8000, "F01_status_202");
            var snap = r.Snapshot();
            Check(server.UpRequests >= 6 && server.Acks200 == 0,
                "F01 status-202 precondition: server must receive upload requests and send 202 (upReqs=" + server.UpRequests + ")");
            Check(snap.Phase == SpeedtestPhase.Error && snap.UpBps == 0 && st.LastTestUpBps == 0,
                "F01 status-202: non-200 status must fail with Error and UpBps=0 (phase=" + snap.Phase + ", upBps=" + snap.UpBps + ")");
        }

        // 3. F02 (stale-timer): опоздавший callback предыдущей фазы не отменяет активные запросы новой фазы
        {
            var r = new SpeedtestRunner();
            Type ct = typeof(SpeedtestRunner).GetNestedType("PhaseControl", BindingFlags.NonPublic);
            object oldCtrl = Activator.CreateInstance(ct, true);
            object currentCtrl = Activator.CreateInstance(ct, true);
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:1/");
            req.Proxy = null;
            req.Timeout = 150;
            var register = typeof(SpeedtestRunner).GetMethod("RegisterActiveReq", BindingFlags.NonPublic | BindingFlags.Instance);
            var unregister = typeof(SpeedtestRunner).GetMethod("UnregisterActiveReq", BindingFlags.NonPublic | BindingFlags.Instance);
            var budget = typeof(SpeedtestRunner).GetMethod("SignalPhaseBudget", BindingFlags.NonPublic | BindingFlags.Instance);
            var signalErr = typeof(SpeedtestRunner).GetMethod("SignalPhaseError", BindingFlags.NonPublic | BindingFlags.Instance);
            var closePhase = typeof(SpeedtestRunner).GetMethod("ClosePhase", BindingFlags.NonPublic | BindingFlags.Instance);

            bool regOk = (bool)register.Invoke(r, new object[] { req, currentCtrl });
            Check(regOk, "F02 stale-timer: RegisterActiveReq for currentCtrl must succeed");

            // Доставляем опоздавший SignalPhaseBudget и SignalPhaseError от старой фазы oldCtrl
            budget.Invoke(r, new object[] { oldCtrl });
            signalErr.Invoke(r, new object[] { oldCtrl, new WebException("stale error") });

            bool currentStop = (bool)ct.GetField("StopFlag").GetValue(currentCtrl);
            bool currentErrAborted = (bool)ct.GetField("ErrorAborted").GetValue(currentCtrl);
            var active = (System.Collections.ICollection)typeof(SpeedtestRunner).GetField("activeReqs", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(r);
            int activeCountAfterStale = active.Count;

            string reqStatus = "NO_EXCEPTION";
            try { req.GetResponse(); }
            catch (WebException ex) { reqStatus = ex.Status.ToString(); }
            finally { unregister.Invoke(r, new object[] { req }); }

            Check(!currentStop && !currentErrAborted && activeCountAfterStale == 1 && reqStatus != WebExceptionStatus.RequestCanceled.ToString(),
                "F02 stale-timer: stale callback must not stop currentCtrl or abort its request (currentStop=" + currentStop + ", active=" + activeCountAfterStale + ", status=" + reqStatus + ")");

            // Проверяем также, что после ClosePhase(currentCtrl) отложенный SignalPhaseBudget не меняет BudgetReached закрытой фазы
            closePhase.Invoke(r, new object[] { currentCtrl });
            budget.Invoke(r, new object[] { currentCtrl });
            bool budgetAfterClose = (bool)ct.GetField("BudgetReached").GetValue(currentCtrl);
            Check(!budgetAfterClose, "F02 stale-timer: SignalPhaseBudget after ClosePhase must not mutate closed phase state");
        }

        // 4. F03 (chunked / ContentLength < 0): неизвестная длина ответа продолжает многочанковую загрузку до дедлайна фазы
        using (var server = new ReviewScenarioServer("chunked"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 450,
                UlDurationMs = 150,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            var sw = Stopwatch.StartNew();
            double downEndMs = 0;
            r.Changed += () =>
            {
                if (r.Snapshot().Phase == SpeedtestPhase.Upload && downEndMs == 0)
                    downEndMs = sw.Elapsed.TotalMilliseconds;
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            WaitRunner(r, runningField, 8000, "F03_chunked");
            var snap = r.Snapshot();
            Check(snap.Phase == SpeedtestPhase.Done && snap.DownBps > 0 && snap.UpBps > 0,
                "F03 chunked: speedtest with Transfer-Encoding: chunked must complete as Done (phase=" + snap.Phase + ")");
            Check(server.DownRequests > 18 && downEndMs >= 380.0,
                "F03 chunked: workers must continue requesting chunks until DlDurationMs budget instead of stopping after 1 chunk per stream (downRequests=" + server.DownRequests + ", downEndMs=" + downEndMs.ToString("F1") + ")");
        }

        // 5. F04 (one-failure vs all-fail-after-progress в Download и Upload)
        using (var server = new ReviewScenarioServer("one-failure"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 400,
                UlDurationMs = 150,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            WaitRunner(r, runningField, 8000, "F04_one_failure_dl");
            var snap = r.Snapshot();
            Check(server.Failures == 1 && snap.Phase == SpeedtestPhase.Done && snap.DownBps > 0 && snap.UpBps > 0 && server.DownRequests > 6,
                "F04 one-failure (Download): single early stream failure must not abort healthy parallel streams (phase=" + snap.Phase + ", downReqs=" + server.DownRequests + ")");
        }

        using (var server = new ReviewScenarioServer("all-fail-after-progress"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 800,
                UlDurationMs = 150,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            WaitRunner(r, runningField, 8000, "F04_all_fail_after_progress_dl");
            var snap = r.Snapshot();
            Check(server.Failures == 6 && snap.Phase == SpeedtestPhase.Error && server.UpRequests == 0,
                "F04 all-fail-after-progress (Download): mass failure of all streams after wave 1 must transition to Error, not Done (phase=" + snap.Phase + ", upReqs=" + server.UpRequests + ")");
        }

        using (var server = new ReviewScenarioServer("one-failure-upload"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 200,
                UlDurationMs = 500,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            WaitRunner(r, runningField, 8000, "F04_one_failure_ul");
            var snap = r.Snapshot();
            Check(server.Failures == 1 && snap.Phase == SpeedtestPhase.Done && snap.UpBps > 0 && server.Acks200 >= 5,
                "F04 one-failure (Upload): single early upload stream failure must not abort healthy upload streams (phase=" + snap.Phase + ", acks=" + server.Acks200 + ", downReqs=" + server.DownRequests + ", upReqs=" + server.UpRequests + ")");
        }

        using (var server = new ReviewScenarioServer("all-fail-after-progress-upload"))
        {
            currentCloudflarePort = server.Port;
            var r = new SpeedtestRunner
            {
                PingProbeCount = 1,
                ParallelStreams = 6,
                DlDurationMs = 200,
                UlDurationMs = 800,
                DlChunkBytes = 65536,
                UlInitialChunkBytes = 65536,
                UlMaxChunkBytes = 65536
            };
            r.Start(new NetInfo { TransportKind = NetTransportKind.WiredEthernet }, null, null);
            WaitRunner(r, runningField, 8000, "F04_all_fail_after_progress_ul");
            var snap = r.Snapshot();
            Check(server.Acks200 == 6 && server.Failures == 6 && snap.Phase == SpeedtestPhase.Error,
                "F04 all-fail-after-progress (Upload): mass failure of all upload streams after wave 1 must transition to Error, not Done (phase=" + snap.Phase + ", acks=" + server.Acks200 + ", failures=" + server.Failures + ")");
        }

        // 6. F05 (PhaseControl volatile modifiers & synchronized state protocol) и точность RateSample
        {
            Type ct = typeof(SpeedtestRunner).GetNestedType("PhaseControl", BindingFlags.NonPublic);
            FieldInfo[] fields = ct.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Check(fields.Length >= 4, "F05: PhaseControl fields must be discoverable");
            for (int i = 0; i < fields.Length; i++)
            {
                Check(fields[i].GetRequiredCustomModifiers().Length >= 1,
                    "F05: PhaseControl field '" + fields[i].Name + "' must have volatile modifier");
            }

            Type sampleType = typeof(SpeedtestRunner).GetNestedType("RateSample", BindingFlags.NonPublic);
            var sampleList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(sampleType));
            var appendMethod = typeof(SpeedtestRunner).GetMethod("AppendRateSample", BindingFlags.NonPublic | BindingFlags.Static);
            // Передадим немонотонные значения времени и байтов и убедимся, что список остаётся строго монотонным
            appendMethod.Invoke(null, new object[] { sampleList, 0.5, 100000L });
            appendMethod.Invoke(null, new object[] { sampleList, 1.0, 200000L });
            appendMethod.Invoke(null, new object[] { sampleList, 0.8, 150000L }); // дубликат после клэмпинга к (1.0, 200000) отбрасывается
            appendMethod.Invoke(null, new object[] { sampleList, 2.0, 1200000L });
            appendMethod.Invoke(null, new object[] { sampleList, 3.0, 2200000L });
            appendMethod.Invoke(null, new object[] { sampleList, 4.0, 3200000L });

            FieldInfo secField = sampleType.GetField("ElapsedSec");
            FieldInfo bytesField = sampleType.GetField("Bytes");
            double prevSec = 0;
            long prevBytes = 0;
            for (int i = 0; i < sampleList.Count; i++)
            {
                double curSec = (double)secField.GetValue(sampleList[i]);
                long curBytes = (long)bytesField.GetValue(sampleList[i]);
                Check(curSec >= prevSec && curBytes >= prevBytes,
                    "RateSample synchronization: samples must be monotonic (idx=" + i + ")");
                prevSec = curSec;
                prevBytes = curBytes;
            }

            var rateMethod = typeof(SpeedtestRunner).GetMethod("ComputeSteadyOrOverallRate", BindingFlags.NonPublic | BindingFlags.Static);
            double steady = (double)rateMethod.Invoke(null, new object[] { 3200000L, 4.0, sampleList });
            double shortRate = (double)rateMethod.Invoke(null, new object[] { 200000L, 2.0, sampleList });
            Check(Math.Abs(steady - 1000000.0) < 0.1 && Math.Abs(shortRate - 100000.0) < 0.1,
                "RateSample formula: steady must be 1000000 and shortRate must be 100000 (got steady=" + steady + ", short=" + shortRate + ")");

            // RS01.a: Проверка единой публикации под gate при удержании gate другим потоком с задержкой
            var rs01Runner = new SpeedtestRunner();
            var instFlags = BindingFlags.Instance | BindingFlags.NonPublic;
            object gateObj = typeof(SpeedtestRunner).GetField("gate", instFlags).GetValue(rs01Runner);
            typeof(SpeedtestRunner).GetField("snap", instFlags).SetValue(rs01Runner, new SpeedtestSnapshot { Phase = SpeedtestPhase.Download });
            Type sampleListType = typeof(List<>).MakeGenericType(sampleType);
            var dm = new DynamicMethod(
                "CallRecordDownloadProgressRef",
                typeof(void),
                new[] { typeof(SpeedtestRunner), typeof(Rs01ProgressState), typeof(int), typeof(long) },
                typeof(SpeedtestRunner),
                true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, typeof(Rs01ProgressState).GetField("Watch"));
            foreach (string fname in new[] { "Bytes", "Total", "First", "Last", "Notify" })
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldflda, typeof(Rs01ProgressState).GetField(fname));
            }
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldfld, typeof(Rs01ProgressState).GetField("Samples"));
            il.Emit(OpCodes.Castclass, sampleListType);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Call, typeof(SpeedtestRunner).GetMethod("RecordDownloadProgress", instFlags));
            il.Emit(OpCodes.Ret);
            var callProgress = (Action<SpeedtestRunner, Rs01ProgressState, int, long>)dm.CreateDelegate(typeof(Action<SpeedtestRunner, Rs01ProgressState, int, long>));

            var delayedState = new Rs01ProgressState
            {
                Watch = Stopwatch.StartNew(),
                Notify = 0,
                Samples = Activator.CreateInstance(sampleListType)
            };
            Thread.Sleep(120); // входим в 100-мс окно уведомления

            Exception workerEx = null;
            var workerThread = new Thread(() =>
            {
                try { callProgress(rs01Runner, delayedState, 65536, Stopwatch.GetTimestamp()); }
                catch (Exception ex) { workerEx = ex; }
            }) { IsBackground = true };

            long bytesWhileGateHeld;
            long totalWhileGateHeld;
            bool firstSetWhileLocked;
            long lastWhileGateHeld;
            int samplesWhileGateHeld;
            long ticksBeforeUnlock;

            lock (gateObj)
            {
                workerThread.Start();
                var waitBlocked = Stopwatch.StartNew();
                while (waitBlocked.ElapsedMilliseconds < 200)
                {
                    if ((workerThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0 && waitBlocked.ElapsedMilliseconds >= 40)
                        break;
                    Thread.Sleep(1);
                }
                bytesWhileGateHeld = Interlocked.Read(ref delayedState.Bytes);
                totalWhileGateHeld = Interlocked.Read(ref delayedState.Total);
                firstSetWhileLocked = Interlocked.Read(ref delayedState.First) > 0;
                lastWhileGateHeld = Interlocked.Read(ref delayedState.Last);
                samplesWhileGateHeld = ((System.Collections.IList)delayedState.Samples).Count;
                Thread.Sleep(300);
                ticksBeforeUnlock = Stopwatch.GetTimestamp();
            }

            Check(workerThread.Join(5000), "RS01 gate-hold: worker thread must finish after gate release");
            if (workerEx != null) throw workerEx;

            var delayedSamples = (System.Collections.IList)delayedState.Samples;
            double firstToLastMs = (delayedState.Last - delayedState.First) * 1000.0 / Stopwatch.Frequency;
            double heldAfterReadMs = (ticksBeforeUnlock - delayedState.Last) * 1000.0 / Stopwatch.Frequency;
            Check(bytesWhileGateHeld == 0 && totalWhileGateHeld == 0 && !firstSetWhileLocked && lastWhileGateHeld == 0 && samplesWhileGateHeld == 0,
                "RS01 gate-hold: no bytes/timestamps/samples may publish while gate is held (bytes=" + bytesWhileGateHeld + ", firstSet=" + firstSetWhileLocked + ", samples=" + samplesWhileGateHeld + ")");
            Check(delayedState.Bytes == 65536 && delayedState.Total == 65536 && delayedState.First > 0 && delayedState.Last == delayedState.First && Math.Abs(firstToLastMs) < 0.001 && heldAfterReadMs >= 250.0 && delayedSamples.Count == 1,
                "RS01 gate-hold: dlLastByteTicks must reflect actual read completion before lock wait without shifting by gate hold delay (firstToLastMs=" + firstToLastMs.ToString("F3") + ", heldAfterReadMs=" + heldAfterReadMs.ToString("F3") + ", samples=" + delayedSamples.Count + ")");

            // RS01.a2: Повторный вызов при уже установленном dlFirstByteTicks/dlLastByteTicks и удержании gate 300 мс
            Thread.Sleep(120);
            long prevLastBeforeRead2 = Interlocked.Read(ref delayedState.Last);
            Exception workerEx2 = null;
            var workerThread2 = new Thread(() =>
            {
                try { callProgress(rs01Runner, delayedState, 65536, 0L); }
                catch (Exception ex) { workerEx2 = ex; }
            }) { IsBackground = true };
            long bytesWhileHeld2;
            long lastWhileHeld2;
            int samplesWhileHeld2;
            long read2BlockedTicks;
            lock (gateObj)
            {
                workerThread2.Start();
                var waitBlocked2 = Stopwatch.StartNew();
                while (waitBlocked2.ElapsedMilliseconds < 200)
                {
                    if ((workerThread2.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0 && waitBlocked2.ElapsedMilliseconds >= 40)
                        break;
                    Thread.Sleep(1);
                }
                read2BlockedTicks = Stopwatch.GetTimestamp();
                bytesWhileHeld2 = Interlocked.Read(ref delayedState.Bytes);
                lastWhileHeld2 = Interlocked.Read(ref delayedState.Last);
                samplesWhileHeld2 = delayedSamples.Count;
                Thread.Sleep(300);
            }
            Check(workerThread2.Join(5000), "RS01 gate-hold-2: second worker thread must finish after gate release");
            if (workerEx2 != null) throw workerEx2;
            double shiftPastBlockedMs = (delayedState.Last - read2BlockedTicks) * 1000.0 / Stopwatch.Frequency;
            Check(bytesWhileHeld2 == 65536 && lastWhileHeld2 == prevLastBeforeRead2 && samplesWhileHeld2 == 1 && delayedState.Bytes == 131072 && delayedSamples.Count == 2 && shiftPastBlockedMs <= 0.0,
                "RS01 gate-hold-2: 300ms lock hold after read completion must not advance dlLastByteTicks past read completion time (shiftPastBlockedMs=" + shiftPastBlockedMs.ToString("F3") + ")");

            // RS01.b: Многопоточная конкурентная публикация прогресса Download с проверкой монотонности RateSample, суммы байтов и временных границ
            var concRunner = new SpeedtestRunner();
            object concGate = typeof(SpeedtestRunner).GetField("gate", instFlags).GetValue(concRunner);
            typeof(SpeedtestRunner).GetField("snap", instFlags).SetValue(concRunner, new SpeedtestSnapshot { Phase = SpeedtestPhase.Download });
            var concState = new Rs01ProgressState
            {
                Watch = Stopwatch.StartNew(),
                Samples = Activator.CreateInstance(sampleListType)
            };
            const int concWorkers = 6;
            const int callsPerWorker = 120;
            const int chunkBytes = 65536;
            int runningWorkers = concWorkers;
            Exception concErr = null;

            long earliestPossibleTicks = Stopwatch.GetTimestamp();
            var workers = new Thread[concWorkers];
            for (int w = 0; w < concWorkers; w++)
            {
                workers[w] = new Thread(() =>
                {
                    try
                    {
                        for (int c = 0; c < callsPerWorker; c++)
                        {
                            callProgress(concRunner, concState, chunkBytes, Stopwatch.GetTimestamp());
                            if ((c % 10) == 0) Thread.Sleep(22);
                        }
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref concErr, ex, null); }
                    finally { Interlocked.Decrement(ref runningWorkers); }
                }) { IsBackground = true };
            }

            bool atomicUnderGateOk = true;
            string atomicFailDetail = "";
            var inspector = new Thread(() =>
            {
                try
                {
                    var concList = (System.Collections.IList)concState.Samples;
                    while (Volatile.Read(ref runningWorkers) > 0)
                    {
                        lock (concGate)
                        {
                            long b1 = Interlocked.Read(ref concState.Bytes);
                            long t1 = Interlocked.Read(ref concState.Total);
                            long f1 = Interlocked.Read(ref concState.First);
                            long l1 = Interlocked.Read(ref concState.Last);
                            int s1 = concList.Count;
                            Thread.SpinWait(500);
                            long b2 = Interlocked.Read(ref concState.Bytes);
                            long t2 = Interlocked.Read(ref concState.Total);
                            long f2 = Interlocked.Read(ref concState.First);
                            long l2 = Interlocked.Read(ref concState.Last);
                            int s2 = concList.Count;
                            if (b1 != b2 || t1 != t2 || f1 != f2 || l1 != l2 || s1 != s2 || b1 != t1 || (b1 % chunkBytes) != 0 || (b1 > 0 && (f1 <= 0 || l1 < f1)))
                            {
                                atomicUnderGateOk = false;
                                atomicFailDetail = "b1=" + b1 + ",b2=" + b2 + ",t1=" + t1 + ",f1=" + f1 + ",f2=" + f2 + ",l1=" + l1 + ",l2=" + l2 + ",s1=" + s1 + ",s2=" + s2;
                                break;
                            }
                        }
                        Thread.Sleep(2);
                    }
                }
                catch (Exception ex) { Interlocked.CompareExchange(ref concErr, ex, null); }
            }) { IsBackground = true };

            for (int w = 0; w < concWorkers; w++) workers[w].Start();
            inspector.Start();
            for (int w = 0; w < concWorkers; w++)
                Check(workers[w].Join(10000), "RS01 concurrent: worker " + w + " must join");
            long latestPossibleTicks = Stopwatch.GetTimestamp();
            Check(inspector.Join(5000), "RS01 concurrent: inspector must join");
            if (concErr != null) throw concErr;

            long expectedTotalBytes = (long)concWorkers * callsPerWorker * chunkBytes;
            var finalConcSamples = (System.Collections.IList)concState.Samples;
            Check(atomicUnderGateOk, "RS01 concurrent: state under gate must remain invariant while gate is held (" + atomicFailDetail + ")");
            Check(concState.Bytes == expectedTotalBytes && concState.Total == expectedTotalBytes,
                "RS01 concurrent: exact byte sum must match (got=" + concState.Bytes + ", expected=" + expectedTotalBytes + ")");
            Check(concState.First >= earliestPossibleTicks && concState.Last <= latestPossibleTicks && concState.Last >= concState.First,
                "RS01 concurrent: first/last byte ticks must stay within actual read window");
            Check(finalConcSamples.Count >= 2,
                "RS01 concurrent: multiple RateSample items must be recorded across >200ms run (count=" + finalConcSamples.Count + ")");

            double prevSampleSec = 0;
            long prevSampleBytes = 0;
            double maxTransferSec = Math.Max(0.005, (concState.Last - concState.First) / (double)Stopwatch.Frequency);
            for (int i = 0; i < finalConcSamples.Count; i++)
            {
                double sSec = (double)secField.GetValue(finalConcSamples[i]);
                long sBytes = (long)bytesField.GetValue(finalConcSamples[i]);
                Check(sSec >= prevSampleSec && sBytes >= prevSampleBytes && !(sSec == prevSampleSec && sBytes == prevSampleBytes),
                    "RS01 concurrent: RateSample must be monotonic at idx=" + i);
                Check(sBytes > 0 && sBytes <= expectedTotalBytes && sSec <= maxTransferSec + 1e-6,
                    "RS01 concurrent: RateSample bounds must not exceed final bytes or transfer window (sSec=" + sSec + ", maxSec=" + maxTransferSec + ", sBytes=" + sBytes + ")");
                prevSampleSec = sSec;
                prevSampleBytes = sBytes;
            }

            // RS01.c: Реальный путь неизменённого Download-воркера (Stream.Read -> ShouldStopPhase(dlCtrl) -> RecordDownloadProgress)
            // при удержании gate внешним потоком в течение 300 мс сразу после положительного Read
            RunRs01CallerReadBoundaryTest();
        }

        // 7. F06: NetTransportClassifier.BuildTransportTip на мобильных и лимитных подключениях без упоминания Эко-режима
        {
            foreach (var kind in new[] { NetTransportKind.WiredEthernet, NetTransportKind.UsbTethering, NetTransportKind.WifiHotspot, NetTransportKind.Wwan })
            {
                var meteredNet = new NetInfo
                {
                    Name = "MobileTest",
                    TransportKind = kind,
                    TransportLabel = NetTransportClassifier.ToLabel(kind),
                    IsMetered = kind == NetTransportKind.WiredEthernet
                };
                string tip = NetTransportClassifier.BuildTransportTip(meteredNet);
                Check(!string.IsNullOrEmpty(tip) && tip.Contains("Режим трафика: мобильное / лимитное подключение"),
                    "F06: BuildTransportTip must include metered connection notice for kind=" + kind);
                Check(tip.IndexOf("эко", StringComparison.OrdinalIgnoreCase) < 0 && tip.IndexOf("eco", StringComparison.OrdinalIgnoreCase) < 0,
                    "F06: BuildTransportTip must not mention Eco-mode (got: " + tip + ")");
            }
        }

        Console.WriteLine("PASS: F01-F06 & RateSample Synchronization Probes (no-ack, status-202, stale-timer, chunked, one-failure vs all-fail-after-progress, PhaseControl/RateSample/RS01 sync, BuildTransportTip)");
    }

    public sealed class Rs01ProgressState
    {
        public Stopwatch Watch;
        public long Bytes;
        public long Total;
        public long First;
        public long Last;
        public long Notify;
        public object Samples;
    }

    sealed class Rs01ControlledStream : Stream
    {
        public readonly ManualResetEvent SecondEntered = new ManualResetEvent(false);
        public readonly ManualResetEvent ReleaseSecond = new ManualResetEvent(false);
        public readonly ManualResetEvent SecondReturned = new ManualResetEvent(false);
        public int Reads;
        public long SecondReadTicks;
        public object Ctrl;
        public FieldInfo StopFlagField;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = Interlocked.Increment(ref Reads);
            if (n == 1)
            {
                buffer[offset] = 1;
                return 1;
            }
            if (n == 2)
            {
                SecondEntered.Set();
                if (!ReleaseSecond.WaitOne(5000))
                    throw new Exception("RS01.c: second read was not released");
                buffer[offset] = 2;
                SecondReadTicks = Stopwatch.GetTimestamp();
                SecondReturned.Set();
                return 1;
            }
            if (StopFlagField != null && Ctrl != null)
                StopFlagField.SetValue(Ctrl, true);
            return 0;
        }

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }

#pragma warning disable 618
    sealed class Rs01SyntheticResponse : HttpWebResponse
    {
        public static Stream BodyStream;
        Rs01SyntheticResponse() : base(null, new System.Runtime.Serialization.StreamingContext()) { }
        public override HttpStatusCode StatusCode { get { return HttpStatusCode.OK; } }
        public override long ContentLength { get { return -1; } }
        public override Stream GetResponseStream() { return BodyStream; }
        public override void Close() { }
    }

    sealed class Rs01SyntheticRequest : HttpWebRequest
    {
        Rs01SyntheticRequest() : base(null, new System.Runtime.Serialization.StreamingContext()) { }
        public void InitializeFromTemplate()
        {
            const BindingFlags allInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var template = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:1/rs01c");
            template.Proxy = null;
            for (Type t = typeof(HttpWebRequest); t != null; t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(allInst))
                    f.SetValue(this, f.GetValue(template));
            }
        }
        public override WebResponse GetResponse()
        {
            return (Rs01SyntheticResponse)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Rs01SyntheticResponse));
        }
        public override void Abort() { }
    }
#pragma warning restore 618

    static object Rs01GetField(object obj, string name)
    {
        return obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).GetValue(obj);
    }

    static void Rs01SetField(object obj, string name, object val)
    {
        obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).SetValue(obj, val);
    }

    static void Rs01LinkByType(object target, object dep)
    {
        foreach (FieldInfo f in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (f.FieldType == dep.GetType())
                f.SetValue(target, dep);
        }
    }

    // Исправления по независимому ревью PR #19 (M1, M2, M3, m1, m2, m3, m6). Проверки накапливают сбои и бросают одно
    // исключение в конце, чтобы на старом коде было видно все непрошедшие проверки сразу.
    static void RunPr19ReviewFixTests(string output)
    {
        Directory.CreateDirectory(output);
        var failures = new List<string>();
        Action<bool, string> soft = (ok, msg) => { if (ok) totalChecks++; else failures.Add(msg); };
        DateTime T = new DateTime(2026, 11, 14, 12, 0, 0);
        NetHealth h;
        bool glitch = false;

        // M1: смена скорости линка на каждом такте (Wi-Fi) не должна отбрасывать трафик
        {
            long prevRx = 0, rx = 0, counted = 0;
            for (int i = 0; i < 10; i++)
            {
                long link = (i % 2 == 0) ? 866000000L : 780000000L;
                long prevLink = (i % 2 == 0) ? 780000000L : 866000000L;
                rx += 1000000L;
                counted += NetSensor.ComputeSafeDelta(prevRx, rx, true, true, 5, prevLink, link, 1.0, out glitch);
                prevRx = rx;
            }
            soft(counted == 10000000L && !glitch, "M1: Wi-Fi link speed changing every tick must keep all traffic (counted=" + counted + ")");
            soft(NetSensor.ComputeSafeDelta(0, 13256883744L, true, true, 5, 100000000L, 1000000000L, 1.0, out glitch) == 0 && glitch,
                "M1: counter jump above the link limit must still be rejected after a speed change");
        }

        // M2: обрыв и высокий пинг, шедшие до паузы больше 5 с (сон), закрываются временем последнего наблюдения
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(n, T, 1, out h);
            for (int i = 1; i <= 10; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = -1 });
            j.Update(n, T.AddSeconds(11), 1, out h);
            var d = j.Update(n, T.AddSeconds(11 + 1800), 1800, out h);
            var ev = j.Events(T.Date);
            NetEvent outage = null;
            foreach (var e in ev) if (e.Kind == "internet" || e.Kind == "gateway") outage = e;
            soft(d.Outages == 1 && outage != null, "M2: outage before sleep must be recorded (Outages=" + d.Outages + ")");
            soft(outage != null && outage.End == T.AddSeconds(11), "M2: outage must end at the last observation before the pause");
        }
        using (var j = new NetJournal(null, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(n, T, 1, out h);
            for (int i = 1; i <= 5; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = 300 });
            j.Update(n, T.AddSeconds(6), 1, out h);
            var d = j.Update(n, T.AddSeconds(6 + 1800), 1800, out h);
            NetEvent lagEv = null;
            foreach (var e in j.Events(T.Date)) if (e.Kind == "lag") lagEv = e;
            soft(d.Lags == 1 && lagEv != null, "M2: high ping before sleep must be recorded (Lags=" + d.Lags + ")");
            soft(lagEv != null && lagEv.End == T.AddSeconds(5), "M2: lag must end at the last slow probe before the pause");
        }

        // M3 и m6: очиститель по умолчанию не переписывает down в resume; порог склеенного lag берётся из событий
        string events = "start;end;kind;bad;text\n"
            + "2026-10-25 08:00:00;2026-10-25 10:00:00;down;1;Сеть отключалась на 2 ч (Ethernet)\n"
            + "2026-10-25 12:00:00;2026-10-25 12:00:20;lag;1;Высокий пинг до 140 мс 20 с (порог 100 мс)\n"
            + "2026-10-25 12:00:30;2026-10-25 12:00:50;lag;1;Высокий пинг до 170 мс 20 с (порог 100 мс)\n";
        string sanLog = Path.Combine(output, "san-log");
        CreateR01Fixture(sanLog);
        File.WriteAllText(Path.Combine(sanLog, "events.csv"), events, new UTF8Encoding(false));
        var sanRep = Parse(NetworkLogSanitizer.Run(sanLog, Path.Combine(output, "san-backup")));
        string sanEvents = File.ReadAllText(Path.Combine(sanLog, "events.csv"), Encoding.UTF8);
        string sanDays = File.ReadAllText(Path.Combine(sanLog, "days.json"), Encoding.UTF8);
        soft(sanEvents.Contains(";down;1;") && !sanEvents.Contains(";resume;"), "M3: a long down must stay down by default");
        soft(System.Text.RegularExpressions.Regex.IsMatch(sanDays, "\"disconnects\":\\s*1[,\\s]"), "M3: Disconnects of the day must keep the long down");
        soft(Json.Num(sanRep["sleepDownsConvertedToResume"]) == 0, "M3: nothing may be converted by default");
        soft(sanEvents.Contains("порог 100") && !sanEvents.Contains("порог 150"), "m6: merged lag must keep the threshold of the source events");

        // m1: режимы без окна не обращаются к сервисам провайдера
        {
            var st = new State();
            using (var sampler = new Sampler(new Config { PingHost = "1.1.1.1" }, null, true, st))
            {
                object isp = typeof(Sampler).GetField("isp", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(sampler);
                bool disabled = (bool)typeof(IspResolver).GetField("disabled", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(isp);
                soft(disabled, "m1: read-only (windowless) sampler must disable provider lookups even with the default pingHost");
            }
            using (var resolver = new IspResolver(st, true))
            {
                resolver.Apply(new NetInfo { Name = "A", RouteSignature = "g|192.168.1.1|0", TransportKind = NetTransportKind.Wifi });
                object pending = typeof(IspResolver).GetField("pendingSignature", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(resolver);
                soft(pending == null, "m1: disabled resolver must not queue a lookup");
            }
        }

        // m2: классификация вида связи
        soft(NetTransportClassifier.Classify(6, 10, "Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)", "BTH\\MS_BTHPAN\\6", "BthPan", 3000000L, false, null, "192.168.44.1") != NetTransportKind.WiredEthernet,
            "m2: Bluetooth PAN must not be a cable");
        soft(NetTransportClassifier.Classify(6, 10, "Bluetooth Network Connection", "Bluetooth Device (Personal Area Network)", "BTH\\MS_BTHPAN\\6", "BthPan", 3000000L, false, null, "192.168.44.1").ToString() == "Bluetooth",
            "m2: Bluetooth PAN must be classified as Bluetooth");
        soft(NetTransportClassifier.Classify(71, 9, "Wi-Fi", "Example 802.11ac Wireless LAN + Bluetooth USB Adapter", "USB\\VID_0000&PID_0000\\1", "examplewlan", 433300000L, false, "HomeNet", "192.168.1.1") == NetTransportKind.Wifi,
            "m2: a combo Wi-Fi + Bluetooth adapter on an 802.11 interface must stay Wi-Fi");
        soft(NetTransportClassifier.Classify(6, 18, "Ethernet 3", "Generic Wired WAN Adapter", "", "", 100000000L, false, null, null) != NetTransportKind.Wwan,
            "m2: physical medium 18 is not a mobile network");
        soft(NetTransportClassifier.Classify(6, 0, "Ethernet 5", "ProviderB USB Gigabit Ethernet Adapter", "USB\\VID_1234&PID_0003\\1", "usbdrv", 1000000000L, false, null, "192.168.1.1") == NetTransportKind.WiredEthernet,
            "m2: an unknown USB Ethernet adapter must stay a cable, not a USB modem");
        soft(NetTransportClassifier.Classify(6, 0, "Ethernet 2", "Remote NDIS based Internet Sharing Device", "USB\\VID_1234&PID_0004\\1", "usb_rndisx", 425984000L, false, null, "192.168.42.129") == NetTransportKind.UsbTethering,
            "m2: RNDIS must still be a USB modem");

        RunPr19ApiChecks(output, soft);

        if (failures.Count > 0) throw new Exception("PR19 review fixes failed:\n  " + string.Join("\n  ", failures.ToArray()));
        Console.WriteLine("PASS: PR19 review fixes (M1, M2, M3, m1, m2, m3, m6)");
    }

    // Проверки новых открытых методов; отдельный метод, чтобы на старом коде тесты выше можно было собрать без них.
    static void RunPr19ApiChecks(string output, Action<bool, string> soft)
    {
        // M1: счётчик тактов Up не сбрасывается при смене скорости линка
        soft(NetSensor.NextUpTicks(true, true, 5, true) == 6, "M1: UpTicks must keep growing across link speed changes");
        soft(NetSensor.NextUpTicks(true, false, 5, true) == 1 && NetSensor.NextUpTicks(false, false, 0, true) == 1 && NetSensor.NextUpTicks(true, true, 5, false) == 0,
            "M1: UpTicks must reset only on Down->Up or a new adapter");

        // M3: преобразование down в resume — только по явному параметру
        string events = "start;end;kind;bad;text\n"
            + "2026-10-25 08:00:00;2026-10-25 10:00:00;down;1;Сеть отключалась на 2 ч (Ethernet)\n";
        string log = Path.Combine(output, "san-log-flag");
        CreateR01Fixture(log);
        File.WriteAllText(Path.Combine(log, "events.csv"), events, new UTF8Encoding(false));
        var rep = Parse(NetworkLogSanitizer.Run(log, Path.Combine(output, "san-backup-flag"), true));
        string text = File.ReadAllText(Path.Combine(log, "events.csv"), Encoding.UTF8);
        soft(text.Contains(";resume;0;") && Json.Num(rep["sleepDownsConvertedToResume"]) == 1, "M3: explicit parameter must still convert long downs to resume");

        // m2: лимитность — только для своего интерфейса
        var costs = new Dictionary<string, uint> { { "{A}", 2u }, { "{B}", 0u } };
        soft(NetTransportClassifier.MeteredForAdapter(costs, "{A}") && !NetTransportClassifier.MeteredForAdapter(costs, "{B}") && !NetTransportClassifier.MeteredForAdapter(costs, "{C}"),
            "m2: metered flag must be taken per interface");

        // m3: ключ маршрута различает Wi-Fi сети с одним адресом шлюза
        string home = NetTransportClassifier.BuildRouteSignature("{G}", "192.168.1.1", false, null, "HomeNet");
        string other = NetTransportClassifier.BuildRouteSignature("{G}", "192.168.1.1", false, null, "OtherNet");
        soft(home != other && !home.Contains("HomeNet"), "m3: route key must differ between Wi-Fi networks and must not hold the SSID");
        soft(NetTransportClassifier.BuildRouteSignature("{G}", "192.168.1.1", false, null, null) == "{G}|192.168.1.1|0", "m3: wired route key format stays unchanged");

        // m8: сброс журнала на диск не закрывает идущие эпизоды
        string jdir = Path.Combine(output, "flush-journal");
        using (var j = new NetJournal(jdir, false, new Config { PingHost = "", PingWarnMs = 150 }))
        {
            DateTime T = new DateTime(2026, 11, 14, 12, 0, 0);
            NetHealth h;
            var n = new NetInfo { Name = "A", AdapterGuid = "guid-a", LinkBps = 1000000000L, TransportKind = NetTransportKind.WiredEthernet, TransportLabel = "Cable", DownBps = 1000 };
            j.Update(n, T, 1, out h);
            for (int i = 1; i <= 10; i++) j.ApplyProbe(n, new Pinger.Result { At = T.AddSeconds(i), Ms = -1 });
            j.Flush();
            var d = j.Update(n, T.AddSeconds(11), 1, out h);
            soft(d.Outages == 0 && h.Ongoing != null && File.Exists(Path.Combine(jdir, "days.json")), "m8: Flush must save days.json without closing the ongoing outage");
        }
    }

    static void RunRs01CallerReadBoundaryTest()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type rt = typeof(SpeedtestRunner);
        var runner = new SpeedtestRunner();
        object gate = rt.GetField("gate", flags).GetValue(runner);
        object snap = rt.GetField("snap", flags).GetValue(runner);
        Rs01SetField(snap, "Phase", SpeedtestPhase.Download);

        Type ctrlType = rt.GetNestedType("PhaseControl", BindingFlags.NonPublic);
        object ctrl = Activator.CreateInstance(ctrlType, true);
        Rs01SetField(ctrl, "TotalWorkers", 1);
        rt.GetMethod("BeginPhase", flags).Invoke(runner, new object[] { ctrl, 1 });

        Type outerType = null;
        Type closureType = null;
        foreach (Type t in rt.GetNestedTypes(BindingFlags.NonPublic))
        {
            if (t.GetField("totalBytes", flags) != null) outerType = t;
            if (t.GetField("dlBytes", flags) != null) closureType = t;
        }
        Check(outerType != null && closureType != null, "RS01.c: download closure types must be discoverable");

        object outer = Activator.CreateInstance(outerType, true);
        Rs01LinkByType(outer, runner);
        object closure = Activator.CreateInstance(closureType, true);
        Rs01LinkByType(closure, outer);
        Rs01SetField(closure, "dlCtrl", ctrl);
        Rs01SetField(closure, "dlMaxMs", 10000L);
        Rs01SetField(closure, "dlTargetChunk", 65536);
        Rs01SetField(closure, "dlSamples", Activator.CreateInstance(closureType.GetField("dlSamples", flags).FieldType));
        Rs01SetField(closure, "dlOverallSw", Stopwatch.StartNew());

        MethodInfo progressMethod = rt.GetMethod("RecordDownloadProgress", flags);
        Check(progressMethod != null, "RS01.c: single RecordDownloadProgress method must exist");
        int token = progressMethod.MetadataToken;
        MethodInfo worker = null;
        foreach (MethodInfo m in closureType.GetMethods(flags | BindingFlags.DeclaredOnly))
        {
            MethodBody body = m.GetMethodBody();
            if (body == null) continue;
            byte[] ilBytes = body.GetILAsByteArray();
            for (int p = 0; p + 4 < ilBytes.Length; p++)
            {
                if (ilBytes[p] == 0x28 && BitConverter.ToInt32(ilBytes, p + 1) == token)
                {
                    Check(worker == null, "RS01.c: Download worker method match must be unambiguous");
                    worker = m;
                }
            }
        }
        Check(worker != null, "RS01.c: unchanged Download worker method must be found via RecordDownloadProgress token");

        int notifications = 0;
        int notificationsUnderGate = 0;
        runner.Changed += () =>
        {
            Interlocked.Increment(ref notifications);
            if (Monitor.IsEntered(gate))
                Interlocked.Increment(ref notificationsUnderGate);
        };

        var stream = new Rs01ControlledStream
        {
            Ctrl = ctrl,
            StopFlagField = ctrlType.GetField("StopFlag", flags)
        };
        Rs01SyntheticResponse.BodyStream = stream;
        customCloudflareFactory = _ =>
        {
            var req = (Rs01SyntheticRequest)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Rs01SyntheticRequest));
            req.InitializeFromTemplate();
            return req;
        };

        try
        {
            Exception workerFailure = null;
            var thread = new Thread(() =>
            {
                try { worker.Invoke(closure, null); }
                catch (Exception ex) { workerFailure = ex; }
            }) { IsBackground = true };

            Thread.Sleep(120);
            thread.Start();
            Check(stream.SecondEntered.WaitOne(5000), "RS01.c: worker must reach second Stream.Read");

            long firstLast = (long)Rs01GetField(closure, "dlLastByteTicks");
            long beforeUnlock = 0;
            bool blockedWhileGateHeld = false;
            long dlBytesWhileHeld = 0;
            long totalBytesWhileHeld = 0;
            long lastTicksWhileHeld = 0;

            lock (gate)
            {
                stream.ReleaseSecond.Set();
                Check(stream.SecondReturned.WaitOne(1000), "RS01.c: controlled second Stream.Read must return");
                var waitSw = Stopwatch.StartNew();
                while ((thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0 && waitSw.ElapsedMilliseconds < 1000)
                    Thread.Sleep(1);
                blockedWhileGateHeld = (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
                dlBytesWhileHeld = (long)Rs01GetField(closure, "dlBytes");
                totalBytesWhileHeld = (long)Rs01GetField(outer, "totalBytes");
                lastTicksWhileHeld = (long)Rs01GetField(closure, "dlLastByteTicks");
                Thread.Sleep(300);
                beforeUnlock = Stopwatch.GetTimestamp();
            }

            Check(thread.Join(5000), "RS01.c: Download worker thread must terminate cleanly");
            if (workerFailure != null) throw workerFailure;

            long finalDlBytes = (long)Rs01GetField(closure, "dlBytes");
            long finalTotalBytes = (long)Rs01GetField(outer, "totalBytes");
            long finalLastTicks = (long)Rs01GetField(closure, "dlLastByteTicks");
            double heldAfterReadMs = (beforeUnlock - stream.SecondReadTicks) * 1000.0 / Stopwatch.Frequency;
            double shiftAfterReadMs = (finalLastTicks - stream.SecondReadTicks) * 1000.0 / Stopwatch.Frequency;
            var activeReqs = (System.Collections.IList)rt.GetField("activeReqs", flags).GetValue(runner);

            Check(blockedWhileGateHeld && dlBytesWhileHeld == 1L && totalBytesWhileHeld == 1L && lastTicksWhileHeld == firstLast,
                "RS01.c: worker must block on gate after Read without early byte/timestamp publication (blocked=" + blockedWhileGateHeld + ", dlBytes=" + dlBytesWhileHeld + ", total=" + totalBytesWhileHeld + ")");
            Check(finalDlBytes == 2L && finalTotalBytes == 2L && stream.Reads == 3 && notificationsUnderGate == 0 && activeReqs.Count == 0,
                "RS01.c: worker must complete 2 positive reads with 0 notifications under gate and 0 leaked activeReqs (dlBytes=" + finalDlBytes + ", reads=" + stream.Reads + ", notifyUnderGate=" + notificationsUnderGate + ", activeReqs=" + activeReqs.Count + ")");
            Check(heldAfterReadMs >= 250.0 && finalLastTicks >= stream.SecondReadTicks && finalLastTicks < beforeUnlock && shiftAfterReadMs < 50.0,
                "RS01.c: dlLastByteTicks must be captured at Stream.Read completion before ShouldStopPhase(gate) wait without shifting by 300ms gate hold (heldMs=" + heldAfterReadMs.ToString("F3") + ", shiftMs=" + shiftAfterReadMs.ToString("F3") + ")");
        }
        finally
        {
            customCloudflareFactory = null;
            Rs01SyntheticResponse.BodyStream = null;
            stream.SecondEntered.Dispose();
            stream.ReleaseSecond.Dispose();
            stream.SecondReturned.Dispose();
        }

        // Симметричная проверка RecordUploadAck при удержании gate внешним потоком 300 мс после 200 OK
        Type sampleType = rt.GetNestedType("RateSample", BindingFlags.NonPublic);
        Type sampleListType = typeof(List<>).MakeGenericType(sampleType);
        var ulRunner = new SpeedtestRunner();
        object ulGate = rt.GetField("gate", flags).GetValue(ulRunner);
        rt.GetField("snap", flags).SetValue(ulRunner, new SpeedtestSnapshot { Phase = SpeedtestPhase.Upload });
        int ulNotifyUnderGate = 0;
        ulRunner.Changed += () =>
        {
            if (Monitor.IsEntered(ulGate))
                Interlocked.Increment(ref ulNotifyUnderGate);
        };
        var ulDm = new DynamicMethod(
            "CallRecordUploadAckRef",
            typeof(void),
            new[] { typeof(SpeedtestRunner), typeof(Rs01ProgressState), typeof(long), typeof(long) },
            typeof(SpeedtestRunner),
            true);
        ILGenerator ulIl = ulDm.GetILGenerator();
        ulIl.Emit(OpCodes.Ldarg_0);
        ulIl.Emit(OpCodes.Ldarg_2);
        foreach (string fname in new[] { "Bytes", "Total", "First", "Last" })
        {
            ulIl.Emit(OpCodes.Ldarg_1);
            ulIl.Emit(OpCodes.Ldflda, typeof(Rs01ProgressState).GetField(fname));
        }
        ulIl.Emit(OpCodes.Ldarg_1);
        ulIl.Emit(OpCodes.Ldfld, typeof(Rs01ProgressState).GetField("Samples"));
        ulIl.Emit(OpCodes.Castclass, sampleListType);
        ulIl.Emit(OpCodes.Ldarg_3);
        ulIl.Emit(OpCodes.Call, rt.GetMethod("RecordUploadAck", flags));
        ulIl.Emit(OpCodes.Ret);
        var callUploadAck = (Action<SpeedtestRunner, Rs01ProgressState, long, long>)ulDm.CreateDelegate(
            typeof(Action<SpeedtestRunner, Rs01ProgressState, long, long>));

        var ulState = new Rs01ProgressState
        {
            First = Stopwatch.GetTimestamp(),
            Total = 65536,
            Samples = Activator.CreateInstance(sampleListType)
        };
        Exception ulEx = null;
        long ackDoneTicks = 0;
        var ulThread = new Thread(() =>
        {
            try
            {
                ackDoneTicks = Stopwatch.GetTimestamp();
                callUploadAck(ulRunner, ulState, 65536L, ackDoneTicks);
            }
            catch (Exception ex) { ulEx = ex; }
        }) { IsBackground = true };

        long ulBytesWhileHeld;
        long ulLastWhileHeld;
        int ulSamplesWhileHeld;
        long ulBeforeUnlock;
        lock (ulGate)
        {
            ulThread.Start();
            var waitUl = Stopwatch.StartNew();
            while ((ulThread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) == 0 && waitUl.ElapsedMilliseconds < 200)
                Thread.Sleep(1);
            ulBytesWhileHeld = Interlocked.Read(ref ulState.Bytes);
            ulLastWhileHeld = Interlocked.Read(ref ulState.Last);
            ulSamplesWhileHeld = ((System.Collections.IList)ulState.Samples).Count;
            Thread.Sleep(300);
            ulBeforeUnlock = Stopwatch.GetTimestamp();
        }
        Check(ulThread.Join(5000), "RS01.c UploadAck: thread must finish after gate release");
        if (ulEx != null) throw ulEx;
        double ulHeldMs = (ulBeforeUnlock - ackDoneTicks) * 1000.0 / Stopwatch.Frequency;
        double ulShiftMs = (ulState.Last - ackDoneTicks) * 1000.0 / Stopwatch.Frequency;
        Check(ulBytesWhileHeld == 0 && ulLastWhileHeld == 0 && ulSamplesWhileHeld == 0 && ulState.Bytes == 65536 && ((System.Collections.IList)ulState.Samples).Count == 1 && ulNotifyUnderGate == 0 && ulHeldMs >= 250.0 && Math.Abs(ulShiftMs) < 0.001,
            "RS01.c UploadAck: ulLastAckTicks must reflect 200 OK timestamp before gate wait without shifting by 300ms hold (heldMs=" + ulHeldMs.ToString("F3") + ", shiftMs=" + ulShiftMs.ToString("F3") + ")");
    }
}
