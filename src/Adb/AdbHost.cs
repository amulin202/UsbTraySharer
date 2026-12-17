using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    internal sealed class AdbWirelessDevice
    {
        public string Serial { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Product { get; set; } = "";
        public string Device { get; set; } = "";
        public string TransportId { get; set; } = "";
        public string ShareId { get; set; } = "";
        public string Features { get; set; } = "";
        public bool IsWireless { get; set; }

        public string ListLabel => $"{DisplayName} [{(IsWireless ? "无线" : "USB")}] ({Serial})";

        public string Banner => "device::" +
            $"ro.product.name={BannerValue(Product)};ro.product.model={BannerValue(DisplayName)};" +
            $"ro.product.device={BannerValue(Device)};features={Features};";

        private static string BannerValue(string value) => value.Replace(";", "").Replace("\0", "");
    }

    internal static class AdbHost
    {
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);

        /// <summary>列出本机 adb server 上所有在线可调试的设备（默认同时支持 USB 与无线调试手机，免装 USB/IP 驱动）。</summary>
        public static Task<IReadOnlyList<AdbWirelessDevice>> ListWirelessDevicesAsync() =>
            ListDevicesAsync(includeUsb: true);

        public static async Task<IReadOnlyList<AdbWirelessDevice>> ListDevicesAsync(bool includeUsb = true,
            CancellationToken cancellation = default)
        {
            string output;
            try
            {
                output = await QueryAsync("host:devices-l", cancellation).ConfigureAwait(false);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return Array.Empty<AdbWirelessDevice>();
            }

            var devices = new List<AdbWirelessDevice>();
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 3 || fields[1] != "device") continue;

                var hasUsbTag = fields.Skip(2).Any(field => field.StartsWith("usb:", StringComparison.Ordinal));
                var isWireless = !hasUsbTag && IsWirelessSerial(fields[0]);
                // 排除本机回环桥接出的远程设备（127.0.0.1:xxxx），避免循环共享
                if (fields[0].StartsWith("127.0.0.1:", StringComparison.Ordinal) ||
                    fields[0].StartsWith("localhost:", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!isWireless && !includeUsb) continue;

                var id = Field(fields, "transport_id");
                if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var transportId) ||
                    transportId == 0) continue;

                var model = Field(fields, "model").Replace('_', ' ');
                devices.Add(new AdbWirelessDevice
                {
                    Serial = fields[0],
                    DisplayName = model.Length == 0 ? fields[0] : model,
                    Product = Field(fields, "product"),
                    Device = Field(fields, "device"),
                    TransportId = id,
                    IsWireless = isWireless,
                });
            }
            return devices;
        }

        public static async Task<string> GetFeaturesAsync(string transportId, CancellationToken cancellation = default)
        {
            var features = await QueryAsync($"host-transport-id:{transportId}:features", cancellation).ConfigureAwait(false);
            // The loopback bridge waits for an OKAY after each WRTE.
            return string.Join(",", features.Split(',').Where(feature => feature.Length > 0 && feature != "delayed_ack" &&
                feature.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')));
        }

        public static async Task<TcpClient> OpenServiceAsync(string transportId, string service,
            CancellationToken cancellation = default)
        {
            if (!IsDeviceService(service)) throw new InvalidOperationException("该请求不属于共享设备。");
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                await WithDeadlineAsync(client, async () =>
                {
                    await client.ConnectAsync(IPAddress.Loopback, ServerPort()).ConfigureAwait(false);
                    var stream = client.GetStream();
                    await WriteStringAsync(stream, $"host:transport-id:{transportId}").ConfigureAwait(false);
                    await ReadStatusAsync(stream).ConfigureAwait(false);
                    await WriteStringAsync(stream, service).ConfigureAwait(false);
                    await ReadStatusAsync(stream).ConfigureAwait(false);
                }, HandshakeTimeout, cancellation).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        internal static bool IsDeviceService(string service)
        {
            if (service.Length == 0 || service.Length > 65500) return false;
            if (service == "track-jdwp") return true;
            var delimiter = service.IndexOfAny(new[] { ':', ',' });
            if (delimiter < 0) return false;
            var name = service.Substring(0, delimiter);
            if (service.IndexOf('\0') >= 0 && name is not ("abb" or "abb_exec")) return false;
            return name is "shell" or "exec" or "sync" or "jdwp" or "track-app" or
                "abb" or "abb_exec" or "tcp" or "localabstract" or "localreserved" or "localfilesystem" or
                "framebuffer" or "reverse";
        }

        private static async Task<string> QueryAsync(string request, CancellationToken cancellation)
        {
            using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            string result = "";
            await WithDeadlineAsync(client, async () =>
            {
                await client.ConnectAsync(IPAddress.Loopback, ServerPort()).ConfigureAwait(false);
                var stream = client.GetStream();
                await WriteStringAsync(stream, request).ConfigureAwait(false);
                await ReadStatusAsync(stream).ConfigureAwait(false);
                result = await ReadStringAsync(stream).ConfigureAwait(false);
            }, HandshakeTimeout, cancellation).ConfigureAwait(false);
            return result;
        }

        internal static async Task WithDeadlineAsync(TcpClient client, Func<Task> operation, TimeSpan timeout,
            CancellationToken cancellation = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);

            var work = operation();
            var delay = Task.Delay(Timeout.Infinite, linked.Token);
            if (await Task.WhenAny(work, delay).ConfigureAwait(false) != work)
            {
                client.Close();
                // 观察关闭产生的异常，不让停滞的 TCP 握手继续占用连接。
                _ = work.ContinueWith(failed => { _ = failed.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                if (cancellation.IsCancellationRequested)
                    throw new OperationCanceledException("操作已取消。", cancellation);
                throw new TimeoutException("ADB 服务未及时响应。");
            }
            linked.Cancel();
            await work.ConfigureAwait(false);
        }

        internal static async Task ReadStatusAsync(Stream stream)
        {
            var status = Encoding.ASCII.GetString(await ReadExactlyAsync(stream, 4).ConfigureAwait(false));
            if (status == "OKAY") return;
            if (status == "FAIL") throw new IOException(await ReadStringAsync(stream).ConfigureAwait(false));
            throw new IOException("ADB 服务返回了无效的状态。");
        }

        internal static async Task<string> ReadStringAsync(Stream stream)
        {
            var prefix = Encoding.ASCII.GetString(await ReadExactlyAsync(stream, 4).ConfigureAwait(false));
            if (!ushort.TryParse(prefix, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length))
                throw new IOException("ADB 服务返回了无效的长度。");
            return Encoding.UTF8.GetString(await ReadExactlyAsync(stream, length).ConfigureAwait(false));
        }

        internal static async Task WriteStringAsync(Stream stream, string text)
        {
            var data = Encoding.UTF8.GetBytes(text);
            if (data.Length > ushort.MaxValue) throw new IOException("ADB 请求过长。");
            var frame = new byte[4 + data.Length];
            Encoding.ASCII.GetBytes(data.Length.ToString("X4", CultureInfo.InvariantCulture), 0, 4, frame, 0);
            Buffer.BlockCopy(data, 0, frame, 4, data.Length);
            await stream.WriteAsync(frame, 0, frame.Length).ConfigureAwait(false);
        }

        internal static async Task WriteStatusAsync(Stream stream, string? error = null)
        {
            var status = Encoding.ASCII.GetBytes(error == null ? "OKAY" : "FAIL");
            await stream.WriteAsync(status, 0, status.Length).ConfigureAwait(false);
            if (error != null) await WriteStringAsync(stream, error).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int length)
        {
            var data = new byte[length];
            for (var offset = 0; offset < length;)
            {
                var count = await stream.ReadAsync(data, offset, length - offset).ConfigureAwait(false);
                if (count == 0) throw new EndOfStreamException("ADB 连接已关闭。");
                offset += count;
            }
            return data;
        }

        internal static int ServerPort()
        {
            var socket = Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET");
            if (!string.IsNullOrWhiteSpace(socket))
            {
                var parts = socket.Split(':');
                if (parts[0] == "tcp" && ((parts.Length == 2 && ValidPort(parts[1], out var port)) ||
                    (parts.Length == 3 && parts[1] is "localhost" or "127.0.0.1" && ValidPort(parts[2], out port))))
                    return port;
                throw new InvalidOperationException("请将现场 ADB 服务设置为本机 TCP 地址。");
            }
            return ValidPort(Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT"), out var configured)
                ? configured : 5037;
        }

        private static bool IsWirelessSerial(string serial)
        {
            if (serial.TrimEnd('.').EndsWith("._adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase)) return true;
            var colon = serial.LastIndexOf(':');
            return colon > 0 && ValidPort(serial.Substring(colon + 1), out _);
        }

        private static bool ValidPort(string? value, out int port) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

        private static string Field(IEnumerable<string> fields, string name)
        {
            var prefix = name + ":";
            return fields.Skip(2).FirstOrDefault(field => field.StartsWith(prefix, StringComparison.Ordinal))
                ?.Substring(prefix.Length) ?? "";
        }
    }
}
