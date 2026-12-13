using System.IO.Compression;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.IdentityModel.Tokens;
using WEB.Security;

var builder = WebApplication.CreateBuilder(args);

var renderPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(renderPort) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{renderPort}");
}

if (args.Contains("--reset-db"))
{
    if (!builder.Environment.IsDevelopment() || !args.Contains("--confirm-reset"))
    {
        Console.Error.WriteLine("[RESET-DB] Operación bloqueada. Requiere entorno Development y el flag explícito '--confirm-reset'.");
        return;
    }
    var connString = PostgresConnectionResolver.Resolve(builder.Configuration);
    Console.WriteLine("[RESET-DB] Conectando a PostgreSQL...");
    var sqlPath = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "..", "..", "DATABASE", "00_reset_limpio.sql"));
    var sql = await File.ReadAllTextAsync(sqlPath);
    await using var conn = new Npgsql.NpgsqlConnection(connString);
    await conn.OpenAsync();
    await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
    cmd.CommandTimeout = 120;
    await cmd.ExecuteNonQueryAsync();
    Console.WriteLine("[RESET-DB] Base de datos agropig_db reiniciada con ÉXITO.");
    return;
}

// ---------------------------------------------------------------------------
// Servicios
// ---------------------------------------------------------------------------
builder.Services.AddRazorPages()
    .AddMvcOptions(o => o.Filters.Add<PoliticaPageFilter>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
        new[] { "application/json", "text/csv", "image/svg+xml" });
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.AddDataProtection()
    .SetApplicationName("AgroPig.Web");
builder.Services.AddSingleton<Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository, PostgresDataProtectionRepository>();
builder.Services.AddOptions<KeyManagementOptions>()
    .Configure<Microsoft.AspNetCore.DataProtection.Repositories.IXmlRepository>((options, repo) =>
    {
        if (PostgresConnectionResolver.IsConfigured(builder.Configuration))
        {
            options.XmlRepository = repo;
        }
    });
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
builder.Services.AddScoped<WEB.Services.UserRoleService>();
builder.Services.AddScoped<WEB.Services.AgroPigDataService>();

// Seguridad: autenticación (cookie para navegador, JWT para la app móvil), auditoría y políticas
var jwtSettings = JwtSettings.From(builder.Configuration);
builder.Services.AddSingleton(jwtSettings);
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<AuditService>();
builder.Services.AddSingleton<AuthService>();

builder.Services
    .AddAuthentication(o =>
    {
        o.DefaultScheme = "Smart";
        o.DefaultChallengeScheme = "Smart";
        o.DefaultForbidScheme = "Smart";
    })
    .AddPolicyScheme("Smart", "Cookie o JWT", o =>
    {
        // Si la petición trae "Authorization: Bearer ..." se valida como JWT; si no, como cookie de sesión
        o.ForwardDefaultSelector = ctx =>
            ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? JwtBearerDefaults.AuthenticationScheme
                : CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, o =>
    {
        o.LoginPath = "/Login";
        o.LogoutPath = "/Logout";
        o.AccessDeniedPath = "/AccesoDenegado";
        o.Cookie.Name = "agropig.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax; // bloquea envío de la cookie en POST/PUT/DELETE entre sitios (CSRF)
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        // En rutas /api devolver 401/403 en lugar de redirigir a la pantalla de login
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, o =>
    {
        o.MapInboundClaims = true;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSettings.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwtSettings.SigningKey,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };
    });

builder.Services.AddAuthorizationBuilder()
    // Todo requiere sesión salvo que se marque explícitamente [AllowAnonymous]
    .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Policies.PresupuestosGestionar, p => p.RequireRole(AppRoles.Administrador))
    .AddPolicy(Policies.InventarioGestionar, p => p.RequireRole(AppRoles.Administrador))
    .AddPolicy(Policies.KardexRegistrar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Operario))
    .AddPolicy(Policies.SanidadRegistrar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario, AppRoles.Operario))
    .AddPolicy(Policies.AlimentacionRegistrar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Operario))
    .AddPolicy(Policies.CerdosEditar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario, AppRoles.Operario))
    .AddPolicy(Policies.CerdosBaja, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario, AppRoles.Operario))
    .AddPolicy(Policies.SincronizacionMovil, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario, AppRoles.Operario))
    .AddPolicy(Policies.UsuariosGestionar, p => p.RequireRole(AppRoles.Administrador))
    .AddPolicy(Policies.ComprasGestionar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario))
    .AddPolicy(Policies.LotesGestionar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario))
    .AddPolicy(Policies.TareasGestionar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario))
    .AddPolicy(Policies.CatalogosGestionar, p => p.RequireRole(AppRoles.Administrador, AppRoles.Veterinario));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Freno por IP al endpoint de login móvil (además del bloqueo por cuenta en BD)
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "desconocida",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

