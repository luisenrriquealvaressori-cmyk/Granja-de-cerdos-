package com.example.porciapp.data.repository

import android.content.Context
import com.example.porciapp.data.net.ApiClient
import com.example.porciapp.data.net.ApiResult
import com.example.porciapp.data.net.CatalogFetchResult
import com.google.gson.Gson
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

data class CatalogCerda(val caravana: String = "", val estado: String = "", val jaula: String = "", val galpon: String = "", val paridad: Int = 0)
data class CatalogVerraco(val codigo: String = "", val nombre: String = "")
data class CatalogInsumo(val nombre: String = "", val unidad: String = "", val stock: Double = 0.0)
data class CatalogLote(
    val codigo: String = "",
    val galpon: String = "",
    val etapa: String = "",
    val animales: Int = 0,
    val finProductivo: String = "engorde",
    val edadPromedioDias: Int = 0
)
data class CatalogSilo(val codigo: String = "", val nombre: String = "", val capacidadKg: Double = 0.0, val nivelActualKg: Double = 0.0, val pctOcupacion: Double = 0.0, val insumo: String = "", val diasAutonomia: Int = 0)
data class CatalogTarea(val id: String = "", val titulo: String = "", val descripcion: String = "", val prioridad: String = "Media", val tipoActividad: String = "Manejo", val estado: String = "pendiente", val fechaProgramada: String = "", val horaProgramada: String = "", val galpon: String = "", val lote: String = "", val asignadoA: String = "", val esRecurrente: Boolean = false, val frecuencia: String = "unica", val rutinaId: String = "", val asignadoARol: String = "")
data class CatalogProtocoloVacunal(val codigoPlan: String = "", val nombre: String = "", val etapaAplicacion: String = "", val diaVida: Int = 0, val tipoBiologico: String = "", val dosisRecomendada: String = "", val viaAdministracion: String = "")
data class CatalogNotificacion(val id: String = "", val titulo: String = "", val mensaje: String = "", val tipo: String = "alerta", val severidad: String = "media", val fechaHora: Long = 0L, val leida: Boolean = false)

data class CatalogGalpon(val codigo: String = "", val nombre: String = "", val tipoSistema: String = "", val capacidad: Int = 0, val temperaturaC: Double = 0.0, val humedadPct: Double = 0.0)
data class CatalogJaula(val codigo: String = "", val nombre: String = "", val galponCodigo: String = "", val galponNombre: String = "", val etapaZootecnica: String = "", val capacidadMaxima: Int = 1, val ocupacionActual: Int = 0)
data class CatalogCerdoIndiv(val id: String = "", val crotal: String = "", val rfid: String = "", val sexo: String = "Hembra", val fechaNacimientoMs: Long = 0L, val pesoKg: Double = 0.0, val etapa: String = "", val jaula: String = "", val galpon: String = "", val raza: String = "", val estatusSanitario: String = "Saludable", val observaciones: String = "")
data class CatalogInsumoDetalle(
    val id: String = "",
    val sku: String = "",
    val nombre: String = "",
    val categoriaCodigo: String = "",
    val unidadMedida: String = "",
    val stockActual: Double = 0.0,
    val stockMinimo: Double = 0.0,
    val costoUnitarioUsd: Double = 0.0,
    val siloCodigo: String = "",
    val categoriaNombre: String = "",
    val descripcion: String = "",
    val calidadAlimento: String = "",
    val etapaDestino: String = "",
    val finAlimentacion: String = "",
    val diaInicioVida: Int = 0,
    val diaFinVida: Int = 0,
    val marca: String = "",
    val proveedorNombre: String = ""
)
data class CatalogCategoriaInsumo(val codigo: String = "", val nombre: String = "", val descripcion: String = "")
data class CatalogRutinaRecurrente(
    val id: String = "",
    val titulo: String = "",
    val descripcion: String = "",
    val tipoActividad: String = "Manejo",
    val prioridad: String = "media",
    val frecuencia: String = "diaria",
    val diasSemanaCsv: String = "",
    val intervaloDias: Int = 1,
    val diaMes: Int = 1,
    val horaProgramada: String = "08:00",
    val galpon: String = "",
    val lote: String = "",
    val asignadoA: String = "",
    val asignadoARol: String = "",
    val fechaInicio: String = "",
    val fechaFin: String = "",
    val activa: Boolean = true
)
data class CatalogLabor(val codigo: String = "", val nombre: String = "", val tipoRegistro: String = "", val categoria: String = "", val etapaSugerida: String = "", val galponSugerido: String = "", val duracionSugerida: String = "", val tarifaReferenciaNio: Double = 0.0, val centroCostoCodigo: String = "", val rolSugerido: String = "", val requiereInsumo: Boolean = false)
data class CatalogHorario(val codigo: String = "", val nombre: String = "", val tipoHorario: String = "", val horaInicio: String = "", val horaFin: String = "", val categoriaActividad: String = "", val etapaAplicable: String = "", val rolResponsable: String = "", val prioridadDefault: String = "Media", val descripcion: String = "")
data class CatalogOperario(val id: String = "", val nombreUsuario: String = "", val nombre: String = "", val rol: String = "Operario", val matricula: String = "")
data class CatalogClinico(val codigo: String = "", val tipoCatalogo: String = "", val nombre: String = "", val subcategoria: String = "", val diasRetiroReferencia: Int = 0)
data class CatalogPreferenciasUi(
    val rolBase: String = "Operario",
    val modulosVisibles: List<String>? = emptyList(),
    val accionesRapidas: List<String>? = emptyList(),
    val navInferior: List<String>? = emptyList(),
    val galponPredeterminado: String? = "",
    val turnoPredeterminado: String? = "TUR-MAN",
    val monedaPreferida: String? = "NIO",
    val modoCompacto: Boolean = false,
    val updatedAtMs: Long = 0L
)

