using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace DailyDocket.Core.LocalModel;

/// <summary>A model to download: one file at one revision, so every computer gets the same bytes.</summary>
/// <param name="Name">What the app calls it.</param>
/// <param name="Bytes">Its exact size, which also tells a real answer from a Wi-Fi sign-in page.</param>
/// <param name="Sha256">The checksum the publisher lists for it.</param>
public sealed record ModelFile(string Name, string FileName, Uri Source, long Bytes, string Sha256)
{
    /// <summary>
    /// Google's own Q4_0 file of Gemma 4 26B, the model chosen by reading drafts (design, AI help).
    /// The address names a commit rather than "main", so the file cannot change under the checksum.
    /// </summary>
    public static readonly ModelFile Recommended = new(
        "Gemma 4 26B",
        "gemma-4-26B_q4_0-it.gguf",
        new Uri("https://huggingface.co/google/gemma-4-26B-A4B-it-qat-q4_0-gguf/resolve/d1c082be9cf3c8a514acf63b8761f4b41935842e/gemma-4-26B_q4_0-it.gguf"),
        14_439_363_584,
        "3eca3b8f6d7baf218a7dd6bba5fb59a56ee25fe2d567b6f5f589b4f697eca51d");
}

public enum ModelStage
{
    Downloading,

    /// <summary>The connection dropped; the download goes on by itself.</summary>
    Waiting,

    /// <summary>All of it is here, and its checksum is being worked out.</summary>
    Checking,
}

/// <param name="Replaces">A file is already in place but is not the pinned one, so all of it is fetched again.</param>
public sealed record ModelProgress(ModelStage Stage, long Done, long Total, bool Replaces = false);

/// <summary>
/// Downloads a model file of several GB: resumes after a dropped connection, a pause or a restart,
/// and puts the file in place only once its checksum matches.
/// </summary>
/// <remarks>
/// The bytes collect in <c>name.part</c>. An answer is written to it only when its size or range is
/// the one asked for: a hotel's sign-in page also answers 200, and must not replace gigabytes
/// already downloaded.
/// </remarks>
public sealed class ModelDownloader : IDisposable
{
    /// <summary>Kept free on the disk beyond the model itself, so a download never fills it.</summary>
    public const long SpareBytes = 5_000_000_000;

    /// <summary>Tries in a row that bring nothing before giving up; with the waits, about five minutes.</summary>
    public const int MaxFailures = 8;

    private readonly HttpClient _http;
    private readonly Func<string, long> _freeBytes;
    private readonly Func<int, TimeSpan> _retryDelay;
    private readonly TimeSpan _stall;
    private readonly ILogger? _log;

    public ModelDownloader(ILogger<ModelDownloader>? log = null)
        : this(new SocketsHttpHandler(), FreeBytes, RetryDelay, TimeSpan.FromSeconds(60), log)
    {
    }

    internal ModelDownloader(HttpMessageHandler handler, Func<string, long> freeBytes, Func<int, TimeSpan> retryDelay, TimeSpan stall, ILogger? log = null)
    {
        // No overall timeout: the whole download can take hours. A stalled read has its own.
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _freeBytes = freeBytes;
        _retryDelay = retryDelay;
        _stall = stall;
        _log = log;
    }

    public static string TargetPath(ModelFile file, string folder) => Path.Combine(folder, file.FileName);

    public static string PartPath(ModelFile file, string folder) => TargetPath(file, folder) + ".part";

