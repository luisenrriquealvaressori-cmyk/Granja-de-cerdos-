package com.example.porciapp.ui.screens

import android.Manifest
import android.content.Intent
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Login
import androidx.compose.material.icons.automirrored.filled.Logout
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.example.porciapp.data.local.entities.AsistenciaEntity
import com.example.porciapp.data.local.entities.CatGalponEntity
import com.example.porciapp.data.location.CapturedLocation
import com.example.porciapp.data.location.LocationHelper
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogAsistenciaEquipo
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.FieldTopBar
import com.example.porciapp.ui.components.TactileButton
import com.example.porciapp.ui.components.TactileCard
import com.example.porciapp.ui.theme.*
import kotlinx.coroutines.launch
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.UUID
import kotlin.math.roundToInt

@Composable
fun AsistenciaScreen(
    activeProfile: UserProfile,
    misAsistencias: List<AsistenciaEntity>,
    galponesCatalog: List<CatGalponEntity>,
    uiPrefs: WorkspaceUiPreferences,
    isOnline: Boolean,
    isSyncing: Boolean,
    onBackClick: () -> Unit,
    onRefreshCatalog: () -> Unit,
    onSaveAsistencia: (AsistenciaEntity) -> Unit
) {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val catalogState by CatalogStore.get(context).catalog.collectAsState()
    val isAdmin = activeProfile.rol == UserRole.ADMINISTRADOR

    var selectedTab by remember { mutableIntStateOf(0) } // 0 = Mi Asistencia, 1 = Equipo (solo Admin)
    var hasPermission by remember { mutableStateOf(LocationHelper.hasLocationPermission(context)) }
    var locationEnabled by remember { mutableStateOf(LocationHelper.isLocationEnabled(context)) }
    var isLocating by remember { mutableStateOf(false) }
    var currentLocation by remember { mutableStateOf<CapturedLocation?>(null) }
    var gpsErrorMsg by remember { mutableStateOf<String?>(null) }

    val galponOpciones = remember(galponesCatalog, catalogState.galpones) {
        val base = if (galponesCatalog.isNotEmpty()) {
            galponesCatalog.map { it.nombre }
        } else {
            catalogState.galpones.map { it.nombre }
        }
        (listOf("Entrada Principal", "Toda la Granja") + base).distinct()
    }

    val turnoDefault = remember(uiPrefs.turnoPredeterminado) {
        when (uiPrefs.turnoPredeterminado.uppercase()) {
            "TUR-TAR" -> "Tarde"
            "TUR-NOC" -> "Noche"
            "TUR-COMP" -> "Jornada Completa"
            else -> "Mañana"
        }
    }

    var galponSeleccionado by remember(uiPrefs.galponPredeterminado, galponOpciones) {
        val pre = galponOpciones.firstOrNull {
            uiPrefs.galponPredeterminado.isNotBlank() && it.contains(uiPrefs.galponPredeterminado, ignoreCase = true)
        } ?: "Entrada Principal"
        mutableStateOf(pre)
    }
    var turnoSeleccionado by remember(turnoDefault) { mutableStateOf(turnoDefault) }
    var nota by remember { mutableStateOf("") }

    var pendingTipoSinGps by remember { mutableStateOf<String?>(null) }
    var teamSearch by remember { mutableStateOf("") }
    var teamTipoFilter by remember { mutableStateOf("TODOS") }

    fun refreshGps() {
        hasPermission = LocationHelper.hasLocationPermission(context)
        locationEnabled = LocationHelper.isLocationEnabled(context)
        if (!hasPermission) {
            gpsErrorMsg = "Activa el permiso de ubicación para registrar dónde marcas tu asistencia."
            return
        }
        if (!locationEnabled) {
            gpsErrorMsg = "La ubicación del teléfono está apagada. Enciéndela para obtener tu coordenada."
            return
        }
        scope.launch {
            isLocating = true
            gpsErrorMsg = null
            val loc = LocationHelper.getCurrentLocation(context, timeoutMs = 9_000L)
            if (loc != null) {
                currentLocation = loc
                gpsErrorMsg = null
            } else {
                gpsErrorMsg = "No se obtuvo señal GPS todavía. Acércate a un área abierta o intenta de nuevo."
            }
            isLocating = false
        }
    }

    val permissionLauncher = rememberLauncherForActivityResult(
        contract = ActivityResultContracts.RequestMultiplePermissions()
    ) { result ->
        val granted = result[Manifest.permission.ACCESS_FINE_LOCATION] == true ||
            result[Manifest.permission.ACCESS_COARSE_LOCATION] == true
        hasPermission = granted
        if (granted) {
            refreshGps()
        } else {
            gpsErrorMsg = "Sin permiso de ubicación no se puede guardar la coordenada del punto donde marcas."
        }
    }

    LaunchedEffect(Unit) {
        hasPermission = LocationHelper.hasLocationPermission(context)
        locationEnabled = LocationHelper.isLocationEnabled(context)
        if (hasPermission && locationEnabled) {
            refreshGps()
        }
    }

    fun guardarMarca(tipo: String, loc: CapturedLocation?) {
        val now = System.currentTimeMillis()
        val display = SimpleDateFormat("dd/MM/yyyy HH:mm", Locale.getDefault()).format(Date(now))
        val entity = AsistenciaEntity(
            id = UUID.randomUUID().toString(),
            usuarioNombre = activeProfile.nombre,
            usuarioRol = activeProfile.rol.titulo,
            tipoRegistro = tipo,
            turno = turnoSeleccionado,
            galponArea = galponSeleccionado,
            fechaHoraMs = now,
            fechaHoraDisplay = display,
            latitud = loc?.latitud,
            longitud = loc?.longitud,
            precisionMetros = loc?.precisionMetros?.toDouble(),
            observaciones = nota.trim(),
            sincronizado = false
        )
        onSaveAsistencia(entity)
        nota = ""
    }

    fun handleMarkClick(tipo: String) {
        val loc = currentLocation
        if (loc != null) {
            guardarMarca(tipo, loc)
            return
        }
        hasPermission = LocationHelper.hasLocationPermission(context)
        locationEnabled = LocationHelper.isLocationEnabled(context)
        if (!hasPermission) {
            permissionLauncher.launch(
                arrayOf(
                    Manifest.permission.ACCESS_FINE_LOCATION,
                    Manifest.permission.ACCESS_COARSE_LOCATION
                )
            )
            return
        }
        if (locationEnabled) {
            scope.launch {
                isLocating = true
                gpsErrorMsg = null
                val fresh = LocationHelper.getCurrentLocation(context, timeoutMs = 7_500L)
                isLocating = false
                if (fresh != null) {
                    currentLocation = fresh
                    guardarMarca(tipo, fresh)
                } else {
                    pendingTipoSinGps = tipo
                }
            }
        } else {
            pendingTipoSinGps = tipo
        }
    }

    if (pendingTipoSinGps != null) {
        val tipoPend = pendingTipoSinGps!!
        AlertDialog(
            onDismissRequest = { pendingTipoSinGps = null },
            icon = { Icon(Icons.Default.LocationOff, contentDescription = null, tint = FieldWarning) },
            title = { Text("Sin señal de ubicación", fontWeight = FontWeight.Bold) },
            text = {
                Text(
                    "El celular no logró captar tu coordenada GPS en este momento. ¿Deseas intentar buscar ubicación otra vez o guardar la marca sin coordenada?",
                    style = MaterialTheme.typography.bodyMedium
                )
            },
            confirmButton = {
                Button(onClick = {
                    pendingTipoSinGps = null
                    guardarMarca(tipoPend, null)
                }) {
                    Text("Guardar así")
                }
            },
            dismissButton = {
                TextButton(onClick = {
                    pendingTipoSinGps = null
                    refreshGps()
                }) {
                    Text("Buscar GPS")
                }
            }
        )
    }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(FieldBackground)
    ) {
        FieldTopBar(
            title = "Asistencia",
            subtitle = "${activeProfile.nombre} • ${activeProfile.rol.titulo}",
            onBackClick = onBackClick,
            statusText = if (isOnline) "En línea" else "Sin señal",
            statusIcon = if (isOnline) Icons.Default.Wifi else Icons.Default.WifiOff
        )

        if (isAdmin) {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(horizontal = 16.dp, vertical = 10.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                val tabs = listOf(
                    "Mi Asistencia" to 0,
                    "Equipo (${catalogState.asistenciasEquipo.size})" to 1
                )
                tabs.forEach { (label, idx) ->
                    val active = selectedTab == idx
                    Surface(
                        color = if (active) FieldPrimary else FieldSurfaceContainerLowest,
                        shape = RoundedCornerShape(12.dp),
                        border = BorderStroke(1.dp, if (active) FieldPrimary else FieldOutlineVariant),
                        modifier = Modifier
                            .weight(1f)
                            .clip(RoundedCornerShape(12.dp))
                            .clickable {
                                selectedTab = idx
                                if (idx == 1 && isOnline) onRefreshCatalog()
                            }
                    ) {
                        Box(
                            modifier = Modifier.padding(vertical = 10.dp),
                            contentAlignment = Alignment.Center
                        ) {
                            Text(
                                text = label,
                                style = MaterialTheme.typography.labelLarge,
                                fontWeight = FontWeight.Bold,
                                color = if (active) Color.White else FieldOnSurface
                            )
                        }
                    }
                }
            }
        }

        if (selectedTab == 0 || !isAdmin) {
            LazyColumn(
                modifier = Modifier.fillMaxSize(),
                contentPadding = PaddingValues(16.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
                // 1. TARJETA DE UBICACIÓN GPS
                item {
                    val loc = currentLocation
                    val cardBg = when {
                        loc != null -> FieldPrimaryContainer.copy(alpha = 0.14f)
                        !hasPermission || !locationEnabled -> FieldWarningContainer.copy(alpha = 0.25f)
                        else -> FieldSurfaceContainerLowest
                    }
                    TactileCard(backgroundColor = cardBg) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.SpaceBetween
                        ) {
                            Row(
                                verticalAlignment = Alignment.CenterVertically,
                                modifier = Modifier.weight(1f)
                            ) {
                                Icon(
                                    imageVector = when {
                                        isLocating -> Icons.Default.GpsNotFixed
                                        loc != null -> Icons.Default.MyLocation
                                        else -> Icons.Default.LocationSearching
                                    },
                                    contentDescription = null,
                                    tint = if (loc != null) FieldPrimary else FieldWarning,
                                    modifier = Modifier.size(26.dp)
                                )
                                Spacer(modifier = Modifier.width(10.dp))
                                Column {
                                    Text(
                                        text = when {
                                            isLocating -> "Buscando tu ubicación..."
                                            loc != null -> "Ubicación lista para marcar"
                                            !hasPermission -> "Permiso de ubicación necesario"
                                            !locationEnabled -> "Ubicación apagada"
                                            else -> "Sin coordenada capturada"
                                        },
                                        style = MaterialTheme.typography.titleSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurface
                                    )
                                    if (loc != null) {
                                        val coords = String.format(
                                            Locale.US,
                                            "Lat %.6f • Lon %.6f (±%d m)",
                                            loc.latitud,
                                            loc.longitud,
                                            loc.precisionMetros.roundToInt()
                                        )
                                        Text(
                                            text = coords,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = FieldPrimary,
                                            fontWeight = FontWeight.SemiBold
                                        )
                                    } else if (!gpsErrorMsg.isNullOrBlank()) {
                                        Text(
                                            text = gpsErrorMsg!!,
                                            style = MaterialTheme.typography.bodySmall,
                                            color = FieldOnSurfaceVariant
                                        )
                                    }
                                }
                            }
                            if (isLocating) {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(22.dp),
                                    strokeWidth = 2.5.dp,
                                    color = FieldPrimary
                                )
                            }
                        }

                        Spacer(modifier = Modifier.height(10.dp))

                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            when {
                                !hasPermission -> {
                                    TactileButton(
                                        onClick = {
                                            permissionLauncher.launch(
                                                arrayOf(
                                                    Manifest.permission.ACCESS_FINE_LOCATION,
                                                    Manifest.permission.ACCESS_COARSE_LOCATION
                                                )
                                            )
                                        },
                                        text = "Permitir Ubicación",
                                        icon = Icons.Default.LocationOn,
                                        modifier = Modifier.weight(1f),
                                        compact = true,
                                        minHeight = 44.dp
                                    )
                                }
                                !locationEnabled -> {
                                    TactileButton(
                                        onClick = {
                                            runCatching {
                                                context.startActivity(
                                                    Intent(Settings.ACTION_LOCATION_SOURCE_SETTINGS).apply {
                                                        addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                                                    }
                                                )
                                            }
                                        },
                                        text = "Encender Ubicación",
                                        icon = Icons.Default.Settings,
                                        backgroundColor = FieldWarning,
                                        contentColor = Color.White,
                                        modifier = Modifier.weight(1f),
                                        compact = true,
                                        minHeight = 44.dp
                                    )
                                    OutlinedButton(
                                        onClick = { refreshGps() },
                                        modifier = Modifier.height(44.dp),
                                        shape = RoundedCornerShape(12.dp)
                                    ) {
                                        Text("Reintentar")
                                    }
                                }
                                else -> {
                                    OutlinedButton(
                                        onClick = { refreshGps() },
                                        enabled = !isLocating,
                                        modifier = Modifier
                                            .weight(1f)
                                            .height(44.dp),
                                        shape = RoundedCornerShape(12.dp)
                                    ) {
                                        Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(18.dp))
                                        Spacer(modifier = Modifier.width(6.dp))
                                        Text("Actualizar GPS", maxLines = 1)
                                    }
                                    if (loc != null) {
                                        OutlinedButton(
                                            onClick = {
                                                LocationHelper.openInMaps(
                                                    context,
                                                    loc.latitud,
                                                    loc.longitud,
                                                    "Mi ubicación en $galponSeleccionado"
                                                )
                                            },
                                            modifier = Modifier
                                                .weight(1f)
                                                .height(44.dp),
                                            shape = RoundedCornerShape(12.dp)
                                        ) {
                                            Icon(Icons.Default.Map, contentDescription = null, modifier = Modifier.size(18.dp))
                                            Spacer(modifier = Modifier.width(6.dp))
                                            Text("Ver mapa", maxLines = 1)
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // 2. ÁREA / GALPÓN, TURNO Y BOTONES DE MARCA
                item {
                    TactileCard {
                        Text(
                            text = "¿Dónde te encuentras?",
                            style = MaterialTheme.typography.titleSmall,
                            fontWeight = FontWeight.Bold,
                            color = FieldOnSurface
                        )
                        Spacer(modifier = Modifier.height(8.dp))
                        LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            items(galponOpciones) { area ->
                                FilterChip(
                                    selected = galponSeleccionado == area,
                                    onClick = { galponSeleccionado = area },
                                    label = { Text(area, maxLines = 1, overflow = TextOverflow.Ellipsis) }
                                )
                            }
                        }

                        Spacer(modifier = Modifier.height(12.dp))
                        Text(
                            text = "Turno de trabajo",
                            style = MaterialTheme.typography.titleSmall,
                            fontWeight = FontWeight.Bold,
                            color = FieldOnSurface
                        )
                        Spacer(modifier = Modifier.height(8.dp))
                        LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            items(listOf("Mañana", "Tarde", "Noche", "Jornada Completa")) { t ->
                                FilterChip(
                                    selected = turnoSeleccionado == t,
                                    onClick = { turnoSeleccionado = t },
                                    label = { Text(t) }
                                )
                            }
                        }

                        Spacer(modifier = Modifier.height(12.dp))
                        OutlinedTextField(
                            value = nota,
                            onValueChange = { nota = it },
                            label = { Text("Nota opcional") },
                            placeholder = { Text("Ej. Llegada a turno, revisión de tolvas...") },
                            singleLine = true,
                            shape = RoundedCornerShape(12.dp),
                            modifier = Modifier.fillMaxWidth()
                        )

                        Spacer(modifier = Modifier.height(14.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            TactileButton(
                                onClick = { handleMarkClick("ENTRADA") },
                                text = "Marcar Entrada",
                                icon = Icons.AutoMirrored.Filled.Login,
                                backgroundColor = FieldPrimary,
                                contentColor = Color.White,
                                enabled = !isLocating,
                                modifier = Modifier.weight(1f)
                            )
                            TactileButton(
                                onClick = { handleMarkClick("SALIDA") },
                                text = "Marcar Salida",
                                icon = Icons.AutoMirrored.Filled.Logout,
                                backgroundColor = Color(0xFFB45309),
                                contentColor = Color.White,
                                enabled = !isLocating,
                                modifier = Modifier.weight(1f)
                            )
                        }

                        Spacer(modifier = Modifier.height(10.dp))
                        TactileButton(
                            onClick = { handleMarkClick("REPORTE_CAMPO") },
                            text = "Reportar Presencia en Galpón",
                            icon = Icons.Default.AddLocationAlt,
                            backgroundColor = FieldSecondaryContainer,
                            contentColor = FieldOnSecondaryContainer,
                            enabled = !isLocating,
                            minHeight = 48.dp,
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                }

                // 3. HISTORIAL PERSONAL DE ASISTENCIAS
                item {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = "Mis marcas recientes (${misAsistencias.size})",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = FieldOnSurface
                        )
                    }
                }

                if (misAsistencias.isEmpty()) {
                    item {
                        TactileCard(backgroundColor = FieldSurfaceContainerLow) {
                            Text(
                                text = "Aún no has marcado asistencia desde este teléfono. Toca Marcar Entrada cuando llegues a la granja.",
                                style = MaterialTheme.typography.bodySmall,
                                color = FieldOnSurfaceVariant
                            )
                        }
                    }
                } else {
                    items(misAsistencias.take(25), key = { it.id }) { item ->
                        AsistenciaItemCard(
                            nombre = item.usuarioNombre,
                            rol = item.usuarioRol,
                            tipoRegistro = item.tipoRegistro,
                            fechaHoraDisplay = item.fechaHoraDisplay,
                            galponArea = item.galponArea,
                            turno = item.turno,
                            latitud = item.latitud,
                            longitud = item.longitud,
                            precisionMetros = item.precisionMetros,
                            observaciones = item.observaciones,
                            estadoEnvio = if (item.sincronizado) "Enviado" else "Por enviar",
                            sincronizado = item.sincronizado,
                            onVerMapa = { lat, lng ->
                                LocationHelper.openInMaps(
                                    context,
                                    lat,
                                    lng,
                                    "${item.usuarioNombre} (${etiquetaTipoAsistencia(item.tipoRegistro)})"
                                )
                            }
                        )
                    }
                }
            }
        } else {
            // PESTAÑA EQUIPO (SOLO ADMINISTRADOR)
            val filteredTeam = remember(catalogState.asistenciasEquipo, teamSearch, teamTipoFilter) {
                catalogState.asistenciasEquipo.filter { item ->
                    val matchTipo = teamTipoFilter == "TODOS" || item.tipoRegistro.equals(teamTipoFilter, ignoreCase = true)
                    val q = teamSearch.trim()
                    val matchQuery = q.isBlank() ||
                        item.usuarioNombre.contains(q, ignoreCase = true) ||
                        item.galponArea.contains(q, ignoreCase = true) ||
                        item.observaciones.contains(q, ignoreCase = true)
                    matchTipo && matchQuery
                }
            }

            LazyColumn(
                modifier = Modifier.fillMaxSize(),
                contentPadding = PaddingValues(16.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                item {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        OutlinedTextField(
                            value = teamSearch,
                            onValueChange = { teamSearch = it },
                            placeholder = { Text("Buscar por nombre o galpón...") },
                            leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                            singleLine = true,
                            shape = RoundedCornerShape(12.dp),
                            modifier = Modifier.weight(1f)
                        )
                        IconButton(onClick = onRefreshCatalog, enabled = !isSyncing) {
                            Icon(Icons.Default.Refresh, contentDescription = "Actualizar", tint = FieldPrimary)
                        }
                    }
                }

                item {
                    LazyRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        val filtros = listOf(
                            "TODOS" to "Todas",
                            "ENTRADA" to "Entradas",
                            "SALIDA" to "Salidas",
                            "REPORTE_CAMPO" to "En Galpón"
                        )
                        items(filtros) { (key, label) ->
                            FilterChip(
                                selected = teamTipoFilter == key,
                                onClick = { teamTipoFilter = key },
                                label = { Text(label) }
                            )
                        }
                    }
                }

                if (filteredTeam.isEmpty()) {
                    item {
                        TactileCard(backgroundColor = FieldSurfaceContainerLow) {
                            Text(
                                text = "Todavía no hay registros de asistencia del equipo.",
                                style = MaterialTheme.typography.bodySmall,
                                color = FieldOnSurfaceVariant
                            )
                        }
                    }
                } else {
                    items(filteredTeam, key = { it.id }) { item: CatalogAsistenciaEquipo ->
                        AsistenciaItemCard(
                            nombre = item.usuarioNombre,
                            rol = item.usuarioRol,
                            tipoRegistro = item.tipoRegistro,
                            fechaHoraDisplay = item.fechaHoraDisplay,
                            galponArea = item.galponArea,
                            turno = item.turno,
                            latitud = item.latitud,
                            longitud = item.longitud,
                            precisionMetros = item.precisionMetros,
                            observaciones = item.observaciones,
                            estadoEnvio = "Confirmado",
                            sincronizado = true,
                            onVerMapa = { lat, lng ->
                                LocationHelper.openInMaps(
                                    context,
                                    lat,
                                    lng,
                                    "${item.usuarioNombre} (${etiquetaTipoAsistencia(item.tipoRegistro)})"
                                )
                            }
                        )
                    }
                }
            }
        }
    }
}

