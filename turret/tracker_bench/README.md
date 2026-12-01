# ELTS Tracker Bench

A standalone Windows dashboard for sending Tracker v1 lifecycle commands to a
Jetson and checking its replies. The bench uses Python 3.10 or newer and
does not require Unity or the ELTS station application.

1. Close any application that is using the Jetson COM port.
2. Run [START-ELTS-TRACKER-BENCH.cmd](../../START-ELTS-TRACKER-BENCH.cmd).
   The launcher finds an existing supported Python installation or downloads
   the project's checksum-verified Python installer for your Windows account.
   It installs pySerial 3.5 into a private virtual environment and opens the
   dashboard in your browser. Keep the launcher window open. The first run
   needs internet access if Python or pySerial needs installing.
3. Select **USB serial**, choose the detected Jetson COM port, then select
   **Verify link**. Use **TCP** with a hostname and port if the receiver runs
   over the network.

The connection goes directly to the selected receiver. The Jetson must be
running a Tracker v1 receiver on that connection. The bench does not start a
simulator or install a receiver.

| Action | Exchange | Result |
| --- | --- | --- |
| Verify link | `HELLO` | Checks that the receiver acknowledges `IDLE` and provides an epoch. |
| Run lifecycle | `HELLO`, `START`, `HEARTBEAT`, `STOP` | Checks the receiver's `ACTIVE` and `IDLE` replies during an approximately one-second test. Isolate the apparatus outputs before running it. |
| Stop test | Requests early `STOP` if the lifecycle test has obtained an epoch | Displays whether the receiver acknowledged the stop. |
| Save JSON | None | Downloads the command and reply trace, including measured reply times on this PC. |

A verified ACK has a matching command, run ID, sequence, epoch, and expected
state. An ACK verifies the message exchange. Physical output and timing require
separate bench measurements. See the [project safety guidance](../../docs/safety/README.md).

The dashboard listens only on the PC's loopback address. Press **Ctrl+C** in
the launcher window to close it.

## Software checks

Run from the repository root:

```powershell
py -3 -B -m unittest discover -s turret -p "test_*.py"
```
