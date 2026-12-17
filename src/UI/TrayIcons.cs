using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbTraySharer
{
    internal enum TrayState
    {
        Idle,     // 未共享 / 未找到设备
        Shared,   // 已共享（USB/IP 或免驱动 ADB），等待客户端
        Attached, // 已有客户端连接或本机正在使用远程设备
        Error,    // 组件异常或调用失败
    }

    /// <summary>按状态在运行时绘制高清晰度托盘图标，自动响应系统 DPI/显示缩放变化并释放旧句柄。</summary>
    internal sealed class TrayIcons : IDisposable
    {
        private readonly Dictionary<TrayState, Icon> _cache = new Dictionary<TrayState, Icon>();
        private Size _cachedSize;
        private bool _disposed;

        public event EventHandler? IconsInvalidated;

        public TrayIcons()
        {
            _cachedSize = SystemInformation.SmallIconSize;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        public Icon Get(TrayState state)
        {
            var currentSize = SystemInformation.SmallIconSize;
            if (currentSize != _cachedSize)
            {
                ClearCache();
                _cachedSize = currentSize;
            }
            if (!_cache.TryGetValue(state, out var icon))
                _cache[state] = icon = Create(state, currentSize);
            return icon;
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            if (_disposed) return;
            var currentSize = SystemInformation.SmallIconSize;
            if (currentSize == _cachedSize) return;
            ClearCache();
            _cachedSize = currentSize;
            IconsInvalidated?.Invoke(this, EventArgs.Empty);
        }

        private void ClearCache()
        {
            foreach (var icon in _cache.Values) icon.Dispose();
            _cache.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            ClearCache();
        }

        private static Icon Create(TrayState state, Size size)
        {
            var color = state switch
            {
                TrayState.Shared => Color.FromArgb(0x2E, 0x9E, 0x44),
                TrayState.Attached => Color.FromArgb(0x1F, 0x6F, 0xEB),
                TrayState.Error => Color.FromArgb(0xD9, 0x48, 0x2B),
                _ => Color.FromArgb(0x70, 0x78, 0x82),
            };

            using var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                var rect = new RectangleF(0.5f, 0.5f, size.Width - 1f, size.Height - 1f);
                using (var path = RoundedRectangle(rect, size.Width / 4f))
                using (var brush = new SolidBrush(color))
                    g.FillPath(brush, path);

                using var font = new Font("Segoe UI", size.Height * 0.66f, FontStyle.Bold, GraphicsUnit.Pixel);
                using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString("U", font, Brushes.White, rect, format);
            }

            var handle = bitmap.GetHicon();
            try
            {
                using var borrowed = Icon.FromHandle(handle);
                return (Icon)borrowed.Clone(); // 克隆得到自有句柄，原句柄立即释放
            }
            finally
            {
                DestroyIcon(handle);
            }
        }

        private static GraphicsPath RoundedRectangle(RectangleF r, float radius)
        {
            var d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);
    }
}
