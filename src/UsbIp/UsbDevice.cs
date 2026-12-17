using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace UsbTraySharer
{
    /// <summary>`usbipd state` 中的一台设备。</summary>
    internal sealed class UsbDevice
    {
        private static readonly Regex VidPidPattern = new Regex(
            @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>常见手机厂商与移动芯片平台 USB VID（小写）。识别不依赖设备描述文字。</summary>
        private static readonly Dictionary<string, string> PhoneVendors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["18d1"] = "Android", // Google VID，多数安卓手机（含小米/Pixel）在 ADB 模式下使用
            ["04e8"] = "Samsung",
            ["2717"] = "Xiaomi",
            ["12d1"] = "Huawei",
            ["339b"] = "Honor",
            ["2a70"] = "OnePlus",
            ["22d9"] = "OPPO/realme",
            ["2d95"] = "vivo/iQOO",
            ["2a45"] = "Meizu",
            ["19d2"] = "ZTE/Nubia",
            ["17ef"] = "Lenovo",
            ["22b8"] = "Motorola",
            ["0fce"] = "Sony",
            ["1004"] = "LG",
            ["0bb4"] = "HTC",
            ["05ac"] = "Apple",
            ["2970"] = "Nothing",
            ["0b05"] = "ASUS",
            ["2b4c"] = "BlackShark",
            ["29a9"] = "Smartisan",
            ["05c6"] = "Qualcomm",
            ["0e8d"] = "MediaTek",
            ["1782"] = "Unisoc",
        };

        public UsbDevice(string instanceId, string description, string? busId,
            string? persistedGuid, bool isForced, string? clientIpAddress)
        {
            InstanceId = instanceId;
            Description = description;
            BusId = busId;
            PersistedGuid = persistedGuid;
            IsForced = isForced;
            ClientIpAddress = clientIpAddress;

            var match = VidPidPattern.Match(instanceId);
            if (match.Success)
                HardwareId = $"{match.Groups[1].Value}:{match.Groups[2].Value}".ToLowerInvariant();
            Serial = ParseSerial(instanceId);
        }

        public string InstanceId { get; }
        public string Description { get; }

        /// <summary>当前物理端口；未连接时为 null。</summary>
        public string? BusId { get; }

        /// <summary>usbipd 持久化共享记录；非 null 即已共享（bind）。</summary>
        public string? PersistedGuid { get; }

        public bool IsForced { get; }

        /// <summary>已连接（attach）的远端客户端地址。</summary>
        public string? ClientIpAddress { get; }

        /// <summary>VID:PID（小写），用作跨端口的型号级标识。</summary>
        public string? HardwareId { get; }

        /// <summary>设备序列号（如 ADB 序列号）；没有序列号的设备为 null。</summary>
        public string? Serial { get; }

        /// <summary>精确区分多台同 VID:PID 设备的唯一键（序列号优先，否则回退 InstanceId）。</summary>
        public string UniqueKey => !string.IsNullOrEmpty(Serial) ? $"serial:{Serial}" : $"inst:{InstanceId}";

        public bool IsConnected => BusId != null;
        public bool IsBound => PersistedGuid != null;
        public bool IsAttached => ClientIpAddress != null;

        public string? VendorName => GetPhoneVendor(HardwareId);

        public static string? GetPhoneVendor(string? hardwareId) =>
            hardwareId != null && hardwareId.Length >= 4 &&
            PhoneVendors.TryGetValue(hardwareId.Substring(0, 4), out var name) ? name : null;

        public bool IsLikelyPhone => VendorName != null;

        /// <summary>
        /// InstanceId 末段（USB\VID_xxxx&amp;PID_xxxx\末段）。设备没有序列号时 Windows 生成形如 “5&amp;19720985&amp;0&amp;4” 的端口标识，不算序列号。
        /// usbipd-win 在 USB/IP 设备列表的 path 字段里填的也是 InstanceId。
        /// </summary>
        public static string? ParseSerial(string? instanceId)
        {
            if (instanceId == null || !VidPidPattern.IsMatch(instanceId)) return null;
            var last = instanceId.Substring(instanceId.LastIndexOf('\\') + 1).Trim();
            return last.Length == 0 || last.IndexOf('&') >= 0 || last.Length > 64 ? null : last;
        }
    }
}
