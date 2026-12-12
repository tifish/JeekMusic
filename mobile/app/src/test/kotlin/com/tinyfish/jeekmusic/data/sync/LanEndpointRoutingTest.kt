package com.tinyfish.jeekmusic.data.sync

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.nio.file.Files
import java.security.KeyStore
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import kotlin.concurrent.thread

class LanEndpointRoutingTest {

    @Test fun seedDualEndpointsPopulatesExternalOrLanWithoutLosingExisting() {
        val externalPeer = JSONObject()
            .put("host", "home.example.com")
            .put("port", 49000)
            .put("pin", "a".repeat(64))
            .put("deviceId", "phone-1")
            .put("token", "tok-1")
        val state = LanPeerSettings.migrate(JSONObject().put("connection", externalPeer))
        val migratedExt = LanPeerSettings.rows(state).single()
        val extObj = migratedExt.getJSONObject("externalEndpoint")
        assertEquals("home.example.com", extObj.getString("host"))
        assertEquals(49000, extObj.getInt("port"))
        assertFalse(migratedExt.has("lanEndpoints"))

        val lanPeer = JSONObject()
            .put("host", "192.168.1.50")
            .put("port", 39843)
            .put("pin", "b".repeat(64))
            .put("deviceId", "phone-2")
            .put("token", "tok-2")
        val lanState = LanPeerSettings.migrate(JSONObject().put("connection", lanPeer))
        val migratedLan = LanPeerSettings.rows(lanState).single()
        val lanArr = migratedLan.getJSONArray("lanEndpoints")
        assertEquals(1, lanArr.length())
        assertEquals("192.168.1.50", lanArr.getJSONObject(0).getString("host"))
        assertEquals(39843, lanArr.getJSONObject(0).getInt("port"))
        assertFalse(migratedLan.has("externalEndpoint"))
    }

    @Test fun candidatePlanKeepsLanFirstAndPreservesBothAddressesAcrossSwitches() {
        val peer = JSONObject()
            .put("host", "home.example.com")
            .put("port", 49000)
            .put("lanEndpoints", JSONArray()
                .put(JSONObject().put("host", "192.168.1.20").put("port", 39843))
                .put(JSONObject().put("host", "10.0.0.5").put("port", 39843)))
            .put("externalEndpoint", JSONObject().put("host", "home.example.com").put("port", 49000))

        val (lan, ext) = LanProtocol.candidatePlan(peer)
        assertEquals(
            listOf(
                LanDiscovery.Endpoint("192.168.1.20", 39843),
                LanDiscovery.Endpoint("10.0.0.5", 39843),
            ),
            lan,
        )
        assertEquals(listOf(LanDiscovery.Endpoint("home.example.com", 49000)), ext)

        // Switching active host to a secondary LAN IP promotes it first without dropping external.
        peer.put("host", "10.0.0.5").put("port", 39843)
        val (lan2, ext2) = LanProtocol.candidatePlan(peer)
        assertEquals(
            listOf(
                LanDiscovery.Endpoint("10.0.0.5", 39843),
                LanDiscovery.Endpoint("192.168.1.20", 39843),
            ),
            lan2,
        )
        assertEquals(listOf(LanDiscovery.Endpoint("home.example.com", 49000)), ext2)
    }

