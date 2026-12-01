#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using Elts.Clock;

namespace Elts.EltsLink
{
/// <summary>
/// Bounded socket timing for the live development transport. These defaults
/// bound how long Unity may wait on the endpoint; they are development values,
/// not approved safety timing.
/// </summary>
public sealed class EltsLinkTransportOptions
{
    public const int DefaultConnectTimeoutMilliseconds = 3000;
    public const int DefaultReplyTimeoutMilliseconds = 2000;
    private const int MinimumTimeoutMilliseconds = 100;
    private const int MaximumTimeoutMilliseconds = 30000;
    public EltsLinkTransportOptions(int connectTimeoutMilliseconds = DefaultConnectTimeoutMilliseconds,
        int replyTimeoutMilliseconds = DefaultReplyTimeoutMilliseconds)
    {
        if (connectTimeoutMilliseconds < MinimumTimeoutMilliseconds || connectTimeoutMilliseconds > MaximumTimeoutMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(connectTimeoutMilliseconds));
        if (replyTimeoutMilliseconds < MinimumTimeoutMilliseconds || replyTimeoutMilliseconds > MaximumTimeoutMilliseconds)
            throw new ArgumentOutOfRangeException(nameof(replyTimeoutMilliseconds));
        ConnectTimeoutMilliseconds = connectTimeoutMilliseconds;
        ReplyTimeoutMilliseconds = replyTimeoutMilliseconds;
    }
    public int ConnectTimeoutMilliseconds { get; }
    public int ReplyTimeoutMilliseconds { get; }
}

/// <summary>
/// Live development transport to the turret listener (turret/elts_listener.py):
/// the strict newline-delimited JSON codec of development-synthetic-v1 carried
/// over TCP. It transports lifecycle commands only; the codec cannot encode
/// poses, targets, turret angles or individual LED commands.
///
/// Every observable state value comes from a decoded wire reply, never from a
/// local assumption. Any socket, timeout, or protocol failure closes the
/// connection and fails closed (Idle, no permission); the next Send reconnects
/// lazily. A timed-out command may or may not have executed at the endpoint;
/// its replay cache makes a same-sequence retry safe, and a reconnect starts a
/// new sequence epoch that can never resume Active.
/// </summary>
public sealed class TcpEltsLink : IEltsLink, IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly ISharedClock clock;
    private readonly string host;
    private readonly int port;
    private readonly EltsLinkTransportOptions options;
    private readonly byte[] readBuffer = new byte[8192];
    private readonly List<byte> pending = new List<byte>(EltsProtocolV1.MaximumLineCharacters);
    private TcpClient? client;
    private NetworkStream? stream;
    // Wire-observed state. Both fields reset together on any disconnect so a
    // stale permission can never survive a lost connection.
    private EltsLinkState state = EltsLinkState.Idle;
    private bool ledPermission;

