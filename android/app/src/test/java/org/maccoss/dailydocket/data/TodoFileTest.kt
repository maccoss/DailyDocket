package org.maccoss.dailydocket.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDate
import java.time.OffsetDateTime

/** The task file must read and write exactly as the desktop's DataRepository does (see TodoTests.cs). */
class TodoFileTest {
    private val now = OffsetDateTime.parse("2026-11-22T16:20:00-08:00")

    private fun task(id: String = "t1", rank: Double = 1.0) = TodoItem(
        id, "Send Eisai the PRM target list", "Notes typed by hand.\nSecond line.", LocalDate.of(2026, 11, 26),
        listOf("eisai", "assays"), rank, false, null, now, TodoSource("email", "19a2c0f3e8b1", "PRM targets"), now, "pillar",
    )

    @Test
    fun a_task_is_written_line_for_line_as_the_desktop_writes_it() {
        val text = TodoFile.format(task())
        assertTrue(text.startsWith("---\ntitle: \"Send Eisai the PRM target list\"\ndue: 2026-11-26\ntags: [\"eisai\", \"assays\"]\nrank: 1\n"))
        assertTrue(text.contains("source: {kind: email, id: \"19a2c0f3e8b1\", subject: \"PRM targets\"}\n"))
        assertTrue(text.contains("created: 2026-11-22T16:20:00-08:00\nupdated: 2026-11-22T16:20:00-08:00\nupdatedOn: pillar\n---\nNotes typed by hand.\nSecond line.\n"))
    }

    @Test
    fun a_task_round_trips() {
        assertEquals(task(), TodoFile.parse("t1", TodoFile.format(task())))
        val plain = task().copy(due = null, tags = emptyList(), source = null, notes = "", rank = 2.5, done = true, doneAt = now)
        assertEquals(plain, TodoFile.parse("t1", TodoFile.format(plain)))
    }

    @Test
    fun the_design_documents_example_reads() {
        val text = """
            ---
            title: Send Eisai the CSF-EV PRM target list
            due: 2026-11-26
            tags: [eisai, assays]
            rank: "m4"
            done: false
            source: {kind: email, id: 19a2c0f3e8b1, subject: "PRM targets"}
            updated: 2026-11-22T16:20:00-08:00
            updatedOn: pillar
            ---
            Notes typed by Mike.
        """.trimIndent()
        val t = TodoFile.parse("t3k9f2a1", text)
        assertNotNull(t)
        t!!
        assertEquals("Send Eisai the CSF-EV PRM target list", t.title)
        assertEquals(LocalDate.of(2026, 11, 26), t.due)
        assertEquals(listOf("eisai", "assays"), t.tags)
        assertEquals("19a2c0f3e8b1", t.source?.id)
        assertEquals(now, t.updated)
        assertEquals(now, t.createdAt) // No created: the desktop falls back to updated.
        assertEquals("Notes typed by Mike.", t.notes)
        assertFalse(t.done)
    }

    @Test
    fun windows_line_endings_and_quotes_in_titles_survive() {
        val t = task().copy(title = "Say \"yes\" \\ or no: maybe", notes = "")
        assertEquals(t, TodoFile.parse("t1", TodoFile.format(t).replace("\n", "\r\n")))
    }

    @Test
    fun an_unreadable_file_is_skipped_not_fatal() {
        assertNull(TodoFile.parse("t1", "no front matter"))
        assertNull(TodoFile.parse("t1", "---\ntitle: [unclosed\n---\n"))
        assertNull(TodoFile.parse("t1", "---\ndue: 2026-11-26\n---\n"))
    }

    @Test
    fun ranks_are_written_as_the_desktop_writes_them() {
        assertEquals("1", FrontMatter.number(1.0))
        assertEquals("-3", FrontMatter.number(-3.0))
        assertEquals("1.5", FrontMatter.number(1.5))
        assertEquals("0.00001", FrontMatter.number(1e-5))
    }

    @Test
    fun only_task_files_are_tasks() {
        assertEquals("t1", TodoFile.idOf("todos/t1.md"))
        assertNull(TodoFile.idOf("todos/sub/t1.md"))
        assertNull(TodoFile.idOf("briefs/2026-11-22/e1.md"))
        assertNull(TodoFile.idOf("todos/t1.yaml"))
    }
}
