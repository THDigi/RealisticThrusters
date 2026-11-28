using System;
using System.Collections.Generic;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace Digi.RealisticThrusters
{
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class RealisticThrustersMod : MySessionComponentBase
    {
        /// <summary>
        /// Usable in ShipController's CustomData and Faction's PrivateInfo
        /// </summary>
        public const string ForceRealisticTag = "force-realistic-thrust";

        public static bool TestDebugDraw = false;
        public static bool TestNoThrustEvent = false;
        public static bool TestOldCancel = false;

        public static RealisticThrustersMod Instance;

        public const int LogicUpdateInterval = 60 * 5;
        private int LogicUpdateIndex;
        private readonly List<GridLogic> GridLogic = new List<GridLogic>();
        public readonly List<GridLogic> GridLogicPerTick = new List<GridLogic>();
        private readonly Dictionary<long, GridLogic> GridLogicLookup = new Dictionary<long, GridLogic>();
        private readonly List<int> RemoveLogicIndex = new List<int>();
        private readonly MyConcurrentPool<GridLogic> LogicPool = new MyConcurrentPool<GridLogic>();

        private const int PlayersUpdateInterval = 60 * 10; // forced instant from player connect/disconnect events too
        private int PlayersUpdateAtTick = 0;

        public readonly Dictionary<IMyCharacter, IMyPlayer> CharacterPlayerLookup = new Dictionary<IMyCharacter, IMyPlayer>();
        Func<IMyPlayer, bool> CollectPlayersFunc;

        public override void LoadData()
        {
            Instance = this;
            try
            {
                Log.ModName = "Realistic Thrusters";

                // only for singleplayer as they're not sync'd
                if(MyAPIGateway.Session.IsServer && MyAPIGateway.Session.OnlineMode == MyOnlineModeEnum.OFFLINE)
                {
                    Log.Info("Debug settings (to enable create a file with the name in mod's Storage folder):");
                    CheckDebugSetting(ref TestDebugDraw, "test-debug-draw");
                    CheckDebugSetting(ref TestNoThrustEvent, "test-no-thrust-event");
                    CheckDebugSetting(ref TestOldCancel, "test-old-cancel");
                }

                CollectPlayersFunc = CollectPlayers;

                MyAPIGateway.Entities.OnEntityAdd += EntityAdded;
                MyVisualScriptLogicProvider.PlayerConnected += PlayersChanged;
                MyVisualScriptLogicProvider.PlayerDisconnected += PlayersChanged;
                MyAPIGateway.Session.Factions.FactionEdited += FactionEdited;
            }
            catch(Exception e)
            {
                DelayedCrash(e);
            }
        }

        public override void BeforeStart()
        {
            try
            {
                if(MyAPIGateway.Session.IsServer)
                {
                    int count = MyAPIGateway.Session.Factions.Factions.Count;
                    List<IMyFaction> npcFactions = new List<IMyFaction>(count);
                    List<IMyFaction> playerFactions = new List<IMyFaction>(count);

                    foreach(IMyFaction faction in MyAPIGateway.Session.Factions.Factions.Values)
                    {
                        if(!faction.AcceptHumans || faction.IsEveryoneNpc()) /// Must match the logic from <see cref="GridLogic.IsNPCOwned"/>
                            npcFactions.Add(faction);
                        else
                            playerFactions.Add(faction);
                    }

                    PrintFactions(playerFactions, "player");
                    PrintFactions(npcFactions, "NPC");
                }
            }
            catch(Exception e)
            {
                //DelayedCrash(e); // nothing critical above
                Log.Error(e);
            }
        }

        protected override void UnloadData()
        {
            Instance = null;
            try
            {
                MyAPIGateway.Entities.OnEntityAdd -= EntityAdded;
                MyVisualScriptLogicProvider.PlayerConnected -= PlayersChanged;
                MyVisualScriptLogicProvider.PlayerDisconnected -= PlayersChanged;
                MyAPIGateway.Session.Factions.FactionEdited -= FactionEdited;
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        void PrintFactions(List<IMyFaction> factions, string kind)
        {
            Log.Info($"Detected {kind} factions ({factions.Count}):");
            foreach(IMyFaction faction in factions)
            {
                Log.Info($"  [{faction.Tag}] {faction.Name} - Members={faction.Members.Count}; AcceptsHumans={faction.AcceptHumans}; Auto-accept:{faction.AutoAcceptMember}; FounderIdentity={faction.FounderId}");
            }
        }

        static void CheckDebugSetting(ref bool field, string fileName)
        {
            field = MyAPIGateway.Utilities.FileExistsInLocalStorage(fileName, typeof(RealisticThrustersMod));
            Log.Info($"  {fileName} = {(field ? "ON" : "Off")}");
        }

        /// <summary>
        /// Delayed because any exceptions during loading will cause a kick to main menu which causes MORE issues.
        /// </summary>
        void DelayedCrash(Exception e)
        {
            Log.Error(e);
            MyAPIGateway.Utilities.InvokeOnGameThread(() => { throw new ModCrashedException(e, ModContext); });
        }

        void EntityAdded(IMyEntity ent)
        {
            try
            {
                var grid = ent as MyCubeGrid;
                if(grid != null && grid.CreatePhysics)
                {
                    var logic = GridLogicLookup.GetValueOrDefault(grid.EntityId, null);
                    if(logic != null)
                    {
                        logic.Reset();
                        logic.Init(grid);
                    }
                    else
                    {
                        logic = LogicPool.Get();
                        logic.Init(grid);

                        GridLogic.Add(logic);
                        GridLogicLookup.Add(grid.EntityId, logic);
                    }
                }
            }
            catch(Exception e)
            {
                // exceptinos in this event probably just silently prevent the entity from spawning, crash separately instead
                DelayedCrash(e);
            }
        }

        void PlayersChanged(long playerId)
        {
            PlayersUpdateAtTick = 0; // force an early players list update next tick
        }

        void FactionEdited(long factionId)
        {
            try
            {
                var faction = MyAPIGateway.Session.Factions.TryGetFactionById(factionId);
                if(faction == null || !faction.IsEveryoneNpc())
                    return;

                foreach(var gridLogic in GridLogic)
                {
                    gridLogic.NpcFactionEdited();
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        bool CollectPlayers(IMyPlayer p)
        {
            p.Identity.CharacterChanged -= CharacterChanged;
            p.Identity.CharacterChanged += CharacterChanged;

            if(p.Character != null)
            {
                CharacterPlayerLookup[p.Character] = p;
            }

            return false;
        }

        void CharacterChanged(IMyCharacter oldCharacter, IMyCharacter newCharacter)
        {
            PlayersUpdateAtTick = 0; // force an early players list update next tick
        }

        public override void UpdateBeforeSimulation()
        {
            // no try-catch, let it crash as this is pretty mission-critical

            int logicCount = GridLogic.Count;
            if(logicCount == 0)
                return;

            int tick = MyAPIGateway.Session.GameplayFrameCounter;

            if(PlayersUpdateAtTick < tick)
            {
                PlayersUpdateAtTick = tick + PlayersUpdateInterval;
                CharacterPlayerLookup.Clear();
                MyAPIGateway.Players.GetPlayers(null, CollectPlayersFunc);
            }

            // logic from MyDistributedUpdater
            LogicUpdateIndex = (LogicUpdateIndex + 1) % LogicUpdateInterval;

            for(int i = LogicUpdateIndex; i < logicCount; i += LogicUpdateInterval)
            {
                GridLogic logic = GridLogic[i];
                if(logic.Grid.MarkedForClose)
                {
                    RemoveLogicIndex.Add(i);
                    continue;
                }

                logic.RareUpdate();
            }

            if(RemoveLogicIndex.Count > 0)
            {
                try
                {
                    // sort ascending + iterate in reverse is required to avoid shifting indexes as we're removing.
                    RemoveLogicIndex.Sort();

                    for(int i = (RemoveLogicIndex.Count - 1); i >= 0; i--)
                    {
                        int index = RemoveLogicIndex[i];
                        GridLogic logic = GridLogic[index];

                        GridLogic.RemoveAtFast(index);
                        GridLogicLookup.Remove(logic.Grid.EntityId);
                        GridLogicPerTick.Remove(logic);

                        logic.Reset();
                        LogicPool.Return(logic);
                    }
                }
                finally
                {
                    RemoveLogicIndex.Clear();
                }
            }

            for(int i = GridLogicPerTick.Count - 1; i >= 0; i--)
            {
                GridLogic logic = GridLogicPerTick[i];

                if(!logic.NeedsPerTickUpdate)
                {
                    GridLogicPerTick.RemoveAtFast(i);
                    continue;
                }

                logic.PerTickUpdate();
            }

            if(TestDebugDraw)
            {
                try
                {
                    var material = MyStringId.GetOrCompute("WhiteDot");

                    foreach(var logic in GridLogicPerTick)
                    {
                        foreach(var thruster in logic.Grid.GetFatBlocks<MyThrust>())
                        {
                            bool active = logic.ActiveThrusters.Contains(thruster);
                            var sphere = thruster.PositionComp.WorldVolume;
                            MyTransparentGeometry.AddPointBillboard(material, (active ? Color.Lime : Color.Red),
                                sphere.Center, (float)sphere.Radius / 2f, 0f,
                                blendType: VRageRender.MyBillboard.BlendTypeEnum.AdditiveTop);
                        }
                    }
                }
                catch(Exception e)
                {
                    Log.Error(e);
                }
            }
        }
    }
}
