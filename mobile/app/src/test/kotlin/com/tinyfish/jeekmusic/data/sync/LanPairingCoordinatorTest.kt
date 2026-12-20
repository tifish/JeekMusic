package com.tinyfish.jeekmusic.data.sync

import com.jeektools.sync.DiscoveredLanServer
import com.jeektools.sync.LanServerIdentity
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class LanPairingCoordinatorTest {
    private val sampleServer = DiscoveredLanServer(
        serverId = "srv-1",
        name = "Studio-PC",
        fingerprint = "A".repeat(64),
        port = 39843,
        hosts = listOf("192.168.1.50:39843"),
    )

    @Test
    fun foregroundDiscoveryPromptsUserWithoutAutoConnectingAndRespectsCooldown() = runTest {
        var now = 10_000L
        var startCalls = 0
        val ignored = mutableListOf<LanServerIdentity>()
        val coordinator = LanPairingCoordinator(
            scope = this,
            isLanNetworkAvailable = { true },
            knownServers = { emptyList() },
            ignoredServers = { ignored },
            onIgnoreServer = { ignored += LanServerIdentity(it.serverId, it.fingerprint) },
            onClearIgnoredServers = { ignored.clear() },
            discover = { _, _, _ -> listOf(sampleServer) },
            startSession = {
                startCalls++
                ActiveLanPairSession(it, "s1", "sec1", "42", System.currentTimeMillis() + 60_000L)
            },
            pollStatus = { LanPairStatusPoll("approved", pairing = JSONObject().put("token", "t")) },
            cancelSession = {},
            onApproved = { _, _ -> },
            clockMs = { now },
            initialCooldownMs = 300_000L,
        )

        coordinator.onForeground()
        advanceUntilIdle()

        // Must prompt user first — NEVER auto-initiate connection request.
        assertEquals(0, startCalls)
        val prompt = coordinator.uiState.value as LanPairingUiState.PromptConnect
        assertEquals("Studio-PC", prompt.server.name)

        // Dismissing and re-entering foreground within cooldown skips auto-check.
        coordinator.dismissPrompt()
        coordinator.onForeground()
        advanceUntilIdle()
        assertEquals(1, coordinator.autoCheckCount)
        assertEquals(1, coordinator.cooldownSkipCount)
        assertEquals(LanPairingUiState.Idle, coordinator.uiState.value)

        // Ignoring persists and suppresses future prompts even after cooldown expires.
        now += 300_000L
        coordinator.onForeground()
        advanceUntilIdle()
        assertTrue(coordinator.uiState.value is LanPairingUiState.PromptConnect)
        coordinator.ignoreServer(sampleServer)
        now += 300_000L
        coordinator.onForeground()
        advanceUntilIdle()
        assertEquals(LanPairingUiState.Idle, coordinator.uiState.value)
    }

    @Test
    fun confirmConnectApprovesAndWrongCodeSurfacesError() = runTest {
        var approvedToken = ""
        var nextStatus = LanPairStatusPoll("rejected", reason = "wrong_code")
        val coordinator = LanPairingCoordinator(
            scope = this,
            isLanNetworkAvailable = { true },
            knownServers = { emptyList() },
            ignoredServers = { emptyList() },
            onIgnoreServer = {},
            onClearIgnoredServers = {},
            discover = { _, _, _ -> listOf(sampleServer) },
            startSession = { ActiveLanPairSession(it, "s1", "sec1", "73", System.currentTimeMillis() + 60_000L) },
            pollStatus = { nextStatus },
            cancelSession = {},
            onApproved = { _, payload -> approvedToken = payload.optString("token") },
            clockMs = { 10_000L },
        )

        coordinator.confirmConnect(sampleServer)
        advanceUntilIdle()
        val err = coordinator.uiState.value as LanPairingUiState.ResultError
        assertEquals("wrong_code", err.reasonCode)

        nextStatus = LanPairStatusPoll("approved", pairing = JSONObject().put("token", "tok123"))
        coordinator.confirmConnect(sampleServer)
        advanceUntilIdle()
        assertEquals("tok123", approvedToken)
        assertEquals(LanPairingUiState.Idle, coordinator.uiState.value)
    }
}
