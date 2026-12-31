package com.tinyfish.jeekmusic.data.sync

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import androidx.core.content.ContextCompat
import com.tinyfish.jeekmusic.R
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.json.JSONArray
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import javax.inject.Inject
import javax.inject.Singleton

data class SyncNetworkState(
    val wifiOnly: Boolean,
    val wifiConnected: Boolean,
    val excludedWifis: List<String> = emptyList(),
    val currentWifiSsid: String? = null,
    val blockedWifiSsid: String? = null,
) {
    val waitingForWifi get() = blockedWifiSsid != null || (wifiOnly && !wifiConnected)
}

internal class SyncWifiRequiredException(message: String) : IOException(message)

/** One device-local policy for every PC sync connection, including independent learning/polling. */
@Singleton
class SyncNetworkPolicy @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val store: LanSyncStore,
) : java.io.Closeable {
    private data class SocketBinding(val network: Network?, val enforceWifiOnly: Boolean)

    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val sockets = mutableMapOf<Socket, SocketBinding>()
    @Volatile private var latestCallbackWifiNetwork: Network? = null
    @Volatile private var latestCallbackWifiSsid: String? = null
    private val _state = MutableStateFlow(snapshot())
    val state = _state.asStateFlow()
    val wifiOnly get() = store.read().optBoolean("wifiOnly", true)
    val excludedWifis: List<String> get() = readStringArray("excludedWifis")
    val knownWifiSsids: List<String> get() = readStringArray("knownWifiSsids")
    val waitingForWifi get() = snapshot().waitingForWifi
    internal val isOnWifi: Boolean get() = wifiNetwork() != null
    internal val hasPhysicalWifi: Boolean get() = physicalWifiNetwork() != null
    internal val hasLocalNetworkPermission: Boolean get() = hasLocalNetworkPermission(context)
    internal val hasAnyNetwork: Boolean get() = connectivity.activeNetwork != null || wifiNetwork() != null
    internal val hasSyncNetwork: Boolean
        get() {
            val snap = snapshot()
            if (snap.blockedWifiSsid != null) return false
            return if (snap.wifiOnly) snap.wifiConnected else connectivity.activeNetwork != null
        }

    private val callback = createNetworkCallback()
    private val wifiCallback = createNetworkCallback()

    init {
        connectivity.registerDefaultNetworkCallback(callback)
        connectivity.registerNetworkCallback(
            NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI).build(),
            wifiCallback,
        )
    }

    private fun createNetworkCallback(): ConnectivityManager.NetworkCallback {
        fun handleAvailable(network: Network) {
            if (isWifi(network) && latestCallbackWifiNetwork != network) {
                latestCallbackWifiNetwork = network
                latestCallbackWifiSsid = null
            }
            refresh()
        }

        fun handleCapabilities(network: Network, capabilities: NetworkCapabilities) {
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) {
                val switched = latestCallbackWifiNetwork != network
                latestCallbackWifiNetwork = network
                val ssid = WifiSyncHelper.extractSsidFromCapabilities(capabilities)
                if (ssid != null) {
                    latestCallbackWifiSsid = ssid
                    recordKnownWifiSsid(ssid)
                } else if (switched) {
                    latestCallbackWifiSsid = null
                }
            } else if (wifiNetwork() == null) {
                latestCallbackWifiNetwork = null
                latestCallbackWifiSsid = null
            }
            refresh()
        }

        fun handleLost(network: Network) {
            synchronized(sockets) { sockets.filterValues { it.network == network }.keys.toList().forEach { runCatching { it.close() } } }
            if (latestCallbackWifiNetwork == network || wifiNetwork() == null) {
                latestCallbackWifiNetwork = null
                latestCallbackWifiSsid = null
            }
            refresh()
        }

        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
            object : ConnectivityManager.NetworkCallback(FLAG_INCLUDE_LOCATION_INFO) {
                override fun onAvailable(network: Network) = handleAvailable(network)
                override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) = handleCapabilities(network, capabilities)
                override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) = refresh()
                override fun onLost(network: Network) = handleLost(network)
            }
        } else {
            object : ConnectivityManager.NetworkCallback() {
                override fun onAvailable(network: Network) = handleAvailable(network)
                override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) = handleCapabilities(network, capabilities)
                override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) = refresh()
                override fun onLost(network: Network) = handleLost(network)
            }
        }
    }

    private fun readStringArray(key: String): List<String> {
        val arr = store.read().optJSONArray(key) ?: return emptyList()
        return normalizeWifiSsidList(List(arr.length()) { arr.optString(it) })
    }

    private fun isWifi(network: Network?) = network != null && connectivity.getNetworkCapabilities(network)?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true
    private fun isVpn(network: Network?) = network != null && connectivity.getNetworkCapabilities(network)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
    private fun physicalWifiNetwork(): Network? {
        val active = connectivity.activeNetwork
        if (isWifi(active) && !isVpn(active)) return active
        @Suppress("DEPRECATION")
        return connectivity.allNetworks.firstOrNull {
            isWifi(it) && !isVpn(it) && connectivity.getLinkProperties(it)?.linkAddresses?.isNotEmpty() == true
        }
    }

    private fun wifiNetwork(): Network? {
        val active = connectivity.activeNetwork
        if (isWifi(active)) return active
        // Do not bypass an active VPN. A local-only Wi-Fi can otherwise be used even
        // when Android keeps cellular as its default internet network.
        if (connectivity.getNetworkCapabilities(active)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true) return null
        @Suppress("DEPRECATION")
        return connectivity.allNetworks.firstOrNull { isWifi(it) && connectivity.getLinkProperties(it)?.linkAddresses?.isNotEmpty() == true }
    }

    fun currentWifiSsid(): String? {
        if (wifiNetwork() == null) return null
        val ssid = WifiSyncHelper.readCurrentWifiSsid(context, latestCallbackWifiSsid)
        if (ssid != null) {
            latestCallbackWifiSsid = ssid
            recordKnownWifiSsid(ssid)
        }
        return ssid
    }

    private fun recordKnownWifiSsid(ssid: String) {
        val cleaned = normalizeWifiSsid(ssid) ?: return
        runCatching {
            val existing = knownWifiSsids
            if (existing.firstOrNull()?.equals(cleaned, ignoreCase = true) == true) return
            val updated = (listOf(cleaned) + existing.filterNot { it.equals(cleaned, ignoreCase = true) }).take(MAX_KNOWN_WIFIS)
            store.update { it.put("knownWifiSsids", JSONArray(updated)) }
        }
    }

    private fun snapshot(): SyncNetworkState {
        val wifiOnlyNow = wifiOnly
        val wifiConnectedNow = wifiNetwork() != null
        val excludedNow = excludedWifis
        val currentSsid = if (wifiConnectedNow) WifiSyncHelper.readCurrentWifiSsid(context, latestCallbackWifiSsid) else null
        if (currentSsid != null) {
            latestCallbackWifiSsid = currentSsid
        }
        val blocked = findBlockedWifiSsid(wifiConnectedNow, currentSsid, excludedNow)
        return SyncNetworkState(
            wifiOnly = wifiOnlyNow,
            wifiConnected = wifiConnectedNow,
            excludedWifis = excludedNow,
            currentWifiSsid = currentSsid,
            blockedWifiSsid = blocked,
        )
    }

    private fun refresh() = synchronized(sockets) {
        val next = snapshot()
        _state.value = next
        if (next.waitingForWifi) {
            sockets.filterValues { it.enforceWifiOnly }.keys.toList().forEach { runCatching { it.close() } }
        }
    }

    fun setWifiOnly(value: Boolean) = synchronized(sockets) {
        store.update { it.put("wifiOnly", value) }
        // A bulk transfer opened on cellular before the switch must not continue afterwards;
        // lightweight metadata/probe sockets remain allowed.
        if (value) {
            sockets.filterValues { it.enforceWifiOnly && !isWifi(it.network) }.keys.toList().forEach { runCatching { it.close() } }
        }
        refresh()
    }

    fun setExcludedWifis(ssids: List<String>) = synchronized(sockets) {
        val cleaned = normalizeWifiSsidList(ssids)
        store.update {
            if (cleaned.isEmpty()) it.remove("excludedWifis") else it.put("excludedWifis", JSONArray(cleaned))
        }
        refresh()
    }

    fun addExcludedWifi(ssid: String): Boolean = synchronized(sockets) {
        val cleaned = normalizeWifiSsid(ssid) ?: return false
        val current = excludedWifis
        if (current.any { it.equals(cleaned, ignoreCase = true) }) return false
        setExcludedWifis(current + cleaned)
        true
    }

    fun removeExcludedWifi(ssid: String) {
        synchronized(sockets) {
            val cleaned = normalizeWifiSsid(ssid) ?: return
            setExcludedWifis(excludedWifis.filterNot { it.equals(cleaned, ignoreCase = true) })
        }
    }

    fun toggleExcludedWifi(ssid: String) {
        synchronized(sockets) {
            val cleaned = normalizeWifiSsid(ssid) ?: return
            val current = excludedWifis
            if (current.any { it.equals(cleaned, ignoreCase = true) }) {
                setExcludedWifis(current.filterNot { it.equals(cleaned, ignoreCase = true) })
            } else {
                setExcludedWifis(current + cleaned)
            }
        }
    }

    fun availableWifiCandidates(triggerScan: Boolean = true): List<WifiCandidate> {
        val current = currentWifiSsid()
        return WifiSyncHelper.collectAvailableWifiCandidates(
            context = context,
            currentSsid = current,
            knownSsids = knownWifiSsids,
            triggerScan = triggerScan,
        )
    }

    fun waitingMessage(): String {
        val blocked = snapshot().blockedWifiSsid
        return if (!blocked.isNullOrBlank()) {
            context.getString(R.string.sync_wifi_excluded_waiting, blocked)
        } else {
            context.getString(R.string.sync_wifi_waiting)
        }
    }

    internal fun requireAllowed(enforceWifiOnly: Boolean = true) {
        val snap = snapshot()
        if (blocksConnection(snap.waitingForWifi, enforceWifiOnly)) {
            val msg = if (!snap.blockedWifiSsid.isNullOrBlank()) {
                context.getString(R.string.sync_wifi_excluded_waiting, snap.blockedWifiSsid)
            } else {
                context.getString(R.string.sync_wifi_waiting)
            }
            throw SyncWifiRequiredException(msg)
        }
    }

    internal fun connect(
        socket: Socket,
        host: String,
        port: Int,
        connectTimeoutMs: Int = 10_000,
        enforceWifiOnly: Boolean = true,
    ) {
        val (network, restricted) = synchronized(sockets) {
            requireAllowed(enforceWifiOnly)
            val restricted = enforceWifiOnly && wifiOnly
            val network = when {
                restricted -> wifiNetwork()
                LanDiscovery.isPrivateLanIp(host) -> wifiNetwork() ?: connectivity.activeNetwork
                else -> connectivity.activeNetwork ?: wifiNetwork()
            }
            sockets[socket] = SocketBinding(network, enforceWifiOnly)
            network to restricted
        }
        try {
            if (restricted && !isWifi(network)) throw SyncWifiRequiredException(waitingMessage())
            // Select DNS and TCP together even when cellular is allowed: an unbound socket
            // can otherwise retain the process's previous default during a network transition.
            // Skip explicit bindSocket on a VPN network for private LAN IPs so split-tunnel
            // LAN traffic (e.g. 192.168.x.x excluded from tun0) falls through to wlan0
            // instead of failing with ENETUNREACH inside the VPN routing table.
            val address = if (network != null && shouldBindSocketToNetwork(isVpn(network), host)) {
                network.bindSocket(socket)
                InetSocketAddress(network.getByName(host), port)
            } else InetSocketAddress(host, port)
            requireAllowed(enforceWifiOnly)
            socket.connect(address, connectTimeoutMs)
            requireAllowed(enforceWifiOnly)
        } catch (e: Exception) { release(socket); throw e }
    }

    internal fun release(socket: Socket) { synchronized(sockets) { sockets.remove(socket) }; runCatching { socket.close() } }

    override fun close() {
        connectivity.unregisterNetworkCallback(callback)
        connectivity.unregisterNetworkCallback(wifiCallback)
        synchronized(sockets) { sockets.keys.toList().forEach(::release) }
    }

    companion object {
        private const val MAX_KNOWN_WIFIS = 50

        fun hasLocalNetworkPermission(context: Context): Boolean =
            Build.VERSION.SDK_INT < Build.VERSION_CODES.CINNAMON_BUN ||
                ContextCompat.checkSelfPermission(context, Manifest.permission.ACCESS_LOCAL_NETWORK) == PackageManager.PERMISSION_GRANTED

        internal fun blocksConnection(waitingForWifi: Boolean, enforceWifiOnly: Boolean): Boolean =
            enforceWifiOnly && waitingForWifi

        internal fun shouldBindSocketToNetwork(isVpn: Boolean, host: String): Boolean =
            !(isVpn && LanDiscovery.isPrivateLanIp(host))
    }
}
