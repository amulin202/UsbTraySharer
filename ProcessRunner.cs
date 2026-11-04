using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    internal sealed class ProcessResult
    {
        public ProcessResult(int exitCode, string output, string error)
        {
            ExitCode = exitCode;
            Output = output;
            Error = error;
        }

        public int ExitCode { get; }
        public string Output { get; }
        public string Error { get; }

        /// <summary>首条非空错误信息（stderr 优先），用于提示用户。</summary>
        public string Message => FirstLine(Error) ?? FirstLine(Output) ?? $"退出码 {ExitCode}";

        public static string? FirstLine(string text) =>
            text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.Length > 0);
    }

    /// <summary>以隐藏窗口运行命令行工具并捕获输出；也负责提权运行。</summary>
    internal static class ProcessRunner
    {
        private const int ErrorCancelled = 1223; // 用户在 UAC 对话框中点了“否”
        private const char Bom = (char)0xFEFF;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

        public static ProcessResult Run(string exe, string arguments, TimeSpan timeout)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}。");

            // 同时异步读取两个管道，避免任一缓冲区写满导致死锁，也让超时真正生效
            var stdout = ReadAllAsync(process.StandardOutput.BaseStream);
            var stderr = ReadAllAsync(process.StandardError.BaseStream);

            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                throw new TimeoutException($"{Path.GetFileNameWithoutExtension(exe)} {arguments} 超时未返回。");
            }
            Task.WaitAll(stdout, stderr);

            return new ProcessResult(process.ExitCode, Decode(stdout.Result), Decode(stderr.Result));
        }

        /// <summary>经 UAC 提权运行，只能拿到退出码。用户取消提权时抛 OperationCanceledException。</summary>
        public static int RunElevated(string exe, string arguments, TimeSpan timeout, bool hidden = true)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            };

            Process? process;
            try
            {
                process = Process.Start(psi);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException("用户取消了提权。");
            }
            if (process is null) throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}。");

            using (process)
            {
                if (!process.WaitForExit((int)timeout.TotalMilliseconds))
                    throw new TimeoutException($"{Path.GetFileNameWithoutExtension(exe)} {arguments} 超时未返回。");
                return process.ExitCode;
            }
        }

        private static async Task<byte[]> ReadAllAsync(Stream stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer).ConfigureAwait(false);
            return buffer.ToArray();
        }

        /// <summary>优先按 UTF-8 解码；不是合法 UTF-8 时退回系统 OEM 代码页（如 936）。</summary>
        private static string Decode(byte[] bytes)
        {
            string text;
            try
            {
                text = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                text = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage).GetString(bytes);
            }
            return text.TrimStart(Bom);
        }
    }
}
