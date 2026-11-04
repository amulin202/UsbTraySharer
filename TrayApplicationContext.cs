using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace UsbTraySharer
{
    /// <summary>
    /// 托盘生命周期与菜单。usbipd 查询在后台线程执行，UI 只展示最近一次快照；
    /// 快照在启动、设备变化、菜单弹出、共享切换后以及定时（感知客户端连接）刷新。
    /// </summary>
    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private const string AppTitle = "USB 共享";
        private const int BalloonMs = 5000;
        private const int MaxTrayTextLength = 63; // .NET Framework 中 NotifyIcon.Text 的上限

        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _shareItem;
        private readonly ToolStripMenuItem _deviceMenu;
        private readonly ToolStripMenuItem _installServerItem;
        private readonly ToolStripMenuItem _remoteMenu;
        private readonly ToolStripMenuItem _autostartItem;
        private readonly DeviceChangeWatcher _watcher;
        private readonly Timer _pollTimer;
        private readonly IDisposable? _infoServer;
        private readonly TrayIcons _icons = new TrayIcons();

        private IReadOnlyList<UsbDevice> _devices = Array.Empty<UsbDevice>();
        private string? _error;
        private bool _localMissing;
        private bool _busy;
        private bool _refreshing;
        private bool _refreshPending;

        // “使用远程设备”
        private RemoteSnapshot _remote = RemoteSnapshot.Empty;
        private readonly Dictionary<string, RemoteDevice> _remoteLabels = new Dictionary<string, RemoteDevice>(StringComparer.OrdinalIgnoreCase);
        private bool _remoteLoading;
        private bool _remoteBusy;
        private bool _lanScanned;
        private System.Drawing.Font? _boldFont;

        // 跨网络连接（EasyTier）
        private readonly ToolStripMenuItem _tunnelMenu;
        private readonly EasyTierNetwork _tunnel = new EasyTierNetwork();
        private readonly Dictionary<string, TunnelRelay> _relays = new Dictionary<string, TunnelRelay>();
        private string? _tunnelError;

        public TrayApplicationContext()
        {
            _statusItem = new ToolStripMenuItem("正在读取设备…") { Enabled = false };

            _shareItem = new ToolStripMenuItem("共享此设备");
            _shareItem.Click += (_, _) => ToggleShare();

            _deviceMenu = new ToolStripMenuItem("选择要共享的设备");

            _installServerItem = new ToolStripMenuItem("安装共享组件（usbipd-win）…") { Visible = false };
            _installServerItem.Click += (_, _) => InstallServer();

            _remoteMenu = new ToolStripMenuItem("使用远程设备");
            // 首次打开且没有已知共享电脑时自动扫描局域网；之后只查询已知电脑
            _remoteMenu.DropDownOpening += (_, _) =>
                RequestRemoteRefresh(scanLan: !_lanScanned && Settings.RemoteHosts.Count == 0);
            RebuildRemoteMenu();

            _tunnelMenu = new ToolStripMenuItem("跨网络连接");
            _tunnelMenu.DropDownOpening += (_, _) => RebuildTunnelMenu();
            RebuildTunnelMenu();

            _autostartItem = new ToolStripMenuItem("开机启动");
            _autostartItem.Click += (_, _) => ToggleAutoStart();

            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_shareItem);
            menu.Items.Add(_deviceMenu);
            menu.Items.Add(_installServerItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_remoteMenu);
            menu.Items.Add(_tunnelMenu);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_autostartItem);
            menu.Items.Add("退出", null, (_, _) => ExitApplication());
            // 先显示缓存快照，同时后台刷新；结果回来后菜单项原地更新
            menu.Opening += (_, _) => RequestRefresh();

            _tray = new NotifyIcon
            {
                Icon = _icons.Get(TrayState.Idle),
                Text = AppTitle,
                ContextMenuStrip = menu,
                Visible = true,
            };
            _tray.MouseClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left)
                    ShowBalloon(AppTitle, _statusItem.Text, ToolTipIcon.None);
            };

            _watcher = new DeviceChangeWatcher();
            _watcher.DevicesChanged += (_, _) => RequestRefresh();

            _pollTimer = new Timer { Interval = 30_000 };
            _pollTimer.Tick += (_, _) =>
            {
                RequestRefresh();
                if (Settings.RemoteHosts.Count > 0 || _remote.Imported.Count > 0 || _tunnel.IsRunning)
                    RequestRemoteRefresh(scanLan: false);
            };
            _pollTimer.Start();

            // 向跨网络对端公布已共享设备的型号；只读最近一次快照
            _infoServer = DeviceInfo.StartServer(() => _devices);

            UpdateUi();
            RequestRefresh();
            if (Settings.TunnelEnabled && Settings.PairingCode != null) StartTunnel(Settings.PairingCode, quiet: true);
            RequestRemoteRefresh(scanLan: false);
        }

        private async void RequestRefresh()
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
                        _devices = await Task.Run(Usbipd.GetState);
                        _error = null;
                        _localMissing = false;
                    }
                    catch (UsbipdNotFoundException)
                    {
                        // 只用来连接远程设备的电脑不需要 usbipd-win，不当作错误
                        _devices = Array.Empty<UsbDevice>();
                        _error = null;
                        _localMissing = true;
                    }
                    catch (Exception ex)
                    {
                        _devices = Array.Empty<UsbDevice>();
                        _error = ex.Message;
                    }
                    UpdateUi();
                } while (_refreshPending);
            }
            finally
            {
                _refreshing = false;
            }
        }

        /// <summary>用户选定的设备；未选定时取第一台识别为手机的设备。已连接、已共享优先。</summary>
        private UsbDevice? ResolveTarget()
        {
            var wanted = Settings.TargetHardwareId;
            var candidates = wanted != null
                ? _devices.Where(d => d.HardwareId == wanted)
                : _devices.Where(d => d.IsLikelyPhone);
            return candidates
                .OrderByDescending(d => d.IsConnected)
                .ThenByDescending(d => d.IsBound)
                .FirstOrDefault();
        }

        private void UpdateUi()
        {
            var target = ResolveTarget();

            TrayState state;
            string status;
            if (_error != null)
            {
                state = TrayState.Error;
                status = _error;
            }
            else if (_localMissing)
            {
                state = TrayState.Idle;
                status = "本机未安装共享组件（usbipd-win）";
            }
            else if (target == null)
            {
                state = TrayState.Idle;
                var wanted = Settings.TargetHardwareId;
                status = wanted != null ? $"选定设备（{wanted}）未连接" : "未检测到手机";
            }
            else
            {
                state = target.IsAttached ? TrayState.Attached : target.IsBound ? TrayState.Shared : TrayState.Idle;
                status = Describe(target);
            }
            if (_busy) status = "正在切换共享状态…";

            // 本机正在使用远程设备时，图标改为蓝色并在提示中注明
            var usingRemote = _remote.Imported.Count;
            if (usingRemote > 0 && state == TrayState.Idle) state = TrayState.Attached;
            var tooltip = usingRemote > 0 ? $"{status}；使用远程设备 {usingRemote} 台" : status;

            _tray.Icon = _icons.Get(state);
            _tray.Text = Truncate($"{AppTitle}：{tooltip}", MaxTrayTextLength);
            _statusItem.Text = Truncate(status, 80);

            _shareItem.Checked = target?.IsBound == true;
            // 共享需要设备在线（按当前 BUSID）；取消共享按持久化 GUID，离线也可执行
            _shareItem.Enabled = !_busy && target != null && (target.IsConnected || target.IsBound);
            _deviceMenu.Enabled = !_localMissing;
            _installServerItem.Visible = _localMissing;

            _autostartItem.Checked = AutoStart.IsEnabled();

            RebuildDeviceMenu(target);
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
            var wanted = Settings.TargetHardwareId;
            var items = _deviceMenu.DropDownItems;
            items.Clear();

            var auto = new ToolStripMenuItem("自动（第一台手机）") { Checked = wanted == null };
            auto.Click += (_, _) => SelectTarget(null);
            items.Add(auto);
            items.Add(new ToolStripSeparator());

            var visible = _devices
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
                var tags = new List<string> { d.HardwareId! };
                if (d.IsLikelyPhone) tags.Add(d.VendorName!);
                if (d.IsBound) tags.Add("已共享");
                if (!d.IsConnected) tags.Add("未连接");

                var hardwareId = d.HardwareId;
                var item = new ToolStripMenuItem($"{Truncate(d.Description, 48)}  [{string.Join(" · ", tags)}]")
                {
                    Checked = wanted != null && hardwareId == wanted,
                };
                item.Click += (_, _) => SelectTarget(hardwareId);
                items.Add(item);
            }
        }

        private void SelectTarget(string? hardwareId)
        {
            Settings.TargetHardwareId = hardwareId;
            UpdateUi();
        }

        private async void ToggleShare()
        {
            var target = ResolveTarget();
            if (target == null || _busy) return;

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
                    var busId = target.BusId!;
                    await Task.Run(() => Usbipd.Bind(busId));
                    ShowBalloon("已开始共享",
                        $"“{target.Description}”已共享（重启后保持）。对方连接期间，本机不能再用 adb/scrcpy/手机助手占用它，否则连接会失败。" +
                        "局域网内能访问本机 3240 端口的主机都可以连接，请确认防火墙只放行可信地址。",
                        ToolTipIcon.Warning);
                }
                else
                {
                    await Task.Run(() => Usbipd.Unbind(target));
                    ShowBalloon("已取消共享", $"“{target.Description}”已不再共享。", ToolTipIcon.Info);
                }
            }
            catch (OperationCanceledException)
            {
                // 用户在 UAC 中取消，保持原状态
            }
            catch (Exception ex)
            {
                ShowBalloon("操作失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _busy = false;
                RequestRefresh();
            }
        }

        // ------------------------------------------------------------------ 使用远程设备

        private async void RequestRemoteRefresh(bool scanLan)
        {
            if (_remoteLoading) return;

            _remoteLoading = true;
            RebuildRemoteMenu(scanLan ? "正在搜索局域网中的共享电脑…" : "正在读取远程设备…");
            try
            {
                var relayHosts = _relays.ToDictionary(r => r.Value.Port, r => r.Key);
                _remote = await RemoteBrowser.LoadAsync(scanLan, Settings.TunnelEnabled ? _tunnel : null, relayHosts);
                if (scanLan) _lanScanned = true;
                foreach (var device in _remote.Hosts.SelectMany(h => h.Devices))
                    _remoteLabels[$"{device.Host}/{device.BusId}"] = device;
            }
            catch (Exception ex)
            {
                ShowBalloon("读取远程设备失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _remoteLoading = false;
                RebuildRemoteMenu();
                UpdateUi();
            }
        }

        private void RebuildRemoteMenu(string? progress = null)
        {
            var items = _remoteMenu.DropDownItems;
            items.Clear();

            if (progress != null)
            {
                items.Add(new ToolStripMenuItem(progress) { Enabled = false });
                items.Add(new ToolStripSeparator());
            }

            if (!_remote.ClientInstalled)
            {
                var install = new ToolStripMenuItem("安装远程设备驱动（usbip-win2，装完需重启）…");
                install.Click += (_, _) => InstallClientDriver();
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

            // 已知电脑 + 已连接设备所在但不在列表中的电脑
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
                    _remoteLabels.TryGetValue($"{host.Host}/{busId}", out var known);
                    // 型号优先：对端公布/记住的型号 → 本机读到的型号 → VID/序列号
                    var label = (known?.Description != null ? known.Label : null)
                                ?? imported?.Label ?? known?.Label ?? "USB 设备";

                    var item = new ToolStripMenuItem($"    {label}  [{busId}]")
                    {
                        Checked = imported != null,
                        Enabled = _remote.ClientInstalled && !_remoteBusy,
                        ToolTipText = imported != null ? "点击断开" : "点击连接到本机",
                    };
                    var hostName = host.Host;
                    item.Click += (_, _) => ToggleRemote(hostName, busId, imported, label);
                    items.Add(item);
                }
            }

            if (hosts.Count > 0) items.Add(new ToolStripSeparator());

            var scan = new ToolStripMenuItem("搜索局域网中的共享电脑") { Enabled = !_remoteLoading };
            scan.Click += (_, _) => RequestRemoteRefresh(scanLan: true);
            items.Add(scan);

            var add = new ToolStripMenuItem("手动添加电脑…");
            add.Click += (_, _) => AddHostManually();
            items.Add(add);
        }

        private ToolStripMenuItem CreateHostHeader(RemoteHostInfo host)
        {
            var header = new ToolStripMenuItem(host.DisplayName)
            {
                Font = _boldFont ??= new System.Drawing.Font(_remoteMenu.Font, System.Drawing.FontStyle.Bold),
            };
            var refresh = new ToolStripMenuItem("刷新");
            refresh.Click += (_, _) => RequestRemoteRefresh(scanLan: false);
            header.DropDownItems.Add(refresh);

            // 跨网络电脑由配对码自动发现，不在已知列表中
            if (!IsTunnelHost(host.Host))
            {
                var remove = new ToolStripMenuItem("从列表中移除");
                remove.Click += (_, _) =>
                {
                    Settings.RemoveRemoteHost(host.Host);
                    RequestRemoteRefresh(scanLan: false);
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

        private async void ToggleRemote(string host, string busId, ImportedDevice? imported, string label)
        {
            if (_remoteBusy) return;

            var tunnel = IsTunnelHost(host);
            var where = tunnel ? _remote.Hosts.FirstOrDefault(h => h.Host == host)?.DisplayName ?? "跨网络" : host;
            _remoteBusy = true;
            RebuildRemoteMenu(imported != null ? "正在断开…" : "正在连接…");
            try
            {
                if (imported != null)
                {
                    await Task.Run(() => UsbipClient.Detach(imported, tunnel ? "127.0.0.1" : null));
                    ShowBalloon("已断开远程设备", $"{label}（{where}）已从本机断开。", ToolTipIcon.Info);
                }
                else
                {
                    if (tunnel)
                    {
                        var relay = GetRelay(host);
                        await Task.Run(() => UsbipClient.Attach("127.0.0.1", busId, relay.Port));
                    }
                    else
                    {
                        await Task.Run(() => UsbipClient.Attach(host, busId));
                    }
                    ShowBalloon("已连接远程设备",
                        $"{label}（{where}）已接入本机，Windows 会把它当作本地 USB 设备（例如 adb devices 可见）。" +
                        (tunnel ? "跨网络连接期间请保持本程序运行。" : ""),
                        ToolTipIcon.Info);
                }
            }
            catch (Exception ex)
            {
                ShowBalloon(imported != null ? "断开失败" : "连接失败", ex.Message, ToolTipIcon.Error);
            }
            finally
            {
                _remoteBusy = false;
                RequestRemoteRefresh(scanLan: false);
            }
        }

        private void AddHostManually()
        {
            var input = Microsoft.VisualBasic.Interaction.InputBox(
                "输入共享电脑的 IP 地址或计算机名（对方需安装 usbipd-win 并已共享设备）：",
                AppTitle, "");
            input = input.Trim();
            if (input.Length == 0) return;

            if (!UsbipClient.IsValidHost(input))
            {
                MessageBox.Show($"“{input}”不是有效的 IP 地址或计算机名。", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            Settings.AddRemoteHosts(new[] { input });
            RequestRemoteRefresh(scanLan: false);
        }

        // ------------------------------------------------------------------ 跨网络连接

        private void RebuildTunnelMenu()
        {
            var items = _tunnelMenu.DropDownItems;
            items.Clear();

            var code = Settings.PairingCode;
            var enabled = Settings.TunnelEnabled && code != null;

            var status = !enabled ? "未启用（两台电脑不在同一网络时使用）"
                : _tunnelError ?? (_tunnel.IsRunning ? _remote.TunnelStatus ?? "正在连接…" : "已停止");
            items.Add(new ToolStripMenuItem(Truncate(status, 80)) { Enabled = false });
            items.Add(new ToolStripSeparator());

            var toggle = new ToolStripMenuItem("启用跨网络连接") { Checked = enabled };
            toggle.Click += (_, _) =>
            {
                if (enabled) StopTunnel();
                else EnableTunnel();
            };
            items.Add(toggle);

            if (code != null)
            {
                var show = new ToolStripMenuItem($"配对码：{EasyTierNetwork.FormatPairingCode(code)}（点击复制）");
                show.Click += (_, _) =>
                {
                    Clipboard.SetText(EasyTierNetwork.FormatPairingCode(code));
                    ShowBalloon("已复制配对码", "在另一台电脑的“跨网络连接 → 输入配对码”中粘贴。", ToolTipIcon.Info);
                };
                items.Add(show);
            }

            var input = new ToolStripMenuItem("输入配对码…");
            input.Click += (_, _) => InputPairingCode();
            items.Add(input);

            var regenerate = new ToolStripMenuItem("生成新配对码") { Enabled = code != null };
            regenerate.Click += (_, _) =>
            {
                if (MessageBox.Show("生成新配对码后，已配对的其他电脑需要重新输入才能连接。是否继续？",
                        AppTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                ApplyPairingCode(EasyTierNetwork.GeneratePairingCode(), announce: true);
            };
            items.Add(regenerate);
        }

        /// <summary>启用：没有配对码时生成一个并提示在另一台电脑输入。</summary>
        private void EnableTunnel()
        {
            var code = Settings.PairingCode;
            if (code == null)
            {
                ApplyPairingCode(EasyTierNetwork.GeneratePairingCode(), announce: true);
                return;
            }
            Settings.TunnelEnabled = true;
            StartTunnel(code, quiet: false);
        }

        private void InputPairingCode()
        {
            var input = Microsoft.VisualBasic.Interaction.InputBox(
                "输入另一台电脑上显示的配对码（形如 ABCD-EFGH-JKMN）：", AppTitle, "");
            if (input.Trim().Length == 0) return;

            var code = EasyTierNetwork.NormalizePairingCode(input);
            if (code == null)
            {
                MessageBox.Show("配对码格式不正确：应为 12 位字母或数字。", AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            ApplyPairingCode(code, announce: false);
        }

        private void ApplyPairingCode(string code, bool announce)
        {
            var formatted = EasyTierNetwork.FormatPairingCode(code);
            Settings.PairingCode = code;
            Settings.TunnelEnabled = true;
            StartTunnel(code, quiet: announce);

            if (announce)
            {
                Clipboard.SetText(formatted);
                MessageBox.Show(
                    $"本机配对码：{formatted}（已复制到剪贴板）\n\n" +
                    "在另一台电脑的 U-Share 托盘中选择“跨网络连接 → 输入配对码”，输入后两台电脑会自动互相发现，" +
                    "对方共享的设备会出现在“使用远程设备”中。\n\n" +
                    "配对码相当于密码，请勿泄露给他人。",
                    AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void StartTunnel(string code, bool quiet)
        {
            DisposeRelays();
            try
            {
                _tunnel.Start(code, Settings.TunnelPeers);
                _tunnelError = null;
                if (!quiet)
                    ShowBalloon("跨网络连接已启用", "正在通过公共节点寻找同一配对码的电脑，通常需要十几秒。", ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                _tunnelError = ex.Message;
                ShowBalloon("跨网络连接启动失败", ex.Message, ToolTipIcon.Error);
            }
            RebuildTunnelMenu();
            // 等节点建立连接后再刷新远程设备
            var delay = new Timer { Interval = 12_000 };
            delay.Tick += (_, _) =>
            {
                delay.Dispose();
                RequestRemoteRefresh(scanLan: false);
            };
            delay.Start();
        }

        private void StopTunnel()
        {
            if (_remote.Imported.Any(i => IsTunnelHost(i.Host)) &&
                MessageBox.Show("关闭跨网络连接会断开经它连接的远程设备。是否继续？", AppTitle,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            Settings.TunnelEnabled = false;
            DisposeRelays();
            _tunnel.Stop();
            _tunnelError = null;
            RebuildTunnelMenu();
            RequestRemoteRefresh(scanLan: false);
        }

        private void DisposeRelays()
        {
            foreach (var relay in _relays.Values) relay.Dispose();
            _relays.Clear();
        }

        private void InstallClientDriver() => RunInstaller("Client",
            "将从程序目录的 packages 中安装 usbip-win2 远程设备驱动：\n\n" +
            "• 需要管理员权限\n• 安装时所有 USB 3.0 集线器会短暂重置（键鼠可能断开几秒）\n• 安装完成后需要重启电脑\n\n是否继续？");

        private void InstallServer() => RunInstaller("Server",
            "将从程序目录的 packages 中安装 usbipd-win 共享组件（需要管理员权限）。\n\n是否继续？");

        /// <summary>
        /// 调用随程序分发的 Install-Usbipd.ps1，从同目录 packages\ 离线安装（不联网，脚本自行提权）。
        /// 安装窗口关闭后自动刷新状态。
        /// </summary>
        private async void RunInstaller(string component, string confirmation)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var script = System.IO.Path.Combine(baseDir, "Install-Usbipd.ps1");
            var packages = System.IO.Path.Combine(baseDir, "packages");
            if (!System.IO.File.Exists(script) || !System.IO.Directory.Exists(packages))
            {
                MessageBox.Show($"程序目录缺少安装文件：\n{script}\n{packages}\\\n\n请使用完整的发布目录。",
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
            // 避免继承 PowerShell 7 的模块路径导致 5.1 加载失败
            psi.EnvironmentVariables.Remove("PSModulePath");

            try
            {
                using var process = System.Diagnostics.Process.Start(psi);
                if (process != null) await Task.Run(() => process.WaitForExit());
            }
            catch (Exception ex)
            {
                ShowBalloon("无法启动安装程序", ex.Message, ToolTipIcon.Error);
                return;
            }

            RequestRefresh();
            RequestRemoteRefresh(scanLan: false);
        }

        // ------------------------------------------------------------------ 其他

        private void ToggleAutoStart()
        {
            try
            {
                AutoStart.SetEnabled(!AutoStart.IsEnabled());
            }
            catch (Exception ex)
            {
                ShowBalloon("设置开机启动失败", ex.Message, ToolTipIcon.Error);
            }
            UpdateUi();
        }

        private async void ExitApplication()
        {
            if (_busy) return;

            var target = ResolveTarget();
            if (target?.IsBound == true)
            {
                var answer = MessageBox.Show(
                    $"“{target.Description}”仍处于共享状态（重启后依然保持）。\n\n是否先取消共享再退出？",
                    AppTitle, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (answer == DialogResult.Cancel) return;
                if (answer == DialogResult.Yes)
                {
                    _busy = true;
                    UpdateUi();
                    try
                    {
                        await Task.Run(() => Usbipd.Unbind(target));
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

            if (_remote.Imported.Any(i => IsTunnelHost(i.Host)) &&
                MessageBox.Show("退出后，经跨网络连接接入的远程设备会断开。是否退出？", AppTitle,
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;

            _pollTimer.Stop();
            _pollTimer.Dispose();
            _infoServer?.Dispose();
            DisposeRelays();
            _tunnel.Dispose();
            _watcher.Dispose();
            _tray.Visible = false;
            _tray.Dispose();
            _icons.Dispose();
            ExitThread();
        }

        private void ShowBalloon(string title, string text, ToolTipIcon icon)
        {
            if (string.IsNullOrEmpty(text)) return;
            _tray.ShowBalloonTip(BalloonMs, title, text, icon);
        }

        private static string Truncate(string text, int max) =>
            text.Length <= max ? text : text.Substring(0, max - 1) + "…";
    }
}
