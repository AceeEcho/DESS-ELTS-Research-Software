#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Valve.VR;

namespace Elts.Operator
{
    /// <summary>
    /// Reads one tracked device's raw IMU samples through a SteamVR IO buffer
    /// (OpenVR IVRIOBuffer, elements of ImuSample_t).
    ///
    /// OpenVR does not document the buffer's path. The caller supplies candidate
    /// paths and the first one SteamVR opens is used; BufferPath says which. On the
    /// station "/proc/{deviceIndex}/imu" was refused (IOBuffer_PathDoesNotExist);
    /// the lighthouse driver's own files name "/devices/lighthouse/", "/lighthouse/"
    /// and "/imu", so serial-based paths are tried first. None is confirmed on hardware.
    ///
    /// Read-only: it never writes to the device or changes SteamVR settings.
    /// When every path is refused, Status lists each refusal and nothing is read.
    ///
    /// Uses the SteamVR connection held by LiveTrackerReader. Call from the Unity
    /// main thread, and dispose before that reader shuts SteamVR down.
    /// </summary>
    internal sealed class TrackerImuStream : IDisposable
    {
        /// <summary>Samples taken from SteamVR per read call.</summary>
        private const int BatchSamples = 256;
        /// <summary>Upper bound on read calls per Drain, so a backlog cannot hold up one frame for long.</summary>
        private const int MaximumBatchesPerDrain = 16;
        private static readonly int SampleBytes = Marshal.SizeOf(typeof(ImuSample_t));

        private readonly IntPtr native = Marshal.AllocHGlobal(BatchSamples * SampleBytes);
        private ulong handle = OpenVR.k_ulInvalidIOBufferHandle;
        private bool disposed;

        public bool IsOpen => handle != OpenVR.k_ulInvalidIOBufferHandle;
        /// <summary>The device index the open stream belongs to.</summary>
        public uint DeviceIndex { get; private set; } = OpenVR.k_unTrackedDeviceIndexInvalid;
        /// <summary>The LiveTrackerReader connection the open handle belongs to; a new connection invalidates it.</summary>
        public int ConnectionId { get; private set; } = -1;
        public string Status { get; private set; } = "not opened";
        /// <summary>The SteamVR buffer path that opened; empty while closed.</summary>
        public string BufferPath { get; private set; } = "";
        /// <summary>Read results that were not a whole number of samples. Only whole samples are used.</summary>
        public long PartialReads { get; private set; }

        /// <summary>
        /// Opens the IMU stream of one device from the first of <paramref name="paths"/> SteamVR accepts.
        /// Any stream already open is closed first.
        /// </summary>
        public bool Open(uint deviceIndex, int connectionId, IReadOnlyList<string> paths)
        {
            if (disposed) throw new ObjectDisposedException(nameof(TrackerImuStream));
            Close();
            try
            {
                var io = OpenVR.IOBuffer;
                if (io == null) { Status = "SteamVR offers no IO buffer interface"; return false; }
                var refusals = new System.Text.StringBuilder();
                foreach (string path in paths)
                {
                    ulong opened = OpenVR.k_ulInvalidIOBufferHandle;
                    var error = io.Open(path, EIOBufferMode.Read, (uint)SampleBytes, 0, ref opened);
                    if (error == EIOBufferError.IOBuffer_Success && opened != OpenVR.k_ulInvalidIOBufferHandle)
                    {
                        handle = opened; DeviceIndex = deviceIndex; ConnectionId = connectionId; BufferPath = path; Status = "open";
                        return true;
                    }
                    if (refusals.Length > 0) refusals.Append("; ");
                    refusals.Append(path).Append(' ').Append(error.ToString().Replace("IOBuffer_", ""));
                }
                Status = "SteamVR opened no IMU stream: " + (refusals.Length > 0 ? refusals.ToString() : "no path to try");
                return false;
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                Status = "IMU stream unavailable: " + error.GetType().Name;
                return false;
            }
        }

        /// <summary>
        /// Appends every sample waiting in SteamVR to <paramref name="into"/>, oldest first.
        /// False when the read failed; the stream is then closed and must be reopened.
        /// </summary>
        public bool Drain(List<ImuReading> into)
        {
            if (!IsOpen) return false;
            try
            {
                var io = OpenVR.IOBuffer;
                if (io == null) { Forget("SteamVR IO buffer interface went away"); return false; }
                for (int batch = 0; batch < MaximumBatchesPerDrain; batch++)
                {
                    uint bytes = 0;
                    var error = io.Read(handle, native, (uint)(BatchSamples * SampleBytes), ref bytes);
                    if (error != EIOBufferError.IOBuffer_Success) { Forget("IMU read failed (" + error + ")"); return false; }
                    if (bytes % SampleBytes != 0) PartialReads++;
                    int count = (int)(bytes / SampleBytes);
                    for (int i = 0; i < count; i++)
                    {
                        var s = Marshal.PtrToStructure<ImuSample_t>(IntPtr.Add(native, i * SampleBytes));
                        into.Add(new ImuReading(s.fSampleTime, s.vAccel.v0, s.vAccel.v1, s.vAccel.v2,
                            s.vGyro.v0, s.vGyro.v1, s.vGyro.v2, s.unOffScaleFlags));
                    }
                    if (count < BatchSamples) break; // drained
                }
                return true;
            }
            catch (Exception error) when (!(error is OutOfMemoryException))
            {
                Forget("IMU read failed: " + error.GetType().Name);
                return false;
            }
        }

        /// <summary>Closes the handle while the SteamVR connection that issued it is still up.</summary>
        public void Close()
        {
            if (!IsOpen) return;
            try { OpenVR.IOBuffer?.Close(handle); }
            catch (Exception error) when (!(error is OutOfMemoryException)) { /* SteamVR already gone; the handle died with it. */ }
            Forget("closed");
        }

        /// <summary>Drops a handle without calling SteamVR, for a connection that has already ended.</summary>
        public void Forget(string status)
        {
            handle = OpenVR.k_ulInvalidIOBufferHandle;
            DeviceIndex = OpenVR.k_unTrackedDeviceIndexInvalid; ConnectionId = -1; BufferPath = "";
            Status = status;
        }

        public void Dispose()
        {
            if (disposed) return;
            Close();
            Marshal.FreeHGlobal(native);
            disposed = true;
        }
    }
}
