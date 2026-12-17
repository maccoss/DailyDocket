package org.maccoss.dailydocket.data

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.LocalDate
import java.time.OffsetDateTime

class TodoRulesTest {
    private val now = OffsetDateTime.parse("2026-12-16T09:00:00-08:00")

    private fun t(id: String, rank: Double, done: Boolean = false, due: LocalDate? = null) =
        TodoItem(id, id, "", due, emptyList(), rank, done, if (done) now else null, now, null, now, "pc")

    @Test
    fun the_open_list_is_in_rank_order_and_done_tasks_are_left_out() {
        val items = listOf(t("c", 3.0), t("a", 1.0), t("x", 0.5, done = true), t("b", 2.0))
        assertEquals(listOf("a", "b", "c"), TodoRules.openInOrder(items).map { it.id })
        assertEquals(4.0, TodoRules.bottomRank(items), 0.0)
    }

    @Test
    fun a_dropped_task_takes_the_midpoint() {
        assertEquals(1.5, TodoRules.rankBetween(t("a", 1.0), t("b", 2.0)), 0.0)
        assertEquals(3.0, TodoRules.rankBetween(t("a", 2.0), null), 0.0)
        assertEquals(0.0, TodoRules.rankBetween(null, t("b", 1.0)), 0.0)
        assertEquals(1.0, TodoRules.rankBetween(null, null), 0.0)
    }

    @Test
    fun due_labels_match_the_desktop() {
        val today = LocalDate.of(2026, 12, 16) // A Wednesday.
        assertEquals(TodoRules.Due("3d late", true), TodoRules.dueLabel(today.minusDays(3), today))
        assertEquals("today", TodoRules.dueLabel(today, today).text)
        assertEquals("tomorrow", TodoRules.dueLabel(today.plusDays(1), today).text)
        assertEquals("Sat", TodoRules.dueLabel(today.plusDays(3), today).text)
        assertEquals("Dec 30", TodoRules.dueLabel(today.plusDays(14), today).text)
        assertEquals("no date", TodoRules.dueLabel(null, today).text)
    }

    @Test
    fun tags_are_trimmed_deduplicated_and_capped() {
        assertEquals(listOf("a", "B"), TodoRules.parseTags(" a, B ,, A, b"))
        assertEquals(8, TodoRules.parseTags((1..12).joinToString(",")).size)
    }

    @Test
    fun tag_hues_are_the_desktops() {
        // djb2 with xor over "eisai": computed by hand from TodoRules.TagHue in C#.
        var h = 5381u
        for (c in "eisai") h = (h * 33u) xor c.code.toUInt()
        assertEquals((h % 10u).toInt(), TodoRules.tagHue("Eisai"))
        assertTrue(TodoRules.tagHue("assays") in 0 until TodoRules.TAG_HUES)
    }

    @Test
    fun new_ids_are_file_names_like_the_desktops() {
        val id = TodoRules.newId(now)
        assertTrue(id, Regex("^t[0-9a-z]{12,}$").matches(id))
    }

    @Test
    fun phone_names_are_safe_unquoted_in_yaml() {
        assertEquals("pixel-8-pro", PhoneName.clean("Pixel 8 Pro"))
        assertEquals("on-phone", PhoneName.clean("ON"))
        assertEquals("phone", PhoneName.clean("  "))
        assertEquals("123-phone", PhoneName.clean("123"))
    }
}
