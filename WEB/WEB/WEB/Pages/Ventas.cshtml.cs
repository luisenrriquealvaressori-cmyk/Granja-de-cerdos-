using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class VentasModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public VentasModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public VentasPageViewModel Data { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public string? LoteFiltro { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? Desde { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateTime? Hasta { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid? LoteId { get; set; }

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!_roleService.EsAdmin)
            return RedirectToPage("/AccesoDenegado");

        Data = await _dataService.GetVentasPageDataAsync(LoteFiltro, Desde, Hasta);
        return Page();
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostRegistrarVentaAsync([FromForm] LiquidacionVentaInput input)
    {
        var res = await _dataService.RegistrarLiquidacionVentaAsync(input);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;

        return RedirectToPage(new { LoteFiltro, Desde = Desde?.ToString("yyyy-MM-dd"), Hasta = Hasta?.ToString("yyyy-MM-dd") });
    }

    [RequierePolitica(Policies.PresupuestosGestionar)]
    public async Task<IActionResult> OnPostEliminarVentaAsync([FromForm] Guid id)
    {
        var res = await _dataService.EliminarLiquidacionVentaAsync(id);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;

        return RedirectToPage(new { LoteFiltro, Desde = Desde?.ToString("yyyy-MM-dd"), Hasta = Hasta?.ToString("yyyy-MM-dd") });
    }
}
