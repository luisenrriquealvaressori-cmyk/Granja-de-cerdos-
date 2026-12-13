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
    public async Task<List<LineaGeneticaCrudItem>> GetLineasGeneticasCrudAsync()
    {
        await EnsureBaseEntitiesAsync();
        var list = new List<LineaGeneticaCrudItem>();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            SELECT id, nombre, casa_genetica,
                   COALESCE(potencial_gmd_g_dia, 950),
                   COALESCE(fcr_teorico_objetivo, 2.40),
                   COALESCE(prolificidad_objetivo_nac_vivos, 14.0),
                   COALESCE(descripcion, '')
            FROM lineas_geneticas
            ORDER BY nombre;", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            list.Add(new LineaGeneticaCrudItem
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
        return list;
    }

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
                string? nombreAnterior = null;
                await using (var cmdPrev = new NpgsqlCommand("SELECT nombre FROM lineas_geneticas WHERE id = @id LIMIT 1;", conn))
                {
                    cmdPrev.Parameters.AddWithValue("id", input.Id.Value);
                    var prevObj = await cmdPrev.ExecuteScalarAsync();
                    if (prevObj is string s) nombreAnterior = s;
                }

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

                if (!string.IsNullOrWhiteSpace(nombreAnterior)
                    && !string.Equals(nombreAnterior.Trim(), nombre, StringComparison.OrdinalIgnoreCase))
                {
                    await using var cmdProp = new NpgsqlCommand(@"
                        UPDATE cerdos_individuales
                        SET linea_genetica = @nuevo
                        WHERE lower(COALESCE(linea_genetica, '')) = lower(@anterior);", conn);
                    cmdProp.Parameters.AddWithValue("nuevo", nombre);
                    cmdProp.Parameters.AddWithValue("anterior", nombreAnterior.Trim());
                    await cmdProp.ExecuteNonQueryAsync();
                }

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
        var origenApartado = string.IsNullOrWhiteSpace(input.OrigenApartado) ? "registro_directo" : input.OrigenApartado.Trim();
        var fechaApartado = input.FechaApartado?.Date ?? input.FechaIngresoHato?.Date ?? DateTime.Today;

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        try
        {
            Guid? cerdaSavedId = input.Id;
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
                        origen_apartado = @origAp,
                        fecha_apartado = COALESCE(@fAp, fecha_apartado),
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
                cmd.Parameters.AddWithValue("origAp", origenApartado);
                cmd.Parameters.Add(new NpgsqlParameter("fAp", NpgsqlDbType.Date) { Value = fechaApartado });
                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (!ok) return (false, "Cerda reproductora no encontrada.");
            }
            else
            {
                string sqlIn = @"
                    INSERT INTO cerdas_reproductoras (
                        granja_id, caravana, rfid, linea_genetica_id, galpon_id, jaula_numero,
                        fecha_nacimiento, fecha_ingreso_hato, paridad_acumulada,
                        estado_fisiologico, estatus_sanitario, prolificidad_historica_media,
                        origen_apartado, fecha_apartado, activa
                    ) VALUES (
                        @granja, @car, @rfid, @lin, @galp, @jaula,
                        @fnac, @fing, @par,
                        @est, @san, @prol,
                        @origAp, @fAp, TRUE
                    )
                    RETURNING id;";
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
                cmd.Parameters.AddWithValue("origAp", origenApartado);
                cmd.Parameters.Add(new NpgsqlParameter("fAp", NpgsqlDbType.Date) { Value = fechaApartado });
                cerdaSavedId = (Guid)(await cmd.ExecuteScalarAsync())!;
            }

            if (input.SincronizarPadronCerdos && cerdaSavedId.HasValue)
            {
                string lineaNom = "Topigs Norsvin 70";
                if (input.LineaGeneticaId.HasValue && input.LineaGeneticaId.Value != Guid.Empty)
                {
                    await using var cmdLn = new NpgsqlCommand("SELECT nombre FROM lineas_geneticas WHERE id = @lid LIMIT 1;", conn);
                    cmdLn.Parameters.AddWithValue("lid", input.LineaGeneticaId.Value);
                    if (await cmdLn.ExecuteScalarAsync() is string ln && !string.IsNullOrWhiteSpace(ln))
                        lineaNom = ln;
                }
                Guid? jaulaCorrId = null;
                Guid? galponSyncId = input.GalponId;
                if (!string.IsNullOrWhiteSpace(input.JaulaNumero))
                {
                    await using var cmdJc = new NpgsqlCommand(
                        "SELECT id, galpon_id FROM jaulas_corrales WHERE upper(codigo) = upper(@cod) LIMIT 1;", conn);
                    cmdJc.Parameters.AddWithValue("cod", input.JaulaNumero.Trim());
                    await using var rJc = await cmdJc.ExecuteReaderAsync();
                    if (await rJc.ReadAsync())
                    {
                        jaulaCorrId = rJc.GetGuid(0);
                        if (!galponSyncId.HasValue && !rJc.IsDBNull(1)) galponSyncId = rJc.GetGuid(1);
                    }
                }
                var fnacSync = input.FechaNacimiento?.Date ?? DateTime.Today.AddDays(-210);
                var etapaSync = estado.Contains("primeriza", StringComparison.OrdinalIgnoreCase)
                    ? "Reemplazo / Reproductora"
                    : "Reproductora / Gestación";

                await using var cmdSync = new NpgsqlCommand(@"
                    INSERT INTO cerdos_individuales (
                        granja_id, crotal, rfid, sexo, fecha_nacimiento, peso_actual_kg, etapa_actual,
                        jaula_corral_id, galpon_id, linea_genetica, estatus_sanitario,
                        fin_productivo, cerda_reproductora_id, origen_ingreso, observaciones,
                        activo, created_at, updated_at
                    ) VALUES (
                        @granja, @crotal, @rfid, 'Hembra', @fnac, 145.0, @etapa,
                        @jaula, @galp, @linea, @san,
                        'reproduccion', @cerdaId, 'nacimiento_granja', @obs,
                        TRUE, NOW(), NOW()
                    )
                    ON CONFLICT (crotal) DO UPDATE
                    SET rfid = COALESCE(EXCLUDED.rfid, cerdos_individuales.rfid),
                        sexo = 'Hembra',
                        fin_productivo = 'reproduccion',
                        cerda_reproductora_id = EXCLUDED.cerda_reproductora_id,
                        etapa_actual = EXCLUDED.etapa_actual,
                        jaula_corral_id = COALESCE(EXCLUDED.jaula_corral_id, cerdos_individuales.jaula_corral_id),
                        galpon_id = COALESCE(EXCLUDED.galpon_id, cerdos_individuales.galpon_id),
                        linea_genetica = COALESCE(EXCLUDED.linea_genetica, cerdos_individuales.linea_genetica),
                        activo = TRUE,
                        updated_at = NOW()
                    RETURNING id;", conn);
                cmdSync.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmdSync.Parameters.AddWithValue("crotal", caravana);
                cmdSync.Parameters.AddWithValue("rfid", DbOrNull(input.Rfid));
                cmdSync.Parameters.AddWithValue("fnac", fnacSync);
                cmdSync.Parameters.AddWithValue("etapa", etapaSync);
                cmdSync.Parameters.Add(new NpgsqlParameter("jaula", NpgsqlDbType.Uuid) { Value = (object?)jaulaCorrId ?? DBNull.Value });
                cmdSync.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = (object?)galponSyncId ?? DBNull.Value });
                cmdSync.Parameters.AddWithValue("linea", lineaNom);
                cmdSync.Parameters.AddWithValue("san", estatusSan);
                cmdSync.Parameters.AddWithValue("cerdaId", cerdaSavedId.Value);
                cmdSync.Parameters.AddWithValue("obs", origenApartado == "apartada_padron" ? "Apartada como reproductora desde Reproducción" : "Vinculada desde Padrón Reproductivo");
                var resCid = await cmdSync.ExecuteScalarAsync();
                if (resCid is Guid gCid)
                {
                    await using var cmdLinkBack = new NpgsqlCommand(
                        "UPDATE cerdas_reproductoras SET cerdo_individual_id = @cid WHERE id = @id;", conn);
                    cmdLinkBack.Parameters.AddWithValue("cid", gCid);
                    cmdLinkBack.Parameters.AddWithValue("id", cerdaSavedId.Value);
                    await cmdLinkBack.ExecuteNonQueryAsync();
                }

                await using var cmdOcup = new NpgsqlCommand(@"
                    UPDATE jaulas_corrales j
                    SET ocupacion_actual = (
                        SELECT COUNT(*) FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = TRUE
                    );", conn);
                await cmdOcup.ExecuteNonQueryAsync();
            }

            InvalidarCachesOperativos();
            var accion = input.Id.HasValue && input.Id.Value != Guid.Empty ? "actualizada en el padrón reproductivo" : "registrada en el hato reproductivo";
            var extra = input.SincronizarPadronCerdos ? " y vinculada al Padrón General." : ".";
            return (true, $"Cerda '{caravana}' {accion}{extra}");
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

    public async Task<(bool Ok, string Message)> ApartarCerdaComoReproductoraAsync(
        Guid cerdoIndividualId,
        string estadoFisiologico = "primeriza_reemplazo",
        Guid? galponId = null,
        string? jaulaNumero = null,
        DateTime? fechaApartado = null,
        int paridad = 0,
        string? observaciones = null)
    {
        if (cerdoIndividualId == Guid.Empty)
            return (false, "Selecciona una hembra válida del Padrón de Cerdos.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            string crotal;
            string? rfid;
            string sexo;
            DateTime fechaNac;
            string lineaGen;
            string estatusSan;
            Guid? galpOrigId;
            string? jaulaOrigCod;
            Guid? cerdaLinkExistente;
            Guid granjaId;

            await using (var cmdC = new NpgsqlCommand(@"
                SELECT c.granja_id, c.crotal, c.rfid, c.sexo, c.fecha_nacimiento,
                       COALESCE(c.linea_genetica, 'Topigs Norsvin 70'),
                       COALESCE(c.estatus_sanitario, 'Óptimo / Sanitizado'),
                       COALESCE(c.galpon_id, j.galpon_id),
                       j.codigo,
                       c.cerda_reproductora_id
                FROM cerdos_individuales c
                LEFT JOIN jaulas_corrales j ON j.id = c.jaula_corral_id
                WHERE c.id = @id AND c.activo = TRUE
                LIMIT 1;", conn, tx))
            {
                cmdC.Parameters.AddWithValue("id", cerdoIndividualId);
                await using var rC = await cmdC.ExecuteReaderAsync();
                if (!await rC.ReadAsync())
                    return (false, "No se encontró el cerdo activo en el Padrón.");
                granjaId = rC.GetGuid(0);
                crotal = rC.GetString(1).Trim().ToUpperInvariant();
                rfid = rC.IsDBNull(2) ? null : rC.GetString(2);
                sexo = rC.GetString(3);
                fechaNac = rC.GetDateTime(4);
                lineaGen = rC.GetString(5);
                estatusSan = rC.GetString(6);
                galpOrigId = rC.IsDBNull(7) ? null : rC.GetGuid(7);
                jaulaOrigCod = rC.IsDBNull(8) ? null : rC.GetString(8);
                cerdaLinkExistente = rC.IsDBNull(9) ? null : rC.GetGuid(9);
            }

            if (!sexo.Contains("hembra", StringComparison.OrdinalIgnoreCase))
                return (false, $"El animal '{crotal}' es {sexo}; solo las Hembras pueden apartarse como Cerdas Reproductoras.");

            if (cerdaLinkExistente.HasValue)
            {
                await using var cmdAct = new NpgsqlCommand("SELECT activa FROM cerdas_reproductoras WHERE id = @id LIMIT 1;", conn, tx);
                cmdAct.Parameters.AddWithValue("id", cerdaLinkExistente.Value);
                if (await cmdAct.ExecuteScalarAsync() is true)
                    return (false, $"La cerda '{crotal}' ya está apartada y activa en el Padrón Reproductivo.");
            }

            Guid? lineaId = null;
            await using (var cmdLg = new NpgsqlCommand(
                "SELECT id FROM lineas_geneticas WHERE nombre ILIKE @nom ORDER BY (lower(nombre) = lower(@exact)) DESC, nombre LIMIT 1;", conn, tx))
            {
                cmdLg.Parameters.AddWithValue("nom", $"%{lineaGen.Trim()}%");
                cmdLg.Parameters.AddWithValue("exact", lineaGen.Trim());
                if (await cmdLg.ExecuteScalarAsync() is Guid gLg) lineaId = gLg;
            }
            if (!lineaId.HasValue)
            {
                await using var cmdLgFb = new NpgsqlCommand("SELECT id FROM lineas_geneticas ORDER BY nombre LIMIT 1;", conn, tx);
                if (await cmdLgFb.ExecuteScalarAsync() is Guid gFb) lineaId = gFb;
            }

            Guid? jaulaDestinoId = null;
            Guid? galpDestinoId = galponId.HasValue && galponId.Value != Guid.Empty ? galponId : galpOrigId;
            var jaulaCodFinal = string.IsNullOrWhiteSpace(jaulaNumero) ? jaulaOrigCod : jaulaNumero.Trim();
            if (!string.IsNullOrWhiteSpace(jaulaCodFinal))
            {
                await using var cmdJc = new NpgsqlCommand(
                    "SELECT id, galpon_id FROM jaulas_corrales WHERE upper(codigo) = upper(@cod) LIMIT 1;", conn, tx);
                cmdJc.Parameters.AddWithValue("cod", jaulaCodFinal);
                await using var rJc = await cmdJc.ExecuteReaderAsync();
                if (await rJc.ReadAsync())
                {
                    jaulaDestinoId = rJc.GetGuid(0);
                    if (!galponId.HasValue && !rJc.IsDBNull(1)) galpDestinoId = rJc.GetGuid(1);
                }
            }

            var estadoFinal = string.IsNullOrWhiteSpace(estadoFisiologico) ? "primeriza_reemplazo" : estadoFisiologico.Trim();
            var fApart = fechaApartado?.Date ?? DateTime.Today;
            Guid? cerdaId = null;

            await using (var cmdFindCr = new NpgsqlCommand(
                "SELECT id FROM cerdas_reproductoras WHERE lower(caravana) = lower(@car) LIMIT 1;", conn, tx))
            {
                cmdFindCr.Parameters.AddWithValue("car", crotal);
                if (await cmdFindCr.ExecuteScalarAsync() is Guid gEx) cerdaId = gEx;
            }

            if (cerdaId.HasValue)
            {
                await using var cmdUpCr = new NpgsqlCommand(@"
                    UPDATE cerdas_reproductoras
                    SET rfid = COALESCE(@rfid, rfid),
                        linea_genetica_id = COALESCE(@lin, linea_genetica_id),
                        galpon_id = COALESCE(@galp, galpon_id),
                        jaula_numero = COALESCE(@jaula, jaula_numero),
                        fecha_nacimiento = @fnac,
                        fecha_ingreso_hato = COALESCE(fecha_ingreso_hato, @fAp),
                        paridad_acumulada = GREATEST(paridad_acumulada, @par),
                        estado_fisiologico = @est,
                        estatus_sanitario = @san,
                        cerdo_individual_id = @cid,
                        origen_apartado = 'apartada_padron',
                        fecha_apartado = @fAp,
                        activa = TRUE,
                        updated_at = NOW()
                    WHERE id = @id;", conn, tx);
                cmdUpCr.Parameters.AddWithValue("id", cerdaId.Value);
                cmdUpCr.Parameters.AddWithValue("rfid", DbOrNull(rfid));
                cmdUpCr.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                cmdUpCr.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(galpDestinoId) });
                cmdUpCr.Parameters.AddWithValue("jaula", DbOrNull(jaulaCodFinal));
                cmdUpCr.Parameters.AddWithValue("fnac", fechaNac.Date);
                cmdUpCr.Parameters.AddWithValue("fAp", fApart);
                cmdUpCr.Parameters.AddWithValue("par", Math.Max(0, paridad));
                cmdUpCr.Parameters.AddWithValue("est", estadoFinal);
                cmdUpCr.Parameters.AddWithValue("san", estatusSan);
                cmdUpCr.Parameters.AddWithValue("cid", cerdoIndividualId);
                await cmdUpCr.ExecuteNonQueryAsync();
            }
            else
            {
                await using var cmdInCr = new NpgsqlCommand(@"
                    INSERT INTO cerdas_reproductoras (
                        granja_id, caravana, rfid, linea_genetica_id, galpon_id, jaula_numero,
                        fecha_nacimiento, fecha_ingreso_hato, paridad_acumulada,
                        estado_fisiologico, estatus_sanitario, prolificidad_historica_media,
                        cerdo_individual_id, origen_apartado, fecha_apartado, activa
                    ) VALUES (
                        @granja, @car, @rfid, @lin, @galp, @jaula,
                        @fnac, @fAp, @par,
                        @est, @san, 0.0,
                        @cid, 'apartada_padron', @fAp, TRUE
                    )
                    RETURNING id;", conn, tx);
                cmdInCr.Parameters.AddWithValue("granja", granjaId);
                cmdInCr.Parameters.AddWithValue("car", crotal);
                cmdInCr.Parameters.AddWithValue("rfid", DbOrNull(rfid));
                cmdInCr.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                cmdInCr.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(galpDestinoId) });
                cmdInCr.Parameters.AddWithValue("jaula", DbOrNull(jaulaCodFinal));
                cmdInCr.Parameters.AddWithValue("fnac", fechaNac.Date);
                cmdInCr.Parameters.AddWithValue("fAp", fApart);
                cmdInCr.Parameters.AddWithValue("par", Math.Max(0, paridad));
                cmdInCr.Parameters.AddWithValue("est", estadoFinal);
                cmdInCr.Parameters.AddWithValue("san", estatusSan);
                cmdInCr.Parameters.AddWithValue("cid", cerdoIndividualId);
                cerdaId = (Guid)(await cmdInCr.ExecuteScalarAsync())!;
            }

            var etapaNuevo = estadoFinal.Contains("primeriza", StringComparison.OrdinalIgnoreCase)
                ? "Reemplazo / Reproductora"
                : "Reproductora / Gestación";
            var obsAdd = string.IsNullOrWhiteSpace(observaciones)
                ? $"Apartada como reproductora ({fApart:dd/MM/yyyy})"
                : observaciones.Trim();

            await using (var cmdUpC = new NpgsqlCommand(@"
                UPDATE cerdos_individuales
                SET fin_productivo = 'reproduccion',
                    cerda_reproductora_id = @crId,
                    etapa_actual = @etapa,
                    galpon_id = COALESCE(@galp, galpon_id),
                    jaula_corral_id = COALESCE(@jaulaId, jaula_corral_id),
                    observaciones = CASE
                        WHEN COALESCE(observaciones, '') = '' THEN @obs
                        WHEN observaciones ILIKE '%' || @obs || '%' THEN observaciones
                        ELSE observaciones || ' | ' || @obs
                    END,
                    updated_at = NOW()
                WHERE id = @cid;", conn, tx))
            {
                cmdUpC.Parameters.AddWithValue("crId", cerdaId.Value);
                cmdUpC.Parameters.AddWithValue("etapa", etapaNuevo);
                cmdUpC.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(galpDestinoId) });
                cmdUpC.Parameters.Add(new NpgsqlParameter("jaulaId", NpgsqlDbType.Uuid) { Value = DbOrNull(jaulaDestinoId) });
                cmdUpC.Parameters.AddWithValue("obs", obsAdd);
                cmdUpC.Parameters.AddWithValue("cid", cerdoIndividualId);
                await cmdUpC.ExecuteNonQueryAsync();
            }

            if (jaulaDestinoId.HasValue)
            {
                await using var cmdOcup = new NpgsqlCommand(@"
                    UPDATE jaulas_corrales j
                    SET ocupacion_actual = (
                        SELECT COUNT(*) FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = TRUE
                    );", conn, tx);
                await cmdOcup.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var estadoLbl = estadoFinal.Replace("_", " ");
            return (true, $"Cerda '{crotal}' apartada del Padrón y registrada como Reproductora ({estadoLbl}).");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error apartando cerda {CerdoId} como reproductora", cerdoIndividualId);
            return (false, "No se pudo apartar la cerda como reproductora.");
        }
    }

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
                   COALESCE((SELECT COUNT(*) FROM cerdos_individuales c LEFT JOIN jaulas_corrales j ON j.id = c.jaula_corral_id WHERE COALESCE(c.galpon_id, j.galpon_id) = g.id AND c.activo = TRUE), 0)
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

        // 6. Cerdos activos alojados y cálculo zootécnico por jaula (peso, densidad, alimento recomendado vs real)
        var jaulasById = vm.TodasJaulas.ToDictionary(j => j.Id);
        var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
        var loteCabezasPorJaula = new Dictionary<Guid, Dictionary<Guid, int>>();
        var totalActivosPorLote = new Dictionary<Guid, int>();

        try
        {
            await using var cmdCerdos = new NpgsqlCommand(@"
                SELECT c.id, c.crotal, COALESCE(c.sexo, 'M'), c.fecha_nacimiento,
                       COALESCE(c.peso_actual_kg, 0), COALESCE(c.etapa_actual, ''),
                       COALESCE(c.linea_genetica, ''), c.jaula_corral_id,
                       c.lote_id, COALESCE(l.codigo_lote, ''),
                       COALESCE(c.origen_ingreso, 'nacimiento_granja'),
                       COALESCE(NULLIF(c.fin_productivo, ''), COALESCE(l.fin_productivo, 'engorde'))
                FROM cerdos_individuales c
                LEFT JOIN lotes_produccion l ON l.id = c.lote_id
                WHERE c.activo = TRUE AND c.jaula_corral_id IS NOT NULL
                ORDER BY c.crotal;", conn);
            await using var rC = await cmdCerdos.ExecuteReaderAsync();
            while (await rC.ReadAsync())
            {
                var cerdoId = rC.GetGuid(0);
                var crotal = rC.GetString(1);
                var sexo = rC.GetString(2);
                var fechaNac = rC.GetDateTime(3);
                var pesoKg = rC.GetDecimal(4);
                var etapaAct = rC.GetString(5);
                var linea = rC.GetString(6);
                var jaulaId = rC.GetGuid(7);
                Guid? loteId = rC.IsDBNull(8) ? null : rC.GetGuid(8);
                var loteCod = rC.GetString(9);
                var origen = rC.GetString(10);
                var finRaw = rC.GetString(11).Trim().ToLowerInvariant();

                if (loteId.HasValue)
                    totalActivosPorLote[loteId.Value] = totalActivosPorLote.GetValueOrDefault(loteId.Value) + 1;

                if (!jaulasById.TryGetValue(jaulaId, out var jaula))
                    continue;

                var plan = CalcularPlanZootecnico(fechaNac, pesoKg, protocolosDb);
                var etapaEfectiva = string.IsNullOrWhiteSpace(etapaAct) ? plan.EtapaClasificada : etapaAct;
                bool esRepro = finRaw == "reproduccion"
                    || etapaEfectiva.Contains("Reemplazo", StringComparison.OrdinalIgnoreCase)
                    || etapaEfectiva.Contains("Gestaci", StringComparison.OrdinalIgnoreCase)
                    || etapaEfectiva.Contains("Maternidad", StringComparison.OrdinalIgnoreCase)
                    || etapaEfectiva.Contains("Verraco", StringComparison.OrdinalIgnoreCase);
                string finEfectivo = esRepro ? "reproduccion" : "engorde";
                int edadMeta = esRepro ? 240 : 154;
                decimal pesoMeta = esRepro
                    ? (sexo.Contains("Macho", StringComparison.OrdinalIgnoreCase) ? 145m : 135m)
                    : 105m;

                jaula.Cerdos.Add(new CerdoEnJaulaStatsItem
                {
                    Id = cerdoId,
                    Crotal = crotal,
                    Sexo = sexo,
                    EdadDias = plan.DiasVida,
                    PesoActualKg = pesoKg,
                    EtapaActual = etapaEfectiva,
                    LineaGenetica = linea,
                    LoteId = loteId,
                    LoteCodigo = loteCod,
                    OrigenIngreso = origen,
                    FinProductivo = finEfectivo,
                    EdadMetaDias = edadMeta,
                    PesoMetaKg = pesoMeta,
                    AlimentoFormula = plan.AlimentoTipo,
                    ConsumoDiarioRecKg = plan.ConsumoDiarioKg,
                    TomasAlDia = plan.TomasAlDia,
                    CantidadPorTomaKg = plan.CantidadPorTomaKg,
                    HorariosSugeridos = plan.HorariosSugeridos
                });

                if (loteId.HasValue)
                {
                    if (!loteCabezasPorJaula.TryGetValue(jaulaId, out var dictLotes))
                    {
                        dictLotes = new Dictionary<Guid, int>();
                        loteCabezasPorJaula[jaulaId] = dictLotes;
                    }
                    dictLotes[loteId.Value] = dictLotes.GetValueOrDefault(loteId.Value) + 1;
                }
            }
        }
        catch { /* Resiliente */ }

        // 7. Lotes activos, consumo real de alimento (últimos 7 días y hoy) e insumos para registro rápido
        try
        {
            await using var cmdL = new NpgsqlCommand(@"
                SELECT id, codigo_lote, etapa_zootecnica, cantidad_actual_cabezas
                FROM lotes_produccion
                WHERE estado = 'activo'
                ORDER BY fecha_inicio DESC;", conn);
            await using var rL = await cmdL.ExecuteReaderAsync();
            while (await rL.ReadAsync())
            {
                var lid = rL.GetGuid(0);
                var cab = rL.GetInt32(3);
                vm.LotesActivos.Add(new CompraLoteOptionItem(lid, rL.GetString(1), rL.GetString(2), cab));
                totalActivosPorLote[lid] = Math.Max(totalActivosPorLote.GetValueOrDefault(lid), cab);
            }
        }
        catch { /* Resiliente */ }

        var consumoPorLote = new Dictionary<Guid, (decimal HoyKg, decimal Ult7dKg, DateTime? UltimoReg)>();
        try
        {
            await using var cmdK = new NpgsqlCommand(@"
                SELECT k.lote_id,
                       COALESCE(SUM(CASE WHEN k.fecha_hora::date = CURRENT_DATE THEN ABS(k.cantidad) ELSE 0 END), 0) AS hoy_kg,
                       COALESCE(SUM(ABS(k.cantidad)), 0) AS ult7d_kg,
                       MAX(k.fecha_hora) AS ultimo_reg
                FROM movimientos_kardex k
                JOIN insumos_catalogo i ON i.id = k.insumo_id
                JOIN categorias_insumos ci ON ci.id = i.categoria_id
                WHERE k.lote_id IS NOT NULL
                  AND k.tipo_movimiento LIKE 'salida%'
                  AND ci.codigo IN ('ALIM', 'MP', 'PRE')
                  AND k.fecha_hora >= CURRENT_DATE - INTERVAL '6 days'
                GROUP BY k.lote_id;", conn);
            await using var rK = await cmdK.ExecuteReaderAsync();
            while (await rK.ReadAsync())
            {
                consumoPorLote[rK.GetGuid(0)] = (
                    rK.GetDecimal(1),
                    rK.GetDecimal(2),
                    rK.IsDBNull(3) ? null : rK.GetDateTime(3)
                );
            }
        }
        catch { /* Resiliente */ }

        foreach (var j in vm.TodasJaulas)
        {
            if (j.Cerdos.Count > 0)
            {
                j.OcupacionReal = j.Cerdos.Count;
                j.PesoTotalKg = Math.Round(j.Cerdos.Sum(c => c.PesoActualKg), 1);
                j.PesoPromedioKg = Math.Round(j.Cerdos.Average(c => c.PesoActualKg), 1);
                j.EdadPromedioDias = (int)Math.Round(j.Cerdos.Average(c => (double)c.EdadDias));
                j.AlimentoDiarioRecKg = Math.Round(j.Cerdos.Sum(c => c.ConsumoDiarioRecKg), 2);
                j.AlimentoSemanalRecKg = Math.Round(j.AlimentoDiarioRecKg * 7m, 1);
                j.AlimentoMensualRecKg = Math.Round(j.AlimentoDiarioRecKg * 30m, 1);

                var cerdoDom = j.Cerdos
                    .GroupBy(c => c.AlimentoFormula)
                    .OrderByDescending(g => g.Count())
                    .First()
                    .First();
                j.FormulaAlimentoRec = cerdoDom.AlimentoFormula;
                j.TomasAlDiaRec = Math.Max(1, (int)Math.Round(j.Cerdos.Average(c => (double)c.TomasAlDia)));
                j.CantidadPorTomaRecKg = Math.Round(j.AlimentoDiarioRecKg / j.TomasAlDiaRec, 2);
                j.HorariosSugeridosRec = cerdoDom.HorariosSugeridos;
                j.LotesPresentes = j.Cerdos
                    .Select(c => c.LoteCodigo)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                bool todosRepro = j.Cerdos.All(c => c.FinProductivo == "reproduccion");
                bool todosEngorde = j.Cerdos.All(c => c.FinProductivo == "engorde");
                j.PropositoGrupo = todosRepro ? "reproduccion" : (todosEngorde ? "engorde" : "mixto");
                j.PropositoGrupoLabel = j.PropositoGrupo switch
                {
                    "reproduccion" => "Reproducción / Cría",
                    "mixto" => "Mixto (Engorde + Cría)",
                    _ => "Engorde / Carne"
                };
                j.EdadMetaPromedioDias = Math.Max(1, (int)Math.Round(j.Cerdos.Average(c => (double)c.EdadMetaDias)));
                j.DiasRestantesMetaPromedio = Math.Max(0, (int)Math.Round(j.Cerdos.Average(c => (double)c.DiasRestantesMeta)));
                j.ProgresoMetaGrupoPct = Math.Clamp((int)Math.Round(j.EdadPromedioDias * 100.0 / j.EdadMetaPromedioDias), 0, 100);
                j.FechaMetaGrupoEstimada = DateTime.Today.AddDays(j.DiasRestantesMetaPromedio);
                j.PesoMetaPromedioKg = Math.Round(j.Cerdos.Average(c => c.PesoMetaKg), 1);
                j.AlimentoRestanteMetaKg = Math.Round(j.Cerdos.Sum(c =>
                    c.DiasRestantesMeta * Math.Max(c.ConsumoDiarioRecKg, 1.85m)), 1);
                j.AlimentoInventarioSugerido = j.EdadPromedioDias <= 28
                    ? "Pre Inicio 1"
                    : (j.EdadPromedioDias <= 70
                        ? "Pre Inicio 2"
                        : (j.EdadPromedioDias <= 98
                            ? "Inicio Cerdos"
                            : (j.PropositoGrupo == "reproduccion"
                                ? (j.EdadPromedioDias <= 240 ? "Reemplazo" : "Gestación")
                                : (j.EdadPromedioDias <= 126 ? "Superdesarrollo" : "Finalizador"))));
            }

            if (loteCabezasPorJaula.TryGetValue(j.Id, out var lotesEnJaula) && lotesEnJaula.Count > 0)
            {
                j.LotePrincipalId = lotesEnJaula.OrderByDescending(kv => kv.Value).First().Key;
                decimal sumHoy = 0m, sum7d = 0m;
                DateTime? maxFecha = null;
                foreach (var kv in lotesEnJaula)
                {
                    if (!consumoPorLote.TryGetValue(kv.Key, out var cons)) continue;
                    var denom = Math.Max(1, totalActivosPorLote.GetValueOrDefault(kv.Key, kv.Value));
                    var frac = Math.Min(1m, (decimal)kv.Value / denom);
                    sumHoy += cons.HoyKg * frac;
                    sum7d += cons.Ult7dKg * frac;
                    if (cons.UltimoReg.HasValue && (!maxFecha.HasValue || cons.UltimoReg.Value > maxFecha.Value))
                        maxFecha = cons.UltimoReg.Value;
                }
                j.AlimentoConsumidoHoyKg = Math.Round(sumHoy, 2);
                j.AlimentoConsumido7DiasKg = Math.Round(sum7d, 1);
                j.UltimoRegistroAlimento = maxFecha;
            }
        }

        try
        {
            await using var cmdAlim = new NpgsqlCommand(@"
                SELECT i.id, i.codigo_sku, i.nombre, c.codigo, c.nombre, i.unidad_medida, i.stock_actual,
                       i.costo_unitario_promedio_usd, i.silo_deposito_id
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                WHERE i.activo = TRUE AND c.codigo IN ('ALIM', 'MP', 'PRE')
                ORDER BY i.nombre;", conn);
            await using var rAlim = await cmdAlim.ExecuteReaderAsync();
            while (await rAlim.ReadAsync())
            {
                vm.AlimentosDisponibles.Add(new CompraInsumoOptionItem(
                    rAlim.GetGuid(0), rAlim.GetString(1), rAlim.GetString(2),
                    rAlim.GetString(3), rAlim.GetString(4), rAlim.GetString(5),
                    rAlim.GetDecimal(6), esAdmin ? rAlim.GetDecimal(7) : 0m,
                    rAlim.IsDBNull(8) ? null : rAlim.GetGuid(8)));
            }
        }
        catch { /* Resiliente */ }

        try
        {
            await using var cmdLg = new NpgsqlCommand("SELECT nombre FROM lineas_geneticas ORDER BY nombre;", conn);
            await using var rLg = await cmdLg.ExecuteReaderAsync();
            while (await rLg.ReadAsync())
                vm.LineasGeneticas.Add(rLg.GetString(0));
        }
        catch { /* Resiliente */ }

        try
        {
            await using var cmdProv = new NpgsqlCommand("SELECT nombre_comercial FROM proveedores WHERE activo = TRUE ORDER BY nombre_comercial;", conn);
            await using var rProv = await cmdProv.ExecuteReaderAsync();
            while (await rProv.ReadAsync())
                vm.ProveedoresNombres.Add(rProv.GetString(0));
        }
        catch { /* Resiliente */ }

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

    private static List<DistribucionJaulaIngresoItem> ParseDistribucionJaulas(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var items = System.Text.Json.JsonSerializer.Deserialize<List<DistribucionJaulaIngresoItem>>(json, opts);
            if (items == null) return new();
            return items
                .Where(x => x.JaulaCorralId != Guid.Empty && (x.CantidadHembras > 0 || x.CantidadMachos > 0))
                .GroupBy(x => x.JaulaCorralId)
                .Select(g => new DistribucionJaulaIngresoItem
                {
                    JaulaCorralId = g.Key,
                    CantidadHembras = Math.Max(0, g.Sum(i => i.CantidadHembras)),
                    CantidadMachos = Math.Max(0, g.Sum(i => i.CantidadMachos))
                })
                .ToList();
        }
        catch
        {
            return new();
        }
    }

    public static List<DistribucionEtapaEdadItem> ParseDistribucionEtapas(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var items = System.Text.Json.JsonSerializer.Deserialize<List<DistribucionEtapaEdadItem>>(json, opts);
            if (items == null) return new();
            return items
                .Where(x => x.CantidadHembras > 0 || x.CantidadMachos > 0)
                .Select(x => new DistribucionEtapaEdadItem
                {
                    Etapa = (x.Etapa ?? "").Trim(),
                    EdadDias = Math.Clamp(x.EdadDias, 0, 1500),
                    PesoPromedioKg = x.PesoPromedioKg > 0 ? x.PesoPromedioKg : 0m,
                    JaulaCorralId = x.JaulaCorralId.HasValue && x.JaulaCorralId.Value != Guid.Empty ? x.JaulaCorralId : null,
                    CantidadHembras = Math.Max(0, x.CantidadHembras),
                    CantidadMachos = Math.Max(0, x.CantidadMachos)
                })
                .ToList();
        }
        catch
        {
            return new();
        }
    }

    public async Task<(bool Ok, string Message, int Creados, string RangoCrotales)> RegistrarVariosCerdosEnJaulaAsync(RegistroLoteCerdosJaulaInput input)
    {
        var distribucion = ParseDistribucionJaulas(input.DistribucionJaulasJson);
        var distEtapas = ParseDistribucionEtapas(input.DistribucionEtapasJson);
        int sumHM = Math.Max(0, input.CantidadHembras ?? 0) + Math.Max(0, input.CantidadMachos ?? 0);
        int cantCheck = distEtapas.Count > 0
            ? distEtapas.Sum(d => d.CantidadHembras + d.CantidadMachos)
            : (distribucion.Count > 0
                ? distribucion.Sum(d => d.CantidadHembras + d.CantidadMachos)
                : (sumHM > 0 ? sumHM : input.Cantidad));

        if (cantCheck < 1 || cantCheck > 500)
            return (false, "La cantidad total debe estar entre 1 y 500 cerdos por operación.", 0, "");
        if (input.PesoPromedioKg <= 0)
            return (false, "El peso promedio debe ser mayor a cero.", 0, "");
        if (input.FechaNacimiento > DateTime.Today)
            return (false, "La fecha de nacimiento no puede ser futura.", 0, "");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
        var tipoMachoClean = string.Equals(input.TipoMacho, "Castrado", StringComparison.OrdinalIgnoreCase)
            ? "Castrado"
            : "Macho";

        var asignaciones = new List<(Guid JaulaId, Guid? GalponId, Guid GranjaId, string Codigo, List<string> Sexos, int H, int M, DateTime FechaNac, decimal PesoKg, string EtapaTag, int EdadDias)>();

        if (distEtapas.Count > 0)
        {
            Guid? fallbackJaulaId = input.JaulaCorralId.HasValue && input.JaulaCorralId != Guid.Empty
                ? input.JaulaCorralId
                : (distribucion.FirstOrDefault()?.JaulaCorralId);

            if (!fallbackJaulaId.HasValue && !string.IsNullOrWhiteSpace(input.JaulaCodigo))
            {
                await using var cmdFj = new NpgsqlCommand(
                    "SELECT id FROM jaulas_corrales WHERE upper(codigo) = upper(@jc) OR upper(nombre) = upper(@jc) LIMIT 1;", conn);
                cmdFj.Parameters.AddWithValue("jc", input.JaulaCodigo.Trim());
                var rFj = await cmdFj.ExecuteScalarAsync();
                if (rFj is Guid gj) fallbackJaulaId = gj;
            }

            var jIdsNeeded = distEtapas
                .Select(d => d.JaulaCorralId ?? fallbackJaulaId ?? Guid.Empty)
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();

            if (jIdsNeeded.Length == 0)
                return (false, "Selecciona una jaula o corral destino para las etapas.", 0, "");

            var infoJaulas = new Dictionary<Guid, (Guid? GalponId, Guid GranjaId, string Codigo)>();
            await using (var cmdJ = new NpgsqlCommand(
                "SELECT id, galpon_id, granja_id, codigo FROM jaulas_corrales WHERE id = ANY(@jids);", conn))
            {
                cmdJ.Parameters.AddWithValue("jids", jIdsNeeded);
                await using var rJ = await cmdJ.ExecuteReaderAsync();
                while (await rJ.ReadAsync())
                {
                    infoJaulas[rJ.GetGuid(0)] = (
                        rJ.IsDBNull(1) ? null : rJ.GetGuid(1),
                        rJ.GetGuid(2),
                        rJ.GetString(3)
                    );
                }
            }

            foreach (var et in distEtapas)
            {
                var jTarget = et.JaulaCorralId ?? fallbackJaulaId ?? Guid.Empty;
                if (!infoJaulas.TryGetValue(jTarget, out var jInfo))
                    return (false, "Una de las jaulas asignadas por etapa no existe.", 0, "");

                var fNacEt = DateTime.Today.AddDays(-et.EdadDias);
                var pesoEt = et.PesoPromedioKg > 0 ? et.PesoPromedioKg : input.PesoPromedioKg;
                var calcEt = CalcularPlanZootecnico(fNacEt, pesoEt, protocolosDb);
                var sexosEt = new List<string>(et.CantidadHembras + et.CantidadMachos);
                for (int h = 0; h < et.CantidadHembras; h++) sexosEt.Add("Hembra");
                for (int m = 0; m < et.CantidadMachos; m++) sexosEt.Add(tipoMachoClean);
                var etapaTxt = string.IsNullOrWhiteSpace(et.Etapa) ? calcEt.EtapaClasificada : et.Etapa;
                asignaciones.Add((jTarget, jInfo.GalponId, jInfo.GranjaId, jInfo.Codigo, sexosEt, et.CantidadHembras, et.CantidadMachos, fNacEt, pesoEt, etapaTxt, et.EdadDias));
            }
        }
        else if (distribucion.Count > 0)
        {
            var calcBase = CalcularPlanZootecnico(input.FechaNacimiento, input.PesoPromedioKg, protocolosDb);
            int edadBase = Math.Max(0, (DateTime.Today - input.FechaNacimiento.Date).Days);
            var jIds = distribucion.Select(d => d.JaulaCorralId).Distinct().ToArray();
            var infoJaulas = new Dictionary<Guid, (Guid? GalponId, Guid GranjaId, string Codigo)>();
            await using (var cmdJ = new NpgsqlCommand(
                "SELECT id, galpon_id, granja_id, codigo FROM jaulas_corrales WHERE id = ANY(@jids);", conn))
            {
                cmdJ.Parameters.AddWithValue("jids", jIds);
                await using var rJ = await cmdJ.ExecuteReaderAsync();
                while (await rJ.ReadAsync())
                {
                    infoJaulas[rJ.GetGuid(0)] = (
                        rJ.IsDBNull(1) ? null : rJ.GetGuid(1),
                        rJ.GetGuid(2),
                        rJ.GetString(3)
                    );
                }
            }

            foreach (var d in distribucion)
            {
                if (!infoJaulas.TryGetValue(d.JaulaCorralId, out var jInfo))
                    return (false, "Una de las jaulas seleccionadas no existe.", 0, "");
                var sexos = new List<string>(d.CantidadHembras + d.CantidadMachos);
                for (int h = 0; h < d.CantidadHembras; h++) sexos.Add("Hembra");
                for (int m = 0; m < d.CantidadMachos; m++) sexos.Add(tipoMachoClean);
                asignaciones.Add((d.JaulaCorralId, jInfo.GalponId, jInfo.GranjaId, jInfo.Codigo, sexos, d.CantidadHembras, d.CantidadMachos, input.FechaNacimiento.Date, input.PesoPromedioKg, calcBase.EtapaClasificada, edadBase));
            }
        }
        else
        {
            var calcBase = CalcularPlanZootecnico(input.FechaNacimiento, input.PesoPromedioKg, protocolosDb);
            int edadBase = Math.Max(0, (DateTime.Today - input.FechaNacimiento.Date).Days);
            Guid? jaulaId = input.JaulaCorralId;
            Guid? galponId = null;
            Guid granjaIdSingle = DefaultGranjaId;
            string jaulaCodigoSingle = "";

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
                granjaIdSingle = rJ.GetGuid(2);
                jaulaCodigoSingle = rJ.GetString(3);
            }

            var sexos = new List<string>(cantCheck);
            int hCount = 0, mCount = 0;
            if (sumHM > 0)
            {
                hCount = Math.Max(0, input.CantidadHembras ?? 0);
                mCount = Math.Max(0, input.CantidadMachos ?? 0);
                for (int h = 0; h < hCount; h++) sexos.Add("Hembra");
                for (int m = 0; m < mCount; m++) sexos.Add(tipoMachoClean);
            }
            else
            {
                var sexoMode = (input.Sexo ?? "Mixto").Trim();
                if (string.Equals(sexoMode, "Mixto", StringComparison.OrdinalIgnoreCase))
                    return (false, "Al seleccionar Sexo = Mixto debes especificar explícitamente cuántas Hembras y cuántos Machos hay.", 0, "");

                var sexoFinal = string.Equals(sexoMode, "Hembra", StringComparison.OrdinalIgnoreCase)
                    ? "Hembra"
                    : tipoMachoClean;
                for (int i = 0; i < cantCheck; i++)
                {
                    sexos.Add(sexoFinal);
                    if (string.Equals(sexoFinal, "Hembra", StringComparison.OrdinalIgnoreCase)) hCount++;
                    else mCount++;
                }
            }
            asignaciones.Add((jaulaId.Value, galponId, granjaIdSingle, jaulaCodigoSingle, sexos, hCount, mCount, input.FechaNacimiento.Date, input.PesoPromedioKg, calcBase.EtapaClasificada, edadBase));
        }

        int totalCabezas = asignaciones.Sum(a => a.Sexos.Count);
        int totalHembras = asignaciones.Sum(a => a.H);
        int totalMachos = asignaciones.Sum(a => a.M);
        var primerGalponId = asignaciones.Select(a => a.GalponId).FirstOrDefault(g => g.HasValue);
        var granjaId = asignaciones[0].GranjaId;

        var calc = CalcularPlanZootecnico(asignaciones[0].FechaNac, asignaciones[0].PesoKg, protocolosDb);
        var prefijo = string.IsNullOrWhiteSpace(input.PrefijoCrotal) ? "CR-" : input.PrefijoCrotal.Trim().ToUpperInvariant();
        var esCompra = string.Equals(input.OrigenIngreso, "compra_externa", StringComparison.OrdinalIgnoreCase);
        var origenClean = esCompra ? "compra_externa" : "nacimiento_granja";
        decimal costoUnitUsd = esCompra && input.CostoUnitario > 0
            ? (string.Equals(input.MonedaCosto, "USD", StringComparison.OrdinalIgnoreCase)
                ? Math.Round(input.CostoUnitario, 2)
                : Math.Round(input.CostoUnitario / 36.80m, 2))
            : 0m;
        decimal costoTotalUsd = Math.Round(costoUnitUsd * totalCabezas, 2);
        var provClean = esCompra && !string.IsNullOrWhiteSpace(input.ProveedorCompra) ? input.ProveedorCompra.Trim() : null;
        var factClean = esCompra && !string.IsNullOrWhiteSpace(input.NumeroFacturaCompra) ? input.NumeroFacturaCompra.Trim() : null;

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            // 2. Resolver o crear lote asociado si aplica
            Guid? loteId = input.LoteId.HasValue && input.LoteId != Guid.Empty ? input.LoteId : null;
            string? loteCodigo = string.IsNullOrWhiteSpace(input.LoteCodigo) ? null : input.LoteCodigo.Trim().ToUpperInvariant();
            string finProdEfectivo = string.IsNullOrWhiteSpace(input.FinProductivo) ? "" : NormalizeFinProductivo(input.FinProductivo, calc.EtapaClasificada);

            if (!loteId.HasValue && !string.IsNullOrWhiteSpace(loteCodigo))
            {
                await using var cmdL = new NpgsqlCommand("SELECT id, COALESCE(fin_productivo, 'engorde') FROM lotes_produccion WHERE upper(codigo_lote) = upper(@cod) LIMIT 1;", conn, tx);
                cmdL.Parameters.AddWithValue("cod", loteCodigo);
                await using var rL = await cmdL.ExecuteReaderAsync();
                if (await rL.ReadAsync())
                {
                    loteId = rL.GetGuid(0);
                    if (string.IsNullOrWhiteSpace(finProdEfectivo))
                        finProdEfectivo = rL.GetString(1);
                }
            }
            else if (loteId.HasValue && string.IsNullOrWhiteSpace(finProdEfectivo))
            {
                await using var cmdLf = new NpgsqlCommand("SELECT COALESCE(fin_productivo, 'engorde') FROM lotes_produccion WHERE id = @lid LIMIT 1;", conn, tx);
                cmdLf.Parameters.AddWithValue("lid", loteId.Value);
                if (await cmdLf.ExecuteScalarAsync() is string lf)
                    finProdEfectivo = lf;
            }
            if (string.IsNullOrWhiteSpace(finProdEfectivo))
                finProdEfectivo = "engorde";

            if (!loteId.HasValue && input.CrearLoteNuevo && primerGalponId.HasValue)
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
                        origen_ingreso, proveedor_compra, costo_compra_usd, fin_productivo
                    ) VALUES (
                        @id, @granja, @galpon, @cod, @etapa, @fase,
                        @fIni, @fIni, @fFin, @fFin,
                        @cant, @cant, @cant, @cant,
                        @peso, @peso, ROUND(@cant * @peso, 2), ROUND(@cant * @peso, 2),
                        @linea, @proc, @ppto,
                        750.0, 2.50, 'activo',
                        @origen, @prov, @costoTotal, @finProd
                    );", conn, tx);
                cmdNewL.Parameters.AddWithValue("id", newLoteId);
                cmdNewL.Parameters.AddWithValue("granja", granjaId);
                cmdNewL.Parameters.AddWithValue("galpon", primerGalponId.Value);
                cmdNewL.Parameters.AddWithValue("cod", loteCodigo);
                cmdNewL.Parameters.AddWithValue("etapa", etapaLabel);
                cmdNewL.Parameters.AddWithValue("fase", faseSlug);
                cmdNewL.Parameters.AddWithValue("fIni", input.FechaNacimiento.Date);
                cmdNewL.Parameters.AddWithValue("fFin", input.FechaNacimiento.Date.AddDays(116));
                cmdNewL.Parameters.AddWithValue("cant", totalCabezas);
                cmdNewL.Parameters.AddWithValue("peso", input.PesoPromedioKg);
                cmdNewL.Parameters.AddWithValue("linea", lineaId.HasValue ? (object)lineaId.Value : DBNull.Value);
                cmdNewL.Parameters.AddWithValue("proc", esCompra ? $"Compra externa ({provClean ?? "Proveedor"})" : "Nacimiento en granja");
                cmdNewL.Parameters.AddWithValue("ppto", Math.Round(totalCabezas * 108.30m, 2));
                cmdNewL.Parameters.AddWithValue("origen", origenClean);
                cmdNewL.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
                cmdNewL.Parameters.AddWithValue("costoTotal", costoTotalUsd);
                cmdNewL.Parameters.AddWithValue("finProd", finProdEfectivo);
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
            var generados = new List<string>(totalCabezas);
            var lineaNom = string.IsNullOrWhiteSpace(input.LineaGenetica) ? "Topigs Norsvin 70" : input.LineaGenetica.Trim();
            var obsClean = string.IsNullOrWhiteSpace(input.Observaciones)
                ? (esCompra ? $"Ingreso por compra externa ({provClean ?? "Proveedor"})" : "Nacimiento registrado en granja")
                : input.Observaciones.Trim();

            foreach (var asig in asignaciones)
            {
                foreach (var sexoEf in asig.Sexos)
                {
                    string crotalCand;
                    do
                    {
                        crotalCand = $"{prefijo}{seq:000}";
                        seq++;
                    } while (existentes.Contains(crotalCand));

                    existentes.Add(crotalCand);
                    generados.Add(crotalCand);

                    await using var cmdIns = new NpgsqlCommand(@"
                        INSERT INTO cerdos_individuales (
                            granja_id, crotal, rfid, sexo, fecha_nacimiento, peso_actual_kg, etapa_actual,
                            jaula_corral_id, galpon_id, lote_id, linea_genetica, estatus_sanitario, observaciones,
                            origen_ingreso, proveedor_compra, costo_compra_usd, numero_factura_compra,
                            madre_crotal, padre_codigo, madre_raza, padre_raza, numero_camada, peso_nacimiento_kg, fecha_destete,
                            fin_productivo,
                            activo, created_at, updated_at
                        ) VALUES (
                            @granja, @crotal, @rfid, @sexo, @fNac, @peso, @etapa,
                            @jaula, @galpon, @lote, @linea, 'Saludable', @obs,
                            @origen, @prov, @costoUnit, @fact,
                            @madreCrotal, @padreCodigo, @madreRaza, @padreRaza, @numCamada, @pesoNac, @fechaDest,
                            @finProd,
                            TRUE, NOW(), NOW()
                        );", conn, tx);
                    cmdIns.Parameters.AddWithValue("granja", granjaId);
                    cmdIns.Parameters.AddWithValue("crotal", crotalCand);
                    cmdIns.Parameters.AddWithValue("rfid", $"RFID-{crotalCand}");
                    cmdIns.Parameters.AddWithValue("sexo", sexoEf);
                    cmdIns.Parameters.AddWithValue("fNac", asig.FechaNac);
                    cmdIns.Parameters.AddWithValue("peso", asig.PesoKg);
                    cmdIns.Parameters.AddWithValue("etapa", asig.EtapaTag);
                    cmdIns.Parameters.AddWithValue("jaula", asig.JaulaId);
                    cmdIns.Parameters.AddWithValue("galpon", asig.GalponId.HasValue ? (object)asig.GalponId.Value : DBNull.Value);
                    cmdIns.Parameters.AddWithValue("lote", loteId.HasValue ? (object)loteId.Value : DBNull.Value);
                    cmdIns.Parameters.AddWithValue("linea", lineaNom);
                    cmdIns.Parameters.AddWithValue("obs", obsClean);
                    cmdIns.Parameters.AddWithValue("origen", origenClean);
                    cmdIns.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
                    cmdIns.Parameters.AddWithValue("costoUnit", costoUnitUsd);
                    cmdIns.Parameters.AddWithValue("fact", (object?)factClean ?? DBNull.Value);
                    cmdIns.Parameters.AddWithValue("madreCrotal", string.IsNullOrWhiteSpace(input.MadreCrotal) ? (object)DBNull.Value : input.MadreCrotal.Trim().ToUpperInvariant());
                    cmdIns.Parameters.AddWithValue("padreCodigo", string.IsNullOrWhiteSpace(input.PadreCodigo) ? (object)DBNull.Value : input.PadreCodigo.Trim().ToUpperInvariant());
                    cmdIns.Parameters.AddWithValue("madreRaza", string.IsNullOrWhiteSpace(input.MadreRaza) ? (object)DBNull.Value : input.MadreRaza.Trim());
                    cmdIns.Parameters.AddWithValue("padreRaza", string.IsNullOrWhiteSpace(input.PadreRaza) ? (object)DBNull.Value : input.PadreRaza.Trim());
                    cmdIns.Parameters.AddWithValue("numCamada", string.IsNullOrWhiteSpace(input.NumeroCamada) ? (object)DBNull.Value : input.NumeroCamada.Trim().ToUpperInvariant());
                    cmdIns.Parameters.Add(new NpgsqlParameter("pesoNac", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = input.PesoNacimientoKg.HasValue && input.PesoNacimientoKg > 0 ? (object)input.PesoNacimientoKg.Value : DBNull.Value });
                    cmdIns.Parameters.Add(new NpgsqlParameter("fechaDest", NpgsqlTypes.NpgsqlDbType.Date) { Value = input.FechaDestete.HasValue ? (object)input.FechaDestete.Value.Date : DBNull.Value });
                    cmdIns.Parameters.AddWithValue("finProd", finProdEfectivo);
                    await cmdIns.ExecuteNonQueryAsync();
                }
            }

            var jaulasTxt = distEtapas.Count > 0
                ? string.Join(", ", asignaciones.Select(a => $"{a.EtapaTag} ({a.EdadDias}d · {a.Codigo}: {a.H}H/{a.M}M)"))
                : string.Join(", ", asignaciones.Select(a => $"{a.Codigo} ({a.H}H/{a.M}M)"));
            if (esCompra && input.RegistrarGastoFinanzas && costoTotalUsd > 0)
            {
                await RegistrarGastoCompraAnimalesAsync(
                    conn, tx, granjaId, loteId, totalCabezas, costoTotalUsd,
                    provClean ?? "Proveedor Externo", factClean,
                    $"Compra de {totalCabezas} cerdos ({generados.First()} a {generados.Last()}) en {jaulasTxt}");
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
            return (true, $"{generados.Count} cerdo(s) ({totalHembras}H / {totalMachos}M) registrados en {jaulasTxt} [{rango}]{origenTxt}.", generados.Count, rango);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error en registro masivo de cerdos en jaulas");
            return (false, "No se pudo completar el ingreso masivo de cerdos en las jaulas.", 0, "");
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
        bool registrarGasto,
        int? cantidadHembras = null,
        int? cantidadMachos = null,
        string tipoMacho = "Macho",
        string? distribucionJaulasJson = null,
        string? distribucionEtapasJson = null)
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
        string loteFinProd = "engorde";

        string sqlL = loteId.HasValue && loteId != Guid.Empty
            ? @"SELECT l.id, l.codigo_lote, l.cantidad_actual_cabezas, COALESCE(l.peso_promedio_actual_kg, 15.0),
                       l.fecha_inicio, COALESCE(lg.nombre, 'Topigs Norsvin 70'), COALESCE(l.fin_productivo, 'engorde')
                FROM lotes_produccion l
                LEFT JOIN lineas_geneticas lg ON lg.id = l.linea_genetica_id
                WHERE l.id = @lid LIMIT 1;"
            : @"SELECT l.id, l.codigo_lote, l.cantidad_actual_cabezas, COALESCE(l.peso_promedio_actual_kg, 15.0),
                       l.fecha_inicio, COALESCE(lg.nombre, 'Topigs Norsvin 70'), COALESCE(l.fin_productivo, 'engorde')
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
            loteFinProd = rL.GetString(6);
        }

        var distribucion = ParseDistribucionJaulas(distribucionJaulasJson);
        var distEtapas = ParseDistribucionEtapas(distribucionEtapasJson);

        // 2. Buscar jaula destino (si no viene distribución múltiple o para fallback)
        Guid resolvedJaulaId = Guid.Empty;
        Guid? resolvedGalponId = null;
        string resolvedJaulaCod = "";

        if (jaulaId.HasValue && jaulaId != Guid.Empty)
        {
            await using var cmdJ = new NpgsqlCommand("SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE id = @jid LIMIT 1;", conn);
            cmdJ.Parameters.AddWithValue("jid", jaulaId.Value);
            await using var rJ = await cmdJ.ExecuteReaderAsync();
            if (await rJ.ReadAsync())
            {
                resolvedJaulaId = rJ.GetGuid(0);
                if (!rJ.IsDBNull(1)) resolvedGalponId = rJ.GetGuid(1);
                resolvedJaulaCod = rJ.GetString(2);
            }
        }
        else if (distribucion.Count == 0 && distEtapas.Count == 0)
        {
            await using var cmdJ = new NpgsqlCommand("SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE upper(codigo) = upper(@jcod) OR upper(nombre) = upper(@jcod) LIMIT 1;", conn);
            cmdJ.Parameters.AddWithValue("jcod", (jaulaCodigo ?? "").Trim());
            await using var rJ = await cmdJ.ExecuteReaderAsync();
            if (!await rJ.ReadAsync())
                return (false, "No se encontró la jaula/corral destino.");
            resolvedJaulaId = rJ.GetGuid(0);
            if (!rJ.IsDBNull(1)) resolvedGalponId = rJ.GetGuid(1);
            resolvedJaulaCod = rJ.GetString(2);
        }

        // 3. Verificar si ya existen cerdos individuales del lote para trasladarlos vs poblarlos
        var existentesCerdos = new List<(Guid Id, string Sexo)>();
        await using (var cmdCount = new NpgsqlCommand(
            "SELECT id, COALESCE(sexo, 'Hembra') FROM cerdos_individuales WHERE lote_id = @lid AND activo = TRUE ORDER BY crotal;", conn))
        {
            cmdCount.Parameters.AddWithValue("lid", resolvedLoteId);
            await using var rEx = await cmdCount.ExecuteReaderAsync();
            while (await rEx.ReadAsync())
                existentesCerdos.Add((rEx.GetGuid(0), rEx.GetString(1)));
        }

        if (existentesCerdos.Count > 0)
        {
            if (distEtapas.Count > 0)
            {
                var fallbackId = resolvedJaulaId != Guid.Empty ? resolvedJaulaId : (distribucion.FirstOrDefault()?.JaulaCorralId ?? Guid.Empty);
                var jIds = distEtapas
                    .Select(d => d.JaulaCorralId ?? fallbackId)
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToArray();
                if (jIds.Length == 0)
                    return (false, "Selecciona una jaula destino para distribuir las etapas.");

                var jaulaInfo = new Dictionary<Guid, (Guid? GalponId, string Codigo)>();
                await using (var cmdJ = new NpgsqlCommand("SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE id = ANY(@jids);", conn))
                {
                    cmdJ.Parameters.AddWithValue("jids", jIds);
                    await using var rJ = await cmdJ.ExecuteReaderAsync();
                    while (await rJ.ReadAsync())
                        jaulaInfo[rJ.GetGuid(0)] = (rJ.IsDBNull(1) ? null : rJ.GetGuid(1), rJ.GetString(2));
                }

                var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
                var colaH = new Queue<Guid>(existentesCerdos.Where(c => c.Sexo.Equals("Hembra", StringComparison.OrdinalIgnoreCase)).Select(c => c.Id));
                var colaM = new Queue<Guid>(existentesCerdos.Where(c => !c.Sexo.Equals("Hembra", StringComparison.OrdinalIgnoreCase)).Select(c => c.Id));

                await using var tx = await conn.BeginTransactionAsync();
                try
                {
                    var resumen = new List<string>();
                    int totalMovidos = 0;

                    foreach (var et in distEtapas)
                    {
                        var jTarget = et.JaulaCorralId ?? fallbackId;
                        if (!jaulaInfo.TryGetValue(jTarget, out var jData))
                            return (false, "Una de las jaulas por etapa no existe.");

                        var idsBucket = new List<Guid>();
                        int hMov = 0, mMov = 0;
                        int reqTotal = et.CantidadHembras + et.CantidadMachos;
                        for (int h = 0; h < et.CantidadHembras && colaH.Count > 0; h++) { idsBucket.Add(colaH.Dequeue()); hMov++; }
                        for (int m = 0; m < et.CantidadMachos && colaM.Count > 0; m++) { idsBucket.Add(colaM.Dequeue()); mMov++; }
                        while (idsBucket.Count < reqTotal && (colaH.Count > 0 || colaM.Count > 0))
                        {
                            if (colaH.Count > 0) { idsBucket.Add(colaH.Dequeue()); hMov++; }
                            else { idsBucket.Add(colaM.Dequeue()); mMov++; }
                        }
                        if (idsBucket.Count == 0) continue;

                        if (!resolvedGalponId.HasValue && jData.GalponId.HasValue) resolvedGalponId = jData.GalponId;
                        var fNacEt = DateTime.Today.AddDays(-et.EdadDias);
                        var pesoEt = et.PesoPromedioKg > 0 ? et.PesoPromedioKg : pesoProm;
                        var calcEt = CalcularPlanZootecnico(fNacEt, pesoEt, protocolosDb);
                        var etapaFinal = string.IsNullOrWhiteSpace(et.Etapa) ? calcEt.EtapaClasificada : et.Etapa;

                        await using var cmdMv = new NpgsqlCommand(@"
                            UPDATE cerdos_individuales
                            SET jaula_corral_id = @jid,
                                galpon_id = COALESCE(@gid, galpon_id),
                                etapa_actual = @etapa,
                                fecha_nacimiento = @fNac,
                                peso_actual_kg = CASE WHEN @peso > 0 THEN @peso ELSE peso_actual_kg END,
                                updated_at = NOW()
                            WHERE id = ANY(@ids);", conn, tx);
                        cmdMv.Parameters.AddWithValue("jid", jTarget);
                        cmdMv.Parameters.AddWithValue("gid", jData.GalponId.HasValue ? (object)jData.GalponId.Value : DBNull.Value);
                        cmdMv.Parameters.AddWithValue("etapa", etapaFinal);
                        cmdMv.Parameters.AddWithValue("fNac", fNacEt);
                        cmdMv.Parameters.AddWithValue("peso", et.PesoPromedioKg > 0 ? et.PesoPromedioKg : 0m);
                        cmdMv.Parameters.AddWithValue("ids", idsBucket.ToArray());
                        await cmdMv.ExecuteNonQueryAsync();

                        totalMovidos += idsBucket.Count;
                        resumen.Add($"{etapaFinal} {et.EdadDias}d → {jData.Codigo} ({hMov}H/{mMov}M)");
                    }

                    if (resolvedGalponId.HasValue)
                    {
                        await using var cmdUpL = new NpgsqlCommand("UPDATE lotes_produccion SET galpon_id = @gid, updated_at = NOW() WHERE id = @lid;", conn, tx);
                        cmdUpL.Parameters.AddWithValue("gid", resolvedGalponId.Value);
                        cmdUpL.Parameters.AddWithValue("lid", resolvedLoteId);
                        await cmdUpL.ExecuteNonQueryAsync();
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
                    return (true, $"Lote {resolvedCodigo}: {totalMovidos} cerdo(s) distribuidos por etapa/edad: {string.Join(", ", resumen)}.");
                }
                catch
                {
                    await tx.RollbackAsync();
                    return (false, $"No se pudo distribuir el lote {resolvedCodigo} por etapas.");
                }
            }

            if (distribucion.Count > 0)
            {
                var jIds = distribucion.Select(d => d.JaulaCorralId).Distinct().ToArray();
                var jaulaInfo = new Dictionary<Guid, (Guid? GalponId, string Codigo)>();
                await using (var cmdJ = new NpgsqlCommand(
                    "SELECT id, galpon_id, codigo FROM jaulas_corrales WHERE id = ANY(@jids);", conn))
                {
                    cmdJ.Parameters.AddWithValue("jids", jIds);
                    await using var rJ = await cmdJ.ExecuteReaderAsync();
                    while (await rJ.ReadAsync())
                        jaulaInfo[rJ.GetGuid(0)] = (rJ.IsDBNull(1) ? null : rJ.GetGuid(1), rJ.GetString(2));
                }

                foreach (var d in distribucion)
                {
                    if (!jaulaInfo.ContainsKey(d.JaulaCorralId))
                        return (false, "Una de las jaulas destino no existe.");
                }

                var colaH = new Queue<Guid>(existentesCerdos
                    .Where(c => c.Sexo.Equals("Hembra", StringComparison.OrdinalIgnoreCase))
                    .Select(c => c.Id));
                var colaM = new Queue<Guid>(existentesCerdos
                    .Where(c => !c.Sexo.Equals("Hembra", StringComparison.OrdinalIgnoreCase))
                    .Select(c => c.Id));

                await using var tx = await conn.BeginTransactionAsync();
                try
                {
                    var resumen = new List<string>();
                    int totalMovidos = 0;

                    foreach (var d in distribucion)
                    {
                        var idsBucket = new List<Guid>();
                        int hMov = 0, mMov = 0;
                        int reqTotal = d.CantidadHembras + d.CantidadMachos;

                        for (int h = 0; h < d.CantidadHembras && colaH.Count > 0; h++)
                        {
                            idsBucket.Add(colaH.Dequeue());
                            hMov++;
                        }
                        for (int m = 0; m < d.CantidadMachos && colaM.Count > 0; m++)
                        {
                            idsBucket.Add(colaM.Dequeue());
                            mMov++;
                        }
                        while (idsBucket.Count < reqTotal && (colaH.Count > 0 || colaM.Count > 0))
                        {
                            if (colaH.Count > 0) { idsBucket.Add(colaH.Dequeue()); hMov++; }
                            else { idsBucket.Add(colaM.Dequeue()); mMov++; }
                        }

                        if (idsBucket.Count == 0) continue;
                        var jData = jaulaInfo[d.JaulaCorralId];
                        if (!resolvedGalponId.HasValue && jData.GalponId.HasValue)
                            resolvedGalponId = jData.GalponId;

                        await using var cmdMv = new NpgsqlCommand(@"
                            UPDATE cerdos_individuales
                            SET jaula_corral_id = @jid,
                                galpon_id = COALESCE(@gid, galpon_id),
                                updated_at = NOW()
                            WHERE id = ANY(@ids);", conn, tx);
                        cmdMv.Parameters.AddWithValue("jid", d.JaulaCorralId);
                        cmdMv.Parameters.AddWithValue("gid", jData.GalponId.HasValue ? (object)jData.GalponId.Value : DBNull.Value);
                        cmdMv.Parameters.AddWithValue("ids", idsBucket.ToArray());
                        await cmdMv.ExecuteNonQueryAsync();
                        totalMovidos += idsBucket.Count;
                        resumen.Add($"{jData.Codigo} ({hMov}H/{mMov}M)");
                    }

                    if (resolvedGalponId.HasValue)
                    {
                        await using var cmdUpLoteG = new NpgsqlCommand(
                            "UPDATE lotes_produccion SET galpon_id = @gid, updated_at = NOW() WHERE id = @lid;", conn, tx);
                        cmdUpLoteG.Parameters.AddWithValue("gid", resolvedGalponId.Value);
                        cmdUpLoteG.Parameters.AddWithValue("lid", resolvedLoteId);
                        await cmdUpLoteG.ExecuteNonQueryAsync();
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
                    return (true, $"Lote {resolvedCodigo}: {totalMovidos} cerdo(s) distribuidos en {string.Join(", ", resumen)}.");
                }
                catch
                {
                    await tx.RollbackAsync();
                    return (false, $"No se pudo distribuir el lote {resolvedCodigo} en las jaulas seleccionadas.");
                }
            }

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
            return (true, $"Lote {resolvedCodigo} ({existentesCerdos.Count} cerdos) trasladado por completo a jaula {resolvedJaulaCod}.");
        }

        // Si el lote aún no tenía cerdos individuales, generar sus N cabezas distribuidas según sexo, etapa y jaulas
        int sumEtapas = distEtapas.Sum(d => d.CantidadHembras + d.CantidadMachos);
        int sumDist = distribucion.Sum(d => d.CantidadHembras + d.CantidadMachos);
        int sumHM = Math.Max(0, cantidadHembras ?? 0) + Math.Max(0, cantidadMachos ?? 0);
        var cantCrear = sumEtapas > 0 ? sumEtapas : (sumDist > 0 ? sumDist : (sumHM > 0 ? sumHM : Math.Clamp(cabezas, 1, 500)));
        var pref = string.IsNullOrWhiteSpace(prefijoCrotal) ? $"{resolvedCodigo}-" : prefijoCrotal.Trim().ToUpperInvariant();
        var (ok, msg, _, _) = await RegistrarVariosCerdosEnJaulaAsync(new RegistroLoteCerdosJaulaInput
        {
            JaulaCorralId = resolvedJaulaId != Guid.Empty ? resolvedJaulaId : (distribucion.FirstOrDefault()?.JaulaCorralId ?? distEtapas.FirstOrDefault()?.JaulaCorralId),
            LoteId = resolvedLoteId,
            LoteCodigo = resolvedCodigo,
            CrearLoteNuevo = false,
            Cantidad = cantCrear,
            CantidadHembras = cantidadHembras,
            CantidadMachos = cantidadMachos,
            TipoMacho = tipoMacho,
            DistribucionJaulasJson = distribucionJaulasJson,
            DistribucionEtapasJson = distribucionEtapasJson,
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
            FinProductivo = loteFinProd,
            Observaciones = distribucion.Count > 0
                ? $"Poblado distribuido de lote {resolvedCodigo} en {distribucion.Count} jaula(s)"
                : $"Poblado completo de lote {resolvedCodigo} en jaula {resolvedJaulaCod}"
        });

        if (ok && !resolvedGalponId.HasValue && distribucion.Count > 0)
        {
            await using var cmdGFirst = new NpgsqlCommand(
                "SELECT galpon_id FROM jaulas_corrales WHERE id = @jid LIMIT 1;", conn);
            cmdGFirst.Parameters.AddWithValue("jid", distribucion[0].JaulaCorralId);
            var rGf = await cmdGFirst.ExecuteScalarAsync();
            if (rGf is Guid gf) resolvedGalponId = gf;
        }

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

    public async Task<(List<(string Codigo, string Raza)> Madres, List<(string Codigo, string Nombre, string Raza)> Padres)> GetReproductoresPedigriOpcionesAsync()
    {
        await EnsureBaseEntitiesAsync();
        var madres = new List<(string Codigo, string Raza)>();
        var padres = new List<(string Codigo, string Nombre, string Raza)>();
        try
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();

            await using (var cmdM = new NpgsqlCommand(@"
                SELECT c.caravana, COALESCE(lg.nombre, 'Híbrida')
                FROM cerdas_reproductoras c
                LEFT JOIN lineas_geneticas lg ON lg.id = c.linea_genetica_id
                WHERE c.activa = TRUE
                ORDER BY c.caravana;", conn))
            await using (var rM = await cmdM.ExecuteReaderAsync())
            {
                while (await rM.ReadAsync())
                    madres.Add((rM.GetString(0), rM.GetString(1)));
            }

            await using (var cmdP = new NpgsqlCommand(@"
                SELECT v.codigo, v.nombre, COALESCE(lg.nombre, 'Terminal')
                FROM verracos_semen v
                LEFT JOIN lineas_geneticas lg ON lg.id = v.linea_genetica_id
                WHERE v.activo = TRUE
                ORDER BY v.codigo;", conn))
            await using (var rP = await cmdP.ExecuteReaderAsync())
            {
                while (await rP.ReadAsync())
                    padres.Add((rP.GetString(0), rP.GetString(1), rP.GetString(2)));
            }
        }
        catch { /* Resiliente */ }
        return (madres, padres);
    }

    // =========================================================================
    // H. PLANTILLAS Y APLICACIÓN DE GASTOS FIJOS / ESTÁTICOS VS VARIABLES
    // =========================================================================
    public static List<DateTime> CalcularFechasPagoCalendario(
        DateTime fechaReferencia,
        string frecuencia,
        int diaPago,
        int? diaSemana = null)
    {
        var year = fechaReferencia.Year;
        var month = fechaReferencia.Month;
        var daysInMonth = DateTime.DaysInMonth(year, month);
        var freq = (frecuencia ?? "mensual").Trim().ToLowerInvariant();
        var fechas = new List<DateTime>();

        if (freq == "semanal")
        {
            var targetDow = diaSemana is >= 0 and <= 6
                ? (DayOfWeek)diaSemana.Value
                : fechaReferencia.DayOfWeek;
            for (int d = 1; d <= daysInMonth; d++)
            {
                var dt = new DateTime(year, month, d);
                if (dt.DayOfWeek == targetDow)
                    fechas.Add(dt);
            }
            if (fechas.Count == 0) fechas.Add(fechaReferencia.Date);
            return fechas;
        }

        if (freq == "quincenal")
        {
            var d = Math.Clamp(diaPago, 1, daysInMonth);
            int d1, d2;
            if (d == 15 || d >= 28)
            {
                d1 = 15;
                d2 = daysInMonth;
            }
            else if (d <= 14)
            {
                d1 = d;
                d2 = Math.Min(d + 15, daysInMonth);
            }
            else
            {
                d1 = Math.Max(1, d - 15);
                d2 = d;
            }
            fechas.Add(new DateTime(year, month, d1));
            if (d2 != d1)
                fechas.Add(new DateTime(year, month, d2));
            return fechas.OrderBy(x => x).ToList();
        }

        // mensual, bimestral, anual -> día real ajustado al mes en curso del calendario
        var diaReal = Math.Clamp(diaPago > 0 ? diaPago : fechaReferencia.Day, 1, daysInMonth);
        fechas.Add(new DateTime(year, month, diaReal));
        return fechas;
    }

    public static List<decimal> DistribuirMontoEnCuotas(decimal montoTotal, int cantidadCuotas)
    {
        var totalRedondeado = Math.Round(montoTotal, 2, MidpointRounding.AwayFromZero);
        if (cantidadCuotas <= 1) return new List<decimal> { totalRedondeado };

        var baseCuota = Math.Round(totalRedondeado / cantidadCuotas, 2, MidpointRounding.AwayFromZero);
        var cuotas = new List<decimal>(cantidadCuotas);
        decimal acumulado = 0m;
        for (int i = 0; i < cantidadCuotas; i++)
        {
            if (i < cantidadCuotas - 1)
            {
                cuotas.Add(baseCuota);
                acumulado += baseCuota;
            }
            else
            {
                cuotas.Add(Math.Round(totalRedondeado - acumulado, 2, MidpointRounding.AwayFromZero));
            }
        }
        return cuotas;
    }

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
                       gf.activo, COALESCE(gf.ultimo_mes_aplicado, ''),
                       COALESCE(gf.distribuir_en_fechas, TRUE), gf.dia_semana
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
                    UltimoMesAplicado = r.GetString(17),
                    DistribuirEnFechas = r.GetBoolean(18),
                    DiaSemana = r.IsDBNull(19) ? null : r.GetInt32(19)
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

    public async Task<(bool Ok, string Message)> GuardarPlantillaGastoFijoAsync(GastoFijoPlantillaInput input, bool cargarMesActual = true)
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

        bool esEdicion = input.Id.HasValue && input.Id.Value != Guid.Empty;
        if (esEdicion)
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
                    distribuir_en_fechas = @dist,
                    dia_semana = @dsem,
                    monto_base_usd = @usd,
                    moneda_original = @mon,
                    monto_original = @orig,
                    proveedor = @prov,
                    observaciones = @obs,
                    activo = @act
                WHERE id = @id;", conn);
            cmdUp.Parameters.AddWithValue("id", input.Id!.Value);
            cmdUp.Parameters.AddWithValue("cc", input.CentroCostoId);
            cmdUp.Parameters.AddWithValue("lote", loteEf.HasValue ? (object)loteEf.Value : DBNull.Value);
            cmdUp.Parameters.AddWithValue("nom", input.Nombre.Trim());
            cmdUp.Parameters.AddWithValue("cat", string.IsNullOrWhiteSpace(input.CategoriaContable) ? "Servicios Básicos" : input.CategoriaContable.Trim());
            cmdUp.Parameters.AddWithValue("tipo", string.IsNullOrWhiteSpace(input.TipoMovimiento) ? "servicio_basico" : input.TipoMovimiento.Trim());
            cmdUp.Parameters.AddWithValue("freq", freqClean);
            cmdUp.Parameters.AddWithValue("dia", dia);
            cmdUp.Parameters.AddWithValue("dist", input.DistribuirEnFechas);
            cmdUp.Parameters.Add(new NpgsqlParameter("dsem", NpgsqlTypes.NpgsqlDbType.Integer) { Value = input.DiaSemana is >= 0 and <= 6 ? (object)input.DiaSemana.Value : DBNull.Value });
            cmdUp.Parameters.AddWithValue("usd", montoUsd);
            cmdUp.Parameters.AddWithValue("mon", monClean);
            cmdUp.Parameters.AddWithValue("orig", Math.Round(input.MontoOriginal, 2));
            cmdUp.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(input.Proveedor) ? (object)DBNull.Value : input.Proveedor.Trim());
            cmdUp.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
            cmdUp.Parameters.AddWithValue("act", input.Activo);
            var rows = await cmdUp.ExecuteNonQueryAsync();
            if (rows == 0) return (false, "Plantilla de gasto fijo no encontrada.");

            await using var cmdAud = new NpgsqlCommand(@"
                INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
                VALUES (@uid, 'PLANTILLA_FIJA_EDITADA', 'gastos_fijos_plantillas', @det);", conn);
            cmdAud.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmdAud.Parameters.AddWithValue("det", $"id={input.Id.Value}; nombre={input.Nombre.Trim()}; monto_usd={montoUsd}; freq={freqClean}; dia={dia}");
            await cmdAud.ExecuteNonQueryAsync();
        }
        else
        {
            await using var cmdIn = new NpgsqlCommand(@"
                INSERT INTO gastos_fijos_plantillas (
                    granja_id, centro_costo_id, lote_id, nombre, categoria_contable, tipo_movimiento,
                    frecuencia, dia_pago, distribuir_en_fechas, dia_semana, monto_base_usd, moneda_original, monto_original,
                    proveedor, observaciones, activo
                ) VALUES (
                    @granja, @cc, @lote, @nom, @cat, @tipo,
                    @freq, @dia, @dist, @dsem, @usd, @mon, @orig,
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
            cmdIn.Parameters.AddWithValue("dist", input.DistribuirEnFechas);
            cmdIn.Parameters.Add(new NpgsqlParameter("dsem", NpgsqlTypes.NpgsqlDbType.Integer) { Value = input.DiaSemana is >= 0 and <= 6 ? (object)input.DiaSemana.Value : DBNull.Value });
            cmdIn.Parameters.AddWithValue("usd", montoUsd);
            cmdIn.Parameters.AddWithValue("mon", monClean);
            cmdIn.Parameters.AddWithValue("orig", Math.Round(input.MontoOriginal, 2));
            cmdIn.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(input.Proveedor) ? (object)DBNull.Value : input.Proveedor.Trim());
            cmdIn.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
            cmdIn.Parameters.AddWithValue("act", input.Activo);
            await cmdIn.ExecuteNonQueryAsync();
        }

        // Al editar, por defecto se aplica solo desde hoy hacia adelante (a menos que el Administrador autorice ajustar pendientes pasadas)
        bool permitirPasadas = esEdicion && input.AplicarAPendientesPasadas && IsCurrentUserAdmin;
        bool soloDesdeHoy = esEdicion && !permitirPasadas;
        if (cargarMesActual)
        {
            var mesActual = DateTime.Today.ToString("yyyy-MM");
            await CargarPresupuestoFijosMesAsync(mesActual, actualizarPendientesDePlantilla: true, soloDesdeHoy: soloDesdeHoy);
        }

        InvalidarCachesOperativos();
        if (esEdicion)
        {
            return (true, permitirPasadas
                ? $"Costo fijo '{input.Nombre.Trim()}' actualizado (Administrador: incluye cuotas pendientes anteriores)."
                : $"Costo fijo '{input.Nombre.Trim()}' actualizado desde hoy ({DateTime.Today:dd/MM/yyyy}) en adelante sin alterar días anteriores.");
        }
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
        bool esAdmin = IsCurrentUserAdmin;

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        if (!esAdmin)
        {
            await using var cmdHist = new NpgsqlCommand(@"
                SELECT COUNT(*) FROM gastos_fijos_cuotas_mensuales
                WHERE plantilla_id = @id AND (fecha_programada < CURRENT_DATE OR estado = 'pagado');", conn);
            cmdHist.Parameters.AddWithValue("id", id);
            var cntHist = Convert.ToInt32(await cmdHist.ExecuteScalarAsync() ?? 0);
            if (cntHist > 0)
            {
                return (false, "Esta plantilla tiene historial de días anteriores. Solo un Administrador puede eliminarla; puedes pausarla para detener cobros futuros.");
            }
        }

        await using (var cmdDelAgenda = new NpgsqlCommand($@"
            DELETE FROM tareas_actividades_granja
            WHERE estado <> 'completada'
              AND id IN (
                  SELECT tarea_agenda_id FROM gastos_fijos_cuotas_mensuales
                  WHERE plantilla_id = @id AND tarea_agenda_id IS NOT NULL
                    {(esAdmin ? "" : "AND fecha_programada >= CURRENT_DATE")}
              );", conn))
        {
            cmdDelAgenda.Parameters.AddWithValue("id", id);
            await cmdDelAgenda.ExecuteNonQueryAsync();
        }

        await using (var cmdAud = new NpgsqlCommand(@"
            INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
            VALUES (@uid, 'PLANTILLA_FIJA_ELIMINADA', 'gastos_fijos_plantillas', @det);", conn))
        {
            cmdAud.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmdAud.Parameters.AddWithValue("det", $"id={id}; admin={esAdmin}");
            await cmdAud.ExecuteNonQueryAsync();
        }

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
        string frecuencia;
        int diaPago;
        bool distribuirEnFechas;
        int? diaSemana;

        await using (var cmd = new NpgsqlCommand(@"
            SELECT centro_costo_id, lote_id, nombre, categoria_contable, tipo_movimiento, monto_base_usd,
                   COALESCE(proveedor, 'Granja Principal'), frecuencia, dia_pago,
                   COALESCE(distribuir_en_fechas, TRUE), dia_semana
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
            frecuencia = r.GetString(7);
            diaPago = r.GetInt32(8);
            distribuirEnFechas = r.GetBoolean(9);
            diaSemana = r.IsDBNull(10) ? null : r.GetInt32(10);
        }

        var fechasPago = CalcularFechasPagoCalendario(fecha, frecuencia, diaPago, diaSemana);
        if (fechasPago.Count > 1 && distribuirEnFechas)
        {
            var cuotas = DistribuirMontoEnCuotas(montoUsd, fechasPago.Count);
            int asentados = 0;
            for (int i = 0; i < fechasPago.Count; i++)
            {
                var okCuota = await RegistrarGastoOperativoAsync(
                    loteId, ccId, tipoMov, cuotas[i],
                    $"[Fijo {fecha:yyyy-MM} · Cuota {i + 1}/{fechasPago.Count}] {nombre}", proveedor, fechasPago[i],
                    naturalezaGasto: "fijo", categoriaContable: categoria, esPlanificado: true,
                    numeroFactura: null, plantillaFijaId: plantillaId);
                if (okCuota) asentados++;
            }
            if (asentados == 0) return (false, "No se pudo asentar ninguna cuota del gasto fijo.");
        }
        else if (fechasPago.Count > 1)
        {
            int asentados = 0;
            for (int i = 0; i < fechasPago.Count; i++)
            {
                var okPago = await RegistrarGastoOperativoAsync(
                    loteId, ccId, tipoMov, montoUsd,
                    $"[Fijo {fecha:yyyy-MM} · Pago {i + 1}/{fechasPago.Count}] {nombre}", proveedor, fechasPago[i],
                    naturalezaGasto: "fijo", categoriaContable: categoria, esPlanificado: true,
                    numeroFactura: null, plantillaFijaId: plantillaId);
                if (okPago) asentados++;
            }
            if (asentados == 0) return (false, "No se pudo asentar el gasto fijo.");
        }
        else
        {
            var fechaEf = fechasPago.Count == 1 ? fechasPago[0] : fecha;
            var ok = await RegistrarGastoOperativoAsync(
                loteId, ccId, tipoMov, montoUsd,
                $"[Fijo {fecha:yyyy-MM}] {nombre}", proveedor, fechaEf,
                naturalezaGasto: "fijo", categoriaContable: categoria, esPlanificado: true,
                numeroFactura: null, plantillaFijaId: plantillaId);
            if (!ok) return (false, "No se pudo asentar el gasto fijo.");
        }

        await using (var cmdUp = new NpgsqlCommand(
            "UPDATE gastos_fijos_plantillas SET ultimo_mes_aplicado = @mes WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("mes", fecha.ToString("yyyy-MM"));
            cmdUp.Parameters.AddWithValue("id", plantillaId);
            await cmdUp.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        var fechasTxt = string.Join(", ", fechasPago.Select(f => f.ToString("dd/MM")));
        return (true, fechasPago.Count > 1
            ? $"Gasto fijo '{nombre}' asentado en {fechasPago.Count} fechas del calendario ({fechasTxt})."
            : $"Gasto fijo '{nombre}' (${montoUsd:N2} USD) asentado para el {fechasTxt}.");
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

    public static string NormalizarPeriodoMes(string? periodoMes)
    {
        if (!string.IsNullOrWhiteSpace(periodoMes)
            && DateTime.TryParseExact(periodoMes.Trim() + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
        {
            return dt.ToString("yyyy-MM");
        }
        return DateTime.Today.ToString("yyyy-MM");
    }

    public async Task<(bool Ok, string Message, int Generadas)> CargarPresupuestoFijosMesAsync(
        string? periodoMes,
        bool soloSiMesVacio = false,
        bool actualizarPendientesDePlantilla = false,
        bool sincronizarAgenda = true,
        bool soloDesdeHoy = false)
    {
        await EnsureBaseEntitiesAsync();
        var mesNorm = NormalizarPeriodoMes(periodoMes);
        var fechaMesRef = DateTime.ParseExact(mesNorm + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        if (soloSiMesVacio)
        {
            await using var cmdCnt = new NpgsqlCommand("SELECT COUNT(*) FROM gastos_fijos_cuotas_mensuales WHERE periodo_mes = @mes;", conn);
            cmdCnt.Parameters.AddWithValue("mes", mesNorm);
            var existing = Convert.ToInt32(await cmdCnt.ExecuteScalarAsync() ?? 0);
            if (existing > 0)
            {
                if (sincronizarAgenda)
                    await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesNorm, asegurarPresupuestoSiVacio: false);
                return (true, $"Presupuesto de {mesNorm} ya cargado.", 0);
            }
        }

        Guid granjaId = DefaultGranjaId;
        await using (var cmdG = new NpgsqlCommand("SELECT id FROM granjas ORDER BY id LIMIT 1;", conn))
        {
            var rG = await cmdG.ExecuteScalarAsync();
            if (rG is Guid gId) granjaId = gId;
        }

        var plantillas = (await GetPlantillasGastosFijosAsync(conn)).Where(p => p.Activo).ToList();
        if (plantillas.Count == 0)
            return (false, "No hay plantillas de gastos fijos activas para cargar al presupuesto mensual.", 0);

        int nuevas = 0;
        foreach (var p in plantillas)
        {
            var fechas = CalcularFechasPagoCalendario(fechaMesRef, p.Frecuencia, p.DiaPago, p.DiaSemana);
            if (fechas.Count == 0) continue;

            var cuotasUsd = (fechas.Count > 1 && p.DistribuirEnFechas)
                ? DistribuirMontoEnCuotas(p.MontoBaseUsd, fechas.Count)
                : Enumerable.Repeat(Math.Round(p.MontoBaseUsd, 2), fechas.Count).ToList();
            var cuotasOrig = (fechas.Count > 1 && p.DistribuirEnFechas)
                ? DistribuirMontoEnCuotas(p.MontoOriginal, fechas.Count)
                : Enumerable.Repeat(Math.Round(p.MontoOriginal, 2), fechas.Count).ToList();

            if (actualizarPendientesDePlantilla)
            {
                var fechaFilterSql = soloDesdeHoy ? "AND fecha_programada >= CURRENT_DATE" : "";
                await using (var cmdDelAgenda = new NpgsqlCommand($@"
                    DELETE FROM tareas_actividades_granja
                    WHERE estado <> 'completada'
                      AND id IN (
                          SELECT tarea_agenda_id FROM gastos_fijos_cuotas_mensuales
                          WHERE plantilla_id = @pid AND periodo_mes = @mes AND estado = 'pendiente'
                            AND numero_cuota > @tot AND tarea_agenda_id IS NOT NULL
                            {fechaFilterSql}
                      );", conn))
                {
                    cmdDelAgenda.Parameters.AddWithValue("pid", p.Id);
                    cmdDelAgenda.Parameters.AddWithValue("mes", mesNorm);
                    cmdDelAgenda.Parameters.AddWithValue("tot", fechas.Count);
                    await cmdDelAgenda.ExecuteNonQueryAsync();
                }

                await using var cmdDelPend = new NpgsqlCommand($@"
                    DELETE FROM gastos_fijos_cuotas_mensuales
                    WHERE plantilla_id = @pid AND periodo_mes = @mes AND estado = 'pendiente'
                      AND numero_cuota > @tot {fechaFilterSql};", conn);
                cmdDelPend.Parameters.AddWithValue("pid", p.Id);
                cmdDelPend.Parameters.AddWithValue("mes", mesNorm);
                cmdDelPend.Parameters.AddWithValue("tot", fechas.Count);
                await cmdDelPend.ExecuteNonQueryAsync();
            }

            for (int i = 0; i < fechas.Count; i++)
            {
                if (soloDesdeHoy && fechas[i].Date < DateTime.Today)
                    continue;

                var sqlUpsert = actualizarPendientesDePlantilla
                    ? $@"
                        INSERT INTO gastos_fijos_cuotas_mensuales (
                            granja_id, plantilla_id, periodo_mes, numero_cuota, total_cuotas,
                            fecha_programada, monto_presupuestado_usd, monto_presupuestado_orig, moneda_original, estado
                        ) VALUES (
                            @granja, @pid, @mes, @num, @tot,
                            @fprog, @usd, @orig, @mon, 'pendiente'
                        )
                        ON CONFLICT (plantilla_id, periodo_mes, numero_cuota) DO UPDATE
                        SET total_cuotas = EXCLUDED.total_cuotas,
                            fecha_programada = EXCLUDED.fecha_programada,
                            monto_presupuestado_usd = EXCLUDED.monto_presupuestado_usd,
                            monto_presupuestado_orig = EXCLUDED.monto_presupuestado_orig,
                            moneda_original = EXCLUDED.moneda_original
                        WHERE gastos_fijos_cuotas_mensuales.estado = 'pendiente'
                          {(soloDesdeHoy ? "AND gastos_fijos_cuotas_mensuales.fecha_programada >= CURRENT_DATE" : "")};"
                    : @"
                        INSERT INTO gastos_fijos_cuotas_mensuales (
                            granja_id, plantilla_id, periodo_mes, numero_cuota, total_cuotas,
                            fecha_programada, monto_presupuestado_usd, monto_presupuestado_orig, moneda_original, estado
                        ) VALUES (
                            @granja, @pid, @mes, @num, @tot,
                            @fprog, @usd, @orig, @mon, 'pendiente'
                        )
                        ON CONFLICT (plantilla_id, periodo_mes, numero_cuota) DO NOTHING;";

                await using var cmdIn = new NpgsqlCommand(sqlUpsert, conn);
                cmdIn.Parameters.AddWithValue("granja", granjaId);
                cmdIn.Parameters.AddWithValue("pid", p.Id);
                cmdIn.Parameters.AddWithValue("mes", mesNorm);
                cmdIn.Parameters.AddWithValue("num", i + 1);
                cmdIn.Parameters.AddWithValue("tot", fechas.Count);
                cmdIn.Parameters.AddWithValue("fprog", fechas[i].Date);
                cmdIn.Parameters.AddWithValue("usd", cuotasUsd[i]);
                cmdIn.Parameters.AddWithValue("orig", cuotasOrig[i]);
                cmdIn.Parameters.AddWithValue("mon", p.MonedaOriginal);
                var aff = await cmdIn.ExecuteNonQueryAsync();
                if (aff > 0) nuevas++;
            }
        }

        if (sincronizarAgenda)
            await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesNorm, asegurarPresupuestoSiVacio: false);

        InvalidarCachesOperativos();
        return (true, nuevas > 0
            ? $"Presupuesto de {mesNorm} actualizado: {nuevas} pago(s) programado(s) y sincronizados en Agenda."
            : $"El presupuesto de {mesNorm} ya se encontraba al día.", nuevas);
    }

    public async Task<Guid?> RegistrarPagoFijoEnAgendaAsync(
        string titulo,
        string descripcion,
        DateTime fechaProgramada,
        string estado = "pendiente",
        string? loteCodigo = null,
        string? observaciones = null,
        NpgsqlConnection? existingConn = null)
    {
        if (string.IsNullOrWhiteSpace(titulo)) return null;
        await EnsureBaseEntitiesAsync();
        bool dispose = existingConn == null;
        var conn = existingConn ?? CreateConnection();
        try
        {
            if (dispose) await conn.OpenAsync();
            Guid granjaId = DefaultGranjaId;
            await using (var cmdG = new NpgsqlCommand("SELECT id FROM granjas ORDER BY id LIMIT 1;", conn))
            {
                var rG = await cmdG.ExecuteScalarAsync();
                if (rG is Guid gId) granjaId = gId;
            }

            var estadoNorm = string.Equals(estado, "completada", StringComparison.OrdinalIgnoreCase) ? "completada" : "pendiente";
            var prio = estadoNorm != "completada" && fechaProgramada.Date <= DateTime.Today ? "alta" : "media";
            var tituloFit = titulo.Trim().Length > 148 ? titulo.Trim()[..148] : titulo.Trim();

            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO tareas_actividades_granja (
                    granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                    fecha_programada, hora_programada, lote_codigo,
                    asignado_a_nombre, asignado_a_rol, completado_por, fecha_completado, observaciones
                ) VALUES (
                    @granja, @tit, @desc, 'Finanzas', @prio, @est,
                    @fprog, '08:00', @lote,
                    'Administrador', 'Administrador', @cpor, @fcomp, @obs
                )
                RETURNING id;", conn);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("tit", tituloFit);
            cmd.Parameters.AddWithValue("desc", descripcion ?? "");
            cmd.Parameters.AddWithValue("prio", prio);
            cmd.Parameters.AddWithValue("est", estadoNorm);
            cmd.Parameters.AddWithValue("fprog", fechaProgramada.Date);
            cmd.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(loteCodigo) || loteCodigo == "Granja General" ? (object)DBNull.Value : loteCodigo.Trim());
            cmd.Parameters.AddWithValue("cpor", estadoNorm == "completada" ? (object)"Administrador" : DBNull.Value);
            cmd.Parameters.Add(new NpgsqlParameter("fcomp", NpgsqlTypes.NpgsqlDbType.TimestampTz)
            {
                Value = estadoNorm == "completada" ? (object)DateTime.UtcNow : DBNull.Value
            });
            cmd.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? (object)DBNull.Value : observaciones.Trim());
            var res = await cmd.ExecuteScalarAsync();
            InvalidarCachesOperativos();
            return res is Guid gid ? gid : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (dispose) await conn.DisposeAsync();
        }
    }

    public async Task SincronizarCuotasFijasEnAgendaMesAsync(
        NpgsqlConnection conn,
        string? periodoMes,
        bool asegurarPresupuestoSiVacio = false)
    {
        var mesNorm = NormalizarPeriodoMes(periodoMes);
        try
        {
            if (asegurarPresupuestoSiVacio)
            {
                await using var cmdCnt = new NpgsqlCommand("SELECT COUNT(*) FROM gastos_fijos_cuotas_mensuales WHERE periodo_mes = @mes;", conn);
                cmdCnt.Parameters.AddWithValue("mes", mesNorm);
                var existing = Convert.ToInt32(await cmdCnt.ExecuteScalarAsync() ?? 0);
                if (existing == 0)
                {
                    await using var cmdPl = new NpgsqlCommand("SELECT COUNT(*) FROM gastos_fijos_plantillas WHERE activo = TRUE;", conn);
                    var actPl = Convert.ToInt32(await cmdPl.ExecuteScalarAsync() ?? 0);
                    if (actPl > 0)
                    {
                        await CargarPresupuestoFijosMesAsync(mesNorm, soloSiMesVacio: true, sincronizarAgenda: false);
                    }
                }
            }

            var cuotas = new List<(Guid CuotaId, Guid GranjaId, string Nombre, string Cat, string Prov, string Freq, string LoteCod, string Periodo, int Num, int Tot, DateTime FechaProg, decimal PresUsd, decimal PresOrig, string MonOrig, string Estado, decimal PagOrig, string Factura, Guid? TareaAgendaId)>();
            await using (var cmdQ = new NpgsqlCommand(@"
                SELECT c.id, c.granja_id, gf.nombre, gf.categoria_contable, COALESCE(gf.proveedor, 'Granja Principal'),
                       gf.frecuencia, COALESCE(l.codigo_lote, ''), c.periodo_mes, c.numero_cuota, c.total_cuotas,
                       c.fecha_programada, c.monto_presupuestado_usd, c.monto_presupuestado_orig, c.moneda_original,
                       c.estado, c.monto_pagado_orig, COALESCE(c.numero_factura, ''), c.tarea_agenda_id
                FROM gastos_fijos_cuotas_mensuales c
                JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
                LEFT JOIN lotes_produccion l ON l.id = gf.lote_id
                WHERE c.periodo_mes = @mes
                ORDER BY c.fecha_programada ASC, gf.nombre ASC, c.numero_cuota ASC;", conn))
            {
                cmdQ.Parameters.AddWithValue("mes", mesNorm);
                await using var r = await cmdQ.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    cuotas.Add((
                        r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4),
                        r.GetString(5), r.GetString(6), r.GetString(7), r.GetInt32(8), r.GetInt32(9),
                        r.GetDateTime(10), r.GetDecimal(11), r.GetDecimal(12), r.GetString(13),
                        r.GetString(14), r.GetDecimal(15), r.GetString(16), r.IsDBNull(17) ? null : r.GetGuid(17)
                    ));
                }
            }

            foreach (var c in cuotas)
            {
                var sym = c.MonOrig == "USD" ? "$ " : "C$ ";
                var freqEtq = (c.Freq ?? "mensual").ToLowerInvariant() switch
                {
                    "semanal" => "Semanal",
                    "quincenal" => "Quincenal",
                    "mensual" => "Mensual",
                    "bimestral" => "Bimestral",
                    "anual" => "Anual",
                    _ => "Fijo"
                };

                var titulo = c.Tot > 1
                    ? $"Pago {freqEtq} ({c.Num}/{c.Tot}): {c.Nombre} — {sym}{c.PresOrig:N2}"
                    : $"Pago {freqEtq}: {c.Nombre} — {sym}{c.PresOrig:N2}";
                if (titulo.Length > 148) titulo = titulo[..148];

                var pagado = string.Equals(c.Estado, "pagado", StringComparison.OrdinalIgnoreCase);
                var descripcion = pagado
                    ? $"[Pago Fijo {c.Periodo} · PAGADO] Cuota {c.Num}/{c.Tot} · Pagado: {sym}{c.PagOrig:N2} vs Presupuestado: {sym}{c.PresOrig:N2} · Cat: {c.Cat} · Proveedor: {c.Prov}" + (string.IsNullOrWhiteSpace(c.Factura) ? "" : $" · Factura: {c.Factura}")
                    : $"[Presupuesto Fijo {c.Periodo}] Cuota {c.Num}/{c.Tot} · Monto dividido: {sym}{c.PresOrig:N2} (${c.PresUsd:N2} USD) · Cat: {c.Cat} · Proveedor: {c.Prov} · Frecuencia: {freqEtq}.";

                var estadoTarea = pagado ? "completada" : "pendiente";
                var prio = !pagado && c.FechaProg.Date <= DateTime.Today ? "alta" : "media";
                var obsMarker = $"CUOTA_FIJA:{c.CuotaId}|{c.Periodo}";
                object loteParam = string.IsNullOrWhiteSpace(c.LoteCod) ? DBNull.Value : c.LoteCod;

                bool updated = false;
                if (c.TareaAgendaId.HasValue)
                {
                    await using var cmdUp = new NpgsqlCommand(@"
                        UPDATE tareas_actividades_granja
                        SET titulo = @tit,
                            descripcion = @desc,
                            prioridad = @prio,
                            estado = @est,
                            fecha_programada = @fprog,
                            lote_codigo = @lote,
                            observaciones = @obs,
                            completado_por = CASE WHEN @est = 'completada' THEN COALESCE(completado_por, 'Administrador') ELSE NULL END,
                            fecha_completado = CASE WHEN @est = 'completada' THEN COALESCE(fecha_completado, NOW()) ELSE NULL END
                        WHERE id = @tid;", conn);
                    cmdUp.Parameters.AddWithValue("tid", c.TareaAgendaId.Value);
                    cmdUp.Parameters.AddWithValue("tit", titulo);
                    cmdUp.Parameters.AddWithValue("desc", descripcion);
                    cmdUp.Parameters.AddWithValue("prio", prio);
                    cmdUp.Parameters.AddWithValue("est", estadoTarea);
                    cmdUp.Parameters.AddWithValue("fprog", c.FechaProg.Date);
                    cmdUp.Parameters.AddWithValue("lote", loteParam);
                    cmdUp.Parameters.AddWithValue("obs", obsMarker);
                    updated = await cmdUp.ExecuteNonQueryAsync() > 0;
                }

                if (!updated)
                {
                    await using var cmdIns = new NpgsqlCommand(@"
                        INSERT INTO tareas_actividades_granja (
                            granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                            fecha_programada, hora_programada, lote_codigo,
                            asignado_a_nombre, asignado_a_rol, completado_por, fecha_completado, observaciones
                        ) VALUES (
                            @granja, @tit, @desc, 'Finanzas', @prio, @est,
                            @fprog, '08:00', @lote,
                            'Administrador', 'Administrador',
                            CASE WHEN @est = 'completada' THEN 'Administrador' ELSE NULL END,
                            CASE WHEN @est = 'completada' THEN NOW() ELSE NULL END,
                            @obs
                        )
                        RETURNING id;", conn);
                    cmdIns.Parameters.AddWithValue("granja", c.GranjaId);
                    cmdIns.Parameters.AddWithValue("tit", titulo);
                    cmdIns.Parameters.AddWithValue("desc", descripcion);
                    cmdIns.Parameters.AddWithValue("prio", prio);
                    cmdIns.Parameters.AddWithValue("est", estadoTarea);
                    cmdIns.Parameters.AddWithValue("fprog", c.FechaProg.Date);
                    cmdIns.Parameters.AddWithValue("lote", loteParam);
                    cmdIns.Parameters.AddWithValue("obs", obsMarker);
                    var resId = await cmdIns.ExecuteScalarAsync();
                    if (resId is Guid newTid)
                    {
                        await using var cmdLink = new NpgsqlCommand(
                            "UPDATE gastos_fijos_cuotas_mensuales SET tarea_agenda_id = @tid WHERE id = @cid;", conn);
                        cmdLink.Parameters.AddWithValue("tid", newTid);
                        cmdLink.Parameters.AddWithValue("cid", c.CuotaId);
                        await cmdLink.ExecuteNonQueryAsync();
                    }
                }
            }
        }
        catch { /* Resiliente */ }
    }

    public async Task<List<GastoFijoCuotaMensualItem>> GetCuotasGastosFijosMesAsync(string? periodoMes, NpgsqlConnection? existingConn = null)
    {
        var list = new List<GastoFijoCuotaMensualItem>();
        var mesNorm = NormalizarPeriodoMes(periodoMes);
        bool dispose = existingConn == null;
        var conn = existingConn ?? CreateConnection();
        try
        {
            if (dispose) await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT c.id, c.plantilla_id, gf.nombre, gf.categoria_contable, gf.tipo_movimiento,
                       gf.centro_costo_id, cc.codigo, cc.nombre,
                       gf.lote_id, COALESCE(l.codigo_lote, 'Granja General'),
                       COALESCE(gf.proveedor, 'Granja Principal'), gf.frecuencia,
                       c.periodo_mes, c.numero_cuota, c.total_cuotas, c.fecha_programada,
                       c.monto_presupuestado_usd, c.monto_presupuestado_orig, c.moneda_original,
                       c.estado, c.fecha_pago_real, c.monto_pagado_usd, c.monto_pagado_orig,
                       COALESCE(c.numero_factura, ''), COALESCE(c.observaciones_pago, ''), c.transaccion_id
                FROM gastos_fijos_cuotas_mensuales c
                JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
                JOIN centros_costo cc ON cc.id = gf.centro_costo_id
                LEFT JOIN lotes_produccion l ON l.id = gf.lote_id
                WHERE c.periodo_mes = @mes
                ORDER BY c.fecha_programada ASC, gf.nombre ASC, c.numero_cuota ASC;", conn);
            cmd.Parameters.AddWithValue("mes", mesNorm);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new GastoFijoCuotaMensualItem
                {
                    Id = r.GetGuid(0),
                    PlantillaId = r.GetGuid(1),
                    PlantillaNombre = r.GetString(2),
                    CategoriaContable = r.GetString(3),
                    TipoMovimiento = r.GetString(4),
                    CentroCostoId = r.GetGuid(5),
                    CentroCostoCodigo = r.GetString(6),
                    CentroCostoNombre = r.GetString(7),
                    LoteId = r.IsDBNull(8) ? null : r.GetGuid(8),
                    LoteCodigo = r.GetString(9),
                    Proveedor = r.GetString(10),
                    Frecuencia = r.GetString(11),
                    PeriodoMes = r.GetString(12),
                    NumeroCuota = r.GetInt32(13),
                    TotalCuotas = r.GetInt32(14),
                    FechaProgramada = r.GetDateTime(15),
                    MontoPresupuestadoUsd = r.GetDecimal(16),
                    MontoPresupuestadoOrig = r.GetDecimal(17),
                    MonedaOriginal = r.GetString(18),
                    Estado = r.GetString(19),
                    FechaPagoReal = r.IsDBNull(20) ? null : r.GetDateTime(20),
                    MontoPagadoUsd = r.GetDecimal(21),
                    MontoPagadoOrig = r.GetDecimal(22),
                    NumeroFactura = r.GetString(23),
                    ObservacionesPago = r.GetString(24),
                    TransaccionId = r.IsDBNull(25) ? null : r.GetGuid(25)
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

    public async Task<(bool Ok, string Message)> ProcesarPagoCuotaFijaAsync(
        Guid cuotaId,
        decimal montoReal,
        string? moneda,
        DateTime fechaPagoReal,
        string? numeroFactura = null,
        string? observaciones = null)
    {
        if (cuotaId == Guid.Empty) return (false, "Cuota de gasto fijo no válida.");
        if (montoReal <= 0) return (false, "El monto real pagado debe ser mayor que cero.");
        if (fechaPagoReal.Date < DateTime.Today && !IsCurrentUserAdmin)
            return (false, "Solo un Administrador puede registrar un pago con fecha de días anteriores.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid plantillaId, ccId;
        Guid? loteId;
        string nombre, categoria, tipoMov, proveedor, periodoMes, monedaQuota, estado;
        int numCuota, totCuotas;
        decimal presUsd, presOrig;

        await using (var cmd = new NpgsqlCommand(@"
            SELECT c.plantilla_id, gf.centro_costo_id, gf.lote_id, gf.nombre, gf.categoria_contable,
                   gf.tipo_movimiento, COALESCE(gf.proveedor, 'Granja Principal'), c.periodo_mes,
                   c.numero_cuota, c.total_cuotas, c.monto_presupuestado_usd, c.monto_presupuestado_orig,
                   c.moneda_original, c.estado
            FROM gastos_fijos_cuotas_mensuales c
            JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
            WHERE c.id = @id LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("id", cuotaId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, "Pago programado no encontrado.");
            plantillaId = r.GetGuid(0);
            ccId = r.GetGuid(1);
            loteId = r.IsDBNull(2) ? null : r.GetGuid(2);
            nombre = r.GetString(3);
            categoria = r.GetString(4);
            tipoMov = r.GetString(5);
            proveedor = r.GetString(6);
            periodoMes = r.GetString(7);
            numCuota = r.GetInt32(8);
            totCuotas = r.GetInt32(9);
            presUsd = r.GetDecimal(10);
            presOrig = r.GetDecimal(11);
            monedaQuota = r.GetString(12);
            estado = r.GetString(13);
        }

        if (string.Equals(estado, "pagado", StringComparison.OrdinalIgnoreCase))
            return (false, "Este pago ya fue procesado anteriormente.");

        const decimal tc = 36.80m;
        var monInput = string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "USD" : "NIO";
        var montoPagadoUsd = monInput == "USD" ? Math.Round(montoReal, 2) : Math.Round(montoReal / tc, 2);
        var montoPagadoEnMonedaQuota = string.Equals(monInput, monedaQuota, StringComparison.OrdinalIgnoreCase)
            ? Math.Round(montoReal, 2)
            : (string.Equals(monedaQuota, "USD", StringComparison.OrdinalIgnoreCase)
                ? montoPagadoUsd
                : Math.Round(montoPagadoUsd * tc, 2));

        var cuotaEtiqueta = totCuotas > 1 ? $" · Cuota {numCuota}/{totCuotas}" : "";
        var difUsd = Math.Round(montoPagadoUsd - presUsd, 2);
        var difTag = difUsd < 0 ? $" [Ahorro ${Math.Abs(difUsd):N2}]" : (difUsd > 0 ? $" [Sobrecosto +${difUsd:N2}]" : " [Exacto]");
        var obsTxt = string.IsNullOrWhiteSpace(observaciones) ? "" : $" · {observaciones.Trim()}";
        var conceptoTx = $"[Fijo {periodoMes}{cuotaEtiqueta}] {nombre}{difTag}{obsTxt}";

        var txId = await RegistrarGastoOperativoConIdAsync(
            loteId, ccId, tipoMov, montoPagadoUsd, conceptoTx, proveedor, fechaPagoReal,
            naturalezaGasto: "fijo", categoriaContable: categoria, esPlanificado: true,
            numeroFactura: numeroFactura, plantillaFijaId: plantillaId);
        if (!txId.HasValue)
            return (false, "No se pudo registrar el movimiento contable del pago.");

        await using (var cmdUp = new NpgsqlCommand(@"
            UPDATE gastos_fijos_cuotas_mensuales
            SET estado = 'pagado',
                fecha_pago_real = @fpago,
                monto_pagado_usd = @usd,
                monto_pagado_orig = @orig,
                numero_factura = @fac,
                observaciones_pago = @obs,
                transaccion_id = @txid
            WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("id", cuotaId);
            cmdUp.Parameters.AddWithValue("fpago", fechaPagoReal.Date);
            cmdUp.Parameters.AddWithValue("usd", montoPagadoUsd);
            cmdUp.Parameters.AddWithValue("orig", montoPagadoEnMonedaQuota);
            cmdUp.Parameters.AddWithValue("fac", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
            cmdUp.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? (object)DBNull.Value : observaciones.Trim());
            cmdUp.Parameters.AddWithValue("txid", txId.Value);
            await cmdUp.ExecuteNonQueryAsync();
        }

        await using (var cmdPl = new NpgsqlCommand(
            "UPDATE gastos_fijos_plantillas SET ultimo_mes_aplicado = @mes WHERE id = @pid;", conn))
        {
            cmdPl.Parameters.AddWithValue("mes", periodoMes);
            cmdPl.Parameters.AddWithValue("pid", plantillaId);
            await cmdPl.ExecuteNonQueryAsync();
        }

        await SincronizarCuotasFijasEnAgendaMesAsync(conn, periodoMes, asegurarPresupuestoSiVacio: false);

        InvalidarCachesOperativos();
        var difOrig = Math.Round(montoPagadoEnMonedaQuota - presOrig, 2);
        var symQ = monedaQuota == "USD" ? "$ " : "C$ ";
        var compMsg = difOrig < 0
            ? $"Ahorro de {symQ}{Math.Abs(difOrig):N2} frente a lo presupuestado ({symQ}{presOrig:N2})."
            : (difOrig > 0
                ? $"Se gastó {symQ}{difOrig:N2} MÁS de lo presupuestado ({symQ}{presOrig:N2})."
                : "Exactamente igual al presupuesto estimado.");
        return (true, $"Pago '{nombre}' ({numCuota}/{totCuotas}) procesado por {symQ}{montoPagadoEnMonedaQuota:N2}. {compMsg}");
    }

    public async Task<(bool Ok, string Message)> RevertirPagoCuotaFijaAsync(Guid cuotaId)
    {
        if (cuotaId == Guid.Empty) return (false, "Identificador de cuota inválido.");
        await EnsureBaseEntitiesAsync();
        bool esAdmin = IsCurrentUserAdmin;
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? txId = null;
        string nombre = "";
        string periodoMes = "";
        DateTime fechaProg = DateTime.Today;
        DateTime? fechaPagoReal = null;
        await using (var cmd = new NpgsqlCommand(@"
            SELECT c.transaccion_id, gf.nombre, c.periodo_mes, c.fecha_programada, c.fecha_pago_real
            FROM gastos_fijos_cuotas_mensuales c
            JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
            WHERE c.id = @id LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("id", cuotaId);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, "Cuota no encontrada.");
            txId = r.IsDBNull(0) ? null : r.GetGuid(0);
            nombre = r.GetString(1);
            periodoMes = r.GetString(2);
            fechaProg = r.GetDateTime(3);
            fechaPagoReal = r.IsDBNull(4) ? null : r.GetDateTime(4);
        }

        if ((fechaPagoReal ?? fechaProg).Date < DateTime.Today && !esAdmin)
            return (false, "No se puede revertir un pago de días anteriores. Solo un Administrador puede modificar registros históricos.");

        if (txId.HasValue)
        {
            var resDel = await EliminarGastoOperativoConResultadoAsync(txId.Value, esAdminOverride: esAdmin);
            if (!resDel.Ok) return resDel;
        }

        await using (var cmdUp = new NpgsqlCommand(@"
            UPDATE gastos_fijos_cuotas_mensuales
            SET estado = 'pendiente',
                fecha_pago_real = NULL,
                monto_pagado_usd = 0,
                monto_pagado_orig = 0,
                numero_factura = NULL,
                observaciones_pago = NULL,
                transaccion_id = NULL
            WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("id", cuotaId);
            await cmdUp.ExecuteNonQueryAsync();
        }

        if (!string.IsNullOrWhiteSpace(periodoMes))
            await SincronizarCuotasFijasEnAgendaMesAsync(conn, periodoMes, asegurarPresupuestoSiVacio: false);

        InvalidarCachesOperativos();
        return (true, $"Pago de '{nombre}' revertido a estado Pendiente (y anulado del Libro Diario).");
    }

    public async Task<(bool Ok, string Message)> ActualizarCuotaFijaAsync(
        Guid cuotaId,
        DateTime fechaProgramada,
        decimal montoPresupuestado,
        string? moneda,
        decimal? montoPagadoReal = null,
        DateTime? fechaPagoReal = null,
        string? numeroFactura = null,
        string? observaciones = null)
    {
        if (cuotaId == Guid.Empty) return (false, "Identificador de cuota inválido.");
        if (montoPresupuestado <= 0) return (false, "El monto presupuestado debe ser mayor que cero.");

        await EnsureBaseEntitiesAsync();
        bool esAdmin = IsCurrentUserAdmin;
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? txId;
        string nombre, periodoMes, estado;
        DateTime oldFechaProg;
        DateTime? oldFechaPago;
        await using (var cmdGet = new NpgsqlCommand(@"
            SELECT c.transaccion_id, gf.nombre, c.periodo_mes, c.estado, c.fecha_programada, c.fecha_pago_real
            FROM gastos_fijos_cuotas_mensuales c
            JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
            WHERE c.id = @id LIMIT 1;", conn))
        {
            cmdGet.Parameters.AddWithValue("id", cuotaId);
            await using var r = await cmdGet.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, "Cuota programada no encontrada.");
            txId = r.IsDBNull(0) ? null : r.GetGuid(0);
            nombre = r.GetString(1);
            periodoMes = r.GetString(2);
            estado = r.GetString(3);
            oldFechaProg = r.GetDateTime(4);
            oldFechaPago = r.IsDBNull(5) ? null : r.GetDateTime(5);
        }

        bool esPagado = string.Equals(estado, "pagado", StringComparison.OrdinalIgnoreCase);
        DateTime fechaRefExistente = esPagado ? (oldFechaPago ?? oldFechaProg) : oldFechaProg;
        bool tocaHistorico = fechaRefExistente.Date < DateTime.Today
            || fechaProgramada.Date < DateTime.Today
            || (esPagado && fechaPagoReal.HasValue && fechaPagoReal.Value.Date < DateTime.Today);

        if (tocaHistorico && !esAdmin)
            return (false, "No se pueden editar cuotas o pagos de días anteriores al día de hoy. Solo un Administrador puede modificar registros históricos.");

        const decimal tc = 36.80m;
        var monClean = string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "USD" : "NIO";
        var presUsd = monClean == "USD" ? Math.Round(montoPresupuestado, 2) : Math.Round(montoPresupuestado / tc, 2);
        var presOrig = Math.Round(montoPresupuestado, 2);

        decimal? pagUsd = null;
        decimal? pagOrig = null;
        DateTime? fPagoEf = esPagado ? (fechaPagoReal ?? oldFechaPago ?? fechaProgramada).Date : null;
        if (esPagado && montoPagadoReal.HasValue && montoPagadoReal.Value > 0)
        {
            pagOrig = Math.Round(montoPagadoReal.Value, 2);
            pagUsd = monClean == "USD" ? pagOrig.Value : Math.Round(pagOrig.Value / tc, 2);
        }

        await using (var cmdUp = new NpgsqlCommand(@"
            UPDATE gastos_fijos_cuotas_mensuales
            SET fecha_programada = @fprog,
                moneda_original = @mon,
                monto_presupuestado_usd = @pusd,
                monto_presupuestado_orig = @porig,
                fecha_pago_real = CASE WHEN estado = 'pagado' THEN COALESCE(@fpago, fecha_pago_real) ELSE fecha_pago_real END,
                monto_pagado_usd = CASE WHEN estado = 'pagado' AND @mpusd IS NOT NULL THEN @mpusd ELSE monto_pagado_usd END,
                monto_pagado_orig = CASE WHEN estado = 'pagado' AND @mporig IS NOT NULL THEN @mporig ELSE monto_pagado_orig END,
                numero_factura = CASE WHEN estado = 'pagado' THEN @fac ELSE numero_factura END,
                observaciones_pago = CASE WHEN estado = 'pagado' THEN @obs ELSE observaciones_pago END
            WHERE id = @id;", conn))
        {
            cmdUp.Parameters.AddWithValue("id", cuotaId);
            cmdUp.Parameters.AddWithValue("fprog", fechaProgramada.Date);
            cmdUp.Parameters.AddWithValue("mon", monClean);
            cmdUp.Parameters.AddWithValue("pusd", presUsd);
            cmdUp.Parameters.AddWithValue("porig", presOrig);
            cmdUp.Parameters.Add(new NpgsqlParameter("fpago", NpgsqlTypes.NpgsqlDbType.Date) { Value = fPagoEf.HasValue ? (object)fPagoEf.Value : DBNull.Value });
            cmdUp.Parameters.Add(new NpgsqlParameter("mpusd", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = pagUsd.HasValue ? (object)pagUsd.Value : DBNull.Value });
            cmdUp.Parameters.Add(new NpgsqlParameter("mporig", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = pagOrig.HasValue ? (object)pagOrig.Value : DBNull.Value });
            cmdUp.Parameters.AddWithValue("fac", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
            cmdUp.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? (object)DBNull.Value : observaciones.Trim());
            await cmdUp.ExecuteNonQueryAsync();
        }

        // Si ya estaba pagado y ligado a una transacción contable, reflejar el cambio en Libro Diario y presupuesto
        if (esPagado && txId.HasValue && pagOrig.HasValue && pagOrig.Value > 0 && fPagoEf.HasValue)
        {
            Guid? txLoteId = null;
            Guid txCcId = Guid.Empty;
            string txConc = nombre, txProv = "Granja Principal", txCat = "Servicios Básicos", txTipo = "gasto_fijo_granja";
            bool txPlan = true;
            bool txFound = false;

            await using (var cmdTx = new NpgsqlCommand(@"
                SELECT lote_id, centro_costo_id, COALESCE(concepto_detalle, ''), COALESCE(proveedor_beneficiario, 'Granja Principal'),
                       COALESCE(categoria_contable, 'Servicios Básicos'), COALESCE(es_planificado, TRUE), COALESCE(tipo_movimiento, 'gasto_fijo_granja')
                FROM gastos_operativos_transacciones WHERE id = @tid LIMIT 1;", conn))
            {
                cmdTx.Parameters.AddWithValue("tid", txId.Value);
                await using var rTx = await cmdTx.ExecuteReaderAsync();
                if (await rTx.ReadAsync())
                {
                    txFound = true;
                    txLoteId = rTx.IsDBNull(0) ? null : rTx.GetGuid(0);
                    txCcId = rTx.GetGuid(1);
                    txConc = string.IsNullOrWhiteSpace(rTx.GetString(2)) ? nombre : rTx.GetString(2);
                    txProv = rTx.GetString(3);
                    txCat = rTx.GetString(4);
                    txPlan = rTx.GetBoolean(5);
                    txTipo = rTx.GetString(6);
                }
            }

            if (txFound && txCcId != Guid.Empty)
            {
                await ActualizarGastoOperativoAsync(
                    txId.Value, txLoteId, txCcId, fPagoEf.Value, pagOrig.Value, monClean,
                    txConc, txProv, "fijo", txCat, txPlan, numeroFactura, txTipo, esAdminOverride: esAdmin);
            }
        }

        await using (var cmdAud = new NpgsqlCommand(@"
            INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
            VALUES (@uid, @acc, 'gastos_fijos_cuotas_mensuales', @det);", conn))
        {
            cmdAud.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmdAud.Parameters.AddWithValue("acc", tocaHistorico ? "CUOTA_FIJA_HISTORICA_EDITADA_ADMIN" : "CUOTA_FIJA_EDITADA");
            cmdAud.Parameters.AddWithValue("det", $"cuota_id={cuotaId}; nombre={nombre}; fprog={fechaProgramada:yyyy-MM-dd}; pres_usd={presUsd}; pag_usd={pagUsd}");
            await cmdAud.ExecuteNonQueryAsync();
        }

        await SincronizarCuotasFijasEnAgendaMesAsync(conn, periodoMes, asegurarPresupuestoSiVacio: false);
        InvalidarCachesOperativos();
        return (true, tocaHistorico
            ? $"Cuota histórica de '{nombre}' actualizada por Administrador y registrada en auditoría."
            : $"Cuota de '{nombre}' actualizada correctamente.");
    }

    public async Task<(bool Ok, string Message)> EliminarCuotaFijaAsync(Guid cuotaId)
    {
        if (cuotaId == Guid.Empty) return (false, "Identificador de cuota inválido.");
        await EnsureBaseEntitiesAsync();
        bool esAdmin = IsCurrentUserAdmin;

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? txId, tareaId;
        string nombre, periodoMes, estado;
        DateTime fechaProg;
        DateTime? fechaPago;
        await using (var cmdGet = new NpgsqlCommand(@"
            SELECT c.transaccion_id, c.tarea_agenda_id, gf.nombre, c.periodo_mes, c.estado, c.fecha_programada, c.fecha_pago_real
            FROM gastos_fijos_cuotas_mensuales c
            JOIN gastos_fijos_plantillas gf ON gf.id = c.plantilla_id
            WHERE c.id = @id LIMIT 1;", conn))
        {
            cmdGet.Parameters.AddWithValue("id", cuotaId);
            await using var r = await cmdGet.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return (false, "Cuota programada no encontrada.");
            txId = r.IsDBNull(0) ? null : r.GetGuid(0);
            tareaId = r.IsDBNull(1) ? null : r.GetGuid(1);
            nombre = r.GetString(2);
            periodoMes = r.GetString(3);
            estado = r.GetString(4);
            fechaProg = r.GetDateTime(5);
            fechaPago = r.IsDBNull(6) ? null : r.GetDateTime(6);
        }

        bool esPagado = string.Equals(estado, "pagado", StringComparison.OrdinalIgnoreCase);
        DateTime fechaRef = esPagado ? (fechaPago ?? fechaProg) : fechaProg;
        bool esHistorico = fechaRef.Date < DateTime.Today;
        if (esHistorico && !esAdmin)
            return (false, "No se pueden eliminar cuotas o pagos de días anteriores al día de hoy. Solo un Administrador puede anular registros históricos.");

        if (txId.HasValue)
        {
            var resTx = await EliminarGastoOperativoConResultadoAsync(txId.Value, esAdminOverride: esAdmin);
            if (!resTx.Ok) return resTx;
        }

        if (tareaId.HasValue)
        {
            await using var cmdDelAg = new NpgsqlCommand(
                "DELETE FROM tareas_actividades_granja WHERE id = @tid;", conn);
            cmdDelAg.Parameters.AddWithValue("tid", tareaId.Value);
            await cmdDelAg.ExecuteNonQueryAsync();
        }

        await using (var cmdDel = new NpgsqlCommand("DELETE FROM gastos_fijos_cuotas_mensuales WHERE id = @id;", conn))
        {
            cmdDel.Parameters.AddWithValue("id", cuotaId);
            await cmdDel.ExecuteNonQueryAsync();
        }

        await using (var cmdAud = new NpgsqlCommand(@"
            INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
            VALUES (@uid, @acc, 'gastos_fijos_cuotas_mensuales', @det);", conn))
        {
            cmdAud.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmdAud.Parameters.AddWithValue("acc", esHistorico ? "CUOTA_FIJA_HISTORICA_ELIMINADA_ADMIN" : "CUOTA_FIJA_ELIMINADA");
            cmdAud.Parameters.AddWithValue("det", $"cuota_id={cuotaId}; nombre={nombre}; periodo={periodoMes}; fecha={fechaRef:yyyy-MM-dd}");
            await cmdAud.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return (true, $"Cuota programada '{nombre}' eliminada correctamente" + (txId.HasValue ? " (incluyendo su asiento en Libro Diario)." : "."));
    }

    public async Task<(bool Ok, string Message)> ProcesarTodasCuotasPendientesMesAsync(string? periodoMes)
    {
        var mesNorm = NormalizarPeriodoMes(periodoMes);
        await CargarPresupuestoFijosMesAsync(mesNorm, soloSiMesVacio: true);
        var pendientes = (await GetCuotasGastosFijosMesAsync(mesNorm))
            .Where(c => c.Estado == "pendiente")
            .ToList();

        if (pendientes.Count == 0)
            return (true, $"No hay pagos pendientes por procesar en {mesNorm}.");

        int okCount = 0;
        foreach (var c in pendientes)
        {
            var res = await ProcesarPagoCuotaFijaAsync(
                c.Id,
                c.MontoPresupuestadoOrig,
                c.MonedaOriginal,
                c.FechaProgramada,
                observaciones: "Procesado en lote según presupuesto");
            if (res.Ok) okCount++;
        }

        return (true, $"Se procesaron {okCount} pago(s) pendientes del mes {mesNorm} según presupuesto.");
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
    public bool SincronizarPadronCerdos { get; set; } = true;
    public string? OrigenApartado { get; set; }
    public DateTime? FechaApartado { get; set; }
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
    public List<CompraLoteOptionItem> LotesActivos { get; set; } = new();
    public List<CompraInsumoOptionItem> AlimentosDisponibles { get; set; } = new();
    public List<string> LineasGeneticas { get; set; } = new();
    public List<string> ProveedoresNombres { get; set; } = new();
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
    public decimal DensidadM2PorCerdo => OcupacionReal > 0 ? Math.Round(AreaM2 / OcupacionReal, 2) : 0m;
    public decimal PesoPromedioKg { get; set; }
    public decimal PesoTotalKg { get; set; }
    public int EdadPromedioDias { get; set; }
    public string FormulaAlimentoRec { get; set; } = "";
    public decimal AlimentoDiarioRecKg { get; set; }
    public decimal AlimentoSemanalRecKg { get; set; }
    public decimal AlimentoMensualRecKg { get; set; }
    public int TomasAlDiaRec { get; set; }
    public decimal CantidadPorTomaRecKg { get; set; }
    public string HorariosSugeridosRec { get; set; } = "";
    public decimal AlimentoConsumidoHoyKg { get; set; }
    public decimal AlimentoConsumido7DiasKg { get; set; }
    public decimal AlimentoPromedioDiarioReal7DiasKg => Math.Round(AlimentoConsumido7DiasKg / 7m, 2);
    public decimal VariacionConsumoHoyPct => AlimentoDiarioRecKg > 0 ? Math.Round((AlimentoConsumidoHoyKg - AlimentoDiarioRecKg) * 100m / AlimentoDiarioRecKg, 1) : 0m;
    public DateTime? UltimoRegistroAlimento { get; set; }
    public Guid? LotePrincipalId { get; set; }
    public List<string> LotesPresentes { get; set; } = new();
    public List<CerdoEnJaulaStatsItem> Cerdos { get; set; } = new();

    public decimal PesoPromedioLb => Math.Round(PesoPromedioKg * 2.20462m, 1);
    public decimal PesoTotalLb => Math.Round(PesoTotalKg * 2.20462m, 1);
    public decimal AlimentoDiarioRecLb => Math.Round(AlimentoDiarioRecKg * 2.20462m, 2);
    public decimal AlimentoSemanalRecLb => Math.Round(AlimentoSemanalRecKg * 2.20462m, 1);
    public decimal AlimentoMensualRecLb => Math.Round(AlimentoMensualRecKg * 2.20462m, 1);
    public decimal CantidadPorTomaRecLb => Math.Round(CantidadPorTomaRecKg * 2.20462m, 2);
    public decimal AlimentoConsumidoHoyLb => Math.Round(AlimentoConsumidoHoyKg * 2.20462m, 2);
    public decimal AlimentoConsumido7DiasLb => Math.Round(AlimentoConsumido7DiasKg * 2.20462m, 1);
    public decimal AlimentoPromedioDiarioReal7DiasLb => Math.Round(AlimentoPromedioDiarioReal7DiasKg * 2.20462m, 2);

    public string PropositoGrupo { get; set; } = "engorde";
    public string PropositoGrupoLabel { get; set; } = "Engorde / Carne";
    public int EdadMetaPromedioDias { get; set; } = 154;
    public int DiasRestantesMetaPromedio { get; set; }
    public int ProgresoMetaGrupoPct { get; set; }
    public DateTime? FechaMetaGrupoEstimada { get; set; }
    public decimal PesoMetaPromedioKg { get; set; } = 105m;
    public decimal PesoMetaPromedioLb => Math.Round(PesoMetaPromedioKg * 2.20462m, 1);
    public decimal AlimentoRestanteMetaKg { get; set; }
    public decimal AlimentoRestanteMetaLb => Math.Round(AlimentoRestanteMetaKg * 2.20462m, 1);
    public decimal AlimentoRestanteMetaQq => Math.Round(AlimentoRestanteMetaKg / 45.3592m, 1);
    public string AlimentoInventarioSugerido { get; set; } = "";
}

public class CerdoEnJaulaStatsItem
{
    public Guid Id { get; set; }
    public string Crotal { get; set; } = "";
    public string Sexo { get; set; } = "M";
    public int EdadDias { get; set; }
    public decimal PesoActualKg { get; set; }
    public string EtapaActual { get; set; } = "";
    public string LineaGenetica { get; set; } = "";
    public Guid? LoteId { get; set; }
    public string LoteCodigo { get; set; } = "";
    public string OrigenIngreso { get; set; } = "nacimiento_granja";
    public string FinProductivo { get; set; } = "engorde";
    public string FinProductivoLabel => FinProductivo == "reproduccion" ? "Reproducción / Cría" : "Engorde / Carne";
    public int EdadMetaDias { get; set; } = 154;
    public int DiasRestantesMeta => Math.Max(0, EdadMetaDias - EdadDias);
    public int ProgresoMetaPct => EdadMetaDias > 0 ? Math.Clamp((int)Math.Round(EdadDias * 100.0 / EdadMetaDias), 0, 100) : 100;
    public decimal PesoMetaKg { get; set; } = 105m;
    public decimal PesoMetaLb => Math.Round(PesoMetaKg * 2.20462m, 1);
    public decimal PesoActualLb => Math.Round(PesoActualKg * 2.20462m, 1);
    public string AlimentoFormula { get; set; } = "";
    public decimal ConsumoDiarioRecKg { get; set; }
    public decimal ConsumoDiarioRecLb => Math.Round(ConsumoDiarioRecKg * 2.20462m, 2);
    public int TomasAlDia { get; set; }
    public decimal CantidadPorTomaKg { get; set; }
    public string HorariosSugeridos { get; set; } = "";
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

public class DistribucionJaulaIngresoItem
{
    public Guid JaulaCorralId { get; set; }
    public int CantidadHembras { get; set; }
    public int CantidadMachos { get; set; }
}

public class DistribucionEtapaEdadItem
{
    public string Etapa { get; set; } = "";
    public int EdadDias { get; set; } = 30;
    public decimal PesoPromedioKg { get; set; } = 0m;
    public Guid? JaulaCorralId { get; set; }
    public int CantidadHembras { get; set; }
    public int CantidadMachos { get; set; }
}

public class RegistroLoteCerdosJaulaInput
{
    public Guid? JaulaCorralId { get; set; }
    public string? JaulaCodigo { get; set; }
    public Guid? LoteId { get; set; }
    public string? LoteCodigo { get; set; }
    public bool CrearLoteNuevo { get; set; } = false;
    public int Cantidad { get; set; } = 10;
    public int? CantidadHembras { get; set; }
    public int? CantidadMachos { get; set; }
    public string TipoMacho { get; set; } = "Macho";
    public string? DistribucionJaulasJson { get; set; }
    public string? DistribucionEtapasJson { get; set; }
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
    public string? MadreCrotal { get; set; }
    public string? PadreCodigo { get; set; }
    public string? MadreRaza { get; set; }
    public string? PadreRaza { get; set; }
    public string? NumeroCamada { get; set; }
    public decimal? PesoNacimientoKg { get; set; }
    public DateTime? FechaDestete { get; set; }
    public string? FinProductivo { get; set; }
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
    public bool DistribuirEnFechas { get; set; } = true;
    public int? DiaSemana { get; set; }
    public decimal MontoBaseUsd { get; set; }
    public string MonedaOriginal { get; set; } = "NIO";
    public decimal MontoOriginal { get; set; }
    public string Proveedor { get; set; } = "";
    public string Observaciones { get; set; } = "";
    public bool Activo { get; set; } = true;
    public string UltimoMesAplicado { get; set; } = "";
    public decimal PresupuestadoMesUsd { get; set; }
    public decimal PagadoMesUsd { get; set; }
    public decimal PendienteMesUsd { get; set; }
    public decimal PresupuestadoPagadasMesUsd { get; set; }
    public int CuotasMesTotal { get; set; }
    public int CuotasMesPagadas { get; set; }
    public decimal DiferenciaPagadasMesUsd => Math.Round(PagadoMesUsd - PresupuestadoPagadasMesUsd, 2);
    public decimal ProyeccionCierreMesUsd => Math.Round((PagadoMesUsd + PendienteMesUsd) - PresupuestadoMesUsd, 2);
}

public class GastoFijoCuotaMensualItem
{
    public Guid Id { get; set; }
    public Guid PlantillaId { get; set; }
    public string PlantillaNombre { get; set; } = "";
    public string CategoriaContable { get; set; } = "";
    public string TipoMovimiento { get; set; } = "servicio_basico";
    public Guid CentroCostoId { get; set; }
    public string CentroCostoCodigo { get; set; } = "";
    public string CentroCostoNombre { get; set; } = "";
    public Guid? LoteId { get; set; }
    public string LoteCodigo { get; set; } = "Granja General";
    public string Proveedor { get; set; } = "Granja Principal";
    public string Frecuencia { get; set; } = "mensual";
    public string PeriodoMes { get; set; } = "";
    public int NumeroCuota { get; set; } = 1;
    public int TotalCuotas { get; set; } = 1;
    public DateTime FechaProgramada { get; set; }
    public decimal MontoPresupuestadoUsd { get; set; }
    public decimal MontoPresupuestadoOrig { get; set; }
    public string MonedaOriginal { get; set; } = "NIO";
    public string Estado { get; set; } = "pendiente";
    public DateTime? FechaPagoReal { get; set; }
    public decimal MontoPagadoUsd { get; set; }
    public decimal MontoPagadoOrig { get; set; }
    public string NumeroFactura { get; set; } = "";
    public string ObservacionesPago { get; set; } = "";
    public Guid? TransaccionId { get; set; }

    public decimal DiferenciaUsd => Estado == "pagado" ? Math.Round(MontoPagadoUsd - MontoPresupuestadoUsd, 2) : 0m;
    public decimal DiferenciaOrig => Estado == "pagado" ? Math.Round(MontoPagadoOrig - MontoPresupuestadoOrig, 2) : 0m;
    public bool EsVencida => Estado == "pendiente" && FechaProgramada.Date < DateTime.Today;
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
    public bool DistribuirEnFechas { get; set; } = true;
    public int? DiaSemana { get; set; }
    public string MonedaOriginal { get; set; } = "NIO";
    public decimal MontoOriginal { get; set; }
    public string? Proveedor { get; set; }
    public string? Observaciones { get; set; }
    public bool Activo { get; set; } = true;
    public bool AplicarAPendientesPasadas { get; set; } = false;
}
