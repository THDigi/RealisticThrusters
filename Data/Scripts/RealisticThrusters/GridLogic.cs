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

        public bool NeedsPerTickUpdate = false;

        readonly HashSet<MyThrust> ActiveThrustersUnique = new HashSet<MyThrust>(); // threaded use
        SpinLockRef ActiveThrustersUniqueLock = new SpinLockRef();
        bool ThrustersChanged = false;

        public readonly List<MyThrust> ActiveThrusters = new List<MyThrust>();
        int ActiveThrustersCount; // for threads

        private readonly HashSet<IMyShipController> ShipControllers = new HashSet<IMyShipController>();

        private bool HasPhysics = false;

        private bool _isNPCOwned;
        private long _lastCheckedOwner;

        // NOTE: object is re-used, this is called when retrieved from pool.
        public void Init(MyCubeGrid grid)
        {
            try
            {
                RealisticThrustersMod.AssertThread(nameof(Init)); // DEBUG assert thread

                if(grid == null)
                    throw new Exception("given grid was null!");

                Grid = grid;
                RealisticThrusters = true;
                ForcedRealistic = false;
                NeedsPerTickUpdate = false;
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
                Grid.IsPreviewChanged += PreviewChanged;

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
                    Grid.IsPreviewChanged -= PreviewChanged;

                    var gridAPI = (IMyCubeGrid)Grid;
                    if(gridAPI.ControlSystem != null)
                        gridAPI.ControlSystem.IsControlledChanged -= ControlledChanged;

                    Grid = null;
                }

                ActiveThrusters.Clear();
                ActiveThrustersCount = 0;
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
                RealisticThrustersMod.AssertThread(nameof(BlockAdded)); // DEBUG assert thread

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
                        RefreshShipCtrlCustomData(addedBlock: true);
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
                RealisticThrustersMod.AssertThread(nameof(BlockRemoved)); // DEBUG assert thread

                var thrust = block as MyThrust;
                if(thrust != null)
                {
                    thrust.ThrustChanged -= Thruster_StrengthChanged;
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
            RefreshNeedsPerTickUpdate();
        }

        void PreviewChanged(bool newValue)
        {
            RefreshNeedsPerTickUpdate();
        }

        void ControlledChanged(bool arg1, IMyCubeGrid arg2)
        {
            RealisticThrustersMod.AssertThread(nameof(ControlledChanged)); // DEBUG assert thread
            RareUpdate();
        }

        /// <summary>
        /// Triggered by events and also runs roughly every <see cref="RealisticThrustersMod.LogicUpdateInterval"/> ticks.
        /// </summary>
        public void RareUpdate()
        {
            try
            {
                bool newHasPhysics = Grid.Physics != null;
                if(HasPhysics != newHasPhysics)
                {
                    HasPhysics = newHasPhysics;

                    if(newHasPhysics)
                    {
                        var phys = (MyPhysicsComponentBase)Grid.Physics;
                        phys.BeforeRemovedFromContainer += (a) => RefreshNeedsPerTickUpdate();
                        phys.EnabledChanged += RefreshNeedsPerTickUpdate;
                    }
                }

                if((ActiveThrustersCount == 0 && !ThrustersChanged)
                || Grid.IsPreview
                || Grid.IsStatic
                || !newHasPhysics
                || !Grid.Physics.Enabled)
                {
                    NeedsPerTickUpdate = false;
                    return;
                }

                bool shouldBeRealistic = ForcedRealistic || IsPlayerControlled() || !IsNPCOwned();

                if(RealisticThrusters != shouldBeRealistic)
                {
                    RealisticThrusters = shouldBeRealistic;
                    RefreshNeedsPerTickUpdate();
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        // WARNING: may be called from threads
        void RefreshNeedsPerTickUpdate()
        {
            bool shouldUpdate = RealisticThrusters
                             && (ActiveThrustersCount > 0 || ThrustersChanged)
                             && !Grid.IsPreview
                             && !Grid.IsStatic
                             && Grid.Physics != null
                             && Grid.Physics.Enabled;

            if(NeedsPerTickUpdate != shouldUpdate)
            {
                NeedsPerTickUpdate = shouldUpdate;

                if(shouldUpdate)
                {
                    RealisticThrustersMod.Instance.SchedulePerTick(this);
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
            bool add = thruster.IsWorking && newPercent > 0;
            bool modified;
            MyThrust thrust = (MyThrust)thruster;

            using(ActiveThrustersUniqueLock.Acquire())
            {
                if(add)
                    modified = ActiveThrustersUnique.Add(thrust);
                else
                    modified = ActiveThrustersUnique.Remove(thrust);
            }

            if(modified)
            {
                ThrustersChanged = true;
                if(add)
                    RefreshNeedsPerTickUpdate();
            }
        }

        class PerDirData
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
            if(ThrustersChanged)
            {
                ActiveThrusters.Clear();

                using(ActiveThrustersUniqueLock.Acquire())
                {
                    foreach(var thruster in ActiveThrustersUnique)
                    {
                        ActiveThrusters.Add(thruster);
                    }
                }

                ActiveThrustersCount = ActiveThrusters.Count;
                ThrustersChanged = false;

                if(ActiveThrustersCount == 0)
                    return;
            }

            Vector3D groupCoM = MyGridPhysicalGroupData.GetGroupSharedProperties(Grid).CoMWorld;
            MatrixD gridMatrix = Grid.WorldMatrix;

            for(int i = 0; i < 6; i++)
            {
                var data = PerDirDatas[i];
                data.ForceWeightedPositions = Vector3D.Zero;
                data.TotalForce = 0;
            }

            for(int i = 0; i < ActiveThrusters.Count; i++)
            {
                MyThrust thruster = ActiveThrusters[i];

                // CurrentStrength already includes planetary effects, see MyThrusterBlockThrustComponent.UpdateThrustStrength()
                // ThrustForceLength is block definition + ModAPI multiplier
                float newtons = thruster.ThrustForceLength * thruster.CurrentStrength;

                // position where to move the force for this thruster
                Vector3D localPos = (thruster.Max + thruster.Min) * Grid.GridSizeHalf;

                int dirIdx = (int)thruster.Orientation.Forward;
                var data = PerDirDatas[dirIdx];
                data.ForceWeightedPositions += localPos * newtons;
                data.TotalForce += newtons;
            }

            for(int i = 0; i < 6; i++)
            {
                var data = PerDirDatas[i];
                if(Math.Abs(data.TotalForce) <= 1e-9)
                    continue;

                Vector3D flameDir = gridMatrix.GetDirectionVector((Base6Directions.Direction)i);
                Vector3D centerOfThrust = Vector3D.Transform(data.ForceWeightedPositions / data.TotalForce, ref gridMatrix);

                // applyImmediately true is for main thread, false is for threads
                Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, flameDir * data.TotalForce, groupCoM, null, applyImmediately: true);
                Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, flameDir * -data.TotalForce, centerOfThrust, null, applyImmediately: true);
            }
        }

        void ShipCtrl_CustomDataChanged(IMyTerminalBlock _unused)
        {
            MyAPIGateway.Utilities.InvokeOnGameThread(() => RefreshShipCtrlCustomData());
        }

        void ShipCtrl_OwnershipChanged(IMyTerminalBlock _unused)
        {
            MyAPIGateway.Utilities.InvokeOnGameThread(() => RefreshShipCtrlCustomData());
        }

        void RefreshShipCtrlCustomData(bool addedBlock = false)
        {
            // some other block is already forcing realistic mode grid-wide, don't recompute for newly added blocks.
            if(addedBlock && ForcedRealistic)
                return;

            ForcedRealistic = false;

            foreach(IMyShipController shipCtrl in ShipControllers)
            {
                if(Grid.BigOwners != null && Grid.BigOwners.Count > 0)
                {
                    long shipOwner = Grid.BigOwners[0]; // only check the first one, too edge case to check others 

                    // avoid exploits where players can add a cockpit with this tag onto NPC ships to make them unable to fly properly
                    if(shipOwner != shipCtrl.OwnerId)
                        continue;
                }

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
            var ctrl = gridAPI.ControlSystem.CurrentShipController;
            if(ctrl == null)
                return false;

            var shipCtrl = ctrl as IMyShipController;
            if(shipCtrl == null)
            {
                // can be AI blocks and stuff too, so we skip
                return false;
            }

            // IMyCharacter.IsPlayer is not very reliable for excluding bots, but IMyPlayer.IsBot is.
            IMyPlayer player;
            if(RealisticThrustersMod.Instance.CharacterPlayerLookup.TryGetValue(shipCtrl.Pilot, out player))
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

        public override string ToString()
        {
            int uniqueThrusts = -1;

            using(ActiveThrustersUniqueLock.Acquire())
            {
                uniqueThrusts = ActiveThrustersUnique.Count;
            }

            return $"{Grid.DisplayName}\n" +
                   $"NeedsPerTickUpdate={NeedsPerTickUpdate}\n" +
                   $"ActiveThrusters={ActiveThrusters.Count} vs {ActiveThrustersCount}\n" +
                   $"ThrustersChanged={ThrustersChanged}\n" +
                   $"ActiveThrustersUnique={uniqueThrusts}";
        }
    }
}