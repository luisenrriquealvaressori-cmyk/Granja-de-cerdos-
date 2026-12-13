package com.example.porciapp

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.animation.*
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.unit.Density
import androidx.compose.ui.unit.dp
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.compose.LocalLifecycleOwner
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.net.NetworkMonitor
import com.example.porciapp.data.repository.FarmRepository
import com.example.porciapp.data.sync.SyncManager
import com.example.porciapp.ui.components.FieldBottomNavBar
import com.example.porciapp.ui.navigation.Screen
import com.example.porciapp.ui.screens.*
import com.example.porciapp.ui.theme.FieldBackground
import com.example.porciapp.ui.theme.PORCIAPPTheme
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {

    private lateinit var farmRepository: FarmRepository
    private lateinit var networkMonitor: NetworkMonitor

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()

        farmRepository = FarmRepository(applicationContext)
        networkMonitor = NetworkMonitor.get(applicationContext)

        // Configurar sincronización periódica con WorkManager
        SyncManager.setupPeriodicSync(applicationContext)

        setContent {
            val largeTextEnabled by farmRepository.sessionManager.largeTextFlow.collectAsState()
            val baseDensity = LocalDensity.current
            CompositionLocalProvider(
                LocalDensity provides Density(
                    density = baseDensity.density,
                    fontScale = baseDensity.fontScale * if (largeTextEnabled) 1.15f else 1.0f
                )
            ) {
            PORCIAPPTheme(darkTheme = false) {
                val coroutineScope = rememberCoroutineScope()
                val snackbarHostState = remember { SnackbarHostState() }
                val context = LocalContext.current

                // Observar sesión JWT cifrada en Keystore y estado en vivo de red/sincronización
                val activeSession by farmRepository.sessionManager.session.collectAsState()
                val isOnline by networkMonitor.isOnline.collectAsState()
                val isSyncing by farmRepository.isSyncing.collectAsState()
                val lastSyncAtMillis by farmRepository.lastSyncAtMillis.collectAsState()
                val lifecycleOwner = LocalLifecycleOwner.current

                DisposableEffect(lifecycleOwner, activeSession?.token, isOnline, lastSyncAtMillis) {
                    val observer = LifecycleEventObserver { _, event ->
                        if (event == Lifecycle.Event.ON_RESUME) {
                            val session = activeSession
                            val elapsed = System.currentTimeMillis() - lastSyncAtMillis
                            if (isOnline &&
                                session != null &&
                                !session.isExpired() &&
                                !session.token.startsWith("OFFLINE_BEARER") &&
                                elapsed >= 15_000L
                            ) {
                                coroutineScope.launch {
                                    try {
                                        farmRepository.refreshCatalog()
                                    } catch (_: Exception) {}
                                }
                            }
                        }
                    }
                    lifecycleOwner.lifecycle.addObserver(observer)
                    onDispose { lifecycleOwner.lifecycle.removeObserver(observer) }
                }

                // Si no hay sesión válida, la pantalla de inicio es Login
                var currentScreen by remember(activeSession) {
                    mutableStateOf(if (activeSession != null && !activeSession!!.isExpired()) Screen.Dashboard else Screen.Login)
                }
                var selectedTabIndex by remember { mutableIntStateOf(0) }

                val activeRole = activeSession?.rol ?: UserRole.ADMINISTRADOR
                val activeProfile = activeSession?.toProfile() ?: UserProfile.defaultFor(activeRole)

                // Sincronizar automáticamente (enviar Outbox pendiente y actualizar catálogo) al abrir sesión activa
                LaunchedEffect(activeSession?.userId, activeSession?.token) {
                    val session = activeSession
                    if (session != null && !session.isExpired()) {
                        try {
                            farmRepository.clearRoleScopedCacheIfUserChanged(session.userId, session.rol)
                        } catch (_: Exception) {}
                        if (networkMonitor.isCurrentlyOnline()) {
                            try {
                                farmRepository.syncAll()
                            } catch (_: Exception) {}
                        } else {
                            try {
                                if (farmRepository.getPendingCount() > 0) {
                                    SyncManager.enqueueReconnectSync(context)
                                }
                            } catch (_: Exception) {}
                        }
                    }
                }

                // Sincronización automática inmediata en primer plano cuando regresa la señal de internet
                var wasOffline by remember { mutableStateOf(!networkMonitor.isCurrentlyOnline()) }
                LaunchedEffect(isOnline, activeSession?.token) {
                    val session = activeSession
                    if (!isOnline) {
                        wasOffline = true
                        return@LaunchedEffect
                    }
                    if (wasOffline && session != null && !session.isExpired()) {
                        wasOffline = false
                        when (val res = farmRepository.syncAll()) {
                            is FarmRepository.SyncAllResult.Synced -> {
                                val msg = if (res.savedCount > 0) {
                                    "Conexión recuperada • ${res.savedCount} registro(s) subidos y catálogo al día"
                                } else {
                                    "Conexión recuperada • Catálogo actualizado con la base de datos"
                                }
                                snackbarHostState.showSnackbar(msg)
                            }
                            is FarmRepository.SyncAllResult.AuthRequired -> {
                                snackbarHostState.showSnackbar("Conexión recuperada • ${res.message}")
                            }
                            is FarmRepository.SyncAllResult.OfflineOrFailed -> {
                                if (res.pendingRemaining > 0) {
                                    SyncManager.enqueueReconnectSync(context)
                                }
                            }
                        }
                    }
                }

                // Auto-polling ligero en primer plano (cada 60 s con ETag/304) para ver cambios Web en vivo
                LaunchedEffect(activeSession?.token, isOnline) {
                    val session = activeSession ?: return@LaunchedEffect
                    if (!isOnline || session.isExpired() || session.token.startsWith("OFFLINE_BEARER")) return@LaunchedEffect
                    while (isActive) {
                        delay(60_000L)
                        if (networkMonitor.isCurrentlyOnline() && !farmRepository.isSyncing.value) {
                            try {
                                farmRepository.refreshCatalog()
                            } catch (_: Exception) {}
                        }
                    }
                }

                // Observar métricas dinámicas reactivas desde Room SQLite
                val pendingCount by farmRepository.pendingSyncCount.collectAsState(initial = 0)
                val failedItems by farmRepository.failedSyncItems.collectAsState(initial = emptyList())
                val syncQueueItems by farmRepository.allSyncQueueItems.collectAsState(initial = emptyList())
                val partosHoy by farmRepository.partosHoyFlow.collectAsState(initial = 0)
                val lechonesHoy by farmRepository.lechonesHoyFlow.collectAsState(initial = 0)
                val alimentoKgHoy by farmRepository.alimentoKgHoyFlow.collectAsState(initial = 0.0)
                val tratamientosHoy by farmRepository.tratamientosHoyFlow.collectAsState(initial = 0)
                val listaTratamientos by farmRepository.tratamientosFlow.collectAsState(initial = emptyList())
                val listaEventos by farmRepository.eventosFlow.collectAsState(initial = emptyList())
                val listaConsumos by farmRepository.consumosFlow.collectAsState(initial = emptyList())
                val registrosOperaciones by remember(activeRole) {
                    farmRepository.getOperacionesForRoleFlow(activeRole)
                }.collectAsState(initial = emptyList())
                val tareasPendientes by farmRepository.tareasPendientesCount.collectAsState(initial = 0)
                val listaTareas by farmRepository.tareasFlow.collectAsState(initial = emptyList())
                val listaBajas by farmRepository.bajasFlow.collectAsState(initial = emptyList())
                val listaAsistencias by farmRepository.asistenciasFlow.collectAsState(initial = emptyList())
                val listaNotificaciones by remember(activeRole) {
                    farmRepository.getNotificacionesForRoleFlow(activeRole)
                }.collectAsState(initial = emptyList())
                val notificacionesNoLeidas = remember(listaNotificaciones) { listaNotificaciones.count { !it.leida } }
                val cerdosDb by farmRepository.cerdosFlow.collectAsState(initial = emptyList())
                var onboardingDismissed by remember(activeRole) {
                    mutableStateOf(farmRepository.sessionManager.isOnboardingDismissed(activeRole))
                }

                // Flujos de catálogos maestros y preferencias de UI personalizables por rol
                val galponesCat by farmRepository.galponesCatFlow.collectAsState(initial = emptyList())
                val jaulasCat by farmRepository.jaulasCatFlow.collectAsState(initial = emptyList())
                val insumosCat by farmRepository.insumosCatFlow.collectAsState(initial = emptyList())
                val laboresCat by farmRepository.laboresCatFlow.collectAsState(initial = emptyList())
                val horariosCat by farmRepository.horariosCatFlow.collectAsState(initial = emptyList())
                val operariosCat by farmRepository.operariosCatFlow.collectAsState(initial = emptyList())
                val clinicosCat by farmRepository.clinicosCatFlow.collectAsState(initial = emptyList())
                val uiPrefsFlow = remember(activeProfile.id, activeRole) {
                    farmRepository.getUiPreferencesFlow(activeProfile.id, activeRole)
                }
                val uiPrefs by uiPrefsFlow.collectAsState(
                    initial = WorkspaceUiPreferences.defaultFor(activeRole)
                )

                // Interceptar botón atrás de hardware/gestos
                BackHandler(enabled = currentScreen != Screen.Dashboard && currentScreen != Screen.Login) {
                    currentScreen = Screen.Dashboard
                    selectedTabIndex = 0
                }

                val syncAndNotify: suspend (String) -> Unit = { accion ->
                    if (!networkMonitor.isCurrentlyOnline()) {
                        SyncManager.enqueueReconnectSync(context)
                        snackbarHostState.showSnackbar("$accion • Guardado sin internet (se actualizará al reconectar)")
                    } else {
                        when (val res = farmRepository.syncAll()) {
                            is FarmRepository.SyncAllResult.Synced -> {
                                val msg = when {
                                    res.rejectedCount > 0 -> "$accion • ${res.savedCount} subidos, ${res.rejectedCount} rechazados"
                                    res.savedCount > 0 -> "$accion • ¡Listo! Enviado (${res.savedCount} confirmados)"
                                    else -> "$accion • Datos al día"
                                }
                                snackbarHostState.showSnackbar(msg)
                            }
                            is FarmRepository.SyncAllResult.AuthRequired -> {
                                SyncManager.enqueueReconnectSync(context)
                                snackbarHostState.showSnackbar("$accion • Guardado en el celular (${res.message})")
                            }
                            is FarmRepository.SyncAllResult.OfflineOrFailed -> {
                                SyncManager.enqueueReconnectSync(context)
                                snackbarHostState.showSnackbar("$accion • Guardado en el celular (se enviará al reconectar)")
                            }
                        }
                    }
                }

                val toggleTaskWithUndo: (String, Boolean, String) -> Unit = { id, completed, obs ->
                    coroutineScope.launch {
                        farmRepository.toggleTask(id, completed, obs)
                        if (!networkMonitor.isCurrentlyOnline()) {
                            SyncManager.enqueueReconnectSync(context)
                        } else {
                            try { farmRepository.syncAll() } catch (_: Exception) {}
                        }
                        val msg = if (completed) "Tarea completada" else "Tarea marcada como pendiente"
                        val res = snackbarHostState.showSnackbar(
                            message = msg,
                            actionLabel = "Deshacer",
                            duration = SnackbarDuration.Short
                        )
                        if (res == SnackbarResult.ActionPerformed) {
                            farmRepository.toggleTask(id, !completed, obs)
                            syncAndNotify("Acción deshecha")
                        }
                    }
                }

                Scaffold(
                    modifier = Modifier.fillMaxSize(),
                    containerColor = FieldBackground,
                    snackbarHost = { SnackbarHost(snackbarHostState) },
                    bottomBar = {
                        val currentTabId = when (currentScreen) {
                            Screen.Dashboard -> "inicio"
                            Screen.AdminFinanzas -> "finanzas"
                            Screen.FeedSupply, Screen.FeedList -> "alimento"
                            Screen.Treatment, Screen.Health -> "sanidad"
                            Screen.ReproductiveEvent -> "partos"
                            Screen.FieldOperations -> if (activeRole == UserRole.ADMINISTRADOR) "gastos" else "labores"
                            Screen.TasksSchedule -> "tareas"
                            Screen.Animals -> "animales"
                            Screen.Mortality -> "bajas"
                            Screen.CatalogInventory -> "inventario"
                            Screen.Asistencia -> "asistencia"
                            else -> "inicio"
                        }

                        AnimatedVisibility(
                            visible = currentScreen !is Screen.Login,
                            enter = slideInVertically(initialOffsetY = { it }) + fadeIn(),
                            exit = slideOutVertically(targetOffsetY = { it }) + fadeOut()
                        ) {
                            FieldBottomNavBar(
                                selectedTabId = currentTabId,
                                activeRole = activeRole,
                                customTabIds = uiPrefs.navInferior,
                                onTabSelectedById = { tabId ->
                                    currentScreen = when (tabId) {
                                        "inicio" -> Screen.Dashboard
                                        "finanzas" -> if (activeRole == UserRole.ADMINISTRADOR) Screen.AdminFinanzas else Screen.Dashboard
                                        "alimento" -> Screen.FeedSupply
                                        "sanidad" -> Screen.Treatment
                                        "partos" -> Screen.ReproductiveEvent
                                        "labores", "gastos" -> Screen.FieldOperations
                                        "tareas" -> Screen.TasksSchedule
                                        "animales" -> Screen.Animals
                                        "bajas" -> Screen.Mortality
                                        "inventario" -> Screen.CatalogInventory
                                        "asistencia" -> Screen.Asistencia
                                        else -> Screen.Dashboard
                                    }
                                }
                            )
                        }
                    }
                ) { innerPadding ->
                    Box(
                        modifier = Modifier
                            .fillMaxSize()
                            .padding(bottom = if (currentScreen is Screen.Login) 0.dp else innerPadding.calculateBottomPadding())
                    ) {
                        AnimatedContent(
                            targetState = currentScreen,
                            transitionSpec = {
                                if (targetState is Screen.Login || initialState is Screen.Login) {
                                    fadeIn(animationSpec = tween(300)) togetherWith fadeOut(animationSpec = tween(300))
                                } else if (targetState is Screen.Dashboard) {
                                    (slideInHorizontally(initialOffsetX = { -it / 3 }, animationSpec = tween(320)) + fadeIn(animationSpec = tween(280))) togetherWith
                                            (slideOutHorizontally(targetOffsetX = { it }, animationSpec = tween(320)) + fadeOut(animationSpec = tween(250)))
                                } else if (initialState is Screen.Dashboard) {
                                    (slideInHorizontally(initialOffsetX = { it }, animationSpec = tween(320)) + fadeIn(animationSpec = tween(280))) togetherWith
                                            (slideOutHorizontally(targetOffsetX = { -it / 3 }, animationSpec = tween(320)) + fadeOut(animationSpec = tween(250)))
                                } else {
                                    fadeIn(animationSpec = tween(220)) togetherWith fadeOut(animationSpec = tween(200))
                                }
                            },
                            label = "screenTransition"
                        ) { screen ->
                            when (screen) {
                            is Screen.Login -> {
                                LoginScreen(
                                    onLoginSuccess = { role, profile ->
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                        coroutineScope.launch {
                                            snackbarHostState.showSnackbar("Bienvenido(a), ${profile.nombre} (${role.titulo})")
                                        }
                                    }
                                )
                            }
                            is Screen.Dashboard -> {
                                DashboardScreen(
                                    pendingSyncCount = pendingCount,
                                    failedSyncCount = failedItems.size,
                                    isOnline = isOnline,
                                    isSyncing = isSyncing,
                                    lastSyncAtMillis = lastSyncAtMillis,
                                    partosHoy = partosHoy,
                                    lechonesHoy = lechonesHoy,
                                    alimentoKgHoy = alimentoKgHoy,
                                    tratamientosHoy = tratamientosHoy,
                                    tareasPendientesCount = tareasPendientes,
                                    notificacionesNoLeidasCount = notificacionesNoLeidas,
                                    notificaciones = listaNotificaciones,
                                    tareas = listaTareas,
                                    cerdosFromDb = cerdosDb,
                                    operacionesGastos = registrosOperaciones,
                                    tratamientosHoyList = listaTratamientos,
                                    eventosHoyList = listaEventos,
                                    consumosHoyList = listaConsumos,
                                    bajasHoyList = listaBajas,
                                    galponesCatalog = galponesCat,
                                    horariosCatalog = horariosCat,
                                    insumosCatalog = insumosCat,
                                    activeRole = activeRole,
                                    activeProfile = activeProfile,
                                    uiPrefs = uiPrefs,
                                    largeTextEnabled = largeTextEnabled,
                                    onLargeTextChanged = { farmRepository.sessionManager.setLargeText(it) },
                                    onboardingDismissed = onboardingDismissed,
                                    onDismissOnboarding = {
                                        farmRepository.sessionManager.dismissOnboarding(activeRole)
                                        onboardingDismissed = true
                                    },
                                    onSaveUiPreferences = { prefs ->
                                        coroutineScope.launch {
                                            farmRepository.updateUiPreferences(activeProfile.id, activeRole, prefs)
                                            snackbarHostState.showSnackbar("Interfaz personalizada guardada")
                                        }
                                    },
                                    onResetUiPreferences = {
                                        coroutineScope.launch {
                                            farmRepository.updateUiPreferences(
                                                activeProfile.id,
                                                activeRole,
                                                WorkspaceUiPreferences.defaultFor(activeRole)
                                            )
                                            snackbarHostState.showSnackbar("Interfaz restaurada a valores del rol ${activeRole.titulo}")
                                        }
                                    },
                                    onRoleChanged = { /* El rol lo define el token del servidor */ },
                                    onNavigateToTreatment = { currentScreen = Screen.Treatment },
                                    onNavigateToReproductiveEvent = { currentScreen = Screen.ReproductiveEvent },
                                    onNavigateToFeedSupply = { currentScreen = Screen.FeedSupply },
                                    onNavigateToFieldOperations = { currentScreen = Screen.FieldOperations },
                                    onNavigateToAnimals = {
                                        selectedTabIndex = 1
                                        currentScreen = Screen.Animals
                                    },
                                    onNavigateToTasksSchedule = { currentScreen = Screen.TasksSchedule },
                                    onNavigateToMortality = { currentScreen = Screen.Mortality },
                                    onNavigateToInventory = { currentScreen = Screen.CatalogInventory },
                                    onNavigateToAdminFinanzas = {
                                        if (activeRole == UserRole.ADMINISTRADOR) {
                                            currentScreen = Screen.AdminFinanzas
                                        }
                                    },
                                    onNavigateToAsistencia = { currentScreen = Screen.Asistencia },
                                    onToggleTask = toggleTaskWithUndo,
                                    onMarcarNotificacionLeida = { notifId ->
                                        coroutineScope.launch {
                                            farmRepository.marcarNotificacionLeida(notifId)
                                        }
                                    },
                                    onSyncNow = {
                                        coroutineScope.launch {
                                            if (!networkMonitor.isCurrentlyOnline()) {
                                                SyncManager.enqueueReconnectSync(context)
                                                snackbarHostState.showSnackbar("Sin internet: tus registros están guardados en el celular y se enviarán al reconectar")
                                            } else {
                                                snackbarHostState.showSnackbar("Actualizando datos de la granja...")
                                                when (val res = farmRepository.syncAll()) {
                                                    is FarmRepository.SyncAllResult.Synced -> {
                                                        snackbarHostState.showSnackbar(res.message)
                                                    }
                                                    is FarmRepository.SyncAllResult.AuthRequired -> {
                                                        snackbarHostState.showSnackbar(res.message)
                                                    }
                                                    is FarmRepository.SyncAllResult.OfflineOrFailed -> {
                                                        SyncManager.enqueueReconnectSync(context)
                                                        snackbarHostState.showSnackbar("Sin respuesta del servidor: ${res.message}. Se reintentará al estabilizar red.")
                                                    }
                                                }
                                            }
                                        }
                                    },
                                    onRetryFailed = {
                                        coroutineScope.launch {
                                            farmRepository.retryFailedSync()
                                            syncAndNotify("Reintento de cola")
                                        }
                                    },
                                    onDiscardFailed = {
                                        coroutineScope.launch {
                                            farmRepository.discardFailedSync()
                                            snackbarHostState.showSnackbar("Registros con error limpiados de los pendientes")
                                        }
                                    },
                                    syncQueueItems = syncQueueItems,
                                    onRetrySyncItem = { id ->
                                        coroutineScope.launch {
                                            farmRepository.retrySyncItem(id)
                                            syncAndNotify("Reintento de envío")
                                        }
                                    },
                                    onDeleteSyncItem = { id ->
                                        coroutineScope.launch {
                                            farmRepository.deleteSyncItem(id)
                                            snackbarHostState.showSnackbar("Pendiente eliminado del celular")
                                        }
                                    },
                                    onLogout = {
                                        farmRepository.sessionManager.clear()
                                        currentScreen = Screen.Login
                                        coroutineScope.launch {
                                            try {
                                                farmRepository.clearRoleScopedCache()
                                            } catch (_: Exception) {}
                                            snackbarHostState.showSnackbar("Turno finalizado y sesión cerrada")
                                        }
                                    }
                                )
                            }
                            is Screen.Treatment -> {
                                TreatmentScreen(
                                    activeProfile = activeProfile,
                                    insumosCatalog = insumosCat,
                                    clinicosCatalog = clinicosCat,
                                    galponesCatalog = galponesCat,
                                    jaulasCatalog = jaulasCat,
                                    cerdosFromDb = cerdosDb,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    onBackClick = { currentScreen = Screen.Dashboard },
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveTreatment(record)
                                            currentScreen = Screen.Dashboard
                                            syncAndNotify("Tratamiento de ${record.crotal}")
                                        }
                                    }
                                )
                            }
                            is Screen.ReproductiveEvent -> {
                                ReproductiveEventScreen(
                                    activeProfile = activeProfile,
                                    clinicosCatalog = clinicosCat,
                                    horariosCatalog = horariosCat,
                                    jaulasCatalog = jaulasCat,
                                    cerdosFromDb = cerdosDb,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    onBackClick = { currentScreen = Screen.Dashboard },
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveReproductiveEvent(record)
                                            currentScreen = Screen.Dashboard
                                            syncAndNotify("${record.tipoEvento.label} • Cerda ${record.crotalCerda}")
                                        }
                                    }
                                )
                            }
                            is Screen.FeedSupply -> {
                                FeedSupplyScreen(
                                    activeProfile = activeProfile,
                                    galponesCatalog = galponesCat,
                                    insumosCatalog = insumosCat,
                                    horariosCatalog = horariosCat,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    onBackClick = { currentScreen = Screen.Dashboard },
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveFeedSupply(record)
                                            currentScreen = Screen.Dashboard
                                            syncAndNotify("Ración dispensada (${record.cantidadKg} Kg)")
                                        }
                                    },
                                    onSaveRecargaSilo = { recarga ->
                                        coroutineScope.launch {
                                            farmRepository.saveRecargaSilo(recarga)
                                            syncAndNotify("Recarga Silo ${recarga.siloCodigo} (${recarga.cantidadKg} kg)")
                                        }
                                    }
                                )
                            }
                            is Screen.Animals -> {
                                PigManagementScreen(
                                    activeProfile = activeProfile,
                                    cerdosFromDb = cerdosDb,
                                    galponesCatalog = galponesCat,
                                    jaulasCatalog = jaulasCat,
                                    clinicosCatalog = clinicosCat,
                                    uiPrefs = uiPrefs,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onNavigateToFeedSupply = { currentScreen = Screen.FeedSupply },
                                    onNavigateToTreatment = { currentScreen = Screen.Treatment },
                                    onNavigateToFieldOperations = { currentScreen = Screen.FieldOperations },
                                    onSaveCerdo = { entity, pesoKg, origen, proveedor, costo, moneda ->
                                        coroutineScope.launch {
                                            farmRepository.saveCerdo(
                                                cerdo = entity,
                                                pesoKg = pesoKg,
                                                origenIngreso = origen,
                                                proveedorCompra = proveedor,
                                                costoCompra = costo,
                                                monedaCosto = moneda
                                            )
                                            syncAndNotify("Cerdo ${entity.codigoCrotal} registrado")
                                        }
                                    },
                                    onSaveIngresoLoteJaula = { payload, localCerdos ->
                                        coroutineScope.launch {
                                            farmRepository.saveIngresoLoteJaula(payload, localCerdos)
                                            val desc = if (payload.modo == "ASIGNAR_LOTE_EXISTENTE") {
                                                "Lote ${payload.loteCodigo ?: ""} asignado a ${payload.jaulaCodigo}"
                                            } else {
                                                "${payload.cantidad} cerdos registrados en ${payload.jaulaCodigo}"
                                            }
                                            syncAndNotify(desc)
                                        }
                                    },
                                    onSaveTrasladoJaula = { payload, cerdoLocalId, galponDestNom ->
                                        coroutineScope.launch {
                                            farmRepository.saveTrasladoJaula(payload, cerdoLocalId, galponDestNom)
                                            syncAndNotify("Traslado hacia ${payload.jaulaDestinoCodigo}")
                                        }
                                    },
                                    onSavePesaje = { pesaje ->
                                        coroutineScope.launch {
                                            farmRepository.savePesaje(pesaje)
                                            syncAndNotify("Pesaje ${pesaje.crotal ?: pesaje.loteCodigo ?: ""} (${pesaje.pesoTotalKg} kg)")
                                        }
                                    }
                                )
                            }
                            is Screen.Health -> {
                                TreatmentScreen(
                                    activeProfile = activeProfile,
                                    insumosCatalog = insumosCat,
                                    clinicosCatalog = clinicosCat,
                                    galponesCatalog = galponesCat,
                                    jaulasCatalog = jaulasCat,
                                    cerdosFromDb = cerdosDb,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveTreatment(record)
                                            currentScreen = Screen.Dashboard
                                            selectedTabIndex = 0
                                            syncAndNotify("Tratamiento ${record.medicamento}")
                                        }
                                    }
                                )
                            }
                            is Screen.FeedList -> {
                                FeedSupplyScreen(
                                    activeProfile = activeProfile,
                                    galponesCatalog = galponesCat,
                                    insumosCatalog = insumosCat,
                                    horariosCatalog = horariosCat,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveFeedSupply(record)
                                            currentScreen = Screen.Dashboard
                                            selectedTabIndex = 0
                                            syncAndNotify("Ración dispensada (${record.cantidadKg} Kg)")
                                        }
                                    },
                                    onSaveRecargaSilo = { recarga ->
                                        coroutineScope.launch {
                                            farmRepository.saveRecargaSilo(recarga)
                                            syncAndNotify("Recarga Silo ${recarga.siloCodigo} (${recarga.cantidadKg} kg)")
                                        }
                                    }
                                )
                            }
                            is Screen.FieldOperations -> {
                                FieldOperationsScreen(
                                    activeProfile = activeProfile,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    registrosGuardados = registrosOperaciones,
                                    galponesCatalog = galponesCat,
                                    laboresCatalog = laboresCat,
                                    horariosCatalog = horariosCat,
                                    operariosCatalog = operariosCat,
                                    insumosCatalog = insumosCat,
                                    uiPrefs = uiPrefs,
                                    onSaveRecord = { record ->
                                        coroutineScope.launch {
                                            farmRepository.saveOperacionGasto(record)
                                            syncAndNotify("${record.categoria} • ${record.concepto.take(28)}")
                                        }
                                    },
                                    onSaveVentaCampo = { venta ->
                                        coroutineScope.launch {
                                            farmRepository.saveVentaCampo(venta)
                                            syncAndNotify("Venta ${venta.loteCodigo} (${venta.cabezasVendidas} cab.)")
                                        }
                                    },
                                    onEditRecord = { updated ->
                                        coroutineScope.launch {
                                            val ok = farmRepository.updateOperacionGasto(updated, activeRole == UserRole.ADMINISTRADOR)
                                            if (ok) {
                                                syncAndNotify("Labor/registro actualizado: ${updated.concepto.take(26)}")
                                            } else {
                                                snackbarHostState.showSnackbar("Solo el Administrador puede editar labores o registros.")
                                            }
                                        }
                                    }
                                )
                            }
                            is Screen.TasksSchedule -> {
                                TasksScheduleScreen(
                                    activeProfile = activeProfile,
                                    tareas = listaTareas,
                                    galponesCatalog = galponesCat,
                                    laboresCatalog = laboresCat,
                                    horariosCatalog = horariosCat,
                                    operariosCatalog = operariosCat,
                                    uiPrefs = uiPrefs,
                                    isSyncing = isSyncing,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onRefreshCatalog = {
                                        coroutineScope.launch {
                                            when (val res = farmRepository.syncAll()) {
                                                is FarmRepository.SyncAllResult.Synced -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.AuthRequired -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.OfflineOrFailed -> snackbarHostState.showSnackbar(res.message)
                                            }
                                        }
                                    },
                                    onToggleRutina = { rutId, activa ->
                                        coroutineScope.launch {
                                            farmRepository.toggleRutinaRecurrente(rutId, activa)
                                            syncAndNotify(if (activa) "Rutina reactivada" else "Rutina pausada")
                                        }
                                    },
                                    onToggleTask = toggleTaskWithUndo,
                                    onSaveNewTask = { nuevaTarea ->
                                        coroutineScope.launch {
                                            farmRepository.scheduleTask(nuevaTarea)
                                            val label = if (nuevaTarea.esRecurrente) "Rutina '${nuevaTarea.titulo}'" else "Tarea '${nuevaTarea.titulo}'"
                                            syncAndNotify("$label programada")
                                        }
                                    }
                                )
                            }
                            is Screen.CatalogInventory -> {
                                CatalogInventoryScreen(
                                    activeProfile = activeProfile,
                                    insumosCatalog = insumosCat,
                                    laboresCatalog = laboresCat,
                                    horariosCatalog = horariosCat,
                                    clinicosCatalog = clinicosCat,
                                    uiPrefs = uiPrefs,
                                    isSyncing = isSyncing,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onRefreshCatalog = {
                                        coroutineScope.launch {
                                            when (val res = farmRepository.syncAll()) {
                                                is FarmRepository.SyncAllResult.Synced -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.AuthRequired -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.OfflineOrFailed -> snackbarHostState.showSnackbar(res.message)
                                            }
                                        }
                                    },
                                    onNavigateToFeedSupply = { currentScreen = Screen.FeedSupply },
                                    onNavigateToTreatment = { currentScreen = Screen.Treatment }
                                )
                            }
                            is Screen.Mortality -> {
                                MortalityScreen(
                                    activeProfile = activeProfile,
                                    historialBajas = listaBajas,
                                    clinicosCatalog = clinicosCat,
                                    galponesCatalog = galponesCat,
                                    cerdosFromDb = cerdosDb,
                                    uiPrefs = uiPrefs,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onSaveBaja = { baja ->
                                        coroutineScope.launch {
                                            farmRepository.saveBajaMortalidad(baja)
                                            currentScreen = Screen.Dashboard
                                            selectedTabIndex = 0
                                            syncAndNotify("Baja del cerdo #${baja.crotal}")
                                        }
                                    }
                                )
                            }
                            is Screen.AdminFinanzas -> {
                                AdminFinanzasScreen(
                                    activeProfile = activeProfile,
                                    operacionesGastos = registrosOperaciones,
                                    uiPrefs = uiPrefs,
                                    isSyncing = isSyncing,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onRefreshCatalog = {
                                        coroutineScope.launch {
                                            when (val res = farmRepository.syncAll()) {
                                                is FarmRepository.SyncAllResult.Synced -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.AuthRequired -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.OfflineOrFailed -> snackbarHostState.showSnackbar(res.message)
                                            }
                                        }
                                    },
                                    onNavigateToFieldOperations = { currentScreen = Screen.FieldOperations },
                                    onNavigateToInventory = { currentScreen = Screen.CatalogInventory }
                                )
                            }
                            is Screen.Asistencia -> {
                                AsistenciaScreen(
                                    activeProfile = activeProfile,
                                    misAsistencias = listaAsistencias,
                                    galponesCatalog = galponesCat,
                                    uiPrefs = uiPrefs,
                                    isOnline = isOnline,
                                    isSyncing = isSyncing,
                                    onBackClick = {
                                        currentScreen = Screen.Dashboard
                                        selectedTabIndex = 0
                                    },
                                    onRefreshCatalog = {
                                        coroutineScope.launch {
                                            when (val res = farmRepository.syncAll()) {
                                                is FarmRepository.SyncAllResult.Synced -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.AuthRequired -> snackbarHostState.showSnackbar(res.message)
                                                is FarmRepository.SyncAllResult.OfflineOrFailed -> snackbarHostState.showSnackbar(res.message)
                                            }
                                        }
                                    },
                                    onSaveAsistencia = { asistencia ->
                                        coroutineScope.launch {
                                            farmRepository.saveAsistencia(asistencia)
                                            val tipoNom = when (asistencia.tipoRegistro.uppercase()) {
                                                "SALIDA" -> "Salida"
                                                "REPORTE_CAMPO" -> "Reporte en galpón"
                                                else -> "Entrada"
                                            }
                                            syncAndNotify("Asistencia ($tipoNom)")
                                        }
                                    }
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