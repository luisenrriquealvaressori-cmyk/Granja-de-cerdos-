using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using WEB.Security;

namespace WEB.Services;

public partial class AgroPigDataService
{
    private static readonly Guid DefaultGranjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

    private static object DbOrNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    private static object DbOrNull(Guid? value)
        => value.HasValue && value.Value != Guid.Empty ? value.Value : DBNull.Value;

    private static object DbOrNull(DateTime? value)
        => value.HasValue ? value.Value.Date : DBNull.Value;

    private async Task<bool> ToggleTablaActivoAsync(string tableName, Guid id, string activeColumn = "activo")
    {
        if (id == Guid.Empty) return false;
        var sql = (tableName, activeColumn) switch
        {
            ("catalogo_labores_campo", "activo") => "UPDATE catalogo_labores_campo SET activo = NOT activo WHERE id = @id;",
            ("catalogo_horarios_turnos", "activo") => "UPDATE catalogo_horarios_turnos SET activo = NOT activo WHERE id = @id;",
            ("catalogo_clinico_sanitario", "activo") => "UPDATE catalogo_clinico_sanitario SET activo = NOT activo WHERE id = @id;",
            ("cerdas_reproductoras", "activa") => "UPDATE cerdas_reproductoras SET activa = NOT activa, updated_at = NOW() WHERE id = @id;",
            ("verracos_semen", "activo") => "UPDATE verracos_semen SET activo = NOT activo WHERE id = @id;",
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok;
    }

    private async Task<(bool Ok, string Message)> DeleteWithFkGuardAsync(
        string deleteSql,
        string softDeactivateSql,
        Guid id,
        string deletedMessage,
        string softOrBlockedMessage,
        bool fallbackToDeactivate)
    {
        if (id == Guid.Empty) return (false, "Identificador inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            await using var cmd = new NpgsqlCommand(deleteSql, conn);
            cmd.Parameters.AddWithValue("id", id);
            var ok = await cmd.ExecuteNonQueryAsync() > 0;
            if (!ok) return (false, "El registro no fue encontrado.");
            InvalidarCachesOperativos();
            return (true, deletedMessage);
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            if (!fallbackToDeactivate || string.IsNullOrWhiteSpace(softDeactivateSql))
                return (false, softOrBlockedMessage);

            await using var cmdSoft = new NpgsqlCommand(softDeactivateSql, conn);
            cmdSoft.Parameters.AddWithValue("id", id);
            await cmdSoft.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, softOrBlockedMessage);
        }
    }

    // =========================================================================
    // A. CONSOLA MAESTRA DE CATÁLOGOS, LABORES, HORARIOS, SILOS Y CONFIGURACIÓN
    // =========================================================================
    public async Task<CatalogosMaestrosViewModel> GetCatalogosMaestrosPageDataAsync(bool esAdmin)
    {
        await EnsureBaseEntitiesAsync();
        var vm = new CatalogosMaestrosViewModel { EsAdmin = esAdmin };
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Labores de Campo y Conceptos de Gasto Operativo
        var laborWhere = esAdmin ? "" : "WHERE tipo_registro <> 'GASTO_OPERATIVO'";
        await using (var cmd = new NpgsqlCommand($@"
            SELECT id, codigo, nombre, tipo_registro, categoria,
                   COALESCE(etapa_sugerida, ''), COALESCE(galpon_sugerido, ''),
                   COALESCE(duracion_sugerida, ''), tarifa_referencia_nio,
                   COALESCE(centro_costo_codigo, ''), COALESCE(rol_sugerido, 'Operario'),
                   requiere_insumo, activo, orden
            FROM catalogo_labores_campo
            {laborWhere}
            ORDER BY tipo_registro, orden, nombre;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Labores.Add(new LaborCatalogoCrudItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    Nombre = r.GetString(2),
                    TipoRegistro = r.GetString(3),
                    Categoria = r.GetString(4),
                    EtapaSugerida = r.GetString(5),
                    GalponSugerido = r.GetString(6),
                    DuracionSugerida = r.GetString(7),
                    TarifaReferenciaNio = esAdmin ? r.GetDecimal(8) : 0m,
                    CentroCostoCodigo = r.GetString(9),
                    RolSugerido = r.GetString(10),
                    RequiereInsumo = r.GetBoolean(11),
                    Activo = r.GetBoolean(12),
                    Orden = r.GetInt32(13)
                });
            }
        }

