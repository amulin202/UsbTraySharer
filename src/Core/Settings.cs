using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>应用配置，存于 HKCU\Software\UsbTraySharer，不写本地配置文件。</summary>
    internal static class Settings
    {
        private const string KeyPath = @"Software\UsbTraySharer";
        private const string TargetValue = "TargetHardwareId";
        private const string TargetKeyValue = "TargetDeviceKey";
        private const string HostsValue = "RemoteHosts";
        private const string TunnelPeersValue = "TunnelPeers";
        private const string AdbExecutableValue = "AdbExecutable";
        private const string DeviceNamesKey = KeyPath + @"\DeviceNames";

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

        /// <summary>是否配置了自定义公共/中继节点。</summary>
        public static bool HasCustomTunnelPeers
        {
            get
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
                return key?.GetValue(TunnelPeersValue) is string[] { Length: > 0 };
            }
        }

        /// <summary>公共/中继节点列表；未配置时使用内置默认值。</summary>
        public static IReadOnlyList<string> TunnelPeers
        {
            get
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: false);
                var custom = key?.GetValue(TunnelPeersValue) as string[];
                return custom is { Length: > 0 } ? custom : EasyTierNetwork.DefaultRelays;
            }
            set
            {
                var cleaned = value
                    .Select(v => v.Trim())
                    .Where(EasyTierNetwork.IsValidRelay)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
                if (cleaned.Length == 0)
                    key.DeleteValue(TunnelPeersValue, throwOnMissingValue: false);
                else
                    key.SetValue(TunnelPeersValue, cleaned, RegistryValueKind.MultiString);
            }
        }

        public static void ResetTunnelPeers()
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
            key?.DeleteValue(TunnelPeersValue, throwOnMissingValue: false);
        }

        /// <summary>用户手动指定的 adb.exe 路径，避免每次重启窗口重新选择。</summary>
        public static string? AdbExecutable
        {
            get
            {
                var value = Read(AdbExecutableValue);
                return !string.IsNullOrWhiteSpace(value) ? value : null;
            }
            set => Write(AdbExecutableValue, string.IsNullOrWhiteSpace(value) ? null : value!.Trim());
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

        /// <summary>按序列号或 InstanceId 精确定位首选设备（区分多台同 VID:PID 手机）。</summary>
        public static string? TargetDeviceKey
        {
            get
            {
                var value = Read(TargetKeyValue);
                return string.IsNullOrWhiteSpace(value) ? null : value;
            }
            set => Write(TargetKeyValue, string.IsNullOrWhiteSpace(value) ? null : value);
        }

        /// <summary>兼容旧版 VID:PID 目标选择；null 表示自动选择第一台识别为手机的设备。</summary>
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
