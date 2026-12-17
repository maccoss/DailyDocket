package org.maccoss.dailydocket.sync

import kotlinx.coroutines.runBlocking
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.maccoss.dailydocket.data.TodoFile
import java.io.File
import java.nio.file.Files
import java.time.OffsetDateTime

/** An in-memory repository: each commit is a full snapshot of the files. */
private class FakeRemote(files: Map<String, String> = emptyMap()) : RemoteRepo {
    val snapshots = mutableListOf(files.toMap())
    val messages = mutableListOf<String>()
    var commitCalls = 0

    /** Someone pushes right after the phone reads the head, this many times. */
    var racesLeft = 0

    val files: Map<String, String> get() = snapshots.last()

    fun push(path: String, content: String?) {
        snapshots.add(files.toMutableMap().apply { if (content == null) remove(path) else put(path, content) })
    }

    override suspend fun head(): Head = Head("c${snapshots.size - 1}", "t${snapshots.size - 1}:")

    override suspend fun tree(sha: String): List<TreeEntry> {
        val (n, folder) = sha.removePrefix("t").split(':', limit = 2)
        val prefix = if (folder.isEmpty()) "" else "$folder/"
        return snapshots[n.toInt()].filterKeys { it.startsWith(prefix) }.entries
            .groupBy { it.key.removePrefix(prefix).substringBefore('/') }
            .map { (name, entries) ->
                val single = entries.singleOrNull()
                if (single != null && single.key == prefix + name) TreeEntry(name, "blob", GitBlob.sha(single.value))
                else TreeEntry(name, "tree", "t$n:$prefix$name")
            }
    }

    override suspend fun blob(sha: String): String = snapshots.flatMap { it.values }.first { GitBlob.sha(it) == sha }

    override suspend fun commit(parent: Head, changes: List<FileChange>, message: String): String? {
        commitCalls++
        if (racesLeft > 0) {
            racesLeft--
            push("todos/other.md", "---\ntitle: \"Other ${snapshots.size}\"\n---\n")
        }
        if (parent.commit != head().commit) return null
        val next = files.toMutableMap()
        for (c in changes) if (c.content == null) next.remove(c.path) else next[c.path] = c.content
        snapshots.add(next)
        messages.add(message)
        return head().commit
    }
}

class SyncEngineTest {
    private val dir: File = Files.createTempDirectory("docket-test").toFile()
    private val store = LocalStore(dir)
    private var clock = OffsetDateTime.parse("2026-12-16T09:00:00-08:00")
    private val book = DocketBook(store, { "phone" }, { clock })

    @After
    fun cleanUp() {
        dir.deleteRecursively()
    }

    private fun task(id: String, title: String, rank: Int, updated: String = "2026-12-15T10:00:00-08:00", on: String = "desktop", done: Boolean = false) =
        "---\ntitle: \"$title\"\ntags: []\nrank: $rank\ndone: $done\ncreated: $updated\nupdated: $updated\nupdatedOn: $on\n---\n"

    private fun brief(eventId: String, start: String, written: String) =
        "---\neventId: \"$eventId\"\ntitle: \"Review\"\nstart: $start\nwritten: $written\n---\n\n## Agenda\n- Item\n"

    private fun sync(remote: RemoteRepo) = runBlocking { SyncEngine(store, remote) { clock }.sync() }

    @Test
    fun the_first_sync_mirrors_tasks_and_near_briefs_only() {
        val remote = FakeRemote(
            mapOf(
                "todos/t1.md" to task("t1", "First", 1),
                "briefs/2026-12-16/e1.md" to "---\neventId: e1\nstart: 2026-12-16T10:00:00-08:00\n---\n",
                "briefs/2026-12-01/old.md" to "---\neventId: old\nstart: 2026-12-01T10:00:00-08:00\n---\n",
                "verdicts/email/x.yaml" to "reason: none\n",
                "config/docket.yaml" to "owner: someone\n",
            ),
        )
        sync(remote)
        assertEquals(setOf("todos/t1.md", "briefs/2026-12-16/e1.md"), store.paths().toSet())
        assertEquals(listOf("First"), book.todos().map { it.title })
        assertEquals(listOf("e1"), book.briefs(clock.toLocalDate()).map { it.eventId })
    }

