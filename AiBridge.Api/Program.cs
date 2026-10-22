using AiBridge.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration
    .AddJsonFile("llm-providers.json", optional: false, reloadOnChange: true)
    .AddJsonFile("llm-providers.local.json", optional: true, reloadOnChange: true);
if (builder.Environment.IsDevelopment()) builder.Configuration.AddUserSecrets<Program>(optional: true);
builder.Configuration.AddEnvironmentVariables();
if (args.Length > 0) builder.Configuration.AddCommandLine(args);
builder.Services.AddCors(options => options.AddPolicy("TauriDev", policy => policy
    .WithOrigins("http://localhost:1420", "http://127.0.0.1:1420")
    .AllowAnyHeader()
    .AllowAnyMethod()));
builder.Services.AddSingleton<IPiiDetector, CompositePiiDetector>();
builder.Services.AddHttpClient("PiiDetectEngine", (sp, client) =>
{
    client.BaseAddress = new Uri(sp.GetRequiredService<IConfiguration>()["PiiDetector:BaseUrl"] ?? "http://127.0.0.1:8000");
    // Local GLiNER2 can take longer on its first CPU inference while weights and
    // kernels warm up. The gateway still fails closed if this timeout is exceeded.
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddSingleton<IGuardModel, LocalPiiEngineGuardModel>();
builder.Services.AddSingleton<IPolicyEngine, PolicyEngine>();
builder.Services.AddSingleton<IPiiVault, InMemoryPiiVault>();
builder.Services.AddSingleton<IModelRouter, ConfiguredModelRouter>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IAuditStore>(sp =>
    builder.Configuration.GetValue<bool>("Audit:UseSqlServer")
        ? new SqlAuditStore(builder.Configuration.GetConnectionString("Audit")!)
        : new InMemoryAuditStore());
builder.Services.AddSingleton<GatewayService>();

var app = builder.Build();
app.UseCors("TauriDev");
app.MapGet("/v1/models", (IModelRouter models) =>
{
    try { return Results.Ok(models.GetCatalog()); }
    catch (ModelRoutingException ex) { return Results.Json(ApiError.Create(ex.Code, ex.Message), statusCode: ex.StatusCode); }
});
app.MapPost("/v1/chat/completions", async (ChatCompletionRequest request, HttpRequest http, GatewayService gateway, CancellationToken ct) =>
{
    var caller = http.Headers["X-AI-Caller"].FirstOrDefault();
    var purpose = http.Headers["X-AI-Purpose"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(caller) || string.IsNullOrWhiteSpace(purpose))
        return Results.BadRequest(ApiError.Create("MISSING_GATEWAY_CONTEXT", "X-AI-Caller and X-AI-Purpose are required."));

    try
    {
        var result = await gateway.ProcessAsync(request, caller, purpose, ct);
        return result.Blocked
            ? Results.Json(ApiError.Create(result.ErrorCode ?? "DATA_EGRESS_BLOCKED", result.BlockReason!), statusCode: result.ErrorCode == "PII_DETECTOR_UNAVAILABLE" ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status403Forbidden)
            : Results.Ok(result.Response);
    }
    catch (ModelRoutingException ex)
    {
        return Results.Json(ApiError.Create(ex.Code, ex.Message), statusCode: ex.StatusCode);
    }
    catch (HttpRequestException)
    {
        return Results.Json(ApiError.Create("PROVIDER_ERROR", "External model request failed or returned no text. Check model configuration and output token limits."), statusCode: StatusCodes.Status502BadGateway);
    }
});
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Run();
