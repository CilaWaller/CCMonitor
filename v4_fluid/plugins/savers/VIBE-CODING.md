# 屏保插件 Vibe Coding 规范 · API 1

## 给编码助手的任务
基于 SDK/Example.c 做一个独立 Windows x64 屏保主题。只修改主题目录，使用随包的 style_api.h 和 canvas.c。请交付源码、plugin.json、saver.dll 和真实预览 preview.png。不要改系统注册表。

## 构建
在便携版根目录执行，使用 PowerShell 7 和 MinGW-w64 GCC。

```powershell
pwsh -File Plugins/savers/SDK/build.ps1
```

示例生成 lagoon 文件夹。清单使用 UTF-8 JSON，Id 与文件夹名和 saver_style.id 一致，只用 1 至 30 位小写字母、数字、下划线及连字符。Name 是显示名称，Version 为 1。预览按 16:9 保存。新主题重启后在屏保页展开全部主题。

## 契约
导出 ccm_saver_v1(unsigned state,unsigned style)，先比较两个结构尺寸，失败返回 NULL。返回静态 saver_style，提供 init、release 和 render。宿主管理窗口、双缓冲及输入。使用 show_clock、show_metrics、show_quota 控制各区，sampled 为假时避免伪造数值。供应商上限 8 个，每个最多 8 行，余额无百分比。不要缓存敏感字段、发起网络请求或修改宿主画布生命周期。动画根据 t 计算，不能假设固定帧率。

## 验证与回滚
使用 SDK 中的 /dump 命令检查 1920×1080 和 3840×2160，核对缺数据、窄屏和开关。若出现 missing 或 incompatible，检查位数、导出名、结构尺寸及主题 ID。切换回已有主题，退出程序和屏保后移出新增文件夹。只安装可信 DLL。
