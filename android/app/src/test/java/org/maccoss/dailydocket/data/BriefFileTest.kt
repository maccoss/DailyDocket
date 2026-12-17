package org.maccoss.dailydocket.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDate
import java.time.OffsetDateTime

/** A synthetic brief in the shape BriefFile.Format writes. */
class BriefFileTest {
    private val text = """
        ---
        eventId: "abc123_20261217T170000Z"
        title: "Assay review: CSF panel"
        start: 2026-12-17T09:00:00-08:00
        eventUpdated: 2026-12-10T12:00:00-08:00
        eventHash: "9f8e7d"
        written: 2026-12-17T02:03:00-08:00
        writtenOn: "desktop-1"
        model: "sonnet"
        sources: ["19a2c0f3e8b1", "https://docs.google.com/document/d/xyz"]
        ---

        ## Who
        - Pat Example (Example Lab): runs the panel [organizer]
        - Sam Sample
        - Lee Person (Other U)

        ## Agenda
        - Go over the panel's QC
        - Decide on the next batch

        ## You owe
        - The target list, promised last week
    """.trimIndent() + "\n"

    @Test
    fun a_brief_reads() {
        val b = BriefFile.parse(text)!!
        assertEquals("abc123_20261217T170000Z", b.eventId)
        assertEquals("Assay review: CSF panel", b.title)
        assertEquals(OffsetDateTime.parse("2026-12-17T09:00:00-08:00"), b.start)
        assertEquals(listOf(BriefAttendee("Pat Example", "Example Lab", "runs the panel", true), BriefAttendee("Sam Sample", "", "", false), BriefAttendee("Lee Person", "Other U", "", false)), b.attendees)
        assertEquals(listOf("Go over the panel's QC", "Decide on the next batch"), b.agenda)
        assertEquals(listOf("The target list, promised last week"), b.owes)
        assertTrue(b.context.isEmpty())
        assertEquals("desktop-1", b.writtenOn)
        assertEquals(2, b.sources.size)
    }

    @Test
    fun a_file_that_is_not_a_brief_is_skipped() {
        assertNull(BriefFile.parse("# Notes"))
        assertNull(BriefFile.parse("---\ntitle: \"no event\"\n---\n"))
    }

    @Test
    fun brief_paths_are_matched_by_day() {
        val today = LocalDate.of(2026, 12, 16)
        assertTrue(BriefFile.isBriefPath("briefs/2026-12-16/e1.md", today, today.plusDays(7)))
        assertFalse(BriefFile.isBriefPath("briefs/2026-12-15/e1.md", today, today.plusDays(7)))
        assertFalse(BriefFile.isBriefPath("briefs/2026-12-24/e1.md", today, today.plusDays(7)))
        assertFalse(BriefFile.isBriefPath("todos/t1.md", today, today.plusDays(7)))
    }

    @Test
    fun sources_become_links() {
        assertEquals("https://mail.google.com/mail/u/0/#all/19a2c0f3e8b1", BriefFile.sourceLink("19a2c0f3e8b1"))
        assertEquals("https://example.org/x", BriefFile.sourceLink("https://example.org/x"))
        assertNull(BriefFile.sourceLink("http://insecure.example.org"))
    }
}
