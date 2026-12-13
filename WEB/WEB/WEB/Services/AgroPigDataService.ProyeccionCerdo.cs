using Npgsql;

namespace WEB.Services;

public partial class AgroPigDataService
{
    private sealed record EtapaNutricionalDefinicion(
        string Etapa,
        int DiaInicio,
        int DiaFin,
        decimal ConsumoDiarioKg,
        string KeywordsNombre,
        decimal PrecioSacoReferenciaUsd,
        string AlimentoFallbackNombre
    );

    private sealed record InsumoAlimentoDb(
        string Nombre,
        string Marca,
        string ProveedorNombre,
        string Calidad,
        string Unidad,
        decimal StockActual,
        decimal CostoUnitarioUsd,
        int? DiaInicio,
        int? DiaFin,
        string EtapaDestino
    );

    private sealed record InsumoFarmaciaDb(
        string Nombre,
        string Unidad,
        decimal CostoUnitarioUsd
    );

    private static readonly EtapaNutricionalDefinicion[] EtapasEngordeEstandar =
    {
        new("Pre-Inicio 1 (Lactancia / Destete temprano)", 5, 28, 0.16m, "pre inicio 1|pre-inicio 1|preiniciador 1", 50.15m, "CAPASA Pre Inicio 1"),
        new("Pre-Inicio 2 (Precebo)", 29, 70, 0.68m, "pre inicio 2|pre-inicio 2|precebo", 41.75m, "CAPASA Pre Inicio 2"),
        new("Inicio Cerdos (Desarrollo temprano)", 71, 98, 1.45m, "inicio cerdos|inicio", 37.95m, "CAPASA Inicio Cerdos"),
        new("Superdesarrollo (Crecimiento)", 99, 126, 2.25m, "superdesarrollo|crecimiento|desarrollo", 33.91m, "CAPASA Superdesarrollo"),
        new("Finalizador (Engorde a mercado)", 127, 154, 2.85m, "finalizador|engorde", 35.08m, "CAPASA Finalizador")
    };

    private static readonly EtapaNutricionalDefinicion[] EtapasReproduccionEstandar =
    {
        new("Pre-Inicio 1 (Lactancia / Destete temprano)", 5, 28, 0.16m, "pre inicio 1|pre-inicio 1|preiniciador 1", 50.15m, "CAPASA Pre Inicio 1"),
        new("Pre-Inicio 2 (Precebo)", 29, 70, 0.68m, "pre inicio 2|pre-inicio 2|precebo", 41.75m, "CAPASA Pre Inicio 2"),
        new("Inicio Cerdos (Desarrollo temprano)", 71, 98, 1.45m, "inicio cerdos|inicio", 37.95m, "CAPASA Inicio Cerdos"),
        new("Reemplazo / Primerizas (Semana 15 a Monta)", 99, 240, 2.40m, "reemplazo|genexus|primeriza", 34.23m, "CAPASA Reemplazo Genexus"),
        new("Gestación / Reproducción Activa (Adulto)", 241, 300, 2.60m, "gestaci|verralacsa|lactogenesus", 31.99m, "CAPASA Gestación Genesus")
    };

    private static decimal ConvertirPrecioUnidadAKg(decimal costoUnitarioUsd, string? unidad)
    {
        if (costoUnitarioUsd <= 0m) return 0m;
        var u = (unidad ?? "").Trim().ToLowerInvariant();
        if (u.Contains("40 kg") || u.Contains("40kg")) return Math.Round(costoUnitarioUsd / 40m, 4);
        if (u.Contains("25 kg") || u.Contains("25kg")) return Math.Round(costoUnitarioUsd / 25m, 4);
        if (u.Contains("qq") || u.Contains("100 lb") || u.Contains("saco") || u.Contains("bulto"))
            return Math.Round(costoUnitarioUsd / 45.3592m, 4);
        if (u is "tn" or "ton" || u.Contains("tonelada"))
            return Math.Round(costoUnitarioUsd / 1000m, 4);
        if (u is "lb" or "lbs" or "libra" or "libras")
            return Math.Round(costoUnitarioUsd * LbsPorKg, 4);
        return Math.Round(costoUnitarioUsd, 4);
    }

