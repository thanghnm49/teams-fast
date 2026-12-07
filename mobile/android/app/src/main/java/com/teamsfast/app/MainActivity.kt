package com.teamsfast.app

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import com.teamsfast.app.devpreview.DevPreviewSupport
import com.teamsfast.app.session.SessionViewModel
import com.teamsfast.app.ui.AppRoot
import com.teamsfast.app.ui.theme.TeamsFastTheme

class MainActivity : ComponentActivity() {
    private val viewModel: SessionViewModel by viewModels {
        val extra = if (intent.hasExtra(EXTRA_DEV_PREVIEW)) intent.getBooleanExtra(EXTRA_DEV_PREVIEW, false) else null
        val mode = SessionViewModel.resolveMode(extra, BuildConfig.CLIENT_ID, BuildConfig.TENANT_ID, BuildConfig.DEV_PREVIEW && DevPreviewSupport.AVAILABLE)
        // Debug preview only: post a message from someone else into the first chat every N seconds.
        val incoming = if (BuildConfig.DEV_PREVIEW) intent.getIntExtra(EXTRA_DEV_INCOMING, 0).coerceIn(0, 3600) else 0
        SessionViewModel.Factory(application, mode, incoming)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        setContent {
            TeamsFastTheme {
                AppRoot(viewModel)
            }
        }
    }

    companion object {
        /** Debug builds: `adb shell am start -n com.teamsfast.app/.MainActivity --ez devPreview true|false`. */
        const val EXTRA_DEV_PREVIEW = "devPreview"

        /** Debug builds: `--ei devIncoming 20` posts a synthetic incoming message into the first chat every 20 seconds. */
        const val EXTRA_DEV_INCOMING = "devIncoming"
    }
}

