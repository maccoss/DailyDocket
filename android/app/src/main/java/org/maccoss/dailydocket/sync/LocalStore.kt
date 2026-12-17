package org.maccoss.dailydocket.sync

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.io.FileOutputStream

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
    /** owner/name and branch the mirror came from; different ones in settings start it over. */
    val repository: String = "",
    val branch: String = "",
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
            setAside()
        }
    }

    /**
     * A state file that cannot be read (cut short, or from a version that wrote it differently) is
     * kept beside the mirror rather than overwritten, since it may hold edits that never reached
     * GitHub, and the user is told. The mirror itself is rebuilt by the next sync.
     */
    private fun setAside(): SyncState {
        var bad = File(root, "state.bad.json")
        if (bad.exists()) bad = File(root, "state.bad-${System.currentTimeMillis()}.json")
        if (!stateFile.renameTo(bad)) stateFile.delete()
        val fresh = SyncState(
            problem = "The phone's record of changes waiting to be sent could not be read, so it was kept as ${bad.name} " +
                "and the list was fetched again. A change made on this phone just before this may be missing; check it and make it again.",
        )
        writeAtomically(stateFile, json.encodeToString(SyncState.serializer(), fresh))
        return fresh
    }

    /**
     * Ties the mirror to a repository and branch. A mirror of different ones is dropped with its
     * pending edits (Settings asks first); a state that has none yet, as before the first sync,
     * keeps its edits.
     */
    fun bind(repository: String, branch: String) {
        synchronized(lock) {
            val st = state()
            if (st.repository == repository && st.branch == branch) return
            if (st.repository.isNotEmpty() && (st.repository != repository || st.branch.ifEmpty { branch } != branch)) {
                reset()
                update { SyncState(repository = repository, branch = branch) }
            } else {
                update { it.copy(repository = repository, branch = branch) }
            }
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
        // Flushed to the disk before the rename, so a power cut leaves the old file or the new one,
        // never a renamed empty one.
        FileOutputStream(temp).use {
            it.write(text.toByteArray(Charsets.UTF_8))
            it.fd.sync()
        }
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
