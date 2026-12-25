using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DailyDocket.App.ViewModels;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.LocalModel;
using Microsoft.Extensions.Logging.Abstractions;

namespace DailyDocket.Tests.Drafting;

public sealed class ModelDownloaderTests : IDisposable
{
    private static readonly byte[] Content = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7))];

    private static readonly ModelFile File1 = new("Test Model", "test.gguf", new Uri("https://models.example.org/test.gguf"),
        Content.Length, Convert.ToHexString(SHA256.HashData(Content)));

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("dd-model-");

    private string Part => ModelDownloader.PartPath(File1, _dir.FullName);

    private string Target => ModelDownloader.TargetPath(File1, _dir.FullName);

    /// <summary>Answers each request with the next step, the last one from then on, and records the offset asked for.</summary>
    private sealed class FakeServer(params Func<long, HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        public List<long> Offsets { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            Offsets.Add(offset);
            return Task.FromResult(steps[Math.Min(Offsets.Count, steps.Length) - 1](offset));
        }
    }

    /// <summary>Gives its bytes, then fails or hangs the way a dropped connection does.</summary>
    private sealed class DroppingStream(byte[] bytes, bool hang) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0)
            {
                return read;
            }

            if (hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            throw new IOException("the connection was reset");
        }
    }

    private static HttpResponseMessage Serve(long offset) => Answer(offset, new MemoryStream(Content[(int)offset..]));

    private static Func<long, HttpResponseMessage> DropAfter(int bytes, bool hang = false) =>
        offset => Answer(offset, new DroppingStream(Content[(int)offset..((int)offset + bytes)], hang));

    private static HttpResponseMessage Answer(long offset, Stream body)
    {
        var response = new HttpResponseMessage(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(body) };
        response.Content.Headers.ContentLength = Content.Length - offset;
        if (offset > 0)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, Content.Length - 1, Content.Length);
        }

        return response;
    }

    private static HttpResponseMessage SignInPage(long offset) => new(HttpStatusCode.OK) { Content = new StringContent("<html>Welcome to the hotel</html>") };

    private static ModelDownloader Downloader(FakeServer server, long free = long.MaxValue) =>
        new(server, _ => free, _ => TimeSpan.Zero, TimeSpan.FromMilliseconds(300));

    private Task<string> Run(FakeServer server, ModelFile? file = null) => Downloader(server).DownloadAsync(file ?? File1, _dir.FullName, null, CancellationToken.None);

    [Fact]
    public async Task A_download_is_checked_and_put_in_place()
    {
        (await Run(new FakeServer(Serve))).ShouldBe(Target);

        File.ReadAllBytes(Target).ShouldBe(Content);
        File.Exists(Part).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_dropped_or_silent_connection_resumes_where_it_stopped(bool hang)
    {
        var server = new FakeServer(DropAfter(1200, hang), DropAfter(800, hang), Serve);

        await Run(server);

        server.Offsets.ShouldBe([0, 1200, 2000]);
        File.ReadAllBytes(Target).ShouldBe(Content);
    }

    [Fact]
    public async Task A_sign_in_page_never_replaces_what_has_arrived()
    {
        File.WriteAllBytes(Part, Content[..3000]);
        var server = new FakeServer(SignInPage, Serve);

        await Run(server);

        server.Offsets.ShouldBe([3000, 3000]);
        File.ReadAllBytes(Target).ShouldBe(Content);
    }

    [Fact]
    public async Task A_server_that_sends_the_whole_file_again_starts_it_over()
    {
        File.WriteAllBytes(Part, new byte[3000]);

        await Run(new FakeServer(_ => Serve(0)));

        File.ReadAllBytes(Target).ShouldBe(Content);
    }

    [Fact]
    public async Task It_gives_up_after_enough_failures_in_a_row_and_keeps_the_part()
    {
        File.WriteAllBytes(Part, Content[..3000]);
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => Run(server));

        error.Message.ShouldContain("502");
        server.Offsets.Count.ShouldBe(ModelDownloader.MaxFailures);
        new FileInfo(Part).Length.ShouldBe(3000);
    }

    [Fact]
    public async Task A_missing_file_is_not_tried_again()
    {
        var server = new FakeServer(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        (await Should.ThrowAsync<InvalidOperationException>(() => Run(server))).Message.ShouldContain("no longer offered");

        server.Offsets.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_damaged_download_is_deleted_and_never_put_in_place()
    {
        var error = await Should.ThrowAsync<InvalidOperationException>(() => Run(new FakeServer(Serve), File1 with { Sha256 = new string('0', 64) }));

        error.Message.ShouldContain("damaged");
        File.Exists(Part).ShouldBeFalse();
        File.Exists(Target).ShouldBeFalse();
    }

    [Fact]
    public async Task A_full_disk_is_said_before_anything_is_fetched()
    {
        var server = new FakeServer(Serve);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            Downloader(server, free: 1_000_000_000).DownloadAsync(File1, _dir.FullName, null, CancellationToken.None));

        error.Message.ShouldContain("needs 5.0 GB free");
        error.Message.ShouldContain("1.0 GB is free");
        server.Offsets.ShouldBeEmpty();
    }

    [Fact]
    public async Task Pausing_keeps_the_part_for_next_time()
    {
        using var pause = new CancellationTokenSource();
        var server = new FakeServer(offset =>
        {
            pause.CancelAfter(50);
            return DropAfter(1200, hang: true)(offset);
        }, Serve);

        // A long stall limit, so it is the pause that ends the read and not the silence.
        var downloader = new ModelDownloader(server, _ => long.MaxValue, _ => TimeSpan.Zero, TimeSpan.FromMinutes(1));
        await Should.ThrowAsync<OperationCanceledException>(() => downloader.DownloadAsync(File1, _dir.FullName, null, pause.Token));
        new FileInfo(Part).Length.ShouldBe(1200);

        await downloader.DownloadAsync(File1, _dir.FullName, null, CancellationToken.None);
        server.Offsets.ShouldBe([0, 1200]);
    }

    [Fact]
    public async Task A_model_already_here_is_checked_and_not_fetched()
    {
        File.WriteAllBytes(Target, Content);
        var server = new FakeServer(Serve);

        (await Run(server)).ShouldBe(Target);

        server.Offsets.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_file_in_its_place_stays_until_the_new_one_is_checked()
    {
        var other = new byte[Content.Length];
        File.WriteAllBytes(Target, other);

        // Offline: nothing arrives, and the file that was there is still there.
        await Should.ThrowAsync<InvalidOperationException>(() => Run(new FakeServer(_ => throw new HttpRequestException("offline"))));
        File.ReadAllBytes(Target).ShouldBe(other);

        var reports = new Reports();
        await Downloader(new FakeServer(Serve)).DownloadAsync(File1, _dir.FullName, reports, CancellationToken.None);
        File.ReadAllBytes(Target).ShouldBe(Content);
        reports.Seen.Where(p => p.Stage == ModelStage.Downloading).ShouldAllBe(p => p.Replaces);
    }

    private sealed class Reports : IProgress<ModelProgress>
    {
        public List<ModelProgress> Seen { get; } = [];

        public void Report(ModelProgress value) => Seen.Add(value);
    }

    [Fact]
    public void Free_space_on_a_network_folder_is_unknown_and_does_not_stop_it()
    {
        ModelDownloader.FreeBytes(@"\\server\share\DailyDocket").ShouldBe(long.MaxValue);
        ModelDownloader.FreeBytes(_dir.FullName).ShouldBeInRange(1, long.MaxValue - 1);
    }

    [Theory]
    [InlineData(0, Architecture.X64, false)]                 // integrated graphics
    [InlineData(4_294_967_296, Architecture.X64, false)]     // GTX 1650
    [InlineData(17_171_480_576, Architecture.X64, true)]     // RTX 4060 Ti, 16 GB
    [InlineData(17_171_480_576, Architecture.Arm64, false)]
    public void The_GPU_is_used_only_when_it_holds_the_whole_model(long graphics, Architecture architecture, bool expected) =>
        LocalModelSetup.GpuFits(ModelFile.Recommended.Bytes, graphics, architecture).ShouldBe(expected);

    [Fact]
    public void Waits_grow_to_a_minute()
    {
        ModelDownloader.RetryDelay(1).ShouldBe(TimeSpan.FromSeconds(5));
        ModelDownloader.RetryDelay(3).ShouldBe(TimeSpan.FromSeconds(20));
        ModelDownloader.RetryDelay(ModelDownloader.MaxFailures).ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public void The_recommended_model_is_pinned_to_a_commit_and_a_checksum()
    {
        var model = ModelFile.Recommended;

        model.Source.Scheme.ShouldBe("https");
        model.Source.AbsolutePath.ShouldMatch("/resolve/[0-9a-f]{40}/");
        model.Source.AbsolutePath.ShouldEndWith("/" + model.FileName);
        model.Sha256.ShouldMatch("^[0-9a-f]{64}$");
    }

    [Fact]
    public void A_computer_that_cannot_run_the_model_is_told_before_the_download()
    {
        var server = Path.Combine(_dir.FullName, "llama-server.exe");
        var settings = new AppSettings { LocalServerPath = server };

        LocalModelSetup.ProblemBeforeDownload(settings, 16L << 30).ShouldNotBeNull().ShouldContain("this computer has 16 GB");
        LocalModelSetup.ProblemBeforeDownload(settings, 64L << 30).ShouldNotBeNull().ShouldContain(server);

        File.WriteAllText(server, "");
        LocalModelSetup.ProblemBeforeDownload(settings, 64L << 30).ShouldBeNull();
    }

    private OfflineDraftingViewModel ViewModel(AppSettings settings, SettingsStore store, FakeServer server, long graphics = 0) =>
        new(settings, store, Downloader(server), new AppPaths(_dir.FullName), NullLogger<OfflineDraftingViewModel>.Instance, File1, () => 64L << 30, () => graphics);

    [Fact]
    public async Task One_press_downloads_the_model_and_turns_it_on()
    {
        var llama = Path.Combine(_dir.FullName, "llama-server.exe");
        File.WriteAllText(llama, "");
        var settings = new AppSettings { LocalServerPath = llama };
        var store = new SettingsStore(Path.Combine(_dir.FullName, "settings.json"));
        var viewModel = ViewModel(settings, store, new FakeServer(Serve));
        var changed = 0;
        viewModel.Changed += () => changed++;
        viewModel.ButtonLabel.ShouldBe("Set up offline drafting");

        await viewModel.SetUpCommand.ExecuteAsync(null);

        var path = Path.Combine(_dir.FullName, "models", File1.FileName);
        store.Load().LocalModelFile.ShouldBe(path);
        LocalModelSetup.Resolve(settings).Start!.OnGpu.ShouldBeFalse();
        store.Load().LocalModelOnGpu.ShouldBe(false);
        changed.ShouldBe(1);
        viewModel.CanSetUp.ShouldBeFalse();
        viewModel.Note.ShouldBe("Offline drafting is ready.");

        // Turned off from the tray menu, the file stays, and one press turns it on again.
        settings.LocalModelFile = null;
        viewModel.Refresh();
        viewModel.ButtonLabel.ShouldBe("Turn on offline drafting");
    }

    [Fact]
    public async Task A_press_that_cannot_work_says_why_and_offers_to_resume()
    {
        var llama = Path.Combine(_dir.FullName, "llama-server.exe");
        File.WriteAllText(llama, "");
        var settings = new AppSettings { LocalServerPath = llama };
        var store = new SettingsStore(Path.Combine(_dir.FullName, "settings.json"));
        var viewModel = ViewModel(settings, store, new FakeServer(DropAfter(1200), _ => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var ended = new List<string>();
        viewModel.Ended += ended.Add;

        await viewModel.SetUpCommand.ExecuteAsync(null);

        settings.LocalModelFile.ShouldBeNull();
        viewModel.Note.ShouldContain("What has arrived is kept");
        ended.ShouldBe([viewModel.Note]);
        viewModel.CanSetUp.ShouldBeTrue();
        viewModel.ButtonLabel.ShouldBe("Resume the download");

        // Opening Setup or the tray menu reads the state again; the reason stays until dismissed.
        viewModel.Refresh();
        viewModel.Detail.ShouldBe(viewModel.Note);

        viewModel.PauseOrDismissCommand.Execute(null);
        viewModel.Note.ShouldBe("");
        viewModel.Detail.ShouldContain("has arrived");
    }

    [Fact]
    public async Task An_unexpected_error_never_leaves_it_saying_Downloading()
    {
        var llama = Path.Combine(_dir.FullName, "llama-server.exe");
        File.WriteAllText(llama, "");
        var store = new SettingsStore(Path.Combine(_dir.FullName, "settings.json"));
        var viewModel = ViewModel(new AppSettings { LocalServerPath = llama }, store, new FakeServer(_ => throw new NotSupportedException("a surprise")));

        await viewModel.SetUpCommand.ExecuteAsync(null);

        viewModel.IsBusy.ShouldBeFalse();
        viewModel.Note.ShouldContain("a surprise");
        viewModel.NoteButton.ShouldBe("OK");
    }

    [Fact]
    public async Task A_device_chosen_in_the_tray_menu_stands()
    {
        var llama = Path.Combine(_dir.FullName, "llama-server.exe");
        File.WriteAllText(llama, "");
        var settings = new AppSettings { LocalServerPath = llama, LocalModelOnGpu = true };
        var viewModel = ViewModel(settings, new SettingsStore(Path.Combine(_dir.FullName, "settings.json")), new FakeServer(Serve));

        await viewModel.SetUpCommand.ExecuteAsync(null);

        settings.LocalModelFile.ShouldNotBeNull();
        settings.LocalModelOnGpu.ShouldBe(true);
    }

    [Fact]
    public void Another_version_of_the_model_is_said_to_be_replaced()
    {
        var models = Directory.CreateDirectory(Path.Combine(_dir.FullName, "models")).FullName;
        File.WriteAllText(Path.Combine(models, File1.FileName), "another");
        var viewModel = ViewModel(new AppSettings(), new SettingsStore(Path.Combine(_dir.FullName, "settings.json")), new FakeServer(Serve));

        viewModel.ButtonLabel.ShouldBe("Set up offline drafting");
        viewModel.Detail.ShouldContain("replaces it");
    }

    [Fact]
    public void Progress_reads_in_gigabytes()
    {
        OfflineDraftingViewModel.Describe(new ModelProgress(ModelStage.Downloading, 3_200_000_000, 14_439_363_584))
            .ShouldBe("Downloading the offline model: 3.2 GB of 14.4 GB (22%)");
        OfflineDraftingViewModel.Describe(new ModelProgress(ModelStage.Waiting, 3_200_000_000, 14_439_363_584))
            .ShouldBe("Waiting for the connection to download the offline model (3.2 GB of 14.4 GB)");
        OfflineDraftingViewModel.Describe(new ModelProgress(ModelStage.Downloading, 0, 14_439_363_584, Replaces: true))
            .ShouldStartWith("Replacing the offline model, whose file has changed: 0.0 GB");
    }

    /// <summary>
    /// The real server, opt-in: <c>DAILYDOCKET_LIVE_DOWNLOAD=1</c> fetches a few MB of the real model
    /// (never all of it), pauses, and resumes, which the fake server can only imitate.
    /// </summary>
    [Fact]
    public async Task The_real_download_starts_pauses_and_resumes()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("DAILYDOCKET_LIVE_DOWNLOAD") == "1", "Set DAILYDOCKET_LIVE_DOWNLOAD=1 to fetch a few MB from Hugging Face.");
        using var downloader = new ModelDownloader();
        var part = ModelDownloader.PartPath(ModelFile.Recommended, _dir.FullName);
        long before = 0;
        for (var round = 0; round < 2; round++)
        {
            using var pause = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var watching = Task.Run(async () =>
            {
                while (!(File.Exists(part) && new FileInfo(part).Length > before + 3_000_000) && !pause.IsCancellationRequested)
                {
                    await Task.Delay(20);
                }

                await pause.CancelAsync();
            });
            await Should.ThrowAsync<OperationCanceledException>(() => downloader.DownloadAsync(ModelFile.Recommended, _dir.FullName, null, pause.Token));
            await watching;
            var now = new FileInfo(part).Length;
            now.ShouldBeGreaterThan(before);
            before = now;
        }

        using var start = File.OpenRead(part);
        var magic = new byte[4];
        start.ReadExactly(magic);
        magic.ShouldBe("GGUF"u8.ToArray());
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
