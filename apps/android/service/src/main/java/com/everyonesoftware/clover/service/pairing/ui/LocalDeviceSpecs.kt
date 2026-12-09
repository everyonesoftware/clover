package com.everyonesoftware.clover.service.pairing.ui

import android.app.ActivityManager
import android.content.Context
import android.content.pm.PackageManager
import android.hardware.Sensor
import android.hardware.SensorManager
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.ScanResult
import android.net.wifi.WifiInfo
import android.net.wifi.WifiManager
import android.os.BatteryManager
import android.os.Build
import android.os.StatFs
import android.provider.Settings
import android.view.Display
import com.everyonesoftware.clover.service.pairing.DeviceHardware
import com.everyonesoftware.clover.service.pairing.DeviceOverview
import java.net.Inet4Address
import java.net.Inet6Address
import java.net.InetAddress

/** A foreground, local-only snapshot. Never passed to pairing, the repository, or IPC. */
internal object LocalDeviceSpecs {
    val model: String? get() = known(Build.MODEL)
    val manufacturer: String? get() = known(Build.MANUFACTURER)?.let { value ->
        value.replaceFirstChar { if (it.isLowerCase()) it.titlecase() else it.toString() }
    }
    val isPixel10: Boolean get() = manufacturer.equals("Google", ignoreCase = true) &&
        model.equals("Pixel 10", ignoreCase = true)

    data class Storage(val available: Long, val total: Long)
    data class Link(val transport: Int, val ipv4: List<String>?, val ipv6: List<String>?, val wifiBand: String?)
    data class LinkCapabilities(val transport: Int?, val wifiBand: String?)
    data class NetworkLinks(private val known: List<Link>, private val complete: Boolean) {
        // No matching link is only a negative reading when every network could be classified.
        fun forTransport(transport: Int): List<Link>? = known.filter { it.transport == transport }
            .takeIf { it.isNotEmpty() || complete }
    }
    data class Wifi(val supported: Boolean, val standards: List<String>, val bands: List<String>)
    data class Snapshot(
        val name: String?, val storage: Storage?, val processor: String?, val logicalProcessors: Int,
        val ramBytes: Long?, val wifi: Wifi, val links: NetworkLinks?, val sensors: List<String>?,
        val display: Display.Mode?, val batteryPercent: Int?, val bluetooth: Boolean, val nfc: Boolean,
        val usbHost: Boolean,
    )

