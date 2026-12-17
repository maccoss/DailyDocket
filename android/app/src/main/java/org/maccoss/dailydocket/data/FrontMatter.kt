package org.maccoss.dailydocket.data

import org.yaml.snakeyaml.DumperOptions
import org.yaml.snakeyaml.LoaderOptions
import org.yaml.snakeyaml.Yaml
import org.yaml.snakeyaml.constructor.SafeConstructor
import org.yaml.snakeyaml.error.YAMLException
import org.yaml.snakeyaml.nodes.Tag
import org.yaml.snakeyaml.representer.Representer
import org.yaml.snakeyaml.resolver.Resolver
import java.math.BigDecimal
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.OffsetDateTime
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.DateTimeParseException

/**
 * The pieces every file in the data repository shares with the desktop app: YAML front matter
 * between two "---" lines, then a Markdown body, and the way the desktop writes values into it.
 */
internal object FrontMatter {
    /** The front matter's YAML text and the body after it, or null for a file that is not one. */
    data class Parts(val yaml: String, val body: String)

    /** Splits the way DataRepository.Parse does, so a file reads the same on both sides. */
    fun split(raw: String): Parts? {
        val text = raw.replace("\r\n", "\n")
        if (!text.startsWith("---\n")) return null
        val end = text.indexOf("\n---", 4)
        if (end < 0) return null
        val bodyStart = text.indexOf('\n', end + 1)
        return Parts(text.substring(4, end), if (bodyStart < 0) "" else text.substring(bodyStart + 1))
    }

    /** The front matter as a map, or null when it is not valid YAML (a hand-edited file is skipped, not fatal). */
    fun load(yaml: String): Map<String, Any?>? {
        val loader = LoaderOptions()
        val dumper = DumperOptions()
        return try {
            @Suppress("UNCHECKED_CAST")
            Yaml(SafeConstructor(loader), Representer(dumper), dumper, loader, NoTimestamps()).load<Any?>(yaml) as? Map<String, Any?>
        } catch (e: YAMLException) {
            null
        }
    }

    /**
     * SnakeYAML's resolver without timestamps. With them, "due: 2026-11-26" and "updated: ...-08:00"
     * become java.util.Date, which drops the offset the desktop wrote; as strings they parse into
     * java.time exactly.
     */
    private class NoTimestamps : Resolver() {
        override fun addImplicitResolvers() {
            addImplicitResolver(Tag.BOOL, BOOL, "yYnNtTfFoO")
            addImplicitResolver(Tag.INT, INT, "-+0123456789")
            addImplicitResolver(Tag.FLOAT, FLOAT, "-+0123456789.")
            addImplicitResolver(Tag.MERGE, MERGE, "<")
            addImplicitResolver(Tag.NULL, NULL, "~nN\u0000")
            addImplicitResolver(Tag.NULL, EMPTY, null)
        }
    }

    fun Map<String, Any?>.text(key: String): String? = this[key]?.toString()

    fun Map<String, Any?>.list(key: String): List<String> = (this[key] as? List<*>)?.mapNotNull { it?.toString() } ?: emptyList()

    private val isoFormat: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd'T'HH:mm:ssxxx")

    /** The desktop's "yyyy-MM-dd'T'HH:mm:sszzz": an offset always, "+00:00" rather than "Z". */
    fun iso(time: OffsetDateTime): String = time.format(isoFormat)

    /** A time as the desktop's DateTimeOffset.TryParse reads it: with an offset, or local without one. */
    fun time(text: String?): OffsetDateTime? {
        if (text.isNullOrBlank()) return null
        return try {
            OffsetDateTime.parse(text.trim())
        } catch (e: DateTimeParseException) {
            try {
                LocalDateTime.parse(text.trim()).atZone(ZoneId.systemDefault()).toOffsetDateTime()
            } catch (e: DateTimeParseException) {
                null
            }
        }
    }

    fun date(text: String?): LocalDate? = try {
        if (text == null || !Regex("""\d{4}-\d{2}-\d{2}""").matches(text)) null else LocalDate.parse(text)
    } catch (e: DateTimeParseException) {
        null
    }

    /**
     * A string as the desktop's JsonSerializer writes it (relaxed escaping): a JSON string is a
     * valid YAML double-quoted scalar, so any title, tag or id survives the round trip.
     */
    fun quote(s: String): String = buildString {
        append('"')
        for (c in s) {
            when (c) {
                '"' -> append("\\\"")
                '\\' -> append("\\\\")
                '\n' -> append("\\n")
                '\r' -> append("\\r")
                '\t' -> append("\\t")
                '\b' -> append("\\b")
                '\u000C' -> append("\\f")
                else -> if (c < ' ') append(String.format("\\u%04X", c.code)) else append(c)
            }
        }
        append('"')
    }

    /**
     * A rank as the desktop's round-trip format writes it: "1" rather than Kotlin's "1.0", and never
     * an exponent, which YAML 1.1 readers would take for a string.
     */
    fun number(d: Double): String {
        if (d == Math.rint(d) && Math.abs(d) < 1e15) return d.toLong().toString()
        val s = d.toString()
        return if (s.contains('E')) BigDecimal(s).stripTrailingZeros().toPlainString() else s
    }
}
