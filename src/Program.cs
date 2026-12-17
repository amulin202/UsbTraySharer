using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsbTraySharer
{
    internal static class Program
    {
        private const string MutexName = @"Local\UsbTraySharer.SingleInstance";
        internal const string ActivateEventName = @"Local\UsbTraySharer.Activate";

        [STAThread]
        private static void Main()
        {
            using var mutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                // 二次启动时直接唤醒已有实例的主面板，不再仅弹静态提示框
                try
                {
                    using var activate = EventWaitHandle.OpenExisting(ActivateEventName);
                    activate.Set();
                    return;
                }
                catch
                {
                    MessageBox.Show("USB 共享托盘已在运行，请在系统托盘中查找图标。", "USB 共享",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
            }

            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) =>
            {
                AppLog.Error("UI", "未捕获的 UI 线程异常", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                AppLog.Error("AppDomain", $"未捕获的域异常 (Terminating={e.IsTerminating})", e.ExceptionObject as Exception);
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                AppLog.Warn("Task", "未观察的后台任务异常", e.Exception);
                e.SetObserved();
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 确保 async 回调回到 UI 线程（ApplicationContext 构造时尚未进入消息循环）
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

            AppLog.Info("App", $"启动 U-Share (PID={System.Diagnostics.Process.GetCurrentProcess().Id})");
            AutoStart.RepairIfStale();
            using var context = new TrayApplicationContext();
            Application.Run(context);
        }
    }
}
