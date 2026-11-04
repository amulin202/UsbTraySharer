using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>用户选定的目标设备（VID:PID），存于 HKCU\Software\UsbTraySharer，不写配置文件。</summary>
    internal static class Settings
    {
        private const string KeyPath = @"Software\UsbTraySharer";
        private const string TargetValue = "TargetHardwareId";

        private const string HostsValue = "RemoteHosts";

        /// <summary>已发现或手动添加的共享电脑（IP 或主机名），用于“使用远程设备”。</summary>
        public static IReadOnlyList<string> RemoteHosts
        {
            get
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
                return (key?.GetValue(HostsValue) as string[] ?? Array.Empty<string>())
                    .Where(UsbipClient.IsValidHost)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            set
            {
                using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
                key.SetValue(HostsValue,
                    value.Where(UsbipClient.IsValidHost).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    RegistryValueKind.MultiString);
            }
        }

        // ---------------------------------------------------------------- 跨网络连接

        /// <summary>配对码（12 位，不含分隔符）；null 表示未设置。</summary>
        public static string? PairingCode
        {
            get => EasyTierNetwork.NormalizePairingCode(Read("PairingCode"));
            set => Write("PairingCode", value);
        }

        public static bool TunnelEnabled
        {
            get => Read("TunnelEnabled") == "1";
            set => Write("TunnelEnabled", value ? "1" : null);
        }

        /// <summary>公共节点列表；未配置时使用内置默认值。</summary>
        public static IReadOnlyList<string> TunnelPeers
        {
            get
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
                var custom = key?.GetValue("TunnelPeers") as string[];
                return custom is { Length: > 0 } ? custom : EasyTierNetwork.DefaultRelays;
            }
        }

        private static string? Read(string name)
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
            return key?.GetValue(name) as string;
        }

        private static void Write(string name, string? value)
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            if (value is null) key.DeleteValue(name, throwOnMissingValue: false);
            else key.SetValue(name, value, RegistryValueKind.String);
        }

        public static void AddRemoteHosts(IEnumerable<string> hosts) =>
            RemoteHosts = RemoteHosts.Concat(hosts).ToList();

        public static void RemoveRemoteHost(string host) =>
            RemoteHosts = RemoteHosts.Where(h => !string.Equals(h, host, StringComparison.OrdinalIgnoreCase)).ToList();

        // ---------------------------------------------------------------- 远程设备型号

        private const string DeviceNamesKey = KeyPath + @"\DeviceNames";

        /// <summary>
        /// 按序列号记住远程设备的型号（共享端公布的，或 attach 后本机读到的），
        /// 这样即使对端是旧版本，连接过一次后也能在连接前显示型号。
        /// </summary>
        public static string? GetDeviceName(string? serial)
        {
            if (string.IsNullOrEmpty(serial)) return null;
            using var key = Registry.CurrentUser.OpenSubKey(DeviceNamesKey, writable: false);
            return key?.GetValue(serial) as string;
        }

        public static void RememberDeviceName(string? serial, string? name)
        {
            if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(name) || GetDeviceName(serial) == name) return;
            using var key = Registry.CurrentUser.CreateSubKey(DeviceNamesKey);
            key.SetValue(serial, name, RegistryValueKind.String);
        }

        /// <summary>null 表示自动选择第一台识别为手机的设备。</summary>
        public static string? TargetHardwareId
        {
            get
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
                var value = key?.GetValue(TargetValue) as string;
                return Usbipd.IsValidHardwareId(value) ? value!.ToLowerInvariant() : null;
            }
            set
            {
                if (value is null)
                {
                    using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
                    key?.DeleteValue(TargetValue, throwOnMissingValue: false);
                }
                else
                {
                    using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
                    key.SetValue(TargetValue, value.ToLowerInvariant(), RegistryValueKind.String);
                }
            }
        }
    }
}
