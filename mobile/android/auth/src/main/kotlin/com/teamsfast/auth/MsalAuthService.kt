package com.teamsfast.auth

import android.app.Activity
import android.content.Context
import com.microsoft.identity.client.AcquireTokenParameters
import com.microsoft.identity.client.AcquireTokenSilentParameters
import com.microsoft.identity.client.AuthenticationCallback
import com.microsoft.identity.client.IAccount
import com.microsoft.identity.client.IAuthenticationResult
import com.microsoft.identity.client.IMultipleAccountPublicClientApplication
import com.microsoft.identity.client.IPublicClientApplication
import com.microsoft.identity.client.Logger
import com.microsoft.identity.client.Prompt
import com.microsoft.identity.client.PublicClientApplication
import com.microsoft.identity.client.claims.ClaimsRequest
import com.microsoft.identity.client.exception.MsalClientException
import com.microsoft.identity.client.exception.MsalException
import com.microsoft.identity.client.exception.MsalServiceException
import com.microsoft.identity.client.exception.MsalUiRequiredException
import com.teamsfast.core.auth.AccessTokenProvider
import com.teamsfast.core.auth.AuthenticationRequiredException
import com.teamsfast.core.config.AppConfig
import com.teamsfast.core.model.AccountInfo
import java.io.File
import java.io.IOException
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext

/**
 * Microsoft Entra ID authentication (public client, authorization code + PKCE via MSAL Android, multiple-account mode, system browser).
 * The token cache is MSAL's own (encrypted with an Android Keystore key by the library); tokens are never stored or logged by the app.
 * Port of the desktop `AuthService`: silent restore, interactive sign-in with claims challenges, silent refresh with
 * [AuthenticationRequiredException], account switching and sign-out.
 *
 * NOT verified against a real tenant in M1 (no tenant available to the build); see the milestone notes.
 */
