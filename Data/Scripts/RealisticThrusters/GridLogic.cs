using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Library.Threading;
using VRage.ModAPI;
using VRageMath;

namespace Digi.RealisticThrusters
{
    public class GridLogic
    {
        public MyCubeGrid Grid;

        /// <summary>
        /// Current enabled state, calculated in <see cref="RareUpdate"/>
        /// </summary>
        private bool RealisticThrusters;

        /// <summary>
        /// Whether the realistic mode is forced on even if it's an NPC ship.
        /// Cached value from a ship controller, see <see cref="RefreshShipCtrlCustomData"/>
        /// </summary>
        private bool ForcedRealistic;

        /// <summary>
        /// Can only be set false to stop, setting true requires <see cref="RealisticThrustersMod.EnablePerTick(GridLogic)"/>
        /// </summary>
        public bool NeedsPerTickUpdate = false;

        readonly HashSet<MyThrust> ActiveThrustersThread = new HashSet<MyThrust>(); // threaded use
        SpinLockRef ActiveThrustersThreadLock = new SpinLockRef();
        bool ThrustersChanged = false;

        public readonly List<MyThrust> ActiveThrusters = new List<MyThrust>();
        int ActiveThrustersCount; // for threads

        private readonly HashSet<IMyShipController> ShipControllers = new HashSet<IMyShipController>();

        private bool _isNPCOwned;
        private long _lastCheckedOwner;

