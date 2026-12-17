using System;
using System.Drawing;
using System.Windows.Forms;

namespace UsbTraySharer
{
    /// <summary>
    /// 替代旧式 Microsoft.VisualBasic.Interaction.InputBox 的高 DPI 原生输入对话框：
    /// 支持实时校验、一键从剪贴板粘贴，以及配对码自动标准化显示。
    /// </summary>
    internal sealed class PromptDialog : Form
    {
        private readonly TextBox _input;
        private readonly Label _errorLabel;
        private readonly Button _okButton;
        private readonly Func<string, string?>? _validator;

        public string Value => _input.Text.Trim();

        private PromptDialog(string title, string prompt, string initialValue, string? placeholderHint,
            Func<string, string?>? validator, bool showPasteButton)
        {
            _validator = validator;
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            NativeUi.ApplyModernChrome(this);

            Padding = new Padding(14);
            ClientSize = new Size(460, 175);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                AutoSize = true,
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var promptLabel = new Label
            {
                Text = prompt,
                AutoSize = true,
                MaximumSize = new Size(420, 0),
                Margin = new Padding(0, 0, 0, 8),
            };
            layout.Controls.Add(promptLabel, 0, 0);
            layout.SetColumnSpan(promptLabel, 2);

            _input = new TextBox
            {
                Text = initialValue,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Margin = new Padding(0, 2, 6, 4),
            };
            layout.Controls.Add(_input, 0, 1);

            if (showPasteButton)
            {
                var paste = new Button
                {
                    Text = "粘贴",
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Margin = new Padding(0, 0, 0, 4),
                };
                paste.Click += (_, _) =>
                {
                    var text = NativeUi.TryGetClipboardText()?.Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        _input.Text = text;
                        _input.SelectionStart = _input.TextLength;
                    }
                };
                layout.Controls.Add(paste, 1, 1);
            }
            else
            {
                layout.SetColumnSpan(_input, 2);
            }

            _errorLabel = new Label
            {
                Text = placeholderHint ?? "",
                AutoSize = true,
                MaximumSize = new Size(420, 0),
                ForeColor = SystemColors.GrayText,
                Margin = new Padding(0, 2, 0, 10),
            };
            layout.Controls.Add(_errorLabel, 0, 2);
            layout.SetColumnSpan(_errorLabel, 2);

            var buttons = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Right,
                WrapContents = false,
                Margin = new Padding(0),
            };
            _okButton = new Button { Text = "确定", AutoSize = true, MinimumSize = new Size(76, 28) };
            var cancelButton = new Button
            {
                Text = "取消",
                AutoSize = true,
                MinimumSize = new Size(76, 28),
                DialogResult = DialogResult.Cancel,
            };
            buttons.Controls.AddRange(new Control[] { _okButton, cancelButton });
            layout.Controls.Add(buttons, 0, 3);
            layout.SetColumnSpan(buttons, 2);

            Controls.Add(layout);

            _okButton.Click += (_, _) => TryAccept();
            _input.TextChanged += (_, _) => ValidateLive(placeholderHint);
            AcceptButton = _okButton;
            CancelButton = cancelButton;
            Shown += (_, _) =>
            {
                _input.Focus();
                _input.SelectAll();
                ValidateLive(placeholderHint);
            };
        }

        private void ValidateLive(string? hint)
        {
            if (_validator == null) return;
            var text = _input.Text.Trim();
            if (text.Length == 0)
            {
                _errorLabel.ForeColor = SystemColors.GrayText;
                _errorLabel.Text = hint ?? "";
                _okButton.Enabled = false;
                return;
            }
            var error = _validator(text);
            if (error == null)
            {
                _errorLabel.ForeColor = Color.FromArgb(0x1A, 0x7F, 0x37);
                _errorLabel.Text = "格式有效";
                _okButton.Enabled = true;
            }
            else
            {
                _errorLabel.ForeColor = Color.FromArgb(0xCF, 0x22, 0x2E);
                _errorLabel.Text = error;
                _okButton.Enabled = false;
            }
        }

        private void TryAccept()
        {
            var text = _input.Text.Trim();
            if (text.Length == 0) return;
            var error = _validator?.Invoke(text);
            if (error != null)
            {
                _errorLabel.ForeColor = Color.FromArgb(0xCF, 0x22, 0x2E);
                _errorLabel.Text = error;
                return;
            }
            DialogResult = DialogResult.OK;
        }

        public static string? Show(IWin32Window? owner, string title, string prompt, string initialValue = "",
            string? hint = null, Func<string, string?>? validator = null, bool showPasteButton = true)
        {
            using var dialog = new PromptDialog(title, prompt, initialValue, hint, validator, showPasteButton);
            if (owner == null) dialog.StartPosition = FormStartPosition.CenterScreen;
            return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.Value : null;
        }
    }
}
