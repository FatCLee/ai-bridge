# 通过配置文件切换外部模型

后端从 `AiBridge.Api/llm-providers.json` 加载模型路由，并合并可选的
`AiBridge.Api/llm-providers.local.json`。模型名称、供应商、完整请求 URL、密钥来源、
超时及参数均由配置决定。客户端只提交已配置的模型别名，不提交供应商 URL 或密钥。

## 最快的配置方式

1. 复制 `AiBridge.Api/llm-providers.local.example.json` 为
   `AiBridge.Api/llm-providers.local.json`。
2. 填入账号可用的真实 `Model` ID 和 `ApiKey`。
3. 将需要的条目标记为 `Enabled: true`，并将 `Llm:DefaultModel` 设置为其中一个别名。
4. 启动后端，刷新前端；模型下拉框从后端配置生成。

例如，本地配置可以同时启用 GPT 和 Claude：

```json
{
  "Llm": {
    "DefaultModel": "gpt",
    "Models": {
      "gpt": {
        "Enabled": true,
        "Model": "<your-gpt-model-id>",
        "ApiKey": "<your-openai-api-key>"
      },
      "claude": {
        "Enabled": true,
        "Model": "<your-claude-model-id>",
        "ApiKey": "<your-claude-api-key>"
      }
    }
  }
}
```

本地文件只需覆盖需要修改的字段；其余字段继承主配置。该文件已加入 `.gitignore`，
且不会被自动复制到发布目录。发布时在服务器单独配置；不要将真实密钥填入受版本控制的示例文件。

## 配置字段

| 字段 | 作用 |
|---|---|
| `Llm:DefaultModel` | 请求省略或传空 model 时使用的别名，必须指向已启用条目 |
| `Llm:Models:<alias>:Enabled` | 是否允许此别名；禁用条目不出现在模型列表中 |
| `DisplayName` | 前端显示名称 |
| `Provider` | 审计记录中的供应商名称 |
| `Model` | 发给供应商的真实模型 ID |
| `Endpoint` | 完整 Chat Completions URL，包括路径及可选查询参数；代码不再拼接固定路径 |
| `ApiKey` | 可在本地配置文件中直接填写密钥；优先于 ApiKeyConfigKey |
| `ApiKeyConfigKey` | 从 ASP.NET Core 配置读取密钥的键名，例如 Llm:ApiKeys:OpenAI |
| `TimeoutSeconds` | 该模型的 HTTP 超时，1–600 秒 |
| `MaxTokensParameter` | 外发限额字段名：max_tokens 或 max_completion_tokens |
| `DefaultMaxTokens` | 请求未指定 max_tokens 时使用的默认输出限额，可省略 |
| `SendTemperature` | 是否发送请求中的 temperature；未指定的参数不会发送 null |

三个预设都使用 OpenAI 兼容的 Chat Completions 协议和 Bearer 认证。
GPT / Claude 默认禁用，需提供模型 ID 与凭据后启用；DeepSeek 默认启用。
DeepSeek 沿用现有 user secrets 的 `Provider:ApiKey`，旧的 `Provider:BaseUrl` 不再决定请求地址。
也可在本地文件中覆盖 DeepSeek 的 `ApiKey` 和 `Endpoint`。

需要使用 user secrets 时，在 `ai-bridge` 目录执行：

```powershell
dotnet user-secrets set 'Llm:ApiKeys:OpenAI' '<your-key>' --project .\AiBridge.Api
dotnet user-secrets set 'Llm:ApiKeys:Claude' '<your-key>' --project .\AiBridge.Api
```

配置优先级从低到高为：默认 appsettings 配置、主模型配置、本地模型配置、
Development 环境的 user secrets、环境变量、命令行参数。
例如 `Llm__Models__gpt__Enabled=true` 可以覆盖文件中的启用开关。
模型 JSON 修改后由配置系统重新加载，后续请求读取新快照，进行中的请求使用原先选定的配置；
前端刷新后重新获取列表和默认模型。

## API 和前端

`GET /v1/models` 返回已启用模型和默认别名，不包含密钥、密钥引用或供应商 Endpoint：

```json
{
  "defaultModel": "deepseek",
  "data": [
    { "id": "deepseek", "displayName": "DeepSeek", "provider": "deepseek", "model": "deepseek-v4-flash" }
  ]
}
```

`POST /v1/chat/completions` 的 `model` 可提交 `gpt`、`claude`、`deepseek` 等已启用别名，
也允许唯一匹配已配置条目的真实模型 ID。省略 model 使用配置默认值。
未知或禁用模型返回 400 / MODEL_NOT_AVAILABLE；模型配置或密钥缺失返回
503 / MODEL_CONFIGURATION_ERROR。配置拒绝发生在 PII 检测和 Provider 调用之前，目前不写审计。
审计中的 Provider 和 Model 记录实际选中的供应商及真实模型 ID。
供应商 HTTP 错误、无效响应或空正文返回 502 / PROVIDER_ERROR，并写失败审计。
推理模型在输出限额过小时可能只消耗推理 token，无法产生正文；可调整 DefaultMaxTokens 或请求 max_tokens。

前端的 `ai-bridge-UI/public/config.json` 配置网关地址、caller 和 purpose。
前端加载该文件后请求模型列表，并将选中的别名发给网关。这里不要配置外部供应商密钥。
开发模式刷新即可读取变更；生产静态站点修改部署后的 config.json，打包的 Tauri 应用需重新分发更新后的资源。

## 协议边界与验证

Claude 当前使用官方 OpenAI 兼容层，不是原生 Messages API；
OpenAI Responses、原生 Anthropic Messages、多模态和工具调用需要对应的独立协议适配。
参数能力仍以所选模型为准。

- [OpenAI Chat Completions](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create)
- [Claude OpenAI 兼容层](https://platform.claude.com/docs/en/cli-sdks-libraries/libraries/openai-sdk)
- [DeepSeek API](https://api-docs.deepseek.com/zh-cn/)

回归测试覆盖多路配置、不同密钥和 URL、别名映射、默认值修改、禁用模型拒绝、
无效 Endpoint / 缺失凭据、令牌限额字段以及真实供应商审计标识：

```powershell
dotnet run --project .\test\AiBridge.RegressionTests
```

GPT / Claude 的自动化验证使用仅存在于 test 目录的 HTTP 替身，不代表对应账号已完成真实连接验证。
