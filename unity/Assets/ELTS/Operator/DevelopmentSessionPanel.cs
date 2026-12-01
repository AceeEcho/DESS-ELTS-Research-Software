#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Elts.Clock;
using Elts.Config;
using Elts.Geometry;
using Elts.EltsLink;
using Elts.Logging;
using Elts.Scenario;
using Elts.Session;
using Elts.Tracking;
using UnityEngine;
using UnityEngine.UIElements;

namespace Elts.Operator
{
    /// <summary>
    /// Operator-only development workflow. The panel consumes immutable config
    /// and calls the pure session engine; recording and acquisition own their
    /// background work. Every displayed readiness substitution is synthetic.
    /// </summary>
    [DefaultExecutionOrder(-150)]
    public sealed partial class DevelopmentSessionPanel : MonoBehaviour
    {
        private const double ValidTrackingSeconds = 2;
        private const double MaximumSampleAgeSeconds = 0.25;
        private const long MinimumDiskBytes = 2L * 1024 * 1024 * 1024;
        private const string FixtureIdentity = "operator-synthetic-room-motion-v1";
        private const double FrameHitchSeconds = 1.0 / 30;
        private static readonly Vector3d HeadSwayM = new Vector3d(0.02,0.01,0);
        private static readonly Vector3d WeaponOffsetM = new Vector3d(0.15,-0.18,0.1);
        private static readonly Vector3d WeaponSwayM = new Vector3d(0.01,0.01,0);
        private const double HeadSwayHz = 0.3, WeaponSwayHz = 0.2, WeaponYawRadians = 0.02;
        private DevelopmentView view = null!;
        private UIDocument document = null!;
        private PanelSettings panelSettings = null!;
        private VisualElement root = null!;
        private SessionEngine? engine;
        private SessionRecordingAdapter? recording;
        private DevelopmentSessionAcquisition? acquisition;
        private ISharedClock? clock;
        private SessionEventSequence? sequence;
        private IEltsLink? eltsLink;
        private TrackerSender? trackerSimulation;
        private Task? trackerWorker;
        private string? trackerSimulatorPort;
        private string? trackerSimulatorLaunchError;
        private DevelopmentSessionScenario? scenario;
        private Task? operation;
        private string lastMessage = "", runId = "";
        private long diskFreeBytes;
        private double firstValidAt = -1;
        private bool setupPending, closing, destroyed;
        private bool quitInProgress, quitAllowed;
        private long frameHitches;
        private readonly Dictionary<string,Vector3d> visibleTargets = new Dictionary<string,Vector3d>();

        public SessionEngine? Engine => engine;
        public VisualElement PanelRoot => root;
        public bool IsBusy => operation != null || quitInProgress || removingDataset;
        public void SetDiagnosticRenderTarget(RenderTexture target) { panelSettings.targetTexture=target; }

        private void Awake()
        {
            view = GetComponent<DevelopmentView>();
            if(view == null || !view.Ready) { enabled=false; return; }
            panelSettings = ScriptableObject.CreateInstance<PanelSettings>();
            panelSettings.scaleMode = PanelScaleMode.ConstantPixelSize;
            panelSettings.sortingOrder = 20;
            panelSettings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("ELTS/SessionTheme");
            document = gameObject.AddComponent<UIDocument>();
            document.panelSettings = panelSettings;
            var template = Resources.Load<VisualTreeAsset>("ELTS/SessionPanel");
            if(template == null) throw new InvalidOperationException("Session panel asset is missing.");
            root = document.rootVisualElement;
            root.AddToClassList("session-document");
            root.pickingMode = PickingMode.Ignore;
            root.style.unityFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            template.CloneTree(root);
            Field("conditionOrder").value = String.Join(",", view.Configuration.Session.ConditionOrder);
            Bind("createSession", () => Begin(CreateSessionAsync));
            Bind("advance", () => { Act(AdvanceWithCalibration); dashboard?.FocusCurrentTask(); });
            Bind("startBlock", () => Act(() => engine!.StartBlock()));
            Bind("endBlock", () => Act(() => engine!.EndBlock()));
            Bind("fire", () => Act(() => scenario!.Fire(acquisition?.Snapshot?.Weapon.Pose,acquisition?.Snapshot?.Head.Pose)));
            Bind("abort", () => Act(() => engine!.Abort()));
            Bind("rerun", () => Begin(RerunAsync));
            Bind("syncMarker", () => Act(() => engine!.EmitProvisionalSyncMarker("operator-button")));
            Bind("viewTools", () => SetVisible(false));
            var neMode = root.Q<DropdownField>("neLinkMode");
            neMode.choices = new List<string> { "Idle", "Armed" };
            neMode.value = "Idle";
            Bind("reconnectLink", () => Act(() => {
                eltsLink?.SimulateReconnect();
                engine!.Abort("Operator link reconnect; explicit new attempt required.");
            }));
            InitializeCalibrationControls();
            InitializeDashboard();
            InitializeDesktop();
            InitializeViveTrigger();
            ConfigureTrackerSimulator();
            SetVisible(true);
            // The browser station reads engine state directly; its hidden workbench
            // must not rebuild labels and list presentation on every game frame.
            if(!SeparateAdministrator) RefreshLabels();
            Application.wantsToQuit += OnWantsToQuit;
        }

