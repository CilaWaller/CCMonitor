# CCMonitor 插件体系

CCMonitor 的界面能力由三类可独立开发的插件组成：**供应商额度**、**任务栏悬浮条**、**屏保主题**。三类插件各自拥有独立的清单、ABI、SDK 与构建脚本，插件在运行期从程序目录加载，无需重新编译宿主。

> 本文是插件体系的总览与索引；每一类的完整契约以对应目录下的 `VIBE-CODING.md` 为准。

## 目录布局

```text
<程序目录>/
└─ Plugins/
   ├─ providers/            # 供应商额度
   │  └─ <id>/
   │     ├─ provider.json   # 声明式清单（或 plugin.json + adapter.dll）
   │     └─ adapter.dll     # 可选：.NET 托管适配器
   ├─ bars/                 # 任务栏悬浮条
   │  └─ <id>/
   │     ├─ plugin.json
   │     └─ bar.dll
   └─ savers/               # 屏保主题
      └─ <id>/
         ├─ plugin.json
         ├─ preview.png     # 16:9 预览图
         └─ saver.dll
```

源码树中的对应位置：`v4_fluid/plugins/{providers,bars,savers}/`；屏保主题的源码在 `v4_fluid/scr/styles/`。

## 三类插件对比

| 类型 | 作用 | 清单 | 入口 / ABI | SDK | 规范 |
|---|---|---|---|---|---|
| 供应商 | 查询 AI Coding Plan 余量、重置时间与余额 | `provider.json` 或 `plugin.json` | `IQuotaAdapter`（`adapter.dll`），ApiVersion = 1 | `providers/SDK/` | `providers/VIBE-CODING.md` |
| 悬浮条 | 任务栏悬浮条的一帧绘制 | `plugin.json` | `BarPlugin : IBarPlugin`（`bar.dll`），ApiVersion = 1 | `bars/SDK/` | `bars/VIBE-CODING.md` |
| 屏保 | 全屏屏保主题渲染 | `plugin.json` | `ccm_saver_v1`（`saver.dll`），结构尺寸校验 | `savers/SDK/` | `savers/VIBE-CODING.md` |

## 供应商插件（providers）

两种接入方式，按服务端鉴权复杂度选择：

1. **声明式 JSON**（`provider.json`，参考 `SDK/example.json`）
   一次 HTTP 请求即可拿到标准 JSON 额度时使用。配置 `fields`、`request` 与 `mapping.windows`，支持：
   - `usedPath` + `capPath`：分别给出已用值与上限；
   - `remainingPath`：直接给出剩余值；
   - `balancePath`：余额型额度。
2. **托管适配器**（`adapter.dll`，参考 `SDK/Demo.cs`）
   多步会话、签名、票据续期、独立的重置接口或非标准响应时使用。实现 `IQuotaAdapter`：
   - `ApiVersion` 返回 `1`；
   - `IsConfigured(fields)`：可能运行在界面线程，不访问网络、不做耗时操作；
   - `QueryAsync(fields, CancellationToken)` 返回 `PluginQueryOutcome`；
   - 成功时给出 `WindowSnapshot[]`：`Level`（如 `5h`、`weekly`、`monthly`）、`UsedPercent`（0～100）、`ResetMs`（Unix 毫秒，未知填 0），余额放 `Extra`；
   - 失败返回非零状态与简短脱敏错误，不回显服务端原文；空值和无效分母不能冒充 0%。

宿主负责刷新周期、缓存与取消，单次托管适配器请求最长 60 秒；插件不要自行轮询。原生 `provider.dll` 只承担旧账号的兼容工作，新供应商无需注册原生枚举。两步鉴权的本地示例见 `SDK/demo.py` + `SDK/sessiondemo.json`。

## 悬浮条插件（bars）

- 目标 Windows x64、.NET 8；程序集提供全局 `public sealed class BarPlugin`，实现 `IBarPlugin`，公开无参构造。
- `Render` 的参数与顺序以 `SDK/Example.cs` 为准；返回长度为 `Width × Height` 的**预乘 Alpha BGRA** 像素数组，使用宿主提供的 `DrawText`、`Measure`、`FillRoundRectAt`。设备上下文只在当前帧借用，不得销毁或缓存。
- 清单 `plugin.json`（UTF-8，≤ 16 KiB）：`Id` 1～30 位小写字母/数字/下划线/连字符且与文件夹同名，`Name` 为显示名，`Version` 固定 1，`Width` 64～320，`Gap` 0～32（以基准高度 64 计算）。
- 内置 5 款：`原生 · 微点`、`点阵卡片`、`潮汐 · 流线`、`棱镜 · 冰透`、`月相 · 弦月`。

