package com.example.porciapp.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.ReceiptLong
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.example.porciapp.data.local.entities.CatGalponEntity
import com.example.porciapp.data.local.entities.CatHorarioEntity
import com.example.porciapp.data.local.entities.CatInsumoEntity
import com.example.porciapp.data.local.entities.CatLaborEntity
import com.example.porciapp.data.local.entities.CatOperarioEntity
import com.example.porciapp.data.local.entities.OperacionGastoEntity
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.CatalogChoiceItem
import com.example.porciapp.ui.components.DatabaseSelectorField
import com.example.porciapp.ui.components.ScheduleChipSelector
import com.example.porciapp.ui.components.SearchableCatalogBottomSheet
import com.example.porciapp.ui.components.TactileButton
import com.example.porciapp.ui.components.TactileCard
import com.example.porciapp.ui.components.toDecimalOrNull
import com.example.porciapp.ui.theme.*
import kotlinx.coroutines.delay
import java.text.SimpleDateFormat
import java.util.*

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FieldOperationsScreen(
    activeProfile: UserProfile,
    onBackClick: () -> Unit,
    onSaveRecord: (OperacionGastoEntity) -> Unit,
    registrosGuardados: List<OperacionGastoEntity> = emptyList(),
    galponesCatalog: List<CatGalponEntity> = emptyList(),
    laboresCatalog: List<CatLaborEntity> = emptyList(),
    horariosCatalog: List<CatHorarioEntity> = emptyList(),
    operariosCatalog: List<CatOperarioEntity> = emptyList(),
    insumosCatalog: List<CatInsumoEntity> = emptyList(),
    uiPrefs: WorkspaceUiPreferences = WorkspaceUiPreferences.defaultFor(activeProfile.rol),
    onSaveVentaCampo: (com.example.porciapp.data.repository.VentaCampoPayload) -> Unit = {},
    onEditRecord: (OperacionGastoEntity) -> Unit = {}
) {
    val context = LocalContext.current
    val catalogState by CatalogStore.get(context).catalog.collectAsState()
    val puedeVerCostos = activeProfile.rol.puedeVerCostos
    val puedeEditarRegistros = activeProfile.rol.puedeEditarRegistros
    val tipoCambio = 36.80

    // 0: Labor de Campo (todos), 2: Incidente (todos), 1: Gasto Menor (solo Admin)
    var selectedSectionTab by remember(puedeVerCostos) { mutableIntStateOf(0) }
    var editingRecord by remember { mutableStateOf<OperacionGastoEntity?>(null) }

    // Estados para Incidente de Campo (disponible para todos los roles)
    var incCategoria by remember { mutableStateOf("Sanitario / Síntoma") }
    var incSeveridad by remember { mutableStateOf("Media") }
    var incDescripcion by remember { mutableStateOf("") }
    var incObservaciones by remember { mutableStateOf("") }

    // Catálogos maestros desde PostgreSQL / SQLite
    val allLaboresCampo = remember(laboresCatalog, catalogState.labores, activeProfile.rol) {
        val raw = if (laboresCatalog.isNotEmpty()) {
            laboresCatalog
        } else {
            catalogState.labores.map {
                CatLaborEntity(
                    codigo = it.codigo,
                    nombre = it.nombre,
                    tipoRegistro = it.tipoRegistro,
                    categoria = it.categoria,
                    etapaSugerida = it.etapaSugerida,
                    galponSugerido = it.galponSugerido,
                    duracionSugerida = it.duracionSugerida,
                    tarifaReferenciaNio = it.tarifaReferenciaNio,
                    centroCostoCodigo = it.centroCostoCodigo,
                    rolSugerido = it.rolSugerido,
                    requiereInsumo = it.requiereInsumo
                )
            }
        }
        raw.filter {
            it.tipoRegistro == "LABOR_CAMPO" &&
                (activeProfile.rol != UserRole.OPERARIO || !it.rolSugerido.equals("Veterinario", ignoreCase = true))
        }
    }

    val gastosCatalog = remember(laboresCatalog, catalogState.labores) {
        val raw = if (laboresCatalog.isNotEmpty()) {
            laboresCatalog
        } else {
            catalogState.labores.map {
                CatLaborEntity(
                    codigo = it.codigo,
                    nombre = it.nombre,
                    tipoRegistro = it.tipoRegistro,
                    categoria = it.categoria,
                    etapaSugerida = it.etapaSugerida,
                    galponSugerido = it.galponSugerido,
                    duracionSugerida = it.duracionSugerida,
                    tarifaReferenciaNio = it.tarifaReferenciaNio,
                    centroCostoCodigo = it.centroCostoCodigo,
                    rolSugerido = it.rolSugerido,
                    requiereInsumo = it.requiereInsumo
                )
            }
        }
        raw.filter { it.tipoRegistro == "GASTO_OPERATIVO" }
    }

    val ubicacionesItems = remember(galponesCatalog, catalogState.galpones, catalogState.lotes) {
        val galpones = if (galponesCatalog.isNotEmpty()) {
            galponesCatalog.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.tipoSistema} • Cap. ${it.capacidad}",
                    badge = it.codigo,
                    category = "Galpones"
                )
            }
        } else {
            catalogState.galpones.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.tipoSistema} • Cap. ${it.capacidad}",
                    badge = it.codigo,
                    category = "Galpones"
                )
            }
        }
        val lotes = catalogState.lotes.map {
            val tag = "${it.codigo} · ${it.galpon.ifBlank { it.etapa }}"
            CatalogChoiceItem(
                id = tag,
                title = tag,
                subtitle = "${it.etapa} • ${it.animales} animales",
                badge = "LOTE",
                category = "Lotes Activos"
            )
        }
        galpones + lotes + listOf(
            CatalogChoiceItem(
                id = "General Granja",
                title = "General Granja",
                subtitle = "Toda la instalación y áreas comunes",
                badge = "GEN",
                category = "Áreas"
            )
        )
    }

    val turnosItems = remember(horariosCatalog, catalogState.horarios) {
        val raw = if (horariosCatalog.any { it.tipoHorario == "TURNO_JORNADA" }) {
            horariosCatalog.filter { it.tipoHorario == "TURNO_JORNADA" }.map {
                CatalogChoiceItem(
                    id = it.codigo,
                    title = it.nombre,
                    subtitle = "${it.horaInicio} - ${it.horaFin}".trim(' ', '-')
                )
            }
        } else {
            catalogState.horarios.filter { it.tipoHorario == "TURNO_JORNADA" }.map {
                CatalogChoiceItem(
                    id = it.codigo,
                    title = it.nombre,
                    subtitle = "${it.horaInicio} - ${it.horaFin}".trim(' ', '-')
                )
            }
        }
        raw.ifEmpty {
            listOf(
                CatalogChoiceItem("TUR-MAN", "Turno Mañana", "06:00 - 12:00"),
                CatalogChoiceItem("TUR-TAR", "Turno Tarde", "12:00 - 18:00")
            )
        }
    }

    val bioInsumosItems = remember(insumosCatalog, catalogState.insumosDetalle) {
        val list = if (insumosCatalog.any { it.categoriaCodigo in listOf("BIO", "KIT") }) {
            insumosCatalog.filter { it.categoriaCodigo in listOf("BIO", "KIT") }.map {
                CatalogChoiceItem(
                    id = it.sku,
                    title = it.nombre,
                    subtitle = "${it.stockActual.toInt()} ${it.unidadMedida} disp.",
                    badge = it.categoriaCodigo,
                    category = it.categoriaCodigo
                )
            }
        } else {
            catalogState.insumosDetalle.filter { it.categoriaCodigo in listOf("BIO", "KIT") }.map {
                CatalogChoiceItem(
                    id = it.sku,
                    title = it.nombre,
                    subtitle = "${it.stockActual.toInt()} ${it.unidadMedida} disp.",
                    badge = it.categoriaCodigo,
                    category = it.categoriaCodigo
                )
            }
        }
        list
    }

    val operariosItems = remember(operariosCatalog, catalogState.operarios, activeProfile) {
        val list = if (operariosCatalog.isNotEmpty()) {
            operariosCatalog.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.rol} • ${it.matricula.ifBlank { it.nombreUsuario }}",
                    badge = it.rol,
                    category = it.rol
                )
            }
        } else {
            catalogState.operarios.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.rol} • ${it.matricula.ifBlank { it.nombreUsuario }}",
                    badge = it.rol,
                    category = it.rol
                )
            }
        }
        if (list.any { it.title.equals(activeProfile.nombre, ignoreCase = true) }) {
            list
        } else {
            listOf(
                CatalogChoiceItem(
                    id = activeProfile.nombreCompleto,
                    title = activeProfile.nombre,
                    subtitle = "${activeProfile.cargo} • Sesión activa",
                    badge = activeProfile.rol.titulo,
                    category = activeProfile.rol.titulo
                )
            ) + list
        }
    }

    // Estados de Labor de Campo
    var selectedLaborCode by remember(allLaboresCampo) {
        mutableStateOf(allLaboresCampo.firstOrNull()?.codigo.orEmpty())
    }
    val selectedLaborObj = allLaboresCampo.firstOrNull { it.codigo == selectedLaborCode }

    var galponLoteLabor by remember(ubicacionesItems, uiPrefs.galponPredeterminado) {
        val pref = uiPrefs.galponPredeterminado.trim()
        val matched = if (pref.isNotBlank()) {
            ubicacionesItems.firstOrNull {
                it.id.contains(pref, ignoreCase = true) || it.badge.equals(pref, ignoreCase = true)
            }?.id
        } else null
        mutableStateOf(matched ?: ubicacionesItems.firstOrNull()?.id ?: "General Granja")
    }
    var selectedTurnoCode by remember(turnosItems, uiPrefs.turnoPredeterminado) {
        val match = turnosItems.firstOrNull { it.id.equals(uiPrefs.turnoPredeterminado, ignoreCase = true) }
        mutableStateOf(match?.id ?: turnosItems.firstOrNull()?.id.orEmpty())
    }
    var selectedResponsable by remember(activeProfile, operariosItems) {
        val match = operariosItems.firstOrNull { it.title.equals(activeProfile.nombre, ignoreCase = true) }
        mutableStateOf(match?.id ?: activeProfile.nombreCompleto)
    }
    var selectedInsumoSku by remember { mutableStateOf("") }
    var detalleLabor by remember { mutableStateOf("") }

    // Control de Limpieza, Desperdicio de Comida y Compuestos/Líquidos
    val esLaborLimpiezaPorNombre = remember(selectedLaborObj) {
        val t = "${selectedLaborObj?.nombre.orEmpty()} ${selectedLaborObj?.categoria.orEmpty()}".lowercase()
        listOf("limp", "lavad", "aseo", "desinf", "bioseg", "pediluv").any { t.contains(it) }
    }
    var incluirDetalleLimpiezaManual by remember { mutableStateOf(false) }
    val mostrarDetalleLimpieza = esLaborLimpiezaPorNombre || incluirDetalleLimpiezaManual
    var duracionMinutosTxt by remember { mutableStateOf("") }
    var cronometroCorriendo by remember { mutableStateOf(false) }
    var cronometroSegundos by remember { mutableIntStateOf(0) }
    var huboDesperdicioAlimento by remember { mutableStateOf(false) }
    var cantidadDesperdicioTxt by remember { mutableStateOf("") }
    var compuestosSeleccionados by remember { mutableStateOf(setOf<String>()) }
    var compuestosLimpiezaTxt by remember { mutableStateOf("") }

    LaunchedEffect(cronometroCorriendo) {
        while (cronometroCorriendo) {
            delay(1000L)
            cronometroSegundos += 1
        }
    }

    val duracionesJornal = remember {
        listOf(
            0.25 to "2h (0.25 j)",
            0.50 to "4h (0.5 j)",
            1.00 to "8h (1.0 j)",
            1.50 to "12h (1.5 j)"
        )
    }
    var jornalSeleccionado by remember { mutableDoubleStateOf(0.50) }
    var montoCordobasLabor by remember { mutableStateOf("") }
    var notasLabor by remember { mutableStateOf("") }

    // Estados de Gasto Menor (solo Administrador)
    var selectedGastoCode by remember(gastosCatalog) {
        mutableStateOf(gastosCatalog.firstOrNull()?.codigo.orEmpty())
    }
    var usarConceptoPersonalizado by remember { mutableStateOf(false) }
    var categoriaGasto by remember(gastosCatalog) {
        mutableStateOf(gastosCatalog.firstOrNull()?.categoria ?: "Mantenimiento")
    }
    var conceptoGasto by remember(gastosCatalog) {
        mutableStateOf(gastosCatalog.firstOrNull()?.nombre.orEmpty())
    }
    var galponLoteGasto by remember(ubicacionesItems, uiPrefs.galponPredeterminado) {
        val pref = uiPrefs.galponPredeterminado.trim()
        val matched = if (pref.isNotBlank()) {
            ubicacionesItems.firstOrNull {
                it.id.contains(pref, ignoreCase = true) || it.badge.equals(pref, ignoreCase = true)
            }?.id
        } else null
        mutableStateOf(matched ?: ubicacionesItems.firstOrNull()?.id ?: "Administración General")
    }
    var montoCordobasGasto by remember { mutableStateOf("") }
    var monedaGasto by remember { mutableStateOf("NIO") }
    var naturalezaGasto by remember { mutableStateOf("variable") } // "fijo" | "variable"
    var categoriaContable by remember { mutableStateOf("Compra No Planificada") }
    var esPlanificado by remember { mutableStateOf(false) }
    var aplicarGranjaGeneral by remember { mutableStateOf(false) }
    var numeroComprobante by remember { mutableStateOf("") }
    var notasGasto by remember { mutableStateOf("") }
    var showVentaCampoDialog by remember { mutableStateOf(false) }

    // Hojas modales desde BD
    var showLaborSheet by remember { mutableStateOf(false) }
    var showUbicacionLaborSheet by remember { mutableStateOf(false) }
    var showInsumoSheet by remember { mutableStateOf(false) }
    var showResponsableSheet by remember { mutableStateOf(false) }
    var showGastoSheet by remember { mutableStateOf(false) }
    var showUbicacionGastoSheet by remember { mutableStateOf(false) }

    val sdfDisplay = remember { SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.getDefault()) }

    Scaffold(
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(
                            text = if (puedeVerCostos) "Labores & Gastos de Campo" else "Labores de Campo",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = FieldOnSurface,
                            maxLines = 1,
                            overflow = androidx.compose.ui.text.style.TextOverflow.Ellipsis
                        )
                        Text(
                            text = if (puedeVerCostos)
                                "Turnos operativos, jornales y caja menor (C$ / USD)"
                            else
                                "Registro operativo del turno • ${activeProfile.nombre}",
                            style = MaterialTheme.typography.labelSmall,
                            color = FieldOnSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onBackClick) {
                        Icon(
                            imageVector = Icons.AutoMirrored.Filled.ArrowBack,
                            contentDescription = "Volver",
                            tint = FieldOnSurface
                        )
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = FieldSurfaceContainerLowest),
                actions = {
                    if (puedeVerCostos) {
                        Box(
                            modifier = Modifier
                                .padding(end = 12.dp)
                                .clip(RoundedCornerShape(6.dp))
                                .background(FieldPrimary.copy(alpha = 0.1f))
                                .border(BorderStroke(1.dp, FieldPrimary.copy(alpha = 0.4f)), RoundedCornerShape(6.dp))
                                .padding(horizontal = 8.dp, vertical = 4.dp)
                        ) {
                            Text(
                                text = "1 USD = 36.80 C$",
                                style = MaterialTheme.typography.labelSmall,
                                color = FieldPrimary,
                                fontWeight = FontWeight.Bold
                            )
                        }
                    }
                }
            )
        },
        containerColor = FieldBackground
    ) { innerPadding ->
        Box(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding),
            contentAlignment = Alignment.TopCenter
        ) {
            LazyColumn(
                modifier = Modifier
                    .widthIn(max = 640.dp)
                    .fillMaxSize(),
                contentPadding = PaddingValues(16.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
            item {
                val tabsList = buildList {
                    add(0 to "Labor / Jornal")
                    add(2 to "Incidente")
                    if (puedeVerCostos) add(1 to "Gasto Menor")
                }
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .clip(RoundedCornerShape(10.dp))
                        .background(FieldSurfaceContainerHigh)
                        .border(BorderStroke(1.dp, FieldOutlineVariant), RoundedCornerShape(10.dp))
                        .padding(4.dp)
                ) {
                    tabsList.forEach { (idx, label) ->
                        val selected = selectedSectionTab == idx
                        Box(
                            modifier = Modifier
                                .weight(1f)
                                .clip(RoundedCornerShape(8.dp))
                                .background(
                                    when {
                                        selected && idx == 2 -> Color(0xFFB45309)
                                        selected -> FieldPrimary
                                        else -> Color.Transparent
                                    }
                                )
                                .selectable(selected = selected, role = Role.Tab) { selectedSectionTab = idx }
                                .padding(vertical = 10.dp),
                            contentAlignment = Alignment.Center
                        ) {
                            Text(
                                text = label,
                                style = MaterialTheme.typography.labelLarge,
                                fontWeight = FontWeight.Bold,
                                color = if (selected) Color.White else FieldOnSurfaceVariant,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                    }
                }
            }

            if (selectedSectionTab == 0) {
                item {
                    val laborItems = remember(allLaboresCampo) {
                        allLaboresCampo.map { l ->
                            CatalogChoiceItem(
                                id = l.codigo,
                                title = l.nombre,
                                subtitle = listOfNotNull(
                                    l.etapaSugerida.takeIf { it.isNotBlank() },
                                    l.duracionSugerida.takeIf { it.isNotBlank() },
                                    if (l.requiereInsumo) "Requiere insumo" else null
                                ).joinToString(" • "),
                                badge = l.categoria,
                                category = l.categoria
                            )
                        }
                    }
                    val insumoSelectedItem = bioInsumosItems.firstOrNull { it.id == selectedInsumoSku }
                    val responsableSelectedItem = operariosItems.firstOrNull { it.id == selectedResponsable }
                    val turnoSelectedItem = turnosItems.firstOrNull { it.id == selectedTurnoCode }
                    val laborDisplayTitle = selectedLaborObj?.nombre.orEmpty()

                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                        Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(Icons.Default.Engineering, contentDescription = null, tint = FieldPrimary)
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "Registrar Labor Realizada",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldDarkBorder
                                )
                            }

                            if (allLaboresCampo.isNotEmpty()) {
                                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                    Text(
                                        text = "ACCESO RÁPIDO DEL TURNO (1-TAP):",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurfaceVariant
                                    )
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .horizontalScroll(rememberScrollState()),
                                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                                    ) {
                                        allLaboresCampo.take(6).forEach { labChip ->
                                            FilterChip(
                                                selected = selectedLaborCode == labChip.codigo,
                                                onClick = { selectedLaborCode = labChip.codigo },
                                                label = { Text(labChip.nombre, fontSize = 11.sp, fontWeight = FontWeight.SemiBold, maxLines = 1) }
                                            )
                                        }
                                    }
                                }
                            }

                            DatabaseSelectorField(
                                label = "1. LABOR DEL CATÁLOGO (BASE DE DATOS) *",
                                selectedTitle = laborDisplayTitle,
                                selectedSubtitle = selectedLaborObj?.let {
                                    "${it.categoria} • ${it.etapaSugerida.ifBlank { "General" }} • ${it.duracionSugerida}"
                                }.orEmpty(),
                                selectedBadge = selectedLaborObj?.categoria.orEmpty(),
                                placeholder = "Seleccionar labor estándar...",
                                leadingIcon = Icons.Default.Engineering,
                                onClick = { showLaborSheet = true }
                            )

                            DatabaseSelectorField(
                                label = "2. GALPÓN / LOTE DE EJECUCIÓN *",
                                selectedTitle = galponLoteLabor,
                                selectedSubtitle = ubicacionesItems.firstOrNull { it.id == galponLoteLabor }?.subtitle.orEmpty(),
                                selectedBadge = ubicacionesItems.firstOrNull { it.id == galponLoteLabor }?.badge.orEmpty(),
                                placeholder = "Seleccionar nave o lote...",
                                leadingIcon = Icons.Default.Apartment,
                                onClick = { showUbicacionLaborSheet = true }
                            )

                            ScheduleChipSelector(
                                label = "3. TURNO / HORARIO DE JORNADA *",
                                items = turnosItems,
                                selectedId = selectedTurnoCode,
                                onSelect = { selectedTurnoCode = it.id }
                            )

                            DatabaseSelectorField(
                                label = "4. OPERARIO / RESPONSABLE",
                                selectedTitle = responsableSelectedItem?.title ?: selectedResponsable,
                                selectedSubtitle = responsableSelectedItem?.subtitle ?: activeProfile.cargo,
                                selectedBadge = responsableSelectedItem?.badge ?: activeProfile.rol.titulo,
                                leadingIcon = Icons.Default.Badge,
                                compact = true,
                                enabled = activeProfile.rol != UserRole.OPERARIO || operariosItems.size > 1,
                                onClick = { showResponsableSheet = true }
                            )

                            if (selectedLaborObj?.requiereInsumo == true && bioInsumosItems.isNotEmpty()) {
                                DatabaseSelectorField(
                                    label = "5. INSUMO BIO / KIT UTILIZADO (OPCIONAL)",
                                    selectedTitle = insumoSelectedItem?.title.orEmpty(),
                                    selectedSubtitle = insumoSelectedItem?.subtitle.orEmpty(),
                                    selectedBadge = insumoSelectedItem?.badge.orEmpty(),
                                    placeholder = "Seleccionar insumo de inventario...",
                                    leadingIcon = Icons.Default.MedicalServices,
                                    compact = true,
                                    onClick = { showInsumoSheet = true }
                                )
                            }

                            Text(
                                text = "DURACIÓN DE LA LABOR:",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = FieldOnSurfaceVariant
                            )

                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                duracionesJornal.forEach { (valor, etiqueta) ->
                                    FilterChip(
                                        selected = jornalSeleccionado == valor,
                                        onClick = { jornalSeleccionado = valor },
                                        label = { Text(etiqueta) }
                                    )
                                }
                            }

                            OutlinedTextField(
                                value = detalleLabor,
                                onValueChange = { detalleLabor = it },
                                label = { Text("Detalle adicional (opcional)") },
                                placeholder = { Text("Ej. Lavado de 6 parideras...") },
                                singleLine = true,
                                modifier = Modifier.fillMaxWidth()
                            )

                            if (!esLaborLimpiezaPorNombre) {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clip(RoundedCornerShape(8.dp))
                                        .background(FieldSurfaceContainerHigh)
                                        .padding(horizontal = 10.dp, vertical = 4.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.SpaceBetween
                                ) {
                                    Text(
                                        text = "Incluir tiempo, desperdicio y químicos",
                                        style = MaterialTheme.typography.labelMedium,
                                        color = FieldOnSurface
                                    )
                                    Switch(
                                        checked = incluirDetalleLimpiezaManual,
                                        onCheckedChange = { incluirDetalleLimpiezaManual = it }
                                    )
                                }
                            }

                            if (mostrarDetalleLimpieza) {
                                Column(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clip(RoundedCornerShape(10.dp))
                                        .background(Color(0xFFE0F2FE).copy(alpha = 0.45f))
                                        .border(BorderStroke(1.dp, Color(0xFF0284C7).copy(alpha = 0.4f)), RoundedCornerShape(10.dp))
                                        .padding(12.dp),
                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    Row(verticalAlignment = Alignment.CenterVertically) {
                                        Icon(Icons.Default.CleaningServices, contentDescription = null, tint = Color(0xFF0369A1), modifier = Modifier.size(18.dp))
                                        Spacer(Modifier.width(6.dp))
                                        Text(
                                            text = "CONTROL DE LIMPIEZA & BIOSEGURIDAD",
                                            style = MaterialTheme.typography.labelMedium,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = Color(0xFF0369A1)
                                        )
                                    }

                                    // 1. Tiempo que tomó la limpieza + cronómetro
                                    Text(
                                        text = "Tiempo empleado en limpieza (minutos):",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurface
                                    )
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .horizontalScroll(rememberScrollState()),
                                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                                    ) {
                                        listOf(15, 30, 45, 60, 90, 120).forEach { mins ->
                                            FilterChip(
                                                selected = duracionMinutosTxt == mins.toString(),
                                                onClick = { duracionMinutosTxt = mins.toString() },
                                                label = { Text("$mins min", fontSize = 11.sp, fontWeight = FontWeight.Bold) }
                                            )
                                        }
                                    }
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        OutlinedTextField(
                                            value = duracionMinutosTxt,
                                            onValueChange = { duracionMinutosTxt = it.filter { ch -> ch.isDigit() } },
                                            label = { Text("Minutos") },
                                            placeholder = { Text("Ej. 45") },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f)
                                        )
                                        val minsCrono = cronometroSegundos / 60
                                        val segCrono = cronometroSegundos % 60
                                        Column(horizontalAlignment = Alignment.End) {
                                            OutlinedButton(
                                                onClick = {
                                                    if (cronometroCorriendo) {
                                                        cronometroCorriendo = false
                                                        if (cronometroSegundos > 0) {
                                                            duracionMinutosTxt = ((cronometroSegundos + 59) / 60).coerceAtLeast(1).toString()
                                                        }
                                                    } else {
                                                        cronometroCorriendo = true
                                                    }
                                                },
                                                contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)
                                            ) {
                                                Icon(
                                                    if (cronometroCorriendo) Icons.Default.Stop else Icons.Default.Timer,
                                                    contentDescription = null,
                                                    modifier = Modifier.size(16.dp)
                                                )
                                                Spacer(Modifier.width(4.dp))
                                                Text(
                                                    text = if (cronometroCorriendo)
                                                        String.format(Locale.US, "%02d:%02d", minsCrono, segCrono)
                                                    else if (cronometroSegundos > 0)
                                                        String.format(Locale.US, "Seguir %02d:%02d", minsCrono, segCrono)
                                                    else "Cronómetro",
                                                    fontSize = 11.sp,
                                                    fontWeight = FontWeight.Bold
                                                )
                                            }
                                        }
                                    }

                                    // 2. Comida desperdiciada encontrada
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .clip(RoundedCornerShape(8.dp))
                                            .background(FieldSurfaceContainerLowest)
                                            .padding(horizontal = 10.dp, vertical = 4.dp),
                                        verticalAlignment = Alignment.CenterVertically,
                                        horizontalArrangement = Arrangement.SpaceBetween
                                    ) {
                                        Text(
                                            text = "¿Había comida desperdiciada?",
                                            style = MaterialTheme.typography.labelMedium,
                                            fontWeight = FontWeight.Bold,
                                            color = FieldOnSurface
                                        )
                                        Switch(
                                            checked = huboDesperdicioAlimento,
                                            onCheckedChange = {
                                                huboDesperdicioAlimento = it
                                                if (!it) cantidadDesperdicioTxt = ""
                                            }
                                        )
                                    }

                                    if (huboDesperdicioAlimento) {
                                        Row(
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .horizontalScroll(rememberScrollState()),
                                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                                        ) {
                                            listOf("0.5", "1", "2", "5", "10").forEach { kgOpt ->
                                                FilterChip(
                                                    selected = cantidadDesperdicioTxt == kgOpt,
                                                    onClick = { cantidadDesperdicioTxt = kgOpt },
                                                    label = { Text("$kgOpt Kg", fontSize = 11.sp, fontWeight = FontWeight.Bold) }
                                                )
                                            }
                                        }
                                        OutlinedTextField(
                                            value = cantidadDesperdicioTxt,
                                            onValueChange = { cantidadDesperdicioTxt = it },
                                            label = { Text("Cantidad de alimento desperdiciado (Kg) *") },
                                            placeholder = { Text("Ej. 2.5") },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                                            singleLine = true,
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                    }

                                    // 3. Compuestos o líquidos aplicados
                                    Text(
                                        text = "Compuestos / Líquidos aplicados en limpieza:",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurface
                                    )
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .horizontalScroll(rememberScrollState()),
                                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                                    ) {
                                        listOf("Detergente", "Cloro", "Desinfectante / Virkon", "Amonio Cuaternario", "Yodo", "Cal Viva", "Jabón Líquido").forEach { comp ->
                                            val sel = comp in compuestosSeleccionados
                                            FilterChip(
                                                selected = sel,
                                                onClick = {
                                                    compuestosSeleccionados = if (sel) compuestosSeleccionados - comp else compuestosSeleccionados + comp
                                                },
                                                label = { Text(comp, fontSize = 11.sp, fontWeight = FontWeight.SemiBold) }
                                            )
                                        }
                                    }
                                    OutlinedTextField(
                                        value = compuestosLimpiezaTxt,
                                        onValueChange = { compuestosLimpiezaTxt = it },
                                        label = { Text("Otros compuestos / dosis aplicada (ej. Cloro 200 ml)") },
                                        placeholder = { Text("Detergente 250 ml, Desinfectante 150 ml...") },
                                        singleLine = true,
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                }
                            }

                            if (puedeVerCostos) {
                                val montoNum = montoCordobasLabor.toDecimalOrNull() ?: 0.0
                                OutlinedTextField(
                                    value = montoCordobasLabor,
                                    onValueChange = { montoCordobasLabor = it },
                                    label = { Text("Tarifa / Jornal en C$ (vacío = tarifa catálogo)") },
                                    placeholder = {
                                        val ref = selectedLaborObj?.tarifaReferenciaNio?.takeIf { it > 0.0 } ?: 320.0
                                        Text(String.format(Locale.US, "%.2f", ref))
                                    },
                                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                                    singleLine = true,
                                    supportingText = {
                                        val ref = selectedLaborObj?.tarifaReferenciaNio?.takeIf { it > 0.0 } ?: 320.0
                                        Text(
                                            if (montoNum > 0.0)
                                                "Equivalente: $${String.format(Locale.US, "%.2f", montoNum / tipoCambio)} USD"
                                            else
                                                "Tarifa referencia BD: C$ ${String.format(Locale.US, "%.2f", ref)} / jornal"
                                        )
                                    },
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }

                            OutlinedTextField(
                                value = notasLabor,
                                onValueChange = { notasLabor = it },
                                label = { Text("Observaciones de campo (opcional)") },
                                placeholder = { Text("Novedades en corrales, equipo, etc.") },
                                minLines = 2,
                                maxLines = 3,
                                modifier = Modifier.fillMaxWidth()
                            )

                            val canSaveLabor = laborDisplayTitle.isNotBlank() || detalleLabor.isNotBlank()
                            TactileButton(
                                text = "Guardar Labor en Turno",
                                icon = Icons.Default.CheckCircle,
                                enabled = canSaveLabor,
                                onClick = {
                                    val montoC = if (puedeVerCostos) {
                                        montoCordobasLabor.toDecimalOrNull()
                                            ?: selectedLaborObj?.tarifaReferenciaNio?.takeIf { it > 0.0 }
                                            ?: 0.0
                                    } else 0.0
                                    val baseNombre = laborDisplayTitle.ifBlank { "Labor de campo" }
                                    val conceptoFinal = if (detalleLabor.isNotBlank()) {
                                        "$baseNombre — ${detalleLabor.trim()}"
                                    } else {
                                        baseNombre
                                    }
                                    val durMinFinal = duracionMinutosTxt.toIntOrNull()
                                        ?: if (cronometroSegundos > 0) ((cronometroSegundos + 59) / 60).coerceAtLeast(1) else 0
                                    val despKgFinal = if (huboDesperdicioAlimento) (cantidadDesperdicioTxt.toDecimalOrNull() ?: 0.0) else 0.0
                                    val compuestosList = (compuestosSeleccionados.toList() +
                                        compuestosLimpiezaTxt.split(",").map { it.trim() }.filter { it.isNotBlank() }).distinct()
                                    val compuestosFinal = compuestosList.joinToString(", ")

                                    val notasFinales = listOfNotNull(
                                        turnoSelectedItem?.let { "Turno: ${it.title}" },
                                        insumoSelectedItem?.let { "Insumo: ${it.title} (${it.id})" },
                                        if (durMinFinal > 0) "Tiempo limpieza: $durMinFinal min" else null,
                                        if (huboDesperdicioAlimento || despKgFinal > 0.0) "Comida desperdiciada: ${String.format(Locale.US, "%.2f", despKgFinal)} Kg" else null,
                                        if (compuestosFinal.isNotBlank()) "Compuestos: $compuestosFinal" else null,
                                        notasLabor.trim().takeIf { it.isNotBlank() }
                                    ).joinToString(" • ")

                                    val entity = OperacionGastoEntity(
                                        tipoRegistro = "LABOR_CAMPO",
                                        concepto = conceptoFinal,
                                        categoria = selectedLaborObj?.categoria ?: "Mano de Obra",
                                        responsableNombre = selectedResponsable.ifBlank { activeProfile.nombreCompleto },
                                        galponLote = galponLoteLabor.ifBlank { "General Granja" },
                                        montoCordobas = montoC,
                                        montoDolares = if (montoC > 0.0) montoC / tipoCambio else 0.0,
                                        horasOJornal = jornalSeleccionado,
                                        fechaDisplay = sdfDisplay.format(Date()),
                                        observaciones = notasFinales,
                                        sincronizado = false,
                                        duracionMinutos = durMinFinal,
                                        huboDesperdicioAlimento = huboDesperdicioAlimento || despKgFinal > 0.0,
                                        cantidadDesperdicioKg = despKgFinal,
                                        compuestosLimpieza = compuestosFinal
                                    )
                                    onSaveRecord(entity)
                                    detalleLabor = ""
                                    montoCordobasLabor = ""
                                    notasLabor = ""
                                    selectedInsumoSku = ""
                                    duracionMinutosTxt = ""
                                    cronometroCorriendo = false
                                    cronometroSegundos = 0
                                    huboDesperdicioAlimento = false
                                    cantidadDesperdicioTxt = ""
                                    compuestosSeleccionados = emptySet()
                                    compuestosLimpiezaTxt = ""
                                    incluirDetalleLimpiezaManual = false
                                },
                                modifier = Modifier.fillMaxWidth()
                            )
                        }
                    }
                }
            } else if (selectedSectionTab == 2) {
                // Tab 2: Incidente de Campo (disponible para Operario, Veterinario y Admin)
                item {
                    val ubiLaborItem = ubicacionesItems.firstOrNull { it.id == galponLoteLabor }
                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                        Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(Icons.Default.Warning, contentDescription = null, tint = Color(0xFFB45309))
                                Spacer(modifier = Modifier.width(8.dp))
                                Column {
                                    Text(
                                        text = "Reportar Incidente de Campo",
                                        style = MaterialTheme.typography.titleMedium,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldDarkBorder
                                    )
                                    Text(
                                        text = "Síntomas clínicos, fallas de equipo, fugas o alertas",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant
                                    )
                                }
                            }

                            Text(
                                text = "TIPO DE INCIDENTE *",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = FieldOnSurfaceVariant
                            )
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                listOf("Sanitario / Síntoma", "Falla Equipo", "Bioseguridad", "Fuga / Pelea", "Otro").forEach { cat ->
                                    FilterChip(
                                        selected = incCategoria == cat,
                                        onClick = { incCategoria = cat },
                                        label = { Text(cat, fontSize = 11.sp, fontWeight = FontWeight.SemiBold) }
                                    )
                                }
                            }

                            Text(
                                text = "SEVERIDAD *",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = FieldOnSurfaceVariant
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                listOf("Media" to Color(0xFFB45309), "Alta / Urgente" to Color(0xFFB91C1C)).forEach { (sev, col) ->
                                    val selected = incSeveridad == sev
                                    FilterChip(
                                        selected = selected,
                                        onClick = { incSeveridad = sev },
                                        label = {
                                            Text(
                                                sev,
                                                fontWeight = FontWeight.Bold,
                                                color = if (selected) col else FieldOnSurfaceVariant
                                            )
                                        }
                                    )
                                }
                            }

                            DatabaseSelectorField(
                                label = "GALPÓN / CORRAL / ÁREA *",
                                selectedTitle = galponLoteLabor,
                                selectedSubtitle = ubiLaborItem?.subtitle.orEmpty(),
                                selectedBadge = ubiLaborItem?.badge.orEmpty(),
                                placeholder = "Seleccionar ubicación...",
                                leadingIcon = Icons.Default.Apartment,
                                onClick = { showUbicacionLaborSheet = true }
                            )

                            OutlinedTextField(
                                value = incDescripcion,
                                onValueChange = { incDescripcion = it },
                                label = { Text("¿Qué ocurrió? *") },
                                placeholder = { Text("Ej. Chupón dañado en corral 3 o cerda sin apetito...") },
                                minLines = 2,
                                maxLines = 3,
                                modifier = Modifier.fillMaxWidth()
                            )

                            OutlinedTextField(
                                value = incObservaciones,
                                onValueChange = { incObservaciones = it },
                                label = { Text("Acción inmediata / Detalles (opcional)") },
                                singleLine = true,
                                modifier = Modifier.fillMaxWidth()
                            )

                            TactileButton(
                                text = "Enviar Reporte de Incidente",
                                icon = Icons.Default.ReportProblem,
                                enabled = incDescripcion.trim().isNotEmpty(),
                                onClick = {
                                    val entity = OperacionGastoEntity(
                                        tipoRegistro = "INCIDENTE_CAMPO",
                                        concepto = incDescripcion.trim(),
                                        categoria = incCategoria,
                                        responsableNombre = activeProfile.nombreCompleto,
                                        galponLote = galponLoteLabor.ifBlank { "General Granja" },
                                        montoCordobas = 0.0,
                                        montoDolares = 0.0,
                                        horasOJornal = 0.0,
                                        fechaDisplay = sdfDisplay.format(Date()),
                                        observaciones = incObservaciones.trim(),
                                        sincronizado = false,
                                        naturalezaGasto = "variable",
                                        categoriaContable = incSeveridad,
                                        esPlanificado = false
                                    )
                                    onSaveRecord(entity)
                                    incDescripcion = ""
                                    incObservaciones = ""
                                },
                                modifier = Modifier.fillMaxWidth()
                            )
                        }
                    }
                }
            } else {
                // Tab 1: Gasto Menor (exclusivo Administrador)
                item {
                    val selectedGastoObj = gastosCatalog.firstOrNull { it.codigo == selectedGastoCode }
                    val ubiGastoItem = ubicacionesItems.firstOrNull { it.id == galponLoteGasto }
                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                        Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Icon(Icons.AutoMirrored.Filled.ReceiptLong, contentDescription = null, tint = FieldSecondary)
                                    Spacer(modifier = Modifier.width(8.dp))
                                    Text(
                                        text = "Contabilidad & Gasto Operativo",
                                        style = MaterialTheme.typography.titleMedium,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldDarkBorder
                                    )
                                }
                                OutlinedButton(
                                    onClick = { showVentaCampoDialog = true },
                                    shape = RoundedCornerShape(8.dp),
                                    contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp)
                                ) {
                                    Icon(Icons.Default.PointOfSale, contentDescription = null, modifier = Modifier.size(16.dp), tint = FieldPrimary)
                                    Spacer(Modifier.width(4.dp))
                                    Text("Venta Lote", fontSize = 11.sp, fontWeight = FontWeight.Bold, color = FieldPrimary)
                                }
                            }

                            // Selector visual: Fijo / Estático vs Variable / No Planificado
                            Text(
                                text = "NATURALEZA CONTABLE DEL GASTO *",
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = FieldOnSurfaceVariant
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                val esFijo = naturalezaGasto == "fijo"
                                listOf(
                                    Triple("fijo", "Fijo / Estático", "Servicios, planilla, alquiler"),
                                    Triple("variable", "Variable / Imprevisto", "Compras no planificadas, extras")
                                ).forEach { (clave, tit, sub) ->
                                    val selected = naturalezaGasto == clave
                                    val accent = if (clave == "fijo") Color(0xFF3730A3) else Color(0xFFB45309)
                                    Column(
                                        modifier = Modifier
                                            .weight(1f)
                                            .clip(RoundedCornerShape(10.dp))
                                            .background(if (selected) accent.copy(alpha = 0.12f) else FieldSurfaceContainerLow)
                                            .border(
                                                BorderStroke(if (selected) 2.dp else 1.dp, if (selected) accent else FieldOutlineVariant),
                                                RoundedCornerShape(10.dp)
                                            )
                                            .clickable {
                                                naturalezaGasto = clave
                                                if (clave == "fijo") {
                                                    esPlanificado = true
                                                    categoriaContable = "Servicios Básicos"
                                                    categoriaGasto = "Servicios"
                                                } else {
                                                    esPlanificado = false
                                                    categoriaContable = "Compra No Planificada"
                                                    categoriaGasto = "Mantenimiento"
                                                }
                                            }
                                            .padding(10.dp)
                                    ) {
                                        Text(
                                            text = tit,
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = if (selected) accent else FieldOnSurface
                                        )
                                        Text(
                                            text = sub,
                                            style = MaterialTheme.typography.labelSmall,
                                            fontSize = 10.sp,
                                            color = FieldOnSurfaceVariant,
                                            maxLines = 2
                                        )
                                    }
                                }
                            }

                            val catsContables = if (naturalezaGasto == "fijo") {
                                listOf("Servicios Básicos", "Mano de Obra Fija", "Alquiler / Arriendo", "Internet / Comms", "Mantenimiento Preventivo")
                            } else {
                                listOf("Compra No Planificada", "Repuesto Emergencia", "Insumo Puntual", "Flete / Transporte", "Gasto Veterinario Extra")
                            }
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                catsContables.forEach { cat ->
                                    FilterChip(
                                        selected = categoriaContable == cat,
                                        onClick = { categoriaContable = cat },
                                        label = { Text(cat, fontSize = 11.sp) }
                                    )
                                }
                            }

                            DatabaseSelectorField(
                                label = "1. CONCEPTO DE GASTO (CATÁLOGO BD) *",
                                selectedTitle = if (!usarConceptoPersonalizado) selectedGastoObj?.nombre ?: conceptoGasto else "Otro concepto puntual",
                                selectedSubtitle = if (!usarConceptoPersonalizado && selectedGastoObj != null) {
                                    "${selectedGastoObj.categoria} • CC: ${selectedGastoObj.centroCostoCodigo.ifBlank { "General" }}"
                                } else {
                                    "Ingreso manual extraordinario"
                                },
                                selectedBadge = if (!usarConceptoPersonalizado) selectedGastoObj?.categoria ?: categoriaGasto else "MANUAL",
                                placeholder = "Seleccionar concepto de gasto...",
                                leadingIcon = Icons.AutoMirrored.Filled.ReceiptLong,
                                onClick = {
                                    usarConceptoPersonalizado = false
                                    showGastoSheet = true
                                }
                            )

                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clip(RoundedCornerShape(8.dp))
                                    .background(FieldSurfaceContainerHigh)
                                    .clickable { usarConceptoPersonalizado = !usarConceptoPersonalizado }
                                    .padding(horizontal = 10.dp, vertical = 6.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Text(
                                    text = "Otro concepto puntual (fuera de catálogo)",
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = FontWeight.SemiBold,
                                    color = FieldOnSurface
                                )
                                Switch(
                                    checked = usarConceptoPersonalizado,
                                    onCheckedChange = { usarConceptoPersonalizado = it }
                                )
                            }

                            if (usarConceptoPersonalizado) {
                                OutlinedTextField(
                                    value = conceptoGasto,
                                    onValueChange = { conceptoGasto = it },
                                    label = { Text("Concepto puntual del gasto *") },
                                    placeholder = { Text("Ej. Repuesto de emergencia...") },
                                    singleLine = true,
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }

                            DatabaseSelectorField(
                                label = "2. GALPÓN / CENTRO DE COSTO *",
                                selectedTitle = galponLoteGasto,
                                selectedSubtitle = ubiGastoItem?.subtitle.orEmpty(),
                                selectedBadge = ubiGastoItem?.badge.orEmpty(),
                                placeholder = "Seleccionar área o galpón...",
                                leadingIcon = Icons.Default.Apartment,
                                onClick = { showUbicacionGastoSheet = true }
                            )

                            val gastoNum = montoCordobasGasto.toDecimalOrNull() ?: 0.0
                            val montoNioCalc = if (monedaGasto == "USD") gastoNum * tipoCambio else gastoNum
                            val montoUsdCalc = if (monedaGasto == "USD") gastoNum else (gastoNum / tipoCambio)

                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                listOf("NIO" to "C$ Córdobas", "USD" to "$ USD").forEach { (cod, lbl) ->
                                    FilterChip(
                                        selected = monedaGasto == cod,
                                        onClick = { monedaGasto = cod },
                                        label = { Text(lbl, fontWeight = FontWeight.Bold) }
                                    )
                                }
                            }

                            OutlinedTextField(
                                value = montoCordobasGasto,
                                onValueChange = { montoCordobasGasto = it },
                                label = { Text(if (monedaGasto == "USD") "Monto en Dólares ($ USD) *" else "Monto en Córdobas (C$) *") },
                                placeholder = { Text("0.00") },
                                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                                singleLine = true,
                                supportingText = {
                                    Text(
                                        if (monedaGasto == "USD")
                                            "Equivalente: C$ ${String.format(Locale.US, "%.2f", montoNioCalc)} (TC 36.80)"
                                        else
                                            "Equivalente: $${String.format(Locale.US, "%.2f", montoUsdCalc)} USD (TC 36.80)"
                                    )
                                },
                                modifier = Modifier.fillMaxWidth()
                            )

                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clip(RoundedCornerShape(8.dp))
                                    .background(FieldSurfaceContainerHigh)
                                    .padding(horizontal = 10.dp, vertical = 4.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Text(
                                    text = "¿Estaba planificado en presupuesto?",
                                    style = MaterialTheme.typography.labelMedium,
                                    color = FieldOnSurface
                                )
                                Switch(
                                    checked = esPlanificado,
                                    onCheckedChange = { esPlanificado = it },
                                    enabled = naturalezaGasto != "fijo"
                                )
                            }

                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .clip(RoundedCornerShape(8.dp))
                                    .background(FieldSurfaceContainerHigh)
                                    .padding(horizontal = 10.dp, vertical = 4.dp),
                                verticalAlignment = Alignment.CenterVertically,
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Text(
                                    text = "Aplicar a Granja General (sin lote)",
                                    style = MaterialTheme.typography.labelMedium,
                                    color = FieldOnSurface
                                )
                                Switch(
                                    checked = aplicarGranjaGeneral,
                                    onCheckedChange = { aplicarGranjaGeneral = it }
                                )
                            }

                            OutlinedTextField(
                                value = numeroComprobante,
                                onValueChange = { numeroComprobante = it },
                                label = { Text("N° Recibo / Factura (opcional)") },
                                singleLine = true,
                                modifier = Modifier.fillMaxWidth()
                            )

                            OutlinedTextField(
                                value = notasGasto,
                                onValueChange = { notasGasto = it },
                                label = { Text("Observaciones (opcional)") },
                                minLines = 2,
                                maxLines = 3,
                                modifier = Modifier.fillMaxWidth()
                            )

                            val conceptoFinal = if (!usarConceptoPersonalizado) {
                                selectedGastoObj?.nombre ?: conceptoGasto.trim()
                            } else {
                                conceptoGasto.trim()
                            }
                            val categoriaFinal = if (!usarConceptoPersonalizado) {
                                selectedGastoObj?.categoria ?: categoriaGasto
                            } else {
                                categoriaGasto
                            }
                            val valido = conceptoFinal.isNotBlank() && (montoCordobasGasto.toDecimalOrNull() ?: 0.0) > 0.0
                            TactileButton(
                                text = "Registrar Gasto Bimonetario",
                                icon = Icons.Default.Payments,
                                enabled = valido,
                                onClick = {
                                    val montoRaw = montoCordobasGasto.toDecimalOrNull() ?: 0.0
                                    val montoNioFinal = if (monedaGasto == "USD") montoRaw * tipoCambio else montoRaw
                                    val montoUsdFinal = if (monedaGasto == "USD") montoRaw else (montoRaw / tipoCambio)
                                    val entity = OperacionGastoEntity(
                                        tipoRegistro = "GASTO_OPERATIVO",
                                        concepto = conceptoFinal,
                                        categoria = categoriaFinal,
                                        responsableNombre = activeProfile.nombreCompleto,
                                        galponLote = if (aplicarGranjaGeneral) "General Granja" else galponLoteGasto.ifBlank { "Administración General" },
                                        montoCordobas = montoNioFinal,
                                        montoDolares = montoUsdFinal,
                                        horasOJornal = 0.0,
                                        fechaDisplay = sdfDisplay.format(Date()),
                                        numeroComprobante = numeroComprobante.trim(),
                                        observaciones = notasGasto.trim(),
                                        sincronizado = false,
                                        naturalezaGasto = naturalezaGasto,
                                        categoriaContable = categoriaContable,
                                        esPlanificado = if (naturalezaGasto == "fijo") true else esPlanificado,
                                        aplicarGranjaGeneral = aplicarGranjaGeneral
                                    )
                                    onSaveRecord(entity)
                                    if (usarConceptoPersonalizado) conceptoGasto = ""
                                    montoCordobasGasto = ""
                                    numeroComprobante = ""
                                    notasGasto = ""
                                },
                                modifier = Modifier.fillMaxWidth()
                            )
                        }
                    }
                }
            }

            // Historial local reciente (oculta montos si !puedeVerCostos)
            item {
                Text(
                    text = if (puedeVerCostos) "MOVIMIENTOS RECIENTES EN DISPOSITIVO" else "MIS LABORES REGISTRADAS HOY",
                    style = MaterialTheme.typography.labelLarge,
                    fontWeight = FontWeight.ExtraBold,
                    color = FieldDarkBorder
                )
            }

            val registrosVisibles = registrosGuardados.filter {
                puedeVerCostos || it.tipoRegistro == "LABOR_CAMPO" || it.tipoRegistro == "MANO_OBRA" || it.tipoRegistro == "INCIDENTE_CAMPO"
            }

            if (registrosVisibles.isEmpty()) {
                item {
                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(12.dp),
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            Icon(Icons.Default.History, contentDescription = null, tint = FieldOutline)
                            Text(
                                text = "Aún no hay labores registradas en esta sesión.",
                                style = MaterialTheme.typography.bodySmall,
                                color = FieldOnSurfaceVariant
                            )
                        }
                    }
                }
            } else {
                items(registrosVisibles) { reg ->
                    val esLabor = reg.tipoRegistro == "LABOR_CAMPO" || reg.tipoRegistro == "MANO_OBRA"
                    val esIncidente = reg.tipoRegistro == "INCIDENTE_CAMPO"
                    val iconTint = when {
                        esIncidente -> Color(0xFFB45309)
                        esLabor -> FieldPrimary
                        else -> FieldSecondary
                    }
                    Card(
                        modifier = Modifier.fillMaxWidth(),
                        colors = CardDefaults.cardColors(containerColor = FieldSurfaceContainerLowest),
                        border = BorderStroke(1.dp, FieldOutlineVariant)
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(12.dp),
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
                                        .background(iconTint.copy(alpha = 0.15f)),
                                    contentAlignment = Alignment.Center
                                ) {
                                    Icon(
                                        imageVector = when {
                                            esIncidente -> Icons.Default.Warning
                                            esLabor -> Icons.Default.Engineering
                                            else -> Icons.Default.Receipt
                                        },
                                        contentDescription = null,
                                        tint = iconTint,
                                        modifier = Modifier.size(20.dp)
                                    )
                                }
                                Spacer(modifier = Modifier.width(10.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = reg.concepto,
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldOnSurface,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Text(
                                        text = "${reg.responsableNombre} • ${reg.galponLote}",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                        Text(
                                            text = reg.fechaDisplay,
                                            style = MaterialTheme.typography.labelSmall,
                                            color = FieldOutline
                                        )
                                        if (puedeVerCostos && !esLabor) {
                                            val esF = reg.naturalezaGasto.equals("fijo", true)
                                            val tagTxt = if (esF) "FIJO" else if (reg.esPlanificado) "VAR" else "IMPREVISTO"
                                            val tagCol = if (esF) Color(0xFF3730A3) else if (reg.esPlanificado) FieldPrimary else Color(0xFFB45309)
                                            Text(
                                                text = tagTxt,
                                                style = MaterialTheme.typography.labelSmall,
                                                fontSize = 9.sp,
                                                fontWeight = FontWeight.ExtraBold,
                                                color = tagCol,
                                                modifier = Modifier
                                                    .clip(RoundedCornerShape(4.dp))
                                                    .background(tagCol.copy(alpha = 0.12f))
                                                    .padding(horizontal = 5.dp, vertical = 1.dp)
                                            )
                                        }
                                    }
                                    if (reg.duracionMinutos > 0 || reg.huboDesperdicioAlimento || reg.cantidadDesperdicioKg > 0.0 || reg.compuestosLimpieza.isNotBlank()) {
                                        Row(
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .horizontalScroll(rememberScrollState())
                                                .padding(top = 3.dp),
                                            horizontalArrangement = Arrangement.spacedBy(5.dp)
                                        ) {
                                            if (reg.duracionMinutos > 0) {
                                                Text(
                                                    text = "${reg.duracionMinutos} min",
                                                    fontSize = 10.sp,
                                                    fontWeight = FontWeight.Bold,
                                                    color = Color(0xFF0369A1),
                                                    modifier = Modifier
                                                        .clip(RoundedCornerShape(4.dp))
                                                        .background(Color(0xFFE0F2FE))
                                                        .padding(horizontal = 5.dp, vertical = 1.dp)
                                                )
                                            }
                                            if (reg.huboDesperdicioAlimento || reg.cantidadDesperdicioKg > 0.0) {
                                                Text(
                                                    text = "Desperdicio: ${String.format(Locale.US, "%.1f", reg.cantidadDesperdicioKg)} Kg",
                                                    fontSize = 10.sp,
                                                    fontWeight = FontWeight.Bold,
                                                    color = Color(0xFFB45309),
                                                    modifier = Modifier
                                                        .clip(RoundedCornerShape(4.dp))
                                                        .background(Color(0xFFFEF3C7))
                                                        .padding(horizontal = 5.dp, vertical = 1.dp)
                                                )
                                            }
                                            if (reg.compuestosLimpieza.isNotBlank()) {
                                                Text(
                                                    text = reg.compuestosLimpieza,
                                                    fontSize = 10.sp,
                                                    fontWeight = FontWeight.SemiBold,
                                                    color = Color(0xFF0F766E),
                                                    maxLines = 1,
                                                    overflow = TextOverflow.Ellipsis,
                                                    modifier = Modifier
                                                        .clip(RoundedCornerShape(4.dp))
                                                        .background(Color(0xFFCCFBF1))
                                                        .padding(horizontal = 5.dp, vertical = 1.dp)
                                                )
                                            }
                                        }
                                    }
                                }
                            }

                            Spacer(modifier = Modifier.width(8.dp))
                            Column(horizontalAlignment = Alignment.End) {
                                if (puedeVerCostos && reg.montoCordobas > 0.0) {
                                    Text(
                                        text = "C$ ${String.format(Locale.US, "%.2f", reg.montoCordobas)}",
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Black,
                                        color = FieldOnSurface
                                    )
                                    Text(
                                        text = "$${String.format(Locale.US, "%.2f", reg.montoDolares)} USD",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldPrimary
                                    )
                                } else if (esLabor) {
                                    Text(
                                        text = "${String.format(Locale.US, "%.2f", reg.horasOJornal)} j",
                                        style = MaterialTheme.typography.bodyMedium,
                                        fontWeight = FontWeight.Black,
                                        color = FieldPrimary
                                    )
                                    Text(
                                        text = "Jornada",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = FieldOnSurfaceVariant
                                    )
                                }
                                Spacer(modifier = Modifier.height(2.dp))
                                Box(
                                    modifier = Modifier
                                        .clip(RoundedCornerShape(4.dp))
                                        .background(
                                            if (reg.sincronizado) FieldGreenPositive.copy(alpha = 0.15f)
                                            else FieldWarning.copy(alpha = 0.15f)
                                        )
                                        .padding(horizontal = 5.dp, vertical = 2.dp)
                                ) {
                                    Text(
                                        text = if (reg.sincronizado) "Sincronizado" else "Outbox",
                                        style = MaterialTheme.typography.labelSmall,
                                        fontSize = 10.sp,
                                        color = if (reg.sincronizado) FieldGreenPositive else FieldWarning,
                                        fontWeight = FontWeight.Bold
                                    )
                                }
                                if (puedeEditarRegistros) {
                                    Spacer(modifier = Modifier.height(4.dp))
                                    IconButton(
                                        onClick = { editingRecord = reg },
                                        modifier = Modifier.size(26.dp)
                                    ) {
                                        Icon(
                                            imageVector = Icons.Default.Edit,
                                            contentDescription = "Editar registro (Solo Admin)",
                                            tint = FieldPrimary,
                                            modifier = Modifier.size(16.dp)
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

    if (showLaborSheet) {
        val laborItems = allLaboresCampo.map { l ->
            CatalogChoiceItem(
                id = l.codigo,
                title = l.nombre,
                subtitle = listOfNotNull(
                    l.etapaSugerida.takeIf { it.isNotBlank() },
                    l.duracionSugerida.takeIf { it.isNotBlank() },
                    l.galponSugerido.takeIf { it.isNotBlank() }
                ).joinToString(" • "),
                badge = l.categoria,
                category = l.categoria
            )
        }
        SearchableCatalogBottomSheet(
            title = "Catálogo de Labores de Campo",
            subtitle = "Actividades estandarizadas por área y rol",
            items = laborItems,
            selectedId = selectedLaborCode,
            categories = laborItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            emptyMessage = "Sincroniza el catálogo para descargar labores.",
            onSelect = { item ->
                selectedLaborCode = item.id
                val l = allLaboresCampo.firstOrNull { it.codigo == item.id }
                if (l != null) {
                    jornalSeleccionado = when {
                        l.duracionSugerida.contains("0.25") || l.duracionSugerida.contains("2h") -> 0.25
                        l.duracionSugerida.contains("1.0") || l.duracionSugerida.contains("8h") -> 1.0
                        l.duracionSugerida.contains("1.5") || l.duracionSugerida.contains("12h") -> 1.5
                        else -> 0.50
                    }
                    if (galponLoteLabor.isBlank() && l.galponSugerido.isNotBlank()) {
                        galponLoteLabor = ubicacionesItems.firstOrNull {
                            it.id.contains(l.galponSugerido, ignoreCase = true)
                        }?.id ?: l.galponSugerido
                    }
                    if (!l.requiereInsumo) {
                        selectedInsumoSku = ""
                    }
                }
                showLaborSheet = false
            },
            onDismiss = { showLaborSheet = false }
        )
    }

    if (showUbicacionLaborSheet) {
        SearchableCatalogBottomSheet(
            title = "Galpón / Lote de Ejecución",
            subtitle = "Galpones y lotes activos sincronizados",
            items = ubicacionesItems,
            selectedId = galponLoteLabor,
            categories = ubicacionesItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            onSelect = { item ->
                galponLoteLabor = item.id
                showUbicacionLaborSheet = false
            },
            onDismiss = { showUbicacionLaborSheet = false }
        )
    }

    if (showInsumoSheet) {
        SearchableCatalogBottomSheet(
            title = "Insumos de Bioseguridad / Kit",
            subtitle = "Insumos registrados en bodega (BIO / KIT)",
            items = bioInsumosItems,
            selectedId = selectedInsumoSku,
            categories = bioInsumosItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            onSelect = { item ->
                selectedInsumoSku = item.id
                showInsumoSheet = false
            },
            onDismiss = { showInsumoSheet = false }
        )
    }

    if (showResponsableSheet) {
        SearchableCatalogBottomSheet(
            title = "Operario / Técnico Responsable",
            subtitle = "Personal registrado en base de datos",
            items = operariosItems,
            selectedId = selectedResponsable,
            categories = operariosItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            onSelect = { item ->
                selectedResponsable = item.id
                showResponsableSheet = false
            },
            onDismiss = { showResponsableSheet = false }
        )
    }

    if (showGastoSheet) {
        val gastoItems = gastosCatalog.map { g ->
            CatalogChoiceItem(
                id = g.codigo,
                title = g.nombre,
                subtitle = "CC: ${g.centroCostoCodigo.ifBlank { "General" }} • Ref: C$ ${String.format(Locale.US, "%.2f", g.tarifaReferenciaNio)}",
                badge = g.categoria,
                category = g.categoria
            )
        }
        SearchableCatalogBottomSheet(
            title = "Catálogo de Conceptos de Gasto",
            subtitle = "Centros de costo y rubros aprobados",
            items = gastoItems,
            selectedId = selectedGastoCode,
            categories = gastoItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            emptyMessage = "Sincroniza el catálogo o activa 'Otro concepto puntual'.",
            onSelect = { item ->
                selectedGastoCode = item.id
                val g = gastosCatalog.firstOrNull { it.codigo == item.id }
                if (g != null) {
                    conceptoGasto = g.nombre
                    categoriaGasto = g.categoria
                    if (montoCordobasGasto.isBlank() && g.tarifaReferenciaNio > 0.0) {
                        montoCordobasGasto = String.format(Locale.US, "%.2f", g.tarifaReferenciaNio)
                    }
                }
                showGastoSheet = false
            },
            onDismiss = { showGastoSheet = false }
        )
    }

    if (showUbicacionGastoSheet) {
        val adminArea = listOf(
            CatalogChoiceItem(
                id = "Administración General",
                title = "Administración General",
                subtitle = "Gastos administrativos centrales de granja",
                badge = "ADM",
                category = "Áreas"
            )
        ) + ubicacionesItems
        SearchableCatalogBottomSheet(
            title = "Imputar Gasto a Galpón / Área",
            subtitle = "Centro de costo operativo",
            items = adminArea,
            selectedId = galponLoteGasto,
            categories = adminArea.map { it.category }.filter { it.isNotBlank() }.distinct(),
            onSelect = { item ->
                galponLoteGasto = item.id
                showUbicacionGastoSheet = false
            },
            onDismiss = { showUbicacionGastoSheet = false }
        )
    }

    if (showVentaCampoDialog && puedeVerCostos) {
        val lotesDisp = catalogState.lotes
        var loteSel by remember { mutableStateOf(lotesDisp.firstOrNull()?.codigo.orEmpty()) }
        var comprador by remember { mutableStateOf("") }
        var cabezasTxt by remember { mutableStateOf(lotesDisp.firstOrNull()?.animales?.toString() ?: "") }
        var pesoTxt by remember { mutableStateOf("") }
        var unidadPeso by remember { mutableStateOf("kg") }
        var monedaV by remember { mutableStateOf("NIO") }
        var precioTxt by remember { mutableStateOf("") }
        var descTxt by remember { mutableStateOf("0") }
        var cerrarLote by remember { mutableStateOf(true) }
        var obsVenta by remember { mutableStateOf("") }

        AlertDialog(
            onDismissRequest = { showVentaCampoDialog = false },
            title = { Text("Registrar Venta / Despacho", fontWeight = FontWeight.Bold) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (lotesDisp.isNotEmpty()) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            lotesDisp.forEach { l ->
                                FilterChip(
                                    selected = loteSel == l.codigo,
                                    onClick = {
                                        loteSel = l.codigo
                                        if (l.animales > 0) cabezasTxt = l.animales.toString()
                                    },
                                    label = { Text("${l.codigo} (${l.animales})") }
                                )
                            }
                        }
                    } else {
                        OutlinedTextField(
                            value = loteSel,
                            onValueChange = { loteSel = it },
                            label = { Text("Código Lote *") },
                            singleLine = true,
                            modifier = Modifier.fillMaxWidth()
                        )
                    }
                    OutlinedTextField(
                        value = comprador,
                        onValueChange = { comprador = it },
                        label = { Text("Comprador / Matadero *") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = cabezasTxt,
                            onValueChange = { cabezasTxt = it },
                            label = { Text("Cabezas *") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        OutlinedTextField(
                            value = pesoTxt,
                            onValueChange = { pesoTxt = it },
                            label = { Text("Peso ($unidadPeso) *") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        listOf("kg" to "Kg", "lb" to "Lb").forEach { (u, lbl) ->
                            FilterChip(selected = unidadPeso == u, onClick = { unidadPeso = u }, label = { Text(lbl) })
                        }
                        listOf("NIO" to "C$", "USD" to "$").forEach { (m, lbl) ->
                            FilterChip(selected = monedaV == m, onClick = { monedaV = m }, label = { Text(lbl) })
                        }
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = precioTxt,
                            onValueChange = { precioTxt = it },
                            label = { Text("Precio/$unidadPeso ($monedaV) *") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        OutlinedTextField(
                            value = descTxt,
                            onValueChange = { descTxt = it },
                            label = { Text("Desc. Flete") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text("Cerrar lote y dar de baja cerdos", style = MaterialTheme.typography.labelSmall)
                        Switch(checked = cerrarLote, onCheckedChange = { cerrarLote = it })
                    }
                    OutlinedTextField(
                        value = obsVenta,
                        onValueChange = { obsVenta = it },
                        label = { Text("N° Boleta / Observaciones") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            },
            confirmButton = {
                val cab = cabezasTxt.toIntOrNull() ?: 0
                val pes = pesoTxt.toDecimalOrNull() ?: 0.0
                val pre = precioTxt.toDecimalOrNull() ?: 0.0
                val ok = loteSel.isNotBlank() && comprador.isNotBlank() && cab > 0 && pes > 0.0 && pre > 0.0
                Button(
                    enabled = ok,
                    onClick = {
                        onSaveVentaCampo(
                            com.example.porciapp.data.repository.VentaCampoPayload(
                                loteCodigo = loteSel.trim(),
                                clienteComprador = comprador.trim(),
                                cabezasVendidas = cab,
                                pesoTotal = pes,
                                unidadPeso = unidadPeso,
                                precioUnitario = pre,
                                moneda = monedaV,
                                descuentosTransporte = descTxt.toDecimalOrNull() ?: 0.0,
                                cerrarLote = cerrarLote,
                                observaciones = obsVenta.trim().ifBlank { null }
                            )
                        )
                        showVentaCampoDialog = false
                    }
                ) { Text("Guardar Venta") }
            },
            dismissButton = {
                TextButton(onClick = { showVentaCampoDialog = false }) { Text("Cancelar") }
            }
        )
    }

    if (puedeEditarRegistros && editingRecord != null) {
        val target = editingRecord!!
        var editConcepto by remember(target.id) { mutableStateOf(target.concepto) }
        var editCategoria by remember(target.id) { mutableStateOf(target.categoria) }
        var editGalpon by remember(target.id) { mutableStateOf(target.galponLote) }
        var editResp by remember(target.id) { mutableStateOf(target.responsableNombre) }
        var editHoras by remember(target.id) { mutableStateOf(if (target.horasOJornal > 0.0) target.horasOJornal.toString() else "") }
        var editMontoNio by remember(target.id) { mutableStateOf(if (target.montoCordobas > 0.0) String.format(Locale.US, "%.2f", target.montoCordobas) else "") }
        var editComprobante by remember(target.id) { mutableStateOf(target.numeroComprobante) }
        var editObs by remember(target.id) { mutableStateOf(target.observaciones) }
        var editNat by remember(target.id) { mutableStateOf(target.naturalezaGasto) }
        var editDurMin by remember(target.id) { mutableStateOf(if (target.duracionMinutos > 0) target.duracionMinutos.toString() else "") }
        var editDesp by remember(target.id) { mutableStateOf(target.huboDesperdicioAlimento || target.cantidadDesperdicioKg > 0.0) }
        var editDespKg by remember(target.id) { mutableStateOf(if (target.cantidadDesperdicioKg > 0.0) String.format(Locale.US, "%.2f", target.cantidadDesperdicioKg) else "") }
        var editCompuestos by remember(target.id) { mutableStateOf(target.compuestosLimpieza) }

        AlertDialog(
            onDismissRequest = { editingRecord = null },
            title = { Text("Editar Labor / Registro (Admin)", fontWeight = FontWeight.Bold) },
            text = {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    OutlinedTextField(
                        value = editConcepto,
                        onValueChange = { editConcepto = it },
                        label = { Text("Concepto / Labor *") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = editCategoria,
                        onValueChange = { editCategoria = it },
                        label = { Text("Categoría") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = editGalpon,
                        onValueChange = { editGalpon = it },
                        label = { Text("Galpón / Lote") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = editResp,
                        onValueChange = { editResp = it },
                        label = { Text("Responsable") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = editHoras,
                            onValueChange = { editHoras = it },
                            label = { Text("Jornales") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        OutlinedTextField(
                            value = editMontoNio,
                            onValueChange = { editMontoNio = it },
                            label = { Text("Monto (C$)") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        listOf("fijo" to "Fijo", "variable" to "Variable").forEach { (k, lbl) ->
                            FilterChip(selected = editNat.equals(k, true), onClick = { editNat = k }, label = { Text(lbl) })
                        }
                    }
                    OutlinedTextField(
                        value = editComprobante,
                        onValueChange = { editComprobante = it },
                        label = { Text("N° Comprobante / Factura") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedTextField(
                            value = editDurMin,
                            onValueChange = { editDurMin = it.filter { ch -> ch.isDigit() } },
                            label = { Text("Tiempo limpieza (min)") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        OutlinedTextField(
                            value = editDespKg,
                            onValueChange = {
                                editDespKg = it
                                if ((it.toDecimalOrNull() ?: 0.0) > 0.0) editDesp = true
                            },
                            label = { Text("Desperdicio (Kg)") },
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text("¿Hubo comida desperdiciada?", style = MaterialTheme.typography.labelSmall)
                        Switch(checked = editDesp, onCheckedChange = {
                            editDesp = it
                            if (!it) editDespKg = ""
                        })
                    }
                    OutlinedTextField(
                        value = editCompuestos,
                        onValueChange = { editCompuestos = it },
                        label = { Text("Compuestos / líquidos aplicados") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = editObs,
                        onValueChange = { editObs = it },
                        label = { Text("Observaciones") },
                        minLines = 2,
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            },
            confirmButton = {
                Button(
                    enabled = editConcepto.trim().isNotEmpty(),
                    onClick = {
                        val mNio = editMontoNio.toDecimalOrNull() ?: 0.0
                        val mUsd = if (mNio > 0.0) mNio / tipoCambio else 0.0
                        val durMinEd = editDurMin.toIntOrNull() ?: 0
                        val despKgEd = if (editDesp) (editDespKg.toDecimalOrNull() ?: 0.0) else 0.0
                        onEditRecord(
                            target.copy(
                                concepto = editConcepto.trim(),
                                categoria = editCategoria.trim().ifBlank { target.categoria },
                                galponLote = editGalpon.trim().ifBlank { target.galponLote },
                                responsableNombre = editResp.trim().ifBlank { target.responsableNombre },
                                horasOJornal = editHoras.toDecimalOrNull() ?: target.horasOJornal,
                                montoCordobas = mNio,
                                montoDolares = mUsd,
                                naturalezaGasto = editNat,
                                numeroComprobante = editComprobante.trim(),
                                observaciones = editObs.trim(),
                                duracionMinutos = durMinEd,
                                huboDesperdicioAlimento = editDesp || despKgEd > 0.0,
                                cantidadDesperdicioKg = despKgEd,
                                compuestosLimpieza = editCompuestos.trim(),
                                sincronizado = false
                            )
                        )
                        editingRecord = null
                    }
                ) { Text("Guardar Cambios") }
            },
            dismissButton = {
                TextButton(onClick = { editingRecord = null }) { Text("Cancelar") }
            }
        )
    }
}
