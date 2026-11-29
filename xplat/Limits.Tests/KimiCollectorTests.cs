using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using DesktopWidgets.Limits.Core;
using DesktopWidgets.Limits.Core.Kimi;
using Xunit;

namespace DesktopWidgets.Limits.Tests
{
    public class KimiCollectorTests
    {
        const string Ready = """{"origin":"http://127.0.0.1:12345","token":"synthetic-process-bearer"}""";
        const string Usage = """
            {"data":{"kind":"ok","quota":{"usages":{"limit5h":{"usedRatio":0,"resetAt":"2030-01-01T00:00:00Z"},
            "monthTotal":{"usedRatio":0.75},"monthCode":{"usedRatio":0.21}},
            "extraUsage":{"balanceCents":0,"totalCents":2500,"monthlyUsedCents":550,"monthlyChargeLimitEnabled":true,"monthlyChargeLimitCents":2500,"currency":"USD"}}}}
            """;
        const string Rejected = """
            {"data":{"kind":"error","message":"Stored token for \"synthetic-reference\" was rejected; re-login required."}}
            """;
        static readonly DateTime Observed = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void UsesOwnLoopbackServerAndSameObservationForUiAndSnapshot()
        {
            var runner = new Launcher(Ready);
            var responder = new Responder(Usage, """{"data":{"kind":"ok","userInfo":{"userId":"private-kimi-id","userLevelName":"Max"}}}""");
            using var http = new HttpClient(responder);
            var clock = new Queue<DateTime>(new[] { Observed, Observed.AddSeconds(1) });
            using var collector = new KimiCollector(runner, runner, http, clock.Dequeue);
            ServiceSnapshot quota = null;
            var snap = collector.Collect(Service(), 1, value => quota = value);

            Assert.Null(quota.AutoPlan);
            Assert.Equal(snap.LastAttemptAt, quota.LastAttemptAt);
            Assert.Equal("Max", snap.Plan);
            Assert.True(snap.AutoPlanIsLevel);
            Assert.NotNull(snap.AccountScope);
            Assert.Equal(SvcStatus.Ok, snap.Status);
            Assert.Equal(new[] { "web", "--json", "--host", "127.0.0.1", "--port", "0" }, runner.Request.Args);
            Assert.True(runner.Request.TerminateOnDispose);
            Assert.True(runner.Request.ReadOnlyStartupLine);
            Assert.True(runner.Request.TimeoutMs >= 45000);
            Assert.False(runner.Stopped);
            Assert.True(Directory.Exists(runner.Request.WorkingDirectory));
            Assert.Equal(new[] { "/api/v1/oauth/usage", "/api/v1/oauth/userinfo" }, responder.RequestPaths);
            Assert.Equal(Observed, snap.DataTime);
            Assert.Equal(Observed.AddSeconds(1), snap.LastAttemptAt);
            Assert.False(snap.ObservationTimeUnknown);
            Assert.Collection(snap.Bars,
                b => AssertWindow(b, "subscription.code", "five_hour", 0),
                b => AssertWindow(b, "subscription.shared", "month", 75));
            Assert.Empty(snap.Extras);
            Assert.Collection(snap.Bars[1].Parts, p => Assert.Equal(21, p.Percent, 6), p => Assert.Equal(54, p.Percent, 6));
            object projection = QuotasProjection.ProjectProvider(snap);
            Assert.Equal("ok", Json.Get(projection, "status"));
            Assert.Equal(QuotasProjection.Stamp(Observed), Json.Get(projection, "measured_at"));
            Assert.DoesNotContain("synthetic-process-bearer", Json.Serialize(projection, false));
            Assert.DoesNotContain("Booster", Json.Serialize(projection, false));
            var first = runner.Request;
            responder.Enqueue(Usage);
            responder.Enqueue("{}");
            clock.Enqueue(Observed);
            clock.Enqueue(Observed);
            Assert.Equal(SvcStatus.Ok, collector.Collect(Service(), 2).Status);
            Assert.Same(first, runner.Request);
            collector.Dispose();
            Assert.True(runner.Stopped);
            Assert.False(Directory.Exists(first.WorkingDirectory));
        }

