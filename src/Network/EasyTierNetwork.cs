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
using System.Threading;
using System.Threading.Tasks;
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
    /// 通过公共或自定义节点打洞/中转，与同一配对码的电脑组成加密虚拟网络。
    ///  - 共享端：把专用回环地址 127.77.0.1（usbipd 监听 0.0.0.0，可达）映射为本机唯一的 10.251.x.y；
    ///    只监听 127.0.0.1 的本机服务不会暴露。
    ///  - 使用端：经本地 SOCKS5 入口访问对端的 10.251.x.y:3240。
    /// </summary>
    internal sealed class EasyTierNetwork : IDisposable
    {
        public const string HostnamePrefix = "U-Share-";
        internal static readonly IPAddress ExportedLoopback = IPAddress.Parse("127.77.0.1");

        /// <summary>社区公共节点，可在主面板“跨网络”或 HKCU\Software\UsbTraySharer\TunnelPeers 覆盖。</summary>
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
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly TimeSpan PeersCacheTtl = TimeSpan.FromSeconds(3);

        private readonly object _gate = new object();
        private readonly JobObject _job = new JobObject();
        private Process? _process;
        private string? _cliPath;
        private int _rpcPort;
        private bool _stoppingIntentionally;
        private (IReadOnlyList<TunnelPeer> Peers, int Relays)? _cachedPeers;
        private DateTime _cachedPeersAtUtc = DateTime.MinValue;

        public IPEndPoint? Socks { get; private set; }
        public bool IsRunning
        {
            get
            {
                lock (_gate)
                {
                    try { return _process is { HasExited: false }; }
                    catch (InvalidOperationException) { return false; }
                }
            }
        }

        /// <summary>EasyTier 进程非预期退出时触发（参数为退出码）。</summary>
        public event Action<int>? UnexpectedExit;

        public static bool IsValidRelay(string? relay) => !string.IsNullOrWhiteSpace(relay) && RelayPattern.IsMatch(relay!.Trim());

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

        public static string LogDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "UsbTraySharer", "easytier-log");

        public Task StartAsync(string pairingCode, IEnumerable<string> relays) =>
            Task.Run(() => Start(pairingCode, relays));

        public Task StopAsync() => Task.Run(Stop);

        public void Start(string pairingCode, IEnumerable<string> relays)
        {
            Stop();

            var folder = $"easytier/{ArchitectureFolder}";
            var core = PackageVerifier.Verify($"{folder}/easytier-core.exe");
            var cliPath = PackageVerifier.Verify($"{folder}/easytier-cli.exe");
            // 兼容官方含 Packet.dll 构建以及未来裁剪无 Npcap 构建
            if (PackageVerifier.HasManifestEntry($"{folder}/Packet.dll"))
                PackageVerifier.Verify($"{folder}/Packet.dll");

            var peers = relays.Select(r => r.Trim()).Where(IsValidRelay).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (peers.Count == 0) throw new InvalidOperationException("没有可用的公共/中继节点地址。");

            var ports = GetFreeTcpPorts(2);
            var socksPort = ports[0];
            var rpcPort = ports[1];
            var logDir = LogDirectory;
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
                "-r", $"127.0.0.1:{rpcPort}",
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

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Exited += (_, _) => OnProcessExited(process);
            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("无法启动 EasyTier。");
            }

            try
            {
                _job.Assign(process);
            }
            catch (Exception ex)
            {
                AppLog.Warn("EasyTier", "绑定 JobObject 失败（进程仍继续运行）", ex);
            }

            lock (_gate)
            {
                _stoppingIntentionally = false;
                _process = process;
                _cliPath = cliPath;
                _rpcPort = rpcPort;
                _cachedPeers = null;
                _cachedPeersAtUtc = DateTime.MinValue;
                Socks = new IPEndPoint(IPAddress.Loopback, socksPort);
            }
            AppLog.Info("EasyTier", $"EasyTier 已启动 (PID={process.Id}, SOCKS5={socksPort}, RPC={rpcPort}, Relays={peers.Count})");
        }

        private void OnProcessExited(Process process)
        {
            int exitCode = -1;
            try { exitCode = process.ExitCode; } catch { }

            bool unexpected;
            lock (_gate)
            {
                unexpected = !_stoppingIntentionally && ReferenceEquals(_process, process);
                if (unexpected)
                {
                    Socks = null;
                    _cachedPeers = null;
                }
            }

            if (unexpected)
            {
                AppLog.Error("EasyTier", $"EasyTier 进程意外退出，退出码 {exitCode}");
                UnexpectedExit?.Invoke(exitCode);
            }
        }

        public void Stop()
        {
            Process? process;
            lock (_gate)
            {
                _stoppingIntentionally = true;
                Socks = null;
                _cachedPeers = null;
                _cachedPeersAtUtc = DateTime.MinValue;
                process = _process;
                _process = null;
            }
            if (process == null) return;

            try
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit(3000);
            }
            catch (Exception) { }
            process.Dispose();
            AppLog.Info("EasyTier", "EasyTier 已停止");
        }

        public void Dispose()
        {
            Stop();
            _job.Dispose();
        }

        /// <summary>
        /// 同一网络中运行 U-Share 的其他电脑。返回 (对端列表, 已连上的节点数)。
        /// 来自 `easytier-cli -o json route`：hostname 以 U-Share- 开头且导出了 10.251.0.0/16 地址。
        /// </summary>
        public (IReadOnlyList<TunnelPeer> Peers, int Relays) GetPeers() =>
            GetPeersAsync().GetAwaiter().GetResult();

        public async Task<(IReadOnlyList<TunnelPeer> Peers, int Relays)> GetPeersAsync(
            CancellationToken cancellation = default, bool forceRefresh = false)
        {
            string? cliPath;
            int rpcPort;
            lock (_gate)
            {
                if (!IsRunning || _cliPath == null)
                    throw new InvalidOperationException("跨网络连接未运行。");
                if (!forceRefresh && _cachedPeers.HasValue && DateTime.UtcNow - _cachedPeersAtUtc < PeersCacheTtl)
                    return _cachedPeers.Value;
                cliPath = _cliPath;
                rpcPort = _rpcPort;
            }

            var result = await ProcessRunner.RunAsync(cliPath!, $"-p 127.0.0.1:{rpcPort} -o json route",
                TimeSpan.FromSeconds(10), cancellation: cancellation).ConfigureAwait(false);
            if (result.ExitCode != 0) throw new InvalidOperationException($"读取跨网络对端失败：{result.Message}");

            var parsed = ParseRoutes(result.Output);
            lock (_gate)
            {
                if (_rpcPort == rpcPort && IsRunning)
                {
                    _cachedPeers = parsed;
                    _cachedPeersAtUtc = DateTime.UtcNow;
                }
            }
            return parsed;
        }

        private static (IReadOnlyList<TunnelPeer> Peers, int Relays) ParseRoutes(string json)
        {
            var peers = new List<TunnelPeer>();
            var relays = 0;
            if (new JavaScriptSerializer().DeserializeObject(json) is not IEnumerable routes) return (peers, 0);

            var self = GetMappedAddress();
            var selfHostname = HostnamePrefix + SanitizeHostname(Environment.MachineName);
            foreach (var item in routes)
            {
                if (item is not IDictionary<string, object> route) continue;
                var hostname = route.TryGetValue("hostname", out var h) ? h as string ?? "" : "";

                if (hostname.StartsWith("PublicServer", StringComparison.OrdinalIgnoreCase))
                {
                    relays++;
                    continue;
                }

                if (!hostname.StartsWith(HostnamePrefix, StringComparison.Ordinal))
                {
                    // 自定义中继节点通常不以 PublicServer 开头：只要路由表里出现非本机的其他节点即视为已连通中继
                    if (!string.IsNullOrWhiteSpace(hostname) &&
                        !string.Equals(hostname, selfHostname, StringComparison.OrdinalIgnoreCase))
                    {
                        relays++;
                    }
                    continue;
                }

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

        /// <summary>同时持有全部临时监听器，确保分配的多个本地端口互不冲突。</summary>
        private static int[] GetFreeTcpPorts(int count)
        {
            var listeners = new List<TcpListener>(count);
            var ports = new int[count];
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    listeners.Add(listener);
                    ports[i] = ((IPEndPoint)listener.LocalEndpoint).Port;
                }
                return ports;
            }
            finally
            {
                foreach (var listener in listeners)
                {
                    try { listener.Stop(); } catch { }
                }
            }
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
                if (_handle == IntPtr.Zero) return;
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

            public void Assign(Process process)
            {
                if (_handle != IntPtr.Zero)
                    AssignProcessToJobObject(_handle, process.Handle);
            }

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
