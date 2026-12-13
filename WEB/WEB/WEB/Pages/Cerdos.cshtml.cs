using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class CerdosModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    private readonly ILogger<CerdosModel> _logger;

    public CerdosModel(AgroPigDataService dataService, UserRoleService roleService, ILogger<CerdosModel> logger)
    {
        _logger = logger;
        _dataService = dataService;
        _roleService = roleService;
    }

    public CerdosPageViewModel Data { get; set; } = new();
    public CatalogosFormularioWebViewModel Catalogos { get; set; } = new();
    public List<GalponTecnicoItem> GalponesInfra { get; set; } = new();
    public List<string> ProveedoresDisponibles { get; set; } = new();
    public List<ProtocoloSanitarioCrudItem> Protocolos { get; set; } = new();
    public List<(string Codigo, string Raza)> MadresDisponibles { get; set; } = new();
    public List<(string Codigo, string Nombre, string Raza)> PadresDisponibles { get; set; } = new();
    public ResumenEconomicoHatoDto? ResumenEconomico { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? EtapaFiltro { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Busqueda { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetCerdosPageDataAsync(EtapaFiltro, Busqueda);
        Catalogos = await _dataService.GetCatalogosFormularioWebAsync();
        GalponesInfra = await _dataService.GetGalponesConJaulasAsync();
        ProveedoresDisponibles = await _dataService.GetProveedoresNombresActivosAsync();
        Protocolos = await _dataService.GetProtocolosSanitariosCacheadosAsync();
        var (madres, padres) = await _dataService.GetReproductoresPedigriOpcionesAsync();
        MadresDisponibles = madres;
        PadresDisponibles = padres;
        if (_roleService.EsAdmin)
        {
            ResumenEconomico = await _dataService.GetResumenEconomicoHatoAsync();
        }
    }

    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostGuardarCerdoAsync([FromForm] CerdoInputModel input)
    {
        if (input == null || string.IsNullOrWhiteSpace(input.Crotal))
        {
            MensajeError = "El número de crotal o arete del cerdo es obligatorio.";
            return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
        }

        if (input.Id.HasValue && input.Id.Value != Guid.Empty && !_roleService.EsAdmin)
        {
            MensajeError = "Solo el Administrador puede editar registros existentes.";
            return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
        }

        if (input.FechaNacimiento > DateTime.Today)
        {
            MensajeError = "La fecha de nacimiento no puede ser futura.";
            return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
        }

        if (input.PesoActualKg <= 0)
        {
            MensajeError = "El peso actual debe ser mayor a 0 kg.";
            return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
        }

        try
        {
            var ok = await _dataService.GuardarCerdoAsync(input);
            if (ok)
            {
                var calc = AgroPigDataService.CalcularPlanZootecnico(input.FechaNacimiento, input.PesoActualKg);
                var msgRep = input.ApartarComoReproductora && string.Equals(input.Sexo, "Hembra", StringComparison.OrdinalIgnoreCase)
                    ? " Apartada automáticamente como Reproductora en /Reproduccion."
                    : "";
                MensajeExito = $"Cerdo '{input.Crotal.Trim().ToUpperInvariant()}' guardado correctamente. Clasificado en: {calc.EtapaClasificada} ({calc.DiasVida} días de vida, ración: {calc.ConsumoDiarioKg:N2} kg/día en {calc.TomasAlDia} tomas de {calc.CantidadPorTomaGramos} g).{msgRep}";
            }
            else
            {
                MensajeError = "No se pudo guardar la información del cerdo.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al guardar cerdo");
            MensajeError = "Error al guardar el cerdo. Verifica los datos e inténtalo de nuevo.";
        }

        return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
    }

    [RequierePolitica(Policies.CerdosBaja)]
    public async Task<IActionResult> OnPostEliminarCerdoAsync([FromForm] Guid id, [FromForm] string crotal)
    {
        if (id == Guid.Empty)
        {
            MensajeError = "Identificador de cerdo inválido.";
            return RedirectToPage();
        }

        try
        {
            var ok = await _dataService.EliminarCerdoAsync(id);
            if (ok)
            {
                MensajeExito = $"Cerdo '{crotal}' dado de baja del plantel activo y liberado el cupo en su jaula.";
            }
            else
            {
                MensajeError = "No se pudo dar de baja el cerdo.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al dar de baja cerdo {Id}", id);
            MensajeError = "Error al dar de baja el cerdo. Inténtalo de nuevo.";
        }

        return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
    }

    [RequierePolitica(Policies.LotesGestionar)]
    public async Task<IActionResult> OnPostGuardarJaulaAsync(
        [FromForm] Guid id,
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
        [FromForm] int? numeroJaula)
    {
        var res = await _dataService.GuardarJaulaCorralAsync(
            id, galponId, codigo, nombre, etapaZootecnica,
            largoMetros, anchoMetros, capacidadLechones, capacidadAdultos,
            capacidadMaxima, tipoInstalacion ?? "", observaciones, numeroJaula);
        if (res.Ok)
            MensajeExito = res.Message;
        else
            MensajeError = res.Message;

        return RedirectToPage(new { tab = "jaulas", etapa = EtapaFiltro, busqueda = Busqueda });
    }

    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostGuardarVariosCerdosAsync([FromForm] RegistroLoteCerdosJaulaInput input)
    {
        if (input == null || ((!input.JaulaCorralId.HasValue || input.JaulaCorralId == Guid.Empty) && string.IsNullOrWhiteSpace(input.DistribucionJaulasJson) && string.IsNullOrWhiteSpace(input.DistribucionEtapasJson)))
        {
            MensajeError = "Debes seleccionar al menos una jaula o corral destino.";
            return RedirectToPage(new { tab = "jaulas", etapa = EtapaFiltro, busqueda = Busqueda });
        }

        var res = await _dataService.RegistrarVariosCerdosEnJaulaAsync(input);
        if (res.Ok)
            MensajeExito = res.Message;
        else
            MensajeError = res.Message;

        return RedirectToPage(new { tab = "jaulas", etapa = EtapaFiltro, busqueda = Busqueda });
    }

    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostMeterLoteEnJaulaAsync(
        [FromForm] string loteCodigo,
        [FromForm] Guid jaulaCorralId,
        [FromForm] string? prefijoCrotal,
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
        [FromForm] string? distribucionJaulasJson = null,
        [FromForm] string? distribucionEtapasJson = null)
    {
        if (string.IsNullOrWhiteSpace(loteCodigo) || (jaulaCorralId == Guid.Empty && string.IsNullOrWhiteSpace(distribucionJaulasJson) && string.IsNullOrWhiteSpace(distribucionEtapasJson)))
        {
            MensajeError = "Debes seleccionar el lote y al menos una jaula destino.";
            return RedirectToPage(new { tab = "jaulas", etapa = EtapaFiltro, busqueda = Busqueda });
        }

        var res = await _dataService.MeterLoteCompletoEnJaulaAsync(
            null, loteCodigo, jaulaCorralId == Guid.Empty ? null : jaulaCorralId, null, prefijoCrotal, sexo,
            origenIngreso, proveedorCompra, costoUnitario, monedaCosto, numeroFactura, registrarGastoFinanzas,
            cantidadHembras, cantidadMachos, tipoMacho, distribucionJaulasJson, distribucionEtapasJson);
        if (res.Ok)
            MensajeExito = res.Message;
        else
            MensajeError = res.Message;

        return RedirectToPage(new { tab = "jaulas", etapa = EtapaFiltro, busqueda = Busqueda });
    }

    [RequierePolitica(Policies.CerdosEditar)]
    public async Task<IActionResult> OnPostApartarComoReproductoraAsync(
        [FromForm] Guid cerdoId,
        [FromForm] string estadoFisiologico = "primeriza_reemplazo")
    {
        var res = await _dataService.ApartarCerdaComoReproductoraAsync(cerdoId, estadoFisiologico);
        if (res.Ok)
            MensajeExito = res.Message;
        else
            MensajeError = res.Message;

        return RedirectToPage(new { etapa = EtapaFiltro, busqueda = Busqueda });
    }
}
