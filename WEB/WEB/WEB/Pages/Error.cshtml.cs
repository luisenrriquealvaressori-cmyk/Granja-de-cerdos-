using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;
using System.Diagnostics;
using WEB.Security;

namespace WEB.Pages
{
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    [IgnoreAntiforgeryToken]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public class ErrorModel : PageModel
    {
        private readonly ILogger<ErrorModel> _logger;

        public ErrorModel(ILogger<ErrorModel> logger)
        {
            _logger = logger;
        }

        public string? RequestId { get; set; }
        public bool ShowRequestId => !string.IsNullOrEmpty(RequestId);
        public bool EsAdmin { get; set; }
        public string? ErrorPath { get; set; }
        public string? ErrorType { get; set; }
        public string? ErrorMessage { get; set; }

        public void OnGet() => CargarError();

        public void OnPost() => CargarError();

        private void CargarError()
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier;
            EsAdmin = User.IsInRole(AppRoles.Administrador);

            var feat = HttpContext.Features.Get<IExceptionHandlerPathFeature>();
            if (feat?.Error == null) return;

            var ex = feat.Error;
            _logger.LogError(ex, "Excepción no controlada en {Path} (RequestId={RequestId})", feat.Path, RequestId);

            if (!EsAdmin) return;

            ErrorPath = feat.Path;
            ErrorType = ex.GetType().Name;
            if (ex is PostgresException pg)
            {
                ErrorMessage = $"PostgreSQL [{pg.SqlState}]: {pg.MessageText}";
            }
            else if (ex.InnerException is PostgresException pgInner)
            {
                ErrorMessage = $"PostgreSQL [{pgInner.SqlState}]: {pgInner.MessageText}";
            }
            else
            {
                ErrorMessage = ex.Message;
            }
        }
    }
}
