using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using WEB.Security;
using WEB.Services;

namespace WEB.Pages;

public class CalendarioModel : PageModel
{
    private readonly AgroPigDataService _dataService;
    private readonly UserRoleService _roleService;

    public CalendarioModel(AgroPigDataService dataService, UserRoleService roleService)
    {
        _dataService = dataService;
        _roleService = roleService;
    }

    public CalendarioPageViewModel Data { get; set; } = new();
    public CatalogosFormularioWebViewModel Catalogos { get; set; } = new();

    [BindProperty(SupportsGet = true)]
    public DateTime? Fecha { get; set; }

    [BindProperty(SupportsGet = true)]
    public int? Mes { get; set; }

    [BindProperty(SupportsGet = true)]
    public int? Anio { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Tipo { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Estado { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Rol { get; set; }

    public async Task OnGetAsync()
    {
        Data = await _dataService.GetCalendarioPageDataAsync(
            Fecha,
            Mes,
            Anio,
            Tipo,
            Estado,
            Rol,
            _roleService.CurrentRoleName,
            _roleService.CurrentUser.Nombre);
        Catalogos = await _dataService.GetCatalogosFormularioWebAsync();
    }

    [RequierePolitica(Policies.TareasGestionar)]
    public async Task<IActionResult> OnPostGuardarTareaAsync(
        [FromForm] TareaActividadInputModel input,
        [FromForm] Guid? rutinaEditId,
        [FromForm] string? frecuenciaRepeticion,
        [FromForm] List<int>? diasSemanaSeleccionados,
        [FromForm] int intervaloDias = 1,
        [FromForm] int diaMes = 1,
        [FromForm] DateTime? fechaFinRepeticion = null)
    {
        if (string.IsNullOrWhiteSpace(input.Titulo))
        {
            TempData["Toast"] = "error: El título de la actividad es obligatorio.";
            return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
        }

        if (((input.Id.HasValue && input.Id.Value != Guid.Empty) || rutinaEditId.HasValue) && !_roleService.EsAdmin)
        {
            TempData["Toast"] = "error: Solo el Administrador puede editar labores o tareas programadas.";
            return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
        }

        if (rutinaEditId.HasValue || (!string.IsNullOrWhiteSpace(frecuenciaRepeticion) && frecuenciaRepeticion != "ninguna"))
        {
            var diasCsv = diasSemanaSeleccionados != null && diasSemanaSeleccionados.Count > 0
                ? string.Join(",", diasSemanaSeleccionados.Distinct().OrderBy(d => d))
                : null;

            var rutinaInput = new RutinaRecurrenteInputModel
            {
                Id = rutinaEditId,
                Titulo = input.Titulo,
                Descripcion = input.Descripcion,
                TipoActividad = input.TipoActividad,
                Prioridad = input.Prioridad,
                Frecuencia = string.IsNullOrWhiteSpace(frecuenciaRepeticion) || frecuenciaRepeticion == "ninguna" ? "diaria" : frecuenciaRepeticion,
                DiasSemanaCsv = diasCsv,
                IntervaloDias = intervaloDias,
                DiaMes = diaMes > 0 ? diaMes : input.FechaProgramada.Day,
                HoraProgramada = input.HoraProgramada,
                GalponNombre = input.GalponNombre,
                LoteCodigo = input.LoteCodigo,
                CerdaCaravana = input.CerdaCaravana,
                AsignadoANombre = input.AsignadoANombre,
                AsignadoARol = input.AsignadoARol,
                FechaInicio = input.FechaProgramada,
                FechaFin = fechaFinRepeticion,
                Activa = true
            };

            var res = await _dataService.GuardarRutinaRecurrenteAsync(rutinaInput);
            TempData["Toast"] = res.Ok ? $"success: {res.Message}" : $"error: {res.Message}";
            return RedirectToPage(new { Fecha = input.FechaProgramada.ToString("yyyy-MM-dd"), Mes, Anio, Tipo, Estado, Rol });
        }

        var ok = await _dataService.GuardarTareaAsync(input);
        TempData["Toast"] = ok ? "success: Actividad programada en el cronograma exitosamente." : "error: No se pudo programar la actividad.";
        return RedirectToPage(new { Fecha = input.FechaProgramada.ToString("yyyy-MM-dd"), Mes, Anio, Tipo, Estado, Rol });
    }

    [RequierePolitica(Policies.TareasGestionar)]
    public async Task<IActionResult> OnPostToggleRutinaAsync([FromForm] Guid id, [FromForm] bool activa)
    {
        var res = await _dataService.ToggleRutinaRecurrenteAsync(id, activa);
        TempData["Toast"] = res.Ok ? $"info: {res.Message}" : $"error: {res.Message}";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }

    [RequierePolitica(Policies.TareasGestionar)]
    public async Task<IActionResult> OnPostEliminarRutinaAsync([FromForm] Guid id, [FromForm] bool eliminarFuturas = true)
    {
        var res = await _dataService.EliminarRutinaRecurrenteAsync(id, eliminarFuturas);
        TempData["Toast"] = res.Ok ? $"success: {res.Message}" : $"error: {res.Message}";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }

    public async Task<IActionResult> OnPostCompletarTareaAsync([FromForm] Guid id, [FromForm] string? observaciones)
    {
        var operario = _roleService.CurrentUser.Nombre;
        var ok = await _dataService.ActualizarEstadoTareaAsync(id, "completada", observaciones, operario);
        TempData["Toast"] = ok ? "success: Tarea marcada como completada." : "error: No se pudo actualizar la tarea.";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }

    public async Task<IActionResult> OnPostIniciarTareaAsync([FromForm] Guid id)
    {
        var operario = _roleService.CurrentUser.Nombre;
        var ok = await _dataService.ActualizarEstadoTareaAsync(id, "en_progreso", null, operario);
        TempData["Toast"] = ok ? "info: Tarea marcada en progreso." : "error: No se pudo actualizar la tarea.";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }

    [RequierePolitica(Policies.TareasGestionar)]
    public async Task<IActionResult> OnPostEliminarTareaAsync([FromForm] Guid id)
    {
        var ok = await _dataService.EliminarTareaAsync(id);
        TempData["Toast"] = ok ? "success: Actividad removida del cronograma." : "error: No se pudo eliminar la actividad.";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }

    public async Task<IActionResult> OnPostResolverNotificacionAsync([FromForm] Guid notifId)
    {
        await _dataService.ResolverNotificacionAsync(notifId, _roleService.CurrentRoleName);
        TempData["Toast"] = "success: Notificación resuelta.";
        return RedirectToPage(new { Fecha, Mes, Anio, Tipo, Estado, Rol });
    }
}
