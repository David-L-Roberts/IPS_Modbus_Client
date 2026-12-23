using Ips.Modbus.Client.Core.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace Ips.Modbus.Client.Persistence;

/// <summary>
/// <see cref="NpgsqlDataSource"/>-backed repository implementing idempotent Session/Tag registration,
/// <c>UNNEST ... ON CONFLICT DO NOTHING</c> bulk ingestion for <c>tag_samples</c> and
/// <c>tag_writes</c>, completion updates, and atomic <c>delete_session(UUID)</c> (spec §6.3, §6.5).
/// </summary>
public sealed class NpgsqlTagHistoryRepository : ITagHistoryRepository
{
    private const string InsertSessionSql = """
        INSERT INTO sessions (
            session_id,
            session_name,
            started_at,
            ended_at,
            status,
            cli_version,
            host_name,
            manifest_sha256,
            manifest_json
        )
        VALUES (
            @session_id,
            @session_name,
            @started_at,
            @ended_at,
            @status,
            @cli_version,
            @host_name,
            @manifest_sha256,
            @manifest_json
        )
        ON CONFLICT (session_id) DO NOTHING;
        """;

    private const string InsertSessionTagsSql = """
        INSERT INTO session_tags (
            session_id,
            tag_id,
            tag_name,
            base_tag_name,
            target_server_name,
            address,
            data_type,
            endianness,
            scale_multiplier,
            scale_offset,
            units,
            history_mode,
            description
        )
        SELECT * FROM unnest(
            @session_ids,
            @tag_ids,
            @tag_names,
            @base_tag_names,
            @target_server_names,
            @addresses,
            @data_types,
            @endiannesses,
            @scale_multipliers,
            @scale_offsets,
            @units,
            @history_modes,
            @descriptions
        )
        ON CONFLICT (session_id, tag_id) DO NOTHING;
        """;

    private const string UpdateSessionCompletionSql = """
        UPDATE sessions
        SET ended_at = @ended_at,
            status = @status
        WHERE session_id = @session_id;
        """;

    private const string InsertTagSamplesSql = """
        INSERT INTO tag_samples (
            time,
            session_id,
            tag_id,
            quality,
            quality_detail,
            value_double,
            value_int,
            value_numeric,
            value_bool
        )
        SELECT * FROM unnest(
            @times,
            @session_ids,
            @tag_ids,
            @qualities,
            @quality_details,
            @value_doubles,
            @value_ints,
            @value_numerics,
            @value_bools
        )
        ON CONFLICT (session_id, tag_id, time) DO NOTHING;
        """;

    private const string InsertWriteAuditsSql = """
        INSERT INTO tag_writes (
            write_id,
            time,
            session_id,
            tag_id,
            requested_value,
            function_code,
            verified,
            succeeded,
            error_detail
        )
        SELECT * FROM unnest(
            @write_ids,
            @times,
            @session_ids,
            @tag_ids,
            @requested_values,
            @function_codes,
            @verified,
            @succeeded,
            @error_details
        )
        ON CONFLICT (write_id) DO NOTHING;
        """;

    private const string DeleteSessionSql = """
        SELECT deleted_samples, deleted_sessions
        FROM delete_session(@session_id);
        """;

    private readonly NpgsqlDataSource _dataSource;

    public NpgsqlTagHistoryRepository(DatabaseOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _dataSource = new NpgsqlDataSourceBuilder(options.ConnectionString).Build();
    }