    private static decimal ConvertirPrecioFarmaciaAPorDosis(decimal costoUnitarioUsd, string? unidad, decimal mlPorDosis)
    {
        if (costoUnitarioUsd <= 0m) return 0m;
        var u = (unidad ?? "").Trim().ToLowerInvariant();
        if (u.Contains("dosis")) return Math.Round(costoUnitarioUsd, 2);
        if (u.Contains("100 ml") || u.Contains("100ml")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 100m), 2);
        if (u.Contains("50 ml") || u.Contains("50ml")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 50m), 2);
        if (u.Contains("20 ml") || u.Contains("20ml")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 20m), 2);
        if (u.Contains("250 ml") || u.Contains("250ml")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 250m), 2);
        if (u.Contains("500 ml") || u.Contains("500ml")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 500m), 2);
        if (u.Contains("1 l") || u.Contains("1l") || u.Contains("litro")) return Math.Round(costoUnitarioUsd * (mlPorDosis / 1000m), 2);
        if (u == "ml" || u == "cc") return Math.Round(costoUnitarioUsd * mlPorDosis, 2);
        return Math.Round(Math.Min(costoUnitarioUsd, costoUnitarioUsd * (mlPorDosis / 50m)), 2);
    }

    private static InsumoAlimentoDb? SeleccionarAlimentoPorEtapa(List<InsumoAlimentoDb> alimentos, EtapaNutricionalDefinicion def)
    {
        var diaMedio = (def.DiaInicio + def.DiaFin) / 2;
        var porRango = alimentos
            .Where(a => a.DiaInicio.HasValue && a.DiaFin.HasValue && diaMedio >= a.DiaInicio.Value && diaMedio <= a.DiaFin.Value)
            .OrderByDescending(a => a.StockActual > 0)
            .ThenBy(a => a.DiaFin!.Value - a.DiaInicio!.Value)
            .FirstOrDefault();
        if (porRango != null) return porRango;

        var keys = def.KeywordsNombre.Split('|', StringSplitOptions.RemoveEmptyEntries);
        return alimentos
            .Where(a =>
            {
                var txt = $"{a.Nombre} {a.EtapaDestino}".ToLowerInvariant();
                return keys.Any(k => txt.Contains(k));
            })
            .OrderByDescending(a => a.StockActual > 0)
            .FirstOrDefault();
    }

    private async Task<(int TotalActivos, decimal ManoObraMesUsd, decimal OtrosFijosMesUsd, string Fuente)> ObtenerContextoHatoYGastosFijosAsync(NpgsqlConnection conn)
    {
        int cerdosInd = 0, cerdasRep = 0, verracosRep = 0;
        try
        {
            await using var cmdHato = new NpgsqlCommand(@"
                SELECT
                    (SELECT COUNT(*) FROM cerdos_individuales WHERE activo = TRUE),
                    (SELECT COUNT(*) FROM cerdas_reproductoras WHERE estado_fisiologico <> 'descartada' AND cerdo_individual_id IS NULL),
                    (SELECT COUNT(*) FROM verracos_semen WHERE activo = TRUE AND cerdo_individual_id IS NULL);", conn);
            await using var rH = await cmdHato.ExecuteReaderAsync();
            if (await rH.ReadAsync())
            {
                cerdosInd = Convert.ToInt32(rH.GetInt64(0));
                cerdasRep = Convert.ToInt32(rH.GetInt64(1));
                verracosRep = Convert.ToInt32(rH.GetInt64(2));
            }
        }
        catch { /* Resiliente */ }

        int totalActivos = Math.Max(1, cerdosInd + cerdasRep + verracosRep);
        decimal moMesUsd = 0m;
        decimal otrosMesUsd = 0m;
        string fuente = "";

        try
        {
            await using var cmdGf = new NpgsqlCommand(@"
                SELECT gf.nombre, COALESCE(gf.categoria_contable, ''), COALESCE(gf.tipo_movimiento, ''),
                       COALESCE(cc.codigo, ''), gf.frecuencia, COALESCE(gf.monto_base_usd, 0),
                       COALESCE(gf.distribuir_en_fechas, TRUE)
                FROM gastos_fijos_plantillas gf
                LEFT JOIN centros_costo cc ON cc.id = gf.centro_costo_id
                WHERE gf.activo = TRUE;", conn);
            await using var rG = await cmdGf.ExecuteReaderAsync();
            int countPlantillas = 0;
            while (await rG.ReadAsync())
            {
                countPlantillas++;
                var nom = rG.GetString(0);
                var cat = rG.GetString(1);
                var tipo = rG.GetString(2);
                var ccCod = rG.GetString(3);
                var freq = (rG.GetString(4) ?? "mensual").Trim().ToLowerInvariant();
                var montoBase = rG.GetDecimal(5);
                var dist = rG.GetBoolean(6);

                decimal mensual = dist
                    ? montoBase
                    : freq switch
                    {
                        "semanal" => montoBase * 4.33m,
                        "quincenal" => montoBase * 2m,
                        "bimestral" => montoBase / 2m,
                        "anual" => montoBase / 12m,
                        _ => montoBase
                    };

                var txt = $"{nom} {cat} {tipo}".ToLowerInvariant();
                bool esManoObra = string.Equals(ccCod, "CC-NOM", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(tipo, "mano_obra", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("mano de obra") || txt.Contains("planilla") || txt.Contains("salario")
                    || txt.Contains("sueldo") || txt.Contains("operario") || txt.Contains("jornal");

                if (esManoObra) moMesUsd += mensual;
                else otrosMesUsd += mensual;
            }
            if (countPlantillas > 0 && (moMesUsd > 0 || otrosMesUsd > 0))
                fuente = $"{countPlantillas} plantilla(s) fija(s) activas de la finca";
        }
        catch { /* Resiliente */ }

        if (moMesUsd <= 0m && otrosMesUsd <= 0m)
        {
            try
            {
                await using var cmdTx = new NpgsqlCommand(@"
                    SELECT COALESCE(cc.codigo, ''), COALESCE(g.tipo_movimiento, ''),
                           COALESCE(g.concepto_detalle, ''), COALESCE(g.naturaleza_gasto, 'variable'),
                           COALESCE(g.monto_usd, 0)
                    FROM gastos_operativos_transacciones g
                    LEFT JOIN centros_costo cc ON cc.id = g.centro_costo_id
                    WHERE g.fecha_contable >= CURRENT_DATE - INTERVAL '30 days'
                      AND (COALESCE(g.naturaleza_gasto, 'variable') = 'fijo' OR COALESCE(cc.codigo, '') IN ('CC-NOM','CC-SERV','CC-MANT'));", conn);
                await using var rT = await cmdTx.ExecuteReaderAsync();
                while (await rT.ReadAsync())
                {
                    var ccCod = rT.GetString(0);
                    var tipo = rT.GetString(1);
                    var det = rT.GetString(2).ToLowerInvariant();
                    var mUsd = rT.GetDecimal(4);
                    if (string.Equals(ccCod, "CC-NOM", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(tipo, "mano_obra", StringComparison.OrdinalIgnoreCase)
                        || det.Contains("mano de obra") || det.Contains("planilla") || det.Contains("salario"))
                        moMesUsd += mUsd;
                    else
                        otrosMesUsd += mUsd;
                }
                if (moMesUsd > 0 || otrosMesUsd > 0)
                    fuente = "Gastos fijos y nómina reales (últimos 30 días)";
            }
            catch { /* Resiliente */ }
        }

        if (moMesUsd <= 0m && otrosMesUsd <= 0m)
        {
            moMesUsd = 250.00m;
            otrosMesUsd = 120.00m;
            fuente = "Estimado base de finca (registra planilla y servicios fijos en /Presupuestos)";
        }

        return (totalActivos, Math.Round(moMesUsd, 2), Math.Round(otrosMesUsd, 2), fuente);
    }

    private async Task<(List<InsumoAlimentoDb> Alimentos, List<InsumoFarmaciaDb> Farmacia)> ObtenerInsumosProyeccionAsync(NpgsqlConnection conn)
    {
        var alimentos = new List<InsumoAlimentoDb>();
        var farmacia = new List<InsumoFarmaciaDb>();

        try
        {
            await using var cmd = new NpgsqlCommand(@"
                SELECT i.nombre, COALESCE(i.marca, ''), COALESCE(i.proveedor_nombre, ''),
                       COALESCE(i.calidad_alimento, ''), COALESCE(i.unidad_medida, 'Sacos'),
                       COALESCE(i.stock_actual, 0), COALESCE(i.costo_unitario_promedio_usd, 0),
                       i.dia_inicio_vida, i.dia_fin_vida, COALESCE(i.etapa_destino, ''),
                       COALESCE(c.codigo, ''), COALESCE(c.nombre, '')
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                WHERE i.activo = TRUE
                ORDER BY COALESCE(i.dia_inicio_vida, 9999), i.nombre;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var catCod = r.GetString(10).ToUpperInvariant();
                var catNom = r.GetString(11).ToLowerInvariant();
                var etapa = r.GetString(9);
                if (catCod is "ALIM" or "PRE" or "CONC" or "SUPL" or "MP" || catNom.Contains("alimento") || !string.IsNullOrWhiteSpace(etapa))
                {
                    alimentos.Add(new InsumoAlimentoDb(
                        r.GetString(0), r.GetString(1), r.GetString(2),
                        r.GetString(3), r.GetString(4), r.GetDecimal(5),
                        r.GetDecimal(6), r.IsDBNull(7) ? null : r.GetInt32(7),
                        r.IsDBNull(8) ? null : r.GetInt32(8), etapa
                    ));
                }
                else
                {
                    farmacia.Add(new InsumoFarmaciaDb(r.GetString(0), r.GetString(4), r.GetDecimal(6)));
                }
            }
        }
        catch { /* Resiliente */ }

        return (alimentos, farmacia);
    }

    private async Task<decimal> ObtenerPrecioMercadoVivoLbNioAsync(NpgsqlConnection conn)
    {
        try
        {
            await using var cmd = new NpgsqlCommand(@"
                SELECT COALESCE(AVG(precio_kg_usd), 0)
                FROM (
                    SELECT NULLIF(COALESCE(NULLIF(precio_kg_usd, 0), precio_por_kg_en_pie_usd, 0), 0) AS precio_kg_usd
                    FROM liquidaciones_ventas
                    WHERE COALESCE(NULLIF(peso_total_kg, 0), peso_en_pie_total_kg, 0) > 0
                    ORDER BY COALESCE(fecha_venta, fecha_liquidacion, CURRENT_DATE) DESC
                    LIMIT 10
                ) t;", conn);
            var res = await cmd.ExecuteScalarAsync();
            if (res != null && res != DBNull.Value)
            {
                var avgUsdKg = Convert.ToDecimal(res);
                if (avgUsdKg > 0m)
                {
                    var avgNioLb = Math.Round((avgUsdKg / LbsPorKg) * TasaCambioOficial, 2);
                    if (avgNioLb >= 40m && avgNioLb <= 125m)
                        return avgNioLb;
                }
            }
        }
        catch { /* Resiliente */ }
        return 65.00m;
    }

    private static (List<VacunaCostoProyeccionDto> Items, decimal YaAplicadoUsd, decimal PendienteUsd) ConstruirPlanSanitarioYCostos(
        int diasVida,
        List<InsumoFarmaciaDb> farmacia,
        List<VacunaHistorialAplicadaDto> historialReal)
    {
        decimal BuscarPrecio(string keywords, decimal mlDosis, decimal fallbackUsd)
        {
            var keys = keywords.Split('|', StringSplitOptions.RemoveEmptyEntries);
            var match = farmacia.FirstOrDefault(f => keys.Any(k => f.Nombre.Contains(k, StringComparison.OrdinalIgnoreCase)));
            if (match == null || match.CostoUnitarioUsd <= 0m) return fallbackUsd;
            var calc = ConvertirPrecioFarmaciaAPorDosis(match.CostoUnitarioUsd, match.Unidad, mlDosis);
            return calc > 0m ? calc : fallbackUsd;
        }

        string BuscarNombre(string keywords, string fallbackNombre)
        {
            var keys = keywords.Split('|', StringSplitOptions.RemoveEmptyEntries);
            var match = farmacia.FirstOrDefault(f => keys.Any(k => f.Nombre.Contains(k, StringComparison.OrdinalIgnoreCase)));
            return match != null ? match.Nombre : fallbackNombre;
        }

        var defs = new[]
        {
            (Dia: 2, Etapa: "Maternidad", Keys: "hierro|complejo b", Ml: 2m, FallbackUsd: 0.45m, FallbackNom: "Hierro Dextrano + Complejo B + B12", Obj: "Prevención de anemia ferropénica neonatal", Dosis: "2 ml IM"),
            (Dia: 4, Etapa: "Maternidad", Keys: "trimeler|toltrazuril|fenacur", Ml: 1m, FallbackUsd: 0.35m, FallbackNom: "Anticoccidial / Coccidiostato oral", Obj: "Control preventivo de coccidiosis en lechones", Dosis: "1 ml oral"),
            (Dia: 18, Etapa: "Pre-destete", Keys: "circo|myco|vacuna", Ml: 2m, FallbackUsd: 2.35m, FallbackNom: "Vacuna Circovirus PCV2 + Mycoplasma", Obj: "Inmunidad respiratoria y síndrome de desgaste", Dosis: "2 ml IM"),
            (Dia: 25, Etapa: "Destete / Precebo", Keys: "catosal|univit|ivermectina|revitafos", Ml: 2m, FallbackUsd: 0.95m, FallbackNom: "Catosal / Univit AD3E + Desparasitante", Obj: "Anti-estrés al destete, vitaminas y control parasitario", Dosis: "1-2 ml IM/SC"),
            (Dia: 45, Etapa: "Precebo", Keys: "peste|colera|respir|trimeler", Ml: 2m, FallbackUsd: 1.40m, FallbackNom: "Vacuna Peste Porcina Clásica (PPC)", Obj: "Inmunización obligatoria de hato", Dosis: "2 ml IM"),
            (Dia: 70, Etapa: "Inicio / Desarrollo", Keys: "fenacur|ivermectina|engordan|vitamina", Ml: 3m, FallbackUsd: 0.85m, FallbackNom: "Desparasitante Interno/Externo + Complejo B", Obj: "Limpieza parasitaria previo a etapa de desarrollo", Dosis: "Según peso (2-3 ml)"),
            (Dia: 105, Etapa: "Engorde", Keys: "revitafos|engordan|dexametazona|antib", Ml: 3m, FallbackUsd: 0.90m, FallbackNom: "Refuerzo Vitamínico / Reserva clínica", Obj: "Optimización metabólica y contingencia en engorde", Dosis: "3 ml IM")
        };

        var items = new List<VacunaCostoProyeccionDto>();
        decimal yaAplicado = 0m;
        decimal pendiente = 0m;

        foreach (var d in defs)
        {
            var costoUsd = BuscarPrecio(d.Keys, d.Ml, d.FallbackUsd);
            var invMatch = BuscarNombre(d.Keys, "");
            var nomProd = string.IsNullOrWhiteSpace(invMatch) ? d.FallbackNom : invMatch;

            var tokens = d.Keys.Split('|', StringSplitOptions.RemoveEmptyEntries);
            bool aplicadaEnHistorial = historialReal.Any(h =>
                tokens.Any(t => h.NombreMedicamento.Contains(t, StringComparison.OrdinalIgnoreCase)
                             || h.Diagnostico.Contains(t, StringComparison.OrdinalIgnoreCase)));
            bool aplicada = aplicadaEnHistorial || diasVida > d.Dia + 7;

            if (aplicada) yaAplicado += costoUsd;
            else pendiente += costoUsd;

            items.Add(new VacunaCostoProyeccionDto
            {
                DiaProgramado = d.Dia,
                Etapa = d.Etapa,
                NombreProducto = d.FallbackNom,
                Objetivo = d.Obj,
                DosisReferencia = d.Dosis,
                InsumoInventarioMatch = invMatch,
                Aplicada = aplicada,
                CostoEstimadoUsd = Math.Round(costoUsd, 2)
            });
        }

        return (items, Math.Round(yaAplicado, 2), Math.Round(pendiente, 2));
    }

    public async Task<ProyeccionEconomicaCerdoDto> CalcularProyeccionEconomicaCerdoAsync(
        NpgsqlConnection conn,
        int diasVida,
        decimal pesoActualKg,
        decimal costoCompraUsd,
        string origenIngreso,
        List<VacunaHistorialAplicadaDto> historialVacunas,
        bool incluirCostos,
        string finProductivo = "engorde",
        string sexo = "")
    {
        var (totalActivos, moMesUsd, otrosMesUsd, fuenteGastos) = await ObtenerContextoHatoYGastosFijosAsync(conn);
        var (alimentos, farmacia) = await ObtenerInsumosProyeccionAsync(conn);
        decimal precioVivoNio = await ObtenerPrecioMercadoVivoLbNioAsync(conn);

        decimal moDiaria = Math.Round(moMesUsd / totalActivos / 30m, 4);
        decimal otrosDiaria = Math.Round(otrosMesUsd / totalActivos / 30m, 4);

        bool esRepro = string.Equals(finProductivo?.Trim(), "reproduccion", StringComparison.OrdinalIgnoreCase);
        bool esMacho = !string.IsNullOrWhiteSpace(sexo) && sexo.Contains("Macho", StringComparison.OrdinalIgnoreCase);
        string propositoLabel = esRepro ? (esMacho ? "Reproducción / Verraco" : "Reproducción / Cerda") : "Engorde / Carne";
        int diasMetaObjetivo = esRepro ? 240 : 154;
        int diasCicloTotal = Math.Max(diasMetaObjetivo, diasVida);
        int diasRestantes = Math.Max(0, diasMetaObjetivo - diasVida);
        int progresoCicloPct = diasMetaObjetivo > 0 ? Math.Clamp((int)Math.Round(diasVida * 100.0 / diasMetaObjetivo), 0, 100) : 100;

        decimal pesoObjetivoBaseKg = esRepro ? (esMacho ? 145m : 135m) : 105m;
        decimal pesoTechoKg = esRepro ? (esMacho ? 175m : 160m) : 125m;
        decimal pesoMetaKg = diasRestantes > 0
            ? Math.Clamp(Math.Round(pesoActualKg + (diasRestantes * 0.72m), 1), Math.Max(pesoObjetivoBaseKg, pesoActualKg), pesoTechoKg)
            : Math.Max(pesoActualKg, pesoObjetivoBaseKg);
        decimal pesoMetaLb = Math.Round(pesoMetaKg * LbsPorKg, 1);
        string metaDesc = esRepro
            ? (esMacho
                ? $"Madurez Reproductiva / Servicio (Día {diasMetaObjetivo} · {pesoMetaKg:0} kg / {pesoMetaLb:0} lb)"
                : $"1ra Monta / Madurez Reproductiva (Día {diasMetaObjetivo} · {pesoMetaKg:0} kg / {pesoMetaLb:0} lb)")
            : $"Salida a Mercado / Carne (Día {diasMetaObjetivo} · {pesoMetaKg:0} kg / {pesoMetaLb:0} lb)";

        var etapasDto = new List<EtapaAlimentoProyeccionDto>();
        decimal totalKgCiclo = 0m;
        decimal totalKgRestante = 0m;
        decimal costoAlimConsumido = 0m;
        decimal costoAlimRestante = 0m;

        string recHoyNom = "";
        string recHoyCal = "";
        string recHoyMarcaProv = "";
        decimal recHoyStock = 0m;
        string recHoyUnidad = "Sacos";
        decimal recHoyCostoKg = 0m;

        var plantillaEtapas = esRepro ? EtapasReproduccionEstandar : EtapasEngordeEstandar;
        foreach (var def in plantillaEtapas)
        {
            var match = SeleccionarAlimentoPorEtapa(alimentos, def);
            string prodNom = match?.Nombre ?? def.AlimentoFallbackNombre;
            string marcaProv = match != null
                ? string.Join(" · ", new[] { match.Marca, match.ProveedorNombre }.Where(s => !string.IsNullOrWhiteSpace(s)))
                : "CAPASA · VELACSA (Ref.)";
            decimal precioSacoRef = match != null && match.CostoUnitarioUsd > 0m ? match.CostoUnitarioUsd : def.PrecioSacoReferenciaUsd;
            string unidadRef = match?.Unidad ?? "Sacos";
            decimal costoKg = match != null && match.CostoUnitarioUsd > 0m
                ? ConvertirPrecioUnidadAKg(match.CostoUnitarioUsd, match.Unidad)
                : Math.Round(def.PrecioSacoReferenciaUsd / 45.3592m, 4);

            int duracion = def.DiaFin - def.DiaInicio + 1;
            int diasVividosEtapa = Math.Clamp(diasVida - def.DiaInicio + 1, 0, duracion);
            int diasFaltanEtapa = Math.Max(0, duracion - diasVividosEtapa);

            decimal kgTot = Math.Round(duracion * def.ConsumoDiarioKg, 1);
            decimal kgCons = Math.Round(diasVividosEtapa * def.ConsumoDiarioKg, 1);
            decimal kgRest = Math.Round(diasFaltanEtapa * def.ConsumoDiarioKg, 1);
            decimal sacosRest = Math.Round(kgRest / 45.3592m, 2);

            decimal invTot = Math.Round(kgTot * costoKg, 2);
            decimal invCons = Math.Round(kgCons * costoKg, 2);
            decimal invRest = Math.Round(kgRest * costoKg, 2);

            string estado = diasVida > def.DiaFin
                ? "Completada"
                : (diasVida >= def.DiaInicio ? "ACTUAL" : "Pendiente");

            if (estado == "ACTUAL" || (string.IsNullOrWhiteSpace(recHoyNom) && diasVida <= def.DiaInicio))
            {
                recHoyNom = prodNom;
                recHoyCal = match?.Calidad ?? "Super Premium / Premium";
                recHoyMarcaProv = marcaProv;
                recHoyStock = match?.StockActual ?? 0m;
                recHoyUnidad = unidadRef;
                recHoyCostoKg = costoKg;
            }

            totalKgCiclo += kgTot;
            totalKgRestante += kgRest;
            costoAlimConsumido += invCons;
            costoAlimRestante += invRest;

            etapasDto.Add(new EtapaAlimentoProyeccionDto
            {
                Etapa = def.Etapa,
                RangoDias = $"Día {def.DiaInicio} al {def.DiaFin}",
                DiaInicio = def.DiaInicio,
                DiaFin = def.DiaFin,
                ProductoInventario = prodNom,
                MarcaProveedor = marcaProv,
                EstadoEtapa = estado,
                ConsumoDiarioKg = def.ConsumoDiarioKg,
                KgTotalesEtapa = kgTot,
                KgConsumidosEtapa = kgCons,
                KgRestantesEtapa = kgRest,
                SacosRestantes = sacosRest,
                PrecioSacoUsd = incluirCostos ? Math.Round(precioSacoRef, 2) : 0m,
                CostoKgUsd = incluirCostos ? Math.Round(costoKg, 4) : 0m,
                InversionTotalEtapaUsd = incluirCostos ? invTot : 0m,
                InversionRestanteEtapaUsd = incluirCostos ? invRest : 0m
            });
        }

        if (string.IsNullOrWhiteSpace(recHoyNom))
        {
            var last = etapasDto.Last();
            recHoyNom = last.ProductoInventario;
            recHoyMarcaProv = last.MarcaProveedor;
            recHoyCal = "Premium";
        }

        var (sanidadItems, sanYaAplicado, sanPendiente) = ConstruirPlanSanitarioYCostos(diasVida, farmacia, historialVacunas);

        decimal icaProy = pesoMetaKg > 0m ? Math.Round(totalKgCiclo / pesoMetaKg, 2) : 2.15m;
        decimal costoOrigen = costoCompraUsd > 0m
            ? Math.Round(costoCompraUsd, 2)
            : (string.Equals(origenIngreso, "nacimiento_granja", StringComparison.OrdinalIgnoreCase) ? 18.00m : 0m);
        decimal costoAlimTotal = Math.Round(costoAlimConsumido + costoAlimRestante, 2);
        decimal costoSanTotal = Math.Round(sanYaAplicado + sanPendiente, 2);
        decimal costoMoTotal = Math.Round(moDiaria * diasCicloTotal, 2);
        decimal costoOtrosFijosTotal = Math.Round(otrosDiaria * diasCicloTotal, 2);
        decimal costoFijoRestante = Math.Round((moDiaria + otrosDiaria) * diasRestantes, 2);

        decimal inversionTotal = Math.Round(costoOrigen + costoAlimTotal + costoSanTotal + costoMoTotal + costoOtrosFijosTotal, 2);
        decimal inversionRestanteHoy = Math.Round(costoAlimRestante + sanPendiente + costoFijoRestante, 2);

        decimal precioCarneNio = 95.00m;
        decimal rendCanal = 76.5m;
        decimal costoDestaceNio = 450.00m;
        decimal costoDestaceUsd = Math.Round(costoDestaceNio / TasaCambioOficial, 2);

        decimal ingresoVivoUsd = Math.Round((pesoMetaLb * precioVivoNio) / TasaCambioOficial, 2);
        decimal gananciaVivoUsd = Math.Round(ingresoVivoUsd - inversionTotal, 2);
        decimal margenVivoPct = ingresoVivoUsd > 0m ? Math.Round((gananciaVivoUsd / ingresoVivoUsd) * 100m, 1) : 0m;

        decimal lbsCarneCanal = Math.Round(pesoMetaLb * (rendCanal / 100m), 1);
        decimal ingresoCarneUsd = Math.Round((lbsCarneCanal * precioCarneNio) / TasaCambioOficial, 2);
        decimal gananciaCarneUsd = Math.Round(ingresoCarneUsd - (inversionTotal + costoDestaceUsd), 2);
        decimal margenCarnePct = ingresoCarneUsd > 0m ? Math.Round((gananciaCarneUsd / ingresoCarneUsd) * 100m, 1) : 0m;

        decimal puntoEqVivoNio = pesoMetaLb > 0m ? Math.Round((inversionTotal * TasaCambioOficial) / pesoMetaLb, 2) : 0m;
        decimal puntoEqCarneNio = lbsCarneCanal > 0m ? Math.Round(((inversionTotal + costoDestaceUsd) * TasaCambioOficial) / lbsCarneCanal, 2) : 0m;

        if (!incluirCostos)
        {
            foreach (var v in sanidadItems) v.CostoEstimadoUsd = 0m;
            return new ProyeccionEconomicaCerdoDto
            {
                IncluyeCostos = false,
                FinProductivo = esRepro ? "reproduccion" : "engorde",
                PropositoLabel = propositoLabel,
                MetaDescripcion = metaDesc,
                ProgresoCicloPct = progresoCicloPct,
                TotalCerdosActivosFinca = totalActivos,
                AlimentoRecomendadoHoyNombre = recHoyNom,
                AlimentoRecomendadoHoyCalidad = recHoyCal,
                AlimentoRecomendadoHoyMarcaProv = recHoyMarcaProv,
                AlimentoRecomendadoHoyStock = Math.Round(recHoyStock, 1),
                AlimentoRecomendadoHoyUnidad = recHoyUnidad,
                DiasVidaActual = diasVida,
                DiasCicloTotal = diasCicloTotal,
                DiasRestantesMercado = diasRestantes,
                FechaEstimadaVenta = DateTime.Today.AddDays(diasRestantes),
                PesoActualKg = Math.Round(pesoActualKg, 2),
                PesoMetaMercadoKg = pesoMetaKg,
                PesoMetaMercadoLb = pesoMetaLb,
                TotalKgAlimentoCiclo = Math.Round(totalKgCiclo, 1),
                TotalKgAlimentoRestante = Math.Round(totalKgRestante, 1),
                IcaProyectado = icaProy,
                PlanAlimentacionEtapas = etapasDto,
                PlanSanitarioCostos = sanidadItems
            };
        }

        return new ProyeccionEconomicaCerdoDto
        {
            IncluyeCostos = true,
            FinProductivo = esRepro ? "reproduccion" : "engorde",
            PropositoLabel = propositoLabel,
            MetaDescripcion = metaDesc,
            ProgresoCicloPct = progresoCicloPct,
            TotalCerdosActivosFinca = totalActivos,
            ManoObraMensualFincaUsd = moMesUsd,
            OtrosGastosFijosMensualFincaUsd = otrosMesUsd,
            ManoObraDiariaPorCerdoUsd = moDiaria,
            OtrosFijosDiarioPorCerdoUsd = otrosDiaria,
            FuenteGastosFijos = fuenteGastos,
            AlimentoRecomendadoHoyNombre = recHoyNom,
            AlimentoRecomendadoHoyCalidad = recHoyCal,
            AlimentoRecomendadoHoyMarcaProv = recHoyMarcaProv,
            AlimentoRecomendadoHoyStock = Math.Round(recHoyStock, 1),
            AlimentoRecomendadoHoyUnidad = recHoyUnidad,
            AlimentoRecomendadoHoyCostoKgUsd = Math.Round(recHoyCostoKg, 4),
            DiasVidaActual = diasVida,
            DiasCicloTotal = diasCicloTotal,
            DiasRestantesMercado = diasRestantes,
            FechaEstimadaVenta = DateTime.Today.AddDays(diasRestantes),
            PesoActualKg = Math.Round(pesoActualKg, 2),
            PesoMetaMercadoKg = pesoMetaKg,
            PesoMetaMercadoLb = pesoMetaLb,
            TotalKgAlimentoCiclo = Math.Round(totalKgCiclo, 1),
            TotalKgAlimentoRestante = Math.Round(totalKgRestante, 1),
            IcaProyectado = icaProy,
            CostoOrigenCerdoUsd = costoOrigen,
            CostoAlimentoConsumidoUsd = Math.Round(costoAlimConsumido, 2),
            CostoAlimentoRestanteUsd = Math.Round(costoAlimRestante, 2),
            CostoAlimentoTotalUsd = costoAlimTotal,
            CostoSanidadYaAplicadoUsd = sanYaAplicado,
            CostoSanidadPendienteUsd = sanPendiente,
            CostoSanidadTotalCicloUsd = costoSanTotal,
            CostoManoObraProrrateadaUsd = costoMoTotal,
            CostoOtrosFijosProrrateadosUsd = costoOtrosFijosTotal,
            CostoFijoRestanteUsd = costoFijoRestante,
            InversionTotalCicloUsd = inversionTotal,
            InversionRestanteHoyUsd = inversionRestanteHoy,
            PuntoEquilibrioLbVivoNio = puntoEqVivoNio,
            PuntoEquilibrioLbCarneNio = puntoEqCarneNio,
            PrecioMercadoLbVivoNio = precioVivoNio,
            PrecioMercadoLbCarneNio = precioCarneNio,
            RendimientoCanalPct = rendCanal,
            CostoDestaceNio = costoDestaceNio,
            IngresoVentaVivoUsd = ingresoVivoUsd,
            GananciaNetaVivoUsd = gananciaVivoUsd,
            MargenVivoPct = margenVivoPct,
            LibrasCarneCanal = lbsCarneCanal,
            IngresoVentaCarneUsd = ingresoCarneUsd,
            GananciaNetaCarneUsd = gananciaCarneUsd,
            MargenCarnePct = margenCarnePct,
            VentajaCarneSobreVivoUsd = Math.Round(gananciaCarneUsd - gananciaVivoUsd, 2),
            PlanAlimentacionEtapas = etapasDto,
            PlanSanitarioCostos = sanidadItems
        };
    }

    public async Task<ResumenEconomicoHatoDto> GetResumenEconomicoHatoAsync()
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var p = await CalcularProyeccionEconomicaCerdoAsync(
            conn, 1, 1.5m, 0m, "nacimiento_granja", new List<VacunaHistorialAplicadaDto>(), true);

        return new ResumenEconomicoHatoDto
        {
            TotalCerdosActivos = p.TotalCerdosActivosFinca,
            ManoObraMensualUsd = p.ManoObraMensualFincaUsd,
            OtrosFijosMensualUsd = p.OtrosGastosFijosMensualFincaUsd,
            ManoObraDiariaPorCerdoUsd = p.ManoObraDiariaPorCerdoUsd,
            OtrosFijosDiarioPorCerdoUsd = p.OtrosFijosDiarioPorCerdoUsd,
            CostoFijoTotalCicloPorCerdoUsd = Math.Round(p.CostoManoObraProrrateadaUsd + p.CostoOtrosFijosProrrateadosUsd, 2),
            CostoAlimentoCicloRefUsd = p.CostoAlimentoTotalUsd,
            CostoSanidadCicloRefUsd = p.CostoSanidadTotalCicloUsd,
            InversionCicloRefUsd = p.InversionTotalCicloUsd,
            GananciaVivoRefUsd = p.GananciaNetaVivoUsd,
            GananciaCarneRefUsd = p.GananciaNetaCarneUsd,
            PrecioMercadoLbVivoNio = p.PrecioMercadoLbVivoNio,
            PrecioMercadoLbCarneNio = p.PrecioMercadoLbCarneNio,
            FuenteGastosFijos = p.FuenteGastosFijos
        };
    }
}

public class EtapaAlimentoProyeccionDto
{
    public string Etapa { get; set; } = "";
    public string RangoDias { get; set; } = "";
    public int DiaInicio { get; set; }
    public int DiaFin { get; set; }
    public string ProductoInventario { get; set; } = "";
    public string MarcaProveedor { get; set; } = "";
    public string EstadoEtapa { get; set; } = "";
    public decimal ConsumoDiarioKg { get; set; }
    public decimal ConsumoDiarioLb => Math.Round(ConsumoDiarioKg * 2.20462m, 2);
    public decimal KgTotalesEtapa { get; set; }
    public decimal KgTotalesLb => Math.Round(KgTotalesEtapa * 2.20462m, 1);
    public decimal KgConsumidosEtapa { get; set; }
    public decimal KgRestantesEtapa { get; set; }
    public decimal KgRestantesLb => Math.Round(KgRestantesEtapa * 2.20462m, 1);
    public decimal SacosRestantes { get; set; }
    public decimal PrecioSacoUsd { get; set; }
    public decimal CostoKgUsd { get; set; }
    public decimal InversionTotalEtapaUsd { get; set; }
    public decimal InversionRestanteEtapaUsd { get; set; }
}

public class VacunaCostoProyeccionDto
{
    public int DiaProgramado { get; set; }
    public string Etapa { get; set; } = "";
    public string NombreProducto { get; set; } = "";
    public string Objetivo { get; set; } = "";
    public string DosisReferencia { get; set; } = "";
    public string InsumoInventarioMatch { get; set; } = "";
    public bool Aplicada { get; set; }
    public decimal CostoEstimadoUsd { get; set; }
}

public class ProyeccionEconomicaCerdoDto
{
    public bool IncluyeCostos { get; set; }
    public string FinProductivo { get; set; } = "engorde";
    public string PropositoLabel { get; set; } = "Engorde / Carne";
    public string MetaDescripcion { get; set; } = "";
    public int ProgresoCicloPct { get; set; }
    public int TotalCerdosActivosFinca { get; set; }
    public decimal ManoObraMensualFincaUsd { get; set; }
    public decimal OtrosGastosFijosMensualFincaUsd { get; set; }
    public decimal ManoObraDiariaPorCerdoUsd { get; set; }
    public decimal OtrosFijosDiarioPorCerdoUsd { get; set; }
    public string FuenteGastosFijos { get; set; } = "";

    public string AlimentoRecomendadoHoyNombre { get; set; } = "";
    public string AlimentoRecomendadoHoyCalidad { get; set; } = "";
    public string AlimentoRecomendadoHoyMarcaProv { get; set; } = "";
    public decimal AlimentoRecomendadoHoyStock { get; set; }
    public string AlimentoRecomendadoHoyUnidad { get; set; } = "";
    public decimal AlimentoRecomendadoHoyCostoKgUsd { get; set; }

    public int DiasVidaActual { get; set; }
    public int DiasCicloTotal { get; set; }
    public int DiasRestantesMercado { get; set; }
    public DateTime FechaEstimadaVenta { get; set; }
    public decimal PesoActualKg { get; set; }
    public decimal PesoMetaMercadoKg { get; set; }
    public decimal PesoMetaMercadoLb { get; set; }
    public decimal TotalKgAlimentoCiclo { get; set; }
    public decimal TotalLbAlimentoCiclo => Math.Round(TotalKgAlimentoCiclo * 2.20462m, 1);
    public decimal TotalKgAlimentoRestante { get; set; }
    public decimal TotalLbAlimentoRestante => Math.Round(TotalKgAlimentoRestante * 2.20462m, 1);
    public decimal IcaProyectado { get; set; }

    public decimal CostoOrigenCerdoUsd { get; set; }
    public decimal CostoAlimentoConsumidoUsd { get; set; }
    public decimal CostoAlimentoRestanteUsd { get; set; }
    public decimal CostoAlimentoTotalUsd { get; set; }
    public decimal CostoSanidadYaAplicadoUsd { get; set; }
    public decimal CostoSanidadPendienteUsd { get; set; }
    public decimal CostoSanidadTotalCicloUsd { get; set; }
    public decimal CostoManoObraProrrateadaUsd { get; set; }
    public decimal CostoOtrosFijosProrrateadosUsd { get; set; }
    public decimal CostoFijoRestanteUsd { get; set; }
    public decimal InversionTotalCicloUsd { get; set; }
    public decimal InversionRestanteHoyUsd { get; set; }
    public decimal PuntoEquilibrioLbVivoNio { get; set; }
    public decimal PuntoEquilibrioLbCarneNio { get; set; }

    public decimal PrecioMercadoLbVivoNio { get; set; }
    public decimal PrecioMercadoLbCarneNio { get; set; }
    public decimal RendimientoCanalPct { get; set; }
    public decimal CostoDestaceNio { get; set; }
    public decimal IngresoVentaVivoUsd { get; set; }
    public decimal GananciaNetaVivoUsd { get; set; }
    public decimal MargenVivoPct { get; set; }
    public decimal LibrasCarneCanal { get; set; }
    public decimal IngresoVentaCarneUsd { get; set; }
    public decimal GananciaNetaCarneUsd { get; set; }
    public decimal MargenCarnePct { get; set; }
    public decimal VentajaCarneSobreVivoUsd { get; set; }

    public List<EtapaAlimentoProyeccionDto> PlanAlimentacionEtapas { get; set; } = new();
    public List<VacunaCostoProyeccionDto> PlanSanitarioCostos { get; set; } = new();
}

public class ResumenEconomicoHatoDto
{
    public int TotalCerdosActivos { get; set; }
    public decimal ManoObraMensualUsd { get; set; }
    public decimal OtrosFijosMensualUsd { get; set; }
    public decimal ManoObraDiariaPorCerdoUsd { get; set; }
    public decimal OtrosFijosDiarioPorCerdoUsd { get; set; }
    public decimal CostoFijoTotalCicloPorCerdoUsd { get; set; }
    public decimal CostoAlimentoCicloRefUsd { get; set; }
    public decimal CostoSanidadCicloRefUsd { get; set; }
    public decimal InversionCicloRefUsd { get; set; }
    public decimal GananciaVivoRefUsd { get; set; }
    public decimal GananciaCarneRefUsd { get; set; }
    public decimal PrecioMercadoLbVivoNio { get; set; }
    public decimal PrecioMercadoLbCarneNio { get; set; }
    public string FuenteGastosFijos { get; set; } = "";
}
