package org.maccoss.dailydocket

import android.content.Context
import androidx.glance.appwidget.updateAll
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.maccoss.dailydocket.data.MeetingBrief
import org.maccoss.dailydocket.data.TodoItem
import org.maccoss.dailydocket.data.TodoRules
import org.maccoss.dailydocket.sync.DocketBook
import org.maccoss.dailydocket.sync.GitHubClient
import org.maccoss.dailydocket.sync.LocalStore
import org.maccoss.dailydocket.sync.SyncEngine
import org.maccoss.dailydocket.sync.SyncProblem
import org.maccoss.dailydocket.widget.DocketWidget
import java.io.File
import java.time.LocalDate
import java.time.OffsetDateTime

/** What the screens and the widget show, rebuilt after every edit and sync. */
data class Snapshot(
    val configured: Boolean = false,
    val open: List<TodoItem> = emptyList(),
    val done: List<TodoItem> = emptyList(),
    val briefs: List<MeetingBrief> = emptyList(),
    val pending: Int = 0,
    val lastSynced: OffsetDateTime? = null,
    val problem: String? = null,
    val notices: List<String> = emptyList(),
    val syncing: Boolean = false,
)

/**
 * The app's one copy of the list, shared by the activity, the widget and the sync worker, which all
 * run in the same process.
 */
class Docket(private val context: Context) {
    val settings = Settings(context)
    private val store = LocalStore(File(context.filesDir, "docket"))
    private val book = DocketBook(store, { settings.phoneName })
    private val syncLock = Mutex()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val state = MutableStateFlow(load(false))

    val snapshot: StateFlow<Snapshot> = state.asStateFlow()

    enum class Outcome { Ok, Retry, Failed }

    /** Makes an edit, shows it at once, and sends it to GitHub a few seconds later. */
    fun edit(change: DocketBook.() -> Unit) {
        book.change()
        changed()
        SyncWorker.soon(context)
    }

    fun dismissNotices() {
        book.dismissNotices()
        changed()
    }

    suspend fun sync(): Outcome = syncLock.withLock {
        // Read under the lock: a sign-out or a new repository waits for a running sync, and a
        // sync queued behind it must see the settings as they are now.
        val token = settings.token
        val repository = settings.repository
        val branch = settings.branch
        if (repository.isBlank() || token == null) return@withLock Outcome.Failed
        store.bind(repository, branch)
        state.value = state.value.copy(syncing = true)
        try {
            SyncEngine(store, GitHubClient(repository, branch, token)).sync()
            Outcome.Ok
        } catch (e: CancellationException) {
            // The worker was replaced by a newer edit's, or the screen closed: not a failure.
            throw e
        } catch (p: SyncProblem) {
            store.update { it.copy(problem = p.message) }
            if (p.retryable) Outcome.Retry else Outcome.Failed
        } catch (e: Exception) {
            store.update { it.copy(problem = "The sync failed: ${e.message ?: e.javaClass.simpleName}") }
            Outcome.Failed
        } finally {
            state.value = load(false)
            updateWidget()
        }
    }

    /** The edits not yet in GitHub, which changing the repository or signing out would lose. */
    fun pendingCount(): Int = store.state().pending.size

    /**
     * Forgets the mirror and the token: the phone holds nothing from the repository after this.
     * A sync already running finishes first (it holds the lock), so it cannot write the mirror
     * back after the reset.
     */
    suspend fun signOut() {
        settings.token = null
        SyncWorker.cancel(context)
        syncLock.withLock { store.reset() }
        changed()
    }

    /**
     * Saves new settings. A different repository or branch drops the old mirror and its unsent
     * edits now (Settings asks first), not at the next sync, so edits made in between are kept.
     */
    suspend fun applySettings(repository: String, branch: String, phoneName: String, token: String?) {
        syncLock.withLock {
            settings.repository = repository
            settings.branch = branch
            settings.phoneName = phoneName
            if (!token.isNullOrBlank()) settings.token = token
            store.bind(settings.repository, settings.branch)
        }
        changed()
        SyncWorker.soon(context)
        SyncWorker.schedulePeriodic(context)
    }

    private fun changed() {
        state.value = load(state.value.syncing)
        updateWidget()
    }

    private fun updateWidget() {
        scope.launch { DocketWidget().updateAll(context) }
    }

    private fun load(syncing: Boolean): Snapshot {
        val st = store.state()
        val todos = book.todos()
        return Snapshot(
            configured = settings.configured,
            open = TodoRules.openInOrder(todos),
            done = TodoRules.doneRecentFirst(todos),
            briefs = book.briefs(LocalDate.now()),
            pending = st.pending.size,
            lastSynced = st.lastSynced?.let { runCatching { OffsetDateTime.parse(it) }.getOrNull() },
            problem = st.problem,
            notices = st.notices,
            syncing = syncing,
        )
    }
}
