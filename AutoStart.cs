using System;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>
    /// 当前用户开机启动（HKCU\...\Run）。程序以 asInvoker 运行，所以 Run 键可以正常拉起；
    /// 若清单改为 requireAdministrator，Windows 会在登录时静默跳过该项。
    /// </summary>
    internal static class AutoStart
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "UsbTraySharer";

        private static string CommandLine => $"\"{Application.ExecutablePath}\"";

        /// <summary>开机启动项存在且指向当前 exe。</summary>
        public static bool IsEnabled() =>
            string.Equals(ReadValue(), CommandLine, StringComparison.OrdinalIgnoreCase);

        public static void SetEnabled(bool enable)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enable)
                key.SetValue(ValueName, CommandLine, RegistryValueKind.String);
            else
                key.DeleteValue(ValueName, throwOnMissingValue: false);
        }

        /// <summary>exe 被移动后，旧启动项指向的文件已不存在时，改写为当前路径。</summary>
        public static void RepairIfStale()
        {
            var value = ReadValue();
            if (string.IsNullOrEmpty(value) || IsEnabled()) return;

            var oldPath = value!.Trim().Trim('"');
            if (!File.Exists(oldPath))
                SetEnabled(true);
        }

        private static string? ReadValue()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(ValueName) as string;
        }
    }
}
