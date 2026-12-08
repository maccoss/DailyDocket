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

    public const string ChooseHint = "Choose a model file from DailyDocket's icon in the notification area: Local model, Choose model file.";

    public static string BundledServer(string? appDirectory = null) =>
        Path.Combine(appDirectory ?? AppContext.BaseDirectory, BundledFolder, "llama-server.exe");

    /// <summary>
    /// Whether the model goes on the GPU when no setting says. ARM64 means the Surface, whose CPU
    /// wrote about 60% faster than its Adreno GPU (December 2026); on x64 the computers that turn it
    /// on have a discrete or capable integrated GPU, which llama.cpp's Vulkan build uses, falling
    /// back to the CPU when it finds none.
    /// </summary>
    public static bool GpuByDefault(Architecture architecture) => architecture != Architecture.Arm64;

    public static LocalModelChoice Resolve(AppSettings settings, string? appDirectory = null, Architecture? architecture = null)
    {
        var model = settings.LocalModelFile;
        if (string.IsNullOrWhiteSpace(model))
        {
            return new LocalModelChoice(null, $"The local model is not set up. {ChooseHint}", true);
        }

        if (!File.Exists(model))
        {
            return new LocalModelChoice(null, $"The local model file is missing ({model}). {ChooseHint}", false);
        }

        var server = string.IsNullOrWhiteSpace(settings.LocalServerPath) ? BundledServer(appDirectory) : settings.LocalServerPath;
        if (!File.Exists(server))
        {
            return new LocalModelChoice(null, $"The local model's server is missing ({server}). Reinstall DailyDocket, or set LocalServerPath in settings.json to a llama-server.exe.", false);
        }

        var onGpu = settings.LocalModelOnGpu ?? GpuByDefault(architecture ?? RuntimeInformation.ProcessArchitecture);
        return new LocalModelChoice(new LlamaServerStart(server, model, onGpu), null, false);
    }
}
