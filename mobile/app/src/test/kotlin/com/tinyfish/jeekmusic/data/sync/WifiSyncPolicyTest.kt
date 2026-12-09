package com.tinyfish.jeekmusic.data.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WifiSyncPolicyTest {
    @Test fun normalizeWifiSsidStripsQuotesAndRejectsPlaceholders() {
        assertEquals("Home_5G", normalizeWifiSsid("\"Home_5G\""))
        assertEquals("Office WiFi", normalizeWifiSsid("  \"Office WiFi\"  "))
        assertNull(normalizeWifiSsid(""))
        assertNull(normalizeWifiSsid("   "))
        assertNull(normalizeWifiSsid("\"<unknown ssid>\""))
        assertNull(normalizeWifiSsid("<unknown ssid>"))
        assertNull(normalizeWifiSsid("0x"))
    }

    @Test fun excludedWifiListDeduplicatesCaseInsensitively() {
        val list = normalizeWifiSsidList(listOf("Office_5G", "\"office_5g\"", "  CafeWiFi ", "<unknown ssid>", "CAFEWIFI"))
        assertEquals(listOf("Office_5G", "CafeWiFi"), list)
        assertTrue(isWifiSsidExcluded("office_5g", list))
        assertTrue(isWifiSsidExcluded("\"Office_5G\"", list))
        assertFalse(isWifiSsidExcluded("Home_5G", list))
        assertFalse(isWifiSsidExcluded("<unknown ssid>", list))
    }

    @Test fun syncNetworkStateBlocksExcludedWifiEvenWhenWifiOnlyIsFalse() {
        val excluded = listOf("OfficeWiFi", "PhoneHotspot")

        val blocked = findBlockedWifiSsid(wifiConnected = true, currentWifiSsid = "\"officewifi\"", excludedWifiSsids = excluded)
        assertEquals("officewifi", blocked)

        val stateWithWifiOnlyOff = SyncNetworkState(
            wifiOnly = false,
            wifiConnected = true,
            excludedWifis = excluded,
            currentWifiSsid = "officewifi",
            blockedWifiSsid = blocked,
        )
        assertTrue(stateWithWifiOnlyOff.waitingForWifi)

        val allowed = findBlockedWifiSsid(wifiConnected = true, currentWifiSsid = "Home_5G", excludedWifiSsids = excluded)
        assertNull(allowed)
        val stateAllowed = SyncNetworkState(
            wifiOnly = true,
            wifiConnected = true,
            excludedWifis = excluded,
            currentWifiSsid = "Home_5G",
            blockedWifiSsid = allowed,
        )
        assertFalse(stateAllowed.waitingForWifi)

        val disconnected = findBlockedWifiSsid(wifiConnected = false, currentWifiSsid = "OfficeWiFi", excludedWifiSsids = excluded)
        assertNull(disconnected)
    }

    @Test fun mergeWifiCandidatesOrdersByPriorityAndSignalAndDeduplicates() {
        val merged = mergeWifiCandidates(
            listOf(
                WifiCandidate("OldCafe", WifiCandidateSource.KNOWN),
                WifiCandidate("Office_5G", WifiCandidateSource.NEARBY, signalLevel = -70),
                WifiCandidate("office_5g", WifiCandidateSource.NEARBY, signalLevel = -45),
                WifiCandidate("Home_5G", WifiCandidateSource.KNOWN),
                WifiCandidate("\"Home_5G\"", WifiCandidateSource.CURRENT, signalLevel = Int.MAX_VALUE),
                WifiCandidate("SavedHotspot", WifiCandidateSource.SAVED),
                WifiCandidate("StrongNearby", WifiCandidateSource.NEARBY, signalLevel = -38),
                WifiCandidate("<unknown ssid>", WifiCandidateSource.NEARBY, signalLevel = -10),
            ),
        )

        assertEquals(
            listOf("Home_5G", "StrongNearby", "office_5g", "SavedHotspot", "OldCafe"),
            merged.map { it.ssid },
        )
        assertEquals(WifiCandidateSource.CURRENT, merged[0].source)
        assertEquals(WifiCandidateSource.NEARBY, merged[1].source)
        assertEquals(-45, merged[2].signalLevel)
        assertEquals(WifiCandidateSource.SAVED, merged[3].source)
        assertEquals(WifiCandidateSource.KNOWN, merged[4].source)
    }

    @Test fun vpnNetworkSkipsExplicitSocketBindingOnlyForPrivateLanIps() {
        assertFalse(SyncNetworkPolicy.shouldBindSocketToNetwork(isVpn = true, host = "192.168.1.7"))
        assertFalse(SyncNetworkPolicy.shouldBindSocketToNetwork(isVpn = true, host = "10.0.0.5"))
        assertTrue(SyncNetworkPolicy.shouldBindSocketToNetwork(isVpn = true, host = "h.198059.xyz"))
        assertTrue(SyncNetworkPolicy.shouldBindSocketToNetwork(isVpn = false, host = "192.168.1.7"))
        assertTrue(SyncNetworkPolicy.shouldBindSocketToNetwork(isVpn = false, host = "h.198059.xyz"))
    }

    @Test fun tieredWifiPolicyBlocksOnlyWifiEnforcedOperationsWhenWaitingForWifi() {
        assertFalse(SyncNetworkPolicy.blocksConnection(waitingForWifi = true, enforceWifiOnly = false))
        assertTrue(SyncNetworkPolicy.blocksConnection(waitingForWifi = true, enforceWifiOnly = true))
        assertFalse(SyncNetworkPolicy.blocksConnection(waitingForWifi = false, enforceWifiOnly = true))
        assertFalse(SyncNetworkPolicy.blocksConnection(waitingForWifi = false, enforceWifiOnly = false))
    }
}
