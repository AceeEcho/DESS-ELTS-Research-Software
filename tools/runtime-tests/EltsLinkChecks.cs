#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Elts.Clock;
using Elts.EltsLink;

static class EltsLinkChecks
{
    private static int passed;
    private static void True(bool condition, string name) { if (!condition) throw new Exception("FAIL: " + name); passed++; }
    private static void Throws<T>(Action action, string name) where T : Exception { try { action(); throw new Exception("FAIL: " + name + " did not throw"); } catch (T) { passed++; } }
    private static EltsMessage Command(EltsMessageType type, long sequence, long ticks, EltsBlockContext? context = null, string? reason = null) =>
        EltsMessage.Command(type, sequence, ticks, applicationVersion: type == EltsMessageType.Hello ? "checks-v1" : null, blockContext: context, reason: reason);

    private static void Main(string[] args)
    {
        if (args.Length == 3 && args[0] == "--interop") { InteropSmoke(args[1], int.Parse(args[2])); return; }
        CodecChecks();
        LifecycleAndSafetyFixtureChecks();
        BoundaryAndOffsetChecks();
        TransportChecks();
        Console.WriteLine("PASS: " + passed + " DEV-10 synthetic ELTS-link checks");
    }

    /// <summary>
    /// Optional bench smoke against a live turret listener (turret/elts_listener.py).
    /// Software-level wire verification only; it establishes no physical claim.
    /// </summary>
    private static void InteropSmoke(string host, int port)
    {
        var clock = new SharedMonotonicClock();
        using var link = new TcpEltsLink(clock, host, port, new EltsLinkTransportOptions());
        True(link.Send(Command(EltsMessageType.Hello, 1, clock.Now.Ticks)).Type == EltsMessageType.Ack, "live HELLO is acknowledged");
        True(link.Send(Command(EltsMessageType.Arm, 2, clock.Now.Ticks)).State == EltsLinkState.Armed, "live ARM enters Armed");
        var startAck = link.Send(Command(EltsMessageType.Start, 3, clock.Now.Ticks, new EltsBlockContext("interop-smoke", "0", "WE_MT", 5 * TimeSpan.TicksPerSecond)));
        True(startAck.State == EltsLinkState.Active && startAck.LedPermission == true && link.LedPermission, "live START reports wire permission");
        True(link.Send(Command(EltsMessageType.Ping, 4, clock.Now.Ticks)).State == EltsLinkState.Active, "live PING heartbeat holds Active");
        True(link.Send(Command(EltsMessageType.Stop, 5, clock.Now.Ticks, reason: "block_end")).LedPermission == false && !link.LedPermission, "live STOP de-permits");
        True(link.Send(Command(EltsMessageType.Disarm, 6, clock.Now.Ticks)).State == EltsLinkState.Idle, "live DISARM returns to Idle");
        Console.WriteLine("PASS: live interop smoke against tcp://" + host + ":" + port);
    }