data class CatalogGastoFijoResumen(
    val id: String = "",
    val nombre: String = "",
    val categoria: String = "",
    val centroCosto: String = "",
    val frecuencia: String = "mensual",
    val diaPago: Int = 1,
    val montoOriginal: Double = 0.0,
    val moneda: String = "NIO",
    val montoUsd: Double = 0.0,
    val presupuestadoMesUsd: Double = 0.0,
    val pagadoMesUsd: Double = 0.0,
    val cuotasPagadas: Int = 0,
    val cuotasTotal: Int = 0,
    val activo: Boolean = true
)

data class CatalogGastoDiario(
    val id: String = "",
    val fecha: String = "",
    val concepto: String = "",
    val categoria: String = "",
    val naturaleza: String = "variable",
    val centroCosto: String = "",
    val lote: String = "",
    val proveedor: String = "",
    val montoUsd: Double = 0.0,
    val esPlanificado: Boolean = true
)

data class CatalogVentaResumen(
    val fecha: String = "",
    val comprador: String = "",
    val lote: String = "",
    val cabezas: Int = 0,
    val pesoKg: Double = 0.0,
    val totalUsd: Double = 0.0,
    val estado: String = "Liquidada"
)

data class CatalogCentroCostoResumen(
    val codigo: String = "",
    val nombre: String = "",
    val presupuestadoUsd: Double = 0.0,
    val ejecutadoUsd: Double = 0.0
)

data class CatalogAsistenciaEquipo(
    val id: String = "",
    val usuarioNombre: String = "",
    val usuarioRol: String = "",
    val tipoRegistro: String = "ENTRADA",
    val turno: String = "",
    val galponArea: String = "",
    val fechaHoraIso: String = "",
    val fechaHoraDisplay: String = "",
    val latitud: Double? = null,
    val longitud: Double? = null,
    val precisionMetros: Double? = null,
    val observaciones: String = ""
)