        public void SetVisible(bool visible)
        {
            if(!visible)desktop?.SetOpen(false);
            if(visible)view.ExitReplay();else view.DetachSession();
            view.SessionControlsVisible=visible;
            if(root != null) root.style.display=visible?DisplayStyle.Flex:DisplayStyle.None;
            dashboard?.SetVisible(visible);
        }
        private TextField Field(string name) => root.Q<TextField>(name);
        private void Bind(string name, Action action) => root.Q<Button>(name).clicked += action;
        private void Label(string name, string text) => root.Q<Label>(name).text=text;
        private void Act(Action action)
        {
            if(IsBusy || engine == null) return;
            try { action(); lastMessage=""; }
            catch(Exception exception) { lastMessage=exception.Message; }
            RefreshLabels();
        }
        private void Begin(Func<Task> action)
        {
            if(IsBusy) return;
            operation=RunOperation(action);
        }
        private async Task RunOperation(Func<Task> action)
        {
            try { await action(); }
            catch(Exception exception) { lastMessage=exception.Message; }
        }

        private Task CreateSessionAsync()
        {
            var mode = (DevelopmentNeLinkMode)Enum.Parse(typeof(DevelopmentNeLinkMode), root.Q<DropdownField>("neLinkMode").value);
            return CreateSessionAsync(Field("participant").value.Trim(), Field("conditionOrder").value.Split(',').Select(x => x.Trim()),
                root.Q<DropdownField>("inputSource").value == DesktopInputOption, mode);
        }

        private async Task CreateSessionAsync(string identifier, IEnumerable<string> order, bool desktopInput, DevelopmentNeLinkMode linkMode)
        {
            if(engine != null && engine.State != SessionState.SessionComplete
                && engine.State != SessionState.Aborted && engine.State != SessionState.Failed)
                throw new InvalidOperationException("Finish or abort the current session first.");
            var config=view.Configuration;
            usingDesktopInput=desktopInput;
            runId=LoggingRunDirectory.ValidateRunId(identifier);
            var plan=new SessionPlan(runId, order,
                allowDevelopmentOnlyDurationOverride:SeparateAdministrator);
            await CloseRecordingAsync();
            try
            {
                clock??=new SharedMonotonicClock();
                sequence=new SessionEventSequence();
                string dataRoot=StationDataRoot;
                datasetLease??=new ParticipantDataset(dataRoot);
                diskFreeBytes=await Task.Run(()=>new DriveInfo(Path.GetPathRoot(dataRoot)!).AvailableFreeSpace);
                if(diskFreeBytes<MinimumDiskBytes) throw new IOException("At least 2 GB free disk space is required.");
                // A packaged build identity maps to its complete revision in
                // build-info.json. Editor recordings explicitly lack that identity.
                string source=Application.isEditor?"editor-unversioned":"build-"+Application.version;
                var provenance=new SessionProvenance(Application.version,source,
                    config.EffectiveSha256,config.SourceRawSha256["scenario"],Hash(usingDesktopInput?(LiveTrackingActive?LiveSourceIdentity:DesktopTrackingSource.SourceIdentity):FixtureIdentity),true,clock.UtcStartupAnchor);
                var limits=new LoggingConfiguration(config.Runtime.SampleQueueCapacity,config.Runtime.EventQueueCapacity,
                    TimeSpan.FromSeconds(config.Runtime.LogFlushSeconds));
                recording=new SessionRecordingAdapter(dataRoot,provenance,limits);
                if(!await recording.ReserveAndStartAsync(runId)) throw new IOException("Cannot create recording in "+dataRoot+": "+recording.LastStartError);
                await SaveParticipantIdentityAsync();
                eltsLink = CreateConfiguredLink(config, clock);
                var linkOptions = new SessionEltsLinkOptions(linkMode, applicationVersion:Application.version);
                var sessionLink = new SessionEltsLinkAdapter(clock, sequence, recording, eltsLink, linkOptions);
                engine=new SessionEngine(clock,sequence,plan,
                    new SessionTiming(SeparateAdministrator?stationPracticeSeconds:config.Session.PracticeDurationSeconds,
                        SeparateAdministrator?stationBreakSeconds:config.Session.BreakDurationSeconds,true),
                    recording,sessionLink);
                trackerSimulation?.ObserveSession(engine);
                if(SeparateAdministrator)
                {
                    foreach(var duration in stationDurations)engine.SetDevelopmentDuration(duration.Key,duration.Value);
                    engine.SetDevelopmentPhaseDurations(stationPracticeSeconds,stationBreakSeconds);
                    stationSaveStatus="Recording continuously · first test not finished.";
                }
                if(engine.State == SessionState.Failed)throw new IOException(engine.Failure);
                StartScenario();
                RecordInputSource();
                StartAcquisition(config);
                firstValidAt=-1; setupPending=true; closing=false;
                ResetCalibration();
                lastMessage="Checking two seconds of synthetic tracking…";
            }
            catch
            {
                setupPending=false;closing=true;
                if(engine!=null) engine.Abort("Synthetic session setup failed.");
                await CloseRecordingAsync();
                throw;
            }
        }

