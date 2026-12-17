using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace UsbTraySharer
{
    /// <summary>
    /// 已导入（attach）的远程设备在本机枚举后才有型号和序列号（如 “Xiaomi 12” / 4CA6C5FC）。
    /// usbip-win2 的虚拟控制器是根枚举设备（ROOT\...），其下的 USB 设备即为导入设备；
    /// 按 VID:PID 与端口号（LocationInfo 的 Port_#N 对应 `usbip port` 的 Port N）匹配，不唯一时放弃。
    /// </summary>
    internal static class ImportedDeviceNames
    {
        private static readonly Regex DevicePattern = new Regex(
            @"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\[^\\]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex PortPattern = new Regex(@"Port_#(\d+)", RegexOptions.CultureInvariant);

        private sealed class Candidate
        {
            public string HardwareId = "";
            public int? Port;
            public string? Serial;
            public string? Name;
        }

        public static IReadOnlyList<ImportedDevice> Enrich(IReadOnlyList<ImportedDevice> imported)
        {
            if (imported.Count == 0) return imported;
            List<Candidate> candidates;
            try
            {
                candidates = FindCandidates();
            }
            catch (Exception)
            {
                return imported;
            }

            return imported.Select(device =>
            {
                var sameId = candidates.Where(c => c.HardwareId == device.HardwareId).ToList();
                var match = sameId.Count == 1 ? sameId[0]
                    : sameId.Where(c => c.Port == device.Port).ToList() is { Count: 1 } byPort ? byPort[0]
                    : null;
                return match == null ? device : device.WithLocalInfo(match.Serial, match.Name);
            }).ToList();
        }

        private static List<Candidate> FindCandidates()
        {
            var result = new List<Candidate>();
            foreach (var id in GetPresentDeviceIds("USB"))
            {
                var m = DevicePattern.Match(id);
                if (!m.Success || CM_Locate_DevNodeW(out var node, id, 0) != 0) continue;
                // 设备 → 虚拟根集线器 → 虚拟控制器
                if (CM_Get_Parent(out var hub, node, 0) != 0 || CM_Get_Parent(out var controller, hub, 0) != 0) continue;
                if (GetDeviceId(controller)?.StartsWith(@"ROOT\", StringComparison.OrdinalIgnoreCase) != true) continue;

                var location = GetRegistryString(node, CmDrpLocationInformation);
                var port = location != null && PortPattern.Match(location) is { Success: true } p
                    ? int.Parse(p.Groups[1].Value)
                    : (int?)null;
                result.Add(new Candidate
                {
                    HardwareId = $"{m.Groups[1].Value}:{m.Groups[2].Value}".ToLowerInvariant(),
                    Port = port,
                    Serial = UsbDevice.ParseSerial(id),
                    Name = GetBusReportedDescription(node) ?? GetRegistryString(node, CmDrpFriendlyName),
                });
            }
            return result;
        }

        private static IEnumerable<string> GetPresentDeviceIds(string enumerator)
        {
            const uint flags = CmGetIdListFilterEnumerator | CmGetIdListFilterPresent;
            if (CM_Get_Device_ID_List_SizeW(out var length, enumerator, flags) != 0 || length == 0)
                return Array.Empty<string>();
            var buffer = new char[length];
            if (CM_Get_Device_ID_ListW(enumerator, buffer, length, flags) != 0) return Array.Empty<string>();
            return new string(buffer).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string? GetDeviceId(uint node)
        {
            var buffer = new StringBuilder(400);
            return CM_Get_Device_IDW(node, buffer, buffer.Capacity, 0) == 0 ? buffer.ToString() : null;
        }

        private static string? GetRegistryString(uint node, uint property)
        {
            var buffer = new byte[1024];
            var length = (uint)buffer.Length;
            if (CM_Get_DevNode_Registry_PropertyW(node, property, out _, buffer, ref length, 0) != 0) return null;
            return Clean(Encoding.Unicode.GetString(buffer, 0, (int)length));
        }

        /// <summary>DEVPKEY_Device_BusReportedDeviceDesc：设备自报的产品名（USB iProduct）。</summary>
        private static string? GetBusReportedDescription(uint node)
        {
            var key = new DevPropKey { Fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), Pid = 4 };
            var buffer = new byte[1024];
            var length = (uint)buffer.Length;
            if (CM_Get_DevNode_PropertyW(node, ref key, out _, buffer, ref length, 0) != 0) return null;
            return Clean(Encoding.Unicode.GetString(buffer, 0, (int)length));
        }

        private static string? Clean(string s)
        {
            s = s.TrimEnd('\0').Trim();
            return s.Length == 0 ? null : s;
        }

        private const uint CmGetIdListFilterEnumerator = 0x1;
        private const uint CmGetIdListFilterPresent = 0x100;
        private const uint CmDrpFriendlyName = 0x0D;
        private const uint CmDrpLocationInformation = 0x0E;

        [StructLayout(LayoutKind.Sequential)]
        private struct DevPropKey
        {
            public Guid Fmtid;
            public uint Pid;
        }

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_ID_ListW(string filter, char[] buffer, uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Locate_DevNodeW(out uint node, string deviceId, uint flags);

        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out uint parent, uint node, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_Device_IDW(uint node, StringBuilder buffer, int length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type,
            byte[] buffer, ref uint length, uint flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        private static extern int CM_Get_DevNode_PropertyW(uint node, ref DevPropKey key, out uint type,
            byte[] buffer, ref uint length, uint flags);
    }
}
