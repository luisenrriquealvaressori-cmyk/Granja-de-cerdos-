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
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.example.porciapp.data.local.entities.CatClinicoEntity
import com.example.porciapp.data.local.entities.CatHorarioEntity
import com.example.porciapp.data.local.entities.CatInsumoEntity
import com.example.porciapp.data.local.entities.CatLaborEntity
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.TactileButton
import com.example.porciapp.ui.components.TactileCard
import com.example.porciapp.ui.theme.*
import java.util.Locale
import kotlin.math.roundToInt

private data class DynamicInsumoView(
    val sku: String,
    val id: String,
    val nombre: String,
    val categoriaCodigo: String,
    val categoriaLabel: String,
    val unidadMedida: String,
    val stockActual: Double,
    val stockMinimo: Double,
    val costoUnitarioUsd: Double,
    val siloCodigo: String,
    val descripcion: String
) {
    val isLowStock: Boolean get() = stockActual <= stockMinimo
}

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun CatalogInventoryScreen(
    activeProfile: UserProfile,
    insumosCatalog: List<CatInsumoEntity> = emptyList(),
    laboresCatalog: List<CatLaborEntity> = emptyList(),
    horariosCatalog: List<CatHorarioEntity> = emptyList(),
    clinicosCatalog: List<CatClinicoEntity> = emptyList(),
    uiPrefs: WorkspaceUiPreferences = WorkspaceUiPreferences.defaultFor(activeProfile.rol),
    isSyncing: Boolean = false,
    onBackClick: () -> Unit,
    onRefreshCatalog: () -> Unit = {},
    onNavigateToFeedSupply: () -> Unit = {},
    onNavigateToTreatment: () -> Unit = {}
) {
    val context = LocalContext.current
    val haptic = LocalHapticFeedback.current
    val catalogState by CatalogStore.get(context).catalog.collectAsState()
    val role = activeProfile.rol
    val roleAccent = when (role) {
        UserRole.OPERARIO -> RoleOperarioAccent
        UserRole.VETERINARIO -> RoleVeterinarioAccent
        UserRole.ADMINISTRADOR -> RoleAdminAccent
    }
    val roleBadgeBg = when (role) {
        UserRole.OPERARIO -> RoleOperarioContainer
        UserRole.VETERINARIO -> RoleVeterinarioContainer
        UserRole.ADMINISTRADOR -> RoleAdminContainer
    }

    val tabTitles = when (role) {
        UserRole.OPERARIO -> listOf("Insumos", "Silos", "Labores y Turnos")
        UserRole.VETERINARIO -> listOf("Inventario", "Silos y Prot.", "Clínica y Labores")
        UserRole.ADMINISTRADOR -> listOf("Inventario", "Silos y Prov.", "Protocolos y Tarifas")
    }
    var selectedTab by remember(role) { mutableIntStateOf(0) }
    var searchQuery by remember { mutableStateOf("") }
    var selectedCategory by remember(role) { mutableStateOf("Todas") }
    var onlyLowStock by remember { mutableStateOf(false) }

    val categoryNameMap = remember(catalogState.categoriasInsumo) {
        catalogState.categoriasInsumo.associate { it.codigo.uppercase() to it.nombre }
    }

    val allInsumos = remember(insumosCatalog, catalogState.insumosDetalle, categoryNameMap, role) {
        val raw = if (insumosCatalog.isNotEmpty()) {
            insumosCatalog.map {
                DynamicInsumoView(
                    sku = it.sku,
                    id = it.id,
                    nombre = it.nombre,
                    categoriaCodigo = it.categoriaCodigo,
                    categoriaLabel = it.categoriaNombre.ifBlank {
                        categoryNameMap[it.categoriaCodigo.uppercase()] ?: it.categoriaCodigo.ifBlank { "General" }
                    },
                    unidadMedida = it.unidadMedida.ifBlank { "und" },
                    stockActual = it.stockActual,
                    stockMinimo = it.stockMinimo,
                    costoUnitarioUsd = if (role.puedeVerCostos) it.costoUnitarioUsd else 0.0,
                    siloCodigo = it.siloCodigo,
                    descripcion = it.descripcion
                )
            }
        } else {
            catalogState.insumosDetalle.map {
                DynamicInsumoView(
                    sku = it.sku,
                    id = it.id,
                    nombre = it.nombre,
                    categoriaCodigo = it.categoriaCodigo,
                    categoriaLabel = it.categoriaNombre.ifBlank {
                        categoryNameMap[it.categoriaCodigo.uppercase()] ?: it.categoriaCodigo.ifBlank { "General" }
                    },
                    unidadMedida = it.unidadMedida.ifBlank { "und" },
                    stockActual = it.stockActual,
                    stockMinimo = it.stockMinimo,
                    costoUnitarioUsd = if (role.puedeVerCostos) it.costoUnitarioUsd else 0.0,
                    siloCodigo = it.siloCodigo,
                    descripcion = it.descripcion
                )
            }
        }
        // Todos los roles ven existencias físicas (los costos siguen ocultos salvo Admin)
        raw
    }

    val availableCategories = remember(allInsumos, catalogState.categoriasInsumo) {
        val fromItems = allInsumos.map { it.categoriaLabel }.filter { it.isNotBlank() }
        val fromMaster = catalogState.categoriasInsumo.map { it.nombre }.filter { it.isNotBlank() }
        listOf("Todas") + (fromItems + fromMaster).distinct().sorted()
    }

    val filteredInsumos = remember(allInsumos, searchQuery, selectedCategory, onlyLowStock) {
        allInsumos.filter { item ->
            val matchCat = selectedCategory == "Todas" ||
                item.categoriaLabel.equals(selectedCategory, ignoreCase = true) ||
                item.categoriaCodigo.equals(selectedCategory, ignoreCase = true)
            val matchLow = !onlyLowStock || item.isLowStock
            val matchQuery = searchQuery.isBlank() ||
                item.nombre.contains(searchQuery, ignoreCase = true) ||
                item.sku.contains(searchQuery, ignoreCase = true) ||
                item.categoriaLabel.contains(searchQuery, ignoreCase = true) ||
                item.descripcion.contains(searchQuery, ignoreCase = true)
            matchCat && matchLow && matchQuery
        }
    }

    val lowStockCount = remember(allInsumos) { allInsumos.count { it.isLowStock } }
    val totalValuationUsd = remember(allInsumos) { allInsumos.sumOf { it.stockActual * it.costoUnitarioUsd } }
    val isUsd = uiPrefs.monedaPreferida.equals("USD", ignoreCase = true)

    val screenTitle = when (role) {
        UserRole.OPERARIO -> "Bodega de Campo & Silos"
        UserRole.VETERINARIO -> "Inventario, Protocolos & Clínica"
        UserRole.ADMINISTRADOR -> "Inventario Valorizado & Catálogos"
    }

    Scaffold(
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(
                            text = screenTitle,
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = FieldDarkBorder,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                        Text(
                            text = "Sincronizado con Web Admin • ${activeProfile.rol.titulo}",
                            style = MaterialTheme.typography.labelSmall,
                            color = roleAccent,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onBackClick) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Regresar", tint = FieldDarkBorder)
                    }
                },
                actions = {
                    IconButton(onClick = onRefreshCatalog, enabled = !isSyncing) {
                        Icon(
                            imageVector = Icons.Default.Sync,
                            contentDescription = "Actualizar catálogos",
                            tint = roleAccent
                        )
                    }
                },
                colors = TopAppBarDefaults.topAppBarColors(containerColor = FieldSurfaceContainerHigh)
            )
        },
        containerColor = FieldBackground
    ) { innerPadding ->
        PullToRefreshBox(
            isRefreshing = isSyncing,
            onRefresh = {
                haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                onRefreshCatalog()
            },
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
        ) {
            Box(
                modifier = Modifier.fillMaxSize(),
                contentAlignment = Alignment.TopCenter
            ) {
            Column(
                modifier = Modifier
                    .widthIn(max = 640.dp)
                    .fillMaxSize()
            ) {
                // Pestañas táctiles adaptadas al rol
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .background(FieldSurfaceContainerHigh)
                        .border(BorderStroke(1.dp, FieldOutlineVariant))
                        .padding(horizontal = 12.dp, vertical = 8.dp),
                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    tabTitles.forEachIndexed { idx, title ->
                        val selected = selectedTab == idx
                        Surface(
                            shape = RoundedCornerShape(10.dp),
                            color = if (selected) roleAccent else FieldSurfaceContainerLowest,
                            border = BorderStroke(1.dp, if (selected) roleAccent else FieldOutlineVariant),
                            modifier = Modifier
                                .weight(1f)
                                .clickable { selectedTab = idx }
                        ) {
                            Text(
                                text = title,
                                style = MaterialTheme.typography.labelMedium,
                                fontWeight = FontWeight.Bold,
                                color = if (selected) Color.White else FieldDarkBorder,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.padding(horizontal = 8.dp, vertical = 9.dp)
                            )
                        }
                    }
                }

                // Buscador global en pantalla
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 14.dp, vertical = 8.dp),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    OutlinedTextField(
                        value = searchQuery,
                        onValueChange = { searchQuery = it },
                        placeholder = {
                            Text(
                                text = when (selectedTab) {
                                    0 -> "Buscar insumo, SKU o categoría..."
                                    1 -> if (role == UserRole.VETERINARIO) "Buscar silo, protocolo o vacuna..." else "Buscar silo o proveedor..."
                                    else -> "Buscar labor, horario, diagnóstico..."
                                },
                                fontSize = 13.sp
                            )
                        },
                        leadingIcon = { Icon(Icons.Default.Search, contentDescription = null, tint = roleAccent) },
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
                }

                when (selectedTab) {
                    // =========================================================================
                    // TAB 0: INSUMOS / VADEMÉCUM / INVENTARIO DINÁMICO DESDE WEB
                    // =========================================================================
                    0 -> {
                        LazyColumn(
                            modifier = Modifier
                                .fillMaxSize()
                                .padding(horizontal = 14.dp),
                            contentPadding = PaddingValues(top = 4.dp, bottom = 28.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            // Resumen superior específico por rol
                            item {
                                TactileCard(
                                    modifier = Modifier.fillMaxWidth(),
                                    backgroundColor = roleBadgeBg.copy(alpha = 0.55f),
                                    borderColor = roleAccent.copy(alpha = 0.35f)
                                ) {
                                    Row(
                                        modifier = Modifier.fillMaxWidth(),
                                        horizontalArrangement = Arrangement.SpaceBetween,
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        Column(modifier = Modifier.weight(1f)) {
                                            Text(
                                                text = "${allInsumos.size} insumos activos en catálogo",
                                                style = MaterialTheme.typography.titleSmall,
                                                fontWeight = FontWeight.ExtraBold,
                                                color = FieldDarkBorder
                                            )
                                            val subtitle = when {
                                                role == UserRole.ADMINISTRADOR -> {
                                                    val valFormatted = if (isUsd) {
                                                        "USD $${String.format(Locale.US, "%,.2f", totalValuationUsd)}"
                                                    } else {
                                                        "C$ ${String.format(Locale.US, "%,.2f", totalValuationUsd * 36.80)}"
                                                    }
                                                    "Valorización bodega: $valFormatted • $lowStockCount en reorden"
                                                }
                                                lowStockCount > 0 -> "$lowStockCount producto(s) por debajo del stock mínimo"
                                                else -> "Todo lo registrado por Admin en la Web aparece aquí"
                                            }
                                            Text(
                                                text = subtitle,
                                                style = MaterialTheme.typography.bodySmall,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }
                                        if (lowStockCount > 0) {
                                            FilterChip(
                                                selected = onlyLowStock,
                                                onClick = { onlyLowStock = !onlyLowStock },
                                                label = {
                                                    Text(
                                                        text = "Alerta ($lowStockCount)",
                                                        fontSize = 11.sp,
                                                        fontWeight = FontWeight.Bold
                                                    )
                                                }
                                            )
                                        }
                                    }
                                }
                            }

                            // Chips dinámicos por categoría (incluyendo categorías nuevas creadas en Web)
                            item {
                                Row(
                                    modifier = Modifier
                                        .fillMaxWidth()
                                        .horizontalScroll(rememberScrollState()),
                                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                                ) {
                                    availableCategories.forEach { cat ->
                                        val isSel = selectedCategory == cat
                                        Surface(
                                            shape = RoundedCornerShape(8.dp),
                                            color = if (isSel) roleAccent else FieldSurfaceContainerHigh,
                                            border = BorderStroke(1.dp, if (isSel) roleAccent else FieldOutlineVariant),
                                            modifier = Modifier.clickable { selectedCategory = cat }
                                        ) {
                                            Text(
                                                text = cat,
                                                style = MaterialTheme.typography.labelSmall,
                                                fontWeight = if (isSel) FontWeight.Bold else FontWeight.Medium,
                                                color = if (isSel) Color.White else FieldDarkBorder,
                                                maxLines = 1,
                                                modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                                            )
                                        }
                                    }
                                }
                            }

                            if (filteredInsumos.isEmpty()) {
                                item {
                                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                                        Text(
                                            text = "No se encontraron insumos para este filtro. Presiona el botón sincronizar arriba para traer novedades de la Web.",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = FieldOnSurfaceVariant
                                        )
                                    }
                                }
                            } else {
                                items(filteredInsumos, key = { it.sku }) { item ->
                                    val ratio = if (item.stockMinimo > 0) {
                                        (item.stockActual / (item.stockMinimo * 2.0)).toFloat().coerceIn(0f, 1f)
                                    } else if (item.stockActual > 0) 0.85f else 0f
                                    val barColor = when {
                                        item.stockActual <= 0 -> FieldError
                                        item.isLowStock -> FieldOrangeWarning
                                        else -> FieldGreenPositive
                                    }
                                    val isMedOrBio = item.categoriaCodigo.uppercase() in setOf("MED", "BIO", "VAC", "BIOL", "FARM", "VITA") ||
                                        item.categoriaLabel.contains("medic", true) ||
                                        item.categoriaLabel.contains("vacun", true)
                                    val isFeed = item.categoriaCodigo.uppercase() in setOf("ALIM", "PRE", "CONC", "SUPL") ||
                                        item.categoriaLabel.contains("alimento", true) ||
                                        item.categoriaLabel.contains("concentrado", true) ||
                                        item.siloCodigo.isNotBlank()

                                    TactileCard(
                                        modifier = Modifier.fillMaxWidth(),
                                        borderColor = if (item.isLowStock) FieldOrangeWarning else FieldOutlineVariant
                                    ) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween,
                                            verticalAlignment = Alignment.Top
                                        ) {
                                            Column(modifier = Modifier.weight(1f)) {
                                                Text(
                                                    text = item.nombre,
                                                    style = MaterialTheme.typography.titleSmall,
                                                    fontWeight = FontWeight.ExtraBold,
                                                    color = FieldDarkBorder
                                                )
                                                Text(
                                                    text = "${item.sku} • ${item.categoriaLabel}" +
                                                        if (item.siloCodigo.isNotBlank()) " • Silo ${item.siloCodigo}" else "",
                                                    style = MaterialTheme.typography.labelSmall,
                                                    color = FieldOnSurfaceVariant
                                                )
                                            }
                                            Spacer(modifier = Modifier.width(8.dp))
                                            Surface(
                                                shape = RoundedCornerShape(6.dp),
                                                color = if (item.isLowStock) FieldErrorContainer else FieldSecondaryContainer
                                            ) {
                                                Text(
                                                    text = if (item.isLowStock) "BAJO STOCK" else "ÓPTIMO",
                                                    fontSize = 10.sp,
                                                    fontWeight = FontWeight.Black,
                                                    color = if (item.isLowStock) FieldOnErrorContainer else FieldPrimary,
                                                    modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp)
                                                )
                                            }
                                        }

                                        if (item.descripcion.isNotBlank()) {
                                            Spacer(modifier = Modifier.height(4.dp))
                                            Text(
                                                text = item.descripcion,
                                                style = MaterialTheme.typography.bodySmall,
                                                fontSize = 11.sp,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }

                                        Spacer(modifier = Modifier.height(8.dp))
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween
                                        ) {
                                            Text(
                                                text = "Stock: ${String.format(Locale.US, "%,.1f", item.stockActual)} ${item.unidadMedida}",
                                                style = MaterialTheme.typography.labelMedium,
                                                fontWeight = FontWeight.Bold,
                                                color = barColor
                                            )
                                            Text(
                                                text = "Mínimo: ${String.format(Locale.US, "%,.1f", item.stockMinimo)} ${item.unidadMedida}",
                                                style = MaterialTheme.typography.labelSmall,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }
                                        Spacer(modifier = Modifier.height(4.dp))
                                        LinearProgressIndicator(
                                            progress = { ratio },
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .height(7.dp)
                                                .clip(RoundedCornerShape(4.dp)),
                                            color = barColor,
                                            trackColor = FieldSurfaceContainerHigh
                                        )

                                        if (role.puedeVerCostos) {
                                            Spacer(modifier = Modifier.height(6.dp))
                                            val unitVal = if (isUsd) item.costoUnitarioUsd else item.costoUnitarioUsd * 36.80
                                            val totalVal = unitVal * item.stockActual
                                            val curSym = if (isUsd) "USD $" else "C$ "
                                            Text(
                                                text = "Costo unit.: $curSym${String.format(Locale.US, "%,.2f", unitVal)} • Total: $curSym${String.format(Locale.US, "%,.2f", totalVal)}",
                                                style = MaterialTheme.typography.labelSmall,
                                                fontWeight = FontWeight.Bold,
                                                color = RoleAdminAccent
                                            )
                                        }

                                        if ((isFeed && role.puedeSuministrarAlimento) || (isMedOrBio && role.puedeAplicarTratamientos)) {
                                            Spacer(modifier = Modifier.height(8.dp))
                                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                                if (isFeed && role.puedeSuministrarAlimento) {
                                                    OutlinedButton(
                                                        onClick = onNavigateToFeedSupply,
                                                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp),
                                                        shape = RoundedCornerShape(8.dp)
                                                    ) {
                                                        Icon(Icons.Default.Scale, contentDescription = null, modifier = Modifier.size(15.dp))
                                                        Spacer(modifier = Modifier.width(4.dp))
                                                        Text("Dar Alimento", fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                                    }
                                                }
                                                if (isMedOrBio && role.puedeAplicarTratamientos) {
                                                    OutlinedButton(
                                                        onClick = onNavigateToTreatment,
                                                        contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp),
                                                        shape = RoundedCornerShape(8.dp)
                                                    ) {
                                                        Icon(Icons.Default.Vaccines, contentDescription = null, modifier = Modifier.size(15.dp))
                                                        Spacer(modifier = Modifier.width(4.dp))
                                                        Text("Aplicar Dosis", fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // =========================================================================
                    // TAB 1: SILOS (Operario/Admin) o PROTOCOLOS VACUNALES (Veterinario)
                    // =========================================================================
                    1 -> {
                        if (role == UserRole.VETERINARIO) {
                            val protos = remember(catalogState.protocolosVacunales, searchQuery) {
                                catalogState.protocolosVacunales.filter { p ->
                                    searchQuery.isBlank() ||
                                        p.nombre.contains(searchQuery, true) ||
                                        p.tipoBiologico.contains(searchQuery, true) ||
                                        p.etapaAplicacion.contains(searchQuery, true)
                                }
                            }
                            val silosVet = remember(catalogState.silos, searchQuery) {
                                catalogState.silos.filter { s ->
                                    searchQuery.isBlank() || s.nombre.contains(searchQuery, true) || s.insumo.contains(searchQuery, true)
                                }
                            }
                            LazyColumn(
                                modifier = Modifier
                                    .fillMaxSize()
                                    .padding(horizontal = 14.dp),
                                contentPadding = PaddingValues(top = 4.dp, bottom = 28.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                if (silosVet.isNotEmpty()) {
                                    item {
                                        Text(
                                            text = "SILOS DE ALIMENTO (${silosVet.size}) — SOLO FÍSICO",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                    }
                                    items(silosVet, key = { it.codigo }) { s ->
                                        val pct = (s.pctOcupacion.toFloat() / 100f).coerceIn(0f, 1f)
                                        val barColor = when {
                                            s.pctOcupacion < 25 -> FieldError
                                            s.pctOcupacion < 50 -> FieldOrangeWarning
                                            else -> FieldGreenPositive
                                        }
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Text(s.nombre, fontWeight = FontWeight.ExtraBold, color = FieldDarkBorder)
                                                    Text("${s.insumo.ifBlank { "Concentrado" }} • Autonomía: ${s.diasAutonomia}d", style = MaterialTheme.typography.bodySmall, color = FieldOnSurfaceVariant)
                                                }
                                                Text("${s.nivelActualKg.roundToInt()} / ${s.capacidadKg.roundToInt()} Kg", style = MaterialTheme.typography.labelMedium, fontWeight = FontWeight.Black, color = barColor)
                                            }
                                            Spacer(Modifier.height(6.dp))
                                            LinearProgressIndicator(
                                                progress = { pct },
                                                modifier = Modifier.fillMaxWidth().height(8.dp).clip(RoundedCornerShape(4.dp)),
                                                color = barColor,
                                                trackColor = FieldSurfaceContainerHigh
                                            )
                                        }
                                    }
                                }
                                item {
                                    Text(
                                        text = "PROTOCOLOS SANITARIOS (${protos.size})",
                                        style = MaterialTheme.typography.labelLarge,
                                        fontWeight = FontWeight.ExtraBold,
                                        color = FieldDarkBorder,
                                        modifier = Modifier.padding(top = 4.dp)
                                    )
                                }
                                items(protos, key = { "${it.codigoPlan}-${it.diaVida}" }) { p ->
                                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween,
                                            verticalAlignment = Alignment.CenterVertically
                                        ) {
                                            Text(
                                                text = p.nombre,
                                                style = MaterialTheme.typography.titleSmall,
                                                fontWeight = FontWeight.Bold,
                                                color = FieldDarkBorder,
                                                modifier = Modifier.weight(1f)
                                            )
                                            Surface(
                                                shape = RoundedCornerShape(6.dp),
                                                color = RoleVeterinarioContainer
                                            ) {
                                                Text(
                                                    text = "Día ${p.diaVida}",
                                                    fontSize = 11.sp,
                                                    fontWeight = FontWeight.Black,
                                                    color = RoleVeterinarioAccent,
                                                    modifier = Modifier.padding(horizontal = 8.dp, vertical = 3.dp)
                                                )
                                            }
                                        }
                                        Spacer(modifier = Modifier.height(4.dp))
                                        Text(
                                            text = "Biológico: ${p.tipoBiologico} • Etapa: ${p.etapaAplicacion}",
                                            style = MaterialTheme.typography.bodySmall,
                                            color = FieldOnSurfaceVariant
                                        )
                                        Text(
                                            text = "Dosis: ${p.dosisRecomendada} • Vía: ${p.viaAdministracion}",
                                            style = MaterialTheme.typography.labelSmall,
                                            fontWeight = FontWeight.SemiBold,
                                            color = FieldPrimary
                                        )
                                    }
                                }
                            }
                        } else {
                            val silos = remember(catalogState.silos, searchQuery) {
                                catalogState.silos.filter { s ->
                                    searchQuery.isBlank() || s.nombre.contains(searchQuery, true) || s.insumo.contains(searchQuery, true)
                                }
                            }
                            val proveedores = remember(catalogState.proveedores, searchQuery) {
                                catalogState.proveedores.filter { p ->
                                    searchQuery.isBlank() || p.contains(searchQuery, true)
                                }
                            }
                            LazyColumn(
                                modifier = Modifier
                                    .fillMaxSize()
                                    .padding(horizontal = 14.dp),
                                contentPadding = PaddingValues(top = 4.dp, bottom = 28.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                items(silos, key = { it.codigo }) { s ->
                                    val pct = (s.pctOcupacion.toFloat() / 100f).coerceIn(0f, 1f)
                                    val barColor = when {
                                        s.pctOcupacion < 25 -> FieldError
                                        s.pctOcupacion < 50 -> FieldOrangeWarning
                                        else -> FieldGreenPositive
                                    }
                                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                                        Row(
                                            modifier = Modifier.fillMaxWidth(),
                                            horizontalArrangement = Arrangement.SpaceBetween,
                                            verticalAlignment = Alignment.CenterVertically
                                        ) {
                                            Column(modifier = Modifier.weight(1f)) {
                                                Text(s.nombre, fontWeight = FontWeight.ExtraBold, color = FieldDarkBorder)
                                                Text(
                                                    text = "${s.insumo.ifBlank { "Concentrado" }} • Autonomía: ${s.diasAutonomia} días",
                                                    style = MaterialTheme.typography.bodySmall,
                                                    color = FieldOnSurfaceVariant
                                                )
                                            }
                                            Text(
                                                text = "${s.nivelActualKg.roundToInt()} / ${s.capacidadKg.roundToInt()} Kg",
                                                style = MaterialTheme.typography.labelMedium,
                                                fontWeight = FontWeight.Black,
                                                color = barColor
                                            )
                                        }
                                        Spacer(modifier = Modifier.height(6.dp))
                                        LinearProgressIndicator(
                                            progress = { pct },
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .height(8.dp)
                                                .clip(RoundedCornerShape(4.dp)),
                                            color = barColor,
                                            trackColor = FieldSurfaceContainerHigh
                                        )
                                        Spacer(modifier = Modifier.height(8.dp))
                                        TactileButton(
                                            text = "Ir a Alimentación / Recarga",
                                            icon = Icons.Default.Scale,
                                            onClick = onNavigateToFeedSupply,
                                            minHeight = 42.dp,
                                            compact = true
                                        )
                                    }
                                }
                                if (role == UserRole.ADMINISTRADOR && proveedores.isNotEmpty()) {
                                    item {
                                        Text(
                                            text = "PROVEEDORES ACTIVOS (${proveedores.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder,
                                            modifier = Modifier.padding(top = 6.dp)
                                        )
                                    }
                                    items(proveedores, key = { it }) { prov ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(verticalAlignment = Alignment.CenterVertically) {
                                                Icon(Icons.Default.LocalShipping, contentDescription = null, tint = RoleAdminAccent)
                                                Spacer(modifier = Modifier.width(8.dp))
                                                Text(prov, fontWeight = FontWeight.SemiBold, color = FieldDarkBorder)
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // =========================================================================
                    // TAB 2: LABORES & TURNOS (Operario) / CLÍNICA (Vet) / PROTOCOLOS & TARIFAS (Admin)
                    // =========================================================================
                    else -> {
                        LazyColumn(
                            modifier = Modifier
                                .fillMaxSize()
                                .padding(horizontal = 14.dp),
                            contentPadding = PaddingValues(top = 4.dp, bottom = 28.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            when (role) {
                                UserRole.OPERARIO -> {
                                    val laboresOp = laboresCatalog.filter {
                                        it.tipoRegistro == "LABOR_CAMPO" &&
                                            !it.rolSugerido.equals("Veterinario", true) &&
                                            (searchQuery.isBlank() || it.nombre.contains(searchQuery, true) || it.categoria.contains(searchQuery, true))
                                    }
                                    item {
                                        Text(
                                            text = "LABORES DE CAMPO ESTÁNDAR (${laboresOp.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                    }
                                    items(laboresOp, key = { it.codigo }) { lab ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Text(lab.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                            Text(
                                                text = "${lab.categoria} • ${lab.etapaSugerida.ifBlank { "General" }} • ${lab.duracionSugerida.ifBlank { "Turno" }}",
                                                style = MaterialTheme.typography.bodySmall,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }
                                    }
                                    item {
                                        Text(
                                            text = "HORARIOS Y TOMAS DE ALIMENTO (${horariosCatalog.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder,
                                            modifier = Modifier.padding(top = 6.dp)
                                        )
                                    }
                                    items(horariosCatalog, key = { it.codigo }) { hor ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween
                                            ) {
                                                Text(hor.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder, modifier = Modifier.weight(1f))
                                                Text("${hor.horaInicio}-${hor.horaFin}".trim('-'), fontWeight = FontWeight.Black, color = roleAccent)
                                            }
                                            if (hor.descripcion.isNotBlank()) {
                                                Text(hor.descripcion, style = MaterialTheme.typography.bodySmall, color = FieldOnSurfaceVariant)
                                            }
                                        }
                                    }
                                }

                                UserRole.VETERINARIO -> {
                                    val clinicos = clinicosCatalog.filter {
                                        searchQuery.isBlank() || it.nombre.contains(searchQuery, true) || it.tipoCatalogo.contains(searchQuery, true)
                                    }
                                    val laboresVet = laboresCatalog.filter {
                                        it.tipoRegistro == "LABOR_CAMPO" &&
                                            (searchQuery.isBlank() || it.nombre.contains(searchQuery, true) || it.categoria.contains(searchQuery, true))
                                    }
                                    item {
                                        Text(
                                            text = "CATÁLOGOS CLÍNICOS (${clinicos.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                    }
                                    items(clinicos, key = { it.codigo }) { cl ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Text(cl.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                                    Text(
                                                        text = "${cl.tipoCatalogo.replace('_', ' ')} • ${cl.subcategoria.ifBlank { "Estándar" }}",
                                                        style = MaterialTheme.typography.bodySmall,
                                                        color = FieldOnSurfaceVariant
                                                    )
                                                }
                                                if (cl.diasRetiroReferencia > 0) {
                                                    Surface(
                                                        shape = RoundedCornerShape(6.dp),
                                                        color = FieldWarningContainer
                                                    ) {
                                                        Text(
                                                            text = "Retiro ${cl.diasRetiroReferencia}d",
                                                            fontSize = 10.sp,
                                                            fontWeight = FontWeight.Bold,
                                                            color = FieldDarkBorder,
                                                            modifier = Modifier.padding(horizontal = 6.dp, vertical = 3.dp)
                                                        )
                                                    }
                                                }
                                            }
                                        }
                                    }
                                    if (laboresVet.isNotEmpty()) {
                                        item {
                                            Text(
                                                text = "LABORES DE CAMPO (${laboresVet.size}) — SIN TARIFAS",
                                                style = MaterialTheme.typography.labelLarge,
                                                fontWeight = FontWeight.ExtraBold,
                                                color = FieldDarkBorder,
                                                modifier = Modifier.padding(top = 6.dp)
                                            )
                                        }
                                        items(laboresVet, key = { it.codigo }) { lab ->
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Text(lab.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                                Text(
                                                    text = "${lab.categoria} • ${lab.etapaSugerida.ifBlank { "General" }} • ${lab.duracionSugerida.ifBlank { "Turno" }}",
                                                    style = MaterialTheme.typography.bodySmall,
                                                    color = FieldOnSurfaceVariant
                                                )
                                            }
                                        }
                                    }
                                }

                                UserRole.ADMINISTRADOR -> {
                                    val protos = catalogState.protocolosVacunales.filter {
                                        searchQuery.isBlank() || it.nombre.contains(searchQuery, true) || it.tipoBiologico.contains(searchQuery, true)
                                    }
                                    val labores = laboresCatalog.filter {
                                        searchQuery.isBlank() || it.nombre.contains(searchQuery, true) || it.categoria.contains(searchQuery, true)
                                    }
                                    item {
                                        Text(
                                            text = "PROTOCOLOS SANITARIOS (${protos.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                    }
                                    items(protos, key = { "${it.codigoPlan}-${it.diaVida}" }) { p ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Text("${p.nombre} (Día ${p.diaVida})", fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                            Text(
                                                text = "${p.tipoBiologico} • ${p.dosisRecomendada} (${p.viaAdministracion})",
                                                style = MaterialTheme.typography.bodySmall,
                                                color = FieldOnSurfaceVariant
                                            )
                                        }
                                    }
                                    item {
                                        Text(
                                            text = "LABORES Y CONCEPTOS DE GASTO (${labores.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder,
                                            modifier = Modifier.padding(top = 6.dp)
                                        )
                                    }
                                    items(labores, key = { it.codigo }) { lab ->
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Text(lab.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                                    Text(
                                                        text = "${lab.tipoRegistro} • ${lab.categoria} • CC: ${lab.centroCostoCodigo.ifBlank { "N/A" }}",
                                                        style = MaterialTheme.typography.bodySmall,
                                                        color = FieldOnSurfaceVariant
                                                    )
                                                }
                                                if (lab.tarifaReferenciaNio > 0) {
                                                    Text(
                                                        text = "C$ ${String.format(Locale.US, "%,.0f", lab.tarifaReferenciaNio)}",
                                                        fontWeight = FontWeight.Black,
                                                        color = RoleAdminAccent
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
