using System.Globalization;
using System.Text.Json.Serialization;
using Npgsql;

namespace WEB.Services;

public partial class AgroPigDataService
{
    public async Task EnsureAsistenciaTableAsync(NpgsqlConnection conn)
    {
        const string sql = @"
            CREATE TABLE IF NOT EXISTS asistencias_personal (
                id UUID PRIMARY KEY,
                granja_id UUID NULL,
                usuario_id UUID NULL,
                usuario_nombre TEXT NOT NULL,
                usuario_rol TEXT NOT NULL,
                tipo_registro TEXT NOT NULL DEFAULT 'ENTRADA',
                turno TEXT NOT NULL DEFAULT '',
                galpon_area TEXT NOT NULL DEFAULT '',
                fecha_hora TIMESTAMPTZ NOT NULL DEFAULT NOW(),
                latitud DOUBLE PRECISION NULL,
                longitud DOUBLE PRECISION NULL,
                precision_metros DOUBLE PRECISION NULL,
                observaciones TEXT NOT NULL DEFAULT '',
                client_sync_id TEXT UNIQUE,
                created_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            CREATE INDEX IF NOT EXISTS idx_asistencias_fecha ON asistencias_personal (fecha_hora DESC);";
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task RegistrarAsistenciaMovilAsync(
        NpgsqlConnection conn,
        SyncAsistenciaDto dto,
        Guid? usuarioId,
        string usuarioNombre,
        string usuarioRol)
    {
        await EnsureAsistenciaTableAsync(conn);

        var tipoNorm = (dto.TipoRegistro ?? "ENTRADA").Trim().ToUpperInvariant();
        if (tipoNorm != "ENTRADA" && tipoNorm != "SALIDA" && tipoNorm != "REPORTE_CAMPO")
        {
            tipoNorm = tipoNorm.Contains("SALIDA") ? "SALIDA"
                : (tipoNorm.Contains("REPORTE") ? "REPORTE_CAMPO" : "ENTRADA");
        }

        double? lat = dto.Latitud;
        double? lng = dto.Longitud;
        double? prec = dto.PrecisionMetros;

        if (lat.HasValue && (double.IsNaN(lat.Value) || double.IsInfinity(lat.Value) || lat.Value < -90.0 || lat.Value > 90.0))
            lat = null;
        if (lng.HasValue && (double.IsNaN(lng.Value) || double.IsInfinity(lng.Value) || lng.Value < -180.0 || lng.Value > 180.0))
            lng = null;
        if (!lat.HasValue || !lng.HasValue)
        {
            lat = null;
            lng = null;
            prec = null;
        }
        else if (prec.HasValue && (double.IsNaN(prec.Value) || double.IsInfinity(prec.Value) || prec.Value < 0))
        {
            prec = null;
        }

        var fechaHoraUtc = dto.FechaHoraMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(dto.FechaHoraMs).UtcDateTime
            : DateTime.UtcNow;

        var id = Guid.TryParse(dto.Id, out var parsedId) ? parsedId : Guid.NewGuid();
        var clientSyncId = string.IsNullOrWhiteSpace(dto.Id) ? id.ToString() : dto.Id.Trim();

        const string insertSql = @"
            INSERT INTO asistencias_personal (
                id, granja_id, usuario_id, usuario_nombre, usuario_rol,
                tipo_registro, turno, galpon_area, fecha_hora,
                latitud, longitud, precision_metros, observaciones, client_sync_id
            ) VALUES (
                @id, @granja, @uid, @unom, @urol,
                @tipo, @turno, @galpon, @fecha,
                @lat, @lng, @prec, @obs, @syncId
            )
            ON CONFLICT (client_sync_id) DO NOTHING;";

        await using var cmd = new NpgsqlCommand(insertSql, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("granja", DefaultGranjaId);
        cmd.Parameters.AddWithValue("uid", (object?)usuarioId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("unom", string.IsNullOrWhiteSpace(usuarioNombre) ? "Colaborador" : usuarioNombre.Trim());
        cmd.Parameters.AddWithValue("urol", string.IsNullOrWhiteSpace(usuarioRol) ? "Operario" : usuarioRol.Trim());
        cmd.Parameters.AddWithValue("tipo", tipoNorm);
        cmd.Parameters.AddWithValue("turno", (dto.Turno ?? "").Trim());
        cmd.Parameters.AddWithValue("galpon", (dto.GalponArea ?? "").Trim());
        cmd.Parameters.AddWithValue("fecha", DateTime.SpecifyKind(fechaHoraUtc, DateTimeKind.Utc));
        cmd.Parameters.AddWithValue("lat", (object?)lat ?? DBNull.Value);
        cmd.Parameters.AddWithValue("lng", (object?)lng ?? DBNull.Value);
        cmd.Parameters.AddWithValue("prec", (object?)prec ?? DBNull.Value);
        cmd.Parameters.AddWithValue("obs", (dto.Observaciones ?? "").Trim());
        cmd.Parameters.AddWithValue("syncId", clientSyncId);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<List<AsistenciaPersonalDto>> GetAsistenciasRecientesAsync(int limite = 60)
    {
        await EnsureBaseEntitiesAsync();
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        return await GetAsistenciasRecientesAsync(conn, limite);
    }

    public async Task<List<AsistenciaPersonalDto>> GetAsistenciasRecientesAsync(NpgsqlConnection conn, int limite = 60)
    {
        await EnsureAsistenciaTableAsync(conn);
        var list = new List<AsistenciaPersonalDto>();
        int lim = Math.Clamp(limite, 1, 200);

        const string sql = @"
            SELECT id, usuario_nombre, usuario_rol, tipo_registro, turno, galpon_area,
                   fecha_hora, latitud, longitud, precision_metros, observaciones
            FROM asistencias_personal
            ORDER BY fecha_hora DESC
            LIMIT @lim;";

        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("lim", lim);
        await using var r = await cmd.ExecuteReaderAsync();
        var nicaraguaOffset = TimeSpan.FromHours(-6);
        while (await r.ReadAsync())
        {
            var rawDt = r.GetDateTime(6);
            var utcDto = rawDt.Kind == DateTimeKind.Utc
                ? new DateTimeOffset(rawDt, TimeSpan.Zero)
                : new DateTimeOffset(rawDt.ToUniversalTime(), TimeSpan.Zero);
            var localDt = utcDto.ToOffset(nicaraguaOffset);

            list.Add(new AsistenciaPersonalDto
            {
                Id = r.GetGuid(0).ToString(),
                UsuarioNombre = r.IsDBNull(1) ? "" : r.GetString(1),
                UsuarioRol = r.IsDBNull(2) ? "" : r.GetString(2),
                TipoRegistro = r.IsDBNull(3) ? "ENTRADA" : r.GetString(3),
                Turno = r.IsDBNull(4) ? "" : r.GetString(4),
                GalponArea = r.IsDBNull(5) ? "" : r.GetString(5),
                FechaHoraIso = utcDto.ToString("O", CultureInfo.InvariantCulture),
                FechaHoraDisplay = localDt.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
                Latitud = r.IsDBNull(7) ? null : r.GetDouble(7),
                Longitud = r.IsDBNull(8) ? null : r.GetDouble(8),
                PrecisionMetros = r.IsDBNull(9) ? null : r.GetDouble(9),
                Observaciones = r.IsDBNull(10) ? "" : r.GetString(10)
            });
        }
        return list;
    }
}

public class SyncAsistenciaDto
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("tipoRegistro")]
    public string TipoRegistro { get; set; } = "ENTRADA";

    [JsonPropertyName("turno")]
    public string Turno { get; set; } = "";

    [JsonPropertyName("galponArea")]
    public string GalponArea { get; set; } = "";

    [JsonPropertyName("fechaHoraMs")]
    public long FechaHoraMs { get; set; }

    [JsonPropertyName("latitud")]
    public double? Latitud { get; set; }

    [JsonPropertyName("longitud")]
    public double? Longitud { get; set; }

    [JsonPropertyName("precisionMetros")]
    public double? PrecisionMetros { get; set; }

    [JsonPropertyName("observaciones")]
    public string Observaciones { get; set; } = "";
}

public class AsistenciaPersonalDto
{
    public string Id { get; set; } = "";
    public string UsuarioNombre { get; set; } = "";
    public string UsuarioRol { get; set; } = "";
    public string TipoRegistro { get; set; } = "ENTRADA";
    public string Turno { get; set; } = "";
    public string GalponArea { get; set; } = "";
    public string FechaHoraIso { get; set; } = "";
    public string FechaHoraDisplay { get; set; } = "";
    public double? Latitud { get; set; }
    public double? Longitud { get; set; }
    public double? PrecisionMetros { get; set; }
    public string Observaciones { get; set; } = "";
}
