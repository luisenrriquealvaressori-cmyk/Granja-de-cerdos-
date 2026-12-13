using Npgsql;

namespace WEB.Services;

public partial class AgroPigDataService
{
    public async Task EnsureAlimentacionEtapasSchemaAsync(NpgsqlConnection conn)
    {
        var alterSqls = new[]
        {
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS calidad_alimento VARCHAR(50) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS etapa_destino VARCHAR(100) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS fin_alimentacion VARCHAR(40) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS dia_inicio_vida INT NULL;",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS dia_fin_vida INT NULL;",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS marca VARCHAR(80) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS proveedor_nombre VARCHAR(120) NOT NULL DEFAULT '';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS calidad_alimento VARCHAR(50) NOT NULL DEFAULT '';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS etapa_destino VARCHAR(100) NOT NULL DEFAULT '';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS fin_alimentacion VARCHAR(40) NOT NULL DEFAULT '';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS dia_inicio_vida INT NULL;",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS dia_fin_vida INT NULL;",
            "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS tipo_proveedor VARCHAR(40) NOT NULL DEFAULT 'alimento';",
            "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS color_hex VARCHAR(16) NOT NULL DEFAULT '#15803d';",
            "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS marca_principal VARCHAR(100) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS estado_fisico VARCHAR(20) NOT NULL DEFAULT 'solido';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS presentacion VARCHAR(120) NOT NULL DEFAULT '';",
            "ALTER TABLE insumos_catalogo ADD COLUMN IF NOT EXISTS logo_url TEXT NULL;",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS estado_fisico VARCHAR(20) NOT NULL DEFAULT 'solido';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS presentacion VARCHAR(120) NOT NULL DEFAULT '';",
            "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS logo_url TEXT NULL;",
            "UPDATE insumos_catalogo SET estado_fisico = 'liquido' WHERE estado_fisico = 'solido' AND COALESCE(presentacion, '') = '' AND (lower(unidad_medida) IN ('ml','cc','l','lt','lts','litro','litros','dosis') OR lower(unidad_medida) LIKE 'frasco%' OR lower(unidad_medida) LIKE 'gal%' OR lower(unidad_medida) LIKE 'bid%');",
            "UPDATE catalogo_proveedores_productos SET estado_fisico = 'liquido' WHERE estado_fisico = 'solido' AND COALESCE(presentacion, '') = '' AND (lower(unidad_medida) IN ('ml','cc','l','lt','lts','litro','litros','dosis') OR lower(unidad_medida) LIKE 'frasco%' OR lower(unidad_medida) LIKE 'gal%' OR lower(unidad_medida) LIKE 'bid%');",
            "ALTER TABLE liquidaciones_ventas ALTER COLUMN lote_id DROP NOT NULL;",
            "ALTER TABLE liquidaciones_ventas ADD COLUMN IF NOT EXISTS modalidad_venta VARCHAR(30) NOT NULL DEFAULT 'peso_vivo';",
            "ALTER TABLE liquidaciones_ventas ADD COLUMN IF NOT EXISTS chapas_vendidas TEXT NOT NULL DEFAULT '';"
        };

        for (int i = 0; i < alterSqls.Length; i++)
        {
            await EjecutarMigracionSeguraAsync(conn, alterSqls[i], $"alim_etapas_{i + 1}");
        }

        try
        {
            await SeedVelacsaCapasaCartillaAsync(conn);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nota al sembrar cartilla VELACSA CAPASA");
        }
    }

    private sealed record CapasaFeedSeed(
        string Sku,
        string Nombre,
        decimal PrecioUsd,
        string Calidad,
        string FinAlimentacion,
        string EtapaDestino,
        int DiaInicioVida,
        int DiaFinVida,
        string Descripcion
    );

