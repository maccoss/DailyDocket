package org.maccoss.dailydocket.sync

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File

/**
 * A change made on the phone and not yet in GitHub: the file's new text, or null to remove it.
 *
 * [baseSha] is the blob the edit was made on (null for a new file). When GitHub's copy is no longer
 * that blob, someone else changed the file meanwhile, and [SyncEngine] decides which edit stands.
 * [version] grows with every edit, so a sync only clears the edits it actually pushed.
 */
@Serializable
data class PendingChange(
    val path: String,
    val content: String?,
    val baseSha: String?,
    val summaries: List<String>,
    val version: Long,
)

/** What the phone knows about the data repository, kept in one small JSON file. */
@Serializable
data class SyncState(
    /** owner/name the mirror came from; a different one in settings starts the mirror over. */
    val repository: String = "",
    /** The commit the mirror matches, so an unchanged repository costs one request to check. */
    val headCommit: String? = null,
    /** Path to blob id for every mirrored file. */
    val base: Map<String, String> = emptyMap(),
    val pending: List<PendingChange> = emptyList(),
    val lastSynced: String? = null,
    /** The last sync's problem, written for the user; null after a sync that went well. */
    val problem: String? = null,
    /** Edits that met another computer's edit to the same task, and which one was kept. */
    val notices: List<String> = emptyList(),
    val nextVersion: Long = 1,
)

/**
 * The phone's copy of the parts of the data repository it shows (to-dos and near briefs), as plain
 * files under the app's private folder, plus [SyncState]. Like a git working copy without git: the
 * mirror is GitHub's version, and the pending changes are laid over it.
 */
class LocalStore(private val root: File) {
    private val stateFile = File(root, "state.json")
    private val mirror = File(root, "mirror")
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }
    private val lock = Any()

    fun state(): SyncState = synchronized(lock) {
        if (!stateFile.exists()) return SyncState()
        return try {
            json.decodeFromString(SyncState.serializer(), stateFile.readText())
        } catch (e: Exception) {
            // A state file cut short by a crash: the mirror is rebuilt by the next sync. Pending
            // edits would be lost, which is why every write below goes through a temporary file.
            SyncState()
        }
    }

    /** Applies [change] to the state and saves it, atomically with respect to other callers. */
    fun update(change: (SyncState) -> SyncState): SyncState = synchronized(lock) {
        val next = change(state())
        root.mkdirs()
        writeAtomically(stateFile, json.encodeToString(SyncState.serializer(), next))
        next
    }

    fun read(path: String): String? = file(path).takeIf { it.isFile }?.readText()

    fun exists(path: String): Boolean = file(path).isFile

    fun write(path: String, text: String) {
        val f = file(path)
        f.parentFile?.mkdirs()
        writeAtomically(f, text)
    }

    fun remove(path: String) {
        val f = file(path)
        f.delete()
        // Empty day folders under briefs/ go too, so the mirror does not fill with old days.
        var parent = f.parentFile
        while (parent != null && parent != mirror && parent.list()?.isEmpty() == true) {
            parent.delete()
            parent = parent.parentFile
        }
    }

    /** Every mirrored file, as repository paths. */
    fun paths(): List<String> {
        if (!mirror.exists()) return emptyList()
        return mirror.walkTopDown().filter { it.isFile && !it.name.endsWith(".tmp") }
            .map { it.relativeTo(mirror).invariantSeparatorsPath }.toList()
    }

    /** Deletes the mirror and the state: for a new repository, or after the user signs out. */
    fun reset() = synchronized(lock) {
        root.deleteRecursively()
    }

    private fun file(path: String): File {
        require(isSafePath(path)) { "'$path' is not a path in the data repository." }
        return File(mirror, path)
    }

    private fun writeAtomically(f: File, text: String) {
        val temp = File(f.path + ".tmp")
        temp.writeText(text)
        if (!temp.renameTo(f)) {
            f.delete()
            check(temp.renameTo(f)) { "Could not save ${f.name}." }
        }
    }

    companion object {
        private val segment = Regex("^[A-Za-z0-9._~-]+$")

        /** Repository paths come from GitHub; anything that could leave the mirror folder is refused. */
        fun isSafePath(path: String): Boolean =
            path.isNotEmpty() && path.split('/').all { it.matches(segment) && it != "." && it != ".." }
    }
}
