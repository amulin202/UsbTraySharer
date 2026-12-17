using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UsbTraySharer
{
    /// <summary>通过 EasyTier 公布现场端明确选中的一个 ADB transport（同时支持 USB 与无线调试设备）。</summary>
    internal sealed class AdbShareServer : IDisposable
    {
        internal const int Port = 3242;
        internal const string ListRequest = "USHARE-ADB/1 INFO";
        internal const string OpenPrefix = "USHARE-ADB/1 OPEN ";
        internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(9);
        private static readonly TimeSpan AvailabilityCacheTtl = TimeSpan.FromSeconds(2);

        private readonly TcpListener _listener;
        private readonly AdbWirelessDevice _device;
        private readonly string _shareId = Guid.NewGuid().ToString("N");
        private readonly HashSet<TcpClient> _clients = new HashSet<TcpClient>();
        private readonly object _availGate = new object();
        private bool _lastAvailable;
        private DateTime _lastAvailCheckUtc = DateTime.MinValue;
        private bool _disposed;

        public AdbShareServer(AdbWirelessDevice device)
        {
            _device = device;
            _listener = new TcpListener(EasyTierNetwork.ExportedLoopback, Port);
            _listener.Start();
            _ = ListenAsync();
        }

        private async Task ListenAsync()
        {
            try
            {
                while (!_disposed)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync().ConfigureAwait(false));
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                lock (_clients)
                {
                    if (_disposed) return;
                    _clients.Add(client);
                }
                TcpClient? upstream = null;
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    await AdbHost.WithDeadlineAsync(client, async () =>
                    {
                        var request = await AdbHost.ReadStringAsync(stream).ConfigureAwait(false);
                        var openPrefix = OpenPrefix + _shareId + "\n";
                        if (request == ListRequest)
                        {
                            if (!await IsAvailableAsync(forceCheck: true).ConfigureAwait(false))
                            {
                                await AdbHost.WriteStatusAsync(stream, "选中的手机已离线，请在现场重新选择。").ConfigureAwait(false);
                                return;
                            }
                            var info = new AdbWirelessDevice
                            {
                                ShareId = _shareId,
                                Serial = _device.Serial,
                                DisplayName = _device.DisplayName,
                                Product = _device.Product,
                                Device = _device.Device,
                                IsWireless = _device.IsWireless,
                                Features = await AdbHost.GetFeaturesAsync(_device.TransportId).ConfigureAwait(false),
                            };
                            await AdbHost.WriteStatusAsync(stream).ConfigureAwait(false);
                            await AdbHost.WriteStringAsync(stream, new JavaScriptSerializer().Serialize(info)).ConfigureAwait(false);
                        }
                        else if (request.StartsWith(openPrefix, StringComparison.Ordinal))
                        {
                            var service = request.Substring(openPrefix.Length);
                            if (!AdbHost.IsDeviceService(service) || !await IsAvailableAsync(forceCheck: false).ConfigureAwait(false))
                            {
                                await AdbHost.WriteStatusAsync(stream, "该手机已离线或不支持此调试服务。").ConfigureAwait(false);
                                return;
                            }
                            var opened = await AdbHost.OpenServiceAsync(_device.TransportId, service).ConfigureAwait(false);
                            lock (_clients)
                            {
                                if (_disposed || !_clients.Contains(client))
                                {
                                    opened.Close();
                                    return;
                                }
                                upstream = opened;
                                _clients.Add(opened);
                            }
                            await AdbHost.WriteStatusAsync(stream).ConfigureAwait(false);
                        }
                        else
                        {
                            await AdbHost.WriteStatusAsync(stream, "共享已更新，请刷新设备列表。").ConfigureAwait(false);
                        }
                    }, RequestTimeout).ConfigureAwait(false);

                    if (upstream != null)
                    {
                        var target = upstream.GetStream();
                        var toDevice = CopyPooledAsync(stream, target);
                        var toClient = CopyPooledAsync(target, stream);
                        await Task.WhenAny(toDevice, toClient).ConfigureAwait(false);
                        client.Close();
                        upstream.Close();
                        await Task.WhenAll(toDevice, toClient).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException
                                               or TimeoutException or ObjectDisposedException)
                {
                    // 设备或使用端断开时，由下面的清理关闭另一端。
                }
                finally
                {
                    lock (_clients)
                    {
                        _clients.Remove(client);
                        if (upstream != null)
                        {
                            _clients.Remove(upstream);
                            upstream.Close();
                        }
                    }
                }
            }
        }

        private static async Task CopyPooledAsync(Stream source, Stream destination)
        {
            var buffer = ByteBufferPool.RelayPool.Rent();
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
            }
            finally
            {
                ByteBufferPool.RelayPool.Return(buffer);
            }
        }

        private async Task<bool> IsAvailableAsync(bool forceCheck)
        {
            if (!forceCheck)
            {
                lock (_availGate)
                {
                    if (_lastAvailable && DateTime.UtcNow - _lastAvailCheckUtc < AvailabilityCacheTtl)
                        return true;
                }
            }

            var available = (await AdbHost.ListDevicesAsync(includeUsb: true).ConfigureAwait(false)).Any(device =>
                device.TransportId == _device.TransportId && device.Serial == _device.Serial);
            lock (_availGate)
            {
                _lastAvailable = available;
                _lastAvailCheckUtc = DateTime.UtcNow;
            }
            return available;
        }

        public void Dispose()
        {
            lock (_clients)
            {
                if (_disposed) return;
                _disposed = true;
                try { _listener.Stop(); } catch (SocketException) { }
                foreach (var client in _clients)
                {
                    try { client.Close(); } catch { }
                }
                _clients.Clear();
            }
        }
    }
}