    public async Task SeedVelacsaCapasaCartillaAsync(NpgsqlConnection conn)
    {
        // 1. Asegurar categoría ALIM (Alimento Balanceado)
        Guid catAlimId;
        await using (var cmdCat = new NpgsqlCommand(
            "SELECT id FROM categorias_insumos WHERE upper(codigo) = 'ALIM' OR nombre ILIKE '%alimento balanceado%' LIMIT 1;", conn))
        {
            var res = await cmdCat.ExecuteScalarAsync();
            if (res != null && res != DBNull.Value)
            {
                catAlimId = (Guid)res;
            }
            else
            {
                catAlimId = Guid.NewGuid();
                await using var cmdInsCat = new NpgsqlCommand(
                    "INSERT INTO categorias_insumos (id, codigo, nombre) VALUES (@id, 'ALIM', 'Alimento Balanceado');", conn);
                cmdInsCat.Parameters.AddWithValue("id", catAlimId);
                await cmdInsCat.ExecuteNonQueryAsync();
            }
        }

        // 2. Asegurar proveedor VELACSA
        Guid velacsaId;
        await using (var cmdProv = new NpgsqlCommand(
            "SELECT id FROM proveedores WHERE codigo = 'PROV-VELACSA' OR lower(nombre_comercial) = 'velacsa' LIMIT 1;", conn))
        {
            var res = await cmdProv.ExecuteScalarAsync();
            if (res != null && res != DBNull.Value)
            {
                velacsaId = (Guid)res;
                await using var cmdUpdV = new NpgsqlCommand(@"
                    UPDATE proveedores
                    SET tipo_proveedor = CASE WHEN COALESCE(tipo_proveedor,'') = '' THEN 'alimento' ELSE tipo_proveedor END,
                        color_hex = CASE WHEN COALESCE(color_hex,'') = '' THEN '#15803d' ELSE color_hex END,
                        marca_principal = CASE WHEN COALESCE(marca_principal,'') = '' THEN 'CAPASA' ELSE marca_principal END
                    WHERE id = @id;", conn);
                cmdUpdV.Parameters.AddWithValue("id", velacsaId);
                await cmdUpdV.ExecuteNonQueryAsync();
            }
            else
            {
                velacsaId = Guid.NewGuid();
                await using var cmdInsProv = new NpgsqlCommand(@"
                    INSERT INTO proveedores (
                        id, granja_id, codigo, nombre_comercial, razon_social, condiciones_pago,
                        tipo_proveedor, color_hex, marca_principal, activo
                    ) VALUES (
                        @id, @granja, 'PROV-VELACSA', 'VELACSA', 'VELACSA - Distribuidor Oficial Alimentos CAPASA', 'Contado / Crédito 15 días',
                        'alimento', '#15803d', 'CAPASA', TRUE
                    );", conn);
                cmdInsProv.Parameters.AddWithValue("id", velacsaId);
                cmdInsProv.Parameters.AddWithValue("granja", DefaultGranjaId);
                await cmdInsProv.ExecuteNonQueryAsync();
            }
        }

        // 3. Cartilla oficial porcina CAPASA (Engorde + Reproducción, proveedor VELACSA)
        var items = new[]
        {
            new CapasaFeedSeed(
                "CAP-PRE1", "CAPASA Pre Inicio 1", 50.15m, "Super Premium", "engorde_y_reproduccion",
                "Pre-Inicio 1 (Día 5 al 28)", 5, 28,
                "Consumo del día 5 al 28 después de nacido (Lactancia / Pre-destete). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-PRE2", "CAPASA Pre Inicio 2", 41.75m, "Super Premium", "engorde_y_reproduccion",
                "Pre-Inicio 2 (Día 29 al 70)", 29, 70,
                "Consumo del día 29 al 70 después de nacido (Precebo / Semanas 5 a 10). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-INI", "CAPASA Inicio Cerdos", 37.95m, "Premium", "engorde_y_reproduccion",
                "Inicio Cerdos (Semana 11 a 14)", 71, 98,
                "Consumo semana 11 a 14 después de nacido (Día 71 al 98). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-SDEV", "CAPASA Superdesarrollo", 33.91m, "Premium", "engorde_y_reproduccion",
                "Superdesarrollo (Semana 15 a 18)", 99, 126,
                "Consumo semana 15 a 18 después de nacido (Día 99 al 126). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-FIN", "CAPASA Finalizador", 35.08m, "Premium", "engorde",
                "Finalizador (Semana 19 a 22)", 127, 154,
                "Consumo semana 19 a 22 (Día 127 al 154, etapa final de engorde). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-REEM", "CAPASA Reemplazo Genexus", 34.23m, "Premium", "reproduccion",
                "Reemplazo / Primerizas (Semana 15 a Monta)", 99, 240,
                "Cachorras de reemplazo desde semana 15 hasta la monta (Día 99 al 240). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-GEST", "CAPASA Gestación Genesus", 31.99m, "Premium", "reproduccion",
                "Gestación (Monta y Gestación)", 240, 999,
                "Cerdas en monta y gestación activa (Día 240+ / reproductoras). Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-LACT", "CAPASA Lactogenesus", 37.00m, "Super Premium", "reproduccion",
                "Lactancia (Pre-Parto y Maternidad)", 240, 999,
                "Cerdas en pre-parto y lactancia en sala de maternidad. Marca CAPASA · Proveedor VELACSA."
            ),
            new CapasaFeedSeed(
                "CAP-VERR", "CAPASA Verralacsa", 38.00m, "Super Premium", "reproduccion",
                "Verracos / Maternidad (Pre-Parto y Maternidad)", 240, 999,
                "Reproductores Verralacsa para pre-parto, maternidad y verracos. Marca CAPASA · Proveedor VELACSA."
            )
        };

        const decimal tc = 36.80m;

        foreach (var item in items)
        {
            Guid? insumoId = null;
            await using (var cmdFind = new NpgsqlCommand(
                "SELECT id FROM insumos_catalogo WHERE upper(codigo_sku) = upper(@sku) LIMIT 1;", conn))
            {
                cmdFind.Parameters.AddWithValue("sku", item.Sku);
                var existing = await cmdFind.ExecuteScalarAsync();
                if (existing != null && existing != DBNull.Value)
                {
                    insumoId = (Guid)existing;
                    await using var cmdFill = new NpgsqlCommand(@"
                        UPDATE insumos_catalogo
                        SET calidad_alimento = CASE WHEN COALESCE(calidad_alimento,'') = '' THEN @cal ELSE calidad_alimento END,
                            etapa_destino = CASE WHEN COALESCE(etapa_destino,'') = '' THEN @etapa ELSE etapa_destino END,
                            fin_alimentacion = CASE WHEN COALESCE(fin_alimentacion,'') = '' THEN @fin ELSE fin_alimentacion END,
                            dia_inicio_vida = COALESCE(dia_inicio_vida, @dIni),
                            dia_fin_vida = COALESCE(dia_fin_vida, @dFin),
                            marca = CASE WHEN COALESCE(marca,'') = '' THEN 'CAPASA' ELSE marca END,
                            proveedor_nombre = CASE WHEN COALESCE(proveedor_nombre,'') = '' THEN 'VELACSA' ELSE proveedor_nombre END
                        WHERE id = @id;", conn);
                    cmdFill.Parameters.AddWithValue("id", insumoId.Value);
                    cmdFill.Parameters.AddWithValue("cal", item.Calidad);
                    cmdFill.Parameters.AddWithValue("etapa", item.EtapaDestino);
                    cmdFill.Parameters.AddWithValue("fin", item.FinAlimentacion);
                    cmdFill.Parameters.AddWithValue("dIni", item.DiaInicioVida);
                    cmdFill.Parameters.AddWithValue("dFin", item.DiaFinVida);
                    await cmdFill.ExecuteNonQueryAsync();
                }
            }

            if (!insumoId.HasValue)
            {
                insumoId = Guid.NewGuid();
                await using var cmdIns = new NpgsqlCommand(@"
                    INSERT INTO insumos_catalogo (
                        id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida,
                        stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd,
                        estado_stock, descripcion, calidad_alimento, etapa_destino, fin_alimentacion,
                        dia_inicio_vida, dia_fin_vida, marca, proveedor_nombre, activo
                    ) VALUES (
                        @id, @granja, @cat, @sku, @nom, 'Sacos',
                        0, 5, @costo,
                        'reabastecer_urgente', @desc, @cal, @etapa, @fin,
                        @dIni, @dFin, 'CAPASA', 'VELACSA', TRUE
                    );", conn);
                cmdIns.Parameters.AddWithValue("id", insumoId.Value);
                cmdIns.Parameters.AddWithValue("granja", DefaultGranjaId);
                cmdIns.Parameters.AddWithValue("cat", catAlimId);
                cmdIns.Parameters.AddWithValue("sku", item.Sku);
                cmdIns.Parameters.AddWithValue("nom", item.Nombre);
                cmdIns.Parameters.AddWithValue("costo", item.PrecioUsd);
                cmdIns.Parameters.AddWithValue("desc", item.Descripcion);
                cmdIns.Parameters.AddWithValue("cal", item.Calidad);
                cmdIns.Parameters.AddWithValue("etapa", item.EtapaDestino);
                cmdIns.Parameters.AddWithValue("fin", item.FinAlimentacion);
                cmdIns.Parameters.AddWithValue("dIni", item.DiaInicioVida);
                cmdIns.Parameters.AddWithValue("dFin", item.DiaFinVida);
                await cmdIns.ExecuteNonQueryAsync();
            }

            // Vincular producto en catálogo de compras del proveedor VELACSA
            bool existeProd;
            await using (var cmdFindP = new NpgsqlCommand(@"
                SELECT 1 FROM catalogo_proveedores_productos
                WHERE proveedor_id = @prov AND upper(codigo_producto) = upper(@cod)
                LIMIT 1;", conn))
            {
                cmdFindP.Parameters.AddWithValue("prov", velacsaId);
                cmdFindP.Parameters.AddWithValue("cod", item.Sku);
                existeProd = await cmdFindP.ExecuteScalarAsync() != null;
            }

            if (!existeProd)
            {
                decimal precioNio = Math.Round(item.PrecioUsd * tc, 2);
                await using var cmdInsP = new NpgsqlCommand(@"
                    INSERT INTO catalogo_proveedores_productos (
                        proveedor_id, insumo_id, codigo_producto, nombre_producto, marca,
                        unidad_medida, precio_unitario_usd, precio_unitario_nio,
                        notas_promocion, calidad_alimento, etapa_destino, fin_alimentacion,
                        dia_inicio_vida, dia_fin_vida, activo
                    ) VALUES (
                        @prov, @insId, @cod, @nom, 'CAPASA',
                        'Sacos', @pusd, @pnio,
                        @notas, @cal, @etapa, @fin,
                        @dIni, @dFin, TRUE
                    );", conn);
                cmdInsP.Parameters.AddWithValue("prov", velacsaId);
                cmdInsP.Parameters.AddWithValue("insId", insumoId.Value);
                cmdInsP.Parameters.AddWithValue("cod", item.Sku);
                cmdInsP.Parameters.AddWithValue("nom", item.Nombre);
                cmdInsP.Parameters.AddWithValue("pusd", item.PrecioUsd);
                cmdInsP.Parameters.AddWithValue("pnio", precioNio);
                cmdInsP.Parameters.AddWithValue("notas", $"{item.EtapaDestino} · Calidad {item.Calidad}");
                cmdInsP.Parameters.AddWithValue("cal", item.Calidad);
                cmdInsP.Parameters.AddWithValue("etapa", item.EtapaDestino);
                cmdInsP.Parameters.AddWithValue("fin", item.FinAlimentacion);
                cmdInsP.Parameters.AddWithValue("dIni", item.DiaInicioVida);
                cmdInsP.Parameters.AddWithValue("dFin", item.DiaFinVida);
                await cmdInsP.ExecuteNonQueryAsync();
            }
        }
    }

    public async Task<List<LoteEdadAlimentacionItem>> GetLotesPorEtapaAlimentacionAsync(NpgsqlConnection conn)
    {
        var list = new List<LoteEdadAlimentacionItem>();
        try
        {
            await using var cmd = new NpgsqlCommand(@"
                SELECT l.codigo_lote,
                       COALESCE(g.nombre, 'Sin galpón'),
                       COALESCE(l.etapa_zootecnica, ''),
                       COALESCE(l.fin_productivo, 'engorde'),
                       GREATEST(COALESCE(l.cantidad_actual_cabezas, l.cantidad_actual, 0), 0),
                       COALESCE(
                           (SELECT ROUND(AVG(GREATEST(0, CURRENT_DATE - ci.fecha_nacimiento)))::int
                            FROM cerdos_individuales ci
                            WHERE ci.lote_id = l.id AND ci.activo = TRUE),
                           GREATEST(0, (CURRENT_DATE - l.fecha_inicio)::int),
                           0
                       )
                FROM lotes_produccion l
                LEFT JOIN galpones_naves g ON g.id = l.galpon_id
                WHERE l.estado = 'activo'
                ORDER BY l.codigo_lote;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                list.Add(new LoteEdadAlimentacionItem
                {
                    CodigoLote = r.GetString(0),
                    Galpon = r.GetString(1),
                    Etapa = r.GetString(2),
                    FinProductivo = r.GetString(3),
                    Cabezas = r.GetInt32(4),
                    EdadPromedioDias = r.GetInt32(5)
                });
            }
        }
        catch { /* Resiliente */ }
        return list;
    }

    public static string NormalizarEstadoFisico(string? raw, string? unidadHint = null)
    {
        var r = (raw ?? "").Trim().ToLowerInvariant();
        if (r is "liquido" or "líquido" or "liq" or "liquid") return "liquido";
        if (r is "unidad" or "pieza" or "uds" or "unit") return "unidad";
        if (r is "solido" or "sólido" or "sol" or "solid") return "solido";

        var u = (unidadHint ?? "").Trim().ToLowerInvariant();
        if (u.Contains("ml") || u == "cc" || u.Contains("litro") || u.Contains("gal") || u.Contains("frasco") || u.Contains("bid") || u.Contains("dosis"))
            return "liquido";
        if (u.Contains("unidad") || u.Contains("caja") || u.Contains("paquete") || u.Contains("kit") || u.Contains("par") || u.Contains("rollo") || u.Contains("metro"))
            return "unidad";
        return "solido";
    }

    public static string? SanitizarLogoInsumoUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var clean = raw.Trim();
        if (clean.Length > 600_000) return null;
        if (clean.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || clean.StartsWith('/'))
        {
            return clean;
        }
        return null;
    }
}

public class LoteEdadAlimentacionItem
{
    public string CodigoLote { get; set; } = "";
    public string Galpon { get; set; } = "";
    public string Etapa { get; set; } = "";
    public string FinProductivo { get; set; } = "engorde";
    public int Cabezas { get; set; }
    public int EdadPromedioDias { get; set; }
}
