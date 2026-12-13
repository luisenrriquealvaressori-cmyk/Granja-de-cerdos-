using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class ReproduccionModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public ReproduccionModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public ReproduccionPageViewModel Data { get; set; } = new();
    public CatalogosFormularioWebViewModel Catalogos { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string Tab { get; set; } = "radar";

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetReproduccionDataAsync();
        Catalogos = await _dataService.GetCatalogosFormularioWebAsync();
    }

    // Inseminación Artificial (IA) / Monta
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostRegistrarServicioAsync(
        [FromForm] string caravana,
        [FromForm] Guid? verracoId,
        [FromForm] string tecnica,
        [FromForm] string turno,
        [FromForm] DateTime fecha)
    {
        if (string.IsNullOrWhiteSpace(caravana))
        {
            MensajeError = "Debe especificar la caravana de la cerda reproductora.";
            return RedirectToPage();
        }

        var success = await _dataService.RegistrarServicioIaAsync(caravana, verracoId, tecnica, turno, fecha);

        if (success)
        {
            MensajeExito = $"Servicio IA para la cerda '{caravana}' registrado en PostgreSQL. El trigger programó ecografía (+28d), traslado (+107d) y parto (+114d).";
        }
        else
        {
            MensajeError = $"No se encontró la cerda con caravana '{caravana}' en el plantel activo.";
        }

        return RedirectToPage();
    }

    // Registro de Parto (Secuencia Biológica: Cerda gestante a término -> Parto en Maternidad)
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostRegistrarPartoAsync(
        [FromForm] Guid cerdaId,
        [FromForm] int totalNacidos,
        [FromForm] int nacidosVivos,
        [FromForm] int nacidosMuertos,
        [FromForm] int momias,
        [FromForm] decimal pesoTotalCamadaKg,
        [FromForm] string jaulaMaternidad,
        [FromForm] bool asistenciaObstetrica,
        [FromForm] decimal condicionCorporal,
        [FromForm] int duracionMinutos,
        [FromForm] string observaciones,
        [FromForm] DateTime fechaHora)
    {
        if (cerdaId == Guid.Empty)
        {
            MensajeError = "Debe seleccionar una cerda reproductora válida.";
            return RedirectToPage();
        }

        if (totalNacidos <= 0 && nacidosVivos <= 0)
        {
            MensajeError = "El número de lechones nacidos vivos debe ser superior a cero.";
            return RedirectToPage();
        }

        if (nacidosVivos < 0 || nacidosMuertos < 0 || momias < 0 || pesoTotalCamadaKg < 0)
        {
            MensajeError = "Los valores del parto no pueden ser negativos.";
            return RedirectToPage();
        }

        // El total siempre se deriva de la suma de sus componentes (vivos + muertos + momias)
        totalNacidos = nacidosVivos + nacidosMuertos + momias;

        var success = await _dataService.RegistrarPartoAsync(
            cerdaId,
            totalNacidos,
            nacidosVivos,
            nacidosMuertos,
            momias,
            pesoTotalCamadaKg,
            jaulaMaternidad,
            asistenciaObstetrica,
            condicionCorporal,
            duracionMinutos,
            observaciones,
            fechaHora
        );

        if (success)
        {
            MensajeExito = $"¡Parto registrado con éxito en PostgreSQL! {nacidosVivos} lechones vivos, {nacidosMuertos} mortinatos, {momias} momias. La cerda avanzó a estado 'lactante_maternidad' en la jaula '{jaulaMaternidad}'.";
        }
        else
        {
            MensajeError = "No se pudo registrar el parto en la base de datos.";
        }

        return RedirectToPage();
    }

    // Registro de Destete (Lactancia -> Vacía / Espera Celo)
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostRegistrarDesteteAsync(
        [FromForm] Guid cerdaId,
        [FromForm] int lechonesDestetados,
        [FromForm] decimal pesoTotalDesteteKg,
        [FromForm] DateTime fechaDestete,
        [FromForm] decimal condicionCorporal = 3.0m,
        [FromForm] bool madreEnObservacion = false,
        [FromForm] string? observaciones = null)
    {
        var res = await _dataService.RegistrarDesteteAsync(
            cerdaId, lechonesDestetados, pesoTotalDesteteKg, fechaDestete,
            condicionCorporal, madreEnObservacion, observaciones);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "padron" });
    }

    // CRUD Padrón de Cerdas Reproductoras
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostGuardarCerdaAsync([FromForm] CerdaReproductoraInput input)
    {
        var res = await _dataService.GuardarCerdaReproductoraAsync(input);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "padron" });
    }

    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostToggleCerdaAsync([FromForm] Guid id)
    {
        var ok = await _dataService.ToggleCerdaActivaAsync(id);
        if (ok) MensajeExito = "Estado operativo de la cerda reproductora actualizado.";
        else MensajeError = "No se encontró la cerda especificada.";
        return RedirectToPage(new { tab = "padron" });
    }

    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostEliminarCerdaAsync([FromForm] Guid id)
    {
        var res = await _dataService.EliminarCerdaReproductoraAsync(id);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "padron" });
    }

    // Apartar hembra existente del Padrón de Cerdos hacia Reproducción
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostApartarCerdaAsync(
        [FromForm] Guid cerdoIndividualId,
        [FromForm] string estadoFisiologico = "primeriza_reemplazo",
        [FromForm] Guid? galponId = null,
        [FromForm] string? jaulaNumero = null,
        [FromForm] DateTime? fechaApartado = null,
        [FromForm] int paridad = 0,
        [FromForm] string? observaciones = null)
    {
        var res = await _dataService.ApartarCerdaComoReproductoraAsync(
            cerdoIndividualId, estadoFisiologico, galponId, jaulaNumero, fechaApartado, paridad, observaciones);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "padron" });
    }

    // CRUD Verracos & Dosis Seminales
    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostGuardarVerracoAsync([FromForm] VerracoSemenInput input)
    {
        var res = await _dataService.GuardarVerracoSemenAsync(input);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "verracos" });
    }

    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostToggleVerracoAsync([FromForm] Guid id)
    {
        var ok = await _dataService.ToggleVerracoActivoAsync(id);
        if (ok) MensajeExito = "Disponibilidad del verraco/dosis actualizada.";
        else MensajeError = "No se encontró el verraco especificado.";
        return RedirectToPage(new { tab = "verracos" });
    }

    [RequierePolitica(Policies.SanidadRegistrar)]
    public async Task<IActionResult> OnPostEliminarVerracoAsync([FromForm] Guid id)
    {
        var res = await _dataService.EliminarVerracoSemenAsync(id);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "verracos" });
    }
}