    public TcpEltsLink(ISharedClock clock, string host, int port, EltsLinkTransportOptions? options = null)
    {
        this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (String.IsNullOrWhiteSpace(host) || host.Length > 253)
            throw new ArgumentException("A bounded endpoint host is required.", nameof(host));
        if (port < 1 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        this.host = host;
        this.port = port;
        this.options = options ?? new EltsLinkTransportOptions();
    }

    public string Endpoint => "tcp://" + host + ":" + port;
    public EltsLinkState State => state;
    public bool LedPermission => ledPermission;

    public EltsMessage Send(EltsMessage command)
    {
        if (command == null) throw new ArgumentNullException(nameof(command));
        try
        {
            EnsureConnected();
            byte[] payload = StrictUtf8.GetBytes(EltsCodec.Encode(command));
            long deadlineTicks = clock.Now.Ticks + (long)options.ReplyTimeoutMilliseconds * TimeSpan.TicksPerMillisecond;
            stream!.Write(payload, 0, payload.Length);
            while (true)
            {
                EltsMessage reply = ReadMessage(deadlineTicks);
                if (reply.Type == EltsMessageType.State) { Apply(reply); continue; }
                if (reply.Type != EltsMessageType.Ack && reply.Type != EltsMessageType.Nack)
                    throw new InvalidDataException("ELTS endpoint answered a command with " + EltsMessage.WireName(reply.Type) + ".");
                if (reply.Sequence != command.Sequence)
                    throw new InvalidDataException("ELTS reply sequence does not match the command.");
                Apply(reply);
                return reply;
            }
        }
        catch (Exception error) when (error is IOException || error is SocketException || error is ObjectDisposedException || error is InvalidDataException)
        {
            DropConnection();
            throw new IOException("ELTS link " + Endpoint + " failed during " + EltsMessage.WireName(command.Type) + ": " + error.Message, error);
        }
    }

    /// <summary>
    /// Polls for asynchronous STATE notifications and detects a closed
    /// connection. Stray ACK/NACK lines are late replies to timed-out commands;
    /// they are discarded because the endpoint's sequence watermark has already
    /// settled their fate.
    /// </summary>
    public void Advance()
    {
        if (stream == null) return;
        try
        {
            DrainBufferedLines();
            while (true)
            {
                if (client!.Available == 0)
                {
                    if (RemoteClosed()) DropConnection();
                    return;
                }
                int count = stream.Read(readBuffer, 0, readBuffer.Length);
                if (count == 0) { DropConnection(); return; }
                AppendPending(count);
                DrainBufferedLines();
            }
        }
        catch (Exception error) when (error is IOException || error is SocketException || error is ObjectDisposedException || error is InvalidDataException)
        {
            DropConnection();
            throw new IOException("ELTS link " + Endpoint + " failed while polling: " + error.Message, error);
        }
    }

    /// <summary>
    /// Real reconnect for the operator control: the socket closes, so the
    /// endpoint de-permits and starts a new sequence epoch. The next Send
    /// reconnects lazily; the observed state fails closed immediately.
    /// </summary>
    public void SimulateReconnect() => DropConnection();

    public void Dispose() => DropConnection();

    private void EnsureConnected()
    {
        if (stream != null) return;
        var candidate = new TcpClient { NoDelay = true };
        try
        {
            IAsyncResult attempt = candidate.BeginConnect(host, port, null, null);
            if (!attempt.AsyncWaitHandle.WaitOne(options.ConnectTimeoutMilliseconds))
                throw new IOException("Connect to " + Endpoint + " timed out after " + options.ConnectTimeoutMilliseconds + " ms.");
            candidate.EndConnect(attempt);
            client = candidate;
            stream = candidate.GetStream();
        }
        catch
        {
            candidate.Close();
            throw;
        }
    }

    private EltsMessage ReadMessage(long deadlineTicks)
    {
        while (true)
        {
            string? buffered = TryTakeLine();
            if (buffered != null) return EltsCodec.Decode(buffered);
            long remainingTicks = deadlineTicks - clock.Now.Ticks;
            if (remainingTicks <= 0)
                throw new IOException("Reply from " + Endpoint + " timed out after " + options.ReplyTimeoutMilliseconds + " ms.");
            stream!.ReadTimeout = (int)Math.Max(1, Math.Min(options.ReplyTimeoutMilliseconds, remainingTicks / TimeSpan.TicksPerMillisecond));
            int count = stream.Read(readBuffer, 0, readBuffer.Length);
            if (count == 0) throw new IOException("ELTS endpoint " + Endpoint + " closed the connection.");
            AppendPending(count);
        }
    }

    private void DrainBufferedLines()
    {
        string? line;
        while ((line = TryTakeLine()) != null)
        {
            EltsMessage message = EltsCodec.Decode(line);
            if (message.Type == EltsMessageType.State) Apply(message);
        }
    }

    private void AppendPending(int count)
    {
        for (int index = 0; index < count; index++) pending.Add(readBuffer[index]);
        if (pending.Count > EltsProtocolV1.MaximumLineCharacters && pending.IndexOf(0x0A) < 0)
            throw new InvalidDataException("ELTS endpoint sent an oversized partial line.");
    }

    private string? TryTakeLine()
    {
        int end = pending.IndexOf(0x0A);
        if (end < 0) return null;
        if (end + 1 > EltsProtocolV1.MaximumLineCharacters)
            throw new InvalidDataException("ELTS endpoint sent an oversized line.");
        byte[] line = pending.GetRange(0, end + 1).ToArray();
        pending.RemoveRange(0, end + 1);
        return StrictUtf8.GetString(line);
    }

    private bool RemoteClosed() => client != null && client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0;

    private void Apply(EltsMessage reply)
    {
        if (reply.State.HasValue) state = reply.State.Value;
        if (reply.LedPermission.HasValue) ledPermission = reply.LedPermission.Value;
    }

    private void DropConnection()
    {
        state = EltsLinkState.Idle;
        ledPermission = false;
        pending.Clear();
        try { stream?.Close(); } catch { }
        try { client?.Close(); } catch { }
        stream = null;
        client = null;
    }
}
}
