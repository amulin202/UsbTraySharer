using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UsbTraySharer
{
    internal class UsbipdException : Exception
    {
        public UsbipdException(string message) : base(message) { }
    }

    internal sealed class UsbipdNotFoundException : UsbipdException
    {
        public UsbipdNotFoundException()
            : base("未找到 usbipd-win，可在主面板或托盘菜单中点击“安装共享组件”") { }
    }

    /// <summary>
    /// usbipd-win（共享端）CLI 调用。查询（state）以普通权限异步运行并捕获输出；
    /// bind/unbind 通过 runas 单独提权，只看退出码。
    /// </summary>
    internal static class Usbipd
    {
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ChangeTimeout = TimeSpan.FromSeconds(60);

        // 兼容 Windows (1-3) 以及 Linux/多级集线器 USB/IP 服务端 (1-1.2, 3-2.1.4)
        private static readonly Regex BusIdPattern = new Regex(@"^\d{1,3}-\d{1,3}(\.\d{1,3})*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex HardwareIdPattern = new Regex(@"^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public static bool IsValidHardwareId(string? value) => value != null && HardwareIdPattern.IsMatch(value);

        public static bool IsValidBusId(string? value) => value != null && BusIdPattern.IsMatch(value);

        /// <summary>
        /// 只在固定安装目录查找，不走 PATH / 当前目录，避免提权调用时被同名 exe 劫持。
        /// </summary>
        public static string? FindExecutable() => FindInProgramFiles("usbipd-win", "usbipd.exe");

        internal static string? FindInProgramFiles(string folder, string exe)
        {
            var roots = new[]
            {
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            };
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                var path = Path.Combine(root, folder, exe);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        private static string RequireExecutable() => FindExecutable() ?? throw new UsbipdNotFoundException();

        /// <summary>读取所有设备（已连接的与已持久化共享的）。需要 usbipd-win 4.0+。</summary>
        public static IReadOnlyList<UsbDevice> GetState() => GetStateAsync().GetAwaiter().GetResult();

        public static async Task<IReadOnlyList<UsbDevice>> GetStateAsync(CancellationToken cancellation = default)
        {
            var result = await ProcessRunner.RunAsync(RequireExecutable(), "state", QueryTimeout, cancellation: cancellation)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new UsbipdException($"usbipd state 执行失败（需要 usbipd-win 4.0 或更高版本）：{result.Message}");
            return ParseState(result.Output);
        }

        /// <summary>共享当前连接在 busId 端口上的设备（持久化，重启后保留）。</summary>
        public static void Bind(string busId) => BindAsync(busId).GetAwaiter().GetResult();

        public static Task BindAsync(string busId, CancellationToken cancellation = default)
        {
            if (!IsValidBusId(busId)) throw new ArgumentException($"无效的 BUSID：{busId}");
            return RunElevatedAsync("bind", $"bind --busid {busId}", cancellation);
        }

        /// <summary>取消共享；按持久化 GUID 定位，设备未连接时同样有效。</summary>
        public static void Unbind(UsbDevice device) => UnbindAsync(device).GetAwaiter().GetResult();

        public static Task UnbindAsync(UsbDevice device, CancellationToken cancellation = default)
        {
            if (device.PersistedGuid != null && Guid.TryParse(device.PersistedGuid, out var guid))
                return RunElevatedAsync("unbind", $"unbind --guid {guid:D}", cancellation);
            if (IsValidBusId(device.BusId))
                return RunElevatedAsync("unbind", $"unbind --busid {device.BusId}", cancellation);
            throw new UsbipdException("无法定位要取消共享的设备。");
        }

        private static async Task RunElevatedAsync(string verb, string arguments, CancellationToken cancellation)
        {
            var exitCode = await ProcessRunner.RunElevatedAsync(RequireExecutable(), arguments, ChangeTimeout, cancellation: cancellation)
                .ConfigureAwait(false);
            if (exitCode != 0)
                throw new UsbipdException($"usbipd {verb} 失败（退出码 {exitCode}）。");
        }

        internal static IReadOnlyList<UsbDevice> ParseState(string json)
        {
            object? root;
            try
            {
                root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json);
            }
            catch (ArgumentException ex)
            {
                throw new UsbipdException("无法解析 usbipd state 输出：" + ex.Message);
            }

            var devices = new List<UsbDevice>();
            if (root is not IDictionary<string, object> rootObject || Get(rootObject, "Devices") is not IEnumerable items)
                return devices;

            foreach (var item in items)
            {
                if (item is not IDictionary<string, object> d) continue;

                var instanceId = Get(d, "InstanceId") as string;
                if (string.IsNullOrEmpty(instanceId)) continue;

                devices.Add(new UsbDevice(
                    instanceId!,
                    Get(d, "Description") as string ?? instanceId!,
                    FormatBusId(Get(d, "BusId")),
                    NullIfEmpty(Get(d, "PersistedGuid") as string),
                    Get(d, "IsForced") is true,
                    NullIfEmpty(Get(d, "ClientIPAddress") as string)));
            }
            return devices;
        }

        /// <summary>BusId 通常是 "1-3" 字符串；兼容 { "Bus": 1, "Port": 3 } 形式。</summary>
        private static string? FormatBusId(object? value)
        {
            switch (value)
            {
                case string s:
                    return NullIfEmpty(s);
                case IDictionary<string, object> o when Get(o, "Bus") is { } bus && Get(o, "Port") is { } port:
                    var formatted = string.Format(CultureInfo.InvariantCulture, "{0}-{1}", bus, port);
                    return formatted == "0-0" ? null : formatted;
                default:
                    return null;
            }
        }

        private static object? Get(IDictionary<string, object> obj, string key)
        {
            foreach (var pair in obj)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value;
            }
            return null;
        }

        private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    }
}
