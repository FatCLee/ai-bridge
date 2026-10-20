using System.Net;
using System.Text;
using AiBridge.Api;

// Test-only substitutes; none are registered by the API application.
sealed class FixedModelRouter(IExternalLlmProvider provider, string model = "test") : IModelRouter
{
    public ModelCatalogResponse GetCatalog() => new("test", [new("test", "Test", provider.Name, model)]);
    public ResolvedModel Resolve(string? requested) => new("test", model, provider);
}

sealed class CapturingProvider : IExternalLlmProvider
{
    public string Name => "regression-capturing-provider";
    public string? Sent { get; private set; }
    public Task<string> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        Sent = request.Messages[0].Content;
        return Task.FromResult(Sent);
    }
}

sealed class FakeHandler(Func<HttpRequestMessage, Task<string>> respond) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        new(HttpStatusCode.OK) { Content = new StringContent(await respond(request), Encoding.UTF8, "application/json") };
}

sealed class FakeClients(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
    {
        BaseAddress = new Uri("http://127.0.0.1:8000"),
    };
}

sealed class CapturingAuditStore : IAuditStore
{
    public List<AuditEvent> Events { get; } = [];
    public Task WriteAsync(AuditEvent audit, CancellationToken ct)
    {
        Events.Add(audit);
        return Task.CompletedTask;
    }
}
