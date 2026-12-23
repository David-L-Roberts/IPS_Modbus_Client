-- sessions (regular table)
CREATE TABLE IF NOT EXISTS sessions (
    session_id      UUID PRIMARY KEY,
    session_name    TEXT NOT NULL,
    started_at      TIMESTAMPTZ NOT NULL,
    ended_at        TIMESTAMPTZ NULL,
    status          TEXT NOT NULL CHECK (status IN ('running', 'completed', 'failed')),
    cli_version     TEXT NOT NULL,
    host_name       TEXT NOT NULL,
    manifest_sha256 TEXT NOT NULL, -- SHA-256 of compact comment-stripped UTF-8 manifest JSON
    manifest_json   JSONB NOT NULL -- comment-stripped strict JSON; sanitized, never contains DB credentials
);
CREATE INDEX IF NOT EXISTS idx_sessions_name_started ON sessions (session_name, started_at DESC);
CREATE INDEX IF NOT EXISTS idx_sessions_started ON sessions (started_at DESC);

-- session_tags (regular table; includes Access = WO Tags for tag_writes FK)
CREATE TABLE IF NOT EXISTS session_tags (
    session_id         UUID NOT NULL REFERENCES sessions(session_id) ON DELETE CASCADE,
    tag_id             INTEGER NOT NULL, -- client-assigned 1-based ordinal per Session
    tag_name           TEXT NOT NULL,
    base_tag_name      TEXT NOT NULL,
    target_server_name TEXT NOT NULL,
    address            TEXT NOT NULL,
    data_type          TEXT NOT NULL,
    endianness         TEXT NOT NULL, -- normalized: ABCD, CDAB, BADC, DCBA
    scale_multiplier   NUMERIC NOT NULL,
    scale_offset       NUMERIC NOT NULL,
    units              TEXT NULL,
    history_mode       TEXT NOT NULL,
    description        TEXT NULL,
    PRIMARY KEY (session_id, tag_id),
    UNIQUE (session_id, tag_name)
);
CREATE INDEX IF NOT EXISTS idx_session_tags_tag_name ON session_tags (tag_name, session_id);

-- tag_samples (TimescaleDB hypertable, intentionally FK-free per ADR 0001)
CREATE TABLE IF NOT EXISTS tag_samples (
    time           TIMESTAMPTZ NOT NULL, -- acquisition UTC timestamp
    session_id     UUID NOT NULL,
    tag_id         INTEGER NOT NULL,
    quality        SMALLINT NOT NULL,    -- 0=Good, 1=BadTimeout, 2=BadDisconnected, 3=BadModbusException, 4=BadDecodeError
    quality_detail TEXT NULL,
    value_double   DOUBLE PRECISION NULL, -- FLOAT32, FLOAT64
    value_int      BIGINT NULL,           -- unscaled INT16, UINT16, INT32, UINT32, INT64, HEX16, HEX32
    value_numeric  NUMERIC NULL,          -- unscaled UINT64, or decimal-scaled integer Tags
    value_bool     BOOLEAN NULL,          -- BOOL
    PRIMARY KEY (session_id, tag_id, time)
);
SELECT create_hypertable('tag_samples', by_range('time', INTERVAL '1 day'), if_not_exists => TRUE);

-- Best-effort columnar compression (Apache-only TimescaleDB builds succeed with a warning)
DO $$
BEGIN
    ALTER TABLE tag_samples SET (
        timescaledb.compress,
        timescaledb.compress_segmentby = 'session_id, tag_id',
        timescaledb.compress_orderby = 'time DESC'
    );
    PERFORM add_compression_policy('tag_samples', INTERVAL '7 days', if_not_exists => TRUE);
EXCEPTION WHEN OTHERS THEN
    RAISE NOTICE 'TimescaleDB compression unavailable: %', SQLERRM;
END $$;

-- tag_writes (regular table for Write Audit Records)
CREATE TABLE IF NOT EXISTS tag_writes (
    write_id        UUID PRIMARY KEY, -- client-generated UUIDv7 for idempotent replay
    time            TIMESTAMPTZ NOT NULL,
    session_id      UUID NOT NULL,
    tag_id          INTEGER NOT NULL,
    requested_value TEXT NOT NULL,
    function_code   SMALLINT NOT NULL,
    verified        BOOLEAN NULL,
    succeeded       BOOLEAN NOT NULL,
    error_detail    TEXT NULL,
    FOREIGN KEY (session_id, tag_id) REFERENCES session_tags(session_id, tag_id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS idx_tag_writes_session_time ON tag_writes (session_id, time DESC);
CREATE INDEX IF NOT EXISTS idx_tag_writes_session_tag_time ON tag_writes (session_id, tag_id, time DESC);

-- v_tag_samples (read-only Grafana convenience view)
CREATE OR REPLACE VIEW v_tag_samples AS
SELECT
    ts.time,
    ts.session_id,
    s.session_name,
    ts.tag_id,
    st.tag_name,
    st.target_server_name,
    st.data_type,
    st.units,
    ts.quality,
    ts.quality_detail,
    ts.value_double,
    ts.value_int,
    ts.value_numeric,
    ts.value_bool,
    COALESCE(
        ts.value_double,
        ts.value_int::double precision,
        ts.value_numeric::double precision,
        ts.value_bool::integer::double precision
    ) AS numeric_value
FROM tag_samples ts
JOIN sessions s ON s.session_id = ts.session_id
JOIN session_tags st ON st.session_id = ts.session_id AND st.tag_id = ts.tag_id;

-- Atomic Session deletion (targets compress_segmentby cleanly without RI decompression pitfalls)
CREATE OR REPLACE FUNCTION delete_session(p_session_id UUID)
RETURNS TABLE(deleted_samples BIGINT, deleted_sessions BIGINT)
LANGUAGE plpgsql AS $$
DECLARE
    v_samples BIGINT;
    v_sessions BIGINT;
BEGIN
    DELETE FROM tag_samples WHERE session_id = p_session_id;
    GET DIAGNOSTICS v_samples = ROW_COUNT;

    DELETE FROM sessions WHERE session_id = p_session_id;
    GET DIAGNOSTICS v_sessions = ROW_COUNT;

    RETURN QUERY SELECT v_samples, v_sessions;
END $$;
