using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace UsbTraySharer
{
    /// <summary>
    /// 零第三方皮肤控件的原生主控制面板（左键托盘或二次启动唤出，关闭时隐藏回托盘）：
    ///  - 本机 USB 共享（支持多设备同时管理、按序列号区分同型号手机）
    ///  - 远程 USB 设备（局域网 + 跨网络汇总、一键连接/断开/扫描/增删主机）
    ///  - 跨网络连接（配对码管理 + 可视化中继节点编辑）
    ///  - ADB 免驱动共享（支持 USB + 无线手机，0 驱动 0 重启）
    /// </summary>
    internal sealed class MainPanelForm : Form
    {
        private readonly TrayApplicationContext _app;
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill };

        // Tab 1: 本机 USB 共享
        private readonly ListView _localList = new ListView();
        private readonly Label _localBanner = MakeInfoLabel();
        private readonly Button _btnLocalToggle = MakeActionButton("共享所选设备");
        private readonly Button _btnLocalPin = MakeActionButton("设为托盘首选");
        private readonly Button _btnLocalRefresh = MakeActionButton("刷新");
        private readonly Button _btnInstallServer = MakeActionButton("安装 usbipd-win…");

        // Tab 2: 远程 USB 设备
        private readonly ListView _remoteList = new ListView();
        private readonly Label _remoteBanner = MakeInfoLabel();
        private readonly Button _btnRemoteToggle = MakeActionButton("连接 / 断开");
        private readonly Button _btnRemoteScan = MakeActionButton("扫描局域网");
        private readonly Button _btnRemoteAdd = MakeActionButton("添加电脑…");
        private readonly Button _btnRemoteRemove = MakeActionButton("移除主机");
        private readonly Button _btnInstallClient = MakeActionButton("安装驱动…");

        // Tab 3: 跨网络连接
        private readonly Label _tunnelStatusLabel = MakeInfoLabel();
        private readonly TextBox _pairingCodeBox = new TextBox { ReadOnly = true, Width = 170 };
        private readonly Button _btnTunnelToggle = MakeActionButton("启用跨网络连接");
        private readonly Button _btnCopyCode = MakeActionButton("复制配对码");
        private readonly Button _btnInputCode = MakeActionButton("输入配对码…");
        private readonly Button _btnRegenCode = MakeActionButton("生成新配对码");
        private readonly TextBox _relaysBox = new TextBox
        {
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill,
            AcceptsReturn = true,
        };
        private readonly Button _btnSaveRelays = MakeActionButton("保存节点并重连");
        private readonly Button _btnResetRelays = MakeActionButton("恢复默认节点");

        // Tab 4: ADB 免驱动共享
        private readonly Label _adbSummaryLabel = MakeInfoLabel();
        private readonly Button _btnOpenAdb = MakeActionButton("打开 ADB 共享管理…");
        private readonly Button _btnStopAdbShare = MakeActionButton("停止本机 ADB 共享");
        private readonly Button _btnDisconnectAdb = MakeActionButton("断开远程 ADB");

        // 底部栏
        private readonly CheckBox _chkAutoStart = new CheckBox { Text = "开机自动启动", AutoSize = true, Margin = new Padding(4, 6, 12, 4) };
        private readonly Button _btnOpenLogs = MakeActionButton("打开日志目录");
        private readonly Label _footerStatus = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(4, 6, 4, 4),
        };

        private bool _allowClose;
        private bool _updatingCheck;

        public MainPanelForm(TrayApplicationContext app)
        {
            _app = app;
            Text = "U-Share · USB 与手机共享面板";
            StartPosition = FormStartPosition.CenterScreen;
            ShowInTaskbar = true;
            NativeUi.ApplyModernChrome(this);

            ClientSize = new Size(760, 480);
            MinimumSize = new Size(660, 420);
            Padding = new Padding(10);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
            };
            NativeUi.EnableDoubleBuffer(root);
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _tabs.TabPages.Add(BuildLocalTab());
            _tabs.TabPages.Add(BuildRemoteTab());
            _tabs.TabPages.Add(BuildTunnelTab());
            _tabs.TabPages.Add(BuildAdbTab());
            root.Controls.Add(_tabs, 0, 0);
            root.Controls.Add(BuildFooter(), 0, 1);

            Controls.Add(root);
            RefreshView();
        }

        public void ForceClose()
        {
            _allowClose = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnFormClosing(e);
        }

        private TabPage BuildLocalTab()
        {
            var page = new TabPage("本机 USB 共享");
            var layout = MakeTabLayout(page);

            layout.Controls.Add(_localBanner, 0, 0);

            NativeUi.EnableExplorerStyle(_localList);
            _localList.Dock = DockStyle.Fill;
            _localList.MultiSelect = false;
            _localList.Columns.Add("设备名称", 250);
            _localList.Columns.Add("序列号 / VID:PID", 160);
            _localList.Columns.Add("BUSID", 70);
            _localList.Columns.Add("状态", 190);
            _localList.SelectedIndexChanged += (_, _) => UpdateLocalButtons();
            _localList.DoubleClick += (_, _) => ToggleSelectedLocalDevice();
            layout.Controls.Add(_localList, 0, 1);

            var actions = MakeActionBar(_btnLocalToggle, _btnLocalPin, _btnLocalRefresh, _btnInstallServer);
            _btnLocalToggle.Click += (_, _) => ToggleSelectedLocalDevice();
            _btnLocalPin.Click += (_, _) =>
            {
                if (_localList.SelectedItems.Count > 0 && _localList.SelectedItems[0].Tag is UsbDevice dev)
                    _app.SelectTargetDevice(dev);
            };
            _btnLocalRefresh.Click += (_, _) => _app.TriggerLocalRefresh(force: true);
            _btnInstallServer.Click += (_, _) => _app.TriggerInstallServer();
            layout.Controls.Add(actions, 0, 2);
            return page;
        }

        private TabPage BuildRemoteTab()
        {
            var page = new TabPage("远程 USB 设备");
            var layout = MakeTabLayout(page);

            layout.Controls.Add(_remoteBanner, 0, 0);

            NativeUi.EnableExplorerStyle(_remoteList);
            _remoteList.Dock = DockStyle.Fill;
            _remoteList.MultiSelect = false;
            _remoteList.Columns.Add("共享电脑", 200);
            _remoteList.Columns.Add("远程设备", 240);
            _remoteList.Columns.Add("BUSID", 70);
            _remoteList.Columns.Add("状态", 160);
            _remoteList.SelectedIndexChanged += (_, _) => UpdateRemoteButtons();
            _remoteList.DoubleClick += (_, _) => ToggleSelectedRemoteRow();
            layout.Controls.Add(_remoteList, 0, 1);

            var actions = MakeActionBar(_btnRemoteToggle, _btnRemoteScan, _btnRemoteAdd, _btnRemoteRemove, _btnInstallClient);
            _btnRemoteToggle.Click += (_, _) => ToggleSelectedRemoteRow();
            _btnRemoteScan.Click += (_, _) => _app.TriggerRemoteRefresh(scanLan: true, force: true);
            _btnRemoteAdd.Click += (_, _) => _app.TriggerAddHostManually(this);
            _btnRemoteRemove.Click += (_, _) =>
            {
                if (_remoteList.SelectedItems.Count > 0 && _remoteList.SelectedItems[0].Tag is RemoteRow row && !row.IsTunnel)
                {
                    Settings.RemoveRemoteHost(row.Host);
                    _app.TriggerRemoteRefresh(scanLan: false, force: true);
                }
            };
            _btnInstallClient.Click += (_, _) => _app.TriggerInstallClientDriver();
            layout.Controls.Add(actions, 0, 2);
            return page;
        }

        private TabPage BuildTunnelTab()
        {
            var page = new TabPage("跨网络连接");
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(8),
            };
            NativeUi.EnableDoubleBuffer(layout);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            layout.Controls.Add(_tunnelStatusLabel, 0, 0);

            var codeBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 4, 0, 8),
            };
            _pairingCodeBox.Margin = new Padding(0, 4, 8, 4);
            codeBar.Controls.Add(new Label { Text = "配对码：", AutoSize = true, Margin = new Padding(0, 7, 4, 4) });
            codeBar.Controls.Add(_pairingCodeBox);
            codeBar.Controls.Add(_btnTunnelToggle);
            codeBar.Controls.Add(_btnCopyCode);
            codeBar.Controls.Add(_btnInputCode);
            codeBar.Controls.Add(_btnRegenCode);
            layout.Controls.Add(codeBar, 0, 1);

            layout.Controls.Add(new Label
            {
                Text = "公共 / 自建中继节点（每行一条，支持 tcp://、udp://、ws://、wss://、quic://）：",
                AutoSize = true,
                Margin = new Padding(0, 4, 0, 4),
            }, 0, 2);

            _relaysBox.Text = string.Join(Environment.NewLine, Settings.TunnelPeers);
            layout.Controls.Add(_relaysBox, 0, 3);

            var relayActions = MakeActionBar(_btnSaveRelays, _btnResetRelays);
            layout.Controls.Add(relayActions, 0, 4);

            _btnTunnelToggle.Click += (_, _) => _app.TriggerToggleTunnel();
            _btnCopyCode.Click += (_, _) => _app.TriggerCopyPairingCode();
            _btnInputCode.Click += (_, _) => _app.TriggerInputPairingCode(this);
            _btnRegenCode.Click += (_, _) => _app.TriggerRegeneratePairingCode(this);
            _btnSaveRelays.Click += (_, _) => SaveRelays();
            _btnResetRelays.Click += (_, _) =>
            {
                Settings.ResetTunnelPeers();
                _relaysBox.Text = string.Join(Environment.NewLine, Settings.TunnelPeers);
                _app.TriggerRestartTunnelIfRunning();
            };

            page.Controls.Add(layout);
            return page;
        }

        private TabPage BuildAdbTab()
        {
            var page = new TabPage("ADB 免驱动共享");
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(12),
            };
            NativeUi.EnableDoubleBuffer(layout);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            layout.Controls.Add(new Label
            {
                Text = "Android 手机调试推荐方案：直接共享本机已连接的 USB 或无线调试手机，\n" +
                       "两端均无需安装 usbipd-win / usbip-win2 驱动、无需重启电脑、无需 UAC 提权。",
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 12),
            }, 0, 0);

            layout.Controls.Add(_adbSummaryLabel, 0, 1);

            var actions = MakeActionBar(_btnOpenAdb, _btnStopAdbShare, _btnDisconnectAdb);
            _btnOpenAdb.Click += (_, _) => _app.OpenWirelessAdb();
            _btnStopAdbShare.Click += (_, _) => _app.StopAdbSharing();
            _btnDisconnectAdb.Click += (_, _) => _app.DisconnectAdbPeer();
            layout.Controls.Add(actions, 0, 2);

            page.Controls.Add(layout);
            return page;
        }

        private Control BuildFooter()
        {
            var bar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                AutoSize = true,
                Margin = new Padding(0, 8, 0, 0),
            };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            _chkAutoStart.CheckedChanged += (_, _) =>
            {
                if (_updatingCheck) return;
                _app.TriggerSetAutoStart(_chkAutoStart.Checked);
            };
            _btnOpenLogs.Click += (_, _) => OpenLogFolder();

            bar.Controls.Add(_chkAutoStart, 0, 0);
            bar.Controls.Add(_footerStatus, 1, 0);
            bar.Controls.Add(_btnOpenLogs, 2, 0);
            return bar;
        }

        private void SaveRelays()
        {
            var lines = _relaysBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();

            var invalid = lines.Where(l => !EasyTierNetwork.IsValidRelay(l)).ToList();
            if (invalid.Count > 0)
            {
                MessageBox.Show(this, $"以下节点格式无效：\n{string.Join("\n", invalid)}\n\n示例：tcp://example.com:11010",
                    "节点配置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (lines.Count == 0)
            {
                Settings.ResetTunnelPeers();
            }
            else
            {
                Settings.TunnelPeers = lines;
            }
            _relaysBox.Text = string.Join(Environment.NewLine, Settings.TunnelPeers);
            _app.TriggerRestartTunnelIfRunning();
        }

        private void ToggleSelectedLocalDevice()
        {
            if (_localList.SelectedItems.Count == 0) return;
            if (_localList.SelectedItems[0].Tag is UsbDevice device)
                _app.TriggerToggleShareDevice(device);
        }

        private void ToggleSelectedRemoteRow()
        {
            if (_remoteList.SelectedItems.Count == 0) return;
            if (_remoteList.SelectedItems[0].Tag is RemoteRow row && row.BusId != null)
                _app.TriggerToggleRemote(row.Host, row.BusId, row.Imported, row.Label);
        }

        public void RefreshView()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)RefreshView); } catch (ObjectDisposedException) { }
                return;
            }

            RefreshLocalTab();
            RefreshRemoteTab();
            RefreshTunnelTab();
            RefreshAdbTab();

            _updatingCheck = true;
            try { _chkAutoStart.Checked = AutoStart.IsEnabled(); }
            finally { _updatingCheck = false; }

            _footerStatus.Text = _app.SummaryStatus;
        }

        private void RefreshLocalTab()
        {
            var selectedKey = _localList.SelectedItems.Count > 0 && _localList.SelectedItems[0].Tag is UsbDevice sel
                ? sel.UniqueKey
                : null;

            _localBanner.Text = _app.LocalMissing
                ? "本机未安装共享组件（usbipd-win）。若仅共享 Android 手机调试，可直接使用“ADB 免驱动共享”页签。"
                : _app.LocalError ?? "双击或选中设备后点击“共享”，支持同时共享多台设备。";
            _btnInstallServer.Visible = _app.LocalMissing;

            var preferred = _app.CurrentTarget;
            var visible = _app.LocalDevices
                .Where(d => d.HardwareId != null && (d.IsConnected || d.IsBound))
                .OrderByDescending(d => d.IsBound)
                .ThenByDescending(d => d.IsLikelyPhone)
                .ThenByDescending(d => d.IsConnected)
                .ThenBy(d => d.Description, StringComparer.CurrentCulture)
                .ToList();

            _localList.BeginUpdate();
            try
            {
                _localList.Items.Clear();
                foreach (var d in visible)
                {
                    var isPreferred = preferred != null && d.UniqueKey == preferred.UniqueKey;
                    var name = isPreferred ? $"★ {d.Description}" : d.Description;
                    var idCol = d.Serial != null ? $"{d.Serial} ({d.HardwareId})" : (d.HardwareId ?? "");
                    var status = !d.IsConnected ? "未连接（保留共享）"
                        : d.IsAttached ? $"已共享 · {d.ClientIpAddress} 使用中"
                        : d.IsBound ? "已共享 · 等待连接"
                        : d.IsLikelyPhone ? $"未共享（{d.VendorName}）" : "未共享";

                    var item = new ListViewItem(new[] { name, idCol, d.BusId ?? "-", status }) { Tag = d };
                    if (d.IsAttached) item.ForeColor = Color.FromArgb(0x09, 0x69, 0xDA);
                    else if (d.IsBound) item.ForeColor = Color.FromArgb(0x1A, 0x7F, 0x37);
                    _localList.Items.Add(item);

                    if (selectedKey != null && d.UniqueKey == selectedKey)
                        item.Selected = true;
                }
            }
            finally
            {
                _localList.EndUpdate();
            }
            UpdateLocalButtons();
        }

        private void UpdateLocalButtons()
        {
            var dev = _localList.SelectedItems.Count > 0 ? _localList.SelectedItems[0].Tag as UsbDevice : null;
            _btnLocalToggle.Enabled = !_app.LocalBusy && !_app.LocalMissing && dev != null && (dev.IsConnected || dev.IsBound);
            _btnLocalToggle.Text = dev?.IsBound == true ? "取消共享" : "共享所选设备";
            _btnLocalPin.Enabled = !_app.LocalMissing && dev != null;
            _btnLocalRefresh.Enabled = !_app.LocalBusy;
        }

        private void RefreshRemoteTab()
        {
            var selectedRowKey = _remoteList.SelectedItems.Count > 0 && _remoteList.SelectedItems[0].Tag is RemoteRow sr
                ? sr.Key
                : null;

            var snap = _app.RemoteSnapshot;
            _btnInstallClient.Visible = !snap.ClientInstalled;

            if (!snap.ClientInstalled)
                _remoteBanner.Text = "未安装远程 USB 驱动（usbip-win2，装完需重启）。若仅远程调试 Android 手机，可用“ADB 免驱动共享”。";
            else if (snap.ClientError != null)
                _remoteBanner.Text = snap.ClientError;
            else if (_app.RemoteLoading)
                _remoteBanner.Text = "正在刷新远程主机与设备列表…";
            else
                _remoteBanner.Text = snap.TunnelStatus != null
                    ? $"跨网络：{snap.TunnelStatus}　|　双击设备可快速连接或断开。"
                    : "双击远程设备可快速连接或断开。";

            var rows = BuildRemoteRows(snap);
            _remoteList.BeginUpdate();
            try
            {
                _remoteList.Items.Clear();
                foreach (var row in rows)
                {
                    var item = new ListViewItem(new[] { row.HostDisplay, row.Label, row.BusId ?? "-", row.Status }) { Tag = row };
                    if (row.Imported != null) item.ForeColor = Color.FromArgb(0x09, 0x69, 0xDA);
                    else if (row.BusId == null) item.ForeColor = SystemColors.GrayText;
                    _remoteList.Items.Add(item);

                    if (selectedRowKey != null && row.Key == selectedRowKey)
                        item.Selected = true;
                }
            }
            finally
            {
                _remoteList.EndUpdate();
            }
            UpdateRemoteButtons();
        }

        private List<RemoteRow> BuildRemoteRows(RemoteSnapshot snap)
        {
            var rows = new List<RemoteRow>();
            var hosts = snap.Hosts.ToList();
            foreach (var host in snap.Imported.Select(i => i.Host).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!hosts.Any(h => string.Equals(h.Host, host, StringComparison.OrdinalIgnoreCase)))
                {
                    var name = host.StartsWith("tunnel:", StringComparison.Ordinal) ? "跨网络 · 对端已离线" : host;
                    hosts.Add(new RemoteHostInfo(host, name, Array.Empty<RemoteDevice>(), null));
                }
            }

            foreach (var host in hosts)
            {
                var busIds = host.Devices.Select(d => d.BusId)
                    .Concat(snap.Imported.Where(i => string.Equals(i.Host, host.Host, StringComparison.OrdinalIgnoreCase)).Select(i => i.BusId))
                    .Distinct()
                    .ToList();

                if (busIds.Count == 0)
                {
                    var hint = host.Error != null ? $"无法连接：{host.Error}" : "没有共享中的设备";
                    rows.Add(new RemoteRow(host.Host, host.DisplayName, null, $"（{hint}）", "-", null));
                    continue;
                }

                foreach (var busId in busIds)
                {
                    var imported = snap.FindImported(host.Host, busId);
                    var label = _app.ResolveRemoteDeviceLabel(host.Host, busId, imported);
                    var status = imported != null ? $"已连接（端口 {imported.Port}）" : "可连接";
                    rows.Add(new RemoteRow(host.Host, host.DisplayName, busId, label, status, imported));
                }
            }
            return rows;
        }

        private void UpdateRemoteButtons()
        {
            var row = _remoteList.SelectedItems.Count > 0 ? _remoteList.SelectedItems[0].Tag as RemoteRow : null;
            _btnRemoteToggle.Enabled = !_app.RemoteBusy && _app.RemoteSnapshot.ClientInstalled && row?.BusId != null;
            _btnRemoteToggle.Text = row?.Imported != null ? "断开远程设备" : "连接远程设备";
            _btnRemoteRemove.Enabled = row != null && !row.IsTunnel;
            _btnRemoteScan.Enabled = !_app.RemoteLoading && !_app.RemoteBusy;
        }

        private void RefreshTunnelTab()
        {
            var code = Settings.PairingCode;
            var enabled = Settings.TunnelEnabled && code != null;
            _pairingCodeBox.Text = code != null ? EasyTierNetwork.FormatPairingCode(code) : "（尚未生成）";
            _tunnelStatusLabel.Text = $"当前状态：{_app.GetTunnelStatusText()}";
            _btnTunnelToggle.Text = enabled ? "停用跨网络连接" : "启用跨网络连接";
            _btnCopyCode.Enabled = code != null;
            _btnRegenCode.Enabled = code != null;
        }

        private void RefreshAdbTab()
        {
            var shared = _app.AdbSession.SharedDevice;
            var connected = _app.AdbSession.ConnectedDevice;
            var lines = new List<string>
            {
                shared != null ? $"• 本机共享中：{shared.ListLabel}" : "• 本机共享：未开启",
                connected != null ? $"• 远程接入中：{connected.DisplayName}（Android Studio / adb 可直接使用）" : "• 远程接入：未连接",
            };
            _adbSummaryLabel.Text = string.Join(Environment.NewLine, lines);
            _btnStopAdbShare.Enabled = shared != null;
            _btnDisconnectAdb.Enabled = connected != null;
        }

        private static void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(AppLog.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppLog.LogDirectory}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppLog.Warn("UI", "打开日志目录失败", ex);
            }
        }

        private static TableLayoutPanel MakeTabLayout(TabPage page)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Padding = new Padding(8),
            };
            NativeUi.EnableDoubleBuffer(layout);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.Controls.Add(layout);
            return layout;
        }

        private static FlowLayoutPanel MakeActionBar(params Button[] buttons)
        {
            var bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 8, 0, 0),
            };
            bar.Controls.AddRange(buttons);
            return bar;
        }

        private static Label MakeInfoLabel() => new Label
        {
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 8),
        };

        private static Button MakeActionButton(string text) => new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(80, 28),
            Margin = new Padding(0, 0, 6, 4),
        };

        private sealed class RemoteRow
        {
            public RemoteRow(string host, string hostDisplay, string? busId, string label, string status, ImportedDevice? imported)
            {
                Host = host;
                HostDisplay = hostDisplay;
                BusId = busId;
                Label = label;
                Status = status;
                Imported = imported;
            }

            public string Host { get; }
            public string HostDisplay { get; }
            public string? BusId { get; }
            public string Label { get; }
            public string Status { get; }
            public ImportedDevice? Imported { get; }
            public bool IsTunnel => Host.StartsWith("tunnel:", StringComparison.Ordinal);
            public string Key => $"{Host}|{BusId ?? ""}";
        }
    }
}
