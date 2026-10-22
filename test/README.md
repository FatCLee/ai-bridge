# AI Bridge tests

All regression checks and test-only HTTP/provider substitutes live in this folder.
The API application references none of these substitutes and always uses
`OpenAiCompatibleProvider` for external model requests.

Run from the `ai-bridge` directory:

```powershell
dotnet run --project .\test\AiBridge.RegressionTests
```

The console assertion program covers language routing, Unicode offsets, PII
tokenization and restoration, the gateway pipeline, invalid offsets, and the
real HTTP provider adapter's endpoint, authentication, payload and response parsing.
It also checks configuration-driven routing between providers, credential isolation,
default selection, disabled/unknown models, invalid configuration and resolved
provider/model audit metadata.
HTTP is intercepted by `TestDoubles.cs`; these checks require no running Python
service, SQL instance, provider credentials or external model calls.

These are regression checks, not live integration tests. To verify the complete
deployed path, configure a real provider, run the local Python detector and
configure the desired audit store before calling the API.

## Live service checks with synthetic data

With both services running and a real model configured, run from `ai-bridge`:

```powershell
..\PII-Detect-Engine\.venv\Scripts\python.exe .\test\manual_integration.py `
  --model deepseek-v4-flash --output .\test\results\manual-run
```

Choose a model available at your configured provider. This script uses synthetic
inputs with the real local detector and external provider, and writes incremental
results to `integration-results.json`. It checks service health, entity detection,
Unicode offsets, normal chat, restoration, credential blocking and early rejection.
SQL audit verification is a separate read-only step using the run's purpose prefix.
