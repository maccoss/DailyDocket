package org.maccoss.dailydocket.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.launch
import org.maccoss.dailydocket.BuildConfig
import org.maccoss.dailydocket.Docket
import org.maccoss.dailydocket.data.PhoneName
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale

private val repositoryName = Regex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")

/**
 * Which repository to sync and the token for it. The token is entered here by the user, never by
 * the app, and is stored encrypted (see Settings).
 */
@Composable
fun SettingsScreen(docket: Docket, firstRun: Boolean, onClose: () -> Unit) {
    val s = docket.settings
    var repository by rememberSaveable { mutableStateOf(s.repository) }
    var branch by rememberSaveable { mutableStateOf(s.branch) }
    var token by rememberSaveable { mutableStateOf("") }
    var phone by rememberSaveable { mutableStateOf(s.phoneName) }
    var error by rememberSaveable { mutableStateOf<String?>(null) }
    var confirmLoss by rememberSaveable { mutableStateOf<String?>(null) }
    val hasToken = s.token != null
    val uri = LocalUriHandler.current
    val snap = docket.snapshot.value
    val scope = rememberCoroutineScope()

    fun save() {
        val entered = token
        scope.launch {
            docket.applySettings(repository.trim(), branch.trim().ifEmpty { "main" }, phone, entered)
            onClose()
        }
    }

    fun signOut() {
        scope.launch {
            docket.signOut()
            onClose()
        }
    }

    /** Another repository or branch starts the phone's copy over, dropping unsent edits. */
    fun movesElsewhere() = s.repository.isNotEmpty() &&
        (repository.trim() != s.repository || branch.trim().ifEmpty { "main" } != s.branch)

    Surface(Modifier.fillMaxSize()) {
        Column(
            Modifier.safeDrawingPadding().padding(20.dp).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(12.dp),
        ) {
            Text(if (firstRun) "Connect to your DailyDocket data" else "Settings", style = MaterialTheme.typography.headlineSmall)
            Text(
                "The phone reads and changes the to-dos and meeting briefs in the private GitHub repository the desktop app syncs with. " +
                    "It needs a fine-grained access token that can reach only that repository, with Contents set to Read and write.",
                style = MaterialTheme.typography.bodyMedium,
            )
            TextButton(onClick = { uri.openUri("https://github.com/settings/personal-access-tokens/new") }) { Text("Make a token on GitHub") }

            OutlinedTextField(repository, { repository = it }, label = { Text("Repository (owner/name)") }, singleLine = true, modifier = Modifier.fillMaxWidth())
            OutlinedTextField(branch, { branch = it }, label = { Text("Branch") }, singleLine = true, modifier = Modifier.fillMaxWidth())
            OutlinedTextField(
                token, { token = it },
                label = { Text(if (hasToken) "Access token (saved; enter a new one to replace it)" else "Access token") },
                singleLine = true,
                visualTransformation = PasswordVisualTransformation(),
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password),
                modifier = Modifier.fillMaxWidth(),
            )
            OutlinedTextField(
                phone, { phone = it },
                label = { Text("This phone's name, shown as where an edit was made") },
                supportingText = { Text("Saved as ${PhoneName.clean(phone)}") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth(),
            )

            error?.let { Text(it, color = MaterialTheme.colorScheme.error) }

            Row {
                if (!firstRun) {
                    TextButton(onClick = {
                        val pending = docket.pendingCount()
                        if (pending > 0) confirmLoss = "signout" else signOut()
                    }) { Text("Sign out") }
                }
                Spacer(Modifier.weight(1f))
                if (!firstRun) TextButton(onClick = onClose) { Text("Cancel") }
                Button(onClick = {
                    error = when {
                        !repositoryName.matches(repository.trim()) -> "Enter the repository as owner/name, for example someone/DailyDocket-Data."
                        token.isBlank() && !hasToken -> "Enter an access token."
                        else -> null
                    }
                    if (error == null) {
                        if (movesElsewhere() && docket.pendingCount() > 0) confirmLoss = "repository" else save()
                    }
                }) { Text(if (firstRun) "Connect" else "Save") }
            }

            if (!firstRun) {
                val synced = snap.lastSynced?.atZoneSameInstant(ZoneId.systemDefault())?.format(DateTimeFormatter.ofPattern("MMM d, h:mm a", Locale.US))
                Text(
                    "Last synced: ${synced ?: "not yet"}. Changes waiting to be sent: ${snap.pending}.\nVersion ${BuildConfig.VERSION_NAME}.",
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            }
        }
    }

    confirmLoss?.let { why ->
        AlertDialog(
            onDismissRequest = { confirmLoss = null },
            title = { Text("Drop changes not yet sent?") },
            text = {
                Text(
                    "${docket.pendingCount()} change(s) made on this phone have not reached GitHub yet and would be lost. " +
                        "Cancel and sync first to keep them.",
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    confirmLoss = null
                    if (why == "signout") signOut() else save()
                }) { Text("Drop them") }
            },
            dismissButton = { TextButton(onClick = { confirmLoss = null }) { Text("Cancel") } },
        )
    }
}
