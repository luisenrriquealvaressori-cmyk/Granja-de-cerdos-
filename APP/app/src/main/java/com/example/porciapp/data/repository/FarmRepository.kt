package com.example.porciapp.data.repository

import android.content.Context
import com.example.porciapp.data.auth.SessionManager
import com.example.porciapp.data.local.database.PorciDatabase
import com.example.porciapp.data.local.entities.*
import com.example.porciapp.data.model.FeedSupplyRecord
import com.example.porciapp.data.model.MedicalTreatmentRecord
import com.example.porciapp.data.model.ReproductiveEventRecord
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.net.ApiClient
import com.example.porciapp.data.net.ApiResult
import com.google.gson.Gson
import com.google.gson.JsonObject
import com.google.gson.JsonParser
import com.google.gson.reflect.TypeToken
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.Calendar
import java.util.UUID

class FarmRepository(private val context: Context) {

    private val db = PorciDatabase.getDatabase(context)
    private val cerdoDao = db.cerdoDao()
    private val tratamientoDao = db.tratamientoDao()
    private val eventoReproductivoDao = db.eventoReproductivoDao()
    private val consumoAlimentoDao = db.consumoAlimentoDao()
    private val tareaDao = db.tareaDao()
    private val syncQueueDao = db.syncQueueDao()
    private val operacionGastoDao = db.operacionGastoDao()
    private val bajaMortalidadDao = db.bajaMortalidadDao()
    private val notificacionDao = db.notificacionDao()
    private val masterCatalogDao = db.masterCatalogDao()
    private val asistenciaDao = db.asistenciaDao()
    private val gson = Gson()
    private val listStringType = object : TypeToken<List<String>>() {}.type

    val sessionManager: SessionManager = SessionManager.get(context)
    val apiClient: ApiClient = ApiClient(sessionManager)
    val catalogStore: CatalogStore = CatalogStore.get(context)
    val isSyncing: StateFlow<Boolean> = isSyncingFlow
    val lastSyncAtMillis: StateFlow<Long> = catalogStore.lastSyncAtMillis

    // Timestamp de inicio del día local (00:00:00) para métricas precisas
    private fun getStartOfDayMillis(): Long {
        val cal = Calendar.getInstance()
        cal.set(Calendar.HOUR_OF_DAY, 0)
        cal.set(Calendar.MINUTE, 0)
        cal.set(Calendar.SECOND, 0)
        cal.set(Calendar.MILLISECOND, 0)
        return cal.timeInMillis
    }

    private fun parseServerDateToLocalMidnight(raw: String?): Long {
        val clean = raw?.trim().orEmpty().take(10)
        if (clean.length == 10) {
            try {
                val parts = clean.split("-")
                if (parts.size == 3) {
                    val cal = Calendar.getInstance()
                    cal.set(Calendar.YEAR, parts[0].toInt())
                    cal.set(Calendar.MONTH, parts[1].toInt() - 1)
                    cal.set(Calendar.DAY_OF_MONTH, parts[2].toInt())
                    cal.set(Calendar.HOUR_OF_DAY, 0)
                    cal.set(Calendar.MINUTE, 0)
                    cal.set(Calendar.SECOND, 0)
                    cal.set(Calendar.MILLISECOND, 0)
                    return cal.timeInMillis
                }
            } catch (_: Exception) {}
        }
        return getStartOfDayMillis()
    }

    // Flujos observables para la UI
    val pendingSyncCount: Flow<Int> = syncQueueDao.getPendingCountFlow()
    val failedSyncItems: Flow<List<SyncQueueEntity>> = syncQueueDao.getFailedFlow()
    val allSyncQueueItems: Flow<List<SyncQueueEntity>> = syncQueueDao.getAllFlow()
    val tareasFlow: Flow<List<TareaEntity>> = tareaDao.getAllFlow()
    val cerdosFlow: Flow<List<CerdoEntity>> = cerdoDao.getAllFlow()
    val tratamientosFlow: Flow<List<TratamientoEntity>> = tratamientoDao.getAllFlow()
    val eventosFlow: Flow<List<EventoReproductivoEntity>> = eventoReproductivoDao.getAllFlow()
    val consumosFlow: Flow<List<ConsumoAlimentoEntity>> = consumoAlimentoDao.getAllFlow()
    val operacionesGastosFlow: Flow<List<OperacionGastoEntity>> = operacionGastoDao.getAllFlow()
    val bajasFlow: Flow<List<BajaMortalidadEntity>> = bajaMortalidadDao.getAllFlow()
    val asistenciasFlow: Flow<List<AsistenciaEntity>> = asistenciaDao.getAllFlow()
    val notificacionesFlow: Flow<List<NotificacionEntity>> = notificacionDao.getAllFlow()
    val notificacionesNoLeidasCount: Flow<Int> = notificacionDao.countNoLeidasFlow()
    val tareasPendientesCount: Flow<Int> = tareaDao.countPendientesFlow()

    /** Flujo de labores y gastos filtrados según permisos del rol activo. */
    fun getOperacionesForRoleFlow(role: UserRole): Flow<List<OperacionGastoEntity>> =
        if (role == UserRole.ADMINISTRADOR) {
            operacionesGastosFlow
        } else {
            operacionesGastosFlow.map { list ->
                list.filter { it.tipoRegistro.equals("LABOR_CAMPO", ignoreCase = true) }
                    .map { it.copy(montoCordobas = 0.0, montoDolares = 0.0) }
            }.distinctUntilChanged()
        }

    /** Flujo de notificaciones filtradas por rol para evitar exposición cruzada en Room offline. */
    fun getNotificacionesForRoleFlow(role: UserRole): Flow<List<NotificacionEntity>> =
        when (role) {
            UserRole.ADMINISTRADOR -> notificacionesFlow
            UserRole.VETERINARIO -> notificacionesFlow.map { list ->
                list.filterNot { it.tipo.equals("desviacion_financiera", ignoreCase = true) }
            }.distinctUntilChanged()
            UserRole.OPERARIO -> notificacionesFlow.map { list ->
                val restringidos = setOf(
                    "desviacion_financiera",
                    "protocolo_sanitario",
                    "mortalidad_anormal",
                    "reproduccion"
                )
                list.filterNot { it.tipo.lowercase() in restringidos }
            }.distinctUntilChanged()
        }

    /** Purga cachés de solo lectura dependientes del rol manteniendo registros pendientes (sincronizado = 0) en Outbox. */
    suspend fun clearRoleScopedCache() {
        catalogStore.clear()
        masterCatalogDao.clearAllCatalogs()
        notificacionDao.deleteAll()
        tareaDao.deleteSynced()
        cerdoDao.deleteSynced()
        operacionGastoDao.deleteSynced()
        asistenciaDao.deleteSynced()
    }

    /** Limpia cachés locales únicamente cuando cambia el usuario o rol respecto al último caché almacenado. */
    suspend fun clearRoleScopedCacheIfUserChanged(userId: String, role: UserRole) {
        val currentKey = userPrefKey(userId, role)
        val cachedKey = catalogStore.cachedUserKey()
        if (cachedKey.isNotBlank() && cachedKey != currentKey) {
            clearRoleScopedCache()
        }
        catalogStore.setCachedUserKey(currentKey)
    }

