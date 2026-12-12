using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using ULMLoader.API;

namespace ULMLoader;

[BepInPlugin(PluginGuid, "ULM Loader", "0.1.0")]
public sealed class LoaderPlugin : BasePlugin
{
    public const string PluginGuid = "ume.ulm.loader";
    internal new static ManualLogSource Log = null!;
    internal static Harmony Harmony = null!;
    internal static ConfigEntry<string> RuntimeBaseUrl = null!;
    internal static ConfigEntry<string> RuntimeFallbackBaseUrls = null!;
    internal static ConfigEntry<string> ModelPath = null!;
    internal static ConfigEntry<int> Threads = null!;
    internal static ConfigEntry<int> ContextSize = null!;
    internal static ConfigEntry<string> CacheTypeK = null!;
    internal static ConfigEntry<string> CacheTypeV = null!;
    internal static ConfigEntry<int> GpuLayers = null!;
    internal static ConfigEntry<string> RuntimeRelease = null!;
    internal static ConfigEntry<string> RuntimeBackend = null!;
    internal static ConfigEntry<string> RuntimeSha256 = null!;
    internal static string DataDirectory = null!;
    internal static string PersistentDataDirectory = null!;

    public override void Load()
    {
        Log = BepInEx.Logging.Logger.CreateLogSource("ULMLoader");
        PersistentDataDirectory = UnityEngine.Application.persistentDataPath;
        DataDirectory = Path.Combine(PersistentDataDirectory, "ULMLoader");
        RuntimeBaseUrl = Config.Bind("Runtime", "BaseUrl",
            "https://github.com/ggml-org/llama.cpp/releases/download",
            "Base URL for llama.cpp release downloads.");
        RuntimeFallbackBaseUrls = Config.Bind("Runtime", "FallbackBaseUrls", "",
            "Optional semicolon-separated release base URLs tried after BaseUrl fails. SHA-256 is checked for every source.");
        ModelPath = Config.Bind("Model", "Path", "",
            "Optional path to an existing GGUF model. Empty downloads the registered model.");
        RuntimeRelease = Config.Bind("Runtime", "Release", "b12359",
            "Pinned llama.cpp nightly shipping v1.0.0 binaries. Never auto-updated.");
        RuntimeBackend = Config.Bind("Runtime", "Backend", "cpu",
            "Windows x64 runtime archive: cpu or vulkan. GPU offload needs vulkan and GpuLayers > 0.");
        RuntimeSha256 = Config.Bind("Runtime", "ArchiveSha256", "",
            "Optional runtime ZIP SHA-256 override. Official b12359 CPU/Vulkan hashes are built in.");
        Threads = Config.Bind("Inference", "Threads", 2,
            "CPU threads used by llama.cpp.");
        ContextSize = Config.Bind("Inference", "ContextSize", 4096,
            "Context size in tokens.");
        CacheTypeK = Config.Bind("Inference", "KvCacheTypeK", "f16",
            "llama.cpp K cache type, e.g. f16, q8_0, q4_0.");
        CacheTypeV = Config.Bind("Inference", "KvCacheTypeV", "f16",
            "llama.cpp V cache type, e.g. f16, q8_0, q4_0.");
        GpuLayers = Config.Bind("Inference", "GpuLayers", 0,
            "Number of model layers to offload to GPU. 0 uses CPU only.");

        Harmony = new Harmony(PluginGuid);
        Harmony.PatchAll();
        UnityEngine.Application.add_quitting(new Action(LocalModel.Stop));
        Log.LogInfo("ULMLoader ready.");
    }

    internal static RuntimeOptions GetRuntimeOptions() => new(
        Threads.Value, ContextSize.Value, CacheTypeK.Value, CacheTypeV.Value, GpuLayers.Value);

    public override bool Unload()
    {
        Harmony.UnpatchSelf();
        LocalModel.Stop();
        return true;
    }
}
