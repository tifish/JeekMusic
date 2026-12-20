package com.tinyfish.jeekmusic.data.sync

import android.os.SystemClock
import com.jeektools.sync.DiscoveredLanServer
import com.jeektools.sync.LanDiscoveryCooldownGate
import com.jeektools.sync.LanServerIdentity
import com.jeektools.sync.filterDiscoverableLanServers
import java.net.InetAddress
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONObject

sealed interface LanPairingUiState {
    data object Idle : LanPairingUiState
    data class PromptConnect(
        val server: DiscoveredLanServer,
        val alreadyPairedOther: Boolean,
    ) : LanPairingUiState

    data class Requesting(val server: DiscoveredLanServer) : LanPairingUiState

    data class WaitingDesktopConfirm(
        val server: DiscoveredLanServer,
        val code: String,
        val remainingSeconds: Int,
    ) : LanPairingUiState

    data class ResultError(
        val server: DiscoveredLanServer,
        val reasonCode: String,
        val message: String,
    ) : LanPairingUiState
}

data class ActiveLanPairSession(
    val server: DiscoveredLanServer,
    val sessionId: String,
    val pollSecret: String,
    val code: String,
    val expiresAtMs: Long,
)

data class LanPairStatusPoll(
    val status: String,
    val reason: String? = null,
    val expiresAtMs: Long = 0L,
    val pairing: JSONObject? = null,
)

/**
 * Coordinates foreground LAN discovery (unpaired only, with cooldown), user-confirmed connection
 * prompts (never auto-requesting), ignored-server persistence, and 2-digit 3-choice confirmation pairing.
 */
