package com.example.porciapp.data.sync

import android.Manifest
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import com.example.porciapp.MainActivity
import com.example.porciapp.R
import com.example.porciapp.data.repository.CatalogNotificacion
import com.example.porciapp.data.repository.CatalogTarea

object LocalNotificationHelper {
    private const val CHANNEL_ID = "agropig_alertas"
    private const val PREFS_NAME = "agropig_notif_prefs"
    private const val KEY_LAST_ALERT_MS = "last_alert_notif_ms"
    private const val THROTTLE_MS = 60L * 60L * 1000L // 1 hora

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return
        val channel = NotificationChannel(
            CHANNEL_ID,
            "Alertas & Tareas AgroPig",
            NotificationManager.IMPORTANCE_HIGH
        ).apply {
            description = "Notificaciones de partos inminentes, silos bajos, vacunas y tareas urgentes."
        }
        manager.createNotificationChannel(channel)
    }

    fun notifyUrgentItemsIfNeeded(
        context: Context,
        tareas: List<CatalogTarea>,
        notificaciones: List<CatalogNotificacion>
    ) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val granted = ContextCompat.checkSelfPermission(
                context,
                Manifest.permission.POST_NOTIFICATIONS
            ) == PackageManager.PERMISSION_GRANTED
            if (!granted) return
        }

        val criticas = notificaciones.filter {
            !it.leida && (it.severidad.equals("critica", true) || it.tipo.equals("reproduccion", true))
        }
        val urgentes = tareas.filter {
            !it.estado.equals("completada", true) &&
                (it.prioridad.equals("urgente", true) || it.prioridad.equals("alta", true))
        }
        if (criticas.isEmpty() && urgentes.isEmpty()) return

        val prefs = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)
        val now = System.currentTimeMillis()
        val last = prefs.getLong(KEY_LAST_ALERT_MS, 0L)
        if (now - last < THROTTLE_MS) return

        ensureChannel(context)
        val manager = context.getSystemService(Context.NOTIFICATION_SERVICE) as? NotificationManager ?: return

        val summaryTitle = when {
            criticas.isNotEmpty() -> "AgroPig · ${criticas.size} alerta(s) crítica(s)"
            else -> "AgroPig · ${urgentes.size} tarea(s) prioritaria(s)"
        }
        val firstLine = criticas.firstOrNull()?.let { "${it.titulo}: ${it.mensaje}" }
            ?: urgentes.firstOrNull()?.let { "${it.horaProgramada} · ${it.titulo} (${it.galpon})" }
            ?: "Revisa tu agenda de campo."

        val intent = Intent(context, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pi = PendingIntent.getActivity(
            context,
            1001,
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )

        val notif = NotificationCompat.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.mipmap.ic_launcher)
            .setContentTitle(summaryTitle)
            .setContentText(firstLine)
            .setStyle(NotificationCompat.BigTextStyle().bigText(firstLine))
            .setPriority(NotificationCompat.PRIORITY_HIGH)
            .setAutoCancel(true)
            .setContentIntent(pi)
            .build()

        manager.notify(2701, notif)
        prefs.edit().putLong(KEY_LAST_ALERT_MS, now).apply()
    }
}