    @Test fun peerRouteSummaryDistinguishesLanAndPublicRoutes() {
        val lanActive = JSONObject()
            .put("host", "192.168.1.7")
            .put("port", 39843)
            .put("lastRoute", "lan")
            .put("lanEndpoints", JSONArray().put(JSONObject().put("host", "192.168.1.7").put("port", 39843)))
            .put("externalEndpoint", JSONObject().put("host", "h.198059.xyz").put("port", 39843))
        val lanSummary = LanPeerRoute.describe(lanActive)
        assertEquals(true, lanSummary.lastViaLan)
        assertEquals("192.168.1.7:39843", lanSummary.lastEndpoint)
        assertEquals(listOf("192.168.1.7:39843"), lanSummary.lanEndpoints)
        assertEquals("h.198059.xyz:39843", lanSummary.externalEndpoint)

        val publicActive = JSONObject()
            .put("host", "h.198059.xyz")
            .put("port", 39843)
            .put("lastRoute", "external")
            .put("lanEndpoints", JSONArray().put(JSONObject().put("host", "192.168.1.7").put("port", 39843)))
            .put("externalEndpoint", JSONObject().put("host", "h.198059.xyz").put("port", 39843))
        val publicSummary = LanPeerRoute.describe(publicActive)
        assertEquals(false, publicSummary.lastViaLan)
        assertEquals("h.198059.xyz:39843", publicSummary.lastEndpoint)
        assertEquals(listOf("192.168.1.7:39843"), publicSummary.lanEndpoints)
        assertEquals("h.198059.xyz:39843", publicSummary.externalEndpoint)

        // Legacy peer without lastRoute infers from active host.
        val legacyPublic = JSONObject().put("host", "h.198059.xyz").put("port", 39843)
        assertEquals(false, LanPeerRoute.describe(legacyPublic).lastViaLan)
        val legacyLan = JSONObject().put("host", "192.168.1.7").put("port", 39843)
        assertEquals(true, LanPeerRoute.describe(legacyLan).lastViaLan)
    }

    @Test fun connectPrefersLanOverExternalEvenWhenActiveHostIsExternal() {
        val (tls, pin) = createTestTlsContext()
        val externalHit = AtomicBoolean()
        val reply = capabilities()
            .put("lanEndpoints", JSONArray().put(endpoint("192.168.1.88", 39843)))
            .put("externalEndpoint", endpoint("home.example.com", 49000))
        startOneShotServer(tls, reply).use { lan ->
            startOneShotServer(tls, JSONObject(), externalHit).use { external ->
                val route = probe(pin, listOf(lan.localPort), external.localPort, activeExternal = true)
                assertFalse("External server should not be touched when LAN succeeds", externalHit.get())
                assertEquals(LanDiscovery.Endpoint("127.0.0.1", lan.localPort), route.connected)
                assertEquals(true, route.viaLan)
                assertEquals(listOf(LanDiscovery.Endpoint("192.168.1.88", 39843)), route.advertisedLan)
                assertEquals(LanDiscovery.Endpoint("home.example.com", 49000), route.advertisedExt)
            }
        }
    }

    @Test fun connectFallsBackToExternalWhenLanIsUnreachableAndUpdatesAdvertisedEndpoints() {
        val (tls, pin) = createTestTlsContext()
        val reply = capabilities()
            .put("lanEndpoints", JSONArray().put(endpoint("192.168.50.10", 39843)))
            .put("externalEndpoint", JSONObject.NULL)
        startOneShotServer(tls, reply).use { external ->
            val route = probe(pin, listOf(deadPort()), external.localPort)
            assertEquals(external.localPort, route.connected?.port)
            assertEquals(false, route.viaLan)
            assertEquals(listOf(LanDiscovery.Endpoint("192.168.50.10", 39843)), route.advertisedLan)
            assertTrue(route.hasExternal)
            assertNull(route.advertisedExt)
        }
    }

    @Test fun parallelLanProbeConnectsToLiveLanCandidateEvenWhenOtherLanCandidatesAreDead() {
        val (tls, pin) = createTestTlsContext()
        startOneShotServer(tls, capabilities()).use { live ->
            val route = probe(pin, listOf(deadPort(), deadPort(), live.localPort))
            assertEquals(live.localPort, route.connected?.port)
            assertEquals(true, route.viaLan)
        }
    }

    private fun capabilities() = JSONObject().put("lanFirstProtocol", 1)
    private fun endpoint(host: String, port: Int) = JSONObject().put("host", host).put("port", port)
    private fun deadPort() = ServerSocket(0, 1, InetAddress.getByName("127.0.0.1")).use { it.localPort }

    private fun probe(pin: String, lanPorts: List<Int>, externalPort: Int? = null, activeExternal: Boolean = false): Route {
        val active = if (activeExternal) endpoint("localhost", requireNotNull(externalPort))
                     else endpoint("127.0.0.1", lanPorts.first())
        val connection = active.put("pin", pin).put("deviceId", "phone-test").put("token", "token-test")
            .put("lanEndpoints", JSONArray(lanPorts.map { endpoint("127.0.0.1", it) }))
        if (externalPort != null) connection.put("externalEndpoint", endpoint("localhost", externalPort))
        val route = Route()
        LanProtocol(connection, null, route).use { client ->
            assertEquals(1, client.call("capabilities").getInt("lanFirstProtocol"))
        }
        return route
    }

