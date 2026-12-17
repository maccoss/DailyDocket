package org.maccoss.dailydocket.data

import java.security.SecureRandom
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.format.DateTimeFormatter
import java.time.temporal.ChronoUnit
import java.util.Locale

/** The desktop's TodoRules, as pure functions, so the list orders and labels the same on both. */
object TodoRules {
    const val TAG_HUES = 10

    /** The open list in its dragged order; unranked tasks follow by due date, then age. */
    fun openInOrder(items: Iterable<TodoItem>): List<TodoItem> =
        items.filter { !it.done }.sortedWith(
            compareBy<TodoItem> { it.rank }
                .thenBy { it.due == null }
                .thenBy { it.due }
                .thenBy { it.createdAt },
        )

    /** Done tasks, most recently finished first. */
    fun doneRecentFirst(items: Iterable<TodoItem>): List<TodoItem> =
        items.filter { it.done }.sortedByDescending { it.doneAt ?: it.updated }

    /** A new task goes to the bottom of the open list. */
    fun bottomRank(items: Iterable<TodoItem>): Double =
        (items.filter { !it.done }.maxOfOrNull { it.rank } ?: 0.0) + 1

    /** The midpoint between the neighbors a task is dropped between, so only its own file changes. */
    fun rankBetween(before: TodoItem?, after: TodoItem?): Double = when {
        before != null && after != null -> (before.rank + after.rank) / 2
        before != null -> before.rank + 1
        after != null -> after.rank - 1
        else -> 1.0
    }

    data class Due(val text: String, val late: Boolean)

    /** "3d late", "today", "tomorrow", a weekday, or a date, as the desktop labels them. */
    fun dueLabel(due: LocalDate?, today: LocalDate): Due {
        if (due == null) return Due("no date", false)
        val days = ChronoUnit.DAYS.between(today, due)
        return when {
            days < 0 -> Due("${-days}d late", true)
            days == 0L -> Due("today", false)
            days == 1L -> Due("tomorrow", false)
            days < 7 -> Due(due.format(DateTimeFormatter.ofPattern("EEE", Locale.US)), false)
            else -> Due(due.format(DateTimeFormatter.ofPattern("MMM d", Locale.US)), false)
        }
    }

    /** Tags typed as "a, b, a" become ["a", "b"], at most eight. */
    fun parseTags(text: String?): List<String> =
        (text ?: "").split(',').map { it.trim() }.filter { it.isNotEmpty() }
            .distinctBy { it.lowercase(Locale.ROOT) }.take(8)

    /** A tag's color: djb2 with xor over the lowercased name, the same hue as on the desktop. */
    fun tagHue(tag: String): Int {
        var h = 5381u
        for (c in tag.lowercase(Locale.ROOT)) h = (h * 33u) xor c.code.toUInt()
        return (h % TAG_HUES.toUInt()).toInt()
    }

    private val random = SecureRandom()

    /** "t", the time in base 36, then four random base-36 digits: the desktop's ids, safe as file names. */
    fun newId(now: OffsetDateTime): String {
        val r = (random.nextInt().toUInt() % (36u * 36u * 36u * 36u)).toLong()
        return "t" + now.toInstant().toEpochMilli().toString(36) + r.toString(36).padStart(4, '0')
    }
}