    @Test
    fun edits_go_out_as_one_commit_signed_with_the_phones_name() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1), "todos/t2.md" to task("t2", "Second", 2)))
        sync(remote)

        book.setDone("t1", true)
        val added = book.add("Third", "", null, listOf("lab"))
        book.move("t2", null)
        assertEquals(3, store.state().pending.size)

        val result = sync(remote)
        assertEquals(3, result.pushed)
        assertEquals(listOf("Done \"First\" and 2 more"), remote.messages)
        val done = TodoFile.parse("t1", remote.files["todos/t1.md"]!!)!!
        assertTrue(done.done)
        assertEquals("phone", done.updatedOn)
        assertEquals("Third", TodoFile.parse(added.id, remote.files[added.path]!!)!!.title)
        assertTrue(store.state().pending.isEmpty())

        // Nothing new on either side: no commit.
        sync(remote)
        assertEquals(1, remote.messages.size)
    }

    @Test
    fun a_second_edit_before_a_sync_replaces_the_first() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        sync(remote)
        book.setDone("t1", true)
        book.setDone("t1", false)
        assertEquals(1, store.state().pending.size)
        sync(remote)
        assertFalse(TodoFile.parse("t1", remote.files["todos/t1.md"]!!)!!.done)
        assertEquals(listOf("Done \"First\" and 1 more"), remote.messages)
    }

    @Test
    fun a_task_added_and_deleted_before_a_sync_sends_nothing() {
        val remote = FakeRemote()
        sync(remote)
        val t = book.add("Never mind", "", null, emptyList())
        book.delete(t.id)
        sync(remote)
        assertEquals(0, remote.commitCalls)
        assertTrue(store.state().pending.isEmpty())
    }

    @Test
    fun the_later_edit_wins_when_both_sides_changed_a_task() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1), "todos/t2.md" to task("t2", "Second", 2)))
        sync(remote)

        // The phone edits both at 9:00; the desktop edits t1 earlier (8:00) and t2 later (9:30).
        book.setDone("t1", true)
        book.setDone("t2", true)
        remote.push("todos/t1.md", task("t1", "First, desktop", 1, "2026-12-16T08:00:00-08:00"))
        remote.push("todos/t2.md", task("t2", "Second, desktop", 2, "2026-12-16T09:30:00-08:00"))

        val result = sync(remote)
        assertTrue(TodoFile.parse("t1", remote.files["todos/t1.md"]!!)!!.done)
        assertEquals("Second, desktop", TodoFile.parse("t2", remote.files["todos/t2.md"]!!)!!.title)
        assertFalse(TodoFile.parse("t2", remote.files["todos/t2.md"]!!)!!.done)
        assertEquals(2, result.notices.size)
        assertEquals(2, store.state().notices.size)
        assertTrue(store.state().pending.isEmpty())
        assertEquals("Second, desktop", book.todos().first { it.id == "t2" }.title)
    }

    @Test
    fun a_task_removed_elsewhere_drops_the_phones_edit_and_an_edited_one_survives_a_removal_here() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1), "todos/t2.md" to task("t2", "Second", 2)))
        sync(remote)
        book.setDone("t1", true)
        book.delete("t2")
        remote.push("todos/t1.md", null)
        remote.push("todos/t2.md", task("t2", "Second, edited", 2, "2026-12-16T08:00:00-08:00"))

        sync(remote)
        assertNull(remote.files["todos/t1.md"])
        assertEquals("Second, edited", TodoFile.parse("t2", remote.files["todos/t2.md"]!!)!!.title)
        assertEquals(listOf("t2"), book.todos().map { it.id })
    }

    @Test
    fun a_push_that_lands_between_reading_and_committing_is_pulled_and_the_commit_retried() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        sync(remote)
        book.setDone("t1", true)
        remote.racesLeft = 2
        sync(remote)
        assertEquals(3, remote.commitCalls)
        assertTrue(TodoFile.parse("t1", remote.files["todos/t1.md"]!!)!!.done)
        assertTrue("todos/other.md" in store.paths())
    }

    @Test
    fun an_edit_that_already_reached_github_is_not_a_conflict() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        sync(remote)
        book.setDone("t1", true)
        // The sync was stopped after its commit landed but before it was recorded on the phone.
        remote.push("todos/t1.md", store.state().pending.single().content)
        val result = sync(remote)
        assertTrue(result.notices.isEmpty())
        assertTrue(store.state().pending.isEmpty())
    }

    @Test
    fun an_edit_saved_from_the_editor_keeps_a_change_pulled_while_it_was_open() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        sync(remote)
        // The editor opens on t1; meanwhile a sync brings the desktop's done mark.
        remote.push("todos/t1.md", task("t1", "First", 1, "2026-12-16T08:00:00-08:00", done = true))
        sync(remote)

        assertTrue(book.update("t1") { it.copy(title = "First, renamed") })
        sync(remote)

        val t = TodoFile.parse("t1", remote.files["todos/t1.md"]!!)!!
        assertEquals("First, renamed", t.title)
        assertTrue(t.done)
    }

    @Test
    fun an_edit_to_a_task_removed_elsewhere_while_it_was_open_does_not_bring_it_back() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        sync(remote)
        remote.push("todos/t1.md", null)
        sync(remote)

        assertFalse(book.update("t1") { it.copy(title = "First, renamed") })
        sync(remote)
        assertNull(remote.files["todos/t1.md"])
        assertTrue(store.state().pending.isEmpty())
        assertEquals(1, store.state().notices.size)
    }

    @Test
    fun tasks_added_before_the_first_sync_survive_it() {
        val remote = FakeRemote()
        val t = book.add("Added right after connecting", "", null, emptyList())
        store.bind("someone/data", "main")
        sync(remote)
        assertEquals("Added right after connecting", TodoFile.parse(t.id, remote.files[t.path]!!)!!.title)
    }

    @Test
    fun another_repository_or_branch_starts_the_mirror_over() {
        val remote = FakeRemote(mapOf("todos/t1.md" to task("t1", "First", 1)))
        store.bind("someone/data", "main")
        sync(remote)
        book.add("Pending", "", null, emptyList())

        store.bind("someone/data", "main")
        assertEquals(1, store.state().pending.size)

        store.bind("someone/data", "test")
        assertTrue(store.state().pending.isEmpty())
        assertTrue(store.paths().isEmpty())
        assertEquals("test", store.state().branch)

        sync(remote)
        book.add("Pending", "", null, emptyList())
        store.bind("someone/other", "test")
        assertTrue(store.state().pending.isEmpty())
    }

    @Test
    fun a_state_from_before_branches_were_recorded_keeps_its_edits() {
        store.update { it.copy(repository = "someone/data") }
        book.add("Pending", "", null, emptyList())
        store.bind("someone/data", "main")
        assertEquals(1, store.state().pending.size)
        assertEquals("main", store.state().branch)
    }

    @Test
    fun an_unreadable_state_is_set_aside_and_reported_not_overwritten() {
        File(dir, "state.json").writeText("{\"pending\": [ cut sho")
        val st = store.state()
        assertTrue(st.problem!!.contains("state.bad.json"))
        assertEquals("{\"pending\": [ cut sho", File(dir, "state.bad.json").readText())
        // Read again: the problem stays until a sync goes well, and the kept file is not replaced.
        assertTrue(store.state().problem != null)
    }

    @Test
    fun a_meeting_moved_to_another_day_shows_its_newest_brief_once() {
        store.write("briefs/2026-12-16/e1.md", brief("e1", "2026-12-16T10:00:00-08:00", "2026-12-15T02:00:00-08:00"))
        store.write("briefs/2026-12-17/e1.md", brief("e1", "2026-12-17T10:00:00-08:00", "2026-12-16T02:00:00-08:00"))
        store.write("briefs/2026-12-17/e2.md", brief("e2", "2026-12-17T11:00:00-08:00", "2026-12-16T02:00:00-08:00"))
        val briefs = book.briefs(clock.toLocalDate())
        assertEquals(listOf("e1", "e2"), briefs.map { it.eventId })
        assertEquals(OffsetDateTime.parse("2026-12-17T10:00:00-08:00"), briefs[0].start)
    }

    @Test
    fun git_blob_ids_match_git() {
        // git hash-object of "hello\n".
        assertEquals("ce013625030ba8dba906f756967f9e9ca394464a", GitBlob.sha("hello\n"))
    }

    @Test
    fun paths_that_could_leave_the_mirror_are_refused() {
        assertFalse(LocalStore.isSafePath("../x.md"))
        assertFalse(LocalStore.isSafePath("todos/../../x.md"))
        assertFalse(LocalStore.isSafePath("/etc/passwd"))
        assertTrue(LocalStore.isSafePath("handled/slack/C1~1795880000.000050.yaml"))
    }
}

