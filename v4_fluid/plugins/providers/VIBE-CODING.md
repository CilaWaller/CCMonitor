# CCMonitor 4.14 · 供应商插件 Vibe Coding 规范

## 可直接交给编码助手的任务

请阅读同目录 SDK/Demo.cs、SDK/sessiondemo.json、SDK/build.ps1 和下方接口。为我的供应商单独新建一个包，仅修改这个包及其测试，不修改 CCMonitor、核心库、安装器或其他插件。先列出服务端公开授权流程、响应样本、额度含义和重置时间单位。资料不明时标注待确认，不猜地址。仅用脱敏样本测试。交付源码、编译脚本、完整可复制的插件目录和测试记录。确保禁用后不产生后续请求。

## 选择接入方式

- 一次 HTTP 请求即可获取标准 JSON 额度时，使用 SDK/example.json。配置 fields、request 和 mapping.windows，支持 usedPath + capPath、remainingPath 或 balancePath。SDK/quota.json 可在本机验证已用 25%、剩余 75%。启动方式见下。
- 多步会话、签名、续期、独立的月度重置接口或非标准响应使用托管适配器。插件独立构建，宿主无需重新编译。现有四类原生 DLL 只承担旧账号的兼容工作，新供应商无需注册原生枚举。

## 运行两步鉴权示例

使用完整解压的 Windows x64 便携版，在程序根目录执行。需要 .NET 8 SDK、PowerShell 7、Python 3。SDK 单独下载时，先将 Plugins 合并到相同版本的便携目录。退出软件后执行以下命令。

```powershell
pwsh -NoProfile -File Plugins/providers/SDK/build.ps1
python Plugins/providers/SDK/demo.py
```

脚本只编译插件，生成 Plugins/providers/sessiondemo/provider.json 和 adapter.dll。重新打开软件，进入总览添加 Session Demo，刷新。示例只访问本机，先 POST /session 获取模拟票据，再带 X-Demo-Session 请求 /usage。成功时返回月用量 30/80，已用 37.5%，剩余 62.5%，下月 UTC 首日重置。关闭后观察本地日志不再新增请求。按 Ctrl+C 关闭示例服务。分发时复制整个 sessiondemo 文件夹即可。

## 清单和 ABI

1. 文件夹名、provider.json 的 id、代码的 Id 完全一致。仅用 1–30 位小写字母、数字、连字符和下划线。避免与已有 ID 重名。UTF-8 编码，adapterVersion 为数字 1。name 是显示名，description 给出使用提示，displayType 选 windows、percent 或 balance。
2. fields 为数组，每项包含 key、label、hint、secret、required。敏感字段设 secret 为 true。支持可选登录方式时将相应字段设为非必填。用户通过软件填写值，清单、示例和预览不存储真实凭据。
3. 面向 .NET 8，引用发布目录 CCMonitor.V4.Prototype.dll。程序集名为 adapter.dll，入口为全局 public sealed class ProviderAdapter，有无参构造，继承 IQuotaAdapter。只使用 .NET 运行库及宿主契约，不假设宿主解析额外的私有依赖。
4. ApiVersion 返回 1。IsConfigured(IReadOnlyDictionary<string,string> fields) 返回 bool。此方法可能在界面线程调用，不访问网络，不做耗时操作。QueryAsync 接收同一账号的只读字段快照和 CancellationToken，返回 Task<PluginQueryOutcome>。签名、票据刷新、重试和重置日期解析都由插件完成。
5. Status=0 表示成功，Windows 为 WindowSnapshot 数组。Level 例如 5h、weekly、monthly。UsedPercent 是已用百分数 0–100，非 0–1 比例。ResetMs 为 Unix 毫秒，未知填 0。余额用 balance 和 Extra。失败返回非零状态及简短脱敏 Error，不回显服务端原文。空值和无效分母不能冒充 0%。
6. 主程序管理刷新周期、缓存和取消，单次托管适配器请求最长 60 秒。不要自行启动轮询。每步请求及重试前检查令牌，所有读写传递令牌。状态按账号隔离，不共享其他账号的票据或重置时间。只访问授权的服务域名，生产使用 HTTPS，不跟随携带鉴权信息的跨域跳转。令牌只保留必要时长。
7. 软件只从完整插件包加载 DLL，导入 JSON 或恢复备份不能部署代码。DLL 与主程序同权限运行，无沙箱。仅安装信任的插件。升级或移除前先停用、退出托盘程序，再替换整目录。保留旧包可回滚。缺少适配器时先恢复插件，再导入账号备份。隔离 UI 预览不加载本机凭据插件。

## 纯 JSON 示例

```powershell
Copy-Item Plugins/providers/SDK/example.json Plugins/providers/localmeter.json
python -m http.server 18741 --bind 127.0.0.1 --directory Plugins/providers/SDK
```

重新启动后在总览添加 Local Meter。简单 HTTP 清单支持文件直接放入 providers，也可以放到独立目录并命名为 provider.json。生产请求的占位符写作 {apiKey}，对应 fields 中的 key。

## 提交前检查

核对正常返回、密钥缺失、过期、取消、限流、超时、断网、格式异常、空数组、零上限和跨月时区。测试两个账号并行，确认结果不串号。测试错误版本、缺失 DLL 及错误 Id 的降级。停用后手动和自动刷新均不发起请求，正在等待的结果不能写回。重新启用后原有账号能继续刷新。记录宿主文件构建前后的 SHA-256，证明仅编译了插件。