        /// <summary>
        /// Builds the link the configured endpoint names. A TCP endpoint opens
        /// the development transport to the turret listener; mock and null stay
        /// in-process. No endpoint authorizes energizing hardware.
        /// </summary>
        private static IEltsLink CreateConfiguredLink(DevelopmentConfiguration config, ISharedClock clock)
        {
            switch (config.Machine.EltsEndpointKind)
            {
                case EltsEndpointKind.Tcp: return new TcpEltsLink(clock, config.Machine.EltsTcpHost, config.Machine.EltsTcpPort);
                case EltsEndpointKind.Null: return new NullEltsLink(clock);
                default: return new MockEltsLink(new SimulatedEltsController(clock));
            }
        }

        private static string LinkDescription(DevelopmentConfiguration config)
        {
            switch (config.Machine.EltsEndpointKind)
            {
                case EltsEndpointKind.Tcp: return "Live controller link tcp://" + config.Machine.EltsTcpHost + ":" + config.Machine.EltsTcpPort + " (development transport; lifecycle commands only)";
                case EltsEndpointKind.Null: return "Null controller link; no device connection";
                default: return "In-process mock controller; no device connection";
            }
        }

        private void StartAcquisition(DevelopmentConfiguration config)
        {
            if(usingDesktopInput)
            {
                desktopSource=new DesktopTrackingSource(clock!,config.Rig.HeadSerial,config.Rig.WeaponSerial,
                    TimeSpan.FromSeconds(MaximumSampleAgeSeconds));
                desktop!.Attach(desktopSource);
                acquisition=new DevelopmentSessionAcquisition(desktopSource,config.Runtime.SampleRateHz,recording!.TryLogSample);
                acquisition.Start();return;
            }
            var screen=config.Rig.Display;
            var head=screen.Origin+screen.U*(screen.Width*0.5)+screen.V*(screen.Height*0.5)-screen.Normal*2;
            var motion=new SyntheticMotionSettings(head,HeadSwayM,HeadSwayHz,
                head+WeaponOffsetM,WeaponSwayM,WeaponSwayHz,WeaponYawRadians,WeaponSwayHz);
            var settings=new SyntheticTrackingSettings(clock!,config.Scenario.Seed,config.Runtime.SampleRateHz,
                config.Rig.HeadSerial,config.Rig.WeaponSerial,TimeSpan.FromSeconds(config.Runtime.TriggerLockoutSeconds),motion:motion);
            acquisition=new DevelopmentSessionAcquisition(settings,recording!.TryLogSample);
            acquisition.Start();
        }