if (jwtSettings.ClaveEfimera)
{
    app.Logger.LogWarning("Jwt:Key no configurada o menor a 32 bytes: se usa una clave efímera; los tokens móviles se invalidarán al reiniciar. Configure Jwt:Key con user-secrets o variable de entorno.");
}

// ---------------------------------------------------------------------------
// Pipeline HTTP
// ---------------------------------------------------------------------------
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

if (app.Environment.IsDevelopment() || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORT")))
{
    app.UseHttpsRedirection();
}

// Cabeceras de seguridad básicas
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    await next();
});

app.UseResponseCompression();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Obliga a reemplazar contraseñas iniciales/temporales antes de usar el sistema
app.Use(async (ctx, next) =>
{
    if (ctx.User.Identity?.IsAuthenticated == true
        && ctx.User.FindFirstValue(CustomClaims.DebeCambiarPassword) == "1")
    {
        var esApi = ctx.Request.Path.StartsWithSegments("/api");
        if (esApi && !ctx.Request.Path.StartsWithSegments("/api/v1/auth"))
        {
            // Un token emitido con contraseña temporal solo puede usarse para cambiarla
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error = "Debes cambiar tu contraseña antes de continuar.", code = "PASSWORD_CHANGE_REQUIRED" });
            return;
        }
        if (!esApi
            && !ctx.Request.Path.StartsWithSegments("/Cuenta")
            && !ctx.Request.Path.StartsWithSegments("/Logout")
            && !Path.HasExtension(ctx.Request.Path))
        {
            ctx.Response.Redirect("/Cuenta?obligatorio=true");
            return;
        }
    }
    await next();
});

app.MapStaticAssets().AllowAnonymous();
app.MapRazorPages()
   .WithStaticAssets();

// ---------------------------------------------------------------------------
// API REST
// ---------------------------------------------------------------------------

// Health check ligero para balanceadores (Render) sin despertar PostgreSQL innecesariamente
app.MapGet("/healthz", (IConfiguration cfg) => Results.Ok(new
{
    status = "ok",
    service = "agropig-web",
    dbConfigured = PostgresConnectionResolver.IsConfigured(cfg),
    timestamp = DateTime.UtcNow
})).AllowAnonymous();

