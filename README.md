<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/dropbridge-white.png">
  <img src="assets/dropbridge.png" alt="DropBridge 图标" width="128" height="128">
</picture>

# DropBridge

**让 Windows 电脑用隔空投送和 iPhone、iPad、Mac 互传文件**

手机不用装 App · 不需要同一个 Wi-Fi · 不影响电脑原来的网络

[![平台](https://img.shields.io/badge/平台-Windows%2010%20%2F%2011%20x64-0078D4)](#需要准备什么)
[![网卡](https://img.shields.io/badge/网卡-RTL8821CU-555)](#需要准备什么)
[![状态](https://img.shields.io/badge/状态-内部测试-orange)](#当前状态)
[![许可证](https://img.shields.io/badge/许可证-MIT-green)](LICENSE)

[开始使用](#开始使用) · [遇到问题](#遇到问题) · [工作原理](#工作原理) · [从源码构建](#从源码构建) · [当前状态](#当前状态)

</div>

---

DropBridge 是一个托盘小程序。它用一张专用的 USB 无线网卡和 Apple 设备直接通信，所以 iPhone 的隔空投送列表里会出现你的电脑，电脑也能把文件发给附近的 Apple 设备。

- **接收**：在电脑上确认后保存照片、视频和文件，可选择信任发送设备。图片可以一键复制。
- **发送**：选文件、选设备，对方点「接受」即可；也可以在资源管理器里右键发送。
- **自动恢复**：后台组件出错时自动重启，不用手动处理。

和 Mac 近距离实测：接收约 20 MB/s，发送约 17 MB/s。测试条件和 iPhone 的数据见[当前状态](#当前状态)。

> 本仓库是 [ndpyzwy-0w0/DropBridge](https://github.com/ndpyzwy-0w0/DropBridge) 的 fork，在原项目上增加了发送功能，并改进了速度和稳定性。

## 开始使用

### 需要准备什么

| | |
| --- | --- |
| 电脑 | Windows 10 / 11，64 位 |
| 网卡 | RTL8821CU 芯片的 USB 无线网卡，USB ID 为 `0bda:c820`（只验证过这一个）。请直接插在电脑上，不要经过 Hub |
| 权限 | 第一次运行需要一次管理员权限，用来安装网卡驱动 |
| 蓝牙 | 建议有。它帮 iPhone 更快发现电脑，没有也能用 |

### 安装前请先看

- **这张网卡会归 DropBridge 专用，不能再用来上网。** 如果你正靠它联网，请先准备别的上网方式。以后可以[换回原来的驱动](#把网卡恢复成普通网卡)。
- **同型号的网卡都会受影响。** 驱动只认 `0bda:c820` 的 Wi-Fi 部分，不碰其他型号的网卡。
- **电脑自带的蓝牙可能会断开。** Windows 同一时间只用一个蓝牙，网卡自带的蓝牙可能把它挤掉，影响 AirPods 或蓝牙鼠标。处理办法：设备管理器 → 蓝牙 → 右键 **Realtek Bluetooth Adapter** → 禁用设备。

### 安装

从[发布页](https://github.com/bl3x3/DropBridge/releases)下载 `DropBridge-portable.zip`（内部测试版，没有代码签名），也可以[从源码构建](#从源码构建)。原仓库的[发布版](https://github.com/ndpyzwy-0w0/DropBridge/releases)没有发送窗口和这里的提速。

1. 把压缩包解压到普通文件夹，例如 `D:\DropBridge`。不要放进 `C:\Program Files`，那里默认没有写入权限。
2. 插上网卡，双击 `DropBridge.exe`。程序没有主窗口，只在右下角显示一个托盘图标。
3. 按提示同意安装驱动。每台电脑只需要一次。
4. 等约 10 秒，托盘提示就绪后就能用了。

第一次启动成功后会自动打开「开机自启」，可以在托盘菜单的「设置」里关掉。

### 接收文件

在 iPhone 上点分享 → 隔空投送 → **DropBridge**。

电脑弹窗会显示对方声明的设备名、文件数量和前五项内容。点「接受」只接收这一次。点「拒绝」、关闭窗口或 45 秒内未答复，本次请求都会被拒绝。有一个请求等待确认时，其他陌生设备需要稍后重试。

「信任此设备」默认不勾选。勾选并接受后，电脑会在本机记住对方的 TLS 公钥指纹，今后使用同一密钥的设备可自动投送。设备名称可以重复，首次信任前请当面核对发送方。对方未出示证书时，复选框会置灰，仍可接受本次投送。密钥变更后会重新询问。可在托盘「设置」→「清空信任设备列表」撤销全部信任。

文件默认存到 `data\received\`，双击托盘图标就能打开。实况照片和 HEIC 会多存一张 `原名-still.jpg`，方便在电脑上查看，不需要可以关掉。

重名时保留已有文件，新文件按第一个空闲序号保存，例如 `照片.jpg`、`照片-1.jpg`、`照片-2.jpg`。自动生成的 JPG 副本也遵守这条规则。

### 发送文件

1. 让对方打开接收。iPhone / iPad：控制中心 → 隔空投送 → **所有人（10 分钟）**，并保持亮屏。
2. 右键托盘图标 →「发送文件…」，选择、拖入或粘贴文件。
3. 选中设备，点「发送」，对方点「接受」。

在托盘菜单的「设置」里勾选「添加到右键『发送到』菜单」后，可以直接在资源管理器里右键发送。文件夹请先压缩成 zip。

## 遇到问题

<details>
<summary><b>手机上看不到这台电脑</b></summary>

1. 右键托盘图标查看状态。显示「设备发现异常，正在重试」时，程序会自动重连本机公告代理，恢复后重新显示「运行中」。
2. 如果电脑正在接收文件，等最后一笔接收结束再试。接收期间程序会暂停发送发现公告。
3. 没有传输任务且手机仍看不到电脑时，点「刷新连接」，等约 5 秒再试。
4. 还不行，点「重新启动后端」，约 10 秒。
</details>

<details>
<summary><b>发送窗口里看不到我的 iPhone，或显示「没有接受这台电脑」</b></summary>

通常是 iPhone 处于「仅联系人」。改成「所有人（10 分钟）」，保持亮屏，等十几秒。10 分钟后它会自动改回去，需要时再设一次。
</details>

<details>
<summary><b>提示「网卡没有响应」</b></summary>

把网卡拔下来再插回去，程序会自动重新启动。如果经常出现，换一个 USB 口，并注意网卡散热。
</details>

<details>
<summary><b>速度突然很慢</b></summary>

一般不用处理。速度低于约 0.4 MB/s 或数据中途断掉时，程序会在这次传输结束后重启网卡，并换用更窄的频宽（80 → 40 → 20 MHz），直到程序退出。

靠近一些、减少中间的遮挡会更快。两台 iPhone 同时打开隔空投送时会明显变慢，目前没有解决办法。
</details>

<details>
<summary><b>又提示要安装驱动</b></summary>

Windows 更新有时会把网卡换回 Realtek 的驱动。按提示点「是」，程序会换回来，并在 Windows 更新里隐藏那个驱动。
</details>

<details>
<summary><b>提示「端口被占用」</b></summary>

先确认没有同时运行另一个 DropBridge。装过 Hyper-V、WSL 或 Docker 的电脑可能会预留程序要用的端口 47900–47901，按提示点「是」就能修复。
</details>

<details>
<summary><b>Windows 弹出 SmartScreen 警告</b></summary>

程序没有代码签名，所以会有这个提示。
</details>

还没解决时，点托盘菜单「诊断与维护」→「复制诊断信息」，连同 `data\logs\` 里的日志一起反馈。

## 数据、升级和卸载

```text
DropBridge\
├─ DropBridge.exe   主程序
├─ backend\         后台组件
├─ setup\           网卡驱动，以及手动安装驱动的工具
├─ tools\           通知和调试脚本
└─ data\            设置、密钥、收到的文件、日志
```

- **升级**：退出程序，覆盖 `DropBridge.exe` 和 `backend\`，保留 `data\`。
- **卸载**：在托盘菜单的「设置」里取消「开机自启」和「发送到」，在「诊断与维护」里点「清理通知注册信息」，退出后删除文件夹。
- **写进系统的内容**：开机自启、「发送到」快捷方式（勾选后才有）、通知用的快捷方式和 `dropbridge://` 协议、网卡驱动及其自签证书。不安装 Windows 服务。

### 把网卡恢复成普通网卡

先退出 DropBridge，再用**管理员 PowerShell** 运行：

```powershell
# 1. 删除 DropBridge 的网卡驱动
Get-WindowsDriver -Online |
    Where-Object { $_.OriginalFileName -like '*\airbridge-winusb.inf' } |
    ForEach-Object { pnputil /delete-driver $_.Driver /uninstall /force }

# 2. 重新扫描，让 Windows 装回原来的驱动
pnputil /scan-devices
```

没有恢复时，拔插一次网卡或重启电脑。如果电脑里已经没有 Realtek 的驱动，需要先用别的方式联网，让 Windows 更新下载，或从网卡厂商官网获取。DropBridge 可能在 Windows 更新里隐藏过这个驱动，更新找不到它时，请直接安装厂商驱动。

想删掉自签证书：运行 `certlm.msc`，在「受信任的根证书颁发机构」和「受信任的发布者」里删除 `DropBridge WinUSB Driver`。

## 工作原理

隔空投送底层用的是 Apple 的无线协议 AWDL，Windows 不支持。DropBridge 直接驱动网卡，自己实现了这一整套：

```text
Apple 设备
   │  AWDL 无线
   ▼
RTL8821CU 网卡（WinUSB）
   ▼
airbridge_radio     驱动网卡：频宽、速率、聚合收发
   ▼
radio_pipe_bridge   在两个程序之间转发
   ▼
awdld               AWDL 协议：发现、主控选举、信道时隙
   ▼
awdl_netd           独立的 TCP/IP 网络栈（lwIP）
   ▼
receiving.py        接收确认、设备信任，调用 receiver.py 解包和存盘
sending.py          发送：查找设备、传输，只在发送窗口打开时运行
```

`DropBridge.exe` 负责启动、监视和重启这些组件，并提供托盘菜单、通知和发送窗口。组件之间只用本机连接。它们分成独立的程序，是因为用到的开源代码许可证不同，不能混在一起。

几个关键设计：

- **信道 149，默认 80 MHz 频宽。** 信号不好时自动换用更低的速率，持续太慢时退到更窄的频宽。
- **空闲时每秒去一次信道 6。** Apple 设备也会这样做，方便互相发现。传输中不切换，只在对方离开的 65 毫秒里暂停发数据：网卡里压着数据时换信道，会让它彻底卡死。
- **电脑担任主控。** 由它决定双方什么时候在哪个信道，这样不会错开。

## 从源码构建

需要 Windows 10/11 x64、Visual Studio 2022 或 2026（带 C++、CMake 和 Windows SDK）、MinGW、Git、PowerShell。依赖都放在 `build\deps\`，不改系统设置。

**1. 取得上游源码。** 按 [docs/sources.lock.json](docs/sources.lock.json) 里的提交，把 `winawdl`（带子模块）和 `devourer` 克隆到 `upstream\`。另外三个仓库只用于查阅和完整性检查，编译用不到。

```powershell
git -C upstream\winawdl submodule update --init --recursive
.\tools\Apply-AwdlPatches.ps1
```

devourer 的补丁由 `Build-Radio.ps1` 自动应用。

**2. 准备依赖。**

```powershell
git clone --depth 1 -b v1.0.30 https://github.com/libusb/libusb.git build\deps\libusb-src
git clone --depth 1 -b STABLE-2_2_1_RELEASE https://github.com/lwip-tcpip/lwip.git build\deps\lwip
```

- MinGW：把环境变量 `MINGW_BIN` 设成它的 `bin` 文件夹。
- Python：准备 Python 3.12 embeddable、`cryptography`、`pyOpenSSL` 和 `typing_extensions`，见 [docs/BUILD_WINDOWS.md](docs/BUILD_WINDOWS.md) 第 7 节。

libusb 和 MinGW 也可以交给 vcpkg：运行 `.\tools\Setup-BuildDeps.ps1 -WithOpenSsl`。

**3. 编译并测试。**

```powershell
.\tools\Build-Radio.ps1
.\tools\Build-Awdl.ps1
.\tools\Build-Netd.ps1 -Test        # 会占用 DropBridge 的端口，先退出正在运行的程序
.\tools\Build-Supervisor.ps1 -Test
```

**4. 打包。**

```powershell
.\tools\Package-Distributable.ps1   # 生成 dist\DropBridge 和 dist\DropBridge-portable.zip
dist\DropBridge\DropBridge.exe --check
```

### 仓库结构

```text
src/         托盘、网卡程序、网络栈、发送、蓝牙广播
patches/     对 devourer、WinAWDL、OWL 的补丁
tools/       构建、打包、诊断脚本和测试
packaging/   安装包里的说明和驱动
docs/        设计、排查记录、工作队列
evidence/    测试日志
upstream/    上游源码（不入库）
```

参与开发前请先看 [AGENTS.md](AGENTS.md)：初始化网卡、发射无线信号、更换驱动都需要使用者同意。

| 文档 | 内容 |
| --- | --- |
| [docs/WORK_QUEUE.md](docs/WORK_QUEUE.md) | 每一项工作的进度和证据，以它为准 |
| [docs/SEND_PATH.md](docs/SEND_PATH.md) | 发送功能的实现 |
| [docs/BUILD_WINDOWS.md](docs/BUILD_WINDOWS.md) · [docs/DISTRIBUTION.md](docs/DISTRIBUTION.md) | 构建和打包细节 |
| [docs/RELEASE_CHECKLIST.md](docs/RELEASE_CHECKLIST.md) | 正式发布前要完成的事 |
| [docs/STATUS.md](docs/STATUS.md) · [WORK_LOG.md](WORK_LOG.md) | 历史状态和工作记录 |

## 当前状态

内部测试中。

### 实测速度

| 内容 | 频宽 | 结果 |
| --- | --- | --- |
| Mac → 电脑，60 MB | 80 MHz | 中位 19.8 MB/s（13.7–24.4） |
| 电脑 → Mac，60 MB | 80 MHz | 中位 17.4 MB/s（13.3–18.0） |
| 两个方向同时进行 | 80 MHz | 接收 14.6 MB/s，发送 11.1 MB/s（中位） |
| 连续收发 30 分钟 | 80 MHz | 272 次（约 16 GB）全部成功，内容校验一致 |
| iPhone → 电脑，98.5 MB 压缩包 | 80 MHz | 9.9 秒，9.9 MB/s |
| iPhone → 电脑，48.9 MB 视频 | 80 MHz | 4.0 秒，12.3 MB/s |
| 电脑 → iPhone，4.2 MB，两次 | 40 MHz | 0.9 秒、1.5 秒 |
| iPhone → 电脑，0.9 MB 照片 | 40 MHz | 约 0.1 秒 |

前四行来自同一次 30 分钟的连续测试，测于 2026-12-16：Mac 上用的是测试程序，按隔空投送协议传输，距离很近；每轮之后刷新一次连接，所以接收的都是刚连上的第一个文件，连着传时更快（中位 22.7 MB/s）。iPhone 用的是系统自带的隔空投送：80 MHz 的两次测于 2026-12-16，各传一次，从点「接受」后开始计时；40 MHz 的测于 2026-12-15。

### 还没验证

- 在 80 MHz 下从电脑发送到 iPhone，以及超过 100 MB 的文件。
- 接收确认弹窗在 iPhone 上正常，iPad 和 Mac 还没试；各系统是否长期使用同一把密钥（决定勾选信任后会不会再次询问）也没有确认。
- 待机唤醒、拔插网卡后的自动恢复。
- 24 小时不间断运行。

### 正式发布前还缺

代码签名、Realtek 固件的再分发许可、在干净电脑上的完整安装测试。详见 [docs/RELEASE_CHECKLIST.md](docs/RELEASE_CHECKLIST.md)。

## 许可证

本仓库自己的代码和文档采用 [MIT](LICENSE)。第三方组件和 `patches/` 里的补丁保持各自的许可证；`airbridge_radio.exe` 为 GPL-2.0，`awdld.exe` 为 GPL-3.0-or-later，因此安装包整体不能当作 MIT 分发。详见 [NOTICE](NOTICE) 和 [docs/LICENSE_MATRIX.md](docs/LICENSE_MATRIX.md)。

项目建立在 [devourer](https://github.com/OpenIPC/devourer)、[WinAWDL](https://github.com/raph559/winawdl)、[OWL](https://github.com/seemoo-lab/owl) 和 [lwIP](https://github.com/lwip-tcpip/lwip) 之上。

<sub>项目原名 AirBridge32，内部组件仍沿用 airbridge 前缀。</sub>
