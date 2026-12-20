package com.tinyfish.jeekmusic.data.sync

import com.jeektools.sync.MeshTrust
import org.json.JSONObject
import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.security.MessageDigest
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/** Platform TLS only. The expected DER SHA-256 comes out of band from the PC's invitation. */
internal class LanProtocol(
    private val connection: JSONObject,
    private val networkPolicy: SyncNetworkPolicy? = null,
    private val endpointObserver: EndpointObserver? = null,
    private val meshAuth: MeshAuth? = null,
    private val enforceWifiOnly: Boolean = false,
) : java.io.Closeable {
    interface MeshAuth {
        val meshKey: String
        val localName: String
        fun onMeshAuthenticated(response: JSONObject)
    }

    interface EndpointObserver {
        fun onConnected(host: String, port: Int, viaLan: Boolean) {}
        fun onAdvertised(
            lanEndpoints: List<LanDiscovery.Endpoint>,
            externalEndpoint: LanDiscovery.Endpoint?,
            hasExternalField: Boolean,
        ) {}
    }

    constructor(
        connection: JSONObject,
        networkPolicy: SyncNetworkPolicy? = null,
        onEndpointDiscovered: ((String, Int) -> Unit)?,
    ) : this(
        connection,
        networkPolicy,
        onEndpointDiscovered?.let { cb ->
            object : EndpointObserver {
                override fun onConnected(host: String, port: Int, viaLan: Boolean) {
                    if (viaLan) cb(host, port)
                }
            }
        },
    )
    private var rawSocket: Socket? = null
    @Volatile var active: Socket? = null
    private var input: DataInputStream? = null
    private var output: DataOutputStream? = null
    private var authenticated = false
    var requestCount=0L
        private set
    @Volatile private var cancelled = false
    @Volatile private var probeSockets: MutableSet<Socket>? = null
    @Volatile private var probeLatch: java.util.concurrent.CountDownLatch? = null
    private val activePlan = java.util.concurrent.atomic.AtomicReference<String?>(null)
    internal val pendingPlanJobId: String? get() = activePlan.get()
    @Volatile internal var remoteCancellationState = "none"
        private set
    private fun cancelRemotePlan() {
        val id=activePlan.getAndSet(null) ?: return
        remoteCancellationState="queued"
        try { remoteCancellation.execute {
            remoteCancellationState=try { LanProtocol(connection, networkPolicy).use { it.call("plan_cancel",JSONObject().put("job",id)).optString("state","unreachable") } } catch(_: Exception) { "unreachable" }
        } } catch(_: java.util.concurrent.RejectedExecutionException) { remoteCancellationState="unreachable" }
    }
    fun cancel() {
        cancelled = true
        runCatching { active?.close() }
        probeSockets?.toList()?.forEach { s -> runCatching { networkPolicy?.release(s) ?: s.close() } }
        probeLatch?.countDown()
        cancelRemotePlan()
    }
    override fun close() { runCatching { active?.close() }; rawSocket?.let { networkPolicy?.release(it) }; rawSocket = null; active = null; input = null; output = null; authenticated = false }
    private fun pause(milliseconds: Long) {
        var remaining = milliseconds
        while(remaining > 0) { check(!cancelled) { "LAN transfer cancelled" }; val step=minOf(remaining,100L); Thread.sleep(step); remaining-=step }
        networkPolicy?.requireAllowed(enforceWifiOnly)
        check(!cancelled) { "LAN transfer cancelled" }
    }
    @Synchronized fun call(op: String, args: JSONObject = JSONObject()): JSONObject {
        for(attempt in 0..2) {
            try { return callOnce(op,args) }
            catch(e: LanRemoteException) {
                if(e.code != "busy" || !retriesBusy(op) || attempt == 2) throw e
                close(); pause(busyRetryDelayMs(op, attempt))
            }
        }
        error("LAN retry budget exhausted")
    }
    private fun ensureMeshToken() {
        val provider = meshAuth ?: throw LanRemoteException("unauthorized", "Authorization denied")
        if (!MeshTrust.isValidHex64(provider.meshKey)) throw LanRemoteException("unauthorized", "Missing mesh key")
        val deviceId = connection.getString("deviceId")
        val pin = connection.getString("pin")

        close()
        connect()
        send(JSONObject().put("op", "mesh_challenge").put("deviceId", deviceId), 4096)
        val challenge = receive(4096)
        val nonce = challenge.optString("nonce")
        require(MeshTrust.isValidHex64(nonce)) { "Upgrade the PC for mesh authorization" }
        close()

        val proof = MeshTrust.computeAuthProof(provider.meshKey, nonce, deviceId, pin, service = "jeekmusic")
        connect()
        send(
            JSONObject()
                .put("op", "mesh_auth")
                .put("deviceId", deviceId)
                .put("name", provider.localName)
                .put("platform", "android")
                .put("nonce", nonce)
                .put("proof", proof),
            4096,
        )
        val response = receive(2_000_000)
        val issuedToken = response.optString("token")
        require(MeshTrust.isValidHex64(issuedToken)) { "Invalid mesh authorization token" }
        connection.put("token", issuedToken)
        runCatching { provider.onMeshAuthenticated(response) }
        close()
    }

    private fun callOnce(op: String, args: JSONObject): JSONObject {
        try {
            val unauthenticatedOp = op in UNAUTHENTICATED_OPS
            pause(requestDelay())
            if (!unauthenticatedOp && !authenticated) {
                if (connection.optString("token").isEmpty()) ensureMeshToken()
                if (input == null) connect()
                val auth = JSONObject().put("op", "auth").put("protocol", 4).put("deviceId", connection.getString("deviceId")).put("token", connection.getString("token"))
                send(auth, 4096)
                val accepted = try { receive(4096) } catch (e: LanRemoteException) {
                    if (e.code == "unauthorized" && meshAuth != null) {
                        close()
                        ensureMeshToken()
                        connect()
                        send(JSONObject().put("op", "auth").put("protocol", 4).put("deviceId", connection.getString("deviceId")).put("token", connection.getString("token")), 4096)
                        receive(4096)
                    } else if (e.code == "request_refused") {
                        throw java.io.IOException("Upgrade the PC for LAN protocol 4", e)
                    } else throw e
                }
                require(accepted.optInt("protocol") == 4 && accepted.optBoolean("authenticated")) { "Upgrade the PC for LAN protocol 4" }
                authenticated = true
            } else if (input == null) {
                connect()
            }
            args.put("op", op).put("deviceId", connection.getString("deviceId"))
            if (!unauthenticatedOp) args.put("token", connection.getString("token"))
            if (op == "read" || op == "app_apk_read") pause(10)
            val bytes = args.toString().toByteArray(Charsets.UTF_8)
            require(bytes.size <= requestLimit(op)) { "User data exceeds operation budget; split the selection or upgrade both clients" }
            requestCount++
            if (!unauthenticatedOp) {
                send(JSONObject().put("op", "request").put("kind", op).put("length", bytes.size), 4096)
                require(receive(4096).optBoolean("ready")) { "PC did not accept request" }
            }
            output!!.writeInt(bytes.size); output!!.write(bytes); output!!.flush()
            var result = receive(if (op == "state") 32_000_000 else if (op.startsWith("mesh_")) 4_000_000 else 2_000_000)
            if (op in setOf("plan","file_probe","file_verify","file_ack","file_finish","file_delete","file_audio_layout","file_reuse_audio")) {
                if(result.optBoolean("pending")) activePlan.set(result.getString("job"))
                if(cancelled) cancelRemotePlan()
                val deadline = System.nanoTime() + java.util.concurrent.TimeUnit.MINUTES.toNanos(31)
                var pollDelay=50L
                while (result.optBoolean("pending")) {
                    if (System.nanoTime() > deadline) {
                        call("plan_cancel", JSONObject().put("job", result.getString("job")))
                        throw java.io.IOException("Plan exceeded time budget; select smaller folders")
                    }
                    pause(pollDelay);pollDelay=minOf(500L,pollDelay*2)
                    result = call("plan_status", JSONObject().put("job", result.getString("job")))
                }
            }
            if(op in setOf("plan","file_probe","file_verify","file_ack","file_finish","file_delete","file_audio_layout","file_reuse_audio")) activePlan.set(null)
            if ((op == "capabilities" || op == "pair") && (result.has("lanEndpoints") || result.has("externalEndpoint"))) {
                val lan = readLanEndpoints(result)
                val ext = readEndpoint(result.optJSONObject("externalEndpoint"))
                val hasExternal = result.has("externalEndpoint")
                if (lan.isNotEmpty()) connection.put("lanEndpoints", encodeEndpoints(lan))
                if (hasExternal) {
                    if (ext != null) connection.put("externalEndpoint", JSONObject().put("host", ext.host).put("port", ext.port))
                    else connection.remove("externalEndpoint")
                }
                runCatching { endpointObserver?.onAdvertised(lan, ext, hasExternal) }
            }
            return result
        } catch (e: Exception) { if(cancelled) cancelRemotePlan(); close(); networkPolicy?.requireAllowed(enforceWifiOnly); throw e }
    }
    private fun send(value: JSONObject, maximum: Int) {
        networkPolicy?.requireAllowed(enforceWifiOnly)
        val bytes = value.toString().toByteArray(Charsets.UTF_8); require(bytes.size <= maximum)
        output!!.writeInt(bytes.size); output!!.write(bytes); output!!.flush()
    }
    private fun receive(maximum: Int): JSONObject {
        val size = input!!.readInt(); require(size in 2..maximum) { "Invalid LAN response" }
        val bytes = ByteArray(size).also(input!!::readFully)
        val text = Charsets.UTF_8.newDecoder().onMalformedInput(java.nio.charset.CodingErrorAction.REPORT).decode(java.nio.ByteBuffer.wrap(bytes)).toString()
        val result = JSONObject(text)
        if (result.has("error")) throw LanRemoteException(result.optString("code"), result.getString("error"))
        return result
    }
    private fun connect() {
        val pin = connection.getString("pin")
        require(pin.matches(Regex("[0-9a-f]{64}"))) { "Invalid certificate fingerprint" }
        val (lanCandidates, externalCandidates) = candidatePlan(connection)
        require(lanCandidates.isNotEmpty() || externalCandidates.isNotEmpty()) { "Missing PC endpoint" }

        val preferLan = networkPolicy?.isOnWifi ?: true
        val canUseLan = networkPolicy?.hasLocalNetworkPermission ?: true
        val isLoopbackFixture = lanCandidates.isNotEmpty() &&
            lanCandidates.all { it.host == "127.0.0.1" } &&
            externalCandidates.isEmpty()

        val tried = LinkedHashSet<LanDiscovery.Endpoint>()
        var firstError: Exception? = null

        fun tryEndpoint(ep: LanDiscovery.Endpoint, viaLan: Boolean, timeoutMs: Int): Boolean {
            if (!tried.add(ep)) return false
            if (cancelled) throw firstError ?: java.io.IOException("LAN transfer cancelled")
            return try {
                connectEndpoint(ep.host, ep.port, pin, timeoutMs)
                connection.put("host", ep.host).put("port", ep.port)
                runCatching { endpointObserver?.onConnected(ep.host, ep.port, viaLan) }
                true
            } catch (e: Exception) {
                close()
                if (isFatalConnectError(e)) {
                    throw e
                }
                if (firstError == null) firstError = e
                false
            }
        }

        if (preferLan && canUseLan) {
            if (tryLanBatch(lanCandidates, pin, tried, { firstError = firstError ?: it })) return
            if (!isLoopbackFixture) {
                val discovered = LanDiscovery.discoverLanEndpoints(pin, timeoutMs = LAN_DISCOVERY_TIMEOUT_MS)
                if (tryLanBatch(discovered, pin, tried, { firstError = firstError ?: it })) return
            }
            for (ep in externalCandidates) {
                if (tryEndpoint(ep, viaLan = false, timeoutMs = EXTERNAL_CONNECT_TIMEOUT_MS)) return
            }
        } else {
            for (ep in externalCandidates) {
                if (tryEndpoint(ep, viaLan = false, timeoutMs = EXTERNAL_CONNECT_TIMEOUT_MS)) return
            }
            if (canUseLan || externalCandidates.isEmpty()) {
                if (tryLanBatch(lanCandidates, pin, tried, { firstError = firstError ?: it })) return
            }
        }

        throw firstError ?: java.io.IOException("PC is unreachable")
    }

    private data class OpenedEndpoint(
        val endpoint: LanDiscovery.Endpoint,
        val rawSocket: Socket,
        val sslSocket: SSLSocket,
        val input: DataInputStream,
        val output: DataOutputStream,
    ) {
        fun closeQuietly(policy: SyncNetworkPolicy?) {
            runCatching { sslSocket.close() }
            runCatching { policy?.release(rawSocket) ?: rawSocket.close() }
        }
    }

    private fun tryLanBatch(
        candidates: List<LanDiscovery.Endpoint>,
        pin: String,
        tried: LinkedHashSet<LanDiscovery.Endpoint>,
        onFirstError: (Exception) -> Unit,
    ): Boolean {
        val pending = candidates.filter { tried.add(it) }
        if (pending.isEmpty()) return false
        if (cancelled) throw java.io.IOException("LAN transfer cancelled")
        if (pending.size == 1) {
            val ep = pending[0]
            return try {
                val opened = openEndpoint(ep, pin, LAN_CONNECT_TIMEOUT_MS)
                adopt(opened, viaLan = true)
                true
            } catch (e: Exception) {
                close()
                if (isFatalConnectError(e)) throw e
                onFirstError(e)
                false
            }
        }

        val winner = java.util.concurrent.atomic.AtomicReference<OpenedEndpoint?>(null)
        val fatal = java.util.concurrent.atomic.AtomicReference<Exception?>(null)
        val firstIo = java.util.concurrent.atomic.AtomicReference<Exception?>(null)
        val remaining = java.util.concurrent.atomic.AtomicInteger(pending.size)
        val done = java.util.concurrent.CountDownLatch(1)
        val sockets = java.util.concurrent.ConcurrentHashMap.newKeySet<Socket>()
        probeSockets = sockets
        probeLatch = done
        try {
            if (cancelled) throw java.io.IOException("LAN transfer cancelled")
            val threads = pending.map { ep ->
                Thread({
                    var localSocket: Socket? = null
                    try {
                        if (cancelled || winner.get() != null || fatal.get() != null) return@Thread
                        val opened = openEndpoint(ep, pin, LAN_CONNECT_TIMEOUT_MS) { s ->
                            localSocket = s
                            sockets.add(s)
                            if (cancelled || winner.get() != null || fatal.get() != null) runCatching { s.close() }
                        }
                        if (!cancelled && winner.compareAndSet(null, opened)) {
                            sockets.remove(opened.rawSocket)
                            done.countDown()
                        } else {
                            opened.closeQuietly(networkPolicy)
                        }
                    } catch (e: Exception) {
                        if (winner.get() == null) {
                            if (isFatalConnectError(e)) {
                                fatal.compareAndSet(null, e)
                                done.countDown()
                            } else {
                                firstIo.compareAndSet(null, e)
                            }
                        }
                    } finally {
                        localSocket?.let { sockets.remove(it) }
                        if (remaining.decrementAndGet() == 0) done.countDown()
                    }
                }, "LAN probe ${ep.host}:${ep.port}").apply {
                    isDaemon = true
                    start()
                }
            }

            done.await()
            val chosen = winner.get()
            // Close losing sockets promptly so background probes don't linger.
            sockets.forEach { s -> runCatching { networkPolicy?.release(s) ?: s.close() } }
            if (chosen != null) {
                if (cancelled) {
                    chosen.closeQuietly(networkPolicy)
                    throw java.io.IOException("LAN transfer cancelled")
                }
                adopt(chosen, viaLan = true)
                return true
            }
            if (cancelled) throw java.io.IOException("LAN transfer cancelled")
            threads.forEach { runCatching { it.join(50) } }
            fatal.get()?.let { throw it }
            firstIo.get()?.let(onFirstError)
            return false
        } finally {
            probeSockets = null
            probeLatch = null
        }
    }

    private fun isFatalConnectError(e: Exception): Boolean = isFatalConnectError(e, cancelled)

    private fun adopt(opened: OpenedEndpoint, viaLan: Boolean) {
        rawSocket = opened.rawSocket
        active = opened.sslSocket
        input = opened.input
        output = opened.output
        connection.put("host", opened.endpoint.host).put("port", opened.endpoint.port)
        runCatching { endpointObserver?.onConnected(opened.endpoint.host, opened.endpoint.port, viaLan) }
    }

    private fun connectEndpoint(host: String, port: Int, pin: String, connectTimeoutMs: Int = EXTERNAL_CONNECT_TIMEOUT_MS) {
        val opened = openEndpoint(LanDiscovery.Endpoint(host, port), pin, connectTimeoutMs) { s ->
            rawSocket = s
            active = s
        }
        rawSocket = opened.rawSocket
        active = opened.sslSocket
        input = opened.input
        output = opened.output
    }

    private fun openEndpoint(
        ep: LanDiscovery.Endpoint,
        pin: String,
        connectTimeoutMs: Int,
        onSocketCreated: ((Socket) -> Unit)? = null,
    ): OpenedEndpoint {
        val trust = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) { error("Client trust not used") }
            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                if (chain.isEmpty() || sha(chain[0].encoded) != pin) {
                    throw java.security.cert.CertificateException("PC certificate changed; pair again on the PC")
                }
                chain[0].checkValidity()
            }
        }
        val tls = SSLContext.getInstance("TLS").apply { init(null, arrayOf(trust), null) }
        val socket = Socket()
        socket.tcpNoDelay = true // Framed TLS control messages must not wait for delayed TCP acknowledgements.
        onSocketCreated?.invoke(socket)
        try {
            if (networkPolicy != null) networkPolicy.connect(socket, ep.host, ep.port, connectTimeoutMs, enforceWifiOnly)
            else socket.connect(InetSocketAddress(ep.host, ep.port), connectTimeoutMs)
            socket.soTimeout = 10_000
            val ssl = tls.socketFactory.createSocket(socket, ep.host, ep.port, true) as SSLSocket
            ssl.enabledProtocols = ssl.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
            ssl.startHandshake()
            ssl.soTimeout = 45_000
            return OpenedEndpoint(ep, socket, ssl, DataInputStream(ssl.inputStream), DataOutputStream(ssl.outputStream))
        } catch (e: Exception) {
            runCatching { networkPolicy?.release(socket) ?: socket.close() }
            if (rawSocket === socket) {
                rawSocket = null
                active = null
            }
            throw e
        }
    }
    companion object {
        internal const val LAN_CONNECT_TIMEOUT_MS = 1_000
        internal const val EXTERNAL_CONNECT_TIMEOUT_MS = 10_000
        internal const val LAN_DISCOVERY_TIMEOUT_MS = 450

        internal fun isCertificateMismatch(e: Throwable): Boolean {
            var cur: Throwable? = e
            var depth = 0
            while (cur != null && depth++ < 16) {
                if (cur is java.security.cert.CertificateException) return true
                cur = cur.cause
            }
            return false
        }

        internal fun isFatalConnectError(e: Exception, cancelled: Boolean): Boolean =
            cancelled ||
                e is SyncWifiRequiredException ||
                isCertificateMismatch(e) ||
                e !is java.io.IOException

        internal fun readEndpoint(obj: JSONObject?): LanDiscovery.Endpoint? {
            if (obj == null) return null
            val host = obj.optString("host").trim()
            val port = obj.optInt("port", 0)
            if (host.isEmpty() || port !in 1..65535) return null
            return LanDiscovery.Endpoint(host, port)
        }

        internal fun readLanEndpoints(obj: JSONObject): List<LanDiscovery.Endpoint> {
            val arr = obj.optJSONArray("lanEndpoints") ?: return emptyList()
            val out = LinkedHashSet<LanDiscovery.Endpoint>()
            for (i in 0 until arr.length()) {
                val ep = readEndpoint(arr.optJSONObject(i))
                if (ep != null && LanDiscovery.isPrivateLanIp(ep.host)) out += ep
            }
            return out.toList()
        }

        internal fun encodeEndpoints(endpoints: List<LanDiscovery.Endpoint>): org.json.JSONArray {
            val arr = org.json.JSONArray()
            for (ep in endpoints) {
                arr.put(JSONObject().put("host", ep.host).put("port", ep.port))
            }
            return arr
        }

        /** Splits a peer connection into ordered LAN candidates and external candidates without losing either. */
        internal fun candidatePlan(connection: JSONObject): Pair<List<LanDiscovery.Endpoint>, List<LanDiscovery.Endpoint>> {
            val lan = LinkedHashSet<LanDiscovery.Endpoint>()
            val external = LinkedHashSet<LanDiscovery.Endpoint>()

            val activeHost = connection.optString("host").trim()
            val activePort = connection.optInt("port", 0)
            val active = if (activeHost.isNotEmpty() && activePort in 1..65535) {
                LanDiscovery.Endpoint(activeHost, activePort)
            } else null

            if (active != null && LanDiscovery.isPrivateLanIp(active.host)) lan += active
            lan += readLanEndpoints(connection)

            readEndpoint(connection.optJSONObject("externalEndpoint"))?.let { ep ->
                if (LanDiscovery.isPrivateLanIp(ep.host)) lan += ep else external += ep
            }
            if (active != null && !LanDiscovery.isPrivateLanIp(active.host)) external += active

            return lan.toList() to external.toList()
        }

        internal fun retriesBusy(op: String): Boolean = op in setOf(
            "mesh_gossip","mesh_pull","mesh_push","mesh_folder_art",
            "roots","tree","plan","plan_status","manifest","read","verify","capabilities","state","preference_delta","preference_results",
            "app_release","app_apk_read",
            "file_open","file_revision","file_schedule","file_rows","file_baseline","file_probe","file_verify","file_ack",
            "file_delta","file_delta_rows","file_delta_commit","file_audio_layout","file_reuse_audio",
            "file_begin","file_chunk","file_finish","file_delete","file_upload_status","file_read","file_abort",
            "file_fingerprint","file_rename",
            "file_conflict","file_conflict_choose","file_conflict_clear","file_conflict_status")

        internal fun busyRetryDelayMs(op: String, attempt: Int): Long = when {
            op.startsWith("mesh_") || op == "preference_delta" -> 500L * (attempt + 1)
            op == "app_apk_read" || op == "app_release" -> 800L * (attempt + 1)
            else -> 1_500L * (attempt + 1)
        }
        private val remoteCancellation = java.util.concurrent.ThreadPoolExecutor(1,1,0L,java.util.concurrent.TimeUnit.MILLISECONDS,
            java.util.concurrent.ArrayBlockingQueue<Runnable>(4),java.util.concurrent.ThreadFactory { task -> Thread(task,"LAN plan cancellation").apply { isDaemon=true } },java.util.concurrent.ThreadPoolExecutor.AbortPolicy())
        private val pacingGate = Any()
        private var nextRequest = 0L
        private fun requestDelay(): Long = synchronized(pacingGate) {
            val now=System.nanoTime(); val at=maxOf(now,nextRequest)
            nextRequest=at+20_000_000L
            maxOf(0L,(at-now)/1_000_000L)
        }

        internal fun requirePairedCapabilities(capabilities: JSONObject) {
            val permissions=capabilities.optJSONObject("permissions")
            if (permissions == null || listOf("readMusic","writeSync","writeFiles","deleteFiles","manageLearning","downloadLearning").any { !permissions.optBoolean(it) })
                throw LanRemoteException("upgrade_required", "Upgrade the PC to enable all paired-device sync capabilities; no individual permission selection is needed.")
        }

        private val UNAUTHENTICATED_OPS = setOf("pair", "lan_pair_request", "lan_pair_status", "lan_pair_cancel")

        internal fun requestLimit(op: String): Int = when(op) { "pair", "auth", "mesh_challenge", "mesh_auth", "lan_pair_request", "lan_pair_status", "lan_pair_cancel" -> 4096; "state" -> 32_000_000; "preference_delta", "mesh_push" -> 4_000_000; "mesh_gossip", "file_chunk" -> 512*1024; else -> 64 * 1024 }

        fun sha(bytes: ByteArray): String = MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02x".format(it) }
        fun relative(path: String, root: Boolean = false): String {
            if (path.isEmpty() && root) return path
            require(path.length <= 2048 && !path.contains('\\') && !path.contains(':')) { "Unsafe path" }
            for (part in path.split('/')) require(part.isNotEmpty() && !part.startsWith('.') && !part.endsWith('.') && !part.endsWith(' ') &&
                part.none { it < ' ' || it in "<>\"|?*" } && !Regex("(?i)^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])($|\\.)").containsMatchIn(part)) { "Unsafe path component" }
            return path
        }
    }
}

internal class LanRemoteException(val code: String, message: String) : java.io.IOException(message)
