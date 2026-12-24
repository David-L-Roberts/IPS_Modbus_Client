namespace Ips.Modbus.Client.IntegrationTests.Infrastructure;

/// <summary>
/// Canonical Grafana PostgreSQL variable and panel SQL queries copied verbatim from spec §6.6,
/// plus macro expansion helpers for executing them directly via <c>Npgsql</c>.
/// </summary>
public static class GrafanaReferenceQueries
{
    public const string SessionIdVariableSql = """
        SELECT
          session_id::text AS __value,
          session_name || ' (' || to_char(started_at AT TIME ZONE 'UTC', 'YYYY-MM-DD HH24:MI:SS') || 'Z)' AS __text
        FROM sessions
        ORDER BY started_at DESC;
        """;

    public const string TagNameVariableSql = """
        SELECT DISTINCT tag_name
        FROM session_tags
        WHERE ('__all__' = ANY(ARRAY[$session_id]::text[])
           OR session_id::text = ANY(ARRAY[$session_id]::text[]))
        ORDER BY tag_name;
        """;

    public const string SingleSessionTimeSeriesSql = """
        SELECT
          $__timeGroupAlias(time, $__interval),
          tag_name AS metric,
          AVG(numeric_value) AS value
        FROM v_tag_samples
        WHERE $__timeFilter(time)
          AND session_id = '$session_id'::uuid
          AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
          AND quality = 0
        GROUP BY 1, 2
        ORDER BY 1, 2;
        """;

    public const string MultiSessionTimeSeriesSql = """
        SELECT
          $__timeGroupAlias(time, $__interval),
          session_name || ' / ' || tag_name AS metric,
          AVG(numeric_value) AS value
        FROM v_tag_samples
        WHERE $__timeFilter(time)
          AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
          AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
          AND quality = 0
        GROUP BY 1, 2
        ORDER BY 1, 2;
        """;

    public const string LatestExactValuesTableSql = """
        SELECT DISTINCT ON (session_id, tag_id)
          time,
          session_name,
          tag_name,
          CASE
            WHEN data_type = 'HEX16' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 4, '0'))
            WHEN data_type = 'HEX32' AND value_int IS NOT NULL THEN '0x' || UPPER(LPAD(TO_HEX(value_int), 8, '0'))
            ELSE COALESCE(value_int::text, value_numeric::text, value_double::text, value_bool::text)
          END AS exact_value,
          units,
          quality,
          quality_detail
        FROM v_tag_samples
        WHERE $__timeFilter(time)
          AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
          AND ('__all__' = ANY(ARRAY[$tag_name]::text[]) OR tag_name = ANY(ARRAY[$tag_name]::text[]))
        ORDER BY session_id, tag_id, time DESC;
        """;

    public const string BadQualityAnnotationsSql = """
        SELECT
          time,
          tag_name || ': quality=' || quality || COALESCE(' (' || quality_detail || ')', '') AS text,
          session_name AS tags
        FROM v_tag_samples
        WHERE $__timeFilter(time)
          AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR session_id::text = ANY(ARRAY[$session_id]::text[]))
          AND quality <> 0
        ORDER BY time;
        """;

    public const string CommissioningWriteAnnotationsSql = """
        SELECT
          w.time,
          t.tag_name || ' = ' || w.requested_value || ' (FC 0x' || UPPER(LPAD(TO_HEX(w.function_code::int), 2, '0')) || ', ok=' || w.succeeded || ')' AS text,
          s.session_name AS tags
        FROM tag_writes w
        JOIN sessions s ON s.session_id = w.session_id
        JOIN session_tags t ON t.session_id = w.session_id AND t.tag_id = w.tag_id
        WHERE $__timeFilter(w.time)
          AND ('__all__' = ANY(ARRAY[$session_id]::text[]) OR w.session_id::text = ANY(ARRAY[$session_id]::text[]))
        ORDER BY w.time;
        """;

    public static IReadOnlyList<(string Name, string TemplateSql)> AllTemplates { get; } =
    [
        ("Variable: $session_id", SessionIdVariableSql),
        ("Variable: $tag_name", TagNameVariableSql),
        ("1. Single-session Time Series", SingleSessionTimeSeriesSql),
        ("2. Multi-session Time Series", MultiSessionTimeSeriesSql),
        ("3. Table / Latest exact values", LatestExactValuesTableSql),
        ("4. Bad-quality annotations", BadQualityAnnotationsSql),
        ("5. Commissioning write annotations", CommissioningWriteAnnotationsSql),
    ];

    public static string ExpandForNpgsql(string templateSql)
    {
        ArgumentNullException.ThrowIfNull(templateSql);

        return templateSql
            .Replace("$__timeGroupAlias(time, $__interval)", "time_bucket(@__interval, time) AS \"time\"", StringComparison.Ordinal)
            .Replace("$__timeFilter(w.time)", "w.time BETWEEN @__from AND @__to", StringComparison.Ordinal)
            .Replace("$__timeFilter(time)", "time BETWEEN @__from AND @__to", StringComparison.Ordinal)
            .Replace("ARRAY[$session_id]::text[]", "@session_ids::text[]", StringComparison.Ordinal)
            .Replace("'$session_id'::uuid", "@session_id::uuid", StringComparison.Ordinal)
            .Replace("ARRAY[$tag_name]::text[]", "@tag_names::text[]", StringComparison.Ordinal);
    }
}
