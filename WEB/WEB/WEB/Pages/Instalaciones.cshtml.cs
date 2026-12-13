using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

[Authorize]
public class InstalacionesModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public InstalacionesModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public InstalacionesPageViewModel Data { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string Tab { get; set; } = "mapa";

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetInstalacionesPageDataAsync(_roleService.EsAdmin);
    }

    private IActionResult Redirigir((bool Ok, string Message) res, string? returnTab, string defaultTab)
    {
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;

        var targetTab = (returnTab ?? defaultTab).Trim().ToLowerInvariant();
        if (targetTab is not ("mapa" or "jaulas" or "silos" or "sensores"))
            targetTab = defaultTab;

        return RedirectToPage(new { tab = targetTab });
    }

    // 1. Galpones / Naves
    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGuardarGalponAsync(
        [FromForm] Guid? galponId,
        [FromForm] string codigo,
        [FromForm] string nombre,
        [FromForm] string tipoSistema,
        [FromForm] int capacidadCabezas,
        [FromForm] decimal temperatura,
        [FromForm] decimal humedad,
        [FromForm] string? estadoSanitizacion)
    {
        var res = await _dataService.GuardarGalponAsync(
            galponId, codigo, nombre, tipoSistema, capacidadCabezas, temperatura, humedad, estadoSanitizacion);
        return Redirigir(res, "mapa", "mapa");
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostToggleGalponAsync([FromForm] Guid id)
        => Redirigir(await _dataService.ToggleGalponActivoAsync(id), "mapa", "mapa");

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEliminarGalponAsync([FromForm] Guid id)
        => Redirigir(await _dataService.EliminarGalponAsync(id), "mapa", "mapa");

    // 2. Jaulas & Corrales (Individual y en Lote)
    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGuardarJaulaAsync(
        [FromForm] Guid? jaulaId,
        [FromForm] Guid galponId,
        [FromForm] string codigo,
        [FromForm] string nombre,
        [FromForm] string etapaZootecnica,
        [FromForm] decimal largoMetros,
        [FromForm] decimal anchoMetros,
        [FromForm] int capacidadLechones,
        [FromForm] int capacidadAdultos,
        [FromForm] int capacidadMaxima,
        [FromForm] string? tipoInstalacion,
        [FromForm] string? observaciones,
        [FromForm] int? numeroJaula,
        [FromForm] string? returnTab)
    {
        var res = await _dataService.GuardarJaulaCorralAsync(
            jaulaId, galponId, codigo, nombre, etapaZootecnica,
            largoMetros, anchoMetros, capacidadLechones, capacidadAdultos,
            capacidadMaxima, tipoInstalacion ?? "", observaciones, numeroJaula);
        return Redirigir(res, returnTab, "mapa");
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGenerarJaulasLoteAsync([FromForm] GenerarJaulasLoteInput input, [FromForm] string? returnTab)
        => Redirigir(await _dataService.GenerarJaulasEnLoteAsync(input), returnTab, "mapa");

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostToggleJaulaAsync([FromForm] Guid id, [FromForm] string? returnTab)
        => Redirigir(await _dataService.ToggleJaulaActivaAsync(id), returnTab, "mapa");

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEliminarJaulaAsync([FromForm] Guid id, [FromForm] string? returnTab)
        => Redirigir(await _dataService.EliminarJaulaCorralAsync(id), returnTab, "mapa");

    // 3. Silos & Depósitos (Solo Administrador)
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarSiloAsync([FromForm] SiloDepositoInput input)
        => Redirigir(await _dataService.GuardarSiloDepositoAsync(input), "silos", "silos");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostAjustarNivelSiloAsync(
        [FromForm] Guid id,
        [FromForm] decimal nuevoNivelKg,
        [FromForm] string? estadoSensor)
        => Redirigir(await _dataService.AjustarNivelSiloAsync(id, nuevoNivelKg, estadoSensor), "silos", "silos");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarSiloAsync([FromForm] Guid id)
        => Redirigir(await _dataService.EliminarSiloDepositoAsync(id), "silos", "silos");

    // 4. Sensores de Telemetría
    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGuardarSensorAsync([FromForm] SensorTelemetriaInput input)
        => Redirigir(await _dataService.GuardarSensorTelemetriaAsync(input), "sensores", "sensores");

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEliminarSensorAsync([FromForm] Guid id)
        => Redirigir(await _dataService.EliminarSensorTelemetriaAsync(id), "sensores", "sensores");

    // 5. Operativa en Jaulas: Ingreso directo de 1 o varios cerdos, Traslado entre jaulas y Consumo rápido de alimento
    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostRegistrarCerdosEnJaulaAsync(
        [FromForm] RegistroLoteCerdosJaulaInput input,
        [FromForm] string? returnTab = "mapa")
    {
        if (!_roleService.EsAdmin)
        {
            input.CostoUnitario = 0m;
            input.RegistrarGastoFinanzas = false;
        }
        var (ok, message, _, _) = await _dataService.RegistrarVariosCerdosEnJaulaAsync(input);
        return Redirigir((ok, message), returnTab, "mapa");
    }

    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostTrasladarCerdosAsync(
        [FromForm] List<Guid>? cerdoIds,
        [FromForm] Guid? jaulaOrigenId,
        [FromForm] Guid jaulaDestinoId,
        [FromForm] string? nuevaEtapa = "auto",
        [FromForm] string? observaciones = null,
        [FromForm] string? returnTab = "mapa")
    {
        var (ok, message, _) = await _dataService.TrasladarCerdosJaulaAsync(
            cerdoIds, jaulaOrigenId, jaulaDestinoId, nuevaEtapa, observaciones);
        return Redirigir((ok, message), returnTab, "mapa");
    }

    [RequierePolitica(Policies.AlimentacionRegistrar)]
    public async Task<IActionResult> OnPostRegistrarAlimentoJaulaAsync(
        [FromForm] Guid loteId,
        [FromForm] Guid insumoId,
        [FromForm] decimal cantidad,
        [FromForm] string? unidadMedida = "kg",
        [FromForm] DateTime? fecha = null,
        [FromForm] string? observaciones = null,
        [FromForm] string? jaulaCodigo = null,
        [FromForm] string? returnTab = "mapa")
    {
        if (loteId == Guid.Empty)
            return Redirigir((false, "Selecciona el lote asociado a la jaula para imputar el consumo."), returnTab, "mapa");
        if (insumoId == Guid.Empty || cantidad <= 0m)
            return Redirigir((false, "Selecciona un alimento y una cantidad mayor que cero."), returnTab, "mapa");

        try
        {
            bool esLibra = string.Equals(unidadMedida, "lb", StringComparison.OrdinalIgnoreCase);
            decimal cantidadKg = esLibra ? Math.Round(cantidad / 2.20462m, 2) : cantidad;
            var notaLb = esLibra ? $" ({cantidad:0.##} lb ≈ {cantidadKg:0.##} kg)" : "";
            var obsFinal = string.IsNullOrWhiteSpace(jaulaCodigo)
                ? $"{(observaciones ?? "Consumo registrado desde Jaula")}{notaLb}"
                : $"[Jaula {jaulaCodigo}] {(string.IsNullOrWhiteSpace(observaciones) ? "Consumo diario" : observaciones)}{notaLb}";
            var ok = await _dataService.RegistrarConsumoAlimentoGastoAsync(
                loteId, insumoId, cantidadKg, "kg", fecha ?? DateTime.Today, obsFinal);
            return Redirigir((ok, ok
                ? $"Consumo de {cantidad:0.##} {(esLibra ? "lb" : "kg")} ({cantidadKg:0.##} kg) registrado en Kardex y atribuido al lote."
                : "No se pudo registrar el consumo de alimento."), returnTab, "mapa");
        }
        catch (InvalidOperationException ex)
        {
            return Redirigir((false, ex.Message), returnTab, "mapa");
        }
        catch (Exception ex)
        {
            return Redirigir((false, $"Error registrando alimento: {ex.Message}"), returnTab, "mapa");
        }
    }
}
