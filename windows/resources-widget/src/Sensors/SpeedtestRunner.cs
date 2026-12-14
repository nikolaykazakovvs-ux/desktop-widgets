using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Threading;

namespace ResourcesWidget
{
    enum SpeedtestPhase
    {
        Idle = 0,
        Ping = 1,
        Download = 2,
        Upload = 3,
        Done = 4,
        Cancelled = 5,
        Error = 6
    }

    sealed class SpeedtestSnapshot
    {
        public SpeedtestPhase Phase;
        public double DownBps;      // байт/с
        public double UpBps;        // байт/с
        public double PingMs;
        public double JitterMs;
        public double UsedMb;
        public string Label;
        public DateTime CompletedAt;
        public string Error;

        public bool IsRunning
        {
            get { return Phase == SpeedtestPhase.Ping || Phase == SpeedtestPhase.Download || Phase == SpeedtestPhase.Upload; }
        }
    }

    // Встроенный многопоточный потоковый замер скорости (Download / Upload / Ping+Jitter) через Cloudflare.
    // Работает в параллельных потоках с буфером 64 КБ (< 85 КБ порога LOH, AllowWriteStreamBuffering = false),
    // без искусственных лимитов трафика, с мгновенной отменой всех активных запросов req.Abort().
    sealed class SpeedtestRunner
    {
        public static readonly SpeedtestRunner Default = new SpeedtestRunner();

        struct RateSample
        {
            public double ElapsedSec;
            public long Bytes;
        }

        sealed class PhaseControl
        {
            public volatile bool StopFlag;
            public volatile bool BudgetReached;
            public volatile bool ErrorAborted;
            public volatile Exception FirstError;
            public volatile bool PhaseClosed;
            public volatile int TotalWorkers;
            public volatile int FailedWorkers;
        }

        readonly object gate = new object();
        SpeedtestSnapshot snap = new SpeedtestSnapshot();
        readonly List<HttpWebRequest> activeReqs = new List<HttpWebRequest>();
        readonly Dictionary<HttpWebRequest, PhaseControl> activeReqOwners = new Dictionary<HttpWebRequest, PhaseControl>();
        PhaseControl currentPhaseCtrl;
        volatile bool cancelRequested;
        int running;
        int boundaryTickPending;
        long activitySeq;

        internal int PingProbeCount = 8;
        internal long PingMaxMs = 5000;
        internal int ParallelStreams = 6;
        internal long DlDurationMs = 8000;
        internal long UlDurationMs = 8000;
        internal int DlChunkBytes = 26214400;
        internal int UlInitialChunkBytes = 524288;
        internal int UlMaxChunkBytes = 16777216;
        internal const int PingMaxBodyBytes = 256;
        internal const int UploadRespMaxBodyBytes = 256;
        internal const int StreamBufferBytes = 65536;

        public static bool IsActive
        {
            get { return Default.Snapshot().IsRunning; }
        }

        public static long CurrentActivitySeq
        {
            get { return Interlocked.Read(ref Default.activitySeq); }
        }

        public static bool HasPendingBoundary
        {
            get { return Interlocked.CompareExchange(ref Default.boundaryTickPending, 0, 0) != 0; }
        }

        public static bool ConsumeBoundaryFlag()
        {
            return Interlocked.Exchange(ref Default.boundaryTickPending, 0) != 0;
        }

        // Возвращает true, если замер идёт сейчас или завершился перед текущим тактом Sampler
        // (чтобы остаток байтов на пограничном такте не попал в органические пики).
        public static bool ConsumeActiveOrBoundary()
        {
            if (Default.Snapshot().IsRunning)
                return true;
            return ConsumeBoundaryFlag();
        }

        internal void SetSnapshot(SpeedtestSnapshot s)
        {
            lock (gate)
            {
                bool wasRunning = snap != null && snap.IsRunning;
                snap = s ?? new SpeedtestSnapshot();
                if (wasRunning || snap.IsRunning)
                {
                    Interlocked.Increment(ref activitySeq);
                    if (wasRunning && !snap.IsRunning)
                        Interlocked.Exchange(ref boundaryTickPending, 1);
                }
            }
            NotifyChanged();
        }

        public event Action Changed;

        public SpeedtestSnapshot Snapshot()
        {
            lock (gate)
            {
                return new SpeedtestSnapshot
                {
                    Phase = snap.Phase,
                    DownBps = snap.DownBps,
                    UpBps = snap.UpBps,
                    PingMs = snap.PingMs,
                    JitterMs = snap.JitterMs,
                    UsedMb = snap.UsedMb,
                    Label = snap.Label,
                    CompletedAt = snap.CompletedAt,
                    Error = snap.Error
                };
            }
        }

        // Инициализирует отображение последним сохранённым замером из state.json.
        public void InitFromState(State state)
        {
            if (state == null || (state.LastTestDownBps <= 0 && state.LastTestUpBps <= 0)) return;
            lock (gate)
            {
                if (snap.Phase != SpeedtestPhase.Idle) return;
                DateTime at = DateTime.Now;
                if (!string.IsNullOrEmpty(state.LastTestAtUtc))
                {
                    DateTime parsed;
                    if (DateTime.TryParse(state.LastTestAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed))
                        at = parsed.ToLocalTime();
                }
                snap = new SpeedtestSnapshot
                {
                    Phase = SpeedtestPhase.Done,
                    DownBps = state.LastTestDownBps,
                    UpBps = state.LastTestUpBps,
                    PingMs = state.LastTestPingMs,
                    JitterMs = state.LastTestJitterMs,
                    UsedMb = state.LastTestUsedMb,
                    Label = state.LastTestLabel,
                    CompletedAt = at
                };
            }
        }

        public bool Start(NetInfo net, State state, NetJournal journal)
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return false;
            string connLabel = net != null
                ? ((net.TransportLabel ?? net.Name ?? "Сеть") + (!string.IsNullOrEmpty(net.IspName) ? " · " + net.IspName : ""))
                : "Сеть";