private fun etiquetaTipoAsistencia(tipo: String): String = when (tipo.uppercase()) {
    "SALIDA" -> "Salida"
    "REPORTE_CAMPO" -> "En Galpón"
    else -> "Entrada"
}

@Composable
private fun AsistenciaItemCard(
    nombre: String,
    rol: String,
    tipoRegistro: String,
    fechaHoraDisplay: String,
    galponArea: String,
    turno: String,
    latitud: Double?,
    longitud: Double?,
    precisionMetros: Double?,
    observaciones: String,
    estadoEnvio: String,
    sincronizado: Boolean,
    onVerMapa: (Double, Double) -> Unit
) {
    val (tipoLabel, tipoBg, tipoFg) = when (tipoRegistro.uppercase()) {
        "SALIDA" -> Triple("Salida", Color(0xFFFEF3C7), Color(0xFF92400E))
        "REPORTE_CAMPO" -> Triple("En Galpón", Color(0xFFE0F2FE), Color(0xFF075985))
        else -> Triple("Entrada", Color(0xFFD1FAE5), Color(0xFF065F46))
    }

    TactileCard {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = nombre,
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.Bold,
                    color = FieldOnSurface,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = "$rol • $fechaHoraDisplay",
                    style = MaterialTheme.typography.labelSmall,
                    color = FieldOnSurfaceVariant
                )
            }
            Row(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalAlignment = Alignment.CenterVertically) {
                Surface(color = tipoBg, shape = RoundedCornerShape(8.dp)) {
                    Text(
                        text = tipoLabel,
                        style = MaterialTheme.typography.labelSmall,
                        fontWeight = FontWeight.Bold,
                        color = tipoFg,
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                    )
                }
                Surface(
                    color = if (sincronizado) FieldPrimary.copy(alpha = 0.12f) else FieldWarningContainer.copy(alpha = 0.4f),
                    shape = RoundedCornerShape(8.dp)
                ) {
                    Text(
                        text = estadoEnvio,
                        style = MaterialTheme.typography.labelSmall,
                        fontWeight = FontWeight.SemiBold,
                        color = if (sincronizado) FieldPrimary else FieldWarning,
                        modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp)
                    )
                }
            }
        }

        Spacer(modifier = Modifier.height(6.dp))
        Text(
            text = "${galponArea.ifBlank { "Toda la granja" }}${if (turno.isNotBlank()) " • Turno $turno" else ""}",
            style = MaterialTheme.typography.bodySmall,
            color = FieldOnSurface
        )

        if (observaciones.isNotBlank()) {
            Spacer(modifier = Modifier.height(3.dp))
            Text(
                text = observaciones,
                style = MaterialTheme.typography.bodySmall,
                color = FieldOnSurfaceVariant
            )
        }

        Spacer(modifier = Modifier.height(8.dp))
        if (latitud != null && longitud != null) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                val coordText = buildString {
                    append(String.format(Locale.US, "%.5f, %.5f", latitud, longitud))
                    if (precisionMetros != null && precisionMetros > 0) {
                        append(" (±${precisionMetros.roundToInt()} m)")
                    }
                }
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(
                        imageVector = Icons.Default.LocationOn,
                        contentDescription = null,
                        tint = FieldPrimary,
                        modifier = Modifier.size(16.dp)
                    )
                    Spacer(modifier = Modifier.width(4.dp))
                    Text(
                        text = coordText,
                        style = MaterialTheme.typography.labelSmall,
                        color = FieldPrimary,
                        fontWeight = FontWeight.SemiBold
                    )
                }
                OutlinedButton(
                    onClick = { onVerMapa(latitud, longitud) },
                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                    modifier = Modifier.height(32.dp),
                    shape = RoundedCornerShape(8.dp)
                ) {
                    Icon(Icons.Default.Map, contentDescription = null, modifier = Modifier.size(15.dp))
                    Spacer(modifier = Modifier.width(4.dp))
                    Text("Ver mapa", style = MaterialTheme.typography.labelSmall)
                }
            }
        } else {
            Text(
                text = "Sin coordenada GPS registrada",
                style = MaterialTheme.typography.labelSmall,
                color = FieldOnSurfaceVariant
            )
        }
    }
}
