<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/dropbridge-white.png">
  <img src="assets/dropbridge.png" alt="DropBridge 图标" width="128" height="128">
</picture>

# DropBridge

**在 Windows 上用隔空投送和 iPhone、iPad、Mac 互传文件**

iPhone 不用装 App · 不依赖 WSL2 或虚拟机 · 不影响电脑原有 Wi-Fi

[![平台](https://img.shields.io/badge/平台-Windows%2010%20%2F%2011%20x64-0078D4)](#使用)
[![网卡](https://img.shields.io/badge/网卡-RTL8821CU-555)](#使用)
[![状态](https://img.shields.io/badge/状态-内部测试-orange)](#状态与限制)
[![许可证](https://img.shields.io/badge/许可证-MIT-green)](LICENSE)

[使用](#使用) · [工作原理](#工作原理) · [从源码构建](#从源码构建) · [状态与限制](#状态与限制) · [文档](#文档)

</div>

---

DropBridge 是一个常驻托盘的程序。它通过 WinUSB 直接驱动一张专用的 **RTL8821CU USB 无线网卡**，在用户态跑 AWDL（隔空投送底层的无线协议），让 Apple 设备把电脑当成普通的隔空投送设备。

## 使用

### 需要什么

| | |
| --- | --- |
| 系统 | Windows 10 / 11 x64，系统自带 .NET Framework 4.8 即可 |
| 网卡 | RTL8821CU，USB ID `0bda:c820`（只验证过这个 ID），建议直插不经 Hub |
| 权限 | 首次运行需要一次管理员权限，用于安装 WinUSB 驱动 |
| 蓝牙 | 建议有。用于发 beacon 帮 iPhone 发现电脑，没有也能收但更慢 |

### 安装前须知

- **这张网卡会被 DropBridge 独占。** 首次运行会把 RTL8821CU 的 Wi-Fi 接口（MI_02）换成 WinUSB，之后它**不能再用来上网**。如果你平时就靠这张 USB 网卡联网，请先准备好别的联网方式（电脑内置 Wi-Fi、网线或另一张网卡）。
- **只会动 `0bda:c820` 这一个 ID。** 驱动包只匹配 `USB\VID_0BDA&PID_C820&MI_02`，不会改其他网卡；但同型号的卡插在电脑上都会被绑定。
- **网卡自带的蓝牙可能挤掉电脑内置蓝牙。** Windows 同一时间只允许一个蓝牙收发器工作，插卡后内置蓝牙可能离线（AirPods、蓝牙鼠标断开）。临时办法：设备管理器 → 蓝牙 → 右键 **Realtek Bluetooth Adapter** → 禁用设备（[#12](https://github.com/ndpyzwy-0w0/DropBridge/pull/12) 会让托盘自动处理）。
- **随时可以恢复。** 恢复原厂驱动的步骤见下方「[恢复网卡原来的驱动](#恢复网卡原来的驱动)」。

### 安装

1. 把 `DropBridge-portable.zip` 解压到可写目录（如 `D:\DropBridge`，不要放 Program Files）。
2. 插上网卡，双击 `DropBridge.exe`，程序只在通知区域放一个托盘图标。
3. 首次运行会询问并通过 UAC 把网卡的 **MI_02（Wi-Fi）接口**换成 WinUSB（MI_00/MI_01 不动），日志在 `data\logs\driver-install.txt`。失败时可用托盘「安装驱动（首次使用）」重试，或按 `setup\README.txt`（仓库中 [packaging/setup/README.txt](packaging/setup/README.txt)）用 Zadig 手动绑定。
4. 等待 40–90 秒网卡初始化，托盘提示就绪。首次成功启动会自动开启「开机自启」。

### 接收文件

iPhone 分享 → 隔空投送 → 选 **DropBridge**。

- 文件默认存到 `data\received\`，双击托盘图标即可打开。
- 收到后弹出通知，图片可一键复制到剪贴板。
- 实况照片和 HEIC 默认额外生成 `<原名>-still.jpg`，方便直接查看。

### 发送文件

托盘菜单 →「发送文件…」，选文件（可拖放、可粘贴），选设备，点「发送」，对方点「接受」。

- iPhone / iPad 先设为：控制中心 → 隔空投送 → **所有人（10 分钟）**，并保持亮屏。
- 勾选托盘菜单「添加到右键『发送到』菜单」后，可以在资源管理器里直接右键发送。
- 文件夹要先压缩成 zip。
- 列表里没有你的设备时，见下面的常见问题。

### 托盘菜单

右键托盘图标：查看状态、发送文件、打开/更改接收文件夹、打开日志、复制诊断信息、开机自启、安装驱动、修改设备名称、清理通知注册信息、蓝牙 beacon 开关、实况图单图副本开关、传完自动刷新连接、刷新连接（约 1 秒）、重新启动后端（约 10 秒）、退出。

后端异常退出会自动重启，连续失败 5 次后停止，需手动「重新启动后端」。设置保存在 `data\settings.ini`。

### 数据放在哪

程序数据都在程序文件夹内，不写 `%LOCALAPPDATA%`，不装服务：

```text
DropBridge\
├─ DropBridge.exe   托盘程序，唯一入口
├─ backend\         radio / bridge / awdld / awdl_netd / python / receiver / beacon.ps1
├─ setup\           WinUSB 驱动包；手动绑定用的 Bind-WinUSB.cmd + Zadig
├─ tools\           Start-Chain.ps1（控制台调试，默认 dry-run）等
└─ data\            settings.ini、keys\（升级时保留）、received\、logs\<会话>\
```

写入系统的只有：HKCU 开机自启项、勾选后才有的「发送到」快捷方式、通知用的开始菜单快捷方式和 `dropbridge://` 协议、WinUSB 驱动包及其自签证书。

### 升级和卸载

- **升级**：覆盖 `DropBridge.exe` 和 `backend\`，保留 `data\`。
- **卸载**：托盘里取消「开机自启」、点「清理通知注册信息」、退出，删除文件夹。要让网卡重新能上网，按下面「恢复网卡原来的驱动」操作。

### 恢复网卡原来的驱动

让 RTL8821CU 重新作为普通 Wi-Fi 网卡使用。先退出 DropBridge，然后用**管理员 PowerShell** 执行：

```powershell
# 1. 从驱动库删除 DropBridge 的 WinUSB 驱动包（同时解除设备绑定）
Get-WindowsDriver -Online |
    Where-Object { $_.OriginalFileName -like '*\airbridge-winusb.inf' } |
    ForEach-Object { pnputil /delete-driver $_.Driver /uninstall /force }

# 2. 重新扫描硬件，Windows 会装回 Realtek 驱动（netrtwlanu.inf）
pnputil /scan-devices
```

没有恢复时拔插一次网卡或重启电脑。如果系统里从来没有装过 Realtek 驱动，需要接网线或用其他网卡连上 Windows 更新，或者去 Realtek / 网卡厂商官网下载驱动。

不想用命令行的话：`pnputil /enum-drivers` 找到「原始名称」为 `airbridge-winusb.inf` 的那一项，记下它的 `oemNN.inf`，然后执行 `pnputil /delete-driver oemNN.inf /uninstall /force`。

可选：删除自签证书。`certlm.msc` → 「受信任的根证书颁发机构」和「受信任的发布者」→ 证书 → 删除 `DropBridge WinUSB Driver`。

### 常见问题

<details>
<summary><b>手机列表里看不到 DropBridge</b></summary>

确认托盘状态为「运行中」、beacon 开着，再点「刷新连接」（约 1 秒）。正常时 `awdld.log` 里有 `peers 1`。
</details>

<details>
<summary><b>托盘提示「网卡没有响应…请把网卡拔下来、重新插上」</b></summary>

拔下网卡再插回，程序会自动重新启动后端。
</details>

<details>
<summary><b>速度突然很慢</b></summary>

不用操作。传输速度低于约 0.4 MB/s 时，程序会在传完后自动重启网卡，并在退出前改用 20 MHz。两台 iPhone 同时开隔空投送也会明显变慢（Q51）。
</details>

<details>
<summary><b>发送时列表里没有我的 iPhone</b></summary>

1. 把 iPhone 的隔空投送改成「所有人（10 分钟）」，保持亮屏，等十几秒。10 分钟后它会自动改回「仅联系人」。
2. 窗口显示「没有接受这台电脑」时，对方回绝了这台电脑的证书，通常是它仍处于「仅联系人」。改成「所有人」后稍等即可。2026-12-15 已用 iPhone 实测发送成功，见 [docs/SEND_PATH.md](docs/SEND_PATH.md)。
</details>

<details>
<summary><b>Windows 弹 SmartScreen 警告</b></summary>

程序没有代码签名，属预期现象。
</details>

## 开发

### 工作原理

```text
iPhone ──AWDL──▶ RTL8821CU（MI_02 = WinUSB）
  └▶ airbridge_radio.exe    devourer 用户态驱动（libusb），TCP 47900
  └▶ radio_pipe_bridge.exe  命名管道 ↔ TCP
  └▶ awdld.exe              OWL 的 AWDL 控制面（打补丁，走 IPC 后端）
  └▶ awdl_netd.exe          lwIP 用户态网络栈、mDNS 与 TCP 8771 代理
  └▶ receiver.py            AirDrop TLS / HTTP / DVZip 接收、落盘

发送：sending.py（窗口打开时才运行）──▶ awdl_netd 的 8772 出站代理 ──▶ 同一条链路
```

`DropBridge.exe`（C# WinForms）负责按序拉起后端、看门狗、设置、通知和驱动安装。各组件为独立进程，避免 GPL-2.0（devourer）与 GPL-3.0（OWL）代码混合。

固定配置为信道 149 / 40 MHz（速度异常时退回 20 MHz）、Windows 担任同步主控、`social` 信道序列、TCP 合并开启，均由真机对比确定，背景见 [docs/FINAL_PLAN.md](docs/FINAL_PLAN.md) 和 [docs/STATUS.md](docs/STATUS.md)。

### 仓库结构

```text
src/         supervisor（托盘）、sfx、radio_usb、awdl_netd、beacon
patches/     对 devourer、WinAWDL、OWL 的补丁
tools/       构建、打包、诊断脚本和测试
packaging/   包内 README、WinUSB 驱动包、手动绑定工具
assets/      图标
docs/        计划、审计、排障记录、工作队列
evidence/    日志、抓包摘要、测试记录
upstream/    上游原样副本（不入库），按 docs/sources.lock.json 恢复
```

### 从源码构建

需要 Windows 10/11 x64、Visual Studio 2022（MSVC + CMake）、PowerShell、Git。依赖都放在 `build\deps\`，不改系统 PATH。

**1. 恢复上游并打补丁。** 按 [docs/sources.lock.json](docs/sources.lock.json) 把五个上游仓库克隆到 `upstream\<name>`（winawdl 需带子模块），然后运行 `.\tools\Apply-AwdlPatches.ps1`。

**2. 准备依赖。** 运行 `.\tools\Setup-BuildDeps.ps1 -WithOpenSsl`；另外手动放置 lwIP 与 lwip-contrib 到 `build\deps\`（Q50 用 `STABLE-2_2_1_RELEASE`），以及 Python 3.12 embeddable + `cryptography` 到 `build\python-embed`。

**3. 编译。**

```powershell
.\tools\Build-Radio.ps1
.\tools\Build-Awdl.ps1
cmake -S src\awdl_netd -B build\awdl_netd -A x64
cmake --build build\awdl_netd --config Release
ctest --test-dir build\awdl_netd -C Release
.\tools\Build-Supervisor.ps1 -Test
```

**4. 打包。**

```powershell
.\tools\Package-Distributable.ps1
dist\DropBridge\DropBridge.exe --check     # 应 exit 0
```

细节见 [docs/BUILD_WINDOWS.md](docs/BUILD_WINDOWS.md) 和 [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md)。

> [!IMPORTANT]
> 诊断脚本（`Inspect-Hardware.ps1`、`Check-Binding.ps1`、`Collect-Session.ps1`、`analyze_session.py` 等）在 `tools/`。初始化网卡、发射无线帧、换驱动均需用户授权，见 [AGENTS.md](AGENTS.md)。

### 文档

| 文档 | 内容 |
| --- | --- |
| [docs/WORK_QUEUE.md](docs/WORK_QUEUE.md) | **进度以此为准**，每项附证据 |
| [WORK_LOG.md](WORK_LOG.md) | 工作记录 |
| [docs/STATUS.md](docs/STATUS.md) | 当前状态快照 |
| [docs/RELEASE_CHECKLIST.md](docs/RELEASE_CHECKLIST.md) | 发布前核对清单 |
| [docs/FINAL_PLAN.md](docs/FINAL_PLAN.md) · [PLAN.md](docs/PLAN.md) · [PHASE0_AUDIT.md](docs/PHASE0_AUDIT.md) | 方案、计划与审计 |
| [docs/LICENSE_MATRIX.md](docs/LICENSE_MATRIX.md) | 许可证核查 |
| [docs/SEND_PATH.md](docs/SEND_PATH.md) | 发送方向的实现、排查记录和现状 |

## 状态与限制

源码实现、本机编译、本机硬件、真实文件传输四层分开记录。2026-12-15 的改动（Q74–Q77）已编译，与 Mac 上的测试程序做了多轮实测，用户用 iPhone 确认收发正常；**待机唤醒、拔插网卡还没有复测**。

| 实测（真实文件字节 / 墙钟时间） | 结果 | 出处 |
| --- | --- | --- |
| Mac → 电脑，30 MB × 6 | 8.8–10.0 MB/s | Q75 |
| 电脑 → Mac，20 MB × 20 | 4.9–7.5 MB/s | Q76 |
| 双向各 20 次、其间刷新连接 6 次 | 40/40 成功 | Q75 / Q76 |
| 电脑 → iPhone，4,197,888 B × 2 | 0.9 s / 1.5 s（4.7 / 2.8 MB/s） | Q77 |
| iPhone → 电脑，907,264 B 照片 | 约 0.1 s | Q75 |
| iPhone → 电脑，1,207,111 B 图片（旧版） | 1.23 s（0.98 MB/s） | Q45 |
| iPhone → 电脑，29,456,959 B 视频（旧版） | 26.84 s（1.10 MB/s） | Q46 / Q54 |
| 两台 iPhone 同时在线（旧版） | 0.08–0.12 MB/s | Q51 |

**未解决**

- iPhone 上只测过几 MB 的小文件，大文件速度未测（Q75 / Q77）
- 首次传输后发现丢失：找到并修复了可能的根因，Mac 上连续多次传输正常，iPhone 传完后再次发送正常，长时间使用待观察；多机降速未处理（Q51 / Q74）
- 24 小时常驻测试未完成（Q7）
- `/Discover` 分块解析过严（Q43）
- 驱动「未绑定 → 已绑定」未真机验证（Q53）

**对外分发前还缺**：Realtek 固件再分发授权、代码签名、干净机器验收（Q13）、WinUSB 回滚演练、包内第三方许可证文本补全。详见 [docs/RELEASE_CHECKLIST.md](docs/RELEASE_CHECKLIST.md)。

## 许可证

本仓库原创代码和文档采用 [MIT](LICENSE)。第三方组件、`patches/` 补丁及链接 GPL 代码的二进制（`airbridge_radio.exe` 为 GPL-2.0，`awdld.exe` 为 GPL-3.0-or-later）保持各自许可证，因此发布包整体不能当作 MIT 分发。范围见 [NOTICE](NOTICE) 和 [docs/LICENSE_MATRIX.md](docs/LICENSE_MATRIX.md)。

<sub>项目原名 AirBridge32，对用户显示名自 2026-10-30 起为 DropBridge（Q49）；内部组件仍沿用 airbridge 前缀。</sub>
