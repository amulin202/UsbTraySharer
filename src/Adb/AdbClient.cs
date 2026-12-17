using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>通过本机 Platform-Tools 配对和连接无线/远程 ADB。</summary>
    internal static class AdbClient
    {
        private const string ExeName = "adb.exe";
        private static readonly TimeSpan PairingTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan StateTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan StateRetryWindow = TimeSpan.FromSeconds(8);

        public static string? FindExecutable()
        {
            // 优先使用用户之前手动选定并持久化的 adb.exe 路径
            var saved = Settings.AdbExecutable;
            if (!string.IsNullOrEmpty(saved) && File.Exists(saved))
                return saved;

            foreach (var variable in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            {
                var found = FindIn(Environment.GetEnvironmentVariable(variable), "platform-tools");
                if (found != null) return found;
            }

            var defaultSdk = FindIn(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Android\Sdk\platform-tools");
            if (defaultSdk != null) return defaultSdk;

            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var directory in path.Split(Path.PathSeparator))
            {
                var found = FindIn(directory, "");
                if (found != null) return found;
            }
            return null;
        }

        private static string? FindIn(string? directory, string subdirectory)
        {
            directory = directory?.Trim().Trim('"');
            if (string.IsNullOrEmpty(directory) || !Path.IsPathRooted(directory)) return null;
            var executable = Path.Combine(directory, subdirectory, ExeName);
            return File.Exists(executable) ? executable : null;
        }

        public static IPEndPoint ParsePhoneEndpoint(string text)
        {
            text = text.Trim();
            var separator = text.LastIndexOf(':');
            if (separator <= 0 ||
                !IPAddress.TryParse(text.Substring(0, separator), out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork ||
                !text.StartsWith(address + ":", StringComparison.Ordinal) ||
                address.GetAddressBytes()[0] is 0 or >= 224 ||
                !int.TryParse(text.Substring(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
                port is < 1 or > 65535)
                throw new ArgumentException("请填写手机无线调试主页面显示的 IPv4 地址和端口，例如 192.168.1.23:38521。");

            return new IPEndPoint(address, port);
        }

        public static async Task ConnectPhoneAsync(string executable, IPEndPoint endpoint, int? pairingPort,
            string? pairingCode, IProgress<string> progress, CancellationToken cancellation = default)
        {
            if (pairingPort.HasValue || !string.IsNullOrEmpty(pairingCode))
            {
                if (!pairingPort.HasValue || pairingPort is < 1 or > 65535 || pairingCode == null ||
                    !IsPairingCode(pairingCode))
                    throw new ArgumentException("首次配对需要同时填写配对端口和 6 位配对码。");
                if (pairingPort == endpoint.Port)
                    throw new ArgumentException("请分别填写主页面的连接端口和弹窗中的配对端口。");

                progress.Report("正在与手机配对…");
                var pairingEndpoint = new IPEndPoint(endpoint.Address, pairingPort.Value).ToString();
                // 配对码走标准输入，命令参数里只写设备地址。
                var result = await ProcessRunner.RunAsync(executable, $"pair {pairingEndpoint}",
                    PairingTimeout, pairingCode, cancellation).ConfigureAwait(false);
                var expected = $"Successfully paired to {pairingEndpoint} ";
                if (result.ExitCode != 0 || result.Output.IndexOf(expected, StringComparison.Ordinal) < 0)
                    throw new InvalidOperationException("配对失败。请核对配对端口和 6 位配对码，并保持手机配对页面打开。");
            }

            await ConnectToEndpointAsync(executable, endpoint.ToString(), progress,
                "请确认电脑能访问手机，并核对无线调试主页面的地址和端口。", cancellation).ConfigureAwait(false);
        }

        public static Task ConnectAsync(string executable, int connectionPort, IProgress<string> progress,
            CancellationToken cancellation = default) =>
            ConnectToEndpointAsync(executable, new IPEndPoint(IPAddress.Loopback, connectionPort).ToString(),
                progress, "请确认现场电脑上的手机仍在线。", cancellation);

        private static bool IsPairingCode(string code) =>
            code.Length == 6 && Array.TrueForAll(code.ToCharArray(), digit => digit is >= '0' and <= '9');

        private static async Task ConnectToEndpointAsync(string executable, string endpoint,
            IProgress<string> progress, string help, CancellationToken cancellation)
        {
            progress.Report("正在连接手机…");
            var connected = await ProcessRunner.RunAsync(executable, $"connect {endpoint}", ConnectTimeout,
                cancellation: cancellation).ConfigureAwait(false);
            if (connected.ExitCode != 0)
                throw new InvalidOperationException($"连接失败。{connected.Message}");

            var elapsed = Stopwatch.StartNew();
            do
            {
                cancellation.ThrowIfCancellationRequested();
                var state = await ProcessRunner.RunAsync(executable, $"-s {endpoint} get-state", StateTimeout,
                    cancellation: cancellation).ConfigureAwait(false);
                if (state.ExitCode == 0 && state.Output.Trim() == "device") return;
                await Task.Delay(300, cancellation).ConfigureAwait(false);
            }
            while (elapsed.Elapsed < StateRetryWindow);

            throw new InvalidOperationException(
                $"{connected.Message}。手机未进入可调试状态。{help}");
        }
    }
}
