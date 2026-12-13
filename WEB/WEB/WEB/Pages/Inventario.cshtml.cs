using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class InventarioModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public InventarioModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public InventarioPageViewModel Data { get; set; } = new();
    public CatalogosFormularioWebViewModel Catalogos { get; set; } = new();

    [TempData]
    public string? MensajeExito { get; set; }

    [TempData]
    public string? MensajeError { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetInventarioDataAsync(_roleService.CurrentRoleName);
        Catalogos = await _dataService.GetCatalogosFormularioWebAsync();
    }

    private static async Task<(bool Ok, string? DataUri, string? Error)> ProcesarLogoArchivoAsync(IFormFile? logoArchivo)
    {
        if (logoArchivo is not { Length: > 0 }) return (true, null, null);
        var tiposPermitidos = new[] { "image/png", "image/jpeg", "image/jpg", "image/webp", "image/svg+xml", "image/gif" };
        var mime = (logoArchivo.ContentType ?? "").Trim().ToLowerInvariant();
        if (!tiposPermitidos.Contains(mime))
            return (false, null, "El logo del insumo debe ser una imagen PNG, JPG, WebP, SVG o GIF.");
        if (logoArchivo.Length > 512 * 1024)
            return (false, null, "El archivo de logo excede el límite de 512 KB. Usa una imagen más ligera.");
        using var ms = new MemoryStream();
        await logoArchivo.CopyToAsync(ms);
        return (true, $"data:{mime};base64,{Convert.ToBase64String(ms.ToArray())}", null);
    }

    // CRUD: Crear nuevo insumo o alimento
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostCrearInsumoAsync(
        [FromForm] string sku,
        [FromForm] string nombre,
        [FromForm] string categoria,
        [FromForm] string unidad,
        [FromForm] decimal stockMinimo,
        [FromForm] decimal costoUnitario,
        [FromForm] string? silo,
        [FromForm] decimal stockInicial,
        [FromForm] string? descripcion,
        [FromForm] string? calidadAlimento = null,
        [FromForm] string? etapaDestino = null,
        [FromForm] string? finAlimentacion = null,
        [FromForm] int? diaInicioVida = null,
        [FromForm] int? diaFinVida = null,
        [FromForm] string? marca = null,
        [FromForm] string? proveedorNombre = null,
        [FromForm] string? estadoFisico = null,
        [FromForm] string? presentacion = null,
        [FromForm] string? logoUrl = null,
        [FromForm] IFormFile? logoArchivo = null)
    {
        if (string.IsNullOrWhiteSpace(sku) || string.IsNullOrWhiteSpace(nombre))
        {
            MensajeError = "El código SKU y el nombre del insumo son obligatorios.";
            return RedirectToPage();
        }

        if (costoUnitario < 0 || stockMinimo < 0)
        {
            MensajeError = "Los valores de costo y stock mínimo deben ser mayores o iguales a cero.";
            return RedirectToPage();
        }

        var (okLogo, dataUri, errLogo) = await ProcesarLogoArchivoAsync(logoArchivo);
        if (!okLogo)
        {
            MensajeError = errLogo;
            return RedirectToPage();
        }
        var logoFinal = dataUri ?? logoUrl;

        var success = await _dataService.CrearInsumoAsync(
            sku, nombre, categoria, unidad, stockMinimo, costoUnitario, silo, stockInicial, descripcion,
            calidadAlimento, etapaDestino, finAlimentacion, diaInicioVida, diaFinVida, marca, proveedorNombre,
            estadoFisico, presentacion, logoFinal);

        if (success)
        {
            MensajeExito = $"Insumo/Alimento '{nombre}' (SKU: {sku}) creado exitosamente en PostgreSQL.";
        }
        else
        {
            MensajeError = "Ocurrió un error al persistir el insumo en PostgreSQL.";
        }

        return RedirectToPage();
    }

    // CRUD: Actualizar insumo existente
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostActualizarInsumoAsync(
        [FromForm] Guid id,
        [FromForm] string nombre,
        [FromForm] string categoria,
        [FromForm] string unidad,
        [FromForm] decimal stockMinimo,
        [FromForm] decimal costoUnitario,
        [FromForm] string? silo,
        [FromForm] decimal stockActual,
        [FromForm] string? calidadAlimento = null,
        [FromForm] string? etapaDestino = null,
        [FromForm] string? finAlimentacion = null,
        [FromForm] int? diaInicioVida = null,
        [FromForm] int? diaFinVida = null,
        [FromForm] string? marca = null,
        [FromForm] string? proveedorNombre = null,
        [FromForm] string? estadoFisico = null,
        [FromForm] string? presentacion = null,
        [FromForm] string? logoUrl = null,
        [FromForm] IFormFile? logoArchivo = null,
        [FromForm] bool eliminarLogo = false)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(nombre))
        {
            MensajeError = "Datos de insumo no válidos para actualización.";
            return RedirectToPage();
        }

        string? logoFinal = null;
        if (!eliminarLogo)
        {
            var (okLogo, dataUri, errLogo) = await ProcesarLogoArchivoAsync(logoArchivo);
            if (!okLogo)
            {
                MensajeError = errLogo;
                return RedirectToPage();
            }
            logoFinal = dataUri ?? (string.IsNullOrWhiteSpace(logoUrl) ? null : logoUrl);
        }

        var success = await _dataService.ActualizarInsumoAsync(
            id, nombre, categoria, unidad, stockMinimo, costoUnitario, silo, stockActual,
            calidadAlimento, etapaDestino, finAlimentacion, diaInicioVida, diaFinVida, marca, proveedorNombre,
            estadoFisico, presentacion, logoFinal, eliminarLogo);

        if (success)
        {
            MensajeExito = $"Insumo '{nombre}' actualizado correctamente en la base de datos.";
        }
        else
        {
            MensajeError = "No se pudo actualizar el insumo.";
        }

        return RedirectToPage();
    }

    // CRUD: Eliminar / Desactivar insumo
    [RequierePolitica(Policies.InventarioGestionar)]
    public async Task<IActionResult> OnPostEliminarInsumoAsync([FromForm] Guid id)
    {
        if (id == Guid.Empty)
        {
            MensajeError = "ID de insumo no válido.";
            return RedirectToPage();
        }

        var success = await _dataService.EliminarInsumoAsync(id);
        if (success)
        {
            MensajeExito = "El insumo ha sido desactivado del catálogo en PostgreSQL.";
        }
        else
        {
            MensajeError = "No se pudo desactivar el insumo.";
        }

        return RedirectToPage();
    }

    // Kardex: Registrar entrada física o valorada de insumo (Operario sin precio; Admin con costo real)
    [RequierePolitica(Policies.KardexRegistrar)]
    public async Task<IActionResult> OnPostRegistrarEntradaAsync(
        [FromForm] string sku,
        [FromForm] string nombre,
        [FromForm] string categoria,
        [FromForm] string unidad,
        [FromForm] decimal cantidad,
        [FromForm] decimal costoUnitario,
        [FromForm] string destino)
    {
        decimal costoEfectivo = _roleService.EsAdmin
            ? costoUnitario
            : await _dataService.GetCostoPromedioInsumoPorSkuAsync(sku);

        if (cantidad <= 0 || (_roleService.EsAdmin && costoEfectivo <= 0))
        {
            MensajeError = _roleService.EsAdmin
                ? "Cantidad y costo unitario deben ser superiores a cero."
                : "La cantidad ingresada debe ser superior a cero.";
            return RedirectToPage();
        }

        await _dataService.RegistrarEntradaKardexAsync(sku, nombre, categoria, unidad, cantidad, costoEfectivo, destino);

        MensajeExito = $"Entrada de {cantidad:N0} {unidad} de '{nombre}' registrada exitosamente en Kardex PostgreSQL.";
        return RedirectToPage();
    }
}
