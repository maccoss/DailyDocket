package org.maccoss.dailydocket.ui

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.KeyboardArrowDown
import androidx.compose.material.icons.filled.KeyboardArrowUp
import androidx.compose.material.icons.filled.Menu
import androidx.compose.material3.Checkbox
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import org.maccoss.dailydocket.Docket
import org.maccoss.dailydocket.Snapshot
import org.maccoss.dailydocket.data.TodoItem
import org.maccoss.dailydocket.data.TodoRules
import sh.calvin.reorderable.ReorderableItem
import sh.calvin.reorderable.rememberReorderableLazyListState
import java.time.LocalDate

/** How many finished tasks the Done section shows; older ones stay in the repository. */
private const val DONE_SHOWN = 50

@Composable
fun TodoScreen(snap: Snapshot, docket: Docket, onEdit: (TodoItem) -> Unit) {
    // The order being dragged, which follows the snapshot until a drag changes it.
    var order by remember(snap.open) { mutableStateOf(snap.open) }
    var showDone by rememberSaveable { mutableStateOf(false) }
    val listState = rememberLazyListState()
    val reorder = rememberReorderableLazyListState(listState) { from, to ->
        // Open tasks are the list's first items, so their indexes are the order's.
        if (from.index < order.size && to.index < order.size) {
            order = order.toMutableList().apply { add(to.index, removeAt(from.index)) }
        }
    }
    val today = LocalDate.now()

    if (snap.open.isEmpty() && snap.done.isEmpty()) {
        Box(Modifier.fillMaxSize().padding(32.dp), contentAlignment = Alignment.Center) {
            Text(
                if (snap.lastSynced == null) "Fetching the list from GitHub..." else "Nothing on the list.",
                style = MaterialTheme.typography.bodyLarge,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        return
    }

    LazyColumn(state = listState, contentPadding = PaddingValues(bottom = 88.dp), modifier = Modifier.fillMaxSize()) {
        items(order, key = { it.id }) { item ->
            ReorderableItem(reorder, key = item.id) { dragging ->
                Surface(tonalElevation = if (dragging) 4.dp else 0.dp, shadowElevation = if (dragging) 4.dp else 0.dp) {
                    TodoRow(
                        item, today,
                        onCheck = { docket.edit { setDone(item.id, it) } },
                        onClick = { onEdit(item) },
                        handle = {
                            Icon(
                                Icons.Filled.Menu, "Drag to reorder",
                                tint = MaterialTheme.colorScheme.onSurfaceVariant,
                                modifier = Modifier.draggableHandle(onDragStopped = {
                                    val at = order.indexOfFirst { it.id == item.id }
                                    // Only a task that actually moved is written: one file per move.
                                    if (at >= 0 && order.map { it.id } != snap.open.map { it.id }) {
                                        docket.edit { move(item.id, order.getOrNull(at + 1)?.id) }
                                    }
                                }).padding(12.dp),
                            )
                        },
                    )
                }
            }
        }

        if (snap.done.isNotEmpty()) {
            item(key = "done-header") {
                Column {
                    HorizontalDivider()
                    Row(
                        Modifier.fillMaxWidth().clickable { showDone = !showDone }.padding(horizontal = 16.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text("Done (${snap.done.size})", style = MaterialTheme.typography.titleSmall, modifier = Modifier.weight(1f))
                        Icon(if (showDone) Icons.Filled.KeyboardArrowUp else Icons.Filled.KeyboardArrowDown, if (showDone) "Hide done" else "Show done")
                    }
                }
            }
            if (showDone) {
                items(snap.done.take(DONE_SHOWN), key = { it.id }) { item ->
                    TodoRow(item, today, onCheck = { docket.edit { setDone(item.id, it) } }, onClick = { onEdit(item) }, handle = {})
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun TodoRow(item: TodoItem, today: LocalDate, onCheck: (Boolean) -> Unit, onClick: () -> Unit, handle: @Composable () -> Unit) {
    Row(Modifier.fillMaxWidth().clickable(onClick = onClick).padding(start = 4.dp, end = 4.dp), verticalAlignment = Alignment.CenterVertically) {
        Checkbox(checked = item.done, onCheckedChange = onCheck)
        Column(Modifier.weight(1f).padding(vertical = 10.dp)) {
            Text(
                item.title,
                style = MaterialTheme.typography.bodyLarge,
                maxLines = 3,
                overflow = TextOverflow.Ellipsis,
                textDecoration = if (item.done) TextDecoration.LineThrough else null,
                color = if (item.done) MaterialTheme.colorScheme.onSurfaceVariant else MaterialTheme.colorScheme.onSurface,
            )
            val due = if (item.done || item.due == null) null else TodoRules.dueLabel(item.due, today)
            if (due != null || item.tags.isNotEmpty()) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(4.dp), modifier = Modifier.padding(top = 4.dp)) {
                    due?.let {
                        Text(
                            it.text,
                            style = MaterialTheme.typography.labelMedium,
                            color = if (it.late) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                    item.tags.forEach { TagChip(it) }
                }
            }
        }
        handle()
    }
}

@Composable
fun TagChip(tag: String) {
    val (fg, bg) = tagColors(tag)
    Surface(color = bg, contentColor = fg, shape = RoundedCornerShape(8.dp)) {
        Text(tag, style = MaterialTheme.typography.labelSmall, modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp))
    }
}
