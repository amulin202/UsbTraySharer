using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>
    /// 把已授权设备的 ADB 服务呈现成本机 adb server 可连接的 TCP 设备。
    /// 使用缓冲池复用 256KB 数据缓冲并合并头部写入，避免大包 LOH 分配和额外拆包。
    /// </summary>
    internal sealed class AdbDeviceBridge : IDisposable
    {
        private const uint Connect = 0x4e584e43; // CNXN
        private const uint Open = 0x4e45504f; // OPEN
        private const uint Okay = 0x59414b4f; // OKAY
        private const uint Write = 0x45545257; // WRTE
        private const uint Close = 0x45534c43; // CLSE
        private const uint LegacyVersion = 0x01000000;
        private const uint CurrentVersion = 0x01000001;
        private const int HeaderSize = 24;
        private const int LegacyMaxData = 4096;
        private const int MaxData = 256 * 1024;
        private const int MaxClients = 8;
        private const int MaxServices = 128;
        private const int InlineCombineLimit = 4096;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly HashSet<Session> _sessions = new HashSet<Session>();
        private readonly Func<string, Task<TcpClient>> _openRemoteService;
        private readonly byte[] _banner;
        private bool _disposed;

        public AdbDeviceBridge(string banner, Func<string, Task<TcpClient>> openRemoteService)
        {
            _openRemoteService = openRemoteService ?? throw new ArgumentNullException(nameof(openRemoteService));
            _banner = Utf8.GetBytes(banner);
            if (_banner.Length > LegacyMaxData)
                throw new ArgumentException("ADB 设备描述过长。", nameof(banner));
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public int Port { get; }

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }

                lock (_sessions)
                {
                    if (_disposed || _sessions.Count >= MaxClients)
                    {
                        client.Dispose();
                        continue;
                    }
                    var session = new Session(client, _banner, _openRemoteService);
                    _sessions.Add(session);
                    _ = RunSessionAsync(session);
                }
            }
        }

        private async Task RunSessionAsync(Session session)
        {
            try { await session.RunAsync().ConfigureAwait(false); }
            finally
            {
                session.Dispose();
                lock (_sessions) _sessions.Remove(session);
            }
        }

        public void Dispose()
        {
            Session[] sessions;
            lock (_sessions)
            {
                if (_disposed) return;
                _disposed = true;
                try { _listener.Stop(); } catch (SocketException) { }
                sessions = new Session[_sessions.Count];
                _sessions.CopyTo(sessions);
                _sessions.Clear();
            }
            foreach (var session in sessions) session.Dispose();
        }

        private sealed class Session : IDisposable
        {
            private readonly TcpClient _client;
            private readonly byte[] _banner;
            private readonly Func<string, Task<TcpClient>> _openRemoteService;
            private readonly Dictionary<uint, Service> _services = new Dictionary<uint, Service>();
            private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1);
            private readonly byte[] _readHeader = new byte[HeaderSize];
            private readonly byte[] _sendBuffer = new byte[HeaderSize + InlineCombineLimit];
            private NetworkStream _transport = null!;
            private uint _nextId;
            private int _dataLimit = LegacyMaxData;
            private bool _checksum;
            private volatile bool _disposed;

            public Session(TcpClient client, byte[] banner, Func<string, Task<TcpClient>> openRemoteService)
            {
                _client = client;
                _banner = banner;
                _openRemoteService = openRemoteService;
            }

            public async Task RunAsync()
            {
                try
                {
                    _client.NoDelay = true;
                    _transport = _client.GetStream();
                    var hello = await ReadPacketAsync(firstPacket: true).ConfigureAwait(false);
                    if (hello == null) return;
                    try
                    {
                        if (hello.Command != Connect || hello.Arg0 < LegacyVersion ||
                            hello.Arg1 < _banner.Length) return;

                        _checksum = hello.Arg0 < CurrentVersion;
                        _dataLimit = (int)Math.Min(hello.Arg1, (uint)(_checksum ? LegacyMaxData : MaxData));
                        if (!await SendAsync(Connect, _checksum ? LegacyVersion : CurrentVersion, (uint)_dataLimit,
                            _banner, _banner.Length).ConfigureAwait(false)) return;
                    }
                    finally
                    {
                        hello.Release();
                    }

                    while (!_disposed)
                    {
                        var packet = await ReadPacketAsync().ConfigureAwait(false);
                        if (packet == null) return;
                        switch (packet.Command)
                        {
                            case Open:
                                try { OpenService(packet); }
                                finally { packet.Release(); }
                                break;
                            case Okay:
                                try
                                {
                                    if (packet.Length == 0)
                                        FindService(packet)?.Acknowledge();
                                }
                                finally { packet.Release(); }
                                break;
                            case Write:
                                var writing = FindService(packet);
                                if (writing?.TryBeginWrite() is TcpClient target)
                                {
                                    _ = WriteToServiceAsync(writing, target, packet);
                                }
                                else
                                {
                                    packet.Release();
                                    if (writing != null)
                                        _ = CloseServiceAsync(writing);
                                }
                                break;
                            case Close:
                                var closing = FindService(packet, allowMissingPeerId: true);
                                packet.Release();
                                if (closing != null) _ = CloseServiceAsync(closing);
                                break;
                            default:
                                packet.Release();
                                return;
                        }
                    }
                }
                catch (Exception ex) when (IsSocketError(ex)) { }
            }

            private void OpenService(Packet packet)
            {
                if (packet.Arg0 == 0) return;
                string name;
                try { name = Utf8.GetString(packet.Data, 0, packet.Length).TrimEnd('\0'); }
                catch (DecoderFallbackException) { name = ""; }

                Service? service = null;
                lock (_services)
                {
                    if (_disposed) return;
                    if (packet.Arg1 == 0 && name.Length > 0 && _services.Count < MaxServices)
                    {
                        var alreadyOpen = false;
                        foreach (var existing in _services.Values)
                            alreadyOpen |= existing.PeerId == packet.Arg0;
                        if (!alreadyOpen)
                        {
                            do { _nextId = unchecked(_nextId + 1); }
                            while (_nextId == 0 || _services.ContainsKey(_nextId));
                            service = new Service(_nextId, packet.Arg0);
                            _services.Add(_nextId, service);
                        }
                    }
                }
                if (service == null)
                    _ = SendAsync(Close, 0, packet.Arg0);
                else
                    _ = RunServiceAsync(service, name);
            }

            private Service? FindService(Packet packet, bool allowMissingPeerId = false)
            {
                lock (_services)
                {
                    if (_services.TryGetValue(packet.Arg1, out var service) &&
                        (service.PeerId == packet.Arg0 || (allowMissingPeerId && packet.Arg0 == 0)))
                        return service;
                    return null;
                }
            }

            private async Task RunServiceAsync(Service service, string name)
            {
                TcpClient upstream;
                try
                {
                    upstream = await _openRemoteService(name).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await CloseServiceAsync(service, rejected: true).ConfigureAwait(false);
                    return;
                }

                using (upstream)
                {
                    if (!service.Attach(upstream)) return;
                    var accepted = false;
                    var buffer = ByteBufferPool.AdbPool.Rent();
                    try
                    {
                        var stream = upstream.GetStream();
                        accepted = await SendAsync(Okay, service.LocalId, service.PeerId, owner: service).ConfigureAwait(false);
                        if (!accepted) return;

                        var readSize = Math.Min(_dataLimit, buffer.Length);
                        while (!service.IsClosed)
                        {
                            var count = await stream.ReadAsync(buffer, 0, readSize).ConfigureAwait(false);
                            if (count == 0) break;
                            var ack = service.WaitForAck();
                            if (!await SendAsync(Write, service.LocalId, service.PeerId, buffer, count, service)
                                .ConfigureAwait(false) || !await ack.ConfigureAwait(false)) break;
                        }
                    }
                    catch (Exception ex) when (IsSocketError(ex)) { }
                    finally
                    {
                        ByteBufferPool.AdbPool.Return(buffer);
                        await CloseServiceAsync(service, rejected: !accepted).ConfigureAwait(false);
                    }
                }
            }

            private async Task WriteToServiceAsync(Service service, TcpClient upstream, Packet packet)
            {
                try
                {
                    if (packet.Length > 0)
                        await upstream.GetStream().WriteAsync(packet.Data, 0, packet.Length).ConfigureAwait(false);
                    service.FinishWrite();
                    await SendAsync(Okay, service.LocalId, service.PeerId, owner: service).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsSocketError(ex))
                {
                    await CloseServiceAsync(service).ConfigureAwait(false);
                }
                finally
                {
                    packet.Release();
                }
            }

            private async Task CloseServiceAsync(Service service, bool rejected = false)
            {
                lock (_services)
                {
                    if (!_services.Remove(service.LocalId)) return;
                    service.Dispose();
                }
                await SendAsync(Close, rejected ? 0 : service.LocalId, service.PeerId).ConfigureAwait(false);
            }

            private async Task<bool> SendAsync(uint command, uint arg0, uint arg1, byte[]? data = null,
                int count = 0, Service? owner = null)
            {
                try
                {
                    await _sendGate.WaitAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }

                try
                {
                    if (_disposed || owner?.IsClosed == true) return false;
                    PutUInt(_sendBuffer, 0, command);
                    PutUInt(_sendBuffer, 4, arg0);
                    PutUInt(_sendBuffer, 8, arg1);
                    PutUInt(_sendBuffer, 12, (uint)count);
                    PutUInt(_sendBuffer, 16, _checksum && count > 0 ? Checksum(data!, count) : 0u);
                    PutUInt(_sendBuffer, 20, ~command);

                    if (count == 0)
                    {
                        await _transport.WriteAsync(_sendBuffer, 0, HeaderSize).ConfigureAwait(false);
                    }
                    else if (count <= InlineCombineLimit)
                    {
                        // 合并头部与中小载荷为单次 TCP 写入，避免 NoDelay 下产生拆包
                        Buffer.BlockCopy(data!, 0, _sendBuffer, HeaderSize, count);
                        await _transport.WriteAsync(_sendBuffer, 0, HeaderSize + count).ConfigureAwait(false);
                    }
                    else
                    {
                        await _transport.WriteAsync(_sendBuffer, 0, HeaderSize).ConfigureAwait(false);
                        await _transport.WriteAsync(data!, 0, count).ConfigureAwait(false);
                    }
                    return true;
                }
                catch (Exception ex) when (IsSocketError(ex))
                {
                    Dispose();
                    return false;
                }
                finally
                {
                    try { _sendGate.Release(); } catch (ObjectDisposedException) { }
                }
            }

            private async Task<Packet?> ReadPacketAsync(bool firstPacket = false)
            {
                if (!await ReadFullAsync(_readHeader, HeaderSize).ConfigureAwait(false)) return null;
                var command = GetUInt(_readHeader, 0);
                var arg0 = GetUInt(_readHeader, 4);
                var arg1 = GetUInt(_readHeader, 8);
                var length = (int)GetUInt(_readHeader, 12);
                if (GetUInt(_readHeader, 20) != ~command || length < 0 || length > _dataLimit ||
                    (firstPacket && command != Connect)) return null;

                byte[] payload;
                bool pooled;
                if (length == 0)
                {
                    payload = Array.Empty<byte>();
                    pooled = false;
                }
                else if (length > 16 * 1024 && length <= ByteBufferPool.AdbPool.BufferSize)
                {
                    payload = ByteBufferPool.AdbPool.Rent();
                    pooled = true;
                }
                else
                {
                    payload = new byte[length];
                    pooled = false;
                }

                if (length > 0 && !await ReadFullAsync(payload, length).ConfigureAwait(false))
                {
                    if (pooled) ByteBufferPool.AdbPool.Return(payload);
                    return null;
                }
                if ((_checksum || (firstPacket && arg0 < CurrentVersion)) &&
                    GetUInt(_readHeader, 16) != Checksum(payload, length))
                {
                    if (pooled) ByteBufferPool.AdbPool.Return(payload);
                    return null;
                }
                return new Packet(command, arg0, arg1, payload, length, pooled);
            }

            private async Task<bool> ReadFullAsync(byte[] buffer, int length)
            {
                for (var offset = 0; offset < length;)
                {
                    var read = await _transport.ReadAsync(buffer, offset, length - offset).ConfigureAwait(false);
                    if (read == 0) return false;
                    offset += read;
                }
                return true;
            }

            public void Dispose()
            {
                Service[] services;
                lock (_services)
                {
                    if (_disposed) return;
                    _disposed = true;
                    services = new Service[_services.Count];
                    _services.Values.CopyTo(services, 0);
                    _services.Clear();
                }
                _client.Dispose();
                foreach (var service in services) service.Dispose();
                _sendGate.Dispose();
            }
        }

        private sealed class Service : IDisposable
        {
            private readonly object _state = new object();
            private TcpClient? _upstream;
            private TaskCompletionSource<bool>? _ack;
            private bool _writing;
            private volatile bool _closed;

            public Service(uint localId, uint peerId)
            {
                LocalId = localId;
                PeerId = peerId;
            }

            public uint LocalId { get; }
            public uint PeerId { get; }
            public bool IsClosed => _closed;

            public bool Attach(TcpClient upstream)
            {
                lock (_state)
                {
                    if (_closed) return false;
                    _upstream = upstream;
                    return true;
                }
            }

            public TcpClient? TryBeginWrite()
            {
                lock (_state)
                {
                    if (_closed || _upstream == null || _writing) return null;
                    _writing = true;
                    return _upstream;
                }
            }

            public void FinishWrite()
            {
                lock (_state) _writing = false;
            }

            public Task<bool> WaitForAck()
            {
                lock (_state)
                {
                    if (_closed) return Task.FromResult(false);
                    _ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    return _ack.Task;
                }
            }

            public void Acknowledge()
            {
                lock (_state)
                {
                    _ack?.TrySetResult(true);
                    _ack = null;
                }
            }

            public void Dispose()
            {
                lock (_state)
                {
                    if (_closed) return;
                    _closed = true;
                    _ack?.TrySetResult(false);
                    _ack = null;
                    _upstream?.Dispose();
                    _upstream = null;
                }
            }
        }

        private sealed class Packet
        {
            private readonly bool _pooled;
            private byte[]? _data;

            public Packet(uint command, uint arg0, uint arg1, byte[] data, int length, bool pooled)
            {
                Command = command;
                Arg0 = arg0;
                Arg1 = arg1;
                _data = data;
                Length = length;
                _pooled = pooled;
            }

            public uint Command { get; }
            public uint Arg0 { get; }
            public uint Arg1 { get; }
            public int Length { get; }
            public byte[] Data => _data ?? Array.Empty<byte>();

            public void Release()
            {
                var buffer = Interlocked.Exchange(ref _data, null);
                if (_pooled && buffer != null)
                    ByteBufferPool.AdbPool.Return(buffer);
            }
        }

        private static uint Checksum(byte[] data, int count)
        {
            uint sum = 0;
            for (var i = 0; i < count; i++) sum += data[i];
            return sum;
        }

        private static uint GetUInt(byte[] data, int index) =>
            (uint)data[index] | ((uint)data[index + 1] << 8) |
            ((uint)data[index + 2] << 16) | ((uint)data[index + 3] << 24);

        private static void PutUInt(byte[] data, int index, uint value)
        {
            data[index] = unchecked((byte)value);
            data[index + 1] = unchecked((byte)(value >> 8));
            data[index + 2] = unchecked((byte)(value >> 16));
            data[index + 3] = unchecked((byte)(value >> 24));
        }

        private static bool IsSocketError(Exception ex) =>
            ex is SocketException || ex is IOException || ex is InvalidOperationException || ex is ObjectDisposedException;
    }
}
