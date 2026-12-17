using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>远端 USB/IP 服务器上可导入（已 bind）的设备。</summary>
    internal sealed class RemoteDevice
    {
        public RemoteDevice(string host, string busId, ushort vendorId, ushort productId, string? serial,
            string? description = null)
        {
            Host = host;
            BusId = busId;
            HardwareId = $"{vendorId:x4}:{productId:x4}";
            Serial = serial;
            Description = description;
        }

        public string Host { get; }
        public string BusId { get; }
        public string HardwareId { get; }

        /// <summary>来自设备列表 path 字段（usbipd-win 填 InstanceId）。</summary>
        public string? Serial { get; }

        /// <summary>共享端公布的型号（如 “Xiaomi 12”），见 <see cref="DeviceInfo"/>；对端未提供时为 null。</summary>
        public string? Description { get; }

        public RemoteDevice WithInfo(string? description, string? serial) =>
            new RemoteDevice(Host, BusId, Convert.ToUInt16(HardwareId.Substring(0, 4), 16),
                Convert.ToUInt16(HardwareId.Substring(5, 4), 16), Serial ?? serial, description ?? Description);

        /// <summary>菜单显示名：型号优先；否则 “厂商 手机 · 序列号”，便于在连接前区分多台同型号设备。</summary>
        public string Label
        {
            get
            {
                var id = Serial ?? HardwareId;
                if (Description != null) return Serial != null ? $"{Description} · {Serial}" : Description;
                return IsLikelyPhone ? $"{VendorName} 手机 · {id}" : $"USB 设备 · {id}";
            }
        }
        public string? VendorName => UsbDevice.GetPhoneVendor(HardwareId);
        public bool IsLikelyPhone => VendorName != null;
    }

    /// <summary>
    /// USB/IP 1.1.1 的 OP_REQ_DEVLIST 只读查询（用于发现共享设备）。
    /// 设备导入（OP_REQ_IMPORT 与 URB 转发）由 usbip-win2 的驱动完成，这里不实现。
    /// </summary>
    internal static class UsbipProtocol
    {
        public const int DefaultPort = 3240;

        private const ushort Version = 0x0111;
        private const ushort OpReqDevlist = 0x8005;
        private const ushort OpRepDevlist = 0x0005;
        private const int DeviceRecordSize = 312; // path[256] busid[32] + 3*u32 + 3*u16 + 6*u8
        private const int InterfaceRecordSize = 4;
        private const int MaxDevices = 256;

        public static IReadOnlyList<RemoteDevice> QueryDevices(IPAddress address, TimeSpan timeout) =>
            QueryDevicesAsync(address, timeout).GetAwaiter().GetResult();

        /// <summary>
        /// 全异步查询，timeout 覆盖连接 + 握手全过程；超时即关闭连接，不泄漏 Socket 或定时器。
        /// socks 非空时经 EasyTier 的 SOCKS5 入口访问虚拟网络地址；hostKey 为结果中的主机标识（默认为 IP）。
        /// </summary>
        public static async Task<IReadOnlyList<RemoteDevice>> QueryDevicesAsync(IPAddress address, TimeSpan timeout,
            IPEndPoint? socks = null, string? hostKey = null, CancellationToken cancellation = default)
        {
            using var client = new TcpClient(socks != null ? AddressFamily.InterNetwork : address.AddressFamily) { NoDelay = true };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);

            var work = QueryCoreAsync(client, address, socks, hostKey ?? address.ToString());
            var delay = Task.Delay(Timeout.Infinite, linked.Token);
            var finished = await Task.WhenAny(work, delay).ConfigureAwait(false);
            if (finished != work)
            {
                client.Close();
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                if (cancellation.IsCancellationRequested)
                    throw new OperationCanceledException(cancellation);
                throw new TimeoutException($"{address}:{DefaultPort} 无响应。");
            }

            linked.Cancel();
            return await work.ConfigureAwait(false);
        }

        private static async Task<IReadOnlyList<RemoteDevice>> QueryCoreAsync(TcpClient client, IPAddress address,
            IPEndPoint? socks, string host)
        {
            if (socks != null)
                await Socks5.ConnectAsync(client, socks, address, DefaultPort).ConfigureAwait(false);
            else
                await client.ConnectAsync(address, DefaultPort).ConfigureAwait(false);

            var stream = client.GetStream();

            var request = new byte[8];
            WriteUInt16(request, 0, Version);
            WriteUInt16(request, 2, OpReqDevlist);
            await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);

            var header = await ReadExactlyAsync(stream, 12).ConfigureAwait(false);
            var code = ReadUInt16(header, 2);
            var status = ReadUInt32(header, 4);
            var count = ReadUInt32(header, 8);
            if (code != OpRepDevlist) throw new InvalidDataException($"不是 USB/IP 服务器（应答码 0x{code:x4}）。");
            if (status != 0) throw new InvalidDataException($"USB/IP 服务器返回错误状态 {status}。");
            if (count > MaxDevices) throw new InvalidDataException($"设备数量异常：{count}。");

            var devices = new List<RemoteDevice>((int)count);
            for (var i = 0; i < count; i++)
            {
                var record = await ReadExactlyAsync(stream, DeviceRecordSize).ConfigureAwait(false);
                var path = ReadCString(record, 0, 256);
                var busId = ReadCString(record, 256, 32);
                var vendorId = ReadUInt16(record, 300);
                var productId = ReadUInt16(record, 302);
                var interfaceCount = record[311];
                if (interfaceCount > 0)
                    await ReadExactlyAsync(stream, interfaceCount * InterfaceRecordSize).ConfigureAwait(false);

                if (busId.Length > 0)
                    devices.Add(new RemoteDevice(host, busId, vendorId, productId, UsbDevice.ParseSerial(path)));
            }
            return devices;
        }

        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var read = await stream.ReadAsync(buffer, offset, count - offset).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("USB/IP 服务器提前关闭了连接。");
                offset += read;
            }
            return buffer;
        }

        private static string ReadCString(byte[] buffer, int offset, int length)
        {
            var end = Array.IndexOf(buffer, (byte)0, offset, length);
            return Encoding.ASCII.GetString(buffer, offset, (end < 0 ? offset + length : end) - offset);
        }

        private static ushort ReadUInt16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);

        private static uint ReadUInt32(byte[] b, int o) =>
            ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];

        private static void WriteUInt16(byte[] b, int o, ushort v)
        {
            b[o] = (byte)(v >> 8);
            b[o + 1] = (byte)v;
        }
    }
}
