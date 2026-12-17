using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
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

    /// <summary>
    /// 以隐藏窗口运行命令行工具并捕获输出；也负责提权运行。
    /// 提供全异步等待与有界管道排空，避免阻塞线程池或因孙进程继承管道句柄而永久挂死。
    /// </summary>
    internal static class ProcessRunner
    {
        private const int ErrorCancelled = 1223; // 用户在 UAC 对话框中点了“否”
        private const char Bom = (char)0xFEFF;
        private static readonly TimeSpan PipeDrainTimeout = TimeSpan.FromSeconds(2);
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

        public static ProcessResult Run(string exe, string arguments, TimeSpan timeout, string? input = null) =>
            RunAsync(exe, arguments, timeout, input).GetAwaiter().GetResult();

        public static async Task<ProcessResult> RunAsync(string exe, string arguments, TimeSpan timeout,
            string? input = null, CancellationToken cancellation = default)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input != null,
            };

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult(true);

            if (!process.Start())
                throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}。");

            // 同时异步读取两个管道，避免任一缓冲区写满导致死锁
            var stdout = ReadAllAsync(process.StandardOutput.BaseStream);
            var stderr = ReadAllAsync(process.StandardError.BaseStream);

            if (input != null)
            {
                try
                {
                    using var stdin = process.StandardInput;
                    await stdin.WriteLineAsync(input).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // 工具提前退出时继续读取退出码和错误信息。
                }
            }

            if (process.HasExited) exited.TrySetResult(true);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);

            var delayTask = Task.Delay(Timeout.Infinite, linked.Token);
            var finished = await Task.WhenAny(exited.Task, delayTask).ConfigureAwait(false);
            if (finished != exited.Task)
            {
                TryKill(process);
                ObserveFault(stdout);
                ObserveFault(stderr);
                if (cancellation.IsCancellationRequested)
                    throw new OperationCanceledException("操作已取消。", cancellation);
                throw new TimeoutException($"{Path.GetFileNameWithoutExtension(exe)} {arguments} 超时未返回。");
            }

            // 进程退出后给管道排空加有界超时，避免孙进程继承句柄导致永久挂起
            var bothPipes = Task.WhenAll(stdout, stderr);
            using var drainCts = new CancellationTokenSource(PipeDrainTimeout);
            var drainWinner = await Task.WhenAny(bothPipes, Task.Delay(Timeout.Infinite, drainCts.Token)).ConfigureAwait(false);
            if (drainWinner == bothPipes)
            {
                drainCts.Cancel();
                return new ProcessResult(process.ExitCode, Decode(stdout.Result), Decode(stderr.Result));
            }

            ObserveFault(stdout);
            ObserveFault(stderr);
            var outBytes = stdout.Status == TaskStatus.RanToCompletion ? stdout.Result : Array.Empty<byte>();
            var errBytes = stderr.Status == TaskStatus.RanToCompletion ? stderr.Result : Array.Empty<byte>();
            return new ProcessResult(process.ExitCode, Decode(outBytes), Decode(errBytes));
        }

        /// <summary>经 UAC 提权运行，只能拿到退出码。用户取消提权时抛 OperationCanceledException。</summary>
        public static int RunElevated(string exe, string arguments, TimeSpan timeout, bool hidden = true) =>
            RunElevatedAsync(exe, arguments, timeout, hidden).GetAwaiter().GetResult();

        public static async Task<int> RunElevatedAsync(string exe, string arguments, TimeSpan timeout,
            bool hidden = true, CancellationToken cancellation = default)
        {
            var psi = new ProcessStartInfo(exe, arguments)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
            };

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult(true);

            try
            {
                if (!process.Start())
                    throw new InvalidOperationException($"无法启动 {Path.GetFileName(exe)}。");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                throw new OperationCanceledException("用户取消了提权。");
            }

            if (process.HasExited) exited.TrySetResult(true);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            linked.CancelAfter(timeout);
            var finished = await Task.WhenAny(exited.Task, Task.Delay(Timeout.Infinite, linked.Token)).ConfigureAwait(false);
            if (finished != exited.Task)
            {
                if (cancellation.IsCancellationRequested)
                    throw new OperationCanceledException("操作已取消。", cancellation);
                throw new TimeoutException($"{Path.GetFileNameWithoutExtension(exe)} {arguments} 超时未返回。");
            }
            return process.ExitCode;
        }

        private static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (Exception)
            {
                // 进程可能已退出或无权限结束
            }
        }

        private static void ObserveFault(Task task) =>
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        private static async Task<byte[]> ReadAllAsync(Stream stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer).ConfigureAwait(false);
            return buffer.ToArray();
        }

        /// <summary>优先按 UTF-8 解码；不是合法 UTF-8 时退回系统 OEM 代码页（如 936）。</summary>
        private static string Decode(byte[] bytes)
        {
            if (bytes.Length == 0) return "";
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
