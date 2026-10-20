# AI Bridge MVP

C# REST gateway that detects selected PII, applies `allow / redact / block`, sends only tokenized prompts to an OpenAI-compatible provider, records a minimized audit event, and only restores exact tokens issued for the current request.

## Run

Install the .NET 8 SDK, then run:

```powershell
dotnet run --project .\AiBridge.Api
```

API 使用本地 Python PII Detect Engine 和真实的 OpenAI-compatible Provider，没有 Mock 运行模式。
供应商、模型 ID、完整 URL 和调用参数由 `AiBridge.Api/llm-providers.json` 配置。
个人覆盖与密钥可以写入已忽略的 `AiBridge.Api/llm-providers.local.json`；
可从同目录的 `llm-providers.local.example.json` 复制后填写。
默认 DeepSeek 继续读取现有 user secrets 中的 `Provider:ApiKey`。
完整说明见 [模型配置与切换](docs/model-configuration.md)。

```powershell
# 先在 llm-providers.local.json 中配置模型和密钥，并启动 Python 检测服务。
$env:ASPNETCORE_URLS = 'http://127.0.0.1:5000'
dotnet run --project .\AiBridge.Api
```

`Audit:UseSqlServer` defaults to `true`; prepare SQL Express and the database in the `Audit` connection string, or set `Audit__UseSqlServer=false` for in-memory audit. The app creates or upgrades its `AuditEvents` table and indexes on write. Audit stores processed requests and pre-restoration provider responses (`TokenizedRequest`, `TokenizedResponse`), but never vault mappings. Provider responses are scanned but not automatically redacted, so these copies are not guaranteed to be PII-free.

## Regression checks

Tests and test-only substitutes are isolated under [`test`](test/README.md):

```powershell
dotnet run --project .\test\AiBridge.RegressionTests
```

## Test request

```powershell
$body = @{ messages = @(@{role='user';content='请总结客户王小明，手机号 13800138000 的资料。'}) } | ConvertTo-Json -Depth 4
Invoke-RestMethod http://localhost:5000/v1/chat/completions -Method Post -Headers @{'X-AI-Caller'='demo-client';'X-AI-Purpose'='kyc_risk_review_assist'} -ContentType 'application/json' -Body $body
```

省略 `model` 使用配置默认值；也可传入已启用的模型别名。`GET /v1/models` 返回
可用列表，前端据此生成选择框，模型名称不再写死在 React 代码中。

`credential`、API key 和密码模式会被阻断；电话、邮箱和身份证号会 token 化。当前 PII 规则是 MVP 基线，生产使用前需补充内部 Guard Model、策略配置、身份认证、加密 Vault 与测试集。
