package com.teamsfast.app.session

import android.app.Activity
import android.app.Application
import android.content.Context
import androidx.core.content.edit
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.viewModelScope
import com.microsoft.identity.client.exception.MsalException
import com.teamsfast.app.AndroidLogger
import com.teamsfast.app.BuildConfig
import coil3.ImageLoader
import com.teamsfast.app.TeamsFastApp
import com.teamsfast.app.images.ChatImages
import com.teamsfast.app.images.ImageSizeMemo
import com.teamsfast.app.devpreview.DevPreviewSupport
import com.teamsfast.auth.MsalAuthService
import com.teamsfast.auth.MsalConfig
import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.config.AppConfig
import com.teamsfast.core.config.AppConfigLoader
import com.teamsfast.core.config.ConfigurationException
import com.teamsfast.core.model.AccountInfo
import com.teamsfast.graph.GraphClient
import com.teamsfast.graph.GraphTransport
import com.teamsfast.storage.AccountCacheFiles
import com.teamsfast.storage.CacheDatabase
import com.teamsfast.sync.SyncEngine
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import okhttp3.OkHttpClient

/** How this launch gets its data. */
enum class AppMode { DevPreview, Real, NotConfigured }

sealed interface SessionState {
    data object Loading : SessionState
    data class NotConfigured(val problem: String?, val redirectUri: String) : SessionState
    data class SignedOut(val error: String? = null) : SessionState
    data class SignedIn(val account: AccountInfo, val synthetic: Boolean) : SessionState
}

/** Owns the signed-in session: auth, the per-account cache and the sync engine. Survives configuration changes. */
class SessionViewModel(private val app: Application, private val mode: AppMode, private val devIncomingSeconds: Int = 0) : AndroidViewModel(app) {
    private val teamsApp get() = app as TeamsFastApp
    private val prefs = app.getSharedPreferences("session", Context.MODE_PRIVATE)

    private val _state = MutableStateFlow<SessionState>(SessionState.Loading)
    val state: StateFlow<SessionState> = _state.asStateFlow()

    private val _engine = MutableStateFlow<SyncEngine?>(null)
    val engine: StateFlow<SyncEngine?> = _engine.asStateFlow()

    private val _images = MutableStateFlow<ImageLoader?>(null)

    /** Loads message images through the token-safe transport of the current session. */
    val imageLoader: StateFlow<ImageLoader?> = _images.asStateFlow()

    private val _accounts = MutableStateFlow<List<AccountInfo>>(emptyList())

    /** Cached accounts for the account switcher. */
    val accounts: StateFlow<List<AccountInfo>> = _accounts.asStateFlow()

    private val _notice = MutableStateFlow<String?>(null)

    /** One-shot message (sign-in cancelled/failed while already signed in). */
    val notice: StateFlow<String?> = _notice.asStateFlow()

    private var msal: MsalAuthService? = null
    private var database: CacheDatabase? = null

    private val redirectUri = MsalConfig.redirectUri(app.packageName, BuildConfig.MSAL_SIGNATURE_HASH)

    init {
        viewModelScope.launch { start() }
    }

    private suspend fun start() {
        when (mode) {
            AppMode.DevPreview -> startSession(DevPreviewSupport.account, DevPreviewSupport.tokens, DevPreviewSupport.httpClient(devIncomingSeconds), synthetic = true)
            AppMode.NotConfigured -> _state.value = SessionState.NotConfigured(null, redirectUri)
            AppMode.Real -> startReal()
        }
    }

    private suspend fun startReal() {
        val config: AppConfig = try {
            AppConfigLoader.fromValues(mapOf("AZURE_CLIENT_ID" to BuildConfig.CLIENT_ID, "AZURE_TENANT_ID" to BuildConfig.TENANT_ID))
        } catch (e: ConfigurationException) {
            _state.value = SessionState.NotConfigured(e.message, redirectUri)
            return
        }
        try {
            val service = MsalAuthService(app, config, redirectUri).also { msal = it }
            service.initialize()
            _accounts.value = service.cachedAccounts()
            val restored = service.tryRestore(prefs.getString(KEY_LAST_ACCOUNT, null))
            if (restored != null) startSession(restored, service, teamsApp.httpClient, synthetic = false) else _state.value = SessionState.SignedOut()
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            _state.value = SessionState.SignedOut(describe(e))
        }
    }

    private suspend fun startSession(account: AccountInfo, tokens: AccessTokenProvider, http: OkHttpClient, synthetic: Boolean) {
        closeSession()
        val db = CacheDatabase.open(AccountCacheFiles.fileFor(teamsApp.databaseDirectory, account), teamsApp.cacheProtector)
        database = db
        val transport = GraphTransport(http, tokens, logger = AndroidLogger)
        val graph = GraphClient(transport, AndroidLogger)
        _images.value = ChatImages.createLoader(app, graph, ChatImages.anonymousClient())
        _engine.value = SyncEngine(graph, db, account.userId, myTenantId = account.tenantId, logger = AndroidLogger)
        if (!synthetic) prefs.edit { putString(KEY_LAST_ACCOUNT, account.accountKey) }
        _state.value = SessionState.SignedIn(account, synthetic)
        refreshAccounts()
    }