        private async Task RerunAsync()
        {
            if(engine == null || recording == null || !engine.CanRerun) return;
            await CloseRecordingAsync();
            if(!await recording.ReserveAndStartAsync(runId)) throw new IOException("The rerun recording could not be started.");
            await SaveParticipantIdentityAsync();
            engine.RerunCurrentBlock();
            StartScenario();
            RecordInputSource();
            StartAcquisition(view.Configuration);
            closing=false;
        }

        /// <summary>Replaces the scenario for a new or continued recording. Every instance
        /// must drive the view's hit feedback (spark, flinch, fall); create scenarios only here.</summary>
        private void StartScenario()
        {
            scenario=new DevelopmentSessionScenario(view.Configuration,clock!,engine!,recording!,sequence!,view.GameSettings,view,
                activeTargetCount:SeparateAdministrator?StationActiveTargetCount:null);
            scenario.TargetHit+=view.ShowTargetImpact;
        }

        private async Task CloseRecordingAsync()
        {
            desktop?.Detach();desktopSource=null;
            // Drop the transport so a turret listener never holds permission or
            // a connection from a closed recording. A later Send reconnects.
            if(eltsLink is IDisposable disposableLink) disposableLink.Dispose();
            // The IMU file must be closed before the summary hashes the run folder's files.
            StopHeadImu(recording?.RunDirectory);
            if(acquisition != null) { await acquisition.StopAsync(); acquisition=null; }
            if(recording != null && recording.IsOpen && !await recording.CloseAsync())
            {
                if(SeparateAdministrator)stationSaveStatus="SAVE FAILED: recording closure is incomplete; inspect retained files.";
                throw new IOException("Recording closure failed; retained files require inspection.");
            }
            bool closed=SeparateAdministrator && recording?.RunDirectory!=null &&
                File.Exists(Path.Combine(recording.RunDirectory,"session-summary.json"));
            if(SeparateAdministrator)await SyncCollectionRecording(closed);
            if(closed && engine!=null &&
                !stationSaveStatus.StartsWith("SAVE FAILED",StringComparison.Ordinal) &&
                (engine.State==SessionState.SessionComplete || engine.State==SessionState.Aborted))
                stationSaveStatus=collectionPendingDirectory.Length>0?"Recording closed. Open Data and refresh the index.":
                    "Recording finalized · all accepted data retained. Open Data to review or export.";
        }

        private void Update()
        {
            if(root == null) return;
            if(Time.unscaledDeltaTime>FrameHitchSeconds) frameHitches++;
            if(operation != null && operation.IsCompleted) operation=null;
            PollViveTrigger();
            if(engine != null && !IsBusy)
            {
                var pair=acquisition?.Snapshot;
                if(setupPending && engine.State==SessionState.Idle && pair.HasValue)
                {
                    long sampleAge=clock!.Now.Ticks-pair.Value.Head.Acquisition.Timestamp.Ticks;
                    if(pair.Value.Head.HasValidPose && pair.Value.Weapon.HasValidPose
                        && sampleAge>=0 && sampleAge<=MaximumSampleAgeSeconds*TimeSpan.TicksPerSecond)
                    {
                        if(firstValidAt<0) firstValidAt=clock!.Now.Elapsed.TotalSeconds;
                        if(clock!.Now.Elapsed.TotalSeconds-firstValidAt>=ValidTrackingSeconds)
                        {
                            // These are explicitly emulated prerequisites for
                            // synthetic mode. The core can never grant StudyReady.
                            var report=engine.StartSetup(new SessionReadinessInput {
                                TwoDisplays=true,SteamVrRunning=true,TrackersBoundAndValidForTwoSeconds=true,
                                ConfigurationHashesComputed=true,DiskFreeBytes=diskFreeBytes,
                                LogWriterAlive=recording!.WriterHealthy,WeLinkReachable=true });
                            setupPending=false;
                            lastMessage=report.SetupAccepted?"Synthetic checks passed. Continue to the calibration fixture wizard.":String.Join(" ",report.Failures);
                        }
                    }
                    else firstValidAt=-1;
                }
                if(acquisition?.Failure != null && engine.State != SessionState.Aborted && engine.State != SessionState.Failed)
                    engine.Abort("Synthetic acquisition failed: "+acquisition.Failure);
                try
                {
                    engine.Tick();
                    scenario?.Refresh(Time.unscaledDeltaTime,pair?.Head.Pose);
                    scenario?.ObserveAim(pair);
                }
                catch(Exception exception)
                {
                    lastMessage=exception.Message;
                    engine.Abort("Scenario or logging failure: "+exception.Message);
                }
                if(view.SessionControlsVisible)view.SetSessionFrame(LiveRenderHead(pair?.Head.Pose),pair?.Weapon.Pose,scenario?.Positions??visibleTargets,engine.CurrentActiveSeconds,scenario?.FixedPoses);
                if(SeparateAdministrator)
                {
                    try { SynchronizeTutorial();PresentTutorialInteraction(); }
                    catch(Exception exception){lastMessage=exception.Message;engine.Abort("Tutorial recording failure: "+exception.Message);}
                }
                if(!closing && (engine.State==SessionState.SessionComplete || engine.State==SessionState.Aborted || engine.State==SessionState.Failed))
                { setupPending=false; closing=true; Begin(CloseRecordingAsync); }
            }
            RefreshLabels();
            if(!SeparateAdministrator) desktop?.Tick(Time.unscaledDeltaTime);
        }

