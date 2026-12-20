package com.tinyfish.jeekmusic.data.sync

import com.jeektools.sync.DiscoveredLanServer
import com.jeektools.sync.LanDiscovery as SharedLanDiscovery
import java.net.InetAddress

/**
 * On-demand UDP LAN discovery backed by `com.jeektools.sync.LanDiscovery` matching
 * `JeekTools.Sync.LanDiscoveryBeacon` (`probe` for paired IP recovery, `discover` for unpaired PC discovery).
 */
internal object LanDiscovery {
    const val DEFAULT_PORT = SharedLanDiscovery.DEFAULT_PORT
    const val MULTICAST_ADDRESS = SharedLanDiscovery.MULTICAST_ADDRESS
    const val SERVICE_NAME = "jeekmusic"

    data class Endpoint(val host: String, val port: Int)

    fun discoverLanEndpoints(
        fingerprint: String,
        timeoutMs: Int = 800,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<Endpoint> = SharedLanDiscovery.probeLanEndpoints(
        service = SERVICE_NAME,
        fingerprint = fingerprint,
        timeoutMs = timeoutMs,
        discoveryPort = discoveryPort,
        targetAddress = targetAddress,
    ).map { Endpoint(it.host, it.port) }

    fun discoverLanServers(
        timeoutMs: Int = 1000,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
        defaultName: String = "JeekMusic PC",
    ): List<DiscoveredLanServer> = SharedLanDiscovery.discoverLanServers(
        service = SERVICE_NAME,
        timeoutMs = timeoutMs,
        discoveryPort = discoveryPort,
        targetAddress = targetAddress,
        defaultName = defaultName,
    )

    internal fun parseEndpoint(raw: String): Endpoint? =
        SharedLanDiscovery.parseEndpoint(raw)?.let { Endpoint(it.host, it.port) }

    internal fun isPrivateLanIp(host: String): Boolean = SharedLanDiscovery.isPrivateLanIp(host)
}
