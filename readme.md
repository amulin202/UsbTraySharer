# U-Share · USB 共享托盘

面向 Windows 的 USB 设备共享工具，以系统托盘菜单提供本机设备共享、远程设备接入和跨网络配对连接。使用 C#、Windows Forms 和 .NET Framework 4.8 编写，设备共享与虚拟 USB 控制器由外部组件提供。

当前版本为 **1.0.0.0**，应用仅构建 **x64**。可从 [GitHub Releases](https://github.com/amulin202/UsbTraySharer/releases) 下载完整离线发布包。

本目录包含应用源码和 [`deploy/`](deploy/) 中的离线安装脚本、组件包，可直接从本目录构建。项目自有代码暂未指定开源许可证，第三方组件的授权详见下文。

## 功能

- 在托盘中选择本机 USB 设备、开启或取消共享，默认自动选择识别到的第一台手机。
- 搜索局域网中的共享电脑，也可手动添加 IP 地址或主机名。
- 连接、断开远程 USB 设备，显示共享状态、使用端和可获取的型号、序列号。
- 使用相同配对码建立 EasyTier 跨网络连接，通过本地中继接入远程设备。
- 支持当前用户登录后自动启动；设备变化和后台刷新会更新菜单。
- 附带 x64、ARM64 离线组件包，按电脑用途分别安装共享端或使用端。

## 运行与构建环境

| 项目 | 要求 |
| --- | --- |
| 操作系统 | Windows 10 / Windows 11 x64；离线组件目录同时保留上游 ARM64 包，应用当前仅构建 x64 |
| 应用运行时 | .NET Framework 4.8；Windows 10 1903 及之后版本、Windows 11 通常已预装 |
| 构建工具 | 支持 C# 10 和 SDK 风格项目的 .NET SDK，以及 .NET Framework 4.8 目标框架引用程序集（Targeting Pack） |
| 共享端 | usbipd-win 4.0+，安装在默认的 `%ProgramFiles%\usbipd-win\` |
| 使用端 | usbip-win2，安装在默认的 `%ProgramFiles%\USBip\`；首次安装驱动后需要重启 |
| 跨网络连接 | 发布目录内完整的 EasyTier 组件及校验清单；两端使用相同配对码 |

托盘本身按普通用户权限启动。安装驱动、开启或取消本机共享时会单独触发 UAC 提权。只接入远程设备的电脑按需安装使用端；同一台电脑也可以兼任两端。

应用项目没有显式的 NuGet `PackageReference`；JSON 解析和输入框使用 .NET Framework 自带的 `System.Web.Extensions`、`Microsoft.VisualBasic`。构建环境仍须能够解析 `net48` 引用程序集。

## 快速开始

### 从源码构建

在本目录打开 PowerShell：

```powershell
dotnet build .\UsbTraySharer.csproj -c Release
```

构建输出为 `bin\Release\net48\`。整个输出目录包含应用、配置、安装脚本和 `packages\`，分发或移动时应保持这些文件的相对位置。

```powershell
& .\bin\Release\net48\UsbTraySharer.exe
```

程序没有主窗口，启动后在系统托盘中显示图标；重复启动会提示已有实例正在运行。

### 构建与发布 x64 包

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\Build-Release.ps1
```

脚本从项目文件读取版本，构建 x64 Release，验证 EXE 架构、程序集/文件/产品版本、部署文件及组件哈希，然后在 `artifacts/` 中生成：

```text
UsbTraySharer-1.0.0.0-win-x64.zip
UsbTraySharer-1.0.0.0-win-x64.zip.sha256
```

解压整个 ZIP 后运行 `UsbTraySharer.exe`。包内包含安装脚本、离线组件、README 和依赖许可证；程序及其组件未增加本项目的数字签名。

GitHub Actions 配置见 [`.github/workflows/release.yml`](.github/workflows/release.yml)。推送与项目版本一致的 `v` 前缀标签会自动构建并发布 Release；拉取请求及手动触发只执行构建、校验和产物上传：

```powershell
git tag v1.0.0.0
git push origin main
git push origin v1.0.0.0
```

后续发布需同步更新 `UsbTraySharer.csproj` 中的版本字段和 `app.manifest` 的版本，再创建对应标签。标签版本不匹配时，构建脚本会停止发布。

### 共享本机设备

1. 插入 USB 设备，右键托盘图标。
2. 若尚未安装组件，选择“安装共享组件（usbipd-win）…”，按提示完成安装。
3. 在“选择要共享的设备”中选定设备，点击“共享此设备”并完成 UAC 确认。
4. 让使用端电脑连接该设备；结束后可在托盘菜单取消共享。

### 接入远程设备

1. 在使用端电脑运行应用，打开“使用远程设备”。
2. 按菜单提示安装 usbip-win2 远程设备驱动，并重启电脑。
3. 选择“搜索局域网中的共享电脑”，或通过“手动添加电脑…”填写共享端地址。
4. 点击远程设备进行连接；设备接入后由 Windows 按本地 USB 设备处理，再次操作可断开。

设备被远程使用时，共享端本机应用通常不能继续同时占用该设备。连接前关闭可能占用设备的程序，例如 adb 或手机管理工具。

### 跨网络连接

1. 两端均打开“跨网络连接”，在一端生成配对码，在另一端选择“输入配对码…”。
2. 两端勾选“启用跨网络连接”，等待节点和对端状态刷新。
3. 在“使用远程设备”中选择跨网络对端及其共享设备。
4. 使用期间保持托盘运行；跨网络接入依赖托盘管理的 EasyTier 进程和本地 TCP 中继。

配对码按 `XXXX-XXXX-XXXX` 显示，作为加入同一虚拟网络的凭据保存在当前用户注册表中。默认公共节点在 [`EasyTierNetwork.cs`](EasyTierNetwork.cs) 中配置，也可以通过 `TunnelPeers` 注册表值覆盖；实际连通性取决于节点和网络状态。

### 离线安装与更新组件

普通用户可在构建输出目录双击 `install-usbipd.cmd` 或 `install-usbip-client.cmd`。也可从本源码目录执行安装脚本：

```powershell
# 按需安装共享端、使用端或两者：Server / Client / All
powershell -NoProfile -ExecutionPolicy Bypass -File .\deploy\Install-Usbipd.ps1 -Component All
```

安装脚本从本地 `packages\` 选择对应架构的包，检查 `SHA256SUMS.txt` 和安装包 Authenticode 签名，不在线下载依赖。可通过 `-Upgrade` 升级已安装组件，或通过 `-PackageDir` 指定包目录。

开发者需要更新离线组件时，可在本目录运行以下脚本；这一步会联网下载，并替换 `deploy/packages/` 中的组件和校验清单：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\Update-Packages.ps1
```

该脚本获取上游发布版本。usbipd-win、usbip-win2 安装包检查签名；下载资产有 GitHub SHA-256 摘要时比对摘要；EasyTier 解压后重写本地文件哈希。更新后需重新核对组件版本及许可证，再构建发布目录。

## 目录与实现

```text
UsbTraySharer/                      # 仓库根目录
    ├── .github/workflows/release.yml
    ├── deploy/                     # 源安装脚本与离线组件包，构建时从这里复制
    │   ├── Install-Usbipd.ps1
    │   ├── install-usbipd.cmd
    │   ├── install-usbip-client.cmd
    │   ├── licenses/               # 第三方许可证原文与来源清单
    │   └── packages/
    │       ├── SHA256SUMS.txt
    │       ├── usbipd-win_5.3.0_*.msi
    │       ├── USBip-0.9.8.1-*.exe
    │       └── easytier/{x64,arm64}/
    ├── readme.md
    ├── .gitignore
    ├── UsbTraySharer.csproj
    ├── *.cs                       # 托盘、设备、网络与系统集成源码
    ├── app.manifest
    ├── icon.ico
    └── tools/
        ├── Build-Release.ps1
        ├── make-icon.ps1
        └── Update-Packages.ps1
```

构建后生成的 `bin/`、`obj/`、`artifacts/` 和本地 `.codegraph/` 索引由 `.gitignore` 排除。`deploy/packages/` 是离线部署所需的源文件，应保留；构建输出中的对应内容由这些源文件复制而来。

| 模块 | 文件 | 职责 |
| --- | --- | --- |
| 应用入口和托盘 | `Program.cs`、`TrayApplicationContext.cs`、`TrayIcons.cs` | 单实例、菜单、图标、后台刷新及交互 |
| 本机共享 | `Usbipd.cs`、`UsbDevice.cs`、`DeviceChangeWatcher.cs` | 调用 usbipd、解析设备状态、监听设备变化 |
| 远程接入 | `UsbipClient.cs`、`UsbipProtocol.cs`、`LanDiscovery.cs`、`RemoteBrowser.cs` | USB/IP 设备列表查询、电脑发现、导入和断开 |
| 设备名称 | `DeviceInfo.cs`、`ImportedDeviceNames.cs` | 在隧道内交换设备信息，补充已导入设备的型号与序列号 |
| 跨网络通道 | `EasyTierNetwork.cs`、`Socks5.cs`、`TunnelRelay.cs` | 配对、EasyTier 子进程、SOCKS5 和本地中继 |
| 系统集成 | `AutoStart.cs`、`Settings.cs`、`ProcessRunner.cs`、`PackageVerifier.cs` | 登录启动、注册表配置、进程调用及组件哈希校验 |

## 网络、配置与排查

| 项目 | 说明 |
| --- | --- |
| USB/IP | 默认 TCP 3240，局域网直连和远程设备导入使用 |
| 局域网发现 | 扫描有默认网关的网卡所在 IPv4 网段；网段大于 `/24` 时仅扫描本机所在的 `/24`，并验证 USB/IP 握手 |
| 设备信息 | TCP 3241，仅绑定 `127.77.0.1`，经隧道提供型号和序列号 |
| 本地通道 | SOCKS5、RPC 和 USB/IP 中继使用动态本地回环端口 |
| 应用配置 | `HKCU\Software\UsbTraySharer`，包括目标设备、远程主机、配对码、隧道开关和节点列表 |
| 名称缓存 | `HKCU\Software\UsbTraySharer\DeviceNames` |
| 登录启动 | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `UsbTraySharer` 值 |
| EasyTier 日志目录 | `%LOCALAPPDATA%\UsbTraySharer\easytier-log` |

USB/IP 本身没有设备访问认证。部署时应将共享端 TCP 3240 的防火墙规则限制到可信客户端；源码安装脚本提供 `-AllowedRemoteAddress` 参数。

| 现象 | 检查方式 |
| --- | --- |
| 提示缺少共享组件 | 安装 usbipd-win 4.0+，保留默认安装目录；程序不从 PATH 搜索该可执行文件 |
| 提示缺少远程设备驱动 | 安装 usbip-win2 并重启，确认默认安装目录下有 `usbip.exe` |
| 搜索不到电脑 | 确认共享端已共享设备、TCP 3240 可达；跨网段时使用手动添加或跨网络连接 |
| 设备连接失败或被占用 | 检查共享端占用该设备的程序、驱动状态和现有使用端连接 |
| 组件哈希不匹配 | 使用同一份发布包的组件和 `SHA256SUMS.txt`；重新构建完整输出目录 |
| 跨网络连接异常 | 核对两端配对码、启用状态、节点配置及 EasyTier 日志，保持两端托盘运行 |

## 参考项目、集成来源与许可证

以下清单依据 [`tools/Update-Packages.ps1`](tools/Update-Packages.ps1) 的下载仓库、实际进程调用和离线包元数据整理。版本对应当前 `deploy/packages/` 中的文件，不表示上游最新版本。清单记录可由现有文件确认的集成来源；许可证原文与下载来源另见 [`deploy/licenses/README.md`](deploy/licenses/README.md)。

| 项目与 GitHub | 当前组件 | 本项目使用方式 | 对应许可证 |
| --- | --- | --- | --- |
| [dorssel/usbipd-win](https://github.com/dorssel/usbipd-win) | 5.3.0，x64 / ARM64 MSI | 共享端后台服务和驱动，通过独立 CLI 查询、共享及取消共享本机 USB 设备 | [GPL-3.0-only，v5.3.0](https://github.com/dorssel/usbipd-win/blob/v5.3.0/LICENSES/GPL-3.0-only.txt)，另见 [COPYING.md](https://github.com/dorssel/usbipd-win/blob/v5.3.0/COPYING.md) |
| [vadimgrn/usbip-win2](https://github.com/vadimgrn/usbip-win2) | 0.9.8.1，x64 / ARM64 安装包 | 使用端虚拟 USB 控制器与 `usbip.exe`，负责远程设备导入、断开和实际 USB 数据传输 | [BSD-2-Clause，v.0.9.8.1](https://github.com/vadimgrn/usbip-win2/blob/v.0.9.8.1/LICENSE.txt) |
| [EasyTier/EasyTier](https://github.com/EasyTier/EasyTier) | 2.6.4，提交 `8428a89d` | 启动 `easytier-core.exe` 与 `easytier-cli.exe`，建立跨网络通道并查询对端 | [GNU LGPL v3，v2.6.4](https://github.com/EasyTier/EasyTier/blob/v2.6.4/LICENSE) |
| [nmap/npcap](https://github.com/nmap/npcap) | `Packet.dll`：x64 1.79、ARM64 1.80 | 随 EasyTier 包携带的原生 DLL；托盘启动隧道前也会校验它的哈希 | Npcap 自有 EULA：[v1.79](https://github.com/nmap/npcap/blob/v1.79/LICENSE)、[v1.80](https://github.com/nmap/npcap/blob/v1.80/LICENSE) |

### usbipd-win：共享端基础

- 来源为 [5.3.0 发布页](https://github.com/dorssel/usbipd-win/releases/tag/v5.3.0)，下载规则记录在组件更新脚本中。
- [`Usbipd.cs`](Usbipd.cs) 调用 `usbipd state` 获取 JSON 状态，通过 `bind` / `unbind` 管理共享。设备共享状态由上游服务持久化；托盘提供菜单和状态展示。
- 安装和升级逻辑位于 [`deploy/Install-Usbipd.ps1`](deploy/Install-Usbipd.ps1)。本项目随离线包分发其 MSI，并通过独立进程使用安装后的工具。
- 发行上游二进制时，应保留版权与 GPLv3 许可，并按 GPLv3 第 6 节采用与发行方式匹配的对应源码提供方式。相应版本源码入口为 [v5.3.0](https://github.com/dorssel/usbipd-win/tree/v5.3.0)。

### usbip-win2：Windows 使用端

- 来源为 [0.9.8.1 发布页](https://github.com/vadimgrn/usbip-win2/releases/tag/v.0.9.8.1)，对应文件名为 `USBip-0.9.8.1-x64.exe` 和 `USBip-0.9.8.1-arm64.exe`。
- [`UsbipClient.cs`](UsbipClient.cs) 调用 `usbip attach`、`usbip detach`、`usbip port`；跨网络时通过 `--tcp-port` 指向本地中继。虚拟控制器和 USB 数据面由该上游组件负责。
- 使用上游版本标签中的 BSD-2-Clause 许可。分发源码时保留版权、许可条件和免责声明；分发二进制时也需在文档或随附材料中保留这些内容。
- 上游历史及驱动的进一步来源见 [该版本 README](https://github.com/vadimgrn/usbip-win2/blob/v.0.9.8.1/README.md)。本项目未单独分发其他 USB/IP 客户端分支。

### EasyTier：跨网络通道

- [`EasyTierNetwork.cs`](EasyTierNetwork.cs) 管理上游进程生命周期，以配对码派生网络名和密钥，通过 `--no-tun`、`--no-listener`、本地 SOCKS5 和地址映射提供连接。
- [`Socks5.cs`](Socks5.cs) 与 [`TunnelRelay.cs`](TunnelRelay.cs) 对接本地代理和 USB/IP 中继；对端查询使用 EasyTier CLI 的 JSON 输出。
- 随包 x64 可执行文件的 `--version` 输出为 `easytier-core 2.6.4-8428a89d`、`easytier-cli 2.6.4-8428a89d`，与 [v2.6.4 源码](https://github.com/EasyTier/EasyTier/tree/v2.6.4) 对应。
- 此版本根目录许可证为 GNU LGPL v3，包含其引用的 GPLv3 条款。分发和修改该组件时，应按上游许可保留声明、提供适用的对应源码并满足相应条款；内部依赖的许可仍需参考上游文件。下载脚本仅提取两个 EXE 和 `Packet.dll`；随包许可证另行保存在 `deploy/licenses/`，升级组件时需同步核对。

### Npcap / Packet.dll：单独的原生组件许可

- 当前文件版本信息标注 `Insecure.Com LLC.`；x64 为 1.79，ARM64 为 1.80。其来源归属由 DLL 元数据确认，随 EasyTier 发布包进入本项目，哈希记录在 `SHA256SUMS.txt` 中。
- Npcap 标准版本使用自有 EULA。公开源码可供查阅，其再分发和产品集成授权须按该 EULA 及适用的 OEM 许可处理，详见 [Npcap 官方授权说明](https://npcap.com/oem/)；不能用 EasyTier 的 LGPL 许可概括此 DLL。
- 当前项目目录未附 Npcap OEM 授权文件；本文仅记录已发现的组件与许可来源。发布时需根据实际取得的授权确定该文件的分发方式。

### 协议与平台资料

- **USB/IP 协议**：[`UsbipProtocol.cs`](UsbipProtocol.cs) 实现版本字段 `0x0111` 的设备列表请求和解析；导入与 URB 转发由 usbip-win2 完成。可对照 [Linux 内核 USB/IP 协议文档](https://github.com/torvalds/linux/blob/master/Documentation/usb/usbip_protocol.rst) 阅读；Linux 仓库许可入口为 [COPYING](https://github.com/torvalds/linux/blob/master/COPYING) 和 [GPL-2.0](https://github.com/torvalds/linux/blob/master/LICENSES/preferred/GPL-2.0)。此处列为协议资料，现有源码未标注 Linux 代码移植来源。
- **.NET Framework / Windows Forms**：应用使用系统框架提供的托盘、菜单、注册表和 JSON API；框架及 Windows 的使用适用微软相应产品许可。本项目没有打包 .NET Framework 运行时。

### 项目自身的许可证状态

项目自有代码暂不指定许可证，当前目录未提供 `LICENSE` 文件。第三方组件继续适用各自许可证；本说明中的依赖许可与 GitHub 链接不构成对 UsbTraySharer 自有代码的重新授权。

`SHA256SUMS.txt` 用于文件完整性校验。已确认组件的许可全文随包保存在 `licenses/`；对应上游版本和源码入口记录在本文与许可来源清单中。各组件的对应源码提供要求、NOTICE 及 Npcap 授权条件继续适用。
