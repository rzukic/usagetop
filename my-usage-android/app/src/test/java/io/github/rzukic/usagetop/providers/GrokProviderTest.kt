package io.github.rzukic.usagetop.providers

import io.github.rzukic.usagetop.auth.DeviceLogin
import io.github.rzukic.usagetop.data.ProviderId
import io.github.rzukic.usagetop.data.UsageState
import io.github.rzukic.usagetop.data.UsageWindow
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.InetAddress
import java.net.ServerSocket
import java.time.Duration
import java.time.Instant
import kotlin.concurrent.thread

/** The twin of GrokProviderTests in the C# suite. */
class GrokProviderTest {

    private val now = Instant.parse("2027-01-02T12:00:00Z")
    private val reset = Instant.parse("2027-01-07T18:34:37.388Z")

    /** What a fresh subscription really answered: no creditUsagePercent at all. */
    private fun fresh() = JSONObject(
        """
        {"currentPeriod":{"type":"USAGE_PERIOD_TYPE_WEEKLY","start":"2026-12-31T18:34:37.388+00:00","end":"2027-01-07T18:34:37.388+00:00"},
         "isUnifiedBillingUser":true,"billingPeriodEnd":"2027-01-07T18:34:37.388+00:00"}
        """,
    )

    @Test
    fun `the used share becomes what is left of the week`() {
        assertEquals(UsageWindow("Weekly", 57.5f, reset), GrokProvider.window(fresh().put("creditUsagePercent", 42.5), now))
    }

    @Test
    fun `nothing reported in a running period is nothing used`() {
        assertEquals(UsageWindow("Weekly", 100f, reset), GrokProvider.window(fresh(), now))
    }

    @Test
    fun `nothing reported outside a running period is unknown, not full`() {
        assertNull(GrokProvider.window(fresh(), reset))
        assertNull(GrokProvider.window(fresh(), now.minus(Duration.ofDays(7))))
        assertNull(GrokProvider.window(JSONObject("""{"billingPeriodEnd":"2027-01-07T18:34:37Z"}"""), now))
        assertNull(GrokProvider.window(fresh().put("creditUsagePercent", "lots"), now))
    }

    @Test
    fun `a monthly period says so`() {
        val monthly = fresh().apply { getJSONObject("currentPeriod").put("type", "USAGE_PERIOD_TYPE_MONTHLY") }
        assertEquals("Monthly", GrokProvider.window(monthly, now)?.label)
    }

    @Test
    fun `a lapsed token is reported as rejected, so it gets renewed`() {
        ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { server ->
            thread(isDaemon = true) {
                server.accept().use { client ->
                    client.getInputStream().bufferedReader().run { while (!readLine().isNullOrEmpty()) Unit }
                    client.getOutputStream().write("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".toByteArray())
                }
            }
            val usage = runBlocking { GrokProvider("http://127.0.0.1:${server.localPort}").read("old") }
            assertEquals(UsageState.ERROR, usage.state)
            assertTrue(usage.rejected)
        }
    }

    @Test
    fun `an approved code keeps what renews it, and only for a provider that renews`() {
        val answer = JSONObject("""{"access_token":"a","refresh_token":"r","expires_in":21600}""")

        assertEquals(
            DeviceLogin.Session("a", "r", 1_000L + 21_600_000L),
            DeviceLogin.session(DeviceLogin.forProvider(ProviderId.GROK)!!, answer, 1_000L),
        )
        assertEquals(
            DeviceLogin.Session("a", null, 0L),
            DeviceLogin.session(DeviceLogin.forProvider(ProviderId.MUSE)!!, answer, 1_000L),
        )
        assertNull(DeviceLogin.forProvider(ProviderId.CLAUDE))
    }
}