    private static void CodecChecks()
    {
        var start = Command(EltsMessageType.Start, 7, 123, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond));
        var encoded = EltsCodec.Encode(start);
        var decoded = EltsCodec.Decode(encoded);
        True(decoded.Type == EltsMessageType.Start && decoded.Sequence == 7 && decoded.BlockContext!.DurationTicks == TimeSpan.TicksPerSecond, "START round trips as exact integer ticks");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{bad}\n"), "malformed JSON is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":1,\"unityMonotonicTicks\":0,\"target\":{}}\n"), "prohibited target payload is rejected by strict whitelist");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":1,\"sequence\":1,\"unityMonotonicTicks\":0}\n"), "duplicate JSON field is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{protocolVersion:\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":1,\"unityMonotonicTicks\":0}\n"), "unquoted JSON property is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("/* no comments */ {\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":1,\"unityMonotonicTicks\":0}\n"), "JSON comments are rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{'protocolVersion':'development-synthetic-v1','messageType':'ARM','sequence':1,'unityMonotonicTicks':0}\n"), "single-quoted JSON is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":1,\"unityMonotonicTicks\":0,}\n"), "trailing JSON comma is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":01,\"unityMonotonicTicks\":0}\n"), "leading-zero JSON number is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":0x1,\"unityMonotonicTicks\":0}\n"), "hex JSON number is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ARM\",\"sequence\":+1,\"unityMonotonicTicks\":0}\n"), "plus-signed JSON number is rejected");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ACK\",\"sequence\":1,\"jetsonMonotonicTicks\":0,\"command\":\"ACK\",\"state\":\"Idle\",\"ledPermission\":false}\n"), "ACK command must be a wire command");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"development-synthetic-v1\",\"messageType\":\"ACK\",\"sequence\":1,\"jetsonMonotonicTicks\":0,\"command\":\"PING\",\"state\":\"1\",\"ledPermission\":false}\n"), "numeric state string is rejected");
        Throws<ArgumentException>(() => EltsMessage.Ack(1, EltsMessageType.Ack, 0, EltsLinkState.Idle, false), "ACK factory rejects response message types");
        Throws<ArgumentOutOfRangeException>(() => EltsMessage.Ack(1, EltsMessageType.Ping, -1, EltsLinkState.Idle, false), "response factory rejects negative endpoint ticks");
        Throws<ArgumentException>(() => new EltsMessage(new string('v', 257), EltsMessageType.Ping, 1), "message constructor rejects oversized protocol version");
        Throws<ArgumentException>(() => EltsMessage.Command(EltsMessageType.Arm, 1, 0, applicationVersion: "unexpected"), "command factory rejects fields outside its wire shape");
        Throws<ArgumentException>(() => EltsMessage.Command(EltsMessageType.Start, 1, 0), "START factory requires block context");
        Throws<ArgumentException>(() => EltsMessage.Command(EltsMessageType.Stop, 1, 0, reason: "invalid"), "STOP factory restricts reasons");
        Throws<InvalidDataException>(() => EltsCodec.Decode("{\"protocolVersion\":\"controller-unknown\",\"messageType\":\"PING\",\"sequence\":1,\"unityMonotonicTicks\":0}\n"), "incompatible version is rejected");
    }

    private static void LifecycleAndSafetyFixtureChecks()
    {
        var clock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var controller = new SimulatedEltsController(clock, new EltsLinkRuntimeOptions(3 * TimeSpan.TicksPerSecond, 30 * TimeSpan.TicksPerSecond, 3));
        var link = new MockEltsLink(controller);
        var rejectedStart = Command(EltsMessageType.Start, 0, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond));
        True(link.Send(rejectedStart).Type == EltsMessageType.Nack && !link.LedPermission, "START before HELLO/ARM cannot permit output");
        True(link.Send(Command(EltsMessageType.Hello, 1, 0)).Type == EltsMessageType.Ack, "HELLO is acknowledged");
        True(link.Send(Command(EltsMessageType.Arm, 2, 0)).State == EltsLinkState.Armed, "ARM enters Armed with permission inhibited");
        var start = Command(EltsMessageType.Start, 4, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond));
        var startAck = link.Send(start);
        True(startAck.Type == EltsMessageType.Ack && startAck.State == EltsLinkState.Active && startAck.LedPermission == true && link.LedPermission, "START ACK is emitted after simulated permission becomes true");
        var replay = link.Send(start);
        True(replay.Fingerprint == startAck.Fingerprint && link.State == EltsLinkState.Active, "same sequence replays exactly one result without second transition");
        var conflict = link.Send(Command(EltsMessageType.Ping, 4, 0));
        True(conflict.Type == EltsMessageType.Nack && conflict.Error == "sequence_conflict", "conflicting duplicate sequence is NACKed");
        clock.Advance(TimeSpan.FromSeconds(3)); link.Advance();
        True(link.State == EltsLinkState.Armed && !link.LedPermission, "three-second synthetic heartbeat lapse de-permits and returns Armed");
        var staleReplay = link.Send(start);
        True(staleReplay.Type == EltsMessageType.Nack && staleReplay.Error == "replay_state_changed" && staleReplay.State == EltsLinkState.Armed && staleReplay.LedPermission == null, "timed-out START replay never reports stale active permission");
        link.SimulateReconnect();
        True(link.State == EltsLinkState.Idle && !link.LedPermission && link.Send(start).Type == EltsMessageType.Nack, "reconnect never resumes Active and requires HELLO");

        var guardClock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var guarded = new SimulatedEltsController(guardClock); var guardedLink = new MockEltsLink(guarded);
        guardedLink.Send(Command(EltsMessageType.Hello, 1, 0)); guardedLink.Send(Command(EltsMessageType.Arm, 2, 0));
        guardedLink.Send(Command(EltsMessageType.Start, 3, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond)));
        for (long sequence = 4; sequence <= 18; sequence++)
        {
            guardClock.Advance(TimeSpan.FromSeconds(2));
            guardedLink.Send(Command(EltsMessageType.Ping, sequence, guardClock.Now.Ticks));
        }
        guardClock.Advance(TimeSpan.FromSeconds(1)); guardedLink.Advance();
        True(!guardedLink.LedPermission && guardedLink.State == EltsLinkState.Armed, "duration plus 30-second fixture guard de-permits despite fresh heartbeats");

        guarded.ReleaseSimulatedEStopForFixture(); guardedLink.Send(Command(EltsMessageType.Start, 19, 0, new EltsBlockContext("synthetic-p", "2", "WE_MT", TimeSpan.TicksPerSecond)));
        guarded.SimulateEStop();
        True(!guardedLink.LedPermission && guardedLink.State == EltsLinkState.Armed, "simulated E-stop de-permits");
        var afterStop = guardedLink.Send(Command(EltsMessageType.Start, 20, 0, new EltsBlockContext("synthetic-p", "3", "WE_MT", TimeSpan.TicksPerSecond)));
        True(afterStop.Type == EltsMessageType.Nack && afterStop.Error == "estop_latched", "no wire command can reset a simulated E-stop latch");
    }

    private static void BoundaryAndOffsetChecks()
    {
        var clock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var none = new NullEltsLink(clock);
        var result = none.Send(Command(EltsMessageType.Start, 1, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", 1)));
        True(result.Type == EltsMessageType.Nack && !none.LedPermission && none.State == EltsLinkState.Idle, "null link can never permit output");
        var offset = new EltsClockOffsetEstimate(100, 160, 70);
        True(offset.UnitySentTicks == 100 && offset.UnityAckTicks == 160 && offset.JetsonTicks == 70 && offset.MidpointOffsetTicks == 60, "clock offset retains raw triplet and uses integer midpoint");
        Throws<ArgumentOutOfRangeException>(() => new EltsClockOffsetEstimate(20, 19, 0), "offset rejects an ACK earlier than send");

        var replayClock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var shortCache = new SimulatedEltsController(replayClock, new EltsLinkRuntimeOptions(replayCacheCapacity: 1));
        var shortLink = new MockEltsLink(shortCache);
        var hello = Command(EltsMessageType.Hello, 1, 0);
        shortLink.Send(hello); shortLink.Send(Command(EltsMessageType.Arm, 2, 0));
        var expired = shortLink.Send(hello);
        True(expired.Type == EltsMessageType.Nack && expired.Error == "sequence_expired" && shortLink.State == EltsLinkState.Armed, "evicted old sequence cannot execute again");
    }

    /// <summary>Loopback TCP endpoint speaking the wire protocol through the same strict codec and fixture controller.</summary>
    private sealed class LoopbackEndpoint : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Thread thread;
        private readonly Func<string, IEnumerable<string>> handle;
        private readonly Action? onAccept;
        private volatile TcpClient? current;
        public int Port { get; }
        public LoopbackEndpoint(Func<string, IEnumerable<string>> handle, Action? onAccept = null)
        {
            this.handle = handle;
            this.onAccept = onAccept;
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            thread = new Thread(Run) { IsBackground = true };
            thread.Start();
        }
        private void Run()
        {
            while (true)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); }
                catch (SocketException) { return; }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { return; }
                current = client;
                try { onAccept?.Invoke(); } catch { }
                Serve(client);
            }
        }
        private void Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var pending = new List<byte>();
                    var buffer = new byte[8192];
                    while (true)
                    {
                        int count = stream.Read(buffer, 0, buffer.Length);
                        if (count == 0) return;
                        for (int i = 0; i < count; i++) pending.Add(buffer[i]);
                        int end;
                        while ((end = pending.IndexOf(0x0A)) >= 0)
                        {
                            string line = Encoding.UTF8.GetString(pending.GetRange(0, end + 1).ToArray());
                            pending.RemoveRange(0, end + 1);
                            foreach (string response in handle(line))
                            {
                                byte[] bytes = Encoding.UTF8.GetBytes(response);
                                stream.Write(bytes, 0, bytes.Length);
                            }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
        }
        public void DropClient() { try { current?.Close(); } catch { } }
        public void Dispose() { DropClient(); try { listener.Stop(); } catch { } }
    }

    private static void TransportChecks()
    {
        Throws<ArgumentOutOfRangeException>(() => new EltsLinkTransportOptions(0, 1000), "connect timeout below bound is rejected");
        Throws<ArgumentOutOfRangeException>(() => new TcpEltsLink(new ManualSharedClock(DateTimeOffset.UnixEpoch), "127.0.0.1", 0), "port zero is rejected");

        var clock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var serverClock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var controller = new SimulatedEltsController(serverClock);
        Func<string, IEnumerable<string>> fixture = line => new[] { EltsCodec.Encode(controller.Receive(EltsCodec.Decode(line))) };
        // Like the turret listener, every accepted connection begins a new epoch.
        using (var server = new LoopbackEndpoint(fixture, () => controller.SimulateReconnect()))
        using (var link = new TcpEltsLink(clock, "127.0.0.1", server.Port, new EltsLinkTransportOptions(2000, 1000)))
        {
            True(link.State == EltsLinkState.Idle && !link.LedPermission, "TCP link starts Idle without permission");
            var helloAck = link.Send(Command(EltsMessageType.Hello, 1, 0));
            True(helloAck.Type == EltsMessageType.Ack && helloAck.State == EltsLinkState.Idle && link.State == EltsLinkState.Idle, "HELLO is answered over TCP");
            True(link.Send(Command(EltsMessageType.Arm, 2, 0)).State == EltsLinkState.Armed && link.State == EltsLinkState.Armed && !link.LedPermission, "ARM over TCP enters Armed without permission");
            var start = Command(EltsMessageType.Start, 3, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond));
            var startAck = link.Send(start);
            True(startAck.Type == EltsMessageType.Ack && startAck.State == EltsLinkState.Active && startAck.LedPermission == true
                && link.State == EltsLinkState.Active && link.LedPermission, "START over TCP reports Active permission from the wire");
            var replay = link.Send(start);
            True(replay.Fingerprint == startAck.Fingerprint, "same-sequence retry returns the endpoint's cached reply");
            serverClock.Advance(TimeSpan.FromSeconds(3));
            var pingAck = link.Send(Command(EltsMessageType.Ping, 4, 0));
            True(pingAck.State == EltsLinkState.Armed && pingAck.LedPermission == false && link.State == EltsLinkState.Armed && !link.LedPermission,
                "endpoint heartbeat lapse is observed from the wire, not assumed locally");
            serverClock.Advance(TimeSpan.FromSeconds(1));
            True(link.Send(Command(EltsMessageType.Disarm, 5, 0)).State == EltsLinkState.Idle && link.State == EltsLinkState.Idle, "DISARM over TCP returns to Idle");

            link.Send(Command(EltsMessageType.Hello, 6, 0));
            link.Send(Command(EltsMessageType.Arm, 7, 0));
            link.Send(Command(EltsMessageType.Start, 8, 0, new EltsBlockContext("synthetic-p", "2", "WE_MT", TimeSpan.TicksPerSecond)));
            server.DropClient();
            Throws<IOException>(() => link.Send(Command(EltsMessageType.Ping, 9, 0)), "a dropped connection fails the next command");
            True(link.State == EltsLinkState.Idle && !link.LedPermission, "a dropped connection fails closed: Idle without permission");
            var reconnectAck = link.Send(Command(EltsMessageType.Hello, 10, 0));
            True(reconnectAck.Type == EltsMessageType.Ack && reconnectAck.State == EltsLinkState.Idle && !link.LedPermission,
                "the next command lazily reconnects into the endpoint's new epoch");
        }

        // Interleaved and asynchronous STATE notifications update the observed state.
        var notifyClock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var notifyServerClock = new ManualSharedClock(DateTimeOffset.UnixEpoch);
        var notifyController = new SimulatedEltsController(notifyServerClock);
        using (var server = new LoopbackEndpoint(line =>
        {
            var reply = EltsCodec.Encode(notifyController.Receive(EltsCodec.Decode(line)));
            if (line.Contains("\"PING\""))
            {
                var notice = EltsMessage.StateChanged(0, notifyServerClock.Now.Ticks, EltsLinkState.Active, true, false, "fixture_notice");
                return new[] { EltsCodec.Encode(notice), reply };
            }
            if (line.Contains("\"STATUS\""))
            {
                var notice = EltsMessage.StateChanged(1, notifyServerClock.Now.Ticks, EltsLinkState.Armed, false, false, "duration_guard");
                return new[] { reply, EltsCodec.Encode(notice) };
            }
            return new[] { reply };
        }))
        using (var link = new TcpEltsLink(notifyClock, "127.0.0.1", server.Port, new EltsLinkTransportOptions(2000, 1000)))
        {
            link.Send(Command(EltsMessageType.Hello, 1, 0));
            link.Send(Command(EltsMessageType.Arm, 2, 0));
            link.Send(Command(EltsMessageType.Start, 3, 0, new EltsBlockContext("synthetic-p", "1", "WE_MT", TimeSpan.TicksPerSecond)));
            var pingAck = link.Send(Command(EltsMessageType.Ping, 4, 0));
            True(pingAck.Type == EltsMessageType.Ack && pingAck.State == EltsLinkState.Active && link.LedPermission,
                "an interleaved STATE before its ACK does not corrupt the reply match");
            link.Send(Command(EltsMessageType.Status, 5, 0));
            var watch = Stopwatch.StartNew();
            while (link.State == EltsLinkState.Active && watch.Elapsed < TimeSpan.FromSeconds(5)) { link.Advance(); Thread.Sleep(5); }
            True(link.State == EltsLinkState.Armed && !link.LedPermission, "Advance applies an asynchronous STATE de-permit");
        }

        // A silent endpoint bounds the wait; a mismatched reply fails closed.
        using (var server = new LoopbackEndpoint(line => new string[0]))
        using (var link = new TcpEltsLink(clock, "127.0.0.1", server.Port, new EltsLinkTransportOptions(1000, 300)))
        {
            var watch = Stopwatch.StartNew();
            Throws<IOException>(() => link.Send(Command(EltsMessageType.Hello, 1, 0)), "a silent endpoint times the command out");
            True(watch.Elapsed < TimeSpan.FromSeconds(10), "reply timeout is bounded");
            True(link.State == EltsLinkState.Idle && !link.LedPermission, "a reply timeout fails closed");
        }
        using (var server = new LoopbackEndpoint(line =>
        {
            var command = EltsCodec.Decode(line);
            return new[] { EltsCodec.Encode(EltsMessage.Ack(command.Sequence + 1, command.Type, 0, EltsLinkState.Idle, false)) };
        }))
        using (var link = new TcpEltsLink(clock, "127.0.0.1", server.Port, new EltsLinkTransportOptions(1000, 1000)))
        {
            Throws<IOException>(() => link.Send(Command(EltsMessageType.Hello, 1, 0)), "a reply naming another sequence is a protocol fault");
            True(link.State == EltsLinkState.Idle && !link.LedPermission, "a protocol fault fails closed");
        }
    }
}
