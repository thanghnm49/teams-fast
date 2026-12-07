package com.teamsfast.app.ui

import android.app.Activity
import androidx.activity.compose.LocalActivity
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.teamsfast.app.session.SessionState
import com.teamsfast.app.session.SessionViewModel

@Composable
fun AppRoot(viewModel: SessionViewModel) {
    val state by viewModel.state.collectAsState()
    val activity = LocalActivity.current ?: return
    Surface(modifier = Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background) {
        when (val s = state) {
            SessionState.Loading -> Column(
                modifier = Modifier.fillMaxSize().padding(24.dp),
                verticalArrangement = Arrangement.Center,
                horizontalAlignment = Alignment.CenterHorizontally,
            ) { CircularProgressIndicator() }

            is SessionState.NotConfigured -> ConfigurationScreen(problem = s.problem, redirectUri = s.redirectUri)
            is SessionState.SignedOut -> SignInScreen(error = s.error, onSignIn = { viewModel.signIn(activity) })
            is SessionState.SignedIn -> SignedInRoot(viewModel, s, activity)
        }
    }
}

