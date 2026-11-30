using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using WEB.Security;

namespace WEB.Services;

public partial class AgroPigDataService
{
    private const decimal LbsPorKg = 2.20462m;
    private const decimal TasaCambioOficial = 36.80m;

    // =========================================================================
    // 11. VENTAS & LIQUIDACIONES (liquidaciones_ventas)
    // =========================================================================

    public async Task<VentasPageViewModel> GetVentasPageDataAsync(string? loteFiltro = null, DateTime? desde = null, DateTime? hasta = null)
    {
        await EnsureBaseEntitiesAsync();
        var vm = new VentasPageViewModel();

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Lotes activos disponibles para venta
        await using (var cmdL = new NpgsqlCommand(@"
            SELECT l.id, l.codigo_lote,
                   COALESCE(l.etapa_zootecnica, l.fase_actual, 'engorde_intensivo'),
                   COALESCE(gn.nombre, 'Sin galpón'),
                   GREATEST(COALESCE(l.cantidad_actual_cabezas, l.cantidad_actual, 0), 0),
                   COALESCE(l.peso_promedio_actual_kg, l.peso_promedio_entrada_kg, 0),
                   COALESCE(l.costo_acumulado_usd, 0)
            FROM lotes_produccion l
            LEFT JOIN galpones_naves gn ON gn.id = l.galpon_id
            WHERE l.estado = 'activo'
            ORDER BY l.fecha_inicio DESC, l.codigo_lote;", conn))
        await using (var rL = await cmdL.ExecuteReaderAsync())
        {
            while (await rL.ReadAsync())
            {
                vm.LotesActivos.Add(new LoteDisponibleVentaItem
                {
                    Id = rL.GetGuid(0),
                    CodigoLote = rL.GetString(1),
                    Etapa = rL.GetString(2),
                    GalponNombre = rL.GetString(3),
                    CabezasActuales = rL.GetInt32(4),
                    PesoPromedioKg = rL.GetDecimal(5),
                    CostoAcumuladoUsd = rL.GetDecimal(6)
                });
            }
        }

        // 2. Todos los lotes para filtro
        await using (var cmdAllL = new NpgsqlCommand("SELECT DISTINCT codigo_lote FROM lotes_produccion ORDER BY codigo_lote;", conn))
        await using (var rAll = await cmdAllL.ExecuteReaderAsync())
        {
            while (await rAll.ReadAsync())
                vm.LotesFiltro.Add(rAll.GetString(0));
        }

        // 3. Liquidaciones registradas
        var sbSql = new StringBuilder(@"
            SELECT lv.id,
                   lv.lote_id,
                   COALESCE(l.codigo_lote, 'Lote'),
                   COALESCE(lv.fecha_venta, lv.fecha_liquidacion, CURRENT_DATE),
                   COALESCE(lv.cliente_comprador, lv.comprador_frigorifico, 'Comprador'),
                   COALESCE(NULLIF(lv.cantidad_cabezas, 0), lv.cabezas_vendidas, 0),
                   COALESCE(NULLIF(lv.peso_total_kg, 0), lv.peso_en_pie_total_kg, 0),
                   COALESCE(NULLIF(lv.precio_kg_usd, 0), lv.precio_por_kg_en_pie_usd, 0),
                   COALESCE(NULLIF(lv.monto_bruto_usd, 0), lv.ingreso_bruto_total_usd, 0),
                   COALESCE(lv.descuentos_transporte_usd, 0),
                   COALESCE(lv.ingreso_neto_usd, COALESCE(NULLIF(lv.monto_bruto_usd, 0), lv.ingreso_bruto_total_usd, 0) - COALESCE(lv.descuentos_transporte_usd, 0)),
                   COALESCE(lv.costo_total_producido_usd, 0),
                   COALESCE(lv.margen_bruto_usd, 0),
                   lv.rendimiento_canal_pct,
                   COALESCE(lv.moneda_original, 'USD'),
                   COALESCE(lv.precio_original_unitario, COALESCE(NULLIF(lv.precio_kg_usd, 0), lv.precio_por_kg_en_pie_usd, 0)),
                   COALESCE(lv.unidad_peso_venta, 'kg'),
                   COALESCE(lv.observaciones, '')
            FROM liquidaciones_ventas lv
            LEFT JOIN lotes_produccion l ON l.id = lv.lote_id
            WHERE 1=1 ");

        if (!string.IsNullOrWhiteSpace(loteFiltro) && loteFiltro != "TODOS")
            sbSql.Append(" AND l.codigo_lote = @loteFiltro ");
        if (desde.HasValue)
            sbSql.Append(" AND COALESCE(lv.fecha_venta, lv.fecha_liquidacion) >= @desde ");
        if (hasta.HasValue)
            sbSql.Append(" AND COALESCE(lv.fecha_venta, lv.fecha_liquidacion) <= @hasta ");
        sbSql.Append(" ORDER BY COALESCE(lv.fecha_venta, lv.fecha_liquidacion) DESC, lv.created_at DESC;");

        await using (var cmdV = new NpgsqlCommand(sbSql.ToString(), conn))
        {
            if (!string.IsNullOrWhiteSpace(loteFiltro) && loteFiltro != "TODOS")
                cmdV.Parameters.AddWithValue("loteFiltro", loteFiltro.Trim());
            if (desde.HasValue)
                cmdV.Parameters.AddWithValue("desde", desde.Value.Date);
            if (hasta.HasValue)
                cmdV.Parameters.AddWithValue("hasta", hasta.Value.Date);

            await using var rV = await cmdV.ExecuteReaderAsync();
            while (await rV.ReadAsync())
            {
                var item = new LiquidacionVentaItem
                {
                    Id = rV.GetGuid(0),
                    LoteId = rV.GetGuid(1),
                    CodigoLote = rV.GetString(2),
                    FechaVenta = rV.GetDateTime(3),
                    ClienteComprador = rV.GetString(4),
                    CabezasVendidas = rV.GetInt32(5),
                    PesoTotalKg = rV.GetDecimal(6),
                    PrecioKgUsd = rV.GetDecimal(7),
                    MontoBrutoUsd = rV.GetDecimal(8),
                    DescuentosTransporteUsd = rV.GetDecimal(9),
                    IngresoNetoUsd = rV.GetDecimal(10),
                    CostoTotalProducidoUsd = rV.GetDecimal(11),
                    MargenBrutoUsd = rV.GetDecimal(12),
                    RendimientoCanalPct = rV.IsDBNull(13) ? null : rV.GetDecimal(13),
                    MonedaOriginal = rV.GetString(14),
                    PrecioOriginalUnitario = rV.GetDecimal(15),
                    UnidadPesoVenta = rV.GetString(16),
                    Observaciones = rV.GetString(17)
                };
                vm.Liquidaciones.Add(item);
            }
        }

        vm.TotalCabezasVendidas = vm.Liquidaciones.Sum(x => x.CabezasVendidas);
        vm.TotalKgVendidos = vm.Liquidaciones.Sum(x => x.PesoTotalKg);
        vm.TotalIngresosBrutosUsd = vm.Liquidaciones.Sum(x => x.MontoBrutoUsd);
        vm.TotalDescuentosUsd = vm.Liquidaciones.Sum(x => x.DescuentosTransporteUsd);
        vm.TotalIngresosNetosUsd = vm.Liquidaciones.Sum(x => x.IngresoNetoUsd);
        vm.TotalCostoProducidoUsd = vm.Liquidaciones.Sum(x => x.CostoTotalProducidoUsd);
        vm.TotalMargenBrutoUsd = vm.Liquidaciones.Sum(x => x.MargenBrutoUsd);
        vm.PrecioPromedioKgUsd = vm.TotalKgVendidos > 0
            ? Math.Round(vm.TotalIngresosBrutosUsd / vm.TotalKgVendidos, 2)
            : 0m;

        return vm;
    }

    public async Task<(bool Ok, string Message)> RegistrarLiquidacionVentaAsync(LiquidacionVentaInput input)
    {
        await EnsureBaseEntitiesAsync();
        if (input.CabezasVendidas <= 0 || input.PesoTotal <= 0 || input.PrecioUnitario <= 0)
            return (false, "Cabezas vendidas, peso y precio deben ser mayores a cero.");
        if (string.IsNullOrWhiteSpace(input.ClienteComprador))
            return (false, "Indica el comprador o frigorífico de destino.");

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            Guid? loteId = input.LoteId;
            if ((!loteId.HasValue || loteId == Guid.Empty) && !string.IsNullOrWhiteSpace(input.CodigoLote))
            {
                await using var cmdFindL = new NpgsqlCommand(
                    "SELECT id FROM lotes_produccion WHERE upper(codigo_lote) = upper(@cod) LIMIT 1;", conn, tx);
                cmdFindL.Parameters.AddWithValue("cod", input.CodigoLote.Trim());
                var rFind = await cmdFindL.ExecuteScalarAsync();
                if (rFind is Guid gL) loteId = gL;
            }

            if (!loteId.HasValue || loteId == Guid.Empty)
                return (false, "Selecciona un lote de producción válido.");

            int cabezasActuales = 0;
            decimal costoAcumuladoLote = 0m;
            string codigoLote = input.CodigoLote ?? "Lote";

            await using (var cmdLote = new NpgsqlCommand(@"
                SELECT codigo_lote,
                       GREATEST(COALESCE(cantidad_actual_cabezas, cantidad_actual, 0), 0),
                       COALESCE(costo_acumulado_usd, 0)
                FROM lotes_produccion
                WHERE id = @id
                LIMIT 1;", conn, tx))
            {
                cmdLote.Parameters.AddWithValue("id", loteId.Value);
                await using var rL = await cmdLote.ExecuteReaderAsync();
                if (!await rL.ReadAsync())
                    return (false, "El lote seleccionado no existe.");
                codigoLote = rL.GetString(0);
                cabezasActuales = rL.GetInt32(1);
                costoAcumuladoLote = rL.GetDecimal(2);
            }

            var esLibra = string.Equals(input.UnidadPeso, "lb", StringComparison.OrdinalIgnoreCase);
            var esNio = string.Equals(input.Moneda, "NIO", StringComparison.OrdinalIgnoreCase);

            decimal pesoTotalKg = esLibra
                ? Math.Round(input.PesoTotal / LbsPorKg, 2)
                : Math.Round(input.PesoTotal, 2);

            decimal precioPorUnidadUsd = esNio
                ? Math.Round(input.PrecioUnitario / TasaCambioOficial, 4)
                : input.PrecioUnitario;

            decimal precioKgUsd = esLibra
                ? Math.Round(precioPorUnidadUsd * LbsPorKg, 2)
                : Math.Round(precioPorUnidadUsd, 2);

            decimal descuentosUsd = input.DescuentosTransporte > 0
                ? (esNio ? Math.Round(input.DescuentosTransporte / TasaCambioOficial, 2) : Math.Round(input.DescuentosTransporte, 2))
                : 0m;

            decimal brutoUsd = Math.Round(pesoTotalKg * precioKgUsd, 2);
            decimal netoUsd = Math.Round(Math.Max(0m, brutoUsd - descuentosUsd), 2);

            decimal costoUsd;
            if (input.CostoProducidoUsd.HasValue && input.CostoProducidoUsd.Value > 0)
            {
                costoUsd = Math.Round(input.CostoProducidoUsd.Value, 2);
            }
            else if (cabezasActuales > 0)
            {
                decimal proporcion = Math.Min(1m, (decimal)input.CabezasVendidas / cabezasActuales);
                costoUsd = Math.Round(costoAcumuladoLote * proporcion, 2);
            }
            else
            {
                costoUsd = Math.Round(costoAcumuladoLote, 2);
            }

            decimal margenUsd = Math.Round(netoUsd - costoUsd, 2);
            decimal? pesoCanalKg = input.RendimientoCanalPct.HasValue && input.RendimientoCanalPct.Value > 0
                ? Math.Round(pesoTotalKg * (input.RendimientoCanalPct.Value / 100m), 2)
                : null;
            var fechaVenta = (input.FechaVenta == default ? DateTime.Today : input.FechaVenta).Date;
            var comprador = input.ClienteComprador.Trim();

            await using (var cmdIns = new NpgsqlCommand(@"
                INSERT INTO liquidaciones_ventas (
                    lote_id, comprador_frigorifico, cliente_comprador, fecha_liquidacion, fecha_venta,
                    cabezas_vendidas, cantidad_cabezas, peso_en_pie_total_kg, peso_total_kg,
                    peso_canal_total_kg, rendimiento_canal_pct,
                    precio_por_kg_en_pie_usd, precio_kg_usd,
                    ingreso_bruto_total_usd, monto_bruto_usd, descuentos_transporte_usd,
                    ingreso_neto_usd, costo_total_producido_usd, margen_bruto_usd,
                    observaciones, moneda_original, precio_original_unitario, unidad_peso_venta, registrado_por_id
                ) VALUES (
                    @lote, @comp, @comp, @fecha, @fecha,
                    @cab, @cab, @pesoKg, @pesoKg,
                    @pesoCanal, @rend,
                    @precioKg, @precioKg,
                    @bruto, @bruto, @desc,
                    @neto, @costo, @margen,
                    @obs, @mon, @precioOrig, @uni, @uid
                );", conn, tx))
            {
                cmdIns.Parameters.AddWithValue("lote", loteId.Value);
                cmdIns.Parameters.AddWithValue("comp", comprador);
                cmdIns.Parameters.AddWithValue("fecha", fechaVenta);
                cmdIns.Parameters.AddWithValue("cab", input.CabezasVendidas);
                cmdIns.Parameters.AddWithValue("pesoKg", pesoTotalKg);
                cmdIns.Parameters.AddWithValue("pesoCanal", (object?)pesoCanalKg ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("rend", (object?)input.RendimientoCanalPct ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("precioKg", precioKgUsd);
                cmdIns.Parameters.AddWithValue("bruto", brutoUsd);
                cmdIns.Parameters.AddWithValue("desc", descuentosUsd);
                cmdIns.Parameters.AddWithValue("neto", netoUsd);
                cmdIns.Parameters.AddWithValue("costo", costoUsd);
                cmdIns.Parameters.AddWithValue("margen", margenUsd);
                cmdIns.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
                cmdIns.Parameters.AddWithValue("mon", esNio ? "NIO" : "USD");
                cmdIns.Parameters.AddWithValue("precioOrig", input.PrecioUnitario);
                cmdIns.Parameters.AddWithValue("uni", esLibra ? "lb" : "kg");
                cmdIns.Parameters.AddWithValue("uid", CurrentUserIdDb);
                await cmdIns.ExecuteNonQueryAsync();
            }

            // Actualizar cabezas restantes del lote y cerrarlo si aplica
            int nuevasCabezas = Math.Max(0, cabezasActuales - input.CabezasVendidas);
            bool cerrarLote = input.CerrarLote || nuevasCabezas <= 0;

            await using (var cmdUpdL = new NpgsqlCommand(@"
                UPDATE lotes_produccion
                SET cantidad_actual_cabezas = @nuevas,
                    cantidad_actual = @nuevas,
                    estado = CASE WHEN @cerrar THEN 'vendido' ELSE estado END,
                    fecha_cierre_real = CASE WHEN @cerrar THEN @fecha ELSE fecha_cierre_real END,
                    updated_at = NOW()
                WHERE id = @lote;", conn, tx))
            {
                cmdUpdL.Parameters.AddWithValue("nuevas", nuevasCabezas);
                cmdUpdL.Parameters.AddWithValue("cerrar", cerrarLote);
                cmdUpdL.Parameters.AddWithValue("fecha", fechaVenta);
                cmdUpdL.Parameters.AddWithValue("lote", loteId.Value);
                await cmdUpdL.ExecuteNonQueryAsync();
            }

            if (cerrarLote)
            {
                await using (var cmdBajaCerdos = new NpgsqlCommand(@"
                    UPDATE cerdos_individuales
                    SET activo = false,
                        estatus_sanitario = 'Vendido',
                        observaciones = TRIM(COALESCE(observaciones, '') || ' · Vendido a ' || @comp),
                        updated_at = NOW()
                    WHERE lote_id = @lote AND activo = true;", conn, tx))
                {
                    cmdBajaCerdos.Parameters.AddWithValue("lote", loteId.Value);
                    cmdBajaCerdos.Parameters.AddWithValue("comp", comprador);
                    await cmdBajaCerdos.ExecuteNonQueryAsync();
                }

                await using (var cmdRecalcJ = new NpgsqlCommand(@"
                    UPDATE jaulas_corrales j
                    SET ocupacion_actual = COALESCE((
                        SELECT COUNT(*) FROM cerdos_individuales c WHERE c.jaula_corral_id = j.id AND c.activo = true
                    ), 0);", conn, tx))
                {
                    await cmdRecalcJ.ExecuteNonQueryAsync();
                }
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var sufijoCierre = cerrarLote ? " Lote cerrado y marcado como vendido." : $" Quedan {nuevasCabezas} cab. activas.";
            return (true, $"Venta de {input.CabezasVendidas} cab. ({pesoTotalKg:N1} kg) de {codigoLote} registrada por ${netoUsd:N2} USD neto.{sufijoCierre}");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error registrando liquidación de venta");
            return (false, "No se pudo registrar la liquidación de venta en PostgreSQL.");
        }
    }

    public async Task<(bool Ok, string Message)> EliminarLiquidacionVentaAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador inválido.");
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            Guid? loteId = null;
            int cabezas = 0;
            await using (var cmdGet = new NpgsqlCommand(@"
                SELECT lote_id, COALESCE(NULLIF(cantidad_cabezas, 0), cabezas_vendidas, 0)
                FROM liquidaciones_ventas WHERE id = @id LIMIT 1;", conn, tx))
            {
                cmdGet.Parameters.AddWithValue("id", id);
                await using var r = await cmdGet.ExecuteReaderAsync();
                if (!await r.ReadAsync()) return (false, "Liquidación no encontrada.");
                loteId = r.GetGuid(0);
                cabezas = r.GetInt32(1);
            }

            await using (var cmdDel = new NpgsqlCommand("DELETE FROM liquidaciones_ventas WHERE id = @id;", conn, tx))
            {
                cmdDel.Parameters.AddWithValue("id", id);
                await cmdDel.ExecuteNonQueryAsync();
            }

            if (loteId.HasValue && cabezas > 0)
            {
                await using var cmdRev = new NpgsqlCommand(@"
                    UPDATE lotes_produccion
                    SET cantidad_actual_cabezas = COALESCE(cantidad_actual_cabezas, 0) + @cab,
                        cantidad_actual = COALESCE(cantidad_actual, 0) + @cab,
                        estado = CASE WHEN estado = 'vendido' THEN 'activo' ELSE estado END,
                        fecha_cierre_real = CASE WHEN estado = 'vendido' THEN NULL ELSE fecha_cierre_real END,
                        updated_at = NOW()
                    WHERE id = @lote;", conn, tx);
                cmdRev.Parameters.AddWithValue("cab", cabezas);
                cmdRev.Parameters.AddWithValue("lote", loteId.Value);
                await cmdRev.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            return (true, "Liquidación eliminada y cabezas restauradas en el lote.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error eliminando liquidación");
            return (false, "No se pudo eliminar la liquidación.");
        }
    }

    // =========================================================================
    // 12. TRASLADO MASIVO DE CERDOS ENTRE JAULAS
    // =========================================================================

    public async Task<(bool Ok, string Message, int Movidos)> TrasladarCerdosJaulaAsync(
        List<Guid>? cerdoIds,
        Guid? jaulaOrigenId,
        Guid jaulaDestinoId,
        string? nuevaEtapa = null,
        string? observaciones = null)
    {
        await EnsureBaseEntitiesAsync();
        if (jaulaDestinoId == Guid.Empty)
            return (false, "Selecciona la jaula o corral de destino.", 0);

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            Guid? galponDestinoId = null;
            string jaulaDestinoNombre = "";
            string etapaDestinoDefault = "";
            await using (var cmdDest = new NpgsqlCommand(@"
                SELECT galpon_id, codigo || ' · ' || nombre, etapa_zootecnica
                FROM jaulas_corrales WHERE id = @id LIMIT 1;", conn, tx))
            {
                cmdDest.Parameters.AddWithValue("id", jaulaDestinoId);
                await using var r = await cmdDest.ExecuteReaderAsync();
                if (!await r.ReadAsync())
                    return (false, "La jaula destino no existe.", 0);
                if (!r.IsDBNull(0)) galponDestinoId = r.GetGuid(0);
                jaulaDestinoNombre = r.GetString(1);
                etapaDestinoDefault = r.GetString(2);
            }

            bool cambiarEtapa = !string.IsNullOrWhiteSpace(nuevaEtapa) && !string.Equals(nuevaEtapa, "mantener", StringComparison.OrdinalIgnoreCase);
            string? etapaFinal = string.Equals(nuevaEtapa, "auto", StringComparison.OrdinalIgnoreCase)
                ? etapaDestinoDefault
                : (cambiarEtapa ? nuevaEtapa!.Trim() : null);

            var ids = (cerdoIds ?? new List<Guid>()).Where(g => g != Guid.Empty).Distinct().ToList();
            var origenJaulaIds = new HashSet<Guid>();
            var lotesAfectados = new List<(Guid LoteId, string EtapaOrig, Guid? GalponOrig, int Cabezas, decimal PesoTotal)>();

            string whereClause;
            if (ids.Count > 0)
            {
                whereClause = "id = ANY(@ids) AND activo = true";
            }
            else if (jaulaOrigenId.HasValue && jaulaOrigenId != Guid.Empty)
            {
                if (jaulaOrigenId.Value == jaulaDestinoId)
                    return (false, "La jaula origen y destino no pueden ser la misma.", 0);
                whereClause = "jaula_corral_id = @orig AND activo = true";
            }
            else
            {
                return (false, "Selecciona al menos un cerdo o una jaula origen.", 0);
            }

            await using (var cmdResumen = new NpgsqlCommand($@"
                SELECT jaula_corral_id, lote_id, etapa_actual, galpon_id, COUNT(*), COALESCE(SUM(peso_actual_kg), 0)
                FROM cerdos_individuales
                WHERE {whereClause}
                GROUP BY jaula_corral_id, lote_id, etapa_actual, galpon_id;", conn, tx))
            {
                if (ids.Count > 0) cmdResumen.Parameters.AddWithValue("ids", ids.ToArray());
                else cmdResumen.Parameters.AddWithValue("orig", jaulaOrigenId!.Value);

                await using var rS = await cmdResumen.ExecuteReaderAsync();
                while (await rS.ReadAsync())
                {
                    if (!rS.IsDBNull(0)) origenJaulaIds.Add(rS.GetGuid(0));
                    if (!rS.IsDBNull(1))
                    {
                        lotesAfectados.Add((
                            rS.GetGuid(1),
                            rS.GetString(2),
                            rS.IsDBNull(3) ? null : rS.GetGuid(3),
                            Convert.ToInt32(rS.GetInt64(4)),
                            rS.GetDecimal(5)
                        ));
                    }
                }
            }

            string obsAppend = string.IsNullOrWhiteSpace(observaciones) ? "" : $" · Traslado a {jaulaDestinoNombre}: {observaciones.Trim()}";
            await using var cmdUpd = new NpgsqlCommand($@"
                UPDATE cerdos_individuales
                SET jaula_corral_id = @dest,
                    galpon_id = COALESCE(@galpDest, galpon_id),
                    etapa_actual = COALESCE(@etapaDest, etapa_actual),
                    observaciones = CASE WHEN @obsAdd = '' THEN observaciones ELSE TRIM(COALESCE(observaciones, '') || @obsAdd) END,
                    updated_at = NOW()
                WHERE {whereClause};", conn, tx);
            cmdUpd.Parameters.AddWithValue("dest", jaulaDestinoId);
            cmdUpd.Parameters.AddWithValue("galpDest", (object?)galponDestinoId ?? DBNull.Value);
            cmdUpd.Parameters.AddWithValue("etapaDest", (object?)etapaFinal ?? DBNull.Value);
            cmdUpd.Parameters.AddWithValue("obsAdd", obsAppend);
            if (ids.Count > 0) cmdUpd.Parameters.AddWithValue("ids", ids.ToArray());
            else cmdUpd.Parameters.AddWithValue("orig", jaulaOrigenId!.Value);

            int movidos = await cmdUpd.ExecuteNonQueryAsync();
            if (movidos <= 0)
            {
                await tx.RollbackAsync();
                return (false, "No había cerdos activos para trasladar.", 0);
            }

            origenJaulaIds.Add(jaulaDestinoId);
            foreach (var jId in origenJaulaIds)
            {
                await using var cmdRec = new NpgsqlCommand(@"
                    UPDATE jaulas_corrales
                    SET ocupacion_actual = COALESCE((
                        SELECT COUNT(*) FROM cerdos_individuales WHERE jaula_corral_id = @jid AND activo = true
                    ), 0)
                    WHERE id = @jid;", conn, tx);
                cmdRec.Parameters.AddWithValue("jid", jId);
                await cmdRec.ExecuteNonQueryAsync();
            }

            foreach (var tr in lotesAfectados)
            {
                var nuevaEtapaTr = etapaFinal ?? tr.EtapaOrig;
                if (tr.GalponOrig != galponDestinoId || !string.Equals(tr.EtapaOrig, nuevaEtapaTr, StringComparison.OrdinalIgnoreCase))
                {
                    await using var cmdTr = new NpgsqlCommand(@"
                        INSERT INTO transiciones_etapa_lote (
                            lote_id, etapa_origen, etapa_destino, fecha_transicion,
                            cantidad_cabezas, peso_total_transferido_kg, galpon_origen_id, galpon_destino_id, aprobado_por_id
                        ) VALUES (@lote, @origEt, @destEt, CURRENT_DATE, @cab, @peso, @galpOrig, @galpDest, @uid);", conn, tx);
                    cmdTr.Parameters.AddWithValue("lote", tr.LoteId);
                    cmdTr.Parameters.AddWithValue("origEt", tr.EtapaOrig);
                    cmdTr.Parameters.AddWithValue("destEt", nuevaEtapaTr);
                    cmdTr.Parameters.AddWithValue("cab", tr.Cabezas);
                    cmdTr.Parameters.AddWithValue("peso", tr.PesoTotal);
                    cmdTr.Parameters.AddWithValue("galpOrig", (object?)tr.GalponOrig ?? DBNull.Value);
                    cmdTr.Parameters.AddWithValue("galpDest", (object?)galponDestinoId ?? DBNull.Value);
                    cmdTr.Parameters.AddWithValue("uid", CurrentUserIdDb);
                    await cmdTr.ExecuteNonQueryAsync();
                }
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            return (true, $"{movidos} cerdo(s) trasladados a {jaulaDestinoNombre}.", movidos);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error en traslado masivo de cerdos");
            return (false, "No se pudo completar el traslado entre jaulas.", 0);
        }
    }

    public async Task<(bool Ok, string Message)> TrasladarCerdosPorCodigoAsync(
        List<string>? crotales,
        string? jaulaOrigenCodigo,
        string jaulaDestinoCodigo,
        string? nuevaEtapa = null,
        string? observaciones = null)
    {
        if (string.IsNullOrWhiteSpace(jaulaDestinoCodigo))
            return (false, "Falta la jaula de destino.");

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? destId = null;
        await using (var cmdD = new NpgsqlCommand("SELECT id FROM jaulas_corrales WHERE codigo ILIKE @c OR nombre ILIKE @c LIMIT 1;", conn))
        {
            cmdD.Parameters.AddWithValue("c", jaulaDestinoCodigo.Trim());
            var r = await cmdD.ExecuteScalarAsync();
            if (r is Guid gd) destId = gd;
        }
        if (!destId.HasValue) return (false, $"No se encontró la jaula destino '{jaulaDestinoCodigo}'.");

        Guid? origId = null;
        if (!string.IsNullOrWhiteSpace(jaulaOrigenCodigo))
        {
            await using var cmdO = new NpgsqlCommand("SELECT id FROM jaulas_corrales WHERE codigo ILIKE @c OR nombre ILIKE @c LIMIT 1;", conn);
            cmdO.Parameters.AddWithValue("c", jaulaOrigenCodigo.Trim());
            var r = await cmdO.ExecuteScalarAsync();
            if (r is Guid go) origId = go;
        }

        List<Guid>? cerdoIds = null;
        if (crotales != null && crotales.Count > 0)
        {
            var upper = crotales.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().ToUpperInvariant()).ToArray();
            if (upper.Length > 0)
            {
                cerdoIds = new List<Guid>();
                await using var cmdC = new NpgsqlCommand("SELECT id FROM cerdos_individuales WHERE upper(crotal) = ANY(@crot) AND activo = true;", conn);
                cmdC.Parameters.AddWithValue("crot", upper);
                await using var rC = await cmdC.ExecuteReaderAsync();
                while (await rC.ReadAsync()) cerdoIds.Add(rC.GetGuid(0));
            }
        }

        var res = await TrasladarCerdosJaulaAsync(cerdoIds, origId, destId.Value, nuevaEtapa, observaciones);
        return (res.Ok, res.Message);
    }

    // =========================================================================
    // 13. PESAJES DE MONITOREO (pesajes_monitoreo — peso_promedio_kg es GENERATED)
    // =========================================================================

    public async Task<(bool Ok, string Message, decimal PesoPromedioKg, decimal? GmdCalculado)> RegistrarPesajeMonitoreoAsync(PesajeInputModel input)
    {
        await EnsureBaseEntitiesAsync();
        int cabezas = input.CabezasPesadas > 0 ? input.CabezasPesadas : 1;
        decimal pesoTotalKg = input.PesoTotalKg > 0
            ? Math.Round(input.PesoTotalKg, 2)
            : Math.Round(input.PesoPromedioKg * cabezas, 2);
        if (pesoTotalKg <= 0)
            return (false, "Indica un peso mayor a cero.", 0m, null);

        decimal pesoPromedio = Math.Round(pesoTotalKg / cabezas, 2);

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            Guid? cerdoId = input.CerdoId;
            Guid? loteId = input.LoteId;
            Guid? jaulaId = input.JaulaCorralId;

            if ((!cerdoId.HasValue || cerdoId == Guid.Empty) && !string.IsNullOrWhiteSpace(input.Crotal))
            {
                await using var cmdC = new NpgsqlCommand(@"
                    SELECT id, lote_id, jaula_corral_id
                    FROM cerdos_individuales
                    WHERE upper(crotal) = upper(@c) AND activo = true
                    LIMIT 1;", conn, tx);
                cmdC.Parameters.AddWithValue("c", input.Crotal.Trim());
                await using var rC = await cmdC.ExecuteReaderAsync();
                if (await rC.ReadAsync())
                {
                    cerdoId = rC.GetGuid(0);
                    if (!loteId.HasValue && !rC.IsDBNull(1)) loteId = rC.GetGuid(1);
                    if (!jaulaId.HasValue && !rC.IsDBNull(2)) jaulaId = rC.GetGuid(2);
                }
            }

            if ((!loteId.HasValue || loteId == Guid.Empty) && !string.IsNullOrWhiteSpace(input.LoteCodigo))
            {
                await using var cmdL = new NpgsqlCommand("SELECT id FROM lotes_produccion WHERE upper(codigo_lote) = upper(@lc) LIMIT 1;", conn, tx);
                cmdL.Parameters.AddWithValue("lc", input.LoteCodigo.Trim());
                var rL = await cmdL.ExecuteScalarAsync();
                if (rL is Guid gl) loteId = gl;
            }

            if ((!jaulaId.HasValue || jaulaId == Guid.Empty) && !string.IsNullOrWhiteSpace(input.JaulaCodigo))
            {
                await using var cmdJ = new NpgsqlCommand("SELECT id FROM jaulas_corrales WHERE codigo ILIKE @jc OR nombre ILIKE @jc LIMIT 1;", conn, tx);
                cmdJ.Parameters.AddWithValue("jc", input.JaulaCodigo.Trim());
                var rJ = await cmdJ.ExecuteScalarAsync();
                if (rJ is Guid gj) jaulaId = gj;
            }

            decimal? gmdCalculado = null;
            DateTime fechaPesaje = (input.FechaPesaje == default ? DateTime.Today : input.FechaPesaje).Date;

            if (loteId.HasValue && loteId != Guid.Empty)
            {
                decimal pesoEntrada = 0m;
                DateTime fechaInicio = fechaPesaje.AddDays(-1);
                int cabLote = 0;
                decimal alimentoKg = 0m;
                decimal fcrActual = 0m;

                await using (var cmdInfoL = new NpgsqlCommand(@"
                    SELECT COALESCE(peso_promedio_entrada_kg, 0),
                           COALESCE(fecha_inicio, CURRENT_DATE - 1),
                           GREATEST(COALESCE(cantidad_actual_cabezas, cantidad_actual, 0), 0),
                           COALESCE(alimento_acumulado_kg, 0),
                           COALESCE(fcr_actual, 0)
                    FROM lotes_produccion WHERE id = @lid LIMIT 1;", conn, tx))
                {
                    cmdInfoL.Parameters.AddWithValue("lid", loteId.Value);
                    await using var rInfo = await cmdInfoL.ExecuteReaderAsync();
                    if (await rInfo.ReadAsync())
                    {
                        pesoEntrada = rInfo.GetDecimal(0);
                        fechaInicio = rInfo.GetDateTime(1);
                        cabLote = rInfo.GetInt32(2);
                        alimentoKg = rInfo.GetDecimal(3);
                        fcrActual = rInfo.GetDecimal(4);
                    }
                }

                int dias = Math.Max(1, (int)(fechaPesaje - fechaInicio.Date).TotalDays);
                if (pesoPromedio >= pesoEntrada)
                {
                    gmdCalculado = Math.Round(((pesoPromedio - pesoEntrada) * 1000m) / dias, 1);
                }

                decimal gananciaTotalKg = cabLote > 0 ? (pesoPromedio - pesoEntrada) * cabLote : 0m;
                decimal nuevoFcr = gananciaTotalKg > 0 && alimentoKg > 0
                    ? Math.Round(alimentoKg / gananciaTotalKg, 2)
                    : fcrActual;

                await using var cmdUpdL = new NpgsqlCommand(@"
                    UPDATE lotes_produccion
                    SET peso_promedio_actual_kg = @pesoProm,
                        peso_actual_total_kg = CASE WHEN COALESCE(cantidad_actual_cabezas, cantidad_actual, 0) > 0
                            THEN ROUND(COALESCE(cantidad_actual_cabezas, cantidad_actual, 0) * @pesoProm, 2)
                            ELSE @pesoTotal END,
                        gmd_actual_g_dia = COALESCE(@gmd, gmd_actual_g_dia),
                        fcr_actual = @fcr,
                        updated_at = NOW()
                    WHERE id = @lid;", conn, tx);
                cmdUpdL.Parameters.AddWithValue("pesoProm", pesoPromedio);
                cmdUpdL.Parameters.AddWithValue("pesoTotal", pesoTotalKg);
                cmdUpdL.Parameters.AddWithValue("gmd", (object?)gmdCalculado ?? DBNull.Value);
                cmdUpdL.Parameters.AddWithValue("fcr", nuevoFcr);
                cmdUpdL.Parameters.AddWithValue("lid", loteId.Value);
                await cmdUpdL.ExecuteNonQueryAsync();
            }

            if (cerdoId.HasValue && cerdoId != Guid.Empty)
            {
                await using var cmdUpdC = new NpgsqlCommand(@"
                    UPDATE cerdos_individuales
                    SET peso_actual_kg = @peso, updated_at = NOW()
                    WHERE id = @cid;", conn, tx);
                cmdUpdC.Parameters.AddWithValue("peso", pesoPromedio);
                cmdUpdC.Parameters.AddWithValue("cid", cerdoId.Value);
                await cmdUpdC.ExecuteNonQueryAsync();
            }

            // NUNCA insertar peso_promedio_kg en pesajes_monitoreo (es GENERATED ALWAYS en Neon)
            string tipoPesaje = cerdoId.HasValue
                ? "individual_crotal"
                : (string.IsNullOrWhiteSpace(input.TipoPesaje) ? "muestreo_estadistico" : input.TipoPesaje.Trim());

            await using (var cmdIns = new NpgsqlCommand(@"
                INSERT INTO pesajes_monitoreo (
                    lote_id, cerdo_id, jaula_corral_id, fecha_pesaje, tipo_pesaje,
                    cabezas_pesadas, peso_muestra_total_kg, gmd_calculado_g_dia, registrado_por_id, observaciones
                ) VALUES (
                    @lote, @cerdo, @jaula, @fecha, @tipo,
                    @cab, @pesoTotal, @gmd, @uid, @obs
                );", conn, tx))
            {
                cmdIns.Parameters.AddWithValue("lote", (object?)loteId ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("cerdo", (object?)cerdoId ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("jaula", (object?)jaulaId ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("fecha", fechaPesaje);
                cmdIns.Parameters.AddWithValue("tipo", tipoPesaje);
                cmdIns.Parameters.AddWithValue("cab", cabezas);
                cmdIns.Parameters.AddWithValue("pesoTotal", pesoTotalKg);
                cmdIns.Parameters.AddWithValue("gmd", (object?)gmdCalculado ?? DBNull.Value);
                cmdIns.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmdIns.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
                await cmdIns.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var gmdTxt = gmdCalculado.HasValue ? $" · GMD: {gmdCalculado.Value:N0} g/día" : "";
            return (true, $"Pesaje registrado ({cabezas} cab. · Promedio {pesoPromedio:N2} kg{gmdTxt}).", pesoPromedio, gmdCalculado);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error registrando pesaje de monitoreo");
            return (false, "No se pudo registrar el pesaje.", 0m, null);
        }
    }

    // =========================================================================
    // 14. PROTOCOLOS SANITARIOS EN VIVO & GENERACIÓN DE TAREAS VACUNALES
    // =========================================================================

    public async Task<List<ProtocoloSanitarioCrudItem>> GetProtocolosSanitariosCacheadosAsync()
    {
        await EnsureBaseEntitiesAsync();
        return await _cache.GetOrCreateAsync(CacheKey("protocolos_sanitarios"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
            var list = new List<ProtocoloSanitarioCrudItem>();
            try
            {
                await using var conn = CreateConnection();
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(@"
                    SELECT id, codigo_plan, nombre, etapa_aplicacion, dia_vida_aplicacion,
                           tipo_biologico, dosis_recomendada, via_administracion
                    FROM protocolos_sanitarios
                    ORDER BY dia_vida_aplicacion ASC, codigo_plan ASC;", conn);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    list.Add(new ProtocoloSanitarioCrudItem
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
            catch { /* Resiliente */ }
            return list;
        }) ?? new List<ProtocoloSanitarioCrudItem>();
    }

    public async Task<(bool Ok, string Message, int Creadas)> SincronizarTareasVacunalesLotesAsync()
    {
        await EnsureBaseEntitiesAsync();
        var protocolos = await GetProtocolosSanitariosCacheadosAsync();
        if (protocolos.Count == 0)
            return (false, "No hay protocolos sanitarios configurados en /Catalogos.", 0);

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        int creadas = 0;

        // Evaluar lotes activos cuya edad estimada entra en ventana de vacunación (hoy .. +7 días)
        var lotes = new List<(string Codigo, string Galpon, DateTime FechaBase, int Cabezas)>();
        await using (var cmdL = new NpgsqlCommand(@"
            SELECT l.codigo_lote, COALESCE(gn.nombre, 'Galpón General'), COALESCE(l.fecha_inicio, CURRENT_DATE),
                   GREATEST(COALESCE(l.cantidad_actual_cabezas, l.cantidad_actual, 0), 1),
                   COALESCE(l.etapa_zootecnica, l.fase_actual, '')
            FROM lotes_produccion l
            LEFT JOIN galpones_naves gn ON gn.id = l.galpon_id
            WHERE l.estado = 'activo';", conn))
        await using (var rL = await cmdL.ExecuteReaderAsync())
        {
            while (await rL.ReadAsync())
            {
                var fechaIni = rL.GetDateTime(2).Date;
                var etapa = rL.GetString(4).ToLowerInvariant();
                // Ajuste heurístico de edad al ingreso según etapa si el lote empezó en precebo/crecimiento
                int edadOffset = etapa.Contains("engorde") ? 75 : (etapa.Contains("crecimiento") ? 45 : (etapa.Contains("precebo") ? 21 : 0));
                lotes.Add((rL.GetString(0), rL.GetString(1), fechaIni.AddDays(-edadOffset), rL.GetInt32(3)));
            }
        }

        var hoy = DateTime.Today;
        var limite = hoy.AddDays(7);

        foreach (var l in lotes)
        {
            foreach (var p in protocolos)
            {
                var fechaVac = l.FechaBase.AddDays(p.DiaVidaAplicacion);
                if (fechaVac < hoy || fechaVac > limite) continue;

                var titulo = $"Vacuna: {p.Nombre} · {l.Codigo}";
                await using var cmdChk = new NpgsqlCommand(@"
                    SELECT COUNT(*) FROM tareas_actividades_granja
                    WHERE titulo = @tit AND fecha_programada = @fec;", conn);
                cmdChk.Parameters.AddWithValue("tit", titulo);
                cmdChk.Parameters.AddWithValue("fec", fechaVac);
                var existe = Convert.ToInt64(await cmdChk.ExecuteScalarAsync() ?? 0) > 0;
                if (existe) continue;

                await using var cmdIns = new NpgsqlCommand(@"
                    INSERT INTO tareas_actividades_granja (
                        granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                        fecha_programada, hora_programada, galpon_nombre, lote_codigo, asignado_a_rol
                    ) VALUES (
                        @granja, @tit, @desc, 'Sanidad', @prio, 'pendiente',
                        @fec, '07:30', @galp, @lote, 'Veterinario'
                    );", conn);
                cmdIns.Parameters.AddWithValue("granja", granjaId);
                cmdIns.Parameters.AddWithValue("tit", titulo);
                cmdIns.Parameters.AddWithValue("desc", $"Protocolo {p.CodigoPlan} ({p.TipoBiologico}) · Dosis: {p.DosisRecomendada} ({p.ViaAdministracion}) para {l.Cabezas} cab.");
                cmdIns.Parameters.AddWithValue("prio", fechaVac == hoy ? "urgente" : "alta");
                cmdIns.Parameters.AddWithValue("fec", fechaVac);
                cmdIns.Parameters.AddWithValue("galp", l.Galpon);
                cmdIns.Parameters.AddWithValue("lote", l.Codigo);
                await cmdIns.ExecuteNonQueryAsync();
                creadas++;
            }
        }

        if (creadas > 0) InvalidarCachesOperativos();
        return (true, creadas > 0 ? $"Se programaron {creadas} tarea(s) vacunales para los próximos 7 días." : "El calendario vacunal ya está al día (sin dosis nuevas en los próximos 7 días).", creadas);
    }

    // =========================================================================
    // 15. ALERTAS OPERATIVAS DINÁMICAS, RECARGA DE SILOS Y CAPACIDAD DE GALPONES
    // =========================================================================

    private static async Task EvaluarAlertasOperativasDinamicasAsync(
        NpgsqlConnection conn, bool esAdmin, bool esVet, List<NotificacionCentroItem> items)
    {
        // Silos bajos (< 20%)
        try
        {
            await using var cmdS = new NpgsqlCommand(@"
                SELECT id, codigo, nombre, nivel_actual_kg, capacidad_maxima_kg
                FROM silos_depositos
                WHERE capacidad_maxima_kg > 0
                  AND (nivel_actual_kg / capacidad_maxima_kg) < 0.20
                ORDER BY (nivel_actual_kg / capacidad_maxima_kg) ASC
                LIMIT 4;", conn);
            await using var rS = await cmdS.ExecuteReaderAsync();
            while (await rS.ReadAsync())
            {
                var niv = rS.GetDecimal(3);
                var cap = rS.GetDecimal(4);
                var pct = cap > 0 ? Math.Round((niv / cap) * 100m, 0) : 0m;
                items.Add(new NotificacionCentroItem
                {
                    Id = rS.GetGuid(0),
                    Titulo = $"Silo Bajo ({rS.GetString(1)})",
                    Mensaje = $"{rS.GetString(2)} al {pct:0}% ({niv:N0} / {cap:N0} kg). Programar recarga.",
                    Tipo = "alimento",
                    Severidad = pct <= 10m ? "critica" : "preventiva",
                    FechaHora = DateTime.Now,
                    Leida = false,
                    UrlDestino = "/Inventario"
                });
            }
        }
        catch { /* Resiliente */ }

        // Insumos bajo stock mínimo
        try
        {
            await using var cmdI = new NpgsqlCommand(@"
                SELECT id, nombre, stock_actual, stock_minimo_seguridad, unidad_medida
                FROM insumos_catalogo
                WHERE activo = true AND stock_actual <= stock_minimo_seguridad
                ORDER BY (stock_actual - stock_minimo_seguridad) ASC
                LIMIT 4;", conn);
            await using var rI = await cmdI.ExecuteReaderAsync();
            while (await rI.ReadAsync())
            {
                items.Add(new NotificacionCentroItem
                {
                    Id = rI.GetGuid(0),
                    Titulo = "Stock Mínimo Alcanzado",
                    Mensaje = $"{rI.GetString(1)}: {rI.GetDecimal(2):N1} {rI.GetString(4)} (mínimo {rI.GetDecimal(3):N1}).",
                    Tipo = "alimento",
                    Severidad = rI.GetDecimal(2) <= 0 ? "critica" : "preventiva",
                    FechaHora = DateTime.Now,
                    Leida = false,
                    UrlDestino = "/Inventario"
                });
            }
        }
        catch { /* Resiliente */ }

        // Jaulas en sobrecupo
        if (esAdmin || esVet)
        {
            try
            {
                await using var cmdJ = new NpgsqlCommand(@"
                    SELECT j.id, j.codigo, j.nombre, COUNT(c.id) AS ocup, j.capacidad_maxima
                    FROM jaulas_corrales j
                    JOIN cerdos_individuales c ON c.jaula_corral_id = j.id AND c.activo = true
                    WHERE j.activo = true
                    GROUP BY j.id, j.codigo, j.nombre, j.capacidad_maxima
                    HAVING COUNT(c.id) > j.capacidad_maxima
                    LIMIT 4;", conn);
                await using var rJ = await cmdJ.ExecuteReaderAsync();
                while (await rJ.ReadAsync())
                {
                    var ocup = Convert.ToInt32(rJ.GetInt64(3));
                    var max = rJ.GetInt32(4);
                    items.Add(new NotificacionCentroItem
                    {
                        Id = rJ.GetGuid(0),
                        Titulo = $"Sobrecupo en {rJ.GetString(1)}",
                        Mensaje = $"{rJ.GetString(2)} aloja {ocup}/{max} cabezas. Redistribuir lote.",
                        Tipo = "anomalia_ambiental",
                        Severidad = "critica",
                        FechaHora = DateTime.Now,
                        Leida = false,
                        UrlDestino = "/Cerdos?tab=jaulas"
                    });
                }
            }
            catch { /* Resiliente */ }
        }
    }

    public async Task<(bool Ok, string Message)> SincronizarCapacidadesGalponesDesdeJaulasAsync(Guid? galponId = null)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var filter = galponId.HasValue && galponId != Guid.Empty ? " AND g.id = @gid " : "";
        await using var cmd = new NpgsqlCommand($@"
            UPDATE galpones_naves g
            SET capacidad_cabezas = GREATEST(1, sub.cap_total)
            FROM (
                SELECT galpon_id, SUM(capacidad_maxima)::int AS cap_total
                FROM jaulas_corrales
                WHERE activo = true AND galpon_id IS NOT NULL
                GROUP BY galpon_id
            ) sub
            WHERE g.id = sub.galpon_id {filter};", conn);
        if (galponId.HasValue && galponId != Guid.Empty)
            cmd.Parameters.AddWithValue("gid", galponId.Value);

        int count = await cmd.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return (true, $"Capacidad sincronizada en {count} galpón(es) según suma real de sus jaulas.");
    }

    public async Task<(bool Ok, string Message, decimal NuevoNivelKg)> RegistrarRecargaSiloRapidaAsync(
        Guid? siloId,
        string? siloCodigo,
        decimal cantidadKg,
        decimal? costoTotalUsd = null,
        string? proveedor = null,
        string? documentoRef = null,
        string? observaciones = null)
    {
        await EnsureBaseEntitiesAsync();
        if (cantidadKg <= 0)
            return (false, "La cantidad a recargar debe ser mayor a cero.", 0m);

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            Guid? sid = siloId;
            if ((!sid.HasValue || sid == Guid.Empty) && !string.IsNullOrWhiteSpace(siloCodigo))
            {
                await using var cmdFind = new NpgsqlCommand("SELECT id FROM silos_depositos WHERE codigo ILIKE @c OR nombre ILIKE @c LIMIT 1;", conn, tx);
                cmdFind.Parameters.AddWithValue("c", siloCodigo.Trim());
                var rF = await cmdFind.ExecuteScalarAsync();
                if (rF is Guid gs) sid = gs;
            }
            if (!sid.HasValue || sid == Guid.Empty)
                return (false, "Silo no encontrado.", 0m);

            Guid granjaId;
            string codSilo;
            string nomSilo;
            decimal capMax;
            decimal nivelActual;
            await using (var cmdGet = new NpgsqlCommand(@"
                SELECT granja_id, codigo, nombre, capacidad_maxima_kg, nivel_actual_kg
                FROM silos_depositos WHERE id = @id LIMIT 1;", conn, tx))
            {
                cmdGet.Parameters.AddWithValue("id", sid.Value);
                await using var rG = await cmdGet.ExecuteReaderAsync();
                if (!await rG.ReadAsync()) return (false, "Silo no encontrado.", 0m);
                granjaId = rG.GetGuid(0);
                codSilo = rG.GetString(1);
                nomSilo = rG.GetString(2);
                capMax = rG.GetDecimal(3);
                nivelActual = rG.GetDecimal(4);
            }

            decimal nuevoNivel = capMax > 0 ? Math.Min(capMax, nivelActual + cantidadKg) : (nivelActual + cantidadKg);
            decimal incrementoReal = Math.Max(0m, nuevoNivel - nivelActual);

            await using (var cmdUpd = new NpgsqlCommand(@"
                UPDATE silos_depositos
                SET nivel_actual_kg = @niv, ultima_sincronizacion = NOW()
                WHERE id = @id;", conn, tx))
            {
                cmdUpd.Parameters.AddWithValue("niv", nuevoNivel);
                cmdUpd.Parameters.AddWithValue("id", sid.Value);
                await cmdUpd.ExecuteNonQueryAsync();
            }

            // Buscar insumo asociado al silo para reflejar entrada en Kardex (NEVER insertar valor_total_usd que es GENERATED)
            Guid? insumoId = null;
            decimal costoUnit = 0m;
            decimal stockIns = 0m;
            await using (var cmdIns = new NpgsqlCommand(@"
                SELECT id, COALESCE(costo_unitario_promedio_usd, 0), COALESCE(stock_actual, 0)
                FROM insumos_catalogo
                WHERE silo_deposito_id = @sid AND activo = true
                ORDER BY created_at ASC LIMIT 1;", conn, tx))
            {
                cmdIns.Parameters.AddWithValue("sid", sid.Value);
                await using var rI = await cmdIns.ExecuteReaderAsync();
                if (await rI.ReadAsync())
                {
                    insumoId = rI.GetGuid(0);
                    costoUnit = rI.GetDecimal(1);
                    stockIns = rI.GetDecimal(2);
                }
            }

            if (insumoId.HasValue)
            {
                decimal costoUnitMov = costoTotalUsd.HasValue && costoTotalUsd.Value > 0 && incrementoReal > 0
                    ? Math.Round(costoTotalUsd.Value / incrementoReal, 4)
                    : costoUnit;
                decimal nuevoStockIns = stockIns + incrementoReal;

                await using (var cmdUpdI = new NpgsqlCommand(@"
                    UPDATE insumos_catalogo
                    SET stock_actual = @st,
                        estado_stock = CASE WHEN @st <= stock_minimo_seguridad THEN 'reabastecer_urgente' ELSE 'optimo' END
                    WHERE id = @iid;", conn, tx))
                {
                    cmdUpdI.Parameters.AddWithValue("st", nuevoStockIns);
                    cmdUpdI.Parameters.AddWithValue("iid", insumoId.Value);
                    await cmdUpdI.ExecuteNonQueryAsync();
                }

                await using (var cmdK = new NpgsqlCommand(@"
                    INSERT INTO movimientos_kardex (
                        granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora,
                        cantidad, costo_unitario_usd, saldo_stock_resultante,
                        documento_referencia, proveedor, responsable_id, observaciones
                    ) VALUES (
                        @granja, @iid, @sid, 'entrada_compra', NOW(),
                        @cant, @costoU, @saldo,
                        @doc, @prov, @uid, @obs
                    );", conn, tx))
                {
                    cmdK.Parameters.AddWithValue("granja", granjaId);
                    cmdK.Parameters.AddWithValue("iid", insumoId.Value);
                    cmdK.Parameters.AddWithValue("sid", sid.Value);
                    cmdK.Parameters.AddWithValue("cant", incrementoReal);
                    cmdK.Parameters.AddWithValue("costoU", costoUnitMov);
                    cmdK.Parameters.AddWithValue("saldo", nuevoStockIns);
                    cmdK.Parameters.AddWithValue("doc", string.IsNullOrWhiteSpace(documentoRef) ? $"RECARGA-{codSilo}" : documentoRef.Trim());
                    cmdK.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(proveedor) ? "Recepción Directa Silo" : proveedor.Trim());
                    cmdK.Parameters.AddWithValue("uid", CurrentUserIdDb);
                    cmdK.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? $"Recarga rápida en {nomSilo}" : observaciones.Trim());
                    await cmdK.ExecuteNonQueryAsync();
                }
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            return (true, $"Silo {codSilo} recargado (+{incrementoReal:N0} kg). Nivel actual: {nuevoNivel:N0} / {capMax:N0} kg.", nuevoNivel);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error recargando silo rápido");
            return (false, "No se pudo recargar el silo.", 0m);
        }
    }

    // =========================================================================
    // 16. EXPORTACIONES CSV COMPATIBLES CON EXCEL (UTF-8 BOM)
    // =========================================================================

    private static string CsvEscape(object? value)
    {
        var s = value?.ToString() ?? "";
        if (s.Contains('"') || s.Contains(',') || s.Contains('\n') || s.Contains('\r'))
            return $"\"{s.Replace("\"", "\"\"")}\"";
        return s;
    }

    private static byte[] ToUtf8BomBytes(StringBuilder sb)
    {
        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    public async Task<byte[]> GenerarCsvGastosAsync(string? loteFiltro = null)
    {
        var data = await GetPresupuestosDataAsync(loteFiltro);
        var sb = new StringBuilder();
        sb.AppendLine("Fecha,Lote,Centro de Costo,Naturaleza,Categoria Contable,Planificado,Concepto,Proveedor/Factura,Monto USD,Monto NIO (C$)");
        foreach (var g in data.GastosRecientes)
        {
            var esFijo = string.Equals(g.NaturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase);
            sb.AppendLine(string.Join(",",
                CsvEscape(g.Fecha.ToString("yyyy-MM-dd")),
                CsvEscape(g.LoteCodigo),
                CsvEscape(g.CentroCosto),
                CsvEscape(esFijo ? "Fijo / Estático" : "Variable"),
                CsvEscape(g.CategoriaContable),
                CsvEscape(g.EsPlanificado ? "Sí" : "No"),
                CsvEscape(g.Concepto),
                CsvEscape(g.Proveedor),
                CsvEscape(g.MontoUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(Math.Round(g.MontoUsd * TasaCambioOficial, 2).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
            ));
        }
        return ToUtf8BomBytes(sb);
    }

    public async Task<byte[]> GenerarCsvVentasAsync(string? loteFiltro = null)
    {
        var data = await GetVentasPageDataAsync(loteFiltro);
        var sb = new StringBuilder();
        sb.AppendLine("Fecha,Lote,Comprador,Cabezas,Peso Total Kg,Precio Kg USD,Ingreso Bruto USD,Descuentos USD,Ingreso Neto USD,Costo Producido USD,Margen Bruto USD,Observaciones");
        foreach (var v in data.Liquidaciones)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(v.FechaVenta.ToString("yyyy-MM-dd")),
                CsvEscape(v.CodigoLote),
                CsvEscape(v.ClienteComprador),
                CsvEscape(v.CabezasVendidas),
                CsvEscape(v.PesoTotalKg.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.PrecioKgUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.MontoBrutoUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.DescuentosTransporteUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.IngresoNetoUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.CostoTotalProducidoUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.MargenBrutoUsd.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(v.Observaciones)
            ));
        }
        return ToUtf8BomBytes(sb);
    }

    public async Task<byte[]> GenerarCsvCerdosAsync(string? etapa = null)
    {
        var data = await GetCerdosPageDataAsync(etapa, null);
        var sb = new StringBuilder();
        sb.AppendLine("Crotal,RFID,Sexo,Fecha Nacimiento,Dias Vida,Etapa,Peso Kg,Jaula,Galpon,Lote,Origen,Genetica,Estado Sanitario,Proxima Vacuna");
        foreach (var c in data.Cerdos)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(c.Crotal),
                CsvEscape(c.Rfid),
                CsvEscape(c.Sexo),
                CsvEscape(c.FechaNacimiento.ToString("yyyy-MM-dd")),
                CsvEscape(c.DiasVida),
                CsvEscape(c.EtapaActual),
                CsvEscape(c.PesoActualKg.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(c.JaulaCodigo),
                CsvEscape(c.GalponNombre),
                CsvEscape(c.LoteCodigo),
                CsvEscape(c.OrigenIngreso == "compra_externa" ? "Compra Externa" : "Nacimiento en Granja"),
                CsvEscape(c.LineaGenetica),
                CsvEscape(c.EstatusSanitario),
                CsvEscape(c.ProximaVacunaNombre)
            ));
        }
        return ToUtf8BomBytes(sb);
    }

    public async Task<byte[]> GenerarCsvInventarioAsync()
    {
        var inv = await GetInventarioDataAsync();
        var sb = new StringBuilder();
        sb.AppendLine("SKU,Nombre Insumo,Categoria,Unidad,Stock Actual,Stock Minimo,Estado Stock,Silo");
        foreach (var i in inv.Insumos)
        {
            sb.AppendLine(string.Join(",",
                CsvEscape(i.Sku),
                CsvEscape(i.Nombre),
                CsvEscape(i.Categoria),
                CsvEscape(i.Unidad),
                CsvEscape(i.StockActual.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(i.StockMinimo.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)),
                CsvEscape(i.Estado),
                CsvEscape(i.Ubicacion)
            ));
        }
        return ToUtf8BomBytes(sb);
    }
}

// =========================================================================
// MODELOS & DTOs DINÁMICOS (VENTAS, PESAJES, TRASLADOS, PROTOCOLOS MÓVIL)
// =========================================================================

public class VentasPageViewModel
{
    public decimal TotalIngresosBrutosUsd { get; set; }
    public decimal TotalDescuentosUsd { get; set; }
    public decimal TotalIngresosNetosUsd { get; set; }
    public decimal TotalCostoProducidoUsd { get; set; }
    public decimal TotalMargenBrutoUsd { get; set; }
    public int TotalCabezasVendidas { get; set; }
    public decimal TotalKgVendidos { get; set; }
    public decimal PrecioPromedioKgUsd { get; set; }
    public decimal MargenPctGlobal => TotalIngresosNetosUsd > 0 ? Math.Round((TotalMargenBrutoUsd / TotalIngresosNetosUsd) * 100m, 1) : 0m;
    public List<LiquidacionVentaItem> Liquidaciones { get; set; } = new();
    public List<LoteDisponibleVentaItem> LotesActivos { get; set; } = new();
    public List<string> LotesFiltro { get; set; } = new();
}

public class LoteDisponibleVentaItem
{
    public Guid Id { get; set; }
    public string CodigoLote { get; set; } = "";
    public string Etapa { get; set; } = "";
    public string GalponNombre { get; set; } = "";
    public int CabezasActuales { get; set; }
    public decimal PesoPromedioKg { get; set; }
    public decimal CostoAcumuladoUsd { get; set; }
}

public class LiquidacionVentaItem
{
    public Guid Id { get; set; }
    public Guid LoteId { get; set; }
    public string CodigoLote { get; set; } = "";
    public DateTime FechaVenta { get; set; }
    public string ClienteComprador { get; set; } = "";
    public int CabezasVendidas { get; set; }
    public decimal PesoTotalKg { get; set; }
    public decimal PesoPromedioKg => CabezasVendidas > 0 ? Math.Round(PesoTotalKg / CabezasVendidas, 2) : 0m;
    public decimal PrecioKgUsd { get; set; }
    public decimal MontoBrutoUsd { get; set; }
    public decimal DescuentosTransporteUsd { get; set; }
    public decimal IngresoNetoUsd { get; set; }
    public decimal CostoTotalProducidoUsd { get; set; }
    public decimal MargenBrutoUsd { get; set; }
    public decimal MargenPct => IngresoNetoUsd > 0 ? Math.Round((MargenBrutoUsd / IngresoNetoUsd) * 100m, 1) : 0m;
    public decimal? RendimientoCanalPct { get; set; }
    public string MonedaOriginal { get; set; } = "USD";
    public decimal PrecioOriginalUnitario { get; set; }
    public string UnidadPesoVenta { get; set; } = "kg";
    public string Observaciones { get; set; } = "";
}

public class LiquidacionVentaInput
{
    public Guid? LoteId { get; set; }
    public string? CodigoLote { get; set; }
    public string ClienteComprador { get; set; } = "";
    public DateTime FechaVenta { get; set; } = DateTime.Today;
    public int CabezasVendidas { get; set; }
    public decimal PesoTotal { get; set; }
    public string UnidadPeso { get; set; } = "kg";
    public decimal PrecioUnitario { get; set; }
    public string Moneda { get; set; } = "USD";
    public decimal DescuentosTransporte { get; set; }
    public decimal? CostoProducidoUsd { get; set; }
    public decimal? RendimientoCanalPct { get; set; }
    public bool CerrarLote { get; set; } = true;
    public string? Observaciones { get; set; }
}

public class TrasladoJaulaRequest
{
    public List<Guid>? CerdoIds { get; set; }
    public Guid? JaulaOrigenId { get; set; }
    public Guid JaulaDestinoId { get; set; }
    public string? NuevaEtapa { get; set; }
    public string? Observaciones { get; set; }
}

public class PesajeInputModel
{
    public Guid? LoteId { get; set; }
    public string? LoteCodigo { get; set; }
    public Guid? CerdoId { get; set; }
    public string? Crotal { get; set; }
    public Guid? JaulaCorralId { get; set; }
    public string? JaulaCodigo { get; set; }
    public DateTime FechaPesaje { get; set; } = DateTime.Today;
    public string TipoPesaje { get; set; } = "muestreo_estadistico";
    public int CabezasPesadas { get; set; } = 1;
    public decimal PesoTotalKg { get; set; }
    public decimal PesoPromedioKg { get; set; }
    public string? Observaciones { get; set; }
}

public class RecargaSiloRequest
{
    public Guid? SiloId { get; set; }
    public string? SiloCodigo { get; set; }
    public decimal CantidadKg { get; set; }
    public decimal? CostoTotalUsd { get; set; }
    public string? Proveedor { get; set; }
    public string? DocumentoRef { get; set; }
    public string? Observaciones { get; set; }
}

public record CatalogoProtocoloMovilDto(
    string CodigoPlan,
    string Nombre,
    string EtapaAplicacion,
    int DiaVida,
    string TipoBiologico,
    string DosisRecomendada,
    string ViaAdministracion);

public class SyncTrasladoJaulaDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("crotales")]
    public List<string>? Crotales { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("jaulaOrigenCodigo")]
    public string? JaulaOrigenCodigo { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("jaulaDestinoCodigo")]
    public string JaulaDestinoCodigo { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("nuevaEtapa")]
    public string? NuevaEtapa { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string? Observaciones { get; set; }
}

public class SyncPesajeDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("crotal")]
    public string? Crotal { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string? LoteCodigo { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("jaulaCodigo")]
    public string? JaulaCodigo { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("cabezasPesadas")]
    public int CabezasPesadas { get; set; } = 1;
    [System.Text.Json.Serialization.JsonPropertyName("pesoTotalKg")]
    public decimal PesoTotalKg { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("pesoPromedioKg")]
    public decimal PesoPromedioKg { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("fechaRegistroMs")]
    public long FechaRegistroMs { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string? Observaciones { get; set; }
}

public class SyncRecargaSiloDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("siloCodigo")]
    public string SiloCodigo { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("cantidadKg")]
    public decimal CantidadKg { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("costoTotalUsd")]
    public decimal? CostoTotalUsd { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("proveedor")]
    public string? Proveedor { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("documentoRef")]
    public string? DocumentoRef { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string? Observaciones { get; set; }
}

public class SyncVentaCampoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string LoteCodigo { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("clienteComprador")]
    public string ClienteComprador { get; set; } = "";
    [System.Text.Json.Serialization.JsonPropertyName("cabezasVendidas")]
    public int CabezasVendidas { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("pesoTotal")]
    public decimal PesoTotal { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("unidadPeso")]
    public string UnidadPeso { get; set; } = "kg";
    [System.Text.Json.Serialization.JsonPropertyName("precioUnitario")]
    public decimal PrecioUnitario { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("moneda")]
    public string Moneda { get; set; } = "USD";
    [System.Text.Json.Serialization.JsonPropertyName("descuentosTransporte")]
    public decimal DescuentosTransporte { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("cerrarLote")]
    public bool CerrarLote { get; set; } = true;
    [System.Text.Json.Serialization.JsonPropertyName("fechaRegistroMs")]
    public long FechaRegistroMs { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string? Observaciones { get; set; }
}