    public async Task RegisterSessionAsync(
        SessionRecord session,
        IReadOnlyList<SessionTagRecord> tags,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tags);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var sessionCmd = new NpgsqlCommand(InsertSessionSql, conn, tx))
        {
            sessionCmd.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Uuid) { Value = session.SessionId });
            sessionCmd.Parameters.Add(new NpgsqlParameter("session_name", NpgsqlDbType.Text) { Value = session.SessionName });
            sessionCmd.Parameters.Add(new NpgsqlParameter("started_at", NpgsqlDbType.TimestampTz) { Value = session.StartedAt.ToUniversalTime() });
            sessionCmd.Parameters.Add(new NpgsqlParameter("ended_at", NpgsqlDbType.TimestampTz) { Value = session.EndedAt?.ToUniversalTime() ?? (object)DBNull.Value });
            sessionCmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = session.Status });
            sessionCmd.Parameters.Add(new NpgsqlParameter("cli_version", NpgsqlDbType.Text) { Value = session.CliVersion });
            sessionCmd.Parameters.Add(new NpgsqlParameter("host_name", NpgsqlDbType.Text) { Value = session.HostName });
            sessionCmd.Parameters.Add(new NpgsqlParameter("manifest_sha256", NpgsqlDbType.Text) { Value = session.ManifestSha256 });
            sessionCmd.Parameters.Add(new NpgsqlParameter("manifest_json", NpgsqlDbType.Jsonb) { Value = session.ManifestJson });
            await sessionCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (tags.Count > 0)
        {
            var count = tags.Count;
            var sessionIds = new Guid[count];
            var tagIds = new int[count];
            var tagNames = new string[count];
            var baseTagNames = new string[count];
            var targetServerNames = new string[count];
            var addresses = new string[count];
            var dataTypes = new string[count];
            var endiannesses = new string[count];
            var scaleMultipliers = new decimal[count];
            var scaleOffsets = new decimal[count];
            var units = new string?[count];
            var historyModes = new string[count];
            var descriptions = new string?[count];

            for (var i = 0; i < count; i++)
            {
                var t = tags[i];
                sessionIds[i] = t.SessionId;
                tagIds[i] = t.TagId;
                tagNames[i] = t.TagName;
                baseTagNames[i] = t.BaseTagName;
                targetServerNames[i] = t.TargetServerName;
                addresses[i] = t.Address;
                dataTypes[i] = t.DataType;
                endiannesses[i] = t.Endianness;
                scaleMultipliers[i] = t.ScaleMultiplier;
                scaleOffsets[i] = t.ScaleOffset;
                units[i] = t.Units;
                historyModes[i] = t.HistoryMode;
                descriptions[i] = t.Description;
            }

            await using var tagsCmd = new NpgsqlCommand(InsertSessionTagsSql, conn, tx);
            tagsCmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sessionIds });
            tagsCmd.Parameters.Add(new NpgsqlParameter("tag_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = tagIds });
            tagsCmd.Parameters.Add(new NpgsqlParameter("tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = tagNames });
            tagsCmd.Parameters.Add(new NpgsqlParameter("base_tag_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = baseTagNames });
            tagsCmd.Parameters.Add(new NpgsqlParameter("target_server_names", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = targetServerNames });
            tagsCmd.Parameters.Add(new NpgsqlParameter("addresses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = addresses });
            tagsCmd.Parameters.Add(new NpgsqlParameter("data_types", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = dataTypes });
            tagsCmd.Parameters.Add(new NpgsqlParameter("endiannesses", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = endiannesses });
            tagsCmd.Parameters.Add(new NpgsqlParameter("scale_multipliers", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = scaleMultipliers });
            tagsCmd.Parameters.Add(new NpgsqlParameter("scale_offsets", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = scaleOffsets });
            tagsCmd.Parameters.Add(new NpgsqlParameter("units", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = units });
            tagsCmd.Parameters.Add(new NpgsqlParameter("history_modes", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = historyModes });
            tagsCmd.Parameters.Add(new NpgsqlParameter("descriptions", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = descriptions });
            await tagsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateSessionCompletionAsync(
        Guid sessionId,
        DateTimeOffset endedAt,
        string status,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand(UpdateSessionCompletionSql);
        cmd.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Uuid) { Value = sessionId });
        cmd.Parameters.Add(new NpgsqlParameter("ended_at", NpgsqlDbType.TimestampTz) { Value = endedAt.ToUniversalTime() });
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = status });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> InsertTagSamplesBatchAsync(
        IReadOnlyList<TagSampleRecord> samples,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
        {
            return 0;
        }

        var count = samples.Count;
        var times = new DateTimeOffset[count];
        var sessionIds = new Guid[count];
        var tagIds = new int[count];
        var qualities = new short[count];
        var qualityDetails = new string?[count];
        var valueDoubles = new double?[count];
        var valueInts = new long?[count];
        var valueNumerics = new decimal?[count];
        var valueBools = new bool?[count];

        for (var i = 0; i < count; i++)
        {
            var s = samples[i];
            times[i] = s.Time.ToUniversalTime();
            sessionIds[i] = s.SessionId;
            tagIds[i] = s.TagId;
            qualities[i] = (short)s.Quality;
            qualityDetails[i] = s.QualityDetail;
            valueDoubles[i] = s.ValueDouble;
            valueInts[i] = s.ValueInt;
            valueNumerics[i] = s.ValueNumeric;
            valueBools[i] = s.ValueBool;
        }

        await using var cmd = _dataSource.CreateCommand(InsertTagSamplesSql);
        cmd.Parameters.Add(new NpgsqlParameter("times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = times });
        cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sessionIds });
        cmd.Parameters.Add(new NpgsqlParameter("tag_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = tagIds });
        cmd.Parameters.Add(new NpgsqlParameter("qualities", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = qualities });
        cmd.Parameters.Add(new NpgsqlParameter("quality_details", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = qualityDetails });
        cmd.Parameters.Add(new NpgsqlParameter("value_doubles", NpgsqlDbType.Array | NpgsqlDbType.Double) { Value = valueDoubles });
        cmd.Parameters.Add(new NpgsqlParameter("value_ints", NpgsqlDbType.Array | NpgsqlDbType.Bigint) { Value = valueInts });
        cmd.Parameters.Add(new NpgsqlParameter("value_numerics", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = valueNumerics });
        cmd.Parameters.Add(new NpgsqlParameter("value_bools", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = valueBools });

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> InsertWriteAuditRecordsAsync(
        IReadOnlyList<WriteAuditRecord> writes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(writes);
        if (writes.Count == 0)
        {
            return 0;
        }

        var count = writes.Count;
        var writeIds = new Guid[count];
        var times = new DateTimeOffset[count];
        var sessionIds = new Guid[count];
        var tagIds = new int[count];
        var requestedValues = new string[count];
        var functionCodes = new short[count];
        var verified = new bool?[count];
        var succeeded = new bool[count];
        var errorDetails = new string?[count];

        for (var i = 0; i < count; i++)
        {
            var w = writes[i];
            writeIds[i] = w.WriteId;
            times[i] = w.Time.ToUniversalTime();
            sessionIds[i] = w.SessionId;
            tagIds[i] = w.TagId;
            requestedValues[i] = w.RequestedValue;
            functionCodes[i] = w.FunctionCode;
            verified[i] = w.Verified;
            succeeded[i] = w.Succeeded;
            errorDetails[i] = w.ErrorDetail;
        }

        await using var cmd = _dataSource.CreateCommand(InsertWriteAuditsSql);
        cmd.Parameters.Add(new NpgsqlParameter("write_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = writeIds });
        cmd.Parameters.Add(new NpgsqlParameter("times", NpgsqlDbType.Array | NpgsqlDbType.TimestampTz) { Value = times });
        cmd.Parameters.Add(new NpgsqlParameter("session_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = sessionIds });
        cmd.Parameters.Add(new NpgsqlParameter("tag_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = tagIds });
        cmd.Parameters.Add(new NpgsqlParameter("requested_values", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = requestedValues });
        cmd.Parameters.Add(new NpgsqlParameter("function_codes", NpgsqlDbType.Array | NpgsqlDbType.Smallint) { Value = functionCodes });
        cmd.Parameters.Add(new NpgsqlParameter("verified", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = verified });
        cmd.Parameters.Add(new NpgsqlParameter("succeeded", NpgsqlDbType.Array | NpgsqlDbType.Boolean) { Value = succeeded });
        cmd.Parameters.Add(new NpgsqlParameter("error_details", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = errorDetails });

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DeleteSessionResult> DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand(DeleteSessionSql);
        cmd.Parameters.Add(new NpgsqlParameter("session_id", NpgsqlDbType.Uuid) { Value = sessionId });

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new DeleteSessionResult(reader.GetInt64(0), reader.GetInt64(1));
        }

        return new DeleteSessionResult(0, 0);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
