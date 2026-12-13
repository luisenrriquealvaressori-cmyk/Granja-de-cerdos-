using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class ComprasModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;
    private readonly ILogger<ComprasModel> _logger;

    public ComprasModel(AgroPigDataService dataService, UserRoleService roleService, ILogger<ComprasModel> logger)
    {
        _dataService = dataService;
        _roleService = roleService;
        _logger = logger;
    }

    public ComprasViewModel Data { get; set; } = new();

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? TabActiva { get; set; } = "catalogo";

    [BindProperty(SupportsGet = true)]
    public Guid? FiltroProveedor { get; set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (_roleService.EsOperario)
        {
            MensajeError = "El módulo de Compras y Proveedores está reservado para Administración y Dirección Técnica Veterinaria. Para entradas de bodega y silos, utiliza el Kardex de Inventario.";
            return RedirectToPage("/Inventario");
        }

        Data = await _dataService.GetComprasDataAsync(incluirCostos: _roleService.EsAdmin);
        return Page();
    }

    [RequierePolitica(Policies.ComprasGestionar)]
    public async Task<IActionResult> OnPostEmitirOrdenAsync([FromBody] CrearOrdenCompraInput input)
    {
        if (input == null || input.ProveedorId == Guid.Empty)
        {
            return new JsonResult(new { exito = false, mensaje = "Selecciona un proveedor válido." });
        }

        if (input.Lineas == null || !input.Lineas.Any(l => l.Cantidad > 0))
        {
            return new JsonResult(new { exito = false, mensaje = "Debes ingresar al menos un producto con cantidad mayor a cero." });
        }

        try
        {
            var res = await _dataService.CrearOrdenCompraAsync(input);
            return new JsonResult(new { exito = res.Exito, mensaje = res.Mensaje, ordenId = res.OrdenId });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al emitir orden de compra");
            return new JsonResult(new { exito = false, mensaje = "Ocurrió un error al procesar la orden." });
        }
    }

    [RequierePolitica(Policies.ComprasGestionar)]
    public async Task<IActionResult> OnPostRecibirKardexAsync(
        [FromForm] Guid ordenId,
        [FromForm] string? loteFabricante,
        [FromForm] DateTime? fechaVencimiento,
        [FromForm] string? bodegaDestino)
    {
        if (ordenId == Guid.Empty)
        {
            MensajeError = "Identificador de orden inválido.";
            return RedirectToPage(new { tab = "ordenes" });
        }

        try
        {
            var usuario = _roleService.CurrentUser.Nombre;
            var res = await _dataService.RecibirOrdenCompraEnKardexAsync(
                ordenId, usuario, loteFabricante, fechaVencimiento, bodegaDestino);
            if (res.Exito)
                MensajeExito = res.Mensaje;
            else
                MensajeError = res.Mensaje;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al recibir orden en Kardex");
            MensajeError = "No se pudo procesar la recepción de la orden en Kardex.";
        }

        return RedirectToPage(new { tab = "ordenes" });
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarProveedorAsync(
        [FromForm] CrearProveedorInput input,
        [FromForm] IFormFile? logoArchivo,
        [FromForm] bool eliminarLogo = false)
    {
        if (string.IsNullOrWhiteSpace(input.NombreComercial))
        {
            MensajeError = "El nombre comercial del proveedor es obligatorio.";
            return RedirectToPage(new { tab = "proveedores" });
        }

        if (eliminarLogo)
        {
            input.LogoUrl = null;
        }
        else if (logoArchivo is { Length: > 0 })
        {
            var tiposPermitidos = new[] { "image/png", "image/jpeg", "image/jpg", "image/webp", "image/svg+xml", "image/gif" };
            var mime = (logoArchivo.ContentType ?? "").Trim().ToLowerInvariant();
            if (!tiposPermitidos.Contains(mime))
            {
                MensajeError = "El logo del distribuidor debe ser una imagen PNG, JPG, WebP, SVG o GIF.";
                return RedirectToPage(new { tab = "proveedores" });
            }
            if (logoArchivo.Length > 512 * 1024)
            {
                MensajeError = "El archivo de logo excede el límite de 512 KB. Usa una imagen más ligera.";
                return RedirectToPage(new { tab = "proveedores" });
            }
            using var ms = new MemoryStream();
            await logoArchivo.CopyToAsync(ms);
            input.LogoUrl = $"data:{mime};base64,{Convert.ToBase64String(ms.ToArray())}";
        }

        try
        {
            var res = await _dataService.CrearProveedorAsync(input);
            if (res.Exito)
                MensajeExito = res.Mensaje;
            else
                MensajeError = res.Mensaje;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al guardar proveedor");
            MensajeError = "No se pudo guardar el proveedor.";
        }

        return RedirectToPage(new { tab = "proveedores" });
    }

    private static async Task<(bool Ok, string? DataUri, string? Error)> ProcesarLogoArchivoAsync(IFormFile? logoArchivo, string etiqueta)
    {
        if (logoArchivo is not { Length: > 0 }) return (true, null, null);
        var tiposPermitidos = new[] { "image/png", "image/jpeg", "image/jpg", "image/webp", "image/svg+xml", "image/gif" };
        var mime = (logoArchivo.ContentType ?? "").Trim().ToLowerInvariant();
        if (!tiposPermitidos.Contains(mime))
            return (false, null, $"El logo {etiqueta} debe ser una imagen PNG, JPG, WebP, SVG o GIF.");
        if (logoArchivo.Length > 512 * 1024)
            return (false, null, $"El archivo de logo {etiqueta} excede el límite de 512 KB. Usa una imagen más ligera.");
        using var ms = new MemoryStream();
        await logoArchivo.CopyToAsync(ms);
        return (true, $"data:{mime};base64,{Convert.ToBase64String(ms.ToArray())}", null);
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostGuardarProductoAsync(
        [FromForm] GuardarProductoCatalogoInput input,
        [FromForm] IFormFile? logoArchivo = null,
        [FromForm] bool eliminarLogo = false)
    {
        if (input.ProveedorId == Guid.Empty || string.IsNullOrWhiteSpace(input.NombreProducto))
        {
            MensajeError = "El proveedor y nombre de producto son obligatorios.";
            return RedirectToPage(new { tab = "catalogo" });
        }

        if (eliminarLogo)
        {
            input.EliminarLogo = true;
            input.LogoUrl = null;
        }
        else if (logoArchivo is { Length: > 0 })
        {
            var (okLogo, dataUri, errLogo) = await ProcesarLogoArchivoAsync(logoArchivo, "del producto");
            if (!okLogo)
            {
                MensajeError = errLogo;
                return RedirectToPage(new { tab = "catalogo" });
            }
            input.LogoUrl = dataUri;
        }

        try
        {
            var res = await _dataService.GuardarProductoCatalogoAsync(input);
            if (res.Exito)
                MensajeExito = res.Mensaje;
            else
                MensajeError = res.Mensaje;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al guardar producto del catálogo");
            MensajeError = "No se pudo guardar el producto.";
        }

        return RedirectToPage(new { tab = "catalogo" });
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostRegistrarCompraDirectaAsync(
        [FromForm] RegistrarCompraDirectaInput input,
        [FromForm] IFormFile? nuevoInsumoLogoArchivo = null)
    {
        if (input == null)
        {
            MensajeError = "Datos de compra inválidos.";
            return RedirectToPage(new { tab = "compra-directa" });
        }

        if (input.CrearNuevoInsumo && nuevoInsumoLogoArchivo is { Length: > 0 })
        {
            var (okLogo, dataUri, errLogo) = await ProcesarLogoArchivoAsync(nuevoInsumoLogoArchivo, "del insumo");
            if (!okLogo)
            {
                MensajeError = errLogo;
                return RedirectToPage(new { tab = "compra-directa" });
            }
            input.LogoUrl = dataUri;
        }

        try
        {
            var res = await _dataService.RegistrarCompraDirectaAsync(input);
            if (res.Exito)
            {
                MensajeExito = res.Mensaje;
                return RedirectToPage(new { tab = "ordenes" });
            }
            MensajeError = res.Mensaje;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registrando compra directa");
            MensajeError = "No se pudo registrar la compra en el sistema.";
        }
        return RedirectToPage(new { tab = "compra-directa" });
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarProveedorAsync([FromForm] Guid id)
    {
        var res = await _dataService.EliminarProveedorAsync(id);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "proveedores" });
    }

    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarProductoAsync([FromForm] Guid id)
    {
        var res = await _dataService.EliminarProductoCatalogoAsync(id);
        if (res.Ok) MensajeExito = res.Message;
        else MensajeError = res.Message;
        return RedirectToPage(new { tab = "catalogo" });
    }
}
