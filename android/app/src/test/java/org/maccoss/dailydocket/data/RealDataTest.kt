package org.maccoss.dailydocket.data

import org.junit.Assert.assertEquals
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File

/**
 * Opt-in: DAILYDOCKET_REPO=<a clone of the data repository> reads every real task and brief in
 * place. Nothing is copied, and only counts are printed, since the files are personal.
 */
class RealDataTest {
    private val root = System.getenv("DAILYDOCKET_REPO")?.let(::File)

    @Test
    fun every_real_task_reads_and_writes_back_unchanged() {
        assumeTrue(root?.isDirectory == true)
        val files = File(root, "todos").listFiles { f -> f.name.endsWith(".md") }.orEmpty()
        var unreadable = 0
        var changed = 0
        for (f in files) {
            val text = f.readText().replace("\r\n", "\n")
            val item = TodoFile.parse(f.nameWithoutExtension, text)
            if (item == null) unreadable++ else if (TodoFile.format(item) != text) changed++
        }
        println("Tasks: ${files.size}, unreadable: $unreadable, written back differently: $changed")
        assertEquals(0, unreadable)
        assertEquals(0, changed)
    }

    @Test
    fun every_real_brief_reads() {
        assumeTrue(root?.isDirectory == true)
        val files = File(root, "briefs").walkTopDown().filter { it.isFile && it.name.endsWith(".md") }.toList()
        val briefs = files.mapNotNull { BriefFile.parse(it.readText()) }
        println("Briefs: ${files.size}, read: ${briefs.size}, with attendees: ${briefs.count { it.attendees.isNotEmpty() }}, with agenda: ${briefs.count { it.agenda.isNotEmpty() }}")
        assertEquals(files.size, briefs.size)
    }
}
