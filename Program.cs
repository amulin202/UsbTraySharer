using System;
using System.Threading;
using System.Windows.Forms;

namespace UsbTraySharer
{
    internal static class Program
    {
        private const string MutexName = @"Local\UsbTraySharer.SingleInstance";

        [STAThread]
        private static void Main()
        {
            using var mutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                MessageBox.Show("USB 共享托盘已在运行，请在系统托盘中查找图标。", "USB 共享",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 确保 async 回调回到 UI 线程（ApplicationContext 构造时尚未进入消息循环）
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            AutoStart.RepairIfStale();
            Application.Run(new TrayApplicationContext());
        }
    }
}
