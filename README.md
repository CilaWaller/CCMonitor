<p align="center">
  <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/brand-mark-256.png" width="112" alt="CCMonitor">
</p>

<h1 align="center">CCMonitor V4</h1>

<p align="center">
  <b>Windows x64 桌面监控工具</b> · WinUI 3 · 最新版本 <code>v4.16.1</code>
</p>

<p align="center">
  AI Coding Plan 余量 · 本机与远程设备状态 · 任务栏悬浮条 · 托盘图标 · 屏保
</p>

---

CCMonitor 常驻任务栏与系统托盘，把 **AI Coding Plan 余量**、**设备状态** 与 **系统性能** 收进一条悬浮条和一个主窗口：打开总览看额度，切到设备看各台机器，点开性能看每核与 GPU 曲线。

> WinUI 3 版本在 `V4` 分支独立维护；本分支（`main`）保留早期 Python 版本。

## 功能

| 页面 | 说明 |
|---|---|
| **总览** | 供应商额度卡片、正常 / 预警 / 告警 / 未就绪汇总、出口 IP 归属、最近事件 |
| **设备** | 本机与 Linux、fnOS、OpenWrt 统一管理；SSH 长连接池 + 每设备独立并发；卡片含 CUDA / 显存 / 温度与 2×2 历史图 |
| **性能** | CPU 每核占用、GPU / CUDA、内存、磁盘与网络吞吐，带历史曲线 |
| **路由** | OpenWrt 设备详情：系统信息、接口、在线设备与逐目标延迟 |
| **密码本** | 统一保管供应商与设备凭据；配置导出时保持口令加密 |
| **悬浮条** | 任务栏悬浮条的样式、内容与显隐开关 |
| **屏保** | 8 套主题、空闲自动启动、即时预览 |
| **设置** | 配置导入导出、备份恢复、插件管理、启动项与外观 |

### 监控范围

- **供应商余量**：火山方舟 Coding Plan、OpenCode Go、OpenAI Codex（ChatGPT Plan）、DeepSeek 开放平台，以及 CommandCode 等适配器插件。
- **设备**：Windows 本机，以及通过 SSH 接入的 Ubuntu / Linux、fnOS、OpenWrt。
- **指标**：CPU（含每核）、内存、磁盘、网络、GPU / CUDA、显存、温度与进程占用。

### 任务栏悬浮条

内置 5 种样式：`原生 · 微点`、`点阵卡片`、`潮汐 · 流线`、`棱镜 · 冰透`、`月相 · 弦月`。悬浮条高度跟随任务栏客户区，随 DPI 与任务栏尺寸自动缩放，可显示额度、设备指标与出口 IP 国旗。

## 屏保主题

8 套主题全部由 C 渲染器绘制，自适应分辨率与高 DPI，支持多屏。

<table>
  <tr>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/axis.png" width="400" alt="霓虹节拍"><br>
      <b>霓虹节拍</b> · <code>axis</code>
    </td>
    <td align="center" width="50%">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/bento.png" width="400" alt="四窗"><br>
      <b>四窗</b> · <code>bento</code>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/dusk.png" width="400" alt="暮湾"><br>
      <b>暮湾</b> · <code>dusk</code>
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/editorial.png" width="400" alt="晨刊"><br>
      <b>晨刊</b> · <code>editorial</code>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/luna.png" width="400" alt="月相"><br>
      <b>月相</b> · <code>luna</code>
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/poster.png" width="400" alt="满幅海报"><br>
      <b>满幅海报</b> · <code>poster</code>
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/prism.png" width="400" alt="水墨山岚"><br>
      <b>水墨山岚</b> · <code>prism</code>
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/CilaWaller/CCMonitor/V4/v4_fluid/prototype/Assets/SaverThemes/tide.png" width="400" alt="潮汐"><br>
      <b>潮汐</b> · <code>tide</code>
    </td>
  </tr>
</table>

## 安装与升级

从 [Releases](https://github.com/CilaWaller/CCMonitor/releases) 下载最新版：

| 产物 | 用途 |
|---|---|
| `CCMonitor-Setup-4.16.1.exe` | 安装版（Inno Setup） |
| `CCMonitor.V4-win-x64-4.16.1.zip` | 便携版，完整解压后运行 `CCMonitor.V4.Prototype.exe` |
| `SHA256SUMS-4.16.1.txt` | 校验和 |

- 覆盖安装请选择原目录。旧版如果只缩到托盘，请先手动退出再安装；强制关闭可能丢失未保存的修改。
- 安装包未做代码签名，下载后请核对 SHA-256。
- 版本号唯一来源是 `v4_fluid/VERSION.txt`，构建脚本据此注入程序集、安装器与产物文件名。

## 插件

三类插件都可独立开发，目录内附 `VIBE-CODING.md` 规范与 SDK：

| 类型 | 目录 | 说明 |
|---|---|---|
| 供应商 | `v4_fluid/plugins/providers/` | 声明式 JSON 或 .NET 托管适配器（`adapter.dll`），支持多步会话、签名与续期 |
| 悬浮条 | `v4_fluid/plugins/bars/` | 任务栏悬浮条样式 |
| 屏保 | `v4_fluid/plugins/savers/` | C 渲染主题，导出 `ccm_saver_v1` |

插件以当前用户权限运行，没有沙箱。仅安装可信插件，参阅 `v4_fluid/plugins` 下各目录的 `VIBE-CODING.md`。

插件体系总览（目录布局、三类 ABI、SDK、构建打包与安全边界）见 [`v4_fluid/plugins/README.md`](https://github.com/CilaWaller/CCMonitor/blob/V4/v4_fluid/plugins/README.md)。

## 从源码构建

使用 Windows x64、PowerShell 7、Windows SDK（含 makepri）、.NET SDK 8、MinGW-w64、CMake。根目录 `tools/dotnet` 与 `tools/mingw64` 指向各自安装目录，`v2_baseline/tools` 下放置 cmake 和 mingw64 目录或对应目录联接。构建安装器另需安装 Inno Setup 6 和 ChineseSimplified.isl 中文语言文件。工具链及 NuGet 缓存不入库。

在仓库根目录执行以下命令。首次构建需要能访问 NuGet。

```powershell
pwsh -NoProfile -File ./v4_fluid/plugins/build-native.ps1
New-Item -Force -ItemType Directory v4_fluid/core_dll/build
Copy-Item v4_fluid/prototype/build/native413/ccm_core.dll v4_fluid/core_dll/build/
./tools/dotnet/dotnet.exe restore v4_fluid/prototype/CCMonitor.V4.Prototype.csproj -r win-x64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true
pwsh -NoProfile -File ./build-all.ps1 -NoBump
```

产物位于 `v4_fluid/prototype/dist`。只需便携版可追加 `-SkipInstaller`。`v2_baseline` 仅保留原生核心编译所需的子集。

## 数据与隐私

- 配置、密码本与设备凭据保存在本机用户目录；导出的备份包含密码本和设备凭据，请保持口令加密，不要上传备份或日志。
- 供应商额度查询只访问对应服务的域名；设备页通过 SSH 连接你配置的主机。
- 出口 IP 归属通过公共 IP 查询接口获取，仅用于显示国家/地区国旗。

## 许可

本项目原创代码采用 MIT，见 LICENSE。第三方库、运行时、IEEE OUI 厂商数据以及供应商品牌标识保留各自的权利和条款，详见 `v4_fluid/prototype/THIRD-PARTY-NOTICES.txt`。商标仅用于标识对应服务。
