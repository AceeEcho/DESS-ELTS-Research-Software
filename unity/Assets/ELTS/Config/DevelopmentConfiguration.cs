using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elts.Geometry;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Elts.Config
{
    /// <summary>
    /// Immutable startup snapshot. Load on a setup/worker path, never in a
    /// frame/sampling callback. No other runtime module reads arbitrary JSON.
    /// This v1 implementation is deliberately incapable of study readiness.
    /// </summary>
    public sealed class DevelopmentConfiguration
    {
        private const int MaximumJsonBytes = 1024 * 1024;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly string[] SchemaNames = {
            "effective.schema.json", "runtime.schema.json", "rig.schema.json",
            "scenario.schema.json", "session.schema.json", "local.schema.json"
        };
        public string EffectiveSha256 { get; }
        public IReadOnlyDictionary<string, string> SourceRawSha256 { get; }
        public RuntimeConfiguration Runtime { get; }
        public RigConfiguration Rig { get; }
        public ScenarioConfiguration Scenario { get; }
        public SessionConfiguration Session { get; }
        public MachineConfiguration Machine { get; }
        public string Mode => "synthetic";
        public bool StudyReady => false;

        private DevelopmentConfiguration(JObject root, string hash, IDictionary<string, string> sourceHashes)
        {
            if ((string)root["mode"] != "synthetic" || root["studyReady"]?.Type != JTokenType.Boolean || (bool)root["studyReady"])
                JsonContract.Fail("study mode is unavailable; physical calibration, equipment and approvals remain pending");
            EffectiveSha256 = hash;
            SourceRawSha256 = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(sourceHashes));
            Runtime = new RuntimeConfiguration((JObject)root["runtime"]);
            Rig = new RigConfiguration((JObject)root["rig"]);
            Scenario = new ScenarioConfiguration((JObject)root["scenario"]);
            Session = new SessionConfiguration((JObject)root["session"]);
            Machine = new MachineConfiguration((JObject)root["machine"]);
        }

        private DevelopmentConfiguration(DevelopmentConfiguration source, RigConfiguration rig)
        {
            EffectiveSha256 = source.EffectiveSha256; SourceRawSha256 = source.SourceRawSha256;
            Runtime = source.Runtime; Rig = rig; Scenario = source.Scenario; Session = source.Session; Machine = source.Machine;
        }

        /// <summary>
        /// The staged configuration with one participant's saved eye/weapon offsets.
        /// <see cref="EffectiveSha256"/> still identifies the staged bundle; the
        /// participant file's own SHA-256 is carried by <see cref="RigConfiguration.CalibrationId"/>.
        /// </summary>
        public DevelopmentConfiguration WithParticipantCalibration(ParticipantCalibration calibration)
            => new DevelopmentConfiguration(this, (calibration ?? throw new ArgumentNullException(nameof(calibration))).ApplyTo(Rig));

        /// <summary>
        /// The same configuration with the eye placed in head-tracker axes (metres),
        /// as found by live tracking. The weapon offsets are unchanged.
        /// </summary>
        public DevelopmentConfiguration WithHeadEyeOffset(Vector3d eye)
            => new DevelopmentConfiguration(this, Rig.WithParticipantOffsets(eye, Rig.WeaponMuzzleOffsetM,
                Rig.WeaponZero.Rotate(Rig.WeaponBoreLocalDirection).Normalized(), Rig.CalibrationId));

        public void RequireStudyReadiness()
        {
            throw new InvalidOperationException("Study mode is unavailable in this synthetic development build.");
        }

        public static DevelopmentConfiguration LoadDirectory(string directory)
        {
            string root = Path.GetFullPath(directory);
            JObject manifest = ReadJson(ReadFile(root, "manifest.json"));
            RequireFields(manifest, "schemaVersion", "mode", "effectiveConfig", "effectiveConfigSha256", "sourceRawSha256", "schema", "schemaFilesSha256");
            if ((int?)manifest["schemaVersion"] != 1 || (string)manifest["mode"] != "synthetic"
                || (string)manifest["effectiveConfig"] != "effective-config.json"
                || (string)manifest["schema"] != "schemas/effective.schema.json")
                JsonContract.Fail("unsupported manifest or study mode");
            var schemaHashes = manifest["schemaFilesSha256"] as JObject;
            if (schemaHashes == null) JsonContract.Fail("schema hash table is required");
            RequireFields(schemaHashes, SchemaNames);
            var schemas = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (string name in SchemaNames)
            {
                byte[] bytes = ReadFile(root, "schemas/" + name);
                RequireHash(bytes, (string)schemaHashes[name], name);
                schemas.Add(name, ReadJson(bytes));
            }
            byte[] effectiveBytes = ReadFile(root, "effective-config.json");
            string hash = (string)manifest["effectiveConfigSha256"];
            RequireHash(effectiveBytes, hash, "effective-config.json");
            JObject effective = ReadJson(effectiveBytes);
            new JsonContract(schemas).Validate(effective, "effective.schema.json");
            JObject rawHashes = manifest["sourceRawSha256"] as JObject;
            if (rawHashes == null) JsonContract.Fail("source hash table is required");
            RequireFields(rawHashes, "runtime", "rig", "scenario", "session", "local", "staging");
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in rawHashes.Properties())
            {
                string value = (string)property.Value;
                if (!IsHash(value)) JsonContract.Fail("invalid source hash: " + property.Name);
                sources.Add(property.Name, value);
            }
            return new DevelopmentConfiguration(effective, hash, sources);
        }

        private static byte[] ReadFile(string root, string relative)
        {
            string current = root;
            if (!Directory.Exists(root)) JsonContract.Fail("missing configuration directory");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) JsonContract.Fail("configuration directory cannot be a link");
            foreach (string segment in relative.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == ".." || segment.IndexOfAny(new[] { ':', '\\' }) >= 0)
                    JsonContract.Fail("invalid configuration path");
                current = Path.Combine(current, segment);
                if (!File.Exists(current) && !Directory.Exists(current)) JsonContract.Fail("missing staged file: " + relative);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) JsonContract.Fail("staged files cannot be links");
            }
            var info = new FileInfo(current);
            if (info.Length > MaximumJsonBytes) JsonContract.Fail("staged JSON exceeds size limit");
            return File.ReadAllBytes(current);
        }

        private static JObject ReadJson(byte[] bytes)
        {
            using (var text = new StringReader(StrictUtf8.GetString(bytes)))
            using (var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 })
            {
                var value = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) JsonContract.Fail("trailing JSON content");
                // Newtonsoft accepts NaN/Infinity extensions; this contract does not.
                foreach (JToken token in value.DescendantsAndSelf())
                    if (token.Type == JTokenType.Float || token.Type == JTokenType.Integer) JsonContract.Number(token);
                return value;
            }
        }

        private static void RequireFields(JObject value, params string[] fields)
        {
            if (value == null || !new HashSet<string>(value.Properties().Select(p => p.Name), StringComparer.Ordinal).SetEquals(fields))
                JsonContract.Fail("missing or unknown object fields");
        }
        private static bool IsHash(string value) => value != null && Regex.IsMatch(value, "^[0-9a-f]{64}$");
        private static void RequireHash(byte[] bytes, string expected, string name)
        {
            using (var algorithm = SHA256.Create())
            {
                string actual = BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                if (!IsHash(expected) || !string.Equals(actual, expected, StringComparison.Ordinal))
                    JsonContract.Fail("checksum mismatch: " + name);
            }
        }
        internal static double Number(JObject value, string key) => JsonContract.Number(value[key]);
        internal static Vector3d Vector(JToken token) => new Vector3d(JsonContract.Number(token[0]), JsonContract.Number(token[1]), JsonContract.Number(token[2]));
    }

    public sealed class RuntimeConfiguration
    {
        public double SampleRateHz { get; }
        public double RenderHeadPredictionSeconds { get; }
        public double TriggerLockoutSeconds { get; }
        public int SampleQueueCapacity { get; }
        public int EventQueueCapacity { get; }
        public double LogFlushSeconds { get; }
        public double DiagnosticIntervalSeconds { get; }
        public double AimObservationIntervalSeconds { get; }
        public double AimMaximumGapSeconds { get; }
        internal RuntimeConfiguration(JObject value)
        {
            // Enforce scientific boundaries even if someone edits/re-hashes schemas.
            if ((string)value["trackingSource"] != "synthetic" || DevelopmentConfiguration.Number(value, "loggedPredictionSeconds") != 0)
                JsonContract.Fail("synthetic source and zero logged prediction are required");
            SampleRateHz = DevelopmentConfiguration.Number(value, "sampleRateHz");
            RenderHeadPredictionSeconds = DevelopmentConfiguration.Number(value, "renderHeadPredictionSeconds");
            TriggerLockoutSeconds = DevelopmentConfiguration.Number(value, "triggerLockoutSeconds");
            SampleQueueCapacity = (int)value["sampleQueueCapacity"];
            EventQueueCapacity = (int)value["eventQueueCapacity"];
            LogFlushSeconds = DevelopmentConfiguration.Number(value, "logFlushSeconds");
            DiagnosticIntervalSeconds = DevelopmentConfiguration.Number(value, "diagnosticIntervalSeconds");
            // Optional keys keep older machine configurations readable.
            AimObservationIntervalSeconds = (double?)value["aimObservationIntervalSeconds"] ?? 0.05;
            AimMaximumGapSeconds = (double?)value["aimMaximumGapSeconds"] ?? 0.25;
            if(!Double.IsFinite(AimObservationIntervalSeconds) || AimObservationIntervalSeconds<0.02 || AimObservationIntervalSeconds>1 ||
                !Double.IsFinite(AimMaximumGapSeconds) || AimMaximumGapSeconds<AimObservationIntervalSeconds || AimMaximumGapSeconds>2)
                JsonContract.Fail("Aim observation interval must be 0.02-1 s and maximum gap must be between the interval and 2 s");
        }
    }

    public sealed class RigConfiguration
    {
        public string RigId { get; }
        public string GeometryStatus => "synthetic_unmeasured";
        public ScreenPlane Display { get; }
        /// <summary>Assumed screen-bottom clearance, not a measured rig calibration.</summary>
        public double ScreenBottomHeightAboveFloorM { get; }
        public double VirtualFloorY => (Display.Origin + Display.U * (Display.Width * .5)).Y - ScreenBottomHeightAboveFloorM;
        public Vector3d HeadEyeOffsetM { get; }
        public Vector3d WeaponMuzzleOffsetM { get; }
        public Vector3d WeaponBoreLocalDirection { get; }
        public Quaterniond WeaponZero { get; }
        public string HeadSerial { get; }
        public string WeaponSerial { get; }
        public string CalibrationId { get; }
        private RigConfiguration(RigConfiguration source, Vector3d eye, Vector3d muzzle, Vector3d bore, string calibrationId)
        {
            RigId = source.RigId; Display = source.Display; ScreenBottomHeightAboveFloorM = source.ScreenBottomHeightAboveFloorM;
            HeadSerial = source.HeadSerial; WeaponSerial = source.WeaponSerial;
            if (!eye.IsFinite || !muzzle.IsFinite) JsonContract.Fail("participant offsets must be finite");
            if (!(Math.Abs(bore.Length - 1) <= 1e-9)) JsonContract.Fail("bore direction must be unit length");
            HeadEyeOffsetM = eye; WeaponMuzzleOffsetM = muzzle; WeaponBoreLocalDirection = bore;
            // A saved bore already includes the dashboard's correction (as in staging).
            WeaponZero = Quaterniond.Identity;
            CalibrationId = calibrationId;
        }
        /// <summary>Same screen and trackers with one participant's tracker-local offsets (metres).</summary>
        public RigConfiguration WithParticipantOffsets(Vector3d eye, Vector3d muzzle, Vector3d bore, string calibrationId)
            => new RigConfiguration(this, eye, muzzle, bore, calibrationId);
        internal RigConfiguration(JObject value)
        {
            RigId = (string)value["rigId"];
            if ((string)value["geometryStatus"] != GeometryStatus || (string)value["coordinateFrame"] != "unity_left_handed_m"
                || (string)value["calibration"]["status"] != "synthetic_only" || (string)value["calibration"]["rigId"] != RigId)
                JsonContract.Fail("unmeasured synthetic geometry and matching calibration rig ID are required");
            var display = value["display"];
            Vector3d origin = DevelopmentConfiguration.Vector(display["lowerLeftM"]);
            Vector3d horizontal = DevelopmentConfiguration.Vector(display["lowerRightM"]) - origin;
            Vector3d vertical = DevelopmentConfiguration.Vector(display["upperLeftM"]) - origin;
            Display = new ScreenPlane(origin, horizontal, vertical, horizontal.Length, vertical.Length);
            // Four feet is the shared development-room assumption. Older configs
            // remain readable; new staged configs record the value explicitly.
            // Preserve the floor used by older rig bundles that omitted this field.
            ScreenBottomHeightAboveFloorM = (double?)value["screenBottomHeightAboveFloorM"] ?? 1.2192;
            if (!Double.IsFinite(ScreenBottomHeightAboveFloorM) || ScreenBottomHeightAboveFloorM < .1 || ScreenBottomHeightAboveFloorM > 3)
                JsonContract.Fail("screen bottom height must be between 0.1 and 3 metres");
            HeadEyeOffsetM = DevelopmentConfiguration.Vector(value["headEyeOffsetM"]);
            WeaponMuzzleOffsetM = DevelopmentConfiguration.Vector(value["weaponMuzzleOffsetM"]);
            WeaponBoreLocalDirection = DevelopmentConfiguration.Vector(value["weaponBoreLocalDirection"]);
            if (Math.Abs(WeaponBoreLocalDirection.Length - 1) > 1e-9) JsonContract.Fail("bore direction must be unit length");
            JToken q = value["weaponZeroQuaternionXyzw"];
            double x = JsonContract.Number(q[0]), y = JsonContract.Number(q[1]), z = JsonContract.Number(q[2]), w = JsonContract.Number(q[3]);
            if (Math.Abs(Math.Sqrt(x * x + y * y + z * z + w * w) - 1) > 1e-9) JsonContract.Fail("weapon zero must be a unit quaternion");
            WeaponZero = new Quaterniond(x, y, z, w);
            HeadSerial = (string)value["trackerSerials"]["head"];
            WeaponSerial = (string)value["trackerSerials"]["weapon"];
            if (HeadSerial == WeaponSerial) JsonContract.Fail("head and weapon serials must differ");
            CalibrationId = (string)value["calibration"]["calibrationId"];
        }
    }

    public sealed class ScenarioConfiguration
    {
        public string ScenarioId { get; }
        public int Seed { get; }
        public double TargetDistanceM { get; }
        public double TargetRadiusM { get; }
        public double TargetSpeedMps { get; }
        public double TargetLifetimeSeconds { get; }
        public double SpawnIntervalSeconds { get; }
        public double SpawnWidthM { get; }
        public double SpawnHeightM { get; }
        public double FtHoldSeconds { get; }
        public string MtMotion { get; }
        public int ActiveTargetCount { get; }
        public int SpawnPositionCount { get; }
        public int PathSequenceLength { get; }
        internal ScenarioConfiguration(JObject value)
        {
            if ((bool?)value["provisionalDevelopmentValues"] != true) JsonContract.Fail("scenario values must be explicitly provisional");
            ScenarioId = (string)value["scenarioId"]; Seed = (int)value["seed"];
            TargetDistanceM = DevelopmentConfiguration.Number(value, "targetDistanceM");
            TargetRadiusM = DevelopmentConfiguration.Number(value, "targetRadiusM");
            TargetSpeedMps = DevelopmentConfiguration.Number(value, "targetSpeedMps");
            TargetLifetimeSeconds = DevelopmentConfiguration.Number(value, "targetLifetimeSeconds");
            SpawnIntervalSeconds = DevelopmentConfiguration.Number(value, "spawnIntervalSeconds");
            SpawnWidthM = DevelopmentConfiguration.Number(value, "spawnWidthM");
            SpawnHeightM = DevelopmentConfiguration.Number(value, "spawnHeightM");
            FtHoldSeconds = DevelopmentConfiguration.Number(value, "ftHoldSeconds");
            MtMotion = (string)value["mtMotion"];
            // Optional in older recorded configurations; current shared defaults are explicit.
            ActiveTargetCount = (int?)value["activeTargetCount"] ?? 30;
            SpawnPositionCount = (int?)value["spawnPositionCount"] ?? 50;
            PathSequenceLength = (int?)value["pathSequenceLength"] ?? 100000;
        }
    }

    public sealed class SessionConfiguration
    {
        public string SessionId { get; }
        public double BlockDurationSeconds { get; }
        public double PracticeDurationSeconds { get; }
        public double BreakDurationSeconds { get; }
        public IReadOnlyList<string> ConditionOrder { get; }
        public int BlockRepeats { get; }
        internal SessionConfiguration(JObject value)
        {
            if ((bool?)value["syntheticOnly"] != true || DevelopmentConfiguration.Number(value, "blockDurationSeconds") != 300)
                JsonContract.Fail("synthetic-only session with fixed 300-second blocks is required");
            SessionId = (string)value["sessionId"];
            BlockDurationSeconds = DevelopmentConfiguration.Number(value, "blockDurationSeconds");
            PracticeDurationSeconds = DevelopmentConfiguration.Number(value, "practiceDurationSeconds");
            BreakDurationSeconds = DevelopmentConfiguration.Number(value, "breakDurationSeconds");
            string[] order = value["conditionOrder"].Values<string>().ToArray();
            if (order.Length != 4 || !new HashSet<string>(order).SetEquals(new[] { "WE_MT", "NE_MT", "WE_FT", "NE_FT" }))
                JsonContract.Fail("condition order must contain each development condition once");
            ConditionOrder = Array.AsReadOnly(order);
            BlockRepeats = (int)value["blockRepeats"];
        }
    }

    /// <summary>
    /// Where the session's ELTS link sends lifecycle commands. Mock and Null
    /// never leave the process; Tcp opens a development socket to the turret
    /// listener. No kind authorizes energizing hardware.
    /// </summary>
    public enum EltsEndpointKind { Mock, Null, Tcp }

    public sealed class MachineConfiguration
    {
        public int ParticipantDisplayIndex { get; }
        public int OperatorDisplayIndex { get; }
        public string DataRoot { get; }
        public string EltsEndpoint { get; }
        public EltsEndpointKind EltsEndpointKind { get; }
        public string EltsTcpHost { get; } = "";
        public int EltsTcpPort { get; }
        public string WeaponTriggerSerial { get; }
        /// <summary>
        /// Keep recordings in the full project clone across Editor runs and rebuilt players.
        /// A standalone copied player uses its own installation directory instead.
        /// </summary>
        public string ResolveDataRoot(string installationDirectory)
            => Path.GetFullPath(Path.Combine(ProjectRoot(installationDirectory), DataRoot));
        /// <summary>
        /// Folder where the Calibration Environment saves participant calibrations,
        /// found the same way as <see cref="ResolveDataRoot"/>.
        /// </summary>
        public static string ResolveCalibrationProfiles(string installationDirectory)
            => Path.GetFullPath(Path.Combine(ProjectRoot(installationDirectory), "Calibration Environment", "profiles"));
        private static string ProjectRoot(string installationDirectory)
        {
            // A configured station keeps its writable data across extracted app versions.
            string home = Environment.GetEnvironmentVariable("ELTS_STATION_HOME");
            if (!String.IsNullOrWhiteSpace(home))
            {
                if (!Path.IsPathFullyQualified(home)) throw new ArgumentException("ELTS_STATION_HOME must be an absolute directory.");
                return Path.GetFullPath(home);
            }
            var installation = new DirectoryInfo(Path.GetFullPath(installationDirectory));
            for (var candidate = installation; candidate != null; candidate = candidate.Parent)
            {
                // Repository markers work for ordinary clones and Git worktrees alike.
                if (File.Exists(Path.Combine(candidate.FullName, "config", "toolchain.json")) &&
                    File.Exists(Path.Combine(candidate.FullName, "unity", "ProjectSettings", "ProjectVersion.txt")))
                    return candidate.FullName;
            }
            return installation.FullName;
        }
        internal MachineConfiguration(JObject value)
        {
            WeaponTriggerSerial = (string)value["weaponTriggerSerial"] ?? "";
            ParticipantDisplayIndex = (int)value["participantDisplayIndex"];
            OperatorDisplayIndex = (int)value["operatorDisplayIndex"];
            if (ParticipantDisplayIndex == OperatorDisplayIndex) JsonContract.Fail("display indices must differ");
            DataRoot = (string)value["dataRoot"];
            if (string.IsNullOrWhiteSpace(DataRoot) || Path.IsPathRooted(DataRoot) || DataRoot.IndexOfAny(new[] { ':', '\\' }) >= 0
                || DataRoot.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." || p.TrimEnd(' ', '.') != p
                    || Regex.IsMatch(p, "^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\\.|$)", RegexOptions.IgnoreCase)))
                JsonContract.Fail("data root must be a portable relative directory without traversal or reserved names");
            EltsEndpoint = (string)value["eltsEndpoint"];
            if (EltsEndpoint == "mock://elts") EltsEndpointKind = EltsEndpointKind.Mock;
            else if (EltsEndpoint == "null://elts") EltsEndpointKind = EltsEndpointKind.Null;
            else if (TryParseTcpEndpoint(EltsEndpoint, out string host, out int port))
            {
                EltsEndpointKind = EltsEndpointKind.Tcp;
                EltsTcpHost = host;
                EltsTcpPort = port;
            }
            else JsonContract.Fail("eltsEndpoint must be mock://elts, null://elts, or a development tcp://host:port endpoint");
        }

        // The development transport speaks lifecycle commands only; accepting a
        // TCP endpoint here does not enable poses, turret angles or LED commands.
        private static bool TryParseTcpEndpoint(string endpoint, out string host, out int port)
        {
            host = "";
            port = 0;
            var match = Regex.Match(endpoint, "^tcp://(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]{0,251}[A-Za-z0-9])?):(?<port>[0-9]{1,5})$", RegexOptions.CultureInvariant);
            if (!match.Success || !int.TryParse(match.Groups["port"].Value, out port) || port < 1 || port > 65535) return false;
            host = match.Groups["host"].Value;
            string[] labels = host.Split('.');
            bool ipv4 = labels.Length == 4;
            foreach (string label in labels)
            {
                if (label.Length < 1 || label.Length > 63 || label.StartsWith("-", StringComparison.Ordinal) || label.EndsWith("-", StringComparison.Ordinal)) return false;
                bool digitsOnly = true;
                foreach (char c in label)
                {
                    if (c >= '0' && c <= '9') continue;
                    if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '-') digitsOnly = false;
                    else return false;
                }
                // Numeric labels are valid only as canonical IPv4 octets.
                if (digitsOnly && (!ipv4 || (label.Length > 1 && label[0] == '0') || int.Parse(label) > 255)) return false;
            }
            return true;
        }
    }
}
