using Ips.Modbus.Client.Persistence;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class DbUpSchemaMigratorTests
{
    [Fact]
    public void EmbeddedInitialMigrationScriptDefinesRequiredTimescaleSchemaAndFunctions()
    {
        var scripts = DbUpSchemaMigrator.GetEmbeddedScriptNames();
        Assert.NotEmpty(scripts);
        var initial = Assert.Single(scripts, static name => name.EndsWith("001_initial_schema.sql", StringComparison.Ordinal));

        var sql = DbUpSchemaMigrator.ReadEmbeddedScript(initial);

        Assert.Contains("CREATE TABLE IF NOT EXISTS sessions", sql, StringComparison.Ordinal);
        Assert.Contains("manifest_sha256", sql, StringComparison.Ordinal);
        Assert.Contains("manifest_json   JSONB NOT NULL", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (status IN ('running', 'completed', 'failed'))", sql, StringComparison.Ordinal);

        Assert.Contains("CREATE TABLE IF NOT EXISTS session_tags", sql, StringComparison.Ordinal);
        Assert.Contains("REFERENCES sessions(session_id) ON DELETE CASCADE", sql, StringComparison.Ordinal);
        Assert.Contains("PRIMARY KEY (session_id, tag_id)", sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE (session_id, tag_name)", sql, StringComparison.Ordinal);
        Assert.Contains("idx_session_tags_tag_name", sql, StringComparison.Ordinal);

        Assert.Contains("CREATE TABLE IF NOT EXISTS tag_samples", sql, StringComparison.Ordinal);
        Assert.Contains("PRIMARY KEY (session_id, tag_id, time)", sql, StringComparison.Ordinal);
        Assert.Contains("by_range('time', INTERVAL '1 day')", sql, StringComparison.Ordinal);
        Assert.Contains("timescaledb.compress_segmentby = 'session_id, tag_id'", sql, StringComparison.Ordinal);
        Assert.Contains("RAISE NOTICE 'TimescaleDB compression unavailable: %', SQLERRM;", sql, StringComparison.Ordinal);
        Assert.Contains("value_double", sql, StringComparison.Ordinal);
        Assert.Contains("value_int", sql, StringComparison.Ordinal);
        Assert.Contains("value_numeric", sql, StringComparison.Ordinal);
        Assert.Contains("value_bool", sql, StringComparison.Ordinal);

        // Verify tag_samples has no foreign key constraint (per ADR 0001).
        var tagSamplesStart = sql.IndexOf("CREATE TABLE IF NOT EXISTS tag_samples", StringComparison.Ordinal);
        var tagSamplesEnd = sql.IndexOf(");", tagSamplesStart, StringComparison.Ordinal);
        var tagSamplesDef = sql[tagSamplesStart..tagSamplesEnd];
        Assert.DoesNotContain("REFERENCES", tagSamplesDef, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("CREATE TABLE IF NOT EXISTS tag_writes", sql, StringComparison.Ordinal);
        Assert.Contains("write_id        UUID PRIMARY KEY", sql, StringComparison.Ordinal);
        Assert.Contains("FOREIGN KEY (session_id, tag_id) REFERENCES session_tags(session_id, tag_id) ON DELETE CASCADE", sql, StringComparison.Ordinal);

        Assert.Contains("CREATE OR REPLACE VIEW v_tag_samples", sql, StringComparison.Ordinal);
        Assert.Contains("numeric_value", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE OR REPLACE FUNCTION delete_session(p_session_id UUID)", sql, StringComparison.Ordinal);
        Assert.Contains("RETURNS TABLE(deleted_samples BIGINT, deleted_sessions BIGINT)", sql, StringComparison.Ordinal);
    }
}
