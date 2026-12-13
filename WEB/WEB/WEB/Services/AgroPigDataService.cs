using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using System.Data;
using System.Security.Claims;
using System.Text.Json;
using WEB.Security;

namespace WEB.Services;

public partial class AgroPigDataService
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<AgroPigDataService> _logger;
    private readonly IHttpContextAccessor _http;
    private readonly IMemoryCache _cache;

    // La estructura base solo se verifica una vez por proceso (antes se ejecutaba en cada petición)
    private static volatile bool _baseEntitiesListas;
    private static readonly SemaphoreSlim _baseLock = new(1, 1);
    private static long _cacheVersion = 1;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, NpgsqlDataSource> _dataSources = new();

    public static long CurrentCacheVersion => Volatile.Read(ref _cacheVersion);

    public AgroPigDataService(
        IConfiguration configuration,
        ILogger<AgroPigDataService> logger,
        IHttpContextAccessor httpContextAccessor,
        IMemoryCache cache)
    {
        // Sin credenciales por defecto en código: configure ConnectionStrings:PostgreSQL o DATABASE_URL en user-secrets/variables de entorno
        _configuration = configuration;
        _logger = logger;
        _http = httpContextAccessor;
        _cache = cache;
    }

    public static void InvalidarCachesOperativos()
    {
        Interlocked.Increment(ref _cacheVersion);
    }

    private string CacheKey(string prefix, params object?[] parts)
    {
        var ver = Volatile.Read(ref _cacheVersion);
        return parts.Length == 0
            ? $"agropig:v{ver}:{prefix}"
            : $"agropig:v{ver}:{prefix}:{string.Join("|", parts.Select(p => p?.ToString() ?? ""))}";
    }

    private string ResolveRole(string? rolRaw)
        => AppRoles.Normalizar(rolRaw ?? _http.HttpContext?.User?.FindFirstValue(ClaimTypes.Role)) ?? AppRoles.Operario;

    private bool IsCurrentUserAdmin => ResolveRole(null) == AppRoles.Administrador;

    private string ResolveUserName(string? nombreUsuario)
        => !string.IsNullOrWhiteSpace(nombreUsuario)
            ? nombreUsuario.Trim()
            : (_http.HttpContext?.User?.FindFirstValue(ClaimTypes.Name)?.Trim() ?? "");

    private string _connectionString => WEB.Security.PostgresConnectionResolver.Resolve(_configuration);

    /// <summary>Id del usuario autenticado (para trazabilidad responsable_id / registrado_por_id). Null si no hay sesión (p.ej. tareas internas).</summary>
    private Guid? CurrentUserId => WEB.Security.ClaimsExtensions.GetUserId(_http.HttpContext?.User ?? new System.Security.Claims.ClaimsPrincipal());
    private object CurrentUserIdDb => (object?)CurrentUserId ?? DBNull.Value;

    /// <summary>Fecha real del registro en campo (epoch ms enviado por la app). Si falta o es futura (&gt;5 min) se usa la hora del servidor.</summary>
    private static DateTime FechaDeCliente(long epochMs)
    {
        if (epochMs <= 0) return DateTime.UtcNow;
        var f = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime;
        return f > DateTime.UtcNow.AddMinutes(5) ? DateTime.UtcNow : f;
    }

    /// <summary>Centro de costo (código) donde se asienta un gasto de campo según su categoría.</summary>
    private static string CentroCostoPorCategoria(string? categoria) => (categoria ?? "").Trim().ToLowerInvariant() switch
    {
        "mano de obra" => "CC-NOM",
        "sanitario" => "CC-SAN",
        "mantenimiento" => "CC-MANT",
        "combustible" or "servicios" => "CC-SERV",
        "alimentación" or "alimentacion" => "CC-ALIM",
        _ => "CC-MANT"
    };

    private NpgsqlConnection CreateConnection()
    {
        var cs = _connectionString;
        var ds = _dataSources.GetOrAdd(cs, static s => NpgsqlDataSource.Create(s));
        return ds.CreateConnection();
    }

    // =========================================================================
    // 0. AUTO-VERIFICACIÓN ESTRUCTURAL DE ENTIDADES BASE (ROLES Y CENTROS DE COSTO)
    // =========================================================================
    public async Task EnsureBaseEntitiesAsync()
    {
        if (_baseEntitiesListas) return;
        await _baseLock.WaitAsync();
        try
        {
            if (_baseEntitiesListas) return;
            await using var conn = CreateConnection();
            await conn.OpenAsync();

            Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

            // 1. Asegurar Centros de Costo completos solo si la tabla está vacía (preserva ediciones/eliminaciones del usuario)
            string sqlCentros = @"
                INSERT INTO centros_costo (granja_id, codigo, nombre, porcentaje_peso_presupuestal)
                SELECT @granja, v.codigo, v.nombre, v.peso
                FROM (VALUES 
                    ('CC-ALIM', 'Alimento Balanceado & Nutrición', 62.0),
                    ('CC-NOM', 'Mano de Obra & Operarios Galpón', 18.0),
                    ('CC-SERV', 'Servicios Generales (Energía, Agua, Gas)', 8.0),
                    ('CC-SAN', 'Sanidad & Plan Vacunal', 6.0),
                    ('CC-VET', 'Servicios Veterinarios & Asistencia Externa', 4.0),
                    ('CC-MANT', 'Mantenimiento & Reparaciones', 2.0)
                ) AS v(codigo, nombre, peso)
                WHERE NOT EXISTS (SELECT 1 FROM centros_costo)
                ON CONFLICT (codigo) DO NOTHING;";
            await using (var cmd = new NpgsqlCommand(sqlCentros, conn))
            {
                cmd.Parameters.AddWithValue("granja", granjaId);
                await cmd.ExecuteNonQueryAsync();
            }

            // 2. Asegurar Categorías de Insumos solo si la tabla está vacía (preserva ediciones/eliminaciones del usuario)
            string sqlCategorias = @"
                INSERT INTO categorias_insumos (codigo, nombre, descripcion)
                SELECT v.codigo, v.nombre, v.descripcion
                FROM (VALUES 
                    ('ALIM', 'Alimento Balanceado', 'Fórmulas terminadas precebo, engorde y cerdas'),
                    ('MP', 'Materias Primas / Granos', 'Maíz, torta de soya, harina de pescado'),
                    ('PRE', 'Preiniciadores & Aditivos', 'Preiniciadores de alta digestibilidad y acidificantes'),
                    ('MED', 'Medicamentos & Vacunas', 'Biológicos, antibióticos, antiparasitarios'),
                    ('BIO', 'Desinfectantes & Bioseguridad', 'Detergentes, cal viva, amonios cuaternarios'),
                    ('KIT', 'Instrumental & Kit Clínico', 'Jeringas descartables, agujas hipodérmicas, antisépticos tópicos, torundas y guantes')
                ) AS v(codigo, nombre, descripcion)
                WHERE NOT EXISTS (SELECT 1 FROM categorias_insumos)
                ON CONFLICT (codigo) DO NOTHING;";
            await using (var cmd = new NpgsqlCommand(sqlCategorias, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            // 3. Asegurar columnas de seguridad en Usuarios Operadores
            string sqlUsuarios = @"
                ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS debe_cambiar_password BOOLEAN NOT NULL DEFAULT FALSE;";
            await using (var cmd = new NpgsqlCommand(sqlUsuarios, conn))
            {
                await cmd.ExecuteNonQueryAsync();
            }

            // 3.1 Asegurar integridad de columnas en lotes_produccion (fase, etapa, cabezas, pesos, fechas)
            string sqlLotesCols = @"
                ALTER TABLE lotes_produccion 
                    ADD COLUMN IF NOT EXISTS etapa_zootecnica VARCHAR(50) DEFAULT 'engorde_intensivo',
                    ADD COLUMN IF NOT EXISTS fase_actual VARCHAR(50) DEFAULT 'engorde_intensivo',
                    ADD COLUMN IF NOT EXISTS fecha_inicio DATE DEFAULT CURRENT_DATE,
                    ADD COLUMN IF NOT EXISTS fecha_ingreso_fase DATE DEFAULT CURRENT_DATE,
                    ADD COLUMN IF NOT EXISTS fecha_cierre_estimada DATE,
                    ADD COLUMN IF NOT EXISTS fecha_estimada_salida DATE,
                    ADD COLUMN IF NOT EXISTS fecha_cierre_real DATE,
                    ADD COLUMN IF NOT EXISTS cantidad_inicial_cabezas INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS cantidad_inicial INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS cantidad_actual_cabezas INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS cantidad_actual INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS bajas_acumuladas INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS mortalidad_acumulada_cabezas INT DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS peso_promedio_entrada_kg NUMERIC(6,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS peso_promedio_actual_kg NUMERIC(6,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS peso_ingreso_total_kg NUMERIC(10,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS peso_actual_total_kg NUMERIC(10,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS peso_objetivo_salida_kg NUMERIC(6,2) DEFAULT 115.0,
                    ADD COLUMN IF NOT EXISTS linea_genetica_id UUID REFERENCES lineas_geneticas(id),
                    ADD COLUMN IF NOT EXISTS procedencia_camada VARCHAR(150),
                    ADD COLUMN IF NOT EXISTS alimento_acumulado_kg NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS fcr_actual NUMERIC(4,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS gmd_actual_g_dia NUMERIC(6,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS presupuesto_asignado_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS costo_acumulado_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS estado VARCHAR(30) DEFAULT 'activo',
                    ADD COLUMN IF NOT EXISTS responsable_id UUID REFERENCES usuarios_operadores(id);";
            await using (var cmdLotes = new NpgsqlCommand(sqlLotesCols, conn))
            {
                await cmdLotes.ExecuteNonQueryAsync();
            }

            // 3.2 Asegurar columnas en insumos_catalogo y movimientos_kardex
            string sqlInsumosCols = @"
                ALTER TABLE insumos_catalogo 
                    ADD COLUMN IF NOT EXISTS silo_deposito_id UUID REFERENCES silos_depositos(id),
                    ADD COLUMN IF NOT EXISTS estado_stock VARCHAR(50) DEFAULT 'optimo',
                    ADD COLUMN IF NOT EXISTS descripcion TEXT;

                ALTER TABLE movimientos_kardex 
                    ADD COLUMN IF NOT EXISTS documento_referencia VARCHAR(120),
                    ADD COLUMN IF NOT EXISTS numero_documento VARCHAR(80),
                    ADD COLUMN IF NOT EXISTS proveedor VARCHAR(150),
                    ADD COLUMN IF NOT EXISTS saldo_stock_resultante NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS valor_total_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS observaciones TEXT;";
            await using (var cmdInsumosCols = new NpgsqlCommand(sqlInsumosCols, conn))
            {
                await cmdInsumosCols.ExecuteNonQueryAsync();
            }

            // 3.3 Asegurar columnas en gastos_operativos_transacciones y liquidaciones_ventas
            string sqlGastosCols = @"
                ALTER TABLE gastos_operativos_transacciones 
                    ADD COLUMN IF NOT EXISTS tipo_movimiento VARCHAR(40) DEFAULT 'gasto_operativo',
                    ADD COLUMN IF NOT EXISTS monto_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS monto_total_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS concepto_detalle TEXT DEFAULT '',
                    ADD COLUMN IF NOT EXISTS concepto VARCHAR(200) DEFAULT '',
                    ADD COLUMN IF NOT EXISTS proveedor_factura VARCHAR(150),
                    ADD COLUMN IF NOT EXISTS proveedor_beneficiario VARCHAR(150),
                    ADD COLUMN IF NOT EXISTS impacto_desviacion_pct NUMERIC(5,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS registrado_por_id UUID REFERENCES usuarios_operadores(id);

                ALTER TABLE gastos_operativos_transacciones ALTER COLUMN concepto DROP NOT NULL;
                ALTER TABLE gastos_operativos_transacciones ALTER COLUMN monto_total_usd DROP NOT NULL;

                ALTER TABLE liquidaciones_ventas
                    ADD COLUMN IF NOT EXISTS fecha_venta DATE DEFAULT CURRENT_DATE,
                    ADD COLUMN IF NOT EXISTS cliente_comprador VARCHAR(150),
                    ADD COLUMN IF NOT EXISTS monto_bruto_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS ingreso_neto_usd NUMERIC(12,2) DEFAULT 0;

                ALTER TABLE presupuestos_lote 
                    ADD COLUMN IF NOT EXISTS rubro_nombre VARCHAR(120) DEFAULT 'Rubro Operativo',
                    ADD COLUMN IF NOT EXISTS monto_estimado_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS monto_ejecutado_usd NUMERIC(12,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS porcentaje_desviacion NUMERIC(5,2) DEFAULT 0,
                    ADD COLUMN IF NOT EXISTS estado_bi VARCHAR(40) DEFAULT 'optimo',
                    ADD COLUMN IF NOT EXISTS updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW();

                ALTER TABLE presupuestos_lote ALTER COLUMN monto_presupuestado_usd DROP NOT NULL;";
            await using (var cmdGCols = new NpgsqlCommand(sqlGastosCols, conn))
            {
                await cmdGCols.ExecuteNonQueryAsync();
            }

            // 4. Crear Tabla de Auditoría Clínica Precisa de Tratamientos y Deducción de Kit
            string sqlTablaTratamientos = @"
                CREATE TABLE IF NOT EXISTS registro_tratamientos_clinicos (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    lote_id UUID REFERENCES lotes_produccion(id),
                    crotal_cerda VARCHAR(50) NOT NULL,
                    galpon_jaula VARCHAR(80),
                    insumo_medicamento_id UUID NOT NULL REFERENCES insumos_catalogo(id),
                    nombre_medicamento VARCHAR(150) NOT NULL,
                    dosis_aplicada NUMERIC(10,2) NOT NULL,
                    unidad_medida VARCHAR(30) NOT NULL DEFAULT 'ml',
                    frasco_volumen_inicial NUMERIC(10,2) NOT NULL DEFAULT 100.0,
                    frasco_volumen_restante NUMERIC(10,2) NOT NULL DEFAULT 95.0,
                    insumos_kit_detalle TEXT NOT NULL,
                    via_administracion VARCHAR(60) NOT NULL,
                    diagnostico VARCHAR(200) NOT NULL,
                    veterinario_responsable VARCHAR(150) NOT NULL,
                    matricula_veterinario VARCHAR(50),
                    costo_total_usd NUMERIC(10,2) NOT NULL,
                    fecha_aplicacion TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );";
            await using (var cmdT = new NpgsqlCommand(sqlTablaTratamientos, conn))
            {
                await cmdT.ExecuteNonQueryAsync();
            }

            // 4.1 Crear Tabla de Cola y Auditoría Outbox Móvil (sync_outbox_logs)
            string sqlTablaOutbox = @"
                CREATE TABLE IF NOT EXISTS sync_outbox_logs (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    client_sync_id VARCHAR(100) NOT NULL UNIQUE,
                    dispositivo_id VARCHAR(100),
                    operario_id UUID REFERENCES usuarios_operadores(id),
                    entidad_tipo VARCHAR(60) NOT NULL,
                    operacion VARCHAR(30) NOT NULL DEFAULT 'INSERT',
                    payload_json JSONB NOT NULL,
                    fecha_cliente TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    fecha_servidor TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    estado_procesamiento VARCHAR(30) NOT NULL DEFAULT 'procesado',
                    mensaje_error TEXT
                );";
            await using (var cmdOutbox = new NpgsqlCommand(sqlTablaOutbox, conn))
            {
                await cmdOutbox.ExecuteNonQueryAsync();
            }

            // 4.2 Armonizar columnas reproductivas (servicios_inseminacion, partos, destetes) y Vista de Radar
            try
            {
                string sqlVistaRadar = @"
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS granja_id UUID DEFAULT 'a0000000-0000-0000-0000-000000000001';
                    ALTER TABLE servicios_inseminacion ALTER COLUMN granja_id SET DEFAULT 'a0000000-0000-0000-0000-000000000001';
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS verraco_id UUID REFERENCES verracos_semen(id);
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS verraco_semen_id UUID REFERENCES verracos_semen(id);
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS turno VARCHAR(50) DEFAULT '1_dosis_manana';
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS tecnica_ia VARCHAR(80) DEFAULT 'inseminacion_post_cervical';
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS dosis_numero INT DEFAULT 1;
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS responsable_id UUID;
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS fecha_ecografia_estimada DATE;
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS fecha_traslado_maternidad_estimada DATE;
                    ALTER TABLE servicios_inseminacion ADD COLUMN IF NOT EXISTS fecha_parto_estimada DATE;

                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS granja_id UUID DEFAULT 'a0000000-0000-0000-0000-000000000001';
                    ALTER TABLE partos ALTER COLUMN granja_id SET DEFAULT 'a0000000-0000-0000-0000-000000000001';
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS servicio_id UUID;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS servicio_ia_id UUID;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS galpon_id UUID;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS galpon_maternidad_id UUID;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS jaula_maternidad VARCHAR(30) DEFAULT 'M-01';
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS jaula_paridera VARCHAR(30) DEFAULT 'M-01';
                    ALTER TABLE partos ALTER COLUMN jaula_paridera SET DEFAULT 'M-01';
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS duracion_minutos INT DEFAULT 180;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS total_nacidos INT DEFAULT 0;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS peso_total_camada_kg NUMERIC(6,2) DEFAULT 0;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS peso_camada_total_kg NUMERIC(6,2) DEFAULT 0;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS peso_promedio_lechon_kg NUMERIC(4,2) DEFAULT 0;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS condicion_corporal_cerda NUMERIC(3,1) DEFAULT 3.0;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS asistencia_obstetrica BOOLEAN DEFAULT FALSE;
                    ALTER TABLE partos ADD COLUMN IF NOT EXISTS responsable_id UUID;

                    ALTER TABLE destetes ADD COLUMN IF NOT EXISTS peso_promedio_destete_kg NUMERIC(5,2) DEFAULT 0;
                    ALTER TABLE destetes ADD COLUMN IF NOT EXISTS condicion_corporal_cerda NUMERIC(3,1) DEFAULT 3.0;
                    ALTER TABLE destetes ADD COLUMN IF NOT EXISTS lote_destino_id UUID;
                    ALTER TABLE destetes ADD COLUMN IF NOT EXISTS observaciones TEXT;

                    DROP VIEW IF EXISTS v_radar_partos_inminentes CASCADE;

                    CREATE VIEW v_radar_partos_inminentes AS
                    SELECT 
                        c.id AS cerda_id,
                        s.id AS servicio_id,
                        c.caravana,
                        c.caravana AS crotal_cerda,
                        c.paridad_acumulada,
                        c.jaula_numero,
                        COALESCE(g.nombre, 'Maternidad Nave 1') AS galpon_actual,
                        GREATEST(0, (CURRENT_DATE - s.fecha_servicio::date)) AS dias_gestacion_actual,
                        (s.fecha_parto_estimada - CURRENT_DATE) AS dias_para_parto,
                        ROUND(LEAST(100.0, GREATEST(0.0, ((CURRENT_DATE - s.fecha_servicio::date)::numeric / 114.0) * 100.0)), 1) AS pct_avance_gestacional,
                        CASE 
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) < 0 THEN 'Parto Retrasado / Crítico'
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) <= 2 THEN 'Parto Inminente (48h)'
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) <= 7 THEN 'Semana de Parición'
                            ELSE 'Gestación Regular'
                        END AS aviso_temporal,
                        CASE 
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) < 0 THEN 'Parto Retrasado / Crítico'
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) <= 2 THEN 'Parto Inminente (48h)'
                            WHEN (s.fecha_parto_estimada - CURRENT_DATE) <= 7 THEN 'Semana de Parición'
                            ELSE 'Gestación Regular'
                        END AS estado_alerta,
                        COALESCE(vs.nombre, vs.codigo, 'Pietrain Master') AS verraco_utilizado,
                        COALESCE(c.estatus_sanitario, 'Óptimo / Sanitizado') AS estatus_sanitario
                    FROM servicios_inseminacion s
                    JOIN cerdas_reproductoras c ON c.id = s.cerda_id
                    LEFT JOIN verracos_semen vs ON vs.id = COALESCE(s.verraco_id, s.verraco_semen_id)
                    LEFT JOIN galpones_naves g ON g.id = c.galpon_id
                    WHERE s.resultado_concepcion IN ('confirmada_positiva', 'pendiente_diagnostico', 'pendiente')
                    ORDER BY s.fecha_parto_estimada ASC;";
                await using var cmdVR = new NpgsqlCommand(sqlVistaRadar, conn);
                await cmdVR.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AgroPig] Error actualizando v_radar_partos_inminentes: {ex.Message}");
            }

            // 5. El catálogo de insumos y alimentos lo crea y administra el usuario desde cero (sin auto-siembra demo)

            // 6. Tabla de registro_tratamientos_clinicos (sin siembra de datos ficticios)

            // 7. Asegurar Estructura de Jaulas / Corrales y Padrón de Cerdos Individuales
            string sqlJaulasCorrales = @"
                CREATE TABLE IF NOT EXISTS jaulas_corrales (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    galpon_id UUID REFERENCES galpones_naves(id) ON DELETE SET NULL,
                    codigo VARCHAR(50) NOT NULL UNIQUE,
                    nombre VARCHAR(100) NOT NULL,
                    etapa_zootecnica VARCHAR(60) NOT NULL,
                    capacidad_maxima INT NOT NULL DEFAULT 20,
                    ocupacion_actual INT NOT NULL DEFAULT 0,
                    tipo_instalacion VARCHAR(100) NOT NULL DEFAULT 'Corral tecnificado',
                    activo BOOLEAN NOT NULL DEFAULT true,
                    observaciones TEXT,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE TABLE IF NOT EXISTS cerdos_individuales (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    crotal VARCHAR(50) NOT NULL UNIQUE,
                    rfid VARCHAR(80),
                    sexo VARCHAR(20) NOT NULL DEFAULT 'Hembra',
                    fecha_nacimiento DATE NOT NULL,
                    peso_actual_kg NUMERIC(6,2) NOT NULL DEFAULT 15.00,
                    etapa_actual VARCHAR(60) NOT NULL,
                    jaula_corral_id UUID REFERENCES jaulas_corrales(id) ON DELETE SET NULL,
                    galpon_id UUID REFERENCES galpones_naves(id) ON DELETE SET NULL,
                    lote_id UUID REFERENCES lotes_produccion(id) ON DELETE SET NULL,
                    linea_genetica VARCHAR(100) NOT NULL DEFAULT 'Topigs Norsvin',
                    estatus_sanitario VARCHAR(60) NOT NULL DEFAULT 'Saludable',
                    activo BOOLEAN NOT NULL DEFAULT true,
                    observaciones TEXT,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );";
            await using (var cmdJC = new NpgsqlCommand(sqlJaulasCorrales, conn))
            {
                await cmdJC.ExecuteNonQueryAsync();
            }

            // 7.1 Sembrar Jaulas y Corrales iniciales solo si la tabla está vacía (preserva ediciones y bajas)
            await using (var cmdChkJaulas = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM jaulas_corrales);", conn))
            {
                var yaHayJaulas = Convert.ToBoolean(await cmdChkJaulas.ExecuteScalarAsync() ?? false);
                if (!yaHayJaulas)
                {
                    string sqlSeedJaulas = @"
                        INSERT INTO jaulas_corrales (granja_id, codigo, nombre, etapa_zootecnica, capacidad_maxima, tipo_instalacion)
                        VALUES 
                            (@granja, 'J-MAT-01', 'Maternidad A - Jaula 01', 'Maternidad', 15, 'Jaula paridera con piso térmico y lechonera infrarroja'),
                            (@granja, 'J-MAT-02', 'Maternidad A - Jaula 02', 'Maternidad', 15, 'Jaula paridera con piso térmico y lechonera infrarroja'),
                            (@granja, 'J-MAT-03', 'Maternidad B - Jaula 03', 'Maternidad', 15, 'Jaula paridera con piso térmico y lechonera infrarroja'),
                            (@granja, 'C-PREC-01', 'Precebo Nave 1 - Corral 01', 'Precebo', 30, 'Corral slat plástico térmico con tolva seco-húmedo'),
                            (@granja, 'C-PREC-02', 'Precebo Nave 1 - Corral 02', 'Precebo', 30, 'Corral slat plástico térmico con tolva seco-húmedo'),
                            (@granja, 'C-PREC-03', 'Precebo Nave 2 - Corral 03', 'Precebo', 30, 'Corral slat plástico térmico con comedero regulable'),
                            (@granja, 'C-CREC-01', 'Crecimiento Nave 1 - Corral 01', 'Crecimiento', 25, 'Corral semieslatado con tolva redonda y doble bebedero'),
                            (@granja, 'C-CREC-02', 'Crecimiento Nave 1 - Corral 02', 'Crecimiento', 25, 'Corral semieslatado con tolva redonda y doble bebedero'),
                            (@granja, 'C-CREC-03', 'Crecimiento Nave 2 - Corral 03', 'Crecimiento', 25, 'Corral semieslatado con tolva redonda y doble bebedero'),
                            (@granja, 'C-ENG-01', 'Engorde Nave 1 - Corral 01', 'Engorde', 20, 'Corral terminación intensiva tolva inox y aspersores'),
                            (@granja, 'C-ENG-02', 'Engorde Nave 1 - Corral 02', 'Engorde', 20, 'Corral terminación intensiva tolva inox y aspersores'),
                            (@granja, 'C-ENG-03', 'Engorde Nave 2 - Corral 03', 'Engorde', 20, 'Corral terminación intensiva tolva inox y aspersores'),
                            (@granja, 'J-GEST-01', 'Gestación Nave 1 - Jaula 01', 'Gestación', 1, 'Jaula individual de inseminación y control gestacional'),
                            (@granja, 'J-GEST-02', 'Gestación Nave 1 - Jaula 02', 'Gestación', 1, 'Jaula individual de inseminación y control gestacional'),
                            (@granja, 'C-GEST-01', 'Gestación Colectiva - Corral 01', 'Gestación', 8, 'Corral dinámico con estación de alimentación electrónica')
                        ON CONFLICT (codigo) DO NOTHING;";
                    await using (var cmdSJ = new NpgsqlCommand(sqlSeedJaulas, conn))
                    {
                        cmdSJ.Parameters.AddWithValue("granja", granjaId);
                        await cmdSJ.ExecuteNonQueryAsync();
                    }

                    Guid? galpMatId = null;
                    await using (var cmdGm = new NpgsqlCommand("SELECT id FROM galpones_naves WHERE codigo = 'GALP-01' LIMIT 1;", conn))
                    {
                        var resGm = await cmdGm.ExecuteScalarAsync();
                        if (resGm != null && resGm != DBNull.Value) galpMatId = (Guid)resGm;
                    }
                    if (galpMatId.HasValue)
                    {
                        for (int i = 1; i <= 6; i++)
                        {
                            await using var cmdG1J = new NpgsqlCommand(@"
                                INSERT INTO jaulas_corrales (granja_id, galpon_id, codigo, nombre, etapa_zootecnica, capacidad_maxima, capacidad_lechones, capacidad_adultos, largo_fondo_metros, ancho_metros, area_m2, numero_jaula, tipo_instalacion)
                                VALUES (@granja, @galpon, @cod, @nom, 'Maternidad', 20, 20, 6, 5.0, 3.0, 15.0, @num, 'Jaula técnica 5x3m con comedero inox seco-húmedo')
                                ON CONFLICT (codigo) DO NOTHING;", conn);
                            cmdG1J.Parameters.AddWithValue("granja", granjaId);
                            cmdG1J.Parameters.AddWithValue("galpon", galpMatId.Value);
                            cmdG1J.Parameters.AddWithValue("cod", $"G1-J{i:00}");
                            cmdG1J.Parameters.AddWithValue("nom", $"Galpón 1 - Jaula {i}");
                            cmdG1J.Parameters.AddWithValue("num", i);
                            await cmdG1J.ExecuteNonQueryAsync();
                        }
                    }
                }
            }

            // 7.2 Padrón de cerdos_individuales limpio (sin siembra de datos ficticios)

            // 8. Asegurar Tabla de Tareas y Horario de Actividades de Granja
            string sqlTareas = @"
                CREATE TABLE IF NOT EXISTS tareas_actividades_granja (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    titulo VARCHAR(150) NOT NULL,
                    descripcion TEXT,
                    tipo_actividad VARCHAR(50) NOT NULL DEFAULT 'Sanidad',
                    prioridad VARCHAR(20) NOT NULL DEFAULT 'media',
                    estado VARCHAR(30) NOT NULL DEFAULT 'pendiente',
                    fecha_programada DATE NOT NULL DEFAULT CURRENT_DATE,
                    hora_programada VARCHAR(10) NOT NULL DEFAULT '08:00',
                    galpon_nombre VARCHAR(100),
                    lote_codigo VARCHAR(50),
                    cerda_caravana VARCHAR(50),
                    asignado_a_nombre VARCHAR(120),
                    asignado_a_rol VARCHAR(50) DEFAULT 'Operario',
                    completado_por VARCHAR(120),
                    fecha_completado TIMESTAMPTZ,
                    observaciones TEXT,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );

                CREATE TABLE IF NOT EXISTS registro_bajas_mortalidad (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    crotal VARCHAR(50) NOT NULL,
                    lote_codigo VARCHAR(50),
                    galpon_nombre VARCHAR(100),
                    causa_muerte VARCHAR(100) NOT NULL,
                    peso_kg NUMERIC(6,2) DEFAULT 0,
                    etapa_zootecnica VARCHAR(60) DEFAULT 'Maternidad',
                    necropsia_realizada BOOLEAN DEFAULT FALSE,
                    hallazgos_necropsia TEXT,
                    fecha_baja TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    registrado_por VARCHAR(120) NOT NULL,
                    observaciones TEXT,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );";

            await using (var cmdT = new NpgsqlCommand(sqlTareas, conn))
            {
                await cmdT.ExecuteNonQueryAsync();
            }

            // 10. Armonizar tabla partos para evitar errores en Reproducción
            try
            {
                string sqlPartosFix = @"
                    ALTER TABLE partos 
                        ADD COLUMN IF NOT EXISTS cerda_id UUID REFERENCES cerdas_reproductoras(id),
                        ADD COLUMN IF NOT EXISTS total_nacidos INT DEFAULT 0,
                        ADD COLUMN IF NOT EXISTS jaula_maternidad VARCHAR(50),
                        ADD COLUMN IF NOT EXISTS peso_total_camada_kg NUMERIC(6,2) DEFAULT 0,
                        ADD COLUMN IF NOT EXISTS peso_promedio_lechon_kg NUMERIC(6,2) DEFAULT 0,
                        ADD COLUMN IF NOT EXISTS condicion_corporal_cerda NUMERIC(3,1) DEFAULT 3.0,
                        ADD COLUMN IF NOT EXISTS asistencia_obstetrica BOOLEAN DEFAULT false,
                        ADD COLUMN IF NOT EXISTS responsable_id UUID REFERENCES usuarios_operadores(id);

                    UPDATE partos SET jaula_maternidad = jaula_paridera WHERE jaula_maternidad IS NULL AND jaula_paridera IS NOT NULL;
                    UPDATE partos SET peso_total_camada_kg = peso_camada_total_kg WHERE peso_total_camada_kg = 0 AND peso_camada_total_kg > 0;
                    UPDATE partos SET total_nacidos = (nacidos_vivos + nacidos_muertos + momias) WHERE total_nacidos = 0;

                    ALTER TABLE destetes
                        ADD COLUMN IF NOT EXISTS condicion_corporal_cerda NUMERIC(3,1) DEFAULT 3.0;";
                await using var cmdPF = new NpgsqlCommand(sqlPartosFix, conn);
                await cmdPF.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente */ }

            // 11. Asegurar esquema de Usuarios y crear únicamente cuenta inicial admin si no existe ningún administrador
            try
            {
                string sqlAdminInicial = @"
                    ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS nombre_usuario VARCHAR(60);
                    ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS matricula_profesional VARCHAR(60);
                    ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS telefono VARCHAR(50);
                    ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS debe_cambiar_password BOOLEAN NOT NULL DEFAULT FALSE;
                    ALTER TABLE usuarios_operadores ADD COLUMN IF NOT EXISTS ultimo_login TIMESTAMPTZ;
                    ALTER TABLE usuarios_operadores ALTER COLUMN email DROP NOT NULL;

                    INSERT INTO usuarios_operadores (id, granja_id, nombre_usuario, nombre, password_hash, rol, activo, debe_cambiar_password)
                    SELECT 'd0000000-0000-0000-0000-0000000000a1', @granja, 'admin', 'Luis (Administrador General)', crypt('Prueba#2026', gen_salt('bf', 10)), 'administrador_financiero', TRUE, FALSE
                    WHERE NOT EXISTS (
                        SELECT 1 FROM usuarios_operadores
                        WHERE lower(nombre_usuario) = 'admin' OR rol = 'administrador_financiero'
                    )
                    ON CONFLICT (id) DO NOTHING;";

                await using var cmdUsers = new NpgsqlCommand(sqlAdminInicial, conn);
                cmdUsers.Parameters.AddWithValue("granja", granjaId);
                await cmdUsers.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente */ }

            // 12. Tablas de Proveedores, Catálogo de Productos para Compras y Reglas de Descuento (ejecución individual idempotente)
            var migracionesCompras = new[]
            {
                @"CREATE TABLE IF NOT EXISTS proveedores (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    codigo VARCHAR(50) NOT NULL UNIQUE,
                    nombre_comercial VARCHAR(150) NOT NULL,
                    razon_social VARCHAR(150),
                    ruc VARCHAR(50),
                    contacto_nombre VARCHAR(100),
                    telefono VARCHAR(50),
                    email VARCHAR(100),
                    direccion TEXT,
                    condiciones_pago VARCHAR(50) DEFAULT 'Contado',
                    activo BOOLEAN NOT NULL DEFAULT TRUE,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );",
                @"CREATE TABLE IF NOT EXISTS catalogo_proveedores_productos (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    proveedor_id UUID NOT NULL REFERENCES proveedores(id) ON DELETE CASCADE,
                    insumo_id UUID REFERENCES insumos_catalogo(id),
                    codigo_producto VARCHAR(50) NOT NULL,
                    nombre_producto VARCHAR(150) NOT NULL,
                    unidad_medida VARCHAR(30) NOT NULL DEFAULT 'qq (100 lbs)',
                    precio_unitario_usd NUMERIC(10,2) NOT NULL DEFAULT 0,
                    precio_unitario_nio NUMERIC(10,2) NOT NULL DEFAULT 0,
                    aplica_descuento BOOLEAN NOT NULL DEFAULT FALSE,
                    unidades_minimas_descuento INT NOT NULL DEFAULT 10,
                    tipo_descuento VARCHAR(20) NOT NULL DEFAULT 'porcentaje',
                    descuento_porcentaje NUMERIC(5,2) NOT NULL DEFAULT 0,
                    descuento_monetario_usd NUMERIC(10,2) NOT NULL DEFAULT 0,
                    descuento_monetario_nio NUMERIC(10,2) NOT NULL DEFAULT 0,
                    notas_promocion VARCHAR(200),
                    activo BOOLEAN NOT NULL DEFAULT TRUE,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );",
                @"CREATE TABLE IF NOT EXISTS ordenes_compra (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    numero_orden VARCHAR(50) NOT NULL UNIQUE,
                    proveedor_id UUID NOT NULL REFERENCES proveedores(id),
                    fecha_emision DATE NOT NULL DEFAULT CURRENT_DATE,
                    fecha_entrega_esperada DATE,
                    moneda VARCHAR(10) NOT NULL DEFAULT 'USD',
                    tasa_cambio NUMERIC(6,2) NOT NULL DEFAULT 36.80,
                    estado VARCHAR(30) NOT NULL DEFAULT 'borrador',
                    subtotal_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    descuento_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    total_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    subtotal_nio NUMERIC(12,2) NOT NULL DEFAULT 0,
                    descuento_nio NUMERIC(12,2) NOT NULL DEFAULT 0,
                    total_nio NUMERIC(12,2) NOT NULL DEFAULT 0,
                    solicitado_por_id UUID REFERENCES usuarios_operadores(id),
                    aprobado_por_id UUID REFERENCES usuarios_operadores(id),
                    observaciones TEXT,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS recibido_por VARCHAR(120);",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS fecha_recepcion TIMESTAMPTZ;",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS lote_fabricante VARCHAR(80);",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS fecha_vencimiento DATE;",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS bodega_destino VARCHAR(100);",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS tipo_compra VARCHAR(30) NOT NULL DEFAULT 'producto';",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS numero_factura VARCHAR(80);",
                "ALTER TABLE ordenes_compra ADD COLUMN IF NOT EXISTS gasto_transaccion_id UUID REFERENCES gastos_operativos_transacciones(id) ON DELETE SET NULL;",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS client_sync_id VARCHAR(100);",
                "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS logo_url TEXT;",
                "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS latitud NUMERIC(10,7);",
                "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS longitud NUMERIC(10,7);",
                "ALTER TABLE proveedores ADD COLUMN IF NOT EXISTS ubicacion_mapa_url TEXT;",
                "ALTER TABLE catalogo_proveedores_productos ADD COLUMN IF NOT EXISTS marca VARCHAR(100);",
                @"CREATE TABLE IF NOT EXISTS ordenes_compra_detalles (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    orden_compra_id UUID NOT NULL REFERENCES ordenes_compra(id) ON DELETE CASCADE,
                    catalogo_producto_id UUID REFERENCES catalogo_proveedores_productos(id),
                    insumo_id UUID REFERENCES insumos_catalogo(id),
                    descripcion VARCHAR(150) NOT NULL,
                    cantidad NUMERIC(10,2) NOT NULL,
                    unidad_medida VARCHAR(30) NOT NULL,
                    precio_unitario_usd NUMERIC(10,2) NOT NULL,
                    precio_unitario_nio NUMERIC(10,2) NOT NULL,
                    aplico_descuento BOOLEAN NOT NULL DEFAULT FALSE,
                    tipo_descuento VARCHAR(20) DEFAULT 'ninguno',
                    monto_descuento_unitario_usd NUMERIC(10,2) DEFAULT 0,
                    monto_descuento_linea_usd NUMERIC(12,2) DEFAULT 0,
                    subtotal_linea_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    total_linea_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    monto_descuento_linea_nio NUMERIC(12,2) DEFAULT 0,
                    total_linea_nio NUMERIC(12,2) NOT NULL DEFAULT 0,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );"
            };
            for (int i = 0; i < migracionesCompras.Length; i++)
            {
                await EjecutarMigracionSeguraAsync(conn, migracionesCompras[i], $"compras_{i + 1}");
            }

            await EnsureAlimentacionEtapasSchemaAsync(conn);

            // 13. Estructura de Galpones y Jaulas: 6 Jaulas por Galpón (5m fondo x 3m ancho = 15m²)
            try
            {
                string sqlJaulasMedidas = @"
                    ALTER TABLE jaulas_corrales 
                        ADD COLUMN IF NOT EXISTS largo_fondo_metros NUMERIC(4,2) DEFAULT 5.0,
                        ADD COLUMN IF NOT EXISTS ancho_metros NUMERIC(4,2) DEFAULT 3.0,
                        ADD COLUMN IF NOT EXISTS area_m2 NUMERIC(6,2) DEFAULT 15.0,
                        ADD COLUMN IF NOT EXISTS capacidad_lechones INT DEFAULT 20,
                        ADD COLUMN IF NOT EXISTS capacidad_adultos INT DEFAULT 6,
                        ADD COLUMN IF NOT EXISTS numero_jaula INT DEFAULT 1;

                    -- Reparar dimensiones NULL y vínculos de galpón huérfanos sin sobrescribir jaulas editadas por el usuario
                    UPDATE jaulas_corrales 
                    SET largo_fondo_metros = 5.0, ancho_metros = 3.0, area_m2 = 15.0, 
                        capacidad_lechones = 20, capacidad_adultos = 6
                    WHERE largo_fondo_metros IS NULL OR largo_fondo_metros = 0;

                    UPDATE jaulas_corrales j
                    SET galpon_id = CASE
                        WHEN j.codigo LIKE 'J-MAT-%' OR j.codigo LIKE 'G1-J%' THEN (SELECT id FROM galpones_naves WHERE codigo = 'GALP-01' LIMIT 1)
                        WHEN j.codigo LIKE '%GEST%'                          THEN (SELECT id FROM galpones_naves WHERE codigo = 'GALP-02' LIMIT 1)
                        WHEN j.codigo LIKE 'C-PREC-%'                        THEN (SELECT id FROM galpones_naves WHERE codigo = 'GALP-03' LIMIT 1)
                        ELSE (SELECT id FROM galpones_naves WHERE codigo = 'GALP-04' LIMIT 1)
                    END
                    WHERE j.galpon_id IS NULL;";

                await using var cmdJM = new NpgsqlCommand(sqlJaulasMedidas, conn);
                await cmdJM.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente */ }

            // 14. Catálogos Maestros Operativos (Labores, Horarios/Turnos, Clínico y Preferencias UI por Rol)
            try
            {
                string sqlCatalogosMaestros = @"
                    CREATE TABLE IF NOT EXISTS catalogo_labores_campo (
                        id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                        granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                        codigo VARCHAR(40) NOT NULL UNIQUE,
                        nombre VARCHAR(120) NOT NULL,
                        tipo_registro VARCHAR(30) NOT NULL,
                        categoria VARCHAR(50) NOT NULL,
                        etapa_sugerida VARCHAR(60),
                        galpon_sugerido VARCHAR(30),
                        duracion_sugerida VARCHAR(40),
                        tarifa_referencia_nio NUMERIC(12,2) NOT NULL DEFAULT 0,
                        centro_costo_codigo VARCHAR(20),
                        rol_sugerido VARCHAR(40),
                        requiere_insumo BOOLEAN NOT NULL DEFAULT FALSE,
                        activo BOOLEAN NOT NULL DEFAULT TRUE,
                        orden INT NOT NULL DEFAULT 100,
                        created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );

                    CREATE TABLE IF NOT EXISTS catalogo_horarios_turnos (
                        id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                        granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                        codigo VARCHAR(40) NOT NULL UNIQUE,
                        nombre VARCHAR(120) NOT NULL,
                        tipo_horario VARCHAR(30) NOT NULL,
                        hora_inicio VARCHAR(10) NOT NULL,
                        hora_fin VARCHAR(10),
                        categoria_actividad VARCHAR(40),
                        etapa_aplicable VARCHAR(60),
                        rol_responsable VARCHAR(40),
                        prioridad_default VARCHAR(20) NOT NULL DEFAULT 'Media',
                        descripcion VARCHAR(250),
                        activo BOOLEAN NOT NULL DEFAULT TRUE,
                        orden INT NOT NULL DEFAULT 100
                    );

                    CREATE TABLE IF NOT EXISTS catalogo_clinico_sanitario (
                        id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                        granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                        codigo VARCHAR(40) NOT NULL UNIQUE,
                        tipo_catalogo VARCHAR(35) NOT NULL,
                        nombre VARCHAR(120) NOT NULL,
                        subcategoria VARCHAR(60),
                        dias_retiro_referencia INT NOT NULL DEFAULT 0,
                        activo BOOLEAN NOT NULL DEFAULT TRUE,
                        orden INT NOT NULL DEFAULT 100
                    );

                    CREATE TABLE IF NOT EXISTS preferencias_ui_usuario (
                        usuario_id UUID PRIMARY KEY REFERENCES usuarios_operadores(id) ON DELETE CASCADE,
                        rol_base VARCHAR(40) NOT NULL,
                        modulos_visibles_json JSONB NOT NULL DEFAULT '[]'::jsonb,
                        acciones_rapidas_json JSONB NOT NULL DEFAULT '[]'::jsonb,
                        nav_inferior_json JSONB NOT NULL DEFAULT '[]'::jsonb,
                        galpon_predeterminado VARCHAR(30),
                        turno_predeterminado VARCHAR(40),
                        moneda_preferida VARCHAR(10) NOT NULL DEFAULT 'NIO',
                        modo_compacto BOOLEAN NOT NULL DEFAULT FALSE,
                        updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                    );

                    INSERT INTO catalogo_labores_campo (granja_id, codigo, nombre, tipo_registro, categoria, etapa_sugerida, galpon_sugerido, duracion_sugerida, tarifa_referencia_nio, centro_costo_codigo, rol_sugerido, requiere_insumo, orden)
                    SELECT @granja, d.codigo, d.nombre, d.tipo_registro, d.categoria, d.etapa_sugerida, d.galpon_sugerido, d.duracion_sugerida, d.tarifa_nio, d.cc_codigo, d.rol_sugerido, d.req_insumo, d.orden
                    FROM (VALUES
                        ('LAB-LIMP-GALP',   'Limpieza y lavado a presión de corrales',        'LABOR_CAMPO',     'Bioseguridad',     'Todas',       'GALP-04', 'Medio día (4h)',   160.00, 'CC-NOM',  'Operario',    FALSE, 10),
                        ('LAB-DESINF-PED',  'Desinfección, calado y recarga de pediluvios',   'LABOR_CAMPO',     'Bioseguridad',     'Todas',       'GALP-01', '2 horas (0.25j)',  80.00,  'CC-SAN',  'Operario',    TRUE,  20),
                        ('LAB-ALIM-MAN',    'Distribución y calibración de tolvas de comida', 'LABOR_CAMPO',     'Alimentación',     'Precebo',     'GALP-03', '2 horas (0.25j)',  80.00,  'CC-ALIM', 'Operario',    FALSE, 30),
                        ('LAB-PESAJE-LOT',  'Pesaje muestral y control GMD de lote',          'LABOR_CAMPO',     'Manejo',           'Crecimiento', 'GALP-04', 'Medio día (4h)',   160.00, 'CC-NOM',  'Operario',    FALSE, 40),
                        ('LAB-ASIST-PARTO', 'Vigilancia de partos y secado de lechones',      'LABOR_CAMPO',     'Maternidad',       'Maternidad',  'GALP-01', 'Jornal completo',  320.00, 'CC-NOM',  'Veterinario', FALSE, 50),
                        ('LAB-DETEC-CELO',  'Detección de celo y recela con verraco',         'LABOR_CAMPO',     'Reproducción',     'Gestación',   'GALP-02', '2 horas (0.25j)',  80.00,  'CC-NOM',  'Veterinario', FALSE, 60),
                        ('LAB-VAC-LOTE',    'Jornada de vacunación y desparasitación grupal', 'LABOR_CAMPO',     'Sanidad',          'Precebo',     'GALP-03', 'Medio día (4h)',   160.00, 'CC-SAN',  'Veterinario', TRUE,  70),
                        ('LAB-MANEJO-LECH', 'Descolmillado, corte de cola y muesqueo',        'LABOR_CAMPO',     'Maternidad',       'Maternidad',  'GALP-01', '2 horas (0.25j)',  80.00,  'CC-NOM',  'Veterinario', TRUE,  80),
                        ('LAB-MANT-HIDR',   'Revisión de chupones, bebederos y cortinas',     'LABOR_CAMPO',     'Mantenimiento',    'Todas',       'GALP-04', '2 horas (0.25j)',  80.00,  'CC-MANT', 'Operario',    FALSE, 90),
                        ('LAB-MOV-CORRAL',  'Traslado y reagrupación de cerdos entre corrales','LABOR_CAMPO',    'Manejo',           'Crecimiento', 'GALP-03', 'Medio día (4h)',   160.00, 'CC-NOM',  'Operario',    FALSE, 100),
                        ('GAS-JORNAL-EXT',  'Pago de jornal temporal adicional de campo',      'GASTO_OPERATIVO', 'Mano de Obra',     'Todas',       'GALP-04', 'Jornal completo',  320.00, 'CC-NOM',  'Administrador', FALSE, 110),
                        ('GAS-CAL-DESINF',  'Compra local de cal viva, cloro o jabón yodado', 'GASTO_OPERATIVO', 'Sanidad/Limpieza', 'Todas',       'GALP-01', NULL,               450.00, 'CC-SAN',  'Administrador', FALSE, 120),
                        ('GAS-REP-CHUPETE', 'Repuestos menores: chupones inox, manguera, llaves','GASTO_OPERATIVO','Mantenimiento',   'Todas',       'GALP-03', NULL,               380.00, 'CC-MANT', 'Administrador', FALSE, 130),
                        ('GAS-BOMB-TERM',   'Bombillos infrarrojos / calefacción maternidad', 'GASTO_OPERATIVO', 'Mantenimiento',    'Maternidad',  'GALP-01', NULL,               550.00, 'CC-MANT', 'Administrador', FALSE, 140),
                        ('GAS-COMBUST-GEN', 'Combustible motobomba lavado y planta eléctrica','GASTO_OPERATIVO', 'Combustible/Agua', 'Todas',       'GALP-04', NULL,               750.00, 'CC-SERV', 'Administrador', FALSE, 150),
                        ('GAS-FLETE-INS',   'Flete o acarreo de sacos de alimento / insumos', 'GASTO_OPERATIVO', 'Transporte',       'Todas',       'GALP-04', NULL,               600.00, 'CC-ALIM', 'Administrador', FALSE, 160),
                        ('GAS-ENERG-AGUA',  'Recibo energía eléctrica / bombeo de agua',      'GASTO_OPERATIVO', 'Servicios',        'Todas',       'GALP-01', NULL,               1850.00,'CC-SERV', 'Administrador', FALSE, 170),
                        ('GAS-HONOR-VET',   'Asistencia clínica / diagnóstico laboratorio ext.','GASTO_OPERATIVO','Otros',           'Todas',       'GALP-01', NULL,               1200.00,'CC-VET',  'Administrador', FALSE, 180)
                    ) AS d(codigo, nombre, tipo_registro, categoria, etapa_sugerida, galpon_sugerido, duracion_sugerida, tarifa_nio, cc_codigo, rol_sugerido, req_insumo, orden)
                    WHERE NOT EXISTS (SELECT 1 FROM catalogo_labores_campo)
                    ON CONFLICT (codigo) DO NOTHING;

                    INSERT INTO catalogo_horarios_turnos (granja_id, codigo, nombre, tipo_horario, hora_inicio, hora_fin, categoria_actividad, etapa_aplicable, rol_responsable, prioridad_default, descripcion, orden)
                    SELECT @granja, d.codigo, d.nombre, d.tipo_horario, d.h_ini, d.h_fin, d.cat, d.etapa, d.rol, d.prio, d.descr, d.orden
                    FROM (VALUES
                        ('TUR-MAN',       'Turno Mañana (06:00 - 14:00)',                'TURNO_JORNADA',    '06:00', '14:00', 'Manejo',       'Todas',       'Operario',    'Media',   'Primera jornada operativa.', 10),
                        ('TUR-TAR',       'Turno Tarde (14:00 - 20:00)',                 'TURNO_JORNADA',    '14:00', '20:00', 'Manejo',       'Todas',       'Operario',    'Media',   'Segunda jornada operativa.', 20),
                        ('TUR-NOC',       'Turno Guardia Nocturna (20:00 - 06:00)',      'TURNO_JORNADA',    '20:00', '06:00', 'Reproduccion', 'Maternidad',  'Operario',    'Alta',    'Vigilancia de partos inminentes.', 30),
                        ('TUR-COMP',      'Jornada Técnica Diurna (07:00 - 16:00)',      'TURNO_JORNADA',    '07:00', '16:00', 'Sanidad',      'Todas',       'Veterinario', 'Media',   'Horario administrativo y clínica.', 40),
                        ('ALIM-0630',     'Toma 1 · Mañana Temprano (06:30)',            'TOMA_ALIMENTO',    '06:30', '07:30', 'Alimentacion', 'Todas',       'Operario',    'Alta',    'Primera ración del día.', 50),
                        ('ALIM-1030',     'Toma 2 · Media Mañana Lechones (10:30)',      'TOMA_ALIMENTO',    '10:30', '11:00', 'Alimentacion', 'Precebo',     'Operario',    'Media',   'Refuerzo de preiniciador.', 60),
                        ('ALIM-1430',     'Toma 3 · Tarde Lechones / Nodrizas (14:30)',  'TOMA_ALIMENTO',    '14:30', '15:00', 'Alimentacion', 'Maternidad',  'Operario',    'Media',   'Tercera ración lactancia.', 70),
                        ('ALIM-1630',     'Toma 4 · Cierre Vespertino (16:30)',          'TOMA_ALIMENTO',    '16:30', '17:30', 'Alimentacion', 'Engorde',     'Operario',    'Alta',    'Segunda ración principal.', 80),
                        ('ALIM-1900',     'Toma 5 · Nocturna Maternidad (19:00)',        'TOMA_ALIMENTO',    '19:00', '19:30', 'Alimentacion', 'Maternidad',  'Operario',    'Media',   'Estímulo nocturno maternidad.', 90),
                        ('IA-1-MAN',      '1ra Dosis Inseminación · Mañana (07:00)',     'DOSIS_IA',         '07:00', '09:00', 'Reproduccion', 'Gestación',   'Veterinario', 'Alta',    'Primera aplicación seminal.', 100),
                        ('IA-2-TAR',      '2da Dosis Inseminación · Tarde +12h (17:00)', 'DOSIS_IA',         '17:00', '19:00', 'Reproduccion', 'Gestación',   'Veterinario', 'Alta',    'Segunda dosis de refuerzo.', 110),
                        ('IA-3-REF',      '3ra Dosis Refuerzo · Mañana Día +1 (07:00)',  'DOSIS_IA',         '07:00', '08:30', 'Reproduccion', 'Gestación',   'Veterinario', 'Media',   'Refuerzo tardío.', 120),
                        ('AGD-RACION-AM', 'Suministro Ración AM y Chequeo Bebederos',    'PLANTILLA_AGENDA', '06:30', '08:00', 'Alimentacion', 'Todas',       'Operario',    'Alta',    'Dispensar alimento según curva.', 130),
                        ('AGD-RONDA-MAT', 'Ronda de Maternidad, Calostro y Neonatos',    'PLANTILLA_AGENDA', '07:00', '08:30', 'Reproduccion', 'Maternidad',  'Veterinario', 'Urgente', 'Control lechoneras y nodrizas.', 140),
                        ('AGD-VAC-HIERRO','Aplicación de Hierro Dextrano + Toltrazuril', 'PLANTILLA_AGENDA', '08:30', '10:00', 'Sanidad',      'Maternidad',  'Veterinario', 'Alta',    'Protocolo Día 3 de vida.', 150),
                        ('AGD-ASEO-NAVE', 'Lavado, Desinfección y Recarga de Pediluvios','PLANTILLA_AGENDA', '09:30', '11:30', 'Bioseguridad', 'Todas',       'Operario',    'Media',   'Higienización de pasillos.', 160),
                        ('AGD-ECO-28D',   'Ecografía de Diagnóstico de Gestación (D+28)','PLANTILLA_AGENDA', '10:30', '12:00', 'Reproduccion', 'Gestación',   'Veterinario', 'Alta',    'Confirmación ultrasónica.', 170),
                        ('AGD-PESAJE-SEM','Pesaje Muestral Semanal y Calibración GMD',   'PLANTILLA_AGENDA', '13:30', '15:30', 'Manejo',       'Engorde',     'Operario',    'Media',   'Muestreo de peso por corral.', 180),
                        ('AGD-RACION-PM', 'Suministro Ración PM y Control Ventilación',  'PLANTILLA_AGENDA', '16:30', '17:30', 'Alimentacion', 'Todas',       'Operario',    'Alta',    'Segunda entrega diaria.', 190),
                        ('AGD-AUD-SILOS', 'Lectura de Nivel de Silos y Stock Kardex',    'PLANTILLA_AGENDA', '17:30', '18:30', 'Mantenimiento','Todas',       'Administrador','Media',  'Conciliación diaria de kilos.', 200)
                    ) AS d(codigo, nombre, tipo_horario, h_ini, h_fin, cat, etapa, rol, prio, descr, orden)
                    WHERE NOT EXISTS (SELECT 1 FROM catalogo_horarios_turnos)
                    ON CONFLICT (codigo) DO NOTHING;

                    INSERT INTO catalogo_clinico_sanitario (granja_id, codigo, tipo_catalogo, nombre, subcategoria, dias_retiro_referencia, orden)
                    SELECT @granja, d.codigo, d.tipo, d.nombre, d.subcat, d.retiro, d.orden
                    FROM (VALUES
                        ('MORT-APLAST',  'CAUSA_MORTALIDAD',    'Aplastamiento perinatal por madre',      'Maternidad', 0, 10),
                        ('MORT-INANIC',  'CAUSA_MORTALIDAD',    'Inanición / Bajo peso al nacer (<0.9kg)','Maternidad', 0, 20),
                        ('MORT-NEUMON',  'CAUSA_MORTALIDAD',    'Complejo respiratorio / Neumonía aguda', 'Precebo',    0, 30),
                        ('MORT-DIARR',   'CAUSA_MORTALIDAD',    'Colibacilosis / Diarrea severa neonatal','Maternidad', 0, 40),
                        ('MORT-INFEC',   'CAUSA_MORTALIDAD',    'Septicemia / Infección estreptocócica',  'Todas',      0, 50),
                        ('MORT-PROLAP',  'CAUSA_MORTALIDAD',    'Prolapso o torsión gástrica aguda',      'Engorde',    0, 60),
                        ('MORT-CARDIO',  'CAUSA_MORTALIDAD',    'Muerte súbita / Estrés cardiovascular',  'Engorde',    0, 70),
                        ('MORT-OTRA',    'CAUSA_MORTALIDAD',    'Accidente traumático / Sacrificio hum.', 'Todas',      0, 80),
                        ('DIAG-ANEMIA',  'DIAGNOSTICO_CLINICO', 'Profilaxis férrica / Anemia neonatal',   'Preventivo', 0, 10),
                        ('DIAG-RESP',    'DIAGNOSTICO_CLINICO', 'Infección respiratoria (Mycoplasma/APP)','Respiratorio',14, 20),
                        ('DIAG-DIGEST',  'DIAGNOSTICO_CLINICO', 'Enteritis bacteriana / Diarrea post-dest.','Digestivo',10, 30),
                        ('DIAG-MASTIT',  'DIAGNOSTICO_CLINICO', 'Síndrome MMA (Metritis-Mastitis-Agalactia)','Maternidad',7,40),
                        ('DIAG-PODAL',   'DIAGNOSTICO_CLINICO', 'Cojera / Inflamación articular y podal', 'Locomotor',  5, 50),
                        ('DIAG-PARASIT', 'DIAGNOSTICO_CLINICO', 'Control de endoparásitos y sarna',       'Preventivo', 18,60),
                        ('DIAG-VACUNA',  'DIAGNOSTICO_CLINICO', 'Inmunización programada calendario oficial','Biológico',0, 70),
                        ('DIAG-PARTO',   'DIAGNOSTICO_CLINICO', 'Asistencia obstétrica / Inducción oxitócica','Maternidad',0,80),
                        ('VIA-IM',       'VIA_ADMINISTRACION',  'Intramuscular profunda (IM)',             'Parenteral', 0, 10),
                        ('VIA-SC',       'VIA_ADMINISTRACION',  'Subcutánea (SC retroauricular)',         'Parenteral', 0, 20),
                        ('VIA-VO',       'VIA_ADMINISTRACION',  'Vía Oral (VO / Agua de bebida)',         'Oral',       0, 30),
                        ('VIA-TOP',      'VIA_ADMINISTRACION',  'Tópica / Desinfección cutánea',          'Externa',    0, 40),
                        ('VIA-IV',       'VIA_ADMINISTRACION',  'Intravenosa auricular (IV)',             'Parenteral', 0, 50),
                        ('IA-PCAI',      'TECNICA_IA',          'Post-Cervical (PCAI)',                   'inseminacion_post_cervical', 0, 10),
                        ('IA-TRAD',      'TECNICA_IA',          'Cervical Clásica Tradicional',           'inseminacion_cervical',      0, 20),
                        ('IA-MONTA',     'TECNICA_IA',          'Monta Natural Dirigida',                 'monta_natural',              0, 30),
                        ('ETP-MAT',      'ETAPA_ZOOTECNICA',    'Maternidad',                             '0 - 21 días',    0, 10),
                        ('ETP-PREC',     'ETAPA_ZOOTECNICA',    'Precebo',                                '22 - 70 días',   0, 20),
                        ('ETP-CREC',     'ETAPA_ZOOTECNICA',    'Crecimiento',                            '71 - 115 días',  0, 30),
                        ('ETP-ENG',      'ETAPA_ZOOTECNICA',    'Engorde',                                '116 - 165 días', 0, 40),
                        ('ETP-GEST',     'ETAPA_ZOOTECNICA',    'Gestación',                              'Reproductoras',  0, 50),
                        ('ETP-REEMP',    'ETAPA_ZOOTECNICA',    'Reemplazo',                              'Primerizas',     0, 60)
                    ) AS d(codigo, tipo, nombre, subcat, retiro, orden)
                    WHERE NOT EXISTS (SELECT 1 FROM catalogo_clinico_sanitario)
                    ON CONFLICT (codigo) DO NOTHING;";

                await using var cmdCatM = new NpgsqlCommand(sqlCatalogosMaestros, conn);
                cmdCatM.Parameters.AddWithValue("granja", granjaId);
                await cmdCatM.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente */ }

            // Paso 2.1b: Rutinas, Finanzas Fijos, Pedigrí, Carta de Venta y Relación Padrón <-> Reproducción (ejecución individual idempotente)
            var migracionesRutinas = new[]
            {
                @"CREATE TABLE IF NOT EXISTS rutinas_recurrentes_granja (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id),
                    titulo VARCHAR(200) NOT NULL,
                    descripcion TEXT,
                    tipo_actividad VARCHAR(60) NOT NULL DEFAULT 'Manejo',
                    prioridad VARCHAR(20) NOT NULL DEFAULT 'media',
                    frecuencia VARCHAR(30) NOT NULL DEFAULT 'diaria',
                    dias_semana_csv VARCHAR(30),
                    intervalo_dias INT NOT NULL DEFAULT 1,
                    dia_mes INT NOT NULL DEFAULT 1,
                    hora_programada VARCHAR(10) NOT NULL DEFAULT '08:00',
                    galpon_nombre VARCHAR(140),
                    lote_codigo VARCHAR(60),
                    cerda_caravana VARCHAR(60),
                    asignado_a_nombre VARCHAR(120),
                    asignado_a_rol VARCHAR(60),
                    fecha_inicio DATE NOT NULL DEFAULT CURRENT_DATE,
                    fecha_fin DATE,
                    activa BOOLEAN NOT NULL DEFAULT TRUE,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );",
                "ALTER TABLE tareas_actividades_granja ADD COLUMN IF NOT EXISTS rutina_id UUID REFERENCES rutinas_recurrentes_granja(id) ON DELETE SET NULL;",
                "CREATE UNIQUE INDEX IF NOT EXISTS uq_tareas_rutina_fecha ON tareas_actividades_granja (rutina_id, fecha_programada) WHERE rutina_id IS NOT NULL;",
                "CREATE INDEX IF NOT EXISTS idx_rutinas_activa ON rutinas_recurrentes_granja (activa, fecha_inicio);",
                "ALTER TABLE cerdos_individuales ADD COLUMN IF NOT EXISTS origen_ingreso VARCHAR(40) NOT NULL DEFAULT 'nacimiento_granja';",
                "ALTER TABLE cerdos_individuales ADD COLUMN IF NOT EXISTS proveedor_compra VARCHAR(150);",
                "ALTER TABLE cerdos_individuales ADD COLUMN IF NOT EXISTS costo_compra_usd NUMERIC(12,2) NOT NULL DEFAULT 0;",
                "ALTER TABLE cerdos_individuales ADD COLUMN IF NOT EXISTS numero_factura_compra VARCHAR(80);",
                "ALTER TABLE lotes_produccion ADD COLUMN IF NOT EXISTS origen_ingreso VARCHAR(40) NOT NULL DEFAULT 'nacimiento_granja';",
                "ALTER TABLE lotes_produccion ADD COLUMN IF NOT EXISTS proveedor_compra VARCHAR(150);",
                "ALTER TABLE lotes_produccion ADD COLUMN IF NOT EXISTS costo_compra_usd NUMERIC(12,2) NOT NULL DEFAULT 0;",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS naturaleza_gasto VARCHAR(20) NOT NULL DEFAULT 'variable';",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS categoria_contable VARCHAR(60) NOT NULL DEFAULT 'Operativo General';",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS es_planificado BOOLEAN NOT NULL DEFAULT TRUE;",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS plantilla_fija_id UUID;",
                "CREATE INDEX IF NOT EXISTS idx_gastos_naturaleza_fecha ON gastos_operativos_transacciones (naturaleza_gasto, fecha_contable DESC);",
                @"CREATE TABLE IF NOT EXISTS gastos_fijos_plantillas (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id),
                    centro_costo_id UUID NOT NULL REFERENCES centros_costo(id),
                    lote_id UUID REFERENCES lotes_produccion(id) ON DELETE SET NULL,
                    nombre VARCHAR(160) NOT NULL,
                    categoria_contable VARCHAR(60) NOT NULL DEFAULT 'Servicios Básicos',
                    tipo_movimiento VARCHAR(50) NOT NULL DEFAULT 'servicio_basico',
                    frecuencia VARCHAR(25) NOT NULL DEFAULT 'mensual',
                    dia_pago INT NOT NULL DEFAULT 1,
                    monto_base_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    moneda_original VARCHAR(10) NOT NULL DEFAULT 'NIO',
                    monto_original NUMERIC(12,2) NOT NULL DEFAULT 0,
                    proveedor VARCHAR(150),
                    observaciones TEXT,
                    activo BOOLEAN NOT NULL DEFAULT TRUE,
                    ultimo_mes_aplicado VARCHAR(7),
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                );",
                "ALTER TABLE gastos_fijos_plantillas ADD COLUMN IF NOT EXISTS distribuir_en_fechas BOOLEAN NOT NULL DEFAULT TRUE;",
                "ALTER TABLE gastos_fijos_plantillas ADD COLUMN IF NOT EXISTS dia_semana INT;",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS duracion_minutos INT;",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS desperdicio_alimento_kg NUMERIC(10,2);",
                "ALTER TABLE gastos_operativos_transacciones ADD COLUMN IF NOT EXISTS compuestos_limpieza TEXT;",
                @"CREATE TABLE IF NOT EXISTS gastos_fijos_cuotas_mensuales (
                    id UUID PRIMARY KEY DEFAULT gen_random_uuid(),
                    granja_id UUID NOT NULL REFERENCES granjas(id) ON DELETE CASCADE,
                    plantilla_id UUID NOT NULL REFERENCES gastos_fijos_plantillas(id) ON DELETE CASCADE,
                    periodo_mes VARCHAR(7) NOT NULL,
                    numero_cuota INT NOT NULL DEFAULT 1,
                    total_cuotas INT NOT NULL DEFAULT 1,
                    fecha_programada DATE NOT NULL,
                    monto_presupuestado_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    monto_presupuestado_orig NUMERIC(12,2) NOT NULL DEFAULT 0,
                    moneda_original VARCHAR(10) NOT NULL DEFAULT 'NIO',
                    estado VARCHAR(20) NOT NULL DEFAULT 'pendiente',
                    fecha_pago_real DATE,
                    monto_pagado_usd NUMERIC(12,2) NOT NULL DEFAULT 0,
                    monto_pagado_orig NUMERIC(12,2) NOT NULL DEFAULT 0,
                    numero_factura VARCHAR(80),
                    observaciones_pago TEXT,
                    transaccion_id UUID REFERENCES gastos_operativos_transacciones(id) ON DELETE SET NULL,
                    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                    UNIQUE (plantilla_id, periodo_mes, numero_cuota)
                );",
                "CREATE INDEX IF NOT EXISTS idx_gf_cuotas_periodo ON gastos_fijos_cuotas_mensuales (periodo_mes, fecha_programada);",
                "ALTER TABLE gastos_fijos_cuotas_mensuales ADD COLUMN IF NOT EXISTS tarea_agenda_id UUID REFERENCES tareas_actividades_granja(id) ON DELETE SET NULL;",
                "CREATE INDEX IF NOT EXISTS idx_gf_cuotas_tarea_agenda ON gastos_fijos_cuotas_mensuales (tarea_agenda_id);",
                @"ALTER TABLE cerdos_individuales
                    ADD COLUMN IF NOT EXISTS madre_crotal VARCHAR(80),
                    ADD COLUMN IF NOT EXISTS padre_codigo VARCHAR(80),
                    ADD COLUMN IF NOT EXISTS madre_raza VARCHAR(100),
                    ADD COLUMN IF NOT EXISTS padre_raza VARCHAR(100),
                    ADD COLUMN IF NOT EXISTS numero_camada VARCHAR(60),
                    ADD COLUMN IF NOT EXISTS peso_nacimiento_kg NUMERIC(6,2),
                    ADD COLUMN IF NOT EXISTS fecha_destete DATE;",
                @"ALTER TABLE liquidaciones_ventas
                    ADD COLUMN IF NOT EXISTS numero_carta_venta VARCHAR(60),
                    ADD COLUMN IF NOT EXISTS comprador_identificacion VARCHAR(60),
                    ADD COLUMN IF NOT EXISTS comprador_telefono VARCHAR(50),
                    ADD COLUMN IF NOT EXISTS comprador_direccion TEXT,
                    ADD COLUMN IF NOT EXISTS cerdo_ids_json TEXT,
                    ADD COLUMN IF NOT EXISTS tipo_venta VARCHAR(30) DEFAULT 'lote';",
                "ALTER TABLE lotes_produccion ADD COLUMN IF NOT EXISTS fin_productivo VARCHAR(30) NOT NULL DEFAULT 'engorde';",
                @"ALTER TABLE cerdos_individuales
                    ADD COLUMN IF NOT EXISTS fin_productivo VARCHAR(30) NOT NULL DEFAULT 'engorde',
                    ADD COLUMN IF NOT EXISTS cerda_reproductora_id UUID REFERENCES cerdas_reproductoras(id) ON DELETE SET NULL,
                    ADD COLUMN IF NOT EXISTS verraco_id UUID REFERENCES verracos_semen(id) ON DELETE SET NULL;",
                @"ALTER TABLE cerdas_reproductoras
                    ADD COLUMN IF NOT EXISTS cerdo_individual_id UUID REFERENCES cerdos_individuales(id) ON DELETE SET NULL,
                    ADD COLUMN IF NOT EXISTS origen_apartado VARCHAR(40) NOT NULL DEFAULT 'registro_directo',
                    ADD COLUMN IF NOT EXISTS fecha_apartado DATE;",
                "ALTER TABLE verracos_semen ADD COLUMN IF NOT EXISTS cerdo_individual_id UUID REFERENCES cerdos_individuales(id) ON DELETE SET NULL;"
            };
            for (int i = 0; i < migracionesRutinas.Length; i++)
            {
                await EjecutarMigracionSeguraAsync(conn, migracionesRutinas[i], $"rutinas_{i + 1}");
            }

            // Paso 2.2: Índices compuestos idempotentes para consultas por rol, fecha, catálogos y Sync
            try
            {
                const string sqlIndicesOptimizados = @"
                    CREATE INDEX IF NOT EXISTS idx_tareas_fecha_rol_estado
                        ON tareas_actividades_granja (fecha_programada, asignado_a_rol, estado);
                    CREATE INDEX IF NOT EXISTS idx_tareas_asignado_nombre
                        ON tareas_actividades_granja (asignado_a_nombre, fecha_programada);
                    CREATE INDEX IF NOT EXISTS idx_kardex_fecha_tipo
                        ON movimientos_kardex (fecha_hora DESC, tipo_movimiento);
                    CREATE INDEX IF NOT EXISTS idx_tratamientos_fecha
                        ON registro_tratamientos_clinicos (fecha_aplicacion DESC);
                    CREATE INDEX IF NOT EXISTS idx_cerdos_activo_etapa
                        ON cerdos_individuales (activo, etapa_actual);
                    CREATE INDEX IF NOT EXISTS idx_cerdos_jaula_activo
                        ON cerdos_individuales (jaula_corral_id) WHERE activo = true;
                    CREATE INDEX IF NOT EXISTS idx_lotes_galpon_activo
                        ON lotes_produccion (galpon_id) WHERE estado = 'activo';
                    CREATE INDEX IF NOT EXISTS idx_sensores_galpon
                        ON sensores_telemetria (galpon_id);
                    CREATE INDEX IF NOT EXISTS idx_jaulas_galpon_activo
                        ON jaulas_corrales (galpon_id, activo);
                    CREATE INDEX IF NOT EXISTS idx_labores_tipo_activo
                        ON catalogo_labores_campo (tipo_registro, activo, orden);
                    CREATE INDEX IF NOT EXISTS idx_horarios_tipo_activo
                        ON catalogo_horarios_turnos (tipo_horario, activo, orden);
                    CREATE INDEX IF NOT EXISTS idx_clinico_tipo_activo
                        ON catalogo_clinico_sanitario (tipo_catalogo, activo, orden);
                    CREATE INDEX IF NOT EXISTS idx_outbox_client_estado
                        ON sync_outbox_logs (client_sync_id, estado_procesamiento);
                    CREATE INDEX IF NOT EXISTS idx_alertas_estado_tipo_fecha
                        ON alertas_operativas_desviaciones (estado, tipo_alerta, fecha_deteccion DESC);
                    CREATE INDEX IF NOT EXISTS idx_usuarios_activo_rol
                        ON usuarios_operadores (activo, rol);
                    CREATE INDEX IF NOT EXISTS idx_usuarios_login_lower
                        ON usuarios_operadores (lower(nombre_usuario));
                    CREATE INDEX IF NOT EXISTS idx_ordenes_compra_tipo_fecha
                        ON ordenes_compra (tipo_compra, fecha_emision DESC);
                    CREATE INDEX IF NOT EXISTS idx_gastos_client_sync_id
                        ON gastos_operativos_transacciones (client_sync_id) WHERE client_sync_id IS NOT NULL;";
                await using var cmdIdx = new NpgsqlCommand(sqlIndicesOptimizados, conn);
                await cmdIdx.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente ante entornos con índices ya aplicados o permisos restringidos */ }

            // Paso 2.3: Columnas para Ventas, Pesajes individuales/jaula y notas de liquidación
            try
            {
                const string sqlDinamicoCols = @"
                    ALTER TABLE liquidaciones_ventas
                        ADD COLUMN IF NOT EXISTS observaciones TEXT,
                        ADD COLUMN IF NOT EXISTS moneda_original VARCHAR(10) DEFAULT 'USD',
                        ADD COLUMN IF NOT EXISTS precio_original_unitario NUMERIC(10,2),
                        ADD COLUMN IF NOT EXISTS unidad_peso_venta VARCHAR(10) DEFAULT 'kg',
                        ADD COLUMN IF NOT EXISTS registrado_por_id UUID REFERENCES usuarios_operadores(id);

                    ALTER TABLE pesajes_monitoreo ALTER COLUMN lote_id DROP NOT NULL;
                    ALTER TABLE pesajes_monitoreo
                        ADD COLUMN IF NOT EXISTS cerdo_id UUID REFERENCES cerdos_individuales(id) ON DELETE SET NULL,
                        ADD COLUMN IF NOT EXISTS jaula_corral_id UUID REFERENCES jaulas_corrales(id) ON DELETE SET NULL,
                        ADD COLUMN IF NOT EXISTS gmd_calculado_g_dia NUMERIC(6,1),
                        ADD COLUMN IF NOT EXISTS observaciones TEXT;";
                await using var cmdDin = new NpgsqlCommand(sqlDinamicoCols, conn);
                await cmdDin.ExecuteNonQueryAsync();
            }
            catch { /* Resiliente */ }

            _baseEntitiesListas = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nota al verificar entidades base en PostgreSQL (continuando de forma resiliente)");
        }
        finally
        {
            _baseLock.Release();
        }
    }

    private async Task EjecutarMigracionSeguraAsync(NpgsqlConnection conn, string sql, string etiqueta)
    {
        try
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Migración omitida ({Etiqueta}): {Msg}", etiqueta, ex.Message);
        }
    }

    // =========================================================================
    // 1. DASHBOARD PRINCIPAL (BI)
    // =========================================================================
    public async Task<(List<CatalogoGalponMovilDto> Galpones, List<CatalogoHorarioMovilDto> Turnos)> GetPreferenciasSelectorCatalogAsync()
    {
        await EnsureBaseEntitiesAsync();
        return await _cache.GetOrCreateAsync(CacheKey("sel_prefs"), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
            var galpones = new List<CatalogoGalponMovilDto>();
            var turnos = new List<CatalogoHorarioMovilDto>();

            await using var conn = CreateConnection();
            await conn.OpenAsync();

            try
            {
                await using var cmdG = new NpgsqlCommand(@"
                    SELECT codigo, nombre, tipo_sistema, capacidad_cabezas,
                           COALESCE(temperatura_ambiente_celsius, 22.0), COALESCE(humedad_relativa_pct, 60.0)
                    FROM galpones_naves
                    WHERE activo = TRUE
                    ORDER BY codigo;", conn);
                await using var rG = await cmdG.ExecuteReaderAsync();
                while (await rG.ReadAsync())
                    galpones.Add(new CatalogoGalponMovilDto(rG.GetString(0), rG.GetString(1), rG.GetString(2), rG.GetInt32(3), rG.GetDecimal(4), rG.GetDecimal(5)));
            }
            catch { /* Resiliente */ }

            try
            {
                await using var cmdH = new NpgsqlCommand(@"
                    SELECT codigo, nombre, tipo_horario, hora_inicio, COALESCE(hora_fin, ''),
                           COALESCE(categoria_actividad, ''), COALESCE(etapa_aplicable, ''),
                           COALESCE(rol_responsable, 'Operario'), prioridad_default, COALESCE(descripcion, '')
                    FROM catalogo_horarios_turnos
                    WHERE activo = TRUE AND tipo_horario = 'TURNO_JORNADA'
                    ORDER BY orden, hora_inicio;", conn);
                await using var rH = await cmdH.ExecuteReaderAsync();
                while (await rH.ReadAsync())
                    turnos.Add(new CatalogoHorarioMovilDto(
                        rH.GetString(0), rH.GetString(1), rH.GetString(2), rH.GetString(3), rH.GetString(4),
                        rH.GetString(5), rH.GetString(6), rH.GetString(7), rH.GetString(8), rH.GetString(9)));
            }
            catch { /* Resiliente */ }

            return (galpones, turnos);
        })!;
    }

    public async Task<DashboardBiViewModel> GetDashboardBiDataAsync(
        string? rolRaw = null,
        string? nombreUsuario = null,
        string? galponCodigo = null,
        IEnumerable<string>? modulosVisibles = null)
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(rolRaw);
        var usuarioNom = ResolveUserName(nombreUsuario);
        var galponClean = string.IsNullOrWhiteSpace(galponCodigo) ? "" : galponCodigo.Trim();
        var visSet = modulosVisibles?
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select(m => m.Trim().ToUpperInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visKey = visSet != null && visSet.Count > 0 ? string.Join(",", visSet.OrderBy(x => x)) : "ALL";

        bool Ver(string modulo) => visSet == null || visSet.Count == 0 || visSet.Contains(modulo);

        return (await _cache.GetOrCreateAsync(CacheKey("dash", rol, usuarioNom, galponClean, visKey), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15);

            var model = new DashboardBiViewModel();
            bool esAdmin = rol == AppRoles.Administrador;
            bool esVet = rol == AppRoles.Veterinario;
            bool esOp = rol == AppRoles.Operario;

            await using var conn = CreateConnection();
            await conn.OpenAsync();
            await MaterializarRutinasEnRangoAsync(conn, DateTime.Today, DateTime.Today);

            // Resolver galpón si hay filtro activo
            Guid? galponIdFiltro = null;
            string galponNombreFiltro = "";
            if (!string.IsNullOrWhiteSpace(galponClean))
            {
                try
                {
                    await using var cmdGf = new NpgsqlCommand(@"
                        SELECT id, nombre
                        FROM galpones_naves
                        WHERE activo = TRUE AND (upper(codigo) = upper(@g) OR upper(nombre) = upper(@g))
                        LIMIT 1;", conn);
                    cmdGf.Parameters.AddWithValue("g", galponClean);
                    await using var rGf = await cmdGf.ExecuteReaderAsync();
                    if (await rGf.ReadAsync())
                    {
                        galponIdFiltro = rGf.GetGuid(0);
                        galponNombreFiltro = rGf.GetString(1);
                    }
                    else
                    {
                        galponNombreFiltro = galponClean;
                    }
                }
                catch { galponNombreFiltro = galponClean; }
            }

            // 1.1 KPI Financiero (Solo Administrador)
            if (esAdmin)
            {
                try
                {
                    await using var cmd = new NpgsqlCommand("SELECT costo_por_kg_producido_usd, variacion_vs_target_usd FROM v_analisis_costo_kg_producido LIMIT 1;", conn);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        model.CostoKgProducido = reader.IsDBNull(0) ? 0.00m : reader.GetDecimal(0);
                        model.VariacionCostoTarget = reader.IsDBNull(1) ? 0.00m : reader.GetDecimal(1);
                    }
                }
                catch { /* Resiliente */ }
            }

            // 1.2 Escalares consolidados compartidos (1 solo roundtrip)
            try
            {
                await using var cmdCore = new NpgsqlCommand(@"
                    SELECT
                        COALESCE((SELECT AVG(gmd_actual_g_dia) FROM lotes_produccion WHERE estado = 'activo' AND (@gid::uuid IS NULL OR galpon_id = @gid::uuid)), 0),
                        (SELECT COUNT(*) FROM lotes_produccion WHERE estado = 'activo' AND (@gid::uuid IS NULL OR galpon_id = @gid::uuid)),
                        (SELECT COUNT(*) FROM jaulas_corrales WHERE activo = true AND ocupacion_actual > 0 AND (@gid::uuid IS NULL OR galpon_id = @gid::uuid)),
                        (SELECT COUNT(*) FROM jaulas_corrales WHERE activo = true AND (@gid::uuid IS NULL OR galpon_id = @gid::uuid)),
                        COALESCE((SELECT SUM(cantidad) FROM movimientos_kardex WHERE tipo_movimiento LIKE 'salida%' AND fecha_hora::date = CURRENT_DATE), 0);", conn);
                cmdCore.Parameters.Add(new NpgsqlParameter("gid", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)galponIdFiltro ?? DBNull.Value });
                await using var rCore = await cmdCore.ExecuteReaderAsync();
                if (await rCore.ReadAsync())
                {
                    model.GmdPromedio = Convert.ToInt32(rCore.GetDecimal(0));
                    model.LotesActivosCount = Convert.ToInt32(rCore.GetInt64(1));
                    model.JaulasOcupadas = Convert.ToInt32(rCore.GetInt64(2));
                    model.JaulasTotales = Convert.ToInt32(rCore.GetInt64(3));
                    model.AlimentoSuministradoHoyKg = rCore.IsDBNull(4) ? 0m : Convert.ToDecimal(rCore.GetDecimal(4));
                }
            }
            catch { /* Resiliente */ }

            // 1.3 KPIs Reproductivos y Sanitarios consolidados (Solo Administrador o Veterinario)
            if (esAdmin || esVet)
            {
                try
                {
                    await using var cmdClin = new NpgsqlCommand(@"
                        SELECT
                            COALESCE((SELECT ROUND((COUNT(CASE WHEN resultado_concepcion = 'confirmada_positiva' THEN 1 END)::numeric / NULLIF(COUNT(*), 0)) * 100, 1) FROM servicios_inseminacion), 0),
                            (SELECT COUNT(*) FROM servicios_inseminacion),
                            (SELECT COUNT(CASE WHEN resultado_concepcion = 'confirmada_positiva' THEN 1 END) FROM servicios_inseminacion),
                            COALESCE((SELECT AVG(nacidos_vivos) FROM partos), 0),
                            (SELECT COUNT(*) FROM registro_tratamientos_clinicos WHERE fecha_aplicacion >= date_trunc('month', CURRENT_DATE)),
                            COALESCE((SELECT SUM(dosis_aplicada) FROM registro_tratamientos_clinicos WHERE fecha_aplicacion >= date_trunc('month', CURRENT_DATE)), 0),
                            (SELECT COUNT(DISTINCT crotal_cerda) FROM registro_tratamientos_clinicos WHERE fecha_aplicacion >= date_trunc('month', CURRENT_DATE));", conn);
                    await using var rClin = await cmdClin.ExecuteReaderAsync();
                    if (await rClin.ReadAsync())
                    {
                        model.TasaFertilidad = rClin.IsDBNull(0) ? 0m : rClin.GetDecimal(0);
                        model.ServiciosMes = Convert.ToInt32(rClin.GetInt64(1));
                        model.ConfirmadasEco = Convert.ToInt32(rClin.GetInt64(2));
                        model.PromedioNacidosVivos = rClin.IsDBNull(3) ? 0m : Math.Round(Convert.ToDecimal(rClin.GetDecimal(3)), 1);
                        model.TratamientosAplicadosMes = Convert.ToInt32(rClin.GetInt64(4));
                        model.DosisMedicamentosMlMes = rClin.IsDBNull(5) ? 0m : rClin.GetDecimal(5);
                        model.AnimalesBajoTratamiento = Convert.ToInt32(rClin.GetInt64(6));
                    }
                }
                catch { /* Resiliente */ }
            }

            // 1.4 Silos individuales y Capacidad Total
            if (Ver("SILOS_NIVEL") || Ver("METRICAS_VIVO"))
            {
                await using var cmd = new NpgsqlCommand("SELECT id, codigo, nombre, capacidad_maxima_kg, nivel_actual_kg, COALESCE(tipo_insumo_principal, 'Concentrado') FROM silos_depositos ORDER BY codigo;", conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                decimal totNivel = 0;
                decimal totCap = 0;
                while (await reader.ReadAsync())
                {
                    var cap = reader.GetDecimal(3);
                    var niv = reader.GetDecimal(4);
                    totNivel += niv;
                    totCap += cap;
                    model.Silos.Add(new SiloDetalleItem
                    {
                        Id = reader.GetGuid(0),
                        Codigo = reader.GetString(1),
                        Nombre = reader.GetString(2),
                        CapacidadMaximaKg = cap,
                        NivelActualKg = niv,
                        InsumoPrincipal = reader.GetString(5)
                    });
                }
                model.ToneladasSilo = Math.Round(totNivel / 1000.0m, 2);
                model.PorcentajeCapacidadSilos = totCap > 0 ? (int)Math.Round((totNivel / totCap) * 100m) : 0;
            }

            // 1.6 Tareas de Hoy filtradas por rol y galpón
            if (Ver("TAREAS_HOY") || Ver("METRICAS_VIVO"))
            {
                try
                {
                    var roleFilterSql = esOp
                        ? " AND (COALESCE(asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                        : (esVet
                            ? " AND (COALESCE(asignado_a_rol, '') IN ('Veterinario', 'director_veterinario', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                            : "");
                    var galponFilterSql = !string.IsNullOrWhiteSpace(galponClean)
                        ? " AND (galpon_nombre ILIKE @gCodPat OR (@gNomPat <> '' AND galpon_nombre ILIKE @gNomPat)) "
                        : "";

                    await using var cmd = new NpgsqlCommand($@"
                        SELECT id, titulo, descripcion, tipo_actividad, prioridad, estado,
                               fecha_programada, hora_programada, COALESCE(galpon_nombre, ''),
                               COALESCE(lote_codigo, ''), COALESCE(cerda_caravana, ''),
                               COALESCE(asignado_a_nombre, ''), COALESCE(asignado_a_rol, '')
                        FROM tareas_actividades_granja
                        WHERE fecha_programada = CURRENT_DATE
                        {roleFilterSql}
                        {galponFilterSql}
                        ORDER BY CASE lower(prioridad) WHEN 'urgente' THEN 1 WHEN 'alta' THEN 2 WHEN 'media' THEN 3 ELSE 4 END, hora_programada ASC;", conn);
                    if (esOp || esVet)
                        cmd.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(usuarioNom) ? "" : $"%{usuarioNom}%");
                    if (!string.IsNullOrWhiteSpace(galponClean))
                    {
                        cmd.Parameters.AddWithValue("gCodPat", $"%{galponClean}%");
                        cmd.Parameters.AddWithValue("gNomPat", string.IsNullOrWhiteSpace(galponNombreFiltro) ? "" : $"%{galponNombreFiltro}%");
                    }

                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var tarea = new TareaActividadItem
                        {
                            Id = reader.GetGuid(0),
                            Titulo = reader.GetString(1),
                            Descripcion = reader.IsDBNull(2) ? "" : reader.GetString(2),
                            TipoActividad = reader.GetString(3),
                            Prioridad = reader.GetString(4),
                            Estado = reader.GetString(5),
                            FechaProgramada = reader.GetDateTime(6),
                            HoraProgramada = reader.GetString(7),
                            GalponNombre = reader.GetString(8),
                            LoteCodigo = reader.GetString(9),
                            CerdaCaravana = reader.GetString(10),
                            AsignadoANombre = reader.GetString(11),
                            AsignadoARol = reader.GetString(12)
                        };
                        model.TareasHoy.Add(tarea);
                        if (tarea.EstaCompletada) model.TareasCompletadasHoy++;
                        else model.TareasPendientesHoy++;
                    }
                }
                catch { /* Resiliente */ }
            }

            // 1.9 Radar de Partos Inminentes (Exclusivo Administrador / Veterinario)
            if ((esAdmin || esVet) && (Ver("ACCIONES_RAPIDAS") || Ver("RADAR_PARTOS")))
            {
                try
                {
                    await using var cmd = new NpgsqlCommand("SELECT crotal_cerda, COALESCE(jaula_numero, 'Por asignar'), COALESCE(galpon_actual, 'Maternidad'), dias_para_parto, estado_alerta FROM v_radar_partos_inminentes LIMIT 6;", conn);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        model.RadarPartos.Add(new PartoInminenteItem
                        {
                            Caravana = reader.GetString(0),
                            Jaula = reader.GetString(1),
                            DiasParaParto = reader.GetInt32(3),
                            AvisoTemporal = reader.GetString(4)
                        });
                    }
                }
                catch { /* Resiliente */ }
            }

            // 1.10 Lotes Activos DataGrid (filtrado por galpón si aplica)
            await using (var cmd = new NpgsqlCommand(@"
                SELECT l.id, l.codigo_lote,
                       COALESCE(NULLIF(l.fase_actual, ''), l.etapa_zootecnica),
                       COALESCE(NULLIF(l.cantidad_actual_cabezas, 0), l.cantidad_actual, 0) AS cabezas,
                       COALESCE(NULLIF(l.peso_promedio_actual_kg, 0),
                                ROUND(l.peso_actual_total_kg / NULLIF(COALESCE(NULLIF(l.cantidad_actual_cabezas, 0), l.cantidad_actual), 0), 2),
                                0) AS peso_prom,
                       COALESCE(l.gmd_actual_g_dia, 0),
                       COALESCE(g.nombre, 'Nave General') AS galpon_nombre,
                       COALESCE(l.fcr_actual, 0)
                FROM lotes_produccion l
                LEFT JOIN galpones_naves g ON l.galpon_id = g.id
                WHERE l.estado = 'activo'
                  AND (@gid::uuid IS NULL OR l.galpon_id = @gid::uuid)
                ORDER BY l.codigo_lote;", conn))
            {
                cmd.Parameters.Add(new NpgsqlParameter("gid", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)galponIdFiltro ?? DBNull.Value });
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    model.Lotes.Add(new LoteItemBi
                    {
                        Id = reader.GetGuid(0),
                        Codigo = reader.GetString(1),
                        Etapa = reader.GetString(2),
                        Cabezas = reader.GetInt32(3),
                        PesoPromedioKg = reader.IsDBNull(4) ? 0m : reader.GetDecimal(4),
                        Gmd = reader.IsDBNull(5) ? 0m : reader.GetDecimal(5),
                        Galpon = reader.IsDBNull(6) ? "Nave General" : reader.GetString(6),
                        Fcr = reader.IsDBNull(7) ? 0m : reader.GetDecimal(7)
                    });
                }
            }

            // 1.11 Alertas Operativas filtradas por rol en SQL
            var alertaSqlFilter = esOp
                ? " AND tipo_alerta NOT IN ('desviacion_financiera', 'protocolo_sanitario', 'mortalidad_anormal') "
                : (esVet ? " AND tipo_alerta <> 'desviacion_financiera' " : "");
            await using (var cmd = new NpgsqlCommand($@"
                SELECT tipo_alerta, nivel_severidad, descripcion, valor_detectado, fecha_deteccion
                FROM alertas_operativas_desviaciones
                WHERE estado = 'abierta'
                {alertaSqlFilter}
                ORDER BY fecha_deteccion DESC LIMIT 4;", conn))
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    model.Alertas.Add(new AlertaBiItem
                    {
                        Tipo = reader.GetString(0),
                        Severidad = reader.GetString(1),
                        Descripcion = reader.GetString(2),
                        ValorDetectado = reader.IsDBNull(3) ? "" : reader.GetString(3),
                        Fecha = reader.GetDateTime(4)
                    });
                }
            }

            // 1.12 Gráficos Financieros (Solo Administrador y cuando el módulo esté visible)
            if (esAdmin && Ver("RESUMEN_FINANCIERO"))
            {
                await CargarGraficosFinancierosAsync(conn, model.BarrasCentroCosto, model.BarrasMensuales, (ingresos, gastos, _) =>
                {
                    model.TotalIngresosVentasUsd = ingresos;
                    model.TotalGastosOperativosUsd = gastos;
                });
            }

            return model;
        }))!;
    }

    // =========================================================================
    // 2. FINANZAS & PRESUPUESTOS AUTOMÁTICOS (CRUD COMPLETO)
    // =========================================================================
    public async Task<PresupuestosViewModel> GetPresupuestosDataAsync(string? loteCodigoFiltro = null, string? periodoMesFijos = null)
    {
        await EnsureBaseEntitiesAsync();

        var model = new PresupuestosViewModel();
        var mesNorm = NormalizarPeriodoMes(periodoMesFijos);
        model.PeriodoMesFijos = mesNorm;
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 2.1 Lista de Lotes disponibles
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo_lote, etapa_zootecnica FROM lotes_produccion ORDER BY codigo_lote;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.ListaLotes.Add(new LoteSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Etapa = reader.GetString(2)
                });
            }
        }

        // 2.2 Lista de Centros de Costo (Alimento, Mano de Obra, Servicios, etc.)
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo, nombre, COALESCE(porcentaje_peso_presupuestal, 0) FROM centros_costo ORDER BY codigo;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.ListaCentrosCosto.Add(new CentroCostoSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2),
                    PorcentajePesoPresupuestal = reader.GetDecimal(3)
                });
            }
        }

        // 2.3 Matriz Presupuestaria de Presupuestos_lote
        string sql = @"
            SELECT p.id, p.rubro_nombre, l.codigo_lote, p.monto_estimado_usd, 
                   p.monto_ejecutado_usd, p.porcentaje_desviacion, p.estado_bi, 
                   cc.nombre as centro_costo, p.lote_id, p.centro_costo_id
            FROM presupuestos_lote p
            JOIN lotes_produccion l ON p.lote_id = l.id
            JOIN centros_costo cc ON p.centro_costo_id = cc.id";

        bool tieneFiltro = !string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS";
        if (tieneFiltro)
        {
            sql += " WHERE l.codigo_lote = @lote";
        }
        sql += " ORDER BY p.porcentaje_desviacion DESC;";

        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            if (tieneFiltro)
            {
                cmd.Parameters.AddWithValue("lote", loteCodigoFiltro!);
            }
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                model.Presupuestos.Add(new PresupuestoRubroItem
                {
                    Id = reader.GetGuid(0),
                    Rubro = reader.GetString(1),
                    LoteCodigo = reader.GetString(2),
                    MontoEstimado = reader.GetDecimal(3),
                    MontoEjecutado = reader.GetDecimal(4),
                    PorcentajeDesviacion = reader.GetDecimal(5),
                    EstadoBi = reader.GetString(6),
                    CentroCosto = reader.GetString(7),
                    LoteId = reader.GetGuid(8),
                    CentroCostoId = reader.GetGuid(9)
                });
            }
        }

        // 2.4 Historial Detallado de Gastos Reales Transaccionados (incluye gastos generales de granja sin lote)
        string sqlGastos = @"
            SELECT g.id, g.lote_id, COALESCE(l.codigo_lote, 'Granja General') AS lote_codigo, cc.nombre AS centro_costo,
                   g.concepto_detalle, COALESCE(NULLIF(g.proveedor_factura, ''), COALESCE(g.proveedor_beneficiario, 'Sin Proveedor')),
                   g.monto_usd, g.fecha_contable, g.tipo_movimiento,
                   COALESCE(u.nombre, 'Administrador') AS registrado_por,
                   COALESCE(g.naturaleza_gasto, 'variable') AS naturaleza_gasto,
                   COALESCE(g.categoria_contable, 'Operativo General') AS categoria_contable,
                   COALESCE(g.es_planificado, TRUE) AS es_planificado,
                   COALESCE(g.numero_factura_soporte, '') AS numero_factura,
                   g.centro_costo_id
            FROM gastos_operativos_transacciones g
            LEFT JOIN lotes_produccion l ON g.lote_id = l.id
            JOIN centros_costo cc ON g.centro_costo_id = cc.id
            LEFT JOIN usuarios_operadores u ON g.registrado_por_id = u.id";

        if (tieneFiltro)
        {
            sqlGastos += " WHERE l.codigo_lote = @lote";
        }
        sqlGastos += " ORDER BY g.fecha_contable DESC, g.created_at DESC LIMIT 100;";

        await using (var cmdG = new NpgsqlCommand(sqlGastos, conn))
        {
            if (tieneFiltro)
            {
                cmdG.Parameters.AddWithValue("lote", loteCodigoFiltro!);
            }
            await using var readerG = await cmdG.ExecuteReaderAsync();
            while (await readerG.ReadAsync())
            {
                model.GastosRecientes.Add(new GastoOperativoItem
                {
                    Id = readerG.GetGuid(0),
                    LoteId = readerG.IsDBNull(1) ? (Guid?)null : readerG.GetGuid(1),
                    LoteCodigo = readerG.GetString(2),
                    CentroCosto = readerG.GetString(3),
                    Concepto = readerG.GetString(4),
                    Proveedor = readerG.GetString(5),
                    MontoUsd = readerG.GetDecimal(6),
                    Fecha = readerG.GetDateTime(7),
                    TipoMovimiento = readerG.GetString(8),
                    RegistradoPor = readerG.GetString(9),
                    NaturalezaGasto = readerG.GetString(10),
                    CategoriaContable = readerG.GetString(11),
                    EsPlanificado = readerG.GetBoolean(12),
                    NumeroFactura = readerG.GetString(13),
                    CentroCostoId = readerG.GetGuid(14)
                });
            }
        }

        // 2.4b Totales contables por naturaleza (Fijos vs Variables vs No Planificados)
        string sqlNat = @"
            SELECT
                COALESCE(SUM(CASE WHEN COALESCE(g.naturaleza_gasto, 'variable') = 'fijo' THEN g.monto_usd ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN COALESCE(g.naturaleza_gasto, 'variable') <> 'fijo' THEN g.monto_usd ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN COALESCE(g.es_planificado, TRUE) = FALSE THEN g.monto_usd ELSE 0 END), 0)
            FROM gastos_operativos_transacciones g
            LEFT JOIN lotes_produccion l ON g.lote_id = l.id" +
            (tieneFiltro ? " WHERE l.codigo_lote = @lote;" : ";");
        await using (var cmdNat = new NpgsqlCommand(sqlNat, conn))
        {
            if (tieneFiltro) cmdNat.Parameters.AddWithValue("lote", loteCodigoFiltro!);
            await using var rNat = await cmdNat.ExecuteReaderAsync();
            if (await rNat.ReadAsync())
            {
                model.TotalGastosFijosUsd = rNat.GetDecimal(0);
                model.TotalGastosVariablesUsd = rNat.GetDecimal(1);
                model.TotalGastosNoPlanificadosUsd = rNat.GetDecimal(2);
            }
        }

        // 2.4c Plantillas de Gastos Fijos / Estáticos y Cronograma Consecutivo Mensual
        model.PlantillasGastosFijos = await GetPlantillasGastosFijosAsync(conn);
        if (model.PlantillasGastosFijos.Any(p => p.Activo))
        {
            await CargarPresupuestoFijosMesAsync(mesNorm, soloSiMesVacio: true);
        }
        model.CuotasFijosMes = await GetCuotasGastosFijosMesAsync(mesNorm, conn);
        model.TotalFijosPresupuestadoMesUsd = Math.Round(model.CuotasFijosMes.Sum(c => c.MontoPresupuestadoUsd), 2);
        model.TotalFijosPagadoMesUsd = Math.Round(model.CuotasFijosMes.Where(c => c.Estado == "pagado").Sum(c => c.MontoPagadoUsd), 2);
        model.TotalFijosPendienteMesUsd = Math.Round(model.CuotasFijosMes.Where(c => c.Estado == "pendiente").Sum(c => c.MontoPresupuestadoUsd), 2);
        var presDePagadasUsd = model.CuotasFijosMes.Where(c => c.Estado == "pagado").Sum(c => c.MontoPresupuestadoUsd);
        model.VariacionFijosPagadosMesUsd = Math.Round(model.TotalFijosPagadoMesUsd - presDePagadasUsd, 2);
        model.ProyeccionDesviacionCierreMesUsd = Math.Round((model.TotalFijosPagadoMesUsd + model.TotalFijosPendienteMesUsd) - model.TotalFijosPresupuestadoMesUsd, 2);

        foreach (var pf in model.PlantillasGastosFijos)
        {
            var cuotasPf = model.CuotasFijosMes.Where(c => c.PlantillaId == pf.Id).ToList();
            pf.CuotasMesTotal = cuotasPf.Count;
            pf.CuotasMesPagadas = cuotasPf.Count(c => c.Estado == "pagado");
            pf.PresupuestadoMesUsd = Math.Round(cuotasPf.Sum(c => c.MontoPresupuestadoUsd), 2);
            pf.PagadoMesUsd = Math.Round(cuotasPf.Where(c => c.Estado == "pagado").Sum(c => c.MontoPagadoUsd), 2);
            pf.PendienteMesUsd = Math.Round(cuotasPf.Where(c => c.Estado == "pendiente").Sum(c => c.MontoPresupuestadoUsd), 2);
            pf.PresupuestadoPagadasMesUsd = Math.Round(cuotasPf.Where(c => c.Estado == "pagado").Sum(c => c.MontoPresupuestadoUsd), 2);
        }

        var fechaRefCompromiso = DateTime.TryParseExact(mesNorm + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var fMesRef)
            ? fMesRef
            : DateTime.Today;
        model.CompromisoMensualFijosUsd = model.TotalFijosPresupuestadoMesUsd > 0
            ? model.TotalFijosPresupuestadoMesUsd
            : Math.Round(model.PlantillasGastosFijos
                .Where(p => p.Activo)
                .Sum(p =>
                {
                    var freq = (p.Frecuencia ?? "mensual").ToLowerInvariant();
                    if (freq is "semanal" or "quincenal")
                    {
                        if (p.DistribuirEnFechas) return p.MontoBaseUsd;
                        var fechasMes = CalcularFechasPagoCalendario(fechaRefCompromiso, freq, p.DiaPago, p.DiaSemana);
                        return p.MontoBaseUsd * Math.Max(1, fechasMes.Count);
                    }
                    return freq switch
                    {
                        "bimestral" => p.MontoBaseUsd / 2m,
                        "anual" => p.MontoBaseUsd / 12m,
                        _ => p.MontoBaseUsd
                    };
                }), 2);

        // 2.5 Insumos de Alimento para reporte de Operario
        await using (var cmdA = new NpgsqlCommand(@"
            SELECT i.id, i.codigo_sku as sku, i.nombre, c.nombre as categoria, i.unidad_medida as unidad_medida_base, i.costo_unitario_promedio_usd, i.stock_actual
            FROM insumos_catalogo i
            JOIN categorias_insumos c ON i.categoria_id = c.id
            WHERE c.codigo IN ('ALIM', 'MP', 'PRE') AND i.activo = true
            ORDER BY i.nombre;", conn))
        await using (var readerA = await cmdA.ExecuteReaderAsync())
        {
            while (await readerA.ReadAsync())
            {
                model.InsumosAlimentos.Add(new InsumoDbItem
                {
                    Id = readerA.GetGuid(0),
                    Sku = readerA.GetString(1),
                    Nombre = readerA.GetString(2),
                    Categoria = readerA.GetString(3),
                    Unidad = readerA.GetString(4),
                    CostoUnitario = readerA.GetDecimal(5),
                    StockActual = readerA.GetDecimal(6)
                });
            }
        }

        // 2.6 Medicamentos y Biológicos para reporte de Veterinario (excluye descartables KIT)
        await using (var cmdM = new NpgsqlCommand(@"
            SELECT i.id, i.codigo_sku as sku, i.nombre, c.nombre as categoria, i.unidad_medida as unidad_medida_base, i.costo_unitario_promedio_usd, i.stock_actual
            FROM insumos_catalogo i
            JOIN categorias_insumos c ON i.categoria_id = c.id
            WHERE c.codigo = 'MED' AND i.activo = true
            ORDER BY i.nombre;", conn))
        await using (var readerM = await cmdM.ExecuteReaderAsync())
        {
            while (await readerM.ReadAsync())
            {
                model.InsumosMedicamentos.Add(new InsumoDbItem
                {
                    Id = readerM.GetGuid(0),
                    Sku = readerM.GetString(1),
                    Nombre = readerM.GetString(2),
                    Categoria = readerM.GetString(3),
                    Unidad = readerM.GetString(4),
                    CostoUnitario = readerM.GetDecimal(5),
                    StockActual = readerM.GetDecimal(6)
                });
            }
        }

        // 2.7 Auditoría de Tratamientos Clínicos e Insumos Consumidos
        try
        {
            string sqlTratamientos = @"
                SELECT id, fecha_aplicacion, crotal_cerda, COALESCE(galpon_jaula, 'Maternidad A'),
                       nombre_medicamento, dosis_aplicada, unidad_medida, 
                       frasco_volumen_inicial, frasco_volumen_restante,
                       insumos_kit_detalle, via_administracion, diagnostico,
                       veterinario_responsable, COALESCE(matricula_veterinario, 'MVZ-9402'),
                       costo_total_usd
                FROM registro_tratamientos_clinicos
                ORDER BY fecha_aplicacion DESC
                LIMIT 40;";
            await using (var cmdT = new NpgsqlCommand(sqlTratamientos, conn))
            await using (var readerT = await cmdT.ExecuteReaderAsync())
            {
                while (await readerT.ReadAsync())
                {
                    model.TratamientosAuditoria.Add(new TratamientoAuditoriaItem
                    {
                        Id = readerT.GetGuid(0),
                        FechaHora = readerT.GetDateTime(1),
                        CrotalCerda = readerT.GetString(2),
                        GalponJaula = readerT.GetString(3),
                        Medicamento = readerT.GetString(4),
                        DosisAplicada = readerT.GetDecimal(5),
                        UnidadMedida = readerT.GetString(6),
                        FrascoInicialMl = readerT.GetDecimal(7),
                        FrascoRestanteMl = readerT.GetDecimal(8),
                        InsumosKitUsados = readerT.GetString(9),
                        ViaAdministracion = readerT.GetString(10),
                        Diagnostico = readerT.GetString(11),
                        VeterinarioResponsable = readerT.GetString(12),
                        Matricula = readerT.GetString(13),
                        CostoTotalUsd = readerT.GetDecimal(14)
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nota al consultar tabla de auditoría clínica en PostgreSQL");
        }

        // Totales calculados
        model.TotalEstimado = model.Presupuestos.Sum(p => p.MontoEstimado);
        model.TotalEjecutado = model.Presupuestos.Sum(p => p.MontoEjecutado);
        model.DesviacionNetaGlobal = model.TotalEstimado > 0 
            ? Math.Round(((model.TotalEjecutado - model.TotalEstimado) / model.TotalEstimado) * 100, 2)
            : 0;

        // 2.8 Consolidación de Gráficos de Barras Financieros
        await CargarGraficosFinancierosAsync(conn, model.BarrasCentroCosto, model.BarrasMensuales, (ingresos, gastos, tieneDatos) =>
        {
            model.TotalIngresosVentasUsd = ingresos;
            model.TotalGastosOperativosUsd = gastos;
            model.TieneDatosTransaccionales = tieneDatos;
        }, loteCodigoFiltro);

        if (!tieneFiltro && model.TotalGastosOperativosUsd > model.TotalEjecutado)
        {
            model.TotalEjecutado = model.TotalGastosOperativosUsd;
            model.DesviacionNetaGlobal = model.TotalEstimado > 0
                ? Math.Round(((model.TotalEjecutado - model.TotalEstimado) / model.TotalEstimado) * 100, 2)
                : 0;
        }

        return model;
    }

    /// <summary>
    /// Consolida datos para los diagramas de barras interactivos:
    /// 1. Flujo Mensual (Ingresos vs Gastos vs Utilidad Neta)
    /// 2. Presupuestado vs Ejecutado por Centro de Costo
    /// </summary>
    public async Task CargarGraficosFinancierosAsync(
        NpgsqlConnection conn,
        List<BarraCentroCostoItem> barrasCC,
        List<BarraMesFlujoItem> barrasMeses,
        Action<decimal, decimal, bool> callbackTotales,
        string? loteCodigoFiltro = null)
    {
        // 1. Centros de Costo estándar con colores visuales de alta gama (alineados con CC-ALIM, CC-NOM, CC-SAN, CC-SERV, CC-MANT, CC-VET)
        var dictCC = new Dictionary<string, BarraCentroCostoItem>(StringComparer.OrdinalIgnoreCase)
        {
            ["CC-ALIM"] = new() { Codigo = "CC-ALIM", Nombre = "Alimento Balanceado", ColorHex = "#D97706" },
            ["CC-NOM"]  = new() { Codigo = "CC-NOM",  Nombre = "Mano de Obra & Labores", ColorHex = "#4F46E5" },
            ["CC-SAN"]  = new() { Codigo = "CC-SAN",  Nombre = "Sanidad & Plan Vacunal", ColorHex = "#0D9488" },
            ["CC-SERV"] = new() { Codigo = "CC-SERV", Nombre = "Servicios & Energía", ColorHex = "#64748B" },
            ["CC-MANT"] = new() { Codigo = "CC-MANT", Nombre = "Mantenimiento Naves", ColorHex = "#EA580C" },
            ["CC-VET"]  = new() { Codigo = "CC-VET",  Nombre = "Asesoría Veterinaria", ColorHex = "#0284C7" }
        };

        // 2. Inicializar los últimos 6 meses en orden cronológico
        var dictMeses = new Dictionary<string, BarraMesFlujoItem>();
        var fechaActual = DateTime.Today;
        for (int i = 5; i >= 0; i--)
        {
            var dt = fechaActual.AddMonths(-i);
            var clave = $"{dt.Year}-{dt.Month:D2}";
            var nombreMes = dt.ToString("MMM yyyy", new System.Globalization.CultureInfo("es-ES"));
            nombreMes = char.ToUpper(nombreMes[0]) + nombreMes.Substring(1);
            dictMeses[clave] = new BarraMesFlujoItem
            {
                MesNombre = nombreMes,
                MesNumero = dt.Month,
                Anio = dt.Year,
                IngresosUsd = 0m,
                GastosUsd = 0m
            };
        }

        decimal totalIngresosGlobal = 0m;
        decimal totalGastosGlobal = 0m;
        bool tieneDatos = false;

        try
        {
            bool conFiltroLote = !string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS";
            string filtroPres = conFiltroLote ? "WHERE lp.codigo_lote = @filtroLote" : "";
            string filtroGast = conFiltroLote ? "WHERE lg.codigo_lote = @filtroLote" : "";

            // Consultar Centros de Costo agregando por separado para evitar producto cartesiano p x g
            string sqlCC = $@"
                WITH p_agg AS (
                    SELECT p.centro_costo_id, COALESCE(SUM(p.monto_estimado_usd), 0) AS presupuestado
                    FROM presupuestos_lote p
                    LEFT JOIN lotes_produccion lp ON p.lote_id = lp.id
                    {filtroPres}
                    GROUP BY p.centro_costo_id
                ),
                g_agg AS (
                    SELECT g.centro_costo_id, COALESCE(SUM(g.monto_usd), 0) AS ejecutado
                    FROM gastos_operativos_transacciones g
                    LEFT JOIN lotes_produccion lg ON g.lote_id = lg.id
                    {filtroGast}
                    GROUP BY g.centro_costo_id
                )
                SELECT cc.codigo, cc.nombre,
                       COALESCE(p_agg.presupuestado, 0) AS presupuestado,
                       COALESCE(g_agg.ejecutado, 0) AS ejecutado
                FROM centros_costo cc
                LEFT JOIN p_agg ON p_agg.centro_costo_id = cc.id
                LEFT JOIN g_agg ON g_agg.centro_costo_id = cc.id
                ORDER BY cc.codigo;";

            await using (var cmdCC = new NpgsqlCommand(sqlCC, conn))
            {
                if (!string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS")
                {
                    cmdCC.Parameters.AddWithValue("filtroLote", loteCodigoFiltro);
                }
                await using var rCC = await cmdCC.ExecuteReaderAsync();
                while (await rCC.ReadAsync())
                {
                    var cod = rCC.GetString(0);
                    var nom = rCC.GetString(1);
                    var pres = rCC.GetDecimal(2);
                    var ejec = rCC.GetDecimal(3);

                    if (dictCC.TryGetValue(cod, out var item))
                    {
                        item.PresupuestadoUsd = pres;
                        item.EjecutadoUsd = ejec;
                        item.DesviacionPct = pres > 0 ? Math.Round(((ejec - pres) / pres) * 100m, 1) : 0m;
                    }
                    else
                    {
                        dictCC[cod] = new BarraCentroCostoItem
                        {
                            Codigo = cod,
                            Nombre = nom,
                            PresupuestadoUsd = pres,
                            EjecutadoUsd = ejec,
                            DesviacionPct = pres > 0 ? Math.Round(((ejec - pres) / pres) * 100m, 1) : 0m,
                            ColorHex = "#566342"
                        };
                    }
                    if (pres > 0 || ejec > 0) tieneDatos = true;
                }
            }

            // Consultar Ventas por mes
            string sqlVentas = @"
                SELECT TO_CHAR(COALESCE(lv.fecha_venta, lv.fecha_liquidacion, CURRENT_DATE), 'YYYY-MM') as mes_clave,
                       COALESCE(SUM(COALESCE(lv.ingreso_neto_usd, lv.monto_bruto_usd, lv.ingreso_bruto_total_usd, 0)), 0) as total_ventas
                FROM liquidaciones_ventas lv
                LEFT JOIN lotes_produccion l ON lv.lote_id = l.id " +
                (!string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS" ? " WHERE l.codigo_lote = @filtroLote " : "") + @"
                GROUP BY mes_clave;";

            await using (var cmdV = new NpgsqlCommand(sqlVentas, conn))
            {
                if (!string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS")
                {
                    cmdV.Parameters.AddWithValue("filtroLote", loteCodigoFiltro);
                }
                await using var rV = await cmdV.ExecuteReaderAsync();
                while (await rV.ReadAsync())
                {
                    var clave = rV.GetString(0);
                    var monto = rV.GetDecimal(1);
                    totalIngresosGlobal += monto;
                    if (dictMeses.TryGetValue(clave, out var itemMes))
                    {
                        itemMes.IngresosUsd += monto;
                    }
                    if (monto > 0) tieneDatos = true;
                }
            }

            // Consultar Gastos por mes
            string sqlGastos = @"
                SELECT TO_CHAR(gt.fecha_contable, 'YYYY-MM') as mes_clave,
                       COALESCE(SUM(gt.monto_usd), 0) as total_gastos
                FROM gastos_operativos_transacciones gt
                LEFT JOIN lotes_produccion l ON gt.lote_id = l.id " +
                (!string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS" ? " WHERE l.codigo_lote = @filtroLote " : "") + @"
                GROUP BY mes_clave;";

            await using (var cmdG = new NpgsqlCommand(sqlGastos, conn))
            {
                if (!string.IsNullOrEmpty(loteCodigoFiltro) && loteCodigoFiltro != "TODOS")
                {
                    cmdG.Parameters.AddWithValue("filtroLote", loteCodigoFiltro);
                }
                await using var rG = await cmdG.ExecuteReaderAsync();
                while (await rG.ReadAsync())
                {
                    var clave = rG.GetString(0);
                    var monto = rG.GetDecimal(1);
                    totalGastosGlobal += monto;
                    if (dictMeses.TryGetValue(clave, out var itemMes))
                    {
                        itemMes.GastosUsd += monto;
                    }
                    if (monto > 0) tieneDatos = true;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nota al consolidar diagramas de barras financieros desde PostgreSQL");
        }

        barrasCC.AddRange(dictCC.Values);
        barrasMeses.AddRange(dictMeses.Values);
        callbackTotales(totalIngresosGlobal, totalGastosGlobal, tieneDatos);
    }

    // CRUD: Crear o Presupuestar Rubro en Lote
    public async Task<bool> CrearPresupuestoRubroAsync(Guid loteId, Guid centroCostoId, string rubroNombre, decimal montoEstimado)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Insertar o actualizar presupuesto_lote (uq_lote_centro_costo)
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
            VALUES (@lote, @cc, @nombre, @monto, 0, 0, 'optimo')
            ON CONFLICT (lote_id, centro_costo_id) DO UPDATE 
            SET rubro_nombre = EXCLUDED.rubro_nombre,
                monto_estimado_usd = EXCLUDED.monto_estimado_usd,
                porcentaje_desviacion = CASE WHEN EXCLUDED.monto_estimado_usd > 0 THEN ROUND(((presupuestos_lote.monto_ejecutado_usd - EXCLUDED.monto_estimado_usd) / EXCLUDED.monto_estimado_usd) * 100, 2) ELSE 0 END,
                updated_at = NOW();", conn))
        {
            cmd.Parameters.AddWithValue("lote", loteId);
            cmd.Parameters.AddWithValue("cc", centroCostoId);
            cmd.Parameters.AddWithValue("nombre", rubroNombre);
            cmd.Parameters.AddWithValue("monto", montoEstimado);
            await cmd.ExecuteNonQueryAsync();
        }

        // 2. Actualizar presupuesto total asignado en lotes_produccion
        await using (var cmd = new NpgsqlCommand(@"
            UPDATE lotes_produccion 
            SET presupuesto_asignado_usd = (SELECT COALESCE(SUM(monto_estimado_usd), 0) FROM presupuestos_lote WHERE lote_id = @lote)
            WHERE id = @lote;", conn))
        {
            cmd.Parameters.AddWithValue("lote", loteId);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // CRUD: Actualizar Rubro Presupuestario
    public async Task<bool> ActualizarPresupuestoRubroAsync(Guid id, string rubroNombre, decimal montoEstimado)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid loteId;
        await using (var cmd = new NpgsqlCommand(@"
            UPDATE presupuestos_lote 
            SET rubro_nombre = @nombre,
                monto_estimado_usd = @monto,
                porcentaje_desviacion = CASE WHEN @monto > 0 THEN ROUND(((monto_ejecutado_usd - @monto) / @monto) * 100, 2) ELSE 0 END,
                updated_at = NOW()
            WHERE id = @id
            RETURNING lote_id;", conn))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("nombre", rubroNombre);
            cmd.Parameters.AddWithValue("monto", montoEstimado);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return false;
            loteId = (Guid)res;
        }

        // Recalcular lote
        await using (var cmd = new NpgsqlCommand(@"
            UPDATE lotes_produccion 
            SET presupuesto_asignado_usd = (SELECT COALESCE(SUM(monto_estimado_usd), 0) FROM presupuestos_lote WHERE lote_id = @lote)
            WHERE id = @lote;", conn))
        {
            cmd.Parameters.AddWithValue("lote", loteId);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // CRUD: Eliminar Rubro Presupuestario
    public async Task<bool> EliminarPresupuestoRubroAsync(Guid id)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid loteId;
        await using (var cmd = new NpgsqlCommand("DELETE FROM presupuestos_lote WHERE id = @id RETURNING lote_id;", conn))
        {
            cmd.Parameters.AddWithValue("id", id);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return false;
            loteId = (Guid)res;
        }

        await using (var cmd = new NpgsqlCommand(@"
            UPDATE lotes_produccion 
            SET presupuesto_asignado_usd = (SELECT COALESCE(SUM(monto_estimado_usd), 0) FROM presupuestos_lote WHERE lote_id = @lote)
            WHERE id = @lote;", conn))
        {
            cmd.Parameters.AddWithValue("lote", loteId);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // CRUD: Registrar Gasto Operativo Real (Fijos/Estáticos o Variables/No Planificados, con Lote opcional)
    public async Task<bool> RegistrarGastoOperativoAsync(
        Guid? loteId,
        Guid centroCostoId,
        string tipoMovimiento,
        decimal monto,
        string concepto,
        string proveedor,
        DateTime fecha,
        string naturalezaGasto = "variable",
        string categoriaContable = "Operativo General",
        bool esPlanificado = true,
        string? numeroFactura = null,
        Guid? plantillaFijaId = null)
        => (await RegistrarGastoOperativoConIdAsync(
            loteId, centroCostoId, tipoMovimiento, monto, concepto, proveedor, fecha,
            naturalezaGasto, categoriaContable, esPlanificado, numeroFactura, plantillaFijaId)).HasValue;

    public async Task<Guid?> RegistrarGastoOperativoConIdAsync(
        Guid? loteId,
        Guid centroCostoId,
        string tipoMovimiento,
        decimal monto,
        string concepto,
        string proveedor,
        DateTime fecha,
        string naturalezaGasto = "variable",
        string categoriaContable = "Operativo General",
        bool esPlanificado = true,
        string? numeroFactura = null,
        Guid? plantillaFijaId = null)
    {
        await EnsureBaseEntitiesAsync();
        await EnsureBaseEntitiesAsync();
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var loteEfectivo = loteId.HasValue && loteId.Value != Guid.Empty ? loteId : null;
        var natClean = string.Equals(naturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase) ? "fijo" : "variable";
        var catClean = string.IsNullOrWhiteSpace(categoriaContable)
            ? (natClean == "fijo" ? "Gasto Fijo / Estático" : "Gasto Variable / Compra")
            : categoriaContable.Trim();
        var conceptoClean = string.IsNullOrWhiteSpace(concepto) ? catClean : concepto.Trim();

        // 1. Obtener granja_id (del lote si hay, o de la granja principal)
        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        if (loteEfectivo.HasValue)
        {
            await using var cmd = new NpgsqlCommand("SELECT granja_id FROM lotes_produccion WHERE id = @id;", conn);
            cmd.Parameters.AddWithValue("id", loteEfectivo.Value);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return null;
            granjaId = (Guid)res;
        }
        else
        {
            await using var cmdG = new NpgsqlCommand("SELECT id FROM granjas ORDER BY id LIMIT 1;", conn);
            var resG = await cmdG.ExecuteScalarAsync();
            if (resG is Guid gId) granjaId = gId;
        }

        // 2. Insertar en gastos_operativos_transacciones
        Guid? createdId = null;
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO gastos_operativos_transacciones (
                granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable,
                monto_usd, monto_total_usd, concepto_detalle, concepto,
                proveedor_factura, proveedor_beneficiario, numero_factura_soporte,
                naturaleza_gasto, categoria_contable, es_planificado, plantilla_fija_id,
                registrado_por_id
            ) VALUES (
                @granja, @lote, @cc, @tipo, @fecha,
                @monto, @monto, @concepto, @conceptoShort,
                @prov, @prov, @factura,
                @nat, @cat, @planif, @plantId,
                @uid
            )
            RETURNING id;", conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("lote", loteEfectivo.HasValue ? (object)loteEfectivo.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("cc", centroCostoId);
            cmd.Parameters.AddWithValue("tipo", string.IsNullOrWhiteSpace(tipoMovimiento) ? "egreso_operativo" : tipoMovimiento.Trim());
            cmd.Parameters.AddWithValue("fecha", fecha.Date);
            cmd.Parameters.AddWithValue("monto", Math.Round(monto, 2));
            cmd.Parameters.AddWithValue("concepto", conceptoClean);
            cmd.Parameters.AddWithValue("conceptoShort", conceptoClean.Length > 140 ? conceptoClean[..140] : conceptoClean);
            cmd.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(proveedor) ? "Granja Principal" : proveedor.Trim());
            cmd.Parameters.AddWithValue("factura", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
            cmd.Parameters.AddWithValue("nat", natClean);
            cmd.Parameters.AddWithValue("cat", catClean);
            cmd.Parameters.AddWithValue("planif", esPlanificado);
            cmd.Parameters.AddWithValue("plantId", plantillaFijaId.HasValue && plantillaFijaId != Guid.Empty ? (object)plantillaFijaId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            var idObj = await cmd.ExecuteScalarAsync();
            if (idObj is Guid gNew) createdId = gNew;
        }

        if (loteEfectivo.HasValue)
        {
            // 3. Upsert en presupuestos_lote cuando aplica a un lote
            await using (var cmd = new NpgsqlCommand(@"
                INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
                VALUES (
                    @lote, @cc, 
                    (SELECT nombre FROM centros_costo WHERE id = @cc LIMIT 1), 
                    @monto, @monto, 0, 'optimo'
                )
                ON CONFLICT (lote_id, centro_costo_id) DO UPDATE 
                SET monto_ejecutado_usd = presupuestos_lote.monto_ejecutado_usd + @monto,
                    porcentaje_desviacion = CASE WHEN presupuestos_lote.monto_estimado_usd > 0 
                        THEN ROUND(((presupuestos_lote.monto_ejecutado_usd + @monto - presupuestos_lote.monto_estimado_usd) / presupuestos_lote.monto_estimado_usd) * 100, 2)
                        ELSE 0 END,
                    updated_at = NOW();", conn))
            {
                cmd.Parameters.AddWithValue("lote", loteEfectivo.Value);
                cmd.Parameters.AddWithValue("cc", centroCostoId);
                cmd.Parameters.AddWithValue("monto", Math.Round(monto, 2));
                await cmd.ExecuteNonQueryAsync();
            }

            // 4. Actualizar costo_acumulado_usd en lotes_produccion
            await using (var cmd = new NpgsqlCommand(@"
                UPDATE lotes_produccion 
                SET costo_acumulado_usd = COALESCE(costo_acumulado_usd, 0) + @monto
                WHERE id = @lote;", conn))
            {
                cmd.Parameters.AddWithValue("monto", Math.Round(monto, 2));
                cmd.Parameters.AddWithValue("lote", loteEfectivo.Value);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        tx.Complete();
        InvalidarCachesOperativos();
        return createdId;
    }

    // CRUD: Eliminar o Anular Gasto Operativo (Respeta corte diario: días anteriores solo Administrador)
    public async Task<bool> EliminarGastoOperativoAsync(Guid transaccionId)
        => (await EliminarGastoOperativoConResultadoAsync(transaccionId)).Ok;

    public async Task<(bool Ok, string Message)> EliminarGastoOperativoConResultadoAsync(Guid transaccionId, bool? esAdminOverride = null)
    {
        if (transaccionId == Guid.Empty)
            return (false, "Identificador de transacción inválido.");

        await EnsureBaseEntitiesAsync();
        bool esAdmin = esAdminOverride ?? IsCurrentUserAdmin;
        string? periodoCuotaRevertida = null;
        DateTime fechaContable;

        using (var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();

            Guid? loteId;
            Guid centroCostoId;
            decimal monto;

            await using (var cmd = new NpgsqlCommand(@"
                SELECT lote_id, centro_costo_id, monto_usd, fecha_contable 
                FROM gastos_operativos_transacciones 
                WHERE id = @id;", conn))
            {
                cmd.Parameters.AddWithValue("id", transaccionId);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) return (false, "No se encontró el gasto o costo especificado.");
                loteId = reader.IsDBNull(0) ? null : reader.GetGuid(0);
                centroCostoId = reader.GetGuid(1);
                monto = reader.GetDecimal(2);
                fechaContable = reader.GetDateTime(3);
            }

            bool esHistorico = fechaContable.Date < DateTime.Today;
            if (esHistorico && !esAdmin)
            {
                return (false, "No se pueden eliminar costos de días anteriores al día de hoy. Solo un Administrador puede anular registros históricos.");
            }

            // Si la transacción provenía de una cuota fija pagada, revertir la cuota a pendiente antes de borrar
            await using (var cmdRevCuota = new NpgsqlCommand(@"
                UPDATE gastos_fijos_cuotas_mensuales
                SET estado = 'pendiente',
                    fecha_pago_real = NULL,
                    monto_pagado_usd = 0,
                    monto_pagado_orig = 0,
                    numero_factura = NULL,
                    observaciones_pago = NULL,
                    transaccion_id = NULL
                WHERE transaccion_id = @id
                RETURNING periodo_mes;", conn))
            {
                cmdRevCuota.Parameters.AddWithValue("id", transaccionId);
                var rPer = await cmdRevCuota.ExecuteScalarAsync();
                if (rPer is string perStr && !string.IsNullOrWhiteSpace(perStr))
                    periodoCuotaRevertida = perStr;
            }

            // Evidencia del registro anulado (el DELETE es físico; el detalle queda en audit_log)
            await using (var cmd = new NpgsqlCommand(@"
                INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
                VALUES (@uid, @acc, 'gastos_operativos_transacciones', @detalle);", conn))
            {
                cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmd.Parameters.AddWithValue("acc", esHistorico ? "GASTO_HISTORICO_ANULADO_ADMIN" : "GASTO_ANULADO");
                cmd.Parameters.AddWithValue("detalle", $"id={transaccionId}; fecha={fechaContable:yyyy-MM-dd}; lote={loteId?.ToString() ?? "general"}; centro_costo={centroCostoId}; monto_usd={monto}");
                await cmd.ExecuteNonQueryAsync();
            }

            // Eliminar transacción
            await using (var cmd = new NpgsqlCommand("DELETE FROM gastos_operativos_transacciones WHERE id = @id;", conn))
            {
                cmd.Parameters.AddWithValue("id", transaccionId);
                await cmd.ExecuteNonQueryAsync();
            }

            if (loteId.HasValue)
            {
                // Descontar de presupuestos_lote
                await using (var cmd = new NpgsqlCommand(@"
                    UPDATE presupuestos_lote 
                    SET monto_ejecutado_usd = GREATEST(0, monto_ejecutado_usd - @monto),
                        porcentaje_desviacion = CASE WHEN monto_estimado_usd > 0 
                            THEN ROUND(((GREATEST(0, monto_ejecutado_usd - @monto) - monto_estimado_usd) / monto_estimado_usd) * 100, 2)
                            ELSE 0 END,
                        updated_at = NOW()
                    WHERE lote_id = @lote AND centro_costo_id = @cc;", conn))
                {
                    cmd.Parameters.AddWithValue("monto", monto);
                    cmd.Parameters.AddWithValue("lote", loteId.Value);
                    cmd.Parameters.AddWithValue("cc", centroCostoId);
                    await cmd.ExecuteNonQueryAsync();
                }

                // Descontar de lotes_produccion
                await using (var cmd = new NpgsqlCommand(@"
                    UPDATE lotes_produccion 
                    SET costo_acumulado_usd = GREATEST(0, costo_acumulado_usd - @monto)
                    WHERE id = @lote;", conn))
                {
                    cmd.Parameters.AddWithValue("monto", monto);
                    cmd.Parameters.AddWithValue("lote", loteId.Value);
                    await cmd.ExecuteNonQueryAsync();
                }
            }

            tx.Complete();
        }

        if (!string.IsNullOrWhiteSpace(periodoCuotaRevertida))
        {
            await using var connAg = CreateConnection();
            await connAg.OpenAsync();
            await SincronizarCuotasFijasEnAgendaMesAsync(connAg, periodoCuotaRevertida, asegurarPresupuestoSiVacio: false);
        }

        InvalidarCachesOperativos();
        return (true, fechaContable.Date < DateTime.Today
            ? "Costo histórico anulado por Administrador y registrado en auditoría."
            : "Gasto operativo anulado y revertido correctamente del presupuesto y lote.");
    }

    // CRUD: Actualizar Labor / Gasto Operativo existente (Respeta corte diario: días anteriores solo Administrador)
    public async Task<(bool Ok, string Message)> ActualizarGastoOperativoAsync(
        Guid transaccionId,
        Guid? loteId,
        Guid centroCostoId,
        DateTime fecha,
        decimal monto,
        string moneda,
        string concepto,
        string? proveedor,
        string naturalezaGasto,
        string categoriaContable,
        bool esPlanificado,
        string? numeroFactura,
        string? tipoMovimiento = null,
        bool? esAdminOverride = null)
    {
        if (transaccionId == Guid.Empty || centroCostoId == Guid.Empty || string.IsNullOrWhiteSpace(concepto) || monto < 0)
            return (false, "Datos inválidos para actualizar el movimiento o labor.");

        await EnsureBaseEntitiesAsync();
        bool esAdmin = esAdminOverride ?? IsCurrentUserAdmin;

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            Guid? oldLoteId;
            Guid oldCcId;
            decimal oldMontoUsd;
            DateTime oldFecha;
            await using (var cmdGet = new NpgsqlCommand(@"
                SELECT lote_id, centro_costo_id, monto_usd, fecha_contable
                FROM gastos_operativos_transacciones
                WHERE id = @id FOR UPDATE;", conn, tx))
            {
                cmdGet.Parameters.AddWithValue("id", transaccionId);
                await using var r = await cmdGet.ExecuteReaderAsync();
                if (!await r.ReadAsync())
                    return (false, "No se encontró el movimiento o labor especificado.");
                oldLoteId = r.IsDBNull(0) ? null : r.GetGuid(0);
                oldCcId = r.GetGuid(1);
                oldMontoUsd = r.GetDecimal(2);
                oldFecha = r.GetDateTime(3);
            }

            if (oldFecha.Date < DateTime.Today && !esAdmin)
            {
                await tx.RollbackAsync();
                return (false, "No se pueden editar costos de días anteriores al día de hoy. Solo un Administrador puede modificar registros históricos.");
            }
            if (fecha.Date < DateTime.Today && !esAdmin)
            {
                await tx.RollbackAsync();
                return (false, "Solo un Administrador puede asignar una fecha anterior al día de hoy.");
            }

            const decimal tc = 36.80m;
            decimal newMontoUsd = string.Equals(moneda, "NIO", StringComparison.OrdinalIgnoreCase)
                ? Math.Round(monto / tc, 2)
                : Math.Round(monto, 2);

            var newLoteId = loteId.HasValue && loteId.Value != Guid.Empty ? loteId : null;
            var natClean = string.Equals(naturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase) ? "fijo" : "variable";
            var catClean = string.IsNullOrWhiteSpace(categoriaContable) ? "Operativo General" : categoriaContable.Trim();
            var concClean = concepto.Trim();
            var provClean = string.IsNullOrWhiteSpace(proveedor) ? "Granja Principal" : proveedor.Trim();
            var tipoClean = string.IsNullOrWhiteSpace(tipoMovimiento) ? "" : tipoMovimiento.Trim();

            await using (var cmdUpd = new NpgsqlCommand(@"
                UPDATE gastos_operativos_transacciones
                SET lote_id = @lote,
                    centro_costo_id = @cc,
                    fecha_contable = @fecha,
                    monto_usd = @monto,
                    monto_total_usd = @monto,
                    concepto_detalle = @conc,
                    concepto = @concShort,
                    proveedor_factura = @prov,
                    proveedor_beneficiario = @prov,
                    numero_factura_soporte = @fact,
                    naturaleza_gasto = @nat,
                    categoria_contable = @cat,
                    es_planificado = @planif,
                    tipo_movimiento = COALESCE(NULLIF(@tipoMov, ''), tipo_movimiento)
                WHERE id = @id;", conn, tx))
            {
                cmdUpd.Parameters.AddWithValue("id", transaccionId);
                cmdUpd.Parameters.AddWithValue("lote", newLoteId.HasValue ? (object)newLoteId.Value : DBNull.Value);
                cmdUpd.Parameters.AddWithValue("cc", centroCostoId);
                cmdUpd.Parameters.AddWithValue("fecha", fecha.Date);
                cmdUpd.Parameters.AddWithValue("monto", newMontoUsd);
                cmdUpd.Parameters.AddWithValue("conc", concClean);
                cmdUpd.Parameters.AddWithValue("concShort", concClean.Length > 140 ? concClean[..140] : concClean);
                cmdUpd.Parameters.AddWithValue("prov", provClean);
                cmdUpd.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
                cmdUpd.Parameters.AddWithValue("nat", natClean);
                cmdUpd.Parameters.AddWithValue("cat", catClean);
                cmdUpd.Parameters.AddWithValue("planif", natClean == "fijo" || esPlanificado);
                cmdUpd.Parameters.AddWithValue("tipoMov", tipoClean);
                await cmdUpd.ExecuteNonQueryAsync();
            }

            // Si está vinculado a una cuota fija mensual pagada, mantener sincronizados fecha, monto real y factura
            await using (var cmdSyncCuota = new NpgsqlCommand(@"
                UPDATE gastos_fijos_cuotas_mensuales
                SET fecha_pago_real = @fecha,
                    monto_pagado_usd = @monto,
                    monto_pagado_orig = CASE WHEN moneda_original = 'USD' THEN @monto ELSE ROUND(@monto * 36.80, 2) END,
                    numero_factura = @fact
                WHERE transaccion_id = @id;", conn, tx))
            {
                cmdSyncCuota.Parameters.AddWithValue("id", transaccionId);
                cmdSyncCuota.Parameters.AddWithValue("fecha", fecha.Date);
                cmdSyncCuota.Parameters.AddWithValue("monto", newMontoUsd);
                cmdSyncCuota.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(numeroFactura) ? (object)DBNull.Value : numeroFactura.Trim());
                await cmdSyncCuota.ExecuteNonQueryAsync();
            }

            if (oldLoteId.HasValue && oldMontoUsd > 0)
            {
                await using (var cmdRevP = new NpgsqlCommand(@"
                    UPDATE presupuestos_lote
                    SET monto_ejecutado_usd = GREATEST(0, monto_ejecutado_usd - @m),
                        porcentaje_desviacion = CASE WHEN monto_estimado_usd > 0
                            THEN ROUND(((GREATEST(0, monto_ejecutado_usd - @m) - monto_estimado_usd) / monto_estimado_usd) * 100, 2)
                            ELSE 0 END,
                        updated_at = NOW()
                    WHERE lote_id = @lote AND centro_costo_id = @cc;", conn, tx))
                {
                    cmdRevP.Parameters.AddWithValue("m", oldMontoUsd);
                    cmdRevP.Parameters.AddWithValue("lote", oldLoteId.Value);
                    cmdRevP.Parameters.AddWithValue("cc", oldCcId);
                    await cmdRevP.ExecuteNonQueryAsync();
                }

                await using (var cmdRevL = new NpgsqlCommand(@"
                    UPDATE lotes_produccion
                    SET costo_acumulado_usd = GREATEST(0, COALESCE(costo_acumulado_usd, 0) - @m),
                        updated_at = NOW()
                    WHERE id = @lote;", conn, tx))
                {
                    cmdRevL.Parameters.AddWithValue("m", oldMontoUsd);
                    cmdRevL.Parameters.AddWithValue("lote", oldLoteId.Value);
                    await cmdRevL.ExecuteNonQueryAsync();
                }
            }

            if (newLoteId.HasValue && newMontoUsd > 0)
            {
                await using (var cmdAddP = new NpgsqlCommand(@"
                    INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
                    VALUES (@lote, @cc, (SELECT nombre FROM centros_costo WHERE id = @cc LIMIT 1), @m, @m, 0, 'optimo')
                    ON CONFLICT (lote_id, centro_costo_id) DO UPDATE
                    SET monto_ejecutado_usd = presupuestos_lote.monto_ejecutado_usd + @m,
                        porcentaje_desviacion = CASE WHEN presupuestos_lote.monto_estimado_usd > 0
                            THEN ROUND(((presupuestos_lote.monto_ejecutado_usd + @m - presupuestos_lote.monto_estimado_usd) / presupuestos_lote.monto_estimado_usd) * 100, 2)
                            ELSE 0 END,
                        updated_at = NOW();", conn, tx))
                {
                    cmdAddP.Parameters.AddWithValue("lote", newLoteId.Value);
                    cmdAddP.Parameters.AddWithValue("cc", centroCostoId);
                    cmdAddP.Parameters.AddWithValue("m", newMontoUsd);
                    await cmdAddP.ExecuteNonQueryAsync();
                }

                await using (var cmdAddL = new NpgsqlCommand(@"
                    UPDATE lotes_produccion
                    SET costo_acumulado_usd = COALESCE(costo_acumulado_usd, 0) + @m,
                        updated_at = NOW()
                    WHERE id = @lote;", conn, tx))
                {
                    cmdAddL.Parameters.AddWithValue("m", newMontoUsd);
                    cmdAddL.Parameters.AddWithValue("lote", newLoteId.Value);
                    await cmdAddL.ExecuteNonQueryAsync();
                }
            }

            bool toqueHistorico = oldFecha.Date < DateTime.Today || fecha.Date < DateTime.Today;
            await using (var cmdAud = new NpgsqlCommand(@"
                INSERT INTO audit_log (usuario_id, accion, entidad, detalle)
                VALUES (@uid, @acc, 'gastos_operativos_transacciones', @det);", conn, tx))
            {
                cmdAud.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmdAud.Parameters.AddWithValue("acc", toqueHistorico ? "GASTO_HISTORICO_EDITADO_ADMIN" : "GASTO_EDITADO");
                cmdAud.Parameters.AddWithValue("det", $"id={transaccionId}; old_fecha={oldFecha:yyyy-MM-dd}; new_fecha={fecha:yyyy-MM-dd}; old_usd={oldMontoUsd}; new_usd={newMontoUsd}; concepto={concClean}");
                await cmdAud.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            return (true, toqueHistorico
                ? "Registro histórico actualizado por Administrador y guardado en auditoría."
                : "Registro contable / labor actualizado correctamente.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error actualizando gasto operativo {Id}", transaccionId);
            return (false, "No se pudo actualizar el registro en base de datos.");
        }
    }

    // =========================================================================
    // 3. PLANIFICACIÓN Y APERTURA DE LOTES
    // =========================================================================
    public async Task<LotesPageViewModel> GetLotesPlanningDataAsync(string? rolRaw = null)
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(rolRaw);
        var model = new LotesPageViewModel();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 3.1 Naves disponibles
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo, nombre, capacidad_cabezas, temperatura_ambiente_celsius, humedad_relativa_pct FROM galpones_naves WHERE activo = true ORDER BY codigo;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.Galpones.Add(new GalponItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2),
                    Capacidad = reader.GetInt32(3),
                    Temperatura = reader.GetDecimal(4),
                    Humedad = reader.GetDecimal(5)
                });
            }
        }

        // 3.2 Líneas genéticas
        await using (var cmd = new NpgsqlCommand("SELECT id, nombre, casa_genetica FROM lineas_geneticas ORDER BY nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.LineasGeneticas.Add(new LineaGeneticaItem
                {
                    Id = reader.GetGuid(0),
                    Nombre = reader.GetString(1),
                    Casa = reader.GetString(2)
                });
            }
        }

        // 3.3 Silos
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(SUM(nivel_actual_kg), 0) / 1000.0 FROM silos_depositos;", conn))
        {
            var res = await cmd.ExecuteScalarAsync();
            model.ToneladasAlimentoSilo = res != null ? Convert.ToDecimal(res) : 42.5m;
        }

        // 3.4 Lotes coexistentes y disponibles para el simulador de fecha tope (activos + historial reciente)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT l.id, l.codigo_lote, l.etapa_zootecnica, COALESCE(l.fase_actual, ''),
                   l.cantidad_actual_cabezas, COALESCE(l.peso_promedio_actual_kg, 43.1),
                   COALESCE(g.nombre, ''), (CURRENT_DATE - l.fecha_inicio) AS dias,
                   l.fecha_inicio, l.fecha_cierre_estimada,
                   l.galpon_id, l.linea_genetica_id, COALESCE(l.procedencia_camada, ''), l.estado,
                   COALESCE(l.fin_productivo, 'engorde')
            FROM lotes_produccion l
            LEFT JOIN galpones_naves g ON l.galpon_id = g.id
            WHERE l.estado IN ('activo', 'cerrado', 'vendido')
            ORDER BY (l.estado = 'activo') DESC, l.fecha_inicio DESC, l.codigo_lote ASC;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var id = reader.GetGuid(0);
                var codigo = reader.GetString(1);
                var etapa = reader.GetString(2);
                var faseActual = reader.GetString(3);
                var cabezas = reader.GetInt32(4);
                var pesoKg = reader.GetDecimal(5);
                var galpon = reader.GetString(6);
                var dias = reader.GetInt32(7);
                var fechaIni = reader.GetDateTime(8);
                DateTime? fechaCierre = reader.IsDBNull(9) ? null : reader.GetDateTime(9);
                Guid? galponIdVal = reader.IsDBNull(10) ? null : reader.GetGuid(10);
                Guid? lineaIdVal = reader.IsDBNull(11) ? null : reader.GetGuid(11);
                var procedencia = reader.GetString(12);
                var estado = reader.GetString(13);
                var finProductivo = reader.GetString(14);

                var item = new LoteCoexistenteItem
                {
                    Id = id,
                    GalponId = galponIdVal,
                    LineaGeneticaId = lineaIdVal,
                    Codigo = codigo,
                    Etapa = etapa,
                    FaseActual = faseActual,
                    Cabezas = cabezas,
                    PesoPromedioKg = pesoKg,
                    Galpon = galpon,
                    DiasCiclo = dias,
                    FechaInicio = fechaIni,
                    FechaCierreEstimada = fechaCierre,
                    Procedencia = procedencia,
                    Estado = estado,
                    FinProductivo = finProductivo
                };

                if (string.Equals(estado, "activo", StringComparison.OrdinalIgnoreCase))
                {
                    model.LotesCoexistentes.Add(item);
                    model.LotesDisponibles.Add(new LoteSelectorItem
                    {
                        Id = id,
                        Codigo = codigo,
                        Etapa = etapa,
                        Cabezas = cabezas,
                        PesoPromedioKg = pesoKg,
                        Galpon = galpon,
                        FechaInicio = fechaIni,
                        FechaCierreEstimada = fechaCierre
                    });
                }
                else
                {
                    model.LotesCerrados.Add(item);
                }
            }
        }

        // Si no existen lotes activos en BD, suministrar lote canónico de engorde
        if (model.LotesDisponibles.Count == 0)
        {
            model.LotesDisponibles.Add(new LoteSelectorItem
            {
                Id = Guid.NewGuid(),
                Codigo = "LOT-ENG-2026-01",
                Etapa = "engorde_intensivo",
                Cabezas = 150,
                PesoPromedioKg = 43.1m, // ~95 lbs
                Galpon = "Galpón 2 (Engorde)",
                FechaInicio = DateTime.Today.AddDays(-30),
                FechaCierreEstimada = DateTime.Today.AddDays(60)
            });
        }

        var loteDefecto = model.LotesDisponibles.FirstOrDefault(l => l.Etapa.Contains("engorde", StringComparison.OrdinalIgnoreCase))
                          ?? model.LotesDisponibles.First();

        model.ProyeccionDefecto = await CalcularProyeccionLoteFechaTopeAsync(
            loteId: loteDefecto.Id,
            cabezas: loteDefecto.Cabezas,
            pesoActualLbs: loteDefecto.PesoPromedioLbs,
            fechaTope: loteDefecto.FechaCierreEstimada ?? DateTime.Today.AddDays(60)
        );
        if (rol != AppRoles.Administrador)
            model.ProyeccionDefecto?.LimpiarDatosFinancieros();

        model.GalponesTecnicos = await GetGalponesConJaulasAsync();

        return model;
    }

    public async Task<ProyeccionLoteFechaTopeResult> CalcularProyeccionLoteFechaTopeAsync(
        Guid? loteId = null,
        int? cabezas = null,
        decimal? pesoActualLbs = null,
        DateTime? fechaTope = null,
        decimal? gmdLbs = null,
        decimal? consumoDiarioLbs = null,
        decimal? precioAlimentoQuintalNio = null,
        decimal? precioVentaLibraPieNio = null,
        decimal? costoManoObraPorCerdoNio = null,
        decimal? costoSanitarioPorCerdoNio = null,
        decimal? costosIndirectosPorCerdoNio = null,
        decimal? tipoCambioNioUsd = null)
    {
        string codigoLote = "LOT-ENGORDE-SIM";
        string etapa = "engorde_intensivo";
        DateTime fechaInicio = DateTime.Today.AddDays(-30);
        DateTime targetDate = fechaTope ?? DateTime.Today.AddDays(60);
        int finalCabezas = cabezas ?? 150;
        decimal finalPesoLbs = pesoActualLbs ?? 95.0m;

        if (loteId.HasValue && loteId.Value != Guid.Empty)
        {
            try
            {
                await using var conn = CreateConnection();
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    "SELECT codigo_lote, etapa_zootecnica, cantidad_actual_cabezas, peso_promedio_actual_kg, fecha_inicio, fecha_cierre_estimada FROM lotes_produccion WHERE id = @id LIMIT 1;", conn);
                cmd.Parameters.AddWithValue("id", loteId.Value);
                await using var reader = await cmd.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    codigoLote = reader.GetString(0);
                    etapa = reader.GetString(1);
                    if (!cabezas.HasValue) finalCabezas = reader.GetInt32(2);
                    if (!pesoActualLbs.HasValue)
                    {
                        var kg = reader.IsDBNull(3) ? 43.1m : reader.GetDecimal(3);
                        finalPesoLbs = Math.Round(kg * 2.20462m, 1);
                    }
                    fechaInicio = reader.GetDateTime(4);
                    if (!fechaTope.HasValue && !reader.IsDBNull(5))
                    {
                        targetDate = reader.GetDateTime(5);
                    }
                }
            }
            catch { /* Continuar con fallback */ }
        }

        int diasRestantes = Math.Max(1, (int)(targetDate.Date - DateTime.Today).TotalDays);

        var result = new ProyeccionLoteFechaTopeResult
        {
            LoteId = loteId,
            CodigoLote = codigoLote,
            Etapa = etapa,
            Cabezas = Math.Max(1, finalCabezas),
            FechaInicio = fechaInicio,
            FechaTope = targetDate,
            DiasRestantes = diasRestantes,
            PesoActualLbs = Math.Max(5.0m, finalPesoLbs),
            GmdLbsDia = gmdLbs ?? 1.80m,
            ConsumoDiarioCerdoLbs = consumoDiarioLbs ?? 5.80m,
            PrecioAlimentoQuintalNio = precioAlimentoQuintalNio ?? 1400.00m,
            PrecioVentaLibraPieNio = precioVentaLibraPieNio ?? 45.00m,
            CostoManoObraPorCerdoNio = costoManoObraPorCerdoNio ?? 180.00m,
            CostoSanitarioPorCerdoNio = costoSanitarioPorCerdoNio ?? 120.00m,
            CostosIndirectosPorCerdoNio = costosIndirectosPorCerdoNio ?? 80.00m,
            TipoCambioNioUsd = tipoCambioNioUsd ?? 36.80m
        };

        return result;
    }

    private static (string EtapaLabel, string FaseSlug) NormalizeEtapaLote(string? raw)
    {
        var norm = (raw ?? "").Trim().ToLowerInvariant();
        return norm switch
        {
            "maternidad" or "maternidad / lactancia" => ("Maternidad", "maternidad"),
            "reproduccion" or "reproducción" or "maternidad / reproducción" => ("Reproducción", "reproduccion"),
            "precebo" or "precebo / destete" => ("Precebo", "precebo"),
            "crecimiento" or "crecimiento / levante" => ("Crecimiento", "crecimiento"),
            "engorde" or "engorde_intensivo" or "engorde intensivo" => ("Engorde Intensivo", "engorde_intensivo"),
            _ => (string.IsNullOrWhiteSpace(raw) ? "Engorde Intensivo" : raw.Trim(), norm.Replace(' ', '_'))
        };
    }

    public static string NormalizeFinProductivo(string? raw, string? etapaFallback = null)
    {
        var norm = (raw ?? "").Trim().ToLowerInvariant();
        if (norm is "reproduccion" or "reproducción" or "reproductores" or "reproductora" or "reemplazo" or "pie_de_cria")
            return "reproduccion";
        if (norm is "mixto" or "seleccion_posterior")
            return "mixto";
        if (norm is "engorde" or "carne" or "ceba" or "venta")
            return "engorde";
        if (!string.IsNullOrWhiteSpace(etapaFallback) &&
            (etapaFallback.Contains("reprod", StringComparison.OrdinalIgnoreCase) || etapaFallback.Contains("matern", StringComparison.OrdinalIgnoreCase)))
            return "reproduccion";
        return "engorde";
    }

    public async Task<string> CrearLoteProduccionAsync(
        string etapa,
        Guid galponId,
        int cantidad,
        decimal pesoEntrada,
        DateTime fechaIngreso,
        Guid lineaGeneticaId,
        string procedencia,
        string? codigoLotePersonalizado = null,
        string finProductivo = "engorde")
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId;
        await using (var cmd = new NpgsqlCommand("SELECT granja_id FROM galpones_naves WHERE id = @id;", conn))
        {
            cmd.Parameters.AddWithValue("id", galponId);
            var res = await cmd.ExecuteScalarAsync();
            granjaId = res != null ? (Guid)res : Guid.Parse("a0000000-0000-0000-0000-000000000001");
        }

        var (etapaLabel, faseSlug) = NormalizeEtapaLote(etapa);
        var finClean = NormalizeFinProductivo(finProductivo, etapa);
        string codigoLote = string.IsNullOrWhiteSpace(codigoLotePersonalizado)
            ? $"LOT-{fechaIngreso:yyyy-MM-dd}-{Random.Shared.Next(10, 99)}"
            : codigoLotePersonalizado.Trim().ToUpperInvariant();

        await using (var cmdDup = new NpgsqlCommand("SELECT 1 FROM lotes_produccion WHERE lower(codigo_lote) = lower(@cod) LIMIT 1;", conn))
        {
            cmdDup.Parameters.AddWithValue("cod", codigoLote);
            if (await cmdDup.ExecuteScalarAsync() != null)
                throw new InvalidOperationException($"Ya existe un lote registrado con el código '{codigoLote}'.");
        }

        decimal presupuestoTotal = Math.Round(cantidad * 108.30m, 2);

        Guid loteId = Guid.NewGuid();
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO lotes_produccion (
                id, granja_id, galpon_id, codigo_lote, etapa_zootecnica, fase_actual,
                fecha_inicio, fecha_ingreso_fase, fecha_cierre_estimada, fecha_estimada_salida,
                cantidad_inicial_cabezas, cantidad_inicial, 
                cantidad_actual_cabezas, cantidad_actual, 
                peso_promedio_entrada_kg, peso_promedio_actual_kg,
                peso_ingreso_total_kg, peso_actual_total_kg,
                linea_genetica_id, procedencia_camada, presupuesto_asignado_usd, gmd_actual_g_dia, fcr_actual, estado,
                fin_productivo
            ) VALUES (
                @id, @granja, @galpon, @codigo, @etapa, @fase,
                @fecha, @fecha, @fechaCierre, @fechaCierre, 
                @cant, @cant,
                @cant, @cant, 
                @peso, @peso,
                ROUND(@cant * @peso, 2), ROUND(@cant * @peso, 2),
                @linea, @procedencia, @ppto, 750.0, 2.50, 'activo',
                @finProd
            );", conn))
        {
            cmd.Parameters.AddWithValue("id", loteId);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("galpon", galponId);
            cmd.Parameters.AddWithValue("codigo", codigoLote);
            cmd.Parameters.AddWithValue("etapa", etapaLabel);
            cmd.Parameters.AddWithValue("fase", faseSlug);
            cmd.Parameters.AddWithValue("fecha", fechaIngreso.Date);
            cmd.Parameters.AddWithValue("fechaCierre", fechaIngreso.Date.AddDays(116));
            cmd.Parameters.AddWithValue("cant", cantidad);
            cmd.Parameters.AddWithValue("peso", pesoEntrada);
            cmd.Parameters.AddWithValue("linea", lineaGeneticaId);
            cmd.Parameters.AddWithValue("procedencia", procedencia ?? "");
            cmd.Parameters.AddWithValue("ppto", presupuestoTotal);
            cmd.Parameters.AddWithValue("finProd", finClean);
            await cmd.ExecuteNonQueryAsync();
        }

        // Crear rubros de presupuesto automático: Alimento, Sanidad, Mano de Obra
        var rubros = new[]
        {
            (Codigo: "CC-ALIM", Nombre: "Alimento Balanceado", Pct: 0.72m),
            (Codigo: "CC-NOM", Nombre: "Mano de Obra & Operarios", Pct: 0.18m),
            (Codigo: "CC-SAN", Nombre: "Plan Vacunal & Sanidad", Pct: 0.10m)
        };

        foreach (var r in rubros)
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
                SELECT @lote, id, @nombre, @monto, 0, 0, 'optimo'
                FROM centros_costo 
                WHERE granja_id = @granja AND codigo = @ccCodigo
                LIMIT 1;", conn);
            cmd.Parameters.AddWithValue("lote", loteId);
            cmd.Parameters.AddWithValue("nombre", r.Nombre);
            cmd.Parameters.AddWithValue("monto", Math.Round(presupuestoTotal * r.Pct, 2));
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("ccCodigo", r.Codigo);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return codigoLote;
    }

    public async Task<(bool Ok, string Message)> ActualizarLoteProduccionAsync(
        Guid id,
        string codigoLote,
        string etapa,
        Guid galponId,
        int cantidadActual,
        decimal pesoPromedioKg,
        DateTime fechaInicio,
        DateTime? fechaCierreEstimada,
        Guid? lineaGeneticaId,
        string procedencia,
        string estado,
        string finProductivo = "engorde")
    {
        if (id == Guid.Empty) return (false, "Identificador de lote no válido.");
        var codClean = (codigoLote ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(codClean)) return (false, "El código del lote es obligatorio.");

        var estadoNorm = (estado ?? "activo").Trim().ToLowerInvariant();
        if (estadoNorm is not ("activo" or "cerrado" or "vendido")) estadoNorm = "activo";

        if (estadoNorm == "activo" && cantidadActual <= 0)
            return (false, "Un lote activo debe tener al menos 1 cabeza.");
        if (cantidadActual < 0)
            return (false, "La cantidad de cabezas no puede ser negativa.");
        if (pesoPromedioKg <= 0)
            return (false, "El peso promedio (Kg) debe ser mayor a cero.");

        var (etapaLabel, faseSlug) = NormalizeEtapaLote(etapa);
        var finClean = NormalizeFinProductivo(finProductivo, etapa);
        var fechaCierreEf = fechaCierreEstimada?.Date ?? fechaInicio.Date.AddDays(116);

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using (var cmdDup = new NpgsqlCommand(
            "SELECT 1 FROM lotes_produccion WHERE lower(codigo_lote) = lower(@cod) AND id <> @id LIMIT 1;", conn))
        {
            cmdDup.Parameters.AddWithValue("cod", codClean);
            cmdDup.Parameters.AddWithValue("id", id);
            if (await cmdDup.ExecuteScalarAsync() != null)
                return (false, $"Ya existe otro lote con el código '{codClean}'.");
        }

        await using var cmdUpd = new NpgsqlCommand(@"
            UPDATE lotes_produccion
            SET codigo_lote = @cod,
                etapa_zootecnica = @etapa,
                fase_actual = @fase,
                galpon_id = @galpon,
                cantidad_actual_cabezas = @cant,
                cantidad_actual = @cant,
                peso_promedio_actual_kg = @peso,
                peso_actual_total_kg = ROUND(@cant * @peso, 2),
                fecha_inicio = @fIni,
                fecha_ingreso_fase = @fIni,
                fecha_cierre_estimada = @fCierre,
                fecha_estimada_salida = @fCierre,
                linea_genetica_id = @linea,
                procedencia_camada = @proc,
                estado = @estado,
                fin_productivo = @finProd,
                fecha_cierre_real = CASE WHEN @estado <> 'activo' THEN COALESCE(fecha_cierre_real, CURRENT_DATE) ELSE NULL END,
                updated_at = NOW()
            WHERE id = @id;", conn);
        cmdUpd.Parameters.AddWithValue("id", id);
        cmdUpd.Parameters.AddWithValue("cod", codClean);
        cmdUpd.Parameters.AddWithValue("etapa", etapaLabel);
        cmdUpd.Parameters.AddWithValue("fase", faseSlug);
        cmdUpd.Parameters.AddWithValue("galpon", galponId);
        cmdUpd.Parameters.AddWithValue("cant", cantidadActual);
        cmdUpd.Parameters.AddWithValue("peso", Math.Round(pesoPromedioKg, 2));
        cmdUpd.Parameters.AddWithValue("fIni", fechaInicio.Date);
        cmdUpd.Parameters.AddWithValue("fCierre", fechaCierreEf);
        cmdUpd.Parameters.Add(new NpgsqlParameter("linea", NpgsqlTypes.NpgsqlDbType.Uuid)
        {
            Value = (object?)(lineaGeneticaId is { } lid && lid != Guid.Empty ? lid : null) ?? DBNull.Value
        });
        cmdUpd.Parameters.AddWithValue("proc", (procedencia ?? "").Trim());
        cmdUpd.Parameters.AddWithValue("estado", estadoNorm);
        cmdUpd.Parameters.AddWithValue("finProd", finClean);

        var rows = await cmdUpd.ExecuteNonQueryAsync();
        if (rows == 0) return (false, "No se encontró el lote a actualizar.");

        InvalidarCachesOperativos();
        return (true, $"Lote {codClean} actualizado exitosamente en PostgreSQL.");
    }

    public async Task<(bool Ok, string Message)> EliminarLoteProduccionAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de lote no válido.");
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? codigo;
        await using (var cmdCod = new NpgsqlCommand("SELECT codigo_lote FROM lotes_produccion WHERE id = @id LIMIT 1;", conn))
        {
            cmdCod.Parameters.AddWithValue("id", id);
            codigo = (await cmdCod.ExecuteScalarAsync())?.ToString();
        }
        if (codigo is null) return (false, "El lote especificado no existe.");

        bool tieneReferencias;
        await using (var cmdRefs = new NpgsqlCommand(@"
            SELECT (
                EXISTS(SELECT 1 FROM movimientos_kardex WHERE lote_id = @id)
                OR EXISTS(SELECT 1 FROM gastos_operativos_transacciones WHERE lote_id = @id)
                OR EXISTS(SELECT 1 FROM liquidaciones_ventas WHERE lote_id = @id)
                OR EXISTS(SELECT 1 FROM alertas_operativas_desviaciones WHERE lote_id = @id)
                OR EXISTS(SELECT 1 FROM registro_tratamientos_clinicos WHERE lote_id = @id)
            );", conn))
        {
            cmdRefs.Parameters.AddWithValue("id", id);
            tieneReferencias = Convert.ToBoolean(await cmdRefs.ExecuteScalarAsync() ?? false);
        }

        if (!tieneReferencias)
        {
            try
            {
                await using var cmdDel = new NpgsqlCommand("DELETE FROM lotes_produccion WHERE id = @id;", conn);
                cmdDel.Parameters.AddWithValue("id", id);
                await cmdDel.ExecuteNonQueryAsync();
                InvalidarCachesOperativos();
                return (true, $"Lote {codigo} eliminado permanentemente.");
            }
            catch (PostgresException ex) when (ex.SqlState == "23503")
            {
                tieneReferencias = true;
            }
        }

        await using (var cmdClose = new NpgsqlCommand(@"
            UPDATE lotes_produccion
            SET estado = 'cerrado',
                fecha_cierre_real = COALESCE(fecha_cierre_real, CURRENT_DATE),
                updated_at = NOW()
            WHERE id = @id;", conn))
        {
            cmdClose.Parameters.AddWithValue("id", id);
            await cmdClose.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return (true, $"El lote {codigo} tenía historial operativo/financiero y se pasó a estado 'cerrado' para preservar auditoría.");
    }

    public async Task<(bool Ok, string Message)> GuardarGalponAsync(
        Guid? id,
        string codigo,
        string nombre,
        string tipoSistema,
        int capacidadCabezas,
        decimal temperaturaC,
        decimal humedadPct,
        string? estadoSanitizacion = null)
    {
        var codClean = (codigo ?? "").Trim().ToUpperInvariant();
        var nomClean = (nombre ?? "").Trim();
        var sysClean = string.IsNullOrWhiteSpace(tipoSistema) ? "ventilacion_natural" : tipoSistema.Trim();
        var sanClean = string.IsNullOrWhiteSpace(estadoSanitizacion) ? "Aprobada Post-Vacío Sanitario" : estadoSanitizacion.Trim();
        if (string.IsNullOrWhiteSpace(codClean) || string.IsNullOrWhiteSpace(nomClean))
            return (false, "El código y el nombre del galpón son obligatorios.");
        if (capacidadCabezas <= 0)
            return (false, "La capacidad de cabezas del galpón debe ser mayor a cero.");

        var tempClamped = Math.Clamp(Math.Round(temperaturaC, 1), -5m, 55m);
        var humClamped = Math.Clamp(Math.Round(humedadPct, 1), 0m, 100m);

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? excludeId = id.HasValue && id.Value != Guid.Empty ? id.Value : null;
        await using (var cmdDup = new NpgsqlCommand(
            "SELECT 1 FROM galpones_naves WHERE lower(codigo) = lower(@cod) AND (@id::uuid IS NULL OR id <> @id) LIMIT 1;", conn))
        {
            cmdDup.Parameters.AddWithValue("cod", codClean);
            cmdDup.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)excludeId ?? DBNull.Value });
            if (await cmdDup.ExecuteScalarAsync() != null)
                return (false, $"Ya existe un galpón con el código '{codClean}'.");
        }

        if (excludeId.HasValue)
        {
            await using var cmdUpd = new NpgsqlCommand(@"
                UPDATE galpones_naves
                SET codigo = @cod,
                    nombre = @nom,
                    tipo_sistema = @sys,
                    capacidad_cabezas = @cap,
                    temperatura_ambiente_celsius = @temp,
                    humedad_relativa_pct = @hum,
                    estado_sanitizacion = COALESCE(@san, estado_sanitizacion)
                WHERE id = @id;", conn);
            cmdUpd.Parameters.AddWithValue("id", excludeId.Value);
            cmdUpd.Parameters.AddWithValue("cod", codClean);
            cmdUpd.Parameters.AddWithValue("nom", nomClean);
            cmdUpd.Parameters.AddWithValue("sys", sysClean);
            cmdUpd.Parameters.AddWithValue("cap", capacidadCabezas);
            cmdUpd.Parameters.AddWithValue("temp", tempClamped);
            cmdUpd.Parameters.AddWithValue("hum", humClamped);
            cmdUpd.Parameters.AddWithValue("san", string.IsNullOrWhiteSpace(estadoSanitizacion) ? (object)DBNull.Value : sanClean);
            var rows = await cmdUpd.ExecuteNonQueryAsync();
            if (rows == 0) return (false, "No se encontró el galpón indicado.");
            InvalidarCachesOperativos();
            return (true, $"Galpón {codClean} actualizado correctamente.");
        }
        else
        {
            var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
            await using var cmdIns = new NpgsqlCommand(@"
                INSERT INTO galpones_naves (
                    granja_id, codigo, nombre, tipo_sistema, capacidad_cabezas,
                    temperatura_ambiente_celsius, humedad_relativa_pct, estado_sanitizacion, activo
                ) VALUES (@granja, @cod, @nom, @sys, @cap, @temp, @hum, @san, TRUE);", conn);
            cmdIns.Parameters.AddWithValue("granja", granjaId);
            cmdIns.Parameters.AddWithValue("cod", codClean);
            cmdIns.Parameters.AddWithValue("nom", nomClean);
            cmdIns.Parameters.AddWithValue("sys", sysClean);
            cmdIns.Parameters.AddWithValue("cap", capacidadCabezas);
            cmdIns.Parameters.AddWithValue("temp", tempClamped);
            cmdIns.Parameters.AddWithValue("hum", humClamped);
            cmdIns.Parameters.AddWithValue("san", sanClean);
            await cmdIns.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"Galpón {codClean} creado correctamente.");
        }
    }

    public async Task<(bool Ok, string Message)> GuardarJaulaCorralAsync(
        Guid? id,
        Guid galponId,
        string codigo,
        string nombre,
        string etapaZootecnica,
        decimal largoMetros,
        decimal anchoMetros,
        int capacidadLechones,
        int capacidadAdultos,
        int capacidadMaxima,
        string tipoInstalacion,
        string? observaciones = null,
        int? numeroJaula = null)
    {
        var codClean = (codigo ?? "").Trim().ToUpperInvariant();
        var nomClean = string.IsNullOrWhiteSpace(nombre) ? codClean : nombre.Trim();
        var etapaClean = string.IsNullOrWhiteSpace(etapaZootecnica) ? "Engorde" : etapaZootecnica.Trim();
        if (galponId == Guid.Empty) return (false, "Debes seleccionar el galpón al que pertenece el corral.");
        if (string.IsNullOrWhiteSpace(codClean)) return (false, "El código de jaula/corral es obligatorio.");
        if (largoMetros <= 0 || anchoMetros <= 0) return (false, "Las dimensiones (largo y ancho) deben ser mayores a cero.");
        if (capacidadMaxima <= 0) return (false, "La capacidad máxima de plazas debe ser mayor a cero.");

        var areaM2 = Math.Round(largoMetros * anchoMetros, 2);
        var tipoInst = string.IsNullOrWhiteSpace(tipoInstalacion)
            ? $"Corral técnico {largoMetros:0.#}×{anchoMetros:0.#}m"
            : tipoInstalacion.Trim();

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid? excludeId = id.HasValue && id.Value != Guid.Empty ? id.Value : null;
        await using (var cmdDup = new NpgsqlCommand(
            "SELECT 1 FROM jaulas_corrales WHERE lower(codigo) = lower(@cod) AND (@id::uuid IS NULL OR id <> @id) LIMIT 1;", conn))
        {
            cmdDup.Parameters.AddWithValue("cod", codClean);
            cmdDup.Parameters.Add(new NpgsqlParameter("id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)excludeId ?? DBNull.Value });
            if (await cmdDup.ExecuteScalarAsync() != null)
                return (false, $"Ya existe un corral o jaula con el código '{codClean}'.");
        }

        if (excludeId.HasValue)
        {
            await using var cmdUpd = new NpgsqlCommand(@"
                UPDATE jaulas_corrales
                SET galpon_id = @galpon,
                    codigo = @cod,
                    nombre = @nom,
                    etapa_zootecnica = @etapa,
                    largo_fondo_metros = @largo,
                    ancho_metros = @ancho,
                    area_m2 = @area,
                    capacidad_lechones = @capL,
                    capacidad_adultos = @capA,
                    capacidad_maxima = @capM,
                    tipo_instalacion = @tipo,
                    observaciones = COALESCE(@obs, observaciones),
                    numero_jaula = COALESCE(@num, numero_jaula)
                WHERE id = @id;", conn);
            cmdUpd.Parameters.AddWithValue("id", excludeId.Value);
            cmdUpd.Parameters.AddWithValue("galpon", galponId);
            cmdUpd.Parameters.AddWithValue("cod", codClean);
            cmdUpd.Parameters.AddWithValue("nom", nomClean);
            cmdUpd.Parameters.AddWithValue("etapa", etapaClean);
            cmdUpd.Parameters.AddWithValue("largo", Math.Round(largoMetros, 2));
            cmdUpd.Parameters.AddWithValue("ancho", Math.Round(anchoMetros, 2));
            cmdUpd.Parameters.AddWithValue("area", areaM2);
            cmdUpd.Parameters.AddWithValue("capL", Math.Max(1, capacidadLechones));
            cmdUpd.Parameters.AddWithValue("capA", Math.Max(1, capacidadAdultos));
            cmdUpd.Parameters.AddWithValue("capM", capacidadMaxima);
            cmdUpd.Parameters.AddWithValue("tipo", tipoInst);
            cmdUpd.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? (object)DBNull.Value : observaciones.Trim());
            cmdUpd.Parameters.Add(new NpgsqlParameter("num", NpgsqlTypes.NpgsqlDbType.Integer) { Value = numeroJaula.HasValue && numeroJaula.Value > 0 ? numeroJaula.Value : (object)DBNull.Value });
            var rows = await cmdUpd.ExecuteNonQueryAsync();
            if (rows == 0) return (false, "No se encontró el corral/jaula especificado.");
            InvalidarCachesOperativos();
            return (true, $"Corral {codClean} actualizado correctamente.");
        }
        else
        {
            Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
            await using (var cmdG = new NpgsqlCommand("SELECT granja_id FROM galpones_naves WHERE id = @gid LIMIT 1;", conn))
            {
                cmdG.Parameters.AddWithValue("gid", galponId);
                var rG = await cmdG.ExecuteScalarAsync();
                if (rG != null) granjaId = (Guid)rG;
            }

            int nextNum = numeroJaula.HasValue && numeroJaula.Value > 0 ? numeroJaula.Value : 1;
            if (!numeroJaula.HasValue || numeroJaula.Value <= 0)
            {
                await using var cmdNum = new NpgsqlCommand("SELECT COALESCE(MAX(numero_jaula), 0) + 1 FROM jaulas_corrales WHERE galpon_id = @gid;", conn);
                cmdNum.Parameters.AddWithValue("gid", galponId);
                nextNum = Convert.ToInt32(await cmdNum.ExecuteScalarAsync() ?? 1);
            }

            await using var cmdIns = new NpgsqlCommand(@"
                INSERT INTO jaulas_corrales (
                    granja_id, galpon_id, numero_jaula, codigo, nombre, etapa_zootecnica,
                    largo_fondo_metros, ancho_metros, area_m2,
                    capacidad_lechones, capacidad_adultos, capacidad_maxima,
                    ocupacion_actual, tipo_instalacion, observaciones, activo
                ) VALUES (
                    @granja, @galpon, @num, @cod, @nom, @etapa,
                    @largo, @ancho, @area,
                    @capL, @capA, @capM,
                    0, @tipo, @obs, TRUE
                );", conn);
            cmdIns.Parameters.AddWithValue("granja", granjaId);
            cmdIns.Parameters.AddWithValue("galpon", galponId);
            cmdIns.Parameters.AddWithValue("num", nextNum);
            cmdIns.Parameters.AddWithValue("cod", codClean);
            cmdIns.Parameters.AddWithValue("nom", nomClean);
            cmdIns.Parameters.AddWithValue("etapa", etapaClean);
            cmdIns.Parameters.AddWithValue("largo", Math.Round(largoMetros, 2));
            cmdIns.Parameters.AddWithValue("ancho", Math.Round(anchoMetros, 2));
            cmdIns.Parameters.AddWithValue("area", areaM2);
            cmdIns.Parameters.AddWithValue("capL", Math.Max(1, capacidadLechones));
            cmdIns.Parameters.AddWithValue("capA", Math.Max(1, capacidadAdultos));
            cmdIns.Parameters.AddWithValue("capM", capacidadMaxima);
            cmdIns.Parameters.AddWithValue("tipo", tipoInst);
            cmdIns.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(observaciones) ? (object)DBNull.Value : observaciones.Trim());
            await cmdIns.ExecuteNonQueryAsync();
            InvalidarCachesOperativos();
            return (true, $"Corral {codClean} agregado al galpón correctamente.");
        }
    }

    public async Task<(bool Ok, string Message)> DesactivarJaulaCorralAsync(Guid id)
    {
        if (id == Guid.Empty) return (false, "Identificador de corral no válido.");
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using (var cmdOcc = new NpgsqlCommand(
            "SELECT COUNT(*) FROM cerdos_individuales WHERE activo = TRUE AND jaula_corral_id = @id;", conn))
        {
            cmdOcc.Parameters.AddWithValue("id", id);
            var ocupados = Convert.ToInt32(await cmdOcc.ExecuteScalarAsync() ?? 0);
            if (ocupados > 0)
                return (false, $"No se puede desactivar este corral porque tiene {ocupados} cerdo(s) activo(s) asignado(s).");
        }

        await using var cmdDeact = new NpgsqlCommand(
            "UPDATE jaulas_corrales SET activo = FALSE WHERE id = @id;", conn);
        cmdDeact.Parameters.AddWithValue("id", id);
        var rows = await cmdDeact.ExecuteNonQueryAsync();
        if (rows == 0) return (false, "No se encontró el corral especificado.");

        InvalidarCachesOperativos();
        return (true, "Corral / jaula desactivado correctamente.");
    }

    // =========================================================================
    // 4. CONTROL CENTRAL DE INVENTARIOS & INSUMOS (CRUD COMPLETO)
    // =========================================================================
    public async Task<decimal> GetCostoPromedioInsumoPorSkuAsync(string sku)
    {
        if (string.IsNullOrWhiteSpace(sku)) return 0m;
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT COALESCE(costo_unitario_promedio_usd, 0) FROM insumos_catalogo WHERE codigo_sku = @sku LIMIT 1;", conn);
        cmd.Parameters.AddWithValue("sku", sku.Trim());
        var res = await cmd.ExecuteScalarAsync();
        return res != null && res != DBNull.Value ? Convert.ToDecimal(res) : 0m;
    }

    public async Task<InventarioPageViewModel> GetInventarioDataAsync(string? rolRaw = null)
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(rolRaw);
        bool esAdmin = rol == AppRoles.Administrador;
        bool esOp = rol == AppRoles.Operario;

        var model = new InventarioPageViewModel();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 4.1 Categorías disponibles
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo, nombre FROM categorias_insumos ORDER BY nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.CategoriasDisponibles.Add(new CategoriaSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2)
                });
            }
        }

        // 4.2 Silos y depósitos disponibles
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo, nombre FROM silos_depositos ORDER BY nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.SilosDisponibles.Add(new SiloSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2)
                });
            }
        }

        // 4.3 Catálogo de Insumos Activos (Operario excluye medicamentos restringidos; solo Admin recibe costos)
        var catFilterSql = esOp ? " AND c.codigo <> 'MED' " : "";
        await using (var cmd = new NpgsqlCommand($@"
            SELECT i.id, i.codigo_sku, i.nombre, c.nombre as categoria, 
                   i.unidad_medida, i.stock_actual, i.stock_minimo_seguridad, 
                   i.costo_unitario_promedio_usd, s.nombre as silo_nombre, i.estado_stock,
                   i.categoria_id, i.silo_deposito_id, COALESCE(i.descripcion, ''), c.codigo,
                   COALESCE(i.calidad_alimento, ''), COALESCE(i.etapa_destino, ''), COALESCE(i.fin_alimentacion, ''),
                   i.dia_inicio_vida, i.dia_fin_vida, COALESCE(i.marca, ''), COALESCE(i.proveedor_nombre, ''),
                   COALESCE(NULLIF(i.estado_fisico, ''), 'solido'), COALESCE(i.presentacion, ''), COALESCE(i.logo_url, '')
            FROM insumos_catalogo i
            JOIN categorias_insumos c ON i.categoria_id = c.id
            LEFT JOIN silos_depositos s ON i.silo_deposito_id = s.id
            WHERE i.activo = true {catFilterSql}
            ORDER BY (i.stock_actual <= i.stock_minimo_seguridad) DESC, COALESCE(i.dia_inicio_vida, 9999), i.nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var item = new InsumoDbItem
                {
                    Id = reader.GetGuid(0),
                    Sku = reader.GetString(1),
                    Nombre = reader.GetString(2),
                    Categoria = reader.GetString(3),
                    CategoriaCodigo = reader.GetString(13),
                    Unidad = reader.GetString(4),
                    StockActual = reader.GetDecimal(5),
                    StockMinimo = reader.GetDecimal(6),
                    CostoUnitario = esAdmin ? reader.GetDecimal(7) : 0m,
                    Ubicacion = reader.IsDBNull(8) ? "Bodega Central" : reader.GetString(8),
                    Estado = reader.GetString(9),
                    CategoriaId = reader.GetGuid(10),
                    SiloId = reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    Descripcion = reader.GetString(12),
                    CalidadAlimento = reader.GetString(14),
                    EtapaDestino = reader.GetString(15),
                    FinAlimentacion = reader.GetString(16),
                    DiaInicioVida = reader.IsDBNull(17) ? null : reader.GetInt32(17),
                    DiaFinVida = reader.IsDBNull(18) ? null : reader.GetInt32(18),
                    Marca = reader.GetString(19),
                    ProveedorNombre = reader.GetString(20),
                    EstadoFisico = reader.GetString(21),
                    Presentacion = reader.GetString(22),
                    LogoUrl = reader.GetString(23)
                };
                model.Insumos.Add(item);
            }
        }

        // Totales calculados (valorización exclusivamente para Administrador)
        model.ValorTotalInventario = esAdmin ? model.Insumos.Sum(i => i.StockActual * i.CostoUnitario) : 0m;
        model.ItemsCriticosCount = model.Insumos.Count(i => i.StockActual <= i.StockMinimo || i.Estado == "reabastecer_urgente");

        // 4.4 Silos capacidad
        await using (var cmd = new NpgsqlCommand("SELECT COALESCE(SUM(nivel_actual_kg), 0) / 1000.0, COALESCE(SUM(capacidad_maxima_kg), 1) / 1000.0 FROM silos_depositos;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            if (await reader.ReadAsync())
            {
                model.ToneladasSilos = reader.GetDecimal(0);
                var cap = reader.GetDecimal(1);
                model.PorcentajeOcupacionSilos = cap > 0 ? (int)Math.Round((model.ToneladasSilos / cap) * 100) : 0;
            }
        }

        // 4.5 Últimos Movimientos Kardex (ocultar costos/valores para no-Admin)
        var kardexCatFilterSql = esOp ? " JOIN categorias_insumos c ON i.categoria_id = c.id WHERE c.codigo <> 'MED' " : "";
        await using (var cmd = new NpgsqlCommand($@"
            SELECT k.tipo_movimiento, k.cantidad, k.costo_unitario_usd, k.valor_total_usd,
                   k.fecha_hora, i.nombre, k.documento_referencia, l.codigo_lote
            FROM movimientos_kardex k
            JOIN insumos_catalogo i ON k.insumo_id = i.id
            {kardexCatFilterSql}
            LEFT JOIN lotes_produccion l ON k.lote_id = l.id
            ORDER BY k.fecha_hora DESC LIMIT 12;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.Movimientos.Add(new KardexMovimientoItem
                {
                    Tipo = reader.GetString(0),
                    Cantidad = reader.GetDecimal(1),
                    CostoUnitario = esAdmin ? reader.GetDecimal(2) : 0m,
                    ValorTotal = esAdmin ? reader.GetDecimal(3) : 0m,
                    Fecha = reader.GetDateTime(4),
                    InsumoNombre = reader.GetString(5),
                    Documento = reader.IsDBNull(6) ? "" : reader.GetString(6),
                    LoteCodigo = reader.IsDBNull(7) ? "" : reader.GetString(7)
                });
            }
        }

        model.LotesActivosEdad = await GetLotesPorEtapaAlimentacionAsync(conn);
        model.ProveedoresActivos = await GetProveedoresNombresActivosAsync();

        return model;
    }

    // CRUD: Crear Insumo / Alimento en Catálogo
    public async Task<bool> CrearInsumoAsync(string sku, string nombre, string categoriaNombre, string unidad, decimal stockMinimo, decimal costoUnitario, string? siloNombre, decimal stockInicial, string? descripcion, string? calidadAlimento = null, string? etapaDestino = null, string? finAlimentacion = null, int? diaInicioVida = null, int? diaFinVida = null, string? marca = null, string? proveedorNombre = null, string? estadoFisico = null, string? presentacion = null, string? logoUrl = null)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

        // 1. Obtener o crear categoría
        Guid catId;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM categorias_insumos WHERE nombre ILIKE @cat OR codigo ILIKE @cat LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("cat", $"%{categoriaNombre}%");
            var res = await cmd.ExecuteScalarAsync();
            if (res != null)
            {
                catId = (Guid)res;
            }
            else
            {
                catId = Guid.NewGuid();
                string codCat = (categoriaNombre.Length >= 4 ? categoriaNombre[..4] : categoriaNombre).ToUpper();
                await using var insCatCmd = new NpgsqlCommand("INSERT INTO categorias_insumos (id, codigo, nombre) VALUES (@id, @cod, @nom);", conn);
                insCatCmd.Parameters.AddWithValue("id", catId);
                insCatCmd.Parameters.AddWithValue("cod", codCat);
                insCatCmd.Parameters.AddWithValue("nom", categoriaNombre);
                await insCatCmd.ExecuteNonQueryAsync();
            }
        }

        // 2. Obtener Silo
        Guid? siloId = null;
        if (!string.IsNullOrEmpty(siloNombre) && siloNombre != "Sin Silo" && siloNombre != "Bodega Central")
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM silos_depositos WHERE nombre ILIKE @silo LIMIT 1;", conn);
            cmd.Parameters.AddWithValue("silo", $"%{siloNombre}%");
            var res = await cmd.ExecuteScalarAsync();
            if (res != null) siloId = (Guid)res;
        }

        // 3. Insertar Insumo
        Guid insumoId = Guid.NewGuid();
        string estadoStock = stockInicial <= stockMinimo ? "reabastecer_urgente" : "optimo";

        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO insumos_catalogo (
                id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida, 
                stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd, 
                silo_deposito_id, estado_stock, descripcion,
                calidad_alimento, etapa_destino, fin_alimentacion, dia_inicio_vida, dia_fin_vida, marca, proveedor_nombre,
                estado_fisico, presentacion, logo_url, activo
            ) VALUES (
                @id, @granja, @cat, @sku, @nombre, @unidad, 
                0, @stockMin, @costo, 
                @silo, @estado, @desc,
                @cal, @etapa, @fin, @dIni, @dFin, @marca, @prov,
                @estFis, @pres, @logoUrl, true
            );", conn))
        {
            cmd.Parameters.AddWithValue("id", insumoId);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("cat", catId);
            cmd.Parameters.AddWithValue("sku", sku);
            cmd.Parameters.AddWithValue("nombre", nombre);
            cmd.Parameters.AddWithValue("unidad", unidad);
            cmd.Parameters.AddWithValue("stockMin", stockMinimo);
            cmd.Parameters.AddWithValue("costo", costoUnitario);
            cmd.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("estado", estadoStock);
            cmd.Parameters.AddWithValue("desc", descripcion ?? "");
            cmd.Parameters.AddWithValue("cal", (calidadAlimento ?? "").Trim());
            cmd.Parameters.AddWithValue("etapa", (etapaDestino ?? "").Trim());
            cmd.Parameters.AddWithValue("fin", (finAlimentacion ?? "").Trim());
            cmd.Parameters.AddWithValue("dIni", diaInicioVida.HasValue && diaInicioVida.Value >= 0 ? (object)diaInicioVida.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("dFin", diaFinVida.HasValue && diaFinVida.Value >= 0 ? (object)diaFinVida.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("marca", (marca ?? "").Trim());
            cmd.Parameters.AddWithValue("prov", (proveedorNombre ?? "").Trim());
            cmd.Parameters.AddWithValue("estFis", NormalizarEstadoFisico(estadoFisico, unidad));
            cmd.Parameters.AddWithValue("pres", (presentacion ?? "").Trim());
            var logoClean = SanitizarLogoInsumoUrl(logoUrl);
            cmd.Parameters.AddWithValue("logoUrl", (object?)logoClean ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // 4. Si tiene stock inicial, registrar entrada en Kardex (el trigger 'trg_actualizar_stock_kardex' sumará a stock_actual)
        if (stockInicial > 0)
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO movimientos_kardex (granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora, cantidad, costo_unitario_usd, documento_referencia, proveedor, responsable_id)
                VALUES (@granja, @insumo, @silo, 'entrada_compra', NOW(), @cant, @costo, 'Apertura de Inventario Inicial', 'Ingreso Catálogo', @uid);", conn);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("insumo", insumoId);
            cmd.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("cant", stockInicial);
            cmd.Parameters.AddWithValue("costo", costoUnitario);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // CRUD: Actualizar Insumo
    public async Task<bool> ActualizarInsumoAsync(Guid id, string nombre, string categoriaNombre, string unidad, decimal stockMinimo, decimal costoUnitario, string? siloNombre, decimal stockActual, string? calidadAlimento = null, string? etapaDestino = null, string? finAlimentacion = null, int? diaInicioVida = null, int? diaFinVida = null, string? marca = null, string? proveedorNombre = null, string? estadoFisico = null, string? presentacion = null, string? logoUrl = null, bool eliminarLogo = false)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Obtener Silo
        Guid? siloId = null;
        if (!string.IsNullOrEmpty(siloNombre) && siloNombre != "Sin Silo" && siloNombre != "Bodega Central")
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM silos_depositos WHERE nombre ILIKE @silo LIMIT 1;", conn);
            cmd.Parameters.AddWithValue("silo", $"%{siloNombre}%");
            var res = await cmd.ExecuteScalarAsync();
            if (res != null) siloId = (Guid)res;
        }

        string estadoStock = stockActual <= stockMinimo ? "reabastecer_urgente" : "optimo";

        await using (var cmd = new NpgsqlCommand(@"
            UPDATE insumos_catalogo 
            SET nombre = @nom,
                unidad_medida = @unidad,
                stock_actual = @stockActual,
                stock_minimo_seguridad = @stockMin,
                costo_unitario_promedio_usd = @costo,
                silo_deposito_id = @silo,
                estado_stock = @estado,
                calidad_alimento = COALESCE(@cal, calidad_alimento),
                etapa_destino = COALESCE(@etapa, etapa_destino),
                fin_alimentacion = COALESCE(@fin, fin_alimentacion),
                dia_inicio_vida = CASE WHEN @hasDias THEN @dIni ELSE dia_inicio_vida END,
                dia_fin_vida = CASE WHEN @hasDias THEN @dFin ELSE dia_fin_vida END,
                marca = COALESCE(@marca, marca),
                proveedor_nombre = COALESCE(@prov, proveedor_nombre),
                estado_fisico = COALESCE(@estFis, estado_fisico),
                presentacion = COALESCE(@pres, presentacion),
                logo_url = CASE WHEN @elimLogo THEN NULL WHEN @logoUrl IS NOT NULL THEN @logoUrl ELSE logo_url END
            WHERE id = @id;", conn))
        {
            bool hasDias = diaInicioVida.HasValue || diaFinVida.HasValue;
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("nom", nombre);
            cmd.Parameters.AddWithValue("unidad", unidad);
            cmd.Parameters.AddWithValue("stockActual", stockActual);
            cmd.Parameters.AddWithValue("stockMin", stockMinimo);
            cmd.Parameters.AddWithValue("costo", costoUnitario);
            cmd.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("estado", estadoStock);
            cmd.Parameters.AddWithValue("cal", calidadAlimento == null ? (object)DBNull.Value : calidadAlimento.Trim());
            cmd.Parameters.AddWithValue("etapa", etapaDestino == null ? (object)DBNull.Value : etapaDestino.Trim());
            cmd.Parameters.AddWithValue("fin", finAlimentacion == null ? (object)DBNull.Value : finAlimentacion.Trim());
            cmd.Parameters.AddWithValue("hasDias", hasDias);
            cmd.Parameters.AddWithValue("dIni", diaInicioVida.HasValue && diaInicioVida.Value >= 0 ? (object)diaInicioVida.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("dFin", diaFinVida.HasValue && diaFinVida.Value >= 0 ? (object)diaFinVida.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("marca", marca == null ? (object)DBNull.Value : marca.Trim());
            cmd.Parameters.AddWithValue("prov", proveedorNombre == null ? (object)DBNull.Value : proveedorNombre.Trim());
            cmd.Parameters.AddWithValue("estFis", estadoFisico == null ? (object)DBNull.Value : NormalizarEstadoFisico(estadoFisico, unidad));
            cmd.Parameters.AddWithValue("pres", presentacion == null ? (object)DBNull.Value : presentacion.Trim());
            var logoUpdClean = SanitizarLogoInsumoUrl(logoUrl);
            cmd.Parameters.AddWithValue("elimLogo", eliminarLogo);
            cmd.Parameters.AddWithValue("logoUrl", (object?)logoUpdClean ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // CRUD: Eliminar / Desactivar Insumo
    public async Task<bool> EliminarInsumoAsync(Guid id)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // Intentar soft-delete para conservar integridad de movimientos históricos de Kardex
        await using (var cmd = new NpgsqlCommand("UPDATE insumos_catalogo SET activo = false WHERE id = @id;", conn))
        {
            cmd.Parameters.AddWithValue("id", id);
            var affected = await cmd.ExecuteNonQueryAsync();
            if (affected > 0) InvalidarCachesOperativos();
            return affected > 0;
        }
    }

    // Registro de entrada a Kardex
    public async Task<bool> RegistrarEntradaKardexAsync(string sku, string nombre, string categoriaNombre, string unidad, decimal cantidad, decimal costoUnitario, string destinoNombre)
    {
        if (cantidad <= 0) throw new InvalidOperationException("La cantidad de entrada debe ser mayor a cero.");
        await EnsureBaseEntitiesAsync();
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

        // 1. Buscar o crear insumo
        Guid insumoId;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM insumos_catalogo WHERE codigo_sku = @sku;", conn))
        {
            cmd.Parameters.AddWithValue("sku", sku);
            var res = await cmd.ExecuteScalarAsync();
            if (res != null)
            {
                insumoId = (Guid)res;
            }
            else
            {
                Guid catId;
                await using (var catCmd = new NpgsqlCommand("SELECT id FROM categorias_insumos LIMIT 1;", conn))
                {
                    catId = (Guid)(await catCmd.ExecuteScalarAsync())!;
                }

                insumoId = Guid.NewGuid();
                await using var insCmd = new NpgsqlCommand(@"
                    INSERT INTO insumos_catalogo (id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida, stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd)
                    VALUES (@id, @granja, @cat, @sku, @nombre, @unidad, 0, 1000, @costo);", conn);
                insCmd.Parameters.AddWithValue("id", insumoId);
                insCmd.Parameters.AddWithValue("granja", granjaId);
                insCmd.Parameters.AddWithValue("cat", catId);
                insCmd.Parameters.AddWithValue("sku", sku);
                insCmd.Parameters.AddWithValue("nombre", nombre);
                insCmd.Parameters.AddWithValue("unidad", unidad);
                insCmd.Parameters.AddWithValue("costo", costoUnitario);
                await insCmd.ExecuteNonQueryAsync();
            }
        }

        // 2. Buscar Silo
        Guid? siloId = null;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM silos_depositos WHERE nombre ILIKE @nombre LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("nombre", $"%{destinoNombre}%");
            var res = await cmd.ExecuteScalarAsync();
            if (res != null) siloId = (Guid)res;
        }

        // 3. Insertar movimiento en Kardex (el trigger 'trg_actualizar_stock_kardex' sumará automáticamente al stock)
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO movimientos_kardex (granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora, cantidad, costo_unitario_usd, documento_referencia, proveedor, responsable_id)
            VALUES (@granja, @insumo, @silo, 'entrada_compra', NOW(), @cant, @costo, 'Recepción Directa Operador', 'Proveedor Homologado', @uid);", conn))
        {
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("insumo", insumoId);
            cmd.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("cant", cantidad);
            cmd.Parameters.AddWithValue("costo", costoUnitario);
            await cmd.ExecuteNonQueryAsync();
        }

        tx.Complete();
        InvalidarCachesOperativos();
        return true;
    }

    // =========================================================================
    // 5. CONTROL REPRODUCTIVO & MANEJO SANITARIO (VETERINARIO)
    // =========================================================================
    public async Task<ReproduccionPageViewModel> GetReproduccionDataAsync()
    {
        await EnsureBaseEntitiesAsync();
        var model = new ReproduccionPageViewModel();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 5.0 Sincronizar automáticamente cerdos activos del Padrón con Fin = Reproducción (Hembras -> cerdas_reproductoras, Machos -> verracos_semen)
        await SincronizarReproductoresDesdePadronAsync(conn);

        // 5.1 Cerdas Reproductoras (visualizando todas las del padrón reproductivo + datos en vivo de cerdos_individuales)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT c.id, c.caravana, c.rfid, c.paridad_acumulada, c.estado_fisiologico,
                   c.estatus_sanitario, COALESCE(c.prolificidad_historica_media, 0),
                   COALESCE(lg.nombre, 'Topigs Norsvin'),
                   c.linea_genetica_id, c.galpon_id, COALESCE(g.nombre, 'Sin galpón'),
                   COALESCE(NULLIF(c.jaula_numero, ''), jc.codigo, ''), c.fecha_nacimiento, c.fecha_ingreso_hato, c.activa,
                   c.cerdo_individual_id, COALESCE(c.origen_apartado, 'registro_directo'), c.fecha_apartado,
                   CASE WHEN ci.id IS NOT NULL THEN GREATEST(0, (CURRENT_DATE - ci.fecha_nacimiento))::int ELSE NULL END,
                   ci.peso_actual_kg,
                   COALESCE(lp.codigo_lote, '')
            FROM cerdas_reproductoras c
            LEFT JOIN lineas_geneticas lg ON c.linea_genetica_id = lg.id
            LEFT JOIN galpones_naves g ON c.galpon_id = g.id
            LEFT JOIN cerdos_individuales ci ON ci.id = c.cerdo_individual_id
            LEFT JOIN jaulas_corrales jc ON jc.id = ci.jaula_corral_id
            LEFT JOIN lotes_produccion lp ON lp.id = ci.lote_id
            ORDER BY c.activa DESC, c.paridad_acumulada DESC, c.caravana;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var cerda = new CerdaDbItem
                {
                    Id = reader.GetGuid(0),
                    Caravana = reader.GetString(1),
                    Rfid = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    Paridad = reader.GetInt32(3),
                    Estado = reader.GetString(4),
                    EstatusSanitario = reader.IsDBNull(5) ? "Normal" : reader.GetString(5),
                    Prolificidad = reader.GetDecimal(6),
                    Genetica = reader.GetString(7),
                    LineaGeneticaId = reader.IsDBNull(8) ? null : reader.GetGuid(8),
                    GalponId = reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    GalponNombre = reader.GetString(10),
                    JaulaNumero = reader.GetString(11),
                    FechaNacimiento = reader.IsDBNull(12) ? null : reader.GetDateTime(12),
                    FechaIngresoHato = reader.IsDBNull(13) ? null : reader.GetDateTime(13),
                    Activa = reader.GetBoolean(14),
                    CerdoIndividualId = reader.IsDBNull(15) ? null : reader.GetGuid(15),
                    OrigenApartado = reader.GetString(16),
                    FechaApartado = reader.IsDBNull(17) ? null : reader.GetDateTime(17),
                    EdadDiasPadron = reader.IsDBNull(18) ? null : reader.GetInt32(18),
                    PesoActualKgPadron = reader.IsDBNull(19) ? null : reader.GetDecimal(19),
                    LoteCodigoPadron = reader.GetString(20)
                };
                model.Cerdas.Add(cerda);
            }
        }

        var cerdasActivas = model.Cerdas.Where(c => c.Activa).ToList();
        model.TotalPlantelActivo = cerdasActivas.Count;
        model.CerdasGestantes = cerdasActivas.Count(c => c.Estado.Contains("gestante", StringComparison.OrdinalIgnoreCase));
        model.CerdasLactantes = cerdasActivas.Count(c => c.Estado.Contains("lactante", StringComparison.OrdinalIgnoreCase));
        model.CerdasVacias = cerdasActivas.Count(c => c.Estado.Contains("vacia", StringComparison.OrdinalIgnoreCase));
        model.CerdasReemplazo = cerdasActivas.Count(c => c.Paridad == 0);

        // 5.2 Radar de Partos Inminentes (Vista PostgreSQL)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT cerda_id, caravana, paridad_acumulada, jaula_numero, dias_gestacion_actual, 
                   dias_para_parto, pct_avance_gestacional, aviso_temporal, verraco_utilizado, estatus_sanitario
            FROM v_radar_partos_inminentes;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.RadarPartos.Add(new PartoInminenteItem
                {
                    CerdaId = reader.GetGuid(0),
                    Caravana = reader.GetString(1),
                    Paridad = reader.GetInt32(2),
                    Jaula = reader.IsDBNull(3) ? "M-04" : reader.GetString(3),
                    DiasGestacion = reader.GetInt32(4),
                    DiasParaParto = reader.GetInt32(5),
                    PctAvance = reader.GetDecimal(6),
                    AvisoTemporal = reader.GetString(7),
                    Verraco = reader.IsDBNull(8) ? "Pietrain Master" : reader.GetString(8),
                    EstatusSanitario = reader.IsDBNull(9) ? "Pre-parto OK" : reader.GetString(9)
                });
            }
        }

        // 5.3 Verracos y Dosis disponibles (incluye sementales vinculados desde cerdos_individuales con fin = reproduccion)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT v.id, v.codigo, v.nombre, v.linea_genetica_id, COALESCE(lg.nombre, 'Sin línea'),
                   v.tipo_reproductor, COALESCE(v.viabilidad_espermatica_pct, 0),
                   COALESCE(v.concentracion_billones, 0), COALESCE(v.lote_dosis, ''),
                   v.fecha_extraccion_recepcion, v.activo,
                   v.cerdo_individual_id,
                   CASE WHEN ci.id IS NOT NULL THEN GREATEST(0, (CURRENT_DATE - ci.fecha_nacimiento))::int ELSE NULL END,
                   ci.peso_actual_kg,
                   COALESCE(lp.codigo_lote, ''),
                   COALESCE(jc.codigo, '')
            FROM verracos_semen v
            LEFT JOIN lineas_geneticas lg ON lg.id = v.linea_genetica_id
            LEFT JOIN cerdos_individuales ci ON ci.id = v.cerdo_individual_id
            LEFT JOIN lotes_produccion lp ON lp.id = ci.lote_id
            LEFT JOIN jaulas_corrales jc ON jc.id = ci.jaula_corral_id
            ORDER BY v.activo DESC, v.nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var verraco = new VerracoSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2),
                    LineaGeneticaId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    GeneticaNombre = reader.GetString(4),
                    TipoReproductor = reader.GetString(5),
                    ViabilidadEspermaticaPct = reader.GetDecimal(6),
                    ConcentracionBillones = reader.GetDecimal(7),
                    LoteDosis = reader.GetString(8),
                    FechaExtraccionRecepcion = reader.IsDBNull(9) ? null : reader.GetDateTime(9),
                    Activo = reader.GetBoolean(10),
                    CerdoIndividualId = reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    EdadDiasPadron = reader.IsDBNull(12) ? null : reader.GetInt32(12),
                    PesoActualKgPadron = reader.IsDBNull(13) ? null : reader.GetDecimal(13),
                    LoteCodigoPadron = reader.GetString(14),
                    JaulaCodigoPadron = reader.GetString(15)
                };
                model.TodosVerracos.Add(verraco);
                if (verraco.Activo)
                    model.Verracos.Add(verraco);
            }
        }

        // 5.3b Líneas Genéticas y Galpones para selectores CRUD de Reproducción
        await using (var cmd = new NpgsqlCommand("SELECT id, nombre, casa_genetica FROM lineas_geneticas ORDER BY nombre;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.LineasGeneticas.Add(new LineaGeneticaItem
                {
                    Id = reader.GetGuid(0),
                    Nombre = reader.GetString(1),
                    Casa = reader.GetString(2)
                });
            }
        }

        await using (var cmd = new NpgsqlCommand("SELECT id, codigo, nombre, capacidad_cabezas, COALESCE(temperatura_ambiente_celsius, 22.0), COALESCE(humedad_relativa_pct, 60.0) FROM galpones_naves WHERE activo = TRUE ORDER BY codigo;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.Galpones.Add(new GalponItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Nombre = reader.GetString(2),
                    Capacidad = reader.GetInt32(3),
                    Temperatura = reader.GetDecimal(4),
                    Humedad = reader.GetDecimal(5)
                });
            }
        }

        // 5.3c Hembras candidatas en Padrón General (cerdos_individuales aún no vinculadas a reproductoras activas)
        try
        {
            await using var cmdCand = new NpgsqlCommand(@"
                SELECT c.id, c.crotal, COALESCE(c.rfid, ''), COALESCE(c.linea_genetica, 'Topigs Norsvin 70'),
                       GREATEST(0, (CURRENT_DATE - c.fecha_nacimiento))::int AS edad_dias,
                       COALESCE(c.peso_actual_kg, 0), COALESCE(c.etapa_actual, ''),
                       COALESCE(j.codigo, ''), COALESCE(c.galpon_id, j.galpon_id),
                       COALESCE(l.codigo_lote, ''),
                       COALESCE(c.fin_productivo, COALESCE(l.fin_productivo, 'engorde')),
                       c.fecha_nacimiento
                FROM cerdos_individuales c
                LEFT JOIN jaulas_corrales j ON j.id = c.jaula_corral_id
                LEFT JOIN lotes_produccion l ON l.id = c.lote_id
                WHERE c.activo = TRUE
                  AND lower(COALESCE(c.sexo, '')) LIKE 'hembra%'
                  AND c.cerda_reproductora_id IS NULL
                  AND NOT EXISTS (
                      SELECT 1 FROM cerdas_reproductoras cr
                      WHERE cr.activa = TRUE AND lower(cr.caravana) = lower(c.crotal)
                  )
                ORDER BY (COALESCE(c.fin_productivo, COALESCE(l.fin_productivo, 'engorde')) = 'reproduccion') DESC,
                         c.fecha_nacimiento ASC,
                         c.crotal ASC;", conn);
            await using var rCand = await cmdCand.ExecuteReaderAsync();
            while (await rCand.ReadAsync())
            {
                model.HembrasCandidatasPadron.Add(new HembraCandidataReproduccionItem
                {
                    Id = rCand.GetGuid(0),
                    Crotal = rCand.GetString(1),
                    Rfid = rCand.GetString(2),
                    LineaGenetica = rCand.GetString(3),
                    EdadDias = rCand.GetInt32(4),
                    PesoActualKg = rCand.GetDecimal(5),
                    EtapaActual = rCand.GetString(6),
                    JaulaCodigo = rCand.GetString(7),
                    GalponId = rCand.IsDBNull(8) ? null : rCand.GetGuid(8),
                    LoteCodigo = rCand.GetString(9),
                    FinProductivo = rCand.GetString(10),
                    FechaNacimiento = rCand.GetDateTime(11)
                });
            }
        }
        catch { /* Resiliente */ }

        // 5.4 Historial Reciente de Partos Registrados (PostgreSQL partos)
        await using (var cmd = new NpgsqlCommand(@"
            SELECT p.id, c.caravana, COALESCE(p.jaula_maternidad, p.jaula_paridera, 'M-01'), p.fecha_hora_parto,
                   COALESCE(p.total_nacidos, p.nacidos_vivos + p.nacidos_muertos + p.momias), p.nacidos_vivos, p.nacidos_muertos, p.momias,
                   COALESCE(p.peso_total_camada_kg, p.peso_camada_total_kg, 0), COALESCE(p.peso_promedio_lechon_kg, 0),
                   COALESCE(p.condicion_corporal_cerda, 3.0), COALESCE(p.asistencia_obstetrica, false),
                   COALESCE(p.observaciones, ''), COALESCE(u.nombre, 'Equipo Veterinario')
            FROM partos p
            JOIN cerdas_reproductoras c ON p.cerda_id = c.id
            LEFT JOIN usuarios_operadores u ON p.responsable_id = u.id
            ORDER BY p.fecha_hora_parto DESC LIMIT 15;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.HistorialPartos.Add(new PartoHistoricoItem
                {
                    Id = reader.GetGuid(0),
                    Caravana = reader.GetString(1),
                    Jaula = reader.GetString(2),
                    FechaHora = reader.GetDateTime(3),
                    TotalNacidos = reader.GetInt32(4),
                    NacidosVivos = reader.GetInt32(5),
                    NacidosMuertos = reader.GetInt32(6),
                    Momias = reader.GetInt32(7),
                    PesoTotalCamadaKg = reader.GetDecimal(8),
                    PesoPromedioLechonKg = reader.GetDecimal(9),
                    CondicionCorporal = reader.GetDecimal(10),
                    AsistenciaObstetrica = reader.GetBoolean(11),
                    Observaciones = reader.GetString(12),
                    AtendidoPor = reader.GetString(13)
                });
            }
        }

        // 5.5 Lotes de destino para lechones
        await using (var cmd = new NpgsqlCommand("SELECT id, codigo_lote, etapa_zootecnica FROM lotes_produccion WHERE estado = 'activo' ORDER BY codigo_lote;", conn))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                model.LotesDestino.Add(new LoteSelectorItem
                {
                    Id = reader.GetGuid(0),
                    Codigo = reader.GetString(1),
                    Etapa = reader.GetString(2)
                });
            }
        }

        return model;
    }

    public async Task<bool> RegistrarServicioIaAsync(string caravana, Guid? verracoId, string tecnica, string turno, DateTime fecha)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Buscar cerda_id por caravana
        Guid cerdaId;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM cerdas_reproductoras WHERE caravana ILIKE @c LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("c", caravana.Split(' ')[0]);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return false;
            cerdaId = (Guid)res;
        }

        // 2. Si verracoId es nulo, tomar el primer verraco disponible
        if (!verracoId.HasValue)
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM verracos_semen LIMIT 1;", conn);
            var res = await cmd.ExecuteScalarAsync();
            if (res != null) verracoId = (Guid)res;
        }

        // 3. Insertar servicio IA con cálculo de hitos (+28d eco, +107d traslado, +114d parto) y actualizar cerda a gestante
        var fechaSrv = fecha.Date;
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO servicios_inseminacion (
                granja_id, cerda_id, verraco_id, verraco_semen_id, fecha_servicio, turno, tecnica_ia,
                resultado_concepcion, fecha_ecografia_estimada, fecha_traslado_maternidad_estimada, fecha_parto_estimada, responsable_id
            ) VALUES (
                @granja, @cerda, @verraco, @verraco, @fecha, @turno, @tecnica,
                'pendiente', @fEco, @fTras, @fParto, @uid
            );", conn))
        {
            cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmd.Parameters.AddWithValue("cerda", cerdaId);
            cmd.Parameters.Add(new NpgsqlParameter("verraco", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)verracoId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("fecha", fechaSrv);
            cmd.Parameters.AddWithValue("turno", turno ?? "1_dosis_manana");
            cmd.Parameters.AddWithValue("tecnica", tecnica ?? "inseminacion_post_cervical");
            cmd.Parameters.AddWithValue("fEco", fechaSrv.AddDays(28));
            cmd.Parameters.AddWithValue("fTras", fechaSrv.AddDays(107));
            cmd.Parameters.AddWithValue("fParto", fechaSrv.AddDays(114));
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmdUpdCerda = new NpgsqlCommand(
            "UPDATE cerdas_reproductoras SET estado_fisiologico = 'gestante', updated_at = NOW() WHERE id = @cerda;", conn))
        {
            cmdUpdCerda.Parameters.AddWithValue("cerda", cerdaId);
            await cmdUpdCerda.ExecuteNonQueryAsync();
        }

        // 4. Programar automáticamente tareas clave de seguimiento gestacional (+21d celo/eco y +107d traslado a maternidad)
        var caravanaLimpia = caravana.Split(' ')[0].Trim();
        var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        await using (var cmdT1 = new NpgsqlCommand(@"
            INSERT INTO tareas_actividades_granja (
                granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                fecha_programada, hora_programada, galpon_nombre, cerda_caravana, asignado_a_rol
            ) VALUES (
                @granja, @t1, @d1, 'Reproduccion', 'Alta', 'pendiente', @f1, '08:00', 'Nave Gestación', @cerda, 'Veterinario'
            ), (
                @granja, @t2, @d2, 'Bioseguridad', 'Alta', 'pendiente', @f2, '09:00', 'Maternidad', @cerda, 'Operario'
            );", conn))
        {
            cmdT1.Parameters.AddWithValue("granja", granjaId);
            cmdT1.Parameters.AddWithValue("cerda", caravanaLimpia);
            cmdT1.Parameters.AddWithValue("t1", $"Revisión retorno a celo / Ecografía ({caravanaLimpia})");
            cmdT1.Parameters.AddWithValue("d1", $"Control reproductivo día 21 post-servicio para cerda {caravanaLimpia}.");
            cmdT1.Parameters.AddWithValue("f1", fecha.Date.AddDays(21));
            cmdT1.Parameters.AddWithValue("t2", $"Lavado y traslado a Maternidad ({caravanaLimpia})");
            cmdT1.Parameters.AddWithValue("d2", $"Preparación pre-parto (día 107 de gestación) para cerda {caravanaLimpia}.");
            cmdT1.Parameters.AddWithValue("f2", fecha.Date.AddDays(107));
            await cmdT1.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // =========================================================================
    // 6. REGISTRO DE PARTOS (SECUENCIA REPRODUCTIVA COMPLETA)
    // =========================================================================
    public async Task<bool> RegistrarPartoAsync(
        Guid cerdaId,
        int totalNacidos,
        int nacidosVivos,
        int nacidosMuertos,
        int momias,
        decimal pesoTotalCamadaKg,
        string jaulaMaternidad,
        bool asistenciaObstetrica,
        decimal condicionCorporal,
        int duracionMinutos,
        string observaciones,
        DateTime fechaHora)
    {
        if (nacidosVivos < 0 || nacidosMuertos < 0 || momias < 0 || pesoTotalCamadaKg < 0)
            throw new InvalidOperationException("Los valores del parto no pueden ser negativos.");
        if (totalNacidos != nacidosVivos + nacidosMuertos + momias)
            throw new InvalidOperationException("El total de nacidos debe ser igual a vivos + muertos + momias.");

        await EnsureBaseEntitiesAsync();
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Obtener servicio IA activo, galpon_id y caravana de la cerda
        Guid? servicioIaId = null;
        Guid? galponId = null;
        string caravanaCerda = "Cerda";

        await using (var cmd = new NpgsqlCommand(@"
            SELECT s.id, c.galpon_id, c.caravana
            FROM cerdas_reproductoras c
            LEFT JOIN servicios_inseminacion s ON s.cerda_id = c.id AND s.resultado_concepcion IN ('pendiente', 'confirmada_positiva')
            WHERE c.id = @id
            ORDER BY s.fecha_servicio DESC LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("id", cerdaId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(0)) servicioIaId = reader.GetGuid(0);
                if (!reader.IsDBNull(1)) galponId = reader.GetGuid(1);
                if (!reader.IsDBNull(2)) caravanaCerda = reader.GetString(2);
            }
        }

        decimal pesoPromedioLechon = nacidosVivos > 0 
            ? Math.Round(pesoTotalCamadaKg / nacidosVivos, 2) 
            : 0;

        // 2. Insertar en tabla partos (armonizado con columnas heredadas y nuevas)
        Guid partoId = Guid.NewGuid();
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO partos (
                id, granja_id, cerda_id, servicio_id, servicio_ia_id, galpon_id, galpon_maternidad_id,
                jaula_maternidad, jaula_paridera, fecha_hora_parto, duracion_minutos, total_nacidos, nacidos_vivos, 
                nacidos_muertos, momias, peso_total_camada_kg, peso_camada_total_kg, peso_promedio_lechon_kg, 
                condicion_corporal_cerda, asistencia_obstetrica, observaciones, responsable_id
            ) VALUES (
                @id, @granja, @cerda, @servicio, @servicio, @galpon, @galpon,
                @jaula, @jaula, @fecha, @duracion, @total, @vivos, 
                @muertos, @momias, @pesoCamada, @pesoCamada, @pesoPromedio, 
                @condicion, @asistencia, @obs, @uid
            );", conn))
        {
            cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmd.Parameters.AddWithValue("id", partoId);
            cmd.Parameters.AddWithValue("cerda", cerdaId);
            cmd.Parameters.Add(new NpgsqlParameter("servicio", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)servicioIaId ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("galpon", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)galponId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("jaula", string.IsNullOrWhiteSpace(jaulaMaternidad) ? "M-01" : jaulaMaternidad);
            cmd.Parameters.AddWithValue("fecha", fechaHora);
            cmd.Parameters.AddWithValue("duracion", duracionMinutos > 0 ? duracionMinutos : 180);
            cmd.Parameters.AddWithValue("total", totalNacidos);
            cmd.Parameters.AddWithValue("vivos", nacidosVivos);
            cmd.Parameters.AddWithValue("muertos", nacidosMuertos);
            cmd.Parameters.AddWithValue("momias", momias);
            cmd.Parameters.AddWithValue("pesoCamada", pesoTotalCamadaKg);
            cmd.Parameters.AddWithValue("pesoPromedio", pesoPromedioLechon);
            cmd.Parameters.AddWithValue("condicion", condicionCorporal > 0 ? condicionCorporal : 3.0m);
            cmd.Parameters.AddWithValue("asistencia", asistenciaObstetrica);
            cmd.Parameters.AddWithValue("obs", observaciones ?? "");
            await cmd.ExecuteNonQueryAsync();
        }

        // 3. Actualizar la cerda reproductora:
        //    Pasa a estado 'lactante_maternidad', se incrementa su paridad_acumulada y se recalcula su prolificidad media
        await using (var cmd = new NpgsqlCommand(@"
            UPDATE cerdas_reproductoras 
            SET estado_fisiologico = 'lactante_maternidad',
                paridad_acumulada = paridad_acumulada + 1,
                jaula_numero = @jaula,
                prolificidad_historica_media = (
                    SELECT ROUND(AVG(nacidos_vivos), 1) 
                    FROM partos 
                    WHERE cerda_id = @cerda
                ),
                updated_at = NOW()
            WHERE id = @cerda;", conn))
        {
            cmd.Parameters.AddWithValue("cerda", cerdaId);
            cmd.Parameters.AddWithValue("jaula", string.IsNullOrWhiteSpace(jaulaMaternidad) ? "M-01" : jaulaMaternidad);
            await cmd.ExecuteNonQueryAsync();
        }

        // 4. Si había un servicio IA activo, actualizar resultado a 'parto_efectivo' (sale del radar de partos)
        if (servicioIaId.HasValue)
        {
            await using var cmd = new NpgsqlCommand(@"
                UPDATE servicios_inseminacion 
                SET resultado_concepcion = 'parto_efectivo' 
                WHERE id = @servicio;", conn);
            cmd.Parameters.AddWithValue("servicio", servicioIaId.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // 5. Programar automáticamente tareas neonatales y destete (+3d Hierro Dextrano y +21d Destete)
        var granjaParto = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        var jaulaEfectiva = string.IsNullOrWhiteSpace(jaulaMaternidad) ? "M-01" : jaulaMaternidad;
        await using (var cmdTareasParto = new NpgsqlCommand(@"
            INSERT INTO tareas_actividades_granja (
                granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                fecha_programada, hora_programada, galpon_nombre, cerda_caravana, asignado_a_rol
            ) VALUES (
                @granja, @t1, @d1, 'Sanidad', 'Urgente', 'pendiente', @f1, '07:30', @jaula, @cerda, 'Veterinario'
            ), (
                @granja, @t2, @d2, 'Reproduccion', 'Alta', 'pendiente', @f2, '08:00', @jaula, @cerda, 'Veterinario'
            );", conn))
        {
            cmdTareasParto.Parameters.AddWithValue("granja", granjaParto);
            cmdTareasParto.Parameters.AddWithValue("jaula", $"Maternidad ({jaulaEfectiva})");
            cmdTareasParto.Parameters.AddWithValue("cerda", caravanaCerda);
            cmdTareasParto.Parameters.AddWithValue("t1", $"Aplicar Hierro Dextrano + Anticoccidial ({caravanaCerda})");
            cmdTareasParto.Parameters.AddWithValue("d1", $"Protocolo neonatal día 3 para {nacidosVivos} lechones vivos en jaula {jaulaEfectiva}.");
            cmdTareasParto.Parameters.AddWithValue("f1", fechaHora.Date.AddDays(3));
            cmdTareasParto.Parameters.AddWithValue("t2", $"Destete programado y pesaje de camada ({caravanaCerda})");
            cmdTareasParto.Parameters.AddWithValue("d2", $"Cierre de lactancia (día 21) de cerda {caravanaCerda} en jaula {jaulaEfectiva}.");
            cmdTareasParto.Parameters.AddWithValue("f2", fechaHora.Date.AddDays(21));
            await cmdTareasParto.ExecuteNonQueryAsync();
        }

        tx.Complete();
        InvalidarCachesOperativos();
        return true;
    }

    private async Task SincronizarReproductoresDesdePadronAsync(NpgsqlConnection conn)
    {
        try
        {
            // 1. Hembras activas en cerdos_individuales con fin_productivo = 'reproduccion' (propio o del lote) -> cerdas_reproductoras
            var hembrasPendientes = new List<(Guid Id, Guid GranjaId, string Crotal, string? Rfid, string LineaGen, Guid? GalponId, string? JaulaCod, DateTime FechaNac, DateTime FechaIngreso, string EstatusSan)>();
            await using (var cmdH = new NpgsqlCommand(@"
                SELECT c.id, c.granja_id, c.crotal, c.rfid, COALESCE(c.linea_genetica, 'Topigs Norsvin 70'),
                       COALESCE(c.galpon_id, j.galpon_id), j.codigo, c.fecha_nacimiento,
                       COALESCE(c.created_at::date, CURRENT_DATE), COALESCE(c.estatus_sanitario, 'Óptimo / Sanitizado')
                FROM cerdos_individuales c
                LEFT JOIN jaulas_corrales j ON j.id = c.jaula_corral_id
                LEFT JOIN lotes_produccion l ON l.id = c.lote_id
                LEFT JOIN cerdas_reproductoras cr ON cr.id = c.cerda_reproductora_id
                WHERE c.activo = TRUE
                  AND lower(COALESCE(c.sexo, '')) LIKE 'hembra%'
                  AND COALESCE(c.fin_productivo, COALESCE(l.fin_productivo, 'engorde')) = 'reproduccion'
                  AND (c.cerda_reproductora_id IS NULL OR cr.id IS NULL OR cr.activa = FALSE);", conn))
            await using (var rH = await cmdH.ExecuteReaderAsync())
            {
                while (await rH.ReadAsync())
                {
                    hembrasPendientes.Add((
                        rH.GetGuid(0), rH.GetGuid(1), rH.GetString(2).Trim().ToUpperInvariant(),
                        rH.IsDBNull(3) ? null : rH.GetString(3),
                        rH.GetString(4), rH.IsDBNull(5) ? null : rH.GetGuid(5),
                        rH.IsDBNull(6) ? null : rH.GetString(6),
                        rH.GetDateTime(7), rH.GetDateTime(8), rH.GetString(9)
                    ));
                }
            }

            foreach (var h in hembrasPendientes)
            {
                Guid? lineaId = null;
                await using (var cmdLg = new NpgsqlCommand(
                    "SELECT id FROM lineas_geneticas WHERE nombre ILIKE @nom ORDER BY (lower(nombre) = lower(@exact)) DESC, nombre LIMIT 1;", conn))
                {
                    cmdLg.Parameters.AddWithValue("nom", $"%{h.LineaGen.Trim()}%");
                    cmdLg.Parameters.AddWithValue("exact", h.LineaGen.Trim());
                    if (await cmdLg.ExecuteScalarAsync() is Guid gLg) lineaId = gLg;
                }
                if (!lineaId.HasValue)
                {
                    await using var cmdLgFb = new NpgsqlCommand("SELECT id FROM lineas_geneticas ORDER BY nombre LIMIT 1;", conn);
                    if (await cmdLgFb.ExecuteScalarAsync() is Guid gFb) lineaId = gFb;
                }

                Guid? cerdaId = null;
                await using (var cmdEx = new NpgsqlCommand("SELECT id FROM cerdas_reproductoras WHERE lower(caravana) = lower(@car) LIMIT 1;", conn))
                {
                    cmdEx.Parameters.AddWithValue("car", h.Crotal);
                    if (await cmdEx.ExecuteScalarAsync() is Guid gEx) cerdaId = gEx;
                }

                if (cerdaId.HasValue)
                {
                    await using var cmdUp = new NpgsqlCommand(@"
                        UPDATE cerdas_reproductoras
                        SET rfid = COALESCE(@rfid, rfid),
                            linea_genetica_id = COALESCE(@lin, linea_genetica_id),
                            galpon_id = COALESCE(@galp, galpon_id),
                            jaula_numero = COALESCE(@jaula, jaula_numero),
                            fecha_nacimiento = @fnac,
                            cerdo_individual_id = @cid,
                            origen_apartado = 'apartada_padron',
                            fecha_apartado = COALESCE(fecha_apartado, @fAp),
                            activa = TRUE,
                            updated_at = NOW()
                        WHERE id = @id;", conn);
                    cmdUp.Parameters.AddWithValue("id", cerdaId.Value);
                    cmdUp.Parameters.AddWithValue("rfid", DbOrNull(h.Rfid));
                    cmdUp.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                    cmdUp.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(h.GalponId) });
                    cmdUp.Parameters.AddWithValue("jaula", DbOrNull(h.JaulaCod));
                    cmdUp.Parameters.AddWithValue("fnac", h.FechaNac.Date);
                    cmdUp.Parameters.AddWithValue("cid", h.Id);
                    cmdUp.Parameters.AddWithValue("fAp", h.FechaIngreso.Date);
                    await cmdUp.ExecuteNonQueryAsync();
                }
                else
                {
                    await using var cmdIn = new NpgsqlCommand(@"
                        INSERT INTO cerdas_reproductoras (
                            granja_id, caravana, rfid, linea_genetica_id, galpon_id, jaula_numero,
                            fecha_nacimiento, fecha_ingreso_hato, paridad_acumulada,
                            estado_fisiologico, estatus_sanitario, prolificidad_historica_media,
                            cerdo_individual_id, origen_apartado, fecha_apartado, activa
                        ) VALUES (
                            @granja, @car, @rfid, @lin, @galp, @jaula,
                            @fnac, @fAp, 0,
                            'primeriza_reemplazo', @san, 0.0,
                            @cid, 'apartada_padron', @fAp, TRUE
                        )
                        RETURNING id;", conn);
                    cmdIn.Parameters.AddWithValue("granja", h.GranjaId);
                    cmdIn.Parameters.AddWithValue("car", h.Crotal);
                    cmdIn.Parameters.AddWithValue("rfid", DbOrNull(h.Rfid));
                    cmdIn.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                    cmdIn.Parameters.Add(new NpgsqlParameter("galp", NpgsqlDbType.Uuid) { Value = DbOrNull(h.GalponId) });
                    cmdIn.Parameters.AddWithValue("jaula", DbOrNull(h.JaulaCod));
                    cmdIn.Parameters.AddWithValue("fnac", h.FechaNac.Date);
                    cmdIn.Parameters.AddWithValue("fAp", h.FechaIngreso.Date);
                    cmdIn.Parameters.AddWithValue("san", h.EstatusSan);
                    cmdIn.Parameters.AddWithValue("cid", h.Id);
                    cerdaId = (Guid)(await cmdIn.ExecuteScalarAsync())!;
                }

                await using var cmdLk = new NpgsqlCommand(
                    "UPDATE cerdos_individuales SET cerda_reproductora_id = @crId, fin_productivo = 'reproduccion' WHERE id = @cid;", conn);
                cmdLk.Parameters.AddWithValue("crId", cerdaId.Value);
                cmdLk.Parameters.AddWithValue("cid", h.Id);
                await cmdLk.ExecuteNonQueryAsync();
            }

            // Sincronizar bajas / cambio a engorde en /Cerdos hacia cerdas_reproductoras
            await using (var cmdSyncOffH = new NpgsqlCommand(@"
                UPDATE cerdas_reproductoras cr
                SET activa = FALSE, updated_at = NOW()
                FROM cerdos_individuales ci
                LEFT JOIN lotes_produccion lp ON lp.id = ci.lote_id
                WHERE cr.cerdo_individual_id = ci.id
                  AND cr.activa = TRUE
                  AND (ci.activo = FALSE OR COALESCE(ci.fin_productivo, COALESCE(lp.fin_productivo, 'engorde')) = 'engorde');", conn))
            {
                await cmdSyncOffH.ExecuteNonQueryAsync();
            }

            // 2. Machos enteros activos en cerdos_individuales con fin_productivo = 'reproduccion' -> verracos_semen
            var verracosPendientes = new List<(Guid Id, string Crotal, string LineaGen, DateTime FechaNac)>();
            await using (var cmdM = new NpgsqlCommand(@"
                SELECT c.id, c.crotal, COALESCE(c.linea_genetica, 'Pietrain / Duroc'), c.fecha_nacimiento
                FROM cerdos_individuales c
                LEFT JOIN lotes_produccion l ON l.id = c.lote_id
                LEFT JOIN verracos_semen v ON v.id = c.verraco_id
                WHERE c.activo = TRUE
                  AND lower(COALESCE(c.sexo, '')) = 'macho'
                  AND COALESCE(c.fin_productivo, COALESCE(l.fin_productivo, 'engorde')) = 'reproduccion'
                  AND (c.verraco_id IS NULL OR v.id IS NULL OR v.activo = FALSE);", conn))
            await using (var rM = await cmdM.ExecuteReaderAsync())
            {
                while (await rM.ReadAsync())
                {
                    verracosPendientes.Add((
                        rM.GetGuid(0), rM.GetString(1).Trim().ToUpperInvariant(),
                        rM.GetString(2), rM.GetDateTime(3)
                    ));
                }
            }

            foreach (var m in verracosPendientes)
            {
                Guid? lineaId = null;
                await using (var cmdLg = new NpgsqlCommand(
                    "SELECT id FROM lineas_geneticas WHERE nombre ILIKE @nom ORDER BY (lower(nombre) = lower(@exact)) DESC, nombre LIMIT 1;", conn))
                {
                    cmdLg.Parameters.AddWithValue("nom", $"%{m.LineaGen.Trim()}%");
                    cmdLg.Parameters.AddWithValue("exact", m.LineaGen.Trim());
                    if (await cmdLg.ExecuteScalarAsync() is Guid gLg) lineaId = gLg;
                }

                Guid? verracoId = null;
                await using (var cmdEx = new NpgsqlCommand("SELECT id FROM verracos_semen WHERE lower(codigo) = lower(@cod) LIMIT 1;", conn))
                {
                    cmdEx.Parameters.AddWithValue("cod", m.Crotal);
                    if (await cmdEx.ExecuteScalarAsync() is Guid gEx) verracoId = gEx;
                }

                if (verracoId.HasValue)
                {
                    await using var cmdUp = new NpgsqlCommand(@"
                        UPDATE verracos_semen
                        SET linea_genetica_id = COALESCE(@lin, linea_genetica_id),
                            cerdo_individual_id = @cid,
                            activo = TRUE
                        WHERE id = @id;", conn);
                    cmdUp.Parameters.AddWithValue("id", verracoId.Value);
                    cmdUp.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                    cmdUp.Parameters.AddWithValue("cid", m.Id);
                    await cmdUp.ExecuteNonQueryAsync();
                }
                else
                {
                    await using var cmdIn = new NpgsqlCommand(@"
                        INSERT INTO verracos_semen (
                            codigo, nombre, linea_genetica_id, tipo_reproductor,
                            viabilidad_espermatica_pct, concentracion_billones,
                            fecha_extraccion_recepcion, cerdo_individual_id, activo
                        ) VALUES (
                            @cod, @nom, @lin, 'Semental Monta Directa',
                            90.0, 2.2,
                            @fIng, @cid, TRUE
                        )
                        RETURNING id;", conn);
                    cmdIn.Parameters.AddWithValue("cod", m.Crotal);
                    cmdIn.Parameters.AddWithValue("nom", $"{m.Crotal} — Semental ({m.LineaGen})");
                    cmdIn.Parameters.Add(new NpgsqlParameter("lin", NpgsqlDbType.Uuid) { Value = DbOrNull(lineaId) });
                    cmdIn.Parameters.AddWithValue("fIng", m.FechaNac.Date);
                    cmdIn.Parameters.AddWithValue("cid", m.Id);
                    verracoId = (Guid)(await cmdIn.ExecuteScalarAsync())!;
                }

                await using var cmdLk = new NpgsqlCommand(
                    "UPDATE cerdos_individuales SET verraco_id = @vid, fin_productivo = 'reproduccion' WHERE id = @cid;", conn);
                cmdLk.Parameters.AddWithValue("vid", verracoId.Value);
                cmdLk.Parameters.AddWithValue("cid", m.Id);
                await cmdLk.ExecuteNonQueryAsync();
            }

            await using (var cmdSyncOffM = new NpgsqlCommand(@"
                UPDATE verracos_semen v
                SET activo = FALSE
                FROM cerdos_individuales ci
                LEFT JOIN lotes_produccion lp ON lp.id = ci.lote_id
                WHERE v.cerdo_individual_id = ci.id
                  AND v.activo = TRUE
                  AND (ci.activo = FALSE OR COALESCE(ci.fin_productivo, COALESCE(lp.fin_productivo, 'engorde')) = 'engorde' OR lower(COALESCE(ci.sexo, '')) <> 'macho');", conn))
            {
                await cmdSyncOffM.ExecuteNonQueryAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Aviso sincronizando reproductores desde cerdos_individuales");
        }
    }

    public async Task<(bool Ok, string Message)> RegistrarDesteteAsync(
        Guid cerdaId,
        int lechonesDestetados,
        decimal pesoTotalDesteteKg,
        DateTime fechaDestete,
        decimal condicionCorporal = 3.0m,
        bool madreEnObservacion = false,
        string? observaciones = null)
    {
        if (cerdaId == Guid.Empty)
            return (false, "Selecciona una cerda reproductora válida.");
        if (lechonesDestetados <= 0)
            return (false, "Los lechones destetados deben ser mayores a cero.");
        if (pesoTotalDesteteKg < 0)
            return (false, "El peso total al destete no puede ser negativo.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        try
        {
            string caravana;
            Guid? cerdoIndivId = null;
            await using (var cmdC = new NpgsqlCommand(
                "SELECT caravana, cerdo_individual_id FROM cerdas_reproductoras WHERE id = @id LIMIT 1;", conn, tx))
            {
                cmdC.Parameters.AddWithValue("id", cerdaId);
                await using var rC = await cmdC.ExecuteReaderAsync();
                if (!await rC.ReadAsync())
                    return (false, "No se encontró la cerda reproductora seleccionada.");
                caravana = rC.GetString(0);
                if (!rC.IsDBNull(1)) cerdoIndivId = rC.GetGuid(1);
            }

            Guid? partoId = null;
            DateTime? fechaParto = null;
            await using (var cmdP = new NpgsqlCommand(
                "SELECT id, fecha_hora_parto FROM partos WHERE cerda_id = @cerda ORDER BY fecha_hora_parto DESC LIMIT 1;", conn, tx))
            {
                cmdP.Parameters.AddWithValue("cerda", cerdaId);
                await using var rP = await cmdP.ExecuteReaderAsync();
                if (await rP.ReadAsync())
                {
                    partoId = rP.GetGuid(0);
                    if (!rP.IsDBNull(1)) fechaParto = rP.GetDateTime(1);
                }
            }

            decimal pesoProm = Math.Round(pesoTotalDesteteKg / lechonesDestetados, 2);
            int diasLact = fechaParto.HasValue
                ? Math.Max(1, (int)(fechaDestete.Date - fechaParto.Value.Date).TotalDays)
                : 21;

            if (partoId.HasValue)
            {
                await using var cmdDest = new NpgsqlCommand(@"
                    INSERT INTO destetes (
                        parto_id, cerda_id, fecha_destete, dias_lactancia,
                        lechones_destetados, peso_total_destete_kg, peso_promedio_destete_kg,
                        condicion_corporal_cerda
                    ) VALUES (
                        @parto, @cerda, @fecha, @dias,
                        @destetados, @peso, @pesoProm,
                        @bcs
                    );", conn, tx);
                cmdDest.Parameters.AddWithValue("parto", partoId.Value);
                cmdDest.Parameters.AddWithValue("cerda", cerdaId);
                cmdDest.Parameters.AddWithValue("fecha", fechaDestete.Date);
                cmdDest.Parameters.AddWithValue("dias", diasLact);
                cmdDest.Parameters.AddWithValue("destetados", lechonesDestetados);
                cmdDest.Parameters.AddWithValue("peso", Math.Round(pesoTotalDesteteKg, 2));
                cmdDest.Parameters.AddWithValue("pesoProm", pesoProm);
                cmdDest.Parameters.AddWithValue("bcs", condicionCorporal > 0 ? condicionCorporal : 3.0m);
                await cmdDest.ExecuteNonQueryAsync();
            }

            await using (var cmdUpd = new NpgsqlCommand(@"
                UPDATE cerdas_reproductoras
                SET estado_fisiologico = 'vacia_espera_celo',
                    estatus_sanitario = CASE WHEN @obsFlag THEN 'En observación post-destete' ELSE COALESCE(estatus_sanitario, 'Óptimo / Sanitizado') END,
                    updated_at = NOW()
                WHERE id = @id;", conn, tx))
            {
                cmdUpd.Parameters.AddWithValue("id", cerdaId);
                cmdUpd.Parameters.AddWithValue("obsFlag", madreEnObservacion);
                await cmdUpd.ExecuteNonQueryAsync();
            }

            if (cerdoIndivId.HasValue)
            {
                var obsDest = string.IsNullOrWhiteSpace(observaciones)
                    ? $"Destete {fechaDestete:dd/MM/yyyy} ({lechonesDestetados} lechones, {pesoProm:N2} kg/lechón)"
                    : observaciones.Trim();
                await using var cmdCi = new NpgsqlCommand(@"
                    UPDATE cerdos_individuales
                    SET fecha_destete = @fDest,
                        observaciones = CASE
                            WHEN COALESCE(observaciones, '') = '' THEN @obs
                            ELSE observaciones || ' | ' || @obs
                        END,
                        updated_at = NOW()
                    WHERE id = @cid;", conn, tx);
                cmdCi.Parameters.AddWithValue("fDest", fechaDestete.Date);
                cmdCi.Parameters.AddWithValue("obs", obsDest);
                cmdCi.Parameters.AddWithValue("cid", cerdoIndivId.Value);
                await cmdCi.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var infoLact = partoId.HasValue ? $" tras {diasLact} días de lactancia" : "";
            return (true, $"Destete registrado para '{caravana}': {lechonesDestetados} lechón(es){infoLact} ({pesoProm:N2} kg/lechón). La cerda pasó a 'Vacía / Espera Celo'.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error registrando destete de cerda {CerdaId}", cerdaId);
            return (false, "No se pudo registrar el evento de destete en PostgreSQL.");
        }
    }

    // =========================================================================
    // 7. GASTOS ESPECÍFICOS SEGÚN ROL: ALIMENTACIÓN (OPERARIO) Y SANITARIOS (VETERINARIO)
    // =========================================================================
    
    // Especial Operario: Reportar consumo de alimento (imputa gasto a CC-ALIM y descuenta stock en silo/kardex)
    public async Task<bool> RegistrarConsumoAlimentoGastoAsync(
        Guid loteId,
        Guid insumoId,
        decimal cantidad,
        string unidadMedida,
        DateTime fecha,
        string observaciones,
        Guid? siloOverrideId = null)
    {
        // Kardex + gasto + presupuesto se confirman juntos o no se confirma nada
        await EnsureBaseEntitiesAsync();
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Factores de conversión a Kg según la unidad reportada
        static decimal FactorAKg(string? u)
        {
            var norm = (u ?? "kg").Trim().ToLowerInvariant();
            if (norm == "tn" || norm.Contains("ton")) return 1000m;
            if (norm == "qq" || norm.Contains("quintal") || norm.Contains("100 lb")) return 45.36m;
            if (norm.Contains("40")) return 40m;
            if (norm.Contains("25")) return 25m;
            if (norm == "lb" || norm == "lbs" || norm.Contains("libra")) return 0.453592m;
            return 1.0m;
        }

        decimal factorEntradaKg = FactorAKg(unidadMedida);
        decimal cantidadKg = Math.Round(cantidad * factorEntradaKg, 2);

        // 2. Obtener insumo, silo, unidad de catálogo y costo unitario
        decimal costoUnitario;
        decimal stockDisponible;
        Guid granjaId;
        Guid? siloId = null;
        string nombreInsumo;
        string unidadCatalogo;

        await using (var cmd = new NpgsqlCommand(@"
            SELECT costo_unitario_promedio_usd, granja_id, silo_deposito_id, nombre, stock_actual, COALESCE(unidad_medida, 'Kg')
            FROM insumos_catalogo
            WHERE id = @id;", conn))
        {
            cmd.Parameters.AddWithValue("id", insumoId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return false;
            costoUnitario = reader.GetDecimal(0);
            granjaId = reader.GetGuid(1);
            if (!reader.IsDBNull(2)) siloId = reader.GetGuid(2);
            nombreInsumo = reader.GetString(3);
            stockDisponible = reader.GetDecimal(4);
            unidadCatalogo = reader.GetString(5);
        }

        if (siloOverrideId.HasValue) siloId = siloOverrideId.Value;

        decimal factorCatalogoKg = FactorAKg(unidadCatalogo);
        decimal cantidadEnUnidadCatalogo = Math.Round(cantidadKg / factorCatalogoKg, 2);

        if (cantidadEnUnidadCatalogo > stockDisponible)
        {
            throw new InvalidOperationException($"Stock insuficiente de '{nombreInsumo}': solicitado {cantidadEnUnidadCatalogo:N2} {unidadCatalogo} ({cantidadKg:N2} kg), disponible {stockDisponible:N2} {unidadCatalogo}.");
        }

        decimal montoTotalUsd = Math.Round(cantidadEnUnidadCatalogo * costoUnitario, 2);

        // 3. Obtener id de Centro de Costo de Alimentación
        Guid centroCostoAlimId;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @granja AND codigo = 'CC-ALIM' LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return false;
            centroCostoAlimId = (Guid)res;
        }

        // 4. Registrar salida en Kardex (en la unidad del catálogo para que el trigger descuente la magnitud correcta)
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO movimientos_kardex (granja_id, insumo_id, lote_id, silo_id, tipo_movimiento, fecha_hora, cantidad, costo_unitario_usd, documento_referencia, proveedor, responsable_id)
            VALUES (@granja, @insumo, @lote, @silo, 'salida_alimentacion_automatica', @fecha, @cant, @costo, 'Dispensación Ración de Campo', 'Operario Granja', @uid);", conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("insumo", insumoId);
            cmd.Parameters.AddWithValue("lote", loteId);
            cmd.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
            cmd.Parameters.AddWithValue("fecha", fecha);
            cmd.Parameters.AddWithValue("cant", cantidadEnUnidadCatalogo);
            cmd.Parameters.AddWithValue("costo", costoUnitario);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            await cmd.ExecuteNonQueryAsync();
        }

        // 5. Asentar el gasto operativo en gastos_operativos_transacciones
        string detalle = $"Alimentación Lote: {cantidad} {unidadMedida} ({cantidadKg:N0} Kg) de '{nombreInsumo}'. {observaciones}".Trim();
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO gastos_operativos_transacciones (granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable, monto_usd, concepto_detalle, proveedor_factura, registrado_por_id)
            VALUES (@granja, @lote, @cc, 'gasto_operativo', @fecha, @monto, @concepto, 'Consumo Interno Silo', @uid);", conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("lote", loteId);
            cmd.Parameters.AddWithValue("cc", centroCostoAlimId);
            cmd.Parameters.AddWithValue("fecha", fecha.Date);
            cmd.Parameters.AddWithValue("monto", montoTotalUsd);
            cmd.Parameters.AddWithValue("concepto", detalle);
            cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
            await cmd.ExecuteNonQueryAsync();
        }

        // 6. Actualizar presupuestos_lote
        await using (var cmd = new NpgsqlCommand(@"
            INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
            VALUES (@lote, @cc, 'Alimento Balanceado', @monto, @monto, 0, 'optimo')
            ON CONFLICT (lote_id, centro_costo_id) DO UPDATE 
            SET monto_ejecutado_usd = presupuestos_lote.monto_ejecutado_usd + @monto,
                updated_at = NOW();", conn))
        {
            cmd.Parameters.AddWithValue("lote", loteId);
            cmd.Parameters.AddWithValue("cc", centroCostoAlimId);
            cmd.Parameters.AddWithValue("monto", montoTotalUsd);
            await cmd.ExecuteNonQueryAsync();
        }

        tx.Complete();
        InvalidarCachesOperativos();
        return true;
    }

    // Helpers para deducción de insumos descartables en Kardex
    private async Task<Guid?> GetInsumoIdBySkuAsync(NpgsqlConnection conn, string sku)
    {
        await using var cmd = new NpgsqlCommand("SELECT id FROM insumos_catalogo WHERE codigo_sku = @sku LIMIT 1;", conn);
        cmd.Parameters.AddWithValue("sku", sku);
        var res = await cmd.ExecuteScalarAsync();
        return res != null ? (Guid)res : null;
    }

    private async Task InsertKardexSalidaAsync(
        NpgsqlConnection conn,
        Guid granjaId,
        Guid insumoId,
        Guid? loteId,
        decimal cantidad,
        decimal costoUnitarioUsd,
        DateTime fecha,
        string docReferencia,
        bool validarStock = false)
    {
        if (validarStock)
        {
            await using var stockCmd = new NpgsqlCommand("SELECT stock_actual FROM insumos_catalogo WHERE id = @id FOR UPDATE;", conn);
            stockCmd.Parameters.AddWithValue("id", insumoId);
            var stockObj = await stockCmd.ExecuteScalarAsync();
            var stock = stockObj == null || stockObj is DBNull ? 0m : Convert.ToDecimal(stockObj);
            if (cantidad > stock)
                throw new InvalidOperationException($"Stock insuficiente: se requieren {cantidad:0.##} y solo hay {stock:0.##} disponibles.");
        }

        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO movimientos_kardex (granja_id, insumo_id, lote_id, tipo_movimiento, fecha_hora, cantidad, costo_unitario_usd, documento_referencia, proveedor, responsable_id)
            VALUES (@granja, @insumo, @lote, 'salida_tratamiento_sanitario', @fecha, @cant, @costo, @doc, 'Farmacia Sanitaria Granja', @uid);", conn);
        cmd.Parameters.AddWithValue("uid", CurrentUserIdDb);
        cmd.Parameters.AddWithValue("granja", granjaId);
        cmd.Parameters.AddWithValue("insumo", insumoId);
        cmd.Parameters.Add(new NpgsqlParameter("lote", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)loteId ?? DBNull.Value });
        cmd.Parameters.AddWithValue("fecha", fecha);
        cmd.Parameters.AddWithValue("cant", cantidad);
        cmd.Parameters.AddWithValue("costo", costoUnitarioUsd);
        cmd.Parameters.AddWithValue("doc", docReferencia);
        await cmd.ExecuteNonQueryAsync();
    }

    // Especial Veterinario: Aplicar medicamento con kit completo de insumos (jeringa, aguja, yodo, torunda)
    // Descuenta en Kardex (trigger resta inventario), registra auditoría clínica e imputa gasto a CC-SAN
    public async Task<bool> RegistrarAplicacionMedicaGastoAsync(
        Guid? loteId,
        string crotalCerda,
        string galponJaula,
        Guid insumoId,
        decimal dosis,
        string unidadMedida,
        decimal volumenFrascoInicial,
        DateTime fecha,
        string diagnostico,
        string viaAdministracion,
        bool incluyeJeringa,
        string tipoJeringa,
        bool incluyeAguja,
        string tipoAguja,
        bool incluyeYodo,
        decimal volumenYodoMl,
        bool incluyeTorunda,
        string veterinarioResponsable,
        string matriculaVeterinario)
    {
        await EnsureBaseEntitiesAsync();
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Obtener datos del medicamento
        decimal costoUnitarioMed;
        Guid granjaId;
        string nombreMedicamento;

        await using (var cmd = new NpgsqlCommand(@"
            SELECT costo_unitario_promedio_usd, granja_id, nombre
            FROM insumos_catalogo
            WHERE id = @id;", conn))
        {
            cmd.Parameters.AddWithValue("id", insumoId);
            await using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return false;
            costoUnitarioMed = reader.GetDecimal(0);
            granjaId = reader.GetGuid(1);
            nombreMedicamento = reader.GetString(2);
        }

        // Costo del fármaco
        decimal costoMedicinaUsd = Math.Round(dosis * costoUnitarioMed, 2);
        if (costoMedicinaUsd <= 0) costoMedicinaUsd = costoUnitarioMed;

        // Cálculo de saldo exacto del frasco
        decimal volInicial = volumenFrascoInicial > 0 ? volumenFrascoInicial : 100.0m;
        decimal volRestante = Math.Max(0m, volInicial - dosis);

        // 2. Obtener Centro de Costo de Sanidad (CC-SAN)
        Guid centroCostoSanId;
        await using (var cmd = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @granja AND codigo = 'CC-SAN' LIMIT 1;", conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            var res = await cmd.ExecuteScalarAsync();
            if (res == null) return false;
            centroCostoSanId = (Guid)res;
        }

        // Resolver lote si es nulo
        if (!loteId.HasValue)
        {
            await using var cmd = new NpgsqlCommand("SELECT id FROM lotes_produccion WHERE estado = 'activo' LIMIT 1;", conn);
            var res = await cmd.ExecuteScalarAsync();
            if (res != null) loteId = (Guid)res;
        }

        // 3. Registrar salida del medicamento en Kardex (el trigger 'trg_actualizar_stock_kardex' restará el stock de farmacia)
        string docMed = $"Tratamiento Clínico [{crotalCerda}] Frasco {volInicial:0}ml -> {volRestante:0}ml (-{dosis:0.#}{unidadMedida})";
        await InsertKardexSalidaAsync(conn, granjaId, insumoId, loteId, dosis, costoUnitarioMed, fecha, docMed, validarStock: true);

        // 4. Procesar y Descontar el Kit Clínico Descartable (Jeringa, Aguja, Yodo, Torunda)
        var kitItems = new List<string>();
        decimal costoKitTotal = 0m;

        // 4.1 Jeringa descartable
        if (incluyeJeringa)
        {
            var jeringaId = await GetInsumoIdBySkuAsync(conn, "MED-JER-05ML");
            if (jeringaId.HasValue)
            {
                await InsertKardexSalidaAsync(conn, granjaId, jeringaId.Value, loteId, 1m, 0.12m, fecha, $"Kit Descartable [{crotalCerda}] Jeringa {tipoJeringa}");
            }
            kitItems.Add($"Jeringa {tipoJeringa} (1 ud)");
            costoKitTotal += 0.12m;
        }

        // 4.2 Aguja hipodérmica
        if (incluyeAguja)
        {
            var agujaId = await GetInsumoIdBySkuAsync(conn, "MED-AGU-16G");
            if (agujaId.HasValue)
            {
                await InsertKardexSalidaAsync(conn, granjaId, agujaId.Value, loteId, 1m, 0.06m, fecha, $"Kit Descartable [{crotalCerda}] Aguja {tipoAguja}");
            }
            kitItems.Add($"Aguja {tipoAguja} (1 ud)");
            costoKitTotal += 0.06m;
        }

        // 4.3 Antiséptico Yodo Povidona
        if (incluyeYodo)
        {
            var yodoId = await GetInsumoIdBySkuAsync(conn, "MED-YOD-10");
            decimal cantYodo = volumenYodoMl > 0 ? volumenYodoMl : 5.0m;
            if (yodoId.HasValue)
            {
                await InsertKardexSalidaAsync(conn, granjaId, yodoId.Value, loteId, cantYodo, 0.015m, fecha, $"Asepsia Cutánea [{crotalCerda}] Yodo Povidona 10%");
            }
            kitItems.Add($"Yodo Povidona 10% ({cantYodo:0} ml)");
            costoKitTotal += Math.Round(cantYodo * 0.015m, 2);
        }

        // 4.4 Torunda de algodón / gasa
        if (incluyeTorunda)
        {
            var torundaId = await GetInsumoIdBySkuAsync(conn, "MED-TOR-ALG");
            if (torundaId.HasValue)
            {
                await InsertKardexSalidaAsync(conn, granjaId, torundaId.Value, loteId, 1m, 0.03m, fecha, $"Asepsia Inyección [{crotalCerda}] Torunda Algodón");
            }
            kitItems.Add("Torunda de Algodón (1 ud)");
            costoKitTotal += 0.03m;
        }

        decimal costoTotalTratamiento = costoMedicinaUsd + costoKitTotal;
        string insumosKitDetalle = kitItems.Count > 0 ? string.Join(", ", kitItems) : "Solo medicamento";

        // 5. Asentar Registro en Tabla de Auditoría Clínica Precisa
        // Si falla, toda la transacción se revierte (no se descuenta stock sin trazabilidad clínica)
        {
            string sqlInsertAudit = @"
                INSERT INTO registro_tratamientos_clinicos (
                    granja_id, lote_id, crotal_cerda, galpon_jaula, insumo_medicamento_id,
                    nombre_medicamento, dosis_aplicada, unidad_medida, frasco_volumen_inicial,
                    frasco_volumen_restante, insumos_kit_detalle, via_administracion,
                    diagnostico, veterinario_responsable, matricula_veterinario, costo_total_usd,
                    fecha_aplicacion
                ) VALUES (
                    @granja, @lote, @crotal, @galpon, @insumo,
                    @nombreMed, @dosis, @unidad, @volInicial,
                    @volRestante, @kitDetalle, @via,
                    @diag, @vet, @mat, @costoTotal,
                    @fecha
                );";
            await using var cmdAudit = new NpgsqlCommand(sqlInsertAudit, conn);
            cmdAudit.Parameters.AddWithValue("granja", granjaId);
            cmdAudit.Parameters.Add(new NpgsqlParameter("lote", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)loteId ?? DBNull.Value });
            cmdAudit.Parameters.AddWithValue("crotal", crotalCerda);
            cmdAudit.Parameters.AddWithValue("galpon", galponJaula);
            cmdAudit.Parameters.AddWithValue("insumo", insumoId);
            cmdAudit.Parameters.AddWithValue("nombreMed", nombreMedicamento);
            cmdAudit.Parameters.AddWithValue("dosis", dosis);
            cmdAudit.Parameters.AddWithValue("unidad", unidadMedida);
            cmdAudit.Parameters.AddWithValue("volInicial", volInicial);
            cmdAudit.Parameters.AddWithValue("volRestante", volRestante);
            cmdAudit.Parameters.AddWithValue("kitDetalle", insumosKitDetalle);
            cmdAudit.Parameters.AddWithValue("via", viaAdministracion);
            cmdAudit.Parameters.AddWithValue("diag", diagnostico);
            cmdAudit.Parameters.AddWithValue("vet", veterinarioResponsable);
            cmdAudit.Parameters.AddWithValue("mat", matriculaVeterinario);
            cmdAudit.Parameters.AddWithValue("costoTotal", costoTotalTratamiento);
            cmdAudit.Parameters.AddWithValue("fecha", fecha);
            await cmdAudit.ExecuteNonQueryAsync();
        }

        // 6. Asentar gasto unificado en gastos_operativos_transacciones
        string conceptoGasto = $"Tratamiento [{crotalCerda}]: {nombreMedicamento} ({dosis}{unidadMedida}, Frasco: {volInicial:0}ml -> {volRestante:0}ml) + Kit ({insumosKitDetalle}). MVZ: {veterinarioResponsable} ({matriculaVeterinario})".Trim();
        await using (var cmdGasto = new NpgsqlCommand(@"
            INSERT INTO gastos_operativos_transacciones (granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable, monto_usd, concepto_detalle, proveedor_factura, registrado_por_id)
            VALUES (@granja, @lote, @cc, 'gasto_operativo', @fecha, @monto, @concepto, 'Farmacia & Sanidad Veterinaria', @uid);", conn))
        {
            cmdGasto.Parameters.AddWithValue("uid", CurrentUserIdDb);
            cmdGasto.Parameters.AddWithValue("granja", granjaId);
            cmdGasto.Parameters.Add(new NpgsqlParameter("lote", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)loteId ?? DBNull.Value });
            cmdGasto.Parameters.AddWithValue("cc", centroCostoSanId);
            cmdGasto.Parameters.AddWithValue("fecha", fecha.Date);
            cmdGasto.Parameters.AddWithValue("monto", costoTotalTratamiento);
            cmdGasto.Parameters.AddWithValue("concepto", conceptoGasto);
            await cmdGasto.ExecuteNonQueryAsync();
        }

        // 7. Actualizar presupuestos_lote si hay lote asignado
        if (loteId.HasValue)
        {
            await using var cmdPres = new NpgsqlCommand(@"
                INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
                VALUES (@lote, @cc, 'Plan Vacunal & Sanidad', @monto, @monto, 0, 'optimo')
                ON CONFLICT (lote_id, centro_costo_id) DO UPDATE 
                SET monto_ejecutado_usd = presupuestos_lote.monto_ejecutado_usd + @monto,
                    updated_at = NOW();", conn);
            cmdPres.Parameters.AddWithValue("lote", loteId.Value);
            cmdPres.Parameters.AddWithValue("cc", centroCostoSanId);
            await cmdPres.ExecuteNonQueryAsync();
        }

        tx.Complete();
        InvalidarCachesOperativos();
        return true;
    }

    // Sobrecarga de compatibilidad anterior
    public Task<bool> RegistrarAplicacionMedicaGastoAsync(
        Guid? loteId,
        Guid? cerdaId,
        Guid insumoId,
        decimal dosis,
        string unidadMedida,
        DateTime fecha,
        string diagnostico,
        string viaAdministracion)
    {
        return RegistrarAplicacionMedicaGastoAsync(
            loteId,
            crotalCerda: "C-104",
            galponJaula: "Maternidad A - Jaula 12",
            insumoId: insumoId,
            dosis: dosis,
            unidadMedida: unidadMedida,
            volumenFrascoInicial: 100.0m,
            fecha: fecha,
            diagnostico: diagnostico,
            viaAdministracion: viaAdministracion,
            incluyeJeringa: true,
            tipoJeringa: "5 ml Descartable",
            incluyeAguja: true,
            tipoAguja: "16G x 1.5\"",
            incluyeYodo: true,
            volumenYodoMl: 5.0m,
            incluyeTorunda: true,
            veterinarioResponsable: "Dra. Sofía Valenzuela",
            matriculaVeterinario: "MVZ-9402");
    }

    // =========================================================================
    // 6. MOTOR DE SINCRONIZACIÓN DE CAMPO OUTBOX MÓVIL (ANDROID -> POSTGRESQL)
    //    - Idempotente por client_sync_id: un reenvío no duplica gastos ni descuentos de stock.
    //    - Nunca se confirma (savedIds) algo que no se registró de verdad; lo que no se pueda
    //      aplicar se devuelve en 'rechazados' con el motivo, para que la app lo muestre.
    //    - Los responsables salen del usuario autenticado (JWT), no de valores enviados por el cliente.
    // =========================================================================
    public async Task<List<string>> ProcesarBatchSyncMovilAsync(
        SyncBatchRequest batch,
        List<SyncRechazo>? rechazados = null,
        string? usuarioNombre = null,
        string? usuarioMatricula = null,
        string? usuarioRol = null)
    {
        await EnsureBaseEntitiesAsync();
        var savedIds = new List<string>();
        rechazados ??= new List<SyncRechazo>();
        if (batch == null) return savedIds;

        var rolEfectivo = ResolveRole(usuarioRol);
        bool esAdmin = rolEfectivo == AppRoles.Administrador;
        bool puedeVet = rolEfectivo is AppRoles.Administrador or AppRoles.Veterinario;
        bool puedeOp = rolEfectivo is AppRoles.Administrador or AppRoles.Operario;

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var fechaCliente = batch.ClientTimestamp > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(batch.ClientTimestamp)
            : DateTimeOffset.UtcNow;

        async Task<bool> YaProcesadoAsync(string id)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT 1 FROM sync_outbox_logs WHERE client_sync_id = @id AND estado_procesamiento = 'procesado' LIMIT 1;", conn);
            cmd.Parameters.AddWithValue("id", id);
            return await cmd.ExecuteScalarAsync() != null;
        }

        async Task AsentarAsync(string id, string entidad, object payload, string? error)
        {
            try
            {
                await using var cmd = new NpgsqlCommand(@"
                    INSERT INTO sync_outbox_logs (
                        client_sync_id, dispositivo_id, operario_id, entidad_tipo, operacion,
                        payload_json, fecha_cliente, estado_procesamiento, mensaje_error
                    ) VALUES (
                        @id, @disp, @op, @ent, 'INSERT', @payload::jsonb, @fc, @estado, @err
                    ) ON CONFLICT (client_sync_id) DO UPDATE
                      SET fecha_servidor = NOW(),
                          estado_procesamiento = EXCLUDED.estado_procesamiento,
                          mensaje_error = EXCLUDED.mensaje_error;", conn);
                cmd.Parameters.AddWithValue("id", id);
                cmd.Parameters.AddWithValue("disp", (object?)batch.DeviceId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("op", CurrentUserIdDb);
                cmd.Parameters.AddWithValue("ent", entidad);
                cmd.Parameters.AddWithValue("payload", System.Text.Json.JsonSerializer.Serialize(payload));
                cmd.Parameters.AddWithValue("fc", fechaCliente);
                cmd.Parameters.AddWithValue("estado", error == null ? "procesado" : "rechazado");
                cmd.Parameters.AddWithValue("err", (object?)error ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "No se pudo asentar el log de sincronización {Id}", id);
            }
        }

        // Ejecuta una operación de negocio y traduce el resultado a confirmado/rechazado
        async Task ProcesarAsync(string id, string entidad, object payload, Func<Task<string?>> operacion)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                rechazados.Add(new SyncRechazo(id ?? "", entidad, "Registro sin identificador."));
                return;
            }
            try
            {
                if (await YaProcesadoAsync(id)) { savedIds.Add(id); return; }

                var error = await operacion();
                await AsentarAsync(id, entidad, payload, error);
                if (error == null) savedIds.Add(id);
                else rechazados.Add(new SyncRechazo(id, entidad, error));
            }
            catch (InvalidOperationException ex)
            {
                // Regla de negocio (p. ej. stock insuficiente): no tiene sentido reintentar tal cual
                await AsentarAsync(id, entidad, payload, ex.Message);
                rechazados.Add(new SyncRechazo(id, entidad, ex.Message));
            }
            catch (Exception ex)
            {
                // Falla técnica: no se confirma ni se rechaza; la app reintentará
                _logger.LogWarning(ex, "Error técnico sincronizando {Entidad} {Id} desde la app", entidad, id);
            }
        }

        // 1. Tratamientos médicos (permitido para Veterinario, Operario y Administrador; costos ocultos a no-Admin)
        foreach (var t in batch.Tratamientos)
        {
            await ProcesarAsync(t.Id, "TRATAMIENTO", t, async () =>
            {
                if (string.IsNullOrWhiteSpace(t.Crotal)) return "Falta el crotal del animal tratado.";
                if (string.IsNullOrWhiteSpace(t.Medicamento)) return "Falta el medicamento.";
                if (t.Dosis <= 0) return "La dosis debe ser mayor que cero.";

                Guid? insumoId = null;
                await using (var cmdFind = new NpgsqlCommand(@"
                    SELECT id FROM insumos_catalogo
                    WHERE (nombre ILIKE @nombre OR codigo_sku ILIKE @sku) AND activo = true
                    ORDER BY (lower(nombre) = lower(@exacto)) DESC, nombre
                    LIMIT 1;", conn))
                {
                    cmdFind.Parameters.AddWithValue("nombre", $"%{t.Medicamento.Trim()}%");
                    cmdFind.Parameters.AddWithValue("sku", $"%{t.Medicamento.Trim()}%");
                    cmdFind.Parameters.AddWithValue("exacto", t.Medicamento.Trim());
                    var res = await cmdFind.ExecuteScalarAsync();
                    if (res != null) insumoId = (Guid)res;
                }
                if (!insumoId.HasValue) return $"El medicamento '{t.Medicamento}' no existe en el catálogo de insumos.";

                bool sinDetalle = t.InsumosUtilizados.Count == 0;
                bool Usa(params string[] claves) => sinDetalle || t.InsumosUtilizados.Any(i => claves.Any(c => i.Contains(c, StringComparison.OrdinalIgnoreCase)));

                var ok = await RegistrarAplicacionMedicaGastoAsync(
                    loteId: null,
                    crotalCerda: t.Crotal.Trim(),
                    galponJaula: t.GalponJaula ?? "",
                    insumoId: insumoId.Value,
                    dosis: t.Dosis,
                    unidadMedida: string.IsNullOrWhiteSpace(t.Unidad) ? "ml" : t.Unidad,
                    volumenFrascoInicial: t.VolumenFrascoInicial,
                    fecha: FechaDeCliente(t.FechaAplicacion),
                    diagnostico: string.IsNullOrWhiteSpace(t.Diagnostico) ? "Tratamiento sanitario de campo" : t.Diagnostico,
                    viaAdministracion: string.IsNullOrWhiteSpace(t.ViaAdministracion) ? "Intramuscular (IM)" : t.ViaAdministracion,
                    incluyeJeringa: Usa("Jeringa"),
                    tipoJeringa: "5 ml Descartable",
                    incluyeAguja: Usa("Aguja"),
                    tipoAguja: "16G x 1.5\"",
                    incluyeYodo: Usa("Yodo"),
                    volumenYodoMl: 5.0m,
                    incluyeTorunda: Usa("Torunda", "Algodón"),
                    veterinarioResponsable: !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre! : (t.VeterinarioResponsable ?? ""),
                    matriculaVeterinario: !string.IsNullOrWhiteSpace(usuarioMatricula) ? usuarioMatricula! : (t.MatriculaVeterinario ?? ""));
                return ok ? null : "No se pudo registrar la aplicación (centro de costo o insumo no disponible).";
            });
        }

        // 2. Eventos reproductivos (SERVICIO_IA / MONTA, PARTO y DESTETE)
        foreach (var ev in batch.EventosReproductivos)
        {
            await ProcesarAsync(ev.Id, "EVENTO_REPRODUCTIVO", ev, async () =>
            {
                if (!puedeVet) return "Acceso denegado: los eventos reproductivos (IA, Parto, Destete) requieren perfil Veterinario o Administrador.";
                if (string.IsNullOrWhiteSpace(ev.CrotalCerda)) return "Falta la caravana de la cerda.";

                var tipoUpper = (ev.TipoEvento ?? "").Trim().ToUpperInvariant();
                if (tipoUpper is "SERVICIO_IA" or "INSEMINACION" or "MONTA")
                {
                    Guid? verracoId = null;
                    if (!string.IsNullOrWhiteSpace(ev.VerracoCodigo))
                    {
                        await using var cmdV = new NpgsqlCommand(
                            "SELECT id FROM verracos_semen WHERE activo = true AND (codigo ILIKE @v OR nombre ILIKE @v) LIMIT 1;", conn);
                        cmdV.Parameters.AddWithValue("v", $"%{ev.VerracoCodigo.Trim()}%");
                        var rV = await cmdV.ExecuteScalarAsync();
                        if (rV != null) verracoId = (Guid)rV;
                    }

                    var tecnica = string.IsNullOrWhiteSpace(ev.TecnicaIa) ? "Post-cervical" : ev.TecnicaIa.Trim();
                    var turno = string.IsNullOrWhiteSpace(ev.TurnoIa) ? "AM" : ev.TurnoIa.Trim();
                    var okIa = await RegistrarServicioIaAsync(
                        caravana: ev.CrotalCerda.Trim(),
                        verracoId: verracoId,
                        tecnica: tecnica,
                        turno: turno,
                        fecha: FechaDeCliente(ev.FechaEvento));
                    return okIa ? null : $"La cerda '{ev.CrotalCerda}' no existe en el plantel activo.";
                }

                Guid? cerdaId = null;
                string jaula = "";
                await using (var cmdCerda = new NpgsqlCommand(
                    "SELECT id, COALESCE(jaula_numero, '') FROM cerdas_reproductoras WHERE caravana = @caravana LIMIT 1;", conn))
                {
                    cmdCerda.Parameters.AddWithValue("caravana", ev.CrotalCerda.Trim());
                    await using var r = await cmdCerda.ExecuteReaderAsync();
                    if (await r.ReadAsync()) { cerdaId = r.GetGuid(0); jaula = r.GetString(1); }
                }
                if (!cerdaId.HasValue) return $"La cerda '{ev.CrotalCerda}' no existe en el servidor.";

                decimal bcs = ev.CondicionCorporal > 0 ? Math.Clamp(ev.CondicionCorporal, 1.0m, 5.0m) : 3.0m;

                if (tipoUpper == "DESTETE")
                {
                    int destetados = ev.LechonesDestetados > 0 ? ev.LechonesDestetados : ev.LechonesVivos;
                    if (destetados <= 0 || ev.PesoCamadaKg < 0)
                        return "El destete debe registrar al menos un lechón destetado y peso válido.";

                    var fechaDestete = FechaDeCliente(ev.FechaEvento);

                    // Buscar último parto de la cerda para vincular el destete si existe
                    Guid? partoId = null;
                    DateTime? fechaParto = null;
                    await using (var cmdP = new NpgsqlCommand(
                        "SELECT id, fecha_hora_parto FROM partos WHERE cerda_id = @cerda ORDER BY fecha_hora_parto DESC LIMIT 1;", conn))
                    {
                        cmdP.Parameters.AddWithValue("cerda", cerdaId.Value);
                        await using var rP = await cmdP.ExecuteReaderAsync();
                        if (await rP.ReadAsync())
                        {
                            partoId = rP.GetGuid(0);
                            if (!rP.IsDBNull(1)) fechaParto = rP.GetDateTime(1);
                        }
                    }

                    if (partoId.HasValue)
                    {
                        int diasLactancia = fechaParto.HasValue
                            ? Math.Max(1, (int)(fechaDestete.Date - fechaParto.Value.Date).TotalDays)
                            : 21;
                        decimal pesoProm = destetados > 0 ? Math.Round(ev.PesoCamadaKg / destetados, 2) : 0m;

                        await using var cmdDest = new NpgsqlCommand(@"
                            INSERT INTO destetes (parto_id, cerda_id, fecha_destete, dias_lactancia, lechones_destetados, peso_total_destete_kg, peso_promedio_destete_kg, condicion_corporal_cerda)
                            VALUES (@parto, @cerda, @fecha, @dias, @destetados, @peso, @pesoProm, @bcs);", conn);
                        cmdDest.Parameters.AddWithValue("parto", partoId.Value);
                        cmdDest.Parameters.AddWithValue("cerda", cerdaId.Value);
                        cmdDest.Parameters.AddWithValue("fecha", fechaDestete.Date);
                        cmdDest.Parameters.AddWithValue("dias", diasLactancia);
                        cmdDest.Parameters.AddWithValue("destetados", destetados);
                        cmdDest.Parameters.AddWithValue("peso", ev.PesoCamadaKg);
                        cmdDest.Parameters.AddWithValue("pesoProm", pesoProm);
                        cmdDest.Parameters.AddWithValue("bcs", bcs);
                        await cmdDest.ExecuteNonQueryAsync();
                    }

                    await using (var cmdUpdCerda = new NpgsqlCommand(@"
                        UPDATE cerdas_reproductoras
                        SET estado_fisiologico = 'vacia_espera_celo',
                            estatus_sanitario = CASE WHEN @obs THEN 'En observación post-destete' ELSE COALESCE(estatus_sanitario, 'optimo') END,
                            updated_at = NOW()
                        WHERE id = @cerda;", conn))
                    {
                        cmdUpdCerda.Parameters.AddWithValue("cerda", cerdaId.Value);
                        cmdUpdCerda.Parameters.AddWithValue("obs", ev.MadreEnObservacion);
                        await cmdUpdCerda.ExecuteNonQueryAsync();
                    }

                    return null;
                }

                if (tipoUpper != "PARTO")
                    return $"El servidor aún no registra eventos de tipo '{ev.TipoEvento}'.";

                int total = ev.LechonesVivos + ev.LechonesMuertos + ev.Momificados;
                if (ev.LechonesVivos < 0 || ev.LechonesMuertos < 0 || ev.Momificados < 0 || ev.PesoCamadaKg < 0)
                    return "Los valores del parto no pueden ser negativos.";
                if (total == 0) return "El parto debe registrar al menos un nacido.";

                await RegistrarPartoAsync(
                    cerdaId: cerdaId.Value,
                    totalNacidos: total,
                    nacidosVivos: ev.LechonesVivos,
                    nacidosMuertos: ev.LechonesMuertos,
                    momias: ev.Momificados,
                    pesoTotalCamadaKg: ev.PesoCamadaKg,
                    jaulaMaternidad: jaula,
                    asistenciaObstetrica: (ev.TipoAsistencia ?? "").Contains("Asistido", StringComparison.OrdinalIgnoreCase)
                                          || (ev.TipoAsistencia ?? "").Contains("Distocico", StringComparison.OrdinalIgnoreCase),
                    condicionCorporal: bcs,
                    duracionMinutos: 0,
                    observaciones: $"Registrado desde la app móvil. Asistencia: {ev.TipoAsistencia}. Oxitocina: {(ev.OxitocinaAplicada ? "sí" : "no")}.",
                    fechaHora: FechaDeCliente(ev.FechaEvento));
                return null;
            });
        }

        // 3. Consumos de alimento
        foreach (var c in batch.ConsumosAlimento)
        {
            await ProcesarAsync(c.Id, "CONSUMO_ALIMENTO", c, async () =>
            {
                if (!puedeOp) return "Acceso denegado: solo el Operario o Administrador puede registrar suministros de alimento.";
                // La app envía cantidadKg / loteNombre / tipoAlimento (o mezcla de 2+ alimentos); se aceptan ambos nombres
                var cant = c.Cantidad > 0 ? c.Cantidad : c.CantidadKg;
                var loteCod = !string.IsNullOrWhiteSpace(c.LoteCodigo) ? c.LoteCodigo : c.LoteNombre;
                var insumoNom = !string.IsNullOrWhiteSpace(c.Insumo) ? c.Insumo : c.TipoAlimento;
                var tieneMezcla = c.ComponentesMezcla != null && c.ComponentesMezcla.Count > 0;
                if (string.IsNullOrWhiteSpace(loteCod)) return "Falta el lote.";
                if (!tieneMezcla && cant <= 0) return "La cantidad debe ser mayor que cero.";
                if (!tieneMezcla && string.IsNullOrWhiteSpace(insumoNom)) return "Falta el alimento.";

                Guid? loteId = null;
                await using (var cmdLote = new NpgsqlCommand("SELECT id FROM lotes_produccion WHERE codigo_lote = @cod LIMIT 1;", conn))
                {
                    cmdLote.Parameters.AddWithValue("cod", loteCod.Trim());
                    var res = await cmdLote.ExecuteScalarAsync();
                    if (res != null) loteId = (Guid)res;
                }
                if (!loteId.HasValue) return $"El lote '{loteCod}' no existe en el servidor.";

                async Task<(Guid? InsumoId, string? Error)> ResolverInsumoAlimentoAsync(string nombreSku)
                {
                    await using var cmdInsumo = new NpgsqlCommand(@"
                        SELECT i.id FROM insumos_catalogo i
                        JOIN categorias_insumos cat ON i.categoria_id = cat.id
                        WHERE (i.nombre ILIKE @nombre OR i.codigo_sku ILIKE @sku) AND i.activo = true
                          AND cat.codigo IN ('ALIM', 'MP', 'PRE')
                        ORDER BY (lower(i.nombre) = lower(@exacto)) DESC, i.nombre
                        LIMIT 1;", conn);
                    cmdInsumo.Parameters.AddWithValue("nombre", $"%{nombreSku.Trim()}%");
                    cmdInsumo.Parameters.AddWithValue("sku", $"%{nombreSku.Trim()}%");
                    cmdInsumo.Parameters.AddWithValue("exacto", nombreSku.Trim());
                    var res = await cmdInsumo.ExecuteScalarAsync();
                    return res != null
                        ? ((Guid)res, null)
                        : (null, $"El alimento '{nombreSku}' no existe en el catálogo de insumos.");
                }

                async Task<Guid?> ResolverSiloAsync(string? siloCod)
                {
                    if (string.IsNullOrWhiteSpace(siloCod)) return null;
                    await using var cmdSilo = new NpgsqlCommand("SELECT id FROM silos_depositos WHERE codigo ILIKE @cod OR nombre ILIKE @nom LIMIT 1;", conn);
                    cmdSilo.Parameters.AddWithValue("cod", siloCod.Trim());
                    cmdSilo.Parameters.AddWithValue("nom", $"%{siloCod.Trim()}%");
                    var rs = await cmdSilo.ExecuteScalarAsync();
                    return rs != null ? (Guid)rs : null;
                }

                var horarioInfo = string.IsNullOrWhiteSpace(c.HorarioToma) ? "" : $" [Toma: {c.HorarioToma.Trim()}]";
                var opNom = !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : c.Operario;
                var fechaReg = FechaDeCliente(c.FechaRegistro);

                if (tieneMezcla)
                {
                    var validos = c.ComponentesMezcla!
                        .Select(m => new
                        {
                            Nombre = !string.IsNullOrWhiteSpace(m.Insumo) ? m.Insumo : m.TipoAlimento,
                            Cant = m.CantidadKg > 0 ? m.CantidadKg : m.Cantidad,
                            Unidad = m.CantidadKg > 0 ? "Kg" : (string.IsNullOrWhiteSpace(m.Unidad) ? "Kg" : m.Unidad),
                            Silo = string.IsNullOrWhiteSpace(m.SiloCodigo) ? c.SiloCodigo : m.SiloCodigo
                        })
                        .Where(m => !string.IsNullOrWhiteSpace(m.Nombre) && m.Cant > 0)
                        .ToList();

                    if (validos.Count == 0)
                        return "La mezcla de alimentos no contiene ingredientes válidos con cantidad mayor a cero.";

                    var resueltos = new List<(Guid InsumoId, decimal Cant, string Unidad, Guid? SiloId)>();
                    foreach (var comp in validos)
                    {
                        var (insId, err) = await ResolverInsumoAlimentoAsync(comp.Nombre);
                        if (!insId.HasValue) return err!;
                        var sId = await ResolverSiloAsync(comp.Silo);
                        resueltos.Add((insId.Value, comp.Cant, comp.Unidad, sId));
                    }

                    for (int idx = 0; idx < resueltos.Count; idx++)
                    {
                        var item = resueltos[idx];
                        var okComp = await RegistrarConsumoAlimentoGastoAsync(
                            loteId: loteId.Value,
                            insumoId: item.InsumoId,
                            cantidad: item.Cant,
                            unidadMedida: item.Unidad,
                            fecha: fechaReg,
                            observaciones: $"[Mezcla {idx + 1}/{resueltos.Count}] Reporte móvil de {opNom}{horarioInfo}",
                            siloOverrideId: item.SiloId);
                        if (!okComp)
                            return $"No se pudo registrar el componente #{idx + 1} de la mezcla.";
                    }
                    return null;
                }

                var (singleInsId, singleErr) = await ResolverInsumoAlimentoAsync(insumoNom);
                if (!singleInsId.HasValue) return singleErr!;
                var siloOverrideId = await ResolverSiloAsync(c.SiloCodigo);

                var ok = await RegistrarConsumoAlimentoGastoAsync(
                    loteId: loteId.Value,
                    insumoId: singleInsId.Value,
                    cantidad: cant,
                    unidadMedida: string.IsNullOrWhiteSpace(c.Unidad) ? "Kg" : c.Unidad,
                    fecha: fechaReg,
                    observaciones: $"Reporte móvil de {opNom}{horarioInfo}",
                    siloOverrideId: siloOverrideId);
                return ok ? null : "No se pudo registrar el consumo (insumo o centro de costo no disponible).";
            });
        }

        // 4. Bajas / Mortalidad de campo reportadas desde móvil (permitido a personal de campo)
        if (batch.BajasMortalidad != null)
        {
            foreach (var b in batch.BajasMortalidad)
            {
                await ProcesarAsync(b.Id, "BAJA_MORTALIDAD", b, async () =>
                {
                    if (string.IsNullOrWhiteSpace(b.Crotal)) return "Falta la caravana/crotal del animal.";
                    if (string.IsNullOrWhiteSpace(b.CausaMuerte)) return "Falta la causa clínica de muerte.";

                    await RegistrarBajaMortalidadAsync(new BajaMortalidadInputModel
                    {
                        Crotal = b.Crotal.Trim(),
                        LoteCodigo = b.LoteCodigo,
                        GalponNombre = !string.IsNullOrWhiteSpace(b.Galpon) ? b.Galpon : b.GalponLote,
                        CausaMuerte = b.CausaMuerte,
                        PesoKg = b.PesoKg,
                        EtapaZootecnica = !string.IsNullOrWhiteSpace(b.EtapaZootecnica) ? b.EtapaZootecnica : (string.IsNullOrWhiteSpace(b.Etapa) ? "Maternidad" : b.Etapa),
                        NecropsiaRealizada = b.Necropsia || b.NecropsiaRealizada == true,
                        HallazgosNecropsia = !string.IsNullOrWhiteSpace(b.Hallazgos) ? b.Hallazgos : b.HallazgosNecropsia,
                        RegistradoPor = !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : (b.RegistradoPor ?? "Operario Móvil"),
                        Observaciones = b.Observaciones,
                        FechaBaja = b.FechaBaja > 0 ? FechaDeCliente(b.FechaBaja) : null
                    });
                    return null;
                });
            }
        }

        // 5. Estado de Tareas cumplidas en campo
        if (batch.TareasEstado != null)
        {
            foreach (var te in batch.TareasEstado)
            {
                await ProcesarAsync(string.IsNullOrWhiteSpace(te.SyncId) ? te.Id : te.SyncId, "TAREA_ESTADO", te, async () =>
                {
                    if (Guid.TryParse(te.Id, out var tid))
                    {
                        if (rolEfectivo == AppRoles.Operario)
                        {
                            await using var cmdChkT = new NpgsqlCommand(
                                "SELECT COALESCE(asignado_a_rol, ''), COALESCE(asignado_a_nombre, '') FROM tareas_actividades_granja WHERE id = @tid LIMIT 1;", conn);
                            cmdChkT.Parameters.AddWithValue("tid", tid);
                            await using var rChkT = await cmdChkT.ExecuteReaderAsync();
                            if (await rChkT.ReadAsync())
                            {
                                var aRol = rChkT.GetString(0);
                                var aNom = rChkT.GetString(1);
                                bool asignadaAUser = !string.IsNullOrWhiteSpace(usuarioNombre)
                                    && aNom.Contains(usuarioNombre.Trim(), StringComparison.OrdinalIgnoreCase);
                                bool esTareaOtroRol = !asignadaAUser && (
                                    aRol.Contains("Veterinario", StringComparison.OrdinalIgnoreCase)
                                    || aRol.Contains("Administrador", StringComparison.OrdinalIgnoreCase));
                                if (esTareaOtroRol)
                                    return "Acceso denegado: esta tarea corresponde al perfil clínico o administrativo.";
                            }
                        }

                        var ok = await ActualizarEstadoTareaAsync(
                            tid,
                            te.Completada ? "completada" : (string.IsNullOrWhiteSpace(te.Estado) ? "completada" : te.Estado),
                            te.Observaciones,
                            !string.IsNullOrWhiteSpace(usuarioNombre) ? usuarioNombre : te.CompletadoPor);
                        return ok ? null : "No se encontró la tarea en el servidor.";
                    }
                    return "Identificador de tarea no válido.";
                });
            }
        }

        // 6. Labores de campo (sin monto explícito -> imputación estándar CC-NOM + bitácora) y gastos operativos
        if (batch.OperacionesGasto != null)
        {
            const decimal TarifaJornalEstandarNio = 320.00m; // C$ 320 / jornal 8h en granja pequeña
            const decimal TasaCambioOficial = 36.80m;

            foreach (var g in batch.OperacionesGasto)
            {
                var entidadTag = g.EsEdicion ? "OPERACION_GASTO_EDIT" : "OPERACION_GASTO";
                if (g.EsEdicion)
                {
                    if (string.IsNullOrWhiteSpace(g.Id))
                    {
                        rechazados.Add(new SyncRechazo("", entidadTag, "Registro sin identificador."));
                        continue;
                    }
                    if (!esAdmin)
                    {
                        const string msgDenegado = "Acceso denegado: solo el Administrador puede editar labores o registros.";
                        await AsentarAsync($"{g.Id}:edit:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}", entidadTag, g, msgDenegado);
                        rechazados.Add(new SyncRechazo(g.Id, entidadTag, msgDenegado));
                        continue;
                    }

                    Guid? existingTxId = null;
                    await using (var cmdFind = new NpgsqlCommand(
                        "SELECT id FROM gastos_operativos_transacciones WHERE client_sync_id = @cid ORDER BY created_at DESC LIMIT 1;", conn))
                    {
                        cmdFind.Parameters.AddWithValue("cid", g.Id);
                        var resFind = await cmdFind.ExecuteScalarAsync();
                        if (resFind is Guid gid) existingTxId = gid;
                    }

                    if (existingTxId.HasValue)
                    {
                        var granjaEd = Guid.Parse("a0000000-0000-0000-0000-000000000001");
                        bool esLabEd = string.Equals(g.TipoRegistro, "LABOR_CAMPO", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(g.TipoRegistro, "MANO_OBRA", StringComparison.OrdinalIgnoreCase);
                        bool esIncEd = string.Equals(g.TipoRegistro, "INCIDENTE_CAMPO", StringComparison.OrdinalIgnoreCase);
                        var catEd = esLabEd && string.IsNullOrWhiteSpace(g.Categoria) ? "Mano de Obra" : g.Categoria;
                        var ccCodEd = esLabEd ? "CC-NOM" : (esIncEd ? "CC-SAN" : CentroCostoPorCategoria(catEd));
                        Guid? ccIdEd = null;
                        await using (var cmdCcEd = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @granja AND codigo = @cod LIMIT 1;", conn))
                        {
                            cmdCcEd.Parameters.AddWithValue("granja", granjaEd);
                            cmdCcEd.Parameters.AddWithValue("cod", ccCodEd);
                            var rCc = await cmdCcEd.ExecuteScalarAsync();
                            if (rCc is Guid gCc) ccIdEd = gCc;
                        }
                        if (!ccIdEd.HasValue)
                        {
                            await using var cmdCcFb = new NpgsqlCommand("SELECT id FROM centros_costo LIMIT 1;", conn);
                            var rFb = await cmdCcFb.ExecuteScalarAsync();
                            if (rFb is Guid gFb) ccIdEd = gFb;
                        }

                        decimal montoEdNio = g.MontoCordobas > 0 ? g.MontoCordobas : (g.MontoDolares > 0 ? Math.Round(g.MontoDolares * TasaCambioOficial, 2) : 0m);
                        decimal montoEdUsd = g.MontoDolares > 0 ? g.MontoDolares : Math.Round(montoEdNio / TasaCambioOficial, 2);
                        var respEd = !string.IsNullOrWhiteSpace(g.ResponsableNombre) ? g.ResponsableNombre.Trim() : (usuarioNombre ?? "Administrador");
                        var etqEd = esIncEd ? "Incidente" : (esLabEd ? "Labor de Campo" : (string.Equals(g.NaturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase) ? "Fijo" : "Variable"));
                        var extraLimpEd = new List<string>();
                        if (g.DuracionMinutos > 0) extraLimpEd.Add($"Tiempo: {g.DuracionMinutos} min");
                        if (g.HuboDesperdicioAlimento || g.CantidadDesperdicioKg > 0) extraLimpEd.Add($"Desperdicio: {g.CantidadDesperdicioKg:0.##} kg");
                        if (!string.IsNullOrWhiteSpace(g.CompuestosLimpieza)) extraLimpEd.Add($"Compuestos: {g.CompuestosLimpieza.Trim()}");
                        var extraLimpEdTxt = extraLimpEd.Count > 0 ? $" · [{string.Join(" · ", extraLimpEd)}]" : "";
                        var detEd = $"[{etqEd} · {(!string.IsNullOrWhiteSpace(g.CategoriaContable) ? g.CategoriaContable.Trim() : catEd)}] {g.Concepto.Trim()}"
                            + (string.IsNullOrWhiteSpace(g.GalponLote) ? "" : $" · {g.GalponLote.Trim()}")
                            + (g.HorasOJornal > 0 && esLabEd ? $" · {g.HorasOJornal:0.##} jornal(es)" : "")
                            + extraLimpEdTxt
                            + (montoEdNio > 0 ? $" · C$ {montoEdNio:N2}" : "")
                            + (string.IsNullOrWhiteSpace(g.Observaciones) ? "" : $". {g.Observaciones.Trim()}")
                            + $" (Resp.: {respEd})";

                        var (okEd, msgEd) = await ActualizarGastoOperativoAsync(
                            existingTxId.Value,
                            null,
                            ccIdEd ?? Guid.Empty,
                            FechaDeCliente(g.FechaRegistro),
                            montoEdUsd,
                            "USD",
                            detEd,
                            string.IsNullOrWhiteSpace(g.NumeroComprobante) ? (esLabEd ? "Jornada Móvil" : "Gasto de campo") : g.NumeroComprobante.Trim(),
                            g.NaturalezaGasto,
                            string.IsNullOrWhiteSpace(g.CategoriaContable) ? catEd : g.CategoriaContable,
                            g.EsPlanificado,
                            g.NumeroComprobante);
                        if (okEd)
                        {
                            await using (var cmdLimpEd = new NpgsqlCommand(@"
                                UPDATE gastos_operativos_transacciones
                                SET duracion_minutos = @dmin,
                                    desperdicio_alimento_kg = @desp,
                                    compuestos_limpieza = @comp
                                WHERE id = @tid;", conn))
                            {
                                cmdLimpEd.Parameters.AddWithValue("tid", existingTxId.Value);
                                cmdLimpEd.Parameters.Add(new NpgsqlParameter("dmin", NpgsqlTypes.NpgsqlDbType.Integer) { Value = g.DuracionMinutos > 0 ? (object)g.DuracionMinutos : DBNull.Value });
                                cmdLimpEd.Parameters.Add(new NpgsqlParameter("desp", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (g.HuboDesperdicioAlimento || g.CantidadDesperdicioKg > 0) ? (object)g.CantidadDesperdicioKg : DBNull.Value });
                                cmdLimpEd.Parameters.AddWithValue("comp", string.IsNullOrWhiteSpace(g.CompuestosLimpieza) ? (object)DBNull.Value : g.CompuestosLimpieza.Trim());
                                await cmdLimpEd.ExecuteNonQueryAsync();
                            }
                            if (Guid.TryParse(g.Id, out var tGuid))
                            {
                                await using var cmdUpdT = new NpgsqlCommand(@"
                                    UPDATE tareas_actividades_granja
                                    SET titulo = @tit, descripcion = @desc, galpon_nombre = @galp, asignado_a_nombre = @asig, observaciones = @obs
                                    WHERE id = @tid;", conn);
                                cmdUpdT.Parameters.AddWithValue("tid", tGuid);
                                cmdUpdT.Parameters.AddWithValue("tit", $"Labor: {g.Concepto.Trim()}");
                                cmdUpdT.Parameters.AddWithValue("desc", detEd);
                                cmdUpdT.Parameters.AddWithValue("galp", string.IsNullOrWhiteSpace(g.GalponLote) ? (object)DBNull.Value : g.GalponLote.Trim());
                                cmdUpdT.Parameters.AddWithValue("asig", respEd);
                                cmdUpdT.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(g.Observaciones) ? (object)DBNull.Value : g.Observaciones.Trim());
                                await cmdUpdT.ExecuteNonQueryAsync();
                            }
                            await AsentarAsync(g.Id, entidadTag, g, null);
                            savedIds.Add(g.Id);
                        }
                        else
                        {
                            await AsentarAsync($"{g.Id}:edit", entidadTag, g, msgEd);
                            rechazados.Add(new SyncRechazo(g.Id, entidadTag, msgEd));
                        }
                        continue;
                    }
                    // Si nunca existió antes en BD, caerá al flujo de inserción normal abajo.
                }

                await ProcesarAsync(g.Id, "OPERACION_GASTO", g, async () =>
                {
                    if (string.IsNullOrWhiteSpace(g.Concepto)) return "Falta el concepto de la labor, incidente o gasto.";

                    bool esIncidente = string.Equals(g.TipoRegistro, "INCIDENTE_CAMPO", StringComparison.OrdinalIgnoreCase);
                    bool esLabor = string.Equals(g.TipoRegistro, "LABOR_CAMPO", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(g.TipoRegistro, "MANO_OBRA", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(g.Categoria, "Mano de Obra", StringComparison.OrdinalIgnoreCase);

                    if (!esLabor && !esIncidente && !esAdmin)
                        return "Acceso denegado: el registro de gastos financieros directos es exclusivo del Administrador.";

                    decimal tarifaLaborNio = TarifaJornalEstandarNio;
                    if (esLabor && !esAdmin)
                    {
                        await using var cmdTar = new NpgsqlCommand(@"
                            SELECT tarifa_referencia_nio, COALESCE(rol_sugerido, 'Operario')
                            FROM catalogo_labores_campo
                            WHERE activo = TRUE AND lower(nombre) = lower(@nom)
                            LIMIT 1;", conn);
                        cmdTar.Parameters.AddWithValue("nom", g.Concepto.Trim());
                        await using var rTar = await cmdTar.ExecuteReaderAsync();
                        if (await rTar.ReadAsync())
                        {
                            var rolSug = rTar.GetString(1);
                            if (rolEfectivo == AppRoles.Operario && rolSug.Contains("Veterinario", StringComparison.OrdinalIgnoreCase))
                                return "Acceso denegado: esta labor está asignada exclusivamente al perfil Veterinario.";
                            var tDb = rTar.GetDecimal(0);
                            if (tDb > 0) tarifaLaborNio = tDb;
                        }
                    }

                    decimal factorJornal = g.HorasOJornal > 0 ? g.HorasOJornal : 1.0m;
                    decimal montoCordobasInput = esAdmin ? g.MontoCordobas : 0m;
                    decimal montoDolaresInput = esAdmin ? g.MontoDolares : 0m;
                    decimal montoNioEfectivo = esIncidente
                        ? 0m
                        : (montoCordobasInput > 0
                            ? montoCordobasInput
                            : (montoDolaresInput > 0
                                ? Math.Round(montoDolaresInput * TasaCambioOficial, 2)
                                : (esLabor ? Math.Round(tarifaLaborNio * factorJornal, 2) : 0m)));

                    decimal montoUsdEfectivo = esIncidente
                        ? 0m
                        : (montoDolaresInput > 0
                            ? montoDolaresInput
                            : (montoNioEfectivo > 0 ? Math.Round(montoNioEfectivo / TasaCambioOficial, 2) : 0m));

                    if (!esLabor && !esIncidente && montoUsdEfectivo <= 0)
                        return "El monto en dólares o córdobas debe ser mayor que cero.";

                    var granjaGasto = Guid.Parse("a0000000-0000-0000-0000-000000000001");
                    var categoriaEfectiva = esIncidente
                        ? (string.IsNullOrWhiteSpace(g.Categoria) ? "Incidente de Campo" : g.Categoria)
                        : (esLabor && string.IsNullOrWhiteSpace(g.Categoria) ? "Mano de Obra" : g.Categoria);
                    var codigoCc = esIncidente ? "CC-SAN" : (esLabor ? "CC-NOM" : CentroCostoPorCategoria(categoriaEfectiva));
                    Guid? ccId = null;
                    await using (var cmdCc = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @granja AND codigo = @cod LIMIT 1;", conn))
                    {
                        cmdCc.Parameters.AddWithValue("granja", granjaGasto);
                        cmdCc.Parameters.AddWithValue("cod", codigoCc);
                        var res = await cmdCc.ExecuteScalarAsync();
                        if (res != null) ccId = (Guid)res;
                    }
                    if (!ccId.HasValue) return $"El centro de costo '{codigoCc}' no existe en el servidor.";

                    // Resolver lote_id si GalponLote trae el código de lote o el nombre del galpón con lote activo (a menos que sea Granja General)
                    Guid? loteId = null;
                    string? loteCodigoResuelto = null;
                    if (!g.AplicarGranjaGeneral && !string.IsNullOrWhiteSpace(g.GalponLote)
                        && !g.GalponLote.Contains("General Granja", StringComparison.OrdinalIgnoreCase)
                        && !g.GalponLote.Contains("Administración General", StringComparison.OrdinalIgnoreCase))
                    {
                        var gl = g.GalponLote.Trim();
                        await using (var cmdL = new NpgsqlCommand(@"
                            SELECT id, codigo_lote
                            FROM lotes_produccion
                            WHERE estado = 'activo'
                              AND (codigo_lote ILIKE @exact OR @full ILIKE '%' || codigo_lote || '%')
                            ORDER BY fecha_inicio DESC
                            LIMIT 1;", conn))
                        {
                            cmdL.Parameters.AddWithValue("exact", gl);
                            cmdL.Parameters.AddWithValue("full", gl);
                            await using var rL = await cmdL.ExecuteReaderAsync();
                            if (await rL.ReadAsync())
                            {
                                loteId = rL.GetGuid(0);
                                loteCodigoResuelto = rL.GetString(1);
                            }
                        }

                        if (!loteId.HasValue)
                        {
                            await using var cmdLG = new NpgsqlCommand(@"
                                SELECT l.id, l.codigo_lote
                                FROM lotes_produccion l
                                JOIN galpones_naves gn ON gn.id = l.galpon_id
                                WHERE l.estado = 'activo'
                                  AND (gn.nombre ILIKE @gl OR gn.codigo ILIKE @gl)
                                ORDER BY l.fecha_inicio DESC
                                LIMIT 1;", conn);
                            cmdLG.Parameters.AddWithValue("gl", $"%{gl}%");
                            await using var rLG = await cmdLG.ExecuteReaderAsync();
                            if (await rLG.ReadAsync())
                            {
                                loteId = rLG.GetGuid(0);
                                loteCodigoResuelto = rLG.GetString(1);
                            }
                        }
                    }

                    var responsableEfectivo = !string.IsNullOrWhiteSpace(usuarioNombre)
                        ? usuarioNombre!
                        : (string.IsNullOrWhiteSpace(g.ResponsableNombre) ? "Operario Móvil" : g.ResponsableNombre.Trim());
                    var fechaOp = FechaDeCliente(g.FechaRegistro);
                    var natLimpia = string.Equals(g.NaturalezaGasto, "fijo", StringComparison.OrdinalIgnoreCase) ? "fijo" : "variable";
                    var catContableLimpia = string.IsNullOrWhiteSpace(g.CategoriaContable) ? categoriaEfectiva : g.CategoriaContable.Trim();
                    bool planif = natLimpia == "fijo" || g.EsPlanificado;

                    var etiquetaGasto = esIncidente ? "Incidente" : (esLabor ? "Labor de Campo" : (natLimpia == "fijo" ? "Fijo" : (planif ? "Variable" : "Imprevisto")));
                    var extraLimpieza = new List<string>();
                    if (g.DuracionMinutos > 0) extraLimpieza.Add($"Tiempo: {g.DuracionMinutos} min");
                    if (g.HuboDesperdicioAlimento || g.CantidadDesperdicioKg > 0) extraLimpieza.Add($"Desperdicio: {g.CantidadDesperdicioKg:0.##} kg");
                    if (!string.IsNullOrWhiteSpace(g.CompuestosLimpieza)) extraLimpieza.Add($"Compuestos: {g.CompuestosLimpieza.Trim()}");
                    var extraLimpiezaTxt = extraLimpieza.Count > 0 ? $" · [{string.Join(" · ", extraLimpieza)}]" : "";

                    var detalleGasto = $"[{etiquetaGasto} · {catContableLimpia}] {g.Concepto.Trim()}"
                        + (string.IsNullOrWhiteSpace(g.GalponLote) ? "" : $" · {g.GalponLote.Trim()}")
                        + (factorJornal > 0 && esLabor ? $" · {factorJornal:0.##} jornal(es)" : (g.HorasOJornal > 0 && !esIncidente ? $" · {g.HorasOJornal:0.##} h/jornal" : ""))
                        + extraLimpiezaTxt
                        + (montoNioEfectivo > 0 ? $" · C$ {montoNioEfectivo:N2}" : "")
                        + (string.IsNullOrWhiteSpace(g.Observaciones) ? "" : $". {g.Observaciones.Trim()}")
                        + $" (Resp.: {responsableEfectivo})";

                    await using (var cmdGasto = new NpgsqlCommand(@"
                        INSERT INTO gastos_operativos_transacciones (
                            granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable, monto_usd,
                            concepto_detalle, proveedor_factura, naturaleza_gasto, categoria_contable, es_planificado, registrado_por_id, client_sync_id,
                            duracion_minutos, desperdicio_alimento_kg, compuestos_limpieza
                        ) VALUES (
                            @granja, @lote, @cc, @tipoMov, @fecha, @monto,
                            @concepto, @prov, @nat, @catCont, @planif, @uid, @cid,
                            @dmin, @desp, @comp
                        );", conn))
                    {
                        cmdGasto.Parameters.AddWithValue("granja", granjaGasto);
                        cmdGasto.Parameters.Add(new NpgsqlParameter("lote", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)loteId ?? DBNull.Value });
                        cmdGasto.Parameters.AddWithValue("cc", ccId.Value);
                        cmdGasto.Parameters.AddWithValue("tipoMov", esIncidente ? "incidente_campo" : "gasto_operativo");
                        cmdGasto.Parameters.AddWithValue("fecha", fechaOp.Date);
                        cmdGasto.Parameters.AddWithValue("monto", montoUsdEfectivo);
                        cmdGasto.Parameters.AddWithValue("concepto", detalleGasto);
                        cmdGasto.Parameters.AddWithValue("prov", string.IsNullOrWhiteSpace(g.NumeroComprobante)
                            ? (esIncidente ? "Reporte Campo Móvil" : (esLabor ? "Jornada Móvil" : "Gasto de campo"))
                            : g.NumeroComprobante.Trim());
                        cmdGasto.Parameters.AddWithValue("nat", natLimpia);
                        cmdGasto.Parameters.AddWithValue("catCont", esIncidente ? "Incidente de Campo" : catContableLimpia);
                        cmdGasto.Parameters.AddWithValue("planif", planif);
                        cmdGasto.Parameters.AddWithValue("uid", CurrentUserIdDb);
                        cmdGasto.Parameters.AddWithValue("cid", g.Id);
                        cmdGasto.Parameters.Add(new NpgsqlParameter("dmin", NpgsqlTypes.NpgsqlDbType.Integer) { Value = g.DuracionMinutos > 0 ? (object)g.DuracionMinutos : DBNull.Value });
                        cmdGasto.Parameters.Add(new NpgsqlParameter("desp", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (g.HuboDesperdicioAlimento || g.CantidadDesperdicioKg > 0) ? (object)g.CantidadDesperdicioKg : DBNull.Value });
                        cmdGasto.Parameters.AddWithValue("comp", string.IsNullOrWhiteSpace(g.CompuestosLimpieza) ? (object)DBNull.Value : g.CompuestosLimpieza.Trim());
                        await cmdGasto.ExecuteNonQueryAsync();
                    }

                    if (esIncidente)
                    {
                        var sev = (g.CategoriaContable ?? "").Contains("Urgente", StringComparison.OrdinalIgnoreCase)
                            || (g.CategoriaContable ?? "").Contains("Alta", StringComparison.OrdinalIgnoreCase)
                            ? "critica"
                            : "preventiva";
                        await using var cmdAl = new NpgsqlCommand(@"
                            INSERT INTO alertas_operativas_desviaciones (
                                granja_id, lote_id, tipo_alerta, nivel_severidad, descripcion, valor_detectado, umbral_esperado, estado, fecha_deteccion
                            ) VALUES (
                                @granja, @lote, 'incidente_campo', @sev, @desc, @ubic, 'Atención operativa', 'abierta', @fecha
                            );", conn);
                        cmdAl.Parameters.AddWithValue("granja", granjaGasto);
                        cmdAl.Parameters.Add(new NpgsqlParameter("lote", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)loteId ?? DBNull.Value });
                        cmdAl.Parameters.AddWithValue("sev", sev);
                        cmdAl.Parameters.AddWithValue("desc", $"{g.Concepto.Trim()} · {g.Categoria.Trim()} ({g.GalponLote.Trim()}) - Resp: {responsableEfectivo}. {g.Observaciones}".Trim());
                        cmdAl.Parameters.AddWithValue("ubic", string.IsNullOrWhiteSpace(g.GalponLote) ? "Granja" : g.GalponLote.Trim());
                        cmdAl.Parameters.AddWithValue("fecha", fechaOp);
                        await cmdAl.ExecuteNonQueryAsync();
                    }

                    // Si el gasto o labor quedó asociado a un lote, actualizar su presupuesto y costo acumulado
                    if (loteId.HasValue && montoUsdEfectivo > 0)
                    {
                        await using (var cmdPres = new NpgsqlCommand(@"
                            INSERT INTO presupuestos_lote (lote_id, centro_costo_id, rubro_nombre, monto_estimado_usd, monto_ejecutado_usd, porcentaje_desviacion, estado_bi)
                            VALUES (
                                @lote, @cc,
                                (SELECT nombre FROM centros_costo WHERE id = @cc LIMIT 1),
                                @monto, @monto, 0, 'optimo'
                            )
                            ON CONFLICT (lote_id, centro_costo_id) DO UPDATE
                            SET monto_ejecutado_usd = presupuestos_lote.monto_ejecutado_usd + @monto,
                                porcentaje_desviacion = CASE WHEN presupuestos_lote.monto_estimado_usd > 0
                                    THEN ROUND(((presupuestos_lote.monto_ejecutado_usd + @monto - presupuestos_lote.monto_estimado_usd) / presupuestos_lote.monto_estimado_usd) * 100, 2)
                                    ELSE 0 END,
                                updated_at = NOW();", conn))
                        {
                            cmdPres.Parameters.AddWithValue("lote", loteId.Value);
                            cmdPres.Parameters.AddWithValue("cc", ccId.Value);
                            cmdPres.Parameters.AddWithValue("monto", montoUsdEfectivo);
                            await cmdPres.ExecuteNonQueryAsync();
                        }

                        await using (var cmdUpdLote = new NpgsqlCommand(@"
                            UPDATE lotes_produccion
                            SET costo_acumulado_usd = COALESCE(costo_acumulado_usd, 0) + @monto,
                                updated_at = NOW()
                            WHERE id = @lote;", conn))
                        {
                            cmdUpdLote.Parameters.AddWithValue("monto", montoUsdEfectivo);
                            cmdUpdLote.Parameters.AddWithValue("lote", loteId.Value);
                            await cmdUpdLote.ExecuteNonQueryAsync();
                        }
                    }

                    // Registrar también la labor de campo completada en tareas_actividades_granja para visibilidad operativa Web
                    if (esLabor)
                    {
                        var laborTareaId = Guid.TryParse(g.Id, out var parsedLabId) ? parsedLabId : Guid.NewGuid();
                        await using var cmdLabTarea = new NpgsqlCommand(@"
                            INSERT INTO tareas_actividades_granja (
                                id, granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                                fecha_programada, hora_programada, galpon_nombre, lote_codigo,
                                asignado_a_nombre, completado_por, fecha_completado, observaciones
                            ) VALUES (
                                @id, @granja, @titulo, @desc, 'Manejo', 'media', 'completada',
                                @fecha, @hora, @galpon, @loteCod,
                                @asig, @comp, @fComp, @obs
                            ) ON CONFLICT (id) DO NOTHING;", conn);
                        cmdLabTarea.Parameters.AddWithValue("id", laborTareaId);
                        cmdLabTarea.Parameters.AddWithValue("granja", granjaGasto);
                        cmdLabTarea.Parameters.AddWithValue("titulo", $"Labor: {g.Concepto.Trim()}");
                        cmdLabTarea.Parameters.AddWithValue("desc", detalleGasto);
                        cmdLabTarea.Parameters.AddWithValue("fecha", fechaOp.Date);
                        cmdLabTarea.Parameters.AddWithValue("hora", fechaOp.ToString("HH:mm"));
                        cmdLabTarea.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(g.GalponLote) ? (object)DBNull.Value : g.GalponLote.Trim());
                        cmdLabTarea.Parameters.AddWithValue("loteCod", string.IsNullOrWhiteSpace(loteCodigoResuelto) ? (object)DBNull.Value : loteCodigoResuelto);
                        cmdLabTarea.Parameters.AddWithValue("asig", responsableEfectivo);
                        cmdLabTarea.Parameters.AddWithValue("comp", responsableEfectivo);
                        cmdLabTarea.Parameters.AddWithValue("fComp", fechaOp);
                        cmdLabTarea.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(g.Observaciones) ? (object)DBNull.Value : g.Observaciones.Trim());
                        await cmdLabTarea.ExecuteNonQueryAsync();
                    }

                    return null;
                });
            }
        }

        // 7. Cerdos registrados desde la app móvil
        if (batch.Cerdos != null)
        {
            foreach (var c in batch.Cerdos)
            {
                await ProcesarAsync(c.Id, "CERDO", c, async () =>
                {
                    var crotal = c.CrotalEfectivo;
                    if (string.IsNullOrWhiteSpace(crotal)) return "Falta el crotal del animal.";

                    Guid? jaulaId = null;
                    if (!string.IsNullOrWhiteSpace(c.Jaula))
                    {
                        await using var cmdJ = new NpgsqlCommand("SELECT id FROM jaulas_corrales WHERE codigo ILIKE @j OR nombre ILIKE @j LIMIT 1;", conn);
                        cmdJ.Parameters.AddWithValue("j", c.Jaula.Trim());
                        var rJ = await cmdJ.ExecuteScalarAsync();
                        if (rJ != null) jaulaId = (Guid)rJ;
                    }

                    Guid? loteIdCerdo = null;
                    if (!string.IsNullOrWhiteSpace(c.LoteCodigo))
                    {
                        await using var cmdLc = new NpgsqlCommand("SELECT id FROM lotes_produccion WHERE upper(codigo_lote) = upper(@lc) LIMIT 1;", conn);
                        cmdLc.Parameters.AddWithValue("lc", c.LoteCodigo.Trim());
                        var rLc = await cmdLc.ExecuteScalarAsync();
                        if (rLc is Guid gLc) loteIdCerdo = gLc;
                    }

                    var input = new CerdoInputModel
                    {
                        Crotal = crotal,
                        Rfid = c.Rfid,
                        Sexo = string.IsNullOrWhiteSpace(c.Sexo) ? "Hembra" : c.Sexo,
                        FechaNacimiento = c.FechaNacimiento > 0 
                            ? DateTimeOffset.FromUnixTimeMilliseconds(c.FechaNacimiento).Date 
                            : DateTime.Today.AddDays(-30),
                        PesoActualKg = c.PesoKg > 0 ? c.PesoKg : 15m,
                        JaulaCorralId = jaulaId,
                        LoteId = loteIdCerdo,
                        LineaGenetica = string.IsNullOrWhiteSpace(c.Raza) ? "Topigs Norsvin 70" : c.Raza,
                        EstatusSanitario = "Saludable",
                        Observaciones = c.Observaciones,
                        OrigenIngreso = string.IsNullOrWhiteSpace(c.OrigenIngreso) ? "nacimiento_granja" : c.OrigenIngreso,
                        ProveedorCompra = c.ProveedorCompra,
                        CostoCompra = c.CostoCompra,
                        MonedaCosto = string.IsNullOrWhiteSpace(c.MonedaCosto) ? "NIO" : c.MonedaCosto,
                        NumeroFacturaCompra = c.NumeroFactura,
                        RegistrarGastoFinanzas = c.RegistrarGastoFinanzas
                    };

                    var ok = await GuardarCerdoAsync(input);
                    return ok ? null : "No se pudo registrar el cerdo en el servidor.";
                });
            }
        }

        // 8. Nuevas tareas programadas desde la app móvil (únicas con fecha o repetitivas en rutinas_recurrentes_granja)
        if (batch.TareasNuevas != null)
        {
            foreach (var tn in batch.TareasNuevas)
            {
                await ProcesarAsync(tn.Id, "TAREA", tn, async () =>
                {
                    if (!puedeVet) return "Acceso denegado: solo el Veterinario o Administrador puede programar nuevas tareas.";
                    if (string.IsNullOrWhiteSpace(tn.Titulo)) return "Falta el título de la tarea.";
                    var granjaTarea = Guid.Parse("a0000000-0000-0000-0000-000000000001");
                    var tareaGuid = Guid.TryParse(tn.Id, out var parsedGuid) ? parsedGuid : Guid.NewGuid();

                    DateTime fechaProg = DateTime.Today;
                    if (!string.IsNullOrWhiteSpace(tn.FechaProgramadaIso) &&
                        DateTime.TryParse(tn.FechaProgramadaIso.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var parsedIso))
                    {
                        fechaProg = parsedIso.Date;
                    }
                    else if (tn.FechaProgramada.HasValue && tn.FechaProgramada.Value > 0)
                    {
                        fechaProg = FechaDeCliente(tn.FechaProgramada.Value).Date;
                    }

                    DateTime? fechaFin = null;
                    if (tn.FechaFinMs.HasValue && tn.FechaFinMs.Value > 0)
                    {
                        fechaFin = FechaDeCliente(tn.FechaFinMs.Value).Date;
                    }

                    var asigNombre = string.IsNullOrWhiteSpace(tn.AsignadoA) ? (usuarioNombre ?? "Operario") : tn.AsignadoA.Trim();
                    var asigRol = (tn.AsignadoARol ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(asigRol))
                    {
                        try
                        {
                            await using var cmdRol = new NpgsqlCommand(@"
                                SELECT rol FROM usuarios_operadores
                                WHERE activo = TRUE AND lower(nombre) = lower(@nom)
                                LIMIT 1;", conn);
                            cmdRol.Parameters.AddWithValue("nom", asigNombre);
                            var resRol = (await cmdRol.ExecuteScalarAsync())?.ToString();
                            asigRol = AppRoles.Normalizar(resRol) ?? (asigNombre.Equals("Ambos", StringComparison.OrdinalIgnoreCase) ? "Ambos" : "Operario");
                        }
                        catch { asigRol = "Operario"; }
                    }

                    if (tn.EsRecurrente)
                    {
                        var (okRut, msgRut) = await GuardarRutinaRecurrenteAsync(new RutinaRecurrenteInputModel
                        {
                            Titulo = tn.Titulo.Trim(),
                            Descripcion = tn.Descripcion?.Trim(),
                            TipoActividad = string.IsNullOrWhiteSpace(tn.TipoActividad) ? "Manejo" : tn.TipoActividad.Trim(),
                            Prioridad = string.IsNullOrWhiteSpace(tn.Prioridad) ? "media" : tn.Prioridad.Trim().ToLowerInvariant(),
                            Frecuencia = string.IsNullOrWhiteSpace(tn.Frecuencia) ? "diaria" : tn.Frecuencia.Trim().ToLowerInvariant(),
                            DiasSemanaCsv = tn.DiasSemanaCsv,
                            IntervaloDias = tn.IntervaloDias > 0 ? tn.IntervaloDias : 1,
                            DiaMes = tn.DiaMes > 0 ? tn.DiaMes : fechaProg.Day,
                            HoraProgramada = string.IsNullOrWhiteSpace(tn.HoraProgramada) ? "08:00" : tn.HoraProgramada.Trim(),
                            GalponNombre = tn.GalponEtapa?.Trim(),
                            LoteCodigo = tn.LoteCodigo?.Trim(),
                            AsignadoANombre = asigNombre,
                            AsignadoARol = asigRol,
                            FechaInicio = fechaProg,
                            FechaFin = fechaFin,
                            Activa = true
                        });
                        return okRut ? null : msgRut;
                    }

                    await using var cmdTn = new NpgsqlCommand(@"
                        INSERT INTO tareas_actividades_granja (
                            id, granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                            fecha_programada, hora_programada, galpon_nombre, lote_codigo, asignado_a_nombre, asignado_a_rol, observaciones
                        ) VALUES (
                            @id, @granja, @titulo, @desc, @tipo, @prio, @estado,
                            @fecha, @hora, @galpon, @lote, @asig, @asigRol, @obs
                        ) ON CONFLICT (id) DO NOTHING;", conn);
                    cmdTn.Parameters.AddWithValue("id", tareaGuid);
                    cmdTn.Parameters.AddWithValue("granja", granjaTarea);
                    cmdTn.Parameters.AddWithValue("titulo", tn.Titulo.Trim());
                    cmdTn.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(tn.Descripcion) ? (object)DBNull.Value : tn.Descripcion.Trim());
                    cmdTn.Parameters.AddWithValue("tipo", string.IsNullOrWhiteSpace(tn.TipoActividad) ? "Manejo" : tn.TipoActividad.Trim());
                    cmdTn.Parameters.AddWithValue("prio", string.IsNullOrWhiteSpace(tn.Prioridad) ? "Media" : tn.Prioridad.Trim());
                    cmdTn.Parameters.AddWithValue("estado", tn.Completada ? "completada" : "pendiente");
                    cmdTn.Parameters.AddWithValue("fecha", fechaProg);
                    cmdTn.Parameters.AddWithValue("hora", string.IsNullOrWhiteSpace(tn.HoraProgramada) ? "08:00" : tn.HoraProgramada.Trim());
                    cmdTn.Parameters.AddWithValue("galpon", string.IsNullOrWhiteSpace(tn.GalponEtapa) ? (object)DBNull.Value : tn.GalponEtapa.Trim());
                    cmdTn.Parameters.AddWithValue("lote", string.IsNullOrWhiteSpace(tn.LoteCodigo) ? (object)DBNull.Value : tn.LoteCodigo.Trim());
                    cmdTn.Parameters.AddWithValue("asig", asigNombre);
                    cmdTn.Parameters.AddWithValue("asigRol", asigRol);
                    cmdTn.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(tn.Observaciones) ? (object)DBNull.Value : tn.Observaciones.Trim());
                    await cmdTn.ExecuteNonQueryAsync();
                    return null;
                });
            }
        }

        // 9. Ingresos masivos de cerdos o asignación de lote completo en jaula desde app móvil
        if (batch.IngresosLoteJaula != null)
        {
            foreach (var ing in batch.IngresosLoteJaula)
            {
                await ProcesarAsync(ing.Id, "INGRESO_LOTE_JAULA", ing, async () =>
                {
                    if (string.Equals(ing.Modo, "ASIGNAR_LOTE_EXISTENTE", StringComparison.OrdinalIgnoreCase))
                    {
                        var (ok, msg) = await MeterLoteCompletoEnJaulaAsync(
                            null, ing.LoteCodigo, null, ing.JaulaCodigo,
                            ing.PrefijoCrotal, ing.Sexo, ing.OrigenIngreso,
                            ing.ProveedorCompra, ing.CostoUnitario, ing.MonedaCosto,
                            ing.NumeroFactura, ing.RegistrarGastoFinanzas);
                        return ok ? null : msg;
                    }
                    else
                    {
                        var inputMasivo = new RegistroLoteCerdosJaulaInput
                        {
                            JaulaCodigo = ing.JaulaCodigo,
                            LoteCodigo = ing.LoteCodigo,
                            CrearLoteNuevo = ing.CrearLoteNuevo,
                            Cantidad = ing.Cantidad,
                            PrefijoCrotal = ing.PrefijoCrotal,
                            NumeroInicial = ing.NumeroInicial,
                            Sexo = ing.Sexo,
                            FechaNacimiento = ing.FechaNacimientoMs > 0
                                ? DateTimeOffset.FromUnixTimeMilliseconds(ing.FechaNacimientoMs).Date
                                : DateTime.Today.AddDays(-30),
                            PesoPromedioKg = ing.PesoPromedioKg > 0 ? ing.PesoPromedioKg : 12m,
                            LineaGenetica = ing.LineaGenetica,
                            OrigenIngreso = ing.OrigenIngreso,
                            ProveedorCompra = ing.ProveedorCompra,
                            CostoUnitario = ing.CostoUnitario,
                            MonedaCosto = ing.MonedaCosto,
                            NumeroFacturaCompra = ing.NumeroFactura,
                            RegistrarGastoFinanzas = ing.RegistrarGastoFinanzas,
                            Observaciones = ing.Observaciones
                        };
                        var res = await RegistrarVariosCerdosEnJaulaAsync(inputMasivo);
                        return res.Ok ? null : res.Message;
                    }
                });
            }
        }

        // 10. Traslados de cerdos entre jaulas desde app móvil
        if (batch.TrasladosJaula != null)
        {
            foreach (var tr in batch.TrasladosJaula)
            {
                await ProcesarAsync(tr.Id, "TRASLADO_JAULA", tr, async () =>
                {
                    var (ok, msg) = await TrasladarCerdosPorCodigoAsync(
                        tr.Crotales, tr.JaulaOrigenCodigo, tr.JaulaDestinoCodigo, tr.NuevaEtapa, tr.Observaciones);
                    return ok ? null : msg;
                });
            }
        }

        // 11. Pesajes de monitoreo registrados desde campo
        if (batch.Pesajes != null)
        {
            foreach (var p in batch.Pesajes)
            {
                await ProcesarAsync(p.Id, "PESAJE", p, async () =>
                {
                    var res = await RegistrarPesajeMonitoreoAsync(new PesajeInputModel
                    {
                        Crotal = p.Crotal,
                        LoteCodigo = p.LoteCodigo,
                        JaulaCodigo = p.JaulaCodigo,
                        CabezasPesadas = p.CabezasPesadas > 0 ? p.CabezasPesadas : 1,
                        PesoTotalKg = p.PesoTotalKg,
                        PesoPromedioKg = p.PesoPromedioKg,
                        FechaPesaje = FechaDeCliente(p.FechaRegistroMs).Date,
                        Observaciones = p.Observaciones
                    });
                    return res.Ok ? null : res.Message;
                });
            }
        }

        // 12. Recargas rápidas de silos desde app móvil
        if (batch.RecargasSilo != null)
        {
            foreach (var rs in batch.RecargasSilo)
            {
                await ProcesarAsync(rs.Id, "RECARGA_SILO", rs, async () =>
                {
                    var res = await RegistrarRecargaSiloRapidaAsync(
                        null, rs.SiloCodigo, rs.CantidadKg, rs.CostoTotalUsd, rs.Proveedor, rs.DocumentoRef, rs.Observaciones);
                    return res.Ok ? null : res.Message;
                });
            }
        }

        // 13. Liquidaciones / Ventas de campo desde app móvil (Solo Administrador)
        if (batch.VentasCampo != null)
        {
            foreach (var v in batch.VentasCampo)
            {
                await ProcesarAsync(v.Id, "VENTA_CAMPO", v, async () =>
                {
                    if (!esAdmin) return "Acceso denegado: solo el Administrador puede registrar liquidaciones de venta.";
                    var (ok, msg) = await RegistrarLiquidacionVentaAsync(new LiquidacionVentaInput
                    {
                        CodigoLote = v.LoteCodigo,
                        ClienteComprador = v.ClienteComprador,
                        CabezasVendidas = v.CabezasVendidas,
                        PesoTotal = v.PesoTotal,
                        UnidadPeso = v.UnidadPeso,
                        PrecioUnitario = v.PrecioUnitario,
                        Moneda = v.Moneda,
                        DescuentosTransporte = v.DescuentosTransporte,
                        CerrarLote = v.CerrarLote,
                        FechaVenta = FechaDeCliente(v.FechaRegistroMs).Date,
                        Observaciones = v.Observaciones
                    });
                    return ok ? null : msg;
                });
            }
        }

        // 14. Pausar o reactivar rutinas repetitivas desde la app móvil (Solo Admin / Veterinario)
        if (batch.RutinasEstado != null)
        {
            foreach (var re in batch.RutinasEstado)
            {
                var syncId = string.IsNullOrWhiteSpace(re.SyncId) ? re.Id : re.SyncId;
                await ProcesarAsync(syncId, "RUTINA_ESTADO", re, async () =>
                {
                    if (!puedeVet) return "Acceso denegado: solo el Veterinario o Administrador puede pausar o reactivar rutinas repetitivas.";
                    if (!Guid.TryParse(re.Id, out var rid)) return "Identificador de rutina repetitiva no válido.";
                    var (ok, msg) = await ToggleRutinaRecurrenteAsync(rid, re.Activa);
                    return ok ? null : msg;
                });
            }
        }

        // 15. Asistencias de personal con coordenadas GPS (Todos los roles autenticados)
        if (batch.Asistencias != null)
        {
            var nomColab = ResolveUserName(usuarioNombre);
            foreach (var a in batch.Asistencias)
            {
                await ProcesarAsync(a.Id, "ASISTENCIA", a, async () =>
                {
                    await RegistrarAsistenciaMovilAsync(conn, a, CurrentUserId, nomColab, rolEfectivo);
                    return null;
                });
            }
        }

        if (savedIds.Count > 0)
            InvalidarCachesOperativos();

        return savedIds;
    }

    // Catálogo completo (todo viene de PostgreSQL para que Web y App trabajen mediante selectores sin texto libre)
    public async Task<MovilCatalogo> ObtenerCatalogoMovilAsync(Guid? usuarioId = null, string? rolUsuario = null, string? nombreUsuario = null)
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(rolUsuario);
        var usuarioNom = ResolveUserName(nombreUsuario);

        var reqKey = $"agropig:req_movil_cat:{rol}:{usuarioId}:{usuarioNom}";
        if (_http.HttpContext?.Items.TryGetValue(reqKey, out var reqObj) == true && reqObj is MovilCatalogo reqCat)
            return reqCat;

        var cached = await _cache.GetOrCreateAsync(CacheKey("movil_cat", rol, usuarioId, usuarioNom), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
            return await BuildCatalogoMovilUncachedAsync(usuarioId, rol, usuarioNom);
        }) ?? new MovilCatalogo { GeneradoEn = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };

        if (_http.HttpContext != null)
            _http.HttpContext.Items[reqKey] = cached;

        return cached;
    }

    private async Task<MovilCatalogo> BuildCatalogoMovilUncachedAsync(Guid? usuarioId, string rol, string usuarioNom)
    {
        bool esAdmin = rol == AppRoles.Administrador;
        bool esVet = rol == AppRoles.Veterinario;
        bool esOp = rol == AppRoles.Operario;

        var cat = new MovilCatalogo { GeneradoEn = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        if (esAdmin || esVet)
        {
            await using var cmd = new NpgsqlCommand(@"
                SELECT c.caravana, c.estado_fisiologico, COALESCE(c.jaula_numero, ''), COALESCE(g.nombre, ''), c.paridad_acumulada
                FROM cerdas_reproductoras c
                LEFT JOIN galpones_naves g ON g.id = c.galpon_id
                ORDER BY c.caravana;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                cat.Cerdas.Add(new MovilCerda(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4)));
        }

        async Task LeerInsumosFiltroAsync(string filtroSql, List<MovilInsumo> destino)
        {
            await using var cmd = new NpgsqlCommand($@"
                SELECT i.nombre, i.unidad_medida, i.stock_actual
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                WHERE i.activo = TRUE AND ({filtroSql})
                ORDER BY i.nombre;", conn);
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                destino.Add(new MovilInsumo(r.GetString(0), r.GetString(1), r.GetDecimal(2)));
        }
        // Todos los roles de campo reciben el catálogo de fármacos para registrar aplicaciones (costos permanecen ocultos salvo Admin)
        await LeerInsumosFiltroAsync(
            "c.codigo IN ('MED', 'VAC', 'BIOL', 'FARM', 'VITA') OR c.nombre ILIKE '%medic%' OR c.nombre ILIKE '%vacun%' OR c.nombre ILIKE '%antibiot%' OR c.nombre ILIKE '%vitamin%' OR c.nombre ILIKE '%biolog%'",
            cat.Medicamentos);
        await LeerInsumosFiltroAsync(
            "c.codigo IN ('ALIM', 'PRE', 'CONC', 'SUPL') OR c.nombre ILIKE '%alimento%' OR c.nombre ILIKE '%concentrado%' OR c.nombre ILIKE '%premezcla%' OR c.nombre ILIKE '%suplement%'",
            cat.Alimentos);

        // Detalle de insumos dinámico por rol (todos ven nombres y stock físico; solo Admin recibe costos)
        try
        {
            await using var cmdInsDet = new NpgsqlCommand(@"
                SELECT i.id::text, i.codigo_sku, i.nombre, c.codigo, i.unidad_medida,
                       i.stock_actual, i.stock_minimo_seguridad, i.costo_unitario_promedio_usd, COALESCE(s.codigo, ''),
                       c.nombre, COALESCE(i.descripcion, ''),
                       COALESCE(i.calidad_alimento, ''), COALESCE(i.etapa_destino, ''), COALESCE(i.fin_alimentacion, ''),
                       COALESCE(i.dia_inicio_vida, 0), COALESCE(i.dia_fin_vida, 0),
                       COALESCE(i.marca, ''), COALESCE(i.proveedor_nombre, '')
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                LEFT JOIN silos_depositos s ON s.id = i.silo_deposito_id
                WHERE i.activo = TRUE
                ORDER BY c.codigo, COALESCE(i.dia_inicio_vida, 9999), i.nombre;", conn);
            await using var rDet = await cmdInsDet.ExecuteReaderAsync();
            while (await rDet.ReadAsync())
            {
                cat.InsumosDetalle.Add(new CatalogoInsumoDetalleDto(
                    rDet.GetString(0), rDet.GetString(1), rDet.GetString(2), rDet.GetString(3), rDet.GetString(4),
                    rDet.GetDecimal(5), rDet.GetDecimal(6), esAdmin ? rDet.GetDecimal(7) : 0m, rDet.GetString(8),
                    rDet.GetString(9), rDet.GetString(10),
                    rDet.GetString(11), rDet.GetString(12), rDet.GetString(13),
                    rDet.GetInt32(14), rDet.GetInt32(15), rDet.GetString(16), rDet.GetString(17)));
            }
        }
        catch { /* Resiliente */ }

        // Categorías de insumos activas
        try
        {
            await using var cmdCat = new NpgsqlCommand(@"
                SELECT codigo, nombre, COALESCE(descripcion, '')
                FROM categorias_insumos
                ORDER BY nombre;", conn);
            await using var rCat = await cmdCat.ExecuteReaderAsync();
            while (await rCat.ReadAsync())
                cat.CategoriasInsumo.Add(new CatalogoCategoriaInsumoMovilDto(rCat.GetString(0), rCat.GetString(1), rCat.GetString(2)));
        }
        catch { /* Resiliente */ }

        await using (var cmd = new NpgsqlCommand(@"
            SELECT l.codigo_lote, COALESCE(g.nombre, ''), l.etapa_zootecnica, l.cantidad_actual_cabezas,
                   COALESCE(l.fin_productivo, 'engorde'),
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
            ORDER BY l.codigo_lote;", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
                cat.Lotes.Add(new MovilLote(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5)));
        }

        // Galpones y Naves reales
        try
        {
            await using var cmdGalp = new NpgsqlCommand(@"
                SELECT codigo, nombre, tipo_sistema, capacidad_cabezas, COALESCE(temperatura_ambiente_celsius, 22.0), COALESCE(humedad_relativa_pct, 60.0)
                FROM galpones_naves
                WHERE activo = TRUE
                ORDER BY codigo;", conn);
            await using var rG = await cmdGalp.ExecuteReaderAsync();
            while (await rG.ReadAsync())
                cat.Galpones.Add(new CatalogoGalponMovilDto(rG.GetString(0), rG.GetString(1), rG.GetString(2), rG.GetInt32(3), rG.GetDecimal(4), rG.GetDecimal(5)));
        }
        catch { /* Resiliente */ }

        // Jaulas y Corrales reales vinculados a su galpón
        try
        {
            await using var cmdJau = new NpgsqlCommand(@"
                SELECT jc.codigo, jc.nombre, COALESCE(gn.codigo, ''), COALESCE(gn.nombre, ''), jc.etapa_zootecnica, jc.capacidad_maxima, jc.ocupacion_actual
                FROM jaulas_corrales jc
                LEFT JOIN galpones_naves gn ON gn.id = jc.galpon_id
                WHERE jc.activo = TRUE
                ORDER BY COALESCE(gn.codigo, ''), jc.codigo;", conn);
            await using var rJ = await cmdJau.ExecuteReaderAsync();
            while (await rJ.ReadAsync())
                cat.Jaulas.Add(new CatalogoJaulaMovilDto(rJ.GetString(0), rJ.GetString(1), rJ.GetString(2), rJ.GetString(3), rJ.GetString(4), rJ.GetInt32(5), rJ.GetInt32(6)));
        }
        catch { /* Resiliente */ }

        // Cerdos individuales activos
        try
        {
            await using var cmdCer = new NpgsqlCommand(@"
                SELECT ci.id::text, ci.crotal, COALESCE(ci.rfid, ''), ci.sexo, ci.fecha_nacimiento,
                       ci.peso_actual_kg, ci.etapa_actual, COALESCE(jc.codigo, ''), COALESCE(gn.codigo, ''),
                       ci.linea_genetica, ci.estatus_sanitario, COALESCE(ci.observaciones, '')
                FROM cerdos_individuales ci
                LEFT JOIN jaulas_corrales jc ON jc.id = ci.jaula_corral_id
                LEFT JOIN galpones_naves gn ON gn.id = COALESCE(ci.galpon_id, jc.galpon_id)
                WHERE ci.activo = TRUE
                ORDER BY ci.crotal;", conn);
            await using var rCer = await cmdCer.ExecuteReaderAsync();
            while (await rCer.ReadAsync())
            {
                var fn = rCer.GetDateTime(4);
                var fnMs = new DateTimeOffset(DateTime.SpecifyKind(fn.Date, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
                cat.CerdosIndividuales.Add(new CatalogoCerdoMovilDto(
                    rCer.GetString(0), rCer.GetString(1), rCer.GetString(2), rCer.GetString(3), fnMs,
                    rCer.GetDecimal(5), rCer.GetString(6), rCer.GetString(7), rCer.GetString(8),
                    rCer.GetString(9), rCer.GetString(10), rCer.GetString(11)));
            }
        }
        catch { /* Resiliente */ }

        // 4. Silos de Alimento con Autonomía Calculada
        try
        {
            await using var cmdSilos = new NpgsqlCommand(@"
                SELECT codigo, nombre, capacidad_maxima_kg, nivel_actual_kg, COALESCE(tipo_insumo_principal, 'Concentrado')
                FROM silos_depositos
                ORDER BY codigo;", conn);
            await using var rSilos = await cmdSilos.ExecuteReaderAsync();
            while (await rSilos.ReadAsync())
            {
                var cap = rSilos.GetDecimal(2);
                var act = rSilos.GetDecimal(3);
                var pct = cap > 0 ? Math.Round((act / cap) * 100m, 1) : 0m;
                var dias = act > 0 ? (int)Math.Floor(act / 600m) : 0;
                cat.Silos.Add(new MovilSilo(rSilos.GetString(0), rSilos.GetString(1), cap, act, pct, rSilos.GetString(4), dias));
            }
        }
        catch { /* Resiliente */ }

        // 5. Tareas y Actividades Programadas filtradas por rol (ventana móvil de 30 días + frecuencia)
        try
        {
            await MaterializarRutinasEnRangoAsync(conn, DateTime.Today.AddDays(-3), DateTime.Today.AddDays(30));
            if (!esOp && !esVet)
            {
                var mesMov1 = DateTime.Today.ToString("yyyy-MM");
                await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesMov1, asegurarPresupuestoSiVacio: true);
                var mesMov2 = DateTime.Today.AddDays(30).ToString("yyyy-MM");
                if (mesMov2 != mesMov1)
                    await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesMov2, asegurarPresupuestoSiVacio: true);
            }
            var tareaRoleSql = esOp
                ? " AND t.tipo_actividad <> 'Finanzas' AND (COALESCE(t.asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND t.asignado_a_nombre ILIKE @uPat)) "
                : (esVet
                    ? " AND t.tipo_actividad <> 'Finanzas' "
                    : "");
            await using var cmdTareas = new NpgsqlCommand($@"
                SELECT t.id::text, t.titulo, COALESCE(t.descripcion, ''), t.prioridad, t.tipo_actividad, t.estado,
                       t.fecha_programada::text, t.hora_programada, COALESCE(t.galpon_nombre, ''), COALESCE(t.lote_codigo, ''), COALESCE(t.asignado_a_nombre, ''),
                       (t.rutina_id IS NOT NULL) AS es_recurrente,
                       COALESCE(rr.frecuencia, CASE WHEN t.rutina_id IS NOT NULL THEN 'diaria' ELSE 'unica' END),
                       COALESCE(t.rutina_id::text, ''),
                       COALESCE(t.asignado_a_rol, '')
                FROM tareas_actividades_granja t
                LEFT JOIN rutinas_recurrentes_granja rr ON rr.id = t.rutina_id
                WHERE t.fecha_programada BETWEEN CURRENT_DATE - INTERVAL '3 days' AND CURRENT_DATE + INTERVAL '30 days'
                {tareaRoleSql}
                ORDER BY t.fecha_programada ASC, t.hora_programada ASC;", conn);
            if (esOp)
                cmdTareas.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(usuarioNom) ? "" : $"%{usuarioNom}%");
            await using var rTareas = await cmdTareas.ExecuteReaderAsync();
            while (await rTareas.ReadAsync())
            {
                cat.Tareas.Add(new MovilTarea(
                    rTareas.GetString(0), rTareas.GetString(1), rTareas.GetString(2), rTareas.GetString(3), rTareas.GetString(4),
                    rTareas.GetString(5), rTareas.GetString(6), rTareas.GetString(7), rTareas.GetString(8), rTareas.GetString(9), rTareas.GetString(10),
                    rTareas.GetBoolean(11), rTareas.GetString(12), rTareas.GetString(13), rTareas.GetString(14)
                ));
            }
        }
        catch { /* Resiliente */ }

        // 5b. Rutinas Repetitivas configuradas por el Administrador (visibles por rol)
        try
        {
            var rutRoleSql = esOp
                ? " WHERE activa = TRUE AND tipo_actividad <> 'Finanzas' AND (COALESCE(asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                : (esVet
                    ? " WHERE tipo_actividad <> 'Finanzas' "
                    : "");
            await using var cmdRut = new NpgsqlCommand($@"
                SELECT id::text, titulo, COALESCE(descripcion, ''), tipo_actividad, prioridad,
                       frecuencia, COALESCE(dias_semana_csv, ''), intervalo_dias, dia_mes, hora_programada,
                       COALESCE(galpon_nombre, ''), COALESCE(lote_codigo, ''), COALESCE(asignado_a_nombre, ''),
                       COALESCE(asignado_a_rol, ''), fecha_inicio::text, COALESCE(fecha_fin::text, ''), activa
                FROM rutinas_recurrentes_granja
                {rutRoleSql}
                ORDER BY activa DESC, hora_programada ASC, titulo ASC;", conn);
            if (esOp)
                cmdRut.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(usuarioNom) ? "" : $"%{usuarioNom}%");
            await using var rRut = await cmdRut.ExecuteReaderAsync();
            while (await rRut.ReadAsync())
            {
                cat.RutinasRecurrentes.Add(new MovilRutinaRecurrenteDto(
                    rRut.GetString(0), rRut.GetString(1), rRut.GetString(2), rRut.GetString(3), rRut.GetString(4),
                    rRut.GetString(5), rRut.GetString(6), rRut.GetInt32(7), rRut.GetInt32(8), rRut.GetString(9),
                    rRut.GetString(10), rRut.GetString(11), rRut.GetString(12), rRut.GetString(13),
                    rRut.GetString(14), rRut.GetString(15), rRut.GetBoolean(16)
                ));
            }
        }
        catch { /* Resiliente */ }

        // 6. Notificaciones y Alertas Sanitarias / Operativas Activas filtradas por rol
        try
        {
            var notifs = await GetNotificacionesActivasAsync(rol, usuarioNom);
            foreach (var n in notifs)
            {
                var ms = new DateTimeOffset(n.FechaHora).ToUnixTimeMilliseconds();
                cat.Notificaciones.Add(new MovilNotificacion(
                    n.Id.ToString(), n.Titulo, n.Mensaje, n.Tipo, n.Severidad, ms, n.Leida
                ));
            }
        }
        catch { /* Resiliente */ }

        // 7. Verracos y Dosis Seminales Activos (Solo Administrador / Veterinario)
        if (esAdmin || esVet)
        {
            try
            {
                await using var cmdVer = new NpgsqlCommand(@"
                    SELECT codigo, nombre
                    FROM verracos_semen
                    WHERE activo = true
                    ORDER BY codigo;", conn);
                await using var rVer = await cmdVer.ExecuteReaderAsync();
                while (await rVer.ReadAsync())
                    cat.Verracos.Add(new MovilVerraco(rVer.GetString(0), rVer.GetString(1)));
            }
            catch { /* Resiliente */ }
        }

        // 8. Labores de Campo y Conceptos de Gasto Operativo (tarifas solo visibles para Admin; Operario solo LABOR_CAMPO de campo)
        try
        {
            var laborFilterSql = esOp
                ? " AND tipo_registro = 'LABOR_CAMPO' AND COALESCE(rol_sugerido, 'Operario') NOT ILIKE 'Veterinario' "
                : (esVet ? " AND tipo_registro = 'LABOR_CAMPO' " : "");
            await using var cmdLab = new NpgsqlCommand($@"
                SELECT codigo, nombre, tipo_registro, categoria, COALESCE(etapa_sugerida, ''), COALESCE(galpon_sugerido, ''),
                       COALESCE(duracion_sugerida, ''), tarifa_referencia_nio, COALESCE(centro_costo_codigo, ''), COALESCE(rol_sugerido, 'Operario'), requiere_insumo
                FROM catalogo_labores_campo
                WHERE activo = TRUE {laborFilterSql}
                ORDER BY orden, nombre;", conn);
            await using var rLab = await cmdLab.ExecuteReaderAsync();
            while (await rLab.ReadAsync())
            {
                cat.Labores.Add(new CatalogoLaborMovilDto(
                    rLab.GetString(0), rLab.GetString(1), rLab.GetString(2), rLab.GetString(3),
                    rLab.GetString(4), rLab.GetString(5), rLab.GetString(6),
                    esAdmin ? rLab.GetDecimal(7) : 0m,
                    rLab.GetString(8), rLab.GetString(9), rLab.GetBoolean(10)));
            }
        }
        catch { /* Resiliente */ }

        // 9. Horarios, Turnos, Tomas de Alimento, Dosis IA y Plantillas de Agenda
        try
        {
            var horarioFilterSql = esOp ? " AND tipo_horario <> 'DOSIS_IA' " : "";
            await using var cmdHor = new NpgsqlCommand($@"
                SELECT codigo, nombre, tipo_horario, hora_inicio, COALESCE(hora_fin, ''),
                       COALESCE(categoria_actividad, ''), COALESCE(etapa_aplicable, ''),
                       COALESCE(rol_responsable, 'Operario'), prioridad_default, COALESCE(descripcion, '')
                FROM catalogo_horarios_turnos
                WHERE activo = TRUE {horarioFilterSql}
                ORDER BY orden, hora_inicio;", conn);
            await using var rHor = await cmdHor.ExecuteReaderAsync();
            while (await rHor.ReadAsync())
            {
                cat.Horarios.Add(new CatalogoHorarioMovilDto(
                    rHor.GetString(0), rHor.GetString(1), rHor.GetString(2), rHor.GetString(3), rHor.GetString(4),
                    rHor.GetString(5), rHor.GetString(6), rHor.GetString(7), rHor.GetString(8), rHor.GetString(9)));
            }
        }
        catch { /* Resiliente */ }

        // 10. Operarios y Responsables activos
        try
        {
            await using var cmdOp = new NpgsqlCommand(@"
                SELECT id::text, COALESCE(nombre_usuario, ''), nombre, rol, COALESCE(matricula_profesional, '')
                FROM usuarios_operadores
                WHERE activo = TRUE
                ORDER BY rol, nombre;", conn);
            await using var rOp = await cmdOp.ExecuteReaderAsync();
            while (await rOp.ReadAsync())
                cat.Operarios.Add(new CatalogoOperarioMovilDto(rOp.GetString(0), rOp.GetString(1), rOp.GetString(2), AppRoles.Normalizar(rOp.GetString(3)) ?? rOp.GetString(3), rOp.GetString(4)));
        }
        catch { /* Resiliente */ }

        // 11. Catálogos Clínicos / Sanitarios / Etapas / Causas Mortalidad (Operario solo etapas productivas)
        try
        {
            var clinFilterSql = esOp
                ? " AND tipo_catalogo IN ('ETAPA_ZOOTECNICA', 'ETAPA_PRODUCTIVA', 'VIA_ADMINISTRACION', 'DIAGNOSTICO_CLINICO', 'CAUSA_MORTALIDAD') "
                : "";
            await using var cmdCli = new NpgsqlCommand($@"
                SELECT codigo, tipo_catalogo, nombre, COALESCE(subcategoria, ''), dias_retiro_referencia
                FROM catalogo_clinico_sanitario
                WHERE activo = TRUE {clinFilterSql}
                ORDER BY tipo_catalogo, orden, nombre;", conn);
            await using var rCli = await cmdCli.ExecuteReaderAsync();
            while (await rCli.ReadAsync())
                cat.CatalogosClinicos.Add(new CatalogoClinicoMovilDto(rCli.GetString(0), rCli.GetString(1), rCli.GetString(2), rCli.GetString(3), rCli.GetInt32(4)));
        }
        catch { /* Resiliente */ }

        // 12. Líneas Genéticas
        try
        {
            await using var cmdGen = new NpgsqlCommand("SELECT nombre FROM lineas_geneticas ORDER BY nombre;", conn);
            await using var rGen = await cmdGen.ExecuteReaderAsync();
            while (await rGen.ReadAsync())
                cat.LineasGeneticas.Add(rGen.GetString(0));
        }
        catch { /* Resiliente */ }

        // 12b. Proveedores activos (para compras externas en la app móvil)
        try
        {
            cat.Proveedores = await GetProveedoresNombresActivosAsync();
        }
        catch { /* Resiliente */ }

        // 12c. Protocolos Sanitarios / Vacunales dinámicos desde PostgreSQL
        try
        {
            var protos = await GetProtocolosSanitariosCacheadosAsync();
            cat.ProtocolosVacunales = protos.Select(p => new CatalogoProtocoloMovilDto(
                p.CodigoPlan, p.Nombre, p.EtapaAplicacion, p.DiaVidaAplicacion,
                p.TipoBiologico, p.DosisRecomendada, p.ViaAdministracion
            )).ToList();
        }
        catch { /* Resiliente */ }

        // 13. Preferencias de Interfaz Personalizable según Usuario / Rol
        cat.PreferenciasUi = await ObtenerPreferenciasUiUsuarioAsync(usuarioId, rol);

        // 14. Nombre dinámico de la granja principal
        cat.NombreGranja = await GetNombreGranjaPrincipalAsync();

        // 15. Resumen Ejecutivo Financiero, Operativo Web y Asistencia GPS del Equipo (EXCLUSIVO ADMINISTRADOR)
        if (esAdmin)
        {
            cat.ResumenAdmin = await BuildResumenAdminMovilAsync(conn, cat);
            cat.AsistenciasEquipo = await GetAsistenciasRecientesAsync(conn, 60);
        }

        return cat;
    }

    private async Task<MovilResumenAdminDto?> BuildResumenAdminMovilAsync(NpgsqlConnection conn, MovilCatalogo cat)
    {
        try
        {
            var pData = await GetPresupuestosDataAsync();
            decimal valInvUsd = cat.InsumosDetalle.Sum(i => Math.Round(i.StockActual * i.CostoUnitarioUsd, 2));

            int comprasPend = 0;
            try
            {
                await using var cmdOc = new NpgsqlCommand("SELECT COUNT(*) FROM ordenes_compra WHERE estado IN ('solicitada', 'pendiente', 'aprobada');", conn);
                comprasPend = Convert.ToInt32(await cmdOc.ExecuteScalarAsync() ?? 0);
            }
            catch { /* Resiliente */ }

            int partosProx = 0;
            try
            {
                await using var cmdPp = new NpgsqlCommand(@"
                    SELECT COUNT(*) FROM cerdas_reproductoras
                    WHERE activa = TRUE AND estado_fisiologico = 'gestante'
                      AND fecha_probable_parto IS NOT NULL
                      AND fecha_probable_parto BETWEEN CURRENT_DATE AND CURRENT_DATE + INTERVAL '14 days';", conn);
                partosProx = Convert.ToInt32(await cmdPp.ExecuteScalarAsync() ?? 0);
            }
            catch { /* Resiliente */ }

            var ventasRec = new List<MovilVentaResumenDto>();
            try
            {
                await using var cmdV = new NpgsqlCommand(@"
                    SELECT COALESCE(lv.fecha_venta, lv.fecha_liquidacion, CURRENT_DATE),
                           COALESCE(lv.cliente_comprador, lv.comprador_frigorifico, 'Comprador'),
                           COALESCE(l.codigo_lote, 'Granja'),
                           COALESCE(NULLIF(lv.cantidad_cabezas, 0), lv.cabezas_vendidas, 0),
                           COALESCE(NULLIF(lv.peso_total_kg, 0), lv.peso_en_pie_total_kg, 0),
                           COALESCE(lv.ingreso_neto_usd, lv.monto_bruto_usd, lv.ingreso_bruto_total_usd, 0),
                           'Liquidada'
                    FROM liquidaciones_ventas lv
                    LEFT JOIN lotes_produccion l ON l.id = lv.lote_id
                    ORDER BY COALESCE(lv.fecha_venta, lv.fecha_liquidacion, CURRENT_DATE) DESC, lv.created_at DESC
                    LIMIT 25;", conn);
                await using var rV = await cmdV.ExecuteReaderAsync();
                while (await rV.ReadAsync())
                {
                    ventasRec.Add(new MovilVentaResumenDto(
                        rV.GetDateTime(0).ToString("dd/MM/yyyy"),
                        rV.GetString(1),
                        rV.GetString(2),
                        rV.GetInt32(3),
                        Math.Round(rV.GetDecimal(4), 2),
                        Math.Round(rV.GetDecimal(5), 2),
                        rV.GetString(6)
                    ));
                }
            }
            catch { /* Resiliente */ }

            var totalIng = Math.Round(pData.TotalIngresosVentasUsd, 2);
            var totalGas = Math.Round(pData.TotalGastosOperativosUsd, 2);
            var util = Math.Round(totalIng - totalGas, 2);
            var margen = totalIng > 0 ? Math.Round((util / totalIng) * 100m, 1) : 0m;

            return new MovilResumenAdminDto
            {
                PeriodoMesActual = pData.PeriodoMesFijos,
                TotalIngresosUsd = totalIng,
                TotalGastosUsd = totalGas,
                TotalGastosFijosUsd = Math.Round(pData.TotalGastosFijosUsd, 2),
                TotalGastosVariablesUsd = Math.Round(pData.TotalGastosVariablesUsd, 2),
                TotalNoPlanificadosUsd = Math.Round(pData.TotalGastosNoPlanificadosUsd, 2),
                UtilidadNetaUsd = util,
                MargenPct = margen,
                PresupuestoEstimadoUsd = Math.Round(pData.TotalEstimado, 2),
                PresupuestoEjecutadoUsd = Math.Round(pData.TotalEjecutado, 2),
                CompromisoMensualFijosUsd = Math.Round(pData.CompromisoMensualFijosUsd, 2),
                ValorInventarioUsd = Math.Round(valInvUsd, 2),
                PartosProximosCount = partosProx,
                ComprasPendientesCount = comprasPend,
                GastosFijos = pData.PlantillasGastosFijos.Select(pf => new MovilGastoFijoResumenDto(
                    pf.Id.ToString(),
                    pf.Nombre,
                    pf.CategoriaContable,
                    $"{pf.CentroCostoCodigo} — {pf.CentroCostoNombre}",
                    pf.Frecuencia,
                    pf.DiaPago,
                    pf.MontoOriginal,
                    pf.MonedaOriginal,
                    pf.MontoBaseUsd,
                    pf.PresupuestadoMesUsd,
                    pf.PagadoMesUsd,
                    pf.CuotasMesPagadas,
                    pf.CuotasMesTotal,
                    pf.Activo
                )).ToList(),
                GastosRecientes = pData.GastosRecientes.Take(40).Select(g => new MovilGastoDiarioDto(
                    g.Id.ToString(),
                    g.Fecha.ToString("dd/MM/yyyy"),
                    g.Concepto,
                    g.CategoriaContable,
                    g.NaturalezaGasto,
                    g.CentroCosto,
                    g.LoteCodigo,
                    string.IsNullOrWhiteSpace(g.Proveedor) ? g.RegistradoPor : g.Proveedor,
                    g.MontoUsd,
                    g.EsPlanificado
                )).ToList(),
                VentasRecientes = ventasRec,
                CentrosCosto = pData.BarrasCentroCosto.Select(cc => new MovilCentroCostoResumenDto(
                    cc.Nombre,
                    cc.Nombre,
                    cc.PresupuestadoUsd,
                    cc.EjecutadoUsd
                )).ToList()
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nota al construir ResumenAdmin móvil");
            return null;
        }
    }

    public static PreferenciasUiUsuarioDto BuildDefaultUiPreferences(string? rolRaw)
    {
        var rol = AppRoles.Normalizar(rolRaw) ?? AppRoles.Operario;
        return rol switch
        {
            AppRoles.Administrador => new PreferenciasUiUsuarioDto
            {
                RolBase = AppRoles.Administrador,
                ModulosVisibles = new() { "ACCIONES_RAPIDAS", "BODEGA_INSUMOS", "TAREAS_HOY", "METRICAS_VIVO", "SILOS_NIVEL", "BUSCADOR_CAMPO", "RESUMEN_FINANCIERO" },
                AccionesRapidas = new() { "ADMIN_FINANZAS", "FIELD_OPERATIONS", "INVENTORY", "ANIMALS" },
                NavInferior = new() { "DASHBOARD", "ADMIN_FINANZAS", "FIELD_OPERATIONS", "TASKS_SCHEDULE" },
                GalponPredeterminado = "",
                TurnoPredeterminado = "TUR-COMP",
                MonedaPreferida = "NIO",
                ModoCompacto = false
            },
            AppRoles.Veterinario => new PreferenciasUiUsuarioDto
            {
                RolBase = AppRoles.Veterinario,
                ModulosVisibles = new() { "ACCIONES_RAPIDAS", "TAREAS_HOY", "BODEGA_INSUMOS", "METRICAS_VIVO", "SILOS_NIVEL", "BUSCADOR_CAMPO" },
                AccionesRapidas = new() { "TREATMENT", "REPRODUCTIVE_EVENT", "ANIMALS", "TASKS_SCHEDULE" },
                NavInferior = new() { "DASHBOARD", "TREATMENT", "REPRODUCTIVE_EVENT", "ANIMALS" },
                GalponPredeterminado = "",
                TurnoPredeterminado = "TUR-COMP",
                MonedaPreferida = "NIO",
                ModoCompacto = false
            },
            _ => new PreferenciasUiUsuarioDto
            {
                RolBase = AppRoles.Operario,
                ModulosVisibles = new() { "ACCIONES_RAPIDAS", "TAREAS_HOY", "SILOS_NIVEL", "BODEGA_INSUMOS", "METRICAS_VIVO", "BUSCADOR_CAMPO" },
                AccionesRapidas = new() { "FIELD_OPERATIONS", "FEED_SUPPLY", "TASKS_SCHEDULE", "TREATMENT" },
                NavInferior = new() { "DASHBOARD", "FIELD_OPERATIONS", "FEED_SUPPLY", "TASKS_SCHEDULE" },
                GalponPredeterminado = "",
                TurnoPredeterminado = "TUR-MAN",
                MonedaPreferida = "NIO",
                ModoCompacto = false
            }
        };
    }

    private static PreferenciasUiUsuarioDto SanitizeUiPreferences(string? rolRaw, PreferenciasUiUsuarioDto input)
    {
        var rol = AppRoles.Normalizar(rolRaw) ?? AppRoles.Operario;
        var def = BuildDefaultUiPreferences(rol);

        var allowedModulos = rol == AppRoles.Administrador
            ? new HashSet<string> { "ACCIONES_RAPIDAS", "BODEGA_INSUMOS", "TAREAS_HOY", "METRICAS_VIVO", "SILOS_NIVEL", "BUSCADOR_CAMPO", "RESUMEN_FINANCIERO" }
            : new HashSet<string> { "ACCIONES_RAPIDAS", "BODEGA_INSUMOS", "TAREAS_HOY", "METRICAS_VIVO", "SILOS_NIVEL", "BUSCADOR_CAMPO" };

        var allowedActions = rol switch
        {
            AppRoles.Administrador => new HashSet<string> { "ADMIN_FINANZAS", "ASISTENCIA", "FIELD_OPERATIONS", "INVENTORY", "ANIMALS", "FEED_SUPPLY", "TREATMENT", "REPRODUCTIVE_EVENT", "TASKS_SCHEDULE", "MORTALITY" },
            AppRoles.Veterinario => new HashSet<string> { "TREATMENT", "REPRODUCTIVE_EVENT", "ASISTENCIA", "ANIMALS", "TASKS_SCHEDULE", "FEED_SUPPLY", "FIELD_OPERATIONS", "INVENTORY", "MORTALITY" },
            _ => new HashSet<string> { "ASISTENCIA", "FIELD_OPERATIONS", "FEED_SUPPLY", "TASKS_SCHEDULE", "TREATMENT", "ANIMALS", "INVENTORY", "MORTALITY" }
        };

        var allowedNav = rol switch
        {
            AppRoles.Administrador => new HashSet<string> { "DASHBOARD", "ADMIN_FINANZAS", "ASISTENCIA", "INVENTORY", "FIELD_OPERATIONS", "TASKS_SCHEDULE", "FEED_SUPPLY", "TREATMENT", "ANIMALS", "REPRODUCTIVE_EVENT" },
            AppRoles.Veterinario => new HashSet<string> { "DASHBOARD", "TREATMENT", "REPRODUCTIVE_EVENT", "ASISTENCIA", "ANIMALS", "TASKS_SCHEDULE", "FEED_SUPPLY", "FIELD_OPERATIONS", "INVENTORY", "MORTALITY" },
            _ => new HashSet<string> { "DASHBOARD", "ASISTENCIA", "FIELD_OPERATIONS", "FEED_SUPPLY", "TASKS_SCHEDULE", "TREATMENT", "ANIMALS", "INVENTORY", "MORTALITY" }
        };

        var modulos = (input.ModulosVisibles ?? new()).Where(allowedModulos.Contains).Distinct().ToList();
        if (modulos.Count == 0) modulos = def.ModulosVisibles;

        var acciones = (input.AccionesRapidas ?? new()).Where(allowedActions.Contains).Distinct().Take(4).ToList();
        if (acciones.Count < 4)
        {
            foreach (var fallback in def.AccionesRapidas)
                if (!acciones.Contains(fallback) && acciones.Count < 4) acciones.Add(fallback);
        }

        var nav = (input.NavInferior ?? new()).Where(allowedNav.Contains).Distinct().Take(4).ToList();
        if (!nav.Contains("DASHBOARD"))
        {
            nav.Insert(0, "DASHBOARD");
            nav = nav.Take(4).ToList();
        }
        if (nav.Count < 4)
        {
            foreach (var fallback in def.NavInferior)
                if (!nav.Contains(fallback) && nav.Count < 4) nav.Add(fallback);
        }

        var moneda = (rol == AppRoles.Administrador && string.Equals(input.MonedaPreferida, "USD", StringComparison.OrdinalIgnoreCase))
            ? "USD"
            : "NIO";

        return new PreferenciasUiUsuarioDto
        {
            RolBase = rol,
            ModulosVisibles = modulos,
            AccionesRapidas = acciones,
            NavInferior = nav,
            GalponPredeterminado = (input.GalponPredeterminado ?? "").Trim(),
            TurnoPredeterminado = string.IsNullOrWhiteSpace(input.TurnoPredeterminado) ? def.TurnoPredeterminado : input.TurnoPredeterminado.Trim(),
            MonedaPreferida = moneda,
            ModoCompacto = input.ModoCompacto,
            UpdatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
    }

    public async Task<PreferenciasUiUsuarioDto> ObtenerPreferenciasUiUsuarioAsync(Guid? usuarioId, string? rolRaw)
    {
        await EnsureBaseEntitiesAsync();
        var rol = AppRoles.Normalizar(rolRaw) ?? AppRoles.Operario;
        var fallback = BuildDefaultUiPreferences(rol);
        if (!usuarioId.HasValue || usuarioId.Value == Guid.Empty) return fallback;

        try
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT modulos_visibles_json::text, acciones_rapidas_json::text, nav_inferior_json::text,
                       COALESCE(galpon_predeterminado, ''), COALESCE(turno_predeterminado, ''),
                       COALESCE(moneda_preferida, 'NIO'), modo_compacto, updated_at
                FROM preferencias_ui_usuario
                WHERE usuario_id = @uid;", conn);
            cmd.Parameters.AddWithValue("uid", usuarioId.Value);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return fallback;

            var dto = new PreferenciasUiUsuarioDto
            {
                RolBase = rol,
                ModulosVisibles = JsonSerializer.Deserialize<List<string>>(r.GetString(0)) ?? fallback.ModulosVisibles,
                AccionesRapidas = JsonSerializer.Deserialize<List<string>>(r.GetString(1)) ?? fallback.AccionesRapidas,
                NavInferior = JsonSerializer.Deserialize<List<string>>(r.GetString(2)) ?? fallback.NavInferior,
                GalponPredeterminado = r.GetString(3),
                TurnoPredeterminado = r.GetString(4),
                MonedaPreferida = r.GetString(5),
                ModoCompacto = r.GetBoolean(6),
                UpdatedAtMs = new DateTimeOffset(r.GetDateTime(7)).ToUnixTimeMilliseconds()
            };
            return SanitizeUiPreferences(rol, dto);
        }
        catch
        {
            return fallback;
        }
    }

    public async Task<PreferenciasUiUsuarioDto> GuardarPreferenciasUiUsuarioAsync(Guid usuarioId, string? rolRaw, PreferenciasUiUsuarioDto input)
    {
        await EnsureBaseEntitiesAsync();
        var clean = SanitizeUiPreferences(rolRaw, input);

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO preferencias_ui_usuario (
                usuario_id, rol_base, modulos_visibles_json, acciones_rapidas_json, nav_inferior_json,
                galpon_predeterminado, turno_predeterminado, moneda_preferida, modo_compacto, updated_at
            ) VALUES (
                @uid, @rol, @modulos::jsonb, @acciones::jsonb, @nav::jsonb,
                @galpon, @turno, @moneda, @compacto, NOW()
            )
            ON CONFLICT (usuario_id) DO UPDATE SET
                rol_base = EXCLUDED.rol_base,
                modulos_visibles_json = EXCLUDED.modulos_visibles_json,
                acciones_rapidas_json = EXCLUDED.acciones_rapidas_json,
                nav_inferior_json = EXCLUDED.nav_inferior_json,
                galpon_predeterminado = EXCLUDED.galpon_predeterminado,
                turno_predeterminado = EXCLUDED.turno_predeterminado,
                moneda_preferida = EXCLUDED.moneda_preferida,
                modo_compacto = EXCLUDED.modo_compacto,
                updated_at = NOW();", conn);

        cmd.Parameters.AddWithValue("uid", usuarioId);
        cmd.Parameters.AddWithValue("rol", clean.RolBase);
        cmd.Parameters.AddWithValue("modulos", JsonSerializer.Serialize(clean.ModulosVisibles));
        cmd.Parameters.AddWithValue("acciones", JsonSerializer.Serialize(clean.AccionesRapidas));
        cmd.Parameters.AddWithValue("nav", JsonSerializer.Serialize(clean.NavInferior));
        cmd.Parameters.AddWithValue("galpon", (object?)clean.GalponPredeterminado ?? "");
        cmd.Parameters.AddWithValue("turno", (object?)clean.TurnoPredeterminado ?? "");
        cmd.Parameters.AddWithValue("moneda", clean.MonedaPreferida);
        cmd.Parameters.AddWithValue("compacto", clean.ModoCompacto);
        await cmd.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return clean;
    }

    public async Task<CatalogosFormularioWebViewModel> GetCatalogosFormularioWebAsync()
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(null);
        var uid = CurrentUserId;
        return await _cache.GetOrCreateAsync(CacheKey("form_cat", rol, uid), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
            var cat = await ObtenerCatalogoMovilAsync(uid, rol);
            return new CatalogosFormularioWebViewModel
            {
                Labores = cat.Labores.Where(l => l.TipoRegistro == "LABOR_CAMPO").ToList(),
                GastosConceptos = cat.Labores.Where(l => l.TipoRegistro == "GASTO_OPERATIVO").ToList(),
                Horarios = cat.Horarios,
                PlantillasAgenda = cat.Horarios.Where(h => h.TipoHorario == "PLANTILLA_AGENDA").ToList(),
                TurnosJornada = cat.Horarios.Where(h => h.TipoHorario == "TURNO_JORNADA").ToList(),
                DosisIaHorarios = cat.Horarios.Where(h => h.TipoHorario == "DOSIS_IA").ToList(),
                CausasMortalidad = cat.CatalogosClinicos.Where(c => c.TipoCatalogo == "CAUSA_MORTALIDAD").ToList(),
                Diagnosticos = cat.CatalogosClinicos.Where(c => c.TipoCatalogo == "DIAGNOSTICO_CLINICO").ToList(),
                ViasAdministracion = cat.CatalogosClinicos.Where(c => c.TipoCatalogo == "VIA_ADMINISTRACION").ToList(),
                TecnicasIa = cat.CatalogosClinicos.Where(c => c.TipoCatalogo == "TECNICA_IA").ToList(),
                LineasGeneticas = cat.LineasGeneticas,
                Galpones = cat.Galpones,
                Jaulas = cat.Jaulas,
                Operadores = cat.Operarios,
                Insumos = cat.InsumosDetalle,
                Silos = cat.Silos,
                Lotes = cat.Lotes,
                Proveedores = cat.Proveedores
            };
        }) ?? new CatalogosFormularioWebViewModel();
    }

    public async Task<SidebarBadgeCounts> GetSidebarBadgeCountsAsync(string? rolRaw, string? usuarioNombre = null)
    {
        var rol = AppRoles.Normalizar(rolRaw) ?? AppRoles.Operario;
        var uKey = (usuarioNombre ?? "").Trim().ToLowerInvariant();
        return await _cache.GetOrCreateAsync(CacheKey("sidebar_badges", rol, uKey), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            int tareasHoy = 0, bajoStock = 0, partosProx = 0;
            bool esOp = rol == AppRoles.Operario;
            bool esVet = rol == AppRoles.Veterinario;

            try
            {
                await using var conn = CreateConnection();
                await conn.OpenAsync();

                var tareaWhere = esOp
                    ? " AND (COALESCE(asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                    : (esVet
                        ? " AND (COALESCE(asignado_a_rol, '') IN ('Veterinario', 'director_veterinario', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                        : "");

                await using (var cmdT = new NpgsqlCommand($@"
                    SELECT COUNT(*) FROM tareas_actividades_granja
                    WHERE estado <> 'completada' AND fecha_programada = CURRENT_DATE {tareaWhere};", conn))
                {
                    if (esOp || esVet)
                        cmdT.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(usuarioNombre) ? "" : $"%{usuarioNombre.Trim()}%");
                    tareasHoy = Convert.ToInt32(await cmdT.ExecuteScalarAsync() ?? 0);
                }

                var insFilter = esOp
                    ? " AND c.codigo NOT IN ('MED', 'VAC', 'BIOL', 'FARM') AND c.nombre NOT ILIKE '%medic%' AND c.nombre NOT ILIKE '%vacun%' AND c.nombre NOT ILIKE '%antibiot%' AND c.nombre NOT ILIKE '%farmac%' "
                    : "";
                await using (var cmdI = new NpgsqlCommand($@"
                    SELECT COUNT(*) FROM insumos_catalogo i
                    JOIN categorias_insumos c ON c.id = i.categoria_id
                    WHERE i.activo = TRUE AND i.stock_actual <= i.stock_minimo_seguridad {insFilter};", conn))
                {
                    bajoStock = Convert.ToInt32(await cmdI.ExecuteScalarAsync() ?? 0);
                }

                if (!esOp)
                {
                    try
                    {
                        await using var cmdP = new NpgsqlCommand(@"
                            SELECT COUNT(*) FROM v_radar_partos_inminentes
                            WHERE dias_para_parto BETWEEN -2 AND 7;", conn);
                        partosProx = Convert.ToInt32(await cmdP.ExecuteScalarAsync() ?? 0);
                    }
                    catch { partosProx = 0; }
                }
            }
            catch { /* Resiliente */ }

            return new SidebarBadgeCounts(tareasHoy, bajoStock, partosProx);
        }) ?? new SidebarBadgeCounts(0, 0, 0);
    }

    public async Task<List<QuickSearchHit>> BuscarRapidoUiAsync(string query, string? rolRaw)
    {
        var results = new List<QuickSearchHit>();
        var q = (query ?? "").Trim();
        if (q.Length < 2) return results;

        var rol = AppRoles.Normalizar(rolRaw) ?? AppRoles.Operario;
        bool esOp = rol == AppRoles.Operario;
        var pat = $"%{q}%";

        try
        {
            await using var conn = CreateConnection();
            await conn.OpenAsync();

            // 1. Cerdos individuales
            await using (var cmd = new NpgsqlCommand(@"
                SELECT ci.crotal, ci.etapa_actual, COALESCE(jc.codigo, '')
                FROM cerdos_individuales ci
                LEFT JOIN jaulas_corrales jc ON jc.id = ci.jaula_corral_id
                WHERE ci.activo = TRUE AND (ci.crotal ILIKE @pat OR COALESCE(ci.rfid, '') ILIKE @pat)
                ORDER BY ci.crotal LIMIT 4;", conn))
            {
                cmd.Parameters.AddWithValue("pat", pat);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    var cr = r.GetString(0);
                    results.Add(new QuickSearchHit("Cerdo", $"Cerdo {cr}", $"{r.GetString(1)} • {r.GetString(2)}", $"/Cerdos?busqueda={Uri.EscapeDataString(cr)}", "pets"));
                }
            }

            // 2. Lotes activos
            await using (var cmd = new NpgsqlCommand(@"
                SELECT l.codigo_lote, l.etapa_zootecnica, l.cantidad_actual_cabezas
                FROM lotes_produccion l
                WHERE l.estado = 'activo' AND (l.codigo_lote ILIKE @pat OR l.etapa_zootecnica ILIKE @pat)
                ORDER BY l.codigo_lote LIMIT 3;", conn))
            {
                cmd.Parameters.AddWithValue("pat", pat);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    results.Add(new QuickSearchHit("Lote", $"Lote {r.GetString(0)}", $"{r.GetString(1)} • {r.GetInt32(2)} cab.", "/Lotes", "workspaces"));
            }

            // 3. Insumos activos (filtrados por rol)
            var insFilter = esOp
                ? " AND c.codigo NOT IN ('MED', 'VAC', 'BIOL', 'FARM') AND c.nombre NOT ILIKE '%medic%' AND c.nombre NOT ILIKE '%vacun%' AND c.nombre NOT ILIKE '%antibiot%' AND c.nombre NOT ILIKE '%farmac%' "
                : "";
            await using (var cmd = new NpgsqlCommand($@"
                SELECT i.nombre, i.codigo_sku, i.stock_actual, i.unidad_medida, c.nombre
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                WHERE i.activo = TRUE {insFilter} AND (i.nombre ILIKE @pat OR i.codigo_sku ILIKE @pat OR c.nombre ILIKE @pat)
                ORDER BY i.nombre LIMIT 4;", conn))
            {
                cmd.Parameters.AddWithValue("pat", pat);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    results.Add(new QuickSearchHit("Insumo", r.GetString(0), $"{r.GetString(4)} ({r.GetString(1)}) • {r.GetDecimal(2):0.#} {r.GetString(3)}", "/Inventario", "inventory_2"));
            }

            // 4. Silos y Galpones
            await using (var cmd = new NpgsqlCommand(@"
                SELECT nombre, codigo, nivel_actual_kg FROM silos_depositos
                WHERE nombre ILIKE @pat OR codigo ILIKE @pat ORDER BY codigo LIMIT 2;", conn))
            {
                cmd.Parameters.AddWithValue("pat", pat);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    results.Add(new QuickSearchHit("Silo", r.GetString(0), $"{r.GetString(1)} • {r.GetDecimal(2):0.#} kg disp.", "/Instalaciones", "storage"));
            }

            // 5. Tareas pendientes próximas
            await using (var cmd = new NpgsqlCommand(@"
                SELECT titulo, hora_programada, COALESCE(galpon_nombre, '')
                FROM tareas_actividades_granja
                WHERE estado <> 'completada' AND fecha_programada >= CURRENT_DATE - INTERVAL '1 day' AND titulo ILIKE @pat
                ORDER BY fecha_programada, hora_programada LIMIT 3;", conn))
            {
                cmd.Parameters.AddWithValue("pat", pat);
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    results.Add(new QuickSearchHit("Tarea", r.GetString(0), $"{r.GetString(1)} • {r.GetString(2)}", "/Calendario", "calendar_month"));
            }
        }
        catch { /* Resiliente */ }

        return results;
    }


    // =========================================================================
    // 7. GESTIÓN INTEGRAL DE CERDOS, JAULAS Y CÁLCULO ZOOTÉCNICO / NUTRICIONAL
    // =========================================================================

    public static CalculoZootecnicoResult CalcularPlanZootecnico(DateTime fechaNacimiento, decimal pesoActual, IReadOnlyList<ProtocoloSanitarioCrudItem>? protocolosDb = null)
    {
        var hoy = DateTime.Today;
        var fechaNac = fechaNacimiento.Date;
        int diasVida = Math.Max(0, (int)(hoy - fechaNac).TotalDays);

        string etapa;
        string subEtapa;
        string jaulaTipo;
        string rangoPesoEsperado;
        string alimentoTipo;
        decimal racionDiariaKg;
        int tomasAlDia;
        string horariosSugeridos;
        string recomendacionNutricional;

        if (diasVida <= 28)
        {
            etapa = "Lactancia (Maternidad)";
            subEtapa = "Lechón Lactante";
            jaulaTipo = "Maternidad";
            rangoPesoEsperado = "1.4 - 7.0 kg";
            alimentoTipo = "Preiniciador Fase 1 (Creep Feeding Micro-pellet)";
            racionDiariaKg = 0.10m; // 100 g/día
            tomasAlDia = 5;
            horariosSugeridos = "06:30, 09:30, 12:30, 15:30, 18:30";
            recomendacionNutricional = "Alimentación en platos lamedores limpios para acostumbrar el aparato digestivo previo al destete.";
        }
        else if (diasVida <= 45)
        {
            etapa = "Precebo Fase 1";
            subEtapa = "Destete Inmediato";
            jaulaTipo = "Precebo";
            rangoPesoEsperado = "7.0 - 15.0 kg";
            alimentoTipo = "Preiniciador Fase 2 (Pellet con Plasma Porcino Alta Digestibilidad)";
            racionDiariaKg = 0.50m; // 500 g/día
            tomasAlDia = 4;
            horariosSugeridos = "07:00, 11:00, 15:00, 19:00";
            recomendacionNutricional = "Dividir en 4 tomas pequeñas para prevenir acidosis digestiva y diarreas de transición post-destete.";
        }
        else if (diasVida <= 70)
        {
            etapa = "Precebo Fase 2";
            subEtapa = "Iniciador / Transición";
            jaulaTipo = "Precebo";
            rangoPesoEsperado = "15.0 - 28.0 kg";
            alimentoTipo = "Iniciador Lecherón (20% Proteína Cruda)";
            racionDiariaKg = 1.10m; // 1100 g/día
            tomasAlDia = 4;
            horariosSugeridos = "07:00, 11:00, 15:00, 19:00";
            recomendacionNutricional = "Monitorear Ganancia Media Diaria meta (450 - 520 g/día) y flujo continuo de agua fresca (0.8 L/min).";
        }
        else if (diasVida <= 115)
        {
            etapa = "Crecimiento / Levante";
            subEtapa = "Desarrollo Muscular Magro";
            jaulaTipo = "Crecimiento";
            rangoPesoEsperado = "28.0 - 65.0 kg";
            alimentoTipo = "Crecimiento / Desarrollo (17% Proteína Cruda, FCR ~2.1)";
            racionDiariaKg = 1.95m; // 1950 g/día
            tomasAlDia = 3;
            horariosSugeridos = "07:00, 13:00, 18:00";
            recomendacionNutricional = "3 tomas distribuidas para maximizar absorción de aminoácidos esenciales y depósito de magro.";
        }
        else if (diasVida <= 165)
        {
            etapa = "Engorde / Acabado Final";
            subEtapa = "Terminación Peso Frigorífico";
            jaulaTipo = "Engorde";
            rangoPesoEsperado = "65.0 - 115.0+ kg";
            alimentoTipo = "Finalizador / Engorde Comercial (Alta Energía Neta)";
            racionDiariaKg = 2.80m; // 2800 g/día
            tomasAlDia = 2;
            horariosSugeridos = "07:30, 16:30";
            recomendacionNutricional = "2 raciones abundantes mañana y tarde. Control estricto del periodo de retiro sanitario de promotores.";
        }
        else
        {
            etapa = "Gestación / Reproductor";
            subEtapa = "Vientre Adulto en Mantenimiento";
            jaulaTipo = "Gestación";
            rangoPesoEsperado = "120.0 - 220.0 kg";
            alimentoTipo = "Gestación Controlada (Alta Fibra saciante)";
            racionDiariaKg = 2.20m; // 2200 g/día
            tomasAlDia = 2;
            horariosSugeridos = "07:00, 16:00";
            recomendacionNutricional = "2 tomas exactas para mantener condición corporal entre 3.0 y 3.5. Evitar sobrepeso gestacional.";
        }

        decimal gramosPorToma = Math.Round((racionDiariaKg * 1000m) / tomasAlDia, 0);

        var vacunas = new List<PlanVacunacionItem>();

        void AgregarVacuna(int diaObj, string vacuna, string enfermedad, string dosis, string via)
        {
            var fechaProg = fechaNac.AddDays(diaObj);
            int dif = diasVida - diaObj;
            string estado;
            string badgeClass;
            string icono;

            if (dif > 3)
            {
                estado = "Aplicada / Histórica";
                badgeClass = "bg-emerald-100 text-emerald-800 border border-emerald-300";
                icono = "check_circle";
            }
            else if (Math.Abs(dif) <= 3)
            {
                estado = "URGENTE / Toca Hoy";
                badgeClass = "bg-amber-100 text-amber-900 border border-amber-300 font-bold";
                icono = "notification_important";
            }
            else
            {
                int faltan = diaObj - diasVida;
                estado = $"Programada (en {faltan} d)";
                badgeClass = "bg-blue-100 text-blue-800 border border-blue-200";
                icono = "schedule";
            }

            vacunas.Add(new PlanVacunacionItem
            {
                DiaVidaProgramado = diaObj,
                FechaEstimada = fechaProg,
                VacunaBiológico = vacuna,
                EnfermedadPrevenida = enfermedad,
                Dosis = dosis,
                Via = via,
                Estado = estado,
                BadgeClass = badgeClass,
                Icono = icono
            });
        }

        if (protocolosDb != null && protocolosDb.Count > 0)
        {
            foreach (var prot in protocolosDb.OrderBy(p => p.DiaVidaAplicacion).ThenBy(p => p.CodigoPlan))
            {
                AgregarVacuna(
                    prot.DiaVidaAplicacion,
                    prot.Nombre,
                    string.IsNullOrWhiteSpace(prot.TipoBiologico) ? prot.EtapaAplicacion : prot.TipoBiologico,
                    string.IsNullOrWhiteSpace(prot.DosisRecomendada) ? "Según ficha" : prot.DosisRecomendada,
                    string.IsNullOrWhiteSpace(prot.ViaAdministracion) ? "Intramuscular" : prot.ViaAdministracion);
            }
        }
        else
        {
            AgregarVacuna(3, "Hierro Dextrano 200mg + Toltrazuril 5%", "Anemia ferropénica y Coccidiosis neonatal", "2.0 ml IM + 1.0 ml VO", "Intramuscular profunda / Oral");
            AgregarVacuna(7, "Mycoplasma hyopneumoniae Dosis 1", "Neumonía Enzoótica Porcina", "2.0 ml IM", "Intramuscular tabla del cuello");
            AgregarVacuna(21, "Circovirus PCV2 + Mycoplasma Refuerzo", "Desmedro multisistémico y Neumonía", "2.0 ml IM", "Intramuscular tabla del cuello");
            AgregarVacuna(35, "Peste Porcina Clásica (PPC Cepa China)", "Inmunización oficial preventiva", "2.0 ml IM", "Intramuscular profunda");
            AgregarVacuna(50, "Erisipela Porcina + Actinobacillus (APP)", "Mal Rojo y Pleuroneumonía aguda", "2.0 ml IM", "Intramuscular tabla del cuello");
            AgregarVacuna(70, "Desparasitación Interna y Externa", "Ascaris suum, Stephanurus, Sarna", "1.0 ml / 33 kg SC", "Subcutánea retroauricular");
            AgregarVacuna(90, "Refuerzo Complejo Respiratorio PRDC", "Complejo respiratorio porcino", "2.0 ml IM", "Intramuscular");
            AgregarVacuna(150, "Vacuna PLE (Parvo + Lepto + Erisipela)", "Fallas reproductivas en reemplazos", "2.0 ml IM", "Intramuscular profunda");
        }

        return new CalculoZootecnicoResult
        {
            FechaNacimiento = fechaNac,
            DiasVida = diasVida,
            EtapaClasificada = etapa,
            SubEtapa = subEtapa,
            JaulaSugeridaTipo = jaulaTipo,
            RangoPesoEsperado = rangoPesoEsperado,
            PesoActualKg = pesoActual,
            AlimentoTipo = alimentoTipo,
            ConsumoDiarioKg = racionDiariaKg,
            ConsumoDiarioGramos = (int)(racionDiariaKg * 1000m),
            TomasAlDia = tomasAlDia,
            CantidadPorTomaGramos = (int)gramosPorToma,
            CantidadPorTomaKg = Math.Round(racionDiariaKg / tomasAlDia, 3),
            HorariosSugeridos = horariosSugeridos,
            RecomendacionNutricional = recomendacionNutricional,
            PlanVacunacion = vacunas
        };
    }

    public async Task<List<JaulaCorralViewModel>> GetJaulasCorralesAsync(string? etapaFiltro = null)
    {
        var list = new List<JaulaCorralViewModel>();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string sql = @"
            SELECT 
                j.id, j.codigo, j.nombre, j.etapa_zootecnica, j.capacidad_maxima,
                COALESCE(sub.total_alojados, 0) as ocupacion_real,
                j.tipo_instalacion,
                COALESCE(g.nombre, 'Sector General') as galpon_nombre,
                COALESCE(sub.crotales_list, '') as crotales,
                COALESCE(j.largo_fondo_metros, 5.0) as largo_fondo,
                COALESCE(j.ancho_metros, 3.0) as ancho,
                COALESCE(j.area_m2, 15.0) as area,
                COALESCE(j.capacidad_lechones, 20) as cap_lechones,
                COALESCE(j.capacidad_adultos, 6) as cap_adultos,
                COALESCE(j.numero_jaula, 1) as num_jaula,
                j.galpon_id,
                COALESCE(j.observaciones, '') as observaciones
            FROM jaulas_corrales j
            LEFT JOIN galpones_naves g ON j.galpon_id = g.id
            LEFT JOIN (
                SELECT jaula_corral_id, COUNT(*) as total_alojados, string_agg(crotal, ', ' ORDER BY crotal) as crotales_list
                FROM cerdos_individuales
                WHERE activo = true AND jaula_corral_id IS NOT NULL
                GROUP BY jaula_corral_id
            ) sub ON sub.jaula_corral_id = j.id
            WHERE j.activo = true " +
            (string.IsNullOrWhiteSpace(etapaFiltro) || etapaFiltro == "Todas" ? "" : " AND j.etapa_zootecnica ILIKE @etapa ") +
            " ORDER BY j.etapa_zootecnica, j.codigo;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        if (!string.IsNullOrWhiteSpace(etapaFiltro) && etapaFiltro != "Todas")
        {
            cmd.Parameters.AddWithValue("etapa", $"%{etapaFiltro}%");
        }

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            int capMax = reader.GetInt32(4);
            int ocup = Convert.ToInt32(reader.GetInt64(5));
            int cupo = Math.Max(0, capMax - ocup);
            decimal pct = capMax > 0 ? Math.Round(((decimal)ocup / capMax) * 100m, 1) : 0m;

            string estadoBadge;
            string estadoBadgeClass;
            if (ocup == 0)
            {
                estadoBadge = "Disponible (Vacía)";
                estadoBadgeClass = "bg-emerald-50 text-emerald-700 border-emerald-200";
            }
            else if (ocup < capMax)
            {
                estadoBadge = $"Cupo Disponible ({cupo})";
                estadoBadgeClass = "bg-blue-50 text-blue-700 border-blue-200";
            }
            else if (ocup == capMax)
            {
                estadoBadge = "Capacidad Óptima Llena";
                estadoBadgeClass = "bg-amber-50 text-amber-800 border-amber-300 font-bold";
            }
            else
            {
                estadoBadge = $"Sobrecupo (+{ocup - capMax})";
                estadoBadgeClass = "bg-red-50 text-red-700 border-red-300 font-bold";
            }

            var crotalesStr = reader.IsDBNull(8) ? "" : reader.GetString(8);
            var crotalesList = string.IsNullOrWhiteSpace(crotalesStr) 
                ? new List<string>() 
                : crotalesStr.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

            list.Add(new JaulaCorralViewModel
            {
                Id = reader.GetGuid(0),
                Codigo = reader.GetString(1),
                Nombre = reader.GetString(2),
                EtapaZootecnica = reader.GetString(3),
                CapacidadMaxima = capMax,
                OcupacionActual = ocup,
                CupoDisponible = cupo,
                PorcentajeOcupacion = pct,
                TipoInstalacion = reader.IsDBNull(6) ? "Corral tecnificado" : reader.GetString(6),
                GalponNombre = reader.GetString(7),
                EstadoBadge = estadoBadge,
                EstadoBadgeClass = estadoBadgeClass,
                CerdosAlojados = crotalesList,
                LargoFondoMetros = reader.GetDecimal(9),
                AnchoMetros = reader.GetDecimal(10),
                AreaM2 = reader.GetDecimal(11),
                CapacidadLechones = reader.GetInt32(12),
                CapacidadAdultos = reader.GetInt32(13),
                NumeroJaula = reader.GetInt32(14),
                GalponId = reader.IsDBNull(15) ? null : reader.GetGuid(15),
                Observaciones = reader.GetString(16)
            });
        }

        return list;
    }

    public async Task<CerdosPageViewModel> GetCerdosPageDataAsync(string? etapaFiltro = null, string? busqueda = null)
    {
        await EnsureBaseEntitiesAsync();
        var model = new CerdosPageViewModel();

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Obtener Jaulas / Corrales y Protocolos Sanitarios de BD
        var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
        model.Jaulas = await GetJaulasCorralesAsync();
        model.TotalCapacidadJaulas = model.Jaulas.Sum(j => j.CapacidadMaxima);
        model.TotalOcupacionJaulas = model.Jaulas.Sum(j => j.OcupacionActual);
        model.PctOcupacionGlobal = model.TotalCapacidadJaulas > 0 
            ? Math.Round(((decimal)model.TotalOcupacionJaulas / model.TotalCapacidadJaulas) * 100m, 1) 
            : 0m;

        // 2. Obtener Cerdos Individuales
        string sqlCerdos = @"
            SELECT 
                c.id, c.crotal, c.rfid, c.sexo, c.fecha_nacimiento, c.peso_actual_kg,
                c.etapa_actual, c.jaula_corral_id, j.codigo as jaula_codigo, j.nombre as jaula_nombre,
                COALESCE(g.nombre, 'Sin galpón') as galpon_nombre,
                c.linea_genetica, c.estatus_sanitario, COALESCE(c.observaciones, '') as observaciones,
                COALESCE(c.origen_ingreso, 'nacimiento_granja') as origen_ingreso,
                COALESCE(c.proveedor_compra, '') as proveedor_compra,
                COALESCE(c.costo_compra_usd, 0) as costo_compra_usd,
                COALESCE(l.codigo_lote, '') as lote_codigo,
                COALESCE(c.madre_crotal, '') as madre_crotal,
                COALESCE(c.padre_codigo, '') as padre_codigo,
                COALESCE(c.madre_raza, '') as madre_raza,
                COALESCE(c.padre_raza, '') as padre_raza,
                COALESCE(c.numero_camada, '') as numero_camada,
                c.peso_nacimiento_kg,
                c.fecha_destete,
                COALESCE(c.fin_productivo, COALESCE(l.fin_productivo, 'engorde')) as fin_productivo,
                COALESCE(l.fin_productivo, '') as lote_fin_productivo,
                c.cerda_reproductora_id
            FROM cerdos_individuales c
            LEFT JOIN jaulas_corrales j ON c.jaula_corral_id = j.id
            LEFT JOIN galpones_naves g ON j.galpon_id = g.id
            LEFT JOIN lotes_produccion l ON c.lote_id = l.id
            WHERE c.activo = true ";

        if (!string.IsNullOrWhiteSpace(etapaFiltro) && etapaFiltro != "Todas")
        {
            sqlCerdos += " AND (c.etapa_actual ILIKE @etapa OR j.etapa_zootecnica ILIKE @etapa) ";
        }
        if (!string.IsNullOrWhiteSpace(busqueda))
        {
            sqlCerdos += " AND (c.crotal ILIKE @busq OR c.rfid ILIKE @busq OR j.codigo ILIKE @busq) ";
        }

        sqlCerdos += " ORDER BY c.fecha_nacimiento DESC, c.crotal;";

        await using (var cmd = new NpgsqlCommand(sqlCerdos, conn))
        {
            if (!string.IsNullOrWhiteSpace(etapaFiltro) && etapaFiltro != "Todas")
            {
                cmd.Parameters.AddWithValue("etapa", $"%{etapaFiltro}%");
            }
            if (!string.IsNullOrWhiteSpace(busqueda))
            {
                cmd.Parameters.AddWithValue("busq", $"%{busqueda}%");
            }

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var id = reader.GetGuid(0);
                var crotal = reader.GetString(1);
                var rfid = reader.IsDBNull(2) ? "" : reader.GetString(2);
                var sexo = reader.GetString(3);
                var fechaNac = reader.GetDateTime(4);
                var peso = reader.GetDecimal(5);
                var jaulaId = reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7);
                var jaulaCod = reader.IsDBNull(8) ? "Sin Jaula" : reader.GetString(8);
                var jaulaNom = reader.IsDBNull(9) ? "No asignada" : reader.GetString(9);
                var galpon = reader.GetString(10);
                var genetica = reader.GetString(11);
                var sanitario = reader.GetString(12);
                var obs = reader.GetString(13);
                var origenIng = reader.GetString(14);
                var provCompra = reader.GetString(15);
                var costoCompraUsd = reader.GetDecimal(16);
                var loteCod = reader.GetString(17);
                var madreCrotal = reader.GetString(18);
                var padreCodigo = reader.GetString(19);
                var madreRaza = reader.GetString(20);
                var padreRaza = reader.GetString(21);
                var numCamada = reader.GetString(22);
                decimal? pesoNac = reader.IsDBNull(23) ? null : reader.GetDecimal(23);
                DateTime? fechaDest = reader.IsDBNull(24) ? null : reader.GetDateTime(24);
                var finProductivo = reader.GetString(25);
                var loteFinProductivo = reader.GetString(26);
                Guid? cerdaReprodId = reader.IsDBNull(27) ? null : reader.GetGuid(27);

                // Cálculo zootécnico en tiempo real basado en fecha de nacimiento, peso y protocolos BD
                var calculo = CalcularPlanZootecnico(fechaNac, peso, protocolosDb);

                // Determinar próxima vacuna
                var proxVacuna = calculo.PlanVacunacion.FirstOrDefault(v => v.DiaVidaProgramado >= calculo.DiasVida) 
                                 ?? calculo.PlanVacunacion.LastOrDefault();

                string proxVacunaNombre = proxVacuna?.VacunaBiológico ?? "Plan Completo";
                DateTime? proxVacunaFecha = proxVacuna?.FechaEstimada;
                int proxVacunaDias = proxVacuna != null ? proxVacuna.DiaVidaProgramado - calculo.DiasVida : 0;
                string proxVacunaEstado = proxVacuna?.Estado ?? "Completado";
                string proxVacunaBadge = proxVacuna?.BadgeClass ?? "bg-gray-100 text-gray-700";

                model.Cerdos.Add(new CerdoViewModel
                {
                    Id = id,
                    Crotal = crotal,
                    Rfid = rfid,
                    Sexo = sexo,
                    FechaNacimiento = fechaNac,
                    DiasVida = calculo.DiasVida,
                    PesoActualKg = peso,
                    EtapaActual = calculo.EtapaClasificada,
                    SubEtapa = calculo.SubEtapa,
                    JaulaCorralId = jaulaId,
                    JaulaCodigo = jaulaCod,
                    JaulaNombre = jaulaNom,
                    GalponNombre = galpon,
                    LineaGenetica = genetica,
                    EstatusSanitario = sanitario,
                    Observaciones = obs,
                    OrigenIngreso = origenIng,
                    ProveedorCompra = provCompra,
                    CostoCompraUsd = costoCompraUsd,
                    LoteCodigo = loteCod,
                    FinProductivo = finProductivo,
                    LoteFinProductivo = loteFinProductivo,
                    CerdaReproductoraId = cerdaReprodId,
                    MadreCrotal = madreCrotal,
                    PadreCodigo = padreCodigo,
                    MadreRaza = madreRaza,
                    PadreRaza = padreRaza,
                    NumeroCamada = numCamada,
                    PesoNacimientoKg = pesoNac,
                    FechaDestete = fechaDest,

                    AlimentoTipo = calculo.AlimentoTipo,
                    ConsumoDiarioKg = calculo.ConsumoDiarioKg,
                    ConsumoDiarioGramos = calculo.ConsumoDiarioGramos,
                    TomasAlDia = calculo.TomasAlDia,
                    CantidadPorTomaGramos = calculo.CantidadPorTomaGramos,
                    CantidadPorTomaKg = calculo.CantidadPorTomaKg,
                    HorariosSugeridos = calculo.HorariosSugeridos,
                    RecomendacionNutricional = calculo.RecomendacionNutricional,

                    ProximaVacunaNombre = proxVacunaNombre,
                    ProximaVacunaFecha = proxVacunaFecha,
                    ProximaVacunaDias = proxVacunaDias,
                    ProximaVacunaEstado = proxVacunaEstado,
                    ProximaVacunaBadgeClass = proxVacunaBadge,
                    PlanVacunacion = calculo.PlanVacunacion
                });
            }
        }

        // 3. Métricas Resumen
        model.TotalCerdos = model.Cerdos.Count;
        model.CerdosLactancia = model.Cerdos.Count(c => c.EtapaActual.Contains("Lactancia", StringComparison.OrdinalIgnoreCase));
        model.CerdosPrecebo = model.Cerdos.Count(c => c.EtapaActual.Contains("Precebo", StringComparison.OrdinalIgnoreCase));
        model.CerdosCrecimiento = model.Cerdos.Count(c => c.EtapaActual.Contains("Crecimiento", StringComparison.OrdinalIgnoreCase));
        model.CerdosEngorde = model.Cerdos.Count(c => c.EtapaActual.Contains("Engorde", StringComparison.OrdinalIgnoreCase));
        model.CerdosGestacion = model.Cerdos.Count(c => c.EtapaActual.Contains("Gestación", StringComparison.OrdinalIgnoreCase));
        model.VacunacionesUrgentesHoy = model.Cerdos.Count(c => c.ProximaVacunaEstado.Contains("URGENTE", StringComparison.OrdinalIgnoreCase));

        return model;
    }

    public async Task<CerdoViewModel?> GetCerdoByIdAsync(Guid id)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string sql = @"
            SELECT 
                c.id, c.crotal, c.rfid, c.sexo, c.fecha_nacimiento, c.peso_actual_kg,
                c.etapa_actual, c.jaula_corral_id, j.codigo as jaula_codigo, j.nombre as jaula_nombre,
                COALESCE(g.nombre, 'Sin galpón') as galpon_nombre,
                c.linea_genetica, c.estatus_sanitario, COALESCE(c.observaciones, '') as observaciones
            FROM cerdos_individuales c
            LEFT JOIN jaulas_corrales j ON c.jaula_corral_id = j.id
            LEFT JOIN galpones_naves g ON j.galpon_id = g.id
            WHERE c.id = @id AND c.activo = true;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync();

        if (await reader.ReadAsync())
        {
            var cid = reader.GetGuid(0);
            var crotal = reader.GetString(1);
            var rfid = reader.IsDBNull(2) ? "" : reader.GetString(2);
            var sexo = reader.GetString(3);
            var fechaNac = reader.GetDateTime(4);
            var peso = reader.GetDecimal(5);
            var jaulaId = reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7);
            var jaulaCod = reader.IsDBNull(8) ? "Sin Jaula" : reader.GetString(8);
            var jaulaNom = reader.IsDBNull(9) ? "No asignada" : reader.GetString(9);
            var galpon = reader.GetString(10);
            var genetica = reader.GetString(11);
            var sanitario = reader.GetString(12);
            var obs = reader.GetString(13);

            var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
            var calculo = CalcularPlanZootecnico(fechaNac, peso, protocolosDb);

            var proxVacuna = calculo.PlanVacunacion.FirstOrDefault(v => v.DiaVidaProgramado >= calculo.DiasVida) 
                             ?? calculo.PlanVacunacion.LastOrDefault();

            return new CerdoViewModel
            {
                Id = cid,
                Crotal = crotal,
                Rfid = rfid,
                Sexo = sexo,
                FechaNacimiento = fechaNac,
                DiasVida = calculo.DiasVida,
                PesoActualKg = peso,
                EtapaActual = calculo.EtapaClasificada,
                SubEtapa = calculo.SubEtapa,
                JaulaCorralId = jaulaId,
                JaulaCodigo = jaulaCod,
                JaulaNombre = jaulaNom,
                GalponNombre = galpon,
                LineaGenetica = genetica,
                EstatusSanitario = sanitario,
                Observaciones = obs,

                AlimentoTipo = calculo.AlimentoTipo,
                ConsumoDiarioKg = calculo.ConsumoDiarioKg,
                ConsumoDiarioGramos = calculo.ConsumoDiarioGramos,
                TomasAlDia = calculo.TomasAlDia,
                CantidadPorTomaGramos = calculo.CantidadPorTomaGramos,
                CantidadPorTomaKg = calculo.CantidadPorTomaKg,
                HorariosSugeridos = calculo.HorariosSugeridos,
                RecomendacionNutricional = calculo.RecomendacionNutricional,

                ProximaVacunaNombre = proxVacuna?.VacunaBiológico ?? "Plan Completo",
                ProximaVacunaFecha = proxVacuna?.FechaEstimada,
                ProximaVacunaDias = proxVacuna != null ? proxVacuna.DiaVidaProgramado - calculo.DiasVida : 0,
                ProximaVacunaEstado = proxVacuna?.Estado ?? "Completado",
                ProximaVacunaBadgeClass = proxVacuna?.BadgeClass ?? "bg-gray-100 text-gray-700",
                PlanVacunacion = calculo.PlanVacunacion
            };
        }

        return null;
    }

    public async Task<bool> GuardarCerdoAsync(CerdoInputModel input)
    {
        if (input == null || string.IsNullOrWhiteSpace(input.Crotal)) return false;
        await EnsureBaseEntitiesAsync();

        await using var conn = CreateConnection();
        await conn.OpenAsync();
        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

        // Resolver galpón desde jaula si fue asignada
        Guid? galponId = null;
        if (input.JaulaCorralId.HasValue && input.JaulaCorralId != Guid.Empty)
        {
            await using var cmdG = new NpgsqlCommand("SELECT galpon_id, granja_id FROM jaulas_corrales WHERE id = @jid LIMIT 1;", conn);
            cmdG.Parameters.AddWithValue("jid", input.JaulaCorralId.Value);
            await using var rG = await cmdG.ExecuteReaderAsync();
            if (await rG.ReadAsync())
            {
                if (!rG.IsDBNull(0)) galponId = rG.GetGuid(0);
                granjaId = rG.GetGuid(1);
            }
        }

        var esCompra = string.Equals(input.OrigenIngreso, "compra_externa", StringComparison.OrdinalIgnoreCase);
        var origenClean = esCompra ? "compra_externa" : "nacimiento_granja";
        var costoUsd = esCompra && input.CostoCompra > 0
            ? (string.Equals(input.MonedaCosto, "USD", StringComparison.OrdinalIgnoreCase)
                ? Math.Round(input.CostoCompra, 2)
                : Math.Round(input.CostoCompra / 36.80m, 2))
            : 0m;
        var provClean = esCompra && !string.IsNullOrWhiteSpace(input.ProveedorCompra) ? input.ProveedorCompra.Trim() : null;
        var factClean = esCompra && !string.IsNullOrWhiteSpace(input.NumeroFacturaCompra) ? input.NumeroFacturaCompra.Trim() : null;

        // Calcular etapa zootécnica real a partir de fecha de nacimiento y protocolos BD
        var protocolosDb = await GetProtocolosSanitariosCacheadosAsync();
        var calc = CalcularPlanZootecnico(input.FechaNacimiento, input.PesoActualKg, protocolosDb);
        bool esHembraApartada = input.ApartarComoReproductora && string.Equals(input.Sexo, "Hembra", StringComparison.OrdinalIgnoreCase);
        var finProdClean = esHembraApartada ? "reproduccion" : NormalizeFinProductivo(input.FinProductivo, calc.EtapaClasificada);

        string sql;
        bool esNuevo = !input.Id.HasValue || input.Id == Guid.Empty;
        if (esNuevo)
        {
            sql = @"
                INSERT INTO cerdos_individuales (
                    granja_id, crotal, rfid, sexo, fecha_nacimiento, peso_actual_kg, etapa_actual,
                    jaula_corral_id, galpon_id, lote_id, linea_genetica, estatus_sanitario, observaciones,
                    origen_ingreso, proveedor_compra, costo_compra_usd, numero_factura_compra,
                    madre_crotal, padre_codigo, madre_raza, padre_raza, numero_camada, peso_nacimiento_kg, fecha_destete,
                    fin_productivo,
                    activo, created_at, updated_at
                ) VALUES (
                    @granja, @crotal, @rfid, @sexo, @fechaNac, @peso, @etapa,
                    @jaulaId, @galponId, @loteId, @linea, @sanitario, @obs,
                    @origen, @prov, @costoUsd, @factura,
                    @madreCrotal, @padreCodigo, @madreRaza, @padreRaza, @numCamada, @pesoNac, @fechaDest,
                    @finProd,
                    true, NOW(), NOW()
                ) ON CONFLICT (crotal) DO UPDATE 
                SET rfid = EXCLUDED.rfid, sexo = EXCLUDED.sexo, fecha_nacimiento = EXCLUDED.fecha_nacimiento,
                    peso_actual_kg = EXCLUDED.peso_actual_kg, etapa_actual = EXCLUDED.etapa_actual,
                    jaula_corral_id = EXCLUDED.jaula_corral_id, galpon_id = EXCLUDED.galpon_id,
                    lote_id = COALESCE(EXCLUDED.lote_id, cerdos_individuales.lote_id),
                    linea_genetica = EXCLUDED.linea_genetica, estatus_sanitario = EXCLUDED.estatus_sanitario,
                    observaciones = EXCLUDED.observaciones, origen_ingreso = EXCLUDED.origen_ingreso,
                    proveedor_compra = EXCLUDED.proveedor_compra, costo_compra_usd = EXCLUDED.costo_compra_usd,
                    numero_factura_compra = EXCLUDED.numero_factura_compra,
                    madre_crotal = COALESCE(EXCLUDED.madre_crotal, cerdos_individuales.madre_crotal),
                    padre_codigo = COALESCE(EXCLUDED.padre_codigo, cerdos_individuales.padre_codigo),
                    madre_raza = COALESCE(EXCLUDED.madre_raza, cerdos_individuales.madre_raza),
                    padre_raza = COALESCE(EXCLUDED.padre_raza, cerdos_individuales.padre_raza),
                    numero_camada = COALESCE(EXCLUDED.numero_camada, cerdos_individuales.numero_camada),
                    peso_nacimiento_kg = COALESCE(EXCLUDED.peso_nacimiento_kg, cerdos_individuales.peso_nacimiento_kg),
                    fecha_destete = COALESCE(EXCLUDED.fecha_destete, cerdos_individuales.fecha_destete),
                    fin_productivo = EXCLUDED.fin_productivo,
                    activo = true, updated_at = NOW()
                RETURNING id;";
        }
        else
        {
            sql = @"
                UPDATE cerdos_individuales
                SET crotal = @crotal, rfid = @rfid, sexo = @sexo, fecha_nacimiento = @fechaNac,
                    peso_actual_kg = @peso, etapa_actual = @etapa, jaula_corral_id = @jaulaId,
                    galpon_id = COALESCE(@galponId, galpon_id),
                    lote_id = COALESCE(@loteId, lote_id),
                    linea_genetica = @linea, estatus_sanitario = @sanitario, observaciones = @obs,
                    origen_ingreso = @origen, proveedor_compra = @prov,
                    costo_compra_usd = @costoUsd, numero_factura_compra = @factura,
                    madre_crotal = @madreCrotal, padre_codigo = @padreCodigo,
                    madre_raza = @madreRaza, padre_raza = @padreRaza,
                    numero_camada = @numCamada, peso_nacimiento_kg = @pesoNac, fecha_destete = @fechaDest,
                    fin_productivo = @finProd,
                    activo = true, updated_at = NOW()
                WHERE id = @id
                RETURNING id;";
        }

        Guid? savedCerdoId = input.Id;
        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("crotal", input.Crotal.Trim().ToUpperInvariant());
            cmd.Parameters.AddWithValue("rfid", string.IsNullOrWhiteSpace(input.Rfid) ? (object)DBNull.Value : input.Rfid.Trim());
            cmd.Parameters.AddWithValue("sexo", string.IsNullOrWhiteSpace(input.Sexo) ? "Hembra" : input.Sexo);
            cmd.Parameters.AddWithValue("fechaNac", input.FechaNacimiento.Date);
            cmd.Parameters.AddWithValue("peso", input.PesoActualKg);
            cmd.Parameters.AddWithValue("etapa", calc.EtapaClasificada);
            cmd.Parameters.AddWithValue("jaulaId", input.JaulaCorralId.HasValue && input.JaulaCorralId != Guid.Empty ? (object)input.JaulaCorralId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("galponId", galponId.HasValue ? (object)galponId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("loteId", input.LoteId.HasValue && input.LoteId != Guid.Empty ? (object)input.LoteId.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("linea", string.IsNullOrWhiteSpace(input.LineaGenetica) ? "Topigs Norsvin 70" : input.LineaGenetica);
            cmd.Parameters.AddWithValue("sanitario", string.IsNullOrWhiteSpace(input.EstatusSanitario) ? "Saludable" : input.EstatusSanitario);
            cmd.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? "" : input.Observaciones);
            cmd.Parameters.AddWithValue("origen", origenClean);
            cmd.Parameters.AddWithValue("prov", (object?)provClean ?? DBNull.Value);
            cmd.Parameters.AddWithValue("costoUsd", costoUsd);
            cmd.Parameters.AddWithValue("factura", (object?)factClean ?? DBNull.Value);
            cmd.Parameters.AddWithValue("madreCrotal", string.IsNullOrWhiteSpace(input.MadreCrotal) ? (object)DBNull.Value : input.MadreCrotal.Trim().ToUpperInvariant());
            cmd.Parameters.AddWithValue("padreCodigo", string.IsNullOrWhiteSpace(input.PadreCodigo) ? (object)DBNull.Value : input.PadreCodigo.Trim().ToUpperInvariant());
            cmd.Parameters.AddWithValue("madreRaza", string.IsNullOrWhiteSpace(input.MadreRaza) ? (object)DBNull.Value : input.MadreRaza.Trim());
            cmd.Parameters.AddWithValue("padreRaza", string.IsNullOrWhiteSpace(input.PadreRaza) ? (object)DBNull.Value : input.PadreRaza.Trim());
            cmd.Parameters.AddWithValue("numCamada", string.IsNullOrWhiteSpace(input.NumeroCamada) ? (object)DBNull.Value : input.NumeroCamada.Trim().ToUpperInvariant());
            cmd.Parameters.Add(new NpgsqlParameter("pesoNac", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = input.PesoNacimientoKg.HasValue && input.PesoNacimientoKg > 0 ? (object)input.PesoNacimientoKg.Value : DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("fechaDest", NpgsqlTypes.NpgsqlDbType.Date) { Value = input.FechaDestete.HasValue ? (object)input.FechaDestete.Value.Date : DBNull.Value });
            cmd.Parameters.AddWithValue("finProd", finProdClean);

            if (!esNuevo)
            {
                cmd.Parameters.AddWithValue("id", input.Id!.Value);
            }

            var resId = await cmd.ExecuteScalarAsync();
            if (resId is Guid gSaved) savedCerdoId = gSaved;
        }

        if (esNuevo && esCompra && input.RegistrarGastoFinanzas && costoUsd > 0)
        {
            await RegistrarGastoCompraAnimalesAsync(
                conn, null, granjaId, input.LoteId, 1, costoUsd,
                provClean ?? "Proveedor Externo", factClean,
                $"Compra individual cerdo {input.Crotal.Trim().ToUpperInvariant()} ({input.PesoActualKg:N1} kg)");
        }

        // Actualizar contador de ocupación en jaulas
        string sqlUpdateOcup = @"
            UPDATE jaulas_corrales j
            SET ocupacion_actual = (
                SELECT COUNT(*) FROM cerdos_individuales c 
                WHERE c.jaula_corral_id = j.id AND c.activo = true
            );";
        await using (var cmdOcup = new NpgsqlCommand(sqlUpdateOcup, conn))
        {
            await cmdOcup.ExecuteNonQueryAsync();
        }

        if (esHembraApartada && savedCerdoId.HasValue && savedCerdoId.Value != Guid.Empty)
        {
            await ApartarCerdaComoReproductoraAsync(
                savedCerdoId.Value, "primeriza_reemplazo", galponId, null, DateTime.Today, 0, input.Observaciones);
        }

        InvalidarCachesOperativos();
        return true;
    }

    public async Task<bool> EliminarCerdoAsync(Guid id)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string sql = "UPDATE cerdos_individuales SET activo = false, updated_at = NOW() WHERE id = @id;";
        await using (var cmd = new NpgsqlCommand(sql, conn))
        {
            cmd.Parameters.AddWithValue("id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        string sqlUpdateOcup = @"
            UPDATE jaulas_corrales j
            SET ocupacion_actual = (
                SELECT COUNT(*) FROM cerdos_individuales c 
                WHERE c.jaula_corral_id = j.id AND c.activo = true
            );";
        await using (var cmdOcup = new NpgsqlCommand(sqlUpdateOcup, conn))
        {
            await cmdOcup.ExecuteNonQueryAsync();
        }

        InvalidarCachesOperativos();
        return true;
    }

    // =========================================================================
    // 8. CRONOGRAMA, TAREAS, HORARIOS Y CENTRO DE NOTIFICACIONES EN VIVO
    // =========================================================================

    public async Task<bool> RegistrarBajaMortalidadAsync(BajaMortalidadInputModel input)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        string sql = @"
            INSERT INTO registro_bajas_mortalidad (
                granja_id, crotal, lote_codigo, galpon_nombre, causa_muerte,
                peso_kg, etapa_zootecnica, necropsia_realizada, hallazgos_necropsia,
                registrado_por, observaciones, fecha_baja
            ) VALUES (
                @granja, @crotal, @lote, @galpon, @causa,
                @peso, @etapa, @necropsia, @hallazgos,
                @reg, @obs, COALESCE(@fecha, NOW())
            );

            -- Marcar inactivo en cerdos individuales si existe
            UPDATE cerdos_individuales
            SET activo = false, estatus_sanitario = 'Baja: ' || @causa, updated_at = NOW()
            WHERE crotal = @crotal;

            -- Registrar alerta preventiva
            INSERT INTO alertas_operativas_desviaciones (
                granja_id, tipo_alerta, nivel_severidad, descripcion, valor_detectado, umbral_esperado, estado
            ) VALUES (
                @granja, 'mortalidad_anormal', 'preventiva', 
                'Baja reportada en campo: Animal ' || @crotal || ' por ' || @causa,
                '1 baja (' || @etapa || ')', 'Tasa esperada < 1.5%', 'abierta'
            );";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("granja", granjaId);
        cmd.Parameters.AddWithValue("crotal", input.Crotal.Trim());
        cmd.Parameters.AddWithValue("lote", (object?)input.LoteCodigo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("galpon", (object?)input.GalponNombre ?? DBNull.Value);
        cmd.Parameters.AddWithValue("causa", input.CausaMuerte);
        cmd.Parameters.AddWithValue("peso", input.PesoKg);
        cmd.Parameters.AddWithValue("etapa", input.EtapaZootecnica);
        cmd.Parameters.AddWithValue("necropsia", input.NecropsiaRealizada);
        cmd.Parameters.AddWithValue("hallazgos", (object?)input.HallazgosNecropsia ?? DBNull.Value);
        cmd.Parameters.AddWithValue("reg", input.RegistradoPor);
        cmd.Parameters.AddWithValue("obs", (object?)input.Observaciones ?? DBNull.Value);
        cmd.Parameters.Add(new NpgsqlParameter("fecha", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)input.FechaBaja ?? DBNull.Value });

        await cmd.ExecuteNonQueryAsync();
        InvalidarCachesOperativos();
        return true;
    }

    public async Task<List<NotificacionCentroItem>> GetNotificacionesActivasAsync(string? rolRaw = null, string? nombreUsuario = null)
    {
        await EnsureBaseEntitiesAsync();
        var rol = ResolveRole(rolRaw);
        var usuarioNom = ResolveUserName(nombreUsuario);
        bool esAdmin = rol == AppRoles.Administrador;
        bool esVet = rol == AppRoles.Veterinario;
        bool esOp = rol == AppRoles.Operario;

        // Deduplicación intra-petición (_Layout + PageModel comparten la misma consulta sin tocar BD dos veces)
        var reqKey = $"agropig:req_notif:{rol}:{usuarioNom}";
        if (_http.HttpContext?.Items.TryGetValue(reqKey, out var cachedReq) == true && cachedReq is List<NotificacionCentroItem> reqList)
            return reqList;

        var list = await _cache.GetOrCreateAsync(CacheKey("notif", rol, usuarioNom), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            var items = new List<NotificacionCentroItem>();

            await using var conn = CreateConnection();
            await conn.OpenAsync();

            // 1. Alertas operativas abiertas filtradas por rol en SQL
            try
            {
                var alertaSqlFilter = esOp
                    ? " AND tipo_alerta NOT IN ('desviacion_financiera', 'protocolo_sanitario', 'mortalidad_anormal') "
                    : (esVet ? " AND tipo_alerta <> 'desviacion_financiera' " : "");
                string sqlAlertas = $@"
                    SELECT id, tipo_alerta, nivel_severidad, descripcion, fecha_deteccion, estado
                    FROM alertas_operativas_desviaciones
                    WHERE estado = 'abierta'
                    {alertaSqlFilter}
                    ORDER BY fecha_deteccion DESC LIMIT 10;";
                await using var cmd = new NpgsqlCommand(sqlAlertas, conn);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var tipo = reader.GetString(1);
                    var titulo = tipo switch
                    {
                        "desviacion_financiera" => "Desviación Presupuestal",
                        "protocolo_sanitario" => "Protocolo Sanitario Pendiente",
                        "sobreconsumo_alimento" => "Sobreconsumo en Tolvas",
                        "anomalia_ambiental" => "Alerta Ambiental Galpón",
                        "mortalidad_anormal" => "Registro Sanitario de Baja",
                        _ => "Alerta Operativa"
                    };

                    items.Add(new NotificacionCentroItem
                    {
                        Id = reader.GetGuid(0),
                        Titulo = titulo,
                        Mensaje = reader.GetString(3),
                        Tipo = tipo,
                        Severidad = reader.GetString(2),
                        FechaHora = reader.GetDateTime(4),
                        Leida = false,
                        UrlDestino = tipo switch
                        {
                            "protocolo_sanitario" => "/Calendario",
                            "desviacion_financiera" => "/Presupuestos",
                            "mortalidad_anormal" => "/Cerdos",
                            "sobreconsumo_alimento" => "/Inventario",
                            _ => "/"
                        }
                    });
                }
            }
            catch { /* Resiliente */ }

            // 2. Partos inminentes (< 48 hrs o retrasados) — solo Administrador y Veterinario
            if (esAdmin || esVet)
            {
                try
                {
                    string sqlPartos = @"
                        SELECT s.id, c.caravana, s.fecha_parto_estimada, COALESCE(c.jaula_numero, 'Sin jaula')
                        FROM servicios_inseminacion s
                        JOIN cerdas_reproductoras c ON s.cerda_id = c.id
                        WHERE s.resultado_concepcion = 'confirmada_positiva' 
                          AND s.fecha_parto_estimada <= CURRENT_DATE + INTERVAL '2 days'
                          AND NOT EXISTS (SELECT 1 FROM partos p WHERE p.cerda_id = s.cerda_id AND p.fecha_hora_parto >= s.fecha_servicio)
                        ORDER BY s.fecha_parto_estimada ASC LIMIT 5;";
                    await using var cmdPartos = new NpgsqlCommand(sqlPartos, conn);
                    await using var rPartos = await cmdPartos.ExecuteReaderAsync();
                    while (await rPartos.ReadAsync())
                    {
                        var caravana = rPartos.GetString(1);
                        var fep = rPartos.GetDateTime(2);
                        var jaula = rPartos.GetString(3);
                        var diasFaltan = (fep.Date - DateTime.Today).TotalDays;

                        string msg = diasFaltan < 0
                            ? $"Cerda {caravana} en {jaula}: Fecha de parto sobrepasada por {Math.Abs((int)diasFaltan)} días. Requiere monitoreo veterinario."
                            : diasFaltan == 0
                                ? $"Cerda {caravana} en {jaula}: Fecha Estimada de Parto es HOY. Preparar kit de parto y lámpara infrarroja."
                                : $"Cerda {caravana} en {jaula}: Parto programado para mañana ({fep:dd/MM}). Verificar traslado a maternidad.";

                        items.Add(new NotificacionCentroItem
                        {
                            Id = Guid.NewGuid(),
                            Titulo = "Parto Inminente en Maternidad",
                            Mensaje = msg,
                            Tipo = "reproduccion",
                            Severidad = diasFaltan <= 0 ? "critica" : "preventiva",
                            FechaHora = DateTime.Now,
                            Leida = false,
                            UrlDestino = "/Reproduccion"
                        });
                    }
                }
                catch { /* Resiliente */ }
            }

            // 3. Tareas prioritarias pendientes de hoy filtradas por rol en SQL
            try
            {
                var tareaSqlFilter = esOp
                    ? " AND (COALESCE(asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                    : (esVet
                        ? " AND (COALESCE(asignado_a_rol, '') IN ('Veterinario', 'director_veterinario', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) "
                        : "");
                string sqlTareasUrg = $@"
                    SELECT id, titulo, hora_programada, tipo_actividad, COALESCE(galpon_nombre, 'Área General')
                    FROM tareas_actividades_granja
                    WHERE fecha_programada = CURRENT_DATE 
                      AND estado IN ('pendiente', 'en_progreso')
                      AND lower(prioridad) IN ('urgente', 'alta')
                    {tareaSqlFilter}
                    ORDER BY hora_programada ASC LIMIT 5;";
                await using var cmdT = new NpgsqlCommand(sqlTareasUrg, conn);
                if (esOp || esVet)
                    cmdT.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(usuarioNom) ? "" : $"%{usuarioNom}%");
                await using var rT = await cmdT.ExecuteReaderAsync();
                while (await rT.ReadAsync())
                {
                    items.Add(new NotificacionCentroItem
                    {
                        Id = rT.GetGuid(0),
                        Titulo = $"Tarea Prioritaria ({rT.GetString(2)})",
                        Mensaje = $"{rT.GetString(1)} en {rT.GetString(4)}",
                        Tipo = "tarea",
                        Severidad = "preventiva",
                        FechaHora = DateTime.Now,
                        Leida = false,
                        UrlDestino = "/Calendario"
                    });
                }
            }
            catch { /* Resiliente */ }

            // 4. Alertas operativas dinámicas en tiempo real (silos <20%, stock mínimo, jaulas en sobrecupo)
            try
            {
                await EvaluarAlertasOperativasDinamicasAsync(conn, esAdmin, esVet, items);
            }
            catch { /* Resiliente */ }

            return items;
        }) ?? new List<NotificacionCentroItem>();

        if (_http.HttpContext != null)
            _http.HttpContext.Items[reqKey] = list;

        return list;
    }

    public async Task<bool> ResolverNotificacionAsync(Guid id, string? rolRaw = null)
    {
        var rol = ResolveRole(rolRaw);
        bool esVet = rol == AppRoles.Veterinario;
        bool esOp = rol == AppRoles.Operario;

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var alertaSqlFilter = esOp
            ? " AND tipo_alerta NOT IN ('desviacion_financiera', 'protocolo_sanitario', 'mortalidad_anormal') "
            : (esVet ? " AND tipo_alerta <> 'desviacion_financiera' " : "");

        await using var cmd = new NpgsqlCommand($@"
            UPDATE alertas_operativas_desviaciones 
            SET estado = 'resuelta', fecha_resolucion = NOW(), resuelto_por_id = @user
            WHERE id = @id {alertaSqlFilter};", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("user", CurrentUserIdDb);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok;
    }

    public async Task<CalendarioPageViewModel> GetCalendarioPageDataAsync(
        DateTime? fecha = null, 
        int? mes = null, 
        int? anio = null, 
        string? tipo = null, 
        string? estado = null, 
        string? rol = null,
        string? rolUsuarioActual = null,
        string? nombreUsuarioActual = null)
    {
        await EnsureBaseEntitiesAsync();
        var model = new CalendarioPageViewModel();
        var hoy = DateTime.Today;
        model.FechaSeleccionada = fecha ?? hoy;
        model.MesSeleccionado = mes ?? model.FechaSeleccionada.Month;
        model.AnioSeleccionado = anio ?? model.FechaSeleccionada.Year;
        model.FiltroTipo = tipo;
        model.FiltroEstado = estado;

        var callerRol = ResolveRole(rolUsuarioActual);
        var callerName = ResolveUserName(nombreUsuarioActual);
        bool esAdminActual = callerRol == AppRoles.Administrador;
        bool esOperarioActual = callerRol == AppRoles.Operario;

        // El Operario no puede escalar el filtro a otros roles ni consultar agenda ajena
        string? filtroRolEfectivo = esOperarioActual ? "Operario" : rol;
        model.FiltroRol = filtroRolEfectivo;

        var roleSqlFilter = esAdminActual ? "" : " AND tipo_actividad <> 'Finanzas' ";
        string? rolAliasAlt = null;
        if (esOperarioActual)
        {
            roleSqlFilter += " AND (COALESCE(asignado_a_rol, '') IN ('Operario', 'operario_galpon', 'Ambos', '') OR (@uPat <> '' AND asignado_a_nombre ILIKE @uPat)) ";
        }
        else if (!string.IsNullOrWhiteSpace(filtroRolEfectivo) && filtroRolEfectivo != "Todos")
        {
            rolAliasAlt = filtroRolEfectivo switch
            {
                "Veterinario" => AppRoles.Veterinario,
                "Operario" => AppRoles.Operario,
                "Administrador" => AppRoles.Administrador,
                _ => filtroRolEfectivo
            };
            roleSqlFilter += " AND (asignado_a_rol ILIKE @rol OR asignado_a_rol ILIKE @rolAlt OR COALESCE(asignado_a_rol, '') IN ('', 'Ambos')) ";
        }

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var inicioMes = new DateTime(model.AnioSeleccionado, model.MesSeleccionado, 1);
        var finMes = inicioMes.AddMonths(1).AddDays(-1);
        var matDesde = model.FechaSeleccionada.Date < inicioMes ? model.FechaSeleccionada.Date : inicioMes;
        var matHasta = model.FechaSeleccionada.Date > finMes ? model.FechaSeleccionada.Date : finMes;
        await MaterializarRutinasEnRangoAsync(conn, matDesde, matHasta);
        if (esAdminActual)
        {
            var mesCal = $"{model.AnioSeleccionado:D4}-{model.MesSeleccionado:D2}";
            await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesCal, asegurarPresupuestoSiVacio: true);
            var mesFechaSel = model.FechaSeleccionada.ToString("yyyy-MM");
            if (mesFechaSel != mesCal)
                await SincronizarCuotasFijasEnAgendaMesAsync(conn, mesFechaSel, asegurarPresupuestoSiVacio: true);
        }

        // 1. Tareas del Horario del Día Seleccionado
        string sqlDia = @"
            SELECT 
                id, titulo, descripcion, tipo_actividad, prioridad, estado,
                fecha_programada, hora_programada, COALESCE(galpon_nombre, ''),
                COALESCE(lote_codigo, ''), COALESCE(cerda_caravana, ''),
                COALESCE(asignado_a_nombre, ''), COALESCE(asignado_a_rol, ''),
                COALESCE(completado_por, ''), fecha_completado, COALESCE(observaciones, ''),
                rutina_id
            FROM tareas_actividades_granja
            WHERE fecha_programada = @fecha ";

        if (!string.IsNullOrWhiteSpace(tipo) && tipo != "Todos") sqlDia += " AND tipo_actividad ILIKE @tipo ";
        if (!string.IsNullOrWhiteSpace(estado) && estado != "Todos") sqlDia += " AND estado = @estado ";
        sqlDia += roleSqlFilter;
        sqlDia += " ORDER BY hora_programada ASC, prioridad DESC;";

        await using (var cmd = new NpgsqlCommand(sqlDia, conn))
        {
            cmd.Parameters.AddWithValue("fecha", model.FechaSeleccionada.Date);
            if (!string.IsNullOrWhiteSpace(tipo) && tipo != "Todos") cmd.Parameters.AddWithValue("tipo", tipo);
            if (!string.IsNullOrWhiteSpace(estado) && estado != "Todos") cmd.Parameters.AddWithValue("estado", estado);
            if (esOperarioActual)
                cmd.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(callerName) ? "" : $"%{callerName}%");
            else if (!string.IsNullOrWhiteSpace(filtroRolEfectivo) && filtroRolEfectivo != "Todos")
            {
                cmd.Parameters.AddWithValue("rol", filtroRolEfectivo);
                cmd.Parameters.AddWithValue("rolAlt", rolAliasAlt ?? filtroRolEfectivo);
            }

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                model.TareasHorarioDia.Add(new TareaActividadItem
                {
                    Id = reader.GetGuid(0),
                    Titulo = reader.GetString(1),
                    Descripcion = reader.IsDBNull(2) ? "" : reader.GetString(2),
                    TipoActividad = reader.GetString(3),
                    Prioridad = reader.GetString(4),
                    Estado = reader.GetString(5),
                    FechaProgramada = reader.GetDateTime(6),
                    HoraProgramada = reader.GetString(7),
                    GalponNombre = reader.GetString(8),
                    LoteCodigo = reader.GetString(9),
                    CerdaCaravana = reader.GetString(10),
                    AsignadoANombre = reader.GetString(11),
                    AsignadoARol = reader.GetString(12),
                    CompletadoPor = reader.GetString(13),
                    FechaCompletado = reader.IsDBNull(14) ? null : reader.GetDateTime(14),
                    Observaciones = reader.GetString(15),
                    RutinaId = reader.IsDBNull(16) ? null : reader.GetGuid(16)
                });
            }
        }

        // 2. Tareas del Mes para la Rejilla de Calendario (mismos filtros por rol y tipo/estado)
        string sqlMes = @"
            SELECT 
                id, titulo, tipo_actividad, prioridad, estado, fecha_programada, hora_programada
            FROM tareas_actividades_granja
            WHERE fecha_programada BETWEEN @inicio AND @fin ";
        if (!string.IsNullOrWhiteSpace(tipo) && tipo != "Todos") sqlMes += " AND tipo_actividad ILIKE @tipo ";
        if (!string.IsNullOrWhiteSpace(estado) && estado != "Todos") sqlMes += " AND estado = @estado ";
        sqlMes += roleSqlFilter;
        sqlMes += " ORDER BY fecha_programada ASC, hora_programada ASC;";

        await using (var cmdMes = new NpgsqlCommand(sqlMes, conn))
        {
            cmdMes.Parameters.AddWithValue("inicio", inicioMes);
            cmdMes.Parameters.AddWithValue("fin", finMes);
            if (!string.IsNullOrWhiteSpace(tipo) && tipo != "Todos") cmdMes.Parameters.AddWithValue("tipo", tipo);
            if (!string.IsNullOrWhiteSpace(estado) && estado != "Todos") cmdMes.Parameters.AddWithValue("estado", estado);
            if (esOperarioActual)
                cmdMes.Parameters.AddWithValue("uPat", string.IsNullOrWhiteSpace(callerName) ? "" : $"%{callerName}%");
            else if (!string.IsNullOrWhiteSpace(filtroRolEfectivo) && filtroRolEfectivo != "Todos")
            {
                cmdMes.Parameters.AddWithValue("rol", filtroRolEfectivo);
                cmdMes.Parameters.AddWithValue("rolAlt", rolAliasAlt ?? filtroRolEfectivo);
            }

            await using var rMes = await cmdMes.ExecuteReaderAsync();
            while (await rMes.ReadAsync())
            {
                model.TareasMes.Add(new TareaActividadItem
                {
                    Id = rMes.GetGuid(0),
                    Titulo = rMes.GetString(1),
                    TipoActividad = rMes.GetString(2),
                    Prioridad = rMes.GetString(3),
                    Estado = rMes.GetString(4),
                    FechaProgramada = rMes.GetDateTime(5),
                    HoraProgramada = rMes.GetString(6)
                });
            }
        }

        // 3. Contadores
        model.TareasHoyTotal = model.TareasHorarioDia.Count;
        model.TareasHoyPendientes = model.TareasHorarioDia.Count(t => !t.EstaCompletada);
        model.TareasHoyCompletadas = model.TareasHorarioDia.Count(t => t.EstaCompletada);
        model.TareasUrgentes = model.TareasHorarioDia.Count(t => t.EsUrgente && !t.EstaCompletada);

        // 4. Notificaciones reutilizadas desde caché filtrada por rol
        model.Notificaciones = await GetNotificacionesActivasAsync(callerRol, callerName);

        // 5. Selectores para modal de nueva tarea
        await using (var cmdG = new NpgsqlCommand("SELECT nombre FROM galpones_naves WHERE activo = true ORDER BY nombre;", conn))
        await using (var rG = await cmdG.ExecuteReaderAsync())
        {
            while (await rG.ReadAsync()) model.GalponesDisponibles.Add(rG.GetString(0));
        }

        await using (var cmdL = new NpgsqlCommand("SELECT codigo_lote FROM lotes_produccion WHERE estado = 'activo' ORDER BY codigo_lote;", conn))
        await using (var rL = await cmdL.ExecuteReaderAsync())
        {
            while (await rL.ReadAsync()) model.LotesDisponibles.Add(rL.GetString(0));
        }

        await using (var cmdU = new NpgsqlCommand("SELECT nombre, rol FROM usuarios_operadores WHERE activo = true ORDER BY nombre;", conn))
        await using (var rU = await cmdU.ExecuteReaderAsync())
        {
            while (await rU.ReadAsync()) model.OperadoresDisponibles.Add($"{rU.GetString(0)} ({rU.GetString(1)})");
        }

        model.RutinasRecurrentes = await GetRutinasRecurrentesAsync(conn);

        return model;
    }

    public async Task<bool> GuardarTareaAsync(TareaActividadInputModel input)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        Guid granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        if (input.Id.HasValue && input.Id.Value != Guid.Empty)
        {
            string sqlUp = @"
                UPDATE tareas_actividades_granja
                SET titulo = @titulo,
                    descripcion = @desc,
                    tipo_actividad = @tipo,
                    prioridad = @prio,
                    estado = @estado,
                    fecha_programada = @fecha,
                    hora_programada = @hora,
                    galpon_nombre = @galpon,
                    lote_codigo = @lote,
                    cerda_caravana = @cerda,
                    asignado_a_nombre = @asigNom,
                    asignado_a_rol = @asigRol,
                    observaciones = @obs
                WHERE id = @id;";
            await using var cmd = new NpgsqlCommand(sqlUp, conn);
            cmd.Parameters.AddWithValue("id", input.Id.Value);
            cmd.Parameters.AddWithValue("titulo", input.Titulo.Trim());
            cmd.Parameters.AddWithValue("desc", (object?)input.Descripcion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("tipo", input.TipoActividad);
            cmd.Parameters.AddWithValue("prio", input.Prioridad);
            cmd.Parameters.AddWithValue("estado", input.Estado);
            cmd.Parameters.AddWithValue("fecha", input.FechaProgramada.Date);
            cmd.Parameters.AddWithValue("hora", input.HoraProgramada);
            cmd.Parameters.AddWithValue("galpon", (object?)input.GalponNombre ?? DBNull.Value);
            cmd.Parameters.AddWithValue("lote", (object?)input.LoteCodigo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("cerda", (object?)input.CerdaCaravana ?? DBNull.Value);
            cmd.Parameters.AddWithValue("asigNom", (object?)input.AsignadoANombre ?? DBNull.Value);
            cmd.Parameters.AddWithValue("asigRol", (object?)input.AsignadoARol ?? DBNull.Value);
            cmd.Parameters.AddWithValue("obs", (object?)input.Observaciones ?? DBNull.Value);
            var okUp = await cmd.ExecuteNonQueryAsync() > 0;
            if (okUp) InvalidarCachesOperativos();
            return okUp;
        }
        else
        {
            string sqlIn = @"
                INSERT INTO tareas_actividades_granja (
                    granja_id, titulo, descripcion, tipo_actividad, prioridad, estado,
                    fecha_programada, hora_programada, galpon_nombre, lote_codigo,
                    cerda_caravana, asignado_a_nombre, asignado_a_rol, observaciones
                ) VALUES (
                    @granja, @titulo, @desc, @tipo, @prio, @estado,
                    @fecha, @hora, @galpon, @lote,
                    @cerda, @asigNom, @asigRol, @obs
                );";
            await using var cmd = new NpgsqlCommand(sqlIn, conn);
            cmd.Parameters.AddWithValue("granja", granjaId);
            cmd.Parameters.AddWithValue("titulo", input.Titulo.Trim());
            cmd.Parameters.AddWithValue("desc", (object?)input.Descripcion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("tipo", input.TipoActividad);
            cmd.Parameters.AddWithValue("prio", input.Prioridad);
            cmd.Parameters.AddWithValue("estado", input.Estado);
            cmd.Parameters.AddWithValue("fecha", input.FechaProgramada.Date);
            cmd.Parameters.AddWithValue("hora", input.HoraProgramada);
            cmd.Parameters.AddWithValue("galpon", (object?)input.GalponNombre ?? DBNull.Value);
            cmd.Parameters.AddWithValue("lote", (object?)input.LoteCodigo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("cerda", (object?)input.CerdaCaravana ?? DBNull.Value);
            cmd.Parameters.AddWithValue("asigNom", (object?)input.AsignadoANombre ?? DBNull.Value);
            cmd.Parameters.AddWithValue("asigRol", (object?)input.AsignadoARol ?? DBNull.Value);
            cmd.Parameters.AddWithValue("obs", (object?)input.Observaciones ?? DBNull.Value);
            var okIn = await cmd.ExecuteNonQueryAsync() > 0;
            if (okIn) InvalidarCachesOperativos();
            return okIn;
        }
    }

    public async Task<bool> ActualizarEstadoTareaAsync(Guid id, string nuevoEstado, string? observaciones = null, string? completadoPor = null)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string sql = @"
            UPDATE tareas_actividades_granja
            SET estado = @estado,
                completado_por = CASE WHEN @estado = 'completada' THEN COALESCE(@por, completado_por) ELSE completado_por END,
                fecha_completado = CASE WHEN @estado = 'completada' THEN NOW() ELSE fecha_completado END,
                observaciones = CASE WHEN @obs::text IS NOT NULL AND @obs::text != '' THEN @obs::text ELSE observaciones END
            WHERE id = @id;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("estado", nuevoEstado);
        cmd.Parameters.AddWithValue("por", (object?)completadoPor ?? DBNull.Value);
        cmd.Parameters.AddWithValue("obs", (object?)observaciones ?? DBNull.Value);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok;
    }

    public async Task<bool> EliminarTareaAsync(Guid id)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using var cmd = new NpgsqlCommand("DELETE FROM tareas_actividades_granja WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok;
    }

    // =========================================================================
    // GESTIÓN DE USUARIOS DEL SISTEMA (EXCLUSIVO ADMINISTRADOR)
    // =========================================================================
    public async Task<UsuariosPageViewModel> GetUsuariosAsync()
    {
        await EnsureBaseEntitiesAsync();
        var vm = new UsuariosPageViewModel();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string sql = @"
            SELECT id, nombre_usuario, nombre, email, rol, matricula_profesional, telefono, activo, debe_cambiar_password, ultimo_login, created_at
            FROM usuarios_operadores
            ORDER BY 
                CASE rol 
                    WHEN 'administrador_financiero' THEN 1 
                    WHEN 'director_veterinario' THEN 2 
                    ELSE 3 
                END, nombre;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var item = new UsuarioSistemaItem
            {
                Id = r.GetGuid(0),
                NombreUsuario = r.IsDBNull(1) ? "" : r.GetString(1),
                Nombre = r.GetString(2),
                Email = r.IsDBNull(3) ? "" : r.GetString(3),
                Rol = r.GetString(4),
                MatriculaProfesional = r.IsDBNull(5) ? null : r.GetString(5),
                Telefono = r.IsDBNull(6) ? null : r.GetString(6),
                Activo = r.GetBoolean(7),
                DebeCambiarPassword = r.GetBoolean(8),
                UltimoLogin = r.IsDBNull(9) ? null : r.GetDateTime(9),
                FechaCreacion = r.IsDBNull(10) ? DateTime.MinValue : r.GetDateTime(10)
            };
            vm.Usuarios.Add(item);
        }

        vm.TotalUsuarios = vm.Usuarios.Count;
        vm.TotalAdmins = vm.Usuarios.Count(u => u.Rol == "administrador_financiero");
        vm.TotalVeterinarios = vm.Usuarios.Count(u => u.Rol == "director_veterinario");
        vm.TotalOperarios = vm.Usuarios.Count(u => u.Rol == "operario_galpon");
        vm.TotalActivos = vm.Usuarios.Count(u => u.Activo);

        return vm;
    }

    public async Task<(bool Exito, string Mensaje)> CrearUsuarioAsync(CrearUsuarioInput input)
    {
        if (string.IsNullOrWhiteSpace(input.NombreUsuario))
            return (false, "El nombre de usuario es obligatorio.");
        if (string.IsNullOrWhiteSpace(input.Nombre))
            return (false, "El nombre completo del colaborador es obligatorio.");

        var username = input.NombreUsuario.Trim().ToLowerInvariant();
        var password = string.IsNullOrWhiteSpace(input.Password) ? "Prueba#2026" : input.Password.Trim();

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // Validar duplicado
        await using (var checkCmd = new NpgsqlCommand("SELECT COUNT(*) FROM usuarios_operadores WHERE lower(nombre_usuario) = @u OR lower(nombre) = @u;", conn))
        {
            checkCmd.Parameters.AddWithValue("u", username);
            var existe = Convert.ToInt64(await checkCmd.ExecuteScalarAsync());
            if (existe > 0)
            {
                return (false, $"El usuario '{username}' ya existe en el sistema.");
            }
        }

        string granjaId = "a0000000-0000-0000-0000-000000000001";
        string sql = @"
            INSERT INTO usuarios_operadores (granja_id, nombre_usuario, nombre, email, password_hash, rol, matricula_profesional, telefono, activo, debe_cambiar_password)
            VALUES (@granja::uuid, @user, @nombre, @email, crypt(@pass, gen_salt('bf', 10)), @rol, @matricula, @tel, TRUE, FALSE);";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("granja", granjaId);
        cmd.Parameters.AddWithValue("user", username);
        cmd.Parameters.AddWithValue("nombre", input.Nombre.Trim());
        cmd.Parameters.AddWithValue("email", string.IsNullOrWhiteSpace(input.Email) ? (object)DBNull.Value : input.Email.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("pass", password);
        cmd.Parameters.AddWithValue("rol", string.IsNullOrWhiteSpace(input.Rol) ? "operario_galpon" : input.Rol.Trim());
        cmd.Parameters.AddWithValue("matricula", string.IsNullOrWhiteSpace(input.MatriculaProfesional) ? (object)DBNull.Value : input.MatriculaProfesional.Trim());
        cmd.Parameters.AddWithValue("tel", string.IsNullOrWhiteSpace(input.Telefono) ? (object)DBNull.Value : input.Telefono.Trim());

        var rows = await cmd.ExecuteNonQueryAsync();
        if (rows > 0) InvalidarCachesOperativos();
        return (rows > 0, rows > 0 ? $"Usuario '{username}' creado exitosamente con contraseña inicial '{password}'." : "No se pudo crear el usuario.");
    }

    public async Task<(bool Ok, string Message)> ToggleUsuarioActivoSafeAsync(Guid id, Guid? currentUserId = null)
    {
        if (id == Guid.Empty) return (false, "Identificador de usuario inválido.");
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        string? rolActual = null;
        bool activoActual = false;
        await using (var cmdQ = new NpgsqlCommand("SELECT rol, activo FROM usuarios_operadores WHERE id = @id LIMIT 1;", conn))
        {
            cmdQ.Parameters.AddWithValue("id", id);
            await using var rQ = await cmdQ.ExecuteReaderAsync();
            if (!await rQ.ReadAsync()) return (false, "Usuario no encontrado.");
            rolActual = rQ.GetString(0);
            activoActual = rQ.GetBoolean(1);
        }

        if (activoActual)
        {
            if (currentUserId.HasValue && currentUserId.Value == id)
                return (false, "No puedes desactivar tu propia sesión de administrador.");

            if (AppRoles.Normalizar(rolActual) == AppRoles.Administrador)
            {
                await using var cmdAdmins = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM usuarios_operadores WHERE activo = TRUE AND id <> @id AND lower(rol) IN ('administrador', 'administrador_financiero', 'admin');",
                    conn);
                cmdAdmins.Parameters.AddWithValue("id", id);
                var otrosAdmins = Convert.ToInt64(await cmdAdmins.ExecuteScalarAsync() ?? 0);
                if (otrosAdmins == 0)
                    return (false, "Debe permanecer al menos un Administrador activo en el sistema.");
            }
        }

        await using var cmd = new NpgsqlCommand("UPDATE usuarios_operadores SET activo = NOT activo WHERE id = @id;", conn);
        cmd.Parameters.AddWithValue("id", id);
        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        return ok
            ? (true, activoActual ? "Usuario desactivado correctamente." : "Usuario reactivado correctamente.")
            : (false, "No se pudo actualizar el estado del usuario.");
    }

    public async Task<bool> ToggleUsuarioActivoAsync(Guid id)
        => (await ToggleUsuarioActivoSafeAsync(id)).Ok;

    // =========================================================================
    // MÓDULO DE COMPRAS, PROVEEDORES, CATÁLOGO Y ÓRDENES CON DESCUENTOS
    // =========================================================================
    public async Task<ComprasViewModel> GetComprasDataAsync(bool incluirCostos = true)
    {
        await EnsureBaseEntitiesAsync();
        var vm = new ComprasViewModel();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Proveedores activos (con tipo/rubro, color identificativo y marca principal)
        string sqlProv = @"
            SELECT p.id, p.codigo, p.nombre_comercial, p.razon_social, p.ruc, p.contacto_nombre, 
                   p.telefono, p.email, p.direccion, p.condiciones_pago, p.activo,
                   COALESCE(COUNT(c.id), 0) AS total_productos,
                   COALESCE(p.logo_url, ''), p.latitud, p.longitud, COALESCE(p.ubicacion_mapa_url, ''),
                   COALESCE(NULLIF(p.tipo_proveedor, ''), 'alimento'),
                   COALESCE(NULLIF(p.color_hex, ''), '#15803d'),
                   COALESCE(p.marca_principal, '')
            FROM proveedores p
            LEFT JOIN catalogo_proveedores_productos c ON c.proveedor_id = p.id AND c.activo = true
            WHERE p.activo = true
            GROUP BY p.id, p.codigo, p.nombre_comercial, p.razon_social, p.ruc, p.contacto_nombre, 
                     p.telefono, p.email, p.direccion, p.condiciones_pago, p.activo,
                     p.logo_url, p.latitud, p.longitud, p.ubicacion_mapa_url,
                     p.tipo_proveedor, p.color_hex, p.marca_principal
            ORDER BY p.nombre_comercial;";

        await using (var cmd = new NpgsqlCommand(sqlProv, conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.Proveedores.Add(new ProveedorItem
                {
                    Id = r.GetGuid(0),
                    Codigo = r.GetString(1),
                    NombreComercial = r.GetString(2),
                    RazonSocial = r.IsDBNull(3) ? "" : r.GetString(3),
                    Ruc = r.IsDBNull(4) ? "" : r.GetString(4),
                    ContactoNombre = r.IsDBNull(5) ? "" : r.GetString(5),
                    Telefono = r.IsDBNull(6) ? "" : r.GetString(6),
                    Email = r.IsDBNull(7) ? "" : r.GetString(7),
                    Direccion = r.IsDBNull(8) ? "" : r.GetString(8),
                    CondicionesPago = r.IsDBNull(9) ? "Contado" : r.GetString(9),
                    Activo = r.GetBoolean(10),
                    TotalProductosOfrecidos = Convert.ToInt32(r.GetInt64(11)),
                    LogoUrl = r.IsDBNull(12) ? "" : r.GetString(12),
                    Latitud = r.IsDBNull(13) ? null : r.GetDecimal(13),
                    Longitud = r.IsDBNull(14) ? null : r.GetDecimal(14),
                    UbicacionMapaUrl = r.IsDBNull(15) ? "" : r.GetString(15),
                    TipoProveedor = r.GetString(16),
                    ColorHex = r.GetString(17),
                    MarcaPrincipal = r.GetString(18)
                });
            }
        }

        // 2. Catálogo de productos activos con reglas de descuento, color/rubro y marca
        string sqlProd = @"
            SELECT cp.id, cp.proveedor_id, p.nombre_comercial, cp.codigo_producto, cp.nombre_producto,
                   cp.unidad_medida, cp.precio_unitario_usd, cp.precio_unitario_nio, cp.aplica_descuento,
                   cp.unidades_minimas_descuento, cp.tipo_descuento, cp.descuento_porcentaje,
                   cp.descuento_monetario_usd, cp.descuento_monetario_nio, cp.notas_promocion, cp.activo,
                   cp.insumo_id, COALESCE(NULLIF(cp.marca, ''), p.marca_principal, ''), COALESCE(p.logo_url, ''),
                   p.latitud, p.longitud, COALESCE(p.ubicacion_mapa_url, ''),
                   COALESCE(NULLIF(p.tipo_proveedor, ''), 'alimento'),
                   COALESCE(NULLIF(p.color_hex, ''), '#15803d'),
                   COALESCE(p.marca_principal, ''),
                   COALESCE(cp.calidad_alimento, ''), COALESCE(cp.etapa_destino, ''),
                   cp.dia_inicio_vida, cp.dia_fin_vida,
                   COALESCE(NULLIF(cp.estado_fisico, ''), NULLIF(ic.estado_fisico, ''), 'solido'),
                   COALESCE(NULLIF(cp.presentacion, ''), COALESCE(ic.presentacion, '')),
                   COALESCE(NULLIF(cp.logo_url, ''), COALESCE(ic.logo_url, ''))
            FROM catalogo_proveedores_productos cp
            JOIN proveedores p ON p.id = cp.proveedor_id
            LEFT JOIN insumos_catalogo ic ON ic.id = cp.insumo_id
            WHERE cp.activo = true AND p.activo = true
            ORDER BY p.nombre_comercial, cp.nombre_producto;";

        await using (var cmd = new NpgsqlCommand(sqlProd, conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.ProductosCatalogo.Add(new ProductoCatalogoCompraItem
                {
                    Id = r.GetGuid(0),
                    ProveedorId = r.GetGuid(1),
                    ProveedorNombre = r.GetString(2),
                    CodigoProducto = r.GetString(3),
                    NombreProducto = r.GetString(4),
                    UnidadMedida = r.GetString(5),
                    PrecioUnitarioUsd = incluirCostos ? r.GetDecimal(6) : 0m,
                    PrecioUnitarioNio = incluirCostos ? r.GetDecimal(7) : 0m,
                    AplicaDescuento = r.GetBoolean(8),
                    UnidadesMinimasDescuento = r.GetInt32(9),
                    TipoDescuento = r.GetString(10),
                    DescuentoPorcentaje = r.GetDecimal(11),
                    DescuentoMonetarioUsd = incluirCostos ? r.GetDecimal(12) : 0m,
                    DescuentoMonetarioNio = incluirCostos ? r.GetDecimal(13) : 0m,
                    NotasPromocion = r.IsDBNull(14) ? "" : r.GetString(14),
                    Activo = r.GetBoolean(15),
                    InsumoId = r.IsDBNull(16) ? null : r.GetGuid(16),
                    Marca = r.IsDBNull(17) ? "" : r.GetString(17),
                    ProveedorLogoUrl = r.IsDBNull(18) ? "" : r.GetString(18),
                    ProveedorLatitud = r.IsDBNull(19) ? null : r.GetDecimal(19),
                    ProveedorLongitud = r.IsDBNull(20) ? null : r.GetDecimal(20),
                    ProveedorUbicacionMapaUrl = r.IsDBNull(21) ? "" : r.GetString(21),
                    ProveedorTipo = r.GetString(22),
                    ProveedorColorHex = r.GetString(23),
                    ProveedorMarcaPrincipal = r.GetString(24),
                    CalidadAlimento = r.GetString(25),
                    EtapaDestino = r.GetString(26),
                    DiaInicioVida = r.IsDBNull(27) ? null : r.GetInt32(27),
                    DiaFinVida = r.IsDBNull(28) ? null : r.GetInt32(28),
                    EstadoFisico = r.GetString(29),
                    Presentacion = r.GetString(30),
                    LogoUrl = r.GetString(31)
                });
            }
        }

        // 3. Órdenes de compra emitidas
        string sqlOrd = @"
            SELECT oc.id, oc.numero_orden, oc.proveedor_id, COALESCE(p.nombre_comercial, 'Proveedor General'), oc.fecha_emision,
                   oc.fecha_entrega_esperada, oc.moneda, oc.tasa_cambio, oc.estado,
                   oc.subtotal_usd, oc.descuento_usd, oc.total_usd,
                   oc.subtotal_nio, oc.descuento_nio, oc.total_nio,
                   COALESCE(u.nombre, 'Admin'), oc.observaciones,
                   COALESCE(COUNT(d.id), 0) AS cant_items,
                   oc.recibido_por, oc.fecha_recepcion, oc.lote_fabricante, oc.fecha_vencimiento, oc.bodega_destino,
                   COALESCE(oc.tipo_compra, 'producto'), COALESCE(oc.numero_factura, ''), oc.gasto_transaccion_id
            FROM ordenes_compra oc
            LEFT JOIN proveedores p ON p.id = oc.proveedor_id
            LEFT JOIN usuarios_operadores u ON u.id = oc.solicitado_por_id
            LEFT JOIN ordenes_compra_detalles d ON d.orden_compra_id = oc.id
            GROUP BY oc.id, oc.numero_orden, oc.proveedor_id, p.nombre_comercial, oc.fecha_emision,
                     oc.fecha_entrega_esperada, oc.moneda, oc.tasa_cambio, oc.estado,
                     oc.subtotal_usd, oc.descuento_usd, oc.total_usd,
                     oc.subtotal_nio, oc.descuento_nio, oc.total_nio,
                     u.nombre, oc.observaciones, oc.recibido_por, oc.fecha_recepcion, oc.lote_fabricante, oc.fecha_vencimiento, oc.bodega_destino,
                     oc.tipo_compra, oc.numero_factura, oc.gasto_transaccion_id
            ORDER BY oc.fecha_emision DESC, oc.created_at DESC;";

        await using (var cmd = new NpgsqlCommand(sqlOrd, conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                vm.OrdenesCompra.Add(new OrdenCompraItem
                {
                    Id = r.GetGuid(0),
                    NumeroOrden = r.GetString(1),
                    ProveedorId = r.GetGuid(2),
                    ProveedorNombre = r.GetString(3),
                    FechaEmision = r.GetDateTime(4),
                    FechaEntregaEsperada = r.IsDBNull(5) ? null : r.GetDateTime(5),
                    Moneda = r.GetString(6),
                    TasaCambio = r.GetDecimal(7),
                    Estado = r.GetString(8),
                    SubtotalUsd = r.GetDecimal(9),
                    DescuentoUsd = r.GetDecimal(10),
                    TotalUsd = r.GetDecimal(11),
                    SubtotalNio = r.GetDecimal(12),
                    DescuentoNio = r.GetDecimal(13),
                    TotalNio = r.GetDecimal(14),
                    SolicitadoPor = r.GetString(15),
                    Observaciones = r.IsDBNull(16) ? "" : r.GetString(16),
                    CantidadItems = Convert.ToInt32(r.GetInt64(17)),
                    RecibidoPor = r.IsDBNull(18) ? null : r.GetString(18),
                    FechaRecepcion = r.IsDBNull(19) ? null : r.GetDateTime(19),
                    LoteFabricante = r.IsDBNull(20) ? null : r.GetString(20),
                    FechaVencimiento = r.IsDBNull(21) ? null : r.GetDateTime(21),
                    BodegaDestino = r.IsDBNull(22) ? null : r.GetString(22),
                    TipoCompra = r.GetString(23),
                    NumeroFactura = r.GetString(24),
                    GastoTransaccionId = r.IsDBNull(25) ? null : r.GetGuid(25)
                });
            }
        }

        // Cargar los detalles de cada orden de compra
        if (vm.OrdenesCompra.Any())
        {
            string sqlDet = @"
                SELECT orden_compra_id, id, catalogo_producto_id, descripcion, cantidad, unidad_medida,
                       precio_unitario_usd, precio_unitario_nio, aplico_descuento, tipo_descuento,
                       monto_descuento_unitario_usd, monto_descuento_linea_usd, subtotal_linea_usd, total_linea_usd,
                       monto_descuento_linea_nio, total_linea_nio
                FROM ordenes_compra_detalles
                ORDER BY created_at;";

            await using var cmdDet = new NpgsqlCommand(sqlDet, conn);
            await using var rDet = await cmdDet.ExecuteReaderAsync();
            while (await rDet.ReadAsync())
            {
                var ordenId = rDet.GetGuid(0);
                var ord = vm.OrdenesCompra.FirstOrDefault(o => o.Id == ordenId);
                if (ord != null)
                {
                    ord.Detalles.Add(new OrdenCompraDetalleItem
                    {
                        Id = rDet.GetGuid(1),
                        CatalogoProductoId = rDet.IsDBNull(2) ? null : rDet.GetGuid(2),
                        Descripcion = rDet.GetString(3),
                        Cantidad = rDet.GetDecimal(4),
                        UnidadMedida = rDet.GetString(5),
                        PrecioUnitarioUsd = rDet.GetDecimal(6),
                        PrecioUnitarioNio = rDet.GetDecimal(7),
                        AplicoDescuento = rDet.GetBoolean(8),
                        TipoDescuento = rDet.IsDBNull(9) ? "ninguno" : rDet.GetString(9),
                        MontoDescuentoUnitarioUsd = rDet.IsDBNull(10) ? 0 : rDet.GetDecimal(10),
                        MontoDescuentoLineaUsd = rDet.GetDecimal(11),
                        SubtotalLineaUsd = rDet.GetDecimal(12),
                        TotalLineaUsd = rDet.GetDecimal(13),
                        MontoDescuentoLineaNio = rDet.GetDecimal(14),
                        TotalLineaNio = rDet.GetDecimal(15)
                    });
                }
            }
        }

        vm.TotalProveedoresActivos = vm.Proveedores.Count(p => p.Activo);
        vm.TotalProductosCatalogo = vm.ProductosCatalogo.Count(p => p.Activo);
        vm.TotalOrdenesPendientes = vm.OrdenesCompra.Count(o => o.Estado == "emitida" || o.Estado == "borrador");
        vm.TotalCompradoUsd = incluirCostos ? vm.OrdenesCompra.Where(o => o.Estado != "cancelada").Sum(o => o.TotalUsd) : 0m;
        vm.TotalCompradoNio = incluirCostos ? vm.OrdenesCompra.Where(o => o.Estado != "cancelada").Sum(o => o.TotalNio) : 0m;

        if (!incluirCostos)
        {
            foreach (var prod in vm.ProductosCatalogo)
            {
                prod.PrecioUnitarioUsd = 0m;
                prod.PrecioUnitarioNio = 0m;
                prod.AplicaDescuento = false;
                prod.DescuentoPorcentaje = 0m;
                prod.DescuentoMonetarioUsd = 0m;
                prod.DescuentoMonetarioNio = 0m;
                prod.NotasPromocion = "";
            }
            foreach (var ord in vm.OrdenesCompra)
            {
                ord.SubtotalUsd = 0m;
                ord.DescuentoUsd = 0m;
                ord.TotalUsd = 0m;
                ord.SubtotalNio = 0m;
                ord.DescuentoNio = 0m;
                ord.TotalNio = 0m;
                ord.TasaCambio = 0m;
                foreach (var det in ord.Detalles)
                {
                    det.PrecioUnitarioUsd = 0m;
                    det.PrecioUnitarioNio = 0m;
                    det.AplicoDescuento = false;
                    det.MontoDescuentoUnitarioUsd = 0m;
                    det.MontoDescuentoLineaUsd = 0m;
                    det.SubtotalLineaUsd = 0m;
                    det.TotalLineaUsd = 0m;
                    det.MontoDescuentoLineaNio = 0m;
                    det.TotalLineaNio = 0m;
                }
            }
        }

        // Bodegas y Silos disponibles desde BD para recepción en Kardex
        try
        {
            await using var cmdSilos = new NpgsqlCommand("SELECT id, codigo, nombre, nivel_actual_kg, capacidad_maxima_kg FROM silos_depositos ORDER BY codigo;", conn);
            await using var rSilos = await cmdSilos.ExecuteReaderAsync();
            while (await rSilos.ReadAsync())
            {
                var nom = rSilos.GetString(2);
                vm.BodegasSilosDestino.Add(nom);
                vm.SilosDisponibles.Add(new CompraSiloOptionItem(rSilos.GetGuid(0), rSilos.GetString(1), nom, rSilos.GetDecimal(3), rSilos.GetDecimal(4)));
            }
        }
        catch { /* Resiliente */ }
        if (!vm.BodegasSilosDestino.Any(b => b.Contains("Bodega", StringComparison.OrdinalIgnoreCase)))
            vm.BodegasSilosDestino.Add("Bodega Central de Insumos");
        if (!vm.BodegasSilosDestino.Any(b => b.Contains("Farmacia", StringComparison.OrdinalIgnoreCase)))
            vm.BodegasSilosDestino.Add("Farmacia Veterinaria Maternidad");

        // Catálogos auxiliares para Compra Directa Unificada (Cerdos, Alimento, Productos/Fármacos)
        try
        {
            await using var cmdIns = new NpgsqlCommand(@"
                SELECT i.id, i.codigo_sku, i.nombre, c.codigo, c.nombre, i.unidad_medida, i.stock_actual,
                       i.costo_unitario_promedio_usd, i.silo_deposito_id
                FROM insumos_catalogo i
                JOIN categorias_insumos c ON c.id = i.categoria_id
                WHERE i.activo = TRUE
                ORDER BY c.codigo, i.nombre;", conn);
            await using var rIns = await cmdIns.ExecuteReaderAsync();
            while (await rIns.ReadAsync())
            {
                vm.InsumosDisponibles.Add(new CompraInsumoOptionItem(
                    rIns.GetGuid(0), rIns.GetString(1), rIns.GetString(2), rIns.GetString(3), rIns.GetString(4),
                    rIns.GetString(5), rIns.GetDecimal(6), incluirCostos ? rIns.GetDecimal(7) : 0m,
                    rIns.IsDBNull(8) ? null : rIns.GetGuid(8)));
            }
        }
        catch { /* Resiliente */ }

        try
        {
            await using var cmdCat = new NpgsqlCommand("SELECT id, codigo, nombre FROM categorias_insumos ORDER BY nombre;", conn);
            await using var rCat = await cmdCat.ExecuteReaderAsync();
            while (await rCat.ReadAsync())
                vm.CategoriasInsumo.Add(new CompraCategoriaOptionItem(rCat.GetGuid(0), rCat.GetString(1), rCat.GetString(2)));
        }
        catch { /* Resiliente */ }

        try
        {
            await using var cmdJ = new NpgsqlCommand(@"
                SELECT j.id, j.codigo, j.nombre, j.etapa_zootecnica, j.ocupacion_actual, j.capacidad_maxima
                FROM jaulas_corrales j
                WHERE j.activo = TRUE
                ORDER BY j.codigo;", conn);
            await using var rJ = await cmdJ.ExecuteReaderAsync();
            while (await rJ.ReadAsync())
                vm.JaulasDisponibles.Add(new CompraJaulaOptionItem(rJ.GetGuid(0), rJ.GetString(1), rJ.GetString(2), rJ.GetString(3), rJ.GetInt32(4), rJ.GetInt32(5)));
        }
        catch { /* Resiliente */ }

        try
        {
            await using var cmdL = new NpgsqlCommand(@"
                SELECT id, codigo_lote, etapa_zootecnica, cantidad_actual_cabezas
                FROM lotes_produccion
                WHERE estado = 'activo'
                ORDER BY fecha_inicio DESC;", conn);
            await using var rL = await cmdL.ExecuteReaderAsync();
            while (await rL.ReadAsync())
                vm.LotesActivos.Add(new CompraLoteOptionItem(rL.GetGuid(0), rL.GetString(1), rL.GetString(2), rL.GetInt32(3)));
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

        return vm;
    }

    public async Task<(bool Exito, string Mensaje)> CrearProveedorAsync(CrearProveedorInput input)
    {
        if (string.IsNullOrWhiteSpace(input.NombreComercial))
            return (false, "El nombre comercial del proveedor es obligatorio.");

        if (!string.IsNullOrWhiteSpace(input.LogoUrl) && input.LogoUrl.Trim().Length > 600_000)
            return (false, "El logo es demasiado grande; utiliza una imagen más ligera o URL directa.");

        if (input.Latitud.HasValue && (input.Latitud.Value < -90m || input.Latitud.Value > 90m))
            return (false, "La latitud debe estar entre -90 y 90.");
        if (input.Longitud.HasValue && (input.Longitud.Value < -180m || input.Longitud.Value > 180m))
            return (false, "La longitud debe estar entre -180 y 180.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        string codigo = string.IsNullOrWhiteSpace(input.Codigo) 
            ? "PRV-" + Guid.NewGuid().ToString().Substring(0, 6).ToUpper() 
            : input.Codigo.Trim().ToUpperInvariant();

        string? logoClean = string.IsNullOrWhiteSpace(input.LogoUrl) ? null : input.LogoUrl.Trim();
        decimal? latClean = input.Latitud.HasValue ? Math.Round(input.Latitud.Value, 7) : null;
        decimal? lngClean = input.Longitud.HasValue ? Math.Round(input.Longitud.Value, 7) : null;
        string? mapaUrlClean = string.IsNullOrWhiteSpace(input.UbicacionMapaUrl)
            ? (latClean.HasValue && lngClean.HasValue
                ? $"https://www.google.com/maps?q={latClean.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)},{lngClean.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                : null)
            : input.UbicacionMapaUrl.Trim();

        string tipoClean = (input.TipoProveedor ?? "alimento").Trim().ToLowerInvariant() switch
        {
            "insumos" or "medicinas" => "insumos",
            "herramientas" or "ferreteria" => "herramientas",
            "genetica" or "cerdos" => "genetica",
            "mixto" or "varios" => "mixto",
            _ => "alimento"
        };
        string defaultColorByTipo = tipoClean switch
        {
            "insumos" => "#0284c7",
            "herramientas" => "#d97706",
            "genetica" => "#7c3aed",
            "mixto" => "#475569",
            _ => "#15803d"
        };
        string colorRaw = (input.ColorHex ?? "").Trim();
        string colorClean = System.Text.RegularExpressions.Regex.IsMatch(colorRaw, "^#[0-9A-Fa-f]{6}$")
            ? colorRaw.ToLowerInvariant()
            : defaultColorByTipo;
        string marcaClean = (input.MarcaPrincipal ?? "").Trim();

        try
        {
            if (input.Id.HasValue && input.Id.Value != Guid.Empty)
            {
                string sqlUp = @"
                    UPDATE proveedores
                    SET codigo = @codigo,
                        nombre_comercial = @nombre,
                        razon_social = @razon,
                        ruc = @ruc,
                        contacto_nombre = @contacto,
                        telefono = @tel,
                        email = @email,
                        direccion = @dir,
                        condiciones_pago = @cond,
                        logo_url = @logo,
                        latitud = @lat,
                        longitud = @lng,
                        ubicacion_mapa_url = @mapa,
                        tipo_proveedor = @tipo,
                        color_hex = @color,
                        marca_principal = @marca,
                        activo = TRUE
                    WHERE id = @id;";
                await using var cmdUp = new NpgsqlCommand(sqlUp, conn);
                cmdUp.Parameters.AddWithValue("id", input.Id.Value);
                cmdUp.Parameters.AddWithValue("codigo", codigo);
                cmdUp.Parameters.AddWithValue("nombre", input.NombreComercial.Trim());
                cmdUp.Parameters.AddWithValue("razon", string.IsNullOrWhiteSpace(input.RazonSocial) ? (object)DBNull.Value : input.RazonSocial.Trim());
                cmdUp.Parameters.AddWithValue("ruc", string.IsNullOrWhiteSpace(input.Ruc) ? (object)DBNull.Value : input.Ruc.Trim());
                cmdUp.Parameters.AddWithValue("contacto", string.IsNullOrWhiteSpace(input.ContactoNombre) ? (object)DBNull.Value : input.ContactoNombre.Trim());
                cmdUp.Parameters.AddWithValue("tel", string.IsNullOrWhiteSpace(input.Telefono) ? (object)DBNull.Value : input.Telefono.Trim());
                cmdUp.Parameters.AddWithValue("email", string.IsNullOrWhiteSpace(input.Email) ? (object)DBNull.Value : input.Email.Trim());
                cmdUp.Parameters.AddWithValue("dir", string.IsNullOrWhiteSpace(input.Direccion) ? (object)DBNull.Value : input.Direccion.Trim());
                cmdUp.Parameters.AddWithValue("cond", string.IsNullOrWhiteSpace(input.CondicionesPago) ? "Contado" : input.CondicionesPago.Trim());
                cmdUp.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
                cmdUp.Parameters.Add(new NpgsqlParameter("lat", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (object?)latClean ?? DBNull.Value });
                cmdUp.Parameters.Add(new NpgsqlParameter("lng", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (object?)lngClean ?? DBNull.Value });
                cmdUp.Parameters.AddWithValue("mapa", (object?)mapaUrlClean ?? DBNull.Value);
                cmdUp.Parameters.AddWithValue("tipo", tipoClean);
                cmdUp.Parameters.AddWithValue("color", colorClean);
                cmdUp.Parameters.AddWithValue("marca", marcaClean);
                var okUp = await cmdUp.ExecuteNonQueryAsync() > 0;
                if (okUp) InvalidarCachesOperativos();
                return (okUp, okUp ? $"Proveedor '{input.NombreComercial}' actualizado con éxito." : "Proveedor no encontrado.");
            }
            else
            {
                string sql = @"
                    INSERT INTO proveedores (granja_id, codigo, nombre_comercial, razon_social, ruc, contacto_nombre, telefono, email, direccion, condiciones_pago, logo_url, latitud, longitud, ubicacion_mapa_url, tipo_proveedor, color_hex, marca_principal, activo)
                    VALUES (@granja, @codigo, @nombre, @razon, @ruc, @contacto, @tel, @email, @dir, @cond, @logo, @lat, @lng, @mapa, @tipo, @color, @marca, true);";

                await using var cmd = new NpgsqlCommand(sql, conn);
                cmd.Parameters.AddWithValue("granja", granjaId);
                cmd.Parameters.AddWithValue("codigo", codigo);
                cmd.Parameters.AddWithValue("nombre", input.NombreComercial.Trim());
                cmd.Parameters.AddWithValue("razon", string.IsNullOrWhiteSpace(input.RazonSocial) ? (object)DBNull.Value : input.RazonSocial.Trim());
                cmd.Parameters.AddWithValue("ruc", string.IsNullOrWhiteSpace(input.Ruc) ? (object)DBNull.Value : input.Ruc.Trim());
                cmd.Parameters.AddWithValue("contacto", string.IsNullOrWhiteSpace(input.ContactoNombre) ? (object)DBNull.Value : input.ContactoNombre.Trim());
                cmd.Parameters.AddWithValue("tel", string.IsNullOrWhiteSpace(input.Telefono) ? (object)DBNull.Value : input.Telefono.Trim());
                cmd.Parameters.AddWithValue("email", string.IsNullOrWhiteSpace(input.Email) ? (object)DBNull.Value : input.Email.Trim());
                cmd.Parameters.AddWithValue("dir", string.IsNullOrWhiteSpace(input.Direccion) ? (object)DBNull.Value : input.Direccion.Trim());
                cmd.Parameters.AddWithValue("cond", string.IsNullOrWhiteSpace(input.CondicionesPago) ? "Contado" : input.CondicionesPago.Trim());
                cmd.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
                cmd.Parameters.Add(new NpgsqlParameter("lat", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (object?)latClean ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("lng", NpgsqlTypes.NpgsqlDbType.Numeric) { Value = (object?)lngClean ?? DBNull.Value });
                cmd.Parameters.AddWithValue("mapa", (object?)mapaUrlClean ?? DBNull.Value);
                cmd.Parameters.AddWithValue("tipo", tipoClean);
                cmd.Parameters.AddWithValue("color", colorClean);
                cmd.Parameters.AddWithValue("marca", marcaClean);

                var ok = await cmd.ExecuteNonQueryAsync() > 0;
                if (ok) InvalidarCachesOperativos();
                return (ok, ok ? $"Proveedor '{input.NombreComercial}' guardado con éxito." : "Error al registrar el proveedor.");
            }
        }
        catch (PostgresException pgEx) when (pgEx.SqlState == "23505")
        {
            return (false, $"Ya existe otro proveedor con el código '{codigo}'.");
        }
    }

    public async Task<(bool Exito, string Mensaje)> GuardarProductoCatalogoAsync(GuardarProductoCatalogoInput input)
    {
        if (input.ProveedorId == Guid.Empty)
            return (false, "Debes seleccionar un proveedor.");
        if (string.IsNullOrWhiteSpace(input.NombreProducto))
            return (false, "El nombre del producto es obligatorio.");
        if (input.PrecioUnitarioUsd <= 0 && input.PrecioUnitarioNio <= 0)
            return (false, "El precio unitario debe ser mayor a cero.");

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        const decimal tc = 36.80m;
        decimal pUsd = input.PrecioUnitarioUsd > 0 ? input.PrecioUnitarioUsd : Math.Round(input.PrecioUnitarioNio / tc, 2);
        decimal pNio = input.PrecioUnitarioNio > 0 ? input.PrecioUnitarioNio : Math.Round(input.PrecioUnitarioUsd * tc, 2);

        string codigo = string.IsNullOrWhiteSpace(input.CodigoProducto)
            ? "PROD-" + Guid.NewGuid().ToString().Substring(0, 6).ToUpper()
            : input.CodigoProducto.Trim().ToUpperInvariant();
        string? marcaClean = string.IsNullOrWhiteSpace(input.Marca) ? null : input.Marca.Trim();
        string umClean = string.IsNullOrWhiteSpace(input.UnidadMedida) ? "qq (100 lbs)" : input.UnidadMedida.Trim();
        string estadoFisico = NormalizarEstadoFisico(input.EstadoFisico, umClean);
        string presentacion = (input.Presentacion ?? "").Trim();
        string? logoClean = input.EliminarLogo ? null : SanitizarLogoInsumoUrl(input.LogoUrl);

        Guid? insumoIdEfectivo = input.InsumoId.HasValue && input.InsumoId != Guid.Empty ? input.InsumoId.Value : null;
        bool creadoEnInventario = false;

        if (!insumoIdEfectivo.HasValue && input.CrearEnInventario)
        {
            var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");
            string provNombre = "";
            await using (var cmdPrv = new NpgsqlCommand("SELECT COALESCE(nombre_comercial, '') FROM proveedores WHERE id = @pid LIMIT 1;", conn))
            {
                cmdPrv.Parameters.AddWithValue("pid", input.ProveedorId);
                provNombre = (await cmdPrv.ExecuteScalarAsync())?.ToString() ?? "";
            }

            string skuInv = codigo;
            await using (var cmdFind = new NpgsqlCommand("SELECT id FROM insumos_catalogo WHERE upper(codigo_sku) = upper(@sku) LIMIT 1;", conn))
            {
                cmdFind.Parameters.AddWithValue("sku", skuInv);
                var exInv = await cmdFind.ExecuteScalarAsync();
                if (exInv != null && exInv != DBNull.Value)
                    insumoIdEfectivo = (Guid)exInv;
            }

            if (!insumoIdEfectivo.HasValue)
            {
                Guid catId;
                string catBusq = string.IsNullOrWhiteSpace(input.CategoriaInventario)
                    ? (estadoFisico == "liquido" ? "MED" : "ALIM")
                    : input.CategoriaInventario.Trim();
                await using (var cmdCat = new NpgsqlCommand("SELECT id FROM categorias_insumos WHERE upper(codigo) = upper(@cat) OR nombre ILIKE @catLike ORDER BY codigo LIMIT 1;", conn))
                {
                    cmdCat.Parameters.AddWithValue("cat", catBusq);
                    cmdCat.Parameters.AddWithValue("catLike", $"%{catBusq}%");
                    var rCat = await cmdCat.ExecuteScalarAsync();
                    if (rCat != null && rCat != DBNull.Value)
                    {
                        catId = (Guid)rCat;
                    }
                    else
                    {
                        await using var cmdCatFb = new NpgsqlCommand("SELECT id FROM categorias_insumos ORDER BY codigo LIMIT 1;", conn);
                        catId = (Guid)(await cmdCatFb.ExecuteScalarAsync())!;
                    }
                }

                insumoIdEfectivo = Guid.NewGuid();
                await using (var cmdInsInv = new NpgsqlCommand(@"
                    INSERT INTO insumos_catalogo (
                        id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida,
                        stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd,
                        estado_stock, descripcion, marca, proveedor_nombre,
                        estado_fisico, presentacion, logo_url, activo
                    ) VALUES (
                        @id, @granja, @cat, @sku, @nom, @um,
                        0, 5, @costo,
                        'reabastecer_urgente', @desc, @marca, @provNom,
                        @estFis, @pres, @logo, TRUE
                    );", conn))
                {
                    cmdInsInv.Parameters.AddWithValue("id", insumoIdEfectivo.Value);
                    cmdInsInv.Parameters.AddWithValue("granja", granjaId);
                    cmdInsInv.Parameters.AddWithValue("cat", catId);
                    cmdInsInv.Parameters.AddWithValue("sku", skuInv);
                    cmdInsInv.Parameters.AddWithValue("nom", input.NombreProducto.Trim());
                    cmdInsInv.Parameters.AddWithValue("um", umClean);
                    cmdInsInv.Parameters.AddWithValue("costo", pUsd);
                    cmdInsInv.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(presentacion) ? $"Creado desde Compras ({provNombre})" : $"{presentacion} · {provNombre}");
                    cmdInsInv.Parameters.AddWithValue("marca", marcaClean ?? "");
                    cmdInsInv.Parameters.AddWithValue("provNom", provNombre);
                    cmdInsInv.Parameters.AddWithValue("estFis", estadoFisico);
                    cmdInsInv.Parameters.AddWithValue("pres", presentacion);
                    cmdInsInv.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
                    await cmdInsInv.ExecuteNonQueryAsync();
                }
                creadoEnInventario = true;
            }
        }

        if (input.Id.HasValue && input.Id.Value != Guid.Empty)
        {
            string sqlUp = @"
                UPDATE catalogo_proveedores_productos
                SET proveedor_id = @prov,
                    insumo_id = @insId,
                    codigo_producto = @cod,
                    nombre_producto = @nom,
                    marca = @marca,
                    unidad_medida = @um,
                    estado_fisico = @estFis,
                    presentacion = @pres,
                    logo_url = CASE WHEN @elimLogo THEN NULL WHEN @logo IS NOT NULL THEN @logo ELSE logo_url END,
                    precio_unitario_usd = @pusd,
                    precio_unitario_nio = @pnio,
                    aplica_descuento = @apDesc,
                    unidades_minimas_descuento = @minUds,
                    tipo_descuento = @tipoDesc,
                    descuento_porcentaje = @pctDesc,
                    descuento_monetario_usd = @monUsd,
                    descuento_monetario_nio = @monNio,
                    notas_promocion = @notas,
                    activo = TRUE
                WHERE id = @id;";
            await using var cmdUp = new NpgsqlCommand(sqlUp, conn);
            cmdUp.Parameters.AddWithValue("id", input.Id.Value);
            cmdUp.Parameters.AddWithValue("prov", input.ProveedorId);
            cmdUp.Parameters.Add(new NpgsqlParameter("insId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = insumoIdEfectivo.HasValue ? (object)insumoIdEfectivo.Value : DBNull.Value });
            cmdUp.Parameters.AddWithValue("cod", codigo);
            cmdUp.Parameters.AddWithValue("nom", input.NombreProducto.Trim());
            cmdUp.Parameters.AddWithValue("marca", (object?)marcaClean ?? DBNull.Value);
            cmdUp.Parameters.AddWithValue("um", umClean);
            cmdUp.Parameters.AddWithValue("estFis", estadoFisico);
            cmdUp.Parameters.AddWithValue("pres", presentacion);
            cmdUp.Parameters.AddWithValue("elimLogo", input.EliminarLogo);
            cmdUp.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
            cmdUp.Parameters.AddWithValue("pusd", pUsd);
            cmdUp.Parameters.AddWithValue("pnio", pNio);
            cmdUp.Parameters.AddWithValue("apDesc", input.AplicaDescuento);
            cmdUp.Parameters.AddWithValue("minUds", input.UnidadesMinimasDescuento <= 0 ? 1 : input.UnidadesMinimasDescuento);
            cmdUp.Parameters.AddWithValue("tipoDesc", string.IsNullOrWhiteSpace(input.TipoDescuento) ? "porcentaje" : input.TipoDescuento.ToLowerInvariant());
            cmdUp.Parameters.AddWithValue("pctDesc", input.DescuentoPorcentaje);
            cmdUp.Parameters.AddWithValue("monUsd", input.DescuentoMonetarioUsd);
            cmdUp.Parameters.AddWithValue("monNio", input.DescuentoMonetarioNio > 0 ? input.DescuentoMonetarioNio : Math.Round(input.DescuentoMonetarioUsd * tc, 2));
            cmdUp.Parameters.AddWithValue("notas", string.IsNullOrWhiteSpace(input.NotasPromocion) ? (object)DBNull.Value : input.NotasPromocion.Trim());

            var okUp = await cmdUp.ExecuteNonQueryAsync() > 0;
            if (okUp && insumoIdEfectivo.HasValue && !creadoEnInventario)
            {
                await using var cmdSyncInv = new NpgsqlCommand(@"
                    UPDATE insumos_catalogo
                    SET estado_fisico = @estFis,
                        presentacion = CASE WHEN @pres <> '' THEN @pres ELSE presentacion END,
                        logo_url = CASE WHEN @elimLogo THEN NULL WHEN @logo IS NOT NULL THEN @logo ELSE logo_url END
                    WHERE id = @insId;", conn);
                cmdSyncInv.Parameters.AddWithValue("estFis", estadoFisico);
                cmdSyncInv.Parameters.AddWithValue("pres", presentacion);
                cmdSyncInv.Parameters.AddWithValue("elimLogo", input.EliminarLogo);
                cmdSyncInv.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
                cmdSyncInv.Parameters.AddWithValue("insId", insumoIdEfectivo.Value);
                await cmdSyncInv.ExecuteNonQueryAsync();
            }
            if (okUp) InvalidarCachesOperativos();
            var extraMsgUp = creadoEnInventario ? " y creado en el Inventario" : "";
            return (okUp, okUp ? $"Producto '{input.NombreProducto}' actualizado en el catálogo{extraMsgUp}." : "Producto no encontrado.");
        }

        string sql = @"
            INSERT INTO catalogo_proveedores_productos (
                proveedor_id, insumo_id, codigo_producto, nombre_producto, marca, unidad_medida,
                estado_fisico, presentacion, logo_url,
                precio_unitario_usd, precio_unitario_nio, aplica_descuento, unidades_minimas_descuento,
                tipo_descuento, descuento_porcentaje, descuento_monetario_usd, descuento_monetario_nio,
                notas_promocion, activo
            ) VALUES (
                @prov, @insId, @cod, @nom, @marca, @um,
                @estFis, @pres, @logo,
                @pusd, @pnio, @apDesc, @minUds,
                @tipoDesc, @pctDesc, @monUsd, @monNio,
                @notas, true
            );";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("prov", input.ProveedorId);
        cmd.Parameters.Add(new NpgsqlParameter("insId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = insumoIdEfectivo.HasValue ? (object)insumoIdEfectivo.Value : DBNull.Value });
        cmd.Parameters.AddWithValue("cod", codigo);
        cmd.Parameters.AddWithValue("nom", input.NombreProducto.Trim());
        cmd.Parameters.AddWithValue("marca", (object?)marcaClean ?? DBNull.Value);
        cmd.Parameters.AddWithValue("um", umClean);
        cmd.Parameters.AddWithValue("estFis", estadoFisico);
        cmd.Parameters.AddWithValue("pres", presentacion);
        cmd.Parameters.AddWithValue("logo", (object?)logoClean ?? DBNull.Value);
        cmd.Parameters.AddWithValue("pusd", pUsd);
        cmd.Parameters.AddWithValue("pnio", pNio);
        cmd.Parameters.AddWithValue("apDesc", input.AplicaDescuento);
        cmd.Parameters.AddWithValue("minUds", input.UnidadesMinimasDescuento <= 0 ? 1 : input.UnidadesMinimasDescuento);
        cmd.Parameters.AddWithValue("tipoDesc", string.IsNullOrWhiteSpace(input.TipoDescuento) ? "porcentaje" : input.TipoDescuento.ToLowerInvariant());
        cmd.Parameters.AddWithValue("pctDesc", input.DescuentoPorcentaje);
        cmd.Parameters.AddWithValue("monUsd", input.DescuentoMonetarioUsd);
        cmd.Parameters.AddWithValue("monNio", input.DescuentoMonetarioNio > 0 ? input.DescuentoMonetarioNio : Math.Round(input.DescuentoMonetarioUsd * tc, 2));
        cmd.Parameters.AddWithValue("notas", string.IsNullOrWhiteSpace(input.NotasPromocion) ? (object)DBNull.Value : input.NotasPromocion.Trim());

        var ok = await cmd.ExecuteNonQueryAsync() > 0;
        if (ok) InvalidarCachesOperativos();
        var extraMsgIns = creadoEnInventario ? " y creado en el Inventario" : "";
        return (ok, ok ? $"Producto '{input.NombreProducto}' agregado al catálogo{extraMsgIns} con éxito." : "Error al registrar el producto.");
    }

    public async Task<(bool Exito, string Mensaje, Guid? OrdenId)> CrearOrdenCompraAsync(CrearOrdenCompraInput input)
    {
        if (input.ProveedorId == Guid.Empty)
            return (false, "Debes seleccionar un proveedor.", null);

        if (input.Lineas == null || !input.Lineas.Any(l => l.Cantidad > 0))
            return (false, "Debes incluir al menos un producto con cantidad mayor a cero.", null);

        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        const decimal tasaCambio = 36.80m;
        var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

        // Generar número correlativo de orden de compra
        string numOrden;
        await using (var cmdNum = new NpgsqlCommand("SELECT COUNT(*) + 1 FROM ordenes_compra;", conn))
        {
            var count = Convert.ToInt64(await cmdNum.ExecuteScalarAsync());
            numOrden = $"OC-{DateTime.Today.Year}-{count:D4}";
        }

        // Consultar productos del catálogo para recalcular precios y reglas de descuento en servidor
        var prodIds = input.Lineas.Where(l => l.Cantidad > 0).Select(l => l.ProductoCatalogoId).Distinct().ToList();
        var productosDb = new Dictionary<Guid, (string Nombre, string Unidad, decimal PrecioUsd, decimal PrecioNio, bool AplicaDesc, int MinUds, string TipoDesc, decimal PctDesc, decimal MonUsd, decimal MonNio, Guid? InsumoId)>();

        string sqlProd = @"
            SELECT id, nombre_producto, unidad_medida, precio_unitario_usd, precio_unitario_nio,
                   aplica_descuento, unidades_minimas_descuento, tipo_descuento, descuento_porcentaje,
                   descuento_monetario_usd, descuento_monetario_nio, insumo_id
            FROM catalogo_proveedores_productos
            WHERE id = ANY(@ids);";

        await using (var cmdP = new NpgsqlCommand(sqlProd, conn))
        {
            cmdP.Parameters.AddWithValue("ids", prodIds.ToArray());
            await using var rP = await cmdP.ExecuteReaderAsync();
            while (await rP.ReadAsync())
            {
                productosDb[rP.GetGuid(0)] = (
                    rP.GetString(1),
                    rP.GetString(2),
                    rP.GetDecimal(3),
                    rP.GetDecimal(4),
                    rP.GetBoolean(5),
                    rP.GetInt32(6),
                    rP.GetString(7),
                    rP.GetDecimal(8),
                    rP.GetDecimal(9),
                    rP.GetDecimal(10),
                    rP.IsDBNull(11) ? null : rP.GetGuid(11)
                );
            }
        }

        decimal totalSubUsd = 0, totalDescUsd = 0, totalNetoUsd = 0;
        decimal totalSubNio = 0, totalDescNio = 0, totalNetoNio = 0;

        var lineasProcesadas = new List<(
            Guid ProductoId, string Descripcion, decimal Cantidad, string Unidad,
            decimal PrecioUsd, decimal PrecioNio, bool AplicoDesc, string TipoDesc,
            decimal DtoUnitarioUsd, decimal DtoLineaUsd, decimal SubLineaUsd, decimal TotalLineaUsd,
            decimal DtoLineaNio, decimal SubLineaNio, decimal TotalLineaNio, Guid? InsumoId
        )>();

        foreach (var l in input.Lineas.Where(l => l.Cantidad > 0))
        {
            if (!productosDb.TryGetValue(l.ProductoCatalogoId, out var p))
                continue;

            decimal cantidad = l.Cantidad;
            decimal subLineaUsd = Math.Round(cantidad * p.PrecioUsd, 2);
            decimal subLineaNio = Math.Round(cantidad * p.PrecioNio, 2);

            bool aplico = false;
            string tipo = "ninguno";
            decimal dtoUnitUsd = 0;
            decimal dtoUnitNio = 0;

            // Regla de descuento por volumen activada si cantidad >= unidades_minimas
            if (p.AplicaDesc && cantidad >= p.MinUds)
            {
                aplico = true;
                tipo = p.TipoDesc;
                if (p.TipoDesc.Equals("porcentaje", StringComparison.OrdinalIgnoreCase))
                {
                    dtoUnitUsd = Math.Round(p.PrecioUsd * (p.PctDesc / 100m), 2);
                    dtoUnitNio = Math.Round(p.PrecioNio * (p.PctDesc / 100m), 2);
                }
                else // monetario
                {
                    dtoUnitUsd = p.MonUsd > 0 ? p.MonUsd : Math.Round(p.MonNio / tasaCambio, 2);
                    dtoUnitNio = p.MonNio > 0 ? p.MonNio : Math.Round(p.MonUsd * tasaCambio, 2);
                }
            }

            decimal dtoLineaUsd = Math.Round(cantidad * dtoUnitUsd, 2);
            decimal totalLineaUsd = Math.Max(0, subLineaUsd - dtoLineaUsd);

            decimal dtoLineaNio = Math.Round(cantidad * dtoUnitNio, 2);
            decimal totalLineaNio = Math.Max(0, subLineaNio - dtoLineaNio);

            totalSubUsd += subLineaUsd;
            totalDescUsd += dtoLineaUsd;
            totalNetoUsd += totalLineaUsd;

            totalSubNio += subLineaNio;
            totalDescNio += dtoLineaNio;
            totalNetoNio += totalLineaNio;

            lineasProcesadas.Add((
                l.ProductoCatalogoId, p.Nombre, cantidad, p.Unidad,
                p.PrecioUsd, p.PrecioNio, aplico, tipo,
                dtoUnitUsd, dtoLineaUsd, subLineaUsd, totalLineaUsd,
                dtoLineaNio, subLineaNio, totalLineaNio, p.InsumoId
            ));
        }

        if (!lineasProcesadas.Any())
            return (false, "No se encontraron los productos especificados en el catálogo.", null);

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            var ordenId = Guid.NewGuid();
            string sqlInsertOrden = @"
                INSERT INTO ordenes_compra (
                    id, granja_id, numero_orden, proveedor_id, fecha_emision, fecha_entrega_esperada,
                    moneda, tasa_cambio, estado, subtotal_usd, descuento_usd, total_usd,
                    subtotal_nio, descuento_nio, total_nio, solicitado_por_id, observaciones
                ) VALUES (
                    @id, @granja, @num, @prov, CURRENT_DATE, @fechaEnt,
                    @moneda, @tc, 'emitida', @subUsd, @descUsd, @totUsd,
                    @subNio, @descNio, @totNio, @solicId, @obs
                );";

            await using (var cmdO = new NpgsqlCommand(sqlInsertOrden, conn, tx))
            {
                cmdO.Parameters.AddWithValue("id", ordenId);
                cmdO.Parameters.AddWithValue("granja", granjaId);
                cmdO.Parameters.AddWithValue("num", numOrden);
                cmdO.Parameters.AddWithValue("prov", input.ProveedorId);
                cmdO.Parameters.AddWithValue("fechaEnt", (object?)input.FechaEntregaEsperada ?? DBNull.Value);
                cmdO.Parameters.AddWithValue("moneda", string.IsNullOrWhiteSpace(input.Moneda) ? "USD" : input.Moneda);
                cmdO.Parameters.AddWithValue("tc", tasaCambio);
                cmdO.Parameters.AddWithValue("subUsd", totalSubUsd);
                cmdO.Parameters.AddWithValue("descUsd", totalDescUsd);
                cmdO.Parameters.AddWithValue("totUsd", totalNetoUsd);
                cmdO.Parameters.AddWithValue("subNio", totalSubNio);
                cmdO.Parameters.AddWithValue("descNio", totalDescNio);
                cmdO.Parameters.AddWithValue("totNio", totalNetoNio);
                cmdO.Parameters.AddWithValue("solicId", (object?)CurrentUserIdDb ?? DBNull.Value);
                cmdO.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? (object)DBNull.Value : input.Observaciones.Trim());
                await cmdO.ExecuteNonQueryAsync();
            }

            // Insertar líneas
            foreach (var lp in lineasProcesadas)
            {
                string sqlDet = @"
                    INSERT INTO ordenes_compra_detalles (
                        orden_compra_id, catalogo_producto_id, insumo_id, descripcion, cantidad, unidad_medida,
                        precio_unitario_usd, precio_unitario_nio, aplico_descuento, tipo_descuento,
                        monto_descuento_unitario_usd, monto_descuento_linea_usd, subtotal_linea_usd, total_linea_usd,
                        monto_descuento_linea_nio, total_linea_nio
                    ) VALUES (
                        @ordId, @prodId, @insId, @desc, @cant, @um,
                        @puUsd, @puNio, @apDesc, @tipoDesc,
                        @dtoUnitUsd, @dtoLinUsd, @subUsd, @totUsd,
                        @dtoLinNio, @totNio
                    );";

                await using var cmdD = new NpgsqlCommand(sqlDet, conn, tx);
                cmdD.Parameters.AddWithValue("ordId", ordenId);
                cmdD.Parameters.AddWithValue("prodId", lp.ProductoId);
                cmdD.Parameters.AddWithValue("insId", (object?)lp.InsumoId ?? DBNull.Value);
                cmdD.Parameters.AddWithValue("desc", lp.Descripcion);
                cmdD.Parameters.AddWithValue("cant", lp.Cantidad);
                cmdD.Parameters.AddWithValue("um", lp.Unidad);
                cmdD.Parameters.AddWithValue("puUsd", lp.PrecioUsd);
                cmdD.Parameters.AddWithValue("puNio", lp.PrecioNio);
                cmdD.Parameters.AddWithValue("apDesc", lp.AplicoDesc);
                cmdD.Parameters.AddWithValue("tipoDesc", lp.TipoDesc);
                cmdD.Parameters.AddWithValue("dtoUnitUsd", lp.DtoUnitarioUsd);
                cmdD.Parameters.AddWithValue("dtoLinUsd", lp.DtoLineaUsd);
                cmdD.Parameters.AddWithValue("subUsd", lp.SubLineaUsd);
                cmdD.Parameters.AddWithValue("totUsd", lp.TotalLineaUsd);
                cmdD.Parameters.AddWithValue("dtoLinNio", lp.DtoLineaNio);
                cmdD.Parameters.AddWithValue("totNio", lp.TotalLineaNio);
                await cmdD.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();

            string mensaje = totalDescUsd > 0 
                ? $"Orden {numOrden} emitida con éxito. Total: ${totalNetoUsd:N2} USD (C$ {totalNetoNio:N2} NIO), ¡con descuento por volumen aplicado de ${totalDescUsd:N2} USD (C$ {totalDescNio:N2} NIO)!"
                : $"Orden {numOrden} emitida con éxito. Total: ${totalNetoUsd:N2} USD (C$ {totalNetoNio:N2} NIO).";

            return (true, mensaje, ordenId);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error al crear orden de compra");
            return (false, "Error interno al generar la orden de compra: " + ex.Message, null);
        }
    }

    public async Task<(bool Exito, string Mensaje)> RecibirOrdenCompraEnKardexAsync(
        Guid ordenId, string recibidoPor, string? loteFabricante = null, DateTime? fechaVencimiento = null, string? bodegaDestino = null)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            string sqlOrden = @"
                SELECT o.numero_orden, o.estado, o.granja_id, COALESCE(p.nombre_comercial, 'Proveedor Homologado'),
                       o.total_usd, o.gasto_transaccion_id, COALESCE(o.tipo_compra, 'producto'), COALESCE(o.numero_factura, '')
                FROM ordenes_compra o
                LEFT JOIN proveedores p ON p.id = o.proveedor_id
                WHERE o.id = @id FOR UPDATE OF o;";
            string numOrden;
            string estadoActual;
            Guid granjaId;
            string proveedorNombre;
            decimal totalOrdenUsd;
            Guid? gastoTxExistente;
            string tipoCompraOrden;
            string numFacturaOrden;
            await using (var cmdO = new NpgsqlCommand(sqlOrden, conn, tx))
            {
                cmdO.Parameters.AddWithValue("id", ordenId);
                await using var rO = await cmdO.ExecuteReaderAsync();
                if (!await rO.ReadAsync())
                    return (false, "Orden de compra no encontrada.");
                numOrden = rO.GetString(0);
                estadoActual = rO.GetString(1);
                granjaId = rO.GetGuid(2);
                proveedorNombre = rO.GetString(3);
                totalOrdenUsd = rO.GetDecimal(4);
                gastoTxExistente = rO.IsDBNull(5) ? null : rO.GetGuid(5);
                tipoCompraOrden = rO.GetString(6);
                numFacturaOrden = rO.GetString(7);
            }

            if (estadoActual == "recibida_kardex")
                return (false, $"La orden {numOrden} ya fue recibida en inventario previamente.");

            // Leer las líneas de la orden para ingresarlas al Kardex
            var detalles = new List<(Guid DetalleId, Guid? InsumoId, string CodigoProd, string Descripcion, decimal Cantidad, string Unidad, decimal CostoUnitarioUsd)>();
            await using (var cmdDet = new NpgsqlCommand(@"
                SELECT d.id, COALESCE(d.insumo_id, cp.insumo_id), COALESCE(cp.codigo_producto, 'INS-' || substr(d.id::text, 1, 6)),
                       d.descripcion, d.cantidad, d.unidad_medida,
                       CASE WHEN d.cantidad > 0 THEN ROUND(d.total_linea_usd / d.cantidad, 4) ELSE d.precio_unitario_usd END
                FROM ordenes_compra_detalles d
                LEFT JOIN catalogo_proveedores_productos cp ON cp.id = d.catalogo_producto_id
                WHERE d.orden_compra_id = @id;", conn, tx))
            {
                cmdDet.Parameters.AddWithValue("id", ordenId);
                await using var rD = await cmdDet.ExecuteReaderAsync();
                while (await rD.ReadAsync())
                {
                    detalles.Add((
                        rD.GetGuid(0),
                        rD.IsDBNull(1) ? null : rD.GetGuid(1),
                        rD.GetString(2),
                        rD.GetString(3),
                        rD.GetDecimal(4),
                        rD.GetString(5),
                        rD.GetDecimal(6)
                    ));
                }
            }

            // Resolver silo de destino si coincide con bodegaDestino (o automáticamente si solo hay 1 silo para alimento)
            Guid? siloId = null;
            if (!string.IsNullOrWhiteSpace(bodegaDestino))
            {
                await using var cmdSilo = new NpgsqlCommand("SELECT id, nombre FROM silos_depositos WHERE lower(nombre) = lower(@exact) OR lower(codigo) = lower(@exact) OR nombre ILIKE @nom OR codigo ILIKE @nom ORDER BY (lower(nombre) = lower(@exact)) DESC LIMIT 1;", conn, tx);
                cmdSilo.Parameters.AddWithValue("exact", bodegaDestino.Trim());
                cmdSilo.Parameters.AddWithValue("nom", $"%{bodegaDestino.Trim()}%");
                await using var rS = await cmdSilo.ExecuteReaderAsync();
                if (await rS.ReadAsync())
                {
                    siloId = rS.GetGuid(0);
                    bodegaDestino = rS.GetString(1);
                }
            }

            bool tieneAlimentoOrden = tipoCompraOrden == "alimento"
                || detalles.Any(d => InferirCodigoCategoria(d.CodigoProd, d.Descripcion, d.Unidad) is "ALIM" or "MP" or "PRE");
            if (!siloId.HasValue && tieneAlimentoOrden)
            {
                var silosActivos = new List<(Guid Id, string Nombre)>();
                await using (var cmdSL = new NpgsqlCommand("SELECT id, nombre FROM silos_depositos ORDER BY codigo;", conn, tx))
                await using (var rSL = await cmdSL.ExecuteReaderAsync())
                {
                    while (await rSL.ReadAsync()) silosActivos.Add((rSL.GetGuid(0), rSL.GetString(1)));
                }
                if (silosActivos.Count == 1)
                {
                    siloId = silosActivos[0].Id;
                    bodegaDestino = silosActivos[0].Nombre;
                }
                else if (silosActivos.Count > 1)
                {
                    await tx.RollbackAsync();
                    return (false, "Esta orden contiene alimento y hay más de 1 silo registrado: selecciona el silo destino en el modal de recepción.");
                }
            }

            bool tieneSanidad = false;
            decimal kgCargadosSilo = 0m;
            foreach (var det in detalles)
            {
                Guid? insumoId = det.InsumoId;
                if (!insumoId.HasValue)
                {
                    await using var cmdFindIns = new NpgsqlCommand(@"
                        SELECT id FROM insumos_catalogo
                        WHERE codigo_sku = @sku OR lower(nombre) = lower(@nom)
                        LIMIT 1;", conn, tx);
                    cmdFindIns.Parameters.AddWithValue("sku", det.CodigoProd);
                    cmdFindIns.Parameters.AddWithValue("nom", det.Descripcion);
                    var found = await cmdFindIns.ExecuteScalarAsync();
                    if (found != null)
                    {
                        insumoId = (Guid)found;
                    }
                    else
                    {
                        var codCat = InferirCodigoCategoria(det.CodigoProd, det.Descripcion, det.Unidad);
                        if (codCat is "MED" or "BIO" or "KIT") tieneSanidad = true;
                        Guid catId;
                        await using (var cmdCat = new NpgsqlCommand("SELECT id FROM categorias_insumos WHERE codigo = @c LIMIT 1;", conn, tx))
                        {
                            cmdCat.Parameters.AddWithValue("c", codCat);
                            var resCat = await cmdCat.ExecuteScalarAsync();
                            if (resCat is Guid gC) catId = gC;
                            else
                            {
                                await using var cmdCatAny = new NpgsqlCommand("SELECT id FROM categorias_insumos ORDER BY codigo LIMIT 1;", conn, tx);
                                catId = (Guid)(await cmdCatAny.ExecuteScalarAsync())!;
                            }
                        }
                        insumoId = Guid.NewGuid();
                        await using var cmdNewIns = new NpgsqlCommand(@"
                            INSERT INTO insumos_catalogo (id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida, stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd, silo_deposito_id, activo)
                            VALUES (@id, @granja, @cat, @sku, @nom, @um, 0, 10, @costo, @silo, true);", conn, tx);
                        cmdNewIns.Parameters.AddWithValue("id", insumoId.Value);
                        cmdNewIns.Parameters.AddWithValue("granja", granjaId);
                        cmdNewIns.Parameters.AddWithValue("cat", catId);
                        cmdNewIns.Parameters.AddWithValue("sku", det.CodigoProd);
                        cmdNewIns.Parameters.AddWithValue("nom", det.Descripcion);
                        cmdNewIns.Parameters.AddWithValue("um", det.Unidad);
                        cmdNewIns.Parameters.AddWithValue("costo", det.CostoUnitarioUsd);
                        cmdNewIns.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
                        await cmdNewIns.ExecuteNonQueryAsync();
                    }
                }

                await using var cmdKardex = new NpgsqlCommand(@"
                    INSERT INTO movimientos_kardex (granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora, cantidad, costo_unitario_usd, documento_referencia, proveedor, responsable_id)
                    VALUES (@granja, @insumo, @silo, 'entrada_compra', NOW(), @cant, @costo, @doc, @prov, @uid);", conn, tx);
                cmdKardex.Parameters.AddWithValue("granja", granjaId);
                cmdKardex.Parameters.AddWithValue("insumo", insumoId.Value);
                cmdKardex.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloId ?? DBNull.Value });
                cmdKardex.Parameters.AddWithValue("cant", det.Cantidad);
                cmdKardex.Parameters.AddWithValue("costo", det.CostoUnitarioUsd);
                cmdKardex.Parameters.AddWithValue("doc", $"OC {numOrden}" + (string.IsNullOrWhiteSpace(loteFabricante) ? "" : $" · Lote {loteFabricante.Trim()}"));
                cmdKardex.Parameters.AddWithValue("prov", proveedorNombre);
                cmdKardex.Parameters.AddWithValue("uid", CurrentUserIdDb);
                await cmdKardex.ExecuteNonQueryAsync();

                if (siloId.HasValue)
                {
                    var cantKgSilo = ConvertirAKgParaSilo(det.Cantidad, det.Unidad);
                    kgCargadosSilo += cantKgSilo;
                    var deltaKg = Math.Round(cantKgSilo - det.Cantidad, 2);
                    if (deltaKg != 0m)
                    {
                        await using var cmdAdjS = new NpgsqlCommand(@"
                            UPDATE silos_depositos
                            SET nivel_actual_kg = GREATEST(0, nivel_actual_kg + @delta),
                                ultima_sincronizacion = NOW()
                            WHERE id = @sid;", conn, tx);
                        cmdAdjS.Parameters.AddWithValue("delta", deltaKg);
                        cmdAdjS.Parameters.AddWithValue("sid", siloId.Value);
                        await cmdAdjS.ExecuteNonQueryAsync();
                    }
                }

                if (det.CostoUnitarioUsd > 0)
                {
                    await using var cmdUpdCost = new NpgsqlCommand(@"
                        UPDATE insumos_catalogo
                        SET costo_unitario_promedio_usd = CASE
                                WHEN costo_unitario_promedio_usd <= 0 THEN @costo
                                WHEN stock_actual > 0 THEN ROUND((((GREATEST(0, stock_actual - @cant) * costo_unitario_promedio_usd) + (@cant * @costo)) / stock_actual), 4)
                                ELSE @costo
                            END,
                            estado_stock = CASE WHEN stock_actual <= stock_minimo_seguridad THEN 'reabastecer_urgente' ELSE 'optimo' END,
                            updated_at = NOW()
                        WHERE id = @id;", conn, tx);
                    cmdUpdCost.Parameters.AddWithValue("costo", det.CostoUnitarioUsd);
                    cmdUpdCost.Parameters.AddWithValue("cant", det.Cantidad);
                    cmdUpdCost.Parameters.AddWithValue("id", insumoId.Value);
                    await cmdUpdCost.ExecuteNonQueryAsync();
                }
            }

            Guid? nuevoGastoId = gastoTxExistente;
            if (!nuevoGastoId.HasValue && totalOrdenUsd > 0)
            {
                var ccCod = (tipoCompraOrden == "alimento" || !tieneSanidad) ? "CC-ALIM" : "CC-SAN";
                if (tipoCompraOrden != "alimento" && !tieneSanidad && detalles.All(d => InferirCodigoCategoria(d.CodigoProd, d.Descripcion, d.Unidad) is "MED" or "BIO" or "KIT"))
                    ccCod = "CC-SAN";
                Guid? ccId = null;
                await using (var cmdCc = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @g ORDER BY (codigo = @cod) DESC, codigo LIMIT 1;", conn, tx))
                {
                    cmdCc.Parameters.AddWithValue("g", granjaId);
                    cmdCc.Parameters.AddWithValue("cod", ccCod);
                    var rCc = await cmdCc.ExecuteScalarAsync();
                    if (rCc is Guid gCc) ccId = gCc;
                }
                if (ccId.HasValue)
                {
                    nuevoGastoId = Guid.NewGuid();
                    var resumenDet = string.Join(", ", detalles.Take(3).Select(d => $"{d.Descripcion} ({d.Cantidad:0.##} {d.Unidad})"));
                    if (detalles.Count > 3) resumenDet += $" +{detalles.Count - 3} más";
                    await using var cmdGasto = new NpgsqlCommand(@"
                        INSERT INTO gastos_operativos_transacciones (
                            id, granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable,
                            monto_usd, monto_total_usd, concepto_detalle, concepto,
                            proveedor_factura, proveedor_beneficiario, numero_factura_soporte,
                            naturaleza_gasto, categoria_contable, es_planificado, registrado_por_id
                        ) VALUES (
                            @id, @granja, NULL, @cc, 'egreso_operativo', CURRENT_DATE,
                            @monto, @monto, @detalle, @concepto,
                            @prov, @prov, @fact,
                            'variable', @catCont, TRUE, @uid
                        );", conn, tx);
                    cmdGasto.Parameters.AddWithValue("id", nuevoGastoId.Value);
                    cmdGasto.Parameters.AddWithValue("granja", granjaId);
                    cmdGasto.Parameters.AddWithValue("cc", ccId.Value);
                    cmdGasto.Parameters.AddWithValue("monto", Math.Round(totalOrdenUsd, 2));
                    cmdGasto.Parameters.AddWithValue("detalle", $"Compra {numOrden}: {resumenDet}");
                    cmdGasto.Parameters.AddWithValue("concepto", $"Compra {numOrden} ({detalles.Count} ítems)");
                    cmdGasto.Parameters.AddWithValue("prov", proveedorNombre);
                    cmdGasto.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(numFacturaOrden) ? numOrden : numFacturaOrden);
                    cmdGasto.Parameters.AddWithValue("catCont", tipoCompraOrden == "alimento" ? "Alimentación" : "Insumos / Farmacia");
                    cmdGasto.Parameters.AddWithValue("uid", CurrentUserIdDb);
                    await cmdGasto.ExecuteNonQueryAsync();
                }
            }

            // Actualizar estado a recibida_kardex con lote, fecha de vencimiento, bodega y enlace contable
            string sqlUpd = @"
                UPDATE ordenes_compra 
                SET estado = 'recibida_kardex',
                    recibido_por = @recibido,
                    fecha_recepcion = NOW(),
                    lote_fabricante = @loteFab,
                    fecha_vencimiento = @venc,
                    bodega_destino = @bodega,
                    gasto_transaccion_id = COALESCE(gasto_transaccion_id, @gastoId)
                WHERE id = @id;";

            await using (var cmdUpd = new NpgsqlCommand(sqlUpd, conn, tx))
            {
                cmdUpd.Parameters.AddWithValue("id", ordenId);
                cmdUpd.Parameters.AddWithValue("recibido", (object?)recibidoPor ?? DBNull.Value);
                cmdUpd.Parameters.AddWithValue("loteFab", string.IsNullOrWhiteSpace(loteFabricante) ? (object)DBNull.Value : loteFabricante.Trim());
                cmdUpd.Parameters.AddWithValue("venc", fechaVencimiento.HasValue ? (object)fechaVencimiento.Value : DBNull.Value);
                cmdUpd.Parameters.AddWithValue("bodega", string.IsNullOrWhiteSpace(bodegaDestino) ? (object)DBNull.Value : bodegaDestino.Trim());
                cmdUpd.Parameters.Add(new NpgsqlParameter("gastoId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)nuevoGastoId ?? DBNull.Value });
                await cmdUpd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var siloMsg = siloId.HasValue && kgCargadosSilo > 0
                ? $" (+{kgCargadosSilo:0.##} kg cargados al silo '{bodegaDestino}')"
                : "";
            return (true, $"Orden {numOrden} recibida en Kardex y contabilizada ({detalles.Count} renglones){siloMsg}.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error al recibir orden de compra");
            return (false, "No se pudo recibir la orden en Kardex.");
        }
    }

    private static decimal ConvertirAKgParaSilo(decimal cantidad, string? unidad)
    {
        if (cantidad <= 0m) return 0m;
        var u = (unidad ?? "").Trim().ToLowerInvariant();
        decimal factor = 1m;
        if (u.Contains("ton") || u == "tm") factor = 1000m;
        else if (u.Contains("qq") || u.Contains("quintal") || u.Contains("100 lb") || u.Contains("100lb")) factor = 45.3592m;
        else if (u.Contains("saco") || u.Contains("bolsa") || u.Contains("bulto"))
        {
            if (u.Contains("50")) factor = 50m;
            else if (u.Contains("40")) factor = 40m;
            else if (u.Contains("25")) factor = 25m;
            else factor = 45.3592m;
        }
        else if (u.Contains("lb") || u.Contains("libra")) factor = 0.453592m;
        return Math.Round(cantidad * factor, 2);
    }

    private static string InferirCodigoCategoria(string? sku, string? nombre, string? unidad)
    {
        var txt = $"{sku} {nombre} {unidad}".ToUpperInvariant();
        if (txt.Contains("MED-") || txt.Contains("VAC") || txt.Contains("IVERMEC") || txt.Contains("CATOSAL")
            || txt.Contains("DEXA") || txt.Contains("VIT") || txt.Contains("HIERRO") || txt.Contains("ML")
            || txt.Contains("ANTIB") || txt.Contains("FARM"))
            return "MED";
        if (txt.Contains("BIO-") || txt.Contains("DESINF") || txt.Contains("CLOR") || txt.Contains("YODO"))
            return "BIO";
        if (txt.Contains("KIT-") || txt.Contains("JERING") || txt.Contains("AGUJ") || txt.Contains("GUANT"))
            return "KIT";
        if (txt.Contains("PRE-") || txt.Contains("PREINI") || txt.Contains("ADITIV"))
            return "PRE";
        if (txt.Contains("MP-") || txt.Contains("MAIZ") || txt.Contains("SOYA") || txt.Contains("GRANO"))
            return "MP";
        return "ALIM";
    }

    public async Task<(bool Exito, string Mensaje, Guid? OrdenId)> RegistrarCompraDirectaAsync(RegistrarCompraDirectaInput input)
    {
        await EnsureBaseEntitiesAsync();
        const decimal tasaCambio = 36.80m;
        var tipo = (input.TipoCompra ?? "producto").Trim().ToLowerInvariant();
        if (tipo is not ("cerdos" or "alimento" or "producto"))
            tipo = "producto";

        var moneda = string.Equals(input.Moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "USD" : "NIO";
        var granjaId = Guid.Parse("a0000000-0000-0000-0000-000000000001");

        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // Resolver o crear proveedor para el historial de ordenes_compra
        Guid provId;
        string provNombre;
        if (input.ProveedorId.HasValue && input.ProveedorId.Value != Guid.Empty)
        {
            await using var cmdP = new NpgsqlCommand("SELECT id, nombre_comercial FROM proveedores WHERE id = @id LIMIT 1;", conn);
            cmdP.Parameters.AddWithValue("id", input.ProveedorId.Value);
            await using var rP = await cmdP.ExecuteReaderAsync();
            if (await rP.ReadAsync())
            {
                provId = rP.GetGuid(0);
                provNombre = rP.GetString(1);
            }
            else
            {
                return (false, "El proveedor seleccionado no existe.", null);
            }
        }
        else
        {
            provNombre = string.IsNullOrWhiteSpace(input.ProveedorNombre) ? "Proveedor General" : input.ProveedorNombre.Trim();
            await using (var cmdFindP = new NpgsqlCommand("SELECT id, nombre_comercial FROM proveedores WHERE lower(nombre_comercial) = lower(@nom) LIMIT 1;", conn))
            {
                cmdFindP.Parameters.AddWithValue("nom", provNombre);
                await using var rFp = await cmdFindP.ExecuteReaderAsync();
                if (await rFp.ReadAsync())
                {
                    provId = rFp.GetGuid(0);
                    provNombre = rFp.GetString(1);
                }
                else
                {
                    provId = Guid.NewGuid();
                    await rFp.CloseAsync();
                    var codP = "PRV-" + provId.ToString("N")[..6].ToUpperInvariant();
                    await using var cmdInsP = new NpgsqlCommand(@"
                        INSERT INTO proveedores (id, granja_id, codigo, nombre_comercial, condiciones_pago, activo)
                        VALUES (@id, @granja, @cod, @nom, 'Contado', TRUE);", conn);
                    cmdInsP.Parameters.AddWithValue("id", provId);
                    cmdInsP.Parameters.AddWithValue("granja", granjaId);
                    cmdInsP.Parameters.AddWithValue("cod", codP);
                    cmdInsP.Parameters.AddWithValue("nom", provNombre);
                    await cmdInsP.ExecuteNonQueryAsync();
                }
            }
        }

        string prefixNum = tipo == "cerdos" ? "OC-CERD" : (tipo == "alimento" ? "OC-ALIM" : "OC-PROD");
        string numOrden;
        await using (var cmdNum = new NpgsqlCommand("SELECT COUNT(*) + 1 FROM ordenes_compra;", conn))
        {
            var count = Convert.ToInt64(await cmdNum.ExecuteScalarAsync());
            numOrden = $"{prefixNum}-{DateTime.Today.Year}-{count:D4}";
        }

        var recibidoPor = ResolveUserName(null);
        if (string.IsNullOrWhiteSpace(recibidoPor)) recibidoPor = "Administrador";

        // =====================================================================
        // CASO 1: COMPRA DE CERDOS (Crea cerdos/lote + orden + gasto contable)
        // =====================================================================
        if (tipo == "cerdos")
        {
            var distEtapasCerdos = ParseDistribucionEtapas(input.DistribucionEtapasJson);
            int sumHM = Math.Max(0, input.CantidadHembras ?? 0) + Math.Max(0, input.CantidadMachos ?? 0);
            int cantCerdos = distEtapasCerdos.Count > 0
                ? distEtapasCerdos.Sum(x => x.CantidadHembras + x.CantidadMachos)
                : (sumHM > 0 ? sumHM : (input.CantidadCerdos > 0 ? input.CantidadCerdos : (int)Math.Round(input.Cantidad)));
            if (cantCerdos < 1 || cantCerdos > 500)
                return (false, "La cantidad de cerdos debe estar entre 1 y 500.", null);
            if ((!input.JaulaCorralId.HasValue || input.JaulaCorralId.Value == Guid.Empty) && distEtapasCerdos.Count == 0)
                return (false, "Debes seleccionar la jaula o corral destino para los cerdos comprados.", null);

            decimal costoRaw = input.CostoUnitarioCerdo > 0 ? input.CostoUnitarioCerdo : input.CostoUnitario;
            if (costoRaw <= 0)
                return (false, "Ingresa el precio de compra por cerdo.", null);

            decimal unitUsd = moneda == "USD" ? Math.Round(costoRaw, 2) : Math.Round(costoRaw / tasaCambio, 2);
            decimal unitNio = moneda == "NIO" ? Math.Round(costoRaw, 2) : Math.Round(costoRaw * tasaCambio, 2);
            decimal totUsd = Math.Round(unitUsd * cantCerdos, 2);
            decimal totNio = Math.Round(unitNio * cantCerdos, 2);

            var resCerdos = await RegistrarVariosCerdosEnJaulaAsync(new RegistroLoteCerdosJaulaInput
            {
                JaulaCorralId = input.JaulaCorralId,
                LoteCodigo = string.IsNullOrWhiteSpace(input.LoteExistenteCodigo) ? null : input.LoteExistenteCodigo.Trim(),
                CrearLoteNuevo = string.IsNullOrWhiteSpace(input.LoteExistenteCodigo) && input.CrearLoteNuevo,
                Cantidad = cantCerdos,
                CantidadHembras = input.CantidadHembras,
                CantidadMachos = input.CantidadMachos,
                TipoMacho = string.IsNullOrWhiteSpace(input.TipoMacho) ? "Macho" : input.TipoMacho,
                DistribucionEtapasJson = input.DistribucionEtapasJson,
                PrefijoCrotal = string.IsNullOrWhiteSpace(input.PrefijoCrotal) ? "CMP-" : input.PrefijoCrotal.Trim(),
                Sexo = string.IsNullOrWhiteSpace(input.Sexo) ? "Mixto" : input.Sexo,
                FechaNacimiento = input.FechaNacimiento ?? DateTime.Today.AddDays(-30),
                PesoPromedioKg = input.PesoPromedioKg > 0 ? input.PesoPromedioKg : 12.0m,
                LineaGenetica = string.IsNullOrWhiteSpace(input.LineaGenetica) ? "Topigs Norsvin 70" : input.LineaGenetica,
                OrigenIngreso = "compra_externa",
                ProveedorCompra = provNombre,
                CostoUnitario = costoRaw,
                MonedaCosto = moneda,
                NumeroFacturaCompra = string.IsNullOrWhiteSpace(input.NumeroFactura) ? numOrden : input.NumeroFactura.Trim(),
                RegistrarGastoFinanzas = input.RegistrarGastoFinanzas,
                Observaciones = input.Observaciones
            });

            if (!resCerdos.Ok)
                return (false, resCerdos.Message, null);

            var ordenId = Guid.NewGuid();
            await using var txC = await conn.BeginTransactionAsync();
            try
            {
                await using var cmdOrdC = new NpgsqlCommand(@"
                    INSERT INTO ordenes_compra (
                        id, granja_id, numero_orden, proveedor_id, fecha_emision, moneda, tasa_cambio, estado,
                        subtotal_usd, descuento_usd, total_usd, subtotal_nio, descuento_nio, total_nio,
                        solicitado_por_id, recibido_por, fecha_recepcion, bodega_destino, observaciones,
                        tipo_compra, numero_factura
                    ) VALUES (
                        @id, @granja, @num, @prov, @fecha, @moneda, @tc, 'recibida_kardex',
                        @totUsd, 0, @totUsd, @totNio, 0, @totNio,
                        @uid, @recib, NOW(), @bodega, @obs,
                        'cerdos', @fact
                    );", conn, txC);
                cmdOrdC.Parameters.AddWithValue("id", ordenId);
                cmdOrdC.Parameters.AddWithValue("granja", granjaId);
                cmdOrdC.Parameters.AddWithValue("num", numOrden);
                cmdOrdC.Parameters.AddWithValue("prov", provId);
                cmdOrdC.Parameters.AddWithValue("fecha", (input.FechaCompra ?? DateTime.Today).Date);
                cmdOrdC.Parameters.AddWithValue("moneda", moneda);
                cmdOrdC.Parameters.AddWithValue("tc", tasaCambio);
                cmdOrdC.Parameters.AddWithValue("totUsd", totUsd);
                cmdOrdC.Parameters.AddWithValue("totNio", totNio);
                cmdOrdC.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmdOrdC.Parameters.AddWithValue("recib", recibidoPor);
                cmdOrdC.Parameters.AddWithValue("bodega", "Corrales / Jaulas");
                cmdOrdC.Parameters.AddWithValue("obs", $"{resCerdos.Message} {(input.Observaciones ?? "").Trim()}".Trim());
                cmdOrdC.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(input.NumeroFactura) ? numOrden : input.NumeroFactura.Trim());
                await cmdOrdC.ExecuteNonQueryAsync();

                await using var cmdDetC = new NpgsqlCommand(@"
                    INSERT INTO ordenes_compra_detalles (
                        orden_compra_id, descripcion, cantidad, unidad_medida,
                        precio_unitario_usd, precio_unitario_nio, subtotal_linea_usd, total_linea_usd, total_linea_nio
                    ) VALUES (
                        @ordId, @desc, @cant, 'Cabezas',
                        @uUsd, @uNio, @totUsd, @totUsd, @totNio
                    );", conn, txC);
                cmdDetC.Parameters.AddWithValue("ordId", ordenId);
                cmdDetC.Parameters.AddWithValue("desc", $"Compra de {cantCerdos} cerdos ({resCerdos.RangoCrotales})");
                cmdDetC.Parameters.AddWithValue("cant", (decimal)cantCerdos);
                cmdDetC.Parameters.AddWithValue("uUsd", unitUsd);
                cmdDetC.Parameters.AddWithValue("uNio", unitNio);
                cmdDetC.Parameters.AddWithValue("totUsd", totUsd);
                cmdDetC.Parameters.AddWithValue("totNio", totNio);
                await cmdDetC.ExecuteNonQueryAsync();

                await txC.CommitAsync();
                InvalidarCachesOperativos();
                return (true, $"Compra {numOrden} registrada: {resCerdos.Message}", ordenId);
            }
            catch (Exception ex)
            {
                await txC.RollbackAsync();
                _logger.LogError(ex, "Error guardando historial OC para compra de cerdos");
                return (true, resCerdos.Message + " (Cerdos creados, pero no se pudo enlazar al historial de OC).", null);
            }
        }

        // =====================================================================
        // CASO 2 y 3: COMPRA DE ALIMENTO O PRODUCTOS / FÁRMACOS
        // =====================================================================
        if (input.Cantidad <= 0)
            return (false, "La cantidad comprada debe ser mayor que cero.", null);
        if (input.CostoUnitario <= 0)
            return (false, "Ingresa el costo unitario de compra.", null);

        decimal unitPUsd = moneda == "USD" ? Math.Round(input.CostoUnitario, 4) : Math.Round(input.CostoUnitario / tasaCambio, 4);
        decimal unitPNio = moneda == "NIO" ? Math.Round(input.CostoUnitario, 2) : Math.Round(input.CostoUnitario * tasaCambio, 2);
        decimal totalUsd = Math.Round(unitPUsd * input.Cantidad, 2);
        decimal totalNio = Math.Round(unitPNio * input.Cantidad, 2);

        await using var tx = await conn.BeginTransactionAsync();
        try
        {
            Guid insumoId;
            string insumoNombre;
            string insumoUnidad;
            string catCodigo;
            Guid? siloDestinoId = input.SiloDestinoId.HasValue && input.SiloDestinoId != Guid.Empty ? input.SiloDestinoId : null;

            if (input.InsumoId.HasValue && input.InsumoId.Value != Guid.Empty && !input.CrearNuevoInsumo)
            {
                await using var cmdIns = new NpgsqlCommand(@"
                    SELECT i.id, i.nombre, i.unidad_medida, c.codigo, i.silo_deposito_id
                    FROM insumos_catalogo i
                    JOIN categorias_insumos c ON c.id = i.categoria_id
                    WHERE i.id = @id LIMIT 1;", conn, tx);
                cmdIns.Parameters.AddWithValue("id", input.InsumoId.Value);
                await using var rI = await cmdIns.ExecuteReaderAsync();
                if (!await rI.ReadAsync())
                    return (false, "El insumo seleccionado no existe en el catálogo.", null);
                insumoId = rI.GetGuid(0);
                insumoNombre = rI.GetString(1);
                insumoUnidad = string.IsNullOrWhiteSpace(input.UnidadMedida) ? rI.GetString(2) : input.UnidadMedida.Trim();
                catCodigo = rI.GetString(3);
                if (!siloDestinoId.HasValue && !rI.IsDBNull(4))
                    siloDestinoId = rI.GetGuid(4);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(input.NuevoInsumoNombre))
                    return (false, "Selecciona un insumo existente o escribe el nombre del nuevo insumo a crear.", null);

                catCodigo = string.IsNullOrWhiteSpace(input.NuevoInsumoCategoriaCodigo)
                    ? (tipo == "alimento" ? "ALIM" : "MED")
                    : input.NuevoInsumoCategoriaCodigo.Trim().ToUpperInvariant();
                Guid catId;
                await using (var cmdCat = new NpgsqlCommand("SELECT id FROM categorias_insumos WHERE codigo = @cod LIMIT 1;", conn, tx))
                {
                    cmdCat.Parameters.AddWithValue("cod", catCodigo);
                    var rC = await cmdCat.ExecuteScalarAsync();
                    if (rC is Guid gC) catId = gC;
                    else
                    {
                        await using var cmdCatFb = new NpgsqlCommand("SELECT id FROM categorias_insumos ORDER BY codigo LIMIT 1;", conn, tx);
                        catId = (Guid)(await cmdCatFb.ExecuteScalarAsync())!;
                    }
                }

                insumoId = Guid.NewGuid();
                insumoNombre = input.NuevoInsumoNombre.Trim();
                insumoUnidad = string.IsNullOrWhiteSpace(input.UnidadMedida) ? (tipo == "alimento" ? "Kg" : "ml") : input.UnidadMedida.Trim();
                var sku = string.IsNullOrWhiteSpace(input.NuevoInsumoSku)
                    ? $"{catCodigo}-{insumoId.ToString("N")[..6].ToUpperInvariant()}"
                    : input.NuevoInsumoSku.Trim().ToUpperInvariant();

                await using var cmdNewIns = new NpgsqlCommand(@"
                    INSERT INTO insumos_catalogo (
                        id, granja_id, categoria_id, codigo_sku, nombre, unidad_medida,
                        stock_actual, stock_minimo_seguridad, costo_unitario_promedio_usd,
                        silo_deposito_id, estado_stock, descripcion,
                        estado_fisico, presentacion, logo_url, activo
                    ) VALUES (
                        @id, @granja, @cat, @sku, @nom, @um,
                        0, @minStock, @costo,
                        @silo, 'optimo', @desc,
                        @estFis, @pres, @logo, TRUE
                    );", conn, tx);
                cmdNewIns.Parameters.AddWithValue("id", insumoId);
                cmdNewIns.Parameters.AddWithValue("granja", granjaId);
                cmdNewIns.Parameters.AddWithValue("cat", catId);
                cmdNewIns.Parameters.AddWithValue("sku", sku);
                cmdNewIns.Parameters.AddWithValue("nom", insumoNombre);
                cmdNewIns.Parameters.AddWithValue("um", insumoUnidad);
                cmdNewIns.Parameters.AddWithValue("minStock", tipo == "alimento" ? 100m : 10m);
                cmdNewIns.Parameters.AddWithValue("costo", unitPUsd);
                cmdNewIns.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloDestinoId ?? DBNull.Value });
                cmdNewIns.Parameters.AddWithValue("desc", string.IsNullOrWhiteSpace(input.Observaciones) ? $"Creado en compra {numOrden}" : input.Observaciones.Trim());
                cmdNewIns.Parameters.AddWithValue("estFis", NormalizarEstadoFisico(input.EstadoFisico, insumoUnidad));
                cmdNewIns.Parameters.AddWithValue("pres", (input.Presentacion ?? "").Trim());
                cmdNewIns.Parameters.AddWithValue("logo", (object?)SanitizarLogoInsumoUrl(input.LogoUrl) ?? DBNull.Value);
                await cmdNewIns.ExecuteNonQueryAsync();
            }

            bool esAlimentoCompra = tipo == "alimento" || catCodigo is "ALIM" or "MP" or "PRE";
            if (esAlimentoCompra && !siloDestinoId.HasValue)
            {
                var silosActivos = new List<Guid>();
                await using (var cmdSL = new NpgsqlCommand("SELECT id FROM silos_depositos ORDER BY codigo;", conn, tx))
                await using (var rSL = await cmdSL.ExecuteReaderAsync())
                {
                    while (await rSL.ReadAsync()) silosActivos.Add(rSL.GetGuid(0));
                }
                if (silosActivos.Count == 1)
                {
                    siloDestinoId = silosActivos[0];
                }
                else if (silosActivos.Count > 1)
                {
                    await tx.RollbackAsync();
                    return (false, "Hay más de 1 silo disponible. Selecciona el silo destino al cual cargar este alimento.", null);
                }
            }

            string bodegaNom = string.IsNullOrWhiteSpace(input.BodegaDestino) ? (tipo == "alimento" ? "Bodega / Silo" : "Farmacia / Bodega Central") : input.BodegaDestino.Trim();
            if (siloDestinoId.HasValue)
            {
                await using var cmdSN = new NpgsqlCommand("SELECT nombre FROM silos_depositos WHERE id = @sid LIMIT 1;", conn, tx);
                cmdSN.Parameters.AddWithValue("sid", siloDestinoId.Value);
                var rSn = await cmdSN.ExecuteScalarAsync();
                if (rSn is string sNom && !string.IsNullOrWhiteSpace(sNom)) bodegaNom = sNom;
            }

            // 1. Insertar entrada en Kardex (trigger suma stock_actual y nivel del silo si aplica)
            await using (var cmdKardex = new NpgsqlCommand(@"
                INSERT INTO movimientos_kardex (
                    granja_id, insumo_id, silo_id, tipo_movimiento, fecha_hora, cantidad,
                    costo_unitario_usd, documento_referencia, proveedor, responsable_id, observaciones
                ) VALUES (
                    @granja, @insumo, @silo, 'entrada_compra', @fecha, @cant,
                    @costo, @doc, @prov, @uid, @obs
                );", conn, tx))
            {
                cmdKardex.Parameters.AddWithValue("granja", granjaId);
                cmdKardex.Parameters.AddWithValue("insumo", insumoId);
                cmdKardex.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloDestinoId ?? DBNull.Value });
                cmdKardex.Parameters.AddWithValue("fecha", input.FechaCompra ?? DateTime.Now);
                cmdKardex.Parameters.AddWithValue("cant", input.Cantidad);
                cmdKardex.Parameters.AddWithValue("costo", unitPUsd);
                cmdKardex.Parameters.AddWithValue("doc", string.IsNullOrWhiteSpace(input.NumeroFactura) ? numOrden : $"OC {numOrden} · Fact {input.NumeroFactura.Trim()}");
                cmdKardex.Parameters.AddWithValue("prov", provNombre);
                cmdKardex.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmdKardex.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? DBNull.Value : input.Observaciones.Trim());
                await cmdKardex.ExecuteNonQueryAsync();
            }

            decimal cantidadKgSilo = 0m;
            if (siloDestinoId.HasValue)
            {
                cantidadKgSilo = ConvertirAKgParaSilo(input.Cantidad, insumoUnidad);
                var deltaKg = Math.Round(cantidadKgSilo - input.Cantidad, 2);
                if (deltaKg != 0m)
                {
                    await using var cmdAdjS = new NpgsqlCommand(@"
                        UPDATE silos_depositos
                        SET nivel_actual_kg = GREATEST(0, nivel_actual_kg + @delta),
                            ultima_sincronizacion = NOW()
                        WHERE id = @sid;", conn, tx);
                    cmdAdjS.Parameters.AddWithValue("delta", deltaKg);
                    cmdAdjS.Parameters.AddWithValue("sid", siloDestinoId.Value);
                    await cmdAdjS.ExecuteNonQueryAsync();
                }
            }

            // 2. Actualizar costo unitario promedio y estado del insumo
            await using (var cmdUpdIns = new NpgsqlCommand(@"
                UPDATE insumos_catalogo
                SET costo_unitario_promedio_usd = CASE
                        WHEN costo_unitario_promedio_usd <= 0 THEN @costo
                        WHEN stock_actual > 0 THEN ROUND((((GREATEST(0, stock_actual - @cant) * costo_unitario_promedio_usd) + (@cant * @costo)) / stock_actual), 4)
                        ELSE @costo
                    END,
                    estado_stock = CASE WHEN stock_actual <= stock_minimo_seguridad THEN 'reabastecer_urgente' ELSE 'optimo' END,
                    silo_deposito_id = COALESCE(@silo, silo_deposito_id),
                    updated_at = NOW()
                WHERE id = @id;", conn, tx))
            {
                cmdUpdIns.Parameters.AddWithValue("costo", unitPUsd);
                cmdUpdIns.Parameters.AddWithValue("cant", input.Cantidad);
                cmdUpdIns.Parameters.Add(new NpgsqlParameter("silo", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)siloDestinoId ?? DBNull.Value });
                cmdUpdIns.Parameters.AddWithValue("id", insumoId);
                await cmdUpdIns.ExecuteNonQueryAsync();
            }

            // 3. Registrar egreso contable si corresponde
            Guid? gastoId = null;
            if (input.RegistrarGastoFinanzas && totalUsd > 0)
            {
                var ccCod = catCodigo is "ALIM" or "MP" or "PRE" ? "CC-ALIM" : (catCodigo is "MED" or "BIO" or "KIT" ? "CC-SAN" : "CC-MANT");
                Guid? ccId = null;
                await using (var cmdCc = new NpgsqlCommand("SELECT id FROM centros_costo WHERE granja_id = @g ORDER BY (codigo = @cod) DESC, codigo LIMIT 1;", conn, tx))
                {
                    cmdCc.Parameters.AddWithValue("g", granjaId);
                    cmdCc.Parameters.AddWithValue("cod", ccCod);
                    var rCc = await cmdCc.ExecuteScalarAsync();
                    if (rCc is Guid gCc) ccId = gCc;
                }
                if (ccId.HasValue)
                {
                    gastoId = Guid.NewGuid();
                    await using var cmdGasto = new NpgsqlCommand(@"
                        INSERT INTO gastos_operativos_transacciones (
                            id, granja_id, lote_id, centro_costo_id, tipo_movimiento, fecha_contable,
                            monto_usd, monto_total_usd, concepto_detalle, concepto,
                            proveedor_factura, proveedor_beneficiario, numero_factura_soporte,
                            naturaleza_gasto, categoria_contable, es_planificado, registrado_por_id
                        ) VALUES (
                            @id, @granja, NULL, @cc, 'egreso_operativo', @fecha,
                            @monto, @monto, @detalle, @concepto,
                            @prov, @prov, @fact,
                            'variable', @catCont, TRUE, @uid
                        );", conn, tx);
                    cmdGasto.Parameters.AddWithValue("id", gastoId.Value);
                    cmdGasto.Parameters.AddWithValue("granja", granjaId);
                    cmdGasto.Parameters.AddWithValue("cc", ccId.Value);
                    cmdGasto.Parameters.AddWithValue("fecha", (input.FechaCompra ?? DateTime.Today).Date);
                    cmdGasto.Parameters.AddWithValue("monto", totalUsd);
                    cmdGasto.Parameters.AddWithValue("detalle", $"Compra {numOrden}: {insumoNombre} ({input.Cantidad:0.##} {insumoUnidad})");
                    cmdGasto.Parameters.AddWithValue("concepto", $"Compra {insumoNombre} ({input.Cantidad:0.##} {insumoUnidad})");
                    cmdGasto.Parameters.AddWithValue("prov", provNombre);
                    cmdGasto.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(input.NumeroFactura) ? numOrden : input.NumeroFactura.Trim());
                    cmdGasto.Parameters.AddWithValue("catCont", tipo == "alimento" ? "Alimentación" : "Insumos / Farmacia");
                    cmdGasto.Parameters.AddWithValue("uid", CurrentUserIdDb);
                    await cmdGasto.ExecuteNonQueryAsync();
                }
            }

            // 4. Registrar orden + detalle en Compras
            var ordenId = Guid.NewGuid();
            await using (var cmdOrd = new NpgsqlCommand(@"
                INSERT INTO ordenes_compra (
                    id, granja_id, numero_orden, proveedor_id, fecha_emision, moneda, tasa_cambio, estado,
                    subtotal_usd, descuento_usd, total_usd, subtotal_nio, descuento_nio, total_nio,
                    solicitado_por_id, recibido_por, fecha_recepcion, lote_fabricante, fecha_vencimiento,
                    bodega_destino, observaciones, tipo_compra, numero_factura, gasto_transaccion_id
                ) VALUES (
                    @id, @granja, @num, @prov, @fecha, @moneda, @tc, 'recibida_kardex',
                    @totUsd, 0, @totUsd, @totNio, 0, @totNio,
                    @uid, @recib, NOW(), @loteFab, @venc,
                    @bodega, @obs, @tipo, @fact, @gastoId
                );", conn, tx))
            {
                cmdOrd.Parameters.AddWithValue("id", ordenId);
                cmdOrd.Parameters.AddWithValue("granja", granjaId);
                cmdOrd.Parameters.AddWithValue("num", numOrden);
                cmdOrd.Parameters.AddWithValue("prov", provId);
                cmdOrd.Parameters.AddWithValue("fecha", (input.FechaCompra ?? DateTime.Today).Date);
                cmdOrd.Parameters.AddWithValue("moneda", moneda);
                cmdOrd.Parameters.AddWithValue("tc", tasaCambio);
                cmdOrd.Parameters.AddWithValue("totUsd", totalUsd);
                cmdOrd.Parameters.AddWithValue("totNio", totalNio);
                cmdOrd.Parameters.AddWithValue("uid", CurrentUserIdDb);
                cmdOrd.Parameters.AddWithValue("recib", recibidoPor);
                cmdOrd.Parameters.AddWithValue("loteFab", string.IsNullOrWhiteSpace(input.LoteFabricante) ? DBNull.Value : input.LoteFabricante.Trim());
                cmdOrd.Parameters.AddWithValue("venc", input.FechaVencimiento.HasValue ? (object)input.FechaVencimiento.Value : DBNull.Value);
                cmdOrd.Parameters.AddWithValue("bodega", bodegaNom);
                cmdOrd.Parameters.AddWithValue("obs", string.IsNullOrWhiteSpace(input.Observaciones) ? DBNull.Value : input.Observaciones.Trim());
                cmdOrd.Parameters.AddWithValue("tipo", tipo);
                cmdOrd.Parameters.AddWithValue("fact", string.IsNullOrWhiteSpace(input.NumeroFactura) ? numOrden : input.NumeroFactura.Trim());
                cmdOrd.Parameters.Add(new NpgsqlParameter("gastoId", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)gastoId ?? DBNull.Value });
                await cmdOrd.ExecuteNonQueryAsync();
            }

            await using (var cmdDet = new NpgsqlCommand(@"
                INSERT INTO ordenes_compra_detalles (
                    orden_compra_id, insumo_id, descripcion, cantidad, unidad_medida,
                    precio_unitario_usd, precio_unitario_nio, subtotal_linea_usd, total_linea_usd, total_linea_nio
                ) VALUES (
                    @ordId, @insId, @desc, @cant, @um,
                    @uUsd, @uNio, @totUsd, @totUsd, @totNio
                );", conn, tx))
            {
                cmdDet.Parameters.AddWithValue("ordId", ordenId);
                cmdDet.Parameters.AddWithValue("insId", insumoId);
                cmdDet.Parameters.AddWithValue("desc", insumoNombre);
                cmdDet.Parameters.AddWithValue("cant", input.Cantidad);
                cmdDet.Parameters.AddWithValue("um", insumoUnidad);
                cmdDet.Parameters.AddWithValue("uUsd", Math.Round(unitPUsd, 2));
                cmdDet.Parameters.AddWithValue("uNio", unitPNio);
                cmdDet.Parameters.AddWithValue("totUsd", totalUsd);
                cmdDet.Parameters.AddWithValue("totNio", totalNio);
                await cmdDet.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            InvalidarCachesOperativos();
            var siloTxt = siloDestinoId.HasValue && cantidadKgSilo > 0
                ? $" y +{cantidadKgSilo:0.##} kg cargados al silo '{bodegaNom}'"
                : "";
            return (true, $"Compra {numOrden} registrada: +{input.Cantidad:0.##} {insumoUnidad} de '{insumoNombre}' ingresados al Kardex{siloTxt}" + (gastoId.HasValue ? " y asentados en Finanzas." : "."), ordenId);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            _logger.LogError(ex, "Error en RegistrarCompraDirectaAsync ({Tipo})", tipo);
            return (false, "No se pudo registrar la compra en PostgreSQL.", null);
        }
    }

    // =========================================================================
    // GALPONES Y JAULAS (6 JAULAS POR GALPÓN, 5x3m = 15m², 15-20 LECHONES / 5-6 ADULTOS)
    // =========================================================================
    public async Task<List<GalponTecnicoItem>> GetGalponesConJaulasAsync()
    {
        await EnsureBaseEntitiesAsync();
        var lista = new List<GalponTecnicoItem>();
        await using var conn = CreateConnection();
        await conn.OpenAsync();

        // 1. Obtener Galpones
        string sqlGalp = @"
            SELECT id, codigo, nombre, COALESCE(capacidad_cabezas, 100),
                   COALESCE(tipo_sistema, 'ventilacion_natural'),
                   COALESCE(temperatura_ambiente_celsius, 22.0),
                   COALESCE(humedad_relativa_pct, 60.0)
            FROM galpones_naves
            WHERE activo = true
            ORDER BY codigo;";
        await using (var cmdG = new NpgsqlCommand(sqlGalp, conn))
        await using (var rG = await cmdG.ExecuteReaderAsync())
        {
            while (await rG.ReadAsync())
            {
                lista.Add(new GalponTecnicoItem
                {
                    Id = rG.GetGuid(0),
                    Codigo = rG.GetString(1),
                    Nombre = rG.GetString(2),
                    CapacidadMaxima = rG.GetInt32(3),
                    TipoSistema = rG.GetString(4),
                    Temperatura = rG.GetDecimal(5),
                    Humedad = rG.GetDecimal(6)
                });
            }
        }

        // 2. Obtener Jaulas de cada Galpón
        string sqlJ = @"
            SELECT 
                j.id, j.galpon_id, j.codigo, j.nombre, j.etapa_zootecnica,
                COALESCE(j.largo_fondo_metros, 5.0),
                COALESCE(j.ancho_metros, 3.0),
                COALESCE(j.area_m2, 15.0),
                COALESCE(j.capacidad_lechones, 20),
                COALESCE(j.capacidad_adultos, 6),
                COALESCE(j.numero_jaula, 1),
                j.capacidad_maxima,
                COALESCE(sub.total_alojados, 0) as ocupacion_real,
                j.tipo_instalacion
            FROM jaulas_corrales j
            LEFT JOIN (
                SELECT jaula_corral_id, COUNT(*) as total_alojados
                FROM cerdos_individuales
                WHERE activo = true AND jaula_corral_id IS NOT NULL
                GROUP BY jaula_corral_id
            ) sub ON sub.jaula_corral_id = j.id
            WHERE j.activo = true
            ORDER BY j.numero_jaula, j.codigo;";

        await using (var cmdJ = new NpgsqlCommand(sqlJ, conn))
        await using (var rJ = await cmdJ.ExecuteReaderAsync())
        {
            while (await rJ.ReadAsync())
            {
                var galpId = rJ.IsDBNull(1) ? (Guid?)null : rJ.GetGuid(1);
                var g = lista.FirstOrDefault(gal => gal.Id == galpId);
                if (g != null)
                {
                    int capMax = rJ.GetInt32(11);
                    int ocup = Convert.ToInt32(rJ.GetInt64(12));
                    int cupo = Math.Max(0, capMax - ocup);
                    decimal pct = capMax > 0 ? Math.Round(((decimal)ocup / capMax) * 100m, 1) : 0m;

                    g.Jaulas.Add(new JaulaTecnicaItem
                    {
                        Id = rJ.GetGuid(0),
                        Codigo = rJ.GetString(2),
                        Nombre = rJ.GetString(3),
                        EtapaZootecnica = rJ.GetString(4),
                        LargoFondoMetros = rJ.GetDecimal(5),
                        AnchoMetros = rJ.GetDecimal(6),
                        AreaM2 = rJ.GetDecimal(7),
                        CapacidadLechones = rJ.GetInt32(8),
                        CapacidadAdultos = rJ.GetInt32(9),
                        NumeroJaula = rJ.GetInt32(10),
                        CapacidadMaxima = capMax,
                        OcupacionActual = ocup,
                        CupoDisponible = cupo,
                        PorcentajeOcupacion = pct,
                        TipoInstalacion = rJ.IsDBNull(13) ? "Jaula técnica 5x3m" : rJ.GetString(13)
                    });
                }
            }
        }

        return lista;
    }
}
// =========================================================================
// MODELOS DE VISTA FUERTEMENTE TIPADOS VINCULADOS A POSTGRESQL
// =========================================================================
public class SiloDetalleItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal CapacidadMaximaKg { get; set; }
    public decimal NivelActualKg { get; set; }
    public decimal PorcentajeOcupacion => CapacidadMaximaKg > 0 ? Math.Round((NivelActualKg / CapacidadMaximaKg) * 100m, 1) : 0;
    public string InsumoPrincipal { get; set; } = "";
}

public class DashboardBiViewModel
{
    // Métricas compartidas / Admin
    public decimal CostoKgProducido { get; set; } = 0.00m;
    public decimal VariacionCostoTarget { get; set; } = 0.00m;
    public int GmdPromedio { get; set; } = 0;
    public int LotesActivosCount { get; set; } = 0;
    public decimal TasaFertilidad { get; set; } = 0.0m;
    public int ServiciosMes { get; set; } = 0;
    public int ConfirmadasEco { get; set; } = 0;
    public decimal PromedioNacidosVivos { get; set; } = 0.0m;
    public decimal ToneladasSilo { get; set; } = 0.00m;
    public int PorcentajeCapacidadSilos { get; set; } = 0;
    public List<LoteItemBi> Lotes { get; set; } = new();
    public List<AlertaBiItem> Alertas { get; set; } = new();

    // Métricas específicas de rol (Veterinario y Operario)
    public int TareasPendientesHoy { get; set; } = 0;
    public int TareasCompletadasHoy { get; set; } = 0;
    public decimal AlimentoSuministradoHoyKg { get; set; } = 0.00m;
    public int JaulasOcupadas { get; set; } = 0;
    public int JaulasTotales { get; set; } = 0;
    public int TratamientosAplicadosMes { get; set; } = 0;
    public decimal DosisMedicamentosMlMes { get; set; } = 0.00m;
    public int AnimalesBajoTratamiento { get; set; } = 0;
    public List<SiloDetalleItem> Silos { get; set; } = new();
    public List<TareaActividadItem> TareasHoy { get; set; } = new();
    public List<PartoInminenteItem> RadarPartos { get; set; } = new();

    // Métricas y Gráficos de Barras Financieros (Solo Admin)
    public decimal TotalIngresosVentasUsd { get; set; } = 0.00m;
    public decimal TotalGastosOperativosUsd { get; set; } = 0.00m;
    public decimal UtilidadNetaUsd => TotalIngresosVentasUsd - TotalGastosOperativosUsd;
    public decimal MargenOperativoPct => TotalIngresosVentasUsd > 0 ? Math.Round((UtilidadNetaUsd / TotalIngresosVentasUsd) * 100m, 1) : 0m;
    public List<BarraCentroCostoItem> BarrasCentroCosto { get; set; } = new();
    public List<BarraMesFlujoItem> BarrasMensuales { get; set; } = new();
}

public class LoteItemBi
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Etapa { get; set; } = "";
    public int Cabezas { get; set; }
    public decimal PesoPromedioKg { get; set; }
    public decimal Gmd { get; set; }
    public string Galpon { get; set; } = "";
    public decimal Fcr { get; set; }
}

public class AlertaBiItem
{
    public string Tipo { get; set; } = "";
    public string Severidad { get; set; } = "";
    public string Descripcion { get; set; } = "";
    public string ValorDetectado { get; set; } = "";
    public DateTime Fecha { get; set; }
}

public class PresupuestosViewModel
{
    public decimal TotalEstimado { get; set; }
    public decimal TotalEjecutado { get; set; }
    public decimal DesviacionNetaGlobal { get; set; }
    public List<PresupuestoRubroItem> Presupuestos { get; set; } = new();
    public List<LoteSelectorItem> ListaLotes { get; set; } = new();
    public List<CentroCostoSelectorItem> ListaCentrosCosto { get; set; } = new();
    public List<GastoOperativoItem> GastosRecientes { get; set; } = new();
    public List<InsumoDbItem> InsumosAlimentos { get; set; } = new();
    public List<InsumoDbItem> InsumosMedicamentos { get; set; } = new();
    public List<TratamientoAuditoriaItem> TratamientosAuditoria { get; set; } = new();

    // Métricas Financieras y Diagramas de Barras
    public decimal TotalIngresosVentasUsd { get; set; } = 0.00m;
    public decimal TotalGastosOperativosUsd { get; set; } = 0.00m;
    public decimal TotalGastosFijosUsd { get; set; } = 0.00m;
    public decimal TotalGastosVariablesUsd { get; set; } = 0.00m;
    public decimal TotalGastosNoPlanificadosUsd { get; set; } = 0.00m;
    public decimal CompromisoMensualFijosUsd { get; set; } = 0.00m;
    public string PeriodoMesFijos { get; set; } = DateTime.Today.ToString("yyyy-MM");
    public List<GastoFijoPlantillaItem> PlantillasGastosFijos { get; set; } = new();
    public List<GastoFijoCuotaMensualItem> CuotasFijosMes { get; set; } = new();
    public decimal TotalFijosPresupuestadoMesUsd { get; set; } = 0.00m;
    public decimal TotalFijosPagadoMesUsd { get; set; } = 0.00m;
    public decimal TotalFijosPendienteMesUsd { get; set; } = 0.00m;
    public decimal VariacionFijosPagadosMesUsd { get; set; } = 0.00m;
    public decimal ProyeccionDesviacionCierreMesUsd { get; set; } = 0.00m;
    public decimal UtilidadNetaUsd => TotalIngresosVentasUsd - TotalGastosOperativosUsd;
    public decimal MargenOperativoPct => TotalIngresosVentasUsd > 0 ? Math.Round((UtilidadNetaUsd / TotalIngresosVentasUsd) * 100m, 1) : 0m;
    public bool TieneDatosTransaccionales { get; set; } = false;
    public List<BarraCentroCostoItem> BarrasCentroCosto { get; set; } = new();
    public List<BarraMesFlujoItem> BarrasMensuales { get; set; } = new();
}

public class BarraCentroCostoItem
{
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal PresupuestadoUsd { get; set; }
    public decimal EjecutadoUsd { get; set; }
    public decimal DesviacionPct { get; set; }
    public string ColorHex { get; set; } = "#566342";
}

public class BarraMesFlujoItem
{
    public string MesNombre { get; set; } = "";
    public int MesNumero { get; set; }
    public int Anio { get; set; }
    public decimal IngresosUsd { get; set; }
    public decimal GastosUsd { get; set; }
    public decimal UtilidadUsd => IngresosUsd - GastosUsd;
    public decimal MargenPct => IngresosUsd > 0 ? Math.Round((UtilidadUsd / IngresosUsd) * 100m, 1) : 0m;
}

public class TratamientoAuditoriaItem
{
    public Guid Id { get; set; }
    public DateTime FechaHora { get; set; }
    public string CrotalCerda { get; set; } = "";
    public string GalponJaula { get; set; } = "";
    public string Medicamento { get; set; } = "";
    public decimal DosisAplicada { get; set; }
    public string UnidadMedida { get; set; } = "";
    public decimal FrascoInicialMl { get; set; }
    public decimal FrascoRestanteMl { get; set; }
    public string InsumosKitUsados { get; set; } = "";
    public string ViaAdministracion { get; set; } = "";
    public string Diagnostico { get; set; } = "";
    public string VeterinarioResponsable { get; set; } = "";
    public string Matricula { get; set; } = "";
    public decimal CostoTotalUsd { get; set; }
}

public class PresupuestoRubroItem
{
    public Guid Id { get; set; }
    public string Rubro { get; set; } = "";
    public string LoteCodigo { get; set; } = "";
    public decimal MontoEstimado { get; set; }
    public decimal MontoEjecutado { get; set; }
    public decimal PorcentajeDesviacion { get; set; }
    public string EstadoBi { get; set; } = "";
    public string CentroCosto { get; set; } = "";
    public Guid LoteId { get; set; }
    public Guid CentroCostoId { get; set; }
}

public class GastoOperativoItem
{
    public Guid Id { get; set; }
    public Guid? LoteId { get; set; }
    public string LoteCodigo { get; set; } = "";
    public string CentroCosto { get; set; } = "";
    public string Concepto { get; set; } = "";
    public string Proveedor { get; set; } = "";
    public decimal MontoUsd { get; set; }
    public DateTime Fecha { get; set; }
    public string TipoMovimiento { get; set; } = "";
    public string RegistradoPor { get; set; } = "";
    public string NaturalezaGasto { get; set; } = "variable";
    public string CategoriaContable { get; set; } = "Operativo General";
    public bool EsPlanificado { get; set; } = true;
    public string NumeroFactura { get; set; } = "";
    public Guid CentroCostoId { get; set; }
    public bool EsHistorico => Fecha.Date < DateTime.Today;
}

public class LoteSelectorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Etapa { get; set; } = "";
    public int Cabezas { get; set; }
    public decimal PesoPromedioKg { get; set; }
    public decimal PesoPromedioLbs => Math.Round(PesoPromedioKg * 2.20462m, 1);
    public string Galpon { get; set; } = "";
    public DateTime FechaInicio { get; set; }
    public DateTime? FechaCierreEstimada { get; set; }
}

public class CentroCostoSelectorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal PorcentajePesoPresupuestal { get; set; }
}

public class LotesPageViewModel
{
    public decimal ToneladasAlimentoSilo { get; set; }
    public List<GalponItem> Galpones { get; set; } = new();
    public List<LineaGeneticaItem> LineasGeneticas { get; set; } = new();
    public List<LoteCoexistenteItem> LotesCoexistentes { get; set; } = new();
    public List<LoteCoexistenteItem> LotesCerrados { get; set; } = new();
    public List<LoteSelectorItem> LotesDisponibles { get; set; } = new();
    public List<GalponTecnicoItem> GalponesTecnicos { get; set; } = new();
    public ProyeccionLoteFechaTopeResult ProyeccionDefecto { get; set; } = new();
}

public class ProyeccionLoteFechaTopeResult
{
    public Guid? LoteId { get; set; }
    public string CodigoLote { get; set; } = "LOT-ENG-2026-01";
    public string Etapa { get; set; } = "engorde_intensivo";
    public int Cabezas { get; set; } = 150;
    public DateTime FechaInicio { get; set; } = DateTime.Today.AddDays(-30);
    public DateTime FechaTope { get; set; } = DateTime.Today.AddDays(60);
    public int DiasRestantes { get; set; } = 60;

    // Pesos (Libras principales, Kg referencia)
    public decimal PesoActualLbs { get; set; } = 95.0m;
    public decimal PesoActualKg => Math.Round(PesoActualLbs / 2.20462m, 1);
    public decimal GmdLbsDia { get; set; } = 1.80m;
    public decimal PesoGanadoPorCerdoLbs => Math.Round(DiasRestantes * GmdLbsDia, 1);
    public decimal PesoFinalProyectadoLbs => Math.Round(PesoActualLbs + PesoGanadoPorCerdoLbs, 1);
    public decimal PesoFinalProyectadoKg => Math.Round(PesoFinalProyectadoLbs / 2.20462m, 1);
    public decimal PesoTotalLoteLbs => Math.Round(Cabezas * PesoFinalProyectadoLbs, 1);
    public decimal PesoTotalLoteQuintales => Math.Round(PesoTotalLoteLbs / 100.0m, 2);

    // Alimento (Libras y Quintales qq = 100 lbs)
    public decimal ConsumoDiarioCerdoLbs { get; set; } = 5.80m;
    public decimal ConsumoDiarioTomaLbs => Math.Round(ConsumoDiarioCerdoLbs / 2.0m, 2);
    public decimal ConsumoDiarioLoteLbs => Math.Round(Cabezas * ConsumoDiarioCerdoLbs, 1);
    public decimal ConsumoDiarioLoteQuintales => Math.Round(ConsumoDiarioLoteLbs / 100.0m, 2);
    public decimal TotalAlimentoRequeridoLbs => Math.Round(Cabezas * DiasRestantes * ConsumoDiarioCerdoLbs, 1);
    public decimal TotalAlimentoRequeridoQuintales => Math.Round(TotalAlimentoRequeridoLbs / 100.0m, 2);

    // Parámetros económicos bimonetarios (Córdobas C$ / Dólares USD)
    public decimal TipoCambioNioUsd { get; set; } = 36.80m;
    public decimal PrecioAlimentoQuintalNio { get; set; } = 1400.00m; // C$ 1,400.00 / quintal (100 lbs) = C$ 14.00 / lb
    public decimal PrecioVentaLibraPieNio { get; set; } = 45.00m; // C$ 45.00 / lb en pie
    public decimal CostoManoObraPorCerdoNio { get; set; } = 180.00m;
    public decimal CostoSanitarioPorCerdoNio { get; set; } = 120.00m;
    public decimal CostosIndirectosPorCerdoNio { get; set; } = 80.00m;

    // Desglose de Inversión (Costos)
    public decimal InversionAlimentoNio => Math.Round(TotalAlimentoRequeridoQuintales * PrecioAlimentoQuintalNio, 2);
    public decimal InversionAlimentoUsd => TipoCambioNioUsd > 0 ? Math.Round(InversionAlimentoNio / TipoCambioNioUsd, 2) : 0;

    public decimal InversionManoObraNio => Math.Round(Cabezas * CostoManoObraPorCerdoNio, 2);
    public decimal InversionManoObraUsd => TipoCambioNioUsd > 0 ? Math.Round(InversionManoObraNio / TipoCambioNioUsd, 2) : 0;

    public decimal InversionSanitariaNio => Math.Round(Cabezas * CostoSanitarioPorCerdoNio, 2);
    public decimal InversionSanitariaUsd => TipoCambioNioUsd > 0 ? Math.Round(InversionSanitariaNio / TipoCambioNioUsd, 2) : 0;

    public decimal InversionIndirectosNio => Math.Round(Cabezas * CostosIndirectosPorCerdoNio, 2);
    public decimal InversionIndirectosUsd => TipoCambioNioUsd > 0 ? Math.Round(InversionIndirectosNio / TipoCambioNioUsd, 2) : 0;

    public decimal InversionTotalNio => InversionAlimentoNio + InversionManoObraNio + InversionSanitariaNio + InversionIndirectosNio;
    public decimal InversionTotalUsd => TipoCambioNioUsd > 0 ? Math.Round(InversionTotalNio / TipoCambioNioUsd, 2) : 0;

    public decimal CostoPorCerdoNio => Cabezas > 0 ? Math.Round(InversionTotalNio / Cabezas, 2) : 0;
    public decimal CostoPorCerdoUsd => Cabezas > 0 ? Math.Round(InversionTotalUsd / Cabezas, 2) : 0;
    public decimal CostoPorLibraProducidaNio => PesoTotalLoteLbs > 0 ? Math.Round(InversionTotalNio / PesoTotalLoteLbs, 2) : 0;
    public decimal CostoPorLibraProducidaUsd => PesoTotalLoteLbs > 0 ? Math.Round(InversionTotalUsd / PesoTotalLoteLbs, 2) : 0;

    // Ingresos Proyectados (Venta en pie)
    public decimal IngresoBrutoTotalNio => Math.Round(PesoTotalLoteLbs * PrecioVentaLibraPieNio, 2);
    public decimal IngresoBrutoTotalUsd => TipoCambioNioUsd > 0 ? Math.Round(IngresoBrutoTotalNio / TipoCambioNioUsd, 2) : 0;
    public decimal IngresoPorCerdoNio => Cabezas > 0 ? Math.Round(IngresoBrutoTotalNio / Cabezas, 2) : 0;
    public decimal IngresoPorCerdoUsd => Cabezas > 0 ? Math.Round(IngresoBrutoTotalUsd / Cabezas, 2) : 0;

    // Ganancia Neta / Utilidad
    public decimal GananciaNetaTotalNio => IngresoBrutoTotalNio - InversionTotalNio;
    public decimal GananciaNetaTotalUsd => TipoCambioNioUsd > 0 ? Math.Round(GananciaNetaTotalNio / TipoCambioNioUsd, 2) : 0;
    public decimal GananciaNetaPorCerdoNio => Cabezas > 0 ? Math.Round(GananciaNetaTotalNio / Cabezas, 2) : 0;
    public decimal GananciaNetaPorCerdoUsd => Cabezas > 0 ? Math.Round(GananciaNetaTotalUsd / Cabezas, 2) : 0;

    // Ratios Financieros
    public decimal MargenUtilidadPct => IngresoBrutoTotalNio > 0 ? Math.Round((GananciaNetaTotalNio / IngresoBrutoTotalNio) * 100.0m, 1) : 0;
    public decimal RetornoInversionRoiPct => InversionTotalNio > 0 ? Math.Round((GananciaNetaTotalNio / InversionTotalNio) * 100.0m, 1) : 0;

    /// <summary>Anula todos los montos económicos cuando la proyección es consultada por un rol no administrativo.</summary>
    public void LimpiarDatosFinancieros()
    {
        TipoCambioNioUsd = 0m;
        PrecioAlimentoQuintalNio = 0m;
        PrecioVentaLibraPieNio = 0m;
        CostoManoObraPorCerdoNio = 0m;
        CostoSanitarioPorCerdoNio = 0m;
        CostosIndirectosPorCerdoNio = 0m;
    }
}

public class GalponItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public int Capacidad { get; set; }
    public decimal Temperatura { get; set; }
    public decimal Humedad { get; set; }
}

public class LineaGeneticaItem
{
    public Guid Id { get; set; }
    public string Nombre { get; set; } = "";
    public string Casa { get; set; } = "";
}

public class LoteCoexistenteItem
{
    public Guid Id { get; set; }
    public Guid? GalponId { get; set; }
    public Guid? LineaGeneticaId { get; set; }
    public string Codigo { get; set; } = "";
    public string Etapa { get; set; } = "";
    public string FaseActual { get; set; } = "";
    public int Cabezas { get; set; }
    public decimal PesoPromedioKg { get; set; }
    public string Galpon { get; set; } = "";
    public int DiasCiclo { get; set; }
    public DateTime FechaInicio { get; set; }
    public DateTime? FechaCierreEstimada { get; set; }
    public string Procedencia { get; set; } = "";
    public string Estado { get; set; } = "activo";
    public string FinProductivo { get; set; } = "engorde";
}

public class InventarioPageViewModel
{
    public decimal ValorTotalInventario { get; set; }
    public int ItemsCriticosCount { get; set; }
    public decimal ToneladasSilos { get; set; }
    public int PorcentajeOcupacionSilos { get; set; }
    public List<InsumoDbItem> Insumos { get; set; } = new();
    public List<KardexMovimientoItem> Movimientos { get; set; } = new();
    public List<CategoriaSelectorItem> CategoriasDisponibles { get; set; } = new();
    public List<SiloSelectorItem> SilosDisponibles { get; set; } = new();
    public List<LoteEdadAlimentacionItem> LotesActivosEdad { get; set; } = new();
    public List<string> ProveedoresActivos { get; set; } = new();
}

public class CategoriaSelectorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
}

public class SiloSelectorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
}

public class InsumoDbItem
{
    public Guid Id { get; set; }
    public string Sku { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Categoria { get; set; } = "";
    public string CategoriaCodigo { get; set; } = "";
    public Guid CategoriaId { get; set; }
    public string Unidad { get; set; } = "";
    public decimal StockActual { get; set; }
    public decimal StockMinimo { get; set; }
    public decimal CostoUnitario { get; set; }
    public string Ubicacion { get; set; } = "";
    public Guid? SiloId { get; set; }
    public string Estado { get; set; } = "";
    public string Descripcion { get; set; } = "";
    public string CalidadAlimento { get; set; } = "";
    public string EtapaDestino { get; set; } = "";
    public string FinAlimentacion { get; set; } = "";
    public int? DiaInicioVida { get; set; }
    public int? DiaFinVida { get; set; }
    public string Marca { get; set; } = "";
    public string ProveedorNombre { get; set; } = "";
    public string EstadoFisico { get; set; } = "solido";
    public string Presentacion { get; set; } = "";
    public string LogoUrl { get; set; } = "";
    public string EstadoFisicoLabel => EstadoFisico switch
    {
        "liquido" => "Líquido",
        "unidad" => "Unidad / Pieza",
        _ => "Sólido"
    };
    public decimal ValorTotal => Math.Round(StockActual * CostoUnitario, 2);
    public bool EsCritico => StockActual <= StockMinimo || Estado == "reabastecer_urgente";
}

public class KardexMovimientoItem
{
    public string Tipo { get; set; } = "";
    public decimal Cantidad { get; set; }
    public decimal CostoUnitario { get; set; }
    public decimal ValorTotal { get; set; }
    public DateTime Fecha { get; set; }
    public string InsumoNombre { get; set; } = "";
    public string Documento { get; set; } = "";
    public string LoteCodigo { get; set; } = "";
}

public class ReproduccionPageViewModel
{
    public int TotalPlantelActivo { get; set; }
    public int CerdasGestantes { get; set; }
    public int CerdasLactantes { get; set; }
    public int CerdasVacias { get; set; }
    public int CerdasReemplazo { get; set; }
    public List<CerdaDbItem> Cerdas { get; set; } = new();
    public List<PartoInminenteItem> RadarPartos { get; set; } = new();
    public List<VerracoSelectorItem> Verracos { get; set; } = new();
    public List<VerracoSelectorItem> TodosVerracos { get; set; } = new();
    public List<PartoHistoricoItem> HistorialPartos { get; set; } = new();
    public List<LoteSelectorItem> LotesDestino { get; set; } = new();
    public List<LineaGeneticaItem> LineasGeneticas { get; set; } = new();
    public List<GalponItem> Galpones { get; set; } = new();
    public List<HembraCandidataReproduccionItem> HembrasCandidatasPadron { get; set; } = new();
}

public class HembraCandidataReproduccionItem
{
    public Guid Id { get; set; }
    public string Crotal { get; set; } = "";
    public string Rfid { get; set; } = "";
    public string LineaGenetica { get; set; } = "";
    public int EdadDias { get; set; }
    public decimal PesoActualKg { get; set; }
    public string EtapaActual { get; set; } = "";
    public string JaulaCodigo { get; set; } = "";
    public Guid? GalponId { get; set; }
    public string LoteCodigo { get; set; } = "";
    public string FinProductivo { get; set; } = "engorde";
    public DateTime FechaNacimiento { get; set; }
}

public class PartoHistoricoItem
{
    public Guid Id { get; set; }
    public string Caravana { get; set; } = "";
    public string Jaula { get; set; } = "";
    public DateTime FechaHora { get; set; }
    public int TotalNacidos { get; set; }
    public int NacidosVivos { get; set; }
    public int NacidosMuertos { get; set; }
    public int Momias { get; set; }
    public decimal PesoTotalCamadaKg { get; set; }
    public decimal PesoPromedioLechonKg { get; set; }
    public decimal CondicionCorporal { get; set; }
    public bool AsistenciaObstetrica { get; set; }
    public string Observaciones { get; set; } = "";
    public string AtendidoPor { get; set; } = "";
}

public class CerdaDbItem
{
    public Guid Id { get; set; }
    public string Caravana { get; set; } = "";
    public string Rfid { get; set; } = "";
    public int Paridad { get; set; }
    public string Estado { get; set; } = "";
    public string EstatusSanitario { get; set; } = "";
    public decimal Prolificidad { get; set; }
    public string Genetica { get; set; } = "";
    public Guid? LineaGeneticaId { get; set; }
    public Guid? GalponId { get; set; }
    public string GalponNombre { get; set; } = "";
    public string JaulaNumero { get; set; } = "";
    public DateTime? FechaNacimiento { get; set; }
    public DateTime? FechaIngresoHato { get; set; }
    public bool Activa { get; set; } = true;
    public Guid? CerdoIndividualId { get; set; }
    public string OrigenApartado { get; set; } = "registro_directo";
    public DateTime? FechaApartado { get; set; }
    public int? EdadDiasPadron { get; set; }
    public decimal? PesoActualKgPadron { get; set; }
    public string LoteCodigoPadron { get; set; } = "";
}

public class PartoInminenteItem
{
    public Guid CerdaId { get; set; }
    public string Caravana { get; set; } = "";
    public int Paridad { get; set; }
    public string Jaula { get; set; } = "";
    public int DiasGestacion { get; set; }
    public int DiasParaParto { get; set; }
    public decimal PctAvance { get; set; }
    public string AvisoTemporal { get; set; } = "";
    public string Verraco { get; set; } = "";
    public string EstatusSanitario { get; set; } = "";
}

public class VerracoSelectorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public Guid? LineaGeneticaId { get; set; }
    public string GeneticaNombre { get; set; } = "";
    public string TipoReproductor { get; set; } = "Dosis Refrigerada IA";
    public decimal ViabilidadEspermaticaPct { get; set; }
    public decimal ConcentracionBillones { get; set; }
    public string LoteDosis { get; set; } = "";
    public DateTime? FechaExtraccionRecepcion { get; set; }
    public bool Activo { get; set; } = true;
    public Guid? CerdoIndividualId { get; set; }
    public int? EdadDiasPadron { get; set; }
    public decimal? PesoActualKgPadron { get; set; }
    public string LoteCodigoPadron { get; set; } = "";
    public string JaulaCodigoPadron { get; set; } = "";
}

// Modelos DTO para sincronización de campo Outbox desde la App Móvil
public class SyncBatchRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("deviceId")]
    public string DeviceId { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("clientTimestamp")]
    public long ClientTimestamp { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("tratamientos")]
    public List<SyncTratamientoDto> Tratamientos { get; set; } = new();
    
    [System.Text.Json.Serialization.JsonPropertyName("eventosReproductivos")]
    public List<SyncEventoReproductivoDto> EventosReproductivos { get; set; } = new();
    
    [System.Text.Json.Serialization.JsonPropertyName("consumosAlimento")]
    public List<SyncConsumoAlimentoDto> ConsumosAlimento { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("bajasMortalidad")]
    public List<SyncBajaMortalidadDto> BajasMortalidad { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("tareasEstado")]
    public List<SyncTareaEstadoDto> TareasEstado { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("operacionesGasto")]
    public List<SyncOperacionGastoDto> OperacionesGasto { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("cerdos")]
    public List<SyncCerdoDto> Cerdos { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("tareasNuevas")]
    public List<SyncTareaNuevaDto> TareasNuevas { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("ingresosLoteJaula")]
    public List<SyncIngresoLoteJaulaDto> IngresosLoteJaula { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("trasladosJaula")]
    public List<SyncTrasladoJaulaDto> TrasladosJaula { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("pesajes")]
    public List<SyncPesajeDto> Pesajes { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("recargasSilo")]
    public List<SyncRecargaSiloDto> RecargasSilo { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("ventasCampo")]
    public List<SyncVentaCampoDto> VentasCampo { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("rutinasEstado")]
    public List<SyncRutinaEstadoDto> RutinasEstado { get; set; } = new();

    [System.Text.Json.Serialization.JsonPropertyName("asistencias")]
    public List<SyncAsistenciaDto> Asistencias { get; set; } = new();
}

public class SyncRutinaEstadoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("activa")]
    public bool Activa { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("syncId")]
    public string SyncId { get; set; } = "";
}

public class SyncTareaNuevaDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("titulo")]
    public string Titulo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("descripcion")]
    public string Descripcion { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("prioridad")]
    public string Prioridad { get; set; } = "Media";

    [System.Text.Json.Serialization.JsonPropertyName("tipoActividad")]
    public string TipoActividad { get; set; } = "Manejo";

    [System.Text.Json.Serialization.JsonPropertyName("galponEtapa")]
    public string GalponEtapa { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string? LoteCodigo { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("completada")]
    public bool Completada { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fechaProgramada")]
    public long? FechaProgramada { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fechaProgramadaIso")]
    public string? FechaProgramadaIso { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("horaProgramada")]
    public string HoraProgramada { get; set; } = "08:00";

    [System.Text.Json.Serialization.JsonPropertyName("asignadoA")]
    public string AsignadoA { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("asignadoARol")]
    public string? AsignadoARol { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("esRecurrente")]
    public bool EsRecurrente { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("frecuencia")]
    public string? Frecuencia { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("diasSemanaCsv")]
    public string? DiasSemanaCsv { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("intervaloDias")]
    public int IntervaloDias { get; set; } = 1;

    [System.Text.Json.Serialization.JsonPropertyName("diaMes")]
    public int DiaMes { get; set; } = 0;

    [System.Text.Json.Serialization.JsonPropertyName("fechaFinMs")]
    public long? FechaFinMs { get; set; }
}

public class SyncCerdoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("codigoCrotal")]
    public string CodigoCrotal { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("crotal")]
    public string Crotal { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("rfid")]
    public string Rfid { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("sexo")]
    public string Sexo { get; set; } = "Hembra";

    [System.Text.Json.Serialization.JsonPropertyName("raza")]
    public string Raza { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("fechaNacimiento")]
    public long FechaNacimiento { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("pesoKg")]
    public decimal PesoKg { get; set; } = 15m;

    [System.Text.Json.Serialization.JsonPropertyName("jaula")]
    public string Jaula { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("origenIngreso")]
    public string OrigenIngreso { get; set; } = "nacimiento_granja";

    [System.Text.Json.Serialization.JsonPropertyName("proveedorCompra")]
    public string? ProveedorCompra { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("costoCompra")]
    public decimal CostoCompra { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("monedaCosto")]
    public string MonedaCosto { get; set; } = "NIO";

    [System.Text.Json.Serialization.JsonPropertyName("numeroFactura")]
    public string? NumeroFactura { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string? LoteCodigo { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("registrarGastoFinanzas")]
    public bool RegistrarGastoFinanzas { get; set; } = true;

    public string CrotalEfectivo => !string.IsNullOrWhiteSpace(Crotal) ? Crotal : CodigoCrotal;
}

public class SyncBajaMortalidadDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("crotal")]
    public string Crotal { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string LoteCodigo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("galpon")]
    public string Galpon { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("causaMuerte")]
    public string CausaMuerte { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("pesoKg")]
    public decimal PesoKg { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("etapa")]
    public string Etapa { get; set; } = "Maternidad";

    [System.Text.Json.Serialization.JsonPropertyName("necropsia")]
    public bool Necropsia { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("hallazgos")]
    public string Hallazgos { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("registradoPor")]
    public string RegistradoPor { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";

    // Nombres con los que la app móvil envía la baja (BajaMortalidadEntity)
    [System.Text.Json.Serialization.JsonPropertyName("etapaZootecnica")]
    public string? EtapaZootecnica { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("necropsiaRealizada")]
    public bool? NecropsiaRealizada { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("hallazgosNecropsia")]
    public string? HallazgosNecropsia { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("galponLote")]
    public string? GalponLote { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fechaBaja")]
    public long FechaBaja { get; set; }
}

public class SyncTareaEstadoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("estado")]
    public string Estado { get; set; } = "completada";

    [System.Text.Json.Serialization.JsonPropertyName("completada")]
    public bool Completada { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("completadoPor")]
    public string CompletadoPor { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";

    /// <summary>Clave de idempotencia por acción (id del ítem de cola). Si falta se usa Id.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("syncId")]
    public string SyncId { get; set; } = "";
}

public class SyncTratamientoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("crotal")]
    public string Crotal { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("medicamento")]
    public string Medicamento { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("dosis")]
    public decimal Dosis { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("unidad")]
    public string Unidad { get; set; } = "ml";
    
    [System.Text.Json.Serialization.JsonPropertyName("volumenFrascoInicial")]
    public decimal VolumenFrascoInicial { get; set; } = 100m;
    
    [System.Text.Json.Serialization.JsonPropertyName("volumenFrascoRestante")]
    public decimal VolumenFrascoRestante { get; set; } = 95m;
    
    [System.Text.Json.Serialization.JsonPropertyName("insumosUtilizados")]
    public List<string> InsumosUtilizados { get; set; } = new();
    
    [System.Text.Json.Serialization.JsonPropertyName("viaAdministracion")]
    public string ViaAdministracion { get; set; } = "Intramuscular (IM)";
    
    [System.Text.Json.Serialization.JsonPropertyName("diagnostico")]
    public string Diagnostico { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("veterinarioResponsable")]
    public string VeterinarioResponsable { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("matriculaVeterinario")]
    public string MatriculaVeterinario { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("costoTotalEstimadoUsd")]
    public decimal CostoTotalEstimadoUsd { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("galponJaula")]
    public string GalponJaula { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("fechaAplicacion")]
    public long FechaAplicacion { get; set; }
}

public class SyncEventoReproductivoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("crotalCerda")]
    public string CrotalCerda { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("tipoEvento")]
    public string TipoEvento { get; set; } = "PARTO";
    
    [System.Text.Json.Serialization.JsonPropertyName("lechonesVivos")]
    public int LechonesVivos { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("lechonesMuertos")]
    public int LechonesMuertos { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("momificados")]
    public int Momificados { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("lechonesDestetados")]
    public int LechonesDestetados { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("pesoCamadaKg")]
    public decimal PesoCamadaKg { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("tipoAsistencia")]
    public string TipoAsistencia { get; set; } = "Natural";
    
    [System.Text.Json.Serialization.JsonPropertyName("oxitocinaAplicada")]
    public bool OxitocinaAplicada { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("madreEnObservacion")]
    public bool MadreEnObservacion { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("verracoCodigo")]
    public string VerracoCodigo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("tecnicaIa")]
    public string TecnicaIa { get; set; } = "Post-cervical";

    [System.Text.Json.Serialization.JsonPropertyName("turnoIa")]
    public string TurnoIa { get; set; } = "AM";

    [System.Text.Json.Serialization.JsonPropertyName("condicionCorporal")]
    public decimal CondicionCorporal { get; set; } = 3.0m;

    [System.Text.Json.Serialization.JsonPropertyName("fechaEvento")]
    public long FechaEvento { get; set; }
}

public class SyncConsumoAlimentoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("loteCodigo")]
    public string LoteCodigo { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("insumo")]
    public string Insumo { get; set; } = "";
    
    [System.Text.Json.Serialization.JsonPropertyName("cantidad")]
    public decimal Cantidad { get; set; }
    
    [System.Text.Json.Serialization.JsonPropertyName("unidad")]
    public string Unidad { get; set; } = "Kg";
    
    [System.Text.Json.Serialization.JsonPropertyName("operario")]
    public string Operario { get; set; } = "";

    // Nombres con los que la app móvil envía el consumo (ConsumoAlimentoEntity)
    [System.Text.Json.Serialization.JsonPropertyName("cantidadKg")]
    public decimal CantidadKg { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("loteNombre")]
    public string LoteNombre { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("tipoAlimento")]
    public string TipoAlimento { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("fechaRegistro")]
    public long FechaRegistro { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("siloCodigo")]
    public string SiloCodigo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("horarioToma")]
    public string HorarioToma { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("componentesMezcla")]
    public List<SyncConsumoAlimentoComponenteDto>? ComponentesMezcla { get; set; }
}

public class SyncConsumoAlimentoComponenteDto
{
    [System.Text.Json.Serialization.JsonPropertyName("insumo")]
    public string Insumo { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("tipoAlimento")]
    public string TipoAlimento { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("cantidad")]
    public decimal Cantidad { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("cantidadKg")]
    public decimal CantidadKg { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("unidad")]
    public string Unidad { get; set; } = "Kg";

    [System.Text.Json.Serialization.JsonPropertyName("siloCodigo")]
    public string SiloCodigo { get; set; } = "";
}

public class SyncOperacionGastoDto
{
    [System.Text.Json.Serialization.JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("tipoRegistro")]
    public string TipoRegistro { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("concepto")]
    public string Concepto { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("categoria")]
    public string Categoria { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("responsableNombre")]
    public string ResponsableNombre { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("galponLote")]
    public string GalponLote { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("montoCordobas")]
    public decimal MontoCordobas { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("montoDolares")]
    public decimal MontoDolares { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("horasOJornal")]
    public decimal HorasOJornal { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("fechaRegistro")]
    public long FechaRegistro { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("numeroComprobante")]
    public string NumeroComprobante { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("naturalezaGasto")]
    public string NaturalezaGasto { get; set; } = "variable";

    [System.Text.Json.Serialization.JsonPropertyName("categoriaContable")]
    public string CategoriaContable { get; set; } = "";

    [System.Text.Json.Serialization.JsonPropertyName("esPlanificado")]
    public bool EsPlanificado { get; set; } = true;

    [System.Text.Json.Serialization.JsonPropertyName("aplicarGranjaGeneral")]
    public bool AplicarGranjaGeneral { get; set; } = false;

    [System.Text.Json.Serialization.JsonPropertyName("esEdicion")]
    public bool EsEdicion { get; set; } = false;

    [System.Text.Json.Serialization.JsonPropertyName("duracionMinutos")]
    public int DuracionMinutos { get; set; } = 0;

    [System.Text.Json.Serialization.JsonPropertyName("huboDesperdicioAlimento")]
    public bool HuboDesperdicioAlimento { get; set; } = false;

    [System.Text.Json.Serialization.JsonPropertyName("cantidadDesperdicioKg")]
    public decimal CantidadDesperdicioKg { get; set; } = 0m;

    [System.Text.Json.Serialization.JsonPropertyName("compuestosLimpieza")]
    public string? CompuestosLimpieza { get; set; }
}

/// <summary>Registro que el servidor no pudo aplicar (se informa a la app para que lo muestre al usuario).</summary>
public record SyncRechazo(string Id, string Entidad, string Motivo);

public record MovilCerda(string Caravana, string Estado, string Jaula, string Galpon, int Paridad);
public record MovilVerraco(string Codigo, string Nombre);
public record MovilInsumo(string Nombre, string Unidad, decimal Stock);
public record MovilLote(string Codigo, string Galpon, string Etapa, int Animales, string FinProductivo = "engorde", int EdadPromedioDias = 0);
public record MovilTarea(string Id, string Titulo, string Descripcion, string Prioridad, string TipoActividad, string Estado, string FechaProgramada, string HoraProgramada, string Galpon, string Lote, string AsignadoA, bool EsRecurrente = false, string Frecuencia = "unica", string RutinaId = "", string AsignadoARol = "");
public record MovilNotificacion(string Id, string Titulo, string Mensaje, string Tipo, string Severidad, long FechaHora, bool Leida);
public record MovilSilo(string Codigo, string Nombre, decimal CapacidadKg, decimal NivelActualKg, decimal PctOcupacion, string Insumo, int DiasAutonomia);

public record CatalogoGalponMovilDto(string Codigo, string Nombre, string TipoSistema, int Capacidad, decimal TemperaturaC, decimal HumedadPct);
public record CatalogoJaulaMovilDto(string Codigo, string Nombre, string GalponCodigo, string GalponNombre, string EtapaZootecnica, int CapacidadMaxima, int OcupacionActual);
public record CatalogoCerdoMovilDto(string Id, string Crotal, string Rfid, string Sexo, long FechaNacimientoMs, decimal PesoKg, string Etapa, string Jaula, string Galpon, string Raza, string EstatusSanitario, string Observaciones);
public record CatalogoInsumoDetalleDto(string Id, string Sku, string Nombre, string CategoriaCodigo, string UnidadMedida, decimal StockActual, decimal StockMinimo, decimal CostoUnitarioUsd, string SiloCodigo, string CategoriaNombre = "", string Descripcion = "", string CalidadAlimento = "", string EtapaDestino = "", string FinAlimentacion = "", int DiaInicioVida = 0, int DiaFinVida = 0, string Marca = "", string ProveedorNombre = "");
public record CatalogoCategoriaInsumoMovilDto(string Codigo, string Nombre, string Descripcion);
public record MovilRutinaRecurrenteDto(string Id, string Titulo, string Descripcion, string TipoActividad, string Prioridad, string Frecuencia, string DiasSemanaCsv, int IntervaloDias, int DiaMes, string HoraProgramada, string Galpon, string Lote, string AsignadoA, string AsignadoARol, string FechaInicio, string FechaFin, bool Activa);
public record CatalogoLaborMovilDto(string Codigo, string Nombre, string TipoRegistro, string Categoria, string EtapaSugerida, string GalponSugerido, string DuracionSugerida, decimal TarifaReferenciaNio, string CentroCostoCodigo, string RolSugerido, bool RequiereInsumo);
public record CatalogoHorarioMovilDto(string Codigo, string Nombre, string TipoHorario, string HoraInicio, string HoraFin, string CategoriaActividad, string EtapaAplicable, string RolResponsable, string PrioridadDefault, string Descripcion);
public record CatalogoOperarioMovilDto(string Id, string NombreUsuario, string Nombre, string Rol, string Matricula);
public record CatalogoClinicoMovilDto(string Codigo, string TipoCatalogo, string Nombre, string Subcategoria, int DiasRetiroReferencia);

public class PreferenciasUiUsuarioDto
{
    public string RolBase { get; set; } = AppRoles.Operario;
    public List<string> ModulosVisibles { get; set; } = new();
    public List<string> AccionesRapidas { get; set; } = new();
    public List<string> NavInferior { get; set; } = new();
    public string GalponPredeterminado { get; set; } = "";
    public string TurnoPredeterminado { get; set; } = "TUR-MAN";
    public string MonedaPreferida { get; set; } = "NIO";
    public bool ModoCompacto { get; set; } = false;
    public long UpdatedAtMs { get; set; } = 0;
}

public class CatalogosFormularioWebViewModel
{
    public List<CatalogoLaborMovilDto> Labores { get; set; } = new();
    public List<CatalogoLaborMovilDto> GastosConceptos { get; set; } = new();
    public List<CatalogoHorarioMovilDto> Horarios { get; set; } = new();
    public List<CatalogoHorarioMovilDto> PlantillasAgenda { get; set; } = new();
    public List<CatalogoHorarioMovilDto> TurnosJornada { get; set; } = new();
    public List<CatalogoHorarioMovilDto> DosisIaHorarios { get; set; } = new();
    public List<CatalogoClinicoMovilDto> CausasMortalidad { get; set; } = new();
    public List<CatalogoClinicoMovilDto> Diagnosticos { get; set; } = new();
    public List<CatalogoClinicoMovilDto> ViasAdministracion { get; set; } = new();
    public List<CatalogoClinicoMovilDto> TecnicasIa { get; set; } = new();
    public List<string> LineasGeneticas { get; set; } = new();
    public List<CatalogoGalponMovilDto> Galpones { get; set; } = new();
    public List<CatalogoJaulaMovilDto> Jaulas { get; set; } = new();
    public List<CatalogoOperarioMovilDto> Operadores { get; set; } = new();
    public List<CatalogoInsumoDetalleDto> Insumos { get; set; } = new();
    public List<MovilSilo> Silos { get; set; } = new();
    public List<MovilLote> Lotes { get; set; } = new();
    public List<string> Proveedores { get; set; } = new();
}

public record MovilGastoFijoResumenDto(
    string Id,
    string Nombre,
    string Categoria,
    string CentroCosto,
    string Frecuencia,
    int DiaPago,
    decimal MontoOriginal,
    string Moneda,
    decimal MontoUsd,
    decimal PresupuestadoMesUsd,
    decimal PagadoMesUsd,
    int CuotasPagadas,
    int CuotasTotal,
    bool Activo);

public record MovilGastoDiarioDto(
    string Id,
    string Fecha,
    string Concepto,
    string Categoria,
    string Naturaleza,
    string CentroCosto,
    string Lote,
    string Proveedor,
    decimal MontoUsd,
    bool EsPlanificado);

public record MovilVentaResumenDto(
    string Fecha,
    string Comprador,
    string Lote,
    int Cabezas,
    decimal PesoKg,
    decimal TotalUsd,
    string Estado);

public record MovilCentroCostoResumenDto(
    string Codigo,
    string Nombre,
    decimal PresupuestadoUsd,
    decimal EjecutadoUsd);

public class MovilResumenAdminDto
{
    public string PeriodoMesActual { get; set; } = "";
    public decimal TotalIngresosUsd { get; set; }
    public decimal TotalGastosUsd { get; set; }
    public decimal TotalGastosFijosUsd { get; set; }
    public decimal TotalGastosVariablesUsd { get; set; }
    public decimal TotalNoPlanificadosUsd { get; set; }
    public decimal UtilidadNetaUsd { get; set; }
    public decimal MargenPct { get; set; }
    public decimal PresupuestoEstimadoUsd { get; set; }
    public decimal PresupuestoEjecutadoUsd { get; set; }
    public decimal CompromisoMensualFijosUsd { get; set; }
    public decimal ValorInventarioUsd { get; set; }
    public int PartosProximosCount { get; set; }
    public int ComprasPendientesCount { get; set; }
    public List<MovilGastoFijoResumenDto> GastosFijos { get; set; } = new();
    public List<MovilGastoDiarioDto> GastosRecientes { get; set; } = new();
    public List<MovilVentaResumenDto> VentasRecientes { get; set; } = new();
    public List<MovilCentroCostoResumenDto> CentrosCosto { get; set; } = new();
}

public class MovilCatalogo
{
    public long GeneradoEn { get; set; }
    public string NombreGranja { get; set; } = "Granja San José";
    public List<MovilCerda> Cerdas { get; set; } = new();
    public List<MovilVerraco> Verracos { get; set; } = new();
    public List<MovilInsumo> Medicamentos { get; set; } = new();
    public List<MovilInsumo> Alimentos { get; set; } = new();
    public List<MovilLote> Lotes { get; set; } = new();
    public List<MovilSilo> Silos { get; set; } = new();
    public List<MovilTarea> Tareas { get; set; } = new();
    public List<MovilNotificacion> Notificaciones { get; set; } = new();

    // Catálogos maestros completos consultados desde PostgreSQL
    public List<CatalogoGalponMovilDto> Galpones { get; set; } = new();
    public List<CatalogoJaulaMovilDto> Jaulas { get; set; } = new();
    public List<CatalogoCerdoMovilDto> CerdosIndividuales { get; set; } = new();
    public List<CatalogoInsumoDetalleDto> InsumosDetalle { get; set; } = new();
    public List<CatalogoCategoriaInsumoMovilDto> CategoriasInsumo { get; set; } = new();
    public List<MovilRutinaRecurrenteDto> RutinasRecurrentes { get; set; } = new();
    public List<CatalogoLaborMovilDto> Labores { get; set; } = new();
    public List<CatalogoHorarioMovilDto> Horarios { get; set; } = new();
    public List<CatalogoOperarioMovilDto> Operarios { get; set; } = new();
    public List<CatalogoClinicoMovilDto> CatalogosClinicos { get; set; } = new();
    public List<string> LineasGeneticas { get; set; } = new();
    public List<string> Proveedores { get; set; } = new();
    public List<CatalogoProtocoloMovilDto> ProtocolosVacunales { get; set; } = new();
    public PreferenciasUiUsuarioDto PreferenciasUi { get; set; } = new();
    public MovilResumenAdminDto? ResumenAdmin { get; set; }
    public List<AsistenciaPersonalDto> AsistenciasEquipo { get; set; } = new();
}

// =========================================================================
// MODELOS PARA GESTIÓN DE CERDOS INDIVIDUALES, JAULAS Y PLAN ZOOTÉCNICO
// =========================================================================

public class CerdosPageViewModel
{
    public int TotalCerdos { get; set; }
    public int TotalCapacidadJaulas { get; set; }
    public int TotalOcupacionJaulas { get; set; }
    public decimal PctOcupacionGlobal { get; set; }
    public int CerdosLactancia { get; set; }
    public int CerdosPrecebo { get; set; }
    public int CerdosCrecimiento { get; set; }
    public int CerdosEngorde { get; set; }
    public int CerdosGestacion { get; set; }
    public int VacunacionesUrgentesHoy { get; set; }
    public List<CerdoViewModel> Cerdos { get; set; } = new();
    public List<JaulaCorralViewModel> Jaulas { get; set; } = new();
}

public class CerdoViewModel
{
    public Guid Id { get; set; }
    public string Crotal { get; set; } = "";
    public string Rfid { get; set; } = "";
    public string Sexo { get; set; } = "Hembra";
    public DateTime FechaNacimiento { get; set; }
    public int DiasVida { get; set; }
    public decimal PesoActualKg { get; set; }
    public string EtapaActual { get; set; } = "";
    public string SubEtapa { get; set; } = "";
    public Guid? JaulaCorralId { get; set; }
    public string JaulaCodigo { get; set; } = "";
    public string JaulaNombre { get; set; } = "";
    public string GalponNombre { get; set; } = "";
    public string LineaGenetica { get; set; } = "";
    public string EstatusSanitario { get; set; } = "Saludable";
    public string Observaciones { get; set; } = "";
    public string OrigenIngreso { get; set; } = "nacimiento_granja";
    public string ProveedorCompra { get; set; } = "";
    public decimal CostoCompraUsd { get; set; }
    public string LoteCodigo { get; set; } = "";
    public string FinProductivo { get; set; } = "engorde";
    public string LoteFinProductivo { get; set; } = "";
    public Guid? CerdaReproductoraId { get; set; }
    public string MadreCrotal { get; set; } = "";
    public string PadreCodigo { get; set; } = "";
    public string MadreRaza { get; set; } = "";
    public string PadreRaza { get; set; } = "";
    public string NumeroCamada { get; set; } = "";
    public decimal? PesoNacimientoKg { get; set; }
    public DateTime? FechaDestete { get; set; }

    // Nutrición & Tomas Diarias
    public string AlimentoTipo { get; set; } = "";
    public decimal ConsumoDiarioKg { get; set; }
    public int ConsumoDiarioGramos { get; set; }
    public int TomasAlDia { get; set; }
    public int CantidadPorTomaGramos { get; set; }
    public decimal CantidadPorTomaKg { get; set; }
    public string HorariosSugeridos { get; set; } = "";
    public string RecomendacionNutricional { get; set; } = "";

    // Calendario Vacunal
    public string ProximaVacunaNombre { get; set; } = "";
    public DateTime? ProximaVacunaFecha { get; set; }
    public int ProximaVacunaDias { get; set; }
    public string ProximaVacunaEstado { get; set; } = "";
    public string ProximaVacunaBadgeClass { get; set; } = "";
    public List<PlanVacunacionItem> PlanVacunacion { get; set; } = new();
}

public class JaulaCorralViewModel
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string EtapaZootecnica { get; set; } = "";
    public int CapacidadMaxima { get; set; }
    public int OcupacionActual { get; set; }
    public int CupoDisponible { get; set; }
    public decimal PorcentajeOcupacion { get; set; }
    public string TipoInstalacion { get; set; } = "";
    public string GalponNombre { get; set; } = "";
    public string EstadoBadge { get; set; } = "";
    public string EstadoBadgeClass { get; set; } = "";
    public List<string> CerdosAlojados { get; set; } = new();

    // Medidas canónicas y capacidades por jaula (5m fondo x 3m ancho = 15m²)
    public decimal LargoFondoMetros { get; set; } = 5.0m;
    public decimal AnchoMetros { get; set; } = 3.0m;
    public decimal AreaM2 { get; set; } = 15.0m;
    public int CapacidadLechones { get; set; } = 20;
    public int CapacidadAdultos { get; set; } = 6;
    public int NumeroJaula { get; set; } = 1;
    public Guid? GalponId { get; set; }
    public string Observaciones { get; set; } = "";

    public string DimensionesTexto => $"{LargoFondoMetros:0.0}m fondo × {AnchoMetros:0.0}m ancho ({AreaM2:0.0} m²)";
    public string CapacidadesTexto => $"{CapacidadLechones} lechones (recría/precebo) ó {CapacidadAdultos} cerdos adultos";
}

public class PlanVacunacionItem
{
    public int DiaVidaProgramado { get; set; }
    public DateTime FechaEstimada { get; set; }
    public string VacunaBiológico { get; set; } = "";
    public string EnfermedadPrevenida { get; set; } = "";
    public string Dosis { get; set; } = "";
    public string Via { get; set; } = "";
    public string Estado { get; set; } = "";
    public string BadgeClass { get; set; } = "";
    public string Icono { get; set; } = "";
}

public class CalculoZootecnicoResult
{
    public DateTime FechaNacimiento { get; set; }
    public int DiasVida { get; set; }
    public string EtapaClasificada { get; set; } = "";
    public string SubEtapa { get; set; } = "";
    public string JaulaSugeridaTipo { get; set; } = "";
    public string RangoPesoEsperado { get; set; } = "";
    public decimal PesoActualKg { get; set; }

    public string AlimentoTipo { get; set; } = "";
    public decimal ConsumoDiarioKg { get; set; }
    public int ConsumoDiarioGramos { get; set; }
    public int TomasAlDia { get; set; }
    public int CantidadPorTomaGramos { get; set; }
    public decimal CantidadPorTomaKg { get; set; }
    public string HorariosSugeridos { get; set; } = "";
    public string RecomendacionNutricional { get; set; } = "";

    public List<PlanVacunacionItem> PlanVacunacion { get; set; } = new();
}

public class CerdoInputModel
{
    public Guid? Id { get; set; }
    public string Crotal { get; set; } = "";
    public string? Rfid { get; set; }
    public string Sexo { get; set; } = "Hembra";
    public DateTime FechaNacimiento { get; set; } = DateTime.Today;
    public decimal PesoActualKg { get; set; } = 15.0m;
    public Guid? JaulaCorralId { get; set; }
    public string LineaGenetica { get; set; } = "Topigs Norsvin 70";
    public string EstatusSanitario { get; set; } = "Saludable";
    public string? Observaciones { get; set; }
    public string OrigenIngreso { get; set; } = "nacimiento_granja";
    public string? ProveedorCompra { get; set; }
    public decimal CostoCompra { get; set; }
    public string MonedaCosto { get; set; } = "NIO";
    public string? NumeroFacturaCompra { get; set; }
    public bool RegistrarGastoFinanzas { get; set; } = true;
    public Guid? LoteId { get; set; }
    public string? MadreCrotal { get; set; }
    public string? PadreCodigo { get; set; }
    public string? MadreRaza { get; set; }
    public string? PadreRaza { get; set; }
    public string? NumeroCamada { get; set; }
    public decimal? PesoNacimientoKg { get; set; }
    public DateTime? FechaDestete { get; set; }
    public string FinProductivo { get; set; } = "engorde";
    public bool ApartarComoReproductora { get; set; } = false;
}

// =========================================================================
// MODELOS PARA CRONOGRAMA, TAREAS, HORARIOS Y CENTRO DE NOTIFICACIONES
// =========================================================================

public class TareaActividadItem
{
    public Guid Id { get; set; }
    public string Titulo { get; set; } = "";
    public string Descripcion { get; set; } = "";
    public string TipoActividad { get; set; } = "Sanidad"; // Sanidad, Reproduccion, Alimentacion, Manejo, Bioseguridad, Mantenimiento
    public string Prioridad { get; set; } = "media"; // baja, media, alta, urgente
    public string Estado { get; set; } = "pendiente"; // pendiente, en_progreso, completada, cancelada
    public DateTime FechaProgramada { get; set; }
    public string HoraProgramada { get; set; } = "08:00";
    public string GalponNombre { get; set; } = "";
    public string LoteCodigo { get; set; } = "";
    public string CerdaCaravana { get; set; } = "";
    public string AsignadoANombre { get; set; } = "";
    public string AsignadoARol { get; set; } = "";
    public string CompletadoPor { get; set; } = "";
    public DateTime? FechaCompletado { get; set; }
    public string Observaciones { get; set; } = "";
    public Guid? RutinaId { get; set; }
    
    // Helpers para UI
    public bool EsUrgente => Prioridad.Equals("urgente", StringComparison.OrdinalIgnoreCase) || Prioridad.Equals("alta", StringComparison.OrdinalIgnoreCase);
    public bool EstaCompletada => Estado.Equals("completada", StringComparison.OrdinalIgnoreCase);
    public bool EstaVencida => !EstaCompletada && FechaProgramada.Date < DateTime.Today;
    
    public string ColorBadge => TipoActividad switch {
        "Sanidad" => "bg-teal-50 text-teal-800 border-teal-300",
        "Reproduccion" => "bg-purple-50 text-purple-800 border-purple-300",
        "Alimentacion" => "bg-amber-50 text-amber-800 border-amber-300",
        "Bioseguridad" => "bg-blue-50 text-blue-800 border-blue-300",
        "Mantenimiento" => "bg-stone-100 text-stone-800 border-stone-300",
        "Finanzas" => "bg-indigo-50 text-indigo-800 border-indigo-300",
        _ => "bg-emerald-50 text-emerald-800 border-emerald-300"
    };
    
    public string Icono => TipoActividad switch {
        "Sanidad" => "vaccines",
        "Reproduccion" => "child_care",
        "Alimentacion" => "inventory_2",
        "Bioseguridad" => "shield",
        "Mantenimiento" => "build",
        "Finanzas" => "payments",
        _ => "assignment"
    };
}

public class TareaActividadInputModel
{
    public Guid? Id { get; set; }
    public string Titulo { get; set; } = "";
    public string? Descripcion { get; set; }
    public string TipoActividad { get; set; } = "Sanidad";
    public string Prioridad { get; set; } = "media";
    public string Estado { get; set; } = "pendiente";
    public DateTime FechaProgramada { get; set; } = DateTime.Today;
    public string HoraProgramada { get; set; } = "08:00";
    public string? GalponNombre { get; set; }
    public string? LoteCodigo { get; set; }
    public string? CerdaCaravana { get; set; }
    public string? AsignadoANombre { get; set; }
    public string? AsignadoARol { get; set; }
    public string? Observaciones { get; set; }
}

public class BajaMortalidadInputModel
{
    public string Crotal { get; set; } = "";
    public string? LoteCodigo { get; set; }
    public string? GalponNombre { get; set; }
    public string CausaMuerte { get; set; } = "Aplastamiento perinatal";
    public decimal PesoKg { get; set; } = 1.2m;
    public string EtapaZootecnica { get; set; } = "Maternidad";
    public bool NecropsiaRealizada { get; set; } = false;
    public string? HallazgosNecropsia { get; set; }
    public string RegistradoPor { get; set; } = "";
    public string? Observaciones { get; set; }
    public DateTime? FechaBaja { get; set; }
}

public class NotificacionCentroItem
{
    public Guid Id { get; set; }
    public string Titulo { get; set; } = "";
    public string Mensaje { get; set; } = "";
    public string Tipo { get; set; } = "info";
    public string Severidad { get; set; } = "preventiva";
    public DateTime FechaHora { get; set; }
    public bool Leida { get; set; }
    public string? UrlDestino { get; set; }
    
    public string Icono => Tipo switch {
        "sanitaria" or "protocolo_sanitario" => "vaccines",
        "reproduccion" or "parto_inminente" => "child_care",
        "alimento" or "silo_critico" or "sobreconsumo_alimento" => "inventory_2",
        "tarea" => "event_note",
        _ => "warning"
    };
    
    public string BadgeColor => Severidad switch {
        "critica" => "bg-red-100 text-red-800 border-red-300",
        "preventiva" => "bg-amber-100 text-amber-800 border-amber-300",
        _ => "bg-blue-100 text-blue-800 border-blue-300"
    };
}

public class CalendarioPageViewModel
{
    public DateTime FechaSeleccionada { get; set; } = DateTime.Today;
    public int MesSeleccionado { get; set; } = DateTime.Today.Month;
    public int AnioSeleccionado { get; set; } = DateTime.Today.Year;
    public string? FiltroTipo { get; set; }
    public string? FiltroEstado { get; set; }
    public string? FiltroRol { get; set; }
    
    public int TareasHoyTotal { get; set; }
    public int TareasHoyPendientes { get; set; }
    public int TareasHoyCompletadas { get; set; }
    public int TareasUrgentes { get; set; }
    
    public List<TareaActividadItem> TareasHorarioDia { get; set; } = new();
    public List<TareaActividadItem> TareasMes { get; set; } = new();
    public List<RutinaRecurrenteItem> RutinasRecurrentes { get; set; } = new();
    public List<NotificacionCentroItem> Notificaciones { get; set; } = new();
    
    public List<string> GalponesDisponibles { get; set; } = new();
    public List<string> LotesDisponibles { get; set; } = new();
    public List<string> OperadoresDisponibles { get; set; } = new();
}

// =========================================================================
// MODELOS PARA GESTIÓN DE USUARIOS
// =========================================================================
public class UsuariosPageViewModel
{
    public int TotalUsuarios { get; set; }
    public int TotalAdmins { get; set; }
    public int TotalVeterinarios { get; set; }
    public int TotalOperarios { get; set; }
    public int TotalActivos { get; set; }
    public List<UsuarioSistemaItem> Usuarios { get; set; } = new();
}

public class UsuarioSistemaItem
{
    public Guid Id { get; set; }
    public string NombreUsuario { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Email { get; set; } = "";
    public string Rol { get; set; } = "";
    public string? MatriculaProfesional { get; set; }
    public string? Telefono { get; set; }
    public bool Activo { get; set; }
    public bool DebeCambiarPassword { get; set; }
    public DateTime? UltimoLogin { get; set; }
    public DateTime FechaCreacion { get; set; }

    public string RolNombreLegible => Rol switch
    {
        "administrador_financiero" => "Administrador General",
        "director_veterinario" => "Director Veterinario (MVZ)",
        "operario_galpon" => "Operario de Campo",
        _ => Rol
    };

    public string RolBadgeClass => Rol switch
    {
        "administrador_financiero" => "bg-emerald-100 text-emerald-800 border-emerald-300",
        "director_veterinario" => "bg-teal-100 text-teal-800 border-teal-300",
        _ => "bg-amber-100 text-amber-800 border-amber-300"
    };

    public string IconoRol => Rol switch
    {
        "administrador_financiero" => "admin_panel_settings",
        "director_veterinario" => "vaccines",
        _ => "engineering"
    };
}

public class CrearUsuarioInput
{
    public string NombreUsuario { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Rol { get; set; } = "operario_galpon";
    public string Password { get; set; } = "Prueba#2026";
    public string? MatriculaProfesional { get; set; }
    public string? Telefono { get; set; }
    public string? Email { get; set; }
}

// =========================================================================
// MODELOS PARA COMPRAS, PROVEEDORES, CATÁLOGO Y ÓRDENES
// =========================================================================
public class ComprasViewModel
{
    public decimal TotalCompradoUsd { get; set; }
    public decimal TotalCompradoNio { get; set; }
    public int TotalProveedoresActivos { get; set; }
    public int TotalProductosCatalogo { get; set; }
    public int TotalOrdenesPendientes { get; set; }
    public decimal TasaCambioOficial { get; set; } = 36.80m;

    public List<ProveedorItem> Proveedores { get; set; } = new();
    public List<ProductoCatalogoCompraItem> ProductosCatalogo { get; set; } = new();
    public List<OrdenCompraItem> OrdenesCompra { get; set; } = new();
    public List<string> BodegasSilosDestino { get; set; } = new();

    public List<CompraInsumoOptionItem> InsumosDisponibles { get; set; } = new();
    public List<CompraCategoriaOptionItem> CategoriasInsumo { get; set; } = new();
    public List<CompraSiloOptionItem> SilosDisponibles { get; set; } = new();
    public List<CompraJaulaOptionItem> JaulasDisponibles { get; set; } = new();
    public List<CompraLoteOptionItem> LotesActivos { get; set; } = new();
    public List<string> LineasGeneticas { get; set; } = new();
}

public record CompraInsumoOptionItem(Guid Id, string Sku, string Nombre, string CategoriaCodigo, string CategoriaNombre, string UnidadMedida, decimal StockActual, decimal CostoUnitarioUsd, Guid? SiloId);
public record CompraCategoriaOptionItem(Guid Id, string Codigo, string Nombre);
public record CompraSiloOptionItem(Guid Id, string Codigo, string Nombre, decimal NivelActualKg, decimal CapacidadKg);
public record CompraJaulaOptionItem(Guid Id, string Codigo, string Nombre, string Etapa, int Ocupacion, int Capacidad);
public record CompraLoteOptionItem(Guid Id, string Codigo, string Etapa, int Cabezas);

public class ProveedorItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string NombreComercial { get; set; } = "";
    public string RazonSocial { get; set; } = "";
    public string Ruc { get; set; } = "";
    public string ContactoNombre { get; set; } = "";
    public string Telefono { get; set; } = "";
    public string Email { get; set; } = "";
    public string Direccion { get; set; } = "";
    public string CondicionesPago { get; set; } = "Contado";
    public string LogoUrl { get; set; } = "";
    public decimal? Latitud { get; set; }
    public decimal? Longitud { get; set; }
    public string UbicacionMapaUrl { get; set; } = "";
    public bool TieneGeoreferencia => Latitud.HasValue && Longitud.HasValue;
    public string TipoProveedor { get; set; } = "alimento";
    public string ColorHex { get; set; } = "#15803d";
    public string MarcaPrincipal { get; set; } = "";
    public bool Activo { get; set; } = true;
    public int TotalProductosOfrecidos { get; set; }

    public string TipoProveedorLabel => TipoProveedor switch
    {
        "insumos" => "Insumos / Medicinas",
        "herramientas" => "Herramientas",
        "genetica" => "Genética / Cerdos",
        "mixto" => "Mixto / Varios",
        _ => "Alimento"
    };
}

public class ProductoCatalogoCompraItem
{
    public Guid Id { get; set; }
    public Guid ProveedorId { get; set; }
    public string ProveedorNombre { get; set; } = "";
    public string ProveedorLogoUrl { get; set; } = "";
    public decimal? ProveedorLatitud { get; set; }
    public decimal? ProveedorLongitud { get; set; }
    public string ProveedorUbicacionMapaUrl { get; set; } = "";
    public string ProveedorTipo { get; set; } = "alimento";
    public string ProveedorColorHex { get; set; } = "#15803d";
    public string ProveedorMarcaPrincipal { get; set; } = "";
    public string CodigoProducto { get; set; } = "";
    public string NombreProducto { get; set; } = "";
    public string Marca { get; set; } = "";
    public string CalidadAlimento { get; set; } = "";
    public string EtapaDestino { get; set; } = "";
    public int? DiaInicioVida { get; set; }
    public int? DiaFinVida { get; set; }
    public string UnidadMedida { get; set; } = "qq (100 lbs)";
    public string EstadoFisico { get; set; } = "solido";
    public string Presentacion { get; set; } = "";
    public string LogoUrl { get; set; } = "";
    public string EstadoFisicoLabel => EstadoFisico switch
    {
        "liquido" => "Líquido",
        "unidad" => "Unidad / Pieza",
        _ => "Sólido"
    };
    public decimal PrecioUnitarioUsd { get; set; }
    public decimal PrecioUnitarioNio { get; set; }
    public bool AplicaDescuento { get; set; }
    public int UnidadesMinimasDescuento { get; set; } = 10;
    public string TipoDescuento { get; set; } = "porcentaje"; // 'porcentaje' o 'monetario'
    public decimal DescuentoPorcentaje { get; set; }
    public decimal DescuentoMonetarioUsd { get; set; }
    public decimal DescuentoMonetarioNio { get; set; }
    public string NotasPromocion { get; set; } = "";
    public bool Activo { get; set; } = true;
    public Guid? InsumoId { get; set; }

    public string ProveedorTipoLabel => ProveedorTipo switch
    {
        "insumos" => "Insumos / Medicinas",
        "herramientas" => "Herramientas",
        "genetica" => "Genética / Cerdos",
        "mixto" => "Mixto / Varios",
        _ => "Alimento"
    };

    public decimal PrecioEfectivoConDescuentoUsd
    {
        get
        {
            if (!AplicaDescuento) return PrecioUnitarioUsd;
            if (TipoDescuento == "porcentaje")
                return Math.Max(0m, Math.Round(PrecioUnitarioUsd * (1m - DescuentoPorcentaje / 100m), 2));
            return Math.Max(0m, Math.Round(PrecioUnitarioUsd - DescuentoMonetarioUsd, 2));
        }
    }

    public string ReglaDescuentoResumen => AplicaDescuento
        ? (TipoDescuento == "porcentaje"
            ? $"{DescuentoPorcentaje:0.#}% dto. desde {UnidadesMinimasDescuento} {UnidadMedida}"
            : $"Rebaja ${DescuentoMonetarioUsd:N2} USD (C$ {DescuentoMonetarioNio:N2}) desde {UnidadesMinimasDescuento} {UnidadMedida}")
        : "Precio neto (sin descuento por volumen)";
}

public class OrdenCompraItem
{
    public Guid Id { get; set; }
    public string NumeroOrden { get; set; } = "";
    public Guid ProveedorId { get; set; }
    public string ProveedorNombre { get; set; } = "";
    public DateTime FechaEmision { get; set; }
    public DateTime? FechaEntregaEsperada { get; set; }
    public string Moneda { get; set; } = "USD";
    public decimal TasaCambio { get; set; } = 36.80m;
    public string Estado { get; set; } = "emitida"; // 'borrador', 'emitida', 'recibida_kardex', 'cancelada'
    public decimal SubtotalUsd { get; set; }
    public decimal DescuentoUsd { get; set; }
    public decimal TotalUsd { get; set; }
    public decimal SubtotalNio { get; set; }
    public decimal DescuentoNio { get; set; }
    public decimal TotalNio { get; set; }
    public string SolicitadoPor { get; set; } = "";
    public string Observaciones { get; set; } = "";
    public int CantidadItems { get; set; }
    public string? RecibidoPor { get; set; }
    public DateTime? FechaRecepcion { get; set; }
    public string? LoteFabricante { get; set; }
    public DateTime? FechaVencimiento { get; set; }
    public string? BodegaDestino { get; set; }
    public string TipoCompra { get; set; } = "producto";
    public string NumeroFactura { get; set; } = "";
    public Guid? GastoTransaccionId { get; set; }
    public List<OrdenCompraDetalleItem> Detalles { get; set; } = new();

    public string TipoCompraLabel => TipoCompra switch
    {
        "cerdos" => "Cerdos / Ganado",
        "alimento" => "Alimento / Silo",
        _ => "Productos / Fármacos"
    };

    public string TipoCompraBadgeClass => TipoCompra switch
    {
        "cerdos" => "bg-amber-100 text-amber-900 border-amber-300",
        "alimento" => "bg-lime-100 text-lime-900 border-lime-300",
        _ => "bg-teal-100 text-teal-900 border-teal-300"
    };

    public string EstadoBadgeClass => Estado switch
    {
        "recibida_kardex" => "bg-emerald-100 text-emerald-800 border-emerald-300",
        "emitida" => "bg-blue-100 text-blue-800 border-blue-300",
        "borrador" => "bg-amber-100 text-amber-800 border-amber-300",
        _ => "bg-red-100 text-red-800 border-red-300"
    };

    public string EstadoTexto => Estado switch
    {
        "recibida_kardex" => "Recibida en Kardex",
        "emitida" => "Emitida a Proveedor",
        "borrador" => "Borrador",
        _ => "Cancelada"
    };
}

public class OrdenCompraDetalleItem
{
    public Guid Id { get; set; }
    public Guid? CatalogoProductoId { get; set; }
    public string Descripcion { get; set; } = "";
    public decimal Cantidad { get; set; }
    public string UnidadMedida { get; set; } = "";
    public decimal PrecioUnitarioUsd { get; set; }
    public decimal PrecioUnitarioNio { get; set; }
    public bool AplicoDescuento { get; set; }
    public string TipoDescuento { get; set; } = "ninguno";
    public decimal MontoDescuentoUnitarioUsd { get; set; }
    public decimal MontoDescuentoLineaUsd { get; set; }
    public decimal SubtotalLineaUsd { get; set; }
    public decimal TotalLineaUsd { get; set; }
    public decimal MontoDescuentoLineaNio { get; set; }
    public decimal TotalLineaNio { get; set; }
}

public class CrearOrdenCompraInput
{
    public Guid ProveedorId { get; set; }
    public string Moneda { get; set; } = "USD";
    public DateTime? FechaEntregaEsperada { get; set; }
    public string? Observaciones { get; set; }
    public List<CrearOrdenCompraDetalleInput> Lineas { get; set; } = new();
}

public class CrearOrdenCompraDetalleInput
{
    public Guid ProductoCatalogoId { get; set; }
    public decimal Cantidad { get; set; }
}

public class CrearProveedorInput
{
    public Guid? Id { get; set; }
    public string? Codigo { get; set; }
    public string NombreComercial { get; set; } = "";
    public string? RazonSocial { get; set; }
    public string? Ruc { get; set; }
    public string? ContactoNombre { get; set; }
    public string? Telefono { get; set; }
    public string? Email { get; set; }
    public string? Direccion { get; set; }
    public string CondicionesPago { get; set; } = "Contado";
    public string? LogoUrl { get; set; }
    public decimal? Latitud { get; set; }
    public decimal? Longitud { get; set; }
    public string? UbicacionMapaUrl { get; set; }
    public string? TipoProveedor { get; set; }
    public string? ColorHex { get; set; }
    public string? MarcaPrincipal { get; set; }
}

public class GuardarProductoCatalogoInput
{
    public Guid? Id { get; set; }
    public Guid ProveedorId { get; set; }
    public Guid? InsumoId { get; set; }
    public string? CodigoProducto { get; set; }
    public string NombreProducto { get; set; } = "";
    public string? Marca { get; set; }
    public string UnidadMedida { get; set; } = "qq (100 lbs)";
    public string? EstadoFisico { get; set; }
    public string? Presentacion { get; set; }
    public string? LogoUrl { get; set; }
    public bool EliminarLogo { get; set; } = false;
    public bool CrearEnInventario { get; set; } = false;
    public string? CategoriaInventario { get; set; }
    public decimal PrecioUnitarioUsd { get; set; }
    public decimal PrecioUnitarioNio { get; set; }
    public bool AplicaDescuento { get; set; }
    public int UnidadesMinimasDescuento { get; set; } = 10;
    public string TipoDescuento { get; set; } = "porcentaje";
    public decimal DescuentoPorcentaje { get; set; }
    public decimal DescuentoMonetarioUsd { get; set; }
    public decimal DescuentoMonetarioNio { get; set; }
    public string? NotasPromocion { get; set; }
}

public class RegistrarCompraDirectaInput
{
    public string TipoCompra { get; set; } = "producto"; // cerdos | alimento | producto
    public Guid? ProveedorId { get; set; }
    public string? ProveedorNombre { get; set; }
    public string? NumeroFactura { get; set; }
    public string Moneda { get; set; } = "NIO";
    public DateTime? FechaCompra { get; set; }
    public bool RegistrarGastoFinanzas { get; set; } = true;
    public string? Observaciones { get; set; }

    // Alimento / Productos / Fármacos
    public Guid? InsumoId { get; set; }
    public bool CrearNuevoInsumo { get; set; } = false;
    public string? NuevoInsumoNombre { get; set; }
    public string? NuevoInsumoSku { get; set; }
    public string? NuevoInsumoCategoriaCodigo { get; set; }
    public string? UnidadMedida { get; set; }
    public string? EstadoFisico { get; set; }
    public string? Presentacion { get; set; }
    public string? LogoUrl { get; set; }
    public decimal Cantidad { get; set; }
    public decimal CostoUnitario { get; set; }
    public Guid? SiloDestinoId { get; set; }
    public string? BodegaDestino { get; set; }
    public string? LoteFabricante { get; set; }
    public DateTime? FechaVencimiento { get; set; }

    // Cerdos
    public int CantidadCerdos { get; set; } = 1;
    public Guid? JaulaCorralId { get; set; }
    public string? LoteExistenteCodigo { get; set; }
    public bool CrearLoteNuevo { get; set; } = false;
    public string? PrefijoCrotal { get; set; }
    public string Sexo { get; set; } = "Mixto";
    public int? CantidadHembras { get; set; }
    public int? CantidadMachos { get; set; }
    public string TipoMacho { get; set; } = "Macho";
    public string? DistribucionEtapasJson { get; set; }
    public DateTime? FechaNacimiento { get; set; }
    public decimal PesoPromedioKg { get; set; } = 15.0m;
    public string? LineaGenetica { get; set; }
    public decimal CostoUnitarioCerdo { get; set; }
}

// =========================================================================
// MODELOS PARA GALPONES Y JAULAS (6 JAULAS, 5x3m = 15m², 15-20 LECHONES / 5-6 ADULTOS)
// =========================================================================
public class GalponTecnicoItem
{
    public Guid Id { get; set; }
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public int CapacidadMaxima { get; set; }
    public string TipoSistema { get; set; } = "ventilacion_natural";
    public decimal Temperatura { get; set; } = 22.0m;
    public decimal Humedad { get; set; } = 60.0m;
    public List<JaulaTecnicaItem> Jaulas { get; set; } = new();
}

public class JaulaTecnicaItem
{
    public Guid Id { get; set; }
    public int NumeroJaula { get; set; } = 1;
    public string Codigo { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string EtapaZootecnica { get; set; } = "";
    public decimal LargoFondoMetros { get; set; } = 5.0m;
    public decimal AnchoMetros { get; set; } = 3.0m;
    public decimal AreaM2 { get; set; } = 15.0m;
    public int CapacidadLechones { get; set; } = 20;
    public int CapacidadAdultos { get; set; } = 6;
    public int CapacidadMaxima { get; set; } = 20;
    public int OcupacionActual { get; set; }
    public int CupoDisponible { get; set; }
    public decimal PorcentajeOcupacion { get; set; }
    public string TipoInstalacion { get; set; } = "";

    public string DimensionesTexto => $"{LargoFondoMetros:0.0}m fondo × {AnchoMetros:0.0}m ancho ({AreaM2:0.0} m²)";
    public string CapacidadesTexto => $"{CapacidadLechones} lechones (recría/precebo) ó {CapacidadAdultos} cerdos adultos";
}

public record SidebarBadgeCounts(int TareasPendientesHoy, int InsumosBajoStock, int PartosProximos);
public record QuickSearchHit(string Tipo, string Titulo, string Subtitulo, string Url, string Icono);
