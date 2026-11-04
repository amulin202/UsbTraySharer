using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>
    /// 在本机所在网段中查找开放 USB/IP 端口（3240）的电脑。
    /// 只扫描有默认网关的物理/无线网卡所在网段，网段大于 /24 时只扫本机所在的 /24。
    /// </summary>
    internal static class LanDiscovery
    {
        private const int MaxParallel = 128;
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(1200);
        private const NetworkInterfaceType PropVirtual = (NetworkInterfaceType)53; // 代理/VPN 等虚拟网卡

        public static async Task<IReadOnlyList<IPAddress>> FindServersAsync(CancellationToken cancellation = default)
        {
            var found = new ConcurrentBag<IPAddress>();
            using var gate = new SemaphoreSlim(MaxParallel);

            var probes = GetCandidateAddresses().Select(async address =>
            {
                await gate.WaitAsync(cancellation).ConfigureAwait(false);
                try
                {
                    // 必须完成 USB/IP 握手才算：代理软件的 TUN 模式会接受任意 TCP 连接
                    await UsbipProtocol.QueryDevicesAsync(address, ProbeTimeout).ConfigureAwait(false);
                    found.Add(address);
                }
                catch (Exception)
                {
                    // 不可达、端口关闭、非 USB/IP 服务
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(probes).ConfigureAwait(false);

            return found.OrderBy(a => BitConverter.ToUInt32(a.GetAddressBytes().Reverse().ToArray(), 0)).ToList();
        }

        internal static IEnumerable<IPAddress> GetCandidateAddresses()
        {
            var own = new HashSet<IPAddress>();
            var networks = new HashSet<(uint Network, int Prefix)>();

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    or PropVirtual) continue;

                var properties = nic.GetIPProperties();
                // 没有 IPv4 网关的通常是 Hyper-V/WSL 等虚拟网卡，跳过
                if (!properties.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)))
                    continue;

                foreach (var unicast in properties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || unicast.IPv4Mask is null) continue;
                    var address = ToUInt32(unicast.Address);
                    if ((address >> 16) == 0xA9FE) continue; // 169.254.0.0/16 链路本地
                    if ((address >> 17) == (0xC612u >> 1)) continue; // 198.18.0.0/15 代理 TUN（fake-ip）常用

                    own.Add(unicast.Address);
                    var prefix = Math.Max(24, CountBits(ToUInt32(unicast.IPv4Mask)));
                    if (prefix >= 31) continue;
                    var mask = uint.MaxValue << (32 - prefix);
                    networks.Add((address & mask, prefix));
                }
            }

            foreach (var (network, prefix) in networks)
            {
                var size = 1u << (32 - prefix);
                for (var offset = 1u; offset < size - 1; offset++)
                {
                    var candidate = FromUInt32(network + offset);
                    if (!own.Contains(candidate)) yield return candidate;
                }
            }
        }

        private static uint ToUInt32(IPAddress address)
        {
            var b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static IPAddress FromUInt32(uint value) =>
            new IPAddress(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

        private static int CountBits(uint value)
        {
            var count = 0;
            for (; value != 0; value <<= 1) count++;
            return count;
        }
    }
}
