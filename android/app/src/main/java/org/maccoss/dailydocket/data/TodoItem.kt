package org.maccoss.dailydocket.data

import java.time.LocalDate
import java.time.OffsetDateTime

/** Where a task came from, when it was captured from a message: email or slack, and its thread. */
data class TodoSource(val kind: String, val id: String, val subject: String? = null)

/**
 * One task on the list: todos/<id>.md in the data repository, the same record as the desktop's
 * TodoItem. The rank is fractional, so moving a task rewrites only its own file.
 */
data class TodoItem(
    val id: String,
    val title: String,
    val notes: String,
    val due: LocalDate?,
    val tags: List<String>,
    val rank: Double,
    val done: Boolean,
    val doneAt: OffsetDateTime?,
    val createdAt: OffsetDateTime,
    val source: TodoSource?,
    val updated: OffsetDateTime,
    val updatedOn: String,
) {
    val path: String get() = TodoFile.pathFor(id)
}
