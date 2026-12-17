using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>
    /// 局域网 U-Share 对等快速发现（UDP 3243）：
    /// 共享端轻量应答主机名，使用端毫秒级发现同行电脑并直接拿到主机名（跳过 1.5s 反向 DNS 拖尾）。
    /// 与 TCP 3240 扫描互补，保持对纯 usbipd-win 主机的兼容。
    /// </summary>
    internal static class LanPeerDiscovery
    {
        public const int Port = 3243;
        private const string ProbeMessage = "USHARE-DISCOVER/1";
        private const string ReplyPrefix = "USHARE-HERE/1|";
        private static readonly byte[] ProbeBytes = Encoding.ASCII.GetBytes(ProbeMessage);

        public static IDisposable? StartResponder(Func<int> sharedCountProvider)
        {
            UdpClient? udp = null;
            try
            {
                udp = new UdpClient();
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
                var responder = new Responder(udp, sharedCountProvider);
                _ = responder.LoopAsync();
                return responder;
            }
            catch (SocketException ex)
            {
                udp?.Dispose();
                AppLog.Warn("LanPeerDiscovery", $"无法监听局域网发现端口 UDP {Port}", ex);
                return null;
            }
        }

        /// <summary>向所有活动 IPv4 物理/无线网段发送发现广播，返回 (IP -> 主机名)。</summary>
        public static async Task<IReadOnlyDictionary<IPAddress, string>> DiscoverAsync(TimeSpan timeout,
            CancellationToken cancellation = default)
        {
            var result = new ConcurrentDictionary<IPAddress, string>();
            var ownAddresses = GetOwnIPv4Addresses();
            var targets = GetBroadcastEndpoints();
            if (targets.Count == 0) return result;

            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, 0)) { EnableBroadcast = true };
            foreach (var endpoint in targets)
            {
                try { await udp.SendAsync(ProbeBytes, ProbeBytes.Length, endpoint).ConfigureAwait(false); }
                catch (SocketException) { }
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);

            while (!linked.IsCancellationRequested)
            {
                var receiveTask = udp.ReceiveAsync();
                var finished = await Task.WhenAny(receiveTask, Task.Delay(Timeout.Infinite, linked.Token))
                    .ConfigureAwait(false);
                if (finished != receiveTask)
                {
                    udp.Close();
                    _ = receiveTask.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    break;
                }

                UdpReceiveResult packet;
                try { packet = await receiveTask.ConfigureAwait(false); }
                catch { break; }

                var sender = packet.RemoteEndPoint.Address;
                if (ownAddresses.Contains(sender)) continue;

                var text = Encoding.UTF8.GetString(packet.Buffer);
                if (!text.StartsWith(ReplyPrefix, StringComparison.Ordinal)) continue;
                var parts = text.Substring(ReplyPrefix.Length).Split('|');
                var machine = parts.Length > 0 ? CleanName(parts[0]) : "";
                result[sender] = machine;
            }
            return result;
        }

        private static string CleanName(string raw) =>
            new string(raw.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();

        private static HashSet<IPAddress> GetOwnIPv4Addresses()
        {
            var set = new HashSet<IPAddress>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        set.Add(unicast.Address);
                }
            }
            return set;
        }

        private static List<IPEndPoint> GetBroadcastEndpoints()
        {
            var endpoints = new HashSet<IPAddress>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    or (NetworkInterfaceType)53) continue;

                var props = nic.GetIPProperties();
                if (!props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                    continue;

                foreach (var unicast in props.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask == null) continue;
                    var ip = unicast.Address.GetAddressBytes();
                    var mask = unicast.IPv4Mask.GetAddressBytes();
                    var bcast = new byte[4];
                    for (var i = 0; i < 4; i++) bcast[i] = (byte)(ip[i] | ~mask[i]);
                    endpoints.Add(new IPAddress(bcast));
                }
            }
            endpoints.Add(IPAddress.Broadcast);
            return endpoints.Select(ip => new IPEndPoint(ip, Port)).ToList();
        }

        private sealed class Responder : IDisposable
        {
            private readonly UdpClient _udp;
            private readonly Func<int> _sharedCountProvider;
            private volatile bool _disposed;

            public Responder(UdpClient udp, Func<int> sharedCountProvider)
            {
                _udp = udp;
                _sharedCountProvider = sharedCountProvider;
            }

            public async Task LoopAsync()
            {
                while (!_disposed)
                {
                    UdpReceiveResult received;
                    try { received = await _udp.ReceiveAsync().ConfigureAwait(false); }
                    catch { return; }

                    try
                    {
                        var text = Encoding.ASCII.GetString(received.Buffer);
                        if (text != ProbeMessage) continue;
                        var reply = Encoding.UTF8.GetBytes($"{ReplyPrefix}{Environment.MachineName}|{_sharedCountProvider()}");
                        await _udp.SendAsync(reply, reply.Length, received.RemoteEndPoint).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 忽略单次响应异常
                    }
                }
            }

            public void Dispose()
            {
                _disposed = true;
                try { _udp.Close(); } catch { }
            }
        }
    }
}
