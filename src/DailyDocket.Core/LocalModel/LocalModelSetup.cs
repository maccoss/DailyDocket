using System.Runtime.InteropServices;
using DailyDocket.Core.Infrastructure;

namespace DailyDocket.Core.LocalModel;

/// <summary>Whether the local model can be used on this computer, and if not, what to do.</summary>
/// <param name="Start">What to start, when it can be used.</param>
/// <param name="Problem">Why not, written for Mike, when it cannot.</param>
/// <param name="IsOff">True when no model file has been chosen: the local model is simply not in use.</param>
public sealed record LocalModelChoice(LlamaServerStart? Start, string? Problem, bool IsOff)
{
    public bool IsReady => Start is not null;
}

/// <summary>
/// Reads the local model's settings: the model file Mike chose, the server (bundled in the
/// installer unless a setting names another), and whether to use the GPU.
/// </summary>
public static class LocalModelSetup
{
    /// <summary>The folder beside DailyDocket.exe that release.yml fills from a pinned llama.cpp release.</summary>
    public const string BundledFolder = "llama";

    public const string SetUpHint = "Setup downloads one: see Offline drafting there.";

    /// <summary>
    /// For a file that was there and is gone. Choosing it again comes first: it may only have moved,
    /// and it may be a smaller model on a computer the recommended one does not fit.
    /// </summary>
    public const string MissingHint = "If it was moved, choose it again from DailyDocket's icon in the notification area: Local model, Choose model file. Setup, under Offline drafting, can download the recommended one.";

    /// <summary>
    /// The least memory to offer the recommended model on. It is 14.4 GB and must fit beside
    /// everything else; a 24 GB computer reports a little under 24, and a 16 GB one would only swap.
    /// </summary>
    public const long LeastMemoryBytes = 22L << 30;

    public static string BundledServer(string? appDirectory = null) =>
        Path.Combine(appDirectory ?? AppContext.BaseDirectory, BundledFolder, "llama-server.exe");

    /// <summary>
    /// Whether a model file chosen by hand goes on the GPU when no setting says. ARM64 means the Surface, whose CPU
    /// wrote about 60% faster than its Adreno GPU (December 2026); on x64 the computers that turn it
    /// on have a discrete or capable integrated GPU, which llama.cpp's Vulkan build uses, falling
    /// back to the CPU when it finds none.
    /// </summary>
    public static bool GpuByDefault(Architecture architecture) => architecture != Architecture.Arm64;

    /// <summary>For the context and working memory beside the model itself.</summary>
    private const long GpuWorkingBytes = 1_000_000_000;

    /// <summary>
    /// Whether Set up offline drafting puts the model on the GPU: only when the card's own memory
    /// holds all of it. A card it does not fit was slower than the CPU (a 4 GB GTX 1650, December
    /// 2026), and integrated graphics works from the same memory as the CPU.
    /// </summary>
    public static bool GpuFits(long modelBytes, long graphicsBytes, Architecture architecture) =>
        GpuByDefault(architecture) && graphicsBytes >= modelBytes + GpuWorkingBytes;

    public static LocalModelChoice Resolve(AppSettings settings, string? appDirectory = null, Architecture? architecture = null)
    {
        var model = settings.LocalModelFile;
        if (string.IsNullOrWhiteSpace(model))
        {
            return new LocalModelChoice(null, $"The local model is not set up. {SetUpHint}", true);
        }

        if (!File.Exists(model))
        {
            return new LocalModelChoice(null, $"The local model file is missing ({model}). {MissingHint}", false);
        }

        var server = Server(settings, appDirectory);
        if (!File.Exists(server))
        {
            return new LocalModelChoice(null, ServerMissing(server), false);
        }

        var onGpu = settings.LocalModelOnGpu ?? GpuByDefault(architecture ?? RuntimeInformation.ProcessArchitecture);
        return new LocalModelChoice(new LlamaServerStart(server, model, onGpu), null, false);
    }

    /// <summary>
    /// Why this computer cannot run the recommended model, or null. Asked before the download, since
    /// finding out after 14 GB would be late.
    /// </summary>
    public static string? ProblemBeforeDownload(AppSettings settings, long memoryBytes, string? appDirectory = null)
    {
        if (memoryBytes < LeastMemoryBytes)
        {
            return $"Offline drafting needs about 24 GB of memory, and this computer has {memoryBytes / (double)(1L << 30):N0} GB.";
        }

        var server = Server(settings, appDirectory);
        return File.Exists(server) ? null : ServerMissing(server);
    }

    private static string Server(AppSettings settings, string? appDirectory) =>
        string.IsNullOrWhiteSpace(settings.LocalServerPath) ? BundledServer(appDirectory) : settings.LocalServerPath;

    private static string ServerMissing(string server) =>
        $"The local model's server is missing ({server}). Reinstall DailyDocket, or set LocalServerPath in settings.json to a llama-server.exe.";
}
