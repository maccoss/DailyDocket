package org.maccoss.dailydocket.data

import java.util.Locale

/**
 * The name the phone signs its edits with (a task's `updatedOn`), as the desktop signs them with the
 * computer's name.
 */
object PhoneName {
    // Words a YAML 1.1 reader takes for a boolean or null; the desktop writes updatedOn unquoted.
    private val reserved = setOf("y", "n", "yes", "no", "on", "off", "true", "false", "null")

    /** Letters, digits and hyphens only, so the name is safe unquoted in the file. */
    fun clean(name: String): String {
        val s = name.lowercase(Locale.ROOT).replace(Regex("[^a-z0-9]+"), "-").trim('-').take(40)
        return when {
            s.isEmpty() -> "phone"
            s in reserved || s.all { it.isDigit() } -> "$s-phone"
            else -> s
        }
    }
}
