using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    internal sealed class RemoteHostInfo
    {
        public RemoteHostInfo(string host, string displayName, IReadOnlyList<RemoteDevice> devices, string? error,
            TunnelPeer? tunnel = null)
        {
            Host = host;
            DisplayName = displayName;
            Devices = devices;
            Error = error;
            Tunnel = tunnel;
        }

        /// <summary>局域网电脑为 IP/主机名；跨网络电脑为 “tunnel:10.251.x.y”。</summary>
        public string Host { get; }
        public string DisplayName { get; }
        public IReadOnlyList<RemoteDevice> Devices { get; }
        public string? Error { get; }

        /// <summary>非 null 表示经跨网络连接访问。</summary>
        public TunnelPeer? Tunnel { get; }

        public static string TunnelKey(IPAddress mapped) => "tunnel:" + mapped;
    }

    internal sealed class RemoteSnapshot
    {
        public static readonly RemoteSnapshot Empty =
            new RemoteSnapshot(Array.Empty<RemoteHostInfo>(), Array.Empty<ImportedDevice>(), UsbipClient.IsInstalled, null, null);

        public RemoteSnapshot(IReadOnlyList<RemoteHostInfo> hosts, IReadOnlyList<ImportedDevice> imported,
            bool clientInstalled, string? clientError, string? tunnelStatus)
        {
            Hosts = hosts;
            Imported = imported;
            ClientInstalled = clientInstalled;
            ClientError = clientError;
            TunnelStatus = tunnelStatus;
        }

        public IReadOnlyList<RemoteHostInfo> Hosts { get; }
        public IReadOnlyList<ImportedDevice> Imported { get; }
        public bool ClientInstalled { get; }
        public string? ClientError { get; }

        /// <summary>跨网络连接状态描述；未启用为 null。</summary>
        public string? TunnelStatus { get; }

        public ImportedDevice? FindImported(string host, string busId) =>
            Imported.FirstOrDefault(i => string.Equals(i.Host, host, StringComparison.OrdinalIgnoreCase) && i.BusId == busId);
    }

    /// <summary>汇总“使用远程设备”所需的信息：局域网/跨网络共享电脑的可用设备 + 本机已连接的远程设备。</summary>
    internal static class RemoteBrowser
    {
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan TunnelQueryTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ReverseDnsTimeout = TimeSpan.FromMilliseconds(1200);
        private static readonly ConcurrentDictionary<string, string> DisplayNames =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <param name="scanLan">先扫描局域网，把新发现的共享电脑加入已知列表。</param>
        /// <param name="tunnel">运行中的跨网络连接；null 表示未启用。</param>
        /// <param name="relayHosts">本地中继端口 → 跨网络对端标识，用于识别经中继连接的已导入设备。</param>
        public static async Task<RemoteSnapshot> LoadAsync(bool scanLan, EasyTierNetwork? tunnel,
            IReadOnlyDictionary<int, string> relayHosts, bool forceTunnelRefresh = false,
            CancellationToken cancellation = default)
        {
            if (scanLan)
            {
                var (servers, peerNames) = await LanDiscovery.FindServersWithNamesAsync(cancellation).ConfigureAwait(false);
                foreach (var kv in peerNames)
                {
                    if (!string.IsNullOrEmpty(kv.Value))
                    {
                        var ipStr = kv.Key.ToString();
                        DisplayNames[ipStr] = $"{kv.Value} ({ipStr})";
                    }
                }
                Settings.AddRemoteHosts(servers.Select(s => s.ToString()));
            }

            var lanTask = Task.WhenAll(Settings.RemoteHosts.Select(h => QueryHostAsync(h, cancellation)));
            var tunnelTask = QueryTunnelAsync(tunnel, forceTunnelRefresh, cancellation);
            var importedTask = LoadImportedAsync(cancellation);

            var lanHosts = await lanTask.ConfigureAwait(false);
            var (tunnelHosts, tunnelStatus) = await tunnelTask.ConfigureAwait(false);
            var (installed, imported, error) = await importedTask.ConfigureAwait(false);

            // 经本地中继连接的设备，主机显示为 127.0.0.1:中继端口，换回对端标识
            imported = imported.Select(i =>
                    i.Host == "127.0.0.1" && relayHosts.TryGetValue(i.TcpPort, out var key) ? i.WithHost(key) : i)
                .ToList();

            var hosts = tunnelHosts
                .Concat(lanHosts.OrderBy(h => h.Error != null).ThenBy(h => h.DisplayName, StringComparer.CurrentCulture))
                .ToList();
            return new RemoteSnapshot(hosts, imported, installed, error, tunnelStatus);
        }

        private static async Task<(IReadOnlyList<RemoteHostInfo> Hosts, string? Status)> QueryTunnelAsync(
            EasyTierNetwork? tunnel, bool forceRefresh, CancellationToken cancellation)
        {
            if (tunnel == null) return (Array.Empty<RemoteHostInfo>(), null);
            if (!tunnel.IsRunning || tunnel.Socks is not { } socks)
                return (Array.Empty<RemoteHostInfo>(), "跨网络连接已停止");

            IReadOnlyList<TunnelPeer> peers;
            int relays;
            try
            {
                (peers, relays) = await tunnel.GetPeersAsync(cancellation, forceRefresh).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return (Array.Empty<RemoteHostInfo>(), ex.Message);
            }

            var hosts = await Task.WhenAll(peers.Select(async peer =>
            {
                var key = RemoteHostInfo.TunnelKey(peer.MappedAddress);
                var name = $"跨网络 · {peer.MachineName}" + (string.IsNullOrEmpty(peer.Latency) ? "" : $"（{peer.Latency} ms）");
                try
                {
                    var infoTask = DeviceInfo.QueryAsync(socks, peer.MappedAddress, TunnelQueryTimeout, cancellation);
                    var devices = await UsbipProtocol.QueryDevicesAsync(peer.MappedAddress, TunnelQueryTimeout, socks, key, cancellation)
                        .ConfigureAwait(false);
                    var info = await infoTask.ConfigureAwait(false);
                    // 包括已被占用、不在设备列表中的设备
                    foreach (var i in info.Values) Settings.RememberDeviceName(i.Serial, i.Description);
                    devices = devices
                        .Select(d => info.TryGetValue(d.BusId, out var i) ? d.WithInfo(i.Description, i.Serial) : d)
                        .ToList();
                    return new RemoteHostInfo(key, name, WithRememberedNames(devices), null, peer);
                }
                catch (Exception ex)
                {
                    var message = ex is TimeoutException ? "无响应" : "对方未开启共享组件";
                    return new RemoteHostInfo(key, name, Array.Empty<RemoteDevice>(), message, peer);
                }
            })).ConfigureAwait(false);

            var status = relays == 0 && peers.Count == 0
                ? "正在连接公共节点…"
                : peers.Count == 0
                    ? $"已连接 {relays} 个节点，等待另一台电脑上线"
                    : $"已连接，发现 {peers.Count} 台电脑";
            return (hosts, status);
        }

        private static async Task<(bool Installed, IReadOnlyList<ImportedDevice> Imported, string? Error)> LoadImportedAsync(
            CancellationToken cancellation)
        {
            if (!UsbipClient.IsInstalled) return (false, Array.Empty<ImportedDevice>(), null);
            try
            {
                var imported = await UsbipClient.GetImportedDevicesAsync(cancellation).ConfigureAwait(false);
                foreach (var device in imported) Settings.RememberDeviceName(device.Serial, device.Name);
                return (true, imported, null);
            }
            catch (Exception ex)
            {
                return (true, Array.Empty<ImportedDevice>(), ex.Message);
            }
        }

        private static Task<RemoteHostInfo> QueryHostAsync(string host, CancellationToken cancellation) => Task.Run(async () =>
        {
            try
            {
                var address = Resolve(host);
                var devicesTask = UsbipProtocol.QueryDevicesAsync(address, QueryTimeout, hostKey: host, cancellation: cancellation);
                var name = await GetDisplayNameAsync(host, address, cancellation).ConfigureAwait(false);
                return new RemoteHostInfo(host, name, WithRememberedNames(await devicesTask.ConfigureAwait(false)), null);
            }
            catch (Exception ex)
            {
                var message = ex is SocketException or TimeoutException ? "无法连接" : ex.Message;
                return new RemoteHostInfo(host, DisplayNames.TryGetValue(host, out var n) ? n : host,
                    Array.Empty<RemoteDevice>(), message);
            }
        }, cancellation);

        /// <summary>对端没有公布型号时，用之前记住的型号（按序列号）。</summary>
        private static IReadOnlyList<RemoteDevice> WithRememberedNames(IReadOnlyList<RemoteDevice> devices) =>
            devices.Select(d => d.Description == null && Settings.GetDeviceName(d.Serial) is { } n ? d.WithInfo(n, null) : d)
                .ToList();

        private static IPAddress Resolve(string host)
        {
            if (IPAddress.TryParse(host, out var ip)) return ip;
            return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                   ?? throw new SocketException((int)SocketError.HostNotFound);
        }

        /// <summary>“主机名 (IP)”；反向解析失败或超时时只显示 IP。</summary>
        private static async Task<string> GetDisplayNameAsync(string host, IPAddress address, CancellationToken cancellation)
        {
            if (DisplayNames.TryGetValue(host, out var cached)) return cached;

            string name;
            if (!IPAddress.TryParse(host, out _))
            {
                name = $"{host} ({address})";
            }
            else
            {
                var lookup = Task.Run(() => Dns.GetHostEntry(address).HostName);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                linked.CancelAfter(ReverseDnsTimeout);
                var finished = await Task.WhenAny(lookup, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
                string? hostName = null;
                if (finished == lookup)
                {
                    linked.Cancel();
                    if (lookup.Status == TaskStatus.RanToCompletion)
                        hostName = lookup.Result.Split('.')[0];
                }
                else
                {
                    _ = lookup.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }

                name = string.IsNullOrEmpty(hostName) || hostName == host ? host : $"{hostName} ({host})";
            }
            DisplayNames[host] = name;
            return name;
        }
    }
}
