# ELTS tracker v1 listener

This Python listener accepts the same newline-delimited JSON messages as the
Jetson USB receiver. It uses a TCP socket. Unity uses its existing
`TrackerSender` worker for both transports.

Use the [standalone tracker bench](tracker_bench/README.md) to send and verify
those messages from a dashboard without starting Unity.

## Run over TCP

On the Jetson, with Python 3.10 or newer:

```sh
python3 turret/elts_listener.py --host 0.0.0.0 --port 5050
```

Set `eltsEndpoint` in the station's `config/local.json` to
`tcp://<jetson-host>:5050` and run `START-ELTS.cmd`. The administrator run panel
shows the TCP tracker status. A configured TCP endpoint takes precedence over
the Windows USB simulator selection. To use the earlier
[USB simulator setup](../docs/developer/modules/elts-session.md#windows-development-player-with-the-isolated-jetson-simulator),
select `mock://elts` and use the usual COM port.

## What the station sends

- `HELLO` requests a grant for a fresh WE run and receives the Jetson's `epoch`.
- `START` carries the condition, either `WE_FT` or `WE_MT`. While the block is
  live the sender sends `HEARTBEAT` about every 250 ms.
- `STOP` retires the run when the WE segment ends, is paused, or is aborted.
  An unused grant expires after 750 ms. An active run expires after 1 s without
  a new heartbeat. A disconnect clears the current run.
- The receiver returns `ACK` or `ERROR`. Frames use the USB protocol fields
  `v`, `type`, `run`, `seq`, and `epoch` where applicable. The run ID is
  random. Participant pseudonyms, block IDs, durations, and timestamps stay
  in the station.

The sender starts no runs during arming, practice, the tutorial demonstration,
or NE conditions. If the endpoint is unavailable at the start of a WE segment,
reconnecting does not start that segment. The administrator panel shows the
sender status. The local session fixture still supplies in-process recording
events.

The listener logs simulated state changes and protocol traffic. Physical
output requires the installed controller's interface and bench verification.

Run the listener checks from the repository root:

```powershell
py -3 -B -m unittest discover -s turret -p "test_*.py"
```