data class CatalogResumenAdmin(
    val periodoMesActual: String = "",
    val totalIngresosUsd: Double = 0.0,
    val totalGastosUsd: Double = 0.0,
    val totalGastosFijosUsd: Double = 0.0,
    val totalGastosVariablesUsd: Double = 0.0,
    val totalNoPlanificadosUsd: Double = 0.0,
    val utilidadNetaUsd: Double = 0.0,
    val margenPct: Double = 0.0,
    val presupuestoEstimadoUsd: Double = 0.0,
    val presupuestoEjecutadoUsd: Double = 0.0,
    val compromisoMensualFijosUsd: Double = 0.0,
    val valorInventarioUsd: Double = 0.0,
    val partosProximosCount: Int = 0,
    val comprasPendientesCount: Int = 0,
    val gastosFijos: List<CatalogGastoFijoResumen>? = emptyList(),
    val gastosRecientes: List<CatalogGastoDiario>? = emptyList(),
    val ventasRecientes: List<CatalogVentaResumen>? = emptyList(),
    val centrosCosto: List<CatalogCentroCostoResumen>? = emptyList()
) {
    fun sanitized(): CatalogResumenAdmin = copy(
        periodoMesActual = periodoMesActual.orEmpty(),
        gastosFijos = gastosFijos.orEmpty(),
        gastosRecientes = gastosRecientes.orEmpty(),
        ventasRecientes = ventasRecientes.orEmpty(),
        centrosCosto = centrosCosto.orEmpty()
    )
}

/** Datos de referencia reales descargados del servidor (cerdas, verracos, medicamentos, alimentos, lotes, silos, tareas, notificaciones y catálogos maestros). */
data class Catalog(
    val generadoEn: Long = 0L,
    val nombreGranja: String = "",
    val cerdas: List<CatalogCerda> = emptyList(),
    val verracos: List<CatalogVerraco> = emptyList(),
    val medicamentos: List<CatalogInsumo> = emptyList(),
    val alimentos: List<CatalogInsumo> = emptyList(),
    val lotes: List<CatalogLote> = emptyList(),
    val silos: List<CatalogSilo> = emptyList(),
    val tareas: List<CatalogTarea> = emptyList(),
    val notificaciones: List<CatalogNotificacion> = emptyList(),
    val galpones: List<CatalogGalpon> = emptyList(),
    val jaulas: List<CatalogJaula> = emptyList(),
    val cerdosIndividuales: List<CatalogCerdoIndiv> = emptyList(),
    val insumosDetalle: List<CatalogInsumoDetalle> = emptyList(),
    val categoriasInsumo: List<CatalogCategoriaInsumo> = emptyList(),
    val rutinasRecurrentes: List<CatalogRutinaRecurrente> = emptyList(),
    val labores: List<CatalogLabor> = emptyList(),
    val horarios: List<CatalogHorario> = emptyList(),
    val operarios: List<CatalogOperario> = emptyList(),
    val catalogosClinicos: List<CatalogClinico> = emptyList(),
    val lineasGeneticas: List<String> = emptyList(),
    val proveedores: List<String> = emptyList(),
    val protocolosVacunales: List<CatalogProtocoloVacunal> = emptyList(),
    val preferenciasUi: CatalogPreferenciasUi? = null,
    val resumenAdmin: CatalogResumenAdmin? = null,
    val asistenciasEquipo: List<CatalogAsistenciaEquipo> = emptyList()
) {
    val vacio: Boolean get() = generadoEn == 0L

    /** Gson puede inyectar nulls en campos nuevos cuando lee un JSON cacheado viejo. */
    fun sanitized(): Catalog = copy(
        nombreGranja = nombreGranja.orEmpty(),
        cerdas = cerdas.orEmpty(),
        verracos = verracos.orEmpty(),
        medicamentos = medicamentos.orEmpty(),
        alimentos = alimentos.orEmpty(),
        lotes = lotes.orEmpty(),
        silos = silos.orEmpty(),
        tareas = tareas.orEmpty(),
        notificaciones = notificaciones.orEmpty(),
        galpones = galpones.orEmpty(),
        jaulas = jaulas.orEmpty(),
        cerdosIndividuales = cerdosIndividuales.orEmpty(),
        insumosDetalle = insumosDetalle.orEmpty(),
        categoriasInsumo = categoriasInsumo.orEmpty(),
        rutinasRecurrentes = rutinasRecurrentes.orEmpty(),
        labores = labores.orEmpty(),
        horarios = horarios.orEmpty(),
        operarios = operarios.orEmpty(),
        catalogosClinicos = catalogosClinicos.orEmpty(),
        lineasGeneticas = lineasGeneticas.orEmpty(),
        proveedores = proveedores.orEmpty(),
        protocolosVacunales = protocolosVacunales.orEmpty(),
        resumenAdmin = resumenAdmin?.sanitized(),
        asistenciasEquipo = asistenciasEquipo.orEmpty()
    )
}