class GitHubClientTest {
    private val server = MockWebServer().apply { start() }

    @After
    fun stop() {
        server.shutdown()
    }

    @Test
    fun a_commit_is_a_tree_a_commit_and_a_branch_move_that_refuses_to_force() = runBlocking {
        server.enqueue(MockResponse().setBody("""{"sha":"tree2"}"""))
        server.enqueue(MockResponse().setBody("""{"sha":"commit2"}"""))
        server.enqueue(MockResponse().setBody("""{"object":{"sha":"commit2"}}"""))
        val client = GitHubClient("someone/data", "main", "token", server.url("").toString().trimEnd('/'))

        val sha = client.commit(Head("commit1", "tree1"), listOf(FileChange("todos/t1.md", "x"), FileChange("todos/t2.md", null)), "Done \"x\"")

        assertEquals("commit2", sha)
        val tree = server.takeRequest()
        assertEquals("/repos/someone/data/git/trees", tree.path)
        assertEquals("Bearer token", tree.getHeader("Authorization"))
        val body = tree.body.readUtf8()
        assertTrue(body, body.contains("\"base_tree\":\"tree1\"") && body.contains("\"content\":\"x\"") && body.contains("\"sha\":null"))
        assertTrue(server.takeRequest().body.readUtf8().contains("\"parents\":[\"commit1\"]"))
        val ref = server.takeRequest()
        assertEquals("PATCH", ref.method)
        assertTrue(ref.body.readUtf8().contains("\"force\":false"))
    }

