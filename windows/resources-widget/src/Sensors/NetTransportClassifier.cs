using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace ResourcesWidget
{
    // Распознавание физического транспорта сети (Кабель, USB-модем, Wi-Fi, Раздача Wi-Fi, Моб. сеть)
    // и параллельного VPN-туннеля без прав администратора.
    static class NetTransportClassifier
    {
        sealed class PnpEntry
        {
            public string PnpInstanceId;
            public string Service;
            public string DeviceDesc;
        }

        // Network List Manager (netlistmgr.h): стоимость соединения читается для каждого сетевого подключения отдельно.
        [ComImport, Guid("DCB00000-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface INetworkListManager
        {
            [return: MarshalAs(UnmanagedType.Interface)]
            object GetNetworks(int flags);
            [return: MarshalAs(UnmanagedType.Interface)]
            object GetNetwork(Guid networkId);
            IEnumNetworkConnections GetNetworkConnections();
        }

        [ComImport, Guid("DCB00006-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IEnumNetworkConnections
        {
            [PreserveSig] int get__NewEnum(out IntPtr newEnum);
            [PreserveSig] int Next(uint count, out INetworkConnection connection, out uint fetched);
            [PreserveSig] int Skip(uint count);
            [PreserveSig] int Reset();
            [PreserveSig] int Clone(out IntPtr clone);
        }

        [ComImport, Guid("DCB00005-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface INetworkConnection
        {
            [PreserveSig] int GetNetwork(out IntPtr network);
            [PreserveSig] int get_IsConnectedToInternet(out int value);
            [PreserveSig] int get_IsConnected(out int value);
            [PreserveSig] int GetConnectivity(out uint connectivity);
            [PreserveSig] int GetConnectionId(out Guid id);
            [PreserveSig] int GetAdapterId(out Guid id);
            [PreserveSig] int GetDomainType(out int type);
        }

        [ComImport, Guid("DCB0000A-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface INetworkConnectionCost
        {
            [PreserveSig] int GetCost(out uint cost);
            [PreserveSig] int GetDataPlanStatus(IntPtr status);
        }

        static readonly object CacheGate = new object();
        static readonly Dictionary<string, PnpEntry> PnpCache = new Dictionary<string, PnpEntry>(StringComparer.OrdinalIgnoreCase);
        static DateTime nextCostCheckUtc = DateTime.MinValue;
        static Dictionary<string, uint> cachedCosts = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        static DateTime nextNetInterfaceCheckUtc = DateTime.MinValue;
        static string cachedGatewayIp;
        static string cachedGatewayAdapter;

        public static string ToLabel(NetTransportKind kind)
        {
            switch (kind)
            {
                case NetTransportKind.WiredEthernet: return "Кабель";
                case NetTransportKind.UsbTethering: return "USB-модем";
                case NetTransportKind.Wifi: return "Wi-Fi";
                case NetTransportKind.WifiHotspot: return "Раздача Wi-Fi";
                case NetTransportKind.Wwan: return "Моб. сеть";
                case NetTransportKind.VpnTunnel: return "VPN";
                case NetTransportKind.Bluetooth: return "Bluetooth";
                default: return "Сеть";
            }
        }

        public static string ToCode(NetTransportKind kind)
        {
            switch (kind)
            {
                case NetTransportKind.WiredEthernet: return "wired";
                case NetTransportKind.UsbTethering: return "usb";
                case NetTransportKind.Wifi: return "wifi";
                case NetTransportKind.WifiHotspot: return "hotspot";
                case NetTransportKind.Wwan: return "wwan";
                case NetTransportKind.VpnTunnel: return "vpn";
                case NetTransportKind.Bluetooth: return "bluetooth";
                default: return "";
            }
        }

        public static NetTransportKind FromCode(string code)
        {
            if (string.IsNullOrEmpty(code)) return NetTransportKind.Unknown;
            switch (code.Trim().ToLowerInvariant())
            {
                case "wired": return NetTransportKind.WiredEthernet;
                case "usb": return NetTransportKind.UsbTethering;
                case "wifi": return NetTransportKind.Wifi;
                case "hotspot": return NetTransportKind.WifiHotspot;
                case "wwan": return NetTransportKind.Wwan;
                case "vpn": return NetTransportKind.VpnTunnel;
                case "bluetooth": return NetTransportKind.Bluetooth;
                default: return NetTransportKind.Unknown;
            }
        }

        // Чистая функция классификации (удобна для модульного тестирования всех профилей).
        public static NetTransportKind Classify(
            int ifType,
            int physicalMedium,
            string alias,
            string description,
            string pnpInstanceId,
            string serviceName,
            long linkBps,
            bool isMetered,
            string wifiSsid,
            string gatewayIp)
        {
            string desc = description ?? "";
            string name = alias ?? "";
            string pnp = pnpInstanceId ?? "";
            string svc = serviceName ?? "";

            // 1. Мобильный модем (WWAN: SIM / eSIM). Среда 18 (проводной WAN) мобильной сетью не считается.
            if (ifType == 243 || ifType == 244 || physicalMedium == 8)
                return NetTransportKind.Wwan;

            // 2. Туннель VPN
            if (IsVpnInterface(ifType, name, desc, svc))
                return NetTransportKind.VpnTunnel;

            // 2a. Bluetooth PAN (физическая среда 10, драйвер BthPan): это не кабель.
            // Слово «Bluetooth» в описании учитывается только для не-802.11 интерфейса: у комбинированных
            // адаптеров Wi-Fi + Bluetooth оно есть в описании, но интерфейс остаётся Wi-Fi.
            bool is80211 = ifType == 71 || physicalMedium == 9 || physicalMedium == 1;
            if (physicalMedium == 10 || EqualsAny(svc, "BthPan") || (!is80211 && Contains(desc, "Bluetooth")))
                return NetTransportKind.Bluetooth;

            // 3. Wi-Fi (роутер или раздача с телефона, включая внешние USB Wi-Fi адаптеры)
            if (ifType == 71 || physicalMedium == 9 || physicalMedium == 1 || IsWirelessAdapter(name, desc, svc))
            {
                if (isMetered || IsHotspotSsid(wifiSsid) || IsHotspotGateway(gatewayIp))
                    return NetTransportKind.WifiHotspot;
                return NetTransportKind.Wifi;
            }

            // 4. USB-модем (USB Tethering: RNDIS / CDC NCM / Apple Mobile Device USB)
            if (IsUsbTethering(desc, pnp, svc, linkBps))
                return NetTransportKind.UsbTethering;

            // 5. Проводной Ethernet (Кабель)
            if (ifType == 6 || ifType == 117 || physicalMedium == 14)
                return NetTransportKind.WiredEthernet;

            return NetTransportKind.Unknown;
        }

        static bool IsWirelessAdapter(string alias, string description, string serviceName)
        {
            string name = alias ?? "";
            string desc = description ?? "";
            string svc = serviceName ?? "";
            return Contains(desc, "Wi-Fi") || Contains(desc, "Wireless") || Contains(desc, "802.11") ||
                Contains(desc, "WLAN") || Contains(name, "Wi-Fi") || Contains(name, "Беспроводная") ||
                Contains(svc, "wlan") || Contains(svc, "rtwlan") || Contains(svc, "vwifibus") ||
                Contains(svc, "netwtw") || Contains(svc, "mtkwl") || Contains(svc, "athr");
        }

        public static bool IsUsbTethering(string description, string pnpInstanceId, string serviceName, long linkBps)
        {
            string desc = description ?? "";
            string pnp = pnpInstanceId ?? "";
            string svc = serviceName ?? "";

            if (IsWirelessAdapter("", desc, svc))
                return false;

            if (EqualsAny(svc, "usb_rndisx", "rndismp", "rndismp6", "usbnm", "usbncm", "Netaapl", "AppleKicker"))
                return true;

            if (Contains(desc, "Remote NDIS") || Contains(desc, "RNDIS") || Contains(desc, "UsbNcm") ||
                Contains(desc, "CDC NCM") || Contains(desc, "Apple Mobile Device") || Contains(desc, "Android") ||
                Contains(desc, "USB Tethering") || Contains(desc, "Internet Sharing Device") ||
                Contains(desc, "iPhone") || Contains(desc, "iPad"))
                return true;

            // Характерная скорость USB 2.0 High-Speed RNDIS в Windows (425 984 000 бит/с)
            if (linkBps == 425984000L)
                return true;

            // Любой другой USB-адаптер (USB-Ethernet любого производителя) модемом не считается:
            // модемом определяются только известные драйверы и описания выше.
            return false;
        }

        public static bool IsVpnInterface(int ifType, string alias, string description, string serviceName)
        {
            string name = alias ?? "";
            string desc = description ?? "";
            string svc = serviceName ?? "";

            // Исключить служебные минипорты Windows и виртуальные коммутаторы Hyper-V/WSL
            if (Contains(desc, "WAN Miniport") || Contains(name, "WAN Miniport") ||
                Contains(desc, "Hyper-V") || Contains(name, "vEthernet") ||
                Contains(desc, "Kernel Debug") || Contains(desc, " Teredo") || Contains(desc, "ISATAP") ||
                Contains(desc, "Loopback") || Contains(desc, " Virtual Switch"))
                return false;

            if (Contains(name, "Tailscale") || Contains(desc, "Tailscale") ||
                Contains(name, "Surfshark") || Contains(desc, "Surfshark") ||
                Contains(name, "WireGuard") || Contains(desc, "WireGuard") ||
                Contains(name, "Wintun") || Contains(desc, "Wintun") ||
                Contains(name, "OpenVPN") || Contains(desc, "OpenVPN") || Contains(desc, "TAP-Windows") ||
                Contains(name, "ZeroTier") || Contains(desc, "ZeroTier") ||
                Contains(name, "NordLynx") || Contains(desc, "NordLynx") ||
                Contains(name, "ProtonVPN") || Contains(desc, "ProtonVPN") ||
                Contains(name, "Radmin VPN") || Contains(desc, "Famatech") ||
                EqualsAny(svc, "wintun", "wireguard", "tap0901", "tapvpn"))
                return true;

            if (ifType == 53 || ifType == 131)
                return true;

            return false;
        }

        public static string FormatVpnName(string alias, string description)
        {
            string combined = (alias ?? "") + " " + (description ?? "");
            if (Contains(combined, "Tailscale")) return "Tailscale";
            if (Contains(combined, "Surfshark")) return "Surfshark";
            if (Contains(combined, "NordLynx") || Contains(combined, "NordVPN")) return "NordVPN";
            if (Contains(combined, "Proton")) return "ProtonVPN";
            if (Contains(combined, "ZeroTier")) return "ZeroTier";
            if (Contains(combined, "Radmin")) return "Radmin VPN";
            if (Contains(combined, "WireGuard")) return "WireGuard";
            if (Contains(combined, "OpenVPN") || Contains(combined, "TAP-Windows")) return "OpenVPN";
            if (!string.IsNullOrEmpty(alias) && alias.Length <= 20) return alias;
            return "VPN";
        }

        static bool IsHotspotSsid(string ssid)
        {
            if (string.IsNullOrEmpty(ssid)) return false;
            return Contains(ssid, "iPhone") || Contains(ssid, "Galaxy") || Contains(ssid, "AndroidAP") ||
                Contains(ssid, "Pixel") || Contains(ssid, "Redmi") || Contains(ssid, "POCO") ||
                Contains(ssid, "Xiaomi") || Contains(ssid, "OnePlus") || Contains(ssid, "Motorola") ||
                Contains(ssid, "moto ") || Contains(ssid, "HUAWEI") || Contains(ssid, "Honor");
        }

        static bool IsHotspotGateway(string gw)
        {
            if (string.IsNullOrEmpty(gw)) return false;
            return gw == "172.20.10.1" || gw.StartsWith("192.168.43.", StringComparison.Ordinal) ||
                gw.StartsWith("192.168.42.", StringComparison.Ordinal) || gw.StartsWith("192.168.137.", StringComparison.Ordinal);
        }

        // Обогащает NetInfo сведениями о транспорте, PnP, Wi-Fi, лимитности и маршруте.
        public static void Enrich(NetInfo info, int ifType, int physicalMedium, Guid guid)
        {
            if (info == null) return;
            string guidStr = guid != Guid.Empty ? guid.ToString("B").ToUpperInvariant() : "";
            info.AdapterGuid = guidStr;

            PnpEntry pnp = GetPnpEntry(guidStr);
            bool metered = GetIsMetered(guidStr);
            info.IsMetered = metered;

            string gw = GetGateway(info.Name);
            info.GatewayIp = gw;

            if (ifType == 71 || physicalMedium == 9 || physicalMedium == 1)
            {
                string ssid, std;
                int? sig;
                if (TryReadWlan(guid, out ssid, out std, out sig))
                {
                    info.WifiSsid = ssid;
                    info.WifiStandard = std;
                    info.WifiSignal = sig;
                }
            }

            info.TransportKind = Classify(
                ifType,
                physicalMedium,
                info.Name,
                info.Description,
                pnp != null ? pnp.PnpInstanceId : null,
                pnp != null ? pnp.Service : null,
                info.LinkBps,
                metered,
                info.WifiSsid,
                gw);
            info.TransportLabel = ToLabel(info.TransportKind);
            info.RouteSignature = BuildRouteSignature(info.AdapterGuid ?? info.Name, gw, info.IsVpn, info.VpnName, info.WifiSsid);
            info.TransportTip = BuildTransportTip(info, pnp);
        }

        // Ключ маршрута для кэша провайдера. Для Wi-Fi в ключ входит хеш имени сети (SSID), чтобы разные сети
        // с одинаковым адресом шлюза не сливались; сам SSID на диск не попадает, только 32-битный хеш.
        public static string BuildRouteSignature(string adapterId, string gatewayIp, bool isVpn, string vpnName, string wifiSsid)
        {
            string sig = (adapterId ?? "") + "|" + (gatewayIp ?? "") + "|" + (isVpn ? (vpnName ?? "1") : "0");
            if (!string.IsNullOrEmpty(wifiSsid))
                sig += "|s:" + HashText(wifiSsid);
            return sig;
        }

        static string HashText(string text)
        {
            uint h = 2166136261u;   // FNV-1a
            foreach (byte b in Encoding.UTF8.GetBytes(text))
            {
                h ^= b;
                h *= 16777619u;
            }
            return h.ToString("x8");
        }

        static string BuildTransportTip(NetInfo info, PnpEntry pnp)
        {
            var sb = new StringBuilder();
            sb.Append("Подключение: ").Append(info.TransportLabel ?? "Сеть");
            if (!string.IsNullOrEmpty(info.IspName))
            {
                sb.Append(" · ").Append(info.IspName);
                if (!string.IsNullOrEmpty(info.IspAsn)) sb.Append(" (").Append(info.IspAsn).Append(')');
            }
            if (!string.IsNullOrEmpty(info.Name))
                sb.Append("\nИнтерфейс Windows: ").Append(info.Name);
            if (!string.IsNullOrEmpty(info.Description))
                sb.Append("\nУстройство: ").Append(info.Description);
            if (pnp != null && !string.IsNullOrEmpty(pnp.PnpInstanceId))
            {
                string bus = pnp.PnpInstanceId.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase) ? "PCIe"
                    : pnp.PnpInstanceId.StartsWith("USB\\", StringComparison.OrdinalIgnoreCase) ? "USB"
                    : null;
                if (bus != null || !string.IsNullOrEmpty(pnp.Service))
                    sb.Append("\nШина / драйвер: ").Append(bus ?? "NDIS").Append(!string.IsNullOrEmpty(pnp.Service) ? " (" + pnp.Service + ")" : "");
            }
            if (!string.IsNullOrEmpty(info.WifiSsid))
            {
                sb.Append("\nСеть Wi-Fi: ").Append(info.WifiSsid);
                if (!string.IsNullOrEmpty(info.WifiStandard)) sb.Append(" (").Append(info.WifiStandard).Append(')');
                if (info.WifiSignal.HasValue) sb.Append(", сигнал ").Append(info.WifiSignal.Value).Append(" %");
            }
            if (info.LinkBps > 0)
                sb.Append("\nСкорость линка: ").Append(Fmt.LinkSpeed(info.LinkBps));
            if (info.IsVpn)
                sb.Append("\nАктивен туннель VPN: ").Append(info.VpnName ?? "VPN");
            if (info.IsMetered || info.TransportKind == NetTransportKind.UsbTethering || info.TransportKind == NetTransportKind.WifiHotspot || info.TransportKind == NetTransportKind.Wwan)
                sb.Append("\nРежим трафика: мобильное / лимитное подключение");
            return sb.ToString();
        }

        public static string BuildTransportTip(NetInfo info)
        {
            if (info == null) return null;
            return BuildTransportTip(info, GetPnpEntry(info.AdapterGuid));
        }

        static PnpEntry GetPnpEntry(string guidStr)
        {
            if (string.IsNullOrEmpty(guidStr)) return null;
            lock (CacheGate)
            {
                PnpEntry cached;
                if (PnpCache.TryGetValue(guidStr, out cached)) return cached;
                var entry = new PnpEntry();
                try
                {
                    string connPath = @"SYSTEM\CurrentControlSet\Control\Network\{4D36E972-E325-11CE-BFC1-08002BE10318}\" + guidStr + @"\Connection";
                    using (var connKey = Registry.LocalMachine.OpenSubKey(connPath))
                    {
                        if (connKey != null)
                            entry.PnpInstanceId = connKey.GetValue("PnPInstanceId") as string;
                    }
                    if (!string.IsNullOrEmpty(entry.PnpInstanceId))
                    {
                        using (var enumKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + entry.PnpInstanceId))
                        {
                            if (enumKey != null)
                            {
                                entry.Service = enumKey.GetValue("Service") as string;
                                entry.DeviceDesc = enumKey.GetValue("DeviceDesc") as string;
                            }
                        }
                    }
                }
                catch
                {
                }
                PnpCache[guidStr] = entry;
                return entry;
            }
        }

        // Лимитность только для интерфейса с данным GUID: стоимость других подключений системы не влияет.
        public static bool MeteredForAdapter(IDictionary<string, uint> costsByAdapter, string adapterGuid)
        {
            uint cost;
            if (costsByAdapter == null || string.IsNullOrEmpty(adapterGuid) || !costsByAdapter.TryGetValue(adapterGuid, out cost)) return false;
            // NLM_CONNECTION_COST_FIXED (2) | NLM_CONNECTION_COST_VARIABLE (4)
            return (cost & 0x6u) != 0;
        }

        static bool GetIsMetered(string adapterGuid)
        {
            DateTime now = DateTime.UtcNow;
            if (now >= nextCostCheckUtc)
            {
                nextCostCheckUtc = now.AddSeconds(10);
                cachedCosts = ReadConnectionCosts();
            }
            return MeteredForAdapter(cachedCosts, adapterGuid);
        }

        // Стоимость каждого сетевого подключения Windows, ключ — GUID адаптера (формат "B", заглавные).
        static Dictionary<string, uint> ReadConnectionCosts()
        {
            var result = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            try
            {
                Type nlmType = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
                if (nlmType == null) return result;
                object nlm = Activator.CreateInstance(nlmType);
                try
                {
                    var list = nlm as INetworkListManager;
                    if (list == null) return result;
                    var connections = list.GetNetworkConnections();
                    if (connections == null) return result;
                    try
                    {
                        INetworkConnection conn;
                        uint fetched;
                        while (connections.Next(1, out conn, out fetched) == 0 && fetched == 1 && conn != null)
                        {
                            try
                            {
                                Guid adapterId;
                                var costIf = conn as INetworkConnectionCost;
                                uint cost;
                                if (costIf != null && conn.GetAdapterId(out adapterId) == 0 && costIf.GetCost(out cost) == 0)
                                    result[adapterId.ToString("B").ToUpperInvariant()] = cost;
                            }
                            catch
                            {
                            }
                            finally
                            {
                                Marshal.ReleaseComObject(conn);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(connections);
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(nlm);
                }
            }
            catch
            {
            }
            return result;
        }

        static string GetGateway(string adapterName)
        {
            if (string.IsNullOrEmpty(adapterName)) return null;
            DateTime now = DateTime.UtcNow;
            if (now < nextNetInterfaceCheckUtc && string.Equals(cachedGatewayAdapter, adapterName, StringComparison.Ordinal))
                return cachedGatewayIp;
            nextNetInterfaceCheckUtc = now.AddSeconds(5);
            cachedGatewayAdapter = adapterName;
            cachedGatewayIp = null;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.Name != adapterName) continue;
                    foreach (var g in ni.GetIPProperties().GatewayAddresses)
                    {
                        if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any))
                        {
                            cachedGatewayIp = g.Address.ToString();
                            break;
                        }
                    }
                    break;
                }
            }
            catch
            {
            }
            return cachedGatewayIp;
        }

        static bool TryReadWlan(Guid interfaceGuid, out string ssid, out string standard, out int? signal)
        {
            ssid = null;
            standard = null;
            signal = null;
            if (interfaceGuid == Guid.Empty) return false;
            try
            {
                uint negVer;
                IntPtr client;
                if (Native.WlanOpenHandle(2, IntPtr.Zero, out negVer, out client) != 0 || client == IntPtr.Zero)
                    return false;
                try
                {
                    int dataSize, valueType;
                    IntPtr data;
                    // wlan_intf_opcode_current_connection = 7
                    if (Native.WlanQueryInterface(client, ref interfaceGuid, 7, IntPtr.Zero, out dataSize, out data, out valueType) != 0 || data == IntPtr.Zero)
                        return false;
                    try
                    {
                        // WLAN_CONNECTION_ATTRIBUTES:
                        // isState (4), wlanConnectionMode (4), strProfileName (512 bytes WCHAR[256]),
                        // wlanAssociationAttributes @ 520:
                        //   dot11Ssid: uSSIDLength (4) @ 520, ucSSID[32] @ 524
                        //   dot11BssType (4) @ 556, dot11Bssid[6] @ 560 (+2 pad),
                        //   dot11PhyType (4) @ 568, uDot11PhyIndex (4) @ 572, wlanSignalQuality (4) @ 576
                        if (dataSize >= 580)
                        {
                            int ssidLen = Marshal.ReadInt32(data, 520);
                            if (ssidLen > 0 && ssidLen <= 32)
                            {
                                byte[] rawSsid = new byte[ssidLen];
                                Marshal.Copy(data + 524, rawSsid, 0, ssidLen);
                                ssid = Encoding.UTF8.GetString(rawSsid).Trim('\0');
                            }
                            int phy = Marshal.ReadInt32(data, 568);
                            standard = PhyToStandard(phy);
                            int qual = Marshal.ReadInt32(data, 576);
                            if (qual >= 0 && qual <= 100) signal = qual;
                            return !string.IsNullOrEmpty(ssid);
                        }
                    }
                    finally
                    {
                        Native.WlanFreeMemory(data);
                    }
                }
                finally
                {
                    Native.WlanCloseHandle(client, IntPtr.Zero);
                }
            }
            catch
            {
            }
            return false;
        }

        static string PhyToStandard(int phy)
        {
            switch (phy)
            {
                case 7: return "Wi-Fi 4";    // HT (802.11n)
                case 8: return "Wi-Fi 5";    // VHT (802.11ac)
                case 10: return "Wi-Fi 6";   // HE (802.11ax)
                case 11: return "Wi-Fi 7";   // EHT (802.11be)
                default: return null;
            }
        }

        static bool Contains(string haystack, string needle)
        {
            return !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static bool EqualsAny(string value, params string[] candidates)
        {
            if (string.IsNullOrEmpty(value)) return false;
            foreach (string c in candidates)
                if (string.Equals(value, c, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
