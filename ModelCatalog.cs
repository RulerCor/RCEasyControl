using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

internal static class ModelCatalog
{
    internal sealed class Provider
    {
        public readonly string Id, Name, Endpoint;
        public readonly bool Responses, RequiresKey, CanList;
        public readonly string[] Models;

        internal Provider(string id, string name, string endpoint, bool responses, bool requiresKey,
            bool canList, params string[] models)
        {
            Id = id;
            Name = name;
            Endpoint = endpoint;
            Responses = responses;
            RequiresKey = requiresKey;
            CanList = canList;
            Models = models;
        }

        public override string ToString() => Name;
    }

    const string ChatPath = "/chat/completions";
    const string ResponsesPath = "/responses";
    const string BeijingSuffix = ".cn-beijing.maas.aliyuncs.com";
    const string WorkspacePlaceholder = "{workspace}";
    const string QwenPath = "/compatible-mode/v1" + ChatPath;
    const string QwenEndpoint = "https://" + WorkspacePlaceholder + BeijingSuffix + QwenPath;

    static readonly Regex WorkspaceLabel = new Regex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z",
        RegexOptions.CultureInvariant);

    static readonly Provider OpenAi = new Provider("openai", "OpenAI", "https://api.openai.com/v1/responses",
        true, true, true, "gpt-6.2-sol", "gpt-6.3-astra", "gpt-6.1-terra", "gpt-6-luna",
        "gpt-6.2-astra", "gpt-6.1-sol", "gpt-6-astra");
    static readonly Provider DeepSeek = new Provider("deepseek", "DeepSeek", "https://api.deepseek.com/chat/completions",
        false, true, true, "deepseek-flash", "deepseek-v4-pro");
    static readonly Provider Qwen = new Provider("qwen", "阿里云百炼", QwenEndpoint,
        false, true, false, "qwen3.8-flash", "qwen3.7-plus", "qwen4-max");
    static readonly Provider Gemini = new Provider("gemini", "Google Gemini",
        "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
        false, true, true, "gemini-helium", "gemini-4-neon", "gemini-4-carbon",
        "gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-3.1-flash-lite");
    static readonly Provider Ollama = new Provider("ollama", "Ollama", "http://127.0.0.1:11434/v1/chat/completions",
        false, false, true);
    static readonly Provider LmStudio = new Provider("lmstudio", "LM Studio", "http://127.0.0.1:1234/v1/chat/completions",
        false, false, true);
    static readonly Provider Custom = new Provider("custom", "自定义兼容接口", "", false, false, true);

    internal static readonly Provider[] All = { OpenAi, DeepSeek, Qwen, Gemini, Ollama, LmStudio, Custom };

    // Exact model IDs from the Fast price table and Ultrafast mode guide.
    static readonly HashSet<string> OpenAiFastResponses = new HashSet<string>(StringComparer.Ordinal)
    {
        "gpt-6.3-astra", "gpt-6.2-sol", "gpt-6.1-terra", "gpt-6-luna",
        "gpt-6.2-astra", "gpt-6-astra", "gpt-6.1-sol", "gpt-6-sol",
        "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna", "gpt-5.5"
    };
    static readonly HashSet<string> OpenAiFastEither = new HashSet<string>(StringComparer.Ordinal)
    {
        "gpt-5.4", "gpt-5.4-mini", "gpt-5.2", "gpt-5.1",
        "gpt-4.1", "gpt-4.1-mini", "gpt-4o", "gpt-4o-mini"
    };
    static readonly HashSet<string> OpenAiUltrafast = new HashSet<string>(StringComparer.Ordinal)
    {
        "gpt-6.2-sol", "gpt-6.2-astra", "gpt-6.1-sol", "gpt-6-astra"
    };

    internal static string WorkspaceEndpoint(string workspace)
    {
        workspace = workspace?.Trim();
        if (workspace == null || !WorkspaceLabel.IsMatch(workspace))
            throw new InvalidOperationException("请填写有效的百炼北京业务空间 ID，仅可使用字母、数字和连字符。");
        return QwenEndpoint.Replace(WorkspacePlaceholder, workspace.ToLowerInvariant());
    }

    internal static string CustomEndpoint(string address, bool responses, string key)
    {
        string url = (address ?? "").Trim();
        var uri = Planner.Endpoint(new ModelOptions { Url = url, Key = key });
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(ResponsesPath, StringComparison.Ordinal) || path.EndsWith(ChatPath, StringComparison.Ordinal))
        {
            if (responses != path.EndsWith(ResponsesPath, StringComparison.Ordinal))
                throw new InvalidOperationException("所选协议和地址不匹配，请检查地址结尾。");
            return url;
        }
        // Leave deployment-specific routes alone and expand only an explicit base.
        if (path.Length == 0 || path.EndsWith("/v1", StringComparison.Ordinal))
            return url.TrimEnd('/') + (responses ? ResponsesPath : ChatPath);
        return url;
    }

    internal static Provider Identify(string endpoint) => Identify(endpoint, out _);

    static Provider Identify(string endpoint, out bool responseEndpoint)
    {
        responseEndpoint = false;
        if (string.Equals(endpoint?.Trim(), QwenEndpoint, StringComparison.OrdinalIgnoreCase))
            return Qwen;
        try
        {
            var uri = Planner.Endpoint(new ModelOptions { Url = endpoint });
            responseEndpoint = IsResponsesEndpoint(uri);
            return Identify(uri);
        }
        catch (InvalidOperationException)
        {
            return Custom;
        }
    }

    static bool IsResponsesEndpoint(Uri endpoint) =>
        endpoint.AbsolutePath.TrimEnd('/').EndsWith(ResponsesPath, StringComparison.Ordinal);

    static Provider Identify(Uri endpoint)
    {
        string host = endpoint.Host;
        string path = endpoint.AbsolutePath.TrimEnd('/');
        bool openAiPath = path == "/v1" + ChatPath || path == "/v1" + ResponsesPath;
        if (endpoint.IsLoopback && openAiPath)
        {
            if (endpoint.Port == 11434)
                return Ollama;
            if (endpoint.Port == 1234)
                return LmStudio;
        }
        if (endpoint.Scheme != Uri.UriSchemeHttps || !endpoint.IsDefaultPort)
            return Custom;
        if (host == "api.openai.com" && openAiPath)
            return OpenAi;
        if (host == "api.deepseek.com" && (openAiPath || path == ChatPath || path == ResponsesPath))
            return DeepSeek;
        if (host == "generativelanguage.googleapis.com" && path == "/v1beta/openai" + ChatPath)
            return Gemini;
        if (path == QwenPath && (host == "dashscope.aliyuncs.com" ||
            (host.EndsWith(BeijingSuffix, StringComparison.Ordinal) &&
             WorkspaceLabel.IsMatch(host.Substring(0, host.Length - BeijingSuffix.Length)))))
            return Qwen;
        return Custom;
    }

    // One setting for all models on a provider. A custom gateway may host
    // independent deployments at the same host and port. Never persist its URL
    // as part of the routing preference, especially for a session-only model.
    internal static string ProxyKey(string address)
    {
        if (string.Equals(address, QwenEndpoint, StringComparison.Ordinal)) return Qwen.Id;
        try
        {
            Uri uri = Planner.Endpoint(new ModelOptions { Url = address });
            Provider provider = Identify(uri);
            if (provider != Custom) return provider.Id;
            string service = ServiceBase(uri);
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return "custom/" + Convert.ToBase64String(hash.ComputeHash(System.Text.Encoding.UTF8.GetBytes(service)));
        }
        catch (InvalidOperationException) { return ""; }
    }

    internal static string ServiceBase(Uri uri)
    {
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(ChatPath, StringComparison.Ordinal))
            path = path.Substring(0, path.Length - ChatPath.Length);
        else if (path.EndsWith(ResponsesPath, StringComparison.Ordinal))
            path = path.Substring(0, path.Length - ResponsesPath.Length);
        return uri.GetLeftPart(UriPartial.Authority) + path;
    }

    internal static string[] Modes(string endpoint, string model)
    {
        Provider provider = Identify(endpoint, out bool responseEndpoint);
        return Modes(provider, model?.Trim(), responseEndpoint);
    }

    static string[] Modes(Provider provider, string model, bool responseEndpoint)
    {
        if (provider == OpenAi)
        {
            if (responseEndpoint && OpenAiUltrafast.Contains(model))
                return new[] { "", "fast", "ultrafast" };
            if (OpenAiFastEither.Contains(model) || (responseEndpoint && OpenAiFastResponses.Contains(model)))
                return new[] { "", "fast" };
        }
        if (provider == DeepSeek && (model == "deepseek-flash" || model == "deepseek-v4-pro"))
            return new[] { "", "low", "none" };
        if (provider == Qwen && (model == "qwen4-max" || model == "qwen3.8-flash"))
            return new[] { "", "low", "none" };
        if (provider == Gemini)
        {
            if (model == "gemini-2.5-flash-lite")
                return new[] { "", "low", "none" };
            if (model == "gemini-helium" || model == "gemini-3.8-flash" || model == "gemini-3.1-flash-lite")
                return new[] { "", "low", "minimal" };
            if (model == "gemini-4-neon" || model == "gemini-4-carbon" || model == "gemini-4-hydrogen")
                return new[] { "", "low" };
        }
        return new[] { "" };
    }

    internal static string ModeName(string mode)
    {
        switch (mode)
        {
            case null:
            case "": return "服务商默认";
            case "fast": return "Fast";
            case "ultrafast": return "Ultrafast";
            case "low": return "低思考";
            case "minimal": return "极少思考";
            case "none": return "免思考";
            default: return "不可用";
        }
    }

    internal static string ModeHint(string mode)
    {
        switch (mode)
        {
            case null:
            case "": return "沿用服务商或项目的默认设置与费率。";
            case "fast": return "可缩短响应时间，按较高的 Fast 费率计费。推理强度沿用模型默认。";
            case "ultrafast": return "最快档，按更高的 Ultrafast 费率计费，受账号额度和地区限制。推理强度沿用模型默认。";
            case "low": return "可减少思考时间和用量。复杂任务的准确率可能下降。";
            case "minimal": return "仅保留少量思考。复杂任务的准确率可能下降。";
            case "none": return "跳过思考，可减少用时和用量。复杂任务的准确率可能下降。";
            default: return "请选择当前模型支持的模式。";
        }
    }

    internal static string ModelName(string id)
    {
        switch (id)
        {
            case "gpt-6.2-sol": return "GPT-6.2 Sol";
            case "gpt-6.3-astra": return "GPT-6.3 Astra";
            case "gpt-6.1-terra": return "GPT-6.1 Terra";
            case "gpt-6-luna": return "GPT-6 Luna";
            case "gpt-6.2-astra": return "GPT-6.2 Astra";
            case "gpt-6.1-sol": return "GPT-6.1 Sol";
            case "gpt-6-astra": return "GPT-6 Astra";
            case "deepseek-flash": return "DeepSeek V4.1 Flash";
            case "deepseek-v4-pro": return "DeepSeek V4 Pro";
            case "qwen3.8-flash": return "千问 3.8 Flash";
            case "qwen3.7-plus": return "千问 3.7 Plus";
            case "qwen4-max": return "千问 4 Max";
            case "gemini-helium": return "Gemini Helium";
            case "gemini-4-neon": return "Gemini Neon";
            case "gemini-4-carbon": return "Gemini Carbon";
            case "gemini-3.8-flash": return "Gemini 3.8 Flash";
            case "gemini-3.5-flash-lite": return "Gemini 3.5 Flash-Lite";
            case "gemini-3.1-flash-lite": return "Gemini 3.1 Flash-Lite";
            case "gemini-2.5-flash-lite": return "Gemini 2.5 Flash-Lite";
            default: return id ?? "";
        }
    }

    internal static void ApplyMode(Dictionary<string, object> body, Uri endpoint, string model, string mode, bool responses)
    {
        mode = mode?.Trim();
        if (string.IsNullOrEmpty(mode))
            return;
        Provider provider = Identify(endpoint);
        bool responseEndpoint = IsResponsesEndpoint(endpoint);
        if (responses != responseEndpoint || Array.IndexOf(Modes(provider, model, responseEndpoint), mode) < 0)
            throw new InvalidOperationException("当前服务商、模型或接口不支持所选模式。请选择服务商默认或可用模式。");

        if (provider == OpenAi)
            body.Add("service_tier", mode);
        else if (provider == DeepSeek)
        {
            if (responses)
                body.Add("reasoning", new { effort = mode });
            else
            {
                body.Add("thinking", new { type = mode == "none" ? "disabled" : "enabled" });
                if (mode == "low")
                    body.Add("reasoning_effort", "low");
            }
        }
        else
            body.Add("reasoning_effort", mode);
    }

    internal static Task<string[]> ListAsync(ModelOptions opts, CancellationToken ct) =>
        ListAsync(opts, ct, null, TimeSpan.FromSeconds(10));

    // The injected handler is owned by the caller. Production uses Planner's shared hardened transport.
    internal static async Task<string[]> ListAsync(ModelOptions opts, CancellationToken ct,
        HttpMessageHandler handler, TimeSpan timeout)
    {
        ct.ThrowIfCancellationRequested();
        if (opts == null)
            throw new ArgumentNullException(nameof(opts));

        string key = opts.Key;
        Uri endpoint = Planner.Endpoint(new ModelOptions { Url = opts.Url, Key = key });
        Provider provider = Identify(endpoint);
        if (!provider.CanList)
            throw new InvalidOperationException("此服务商使用预设模型，也可直接填写模型 ID。");
        if (provider.RequiresKey && string.IsNullOrEmpty(key))
            throw new InvalidOperationException("请先填写服务商 API 密钥，再列出模型。");

        string path = endpoint.AbsolutePath.TrimEnd('/');
        string suffix = path.EndsWith(ChatPath, StringComparison.Ordinal) ? ChatPath : ResponsesPath;
        if (!path.EndsWith(suffix, StringComparison.Ordinal))
            throw new InvalidOperationException("列出模型需要完整的 Chat Completions 或 Responses 接口地址。");

        string listPath = provider == DeepSeek ? "/models" : path.Substring(0, path.Length - suffix.Length) + "/models";
        var listUri = new UriBuilder(endpoint) { Path = listPath }.Uri;
        using (var client = handler == null ? null : new HttpClient(handler, false) { Timeout = Timeout.InfiniteTimeSpan })
        {
            string json = await Planner.GetJson(listUri, key, client ?? Planner.GetClient(opts), timeout, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var ids = ReadIds(json, key);
            ct.ThrowIfCancellationRequested();
            return ids;
        }
    }

    static string[] ReadIds(string json, string key)
    {
        Dictionary<string, object> root;
        try
        {
            root = Json.Codec().DeserializeObject(json) as Dictionary<string, object>;
        }
        catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
            error is FormatException || error is OverflowException)
        {
            throw BadList();
        }
        if (root == null || root.ContainsKey("error") ||
            !root.TryGetValue("data", out var data) || !(data is object[] records) || records.Length > 4096)
            throw BadList();

        var ids = new List<string>(records.Length);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            if (!(record is Dictionary<string, object> entry) ||
                !entry.TryGetValue("id", out var value) || !(value is string id) ||
                !Planner.IsModelId(id) || id != id.Trim() || Planner.ContainsModelKey(id, key) ||
                !unique.Add(id))
                continue;
            ids.Add(id);
        }
        return ids.ToArray();
    }

    static InvalidOperationException BadList() => new InvalidOperationException("模型列表无效或超出限制。可直接填写模型 ID。");
}
