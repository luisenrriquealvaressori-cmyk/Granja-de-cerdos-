package com.example.porciapp.ui.screens

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Assignment
import androidx.compose.material.icons.automirrored.filled.FormatListBulleted
import androidx.compose.material.icons.automirrored.filled.ReceiptLong
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.example.porciapp.data.local.entities.BajaMortalidadEntity
import com.example.porciapp.data.local.entities.CatGalponEntity
import com.example.porciapp.data.local.entities.CatHorarioEntity
import com.example.porciapp.data.local.entities.CatInsumoEntity
import com.example.porciapp.data.local.entities.CerdoEntity
import com.example.porciapp.data.local.entities.ConsumoAlimentoEntity
import com.example.porciapp.data.local.entities.EventoReproductivoEntity
import com.example.porciapp.data.local.entities.NotificacionEntity
import com.example.porciapp.data.local.entities.OperacionGastoEntity
import com.example.porciapp.data.local.entities.SyncQueueEntity
import com.example.porciapp.data.local.entities.SyncStatus
import com.example.porciapp.data.local.entities.TareaEntity
import com.example.porciapp.data.local.entities.TratamientoEntity
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.*
import com.example.porciapp.ui.theme.*
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import kotlin.math.roundToInt

private data class RoleActionItem(
    val title: String,
    val subtitle: String,
    val badge: String,
    val icon: ImageVector,
    val isPrimaryEmphasis: Boolean = false,
    val onClick: () -> Unit
)

