# CCMonitor 供应商插件规范

插件 = 一个供应商。它不是“余额样式”，也不是一段可执行代码：只描述一次 HTTP 请求、如何从 JSON 取数，以及卡片用哪种 `displayType` 排版。

## 文件格式

插件是一个 UTF-8 JSON 文件，放在 `%APPDATA%\CCMonitor\providers\plugins\`。导入时只读 JSON，不加载 DLL / 脚本。

```json
{
  "id": "acme",
  "name": "Acme AI",
  "vendor": "Acme",
  "icon": "AC",
  "accent": "#5B6CFF",
  "description": "Acme 月度余额",
  "displayType": "balance",
  "fields": [
    {
      "key": "apiKey",
      "label": "API Key",
      "hint": "Acme 控制台生成的 key",
      "secret": true,
      "required": true
    }
  ],
  "request": {
    "url": "https://api.acme.example/v1/billing",
    "method": "GET",
    "headers": {
      "Authorization": "Bearer {apiKey}",
      "Accept": "application/json"
    }
  },
  "mapping": {
    "windows": [
      {
        "level": "balance",
        "label": "可用余额",
        "balancePath": "data.balance",
        "prefix": "$",
        "format": "0.00"
      }
    ]
  }
}
```

## 必填字段

| 字段 | 说明 |
|---|---|
| `id` | 小写、唯一；同时作为插件文件名。只能包含字母、数字、`-`、`_`。 |
| `name` | 总览卡片和供应商下拉里显示的名字。 |
| `request.url` | 额度查询地址；支持 `{apiKey}` 等字段占位符。 |
| `mapping.windows` | 至少一个窗口映射。 |
| `displayType` | `windows` / `balance` / `percent`，决定卡片排版。 |

## displayType（显示类型）

显示类型不是供应商，而是“这家供应商的余额适合怎么画”：

| 值 | 卡片效果 | 适用 |
|---|---|---|
| `windows` | 多条进度条，按时段/周/总额度排列 | OpenCode Go、CommandCode、火山方舟 |
| `balance` | 一个金额为主，不画进度条 | DeepSeek 等按量扣费 |
| `percent` | 一个大的剩余百分比 + 一条进度条 | ChatGPT / Codex 单一套餐 |

供应商可以返回多个窗口，但 `displayType` 只用其中合适的窗口：

- `balance` 优先找 `level=balance` 的窗口，读 `balancePath` 或 `extra` 的金额字符串。
- `percent` 优先找非 balance 的第一个窗口，用 `usedPath` / `capPath` 计算剩余百分比。
- `windows` 全部窗口都画。

## 字段与请求

`fields` 是添加供应商时让用户填的参数，键名必须与 URL / headers 里的 `{key}` 对应。`secret=true` 的字段在界面上按密钥处理。

`mapping.windows` 的每一项：

| 键 | 含义 |
|---|---|
| `level` | `5h` / `weekly` / `monthly` / `balance` / 其他自定义标签。卡片会按 5h → 周 → 月 → 其他排序。 |
| `label` | 卡片左侧标签；留空时用内置标签。 |
| `usedPath` | 已用量的 JSON 路径，例如 `data.used`。 |
| `capPath` | 总额度的 JSON 路径；与 `usedPath` 一起算百分比。 |
| `resetPath` | 重置时间的 JSON 路径；支持毫秒/秒/ISO 时间。 |
| `balancePath` | 余额金额的 JSON 路径，用于 `level=balance`。 |
| `prefix` / `suffix` | 金额前后缀，例如 `$`、`¥`。 |
| `format` | 金额格式，例如 `0.00`。 |

JSON 路径用点号分层；数组用 `[0]`，例如 `data.windows[0].used`。

## 安全与兼容

1. 插件只允许 HTTP(S) 请求，不执行本地命令。
2. API Key 存在 `accounts.json` 或单一配置文件 `ccmonitor.conf` 中；导出配置时会带出，请勿公开分享。
3. 不要硬编码密钥、Cookie 或账号密码；用 `fields` 让用户填。
4. `id` 发布后不要改，否则已添加的实例会找不到插件。
5. 新版本若增加字段，保持向后兼容：旧插件缺 `displayType` 时按 `windows` 处理。

## 最小示例：余额型

```json
{
  "id": "deepseek-custom",
  "name": "DeepSeek",
  "displayType": "balance",
  "fields": [{ "key": "apiKey", "label": "API Key", "secret": true, "required": true }],
  "request": {
    "url": "https://api.deepseek.com/user/balance",
    "method": "GET",
    "headers": { "Authorization": "Bearer {apiKey}" }
  },
  "mapping": {
    "windows": [{
      "level": "balance",
      "label": "可用余额",
      "balancePath": "balance_infos[0].total_balance",
      "prefix": "¥"
    }]
  }
}
```

## 最小示例：单百分比型

```json
{
  "id": "gpt-plan",
  "name": "ChatGPT",
  "displayType": "percent",
  "fields": [{ "key": "apiKey", "label": "API Key", "secret": true, "required": true }],
  "request": {
    "url": "https://api.example.com/usage",
    "method": "GET",
    "headers": { "Authorization": "Bearer {apiKey}" }
  },
  "mapping": {
    "windows": [{
      "level": "monthly",
      "usedPath": "usage.used",
      "capPath": "usage.limit",
      "resetPath": "usage.reset_at"
    }]
  }
}
```
