#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Elts.Logging;
using Elts.Session;

namespace Elts.Operator
{
    /// <summary>
    /// Records the head tracker's raw IMU stream (accelerometer and gyroscope) beside
    /// the recording, in its own file "head-imu-{serial}.csv" in the run folder.
    ///
    /// The high-rate rows never enter samples.ndjson or events.ndjson. events.ndjson
    /// gets only a few HeadImuRecording events per recording: when the stream opens or
    /// is refused, and when a file starts and closes (with its counts and the largest
    /// gap in SteamVR sample time). The file is closed before the recording's summary
    /// is written, so the summary's supplementary checksums cover it.
    ///
    /// Nothing here has been run against a physical tracker. SteamVR may refuse the
    /// stream for VIVE Trackers; that is recorded once per recording and retried.
    /// </summary>
    public sealed partial class DevelopmentSessionPanel
    {
        /// <summary>How long to wait before asking SteamVR for a refused or failed IMU stream again (seconds).</summary>
        private const double HeadImuRetrySeconds = 5;
        public const string HeadImuEventType = TaskDataReview.HeadImuEventType;

        private TrackerImuStream? headImuStream;
        private ImuCsvRecorder? headImuFile;
        private readonly List<ImuReading> headImuReadings = new List<ImuReading>();
        /// <summary>Run folder the current IMU state belongs to; empty when no recording is being followed.</summary>
        private string headImuRunDirectory = "";
        private string headImuFileSerial = "";
        /// <summary>Run folder of the last recording that began closing.</summary>
        private string headImuClosedRun = "";
        private double headImuRetryAt;
        private bool headImuRefusalRecorded, headImuFileFailed;

        /// <summary>The same moments the raw poses are written: a running test, practice, or the walkthrough's target scene.</summary>
        private bool LiveAimingPhase => engine != null &&
            (engine.State == SessionState.BlockRunning || engine.State == SessionState.Practice || tutorial.LiveScene);

        public object HeadImuState => new
        {
            enabled = liveSettings.recordHeadImu, onlyWhileAiming = liveSettings.headImuOnlyWhileAiming,
            stream = headImuStream?.Status ?? "not opened",
            file = headImuFile == null ? "" : Path.GetFileName(headImuFile.FilePath),
            samples = headImuFile?.Samples ?? 0,
        };

        /// <summary>Each frame, after the trackers are polled: follow the open recording and move waiting IMU samples to its file.</summary>
        private void UpdateHeadImu(double now)
        {
            if (liveReader == null || !liveSettings.recordHeadImu) return;
            // Empty when there is no open, operator-driven recording with the trackers selected.
            string run = recording?.IsOpen == true && usingDesktopInput && liveEnabled ? recording.RunDirectory ?? "" : "";
            // Frames keep running while a recording closes; its IMU file must not reopen then.
            if (run == headImuClosedRun) run = "";
            if (run != headImuRunDirectory) { StopHeadImu(); headImuRunDirectory = run; }
            if (run.Length == 0) return;

            headImuStream ??= new TrackerImuStream();
            var stream = headImuStream;
            // A handle from an earlier SteamVR connection is dead; never pass it back to SteamVR.
            if (stream.IsOpen && stream.ConnectionId != liveReader.ConnectionId) stream.Forget("SteamVR reconnected");
            if (!liveReader.Connected || !liveReader.TryGetDeviceIndex(liveHeadSerial, out uint device)) return;
            if (stream.IsOpen && stream.DeviceIndex != device) stream.Close();
            if (!stream.IsOpen)
            {
                if (now < headImuRetryAt) return;
                if (!stream.Open(device, liveReader.ConnectionId, HeadImuPaths(device, liveHeadSerial)))
                {
                    headImuRetryAt = now + HeadImuRetrySeconds;
                    if (!headImuRefusalRecorded)
                    {
                        headImuRefusalRecorded = true;
                        RecordHeadImuEvent("stream-unavailable", liveHeadSerial, new List<LogField> {
                            LogField.NumberValue("deviceIndex", device), LogField.String("detail", Clip(stream.Status)) });
                    }
                    return;
                }
                RecordHeadImuEvent("stream-open", liveHeadSerial, new List<LogField> {
                    LogField.NumberValue("deviceIndex", device), LogField.String("steamVrPath", Clip(stream.BufferPath)) });
            }

            headImuReadings.Clear();
            bool read = stream.Drain(headImuReadings);
            // Read time on the session clock, taken straight after the read, so the file lines up with samples.ndjson.
            long readTicks = clock?.Now.Ticks ?? 0;
            if (!read) headImuRetryAt = now + 1;
            // Drained every frame either way, so a later aiming phase starts from fresh samples, not a backlog.
            if (headImuReadings.Count == 0 || clock == null || (liveSettings.headImuOnlyWhileAiming && !LiveAimingPhase)) return;
            var file = HeadImuFileFor(liveHeadSerial);
            file?.Append(readTicks, headImuReadings, headImuReadings.Count);
        }

