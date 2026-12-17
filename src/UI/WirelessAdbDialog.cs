using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsbTraySharer
{
    /// <summary>免驱动 ADB 共享管理窗口：支持将本机 USB 或无线调试手机直接跨网共享给远端开发机，无需安装 USB/IP 驱动。</summary>
    internal sealed class WirelessAdbDialog : Form
    {
        private readonly EasyTierNetwork _tunnel;
        private readonly WirelessAdbSession _session;
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill };

        private readonly ComboBox _localDevices = MakeDeviceList();
        private readonly Label _localListStatus = MakeLabel();
        private readonly Label _shareStatus = MakeLabel();
        private readonly Button _refreshLocal = MakeButton("刷新");
        private readonly Button _addPhone = MakeButton("添加无线手机…");
        private readonly Button _share = MakeButton("共享");
        private readonly Button _stopShare = MakeButton("停止共享");

        private readonly ComboBox _remoteDevices = MakeDeviceList();
        private readonly Label _remoteListStatus = MakeLabel();
        private readonly Label _connectionStatus = MakeLabel();
        private readonly Button _refreshRemote = MakeButton("刷新");
        private readonly Button _connect = MakeButton("连接");
        private readonly Button _cancelConnect = MakeButton("中止连接");
        private readonly Button _disconnect = MakeButton("断开");

        private CancellationTokenSource? _connectCts;
        private bool _localLoaded;
        private bool _remoteLoaded;
        private bool _loadingLocal;
        private bool _loadingRemote;
        private bool _addingPhone;
        private bool _connecting;
        private int _connectionAttempt;
        private string? _adbExecutable;

        public WirelessAdbDialog(EasyTierNetwork tunnel, WirelessAdbSession session)
        {
            _tunnel = tunnel;
            _session = session;
            _adbExecutable = Settings.AdbExecutable;

            Text = "ADB 免驱动共享（支持 USB / 无线手机）";
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = true;
            MaximizeBox = false;
            ShowInTaskbar = true;
            NativeUi.ApplyModernChrome(this);

            ClientSize = new Size(640, 310);
            MinimumSize = new Size(560, 290);
            Padding = new Padding(10);

            _tabs.TabPages.Add(BuildShareTab());
            _tabs.TabPages.Add(BuildRemoteTab());
            Controls.Add(_tabs);
            if (_session.PeerAddress != null && _session.SharedDevice == null)
                _tabs.SelectedIndex = 1;
            _tabs.Selecting += (_, e) => e.Cancel = _connecting || _addingPhone;
            _tabs.SelectedIndexChanged += async (_, _) => await LoadSelectedTabAsync();
            Shown += async (_, _) => await LoadSelectedTabAsync();
            _session.ConnectionLost += OnConnectionLost;
            Disposed += (_, _) =>
            {
                _session.ConnectionLost -= OnConnectionLost;
                _connectCts?.Cancel();
                _connectCts?.Dispose();
            };

            UpdateShareStatus();
            UpdateLocalControls();
            ShowCurrentRelay();
            UpdateRemoteControls();
        }

        private TabPage BuildShareTab()
        {
            var page = new TabPage("共享本机手机");
            var layout = MakeLayout(page);
            AddWide(layout, MakeLabel("选择本机 adb 已识别的手机（USB 直连或无线调试均可，两端免装 USB/IP 驱动）。"), 0);
            AddDeviceRow(layout, _localDevices, _refreshLocal);
            AddWide(layout, _localListStatus, 2);
            AddWide(layout, MakeButtons(_addPhone, _share, _stopShare), 3);
            AddWide(layout, _shareStatus, 4);

            _localDevices.DisplayMember = nameof(AdbWirelessDevice.ListLabel);
            _localDevices.SelectedIndexChanged += (_, _) => UpdateLocalControls();
            _refreshLocal.Click += async (_, _) => await RefreshLocalDevicesAsync();
            _addPhone.Click += async (_, _) => await AddPhoneAsync();
            _share.Click += (_, _) => ShareSelectedDevice();
            _stopShare.Click += (_, _) =>
            {
                _session.StopSharing();
                UpdateShareStatus();
                UpdateLocalControls();
            };
            return page;
        }

        private TabPage BuildRemoteTab()
        {
            var page = new TabPage("使用远程手机");
            var layout = MakeLayout(page);
            AddWide(layout, MakeLabel("连接后无需任何虚拟 USB 驱动，直接在 Android Studio / adb / scrcpy 中选择该手机。"), 0);
            AddDeviceRow(layout, _remoteDevices, _refreshRemote);
            AddWide(layout, _remoteListStatus, 2);
            _cancelConnect.Visible = false;
            AddWide(layout, MakeButtons(_connect, _cancelConnect, _disconnect), 3);
            AddWide(layout, _connectionStatus, 4);

            _remoteDevices.DisplayMember = nameof(RemoteDeviceOption.DisplayName);
            _remoteDevices.SelectedIndexChanged += (_, _) => UpdateRemoteControls();
            _refreshRemote.Click += async (_, _) => await RefreshRemoteDevicesAsync();
            _connect.Click += async (_, _) => await ConnectRemoteAsync();
            _cancelConnect.Click += (_, _) =>
            {
                _connectionStatus.Text = "正在中止连接…";
                _connectCts?.Cancel();
            };
            _disconnect.Click += (_, _) =>
            {
                if (_connecting) return;
                _session.DisconnectPeer();
                ShowCurrentRelay();
                UpdateRemoteControls();
            };
            return page;
        }

        private Task LoadSelectedTabAsync()
        {
            if (IsDisposed) return Task.CompletedTask;
            if (_tabs.SelectedIndex == 0 && !_localLoaded) return RefreshLocalDevicesAsync();
            if (_tabs.SelectedIndex == 1 && !_remoteLoaded) return RefreshRemoteDevicesAsync();
            return Task.CompletedTask;
        }

        private async Task AddPhoneAsync()
        {
            if (_loadingLocal || _connecting || _addingPhone) return;
            _addingPhone = true;
            UpdateLocalControls();
            UpdateRemoteControls();
            string? endpoint = null;
            try
            {
                using var dialog = new PhoneConnectionDialog(ResolveAdbExecutableAsync);
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    endpoint = dialog.ConnectedEndpoint?.ToString();
            }
            finally
            {
                _addingPhone = false;
                if (!IsDisposed)
                {
                    UpdateLocalControls();
                    UpdateRemoteControls();
                }
            }
            if (endpoint != null && !IsDisposed)
                await RefreshLocalDevicesAsync(endpoint);
        }

        private async Task RefreshLocalDevicesAsync(string? preferredSerial = null)
        {
            if (_loadingLocal || _connecting || _addingPhone) return;
            var selected = (_localDevices.SelectedItem as AdbWirelessDevice)?.Serial ?? _session.SharedDevice?.Serial;
            _loadingLocal = true;
            UpdateLocalControls();
            _localListStatus.Text = "正在查找本机 ADB 设备（USB / 无线）…";
            try
            {
                var devices = await _session.GetLocalDevicesAsync();
                if (IsDisposed) return;
                _localDevices.BeginUpdate();
                try
                {
                    _localDevices.Items.Clear();
                    var preferredIndex = -1;
                    var selectedIndex = -1;
                    foreach (var device in devices.OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase))
                    {
                        var index = _localDevices.Items.Add(device);
                        if (StringComparer.Ordinal.Equals(device.Serial, preferredSerial))
                            preferredIndex = index;
                        if (StringComparer.Ordinal.Equals(device.Serial, selected))
                            selectedIndex = index;
                    }
                    if (preferredIndex >= 0)
                        _localDevices.SelectedIndex = preferredIndex;
                    else if (selectedIndex >= 0)
                        _localDevices.SelectedIndex = selectedIndex;
                    else if ((preferredSerial != null || selected == null) && _localDevices.Items.Count == 1)
                        _localDevices.SelectedIndex = 0;
                }
                finally
                {
                    _localDevices.EndUpdate();
                }

                _localListStatus.Text = devices.Count == 0
                    ? "暂无在线 ADB 设备。可插入开启 USB 调试的手机，或点下方“添加无线手机…”。"
                    : $"共检测到 {devices.Count} 台在线设备。";
                _localLoaded = true;
                UpdateShareStatus();
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _localDevices.Items.Clear();
                    _localListStatus.Text = $"读取本机设备失败。{ex.Message}";
                    UpdateShareStatus();
                }
            }
            finally
            {
                _loadingLocal = false;
                if (!IsDisposed) UpdateLocalControls();
            }
        }

        private void ShareSelectedDevice()
        {
            if (_loadingLocal || _connecting || _addingPhone || !_tunnel.IsRunning ||
                _localDevices.SelectedItem is not AdbWirelessDevice device) return;
            try
            {
                _session.Share(device);
                UpdateShareStatus();
            }
            catch (Exception ex)
            {
                var active = _session.SharedDevice;
                _shareStatus.Text = $"共享 {device.DisplayName} 失败。{ex.Message}";
                if (active != null)
                    _shareStatus.Text += $"\n当前共享设备仍为 {active.DisplayName}。";
            }
            UpdateLocalControls();
        }

        private void UpdateLocalControls()
        {
            var canSelect = !_loadingLocal && !_connecting && !_addingPhone;
            var shared = _session.SharedDevice;
            _refreshLocal.Enabled = canSelect;
            _addPhone.Enabled = canSelect;
            _localDevices.Enabled = canSelect && _localDevices.Items.Count > 0;
            _share.Enabled = canSelect && _tunnel.IsRunning && _localDevices.SelectedItem is AdbWirelessDevice device &&
                             !StringComparer.Ordinal.Equals(shared?.Serial, device.Serial);
            _stopShare.Enabled = !_connecting && !_addingPhone && shared != null;
        }

        private void UpdateShareStatus() =>
            _shareStatus.Text = _session.SharedDevice is AdbWirelessDevice shared
                ? $"当前共享设备：{shared.ListLabel}。"
                : _tunnel.IsRunning ? "未共享设备。" : "请先在主面板或托盘中启用“跨网络连接”，再共享设备。";

        private async Task RefreshRemoteDevicesAsync()
        {
            if (_loadingRemote || _connecting || _addingPhone) return;
            if (!_tunnel.IsRunning)
            {
                _remoteDevices.Items.Clear();
                _remoteListStatus.Text = "请先在主面板或托盘中启用跨网络连接。";
                _remoteLoaded = true;
                UpdateRemoteControls();
                return;
            }
            var current = _remoteDevices.SelectedItem as RemoteDeviceOption;
            var address = current?.Peer.MappedAddress ?? _session.PeerAddress;
            var selection = RemoteDeviceKey(current?.Device ?? _session.ConnectedDevice);
            _loadingRemote = true;
            UpdateRemoteControls();
            _remoteListStatus.Text = "正在查找共享设备…";
            try
            {
                var (peers, _) = await _tunnel.GetPeersAsync(forceRefresh: true);
                if (IsDisposed) return;
                var found = await Task.WhenAll(peers.Select(QueryRemoteDeviceAsync));
                if (IsDisposed) return;
                _remoteDevices.BeginUpdate();
                try
                {
                    _remoteDevices.Items.Clear();
                    foreach (var option in found.Select(entry => entry.Option).OfType<RemoteDeviceOption>()
                                 .OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase))
                    {
                        var index = _remoteDevices.Items.Add(option);
                        if (option.Peer.MappedAddress.Equals(address) &&
                            StringComparer.Ordinal.Equals(RemoteDeviceKey(option.Device), selection))
                            _remoteDevices.SelectedIndex = index;
                    }
                    if (address == null && _remoteDevices.Items.Count == 1)
                        _remoteDevices.SelectedIndex = 0;
                }
                finally
                {
                    _remoteDevices.EndUpdate();
                }

                var failures = found.Count(entry => entry.Failed);
                var listStatus = peers.Count == 0
                    ? "未发现其他电脑，请检查跨网络连接。"
                    : _remoteDevices.Items.Count == 0 ? "暂无可连接的共享设备。" : "";
                if (failures != 0)
                    listStatus += $"有 {failures} 台电脑的共享状态暂不可查询。";
                _remoteListStatus.Text = listStatus;
                _remoteLoaded = true;
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    _remoteDevices.Items.Clear();
                    _remoteListStatus.Text = $"查找共享设备失败。{ex.Message}";
                }
            }
            finally
            {
                _loadingRemote = false;
                if (!IsDisposed) UpdateRemoteControls();
            }
        }

        private static string? RemoteDeviceKey(AdbWirelessDevice? device)
        {
            if (device == null) return null;
            return string.IsNullOrEmpty(device.ShareId) ? device.Serial : device.ShareId;
        }

        private async Task<(RemoteDeviceOption? Option, bool Failed)> QueryRemoteDeviceAsync(TunnelPeer peer)
        {
            try
            {
                var device = await _session.GetSharedDeviceAsync(peer).ConfigureAwait(false);
                return (device != null ? new RemoteDeviceOption(peer, device) : null, false);
            }
            catch (Exception)
            {
                return (null, true);
            }
        }

        private void UpdateRemoteControls()
        {
            var canSelect = !_loadingRemote && !_connecting && !_addingPhone;
            _refreshRemote.Enabled = canSelect;
            _remoteDevices.Enabled = canSelect && _remoteDevices.Items.Count > 0;
            _connect.Enabled = canSelect && _tunnel.IsRunning && _remoteDevices.SelectedItem is RemoteDeviceOption;
            _cancelConnect.Visible = _connecting;
            _cancelConnect.Enabled = _connecting;
            _disconnect.Enabled = !_connecting && !_addingPhone && _session.PeerAddress != null;
        }

        private async Task ConnectRemoteAsync()
        {
            if (_connecting || _addingPhone || _loadingRemote || !_tunnel.IsRunning ||
                _remoteDevices.SelectedItem is not RemoteDeviceOption option) return;
            _connecting = true;
            _connectCts = new CancellationTokenSource();
            var token = _connectCts.Token;
            var attempt = ++_connectionAttempt;
            var previousStatus = _connectionStatus.Text;
            _connectionStatus.Text = "正在查找 Android SDK Platform-Tools…";
            UpdateRemoteControls();
            UpdateLocalControls();
            try
            {
                var executable = await ResolveAdbExecutableAsync(this);
                if (IsDisposed) return;
                if (executable == null)
                {
                    _connectionStatus.Text = previousStatus;
                    return;
                }
                _connectionStatus.Text = $"正在连接 {option.DisplayName}…";
                var progress = new Progress<string>(message =>
                {
                    if (!IsDisposed && _connecting && attempt == _connectionAttempt)
                        _connectionStatus.Text = $"{option.DisplayName}　{message}";
                });
                await _session.ConnectAsync(option.Peer, option.Device, executable, progress, token);
                if (!IsDisposed) _connectionStatus.Text = $"已连接 {option.DisplayName}。";
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed) _connectionStatus.Text = "已中止连接。";
            }
            catch (Exception ex)
            {
                if (!IsDisposed)
                {
                    var active = _session.ConnectedDevice;
                    _connectionStatus.Text = $"连接 {option.DisplayName} 失败。{ex.Message}";
                    if (active != null)
                        _connectionStatus.Text += $"\n当前转发仍指向 {active.DisplayName}。";
                }
            }
            finally
            {
                _connectCts?.Dispose();
                _connectCts = null;
                _connecting = false;
                if (!IsDisposed)
                {
                    UpdateLocalControls();
                    UpdateRemoteControls();
                }
            }
        }

        private async Task<string?> ResolveAdbExecutableAsync(IWin32Window owner)
        {
            if (File.Exists(_adbExecutable)) return _adbExecutable;
            var executable = await Task.Run(AdbClient.FindExecutable);
            if (IsDisposed) return null;
            if (executable == null)
            {
                executable = SelectAdbExecutable(owner);
                if (executable != null) Settings.AdbExecutable = executable;
            }
            _adbExecutable = executable;
            return _adbExecutable;
        }

        private static string? SelectAdbExecutable(IWin32Window owner)
        {
            using var picker = new OpenFileDialog
            {
                Title = "在 Android SDK 的 platform-tools 目录中选择 adb.exe",
                Filter = "Android Debug Bridge (adb.exe)|adb.exe",
                CheckFileExists = true,
                RestoreDirectory = true,
            };
            if (picker.ShowDialog(owner) != DialogResult.OK) return null;
            if (!string.Equals(Path.GetFileName(picker.FileName), "adb.exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 Android SDK 的 platform-tools 目录中的 adb.exe。");
            return picker.FileName;
        }

        private void OnConnectionLost()
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke((Action)OnConnectionLost); } catch (ObjectDisposedException) { }
                return;
            }
            if (_connecting) return;
            _connectionStatus.Text = "共享设备已离线。";
            UpdateRemoteControls();
        }

        private void ShowCurrentRelay() =>
            _connectionStatus.Text = _session.ConnectedDevice is AdbWirelessDevice device
                ? $"{device.DisplayName} 的转发仍在运行。"
                : "未连接远程设备。";

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_connecting) _connectCts?.Cancel();
            if (_addingPhone && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
            base.OnFormClosing(e);
        }

        private sealed class RemoteDeviceOption
        {
            public RemoteDeviceOption(TunnelPeer peer, AdbWirelessDevice device)
            {
                Peer = peer;
                Device = device;
            }

            public TunnelPeer Peer { get; }
            public AdbWirelessDevice Device { get; }
            public string DisplayName => $"{Device.DisplayName}（{Peer.MachineName}）";
        }

        private static TableLayoutPanel MakeLayout(TabPage page)
        {
            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                Padding = new Padding(10),
                ColumnCount = 3,
            };
            NativeUi.EnableDoubleBuffer(layout);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            page.Controls.Add(layout);
            return layout;
        }

        private static void AddDeviceRow(TableLayoutPanel layout, ComboBox field, Button refresh)
        {
            layout.Controls.Add(MakeLabel("设备"), 0, 1);
            layout.Controls.Add(field, 1, 1);
            layout.Controls.Add(refresh, 2, 1);
        }

        private static void AddWide(TableLayoutPanel layout, Control control, int row)
        {
            layout.Controls.Add(control, 0, row);
            layout.SetColumnSpan(control, 3);
            if (control is Label label)
            {
                var lastWidth = -1;
                layout.SizeChanged += (_, _) =>
                {
                    var width = Math.Max(120, layout.ClientSize.Width - layout.Padding.Horizontal - label.Margin.Horizontal - 4);
                    if (width != lastWidth)
                    {
                        lastWidth = width;
                        label.MaximumSize = new Size(width, 0);
                    }
                };
            }
        }

        private static FlowLayoutPanel MakeButtons(params Button[] buttons)
        {
            var panel = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
            };
            panel.Controls.AddRange(buttons);
            return panel;
        }

        private static ComboBox MakeDeviceList() => new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            AccessibleName = "设备",
        };

        private static Label MakeLabel(string text = "") =>
            new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 6) };

        private static Button MakeButton(string text) =>
            new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(72, 28) };
    }
}
