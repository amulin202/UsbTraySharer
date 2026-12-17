using System.Collections.Concurrent;

namespace UsbTraySharer
{
    /// <summary>
    /// 轻量定长字节数组池（.NET Framework 4.8 零外部依赖），避免 TunnelRelay / AdbDeviceBridge
    /// 在高频数据转发中反复分配大对象（尤其 > 85 KB 的 LOH 数组）引发 Gen2 GC 停顿。
    /// </summary>
    internal sealed class ByteBufferPool
    {
        private readonly ConcurrentBag<byte[]> _pool = new ConcurrentBag<byte[]>();
        private readonly int _bufferSize;
        private readonly int _maxRetained;

        public static readonly ByteBufferPool RelayPool = new ByteBufferPool(80 * 1024, maxRetained: 16);
        public static readonly ByteBufferPool AdbPool = new ByteBufferPool(256 * 1024, maxRetained: 8);

        public ByteBufferPool(int bufferSize, int maxRetained)
        {
            _bufferSize = bufferSize;
            _maxRetained = maxRetained;
        }

        public int BufferSize => _bufferSize;

        public byte[] Rent() => _pool.TryTake(out var buffer) ? buffer : new byte[_bufferSize];

        public void Return(byte[]? buffer)
        {
            if (buffer == null || buffer.Length != _bufferSize) return;
            if (_pool.Count < _maxRetained)
                _pool.Add(buffer);
        }
    }
}
