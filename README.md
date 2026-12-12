# CCMonitor V4

Windows x64 桌面监控工具，支持本机、Linux、fnOS、OpenWrt、供应商额度、任务栏悬浮栏及屏保。此分支独立维护 WinUI 3 版本，原 Python 版本保留在默认分支。

## 使用

从 Releases 下载安装程序，或完整解压便携包并启动 CCMonitor.V4.Prototype.exe。覆盖安装请选原目录。旧版如果只缩到托盘，可手动退出后重试。强制关闭可能丢失未保存的修改。安装包未做代码签名。

插件以当前用户权限运行。仅安装可信插件，参阅 v4_fluid/plugins 下各目录的 VIBE-CODING.md。配置导出包含密码本和设备凭据，请保持口令加密，不要上传备份或日志。

## 从源码构建

使用 Windows x64、PowerShell 7、Windows SDK（含 makepri）、.NET SDK 8、MinGW-w64、CMake。根目录 tools/dotnet 与 tools/mingw64 指向各自安装目录，v2_baseline/tools 下放置 cmake 和 mingw64 目录或对应目录联接。构建安装器另需安装 Inno Setup 6 和 ChineseSimplified.isl 中文语言文件。工具链及 NuGet 缓存不入库。

在仓库根目录执行以下命令。首次构建需要能访问 NuGet。

    pwsh -NoProfile -File ./v4_fluid/plugins/build-native.ps1
    New-Item -Force -ItemType Directory v4_fluid/core_dll/build
    Copy-Item v4_fluid/prototype/build/native413/ccm_core.dll v4_fluid/core_dll/build/
    ./tools/dotnet/dotnet.exe restore v4_fluid/prototype/CCMonitor.V4.Prototype.csproj -r win-x64 -p:SelfContained=true -p:WindowsAppSDKSelfContained=true
    pwsh -NoProfile -File ./build-all.ps1 -NoBump

产物位于 v4_fluid/prototype/dist 。只需便携版可追加 -SkipInstaller。v2_baseline 仅保留原生核心编译所需的子集。

## 许可

本项目原创代码采用 MIT，见 LICENSE。第三方库、运行时、IEEE OUI 厂商数据以及供应商品牌标识保留各自的权利和条款，详见 v4_fluid/prototype/THIRD-PARTY-NOTICES.txt。商标仅用于标识对应服务。