    // Flujos de catálogos maestros desde SQLite
    val galponesCatFlow: Flow<List<CatGalponEntity>> = masterCatalogDao.getGalponesFlow()
    val jaulasCatFlow: Flow<List<CatJaulaEntity>> = masterCatalogDao.getJaulasFlow()
    val insumosCatFlow: Flow<List<CatInsumoEntity>> = masterCatalogDao.getInsumosFlow()
    val laboresCatFlow: Flow<List<CatLaborEntity>> = masterCatalogDao.getLaboresFlow()
    val horariosCatFlow: Flow<List<CatHorarioEntity>> = masterCatalogDao.getHorariosFlow()
    val operariosCatFlow: Flow<List<CatOperarioEntity>> = masterCatalogDao.getOperariosFlow()
    val clinicosCatFlow: Flow<List<CatClinicoEntity>> = masterCatalogDao.getClinicosFlow()

    private fun userPrefKey(userId: String, role: UserRole): String =
        "${userId.ifBlank { role.name }}::${role.name}"

    fun getUiPreferencesFlow(userId: String, role: UserRole): Flow<WorkspaceUiPreferences> =
        masterCatalogDao.getPreferenciaFlow(userPrefKey(userId, role))
            .map { entity ->
                if (entity == null) WorkspaceUiPreferences.defaultFor(role)
                else WorkspaceUiPreferences(
                    rolBase = role,
                    modulosVisibles = parseJsonList(entity.modulosVisiblesJson),
                    accionesRapidas = parseJsonList(entity.accionesRapidasJson),
                    navInferior = parseJsonList(entity.navInferiorJson),
                    galponPredeterminado = entity.galponPredeterminado,
                    turnoPredeterminado = entity.turnoPredeterminado,
                    monedaPreferida = entity.monedaPreferida,
                    modoCompacto = entity.modoCompacto,
                    updatedAtMs = entity.updatedAtMs
                ).sanitizedFor(role)
            }
            .distinctUntilChanged()

    private fun parseJsonList(raw: String): List<String> = try {
        gson.fromJson<List<String>>(raw, listStringType).orEmpty()
    } catch (_: Exception) {
        emptyList()
    }

    suspend fun updateUiPreferences(userId: String, role: UserRole, prefs: WorkspaceUiPreferences) {
        val clean = prefs.sanitizedFor(role).copy(updatedAtMs = System.currentTimeMillis())
        masterCatalogDao.savePreferenciaUi(
            PreferenciaUiEntity(
                userKey = userPrefKey(userId, role),
                rolBase = role.titulo,
                modulosVisiblesJson = gson.toJson(clean.modulosVisibles),
                accionesRapidasJson = gson.toJson(clean.accionesRapidas),
                navInferiorJson = gson.toJson(clean.navInferior),
                galponPredeterminado = clean.galponPredeterminado,
                turnoPredeterminado = clean.turnoPredeterminado,
                monedaPreferida = clean.monedaPreferida,
                modoCompacto = clean.modoCompacto,
                updatedAtMs = clean.updatedAtMs
            )
        )
        val active = sessionManager.valid()
        if (active != null && !active.token.startsWith("OFFLINE_BEARER")) {
            try {
                val payload = JsonObject().apply {
                    addProperty("rolBase", role.titulo)
                    add("modulosVisibles", gson.toJsonTree(clean.modulosVisibles))
                    add("accionesRapidas", gson.toJsonTree(clean.accionesRapidas))
                    add("navInferior", gson.toJsonTree(clean.navInferior))
                    addProperty("galponPredeterminado", clean.galponPredeterminado)
                    addProperty("turnoPredeterminado", clean.turnoPredeterminado)
                    addProperty("monedaPreferida", clean.monedaPreferida)
                    addProperty("modoCompacto", clean.modoCompacto)
                    addProperty("updatedAtMs", clean.updatedAtMs)
                }
                apiClient.saveUiPreferences(payload)
            } catch (_: Exception) { /* Persiste en SQLite si offline */ }
        }
    }

    // Métricas reactivas dinámicas calculadas de Room para la jornada de hoy
    val partosHoyFlow: Flow<Int> = eventoReproductivoDao.countPartosDesdeFlow(getStartOfDayMillis())
    val lechonesHoyFlow: Flow<Int> = eventoReproductivoDao.sumLechonesVivosDesdeFlow(getStartOfDayMillis())
    val alimentoKgHoyFlow: Flow<Double> = consumoAlimentoDao.sumKgDesdeFlow(getStartOfDayMillis())
    val tratamientosHoyFlow: Flow<Int> = tratamientoDao.countDesdeFlow(getStartOfDayMillis())
    val bajasHoyCount: Flow<Int> = bajaMortalidadDao.countBajasDesdeFlow(getStartOfDayMillis())

    suspend fun getCerdoByCrotal(crotal: String): CerdoEntity? = cerdoDao.getByCrotal(crotal)

    suspend fun saveCerdo(
        cerdo: CerdoEntity,
        pesoKg: Double = 15.0,
        origenIngreso: String = "nacimiento_granja",
        proveedorCompra: String = "",
        costoCompra: Double = 0.0,
        monedaCosto: String = "NIO",
        numeroFactura: String = "",
        loteCodigo: String = "",
        registrarGastoFinanzas: Boolean = true
    ) {
        cerdoDao.insert(cerdo)
        if (cerdo.jaula.isNotBlank()) {
            masterCatalogDao.adjustJaulaOcupacion(cerdo.jaula, 1)
        }
        val payload = JsonObject().apply {
            addProperty("id", cerdo.id)
            addProperty("codigoCrotal", cerdo.codigoCrotal)
            addProperty("sexo", cerdo.sexo)
            addProperty("raza", cerdo.raza)
            addProperty("idGalpon", cerdo.idGalpon)
            addProperty("jaula", cerdo.jaula)
            addProperty("fechaNacimiento", cerdo.fechaNacimiento)
            addProperty("pesoKg", pesoKg)
            addProperty("origenIngreso", origenIngreso)
            addProperty("proveedorCompra", proveedorCompra)
            addProperty("costoCompra", costoCompra)
            addProperty("monedaCosto", monedaCosto)
            addProperty("numeroFactura", numeroFactura)
            addProperty("loteCodigo", loteCodigo)
            addProperty("registrarGastoFinanzas", registrarGastoFinanzas)
        }
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = cerdo.id,
            entityType = "CERDO",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(payload),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
    }

    suspend fun saveIngresoLoteJaula(payload: IngresoLoteJaulaPayload, localCerdos: List<CerdoEntity>) {
        if (localCerdos.isNotEmpty()) {
            cerdoDao.insertAll(localCerdos)
            if (payload.jaulaCodigo.isNotBlank()) {
                masterCatalogDao.adjustJaulaOcupacion(payload.jaulaCodigo, localCerdos.size)
            }
        } else if (payload.jaulaCodigo.isNotBlank() && payload.cantidad > 0) {
            masterCatalogDao.adjustJaulaOcupacion(payload.jaulaCodigo, payload.cantidad)
        }
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = payload.id,
            entityType = "INGRESO_LOTE_JAULA",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(payload),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
    }

