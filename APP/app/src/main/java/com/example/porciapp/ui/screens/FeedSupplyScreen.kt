package com.example.porciapp.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.platform.LocalContext
import com.example.porciapp.data.local.entities.CatGalponEntity
import com.example.porciapp.data.local.entities.CatHorarioEntity
import com.example.porciapp.data.local.entities.CatInsumoEntity
import com.example.porciapp.data.model.BarnLot
import com.example.porciapp.data.model.FeedMixComponent
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.*
import com.example.porciapp.ui.theme.*
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import java.util.Locale
import java.util.UUID
import kotlin.math.roundToInt

private data class FeedOptionItem(
    val sku: String,
    val nombre: String,
    val meta: String,
    val siloCodigo: String,
    val categoria: String,
    val costoUsd: Double,
    val calidad: String = "",
    val etapaDestino: String = "",
    val finAlimentacion: String = "",
    val diaInicioVida: Int = 0,
    val diaFinVida: Int = 0,
    val marca: String = "",
    val proveedorNombre: String = ""
) {
    fun rangoDiasTexto(): String = when {
        diaInicioVida <= 0 && diaFinVida <= 0 -> ""
        diaFinVida >= 900 -> "Día $diaInicioVida+ post-nac."
        diaFinVida > 0 -> "Día $diaInicioVida al $diaFinVida"
        else -> "Desde Día $diaInicioVida"
    }

    fun matchesLot(lot: BarnLot?): Boolean {
        if (lot == null) return false
        val finLot = lot.finProductivo.lowercase()
        val finAlim = finAlimentacion.lowercase()
        val finOk = when {
            finAlim.isBlank() || finAlim == "engorde_y_reproduccion" || finAlim == "general" -> true
            finLot == "reproduccion" -> finAlim == "reproduccion"
            else -> finAlim == "engorde"
        }
        if (!finOk) return false
        if (lot.edadPromedioDias > 0 && diaFinVida > 0 && lot.edadPromedioDias in diaInicioVida..diaFinVida) {
            return true
        }
        val etapaLot = lot.etapa.lowercase()
        return etapaDestino.isNotBlank() && etapaLot.isNotBlank() &&
            (etapaDestino.lowercase().contains(etapaLot) || etapaLot.contains(etapaDestino.lowercase().take(6)))
    }
}

private data class MixDraftRow(
    val uid: String = UUID.randomUUID().toString(),
    val feedName: String = "",
    val unit: String = "Sacos (25 kg)",
    val amountText: String = "1",
    val siloCodigo: String = "",
    val siloName: String = "Bolsas / Bodega Manual"
)

private fun convertFeedToKg(amount: Double, unit: String): Double = when (unit) {
    "Tn" -> amount * 1000.0
    "Bultos (40 kg)" -> amount * 40.0
    "Sacos (25 kg)" -> amount * 25.0
    "Lb" -> amount * 0.453592
    else -> amount
}

