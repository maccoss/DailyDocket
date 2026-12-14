using DailyDocket.Core.Drafting;
using DailyDocket.Core.LocalModel;

namespace DailyDocket.Tests.Jobs;

/// <summary>
/// Opt-in: starts a real llama-server (DAILYDOCKET_LOCAL_SERVER, a llama-server.exe) with a real
/// model (DAILYDOCKET_LOCAL_MODEL, a GGUF file), drafts a reply to a synthetic email with the
/// app's prompt, and checks the server is gone once disposed. DAILYDOCKET_LOCAL_GPU=1 uses the GPU.
/// </summary>
public sealed class LocalModelLiveTests(ITestOutputHelper output)
{
    [Fact]
    public async Task The_local_model_drafts_a_reply_and_stops_with_the_app()
    {
        var server = Environment.GetEnvironmentVariable("DAILYDOCKET_LOCAL_SERVER");
        var model = Environment.GetEnvironmentVariable("DAILYDOCKET_LOCAL_MODEL");
        Assert.SkipWhen(string.IsNullOrEmpty(server) || string.IsNullOrEmpty(model), "Set DAILYDOCKET_LOCAL_SERVER and DAILYDOCKET_LOCAL_MODEL.");

        var dir = Directory.CreateTempSubdirectory("dd-llama-");
        try
        {
            var start = new LlamaServerStart(server!, model!, Environment.GetEnvironmentVariable("DAILYDOCKET_LOCAL_GPU") == "1");
            var conversation = """
                From: Sam Ortiz
                Subject: Our Thursday 1:1

                Hi Mike, could we move our 1:1 this Thursday? I could do Friday morning or any time Monday.
                Thanks, Sam
                """;
            var prompt = DraftPlans.Prompt(Fixtures.Fixture.Config(), true, LocalDrafts.Fit(conversation), ["Thanks Pat. Looks good.\n\nMike"], null);
            var stages = new List<string>();
            int pid;
            using (var llama = new LlamaServer(Path.Combine(dir.FullName, "llama-server.log")))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var draft = await llama.CompleteAsync(start, prompt, LocalDrafts.MaxReplyTokens, new SyncProgress(stages.Add), TestContext.Current.CancellationToken);
                output.WriteLine($"First draft in {watch.Elapsed.TotalSeconds:N1} s (including the load):\n{draft}");
                draft.ShouldNotBeNullOrWhiteSpace();
                stages.ShouldBe(["Starting the local model. The first draft takes a little longer...", "The local model is drafting..."]);
                llama.IsRunning.ShouldBeTrue();

                // A second draft reuses the loaded model.
                watch.Restart();
                stages.Clear();
                (await llama.CompleteAsync(start, prompt, LocalDrafts.MaxReplyTokens, new SyncProgress(stages.Add), TestContext.Current.CancellationToken)).ShouldNotBeNullOrWhiteSpace();
                output.WriteLine($"Second draft in {watch.Elapsed.TotalSeconds:N1} s");
                stages.ShouldBe(["The local model is drafting..."]);

                pid = System.Diagnostics.Process.GetProcessesByName("llama-server").Select(p => p.Id).First();
            }

            Should.Throw<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(pid));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    /// <summary>Reports at once on the caller's thread; Progress&lt;T&gt; posts to the thread pool and could arrive late.</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
