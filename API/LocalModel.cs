using System.Text;
using System.Text.Json;
using ULMLoader.Runtime;

namespace ULMLoader.API;

/// <summary>One shared model per game process. Configure before loading; conflicting registrations fail.</summary>
public static class LocalModel
{
    private static readonly object Gate = new();
    private static readonly SemaphoreSlim InferenceGate = new(1, 1);
    private static readonly CancellationTokenSource Lifetime = new();
    private static ModelRequest? _request;
    private static Task? _loadTask;
    private static LoaderStatus _status = new(LoaderState.Unavailable, "No model registered");
    private static ServerProcess? _server;
    private static bool _stopped;

    public static LoaderStatus Status => Volatile.Read(ref _status);
    public static bool IsReady => Status.State == LoaderState.Ready;
    /// <summary>Raised on worker threads. Unity UI subscribers must marshal to the main thread.</summary>
    public static event Action<LoaderStatus>? StatusChanged;

    public static void Configure(ModelRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Id)) throw new ArgumentException("Model ID is required.");
        lock (Gate)
        {
            if (_stopped) throw new InvalidOperationException("ULMLoader has stopped.");
            if (_request != null)
            {
                if (_request == request) return;
                throw new InvalidOperationException($"A model is already registered: {_request.Id}");
            }
            _request = request;
        }
        SetStatus(new(LoaderState.Configured, $"Model configured: {request.Id}"));
    }

    /// <summary>Starts once; cancelling a caller's wait does not cancel the shared load.</summary>
    public static Task LoadAsync(CancellationToken cancellationToken = default)
    {
        lock (Gate)
        {
            if (_stopped) throw new InvalidOperationException("ULMLoader has stopped.");
            var request = _request ?? throw new InvalidOperationException("Configure a model first.");
            _loadTask ??= Task.Run(() => LoadCoreAsync(request, Lifetime.Token));
            return _loadTask.WaitAsync(cancellationToken);
        }
    }

    private static async Task LoadCoreAsync(ModelRequest request, CancellationToken ct)
    {
        ServerProcess? server = null;
        try
        {
            string exe = await AssetManager.AcquireRuntimeAsync(ct);
            string model = await AssetManager.AcquireModelAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            SetStatus(new(LoaderState.LoadingModel, $"Loading {request.Id}..."));
            server = new ServerProcess();
            await server.StartAsync(exe, model, request.Runtime ?? LoaderPlugin.GetRuntimeOptions(), ct);
            lock (Gate)
            {
                ct.ThrowIfCancellationRequested();
                _server = server;
                server = null;
            }
            SetStatus(new(LoaderState.Ready, $"Model ready: {request.Id}"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            SetStatus(new(LoaderState.Failed, "Local model failed to load. Check logs.", Error: ex.Message));
            LoaderPlugin.Log.LogError(ex);
            throw;
        }
        finally { server?.Dispose(); }
    }

    public static Task<string?> GenerateAsync(string prompt, InferenceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new();
        return SendAsync("completion", new
        {
            prompt, n_predict = options.MaxTokens, temperature = options.Temperature,
            stop = options.Stop ?? Array.Empty<string>(), cache_prompt = options.CachePrompt,
            top_p = options.TopP, top_k = options.TopK, seed = options.Seed,
            repeat_penalty = options.RepeatPenalty, id_slot = 0
        }, false, cancellationToken);
    }

    /// <summary>Uses the GGUF model's chat template, without requiring callers to format special tokens.</summary>
    public static Task<string?> ChatAsync(IReadOnlyList<ChatMessage> messages, InferenceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new();
        return SendAsync("v1/chat/completions", new
        {
            messages = messages.Select(m => new { role = m.Role, content = m.Content }),
            max_tokens = options.MaxTokens, temperature = options.Temperature,
            stop = options.Stop ?? Array.Empty<string>(), cache_prompt = options.CachePrompt,
            top_p = options.TopP, top_k = options.TopK, seed = options.Seed,
            repeat_penalty = options.RepeatPenalty, id_slot = 0, stream = false
        }, true, cancellationToken);
    }

    /// <summary>Checks that the loaded server is responsive. No prompt is cached across translations.</summary>
    public static async Task WarmupAsync(string prefix, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime.Token);
        var server = _server ?? throw new InvalidOperationException("Model is not ready.");
        using var response = await server.Client.GetAsync("health", linked.Token);
        response.EnsureSuccessStatusCode();
    }

    public static async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime.Token);
        await InferenceGate.WaitAsync(linked.Token);
        try
        {
            var server = _server ?? throw new InvalidOperationException("Model is not ready.");
            using var response = await server.Client.PostAsync("slots/0?action=erase",
                new ByteArrayContent(Array.Empty<byte>()), linked.Token);
            response.EnsureSuccessStatusCode();
        }
        finally { InferenceGate.Release(); }
    }

    private static async Task<string?> SendAsync(string route, object payload, bool chat, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Lifetime.Token);
        await InferenceGate.WaitAsync(linked.Token);
        try
        {
            var server = _server;
            if (!IsReady || server == null) throw new InvalidOperationException("Model is not ready.");
            if (!server.IsRunning)
            {
                SetStatus(new(LoaderState.Failed, "llama-server exited", Error: "Server process exited."));
                throw new InvalidOperationException("llama-server exited.");
            }
            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var response = await server.Client.PostAsync(route, content, linked.Token);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(linked.Token));
            return (chat
                ? document.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()
                : document.RootElement.GetProperty("content").GetString())?.Trim();
        }
        finally { InferenceGate.Release(); }
    }

    internal static bool HasRequest { get { lock (Gate) return _request != null; } }

    internal static void SetStatus(LoaderStatus status)
    {
        if (_stopped && status.State != LoaderState.Stopped) return;
        Volatile.Write(ref _status, status);
        if (StatusChanged == null) return;
        foreach (Action<LoaderStatus> callback in StatusChanged.GetInvocationList())
        {
            try { callback(status); }
            catch (Exception ex) { LoaderPlugin.Log.LogWarning($"Status subscriber failed: {ex.Message}"); }
        }
    }

    internal static void Stop()
    {
        lock (Gate)
        {
            _stopped = true;
            Lifetime.Cancel();
            _server?.Dispose();
            _server = null;
        }
        SetStatus(new(LoaderState.Stopped, "ULMLoader stopped"));
    }
}
