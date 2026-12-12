using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ULMLoader.API;

namespace ULMLoader.Runtime;

internal static class AssetManager
{
    private static readonly string[] RequiredRuntimeFiles =
        { "llama-server.exe", "llama.dll", "ggml.dll", "ggml-base.dll" };

    internal static async Task<string> AcquireRuntimeAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("ULMLoader currently requires 64-bit Windows.");
        string release = LoaderPlugin.RuntimeRelease.Value;
        string backend = LoaderPlugin.RuntimeBackend.Value.ToLowerInvariant();
        ValidateFileName(release);
        if (backend != "cpu" && backend != "vulkan")
            throw new ArgumentException("Runtime Backend must be cpu or vulkan.");
        string archiveName = $"llama-{release}-bin-win-{backend}-x64.zip";
        string hash = LoaderPlugin.RuntimeSha256.Value.Trim();
        if (string.IsNullOrEmpty(hash) && release == "b12359")
            hash = backend == "cpu"
                ? "837c1655e87df3b66989f4be33a792a1399c785bf259038dc75c900096683e69"
                : "e8d18c6e4210cca87e7307c2ea78363ac8d158e4e1397358ec96ab70b53a0d5e";
        string identity = $"{release}/{backend}/{hash.ToLowerInvariant()}";
        // Keep each archive in its own immutable directory. This avoids replacing DLLs that
        // Windows Defender, a stale server, or another process currently has open.
        string runtimeKey = string.IsNullOrEmpty(hash) ? "unverified" : hash[..Math.Min(hash.Length, 16)].ToLowerInvariant();
        string directory = Path.Combine(LoaderPlugin.DataDirectory, "runtimes", release, backend, runtimeKey);
        string manifest = Path.Combine(directory, "complete.txt");
        if (File.Exists(manifest) && File.ReadAllText(manifest) == identity &&
            TryFindRuntimeExecutable(directory, backend, out string? existingExe))
            return existingExe!;

        Directory.CreateDirectory(directory);
        string archive = Path.Combine(directory, archiveName);
        string? cachedArchive = await FindCachedRuntimeArchiveAsync(new[]
        {
            archive,
            Path.Combine(Path.GetDirectoryName(directory)!, archiveName)
        }, hash, ct);
        if (cachedArchive != null)
        {
            archive = cachedArchive;
            LoaderPlugin.Log.LogInfo($"Reusing SHA-256 verified runtime archive: {archive}");
        }
        else
        {
            string[] baseUrls = new[] { LoaderPlugin.RuntimeBaseUrl.Value }
                .Concat(LoaderPlugin.RuntimeFallbackBaseUrls.Value
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (baseUrls.Length == 0)
                throw new InvalidOperationException("Configure a runtime download BaseUrl in ULMLoader settings.");
            string[] urls = baseUrls.Select(baseUrl =>
            {
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
                    (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
                    throw new ArgumentException($"Invalid runtime BaseUrl: {baseUrl}");
                return $"{baseUrl.TrimEnd('/')}/{release}/{archiveName}";
            }).ToArray();
            LocalModel.SetStatus(new(LoaderState.DownloadingRuntime, "Downloading AI runtime"));
            await DownloadAsync(urls, archive, LoaderState.DownloadingRuntime, "Downloading AI runtime", hash, ct);
        }
        LocalModel.SetStatus(new(LoaderState.DownloadingRuntime, "Extracting AI runtime"));
        if (File.Exists(manifest)) File.Delete(manifest);
        // Keep the complete release package, including dynamically selected CPU backends.
        using (var zip = ZipFile.OpenRead(archive))
        {
            string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string target = Path.GetFullPath(Path.Combine(directory, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Runtime archive contains an unsafe path.");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
        }
        if (!TryFindRuntimeExecutable(directory, backend, out string? executable))
            throw new InvalidDataException("Runtime archive is missing llama-server or its backend libraries.");
        ct.ThrowIfCancellationRequested();
        File.WriteAllText(manifest, identity);
        return executable!;
    }

    private static async Task<string?> FindCachedRuntimeArchiveAsync(IEnumerable<string> candidates,
        string hash, CancellationToken ct)
    {
        // Never promote a partial download or trust a ZIP solely because it exists.
        // Custom releases without an expected checksum cannot safely reuse an old archive.
        if (string.IsNullOrWhiteSpace(hash)) return null;
        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(candidate)) continue;
            try
            {
                await VerifyHashAsync(candidate, hash, ct);
                return candidate;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                LoaderPlugin.Log.LogWarning($"Ignoring unusable runtime archive {candidate}: {ex.Message}");
            }
        }
        return null;
    }

    private static bool TryFindRuntimeExecutable(string directory, string backend, out string? executable)
    {
        foreach (string candidate in Directory.GetFiles(directory, "llama-server.exe", SearchOption.AllDirectories))
        {
            string exeDirectory = Path.GetDirectoryName(candidate)!;
            if (!RequiredRuntimeFiles.All(name => File.Exists(Path.Combine(exeDirectory, name)))) continue;
            if (!Directory.GetFiles(exeDirectory, "ggml-cpu*.dll").Any()) continue;
            if (backend == "vulkan" && !Directory.GetFiles(exeDirectory, "ggml-vulkan*.dll").Any()) continue;
            executable = candidate;
            return true;
        }
        executable = null;
        return false;
    }

    internal static async Task<string> AcquireModelAsync(ModelRequest request, CancellationToken ct)
    {
        string? configuredPath = string.IsNullOrWhiteSpace(LoaderPlugin.ModelPath.Value)
            ? request.ModelPath : LoaderPlugin.ModelPath.Value;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string path = Path.GetFullPath(configuredPath);
            await ValidateModelAsync(path, request.Sha256, ct);
            return path;
        }

        if (!Uri.TryCreate(request.ModelUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && uri.Scheme != "http"))
            throw new ArgumentException("A model path or HTTP(S) model download URL is required.");
        ValidateFileName(request.Id);
        string name = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
        ValidateFileName(name);
        string directory = Path.Combine(LoaderPlugin.DataDirectory, "models", request.Id);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, name);
        string manifest = destination + ".source";
        string identity = request.ModelUrl + "\n" + request.Sha256;
        if (!File.Exists(destination))
        {
            string legacyPath = Path.Combine(LoaderPlugin.PersistentDataDirectory,
                "TranslateUs", "models", name);
            if (File.Exists(legacyPath))
            {
                await ValidateModelAsync(legacyPath, request.Sha256, ct);
                LoaderPlugin.Log.LogInfo($"Reused existing TranslateUs model: {legacyPath}");
                return legacyPath;
            }
        }
        if (File.Exists(destination) && File.Exists(manifest) && File.ReadAllText(manifest) == identity)
        {
            await ValidateModelAsync(destination, request.Sha256, ct);
            return destination;
        }

