using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UsbTraySharer
{
    /// <summary>
    /// 托盘生命周期、原生主面板与菜单调度：
    ///  - 全异步后台查询，避免阻塞 UI 线程；
    ///  - 严格释放菜单项、字体、定时器、监听与子进程（含重写 Dispose 和系统注销清理）；
    ///  - 左键打开零皮肤原生主面板，右键保留高频快捷菜单。
    /// </summary>
    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private const string AppTitle = "USB 共享";
        private const int BalloonMs = 5000;
        private const int MaxTrayTextLength = 63; // .NET Framework 中 NotifyIcon.Text 的上限
        private const int ActivePollMs = 30_000;
        private const int IdlePollMs = 90_000;
        private static readonly TimeSpan RefreshCooldown = TimeSpan.FromSeconds(3);

        private readonly SynchronizationContext _uiContext;
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _openPanelItem;
        private readonly ToolStripMenuItem _shareItem;
        private readonly ToolStripMenuItem _deviceMenu;
        private readonly ToolStripMenuItem _installServerItem;
        private readonly ToolStripMenuItem _remoteMenu;
        private readonly ToolStripMenuItem _tunnelMenu;
        private readonly ToolStripMenuItem _autostartItem;
        private readonly DeviceChangeWatcher _watcher;
        private readonly System.Windows.Forms.Timer _pollTimer;
        private readonly System.Windows.Forms.Timer _tunnelProbeTimer;
        private readonly IDisposable? _infoServer;
        private readonly IDisposable? _lanResponder;
        private readonly TrayIcons _icons = new TrayIcons();
        private readonly EventWaitHandle? _activateEvent;
        private readonly RegisteredWaitHandle? _activateWait;

        private IReadOnlyList<UsbDevice> _devices = Array.Empty<UsbDevice>();
        private string? _error;
        private bool _localMissing;
        private bool _busy;
        private bool _refreshing;
        private bool _refreshPending;
        private DateTime _lastLocalRefreshUtc = DateTime.MinValue;

        // “使用远程设备”
        private RemoteSnapshot _remote = RemoteSnapshot.Empty;
        private readonly Dictionary<string, RemoteDevice> _remoteLabels = new Dictionary<string, RemoteDevice>(StringComparer.OrdinalIgnoreCase);
        private bool _remoteLoading;
        private bool _remotePending;
        private bool _remotePendingScanLan;
        private bool _remoteBusy;
        private bool _lanScanned;
        private DateTime _lastRemoteRefreshUtc = DateTime.MinValue;
        private Font? _boldFont;

        // 跨网络连接（EasyTier）与免驱动 ADB
        private readonly EasyTierNetwork _tunnel = new EasyTierNetwork();
        private readonly Dictionary<string, TunnelRelay> _relays = new Dictionary<string, TunnelRelay>(StringComparer.OrdinalIgnoreCase);
        private readonly WirelessAdbSession _wirelessAdb;
        private string? _tunnelError;
        private int _tunnelProbeTicks;
        private bool _tunnelStarting;

        // 单实例窗口
        private MainPanelForm? _mainPanel;
        private WirelessAdbDialog? _adbDialog;
        private bool _disposed;

        // 供 MainPanelForm 只读展示
        internal IReadOnlyList<UsbDevice> LocalDevices => Volatile.Read(ref _devices);
        internal bool LocalMissing => _localMissing;
        internal string? LocalError => _error;
        internal bool LocalBusy => _busy;
        internal UsbDevice? CurrentTarget => ResolveTarget();
        internal RemoteSnapshot RemoteSnapshot => _remote;
        internal bool RemoteLoading => _remoteLoading;
        internal bool RemoteBusy => _remoteBusy;
        internal WirelessAdbSession AdbSession => _wirelessAdb;
        internal string SummaryStatus => _statusItem.Text;

        public TrayApplicationContext()
        {
            _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            _wirelessAdb = new WirelessAdbSession(() => _tunnel.IsRunning ? _tunnel.Socks : null);
            _wirelessAdb.StateChanged += () => PostToUi(UpdateUi);
            _tunnel.UnexpectedExit += code => PostToUi(() => OnTunnelUnexpectedExit(code));
            _icons.IconsInvalidated += (_, _) => PostToUi(UpdateUi);

            _boldFont = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold);
            _statusItem = new ToolStripMenuItem("正在读取设备…") { Enabled = false };
            _openPanelItem = new ToolStripMenuItem("打开控制面板…") { Font = _boldFont };
            _openPanelItem.Click += (_, _) => ShowMainPanel();

            _shareItem = new ToolStripMenuItem("共享此设备");
            _shareItem.Click += (_, _) => FireAndForget(ToggleShareTargetAsync);

            _deviceMenu = new ToolStripMenuItem("选择要共享的设备");

            _installServerItem = new ToolStripMenuItem("安装共享组件（usbipd-win）…") { Visible = false };
            _installServerItem.Click += (_, _) => TriggerInstallServer();

            _remoteMenu = new ToolStripMenuItem("使用远程设备");
            _remoteMenu.DropDownOpening += (_, _) =>
                TriggerRemoteRefresh(scanLan: !_lanScanned && Settings.RemoteHosts.Count == 0, force: false);
            RebuildRemoteMenu();

            _tunnelMenu = new ToolStripMenuItem("跨网络连接");
            _tunnelMenu.DropDownOpening += (_, _) => RebuildTunnelMenu();
            RebuildTunnelMenu();

            _autostartItem = new ToolStripMenuItem("开机启动");
            _autostartItem.Click += (_, _) => TriggerSetAutoStart(!AutoStart.IsEnabled());

            _menu = new ContextMenuStrip { Renderer = NativeUi.CreateCleanMenuRenderer() };
            _menu.Font = SystemFonts.MessageBoxFont;
            _menu.Items.Add(_statusItem);
            _menu.Items.Add(_openPanelItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_shareItem);
            _menu.Items.Add(_deviceMenu);
            _menu.Items.Add(_installServerItem);
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_remoteMenu);
            _menu.Items.Add(_tunnelMenu);
            _menu.Items.Add("ADB 免驱动共享（USB / 无线）…", null, (_, _) => OpenWirelessAdb());
            _menu.Items.Add(new ToolStripSeparator());
            _menu.Items.Add(_autostartItem);
            _menu.Items.Add("退出", null, (_, _) => FireAndForget(ExitApplicationAsync));
            // 先显示缓存快照，冷却过期时后台刷新
            _menu.Opening += (_, _) => TriggerLocalRefresh(force: false);

            _tray = new NotifyIcon
            {
                Icon = _icons.Get(TrayState.Idle),
                Text = AppTitle,
                ContextMenuStrip = _menu,
                Visible = true,
            };
            _tray.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left) ShowMainPanel();
            };

            _watcher = new DeviceChangeWatcher();
            _watcher.DevicesChanged += (_, _) => TriggerLocalRefresh(force: true);

            _pollTimer = new System.Windows.Forms.Timer { Interval = ActivePollMs };
            _pollTimer.Tick += (_, _) => OnPollTick();
            _pollTimer.Start();

            _tunnelProbeTimer = new System.Windows.Forms.Timer { Interval = 2_500 };
            _tunnelProbeTimer.Tick += (_, _) => OnTunnelProbeTick();

            // 向跨网络对端公布已共享设备型号；向局域网快速广播主机名
            _infoServer = DeviceInfo.StartServer(() => Volatile.Read(ref _devices));
            _lanResponder = LanPeerDiscovery.StartResponder(() => Volatile.Read(ref _devices).Count(d => d.IsBound && d.IsConnected));

            // 监听二次启动唤醒事件
            try
            {
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ActivateEventName);
                _activateWait = ThreadPool.RegisterWaitForSingleObject(
                    _activateEvent,
                    (_, timedOut) => { if (!timedOut) PostToUi(ShowMainPanel); },
                    null, Timeout.Infinite, executeOnlyOnce: false);
            }
            catch (Exception ex)
            {
                AppLog.Warn("App", "注册单实例唤醒事件失败", ex);
            }

            SystemEvents.SessionEnding += OnSessionEnding;

            UpdateUi();
            TriggerLocalRefresh(force: true);
            if (Settings.TunnelEnabled && Settings.PairingCode != null)
                FireAndForget(() => StartTunnelAsync(Settings.PairingCode, quiet: true));
            TriggerRemoteRefresh(scanLan: false, force: true);
        }

        private void PostToUi(Action action)
        {
            if (_disposed) return;
            _uiContext.Post(_ =>
            {
                if (!_disposed) action();
            }, null);
        }

        private void FireAndForget(Func<Task> action)
        {
            _ = RunSafeAsync(action);
        }

        private async Task RunSafeAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                AppLog.Error("Tray", "异步操作异常", ex);
                if (!_disposed)
                    ShowBalloon("操作异常", ex.Message, ToolTipIcon.Error);
            }
        }

        private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
        {
            AppLog.Info("App", $"收到系统注销/关机事件 ({e.Reason})，清理资源");
            Dispose();
        }

        private void OnPollTick()
        {
            if (_disposed) return;
            var hasActiveWork = HasActiveWork();
            _pollTimer.Interval = hasActiveWork ? ActivePollMs : IdlePollMs;

            TriggerLocalRefresh(force: true);
            if (Settings.RemoteHosts.Count > 0 || _remote.Imported.Count > 0 || _tunnel.IsRunning)
                TriggerRemoteRefresh(scanLan: false, force: true);
        }

        private bool HasActiveWork() =>
            (_mainPanel is { Visible: true }) ||
            (_adbDialog is { Visible: true }) ||
            Volatile.Read(ref _devices).Any(d => d.IsBound) ||
            _remote.Imported.Count > 0 ||
            _tunnel.IsRunning ||
            _wirelessAdb.SharedDevice != null ||
            _wirelessAdb.ConnectedDevice != null;

        // ------------------------------------------------------------------ 主面板 & 窗口管理

        internal void ShowMainPanel()
        {
            if (_disposed) return;
            if (_mainPanel == null || _mainPanel.IsDisposed)
            {
                _mainPanel = new MainPanelForm(this);
                try { _mainPanel.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
                catch { }
            }
            if (!_mainPanel.Visible)
                _mainPanel.Show();
            if (_mainPanel.WindowState == FormWindowState.Minimized)
                _mainPanel.WindowState = FormWindowState.Normal;
            _mainPanel.Activate();
            _mainPanel.RefreshView();
            TriggerLocalRefresh(force: false);
            TriggerRemoteRefresh(scanLan: false, force: false);
        }

        internal void OpenWirelessAdb()
        {
            if (_disposed) return;
            if (_adbDialog != null && !_adbDialog.IsDisposed)
            {
                if (_adbDialog.WindowState == FormWindowState.Minimized)
                    _adbDialog.WindowState = FormWindowState.Normal;
                _adbDialog.Activate();
                return;
            }
            _adbDialog = new WirelessAdbDialog(_tunnel, _wirelessAdb);
            try { _adbDialog.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            _adbDialog.FormClosed += (_, _) =>
            {
                _adbDialog?.Dispose();
                _adbDialog = null;
                UpdateUi();
            };
            _adbDialog.Show();
        }

        internal void StopAdbSharing()
        {
            _wirelessAdb.StopSharing();
            UpdateUi();
        }

        internal void DisconnectAdbPeer()
        {
            _wirelessAdb.DisconnectPeer();
            UpdateUi();
        }

        // ------------------------------------------------------------------ 本机 USB 设备刷新与共享

        internal void TriggerLocalRefresh(bool force)
        {
            if (_disposed) return;
            if (!force && DateTime.UtcNow - _lastLocalRefreshUtc < RefreshCooldown) return;
            FireAndForget(RefreshLocalAsync);
        }

        private async Task RefreshLocalAsync()
        {
            if (_refreshing)
            {
                _refreshPending = true;
                return;
            }

            _refreshing = true;
            try
            {
                do
                {
                    _refreshPending = false;
                    try
                    {
                        var list = await Usbipd.GetStateAsync();
                        Volatile.Write(ref _devices, list);
                        _error = null;
                        _localMissing = false;
                    }
                    catch (UsbipdNotFoundException)
                    {
                        Volatile.Write(ref _devices, Array.Empty<UsbDevice>());
                        _error = null;
                        _localMissing = true;
                    }
                    catch (Exception ex)
                    {
                        Volatile.Write(ref _devices, Array.Empty<UsbDevice>());
                        _error = ex.Message;
                        AppLog.Warn("Usbipd", "刷新本机设备失败", ex);
                    }
                    _lastLocalRefreshUtc = DateTime.UtcNow;
                    if (!_disposed) UpdateUi();
                } while (_refreshPending && !_disposed);
            }
            finally
            {
                _refreshing = false;
            }
        }

        /// <summary>首选设备：优先精确匹配 UniqueKey（区分多台同型号手机），兼容旧版 VID:PID，否则第一台手机。</summary>
        private UsbDevice? ResolveTarget()
        {
            var devices = Volatile.Read(ref _devices);
            var wantedKey = Settings.TargetDeviceKey;
            if (wantedKey != null)
            {
                var exact = devices.FirstOrDefault(d => string.Equals(d.UniqueKey, wantedKey, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }

            var wantedHw = Settings.TargetHardwareId;
            var candidates = wantedHw != null
                ? devices.Where(d => d.HardwareId == wantedHw)
                : devices.Where(d => d.IsLikelyPhone);
            return candidates
                .OrderByDescending(d => d.IsConnected)
                .ThenByDescending(d => d.IsBound)
                .FirstOrDefault();
        }

        private void UpdateUi()
        {
            if (_disposed) return;
            var target = ResolveTarget();
            var devices = Volatile.Read(ref _devices);
            var boundCount = devices.Count(d => d.IsBound);
            var attachedCount = devices.Count(d => d.IsAttached);
            var adbShared = _wirelessAdb.SharedDevice;
            var adbConnected = _wirelessAdb.ConnectedDevice;

            TrayState state;
            string status;
            if (_error != null)
            {
                state = TrayState.Error;
                status = _error;
            }
            else if (adbConnected != null)
            {
                state = TrayState.Attached;
                status = $"ADB 远程调试中：{adbConnected.DisplayName}";
            }
            else if (adbShared != null)
            {
                state = TrayState.Shared;
                status = $"ADB 免驱动共享中：{adbShared.DisplayName}";
            }
            else if (_localMissing)
            {
                state = TrayState.Idle;
                status = "未安装 usbipd-win（可使用免驱动 ADB 或远程接入）";
            }
            else if (target == null)
            {
                state = boundCount > 0 ? (attachedCount > 0 ? TrayState.Attached : TrayState.Shared) : TrayState.Idle;
                var wanted = Settings.TargetHardwareId;
                status = boundCount > 0
                    ? $"已共享 {boundCount} 台 USB 设备"
                    : wanted != null ? $"选定设备（{wanted}）未连接" : "未检测到手机";
            }
            else
            {
                state = target.IsAttached || attachedCount > 0 ? TrayState.Attached
                    : target.IsBound || boundCount > 0 ? TrayState.Shared
                    : TrayState.Idle;
                status = Describe(target);
                if (boundCount > 1) status += $"（共共享 {boundCount} 台）";
            }
            if (_busy) status = "正在切换共享状态…";

            var usingRemote = _remote.Imported.Count;
            if (usingRemote > 0 && state == TrayState.Idle) state = TrayState.Attached;
            var tooltip = usingRemote > 0 ? $"{status}；使用远程设备 {usingRemote} 台" : status;

            _tray.Icon = _icons.Get(state);
            _tray.Text = Truncate($"{AppTitle}：{tooltip}", MaxTrayTextLength);
            _statusItem.Text = Truncate(status, 80);

            _shareItem.Checked = target?.IsBound == true;
            _shareItem.Enabled = !_busy && target != null && (target.IsConnected || target.IsBound);
            _deviceMenu.Enabled = !_localMissing;
            _installServerItem.Visible = _localMissing;
            _autostartItem.Checked = AutoStart.IsEnabled();

            RebuildDeviceMenu(target);
            _mainPanel?.RefreshView();
        }

        private static string Describe(UsbDevice d)
        {
            var name = d.Description;
            if (!d.IsConnected) return $"{name}：未连接（仍保留共享）";
            if (d.IsAttached) return $"{name}：已共享，{d.ClientIpAddress} 正在使用";
            if (d.IsBound) return $"{name}：已共享，等待连接";
            return $"{name}：未共享";
        }

        private void RebuildDeviceMenu(UsbDevice? target)
        {
            var wantedKey = Settings.TargetDeviceKey;
            var wantedHw = Settings.TargetHardwareId;
            var items = _deviceMenu.DropDownItems;
            _deviceMenu.DropDown.SuspendLayout();
            try
            {
                NativeUi.DisposeToolStripItems(items);

                var auto = new ToolStripMenuItem("自动（第一台手机）") { Checked = wantedKey == null && wantedHw == null };
                auto.Click += (_, _) => SelectTargetAuto();
                items.Add(auto);
                items.Add(new ToolStripSeparator());

                var visible = Volatile.Read(ref _devices)
                    .Where(d => d.HardwareId != null && (d.IsConnected || d.IsBound))
                    .OrderByDescending(d => d.IsLikelyPhone)
                    .ThenByDescending(d => d.IsConnected)
                    .ThenBy(d => d.Description, StringComparer.CurrentCulture)
                    .ToList();

                if (visible.Count == 0)
                {
                    items.Add(new ToolStripMenuItem("（没有可用设备）") { Enabled = false });
                    return;
                }

                foreach (var d in visible)
                {
                    var tags = new List<string>();
                    if (!string.IsNullOrEmpty(d.Serial)) tags.Add(d.Serial!);
                    else tags.Add(d.HardwareId!);
                    if (d.IsLikelyPhone) tags.Add(d.VendorName!);
                    if (d.IsBound) tags.Add("已共享");
                    if (!d.IsConnected) tags.Add("未连接");

                    var dev = d;
                    var isChecked = wantedKey != null
                        ? string.Equals(wantedKey, d.UniqueKey, StringComparison.OrdinalIgnoreCase)
                        : wantedHw != null && d.HardwareId == wantedHw && target?.UniqueKey == d.UniqueKey;

                    var item = new ToolStripMenuItem($"{Truncate(d.Description, 46)}  [{string.Join(" · ", tags)}]")
                    {
                        Checked = isChecked,
                    };
                    item.Click += (_, _) => SelectTargetDevice(dev);
                    items.Add(item);
                }
            }
            finally
            {
                _deviceMenu.DropDown.ResumeLayout(true);
            }
        }

        private void SelectTargetAuto()
        {
            Settings.TargetDeviceKey = null;
            Settings.TargetHardwareId = null;
            UpdateUi();
        }

        internal void SelectTargetDevice(UsbDevice device)
        {
            Settings.TargetDeviceKey = device.UniqueKey;
            Settings.TargetHardwareId = device.HardwareId;
            UpdateUi();
        }

        private Task ToggleShareTargetAsync()
        {
            var target = ResolveTarget();
            return target == null ? Task.CompletedTask : ToggleShareDeviceAsync(target);
        }

        internal void TriggerToggleShareDevice(UsbDevice device) =>
            FireAndForget(() => ToggleShareDeviceAsync(device));

        private async Task ToggleShareDeviceAsync(UsbDevice target)
        {
            if (_busy) return;
            var bind = !target.IsBound;
            if (bind && !target.IsConnected) return;

            if (!bind && target.IsAttached)
            {
                var answer = MessageBox.Show(
                    $"{target.ClientIpAddress} 正在使用“{target.Description}”，取消共享会立即断开它的连接。\n\n确定取消共享？",
                    AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (answer != DialogResult.Yes) return;
            }

            _busy = true;
            UpdateUi();
            try
            {
                if (bind)
                {
                    await Usbipd.BindAsync(target.BusId!);
                    AppLog.Info("Usbipd", $"已共享设备：{target.Description} ({target.BusId})");
                    ShowBalloon("已开始共享",
                        $"“{target.Description}”已共享（重启后保持）。对方连接期间本机请勿同时用 adb/手机助手占用它。",
                        ToolTipIcon.Info);
                }
                else
                {
                    await Usbipd.UnbindAsync(target);
                    AppLog.Info("Usbipd", $"已取消共享设备：{target.Description}");
                    ShowBalloon("已取消共享", $"“{target.Description}”已不再共享。", ToolTipIcon.Info);
                }
            }
            catch (OperationCanceledException)
            {
                // 用户在 UAC 中取消，保持原状态
            }
            catch (Exception ex)
            {
                AppLog.Warn("Usbipd", "切换共享失败", ex);
                ShowBalloon("操作失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _busy = false;
                TriggerLocalRefresh(force: true);
            }
        }

        // ------------------------------------------------------------------ 使用远程设备

        internal void TriggerRemoteRefresh(bool scanLan, bool force)
        {
            if (_disposed) return;
            if (!force && !scanLan && DateTime.UtcNow - _lastRemoteRefreshUtc < RefreshCooldown) return;
            FireAndForget(() => RefreshRemoteAsync(scanLan, force));
        }

        private async Task RefreshRemoteAsync(bool scanLan, bool forceTunnelRefresh)
        {
            if (_remoteLoading)
            {
                _remotePending = true;
                _remotePendingScanLan |= scanLan;
                return;
            }

            _remoteLoading = true;
            var currentScan = scanLan;
            var currentForce = forceTunnelRefresh;
            try
            {
                do
                {
                    _remotePending = false;
                    _remotePendingScanLan = false;
                    RebuildRemoteMenu(currentScan ? "正在搜索局域网中的共享电脑…" : "正在读取远程设备…");
                    _mainPanel?.RefreshView();
                    try
                    {
                        var relayHosts = _relays.ToDictionary(r => r.Value.Port, r => r.Key);
                        _remote = await RemoteBrowser.LoadAsync(currentScan, Settings.TunnelEnabled ? _tunnel : null,
                            relayHosts, forceTunnelRefresh: currentForce);
                        if (currentScan) _lanScanned = true;
                        foreach (var device in _remote.Hosts.SelectMany(h => h.Devices))
                            _remoteLabels[$"{device.Host}/{device.BusId}"] = device;
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn("Remote", "读取远程设备失败", ex);
                        if (!_disposed) ShowBalloon("读取远程设备失败", ex.Message, ToolTipIcon.Error);
                    }
                    _lastRemoteRefreshUtc = DateTime.UtcNow;

                    if (_remotePending)
                    {
                        currentScan = _remotePendingScanLan;
                        currentForce = true;
                    }
                } while (_remotePending && !_disposed);
            }
            finally
            {
                _remoteLoading = false;
                if (!_disposed)
                {
                    RebuildRemoteMenu();
                    UpdateUi();
                }
            }
        }

        internal string ResolveRemoteDeviceLabel(string host, string busId, ImportedDevice? imported)
        {
            _remoteLabels.TryGetValue($"{host}/{busId}", out var known);
            return (known?.Description != null ? known.Label : null)
                   ?? imported?.Label ?? known?.Label ?? "USB 设备";
        }

        private void RebuildRemoteMenu(string? progress = null)
        {
            if (_disposed) return;
            var items = _remoteMenu.DropDownItems;
            _remoteMenu.DropDown.SuspendLayout();
            try
            {
                NativeUi.DisposeToolStripItems(items);

                if (progress != null)
                {
                    items.Add(new ToolStripMenuItem(progress) { Enabled = false });
                    items.Add(new ToolStripSeparator());
                }

                if (!_remote.ClientInstalled)
                {
                    var install = new ToolStripMenuItem("安装远程设备驱动（usbip-win2，装完需重启）…");
                    install.Click += (_, _) => TriggerInstallClientDriver();
                    items.Add(install);
                    items.Add(new ToolStripSeparator());
                }
                else if (_remote.ClientError != null)
                {
                    items.Add(new ToolStripMenuItem(Truncate(_remote.ClientError, 80)) { Enabled = false });
                    items.Add(new ToolStripSeparator());
                }

                if (_remote.TunnelStatus != null)
                {
                    items.Add(new ToolStripMenuItem($"跨网络：{_tunnelError ?? _remote.TunnelStatus}") { Enabled = false });
                    items.Add(new ToolStripSeparator());
                }

                var hosts = _remote.Hosts.ToList();
                foreach (var host in _remote.Imported.Select(i => i.Host).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!hosts.Any(h => string.Equals(h.Host, host, StringComparison.OrdinalIgnoreCase)))
                    {
                        var name = host.StartsWith("tunnel:", StringComparison.Ordinal) ? "跨网络 · 对端已离线" : host;
                        hosts.Add(new RemoteHostInfo(host, name, Array.Empty<RemoteDevice>(), null));
                    }
                }

                foreach (var host in hosts)
                {
                    items.Add(CreateHostHeader(host));

                    var busIds = host.Devices.Select(d => d.BusId)
                        .Concat(_remote.Imported.Where(i => SameHost(i.Host, host.Host)).Select(i => i.BusId))
                        .Distinct()
                        .ToList();

                    if (busIds.Count == 0)
                    {
                        var hint = host.Error != null ? $"无法连接：{host.Error}" : "没有共享中的设备";
                        items.Add(new ToolStripMenuItem($"    （{hint}）") { Enabled = false });
                        continue;
                    }

                    foreach (var busId in busIds)
                    {
                        var imported = _remote.FindImported(host.Host, busId);
                        var label = ResolveRemoteDeviceLabel(host.Host, busId, imported);

                        var item = new ToolStripMenuItem($"    {label}  [{busId}]")
                        {
                            Checked = imported != null,
                            Enabled = _remote.ClientInstalled && !_remoteBusy,
                            ToolTipText = imported != null ? "点击断开" : "点击连接到本机",
                        };
                        var hostName = host.Host;
                        var idCopy = busId;
                        item.Click += (_, _) => TriggerToggleRemote(hostName, idCopy, imported, label);
                        items.Add(item);
                    }
                }

                if (hosts.Count > 0) items.Add(new ToolStripSeparator());

                var scan = new ToolStripMenuItem("搜索局域网中的共享电脑") { Enabled = !_remoteLoading };
                scan.Click += (_, _) => TriggerRemoteRefresh(scanLan: true, force: true);
                items.Add(scan);

                var add = new ToolStripMenuItem("手动添加电脑…");
                add.Click += (_, _) => TriggerAddHostManually(null);
                items.Add(add);
            }
            finally
            {
                _remoteMenu.DropDown.ResumeLayout(true);
            }
        }

        private ToolStripMenuItem CreateHostHeader(RemoteHostInfo host)
        {
            var header = new ToolStripMenuItem(host.DisplayName)
            {
                Font = _boldFont ??= new Font(SystemFonts.MessageBoxFont, FontStyle.Bold),
            };
            var refresh = new ToolStripMenuItem("刷新");
            refresh.Click += (_, _) => TriggerRemoteRefresh(scanLan: false, force: true);
            header.DropDownItems.Add(refresh);

            if (!IsTunnelHost(host.Host))
            {
                var remove = new ToolStripMenuItem("从列表中移除");
                remove.Click += (_, _) =>
                {
                    Settings.RemoveRemoteHost(host.Host);
                    TriggerRemoteRefresh(scanLan: false, force: true);
                };
                header.DropDownItems.Add(remove);
            }
            return header;
        }

        private static bool SameHost(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static bool IsTunnelHost(string host) => host.StartsWith("tunnel:", StringComparison.Ordinal);

        /// <summary>跨网络对端的本地中继（127.0.0.1:随机端口 → SOCKS5 → 10.251.x.y:3240），按需创建。</summary>
        private TunnelRelay GetRelay(string host)
        {
            if (_relays.TryGetValue(host, out var relay)) return relay;
            var mapped = System.Net.IPAddress.Parse(host.Substring("tunnel:".Length));
            relay = new TunnelRelay(mapped, () => _tunnel.Socks);
            _relays[host] = relay;
            return relay;
        }

        private void CleanupUnusedRelay(string host, ImportedDevice justDetached)
        {
            var stillUsed = _remote.Imported.Any(i => SameHost(i.Host, host) && i.Port != justDetached.Port);
            if (!stillUsed && _relays.TryGetValue(host, out var relay))
            {
                relay.Dispose();
                _relays.Remove(host);
            }
        }

        internal void TriggerToggleRemote(string host, string busId, ImportedDevice? imported, string label) =>
            FireAndForget(() => ToggleRemoteAsync(host, busId, imported, label));

        private async Task ToggleRemoteAsync(string host, string busId, ImportedDevice? imported, string label)
        {
            if (_remoteBusy) return;

            var tunnel = IsTunnelHost(host);
            var where = tunnel ? _remote.Hosts.FirstOrDefault(h => h.Host == host)?.DisplayName ?? "跨网络" : host;
            _remoteBusy = true;
            RebuildRemoteMenu(imported != null ? "正在断开…" : "正在连接…");
            _mainPanel?.RefreshView();
            try
            {
                if (imported != null)
                {
                    await UsbipClient.DetachAsync(imported, tunnel ? "127.0.0.1" : null);
                    if (tunnel) CleanupUnusedRelay(host, imported);
                    AppLog.Info("UsbipClient", $"已断开远程设备：{label} ({where})");
                    ShowBalloon("已断开远程设备", $"{label}（{where}）已从本机断开。", ToolTipIcon.Info);
                }
                else
                {
                    if (tunnel)
                    {
                        var relay = GetRelay(host);
                        await UsbipClient.AttachAsync("127.0.0.1", busId, relay.Port);
                    }
                    else
                    {
                        await UsbipClient.AttachAsync(host, busId);
                    }
                    AppLog.Info("UsbipClient", $"已连接远程设备：{label} ({where}, {busId})");
                    ShowBalloon("已连接远程设备",
                        $"{label}（{where}）已接入本机，Windows 会把它当作本地 USB 设备（例如 adb devices 可见）。" +
                        (tunnel ? "跨网络连接期间请保持本程序运行。" : ""),
                        ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("UsbipClient", imported != null ? "断开远程设备失败" : "连接远程设备失败", ex);
                ShowBalloon(imported != null ? "断开失败" : "连接失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _remoteBusy = false;
                TriggerRemoteRefresh(scanLan: false, force: true);
            }
        }

        internal void TriggerAddHostManually(IWin32Window? owner)
        {
            var input = PromptDialog.Show(
                owner,
                "添加共享电脑",
                "输入共享电脑的 IP 地址或计算机名（对方需安装 usbipd-win 并已共享设备）：",
                hint: "例如 192.168.1.20 或 DEV-PC",
                validator: s => UsbipClient.IsValidHost(s) ? null : "请输入有效的 IPv4 地址或计算机名");
            if (string.IsNullOrEmpty(input)) return;

            Settings.AddRemoteHosts(new[] { input! });
            TriggerRemoteRefresh(scanLan: false, force: true);
        }

        // ------------------------------------------------------------------ 跨网络连接

        internal string GetTunnelStatusText()
        {
            var code = Settings.PairingCode;
            var enabled = Settings.TunnelEnabled && code != null;
            if (!enabled) return "未启用（两台电脑不在同一网络时使用）";
            if (_tunnelStarting) return "正在校验并启动跨网络通道…";
            if (_tunnelError != null) return _tunnelError;
            return _tunnel.IsRunning ? (_remote.TunnelStatus ?? "正在连接节点…") : "已停止";
        }

        private void RebuildTunnelMenu()
        {
            if (_disposed) return;
            var items = _tunnelMenu.DropDownItems;
            _tunnelMenu.DropDown.SuspendLayout();
            try
            {
                NativeUi.DisposeToolStripItems(items);

                var code = Settings.PairingCode;
                var enabled = Settings.TunnelEnabled && code != null;

                items.Add(new ToolStripMenuItem(Truncate(GetTunnelStatusText(), 80)) { Enabled = false });
                items.Add(new ToolStripSeparator());

                var toggle = new ToolStripMenuItem("启用跨网络连接") { Checked = enabled, Enabled = !_tunnelStarting };
                toggle.Click += (_, _) => TriggerToggleTunnel();
                items.Add(toggle);

                if (code != null)
                {
                    var show = new ToolStripMenuItem($"配对码：{EasyTierNetwork.FormatPairingCode(code)}（点击复制）");
                    show.Click += (_, _) => TriggerCopyPairingCode();
                    items.Add(show);
                }

                var input = new ToolStripMenuItem("输入配对码…");
                input.Click += (_, _) => TriggerInputPairingCode(null);
                items.Add(input);

                var regenerate = new ToolStripMenuItem("生成新配对码") { Enabled = code != null };
                regenerate.Click += (_, _) => TriggerRegeneratePairingCode(null);
                items.Add(regenerate);
            }
            finally
            {
                _tunnelMenu.DropDown.ResumeLayout(true);
            }
        }

        internal void TriggerToggleTunnel()
        {
            var enabled = Settings.TunnelEnabled && Settings.PairingCode != null;
            if (enabled) FireAndForget(StopTunnelAsync);
            else EnableTunnel();
        }

        internal void TriggerCopyPairingCode()
        {
            var code = Settings.PairingCode;
            if (code == null) return;
            var formatted = EasyTierNetwork.FormatPairingCode(code);
            if (NativeUi.TrySetClipboardText(formatted))
                ShowBalloon("已复制配对码", "在另一台电脑的“跨网络连接 → 输入配对码”中粘贴即可。", ToolTipIcon.Info);
            else
                ShowBalloon("复制失败", $"剪贴板正被其他程序占用，请手动抄写配对码：{formatted}", ToolTipIcon.Warning);
        }

        private void EnableTunnel()
        {
            var code = Settings.PairingCode;
            if (code == null)
            {
                ApplyPairingCode(EasyTierNetwork.GeneratePairingCode(), announce: true);
                return;
            }
            Settings.TunnelEnabled = true;
            FireAndForget(() => StartTunnelAsync(code, quiet: false));
        }

        internal void TriggerInputPairingCode(IWin32Window? owner)
        {
            var input = PromptDialog.Show(
                owner,
                "输入跨网络配对码",
                "输入另一台电脑显示的配对码（形如 ABCD-EFGH-JKMN）：",
                hint: "12 位字母或数字（可含横杠）",
                validator: s => EasyTierNetwork.NormalizePairingCode(s) != null ? null : "应为 12 位有效配对码字符（不含 0/1/I/L/O）");
            if (string.IsNullOrEmpty(input)) return;

            var code = EasyTierNetwork.NormalizePairingCode(input);
            if (code != null) ApplyPairingCode(code, announce: false);
        }

        internal void TriggerRegeneratePairingCode(IWin32Window? owner)
        {
            if (MessageBox.Show(owner, "生成新配对码后，已配对的其他电脑需要重新输入才能连接。是否继续？",
                    AppTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            ApplyPairingCode(EasyTierNetwork.GeneratePairingCode(), announce: true);
        }

        internal void TriggerRestartTunnelIfRunning()
        {
            if (Settings.TunnelEnabled && Settings.PairingCode is { } code)
                FireAndForget(() => StartTunnelAsync(code, quiet: false));
        }

        private void ApplyPairingCode(string code, bool announce)
        {
            var normalized = EasyTierNetwork.NormalizePairingCode(code) ?? code;
            var formatted = EasyTierNetwork.FormatPairingCode(normalized);
            Settings.PairingCode = normalized;
            Settings.TunnelEnabled = true;
            FireAndForget(() => StartTunnelAsync(normalized, quiet: announce));

            if (announce)
            {
                var copied = NativeUi.TrySetClipboardText(formatted);
                MessageBox.Show(
                    $"本机配对码：{formatted}" + (copied ? "（已复制到剪贴板）" : "") + "\n\n" +
                    "在另一台电脑的 U-Share 中输入该配对码后，两台电脑会自动互相发现。\n\n" +
                    "配对码相当于密钥，请勿泄露给他人。",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private async Task StartTunnelAsync(string code, bool quiet)
        {
            if (_tunnelStarting || _disposed) return;
            _tunnelStarting = true;
            _tunnelError = null;
            _tunnelProbeTimer.Stop();
            RebuildTunnelMenu();
            _mainPanel?.RefreshView();

            await DetachTunnelImportedDevicesAsync();
            DisposeRelays();

            try
            {
                var relays = Settings.TunnelPeers;
                await _tunnel.StartAsync(code, relays);
                if (_disposed) return;
                if (!quiet)
                    ShowBalloon("跨网络连接已启用", "正在连接节点并寻找同一配对码的电脑…", ToolTipIcon.Info);

                // 快速探测前 15 秒（每 2.5 秒一次），发现对端后自动停止加速探测
                _tunnelProbeTicks = 0;
                _tunnelProbeTimer.Start();
            }
            catch (Exception ex)
            {
                AppLog.Error("EasyTier", "启动跨网络连接失败", ex);
                _tunnelError = ex.Message;
                if (!_disposed) ShowBalloon("跨网络连接启动失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _tunnelStarting = false;
                if (!_disposed)
                {
                    RebuildTunnelMenu();
                    _mainPanel?.RefreshView();
                }
            }
        }

        private void OnTunnelProbeTick()
        {
            if (_disposed || !_tunnel.IsRunning || ++_tunnelProbeTicks > 6 || _remote.Hosts.Any(h => h.Tunnel != null))
            {
                _tunnelProbeTimer.Stop();
                return;
            }
            TriggerRemoteRefresh(scanLan: false, force: true);
        }

        private void OnTunnelUnexpectedExit(int exitCode)
        {
            if (_disposed || !Settings.TunnelEnabled) return;
            _tunnelProbeTimer.Stop();
            _tunnelError = $"跨网络核心异常退出（退出码 {exitCode}），可查看日志或重新启用。";
            DisposeRelays();
            RebuildTunnelMenu();
            UpdateUi();
            ShowBalloon("跨网络连接中断", _tunnelError, ToolTipIcon.Warning);
        }

        private bool HasTunnelActivity() =>
            _remote.Imported.Any(i => IsTunnelHost(i.Host)) ||
            _wirelessAdb.SharedDevice != null || _wirelessAdb.ConnectedDevice != null;

        private async Task StopTunnelAsync()
        {
            if (HasTunnelActivity() &&
                MessageBox.Show("关闭跨网络连接会先断开经它运行的远程设备连接和 ADB 共享。是否继续？", AppTitle,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            _tunnelProbeTimer.Stop();
            Settings.TunnelEnabled = false;
            await DetachTunnelImportedDevicesAsync();
            DisposeRelays();
            await _tunnel.StopAsync();
            _tunnelError = null;
            if (!_disposed)
            {
                RebuildTunnelMenu();
                TriggerRemoteRefresh(scanLan: false, force: true);
            }
        }

        private async Task DetachTunnelImportedDevicesAsync()
        {
            var tunnelImported = _remote.Imported.Where(i => IsTunnelHost(i.Host)).ToList();
            if (tunnelImported.Count == 0 || !UsbipClient.IsInstalled) return;

            foreach (var dev in tunnelImported)
            {
                try
                {
                    await UsbipClient.DetachAsync(dev, "127.0.0.1");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("UsbipClient", $"关闭隧道前断开端口 {dev.Port} 失败", ex);
                }
            }
        }

        private void DisposeRelays()
        {
            _wirelessAdb.StopSharing();
            _wirelessAdb.DisconnectPeer();
            foreach (var relay in _relays.Values) relay.Dispose();
            _relays.Clear();
        }

        // ------------------------------------------------------------------ 依赖组件安装

        internal void TriggerInstallClientDriver() => FireAndForget(() => RunInstallerAsync("Client",
            "将安装 usbip-win2 远程设备驱动（本地有离线包时离线安装，轻装版则在线校验下载）：\n\n" +
            "• 需要管理员权限\n• 安装时所有 USB 3.0 集线器会短暂重置（键鼠可能断开几秒）\n• 安装完成后需要重启电脑\n\n是否继续？"));

        internal void TriggerInstallServer() => FireAndForget(() => RunInstallerAsync("Server",
            "将安装 usbipd-win 共享组件（本地有离线包时离线安装，轻装版则在线校验下载，需要管理员权限）。\n\n是否继续？"));

        private async Task RunInstallerAsync(string component, string confirmation)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var script = System.IO.Path.Combine(baseDir, "Install-Usbipd.ps1");
            if (!System.IO.File.Exists(script))
            {
                MessageBox.Show($"程序目录缺少安装脚本：\n{script}\n\n请使用完整的发布目录。",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (MessageBox.Show(confirmation, AppTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
                return;

            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Component {component}")
            {
                UseShellExecute = false,
            };
            psi.EnvironmentVariables.Remove("PSModulePath");

            try
            {
                using var process = System.Diagnostics.Process.Start(psi);
                if (process != null) await Task.Run(() => process.WaitForExit());
            }
            catch (Exception ex)
            {
                AppLog.Error("Installer", "启动安装脚本失败", ex);
                ShowBalloon("无法启动安装程序", ex.Message, ToolTipIcon.Error);
                return;
            }

            UsbipClient.InvalidateCache();
            TriggerLocalRefresh(force: true);
            TriggerRemoteRefresh(scanLan: false, force: true);
        }

        // ------------------------------------------------------------------ 其他 & 生命周期

        internal void TriggerSetAutoStart(bool enable)
        {
            try
            {
                AutoStart.SetEnabled(enable);
            }
            catch (Exception ex)
            {
                AppLog.Warn("AutoStart", "设置开机启动失败", ex);
                ShowBalloon("设置开机启动失败", ex.Message, ToolTipIcon.Error);
            }
            UpdateUi();
        }

        private async Task ExitApplicationAsync()
        {
            if (_busy) return;

            var boundDevices = Volatile.Read(ref _devices).Where(d => d.IsBound).ToList();
            if (boundDevices.Count > 0)
            {
                var summary = boundDevices.Count == 1
                    ? $"“{boundDevices[0].Description}”仍处于共享状态（重启后依然保持）。"
                    : $"当前有 {boundDevices.Count} 台设备处于共享状态（重启后依然保持）。";
                var answer = MessageBox.Show(
                    $"{summary}\n\n是否先取消共享再退出？",
                    AppTitle, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel) return;
                if (answer == DialogResult.Yes)
                {
                    _busy = true;
                    UpdateUi();
                    try
                    {
                        foreach (var dev in boundDevices)
                            await Usbipd.UnbindAsync(dev);
                    }
                    catch (OperationCanceledException)
                    {
                        _busy = false;
                        UpdateUi();
                        return;
                    }
                    catch (Exception ex)
                    {
                        _busy = false;
                        UpdateUi();
                        MessageBox.Show($"取消共享失败：{ex.Message}", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }
                }
            }

            if (HasTunnelActivity() &&
                MessageBox.Show("退出会停止跨网络设备连接和 ADB 共享。是否退出？", AppTitle,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            await DetachTunnelImportedDevicesAsync();
            Dispose();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                base.Dispose(disposing);
                return;
            }
            _disposed = true;

            if (disposing)
            {
                SystemEvents.SessionEnding -= OnSessionEnding;
                try { _activateWait?.Unregister(null); } catch { }
                _activateEvent?.Dispose();

                _pollTimer.Stop();
                _pollTimer.Dispose();
                _tunnelProbeTimer.Stop();
                _tunnelProbeTimer.Dispose();

                _adbDialog?.Close();
                _adbDialog?.Dispose();
                _adbDialog = null;

                _mainPanel?.ForceClose();
                _mainPanel?.Dispose();
                _mainPanel = null;

                _infoServer?.Dispose();
                _lanResponder?.Dispose();
                DisposeRelays();
                _tunnel.Dispose();
                _watcher.Dispose();

                _tray.Visible = false;
                _tray.Dispose();
                NativeUi.DisposeToolStripItems(_menu.Items);
                _menu.Dispose();
                _boldFont?.Dispose();
                _boldFont = null;
                _icons.Dispose();
            }

            base.Dispose(disposing);
        }

        private void ShowBalloon(string title, string text, ToolTipIcon icon)
        {
            if (_disposed || string.IsNullOrEmpty(text)) return;
            try { _tray.ShowBalloonTip(BalloonMs, title, text, icon); }
            catch { }
        }

        private static string Truncate(string text, int max) =>
            text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    }
}
