using System;
using System.IO;
using System.Text;

namespace UsbTraySharer
{
    /// <summary>轻量滚动文件日志，位于 %LOCALAPPDATA%\UsbTraySharer\app.log，用于排障与记录未捕获异常。</summary>
    internal static class AppLog
    {
        private const long MaxBytes = 2 * 1024 * 1024;
        private static readonly object Gate = new object();

        public static string LogDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UsbTraySharer");

        public static string LogFilePath => Path.Combine(LogDirectory, "app.log");

        public static void Info(string category, string message) => Write("INFO", category, message, null);

        public static void Warn(string category, string message, Exception? ex = null) => Write("WARN", category, message, ex);

        public static void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

        private static void Write(string level, string category, string message, Exception? ex)
        {
            try
            {
                var line = new StringBuilder(160)
                    .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                    .Append(" [").Append(level).Append("] [").Append(category).Append("] ")
                    .Append(message);
                if (ex != null)
                {
                    line.AppendLine();
                    line.Append(ex);
                }
                line.AppendLine();

                lock (Gate)
                {
                    Directory.CreateDirectory(LogDirectory);
                    RotateIfNeeded();
                    File.AppendAllText(LogFilePath, line.ToString(), new UTF8Encoding(false));
                }
            }
            catch
            {
                // 日志写入失败不应影响主流程。
            }
        }

        private static void RotateIfNeeded()
        {
            if (!File.Exists(LogFilePath)) return;
            var info = new FileInfo(LogFilePath);
            if (info.Length < MaxBytes) return;

            var backup = LogFilePath + ".1";
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(LogFilePath, backup);
        }
    }
}
