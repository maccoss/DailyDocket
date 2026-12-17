package org.maccoss.dailydocket.data

import org.maccoss.dailydocket.data.FrontMatter.list
import org.maccoss.dailydocket.data.FrontMatter.text
import java.time.Instant
import java.time.OffsetDateTime
import java.time.ZoneOffset

/**
 * A task file, written line for line as the desktop's DataRepository.Format writes it, so an edit
 * from the phone shows in git as the one line that changed, not as a rewritten file.
 */
object TodoFile {
    const val FOLDER = "todos"

    private val epoch: OffsetDateTime = Instant.EPOCH.atOffset(ZoneOffset.UTC)

    fun pathFor(id: String): String = "$FOLDER/$id.md"

    /** The task id of a path under todos/, or null for anything else. */
    fun idOf(path: String): String? =
        if (path.startsWith("$FOLDER/") && path.endsWith(".md") && path.count { it == '/' } == 1) path.substring(FOLDER.length + 1, path.length - 3) else null

    fun format(t: TodoItem): String = buildString {
        val q = FrontMatter::quote
        append("---\n")
        append("title: ").append(q(t.title)).append('\n')
        t.due?.let { append("due: ").append(it.toString()).append('\n') }
        append("tags: [").append(t.tags.joinToString(", ") { q(it) }).append("]\n")
        append("rank: ").append(FrontMatter.number(t.rank)).append('\n')
        append("done: ").append(if (t.done) "true" else "false").append('\n')
        t.doneAt?.let { append("doneAt: ").append(FrontMatter.iso(it)).append('\n') }
        t.source?.let { s ->
            append("source: {kind: ").append(s.kind).append(", id: ").append(q(s.id))
            if (!s.subject.isNullOrEmpty()) append(", subject: ").append(q(s.subject))
            append("}\n")
        }
        append("created: ").append(FrontMatter.iso(t.createdAt)).append('\n')
        append("updated: ").append(FrontMatter.iso(t.updated)).append('\n')
        append("updatedOn: ").append(t.updatedOn).append('\n')
        append("---\n")
        if (t.notes.isNotEmpty()) append(t.notes.replace("\r\n", "\n").trimEnd()).append('\n')
    }

    /** Null for a file that is not a task or cannot be read: skipped, as on the desktop. */
    fun parse(id: String, text: String): TodoItem? {
        val parts = FrontMatter.split(text) ?: return null
        val f = FrontMatter.load(parts.yaml) ?: return null
        val title = f.text("title")?.trim()
        if (title.isNullOrEmpty()) return null
        val source = (f["source"] as? Map<*, *>)?.let { s ->
            val kind = s["kind"]?.toString()
            val sid = s["id"]?.toString()
            if (kind.isNullOrEmpty() || sid.isNullOrEmpty()) null else TodoSource(kind, sid, s["subject"]?.toString())
        }
        val updated = FrontMatter.time(f.text("updated"))
        return TodoItem(
            id = id,
            title = title,
            notes = parts.body.trim(),
            due = FrontMatter.date(f.text("due")),
            tags = f.list("tags"),
            rank = (f["rank"] as? Number)?.toDouble() ?: f.text("rank")?.toDoubleOrNull() ?: 0.0,
            done = f["done"] as? Boolean ?: (f.text("done")?.equals("true", ignoreCase = true) == true),
            doneAt = FrontMatter.time(f.text("doneAt")),
            createdAt = FrontMatter.time(f.text("created")) ?: updated ?: epoch,
            source = source,
            updated = updated ?: epoch,
            updatedOn = f.text("updatedOn") ?: "",
        )
    }
}
