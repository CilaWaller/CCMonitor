# CCMonitor v4.16.8（WinUI 3）

本版基于 4.16.6 源码；版本号唯一来源为 `v4_fluid\VERSION.txt`（值为 4.16.8）。

## 本版变更

- 完成界面样式统一：颜色、字号、圆角和间距统一引用 `Theme/Styles.xaml` 资源与 `UiPalette.cs`。
- 修复打包清理多段语言标签目录，并删除保留语言目录里的 `Microsoft.UI.Xaml.Phone.dll.mui` 残留。
- 用户安装包不再包含插件 SDK 源码和 `VIBE-CODING.md`；`docs\provider-plugin-spec.md` 仍保留供设置页打开。
- 新增 Google Antigravity 供应商插件：自动发现本机 `language_server`，双环显示 Gemini / Claude-Codex 两个配额池的 5 小时与每周额度，支持插件 `logo.png` 与清单 `cards` 多卡片声明。
- 悬浮栏条目上限提高到 20，宽度不再按固定比例压缩；点阵卡片布局不再重叠。
- 屏保：运行期间保持显示器唤醒、唤醒后重建画布并重绘、单实例互斥，修复自动拉起后黑屏。
- 安装包文件名：`CCMonitor-Setup-4.16.8.exe`。

## 构建

```powershell
.\build-all.ps1 -NoBump          # 完整构建：原型 + 屏保 + 打包 + 安装包
.\build-all.ps1 -Quick           # 只验证原型能否编译
.\build-all.ps1 -NoBump -SkipZip -SkipInstaller   # 不生成 zip / 安装包
```

产物在 `v4_fluid\prototype\dist\`，安装包为 `CCMonitor-Setup-<版本>.exe`，版本号取自 `v4_fluid\VERSION.txt`。

## 本快照的本地适配（相对仓库原样）

- `tools`、`v2_baseline\tools` 为目录联接，指向 `E:\test\common` 下的通用工具链。
- 根目录新增 `NuGet.config`：离线源 `E:\test\common\nuget-offline`，全局包目录 `E:\test\common\nuget-packages`。
- 所有 `.ps1` 转为 UTF-8 with BOM（本机只有 PowerShell 5.1）。
- `pack.ps1` 的 OUI Brotli 压缩改为调用 `E:\test\common\ouipack\bin\Release\net8.0\ouipack.exe`。
- `build-all.ps1` 调整顺序：先构建 `ccm_core.dll` 并复制到 `v4_fluid\core_dll\build\`，再编译托管原型。

## 验证

已在干净目录下完成 `-NoBump -SkipZip -SkipInstaller` 全流程编译（0 错误），原生 ctest 通过。
