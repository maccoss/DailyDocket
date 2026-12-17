package org.maccoss.dailydocket.sync

import org.maccoss.dailydocket.data.BriefFile
import org.maccoss.dailydocket.data.TodoFile
import java.time.OffsetDateTime

/**
 * One sync with the data repository: bring the mirror up to the branch's newest commit, then push
 * the phone's pending edits as one commit.
 *
 * The rules are the desktop's (docs/design.md, "To-dos and dashboard state in GitHub"): one file per
 * task, so edits to different tasks never conflict; when the same task was changed on the phone and
 * on another computer, the later `updated` wins. The desktop keeps the losing version on a set-aside
 * branch; the phone has no branches, so it says which change was kept in a notice instead.
 */
class SyncEngine(
    private val store: LocalStore,
    private val remote: RemoteRepo,
    private val clock: () -> OffsetDateTime = { OffsetDateTime.now() },
) {
    data class Result(val pulled: Boolean, val pushed: Int, val notices: List<String>)

    suspend fun sync(): Result {
        var pulled = false
        repeat(MAX_ATTEMPTS) {
            val head = remote.head()
            if (head.commit != store.state().headCommit) {
                val base = pull(head, store.state().base)
                store.update { it.copy(headCommit = head.commit, base = base) }
                pulled = true
            }

            val st = store.state()
            val keep = mutableListOf<PendingChange>()
            val drop = mutableListOf<PendingChange>()
            val notices = mutableListOf<String>()
            for (p in st.pending) {
                resolve(p, st.base[p.path], keep, drop, notices)
            }

            if (keep.isEmpty()) {
                finish(st.base, head.commit, keep, drop, notices)
                return Result(pulled, 0, notices)
            }

            val commit = remote.commit(head, keep.map { FileChange(it.path, it.content) }, message(keep))
                ?: return@repeat // Another computer pushed after head(): pull it and decide again.

            val base = st.base.toMutableMap()
            for (p in keep) {
                if (p.content != null) {
                    store.write(p.path, p.content)
                    base[p.path] = GitBlob.sha(p.content)
                } else {
                    store.remove(p.path)
                    base.remove(p.path)
                }
            }
            finish(base, commit, keep, drop, notices)
            return Result(true, keep.size, notices)
        }
        throw SyncProblem("The data repository kept changing while the phone synced. It will try again.", retryable = true)
    }

    /** Whether a pending edit goes to GitHub as it is, or gives way to a change made elsewhere. */
    private fun resolve(p: PendingChange, remoteSha: String?, keep: MutableList<PendingChange>, drop: MutableList<PendingChange>, notices: MutableList<String>) {
        if (remoteSha == p.baseSha) {
            // A task added and removed again before any sync has nothing to send.
            if (p.content == null && remoteSha == null) drop.add(p) else keep.add(p)
            return
        }

        // GitHub already has exactly this edit: a sync that was stopped after its commit landed
        // but before it was recorded here (the worker is replaced when a new edit comes in).
        if (p.content?.let(GitBlob::sha) == remoteSha || (p.content == null && remoteSha == null)) {
            drop.add(p)
            return
        }

        val id = TodoFile.idOf(p.path)
        val theirs = id?.let { i -> store.read(p.path)?.let { TodoFile.parse(i, it) } }
        val ours = id?.let { i -> p.content?.let { TodoFile.parse(i, it) } }
        val title = (ours ?: theirs)?.title ?: p.path
        val where = theirs?.updatedOn?.takeIf { it.isNotEmpty() } ?: "another computer"
        when {
            p.content == null -> {
                drop.add(p)
                notices.add("\"$title\" was changed on $where after it was removed here, so it was kept.")
            }
            remoteSha == null -> {
                drop.add(p)
                notices.add("\"$title\" was removed on another computer, so the change made here was dropped.")
            }
            ours != null && theirs != null && ours.updated.isAfter(theirs.updated) -> {
                keep.add(p)
                notices.add("\"$title\" was also changed on $where; the later change, from this phone, was kept.")
            }
            else -> {
                drop.add(p)
                notices.add("\"$title\" was also changed on $where; the later change, from there, was kept.")
            }
        }
    }

    /**
     * Saves the new head and clears the edits this sync settled. An edit made while the sync ran
     * has a newer version and stays pending, now based on the blob just pushed or kept.
     */
    private fun finish(base: Map<String, String>, commit: String, keep: List<PendingChange>, drop: List<PendingChange>, notices: List<String>) {
        val settled = (keep + drop).map { it.path to it.version }.toSet()
        val touched = (keep + drop).map { it.path }.toSet()
        store.update { st ->
            st.copy(
                headCommit = commit,
                base = base,
                pending = st.pending
                    .filter { (it.path to it.version) !in settled }
                    .map { if (it.path in touched) it.copy(baseSha = base[it.path]) else it },
                lastSynced = clock().toString(),
                problem = null,
                notices = (st.notices + notices).takeLast(MAX_NOTICES),
            )
        }
    }

    /**
     * Mirrors the to-dos and the briefs for today through the next week. Only files whose blob
     * changed are downloaded, and files gone from GitHub (or days now past) leave the mirror.
     */
    private suspend fun pull(head: Head, old: Map<String, String>): Map<String, String> {
        val today = clock().toLocalDate()
        val last = today.plusDays(BRIEF_DAYS_AHEAD)
        val wanted = HashMap<String, String>()
        val root = remote.tree(head.tree)

        root.firstOrNull { it.name == TodoFile.FOLDER && it.type == "tree" }?.let { folder ->
            for (e in remote.tree(folder.sha)) {
                val path = "${TodoFile.FOLDER}/${e.name}"
                if (e.type == "blob" && e.name.endsWith(".md") && LocalStore.isSafePath(path)) wanted[path] = e.sha
            }
        }

        root.firstOrNull { it.name == BriefFile.FOLDER && it.type == "tree" }?.let { folder ->
            for (day in remote.tree(folder.sha)) {
                if (day.type != "tree" || !BriefFile.isBriefPath("${BriefFile.FOLDER}/${day.name}/x.md", today, last)) continue
                for (e in remote.tree(day.sha)) {
                    val path = "${BriefFile.FOLDER}/${day.name}/${e.name}"
                    if (e.type == "blob" && e.name.endsWith(".md") && LocalStore.isSafePath(path)) wanted[path] = e.sha
                }
            }
        }

        for ((path, sha) in wanted) {
            if (old[path] != sha || !store.exists(path)) store.write(path, remote.blob(sha))
        }
        for (path in store.paths()) {
            if (path !in wanted) store.remove(path)
        }
        return wanted
    }

    companion object {
        const val MAX_ATTEMPTS = 4
        const val BRIEF_DAYS_AHEAD = 7L
        const val MAX_NOTICES = 10

        /** The desktop's commit message: the one change, or the first and how many more. */
        fun message(changes: List<PendingChange>): String {
            val all = changes.flatMap { it.summaries }
            return when (all.size) {
                0 -> "Sync"
                1 -> all[0]
                else -> "${all[0]} and ${all.size - 1} more"
            }
        }
    }
}
