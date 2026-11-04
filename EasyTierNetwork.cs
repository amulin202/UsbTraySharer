using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>跨网络的一台对端电脑（同一配对码、运行 U-Share）。</summary>
    internal sealed class TunnelPeer
    {
        public TunnelPeer(string machineName, IPAddress mappedAddress, string? latency)
        {
            MachineName = machineName;
            MappedAddress = mappedAddress;
            Latency = latency;
        }

        public string MachineName { get; }

        /// <summary>对端 usbipd 在虚拟网络中的地址（10.251.x.y，经 SOCKS5 访问）。</summary>
        public IPAddress MappedAddress { get; }

        public string? Latency { get; }
    }

    /// <summary>
    /// 跨网络连接：以 --no-tun 模式运行随程序分发的 EasyTier（无需驱动、无需管理员权限），
    /// 通过社区公共节点打洞/中转，与同一配对码的电脑组成加密虚拟网络。
    ///  - 共享端：把专用回环地址 127.77.0.1（usbipd 监听 0.0.0.0，可达）映射为本机唯一的 10.251.x.y；
    ///    只监听 127.0.0.1 的本机服务不会暴露。
    ///  - 使用端：经本地 SOCKS5 入口访问对端的 10.251.x.y:3240。
    /// </summary>
    internal sealed class EasyTierNetwork : IDisposable
    {
        public const string HostnamePrefix = "U-Share-";
        private const string ExportedLoopback = "127.77.0.1";

        /// <summary>社区公共节点（2026-10 实测可用），可在 HKCU\Software\UsbTraySharer\TunnelPeers 覆盖。</summary>
        public static readonly string[] DefaultRelays =
        {
            "tcp://183.230.36.171:11010",
            "tcp://easytier.weiai.org.cn:11010",
            "tcp://225284.xyz:11010",
            "tcp://8.148.29.206:11010",
            "tcp://39.108.52.138:11010",
            "tcp://et-hk.clickor.click:11010",
        };

        private static readonly char[] CodeAlphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ".ToCharArray();
        private static readonly Regex RelayPattern = new Regex(@"^(tcp|udp|ws|wss|quic)://[A-Za-z0-9.\-\[\]:]+:\d{1,5}/?$",
            RegexOptions.CultureInvariant);

        private readonly JobObject _job = new JobObject();
        private Process? _process;
        private string? _cliPath;
        private int _rpcPort;

        public IPEndPoint? Socks { get; private set; }
        public bool IsRunning => _process is { HasExited: false };

        // ------------------------------------------------------------ 配对码

        /// <summary>12 位、约 59 bit 熵，分 3 组显示：XXXX-XXXX-XXXX。</summary>
        public static string GeneratePairingCode()
        {
            var bytes = new byte[12];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var chars = bytes.Select(b => CodeAlphabet[b % CodeAlphabet.Length]).ToArray();
            return FormatPairingCode(new string(chars));
        }

        /// <summary>去掉分隔符、转大写；不合法返回 null。</summary>
        public static string? NormalizePairingCode(string? input)
        {
            if (input == null) return null;
            var code = new string(input.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
            return code.Length == 12 && code.All(c => CodeAlphabet.Contains(c)) ? code : null;
        }

        public static string FormatPairingCode(string code) =>
            $"{code.Substring(0, 4)}-{code.Substring(4, 4)}-{code.Substring(8, 4)}";

        private static string Derive(string purpose, string code)
        {
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes($"U-Share/{purpose}/{code}"));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>本机在虚拟网络中的 usbipd 地址：由 MachineGuid 派生的 10.251.x.y（y 避开 0/255）。</summary>
        public static IPAddress GetMappedAddress()
        {
            string? id = null;
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                id = key?.GetValue("MachineGuid") as string;
            }
            catch (Exception) { }

            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(id ?? Environment.MachineName));
            return new IPAddress(new byte[] { 10, 251, hash[0], (byte)(1 + hash[1] % 254) });
        }

        // ------------------------------------------------------------ 进程

        public static string ArchitectureFolder =>
            RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

        public void Start(string pairingCode, IEnumerable<string> relays)
        {
            Stop();

            var folder = $"easytier/{ArchitectureFolder}";
            var core = PackageVerifier.Verify($"{folder}/easytier-core.exe");
            _cliPath = PackageVerifier.Verify($"{folder}/easytier-cli.exe");
            PackageVerifier.Verify($"{folder}/Packet.dll");

            var peers = relays.Where(r => RelayPattern.IsMatch(r)).Distinct().ToList();
            if (peers.Count == 0) throw new InvalidOperationException("没有可用的公共节点地址。");

            var socksPort = GetFreeTcpPort();
            _rpcPort = GetFreeTcpPort();
            var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UsbTraySharer", "easytier-log");
            Directory.CreateDirectory(logDir);

            var args = new List<string>
            {
                "--no-tun", "--no-listener", "--private-mode", "true", "-d",
                "--network-name", "ushare-" + Derive("name", pairingCode).Substring(0, 24),
                "--network-secret", Derive("secret", pairingCode),
                "--hostname", HostnamePrefix + SanitizeHostname(Environment.MachineName),
                "--instance-name", "ushare",
                "-n", $"{ExportedLoopback}/32->{GetMappedAddress()}/32",
                "--socks5", socksPort.ToString(),
                "-r", $"127.0.0.1:{_rpcPort}",
                "--console-log-level", "off",
                "--file-log-level", "warn",
                "--file-log-dir", logDir,
            };
            foreach (var peer in peers)
            {
                args.Add("-p");
                args.Add(peer);
            }

            var psi = new ProcessStartInfo(core, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(core)!,
            };
            _process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 EasyTier。");
            _job.Assign(_process);
            Socks = new IPEndPoint(IPAddress.Loopback, socksPort);
        }

        public void Stop()
        {
            Socks = null;
            if (_process == null) return;
            try
            {
                if (!_process.HasExited) _process.Kill();
                _process.WaitForExit(3000);
            }
            catch (InvalidOperationException) { }
            _process.Dispose();
            _process = null;
        }

        public void Dispose()
        {
            Stop();
            _job.Dispose();
        }

        /// <summary>
        /// 同一网络中运行 U-Share 的其他电脑。返回 (对端列表, 已连上的公共节点数)。
        /// 来自 `easytier-cli -o json route`：hostname 以 U-Share- 开头且导出了 10.251.0.0/16 地址。
        /// </summary>
        public (IReadOnlyList<TunnelPeer> Peers, int Relays) GetPeers()
        {
            if (!IsRunning || _cliPath == null) throw new InvalidOperationException("跨网络连接未运行。");

            var result = ProcessRunner.Run(_cliPath, $"-p 127.0.0.1:{_rpcPort} -o json route", TimeSpan.FromSeconds(10));
            if (result.ExitCode != 0) throw new InvalidOperationException($"读取跨网络对端失败：{result.Message}");

            var peers = new List<TunnelPeer>();
            var relays = 0;
            if (new JavaScriptSerializer().DeserializeObject(result.Output) is not IEnumerable routes) return (peers, 0);

            var self = GetMappedAddress();
            foreach (var item in routes)
            {
                if (item is not IDictionary<string, object> route) continue;
                var hostname = route.TryGetValue("hostname", out var h) ? h as string ?? "" : "";
                if (hostname.StartsWith("PublicServer", StringComparison.OrdinalIgnoreCase)) relays++;
                if (!hostname.StartsWith(HostnamePrefix, StringComparison.Ordinal)) continue;

                var cidrs = route.TryGetValue("proxy_cidrs", out var c) ? c as string ?? "" : "";
                var mapped = cidrs.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Split('/')[0])
                    .Select(x => IPAddress.TryParse(x, out var ip) ? ip : null)
                    .FirstOrDefault(ip => ip != null && ip.GetAddressBytes()[0] == 10 && ip.GetAddressBytes()[1] == 251);
                if (mapped == null || mapped.Equals(self)) continue;

                var latency = route.TryGetValue("path_latency", out var l) ? Convert.ToString(l) : null;
                peers.Add(new TunnelPeer(hostname.Substring(HostnamePrefix.Length), mapped, latency));
            }
            return (peers.OrderBy(p => p.MachineName, StringComparer.CurrentCulture).ToList(), relays);
        }

        private static string SanitizeHostname(string name) =>
            Regex.Replace(name, "[^A-Za-z0-9\\-]", "-");

        private static string Quote(string arg) =>
            arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

        private static int GetFreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        /// <summary>作业对象：托盘进程退出（包括崩溃）时系统自动结束 EasyTier，避免残留。</summary>
        private sealed class JobObject : IDisposable
        {
            private const int JobObjectExtendedLimitInformation = 9;
            private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
            private IntPtr _handle;

            public JobObject()
            {
                _handle = CreateJobObject(IntPtr.Zero, null);
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                var length = Marshal.SizeOf(info);
                var pointer = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, pointer, false);
                    SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, pointer, (uint)length);
                }
                finally
                {
                    Marshal.FreeHGlobal(pointer);
                }
            }

            public void Assign(Process process) => AssignProcessToJobObject(_handle, process.Handle);

            public void Dispose()
            {
                if (_handle == IntPtr.Zero) return;
                CloseHandle(_handle);
                _handle = IntPtr.Zero;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize;
                public UIntPtr MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IO_COUNTERS
            {
                public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
                public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public UIntPtr ProcessMemoryLimit;
                public UIntPtr JobMemoryLimit;
                public UIntPtr PeakProcessMemoryUsed;
                public UIntPtr PeakJobMemoryUsed;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
            private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

            [DllImport("kernel32.dll")]
            private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

            [DllImport("kernel32.dll")]
            private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

            [DllImport("kernel32.dll")]
            private static extern bool CloseHandle(IntPtr handle);
        }
    }
}
