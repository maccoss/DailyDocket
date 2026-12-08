using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DailyDocket.Core.Processes;
using Microsoft.Extensions.Logging;

namespace DailyDocket.Core.LocalModel;

/// <summary>What to start: the server, the model file, and whether to put the model on the GPU.</summary>
public sealed record LlamaServerStart(string ServerPath, string ModelPath, bool OnGpu);

/// <summary>
/// The local model: llama.cpp's <c>llama-server</c> on localhost, started the first time a draft
/// is asked for and stopped after a while idle, so it holds no memory or battery when unused
/// (design, AI help).
/// </summary>
/// <remarks>
/// <para>
/// It is reached through the server's OpenAI-compatible endpoint with a plain HTTP request. The
/// design first named <c>Microsoft.Extensions.AI</c>'s <c>IChatClient</c>, but the app sends one
/// prompt and reads one answer, which needs no client library and its dependencies.
/// </para>
/// <para>
/// The server listens on 127.0.0.1 only, on a free port chosen at each start, and asks for a
/// random key, so another program on the computer cannot quietly use the loaded model.
/// </para>
/// </remarks>
public sealed class LlamaServer : IDisposable
{
    /// <summary>Stop the server this long after the last draft. Loading again takes about 20 s.</summary>
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);

    /// <summary>The context window: the prompt (capped by LocalDrafts) plus the reply.</summary>
    public const int ContextTokens = 16384;

    private static readonly TimeSpan LoadTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromMinutes(5);

    private readonly string _logFile;
    private readonly ILogger? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Timer _idle;
    private ChildProcessJob? _job;
    private Process? _process;
    private LlamaServerStart? _running;
    private int _port;
    private string _key = "";
    private bool _disposed;

    public LlamaServer(string logFile, ILogger<LlamaServer>? log = null)
    {
        _logFile = logFile;
        _log = log;
        _idle = new Timer(_ => StopIfIdle());
    }

    /// <summary>Whether the model is loaded now (for the status bar).</summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>
    /// The server's arguments. The CPU runs the model with no GPU device at all (<c>-dev none</c>),
    /// since on the Surface the CPU was faster than the Adreno GPU (December 2026). Thinking is off:
    /// a reply box cannot wait for the model to reason first. One slot, since drafts are one at a
    /// time and each slot holds its own share of memory.
    /// </summary>
    public static IReadOnlyList<string> Arguments(LlamaServerStart start, int port, string key, string logFile)
    {
        var arguments = new List<string>
        {
            "-m", start.ModelPath,
            "--host", "127.0.0.1",
            "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--api-key", key,
            "-c", ContextTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-np", "1",
            "-rea", "off",
            "--no-webui",
            "--log-file", logFile,
        };
        if (!start.OnGpu)
        {
            arguments.AddRange(["-dev", "none", "-ngl", "0"]);
        }

        return arguments;
    }

    /// <summary>
    /// Sends one prompt and returns the model's answer, starting the server (or restarting it with
    /// new settings) first. Throws <see cref="InvalidOperationException"/> with a message for the user.
    /// </summary>
    public async Task<string> CompleteAsync(LlamaServerStart start, string prompt, int maxTokens, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _idle.Change(Timeout.Infinite, Timeout.Infinite);
            if (_running != start || !IsRunning)
            {
                StopLocked();
                progress?.Report("Starting the local model. The first draft takes a little longer...");
                await StartLocked(start, cancellationToken).ConfigureAwait(false);
            }

            progress?.Report("The local model is drafting...");
            return await AskLocked(prompt, maxTokens, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed)
            {
                _idle.Change(IdleTimeout, Timeout.InfiniteTimeSpan);
            }

            _gate.Release();
        }
    }

    private async Task StartLocked(LlamaServerStart start, CancellationToken cancellationToken)
    {
        _port = FreePort();
        _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var info = new ProcessStartInfo(start.ServerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(start.ServerPath) ?? "",
        };
        foreach (var argument in Arguments(start, _port, _key, _logFile))
        {
            info.ArgumentList.Add(argument);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_logFile) ?? ".");
        var watch = Stopwatch.StartNew();
        try
        {
            _process = Process.Start(info) ?? throw new InvalidOperationException("The local model's server did not start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"The local model's server could not start ({e.Message}). Reinstall DailyDocket, or check LocalServerPath in settings.json.", e);
        }

        _job ??= new ChildProcessJob();
        _job.Add(_process);
        _running = start;
        _log?.LogInformation("Starting llama-server for {Model} on the {Device}, port {Port}", Path.GetFileName(start.ModelPath), start.OnGpu ? "GPU" : "CPU", _port);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LoadTimeout);
        while (true)
        {
            if (_process.HasExited)
            {
                var code = _process.ExitCode;
                StopLocked();
                throw new InvalidOperationException($"The local model's server stopped while loading (exit code {code}). Its log is {_logFile}.");
            }

            try
            {
                using var response = await _http.GetAsync(Url("/health"), timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    _log?.LogInformation("llama-server loaded the model in {Seconds:N0} s", watch.Elapsed.TotalSeconds);
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                StopLocked();
                throw new InvalidOperationException($"The local model did not load within {LoadTimeout.TotalMinutes:N0} minutes. Its log is {_logFile}.");
            }

            await Task.Delay(500, timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task<string> AskLocked(string prompt, int maxTokens, CancellationToken cancellationToken)
    {
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt }),
            ["max_tokens"] = maxTokens,
            ["temperature"] = 0.6,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("/v1/chat/completions"))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReplyTimeout);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"The local model refused the request ({(int)response.StatusCode}). Its log is {_logFile}.");
            }

            var answer = JsonNode.Parse(text)?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
            _log?.LogInformation("The local model answered in {Seconds:N1} s ({Characters} characters)", watch.Elapsed.TotalSeconds, answer?.Length ?? 0);
            return answer ?? "";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"The local model took more than {ReplyTimeout.TotalMinutes:N0} minutes to answer. Write the reply yourself, or try again.");
        }
        catch (HttpRequestException e)
        {
            var stopped = !IsRunning;
            StopLocked();
            throw new InvalidOperationException(stopped
                ? $"The local model's server stopped while drafting. Its log is {_logFile}. Try again."
                : $"The local model could not be reached ({e.Message}). Try again.", e);
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("The local model's answer could not be read. Try again.", e);
        }
    }

    private Uri Url(string path) => new($"http://127.0.0.1:{_port}{path}");

    /// <summary>A port nothing is listening on now. Another program could take it before the server does, which only fails that start.</summary>
    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void StopIfIdle()
    {
        // A draft in progress holds the gate and restarts the timer when it finishes.
        if (!_gate.Wait(0))
        {
            return;
        }

        try
        {
            if (IsRunning)
            {
                _log?.LogInformation("Stopping llama-server after {Minutes:N0} minutes idle", IdleTimeout.TotalMinutes);
            }

            StopLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void StopLocked()
    {
        var process = _process;
        _process = null;
        _running = null;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // It ended on its own in the meantime.
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            _log?.LogWarning(e, "Could not stop llama-server");
        }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // A draft in progress could hold the gate for minutes; quitting must not wait for it. The
        // job object would end the server anyway once the app is gone.
        var held = _gate.Wait(TimeSpan.FromSeconds(2));
        try
        {
            _disposed = true;
            _idle.Dispose();
            StopLocked();
            _job?.Dispose();
            _http.Dispose();
        }
        finally
        {
            if (held)
            {
                _gate.Release();
            }
        }
    }
}
