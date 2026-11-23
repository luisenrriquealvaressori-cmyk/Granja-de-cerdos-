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

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetLotesPlanningDataAsync(_roleService.CurrentRoleName);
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
        [FromForm] string procedencia)
    {
        if (cantidad <= 0 || pesoEntrada <= 0)
        {
            MensajeError = "La cantidad de cabezas y el peso de entrada deben ser mayores a cero.";
            return RedirectToPage();
        }

        try
        {
            var codigo = await _dataService.CrearLoteProduccionAsync(
                etapa, galponId, cantidad, pesoEntrada, fechaIngreso, lineaGeneticaId, procedencia, codigoLote);

            MensajeExito = $"¡Lote {codigo} aperturado y persistido en PostgreSQL exitosamente con matriz presupuestaria automática!";
        }
        catch (InvalidOperationException ex)
        {
            MensajeError = ex.Message;
        }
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
        [FromForm] string estado)
    {
        var (ok, msg) = await _dataService.ActualizarLoteProduccionAsync(
            loteId, codigoLote, etapa, galponId, cantidadActual, pesoPromedioKg,
            fechaInicio, fechaCierreEstimada, lineaGeneticaId, procedencia, estado);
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