## 屏保插件（savers）

- 导出 `ccm_saver_v1(unsigned state, unsigned style)`，先比较两个结构尺寸，失败返回 `NULL`；返回静态 `saver_style`，提供 `init`、`release`、`render`。
- 宿主管理窗口、双缓冲与输入；主题通过 `show_clock`、`show_metrics`、`show_quota` 控制各区域，`sampled` 为假时避免伪造数值。供应商上限 8 个、每个最多 8 行，余额无百分比。
- 动画按时间参数 `t` 计算，不能假设固定帧率；不要缓存敏感字段、发起网络请求或修改宿主画布生命周期。
- 清单包含 `Id`、`Name`、`Version`、`Engine`；预览图按 16:9 保存。新主题重启后在屏保页展开全部主题。
- 验证：使用 SDK 的 `/dump` 检查 1920×1080 到 3840×2160，核对缺数据、窄屏与开关；出现 `missing` 或 `incompatible` 时检查位数、导出名、结构尺寸与主题 ID。
- 内置 8 套：霓虹节拍、四窗、暮湾、晨刊、月相、满幅海报、水墨山岚、潮汐。

## 构建与打包

在仓库根目录执行（工具链要求见根 README 的「从源码构建」）：

```powershell
# 原生核心 + 原生供应商 DLL（CMake / MinGW，含 ctest）
pwsh -NoProfile -File ./v4_fluid/plugins/build-native.ps1

# 托管供应商适配器（CommandCode 等）
pwsh -NoProfile -File ./v4_fluid/plugins/build-adapters.ps1 -Destination <Plugins\providers> -HostDll <CCMonitor.V4.Prototype.dll>

# 悬浮条插件
pwsh -NoProfile -File ./v4_fluid/plugins/build-bars.ps1 -Destination <Plugins> -HostDll <CCMonitor.V4.Prototype.dll>

# 屏保主题（可选子集：-Themes axis,bento）
pwsh -NoProfile -File ./v4_fluid/scr/styles/build-themes.ps1

# 组装完整便携包插件目录（复制全部插件、SDK 与 VIBE-CODING.md）
pwsh -NoProfile -File ./v4_fluid/plugins/package.ps1 -Destination <便携包根目录>
```

`package.ps1` 会把三类插件、各自的 SDK 与 `VIBE-CODING.md` 一起放进便携包，屏保 SDK 还附带共享层的 `canvas.c` 与 `style_api.h`。

## 安全边界

- 插件以**当前用户权限**运行在宿主进程内，**没有沙箱**。只安装可信来源的插件。
- DLL 与主程序同权限执行；导入 JSON 或恢复备份**不能**部署代码。
- 清单、示例与预览图不存储真实凭据；敏感字段在清单中标记 `secret`，由用户在软件内填写。
- 升级或移除插件前先停用、退出托盘程序，再替换整个目录；保留旧包以便回滚。缺少适配器时先恢复插件，再导入账号备份。
- 供应商插件只访问授权的服务域名，生产环境使用 HTTPS，不跟随携带鉴权信息的跨域跳转，令牌只保留必要时长。

## 兼容与版本

- 三类 ABI 当前均为 **1**：供应商 `ApiVersion` / `adapterVersion` = 1，悬浮条 `ApiVersion` = 1，屏保通过结构尺寸校验。
- 清单版本字段固定为 1；ID 不合规、清单超限或 ABI 不匹配的插件会被跳过，不影响其他插件。
- 插件目录变化会被监听并刷新清单；屏保页等列表在重载后显示新增主题。

## 相关文档

- `v4_fluid/plugins/providers/VIBE-CODING.md` — 供应商插件规范
- `v4_fluid/plugins/bars/VIBE-CODING.md` — 悬浮条插件规范
- `v4_fluid/plugins/savers/VIBE-CODING.md` — 屏保插件规范
- `v4_fluid/prototype/docs/provider-plugin-spec.md` — 供应商插件字段与调用约定