private data class QuickSearchEntry(
    val code: String,
    val description: String,
    val category: String,
    val actionLabel: String,
    val onSelect: () -> Unit
)

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun DashboardScreen(
    pendingSyncCount: Int = 0,
    failedSyncCount: Int = 0,
    isOnline: Boolean = true,
    isSyncing: Boolean = false,
    lastSyncAtMillis: Long = 0L,
    partosHoy: Int = 0,
    lechonesHoy: Int = 0,
    alimentoKgHoy: Double = 0.0,
    tratamientosHoy: Int = 0,
    tareasPendientesCount: Int = 0,
    notificacionesNoLeidasCount: Int = 0,
    notificaciones: List<NotificacionEntity> = emptyList(),
    tareas: List<TareaEntity> = emptyList(),
    cerdosFromDb: List<CerdoEntity> = emptyList(),
    operacionesGastos: List<OperacionGastoEntity> = emptyList(),
    tratamientosHoyList: List<TratamientoEntity> = emptyList(),
    eventosHoyList: List<EventoReproductivoEntity> = emptyList(),
    consumosHoyList: List<ConsumoAlimentoEntity> = emptyList(),
    bajasHoyList: List<BajaMortalidadEntity> = emptyList(),
    galponesCatalog: List<CatGalponEntity> = emptyList(),
    horariosCatalog: List<CatHorarioEntity> = emptyList(),
    insumosCatalog: List<CatInsumoEntity> = emptyList(),
    activeRole: UserRole = UserRole.ADMINISTRADOR,
    activeProfile: UserProfile = UserProfile.defaultFor(activeRole),
    uiPrefs: WorkspaceUiPreferences = WorkspaceUiPreferences.defaultFor(activeRole),
    largeTextEnabled: Boolean = false,
    onLargeTextChanged: (Boolean) -> Unit = {},
    onboardingDismissed: Boolean = true,
    onDismissOnboarding: () -> Unit = {},
    onSaveUiPreferences: (WorkspaceUiPreferences) -> Unit = {},
    onResetUiPreferences: () -> Unit = {},
    onRoleChanged: (UserRole) -> Unit = {},
    onNavigateToTreatment: () -> Unit,
    onNavigateToReproductiveEvent: () -> Unit,
    onNavigateToFeedSupply: () -> Unit,
    onNavigateToFieldOperations: () -> Unit = {},
    onNavigateToAnimals: () -> Unit = {},
    onNavigateToTasksSchedule: () -> Unit = {},
    onNavigateToMortality: () -> Unit = {},
    onNavigateToInventory: () -> Unit = {},
    onNavigateToAdminFinanzas: () -> Unit = {},
    onNavigateToAsistencia: () -> Unit = {},
    onToggleTask: (id: String, completed: Boolean, observaciones: String) -> Unit = { _, _, _ -> },
    onMarcarNotificacionLeida: (String) -> Unit = {},
    onSyncNow: () -> Unit = {},
    onRetryFailed: () -> Unit = {},
    onDiscardFailed: () -> Unit = {},
    syncQueueItems: List<SyncQueueEntity> = emptyList(),
    onRetrySyncItem: (String) -> Unit = {},
    onDeleteSyncItem: (String) -> Unit = {},
    onLogout: () -> Unit = {}
) {
    val context = LocalContext.current
    val haptic = LocalHapticFeedback.current
    val catalogState by CatalogStore.get(context).catalog.collectAsState()
    val effectivePrefs = remember(uiPrefs, activeRole) { uiPrefs.sanitizedFor(activeRole) }
    val farmNameDisplay = remember(catalogState.nombreGranja) {
        catalogState.nombreGranja.ifBlank { "Granja San José" }
    }

    var showProfileDialog by remember { mutableStateOf(false) }
    var showCustomizeDialog by remember { mutableStateOf(false) }
    var showNotificationsSheet by remember { mutableStateOf(false) }
    var showSyncQueueDialog by remember { mutableStateOf(false) }
    var showTodayActivityDialog by remember { mutableStateOf(false) }
    var showExtraTools by remember(activeRole) { mutableStateOf(true) }
    var searchQuery by remember { mutableStateOf("") }
    var selectedCategoryFilter by remember(activeRole) { mutableStateOf("Todas") }
    var selectedGalponFilter by remember(effectivePrefs.galponPredeterminado) {
        mutableStateOf(effectivePrefs.galponPredeterminado)
    }

    val galponOptions = remember(galponesCatalog, catalogState.galpones) {
        if (galponesCatalog.isNotEmpty()) {
            galponesCatalog.map { it.codigo to it.nombre }
        } else {
            catalogState.galpones.map { it.codigo to it.nombre }
        }
    }
    val selectedGalponNombre = remember(selectedGalponFilter, galponOptions) {
        galponOptions.firstOrNull {
            it.first.equals(selectedGalponFilter, ignoreCase = true) ||
                it.second.equals(selectedGalponFilter, ignoreCase = true)
        }?.second ?: selectedGalponFilter
    }

    // Datos reales derivados del catálogo + Room
    val totalAnimalesLotes = remember(catalogState.lotes, cerdosFromDb) {
        val enLotes = catalogState.lotes.sumOf { it.animales }
        val enCerdos = cerdosFromDb.size
        when {
            enLotes > 0 -> enLotes + catalogState.cerdas.size
            enCerdos > 0 -> enCerdos + catalogState.cerdas.size
            else -> 0
        }
    }

    val silosDisplay = remember(catalogState.silos) {
        catalogState.silos
    }

    val minDiasAutonomia = remember(silosDisplay) {
        silosDisplay.minOfOrNull { it.diasAutonomia } ?: 0
    }

    val visibleInsumosForRole = remember(insumosCatalog, catalogState.insumosDetalle, activeRole) {
        val base = if (insumosCatalog.isNotEmpty()) {
            insumosCatalog
        } else {
            catalogState.insumosDetalle.map {
                CatInsumoEntity(
                    sku = it.sku,
                    id = it.id,
                    nombre = it.nombre,
                    categoriaCodigo = it.categoriaCodigo,
                    unidadMedida = it.unidadMedida,
                    stockActual = it.stockActual,
                    stockMinimo = it.stockMinimo,
                    costoUnitarioUsd = it.costoUnitarioUsd,
                    siloCodigo = it.siloCodigo,
                    categoriaNombre = it.categoriaNombre,
                    descripcion = it.descripcion
                )
            }
        }
        // Todos los roles de campo ven existencias físicas (costos permanecen ocultos salvo Admin)
        base
    }
    val lowStockRoleCount = remember(visibleInsumosForRole) {
        visibleInsumosForRole.count { it.stockActual <= it.stockMinimo }
    }

    fun buildActionForKey(key: String, isEmphasis: Boolean): RoleActionItem = when (key) {
        "ADMIN_FINANZAS" -> RoleActionItem(
            title = "Finanzas & Costos",
            subtitle = "Costos fijos, libro y ventas",
            badge = if (catalogState.resumenAdmin != null) "Al día" else "Admin",
            icon = Icons.Default.AccountBalance,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToAdminFinanzas
        )
        "ASISTENCIA" -> RoleActionItem(
            title = "Asistencia GPS",
            subtitle = "Marcar entrada, salida o ubicación",
            badge = "Ubicación",
            icon = Icons.Default.MyLocation,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToAsistencia
        )
        "INVENTORY" -> when (activeRole) {
            UserRole.OPERARIO -> RoleActionItem(
                title = "Bodega de Campo",
                subtitle = "Insumos, bioseguridad y silos",
                badge = if (lowStockRoleCount > 0) "$lowStockRoleCount bajo mín." else "${visibleInsumosForRole.size} ítems",
                icon = Icons.Default.Inventory2,
                isPrimaryEmphasis = isEmphasis,
                onClick = onNavigateToInventory
            )
            UserRole.VETERINARIO -> RoleActionItem(
                title = "Medicinas y Vacunas",
                subtitle = "Botiquín, vacunas y tratamientos",
                badge = if (catalogState.protocolosVacunales.isNotEmpty()) "${catalogState.protocolosVacunales.size} planes" else "${visibleInsumosForRole.size} ítems",
                icon = Icons.Default.MedicalInformation,
                isPrimaryEmphasis = isEmphasis,
                onClick = onNavigateToInventory
            )
            UserRole.ADMINISTRADOR -> RoleActionItem(
                title = "Inventario & Costos",
                subtitle = "Stock, categorías y proveedores",
                badge = if (lowStockRoleCount > 0) "$lowStockRoleCount en alerta" else "${visibleInsumosForRole.size} ítems",
                icon = Icons.Default.Inventory2,
                isPrimaryEmphasis = isEmphasis,
                onClick = onNavigateToInventory
            )
        }
        "FEED_SUPPLY" -> RoleActionItem(
            title = "Dar Alimento",
            subtitle = if (activeRole == UserRole.ADMINISTRADOR) "Consumo de silos y lotes" else "Dispensar ración a tolva/lote",
            badge = if (alimentoKgHoy > 0) "${alimentoKgHoy.roundToInt()} Kg hoy" else "Silos y tolvas",
            icon = Icons.Default.Scale,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToFeedSupply
        )
        "FIELD_OPERATIONS" -> RoleActionItem(
            title = if (activeRole == UserRole.ADMINISTRADOR) "Labores y Gastos" else "Labores de Campo",
            subtitle = if (activeRole == UserRole.ADMINISTRADOR) "Jornales, campo y compras" else "Limpieza, tolvas y rutina",
            badge = if (activeRole == UserRole.ADMINISTRADOR) "Campo / C$" else "Turno operativo",
            icon = if (activeRole == UserRole.ADMINISTRADOR) Icons.AutoMirrored.Filled.ReceiptLong else Icons.Default.Engineering,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToFieldOperations
        )
        "REPRODUCTIVE_EVENT" -> RoleActionItem(
            title = "Eventos Reprod.",
            subtitle = "Monta IA, parto o destete",
            badge = if (partosHoy > 0) "$partosHoy partos hoy" else "Maternidad",
            icon = Icons.Default.ChildCare,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToReproductiveEvent
        )
        "TREATMENT" -> RoleActionItem(
            title = when (activeRole) {
                UserRole.VETERINARIO -> "Aplicar Vacuna / Med."
                UserRole.OPERARIO -> "Aplicar Medicamento"
                UserRole.ADMINISTRADOR -> "Sanidad & Farmacia"
            },
            subtitle = if (activeRole == UserRole.VETERINARIO) "Dosis, vía y días retiro" else "Vacunas, dosis y retiro",
            badge = if (tratamientosHoy > 0) "$tratamientosHoy aplic. hoy" else "Botiquín",
            icon = Icons.Default.Vaccines,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToTreatment
        )
        "TASKS_SCHEDULE" -> RoleActionItem(
            title = if (activeRole == UserRole.ADMINISTRADOR) "Agenda" else "Actividades",
            subtitle = "Agenda y rutinas del día",
            badge = if (tareasPendientesCount > 0) "$tareasPendientesCount pendientes" else "Al día",
            icon = Icons.AutoMirrored.Filled.Assignment,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToTasksSchedule
        )
        "ANIMALS" -> RoleActionItem(
            title = "Lotes & Corrales",
            subtitle = "Lotes activos, cerdos y jaulas",
            badge = if (catalogState.lotes.isNotEmpty()) "${catalogState.lotes.size} lotes" else "Censo",
            icon = Icons.Default.Pets,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToAnimals
        )
        "MORTALITY" -> RoleActionItem(
            title = if (activeRole == UserRole.VETERINARIO) "Baja y Necropsia" else "Reportar Baja",
            subtitle = "Diagnóstico y causa",
            badge = "Bioseguridad",
            icon = Icons.Default.MedicalServices,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToMortality
        )
        else -> RoleActionItem(
            title = "Dar Alimento",
            subtitle = "Dispensar ración a tolva/lote",
            badge = "Raciones",
            icon = Icons.Default.Scale,
            isPrimaryEmphasis = isEmphasis,
            onClick = onNavigateToFeedSupply
        )
    }

    // Acciones principales (2x2) y secundarias personalizadas por el usuario dentro de su rol
    val primaryActions = remember(
        activeRole,
        effectivePrefs.accionesRapidas,
        alimentoKgHoy,
        tareasPendientesCount,
        totalAnimalesLotes,
        tratamientosHoy,
        partosHoy,
        visibleInsumosForRole.size,
        lowStockRoleCount,
        catalogState.protocolosVacunales.size
    ) {
        effectivePrefs.accionesRapidas.mapIndexed { idx, key ->
            buildActionForKey(key, isEmphasis = idx < 2)
        }
    }

    // Herramientas secundarias flexibles (TODAS las permitidas por el rol que no están en la grilla 2x2)
    val secondaryActions = remember(activeRole, effectivePrefs.accionesRapidas, tareasPendientesCount, totalAnimalesLotes) {
        WorkspaceUiPreferences.allowedActionsFor(activeRole)
            .filter { it !in effectivePrefs.accionesRapidas }
            .map { key ->
                val act = buildActionForKey(key, isEmphasis = false)
                Triple(act.title, act.icon, act.onClick)
            }
    }

    // Próximas 3 tareas pendientes reales filtradas por galpón activo
    val proximasTareas = remember(tareas, selectedGalponFilter, selectedGalponNombre) {
        tareas.filter { t ->
            val pend = !t.completada
            val matchGalpon = selectedGalponFilter.isBlank() ||
                t.galponEtapa.isBlank() ||
                t.galponEtapa.equals("Área General", ignoreCase = true) ||
                t.galponEtapa.contains(selectedGalponFilter, ignoreCase = true) ||
                (selectedGalponNombre.isNotBlank() && t.galponEtapa.contains(selectedGalponNombre, ignoreCase = true))
            pend && matchGalpon
        }
            .sortedBy { it.horaProgramada }
            .take(3)
    }

    // Entradas reales para el buscador rápido y filtro por rol/galpón
    val searchCatalogEntries = remember(activeRole, catalogState, cerdosFromDb, galponesCatalog, selectedGalponFilter, selectedGalponNombre) {
        fun matchGalponText(text: String): Boolean {
            if (selectedGalponFilter.isBlank()) return true
            return text.isBlank() ||
                text.contains(selectedGalponFilter, ignoreCase = true) ||
                (selectedGalponNombre.isNotBlank() && text.contains(selectedGalponNombre, ignoreCase = true))
        }
        buildList {
            if (activeRole != UserRole.OPERARIO) {
                catalogState.cerdas
                    .filter { matchGalponText(it.galpon) }
                    .forEach { c ->
                        add(
                            QuickSearchEntry(
                                code = c.caravana,
                                description = "Cerda (${c.estado.replace('_', ' ')}) • Jaula ${c.jaula.ifBlank { "Maternidad" }}",
                                category = "Reproducción",
                                actionLabel = "Maternidad",
                                onSelect = onNavigateToReproductiveEvent
                            )
                        )
                    }
            }
            catalogState.lotes
                .filter { matchGalponText(it.galpon) }
                .forEach { l ->
                    add(
                        QuickSearchEntry(
                            code = l.codigo,
                            description = "${l.galpon.ifBlank { "Galpón" }} • ${l.etapa} (${l.animales} animales)",
                            category = "Nutrición",
                            actionLabel = "Alimento",
                            onSelect = onNavigateToFeedSupply
                        )
                    )
                }
            cerdosFromDb
                .filter { matchGalponText(it.jaula) }
                .forEach { cerdo ->
                    add(
                        QuickSearchEntry(
                            code = cerdo.codigoCrotal,
                            description = "${cerdo.raza} (${cerdo.sexo}) • Jaula ${cerdo.jaula}",
                            category = "Sanidad",
                            actionLabel = "Ver Ficha",
                            onSelect = onNavigateToAnimals
                        )
                    )
                }
            catalogState.silos.forEach { s ->
                add(
                    QuickSearchEntry(
                        code = s.nombre,
                        description = "${s.insumo.ifBlank { "Alimento" }} • ${s.nivelActualKg.roundToInt()} Kg (${s.diasAutonomia}d)",
                        category = "Silos",
                        actionLabel = "Dispensar",
                        onSelect = onNavigateToFeedSupply
                    )
                )
            }
            val galponesFuente = if (galponesCatalog.isNotEmpty()) {
                galponesCatalog.map { Triple(it.codigo, it.nombre, "${it.tipoSistema} • Cap ${it.capacidad}") }
            } else {
                catalogState.galpones.map { Triple(it.codigo, it.nombre, "${it.tipoSistema} • Cap ${it.capacidad}") }
            }
            galponesFuente
                .filter { selectedGalponFilter.isBlank() || it.first.equals(selectedGalponFilter, ignoreCase = true) || it.second.equals(selectedGalponFilter, ignoreCase = true) }
                .forEach { (codigo, nombre, desc) ->
                    add(
                        QuickSearchEntry(
                            code = "$nombre ($codigo)",
                            description = desc,
                            category = "Instalaciones",
                            actionLabel = "Corrales",
                            onSelect = onNavigateToAnimals
                        )
                    )
                }
            catalogState.jaulas
                .filter { matchGalponText("${it.galponCodigo} ${it.galponNombre}") }
                .forEach { j ->
                    add(
                        QuickSearchEntry(
                            code = j.codigo,
                            description = "${j.galponNombre.ifBlank { j.galponCodigo }} • ${j.etapaZootecnica} (${j.ocupacionActual}/${j.capacidadMaxima})",
                            category = "Instalaciones",
                            actionLabel = "Corrales",
                            onSelect = onNavigateToAnimals
                        )
                    )
                }
            visibleInsumosForRole.forEach { ins ->
                val catTag = ins.categoriaNombre.ifBlank { ins.categoriaCodigo }
                add(
                    QuickSearchEntry(
                        code = ins.nombre,
                        description = "$catTag (${ins.sku}) • ${ins.stockActual.roundToInt()} ${ins.unidadMedida}",
                        category = "Insumos",
                        actionLabel = if (activeRole == UserRole.VETERINARIO) "Medicinas" else "Bodega",
                        onSelect = onNavigateToInventory
                    )
                )
            }
            if (activeRole != UserRole.OPERARIO) {
                catalogState.protocolosVacunales.forEach { p ->
                    add(
                        QuickSearchEntry(
                            code = p.nombre,
                            description = "Día ${p.diaVida} • ${p.tipoBiologico} (${p.dosisRecomendada})",
                            category = "Sanidad",
                            actionLabel = "Protocolo",
                            onSelect = onNavigateToInventory
                        )
                    )
                }
            }
        }
    }

    val filteredSearchEntries = remember(searchCatalogEntries, searchQuery, selectedCategoryFilter) {
        searchCatalogEntries.filter { item ->
            val matchCat = selectedCategoryFilter == "Todas" || item.category.equals(selectedCategoryFilter, ignoreCase = true)
            val matchQuery = searchQuery.isBlank() ||
                    item.code.contains(searchQuery, ignoreCase = true) ||
                    item.description.contains(searchQuery, ignoreCase = true)
            matchCat && matchQuery
        }.take(6)
    }

    val todayActivityEntries = remember(
        activeRole,
        consumosHoyList,
        operacionesGastos,
        tratamientosHoyList,
        eventosHoyList,
        bajasHoyList
    ) {
        val calStart = java.util.Calendar.getInstance().apply {
            set(java.util.Calendar.HOUR_OF_DAY, 0)
            set(java.util.Calendar.MINUTE, 0)
            set(java.util.Calendar.SECOND, 0)
            set(java.util.Calendar.MILLISECOND, 0)
        }.timeInMillis
        val list = mutableListOf<TodayActivityItem>()
        consumosHoyList.filter { it.fechaRegistro >= calStart }.forEach {
            list.add(
                TodayActivityItem(
                    titulo = "Alimento: ${it.loteNombre} (${it.cantidadKg.roundToInt()} Kg)",
                    subtitulo = "${it.tipoAlimento} • ${it.fechaHoraDisplay}",
                    timestamp = it.fechaRegistro,
                    sincronizado = it.sincronizado
                )
            )
        }
        operacionesGastos.filter { it.fechaRegistro >= calStart }.forEach {
            list.add(
                TodayActivityItem(
                    titulo = "${it.categoria}: ${it.concepto}",
                    subtitulo = "${it.galponLote} • ${it.fechaDisplay}",
                    timestamp = it.fechaRegistro,
                    sincronizado = it.sincronizado
                )
            )
        }
        if (activeRole.puedeAplicarTratamientos) {
            tratamientosHoyList.filter { it.fechaAplicacion >= calStart }.forEach {
                list.add(
                    TodayActivityItem(
                        titulo = "Tratamiento ${it.crotal}: ${it.medicamento}",
                        subtitulo = "${it.dosis} ${it.unidadMedida} • ${it.fechaHoraDisplay}",
                        timestamp = it.fechaAplicacion,
                        sincronizado = it.sincronizado
                    )
                )
            }
        }
        if (activeRole.puedeVerReproduccion) {
            eventosHoyList.filter { it.fechaEvento >= calStart }.forEach {
                list.add(
                    TodayActivityItem(
                        titulo = "${it.tipoEvento}: Cerda ${it.crotalCerda}",
                        subtitulo = it.fechaHoraDisplay,
                        timestamp = it.fechaEvento,
                        sincronizado = it.sincronizado
                    )
                )
            }
        }
        if (activeRole.puedeRegistrarBajas) {
            bajasHoyList.filter { it.fechaBaja >= calStart }.forEach {
                list.add(
                    TodayActivityItem(
                        titulo = "Baja ${it.crotal}: ${it.causaMuerte}",
                        subtitulo = "${it.etapaZootecnica} • ${it.fechaDisplay}",
                        timestamp = it.fechaBaja,
                        sincronizado = it.sincronizado
                    )
                )
            }
        }
        list.sortedByDescending { it.timestamp }
    }

    Scaffold(
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        topBar = {
            DashboardCompactTopBar(
                farmName = farmNameDisplay.uppercase(),
                pendingSyncCount = pendingSyncCount,
                failedSyncCount = failedSyncCount,
                isOnline = isOnline,
                isSyncing = isSyncing,
                notificacionesNoLeidasCount = notificacionesNoLeidasCount,
                onSyncClick = {
                    haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                    onSyncNow()
                },
                onNotificationsClick = { showNotificationsSheet = true }
            )
        },
        containerColor = FieldBackground
    ) { innerPadding ->
        PullToRefreshBox(
            isRefreshing = isSyncing,
            onRefresh = {
                haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                onSyncNow()
            },
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
        ) {
            Box(
                modifier = Modifier.fillMaxSize(),
                contentAlignment = Alignment.TopCenter
            ) {
                LazyColumn(
                    modifier = Modifier
                        .widthIn(max = 640.dp)
                        .fillMaxSize()
                        .padding(horizontal = 14.dp),
                    contentPadding = PaddingValues(
                        top = if (effectivePrefs.modoCompacto) 8.dp else 12.dp,
                        bottom = 28.dp
                    ),
                    verticalArrangement = Arrangement.spacedBy(if (effectivePrefs.modoCompacto) 9.dp else 14.dp)
                ) {
            // 1. TARJETA COMPACTA DE ROL, TURNO, PERSONALIZACIÓN Y SINCRONIZACIÓN
            item {
                RoleShiftHeaderCard(
                    profile = activeProfile,
                    uiPrefs = effectivePrefs,
                    galponesCatalog = galponesCatalog,
                    horariosCatalog = horariosCatalog,
                    pendingSyncCount = pendingSyncCount,
                    failedSyncCount = failedSyncCount,
                    todayActivityCount = todayActivityEntries.size,
                    isOnline = isOnline,
                    isSyncing = isSyncing,
                    lastSyncAtMillis = lastSyncAtMillis,
                    onProfileClick = { showProfileDialog = true },
                    onCustomizeClick = { showCustomizeDialog = true },
                    onOpenTodayActivity = { showTodayActivityDialog = true },
                    onSyncNow = onSyncNow,
                    onRetryFailed = onRetryFailed,
                    onDiscardFailed = onDiscardFailed,
                    onOpenSyncQueue = { showSyncQueueDialog = true }
                )
            }

            if (!onboardingDismissed) {
                item {
                    RoleOnboardingTipCard(
                        activeRole = activeRole,
                        onDismiss = onDismissOnboarding
                    )
                }
            }

            // 1A. ENFOQUE OPERATIVO PERSONALIZADO DEL DÍA POR ROL
            item {
                RoleDailyFocusCard(
                    activeRole = activeRole,
                    tareas = tareas,
                    silos = silosDisplay,
                    cerdasCount = catalogState.cerdas.size,
                    protocolosCount = catalogState.protocolosVacunales.size,
                    insumosCount = visibleInsumosForRole.size,
                    lowStockCount = lowStockRoleCount,
                    rutinasActivasCount = catalogState.rutinasRecurrentes.count { it.activa },
                    onOpenInventory = onNavigateToInventory,
                    onOpenAgenda = onNavigateToTasksSchedule
                )
            }

            // 1A-2. ACCESO DIRECTO A ASISTENCIA CON UBICACIÓN GPS (TODOS LOS ROLES)
            item {
                Surface(
                    shape = RoundedCornerShape(12.dp),
                    color = FieldSurfaceContainerLowest,
                    border = BorderStroke(1.2.dp, FieldPrimary.copy(alpha = 0.4f)),
                    modifier = Modifier
                        .fillMaxWidth()
                        .clip(RoundedCornerShape(12.dp))
                        .clickable { onNavigateToAsistencia() }
                ) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 14.dp, vertical = 10.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            modifier = Modifier.weight(1f)
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(38.dp)
                                    .clip(RoundedCornerShape(10.dp))
                                    .background(FieldPrimary.copy(alpha = 0.12f)),
                                contentAlignment = Alignment.Center
                            ) {
                                Icon(
                                    imageVector = Icons.Default.MyLocation,
                                    contentDescription = null,
                                    tint = FieldPrimary,
                                    modifier = Modifier.size(22.dp)
                                )
                            }
                            Spacer(modifier = Modifier.width(10.dp))
                            Column {
                                Text(
                                    text = "Marcar Asistencia (GPS)",
                                    style = MaterialTheme.typography.titleSmall,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldOnSurface
                                )
                                Text(
                                    text = if (activeRole == UserRole.ADMINISTRADOR)
                                        "Registra tu entrada/salida o revisa ubicación del equipo"
                                    else
                                        "Toca aquí para marcar entrada, salida o ubicación en galpón",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = FieldOnSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                        Icon(
                            imageVector = Icons.Default.ChevronRight,
                            contentDescription = "Ir a Asistencia",
                            tint = FieldPrimary
                        )
                    }
                }
            }

            // 1B. FRANJA COMPACTA 1-TAP DE FILTRO POR GALPÓN
            if (galponOptions.isNotEmpty()) {
                item {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        val allSelected = selectedGalponFilter.isBlank()
                        Surface(
                            shape = RoundedCornerShape(8.dp),
                            color = if (allSelected) FieldPrimary else FieldSurfaceContainerLowest,
                            border = BorderStroke(1.dp, if (allSelected) FieldPrimary else FieldOutlineVariant),
                            modifier = Modifier.clickable { selectedGalponFilter = "" }
                        ) {
                            Text(
                                text = "Todos los galpones",
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.Bold,
                                color = if (allSelected) Color.White else FieldOnSurface,
                                maxLines = 1,
                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                            )
                        }
                        galponOptions.forEach { (codigo, nombre) ->
                            val isSel = selectedGalponFilter.equals(codigo, ignoreCase = true) ||
                                selectedGalponFilter.equals(nombre, ignoreCase = true)
                            Surface(
                                shape = RoundedCornerShape(8.dp),
                                color = if (isSel) FieldPrimary else FieldSurfaceContainerLowest,
                                border = BorderStroke(1.dp, if (isSel) FieldPrimary else FieldOutlineVariant),
                                modifier = Modifier.clickable { selectedGalponFilter = codigo }
                            ) {
                                Text(
                                    text = nombre,
                                    style = MaterialTheme.typography.labelSmall,
                                    fontWeight = if (isSel) FontWeight.Bold else FontWeight.SemiBold,
                                    color = if (isSel) Color.White else FieldOnSurface,
                                    maxLines = 1,
                                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                                )
                            }
                        }
                    }
                }
            }

            // 2. GRILLA 2x2 DE ACCIONES PRINCIPALES PERSONALIZABLE POR EL ROL
            if (effectivePrefs.hasModule("ACCIONES_RAPIDAS")) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            val sectionTitle = when (activeRole) {
                                UserRole.OPERARIO -> "ACCIONES PRINCIPALES • GALPÓN"
                                UserRole.VETERINARIO -> "ACCIONES PRINCIPALES • SANIDAD"
                                UserRole.ADMINISTRADOR -> "ACCIONES PRINCIPALES • GESTIÓN"
                            }
                            Text(
                                text = sectionTitle,
                                style = MaterialTheme.typography.labelLarge,
                                fontWeight = FontWeight.ExtraBold,
                                color = FieldDarkBorder,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f)
                            )
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = "Acceso directo",
                                style = MaterialTheme.typography.labelSmall,
                                color = FieldSecondary,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1,
                                softWrap = false
                            )
                        }

                        // Fila 1 de la cuadrícula 2x2
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            primaryActions.take(2).forEach { action ->
                                RoleActionGridCard(
                                    item = action,
                                    activeRole = activeRole,
                                    modifier = Modifier.weight(1f)
                                )
                            }
                        }

                        // Fila 2 de la cuadrícula 2x2
                        if (primaryActions.size > 2) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                primaryActions.drop(2).take(2).forEach { action ->
                                    RoleActionGridCard(
                                        item = action,
                                        activeRole = activeRole,
                                        modifier = Modifier.weight(1f)
                                    )
                                }
                            }
                        }

                        // Herramientas secundarias permitidas para el rol (todas visibles en FlowRow)
                        if (secondaryActions.isNotEmpty()) {
                            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                Surface(
                                    shape = RoundedCornerShape(8.dp),
                                    color = FieldSurfaceContainerHigh,
                                    border = BorderStroke(1.dp, FieldOutlineVariant),
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clickable { showExtraTools = !showExtraTools }
                                ) {
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .padding(horizontal = 12.dp, vertical = 8.dp),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Row(
                                            modifier = Modifier.weight(1f),
                                            verticalAlignment = Alignment.CenterVertically
                                        ) {
                                            Icon(
                                                imageVector = Icons.Default.Apps,
                                                contentDescription = null,
                                                tint = FieldPrimary,
                                                modifier = Modifier.size(16.dp)
                                            )
                                            Spacer(modifier = Modifier.width(6.dp))
                                            Text(
                                                text = when (activeRole) {
                                                    UserRole.ADMINISTRADOR -> "Todos los módulos Admin (${secondaryActions.size})"
                                                    UserRole.VETERINARIO -> "Más módulos operativos sin costos (${secondaryActions.size})"
                                                    UserRole.OPERARIO -> "Lotes, Bodega y Bajas (${secondaryActions.size})"
                                                },
                                                style = MaterialTheme.typography.labelMedium,
                                                fontWeight = FontWeight.Bold,
                                                color = FieldOnSurface,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                        }
                                        Icon(
                                            imageVector = if (showExtraTools) Icons.Default.ExpandLess else Icons.Default.ExpandMore,
                                            contentDescription = null,
                                            tint = FieldPrimary,
                                            modifier = Modifier.size(20.dp)
                                        )
                                    }
                                }

                                AnimatedVisibility(visible = showExtraTools) {
                                    FlowRow(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        verticalArrangement = Arrangement.spacedBy(8.dp),
                                        maxItemsInEachRow = 3
                                    ) {
                                        secondaryActions.forEach { (label, icon, action) ->
                                            CompactSupportToolPill(
                                                label = label,
                                                icon = icon,
                                                onClick = action,
                                                modifier = Modifier.weight(1f)
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // 2B. RESUMEN FINANCIERO EJECUTIVO (ESTRICTAMENTE RESERVADO A ADMINISTRADOR - ESPEJO WEB)
            if (activeRole == UserRole.ADMINISTRADOR && effectivePrefs.hasModule("RESUMEN_FINANCIERO")) {
                item {
                    val isUsd = effectivePrefs.monedaPreferida.equals("USD", ignoreCase = true)
                    val mult = if (isUsd) 1.0 else 36.80
                    val prefix = if (isUsd) "$ " else "C$ "
                    val resWeb = catalogState.resumenAdmin
                    val totalGastos = if (resWeb != null) {
                        resWeb.totalGastosUsd * mult
                    } else {
                        if (isUsd) operacionesGastos.sumOf { it.montoDolares } else operacionesGastos.sumOf { it.montoCordobas }
                    }
                    val totalIngresos = (resWeb?.totalIngresosUsd ?: 0.0) * mult
                    val utilidad = (resWeb?.utilidadNetaUsd ?: -operacionesGastos.sumOf { it.montoDolares }) * mult
                    val totalBodegaUsd = resWeb?.valorInventarioUsd ?: if (insumosCatalog.isNotEmpty()) {
                        insumosCatalog.sumOf { it.stockActual * it.costoUnitarioUsd }
                    } else {
                        catalogState.insumosDetalle.sumOf { it.stockActual * it.costoUnitarioUsd }
                    }
                    val totalBodega = totalBodegaUsd * mult

                    TactileCard(
                        modifier = Modifier.fillMaxWidth(),
                        backgroundColor = FieldSurfaceContainerLowest,
                        borderColor = RoleAdminAccent.copy(alpha = 0.35f)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(
                                modifier = Modifier.weight(1f),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Payments,
                                    contentDescription = null,
                                    tint = RoleAdminAccent,
                                    modifier = Modifier.size(18.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = "PANEL FINANCIERO WEB (${effectivePrefs.monedaPreferida})",
                                    style = MaterialTheme.typography.labelLarge,
                                    fontWeight = FontWeight.ExtraBold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = "Abrir Finanzas →",
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.Bold,
                                color = RoleAdminAccent,
                                maxLines = 1,
                                softWrap = false,
                                modifier = Modifier.clickable { onNavigateToAdminFinanzas() }
                            )
                        }
                        Spacer(modifier = Modifier.height(10.dp))
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Surface(
                                modifier = Modifier.weight(1f),
                                shape = RoundedCornerShape(10.dp),
                                color = RoleAdminContainer.copy(alpha = 0.45f),
                                border = BorderStroke(1.dp, RoleAdminAccent.copy(alpha = 0.25f))
                            ) {
                                Column(modifier = Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(
                                        text = if (resWeb != null) "GASTOS WEB (FIJ+VAR)" else "GASTOS / JORNALES",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant,
                                        fontWeight = FontWeight.Bold,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = "$prefix${String.format(Locale.US, "%,.2f", totalGastos)}",
                                        style = MaterialTheme.typography.titleMedium,
                                        fontWeight = FontWeight.Black,
                                        color = RoleAdminAccent,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = if (resWeb != null) "${resWeb.gastosFijos.orEmpty().size} fijos · Ing: $prefix${String.format(Locale.US, "%,.0f", totalIngresos)}" else "${operacionesGastos.size} registros locales",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                            }
                            Surface(
                                modifier = Modifier.weight(1f),
                                shape = RoundedCornerShape(10.dp),
                                color = FieldSurfaceContainerHigh,
                                border = BorderStroke(1.dp, FieldOutlineVariant)
                            ) {
                                Column(modifier = Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                    Text(
                                        text = if (resWeb != null) "UTILIDAD / BODEGA" else "INVENTARIO BODEGA",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant,
                                        fontWeight = FontWeight.Bold,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = "$prefix${String.format(Locale.US, "%,.2f", if (resWeb != null) utilidad else totalBodega)}",
                                        style = MaterialTheme.typography.titleMedium,
                                        fontWeight = FontWeight.Black,
                                        color = if (resWeb != null && utilidad < 0) FieldError else FieldDarkBorder,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = if (resWeb != null) "Stock: $prefix${String.format(Locale.US, "%,.0f", totalBodega)}" else "Valoración stock",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                            }
                        }
                    }
                }
            }

            // 3. WIDGET RÁPIDO: MIS TAREAS PENDIENTES DE HOY (1-TAP CHECK)
            if (effectivePrefs.hasModule("TAREAS_HOY")) {
                item {
                    TactileCard(
                        modifier = Modifier.fillMaxWidth(),
                        backgroundColor = FieldSurfaceContainerLowest
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(
                                modifier = Modifier.weight(1f),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Default.TaskAlt,
                                    contentDescription = null,
                                    tint = FieldPrimary,
                                    modifier = Modifier.size(20.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = "TAREAS PENDIENTES HOY ($tareasPendientesCount)",
                                    style = MaterialTheme.typography.labelLarge,
                                    fontWeight = FontWeight.ExtraBold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            TextButton(
                                onClick = onNavigateToTasksSchedule,
                                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 0.dp)
                            ) {
                                Text(
                                    text = "Ver agenda",
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldPrimary
                                )
                                Icon(
                                    imageVector = Icons.Default.ChevronRight,
                                    contentDescription = null,
                                    tint = FieldPrimary,
                                    modifier = Modifier.size(16.dp)
                                )
                            }
                        }

                        if (proximasTareas.isEmpty()) {
                            Spacer(modifier = Modifier.height(6.dp))
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clip(RoundedCornerShape(8.dp))
                                    .background(FieldGreenPositive.copy(alpha = 0.12f))
                                    .padding(10.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Default.CheckCircle,
                                    contentDescription = null,
                                    tint = FieldGreenPositive,
                                    modifier = Modifier.size(20.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "¡Todo al día! No tienes tareas pendientes en este momento.",
                                    style = MaterialTheme.typography.bodySmall,
                                    fontWeight = FontWeight.SemiBold,
                                    color = FieldDarkBorder
                                )
                            }
                        } else {
                            Spacer(modifier = Modifier.height(8.dp))
                            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                                proximasTareas.forEach { tarea ->
                                    QuickDashboardTaskRow(
                                        tarea = tarea,
                                        onCompleteClick = {
                                            haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                                            onToggleTask(tarea.id, true, tarea.observaciones)
                                        },
                                        onOpenClick = onNavigateToTasksSchedule
                                    )
                                }
                            }
                        }
                    }
                }
            }

            // 4. RESUMEN DEL DÍA EN TIEMPO REAL ADAPTADO AL ROL
            if (effectivePrefs.hasModule("METRICAS_VIVO")) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Text(
                            text = when (activeRole) {
                                UserRole.OPERARIO -> "MI JORNADA EN GALPÓN"
                                UserRole.VETERINARIO -> "INDICADORES CLÍNICOS & MATERNIDAD"
                                UserRole.ADMINISTRADOR -> "RESUMEN DE GRANJA EN TIEMPO REAL"
                            },
                            style = MaterialTheme.typography.labelLarge,
                            fontWeight = FontWeight.ExtraBold,
                            color = FieldDarkBorder
                        )

                        when (activeRole) {
                            UserRole.OPERARIO -> {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "ALIMENTO HOY",
                                        mainValue = "${alimentoKgHoy.roundToInt()} Kg",
                                        subText = if (minDiasAutonomia > 0) "Autonomía mín: ${minDiasAutonomia}d" else "Silos operativos",
                                        icon = Icons.Default.Grain,
                                        onClick = onNavigateToFeedSupply,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "MIS TAREAS",
                                        mainValue = "$tareasPendientesCount Pend.",
                                        subText = if (tareasPendientesCount > 0) "Check del día" else "Turno al día",
                                        icon = Icons.Default.TaskAlt,
                                        onClick = onNavigateToTasksSchedule,
                                        modifier = Modifier.weight(1f)
                                    )
                                }

                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    val siloCriticoCount = silosDisplay.count { it.pctOcupacion < 25 }
                                    CompactMetricTile(
                                        title = "SILOS ACTIVOS",
                                        mainValue = "${silosDisplay.size} Silos",
                                        subText = if (siloCriticoCount > 0) "$siloCriticoCount en nivel bajo" else "Autonomía: ${minDiasAutonomia}d",
                                        icon = Icons.Default.Storage,
                                        onClick = onNavigateToFeedSupply,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "LOTES & CORRALES",
                                        mainValue = "${catalogState.lotes.size} Lotes",
                                        subText = if (totalAnimalesLotes > 0) "$totalAnimalesLotes animales activos" else "Ver corrales",
                                        icon = Icons.Default.Pets,
                                        onClick = onNavigateToAnimals,
                                        modifier = Modifier.weight(1f)
                                    )
                                }
                            }

                            UserRole.VETERINARIO -> {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "MATERNIDAD HOY",
                                        mainValue = "$partosHoy Partos",
                                        subText = "$lechonesHoy nacidos • ${catalogState.cerdas.size} cerdas",
                                        icon = Icons.Default.ChildCare,
                                        onClick = onNavigateToReproductiveEvent,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "SANIDAD HOY",
                                        mainValue = "$tratamientosHoy Dosis",
                                        subText = "${catalogState.medicamentos.size} med. en catálogo",
                                        icon = Icons.Default.Vaccines,
                                        onClick = onNavigateToTreatment,
                                        modifier = Modifier.weight(1f)
                                    )
                                }

                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "ACTIVIDADES",
                                        mainValue = "$tareasPendientesCount Pend.",
                                        subText = "Agenda general (sin costos)",
                                        icon = Icons.AutoMirrored.Filled.Assignment,
                                        onClick = onNavigateToTasksSchedule,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "ALIMENTO & SILOS",
                                        mainValue = "${alimentoKgHoy.roundToInt()} Kg hoy",
                                        subText = "${silosDisplay.size} silos • Autonomía ${minDiasAutonomia}d",
                                        icon = Icons.Default.Grain,
                                        onClick = onNavigateToFeedSupply,
                                        modifier = Modifier.weight(1f)
                                    )
                                }

                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "LOTES & CORRALES",
                                        mainValue = "${catalogState.lotes.size} Lotes",
                                        subText = if (totalAnimalesLotes > 0) "$totalAnimalesLotes animales activos" else "Ver corrales",
                                        icon = Icons.Default.Pets,
                                        onClick = onNavigateToAnimals,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "BODEGA FÍSICA",
                                        mainValue = "${visibleInsumosForRole.size} Ítems",
                                        subText = if (lowStockRoleCount > 0) "$lowStockRoleCount bajo mínimo" else "Existencias sin precios",
                                        icon = Icons.Default.Inventory2,
                                        onClick = onNavigateToInventory,
                                        modifier = Modifier.weight(1f)
                                    )
                                }
                            }

                            UserRole.ADMINISTRADOR -> {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "ALIMENTO HOY",
                                        mainValue = "${alimentoKgHoy.roundToInt()} Kg",
                                        subText = if (minDiasAutonomia > 0) "Autonomía mín: ${minDiasAutonomia}d" else "Silos operativos",
                                        icon = Icons.Default.Grain,
                                        onClick = onNavigateToFeedSupply,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "MATERNIDAD HOY",
                                        mainValue = "$partosHoy Partos",
                                        subText = "$lechonesHoy nacidos • ${catalogState.cerdas.size} cerdas",
                                        icon = Icons.Default.ChildCare,
                                        onClick = onNavigateToReproductiveEvent,
                                        modifier = Modifier.weight(1f)
                                    )
                                }

                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    CompactMetricTile(
                                        title = "SANIDAD HOY",
                                        mainValue = "$tratamientosHoy Dosis",
                                        subText = "${catalogState.medicamentos.size} med. en catálogo",
                                        icon = Icons.Default.Vaccines,
                                        onClick = onNavigateToTreatment,
                                        modifier = Modifier.weight(1f)
                                    )
                                    CompactMetricTile(
                                        title = "LOTES & CORRALES",
                                        mainValue = "${catalogState.lotes.size} Lotes",
                                        subText = if (totalAnimalesLotes > 0) "$totalAnimalesLotes animales activos" else "Ver corrales",
                                        icon = Icons.Default.Pets,
                                        onClick = onNavigateToAnimals,
                                        modifier = Modifier.weight(1f)
                                    )
                                }
                            }
                        }
                    }
                }
            }

            // 5. NIVEL DE SILOS & BODEGA EN TIEMPO REAL (DISPOSICIÓN RESPONSIVA EN PANTALLAS ESTRECHAS)
            if (effectivePrefs.hasModule("SILOS_NIVEL") && silosDisplay.isNotEmpty()) {
                item {
                    TactileCard(
                        modifier = Modifier.fillMaxWidth(),
                        backgroundColor = FieldSurfaceContainerLowest
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(
                                modifier = Modifier.weight(1f),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Storage,
                                    contentDescription = null,
                                    tint = FieldPrimary,
                                    modifier = Modifier.size(18.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = "NIVEL DE SILOS & BODEGA",
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.ExtraBold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = "Dispensar →",
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.Bold,
                                color = FieldPrimary,
                                maxLines = 1,
                                softWrap = false,
                                modifier = Modifier.clickable { onNavigateToFeedSupply() }
                            )
                        }
                        Spacer(modifier = Modifier.height(10.dp))
                        Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            silosDisplay.forEach { silo ->
                                val pct = (silo.pctOcupacion.toFloat() / 100f).coerceIn(0f, 1f)
                                val barColor = when {
                                    silo.pctOcupacion < 25 -> FieldError
                                    silo.pctOcupacion < 50 -> FieldOrangeWarning
                                    else -> FieldGreenPositive
                                }
                                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    Text(
                                        text = silo.nombre,
                                        style = MaterialTheme.typography.labelMedium,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurface,
                                        maxLines = 2,
                                        overflow = TextOverflow.Ellipsis,
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            text = silo.insumo.ifBlank { "Capacidad ${silo.capacidadKg.roundToInt()} Kg" },
                                            style = MaterialTheme.typography.bodySmall,
                                            fontSize = 11.sp,
                                            color = FieldOnSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                            modifier = Modifier.weight(1f)
                                        )
                                        Spacer(modifier = Modifier.width(8.dp))
                                        Text(
                                            text = "${silo.nivelActualKg.roundToInt()} Kg • ${silo.pctOcupacion.roundToInt()}%",
                                            style = MaterialTheme.typography.labelSmall,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldPrimary,
                                            maxLines = 1,
                                            softWrap = false
                                        )
                                    }
                                    LinearProgressIndicator(
                                        progress = { pct },
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .height(8.dp)
                                            .clip(RoundedCornerShape(4.dp)),
                                        color = barColor,
                                        trackColor = FieldSurfaceContainerHigh
                                    )
                                }
                            }
                        }
                    }
                }
            }

            // 5B. BODEGA & CATÁLOGO SINCRONIZADO DESDE LA WEB (PERSONALIZADO POR ROL)
            if (effectivePrefs.hasModule("BODEGA_INSUMOS") && visibleInsumosForRole.isNotEmpty()) {
                item {
                    val isUsdPref = effectivePrefs.monedaPreferida.equals("USD", ignoreCase = true)
                    val previewInsumos = remember(visibleInsumosForRole) {
                        visibleInsumosForRole
                            .sortedWith(compareByDescending<CatInsumoEntity> { it.stockActual <= it.stockMinimo }.thenBy { it.nombre })
                            .take(4)
                    }
                    val categoriasCount = remember(visibleInsumosForRole) {
                        visibleInsumosForRole.map { it.categoriaNombre.ifBlank { it.categoriaCodigo } }.distinct().size
                    }
                    val roleAccent = when (activeRole) {
                        UserRole.OPERARIO -> RoleOperarioAccent
                        UserRole.VETERINARIO -> RoleVeterinarioAccent
                        UserRole.ADMINISTRADOR -> RoleAdminAccent
                    }

                    TactileCard(
                        modifier = Modifier.fillMaxWidth(),
                        backgroundColor = FieldSurfaceContainerLowest
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Row(
                                modifier = Modifier.weight(1f),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    imageVector = Icons.Default.Inventory2,
                                    contentDescription = null,
                                    tint = roleAccent,
                                    modifier = Modifier.size(18.dp)
                                )
                                Spacer(modifier = Modifier.width(6.dp))
                                Text(
                                    text = when (activeRole) {
                                        UserRole.OPERARIO -> "BODEGA DE CAMPO ($categoriasCount cat.)"
                                        UserRole.VETERINARIO -> "MEDICINAS Y VACUNAS (${catalogState.protocolosVacunales.size})"
                                        UserRole.ADMINISTRADOR -> "INSUMOS WEB (${visibleInsumosForRole.size} ítems)"
                                    },
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.ExtraBold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = "Ver todo →",
                                style = MaterialTheme.typography.labelSmall,
                                fontWeight = FontWeight.Bold,
                                color = roleAccent,
                                maxLines = 1,
                                softWrap = false,
                                modifier = Modifier.clickable { onNavigateToInventory() }
                            )
                        }
                        Spacer(modifier = Modifier.height(8.dp))
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            previewInsumos.forEach { ins ->
                                val isLow = ins.stockActual <= ins.stockMinimo
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clip(RoundedCornerShape(8.dp))
                                        .background(if (isLow) FieldWarningContainer.copy(alpha = 0.55f) else FieldSurfaceContainerLow)
                                        .border(BorderStroke(1.dp, if (isLow) FieldOrangeWarning else FieldOutlineVariant), RoundedCornerShape(8.dp))
                                        .clickable { onNavigateToInventory() }
                                        .padding(horizontal = 10.dp, vertical = 7.dp),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Column(modifier = Modifier.weight(1f)) {
                                        Text(
                                            text = ins.nombre,
                                            style = MaterialTheme.typography.labelMedium,
                                            fontWeight = FontWeight.Bold,
                                            color = FieldDarkBorder,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                        Text(
                                            text = "${ins.categoriaNombre.ifBlank { ins.categoriaCodigo }} • ${ins.sku}",
                                            style = MaterialTheme.typography.bodySmall,
                                            fontSize = 11.sp,
                                            color = FieldOnSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                    }
                                    Spacer(modifier = Modifier.width(8.dp))
                                    Column(horizontalAlignment = Alignment.End) {
                                        Text(
                                            text = "${ins.stockActual.roundToInt()} ${ins.unidadMedida.ifBlank { "und" }}",
                                            style = MaterialTheme.typography.labelSmall,
                                            fontWeight = FontWeight.Black,
                                            color = if (isLow) FieldError else FieldGreenPositive
                                        )
                                        if (activeRole.puedeVerCostos && ins.costoUnitarioUsd > 0) {
                                            val unitPrice = if (isUsdPref) ins.costoUnitarioUsd else ins.costoUnitarioUsd * 36.80
                                            val sym = if (isUsdPref) "$" else "C$"
                                            Text(
                                                text = "$sym${String.format(Locale.US, "%,.2f", unitPrice)}/u",
                                                fontSize = 10.sp,
                                                color = RoleAdminAccent,
                                                fontWeight = FontWeight.SemiBold
                                            )
                                        } else if (isLow) {
                                            Text("Bajo mín.", fontSize = 10.sp, color = FieldError, fontWeight = FontWeight.Bold)
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // 6. BUSCADOR RÁPIDO DE LOTES, CERDAS, GALPONES Y CORRALES REALES
            if (effectivePrefs.hasModule("BUSCADOR_CAMPO")) {
                item {
                    TactileCard(
                        modifier = Modifier.fillMaxWidth(),
                        backgroundColor = FieldSurfaceContainerLowest
                    ) {
                        Text(
                            text = "BUSCADOR RÁPIDO DE CAMPO",
                            style = MaterialTheme.typography.labelMedium,
                            fontWeight = FontWeight.ExtraBold,
                            color = FieldDarkBorder
                        )
                        Spacer(modifier = Modifier.height(8.dp))

                        OutlinedTextField(
                            value = searchQuery,
                            onValueChange = { searchQuery = it },
                            placeholder = {
                                Text(
                                    text = "Buscar caravana, lote, corral o silo...",
                                    style = MaterialTheme.typography.bodySmall
                                )
                            },
                            leadingIcon = {
                                Icon(Icons.Default.Search, contentDescription = null, tint = FieldPrimary)
                            },
                            trailingIcon = {
                                if (searchQuery.isNotBlank()) {
                                    IconButton(onClick = { searchQuery = "" }) {
                                        Icon(Icons.Default.Clear, contentDescription = "Limpiar")
                                    }
                                }
                            },
                            singleLine = true,
                            shape = RoundedCornerShape(10.dp),
                            modifier = Modifier.fillMaxWidth()
                        )

                        Spacer(modifier = Modifier.height(8.dp))

                        val categorias = when (activeRole) {
                            UserRole.OPERARIO -> listOf("Todas", "Insumos", "Nutrición", "Sanidad", "Silos", "Instalaciones")
                            UserRole.VETERINARIO -> listOf("Todas", "Insumos", "Reproducción", "Sanidad", "Nutrición", "Silos", "Instalaciones")
                            UserRole.ADMINISTRADOR -> listOf("Todas", "Insumos", "Reproducción", "Nutrición", "Sanidad", "Silos", "Instalaciones")
                        }
                        FlowRow(
                            horizontalArrangement = Arrangement.spacedBy(6.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            categorias.forEach { cat ->
                                val isSelected = selectedCategoryFilter == cat
                                Surface(
                                    shape = RoundedCornerShape(8.dp),
                                    color = if (isSelected) FieldSecondaryContainer else FieldSurfaceContainerHigh,
                                    border = BorderStroke(
                                        width = 1.dp,
                                        color = if (isSelected) FieldPrimary else FieldOutlineVariant
                                    ),
                                    modifier = Modifier.clickable { selectedCategoryFilter = cat }
                                ) {
                                    Text(
                                        text = cat,
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = if (isSelected) FontWeight.Bold else FontWeight.Medium,
                                        color = if (isSelected) FieldPrimary else FieldOnSurface,
                                        maxLines = 1,
                                        softWrap = false,
                                        modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                                    )
                                }
                            }
                        }

                        if (searchQuery.isNotBlank() || selectedCategoryFilter != "Todas") {
                            Spacer(modifier = Modifier.height(8.dp))
                            if (filteredSearchEntries.isEmpty()) {
                                Text(
                                    text = "Sin coincidencias en el catálogo local.",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = FieldOnSurfaceVariant,
                                    modifier = Modifier.padding(vertical = 4.dp)
                                )
                            } else {
                                Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                                    filteredSearchEntries.forEach { entry ->
                                        Surface(
                                            shape = RoundedCornerShape(8.dp),
                                            color = FieldSurfaceContainerHigh,
                                            border = BorderStroke(1.dp, FieldOutlineVariant),
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .clickable { entry.onSelect() }
                                        ) {
                                            Row(
                                                modifier = Modifier
                                                    .fillMaxWidth()
                                                    .padding(horizontal = 10.dp, vertical = 8.dp),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Text(
                                                        text = entry.code,
                                                        style = MaterialTheme.typography.labelLarge,
                                                        fontWeight = FontWeight.Bold,
                                                        color = FieldPrimary
                                                    )
                                                    Text(
                                                        text = entry.description,
                                                        style = MaterialTheme.typography.bodySmall,
                                                        color = FieldOnSurfaceVariant,
                                                        maxLines = 1,
                                                        overflow = TextOverflow.Ellipsis
                                                    )
                                                }
                                                Spacer(modifier = Modifier.width(8.dp))
                                                Surface(
                                                    shape = RoundedCornerShape(6.dp),
                                                    color = FieldPrimaryContainer
                                                ) {
                                                    Text(
                                                        text = entry.actionLabel,
                                                        style = MaterialTheme.typography.labelSmall,
                                                        fontWeight = FontWeight.Bold,
                                                        color = FieldOnPrimary,
                                                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp)
                                                    )
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        }
        }
    }

    // Modal de Ficha de Usuario / Cerrar Turno
    if (showProfileDialog) {
        RoleSelectionDialog(
            currentRole = activeRole,
            activeProfile = activeProfile,
            farmName = farmNameDisplay,
            onRoleSelected = onRoleChanged,
            onDismissRequest = { showProfileDialog = false },
            onLogout = onLogout
        )
    }

    // Centro de Notificaciones de Campo
    if (showNotificationsSheet) {
        val listNotifs = if (notificaciones.isNotEmpty()) notificaciones else {
            catalogState.notificaciones.map { n ->
                NotificacionEntity(
                    id = n.id,
                    titulo = n.titulo,
                    mensaje = n.mensaje,
                    tipo = n.tipo,
                    severidad = n.severidad,
                    fechaHora = if (n.fechaHora > 0) n.fechaHora else System.currentTimeMillis(),
                    leida = n.leida
                )
            }
        }

        AlertDialog(
            onDismissRequest = { showNotificationsSheet = false },
            title = {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Default.Notifications, contentDescription = null, tint = FieldPrimary)
                    Spacer(modifier = Modifier.width(8.dp))
                    Text("Notificaciones de Granja", fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                }
            },
            text = {
                if (listNotifs.isEmpty()) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(vertical = 16.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Icon(
                            Icons.Default.NotificationsNone,
                            contentDescription = null,
                            tint = FieldSecondary,
                            modifier = Modifier.size(48.dp)
                        )
                        Text("No hay alertas pendientes", fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                    }
                } else {
                    LazyColumn(
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 420.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        items(listNotifs.size) { idx ->
                            val n = listNotifs[idx]
                            val severityColor = when (n.severidad.lowercase()) {
                                "critica", "crítica", "alta" -> FieldError
                                "preventiva", "media" -> FieldOrangeWarning
                                else -> FieldPrimary
                            }
                            TactileCard(
                                modifier = Modifier.fillMaxWidth(),
                                backgroundColor = if (n.leida) FieldSurfaceDim.copy(alpha = 0.4f) else FieldSurfaceContainerLowest,
                                borderColor = if (n.leida) FieldOutlineVariant else severityColor
                            ) {
                                Row(
                                    modifier = Modifier.fillMaxWidth(),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Text(
                                        text = n.titulo,
                                        style = MaterialTheme.typography.labelMedium,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldDarkBorder,
                                        modifier = Modifier.weight(1f)
                                    )
                                    if (!n.leida) {
                                        TextButton(
                                            onClick = { onMarcarNotificacionLeida(n.id) },
                                            contentPadding = PaddingValues(horizontal = 6.dp, vertical = 0.dp)
                                        ) {
                                            Text("Leída", fontSize = 11.sp, fontWeight = FontWeight.Bold, color = FieldPrimary)
                                        }
                                    }
                                }
                                Text(
                                    text = n.mensaje,
                                    style = MaterialTheme.typography.bodySmall,
                                    color = FieldOnSurfaceVariant,
                                    fontSize = 12.sp
                                )
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TactileButton(
                    text = "Cerrar",
                    icon = Icons.Default.Close,
                    minHeight = 44.dp,
                    compact = true,
                    onClick = { showNotificationsSheet = false }
                )
            },
            containerColor = FieldSurfaceContainerLowest
        )
    }

    if (showCustomizeDialog) {
        CustomizeWorkspaceDialog(
            activeRole = activeRole,
            currentPrefs = effectivePrefs,
            galpones = galponesCatalog,
            turnos = horariosCatalog.filter { it.tipoHorario == "TURNO_JORNADA" }.ifEmpty { horariosCatalog },
            largeTextEnabled = largeTextEnabled,
            onLargeTextChanged = onLargeTextChanged,
            onSave = { updated ->
                onSaveUiPreferences(updated)
                showCustomizeDialog = false
            },
            onResetDefault = {
                onResetUiPreferences()
                showCustomizeDialog = false
            },
            onDismissRequest = { showCustomizeDialog = false }
        )
    }

    if (showTodayActivityDialog) {
        val sdfHoy = remember { SimpleDateFormat("HH:mm", Locale.getDefault()) }
        AlertDialog(
            onDismissRequest = { showTodayActivityDialog = false },
            title = {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Default.History, contentDescription = null, tint = FieldPrimary)
                    Spacer(modifier = Modifier.width(8.dp))
                    Text("Mi Actividad de Hoy (${todayActivityEntries.size})", fontWeight = FontWeight.Bold)
                }
            },
            text = {
                if (todayActivityEntries.isEmpty()) {
                    Text(
                        text = "Aún no registras movimientos locales hoy. Cuando guardes raciones, labores o eventos, podrás revisarlos aquí al instante.",
                        style = MaterialTheme.typography.bodySmall,
                        color = FieldOnSurfaceVariant
                    )
                } else {
                    LazyColumn(
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 360.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        items(todayActivityEntries.size) { idx ->
                            val entry = todayActivityEntries[idx]
                            Surface(
                                shape = RoundedCornerShape(10.dp),
                                color = FieldSurfaceContainerLow,
                                border = BorderStroke(1.dp, FieldOutlineVariant)
                            ) {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .padding(10.dp),
                                    horizontalArrangement = Arrangement.SpaceBetween,
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Column(modifier = Modifier.weight(1f)) {
                                        Text(
                                            text = entry.titulo,
                                            style = MaterialTheme.typography.labelMedium,
                                            fontWeight = FontWeight.Bold,
                                            color = FieldDarkBorder,
                                            maxLines = 2,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                        Text(
                                            text = "${sdfHoy.format(Date(entry.timestamp))} • ${entry.subtitulo}",
                                            style = MaterialTheme.typography.bodySmall,
                                            fontSize = 11.sp,
                                            color = FieldOnSurfaceVariant,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                    }
                                    Spacer(modifier = Modifier.width(8.dp))
                                    Surface(
                                        shape = RoundedCornerShape(6.dp),
                                        color = if (entry.sincronizado) FieldGreenPositive.copy(alpha = 0.14f) else FieldWarningContainer
                                    ) {
                                        Text(
                                            text = if (entry.sincronizado) "Enviado" else "Por enviar",
                                            fontSize = 10.sp,
                                            fontWeight = FontWeight.Black,
                                            color = if (entry.sincronizado) FieldGreenPositive else FieldOrangeWarning,
                                            modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp)
                                        )
                                    }
                                }
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { showTodayActivityDialog = false }) { Text("Cerrar") }
            },
            containerColor = FieldSurfaceContainerLowest
        )
    }

    if (showSyncQueueDialog) {
        val sdfQ = remember { SimpleDateFormat("dd/MM HH:mm", Locale.getDefault()) }
        AlertDialog(
            onDismissRequest = { showSyncQueueDialog = false },
            title = {
                Text(
                    "Registros por enviar (${syncQueueItems.size})",
                    fontWeight = FontWeight.Bold
                )
            },
            text = {
                if (syncQueueItems.isEmpty()) {
                    Text(
                        "Todo está enviado. No quedan registros pendientes en este teléfono.",
                        style = MaterialTheme.typography.bodySmall,
                        color = FieldOnSurfaceVariant
                    )
                } else {
                    LazyColumn(
                        modifier = Modifier
                            .fillMaxWidth()
                            .heightIn(max = 360.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        items(syncQueueItems.size) { idx ->
                            val q = syncQueueItems[idx]
                            val isFail = q.status == SyncStatus.FAILED
                            Card(
                                colors = CardDefaults.cardColors(
                                    containerColor = if (isFail) FieldErrorContainer.copy(alpha = 0.45f) else FieldSurfaceContainerLow
                                ),
                                border = BorderStroke(1.dp, if (isFail) FieldError else FieldOutlineVariant)
                            ) {
                                Column(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .padding(10.dp),
                                    verticalArrangement = Arrangement.spacedBy(4.dp)
                                ) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            text = q.entityType,
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = if (isFail) FieldError else FieldPrimary
                                        )
                                        Text(
                                            text = "${q.status.name} · ${sdfQ.format(Date(q.timestamp))}",
                                            style = MaterialTheme.typography.labelSmall,
                                            color = FieldOnSurfaceVariant
                                        )
                                    }
                                    if (!q.lastError.isNullOrBlank()) {
                                        Text(
                                            text = q.lastError,
                                            style = MaterialTheme.typography.bodySmall,
                                            fontSize = 11.sp,
                                            color = FieldError
                                        )
                                    }
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.End
                                    ) {
                                        if (isFail) {
                                            TextButton(
                                                onClick = { onRetrySyncItem(q.id) },
                                                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                            ) {
                                                Text("Reintentar", fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                            }
                                        }
                                        TextButton(
                                            onClick = { onDeleteSyncItem(q.id) },
                                            contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp)
                                        ) {
                                            Text("Descartar", fontSize = 11.sp, color = FieldError)
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            },
            confirmButton = {
                Button(
                    enabled = !isSyncing && syncQueueItems.isNotEmpty(),
                    onClick = {
                        onRetryFailed()
                        onSyncNow()
                        showSyncQueueDialog = false
                    }
                ) { Text("Sincronizar Todo") }
            },
            dismissButton = {
                TextButton(onClick = { showSyncQueueDialog = false }) { Text("Cerrar") }
            }
        )
    }
}

@Composable
private fun DashboardCompactTopBar(
    farmName: String = "GRANJA SAN JOSÉ",
    pendingSyncCount: Int,
    failedSyncCount: Int,
    isOnline: Boolean = true,
    isSyncing: Boolean = false,
    notificacionesNoLeidasCount: Int,
    onSyncClick: () -> Unit,
    onNotificationsClick: () -> Unit
) {
    Surface(
        color = FieldSurfaceContainer,
        modifier = Modifier
            .fillMaxWidth()
            .drawBehind {
                drawLine(
                    color = FieldDarkBorder,
                    start = Offset(0f, size.height),
                    end = Offset(size.width, size.height),
                    strokeWidth = 2.dp.toPx()
                )
            }
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .statusBarsPadding()
                .padding(horizontal = 14.dp, vertical = 10.dp),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Row(
                verticalAlignment = Alignment.CenterVertically,
                modifier = Modifier.weight(1f)
            ) {
                Box(
                    modifier = Modifier
                        .size(38.dp)
                        .clip(RoundedCornerShape(8.dp))
                        .background(Color(0xFF283A13))
                        .border(BorderStroke(1.5.dp, FieldDarkBorder), RoundedCornerShape(8.dp)),
                    contentAlignment = Alignment.Center
                ) {
                    Image(
                        painter = painterResource(id = com.example.porciapp.R.drawable.app_logo),
                        contentDescription = "Logo Granja San José",
                        contentScale = ContentScale.Crop,
                        modifier = Modifier.fillMaxSize()
                    )
                }
                Spacer(modifier = Modifier.width(10.dp))
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = farmName,
                        style = MaterialTheme.typography.titleMedium,
                        fontWeight = FontWeight.Black,
                        color = FieldPrimary,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Text(
                        text = "Control Porcino Móvil",
                        style = MaterialTheme.typography.labelSmall,
                        color = FieldOnSurfaceVariant,
                        fontWeight = FontWeight.SemiBold,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }

            Spacer(modifier = Modifier.width(8.dp))

            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                // Pastilla de estado de conectividad y sincronización (1 toque para sincronizar)
                val hasPending = pendingSyncCount > 0 || failedSyncCount > 0
                val totalPending = pendingSyncCount + failedSyncCount
                val pillBg = when {
                    isSyncing -> FieldSecondaryContainer
                    !isOnline -> FieldOrangeWarning.copy(alpha = 0.25f)
                    hasPending -> FieldOrangeWarning.copy(alpha = 0.2f)
                    else -> FieldGreenPositive.copy(alpha = 0.15f)
                }
                val pillBorder = when {
                    isSyncing -> FieldPrimary
                    !isOnline || hasPending -> FieldOrangeWarning
                    else -> FieldGreenPositive
                }
                val pillIcon = when {
                    isSyncing -> Icons.Default.Sync
                    !isOnline -> Icons.Default.WifiOff
                    hasPending -> Icons.Default.Sync
                    else -> Icons.Default.CloudDone
                }
                val pillText = when {
                    isSyncing -> "Sync..."
                    !isOnline && hasPending -> "Offline · $totalPending"
                    !isOnline -> "Offline"
                    hasPending -> "$totalPending Sync"
                    else -> "Al día"
                }
                Surface(
                    shape = RoundedCornerShape(8.dp),
                    color = pillBg,
                    border = BorderStroke(1.5.dp, pillBorder),
                    modifier = Modifier.clickable(enabled = !isSyncing) { onSyncClick() }
                ) {
                    Row(
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 6.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(
                            imageVector = pillIcon,
                            contentDescription = "Sincronización",
                            tint = if (isSyncing) FieldPrimary else if (!isOnline || hasPending) FieldDarkBorder else FieldGreenPositive,
                            modifier = Modifier.size(16.dp)
                        )
                        Spacer(modifier = Modifier.width(4.dp))
                        Text(
                            text = pillText,
                            style = MaterialTheme.typography.labelSmall,
                            fontWeight = FontWeight.ExtraBold,
                            color = FieldDarkBorder,
                            maxLines = 1,
                            softWrap = false
                        )
                    }
                }

                // Campana de notificaciones
                Box(
                    modifier = Modifier
                        .size(38.dp)
                        .clip(RoundedCornerShape(8.dp))
                        .background(FieldSurfaceContainerHigh)
                        .border(BorderStroke(1.5.dp, FieldDarkBorder), RoundedCornerShape(8.dp))
                        .clickable { onNotificationsClick() },
                    contentAlignment = Alignment.Center
                ) {
                    Icon(
                        imageVector = Icons.Default.Notifications,
                        contentDescription = "Notificaciones",
                        tint = FieldDarkBorder,
                        modifier = Modifier.size(20.dp)
                    )
                    if (notificacionesNoLeidasCount > 0) {
                        Box(
                            modifier = Modifier
                                .align(Alignment.TopEnd)
                                .padding(3.dp)
                                .size(14.dp)
                                .clip(CircleShape)
                                .background(FieldError),
                            contentAlignment = Alignment.Center
                        ) {
                            Text(
                                text = notificacionesNoLeidasCount.coerceAtMost(9).toString(),
                                color = Color.White,
                                fontSize = 8.sp,
                                fontWeight = FontWeight.Black
                            )
                        }
                    }
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun RoleShiftHeaderCard(
    profile: UserProfile,
    uiPrefs: WorkspaceUiPreferences,
    galponesCatalog: List<CatGalponEntity>,
    horariosCatalog: List<CatHorarioEntity>,
    pendingSyncCount: Int,
    failedSyncCount: Int,
    todayActivityCount: Int = 0,
    isOnline: Boolean = true,
    isSyncing: Boolean = false,
    lastSyncAtMillis: Long = 0L,
    onProfileClick: () -> Unit,
    onCustomizeClick: () -> Unit,
    onOpenTodayActivity: () -> Unit = {},
    onSyncNow: () -> Unit,
    onRetryFailed: () -> Unit,
    onDiscardFailed: () -> Unit,
    onOpenSyncQueue: () -> Unit = {}
) {
    val roleAccent = when (profile.rol) {
        UserRole.OPERARIO -> RoleOperarioAccent
        UserRole.VETERINARIO -> RoleVeterinarioAccent
        UserRole.ADMINISTRADOR -> RoleAdminAccent
    }
    val roleBadgeBg = when (profile.rol) {
        UserRole.OPERARIO -> RoleOperarioContainer
        UserRole.VETERINARIO -> RoleVeterinarioContainer
        UserRole.ADMINISTRADOR -> RoleAdminContainer
    }

    val galponLabel = remember(uiPrefs.galponPredeterminado, galponesCatalog) {
        if (uiPrefs.galponPredeterminado.isBlank()) "" else {
            galponesCatalog.firstOrNull { it.codigo == uiPrefs.galponPredeterminado }?.nombre
                ?: uiPrefs.galponPredeterminado
        }
    }
    val turnoLabel = remember(uiPrefs.turnoPredeterminado, horariosCatalog) {
        if (uiPrefs.turnoPredeterminado.isBlank()) "" else {
            horariosCatalog.firstOrNull { it.codigo == uiPrefs.turnoPredeterminado }?.nombre
                ?: uiPrefs.turnoPredeterminado
        }
    }

    TactileCard(
        modifier = Modifier.fillMaxWidth(),
        backgroundColor = FieldSurfaceContainerLowest,
        borderColor = roleAccent.copy(alpha = 0.35f)
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(44.dp)
                    .clip(RoundedCornerShape(12.dp))
                    .background(roleAccent),
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = profile.rol.icon,
                    contentDescription = null,
                    tint = Color.White,
                    modifier = Modifier.size(23.dp)
                )
            }
            Spacer(modifier = Modifier.width(10.dp))
            Column(modifier = Modifier.weight(1f)) {
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    Box(
                        modifier = Modifier
                            .clip(RoundedCornerShape(6.dp))
                            .background(roleBadgeBg)
                            .padding(horizontal = 8.dp, vertical = 2.dp)
                    ) {
                        Text(
                            text = profile.rol.titulo.uppercase(),
                            fontSize = 10.sp,
                            fontWeight = FontWeight.Black,
                            color = roleAccent,
                            maxLines = 1,
                            softWrap = false
                        )
                    }
                    Text(
                        text = profile.rol.etiqueta,
                        style = MaterialTheme.typography.labelSmall,
                        color = FieldOnSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.weight(1f)
                    )
                }
                Spacer(modifier = Modifier.height(3.dp))
                Text(
                    text = profile.nombre,
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.ExtraBold,
                    color = FieldOnSurface,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }

        val syncStatusText = remember(isOnline, isSyncing, lastSyncAtMillis) {
            when {
                isSyncing -> "Actualizando datos..."
                !isOnline -> "Sin internet · Guardado en celular"
                lastSyncAtMillis > 0L -> {
                    val hora = SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date(lastSyncAtMillis))
                    "En línea · Al día $hora"
                }
                else -> "En línea · Conectado a la granja"
            }
        }
        Spacer(modifier = Modifier.height(8.dp))
        FlowRow(
            horizontalArrangement = Arrangement.spacedBy(6.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp),
            modifier = Modifier.fillMaxWidth()
        ) {
            Surface(
                shape = RoundedCornerShape(6.dp),
                color = if (!isOnline) FieldOrangeWarning.copy(alpha = 0.2f) else FieldGreenPositive.copy(alpha = 0.14f),
                border = BorderStroke(1.dp, if (!isOnline) FieldOrangeWarning else FieldGreenPositive.copy(alpha = 0.55f))
            ) {
                Text(
                    text = syncStatusText,
                    style = MaterialTheme.typography.labelSmall,
                    fontWeight = FontWeight.Bold,
                    color = if (!isOnline) FieldDarkBorder else FieldGreenPositive,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                )
            }
            if (galponLabel.isNotBlank()) {
                Surface(
                    shape = RoundedCornerShape(6.dp),
                    color = FieldSurfaceContainerHigh,
                    border = BorderStroke(1.dp, FieldOutlineVariant)
                ) {
                    Text(
                        text = "Galpón: $galponLabel",
                        style = MaterialTheme.typography.labelSmall,
                        fontWeight = FontWeight.SemiBold,
                        color = FieldOnSurface,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                    )
                }
            }
            if (turnoLabel.isNotBlank()) {
                Surface(
                    shape = RoundedCornerShape(6.dp),
                    color = roleBadgeBg.copy(alpha = 0.7f),
                    border = BorderStroke(1.dp, roleAccent.copy(alpha = 0.25f))
                ) {
                    Text(
                        text = "Turno: $turnoLabel",
                        style = MaterialTheme.typography.labelSmall,
                        fontWeight = FontWeight.SemiBold,
                        color = roleAccent,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis,
                        modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                    )
                }
            }
        }

        Spacer(modifier = Modifier.height(10.dp))
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            TactileButton(
                onClick = onCustomizeClick,
                text = "Personalizar",
                icon = Icons.Default.Tune,
                backgroundColor = roleBadgeBg,
                contentColor = roleAccent,
                minHeight = 38.dp,
                shadowOffset = 1.dp,
                compact = true,
                modifier = Modifier.weight(1f)
            )
            TactileButton(
                onClick = onOpenTodayActivity,
                text = if (todayActivityCount > 0) "Hoy ($todayActivityCount)" else "Hoy",
                icon = Icons.Default.History,
                backgroundColor = FieldSurfaceContainer,
                contentColor = FieldPrimary,
                minHeight = 38.dp,
                shadowOffset = 1.dp,
                compact = true,
                modifier = Modifier.weight(0.95f)
            )
            TactileButton(
                onClick = onProfileClick,
                text = "Turno",
                icon = Icons.Default.Badge,
                backgroundColor = FieldSurfaceContainer,
                contentColor = FieldOnSurface,
                minHeight = 38.dp,
                shadowOffset = 1.dp,
                compact = true,
                modifier = Modifier.weight(0.8f)
            )
        }

        // Si hay registros pendientes o fallidos en cola Outbox, mostrar barra directa sin compresión en pantallas estrechas
        if (pendingSyncCount > 0 || failedSyncCount > 0) {
            Spacer(modifier = Modifier.height(10.dp))
            HorizontalDivider(color = FieldOutlineVariant)
            Spacer(modifier = Modifier.height(8.dp))
            Column(
                modifier = Modifier.fillMaxWidth(),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Text(
                    text = if (failedSyncCount > 0)
                        "$failedSyncCount con error • $pendingSyncCount pendientes"
                    else
                        "$pendingSyncCount registro(s) guardados en el teléfono",
                    style = MaterialTheme.typography.labelMedium,
                    fontWeight = FontWeight.Bold,
                    color = if (failedSyncCount > 0) FieldError else FieldDarkBorder,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.fillMaxWidth()
                )
                Text(
                    text = if (failedSyncCount > 0)
                        "Reintenta el envío o descarta los registros inválidos de versiones anteriores."
                    else
                        "Listos para enviar al servidor central",
                    style = MaterialTheme.typography.bodySmall,
                    fontSize = 11.sp,
                    color = FieldOnSurfaceVariant,
                    maxLines = 2,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.fillMaxWidth()
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    TactileButton(
                        onClick = if (failedSyncCount > 0) onRetryFailed else onSyncNow,
                        text = if (isSyncing) "Sincronizando..." else if (failedSyncCount > 0) "Reintentar" else "Sincronizar",
                        icon = Icons.Default.Sync,
                        backgroundColor = roleAccent,
                        contentColor = Color.White,
                        minHeight = 38.dp,
                        shadowOffset = 1.dp,
                        compact = true,
                        enabled = !isSyncing,
                        modifier = Modifier.weight(1f)
                    )
                    if (failedSyncCount > 0) {
                        TactileButton(
                            onClick = onDiscardFailed,
                            text = "Descartar ($failedSyncCount)",
                            icon = Icons.Default.DeleteSweep,
                            backgroundColor = FieldErrorContainer,
                            contentColor = FieldOnErrorContainer,
                            minHeight = 38.dp,
                            shadowOffset = 1.dp,
                            compact = true,
                            modifier = Modifier.weight(1f)
                        )
                    }
                    TactileButton(
                        onClick = onOpenSyncQueue,
                        text = "Ver Cola",
                        icon = Icons.AutoMirrored.Filled.FormatListBulleted,
                        backgroundColor = FieldSurfaceContainer,
                        contentColor = FieldOnSurface,
                        minHeight = 38.dp,
                        shadowOffset = 1.dp,
                        compact = true,
                        modifier = Modifier.weight(1f)
                    )
                }
            }
        }
    }
}

@Composable
private fun RoleActionGridCard(
    item: RoleActionItem,
    activeRole: UserRole = UserRole.ADMINISTRADOR,
    modifier: Modifier = Modifier
) {
    val roleAccent = when (activeRole) {
        UserRole.OPERARIO -> RoleOperarioAccent
        UserRole.VETERINARIO -> RoleVeterinarioAccent
        UserRole.ADMINISTRADOR -> RoleAdminAccent
    }
    val roleContainer = when (activeRole) {
        UserRole.OPERARIO -> RoleOperarioContainer
        UserRole.VETERINARIO -> RoleVeterinarioContainer
        UserRole.ADMINISTRADOR -> RoleAdminContainer
    }

    val bgColor = if (item.isPrimaryEmphasis) roleAccent else FieldSurfaceContainerLowest
    val titleColor = if (item.isPrimaryEmphasis) Color.White else FieldOnSurface
    val subColor = if (item.isPrimaryEmphasis) Color.White.copy(alpha = 0.88f) else FieldOnSurfaceVariant

    TactileCard(
        modifier = modifier
            .heightIn(min = 118.dp)
            .clickable { item.onClick() },
        backgroundColor = bgColor,
        borderColor = if (item.isPrimaryEmphasis) roleAccent else FieldOutlineVariant,
        shadowOffset = 2.dp
    ) {
        Column(
            modifier = Modifier.fillMaxWidth(),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.Top
            ) {
                Box(
                    modifier = Modifier
                        .size(40.dp)
                        .clip(RoundedCornerShape(12.dp))
                        .background(if (item.isPrimaryEmphasis) Color.White.copy(alpha = 0.2f) else roleContainer),
                    contentAlignment = Alignment.Center
                ) {
                    Icon(
                        imageVector = item.icon,
                        contentDescription = null,
                        tint = if (item.isPrimaryEmphasis) Color.White else roleAccent,
                        modifier = Modifier.size(22.dp)
                    )
                }

                Spacer(modifier = Modifier.width(6.dp))

                Box(
                    modifier = Modifier
                        .weight(1f, fill = false)
                        .clip(RoundedCornerShape(8.dp))
                        .background(if (item.isPrimaryEmphasis) Color.White else FieldSurfaceContainer)
                        .padding(horizontal = 7.dp, vertical = 3.dp)
                ) {
                    Text(
                        text = item.badge,
                        fontSize = 10.sp,
                        fontWeight = FontWeight.ExtraBold,
                        color = roleAccent,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }

            Column {
                Text(
                    text = item.title,
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.ExtraBold,
                    color = titleColor,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text(
                    text = item.subtitle,
                    style = MaterialTheme.typography.bodySmall,
                    fontSize = 11.sp,
                    color = subColor,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
        }
    }
}

@Composable
private fun CompactSupportToolPill(
    label: String,
    icon: ImageVector,
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = FieldSurfaceContainerLowest,
        border = BorderStroke(1.5.dp, FieldDarkBorder),
        modifier = modifier.clickable { onClick() }
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 8.dp, vertical = 10.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.Center
        ) {
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = FieldPrimary,
                modifier = Modifier.size(16.dp)
            )
            Spacer(modifier = Modifier.width(5.dp))
            Text(
                text = label,
                style = MaterialTheme.typography.labelSmall,
                fontWeight = FontWeight.Bold,
                color = FieldDarkBorder,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}

@Composable
private fun QuickDashboardTaskRow(
    tarea: TareaEntity,
    onCompleteClick: () -> Unit,
    onOpenClick: () -> Unit
) {
    Surface(
        shape = RoundedCornerShape(8.dp),
        color = FieldSurfaceContainerHigh,
        border = BorderStroke(1.dp, FieldDarkBorder.copy(alpha = 0.4f)),
        modifier = Modifier
            .fillMaxWidth()
            .clickable { onOpenClick() }
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 10.dp, vertical = 8.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            Box(
                modifier = Modifier
                    .size(34.dp)
                    .clip(RoundedCornerShape(6.dp))
                    .background(FieldSurfaceContainerLowest)
                    .border(BorderStroke(1.5.dp, FieldPrimary), RoundedCornerShape(6.dp))
                    .clickable { onCompleteClick() },
                contentAlignment = Alignment.Center
            ) {
                Icon(
                    imageVector = Icons.Default.Check,
                    contentDescription = "Completar tarea",
                    tint = FieldPrimary,
                    modifier = Modifier.size(18.dp)
                )
            }
            Spacer(modifier = Modifier.width(10.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    text = tarea.titulo,
                    style = MaterialTheme.typography.labelLarge,
                    fontWeight = FontWeight.Bold,
                    color = FieldDarkBorder,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    textDecoration = if (tarea.completada) TextDecoration.LineThrough else TextDecoration.None
                )
                Text(
                    text = "${tarea.horaProgramada} • ${tarea.galponEtapa}",
                    style = MaterialTheme.typography.bodySmall,
                    fontSize = 11.sp,
                    color = FieldOnSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
            }
            Spacer(modifier = Modifier.width(6.dp))
            if (tarea.esRecurrente) {
                Surface(
                    shape = RoundedCornerShape(4.dp),
                    color = Color(0xFF4338CA).copy(alpha = 0.14f)
                ) {
                    Text(
                        text = "REP",
                        fontSize = 9.sp,
                        fontWeight = FontWeight.ExtraBold,
                        color = Color(0xFF3730A3),
                        modifier = Modifier.padding(horizontal = 5.dp, vertical = 2.dp)
                    )
                }
                Spacer(modifier = Modifier.width(4.dp))
            }
            Surface(
                shape = RoundedCornerShape(4.dp),
                color = if (tarea.prioridad.equals("Urgente", true) || tarea.prioridad.equals("Alta", true))
                    FieldErrorContainer else FieldSecondaryContainer
            ) {
                Text(
                    text = tarea.prioridad.uppercase(),
                    fontSize = 9.sp,
                    fontWeight = FontWeight.ExtraBold,
                    color = if (tarea.prioridad.equals("Urgente", true) || tarea.prioridad.equals("Alta", true))
                        FieldOnErrorContainer else FieldPrimary,
                    modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                )
            }
        }
    }
}

@Composable
private fun CompactMetricTile(
    title: String,
    mainValue: String,
    subText: String,
    icon: ImageVector,
    onClick: () -> Unit,
    modifier: Modifier = Modifier
) {
    TactileCard(
        modifier = modifier
            .heightIn(min = 94.dp)
            .clickable { onClick() },
        backgroundColor = FieldSurfaceContainerLowest,
        shadowOffset = 2.dp
    ) {
        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text(
                text = title,
                fontSize = 10.sp,
                fontWeight = FontWeight.ExtraBold,
                color = FieldOnSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier.weight(1f)
            )
            Spacer(modifier = Modifier.width(4.dp))
            Icon(
                imageVector = icon,
                contentDescription = null,
                tint = FieldPrimary,
                modifier = Modifier.size(16.dp)
            )
        }
        Spacer(modifier = Modifier.height(4.dp))
        Text(
            text = mainValue,
            style = MaterialTheme.typography.titleLarge,
            fontWeight = FontWeight.Black,
            color = FieldPrimary,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
        Text(
            text = subText,
            style = MaterialTheme.typography.bodySmall,
            fontSize = 11.sp,
            color = FieldOnSurfaceVariant,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
private fun RoleDailyFocusCard(
    activeRole: UserRole,
    tareas: List<TareaEntity>,
    silos: List<com.example.porciapp.data.repository.CatalogSilo>,
    cerdasCount: Int,
    protocolosCount: Int,
    insumosCount: Int,
    lowStockCount: Int,
    rutinasActivasCount: Int,
    onOpenInventory: () -> Unit,
    onOpenAgenda: () -> Unit
) {
    val totalTareas = tareas.size
    val completadas = tareas.count { it.completada }
    val pctTareas = if (totalTareas > 0) (completadas.toFloat() / totalTareas.toFloat()).coerceIn(0f, 1f) else 1f
    val silosCriticos = silos.count { it.pctOcupacion < 35.0 }

    val (accent, bg, titulo, resumen, ctaText, onCta) = when (activeRole) {
        UserRole.OPERARIO -> listOf(
            RoleOperarioAccent,
            RoleOperarioContainer,
            "Tu Turno Operativo • $completadas/$totalTareas tareas listas",
            if (silosCriticos > 0) "$silosCriticos silo(s) bajo 35% • $insumosCount insumos disponibles en bodega"
            else "Silos en nivel estable • $insumosCount insumos disponibles en bodega",
            "Bodega",
            onOpenInventory
        )
        UserRole.VETERINARIO -> listOf(
            RoleVeterinarioAccent,
            RoleVeterinarioContainer,
            "Salud de la Granja • $cerdasCount cerdas y $protocolosCount planes",
            if (lowStockCount > 0) "$lowStockCount producto(s) bajos en bodega"
            else "Medicinas al día • $rutinasActivasCount rutina(s) programadas",
            "Medicinas",
            onOpenInventory
        )
        UserRole.ADMINISTRADOR -> listOf(
            RoleAdminAccent,
            RoleAdminContainer,
            "Control Ejecutivo • $rutinasActivasCount rutinas activas",
            if (lowStockCount > 0) "$lowStockCount insumo(s) en alerta de compra • ${tareas.count { !it.completada }} tareas pendientes"
            else "Stock bajo control ($insumosCount ítems) • ${tareas.count { !it.completada }} tareas pendientes",
            "Agenda",
            onOpenAgenda
        )
    }.let { arr ->
        @Suppress("UNCHECKED_CAST")
        FocusUiHolder(
            accent = arr[0] as Color,
            bg = arr[1] as Color,
            titulo = arr[2] as String,
            resumen = arr[3] as String,
            ctaText = arr[4] as String,
            onCta = arr[5] as () -> Unit
        )
    }

    Surface(
        shape = RoundedCornerShape(12.dp),
        color = bg.copy(alpha = 0.55f),
        border = BorderStroke(1.dp, accent.copy(alpha = 0.35f)),
        modifier = Modifier.fillMaxWidth()
    ) {
        Column(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Column(modifier = Modifier.weight(1f)) {
                    Text(
                        text = titulo,
                        style = MaterialTheme.typography.labelLarge,
                        fontWeight = FontWeight.ExtraBold,
                        color = FieldDarkBorder,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                    Text(
                        text = resumen,
                        style = MaterialTheme.typography.bodySmall,
                        fontSize = 11.sp,
                        color = FieldOnSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
                Spacer(modifier = Modifier.width(8.dp))
                Surface(
                    shape = RoundedCornerShape(8.dp),
                    color = accent,
                    modifier = Modifier.clickable { onCta() }
                ) {
                    Text(
                        text = ctaText,
                        style = MaterialTheme.typography.labelSmall,
                        fontWeight = FontWeight.Bold,
                        color = Color.White,
                        modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                    )
                }
            }
            if (activeRole == UserRole.OPERARIO && totalTareas > 0) {
                LinearProgressIndicator(
                    progress = { pctTareas },
                    modifier = Modifier
                        .fillMaxWidth()
                        .height(6.dp)
                        .clip(RoundedCornerShape(3.dp)),
                    color = accent,
                    trackColor = FieldSurfaceContainerLowest
                )
            }
        }
    }
}

private data class TodayActivityItem(
    val titulo: String,
    val subtitulo: String,
    val timestamp: Long,
    val sincronizado: Boolean
)

@Composable
private fun RoleOnboardingTipCard(
    activeRole: UserRole,
    onDismiss: () -> Unit
) {
    val (titulo, cuerpo) = when (activeRole) {
        UserRole.OPERARIO -> "Guía rápida de Turno Operario" to
            "Desliza hacia abajo en Inicio para traer insumos o rutinas nuevas. Todo lo que registres sin internet se guarda seguro en tu teléfono."
        UserRole.VETERINARIO -> "Guía rápida Veterinaria" to
            "En Medicinas ves el botiquín y vacunas al día; en Actividades puedes deslizar a la izquierda cualquier tarea para completarla."
        UserRole.ADMINISTRADOR -> "Guía rápida de Administración" to
            "Consulta tu valoración en Bodega, programa rutinas repetitivas en Agenda y ajusta Texto Grande o Moneda desde Personalizar."
    }
    Surface(
        shape = RoundedCornerShape(12.dp),
        color = FieldSecondaryContainer.copy(alpha = 0.7f),
        border = BorderStroke(1.dp, FieldPrimary.copy(alpha = 0.35f)),
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 10.dp),
            verticalAlignment = Alignment.Top
        ) {
            Icon(
                imageVector = Icons.Default.Lightbulb,
                contentDescription = null,
                tint = FieldPrimary,
                modifier = Modifier.size(20.dp)
            )
            Spacer(modifier = Modifier.width(8.dp))
            Column(modifier = Modifier.weight(1f)) {
                Text(titulo, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.ExtraBold, color = FieldPrimary)
                Spacer(modifier = Modifier.height(2.dp))
                Text(cuerpo, style = MaterialTheme.typography.bodySmall, fontSize = 11.sp, color = FieldDarkBorder)
            }
            IconButton(onClick = onDismiss, modifier = Modifier.size(28.dp)) {
                Icon(Icons.Default.Close, contentDescription = "Ocultar guía", tint = FieldOnSurfaceVariant, modifier = Modifier.size(16.dp))
            }
        }
    }
}

private data class FocusUiHolder(
    val accent: Color,
    val bg: Color,
    val titulo: String,
    val resumen: String,
    val ctaText: String,
    val onCta: () -> Unit
)
