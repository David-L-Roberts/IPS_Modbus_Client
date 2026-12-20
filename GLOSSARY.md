# IPS Modbus Client

Domain vocabulary for `ipsModbusClient` (part of the Industrial Protocol Suite, IPS), a cross-platform Modbus TCP client CLI and tag history collector for industrial commissioning and testing.

## Language

**Session**:
A named execution run (e.g., `FAT_Substation_Feeder1`) identified by a unique session ID that groups all Tag history recorded during that run.
_Avoid_: TCP session, REPL session

**Session Manifest**:
A shareable JSONC (JSON with comments) configuration file defining a Session's name, shared defaults, and one or more Target Servers (excluding database credentials).
_Avoid_: Config file, batch script

**Batch Script**:
A declarative JSONC (JSON with comments) execution plan paired with a Session Manifest that defines an ordered sequence of Modbus reads, writes, assertions, waits, delays, and background polling controls for device commissioning or automated testing.
_Avoid_: Batch manifest, profile config, test script

**Target Server**:
A configured Modbus server endpoint entry within a Session Manifest, specifying network addressing, Unit ID, polling settings, and a Tag Mapping CSV.
_Avoid_: Device pair, channel, slave

**Connection**:
The underlying TCP socket linking the client to a remote Modbus endpoint (dedicated to one Target Server by default, or explicitly shared across multiple Target Servers targeting a TCP-to-RTU gateway).
_Avoid_: TCP session

**Tag**:
A named, typed, scaled engineering variable mapped to a Modbus register, bit, or coil address in a Tag Mapping CSV.
_Avoid_: Point

**Base Tag Name**:
A Tag's unprefixed identifier as authored in a Tag Mapping CSV, reusable across multiple Target Servers.
_Avoid_: Local tag name, raw tag name

**Tag Name**:
A Tag's effective, Session-unique identifier formed by prepending its Target Server's `tag_prefix` to its Base Tag Name.
_Avoid_: Qualified tag name, full tag name, tag key

**Tag Mapping CSV**:
A comma-separated definition file mapping Modbus addresses to Tags, including wire decoding, engineering scaling, polling cadence, and history rules.
_Avoid_: Register list, IO table

**Tag Sample**:
A timestamped engineering reading or comms-loss quality marker for a single Tag recorded within a Session.
_Avoid_: Reading, data point, telemetry row

**Sample Quality**:
The validity state of a Tag Sample indicating whether the Modbus acquisition succeeded or why it failed.
_Avoid_: Status flag, health code

**Write Audit Record**:
A persisted record of a Modbus write executed against a Tag during a Session, including its verification and execution outcome.
_Avoid_: Command log, write event

**Outage Spool**:
A bounded local storage area holding unsent Tag Samples, Write Audit Records, and Session metadata during a database outage until they can be replayed into TimescaleDB.
_Avoid_: WAL, disk cache, dead-letter queue
