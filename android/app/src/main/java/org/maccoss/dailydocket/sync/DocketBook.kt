package org.maccoss.dailydocket.sync

import org.maccoss.dailydocket.data.BriefFile
import org.maccoss.dailydocket.data.MeetingBrief
import org.maccoss.dailydocket.data.TodoFile
import org.maccoss.dailydocket.data.TodoItem
import org.maccoss.dailydocket.data.TodoRules
import org.maccoss.dailydocket.data.TodoSource
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.temporal.ChronoUnit

/**
 * The to-do list and briefs as the phone shows them, and the edits it makes: the desktop's TodoBook,
 * with GitHub's copy (the mirror) under the phone's own pending edits.
 *
 * Every edit is saved to the phone at once and goes to GitHub with the next sync, so nothing waits
 * on the network and nothing is lost offline.
 */
class DocketBook(
    private val store: LocalStore,
    private val machine: () -> String,
    private val clock: () -> OffsetDateTime = { OffsetDateTime.now() },
) {
    /** Every task: the mirror's files with the pending edits laid over them. */
    fun todos(): List<TodoItem> {
        val pending = store.state().pending.associateBy { it.path }
        val paths = (store.paths().filter { TodoFile.idOf(it) != null } + pending.keys.filter { TodoFile.idOf(it) != null }).toSet()
        return paths.mapNotNull { path ->
            val text = if (path in pending) pending[path]!!.content else store.read(path)
            text?.let { TodoFile.parse(TodoFile.idOf(path)!!, it) }
        }
    }

    /**
     * The mirrored briefs from [from] on, soonest first. A meeting that moved to another day can
     * have a brief in each day's folder until old briefs are pruned; the newest one is its brief.
     */
    fun briefs(from: LocalDate): List<MeetingBrief> =
        store.paths().filter { BriefFile.isBriefPath(it, from, LocalDate.MAX) }
            .mapNotNull { path -> store.read(path)?.let(BriefFile::parse) }
            .groupBy { it.eventId }
            .map { (_, same) -> same.maxBy { it.written?.toInstant() ?: java.time.Instant.MIN } }
            .sortedBy { it.start }

    fun add(title: String, notes: String, due: LocalDate?, tags: List<String>, source: TodoSource? = null): TodoItem {
        val now = now()
        val item = TodoItem(TodoRules.newId(now), title.trim(), notes.trim(), due, tags, TodoRules.bottomRank(todos()), false, null, now, source, now, machine())
        write(item, "Add \"${short(item.title)}\"")
        return item
    }

    /**
     * Applies the editor's fields to the task as it is now, not as it was when the editor opened:
     * a sync while the editor was open may have brought another computer's change (done, moved),
     * which a copy taken earlier would quietly undo. A task removed elsewhere meanwhile is not
     * brought back; the edit is dropped with a notice, and false is returned.
     */
    fun update(id: String, change: (TodoItem) -> TodoItem): Boolean {
        val item = find(id)
        if (item == null) {
            store.update { it.copy(notices = (it.notices + "A task was removed on another computer while it was open here, so the edit was not saved.").takeLast(SyncEngine.MAX_NOTICES)) }
            return false
        }
        val edited = change(item)
        write(edited.copy(id = item.id, updated = now(), updatedOn = machine()), "Edit \"${short(edited.title)}\"")
        return true
    }

    fun setDone(id: String, done: Boolean) {
        val item = find(id) ?: return
        val now = now()
        write(item.copy(done = done, doneAt = if (done) now else null, updated = now, updatedOn = machine()), "${if (done) "Done" else "Reopen"} \"${short(item.title)}\"")
    }

    fun delete(id: String) {
        val item = find(id) ?: return
        enqueue(item.path, null, "Remove \"${short(item.title)}\"")
    }

    /** Moves a task to just before [beforeId] (or to the end): only the moved task's file changes. */
    fun move(id: String, beforeId: String?) {
        val items = todos()
        val item = items.firstOrNull { it.id == id } ?: return
        val order = TodoRules.openInOrder(items).filter { it.id != id }
        var at = if (beforeId == null) order.size else order.indexOfFirst { it.id == beforeId }
        if (at < 0) at = order.size
        val rank = TodoRules.rankBetween(order.getOrNull(at - 1), order.getOrNull(at))
        write(item.copy(rank = rank, updated = now(), updatedOn = machine()), "Move \"${short(item.title)}\"")
    }

    fun dismissNotices() {
        store.update { it.copy(notices = emptyList()) }
    }

    private fun find(id: String): TodoItem? = todos().firstOrNull { it.id == id }

    private fun write(item: TodoItem, summary: String) = enqueue(item.path, TodoFile.format(item), summary)

    /** A second edit to a file before it was pushed replaces the first, but keeps the blob it was based on. */
    private fun enqueue(path: String, content: String?, summary: String) {
        store.update { st ->
            val version = st.nextVersion
            val existing = st.pending.firstOrNull { it.path == path }
            val change = if (existing != null) {
                existing.copy(content = content, summaries = existing.summaries + summary, version = version)
            } else {
                PendingChange(path, content, st.base[path], listOf(summary), version)
            }
            st.copy(pending = st.pending.filter { it.path != path } + change, nextVersion = version + 1)
        }
    }

    // Whole seconds, as the desktop writes times, so a file read back compares equal.
    private fun now(): OffsetDateTime = clock().truncatedTo(ChronoUnit.SECONDS)

    private fun short(title: String) = if (title.length <= 50) title else title.substring(0, 50) + "..."
}
