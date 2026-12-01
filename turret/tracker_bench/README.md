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
3. Select **USB serial** and choose the detected Jetson COM port, or select
   **TCP** and enter the receiver's hostname and port. Select **Connect**.
4. Send the commands individually using the buttons or keys **1–4**. Choose
   a WE condition and isolate the apparatus outputs before sending **START**.

The connection goes directly to the selected receiver. The Jetson must be
running a Tracker v1 receiver on that connection. The bench does not start a
simulator or install a receiver.

| Action | Exchange | Result |
| --- | --- | --- |
| HELLO (1) | `HELLO` | Sends a fresh run ID and checks for an `IDLE` ACK with an epoch. |
| START (2) | `START` | Sends the selected WE condition using the acknowledged epoch and checks for `ACTIVE`. |
| HEARTBEAT (3) | `HEARTBEAT` | Sends one heartbeat and checks for `ACTIVE`. |
| STOP (4) | `STOP` | Requests that the receiver retire the run and checks for `IDLE`. |
| Save JSON | None | Downloads the command and reply trace, including measured reply times on this PC. |

Tracker v1 grants 750 ms between HELLO and START. START and each accepted
HEARTBEAT give a one-second lease. The dashboard shows the estimated time
remaining. Use HELLO for a fresh run after expiry. Connect and Disconnect
only open and close the connection. Every command press sends one frame.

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
