using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class PresupuestosModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public PresupuestosModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public PresupuestosViewModel Data { get; set; } = new();
    public CatalogosFormularioWebViewModel Catalogos { get; set; } = new();
    public bool EsAdmin => _roleService.EsAdmin;

    [BindProperty(SupportsGet = true)]
    public string? LoteFiltro { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? RubroDefault { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? MesFijos { get; set; }

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!_roleService.EsAdmin)
        {
            return RedirectToPage("/AccesoDenegado");
        }

        Data = await _dataService.GetPresupuestosDataAsync(LoteFiltro, MesFijos);
        MesFijos = Data.PeriodoMesFijos;
        Catalogos = await _dataService.GetCatalogosFormularioWebAsync();
        return Page();
    }

    // CRUD: Crear o Presupuestar Rubro (Alimento, Mano de Obra, Servicios, etc.)
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostCrearRubroPresupuestarioAsync(
        [FromForm] Guid loteId,
        [FromForm] Guid centroCostoId,
        [FromForm] string rubroNombre,
        [FromForm] decimal montoEstimado)
    {
        if (loteId == Guid.Empty || centroCostoId == Guid.Empty || string.IsNullOrWhiteSpace(rubroNombre))
        {
            MensajeError = "Debes seleccionar un lote, centro de costo y especificar el nombre del rubro presupuestario.";
            return RedirectToPage(new { LoteFiltro });
        }

        if (montoEstimado <= 0)
        {
            MensajeError = "El monto presupuestado estimado debe ser superior a cero.";
            return RedirectToPage(new { LoteFiltro });
        }

        var success = await _dataService.CrearPresupuestoRubroAsync(loteId, centroCostoId, rubroNombre, montoEstimado);
        if (success)
        {
            MensajeExito = $"Rubro presupuestario '{rubroNombre}' proyectado exitosamente por ${montoEstimado:N2} USD en PostgreSQL.";
        }
        else
        {
            MensajeError = "No se pudo guardar la línea presupuestaria.";
        }

        return RedirectToPage(new { LoteFiltro });
    }

    // CRUD: Actualizar Rubro Presupuestario
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostActualizarRubroPresupuestarioAsync(
        [FromForm] Guid id,
        [FromForm] string rubroNombre,
        [FromForm] decimal montoEstimado)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(rubroNombre) || montoEstimado <= 0)
        {
            MensajeError = "Datos de rubro no válidos para actualización presupuestal.";
            return RedirectToPage(new { LoteFiltro });
        }

        var success = await _dataService.ActualizarPresupuestoRubroAsync(id, rubroNombre, montoEstimado);
        if (success)
        {
            MensajeExito = $"Presupuesto de '{rubroNombre}' ajustado a ${montoEstimado:N2} USD.";
        }
        else
        {
            MensajeError = "No se pudo actualizar el rubro presupuestario.";
        }

        return RedirectToPage(new { LoteFiltro });
    }

    // CRUD: Eliminar Rubro Presupuestario
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarRubroPresupuestarioAsync([FromForm] Guid id)
    {
        if (id == Guid.Empty)
        {
            MensajeError = "ID de rubro presupuestario no válido.";
            return RedirectToPage(new { LoteFiltro });
        }

        var success = await _dataService.EliminarPresupuestoRubroAsync(id);
        if (success)
        {
            MensajeExito = "Rubro presupuestario eliminado de PostgreSQL con éxito.";
        }
        else
        {
            MensajeError = "No se pudo eliminar el rubro presupuestario.";
        }

        return RedirectToPage(new { LoteFiltro });
    }

    // CRUD: Registrar Gasto Operativo Real (Fijo/Estático o Variable/No Planificado, Lote opcional)
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostRegistrarGastoAsync(
        [FromForm] Guid? loteId,
        [FromForm] Guid centroCostoId,
        [FromForm] string tipoMovimiento,
        [FromForm] decimal monto,
        [FromForm] string moneda,
        [FromForm] string concepto,
        [FromForm] string? proveedor,
        [FromForm] DateTime fecha,
        [FromForm] string naturalezaGasto = "variable",
        [FromForm] string categoriaContable = "Operativo General",
        [FromForm] bool esPlanificado = true,
        [FromForm] string? numeroFactura = null,
        [FromForm] bool guardarComoPlantillaFija = false,
        [FromForm] bool soloProgramarPresupuesto = false,
        [FromForm] string frecuenciaFija = "mensual",
        [FromForm] int diaPagoFijo = 1,
        [FromForm] bool distribuirEnFechas = false,
        [FromForm] int? diaSemanaFijo = null,
        [FromForm] string? fechasPersonalizadasCsv = null)
    {
        if (monto <= 0)
        {
            MensajeError = "El monto del gasto debe ser superior a cero.";
            return RedirectToPage(new { LoteFiltro, Tab = "libro" });
        }

        if (centroCostoId == Guid.Empty)
        {
            MensajeError = "Debes seleccionar un centro de costo contable.";
            return RedirectToPage(new { LoteFiltro, Tab = "libro" });
        }

        if (!_roleService.EsAdmin && fecha.Date < DateTime.Today)
        {
            MensajeError = "Solo un Administrador puede registrar costos con fecha de días anteriores.";
            return RedirectToPage(new { LoteFiltro, Tab = "libro" });
        }

        var esUsd = string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase);
        var montoUsd = esUsd ? Math.Round(monto, 2) : Math.Round(monto / 36.80m, 2);
        var esFijo = string.Equals(naturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase);
        var diaSemanaEf = diaSemanaFijo is >= 0 and <= 6 ? diaSemanaFijo : (int)fecha.DayOfWeek;
        var diaPagoEf = diaPagoFijo is >= 1 and <= 31 ? diaPagoFijo : fecha.Day;
        var freqNorm = string.IsNullOrWhiteSpace(frecuenciaFija) ? "mensual" : frecuenciaFija.Trim().ToLowerInvariant();

        if (esFijo && soloProgramarPresupuesto)
        {
            var mesTarget = fecha.ToString("yyyy-MM");
            var cargarHoy = string.Equals(mesTarget, DateTime.Today.ToString("yyyy-MM"), StringComparison.Ordinal);
            var resPl = await _dataService.GuardarPlantillaGastoFijoAsync(new GastoFijoPlantillaInput
            {
                CentroCostoId = centroCostoId,
                LoteId = loteId,
                Nombre = concepto,
                CategoriaContable = categoriaContable,
                TipoMovimiento = tipoMovimiento,
                Frecuencia = freqNorm,
                DiaPago = diaPagoEf,
                DistribuirEnFechas = distribuirEnFechas,
                DiaSemana = diaSemanaEf,
                MonedaOriginal = esUsd ? "USD" : "NIO",
                MontoOriginal = monto,
                Proveedor = proveedor,
                Activo = true
            }, cargarMesActual: cargarHoy);
            if (resPl.Ok)
            {
                if (!cargarHoy)
                    await _dataService.CargarPresupuestoFijosMesAsync(mesTarget, actualizarPendientesDePlantilla: true);

                var fechasCalc = AgroPigDataService.CalcularFechasPagoCalendario(fecha, freqNorm, diaPagoEf, diaSemanaEf);
                var cuotasPrev = (fechasCalc.Count > 1 && distribuirEnFechas)
                    ? AgroPigDataService.DistribuirMontoEnCuotas(monto, fechasCalc.Count)
                    : Enumerable.Repeat(Math.Round(monto, 2), Math.Max(1, fechasCalc.Count)).ToList();
                var symP = esUsd ? "$" : "C$ ";
                MensajeExito = $"Presupuesto fijo '{concepto}' cargado para {mesTarget}: {fechasCalc.Count} pago(s) de {symP}{cuotasPrev[0]:N2} c/u agendados en el Calendario y listos para procesar.";
                return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesTarget });
            }
            MensajeError = resPl.Message;
            return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesTarget });
        }

        List<DateTime> fechasObjetivo = new();
        if (esFijo && distribuirEnFechas)
        {
            if (!string.IsNullOrWhiteSpace(fechasPersonalizadasCsv))
            {
                fechasObjetivo = fechasPersonalizadasCsv
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt) ? dt : (DateTime?)null)
                    .Where(dt => dt.HasValue)
                    .Select(dt => dt!.Value)
                    .Distinct()
                    .OrderBy(dt => dt)
                    .ToList();
            }

            if (fechasObjetivo.Count == 0)
            {
                fechasObjetivo = AgroPigDataService.CalcularFechasPagoCalendario(fecha, freqNorm, diaPagoEf, diaSemanaEf);
            }
        }
        else
        {
            fechasObjetivo.Add(fecha);
        }

        var cuotasUsd = AgroPigDataService.DistribuirMontoEnCuotas(montoUsd, fechasObjetivo.Count);
        var cuotasOrig = AgroPigDataService.DistribuirMontoEnCuotas(monto, fechasObjetivo.Count);
        var provEf = string.IsNullOrWhiteSpace(proveedor) ? "Granja Principal" : proveedor.Trim();
        var freqEtq = freqNorm switch
        {
            "semanal" => "Semanal",
            "quincenal" => "Quincenal",
            "mensual" => "Mensual",
            "bimestral" => "Bimestral",
            "anual" => "Anual",
            _ => "Fijo"
        };
        var sym = esUsd ? "$ " : "C$ ";
        int registrados = 0;

        for (int i = 0; i < fechasObjetivo.Count; i++)
        {
            var conceptoLinea = fechasObjetivo.Count > 1
                ? $"{concepto.Trim()} (Pago {i + 1}/{fechasObjetivo.Count} · {fechasObjetivo[i]:dd/MM/yyyy})"
                : concepto.Trim();

            var okLinea = await _dataService.RegistrarGastoOperativoAsync(
                loteId, centroCostoId, tipoMovimiento, cuotasUsd[i], conceptoLinea, provEf, fechasObjetivo[i],
                naturalezaGasto: esFijo ? "fijo" : "variable",
                categoriaContable: categoriaContable,
                esPlanificado: esFijo ? true : esPlanificado,
                numeroFactura: numeroFactura);

            if (okLinea)
            {
                registrados++;
                if (esFijo)
                {
                    var tituloAgenda = fechasObjetivo.Count > 1
                        ? $"Pago {freqEtq} ({i + 1}/{fechasObjetivo.Count}): {concepto.Trim()} — {sym}{cuotasOrig[i]:N2}"
                        : $"Pago Fijo: {concepto.Trim()} — {sym}{cuotasOrig[i]:N2}";
                    var descAgenda = $"[Gasto Fijo Asentado] Pago {i + 1}/{fechasObjetivo.Count} · Monto: {sym}{cuotasOrig[i]:N2} (${cuotasUsd[i]:N2} USD) · Cat: {categoriaContable} · Proveedor: {provEf}.";
                    var estAgenda = fechasObjetivo[i].Date <= DateTime.Today ? "completada" : "pendiente";
                    await _dataService.RegistrarPagoFijoEnAgendaAsync(
                        tituloAgenda,
                        descAgenda,
                        fechasObjetivo[i],
                        estado: estAgenda,
                        observaciones: $"PAGO_FIJO_DIRECTO|{fechasObjetivo[i]:yyyy-MM}");
                }
            }
        }

        if (registrados > 0)
        {
            var fechasTxt = string.Join(", ", fechasObjetivo.Select(f => f.ToString("dd/MM")));
            if (esFijo && guardarComoPlantillaFija)
            {
                await _dataService.GuardarPlantillaGastoFijoAsync(new GastoFijoPlantillaInput
                {
                    CentroCostoId = centroCostoId,
                    LoteId = loteId,
                    Nombre = concepto,
                    CategoriaContable = categoriaContable,
                    TipoMovimiento = tipoMovimiento,
                    Frecuencia = freqNorm,
                    DiaPago = diaPagoEf,
                    DistribuirEnFechas = distribuirEnFechas,
                    DiaSemana = diaSemanaEf,
                    MonedaOriginal = esUsd ? "USD" : "NIO",
                    MontoOriginal = monto,
                    Proveedor = proveedor,
                    Activo = true
                }, cargarMesActual: false);
                MensajeExito = fechasObjetivo.Count > 1
                    ? $"Gasto FIJO distribuido en {registrados} fechas ({fechasTxt}) de {sym}{cuotasOrig[0]:N2} c/u, agendado en Calendario y guardado como plantilla."
                    : $"Gasto FIJO de {(esUsd ? $"${monto:N2} USD" : $"C$ {monto:N2}")} (${montoUsd:N2} USD) asentado ({fechasTxt}), agendado y guardado como plantilla recurrente.";
            }
            else
            {
                var tipoEtiqueta = esFijo ? "Fijo / Estático" : (esPlanificado ? "Variable Planificado" : "Variable No Planificado");
                MensajeExito = fechasObjetivo.Count > 1
                    ? $"Gasto [{tipoEtiqueta}] de {(esUsd ? $"${monto:N2} USD" : $"C$ {monto:N2}")} dividido en {registrados} pagos de {sym}{cuotasOrig[0]:N2} c/u ({fechasTxt}) y agregado a la Agenda."
                    : $"Gasto [{tipoEtiqueta}] de {(esUsd ? $"${monto:N2} USD" : $"C$ {monto:N2}")} (${montoUsd:N2} USD) asentado en Contabilidad" + (esFijo ? " y agregado a la Agenda." : ".");
            }
        }
        else
        {
            MensajeError = "Error al asentar la transacción en PostgreSQL.";
        }

        return RedirectToPage(new { LoteFiltro, Tab = "libro" });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostGuardarPlantillaFijaAsync([FromForm] GastoFijoPlantillaInput input, [FromForm] string? mesFijos = null)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        bool esEdicion = input.Id.HasValue && input.Id.Value != Guid.Empty;
        bool soloDesdeHoy = esEdicion && !(input.AplicarAPendientesPasadas && _roleService.EsAdmin);
        var (ok, msg) = await _dataService.GuardarPlantillaGastoFijoAsync(input);
        if (ok && mesNorm != DateTime.Today.ToString("yyyy-MM"))
            await _dataService.CargarPresupuestoFijosMesAsync(mesNorm, actualizarPendientesDePlantilla: true, soloDesdeHoy: soloDesdeHoy);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostTogglePlantillaFijaAsync([FromForm] Guid id, [FromForm] bool activo, [FromForm] string? mesFijos = null)
    {
        var (ok, msg) = await _dataService.TogglePlantillaGastoFijoAsync(id, activo);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = AgroPigDataService.NormalizarPeriodoMes(mesFijos) });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarPlantillaFijaAsync([FromForm] Guid id, [FromForm] string? mesFijos = null)
    {
        var (ok, msg) = await _dataService.EliminarPlantillaGastoFijoAsync(id);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = AgroPigDataService.NormalizarPeriodoMes(mesFijos) });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostAplicarPlantillaFijaAsync([FromForm] Guid id, [FromForm] DateTime? fecha, [FromForm] string? mesFijos = null)
    {
        var (ok, msg) = await _dataService.AplicarPlantillaGastoFijoAsync(id, fecha ?? DateTime.Today);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = AgroPigDataService.NormalizarPeriodoMes(mesFijos) });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostAplicarFijosMesAsync([FromForm] DateTime? fecha, [FromForm] string? mesFijos = null)
    {
        var (ok, msg) = await _dataService.AplicarTodosGastosFijosDelMesAsync(fecha ?? DateTime.Today);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = AgroPigDataService.NormalizarPeriodoMes(mesFijos) });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostCargarPresupuestoFijosMesAsync([FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg, _) = await _dataService.CargarPresupuestoFijosMesAsync(mesNorm, actualizarPendientesDePlantilla: true);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostProcesarPagoCuotaFijaAsync(
        [FromForm] Guid cuotaId,
        [FromForm] decimal montoReal,
        [FromForm] string moneda,
        [FromForm] DateTime fechaPagoReal,
        [FromForm] string? numeroFactura,
        [FromForm] string? observaciones,
        [FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg) = await _dataService.ProcesarPagoCuotaFijaAsync(cuotaId, montoReal, moneda, fechaPagoReal, numeroFactura, observaciones);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostRevertirPagoCuotaFijaAsync([FromForm] Guid cuotaId, [FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg) = await _dataService.RevertirPagoCuotaFijaAsync(cuotaId);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostProcesarPendientesMesAsync([FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg) = await _dataService.ProcesarTodasCuotasPendientesMesAsync(mesNorm);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEditarCuotaFijaAsync(
        [FromForm] Guid cuotaId,
        [FromForm] DateTime fechaProgramada,
        [FromForm] decimal montoPresupuestado,
        [FromForm] string moneda,
        [FromForm] decimal? montoPagadoReal,
        [FromForm] DateTime? fechaPagoReal,
        [FromForm] string? numeroFactura,
        [FromForm] string? observaciones,
        [FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg) = await _dataService.ActualizarCuotaFijaAsync(
            cuotaId, fechaProgramada, montoPresupuestado, moneda,
            montoPagadoReal, fechaPagoReal, numeroFactura, observaciones);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarCuotaFijaAsync([FromForm] Guid cuotaId, [FromForm] string? mesFijos)
    {
        var mesNorm = AgroPigDataService.NormalizarPeriodoMes(mesFijos);
        var (ok, msg) = await _dataService.EliminarCuotaFijaAsync(cuotaId);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "fijos", MesFijos = mesNorm });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostGuardarCentroCostoAsync([FromForm] CentroCostoInput input)
    {
        var (ok, msg) = await _dataService.GuardarCentroCostoAsync(input);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "centros" });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarCentroCostoAsync([FromForm] Guid id)
    {
        if (id == Guid.Empty)
        {
            MensajeError = "Centro de costo no válido.";
            return RedirectToPage(new { LoteFiltro, Tab = "centros" });
        }
        var (ok, msg) = await _dataService.EliminarCentroCostoAsync(id);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "centros" });
    }

    // CRUD: Editar Labor / Gasto Operativo existente (Corte diario: días anteriores solo Administrador)
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEditarGastoAsync(
        [FromForm] Guid transaccionId,
        [FromForm] Guid? loteId,
        [FromForm] Guid centroCostoId,
        [FromForm] DateTime fecha,
        [FromForm] decimal monto,
        [FromForm] string moneda,
        [FromForm] string concepto,
        [FromForm] string? proveedor,
        [FromForm] string naturalezaGasto = "variable",
        [FromForm] string categoriaContable = "Operativo General",
        [FromForm] bool esPlanificado = true,
        [FromForm] string? numeroFactura = null,
        [FromForm] string? tipoMovimiento = null)
    {
        var (ok, msg) = await _dataService.ActualizarGastoOperativoAsync(
            transaccionId, loteId, centroCostoId, fecha, monto, moneda,
            concepto, proveedor, naturalezaGasto, categoriaContable, esPlanificado, numeroFactura, tipoMovimiento);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { LoteFiltro, Tab = "libro" });
    }

    // CRUD: Eliminar o Anular Gasto Operativo Real
    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarGastoAsync([FromForm] Guid transaccionId)
    {
        if (transaccionId == Guid.Empty)
        {
            MensajeError = "ID de transacción no válido.";
            return RedirectToPage(new { LoteFiltro, Tab = "libro" });
        }

        var (ok, msg) = await _dataService.EliminarGastoOperativoConResultadoAsync(transaccionId);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;

        return RedirectToPage(new { LoteFiltro, Tab = "libro" });
    }

    // Operario / Campo: Reportar consumo de alimento (gasto en CC-ALIM y salida de kardex)
    [RequierePolitica(Policies.AlimentacionRegistrar)]
    public async Task<IActionResult> OnPostReportarConsumoAlimentoAsync(
        [FromForm] Guid loteId,
        [FromForm] Guid insumoId,
        [FromForm] decimal cantidad,
        [FromForm] string unidadMedida,
        [FromForm] DateTime fecha,
        [FromForm] string observaciones)
    {
        if (loteId == Guid.Empty || insumoId == Guid.Empty || cantidad <= 0)
        {
            MensajeError = "Debe seleccionar un lote, el tipo de alimento balanceado y una cantidad mayor a cero.";
            return RedirectToPage(new { LoteFiltro });
        }

        bool success;
        try
        {
            success = await _dataService.RegistrarConsumoAlimentoGastoAsync(
                loteId, insumoId, cantidad, unidadMedida, fecha, observaciones);
        }
        catch (InvalidOperationException ex)
        {
            MensajeError = ex.Message;
            return RedirectToPage(new { LoteFiltro });
        }

        if (success)
        {
            MensajeExito = $"Consumo de alimento ({cantidad} {unidadMedida}) asentado correctamente en PostgreSQL: descontado de Kardex/Silo e imputado al presupuesto de alimentación (CC-ALIM).";
        }
        else
        {
            MensajeError = "No se pudo procesar el consumo de alimento en la base de datos.";
        }

        return RedirectToPage(new { LoteFiltro });
    }

    // Veterinario / Clínica: Aplicar medicamento con kit completo descartable (jeringa, aguja, yodo, torunda)
    // Descuenta dosis de frasco (ej. 100ml -> 95ml), descuenta insumos de Kardex y asienta auditoría
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostAplicarMedicamentoAsync(
        [FromForm] Guid? loteId,
        [FromForm] string? crotalCerda,
        [FromForm] string? galponJaula,
        [FromForm] Guid insumoId,
        [FromForm] decimal dosis,
        [FromForm] string unidadMedida,
        [FromForm] decimal volumenFrascoInicial,
        [FromForm] DateTime fecha,
        [FromForm] string diagnostico,
        [FromForm] string viaAdministracion,
        [FromForm] bool incluyeJeringa,
        [FromForm] string? tipoJeringa,
        [FromForm] bool incluyeAguja,
        [FromForm] string? tipoAguja,
        [FromForm] bool incluyeYodo,
        [FromForm] decimal? volumenYodoMl,
        [FromForm] bool incluyeTorunda,
        [FromForm] string? veterinarioNombre,
        [FromForm] string? matriculaVeterinario)
    {
        if (insumoId == Guid.Empty || dosis <= 0)
        {
            MensajeError = "Debe seleccionar el medicamento o vacuna y una dosis superior a cero.";
            return RedirectToPage(new { LoteFiltro });
        }

        // El animal debe identificarse explícitamente: ya no se asume un crotal ni una ubicación por defecto
        if (string.IsNullOrWhiteSpace(crotalCerda) && !loteId.HasValue)
        {
            MensajeError = "Indica el crotal del animal tratado o selecciona el lote al que pertenece.";
            return RedirectToPage(new { LoteFiltro });
        }

        string crotal = string.IsNullOrWhiteSpace(crotalCerda) ? "LOTE" : crotalCerda.Trim().ToUpper();
        string ubicacion = string.IsNullOrWhiteSpace(galponJaula) ? "Sin especificar" : galponJaula.Trim();
        string jeringa = string.IsNullOrWhiteSpace(tipoJeringa) ? "5 ml Descartable" : tipoJeringa.Trim();
        string aguja = string.IsNullOrWhiteSpace(tipoAguja) ? "16G x 1.5\"" : tipoAguja.Trim();
        decimal yodoMl = volumenYodoMl ?? 5.0m;

        // Responsable clínico: siempre la persona autenticada (el formulario ya no puede suplantar a otro veterinario)
        var perfil = _roleService.CurrentUser;
        string vet = perfil.Nombre;
        string mat = string.IsNullOrWhiteSpace(perfil.Matricula) ? "S/N" : perfil.Matricula;
        decimal volInicial = volumenFrascoInicial > 0 ? volumenFrascoInicial : 100.0m;
        decimal volRestante = Math.Max(0m, volInicial - dosis);

        bool success;
        try
        {
            success = await _dataService.RegistrarAplicacionMedicaGastoAsync(
                loteId,
                crotalCerda: crotal,
                galponJaula: ubicacion,
                insumoId: insumoId,
                dosis: dosis,
                unidadMedida: unidadMedida,
                volumenFrascoInicial: volInicial,
                fecha: fecha,
                diagnostico: diagnostico,
                viaAdministracion: viaAdministracion,
                incluyeJeringa: incluyeJeringa,
                tipoJeringa: jeringa,
                incluyeAguja: incluyeAguja,
                tipoAguja: aguja,
                incluyeYodo: incluyeYodo,
                volumenYodoMl: yodoMl,
                incluyeTorunda: incluyeTorunda,
                veterinarioResponsable: vet,
                matriculaVeterinario: mat);
        }
        catch (InvalidOperationException ex)
        {
            MensajeError = ex.Message;
            return RedirectToPage(new { LoteFiltro });
        }

        if (success)
        {
            MensajeExito = $"Tratamiento registrado con éxito en [{crotal}]: dosis de {dosis:0.#} {unidadMedida} descontada del frasco ({volInicial:0} ml -> {volRestante:0} ml restantes). Insumos clínicos descontados del inventario Kardex y gasto imputado a CC-SAN. Responsable: {vet}.";
        }
        else
        {
            MensajeError = "No se pudo procesar la aplicación médica en la base de datos.";
        }

        return RedirectToPage(new { LoteFiltro });
    }
}
