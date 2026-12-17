package org.maccoss.dailydocket.widget

import android.content.Context
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.glance.ColorFilter
import androidx.glance.GlanceId
import androidx.glance.GlanceModifier
import androidx.glance.GlanceTheme
import androidx.glance.Image
import androidx.glance.ImageProvider
import androidx.glance.LocalContext
import androidx.glance.action.ActionParameters
import androidx.glance.action.actionParametersOf
import androidx.glance.action.clickable
import androidx.glance.appwidget.CheckBox
import androidx.glance.appwidget.GlanceAppWidget
import androidx.glance.appwidget.GlanceAppWidgetReceiver
import androidx.glance.appwidget.action.ActionCallback
import androidx.glance.appwidget.action.actionRunCallback
import androidx.glance.appwidget.action.actionStartActivity
import androidx.glance.appwidget.cornerRadius
import androidx.glance.appwidget.lazy.LazyColumn
import androidx.glance.appwidget.lazy.items
import androidx.glance.appwidget.provideContent
import androidx.glance.background
import androidx.glance.layout.Alignment
import androidx.glance.layout.Column
import androidx.glance.layout.Row
import androidx.glance.layout.Spacer
import androidx.glance.layout.fillMaxSize
import androidx.glance.layout.fillMaxWidth
import androidx.glance.layout.height
import androidx.glance.layout.padding
import androidx.glance.layout.size
import androidx.glance.text.FontWeight
import androidx.glance.text.Text
import androidx.glance.text.TextStyle
import org.maccoss.dailydocket.DocketApp
import org.maccoss.dailydocket.R
import org.maccoss.dailydocket.Snapshot
import org.maccoss.dailydocket.data.MeetingBrief
import org.maccoss.dailydocket.data.TodoRules
import org.maccoss.dailydocket.ui.Request
import org.maccoss.dailydocket.ui.Tab
import java.time.LocalDate
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle

/**
 * The home screen widget: the next meeting with a brief, then the open list in its order, each with
 * a box that marks it done. Tapping a task opens it in the app; the plus adds one.
 */
class DocketWidget : GlanceAppWidget() {
    override suspend fun provideGlance(context: Context, id: GlanceId) {
        val docket = DocketApp.docket(context)
        provideContent {
            val snap by docket.snapshot.collectAsState()
            GlanceTheme { Content(snap) }
        }
    }

    @Composable
    private fun Content(snap: Snapshot) {
        val context = LocalContext.current
        val today = LocalDate.now()
        Column(GlanceModifier.fillMaxSize().background(GlanceTheme.colors.widgetBackground).cornerRadius(16.dp).padding(12.dp)) {
            Row(GlanceModifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
                Text(
                    "To do",
                    style = TextStyle(fontWeight = FontWeight.Bold, fontSize = 16.sp, color = GlanceTheme.colors.onSurface),
                    modifier = GlanceModifier.defaultWeight().clickable(actionStartActivity(Request.intent(context, tab = Tab.Todo))),
                )
                Image(
                    ImageProvider(R.drawable.ic_refresh), "Sync now",
                    colorFilter = ColorFilter.tint(GlanceTheme.colors.onSurfaceVariant),
                    modifier = GlanceModifier.size(28.dp).padding(4.dp).clickable(actionRunCallback<SyncAction>()),
                )
                Image(
                    ImageProvider(R.drawable.ic_add), "Add a task",
                    colorFilter = ColorFilter.tint(GlanceTheme.colors.primary),
                    modifier = GlanceModifier.size(28.dp).padding(4.dp).clickable(actionStartActivity(Request.intent(context, add = true))),
                )
            }

            nextMeeting(snap.briefs)?.let { brief ->
                val time = brief.start.atZoneSameInstant(ZoneId.systemDefault()).format(DateTimeFormatter.ofLocalizedTime(FormatStyle.SHORT))
                val day = brief.start.atZoneSameInstant(ZoneId.systemDefault()).toLocalDate()
                val whenText = if (day == today) time else "${day.dayOfWeek.name.lowercase().replaceFirstChar { it.uppercase() }.take(3)} $time"
                Column(GlanceModifier.fillMaxWidth().padding(vertical = 6.dp).clickable(actionStartActivity(Request.intent(context, tab = Tab.Meetings)))) {
                    Text(
                        "Next: $whenText  ${brief.title}",
                        maxLines = 1,
                        style = TextStyle(fontSize = 13.sp, fontWeight = FontWeight.Medium, color = GlanceTheme.colors.primary),
                    )
                    brief.agenda.firstOrNull()?.let {
                        Text(it, maxLines = 2, style = TextStyle(fontSize = 12.sp, color = GlanceTheme.colors.onSurfaceVariant))
                    }
                }
            }

            snap.problem?.let {
                Text(it, maxLines = 2, style = TextStyle(fontSize = 12.sp, color = GlanceTheme.colors.error))
            }

            if (!snap.configured) {
                Text("Open the app to connect it to your data.", style = TextStyle(color = GlanceTheme.colors.onSurfaceVariant))
            } else if (snap.open.isEmpty()) {
                Spacer(GlanceModifier.height(8.dp))
                Text("Nothing on the list.", style = TextStyle(color = GlanceTheme.colors.onSurfaceVariant))
            } else {
                LazyColumn {
                    items(snap.open.take(MAX_SHOWN), itemId = { it.id.hashCode().toLong() }) { item ->
                        val due = item.due?.let { TodoRules.dueLabel(it, today) }
                        Row(GlanceModifier.fillMaxWidth().padding(vertical = 2.dp), verticalAlignment = Alignment.CenterVertically) {
                            CheckBox(
                                checked = false,
                                onCheckedChange = actionRunCallback<DoneAction>(actionParametersOf(DoneAction.ID to item.id)),
                            )
                            Column(GlanceModifier.defaultWeight().clickable(actionStartActivity(Request.intent(context, editId = item.id)))) {
                                Text(item.title, maxLines = 2, style = TextStyle(fontSize = 14.sp, color = GlanceTheme.colors.onSurface))
                                due?.let {
                                    Text(it.text, style = TextStyle(fontSize = 11.sp, color = if (it.late) GlanceTheme.colors.error else GlanceTheme.colors.onSurfaceVariant))
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    companion object {
        /** Enough to fill a tall widget; the rest are a tap away in the app. */
        const val MAX_SHOWN = 40

        /** The first meeting not yet more than a quarter hour under way. */
        fun nextMeeting(briefs: List<MeetingBrief>, now: OffsetDateTime = OffsetDateTime.now()): MeetingBrief? =
            briefs.filter { it.start.isAfter(now.minusMinutes(15)) }.minByOrNull { it.start }
    }
}

class DocketWidgetReceiver : GlanceAppWidgetReceiver() {
    override val glanceAppWidget: GlanceAppWidget = DocketWidget()
}

/** Ticks a task off from the home screen; it goes to GitHub with the next sync, as in the app. */
class DoneAction : ActionCallback {
    override suspend fun onAction(context: Context, glanceId: GlanceId, parameters: ActionParameters) {
        val id = parameters[ID] ?: return
        DocketApp.docket(context).edit { setDone(id, true) }
    }

    companion object {
        val ID = ActionParameters.Key<String>("todoId")
    }
}

class SyncAction : ActionCallback {
    override suspend fun onAction(context: Context, glanceId: GlanceId, parameters: ActionParameters) {
        DocketApp.docket(context).sync()
    }
}
