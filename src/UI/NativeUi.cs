using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>
    /// 零第三方皮肤控件的原生 WinForms 现代化与稳定性辅助工具：
    ///  - 统一系统现代字体（Segoe UI / Microsoft YaHei UI）
    ///  - Win11 DWM 原生圆角 &amp; 跟随系统暗色标题栏
    ///  - 原生 Explorer 风格 ListView + 双缓冲消除闪烁
    ///  - 菜单项递归安全释放（防止 GDI 句柄泄漏）
    ///  - 剪贴板防占锁安全写入
    /// </summary>
    internal static class NativeUi
    {
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaUseImmersiveDarkModeLegacy = 19;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwcpRound = 2;

        private static readonly PropertyInfo? DoubleBufferedProp =
            typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);

        public static void ApplyModernChrome(Form form)
        {
            form.Font = SystemFonts.MessageBoxFont;
            form.AutoScaleMode = AutoScaleMode.Dpi;
            EnableDoubleBuffer(form);

            void ApplyDwm()
            {
                if (!form.IsHandleCreated) return;
                try
                {
                    var corner = DwmwcpRound;
                    DwmSetWindowAttribute(form.Handle, DwmwaWindowCornerPreference, ref corner, sizeof(int));

                    if (IsSystemDarkMode())
                    {
                        var dark = 1;
                        if (DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int)) != 0)
                            DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkModeLegacy, ref dark, sizeof(int));
                    }
                }
                catch
                {
                    // 旧版本 Windows 不支持相应 DWM 属性时静默忽略
                }
            }

            if (form.IsHandleCreated) ApplyDwm();
            form.HandleCreated += (_, _) => ApplyDwm();
        }

        public static void EnableDoubleBuffer(Control control)
        {
            try { DoubleBufferedProp?.SetValue(control, true, null); }
            catch { }
        }

        public static void EnableExplorerStyle(ListView listView)
        {
            EnableDoubleBuffer(listView);
            listView.FullRowSelect = true;
            listView.HideSelection = false;
            listView.View = View.Details;

            void ApplyTheme()
            {
                if (!listView.IsHandleCreated) return;
                try { SetWindowTheme(listView.Handle, "Explorer", null); }
                catch { }
            }

            if (listView.IsHandleCreated) ApplyTheme();
            listView.HandleCreated += (_, _) => ApplyTheme();
        }

        /// <summary>严格释放被移除的 ToolStripItem（含子菜单），防止周期性重建菜单造成 GDI/事件泄漏。</summary>
        public static void DisposeToolStripItems(ToolStripItemCollection items)
        {
            if (items.Count == 0) return;
            var snapshot = new ToolStripItem[items.Count];
            items.CopyTo(snapshot, 0);
            items.Clear();
            foreach (var item in snapshot)
            {
                if (item is ToolStripDropDownItem dropDown && dropDown.HasDropDownItems)
                    DisposeToolStripItems(dropDown.DropDownItems);
                item.Dispose();
            }
        }

        /// <summary>安全写入剪贴板，避免远程桌面/剪贴板管理器短时占锁抛出 ExternalException 击穿 UI 线程。</summary>
        public static bool TrySetClipboardText(string text)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    return true;
                }
                catch (ExternalException)
                {
                    Thread.Sleep(40);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Clipboard", "写入剪贴板失败", ex);
                    return false;
                }
            }
            AppLog.Warn("Clipboard", "剪贴板被其他程序占用，写入重试失败");
            return false;
        }

        public static string? TryGetClipboardText()
        {
            try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
            catch { return null; }
        }

        public static ToolStripRenderer CreateCleanMenuRenderer() =>
            new ToolStripProfessionalRenderer(new CleanMenuColorTable()) { RoundedEdges = false };

        private static bool IsSystemDarkMode()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch
            {
                return false;
            }
        }

        private sealed class CleanMenuColorTable : ProfessionalColorTable
        {
            public CleanMenuColorTable() => UseSystemColors = false;

            public override Color MenuBorder => Color.FromArgb(0xD0, 0xD7, 0xDE);
            public override Color MenuItemBorder => Color.FromArgb(0x09, 0x69, 0xDA);
            public override Color MenuItemSelected => Color.FromArgb(0xE8, 0xF1, 0xFB);
            public override Color MenuItemSelectedGradientBegin => Color.FromArgb(0xE8, 0xF1, 0xFB);
            public override Color MenuItemSelectedGradientEnd => Color.FromArgb(0xE8, 0xF1, 0xFB);
            public override Color ToolStripDropDownBackground => Color.White;
            public override Color ImageMarginGradientBegin => Color.FromArgb(0xF6, 0xF8, 0xFA);
            public override Color ImageMarginGradientMiddle => Color.FromArgb(0xF6, 0xF8, 0xFA);
            public override Color ImageMarginGradientEnd => Color.FromArgb(0xF6, 0xF8, 0xFA);
            public override Color SeparatorDark => Color.FromArgb(0xE5, 0xE7, 0xEB);
            public override Color SeparatorLight => Color.Transparent;
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string? pszSubIdList);
    }
}
