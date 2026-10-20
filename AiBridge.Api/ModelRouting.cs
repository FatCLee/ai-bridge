namespace AiBridge.Api;

public sealed class LlmRoutingOptions
{
    public string DefaultModel { get; set; } = "";
    public Dictionary<string, LlmModelOptions> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class LlmModelOptions
{
    public bool Enabled { get; set; }
    public string DisplayName { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string ApiKeyConfigKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 120;
    public string MaxTokensParameter { get; set; } = "max_tokens";
    public int? DefaultMaxTokens { get; set; }
    public bool SendTemperature { get; set; } = true;
}

// Public catalog deliberately contains no endpoints, credentials or secret references.
public sealed record ConfiguredModelInfo(string Id, string DisplayName, string Provider, string Model);
public sealed record ModelCatalogResponse(string DefaultModel, IReadOnlyList<ConfiguredModelInfo> Data);
public sealed record ResolvedModel(string Id, string Model, IExternalLlmProvider Provider);
public sealed class ModelRoutingException(string code, string message, int statusCode) : Exception(message)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public interface IModelRouter
{
    ModelCatalogResponse GetCatalog();
    ResolvedModel Resolve(string? model);
}

public sealed class ConfiguredModelRouter(IConfiguration configuration, IHttpClientFactory clients) : IModelRouter
{
    public ModelCatalogResponse GetCatalog()
    {
        var options = ReadOptions();
        var models = options.Models.Where(pair => pair.Value.Enabled)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
            {
                Validate(pair.Key, pair.Value);
                return new ConfiguredModelInfo(pair.Key,
                    string.IsNullOrWhiteSpace(pair.Value.DisplayName) ? pair.Key : pair.Value.DisplayName,
                    pair.Value.Provider, pair.Value.Model);
            }).ToArray();
        return new(options.DefaultModel, models);
    }

    public ResolvedModel Resolve(string? model)
    {
        var options = ReadOptions();
        var requested = string.IsNullOrWhiteSpace(model) ? options.DefaultModel : model;
        var alias = options.Models.Keys.FirstOrDefault(key => key.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (alias is null)
        {
            // Existing clients may submit a real model ID, but it must still be configured.
            var matches = options.Models.Where(pair => pair.Value.Enabled && pair.Value.Model == requested).ToArray();
            if (matches.Length > 1)
                throw new ModelRoutingException("AMBIGUOUS_MODEL", "Use a configured model alias to select the provider.", 400);
            alias = matches.SingleOrDefault().Key;
        }
        if (alias is null || !options.Models[alias].Enabled)
            throw new ModelRoutingException("MODEL_NOT_AVAILABLE", "The requested model is unknown or disabled.", 400);

        var selected = options.Models[alias];
        Validate(alias, selected);
        var apiKey = !string.IsNullOrWhiteSpace(selected.ApiKey) ? selected.ApiKey
            : configuration[selected.ApiKeyConfigKey];
        if (string.IsNullOrWhiteSpace(apiKey))
            throw InvalidConfiguration(alias, "API credentials are not configured.");
        return new(alias, selected.Model, new OpenAiCompatibleProvider(clients, selected, apiKey));
    }

    private LlmRoutingOptions ReadOptions()
    {
        // Bind a fresh snapshot per operation so JSON reloads affect subsequent requests.
        LlmRoutingOptions options;
        try { options = configuration.GetSection("Llm").Get<LlmRoutingOptions>() ?? new(); }
        catch (InvalidOperationException)
        {
            throw new ModelRoutingException("MODEL_CONFIGURATION_ERROR", "Model routing configuration is invalid.", 503);
        }
        if (string.IsNullOrWhiteSpace(options.DefaultModel) ||
            !options.Models.TryGetValue(options.DefaultModel, out var selected) || !selected.Enabled)
            throw new ModelRoutingException("MODEL_CONFIGURATION_ERROR", "DefaultModel must reference an enabled configured alias.", 503);
        options.DefaultModel = options.Models.Keys.First(key => key.Equals(options.DefaultModel, StringComparison.OrdinalIgnoreCase));
        return options;
    }

    private static void Validate(string alias, LlmModelOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Model) || string.IsNullOrWhiteSpace(options.Provider))
            throw InvalidConfiguration(alias, "Provider and Model are required.");
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
            throw InvalidConfiguration(alias, "Endpoint must be a complete HTTP or HTTPS URL without embedded credentials or fragments.");
        if (options.TimeoutSeconds is < 1 or > 600)
            throw InvalidConfiguration(alias, "TimeoutSeconds must be between 1 and 600.");
        if (options.MaxTokensParameter is not ("max_tokens" or "max_completion_tokens"))
            throw InvalidConfiguration(alias, "MaxTokensParameter must be max_tokens or max_completion_tokens.");
        if (options.DefaultMaxTokens is <= 0)
            throw InvalidConfiguration(alias, "DefaultMaxTokens must be positive when provided.");
        if (string.IsNullOrWhiteSpace(options.ApiKey) && string.IsNullOrWhiteSpace(options.ApiKeyConfigKey))
            throw InvalidConfiguration(alias, "ApiKey or ApiKeyConfigKey is required.");
    }

    private static ModelRoutingException InvalidConfiguration(string alias, string reason) =>
        new("MODEL_CONFIGURATION_ERROR", $"Model configuration '{alias}': {reason}", 503);
}
