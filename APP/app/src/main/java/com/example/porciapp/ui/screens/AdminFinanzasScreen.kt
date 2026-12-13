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
import androidx.compose.material.icons.automirrored.filled.ReceiptLong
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
import com.example.porciapp.data.local.entities.OperacionGastoEntity
import com.example.porciapp.data.model.UserProfile
import com.example.porciapp.data.model.UserRole
import com.example.porciapp.data.model.WorkspaceUiPreferences
import com.example.porciapp.data.repository.CatalogStore
import com.example.porciapp.ui.components.TactileButton
import com.example.porciapp.ui.components.TactileCard
import com.example.porciapp.ui.theme.*
import java.util.Locale

private const val TC_OFICIAL = 36.80

private fun fmtMoney(usd: Double, useUsd: Boolean): String = if (useUsd) {
    "$ ${String.format(Locale.US, "%,.2f", usd)}"
} else {
    "C$ ${String.format(Locale.US, "%,.2f", usd * TC_OFICIAL)}"
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AdminFinanzasScreen(
    activeProfile: UserProfile,
    operacionesGastos: List<OperacionGastoEntity> = emptyList(),
    uiPrefs: WorkspaceUiPreferences = WorkspaceUiPreferences.defaultFor(activeProfile.rol),
    isSyncing: Boolean = false,
    onBackClick: () -> Unit,
    onRefreshCatalog: () -> Unit = {},
    onNavigateToFieldOperations: () -> Unit = {},
    onNavigateToInventory: () -> Unit = {}
) {
    val context = LocalContext.current
    val haptic = LocalHapticFeedback.current
    val catalogState by CatalogStore.get(context).catalog.collectAsState()

    if (activeProfile.rol != UserRole.ADMINISTRADOR) {
        Scaffold(
            topBar = {
                TopAppBar(
                    title = { Text("Acceso Restringido", fontWeight = FontWeight.Bold) },
                    navigationIcon = {
                        IconButton(onClick = onBackClick) {
                            Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Volver")
                        }
                    }
                )
            }
        ) { inner ->
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .padding(inner)
                    .padding(24.dp),
                contentAlignment = Alignment.Center
            ) {
                TactileCard(modifier = Modifier.fillMaxWidth()) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Icon(Icons.Default.Lock, contentDescription = null, tint = FieldError, modifier = Modifier.size(44.dp))
                        Text(
                            text = "Solo el Administrador puede ver los costos y finanzas de la granja.",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = FieldOnSurface
                        )
                        TactileButton(text = "Regresar", onClick = onBackClick, modifier = Modifier.fillMaxWidth())
                    }
                }
            }
        }
        return
    }

    var useUsd by remember(uiPrefs.monedaPreferida) {
        mutableStateOf(uiPrefs.monedaPreferida.equals("USD", ignoreCase = true))
    }
    var selectedTab by remember { mutableIntStateOf(0) } // 0: Resumen, 1: Costos Fijos, 2: Libro Diario, 3: Ventas & Prov.
    var filtroNatLibro by remember { mutableStateOf("todos") } // todos | fijo | variable | no_planif

    val resumen = catalogState.resumenAdmin
    val tabTitles = listOf("Resumen", "Fijos", "Libro", "Ventas")

    Scaffold(
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        topBar = {
            TopAppBar(
                title = {
                    Column {
                        Text(
                            text = "Administración & Finanzas Web",
                            style = MaterialTheme.typography.titleMedium,
                            fontWeight = FontWeight.Bold,
                            color = FieldDarkBorder,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                        Text(
                            text = "Resumen de la granja • ${resumen?.periodoMesActual?.ifBlank { "Mes actual" } ?: "Actualizar"}",
                            style = MaterialTheme.typography.labelSmall,
                            color = RoleAdminAccent,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onBackClick) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Volver", tint = FieldDarkBorder)
                    }
                },
                actions = {
                    Surface(
                        shape = RoundedCornerShape(8.dp),
                        color = RoleAdminContainer,
                        border = BorderStroke(1.dp, RoleAdminAccent),
                        modifier = Modifier
                            .padding(end = 4.dp)
                            .clickable { useUsd = !useUsd }
                    ) {
                        Text(
                            text = if (useUsd) "USD ($)" else "NIO (C$)",
                            fontSize = 11.sp,
                            fontWeight = FontWeight.Black,
                            color = RoleAdminAccent,
                            modifier = Modifier.padding(horizontal = 8.dp, vertical = 5.dp)
                        )
                    }
                    IconButton(onClick = onRefreshCatalog, enabled = !isSyncing) {
                        Icon(Icons.Default.Sync, contentDescription = "Actualizar", tint = RoleAdminAccent)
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
                                color = if (selected) RoleAdminAccent else FieldSurfaceContainerLowest,
                                border = BorderStroke(1.dp, if (selected) RoleAdminAccent else FieldOutlineVariant),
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

                    if (resumen == null) {
                        Column(
                            modifier = Modifier
                                .fillMaxSize()
                                .padding(20.dp),
                            verticalArrangement = Arrangement.Center,
                            horizontalAlignment = Alignment.CenterHorizontally
                        ) {
                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                Column(
                                    horizontalAlignment = Alignment.CenterHorizontally,
                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    Icon(Icons.Default.CloudDownload, contentDescription = null, tint = RoleAdminAccent, modifier = Modifier.size(40.dp))
                                    Text(
                                        text = "Sincroniza para descargar los estados financieros de la Web Admin",
                                        style = MaterialTheme.typography.titleSmall,
                                        fontWeight = FontWeight.Bold,
                                        color = FieldDarkBorder
                                    )
                                    Text(
                                        text = "Incluye ingresos, costos fijos, libro diario, centros de costo, ventas e inventario valorizado en tiempo real.",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = FieldOnSurfaceVariant
                                    )
                                    TactileButton(
                                        text = "Sincronizar Ahora",
                                        icon = Icons.Default.Sync,
                                        onClick = onRefreshCatalog,
                                        backgroundColor = RoleAdminAccent,
                                        contentColor = Color.White,
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                }
                            }
                        }
                    } else {
                        when (selectedTab) {
                            // =========================================================================
                            // TAB 0: RESUMEN FINANCIERO WEB + CENTROS DE COSTO
                            // =========================================================================
                            0 -> LazyColumn(
                                modifier = Modifier
                                    .fillMaxSize()
                                    .padding(horizontal = 14.dp),
                                contentPadding = PaddingValues(top = 12.dp, bottom = 28.dp),
                                verticalArrangement = Arrangement.spacedBy(10.dp)
                            ) {
                                item {
                                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        AdminKpiCard(
                                            label = "INGRESOS VENTAS",
                                            value = fmtMoney(resumen.totalIngresosUsd, useUsd),
                                            accent = FieldGreenPositive,
                                            modifier = Modifier.weight(1f)
                                        )
                                        AdminKpiCard(
                                            label = "GASTO EJECUTADO",
                                            value = fmtMoney(resumen.totalGastosUsd, useUsd),
                                            accent = FieldError,
                                            modifier = Modifier.weight(1f)
                                        )
                                    }
                                }
                                item {
                                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        AdminKpiCard(
                                            label = "UTILIDAD NETA (${String.format(Locale.US, "%.1f", resumen.margenPct)}%)",
                                            value = fmtMoney(resumen.utilidadNetaUsd, useUsd),
                                            accent = if (resumen.utilidadNetaUsd >= 0) FieldGreenPositive else FieldError,
                                            modifier = Modifier.weight(1f)
                                        )
                                        AdminKpiCard(
                                            label = "INVENTARIO VALORIZ.",
                                            value = fmtMoney(resumen.valorInventarioUsd, useUsd),
                                            accent = RoleAdminAccent,
                                            modifier = Modifier.weight(1f)
                                        )
                                    }
                                }
                                item {
                                    TactileCard(modifier = Modifier.fillMaxWidth()) {
                                        Text(
                                            text = "ESTRUCTURA DEL GASTO & PRESUPUESTO",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                        Spacer(Modifier.height(8.dp))
                                        AdminSummaryLine("Costos Fijos / Estáticos", fmtMoney(resumen.totalGastosFijosUsd, useUsd), Color(0xFF4338CA))
                                        AdminSummaryLine("Base Mensual Fija Activa", fmtMoney(resumen.compromisoMensualFijosUsd, useUsd), FieldOnSurfaceVariant)
                                        AdminSummaryLine("Variables Operativos", fmtMoney(resumen.totalGastosVariablesUsd, useUsd), Color(0xFFB45309))
                                        AdminSummaryLine("Imprevistos / No Planificados", fmtMoney(resumen.totalNoPlanificadosUsd, useUsd), FieldError)
                                        HorizontalDivider(modifier = Modifier.padding(vertical = 6.dp), color = FieldOutlineVariant)
                                        AdminSummaryLine("Presupuesto Estimado Lotes", fmtMoney(resumen.presupuestoEstimadoUsd, useUsd), FieldDarkBorder)
                                        AdminSummaryLine("Alertas: Partos 14d / Compras", "${resumen.partosProximosCount} partos · ${resumen.comprasPendientesCount} OC", FieldPrimary)
                                    }
                                }
                                item {
                                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                        TactileButton(
                                            text = "+ Gasto / Venta",
                                            icon = Icons.Default.AddCard,
                                            onClick = onNavigateToFieldOperations,
                                            backgroundColor = RoleAdminAccent,
                                            contentColor = Color.White,
                                            compact = true,
                                            minHeight = 44.dp,
                                            modifier = Modifier.weight(1f)
                                        )
                                        TactileButton(
                                            text = "Inventario $",
                                            icon = Icons.Default.Inventory2,
                                            onClick = onNavigateToInventory,
                                            backgroundColor = FieldSurfaceContainerLowest,
                                            contentColor = FieldDarkBorder,
                                            compact = true,
                                            minHeight = 44.dp,
                                            modifier = Modifier.weight(1f)
                                        )
                                    }
                                }
                                val centros = resumen.centrosCosto.orEmpty()
                                if (centros.isNotEmpty()) {
                                    item {
                                        Text(
                                            text = "EJECUCIÓN POR CENTRO DE COSTO (${centros.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder,
                                            modifier = Modifier.padding(top = 4.dp)
                                        )
                                    }
                                    items(centros, key = { it.nombre }) { cc ->
                                        val ratio = if (cc.presupuestadoUsd > 0) (cc.ejecutadoUsd / cc.presupuestadoUsd).toFloat().coerceIn(0f, 1f) else 0f
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.CenterVertically
                                            ) {
                                                Text(cc.nombre, fontWeight = FontWeight.Bold, color = FieldDarkBorder, modifier = Modifier.weight(1f))
                                                Text(fmtMoney(cc.ejecutadoUsd, useUsd), fontWeight = FontWeight.Black, color = RoleAdminAccent)
                                            }
                                            if (cc.presupuestadoUsd > 0) {
                                                Spacer(Modifier.height(4.dp))
                                                LinearProgressIndicator(
                                                    progress = { ratio },
                                                    modifier = Modifier
                                                        .fillMaxWidth()
                                                        .height(6.dp)
                                                        .clip(RoundedCornerShape(4.dp)),
                                                    color = if (cc.ejecutadoUsd > cc.presupuestadoUsd) FieldError else RoleAdminAccent,
                                                    trackColor = FieldSurfaceContainerHigh
                                                )
                                                Text(
                                                    text = "Presupuestado: ${fmtMoney(cc.presupuestadoUsd, useUsd)}",
                                                    fontSize = 10.sp,
                                                    color = FieldOnSurfaceVariant,
                                                    modifier = Modifier.padding(top = 2.dp)
                                                )
                                            }
                                        }
                                    }
                                }
                            }

                            // =========================================================================
                            // TAB 1: COSTOS FIJOS / ESTÁTICOS
                            // =========================================================================
                            1 -> {
                                val fijos = resumen.gastosFijos.orEmpty()
                                LazyColumn(
                                    modifier = Modifier
                                        .fillMaxSize()
                                        .padding(horizontal = 14.dp),
                                    contentPadding = PaddingValues(top = 12.dp, bottom = 28.dp),
                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    item {
                                        TactileButton(
                                            text = "+ Registrar Pago o Costo Fijo en Campo",
                                            icon = Icons.AutoMirrored.Filled.ReceiptLong,
                                            onClick = onNavigateToFieldOperations,
                                            backgroundColor = Color(0xFF4338CA),
                                            contentColor = Color.White,
                                            minHeight = 46.dp,
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                    }
                                    if (fijos.isEmpty()) {
                                        item {
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Text("Sin plantillas de costos fijos configuradas en la Web.", color = FieldOnSurfaceVariant)
                                            }
                                        }
                                    } else {
                                        items(fijos, key = { it.id }) { pf ->
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Row(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.SpaceBetween,
                                                    verticalAlignment = Alignment.CenterVertically
                                                ) {
                                                    Column(modifier = Modifier.weight(1f)) {
                                                        Text(pf.nombre, fontWeight = FontWeight.ExtraBold, color = FieldDarkBorder)
                                                        Text("${pf.categoria} • ${pf.centroCosto}", fontSize = 11.sp, color = FieldOnSurfaceVariant)
                                                    }
                                                    Surface(
                                                        shape = RoundedCornerShape(6.dp),
                                                        color = if (pf.activo) FieldGreenPositive.copy(alpha = 0.15f) else FieldSurfaceContainerHigh
                                                    ) {
                                                        Text(
                                                            text = if (pf.activo) "Activo" else "Pausado",
                                                            fontSize = 10.sp,
                                                            fontWeight = FontWeight.Bold,
                                                            color = if (pf.activo) FieldGreenPositive else FieldOnSurfaceVariant,
                                                            modifier = Modifier.padding(horizontal = 7.dp, vertical = 3.dp)
                                                        )
                                                    }
                                                }
                                                Spacer(Modifier.height(6.dp))
                                                Row(
                                                    modifier = Modifier.fillMaxWidth(),
                                                    horizontalArrangement = Arrangement.SpaceBetween
                                                ) {
                                                    Text(
                                                        text = "Frecuencia: ${pf.frecuencia} (Día ${pf.diaPago})",
                                                        fontSize = 11.sp,
                                                        color = FieldOnSurface
                                                    )
                                                    Text(
                                                        text = fmtMoney(pf.montoUsd, useUsd),
                                                        fontWeight = FontWeight.Black,
                                                        color = Color(0xFF4338CA)
                                                    )
                                                }
                                                if (pf.cuotasTotal > 0) {
                                                    Text(
                                                        text = "Avance mes: ${pf.cuotasPagadas}/${pf.cuotasTotal} cuotas • Presup: ${fmtMoney(pf.presupuestadoMesUsd, useUsd)} • Pagado: ${fmtMoney(pf.pagadoMesUsd, useUsd)}",
                                                        fontSize = 10.sp,
                                                        color = FieldOnSurfaceVariant,
                                                        modifier = Modifier.padding(top = 4.dp)
                                                    )
                                                }
                                            }
                                        }
                                    }
                                }
                            }

                            // =========================================================================
                            // TAB 2: LIBRO DIARIO (SERVIDOR + LOCAL PENDIENTE)
                            // =========================================================================
                            2 -> {
                                val gastosSrv = resumen.gastosRecientes.orEmpty().filter { g ->
                                    when (filtroNatLibro) {
                                        "fijo" -> g.naturaleza.equals("fijo", true)
                                        "variable" -> !g.naturaleza.equals("fijo", true)
                                        "no_planif" -> !g.naturaleza.equals("fijo", true) && !g.esPlanificado
                                        else -> true
                                    }
                                }
                                LazyColumn(
                                    modifier = Modifier
                                        .fillMaxSize()
                                        .padding(horizontal = 14.dp),
                                    contentPadding = PaddingValues(top = 10.dp, bottom = 28.dp),
                                    verticalArrangement = Arrangement.spacedBy(8.dp)
                                ) {
                                    item {
                                        Row(
                                            modifier = Modifier
                                                .fillMaxWidth()
                                                .horizontalScroll(rememberScrollState()),
                                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                                        ) {
                                            listOf(
                                                "todos" to "Todos",
                                                "fijo" to "Fijos",
                                                "variable" to "Variables",
                                                "no_planif" to "No Planificados"
                                            ).forEach { (k, lbl) ->
                                                FilterChip(
                                                    selected = filtroNatLibro == k,
                                                    onClick = { filtroNatLibro = k },
                                                    label = { Text(lbl, fontSize = 11.sp, fontWeight = FontWeight.Bold) }
                                                )
                                            }
                                        }
                                    }
                                    val localesPend = operacionesGastos.filter { !it.sincronizado }
                                    if (localesPend.isNotEmpty()) {
                                        item {
                                            Text(
                                                text = "PENDIENTES EN TELÉFONO (${localesPend.size})",
                                                style = MaterialTheme.typography.labelMedium,
                                                fontWeight = FontWeight.ExtraBold,
                                                color = FieldOrangeWarning
                                            )
                                        }
                                        items(localesPend, key = { it.id }) { loc ->
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                                                    Column(modifier = Modifier.weight(1f)) {
                                                        Text(loc.concepto, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                                        Text("${loc.categoria} • ${loc.galponLote}", fontSize = 11.sp, color = FieldOnSurfaceVariant)
                                                    }
                                                    Text(fmtMoney(loc.montoDolares, useUsd), fontWeight = FontWeight.Black, color = FieldOrangeWarning)
                                                }
                                            }
                                        }
                                    }
                                    items(gastosSrv, key = { it.id }) { g ->
                                        val esFijo = g.naturaleza.equals("fijo", true)
                                        TactileCard(modifier = Modifier.fillMaxWidth()) {
                                            Row(
                                                modifier = Modifier.fillMaxWidth(),
                                                horizontalArrangement = Arrangement.SpaceBetween,
                                                verticalAlignment = Alignment.Top
                                            ) {
                                                Column(modifier = Modifier.weight(1f)) {
                                                    Text(g.concepto, fontWeight = FontWeight.Bold, color = FieldDarkBorder)
                                                    Text("${g.fecha} • ${g.lote} • ${g.centroCosto}", fontSize = 11.sp, color = FieldOnSurfaceVariant)
                                                    Text("${if (esFijo) "FIJO" else "VARIABLE"} • ${g.proveedor}", fontSize = 10.sp, color = if (esFijo) Color(0xFF4338CA) else FieldPrimary)
                                                }
                                                Text(fmtMoney(g.montoUsd, useUsd), fontWeight = FontWeight.Black, color = RoleAdminAccent)
                                            }
                                        }
                                    }
                                }
                            }

                            // =========================================================================
                            // TAB 3: VENTAS & PROVEEDORES
                            // =========================================================================
                            else -> {
                                val ventas = resumen.ventasRecientes.orEmpty()
                                val provs = catalogState.proveedores
                                LazyColumn(
                                    modifier = Modifier
                                        .fillMaxSize()
                                        .padding(horizontal = 14.dp),
                                    contentPadding = PaddingValues(top = 12.dp, bottom = 28.dp),
                                    verticalArrangement = Arrangement.spacedBy(10.dp)
                                ) {
                                    item {
                                        TactileButton(
                                            text = "+ Registrar Venta de Lote en Campo",
                                            icon = Icons.Default.PointOfSale,
                                            onClick = onNavigateToFieldOperations,
                                            backgroundColor = FieldGreenPositive,
                                            contentColor = Color.White,
                                            minHeight = 46.dp,
                                            modifier = Modifier.fillMaxWidth()
                                        )
                                    }
                                    item {
                                        Text(
                                            text = "LIQUIDACIONES DE VENTA (${ventas.size})",
                                            style = MaterialTheme.typography.labelLarge,
                                            fontWeight = FontWeight.ExtraBold,
                                            color = FieldDarkBorder
                                        )
                                    }
                                    if (ventas.isEmpty()) {
                                        item {
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Text("Sin liquidaciones de venta registradas aún.", color = FieldOnSurfaceVariant)
                                            }
                                        }
                                    } else {
                                        items(ventas) { v ->
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                                                    Column(modifier = Modifier.weight(1f)) {
                                                        Text("${v.comprador} (${v.lote})", fontWeight = FontWeight.ExtraBold, color = FieldDarkBorder)
                                                        Text("${v.fecha} • ${v.cabezas} cab. • ${String.format(Locale.US, "%,.1f", v.pesoKg)} Kg", fontSize = 11.sp, color = FieldOnSurfaceVariant)
                                                    }
                                                    Text(fmtMoney(v.totalUsd, useUsd), fontWeight = FontWeight.Black, color = FieldGreenPositive)
                                                }
                                            }
                                        }
                                    }
                                    if (provs.isNotEmpty()) {
                                        item {
                                            Text(
                                                text = "PROVEEDORES REGISTRADOS (${provs.size})",
                                                style = MaterialTheme.typography.labelLarge,
                                                fontWeight = FontWeight.ExtraBold,
                                                color = FieldDarkBorder,
                                                modifier = Modifier.padding(top = 6.dp)
                                            )
                                        }
                                        items(provs, key = { it }) { pv ->
                                            TactileCard(modifier = Modifier.fillMaxWidth()) {
                                                Row(verticalAlignment = Alignment.CenterVertically) {
                                                    Icon(Icons.Default.LocalShipping, contentDescription = null, tint = RoleAdminAccent)
                                                    Spacer(Modifier.width(8.dp))
                                                    Text(pv, fontWeight = FontWeight.SemiBold, color = FieldDarkBorder)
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

@Composable
private fun AdminKpiCard(
    label: String,
    value: String,
    accent: Color,
    modifier: Modifier = Modifier
) {
    TactileCard(
        modifier = modifier,
        backgroundColor = FieldSurfaceContainerLowest,
        borderColor = accent.copy(alpha = 0.35f)
    ) {
        Text(
            text = label,
            style = MaterialTheme.typography.labelSmall,
            fontWeight = FontWeight.Bold,
            color = FieldOnSurfaceVariant,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
        Spacer(Modifier.height(4.dp))
        Text(
            text = value,
            style = MaterialTheme.typography.titleMedium,
            fontWeight = FontWeight.Black,
            color = accent,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis
        )
    }
}

@Composable
private fun AdminSummaryLine(label: String, value: String, color: Color) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 3.dp),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(label, fontSize = 12.sp, color = FieldOnSurface)
        Text(value, fontSize = 12.sp, fontWeight = FontWeight.ExtraBold, color = color)
    }
}
