#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Elts.Operator
{
    /// <summary>
    /// Head tracker IMU rows cut to individual tests and labelled, so a researcher can
    /// tell which participant, visit, recording, condition and attempt every row belongs
    /// to without consulting another file.
    ///
    /// Each exported row is an original head-imu CSV row, unchanged, behind six
    /// identifying columns: participantId, visitId, recording, condition, blockId and
    /// secondsSinceTestStart. The identifiers are the ones the Results, Shots and
    /// Timeline sheets use. A test's rows are those whose monotonicTicks (the session
    /// clock when the batch was read from SteamVR) lie from its BlockStarted marker
    /// to its BlockEnded or BlockAborted marker, pauses included.
    ///
    /// The recording's own files are only read. Nothing here has been run on a
    /// recording that holds a real IMU file.
    /// </summary>
    internal static class HeadImuExport
    {
        public const string IdentifyingColumns = "participantId,visitId,recording,condition,blockId,secondsSinceTestStart";
        public const string IndexColumns = "participantId,visitId,recording,condition,blockId,status,testStartTicks,testEndTicks,rows,file,sourceFiles";

        /// <summary>One test (attempt) of a recording, with the session-clock interval it ran over.</summary>
        public sealed class Test
        {
            public string Participant = "", Visit = "", Recording = "", Condition = "", BlockId = "", Status = "";
            public long StartTicks;
            /// <summary>Null when the recording stopped before the test ended; its rows then run to the end of the file.</summary>
            public long? EndTicks;
        }

        /// <summary>The recording's tests that started, in the order they ran.</summary>
        public static List<Test> Tests(string directory)
        {
            string recording = Path.GetFileName(directory), participant = recording, visit = "";
            string identityPath = Path.Combine(directory, "participant.json");
            if (File.Exists(identityPath))
            {
                if ((File.GetAttributes(identityPath) & FileAttributes.ReparsePoint) != 0) throw new IOException("Recording contains a linked file.");
                var identity = JObject.Parse(File.ReadAllText(identityPath));
                participant = (string?)identity["participantId"] ?? participant;
                visit = (string?)identity["visitId"] ?? "";
            }
            var tests = new List<Test>();
            foreach (var attempt in (TaskDataReview.Read(directory)["attempts"] as JArray ?? new JArray()).OfType<JObject>())
            {
                long? start = (long?)attempt["startTicks"];
                if (!start.HasValue) continue; // skipped, or never started: no interval to cut
                tests.Add(new Test { Participant = participant, Visit = visit, Recording = recording, Condition = (string?)attempt["condition"] ?? "",
                    BlockId = (string?)attempt["blockId"] ?? "", Status = (string?)attempt["status"] ?? "", StartTicks = start.Value, EndTicks = (long?)attempt["endTicks"] });
            }
            return tests.OrderBy(test => test.StartTicks).ToList();
        }

        /// <summary>
        /// Writes one test's rows as a CSV, or (with no blockId) every test's rows as a ZIP of such
        /// files with an index.csv and a README.txt. Returns the file created in exportsFolder.
        /// </summary>
        public static string Export(string directory, string exportsFolder, string? blockId)
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(exportsFolder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Raw export folders cannot be links.");
            var sources = SourcesInTimeOrder(directory);
            if (sources.Count == 0) throw new IOException("This recording has no head IMU file.");
            var tests = Tests(directory);
            if (blockId != null) tests = tests.Where(test => test.BlockId == blockId).ToList();
            if (tests.Count == 0) throw new IOException(blockId != null ? "This test has no start marker, so its IMU rows cannot be selected." : "This recording has no started test.");
            string header = IdentifyingColumns + "," + ReadHeader(sources[0]);
            string participant = "participant-" + SafeFilePart(tests[0].Participant), recording = Path.GetFileName(directory);
            string suffix = "_" + recording + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string destination = Path.Combine(exportsFolder, blockId != null
                ? "head-imu_" + participant + "_" + SafeFilePart(blockId) + suffix + ".csv"
                : "head-imu_" + participant + suffix + ".zip");
            string pending = destination + ".pending";
            using (var rows = new RowReader(sources))
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
            {
                if (blockId != null)
                {
                    using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, true) { NewLine = "\n" })
                        WriteTest(writer, header, tests[0], rows);
                }
                else
                {
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
                    {
                        var index = new StringBuilder(IndexColumns).Append('\n');
                        string sourceNames = String.Join(";", sources.Select(Path.GetFileName));
                        foreach (var test in tests)
                        {
                            string name = "head-imu_" + participant + "_" + SafeFilePart(test.BlockId) + ".csv";
                            long count;
                            using (var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.Fastest).Open(), new UTF8Encoding(false), 65536) { NewLine = "\n" })
                                count = WriteTest(writer, header, test, rows);
                            index.Append(String.Join(",", new[] { test.Participant, test.Visit, test.Recording, test.Condition, test.BlockId, test.Status }.Select(Cell)))
                                .Append(',').Append(test.StartTicks.ToString(CultureInfo.InvariantCulture))
                                .Append(',').Append(test.EndTicks?.ToString(CultureInfo.InvariantCulture) ?? "")
                                .Append(',').Append(count.ToString(CultureInfo.InvariantCulture)).Append(',').Append(Cell(name)).Append(',').Append(Cell(sourceNames)).Append('\n');
                        }
                        using (var writer = new StreamWriter(archive.CreateEntry("index.csv", CompressionLevel.Fastest).Open(), new UTF8Encoding(false))) writer.Write(index.ToString());
                        using (var writer = new StreamWriter(archive.CreateEntry("README.txt", CompressionLevel.Fastest).Open(), new UTF8Encoding(false))) writer.Write(Readme);
                    }
                }
                stream.Flush(true);
            }
            File.Move(pending, destination);
            return destination;
        }

        private const string Readme =
            "Head tracker IMU rows, one CSV per test of one recording. index.csv lists the tests.\n\n" +
            "participantId, visitId, recording, condition and blockId identify the test and match the\n" +
            "Results, Shots and Timeline sheets of the results workbook (recording is runId there).\n" +
            "secondsSinceTestStart = (monotonicTicks - the test's start marker) / 10,000,000; pauses are included.\n" +
            "monotonicTicks is the session clock (100 ns ticks) when the batch holding the row was read from\n" +
            "SteamVR, the same clock as monotonicTicks on the Shots sheet. Rows of one batch share it.\n" +
            "steamVrSampleTimeSeconds is SteamVR's own time for the sample.\n" +
            "accel and gyro values are exactly as SteamVR delivered them: the tracker's own axes, in\n" +
            "SteamVR's units, which OpenVR does not document. Nothing is filtered or converted.\n" +
            "By default rows are saved only during a test, practice or the walkthrough's target scene.\n";

        /// <summary>Writes the header and the rows inside the test's interval. Tests must be passed in time order.</summary>
        private static long WriteTest(TextWriter writer, string header, Test test, RowReader rows)
        {
            writer.Write(header); writer.Write('\n');
            string prefix = String.Join(",", new[] { test.Participant, test.Visit, test.Recording, test.Condition, test.BlockId }.Select(Cell)) + ",";
            long end = test.EndTicks ?? long.MaxValue, count = 0;
            while (rows.HasRow && rows.Ticks < test.StartTicks) rows.Advance();
            while (rows.HasRow && rows.Ticks <= end)
            {
                writer.Write(prefix);
                writer.Write(((rows.Ticks - test.StartTicks) / (double)TimeSpan.TicksPerSecond).ToString("R", CultureInfo.InvariantCulture));
                writer.Write(','); writer.Write(rows.Line); writer.Write('\n');
                count++; rows.Advance();
            }
            return count;
        }

        /// <summary>A recording normally has one IMU file. With several, they are read in the order their rows begin.</summary>
        private static List<string> SourcesInTimeOrder(string directory)
        {
            var first = new Dictionary<string, long>();
            foreach (string path in TaskDataReview.HeadImuFiles(directory))
                using (var rows = new RowReader(new[] { path }))
                    first[path] = rows.HasRow ? rows.Ticks : long.MaxValue;
            return first.Keys.OrderBy(path => first[path]).ThenBy(path => path, StringComparer.Ordinal).ToList();
        }

        private static string ReadHeader(string path)
        {
            using (var reader = Open(path)) return reader.ReadLine() ?? "";
        }

        private static StreamReader Open(string path) =>
            new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536), new UTF8Encoding(false));

        private static string Cell(string value) =>
            value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";

        private static string SafeFilePart(string text)
        {
            var result = new StringBuilder(text.Length);
            foreach (char c in text) result.Append((c < 128 && char.IsLetterOrDigit(c)) || c == '-' || c == '_' ? c : '_');
            return result.Length == 0 ? "unknown" : result.ToString();
        }

        /// <summary>
        /// The data rows of the IMU files, one at a time, in order. Header rows and any row
        /// that is not complete (an interrupted recording can end mid-row) are passed over.
        /// </summary>
        private sealed class RowReader : IDisposable
        {
            private readonly IReadOnlyList<string> paths;
            private StreamReader? reader;
            private int next, cells;
            public bool HasRow { get; private set; }
            public long Ticks { get; private set; }
            public string Line { get; private set; } = "";

            public RowReader(IReadOnlyList<string> paths) { this.paths = paths; Advance(); }

            public void Advance()
            {
                HasRow = false;
                while (true)
                {
                    if (reader == null)
                    {
                        if (next >= paths.Count) return;
                        reader = Open(paths[next++]);
                        // The header fixes how many cells a complete row has.
                        cells = (reader.ReadLine() ?? "").Split(',').Length;
                    }
                    string? line = reader.ReadLine();
                    if (line == null) { reader.Dispose(); reader = null; continue; }
                    int comma = line.IndexOf(',');
                    if (comma <= 0 || line.EndsWith(",", StringComparison.Ordinal) || line.Split(',').Length != cells ||
                        !long.TryParse(line.Substring(0, comma), NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)) continue;
                    Ticks = ticks; Line = line; HasRow = true;
                    return;
                }
            }

            public void Dispose() { reader?.Dispose(); reader = null; }
        }
    }
}
