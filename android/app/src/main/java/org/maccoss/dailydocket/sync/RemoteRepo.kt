package org.maccoss.dailydocket.sync

import java.security.MessageDigest

/** The branch's newest commit and its root tree. */
data class Head(val commit: String, val tree: String)

/** One entry of a git tree: a file ("blob") or a folder ("tree"). */
data class TreeEntry(val name: String, val type: String, val sha: String)

/** A file to write (or remove, when [content] is null) in a commit. */
data class FileChange(val path: String, val content: String?)

/** A problem the user should read: what happened and what to do. */
class SyncProblem(message: String, val retryable: Boolean = false) : Exception(message)

/**
 * The data repository as the phone reaches it: read a commit's trees and files, and make one commit
 * from several file changes. An interface so the sync rules can be tested without GitHub.
 */
interface RemoteRepo {
    suspend fun head(): Head

    suspend fun tree(sha: String): List<TreeEntry>

    suspend fun blob(sha: String): String

    /**
     * Commits [changes] on top of [parent] and moves the branch to it, only if the branch is still
     * at [parent]. Returns the new commit, or null when someone pushed in between (sync again).
     */
    suspend fun commit(parent: Head, changes: List<FileChange>, message: String): String?
}

object GitBlob {
    /** The id git gives a file's content, so the phone knows its pushed file's blob without asking. */
    fun sha(text: String): String {
        val bytes = text.toByteArray(Charsets.UTF_8)
        val digest = MessageDigest.getInstance("SHA-1")
        digest.update("blob ${bytes.size}\u0000".toByteArray(Charsets.UTF_8))
        digest.update(bytes)
        return digest.digest().joinToString("") { "%02x".format(it) }
    }
}
