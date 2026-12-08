# IPS Modbus Client

Domain vocabulary for `ipsModbusClient`, a cross-platform Modbus TCP client CLI and tag history collector for industrial commissioning and testing.

## Language

**Session**:
A named execution run (e.g., `FAT_Substation_Feeder1`) identified by a unique session ID that groups all Tag history recorded during that run.
_Avoid_: TCP session, REPL session

**Session Manifest**:
A shareable JSON configuration file defining a Session's name, shared defaults, and one or more Target Servers (excluding database credentials).
_Avoid_: Config file, batch script

**Target Server**:
A configured Modbus server endpoint entry within a Session Manifest, specifying network addressing, Unit ID, polling settings, and a Tag Mapping CSV.
_Avoid_: Device pair, channel, slave

**Connection**:
The underlying TCP socket linking the client to a Target Server.
_Avoid_: TCP session

**Tag**:
A named, typed, scaled engineering variable mapped to a Modbus register, bit, or coil address in a Tag Mapping CSV.
_Avoid_: Point

**Tag Mapping CSV**:
A comma-separated definition file mapping Modbus addresses to Tags, including wire decoding, engineering scaling, polling cadence, and history rules.
_Avoid_: Register list, IO table
