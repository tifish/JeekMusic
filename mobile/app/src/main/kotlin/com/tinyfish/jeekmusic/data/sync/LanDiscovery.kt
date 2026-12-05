package com.tinyfish.jeekmusic.data.sync

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import java.util.Locale
import java.util.UUID
import org.json.JSONObject

/**
 * On-demand UDP LAN auto-discovery matching `JeekTools.Sync.LanDiscoveryBeacon`.
 * Only runs when cached TCP connection fails (e.g. after the PC's DHCP IP changes), producing
 * zero idle broadcast traffic. Returned candidates are still strictly verified via TLS certificate
 * pinning before any authentication or persistence happens.
 */
internal object LanDiscovery {
    const val DEFAULT_PORT = 47821
    const val MULTICAST_ADDRESS = "239.255.74.75"
    const val SERVICE_NAME = "jeekmusic"

    data class Endpoint(val host: String, val port: Int)

    fun discoverLanEndpoints(
        fingerprint: String,
        timeoutMs: Int = 800,
        discoveryPort: Int = DEFAULT_PORT,
        targetAddress: InetAddress? = null,
    ): List<Endpoint> {
        val fpPrefix = fingerprint.trim().lowercase(Locale.ROOT).take(16)
        if (fpPrefix.length < 8) return emptyList()

        val nonce = UUID.randomUUID().toString().replace("-", "").take(12)
        val payload = JSONObject()
            .put("type", "probe")
            .put("service", SERVICE_NAME)
            .put("fpPrefix", fpPrefix)
            .put("nonce", nonce)
            .toString()
            .toByteArray(Charsets.UTF_8)

        return runCatching {
            DatagramSocket(null).use { socket ->
                socket.reuseAddress = true
                socket.broadcast = true
                socket.bind(InetSocketAddress(0))

                if (targetAddress != null) {
                    socket.send(DatagramPacket(payload, payload.size, targetAddress, discoveryPort))
                } else {
                    runCatching {
                        socket.send(DatagramPacket(payload, payload.size, InetAddress.getByName("255.255.255.255"), discoveryPort))
                    }
                    runCatching {
                        socket.send(DatagramPacket(payload, payload.size, InetAddress.getByName(MULTICAST_ADDRESS), discoveryPort))
                    }
                }

                val deadline = System.currentTimeMillis() + timeoutMs
                val buffer = ByteArray(2048)
                val found = LinkedHashSet<Endpoint>()

                while (true) {
                    val remaining = (deadline - System.currentTimeMillis()).toInt()
                    if (remaining <= 0) break
                    socket.soTimeout = remaining
                    val packet = DatagramPacket(buffer, buffer.size)
                    try {
                        socket.receive(packet)
                    } catch (_: SocketTimeoutException) {
                        break
                    }

                    val text = String(packet.data, packet.offset, packet.length, Charsets.UTF_8)
                    val obj = runCatching { JSONObject(text) }.getOrNull() ?: continue
                    if (!obj.optString("type").equals("reply", ignoreCase = true)) continue
                    if (!obj.optString("service").equals(SERVICE_NAME, ignoreCase = true)) continue
                    if (obj.optString("nonce") != nonce) continue
                    val replyFp = obj.optString("fp").trim().lowercase(Locale.ROOT)
                    if (replyFp.isNotEmpty() && !replyFp.startsWith(fpPrefix)) continue

                    val port = obj.optInt("port", 0)
                    val senderIp = packet.address?.hostAddress
                    if (port in 1..65535 && !senderIp.isNullOrBlank() && isPrivateLanIp(senderIp)) {
                        found += Endpoint(senderIp, port)
                    }
                    val hostsArray = obj.optJSONArray("hosts")
                    if (hostsArray != null) {
                        for (i in 0 until hostsArray.length()) {
                            val raw = hostsArray.optString(i).trim()
                            parseEndpoint(raw)?.let { ep ->
                                if (isPrivateLanIp(ep.host)) found += ep
                            }
                        }
                    }
                    if (found.isNotEmpty()) break
                }

                found.toList()
            }
        }.getOrDefault(emptyList())
    }

    internal fun parseEndpoint(raw: String): Endpoint? {
        val colon = raw.lastIndexOf(':')
        if (colon <= 0 || colon == raw.lastIndex) return null
        val host = raw.substring(0, colon).trim()
        val port = raw.substring(colon + 1).toIntOrNull() ?: return null
        if (host.isEmpty() || port !in 1..65535) return null
        return Endpoint(host, port)
    }

    internal fun isPrivateLanIp(host: String): Boolean {
        val parts = host.split('.')
        if (parts.size != 4) return false
        val a = parts[0].toIntOrNull() ?: return false
        val b = parts[1].toIntOrNull() ?: return false
        val c = parts[2].toIntOrNull() ?: return false
        val d = parts[3].toIntOrNull() ?: return false
        if (a !in 0..255 || b !in 0..255 || c !in 0..255 || d !in 0..255) return false
        return a == 10 ||
            (a == 172 && b in 16..31) ||
            (a == 192 && b == 168) ||
            (a == 100 && b in 64..127) ||
            a == 127
    }
}