@Composable
fun FeedSupplyScreen(
    onBackClick: () -> Unit,
    activeProfile: UserProfile = UserProfile.defaultFor(UserRole.OPERARIO),
    galponesCatalog: List<CatGalponEntity> = emptyList(),
    insumosCatalog: List<CatInsumoEntity> = emptyList(),
    horariosCatalog: List<CatHorarioEntity> = emptyList(),
    uiPrefs: WorkspaceUiPreferences = WorkspaceUiPreferences.defaultFor(activeProfile.rol),
    isOnline: Boolean = true,
    onSaveRecord: (com.example.porciapp.data.model.FeedSupplyRecord) -> Unit = {},
    onSaveRecargaSilo: (com.example.porciapp.data.repository.RecargaSiloPayload) -> Unit = {}
) {
    val context = LocalContext.current
    val catalogState by CatalogStore.get(context).catalog.collectAsState()

    val galponesList = remember(galponesCatalog, catalogState.galpones, catalogState.lotes) {
        val base = when {
            galponesCatalog.isNotEmpty() -> galponesCatalog.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.tipoSistema} • Cap. ${it.capacidad}",
                    badge = it.codigo,
                    category = it.codigo
                )
            }
            catalogState.galpones.isNotEmpty() -> catalogState.galpones.map {
                CatalogChoiceItem(
                    id = it.nombre,
                    title = it.nombre,
                    subtitle = "${it.tipoSistema} • Cap. ${it.capacidad}",
                    badge = it.codigo,
                    category = it.codigo
                )
            }
            else -> catalogState.lotes.mapNotNull { l ->
                l.galpon.takeIf { it.isNotBlank() }?.let { g ->
                    CatalogChoiceItem(id = g, title = g, subtitle = "Galpón activo en catálogo")
                }
            }.distinctBy { it.id }
        }
        listOf(
            CatalogChoiceItem(
                id = "ALL",
                title = "Todos los galpones",
                subtitle = "Mostrar todos los lotes activos de la granja"
            )
        ) + base
    }

    var selectedGalponName by remember(uiPrefs.galponPredeterminado, galponesList) {
        val pref = uiPrefs.galponPredeterminado.trim()
        val matched = if (pref.isNotBlank()) {
            galponesList.firstOrNull {
                it.id != "ALL" && (it.id.equals(pref, ignoreCase = true) || it.badge.equals(pref, ignoreCase = true))
            }?.id
        } else null
        mutableStateOf(matched ?: "ALL")
    }

    val allCatalogLots = remember(catalogState.lotes) {
        catalogState.lotes.map { l ->
            BarnLot(
                id = l.codigo,
                galponNombre = l.galpon.ifBlank { "Galpón General" },
                loteNombre = l.codigo,
                etapa = l.etapa.ifBlank { "Engorde" },
                animalesCount = if (l.animales > 0) l.animales else 0,
                finProductivo = l.finProductivo.ifBlank { "engorde" },
                edadPromedioDias = l.edadPromedioDias
            )
        }
    }

    val availableLots = remember(allCatalogLots, selectedGalponName) {
        if (selectedGalponName == "ALL") {
            allCatalogLots
        } else {
            val filtered = allCatalogLots.filter { it.galponNombre.equals(selectedGalponName, ignoreCase = true) }
            filtered.ifEmpty { allCatalogLots }
        }
    }

    var showGalponSheet by remember { mutableStateOf(false) }
    var showLotSheet by remember { mutableStateOf(false) }
    var showFeedSheet by remember { mutableStateOf(false) }

    var selectedLotCode by remember(availableLots) {
        mutableStateOf(availableLots.firstOrNull()?.loteNombre.orEmpty())
    }
    val currentLot = availableLots.firstOrNull { it.loteNombre == selectedLotCode } ?: availableLots.firstOrNull()

    val availableFeeds = remember(insumosCatalog, catalogState.insumosDetalle, catalogState.alimentos) {
        fun isFeedCategory(code: String, catName: String, silo: String): Boolean {
            val c = code.uppercase()
            val n = catName.lowercase()
            return c in listOf("ALIM", "PRE", "CONC", "SUPL") ||
                n.contains("alimento") || n.contains("concentrado") ||
                n.contains("premezcla") || n.contains("suplement") ||
                silo.isNotBlank()
        }
        val fromRoom = insumosCatalog.filter { isFeedCategory(it.categoriaCodigo, it.categoriaNombre, it.siloCodigo) }
        val fromCatDet = catalogState.insumosDetalle.filter { isFeedCategory(it.categoriaCodigo, it.categoriaNombre, it.siloCodigo) }
        when {
            fromRoom.isNotEmpty() -> fromRoom.map {
                FeedOptionItem(
                    sku = it.sku,
                    nombre = it.nombre,
                    meta = "${it.stockActual.roundToInt()} ${it.unidadMedida.ifBlank { "Kg" }} disp.",
                    siloCodigo = it.siloCodigo,
                    categoria = it.categoriaNombre.ifBlank { it.categoriaCodigo },
                    costoUsd = it.costoUnitarioUsd,
                    calidad = it.calidadAlimento,
                    etapaDestino = it.etapaDestino,
                    finAlimentacion = it.finAlimentacion,
                    diaInicioVida = it.diaInicioVida,
                    diaFinVida = it.diaFinVida,
                    marca = it.marca,
                    proveedorNombre = it.proveedorNombre
                )
            }
            fromCatDet.isNotEmpty() -> fromCatDet.map {
                FeedOptionItem(
                    sku = it.sku,
                    nombre = it.nombre,
                    meta = "${it.stockActual.roundToInt()} ${it.unidadMedida.ifBlank { "Kg" }} disp.",
                    siloCodigo = it.siloCodigo,
                    categoria = it.categoriaNombre.ifBlank { it.categoriaCodigo },
                    costoUsd = it.costoUnitarioUsd,
                    calidad = it.calidadAlimento.orEmpty(),
                    etapaDestino = it.etapaDestino.orEmpty(),
                    finAlimentacion = it.finAlimentacion.orEmpty(),
                    diaInicioVida = it.diaInicioVida,
                    diaFinVida = it.diaFinVida,
                    marca = it.marca.orEmpty(),
                    proveedorNombre = it.proveedorNombre.orEmpty()
                )
            }
            else -> catalogState.alimentos.map {
                FeedOptionItem(
                    sku = it.nombre,
                    nombre = it.nombre,
                    meta = "${it.stock.roundToInt()} ${it.unidad.ifBlank { "Kg" }} disp.",
                    siloCodigo = "",
                    categoria = "ALIM",
                    costoUsd = 0.48
                )
            }
        }
    }

    var selectedFeedName by remember(availableFeeds) {
        mutableStateOf(availableFeeds.firstOrNull()?.nombre.orEmpty())
    }

    val recommendedFeed = remember(currentLot, availableFeeds) {
        if (currentLot == null) return@remember null
        availableFeeds.firstOrNull { it.matchesLot(currentLot) } ?: run {
            val etapaLower = currentLot.etapa.lowercase()
            availableFeeds.firstOrNull { item ->
                val n = item.nombre.lowercase()
                (etapaLower.contains("precebo") && (n.contains("precebo") || n.contains("pre inicio") || n.contains("iniciador"))) ||
                    (etapaLower.contains("crecimiento") && (n.contains("crecimiento") || n.contains("inicio") || n.contains("desarrollo"))) ||
                    (etapaLower.contains("engorde") && (n.contains("engorde") || n.contains("finalizador") || n.contains("desarrollo"))) ||
                    ((etapaLower.contains("maternidad") || etapaLower.contains("gestac")) && (n.contains("lact") || n.contains("gestac")))
            }
        }
    }

    // Auto-sugerir alimento según etapa y días de vida del lote seleccionado
    LaunchedEffect(recommendedFeed?.nombre) {
        if (recommendedFeed != null) {
            selectedFeedName = recommendedFeed.nombre
        }
    }

    val silosList = remember(catalogState.silos) {
        catalogState.silos.map { s ->
            Triple(s.codigo, s.nombre, "${s.pctOcupacion.toInt()}% • ${s.diasAutonomia}d autonomía")
        } + listOf(
            Triple("", "Bolsas / Bodega Manual", "Despacho directo de sacos")
        )
    }

    var selectedSiloCodigo by remember(silosList) {
        mutableStateOf(silosList.firstOrNull()?.first.orEmpty())
    }
    var selectedSiloName by remember(silosList) {
        mutableStateOf(silosList.firstOrNull()?.second ?: "Bolsas / Bodega Manual")
    }

    LaunchedEffect(selectedFeedName, availableFeeds, catalogState.silos) {
        val chosenFeed = availableFeeds.firstOrNull { it.nombre == selectedFeedName }
        val targetSiloCode = chosenFeed?.siloCodigo.orEmpty()
        val matchedSilo = when {
            targetSiloCode.isNotBlank() -> catalogState.silos.firstOrNull {
                it.codigo.equals(targetSiloCode, ignoreCase = true) ||
                    it.insumo.equals(selectedFeedName, ignoreCase = true)
            }
            selectedFeedName.isNotBlank() -> catalogState.silos.firstOrNull {
                it.insumo.equals(selectedFeedName, ignoreCase = true)
            }
            else -> null
        }
        if (matchedSilo != null) {
            selectedSiloCodigo = matchedSilo.codigo
            selectedSiloName = matchedSilo.nombre
        }
    }

    val tomaItems = remember(horariosCatalog, catalogState.horarios) {
        val list = if (horariosCatalog.any { it.tipoHorario == "TOMA_ALIMENTO" }) {
            horariosCatalog.filter { it.tipoHorario == "TOMA_ALIMENTO" }.map {
                CatalogChoiceItem(
                    id = it.codigo,
                    title = it.nombre,
                    subtitle = "${it.horaInicio} - ${it.horaFin}".trim(' ', '-')
                )
            }
        } else {
            catalogState.horarios.filter { it.tipoHorario == "TOMA_ALIMENTO" }.map {
                CatalogChoiceItem(
                    id = it.codigo,
                    title = it.nombre,
                    subtitle = "${it.horaInicio} - ${it.horaFin}".trim(' ', '-')
                )
            }
        }
        list.ifEmpty {
            listOf(
                CatalogChoiceItem(id = "TOMA-AM", title = "1ra Toma Mañana", subtitle = "06:30 - 08:30"),
                CatalogChoiceItem(id = "TOMA-PM", title = "2da Toma Tarde", subtitle = "14:30 - 16:30")
            )
        }
    }

    var selectedHorarioCodigo by remember(tomaItems, uiPrefs.turnoPredeterminado) {
        val pref = uiPrefs.turnoPredeterminado
        val match = tomaItems.firstOrNull { it.id.equals(pref, ignoreCase = true) }
            ?: when {
                pref.contains("TAR", ignoreCase = true) -> tomaItems.firstOrNull {
                    it.id.contains("PM", true) || it.title.contains("Tarde", true)
                }
                else -> tomaItems.firstOrNull()
            }
        mutableStateOf(match?.id ?: tomaItems.firstOrNull()?.id.orEmpty())
    }
    val selectedHorarioLabel = tomaItems.firstOrNull { it.id == selectedHorarioCodigo }?.title ?: selectedHorarioCodigo

    // Unidades de medida estandarizadas + Modo Mezcla (2+ alimentos / sacos)
    val unidadesDisponibles = listOf("Kg", "Tn", "Bultos (40 kg)", "Sacos (25 kg)")
    val unidadesMezcla = listOf("Kg", "Sacos (25 kg)", "Bultos (40 kg)", "Lb")
    var selectedUnit by remember { mutableStateOf("Kg") }
    var inputAmount by remember { mutableDoubleStateOf(250.0) }
    var isMixMode by remember { mutableStateOf(false) }
    var editingMixRowIndex by remember { mutableStateOf<Int?>(null) }

    fun findSiloForFeed(feedName: String): Pair<String, String> {
        val chosen = availableFeeds.firstOrNull { it.nombre == feedName }
        val targetSiloCode = chosen?.siloCodigo.orEmpty()
        val matched = when {
            targetSiloCode.isNotBlank() -> catalogState.silos.firstOrNull {
                it.codigo.equals(targetSiloCode, ignoreCase = true) ||
                    it.insumo.equals(feedName, ignoreCase = true)
            }
            feedName.isNotBlank() -> catalogState.silos.firstOrNull {
                it.insumo.equals(feedName, ignoreCase = true)
            }
            else -> null
        }
        return if (matched != null) matched.codigo to matched.nombre
        else "" to "Bolsas / Bodega Manual"
    }

    var mixRows by remember(availableFeeds) {
        val firstFeed = availableFeeds.firstOrNull()?.nombre.orEmpty()
        val secondFeed = availableFeeds.getOrNull(1)?.nombre ?: firstFeed
        val (s1Cod, s1Nom) = findSiloForFeed(firstFeed)
        val (s2Cod, s2Nom) = findSiloForFeed(secondFeed)
        mutableStateOf(
            listOf(
                MixDraftRow(feedName = firstFeed, unit = "Sacos (25 kg)", amountText = "1", siloCodigo = s1Cod, siloName = s1Nom),
                MixDraftRow(feedName = secondFeed, unit = "Sacos (25 kg)", amountText = "1", siloCodigo = s2Cod, siloName = s2Nom)
            )
        )
    }

    // Cálculo equivalente en Kg según la unidad de medida
    val totalEquivalentKg: Double = convertFeedToKg(inputAmount, selectedUnit)

    val validMixComponents = mixRows.mapNotNull { row ->
        val rawAmt = row.amountText.toDecimalOrNull() ?: 0.0
        val kg = convertFeedToKg(rawAmt, row.unit)
        if (row.feedName.isNotBlank() && kg > 0.0) {
            FeedMixComponent(
                tipoAlimento = row.feedName,
                siloCodigo = row.siloCodigo,
                siloOrigen = row.siloName,
                unidad = row.unit,
                cantidadUnidad = rawAmt,
                cantidadKg = kg
            )
        } else null
    }

    val effectiveTotalKg: Double = if (isMixMode) validMixComponents.sumOf { it.cantidadKg } else totalEquivalentKg

    val costoKiloUsd = availableFeeds.firstOrNull { it.nombre == selectedFeedName }
        ?.costoUsd?.takeIf { it > 0.0 } ?: 0.48
    val costoTotalEstimado = if (isMixMode) {
        validMixComponents.sumOf { comp ->
            val ck = availableFeeds.firstOrNull { it.nombre == comp.tipoAlimento }?.costoUsd?.takeIf { it > 0.0 } ?: 0.48
            comp.cantidadKg * ck
        }
    } else {
        totalEquivalentKg * costoKiloUsd
    }

    // Observation tags
    var comederoLimpio by remember { mutableStateOf(false) }
    var pocoApetito by remember { mutableStateOf(false) }
    var ajusteTolva by remember { mutableStateOf(false) }
    var additionalNotes by remember { mutableStateOf("") }

    var isSaving by remember { mutableStateOf(false) }
    var isSaved by remember { mutableStateOf(false) }
    var showRecargaSiloDialog by remember { mutableStateOf(false) }
    val coroutineScope = rememberCoroutineScope()

    val pigCount = currentLot?.animalesCount ?: 0
    val perPigRation = if (pigCount > 0) effectiveTotalKg / pigCount else 0.0
    val canSave = currentLot != null && if (isMixMode) validMixComponents.isNotEmpty() else (selectedFeedName.isNotBlank() && totalEquivalentKg > 0.0)

    Scaffold(
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        topBar = {
            Column {
                FieldTopBar(
                    title = "Suministro de Alimento",
                    subtitle = "REGISTRO DE RACIÓN & SILO",
                    onBackClick = onBackClick,
                    statusText = if (isOnline) "En línea" else "Sin internet",
                    statusIcon = if (isOnline) Icons.Default.CloudDone else Icons.Default.CloudOff
                )
                // Sub-banner de rol y operador
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .background(FieldSurfaceContainerHigh)
                        .border(BorderStroke(1.dp, FieldDarkBorder))
                        .padding(horizontal = 14.dp, vertical = 6.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Row(
                        modifier = Modifier.weight(1f, fill = false),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(
                            imageVector = Icons.Default.Engineering,
                            contentDescription = null,
                            tint = FieldPrimary,
                            modifier = Modifier.size(16.dp)
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(
                            text = "Operario: ${activeProfile.nombre}",
                            style = MaterialTheme.typography.labelSmall,
                            color = FieldOnSurface,
                            fontWeight = FontWeight.Bold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                    Spacer(modifier = Modifier.width(8.dp))
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        if (catalogState.silos.isNotEmpty()) {
                            TextButton(
                                onClick = { showRecargaSiloDialog = true },
                                contentPadding = PaddingValues(horizontal = 8.dp, vertical = 2.dp),
                                modifier = Modifier.height(26.dp)
                            ) {
                                Icon(Icons.Default.LocalShipping, contentDescription = null, modifier = Modifier.size(14.dp), tint = FieldPrimary)
                                Spacer(Modifier.width(4.dp))
                                Text("+ Recargar Silo", fontSize = 11.sp, fontWeight = FontWeight.Bold, color = FieldPrimary)
                            }
                        }
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(4.dp))
                                .background(FieldPrimaryContainer)
                                .padding(horizontal = 6.dp, vertical = 1.dp)
                        ) {
                            Text(
                                text = activeProfile.rol.titulo.uppercase(),
                                style = MaterialTheme.typography.labelSmall,
                                color = FieldOnPrimary,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1
                            )
                        }
                    }
                }
            }
        },
        bottomBar = {
            Surface(
                color = FieldSurfaceContainerHigh,
                modifier = Modifier
                    .fillMaxWidth()
                    .border(BorderStroke(2.dp, FieldDarkBorder))
            ) {
                Box(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 14.dp, vertical = 8.dp),
                    contentAlignment = Alignment.Center
                ) {
                    TactileButton(
                        enabled = canSave && !isSaving && !isSaved,
                        onClick = {
                            val lotToSave = currentLot ?: return@TactileButton
                            if (canSave && !isSaving && !isSaved) {
                                isSaving = true
                                coroutineScope.launch {
                                    val record = if (isMixMode) {
                                        val resumenMezcla = validMixComponents.joinToString(" + ") {
                                            "${it.tipoAlimento} (${String.format(Locale.US, "%.1f", it.cantidadKg)} Kg)"
                                        }
                                        val silosResumen = validMixComponents.map { it.siloOrigen.ifBlank { "Bodega" } }.distinct().joinToString(" + ")
                                        com.example.porciapp.data.model.FeedSupplyRecord(
                                            galponLote = lotToSave.galponNombre,
                                            loteNumero = lotToSave.loteNombre,
                                            animalesCount = lotToSave.animalesCount,
                                            tipoAlimento = "Mezcla: $resumenMezcla",
                                            siloOrigen = silosResumen,
                                            siloCodigo = validMixComponents.firstOrNull()?.siloCodigo.orEmpty(),
                                            horarioToma = selectedHorarioLabel,
                                            cantidadKg = effectiveTotalKg,
                                            fechaHora = "Hoy • $selectedHorarioLabel",
                                            operario = "${activeProfile.nombre} (${activeProfile.cargo})",
                                            notasConsumo = listOfNotNull(
                                                "Mezcla (${validMixComponents.size} alimentos)",
                                                if (comederoLimpio) "Comedero limpio" else null,
                                                if (pocoApetito) "Poco apetito" else null,
                                                if (ajusteTolva) "Ajuste tolva" else null,
                                                "Toma: $selectedHorarioLabel"
                                            ) + validMixComponents.map { "${it.tipoAlimento}: ${it.cantidadUnidad} ${it.unidad}" },
                                            observacionAdicional = additionalNotes,
                                            componentesMezcla = validMixComponents
                                        )
                                    } else {
                                        com.example.porciapp.data.model.FeedSupplyRecord(
                                            galponLote = lotToSave.galponNombre,
                                            loteNumero = lotToSave.loteNombre,
                                            animalesCount = lotToSave.animalesCount,
                                            tipoAlimento = selectedFeedName,
                                            siloOrigen = selectedSiloName,
                                            siloCodigo = selectedSiloCodigo,
                                            horarioToma = selectedHorarioLabel,
                                            cantidadKg = effectiveTotalKg,
                                            fechaHora = "Hoy • $selectedHorarioLabel",
                                            operario = "${activeProfile.nombre} (${activeProfile.cargo})",
                                            notasConsumo = listOfNotNull(
                                                if (comederoLimpio) "Comedero limpio" else null,
                                                if (pocoApetito) "Poco apetito" else null,
                                                if (ajusteTolva) "Ajuste tolva" else null,
                                                "Toma: $selectedHorarioLabel",
                                                "Unidad: $inputAmount $selectedUnit"
                                            ),
                                            observacionAdicional = additionalNotes
                                        )
                                    }
                                    delay(350)
                                    onSaveRecord(record)
                                    isSaving = false
                                    isSaved = true
                                    delay(450)
                                    onBackClick()
                                }
                            }
                        },
                        backgroundColor = when {
                            isSaved -> FieldSecondaryFixed
                            !canSave -> FieldSurfaceContainerHigh
                            else -> FieldOliveCTA
                        },
                        contentColor = FieldDarkBorder,
                        minHeight = 52.dp,
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Row(
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.Center
                        ) {
                            if (isSaving) {
                                CircularProgressIndicator(
                                    modifier = Modifier.size(22.dp),
                                    color = FieldPrimary,
                                    strokeWidth = 3.dp
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "Guardando ración...",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            } else if (isSaved) {
                                Icon(
                                    imageVector = Icons.Default.CheckCircle,
                                    contentDescription = null,
                                    tint = FieldPrimary,
                                    modifier = Modifier.size(24.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "¡Ración Guardada (${String.format("%.1f", effectiveTotalKg)} Kg)!",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            } else if (availableFeeds.isEmpty()) {
                                Icon(
                                    imageVector = Icons.Default.Inventory2,
                                    contentDescription = null,
                                    tint = FieldError,
                                    modifier = Modifier.size(22.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "Sin alimentos en inventario",
                                    style = MaterialTheme.typography.titleSmall,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldError,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            } else if (currentLot == null) {
                                Icon(
                                    imageVector = Icons.Default.SyncProblem,
                                    contentDescription = null,
                                    tint = FieldError,
                                    modifier = Modifier.size(22.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = "Sincroniza Lotes Activos para Guardar",
                                    style = MaterialTheme.typography.titleSmall,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldError,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            } else {
                                Icon(
                                    imageVector = Icons.Default.Save,
                                    contentDescription = null,
                                    tint = FieldDarkBorder,
                                    modifier = Modifier.size(22.dp)
                                )
                                Spacer(modifier = Modifier.width(8.dp))
                                Text(
                                    text = if (isMixMode)
                                        "Guardar Mezcla (${String.format("%.1f", effectiveTotalKg)} Kg)"
                                    else
                                        "Guardar Ración (${String.format("%.1f", effectiveTotalKg)} Kg)",
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldDarkBorder,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                    }
                }
            }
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
                    .fillMaxSize()
                    .padding(horizontal = 14.dp),
                contentPadding = PaddingValues(vertical = 12.dp),
                verticalArrangement = Arrangement.spacedBy(14.dp)
            ) {
            // 1. Advertencia de rol si no es Operario/Admin
            if (activeProfile.rol == UserRole.VETERINARIO) {
                item {
                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(8.dp))
                            .background(FieldSecondaryContainer.copy(alpha = 0.5f))
                            .border(BorderStroke(1.5.dp, FieldPrimary), RoundedCornerShape(8.dp))
                            .padding(10.dp)
                    ) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Icon(
                                imageVector = Icons.Default.Info,
                                contentDescription = null,
                                tint = FieldPrimary,
                                modifier = Modifier.size(20.dp)
                            )
                            Spacer(modifier = Modifier.width(8.dp))
                            Text(
                                text = "Registra el alimento que se reparte en cada corral y revisa cuánto queda en cada silo.",
                                style = MaterialTheme.typography.bodySmall,
                                color = FieldOnSurface
                            )
                        }
                    }
                }
            }

            // 2. Filtro de Galpón y Lote Destino (100% Base de Datos)
            item {
                val galponSelectedItem = galponesList.firstOrNull { it.id == selectedGalponName }
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    DatabaseSelectorField(
                        label = "FILTRAR POR GALPÓN / NAVE",
                        selectedTitle = galponSelectedItem?.title ?: "Todos los galpones",
                        selectedSubtitle = galponSelectedItem?.subtitle.orEmpty(),
                        selectedBadge = galponSelectedItem?.badge.orEmpty(),
                        leadingIcon = Icons.Default.Apartment,
                        compact = true,
                        onClick = { showGalponSheet = true }
                    )

                    if (currentLot == null) {
                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(RoundedCornerShape(10.dp))
                                .background(FieldErrorContainer.copy(alpha = 0.25f))
                                .border(BorderStroke(1.5.dp, FieldError), RoundedCornerShape(10.dp))
                                .padding(12.dp)
                        ) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Icon(
                                    imageVector = Icons.Default.WarningAmber,
                                    contentDescription = null,
                                    tint = FieldError,
                                    modifier = Modifier.size(22.dp)
                                )
                                Spacer(modifier = Modifier.width(10.dp))
                                Text(
                                    text = "Sincroniza el catálogo para cargar lotes activos desde la nube antes de dispensar alimento.",
                                    style = MaterialTheme.typography.bodySmall,
                                    fontWeight = FontWeight.SemiBold,
                                    color = FieldOnSurface
                                )
                            }
                        }
                    } else {
                        if (availableLots.size > 1) {
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(6.dp)
                            ) {
                                availableLots.take(8).forEach { lotChip ->
                                    FilterChip(
                                        selected = selectedLotCode == lotChip.loteNombre,
                                        onClick = { selectedLotCode = lotChip.loteNombre },
                                        label = {
                                            Text(
                                                text = "${lotChip.loteNombre} (${lotChip.animalesCount})",
                                                fontSize = 11.sp,
                                                fontWeight = FontWeight.Bold
                                            )
                                        }
                                    )
                                }
                            }
                        }
                        val lotAgeMeta = if (currentLot.edadPromedioDias > 0) " • ${currentLot.edadPromedioDias} días de vida" else ""
                        val finLabel = if (currentLot.finProductivo.equals("reproduccion", true)) "Cría / Reprod." else "Engorde"
                        DatabaseSelectorField(
                            label = "GALPÓN / LOTE DESTINO *",
                            selectedTitle = "${currentLot.galponNombre} • ${currentLot.loteNombre}",
                            selectedSubtitle = "${currentLot.etapa}$lotAgeMeta • ${currentLot.animalesCount} cerdos ($finLabel)",
                            selectedBadge = currentLot.etapa,
                            leadingIcon = Icons.Default.Store,
                            onClick = { showLotSheet = true }
                        )
                    }
                }
            }

            // 3. Tipo de Alimento (Alimento Único o Mezcla de 2+ Alimentos)
            item {
                val selectedFeedItem = availableFeeds.firstOrNull { it.nombre == selectedFeedName }
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Row(
                            modifier = Modifier.weight(1f),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Box(
                                modifier = Modifier
                                    .size(10.dp)
                                    .clip(RoundedCornerShape(2.dp))
                                    .background(FieldPrimary)
                            )
                            Spacer(modifier = Modifier.width(6.dp))
                            Text(
                                text = "ALIMENTO O MEZCLA",
                                style = MaterialTheme.typography.labelMedium,
                                color = FieldOnSurface,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(text = " *", color = FieldError, fontWeight = FontWeight.Bold)
                        }
                        Spacer(modifier = Modifier.width(8.dp))
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(4.dp))
                                .background(FieldPrimary)
                                .padding(horizontal = 6.dp, vertical = 2.dp)
                        ) {
                            Text(
                                text = "ETAPA: ${currentLot?.etapa ?: "Sin lote"}",
                                color = FieldSecondaryContainer,
                                fontSize = 10.sp,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1
                            )
                        }
                    }

                    // Selector de modo: 1 Alimento vs Compuesto / Mezcla de 2+ alimentos o sacos
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        listOf(false to "1 Alimento", true to "Mezcla (2+ Alimentos)").forEach { (mixFlag, lbl) ->
                            val selected = isMixMode == mixFlag
                            FilterChip(
                                selected = selected,
                                onClick = { isMixMode = mixFlag },
                                leadingIcon = {
                                    Icon(
                                        imageVector = if (mixFlag) Icons.Default.Blender else Icons.Default.Inventory2,
                                        contentDescription = null,
                                        modifier = Modifier.size(16.dp)
                                    )
                                },
                                label = { Text(lbl, fontWeight = FontWeight.Bold, fontSize = 12.sp) },
                                modifier = Modifier.weight(1f)
                            )
                        }
                    }

                    if (!isMixMode) {
                        if (recommendedFeed != null) {
                            Surface(
                                shape = RoundedCornerShape(12.dp),
                                color = FieldPrimaryContainer.copy(alpha = 0.14f),
                                border = BorderStroke(1.dp, FieldPrimary.copy(alpha = 0.45f)),
                                modifier = Modifier.fillMaxWidth()
                            ) {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .padding(horizontal = 12.dp, vertical = 10.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                    horizontalArrangement = Arrangement.SpaceBetween
                                ) {
                                    Column(modifier = Modifier.weight(1f)) {
                                        Text(
                                            text = "DIETA RECOMENDADA PARA ESTE LOTE",
                                            style = MaterialTheme.typography.labelSmall,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldPrimary
                                        )
                                        Text(
                                            text = recommendedFeed.nombre,
                                            style = MaterialTheme.typography.titleSmall,
                                            fontWeight = FontWeight.Bold,
                                            color = FieldOnSurface
                                        )
                                        val recDetalles = listOfNotNull(
                                            recommendedFeed.calidad.takeIf { it.isNotBlank() },
                                            recommendedFeed.etapaDestino.takeIf { it.isNotBlank() },
                                            recommendedFeed.rangoDiasTexto().takeIf { it.isNotBlank() },
                                            recommendedFeed.proveedorNombre.takeIf { it.isNotBlank() }
                                        ).joinToString(" • ")
                                        if (recDetalles.isNotBlank()) {
                                            Text(
                                                text = recDetalles,
                                                style = MaterialTheme.typography.labelSmall,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }
                                    }
                                    if (!selectedFeedName.equals(recommendedFeed.nombre, ignoreCase = true)) {
                                        Spacer(modifier = Modifier.width(8.dp))
                                        FilledTonalButton(
                                            onClick = { selectedFeedName = recommendedFeed.nombre },
                                            contentPadding = PaddingValues(horizontal = 10.dp, vertical = 4.dp),
                                            modifier = Modifier.height(32.dp)
                                        ) {
                                            Text("Usar", style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.Bold)
                                        }
                                    }
                                }
                            }
                        }

                        val subParts = listOfNotNull(
                            selectedFeedItem?.calidad?.takeIf { it.isNotBlank() },
                            selectedFeedItem?.etapaDestino?.takeIf { it.isNotBlank() },
                            selectedFeedItem?.rangoDiasTexto()?.takeIf { it.isNotBlank() },
                            selectedFeedItem?.meta?.takeIf { it.isNotBlank() },
                            listOfNotNull(
                                selectedFeedItem?.marca?.takeIf { it.isNotBlank() },
                                selectedFeedItem?.proveedorNombre?.takeIf { it.isNotBlank() }
                            ).joinToString(" / ").takeIf { it.isNotBlank() },
                            selectedFeedItem?.siloCodigo?.takeIf { it.isNotBlank() }?.let { "Silo: $it" }
                        ).joinToString(" • ")

                        DatabaseSelectorField(
                            label = "ALIMENTO POR ETAPA *",
                            selectedTitle = selectedFeedItem?.nombre ?: "",
                            selectedSubtitle = subParts,
                            selectedBadge = selectedFeedItem?.calidad?.ifBlank { selectedFeedItem.categoria } ?: "",
                            placeholder = "Elegir alimento...",
                            leadingIcon = Icons.Default.Inventory2,
                            enabled = availableFeeds.isNotEmpty(),
                            onClick = {
                                editingMixRowIndex = null
                                showFeedSheet = true
                            }
                        )
                    } else {
                        // Constructor dinámico de mezcla (2 o más ingredientes / sacos)
                        Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                            mixRows.forEachIndexed { idx, row ->
                                val feedMeta = availableFeeds.firstOrNull { it.nombre == row.feedName }
                                val rowAmt = row.amountText.toDecimalOrNull() ?: 0.0
                                val rowKg = convertFeedToKg(rowAmt, row.unit)
                                TactileCard(modifier = Modifier.fillMaxWidth()) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Text(
                                            text = "INGREDIENTE #${idx + 1}",
                                            style = MaterialTheme.typography.labelMedium,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldPrimary
                                        )
                                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                                            Text(
                                                text = "${String.format(Locale.US, "%.1f", rowKg)} Kg",
                                                style = MaterialTheme.typography.labelMedium,
                                                fontWeight = FontWeight.Black,
                                                color = FieldSecondary
                                            )
                                            if (mixRows.size > 2) {
                                                IconButton(
                                                    onClick = {
                                                        mixRows = mixRows.filterIndexed { i, _ -> i != idx }
                                                    },
                                                    modifier = Modifier.size(24.dp)
                                                ) {
                                                    Icon(Icons.Default.DeleteOutline, contentDescription = "Quitar", tint = FieldError, modifier = Modifier.size(18.dp))
                                                }
                                            }
                                        }
                                    }

                                    Spacer(modifier = Modifier.height(6.dp))
                                    DatabaseSelectorField(
                                        label = "ALIMENTO / SACO *",
                                        selectedTitle = row.feedName,
                                        selectedSubtitle = listOfNotNull(
                                            feedMeta?.meta?.takeIf { it.isNotBlank() },
                                            "Origen: ${row.siloName}"
                                        ).joinToString(" • "),
                                        selectedBadge = feedMeta?.categoria.orEmpty(),
                                        placeholder = "Elegir alimento del catálogo...",
                                        leadingIcon = Icons.Default.Inventory2,
                                        compact = true,
                                        enabled = availableFeeds.isNotEmpty(),
                                        onClick = {
                                            editingMixRowIndex = idx
                                            showFeedSheet = true
                                        }
                                    )

                                    Spacer(modifier = Modifier.height(8.dp))
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .horizontalScroll(rememberScrollState()),
                                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                                    ) {
                                        unidadesMezcla.forEach { u ->
                                            FilterChip(
                                                selected = row.unit == u,
                                                onClick = {
                                                    mixRows = mixRows.mapIndexed { i, r -> if (i == idx) r.copy(unit = u) else r }
                                                },
                                                label = { Text(u, fontSize = 11.sp, fontWeight = FontWeight.Bold) }
                                            )
                                        }
                                    }

                                    Spacer(modifier = Modifier.height(6.dp))
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.spacedBy(8.dp),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        OutlinedTextField(
                                            value = row.amountText,
                                            onValueChange = { txt ->
                                                mixRows = mixRows.mapIndexed { i, r -> if (i == idx) r.copy(amountText = txt) else r }
                                            },
                                            label = { Text("Cantidad (${row.unit})") },
                                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Decimal),
                                            singleLine = true,
                                            modifier = Modifier.weight(1f)
                                        )
                                        listOf(0.5 to "+0.5", 1.0 to "+1", 5.0 to "+5").forEach { (inc, lbl) ->
                                            QuickPill(
                                                text = lbl,
                                                onClick = {
                                                    val nextVal = (rowAmt + inc)
                                                    val nextTxt = if (nextVal % 1.0 == 0.0) nextVal.roundToInt().toString() else String.format(Locale.US, "%.1f", nextVal)
                                                    mixRows = mixRows.mapIndexed { i, r -> if (i == idx) r.copy(amountText = nextTxt) else r }
                                                }
                                            )
                                        }
                                    }

                                    if (catalogState.silos.isNotEmpty()) {
                                        Spacer(modifier = Modifier.height(6.dp))
                                        Row(
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .horizontalScroll(rememberScrollState()),
                                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                                        ) {
                                            silosList.forEach { (cod, nom, _) ->
                                                FilterChip(
                                                    selected = row.siloName == nom,
                                                    onClick = {
                                                        mixRows = mixRows.mapIndexed { i, r ->
                                                            if (i == idx) r.copy(siloCodigo = cod, siloName = nom) else r
                                                        }
                                                    },
                                                    label = { Text(nom, fontSize = 10.sp) }
                                                )
                                            }
                                        }
                                    }
                                }
                            }

                            OutlinedButton(
                                onClick = {
                                    val defFeed = availableFeeds.getOrNull(mixRows.size % availableFeeds.size.coerceAtLeast(1))?.nombre
                                        ?: availableFeeds.firstOrNull()?.nombre.orEmpty()
                                    val (sCod, sNom) = findSiloForFeed(defFeed)
                                    mixRows = mixRows + MixDraftRow(
                                        feedName = defFeed,
                                        unit = "Sacos (25 kg)",
                                        amountText = "1",
                                        siloCodigo = sCod,
                                        siloName = sNom
                                    )
                                },
                                modifier = Modifier.fillMaxWidth(),
                                shape = RoundedCornerShape(10.dp)
                            ) {
                                Icon(Icons.Default.AddCircleOutline, contentDescription = null, modifier = Modifier.size(18.dp))
                                Spacer(Modifier.width(6.dp))
                                Text("+ Agregar otro alimento a la mezcla", fontWeight = FontWeight.Bold)
                            }

                            // Tarjeta resumen porcentual de la mezcla
                            if (validMixComponents.isNotEmpty()) {
                                Box(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .clip(RoundedCornerShape(10.dp))
                                        .background(FieldSecondaryFixed.copy(alpha = 0.45f))
                                        .border(BorderStroke(1.5.dp, FieldPrimary), RoundedCornerShape(10.dp))
                                        .padding(10.dp)
                                ) {
                                    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween
                                        ) {
                                            Text("RESUMEN DE MEZCLA (${validMixComponents.size} ingredientes)", fontSize = 10.sp, fontWeight = FontWeight.ExtraBold, color = FieldPrimary)
                                            Text("${String.format(Locale.US, "%.1f", effectiveTotalKg)} Kg total", fontSize = 11.sp, fontWeight = FontWeight.Black, color = FieldDarkBorder)
                                        }
                                        validMixComponents.forEach { comp ->
                                            val pct = if (effectiveTotalKg > 0.0) (comp.cantidadKg * 100.0 / effectiveTotalKg) else 0.0
                                            Text(
                                                text = "• ${comp.tipoAlimento}: ${String.format(Locale.US, "%.1f", comp.cantidadKg)} Kg (${String.format(Locale.US, "%.0f", pct)}%) — ${comp.siloOrigen}",
                                                fontSize = 11.sp,
                                                color = FieldOnSurface
                                            )
                                        }
                                        if (perPigRation > 0.0) {
                                            Text(
                                                text = "Ración promedio: ${String.format(Locale.US, "%.2f", perPigRation)} Kg/cerdo",
                                                fontSize = 11.sp,
                                                fontWeight = FontWeight.Bold,
                                                color = FieldSecondary
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (availableFeeds.isEmpty()) {
                        Box(
                            modifier = Modifier
                                .fillMaxWidth()
                                .clip(RoundedCornerShape(10.dp))
                                .background(FieldOrangeWarning.copy(alpha = 0.16f))
                                .border(BorderStroke(1.dp, FieldOrangeWarning), RoundedCornerShape(10.dp))
                                .padding(10.dp)
                        ) {
                            Text(
                                text = "No hay alimentos registrados en el inventario todavía. Agrégalos desde la Web (/Inventario) y pulsa Sincronizar en Inicio.",
                                style = MaterialTheme.typography.bodySmall,
                                fontWeight = FontWeight.SemiBold,
                                color = FieldDarkBorder
                            )
                        }
                    }
                }
            }

            // 4. Horario / Toma Programada de Alimento
            item {
                ScheduleChipSelector(
                    label = "HORARIO / TOMA DE ALIMENTO *",
                    items = tomaItems,
                    selectedId = selectedHorarioCodigo,
                    onSelect = { selectedHorarioCodigo = it.id }
                )
            }

            // 5. Silo / Tolva de Origen y Unidad/Cantidad (modo 1 alimento)
            if (!isMixMode) {
                item {
                    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            modifier = Modifier
                                .size(10.dp)
                                .clip(RoundedCornerShape(2.dp))
                                .background(FieldPrimary)
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(
                            text = "SILO / TOLVA DE ORIGEN",
                            style = MaterialTheme.typography.labelMedium,
                            color = FieldOnSurface
                        )
                        Text(text = " *", color = FieldError, fontWeight = FontWeight.Bold)
                    }

                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        silosList.chunked(2).forEach { rowItems ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                rowItems.forEach { (codigo, name, sub) ->
                                    val isSelected = selectedSiloName == name
                                    Box(
                                        modifier = Modifier
                                            .weight(1f)
                                            .heightIn(min = 58.dp)
                                            .clip(RoundedCornerShape(8.dp))
                                            .background(if (isSelected) FieldPrimary else FieldSurfaceContainerHigh)
                                            .border(BorderStroke(2.dp, FieldDarkBorder), RoundedCornerShape(8.dp))
                                            .clickable {
                                                selectedSiloCodigo = codigo
                                                selectedSiloName = name
                                            }
                                            .padding(horizontal = 8.dp, vertical = 8.dp),
                                        contentAlignment = Alignment.Center
                                    ) {
                                        Column(
                                            horizontalAlignment = Alignment.CenterHorizontally,
                                            verticalArrangement = Arrangement.spacedBy(2.dp)
                                        ) {
                                            Text(
                                                text = name,
                                                fontSize = 12.sp,
                                                fontWeight = FontWeight.Bold,
                                                color = if (isSelected) FieldOnPrimary else FieldOnSurface,
                                                textAlign = TextAlign.Center,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                            Text(
                                                text = sub,
                                                fontSize = 10.sp,
                                                color = if (isSelected) FieldOnPrimary.copy(alpha = 0.85f) else FieldSecondary,
                                                fontWeight = if (isSelected) FontWeight.Normal else FontWeight.Bold,
                                                textAlign = TextAlign.Center,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                        }
                                    }
                                }
                                    if (rowItems.size == 1) {
                                        Spacer(modifier = Modifier.weight(1f))
                                    }
                                }
                            }
                        }
                    }
                }

                // 5b. UNIDAD DE MEDIDA Y CANTIDAD DISPENSADA
                item {
                    TactileCard(modifier = Modifier.fillMaxWidth()) {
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
                                imageVector = Icons.Default.Scale,
                                contentDescription = null,
                                tint = FieldPrimary,
                                modifier = Modifier.size(20.dp)
                            )
                            Spacer(modifier = Modifier.width(6.dp))
                            Text(
                                text = "UNIDAD DE MEDIDA & CANTIDAD",
                                style = MaterialTheme.typography.labelMedium,
                                color = FieldPrimary,
                                fontWeight = FontWeight.Bold,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        Spacer(modifier = Modifier.width(6.dp))
                        Box(
                            modifier = Modifier
                                .clip(RoundedCornerShape(4.dp))
                                .background(FieldSecondaryFixed)
                                .padding(horizontal = 6.dp, vertical = 2.dp)
                        ) {
                            Text(
                                text = "Conversión Automática",
                                fontSize = 10.sp,
                                fontWeight = FontWeight.Bold,
                                color = FieldPrimary,
                                maxLines = 1
                            )
                        }
                    }

                    Spacer(modifier = Modifier.height(10.dp))

                    // Selector de unidad de medida (Grilla 2x2 adaptable)
                    Text(
                        text = "Seleccione Unidad:",
                        style = MaterialTheme.typography.labelSmall,
                        color = FieldOnSurfaceVariant,
                        fontWeight = FontWeight.Bold
                    )
                    Spacer(modifier = Modifier.height(6.dp))

                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        unidadesDisponibles.chunked(2).forEach { unitRow ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                unitRow.forEach { unit ->
                                    val isSelected = selectedUnit == unit
                                    Box(
                                        modifier = Modifier
                                            .weight(1f)
                                            .heightIn(min = 46.dp)
                                            .clip(RoundedCornerShape(8.dp))
                                            .background(if (isSelected) FieldPrimaryContainer else FieldSurfaceContainerLowest)
                                            .border(BorderStroke(2.dp, FieldDarkBorder), RoundedCornerShape(8.dp))
                                            .clickable {
                                                selectedUnit = unit
                                                // Resetear cantidad razonable al cambiar de unidad
                                                inputAmount = when (unit) {
                                                    "Tn" -> 0.5
                                                    "Bultos (40 kg)" -> 6.0
                                                    "Sacos (25 kg)" -> 10.0
                                                    else -> 250.0
                                                }
                                            }
                                            .padding(horizontal = 8.dp, vertical = 6.dp),
                                        contentAlignment = Alignment.Center
                                    ) {
                                        Text(
                                            text = unit,
                                            fontSize = 12.sp,
                                            fontWeight = FontWeight.Bold,
                                            color = if (isSelected) FieldOnPrimary else FieldOnSurface,
                                            textAlign = TextAlign.Center,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis
                                        )
                                    }
                                }
                                if (unitRow.size == 1) {
                                    Spacer(modifier = Modifier.weight(1f))
                                }
                            }
                        }
                    }

                    Spacer(modifier = Modifier.height(14.dp))

                    // Stepper táctil adaptado a la unidad
                    val stepIncrement = when (selectedUnit) {
                        "Tn" -> 0.1
                        "Bultos (40 kg)" -> 1.0
                        "Sacos (25 kg)" -> 1.0
                        else -> 10.0
                    }
                    val shortUnit = when (selectedUnit) {
                        "Bultos (40 kg)" -> "bultos"
                        "Sacos (25 kg)" -> "sacos"
                        else -> selectedUnit
                    }

                    GloveFriendlyStepper(
                        valueText = if (selectedUnit == "Tn") String.format("%.1f", inputAmount) else inputAmount.roundToInt().toString(),
                        labelText = "Total $selectedUnit",
                        unitText = shortUnit,
                        onDecrement = {
                            if (inputAmount > stepIncrement) {
                                inputAmount = Math.max(stepIncrement, inputAmount - stepIncrement)
                            }
                        },
                        onIncrement = {
                            inputAmount += stepIncrement
                        },
                        decrementEnabled = inputAmount > stepIncrement
                    )

                    Spacer(modifier = Modifier.height(8.dp))

                    // Atajos rápidos según unidad
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        when (selectedUnit) {
                            "Tn" -> {
                                QuickPill(text = "+0.1 Tn", onClick = { inputAmount += 0.1 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+0.5 Tn", onClick = { inputAmount += 0.5 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+1.0 Tn", onClick = { inputAmount += 1.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "Cero", onClick = { inputAmount = 0.0 }, isReset = true, modifier = Modifier.weight(1f))
                            }
                            "Bultos (40 kg)" -> {
                                QuickPill(text = "+1", onClick = { inputAmount += 1.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+5", onClick = { inputAmount += 5.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+10", onClick = { inputAmount += 10.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "Cero", onClick = { inputAmount = 0.0 }, isReset = true, modifier = Modifier.weight(1f))
                            }
                            "Sacos (25 kg)" -> {
                                QuickPill(text = "+1", onClick = { inputAmount += 1.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+4", onClick = { inputAmount += 4.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+10", onClick = { inputAmount += 10.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "Cero", onClick = { inputAmount = 0.0 }, isReset = true, modifier = Modifier.weight(1f))
                            }
                            else -> {
                                QuickPill(text = "+10", onClick = { inputAmount += 10.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+50", onClick = { inputAmount += 50.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "+100", onClick = { inputAmount += 100.0 }, modifier = Modifier.weight(1f))
                                QuickPill(text = "Cero", onClick = { inputAmount = 0.0 }, isReset = true, modifier = Modifier.weight(1f))
                            }
                        }
                    }

                    Spacer(modifier = Modifier.height(10.dp))
                    HorizontalDivider(color = FieldOutlineVariant, thickness = 1.dp)
                    Spacer(modifier = Modifier.height(8.dp))

                    // Badge de Conversión Oficial en Kg e Imputación de Costo
                    Box(
                        modifier = Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(8.dp))
                            .background(FieldSurfaceContainerLowest)
                            .border(BorderStroke(1.5.dp, FieldDarkBorder), RoundedCornerShape(8.dp))
                            .padding(10.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = "EQUIVALENTE PARA BBDD:",
                                    fontSize = 10.sp,
                                    fontWeight = FontWeight.Bold,
                                    color = FieldOnSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                AnimatedDecimalCounterText(
                                    targetValue = effectiveTotalKg,
                                    suffix = " Kg",
                                    decimals = 1,
                                    style = MaterialTheme.typography.titleSmall.copy(
                                        fontWeight = FontWeight.ExtraBold,
                                        color = FieldPrimary
                                    )
                                )
                            }
                            Spacer(modifier = Modifier.width(8.dp))
                            if (activeProfile.rol.puedeVerCostos) {
                                Column(
                                    modifier = Modifier.weight(1f),
                                    horizontalAlignment = Alignment.End
                                ) {
                                    Text(
                                        text = "GASTO ESTIMADO LOTE:",
                                        fontSize = 10.sp,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldSecondary,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    AnimatedDecimalCounterText(
                                        targetValue = costoTotalEstimado,
                                        prefix = "$ ",
                                        suffix = " USD",
                                        decimals = 2,
                                        style = MaterialTheme.typography.titleSmall.copy(
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldOnSurface
                                        )
                                    )
                                }
                            } else {
                                Column(
                                    modifier = Modifier.weight(1f),
                                    horizontalAlignment = Alignment.End
                                ) {
                                    Text(
                                        text = "RACIÓN POR ANIMAL:",
                                        fontSize = 10.sp,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldSecondary,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    AnimatedDecimalCounterText(
                                        targetValue = perPigRation,
                                        suffix = " Kg/cerdo",
                                        decimals = 2,
                                        style = MaterialTheme.typography.titleSmall.copy(
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldOnSurface
                                        )
                                    )
                                }
                            }
                        }
                    }
                }
            }
            }

            // 6. Notas de Consumo en Galpón
            item {
                Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            modifier = Modifier
                                .size(10.dp)
                                .clip(RoundedCornerShape(2.dp))
                                .background(FieldSecondary)
                        )
                        Spacer(modifier = Modifier.width(6.dp))
                        Text(
                            text = "NOTAS DE CONSUMO EN GALPÓN",
                            style = MaterialTheme.typography.labelMedium,
                            color = FieldOnSurface
                        )
                    }

                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            FeedNoteToggleChip(
                                label = "Comedero limpio",
                                checked = comederoLimpio,
                                onToggle = { comederoLimpio = !comederoLimpio },
                                modifier = Modifier.weight(1f)
                            )
                            FeedNoteToggleChip(
                                label = "Poco apetito",
                                checked = pocoApetito,
                                onToggle = { pocoApetito = !pocoApetito },
                                modifier = Modifier.weight(1f)
                            )
                        }
                        FeedNoteToggleChip(
                            label = "Ajuste tolva / nivel",
                            checked = ajusteTolva,
                            onToggle = { ajusteTolva = !ajusteTolva },
                            modifier = Modifier.fillMaxWidth()
                        )
                    }

                    OutlinedTextField(
                        value = additionalNotes,
                        onValueChange = { additionalNotes = it },
                        modifier = Modifier
                            .fillMaxWidth()
                            .background(FieldSurfaceContainerLowest, RoundedCornerShape(8.dp)),
                        placeholder = {
                            Text(
                                text = "Observación adicional o número de comedero dañado...",
                                style = MaterialTheme.typography.bodyMedium,
                                color = FieldOutline
                            )
                        },
                        colors = OutlinedTextFieldDefaults.colors(
                            focusedBorderColor = FieldPrimary,
                            unfocusedBorderColor = FieldDarkBorder,
                            focusedContainerColor = FieldSurfaceContainerLowest,
                            unfocusedContainerColor = FieldSurfaceContainerLowest
                        ),
                        shape = RoundedCornerShape(8.dp)
                    )
                }
            }
        }
        }
    }

    // Hojas de Selección desde Base de Datos
    if (showGalponSheet) {
        SearchableCatalogBottomSheet(
            title = "Elegir Galpón",
            subtitle = "Galpones registrados en la granja",
            items = galponesList,
            selectedId = selectedGalponName,
            onSelect = { item ->
                selectedGalponName = item.id
                showGalponSheet = false
            },
            onDismiss = { showGalponSheet = false }
        )
    }

    if (showLotSheet) {
        val lotItems = availableLots.map { lot ->
            CatalogChoiceItem(
                id = lot.loteNombre,
                title = "${lot.galponNombre} • ${lot.loteNombre}",
                subtitle = "${lot.animalesCount} animales activos",
                badge = lot.etapa,
                category = lot.etapa
            )
        }
        SearchableCatalogBottomSheet(
            title = "Seleccionar Galpón / Lote",
            subtitle = "Solo lotes activos sincronizados desde base de datos",
            items = lotItems,
            selectedId = currentLot?.loteNombre.orEmpty(),
            categories = availableLots.map { it.etapa }.distinct(),
            emptyMessage = "No hay lotes activos sincronizados.",
            onSelect = { item ->
                selectedLotCode = item.id
                showLotSheet = false
            },
            onDismiss = { showLotSheet = false }
        )
    }

    if (showFeedSheet) {
        val feedItems = availableFeeds.map { f ->
            val catSheet = when {
                f.matchesLot(currentLot) -> "Recomendado"
                f.finAlimentacion.equals("reproduccion", true) -> "Reproducción"
                f.finAlimentacion.equals("engorde", true) -> "Engorde"
                f.finAlimentacion.equals("engorde_y_reproduccion", true) -> "Engorde y Cría"
                else -> f.categoria
            }
            val subSheet = listOfNotNull(
                f.calidad.takeIf { it.isNotBlank() },
                f.etapaDestino.takeIf { it.isNotBlank() },
                f.rangoDiasTexto().takeIf { it.isNotBlank() },
                f.meta.takeIf { it.isNotBlank() },
                listOfNotNull(
                    f.marca.takeIf { it.isNotBlank() },
                    f.proveedorNombre.takeIf { it.isNotBlank() }
                ).joinToString(" · ").takeIf { it.isNotBlank() },
                f.siloCodigo.takeIf { it.isNotBlank() }?.let { "Silo: $it" }
            ).joinToString(" • ")
            CatalogChoiceItem(
                id = f.nombre,
                title = f.nombre,
                subtitle = subSheet,
                badge = f.calidad.ifBlank { f.categoria },
                category = catSheet
            )
        }
        val currentSelectedFeed = editingMixRowIndex?.let { idx -> mixRows.getOrNull(idx)?.feedName } ?: selectedFeedName
        SearchableCatalogBottomSheet(
            title = "Elegir Alimento por Etapa",
            subtitle = if (currentLot != null) "Lote ${currentLot.loteNombre} (${currentLot.etapa}${if (currentLot.edadPromedioDias > 0) " · ${currentLot.edadPromedioDias} días" else ""})" else "Alimentos disponibles",
            items = feedItems,
            selectedId = currentSelectedFeed,
            categories = feedItems.map { it.category }.filter { it.isNotBlank() }.distinct(),
            emptyMessage = "No hay alimentos disponibles. Toca Actualizar en Inicio.",
            onSelect = { item ->
                val targetIdx = editingMixRowIndex
                if (targetIdx != null) {
                    val (sCod, sNom) = findSiloForFeed(item.id)
                    mixRows = mixRows.mapIndexed { i, r ->
                        if (i == targetIdx) r.copy(feedName = item.id, siloCodigo = sCod, siloName = sNom) else r
                    }
                    editingMixRowIndex = null
                } else {
                    selectedFeedName = item.id
                }
                showFeedSheet = false
            },
            onDismiss = {
                editingMixRowIndex = null
                showFeedSheet = false
            }
        )
    }

    if (showRecargaSiloDialog) {
        val silos = catalogState.silos
        var siloCod by remember { mutableStateOf(selectedSiloCodigo.ifBlank { silos.firstOrNull()?.codigo.orEmpty() }) }
        var cantKgTxt by remember { mutableStateOf("") }
        var proveedorTxt by remember { mutableStateOf("") }
        var facturaTxt by remember { mutableStateOf("") }
        var obsTxt by remember { mutableStateOf("") }

        AlertDialog(
            onDismissRequest = { showRecargaSiloDialog = false },
            title = { Text("Recargar Silo (Entrada Física)", fontWeight = FontWeight.Bold) },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        silos.forEach { s ->
                            FilterChip(
                                selected = siloCod == s.codigo,
                                onClick = { siloCod = s.codigo },
                                label = { Text("${s.codigo} (${s.nivelActualKg.toInt()} kg)") }
                            )
                        }
                    }
                    OutlinedTextField(
                        value = cantKgTxt,
                        onValueChange = { cantKgTxt = it },
                        label = { Text("Cantidad ingresada (kg) *") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = proveedorTxt,
                        onValueChange = { proveedorTxt = it },
                        label = { Text("Proveedor (opcional)") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = facturaTxt,
                        onValueChange = { facturaTxt = it },
                        label = { Text("N° Factura / Remisión (opcional)") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = obsTxt,
                        onValueChange = { obsTxt = it },
                        label = { Text("Observaciones") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            },
            confirmButton = {
                val kg = cantKgTxt.replace(',', '.').toDoubleOrNull() ?: 0.0
                Button(
                    enabled = siloCod.isNotBlank() && kg > 0.0,
                    onClick = {
                        onSaveRecargaSilo(
                            com.example.porciapp.data.repository.RecargaSiloPayload(
                                siloCodigo = siloCod,
                                cantidadKg = kg,
                                proveedor = proveedorTxt.trim().ifBlank { null },
                                documentoRef = facturaTxt.trim().ifBlank { null },
                                observaciones = obsTxt.trim().ifBlank { null }
                            )
                        )
                        showRecargaSiloDialog = false
                    }
                ) { Text("Registrar Recarga") }
            },
            dismissButton = {
                TextButton(onClick = { showRecargaSiloDialog = false }) { Text("Cancelar") }
            }
        )
    }
}

@Composable
private fun FeedNoteToggleChip(
    label: String,
    checked: Boolean,
    onToggle: () -> Unit,
    modifier: Modifier = Modifier
) {
    Box(
        modifier = modifier
            .heightIn(min = 46.dp)
            .clip(RoundedCornerShape(8.dp))
            .background(if (checked) FieldSecondaryContainer else FieldSurfaceContainerHigh)
            .border(BorderStroke(2.dp, FieldDarkBorder), RoundedCornerShape(8.dp))
            .clickable { onToggle() }
            .padding(horizontal = 10.dp, vertical = 8.dp),
        contentAlignment = Alignment.CenterStart
    ) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.Start
        ) {
            Icon(
                imageVector = if (checked) Icons.Default.CheckBox else Icons.Default.CheckBoxOutlineBlank,
                contentDescription = null,
                tint = if (checked) FieldPrimary else FieldOnSurfaceVariant,
                modifier = Modifier.size(18.dp)
            )
            Spacer(modifier = Modifier.width(6.dp))
            Text(
                text = label,
                fontSize = 12.sp,
                fontWeight = FontWeight.Bold,
                color = FieldOnSurface,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis
            )
        }
    }
}