    suspend fun toggleTask(id: String, completed: Boolean, observaciones: String = "") {
        val hora = if (completed) {
            val sdf = java.text.SimpleDateFormat("HH:mm", java.util.Locale.getDefault())
            sdf.format(java.util.Date())
        } else null
        tareaDao.updateCompletion(id, completed, hora, observaciones)
        val queueId = UUID.randomUUID().toString()

        val taskUpdate = mapOf(
            "id" to id,
            "completada" to completed,
            "estado" to if (completed) "completada" else "pendiente",
            "completadoPor" to (sessionManager.current()?.nombre ?: "Operario"),
            "observaciones" to observaciones,
            // Clave de idempotencia por acción: marcar/desmarcar la misma tarea dos veces no se pisa
            "syncId" to queueId
        )
        val queueItem = SyncQueueEntity(
            id = queueId,
            recordId = id,
            entityType = "TAREA_ESTADO",
            operation = SyncOperation.UPDATE,
            payloadJson = gson.toJson(taskUpdate),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
    }

    suspend fun scheduleTask(tarea: TareaEntity): String {
        tareaDao.insert(tarea)
        val cal = Calendar.getInstance().apply { timeInMillis = tarea.fechaProgramada }
        val isoDate = String.format(
            java.util.Locale.US,
            "%04d-%02d-%02d",
            cal.get(Calendar.YEAR),
            cal.get(Calendar.MONTH) + 1,
            cal.get(Calendar.DAY_OF_MONTH)
        )
        val payload = JsonObject().apply {
            addProperty("id", tarea.id)
            addProperty("titulo", tarea.titulo)
            addProperty("descripcion", tarea.descripcion)
            addProperty("prioridad", tarea.prioridad)
            addProperty("tipoActividad", tarea.tipoActividad)
            addProperty("galponEtapa", tarea.galponEtapa)
            if (!tarea.loteCodigo.isNullOrBlank()) addProperty("loteCodigo", tarea.loteCodigo)
            addProperty("completada", tarea.completada)
            addProperty("fechaProgramada", tarea.fechaProgramada)
            addProperty("fechaProgramadaIso", isoDate)
            addProperty("horaProgramada", tarea.horaProgramada)
            addProperty("asignadoA", tarea.asignadoA)
            if (tarea.asignadoARol.isNotBlank()) addProperty("asignadoARol", tarea.asignadoARol)
            addProperty("observaciones", tarea.observaciones)
            addProperty("esRecurrente", tarea.esRecurrente)
            addProperty("frecuencia", tarea.frecuencia)
            if (tarea.diasSemanaCsv.isNotBlank()) addProperty("diasSemanaCsv", tarea.diasSemanaCsv)
            addProperty("intervaloDias", tarea.intervaloDias.coerceAtLeast(1))
            addProperty("diaMes", cal.get(Calendar.DAY_OF_MONTH))
            if (tarea.fechaFinMs > 0L) addProperty("fechaFinMs", tarea.fechaFinMs)
        }
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = tarea.id,
            entityType = "TAREA",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(payload),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return tarea.id
    }

    suspend fun toggleRutinaRecurrente(rutinaId: String, activa: Boolean) {
        if (rutinaId.isBlank()) return
        catalogStore.updateRutinaActivaLocal(rutinaId, activa)
        val queueId = UUID.randomUUID().toString()
        val payload = JsonObject().apply {
            addProperty("id", rutinaId)
            addProperty("activa", activa)
            addProperty("syncId", queueId)
        }
        syncQueueDao.insert(
            SyncQueueEntity(
                id = queueId,
                recordId = rutinaId,
                entityType = "RUTINA_ESTADO",
                operation = SyncOperation.UPDATE,
                payloadJson = gson.toJson(payload),
                timestamp = System.currentTimeMillis(),
                status = SyncStatus.PENDING
            )
        )
    }

    suspend fun marcarNotificacionLeida(id: String) {
        notificacionDao.marcarLeida(id)
    }

    suspend fun getPendingCount(): Int = syncQueueDao.getPendingCount()

    suspend fun retryFailedSync() {
        syncQueueDao.retryFailed()
    }

    suspend fun discardFailedSync() {
        syncQueueDao.deleteFailed()
    }

    suspend fun retrySyncItem(id: String) {
        syncQueueDao.retryItem(id)
    }

    suspend fun deleteSyncItem(id: String) {
        syncQueueDao.deleteById(id)
    }

    suspend fun saveTrasladoJaula(
        payload: TrasladoJaulaPayload,
        cerdoLocalId: String? = null,
        galponDestinoNombre: String = ""
    ): String {
        val movedCount = payload.crotales.size.coerceAtLeast(1)
        if (!cerdoLocalId.isNullOrBlank()) {
            cerdoDao.updateJaula(cerdoLocalId, payload.jaulaDestinoCodigo, galponDestinoNombre)
        } else if (!payload.jaulaOrigenCodigo.isNullOrBlank()) {
            cerdoDao.moveAllFromJaula(payload.jaulaOrigenCodigo, payload.jaulaDestinoCodigo, galponDestinoNombre)
        }
        if (!payload.jaulaOrigenCodigo.isNullOrBlank()) {
            masterCatalogDao.adjustJaulaOcupacion(payload.jaulaOrigenCodigo, -movedCount)
        }
        masterCatalogDao.adjustJaulaOcupacion(payload.jaulaDestinoCodigo, movedCount)

        syncQueueDao.insert(
            SyncQueueEntity(
                id = UUID.randomUUID().toString(),
                recordId = payload.id,
                entityType = "TRASLADO_JAULA",
                operation = SyncOperation.UPDATE,
                payloadJson = gson.toJson(payload),
                timestamp = System.currentTimeMillis(),
                status = SyncStatus.PENDING
            )
        )
        return payload.id
    }

    suspend fun savePesaje(payload: PesajeMovilPayload): String {
        syncQueueDao.insert(
            SyncQueueEntity(
                id = UUID.randomUUID().toString(),
                recordId = payload.id,
                entityType = "PESAJE",
                operation = SyncOperation.CREATE,
                payloadJson = gson.toJson(payload),
                timestamp = System.currentTimeMillis(),
                status = SyncStatus.PENDING
            )
        )
        return payload.id
    }

    suspend fun saveRecargaSilo(payload: RecargaSiloPayload): String {
        syncQueueDao.insert(
            SyncQueueEntity(
                id = UUID.randomUUID().toString(),
                recordId = payload.id,
                entityType = "RECARGA_SILO",
                operation = SyncOperation.CREATE,
                payloadJson = gson.toJson(payload),
                timestamp = System.currentTimeMillis(),
                status = SyncStatus.PENDING
            )
        )
        return payload.id
    }

    suspend fun saveVentaCampo(payload: VentaCampoPayload): String {
        syncQueueDao.insert(
            SyncQueueEntity(
                id = UUID.randomUUID().toString(),
                recordId = payload.id,
                entityType = "VENTA_CAMPO",
                operation = SyncOperation.CREATE,
                payloadJson = gson.toJson(payload),
                timestamp = System.currentTimeMillis(),
                status = SyncStatus.PENDING
            )
        )
        return payload.id
    }

    // 1. Guardar Tratamiento Médico con Patrón Outbox y Auditoría Clínica Completa
    suspend fun saveTreatment(record: MedicalTreatmentRecord): String {
        val activeSession = sessionManager.current()
        val responsable = if (record.veterinarioResponsable.isNotBlank()) {
            record.veterinarioResponsable
        } else {
            activeSession?.nombre ?: record.operario
        }
        val matricula = if (record.matriculaVeterinario.isNotBlank()) {
            record.matriculaVeterinario
        } else {
            activeSession?.matricula ?: ""
        }

        val recordAudit = record.copy(
            veterinarioResponsable = responsable,
            matriculaVeterinario = matricula
        )

        val auditDetail = buildString {
            if (recordAudit.diagnostico.isNotBlank()) append("[${recordAudit.diagnostico}] ")
            append("Dosis: ${recordAudit.dosis} ${recordAudit.unidad} (Frasco: ${recordAudit.volumenFrascoInicial} -> ${recordAudit.volumenFrascoRestante} ml). ")
            if (recordAudit.insumosUtilizados.isNotEmpty()) {
                append("Insumos: ${recordAudit.insumosUtilizados.joinToString(", ")}. ")
            }
            append("Vía: ${recordAudit.viaAdministracion}. ")
            append("Responsable: $responsable")
            if (matricula.isNotBlank()) append(" ($matricula)")
            append(". Ubicación: ${recordAudit.galponJaula}.")
            if (recordAudit.costoTotalEstimadoUsd > 0) {
                append(" Costo est: $${String.format(java.util.Locale.US, "%.2f", recordAudit.costoTotalEstimadoUsd)} USD.")
            }
            if (recordAudit.observaciones.isNotBlank()) {
                append(" Nota: ${recordAudit.observaciones}")
            }
        }

        val entity = TratamientoEntity(
            id = recordAudit.id,
            idCerdo = recordAudit.crotal,
            crotal = recordAudit.crotal,
            medicamento = recordAudit.medicamento,
            dosis = recordAudit.dosis,
            unidadMedida = recordAudit.unidad,
            fechaAplicacion = System.currentTimeMillis(),
            fechaHoraDisplay = recordAudit.fechaHora,
            idOperario = activeSession?.userId ?: responsable,
            observaciones = auditDetail,
            sincronizado = false
        )
        tratamientoDao.insert(entity)

        // Insertar en la bandeja de salida (Outbox Queue) con el objeto completo de auditoría
        // + la fecha real de aplicación (si no, el servidor registraría la hora de sincronización)
        val payloadTratamiento = gson.toJsonTree(recordAudit).asJsonObject.apply {
            addProperty("fechaAplicacion", entity.fechaAplicacion)
        }
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = recordAudit.id,
            entityType = "TRATAMIENTO",
            operation = SyncOperation.CREATE,
            payloadJson = payloadTratamiento.toString(),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return recordAudit.id
    }

    // 2. Guardar Evento Reproductivo con Patrón Outbox
    suspend fun saveReproductiveEvent(record: ReproductiveEventRecord): String {
        val entity = EventoReproductivoEntity(
            id = record.id,
            idCerdo = record.crotalCerda,
            crotalCerda = record.crotalCerda,
            tipoEvento = record.tipoEvento.name,
            fechaEvento = System.currentTimeMillis(),
            fechaHoraDisplay = record.fechaEvento,
            lechonesVivos = record.lechonesVivos,
            lechonesMuertos = record.lechonesMuertos,
            momificados = record.momificados,
            lechonesDestetados = record.lechonesDestetados,
            pesoCamadaKg = record.pesoCamadaKg,
            tipoAsistencia = record.tipoAsistencia,
            oxitocinaAplicada = record.oxitocinaAplicada,
            madreEnObservacion = record.madreEnObservacion,
            verracoCodigo = record.verracoCodigo,
            tecnicaIa = record.tecnicaIa,
            turnoIa = record.turnoIa,
            condicionCorporal = record.condicionCorporal,
            sincronizado = false
        )
        eventoReproductivoDao.insert(entity)

        // Encolar en Outbox
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = record.id,
            entityType = "EVENTO_REPRODUCTIVO",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(entity),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return record.id
    }

    // 3. Guardar Suministro de Alimento con Patrón Outbox
    suspend fun saveFeedSupply(record: FeedSupplyRecord): String {
        val activeSession = sessionManager.current()
        val operarioNombre = activeSession?.nombre ?: record.operario

        val mezclaJson = if (record.componentesMezcla.isNotEmpty()) gson.toJson(record.componentesMezcla) else ""
        val entity = ConsumoAlimentoEntity(
            id = record.id,
            idGalpon = record.galponLote,
            galponNombre = record.galponLote,
            loteNombre = record.loteNumero,
            animalesCount = record.animalesCount,
            tipoAlimento = record.tipoAlimento,
            siloOrigen = record.siloOrigen,
            cantidadKg = record.cantidadKg,
            fechaRegistro = System.currentTimeMillis(),
            fechaHoraDisplay = record.fechaHora,
            idOperario = operarioNombre,
            notasConsumo = gson.toJson(record.notasConsumo),
            observacionAdicional = record.observacionAdicional,
            sincronizado = false,
            siloCodigo = record.siloCodigo.ifBlank { null },
            horarioToma = record.horarioToma.ifBlank { null },
            componentesMezclaJson = mezclaJson
        )
        consumoAlimentoDao.insert(entity)

        val payloadTree = gson.toJsonTree(entity).asJsonObject
        if (record.componentesMezcla.isNotEmpty()) {
            val compArray = com.google.gson.JsonArray()
            record.componentesMezcla.forEach { comp ->
                val obj = JsonObject().apply {
                    addProperty("insumo", comp.tipoAlimento)
                    addProperty("tipoAlimento", comp.tipoAlimento)
                    addProperty("cantidadKg", comp.cantidadKg)
                    addProperty("cantidad", comp.cantidadKg)
                    addProperty("unidad", "Kg")
                    addProperty("siloCodigo", comp.siloCodigo)
                }
                compArray.add(obj)
            }
            payloadTree.add("componentesMezcla", compArray)
        }

        // Encolar en Outbox
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = record.id,
            entityType = "CONSUMO_ALIMENTO",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(payloadTree),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return record.id
    }

    // 4. Guardar Registro de Mano de Obra, Incidente o Gasto Operativo con Patrón Outbox
    suspend fun saveOperacionGasto(registro: OperacionGastoEntity): String {
        operacionGastoDao.insert(registro)
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = registro.id,
            entityType = "OPERACION_GASTO",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(registro),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return registro.id
    }

    // 4b. Editar Labor o Gasto Existente (Exclusivo Administrador)
    suspend fun updateOperacionGasto(registro: OperacionGastoEntity, isAdmin: Boolean): Boolean {
        if (!isAdmin) return false
        val edited = registro.copy(sincronizado = false)
        operacionGastoDao.update(edited)
        val jsonObj = gson.toJsonTree(edited).asJsonObject
        jsonObj.addProperty("esEdicion", true)
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = edited.id,
            entityType = "OPERACION_GASTO",
            operation = SyncOperation.UPDATE,
            payloadJson = gson.toJson(jsonObj),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return true
    }

    // 5. Guardar Registro de Baja / Mortalidad Clínica con Patrón Outbox
    suspend fun saveBajaMortalidad(baja: BajaMortalidadEntity): String {
        bajaMortalidadDao.insert(baja)
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = baja.id,
            entityType = "BAJA_MORTALIDAD",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(baja),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return baja.id
    }

    // 6. Guardar Registro de Asistencia con Coordenadas GPS en Outbox
    suspend fun saveAsistencia(item: AsistenciaEntity): String {
        asistenciaDao.insert(item)
        val payload = JsonObject().apply {
            addProperty("id", item.id)
            addProperty("tipoRegistro", item.tipoRegistro)
            addProperty("turno", item.turno)
            addProperty("galponArea", item.galponArea)
            addProperty("fechaHoraMs", item.fechaHoraMs)
            item.latitud?.let { addProperty("latitud", it) }
            item.longitud?.let { addProperty("longitud", it) }
            item.precisionMetros?.let { addProperty("precisionMetros", it) }
            addProperty("observaciones", item.observaciones)
        }
        val queueItem = SyncQueueEntity(
            id = UUID.randomUUID().toString(),
            recordId = item.id,
            entityType = "ASISTENCIA",
            operation = SyncOperation.CREATE,
            payloadJson = gson.toJson(payload),
            timestamp = System.currentTimeMillis(),
            status = SyncStatus.PENDING
        )
        syncQueueDao.insert(queueItem)
        return item.id
    }

    // Métricas calculadas locales instantáneas
    suspend fun getFieldMetrics(): FieldMetrics {
        val partos = eventoReproductivoDao.countPartos()
        val lechones = eventoReproductivoDao.sumLechonesVivos()
        val alimento = consumoAlimentoDao.sumTotalKg()
        return FieldMetrics(
            partosHoy = if (partos > 0) partos else 0,
            lechonesVivosHoy = if (lechones > 0) lechones else 0,
            alimentoKgHoy = if (alimento > 0.0) alimento else 0.0
        )
    }

    // Procesar confirmación del servidor (Sync completion)
    suspend fun markRecordsSynced(savedIds: List<String>) {
        for (id in savedIds) {
            // Confirmación por id de ítem de cola (acciones repetibles como TAREA_ESTADO)
            syncQueueDao.getById(id)?.let { queued ->
                if (queued.entityType == "TAREA_ESTADO") tareaDao.markSynced(queued.recordId)
                syncQueueDao.deleteById(id)
            }
            val qItem = syncQueueDao.getByRecordId(id)
            if (qItem != null && qItem.entityType == "INGRESO_LOTE_JAULA") {
                try {
                    val obj = JsonParser.parseString(qItem.payloadJson).asJsonObject
                    if (obj.has("localCerdoIds") && obj.get("localCerdoIds").isJsonArray) {
                        for (el in obj.getAsJsonArray("localCerdoIds")) {
                            cerdoDao.markSynced(el.asString)
                        }
                    }
                } catch (_: Exception) {}
            }
            tratamientoDao.markSynced(id)
            eventoReproductivoDao.markSynced(id)
            consumoAlimentoDao.markSynced(id)
            operacionGastoDao.markSynced(id)
            bajaMortalidadDao.markSynced(id)
            tareaDao.markSynced(id)
            cerdoDao.markSynced(id)
            asistenciaDao.markSynced(id)
            syncQueueDao.deleteByRecordId(id)
        }
    }

    // Marcar rechazos del servidor con su motivo
    suspend fun markRecordsRejected(rejectedItems: Map<String, String>) {
        for ((id, motivo) in rejectedItems) {
            // El id rechazado puede ser el recordId del registro o el id del ítem de cola (tareas)
            syncQueueDao.markFailed(id, motivo)
            syncQueueDao.markFailedByQueueId(id, motivo)
        }
    }

    // Actualizar catálogo de animales y productos desde el servidor y sembrar tareas/notificaciones
    suspend fun refreshCatalog(): ApiResult<Catalog> {
        val statusRes = catalogStore.refreshWithStatus(apiClient)
        if (statusRes is ApiResult.Fail) return statusRes
        val (cat, modified) = (statusRes as ApiResult.Ok).value
        if (!modified) {
            return ApiResult.Ok(cat)
        }
        run {
            // Las tareas de demostración (TASK-0x) de versiones anteriores ya no existen en el servidor
            tareaDao.deleteLegacySeed()
            syncQueueDao.deleteLegacyTaskItems()
            notificacionDao.deleteAll()
            if (cat.notificaciones.isNotEmpty()) {
                val notifs = cat.notificaciones.map { n ->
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
                notificacionDao.insertAll(notifs)
            }
            val unsyncedTaskIds = tareaDao.getUnsyncedIds().toSet()
            tareaDao.deleteSynced()
            if (cat.tareas.isNotEmpty()) {
                val tareas = cat.tareas
                    .filterNot { it.id in unsyncedTaskIds }
                    .map { t ->
                        TareaEntity(
                            id = t.id,
                            titulo = t.titulo,
                            descripcion = t.descripcion,
                            prioridad = t.prioridad,
                            tipoActividad = t.tipoActividad,
                            galponEtapa = t.galpon,
                            loteCodigo = t.lote.ifBlank { null },
                            completada = t.estado.equals("completada", ignoreCase = true),
                            fechaProgramada = parseServerDateToLocalMidnight(t.fechaProgramada),
                            horaProgramada = t.horaProgramada.ifBlank { "08:00" },
                            asignadoA = t.asignadoA.ifBlank { "Operario" },
                            sincronizado = true,
                            esRecurrente = t.esRecurrente,
                            frecuencia = t.frecuencia.ifBlank { if (t.esRecurrente) "diaria" else "unica" },
                            rutinaId = t.rutinaId,
                            asignadoARol = t.asignadoARol
                        )
                    }
                if (tareas.isNotEmpty()) {
                    tareaDao.insertAll(tareas)
                }
            }
            com.example.porciapp.data.sync.LocalNotificationHelper.notifyUrgentItemsIfNeeded(
                context, cat.tareas, cat.notificaciones
            )

            // Persistir los 7 catálogos maestros reales en Room SQLite
            val galponEntities = cat.galpones.map {
                CatGalponEntity(it.codigo, it.nombre, it.tipoSistema, it.capacidad, it.temperaturaC, it.humedadPct)
            }
            val jaulaEntities = cat.jaulas.map {
                CatJaulaEntity(it.codigo, it.nombre, it.galponCodigo, it.galponNombre, it.etapaZootecnica, it.capacidadMaxima, it.ocupacionActual)
            }
            val insumoEntities = cat.insumosDetalle.map {
                CatInsumoEntity(
                    it.sku, it.id, it.nombre, it.categoriaCodigo, it.unidadMedida,
                    it.stockActual, it.stockMinimo, it.costoUnitarioUsd, it.siloCodigo,
                    it.categoriaNombre, it.descripcion,
                    it.calidadAlimento.orEmpty(), it.etapaDestino.orEmpty(), it.finAlimentacion.orEmpty(),
                    it.diaInicioVida, it.diaFinVida, it.marca.orEmpty(), it.proveedorNombre.orEmpty()
                )
            }
            val laborEntities = cat.labores.map {
                CatLaborEntity(it.codigo, it.nombre, it.tipoRegistro, it.categoria, it.etapaSugerida, it.galponSugerido, it.duracionSugerida, it.tarifaReferenciaNio, it.centroCostoCodigo, it.rolSugerido, it.requiereInsumo)
            }
            val horarioEntities = cat.horarios.map {
                CatHorarioEntity(it.codigo, it.nombre, it.tipoHorario, it.horaInicio, it.horaFin, it.categoriaActividad, it.etapaAplicable, it.rolResponsable, it.prioridadDefault, it.descripcion)
            }
            val operarioEntities = cat.operarios.map {
                CatOperarioEntity(it.id, it.nombreUsuario, it.nombre, it.rol, it.matricula)
            }
            val clinicoEntities = cat.catalogosClinicos.map {
                CatClinicoEntity(it.codigo, it.tipoCatalogo, it.nombre, it.subcategoria, it.diasRetiroReferencia)
            } + cat.lineasGeneticas.mapIndexed { idx, lin ->
                CatClinicoEntity("LIN-${idx + 1}", "LINEA_GENETICA", lin, "", 0)
            }

            masterCatalogDao.replaceMasterCatalogs(
                galpones = galponEntities,
                jaulas = jaulaEntities,
                insumos = insumoEntities,
                labores = laborEntities,
                horarios = horarioEntities,
                operarios = operarioEntities,
                clinicos = clinicoEntities
            )

            // Sincronizar cerdos individuales y cerdas desde PostgreSQL preservando altas offline pendientes
            val unsyncedCrotals = cerdoDao.getUnsynced().map { it.codigoCrotal.uppercase() }.toSet()
            cerdoDao.deleteSynced()
            if (cat.cerdosIndividuales.isNotEmpty() || cat.cerdas.isNotEmpty()) {
                val syncedList = mutableListOf<CerdoEntity>()
                val seenCrotals = HashSet(unsyncedCrotals)
                for (c in cat.cerdosIndividuales) {
                    val crotalUp = c.crotal.uppercase()
                    if (seenCrotals.add(crotalUp)) {
                        syncedList.add(
                            CerdoEntity(
                                id = c.id.ifBlank { UUID.randomUUID().toString() },
                                codigoCrotal = c.crotal,
                                sexo = c.sexo,
                                raza = c.raza,
                                idGalpon = c.galpon,
                                jaula = c.jaula,
                                estado = c.etapa.uppercase(),
                                fechaNacimiento = if (c.fechaNacimientoMs > 0L) c.fechaNacimientoMs else System.currentTimeMillis(),
                                sincronizado = true
                            )
                        )
                    }
                }
                for (s in cat.cerdas) {
                    val caravanaUp = s.caravana.uppercase()
                    if (seenCrotals.add(caravanaUp)) {
                        syncedList.add(
                            CerdoEntity(
                                id = "SOW-${s.caravana}",
                                codigoCrotal = s.caravana,
                                sexo = "HEMBRA",
                                raza = "Reproductora",
                                idGalpon = s.galpon,
                                jaula = s.jaula,
                                estado = s.estado.uppercase(),
                                partoHistorico = "Parto #${s.paridad}",
                                sincronizado = true
                            )
                        )
                    }
                }
                if (syncedList.isNotEmpty()) cerdoDao.insertAll(syncedList)
            }

            // Fusionar preferencias de UI del servidor o subir cambios guardados sin conexión
            val activeSession = sessionManager.current()
            if (activeSession != null) {
                val role = activeSession.rol
                val key = userPrefKey(activeSession.userId, role)
                catalogStore.setCachedUserKey(key)
                val srvPref = cat.preferenciasUi
                val localPref = masterCatalogDao.getPreferenciaSync(key)
                if (srvPref != null && (localPref == null || srvPref.updatedAtMs >= localPref.updatedAtMs)) {
                    val clean = WorkspaceUiPreferences(
                        rolBase = role,
                        modulosVisibles = srvPref.modulosVisibles.orEmpty(),
                        accionesRapidas = srvPref.accionesRapidas.orEmpty(),
                        navInferior = srvPref.navInferior.orEmpty(),
                        galponPredeterminado = srvPref.galponPredeterminado.orEmpty(),
                        turnoPredeterminado = srvPref.turnoPredeterminado.orEmpty(),
                        monedaPreferida = srvPref.monedaPreferida.orEmpty(),
                        modoCompacto = srvPref.modoCompacto,
                        updatedAtMs = srvPref.updatedAtMs
                    ).sanitizedFor(role)
                    masterCatalogDao.savePreferenciaUi(
                        PreferenciaUiEntity(
                            userKey = key,
                            rolBase = role.titulo,
                            modulosVisiblesJson = gson.toJson(clean.modulosVisibles),
                            accionesRapidasJson = gson.toJson(clean.accionesRapidas),
                            navInferiorJson = gson.toJson(clean.navInferior),
                            galponPredeterminado = clean.galponPredeterminado,
                            turnoPredeterminado = clean.turnoPredeterminado,
                            monedaPreferida = clean.monedaPreferida,
                            modoCompacto = clean.modoCompacto,
                            updatedAtMs = clean.updatedAtMs
                        )
                    )
                } else if (localPref != null &&
                    localPref.updatedAtMs > (srvPref?.updatedAtMs ?: 0L) &&
                    !activeSession.token.startsWith("OFFLINE_BEARER")
                ) {
                    try {
                        val payload = JsonObject().apply {
                            addProperty("rolBase", role.titulo)
                            add("modulosVisibles", gson.toJsonTree(parseJsonList(localPref.modulosVisiblesJson)))
                            add("accionesRapidas", gson.toJsonTree(parseJsonList(localPref.accionesRapidasJson)))
                            add("navInferior", gson.toJsonTree(parseJsonList(localPref.navInferiorJson)))
                            addProperty("galponPredeterminado", localPref.galponPredeterminado)
                            addProperty("turnoPredeterminado", localPref.turnoPredeterminado)
                            addProperty("monedaPreferida", localPref.monedaPreferida)
                            addProperty("modoCompacto", localPref.modoCompacto)
                            addProperty("updatedAtMs", localPref.updatedAtMs)
                        }
                        apiClient.saveUiPreferences(payload)
                    } catch (_: Exception) { /* Persiste en SQLite si falla la red */ }
                }
            }
        }
        return ApiResult.Ok(cat)
    }

    sealed class DirectSyncResult {
        object NoPending : DirectSyncResult()
        data class Success(val savedCount: Int, val message: String) : DirectSyncResult()
        data class Partial(val savedCount: Int, val rejectedCount: Int, val message: String) : DirectSyncResult()
        data class Failure(val kind: ApiResult.Kind, val message: String) : DirectSyncResult()
    }

    sealed class SyncAllResult {
        data class Synced(
            val savedCount: Int,
            val rejectedCount: Int,
            val catalogUpdated: Boolean,
            val message: String
        ) : SyncAllResult()
        data class AuthRequired(val message: String) : SyncAllResult()
        data class OfflineOrFailed(
            val kind: ApiResult.Kind,
            val message: String,
            val pendingRemaining: Int
        ) : SyncAllResult()
    }

    suspend fun checkServerConnection(urlOverride: String? = null): Pair<Boolean, String> {
        val base = urlOverride?.let { SessionManager.normalizeUrl(it) } ?: sessionManager.serverUrl()
        val isHttps = base.startsWith("https://", ignoreCase = true)
        return kotlinx.coroutines.withContext(kotlinx.coroutines.Dispatchers.IO) {
            fun probe(path: String): Pair<Int, String> {
                val conn = java.net.URL("$base$path").openConnection() as java.net.HttpURLConnection
                return try {
                    conn.connectTimeout = if (isHttps) 15_000 else 4_000
                    conn.readTimeout = if (isHttps) 35_000 else 8_000
                    conn.requestMethod = "GET"
                    val code = conn.responseCode
                    val stream = if (code in 200..299) conn.inputStream else conn.errorStream
                    val body = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }.orEmpty()
                    code to body
                } finally {
                    conn.disconnect()
                }
            }
            try {
                val (code, body) = probe("/healthz")
                if (code == 200) {
                    val json = try { JsonParser.parseString(body).asJsonObject } catch (_: Exception) { null }
                    val dbOk = json?.get("dbConfigured")?.takeIf { !it.isJsonNull }?.asBoolean
                    return@withContext when (dbOk) {
                        true -> true to "Conectado a la granja ($base)"
                        false -> false to "El servidor respondió, pero falta configurar la conexión ($base)"
                        null -> true to "Conectado a la granja ($base)"
                    }
                }
                val (fallbackCode, _) = probe("/api/v1/sync/status")
                if (fallbackCode == 200) true to "Servidor conectado ($base)"
                else false to "El servidor respondió HTTP $fallbackCode"
            } catch (_: Exception) {
                false to "Sin respuesta del servidor en $base. Verifica conexión o espera unos segundos si Render está despertando."
            }
        }
    }

    /** Sincronización completa serializada: 1) sube Outbox pendiente, 2) descarga catálogo, tareas, silos y preferencias. */
    suspend fun syncAll(): SyncAllResult = syncMutex.withLock {
        _isSyncing.value = true
        try {
            val currentSession = sessionManager.valid()
            if (currentSession == null || currentSession.token.startsWith("OFFLINE_BEARER")) {
                return@withLock SyncAllResult.AuthRequired(
                    "Inicia sesión con tu usuario y contraseña para sincronizar con el servidor."
                )
            }

            var savedCount = 0
            var rejectedCount = 0

            when (val push = pushOutboxUnlocked()) {
                is DirectSyncResult.NoPending -> Unit
                is DirectSyncResult.Success -> savedCount = push.savedCount
                is DirectSyncResult.Partial -> {
                    savedCount = push.savedCount
                    rejectedCount = push.rejectedCount
                }
                is DirectSyncResult.Failure -> {
                    return@withLock if (push.kind == ApiResult.Kind.UNAUTHORIZED) {
                        SyncAllResult.AuthRequired(push.message)
                    } else {
                        SyncAllResult.OfflineOrFailed(push.kind, push.message, syncQueueDao.getPendingCount())
                    }
                }
            }

            return@withLock when (val catRes = refreshCatalog()) {
                is ApiResult.Ok -> {
                    val msg = when {
                        rejectedCount > 0 ->
                            "Enviados: $savedCount confirmados, $rejectedCount con revisión • Datos al día"
                        savedCount > 0 ->
                            "¡Listo! $savedCount registro(s) enviado(s) y datos al día"
                        else ->
                            "Todo al día con la granja"
                    }
                    SyncAllResult.Synced(savedCount, rejectedCount, catalogUpdated = true, message = msg)
                }
                is ApiResult.Fail -> {
                    if (savedCount > 0 || rejectedCount > 0) {
                        SyncAllResult.Synced(
                            savedCount,
                            rejectedCount,
                            catalogUpdated = false,
                            message = "Subidos: $savedCount confirmados (sin actualizar catálogo: ${catRes.message})"
                        )
                    } else if (catRes.kind == ApiResult.Kind.UNAUTHORIZED) {
                        SyncAllResult.AuthRequired(catRes.message)
                    } else {
                        SyncAllResult.OfflineOrFailed(catRes.kind, catRes.message, syncQueueDao.getPendingCount())
                    }
                }
            }
        } finally {
            _isSyncing.value = false
        }
    }

    suspend fun syncOutboxNow(): DirectSyncResult = syncMutex.withLock {
        _isSyncing.value = true
        try {
            val push = pushOutboxUnlocked()
            if (push is DirectSyncResult.Success || push is DirectSyncResult.Partial) {
                try { refreshCatalog() } catch (_: Exception) {}
            }
            push
        } finally {
            _isSyncing.value = false
        }
    }

    private suspend fun pushOutboxUnlocked(): DirectSyncResult {
        syncQueueDao.resetInProgress()
        val pendingItems = syncQueueDao.getPendingItems()
        if (pendingItems.isEmpty()) {
            return DirectSyncResult.NoPending
        }

        // 1. Verificar sesión autenticada vigente (sin borrar caché local ni Outbox)
        val currentSession = sessionManager.valid()
        if (currentSession == null || currentSession.token.startsWith("OFFLINE_BEARER")) {
            return DirectSyncResult.Failure(
                ApiResult.Kind.UNAUTHORIZED,
                "Inicia sesión con tu usuario y contraseña para sincronizar los registros pendientes."
            )
        }

        val deviceId = "ANDROID-" + (try {
            android.provider.Settings.Secure.getString(
                context.contentResolver, android.provider.Settings.Secure.ANDROID_ID
            )
        } catch (_: Exception) { null } ?: "TERMINAL-01")

        val tratamientosList = mutableListOf<JsonObject>()
        val eventosList = mutableListOf<JsonObject>()
        val consumosList = mutableListOf<JsonObject>()
        val operacionesList = mutableListOf<JsonObject>()
        val bajasList = mutableListOf<JsonObject>()
        val tareasList = mutableListOf<JsonObject>()
        val tareasNuevasList = mutableListOf<JsonObject>()
        val cerdosList = mutableListOf<JsonObject>()
        val ingresosLoteJaulaList = mutableListOf<JsonObject>()
        val trasladosJaulaList = mutableListOf<JsonObject>()
        val pesajesList = mutableListOf<JsonObject>()
        val recargasSiloList = mutableListOf<JsonObject>()
        val ventasCampoList = mutableListOf<JsonObject>()
        val rutinasEstadoList = mutableListOf<JsonObject>()
        val asistenciasList = mutableListOf<JsonObject>()
        val inProgressIds = mutableListOf<String>()

        for (item in pendingItems) {
            val jsonElement = try {
                JsonParser.parseString(item.payloadJson).asJsonObject
            } catch (_: Exception) {
                JsonObject()
            }
            var supported = true
            when (item.entityType) {
                "TRATAMIENTO" -> tratamientosList.add(jsonElement)
                "EVENTO_REPRODUCTIVO" -> eventosList.add(jsonElement)
                "CONSUMO_ALIMENTO" -> consumosList.add(jsonElement)
                "OPERACION_GASTO" -> operacionesList.add(jsonElement)
                "BAJA_MORTALIDAD" -> bajasList.add(jsonElement)
                "TAREA_ESTADO" -> tareasList.add(jsonElement)
                "TAREA" -> tareasNuevasList.add(jsonElement)
                "CERDO" -> cerdosList.add(jsonElement)
                "INGRESO_LOTE_JAULA" -> ingresosLoteJaulaList.add(jsonElement)
                "TRASLADO_JAULA" -> trasladosJaulaList.add(jsonElement)
                "PESAJE" -> pesajesList.add(jsonElement)
                "RECARGA_SILO" -> recargasSiloList.add(jsonElement)
                "VENTA_CAMPO" -> ventasCampoList.add(jsonElement)
                "RUTINA_ESTADO" -> rutinasEstadoList.add(jsonElement)
                "ASISTENCIA" -> asistenciasList.add(jsonElement)
                else -> {
                    supported = false
                    syncQueueDao.markUnsupported(item.id, "Tipo '${item.entityType}' aún no soportado por el servidor")
                }
            }
            if (supported) {
                syncQueueDao.updateStatus(item.id, SyncStatus.IN_PROGRESS)
                inProgressIds.add(item.id)
            }
        }

        if (inProgressIds.isEmpty()) {
            return DirectSyncResult.NoPending
        }

        val requestBatch = JsonObject().apply {
            addProperty("deviceId", deviceId)
            addProperty("clientTimestamp", System.currentTimeMillis())
            add("tratamientos", gson.toJsonTree(tratamientosList))
            add("eventosReproductivos", gson.toJsonTree(eventosList))
            add("consumosAlimento", gson.toJsonTree(consumosList))
            add("operacionesGasto", gson.toJsonTree(operacionesList))
            add("bajasMortalidad", gson.toJsonTree(bajasList))
            add("tareasEstado", gson.toJsonTree(tareasList))
            add("tareasNuevas", gson.toJsonTree(tareasNuevasList))
            add("cerdos", gson.toJsonTree(cerdosList))
            add("ingresosLoteJaula", gson.toJsonTree(ingresosLoteJaulaList))
            add("trasladosJaula", gson.toJsonTree(trasladosJaulaList))
            add("pesajes", gson.toJsonTree(pesajesList))
            add("recargasSilo", gson.toJsonTree(recargasSiloList))
            add("ventasCampo", gson.toJsonTree(ventasCampoList))
            add("rutinasEstado", gson.toJsonTree(rutinasEstadoList))
            add("asistencias", gson.toJsonTree(asistenciasList))
        }

        return when (val result = apiClient.postSyncBatch(requestBatch)) {
            is ApiResult.Ok -> {
                val responseJson = result.value
                val savedIds = mutableListOf<String>()
                if (responseJson.has("savedIds") && responseJson.get("savedIds").isJsonArray) {
                    for (el in responseJson.getAsJsonArray("savedIds")) {
                        savedIds.add(el.asString)
                    }
                }
                if (savedIds.isNotEmpty()) {
                    markRecordsSynced(savedIds)
                }

                var rejectedCount = 0
                if (responseJson.has("rejected") && responseJson.get("rejected").isJsonObject) {
                    val rejectedObj = responseJson.getAsJsonObject("rejected")
                    val map = mutableMapOf<String, String>()
                    for (key in rejectedObj.keySet()) {
                        map[key] = rejectedObj.get(key).asString
                    }
                    if (map.isNotEmpty()) {
                        markRecordsRejected(map)
                        rejectedCount = map.size
                    }
                }

                if (rejectedCount > 0) {
                    DirectSyncResult.Partial(
                        savedIds.size,
                        rejectedCount,
                        "Sincronizados: ${savedIds.size} confirmados, $rejectedCount rechazados por el servidor."
                    )
                } else {
                    DirectSyncResult.Success(
                        savedIds.size,
                        "Enviados correctamente: ${savedIds.size} registro(s) guardados en la granja."
                    )
                }
            }
            is ApiResult.Fail -> {
                for (id in inProgressIds) {
                    syncQueueDao.updateStatus(id, SyncStatus.PENDING)
                }
                DirectSyncResult.Failure(result.kind, result.message)
            }
        }
    }

    companion object {
        private val syncMutex = Mutex()
        private val _isSyncing = MutableStateFlow(false)
        val isSyncingFlow: StateFlow<Boolean> = _isSyncing.asStateFlow()
    }
}

data class FieldMetrics(
    val partosHoy: Int,
    val lechonesVivosHoy: Int,
    val alimentoKgHoy: Double
)

data class IngresoLoteJaulaPayload(
    val id: String = UUID.randomUUID().toString(),
    val modo: String = "REGISTRAR_VARIOS",
    val jaulaCodigo: String,
    val loteCodigo: String? = null,
    val crearLoteNuevo: Boolean = false,
    val cantidad: Int = 1,
    val prefijoCrotal: String = "CR-",
    val numeroInicial: Int = 1,
    val sexo: String = "Mixto",
    val fechaNacimientoMs: Long = System.currentTimeMillis(),
    val pesoPromedioKg: Double = 12.0,
    val lineaGenetica: String = "Topigs Norsvin 70",
    val origenIngreso: String = "nacimiento_granja",
    val proveedorCompra: String? = null,
    val costoUnitario: Double = 0.0,
    val monedaCosto: String = "NIO",
    val numeroFactura: String? = null,
    val registrarGastoFinanzas: Boolean = true,
    val observaciones: String? = null,
    val localCerdoIds: List<String> = emptyList()
)

data class TrasladoJaulaPayload(
    val id: String = UUID.randomUUID().toString(),
    val crotales: List<String> = emptyList(),
    val jaulaOrigenCodigo: String? = null,
    val jaulaDestinoCodigo: String,
    val nuevaEtapa: String? = "auto",
    val observaciones: String? = null
)

data class PesajeMovilPayload(
    val id: String = UUID.randomUUID().toString(),
    val crotal: String? = null,
    val loteCodigo: String? = null,
    val jaulaCodigo: String? = null,
    val cabezasPesadas: Int = 1,
    val pesoTotalKg: Double = 0.0,
    val pesoPromedioKg: Double = 0.0,
    val fechaRegistroMs: Long = System.currentTimeMillis(),
    val observaciones: String? = null
)

data class RecargaSiloPayload(
    val id: String = UUID.randomUUID().toString(),
    val siloCodigo: String,
    val cantidadKg: Double,
    val costoTotalUsd: Double? = null,
    val proveedor: String? = null,
    val documentoRef: String? = null,
    val observaciones: String? = null
)

data class VentaCampoPayload(
    val id: String = UUID.randomUUID().toString(),
    val loteCodigo: String,
    val clienteComprador: String,
    val cabezasVendidas: Int,
    val pesoTotal: Double,
    val unidadPeso: String = "kg",
    val precioUnitario: Double,
    val moneda: String = "NIO",
    val descuentosTransporte: Double = 0.0,
    val cerrarLote: Boolean = true,
    val fechaRegistroMs: Long = System.currentTimeMillis(),
    val observaciones: String? = null
)
