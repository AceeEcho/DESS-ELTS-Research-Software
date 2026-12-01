#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Elts.Operator
{
    /// <summary>
    /// One recording file reduced to fixed 20 ms bins of minimum, maximum and mean per
    /// axis, so a long recording can be drawn without sending every row to the browser.
    ///
    /// The file is only read, never changed, and may still be growing: each Update
    /// reads the complete lines added since the last one. A trailing partial line is
    /// left for the next Update. Display only; analysis uses the files themselves.
    /// </summary>
    internal sealed class HeadMotionFile
    {
        /// <summary>Bin width on the session clock (100 ns ticks): 20 ms.</summary>
        public const long BinTicks = 200_000;
        public delegate bool LineParser(string line, out long ticks, double[] values);

        private readonly string path;
        private readonly int axes;
        private readonly LineParser parse;
        private readonly double[] values;
        // One entry per non-empty bin, in time order. stats holds min, max and sum per axis for each bin.
        private readonly List<long> binIndex = new List<long>();
        private readonly List<int> binCount = new List<int>();
        private readonly List<double> stats = new List<double>();
        private byte[] line = new byte[1024];
        private long offset;

        public HeadMotionFile(string path, int axes, LineParser parse)
        { this.path = path; this.axes = axes; this.parse = parse; values = new double[axes]; }

        public string FilePath => path;
        public long Samples { get; private set; }
        /// <summary>Rows left out of the graph because a value was not a finite number. They remain in the file.</summary>
        public long SkippedRows { get; private set; }
        public long FirstTicks { get; private set; } = -1;
        public long LastTicks { get; private set; } = -1;

        private void Reset()
        {
            binIndex.Clear(); binCount.Clear(); stats.Clear();
            offset = 0; Samples = SkippedRows = 0; FirstTicks = LastTicks = -1;
        }

        /// <summary>Reads the complete lines written since the previous call.</summary>
        public void Update()
        {
            if (!File.Exists(path)) { Reset(); return; }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Recording contains a linked file.");
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
            {
                // Snapshot the length once; bytes after it belong to the next Update.
                long limit = input.Length;
                if (limit < offset) Reset(); // replaced by a shorter file: start again
                input.Position = offset;
                var chunk = new byte[1 << 20];
                int length = 0;
                long position = offset;
                while (position < limit)
                {
                    int count = input.Read(chunk, 0, (int)Math.Min(chunk.Length, limit - position));
                    if (count <= 0) break;
                    for (int i = 0; i < count; i++)
                    {
                        byte value = chunk[i];
                        if (value != 10)
                        {
                            if (length == line.Length) Array.Resize(ref line, line.Length * 2);
                            line[length++] = value;
                            continue;
                        }
                        Accept(Encoding.ASCII.GetString(line, 0, length > 0 && line[length - 1] == 13 ? length - 1 : length));
                        length = 0;
                        offset = position + i + 1;
                    }
                    position += count;
                }
            }
        }

        private void Accept(string text)
        {
            if (!parse(text, out long ticks, values)) return;
            for (int axis = 0; axis < axes; axis++)
                if (double.IsNaN(values[axis]) || double.IsInfinity(values[axis])) { SkippedRows++; return; }
            long index = ticks / BinTicks;
            int last = binIndex.Count - 1;
            // The session clock never runs backward; a row that seems to is kept in the latest bin.
            if (last < 0 || index > binIndex[last])
            {
                binIndex.Add(index); binCount.Add(1);
                for (int axis = 0; axis < axes; axis++) { stats.Add(values[axis]); stats.Add(values[axis]); stats.Add(values[axis]); }
            }
            else
            {
                binCount[last]++;
                int start = last * axes * 3;
                for (int axis = 0; axis < axes; axis++)
                {
                    int at = start + axis * 3;
                    if (values[axis] < stats[at]) stats[at] = values[axis];
                    if (values[axis] > stats[at + 1]) stats[at + 1] = values[axis];
                    stats[at + 2] += values[axis];
                }
            }
            if (FirstTicks < 0) FirstTicks = ticks;
            LastTicks = ticks;
            Samples++;
        }

        /// <summary>
        /// Writes three axes (starting at <paramref name="firstAxis"/>) as at most
        /// <paramref name="maximumColumns"/> time columns. The data is limited to session-clock
        /// ticks fromTicks..toTicks (a negative bound is open), then to the last
        /// <paramref name="windowSeconds"/> of that (0 = all of it). Times are seconds from originTicks.
        /// </summary>
        public void WriteColumns(StringBuilder json, int firstAxis, long originTicks, long fromTicks, long toTicks, double windowSeconds, int maximumColumns)
        {
            var time = new StringBuilder();
            var parts = new StringBuilder[9];
            for (int i = 0; i < parts.Length; i++) parts[i] = new StringBuilder();
            long columnBins = 1;
            // A requested interval fixes the time axis even where the file has no rows in part of it.
            double startSeconds = fromTicks >= 0 ? Seconds(fromTicks - originTicks) : 0, endSeconds = toTicks >= 0 ? Seconds(toTicks - originTicks) : startSeconds;
            if (binIndex.Count > 0)
            {
                long lastBin = binIndex[binIndex.Count - 1], firstBin = binIndex[0];
                if (toTicks >= 0) lastBin = Math.Min(lastBin, toTicks / BinTicks);
                if (fromTicks >= 0) firstBin = Math.Max(firstBin, fromTicks / BinTicks);
                if (windowSeconds > 0) firstBin = Math.Max(firstBin, lastBin - (long)Math.Ceiling(windowSeconds * TimeSpan.TicksPerSecond / BinTicks) + 1);
                columnBins = Math.Max(1, (lastBin - firstBin + maximumColumns) / maximumColumns);
                if (fromTicks < 0 || windowSeconds > 0) startSeconds = Seconds(firstBin * BinTicks - originTicks);
                if (toTicks < 0) endSeconds = Seconds((lastBin + 1) * BinTicks - originTicks);
                int at = binIndex.BinarySearch(firstBin); if (at < 0) at = ~at;
                long column = -1; int count = 0;
                var min = new double[3]; var max = new double[3]; var sum = new double[3];
                void Emit()
                {
                    if (count == 0) return;
                    if (time.Length > 0) { time.Append(','); foreach (var part in parts) part.Append(','); }
                    time.Append(Text(Seconds((long)((firstBin + column * columnBins + columnBins / 2.0) * BinTicks) - originTicks)));
                    for (int axis = 0; axis < 3; axis++)
                    { parts[axis * 3].Append(Text(min[axis])); parts[axis * 3 + 1].Append(Text(max[axis])); parts[axis * 3 + 2].Append(Text(sum[axis] / count)); }
                }
                for (; at < binIndex.Count && binIndex[at] <= lastBin; at++)
                {
                    long next = (binIndex[at] - firstBin) / columnBins;
                    if (next != column) { Emit(); column = next; count = 0; }
                    int start = (at * axes + firstAxis) * 3;
                    for (int axis = 0; axis < 3; axis++)
                    {
                        double low = stats[start + axis * 3], high = stats[start + axis * 3 + 1];
                        if (count == 0 || low < min[axis]) min[axis] = low;
                        if (count == 0 || high > max[axis]) max[axis] = high;
                        sum[axis] = (count == 0 ? 0 : sum[axis]) + stats[start + axis * 3 + 2];
                    }
                    count += binCount[at];
                }
                Emit();
            }
            json.Append("\"samples\":").Append(Samples.ToString(CultureInfo.InvariantCulture))
                .Append(",\"skippedRows\":").Append(SkippedRows.ToString(CultureInfo.InvariantCulture))
                .Append(",\"columnSeconds\":").Append(Text(Seconds(columnBins * BinTicks)))
                .Append(",\"startSeconds\":").Append(Text(startSeconds)).Append(",\"endSeconds\":").Append(Text(endSeconds))
                .Append(",\"t\":[").Append(time).Append(']');
            string[] names = { "x", "y", "z" };
            for (int axis = 0; axis < 3; axis++)
                json.Append(",\"").Append(names[axis]).Append("\":{\"min\":[").Append(parts[axis * 3]).Append("],\"max\":[").Append(parts[axis * 3 + 1])
                    .Append("],\"mean\":[").Append(parts[axis * 3 + 2]).Append("]}");
        }

        private static double Seconds(long ticks) => ticks / (double)TimeSpan.TicksPerSecond;
        private static string Text(double value) => value.ToString("G9", CultureInfo.InvariantCulture);

        /// <summary>A samples.ndjson line: the head position (room metres) when the head was tracked.</summary>
        public static bool ParseHeadPosition(string text, out long ticks, double[] values)
        {
            ticks = 0;
            const string TicksKey = "\"monotonicTicks\":", HeadKey = "\"head\":{", PoseKey = "\"pose\":[";
            int at = text.IndexOf(TicksKey, StringComparison.Ordinal); if (at < 0) return false;
            at += TicksKey.Length;
            int end = at; while (end < text.Length && text[end] >= '0' && text[end] <= '9') end++;
            if (end == at || !long.TryParse(text.Substring(at, end - at), NumberStyles.None, CultureInfo.InvariantCulture, out ticks)) return false;
            int head = text.IndexOf(HeadKey, end, StringComparison.Ordinal); if (head < 0) return false;
            // The head object ends at its closing brace; a pose after that belongs to the weapon.
            int close = text.IndexOf('}', head), pose = text.IndexOf(PoseKey, head, StringComparison.Ordinal);
            if (pose < 0 || close < 0 || pose > close) return false; // untracked head: no pose to draw
            at = pose + PoseKey.Length;
            for (int axis = 0; axis < 3; axis++)
            {
                end = text.IndexOf(',', at); if (end < 0) return false;
                if (!double.TryParse(text.Substring(at, end - at), NumberStyles.Float, CultureInfo.InvariantCulture, out values[axis])) return false;
                at = end + 1;
            }
            return true;
        }

        /// <summary>A head-imu CSV row: accelerometer X, Y, Z then gyroscope X, Y, Z, at the session-clock read time.</summary>
        public static bool ParseImuRow(string text, out long ticks, double[] values)
        {
            ticks = 0;
            if (text.Length == 0 || text[0] < '0' || text[0] > '9') return false; // header row
            string[] cells = text.Split(',');
            if (cells.Length < 8 || !long.TryParse(cells[0], NumberStyles.None, CultureInfo.InvariantCulture, out ticks)) return false;
            for (int axis = 0; axis < 6; axis++)
                if (!double.TryParse(cells[axis + 2], NumberStyles.Float, CultureInfo.InvariantCulture, out values[axis])) return false;
            return true;
        }
    }

    /// <summary>
    /// Head movement graph data for the administrator's Data view: head position
    /// from samples.ndjson, or the accelerometer or gyroscope from the recording's
    /// head-imu CSV file, as X, Y and Z against time.
    ///
    /// Time zero is the recording's first tracking sample, on the session clock, for
    /// every source, so the three graphs share one time axis. The files of the
    /// most recently requested recording stay parsed, so a live refresh only reads
    /// what was written since the last one. Safe to call from any thread.
    /// </summary>
    internal sealed class HeadMotionSeries
    {
        /// <summary>Columns sent per graph; about one per horizontal pixel pair of the plot.</summary>
        public const int MaximumColumns = 600;
        private readonly object gate = new object();
        private string directory = "";
        private HeadMotionFile? position, imu;
        private long originTicks = -1;

        /// <param name="source">"position", "accel" or "gyro".</param>
        /// <param name="windowSeconds">Only the last this many seconds of data; 0 for all of it.</param>
        /// <param name="fromTicks">Start of an interval on the session clock, such as a test's start marker; negative for none.
        /// With an interval, time zero is its start instead of the recording's first tracking sample.</param>
        /// <param name="toTicks">End of the interval; negative for none.</param>
        public string Json(string runDirectory, string source, double windowSeconds, long fromTicks = -1, long toTicks = -1)
        {
            if (fromTicks >= 0 && toTicks >= 0 && toTicks < fromTicks) throw new ArgumentException("Choose a valid interval.");
            if (source != "position" && source != "accel" && source != "gyro") throw new ArgumentException("Choose position, accel or gyro.");
            if (double.IsNaN(windowSeconds) || windowSeconds < 0 || windowSeconds > 86400) throw new ArgumentException("Choose a valid time span.");
            lock (gate)
            {
                if (runDirectory != directory) { directory = runDirectory; position = imu = null; originTicks = -1; }
                if ((File.GetAttributes(runDirectory) & FileAttributes.ReparsePoint) != 0) throw new IOException("Recording folders cannot be links.");
                HeadMotionFile file;
                if (source == "position")
                    file = position ??= new HeadMotionFile(Path.Combine(runDirectory, "samples.ndjson"), 3, HeadMotionFile.ParseHeadPosition);
                else
                {
                    var files = TaskDataReview.HeadImuFiles(runDirectory);
                    if (files.Length == 0) return "{\"ok\":false,\"message\":\"This recording has no head IMU file.\"}";
                    // A recording normally has one head tracker; the first file in name order is drawn.
                    if (imu == null || imu.FilePath != files[0]) imu = new HeadMotionFile(files[0], 6, HeadMotionFile.ParseImuRow);
                    file = imu;
                }
                file.Update();
                if (originTicks < 0) originTicks = FirstSampleTicks(Path.Combine(runDirectory, "samples.ndjson"));
                long origin = fromTicks >= 0 ? fromTicks : originTicks >= 0 ? originTicks : Math.Max(0, file.FirstTicks);
                var json = new StringBuilder(16384);
                json.Append("{\"ok\":true,\"source\":\"").Append(source).Append("\",\"file\":\"").Append(Path.GetFileName(file.FilePath))
                    .Append("\",\"originTicks\":").Append(origin.ToString(CultureInfo.InvariantCulture)).Append(',');
                file.WriteColumns(json, source == "gyro" ? 3 : 0, origin, fromTicks, toTicks, windowSeconds, MaximumColumns);
                return json.Append('}').ToString();
            }
        }

        /// <summary>Session-clock ticks of the recording's first complete tracking sample, or -1 while there is none.</summary>
        private static long FirstSampleTicks(string samplesPath)
        {
            if (!File.Exists(samplesPath)) return -1;
            using (var input = new FileStream(samplesPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var bytes = new byte[4096];
                int count = input.Read(bytes, 0, bytes.Length), end = Array.IndexOf(bytes, (byte)10, 0, Math.Max(0, count));
                if (end < 0) return -1;
                string text = Encoding.ASCII.GetString(bytes, 0, end);
                const string Key = "\"monotonicTicks\":";
                int at = text.IndexOf(Key, StringComparison.Ordinal); if (at < 0) return -1;
                at += Key.Length;
                int stop = at; while (stop < text.Length && text[stop] >= '0' && text[stop] <= '9') stop++;
                return long.TryParse(text.Substring(at, stop - at), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ? ticks : -1;
            }
        }
    }
}