        /// <summary>
        /// Buffer paths to ask SteamVR for, most likely first. OpenVR does not document
        /// the path: the first three follow the names in the lighthouse driver's files, the
        /// last is the device-index form, which the station's SteamVR refused.
        /// </summary>
        private List<string> HeadImuPaths(uint device, string serial)
        {
            var paths = new List<string>();
            void Add(string path) { if (!paths.Contains(path)) paths.Add(path); }
            string registered = liveReader!.RegisteredDeviceType(device);
            if (registered.Length > 0) Add("/devices/" + registered + "/imu");
            Add("/devices/lighthouse/" + serial + "/imu");
            Add("/lighthouse/" + serial + "/imu");
            Add("/proc/" + device + "/imu");
            return paths;
        }

        /// <summary>One file per head tracker per recording; a different head tracker starts its own file.</summary>
        private ImuCsvRecorder? HeadImuFileFor(string serial)
        {
            if (headImuFile != null && headImuFileSerial == serial) return headImuFile;
            if (headImuFileFailed) return null;
            CloseHeadImuFile();
            string name = "head-imu-" + SafeFilePart(serial) + ".csv";
            try
            {
                headImuFile = new ImuCsvRecorder(Path.Combine(headImuRunDirectory, name));
                headImuFileSerial = serial;
                RecordHeadImuEvent("file-started", serial, new List<LogField> {
                    LogField.String("file", name), LogField.String("columns", ImuCsvRecorder.Header),
                    LogField.String("timeColumns", "monotonicTicks=session clock at batch read (100 ns ticks, same clock as samples.ndjson); steamVrSampleTimeSeconds=SteamVR sample time"),
                    LogField.String("valueConvention", "as delivered by SteamVR ImuSample_t; device IMU axes, not the room frame; units not documented by OpenVR"),
                    LogField.Boolean("onlyWhileAiming", liveSettings.headImuOnlyWhileAiming) });
                return headImuFile;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                // The raw recording is unaffected; this recording simply has no IMU file.
                headImuFileFailed = true; headImuFile = null;
                RecordHeadImuEvent("file-failed", serial, new List<LogField> { LogField.String("file", name), LogField.String("detail", Clip(error.Message)) });
                return null;
            }
        }

        /// <summary>Closes the IMU file and stream; safe to call repeatedly.</summary>
        /// <param name="closingRun">The run folder of a recording about to close. Its IMU file is never reopened.</param>
        private void StopHeadImu(string? closingRun = null)
        {
            if (!String.IsNullOrEmpty(closingRun)) headImuClosedRun = closingRun!;
            CloseHeadImuFile();
            headImuStream?.Close();
            headImuRunDirectory = ""; headImuRetryAt = 0;
            headImuRefusalRecorded = headImuFileFailed = false;
        }

        private void CloseHeadImuFile()
        {
            if (headImuFile == null) return;
            var file = headImuFile; headImuFile = null;
            var totals = file.Close();
            var fields = new List<LogField> {
                LogField.String("file", Path.GetFileName(file.FilePath)), LogField.NumberValue("samples", totals.Samples),
                LogField.NumberValue("droppedSamples", totals.DroppedSamples),
                LogField.NumberValue("nonIncreasingSampleTimes", totals.NonIncreasingSampleTimes),
                LogField.NumberValue("partialReads", headImuStream?.PartialReads ?? 0),
                LogField.Boolean("complete", totals.Fault == null && totals.DroppedSamples == 0) };
            if (IsFinite(totals.LargestGapSeconds)) fields.Add(LogField.NumberValue("largestSampleTimeGapSeconds", totals.LargestGapSeconds));
            if (IsFinite(totals.FirstSampleTimeSeconds)) fields.Add(LogField.NumberValue("firstSteamVrSampleTimeSeconds", totals.FirstSampleTimeSeconds));
            if (IsFinite(totals.LastSampleTimeSeconds)) fields.Add(LogField.NumberValue("lastSteamVrSampleTimeSeconds", totals.LastSampleTimeSeconds));
            if (totals.Fault != null) fields.Add(LogField.String("fault", Clip(totals.Fault)));
            RecordHeadImuEvent("file-closed", headImuFileSerial, fields);
            headImuFileSerial = "";
        }

        /// <summary>
        /// Writes a HeadImuRecording event while the recording is still open, including
        /// while it is closing. An IMU problem never stops the session: if the event
        /// cannot be queued, the writer is already unhealthy and reports that itself.
        /// </summary>
        private void RecordHeadImuEvent(string state, string serial, List<LogField> fields)
        {
            if (recording?.IsOpen != true || sequence == null || clock == null) return;
            fields.Insert(0, LogField.String("state", state));
            fields.Insert(1, LogField.String("headSerial", serial.Length == 0 ? "none" : serial));
            recording.TryRecord(new SessionEvent(sequence.Next(), clock.Now, HeadImuEventType, fields));
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        /// <summary>Event text fields hold 1-256 characters.</summary>
        private static string Clip(string text) =>
            String.IsNullOrWhiteSpace(text) ? "unspecified" : text.Length <= 256 ? text : text.Substring(0, 253) + "...";

        /// <summary>Serials are letters, digits and dashes; anything else becomes "_" so the name stays a plain file name.</summary>
        private static string SafeFilePart(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (char c in text) result.Append(char.IsLetterOrDigit(c) && c < 128 || c == '-' ? c : '_');
            return result.Length == 0 ? "unknown" : result.ToString();
        }
    }
}
