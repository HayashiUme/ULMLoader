using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using ULMLoader.API;

namespace ULMLoader.Runtime;

internal sealed class ServerProcess : IDisposable
{
    private Process? _process;
    private JobObject? _job;
    internal HttpClient Client { get; private set; } = null!;
    internal bool IsRunning => _process is { HasExited: false };

    internal async Task StartAsync(string executable, string model, RuntimeOptions options, CancellationToken ct)
    {
        if (options.Threads < 1 || options.ContextSize < 512 || options.GpuLayers < 0)
            throw new ArgumentException("Threads >= 1, context >= 512 and GPU layers >= 0 are required.");
        if (LoaderPlugin.RuntimeBackend.Value.Equals("cpu", StringComparison.OrdinalIgnoreCase) && options.GpuLayers > 0)
            throw new ArgumentException("GPU offload requires the vulkan runtime backend.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        // Environment keeps the ephemeral API key out of command-line logs.
        start.Environment["LLAMA_API_KEY"] = key;
        foreach (string arg in new[]
        {
            "-m", model, "--host", "127.0.0.1", "--port", port.ToString(),
            "-ngl", options.GpuLayers.ToString(), "-c", options.ContextSize.ToString(),
            "-t", options.Threads.ToString(), "-tb", options.Threads.ToString(),
            "--parallel", "1", "--cache-type-k", options.CacheTypeK, "--cache-type-v", options.CacheTypeV,
            "--flash-attn", "on", "--slots", "--no-webui"
        }) start.ArgumentList.Add(arg);
        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += (_, e) => LogLine(e.Data);
        _process.ErrorDataReceived += (_, e) => LogLine(e.Data);
        ct.ThrowIfCancellationRequested();
        _process.Start();
        _job = JobObject.Attach(_process);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        Client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromMinutes(3)
        };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        LoaderPlugin.Log.LogInfo($"llama-server PID {_process.Id}, port {port}, context {options.ContextSize}, threads {options.Threads}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (_process.HasExited) throw new InvalidOperationException($"llama-server exited: {_process.ExitCode}");
            try
            {
                using var probe = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                probe.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await Client.GetAsync("health", probe.Token);
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!timeout.IsCancellationRequested) { }
            await Task.Delay(500, timeout.Token);
        }
    }

    private static void LogLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (line.Contains(" E ") || line.Contains("error:", StringComparison.OrdinalIgnoreCase))
            LoaderPlugin.Log.LogError($"[llama] {line}");
        else if (line.Contains(" W ") || line.Contains("warning:", StringComparison.OrdinalIgnoreCase))
            LoaderPlugin.Log.LogWarning($"[llama] {line}");
        else LoaderPlugin.Log.LogInfo($"[llama] {line}");
    }

    public void Dispose()
    {
        Client?.Dispose();
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch (Exception ex) { LoaderPlugin.Log.LogWarning($"Server cleanup: {ex.Message}"); }
        _process?.Dispose();
        _process = null;
        _job?.Dispose();
        _job = null;
    }
}