            lock (gate)
            {
                cancelRequested = false;
                activeReqs.Clear();
                activeReqOwners.Clear();
                currentPhaseCtrl = null;
                Interlocked.Exchange(ref boundaryTickPending, 0);
                Interlocked.Increment(ref activitySeq);
                snap = new SpeedtestSnapshot
                {
                    Phase = SpeedtestPhase.Ping,
                    Label = connLabel
                };
            }
            NotifyChanged();

            var thread = new Thread(() => RunWorker(connLabel, state, journal))
            {
                IsBackground = true,
                Name = "speedtest",
                Priority = ThreadPriority.BelowNormal
            };
            thread.Start();
            return true;
        }

        public void Cancel()
        {
            HttpWebRequest[] reqsToAbort;
            lock (gate)
            {
                cancelRequested = true;
                if (currentPhaseCtrl != null)
                {
                    currentPhaseCtrl.StopFlag = true;
                    currentPhaseCtrl.PhaseClosed = true;
                    currentPhaseCtrl = null;
                }
                reqsToAbort = activeReqs.ToArray();
                activeReqs.Clear();
                activeReqOwners.Clear();
                if (snap.IsRunning || running != 0)
                {
                    snap.Phase = SpeedtestPhase.Cancelled;
                    Interlocked.Exchange(ref boundaryTickPending, 1);
                    Interlocked.Increment(ref activitySeq);
                }
            }
            AbortRequests(reqsToAbort);
            NotifyChanged();
        }