// Autenticación para la app móvil: devuelve un JWT de corta/media duración
app.MapPost("/api/v1/auth/login", async (LoginApiRequest req, AuthService auth, JwtTokenService jwt, HttpContext ctx) =>
{
    var identificador = (!string.IsNullOrWhiteSpace(req.Usuario) ? req.Usuario : req.Email) ?? string.Empty;
    var resultado = await auth.ValidarAsync(identificador, req.Password, ctx.Connection.RemoteIpAddress?.ToString());
    switch (resultado.Estado)
    {
        case LoginEstado.Ok:
            var (token, expira) = jwt.Emitir(resultado.Usuario!);
            var u = resultado.Usuario!;
            return Results.Ok(new
            {
                token,
                expiresAt = expira,
                user = new { id = u.Id, nombre = u.Nombre, email = u.Email, rol = u.Rol, matricula = u.Matricula, cargo = u.Cargo, debeCambiarPassword = u.DebeCambiarPassword }
            });
        case LoginEstado.Bloqueado:
            return Results.Json(new { error = "Cuenta bloqueada temporalmente por intentos fallidos.", retryAfterSeconds = (int)(resultado.Espera?.TotalSeconds ?? 600) }, statusCode: StatusCodes.Status429TooManyRequests);
        case LoginEstado.Invalido:
            return Results.Json(new { error = "Credenciales inválidas." }, statusCode: StatusCodes.Status401Unauthorized);
        case LoginEstado.SinBaseDatos:
            return Results.Json(new { error = "Falta configurar DATABASE_URL en las variables de entorno del servidor.", code = "DATABASE_URL_MISSING" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        default:
            return Results.Json(new { error = "Servicio de autenticación no disponible." }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous().RequireRateLimiting("login");

// Cambio de contraseña desde la app móvil. Devuelve un token nuevo ya sin la marca de "cambio obligatorio".
app.MapPost("/api/v1/auth/change-password", async (ChangePasswordApiRequest req, ClaimsPrincipal user, AuthService auth, JwtTokenService jwt, HttpContext ctx) =>
{
    var userId = user.GetUserId();
    if (userId is null) return Results.Unauthorized();
    if (req is null || string.IsNullOrEmpty(req.Actual) || string.IsNullOrEmpty(req.Nueva))
        return Results.BadRequest(new { error = "Indica la contraseña actual y la nueva." });

    var (ok, error) = await auth.CambiarPasswordAsync(userId.Value, req.Actual, req.Nueva, ctx.Connection.RemoteIpAddress?.ToString());
    if (!ok) return Results.BadRequest(new { error });

    var rol = user.FindFirstValue(ClaimTypes.Role) ?? AppRoles.Operario;
    var actualizado = new AuthUser(
        userId.Value,
        user.FindFirstValue(ClaimTypes.Name) ?? "",
        user.FindFirstValue(ClaimTypes.Email) ?? "",
        rol,
        user.FindFirstValue(CustomClaims.Matricula),
        user.FindFirstValue(CustomClaims.Cargo),
        Guid.TryParse(user.FindFirstValue(CustomClaims.GranjaId), out var g) ? g : null,
        false);
    var (token, expira) = jwt.Emitir(actualizado);
    return Results.Ok(new { token, expiresAt = expira });
});

// Sincronización Outbox para la App Móvil Android (Campo): requiere JWT de un usuario válido.
// El responsable de cada registro es el usuario del token. Lo que no se pueda aplicar se devuelve en 'rejected'.
app.MapPost("/api/v1/sync/batch", async (WEB.Services.SyncBatchRequest request, ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var rechazados = new List<WEB.Services.SyncRechazo>();
    var savedIds = await dataService.ProcesarBatchSyncMovilAsync(
        request,
        rechazados,
        user.FindFirstValue(ClaimTypes.Name),
        user.FindFirstValue(CustomClaims.Matricula),
        user.FindFirstValue(ClaimTypes.Role));
    return Results.Ok(new
    {
        status = rechazados.Count == 0 ? "success" : "partial",
        savedIds,
        // Objeto { "<id>": "<motivo>" }: es el formato que lee SyncWorker en la app
        rejected = rechazados
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id)
            .ToDictionary(grp => grp.Key, grp => $"{grp.Last().Entidad}: {grp.Last().Motivo}"),
        processedCount = savedIds.Count,
        serverTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
    });
}).RequireAuthorization(Policies.SincronizacionMovil);

// Catálogo (cerdas, medicamentos, alimentos, lotes activos) con caché + ETag condicional (304 Not Modified)
app.MapGet("/api/v1/movil/catalogo", async (HttpContext ctx, System.Security.Claims.ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var userId = user.GetUserId();
    var rol = user.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value ?? "";
    var nombre = user.FindFirstValue(ClaimTypes.Name) ?? "";
    var etag = $"\"v{WEB.Services.AgroPigDataService.CurrentCacheVersion}-{rol}-{userId}\"";
    if (string.Equals(ctx.Request.Headers.IfNoneMatch.ToString().Trim(), etag, StringComparison.Ordinal))
    {
        return Results.StatusCode(StatusCodes.Status304NotModified);
    }
    ctx.Response.Headers.ETag = etag;
    ctx.Response.Headers.CacheControl = "private, no-cache";
    return Results.Ok(await dataService.ObtenerCatalogoMovilAsync(userId, rol, nombre));
})
    .RequireAuthorization(Policies.SincronizacionMovil);

// Preferencias de interfaz personalizable según rol (móvil y web)
app.MapGet("/api/v1/movil/preferencias-ui", async (System.Security.Claims.ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var userId = user.GetUserId();
    var rol = user.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
    return Results.Ok(await dataService.ObtenerPreferenciasUiUsuarioAsync(userId, rol));
})
    .RequireAuthorization(Policies.SincronizacionMovil);

app.MapPut("/api/v1/movil/preferencias-ui", async (WEB.Services.PreferenciasUiUsuarioDto dto, System.Security.Claims.ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var userId = user.GetUserId();
    if (!userId.HasValue) return Results.Unauthorized();
    var rol = user.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
    var saved = await dataService.GuardarPreferenciasUiUsuarioAsync(userId.Value, rol, dto);
    return Results.Ok(saved);
})
    .RequireAuthorization(Policies.SincronizacionMovil);

app.MapPost("/api/v1/preferencias-ui", async (WEB.Services.PreferenciasUiUsuarioDto dto, System.Security.Claims.ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var userId = user.GetUserId();
    if (!userId.HasValue) return Results.Unauthorized();
    var rol = user.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value;
    var saved = await dataService.GuardarPreferenciasUiUsuarioAsync(userId.Value, rol, dto);
    return Results.Ok(saved);
})
    .RequireAuthorization();

// Comprobación de disponibilidad (sin datos internos)
app.MapGet("/api/v1/sync/status", () => Results.Ok(new { status = "online" })).AllowAnonymous();

// Padrón de Cerdos, Jaulas y Motor de Cálculo Zootécnico
app.MapGet("/api/v1/cerdos", async (string? etapa, string? busqueda, WEB.Services.AgroPigDataService dataService) =>
{
    var pageData = await dataService.GetCerdosPageDataAsync(etapa, busqueda);
    return Results.Ok(pageData);
});

app.MapGet("/api/v1/cerdos/{id:guid}", async (Guid id, WEB.Services.AgroPigDataService dataService) =>
{
    var cerdo = await dataService.GetCerdoByIdAsync(id);
    return cerdo is not null ? Results.Ok(cerdo) : Results.NotFound(new { error = "Cerdo no encontrado" });
});

app.MapPost("/api/v1/cerdos", async (WEB.Services.CerdoInputModel input, WEB.Services.AgroPigDataService dataService) =>
{
    var ok = await dataService.GuardarCerdoAsync(input);
    return ok ? Results.Ok(new { status = "success", message = "Cerdo registrado con éxito" })
              : Results.BadRequest(new { error = "Datos del cerdo inválidos" });
}).RequireAuthorization(Policies.CerdosEditar);

app.MapPost("/api/v1/cerdos/lote-jaula", async (WEB.Services.RegistroLoteCerdosJaulaInput input, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.RegistrarVariosCerdosEnJaulaAsync(input);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, creados = res.Creados, rango = res.RangoCrotales })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(Policies.CerdosEditar);

app.MapPut("/api/v1/cerdos/{id:guid}", async (Guid id, WEB.Services.CerdoInputModel input, WEB.Services.AgroPigDataService dataService) =>
{
    input.Id = id;
    var ok = await dataService.GuardarCerdoAsync(input);
    return ok ? Results.Ok(new { status = "success", message = "Cerdo actualizado con éxito" })
              : Results.BadRequest(new { error = "No se pudo actualizar el cerdo" });
}).RequireAuthorization(Policies.CerdosEditar);

app.MapDelete("/api/v1/cerdos/{id:guid}", async (Guid id, WEB.Services.AgroPigDataService dataService) =>
{
    var ok = await dataService.EliminarCerdoAsync(id);
    return ok ? Results.Ok(new { status = "success", message = "Cerdo dado de baja con éxito" })
              : Results.BadRequest(new { error = "No se pudo eliminar el cerdo" });
}).RequireAuthorization(Policies.CerdosBaja);

app.MapGet("/api/v1/lineas-geneticas", async (WEB.Services.AgroPigDataService dataService) =>
{
    var lineas = await dataService.GetLineasGeneticasCrudAsync();
    return Results.Ok(new { lineas });
}).RequireAuthorization();

app.MapPost("/api/v1/lineas-geneticas", async (WEB.Services.LineaGeneticaInput input, WEB.Services.AgroPigDataService dataService) =>
{
    var (ok, message) = await dataService.GuardarLineaGeneticaAsync(input);
    var lineas = await dataService.GetLineasGeneticasCrudAsync();
    return ok ? Results.Ok(new { ok, message, lineas })
              : Results.BadRequest(new { ok, error = message, message, lineas });
}).RequireAuthorization(Policies.LotesGestionar);

app.MapDelete("/api/v1/lineas-geneticas/{id:guid}", async (Guid id, WEB.Services.AgroPigDataService dataService) =>
{
    var (ok, message) = await dataService.EliminarLineaGeneticaAsync(id);
    var lineas = await dataService.GetLineasGeneticasCrudAsync();
    return ok ? Results.Ok(new { ok, message, lineas })
              : Results.BadRequest(new { ok, error = message, message, lineas });
}).RequireAuthorization(Policies.LotesGestionar);

app.MapGet("/api/v1/jaulas", async (string? etapa, WEB.Services.AgroPigDataService dataService) =>
{
    var jaulas = await dataService.GetJaulasCorralesAsync(etapa);
    return Results.Ok(jaulas);
});

app.MapGet("/api/v1/calculadora-zootecnica", async (DateTime? fechaNacimiento, decimal? peso, WEB.Services.AgroPigDataService dataService) =>
{
    var fecha = fechaNacimiento ?? DateTime.Today.AddDays(-30);
    var p = peso ?? 12.0m;
    var protocolosDb = await dataService.GetProtocolosSanitariosCacheadosAsync();
    var result = WEB.Services.AgroPigDataService.CalcularPlanZootecnico(fecha, p, protocolosDb);
    return Results.Ok(result);
});

app.MapGet("/api/v1/lotes/proyeccion-fecha-tope", async (
    Guid? loteId, 
    int? cabezas, 
    decimal? pesoLbs, 
    DateTime? fechaTope, 
    decimal? gmdLbs, 
    decimal? consumoDiarioLbs, 
    decimal? precioAlimentoQq, 
    decimal? precioVentaLb, 
    decimal? costoManoObraCerdo,
    decimal? costoSanitarioCerdo,
    decimal? costosIndirectosCerdo,
    decimal? tipoCambio, 
    ClaimsPrincipal user,
    WEB.Services.AgroPigDataService dataService) =>
{
    var esAdmin = user.Identity?.IsAuthenticated == true
        && AppRoles.Normalizar(user.FindFirstValue(ClaimTypes.Role)) == AppRoles.Administrador;
    var proyeccion = await dataService.CalcularProyeccionLoteFechaTopeAsync(
        loteId, cabezas, pesoLbs, fechaTope, gmdLbs, consumoDiarioLbs, 
        esAdmin ? precioAlimentoQq : null,
        esAdmin ? precioVentaLb : null,
        esAdmin ? costoManoObraCerdo : null,
        esAdmin ? costoSanitarioCerdo : null,
        esAdmin ? costosIndirectosCerdo : null,
        esAdmin ? tipoCambio : null);
    if (!esAdmin)
        proyeccion.LimpiarDatosFinancieros();
    return Results.Ok(proyeccion);
});

// ---------------------------------------------------------------------------
// Endpoints REST: Cronograma, Horario de Actividades, Tareas y Notificaciones
// ---------------------------------------------------------------------------

// Listado de tareas y actividades programadas
app.MapGet("/api/v1/tareas", async (
    DateTime? fecha, 
    int? mes, 
    int? anio, 
    string? tipo, 
    string? estado, 
    string? rol, 
    ClaimsPrincipal user,
    WEB.Services.AgroPigDataService dataService) =>
{
    var callerRol = user.FindFirstValue(ClaimTypes.Role);
    var callerNombre = user.FindFirstValue(ClaimTypes.Name);
    var data = await dataService.GetCalendarioPageDataAsync(fecha, mes, anio, tipo, estado, rol, callerRol, callerNombre);
    return Results.Ok(new
    {
        fechaSeleccionada = data.FechaSeleccionada,
        totalHoy = data.TareasHoyTotal,
        pendientesHoy = data.TareasHoyPendientes,
        completadasHoy = data.TareasHoyCompletadas,
        urgentesHoy = data.TareasUrgentes,
        tareas = data.TareasHorarioDia,
        tareasMes = data.TareasMes
    });
}).RequireAuthorization();

// Crear o actualizar tarea (editar tareas existentes es exclusivo del Administrador)
app.MapPost("/api/v1/tareas", async (WEB.Services.TareaActividadInputModel input, ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    if (string.IsNullOrWhiteSpace(input.Titulo))
        return Results.BadRequest(new { error = "El título de la tarea es obligatorio." });

    var callerRole = AppRoles.Normalizar(user.FindFirstValue(ClaimTypes.Role));
    if (input.Id.HasValue && input.Id.Value != Guid.Empty && callerRole != AppRoles.Administrador)
        return Results.Forbid();

    var ok = await dataService.GuardarTareaAsync(input);
    return ok ? Results.Ok(new { status = "success", message = "Tarea programada con éxito" })
              : Results.BadRequest(new { error = "No se pudo guardar la tarea programada" });
}).RequireAuthorization(WEB.Security.Policies.TareasGestionar);

// Actualizar estado de tarea (completar, iniciar, etc.)
app.MapPut("/api/v1/tareas/{id:guid}/estado", async (
    Guid id, 
    ActualizarEstadoTareaRequest req, 
    System.Security.Claims.ClaimsPrincipal user, 
    WEB.Services.AgroPigDataService dataService) =>
{
    var operario = user.Identity?.Name ?? "Operador";
    var ok = await dataService.ActualizarEstadoTareaAsync(id, req.Estado, req.Observaciones, operario);
    return ok ? Results.Ok(new { status = "success", message = "Estado de tarea actualizado" })
              : Results.NotFound(new { error = "Tarea no encontrada" });
}).RequireAuthorization();

// Eliminar tarea
app.MapDelete("/api/v1/tareas/{id:guid}", async (Guid id, WEB.Services.AgroPigDataService dataService) =>
{
    var ok = await dataService.EliminarTareaAsync(id);
    return ok ? Results.Ok(new { status = "success", message = "Tarea eliminada" })
              : Results.NotFound(new { error = "Tarea no encontrada" });
}).RequireAuthorization(WEB.Security.Policies.TareasGestionar);

// Centro de Notificaciones en vivo
app.MapGet("/api/v1/notificaciones", async (ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var notificaciones = await dataService.GetNotificacionesActivasAsync(
        user.FindFirstValue(ClaimTypes.Role),
        user.FindFirstValue(ClaimTypes.Name));
    return Results.Ok(new
    {
        total = notificaciones.Count,
        criticas = notificaciones.Count(n => n.Severidad == "critica"),
        notificaciones
    });
}).RequireAuthorization();

// Resolver / descartar notificación
app.MapPost("/api/v1/notificaciones/{id:guid}/resolver", async (Guid id, ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var ok = await dataService.ResolverNotificacionAsync(id, user.FindFirstValue(ClaimTypes.Role));
    return ok ? Results.Ok(new { status = "success" }) : Results.NotFound();
}).RequireAuthorization();

// Registro de Baja / Mortalidad
app.MapPost("/api/v1/bajas-mortalidad", async (
    WEB.Services.BajaMortalidadInputModel input, 
    System.Security.Claims.ClaimsPrincipal user, 
    WEB.Services.AgroPigDataService dataService) =>
{
    if (string.IsNullOrWhiteSpace(input.Crotal) || string.IsNullOrWhiteSpace(input.CausaMuerte))
        return Results.BadRequest(new { error = "El crotal y la causa de muerte son obligatorios." });

    if (string.IsNullOrWhiteSpace(input.RegistradoPor))
        input.RegistradoPor = user.Identity?.Name ?? "Operario Veterinario";

    var ok = await dataService.RegistrarBajaMortalidadAsync(input);
    return ok ? Results.Ok(new { status = "success", message = "Baja porcina registrada exitosamente" })
              : Results.BadRequest(new { error = "No se pudo asentar la baja" });
}).RequireAuthorization(WEB.Security.Policies.CerdosBaja);

// Traslado masivo entre jaulas
app.MapPost("/api/v1/cerdos/trasladar", async (WEB.Services.TrasladoJaulaRequest req, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.TrasladarCerdosJaulaAsync(req.CerdoIds, req.JaulaOrigenId, req.JaulaDestinoId, req.NuevaEtapa, req.Observaciones);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, movidos = res.Movidos })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.CerdosEditar);

app.MapGet("/api/v1/jaulas/{jaulaId:guid}/cerdos", async (Guid jaulaId, WEB.Services.AgroPigDataService dataService) =>
{
    var cerdos = await dataService.GetCerdosActivosDeJaulaAsync(jaulaId);
    return Results.Ok(new { status = "success", cerdos });
}).RequireAuthorization(WEB.Security.Policies.CerdosEditar);

app.MapPost("/api/v1/cerdos/distribuir-traslado", async (WEB.Services.DistribucionTrasladoRequest req, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.DistribuirTrasladoCerdosEntreJaulasAsync(req);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, movidos = res.Movidos })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.CerdosEditar);

// Pesajes de monitoreo en vivo
app.MapPost("/api/v1/pesajes", async (WEB.Services.PesajeInputModel input, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.RegistrarPesajeMonitoreoAsync(input);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, pesoPromedioKg = res.PesoPromedioKg, gmd = res.GmdCalculado })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.CerdosEditar);

// Recarga rápida de silos
app.MapPost("/api/v1/silos/recargar", async (WEB.Services.RecargaSiloRequest req, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.RegistrarRecargaSiloRapidaAsync(req.SiloId, req.SiloCodigo, req.CantidadKg, req.CostoTotalUsd, req.Proveedor, req.DocumentoRef, req.Observaciones);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, nuevoNivelKg = res.NuevoNivelKg })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.KardexRegistrar);

// Liquidaciones / Ventas de ganado porcino
app.MapPost("/api/v1/ventas", async (WEB.Services.LiquidacionVentaInput input, WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.RegistrarLiquidacionVentaAsync(input);
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.PresupuestosGestionar);

// Ficha técnica zootécnica y sanitaria completa (pedigrí + vacunas reales + proyección por cerdo)
app.MapGet("/api/v1/cerdos/{cerdoId:guid}/ficha", async (Guid cerdoId, WEB.Services.AgroPigDataService dataService, WEB.Services.UserRoleService roleService) =>
{
    var ficha = await dataService.GetFichaTecnicaCerdoAsync(cerdoId, roleService.EsAdmin);
    return ficha != null ? Results.Ok(new { status = "success", ficha })
                         : Results.NotFound(new { error = "Cerdo no encontrado." });
}).RequireAuthorization();

// Carta de venta oficial con genealogía (madre/padre) e historial de vacunas
app.MapGet("/api/v1/carta-venta", async (Guid? liquidacionId, Guid? cerdoId, WEB.Services.AgroPigDataService dataService) =>
{
    var carta = await dataService.GetCartaVentaAsync(liquidacionId, cerdoId);
    return carta != null ? Results.Ok(new { status = "success", carta })
                         : Results.NotFound(new { error = "No se encontró el registro para emitir la Carta de Venta." });
}).RequireAuthorization(WEB.Security.Policies.PresupuestosGestionar);

// Generación automática de tareas vacunales desde protocolos sanitarios
app.MapPost("/api/v1/protocolos/generar-tareas", async (WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.SincronizarTareasVacunalesLotesAsync();
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message, creadas = res.Creadas })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.TareasGestionar);

// Sincronizar capacidad total de cada galpón con la suma real de sus jaulas
app.MapPost("/api/v1/instalaciones/sincronizar-capacidades", async (WEB.Services.AgroPigDataService dataService) =>
{
    var res = await dataService.SincronizarCapacidadesGalponesDesdeJaulasAsync();
    return res.Ok ? Results.Ok(new { status = "success", message = res.Message })
                  : Results.BadRequest(new { error = res.Message });
}).RequireAuthorization(WEB.Security.Policies.LotesGestionar);

// Exportaciones CSV (compatibles con Excel)
app.MapGet("/api/v1/ui/quick-search", async (string? q, ClaimsPrincipal user, WEB.Services.AgroPigDataService dataService) =>
{
    var hits = await dataService.BuscarRapidoUiAsync(q ?? "", user.FindFirstValue(ClaimTypes.Role));
    return Results.Ok(hits);
}).RequireAuthorization();

app.MapGet("/api/v1/export/gastos.csv", async (string? lote, WEB.Services.AgroPigDataService dataService) =>
{
    var bytes = await dataService.GenerarCsvGastosAsync(lote);
    return Results.File(bytes, "text/csv; charset=utf-8", $"agropig_gastos_{DateTime.Today:yyyyMMdd}.csv");
}).RequireAuthorization(WEB.Security.Policies.PresupuestosGestionar);

app.MapGet("/api/v1/export/ventas.csv", async (string? lote, WEB.Services.AgroPigDataService dataService) =>
{
    var bytes = await dataService.GenerarCsvVentasAsync(lote);
    return Results.File(bytes, "text/csv; charset=utf-8", $"agropig_ventas_{DateTime.Today:yyyyMMdd}.csv");
}).RequireAuthorization(WEB.Security.Policies.PresupuestosGestionar);

app.MapGet("/api/v1/export/cerdos.csv", async (string? etapa, WEB.Services.AgroPigDataService dataService) =>
{
    var bytes = await dataService.GenerarCsvCerdosAsync(etapa);
    return Results.File(bytes, "text/csv; charset=utf-8", $"agropig_padron_cerdos_{DateTime.Today:yyyyMMdd}.csv");
}).RequireAuthorization();

app.MapGet("/api/v1/export/inventario.csv", async (WEB.Services.AgroPigDataService dataService) =>
{
    var bytes = await dataService.GenerarCsvInventarioAsync();
    return Results.File(bytes, "text/csv; charset=utf-8", $"agropig_inventario_{DateTime.Today:yyyyMMdd}.csv");
}).RequireAuthorization();

// ---------------------------------------------------------------------------
// Inicialización de esquema (una sola vez al arrancar)
// ---------------------------------------------------------------------------
using (var scope = app.Services.CreateScope())
{
    try
    {
        await scope.ServiceProvider.GetRequiredService<AuthService>().EnsureSchemaAsync();
        var dataService = scope.ServiceProvider.GetRequiredService<WEB.Services.AgroPigDataService>();
        await dataService.EnsureBaseEntitiesAsync();
    }
    catch (Exception ex)
    {
        // Resiliente en entornos locales: la app arranca aunque la BD aún no esté disponible
        app.Logger.LogWarning(ex, "No se pudo inicializar el esquema base en el arranque.");
    }
}

app.Run();

public record LoginApiRequest(string? Email, string Password, string? Usuario = null);
public record ChangePasswordApiRequest(string Actual, string Nueva);
public record ActualizarEstadoTareaRequest(string Estado, string? Observaciones);