        // NOTE: object is re-used, this is called when retrieved from pool.
        public void Init(MyCubeGrid grid)
        {
            try
            {
                RealisticThrustersMod.CheckThread(nameof(Init));

                if(grid == null)
                    throw new Exception("given grid was null!");

                Grid = grid;
                RealisticThrusters = true;
                ForcedRealistic = false;
                NeedsPerTickUpdate = false;
                ThrustersChanged = false;
                _isNPCOwned = false;
                _lastCheckedOwner = -1;

                // NOTE: not all blocks are fatblocks, but the kind of blocks we need are always fatblocks.
                foreach(MyCubeBlock block in Grid.GetFatBlocks())
                {
                    BlockAdded(block);
                }

                Grid.OnFatBlockAdded += BlockAdded;
                Grid.OnFatBlockRemoved += BlockRemoved;

                Grid.OnStaticChanged += StaticChanged;

                var gridAPI = (IMyCubeGrid)Grid;
                if(gridAPI.ControlSystem == null)
                    Log.Error($"grid ControlSystem is null for {grid.DisplayName} ({grid.EntityId})");
                else
                    gridAPI.ControlSystem.IsControlledChanged += ControlledChanged;

                RareUpdate();
                RefreshNeedsPerTickUpdate();
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        // ...and this is called when returned to pool.
        public void Reset()
        {
            try
            {
                if(Grid != null)
                {
                    Grid.OnFatBlockAdded -= BlockAdded;
                    Grid.OnFatBlockRemoved -= BlockRemoved;

                    Grid.OnStaticChanged -= StaticChanged;

                    var gridAPI = (IMyCubeGrid)Grid;
                    if(gridAPI.ControlSystem != null)
                        gridAPI.ControlSystem.IsControlledChanged -= ControlledChanged;

                    Grid = null;
                }

                ActiveThrusters.Clear();
                ActiveThrustersCount = 0;

                using(ActiveThrustersThreadLock.Acquire())
                {
                    ActiveThrustersThread.Clear();
                }

                ShipControllers.Clear();
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        void BlockAdded(MyCubeBlock block)
        {
            try
            {
                RealisticThrustersMod.CheckThread(nameof(BlockAdded));

                var thrust = block as MyThrust;
                if(thrust != null)
                {
                    if(thrust.BlockDefinition.ForceMagnitude > 0)
                    {
                        thrust.ThrustChanged -= Thruster_StrengthChanged; // ensure a single callback
                        thrust.ThrustChanged += Thruster_StrengthChanged;
                        Thruster_StrengthChanged(thrust, 0f, ((IMyThrust)thrust).CurrentThrustPercentage);
                    }
                    return;
                }

                var shipCtrl = block as IMyShipController;
                if(shipCtrl != null)
                {
                    if(ShipControllers.Add(shipCtrl))
                    {
                        shipCtrl.CustomDataChanged += ShipCtrl_CustomDataChanged;
                        shipCtrl.OwnershipChanged += ShipCtrl_OwnershipChanged;
                        shipCtrl.OnMarkForClose += ShipCtrl_MarkedForClose;

                        // some other block is already forcing realistic mode grid-wide, don't recompute for newly added blocks.
                        if(!ForcedRealistic)
                            RefreshShipCtrlCustomData();
                    }
                    return;
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        void BlockRemoved(MyCubeBlock block)
        {
            try
            {
                RealisticThrustersMod.CheckThread(nameof(BlockRemoved));

                var thrust = block as MyThrust;
                if(thrust != null)
                {
                    thrust.ThrustChanged -= Thruster_StrengthChanged;
                    Thruster_StrengthChanged(thrust, 100f, 0f); // ensure it's seen as stopped
                    return;
                }

                var shipCtrl = block as IMyShipController;
                if(shipCtrl != null)
                {
                    if(ShipControllers.Remove(shipCtrl))
                    {
                        shipCtrl.CustomDataChanged -= ShipCtrl_CustomDataChanged;
                        shipCtrl.OwnershipChanged -= ShipCtrl_OwnershipChanged;
                        shipCtrl.OnMarkForClose -= ShipCtrl_MarkedForClose;
                        RefreshShipCtrlCustomData();
                    }
                    return;
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        void StaticChanged(MyCubeGrid grid, bool isStatic)
        {
            if(Grid != grid)
                return;

            RealisticThrustersMod.CheckThread(nameof(StaticChanged));
            RefreshNeedsPerTickUpdate();
        }

        void ControlledChanged(bool _, IMyCubeGrid grid)
        {
            if(Grid != grid)
                return;

            RealisticThrustersMod.CheckThread(nameof(ControlledChanged));
            RareUpdate();
        }

        /// <summary>
        /// Triggered by events and also runs roughly every <see cref="RealisticThrustersMod.LogicUpdateInterval"/> ticks.
        /// </summary>
        public void RareUpdate()
        {
            if(Grid == null
            || Grid.IsPreview
            || Grid.IsStatic
            || Grid.Physics == null)
                return;

            bool shouldBeRealistic = ForcedRealistic || IsPlayerControlled() || !IsNPCOwned();

            if(RealisticThrusters != shouldBeRealistic)
            {
                RealisticThrusters = shouldBeRealistic;

                if(!shouldBeRealistic)
                    NeedsPerTickUpdate = false;
            }
        }

        void RefreshNeedsPerTickUpdate()
        {
            bool stop = !RealisticThrusters
                     || (!ThrustersChanged && ActiveThrustersCount == 0)
                     || Grid == null
                     || Grid.IsPreview
                     || Grid.IsStatic
                     || Grid.Physics == null
                     || !Grid.Physics.Enabled
                     || !Grid.Physics.HasRigidBody;

            bool shouldUpdate = !stop;

            if(NeedsPerTickUpdate != shouldUpdate)
            {
                NeedsPerTickUpdate = shouldUpdate;

                if(shouldUpdate)
                {
                    RealisticThrustersMod.Instance.EnablePerTick(this);
                }
                else
                {
                    // gets removed in the GridLogicPerTick loop, which is faster because it has the index
                }
            }
        }

        // WARNING: called from threads
        void Thruster_StrengthChanged(IMyThrust thruster, float oldPercent, float newPercent)
        {
            if(Grid == null || thruster.CubeGrid != Grid)
                return;

            bool add = thruster.IsWorking & newPercent > 0;
            bool modified;
            MyThrust thrust = (MyThrust)thruster;

            using(ActiveThrustersThreadLock.Acquire())
            {
                if(add)
                    modified = ActiveThrustersThread.Add(thrust);
                else
                    modified = ActiveThrustersThread.Remove(thrust);
            }

            if(modified)
            {
                ThrustersChanged = true;
                if(add & !NeedsPerTickUpdate)
                    RefreshNeedsPerTickUpdate();
            }
        }

        struct PerDirData
        {
            public Vector3D ForceWeightedPositions;
            public double TotalForce;
        }

        static readonly PerDirData[] PerDirDatas = new PerDirData[6]
        {
            new PerDirData(),
            new PerDirData(),
            new PerDirData(),
            new PerDirData(),
            new PerDirData(),
            new PerDirData(),
        };

        // Main thread only
        public void PerTickUpdate()
        {
            if(!RealisticThrusters
            || Grid.IsPreview
            || Grid.IsStatic
            || Grid.Physics == null
            || !Grid.Physics.Enabled
            || !Grid.Physics.HasRigidBody)
            {
                NeedsPerTickUpdate = false;
                return;
            }

            if(ThrustersChanged)
            {
                ActiveThrusters.Clear();

                using(ActiveThrustersThreadLock.Acquire())
                {
                    ActiveThrusters.EnsureCapacity(ActiveThrustersThread.Count);
                    foreach(var thruster in ActiveThrustersThread)
                    {
                        ActiveThrusters.Add(thruster);
                    }
                }

                ActiveThrustersCount = ActiveThrusters.Count;
                ThrustersChanged = false;

                if(ActiveThrustersCount == 0)
                    return;
            }

            for(int idx = 0; idx < 6; idx++)
            {
                var data = PerDirDatas[idx];
                data.ForceWeightedPositions = Vector3D.Zero;
                data.TotalForce = 0;
                PerDirDatas[idx] = data; // because struct
            }

            for(int t = 0; t < ActiveThrusters.Count; t++)
            {
                MyThrust thruster = ActiveThrusters[t];

                // CurrentStrength already includes planetary effects, see MyThrusterBlockThrustComponent.UpdateThrustStrength()
                // ThrustForceLength is block definition + ModAPI multiplier
                float newtons = thruster.ThrustForceLength * thruster.CurrentStrength;

                // position where to move the force for this thruster
                Vector3D localPos = (thruster.Max + thruster.Min) * Grid.GridSizeHalf;

                int idx = (int)thruster.Orientation.Forward;
                var data = PerDirDatas[idx];
                data.ForceWeightedPositions += localPos * newtons;
                data.TotalForce += newtons;
                PerDirDatas[idx] = data; // because struct
            }

            Vector3D groupCoM = MyGridPhysicalGroupData.GetGroupSharedProperties(Grid).CoMWorld;
            MatrixD gridMatrix = Grid.WorldMatrix;

            for(int idx = 0; idx < 6; idx++)
            {
                var data = PerDirDatas[idx];
                if(Math.Abs(data.TotalForce) <= 1e-9)
                    continue;

                Vector3D flameDir = gridMatrix.GetDirectionVector((Base6Directions.Direction)idx);
                Vector3D centerOfThrust = Vector3D.Transform(data.ForceWeightedPositions / data.TotalForce, ref gridMatrix);

                // applyImmediately true is for main thread, false is for threads
                Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, flameDir * data.TotalForce, groupCoM, null, applyImmediately: true);
                Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, flameDir * -data.TotalForce, centerOfThrust, null, applyImmediately: true);
            }
        }

        void ShipCtrl_CustomDataChanged(IMyTerminalBlock block)
        {
            if(Grid == null || Grid != block.CubeGrid)
                return;

            MyAPIGateway.Utilities.InvokeOnGameThread(RefreshShipCtrlCustomData);
        }

        void ShipCtrl_OwnershipChanged(IMyTerminalBlock block)
        {
            if(Grid == null || Grid != block.CubeGrid)
                return;

            MyAPIGateway.Utilities.InvokeOnGameThread(RefreshShipCtrlCustomData);
        }

        void RefreshShipCtrlCustomData()
        {
            if(Grid == null)
                return;

            ForcedRealistic = false;

            long? shipOwner = null;
            if(Grid.BigOwners != null && Grid.BigOwners.Count > 0)
                shipOwner = Grid.BigOwners[0]; // only check the first one, too edge case to check others 

            foreach(IMyShipController shipCtrl in ShipControllers)
            {
                if(shipCtrl.CubeGrid != Grid)
                    continue;

                // avoid exploits where players can add a cockpit with this tag onto NPC ships to make them unable to fly properly
                if(shipOwner.HasValue && shipOwner.Value != shipCtrl.OwnerId)
                    continue;

                string customData = shipCtrl.CustomData;
                if(!string.IsNullOrEmpty(customData) && customData.IndexOf(RealisticThrustersMod.ForceRealisticTag, StringComparison.OrdinalIgnoreCase) != -1)
                {
                    ForcedRealistic = true;
                    return;
                }
            }
        }

        // extra safeguard for those edge cases xD
        void ShipCtrl_MarkedForClose(IMyEntity ent)
        {
            var block = ent as MyCubeBlock;
            if(block == null)
                Log.Error($"ShipCtrl_OnMarkForClose - entity is not MyCubeBlock??? ent={ent}, id={ent.EntityId.ToString()}, type={ent.GetType()}");
            else
                BlockRemoved(block);
        }

        /// <summary>
        /// Whether the grid is currently being piloted by a player.
        /// </summary>
        bool IsPlayerControlled()
        {
            IMyCubeGrid gridAPI = Grid;
            var ctrl = gridAPI.ControlSystem?.CurrentShipController;
            if(ctrl == null)
                return false;

            var shipCtrl = ctrl as IMyShipController;
            if(shipCtrl == null)
            {
                // can be AI blocks and stuff too, so we skip
                return false;
            }

            if(shipCtrl.Pilot == null)
                return false;

            var lookup = RealisticThrustersMod.Instance?.CharacterPlayerLookup;
            if(lookup == null)
                throw new Exception($"IsPlayerControlled() :: {(RealisticThrustersMod.Instance == null ? "Instance" : "CharacterPlayerLookup")} is null!");

            // IMyCharacter.IsPlayer is not very reliable for excluding bots, but IMyPlayer.IsBot is.
            IMyPlayer player;
            if(lookup.TryGetValue(shipCtrl.Pilot.EntityId, out player))
            {
                return !player.IsBot;
            }

            return false;
        }

        /// <summary>
        /// Whether the grid first bigowner is an NPC identity.
        /// Exception if the NPC's faction has the <see cref="RealisticThrustersMod.ForceRealisticTag"/> in its <see cref="IMyFaction.PrivateInfo"/>.
        /// </summary>
        bool IsNPCOwned()
        {
            if(Grid.BigOwners == null || Grid.BigOwners.Count == 0)
            {
                _lastCheckedOwner = -1;
                _isNPCOwned = false;
                return false;
            }

            long owner = Grid.BigOwners[0]; // only check the first one, too edge case to check others 

            if(_lastCheckedOwner == owner)
                return _isNPCOwned;

            _lastCheckedOwner = owner;

            IMyFaction faction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(owner);

            if(faction == null)
            {
                _isNPCOwned = false;
            }
            else if(!string.IsNullOrEmpty(faction.PrivateInfo) && faction.PrivateInfo.IndexOf(RealisticThrustersMod.ForceRealisticTag, StringComparison.OrdinalIgnoreCase) != -1)
            {
                _isNPCOwned = false;
            }
            else
            {
                _isNPCOwned = !faction.AcceptHumans || faction.IsEveryoneNpc(); // HACK: IsEveryoneNpc() doesn't work reliably so AcceptHumans was also added
            }

            return _isNPCOwned;
        }

        public void NpcFactionEdited()
        {
            _lastCheckedOwner = -1;
        }
    }
}