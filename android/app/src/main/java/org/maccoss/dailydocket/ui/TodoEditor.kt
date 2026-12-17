package org.maccoss.dailydocket.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import org.maccoss.dailydocket.data.BriefFile
import org.maccoss.dailydocket.data.TodoItem
import org.maccoss.dailydocket.data.TodoRules
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale

/** Adds a task ([item] null) or changes one: title, due date, tags and notes, as on the desktop. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TodoEditor(
    item: TodoItem?,
    onDismiss: () -> Unit,
    onSave: (title: String, notes: String, due: LocalDate?, tags: List<String>) -> Unit,
    onDelete: () -> Unit,
) {
    var title by rememberSaveable { mutableStateOf(item?.title ?: "") }
    var notes by rememberSaveable { mutableStateOf(item?.notes ?: "") }
    var tags by rememberSaveable { mutableStateOf(item?.tags?.joinToString(", ") ?: "") }
    var due by rememberSaveable { mutableStateOf(item?.due?.toString()) }
    var picking by rememberSaveable { mutableStateOf(false) }
    var confirmDelete by rememberSaveable { mutableStateOf(false) }
    val uri = LocalUriHandler.current

    Dialog(onDismissRequest = onDismiss, properties = DialogProperties(usePlatformDefaultWidth = false)) {
        Surface(shape = MaterialTheme.shapes.large, modifier = Modifier.fillMaxWidth().padding(16.dp)) {
            Column(Modifier.padding(20.dp).verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text(if (item == null) "New task" else "Edit task", style = MaterialTheme.typography.titleLarge)
                OutlinedTextField(title, { title = it }, label = { Text("Title") }, modifier = Modifier.fillMaxWidth())

                Row(verticalAlignment = Alignment.CenterVertically) {
                    val d = due?.let(LocalDate::parse)
                    Text(
                        d?.format(DateTimeFormatter.ofPattern("EEE, MMM d, yyyy", Locale.US)) ?: "No due date",
                        modifier = Modifier.weight(1f),
                    )
                    TextButton(onClick = { picking = true }) { Text(if (d == null) "Set date" else "Change") }
                    if (d != null) TextButton(onClick = { due = null }) { Text("Clear") }
                }

                OutlinedTextField(tags, { tags = it }, label = { Text("Tags, separated by commas") }, singleLine = true, modifier = Modifier.fillMaxWidth())
                OutlinedTextField(notes, { notes = it }, label = { Text("Notes") }, minLines = 3, modifier = Modifier.fillMaxWidth())

                item?.source?.let { s ->
                    val what = if (s.kind == "email") "email" else "Slack"
                    Text(
                        "From $what${s.subject?.let { ": $it" } ?: ""}",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    if (s.kind == "email") {
                        BriefFile.sourceLink(s.id)?.let { link -> TextButton(onClick = { uri.openUri(link) }) { Text("Open the email") } }
                    }
                }

                Row(verticalAlignment = Alignment.CenterVertically) {
                    if (item != null) TextButton(onClick = { confirmDelete = true }) { Text("Delete", color = MaterialTheme.colorScheme.error) }
                    Spacer(Modifier.weight(1f))
                    TextButton(onClick = onDismiss) { Text("Cancel") }
                    Button(
                        enabled = title.isNotBlank(),
                        onClick = { onSave(title.trim(), notes.trim(), due?.let(LocalDate::parse), TodoRules.parseTags(tags)) },
                    ) { Text("Save") }
                }
            }
        }
    }

    if (picking) {
        // The picker works in UTC midnights; converting through UTC keeps the chosen day the same day.
        val state = rememberDatePickerState(initialSelectedDateMillis = (due?.let(LocalDate::parse) ?: LocalDate.now()).atStartOfDay(ZoneOffset.UTC).toInstant().toEpochMilli())
        DatePickerDialog(
            onDismissRequest = { picking = false },
            confirmButton = {
                TextButton(onClick = {
                    state.selectedDateMillis?.let { due = Instant.ofEpochMilli(it).atZone(ZoneOffset.UTC).toLocalDate().toString() }
                    picking = false
                }) { Text("OK") }
            },
            dismissButton = { TextButton(onClick = { picking = false }) { Text("Cancel") } },
        ) { DatePicker(state) }
    }

    if (confirmDelete) {
        AlertDialog(
            onDismissRequest = { confirmDelete = false },
            title = { Text("Delete this task?") },
            text = { Text("It is removed from every computer at the next sync. To keep a record of it, mark it done instead.") },
            confirmButton = { TextButton(onClick = { confirmDelete = false; onDelete() }) { Text("Delete") } },
            dismissButton = { TextButton(onClick = { confirmDelete = false }) { Text("Cancel") } },
        )
    }
}