        void RunWorker(string connLabel, State state, NetJournal journal)
        {
            byte[] pingBuf = new byte[StreamBufferBytes];
            long totalBytes = 0;
            try
            {
                // 1. Замер Ping и Jitter (1 прогревочный + PingProbeCount последовательных Keep-Alive запросов в пределах PingMaxMs)
                int probeCount = Math.Max(1, PingProbeCount);
                long pingMaxMs = Math.Max(50L, PingMaxMs);
                var rtts = new List<double>(probeCount);
                double warmupRttMs = -1;
                var pingCtrl = new PhaseControl();
                BeginPhase(pingCtrl, 1);
                var pingOverallSw = Stopwatch.StartNew();

                try
                {
                    using (var pingDeadlineTimer = new Timer(_ => SignalPhaseBudget(pingCtrl), null, pingMaxMs, Timeout.Infinite))
                    {
                        for (int i = 0; i <= probeCount; i++)
                        {
                            if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                            long remainBeforePing = pingMaxMs - pingOverallSw.ElapsedMilliseconds;
                            if (ShouldStopPhase(pingCtrl) || remainBeforePing <= 0)
                            {
                                SignalPhaseBudget(pingCtrl);
                                break;
                            }
                            int reqTimeoutMs = (int)Math.Max(50L, Math.Min(4000L, remainBeforePing));
                            var sw = Stopwatch.StartNew();
                            var req = CreateRequest("https://speed.cloudflare.com/__down?bytes=0", reqTimeoutMs);
                            if (!RegisterActiveReq(req, pingCtrl))
                            {
                                if (pingOverallSw.ElapsedMilliseconds >= pingMaxMs)
                                    SignalPhaseBudget(pingCtrl);
                                break;
                            }
                            bool pingCapReached = false;
                            double sampleRttMs = -1;
                            try
                            {
                                using (var resp = (HttpWebResponse)req.GetResponse())
                                {
                                    if (resp.StatusCode != HttpStatusCode.OK)
                                        throw new WebException("Некорректный статус ответа Ping: " + (int)resp.StatusCode);
                                    sampleRttMs = sw.Elapsed.TotalMilliseconds;
                                    if (resp.ContentLength > PingMaxBodyBytes)
                                    {
                                        pingCapReached = true;
                                        try { req.Abort(); } catch { }
                                    }
                                    else
                                    {
                                        using (var s = resp.GetResponseStream())
                                        {
                                            if (s != null)
                                            {
                                                if (s.CanTimeout)
                                                {
                                                    int streamTimeout = (int)Math.Max(50L, pingMaxMs - pingOverallSw.ElapsedMilliseconds);
                                                    s.ReadTimeout = streamTimeout;
                                                }
                                                int pingRead = 0;
                                                while (!ShouldStopPhase(pingCtrl))
                                                {
                                                    if (pingOverallSw.ElapsedMilliseconds >= pingMaxMs)
                                                    {
                                                        SignalPhaseBudget(pingCtrl);
                                                        break;
                                                    }
                                                    int toRead = PingMaxBodyBytes - pingRead + 1;
                                                    int n = s.Read(pingBuf, 0, Math.Min(toRead, pingBuf.Length));
                                                    if (n <= 0) break;
                                                    int counted = Math.Min(n, Math.Max(0, PingMaxBodyBytes - pingRead));
                                                    pingRead += n;
                                                    Interlocked.Add(ref totalBytes, counted);
                                                    if (pingRead > PingMaxBodyBytes)
                                                    {
                                                        pingCapReached = true;
                                                        try { req.Abort(); } catch { }
                                                        break;
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                                sw.Stop();
                                bool pStop, pBudget, pErrAborted;
                                Exception pFirstErr;
                                GetPhaseState(pingCtrl, out pStop, out pBudget, out pErrAborted, out pFirstErr);
                                if (!pingCapReached && !pBudget)
                                    sampleRttMs = sw.Elapsed.TotalMilliseconds;
                            }
                            catch (Exception ex)
                            {
                                sw.Stop();
                                if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                                if (pingOverallSw.ElapsedMilliseconds >= pingMaxMs)
                                    SignalPhaseBudget(pingCtrl);
                                bool pStop, pBudget, pErrAborted;
                                Exception pFirstErr;
                                GetPhaseState(pingCtrl, out pStop, out pBudget, out pErrAborted, out pFirstErr);
                                if (!pBudget && !pingCapReached)
                                {
                                    RecordWorkerFailure(pingCtrl, ex);
                                    if (rtts.Count == 0 && warmupRttMs <= 0) throw;
                                    break;
                                }
                            }
                            finally
                            {
                                UnregisterActiveReq(req);
                            }

                            if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                            if (sampleRttMs > 0)
                            {
                                if (i == 0) warmupRttMs = sampleRttMs;
                                else rtts.Add(sampleRttMs);
                            }
                            bool loopStop, loopBudget, loopErrAborted;
                            Exception loopFirstErr;
                            GetPhaseState(pingCtrl, out loopStop, out loopBudget, out loopErrAborted, out loopFirstErr);
                            if (pingCapReached || loopBudget || loopStop) break;
                        }
                    }
                }
                finally
                {
                    ClosePhase(pingCtrl);
                }

                if (rtts.Count == 0 && warmupRttMs > 0)
                    rtts.Add(warmupRttMs);

                double minPing = double.MaxValue;
                for (int i = 0; i < rtts.Count; i++)
                {
                    if (rtts[i] < minPing) minPing = rtts[i];
                }
                double finalPingMs = minPing < double.MaxValue ? minPing : 0;
                double jitterSum = 0;
                for (int i = 1; i < rtts.Count; i++)
                    jitterSum += Math.Abs(rtts[i] - rtts[i - 1]);
                double finalJitterMs = rtts.Count > 1 ? jitterSum / (rtts.Count - 1) : 0;

                lock (gate)
                {
                    if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                    snap.PingMs = finalPingMs;
                    snap.JitterMs = finalJitterMs;
                    snap.Phase = SpeedtestPhase.Download;
                    snap.UsedMb = Interlocked.Read(ref totalBytes) / (1024.0 * 1024.0);
                }
                NotifyChanged();

                // 2. Многопоточный потоковый замер Download (ParallelStreams потоков, буфер 64 КБ на поток)
                int streams = Math.Max(1, ParallelStreams);
                long dlMaxMs = Math.Max(50L, DlDurationMs);
                int dlTargetChunk = Math.Max(4096, DlChunkBytes);
                var dlCtrl = new PhaseControl();
                BeginPhase(dlCtrl, streams);
                long dlBytes = 0;
                long dlFirstByteTicks = 0;
                long dlLastByteTicks = 0;
                long dlLastNotifyMs = 0;
                var dlSamples = new List<RateSample>(128);
                var dlOverallSw = Stopwatch.StartNew();

                try
                {
                    using (var dlDeadlineTimer = new Timer(_ => SignalPhaseBudget(dlCtrl), null, dlMaxMs, Timeout.Infinite))
                    {
                        var dlThreads = new Thread[streams];
                        for (int sIdx = 0; sIdx < streams; sIdx++)
                        {
                            int streamId = sIdx;
                            dlThreads[sIdx] = new Thread(() =>
                            {
                                byte[] buf = new byte[StreamBufferBytes];
                                bool workerFailureRecorded = false;
                                while (!ShouldStopPhase(dlCtrl))
                                {
                                    long remain = dlMaxMs - dlOverallSw.ElapsedMilliseconds;
                                    if (remain <= 0)
                                    {
                                        SignalPhaseBudget(dlCtrl);
                                        break;
                                    }
                                    int reqTimeoutMs = (int)Math.Max(50L, Math.Min(10000L, remain));
                                    var req = CreateRequest("https://speed.cloudflare.com/__down?bytes=" + dlTargetChunk, reqTimeoutMs);
                                    if (!RegisterActiveReq(req, dlCtrl))
                                    {
                                        if (dlOverallSw.ElapsedMilliseconds >= dlMaxMs)
                                            SignalPhaseBudget(dlCtrl);
                                        break;
                                    }
                                    bool chunkCapReached = false;
                                    long chunkRead = 0;
                                    try
                                    {
                                        using (var resp = (HttpWebResponse)req.GetResponse())
                                        {
                                            if (resp.StatusCode != HttpStatusCode.OK)
                                                throw new WebException("Некорректный статус ответа Download: " + (int)resp.StatusCode);
                                            bool declaredOversized = resp.ContentLength > dlTargetChunk;
                                            using (var s = resp.GetResponseStream())
                                            {
                                                if (s == null)
                                                    throw new WebException("Пустой поток ответа Download");
                                                if (s.CanTimeout)
                                                {
                                                    int streamTimeout = (int)Math.Max(50L, dlMaxMs - dlOverallSw.ElapsedMilliseconds);
                                                    s.ReadTimeout = streamTimeout;
                                                }
                                                while (!ShouldStopPhase(dlCtrl))
                                                {
                                                    if (dlOverallSw.ElapsedMilliseconds >= dlMaxMs)
                                                    {
                                                        SignalPhaseBudget(dlCtrl);
                                                        break;
                                                    }
                                                    long remainingInChunk = dlTargetChunk - chunkRead;
                                                    if (remainingInChunk <= 0 && declaredOversized)
                                                    {
                                                        chunkCapReached = true;
                                                        try { req.Abort(); } catch { }
                                                        break;
                                                    }
                                                    int toRead = remainingInChunk > 0
                                                        ? (int)Math.Min((long)buf.Length, remainingInChunk)
                                                        : 1;
                                                    int n = s.Read(buf, 0, toRead);
                                                    if (n <= 0) break;
                                                    long readDoneTicks = Stopwatch.GetTimestamp();
                                                    if (ShouldStopPhase(dlCtrl)) break;
                                                    if (remainingInChunk <= 0)
                                                    {
                                                        chunkCapReached = true;
                                                        try { req.Abort(); } catch { }
                                                        break;
                                                    }

                                                    chunkRead += n;
                                                    RecordDownloadProgress(
                                                        dlOverallSw,
                                                        ref dlBytes,
                                                        ref totalBytes,
                                                        ref dlFirstByteTicks,
                                                        ref dlLastByteTicks,
                                                        ref dlLastNotifyMs,
                                                        dlSamples,
                                                        n,
                                                        readDoneTicks);

                                                    if (chunkRead >= dlTargetChunk && declaredOversized)
                                                    {
                                                        chunkCapReached = true;
                                                        try { req.Abort(); } catch { }
                                                        break;
                                                    }
                                                }
                                            }
                                        }
                                        if (chunkRead == 0 && !ShouldStopPhase(dlCtrl) && dlOverallSw.ElapsedMilliseconds < dlMaxMs)
                                            throw new WebException("Пустой ответ сервера Download");
                                    }
                                    catch (Exception ex)
                                    {
                                        if (dlOverallSw.ElapsedMilliseconds >= dlMaxMs)
                                        {
                                            SignalPhaseBudget(dlCtrl);
                                            break;
                                        }
                                        if (ShouldStopPhase(dlCtrl))
                                            break;
                                        if (chunkCapReached)
                                            continue;
                                        if (!workerFailureRecorded)
                                        {
                                            workerFailureRecorded = true;
                                            RecordWorkerFailure(dlCtrl, ex);
                                        }
                                        break;
                                    }
                                    finally
                                    {
                                        UnregisterActiveReq(req);
                                    }
                                }
                            })
                            {
                                IsBackground = true,
                                Name = "speedtest-dl-" + streamId,
                                Priority = ThreadPriority.BelowNormal
                            };
                            dlThreads[sIdx].Start();
                        }

                        for (int sIdx = 0; sIdx < streams; sIdx++)
                            dlThreads[sIdx].Join();
                    }
                }
                finally
                {
                    ClosePhase(dlCtrl);
                }

                if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                long finalDlBytes;
                long dlFirst;
                long dlLast;
                List<RateSample> dlSamplesSnapshot;
                lock (gate)
                {
                    finalDlBytes = Interlocked.Read(ref dlBytes);
                    dlFirst = Interlocked.Read(ref dlFirstByteTicks);
                    dlLast = Interlocked.Read(ref dlLastByteTicks);
                    dlSamplesSnapshot = new List<RateSample>(dlSamples);
                }
                bool dlStop, dlBudget, dlErrorAborted;
                Exception dlFirstError;
                GetPhaseState(dlCtrl, out dlStop, out dlBudget, out dlErrorAborted, out dlFirstError);
                if (dlErrorAborted || finalDlBytes <= 0)
                    throw dlFirstError ?? new WebException("Не удалось выполнить замер загрузки (нет ответа сервера)");

                double dlTransferSec = (dlFirst > 0 && dlLast > dlFirst)
                    ? Math.Max(0.005, (dlLast - dlFirst) / (double)Stopwatch.Frequency)
                    : 0.005;
                double finalDownBps = ComputeSteadyOrOverallRate(finalDlBytes, dlTransferSec, dlSamplesSnapshot);

                lock (gate)
                {
                    if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                    snap.DownBps = finalDownBps;
                    snap.Phase = SpeedtestPhase.Upload;
                    snap.UsedMb = Interlocked.Read(ref totalBytes) / (1024.0 * 1024.0);
                }
                NotifyChanged();

                // 3. Многопоточный потоковый замер Upload (AllowWriteStreamBuffering = false, расчёт строго по подтверждённым 200 OK байтам)
                long ulMaxMs = Math.Max(50L, UlDurationMs);
                int ulInitChunk = Math.Max(1024, UlInitialChunkBytes);
                int ulMaxChunk = Math.Max(ulInitChunk, UlMaxChunkBytes);
                var ulCtrl = new PhaseControl();
                BeginPhase(ulCtrl, streams);
                long ulWrittenBytes = 0;
                long ulAckedBytes = 0;
                long ulFirstWriteTicks = 0;
                long ulLastWriteTicks = 0;
                long ulLastAckTicks = 0;
                long ulLastNotifyMs = 0;
                var ulAckSamples = new List<RateSample>(128);
                var ulOverallSw = Stopwatch.StartNew();

                try
                {
                    using (var ulDeadlineTimer = new Timer(_ => SignalPhaseBudget(ulCtrl), null, ulMaxMs, Timeout.Infinite))
                    {
                        var ulThreads = new Thread[streams];
                        for (int sIdx = 0; sIdx < streams; sIdx++)
                        {
                            int streamId = sIdx;
                            ulThreads[sIdx] = new Thread(() =>
                            {
                                byte[] buf = new byte[StreamBufferBytes];
                                for (int i = 0; i < buf.Length; i++) buf[i] = (byte)((i * 31 + 7 + streamId) & 0xFF);
                                int chunkSize = ulInitChunk;
                                bool workerFailureRecorded = false;

                                while (!ShouldStopPhase(ulCtrl))
                                {
                                    long remain = ulMaxMs - ulOverallSw.ElapsedMilliseconds;
                                    if (remain <= 0)
                                    {
                                        SignalPhaseBudget(ulCtrl);
                                        break;
                                    }
                                    int reqTimeoutMs = (int)Math.Max(50L, Math.Min(10000L, remain));
                                    var req = CreateRequest("https://speed.cloudflare.com/__up", reqTimeoutMs);
                                    req.Method = "POST";
                                    req.ContentType = "application/octet-stream";
                                    req.AllowWriteStreamBuffering = false;
                                    req.ContentLength = chunkSize;
                                    if (!RegisterActiveReq(req, ulCtrl))
                                    {
                                        if (ulOverallSw.ElapsedMilliseconds >= ulMaxMs)
                                            SignalPhaseBudget(ulCtrl);
                                        break;
                                    }

                                    bool ulCapReached = false;
                                    long writtenInChunk = 0;
                                    var chunkSw = Stopwatch.StartNew();
                                    try
                                    {
                                        using (var rs = req.GetRequestStream())
                                        {
                                            if (rs.CanTimeout)
                                            {
                                                int streamTimeout = (int)Math.Max(50L, ulMaxMs - ulOverallSw.ElapsedMilliseconds);
                                                rs.WriteTimeout = streamTimeout;
                                            }
                                            while (writtenInChunk < chunkSize && !ShouldStopPhase(ulCtrl))
                                            {
                                                if (ulOverallSw.ElapsedMilliseconds >= ulMaxMs)
                                                {
                                                    SignalPhaseBudget(ulCtrl);
                                                    break;
                                                }
                                                int toWrite = (int)Math.Min((long)buf.Length, chunkSize - writtenInChunk);
                                                long beforeWriteTicks = Stopwatch.GetTimestamp();
                                                Interlocked.CompareExchange(ref ulFirstWriteTicks, beforeWriteTicks, 0);
                                                rs.Write(buf, 0, toWrite);
                                                long afterWriteTicks = Stopwatch.GetTimestamp();
                                                UpdateMaxTicks(ref ulLastWriteTicks, afterWriteTicks);
                                                writtenInChunk += toWrite;
                                                Interlocked.Add(ref ulWrittenBytes, toWrite);
                                                long curTotal = Interlocked.Add(ref totalBytes, toWrite);

                                                long elMs = ulOverallSw.ElapsedMilliseconds;
                                                long prevNotify = Interlocked.Read(ref ulLastNotifyMs);
                                                if (elMs - prevNotify >= 100 && Interlocked.CompareExchange(ref ulLastNotifyMs, elMs, prevNotify) == prevNotify)
                                                {
                                                    bool shouldNotify = false;
                                                    lock (gate)
                                                    {
                                                        if (!cancelRequested && snap.Phase == SpeedtestPhase.Upload)
                                                        {
                                                            long ackedNow = Interlocked.Read(ref ulAckedBytes);
                                                            long firstTicks = Interlocked.Read(ref ulFirstWriteTicks);
                                                            long lastAck = Interlocked.Read(ref ulLastAckTicks);
                                                            if (ackedNow > 0 && firstTicks > 0 && lastAck > firstTicks)
                                                            {
                                                                double ackSec = Math.Max(0.005, (lastAck - firstTicks) / (double)Stopwatch.Frequency);
                                                                snap.UpBps = ackedNow / ackSec;
                                                            }
                                                            snap.UsedMb = curTotal / (1024.0 * 1024.0);
                                                            shouldNotify = true;
                                                        }
                                                    }
                                                    if (shouldNotify) NotifyChanged();
                                                }
                                            }
                                            if (!ShouldStopPhase(ulCtrl) && writtenInChunk == chunkSize)
                                                rs.Flush();
                                        }

                                        if (ShouldStopPhase(ulCtrl) || writtenInChunk < chunkSize)
                                        {
                                            if (ulOverallSw.ElapsedMilliseconds >= ulMaxMs)
                                                SignalPhaseBudget(ulCtrl);
                                            break;
                                        }

                                        using (var resp = (HttpWebResponse)req.GetResponse())
                                        {
                                            if (resp.StatusCode != HttpStatusCode.OK)
                                                throw new WebException("Некорректный статус ответа Upload: " + (int)resp.StatusCode);

                                            long ackDoneTicks = Stopwatch.GetTimestamp();
                                            RecordUploadAck(
                                                writtenInChunk,
                                                ref ulAckedBytes,
                                                ref totalBytes,
                                                ref ulFirstWriteTicks,
                                                ref ulLastAckTicks,
                                                ulAckSamples,
                                                ackDoneTicks);

                                            if (resp.ContentLength > UploadRespMaxBodyBytes)
                                            {
                                                ulCapReached = true;
                                                try { req.Abort(); } catch { }
                                            }
                                            else
                                            {
                                                using (var s = resp.GetResponseStream())
                                                {
                                                    if (s != null)
                                                    {
                                                        if (s.CanTimeout)
                                                        {
                                                            int streamTimeout = (int)Math.Max(50L, ulMaxMs - ulOverallSw.ElapsedMilliseconds);
                                                            s.ReadTimeout = streamTimeout;
                                                        }
                                                        int ulRespRead = 0;
                                                        while (!ShouldStopPhase(ulCtrl))
                                                        {
                                                            if (ulOverallSw.ElapsedMilliseconds >= ulMaxMs)
                                                            {
                                                                SignalPhaseBudget(ulCtrl);
                                                                break;
                                                            }
                                                            int toRead = UploadRespMaxBodyBytes - ulRespRead + 1;
                                                            int n = s.Read(buf, 0, Math.Min(toRead, buf.Length));
                                                            if (n <= 0) break;
                                                            int counted = Math.Min(n, Math.Max(0, UploadRespMaxBodyBytes - ulRespRead));
                                                            ulRespRead += n;
                                                            Interlocked.Add(ref totalBytes, counted);
                                                            if (ulRespRead > UploadRespMaxBodyBytes)
                                                            {
                                                                ulCapReached = true;
                                                                try { req.Abort(); } catch { }
                                                                break;
                                                            }
                                                        }
                                                    }
                                                }
                                            }
                                        }

                                        chunkSw.Stop();
                                        long chunkMs = chunkSw.ElapsedMilliseconds;
                                        if (chunkMs < 250 && chunkSize < ulMaxChunk)
                                            chunkSize = (int)Math.Min((long)ulMaxChunk, (long)chunkSize * 4);
                                        else if (chunkMs < 750 && chunkSize < ulMaxChunk)
                                            chunkSize = (int)Math.Min((long)ulMaxChunk, (long)chunkSize * 2);
                                    }
                                    catch (Exception ex)
                                    {
                                        if (ulOverallSw.ElapsedMilliseconds >= ulMaxMs)
                                        {
                                            SignalPhaseBudget(ulCtrl);
                                            break;
                                        }
                                        if (ShouldStopPhase(ulCtrl))
                                            break;
                                        if (ulCapReached)
                                            continue;
                                        if (!workerFailureRecorded)
                                        {
                                            workerFailureRecorded = true;
                                            RecordWorkerFailure(ulCtrl, ex);
                                        }
                                        break;
                                    }
                                    finally
                                    {
                                        UnregisterActiveReq(req);
                                    }
                                }
                            })
                            {
                                IsBackground = true,
                                Name = "speedtest-ul-" + streamId,
                                Priority = ThreadPriority.BelowNormal
                            };
                            ulThreads[sIdx].Start();
                        }

                        for (int sIdx = 0; sIdx < streams; sIdx++)
                            ulThreads[sIdx].Join();
                    }
                }
                finally
                {
                    ClosePhase(ulCtrl);
                }

                if (cancelRequested) { FinishCancelled(Interlocked.Read(ref totalBytes)); return; }
                long finalAckedBytes;
                long ulFirst;
                long ulLastAck;
                List<RateSample> ulSamplesSnapshot;
                lock (gate)
                {
                    finalAckedBytes = Interlocked.Read(ref ulAckedBytes);
                    ulFirst = Interlocked.Read(ref ulFirstWriteTicks);
                    ulLastAck = Interlocked.Read(ref ulLastAckTicks);
                    ulSamplesSnapshot = new List<RateSample>(ulAckSamples);
                }
                bool ulStop, ulBudget, ulErrorAborted;
                Exception ulFirstError;
                GetPhaseState(ulCtrl, out ulStop, out ulBudget, out ulErrorAborted, out ulFirstError);
                if (ulErrorAborted || finalAckedBytes <= 0)
                    throw ulFirstError ?? new WebException("Не удалось выполнить замер отдачи (нет подтверждения 200 OK от сервера)");

                double totalAckSec = (ulFirst > 0 && ulLastAck > ulFirst)
                    ? Math.Max(0.005, (ulLastAck - ulFirst) / (double)Stopwatch.Frequency)
                    : 0.005;
                double finalUpBps = ComputeSteadyOrOverallRate(finalAckedBytes, totalAckSec, ulSamplesSnapshot);

                double usedMb = Interlocked.Read(ref totalBytes) / (1024.0 * 1024.0);
                DateTime nowLocal = DateTime.Now;
                double pingRes;
                double jitterRes;
                lock (gate)
                {
                    activeReqs.Clear();
                    activeReqOwners.Clear();
                    currentPhaseCtrl = null;
                    Interlocked.Exchange(ref boundaryTickPending, 1);
                    Interlocked.Increment(ref activitySeq);
                    snap.DownBps = finalDownBps;
                    snap.UpBps = finalUpBps;
                    snap.UsedMb = usedMb;
                    snap.CompletedAt = nowLocal;
                    snap.Phase = SpeedtestPhase.Done;
                    pingRes = snap.PingMs;
                    jitterRes = snap.JitterMs;
                }

                if (state != null)
                {
                    state.SaveSpeedtest(
                        finalDownBps,
                        finalUpBps,
                        pingRes,
                        jitterRes,
                        usedMb,
                        connLabel,
                        nowLocal.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                }
                if (journal != null)
                {
                    journal.RecordSpeedtest(finalDownBps, finalUpBps, pingRes, jitterRes, usedMb, connLabel, nowLocal);
                }
                NotifyChanged();
            }
            catch (WebException)
            {
                if (cancelRequested) FinishCancelled(Interlocked.Read(ref totalBytes));
                else FinishError("Не удалось выполнить замер (нет ответа сервера)", Interlocked.Read(ref totalBytes));
            }
            catch (Exception ex)
            {
                if (cancelRequested) FinishCancelled(Interlocked.Read(ref totalBytes));
                else FinishError("Ошибка замера: " + ex.Message, Interlocked.Read(ref totalBytes));
            }
            finally
            {
                lock (gate)
                {
                    activeReqs.Clear();
                    activeReqOwners.Clear();
                    currentPhaseCtrl = null;
                    Interlocked.Exchange(ref boundaryTickPending, 1);
                    Interlocked.Increment(ref activitySeq);
                }
                Interlocked.Exchange(ref running, 0);
            }
        }

        static void UpdateMaxTicks(ref long location, long candidate)
        {
            while (true)
            {
                long current = Interlocked.Read(ref location);
                if (candidate <= current)
                    return;
                if (Interlocked.CompareExchange(ref location, candidate, current) == current)
                    return;
            }
        }

        static void AppendRateSample(List<RateSample> samples, double elapsedSec, long bytes)
        {
            if (samples == null || bytes <= 0) return;
            double safeSec = Math.Max(0.005, elapsedSec);
            if (samples.Count > 0)
            {
                RateSample prev = samples[samples.Count - 1];
                if (safeSec < prev.ElapsedSec)
                    safeSec = prev.ElapsedSec;
                if (bytes < prev.Bytes)
                    bytes = prev.Bytes;
                if (safeSec == prev.ElapsedSec && bytes == prev.Bytes)
                    return;
            }
            samples.Add(new RateSample { ElapsedSec = safeSec, Bytes = bytes });
        }

        void RecordDownloadProgress(
            Stopwatch dlOverallSw,
            ref long dlBytes,
            ref long totalBytes,
            ref long dlFirstByteTicks,
            ref long dlLastByteTicks,
            ref long dlLastNotifyMs,
            List<RateSample> dlSamples,
            int bytesRead,
            long readDoneTicks)
        {
            if (bytesRead <= 0) return;
            long nowTicks = readDoneTicks > 0 ? readDoneTicks : Stopwatch.GetTimestamp();
            long elMs = dlOverallSw != null ? dlOverallSw.ElapsedMilliseconds : 0;
            bool shouldNotify = false;
            lock (gate)
            {
                long firstTicks = Interlocked.Read(ref dlFirstByteTicks);
                if (firstTicks <= 0 || nowTicks < firstTicks)
                {
                    Interlocked.Exchange(ref dlFirstByteTicks, nowTicks);
                    firstTicks = nowTicks;
                }
                UpdateMaxTicks(ref dlLastByteTicks, nowTicks);
                long lastTicks = Interlocked.Read(ref dlLastByteTicks);
                long curDlBytes = Interlocked.Add(ref dlBytes, bytesRead);
                long curTotalBytes = Interlocked.Add(ref totalBytes, bytesRead);

                long prevNotify = Interlocked.Read(ref dlLastNotifyMs);
                if (elMs - prevNotify >= 100 && Interlocked.CompareExchange(ref dlLastNotifyMs, elMs, prevNotify) == prevNotify)
                {
                    if (!cancelRequested && snap.Phase == SpeedtestPhase.Download)
                    {
                        double elSec = (firstTicks > 0 && lastTicks > firstTicks)
                            ? Math.Max(0.005, (lastTicks - firstTicks) / (double)Stopwatch.Frequency)
                            : 0.005;
                        AppendRateSample(dlSamples, elSec, curDlBytes);
                        snap.DownBps = curDlBytes / elSec;
                        snap.UsedMb = curTotalBytes / (1024.0 * 1024.0);
                        shouldNotify = true;
                    }
                }
            }
            if (shouldNotify) NotifyChanged();
        }

        void RecordUploadAck(
            long writtenInChunk,
            ref long ulAckedBytes,
            ref long totalBytes,
            ref long ulFirstWriteTicks,
            ref long ulLastAckTicks,
            List<RateSample> ulAckSamples,
            long ackDoneTicks)
        {
            if (writtenInChunk <= 0) return;
            long ackTicks = ackDoneTicks > 0 ? ackDoneTicks : Stopwatch.GetTimestamp();
            bool shouldNotify = false;
            lock (gate)
            {
                long firstTicks = Interlocked.Read(ref ulFirstWriteTicks);
                if (firstTicks <= 0 || ackTicks < firstTicks)
                {
                    Interlocked.Exchange(ref ulFirstWriteTicks, ackTicks);
                    firstTicks = ackTicks;
                }
                UpdateMaxTicks(ref ulLastAckTicks, ackTicks);
                long lastAckTicks = Interlocked.Read(ref ulLastAckTicks);
                long curAcked = Interlocked.Add(ref ulAckedBytes, writtenInChunk);
                double ackElapsedSec = (firstTicks > 0 && lastAckTicks > firstTicks)
                    ? Math.Max(0.005, (lastAckTicks - firstTicks) / (double)Stopwatch.Frequency)
                    : 0.005;
                if (!cancelRequested && snap.Phase == SpeedtestPhase.Upload)
                {
                    AppendRateSample(ulAckSamples, ackElapsedSec, curAcked);
                    snap.UpBps = curAcked / ackElapsedSec;
                    snap.UsedMb = Interlocked.Read(ref totalBytes) / (1024.0 * 1024.0);
                    shouldNotify = true;
                }
            }
            if (shouldNotify) NotifyChanged();
        }

        static double ComputeSteadyOrOverallRate(long totalBytesTransferred, double totalSec, List<RateSample> samples)
        {
            if (totalBytesTransferred <= 0 || totalSec <= 0) return 0;
            double overallBps = totalBytesTransferred / Math.Max(0.005, totalSec);
            if (totalSec < 2.5 || samples == null || samples.Count == 0)
                return overallBps;

            double warmupTargetSec = Math.Min(1.5, totalSec * 0.25);
            RateSample baseline = default(RateSample);
            bool foundUnderWarmup = false;
            RateSample earliestOverWarmup = default(RateSample);
            bool foundOverWarmup = false;

            double maxSecUnderWarmup = -1.0;
            long maxBytesUnderWarmup = 0;

            for (int i = 0; i < samples.Count; i++)
            {
                RateSample s = samples[i];
                if (s.ElapsedSec <= 0 || s.Bytes <= 0) continue;
                if (s.ElapsedSec <= warmupTargetSec)
                {
                    if (!foundUnderWarmup || s.ElapsedSec >= maxSecUnderWarmup)
                    {
                        maxSecUnderWarmup = s.ElapsedSec;
                        if (s.Bytes > maxBytesUnderWarmup)
                            maxBytesUnderWarmup = s.Bytes;
                        baseline = new RateSample { ElapsedSec = maxSecUnderWarmup, Bytes = maxBytesUnderWarmup };
                        foundUnderWarmup = true;
                    }
                    else if (s.Bytes > maxBytesUnderWarmup)
                    {
                        maxBytesUnderWarmup = s.Bytes;
                        baseline = new RateSample { ElapsedSec = maxSecUnderWarmup, Bytes = maxBytesUnderWarmup };
                    }
                }
                else if (!foundOverWarmup || s.ElapsedSec < earliestOverWarmup.ElapsedSec)
                {
                    earliestOverWarmup = s;
                    foundOverWarmup = true;
                }
            }

            if (!foundUnderWarmup && foundOverWarmup)
            {
                baseline = earliestOverWarmup;
                foundUnderWarmup = true;
            }

            if (foundUnderWarmup)
            {
                double steadySec = totalSec - baseline.ElapsedSec;
                long steadyBytes = totalBytesTransferred - baseline.Bytes;
                if (steadySec >= 1.0 && steadyBytes > 0)
                    return steadyBytes / steadySec;
            }
            return overallBps;
        }

        void BeginPhase(PhaseControl ctrl, int workerCount)
        {
            if (ctrl == null) return;
            int workers = Math.Max(1, workerCount);
            lock (gate)
            {
                ctrl.TotalWorkers = workers;
                ctrl.FailedWorkers = 0;
                ctrl.StopFlag = cancelRequested;
                ctrl.BudgetReached = false;
                ctrl.ErrorAborted = false;
                ctrl.FirstError = null;
                ctrl.PhaseClosed = false;
                currentPhaseCtrl = ctrl;
            }
        }

        void ClosePhase(PhaseControl ctrl)
        {
            if (ctrl == null) return;
            HttpWebRequest[] reqs;
            lock (gate)
            {
                ctrl.PhaseClosed = true;
                ctrl.StopFlag = true;
                if (ReferenceEquals(currentPhaseCtrl, ctrl))
                    currentPhaseCtrl = null;
                reqs = TakePhaseRequestsLocked(ctrl);
            }
            AbortRequests(reqs);
        }

        bool ShouldStopPhase(PhaseControl ctrl)
        {
            lock (gate)
            {
                if (cancelRequested) return true;
                if (ctrl == null) return false;
                return ctrl.StopFlag || ctrl.BudgetReached || ctrl.ErrorAborted || ctrl.PhaseClosed;
            }
        }

        void GetPhaseState(PhaseControl ctrl, out bool stop, out bool budgetReached, out bool errorAborted, out Exception firstError)
        {
            lock (gate)
            {
                if (ctrl == null)
                {
                    stop = cancelRequested;
                    budgetReached = false;
                    errorAborted = false;
                    firstError = null;
                    return;
                }
                budgetReached = ctrl.BudgetReached;
                errorAborted = ctrl.ErrorAborted;
                firstError = ctrl.FirstError;
                stop = cancelRequested || ctrl.StopFlag || budgetReached || errorAborted || ctrl.PhaseClosed;
            }
        }

        HttpWebRequest[] TakePhaseRequestsLocked(PhaseControl ctrl)
        {
            if (ctrl == null || activeReqs.Count == 0)
                return new HttpWebRequest[0];
            var matching = new List<HttpWebRequest>(activeReqs.Count);
            for (int i = activeReqs.Count - 1; i >= 0; i--)
            {
                HttpWebRequest req = activeReqs[i];
                PhaseControl owner;
                if (req != null && activeReqOwners.TryGetValue(req, out owner) && ReferenceEquals(owner, ctrl))
                {
                    matching.Add(req);
                    activeReqOwners.Remove(req);
                    activeReqs.RemoveAt(i);
                }
            }
            return matching.ToArray();
        }

        static void AbortRequests(HttpWebRequest[] reqs)
        {
            if (reqs == null) return;
            for (int i = 0; i < reqs.Length; i++)
            {
                if (reqs[i] != null)
                {
                    try { reqs[i].Abort(); } catch { }
                }
            }
        }

        bool RegisterActiveReq(HttpWebRequest req, PhaseControl ctrl)
        {
            if (req == null) return false;
            bool abortNow = false;
            lock (gate)
            {
                bool ctrlStopped = ctrl != null && (ctrl.StopFlag || ctrl.BudgetReached || ctrl.ErrorAborted || ctrl.PhaseClosed);
                bool wrongPhase = currentPhaseCtrl != null && ctrl != null && !ReferenceEquals(currentPhaseCtrl, ctrl);
                if (cancelRequested || ctrlStopped || wrongPhase)
                {
                    abortNow = true;
                }
                else
                {
                    if (currentPhaseCtrl == null && ctrl != null)
                        currentPhaseCtrl = ctrl;
                    activeReqs.Add(req);
                    if (ctrl != null)
                        activeReqOwners[req] = ctrl;
                }
            }
            if (abortNow)
            {
                try { req.Abort(); } catch { }
                return false;
            }
            return true;
        }

        void UnregisterActiveReq(HttpWebRequest req)
        {
            if (req == null) return;
            lock (gate)
            {
                activeReqOwners.Remove(req);
                activeReqs.Remove(req);
            }
        }

        void SignalPhaseBudget(PhaseControl ctrl)
        {
            if (ctrl == null) return;
            HttpWebRequest[] reqs;
            lock (gate)
            {
                if (ctrl.PhaseClosed)
                    return;
                if (currentPhaseCtrl != null && !ReferenceEquals(currentPhaseCtrl, ctrl))
                {
                    ctrl.PhaseClosed = true;
                    ctrl.StopFlag = true;
                    reqs = TakePhaseRequestsLocked(ctrl);
                }
                else
                {
                    ctrl.BudgetReached = true;
                    ctrl.StopFlag = true;
                    reqs = TakePhaseRequestsLocked(ctrl);
                }
            }
            AbortRequests(reqs);
        }

        void RecordWorkerFailure(PhaseControl ctrl, Exception ex)
        {
            if (ctrl == null) return;
            HttpWebRequest[] reqsToAbort = null;
            lock (gate)
            {
                if (cancelRequested || ctrl.BudgetReached || ctrl.StopFlag || ctrl.ErrorAborted || ctrl.PhaseClosed)
                    return;
                if (ctrl.FirstError == null && ex != null)
                    ctrl.FirstError = ex;
                int total = Math.Max(1, ctrl.TotalWorkers);
                int failed = ctrl.FailedWorkers + 1;
                ctrl.FailedWorkers = failed;
                if (failed >= total)
                {
                    ctrl.ErrorAborted = true;
                    ctrl.StopFlag = true;
                    reqsToAbort = TakePhaseRequestsLocked(ctrl);
                }
            }
            AbortRequests(reqsToAbort);
        }

        void SignalPhaseError(PhaseControl ctrl, Exception ex)
        {
            if (ctrl == null) return;
            HttpWebRequest[] reqs;
            lock (gate)
            {
                if (ctrl.PhaseClosed)
                    return;
                if (currentPhaseCtrl != null && !ReferenceEquals(currentPhaseCtrl, ctrl))
                {
                    ctrl.PhaseClosed = true;
                    ctrl.StopFlag = true;
                    reqs = TakePhaseRequestsLocked(ctrl);
                }
                else
                {
                    if (ctrl.FirstError == null && ex != null)
                        ctrl.FirstError = ex;
                    ctrl.ErrorAborted = true;
                    ctrl.StopFlag = true;
                    reqs = TakePhaseRequestsLocked(ctrl);
                }
            }
            AbortRequests(reqs);
        }

        void FinishCancelled(long totalBytes)
        {
            lock (gate)
            {
                activeReqs.Clear();
                activeReqOwners.Clear();
                currentPhaseCtrl = null;
                Interlocked.Exchange(ref boundaryTickPending, 1);
                Interlocked.Increment(ref activitySeq);
                snap.Phase = SpeedtestPhase.Cancelled;
                snap.CompletedAt = DateTime.Now;
                snap.UsedMb = totalBytes / (1024.0 * 1024.0);
            }
            NotifyChanged();
        }

        void FinishError(string msg, long totalBytes)
        {
            lock (gate)
            {
                activeReqs.Clear();
                activeReqOwners.Clear();
                currentPhaseCtrl = null;
                Interlocked.Exchange(ref boundaryTickPending, 1);
                Interlocked.Increment(ref activitySeq);
                snap.Phase = SpeedtestPhase.Error;
                snap.Error = msg;
                snap.CompletedAt = DateTime.Now;
                snap.UsedMb = totalBytes / (1024.0 * 1024.0);
            }
            NotifyChanged();
        }

        void NotifyChanged()
        {
            var h = Changed;
            if (h != null)
            {
                try { h(); } catch { }
            }
        }

        internal static HttpWebRequest CreateRequest(string url, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) ResourcesWidget/1.2";
            req.Referer = "https://speed.cloudflare.com/";
            req.Accept = "*/*";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.KeepAlive = true;
            ServicePoint sp = req.ServicePoint;
            if (sp != null)
            {
                sp.Expect100Continue = false;
                sp.UseNagleAlgorithm = false;
                sp.ConnectionLimit = Math.Max(sp.ConnectionLimit, 24);
                sp.ReceiveBufferSize = Math.Max(sp.ReceiveBufferSize, StreamBufferBytes);
            }
            return req;
        }
    }
}