    fun read(context: Context, display: Display.Mode?): Snapshot {
        val packages = context.packageManager
        return Snapshot(
            name = readOrNull { known(Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME)) },
            storage = storage(context),
            processor = processor(),
            logicalProcessors = Runtime.getRuntime().availableProcessors(),
            ramBytes = ram(context),
            wifi = wifi(context),
            links = links(context),
            sensors = sensors(context),
            display = display,
            batteryPercent = readOrNull {
                context.getSystemService(BatteryManager::class.java)?.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY)
                    ?.takeIf { it in 0..100 }
            },
            bluetooth = packages.hasSystemFeature(PackageManager.FEATURE_BLUETOOTH) ||
                packages.hasSystemFeature(PackageManager.FEATURE_BLUETOOTH_LE),
            nfc = packages.hasSystemFeature(PackageManager.FEATURE_NFC),
            usbHost = packages.hasSystemFeature(PackageManager.FEATURE_USB_HOST),
        )
    }

    /** Fresh inventory, limited at collection to the explicit remote wire fields. */
    fun readShareable(context: Context): DeviceHardware {
        val storage = storage(context)
        val names = DeviceOverview.sensorNames(sensors(context))
        return DeviceHardware(DeviceOverview.safeText(model), DeviceOverview.safeText(Build.VERSION.RELEASE?.let { "Android $it" }),
            DeviceOverview.safeText(Build.SUPPORTED_ABIS.firstOrNull()), DeviceOverview.safeText(processor()),
            Runtime.getRuntime().availableProcessors().takeIf { it in 1..65535 }, storage?.total, storage?.available,
            ram(context), names)
    }

    private fun ram(context: Context) = readOrNull {
        val manager = context.getSystemService(ActivityManager::class.java) ?: return@readOrNull null
        ActivityManager.MemoryInfo().also(manager::getMemoryInfo).totalMem.takeIf { it > 0 }
    }

    private fun storage(context: Context) = readOrNull {
        val stat = StatFs(context.filesDir.absolutePath)
        val total = stat.totalBytes
        val available = stat.availableBytes
        if (total > 0 && available in 0..total) Storage(available, total) else null
    }

    private fun processor() = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) known(Build.SOC_MODEL)?.let { model ->
        listOfNotNull(known(Build.SOC_MANUFACTURER)?.takeUnless { model.startsWith(it, ignoreCase = true) }, model).joinToString(" ")
    } else null

    private fun sensors(context: Context) = readOrNull {
        context.getSystemService(SensorManager::class.java)?.getSensorList(Sensor.TYPE_ALL)
            ?.mapNotNull { known(it.name) }?.distinct()?.sorted()
    }

    private fun wifi(context: Context): Wifi {
        val supported = context.packageManager.hasSystemFeature(PackageManager.FEATURE_WIFI)
        val manager = if (supported) context.getSystemService(WifiManager::class.java) else null
        val standards = mutableListOf<String>()
        val bands = mutableListOf<String>()
        if (manager != null) {
            // False can also mean the driver did not report capability; display only positive readings.
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                fun standard(type: Int, label: String) {
                    if (readOrNull { manager.isWifiStandardSupported(type) } == true) standards.add(label)
                }
                standard(ScanResult.WIFI_STANDARD_11N, "Wi-Fi 4")
                standard(ScanResult.WIFI_STANDARD_11AC, "Wi-Fi 5")
                standard(ScanResult.WIFI_STANDARD_11AX, "Wi-Fi 6")
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) standard(ScanResult.WIFI_STANDARD_11BE, "Wi-Fi 7")
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && readOrNull { manager.is24GHzBandSupported } == true) bands.add("2.4 GHz")
            if (readOrNull { manager.is5GHzBandSupported } == true) bands.add("5 GHz")
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && readOrNull { manager.is6GHzBandSupported } == true) bands.add("6 GHz")
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S && readOrNull { manager.is60GHzBandSupported } == true) bands.add("60 GHz")
        }
        return Wifi(supported, standards, bands)
    }

    @Suppress("DEPRECATION") // One on-demand snapshot; allNetworks includes non-default Wi-Fi and VPN.
    private fun links(context: Context): NetworkLinks? = readOrNull {
        val manager = context.getSystemService(ConnectivityManager::class.java) ?: return@readOrNull null
        readLinks(manager.allNetworks.asList(), { network ->
            manager.getNetworkCapabilities(network)?.let(::linkCapabilities)
        }, { network -> manager.getLinkProperties(network)?.linkAddresses?.map { it.address } })
    }

    private fun linkCapabilities(caps: NetworkCapabilities): LinkCapabilities {
        // A VPN may also advertise the underlying transport. Keep its addresses separate.
        val transport = listOf(NetworkCapabilities.TRANSPORT_VPN, NetworkCapabilities.TRANSPORT_WIFI,
            NetworkCapabilities.TRANSPORT_ETHERNET, NetworkCapabilities.TRANSPORT_CELLULAR)
            .firstOrNull(caps::hasTransport)
        val band = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && transport == NetworkCapabilities.TRANSPORT_WIFI) {
            readOrNull {
                when ((caps.transportInfo as? WifiInfo)?.frequency) {
                    in 2400..2500 -> "2.4 GHz"
                    in 4900..5924 -> "5 GHz"
                    in 5925..7125 -> "6 GHz"
                    in 57000..71000 -> "60 GHz"
                    else -> null
                }
            }
        } else null
        return LinkCapabilities(transport, band)
    }

    fun <T> readLinks(
        networks: List<T>, capabilities: (T) -> LinkCapabilities?, addresses: (T) -> List<InetAddress>?,
    ): NetworkLinks {
        var complete = true
        val known = networks.mapNotNull { network ->
            val caps = readOrNull { capabilities(network) }
            if (caps == null) {
                // The network may have disappeared since enumeration, or Android may not expose it.
                complete = false
                return@mapNotNull null
            }
            val transport = caps.transport ?: return@mapNotNull null
            val local = readOrNull { addresses(network) }
                ?.filterNot { it.isLoopbackAddress || it.isAnyLocalAddress || it.isMulticastAddress }
            Link(transport, local?.filterIsInstance<Inet4Address>()?.mapNotNull { it.hostAddress },
                local?.filterIsInstance<Inet6Address>()?.mapNotNull { it.hostAddress }, caps.wifiBand)
        }
        return NetworkLinks(known, complete)
    }

    private fun known(value: String?): String? = value?.trim()?.takeIf {
        it.isNotEmpty() && !it.equals(Build.UNKNOWN, ignoreCase = true)
    }

    private inline fun <T> readOrNull(block: () -> T): T? = try {
        block()
    } catch (_: RuntimeException) {
        null
    }
}
