#nullable enable
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace Elts.EltsLink
{
    /// <summary>TCP byte stream for the same tracker protocol used on USB.</summary>
    public sealed class TcpTrackerTransport : ITrackerByteTransport
    {
        private const int ConnectTimeoutMilliseconds = 3000;
        private readonly string host;
        private readonly int port;
        private TcpClient? client;
        private Task? connection;
        private long connectStarted;

        public TcpTrackerTransport(string host, int port)
        {
            this.host = host;
            this.port = port;
        }

        // TrackerSender owns all calls. Poll a pending connect on its normal
        // reopen interval instead of waiting for DNS or TCP on the worker.
        public bool TryOpen()
        {
            try
            {
                if (connection == null)
                {
                    client = new TcpClient { NoDelay = true };
                    connectStarted = Stopwatch.GetTimestamp();
                    connection = client.ConnectAsync(host, port);
                }
                if (!connection.IsCompleted)
                {
                    if ((Stopwatch.GetTimestamp() - connectStarted) * 1000.0 / Stopwatch.Frequency >= ConnectTimeoutMilliseconds)
                        Close();
                    return false;
                }
                if (connection.IsFaulted || connection.IsCanceled)
                {
                    Close();
                    return false;
                }
                client!.Client.Blocking = false;
                return true;
            }
            catch (SocketException)
            {
                Close();
                return false;
            }
        }

        public int Read(byte[] buffer)
        {
            int count = client!.Client.Receive(buffer, 0, buffer.Length, SocketFlags.None, out SocketError error);
            if (error == SocketError.WouldBlock) return 0;
            if (error != SocketError.Success || count == 0)
                throw new IOException("Tracker TCP connection closed or read failed (" + error + ").");
            return count;
        }

        public int Write(byte[] frame, int offset)
        {
            int count = client!.Client.Send(frame, offset, frame.Length - offset, SocketFlags.None, out SocketError error);
            if (error == SocketError.WouldBlock) return 0;
            if (error != SocketError.Success) throw new IOException("Tracker TCP write failed (" + error + ").");
            return count;
        }

        public void Close()
        {
            // A canceled connect can fault after closing its socket. Observe
            // the task without asking the worker to wait for it.
            if (connection != null)
                _ = connection.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
            client?.Close();
            client = null;
            connection = null;
        }
    }
}
