using System;
using System.Windows.Forms;

namespace UsbTraySharer
{
    /// <summary>
    /// 隐藏的顶层窗口，接收 WM_DEVICECHANGE 广播（插拔、bind/unbind 换驱动都会触发），
    /// 去抖后通知刷新，避免轮询 usbipd。
    /// </summary>
    internal sealed class DeviceChangeWatcher : NativeWindow, IDisposable
    {
        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;

        private readonly Timer _debounce = new Timer { Interval = 1500 };

        public event EventHandler? DevicesChanged;

        public DeviceChangeWatcher()
        {
            _debounce.Tick += (_, _) =>
            {
                _debounce.Stop();
                DevicesChanged?.Invoke(this, EventArgs.Empty);
            };
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DEVICECHANGE && m.WParam.ToInt64() == DBT_DEVNODES_CHANGED)
            {
                _debounce.Stop();
                _debounce.Start();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            _debounce.Dispose();
            DestroyHandle();
        }
    }
}