        LocalModel.SetStatus(new(LoaderState.DownloadingModel, "Downloading AI model"));
        await DownloadAsync(request.ModelUrl, destination, LoaderState.DownloadingModel, "Downloading AI model",
            request.Sha256, ct, validateGguf: true);
        File.WriteAllText(manifest, identity);
        return destination;
    }

    private static async Task DownloadAsync(string url, string destination, LoaderState state,
        string label, string? sha256, CancellationToken ct, bool validateGguf = false)
        => await DownloadAsync(new[] { url }, destination, state, label, sha256, ct, validateGguf);

    private static async Task DownloadAsync(string[] urls, string destination, LoaderState state,
        string label, string? sha256, CancellationToken ct, bool validateGguf = false)
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ULMLoader/0.1.0");
        string temporary = destination + ".partial";
        Exception? lastError = null;
        for (int source = 0; source < urls.Length; source++)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    LoaderPlugin.Log.LogInfo($"{label} from {urls[source]} (source {source + 1}/{urls.Length}, attempt {attempt}/3)...");
                    using var response = await client.GetAsync(urls[source], HttpCompletionOption.ResponseHeadersRead, ct);
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? -1;
                    await using (var input = await response.Content.ReadAsStreamAsync(ct))
                    await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                                     81920, useAsync: true))
                    {
                        var buffer = new byte[81920];
                        long received = 0;
                        long lastReport = -1;
                        while (true)
                        {
                            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            idle.CancelAfter(TimeSpan.FromSeconds(60));
                            int count = await input.ReadAsync(buffer.AsMemory(), idle.Token);
                            if (count == 0) break;
                            await output.WriteAsync(buffer.AsMemory(0, count), ct);
                            received += count;
                            if (received - lastReport >= 1024 * 1024 || received == total)
                            {
                                lastReport = received;
                                LocalModel.SetStatus(new(state, label, received, total));
                            }
                        }
                        if (total >= 0 && received != total) throw new IOException("Download ended before Content-Length.");
                    }
                    await VerifyHashAsync(temporary, sha256, ct);
                    if (validateGguf) await ValidateModelAsync(temporary, null, ct);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temporary, destination, overwrite: true);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
                {
                    lastError = ex;
                    LoaderPlugin.Log.LogWarning(
                        $"Download failed from {urls[source]} (attempt {attempt}/3): {ex.Message}");
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception cleanup) { LoaderPlugin.Log.LogWarning($"Could not remove partial download: {cleanup.Message}"); }
                    if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
                }
            }
        }
        throw new HttpRequestException($"Download failed from all {urls.Length} configured source(s).", lastError);
    }

    private static async Task ValidateModelAsync(string path, string? hash, CancellationToken ct)
    {
        await using (var file = File.OpenRead(path))
        {
            var magic = new byte[4];
            if (await file.ReadAsync(magic.AsMemory(), ct) != 4 || EncodingMagic(magic) != "GGUF")
                throw new InvalidDataException($"Model is not a GGUF file: {path}");
        }
        await VerifyHashAsync(path, hash, ct);
    }

    private static string EncodingMagic(byte[] bytes) => System.Text.Encoding.ASCII.GetString(bytes);

    private static async Task VerifyHashAsync(string path, string? expected, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expected)) return;
        await using var file = File.OpenRead(path);
        using var sha = SHA256.Create();
        string actual = Convert.ToHexString(await sha.ComputeHashAsync(file, ct));
        if (!actual.Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch: {Path.GetFileName(path)}");
    }

    private static void ValidateFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || value.EndsWith('.') || value.EndsWith(' '))
            throw new ArgumentException("Invalid model ID, release tag or filename.");
    }
}
