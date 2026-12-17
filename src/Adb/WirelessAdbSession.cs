using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UsbTraySharer
{
    /// <summary>管理现场 ADB 共享（USB/无线手机）和远程调试电脑上的独立监听器，状态全量线程安全。</summary>
    internal sealed class WirelessAdbSession
    {
        private readonly object _gate = new object();
        private readonly Func<IPEndPoint?> _socks;
        private AdbShareServer? _export;
        private AdbDeviceBridge? _bridge;
        private CancellationTokenSource? _monitor;
        private AdbWirelessDevice? _sharedDevice;
        private AdbWirelessDevice? _connectedDevice;
        private IPAddress? _peerAddress;

        public AdbWirelessDevice? SharedDevice { get { lock (_gate) return _sharedDevice; } }
        public AdbWirelessDevice? ConnectedDevice { get { lock (_gate) return _connectedDevice; } }
        public IPAddress? PeerAddress { get { lock (_gate) return _peerAddress; } }

        public event Action? ConnectionLost;
        public event Action? StateChanged;

        public WirelessAdbSession(Func<IPEndPoint?> socks) => _socks = socks;

        public Task<IReadOnlyList<AdbWirelessDevice>> GetLocalDevicesAsync(CancellationToken cancellation = default) =>
            AdbHost.ListDevicesAsync(includeUsb: true, cancellation: cancellation);

        public void Share(AdbWirelessDevice device)
        {
            RequireTunnel();
            AdbShareServer? oldExport;
            lock (_gate)
            {
                if (_sharedDevice is { } active && active.TransportId == device.TransportId && active.Serial == device.Serial)
                    return;
                oldExport = _export;
                _export = null;
                _sharedDevice = null;
            }
            oldExport?.Dispose();

            var created = new AdbShareServer(device);
            lock (_gate)
            {
                _export = created;
                _sharedDevice = device;
            }
            AppLog.Info("ADB", $"开始免驱动 ADB 共享：{device.ListLabel}");
            StateChanged?.Invoke();
        }

        public void StopSharing()
        {
            AdbShareServer? oldExport;
            bool hadShared;
            lock (_gate)
            {
                hadShared = _sharedDevice != null || _export != null;
                oldExport = _export;
                _export = null;
                _sharedDevice = null;
            }
            oldExport?.Dispose();
            if (hadShared)
            {
                AppLog.Info("ADB", "已停止免驱动 ADB 共享");
                StateChanged?.Invoke();
            }
        }

        public async Task<AdbWirelessDevice?> GetSharedDeviceAsync(TunnelPeer peer, CancellationToken cancellation = default)
        {
            try
            {
                using var client = await OpenPeerAsync(peer.MappedAddress, AdbShareServer.ListRequest, cancellation)
                    .ConfigureAwait(false);
                string json = "";
                await AdbHost.WithDeadlineAsync(client, async () =>
                    json = await AdbHost.ReadStringAsync(client.GetStream()).ConfigureAwait(false),
                    AdbShareServer.RequestTimeout, cancellation).ConfigureAwait(false);
                var device = new JavaScriptSerializer().Deserialize<AdbWirelessDevice>(json);
                return device != null && Guid.TryParseExact(device.ShareId, "N", out _) &&
                    !string.IsNullOrWhiteSpace(device.DisplayName) ? device : null;
            }
            catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or ArgumentException)
            {
                return null;
            }
        }

        public async Task ConnectAsync(TunnelPeer peer, AdbWirelessDevice device, string adbExecutable,
            IProgress<string> progress, CancellationToken cancellation = default)
        {
            RequireTunnel();
            var current = await GetSharedDeviceAsync(peer, cancellation).ConfigureAwait(false);
            if (current == null || current.ShareId != device.ShareId)
                throw new InvalidOperationException("设备已离线或共享已更新，请刷新后重新选择。");

            int? existingPort = null;
            lock (_gate)
            {
                if (_bridge != null && peer.MappedAddress.Equals(_peerAddress) && current.ShareId == _connectedDevice?.ShareId)
                    existingPort = _bridge.Port;
            }
            if (existingPort.HasValue)
            {
                await AdbClient.ConnectAsync(adbExecutable, existingPort.Value, progress, cancellation).ConfigureAwait(false);
                return;
            }

            var bridge = new AdbDeviceBridge(current.Banner, service => OpenPeerAsync(peer.MappedAddress,
                AdbShareServer.OpenPrefix + current.ShareId + "\n" + service));
            try
            {
                await AdbClient.ConnectAsync(adbExecutable, bridge.Port, progress, cancellation).ConfigureAwait(false);
            }
            catch
            {
                bridge.Dispose();
                throw;
            }

            CancellationTokenSource? oldMonitor;
            AdbDeviceBridge? oldBridge;
            CancellationToken monitorToken;
            lock (_gate)
            {
                oldMonitor = _monitor;
                oldBridge = _bridge;
                _bridge = bridge;
                _peerAddress = peer.MappedAddress;
                _connectedDevice = current;
                _monitor = new CancellationTokenSource();
                monitorToken = _monitor.Token;
            }
            CancelAndDispose(oldMonitor);
            oldBridge?.Dispose();

            AppLog.Info("ADB", $"已连接远程 ADB 设备：{current.DisplayName} ({peer.MachineName}) -> 127.0.0.1:{bridge.Port}");
            StateChanged?.Invoke();
            _ = MonitorPeerAsync(peer, current.ShareId, monitorToken);
        }

        public void DisconnectPeer()
        {
            CancellationTokenSource? oldMonitor;
            AdbDeviceBridge? oldBridge;
            bool hadConnection;
            lock (_gate)
            {
                hadConnection = _bridge != null || _connectedDevice != null || _peerAddress != null;
                oldMonitor = _monitor;
                oldBridge = _bridge;
                _monitor = null;
                _bridge = null;
                _connectedDevice = null;
                _peerAddress = null;
            }
            CancelAndDispose(oldMonitor);
            oldBridge?.Dispose();

            if (hadConnection)
            {
                AppLog.Info("ADB", "已断开远程 ADB 转发");
                StateChanged?.Invoke();
            }
        }

        private static void CancelAndDispose(CancellationTokenSource? cts)
        {
            if (cts == null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }

        private async Task MonitorPeerAsync(TunnelPeer peer, string shareId, CancellationToken token)
        {
            try
            {
                var failures = 0;
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
                    AdbWirelessDevice? current = null;
                    if (_socks() != null)
                    {
                        try { current = await GetSharedDeviceAsync(peer, token).ConfigureAwait(false); }
                        catch (InvalidOperationException) { }
                    }
                    if (token.IsCancellationRequested) return;
                    if (current?.ShareId == shareId)
                    {
                        failures = 0;
                        continue;
                    }
                    // 容忍一次组网瞬断，避免 IDE 长期显示已离线的虚拟设备。
                    if (++failures < 2 && current == null) continue;

                    DisconnectPeer();
                    ConnectionLost?.Invoke();
                    return;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        private async Task<TcpClient> OpenPeerAsync(IPAddress peer, string request, CancellationToken cancellation = default)
        {
            var socks = RequireTunnel();
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                await AdbHost.WithDeadlineAsync(client, async () =>
                {
                    await Socks5.ConnectAsync(client, socks, peer, AdbShareServer.Port).ConfigureAwait(false);
                    var stream = client.GetStream();
                    await AdbHost.WriteStringAsync(stream, request).ConfigureAwait(false);
                    await AdbHost.ReadStatusAsync(stream).ConfigureAwait(false);
                }, AdbShareServer.RequestTimeout, cancellation).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        private IPEndPoint RequireTunnel() =>
            _socks() ?? throw new InvalidOperationException("请先启用跨网络连接。");
    }
}
