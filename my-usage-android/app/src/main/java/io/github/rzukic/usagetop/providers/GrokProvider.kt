package io.github.rzukic.usagetop.providers

import io.github.rzukic.usagetop.data.Credentials
import io.github.rzukic.usagetop.data.ProviderId
import io.github.rzukic.usagetop.data.ProviderUsage
import io.github.rzukic.usagetop.data.UsageState
import io.github.rzukic.usagetop.data.UsageWindow
import io.github.rzukic.usagetop.net.Http
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.time.Instant

/**
 * Grok's credits, read from the endpoint the Grok CLI's own `/usage` asks. The
 * Grok app, Grok Build and Grok Bot spend one allowance, a weekly one on the
 * plans seen so far, whether it came with SuperGrok or with X Premium.
 *
 * The twin of the Windows app's and the server's GrokProvider.cs.
 */
class GrokProvider(private val origin: String = "https://cli-chat-proxy.grok.com") : UsageProvider {

    override val id = ProviderId.GROK

    override suspend fun fetch(credentials: Credentials): ProviderUsage {
        val token = credentials.token(id)
            ?: return ProviderUsage(id, UsageState.NOT_CONFIGURED, message = "Not signed in")
        return read(token)
    }

    internal suspend fun read(token: String): ProviderUsage = withContext(Dispatchers.IO) {
        val headers = mapOf(
            "Authorization" to "Bearer $token",
            "x-xai-token-auth" to "xai-grok-cli",
            "Accept" to "application/json",
        )

        val response = try {
            Http.get("$origin/v1/billing?format=credits", headers)
        } catch (t: Throwable) {
            return@withContext networkError(id, t)
        }
        if (response.code != 200) return@withContext httpError(id, response.code)

        val config = runCatching { JSONObject(response.body) }.getOrNull()?.optJSONObject("config")
            ?: return@withContext ProviderUsage(id, UsageState.ERROR, message = "Unexpected response")

        // Not a refusal: the last reading stands in until there is a figure.
        val window = window(config, Instant.now())
            ?: return@withContext ProviderUsage(id, UsageState.ERROR, message = "No usage reported", transient = true)

        ProviderUsage(id, UsageState.OK, windows = listOf(window), plan = plan(headers))
    }

    /**
     * The plan as xAI names it, which is "SuperGrok" for X Premium as well. It
     * decorates the card, so not getting it is no reason to lose the reading.
     */
    private fun plan(headers: Map<String, String>): String? = runCatching {
        val response = Http.get("$origin/v1/settings", headers)
        if (response.code != 200) return null
        val root = JSONObject(response.body)
        if (root.isNull(PLAN)) null else root.optString(PLAN).trim().ifEmpty { null }
    }.getOrNull()

    companion object {
        private const val PLAN = "subscription_tier_display"
        private const val USED = "creditUsagePercent"

        /**
         * The allowance, or null when the answer does not say how much of it went.
         *
         * `creditUsagePercent` is missing while nothing has been used, as protobuf's
         * JSON leaves zeros out. xAI does not document that, so a missing figure
         * only counts as zero inside a period that is running now; anywhere else it
         * is unknown, and a full allowance would be made up. One that is there but
         * is not a number is unknown too.
         */
        internal fun window(config: JSONObject, now: Instant): UsageWindow? {
            val period = config.optJSONObject("currentPeriod")
            val start = parseInstant(period?.optString("start"))
            val end = parseInstant(period?.optString("end"))

            var used = config.optDouble(USED, Double.NaN)
            if (used.isNaN() || used.isInfinite()) {
                val running = start != null && end != null && !start.isAfter(now) && now.isBefore(end)
                if (!config.isNull(USED) || !running) return null
                used = 0.0
            }

            val monthly = period?.optString("type").orEmpty().contains("MONTHLY", ignoreCase = true)
            return UsageWindow(
                label = if (monthly) "Monthly" else "Weekly",
                remainingPercent = (100.0 - used).coerceIn(0.0, 100.0).toFloat(),
                resetAt = end ?: parseInstant(config.optString("billingPeriodEnd")),
            )
        }
    }
}
