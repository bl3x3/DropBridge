# Windows 构建记录：devourer RTL8811CU/8821CU（Phase 0 任务 2）

状态：**通过**（2026-10-27，本机）。结论：Windows 11 + MSVC 可以构建 C8821C-only 的 devourer 静态库、`rxdemo`、`txdemo`，并通过 71 项无硬件自检；**尚未接入网卡，未做任何硬件测试**。

> 第 1–6 节是 2026-10-27 Phase 0 的构建记录，当时的 devourer 是 `f7e0731`；现在锁定的版本以 [sources.lock.json](sources.lock.json) 为准：2026-10-30 升到 `34a9e6f`（提交 `5331892`，WORK_QUEUE 中 devourer 那一行 Q50）；同日早些时候的完整编译记录里用的仍是 `f7e0731`。第 5、6 节的「未覆盖」和「下一步」是当时的状态，后来的进展见 [WORK_QUEUE.md](WORK_QUEUE.md)。最近一次完整编译（Q50，2026-10-30）的记录在 [compile-windows-2026-10-30.log](../evidence/compile-windows-2026-10-30.log)，手动准备的依赖见第 7 节。

## 1. 环境

| 项 | 值 |
| --- | --- |
| 系统 | Windows 11 x64（10.0.22631） |
| 编译器 | MSVC 19.44.35228.0（D:/VSBuildTools，x64） |
| Windows SDK | 10.0.26100.0 |
| CMake | 3.31.6-msvc6 |
| 生成器 | Visual Studio 17 2022 |
| 依赖管理 | vcpkg 2026-09-26（隔离在 `build/deps/vcpkg`） |
| libusb | 1.0.30（`x64-windows`，动态库） |
| pkgconf | 3.0.3 |
| OpenSSL | 3.6.5（`x64-windows`，用于 station 加密自检） |
| 源码 | OpenIPC/devourer `f7e073175852eeb87ccab7bfa619c41156a1b26b` |
| 构建时间（UTC） | 2026-10-27T04:40Z |

## 2. 依赖隔离

依赖全部放在被 `.gitignore` 排除的 `build/deps/` 下，没有执行 `vcpkg integrate install`，没有改 PATH，没有改驱动或网络。

```powershell
powershell -ExecutionPolicy Bypass -File tools/Setup-BuildDeps.ps1 -WithOpenSsl
```

该脚本做三件事：浅克隆 vcpkg、bootstrap、安装 `libusb:x64-windows`、`pkgconf:x64-windows`，以及可选的 `openssl:x64-windows`。

## 3. 配置

```powershell
powershell -ExecutionPolicy Bypass -File tools/Build-Devourer.ps1
```

等价的核心参数：

```text
-S upstream/devourer -B build/devourer-8821c -G "Visual Studio 17 2022" -A x64
-DCMAKE_TOOLCHAIN_FILE=build/deps/vcpkg/scripts/buildsystems/vcpkg.cmake
-DVCPKG_TARGET_TRIPLET=x64-windows
-DPKG_CONFIG_EXECUTABLE=<...>/pkgconf.exe
-DDEVOURER_JAGUAR2_8821C=ON
其余 DEVOURER_JAGUAR1/8814/JAGUAR2_8822B/JAGUAR3_*/8733B/KESTREL_* 全部 OFF
```

两个关键点：

1. **必须让 pkgconf 输出 MSVC 语法。** CMake 的 `FindPkgConfig` 不会自动加 `--msvc-syntax`；不加时 `-L... -llibusb-1.0` 无法被 MSVC 链接器使用。构建脚本设置 `PKG_CONFIG_ARGN=--msvc-syntax`，pkgconf 输出 `/libpath:... libusb-1.0.lib`。
2. **路径含空格可用。** 项目位于 `J:\New soft project\DropBridge`，pkgconf 的转义由 CMake 的 `separate_arguments` 还原，配置与构建均通过。

## 4. 结果

### 产物（`build/devourer-8821c/Release/`）

| 文件 | 字节 | SHA-256 |
| --- | --- | --- |
| `devourer.lib` | 4093620 | `DAF9E9FB950F5A790760CE4156BAB4F558088F37AE53478B9E2299571CA84828` |
| `rxdemo.exe` | 745472 | `00C497B40C2E5F4A9E181E7016735DCA342A6D8D7C6BF1706E6A93C4132D3032` |
| `txdemo.exe` | 765952 | `E019A277AFA65AFA0FC2866ED92A7A6551A00F9517737B7B7381BCF4A9FB6FEB` |
| `libusb-1.0.dll` | 166400 | `2BF9787665FD31E9394F3DCC87CC144CF932BAFD135204A990F16A1749FA5BFA` |

所有目标（库、demos、自检程序）编译成功，退出码 0。

### 无硬件自检（ctest）

```text
100% tests passed, 0 tests failed out of 74
Total Test time (real) = 3.73 sec
```

3 项跳过，均与 8821C 无关：

- `la_csi_math`：依赖未安装的 Python 数值环境；
- `mt7612u_usb_ids_vs_mt76`、`mt7612u_initvals_generated`：MT7612U 支持默认关闭。

安装 OpenSSL 后新增并通过的加密自检：

