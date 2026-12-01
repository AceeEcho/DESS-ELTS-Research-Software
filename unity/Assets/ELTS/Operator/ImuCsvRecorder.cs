#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Elts.Operator
{
    /// <summary>
    /// One inertial sample exactly as SteamVR delivered it (OpenVR ImuSample_t).
    /// Nothing is converted: axes are the device's own IMU axes, not the Unity
    /// room frame, and the units are whatever SteamVR reports. OpenVR does not
    /// document them.
    /// </summary>
    internal readonly struct ImuReading
    {
        public ImuReading(double sampleTimeSeconds, double accelX, double accelY, double accelZ,
            double gyroX, double gyroY, double gyroZ, uint offScaleFlags)
        {
            SampleTimeSeconds = sampleTimeSeconds;
            AccelX = accelX; AccelY = accelY; AccelZ = accelZ;
            GyroX = gyroX; GyroY = gyroY; GyroZ = gyroZ;
            OffScaleFlags = offScaleFlags;
        }
        /// <summary>SteamVR's own sample time (seconds, SteamVR's time base; not the session clock).</summary>
        public double SampleTimeSeconds { get; }
        public double AccelX { get; }
        public double AccelY { get; }
        public double AccelZ { get; }
        public double GyroX { get; }
        public double GyroY { get; }
        public double GyroZ { get; }
        /// <summary>OpenVR Imu_OffScaleFlags: bits 0-2 accel X/Y/Z saturated, bits 3-5 gyro X/Y/Z saturated.</summary>
        public uint OffScaleFlags { get; }
    }

    /// <summary>What one IMU file holds, for the recording's stop event.</summary>
    internal readonly struct ImuRecordingTotals
    {
        public ImuRecordingTotals(long samples, long dropped, long nonIncreasing, double largestGapSeconds,
            double firstSampleTimeSeconds, double lastSampleTimeSeconds, string? fault)
        {
            Samples = samples; DroppedSamples = dropped; NonIncreasingSampleTimes = nonIncreasing;
            LargestGapSeconds = largestGapSeconds; FirstSampleTimeSeconds = firstSampleTimeSeconds;
            LastSampleTimeSeconds = lastSampleTimeSeconds; Fault = fault;
        }
        /// <summary>Samples handed to the file writer.</summary>
        public long Samples { get; }
        /// <summary>Samples refused because the writer fell behind; they are not in the file.</summary>
        public long DroppedSamples { get; }
        /// <summary>Samples whose SteamVR time did not advance on the one before. Written as delivered.</summary>
        public long NonIncreasingSampleTimes { get; }
        /// <summary>Largest step between consecutive written SteamVR sample times (seconds); NaN with fewer than two.</summary>
        public double LargestGapSeconds { get; }
        public double FirstSampleTimeSeconds { get; }
        public double LastSampleTimeSeconds { get; }
        /// <summary>Why the file is incomplete, or null when every accepted sample reached the disk.</summary>
        public string? Fault { get; }
    }

    /// <summary>
    /// Writes one tracker's raw IMU stream to its own CSV file in the run folder,
    /// so the high-rate inertial data stays out of samples.ndjson and events.ndjson.
    ///
    /// Each row is one sample. monotonicTicks is the session clock (the clock of
    /// samples.ndjson, 100 ns ticks) at the moment the batch holding the sample was
    /// read from SteamVR, so every row of one batch shares it; it is read time, not
    /// the moment of measurement. steamVrSampleTimeSeconds is SteamVR's own time for
    /// the sample. Values are written with round-trip precision and never filtered.
    ///
    /// Append is called from one thread (the Unity main thread). Formatting is done
    /// there; disk writes happen on a background thread so a slow disk cannot stall
    /// the frame. Close the recorder before the recording's summary is written, so
    /// the closed file is covered by its checksum manifest.
    /// </summary>
    internal sealed class ImuCsvRecorder : IDisposable
    {
        public const string Header = "monotonicTicks,steamVrSampleTimeSeconds,accelX,accelY,accelZ,gyroX,gyroY,gyroZ,offScaleFlags";
        /// <summary>
        /// Unflushed rows are pushed to the OS at least this often, so a reader of the growing
        /// file (the live graphs, or a copy taken mid-recording) is at most about this far behind.
        /// </summary>
        private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(100);

        private readonly BlockingCollection<string> chunks;
        private readonly FileStream stream;
        private readonly StreamWriter writer;
        private readonly Thread thread;
        private readonly StringBuilder line = new StringBuilder(4096);
        private readonly object faultLock = new object();
        private string? fault;
        private long samples, dropped, nonIncreasing;
        private double first = double.NaN, last = double.NaN, largestGap = double.NaN;
        private bool closed;

        /// <param name="path">A new file; an existing file is never overwritten.</param>
        /// <param name="queueCapacity">Batches that may wait for the disk before new ones are dropped and counted.</param>
        public ImuCsvRecorder(string path, int queueCapacity = 4096)
        {
            if (queueCapacity < 1) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
            FilePath = path;
            chunks = new BlockingCollection<string>(new ConcurrentQueue<string>(), queueCapacity);
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            writer = new StreamWriter(stream, new UTF8Encoding(false), 65536) { NewLine = "\n" };
            writer.WriteLine(Header);
            thread = new Thread(WriterLoop) { IsBackground = true, Name = "ELTS IMU writer" };
            thread.Start();
        }

        public string FilePath { get; }
        public long Samples => samples;
        public string? Fault { get { lock (faultLock) return fault; } }

        /// <summary>Queues readings[0..count) read from SteamVR at monotonicTicks.</summary>
        public void Append(long monotonicTicks, IReadOnlyList<ImuReading> readings, int count)
        {
            if (closed) throw new ObjectDisposedException(nameof(ImuCsvRecorder));
            if (count <= 0) return;
            line.Clear();
            string ticks = monotonicTicks.ToString(CultureInfo.InvariantCulture);
            for (int i = 0; i < count; i++)
            {
                var r = readings[i];
                line.Append(ticks).Append(',').Append(Number(r.SampleTimeSeconds)).Append(',')
                    .Append(Number(r.AccelX)).Append(',').Append(Number(r.AccelY)).Append(',').Append(Number(r.AccelZ)).Append(',')
                    .Append(Number(r.GyroX)).Append(',').Append(Number(r.GyroY)).Append(',').Append(Number(r.GyroZ)).Append(',')
                    .Append(r.OffScaleFlags.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            bool queued;
            try { queued = Fault == null && chunks.TryAdd(line.ToString()); }
            catch (InvalidOperationException) { queued = false; }
            if (!queued) { dropped += count; return; }
            for (int i = 0; i < count; i++) Observe(readings[i].SampleTimeSeconds);
            samples += count;
        }

        /// <summary>Running description of the SteamVR sample times, so gaps can be reported without reading the file back.</summary>
        private void Observe(double time)
        {
            if (double.IsNaN(first)) first = time;
            if (!double.IsNaN(last))
            {
                double step = time - last;
                if (!(step > 0)) nonIncreasing++;
                else if (double.IsNaN(largestGap) || step > largestGap) largestGap = step;
            }
            last = time;
        }

        /// <summary>Writes everything queued, flushes to disk and closes the file.</summary>
        public ImuRecordingTotals Close()
        {
            if (!closed)
            {
                closed = true;
                chunks.CompleteAdding();
                thread.Join();
                try { writer.Flush(); stream.Flush(true); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { SetFault(error); }
                try { writer.Dispose(); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { SetFault(error); }
                chunks.Dispose();
            }
            return new ImuRecordingTotals(samples, dropped, nonIncreasing, largestGap, first, last, Fault);
        }

        public void Dispose() => Close();

        private void WriterLoop()
        {
            var sinceFlush = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                while (!chunks.IsCompleted)
                {
                    if (chunks.TryTake(out string? chunk, 50)) writer.Write(chunk);
                    if (sinceFlush.Elapsed >= FlushInterval) { writer.Flush(); sinceFlush.Restart(); }
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ObjectDisposedException)
            {
                SetFault(error);
                // Unblock the producer: further batches are refused and counted as dropped.
                try { while (chunks.TryTake(out _)) { } } catch (ObjectDisposedException) { }
            }
        }

        private void SetFault(Exception error) { lock (faultLock) { if (fault == null) fault = error.GetType().Name + ": " + error.Message; } }

        private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
