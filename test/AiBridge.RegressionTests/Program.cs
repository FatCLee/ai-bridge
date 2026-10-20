using System.Text.Json;
using AiBridge.Api;
using Microsoft.Extensions.Configuration;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

Check(PiiText.SelectLanguage("Hello Alice", "auto") == "en", "English routing");
Check(PiiText.SelectLanguage("😀张三 hello", "auto") == "zh", "Mixed routing");
Check(PiiText.SelectLanguage("聯絡電郵", "auto") == "zh", "Traditional routing");
Check(PiiText.SelectLanguage("𠀀", "auto") == "zh", "Supplementary Han routing");
Check(PiiText.SelectLanguage("中文", "en") == "en", "Explicit language override");
Check(PiiText.CodePointOffsets("😀𠀀张三").SequenceEqual(new[] { 0, 2, 4, 5, 6 }), "UTF-16 offsets");

var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["PiiDetector:Language"] = "auto",
}).Build();
var text = "😀𠀀联系人张三，邮箱alice@example.com";
var expected = new[] { "张三", "alice@example.com" };
var handler = new FakeHandler(async request =>
{
    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
    Check(body.RootElement.GetProperty("language").GetString() == "zh", "HTTP language field");
    if (body.RootElement.GetProperty("text").GetString() != text)
        return "{\"entities\":[]}";
    return JsonSerializer.Serialize(new
    {
        entities = expected.Select((value, index) => new
        {
            type = index == 0 ? "person" : "email",
            start = text[..text.IndexOf(value, StringComparison.Ordinal)].EnumerateRunes().Count(),
            end = text[..(text.IndexOf(value, StringComparison.Ordinal) + value.Length)].EnumerateRunes().Count(),
            score = 0.9, source = "presidio",
        }),
    });
});
var guard = new LocalPiiEngineGuardModel(new FakeClients(handler), configuration);
var findings = await guard.DetectAsync(text, CancellationToken.None);
Check(findings.Select(f => f.Value).SequenceEqual(expected), "Correct values after emoji and rare Han");
foreach (var finding in findings)
    Check(text.Substring(finding.Start, finding.Length) == finding.Value, "Correct .NET slicing");
var vault = new InMemoryPiiVault(configuration);
var tokenized = vault.Tokenize("test", text, findings);
Check(expected.All(value => !tokenized.Contains(value, StringComparison.Ordinal)), "Outbound redaction");
Check(tokenized.StartsWith("😀𠀀联系人", StringComparison.Ordinal), "Unicode prefix preserved");
Check(vault.Restore("test", tokenized).Content == text, "Exact restoration");
vault.Remove("test");

var provider = new CapturingProvider();
var gateway = new GatewayService(guard, new PolicyEngine(), vault, new FixedModelRouter(provider), new InMemoryAuditStore());
var gatewayResult = await gateway.ProcessAsync(
    new ChatCompletionRequest("test", new[] { new ChatMessage("user", text) }),
    "test-client", "test-purpose", CancellationToken.None);
Check(!gatewayResult.Blocked, "Gateway request accepted");
Check(provider.Sent is not null && expected.All(value => !provider.Sent.Contains(value, StringComparison.Ordinal)),
    "Gateway sends only tokenized PII");
Check(gatewayResult.Response!.Choices[0].Message.Content == text, "Gateway restores exact Unicode response");
Check(gatewayResult.Response.Gateway.RestoredValues.Order().SequenceEqual(expected.Order()), "Restored metadata");

var invalidHandler = new FakeHandler(_ => Task.FromResult(
    "{\"entities\":[{\"type\":\"person\",\"start\":0,\"end\":3,\"score\":1,\"source\":\"rule\"}]}"));
var invalidGuard = new LocalPiiEngineGuardModel(new FakeClients(invalidHandler), configuration);
try
{
    await invalidGuard.DetectAsync("😀😀", CancellationToken.None);
    throw new Exception("Invalid offsets were accepted");
}
catch (PiiDetectorUnavailableException) { }

var providerOptions = new LlmModelOptions
{
    Provider = "test-provider", Model = "configured-real-model",
    Endpoint = "https://provider.example/custom/prefix/chat/completions?version=1",
    MaxTokensParameter = "max_completion_tokens", SendTemperature = false,
};
var providerCalls = 0;
var providerHandler = new FakeHandler(async request =>
{
    providerCalls++;
    Check(request.Method == HttpMethod.Post, "Provider uses POST");
    Check(request.RequestUri == new Uri(providerOptions.Endpoint), "Configured endpoint preserves custom path and query");
    Check(request.Headers.Authorization?.Scheme == "Bearer", "Provider authentication scheme");
    Check(request.Headers.Authorization?.Parameter == "test-only-key", "Provider authentication key");
    using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
    Check(payload.RootElement.GetProperty("model").GetString() == "configured-real-model", "Configured provider model payload");
    Check(payload.RootElement.GetProperty("max_completion_tokens").GetInt32() == 24, "Configured limit parameter");
    Check(!payload.RootElement.TryGetProperty("maxTokens", out _), "No camelCase token limit sent");
    Check(!payload.RootElement.TryGetProperty("temperature", out _), "Unsupported temperature omitted");
    Check(payload.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() == "Test prompt", "Provider message payload");
    return "{\"choices\":[{\"message\":{\"content\":\"Provider response\"}}]}";
});
var realProvider = new OpenAiCompatibleProvider(new FakeClients(providerHandler), providerOptions, "test-only-key");
var completion = await realProvider.CompleteAsync(
    new ChatCompletionRequest("client-alias", new[] { new ChatMessage("user", "Test prompt") }, Temperature: 0.7, MaxTokens: 24), CancellationToken.None);
Check(completion == "Provider response" && providerCalls == 1, "HTTP provider response parsing");

await RoutingChecks.RunAsync();
Console.WriteLine("PASS: language routing, Unicode offsets, tokenization, restoration, gateway pipeline, invalid offsets, configured HTTP provider and model routing.");