        private void RefreshLabels()
        {
            var config=view.Configuration;
            Label("configuration",config.Session.SessionId+" / "+config.Scenario.ScenarioId+"\nConfig "+config.EffectiveSha256.Substring(0,12)+" • 300 s blocks");
            Label("selfCheck","Emulated: displays and SteamVR. "+LinkDescription(config)+". Observed: synthetic poses, config, disk and writer. Study unavailable.");
            Label("recording",recording?.RunDirectory??"No recording open");
            Label("state",engine?.State.ToString()??"Idle");
            Label("countdown",engine==null?"No block running":(engine.CurrentCondition??"All conditions finished")+" • "+engine.RemainingSeconds.ToString("F1")+" s");
            Label("message",IsBusy?"Recording operation in progress…":(engine?.Failure??lastMessage));
            Label("tracking",view.TrackingStatus+"\n"+(acquisition?.ActualElapsedRateHz??0).ToString("F1")+" Hz observed • "+
                (recording?.DroppedSampleCount??0)+" dropped • "+(diskFreeBytes==0?"Disk check pending":(diskFreeBytes/(double)(1024*1024*1024)).ToString("F1")+" GB free")+
                "\nFrames over 33 ms: "+frameHitches+" • "+(scenario?.LastShot??"No shot"));
            root.Q<Button>("createSession").SetEnabled(!IsBusy && (engine==null || closing));
            Field("participant").SetEnabled(!IsBusy && (engine==null || closing));
            Field("conditionOrder").SetEnabled(!IsBusy && (engine==null || closing));
            root.Q<DropdownField>("inputSource").SetEnabled(!IsBusy && (engine==null || closing));
            root.Q<Button>("advance").SetEnabled(!IsBusy && engine?.CanAdvance==true);
            root.Q<Button>("startBlock").SetEnabled(!IsBusy && engine?.State==SessionState.BlockReady);
            root.Q<Button>("endBlock").SetEnabled(!IsBusy && engine?.State==SessionState.BlockRunning && engine.RemainingSeconds<=0);
            root.Q<Button>("fire").SetEnabled(!IsBusy && engine?.State==SessionState.BlockRunning);
            root.Q<Button>("abort").SetEnabled(!IsBusy && engine!=null && !closing);
            root.Q<Button>("rerun").SetEnabled(!IsBusy && engine?.CanRerun==true);
            root.Q<Button>("syncMarker").SetEnabled(!IsBusy && engine!=null && !closing);
            root.Q<DropdownField>("neLinkMode").SetEnabled(!IsBusy && (engine==null || closing));
            root.Q<Button>("reconnectLink").SetEnabled(!IsBusy && engine!=null && !closing);
            Label("linkStatus", "ELTS link " + config.Machine.EltsEndpoint + ": " + (eltsLink?.State.ToString()??"not created") +
                " • permission " + (eltsLink?.LedPermission==true?"true":"false") + ". D-10 pending." +
                (trackerSimulation == null ? "" : "\n"+trackerSimulation.Status));
            RefreshCalibrationControls();
            dashboard?.Refresh();
        }

