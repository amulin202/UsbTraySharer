using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>
    /// usbip-win2 的驱动只能直连 TCP，不支持 SOCKS5。为每台跨网络对端在 127.0.0.1 开一个随机端口，
    /// 把驱动的连接经 EasyTier SOCKS5 转发到对端 10.251.x.y:3240。
    /// 中继随托盘进程存在；托盘退出后经它连接的远程设备会断开。
    /// </summary>
    internal sealed class TunnelRelay : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Func<IPEndPoint?> _socks;
        private readonly HashSet<TcpClient> _connections = new HashSet<TcpClient>();
        private bool _disposed;

        public TunnelRelay(IPAddress target, Func<IPEndPoint?> socks)
        {
            Target = target;
            _socks = socks;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public IPAddress Target { get; }
        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (!_disposed)
            {
                TcpClient inbound;
                try
                {
                    inbound = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_disposed)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }
                _ = HandleAsync(inbound);
            }
        }

        private async Task HandleAsync(TcpClient inbound)
        {
            TcpClient? outbound = null;
            Track(inbound, true);
            try
            {
                inbound.NoDelay = true;
                var socks = _socks() ?? throw new InvalidOperationException("跨网络连接未运行。");
                outbound = await Socks5.ConnectAsync(socks, Target, UsbipProtocol.DefaultPort).ConfigureAwait(false);
                Track(outbound, true);

                var a = inbound.GetStream();
                var b = outbound.GetStream();
                // 任一方向结束即关闭双方
                await Task.WhenAny(a.CopyToAsync(b, 81920), b.CopyToAsync(a, 81920)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 对端不可达、连接中断：关闭连接，驱动侧会收到断开
            }
            finally
            {
                Track(inbound, false);
                inbound.Close();
                if (outbound != null)
                {
                    Track(outbound, false);
                    outbound.Close();
                }
            }
        }

        private void Track(TcpClient client, bool add)
        {
            lock (_connections)
            {
                if (add) _connections.Add(client);
                else _connections.Remove(client);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _listener.Stop();
            lock (_connections)
            {
                foreach (var c in _connections) c.Close();
                _connections.Clear();
            }
        }
    }
}
