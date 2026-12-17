package org.maccoss.dailydocket.ui

import androidx.compose.animation.animateContentSize
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import org.maccoss.dailydocket.data.BriefAttendee
import org.maccoss.dailydocket.data.BriefFile
import org.maccoss.dailydocket.data.MeetingBrief
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle
import java.util.Locale

/** The nightly briefs, by day: one card per meeting, opened to read the whole brief. */
@Composable
fun MeetingsScreen(briefs: List<MeetingBrief>) {
    if (briefs.isEmpty()) {
        Box(Modifier.fillMaxSize().padding(32.dp), contentAlignment = Alignment.Center) {
            Text(
                "No meeting briefs for the coming days yet. The computer that runs meeting prep writes them each night.",
                style = MaterialTheme.typography.bodyLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        return
    }

    val zone = ZoneId.systemDefault()
    val today = LocalDate.now(zone)
    val byDay = briefs.groupBy { it.start.atZoneSameInstant(zone).toLocalDate() }.toSortedMap()
    LazyColumn(contentPadding = PaddingValues(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxSize()) {
        byDay.forEach { (day, list) ->
            item(key = "day-$day") {
                Text(dayName(day, today), style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary, modifier = Modifier.padding(top = 8.dp, start = 4.dp))
            }
            items(list, key = { "$day/${it.eventId}" }) { BriefCard(it, zone) }
        }
    }
}

private fun dayName(day: LocalDate, today: LocalDate): String {
    val date = day.format(DateTimeFormatter.ofPattern("EEEE, MMM d", Locale.US))
    return when (day) {
        today -> "Today, $date"
        today.plusDays(1) -> "Tomorrow, $date"
        else -> date
    }
}

@Composable
private fun BriefCard(brief: MeetingBrief, zone: ZoneId) {
    var open by rememberSaveable(brief.eventId) { mutableStateOf(false) }
    val time = brief.start.atZoneSameInstant(zone).format(DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT))
    Card(Modifier.fillMaxWidth().clickable { open = !open }.animateContentSize()) {
        Column(Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Text(time, style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(brief.title, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.SemiBold)
            if (!open) {
                brief.agenda.firstOrNull()?.let {
                    Text(it, style = MaterialTheme.typography.bodyMedium, maxLines = 2, overflow = TextOverflow.Ellipsis, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            } else {
                Section("Who", brief.attendees.map(::attendee))
                Section("Agenda", brief.agenda)
                Section("Context", brief.context)
                Section("You owe", brief.owes)
                Section("Gaps", brief.gaps)
                Sources(brief.sources)
                val written = brief.written?.atZoneSameInstant(zone)?.format(DateTimeFormatter.ofPattern("MMM d, h:mm a", Locale.US))
                if (written != null) {
                    Text(
                        "Written $written" + if (brief.writtenOn.isNotEmpty()) " on ${brief.writtenOn}" else "",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }
        }
    }
}

private fun attendee(a: BriefAttendee): String = buildString {
    append(a.name)
    if (a.org.isNotEmpty()) append(" (").append(a.org).append(')')
    if (a.role.isNotEmpty()) append(": ").append(a.role)
    if (a.organizer) append(", organizer")
}

@Composable
private fun Section(heading: String, items: List<String>) {
    if (items.isEmpty()) return
    Text(heading, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.Bold, modifier = Modifier.padding(top = 6.dp))
    items.forEach { Text("• $it", style = MaterialTheme.typography.bodyMedium) }
}

@Composable
private fun Sources(sources: List<String>) {
    val links = sources.mapNotNull(BriefFile::sourceLink)
    if (links.isEmpty()) return
    val uri = LocalUriHandler.current
    Text("Sources", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.Bold, modifier = Modifier.padding(top = 6.dp))
    links.forEachIndexed { i, link ->
        val label = if (link.startsWith("https://mail.google.com/")) "Email thread ${i + 1}" else link.removePrefix("https://").take(60)
        TextButton(onClick = { uri.openUri(link) }, contentPadding = PaddingValues(horizontal = 0.dp, vertical = 0.dp)) {
            Text(label, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}
