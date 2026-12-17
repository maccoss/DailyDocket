package org.maccoss.dailydocket

import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.mutableStateOf
import androidx.lifecycle.lifecycleScope
import kotlinx.coroutines.launch
import org.maccoss.dailydocket.ui.DocketScreen
import org.maccoss.dailydocket.ui.DocketTheme
import org.maccoss.dailydocket.ui.Request

class MainActivity : ComponentActivity() {
    /** What the widget asked for (a tab, a new task, a task to edit), handed to the screen once. */
    private val request = mutableStateOf<Request?>(null)

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        request.value = Request.from(intent)
        val docket = DocketApp.docket(this)
        setContent {
            DocketTheme {
                DocketScreen(docket, request.value) { request.value = null }
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        request.value = Request.from(intent)
    }

    override fun onResume() {
        super.onResume()
        // Opening the app is when other computers' changes matter most; an unchanged repository
        // costs one request.
        val docket = DocketApp.docket(this)
        lifecycleScope.launch { docket.sync() }
    }
}
