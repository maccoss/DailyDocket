using System.Globalization;
using DailyDocket.Core.Processes;
using DailyDocket.Core.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DailyDocket.Core.Sync;

/// <summary>How a sync of the data repository ended.</summary>
/// <param name="SetAside">A local branch holding this machine's version when it could not be replayed on top of the others'.</param>
public sealed record DataSyncResult(bool Ok, bool Offline, bool Changed, string? SetAside, string? Problem);

/// <summary>
/// Keeps the data repository (to-dos, Handled marks, config) in step across machines.
/// </summary>
/// <remarks>
/// <para>
/// LabOps' rule, kept small: commit to main, rebase onto the remote before pushing, never merge
/// and never force-push. Git works offline, so a change is committed at once and pushed whenever
/// the network allows; nothing typed is ever lost to a failed sync.
/// </para>
/// <para>
/// Files are one per item, so two machines conflict only when both changed the same task or
/// Handled mark before syncing. Those are merged field by field during the rebase
/// (<see cref="RepositoryMerge"/>), and files the app writes on its own (verdicts, briefs, the
/// lease) take the remote's copy (<see cref="ResolveConflictsAsync"/>). A file neither rule can
/// settle (the hand-edited config, a task that cannot be read) takes the remote's copy too, and
/// this machine's version is kept on a local set-aside/... branch, with the window saying so.
/// </para>
/// </remarks>
public sealed class DataSync
{
    private readonly GitClient _git;
    private readonly string _machine;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DataSync(IProcessRunner runner, ToolLocator tools, string repositoryPath, string machine, ILogger<DataSync>? log = null)
    {
        // Without a trailing separator: the clone and set-aside folders are named by appending to
        // this path, and a path ending in a backslash would put them inside the folder (code review, November 2026).
        repositoryPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        _git = new GitClient(runner, tools) { RepositoryPath = repositoryPath };
        _machine = machine;
        _log = log ?? (ILogger)NullLogger.Instance;
        RepositoryPath = repositoryPath;
    }

    public string RepositoryPath { get; }

    public bool IsCloned => Directory.Exists(Path.Combine(RepositoryPath, ".git"));

