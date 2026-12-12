using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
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

        public static bool TestProfiling;
        public static bool TestDebugDraw;
        public const string ReloadChatCommand = "/realthrust reload";

        static void LoadDebugSettings()
        {
            CheckDebugSetting(ref TestDebugDraw, "test-debug-draw");
            CheckDebugSetting(ref TestProfiling, "test-profiling");
        }

        public static RealisticThrustersMod Instance;

        int MainThreadId;

        public const int LogicUpdateInterval = 60 * 5;
        private int LogicUpdateIndex;

        public readonly List<GridLogic> GridLogic = new List<GridLogic>();
        private readonly List<int> RemoveLogicIndex = new List<int>();

        private readonly Dictionary<long, GridLogic> GridLogicLookup = new Dictionary<long, GridLogic>();

        public readonly List<GridLogic> GridLogicPerTick = new List<GridLogic>();
        private ConcurrentQueue<GridLogic> Queue = new ConcurrentQueue<GridLogic>();
        private bool QueueHasItems = false;

        private readonly MyConcurrentPool<GridLogic> LogicPool = new MyConcurrentPool<GridLogic>();

        private const int PlayersUpdateInterval = 60 * 10; // forced instant from player connect/disconnect events too
        private int PlayersUpdateAtTick = 0;

        /// <summary>
        /// character EntityId to player
        /// </summary>
        public readonly Dictionary<long, IMyPlayer> CharacterPlayerLookup = new Dictionary<long, IMyPlayer>();
        private Func<IMyPlayer, bool> CollectPlayersFunc;

        private Rendering Rendering;

        public override void LoadData()
        {
            Instance = this;
            MainThreadId = Environment.CurrentManagedThreadId;
            try
            {
                Log.ModName = "Realistic Thrusters";
                bool isDS = MyAPIGateway.Session.IsServer && MyAPIGateway.Utilities.IsDedicated;

                if(!isDS)
                {
                    Rendering = new Rendering();
                }

                // only for admin local player or DS
                if(MyAPIGateway.Session.HasCreativeRights || isDS)
                {
                    Log.Info("Debug settings (to enable create a file with the name in mod's Storage folder):");
                    LoadDebugSettings();
                    Log.Info($"Can re-check these files in-game with this chat command: {ReloadChatCommand}");

                    if(!isDS)
                        MyAPIGateway.Utilities.MessageEntered += MessageEntered;
                }
                else
                {
                    Log.Info("Debug settings are only available for admins (including singleplayer)");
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
                Rendering?.Dispose();

                MyAPIGateway.Entities.OnEntityAdd -= EntityAdded;
                MyVisualScriptLogicProvider.PlayerConnected -= PlayersChanged;
                MyVisualScriptLogicProvider.PlayerDisconnected -= PlayersChanged;
                MyAPIGateway.Session.Factions.FactionEdited -= FactionEdited;
                MyAPIGateway.Utilities.MessageEntered -= MessageEntered;
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        public void EnablePerTick(GridLogic gridLogic)
        {
            Queue.Enqueue(gridLogic);
            QueueHasItems = true;
        }

        static void PrintFactions(List<IMyFaction> factions, string kind)
        {
            Log.Info($"Detected {kind} factions ({factions.Count}):");
            foreach(IMyFaction faction in factions)
            {
                Log.Info($"  [{faction.Tag}] {faction.Name} - Members={faction.Members.Count}; AcceptsHumans={faction.AcceptHumans}; Auto-accept:{faction.AutoAcceptMember}; FounderIdentity={faction.FounderId}");
            }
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
                CheckThread(nameof(EntityAdded));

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

                    grid.OnMarkForClose -= GridMarkedForClose;
                    grid.OnMarkForClose += GridMarkedForClose;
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
                CharacterPlayerLookup[p.Character.EntityId] = p;
            }

            return false;
        }

        void CharacterChanged(IMyCharacter oldCharacter, IMyCharacter newCharacter)
        {
            PlayersUpdateAtTick = 0; // force an early players list update next tick
        }

        void GridMarkedForClose(MyEntity ent)
        {
            CheckThread(nameof(GridMarkedForClose));

            if(!(ent is MyCubeGrid))
            {
                Log.Error($"Unexpected: GridMarkedForClose got {ent.GetType().Name} type. entity: {ent.DisplayName} ({ent.EntityId})");
                return;
            }

            var logic = GridLogicLookup.GetValueOrDefault(ent.EntityId, null);
            if(logic == null)
            {
                Log.Error($"Unexpected: grid logic not found when removing a grid that is supposed to have logic... grid: {ent.DisplayName} ({ent.EntityId})");
                return;
            }

            RemoveGridLogic(logic);
        }

        void RemoveGridLogic(GridLogic findLogic)
        {
            for(int i = 0; i < GridLogic.Count; i++)
            {
                GridLogic logic = GridLogic[i];
                if(logic == findLogic)
                {
                    RemoveGridLogic(i);
                    return;
                }
            }
        }

        void RemoveGridLogic(int index)
        {
            GridLogic logic = GridLogic[index];

            logic.Grid.OnMarkForClose -= GridMarkedForClose;

            GridLogic.RemoveAtFast(index);
            GridLogicLookup.Remove(logic.Grid.EntityId);
            GridLogicPerTick.Remove(logic);

            logic.Reset();
            LogicPool.Return(logic);
        }

        public override void UpdateBeforeSimulation()
        {
            // no exception catch, let it crash as this is pretty mission-critical
            try
            {
                if(TestProfiling)
                    ProfileSW.Restart();

                int tick = MyAPIGateway.Session.GameplayFrameCounter;

                if(PlayersUpdateAtTick < tick)
                {
                    PlayersUpdateAtTick = tick + PlayersUpdateInterval;
                    CharacterPlayerLookup.Clear();
                    MyAPIGateway.Players.GetPlayers(null, CollectPlayersFunc);
                }

                int logicCount = GridLogic.Count;
                if(logicCount == 0)
                    return;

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
                            RemoveGridLogic(index);
                        }
                    }
                    finally
                    {
                        RemoveLogicIndex.Clear();
                    }
                }

                if(QueueHasItems)
                {
                    GridLogic logic;
                    while(Queue.TryDequeue(out logic))
                    {
                        GridLogicPerTick.Add(logic);
                    }

                    QueueHasItems = false;
                }

                for(int i = GridLogicPerTick.Count - 1; i >= 0; i--)
                {
                    GridLogic logic = GridLogicPerTick[i];

                    if(!logic.NeedsPerTickUpdate || logic.Grid.MarkedForClose)
                    {
                        GridLogicPerTick.RemoveAtFast(i);
                        continue;
                    }

                    logic.PerTickUpdate();
                }
            }
            finally
            {
                if(TestProfiling)
                {
                    ProfileSW.Stop();

                    if(MyAPIGateway.Utilities.IsDedicated && MyAPIGateway.Session.GameplayFrameCounter % (60 * 10) == 0)
                    {
                        float avg = (float)ProfileHistory.Average(ts => ts.TotalMilliseconds);
                        float min = (float)ProfileHistory.Min(ts => ts.TotalMilliseconds);
                        float max = (float)ProfileHistory.Max(ts => ts.TotalMilliseconds);
                        string text = $"RealisticThrusters mod self profile: Avg: {avg.ToString(MsFormat)} ms | Min: {min.ToString(MsFormat)} ms | Max: {max.ToString(MsFormat)} ms";
                        MyLog.Default.WriteLineAndConsole(text);
                    }
                }
            }
        }

        public override void Draw()
        {
            try
            {
                if(TestProfiling)
                    ProfileSW.Start(); // intentional resume

                Rendering?.Draw();

                if(TestProfiling)
                {
                    ProfileSW.Stop();
                    ProfileHistory.Enqueue(ProfileSW.Elapsed);
                    ProfileSW.Reset(); // in case game is paused

                    if(ProfileHistory.Count > 60 * 2)
                        ProfileHistory.Dequeue();

                    DrawProfiling();
                }

                if(TestDebugDraw)
                {
                    Rendering?.DrawDebug();
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        const string MsFormat = "0.##########";
        readonly Stopwatch ProfileSW = new Stopwatch();
        readonly Queue<TimeSpan> ProfileHistory = new Queue<TimeSpan>(0);

        void DrawProfiling()
        {
            try
            {
                var mat = MyStringId.GetOrCompute("Square");
                Vector2 pos = new Vector2(0f, 0.3f);

                Vector2I barSizePx = new Vector2I(4, 120);
                int spacingPx = 2;
                var bgSize = MyScreenSpace.PixelSizeToNormalized(new Vector2((barSizePx.X + spacingPx) * ProfileHistory.Count, barSizePx.Y));
                MyScreenSpaceSprite.Draw(mat, pos, bgSize, Color.Black * 0.5f,
                    MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_BOTTOM, layer: MyScreenSpaceLayer.AboveEverything);

                float graphHeightMs = 1f;
                float lastMs = -1f;

                foreach(var timespan in ProfileHistory)
                {
                    float load = (float)(timespan.TotalMilliseconds / graphHeightMs);

                    var size = MyScreenSpace.PixelSizeToNormalized(new Vector2(barSizePx.X, load * barSizePx.Y));

                    MyScreenSpaceSprite.Draw(mat, pos, size, Color.Lerp(Color.Lime, Color.Red, load),
                        MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_BOTTOM, layer: MyScreenSpaceLayer.AboveEverything);

                    pos.X += MyScreenSpace.PixelSizeToNormalized(new Vector2(barSizePx.X + spacingPx, 0)).X;

                    lastMs = (float)timespan.TotalMilliseconds;
                }

                float avg = (float)ProfileHistory.Average(ts => ts.TotalMilliseconds);
                float min = (float)ProfileHistory.Min(ts => ts.TotalMilliseconds);
                float max = (float)ProfileHistory.Max(ts => ts.TotalMilliseconds);
                string text = $"RealisticThrusters mod self profile (see info.log about turning off)" +
                              $"\nLatest: {lastMs.ToString(MsFormat)} ms" +
                              $"\nAvg: {avg.ToString(MsFormat)} ms" +
                              $"\nMin: {min.ToString(MsFormat)} ms" +
                              $"\nMax: {max.ToString(MsFormat)} ms";

                MyScreenSpaceText.Draw(MyFontEnum.Debug, text, new Vector2(0f, 0.01f), 0.7f, Color.White,
                    MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP, layer: MyScreenSpaceLayer.AboveEverything);
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        public static void CheckThread(object caller)
        {
            var threadId = Environment.CurrentManagedThreadId;
            if(threadId != Instance.MainThreadId)
            {
                string msg = $"{caller?.ToString() ?? "UNKNOWN"} called from thread #{threadId}";
                Log.Error(msg);
                MyLog.Default.WriteLineAndConsole($"[DEBUG] {Instance.ModContext.ModName}: {msg}");
            }
        }

        static void CheckDebugSetting(ref bool field, string fileName)
        {
            field = MyAPIGateway.Utilities.FileExistsInLocalStorage(fileName, typeof(RealisticThrustersMod));
            Log.Info($"  {fileName} = {(field ? "ON" : "Off")}");
        }

        void MessageEntered(string messageText, ref bool sendToOthers)
        {
            try
            {
                if(messageText.StartsWith(ReloadChatCommand, StringComparison.OrdinalIgnoreCase))
                {
                    if(MyAPIGateway.Session.HasCreativeRights)
                    {
                        Log.Info("Refreshed debug settings:");
                        LoadDebugSettings();
                        MyAPIGateway.Utilities.ShowMessage(ReloadChatCommand, "Reloaded debug settings.");
                    }
                    else
                    {
                        MyAPIGateway.Utilities.ShowMessage(ReloadChatCommand, "Only for admins.");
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
