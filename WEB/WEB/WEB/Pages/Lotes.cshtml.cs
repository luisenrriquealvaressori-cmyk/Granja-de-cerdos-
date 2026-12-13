using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class LotesModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public LotesModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public LotesPageViewModel Data { get; set; } = new();
    public List<string> ProveedoresDisponibles { get; set; } = new();

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetLotesPlanningDataAsync(_roleService.CurrentRoleName);
        ProveedoresDisponibles = await _dataService.GetProveedoresNombresActivosAsync();
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostCrearLoteAsync(
        [FromForm] string? codigoLote,
        [FromForm] string etapa,
        [FromForm] Guid galponId,
        [FromForm] int cantidad,
        [FromForm] decimal pesoEntrada,
        [FromForm] DateTime fechaIngreso,
        [FromForm] Guid lineaGeneticaId,
        [FromForm] string procedencia,
        [FromForm] string origenIngreso = "nacimiento_granja",
        [FromForm] string? proveedorCompra = null,
        [FromForm] decimal costoUnitario = 0m,
        [FromForm] string monedaCosto = "NIO",
        [FromForm] string? numeroFactura = null,
        [FromForm] bool registrarGastoFinanzas = true,
        [FromForm] Guid? jaulaDestinoId = null,
        [FromForm] string? prefijoCrotal = null,
        [FromForm] int? cantidadHembras = null,
        [FromForm] int? cantidadMachos = null,
        [FromForm] string finProductivo = "engorde")
    {
        if (cantidad <= 0 || pesoEntrada <= 0)
        {
            MensajeError = "La cantidad de cabezas y el peso de entrada deben ser mayores a cero.";
            return RedirectToPage();
        }

        try
        {
            var codigo = await _dataService.CrearLoteProduccionAsync(
                etapa, galponId, cantidad, pesoEntrada, fechaIngreso, lineaGeneticaId, procedencia, codigoLote, finProductivo);

            var esCompra = string.Equals(origenIngreso, "compra_externa", StringComparison.OrdinalIgnoreCase);
            if (esCompra)
            {
                await _dataService.ActualizarOrigenLoteYRegistrarCompraAsync(
                    codigo, origenIngreso, proveedorCompra, costoUnitario, monedaCosto, numeroFactura, registrarGastoFinanzas);
            }

            if (jaulaDestinoId.HasValue && jaulaDestinoId.Value != Guid.Empty)
            {
                var resJ = await _dataService.MeterLoteCompletoEnJaulaAsync(
                    null, codigo, jaulaDestinoId.Value, null, prefijoCrotal, "Mixto",
                    origenIngreso, proveedorCompra, costoUnitario, monedaCosto, numeroFactura, registrarGasto: false,
                    cantidadHembras: cantidadHembras, cantidadMachos: cantidadMachos);
                MensajeExito = resJ.Ok
                    ? $"¡Lote {codigo} aperturado y alojado en jaula! {resJ.Message}"
                    : $"Lote {codigo} aperturado, pero aviso al asignar jaula: {resJ.Message}";
            }
            else
            {
                MensajeExito = $"¡Lote {codigo} aperturado y persistido en PostgreSQL exitosamente con matriz presupuestaria automática!";
            }
        }
        catch (InvalidOperationException ex)
        {
            MensajeError = ex.Message;
        }
        return RedirectToPage();
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostMeterLoteEnJaulaAsync(
        [FromForm] Guid loteId,
        [FromForm] Guid? jaulaId = null,
        [FromForm] string? prefijoCrotal = null,
        [FromForm] string sexo = "Mixto",
        [FromForm] string origenIngreso = "nacimiento_granja",
        [FromForm] string? proveedorCompra = null,
        [FromForm] decimal costoUnitario = 0m,
        [FromForm] string monedaCosto = "NIO",
        [FromForm] string? numeroFactura = null,
        [FromForm] bool registrarGastoFinanzas = true,
        [FromForm] int? cantidadHembras = null,
        [FromForm] int? cantidadMachos = null,
        [FromForm] string tipoMacho = "Macho",
        [FromForm] string? distribucionEtapasJson = null)
    {
        var res = await _dataService.MeterLoteCompletoEnJaulaAsync(
            loteId, null, jaulaId, null, prefijoCrotal, sexo,
            origenIngreso, proveedorCompra, costoUnitario, monedaCosto, numeroFactura, registrarGastoFinanzas,
            cantidadHembras, cantidadMachos, tipoMacho, null, distribucionEtapasJson);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage();
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEditarLoteAsync(
        [FromForm] Guid loteId,
        [FromForm] string codigoLote,
        [FromForm] string etapa,
        [FromForm] Guid galponId,
        [FromForm] int cantidadActual,
        [FromForm] decimal pesoPromedioKg,
        [FromForm] DateTime fechaInicio,
        [FromForm] DateTime? fechaCierreEstimada,
        [FromForm] Guid? lineaGeneticaId,
        [FromForm] string procedencia,
        [FromForm] string estado,
        [FromForm] string finProductivo = "engorde")
    {
        var (ok, msg) = await _dataService.ActualizarLoteProduccionAsync(
            loteId, codigoLote, etapa, galponId, cantidadActual, pesoPromedioKg,
            fechaInicio, fechaCierreEstimada, lineaGeneticaId, procedencia, estado, finProductivo);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage();
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEliminarLoteAsync([FromForm] Guid loteId)
    {
        var (ok, msg) = await _dataService.EliminarLoteProduccionAsync(loteId);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage();
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGuardarGalponAsync(
        [FromForm] Guid? galponId,
        [FromForm] string codigo,
        [FromForm] string nombre,
        [FromForm] string tipoSistema,
        [FromForm] int capacidadCabezas,
        [FromForm] decimal temperatura,
        [FromForm] decimal humedad)
    {
        var (ok, msg) = await _dataService.GuardarGalponAsync(
            galponId, codigo, nombre, tipoSistema, capacidadCabezas, temperatura, humedad);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { tab = "infra" });
    }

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
        [FromForm] string? tipoInstalacion)
    {
        var (ok, msg) = await _dataService.GuardarJaulaCorralAsync(
            jaulaId, galponId, codigo, nombre, etapaZootecnica, largoMetros, anchoMetros,
            capacidadLechones, capacidadAdultos, capacidadMaxima, tipoInstalacion ?? "");
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { tab = "infra" });
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostEliminarJaulaAsync([FromForm] Guid jaulaId)
    {
        var (ok, msg) = await _dataService.DesactivarJaulaCorralAsync(jaulaId);
        if (ok) MensajeExito = msg;
        else MensajeError = msg;
        return RedirectToPage(new { tab = "infra" });
    }
}
