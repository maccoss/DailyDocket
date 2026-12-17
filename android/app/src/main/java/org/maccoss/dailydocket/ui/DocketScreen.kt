package org.maccoss.dailydocket.ui

import android.content.Context
import android.content.Intent
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.DateRange
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FloatingActionButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.launch
import org.maccoss.dailydocket.Docket
import org.maccoss.dailydocket.MainActivity
import org.maccoss.dailydocket.data.TodoItem

/** What the widget opens the app for. */
data class Request(val tab: Tab?, val add: Boolean, val editId: String?) {
    companion object {
        private const val TAB = "tab"
        private const val ADD = "add"
        private const val EDIT = "edit"

        fun from(intent: Intent?): Request? {
            if (intent == null) return null
            val tab = intent.getStringExtra(TAB)?.let { runCatching { Tab.valueOf(it) }.getOrNull() }
            val add = intent.getBooleanExtra(ADD, false)
            val edit = intent.getStringExtra(EDIT)
            return if (tab == null && !add && edit == null) null else Request(tab, add, edit)
        }

        fun intent(context: Context, tab: Tab? = null, add: Boolean = false, editId: String? = null): Intent =
            Intent(context, MainActivity::class.java)
                .setFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                .apply {
                    tab?.let { putExtra(TAB, it.name) }
                    if (add) putExtra(ADD, true)
                    editId?.let { putExtra(EDIT, it) }
                }
    }
}

enum class Tab { Todo, Meetings }

/** The task editor: adding a task, or changing one. */
private sealed interface Editing {
    data object New : Editing

    data class Existing(val item: TodoItem) : Editing
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DocketScreen(docket: Docket, request: Request?, onRequestHandled: () -> Unit) {
    val snap by docket.snapshot.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var tab by rememberSaveable { mutableStateOf(Tab.Todo) }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    var editing by remember { mutableStateOf<Editing?>(null) }

    LaunchedEffect(request, snap.open, snap.done) {
        val r = request ?: return@LaunchedEffect
        r.tab?.let { tab = it }
        if (r.add) {
            tab = Tab.Todo
            editing = Editing.New
        }
        r.editId?.let { id -> (snap.open + snap.done).firstOrNull { it.id == id }?.let { tab = Tab.Todo; editing = Editing.Existing(it) } }
        onRequestHandled()
    }

    if (!snap.configured || showSettings) {
        SettingsScreen(docket, firstRun = !snap.configured, onClose = { showSettings = false })
        return
    }

    Scaffold(
        topBar = {
            TopAppBar(
                title = { Text(if (tab == Tab.Todo) "To do" else "Meetings") },
                actions = {
                    if (snap.syncing) {
                        CircularProgressIndicator(Modifier.padding(12.dp).size(24.dp), strokeWidth = 2.dp)
                    } else {
                        IconButton(onClick = { scope.launch { docket.sync() } }) { Icon(Icons.Filled.Refresh, "Sync now") }
                    }
                    IconButton(onClick = { showSettings = true }) { Icon(Icons.Filled.Settings, "Settings") }
                },
            )
        },
        bottomBar = {
            NavigationBar {
                NavigationBarItem(tab == Tab.Todo, { tab = Tab.Todo }, { Icon(Icons.Filled.CheckCircle, null) }, label = { Text("To do") })
                NavigationBarItem(tab == Tab.Meetings, { tab = Tab.Meetings }, { Icon(Icons.Filled.DateRange, null) }, label = { Text("Meetings") })
            }
        },
        floatingActionButton = {
            if (tab == Tab.Todo) FloatingActionButton(onClick = { editing = Editing.New }) { Icon(Icons.Filled.Add, "Add a task") }
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize()) {
            snap.problem?.let { Banner(it, MaterialTheme.colorScheme.errorContainer, MaterialTheme.colorScheme.onErrorContainer) }
            if (snap.notices.isNotEmpty()) {
                Banner(
                    snap.notices.joinToString("\n"),
                    MaterialTheme.colorScheme.secondaryContainer,
                    MaterialTheme.colorScheme.onSecondaryContainer,
                    action = "Dismiss" to { docket.dismissNotices() },
                )
            }
            when (tab) {
                Tab.Todo -> TodoScreen(snap, docket, onEdit = { editing = Editing.Existing(it) })
                Tab.Meetings -> MeetingsScreen(snap.briefs)
            }
        }
    }

    editing?.let { e ->
        val item = (e as? Editing.Existing)?.item
        // Keyed by the task, so opening another task (from the widget, with the editor still open)
        // starts with that task's fields instead of keeping the first one's typing.
        key(item?.id ?: "new") {
            TodoEditor(
                item = item,
                onDismiss = { editing = null },
                onSave = { title, notes, due, tags ->
                    if (item == null) {
                        docket.edit { add(title, notes, due, tags) }
                    } else {
                        // Only the fields the editor shows, onto the task as it is now (see DocketBook.update).
                        docket.edit { update(item.id) { it.copy(title = title, notes = notes, due = due, tags = tags) } }
                    }
                    editing = null
                },
                onDelete = {
                    item?.let { docket.edit { delete(it.id) } }
                    editing = null
                },
            )
        }
    }
}

@Composable
private fun Banner(text: String, background: androidx.compose.ui.graphics.Color, foreground: androidx.compose.ui.graphics.Color, action: Pair<String, () -> Unit>? = null) {
    Surface(color = background, contentColor = foreground, modifier = Modifier.fillMaxWidth()) {
        Row(Modifier.padding(horizontal = 16.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(text, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.weight(1f))
            action?.let { (label, onClick) -> TextButton(onClick = onClick) { Text(label) } }
        }
    }
}
