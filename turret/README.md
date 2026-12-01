# ELTS turret listener (development)

`elts_listener.py` is the device-side endpoint for the ELTS development link. It
runs on the turret controller (Jetson) and listens for the session software's
lifecycle commands over TCP: `HELLO`, `ARM`, `DISARM`, `START`, `STOP`, `PING`,
`STATUS`. It answers `ACK`/`NACK` and emits `STATE` when permission ends on its
own (heartbeat lapse, duration guard, E-stop).

It speaks the same `development-synthetic-v1` protocol as the in-process mock
([protocol schema](../schemas/protocol/elts-development-synthetic-v1.schema.json),
[link module](../docs/developer/modules/elts-link.md)), so the same Unity
session drives either endpoint: the mock is selected by `mock://elts`, this
listener by a `tcp://` endpoint.

## Run it

Needs Python 3.10+ and nothing else.

```bash
python3 elts_listener.py --host 0.0.0.0 --port 5050
```

Then on the ELTS station, set `config/local.json`:

```json
"eltsEndpoint": "tcp://<turret-host>:5050"
```

Re-stage (`python tools/config/stage.py`) and start ELTS normally. Walkthrough
WE blocks and scenario blocks now send real wire commands: `HELLO`/`ARM` at
block preparation, `START` with the block context at stimulus start, `PING`
heartbeats while active, `STOP` at block end, `DISARM` for NE blocks in Idle
mode. The dashboard's link status and the recording's `EltsCommand`/`EltsAck`/
EltsState`/`EltsOffset` events show the live exchange; `EltsOffset` now records
real Unity↔turret clock evidence (still not a D-12 synchronization decision).

Every received line, sent line, and transition is logged to stdout as JSON.

Run the checks with `py -3 -m unittest discover -s turret -p "test_*.py"`.

## What it does and does not do

- LED permission is an in-memory Boolean delivered to `LedPermissionOutput`.
  The default output **logs and drives nothing**. Wiring a physical output is
  apparatus-owner work gated on physical acceptance and bench evidence
  ([hardware follow-up](../docs/operator/hardware-follow-up.md)); this
  repository does not authorize energizing the apparatus.
- The hardwired, normally closed physical E-stop chain stays authoritative and
  independent of this software. `Safeguards.estop_latched()` is only a software
  observation point. A latched E-stop de-permits immediately and no wire command
  can clear the latch; clearing is a process restart plus the apparatus's own
  physical re-arm procedure.
- One client at a time. A new connection (or any disconnect, timeout, or
  malformed line) de-permits and starts a new sequence epoch that requires
  `HELLO`; a reconnect never resumes `Active`.
- Retries are safe: the bounded replay cache and sequence watermark match the
  C# fixture, including `sequence_conflict`, `replay_state_changed`, and
  `sequence_expired`.
- The 3 s heartbeat and 30 s maximum-on guard are fixture defaults, not
  approved exposure limits (D-13 pending). The strict decoder cannot carry
  poses, targets, turret angles, or individual LED commands, matching the
  safety boundary that Unity sends lifecycle commands only.

## Still pending (unchanged by this listener)

- D-03 transport selection review, D-10 NE-block study behavior, D-13
  exposure/max-on-time decision.
- The controller owner's reviewed wire contract and the actual LED-permission
  feedback point.
- Bench validation with the physical apparatus. Passing software checks here
  is not physical validation of timing, light output, or E-stop behavior.
