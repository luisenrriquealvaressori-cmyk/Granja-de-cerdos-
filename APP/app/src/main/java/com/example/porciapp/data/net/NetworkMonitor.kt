package com.example.porciapp.data.net

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

/**
 * Observa en tiempo real la conectividad de red del dispositivo para alternar
 * entre modo offline SQLite y sincronización automática al recuperar señal.
 */
class NetworkMonitor private constructor(context: Context) {

    private val cm = context.applicationContext
        .getSystemService(Context.CONNECTIVITY_SERVICE) as? ConnectivityManager

    private val _isOnline = MutableStateFlow(evaluateOnlineState())
    val isOnline: StateFlow<Boolean> = _isOnline.asStateFlow()

    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(network: Network) {
            val caps = cm?.getNetworkCapabilities(network)
            _isOnline.value = if (caps != null) hasUsableTransport(caps) else evaluateOnlineState()
        }

        override fun onLost(network: Network) {
            _isOnline.value = evaluateOnlineState()
        }

        override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
            _isOnline.value = hasUsableTransport(networkCapabilities) || evaluateOnlineState()
        }

        override fun onUnavailable() {
            _isOnline.value = false
        }
    }

    init {
        try {
            cm?.registerDefaultNetworkCallback(callback)
        } catch (_: Exception) {
            _isOnline.value = evaluateOnlineState()
        }
    }

    fun isCurrentlyOnline(): Boolean {
        val current = evaluateOnlineState()
        _isOnline.value = current
        return current
    }

    private fun evaluateOnlineState(): Boolean {
        val manager = cm ?: return false
        val active = manager.activeNetwork ?: return false
        val caps = manager.getNetworkCapabilities(active) ?: return false
        return hasUsableTransport(caps)
    }

    private fun hasUsableTransport(caps: NetworkCapabilities): Boolean {
        val hasInternet = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
        val hasTransport = caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) ||
            caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        return hasInternet && hasTransport
    }

    companion object {
        @Volatile
        private var instance: NetworkMonitor? = null

        fun get(context: Context): NetworkMonitor =
            instance ?: synchronized(this) {
                instance ?: NetworkMonitor(context).also { instance = it }
            }
    }
}