        [Theory]
        [InlineData("""{"data":{"kind":"error","status":401}}""", null, "нет входа в CLI", "error")]
        [InlineData(Rejected, null, "нет входа в CLI", "error")]
        [InlineData("""{"data":{"kind":"error"}}""", """{"data":{"managed_provider":null}}""", "нет входа в CLI", "error")]
        [InlineData("""{"data":{"kind":"error"}}""", """{"data":{"managed_provider":{"status":"unauthenticated"},"models_ready":true}}""", "нет входа в CLI", "error")]
        [InlineData("""{"data":{"kind":"error"}}""", """{"data":{"managed_provider":{"status":"authenticated"}}}""", "лимиты недоступны", "error")]
        [InlineData("""{"data":{"kind":"error"}}""", """{"data":{}}""", "лимиты недоступны", "error")]
        [InlineData("""{"data":{"kind":"ok","quota":{"usages":{"limit5h":{"usedRatio":1.5}}}}}""", null, "лимиты недоступны", "error")]
        public void DistinguishesConfirmedLoginProblemFromUnknownQuota(string usage, string auth, string status, string projected)
        {
            var runner = new Launcher(Ready);
            var responder = new Responder(auth == null ? new[] { usage } : new[] { usage, auth });
            using var http = new HttpClient(responder);
            using var collector = new KimiCollector(runner, runner, http, () => Observed);
            var snap = collector.Collect(Service(), 1);

            Assert.Equal(status, snap.StatusText);
            Assert.Empty(snap.Bars);
            Assert.Null(snap.DataTime);
            if (status == "нет входа в CLI") Assert.Contains("Kimi Code CLI", snap.Message);
            Assert.Equal(projected, Json.Get(QuotasProjection.ProjectProvider(snap), "status"));
            var paths = new List<string> { "/api/v1/oauth/usage" };
            if (auth != null) paths.Add("/api/v1/auth");
            if (status != "нет входа в CLI") paths.Add("/api/v1/oauth/userinfo");
            Assert.Equal(paths, responder.RequestPaths);
        }

        [Fact]
        public void MissingProfileAfterSuccessfulQuotaKeepsValuesAndAllowsManualPlan()
        {
            var service = Service();
            service.Plan = "Антарес";
            var runner = new Launcher(Ready);
            using var http = new HttpClient(new Responder(Usage));
            using var collector = new KimiCollector(runner, runner, http, () => Observed);
            var snap = collector.Collect(service, 1);
            Assert.Equal(SvcStatus.Ok, snap.Status);
            Assert.Equal(Observed, snap.DataTime);
            Assert.Null(snap.AccountScope);
            Assert.Null(snap.AutoPlan);
            Assert.Equal("Антарес", snap.Plan);
        }

        [Fact]
        public void RestartsAnExitedServerAndRemovesItsDirectory()
        {
            var runner = new Launcher(Ready);
            using var http = new HttpClient(new Responder(Usage, "{}", Usage, "{}"));
            using var collector = new KimiCollector(runner, runner, http, () => Observed);
            Assert.Equal(SvcStatus.Ok, collector.Collect(Service(), 1).Status);
            var old = runner.Request.WorkingDirectory;
            runner.Stopped = true;
            Assert.Equal(SvcStatus.Ok, collector.Collect(Service(), 2).Status);
            Assert.NotEqual(old, runner.Request.WorkingDirectory);
            Assert.False(Directory.Exists(old));
        }

        [Fact]
        public void RejectsNonLoopbackOriginBeforeSendingBearer()
        {
            var runner = new Launcher(Ready.Replace("127.0.0.1", "outside.example.test"));
            var responder = new Responder();
            using var http = new HttpClient(responder);
            using var collector = new KimiCollector(runner, runner, http, () => Observed);
            var snap = collector.Collect(Service(), 1);

            Assert.Equal("сервер недоступен", snap.StatusText);
            Assert.Empty(responder.RequestPaths);
            Assert.True(runner.Stopped);
        }

        static void AssertWindow(LimitBar bar, string pool, string window, double used)
        {
            Assert.Equal(used, bar.Used);
            Assert.Equal(used, bar.Quota.UsedPercent);
            Assert.Equal(pool, bar.Quota.PoolId);
            Assert.Equal(window, bar.Quota.WindowId);
            Assert.Equal(Observed, bar.Quota.MeasuredAt);
        }

        static ServiceConfig Service() => new ServiceConfig { Id = "kimi", Title = "Kimi Code" };

        sealed class Launcher(string ready) : IProcessRunner, ICliSession, ILog
        {
            public CliRequest Request;
            public bool Stopped;
            public bool IsAlive => !Stopped;
            public string Resolve(string configured, string name) => name;
            public CliResult Run(CliRequest request) => throw new NotSupportedException();
            public ICliSession Start(CliRequest request)
            {
                Request = request;
                Stopped = false;
                return this;
            }
            public void WriteLine(string line) => throw new NotSupportedException();
            public string ReadLine(int timeoutMs, out bool timedOut) { timedOut = false; return ready; }
            public string StdErrHint() => throw new NotSupportedException();
            public void Dispose() => Stopped = true;
            public void Write(string line) { }
        }

        sealed class Responder(params string[] replies) : HttpMessageHandler
        {
            readonly Queue<string> pending = new Queue<string>(replies);
            public void Enqueue(string reply) => pending.Enqueue(reply);
            public readonly List<string> RequestPaths = new List<string>();

            protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("127.0.0.1", request.RequestUri.Host);
                Assert.Equal("synthetic-process-bearer", request.Headers.Authorization.Parameter);
                RequestPaths.Add(request.RequestUri.AbsolutePath);
                if (pending.Count == 0) return new HttpResponseMessage(HttpStatusCode.NotFound);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pending.Dequeue()) };
            }

            protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                System.Threading.Tasks.Task.FromResult(Send(request, cancellationToken));
        }
    }
}
