using System;
using System.IO;
using NLog;
using SentisTests.Core;
using SentisTests.Scenarios;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Plugins;
using Torch.API.Session;
using Torch.Managers.PatchManager;
using Torch.Session;

namespace SentisTests
{
    /// <summary>
    /// Live integration-test harness: runs scenarios (game-thread coroutines) against the running
    /// server, driving real game systems (spawning, projectors, welders, physics) and asserting
    /// outcomes. Control: /test list|run|stop|status|results  or AutoRun in SentisTests.cfg.
    /// </summary>
    public class SentisTestsPlugin : TorchPluginBase, IWpfPlugin
    {
        private System.Windows.Controls.UserControl _control;

        /// <summary>The plugin's tab in Torch (Debug/CrashControl).</summary>
        public System.Windows.Controls.UserControl GetControl() => _control ?? (_control = new Debug.CrashControl());

        public static readonly Logger Log = LogManager.GetCurrentClassLogger();

        private static Persistent<MainConfig> _config;
        private static PatchManager _patchManager;

        /// <summary>The EventTimer switch from the plugin's page: on puts its patches in now (once), off stops its lines.</summary>
        public static void SetEventTimerLogs(bool on)
        {
            if (Config == null) return;
            Config.EventTimerLogs = on;
            _config.Save();
            if (on && !EventTimer.Installed && _patchManager != null)
            {
                EventTimer.Install(_patchManager);
                TimeFactionHandlers();
            }
        }

