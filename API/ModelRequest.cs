namespace ULMLoader.API;

public sealed record ModelRequest(
    string Id,
    string ModelUrl,
    string? ModelPath = null,
    string? Sha256 = null,
    RuntimeOptions? Runtime = null);

public sealed record RuntimeOptions(
    int Threads = 2,
    int ContextSize = 4096,
    string CacheTypeK = "f16",
    string CacheTypeV = "f16",
    int GpuLayers = 0);

public sealed record InferenceOptions(
    int MaxTokens = 128,
    float Temperature = 0.1f,
    string[]? Stop = null,
    bool CachePrompt = false,
    float TopP = 0.9f,
    int TopK = 40,
    int Seed = -1,
    float RepeatPenalty = 1.0f);

public sealed record ChatMessage(string Role, string Content);

public enum LoaderState
{
    Unavailable,
    Configured,
    DownloadingRuntime,
    DownloadingModel,
    LoadingModel,
    Ready,
    Failed,
    Stopped
}

public sealed record LoaderStatus(
    LoaderState State,
    string Message,
    long BytesDownloaded = 0,
    long BytesTotal = -1,
    string? Error = null);
