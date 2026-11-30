package com.d365fo.mobileops.security

import com.d365fo.mobileops.data.remote.interceptor.AuthInterceptor
import com.d365fo.mobileops.data.remote.interceptor.NotAuthenticatedException
import com.d365fo.mobileops.data.remote.interceptor.TokenUnreachableException
import com.d365fo.mobileops.data.security.CompanyProvider
import com.d365fo.mobileops.data.security.ConnectionSettings
import com.d365fo.mobileops.data.security.DeviceDeactivation
import com.d365fo.mobileops.data.security.DeviceKey
import com.d365fo.mobileops.data.security.MiddlewareGateway
import com.d365fo.mobileops.data.security.SecureStore
import com.d365fo.mobileops.data.security.TenantConfig
import com.d365fo.mobileops.data.security.TokenServiceClient
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import com.google.common.truth.Truth.assertThat
import io.mockk.coEvery
import io.mockk.coVerify
import io.mockk.every
import io.mockk.just
import io.mockk.mockk
import io.mockk.Runs
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.runBlocking
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import org.junit.jupiter.api.AfterEach
import org.junit.jupiter.api.Test
import org.junit.jupiter.api.assertThrows
import javax.inject.Provider

/**
 * The app talks only to the middleware (decision, 1 Dec 2026): no session means no call at all -
 * never a direct one to D365FO - and a DEVICE_INACTIVE refusal wipes the device.
 */
class MiddlewareOnlyTest {

    private val server = MockWebServer().apply { start() }
    private val middleware = "https://${server.hostName}"

    private val tenant = MutableStateFlow(
        TenantConfig(label = "DEV", resourceUrl = "https://contoso.operations.dynamics.com", tokenServiceUrl = middleware),
    )
    private val settings = mockk<ConnectionSettings> { every { tenant } returns this@MiddlewareOnlyTest.tenant }
    private val deviceKey = mockk<DeviceKey> {
        every { exists(any()) } returns true
        every { sign(any(), any()) } returns "signature"
    }
    private val secureStore = mockk<SecureStore> { every { deviceId() } returns "device-1" }
    private val deactivation = mockk<DeviceDeactivation> { coEvery { wipe(any()) } just Runs }
    private val tokenService = mockk<TokenServiceClient>()

    private val gateway = MiddlewareGateway(
        tokenService, settings, deviceKey, secureStore, Provider { deactivation }, CoroutineScope(Dispatchers.Unconfined),
    )
    private val client = OkHttpClient.Builder()
        .addInterceptor(AuthInterceptor(CompanyProvider { "bsp" }, Provider { gateway }))
        .build()

    @AfterEach
    fun stop() = runCatching { server.shutdown() }.let { }

    private fun call(path: String = "/api/services/HSMobileOpsServiceGroup/HSMobileOpsMenuSvc/getMenu") =
        client.newCall(Request.Builder().url(server.url(path)).build()).execute()

    private fun refuse(status: Int, code: String) {
        coEvery { tokenService.session(any(), any()) } returns TokenServiceClient.Answer.Refused(status, code, "refused", null)
    }

    @Test
    fun `the gateway roots are always the middleware`() {
        assertThat(gateway.servicesRoot()).isEqualTo("$middleware/api/services/")
        assertThat(gateway.odataRoot()).isEqualTo("$middleware/api/data/")
    }

    @Test
    fun `without a middleware there is no root and no session - never D365FO`() {
        tenant.value = tenant.value.copy(tokenServiceUrl = "")
        assertThat(gateway.servicesRoot()).isEmpty()
        assertThat(gateway.odataRoot()).isEmpty()
        val session = runBlocking { gateway.session() }
        assertThat((session as NetworkResult.Error).failure).isInstanceOf(AppFailure.Authentication::class.java)
        coVerify(exactly = 0) { tokenService.session(any(), any()) }
    }

    @Test
    fun `a call to any other host is refused before it leaves the device`() {
        tenant.value = tenant.value.copy(tokenServiceUrl = "https://middleware.example.net")
        assertThrows<NotAuthenticatedException> { call("/data/ReleasedProductsV2") }
        assertThat(server.requestCount).isEqualTo(0)
        coVerify(exactly = 0) { tokenService.session(any(), any()) }
    }

    @Test
    fun `no session means no call`() {
        refuse(401, "BAD_SIGNATURE")
        assertThrows<NotAuthenticatedException> { call() }
        assertThat(server.requestCount).isEqualTo(0)
    }

    @Test
    fun `an unreachable middleware fails as offline, with no call`() {
        coEvery { tokenService.session(any(), any()) } returns TokenServiceClient.Answer.NoConnection(java.net.UnknownHostException("no dns"))
        assertThrows<TokenUnreachableException> { call() }
        assertThat(server.requestCount).isEqualTo(0)
    }

    @Test
    fun `with a session the call goes to the gateway, carrying it`() {
        coEvery { tokenService.session(any(), any()) } returns
            TokenServiceClient.Answer.Ok(TokenServiceClient.SessionResponse(session = "s-123", expiresIn = 3600))
        server.enqueue(MockResponse().setBody("{}"))
        call().close()
        val sent = server.takeRequest()
        assertThat(sent.getHeader("Authorization")).isEqualTo("Bearer s-123")
        assertThat(sent.getHeader("X-Company")).isEqualTo("bsp")
    }

    @Test
    fun `DEVICE_INACTIVE from the session request wipes the device`() {
        refuse(403, MiddlewareGateway.DEVICE_INACTIVE)
        val session = runBlocking { gateway.session() }
        assertThat((session as NetworkResult.Error).failure.message).isEqualTo(DeviceDeactivation.MESSAGE)
        coVerify(exactly = 1) { deactivation.wipe(saveFirst = false) }
    }

    @Test
    fun `a gateway 403 with DEVICE_INACTIVE wipes the device`() {
        coEvery { tokenService.session(any(), any()) } returns
            TokenServiceClient.Answer.Ok(TokenServiceClient.SessionResponse(session = "s-123", expiresIn = 3600))
        server.enqueue(
            MockResponse().setResponseCode(403)
                .setBody("""{"Success":false,"ErrorCode":"DEVICE_INACTIVE","Message":"This device has been deactivated."}"""),
        )
        call().use { assertThat(it.code).isEqualTo(403) }
        coVerify(exactly = 1) { deactivation.wipe(saveFirst = false) }
    }

    @Test
    fun `another gateway 403 does not wipe the device`() {
        coEvery { tokenService.session(any(), any()) } returns
            TokenServiceClient.Answer.Ok(TokenServiceClient.SessionResponse(session = "s-123", expiresIn = 3600))
        server.enqueue(MockResponse().setResponseCode(403).setBody("""{"ErrorCode":"UNKNOWN_ENVIRONMENT"}"""))
        call().close()
        coVerify(exactly = 0) { deactivation.wipe(any()) }
    }
}
