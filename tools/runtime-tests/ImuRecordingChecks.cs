#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Elts.Operator;

// Checks of the IMU CSV file format and its bookkeeping. The readings are
// invented numbers; passing says nothing about whether SteamVR offers a
// tracker's IMU stream, its sample rate, units or timing.
static class ImuRecordingChecks
{
    static int passed;
    static void True(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); passed++; }
    static void Throws<T>(Action action, string name) where T : Exception
    {
        try { action(); } catch (T) { passed++; return; }
        throw new Exception("FAIL: " + name);
    }

    static ImuReading Reading(double time, double a = 9.80665, double g = 0.001) =>
        new ImuReading(time, a / 3, -a, a * 1e-9, g, -g * 7, 1.0 / 3.0, 0u);

    static void Main()
    {
        string folder = Path.Combine(Path.GetTempPath(), "elts-imu-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "head-imu-LHR-TEST.csv");
            var recorder = new ImuCsvRecorder(path);
            var first = new[] { Reading(10.000), Reading(10.001), Reading(10.002) };
            recorder.Append(1_000_000, first, first.Length);
            // A repeated time and a 5 ms gap are written as delivered and counted.
            var second = new[] { Reading(10.002), Reading(10.007) };
            recorder.Append(1_200_000, second, second.Length);
            recorder.Append(1_300_000, second, 0);
            // The file can be opened for reading while it is still being written.
            using (var peek = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) True(peek.CanRead, "readable while open");
            var totals = recorder.Close();
            var again = recorder.Close();

            True(totals.Samples == 5 && again.Samples == 5, "every accepted sample counted; close is repeatable");
            True(totals.DroppedSamples == 0 && totals.Fault == null, "nothing dropped, no fault");
            True(totals.NonIncreasingSampleTimes == 1, "a repeated SteamVR time is counted");
            True(Math.Abs(totals.LargestGapSeconds - 0.005) < 1e-12, "largest gap between SteamVR sample times");
            True(totals.FirstSampleTimeSeconds == 10.000 && totals.LastSampleTimeSeconds == 10.007, "first and last SteamVR times");
            Throws<ObjectDisposedException>(() => recorder.Append(1, first, 1), "no writes after close");

            var lines = File.ReadAllLines(path);
            True(lines[0] == ImuCsvRecorder.Header, "header row");
            True(lines.Length == 6, "one row per sample");
            var rows = lines.Skip(1).Select(line => line.Split(',')).ToArray();
            True(rows.All(row => row.Length == 9), "nine columns per row");
            True(rows.Take(3).All(row => row[0] == "1000000") && rows.Skip(3).All(row => row[0] == "1200000"), "rows of one read share its session-clock ticks");
            var expected = Reading(10.001);
            var row1 = rows[1].Select(cell => double.Parse(cell, NumberStyles.Float, CultureInfo.InvariantCulture)).ToArray();
            True(row1[1] == expected.SampleTimeSeconds && row1[2] == expected.AccelX && row1[3] == expected.AccelY && row1[4] == expected.AccelZ
                && row1[5] == expected.GyroX && row1[6] == expected.GyroY && row1[7] == expected.GyroZ && row1[8] == 0, "values survive the round trip exactly");
            True(rows[2][1] == "10.002" && rows[3][1] == "10.002", "the repeated time is kept, not filtered");
            True(!File.ReadAllText(path).Contains('\r'), "LF line endings");

            // An existing file is never overwritten.
            Throws<IOException>(() => new ImuCsvRecorder(path), "an existing file is refused");
            True(File.ReadAllLines(path).Length == 6, "the refused attempt left the file intact");

            // A closed file can be hashed with the sharing the recording summary uses.
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) True(stream.Length > 0, "closed file is shareable for checksums");

            // A recording with no samples still has a valid header-only file.
            string empty = Path.Combine(folder, "empty.csv");
            var none = new ImuCsvRecorder(empty).Close();
            True(none.Samples == 0 && double.IsNaN(none.LargestGapSeconds), "empty file has no gap");
            True(File.ReadAllText(empty) == ImuCsvRecorder.Header + "\n", "empty file holds only the header");

            Throws<ArgumentOutOfRangeException>(() => new ImuCsvRecorder(Path.Combine(folder, "bad.csv"), 0), "queue capacity must be positive");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS: " + passed + " IMU recording checks");
    }
}
