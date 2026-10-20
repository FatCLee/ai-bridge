using System.Text.Json;
using AiBridge.Api;
using Microsoft.Extensions.Configuration;

static class RoutingChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static async Task RunAsync()
    {
        var values = new Dictionary<string, string?> { ["Llm:DefaultModel"] = "deepseek" };
        foreach (var alias in new[] { "gpt", "claude", "deepseek" })
        {
            var prefix = $"Llm:Models:{alias}:";
            values[prefix + "Enabled"] = "true";
            values[prefix + "Provider"] = alias;
            values[prefix + "DisplayName"] = alias.ToUpperInvariant();
            values[prefix + "Model"] = alias + "-configured-model";
            values[prefix + "Endpoint"] = $"https://{alias}.example/custom/chat";
            values[prefix + "ApiKeyConfigKey"] = "Secrets:" + alias;
            values["Secrets:" + alias] = alias + "-test-only-key";
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var calls = new List<string>();
        var handler = new FakeHandler(async request =>
        {
            var alias = request.RequestUri!.Host.Split('.')[0];
            calls.Add(alias);
            Check(request.RequestUri.AbsolutePath == "/custom/chat", "Routing preserves configured path");
            Check(request.Headers.Authorization?.Parameter == alias + "-test-only-key", "Credentials isolated per model");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Check(body.RootElement.GetProperty("model").GetString() == alias + "-configured-model", "Alias mapped to actual model");
            Check(body.RootElement.GetProperty("max_tokens").GetInt32() == 48, "Standard max_tokens field");
            Check(!body.RootElement.TryGetProperty("temperature", out _), "Null temperature omitted");
            return "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}";
        });
        var router = new ConfiguredModelRouter(config, new FakeClients(handler));
        var catalog = router.GetCatalog();
        Check(catalog.DefaultModel == "deepseek" && catalog.Data.Count == 3, "Configured catalog and default");
        var publicJson = JsonSerializer.Serialize(catalog);
        Check(!publicJson.Contains("test-only-key") && !publicJson.Contains("Endpoint") && !publicJson.Contains("ApiKey"), "Catalog excludes credentials and endpoint configuration");
        foreach (var alias in new[] { "gpt", "claude", "deepseek" })
        {
            var selected = router.Resolve(alias);
            Check(selected.Provider.Name == alias && selected.Model == alias + "-configured-model", "Provider metadata reflects selection");
            var output = await selected.Provider.CompleteAsync(
                new ChatCompletionRequest(alias, [new("user", "Synthetic test")], MaxTokens: 48), CancellationToken.None);
            Check(output == "ok", "Selected provider completed");
        }
        Check(calls.SequenceEqual(new[] { "gpt", "claude", "deepseek" }), "Different aliases use different HTTP endpoints");
        Check(router.Resolve(null).Id == "deepseek", "Missing model uses configured default");
        Check(router.Resolve("gpt-configured-model").Id == "gpt", "Configured real model IDs remain supported");
        config["Llm:DefaultModel"] = "DEEPSEEK";
        Check(router.GetCatalog().DefaultModel == "deepseek", "Catalog canonicalizes default alias casing for the UI");

        void ExpectError(string? model, string code)
        {
            try { router.Resolve(model); throw new Exception("Invalid model was accepted"); }
            catch (ModelRoutingException error) { Check(error.Code == code, "Stable routing error code"); }
        }
        ExpectError("unknown-model", "MODEL_NOT_AVAILABLE");
        config["Llm:Models:gpt:Enabled"] = "false";
        Check(router.GetCatalog().Data.Count == 2, "Disabled route removed from catalog without rebuilding router");
        ExpectError("gpt", "MODEL_NOT_AVAILABLE");
        config["Llm:DefaultModel"] = "claude";
        Check(router.Resolve(null).Id == "claude", "Default changes apply to subsequent requests");
        config["Secrets:claude"] = "";
        ExpectError("claude", "MODEL_CONFIGURATION_ERROR");
        config["Secrets:claude"] = "claude-test-only-key";
        config["Llm:Models:claude:Endpoint"] = "file:///secret";
        ExpectError("claude", "MODEL_CONFIGURATION_ERROR");

        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var parsed = JsonSerializer.Deserialize<ChatCompletionRequest>("{\"messages\":[],\"max_tokens\":33}", options)!;
        Check(parsed.Model is null && parsed.MaxTokens == 33, "Optional model and standard incoming token limit");

        foreach (var invalidResponse in new[] { "{\"choices\":[{\"message\":{\"content\":\"\"}}]}", "{\"choices\":[]}", "not JSON" })
        {
            var invalidProvider = new OpenAiCompatibleProvider(
                new FakeClients(new FakeHandler(_ => Task.FromResult(invalidResponse))),
                new LlmModelOptions { Model = "test", Endpoint = "https://test.example/chat", Provider = "test" }, "test-key");
            try
            {
                await invalidProvider.CompleteAsync(new ChatCompletionRequest("test", [new("user", "Synthetic input")]), CancellationToken.None);
                throw new Exception("Invalid upstream response was accepted");
            }
            catch (HttpRequestException) { }
        }

        var text = "Synthetic note";
        var guard = new LocalPiiEngineGuardModel(new FakeClients(new FakeHandler(_ => Task.FromResult("{\"entities\":[]}"))), config);
        var audit = new CapturingAuditStore();
        var gateway = new GatewayService(guard, new PolicyEngine(), new InMemoryPiiVault(config),
            new FixedModelRouter(new CapturingProvider(), "actual-model-id"), audit);
        await gateway.ProcessAsync(new ChatCompletionRequest("alias", [new("user", text)]), "test", "test", CancellationToken.None);
        Check(audit.Events.Single().Model == "actual-model-id" && audit.Events.Single().Provider == "regression-capturing-provider", "Audit identifies resolved provider and model");
    }
}