        private static void TimeFactionHandlers()
        {
            if (!EventTimer.Installed || Sandbox.Game.World.MySession.Static == null) return;
            // who handles a faction change (a wolf joining its faction took 30 ms of a frame)
            try
            {
                var factions = Sandbox.Game.World.MySession.Static.Factions;
                var field = typeof(Sandbox.Game.Multiplayer.MyFactionCollection).GetField("FactionStateChanged",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                EventTimer.TimeHandlers(field?.GetValue(factions) as Delegate);
            }
            catch (Exception e) { Log.Warn(e, "timing the faction change handlers failed"); }
        }
        public static MainConfig Config => _config?.Data;
        public static ITorchBase TorchInstance { get; private set; }

        private TorchSessionManager _sessionManager;
        private DateTime _autoRunEarliest = DateTime.MaxValue;

        // A patch manager commit also commits every pattern other plugins have registered and not yet committed. Torch
        // itself commits only once the game is created (GameStateChanged Created: "all important static ctors have
        // run"). Committed from Init, before that, BlockLimiter's pattern on MyCubeBuilder.SpawnStaticGrid prepared the
        // method, ran MyCubeBuilder's static constructor before the object builder types were registered (it threw in
        // MyDefinitionId.Parse, and a failed static constructor stays failed), and the world never loaded (05.12.2026).
        private static void InstallPatchesWhenGameCreated(ITorchBase torch)
        {
            if (torch.GameState >= TorchGameState.Created && torch.GameState < TorchGameState.Unloading)
            {
                InstallPatches(torch);
                return;
            }
            TorchGameStateChangedDel handler = null;
            handler = (game, state) =>
            {
                if (state != TorchGameState.Created) return;
                torch.GameStateChanged -= handler;
                InstallPatches(torch);
            };
            torch.GameStateChanged += handler;
        }

        private static void InstallPatches(ITorchBase torch)
        {
            var patches = torch.Managers.GetManager<PatchManager>();
            // first: a fatal exception from here on leaves a full dump
            CrashDump.Install(patches);
            try
            {
                FrameProbe.Install(patches);
                if (Config?.EventTimerLogs == true && !EventTimer.Installed) EventTimer.Install(patches);
            }
            catch (Exception e)
            {
                Log.Error(e, "FrameProbe install failed; sim-work metrics disabled");
            }
            try
            {
                Game.FakeClients.Install(patches);
                Game.FrameLoad.Install(patches);
            }
            catch (Exception e)
            {
                Log.Error(e, "FakeClients install failed; replication scenarios disabled");
            }
        }

        public override void Init(ITorchBase torch)
        {
            TorchInstance = torch;
            // the patches that commit at once (CrashDump, FrameProbe, EventTimer, FakeClients, FrameLoad) wait for the game to be created
            InstallPatchesWhenGameCreated(torch);
            try
            {
                _config = Persistent<MainConfig>.Load(Path.Combine(StoragePath, "SentisTests.cfg"));
                Scenarios.ConfigOverride.RestoreFile = Path.Combine(StoragePath, "SentisTests.config-restore.txt");
                ResolveReportDirectory();

                ScenarioRegistry.Register(SmokeScenario.ScenarioName, () => new SmokeScenario());
                ScenarioRegistry.Register(TriadaPbScenario.ScenarioName, () => new TriadaPbScenario());
                ScenarioRegistry.Register(TriadaMissileScenario.ScenarioName, () => new TriadaMissileScenario());
                ScenarioRegistry.Register(PlayerStoreRaceScenario.ScenarioName, () => new PlayerStoreRaceScenario());
                ScenarioRegistry.Register(FatalExceptionScenario.ScenarioName, () => new FatalExceptionScenario());
                ScenarioRegistry.Register(BotRadiationScenario.ScenarioName, () => new BotRadiationScenario());
                ScenarioRegistry.Register(BotRefuelScenario.ScenarioName, () => new BotRefuelScenario());
                ScenarioRegistry.Register(BotPitScenario.ScenarioName, () => new BotPitScenario());
                ScenarioRegistry.Register(BotPitScenario.ClosedName, () => new BotPitScenario(closed: true));
                ScenarioRegistry.Register(BotPitScenario.FarName, () => new BotPitScenario(far: true));
                ScenarioRegistry.Register(BotPitScenario.OldSiteName, () => new BotPitScenario(oldSite: true));
                ScenarioRegistry.Register(AiLoadScenario.ScenarioName, () => new AiLoadScenario());
                ScenarioRegistry.Register(AiVoxelClashScenario.ScenarioName, () => new AiVoxelClashScenario());
                ScenarioRegistry.Register(BotCliffScenario.ScenarioName, () => new BotCliffScenario());
                ScenarioRegistry.Register(BotCliffScenario.WithHydrogenName, () => new BotCliffScenario(withHydrogen: true));
                ScenarioRegistry.Register(BotSeatFinishScenario.ScenarioName, () => new BotSeatFinishScenario());
                ScenarioRegistry.Register(BotNoDuplicateScenario.ScenarioName, () => new BotNoDuplicateScenario());
                ScenarioRegistry.Register(BotSpareBlockScenario.ScenarioName, () => new BotSpareBlockScenario());
                ScenarioRegistry.Register(BotMoveApartScenario.ScenarioName, () => new BotMoveApartScenario());
                ScenarioRegistry.Register(AiStatusUiScenario.ScenarioName, () => new AiStatusUiScenario());
                ScenarioRegistry.Register(TurretProbeScenario.ScenarioName, () => new TurretProbeScenario());
                ScenarioRegistry.Register(TurretWatchScenario.ScenarioName, () => new TurretWatchScenario());
                ScenarioRegistry.Register(TurretWolfScenario.ScenarioName, () => new TurretWolfScenario());
                ScenarioRegistry.Register(TurretWolfScenario.IdleName, () => new TurretWolfScenario(true));
                ScenarioRegistry.Register(TurretWolvesScenario.ScenarioName, () => new TurretWolvesScenario());
                ScenarioRegistry.Register(WolfTargetsScenario.ScenarioName, () => new WolfTargetsScenario());
                ScenarioRegistry.Register(SafeZoneContentsScenario.ScenarioName, () => new SafeZoneContentsScenario());
                ScenarioRegistry.Register(GameLogicProbeScenario.ScenarioName, () => new GameLogicProbeScenario());
                ScenarioRegistry.Register(CharacterProbeScenario.ScenarioName, () => new CharacterProbeScenario());
                ScenarioRegistry.Register(ParallelPasteScenario.ScenarioName, () => new ParallelPasteScenario());
                ScenarioRegistry.Register(WeaponCoreCensusScenario.ScenarioName, () => new WeaponCoreCensusScenario());
                ScenarioRegistry.Register(WcClustersScenario.ScenarioName, () => new WcClustersScenario());
                ScenarioRegistry.Register(WcWeaponsScenario.ScenarioName, () => new WcWeaponsScenario());
                ScenarioRegistry.Register(VirtualRepDamageScenario.ScenarioName, () => new VirtualRepDamageScenario());
                ScenarioRegistry.Register(AdventuresRandomNpcScenario.ScenarioName, () => new AdventuresRandomNpcScenario());
                ScenarioRegistry.Register(AdventuresSectorScenario.ScenarioName, () => new AdventuresSectorScenario());
                ScenarioRegistry.Register(AnomalyEventsScenario.ScenarioName, () => new AnomalyEventsScenario());
                ScenarioRegistry.Register(PbScriptLoadScenario.IimName, PbScriptLoadScenario.Iim);
                ScenarioRegistry.Register(PbScriptLoadScenario.IimWatchName, PbScriptLoadScenario.IimWatch);
                ScenarioRegistry.Register(PbSaveOffThreadScenario.ScenarioName, () => new PbSaveOffThreadScenario());
                ScenarioRegistry.Register(WreckRestoreScenario.ScenarioName, () => new WreckRestoreScenario());
                ScenarioRegistry.Register(GroundProbeScenario.ScenarioName, () => new GroundProbeScenario());
                ScenarioRegistry.Register(TerrainRestoreScenario.ScenarioName, () => new TerrainRestoreScenario());
                ScenarioRegistry.Register(ProjectorWeldScenario.ScenarioName, () => new ProjectorWeldScenario());
                ScenarioRegistry.Register(MultigridProjectorWeldScenario.ScenarioName,
                    () => new MultigridProjectorWeldScenario(), Integrations.MultigridProjector);
                ScenarioRegistry.Register(MultigridProjectorTrustScenario.ScenarioName,
                    () => new MultigridProjectorTrustScenario(), Integrations.MultigridProjector, Integrations.Anticheat);
                ScenarioRegistry.Register(MultigridProjectorClustersScenario.ScenarioName,
                    () => new MultigridProjectorClustersScenario(), Integrations.MultigridProjector);
                ScenarioRegistry.Register(FrozenRadiusWeldScenario.ScenarioName, () => new FrozenRadiusWeldScenario());
                ScenarioRegistry.Register(WelderPerfScenario.ScenarioName, () => new WelderPerfScenario());
                ScenarioRegistry.Register(PowerRecomputePaceScenario.ScenarioName, () => new PowerRecomputePaceScenario());
                ScenarioRegistry.Register(WelderPerfScenario.DetachScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.DetachScenarioName, inZone: false, dynamicPlatform: true, detach: true));
                ScenarioRegistry.Register(WelderSpreadScenario.ScenarioName, () => new WelderSpreadScenario());
                ScenarioRegistry.Register(WelderIdleScenario.ScenarioName, () => new WelderIdleScenario());
                ScenarioRegistry.Register(ToolOffsetScenario.ScenarioName, () => new ToolOffsetScenario());
                ScenarioRegistry.Register(PistonProjectionScenario.ScenarioName, () => new PistonProjectionScenario());
                ScenarioRegistry.Register(AssemblerPullProbeScenario.ScenarioName, () => new AssemblerPullProbeScenario());
                ScenarioRegistry.Register(ConstructionModelShapesScenario.ScenarioName, () => new ConstructionModelShapesScenario());
                ScenarioRegistry.Register(ConveyorReachScenario.ScenarioName, () => new ConveyorReachScenario());
                ScenarioRegistry.Register(DrillPrintProbeScenario.ScenarioName, () => new DrillPrintProbeScenario());
                ScenarioRegistry.Register(ConveyorRecomputeScenario.ScenarioName, () => new ConveyorRecomputeScenario());
                ScenarioRegistry.Register(ClusterStuckUpdateScenario.ScenarioName, () => new ClusterStuckUpdateScenario());
                ScenarioRegistry.Register(RigShakeScenario.ScenarioName, () => new RigShakeScenario());
                ScenarioRegistry.Register(OwnershipMissingBlockScenario.ScenarioName, () => new OwnershipMissingBlockScenario());
                ScenarioRegistry.Register(AiTaskSplitScenario.ScenarioName, () => new AiTaskSplitScenario());
                ScenarioRegistry.Register(ComponentListRaceScenario.ScenarioName, () => new ComponentListRaceScenario());
                ScenarioRegistry.Register(RecastRaceScenario.ScenarioName, () => new RecastRaceScenario());
                ScenarioRegistry.Register(GasWeldRefreshScenario.ScenarioName, () => new GasWeldRefreshScenario());
                ScenarioRegistry.Register(DoorProbeScenario.ScenarioName, () => new DoorProbeScenario());
                ScenarioRegistry.Register(DockedDoorScenario.ScenarioName, () => new DockedDoorScenario());
                ScenarioRegistry.Register(DockedDoorScenario.TouchName, () => new DockedDoorScenario(touch: true));
                ScenarioRegistry.Register(DockedDoorScenario.TouchSafeZoneName, () => new DockedDoorScenario(safeZone: true));
                ScenarioRegistry.Register(CharacterImpactScenario.ScenarioName, () => new CharacterImpactScenario());
                ScenarioRegistry.Register(PhysicsClusterTimingScenario.ScenarioName, () => new PhysicsClusterTimingScenario());
                ScenarioRegistry.Register(PhysicsGuardScenario.ScenarioName, () => new PhysicsGuardScenario());
                ScenarioRegistry.Register(PhysicsCalibrationScenario.ScenarioName, () => new PhysicsCalibrationScenario());
                ScenarioRegistry.Register(PhysicsToolsScenario.ScenarioName, () => new PhysicsToolsScenario());
                ScenarioRegistry.Register(PhysicsDrillLiveScenario.ScenarioName, () => new PhysicsDrillLiveScenario());
                ScenarioRegistry.Register(ClientModWhitelistScenario.ScenarioName, () => new ClientModWhitelistScenario());
                ScenarioRegistry.Register(PhysicsShareScenario.ScenarioName, () => new PhysicsShareScenario());
                ScenarioRegistry.Register(PhysicsShipProbeScenario.ScenarioName, () => new PhysicsShipProbeScenario());
                ScenarioRegistry.Register(PhysicsExplainScenario.ScenarioName, () => new PhysicsExplainScenario());
                ScenarioRegistry.Register(PhysicsNeighboursScenario.ScenarioName, () => new PhysicsNeighboursScenario());
                ScenarioRegistry.Register(PhysicsMechanismsScenario.ScenarioName, () => new PhysicsMechanismsScenario());
                ScenarioRegistry.Register(PhysicsMechanismsScenario.SticksScenarioName, () => new PhysicsMechanismsScenario(sticks: true));
                ScenarioRegistry.Register(AsteroidResendScenario.AsteroidName, () => new AsteroidResendScenario(false));
                ScenarioRegistry.Register(AsteroidResendScenario.GridName, () => new AsteroidResendScenario(true));
                ScenarioRegistry.Register(DrillDockScenario.ScenarioName, () => new DrillDockScenario());
                ScenarioRegistry.Register(ShuttleFlightScenario.ScenarioName, () => new ShuttleFlightScenario());
                ScenarioRegistry.Register(ShuttleFlightScenario.OrbitName, () => new ShuttleFlightScenario(ShuttleFlightScenario.OrbitName));
                ScenarioRegistry.Register(BotShuttleScenario.ScenarioName, () => new BotShuttleScenario());
                ScenarioRegistry.Register(ConnectorConnectableScenario.ScenarioName, () => new ConnectorConnectableScenario());
                ScenarioRegistry.Register(MergeNpcClaimScenario.ScenarioName, () => new MergeNpcClaimScenario());
                ScenarioRegistry.Register(DrillDockScenario.MineName, () => new DrillDockScenario(DrillDockScenario.MineName));
                ScenarioRegistry.Register(DrillDockScenario.OreName, () => new DrillDockScenario(DrillDockScenario.OreName));
                ScenarioRegistry.Register(DrillDockLineScenario.ScenarioName, () => new DrillDockLineScenario());
                ScenarioRegistry.Register(BotDrillFlyScenario.ScenarioName, () => new BotDrillFlyScenario());
                ScenarioRegistry.Register(DrillStateScenario.ScenarioName, () => new DrillStateScenario());
                ScenarioRegistry.Register(WelderPerfScenario.ZoneScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.ZoneScenarioName, inZone: true, dynamicPlatform: false));
                ScenarioRegistry.Register(WelderPerfScenario.ZoneDynamicScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.ZoneDynamicScenarioName, inZone: true, dynamicPlatform: true));
                ScenarioRegistry.Register(WelderPerfScenario.ZoneDynamicUnprobedScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.ZoneDynamicUnprobedScenarioName, inZone: true, dynamicPlatform: true, probe: false));
                ScenarioRegistry.Register(WelderPerfScenario.DynamicScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.DynamicScenarioName, inZone: false, dynamicPlatform: true));
                ScenarioRegistry.Register(WelderPerfScenario.ZoneDynamicGameScenarioName,
                    () => new WelderPerfScenario(WelderPerfScenario.ZoneDynamicGameScenarioName, inZone: true, dynamicPlatform: true, probe: false, gameTracking: true));
                ScenarioRegistry.Register(RefineryPerfScenario.ScenarioName, () => new RefineryPerfScenario());
                ScenarioRegistry.Register(RefineryPerfScenario.BusyScenarioName, () => new RefineryPerfScenario(busy: true));
                ScenarioRegistry.Register(RefineryPerfScenario.SpreadScenarioName, () => new RefineryPerfScenario(spread: true));
                ScenarioRegistry.Register(DrillPerfScenario.ScenarioName, () => new DrillPerfScenario());
                ScenarioRegistry.Register(DrillPerfScenario.SpreadScenarioName, () => new DrillPerfScenario(spread: true));
                ScenarioRegistry.Register(WheelPerfScenario.ScenarioName, () => new WheelPerfScenario());
                ScenarioRegistry.Register(WheelPerfScenario.ScenarioName64, () => new WheelPerfScenario(64));
                ScenarioRegistry.Register(WheelPerfScenario.FallScenarioName, () => new WheelPerfScenario(32, fast: true));
                ScenarioRegistry.Register(WheelPerfScenario.FallLagScenarioName, () => new WheelPerfScenario(32, lag: true));
                ScenarioRegistry.Register(WheelPerfScenario.SmallScenarioName, () => new WheelPerfScenario(32, rover: "SmallSuspension1x1"));
                ScenarioRegistry.Register(WheelPerfScenario.SmallLagScenarioName, () => new WheelPerfScenario(32, lag: true, rover: "SmallSuspension1x1"));
                ScenarioRegistry.Register(WheelPerfScenario.Small3ScenarioName, () => new WheelPerfScenario(32, rover: "SmallSuspension3x3"));
                ScenarioRegistry.Register(WheelPerfScenario.Small3LagScenarioName, () => new WheelPerfScenario(32, lag: true, rover: "SmallSuspension3x3"));
                ScenarioRegistry.Register(WheelPerfScenario.RestoreScenarioName, () => new WheelPerfScenario(16, restore: true));
                ScenarioRegistry.Register(WheelPerfScenario.ParkedScenarioName, () => new WheelPerfScenario(64, parked: true));
                ScenarioRegistry.Register(WheelPerfScenario.DetachScenarioName, () => new WheelPerfScenario(1, detach: true));
                ScenarioRegistry.Register(GearProbeScenario.ScenarioName, () => new GearProbeScenario());
                ScenarioRegistry.Register(FreezerPhysicsScenario.ScenarioName, () => new FreezerPhysicsScenario());
                ScenarioRegistry.Register(FreezerRexScenario.ScenarioName, () => new FreezerRexScenario());
                ScenarioRegistry.Register(FixShipPuffyScenario.ScenarioName, () => new FixShipPuffyScenario());
                ScenarioRegistry.Register(TorpedoRefillScenario.ScenarioName, () => new TorpedoRefillScenario());
                ScenarioRegistry.Register(ProjectionTwinsScenario.ScenarioName, () => new ProjectionTwinsScenario());
                ScenarioRegistry.Register(ProjectionMotionScenario.ScenarioName, () => new ProjectionMotionScenario());
                ScenarioRegistry.Register(FreezerRexScenario.InvulnerableName, () => new FreezerRexScenario(invulnerable: true));
                ScenarioRegistry.Register(FreezerRexScenario.DockedName, () => new FreezerRexScenario(docked: true));
                ScenarioRegistry.Register(FreezerRexScenario.SeedName, () => new FreezerRexScenario(mode: FreezerRexScenario.Mode.Seed));
                ScenarioRegistry.Register(FreezerRexScenario.ReleaseName, () => new FreezerRexScenario(mode: FreezerRexScenario.Mode.Release));
                ScenarioRegistry.Register(FreezerRexScenario.ReleaseUnarmedName, () => new FreezerRexScenario(mode: FreezerRexScenario.Mode.Release, unarmed: true));
                ScenarioRegistry.Register(FreezerRexScenario.ReleaseVulnerableName, () => new FreezerRexScenario(mode: FreezerRexScenario.Mode.Release, vulnerable: true));
                ScenarioRegistry.Register(RoverThawScenario.ScenarioName, () => new RoverThawScenario());
                ScenarioRegistry.Register(RoverSpawnProbeScenario.ScenarioName, () => new RoverSpawnProbeScenario());
                ScenarioRegistry.Register(ChatReachScenario.ScenarioName, () => new ChatReachScenario());
                ScenarioRegistry.Register(ChatBridgeDupScenario.ScenarioName, () => new ChatBridgeDupScenario());
                ScenarioRegistry.Register(SafeZoneListScenario.ScenarioName, () => new SafeZoneListScenario());
                ScenarioRegistry.Register(JumpFreezeScenario.ScenarioName, () => new JumpFreezeScenario());
                ScenarioRegistry.Register(PhysicsResumeScenario.ScenarioName, () => new PhysicsResumeScenario());
                ScenarioRegistry.Register(UnsteppedBlocksScenario.ScenarioName, () => new UnsteppedBlocksScenario());
                ScenarioRegistry.Register(PowerSwitchScenario.ScenarioName, () => new PowerSwitchScenario());
                ScenarioRegistry.Register(PanelServerScenario.ScenarioName, () => new PanelServerScenario());
                ScenarioRegistry.Register(PbSaveThreadScenario.ScenarioName, () => new PbSaveThreadScenario());
                ScenarioRegistry.Register(PbSaveFrozenScenario.ScenarioName, () => new PbSaveFrozenScenario());
                ScenarioRegistry.Register(VoxelBlockingProbeScenario.ScenarioName, () => new VoxelBlockingProbeScenario());
                ScenarioRegistry.Register(TopGridsPlayersScenario.ScenarioName, () => new TopGridsPlayersScenario());
                ScenarioRegistry.Register(TopGridsPlayersOpenScenario.ScenarioName, () => new TopGridsPlayersOpenScenario());
                ScenarioRegistry.Register(ClusterTwinsScenario.Production, () => new ClusterTwinsScenario(ClusterTwinsScenario.Production, () => new ProductionScenario(), 8, new VRageMath.Vector3D(0, 0, 150000), 420));
                ScenarioRegistry.Register(ClusterTwinsScenario.Toggle, () => new ClusterTwinsScenario(ClusterTwinsScenario.Toggle, () => new ProductionScenario(), 8, new VRageMath.Vector3D(0, 0, 150000), 420, toggleSeconds: 3));
                ScenarioRegistry.Register("cluster_twins_warheads", () => new ClusterTwinsScenario("cluster_twins_warheads", () => new WarheadMassScenario(all: false), 3, new VRageMath.Vector3D(0, 0, 150000), 420));
                ScenarioRegistry.Register("cluster_twins_chain", () => new ClusterTwinsScenario("cluster_twins_chain", () => new WarheadChainScenario(), 6, new VRageMath.Vector3D(0, 0, 150000), 300));
                ScenarioRegistry.Register(ClusterTwinsScenario.Weld, () => new ClusterTwinsScenario(ClusterTwinsScenario.Weld, () => new ProjectorWeldScenario(), 6, new VRageMath.Vector3D(0, 0, 150000), 600));
                ScenarioRegistry.Register(FallThroughTunnelScenario.ScenarioName, () => new FallThroughTunnelScenario());
                ScenarioRegistry.Register(OfflineCharacterScenario.ScenarioName, () => new OfflineCharacterScenario());
                ScenarioRegistry.Register(AnomalyZoneScenario.ScenarioName, () => new AnomalyZoneScenario());
                ScenarioRegistry.Register(AnomalyRewardsScenario.ScenarioName, () => new AnomalyRewardsScenario());
                ScenarioRegistry.Register(AnomalyGpsScenario.ScenarioName, () => new AnomalyGpsScenario());
                ScenarioRegistry.Register(AnomalySafeZoneScenario.ScenarioName, () => new AnomalySafeZoneScenario());
                ScenarioRegistry.Register(AnomalyCenterScenario.ScenarioName, () => new AnomalyCenterScenario());
                ScenarioRegistry.Register(SafeZoneWatchScenario.ScenarioName, () => new SafeZoneWatchScenario());
                ScenarioRegistry.Register(FreezerStressScenario.ScenarioName, () => new FreezerStressScenario());
                ScenarioRegistry.Register(FreezerStressScenario.ProfileScenarioName, () => new FreezerStressScenario(profile: true));
                ScenarioRegistry.Register(GrinderPerfScenario.ScenarioName, () => new GrinderPerfScenario());
                ScenarioRegistry.Register(GrinderPerfScenario.SpreadScenarioName, () => new GrinderPerfScenario(spread: true));
                ScenarioRegistry.Register(ThrustPerfScenario.IonScenarioName, () => new ThrustPerfScenario(atmospheric: false));
                ScenarioRegistry.Register(ThrustPerfScenario.AtmoScenarioName, () => new ThrustPerfScenario(atmospheric: true));
                ScenarioRegistry.Register(ThrustPerfScenario.CrashScenarioName, () => new ThrustPerfScenario(atmospheric: true, crash: true));
                ScenarioRegistry.Register(GasPerfScenario.ScenarioName, () => new GasPerfScenario());
                ScenarioRegistry.Register(PbPerfScenario.ScenarioName, () => new PbPerfScenario());
                ScenarioRegistry.Register(VoxelStreamScenario.ScenarioName, () => new VoxelStreamScenario());
                ScenarioRegistry.Register(VoxelCacheResendScenario.ScenarioName, () => new VoxelCacheResendScenario());
                ScenarioRegistry.Register(PeakEventsScenario.ScenarioName, () => new PeakEventsScenario());
                ScenarioRegistry.Register(GridStreamScenario.ScenarioName, () => new GridStreamScenario());
                ScenarioRegistry.Register(CharacterPerfScenario.ScenarioName, () => new CharacterPerfScenario());
                ScenarioRegistry.Register(PlanetFlightScenario.ScenarioName, () => new PlanetFlightScenario());
                ScenarioRegistry.Register(PlanetReorderScenario.ScenarioName, () => new PlanetReorderScenario());
                ScenarioRegistry.Register(FreezerMovingPilotScenario.ScenarioName, () => new FreezerMovingPilotScenario());
                ScenarioRegistry.Register(ThawFallScenario.ScenarioName, () => new ThawFallScenario());
                ScenarioRegistry.Register(ThawFallScenario.FarScenarioName, () => new ThawFallScenario(far: true));
                ScenarioRegistry.Register(ThawFallScenario.NoSectorScenarioName, () => new ThawFallScenario(noSector: true));
                ScenarioRegistry.Register(ThawFallScenario.ToggleScenarioName, () => new ThawFallScenario(toggle: true));
                ScenarioRegistry.Register(ThawRestartScenario.SeedName, () => new ThawRestartScenario(seed: true));
                ScenarioRegistry.Register(ThawRestartScenario.ReleaseName, () => new ThawRestartScenario(seed: false));
                ScenarioRegistry.Register(AsteroidDrillScenario.ScenarioName, () => new AsteroidDrillScenario());
                ScenarioRegistry.Register(VoxelStreamOrderScenario.ScenarioName, () => new VoxelStreamOrderScenario());
                ScenarioRegistry.Register(HeavyNeighbourScenario.ScenarioName, () => new HeavyNeighbourScenario());
                ScenarioRegistry.Register(HeavyNeighbourScenario.MediumName, HeavyNeighbourScenario.Medium);
                ScenarioRegistry.Register(ParallelGainScenario.ScenarioName, () => new ParallelGainScenario());
                ScenarioRegistry.Register(PlayerAtScenario.ScenarioName, () => new PlayerAtScenario());
                ScenarioRegistry.Register(DetachChurnScenario.ScenarioName, () => new DetachChurnScenario());
                ScenarioRegistry.Register(PurgeUndergroundScenario.ScenarioName, () => new PurgeUndergroundScenario());
                ScenarioRegistry.Register(ProceduralJumpScenario.ScenarioName, () => new ProceduralJumpScenario());
                ScenarioRegistry.Register(RemoteControlAnchorScenario.ScenarioName, () => new RemoteControlAnchorScenario());
                ScenarioRegistry.Register(LaserAntennaControlScenario.ScenarioName, () => new LaserAntennaControlScenario());
                ScenarioRegistry.Register(LaserLinkAwakeScenario.ScenarioName, () => new LaserLinkAwakeScenario());
                ScenarioRegistry.Register(PistonPerfScenario.ScenarioName, () => new PistonPerfScenario());
                ScenarioRegistry.Register(PistonExtendScenario.ScenarioName, () => new PistonExtendScenario());
                ScenarioRegistry.Register(PistonStackScenario.ScenarioName, () => new PistonStackScenario());
                ScenarioRegistry.Register(ExplosionScenario.ScenarioName, () => new ExplosionScenario());
                ScenarioRegistry.Register(AsteroidFieldScenario.ScenarioName, () => new AsteroidFieldScenario());
                ScenarioRegistry.Register(VoxelStuckScenario.ScenarioName, () => new VoxelStuckScenario());
                ScenarioRegistry.Register(WatcherRecordScenario.ScenarioName, () => new WatcherRecordScenario());
                ScenarioRegistry.Register(WatcherLoadScenario.ScenarioName, () => new WatcherLoadScenario());
                ScenarioRegistry.Register(WatcherLedgerScenario.ScenarioName, () => new WatcherLedgerScenario());
                ScenarioRegistry.Register(WatcherNpcLedgerScenario.ScenarioName, () => new WatcherNpcLedgerScenario());
                ScenarioRegistry.Register(ThrustFlameScenario.ScenarioName, () => new ThrustFlameScenario());
                ScenarioRegistry.Register(TurretTargetScenario.ScenarioName, () => new TurretTargetScenario());
                ScenarioRegistry.Register(ExplosionFriendlyFireScenario.ScenarioName, () => new ExplosionFriendlyFireScenario());
                ScenarioRegistry.Register(WarheadChainScenario.ScenarioName, () => new WarheadChainScenario());
                ScenarioRegistry.Register(CockpitEjectScenario.ScenarioName, () => new CockpitEjectScenario());
                ScenarioRegistry.Register(LootJumpDriveScenario.ScenarioName, () => new LootJumpDriveScenario());
                ScenarioRegistry.Register(GravityDriveScenario.ScenarioName, () => new GravityDriveScenario());
                ScenarioRegistry.Register(GarageRoundtripScenario.ScenarioName, () => new GarageRoundtripScenario());
                ScenarioRegistry.Register(NpcSpawnScenario.ScenarioName, () => new NpcSpawnScenario());
                ScenarioRegistry.Register(SafeZoneBorderScenario.ScenarioName, () => new SafeZoneBorderScenario());
                ScenarioRegistry.Register(SafeZoneRamScenario.ScenarioName, () => new SafeZoneRamScenario());
                ScenarioRegistry.Register(PvEZoneScenario.ScenarioName, () => new PvEZoneScenario());
                ScenarioRegistry.Register(ContractPricesScenario.ScenarioName, () => new ContractPricesScenario());
                ScenarioRegistry.Register(PcuLimitScenario.ScenarioName, () => new PcuLimitScenario());
                ScenarioRegistry.Register(PcuLimitCostScenario.ScenarioName, () => new PcuLimitCostScenario());
                ScenarioRegistry.Register(WorldSweepsScenario.ScenarioName, () => new WorldSweepsScenario());
                ScenarioRegistry.Register("load_test_40", () => new LoadTestScenario("load_test_40", 40));
                ScenarioRegistry.Register(TurretDetachScenario.ScenarioName, () => new TurretDetachScenario());
                ScenarioRegistry.Register(DetachTuneScenario.ScenarioName, () => new DetachTuneScenario());
                ScenarioRegistry.Register("load_test_128", () => new LoadTestScenario("load_test_128", 128));
                ScenarioRegistry.Register("load_test_300", () => new LoadTestScenario("load_test_300", 300));
                ScenarioRegistry.Register("load_test_500", () => new LoadTestScenario("load_test_500", 500));
                ScenarioRegistry.Register(SafeZoneRamScenario.GameScenarioName,
                    () => new SafeZoneRamScenario(SafeZoneRamScenario.GameScenarioName, gameTracking: true));
                ScenarioRegistry.Register(SafeZoneBorderScenario.GameScenarioName,
                    () => new SafeZoneBorderScenario(SafeZoneBorderScenario.GameScenarioName, gameTracking: true));
                ScenarioRegistry.Register(WarheadMassScenario.ChainScenarioName, () => new WarheadMassScenario(all: false));
                ScenarioRegistry.Register(WarheadMassScenario.AllScenarioName, () => new WarheadMassScenario(all: true));
                ScenarioRegistry.Register(FreezeProductionScenario.ScenarioName, () => new FreezeProductionScenario());
                ScenarioRegistry.Register(LongFreezeProductionScenario.ScenarioName, () => new LongFreezeProductionScenario());
                ScenarioRegistry.Register(LongFreezeProductionScenario.RepeatName, () => new LongFreezeProductionScenario(LongFreezeProductionScenario.RepeatName, 3, true));
                ScenarioRegistry.Register(LongFreezeProductionScenario.RepeatDisassemblyName, () => new LongFreezeProductionScenario(LongFreezeProductionScenario.RepeatDisassemblyName, 3, true, true));
                ScenarioRegistry.Register(FreezeDisassemblyScenario.ScenarioName, () => new FreezeDisassemblyScenario());
                ScenarioRegistry.Register(PbStaticInitScenario.ScenarioName, () => new PbStaticInitScenario());
                ScenarioRegistry.Register(RotorPlaceScenario.ScenarioName, () => new RotorPlaceScenario());
                ScenarioRegistry.Register(RotorAuditScenario.ScenarioName, () => new RotorAuditScenario());
                ScenarioRegistry.Register(RotorSpawnScenario.ScenarioName, () => new RotorSpawnScenario());
                ScenarioRegistry.Register(RotorLiveScenario.ScenarioName, () => new RotorLiveScenario());
                ScenarioRegistry.Register(ConnectorShakeScenario.ScenarioName, () => new ConnectorShakeScenario());
                ScenarioRegistry.Register(DockedShakeScenario.ScenarioName, () => new DockedShakeScenario(calm: true));
                ScenarioRegistry.Register(DockedShakeScenario.OffName, () => new DockedShakeScenario(calm: false));
                ScenarioRegistry.Register(RotorPlaceScenario.FixName, () => new RotorPlaceScenario(fixCheck: true));
                ScenarioRegistry.Register(RotorPlaceScenario.FixOffName, () => new RotorPlaceScenario(fixCheck: false));
                ScenarioRegistry.Register(RotorPlaceScenario.FreezerName, () => new RotorPlaceScenario(freezer: true));
                ScenarioRegistry.Register(RotorPlaceScenario.PreloadedName, () => new RotorPlaceScenario(preloaded: true));
                ScenarioRegistry.Register(PistonHeadGuardScenario.ScenarioName, () => new PistonHeadGuardScenario());
                ScenarioRegistry.Register(AsteroidSeedsScenario.ScenarioName, () => new AsteroidSeedsScenario());
                ScenarioRegistry.Register(RotorPlaceScenario.ZoneName, () => new RotorPlaceScenario(zoneTracking: true));
                ScenarioRegistry.Register(RotorPlaceScenario.ZoneGameName, () => new RotorPlaceScenario(zoneTracking: false));
                ScenarioRegistry.Register(FreezePowerScenario.ScenarioName, () => new FreezePowerScenario());
                ScenarioRegistry.Register(FreezePowerScenario.SpreadScenarioName, () => new FreezePowerScenario(spread: true));
                ScenarioRegistry.Register(ProjectionStreamScenario.ScenarioName, () => new ProjectionStreamScenario());
                ScenarioRegistry.Register(WheelPerfScenario.RestoreCostScenarioName, () => new WheelPerfScenario(100, restore: true, sink: false));
                ScenarioRegistry.Register(WheelPerfScenario.PhysicsAbScenarioName, () => new WheelPerfScenario(64, ab: true));
                ScenarioRegistry.Register(WheelPerfScenario.RestoreSmallScenarioName, () => new WheelPerfScenario(16, rover: "SmallSuspension3x3", restore: true));
                ScenarioRegistry.Register(SavePerfScenario.ScenarioName, () => new SavePerfScenario());
                ScenarioRegistry.Register(FrozenSavePerfScenario.ScenarioName, () => new FrozenSavePerfScenario());
                ScenarioRegistry.Register(ReplicationPerfScenario.ScenarioName, () => new ReplicationPerfScenario());
                ScenarioRegistry.Register(ReplicationPerfScenario.AllocScenarioName, () => new ReplicationPerfScenario(allocProbe: true));
                ScenarioRegistry.Register(ReplicationPerfScenario.NoVerifyScenarioName, () => new ReplicationPerfScenario(verify: false));
                ScenarioRegistry.Register(PatchAuditScenario.ScenarioName, () => new PatchAuditScenario());
                ScenarioRegistry.Register(PatchRetBufScenario.ScenarioName, () => new PatchRetBufScenario());
                ScenarioRegistry.Register(PatchJumpsScenario.ScenarioName, () => new PatchJumpsScenario());
                ScenarioRegistry.Register(PatchParamsScenario.ScenarioName, () => new PatchParamsScenario());
                ScenarioRegistry.Register(PatchConflictsScenario.ScenarioName, () => new PatchConflictsScenario());
                ScenarioRegistry.Register(StructThisGcScenario.ScenarioName, () => new StructThisGcScenario());
                ScenarioRegistry.Register(MixedWeldScenario.ScenarioName, () => new MixedWeldScenario());
                ScenarioRegistry.Register(HandWeldScenario.ScenarioName, () => new HandWeldScenario());
                ScenarioRegistry.Register(DeathCounterChatScenario.ScenarioName, () => new DeathCounterChatScenario(), DeathCounterChatScenario.PluginName);
                ScenarioRegistry.Register(DeathCounterBotsScenario.ScenarioName, () => new DeathCounterBotsScenario(), DeathCounterBotsScenario.PluginName);
                ScenarioRegistry.Register(TranslatorChatScenario.ScenarioName, () => new TranslatorChatScenario());
                ScenarioRegistry.Register(TranslatorChatScenario.RestartName, () => new TranslatorChatScenario(restart: true));
                ScenarioRegistry.Register(JoinLeaveBurstScenario.ScenarioName, () => new JoinLeaveBurstScenario());
                ScenarioRegistry.Register(FloatingObjectsLimitScenario.ScenarioName, () => new FloatingObjectsLimitScenario());
                ScenarioRegistry.Register(TranslatorSayScenario.ScenarioName, () => new TranslatorSayScenario());
                ScenarioRegistry.Register(TranslatorSayScenario.InlineName, () => new TranslatorSayScenario(inline: true));
                ScenarioRegistry.Register(TranslatorSayScenario.DiscordName, () => new TranslatorSayScenario(discord: true));
                ScenarioRegistry.Register(TranslatorNoticesScenario.ScenarioName, () => new TranslatorNoticesScenario());
                ScenarioRegistry.Register(TranslatorMultilangScenario.ScenarioName, () => new TranslatorMultilangScenario());
                ScenarioRegistry.Register(TranslatorLoadScenario.ScenarioName, () => new TranslatorLoadScenario());
                ScenarioRegistry.Register(Regression.Checks.GridStorageSaveCheck.ScenarioName, () => new Regression.Checks.GridStorageSaveCheck());
                // not in the suite: they change a setting of the whole server (the checks beside them would see it)
                ScenarioRegistry.Register(Regression.RegressionCheck.Prefix + "connector_destroy", () => new Regression.Checks.ConnectorDestroyCheck());
                ScenarioRegistry.Register(Regression.RegressionCheck.Prefix + "raycast_limit", () => new Regression.Checks.RaycastLimitCheck());
                ScenarioRegistry.Register(ProductionScenario.ScenarioName, () => new ProductionScenario());
                Regression.Registry.RegisterAll();
                ScenarioRegistry.Register(ProductionFreezerStressScenario.ScenarioName,
                    () => new ProductionFreezerStressScenario());

                DeclareRequirements();
                Log.Info("optional plugins: {0}", Integrations.StatusLine());

                AllocProbe.Init(torch.Managers.GetManager<PatchManager>());
                SafeZoneProbe.Init(torch.Managers.GetManager<PatchManager>());
                MethodTimerProbe.Init(torch.Managers.GetManager<PatchManager>());
                _patchManager = torch.Managers.GetManager<PatchManager>();

                _sessionManager = torch.Managers.GetManager<TorchSessionManager>();
                if (_sessionManager != null)
                    _sessionManager.SessionStateChanged += OnSessionStateChanged;

                if (Config != null && Config.EnableDebugBridge)
                    Debug.DebugBridge.Start(Config.DebugBridgeToken, Config.DebugBridgePort);
                Log.Info("SentisTests ready; scenarios: {0}", string.Join(", ", ScenarioRegistry.Names));
            }
            catch (Exception e)
            {
                Log.Error(e, "SentisTests Init failed");
            }
        }

        /// <summary>
        /// The scenarios that exist to check another plugin. Named here, in one place, so a server
        /// with nothing but Torch and this plugin runs the scenarios that need only the game, and
        /// skips the rest with the plugin they are waiting for - never a failing test for a thing
        /// that is simply not installed.
        /// </summary>
        private static void DeclareRequirements()
        {
            ScenarioRegistry.Needs(Integrations.AnomalyZone, AnomalyZoneScenario.ScenarioName, AnomalyRewardsScenario.ScenarioName, AnomalyGpsScenario.ScenarioName, AnomalySafeZoneScenario.ScenarioName, AnomalyCenterScenario.ScenarioName);

            ScenarioRegistry.Needs(Integrations.Ai,
                AiStatusUiScenario.ScenarioName, AiLoadScenario.ScenarioName,
                BotRadiationScenario.ScenarioName,
                BotRefuelScenario.ScenarioName,
                BotPitScenario.ScenarioName, BotPitScenario.ClosedName, BotPitScenario.FarName, BotPitScenario.OldSiteName,
                BotCliffScenario.ScenarioName, BotCliffScenario.WithHydrogenName,
                BotSeatFinishScenario.ScenarioName,
                BotNoDuplicateScenario.ScenarioName,
                BotSpareBlockScenario.ScenarioName,
                BotMoveApartScenario.ScenarioName,
                TurretProbeScenario.ScenarioName,
                TurretWatchScenario.ScenarioName);

            ScenarioRegistry.Needs(Integrations.Gameplay,
                AsteroidFieldScenario.ScenarioName,
                ContractPricesScenario.ScenarioName,
                ExplosionScenario.ScenarioName,
                FallThroughTunnelScenario.ScenarioName,
                GravityDriveScenario.ScenarioName,
                PcuLimitScenario.ScenarioName,
                PcuLimitCostScenario.ScenarioName,
                PvEZoneScenario.ScenarioName,
                StructThisGcScenario.ScenarioName,
                VoxelStuckScenario.ScenarioName,
                WreckRestoreScenario.ScenarioName);

            ScenarioRegistry.Needs(Integrations.Optimisations,
                FreezeProductionScenario.ScenarioName,
                LongFreezeProductionScenario.ScenarioName, LongFreezeProductionScenario.RepeatName, LongFreezeProductionScenario.RepeatDisassemblyName,
                FreezeDisassemblyScenario.ScenarioName,
                FreezePowerScenario.ScenarioName,
                FreezerPhysicsScenario.ScenarioName,
                RoverThawScenario.ScenarioName,
                RoverSpawnProbeScenario.ScenarioName,
                FreezerStressScenario.ScenarioName, FreezerStressScenario.ProfileScenarioName,
                ProductionFreezerStressScenario.ScenarioName,
                FrozenRadiusWeldScenario.ScenarioName,
                FrozenSavePerfScenario.ScenarioName,
                PbSaveFrozenScenario.ScenarioName,
                PbSaveThreadScenario.ScenarioName,
                PbSaveOffThreadScenario.ScenarioName,
                PbScriptLoadScenario.IimName, PbScriptLoadScenario.IimWatchName,
                PanelServerScenario.ScenarioName,
                PowerSwitchScenario.ScenarioName,
                UnsteppedBlocksScenario.ScenarioName,
                OfflineCharacterScenario.ScenarioName,
                PhysicsResumeScenario.ScenarioName,
                LaserLinkAwakeScenario.ScenarioName,
                LaserAntennaControlScenario.ScenarioName,
                RemoteControlAnchorScenario.ScenarioName,
                PbPerfScenario.ScenarioName,
                PistonStackScenario.ScenarioName,
                TopGridsPlayersScenario.ScenarioName,
                TopGridsPlayersOpenScenario.ScenarioName);

            ScenarioRegistry.Needs(Integrations.Watcher,
                WatcherRecordScenario.ScenarioName,
                WatcherLoadScenario.ScenarioName,
                WatcherNpcLedgerScenario.ScenarioName);

            ScenarioRegistry.Needs(Integrations.Adventures, NpcSpawnScenario.ScenarioName);
            ScenarioRegistry.Needs(Integrations.Garage, GarageRoundtripScenario.ScenarioName);
            ScenarioRegistry.Needs(Integrations.Translator, TranslatorChatScenario.ScenarioName, TranslatorChatScenario.RestartName, TranslatorSayScenario.ScenarioName, TranslatorSayScenario.InlineName, TranslatorSayScenario.DiscordName, TranslatorNoticesScenario.ScenarioName, TranslatorLoadScenario.ScenarioName, TranslatorMultilangScenario.ScenarioName);

            // One pass over the world per plugin that sweeps it: the scenario needs all three.
            ScenarioRegistry.Needs(new[] { Integrations.Adventures, Integrations.Gameplay, Integrations.Optimisations },
                WorldSweepsScenario.ScenarioName);
            ScenarioRegistry.Needs(new[] { Integrations.Watcher, Integrations.Optimisations },
                WatcherLedgerScenario.ScenarioName);
        }

        private void ResolveReportDirectory()
        {
            var dir = Config?.ReportDirectory;
            if (string.IsNullOrEmpty(dir))
                dir = "SentisTests";
            TestRunner.ReportDirectory = Path.IsPathRooted(dir)
                ? dir
                : Path.Combine(StoragePath, dir);
        }

        private void OnSessionStateChanged(ITorchSession session, TorchSessionState state)
        {
            try
            {
                if (state == TorchSessionState.Unloading)
                {
                    TestRunner.StopActive("world unloading");
                    Game.FakeClients.RemoveAll();
                    Game.GridFlight.Clear();
                    _autoRunEarliest = DateTime.MaxValue;
                }
                else if (state == TorchSessionState.Loaded)
                {
                    try { Scenarios.ConfigOverride.RestoreLeftovers(); }
                    catch (Exception e) { Log.Warn(e, "putting back config left by an interrupted test failed"); }
                    TimeFactionHandlers();
                }

                if (state == TorchSessionState.Loaded && Config != null && Config.AutoRun)
                {
                    _autoRunEarliest = DateTime.UtcNow.AddSeconds(Math.Max(5, Config.AutoRunDelaySeconds));
                    Log.Info("SentisTests AutoRun scheduled in {0}s: {1}", Config.AutoRunDelaySeconds,
                        Config.AutoScenarios == null || Config.AutoScenarios.Count == 0
                            ? "all"
                            : string.Join(", ", Config.AutoScenarios));
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "session state handling failed");
            }
        }

        /// <summary>Called by Torch once per game-loop tick (game thread on a dedicated server).</summary>
        public override void Update()
        {
            TickMetrics.FrameBegin();
            FrameProbe.HarnessBegin();
            try
            {
                FrameProbe.BridgeBegin();
                try { Debug.DebugBridge.Tick(); }
                finally { FrameProbe.BridgeEnd(); }
                MaybeStartAutoRun();
                TestRunner.Tick();
                FrameProbe.FakeClientsBegin();
                try
                {
                    Game.GridFlight.Tick();
                    Game.FakeClients.Tick();
                }
                finally { FrameProbe.FakeClientsEnd(); }
            }
            catch (Exception e)
            {
                Log.Error(e, "SentisTests update failed");
            }
            finally
            {
                FrameProbe.HarnessEnd();
                TickMetrics.FrameEnd();
            }
        }

        private void MaybeStartAutoRun()
        {
            if (_autoRunEarliest == DateTime.MaxValue)
                return;
            if (DateTime.UtcNow < _autoRunEarliest)
                return;

            _autoRunEarliest = DateTime.MaxValue;
            var names = Config?.AutoScenarios;
            if (names == null || names.Count == 0)
                TestRunner.EnqueueAll();
            else
                TestRunner.Enqueue(names);
        }

        public override void Dispose()
        {
            try
            {
                TestRunner.StopActive("plugin unloading");
                Debug.DebugBridge.Stop();
                if (_sessionManager != null)
                    _sessionManager.SessionStateChanged -= OnSessionStateChanged;
                _config?.Save(Path.Combine(StoragePath, "SentisTests.cfg"));
            }
            catch (Exception e)
            {
                Log.Error(e, "dispose failed");
            }

            base.Dispose();
        }
    }
}
