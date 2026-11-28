using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game.Components;
using VRage.Game.Components.Interfaces;
using VRage.Game.ModAPI;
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

        internal readonly HashSet<MyThrust> ActiveThrusters = new HashSet<MyThrust>();

        private readonly HashSet<IMyShipController> ShipControllers = new HashSet<IMyShipController>();

        private bool HasPhysics = false;

        private bool _isNPCOwned;
        private long _lastCheckedOwner;

        // NOTE: object is re-used, this is called when retrieved from pool.
        public void Init(MyCubeGrid grid)
        {
            try
            {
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
                ShipControllers.Clear();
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
            RareUpdate();
        }

        void BlockAdded(MyCubeBlock block)
        {
            try
            {
                var thrust = block as MyThrust;
                if(thrust != null)
                {
                    if(!RealisticThrustersMod.TestNoThrustEvent)
                    {
                        thrust.ThrustChanged -= Thruster_StrengthChanged; // ensure a single callback
                        thrust.ThrustChanged += Thruster_StrengthChanged;
                        Thruster_StrengthChanged(thrust, 0f, thrust.CurrentStrength);
                    }
                    else
                    {
                        thrust.IsWorkingChanged -= Thruster_WorkingChanged; // ensure a single callback
                        thrust.IsWorkingChanged += Thruster_WorkingChanged;
                        Thruster_WorkingChanged(thrust);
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
                var thrust = block as MyThrust;
                if(thrust != null)
                {
                    if(!RealisticThrustersMod.TestNoThrustEvent)
                    {
                        thrust.ThrustChanged -= Thruster_StrengthChanged;
                    }
                    else
                    {
                        thrust.IsWorkingChanged -= Thruster_WorkingChanged;
                    }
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

                if(ActiveThrusters.Count == 0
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

        void RefreshNeedsPerTickUpdate()
        {
            bool shouldUpdate = RealisticThrusters
                             && ActiveThrusters.Count > 0
                             && !Grid.IsPreview
                             && !Grid.IsStatic
                             && Grid.Physics != null
                             && Grid.Physics.Enabled;

            if(NeedsPerTickUpdate != shouldUpdate)
            {
                NeedsPerTickUpdate = shouldUpdate;

                if(shouldUpdate)
                {
                    RealisticThrustersMod.Instance.GridLogicPerTick.Add(this);
                }
                else
                {
                    // gets removed in the GridLogicPerTick loop, which is faster because it has the index
                }
            }
        }

        void Thruster_WorkingChanged(MyCubeBlock block)
        {
            if(block.IsWorking)
            {
                if(ActiveThrusters.Add((MyThrust)block) && ActiveThrusters.Count == 1)
                {
                    RefreshNeedsPerTickUpdate();
                }
            }
            else
            {
                ActiveThrusters.Remove((MyThrust)block);

                if(ActiveThrusters.Count == 0)
                    NeedsPerTickUpdate = false;
            }
        }

        void Thruster_StrengthChanged(IMyThrust thruster, float oldStrength, float newStrength)
        {
            if(thruster.IsWorking && newStrength > 0)
            {
                if(ActiveThrusters.Add((MyThrust)thruster) && ActiveThrusters.Count == 1)
                {
                    RefreshNeedsPerTickUpdate();
                }
            }
            else
            {
                ActiveThrusters.Remove((MyThrust)thruster);

                if(ActiveThrusters.Count == 0)
                    NeedsPerTickUpdate = false;
            }
        }

        public void PerTickUpdate()
        {
            //if(ActiveThrusters.Count == 0
            //|| Grid.IsPreview
            //|| Grid.IsStatic
            //|| Grid.Physics == null
            //|| !Grid.Physics.Enabled)
            //{
            //    NeedsPerTickUpdate = false;
            //    return;
            //}

            var groupCoM = MyGridPhysicalGroupData.GetGroupSharedProperties(Grid).CoMWorld;
            MatrixD gridMatrix = Grid.WorldMatrix;

            if(RealisticThrustersMod.TestOldCancel) // condition like this to minimize impact from the condition itself
            {
                foreach(MyThrust thruster in ActiveThrusters)
                {
                    float newtons = thruster.BlockDefinition.ForceMagnitude * thruster.CurrentStrength;
                    if(newtons < 0.0001f)
                        continue;

                    Vector3D thrustDir = gridMatrix.GetDirectionVector(Base6Directions.GetOppositeDirection(thruster.Orientation.Forward));
                    Vector3D forceVec = thrustDir * newtons;

                    // cancel the thruster's force at grid-group center of mass
                    Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, -forceVec, groupCoM, null);

                    // apply the thruster's force at its position
                    Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, forceVec, thruster.PositionComp.WorldVolume.Center, null);
                }
            }
            else
            {
                Vector3D totalCancelForce = Vector3D.Zero;

                foreach(MyThrust thruster in ActiveThrusters)
                {
                    float newtons = thruster.BlockDefinition.ForceMagnitude * thruster.CurrentStrength;
                    if(newtons < 0.0001f)
                        continue;

                    Vector3D thrustDir = gridMatrix.GetDirectionVector(Base6Directions.GetOppositeDirection(thruster.Orientation.Forward));
                    Vector3D forceVec = thrustDir * newtons;

                    // cancel the thruster's force at grid-group center of mass
                    totalCancelForce -= forceVec;

                    // apply the thruster's force at its position
                    Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, forceVec, thruster.PositionComp.WorldVolume.Center, null);
                }

                if(totalCancelForce.LengthSquared() > 0)
                    Grid.Physics.AddForce(MyPhysicsForceType.APPLY_WORLD_FORCE, totalCancelForce, groupCoM, null);
            }
        }

        void ShipCtrl_CustomDataChanged(IMyTerminalBlock _unused)
        {
            RefreshShipCtrlCustomData();
        }

        void ShipCtrl_OwnershipChanged(IMyTerminalBlock _unused)
        {
            RefreshShipCtrlCustomData();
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
    }
}