    private class Route : LanProtocol.EndpointObserver {
        var connected: LanDiscovery.Endpoint? = null
        var viaLan: Boolean? = null
        var advertisedLan: List<LanDiscovery.Endpoint>? = null
        var advertisedExt: LanDiscovery.Endpoint? = null
        var hasExternal = false

        override fun onConnected(host: String, port: Int, viaLan: Boolean) {
            connected = LanDiscovery.Endpoint(host, port)
            this.viaLan = viaLan
        }

        override fun onAdvertised(
            lanEndpoints: List<LanDiscovery.Endpoint>,
            externalEndpoint: LanDiscovery.Endpoint?,
            hasExternalField: Boolean,
        ) {
            advertisedLan = lanEndpoints
            advertisedExt = externalEndpoint
            hasExternal = hasExternalField
        }
    }

    private fun startOneShotServer(
        sslContext: SSLContext,
        capabilitiesReply: JSONObject,
        hitFlag: AtomicBoolean? = null,
    ): SSLServerSocket {
        val server = sslContext.serverSocketFactory.createServerSocket(
            0,
            4,
            InetAddress.getByName("127.0.0.1"),
        ) as SSLServerSocket
        thread(isDaemon = true) {
            runCatching {
                val socket = server.accept() as SSLSocket
                socket.use { s ->
                    s.startHandshake()
                    hitFlag?.set(true)
                    val input = DataInputStream(s.inputStream)
                    val output = DataOutputStream(s.outputStream)

                    fun readFrame(): JSONObject {
                        val len = input.readInt()
                        val bytes = ByteArray(len)
                        input.readFully(bytes)
                        return JSONObject(String(bytes, Charsets.UTF_8))
                    }

                    fun writeFrame(obj: JSONObject) {
                        val bytes = obj.toString().toByteArray(Charsets.UTF_8)
                        output.writeInt(bytes.size)
                        output.write(bytes)
                        output.flush()
                    }

                    val auth = readFrame()
                    assertEquals("auth", auth.getString("op"))
                    writeFrame(JSONObject().put("protocol", 4).put("authenticated", true))

                    val reqHeader = readFrame()
                    assertEquals("request", reqHeader.getString("op"))
                    writeFrame(JSONObject().put("ready", true))

                    val body = readFrame()
                    assertEquals("capabilities", body.getString("op"))
                    writeFrame(capabilitiesReply)
                }
            }
        }
        return server
    }

    private fun createTestTlsContext(): Pair<SSLContext, String> {
        val dir = Files.createTempDirectory("jeek-tls-test").toFile()
        val keystoreFile = File(dir, "test.p12")
        val password = "changeit"
        val keytool = File(System.getProperty("java.home"), "bin/keytool" + if (System.getProperty("os.name").orEmpty().startsWith("Windows", true)) ".exe" else "")
        val proc = ProcessBuilder(
            keytool.absolutePath,
            "-genkeypair",
            "-alias", "test",
            "-keyalg", "RSA",
            "-keysize", "2048",
            "-validity", "30",
            "-dname", "CN=JeekMusic Test",
            "-storetype", "PKCS12",
            "-keystore", keystoreFile.absolutePath,
            "-storepass", password,
        ).redirectErrorStream(true).start()
        val output = proc.inputStream.bufferedReader().readText()
        check(proc.waitFor() == 0) { "keytool failed: $output" }

        val ks = KeyStore.getInstance("PKCS12")
        keystoreFile.inputStream().use { ks.load(it, password.toCharArray()) }
        val cert = ks.getCertificate("test")
        val pin = LanProtocol.sha(cert.encoded)

        val kmf = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm())
        kmf.init(ks, password.toCharArray())
        val ctx = SSLContext.getInstance("TLS")
        ctx.init(kmf.keyManagers, null, null)

        keystoreFile.delete()
        dir.delete()
        return ctx to pin
    }
}
