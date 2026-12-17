using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>
    /// 监听指定的本地 TCP 地址，转发至直连端点或经 EasyTier SOCKS5 访问的对端。
    /// 使用连接超时保护与缓冲池转发，避免挂起泄漏与频繁大数组分配。
    /// </summary>
    internal sealed class TunnelRelay : IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

        private readonly TcpListener _listener;
        private readonly Func<TcpClient, Task> _connectAsync;
        private readonly HashSet<TcpClient> _connections = new HashSet<TcpClient>();
        private volatile bool _disposed;

        public TunnelRelay(IPAddress target, Func<IPEndPoint?> socks, int targetPort = UsbipProtocol.DefaultPort)
            : this(new IPEndPoint(IPAddress.Loopback, 0), client =>
            {
                var proxy = socks() ?? throw new InvalidOperationException("跨网络连接未运行。");
                return Socks5.ConnectAsync(client, proxy, target, targetPort);
            })
        {
        }

        public TunnelRelay(IPEndPoint listen, IPEndPoint target)
            : this(listen, client => client.ConnectAsync(target.Address, target.Port))
        {
        }

        private TunnelRelay(IPEndPoint listen, Func<TcpClient, Task> connectAsync)
        {
            _connectAsync = connectAsync;
            _listener = new TcpListener(listen);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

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
                catch (ObjectDisposedException)
                {
                    return;
                }
                _ = HandleAsync(inbound);
            }
        }

        private async Task HandleAsync(TcpClient inbound)
        {
            using (inbound)
            using (var outbound = new TcpClient(AddressFamily.InterNetwork))
            {
                lock (_connections)
                {
                    if (_disposed) return;
                    _connections.Add(inbound);
                    _connections.Add(outbound);
                }
                await ForwardAsync(inbound, outbound).ConfigureAwait(false);
            }
        }

        private async Task ForwardAsync(TcpClient inbound, TcpClient outbound)
        {
            try
            {
                inbound.NoDelay = true;
                outbound.NoDelay = true;
                await ConnectWithTimeoutAsync(outbound).ConfigureAwait(false);

                var a = inbound.GetStream();
                var b = outbound.GetStream();
                // 任一方向结束即关闭双方
                var toTarget = CopyPooledAsync(a, b);
                var toClient = CopyPooledAsync(b, a);
                await Task.WhenAny(toTarget, toClient).ConfigureAwait(false);
                inbound.Close();
                outbound.Close();
                await Task.WhenAll(toTarget, toClient).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 对端不可达、连接超时或中断：关闭连接，驱动侧会收到断开
            }
            finally
            {
                lock (_connections)
                {
                    _connections.Remove(inbound);
                    _connections.Remove(outbound);
                }
            }
        }

        private async Task ConnectWithTimeoutAsync(TcpClient outbound)
        {
            using var cts = new CancellationTokenSource(ConnectTimeout);
            var connect = _connectAsync(outbound);
            var finished = await Task.WhenAny(connect, Task.Delay(Timeout.Infinite, cts.Token)).ConfigureAwait(false);
            if (finished != connect)
            {
                outbound.Close();
                _ = connect.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new TimeoutException("中继上游连接超时。");
            }
            cts.Cancel();
            await connect.ConfigureAwait(false);
        }

        private static async Task CopyPooledAsync(Stream source, Stream destination)
        {
            var buffer = ByteBufferPool.RelayPool.Rent();
            try
            {
                int read;
                while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                }
            }
            finally
            {
                ByteBufferPool.RelayPool.Return(buffer);
            }
        }

        public void Dispose()
        {
            lock (_connections)
            {
                if (_disposed) return;
                _disposed = true;
                try { _listener.Stop(); } catch (SocketException) { }
                foreach (var c in _connections)
                {
                    try { c.Close(); } catch { }
                }
                _connections.Clear();
            }
        }
    }
}