- `supplicant`、`station_sm`、`ccmp_framing`；
- `sta_client_headless` 在 CMake 里是 **Linux-only**（数据面依赖 TAP，`<linux/if_tun.h>`），Windows 上按设计不构建，不是失败。

### 日志

| 文件 | 内容 |
| --- | --- |
| `evidence/build-8821c-configure-full.log` | 完整配置：编译器、PkgConfig 3.0.3、libusb 1.0.30 的识别过程 |
| `evidence/build-8821c-configure.log` | 构建脚本最近一次（增量）配置输出 |
| `evidence/build-8821c-build.log` | 编译输出与警告 |
| `evidence/build-8821c-ctest.log` | 74 项自检结果 |
| `evidence/usb-probe-*.log` | 只读 USB 探针的配置与编译日志 |
| `evidence/build-configure.log` | 第一次缺 PkgConfig 的失败记录，保留作历史 |

### 已知警告

编译期大量 `C4819`（源文件含非当前代码页 936 的字符）。这是上游源码里的非 ASCII 注释在中文系统上的提示，不影响产物；没有改上游文件去消除它。

### 已知构建异常（可重试）

第一次在已有构建目录上加入 OpenSSL 后，MSBuild 报：

```text
CUSTOMBUILD : CMake error : Cannot restore timestamp ".../CMakeFiles/generate.stamp"
error MSB8066: CMakeLists.txt 的自定义生成已退出，代码为 1
```

这是 CMake 重新生成构建文件时写时间戳失败（不是源码错误）；重跑一次 `Build-Devourer.ps1` 即通过。再出现时先重试一次，仍失败再检查杀毒软件/文件系统是否锁住 `build/devourer-8821c/CMakeFiles/generate.stamp`。

## 5. 未覆盖 / 不能据此宣称

- **没有硬件证据**：没有打开设备、没有下载固件、没有收发包、没有测吞吐。
- **没有构建 WinAWDL `radio`**：它当前只配置 8852C + PCIe/regproxy；8821C USB 版 radio 尚未编写，见 `docs/RADIO_CONTRACT.md`。
- **没有验证 Windows 设备绑定**：WinUSB/libusb 还需要目标接口、INF 和恢复方案，见 `docs/HARDWARE_INTAKE.md` 与 `docs/BINDING_RUNBOOK.md`。
- **没有构建 Linux-only 自检**：`sta_client_headless` 等 TAP 相关目标不在 Windows 覆盖范围内。

## 6. 下一步

1. 目标网卡已接入并记录（`0bda:c820`，MI_02 现由 `netrtwlanu` 管理）；绑定前建议直连主板 USB 口。
2. 按 `docs/BINDING_RUNBOOK.md` 以管理员绑定 MI_02，再用 `build/usb_probe/Release/usb_probe.exe` 做只读 open/claim 验证。
3. 获得单独授权后才做 `Init`/RX/TX；Phase 1 的通过标准仍是 `docs/PLAN.md` 中的三次重复、独立见证、TX report 关联，而不是本页的编译成功。

## 7. 手动准备、没有锁定的依赖

下面两项没有准备脚本，也不在 [sources.lock.json](sources.lock.json) 里。表中是**最近一次完整编译（Q50，2026-10-30）用的版本**，摘自 [compile-windows-2026-10-30.log](../evidence/compile-windows-2026-10-30.log) 和 WORK_LOG 的 Q50 条目。这只是那次构建的记录，不是经过验证的锁定版本，换版本后是否还能编译、能否跑出原来的速度都没有验证过。

| 依赖 | 放在哪 | Q50 用的版本 |
| --- | --- | --- |
| lwIP | `build\deps\lwip`（`src/awdl_netd/CMakeLists.txt` 要求其中有 `src/core/init.c`） | `STABLE-2_2_1_RELEASE`，提交 `77dcd25a72509eb83f72b033d219b1d40cd8eb95` |
| lwip-contrib | `build\deps\lwip-contrib`（要求其中有 `ports/win32/sys_arch.c`） | 与 lwIP 同一源码树（构建日志原话「contrib 来自同一源码树」） |
| Python | `build\python-embed` | 官方 Python 3.12.10 embeddable x64 |
| Python 包 | 装进 `build\python-embed` | cryptography 50.0.2、cffi 2.1.1、pycparser 3.12 |

Q85 起，托盘用 `receiving.py` 接收。已有上述依赖时，再向内嵌环境加入两项纯 Python 依赖，保留 dist-info 中的许可证文本。

```powershell
python -m pip install --target build\python-embed\Lib\site-packages --only-binary=:all: --no-deps pyOpenSSL==26.5.1 typing_extensions==4.16.0
```

在已打补丁的 WinAWDL 副本和安装了这些依赖的开发 Python 上，运行 `python -m unittest src/receiver/test_receiving.py src/sender/test_received_names.py`。两项测试都不需要网卡。日常接收使用托盘程序，诊断用 `Start-Chain.ps1 -Run` 仍直接调用上游接收器，无托盘确认。

- 更早的文档写过 lwIP 2.2.2，但它从未锁定，Q50 时远程也没有 `STABLE-2_2_2_RELEASE` 标签；Q50 的构建因此不是历史测试包的逐字节重建。
- 这几项没有写进 `sources.lock.json`：`tools/check_project.py` 要求该文件恰好 5 项，并且每项都要在 `upstream/<name>` 下有已恢复的副本。