    @Test
    fun a_branch_that_moved_meanwhile_is_reported_not_forced() = runBlocking {
        server.enqueue(MockResponse().setBody("""{"sha":"tree2"}"""))
        server.enqueue(MockResponse().setBody("""{"sha":"commit2"}"""))
        server.enqueue(MockResponse().setResponseCode(422).setBody("""{"message":"Update is not a fast forward"}"""))
        val client = GitHubClient("someone/data", "main", "token", server.url("").toString().trimEnd('/'))
        assertNull(client.commit(Head("commit1", "tree1"), listOf(FileChange("todos/t1.md", "x")), "m"))
    }

    @Test
    fun a_refusal_other_than_a_moved_branch_is_reported_not_retried() = runBlocking {
        server.enqueue(MockResponse().setBody("""{"sha":"tree2"}"""))
        server.enqueue(MockResponse().setBody("""{"sha":"commit2"}"""))
        server.enqueue(MockResponse().setResponseCode(422).setBody("""{"message":"Required status check is expected"}"""))
        val client = GitHubClient("someone/data", "main", "token", server.url("").toString().trimEnd('/'))
        val e = runCatching { client.commit(Head("commit1", "tree1"), listOf(FileChange("todos/t1.md", "x")), "m") }.exceptionOrNull()
        assertTrue(e is SyncProblem && !e.retryable)
    }

    @Test
    fun a_rate_limit_is_retried_and_a_missing_permission_is_not() = runBlocking {
        val client = GitHubClient("someone/data", "main", "token", server.url("").toString().trimEnd('/'))
        server.enqueue(MockResponse().setResponseCode(403).setBody("""{"message":"You have exceeded a secondary rate limit."}"""))
        assertTrue((runCatching { client.head() }.exceptionOrNull() as SyncProblem).retryable)
        server.enqueue(MockResponse().setResponseCode(403).setHeader("retry-after", "60").setBody("{}"))
        assertTrue((runCatching { client.head() }.exceptionOrNull() as SyncProblem).retryable)
        server.enqueue(MockResponse().setResponseCode(403).setBody("""{"message":"Resource not accessible by personal access token"}"""))
        val e = runCatching { client.head() }.exceptionOrNull() as SyncProblem
        assertFalse(e.retryable)
        assertTrue(e.message!!.contains("Contents"))
    }

    @Test
    fun an_expired_token_says_what_to_do() = runBlocking {
        server.enqueue(MockResponse().setResponseCode(401))
        val client = GitHubClient("someone/data", "main", "token", server.url("").toString().trimEnd('/'))
        val e = runCatching { client.head() }.exceptionOrNull() as SyncProblem
        assertTrue(e.message!!.contains("Settings"))
        assertFalse(e.retryable)
    }
}