    private fun closeSession() {
        _engine.value?.close()
        _engine.value = null
        _images.value?.shutdown()
        _images.value = null
        ImageSizeMemo.clear()
        database?.close()
        database = null
    }

    private suspend fun refreshAccounts() {
        msal?.let { _accounts.value = runCatching { it.cachedAccounts() }.getOrDefault(emptyList()) }
    }

    // ---------------- Actions ----------------

    /** Interactive sign-in (also "add account"). */
    fun signIn(activity: Activity, selectAccount: Boolean = false) {
        val service = msal ?: return
        viewModelScope.launch {
            try {
                startSession(service.signIn(activity, null, selectAccount), service, teamsApp.httpClient, synthetic = false)
            } catch (e: Exception) {
                fail(e)
            }
        }
    }

    /** Renews sign-in after a claims challenge / revoked session, then resumes syncing. */
    fun renewSignIn(activity: Activity) {
        val service = msal ?: return
        val current = engine.value ?: return
        viewModelScope.launch {
            try {
                service.signIn(activity, current.authChallenge.value?.claims)
                current.resumeAfterSignIn()
            } catch (e: Exception) {
                fail(e)
            }
        }
    }

    fun switchAccount(activity: Activity, target: AccountInfo) {
        val service = msal ?: return
        val active = (state.value as? SessionState.SignedIn)?.account
        if (active?.homeAccountId == target.homeAccountId) return
        viewModelScope.launch {
            try {
                val silent = service.switchTo(target.homeAccountId)
                val info = silent ?: service.signIn(activity)
                startSession(info, service, teamsApp.httpClient, synthetic = false)
            } catch (e: Exception) {
                fail(e)
            }
        }
    }

    /** Signs out: removes the MSAL tokens and wipes this account's encrypted cache. */
    fun signOut() {
        val current = (state.value as? SessionState.SignedIn) ?: return
        viewModelScope.launch {
            closeSession()
            AccountCacheFiles.delete(teamsApp.databaseDirectory, current.account)
            if (current.synthetic) {
                // Preview has no sign-in: wipe and start again with a cold cache.
                startSession(current.account, DevPreviewSupport.tokens, DevPreviewSupport.httpClient(devIncomingSeconds), synthetic = true)
                return@launch
            }
            try {
                msal?.signOut(current.account.homeAccountId)
            } catch (e: Exception) {
                if (e is CancellationException) throw e
            }
            prefs.edit { remove(KEY_LAST_ACCOUNT) }
            refreshAccounts()
            _state.value = SessionState.SignedOut()
        }
    }

    fun refresh() {
        engine.value?.wake()
    }

    fun clearNotice() {
        _notice.value = null
    }

    private fun fail(e: Exception) {
        if (e is CancellationException) {
            _notice.value = "Sign-in cancelled."
            if (_state.value is SessionState.Loading) _state.value = SessionState.SignedOut()
            return
        }
        val message = describe(e)
        if (_state.value is SessionState.SignedIn) _notice.value = message else _state.value = SessionState.SignedOut(message)
    }

    /** Never includes tokens or tenant data: only the error code. */
    private fun describe(e: Exception): String =
        if (e is MsalException) "Sign-in failed (${e.errorCode})." else "Sign-in failed (${e.javaClass.simpleName})."

    override fun onCleared() {
        database?.close()
    }

    class Factory(private val app: Application, private val mode: AppMode, private val devIncomingSeconds: Int = 0) : ViewModelProvider.Factory {
        @Suppress("UNCHECKED_CAST")
        override fun <T : ViewModel> create(modelClass: Class<T>): T = SessionViewModel(app, mode, devIncomingSeconds) as T
    }

    companion object {
        private const val KEY_LAST_ACCOUNT = "lastAccountKey"

        /**
         * Debug builds default to the synthetic preview when no client id is configured (so the emulator demo works without a tenant);
         * `devPreview=true|false` as an intent extra overrides that. Release builds never use the preview.
         */
        fun resolveMode(devPreviewExtra: Boolean?, clientId: String, tenantId: String, devPreviewAvailable: Boolean): AppMode {
            val configured = AppConfigLoader.isConfigured(clientId, tenantId)
            return when {
                devPreviewAvailable && devPreviewExtra == true -> AppMode.DevPreview
                devPreviewAvailable && devPreviewExtra == null && !configured -> AppMode.DevPreview
                configured -> AppMode.Real
                else -> AppMode.NotConfigured
            }
        }
    }
}