/** Copia local del catálogo para poder trabajar sin conexión. Se borra al cerrar sesión. */
class CatalogStore private constructor(context: Context) {
    private val prefs = context.applicationContext.getSharedPreferences("agropig_catalog", Context.MODE_PRIVATE)
    private val gson = Gson()
    private val _catalog = MutableStateFlow(read())
    val catalog: StateFlow<Catalog> = _catalog.asStateFlow()

    private val _lastSyncAtMillis = MutableStateFlow(prefs.getLong(KEY_LAST_SYNC, 0L))
    val lastSyncAtMillis: StateFlow<Long> = _lastSyncAtMillis.asStateFlow()

    private fun read(): Catalog = try {
        prefs.getString("json", null)?.let { gson.fromJson(it, Catalog::class.java)?.sanitized() } ?: Catalog()
    } catch (_: Exception) {
        Catalog()
    }

    fun cachedUserKey(): String = prefs.getString(KEY_USER_KEY, "").orEmpty()

    fun setCachedUserKey(key: String) {
        prefs.edit().putString(KEY_USER_KEY, key).apply()
    }

    /** Descarga y guarda el catálogo aprovechando ETag (HTTP 304 si no cambió). */
    suspend fun refreshWithStatus(api: ApiClient): ApiResult<Pair<Catalog, Boolean>> {
        val currentEtag = prefs.getString(KEY_ETAG, null)
        return when (val r = api.fetchCatalogConditional(currentEtag)) {
            is ApiResult.Fail -> r
            is ApiResult.Ok -> when (val payload = r.value) {
                is CatalogFetchResult.NotModified -> {
                    val syncedAt = System.currentTimeMillis()
                    prefs.edit().putLong(KEY_LAST_SYNC, syncedAt).apply()
                    _lastSyncAtMillis.value = syncedAt
                    ApiResult.Ok(_catalog.value to false)
                }
                is CatalogFetchResult.Modified -> try {
                    val parsed = (gson.fromJson(payload.body, Catalog::class.java) ?: Catalog()).sanitized()
                    val syncedAt = System.currentTimeMillis()
                    prefs.edit()
                        .putString("json", gson.toJson(parsed))
                        .putLong(KEY_LAST_SYNC, syncedAt)
                        .apply {
                            if (!payload.etag.isNullOrBlank()) putString(KEY_ETAG, payload.etag)
                            else remove(KEY_ETAG)
                        }
                        .apply()
                    _catalog.value = parsed
                    _lastSyncAtMillis.value = syncedAt
                    ApiResult.Ok(parsed to true)
                } catch (_: Exception) {
                    ApiResult.Fail(ApiResult.Kind.SERVER, "El catálogo recibido no tiene el formato esperado.")
                }
            }
        }
    }

    /** Descarga y guarda el catálogo. Devuelve el catálogo actual. */
    suspend fun refresh(api: ApiClient): ApiResult<Catalog> = when (val r = refreshWithStatus(api)) {
        is ApiResult.Fail -> r
        is ApiResult.Ok -> ApiResult.Ok(r.value.first)
    }

    fun updateRutinaActivaLocal(rutinaId: String, activa: Boolean) {
        val cur = _catalog.value
        if (cur.rutinasRecurrentes.isEmpty()) return
        val updated = cur.copy(
            rutinasRecurrentes = cur.rutinasRecurrentes.map { r ->
                if (r.id == rutinaId) r.copy(activa = activa) else r
            }
        )
        _catalog.value = updated
        prefs.edit().putString("json", gson.toJson(updated)).apply()
    }

    fun clear() {
        prefs.edit().clear().apply()
        _catalog.value = Catalog()
        _lastSyncAtMillis.value = 0L
    }

    companion object {
        private const val KEY_LAST_SYNC = "last_sync_at_ms"
        private const val KEY_USER_KEY = "cached_user_key"
        private const val KEY_ETAG = "catalog_etag"

        @Volatile
        private var instance: CatalogStore? = null

        fun get(context: Context): CatalogStore =
            instance ?: synchronized(this) {
                instance ?: CatalogStore(context).also { instance = it }
            }
    }
}