        // 2. Horarios, Turnos, Tomas de Alimento, Dosis IA y Plantillas Agenda
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, codigo, nombre, tipo_horario, hora_inicio, COALESCE(hora_fin, ''),
                   COALESCE(categoria_actividad, ''), COALESCE(etapa_aplicable, ''),
                   COALESCE(rol_responsable, 'Operario'), prioridad_default,
                   COALESCE(descripcion, ''), activo, orden
            FROM catalogo_horarios_turnos
            ORDER BY tipo_horario, orden, hora_inicio;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Horarios.Add(new HorarioCatalogoCrudItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    Nombre = r.GetString(2),
                    TipoHorario = r.GetString(3),
                    HoraInicio = r.GetString(4),
                    HoraFin = r.GetString(5),
                    CategoriaActividad = r.GetString(6),
                    EtapaAplicable = r.GetString(7),
                    RolResponsable = r.GetString(8),
                    PrioridadDefault = r.GetString(9),
                    Descripcion = r.GetString(10),
                    Activo = r.GetBoolean(11),
                    Orden = r.GetInt32(12)
                });
            }
        }

        // 3. Catálogo Clínico / Sanitario / Etapas / Mortalidad
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, codigo, tipo_catalogo, nombre, COALESCE(subcategoria, ''),
                   dias_retiro_referencia, activo, orden
            FROM catalogo_clinico_sanitario
            ORDER BY tipo_catalogo, orden, nombre;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Clinicos.Add(new ClinicoCatalogoCrudItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    TipoCatalogo = r.GetString(2),
                    Nombre = r.GetString(3),
                    Subcategoria = r.GetString(4),
                    DiasRetiroReferencia = r.GetInt32(5),
                    Activo = r.GetBoolean(6),
                    Orden = r.GetInt32(7)
                });
            }
        }

        // 4. Protocolos Sanitarios (Plan Vacunal)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, codigo_plan, nombre, etapa_aplicacion, dia_vida_aplicacion,
                   tipo_biologico, dosis_recomendada, via_administracion
            FROM protocolos_sanitarios
            ORDER BY dia_vida_aplicacion, codigo_plan;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Protocolos.Add(new ProtocoloSanitarioCrudItem
                {
                    Id = r.GetGuid(0),
                    CodigoPlan = r.GetString(1),
                    Nombre = r.GetString(2),
                    EtapaAplicacion = r.GetString(3),
                    DiaVidaAplicacion = r.GetInt32(4),
                    TipoBiologico = r.GetString(5),
                    DosisRecomendada = r.GetString(6),
                    ViaAdministracion = r.GetString(7)
                });
            }
        }

        // 5. Silos / Depósitos (todos ven lectura, solo Admin edita)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, codigo, nombre, capacidad_maxima_kg, nivel_actual_kg,
                   COALESCE(tipo_insumo_principal, 'Sin asignar'),
                   COALESCE(sistema_dispensador, 'Manual / Tolva'),
                   COALESCE(estado_sensor, 'online')
            FROM silos_depositos
            ORDER BY codigo;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Silos.Add(new SiloCrudItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    Nombre = r.GetString(2),
                    CapacidadMaximaKg = r.GetDecimal(3),
                    NivelActualKg = r.GetDecimal(4),
                    TipoInsumoPrincipal = r.GetString(5),
                    SistemaDispensador = r.GetString(6),
                    EstadoSensor = r.GetString(7)
                });
            }
        }

        // 6. Categorías de Insumos
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, codigo, nombre, COALESCE(descripcion, '')
            FROM categorias_insumos
            ORDER BY codigo;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.CategoriasInsumo.Add(new CategoriaInsumoCrudItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    Nombre = r.GetString(2),
                    Descripcion = r.GetString(3)
                });
            }
        }

        // 7. Líneas Genéticas (Admin y Veterinario)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT id, nombre, casa_genetica,
                   COALESCE(potencial_gmd_g_dia, 950),
                   COALESCE(fcr_teorico_objetivo, 2.40),
                   COALESCE(prolificidad_objetivo_nac_vivos, 14.0),
                   COALESCE(descripcion, '')
            FROM lineas_geneticas
            ORDER BY nombre;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.LineasGeneticas.Add(new LineaGeneticaCrudItem
                {
                    Id = r.GetGuid(0),
                    Nombre = r.GetString(1),
                    CasaGenetica = r.GetString(2),
                    PotencialGmdGDia = r.GetInt32(3),
                    FcrTeoricoObjetivo = r.GetDecimal(4),
                    ProlificidadObjetivoNacVivos = r.GetDecimal(5),
                    Descripcion = r.GetString(6)
                });
            }
        }

        // 8. Auxiliares para selects de galpones
        await using (var cmd = new NpgsqlCommand("SELECT codigo, nombre FROM galpones_naves WHERE activo = TRUE ORDER BY codigo;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
                vm.GalponesOpciones.Add((r.GetString(0), r.GetString(1)));
        }

        // 9. Centros de Costo y Granja (Exclusivo Administrador)
        if (esAdmin)
        {
            await using (var cmd = new NpgsqlCommand(@"
                SELECT id, codigo, nombre, COALESCE(porcentaje_peso_presupuestal, 0)
                FROM centros_costo
                ORDER BY codigo;", conn))
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                while (await r.ReadAsync())
                {
                    vm.CentrosCosto.Add(new CentroCostoCrudItem
                    {
                        Id = r.GetGuid(0),
                        Codigo = r.GetString(1),
                        Nombre = r.GetString(2),
                        PorcentajePesoPresupuestal = r.GetDecimal(3)
                    });
                }
            }

            await using (var cmd = new NpgsqlCommand(@"
                SELECT id, codigo, nombre, COALESCE(ubicacion, ''),
                       COALESCE(superficie_hectareas, 0), capacidad_total_cabezas,
                       COALESCE(estatus_sanitario_nacional, '')
                FROM granjas
                ORDER BY created_at
                LIMIT 1;", conn))
            await using (var r = await cmd.ExecuteReaderAsync())
            {
                if (await r.ReadAsync())
                {
                    vm.Granja = new GranjaConfigCrudItem
                    {
                        Id = r.GetGuid(0),
                        Codigo = r.GetString(1),
                        Nombre = r.GetString(2),
                        Ubicacion = r.GetString(3),
                        SuperficieHectareas = r.GetDecimal(4),
                        CapacidadTotalCabezas = r.GetInt32(5),
                        EstatusSanitarioNacional = r.GetString(6)
                    };
                }
            }
        }

        return vm;
    }

    // ---- 1. CRUD catalogo_labores_campo ----
    public async Task<(bool Ok, string Message)> GuardarLaborCatalogoAsync(LaborCatalogoInput input, bool puedeEditarTarifaYTipoGasto)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y el nombre de la labor son obligatorios.");

        var tipoReg = puedeEditarTarifaYTipoGasto && string.Equals(input.TipoRegistro, "GASTO_OPERATIVO", StringComparison.OrdinalIgnoreCase)
            ? "GASTO_OPERATIVO"
            : "LABOR_CAMPO";
        var categoria = string.IsNullOrWhiteSpace(input.Categoria) ? "Manejo" : input.Categoria.Trim();
        var tarifa = puedeEditarTarifaYTipoGasto ? Math.Max(0m, Math.Round(input.TarifaReferenciaNio, 2)) : 0m;
        var orden = input.Orden <= 0 ? 100 : input.Orden;

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                var setTipoYTarifa = puedeEditarTarifaYTipoGasto
                    ? "tipo_registro = @tipo, tarifa_referencia_nio = @tarifa, centro_costo_codigo = @cc,"
                    : "";
                string sqlUp = $@"
                    UPDATE catalogo_labores_campo
                    SET codigo = @cod,
                        nombre = @nom,
                        {setTipoYTarifa}
                        categoria = @cat,
                        etapa_sugerida = @etapa,
                        galpon_sugerido = @galp,
                        duracion_sugerida = @dur,
                        rol_sugerido = @rol,
                        requiere_insumo = @req,
                        orden = @orden
                    WHERE id = @id
                      {(!puedeEditarTarifaYTipoGasto ? "AND tipo_registro <> 'GASTO_OPERATIVO'" : "")};";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("cat", categoria);
                cmd.Parameters.AddWithValue("etapa", DbOrNull(input.EtapaSugerida));
                cmd.Parameters.AddWithValue("galp", DbOrNull(input.GalponSugerido));
                cmd.Parameters.AddWithValue("dur", DbOrNull(input.DuracionSugerida));
                cmd.Parameters.AddWithValue("rol", string.IsNullOrWhiteSpace(input.RolSugerido) ? "Operario" : input.RolSugerido.Trim());
                cmd.Parameters.AddWithValue("req", input.RequiereInsumo);
                cmd.Parameters.AddWithValue("orden", orden);
                if (puedeEditarTarifaYTipoGasto)
                {
                    cmd.Parameters.AddWithValue("tipo", tipoReg);
                    cmd.Parameters.AddWithValue("tarifa", tarifa);
                    cmd.Parameters.AddWithValue("cc", DbOrNull(string.IsNullOrWhiteSpace(input.CentroCostoCodigo) ? CentroCostoPorCategoria(categoria) : input.CentroCostoCodigo));
                }

                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Labor no encontrada o sin permiso para editar conceptos financieros.");
                InvalidarCachesOperativos();
                return (true, $"Labor '{nombre}' ({codigo}) actualizada.");
            }
            else
            {
                var cc = string.IsNullOrWhiteSpace(input.CentroCostoCodigo)
                    ? CentroCostoPorCategoria(categoria)
                    : input.CentroCostoCodigo.Trim().ToUpperInvariant();
                string sqlIn = @"
                    INSERT INTO catalogo_labores_campo (
                        granja_id, codigo, nombre, tipo_registro, categoria,
                        etapa_sugerida, galpon_sugerido, duracion_sugerida,
                        tarifa_referencia_nio, centro_costo_codigo, rol_sugerido,
                        requiere_insumo, activo, orden
                    ) VALUES (
                        @granja, @cod, @nom, @tipo, @cat,
                        @etapa, @galp, @dur,
                        @tarifa, @cc, @rol,
                        @req, TRUE, @orden
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("tipo", tipoReg);
                cmd.Parameters.AddWithValue("cat", categoria);
                cmd.Parameters.AddWithValue("etapa", DbOrNull(input.EtapaSugerida));
                cmd.Parameters.AddWithValue("galp", DbOrNull(input.GalponSugerido));
                cmd.Parameters.AddWithValue("dur", DbOrNull(input.DuracionSugerida));
                cmd.Parameters.AddWithValue("tarifa", tarifa);
                cmd.Parameters.AddWithValue("cc", cc);
                cmd.Parameters.AddWithValue("rol", string.IsNullOrWhiteSpace(input.RolSugerido) ? "Operario" : input.RolSugerido.Trim());
                cmd.Parameters.AddWithValue("req", input.RequiereInsumo);
                cmd.Parameters.AddWithValue("orden", orden);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Labor '{nombre}' ({codigo}) creada.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe una labor o concepto con el código '{codigo}'.");
        }
    }

    public Task<bool> ToggleLaborCatalogoAsync(Guid id)
        => ToggleTablaActivoAsync("catalogo_labores_campo", id);

    public async Task<(bool Ok, string Message)> EliminarLaborCatalogoAsync(Guid id, bool esAdmin)
    {
        if (id == Guid.Empty) return (false, "Identificador inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        string sql = esAdmin
            ? "DELETE FROM catalogo_labores_campo WHERE id = @id;"
            : "DELETE FROM catalogo_labores_campo WHERE id = @id AND tipo_registro <> 'GASTO_OPERATIVO';";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (!ok) return (false, "Registro no encontrado o sin permisos.");
        InvalidarCachesOperativos();
        return (true, "Labor eliminada del catálogo maestro.");
    }

    // ---- 2. CRUD catalogo_horarios_turnos ----
    public async Task<(bool Ok, string Message)> GuardarHorarioCatalogoAsync(HorarioCatalogoInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        var horaIni = (input.HoraInicio ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre) || string.IsNullOrWhiteSpace(horaIni))
            return (false, "El código, nombre y hora de inicio son obligatorios.");

        var tipoHor = string.IsNullOrWhiteSpace(input.TipoHorario) ? "TURNO_JORNADA" : input.TipoHorario.Trim().ToUpperInvariant();
        var prioridad = string.IsNullOrWhiteSpace(input.PrioridadDefault) ? "Media" : input.PrioridadDefault.Trim();
        var orden = input.Orden <= 0 ? 100 : input.Orden;

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE catalogo_horarios_turnos
                    SET codigo = @cod,
                        nombre = @nom,
                        tipo_horario = @tipo,
                        hora_inicio = @hini,
                        hora_fin = @hfin,
                        categoria_actividad = @cat,
                        etapa_aplicable = @etapa,
                        rol_responsable = @rol,
                        prioridad_default = @prio,
                        descripcion = @descr,
                        orden = @orden
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("tipo", tipoHor);
                cmd.Parameters.AddWithValue("hini", horaIni);
                cmd.Parameters.AddWithValue("hfin", DbOrNull(input.HoraFin));
                cmd.Parameters.AddWithValue("cat", DbOrNull(input.CategoriaActividad));
                cmd.Parameters.AddWithValue("etapa", DbOrNull(input.EtapaAplicable));
                cmd.Parameters.AddWithValue("rol", string.IsNullOrWhiteSpace(input.RolResponsable) ? "Operario" : input.RolResponsable.Trim());
                cmd.Parameters.AddWithValue("prio", prioridad);
                cmd.Parameters.AddWithValue("descr", DbOrNull(input.Descripcion));
                cmd.Parameters.AddWithValue("orden", orden);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Horario/turno no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Horario '{nombre}' actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO catalogo_horarios_turnos (
                        granja_id, codigo, nombre, tipo_horario, hora_inicio, hora_fin,
                        categoria_actividad, etapa_aplicable, rol_responsable,
                        prioridad_default, descripcion, activo, orden
                    ) VALUES (
                        @granja, @cod, @nom, @tipo, @hini, @hfin,
                        @cat, @etapa, @rol,
                        @prio, @descr, TRUE, @orden
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("tipo", tipoHor);
                cmd.Parameters.AddWithValue("hini", horaIni);
                cmd.Parameters.AddWithValue("hfin", DbOrNull(input.HoraFin));
                cmd.Parameters.AddWithValue("cat", DbOrNull(input.CategoriaActividad));
                cmd.Parameters.AddWithValue("etapa", DbOrNull(input.EtapaAplicable));
                cmd.Parameters.AddWithValue("rol", string.IsNullOrWhiteSpace(input.RolResponsable) ? "Operario" : input.RolResponsable.Trim());
                cmd.Parameters.AddWithValue("prio", prioridad);
                cmd.Parameters.AddWithValue("descr", DbOrNull(input.Descripcion));
                cmd.Parameters.AddWithValue("orden", orden);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Horario '{nombre}' creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un horario/turno con el código '{codigo}'.");
        }
    }

    public Task<bool> ToggleHorarioCatalogoAsync(Guid id)
        => ToggleTablaActivoAsync("catalogo_horarios_turnos", id);

    public Task<(bool Ok, string Message)> EliminarHorarioCatalogoAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM catalogo_horarios_turnos WHERE id = @id;",
            "", id,
            "Horario/turno eliminado del catálogo.",
            "No se pudo eliminar el horario.", false);

    // ---- 3. CRUD catalogo_clinico_sanitario ----
    public async Task<(bool Ok, string Message)> GuardarClinicoCatalogoAsync(ClinicoCatalogoInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var tipo = (input.TipoCatalogo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(tipo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "Código, tipo de catálogo y nombre son obligatorios.");

        var retiro = Math.Max(0, input.DiasRetiroReferencia);
        var orden = input.Orden <= 0 ? 100 : input.Orden;

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE catalogo_clinico_sanitario
                    SET codigo = @cod,
                        tipo_catalogo = @tipo,
                        nombre = @nom,
                        subcategoria = @subcat,
                        dias_retiro_referencia = @ret,
                        orden = @orden
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("tipo", tipo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("subcat", DbOrNull(input.Subcategoria));
                cmd.Parameters.AddWithValue("ret", retiro);
                cmd.Parameters.AddWithValue("orden", orden);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Ítem clínico no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Ítem clínico '{nombre}' actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO catalogo_clinico_sanitario (
                        granja_id, codigo, tipo_catalogo, nombre, subcategoria, dias_retiro_referencia, activo, orden
                    ) VALUES (
                        @granja, @cod, @tipo, @nom, @subcat, @ret, TRUE, @orden
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("tipo", tipo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("subcat", DbOrNull(input.Subcategoria));
                cmd.Parameters.AddWithValue("ret", retiro);
                cmd.Parameters.AddWithValue("orden", orden);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Ítem clínico '{nombre}' creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un ítem clínico con el código '{codigo}'.");
        }
    }

    public Task<bool> ToggleClinicoCatalogoAsync(Guid id)
        => ToggleTablaActivoAsync("catalogo_clinico_sanitario", id);

    public Task<(bool Ok, string Message)> EliminarClinicoCatalogoAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM catalogo_clinico_sanitario WHERE id = @id;",
            "", id,
            "Ítem clínico eliminado del catálogo.",
            "No se pudo eliminar el ítem clínico.", false);

    // ---- 4. CRUD protocolos_sanitarios ----
    public async Task<(bool Ok, string Message)> GuardarProtocoloSanitarioAsync(ProtocoloSanitarioInput input)
    {
        var codigo = (input.CodigoPlan ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        var etapa = (input.EtapaAplicacion ?? "").Trim();
        var bio = (input.TipoBiologico ?? "").Trim();
        var dosis = (input.DosisRecomendada ?? "").Trim();
        var via = (input.ViaAdministracion ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre) ||
            string.IsNullOrWhiteSpace(etapa) || string.IsNullOrWhiteSpace(bio) ||
            string.IsNullOrWhiteSpace(dosis) || string.IsNullOrWhiteSpace(via))
            return (false, "Todos los campos del protocolo sanitario son obligatorios.");

        var dia = Math.Max(0, input.DiaVidaAplicacion);

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE protocolos_sanitarios
                    SET codigo_plan = @cod,
                        nombre = @nom,
                        etapa_aplicacion = @etapa,
                        dia_vida_aplicacion = @dia,
                        tipo_biologico = @bio,
                        dosis_recomendada = @dosis,
                        via_administracion = @via
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("etapa", etapa);
                cmd.Parameters.AddWithValue("dia", dia);
                cmd.Parameters.AddWithValue("bio", bio);
                cmd.Parameters.AddWithValue("dosis", dosis);
                cmd.Parameters.AddWithValue("via", via);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Protocolo sanitario no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Protocolo '{codigo}' actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO protocolos_sanitarios (
                        codigo_plan, nombre, etapa_aplicacion, dia_vida_aplicacion,
                        tipo_biologico, dosis_recomendada, via_administracion
                    ) VALUES (@cod, @nom, @etapa, @dia, @bio, @dosis, @via);";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("etapa", etapa);
                cmd.Parameters.AddWithValue("dia", dia);
                cmd.Parameters.AddWithValue("bio", bio);
                cmd.Parameters.AddWithValue("dosis", dosis);
                cmd.Parameters.AddWithValue("via", via);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Protocolo sanitario '{codigo}' creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un protocolo con el código '{codigo}'.");
        }
    }

    public Task<(bool Ok, string Message)> EliminarProtocoloSanitarioAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM protocolos_sanitarios WHERE id = @id;",
            "", id,
            "Protocolo sanitario eliminado.",
            "No se puede eliminar este protocolo porque ya tiene aplicaciones sanitarias registradas en lotes.", false);

    // ---- 5. CRUD silos_depositos ----
    public async Task<(bool Ok, string Message)> GuardarSiloDepositoAsync(SiloDepositoInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y nombre del silo son obligatorios.");
        if (input.CapacidadMaximaKg <= 0)
            return (false, "La capacidad máxima (kg) debe ser mayor a cero.");
        if (input.NivelActualKg < 0)
            return (false, "El nivel actual (kg) no puede ser negativo.");

        var insumoPrinc = string.IsNullOrWhiteSpace(input.TipoInsumoPrincipal) ? "Sin asignar" : input.TipoInsumoPrincipal.Trim();
        var dispensador = string.IsNullOrWhiteSpace(input.SistemaDispensador) ? "Auger Sinfín Automatizado" : input.SistemaDispensador.Trim();
        var estado = string.IsNullOrWhiteSpace(input.EstadoSensor) ? "online" : input.EstadoSensor.Trim().ToLowerInvariant();

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE silos_depositos
                    SET codigo = @cod,
                        nombre = @nom,
                        capacidad_maxima_kg = @cap,
                        nivel_actual_kg = @niv,
                        tipo_insumo_principal = @ins,
                        sistema_dispensador = @disp,
                        estado_sensor = @est,
                        ultima_sincronizacion = NOW()
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("cap", Math.Round(input.CapacidadMaximaKg, 2));
                cmd.Parameters.AddWithValue("niv", Math.Round(input.NivelActualKg, 2));
                cmd.Parameters.AddWithValue("ins", insumoPrinc);
                cmd.Parameters.AddWithValue("disp", dispensador);
                cmd.Parameters.AddWithValue("est", estado);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Silo no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Silo '{nombre}' ({codigo}) actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO silos_depositos (
                        granja_id, codigo, nombre, capacidad_maxima_kg, nivel_actual_kg,
                        tipo_insumo_principal, sistema_dispensador, estado_sensor, ultima_sincronizacion
                    ) VALUES (@granja, @cod, @nom, @cap, @niv, @ins, @disp, @est, NOW());";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("cap", Math.Round(input.CapacidadMaximaKg, 2));
                cmd.Parameters.AddWithValue("niv", Math.Round(input.NivelActualKg, 2));
                cmd.Parameters.AddWithValue("ins", insumoPrinc);
                cmd.Parameters.AddWithValue("disp", dispensador);
                cmd.Parameters.AddWithValue("est", estado);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Silo '{nombre}' ({codigo}) creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un silo con el código '{codigo}'.");
        }
    }

    public async Task<(bool Ok, string Message)> EliminarSiloDepositoAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de silo inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using (var cmdAct = new NpgsqlCommand(
            "SELECT COUNT(*) FROM insumos_catalogo WHERE silo_deposito_id = @id AND activo = TRUE;", conn))
        {
            cmdAct.Parameters.AddWithValue("id", id);
            var insumosActivos = Convert.ToInt64(await cmdAct.ExecuteScalarAsync() ?? 0);
            if (insumosActivos > 0)
                return (false, $"No se puede eliminar este silo porque tiene {insumosActivos} insumo(s) activo(s) asignado(s) en Inventario. Reasígnalos o desactívalos primero.");
        }

        // Desvincular referencias de insumos ya desactivados antes de borrar físicamente el silo
        await using (var cmdClean = new NpgsqlCommand(
            "UPDATE insumos_catalogo SET silo_deposito_id = NULL WHERE silo_deposito_id = @id AND activo = FALSE;", conn))
        {
            cmdClean.Parameters.AddWithValue("id", id);
            await cmdClean.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmdDel = new NpgsqlCommand("DELETE FROM silos_depositos WHERE id = @id;", conn);
            cmdDel.Parameters.AddWithValue("id", id);
            var ok = await cmdDel.ExecuteNonQueryAsync() > 0;
            if (!ok) return (false, "No se encontró el silo especificado.");
            InvalidarCachesOperativos();
            return (true, "Silo eliminado permanentemente del sistema.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            return (false, "No se puede eliminar este silo porque tiene movimientos históricos en Kardex vinculados.");
        }
    }

    // ---- 6. CRUD categorias_insumos ----
    public async Task<(bool Ok, string Message)> GuardarCategoriaInsumoAsync(CategoriaInsumoInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y nombre de la categoría son obligatorios.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = "UPDATE categorias_insumos SET codigo = @cod, nombre = @nom, descripcion = @desc WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("desc", DbOrNull(input.Descripcion));
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Categoría no encontrada.");
                InvalidarCachesOperativos();
                return (true, $"Categoría '{nombre}' actualizada.");
            }
            else
            {
                string sqlIn = "INSERT INTO categorias_insumos (codigo, nombre, descripcion) VALUES (@cod, @nom, @desc);";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("desc", DbOrNull(input.Descripcion));
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Categoría '{nombre}' creada.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe una categoría con el código '{codigo}'.");
        }
    }

    public Task<(bool Ok, string Message)> EliminarCategoriaInsumoAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM categorias_insumos WHERE id = @id;",
            "", id,
            "Categoría de insumo eliminada.",
            "No se puede eliminar esta categoría porque tiene insumos asociados en inventario.", false);

    // ---- 7. CRUD centros_costo ----
    public async Task<(bool Ok, string Message)> GuardarCentroCostoAsync(CentroCostoInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y nombre del centro de costo son obligatorios.");

        var peso = Math.Clamp(Math.Round(input.PorcentajePesoPresupuestal, 2), 0m, 100m);

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE centros_costo
                    SET codigo = @cod, nombre = @nom, porcentaje_peso_presupuestal = @peso
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("peso", peso);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Centro de costo no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Centro de costo '{codigo}' actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO centros_costo (granja_id, codigo, nombre, porcentaje_peso_presupuestal)
                    VALUES (@granja, @cod, @nom, @peso);";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("peso", peso);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Centro de costo '{codigo}' creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un centro de costo con el código '{codigo}'.");
        }
    }

    public Task<(bool Ok, string Message)> EliminarCentroCostoAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM centros_costo WHERE id = @id;",
            "", id,
            "Centro de costo eliminado.",
            "No se puede eliminar este centro de costo porque tiene presupuestos o transacciones financieras vinculadas.", false);

    // ---- 8. CRUD lineas_geneticas ----
    public async Task<(bool Ok, string Message)> GuardarLineaGeneticaAsync(LineaGeneticaInput input)
    {
        var nombre = (input.Nombre ?? "").Trim();
        var casa = string.IsNullOrWhiteSpace(input.CasaGenetica) ? "Propia / Mixta" : input.CasaGenetica.Trim();
        if (string.IsNullOrWhiteSpace(nombre))
            return (false, "El nombre de la línea genética es obligatorio.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE lineas_geneticas
                    SET nombre = @nom,
                        casa_genetica = @casa,
                        potencial_gmd_g_dia = @gmd,
                        fcr_teorico_objetivo = @fcr,
                        prolificidad_objetivo_nac_vivos = @prol,
                        descripcion = @desc
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("casa", casa);
                cmd.Parameters.AddWithValue("gmd", Math.Max(0, input.PotencialGmdGDia));
                cmd.Parameters.AddWithValue("fcr", Math.Max(0m, Math.Round(input.FcrTeoricoObjetivo, 2)));
                cmd.Parameters.AddWithValue("prol", Math.Max(0m, Math.Round(input.ProlificidadObjetivoNacVivos, 2)));
                cmd.Parameters.AddWithValue("desc", DbOrNull(input.Descripcion));
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Línea genética no encontrada.");
                InvalidarCachesOperativos();
                return (true, $"Línea genética '{nombre}' actualizada.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO lineas_geneticas (
                        nombre, casa_genetica, potencial_gmd_g_dia, fcr_teorico_objetivo,
                        prolificidad_objetivo_nac_vivos, descripcion
                    ) VALUES (@nom, @casa, @gmd, @fcr, @prol, @desc);";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.AddWithValue("casa", casa);
                cmd.Parameters.AddWithValue("gmd", Math.Max(0, input.PotencialGmdGDia));
                cmd.Parameters.AddWithValue("fcr", Math.Max(0m, Math.Round(input.FcrTeoricoObjetivo, 2)));
                cmd.Parameters.AddWithValue("prol", Math.Max(0m, Math.Round(input.ProlificidadObjetivoNacVivos, 2)));
                cmd.Parameters.AddWithValue("desc", DbOrNull(input.Descripcion));
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Línea genética '{nombre}' creada.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe una línea genética llamada '{nombre}'.");
        }
    }

    public Task<(bool Ok, string Message)> EliminarLineaGeneticaAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM lineas_geneticas WHERE id = @id;",
            "", id,
            "Línea genética eliminada.",
            "No se puede eliminar esta línea genética porque está asignada a lotes, cerdas o verracos.", false);

    // ---- 9. UPDATE granjas ----
    public async Task<(bool Ok, string Message)> ActualizarGranjaConfigAsync(GranjaConfigInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        if (input.Id == Guid.Empty) return (false, "Identificador de granja inválido.");
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y nombre de la granja son obligatorios.");
        if (input.CapacidadTotalCabezas <= 0)
            return (false, "La capacidad total de cabezas debe ser mayor a cero.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            string sql = @"
                UPDATE granjas
                SET codigo = @cod,
                    nombre = @nom,
                    ubicacion = @ub,
                    superficie_hectareas = @sup,
                    capacidad_total_cabezas = @cap,
                    estatus_sanitario_nacional = @est,
                    updated_at = NOW()
                WHERE id = @id;";
            await using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("id", input.Id);
            cmd.Parameters.AddWithValue("cod", codigo);
            cmd.Parameters.AddWithValue("nom", nombre);
            cmd.Parameters.AddWithValue("ub", DbOrNull(input.Ubicacion));
            cmd.Parameters.AddWithValue("sup", Math.Max(0m, Math.Round(input.SuperficieHectareas, 2)));
            cmd.Parameters.AddWithValue("cap", input.CapacidadTotalCabezas);
            cmd.Parameters.AddWithValue("est", DbOrNull(input.EstatusSanitarioNacional));
            var ok = await cmd.ExecuteNonQueryAsync() > 0;
            if (!ok) return (false, "Granja no encontrada.");
            InvalidarCachesOperativos();
            return (true, $"Configuración de granja '{nombre}' actualizada.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe otra granja con el código '{codigo}'.");
        }
    }

    // =========================================================================
    // B. CRUD DE REPRODUCCIÓN (cerdas_reproductoras y verracos_semen)
    // =========================================================================
    public async Task<(bool Ok, string Message)> GuardarCerdaReproductoraAsync(CerdaReproductoraInput input)
    {
        var caravana = (input.Caravana ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(caravana))
            return (false, "La caravana de la cerda es obligatoria.");

        var estado = string.IsNullOrWhiteSpace(input.EstadoFisiologico) ? "vacia_espera_celo" : input.EstadoFisiologico.Trim();
        var paridad = Math.Max(0, input.ParidadAcumulada);
        var prolificidad = Math.Max(0m, Math.Round(input.ProlificidadHistoricaMedia, 2));
        var estatusSan = string.IsNullOrWhiteSpace(input.EstatusSanitario) ? "Óptimo / Sanitizado" : input.EstatusSanitario.Trim();

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE cerdas_reproductoras
                    SET caravana = @car,
                        rfid = @rfid,
                        linea_genetica_id = @lin,
                        galpon_id = @galp,
                        jaula_numero = @jaula,
                        fecha_nacimiento = @fnac,
                        fecha_ingreso_hato = @fing,
                        paridad_acumulada = @par,
                        estado_fisiologico = @est,
                        estatus_sanitario = @san,
                        prolificidad_historica_media = @prol,
                        updated_at = NOW()
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("car", caravana);
                cmd.Parameters.AddWithValue("rfid", DbOrNull(input.Rfid));
                cmd.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(input.LineaGeneticaId) });
                cmd.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(input.GalponId) });
                cmd.Parameters.AddWithValue("jaula", DbOrNull(input.JaulaNumero));
                cmd.Parameters.Add(new NpgsqlParameter("fnac", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaNacimiento) });
                cmd.Parameters.Add(new NpgsqlParameter("fing", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaIngresoHato) });
                cmd.Parameters.AddWithValue("par", paridad);
                cmd.Parameters.AddWithValue("est", estado);
                cmd.Parameters.AddWithValue("san", estatusSan);
                cmd.Parameters.AddWithValue("prol", prolificidad);
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Cerda reproductora no encontrada.");
                InvalidarCachesOperativos();
                return (true, $"Cerda '{caravana}' actualizada en el padrón reproductivo.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO cerdas_reproductoras (
                        granja_id, caravana, rfid, linea_genetica_id, galpon_id, jaula_numero,
                        fecha_nacimiento, fecha_ingreso_hato, paridad_acumulada,
                        estado_fisiologico, estatus_sanitario, prolificidad_historica_media, activa
                    ) VALUES (
                        @granja, @car, @rfid, @lin, @galp, @jaula,
                        @fnac, @fing, @par,
                        @est, @san, @prol, TRUE
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("car", caravana);
                cmd.Parameters.AddWithValue("rfid", DbOrNull(input.Rfid));
                cmd.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(input.LineaGeneticaId) });
                cmd.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(input.GalponId) });
                cmd.Parameters.AddWithValue("jaula", DbOrNull(input.JaulaNumero));
                cmd.Parameters.Add(new NpgsqlParameter("fnac", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaNacimiento) });
                cmd.Parameters.Add(new NpgsqlParameter("fing", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaIngresoHato) });
                cmd.Parameters.AddWithValue("par", paridad);
                cmd.Parameters.AddWithValue("est", estado);
                cmd.Parameters.AddWithValue("san", estatusSan);
                cmd.Parameters.AddWithValue("prol", prolificidad);
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Cerda '{caravana}' registrada en el hato reproductivo.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, "Ya existe otra cerda registrada con esa Caravana o código RFID.");
        }
    }

    public Task<bool> ToggleCerdaActivaAsync(Guid id)
        => ToggleTablaActivoAsync("cerdas_reproductoras", id, "activa");

    public Task<(bool Ok, string Message)> EliminarCerdaReproductoraAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM cerdas_reproductoras WHERE id = @id;",
            "UPDATE cerdas_reproductoras SET activa = FALSE, updated_at = NOW() WHERE id = @id;",
            id,
            "Cerda reproductora eliminada del padrón.",
            "La cerda tiene historial de servicios IA o partos; se desactivó (baja lógica) para preservar la trazabilidad.",
            true);

    public async Task<(bool Ok, string Message)> GuardarVerracoSemenAsync(VerracoSemenInput input)
    {
        var codigo = (input.Codigo ?? "").Trim().ToUpperInvariant();
        var nombre = (input.Nombre ?? "").Trim();
        var tipo = string.IsNullOrWhiteSpace(input.TipoReproductor) ? "Dosis Refrigerada IA" : input.TipoReproductor.Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(nombre))
            return (false, "El código y nombre del verraco/dosis son obligatorios.");

        var viab = Math.Clamp(Math.Round(input.ViabilidadEspermaticaPct, 2), 0m, 100m);
        var conc = Math.Max(0m, Math.Round(input.ConcentracionBillones, 2));

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE verracos_semen
                    SET codigo = @cod,
                        nombre = @nom,
                        linea_genetica_id = @lin,
                        tipo_reproductor = @tipo,
                        viabilidad_espermatica_pct = @viab,
                        concentracion_billones = @conc,
                        lote_dosis = @lote,
                        fecha_extraccion_recepcion = @fext
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(input.LineaGeneticaId) });
                cmd.Parameters.AddWithValue("tipo", tipo);
                cmd.Parameters.AddWithValue("viab", viab);
                cmd.Parameters.AddWithValue("conc", conc);
                cmd.Parameters.AddWithValue("lote", DbOrNull(input.LoteDosis));
                cmd.Parameters.Add(new NpgsqlParameter("fext", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaExtraccionRecepcion) });
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Verraco o lote seminal no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Verraco / Dosis '{nombre}' ({codigo}) actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO verracos_semen (
                        granja_id, codigo, nombre, linea_genetica_id, tipo_reproductor,
                        viabilidad_espermatica_pct, concentracion_billones, lote_dosis,
                        fecha_extraccion_recepcion, activo
                    ) VALUES (
                        @granja, @cod, @nom, @lin, @tipo,
                        @viab, @conc, @lote,
                        @fext, TRUE
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("nom", nombre);
                cmd.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(input.LineaGeneticaId) });
                cmd.Parameters.AddWithValue("tipo", tipo);
                cmd.Parameters.AddWithValue("viab", viab);
                cmd.Parameters.AddWithValue("conc", conc);
                cmd.Parameters.AddWithValue("lote", DbOrNull(input.LoteDosis));
                cmd.Parameters.Add(new NpgsqlParameter("fext", NpgsqlDbType.Date) { Value = DbOrNull(input.FechaExtraccionRecepcion) });
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Verraco / Dosis '{nombre}' ({codigo}) creado.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un verraco o lote seminal con el código '{codigo}'.");
        }
    }

    public Task<bool> ToggleVerracoActivoAsync(Guid id)
        => ToggleTablaActivoAsync("verracos_semen", id);

    public Task<(bool Ok, string Message)> EliminarVerracoSemenAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM verracos_semen WHERE id = @id;",
            "UPDATE verracos_semen SET activo = FALSE WHERE id = @id;",
            id,
            "Verraco / dosis eliminado del catálogo.",
            "El verraco tiene servicios IA vinculados en el historial; se desactivó para preservar registros.",
            true);

    // =========================================================================
    // C. CRUD DE USUARIOS (Actualizar + Eliminar Seguro)
    // =========================================================================
    public async Task<(bool Exito, string Mensaje)> ActualizarUsuarioAsync(EditarUsuarioInput input, Guid? currentUserId = null)
    {
        if (input.Id == Guid.Empty) return (false, "Identificador de usuario inválido.");
        if (string.IsNullOrWhiteSpace(input.NombreUsuario) || string.IsNullOrWhiteSpace(input.Nombre))
            return (false, "El nombre de usuario y el nombre completo son obligatorios.");

        var username = input.NombreUsuario.Trim().ToLowerInvariant();
        var nuevoRol = string.IsNullOrWhiteSpace(input.Rol) ? "operario_galpon" : input.Rol.Trim();
        var nuevaPass = input.NuevaPassword?.Trim();
        if (!string.IsNullOrEmpty(nuevaPass) && nuevaPass.Length < 4)
            return (false, "La nueva contraseña debe tener al menos 4 caracteres.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // Validar duplicado excluyendo el propio ID
        await using (var cmdDup = new NpgsqlCommand(
            "SELECT COUNT(*) FROM usuarios_operadores WHERE lower(nombre_usuario) = @u AND id <> @id;", conn))
        {
            cmdDup.Parameters.AddWithValue("u", username);
            cmdDup.Parameters.AddWithValue("id", input.Id);
            if (Convert.ToInt64(await cmdDup.ExecuteScalarAsync() ?? 0) > 0)
                return (false, $"Ya existe otra cuenta con el nombre de usuario '{username}'.");
        }

        // Verificar rol actual para evitar degradar el último Administrador activo
        string? rolAnterior = null;
        await using (var cmdRol = new NpgsqlCommand("SELECT rol FROM usuarios_operadores WHERE id = @id LIMIT 1;", conn))
        {
            cmdRol.Parameters.AddWithValue("id", input.Id);
            rolAnterior = (await cmdRol.ExecuteScalarAsync())?.ToString();
            if (rolAnterior == null) return (false, "Usuario no encontrado.");
        }

        if (AppRoles.Normalizar(rolAnterior) == AppRoles.Administrador && AppRoles.Normalizar(nuevoRol) != AppRoles.Administrador)
        {
            if (currentUserId.HasValue && currentUserId.Value == input.Id)
                return (false, "No puedes retirar el rol de Administrador a tu propia cuenta activa.");

            await using var cmdAdmins = new NpgsqlCommand(
                "SELECT COUNT(*) FROM usuarios_operadores WHERE activo = TRUE AND id <> @id AND lower(rol) IN ('administrador', 'administrador_financiero', 'admin');",
                conn);
            cmdAdmins.Parameters.AddWithValue("id", input.Id);
            if (Convert.ToInt64(await cmdAdmins.ExecuteScalarAsync() ?? 0) == 0)
                return (false, "Debe permanecer al menos un Administrador activo en el sistema.");
        }

        var passSql = string.IsNullOrEmpty(nuevaPass)
            ? ""
            : ", password_hash = crypt(@pass, gen_salt('bf', 10)), debe_cambiar_password = FALSE, intentos_fallidos = 0, bloqueado_hasta = NULL";

        string sqlUp = $@"
            UPDATE usuarios_operadores
            SET nombre_usuario = @user,
                nombre = @nom,
                rol = @rol,
                matricula_profesional = @mat,
                telefono = @tel,
                email = @email
                {passSql}
            WHERE id = @id;";

        await using var cmd = new NpgsqlCommand(sqlUp, conn);
        cmd.Parameters.AddWithValue("id", input.Id);
        cmd.Parameters.AddWithValue("user", username);
        cmd.Parameters.AddWithValue("nom", input.Nombre.Trim());
        cmd.Parameters.AddWithValue("rol", nuevoRol);
        cmd.Parameters.AddWithValue("mat", DbOrNull(input.MatriculaProfesional));
        cmd.Parameters.AddWithValue("tel", DbOrNull(input.Telefono));
        cmd.Parameters.AddWithValue("email", string.IsNullOrWhiteSpace(input.Email) ? DBNull.Value : input.Email.Trim().ToLowerInvariant());
        if (!string.IsNullOrEmpty(nuevaPass))
            cmd.Parameters.AddWithValue("pass", nuevaPass);

        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return (ok, ok
            ? (string.IsNullOrEmpty(nuevaPass)
                ? $"Cuenta '{username}' actualizada correctamente."
                : $"Cuenta '{username}' y contraseña actualizadas correctamente.")
            : "No se pudo actualizar la cuenta.");
    }

    public async Task<(bool Exito, string Mensaje)> EliminarUsuarioAsync(Guid id, Guid? currentUserId)
    {
        if (id == Guid.Empty) return (false, "Identificador de usuario inválido.");
        if (currentUserId.HasValue && currentUserId.Value == id)
            return (false, "No puedes eliminar tu propia cuenta de administrador mientras tienes sesión iniciada.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? rolTarget = null;
        await using (var cmdR = new NpgsqlCommand("SELECT rol FROM usuarios_operadores WHERE id = @id LIMIT 1;", conn))
        {
            cmdR.Parameters.AddWithValue("id", id);
            rolTarget = (await cmdR.ExecuteScalarAsync())?.ToString();
            if (rolTarget == null) return (false, "Usuario no encontrado.");
        }

        if (AppRoles.Normalizar(rolTarget) == AppRoles.Administrador)
        {
            await using var cmdAdmins = new NpgsqlCommand(
                "SELECT COUNT(*) FROM usuarios_operadores WHERE activo = TRUE AND id <> @id AND lower(rol) IN ('administrador', 'administrador_financiero', 'admin');",
                conn);
            cmdAdmins.Parameters.AddWithValue("id", id);
            if (Convert.ToInt64(await cmdAdmins.ExecuteScalarAsync() ?? 0) == 0)
                return (false, "Debe permanecer al menos un Administrador activo en el sistema.");
        }

        try
        {
            await using var cmdDel = new NpgsqlCommand("DELETE FROM usuarios_operadores WHERE id = @id;", conn);
            cmdDel.Parameters.AddWithValue("id", id);
            var ok = await cmdDel.ExecuteNonQueryAsync() > 0;
            if (ok) InvalidarCachesOperativos();
            return (ok, ok ? "Usuario eliminado permanentemente del sistema." : "No se encontró el usuario.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            await using var cmdSoft = new NpgsqlCommand("UPDATE usuarios_operadores SET activo = FALSE WHERE id = @id;", conn);
            cmdSoft.Parameters.AddWithValue("id", id);
            await cmdSoft.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, "El usuario ya había registrado movimientos operativos/auditoría; su cuenta fue desactivada de forma segura.");
        }
    }

    // =========================================================================
    // D. CRUD DE COMPRAS (Eliminar Proveedor y Producto de Catálogo)
    // =========================================================================
    public Task<(bool Ok, string Message)> EliminarProveedorAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM proveedores WHERE id = @id;",
            "UPDATE proveedores SET activo = FALSE WHERE id = @id;",
            id,
            "Proveedor eliminado del directorio.",
            "El proveedor tiene órdenes de compra en el historial; se ocultó como inactivo para preservar trazabilidad.",
            true);

    public Task<(bool Ok, string Message)> EliminarProductoCatalogoAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM catalogo_proveedores_productos WHERE id = @id;",
            "UPDATE catalogo_proveedores_productos SET activo = FALSE WHERE id = @id;",
            id,
            "Producto eliminado del catálogo de compras.",
            "El producto ya fue usado en órdenes de compra; se desactivó para preservar las facturas históricas.",
            true);

    // =========================================================================
    // E. CENTRO DINÁMICO DE INFRAESTRUCTURA (GALPONES, JAULAS, SILOS Y SENSORES)
    // =========================================================================
    public async Task<InstalacionesPageViewModel> GetInstalacionesPageDataAsync(bool esAdmin)
    {
        await EnsureBaseEntitiesAsync();
        var vm = new InstalacionesPageViewModel { EsAdmin = esAdmin };
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Todos los galpones (activos e inactivos) con conteo de lotes y cerdos activos
        await using (var cmdG = new NpgsqlCommand(@"
            SELECT g.id, g.codigo, g.nombre, COALESCE(g.tipo_sistema, 'ventilacion_natural'),
                   g.capacidad_cabezas,
                   COALESCE(g.temperatura_ambiente_celsius, 22.0),
                   COALESCE(g.humedad_relativa_pct, 60.0),
                   COALESCE(g.estado_sanitizacion, 'Aprobada Post-Vacío Sanitario'),
                   g.activo,
                   COALESCE((SELECT COUNT(*) FROM lotes_produccion l WHERE l.galpon_id = g.id AND l.estado = 'activo'), 0),
                   COALESCE((SELECT COUNT(*) FROM cerdos_individuales c WHERE c.galpon_id = g.id AND c.activo = TRUE), 0)
            FROM galpones_naves g
            ORDER BY g.activo DESC, g.codigo;", conn))
        await using (var rG = await cmdG.ExecuteReaderAsync())
        {
            while (await rG.ReadAsync())
            {
                vm.Galpones.Add(new GalponInfraCrudItem
                {
                    Id = rG.GetGuid(0),
                    Codigo = rG.GetString(1),
                    Nombre = rG.GetString(2),
                    TipoSistema = rG.GetString(3),
                    CapacidadCabezas = rG.GetInt32(4),
                    TemperaturaC = rG.GetDecimal(5),
                    HumedadPct = rG.GetDecimal(6),
                    EstadoSanitizacion = rG.GetString(7),
                    Activo = rG.GetBoolean(8),
                    LotesActivos = Convert.ToInt32(rG.GetInt64(9)),
                    CerdosActivos = Convert.ToInt32(rG.GetInt64(10))
                });
            }
        }

        // 2. Todas las jaulas/corrales (activas e inactivas) con ocupación real
        await using (var cmdJ = new NpgsqlCommand(@"
            SELECT j.id, j.galpon_id, j.codigo, j.nombre, j.etapa_zootecnica,
                   j.capacidad_maxima,
                   COALESCE(sub.total_alojados, 0) AS ocupacion_real,
                   j.tipo_instalacion,
                   COALESCE(j.observaciones, ''),
                   j.activo,
                   COALESCE(j.largo_fondo_metros, 5.0),
                   COALESCE(j.ancho_metros, 3.0),
                   COALESCE(j.area_m2, 15.0),
                   COALESCE(j.capacidad_lechones, 20),
                   COALESCE(j.capacidad_adultos, 6),
                   COALESCE(j.numero_jaula, 1),
                   COALESCE(g.codigo, ''),
                   COALESCE(g.nombre, 'Sin galpón asignado')
            FROM jaulas_corrales j
            LEFT JOIN galpones_naves g ON g.id = j.galpon_id
            LEFT JOIN (
                SELECT jaula_corral_id, COUNT(*) AS total_alojados
                FROM cerdos_individuales
                WHERE activo = TRUE AND jaula_corral_id IS NOT NULL
                GROUP BY jaula_corral_id
            ) sub ON sub.jaula_corral_id = j.id
            ORDER BY j.activo DESC, g.codigo NULLS LAST, j.numero_jaula, j.codigo;", conn))
        await using (var rJ = await cmdJ.ExecuteReaderAsync())
        {
            while (await rJ.ReadAsync())
            {
                var item = new JaulaInfraCrudItem
                {
                    Id = rJ.GetGuid(0),
                    GalponId = rJ.IsDBNull(1) ? null : rJ.GetGuid(1),
                    Codigo = rJ.GetString(2),
                    Nombre = rJ.GetString(3),
                    EtapaZootecnica = rJ.GetString(4),
                    CapacidadMaxima = rJ.GetInt32(5),
                    OcupacionReal = Convert.ToInt32(rJ.GetInt64(6)),
                    TipoInstalacion = rJ.GetString(7),
                    Observaciones = rJ.GetString(8),
                    Activo = rJ.GetBoolean(9),
                    LargoMetros = rJ.GetDecimal(10),
                    AnchoMetros = rJ.GetDecimal(11),
                    AreaM2 = rJ.GetDecimal(12),
                    CapacidadLechones = rJ.GetInt32(13),
                    CapacidadAdultos = rJ.GetInt32(14),
                    NumeroJaula = rJ.GetInt32(15),
                    GalponCodigo = rJ.GetString(16),
                    GalponNombre = rJ.GetString(17)
                };

                vm.TodasJaulas.Add(item);
                var galp = item.GalponId.HasValue ? vm.Galpones.FirstOrDefault(g => g.Id == item.GalponId.Value) : null;
                if (galp != null)
                    galp.Jaulas.Add(item);
                else
                    vm.JaulasHuerfanas.Add(item);
            }
        }

        // 3. Silos con conteo de insumos vinculados
        await using (var cmdS = new NpgsqlCommand(@"
            SELECT s.id, s.codigo, s.nombre, s.capacidad_maxima_kg, s.nivel_actual_kg,
                   COALESCE(s.tipo_insumo_principal, 'Sin asignar'),
                   COALESCE(s.sistema_dispensador, 'Auger Sinfín Automatizado'),
                   COALESCE(s.estado_sensor, 'online'),
                   COALESCE((SELECT COUNT(*) FROM insumos_catalogo i WHERE i.silo_deposito_id = s.id AND i.activo = TRUE), 0),
                   COALESCE((SELECT COUNT(*) FROM movimientos_kardex mk WHERE mk.silo_id = s.id), 0)
            FROM silos_depositos s
            ORDER BY s.codigo;", conn))
        await using (var rS = await cmdS.ExecuteReaderAsync())
        {
            while (await rS.ReadAsync())
            {
                vm.Silos.Add(new SiloInfraCrudItem
                {
                    Id = rS.GetGuid(0),
                    Codigo = rS.GetString(1),
                    Nombre = rS.GetString(2),
                    CapacidadMaximaKg = rS.GetDecimal(3),
                    NivelActualKg = rS.GetDecimal(4),
                    TipoInsumoPrincipal = rS.GetString(5),
                    SistemaDispensador = rS.GetString(6),
                    EstadoSensor = rS.GetString(7),
                    InsumosVinculados = Convert.ToInt32(rS.GetInt64(8)),
                    MovimientosKardex = Convert.ToInt32(rS.GetInt64(9))
                });
            }
        }

        // 4. Sensores de telemetría
        await using (var cmdSen = new NpgsqlCommand(@"
            SELECT st.id, st.galpon_id, g.codigo, g.nombre,
                   st.codigo_sensor, st.tipo_variable, st.unidad_medida,
                   st.valor_minimo_umbral, st.valor_maximo_umbral,
                   COALESCE(st.estado_operativo, 'activo'),
                   st.ultima_lectura_valor, st.ultima_lectura_fecha
            FROM sensores_telemetria st
            JOIN galpones_naves g ON g.id = st.galpon_id
            ORDER BY g.codigo, st.codigo_sensor;", conn))
        await using (var rSen = await cmdSen.ExecuteReaderAsync())
        {
            while (await rSen.ReadAsync())
            {
                vm.Sensores.Add(new SensorTelemetriaCrudItem
                {
                    Id = rSen.GetGuid(0),
                    GalponId = rSen.GetGuid(1),
                    GalponCodigo = rSen.GetString(2),
                    GalponNombre = rSen.GetString(3),
                    CodigoSensor = rSen.GetString(4),
                    TipoVariable = rSen.GetString(5),
                    UnidadMedida = rSen.GetString(6),
                    ValorMinimoUmbral = rSen.IsDBNull(7) ? null : rSen.GetDecimal(7),
                    ValorMaximoUmbral = rSen.IsDBNull(8) ? null : rSen.GetDecimal(8),
                    EstadoOperativo = rSen.GetString(9),
                    UltimaLecturaValor = rSen.IsDBNull(10) ? null : rSen.GetDecimal(10),
                    UltimaLecturaFecha = rSen.IsDBNull(11) ? null : rSen.GetDateTime(11)
                });
            }
        }

        // 5. Etapas Zootécnicas desde catálogo clínico
        await using (var cmdEtp = new NpgsqlCommand(@"
            SELECT nombre
            FROM catalogo_clinico_sanitario
            WHERE tipo_catalogo IN ('ETAPA_ZOOTECNICA', 'ETAPA_PRODUCTIVA') AND activo = TRUE
            ORDER BY orden, nombre;", conn))
        await using (var rEtp = await cmdEtp.ExecuteReaderAsync())
        {
            while (await rEtp.ReadAsync())
            {
                var et = rEtp.GetString(0).Trim();
                if (!string.IsNullOrWhiteSpace(et) && !vm.EtapasOpciones.Contains(et, StringComparer.OrdinalIgnoreCase))
                    vm.EtapasOpciones.Add(et);
            }
        }
        if (vm.EtapasOpciones.Count == 0)
            vm.EtapasOpciones.AddRange(new[] { "Maternidad", "Precebo", "Crecimiento", "Engorde", "Gestación", "Reemplazo" });

        return vm;
    }

    public async Task<(bool Ok, string Message)> ToggleGalponActivoAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de galpón inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        bool activoActual;
        string codigo;
        await using (var cmdQ = new NpgsqlCommand("SELECT activo, codigo FROM galpones_naves WHERE id = @id LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("id", id);
            await using var rQ = await cmdQ.ExecuteReaderAsync();
            if (!await rQ.ReadAsync()) return (false, "Galpón no encontrado.");
            activoActual = rQ.GetBoolean(0);
            codigo = rQ.GetString(1);
        }

        if (activoActual)
        {
            await using var cmdChk = new NpgsqlCommand(@"
                SELECT
                    (SELECT COUNT(*) FROM lotes_produccion WHERE galpon_id = @id AND estado = 'activo'),
                    (SELECT COUNT(*) FROM cerdos_individuales WHERE galpon_id = @id AND activo = TRUE),
                    (SELECT COUNT(*) FROM cerdas_reproductoras WHERE galpon_id = @id AND activa = TRUE);", conn);
            cmdChk.Parameters.AddWithValue("id", id);
            await using var rC = await cmdChk.ExecuteReaderAsync();
            if (await rC.ReadAsync())
            {
                var lotes = rC.GetInt64(0);
                var cerdos = rC.GetInt64(1);
                var cerdas = rC.GetInt64(2);
                if (lotes > 0 || cerdos > 0 || cerdas > 0)
                    return (false, $"No se puede pausar el galpón {codigo}: tiene {lotes} lote(s), {cerdos} cerdo(s) y {cerdas} cerda(s) activos.");
            }
        }

        await using var cmd = new NpgsqlCommand("UPDATE galpones_naves SET activo = NOT activo WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return (true, activoActual ? $"Galpón {codigo} marcado como inactivo." : $"Galpón {codigo} reactivado.");
    }

    public async Task<(bool Ok, string Message)> EliminarGalponAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de galpón inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? codigo = null;
        await using (var cmdCod = new NpgsqlCommand("SELECT codigo FROM galpones_naves WHERE id = @id LIMIT 1;", conn))
        {
            cmdCod.Parameters.AddWithValue("id", id);
            codigo = (await cmdCod.ExecuteScalarAsync())?.ToString();
            if (codigo == null) return (false, "No se encontró el galpón.");
        }

        await using (var cmdChk = new NpgsqlCommand(@"
            SELECT
                (SELECT COUNT(*) FROM lotes_produccion WHERE galpon_id = @id AND estado = 'activo'),
                (SELECT COUNT(*) FROM cerdos_individuales WHERE galpon_id = @id AND activo = TRUE),
                (SELECT COUNT(*) FROM cerdas_reproductoras WHERE galpon_id = @id AND activa = TRUE);", conn))
        {
            cmdChk.Parameters.AddWithValue("id", id);
            await using var rC = await cmdChk.ExecuteReaderAsync();
            if (await rC.ReadAsync())
            {
                var lotes = rC.GetInt64(0);
                var cerdos = rC.GetInt64(1);
                var cerdas = rC.GetInt64(2);
                if (lotes > 0 || cerdos > 0 || cerdas > 0)
                    return (false, $"No se puede eliminar {codigo}: aún tiene {lotes} lote(s), {cerdos} cerdo(s) o {cerdas} cerda(s) activos.");
            }
        }

        // Eliminar jaulas del galpón que no tienen cerdos activos asignados antes de borrar el galpón
        await using (var cmdDelJ = new NpgsqlCommand(@"
            DELETE FROM jaulas_corrales j
            WHERE j.galpon_id = @id
              AND NOT EXISTS (SELECT 1 FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = TRUE);", conn))
        {
            cmdDelJ.Parameters.AddWithValue("id", id);
            await cmdDelJ.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmdDel = new NpgsqlCommand("DELETE FROM galpones_naves WHERE id = @id;", conn);
            cmdDel.Parameters.AddWithValue("id", id);
            await cmdDel.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"Galpón {codigo} eliminado permanentemente.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            await using var cmdSoft = new NpgsqlCommand("UPDATE galpones_naves SET activo = FALSE WHERE id = @id;", conn);
            cmdSoft.Parameters.AddWithValue("id", id);
            await cmdSoft.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"El galpón {codigo} tiene lotes cerrados o historial clínico vinculado; se pasó a inactivo de forma segura.");
        }
    }

    public async Task<(bool Ok, string Message)> ToggleJaulaActivaAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de corral inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        bool activoActual;
        string codigo;
        await using (var cmdQ = new NpgsqlCommand("SELECT activo, codigo FROM jaulas_corrales WHERE id = @id LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("id", id);
            await using var rQ = await cmdQ.ExecuteReaderAsync();
            if (!await rQ.ReadAsync()) return (false, "Corral o jaula no encontrado.");
            activoActual = rQ.GetBoolean(0);
            codigo = rQ.GetString(1);
        }

        if (activoActual)
        {
            await using var cmdOcc = new NpgsqlCommand("SELECT COUNT(*) FROM cerdos_individuales WHERE activo = TRUE AND jaula_corral_id = @id;", conn);
            cmdOcc.Parameters.AddWithValue("id", id);
            var ocupados = Convert.ToInt64(await cmdOcc.ExecuteScalarAsync() ?? 0);
            if (ocupados > 0)
                return (false, $"No se puede desactivar {codigo} porque aloja {ocupados} cerdo(s) activo(s).");
        }

        await using var cmd = new NpgsqlCommand("UPDATE jaulas_corrales SET activo = NOT activo WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return (true, activoActual ? $"Corral {codigo} marcado como inactivo." : $"Corral {codigo} reactivado.");
    }

    public async Task<(bool Ok, string Message)> EliminarJaulaCorralAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de corral inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? codigo = null;
        await using (var cmdQ = new NpgsqlCommand("SELECT codigo FROM jaulas_corrales WHERE id = @id LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("id", id);
            codigo = (await cmdQ.ExecuteScalarAsync())?.ToString();
            if (codigo == null) return (false, "No se encontró el corral o jaula especificado.");
        }

        await using (var cmdOcc = new NpgsqlCommand(
            "SELECT COUNT(*) FROM cerdos_individuales WHERE activo = TRUE AND jaula_corral_id = @id;", conn))
        {
            cmdOcc.Parameters.AddWithValue("id", id);
            var ocupados = Convert.ToInt64(await cmdOcc.ExecuteScalarAsync() ?? 0);
            if (ocupados > 0)
                return (false, $"No se puede eliminar {codigo} porque tiene {ocupados} cerdo(s) activo(s) asignado(s).");
        }

        try
        {
            await using var cmdDel = new NpgsqlCommand("DELETE FROM jaulas_corrales WHERE id = @id;", conn);
            cmdDel.Parameters.AddWithValue("id", id);
            await cmdDel.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"Corral / jaula {codigo} eliminado permanentemente.");
        }
        catch (PostgresException ex) when (ex.SqlState == "23503")
        {
            await using var cmdSoft = new NpgsqlCommand("UPDATE jaulas_corrales SET activo = FALSE WHERE id = @id;", conn);
            cmdSoft.Parameters.AddWithValue("id", id);
            await cmdSoft.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"El corral {codigo} tiene registros vinculados; se desactivó para preservar trazabilidad.");
        }
    }

    public async Task<(bool Ok, string Message)> GenerarJaulasEnLoteAsync(GenerarJaulasLoteInput input)
    {
        if (input.GalponId == Guid.Empty) return (false, "Debes seleccionar un galpón destino.");
        var prefijo = (input.Prefijo ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(prefijo)) return (false, "El prefijo de código es obligatorio (ej: G2-J).");
        if (input.Cantidad < 1 || input.Cantidad > 30)
            return (false, "Puedes generar entre 1 y 30 jaulas/corrales por operación.");
        if (input.LargoMetros <= 0 || input.AnchoMetros <= 0 || input.CapacidadMaxima <= 0)
            return (false, "Las dimensiones y la capacidad máxima deben ser mayores a cero.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId;
        string galponNombre;
        await using (var cmdG = new NpgsqlCommand("SELECT granja_id, nombre FROM galpones_naves WHERE id = @id LIMIT 1;", conn))
        {
            cmdG.Parameters.AddWithValue("id", input.GalponId);
            await using var rG = await cmdG.ExecuteReaderAsync();
            if (!await rG.ReadAsync()) return (false, "Galpón destino no encontrado.");
            granjaId = rG.GetGuid(0);
            galponNombre = rG.GetString(1);
        }

        int baseNum = input.NumeroInicial > 0 ? input.NumeroInicial : 1;
        decimal area = Math.Round(input.LargoMetros * input.AnchoMetros, 2);
        string etapa = string.IsNullOrWhiteSpace(input.EtapaZootecnica) ? "Engorde" : input.EtapaZootecnica.Trim();
        string tipoInst = string.IsNullOrWhiteSpace(input.TipoInstalacion)
            ? $"Corral técnico {input.LargoMetros:0.#}×{input.AnchoMetros:0.#}m"
            : input.TipoInstalacion.Trim();
        string etiquetaUnidad = etapa.Contains("Maternidad", StringComparison.OrdinalIgnoreCase) || etapa.Contains("Gest", StringComparison.OrdinalIgnoreCase)
            ? "Jaula"
            : "Corral";

        await using var tx = await conn.BeginTransactionAsync();
        int creadas = 0;
        for (int i = 0; i < input.Cantidad; i++)
        {
            int num = baseNum + i;
            string codigo = $"{prefijo}{num:00}";
            string nombre = $"{galponNombre} - {etapa} {etiquetaUnidad} {num:00}";
            await using var cmdIns = new NpgsqlCommand(@"
                INSERT INTO jaulas_corrales (
                    granja_id, galpon_id, numero_jaula, codigo, nombre, etapa_zootecnica,
                    largo_fondo_metros, ancho_metros, area_m2,
                    capacidad_lechones, capacidad_adultos, capacidad_maxima,
                    ocupacion_actual, tipo_instalacion, activo
                ) VALUES (
                    @granja, @galpon, @num, @cod, @nom, @etapa,
                    @largo, @ancho, @area,
                    @capL, @capA, @capM,
                    0, @tipo, TRUE
                )
                ON CONFLICT (codigo) DO NOTHING;", conn, tx);
            cmdIns.Parameters.AddWithValue("granja", granjaId);
            cmdIns.Parameters.AddWithValue("galpon", input.GalponId);
            cmdIns.Parameters.AddWithValue("num", num);
            cmdIns.Parameters.AddWithValue("cod", codigo);
            cmdIns.Parameters.AddWithValue("nom", nombre);
            cmdIns.Parameters.AddWithValue("etapa", etapa);
            cmdIns.Parameters.AddWithValue("largo", Math.Round(input.LargoMetros, 2));
            cmdIns.Parameters.AddWithValue("ancho", Math.Round(input.AnchoMetros, 2));
            cmdIns.Parameters.AddWithValue("area", area);
            cmdIns.Parameters.AddWithValue("capL", Math.Max(1, input.CapacidadLechones));
            cmdIns.Parameters.AddWithValue("capA", Math.Max(1, input.CapacidadAdultos));
            cmdIns.Parameters.AddWithValue("capM", input.CapacidadMaxima);
            cmdIns.Parameters.AddWithValue("tipo", tipoInst);
            creadas += await cmdIns.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();

        if (creadas > 0) InvalidarCachesOperativos();
        int omitidas = input.Cantidad - creadas;
        return creadas > 0
            ? (true, omitidas > 0
                ? $"Se generaron {creadas} corrales/jaulas en {galponNombre} ({omitidas} código(s) ya existían y se omitieron)."
                : $"Se generaron {creadas} corrales/jaulas consecutivos en {galponNombre}.")
            : (false, "Todos los códigos en ese rango ya existían. Prueba con otro prefijo o número inicial.");
    }

    public async Task<(bool Ok, string Message)> AjustarNivelSiloAsync(Guid id, decimal nuevoNivelKg, string? estadoSensor = null)
    {
        if (id == Guid.Empty) return (false, "Identificador de silo inválido.");
        if (nuevoNivelKg < 0) return (false, "El nivel del silo no puede ser negativo.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? nombre = null;
        decimal capMax = 0m;
        await using (var cmdQ = new NpgsqlCommand("SELECT nombre, capacidad_maxima_kg FROM silos_depositos WHERE id = @id LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("id", id);
            await using var rQ = await cmdQ.ExecuteReaderAsync();
            if (!await rQ.ReadAsync()) return (false, "Silo no encontrado.");
            nombre = rQ.GetString(0);
            capMax = rQ.GetDecimal(1);
        }

        if (capMax > 0 && nuevoNivelKg > capMax)
            return (false, $"El nivel ingresado ({nuevoNivelKg:N0} kg) supera la capacidad máxima del silo ({capMax:N0} kg).");

        await using var cmdUp = new NpgsqlCommand(@"
            UPDATE silos_depositos
            SET nivel_actual_kg = @niv,
                estado_sensor = COALESCE(@est, estado_sensor),
                ultima_sincronizacion = NOW()
            WHERE id = @id;", conn);
        cmdUp.Parameters.AddWithValue("id", id);
        cmdUp.Parameters.AddWithValue("niv", Math.Round(nuevoNivelKg, 2));
        cmdUp.Parameters.AddWithValue("est", string.IsNullOrWhiteSpace(estadoSensor) ? (object)DBNull.Value : estadoSensor.Trim().ToLowerInvariant());
        await cmdUp.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return (true, $"Nivel de '{nombre}' ajustado a {nuevoNivelKg:N0} kg.");
    }

    public async Task<(bool Ok, string Message)> GuardarSensorTelemetriaAsync(SensorTelemetriaInput input)
    {
        if (input.GalponId == Guid.Empty) return (false, "Debes seleccionar un galpón para el sensor.");
        var codigo = (input.CodigoSensor ?? "").Trim().ToUpperInvariant();
        var variable = (input.TipoVariable ?? "").Trim();
        var unidad = string.IsNullOrWhiteSpace(input.UnidadMedida) ? "°C" : input.UnidadMedida.Trim();
        if (string.IsNullOrWhiteSpace(codigo) || string.IsNullOrWhiteSpace(variable))
            return (false, "El código de sensor y la variable medida son obligatorios.");

        var estado = string.IsNullOrWhiteSpace(input.EstadoOperativo) ? "activo" : input.EstadoOperativo.Trim().ToLowerInvariant();

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE sensores_telemetria
                    SET galpon_id = @galp,
                        codigo_sensor = @cod,
                        tipo_variable = @var,
                        unidad_medida = @uni,
                        valor_minimo_umbral = @vmin,
                        valor_maximo_umbral = @vmax,
                        estado_operativo = @est,
                        ultima_lectura_valor = @ult,
                        ultima_lectura_fecha = CASE WHEN @ult IS NOT NULL THEN NOW() ELSE ultima_lectura_fecha END
                    WHERE id = @id;";
                await using var cmd = new NpgsqlCommand(sqlUp, conn);
                cmd.Parameters.AddWithValue("id", input.Id.Value);
                cmd.Parameters.AddWithValue("galp", input.GalponId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("var", variable);
                cmd.Parameters.AddWithValue("uni", unidad);
                cmd.Parameters.Add(new NpgsqlParameter("vmin", NpgsqlDbType.Numeric) { Value = input.ValorMinimoUmbral.HasValue ? input.ValorMinimoUmbral.Value : DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("vmax", NpgsqlDbType.Numeric) { Value = input.ValorMaximoUmbral.HasValue ? input.ValorMaximoUmbral.Value : DBNull.Value });
                cmd.Parameters.AddWithValue("est", estado);
                cmd.Parameters.Add(new NpgsqlParameter("ult", NpgsqlDbType.Numeric) { Value = input.UltimaLecturaValor.HasValue ? input.UltimaLecturaValor.Value : DBNull.Value });
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Sensor no encontrado.");
                InvalidarCachesOperativos();
                return (true, $"Sensor '{codigo}' actualizado.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO sensores_telemetria (
                        galpon_id, codigo_sensor, tipo_variable, unidad_medida,
                        valor_minimo_umbral, valor_maximo_umbral, estado_operativo,
                        ultima_lectura_valor, ultima_lectura_fecha
                    ) VALUES (
                        @galp, @cod, @var, @uni,
                        @vmin, @vmax, @est,
                        @ult, CASE WHEN @ult IS NOT NULL THEN NOW() ELSE NULL END
                    );";
                await using var cmd = new NpgsqlCommand(sqlIn, conn);
                cmd.Parameters.AddWithValue("galp", input.GalponId);
                cmd.Parameters.AddWithValue("cod", codigo);
                cmd.Parameters.AddWithValue("var", variable);
                cmd.Parameters.AddWithValue("uni", unidad);
                cmd.Parameters.Add(new NpgsqlParameter("vmin", NpgsqlDbType.Numeric) { Value = input.ValorMinimoUmbral.HasValue ? input.ValorMinimoUmbral.Value : DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("vmax", NpgsqlDbType.Numeric) { Value = input.ValorMaximoUmbral.HasValue ? input.ValorMaximoUmbral.Value : DBNull.Value });
                cmd.Parameters.AddWithValue("est", estado);
                cmd.Parameters.Add(new NpgsqlParameter("ult", NpgsqlDbType.Numeric) { Value = input.UltimaLecturaValor.HasValue ? input.UltimaLecturaValor.Value : DBNull.Value });
                await cmd.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Sensor '{codigo}' agregado al galpón.");
            }
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            return (false, $"Ya existe un sensor con el código '{codigo}'.");
        }
    }

    public Task<(bool Ok, string Message)> EliminarSensorTelemetriaAsync(Guid id)
        => DeleteWithFkGuardAsync(
            "DELETE FROM sensores_telemetria WHERE id = @id;",
            "UPDATE sensores_telemetria SET estado_operativo = 'inactivo' WHERE id = @id;",
            id,
            "Sensor eliminado correctamente.",
            "El sensor tiene lecturas históricas registradas; se marcó como inactivo.",
            true);

    // =========================================================================
    // F. NOMBRE DINÁMICO DE GRANJA Y MOTOR DE RUTINAS REPETITIVAS
    // =========================================================================
    public async Task<string> GetNombreGranjaPrincipalAsync()
    {
        return (await _cache.GetOrCreateAsync(CacheKey("nombre_granja"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            try
            {
                await using var conn = CreateConnection();
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand("SELECT nombre FROM granjas ORDER BY id LIMIT 1;", conn);
                var res = (await cmd.ExecuteScalarAsync())?.ToString();
                if (!string.IsNullOrWhiteSpace(res)) return res.Trim();
            }
            catch { /* Resiliente */ }
            return "Granja San José (Principal)";
        })) ?? "Granja San José (Principal)";
    }

    private static bool CoincideFechaRutina(RutinaRecurrenteItem r, DateTime fecha)
    {
        var d = fecha.Date;
        var freq = (r.Frecuencia ?? "diaria").Trim().ToLowerInvariant();
        if (freq == "diaria") return true;
        if (freq == "lunes_sabado") return d.DayOfWeek != DayOfWeek.Sunday;
        if (freq == "dias_semana")
        {
            if (string.IsNullOrWhiteSpace(r.DiasSemanaCsv)) return false;
            int diaIso = d.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)d.DayOfWeek;
            var partes = r.DiasSemanaCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return partes.Any(p => int.TryParse(p, out var v) && v == diaIso);
        }
        if (freq == "cada_n_dias")
        {
            var paso = Math.Clamp(r.IntervaloDias, 1, 365);
            var dif = (d - r.FechaInicio.Date).Days;
            return dif >= 0 && (dif % paso) == 0;
        }
        if (freq == "mensual")
        {
            var objetivo = Math.Min(Math.Clamp(r.DiaMes, 1, 31), DateTime.DaysInMonth(d.Year, d.Month));
            return d.Day == objetivo;
        }
        return false;
    }

    public async Task MaterializarRutinasEnRangoAsync(NpgsqlConnection conn, DateTime desde, DateTime hasta)
    {
        var dMin = desde.Date;
        var dMax = hasta.Date > dMin.AddDays(90) ? dMin.AddDays(90) : hasta.Date;
        if (dMax < dMin) return;

        var cacheKey = CacheKey("mat_rut", dMin.ToString("yyyyMMdd"), dMax.ToString("yyyyMMdd"));
        if (_cache.TryGetValue(cacheKey, out _)) return;

        try
        {
            var rutinas = new List<(RutinaRecurrenteItem Item, Guid GranjaId)>();
            await using (var cmd = new NpgsqlCommand(@"
                SELECT id, granja_id, titulo, COALESCE(descripcion, ''), tipo_actividad, prioridad,
                       frecuencia, COALESCE(dias_semana_csv, ''), intervalo_dias, dia_mes, hora_programada,
                       COALESCE(galpon_nombre, ''), COALESCE(lote_codigo, ''), COALESCE(cerda_caravana, ''),
                       COALESCE(asignado_a_nombre, ''), COALESCE(asignado_a_rol, ''), fecha_inicio, fecha_fin, activa
                FROM rutinas_recurrentes_granja
                WHERE activa = TRUE
                  AND fecha_inicio <= @hasta
                  AND (fecha_fin IS NULL OR fecha_fin >= @desde);", conn))
            {
                cmd.Parameters.AddWithValue("desde", dMin);
                cmd.Parameters.AddWithValue("hasta", dMax);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    rutinas.Add((new RutinaRecurrenteItem
                    {
                        Id = r.GetGuid(0),
                        Titulo = r.GetString(2),
                        Descripcion = r.GetString(3),
                        TipoActividad = r.GetString(4),
                        Prioridad = r.GetString(5),
                        Frecuencia = r.GetString(6),
                        DiasSemanaCsv = r.GetString(7),
                        IntervaloDias = r.GetInt32(8),
                        DiaMes = r.GetInt32(9),
                        HoraProgramada = r.GetString(10),
                        GalponNombre = r.GetString(11),
                        LoteCodigo = r.GetString(12),
                        CerdaCaravana = r.GetString(13),
                        AsignadoANombre = r.GetString(14),
                        AsignadoARol = r.GetString(15),
                        FechaInicio = r.GetDateTime(16),
                        FechaFin = r.IsDBNull(17) ? null : r.GetDateTime(17),
                        Activa = r.GetBoolean(18)
                    }, r.GetGuid(1)));
                }
            }

            int insertadas = 0;
            foreach (var (rut, gId) in rutinas)
            {
                var ini = rut.FechaInicio.Date > dMin ? rut.FechaInicio.Date : dMin;
                var fin = rut.FechaFin.HasValue && rut.FechaFin.Value.Date < dMax ? rut.FechaFin.Value.Date : dMax;
                for (var d = ini; d <= fin; d = d.AddDays(1))
                {
                    if (!CoincideFechaRutina(rut, d)) continue;
                    await using var cmdIns = new NpgsqlCommand(@"
                        INSERT INTO tareas_actividades_granja (
                            granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                            fecha_programada, hora_programada, galpon_nombre, lote_codigo,
                            cerda_caravana, asignado_a_nombre, asignado_a_rol, rutina_id
                        ) VALUES (
                            @granja, @titulo, @desc, @tipo, @prio, 'pendiente',
                            @fecha, @hora, @galpon, @lote,
                            @cerda, @asigNom, @asigRol, @rutinaId
                        )
                        ON CONFLICT (rutina_id, fecha_programada) WHERE rutina_id IS NOT NULL DO NOTHING;", conn);
                    cmdIns.Parameters.AddWithValue("granja", gId);
                    cmdIns.Parameters.AddWithValue("titulo", rut.Titulo);
                    cmdIns.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(rut.Descripcion) ? (object)DBNull.Value : rut.Descripcion);
                    cmdIns.Parameters.AddWithValue("tipo", rut.TipoActividad);
                    cmdIns.Parameters.AddWithValue("prio", rut.Prioridad);
                    cmdIns.Parameters.AddWithValue("fecha", d);
                    cmdIns.Parameters.AddWithValue("hora", rut.HoraProgramada);
                    cmdIns.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(rut.GalponNombre) ? (object)DBNull.Value : rut.GalponNombre);
                    cmdIns.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(rut.LoteCodigo) ? (object)DBNull.Value : rut.LoteCodigo);
                    cmdIns.Parameters.AddWithValue("cerda", string.IsNullOrWhiteSpace(rut.CerdaCaravana) ? (object)DBNull.Value : rut.CerdaCaravana);
                    cmdIns.Parameters.AddWithValue("asigNom", string.IsNullOrWhiteSpace(rut.AsignadoANombre) ? (object)DBNull.Value : rut.AsignadoANombre);
                    cmdIns.Parameters.AddWithValue("asigRol", string.IsNullOrWhiteSpace(rut.AsignadoARol) ? (object)DBNull.Value : rut.AsignadoARol);
                    cmdIns.Parameters.AddWithValue("rutinaId", rut.Id);
                    insertadas += await cmdIns.ExecuteNonQueryAsync();
                }
            }

            if (insertadas > 0) InvalidarCachesOperativos();
            _cache.Set(CacheKey("mat_rut", dMin.ToString("yyyyMMdd"), dMax.ToString("yyyyMMdd")), true, TimeSpan.FromMinutes(2));
        }
        catch { /* Resiliente si la tabla aún no existe en entornos con permisos restringidos */ }
    }

    public async Task<List<RutinaRecurrenteItem>> GetRutinasRecurrentesAsync(NpgsqlConnection? existingConn = null)
    {
        var list = new List<RutinaRecurrenteItem>();
        bool disposeConn = existingConn == null;
        var conn = existingConn ?? CreateConnection();
        try
        {
            if (disposeConn) await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT id, titulo, COALESCE(descripcion, ''), tipo_actividad, prioridad,
                       frecuencia, COALESCE(dias_semana_csv, ''), intervalo_dias, dia_mes, hora_programada,
                       COALESCE(galpon_nombre, ''), COALESCE(lote_codigo, ''), COALESCE(cerda_caravana, ''),
                       COALESCE(asignado_a_nombre, ''), COALESCE(asignado_a_rol, ''),
                       fecha_inicio, fecha_fin, activa
                FROM rutinas_recurrentes_granja
                ORDER BY activa DESC, hora_programada ASC, titulo ASC;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new RutinaRecurrenteItem
                {
                    Id = r.GetGuid(0),
                    Titulo = r.GetString(1),
                    Descripcion = r.GetString(2),
                    TipoActividad = r.GetString(3),
                    Prioridad = r.GetString(4),
                    Frecuencia = r.GetString(5),
                    DiasSemanaCsv = r.GetString(6),
                    IntervaloDias = r.GetInt32(7),
                    DiaMes = r.GetInt32(8),
                    HoraProgramada = r.GetString(9),
                    GalponNombre = r.GetString(10),
                    LoteCodigo = r.GetString(11),
                    CerdaCaravana = r.GetString(12),
                    AsignadoANombre = r.GetString(13),
                    AsignadoARol = r.GetString(14),
                    FechaInicio = r.GetDateTime(15),
                    FechaFin = r.IsDBNull(16) ? null : r.GetDateTime(16),
                    Activa = r.GetBoolean(17)
                });
            }
        }
        catch { /* Resiliente */ }
        finally
        {
            if (disposeConn) await conn.DisposeAsync();
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> GuardarRutinaRecurrenteAsync(RutinaRecurrenteInputModel input)
    {
        if (string.IsNullOrWhiteSpace(input.Titulo))
            return (false, "El título de la labor repetitiva es obligatorio.");

        var freqsValidas = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "diaria", "lunes_sabado", "dias_semana", "cada_n_dias", "mensual" };
        var freq = (input.Frecuencia ?? "diaria").Trim().ToLowerInvariant();
        if (!freqsValidas.Contains(freq)) freq = "diaria";

        var diasIso = (input.DiasSemanaCsv ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : 0)
            .Where(v => v >= 1 && v <= 7)
            .Distinct()
            .OrderBy(v => v)
            .ToList();
        if (freq == "dias_semana" && diasIso.Count == 0)
        {
            int fallbackDia = input.FechaInicio.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)input.FechaInicio.DayOfWeek;
            diasIso.Add(fallbackDia);
        }

        var diasCsv = freq == "dias_semana" ? string.Join(",", diasIso) : null;
        var intervalo = Math.Clamp(input.IntervaloDias, 1, 365);
        var diaMes = Math.Clamp(input.DiaMes > 0 ? input.DiaMes : input.FechaInicio.Day, 1, 31);
        var hora = string.IsNullOrWhiteSpace(input.HoraProgramada) ? "08:00" : input.HoraProgramada.Trim();
        var prio = string.IsNullOrWhiteSpace(input.Prioridad) ? "media" : input.Prioridad.Trim().ToLowerInvariant();
        var tipo = string.IsNullOrWhiteSpace(input.TipoActividad) ? "Manejo" : input.TipoActividad.Trim();

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        try
        {
            await using var cmdG = new NpgsqlCommand("SELECT id FROM granjas ORDER BY id LIMIT 1;", conn);
            var resG = await cmdG.ExecuteScalarAsync();
            if (resG is Guid g) granjaId = g;
        }
        catch { /* Fallback UUID base */ }

        if (input.Id.HasValue && input.Id.Value != Guid.Empty)
        {
            await using var cmdUp = new NpgsqlCommand(@"
                UPDATE rutinas_recurrentes_granja
                SET titulo = @titulo,
                    descripcion = @desc,
                    tipo_actividad = @tipo,
                    prioridad = @prio,
                    frecuencia = @freq,
                    dias_semana_csv = @diasCsv,
                    intervalo_dias = @interv,
                    dia_mes = @diaMes,
                    hora_programada = @hora,
                    galpon_nombre = @galpon,
                    lote_codigo = @lote,
                    cerda_caravana = @cerda,
                    asignado_a_nombre = @asigNom,
                    asignado_a_rol = @asigRol,
                    fecha_inicio = @fIni,
                    fecha_fin = @fFin,
                    activa = @activa
                WHERE id = @id;", conn);
            cmdUp.Parameters.AddWithValue("id", input.Id.Value);
            cmdUp.Parameters.AddWithValue("titulo", input.Titulo.Trim());
            cmdUp.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(input.Descripcion) ? (object)DBNull.Value : input.Descripcion.Trim());
            cmdUp.Parameters.AddWithValue("tipo", tipo);
            cmdUp.Parameters.AddWithValue("prio", prio);
            cmdUp.Parameters.AddWithValue("freq", freq);
            cmdUp.Parameters.AddWithValue("diasCsv", (object?)diasCsv ?? DBNull.Value);
            cmdUp.Parameters.AddWithValue("interv", intervalo);
            cmdUp.Parameters.AddWithValue("diaMes", diaMes);
            cmdUp.Parameters.AddWithValue("hora", hora);
            cmdUp.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(input.GalponNombre) ? (object)DBNull.Value : input.GalponNombre.Trim());
            cmdUp.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(input.LoteCodigo) ? (object)DBNull.Value : input.LoteCodigo.Trim());
            cmdUp.Parameters.AddWithValue("cerda", string.IsNullOrWhiteSpace(input.CerdaCaravana) ? (object)DBNull.Value : input.CerdaCaravana.Trim());
            cmdUp.Parameters.AddWithValue("asigNom", string.IsNullOrWhiteSpace(input.AsignadoANombre) ? (object)DBNull.Value : input.AsignadoANombre.Trim());
            cmdUp.Parameters.AddWithValue("asigRol", string.IsNullOrWhiteSpace(input.AsignadoARol) ? (object)DBNull.Value : input.AsignadoARol.Trim());
            cmdUp.Parameters.AddWithValue("fIni", input.FechaInicio.Date);
            cmdUp.Parameters.Add(new NpgsqlParameter("fFin", NpgsqlDbType.Date) { Value = input.FechaFin.HasValue ? input.FechaFin.Value.Date : DBNull.Value });
            cmdUp.Parameters.AddWithValue("activa", input.Activa);
            var rows = await cmdUp.ExecuteNonQueryAsync();
            if (rows == 0) return (false, "No se encontró la rutina repetitiva a actualizar.");

            // Actualizar las ocurrencias futuras aún pendientes para mantener coherencia en campo
            await using var cmdSyncFut = new NpgsqlCommand(@"
                UPDATE tareas_actividades_granja
                SET titulo = @titulo,
                    descripcion = @desc,
                    tipo_actividad = @tipo,
                    prioridad = @prio,
                    hora_programada = @hora,
                    galpon_nombre = @galpon,
                    lote_codigo = @lote,
                    cerda_caravana = @cerda,
                    asignado_a_nombre = @asigNom,
                    asignado_a_rol = @asigRol
                WHERE rutina_id = @id
                  AND estado = 'pendiente'
                  AND fecha_programada >= CURRENT_DATE;", conn);
            cmdSyncFut.Parameters.AddWithValue("id", input.Id.Value);
            cmdSyncFut.Parameters.AddWithValue("titulo", input.Titulo.Trim());
            cmdSyncFut.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(input.Descripcion) ? (object)DBNull.Value : input.Descripcion.Trim());
            cmdSyncFut.Parameters.AddWithValue("tipo", tipo);
            cmdSyncFut.Parameters.AddWithValue("prio", prio);
            cmdSyncFut.Parameters.AddWithValue("hora", hora);
            cmdSyncFut.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(input.GalponNombre) ? (object)DBNull.Value : input.GalponNombre.Trim());
            cmdSyncFut.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(input.LoteCodigo) ? (object)DBNull.Value : input.LoteCodigo.Trim());
            cmdSyncFut.Parameters.AddWithValue("cerda", string.IsNullOrWhiteSpace(input.CerdaCaravana) ? (object)DBNull.Value : input.CerdaCaravana.Trim());
            cmdSyncFut.Parameters.AddWithValue("asigNom", string.IsNullOrWhiteSpace(input.AsignadoANombre) ? (object)DBNull.Value : input.AsignadoANombre.Trim());
            cmdSyncFut.Parameters.AddWithValue("asigRol", string.IsNullOrWhiteSpace(input.AsignadoARol) ? (object)DBNull.Value : input.AsignadoARol.Trim());
            await cmdSyncFut.ExecuteNonQueryAsync();
        }
        else
        {
            await using var cmdIn = new NpgsqlCommand(@"
                INSERT INTO rutinas_recurrentes_granja (
                    granja_id, titulo, descripcion, tipo_actividad, prioridad,
                    frecuencia, dias_semana_csv, intervalo_dias, dia_mes, hora_programada,
                    galpon_nombre, lote_codigo, cerda_caravana, asignado_a_nombre, asignado_a_rol,
                    fecha_inicio, fecha_fin, activa
                ) VALUES (
                    @granja, @titulo, @desc, @tipo, @prio,
                    @freq, @diasCsv, @interv, @diaMes, @hora,
                    @galpon, @lote, @cerda, @asigNom, @asigRol,
                    @fIni, @fFin, @activa
                );", conn);
            cmdIn.Parameters.AddWithValue("granja", granjaId);
            cmdIn.Parameters.AddWithValue("titulo", input.Titulo.Trim());
            cmdIn.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(input.Descripcion) ? (object)DBNull.Value : input.Descripcion.Trim());
            cmdIn.Parameters.AddWithValue("tipo", tipo);
            cmdIn.Parameters.AddWithValue("prio", prio);
            cmdIn.Parameters.AddWithValue("freq", freq);
            cmdIn.Parameters.AddWithValue("diasCsv", (object?)diasCsv ?? DBNull.Value);
            cmdIn.Parameters.AddWithValue("interv", intervalo);
            cmdIn.Parameters.AddWithValue("diaMes", diaMes);
            cmdIn.Parameters.AddWithValue("hora", hora);
            cmdIn.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(input.GalponNombre) ? (object)DBNull.Value : input.GalponNombre.Trim());
            cmdIn.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(input.LoteCodigo) ? (object)DBNull.Value : input.LoteCodigo.Trim());
            cmdIn.Parameters.AddWithValue("cerda", string.IsNullOrWhiteSpace(input.CerdaCaravana) ? (object)DBNull.Value : input.CerdaCaravana.Trim());
            cmdIn.Parameters.AddWithValue("asigNom", string.IsNullOrWhiteSpace(input.AsignadoANombre) ? (object)DBNull.Value : input.AsignadoANombre.Trim());
            cmdIn.Parameters.AddWithValue("asigRol", string.IsNullOrWhiteSpace(input.AsignadoARol) ? (object)DBNull.Value : input.AsignadoARol.Trim());
            cmdIn.Parameters.AddWithValue("fIni", input.FechaInicio.Date);
            cmdIn.Parameters.Add(new NpgsqlParameter("fFin", NpgsqlDbType.Date) { Value = input.FechaFin.HasValue ? input.FechaFin.Value.Date : DBNull.Value });
            cmdIn.Parameters.AddWithValue("activa", input.Activa);
            await cmdIn.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        if (input.Activa)
        {
            var iniMat = input.FechaInicio.Date < DateTime.Today ? DateTime.Today : input.FechaInicio.Date;
            await MaterializarRutinasEnRangoAsync(conn, iniMat, iniMat.AddDays(45));
        }

        return (true, $"Rutina repetitiva '{input.Titulo.Trim()}' guardada y proyectada en el calendario y App Móvil.");
    }

    public async Task<(bool Ok, string Message)> ToggleRutinaRecurrenteAsync(Guid id, bool activa)
    {
        if (id == Guid.Empty) return (false, "Identificador de rutina inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("UPDATE rutinas_recurrentes_granja SET activa = @act WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("act", activa);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (!ok) return (false, "Rutina repetitiva no encontrada.");

        InvalidarCachesOperativos();
        if (activa)
            await MaterializarRutinasEnRangoAsync(conn, DateTime.Today, DateTime.Today.AddDays(30));

        return (true, activa ? "Rutina reactivada y proyectada nuevamente en agenda." : "Rutina pausada (no generará nuevas repeticiones futuras).");
    }

    public async Task<(bool Ok, string Message)> EliminarRutinaRecurrenteAsync(Guid id, bool eliminarPendientesFuturas = true)
    {
        if (id == Guid.Empty) return (false, "Identificador de rutina inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        if (eliminarPendientesFuturas)
        {
            await using var cmdDelFut = new NpgsqlCommand(@"
                DELETE FROM tareas_actividades_granja
                WHERE rutina_id = @id AND estado = 'pendiente' AND fecha_programada >= CURRENT_DATE;", conn);
            cmdDelFut.Parameters.AddWithValue("id", id);
            await cmdDelFut.ExecuteNonQueryAsync();
        }

        await using var cmdDel = new NpgsqlCommand("DELETE FROM rutinas_recurrentes_granja WHERE id = @id;", conn);
        cmdDel.Parameters.AddWithValue("id", id);
        var ok = await cmdDel.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();

        return ok
            ? (true, "Rutina repetitiva eliminada (se conservó el historial de tareas completadas).")
            : (false, "No se encontró la rutina especificada.");
    }

    // =========================================================================
    // G. INGRESO MASIVO DE CERDOS, LOTE COMPLETO EN JAULA Y ORIGEN NACIMIENTO/COMPRA
    // =========================================================================
    public async Task<List<string>> GetProveedoresNombresActivosAsync()
    {
        var list = new List<string>();
        try
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT nombre_comercial FROM proveedores WHERE activo = TRUE ORDER BY nombre_comercial;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                list.Add(r.GetString(0));
        }
        catch { /* Resiliente */ }
        return list;
    }

    public async Task RegistrarGastoCompraAnimalesAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid granjaId,
        Guid? loteId,
        int cantidad,
        decimal montoTotalUsd,
        string proveedor,
        string? numeroFactura,
        string detalle)
    {
        if (montoTotalUsd <= 0) return;
        Guid ccId = Guid.Parse("f0000000-0000-0000-0000-000000000006");
        await using (var cmdCc = new NpgsqlCommand(
            "SELECT id FROM centros_costo WHERE granja_id = @g ORDER BY (codigo = 'CC-MANT') DESC, codigo LIMIT 1;", conn, tx))
        {
            cmdCc.Parameters.AddWithValue("g", granjaId);
            var resCc = await cmdCc.ExecuteScalarAsync();
            if (resCc is Guid gCc) ccId = gCc;
            else
            {
                await using var cmdCcAny = new NpgsqlCommand("SELECT id FROM centros_costo ORDER BY codigo LIMIT 1;", conn, tx);
                var anyCc = await cmdCcAny.ExecuteScalarAsync();
                if (anyCc is Guid gAny) ccId = gAny;
            }
        }

        var concepto = $"Compra de ganado porcino ({cantidad} cab.)";
        await using (var cmdGasto = new NpgsqlCommand(@"
            INSERT INTO gastos_operativos_transacciones (
                granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable,
                monto_usd, monto_total_usd, concepto_detalle, concepto,
                proveedor_factura, proveedor_beneficiario, numero_factura_soporte
            ) VALUES (
                @granja, @lote, @cc, 'egreso_operativo', CURRENT_DATE,
                @monto, @monto, @detalle, @concepto,
                @prov, @prov, @factura
            );", conn, tx))
        {
            cmdGasto.Parameters.AddWithValue("granja", granjaId);
            cmdGasto.Parameters.AddWithValue("lote", loteId.HasValue && loteId != Guid.Empty ? (object)loteId.Value : DBNull.Value);
            cmdGasto.Parameters.AddWithValue("cc", ccId);
            cmdGasto.Parameters.AddWithValue("monto", Math.Round(montoTotalUsd, 2));
            cmdGasto.Parameters.AddWithValue("detalle", detalle);
            cmdGasto.Parameters.AddWithValue("concepto", concepto);
            cmdGasto.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(proveedor) ? "Proveedor Externo" : proveedor.Trim());
            cmdGasto.Parameters.AddWithValue("factura", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
            await cmdGasto.ExecuteNonQueryAsync();
        }

        if (loteId.HasValue && loteId != Guid.Empty)
        {
            await using var cmdLote = new NpgsqlCommand(@"
                UPDATE lotes_produccion
                SET costo_acumulado_usd = COALESCE(costo_acumulado_usd, 0) + @monto,
                    updated_at = NOW()
                WHERE id = @lote;", conn, tx);
            cmdLote.Parameters.AddWithValue("monto", Math.Round(montoTotalUsd, 2));
            cmdLote.Parameters.AddWithValue("lote", loteId.Value);
            await cmdLote.ExecuteNonQueryAsync();
        }
    }

    public async Task ActualizarOrigenLoteYRegistrarCompraAsync(
        string codigoLote,
        string origenIngreso,
        string? proveedorCompra,
        decimal costoUnitario,
        string monedaCosto,
        string? numeroFactura,
        bool registrarGasto)
    {
        await EnsureBaseEntitiesAsync();
        var esCompra = string.Equals(origenIngreso, "compra_externa", StringComparison.OrdinalIgnoreCase);
        var origenClean = esCompra ? "compra_externa" : "nacimiento_granja";

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid loteId = Guid.Empty;
        Guid granjaId = DefaultGranjaId;
        int cabezas = 0;
        await using (var cmdQ = new NpgsqlCommand(
            "SELECT id, granja_id, cantidad_actual_cabezas FROM lotes_produccion WHERE upper(codigo_lote) = upper(@cod) LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("cod", codigoLote.Trim());
            await using var r = await cmdQ.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return;
            loteId = r.GetGuid(0);
            granjaId = r.GetGuid(1);
            cabezas = r.GetInt32(2);
        }

        decimal unitUsd = esCompra && costoUnitario > 0
            ? (string.Equals(monedaCosto, "USD", StringComparison.OrdinalIgnoreCase)
                ? Math.Round(costoUnitario, 2)
                : Math.Round(costoUnitario / 36.80m, 2))
            : 0m;
        decimal totalUsd = Math.Round(unitUsd * Math.Max(1, cabezas), 2);
        var provClean = esCompra && !string.IsNullOrWhiteSpace(proveedorCompra) ? proveedorCompra.Trim() : null;

        await using (var cmdUp = new NpgsqlCommand(@"
            UPDATE lotes_produccion
            SET origen_ingreso = @origen,
                proveedor_compra = @prov,
                costo_compra_usd = @totalUsd,
                updated_at = NOW()
            WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("id", loteId);
            cmdUp.Parameters.AddWithValue("origen", origenClean);
            cmdUp.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
            cmdUp.Parameters.AddWithValue("totalUsd", totalUsd);
            await cmdUp.ExecuteNonQueryAsync();
        }

        if (esCompra && registrarGasto && totalUsd > 0)
        {
            await RegistrarGastoCompraAnimalesAsync(
                conn, null, granjaId, loteId, cabezas, totalUsd,
                provClean ?? "Proveedor Externo", numeroFactura,
                $"Compra de lote {codigoLote.Trim().ToUpperInvariant()} ({cabezas} cabezas)");
        }

        InvalidarCachesOperativos();
    }

    public async Task<(bool Ok, string Message, int Creados, string RangoCrotales)> RegistrarVariosCerdosEnJaulaAsync(RegistroLoteCerdosJaulaInput input)
    {
        if (input.Cantidad < 1 || input.Cantidad > 200)
            return (false, "La cantidad debe estar entre 1 y 200 cerdos por operación.", 0, "");
        if (input.PesoPromedioKg <= 0)
            return (false, "El peso promedio debe ser mayor a cero.", 0, "");
        if (input.FechaNacimiento > DateTime.Today)
            return (false, "La fecha de nacimiento no puede ser futura.", 0, "");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Resolver jaula y galpón
        Guid? jaulaId = input.JaulaCorralId;
        Guid? galponId = null;
        Guid granjaId = DefaultGranjaId;
        string jaulaCodigo = "";

        string sqlJ = jaulaId.HasValue && jaulaId != Guid.Empty
            ? "SELECT id, galpon_id, granja_id, codigo FROM jaulas_corrales WHERE id = @jid LIMIT 1;"
            : "SELECT id, galpon_id, granja_id, codigo FROM jaulas_corrales WHERE upper(codigo) = upper(@jcod) OR upper(nombre) = upper(@jcod) LIMIT 1;";
        await using (var cmdJ = new NpgsqlCommand(sqlJ, conn))
        {
            if (jaulaId.HasValue && jaulaId != Guid.Empty)
                cmdJ.Parameters.AddWithValue("jid", jaulaId.Value);
            else
                cmdJ.Parameters.AddWithValue("jcod", (input.JaulaCodigo ?? "").Trim());
            await using var rJ = await cmdJ.ExecuteReaderAsync();
            if (!await rJ.ReadAsync())
                return (false, "No se encontró la jaula o corral destino seleccionado.", 0, "");
            jaulaId = rJ.GetGuid(0);
            if (!rJ.IsDBNull(1)) galponId = rJ.GetGuid(1);
            granjaId = rJ.GetGuid(2);
            jaulaCodigo = rJ.GetString(3);
        }

        var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
        var calc = CalcularPlanZootecnico(input.FechaNacimiento, input.PesoPromedioKg, protocolosDb);
        var prefijo = string.IsNullOrWhiteSpace(input.PrefijoCrotal) ? "CR-" : input.PrefijoCrotal.Trim().ToUpperInvariant();
        var esCompra = string.Equals(input.OrigenIngreso, "compra_externa", StringComparison.OrdinalIgnoreCase);
        var origenClean = esCompra ? "compra_externa" : "nacimiento_granja";
        decimal costoUnitUsd = esCompra && input.CostoUnitario > 0
            ? (string.Equals(input.MonedaCosto, "USD", StringComparison.OrdinalIgnoreCase)
                ? Math.Round(input.CostoUnitario, 2)
                : Math.Round(input.CostoUnitario / 36.80m, 2))
            : 0m;
        decimal costoTotalUsd = Math.Round(costoUnitUsd * input.Cantidad, 2);
        var provClean = esCompra && !string.IsNullOrWhiteSpace(input.ProveedorCompra) ? input.ProveedorCompra.Trim() : null;
        var factClean = esCompra && !string.IsNullOrWhiteSpace(input.NumeroFacturaCompra) ? input.NumeroFacturaCompra.Trim() : null;

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 2. Resolver o crear lote asociado si aplica
            Guid? loteId = input.LoteId.HasValue && input.LoteId != Guid.Empty ? input.LoteId : null;
            string? loteCodigo = string.IsNullOrWhiteSpace(input.LoteCodigo) ? null : input.LoteCodigo.Trim().ToUpperInvariant();

            if (!loteId.HasValue && !string.IsNullOrWhiteSpace(loteCodigo))
            {
                await using var cmdL = new NpgsqlCommand("SELECT id FROM lotes_produccion WHERE upper(codigo_lote) = upper(@cod) LIMIT 1;", conn, tx);
                cmdL.Parameters.AddWithValue("cod", loteCodigo);
                var resL = await cmdL.ExecuteScalarAsync();
                if (resL is Guid gL) loteId = gL;
            }

            if (!loteId.HasValue && input.CrearLoteNuevo && galponId.HasValue)
            {
                var (etapaLabel, faseSlug) = NormalizeEtapaLote(calc.EtapaClasificada);
                loteCodigo ??= $"LOT-{DateTime.Today:yyMMdd}-{Random.Shared.Next(100, 999)}";
                Guid newLoteId = Guid.NewGuid();
                Guid? lineaId = null;
                await using (var cmdLg = new NpgsqlCommand(
                    "SELECT id FROM lineas_geneticas WHERE nombre ILIKE @nom ORDER BY nombre LIMIT 1;", conn, tx))
                {
                    cmdLg.Parameters.AddWithValue("nom", string.IsNullOrWhiteSpace(input.LineaGenetica) ? "%" : $"%{input.LineaGenetica.Trim()}%");
                    var rLg = await cmdLg.ExecuteScalarAsync();
                    if (rLg is Guid gLg) lineaId = gLg;
                }

                await using var cmdNewL = new NpgsqlCommand(@"
                    INSERT INTO lotes_produccion (
                        id, granja_id, galpon_id, codigo_lote, etapa_zootecnica, fase_actual,
                        fecha_inicio, fecha_ingreso_fase, fecha_cierre_estimada, fecha_estimada_salida,
                        cantidad_inicial_cabezas, cantidad_inicial, cantidad_actual_cabezas, cantidad_actual,
                        peso_promedio_entrada_kg, peso_promedio_actual_kg,
                        peso_ingreso_total_kg, peso_actual_total_kg,
                        linea_genetica_id, procedencia_camada, presupuesto_asignado_usd,
                        gmd_actual_g_dia, fcr_actual, estado,
                        origen_ingreso, proveedor_compra, costo_compra_usd
                    ) VALUES (
                        @id, @granja, @galpon, @cod, @etapa, @fase,
                        @fIni, @fIni, @fFin, @fFin,
                        @cant, @cant, @cant, @cant,
                        @peso, @peso, ROUND(@cant * @peso, 2), ROUND(@cant * @peso, 2),
                        @linea, @proc, @ppto,
                        750.0, 2.50, 'activo',
                        @origen, @prov, @costoTotal
                    );", conn, tx);
                cmdNewL.Parameters.AddWithValue("id", newLoteId);
                cmdNewL.Parameters.AddWithValue("granja", granjaId);
                cmdNewL.Parameters.AddWithValue("galpon", galponId.Value);
                cmdNewL.Parameters.AddWithValue("cod", loteCodigo);
                cmdNewL.Parameters.AddWithValue("etapa", etapaLabel);
                cmdNewL.Parameters.AddWithValue("fase", faseSlug);
                cmdNewL.Parameters.AddWithValue("fIni", input.FechaNacimiento.Date);
                cmdNewL.Parameters.AddWithValue("fFin", input.FechaNacimiento.Date.AddDays(116));
                cmdNewL.Parameters.AddWithValue("cant", input.Cantidad);
                cmdNewL.Parameters.AddWithValue("peso", input.PesoPromedioKg);
                cmdNewL.Parameters.AddWithValue("linea", lineaId.HasValue ? (object)lineaId.Value : DBNull.Value);
                cmdNewL.Parameters.AddWithValue("proc", esCompra ? $"Compra externa ({provClean ?? "Proveedor"})" : "Nacimiento en granja");
                cmdNewL.Parameters.AddWithValue("ppto", Math.Round(input.Cantidad * 108.30m, 2));
                cmdNewL.Parameters.AddWithValue("origen", origenClean);
                cmdNewL.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
                cmdNewL.Parameters.AddWithValue("costoTotal", costoTotalUsd);
                await cmdNewL.ExecuteNonQueryAsync();
                loteId = newLoteId;
            }

            // 3. Cargar crotales existentes con ese prefijo para evitar colisiones
            var existentes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var cmdEx = new NpgsqlCommand("SELECT upper(crotal) FROM cerdos_individuales WHERE upper(crotal) LIKE @pat;", conn, tx))
            {
                cmdEx.Parameters.AddWithValue("pat", $"{prefijo}%");
                await using var rEx = await cmdEx.ExecuteReaderAsync();
                while (await rEx.ReadAsync())
                    existentes.Add(rEx.GetString(0));
            }

            int seq = Math.Max(1, input.NumeroInicial);
            var generados = new List<string>(input.Cantidad);
            var sexoMode = (input.Sexo ?? "Mixto").Trim();
            var lineaNom = string.IsNullOrWhiteSpace(input.LineaGenetica) ? "Topigs Norsvin 70" : input.LineaGenetica.Trim();
            var obsClean = string.IsNullOrWhiteSpace(input.Observaciones)
                ? (esCompra ? $"Ingreso por compra externa ({provClean ?? "Proveedor"})" : "Nacimiento registrado en granja")
                : input.Observaciones.Trim();

            for (int i = 0; i < input.Cantidad; i++)
            {
                string crotalCand;
                do
                {
                    crotalCand = $"{prefijo}{seq:000}";
                    seq++;
                } while (existentes.Contains(crotalCand));

                existentes.Add(crotalCand);
                generados.Add(crotalCand);

                string sexoEf = string.Equals(sexoMode, "Mixto", StringComparison.OrdinalIgnoreCase)
                    ? (i % 2 == 0 ? "Hembra" : "Macho")
                    : sexoMode;

                await using var cmdIns = new NpgsqlCommand(@"
                    INSERT INTO cerdos_individuales (
                        granja_id, crotal, rfid, sexo, fecha_nacimiento, peso_actual_kg, etapa_actual,
                        jaula_corral_id, galpon_id, lote_id, linea_genetica, estatus_sanitario, observaciones,
                        origen_ingreso, proveedor_compra, costo_compra_usd, numero_factura_compra,
                        activo, created_at, updated_at
                    ) VALUES (
                        @granja, @crotal, @rfid, @sexo, @fNac, @peso, @etapa,
                        @jaula, @galpon, @lote, @linea, 'Saludable', @obs,
                        @origen, @prov, @costoUnit, @fact,
                        TRUE, NOW(), NOW()
                    );", conn, tx);
                cmdIns.Parameters.AddWithValue("granja", granjaId);
                cmdIns.Parameters.AddWithValue("crotal", crotalCand);
                cmdIns.Parameters.AddWithValue("rfid", $"RFID-{crotalCand}");
                cmdIns.Parameters.AddWithValue("sexo", sexoEf);
                cmdIns.Parameters.AddWithValue("fNac", input.FechaNacimiento.Date);
                cmdIns.Parameters.AddWithValue("peso", input.PesoPromedioKg);
                cmdIns.Parameters.AddWithValue("etapa", calc.EtapaClasificada);
                cmdIns.Parameters.AddWithValue("jaula", jaulaId.Value);
                cmdIns.Parameters.AddWithValue("galpon", galponId.HasValue ? (object)galponId.Value : DBNull.Value);
                cmdIns.Parameters.AddWithValue("lote", loteId.HasValue ? (object)loteId.Value : DBNull.Value);
                cmdIns.Parameters.AddWithValue("linea", lineaNom);
                cmdIns.Parameters.AddWithValue("obs", obsClean);
                cmdIns.Parameters.AddWithValue("origen", origenClean);
                cmdIns.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("costoUnit", costoUnitUsd);
                cmdIns.Parameters.AddWithValue("fact", (object?)factClean ?? DBNull.Value);
                await cmdIns.ExecuteNonQueryAsync();
            }

            if (esCompra && input.RegistrarGastoFinanzas && costoTotalUsd > 0)
            {
                await RegistrarGastoCompraAnimalesAsync(
                    conn, tx, granjaId, loteId, input.Cantidad, costoTotalUsd,
                    provClean ?? "Proveedor Externo", factClean,
                    $"Compra de {input.Cantidad} cerdos ({generados.First()} a {generados.Last()}) en jaula {jaulaCodigo}");
            }

            await using (var cmdOcup = new NpgsqlCommand(@"
                UPDATE jaulas_corrales j
                SET ocupacion_actual = (
                    SELECT COUNT(*) FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = TRUE
                );", conn, tx))
            {
                await cmdOcup.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var rango = generados.Count == 1 ? generados[0] : $"{generados.First()} → {generados.Last()}";
            var origenTxt = esCompra ? $" (Compra externa: ${costoTotalUsd:N2} USD)" : " (Nacimiento en granja)";
            return (true, $"{generados.Count} cerdos registrados en {jaulaCodigo} [{rango}]{origenTxt}.", generados.Count, rango);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error en registro masivo de cerdos en jaula {Jaula}", jaulaCodigo);
            return (false, "No se pudo completar el ingreso masivo de cerdos en la jaula.", 0, "");
        }
    }

    public async Task<(bool Ok, string Message)> MeterLoteCompletoEnJaulaAsync(
        Guid? loteId,
        string? loteCodigo,
        Guid? jaulaId,
        string? jaulaCodigo,
        string? prefijoCrotal,
        string sexo,
        string origenIngreso,
        string? proveedorCompra,
        decimal costoUnitario,
        string monedaCosto,
        string? numeroFactura,
        bool registrarGasto)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Buscar lote
        Guid resolvedLoteId;
        string resolvedCodigo;
        int cabezas;
        decimal pesoProm;
        DateTime fechaIni;
        string lineaNom = "Topigs Norsvin 70";

        string sqlL = loteId.HasValue && loteId != Guid.Empty
            ? @"SELECT l.id, l.codigo_lote, l.cantidad_actual_cabezas, COALESCE(l.peso_promedio_actual_kg, 15.0),
                       l.fecha_inicio, COALESCE(lg.nombre, 'Topigs Norsvin 70')
                FROM lotes_produccion l
                LEFT JOIN lineas_geneticas lg ON lg.id = l.linea_genetica_id
                WHERE l.id = @lid LIMIT 1;"
            : @"SELECT l.id, l.codigo_lote, l.cantidad_actual_cabezas, COALESCE(l.peso_promedio_actual_kg, 15.0),
                       l.fecha_inicio, COALESCE(lg.nombre, 'Topigs Norsvin 70')
                FROM lotes_produccion l
                LEFT JOIN lineas_geneticas lg ON lg.id = l.linea_genetica_id
                WHERE upper(l.codigo_lote) = upper(@lcod) LIMIT 1;";
        await using (var cmdL = new NpgsqlCommand(sqlL, conn))
        {
            if (loteId.HasValue && loteId != Guid.Empty) cmdL.Parameters.AddWithValue("lid", loteId.Value);
            else cmdL.Parameters.AddWithValue("lcod", (loteCodigo ?? "").Trim());
            await using var rL = await cmdL.ExecuteReaderAsync();
            if (!await rL.ReadAsync())
                return (false, "No se encontró el lote especificado para asignar a jaula.");
            resolvedLoteId = rL.GetGuid(0);
            resolvedCodigo = rL.GetString(1);
            cabezas = Math.Max(1, rL.GetInt32(2));
            pesoProm = Math.Max(1m, rL.GetDecimal(3));
            fechaIni = rL.GetDateTime(4);
            lineaNom = rL.GetString(5);
        }

        // 2. Buscar jaula destino
        Guid resolvedJaulaId;
        Guid? resolvedGalponId = null;
        string resolvedJaulaCod;
        string sqlJ = jaulaId.HasValue && jaulaId != Guid.Empty
            ? "SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE id = @jid LIMIT 1;"
            : "SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE upper(codigo) = upper(@jcod) OR upper(nombre) = upper(@jcod) LIMIT 1;";
        await using (var cmdJ = new NpgsqlCommand(sqlJ, conn))
        {
            if (jaulaId.HasValue && jaulaId != Guid.Empty) cmdJ.Parameters.AddWithValue("jid", jaulaId.Value);
            else cmdJ.Parameters.AddWithValue("jcod", (jaulaCodigo ?? "").Trim());
            await using var rJ = await cmdJ.ExecuteReaderAsync();
            if (!await rJ.ReadAsync())
                return (false, "No se encontró la jaula/corral destino.");
            resolvedJaulaId = rJ.GetGuid(0);
            if (!rJ.IsDBNull(1)) resolvedGalponId = rJ.GetGuid(1);
            resolvedJaulaCod = rJ.GetString(2);
        }

        // 3. Verificar si ya existen cerdos individuales del lote para trasladarlos vs poblarlos
        long existentes = 0;
        await using (var cmdCount = new NpgsqlCommand(
            "SELECT COUNT(*) FROM cerdos_individuales WHERE lote_id = @lid AND activo = TRUE;", conn))
        {
            cmdCount.Parameters.AddWithValue("lid", resolvedLoteId);
            existentes = Convert.ToInt64(await cmdCount.ExecuteScalarAsync() ?? 0);
        }

        if (existentes > 0)
        {
            await using (var cmdMove = new NpgsqlCommand(@"
                UPDATE cerdos_individuales
                SET jaula_corral_id = @jid,
                    galpon_id = COALESCE(@gid, galpon_id),
                    updated_at = NOW()
                WHERE lote_id = @lid AND activo = TRUE;", conn))
            {
                cmdMove.Parameters.AddWithValue("jid", resolvedJaulaId);
                cmdMove.Parameters.AddWithValue("gid", resolvedGalponId.HasValue ? (object)resolvedGalponId.Value : DBNull.Value);
                cmdMove.Parameters.AddWithValue("lid", resolvedLoteId);
                await cmdMove.ExecuteNonQueryAsync();
            }

            if (resolvedGalponId.HasValue)
            {
                await using var cmdUpLoteG = new NpgsqlCommand(
                    "UPDATE lotes_produccion SET galpon_id = @gid, updated_at = NOW() WHERE id = @lid;", conn);
                cmdUpLoteG.Parameters.AddWithValue("gid", resolvedGalponId.Value);
                cmdUpLoteG.Parameters.AddWithValue("lid", resolvedLoteId);
                await cmdUpLoteG.ExecuteNonQueryAsync();
            }

            await using (var cmdOcup = new NpgsqlCommand(@"
                UPDATE jaulas_corrales j
                SET ocupacion_actual = (
                    SELECT COUNT(*) FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = TRUE
                );", conn))
            {
                await cmdOcup.ExecuteNonQueryAsync();
            }

            InvalidarCachesOperativos();
            return (true, $"Lote {resolvedCodigo} ({existentes} cerdos) trasladado por completo a jaula {resolvedJaulaCod}.");
        }

        // Si el lote aún no tenía cerdos individuales, generar sus N cabezas dentro de esa jaula
        var cantCrear = Math.Clamp(cabezas, 1, 200);
        var pref = string.IsNullOrWhiteSpace(prefijoCrotal) ? $"{resolvedCodigo}-" : prefijoCrotal.Trim().ToUpperInvariant();
        var (ok, msg, _, _) = await RegistrarVariosCerdosEnJaulaAsync(new RegistroLoteCerdosJaulaInput
        {
            JaulaCorralId = resolvedJaulaId,
            LoteId = resolvedLoteId,
            LoteCodigo = resolvedCodigo,
            CrearLoteNuevo = false,
            Cantidad = cantCrear,
            PrefijoCrotal = pref,
            NumeroInicial = 1,
            Sexo = string.IsNullOrWhiteSpace(sexo) ? "Mixto" : sexo,
            FechaNacimiento = fechaIni,
            PesoPromedioKg = pesoProm,
            LineaGenetica = lineaNom,
            OrigenIngreso = string.IsNullOrWhiteSpace(origenIngreso) ? "nacimiento_granja" : origenIngreso,
            ProveedorCompra = proveedorCompra,
            CostoUnitario = costoUnitario,
            MonedaCosto = monedaCosto,
            NumeroFacturaCompra = numeroFactura,
            RegistrarGastoFinanzas = registrarGasto,
            Observaciones = $"Poblado completo de lote {resolvedCodigo} en jaula {resolvedJaulaCod}"
        });

        if (ok && resolvedGalponId.HasValue)
        {
            await using var cmdUpLoteG = new NpgsqlCommand(
                "UPDATE lotes_produccion SET galpon_id = @gid, updated_at = NOW() WHERE id = @lid;", conn);
            cmdUpLoteG.Parameters.AddWithValue("gid", resolvedGalponId.Value);
            cmdUpLoteG.Parameters.AddWithValue("lid", resolvedLoteId);
            await cmdUpLoteG.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
        }

        return (ok, msg);
    }

    // =========================================================================
    // H. PLANTILLAS Y APLICACIÓN DE GASTOS FIJOS / ESTÁTICOS VS VARIABLES
    // =========================================================================
    public async Task<List<GastoFijoPlantillaItem>> GetPlantillasGastosFijosAsync(NpgsqlConnection? existingConn = null)
    {
        var list = new List<GastoFijoPlantillaItem>();
        bool dispose = existingConn == null;
        var conn = existingConn ?? CreateConnection();
        try
        {
            if (dispose) await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT gf.id, gf.centro_costo_id, cc.codigo, cc.nombre,
                       gf.lote_id, COALESCE(l.codigo_lote, 'Granja General'),
                       gf.nombre, gf.categoria_contable, gf.tipo_movimiento,
                       gf.frecuencia, gf.dia_pago, gf.monto_base_usd,
                       gf.moneda_original, gf.monto_original,
                       COALESCE(gf.proveedor, ''), COALESCE(gf.observaciones, ''),
                       gf.activo, COALESCE(gf.ultimo_mes_aplicado, '')
                FROM gastos_fijos_plantillas gf
                JOIN centros_costo cc ON cc.id = gf.centro_costo_id
                LEFT JOIN lotes_produccion l ON l.id = gf.lote_id
                ORDER BY gf.activo DESC, gf.dia_pago ASC, gf.nombre ASC;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new GastoFijoPlantillaItem
                {
                    Id = r.GetGuid(0),
                    CentroCostoId = r.GetGuid(1),
                    CentroCostoCodigo = r.GetString(2),
                    CentroCostoNombre = r.GetString(3),
                    LoteId = r.IsDBNull(4) ? null : r.GetGuid(4),
                    LoteCodigo = r.GetString(5),
                    Nombre = r.GetString(6),
                    CategoriaContable = r.GetString(7),
                    TipoMovimiento = r.GetString(8),
                    Frecuencia = r.GetString(9),
                    DiaPago = r.GetInt32(10),
                    MontoBaseUsd = r.GetDecimal(11),
                    MonedaOriginal = r.GetString(12),
                    MontoOriginal = r.GetDecimal(13),
                    Proveedor = r.GetString(14),
                    Observaciones = r.GetString(15),
                    Activo = r.GetBoolean(16),
                    UltimoMesAplicado = r.GetString(17)
                });
            }
        }
        catch { /* Resiliente */ }
        finally
        {
            if (dispose) await conn.DisposeAsync();
        }
        return list;
    }

    public async Task<(bool Ok, string Message)> GuardarPlantillaGastoFijoAsync(GastoFijoPlantillaInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Nombre))
            return (false, "El nombre del gasto fijo o estático es obligatorio.");
        if (input.CentroCostoId == Guid.Empty)
            return (false, "Debes seleccionar un centro de costo.");
        if (input.MontoOriginal <= 0)
            return (false, "El monto del gasto fijo debe ser mayor a cero.");

        await EnsureBaseEntitiesAsync();
        var monClean = string.Equals(input.MonedaOriginal, "USD", StringComparison.OrdinalIgnoreCase) ? "USD" : "NIO";
        var montoUsd = monClean == "USD"
            ? Math.Round(input.MontoOriginal, 2)
            : Math.Round(input.MontoOriginal / 36.80m, 2);
        var freqClean = (input.Frecuencia ?? "mensual").Trim().ToLowerInvariant();
        if (!new[] { "semanal", "quincenal", "mensual", "bimestral", "anual" }.Contains(freqClean))
            freqClean = "mensual";
        var dia = Math.Clamp(input.DiaPago, 1, 31);
        var loteEf = input.LoteId.HasValue && input.LoteId.Value != Guid.Empty ? input.LoteId : null;

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        Guid granjaId = DefaultGranjaId;
        await using (var cmdG = new NpgsqlCommand("SELECT id FROM granjas ORDER BY id LIMIT 1;", conn))
        {
            var rG = await cmdG.ExecuteScalarAsync();
            if (rG is Guid gId) granjaId = gId;
        }

        if (input.Id.HasValue && input.Id.Value != Guid.Empty)
        {
            await using var cmdUp = new NpgsqlCommand(@"
                UPDATE gastos_fijos_plantillas
                SET centro_costo_id = @cc,
                    lote_id = @lote,
                    nombre = @nom,
                    categoria_contable = @cat,
                    tipo_movimiento = @tipo,
                    frecuencia = @freq,
                    dia_pago = @dia,
                    monto_base_usd = @usd,
                    moneda_original = @mon,
                    monto_original = @orig,
                    proveedor = @prov,
                    observaciones = @obs,
                    activo = @act
                WHERE id = @id;", conn);
            cmdUp.Parameters.AddWithValue("id", input.Id.Value);
            cmdUp.Parameters.AddWithValue("cc", input.CentroCostoId);
            cmdUp.Parameters.AddWithValue("lote", loteEf.HasValue ? (object)loteEf.Value : DBNull.Value);
            cmdUp.Parameters.AddWithValue("nom", input.Nombre.Trim());
            cmdUp.Parameters.AddWithValue("cat", string.IsNullOrWhiteSpace(input.CategoriaContable) ? "Servicios Básicos" : input.CategoriaContable.Trim());
            cmdUp.Parameters.AddWithValue("tipo", string.IsNullOrWhiteSpace(input.TipoMovimiento) ? "servicio_basico" : input.TipoMovimiento.Trim());
            cmdUp.Parameters.AddWithValue("freq", freqClean);
            cmdUp.Parameters.AddWithValue("dia", dia);
            cmdUp.Parameters.AddWithValue("usd", montoUsd);
            cmdUp.Parameters.AddWithValue("mon", monClean);
            cmdUp.Parameters.AddWithValue("orig", Math.Round(input.MontoOriginal, 2));
            cmdUp.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(input.Proveedor) ? (object)DBNull.Value : input.Proveedor.Trim());
            cmdUp.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
            cmdUp.Parameters.AddWithValue("act", input.Activo);
            var rows = await cmdUp.ExecuteNonQueryAsync();
            if (rows == 0) return (false, "Plantilla de gasto fijo no encontrada.");
        }
        else
        {
            await using var cmdIn = new NpgsqlCommand(@"
                INSERT INTO gastos_fijos_plantillas (
                    granja_id, centro_costo_id, lote_id, nombre, categoria_contable, tipo_movimiento,
                    frecuencia, dia_pago, monto_base_usd, moneda_original, monto_original,
                    proveedor, observaciones, activo
                ) VALUES (
                    @granja, @cc, @lote, @nom, @cat, @tipo,
                    @freq, @dia, @usd, @mon, @orig,
                    @prov, @obs, @act
                );", conn);
            cmdIn.Parameters.AddWithValue("granja", granjaId);
            cmdIn.Parameters.AddWithValue("cc", input.CentroCostoId);
            cmdIn.Parameters.AddWithValue("lote", loteEf.HasValue ? (object)loteEf.Value : DBNull.Value);
            cmdIn.Parameters.AddWithValue("nom", input.Nombre.Trim());
            cmdIn.Parameters.AddWithValue("cat", string.IsNullOrWhiteSpace(input.CategoriaContable) ? "Servicios Básicos" : input.CategoriaContable.Trim());
            cmdIn.Parameters.AddWithValue("tipo", string.IsNullOrWhiteSpace(input.TipoMovimiento) ? "servicio_basico" : input.TipoMovimiento.Trim());
            cmdIn.Parameters.AddWithValue("freq", freqClean);
            cmdIn.Parameters.AddWithValue("dia", dia);
            cmdIn.Parameters.AddWithValue("usd", montoUsd);
            cmdIn.Parameters.AddWithValue("mon", monClean);
            cmdIn.Parameters.AddWithValue("orig", Math.Round(input.MontoOriginal, 2));
            cmdIn.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(input.Proveedor) ? (object)DBNull.Value : input.Proveedor.Trim());
            cmdIn.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
            cmdIn.Parameters.AddWithValue("act", input.Activo);
            await cmdIn.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return (true, $"Plantilla de gasto fijo '{input.Nombre.Trim()}' guardada ({monClean} {input.MontoOriginal:N2} = ${montoUsd:N2} USD).");
    }

    public async Task<(bool Ok, string Message)> TogglePlantillaGastoFijoAsync(Guid id, bool activo)
    {
        if (id == Guid.Empty) return (false, "Identificador inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE gastos_fijos_plantillas SET activo = @act WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("act", activo);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok
            ? (true, activo ? "Gasto fijo estático reactivado." : "Gasto fijo estático pausado.")
            : (false, "No se encontró el gasto fijo.");
    }

    public async Task<(bool Ok, string Message)> EliminarPlantillaGastoFijoAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM gastos_fijos_plantillas WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok
            ? (true, "Plantilla de gasto fijo eliminada (se conservó el historial ya asentado en el Libro Diario).")
            : (false, "No se encontró el gasto fijo.");
    }

    public async Task<(bool Ok, string Message)> AplicarPlantillaGastoFijoAsync(Guid plantillaId, DateTime fecha)
    {
        if (plantillaId == Guid.Empty) return (false, "Identificador inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid ccId;
        Guid? loteId;
        string nombre;
        string categoria;
        string tipoMov;
        decimal montoUsd;
        string proveedor;

        await using (var cmd = new NpgsqlCommand(@"
            SELECT centro_costo_id, lote_id, nombre, categoria_contable, tipo_movimiento, monto_base_usd, COALESCE(proveedor, 'Granja Principal')
            FROM gastos_fijos_plantillas
            WHERE id = @id LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("id", plantillaId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, "Plantilla de gasto fijo no encontrada.");
            ccId = r.GetGuid(0);
            loteId = r.IsDBNull(1) ? null : r.GetGuid(1);
            nombre = r.GetString(2);
            categoria = r.GetString(3);
            tipoMov = r.GetString(4);
            montoUsd = r.GetDecimal(5);
            proveedor = r.GetString(6);
        }

        var ok = await RegistrarGastoOperativoAsync(
            loteId, ccId, tipoMov, montoUsd,
            $"[Fijo {fecha:yyyy-MM}] {nombre}", proveedor, fecha,
            naturalezaGasto: "fijo", categoriaContable: categoria, esPlanificado: true,
            numeroFactura: null, plantillaFijaId: plantillaId);
        if (!ok) return (false, "No se pudo asentar el gasto fijo.");

        await using (var cmdUp = new NpgsqlCommand(
            "UPDATE gastos_fijos_plantillas SET ultimo_mes_aplicado = @mes WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("mes", fecha.ToString("yyyy-MM"));
            cmdUp.Parameters.AddWithValue("id", plantillaId);
            await cmdUp.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return (true, $"Gasto fijo '{nombre}' (${montoUsd:N2} USD) asentado en Contabilidad.");
    }

    public async Task<(bool Ok, string Message)> AplicarTodosGastosFijosDelMesAsync(DateTime fecha)
    {
        await EnsureBaseEntitiesAsync();
        var mesKey = fecha.ToString("yyyy-MM");
        var pendientes = new List<Guid>();

        await using (var conn = CreateConnection())
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT id FROM gastos_fijos_plantillas
                WHERE activo = TRUE AND COALESCE(ultimo_mes_aplicado, '') <> @mes
                ORDER BY dia_pago, nombre;", conn);
            cmd.Parameters.AddWithValue("mes", mesKey);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) pendientes.Add(r.GetGuid(0));
        }

        if (pendientes.Count == 0)
            return (true, $"Todos los gastos fijos estáticos activos ya fueron asentados para el mes {mesKey}.");

        int aplicados = 0;
        foreach (var id in pendientes)
        {
            var res = await AplicarPlantillaGastoFijoAsync(id, fecha);
            if (res.Ok) aplicados++;
        }

        return (true, $"Se asentaron {aplicados} gasto(s) fijo(s) estático(s) correspondientes a {mesKey}.");
    }
}

// =========================================================================
// MODELOS Y DTOs PARA CATÁLOGOS MAESTROS, REPRODUCCIÓN Y USUARIOS CRUD
// =========================================================================
public class CatalogosMaestrosViewModel
{
    public bool EsAdmin { get; set; }
    public List<LaborCatalogoCrudItem> Labores { get; set; } = new();
    public List<HorarioCatalogoCrudItem> Horarios { get; set; } = new();
    public List<ClinicoCatalogoCrudItem> Clinicos { get; set; } = new();
    public List<ProtocoloSanitarioCrudItem> Protocolos { get; set; } = new();
    public List<SiloCrudItem> Silos { get; set; } = new();
    public List<CategoriaInsumoCrudItem> CategoriasInsumo { get; set; } = new();
    public List<CentroCostoCrudItem> CentrosCosto { get; set; } = new();
    public List<LineaGeneticaCrudItem> LineasGeneticas { get; set; } = new();
    public GranjaConfigCrudItem? Granja { get; set; }
    public List<(string Codigo, string Nombre)> GalponesOpciones { get; set; } = new();
}

public class LaborCatalogoCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string TipoRegistro { get; set; } = "LABOR_CAMPO";
    public string Categoria { get; set; } = "";
    public string EtapaSugerida { get; set; } = "";
    public string GalponSugerido { get; set; } = "";
    public string DuracionSugerida { get; set; } = "";
    public decimal TarifaReferenciaNio { get; set; }
    public string CentroCostoCodigo { get; set; } = "";
    public string RolSugerido { get; set; } = "Operario";
    public bool RequiereInsumo { get; set; }
    public bool Activo { get; set; } = true;
    public int Orden { get; set; } = 100;
}

public class HorarioCatalogoCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string TipoHorario { get; set; } = "TURNO_JORNADA";
    public string HoraInicio { get; set; } = "07:00";
    public string HoraFin { get; set; } = "";
    public string CategoriaActividad { get; set; } = "";
    public string EtapaAplicable { get; set; } = "";
    public string RolResponsable { get; set; } = "Operario";
    public string PrioridadDefault { get; set; } = "Media";
    public string Descripcion { get; set; } = "";
    public bool Activo { get; set; } = true;
    public int Orden { get; set; } = 100;
}

public class ClinicoCatalogoCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string TipoCatalogo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Subcategoria { get; set; } = "";
    public int DiasRetiroReferencia { get; set; }
    public bool Activo { get; set; } = true;
    public int Orden { get; set; } = 100;
}

public class ProtocoloSanitarioCrudItem
{
    public Guid Id { get; set; }
    public string CodigoPlan { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string EtapaAplicacion { get; set; } = "";
    public int DiaVidaAplicacion { get; set; }
    public string TipoBiologico { get; set; } = "";
    public string DosisRecomendada { get; set; } = "";
    public string ViaAdministracion { get; set; } = "";
}

public class SiloCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal CapacidadMaximaKg { get; set; }
    public decimal NivelActualKg { get; set; }
    public string TipoInsumoPrincipal { get; set; } = "";
    public string SistemaDispensador { get; set; } = "";
    public string EstadoSensor { get; set; } = "online";
    public decimal Porcentaje => CapacidadMaximaKg > 0 ? Math.Round((NivelActualKg / CapacidadMaximaKg) * 100m, 1) : 0m;
}

public class CategoriaInsumoCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Descripcion { get; set; } = "";
}

public class CentroCostoCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal PorcentajePesoPresupuestal { get; set; }
}

public class LineaGeneticaCrudItem
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = "";
    public string CasaGenetica { get; set; } = "";
    public int PotencialGmdGDia { get; set; }
    public decimal FcrTeoricoObjetivo { get; set; }
    public decimal ProlificidadObjetivoNacVivos { get; set; }
    public string Descripcion { get; set; } = "";
}

public class GranjaConfigCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Ubicacion { get; set; } = "";
    public decimal SuperficieHectareas { get; set; }
    public int CapacidadTotalCabezas { get; set; }
    public string EstatusSanitarioNacional { get; set; } = "";
}

public class LaborCatalogoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string TipoRegistro { get; set; } = "LABOR_CAMPO";
    public string Categoria { get; set; } = "Manejo";
    public string? EtapaSugerida { get; set; }
    public string? GalponSugerido { get; set; }
    public string? DuracionSugerida { get; set; }
    public decimal TarifaReferenciaNio { get; set; }
    public string? CentroCostoCodigo { get; set; }
    public string? RolSugerido { get; set; }
    public bool RequiereInsumo { get; set; }
    public int Orden { get; set; } = 100;
}

public class HorarioCatalogoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string TipoHorario { get; set; } = "TURNO_JORNADA";
    public string HoraInicio { get; set; } = "07:00";
    public string? HoraFin { get; set; }
    public string? CategoriaActividad { get; set; }
    public string? EtapaAplicable { get; set; }
    public string? RolResponsable { get; set; }
    public string PrioridadDefault { get; set; } = "Media";
    public string? Descripcion { get; set; }
    public int Orden { get; set; } = 100;
}

public class ClinicoCatalogoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string TipoCatalogo { get; set; } = "DIAGNOSTICO_CLINICO";
    public string Nombre { get; set; } = "";
    public string? Subcategoria { get; set; }
    public int DiasRetiroReferencia { get; set; }
    public int Orden { get; set; } = 100;
}

public class ProtocoloSanitarioInput
{
    public Guid? Id { get; set; }
    public string CodigoPlan { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string EtapaAplicacion { get; set; } = "Precebo";
    public int DiaVidaAplicacion { get; set; } = 21;
    public string TipoBiologico { get; set; } = "";
    public string DosisRecomendada { get; set; } = "2.0 ml";
    public string ViaAdministracion { get; set; } = "Intramuscular";
}

public class SiloDepositoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal CapacidadMaximaKg { get; set; } = 25000m;
    public decimal NivelActualKg { get; set; } = 0m;
    public string? TipoInsumoPrincipal { get; set; }
    public string? SistemaDispensador { get; set; }
    public string? EstadoSensor { get; set; } = "online";
}

public class CategoriaInsumoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string? Descripcion { get; set; }
}

public class CentroCostoInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal PorcentajePesoPresupuestal { get; set; }
}

public class LineaGeneticaInput
{
    public Guid? Id { get; set; }
    public string Nombre { get; set; } = "";
    public string CasaGenetica { get; set; } = "";
    public int PotencialGmdGDia { get; set; } = 980;
    public decimal FcrTeoricoObjetivo { get; set; } = 2.38m;
    public decimal ProlificidadObjetivoNacVivos { get; set; } = 15.0m;
    public string? Descripcion { get; set; }
}

public class GranjaConfigInput
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string? Ubicacion { get; set; }
    public decimal SuperficieHectareas { get; set; }
    public int CapacidadTotalCabezas { get; set; }
    public string? EstatusSanitarioNacional { get; set; }
}

public class CerdaReproductoraInput
{
    public Guid? Id { get; set; }
    public string Caravana { get; set; } = "";
    public string? Rfid { get; set; }
    public Guid? LineaGeneticaId { get; set; }
    public Guid? GalponId { get; set; }
    public string? JaulaNumero { get; set; }
    public DateTime? FechaNacimiento { get; set; }
    public DateTime? FechaIngresoHato { get; set; }
    public int ParidadAcumulada { get; set; }
    public string EstadoFisiologico { get; set; } = "vacia_espera_celo";
    public string? EstatusSanitario { get; set; }
    public decimal ProlificidadHistoricaMedia { get; set; }
}

public class VerracoSemenInput
{
    public Guid? Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public Guid? LineaGeneticaId { get; set; }
    public string TipoReproductor { get; set; } = "Dosis Refrigerada IA";
    public decimal ViabilidadEspermaticaPct { get; set; } = 90.0m;
    public decimal ConcentracionBillones { get; set; } = 2.2m;
    public string? LoteDosis { get; set; }
    public DateTime? FechaExtraccionRecepcion { get; set; }
}

public class EditarUsuarioInput
{
    public Guid Id { get; set; }
    public string NombreUsuario { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Rol { get; set; } = "operario_galpon";
    public string? MatriculaProfesional { get; set; }
    public string? Telefono { get; set; }
    public string? Email { get; set; }
    public string? NuevaPassword { get; set; }
}

// =========================================================================
// MODELOS PARA CENTRO DINÁMICO DE INSTALACIONES (GALPONES, JAULAS, SILOS, SENSORES)
// =========================================================================
public class InstalacionesPageViewModel
{
    public bool EsAdmin { get; set; }
    public List<GalponInfraCrudItem> Galpones { get; set; } = new();
    public List<JaulaInfraCrudItem> TodasJaulas { get; set; } = new();
    public List<JaulaInfraCrudItem> JaulasHuerfanas { get; set; } = new();
    public List<SiloInfraCrudItem> Silos { get; set; } = new();
    public List<SensorTelemetriaCrudItem> Sensores { get; set; } = new();
    public List<string> EtapasOpciones { get; set; } = new();
}

public class GalponInfraCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string TipoSistema { get; set; } = "ventilacion_natural";
    public int CapacidadCabezas { get; set; }
    public decimal TemperaturaC { get; set; }
    public decimal HumedadPct { get; set; }
    public string EstadoSanitizacion { get; set; } = "";
    public bool Activo { get; set; } = true;
    public int LotesActivos { get; set; }
    public int CerdosActivos { get; set; }
    public List<JaulaInfraCrudItem> Jaulas { get; set; } = new();

    public int TotalPlazasJaulas => Jaulas.Where(j => j.Activo).Sum(j => j.CapacidadMaxima);
    public decimal PorcentajeOcupacion => CapacidadCabezas > 0 ? Math.Round((decimal)CerdosActivos * 100m / CapacidadCabezas, 1) : 0m;
}

public class JaulaInfraCrudItem
{
    public Guid Id { get; set; }
    public Guid? GalponId { get; set; }
    public string GalponCodigo { get; set; } = "";
    public string GalponNombre { get; set; } = "";
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string EtapaZootecnica { get; set; } = "";
    public int CapacidadMaxima { get; set; }
    public int OcupacionReal { get; set; }
    public string TipoInstalacion { get; set; } = "";
    public string Observaciones { get; set; } = "";
    public bool Activo { get; set; } = true;
    public decimal LargoMetros { get; set; } = 5.0m;
    public decimal AnchoMetros { get; set; } = 3.0m;
    public decimal AreaM2 { get; set; } = 15.0m;
    public int CapacidadLechones { get; set; } = 20;
    public int CapacidadAdultos { get; set; } = 6;
    public int NumeroJaula { get; set; } = 1;

    public decimal PorcentajeOcupacion => CapacidadMaxima > 0 ? Math.Round((decimal)OcupacionReal * 100m / CapacidadMaxima, 1) : 0m;
}

public class SiloInfraCrudItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal CapacidadMaximaKg { get; set; }
    public decimal NivelActualKg { get; set; }
    public string TipoInsumoPrincipal { get; set; } = "";
    public string SistemaDispensador { get; set; } = "";
    public string EstadoSensor { get; set; } = "online";
    public int InsumosVinculados { get; set; }
    public int MovimientosKardex { get; set; }

    public decimal Porcentaje => CapacidadMaximaKg > 0 ? Math.Round((NivelActualKg / CapacidadMaximaKg) * 100m, 1) : 0m;
    public decimal ToneladasActual => Math.Round(NivelActualKg / 1000m, 2);
    public decimal ToneladasCapacidad => Math.Round(CapacidadMaximaKg / 1000m, 2);
}

public class SensorTelemetriaCrudItem
{
    public Guid Id { get; set; }
    public Guid GalponId { get; set; }
    public string GalponCodigo { get; set; } = "";
    public string GalponNombre { get; set; } = "";
    public string CodigoSensor { get; set; } = "";
    public string TipoVariable { get; set; } = "";
    public string UnidadMedida { get; set; } = "";
    public decimal? ValorMinimoUmbral { get; set; }
    public decimal? ValorMaximoUmbral { get; set; }
    public string EstadoOperativo { get; set; } = "activo";
    public decimal? UltimaLecturaValor { get; set; }
    public DateTime? UltimaLecturaFecha { get; set; }
}

public class GenerarJaulasLoteInput
{
    public Guid GalponId { get; set; }
    public string Prefijo { get; set; } = "G2-J";
    public int NumeroInicial { get; set; } = 1;
    public int Cantidad { get; set; } = 6;
    public string EtapaZootecnica { get; set; } = "Precebo";
    public decimal LargoMetros { get; set; } = 5.0m;
    public decimal AnchoMetros { get; set; } = 3.0m;
    public int CapacidadLechones { get; set; } = 20;
    public int CapacidadAdultos { get; set; } = 6;
    public int CapacidadMaxima { get; set; } = 20;
    public string? TipoInstalacion { get; set; }
}

public class SensorTelemetriaInput
{
    public Guid? Id { get; set; }
    public Guid GalponId { get; set; }
    public string CodigoSensor { get; set; } = "";
    public string TipoVariable { get; set; } = "Temperatura";
    public string UnidadMedida { get; set; } = "°C";
    public decimal? ValorMinimoUmbral { get; set; }
    public decimal? ValorMaximoUmbral { get; set; }
    public string? EstadoOperativo { get; set; } = "activo";
    public decimal? UltimaLecturaValor { get; set; }
}

public class RutinaRecurrenteItem
{
    public Guid Id { get; set; }
    public string Titulo { get; set; } = "";
    public string Descripcion { get; set; } = "";
    public string TipoActividad { get; set; } = "Manejo";
    public string Prioridad { get; set; } = "media";
    public string Frecuencia { get; set; } = "diaria";
    public string DiasSemanaCsv { get; set; } = "";
    public int IntervaloDias { get; set; } = 1;
    public int DiaMes { get; set; } = 1;
    public string HoraProgramada { get; set; } = "08:00";
    public string GalponNombre { get; set; } = "";
    public string LoteCodigo { get; set; } = "";
    public string CerdaCaravana { get; set; } = "";
    public string AsignadoANombre { get; set; } = "";
    public string AsignadoARol { get; set; } = "";
    public DateTime FechaInicio { get; set; } = DateTime.Today;
    public DateTime? FechaFin { get; set; }
    public bool Activa { get; set; } = true;

    public string ResumenFrecuencia => (Frecuencia ?? "diaria").ToLowerInvariant() switch
    {
        "diaria" => "Todos los días",
        "lunes_sabado" => "Lunes a Sábado",
        "cada_n_dias" => $"Cada {Math.Max(1, IntervaloDias)} día(s)",
        "mensual" => $"Día {Math.Clamp(DiaMes, 1, 31)} de cada mes",
        "dias_semana" => FormatearDiasSemana(DiasSemanaCsv),
        _ => Frecuencia ?? "diaria"
    };

    private static string FormatearDiasSemana(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return "Días específicos";
        var nombres = new Dictionary<int, string>
        {
            [1] = "Lun", [2] = "Mar", [3] = "Mié", [4] = "Jue",
            [5] = "Vie", [6] = "Sáb", [7] = "Dom"
        };
        var etiquetas = csv
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) && nombres.TryGetValue(v, out var n) ? n : "")
            .Where(n => !string.IsNullOrEmpty(n));
        var texto = string.Join(", ", etiquetas);
        return string.IsNullOrEmpty(texto) ? "Días específicos" : texto;
    }
}

public class RutinaRecurrenteInputModel
{
    public Guid? Id { get; set; }
    public string Titulo { get; set; } = "";
    public string? Descripcion { get; set; }
    public string TipoActividad { get; set; } = "Manejo";
    public string Prioridad { get; set; } = "media";
    public string Frecuencia { get; set; } = "diaria";
    public string? DiasSemanaCsv { get; set; }
    public int IntervaloDias { get; set; } = 1;
    public int DiaMes { get; set; } = 1;
    public string HoraProgramada { get; set; } = "08:00";
    public string? GalponNombre { get; set; }
    public string? LoteCodigo { get; set; }
    public string? CerdaCaravana { get; set; }
    public string? AsignadoANombre { get; set; }
    public string? AsignadoARol { get; set; }
    public DateTime FechaInicio { get; set; } = DateTime.Today;
    public DateTime? FechaFin { get; set; }
    public bool Activa { get; set; } = true;
}

public class RegistroLoteCerdosJaulaInput
{
    public Guid? JaulaCorralId { get; set; }
    public string? JaulaCodigo { get; set; }
    public Guid? LoteId { get; set; }
    public string? LoteCodigo { get; set; }
    public bool CrearLoteNuevo { get; set; } = false;
    public int Cantidad { get; set; } = 10;
    public string PrefijoCrotal { get; set; } = "CR-";
    public int NumeroInicial { get; set; } = 1;
    public string Sexo { get; set; } = "Mixto";
    public DateTime FechaNacimiento { get; set; } = DateTime.Today.AddDays(-30);
    public decimal PesoPromedioKg { get; set; } = 12.0m;
    public string LineaGenetica { get; set; } = "Topigs Norsvin 70";
    public string OrigenIngreso { get; set; } = "nacimiento_granja"; // nacimiento_granja | compra_externa
    public string? ProveedorCompra { get; set; }
    public decimal CostoUnitario { get; set; } = 0m;
    public string MonedaCosto { get; set; } = "NIO";
    public string? NumeroFacturaCompra { get; set; }
    public bool RegistrarGastoFinanzas { get; set; } = true;
    public string? Observaciones { get; set; }
}

public class SyncIngresoLoteJaulaDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("modo")]
    public string Modo { get; set; } = "REGISTRAR_VARIOS"; // REGISTRAR_VARIOS | ASIGNAR_LOTE_EXISTENTE

    [System.Text.Json.Serialization.JsonPropertyName("jaulaCodigo")]
    public string JaulaCodigo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string? LoteCodigo { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("crearLoteNuevo")]
    public bool CrearLoteNuevo { get; set; } = false;

    [System.Text.Json.Serialization.JsonPropertyName("cantidad")]
    public int Cantidad { get; set; } = 1;

    [System.Text.Json.Serialization.JsonPropertyName("prefijoCrotal")]
    public string PrefijoCrotal { get; set; } = "CR-";

    [System.Text.Json.Serialization.JsonPropertyName("numeroInicial")]
    public int NumeroInicial { get; set; } = 1;

    [System.Text.Json.Serialization.JsonPropertyName("sexo")]
    public string Sexo { get; set; } = "Mixto";

    [System.Text.Json.Serialization.JsonPropertyName("fechaNacimientoMs")]
    public long FechaNacimientoMs { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("pesoPromedioKg")]
    public decimal PesoPromedioKg { get; set; } = 12m;

    [System.Text.Json.Serialization.JsonPropertyName("lineaGenetica")]
    public string LineaGenetica { get; set; } = "Topigs Norsvin 70";

    [System.Text.Json.Serialization.JsonPropertyName("origenIngreso")]
    public string OrigenIngreso { get; set; } = "nacimiento_granja";

    [System.Text.Json.Serialization.JsonPropertyName("proveedorCompra")]
    public string? ProveedorCompra { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("costoUnitario")]
    public decimal CostoUnitario { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("monedaCosto")]
    public string MonedaCosto { get; set; } = "NIO";

    [System.Text.Json.Serialization.JsonPropertyName("numeroFactura")]
    public string? NumeroFactura { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("registrarGastoFinanzas")]
    public bool RegistrarGastoFinanzas { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string? Observaciones { get; set; }
}

public class GastoFijoPlantillaItem
{
    public Guid Id { get; set; }
    public Guid CentroCostoId { get; set; }
    public string CentroCostoCodigo { get; set; } = "";
    public string CentroCostoNombre { get; set; } = "";
    public Guid? LoteId { get; set; }
    public string LoteCodigo { get; set; } = "Granja General";
    public string Nombre { get; set; } = "";
    public string CategoriaContable { get; set; } = "Servicios Básicos";
    public string TipoMovimiento { get; set; } = "servicio_basico";
    public string Frecuencia { get; set; } = "mensual";
    public int DiaPago { get; set; } = 1;
    public decimal MontoBaseUsd { get; set; }
    public string MonedaOriginal { get; set; } = "NIO";
    public decimal MontoOriginal { get; set; }
    public string Proveedor { get; set; } = "";
    public string Observaciones { get; set; } = "";
    public bool Activo { get; set; } = true;
    public string UltimoMesAplicado { get; set; } = "";
}

public class GastoFijoPlantillaInput
{
    public Guid? Id { get; set; }
    public Guid CentroCostoId { get; set; }
    public Guid? LoteId { get; set; }
    public string Nombre { get; set; } = "";
    public string CategoriaContable { get; set; } = "Servicios Básicos";
    public string TipoMovimiento { get; set; } = "servicio_basico";
    public string Frecuencia { get; set; } = "mensual";
    public int DiaPago { get; set; } = 1;
    public string MonedaOriginal { get; set; } = "NIO";
    public decimal MontoOriginal { get; set; }
    public string? Proveedor { get; set; }
    public string? Observaciones { get; set; }
    public bool Activo { get; set; } = true;
}
