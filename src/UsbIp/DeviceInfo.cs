using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UsbTraySharer
{
    /// <summary>
    /// 共享设备的型号与序列号。USB/IP 的设备列表只有 VID:PID，型号（如 “Xiaomi 12”）要 attach 后才读得到，
    /// 所以由共享端托盘在 127.77.0.1:3241 只读公布 `usbipd state` 中已共享设备的 Description。
    /// 该地址已映射进跨网络隧道（见 EasyTierNetwork），只监听回环，不新增对外端口；
    /// 能访问它的对端本来就能 attach 这些设备。
    /// </summary>
    internal static class DeviceInfo
    {
        public const int Port = 3241;
        private static readonly IPAddress ListenAddress = IPAddress.Parse("127.77.0.1");
        private static readonly byte[] Request = Encoding.ASCII.GetBytes("USHARE-INFO/1\n");
        private static readonly TimeSpan ServeTimeout = TimeSpan.FromSeconds(5);
        private const int MaxReplyBytes = 64 * 1024;

        /// <summary>共享端：持续应答直到 Dispose。端口被占用时返回 null（使用端会退回显示 VID/序列号）。</summary>
        public static IDisposable? StartServer(Func<IReadOnlyList<UsbDevice>> devices)
        {
            var listener = new TcpListener(ListenAddress, Port);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                AppLog.Warn("DeviceInfo", $"无法监听 {ListenAddress}:{Port}", ex);
                return null;
            }
            var server = new Server(listener);
            _ = server.AcceptLoopAsync(devices);
            return server;
        }

        private sealed class Server : IDisposable
        {
            private readonly TcpListener _listener;
            private volatile bool _stopped;

            public Server(TcpListener listener) => _listener = listener;

            public async Task AcceptLoopAsync(Func<IReadOnlyList<UsbDevice>> devices)
            {
                while (!_stopped)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (!_stopped)
                    {
                        continue;
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    _ = ServeAsync(client, devices);
                }
            }

            public void Dispose()
            {
                _stopped = true;
                try { _listener.Stop(); } catch (SocketException) { }
            }
        }

        private static async Task ServeAsync(TcpClient client, Func<IReadOnlyList<UsbDevice>> devices)
        {
            using (client)
            {
                try
                {
                    using var cts = new CancellationTokenSource(ServeTimeout);
                    var stream = client.GetStream();
                    var work = ServeCoreAsync(stream, devices);
                    var finished = await Task.WhenAny(work, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
                    if (finished != work)
                    {
                        client.Close();
                        _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                    else
                    {
                        cts.Cancel();
                        await work.ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // 对端断开或请求无效，忽略
                }
            }
        }

        private static async Task ServeCoreAsync(NetworkStream stream, Func<IReadOnlyList<UsbDevice>> devices)
        {
            var request = await ReadExactlyAsync(stream, Request.Length).ConfigureAwait(false);
            if (!request.SequenceEqual(Request)) return;
            var reply = Encoding.UTF8.GetBytes(Serialize(devices()));
            await stream.WriteAsync(reply, 0, reply.Length).ConfigureAwait(false);
        }

        /// <summary>只公布已共享且已连接的设备，与 USB/IP 设备列表的范围一致。</summary>
        internal static string Serialize(IEnumerable<UsbDevice> devices) =>
            new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                ["Devices"] = devices
                    .Where(d => d.IsBound && d.BusId != null)
                    .Select(d => new Dictionary<string, object?>
                    {
                        ["BusId"] = d.BusId,
                        ["Description"] = d.Description,
                        ["Serial"] = d.Serial,
                    })
                    .ToList(),
            });

        /// <summary>使用端：经 SOCKS5 查询跨网络对端，返回 BusId → (型号, 序列号)。对端是旧版本或无响应时返回空表。</summary>
        public static async Task<IReadOnlyDictionary<string, (string? Description, string? Serial)>> QueryAsync(
            IPEndPoint socks, IPAddress target, TimeSpan timeout, CancellationToken cancellation = default)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);
            try
            {
                var work = QueryCoreAsync(client, socks, target);
                var finished = await Task.WhenAny(work, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
                if (finished == work)
                {
                    linked.Cancel();
                    return await work.ConfigureAwait(false);
                }

                client.Close();
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (Exception)
            {
                // 退回只显示 VID/序列号
            }
            return Empty;
        }

        private static async Task<IReadOnlyDictionary<string, (string? Description, string? Serial)>> QueryCoreAsync(
            TcpClient client, IPEndPoint socks, IPAddress target)
        {
            await Socks5.ConnectAsync(client, socks, target, Port).ConfigureAwait(false);
            var stream = client.GetStream();
            await stream.WriteAsync(Request, 0, Request.Length).ConfigureAwait(false);
            return Parse(await ReadToEndAsync(stream).ConfigureAwait(false));
        }

        private static readonly IReadOnlyDictionary<string, (string?, string?)> Empty =
            new Dictionary<string, (string?, string?)>();

        internal static IReadOnlyDictionary<string, (string? Description, string? Serial)> Parse(string json)
        {
            var result = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
            if (new JavaScriptSerializer().DeserializeObject(json) is not IDictionary<string, object> root ||
                !root.TryGetValue("Devices", out var items) || items is not IEnumerable list)
                return result;

            foreach (var item in list)
            {
                if (item is not IDictionary<string, object> d) continue;
                if (!d.TryGetValue("BusId", out var b) || b is not string busId || !Usbipd.IsValidBusId(busId)) continue;
                result[busId] = (Clean(d, "Description"), Clean(d, "Serial"));
            }
            return result;
        }

        private static string? Clean(IDictionary<string, object> d, string key)
        {
            if (!d.TryGetValue(key, out var v) || v is not string s) return null;
            s = new string(s.Where(c => !char.IsControl(c)).Take(80).ToArray()).Trim();
            return s.Length == 0 ? null : s;
        }

        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            var offset = 0;
            while (offset < count)
            {
                var read = await stream.ReadAsync(buffer, offset, count - offset).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            return buffer;
        }

        private static async Task<string> ReadToEndAsync(Stream stream)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk, 0, chunk.Length).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxReplyBytes) throw new InvalidDataException("型号信息过大。");
                buffer.Write(chunk, 0, read);
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}