class MsalAuthService(
    context: Context,
    private val config: AppConfig,
    private val redirectUri: String,
) : AccessTokenProvider {
    private val appContext = context.applicationContext
    private val gate = Mutex()
    private val interactiveGate = Mutex()
    private var app: IMultipleAccountPublicClientApplication? = null
    private var current: IAccount? = null

    private val _account = MutableStateFlow<AccountInfo?>(null)

    /** The active account, or null when signed out. */
    val account: StateFlow<AccountInfo?> = _account.asStateFlow()

    private val scopes: List<String> get() = config.scopes

    suspend fun initialize() {
        gate.withLock {
            if (app != null) return
            Logger.getInstance().apply {
                setLogLevel(Logger.LogLevel.ERROR)
                setEnablePII(false)
                setEnableLogcatLog(false)
            }
            val file = File(appContext.noBackupFilesDir, "msal_config.json")
            withContext(Dispatchers.IO) { file.writeText(MsalConfig.toJson(config, redirectUri)) }
            app = suspendCancellableCoroutine { cont ->
                PublicClientApplication.createMultipleAccountPublicClientApplication(
                    appContext,
                    file,
                    object : IPublicClientApplication.IMultipleAccountApplicationCreatedListener {
                        override fun onCreated(application: IMultipleAccountPublicClientApplication) = cont.resume(application)
                        override fun onError(exception: MsalException) = cont.resumeWithException(exception)
                    },
                )
            }
        }
    }

    /** Accounts with tokens in MSAL's local cache (for account switching). */
    suspend fun cachedAccounts(): List<AccountInfo> = withContext(Dispatchers.IO) { pca().accounts.map(::toInfo) }

    /** Restores a session silently. Returns null when interactive sign-in is required. */
    suspend fun tryRestore(preferredAccountKey: String?): AccountInfo? {
        val accounts = withContext(Dispatchers.IO) { pca().accounts }
        val account = accounts.firstOrNull { toInfo(it).accountKey == preferredAccountKey }
            ?: accounts.firstOrNull { it.tenantId.equals(config.tenantId, ignoreCase = true) }
            ?: accounts.firstOrNull()
            ?: return null
        return try {
            val result = acquireSilent(account, null, false)
            setAccount(result.account)
        } catch (_: MsalUiRequiredException) {
            current = account
            null
        }
    }

    /** Interactive sign-in through Custom Tabs. Supports MFA, Conditional Access and claims challenges. */
    suspend fun signIn(activity: Activity, claims: String? = null, selectAccount: Boolean = false): AccountInfo =
        interactiveGate.withLock {
            val application = pca()
            val active = current
            val result = suspendCancellableCoroutine<IAuthenticationResult> { cont ->
                val builder = AcquireTokenParameters.Builder()
                    .startAuthorizationFromActivity(activity)
                    .withScopes(scopes)
                    .withCallback(object : AuthenticationCallback {
                        override fun onSuccess(authenticationResult: IAuthenticationResult) = cont.resume(authenticationResult)
                        override fun onError(exception: MsalException) = cont.resumeWithException(exception)
                        override fun onCancel() = cont.resumeWithException(CancellationException("Sign-in cancelled."))
                    })
                if (!claims.isNullOrEmpty()) builder.withClaims(ClaimsRequest.getClaimsRequestFromJsonString(claims))
                if (active != null && !selectAccount) builder.withLoginHint(active.username) else builder.withPrompt(Prompt.SELECT_ACCOUNT)
                application.acquireToken(builder.build())
            }
            setAccount(result.account)
        }

    /** Switches to another cached account (silently); returns null when interaction is needed. */
    suspend fun switchTo(homeAccountId: String): AccountInfo? {
        val account = withContext(Dispatchers.IO) { pca().accounts }.firstOrNull { toInfo(it).homeAccountId == homeAccountId } ?: return null
        return try {
            setAccount(acquireSilent(account, null, false).account)
        } catch (_: MsalUiRequiredException) {
            current = account
            _account.value = toInfo(account)
            null
        }
    }

    /** Removes the account's tokens from MSAL's cache. The caller wipes the account's cached data. */
    suspend fun signOut(homeAccountId: String?) {
        val application = pca()
        withContext(Dispatchers.IO) {
            application.accounts.filter { homeAccountId == null || toInfo(it).homeAccountId == homeAccountId }.forEach { application.removeAccount(it) }
        }
        if (homeAccountId == null || _account.value?.homeAccountId == homeAccountId) {
            current = null
            _account.value = null
        }
    }

    /** Silent token acquisition with automatic refresh. Throws [AuthenticationRequiredException] when the user must interact. */
    override suspend fun getAccessToken(claims: String?, forceRefresh: Boolean): String {
        val account = current ?: throw AuthenticationRequiredException("Not signed in.")
        try {
            return acquireSilent(account, claims, forceRefresh).accessToken
        } catch (e: MsalUiRequiredException) {
            throw AuthenticationRequiredException("Your session needs to be renewed. Please sign in again.", claims, e)
        } catch (e: MsalServiceException) {
            if (e.errorCode == "invalid_grant") {
                throw AuthenticationRequiredException("Your session was revoked or expired. Please sign in again.", claims, e)
            }
            throw IOException("Token service unavailable (${e.errorCode}).", e)
        } catch (e: MsalClientException) {
            throw IOException("Token acquisition failed (${e.errorCode}).", e)
        }
    }

    private suspend fun acquireSilent(account: IAccount, claims: String?, forceRefresh: Boolean): IAuthenticationResult =
        withContext(Dispatchers.IO) {
            val builder = AcquireTokenSilentParameters.Builder()
                .forAccount(account)
                .fromAuthority(account.authority)
                .withScopes(scopes)
                .forceRefresh(forceRefresh)
            if (!claims.isNullOrEmpty()) builder.withClaims(ClaimsRequest.getClaimsRequestFromJsonString(claims))
            pca().acquireTokenSilent(builder.build())
        }

    private fun pca(): IMultipleAccountPublicClientApplication =
        app ?: throw IllegalStateException("MsalAuthService.initialize() must be called first.")

    private fun setAccount(account: IAccount): AccountInfo {
        current = account
        return toInfo(account).also { _account.value = it }
    }

    private fun toInfo(a: IAccount): AccountInfo {
        val tenant = a.tenantId.orEmpty()
        val oid = a.id.orEmpty().substringBefore('.')
        val home = if ('.' in a.id.orEmpty()) a.id else "$oid.$tenant"
        return AccountInfo(home, tenant, oid, a.username.orEmpty(), a.claims?.get("name") as? String)
    }
}
