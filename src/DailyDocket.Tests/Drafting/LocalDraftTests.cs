using System.Runtime.InteropServices;
using DailyDocket.App.Services;
using DailyDocket.App.ViewModels;
using DailyDocket.Core.Drafting;
using DailyDocket.Core.Infrastructure;
using DailyDocket.Core.LocalModel;

namespace DailyDocket.Tests.Drafting;

public sealed class LocalDraftTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("dd-local-");

    private static readonly LocalModelChoice Ready = new(new LlamaServerStart("server.exe", "model.gguf", false), null, false);
    private static readonly LocalModelChoice Off = new(null, "The local model is not set up.", true);
    private static readonly LocalModelChoice Broken = new(null, "The local model file is missing.", false);

    [Fact]
    public void Online_and_under_the_limit_Claude_writes_the_draft_even_with_a_local_model()
    {
        DraftRouting.Choose(false, true, null, Ready).ShouldBe(new DraftRoute(DraftWriter.Claude, null));
    }

    [Fact]
    public void Offline_the_local_model_stands_in_and_says_why()
    {
        DraftRouting.Choose(false, false, null, Ready).ShouldBe(new DraftRoute(DraftWriter.Local, DraftRouting.Offline));
    }

    [Fact]
    public void Over_the_limit_the_local_model_stands_in_and_says_why()
    {
        DraftRouting.Choose(false, true, "Claude is paused until 3:00 PM.", Ready).ShouldBe(new DraftRoute(DraftWriter.Local, DraftRouting.OverLimit));
    }

    [Fact]
    public void Draft_locally_uses_the_local_model_even_when_Claude_could_help()
    {
        DraftRouting.Choose(true, true, null, Ready).ShouldBe(new DraftRoute(DraftWriter.Local, null));
    }

    [Fact]
    public void Draft_locally_without_a_usable_model_says_what_is_wrong()
    {
        Should.Throw<InvalidOperationException>(() => DraftRouting.Choose(true, true, null, Broken)).Message.ShouldBe(Broken.Problem);
    }

    [Fact]
    public void Offline_with_the_local_model_off_says_what_it_said_before()
    {
        var message = Should.Throw<InvalidOperationException>(() => DraftRouting.Choose(false, false, null, Off)).Message;

        message.ShouldBe("Drafting with Claude needs a connection. Write the reply yourself, or try again when you are online.");
    }

    [Fact]
    public void Over_the_limit_with_a_broken_local_model_says_both()
    {
        var message = Should.Throw<InvalidOperationException>(() => DraftRouting.Choose(false, true, "Claude is paused until 3:00 PM.", Broken)).Message;

        message.ShouldStartWith("Claude is paused until 3:00 PM.");
        message.ShouldContain(Broken.Problem!);
    }

    [Fact]
    public void A_short_conversation_is_given_whole()
    {
        LocalDrafts.Fit("From: Sam\nHi Mike").ShouldBe("From: Sam\nHi Mike");
    }

    [Fact]
    public void A_long_conversation_keeps_its_newest_part_from_a_line_start_and_says_so()
    {
        var conversation = string.Join("\n", Enumerable.Range(1, 200).Select(i => $"Line {i:000} of an old thread."));

        var fitted = LocalDrafts.Fit(conversation, 300);

        fitted.ShouldStartWith(LocalDrafts.CutNote + "\n\nLine ");
        fitted.ShouldEndWith("Line 200 of an old thread.");
        (fitted.Length - LocalDrafts.CutNote.Length - 2).ShouldBeLessThanOrEqualTo(300);
    }

    [Fact]
    public void Claude_and_the_local_model_get_the_same_prompt()
    {
        var config = Fixtures.Fixture.Config();
        var plan = DraftPlans.Draft(config, true, "From: Sam\nCan we move Thursday?", ["Thanks, Mike"], "yes", "sonnet");

        plan.Prompt.ShouldBe(DraftPlans.Prompt(config, true, "From: Sam\nCan we move Thursday?", ["Thanks, Mike"], "yes"));
    }

    [Fact]
    public void The_CPU_runs_the_model_with_no_GPU_device_and_thinking_off()
    {
        var args = LlamaServer.Arguments(new LlamaServerStart("s.exe", @"C:\models\a model.gguf", false), 8123, "key", "log.txt");

        args.ShouldContain(@"C:\models\a model.gguf");
        string.Join(' ', args).ShouldContain("--host 127.0.0.1 --port 8123 --api-key key");
        string.Join(' ', args).ShouldContain("-rea off");
        string.Join(' ', args).ShouldEndWith("-dev none -ngl 0");
    }

    [Fact]
    public void The_GPU_leaves_the_device_to_llama_cpp()
    {
        var args = LlamaServer.Arguments(new LlamaServerStart("s.exe", "m.gguf", true), 8123, "key", "log.txt");

        args.ShouldNotContain("-dev");
        args.ShouldNotContain("-ngl");
    }

    [Fact]
    public void With_no_model_file_the_local_model_is_off()
    {
        var choice = LocalModelSetup.Resolve(new AppSettings());

        choice.IsOff.ShouldBeTrue();
        choice.IsReady.ShouldBeFalse();
    }

    [Fact]
    public void A_missing_model_file_or_server_is_named()
    {
        var model = Path.Combine(_dir.FullName, "model.gguf");
        LocalModelSetup.Resolve(new AppSettings { LocalModelFile = model }).Problem.ShouldNotBeNull().ShouldContain(model);
        LocalModelSetup.Resolve(new AppSettings { LocalModelFile = model }).Problem!.ShouldContain("Choose model file");

        File.WriteAllText(model, "");
        var choice = LocalModelSetup.Resolve(new AppSettings { LocalModelFile = model }, _dir.FullName);
        choice.IsOff.ShouldBeFalse();
        choice.Problem.ShouldNotBeNull().ShouldContain(LocalModelSetup.BundledServer(_dir.FullName));
    }

    [Fact]
    public void The_bundled_server_is_used_and_ARM64_defaults_to_the_CPU()
    {
        var model = Path.Combine(_dir.FullName, "model.gguf");
        File.WriteAllText(model, "");
        Directory.CreateDirectory(Path.Combine(_dir.FullName, LocalModelSetup.BundledFolder));
        File.WriteAllText(LocalModelSetup.BundledServer(_dir.FullName), "");
        var settings = new AppSettings { LocalModelFile = model };

        LocalModelSetup.Resolve(settings, _dir.FullName, Architecture.Arm64).Start.ShouldBe(new LlamaServerStart(LocalModelSetup.BundledServer(_dir.FullName), model, false));
        LocalModelSetup.Resolve(settings, _dir.FullName, Architecture.X64).Start!.OnGpu.ShouldBeTrue();

        settings.LocalModelOnGpu = true;
        LocalModelSetup.Resolve(settings, _dir.FullName, Architecture.Arm64).Start!.OnGpu.ShouldBeTrue();
    }

    [Fact]
    public void The_note_says_who_wrote_the_draft_and_why_the_local_model()
    {
        ComposeViewModel.DraftNote(new Draft("Hi", null, new DraftRoute(DraftWriter.Claude, null)))
            .ShouldBe("Claude's draft is in the box. Read and edit it before sending.");
        ComposeViewModel.DraftNote(new Draft("Hi", "Letters", new DraftRoute(DraftWriter.Local, DraftRouting.Offline)))
            .ShouldBe("The local model's draft (you are offline), following your guide \"Letters\", is in the box. Read and edit it before sending.");
    }

    public void Dispose() => _dir.Delete(recursive: true);
}
