using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace UsbTraySharer
{
    internal sealed class UsbipClientNotFoundException : Exception
    {
        public UsbipClientNotFoundException()
            : base("未安装远程设备驱动（usbip-win2）。") { }
    }

    /// <summary>本机已导入（attach）的远程设备，来自 `usbip port`。</summary>
    internal sealed class ImportedDevice
    {
        public ImportedDevice(int port, string host, string busId, int tcpPort = UsbipProtocol.DefaultPort,
            string? hardwareId = null, string? serial = null, string? name = null)
        {
            Port = port;
            Host = host;
            BusId = busId;
            TcpPort = tcpPort;
            HardwareId = hardwareId;
            Serial = serial;
            Name = name;
        }

        /// <summary>本机虚拟控制器端口号（detach -p 用）。</summary>
        public int Port { get; }

        /// <summary>usbip 连接的主机；跨网络设备在 RemoteBrowser 中被换成对端标识。</summary>
        public string Host { get; }

        public string BusId { get; }

        /// <summary>usbip 连接的 TCP 端口；跨网络设备是本地中继端口。</summary>
        public int TcpPort { get; }

        /// <summary>VID:PID（小写），来自 `usbip port`。</summary>
        public string? HardwareId { get; }

        /// <summary>本机枚举后读到的序列号与型号（见 <see cref="ImportedDeviceNames"/>）。</summary>
        public string? Serial { get; }
        public string? Name { get; }

        public ImportedDevice WithHost(string host) =>
            new ImportedDevice(Port, host, BusId, TcpPort, HardwareId, Serial, Name);

        /// <summary>菜单显示名；设备已被本机占用、不在对端设备列表中时使用。</summary>
        public string? Label =>
            Name != null ? (Serial != null ? $"{Name} · {Serial}" : Name)
            : Serial != null ? $"USB 设备 · {Serial}"
            : null;

        public ImportedDevice WithLocalInfo(string? serial, string? name) =>
            new ImportedDevice(Port, Host, BusId, TcpPort, HardwareId, serial, name);
    }

    /// <summary>
    /// usbip-win2（使用端）CLI 调用。其虚拟主机控制器对普通用户开放读写，
    /// attach/detach/port 均无需提权；只有安装驱动时需要管理员权限。
    /// </summary>
    internal static class UsbipClient
    {
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan FindCacheTtl = TimeSpan.FromSeconds(60);

        private static readonly Regex HostPattern = new Regex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,252}$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PortLine = new Regex(@"^\s*Port\s+(\d+):",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex HardwareIdLine = new Regex(@"\(([0-9a-fA-F]{4}:[0-9a-fA-F]{4})\)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex LocationLine = new Regex(@"usbip://(\S+?):(\d+)/(\S+)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex DisplayNamePattern = new Regex(@"^USBip(\s|$)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly object FindCacheGate = new object();
        private static string? _cachedExecutable;
        private static DateTime _cachedAtUtc = DateTime.MinValue;

        public static bool IsValidHost(string? host) => host != null && HostPattern.IsMatch(host);

        /// <summary>安装驱动后显式失效路径缓存。</summary>
        public static void InvalidateCache()
        {
            lock (FindCacheGate)
            {
                _cachedExecutable = null;
                _cachedAtUtc = DateTime.MinValue;
            }
        }

        /// <summary>
        /// 固定安装目录或 HKLM 卸载信息中的安装位置（带 60 秒缓存，避免未安装时每轮询都全量扫描数百条卸载注册表项）。
        /// </summary>
        public static string? FindExecutable()
        {
            var now = DateTime.UtcNow;
            lock (FindCacheGate)
            {
                if (now - _cachedAtUtc < FindCacheTtl)
                {
                    if (_cachedExecutable == null || File.Exists(_cachedExecutable))
                        return _cachedExecutable;
                }
            }

            var resolved = FindExecutableUncached();
            lock (FindCacheGate)
            {
                _cachedExecutable = resolved;
                _cachedAtUtc = now;
            }
            return resolved;
        }

        private static string? FindExecutableUncached()
        {
            var path = Usbipd.FindInProgramFiles("USBip", "usbip.exe");
            if (path != null) return path;

            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;

                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var entry = uninstall.OpenSubKey(name);
                    // “USBip” 或 “USBip version x”，排除 usbipd-win
                    if (entry?.GetValue("DisplayName") is not string displayName ||
                        !DisplayNamePattern.IsMatch(displayName)) continue;
                    if (entry.GetValue("InstallLocation") is not string dir || dir.Length == 0) continue;

                    var candidate = Path.Combine(dir, "usbip.exe");
                    if (File.Exists(candidate)) return candidate;
                }
            }
            return null;
        }

        public static bool IsInstalled => FindExecutable() != null;

        private static string RequireExecutable() => FindExecutable() ?? throw new UsbipClientNotFoundException();

        public static IReadOnlyList<ImportedDevice> GetImportedDevices() =>
            GetImportedDevicesAsync().GetAwaiter().GetResult();

        public static async Task<IReadOnlyList<ImportedDevice>> GetImportedDevicesAsync(CancellationToken cancellation = default)
        {
            var result = await ProcessRunner.RunAsync(RequireExecutable(), "port", QueryTimeout, cancellation: cancellation)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"读取已连接的远程设备失败：{result.Message}");
            return ImportedDeviceNames.Enrich(ParsePortOutput(result.Output));
        }

        /// <summary>连接远程设备，返回本机虚拟端口号。tcpPort 非默认时用于跨网络中继。</summary>
        public static int Attach(string host, string busId, int tcpPort = UsbipProtocol.DefaultPort) =>
            AttachAsync(host, busId, tcpPort).GetAwaiter().GetResult();

        public static async Task<int> AttachAsync(string host, string busId, int tcpPort = UsbipProtocol.DefaultPort,
            CancellationToken cancellation = default)
        {
            Validate(host, busId);
            var result = await ProcessRunner.RunAsync(RequireExecutable(),
                $"{TcpPortOption(tcpPort)}attach -r {host} -b {busId} --once --terse", AttachTimeout, cancellation: cancellation)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"连接设备 {busId} 失败：{result.Message}{ExplainAttachError(result.Message)}");

            var text = ProcessResult.FirstLine(result.Output);
            return int.TryParse(text, out var port) ? port : 0;
        }

        /// <summary>断开远程设备，并停止 usbip-win2 对它的自动重连。</summary>
        public static void Detach(ImportedDevice device, string? connectHost = null) =>
            DetachAsync(device, connectHost).GetAwaiter().GetResult();

        public static async Task DetachAsync(ImportedDevice device, string? connectHost = null,
            CancellationToken cancellation = default)
        {
            var exe = RequireExecutable();
            var result = await ProcessRunner.RunAsync(exe, $"detach -p {device.Port}", QueryTimeout, cancellation: cancellation)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"断开端口 {device.Port} 失败：{result.Message}");

            var host = connectHost ?? device.Host;
            if (IsValidHost(host) && Usbipd.IsValidBusId(device.BusId))
                await ProcessRunner.RunAsync(exe, $"{TcpPortOption(device.TcpPort)}attach -r {host} -b {device.BusId} -x",
                    QueryTimeout, cancellation: cancellation).ConfigureAwait(false);
        }

        /// <summary>
        /// 最常见的失败：共享端电脑上有程序占用该设备（adb、scrcpy、手机助手），usbipd 无法把它从本机卸下
        /// （其日志为 CR_REMOVE_VETOED / PNP_VetoOutstandingOpen，客户端看到 busy 或连接被关闭）。
        /// </summary>
        private static string ExplainAttachError(string message)
        {
            var m = message.ToLowerInvariant();
            if (m.Contains("busy") || m.Contains("already exported") || message.Contains("网络名不再可用"))
                return "\n\n对方电脑上可能有程序正在使用这台设备（如 adb、scrcpy、手机助手）。" +
                       "请在对方电脑关闭这些程序（或执行 adb kill-server）后重试。";
            if (m.Contains("没有正确答复") || m.Contains("timed out") || m.Contains("timeout"))
                return "\n\n对方电脑无响应，请确认对方 U-Share 正在运行且已共享该设备。";
            return "";
        }

        // 全局选项须放在子命令之前；用长名，避免与 attach 的 -t（--terse）混淆
        private static string TcpPortOption(int tcpPort) =>
            tcpPort == UsbipProtocol.DefaultPort ? "" : $"--tcp-port {tcpPort} ";

        private static void Validate(string host, string busId)
        {
            if (!IsValidHost(host)) throw new ArgumentException($"无效的主机：{host}");
            if (!Usbipd.IsValidBusId(busId)) throw new ArgumentException($"无效的 BUSID：{busId}");
        }

        /// <summary>
        /// 解析形如下列的输出块：
        ///   Port 01: device in use at High Speed(480Mbps)
        ///            ...
        ///              -> usbip://192.168.1.2:3240/1-3
        /// </summary>
        internal static IReadOnlyList<ImportedDevice> ParsePortOutput(string output)
        {
            var devices = new List<ImportedDevice>();
            int? port = null;
            string? hardwareId = null;
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var portMatch = PortLine.Match(line);
                if (portMatch.Success)
                {
                    port = int.Parse(portMatch.Groups[1].Value);
                    hardwareId = null;
                    continue;
                }

                var idMatch = HardwareIdLine.Match(line);
                if (idMatch.Success && port != null)
                {
                    hardwareId = idMatch.Groups[1].Value.ToLowerInvariant();
                    continue;
                }

                var location = LocationLine.Match(line);
                if (location.Success && port is int p)
                {
                    devices.Add(new ImportedDevice(p, location.Groups[1].Value.Trim('[', ']'), location.Groups[3].Value,
                        int.Parse(location.Groups[2].Value), hardwareId));
                    port = null;
                }
            }
            return devices;
        }
    }
}