class LanPairingCoordinator(
    private val scope: CoroutineScope,
    private val isLanNetworkAvailable: () -> Boolean,
    private val knownServers: () -> List<LanServerIdentity>,
    private val ignoredServers: () -> List<LanServerIdentity>,
    private val onIgnoreServer: (DiscoveredLanServer) -> Unit,
    private val onClearIgnoredServers: () -> Unit,
    private val discover: suspend (timeoutMs: Int, port: Int, target: InetAddress?) -> List<DiscoveredLanServer>,
    private val startSession: suspend (DiscoveredLanServer) -> ActiveLanPairSession,
    private val pollStatus: suspend (ActiveLanPairSession) -> LanPairStatusPoll?,
    private val cancelSession: suspend (ActiveLanPairSession) -> Unit,
    private val onApproved: suspend (DiscoveredLanServer, JSONObject) -> Unit,
    clockMs: () -> Long = { SystemClock.elapsedRealtime() },
    initialCooldownMs: Long = LanDiscoveryCooldownGate.DEFAULT_COOLDOWN_MS,
) {
    private val cooldownGate = LanDiscoveryCooldownGate(initialCooldownMs, clockMs)

    private val _uiState = MutableStateFlow<LanPairingUiState>(LanPairingUiState.Idle)
    val uiState: StateFlow<LanPairingUiState> = _uiState

    private val _isScanning = MutableStateFlow(false)
    val isScanning: StateFlow<Boolean> = _isScanning

    private val _lastScanEmpty = MutableStateFlow(false)
    val lastScanEmpty: StateFlow<Boolean> = _lastScanEmpty

    @Volatile
    private var activeSession: ActiveLanPairSession? = null
    private var scanJob: Job? = null
    private var pairingJob: Job? = null

    val autoCheckCount: Int get() = cooldownGate.checkCount
    val cooldownSkipCount: Int get() = cooldownGate.skipCount

    /**
     * Foreground hook: runs only when unpaired, on a local network, idle, and outside cooldown.
     * Discovered servers trigger [LanPairingUiState.PromptConnect] and wait for explicit user action.
     */
    fun onForeground(timeoutMs: Int = 1000, port: Int = LanDiscovery.DEFAULT_PORT, target: InetAddress? = null) {
        if (knownServers().isNotEmpty()) return
        if (!isLanNetworkAvailable()) return
        if (_uiState.value !is LanPairingUiState.Idle) return
        if (scanJob?.isActive == true) return
        if (!cooldownGate.tryAcquireAutoCheck()) return
        launchScan(manual = false, timeoutMs = timeoutMs, port = port, target = target)
    }

    /** Manual scan initiated by the user from Settings (works even if another PC is already paired). */
    fun scanManually(timeoutMs: Int = 1200, port: Int = LanDiscovery.DEFAULT_PORT, target: InetAddress? = null) {
        if (scanJob?.isActive == true) return
        if (_uiState.value is LanPairingUiState.Requesting || _uiState.value is LanPairingUiState.WaitingDesktopConfirm) return
        cooldownGate.markCheckedNow()
        launchScan(manual = true, timeoutMs = timeoutMs, port = port, target = target)
    }

    private fun launchScan(manual: Boolean, timeoutMs: Int, port: Int, target: InetAddress?) {
        scanJob = scope.launch {
            _isScanning.value = true
            _lastScanEmpty.value = false
            try {
                val raw = discover(timeoutMs, port, target)
                val known = knownServers()
                val ignored = ignoredServers()
                val candidates = filterDiscoverableLanServers(raw, known, ignored)
                val first = candidates.firstOrNull()
                if (first != null && _uiState.value is LanPairingUiState.Idle) {
                    _uiState.value = LanPairingUiState.PromptConnect(
                        server = first,
                        alreadyPairedOther = known.isNotEmpty(),
                    )
                } else if (manual) {
                    _lastScanEmpty.value = true
                }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                if (manual) _lastScanEmpty.value = true
            } finally {
                _isScanning.value = false
            }
        }
    }

    fun dismissPrompt() {
        if (_uiState.value is LanPairingUiState.PromptConnect) {
            _uiState.value = LanPairingUiState.Idle
        }
    }

    fun ignoreServer(server: DiscoveredLanServer) {
        onIgnoreServer(server)
        _uiState.value = LanPairingUiState.Idle
    }

    fun clearIgnoredServers() {
        onClearIgnoredServers()
        cooldownGate.reset()
        _lastScanEmpty.value = false
    }

    fun clearError() {
        if (_uiState.value is LanPairingUiState.ResultError) {
            _uiState.value = LanPairingUiState.Idle
        }
    }

    /** User explicitly confirmed connecting to [server]; initiates 2-digit 3-choice confirmation. */
    fun confirmConnect(server: DiscoveredLanServer) {
        pairingJob?.cancel()
        _uiState.value = LanPairingUiState.Requesting(server)
        pairingJob = scope.launch {
            var session: ActiveLanPairSession? = null
            try {
                session = startSession(server)
                activeSession = session
                while (isActive) {
                    val remaining = ((session.expiresAtMs - System.currentTimeMillis()) / 1000L).toInt().coerceAtLeast(0)
                    _uiState.value = LanPairingUiState.WaitingDesktopConfirm(
                        server = server,
                        code = session.code,
                        remainingSeconds = remaining,
                    )
                    val poll = pollStatus(session)
                    if (poll == null) {
                        _uiState.value = LanPairingUiState.ResultError(server, "expired", "expired")
                        return@launch
                    }
                    when (poll.status) {
                        "approved" -> {
                            val pairing = poll.pairing
                            if (pairing != null) {
                                onApproved(server, pairing)
                                _uiState.value = LanPairingUiState.Idle
                            } else {
                                _uiState.value = LanPairingUiState.ResultError(server, "invalid_response", "invalid_response")
                            }
                            return@launch
                        }
                        "rejected" -> {
                            val reason = poll.reason ?: "user_rejected"
                            _uiState.value = LanPairingUiState.ResultError(server, reason, reason)
                            return@launch
                        }
                        "expired" -> {
                            _uiState.value = LanPairingUiState.ResultError(server, "expired", "expired")
                            return@launch
                        }
                        "cancelled" -> {
                            _uiState.value = LanPairingUiState.Idle
                            return@launch
                        }
                        else -> {
                            val leftAfterPoll = ((poll.expiresAtMs - System.currentTimeMillis()) / 1000L).toInt().coerceAtLeast(0)
                            if (poll.expiresAtMs > 0L && leftAfterPoll <= 0) {
                                _uiState.value = LanPairingUiState.ResultError(server, "expired", "expired")
                                return@launch
                            }
                            delay(250L)
                        }
                    }
                }
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                val code = (e as? LanRemoteException)?.code ?: "network_error"
                _uiState.value = LanPairingUiState.ResultError(server, code, e.message ?: code)
            } finally {
                if (activeSession === session) activeSession = null
            }
        }
    }

    fun cancelPairing() {
        val current = activeSession
        activeSession = null
        pairingJob?.cancel()
        pairingJob = null
        _uiState.value = LanPairingUiState.Idle
        if (current != null) {
            scope.launch(Dispatchers.IO) {
                try { cancelSession(current) } catch (_: Throwable) {}
            }
        }
    }
}
