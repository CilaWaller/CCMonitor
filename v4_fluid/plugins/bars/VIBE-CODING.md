# 悬浮栏插件 Vibe Coding 规范 · API 1

## 给编码助手的任务
只在 Plugins/bars 下新建一个插件，先复制 SDK 示例再修改。目标是 Windows x64、.NET 8。主程序提供采样和窗口，插件只画一帧。保持现有账号、宿主和其他插件不变。请交付源码、plugin.json、bar.dll 和验证记录。

## 从示例开始
在可写的便携包根目录执行，需 .NET 8 SDK 和 PowerShell 7。

```powershell
pwsh -File Plugins/bars/SDK/build.ps1
```

重新打开软件，在悬浮栏选择 Violet。发布时复制整个 violet 目录。另起项目时同步更改编译输出目录、清单 Id 与显示名称。Id 仅用小写字母、数字、下划线和连字符，1 至 30 位，文件夹同名。清单 UTF-8，最大 16 KiB，Version 固定 1。Width 为 64 至 320，Gap 为 0 至 32，以基准高度 64 计算。

## 契约
程序集提供全局 public sealed class BarPlugin，实现 IBarPlugin，公开无参构造。ApiVersion 返回 1。Render 的参数和顺序以 SDK/Example.cs 为准。返回长度为 Width × Height 的预乘 Alpha BGRA 像素数组。用宿主提供的 DrawText、Measure 和 FillRoundRectAt。dc 仅在本帧借用，不销毁或保存。坐标单位为像素，依照 TileMetrics.Scale 缩放。flagCode 为空时不预留图标，示例省略旗帜。

## 验收与回滚
检查浅色和深色、100% 和 150% 缩放、长标签、无数据、余额与 0% 和 100%。禁止在渲染线程读取文件、调用网络或等待。切换旧皮肤后退出，移出新增文件夹即可回滚。DLL 在进程内执行，只安装可信来源。
