using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ResourcesWidget
{
    // Фоновое неблокирующее определение провайдера (ISP) и мобильности маршрута.
    // Публичный IP-адрес нигде не сохраняется и не пишется в логи/файлы.
    sealed class IspResolver : IDisposable
    {
        public sealed class IspResult
        {
            public string Name;
            public string Asn;
            public string Country;
            public bool IsMobile;
            public string Signature;
            public DateTime UpdatedUtc;
        }

        static readonly Regex AsnRegex = new Regex(@"\bAS(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        readonly object gate = new object();
        readonly State state;
        readonly bool disabled;
        IspResult current = new IspResult { Signature = "" };
        HttpWebRequest activeRequest;
        string pendingSignature;
        DateTime pendingSinceUtc;
        DateTime nextRetryUtc = DateTime.MinValue;
        int failCount;
        int busy;
        bool disposed;

        static IspResolver()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }
        }

        public IspResolver(State state, bool disabled)
        {
            this.state = state;
            this.disabled = disabled;
            if (state != null && !string.IsNullOrEmpty(state.IspName))
            {
                DateTime updated = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(state.IspUpdatedUtc))
                    DateTime.TryParse(state.IspUpdatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out updated);
                current = new IspResult
                {
                    Name = state.IspName,
                    Asn = state.IspAsn,
                    Country = state.IspCountry,
                    IsMobile = state.IspIsMobile,
                    Signature = state.IspSignature,
                    UpdatedUtc = updated
                };
            }
        }

        // Применяет закэшированные сведения о провайдере к снимку сети и при необходимости запускает фоновый опрос.
        public void Apply(NetInfo net)
        {
            if (net == null) return;
            string sig = net.RouteSignature ?? "";
            DateTime nowUtc = DateTime.UtcNow;
            bool needResolve = false;
            bool checkWifiHotspot = (net.TransportKind == NetTransportKind.Wifi);

            lock (gate)
            {
                if (current != null && !string.IsNullOrEmpty(current.Name) && string.Equals(current.Signature, sig, StringComparison.Ordinal))
                {
                    net.IspName = current.Name;
                    net.IspAsn = current.Asn;
                    net.IspCountry = current.Country;
                    net.IspIsMobile = current.IsMobile;
                    if (current.IsMobile && net.TransportKind == NetTransportKind.Wifi)
                    {
                        net.TransportKind = NetTransportKind.WifiHotspot;
                        net.TransportLabel = NetTransportClassifier.ToLabel(net.TransportKind);
                    }
                    net.TransportTip = NetTransportClassifier.BuildTransportTip(net);
                    if ((nowUtc - current.UpdatedUtc).TotalHours < 6.0)
                        return;
                }
                else if (current != null && !string.IsNullOrEmpty(current.Name) && string.IsNullOrEmpty(current.Signature))
                {
                    net.IspName = current.Name;
                    net.IspAsn = current.Asn;
                    net.IspCountry = current.Country;
                    net.IspIsMobile = current.IsMobile;
                    net.TransportTip = NetTransportClassifier.BuildTransportTip(net);
                }

                if (disabled || disposed || string.IsNullOrEmpty(sig)) return;

                if (!string.Equals(pendingSignature, sig, StringComparison.Ordinal))
                {
                    pendingSignature = sig;
                    // При первом старте без кэша не ждём полный дебаунс, чтобы карточка быстрее показала провайдера
                    pendingSinceUtc = (current == null || string.IsNullOrEmpty(current.Name)) ? nowUtc.AddSeconds(-2) : nowUtc;
                    nextRetryUtc = DateTime.MinValue;
                    failCount = 0;
                }

                if ((nowUtc - pendingSinceUtc).TotalSeconds >= 1.2 && nowUtc >= nextRetryUtc && Interlocked.CompareExchange(ref busy, 1, 0) == 0)
                {
                    needResolve = true;
                }
            }

            if (needResolve)
            {
                ThreadPool.QueueUserWorkItem(_ => ResolveWorker(sig, checkWifiHotspot));
            }
        }

        void ResolveWorker(string signature, bool needMobileFlag)
        {
            try
            {
                if (disposed) return;
                IspResult res = QueryCascade(signature, needMobileFlag);
                lock (gate)
                {
                    if (disposed) return;
                    // Если маршрут успел смениться во время HTTP-запроса, игнорируем устаревший ответ
                    // и не блокируем опрос нового маршрута 6-часовым таймером.
                    if (!string.Equals(pendingSignature, signature, StringComparison.Ordinal))
                        return;

                    if (res != null && !string.IsNullOrEmpty(res.Name))
                    {
                        current = res;
                        failCount = 0;
                        nextRetryUtc = DateTime.UtcNow.AddHours(6);
                        if (state != null)
                        {
                            state.SaveIsp(
                                res.Name,
                                res.Asn,
                                res.Country,
                                res.IsMobile,
                                res.Signature,
                                res.UpdatedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                        }
                    }
                    else
                    {
                        failCount++;
                        int delaySec = failCount == 1 ? 15 : failCount == 2 ? 45 : failCount == 3 ? 120 : 600;
                        nextRetryUtc = DateTime.UtcNow.AddSeconds(delaySec);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref busy, 0);
            }
        }

        IspResult QueryCascade(string signature, bool needMobileFlag)
        {
            if (!IsSignatureCurrent(signature)) return null;
            IspResult primary = TryIpWhoIs(signature);
            if (primary != null && !string.IsNullOrEmpty(primary.Name))
            {
                if (needMobileFlag || IsKnownMobileIsp(primary.Name))
                {
                    if (!IsSignatureCurrent(signature)) return null;
                    IspResult mobileCheck = TryIpApiCom(signature);
                    if (mobileCheck != null)
                    {
                        primary.IsMobile = mobileCheck.IsMobile || IsKnownMobileIsp(primary.Name);
                        if (string.IsNullOrEmpty(primary.Asn)) primary.Asn = mobileCheck.Asn;
                    }
                    else
                    {
                        primary.IsMobile = IsKnownMobileIsp(primary.Name);
                    }
                }
                return primary;
            }

            if (!IsSignatureCurrent(signature)) return null;
            IspResult fallback1 = TryIpApiCom(signature);
            if (fallback1 != null && !string.IsNullOrEmpty(fallback1.Name))
                return fallback1;

            if (!IsSignatureCurrent(signature)) return null;
            return TryIpSb(signature);
        }

        bool IsSignatureCurrent(string signature)
        {
            lock (gate)
            {
                return !disposed && string.Equals(pendingSignature, signature, StringComparison.Ordinal);
            }
        }

        IspResult TryIpWhoIs(string signature)
        {
            string body = FetchJson("https://ipwho.is/?fields=success,country_code,connection");
            var root = Json.Obj(Json.TryParse(body));
            if (root == null || Json.Bool(Json.Get(root, "success")) == false) return null;
            var conn = Json.Obj(Json.Get(root, "connection"));
            if (conn == null) return null;
            string isp = Json.Str(Json.Get(conn, "isp"));
            string org = Json.Str(Json.Get(conn, "org"));
            string name = NormalizeIspName(isp, org);
            if (string.IsNullOrEmpty(name)) return null;
            double? asnNum = Json.Num(Json.Get(conn, "asn"));
            string asn = asnNum.HasValue && asnNum.Value > 0 ? "AS" + ((long)asnNum.Value).ToString(CultureInfo.InvariantCulture) : null;
            return new IspResult
            {
                Name = name,
                Asn = asn,
                Country = Json.Str(Json.Get(root, "country_code")),
                IsMobile = false,
                Signature = signature,
                UpdatedUtc = DateTime.UtcNow
            };
        }

        IspResult TryIpApiCom(string signature)
        {
            string body = FetchJson("http://ip-api.com/json/?fields=status,countryCode,isp,org,as,mobile,proxy");
            var root = Json.Obj(Json.TryParse(body));
            if (root == null || Json.Str(Json.Get(root, "status")) != "success") return null;
            string isp = Json.Str(Json.Get(root, "isp"));
            string org = Json.Str(Json.Get(root, "org"));
            string asRaw = Json.Str(Json.Get(root, "as"));
            string name = NormalizeIspName(isp, org);
            if (string.IsNullOrEmpty(name)) return null;
            string asn = null;
            if (!string.IsNullOrEmpty(asRaw))
            {
                Match m = AsnRegex.Match(asRaw);
                if (m.Success) asn = "AS" + m.Groups[1].Value;
            }
            return new IspResult
            {
                Name = name,
                Asn = asn,
                Country = Json.Str(Json.Get(root, "countryCode")),
                IsMobile = Json.Bool(Json.Get(root, "mobile")) == true,
                Signature = signature,
                UpdatedUtc = DateTime.UtcNow
            };
        }

        IspResult TryIpSb(string signature)
        {
            string body = FetchJson("https://api.ip.sb/geoip");
            var root = Json.Obj(Json.TryParse(body));
            if (root == null) return null;
            string isp = Json.Str(Json.Get(root, "isp"));
            string org = Json.Str(Json.Get(root, "organization"));
            string name = NormalizeIspName(isp, org);
            if (string.IsNullOrEmpty(name)) return null;
            double? asnNum = Json.Num(Json.Get(root, "asn"));
            string asn = asnNum.HasValue && asnNum.Value > 0 ? "AS" + ((long)asnNum.Value).ToString(CultureInfo.InvariantCulture) : null;
            return new IspResult
            {
                Name = name,
                Asn = asn,
                Country = Json.Str(Json.Get(root, "country_code")),
                IsMobile = IsKnownMobileIsp(name),
                Signature = signature,
                UpdatedUtc = DateTime.UtcNow
            };
        }

        string FetchJson(string url)
        {
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.UserAgent = "ResourcesWidget/1.2";
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.KeepAlive = false;
                lock (gate)
                {
                    if (disposed) return null;
                    activeRequest = req;
                }
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch
            {
                return null;
            }
            finally
            {
                lock (gate)
                {
                    if (ReferenceEquals(activeRequest, req))
                        activeRequest = null;
                }
            }
        }

        static bool IsKnownMobileIsp(string normalizedName)
        {
            if (string.IsNullOrEmpty(normalizedName)) return false;
            return string.Equals(normalizedName, "Vodafone", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedName, "lifecell", StringComparison.OrdinalIgnoreCase);
        }

        // Приводит юридическое название оператора/ASN к короткому понятному бренду для UI.
        public static string NormalizeIspName(string rawIsp, string rawOrg)
        {
            string s = !string.IsNullOrWhiteSpace(rawIsp) ? rawIsp.Trim() : (rawOrg ?? "").Trim();
            if (string.IsNullOrEmpty(s)) return null;

            string check = s + " " + (rawOrg ?? "");
            if (Contains(check, "Kyivstar") || Contains(check, "Київстар")) return "Kyivstar";
            if (Contains(check, "Vodafone") || Contains(check, "VF Ukraine") || Contains(check, "MTS Ukraine")) return "Vodafone";
            if (Contains(check, "lifecell") || Contains(check, "Astelit")) return "lifecell";
            if (Contains(check, "Ukrtelecom") || Contains(check, "Укртелеком")) return "Ukrtelecom";
            if (Contains(check, "Triolan")) return "Triolan";
            if (Contains(check, "Lanet")) return "Lanet";
            if (Contains(check, "Datagroup")) return "Datagroup";
            if (Contains(check, "Volia") || Contains(check, "Воля")) return "Volia";
            if (Contains(check, "Farlep") || Contains(check, "Vega")) return "Vega";
            if (Contains(check, "Fregat")) return "Fregat";
            if (Contains(check, "Domonet")) return "Domonet";
            if (Contains(check, "Starlink") || Contains(check, "SpaceX")) return "Starlink";
            if (Contains(check, "Cloudflare")) return "Cloudflare";

            // Очистка организационно-правовых форм (JSC, PJSC, LLC, Ltd, Inc и др.)
            s = s.Replace("\"", "").Replace("«", "").Replace("»", "").Replace("'", "");
            string[] noise = new[]
            {
                "Private Joint Stock Company", "Public Joint Stock Company", "Joint Stock Company",
                "National Joint-Stock Company", "Limited Liability Company",
                "PJSC", "JSC", "PrJSC", "PrAT", "TOV", "LLC", "L.L.C.", "Ltd.", "Ltd", "Inc.", "Inc",
                "GmbH", "Corp.", "Corp", "Co.", "Company", "Telecommunications", "Telecommunication",
                "Communications", "Communication", "Networks", "Network", "Services", "Ukraine", "ISP"
            };
            foreach (string w in noise)
                s = Regex.Replace(s, @"\b" + Regex.Escape(w) + @"\b\.?", " ", RegexOptions.IgnoreCase);

            s = Regex.Replace(s, @"[,;:\-\(\)]+", " ");
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            s = s.Trim();
            if (string.IsNullOrEmpty(s))
                s = (!string.IsNullOrWhiteSpace(rawIsp) ? rawIsp : rawOrg).Trim();
            if (s.Length > 20)
                s = s.Substring(0, 20).Trim();
            return s;
        }

        static bool Contains(string text, string pattern)
        {
            return !string.IsNullOrEmpty(text) && text.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void Dispose()
        {
            HttpWebRequest reqToAbort;
            lock (gate)
            {
                disposed = true;
                reqToAbort = activeRequest;
                activeRequest = null;
            }
            if (reqToAbort != null)
            {
                try { reqToAbort.Abort(); } catch { }
            }
        }
    }
}
