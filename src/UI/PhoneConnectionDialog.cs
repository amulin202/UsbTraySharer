using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsbTraySharer
{
    internal sealed class PhoneConnectionDialog : Form
    {
        private readonly Func<IWin32Window, Task<string?>> _resolveAdbExecutable;
        private readonly TextBox _endpoint = new TextBox { AccessibleName = "IP 地址和端口" };
        private readonly TextBox _pairingPort = new TextBox { AccessibleName = "配对端口" };
        private readonly TextBox _pairingCode = new TextBox { AccessibleName = "6 位配对码" };
        private readonly CheckBox _maskCode = new CheckBox { Text = "隐藏配对码", AutoSize = true, Checked = false };
        private readonly Label _status = MakeLabel("");
        private readonly Button _connect = new Button { Text = "连接", AutoSize = true, MinimumSize = new Size(76, 28) };
        private readonly Button _cancel = new Button { Text = "取消", AutoSize = true, MinimumSize = new Size(76, 28) };
        private CancellationTokenSource? _connectCts;
        private bool _connecting;
        private int _attempt;

        public IPEndPoint? ConnectedEndpoint { get; private set; }

        public PhoneConnectionDialog(Func<IWin32Window, Task<string?>> resolveAdbExecutable)
        {
            _resolveAdbExecutable = resolveAdbExecutable;
            Text = "添加无线调试手机";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            NativeUi.ApplyModernChrome(this);

            Padding = new Padding(12);
            ClientSize = new Size(520, 290);

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
            NativeUi.EnableDoubleBuffer(layout);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            AddWide(layout, MakeLabel("在手机上打开「开发者选项 → 无线调试」，填写主页面显示的 IP 地址和端口。"), 0);
            AddField(layout, "IP 地址和端口", _endpoint, 1);
            AddWide(layout, MakeLabel(
                "首次配对时，打开手机上的「使用配对码配对设备」，填写该页面的配对端口和 6 位配对码。\n" +
                "这台电脑已配对过时，下面两项可留空。"), 2);
            AddField(layout, "配对端口（选填）", _pairingPort, 3);
            AddField(layout, "6 位配对码（选填）", _pairingCode, 4);

            _maskCode.CheckedChanged += (_, _) => _pairingCode.UseSystemPasswordChar = _maskCode.Checked;
            layout.Controls.Add(_maskCode, 1, 5);
            AddWide(layout, _status, 6);

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Right,
                WrapContents = false,
            };
            buttons.Controls.AddRange(new Control[] { _connect, _cancel });
            layout.Controls.Add(buttons, 0, 7);
            layout.SetColumnSpan(buttons, 2);
            Controls.Add(layout);

            _connect.Click += async (_, _) => await ConnectAsync();
            _cancel.Click += (_, _) => HandleCancel();
            AcceptButton = _connect;
            CancelButton = _cancel;
        }

        private void HandleCancel()
        {
            if (_connecting)
            {
                _status.Text = "正在取消连接…";
                _connectCts?.Cancel();
                return;
            }
            DialogResult = DialogResult.Cancel;
        }

        private async Task ConnectAsync()
        {
            if (_connecting) return;
            IPEndPoint endpoint;
            int? pairingPort;
            var code = _pairingCode.Text.Trim();
            try
            {
                endpoint = AdbClient.ParsePhoneEndpoint(_endpoint.Text.Trim());
                pairingPort = ParsePairingPort(_pairingPort.Text.Trim(), code);
            }
            catch (ArgumentException ex)
            {
                _status.ForeColor = Color.FromArgb(0xCF, 0x22, 0x2E);
                _status.Text = ex.Message;
                return;
            }

            _status.ForeColor = SystemColors.ControlText;
            SetConnecting(true);
            var attempt = ++_attempt;
            var attemptedAdb = false;
            _connectCts = new CancellationTokenSource();
            var token = _connectCts.Token;
            _status.Text = "正在查找 Android SDK Platform-Tools…";
            try
            {
                var executable = await _resolveAdbExecutable(this);
                if (IsDisposed) return;
                if (executable == null)
                {
                    _status.Text = "请选择 adb.exe 后重试。";
                    return;
                }

                var progress = new Progress<string>(message =>
                {
                    if (!IsDisposed && _connecting && attempt == _attempt)
                        _status.Text = HideCode(message, code);
                });
                attemptedAdb = true;
                await AdbClient.ConnectPhoneAsync(executable, endpoint, pairingPort,
                    pairingPort.HasValue ? code : null, progress, token);
                ConnectedEndpoint = endpoint;
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) _status.Text = "已取消连接。";
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _status.ForeColor = Color.FromArgb(0xCF, 0x22, 0x2E);
                    _status.Text = HideCode(ex.Message, code);
                }
            }
            finally
            {
                _connectCts?.Dispose();
                _connectCts = null;
                if (!IsDisposed)
                {
                    if (attemptedAdb) _pairingCode.Clear();
                    SetConnecting(false);
                }
            }

            if (!IsDisposed && ConnectedEndpoint != null)
                DialogResult = DialogResult.OK;
        }

        private static int? ParsePairingPort(string port, string code)
        {
            if (port.Length == 0 && code.Length == 0) return null;
            if (port.Length == 0 || code.Length == 0)
                throw new ArgumentException("首次配对需要同时填写配对端口和 6 位配对码。");
            if (port.Length > 5 || !IsAsciiDigits(port) ||
                !int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
                value is < 1 or > 65535)
                throw new ArgumentException("请填写手机配对页面上 1 到 65535 之间的端口号。");
            if (code.Length != 6 || !IsAsciiDigits(code))
                throw new ArgumentException("配对码应为 6 位半角数字。");
            return value;
        }

        private static bool IsAsciiDigits(string value) => value.All(c => c is >= '0' and <= '9');

        private static string HideCode(string message, string code) =>
            code.Length == 0 ? message : message.Replace(code, "••••••");

        private void SetConnecting(bool connecting)
        {
            _connecting = connecting;
            _connect.Enabled = _endpoint.Enabled = _pairingPort.Enabled = _pairingCode.Enabled = _maskCode.Enabled = !connecting;
            _cancel.Text = connecting ? "中止" : "取消";
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_connecting)
                _connectCts?.Cancel();
            base.OnFormClosing(e);
        }

        private static Label MakeLabel(string text) =>
            new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 5, 3, 5) };

        private static void AddField(TableLayoutPanel layout, string label, TextBox field, int row)
        {
            layout.Controls.Add(MakeLabel(label), 0, row);
            field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            layout.Controls.Add(field, 1, row);
        }

        private static void AddWide(TableLayoutPanel layout, Label label, int row)
        {
            layout.Controls.Add(label, 0, row);
            layout.SetColumnSpan(label, 2);
            var lastWidth = -1;
            layout.SizeChanged += (_, _) =>
            {
                var targetWidth = Math.Max(120, layout.ClientSize.Width - layout.Padding.Horizontal - label.Margin.Horizontal - 4);
                if (targetWidth != lastWidth)
                {
                    lastWidth = targetWidth;
                    label.MaximumSize = new Size(targetWidth, 0);
                }
            };
        }
    }
}