    /// <summary>Clones <paramref name="url"/> into the repository folder if it is not there yet.</summary>
    /// <remarks>
    /// Under the gate, so a second caller (Setup's Download while the startup clone is still
    /// running) waits and then finds the clone, instead of deleting the first one's folder
    /// (code review, November 2026).
    /// </remarks>
    public async Task<string?> EnsureClonedAsync(string url, CancellationToken cancellationToken = default)
    {
        if (IsCloned)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return IsCloned ? null : await CloneAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file held open (antivirus scanning the new clone, an indexer) must come back as a
            // problem to show, not end the caller's task without a word.
            _log.LogWarning(e, "The data repository could not be put in place");
            return $"DailyDocket could not put your data repository in {RepositoryPath}: {e.Message} Close anything using that folder, then press Refresh.";
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string?> CloneAsync(string url, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(RepositoryPath)!;
        Directory.CreateDirectory(parent);

        // Files here without a clone are the app's own, written while there was none (a to-do, a
        // verdict or a brief after the repository was changed). Moved aside, never deleted, so the
        // clone can go in; refusing left the folder blocked for good (code review, November 2026).
        if (Directory.Exists(RepositoryPath) && Directory.EnumerateFileSystemEntries(RepositoryPath).Any())
        {
            var loose = $"{RepositoryPath}.before-clone-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            Directory.Move(RepositoryPath, loose);
            _log.LogInformation("Moved files written before the clone to {Folder}", loose);
        }

        // Cloned beside the folder and moved into place only once complete: a clone cut off partway
        // (the app closed, the computer slept) left a .git folder with no commits, which IsCloned
        // took for a finished clone, and every sync after it failed (November 2026).
        var partial = RepositoryPath + ".cloning";
        DeleteFolder(partial);
        var result = await new GitClientAt(_git, parent).RunAsync(["clone", url, partial], cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            DeleteFolder(partial);
            return $"DailyDocket could not clone {url}: {FirstLine(result.ErrorText)} Open Setup and complete the GitHub step.";
        }

        if (Directory.Exists(RepositoryPath))
        {
            Directory.Delete(RepositoryPath);
        }

        Directory.Move(partial, RepositoryPath);
        await _git.RunAsync(["config", "pull.rebase", "true"], cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>Deletes a folder git wrote, including its read-only object files.</summary>
    private static void DeleteFolder(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(path, recursive: true);
    }

    /// <summary>The address the clone came from, or null when there is no clone or no origin.</summary>
    public async Task<string?> OriginAsync(CancellationToken cancellationToken = default)
    {
        if (!IsCloned)
        {
            return null;
        }

        var result = await _git.RunAsync(["remote", "get-url", "origin"], cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    /// <summary>
    /// Moves the clone aside, to <c>{folder}.previous-{time}</c>, so a different data repository can
    /// be cloned in its place. Returns why it could not, or null when it did.
    /// </summary>
    /// <remarks>
    /// Only when everything in it is on GitHub: a change still on this computer would be left in a
    /// folder nobody looks at. The folder is renamed, not deleted, so nothing is lost either way.
    /// </remarks>
    public async Task<string?> SetAsideAsync(CancellationToken cancellationToken = default)
    {
        if (!IsCloned)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Commits on no remote branch at all: unlike origin/main..HEAD, this still counts them
            // when origin/main does not exist yet (an empty repository never pushed to). With no
            // commits at all, HEAD does not resolve and there is nothing to lose.
            var status = await _git.RunAsync(["status", "--porcelain"], cancellationToken).ConfigureAwait(false);
            var hasCommits = (await _git.RunAsync(["rev-parse", "--verify", "--quiet", "HEAD"], cancellationToken).ConfigureAwait(false)).Succeeded;
            var unsent = await _git.RunAsync(["rev-list", "--count", "HEAD", "--not", "--remotes"], cancellationToken).ConfigureAwait(false);
            if (!status.Succeeded || status.StandardOutput.Trim().Length > 0
                || (hasCommits && (!unsent.Succeeded || unsent.StandardOutput.Trim() != "0")))
            {
                return "The current data repository has changes that are not on GitHub yet. Press Refresh while online so they are sent, then change the repository.";
            }

            var target = $"{RepositoryPath}.previous-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            try
            {
                Directory.Move(RepositoryPath, target);
            }
            catch (IOException e)
            {
                return $"The current data repository could not be moved aside ({e.Message}). Close anything that has a file in {RepositoryPath} open, then try again.";
            }

            _log.LogInformation("Moved the data repository aside to {Folder}", target);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Commits whatever changed, then rebases onto the remote and pushes.</summary>
    public async Task<DataSyncResult> SyncAsync(string summary, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsCloned)
            {
                return new DataSyncResult(false, false, false, null, "The data repository is not set up yet.");
            }

            if (_git.RebaseInProgress())
            {
                await _git.RunAsync(["rebase", "--abort"], cancellationToken).ConfigureAwait(false);
            }

            var committed = await CommitAsync(summary, cancellationToken).ConfigureAwait(false);

            var fetch = await _git.RunAsync(["fetch", "origin"], cancellationToken).ConfigureAwait(false);
            if (!fetch.Succeeded)
            {
                // Offline is normal: the commit waits for the next sync.
                _log.LogInformation("Data sync could not reach GitHub; changes stay committed locally");
                return new DataSyncResult(true, true, committed, null, null);
            }

            var before = (await _git.RunAsync(["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false)).StandardOutput.Trim();
            string? setAside = null;

            // A brand-new remote has no main yet: the first push creates it.
            var remoteHasMain = (await _git.RunAsync(["rev-parse", "--verify", "--quiet", "origin/main"], cancellationToken).ConfigureAwait(false)).Succeeded;
            var rebased = !remoteHasMain
                || (await _git.RunAsync(["rebase", "origin/main"], cancellationToken).ConfigureAwait(false)).Succeeded;
            if (!rebased)
            {
                (rebased, setAside) = await ResolveConflictsAsync(before, cancellationToken).ConfigureAwait(false);
            }

            if (!rebased)
            {
                await _git.RunAsync(["rebase", "--abort"], cancellationToken).ConfigureAwait(false);

                // After the abort main is still this machine's version, so a failure here loses
                // nothing: the sync stops with a problem and the next one tries again.
                setAside = await TrySetAsideAsync(null, cancellationToken).ConfigureAwait(false)
                    ?? throw new GitException("This computer's version could not be kept on a set-aside branch, so nothing was changed.");
                var kept = await KeepNonConflictingAsync(setAside, cancellationToken).ConfigureAwait(false);
                _log.LogWarning("Data sync conflict; this machine's version of the conflicting files kept on {Branch}, {Kept} other changes replayed", setAside, kept);
            }

            var push = await _git.RunAsync(["push", "origin", "HEAD:main"], cancellationToken).ConfigureAwait(false);
            if (!push.Succeeded)
            {
                return new DataSyncResult(false, false, true, setAside, $"Your to-do changes are saved on this computer but could not be sent to GitHub: {FirstLine(push.ErrorText)}");
            }

            var after = (await _git.RequireAsync(["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false)).Trim();
            return new DataSyncResult(true, false, committed || before != after, setAside, null);
        }
        catch (GitException e)
        {
            return new DataSyncResult(false, false, false, null, $"Syncing the to-do list failed: {FirstLine(e.Message)}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Folders the app writes on its own (shared verdicts, meeting briefs, the nightly lease, the
    /// need-reply label's records). Two machines often write the same file within one sync (both
    /// triage the same new email), and the files mostly differ (each names its machine and time), so
    /// these conflict routinely. A label record names only its label, so two machines labeling the
    /// same thread agree; it is here for the rarer case of one removing it while another relabels.
    /// </summary>
    internal static readonly string[] SharedFolders = ["verdicts/", "briefs/", "state/", "labels/"];

    /// <summary>
    /// While a rebase is stopped on conflicts, settles every conflicting file and carries on, as
    /// often as the rebase stops: files in <see cref="SharedFolders"/> take the remote's copy,
    /// to-dos and Handled marks are merged (<see cref="RepositoryMerge"/>), and any other file (the
    /// hand-edited config, a task that cannot be read) also takes the remote's copy, once this
    /// machine's version, as it was before the rebase (<paramref name="before"/>), is safe on a
    /// set-aside branch (returned as SetAside). Resolved is false, with the rebase still stopped
    /// for the caller to abort, when the rebase failed without stopping on a conflict, never
    /// finished, or the set-aside branch could not be made.
    /// </summary>
    /// <remarks>
    /// <para>The remote's copy is the one already pushed, so taking it matches "the first judgment
    /// stands" for verdicts, keeps the brief other machines already show, and makes the machine
    /// that lost a race for the lease see the winner's claim. Showing these as to-do conflicts
    /// would put a banner up for something Mike cannot and need not decide.</para>
    /// <para>Each file is settled on its own: when one unmergeable file aborted the whole rebase,
    /// a task changed on both sides in the same sync was set aside too instead of merged (code
    /// review, December 2026).</para>
    /// <para>The branch is made before the first file takes the remote's copy, not after the
    /// rebase: a branch that failed afterward left this machine's edit only in git's reflog, with
    /// nothing in the next sync to bring it back (code review, December 2026).</para>
    /// </remarks>
    private async Task<(bool Resolved, string? SetAside)> ResolveConflictsAsync(string before, CancellationToken cancellationToken)
    {
        if (!_git.RebaseInProgress())
        {
            return (false, null); // the rebase failed without stopping on a conflict: nothing to resolve
        }

        string? setAside = null;

        // A rebase stops at most once per replayed commit; the cap only guards against a loop.
        for (var round = 0; round < 200 && _git.RebaseInProgress(); round++)
        {
            var conflicted = (await _git.RequireAsync(["diff", "--name-only", "-z", "--diff-filter=U"], cancellationToken).ConfigureAwait(false))
                .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (conflicted.Count == 0)
            {
                return (false, setAside); // stopped for some other reason: not ours to settle
            }

            int merged = 0, shared = 0, kept = 0;
            foreach (var file in conflicted)
            {
                if (!IsShared(file) && RepositoryMerge.CanMerge(file) && await MergeAsync(file, cancellationToken).ConfigureAwait(false))
                {
                    merged++;
                    continue;
                }

                if (!IsShared(file) && setAside is null)
                {
                    setAside = await TrySetAsideAsync(before, cancellationToken).ConfigureAwait(false);
                    if (setAside is null)
                    {
                        return (false, null);
                    }

                    _log.LogWarning("Data sync conflict; this machine's version kept on {Branch}", setAside);
                }

                await TakeRemoteAsync(file, cancellationToken).ConfigureAwait(false);
                if (IsShared(file))
                {
                    shared++;
                }
                else
                {
                    kept++;
                }
            }

            if (merged > 0)
            {
                _log.LogInformation("Data sync: merged {Count} to-dos or Handled marks changed on both computers", merged);
            }

            if (shared > 0)
            {
                _log.LogInformation("Data sync: took the other computer's copy of {Count} shared files changed on both", shared);
            }

            if (kept > 0)
            {
                _log.LogWarning("Data sync: {Count} files changed on both computers could not be merged; the other computer's copy is used", kept);
            }

            // A commit whose every change lost to the remote is empty now, and git refuses to
            // continue with an empty commit: skip it instead.
            var nothingLeft = (await _git.RunAsync(["diff", "--cached", "--quiet"], cancellationToken).ConfigureAwait(false)).Succeeded;
            var next = await _git.RunAsync(nothingLeft ? ["rebase", "--skip"] : ["rebase", "--continue"], cancellationToken).ConfigureAwait(false);
            if (next.Succeeded && !_git.RebaseInProgress())
            {
                return (true, setAside);
            }
        }

        return (!_git.RebaseInProgress(), setAside);
    }

    /// <summary>
    /// Writes the merge of a to-do or Handled mark from git's three stages. False, with nothing
    /// written, when <see cref="RepositoryMerge"/> cannot read it.
    /// </summary>
    private async Task<bool> MergeAsync(string file, CancellationToken cancellationToken)
    {
        // During a rebase stage 2 ("ours") is the branch being rebased onto, the remote, and stage
        // 3 the commit from this machine being replayed. A missing stage is a deletion.
        var result = RepositoryMerge.Merge(
            file,
            await StageAsync(1, file, cancellationToken).ConfigureAwait(false),
            await StageAsync(2, file, cancellationToken).ConfigureAwait(false),
            await StageAsync(3, file, cancellationToken).ConfigureAwait(false));
        if (result is null)
        {
            return false;
        }

        if (result.Text is { } text)
        {
            var path = Path.Combine(RepositoryPath, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, text.Replace("\r\n", "\n", StringComparison.Ordinal), new System.Text.UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            await _git.RequireAsync(["add", "--", file], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _git.RequireAsync(["rm", "-q", "-f", "--ignore-unmatch", "--", file], cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Resolves a conflicted file to the remote's copy, or its deletion.</summary>
    private async Task TakeRemoteAsync(string file, CancellationToken cancellationToken)
    {
        // During a rebase "ours" is the branch being rebased onto: the remote.
        var taken = await _git.RunAsync(["checkout", "--ours", "--", file], cancellationToken).ConfigureAwait(false);
        if (taken.Succeeded)
        {
            await _git.RequireAsync(["add", "--", file], cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // The remote deleted it (an old brief cleaned up, say): the deletion stands.
            await _git.RequireAsync(["rm", "-q", "-f", "--ignore-unmatch", "--", file], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Makes a set-aside branch at <paramref name="at"/> (HEAD when null), with a name no branch
    /// has yet: two conflicts in one second would otherwise ask for the same name. Null when git
    /// would not make it.
    /// </summary>
    private async Task<string?> TrySetAsideAsync(string? at, CancellationToken cancellationToken)
    {
        var name = $"set-aside/{_machine}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
        for (var n = 1; n <= 20; n++)
        {
            var candidate = n == 1 ? name : $"{name}-{n}";
            if ((await _git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{candidate}"], cancellationToken).ConfigureAwait(false)).Succeeded)
            {
                continue;
            }

            var made = await _git.RunAsync(at is null ? ["branch", candidate] : ["branch", candidate, at], cancellationToken).ConfigureAwait(false);
            return made.Succeeded ? candidate : null;
        }

        return null;
    }

    /// <summary>One stage of a conflicted file during a rebase, or null when that side has none.</summary>
    private async Task<string?> StageAsync(int stage, string file, CancellationToken cancellationToken)
    {
        var shown = await _git.RunAsync(["show", $":{stage}:{file}"], cancellationToken).ConfigureAwait(false);
        return shown.Succeeded ? shown.StandardOutput : null;
    }

    internal static bool IsShared(string path)
    {
        var p = path.Replace('\\', '/');
        return SharedFolders.Any(f => p.StartsWith(f, StringComparison.Ordinal));
    }

    /// <summary>
    /// After a conflict: main takes the remote's version, then every file this machine changed that
    /// the remote did not touch is put back, so only the files changed on both sides are set aside.
    /// Taking the remote wholesale would drop unrelated tasks added here offline from the list.
    /// </summary>
    private async Task<int> KeepNonConflictingAsync(string setAside, CancellationToken cancellationToken)
    {
        var mergeBase = (await _git.RequireAsync(["merge-base", setAside, "origin/main"], cancellationToken).ConfigureAwait(false)).Trim();
        var remote = (await _git.RequireAsync(["diff", "--name-only", mergeBase, "origin/main"], cancellationToken).ConfigureAwait(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        var local = (await _git.RequireAsync(["diff", "--name-status", "--no-renames", mergeBase, setAside], cancellationToken).ConfigureAwait(false))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t'))
            .Where(parts => parts.Length == 2)
            .Select(parts => (Status: parts[0].Trim(), File: parts[1].Trim()))
            .Where(c => !remote.Contains(c.File))
            .ToList();

        await _git.RequireAsync(["reset", "--hard", "origin/main"], cancellationToken).ConfigureAwait(false);
        foreach (var (status, file) in local)
        {
            if (status.StartsWith('D'))
            {
                await _git.RequireAsync(["rm", "-q", "--ignore-unmatch", "--", file], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _git.RequireAsync(["checkout", setAside, "--", file], cancellationToken).ConfigureAwait(false);
            }
        }

        if (local.Count > 0)
        {
            await CommitAsync($"Keep this computer's other changes beside a conflict ({setAside})", cancellationToken).ConfigureAwait(false);
        }

        return local.Count;
    }

    private async Task<bool> CommitAsync(string summary, CancellationToken cancellationToken)
    {
        await _git.RequireAsync(["add", "-A"], cancellationToken).ConfigureAwait(false);
        var status = await _git.RequireAsync(["status", "--porcelain"], cancellationToken).ConfigureAwait(false);
        if (status.Trim().Length == 0)
        {
            return false;
        }

        await _git.RequireAsync(["commit", "-m", $"{summary} ({_machine})"], cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static string FirstLine(string text) => text.Trim().Split('\n').FirstOrDefault()?.Trim() ?? "";

    /// <summary>The same git, run in another folder (for clone, before the repository exists).</summary>
    private sealed class GitClientAt(GitClient inner, string folder)
    {
        public async Task<ProcessResult> RunAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
        {
            var saved = inner.RepositoryPath;
            inner.RepositoryPath = folder;
            try
            {
                return await inner.RunAsync(arguments, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                inner.RepositoryPath = saved;
            }
        }
    }
}
