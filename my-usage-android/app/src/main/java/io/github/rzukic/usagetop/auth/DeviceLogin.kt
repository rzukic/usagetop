package io.github.rzukic.usagetop.auth

import io.github.rzukic.usagetop.data.Credentials
import io.github.rzukic.usagetop.data.ProviderId
import io.github.rzukic.usagetop.net.Http
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.URLEncoder

/**
 * Device-authorization sign-in, the flow the Muse Code and Grok CLIs use: the
 * app asks the provider for a short code, the browser approves it, and the app
 * polls until a token appears.
 *
 * Nothing is caught on a socket here, so this is separate from [OAuthFlow] --
 * there is no redirect URI and no PKCE. Muse's token is the same long-lived one
 * its CLI stores, so there is nothing to refresh; Grok's lasts six hours and is
 * renewed by [TokenRefresher].
 */
object DeviceLogin {

    /** Where a provider hands out device codes, and to which client. */
    enum class Client(
        val providerId: ProviderId,
        val startUrl: String,
        val tokenUrl: String,
        val clientId: String,
        val scopes: String? = null,
    ) {
        /** The Muse Code CLI's own public client. */
        MUSE(
            ProviderId.MUSE,
            startUrl = "https://auth.meta.com/oidc/device/authorization/",
            tokenUrl = "https://auth.meta.com/oidc/device/token/",
            clientId = "1031625952748946",
        ),
        GROK(
            ProviderId.GROK,
            startUrl = "https://auth.x.ai/oauth2/device/code",
            tokenUrl = OAuthConfig.GROK.tokenUrl,
            clientId = OAuthConfig.GROK.clientId,
            scopes = OAuthConfig.GROK.scopes,
        ),
    }

    /** The provider's device sign-in, or null when it has none. */
    fun forProvider(id: ProviderId): Client? = Client.values().firstOrNull { it.providerId == id }

    /** What an approved code is worth. [refresh] is null for a token that does not lapse. */
    data class Session(val access: String, val refresh: String?, val expiresAt: Long)

    data class Started(
        val deviceCode: String,
        val userCode: String,
        val verificationUrl: String,
        val intervalSeconds: Long,
        val expiresInSeconds: Long,
    )

    /** Asks the provider for a code to show the user. */
    suspend fun start(client: Client): Started = withContext(Dispatchers.IO) {
        val response = Http.postForm(
            client.startUrl,
            HEADERS,
            form(*listOfNotNull("client_id" to client.clientId, client.scopes?.let { "scope" to it }).toTypedArray()),
        )

        if (response.code !in 200..299) {
            throw IllegalStateException("Sign-in could not be started (HTTP ${response.code})")
        }

        val json = JSONObject(response.body)
        val deviceCode = json.optString("device_code")
        val userCode = json.optString("user_code")
        val url = json.optString("verification_uri_complete")
            .ifBlank { json.optString("verification_uri") }

        if (deviceCode.isBlank() || userCode.isBlank() || url.isBlank()) {
            throw IllegalStateException("Sign-in response was incomplete")
        }

        Started(
            deviceCode = deviceCode,
            userCode = userCode,
            verificationUrl = url,
            intervalSeconds = json.optLong("interval", 5L).coerceAtLeast(1L),
            expiresInSeconds = json.optLong("expires_in", 900L).coerceIn(60L, 1800L),
        )
    }

    /** Polls until the browser approves the code, then returns the session. */
    suspend fun awaitSession(client: Client, started: Started): Session = withContext(Dispatchers.IO) {
        var interval = started.intervalSeconds
        val deadline = System.currentTimeMillis() + started.expiresInSeconds * 1000

        while (System.currentTimeMillis() < deadline) {
            delay(interval * 1000)

            val response = Http.postForm(
                client.tokenUrl,
                HEADERS,
                form(
                    "grant_type" to GRANT_TYPE,
                    "device_code" to started.deviceCode,
                    "client_id" to client.clientId,
                ),
            )

            if (response.code in 200..299) {
                return@withContext session(client, JSONObject(response.body), System.currentTimeMillis())
            }

            when (errorOf(response.body)) {
                "authorization_pending" -> Unit
                "slow_down" -> interval += 5
                "access_denied" -> throw IllegalStateException("Sign-in was denied")
                "expired_token" -> throw IllegalStateException("The code expired")
                else -> throw IllegalStateException("Sign-in failed (HTTP ${response.code})")
            }
        }

        throw IllegalStateException("Sign-in timed out")
    }

    /** Reads an approval. Only a provider whose tokens are renewed gets a refresh token kept. */
    internal fun session(client: Client, json: JSONObject, now: Long): Session {
        val access = json.optString("access_token")
        if (access.isBlank()) throw IllegalStateException("Sign-in returned no token")
        if (OAuthConfig.forProvider(client.providerId) == null) return Session(access, null, 0L)

        val lasts = json.optLong("expires_in", 0L)
        return Session(
            access = access,
            refresh = json.optString("refresh_token").takeIf { it.isNotBlank() },
            expiresAt = if (lasts > 0L) now + lasts * 1000 else 0L,
        )
    }

    /** Puts an approved session on file, in place of whatever was there before. */
    fun store(client: Client, credentials: Credentials, session: Session) {
        if (session.refresh == null) {
            credentials.setManualToken(client.providerId, session.access)
        } else {
            credentials.setSession(client.providerId, session.access, session.refresh, session.expiresAt, null)
        }
    }

    private fun errorOf(body: String): String =
        runCatching { JSONObject(body).optString("error") }.getOrDefault("")

    private fun form(vararg pairs: Pair<String, String>): String =
        pairs.joinToString("&") { (name, value) ->
            "$name=${URLEncoder.encode(value, "UTF-8")}"
        }

    private val HEADERS = mapOf("Accept" to "application/json")

    private const val GRANT_TYPE = "urn:ietf:params:oauth:grant-type:device_code"
}
