package org.maccoss.dailydocket.data

import org.maccoss.dailydocket.data.FrontMatter.list
import org.maccoss.dailydocket.data.FrontMatter.text
import java.time.LocalDate
import java.time.OffsetDateTime

/** Someone at the meeting, as the brief describes them. */
data class BriefAttendee(val name: String, val org: String, val role: String, val organizer: Boolean)

/** One meeting's brief: briefs/<date>/<eventId>.md, written by the desktop's nightly prep. */
data class MeetingBrief(
    val eventId: String,
    val title: String,
    val start: OffsetDateTime,
    val attendees: List<BriefAttendee>,
    val agenda: List<String>,
    val context: List<String>,
    val owes: List<String>,
    val gaps: List<String>,
    val sources: List<String>,
    val written: OffsetDateTime?,
    val writtenOn: String,
    val model: String,
)

/**
 * Reads briefs. The phone never writes them: they are made by the one machine that runs meeting
 * prep, and a second writer would only race it.
 */
object BriefFile {
    const val FOLDER = "briefs"

    private val attendeeLine = Regex("""^- (?<name>[^():\[\]]+?)(?: \((?<org>[^()]*)\))?(?:: (?<role>.*?))?(?<organizer> \[organizer\])?$""")

    /** Whether a path is a brief for a day in [from, to]: briefs/yyyy-MM-dd/<name>.md. */
    fun isBriefPath(path: String, from: LocalDate, to: LocalDate): Boolean {
        val parts = path.split('/')
        if (parts.size != 3 || parts[0] != FOLDER || !parts[2].endsWith(".md")) return false
        val day = FrontMatter.date(parts[1]) ?: return false
        return !day.isBefore(from) && !day.isAfter(to)
    }

    /** Null for a file that is not a brief or cannot be read: skipped, never fatal. */
    fun parse(text: String): MeetingBrief? {
        val parts = FrontMatter.split(text) ?: return null
        val f = FrontMatter.load(parts.yaml) ?: return null
        val eventId = f.text("eventId")
        val start = FrontMatter.time(f.text("start"))
        if (eventId.isNullOrEmpty() || start == null) return null

        val sections = HashMap<String, MutableList<String>>()
        var current: MutableList<String>? = null
        for (raw in parts.body.split('\n')) {
            val line = raw.trimEnd()
            if (line.startsWith("## ")) {
                current = mutableListOf<String>().also { sections[line.substring(3).trim().lowercase()] = it }
            } else if (current != null && line.startsWith("- ")) {
                current.add(line)
            }
        }

        fun items(name: String): List<String> = sections[name.lowercase()]?.map { it.substring(2).trim() } ?: emptyList()

        return MeetingBrief(
            eventId = eventId,
            title = f.text("title") ?: "",
            start = start,
            attendees = sections["who"]?.mapNotNull(::attendee) ?: emptyList(),
            agenda = items("Agenda"),
            context = items("Context"),
            owes = items("You owe"),
            gaps = items("Gaps"),
            sources = f.list("sources"),
            written = FrontMatter.time(f.text("written")),
            writtenOn = f.text("writtenOn") ?: "",
            model = f.text("model") ?: "",
        )
    }

    /** "- Name (Org): role [organizer]", each part after the name optional. */
    internal fun attendee(line: String): BriefAttendee? {
        val m = attendeeLine.matchEntire(line) ?: return null
        return BriefAttendee(
            name = m.groups["name"]!!.value.trim(),
            org = m.groups["org"]?.value?.trim() ?: "",
            role = m.groups["role"]?.value?.trim() ?: "",
            organizer = m.groups["organizer"] != null,
        )
    }

    /** A brief's source as something to open: a link as is, a Gmail thread id as its web address. */
    fun sourceLink(source: String): String? = when {
        source.startsWith("https://") -> source
        Regex("^[A-Za-z0-9_\\-]{6,64}$").matches(source) -> "https://mail.google.com/mail/u/0/#all/$source"
        else -> null
    }
}
