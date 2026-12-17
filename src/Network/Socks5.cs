using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace UsbTraySharer
{
    /// <summary>最小 SOCKS5 客户端（无认证、CONNECT、IPv4），用于经 EasyTier 访问虚拟网络。</summary>
    internal static class Socks5
    {
        public static async Task<TcpClient> ConnectAsync(IPEndPoint proxy, IPAddress target, int port)
        {
            var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            try
            {
                await ConnectAsync(client, proxy, target, port).ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Close();
                throw;
            }
        }

        // 由转发器持有套接字，以便在停止共享时一并取消未完成的连接。
        internal static async Task ConnectAsync(TcpClient client, IPEndPoint proxy, IPAddress target, int port)
        {
            if (target.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("仅支持 IPv4 目标地址。", nameof(target));

            await client.ConnectAsync(proxy.Address, proxy.Port).ConfigureAwait(false);
            var stream = client.GetStream();

            // 问候：版本 5，1 种方法，无认证
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, 0, 3).ConfigureAwait(false);
            var greeting = await ReadExactlyAsync(stream, 2).ConfigureAwait(false);
            if (greeting[0] != 5 || greeting[1] != 0) throw new IOException("SOCKS5 代理拒绝了无认证连接。");

            // CONNECT 请求
            var request = new byte[10];
            request[0] = 5; request[1] = 1; request[2] = 0; request[3] = 1;
            Buffer.BlockCopy(target.GetAddressBytes(), 0, request, 4, 4);
            request[8] = (byte)(port >> 8);
            request[9] = (byte)port;
            await stream.WriteAsync(request, 0, request.Length).ConfigureAwait(false);

            var reply = await ReadExactlyAsync(stream, 4).ConfigureAwait(false);
            if (reply[1] != 0) throw new IOException($"经隧道连接 {target}:{port} 失败（SOCKS5 应答 {reply[1]}）。");
            var addressLength = reply[3] switch
            {
                1 => 4,
                4 => 16,
                3 => (await ReadExactlyAsync(stream, 1).ConfigureAwait(false))[0],
                _ => throw new IOException("SOCKS5 应答格式无效。"),
            };
            await ReadExactlyAsync(stream, addressLength + 2).ConfigureAwait(false);
        }

        private static async Task<byte[]> ReadExactlyAsync(Stream stream, int count)
        {
            var buffer = new byte[count];
            for (var offset = 0; offset < count;)
            {
                var read = await stream.ReadAsync(buffer, offset, count - offset).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("SOCKS5 代理关闭了连接。");
                offset += read;
            }
            return buffer;
        }
    }
}