        private static string Hash(string text)
        {
            using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-","").ToLowerInvariant();
        }
        private async void OnDestroy()
        {
            trackerSimulation?.RequestShutdown();
            if(destroyed) return;
            destroyed=true;
            viveTrigger?.Dispose();
            // The IMU handle belongs to the reader's SteamVR connection, so it goes first.
            StopHeadImu(recording?.RunDirectory);headImuStream?.Dispose();headImuStream=null;
            liveReader?.Dispose();liveReader=null;liveHealth?.Dispose();liveHealth=null;
            tutorialNarration?.Dispose();tutorialNarration=null;
            desktop?.Dispose();
            dashboard?.Dispose();
            Application.wantsToQuit -= OnWantsToQuit;
            StopTutorialForShutdown();
            try
            {
                if(operation!=null) await operation;
                if(removingDataset && collectionOperation!=null) await collectionOperation;
                engine?.Abort("application_shutdown");
                await CloseRecordingAsync();
            }
            catch(Exception exception) { Debug.LogError("ELTS_SESSION_CLOSE_FAIL "+exception.Message); }
            finally
            {
                if(collectionOperation!=null) await collectionOperation;
                datasetLease?.Dispose();
            }
            if(panelSettings!=null) Destroy(panelSettings);
        }
        private bool OnWantsToQuit()
        {
            trackerSimulation?.RequestShutdown();
            if(quitAllowed || (acquisition==null && recording?.IsOpen!=true && operation==null && !removingDataset &&
                trackerWorker?.IsCompleted!=false)) return true;
            if(!quitInProgress) FlushBeforeQuit();
            return false;
        }
        private async void FlushBeforeQuit()
        {
            quitInProgress=true;
            StopTutorialForShutdown();
            try
            {
                if(operation!=null) await operation;
                if(removingDataset && collectionOperation!=null) await collectionOperation;
                engine?.Abort("application_shutdown");
                await CloseRecordingAsync();
                if (trackerWorker != null) await Task.WhenAny(trackerWorker, Task.Delay(200));
                quitAllowed=true;
                Application.Quit();
            }
            catch(Exception exception)
            {
                // Keep the operator UI available if a producer cannot stop or
                // a recording cannot close; do not silently discard the failure.
                lastMessage="Shutdown incomplete: "+exception.Message;
                quitInProgress=false;
            }
        }
        private void StopTutorialForShutdown()
        {
            tutorialNarration?.Stop();
            // Stop/disarm first, then always attempt raw-recording closure even
            // if the demonstration's final acknowledgement could not be logged.
            try { tutorialDemo?.Stop(); }
            catch(Exception exception) { Debug.LogError("ELTS_TUTORIAL_STOP_FAIL "+exception.Message); }
        }

        private void ConfigureTrackerSimulator()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            // Tests inject their own peer. The GUI development player tries the verified simulator on COM4.
            if (Application.isEditor || !Debug.isDebugBuild) return;
            try
            {
                var port = WindowsTrackerSimulatorTransport.ReadSelectedPort(
                    Environment.GetCommandLineArgs(), useDefault: !Application.isBatchMode);
                if (port == null) return;
                UseTrackerSimulator(new WindowsTrackerSimulatorTransport(port));
                trackerSimulatorPort = port;
                Debug.Log("ELTS USB tracker simulator requested on " + port);
            }
            catch (ArgumentException error)
            {
                trackerSimulatorLaunchError = "USB tracker simulator disabled. " + error.Message;
                Debug.LogWarning(trackerSimulatorLaunchError);
            }
#endif
        }

        internal void UseTrackerSimulator(ITrackerByteTransport transport)
        {
            if (trackerSimulation != null || engine != null || destroyed || quitInProgress)
                throw new InvalidOperationException("Attach the tracker simulator before creating a session.");
            clock ??= new SharedMonotonicClock();
            var sender = new TrackerSender(clock, transport);
            trackerSimulation = sender;
            trackerWorker = Task.Run(async () =>
            {
                while (sender.Pump()) await Task.Delay(5).ConfigureAwait(false);
            });
        }

        internal string? TrackerSimulationStatus => trackerSimulation?.Status;
        internal string? TrackerSimulatorDisplay => trackerSimulatorLaunchError ??
            (trackerSimulatorPort == null ? null : "USB tracker · " + trackerSimulatorPort + " · " + TrackerSimulationStatus);
    }
}