    /// <summary>
    /// Returns the path of the checked file, downloading whatever of it is missing. Throws
    /// <see cref="InvalidOperationException"/> with a message for the user; canceling keeps the part
    /// already downloaded.
    /// </summary>
    public async Task<string> DownloadAsync(ModelFile file, string folder, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        var target = TargetPath(file, folder);
        var part = PartPath(file, folder);
        try
        {
            Directory.CreateDirectory(folder);

            // Already downloaded, and the local model was turned off since: checked, not fetched again.
            if (File.Exists(target))
            {
                if (Length(target) == file.Bytes && await MatchesAsync(file, target, progress, cancellationToken).ConfigureAwait(false))
                {
                    return target;
                }

                // Left where it is until the new one is checked: it may well work, and offline it is
                // the only one there will be.
                _log?.LogInformation("{File} is not the pinned one; downloading that one to replace it", file.FileName);
                progress = progress is null ? null : new Replacing(progress);
            }

            await FetchAllAsync(file, folder, part, progress, cancellationToken).ConfigureAwait(false);
            if (!await MatchesAsync(file, part, progress, cancellationToken).ConfigureAwait(false))
            {
                File.Delete(part);
                throw new InvalidOperationException($"{file.Name} arrived damaged, so the download was deleted. Try again.");
            }

            File.Move(part, target, overwrite: true);
            _log?.LogInformation("Downloaded and checked {File}", file.FileName);
            return target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"{file.Name} could not be saved in {folder} ({e.Message}). Free some space or check the folder, then try again.", e);
        }
    }

    private async Task FetchAllAsync(ModelFile file, string folder, string part, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        if (Length(part) > file.Bytes)
        {
            File.Delete(part);
        }

        var missing = file.Bytes - Length(part);
        if (missing > 0 && _freeBytes(folder) is var free && free < missing + SpareBytes)
        {
            throw new InvalidOperationException($"{file.Name} needs {Gigabytes(missing + SpareBytes)} free on this disk, and {Gigabytes(free)} is free. Free some space, then try again.");
        }

        var failures = 0;
        while (Length(part) is var before && before < file.Bytes)
        {
            try
            {
                await FetchAsync(file, part, before, progress, cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (InterruptedException e)
            {
                failures = Length(part) > before ? 1 : failures + 1;
                _log?.LogInformation("The model download stopped at {Bytes} bytes: {Reason}", Length(part), e.Message);
                if (failures >= MaxFailures)
                {
                    throw new InvalidOperationException($"The download of {file.Name} stopped ({e.Message}). What has arrived is kept: resume it when the connection is better.", e);
                }

                progress?.Report(new ModelProgress(ModelStage.Waiting, Length(part), file.Bytes));
                await Task.Delay(_retryDelay(failures), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task FetchAsync(ModelFile file, string part, long offset, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, file.Source);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
        }

        // Pushed back after every read, so it fires only when nothing has arrived for a while: a
        // laptop that slept can be left holding a connection that never says it is gone.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(_stall);

        using var response = await ReadingAsync(() => _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException($"{file.Name} is no longer offered at its address ({(int)response.StatusCode}). Update DailyDocket, or download a model yourself and choose it from the tray icon's Local model menu.");
        }

        var range = response.Content.Headers.ContentRange;
        var resumes = response.StatusCode == HttpStatusCode.PartialContent && range?.From == offset && range.Length == file.Bytes;
        var whole = response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == file.Bytes;
        if (!resumes && !whole)
        {
            throw new InterruptedException(response.IsSuccessStatusCode
                ? "something other than the model answered, such as a Wi-Fi sign-in page"
                : $"the server answered {(int)response.StatusCode}");
        }

        var done = resumes ? offset : 0;
        await using var source = await ReadingAsync(() => response.Content.ReadAsStreamAsync(stall.Token), cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(part, resumes ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
        var buffer = new byte[1 << 20];
        var shown = Stopwatch.StartNew();
        progress?.Report(new ModelProgress(ModelStage.Downloading, done, file.Bytes));
        while (true)
        {
            stall.CancelAfter(_stall);
            var read = await ReadingAsync(() => source.ReadAsync(buffer, stall.Token).AsTask(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            done += read;
            if (shown.ElapsedMilliseconds >= 500)
            {
                progress?.Report(new ModelProgress(ModelStage.Downloading, done, file.Bytes));
                shown.Restart();
            }
        }

        if (done < file.Bytes)
        {
            throw new InterruptedException("the connection closed early");
        }
    }

    /// <summary>
    /// Runs one step that reads from the network, turning its failures into
    /// <see cref="InterruptedException"/>. Kept apart from writing, since a full disk is also an
    /// <see cref="IOException"/> and trying that again helps nobody.
    /// </summary>
    private static async Task<T> ReadingAsync<T>(Func<Task<T>> step, CancellationToken cancellationToken)
    {
        try
        {
            return await step().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InterruptedException("nothing arrived for a while");
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new InterruptedException(e.Message);
        }
    }

    private static async Task<bool> MatchesAsync(ModelFile file, string path, IProgress<ModelProgress>? progress, CancellationToken cancellationToken)
    {
        progress?.Report(new ModelProgress(ModelStage.Checking, 0, file.Bytes));
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>5 s, doubling to at most a minute.</summary>
    internal static TimeSpan RetryDelay(int failures) => TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, failures - 1)));

    /// <summary>"14.4 GB", in the decimal gigabytes download pages use.</summary>
    public static string Gigabytes(long bytes) => $"{bytes / 1e9:N1} GB";

    private static long Length(string path) => new FileInfo(path) is { Exists: true } info ? info.Length : 0;

    /// <summary>
    /// The disk's free space, or "plenty" when it cannot be told: DriveInfo refuses a network folder
    /// (\\server\share). A disk that is full after all is reported when writing fails.
    /// </summary>
    internal static long FreeBytes(string folder)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Marks what it passes on as replacing a file already in place.</summary>
    private sealed class Replacing(IProgress<ModelProgress> inner) : IProgress<ModelProgress>
    {
        public void Report(ModelProgress value) => inner.Report(value with { Replaces = true });
    }

    /// <summary>The network let go; what has arrived is good, and trying again may bring the rest.</summary>
    private sealed class InterruptedException(string message) : Exception(message);
}
