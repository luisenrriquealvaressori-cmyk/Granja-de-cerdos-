using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

[Authorize(Policy = Policies.CatalogosGestionar)]
public class CatalogosModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public CatalogosModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public CatalogosMaestrosViewModel Data { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string Tab { get; set; } = "labores";

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetCatalogosMaestrosPageDataAsync(_roleService.EsAdmin);
    }

    private IActionResult RedirigirConResultado((bool Ok, string Message) res, string tab)
    {
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab });
    }

    // 1. Labores y Conceptos Operativos (Solo Administrador puede editar/crear/eliminar)
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarLaborAsync([FromForm] LaborCatalogoInput input)
        => RedirigirConResultado(await _dataService.GuardarLaborCatalogoAsync(input, _roleService.EsAdmin), "labores");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostToggleLaborAsync([FromForm] Guid id)
    {
        var ok = await _dataService.ToggleLaborCatalogoAsync(id);
        return RedirigirConResultado((ok, ok ? "Estado de la labor actualizado." : "Labor no encontrada."), "labores");
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarLaborAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarLaborCatalogoAsync(id, _roleService.EsAdmin), "labores");

    // 2. Horarios, Turnos y Tomas
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarHorarioAsync([FromForm] HorarioCatalogoInput input)
        => RedirigirConResultado(await _dataService.GuardarHorarioCatalogoAsync(input), "horarios");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostToggleHorarioAsync([FromForm] Guid id)
    {
        var ok = await _dataService.ToggleHorarioCatalogoAsync(id);
        return RedirigirConResultado((ok, ok ? "Estado del horario actualizado." : "Horario no encontrado."), "horarios");
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarHorarioAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarHorarioCatalogoAsync(id), "horarios");

    // 3. Catálogo Clínico / Sanitario / Mortalidad / Etapas
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarClinicoAsync([FromForm] ClinicoCatalogoInput input)
        => RedirigirConResultado(await _dataService.GuardarClinicoCatalogoAsync(input), "clinico");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostToggleClinicoAsync([FromForm] Guid id)
    {
        var ok = await _dataService.ToggleClinicoCatalogoAsync(id);
        return RedirigirConResultado((ok, ok ? "Estado del ítem clínico actualizado." : "Ítem no encontrado."), "clinico");
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarClinicoAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarClinicoCatalogoAsync(id), "clinico");

    // 4. Protocolos Sanitarios / Plan Vacunal
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarProtocoloAsync([FromForm] ProtocoloSanitarioInput input)
        => RedirigirConResultado(await _dataService.GuardarProtocoloSanitarioAsync(input), "clinico");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarProtocoloAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarProtocoloSanitarioAsync(id), "clinico");

    // 5. Silos y Categorías de Insumos (Exclusivo Admin para escritura)
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarSiloAsync([FromForm] SiloDepositoInput input)
        => RedirigirConResultado(await _dataService.GuardarSiloDepositoAsync(input), "silos");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarSiloAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarSiloDepositoAsync(id), "silos");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarCategoriaAsync([FromForm] CategoriaInsumoInput input)
        => RedirigirConResultado(await _dataService.GuardarCategoriaInsumoAsync(input), "silos");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarCategoriaAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarCategoriaInsumoAsync(id), "silos");

    // 6. Líneas Genéticas, Centros de Costo y Granja (Solo Administrador)
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarLineaGeneticaAsync([FromForm] LineaGeneticaInput input)
        => RedirigirConResultado(await _dataService.GuardarLineaGeneticaAsync(input), "estructura");

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarLineaGeneticaAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarLineaGeneticaAsync(id), "estructura");

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostGuardarCentroCostoAsync([FromForm] CentroCostoInput input)
        => RedirigirConResultado(await _dataService.GuardarCentroCostoAsync(input), "estructura");

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarCentroCostoAsync([FromForm] Guid id)
        => RedirigirConResultado(await _dataService.EliminarCentroCostoAsync(id), "estructura");

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostGuardarGranjaAsync([FromForm] GranjaConfigInput input)
        => RedirigirConResultado(await _dataService.ActualizarGranjaConfigAsync(input), "estructura");
}
