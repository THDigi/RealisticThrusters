using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;
using static VRageRender.MyBillboard;
using CollisionLayers = Sandbox.Engine.Physics.MyPhysics.CollisionLayers;

namespace Digi.RealisticThrusters
{
    public class Rendering
    {
        class PerSideData
        {
            public Vector4 Color;

            /// <summary>
            /// Index for a vector.GetDim() for this direction
            /// </summary>
            public int AxisIndex;

            /// <summary>
            /// Grid-local added thruster positions weighted by their force
            /// </summary>
            public Vector3D ForceWeightedLocalPositions;

            public double TotalForce;

            //public List<Vector3> BlockPositions = new List<Vector3>();

            /// <summary>
            /// Calculated from <see cref="ForceWeightedLocalPositions"/> divided by <see cref="TotalForce"/>.
            /// Local to the grid.
            /// </summary>
            public Vector3D ThrustCenterLocal => ForceWeightedLocalPositions / TotalForce;

            public PerSideData(int axisIndex, Vector4 color)
            {
                AxisIndex = axisIndex;
                Color = color;
            }

            public void Reset()
            {
                //BlockPositions.Clear();
                TotalForce = 0;
                ForceWeightedLocalPositions = Vector3D.Zero;
            }
        }

        /// <summary>
        /// Only currently working thrusters
        /// </summary>
        readonly PerSideData[] PerSideWorking = new PerSideData[6];

        /// <summary>
        /// All thrusters (unfinished, broken, off)
        /// </summary>
        readonly PerSideData[] PerSideAll = new PerSideData[6];

        readonly static MyStringId DotMaterial = MyStringId.GetOrCompute("WhiteDot");
        readonly static MyStringId FlatMaterial = MyStringId.GetOrCompute("Square");
        readonly static MyStringId LineMaterial = FlatMaterial;// MyStringId.GetOrCompute("WeaponLaser");

        const string NumFormat = "###,###,##0.0000";

        readonly List<IHitInfo> TmpHits = new List<IHitInfo>();
        readonly HashSet<IMyGridGroupData> TmpRenderedGroups = new HashSet<IMyGridGroupData>();
        readonly StringBuilder TempSB = new StringBuilder(512);

        public Rendering()
        {
            GridDataCache = new Dictionary<IMyCubeGrid, GridCache>();

            AssignPerSide(Base6Directions.Direction.Right, 0, Color.Red);
            AssignPerSide(Base6Directions.Direction.Left, 0, new Color(255, 175, 45));
            AssignPerSide(Base6Directions.Direction.Up, 1, Color.Lime);
            AssignPerSide(Base6Directions.Direction.Down, 2, new Color(175, 255, 45));
            AssignPerSide(Base6Directions.Direction.Backward, 2, Color.Blue);
            AssignPerSide(Base6Directions.Direction.Forward, 2, new Color(45, 175, 226));
        }

        public void Dispose()
        {
            GridDataCache = null;
        }

        void AssignPerSide(Base6Directions.Direction direction, int axisIndex, Color color)
        {
            int idx = (int)direction;

            PerSideWorking[idx] = new PerSideData(axisIndex, color);
            PerSideAll[idx] = new PerSideData(axisIndex, Desaturate(color, 0.5f));
        }

        static Vector4 ColorTweak(Color color)
        {
            var c = color.ToVector4();
            //c *= 10f;
            //c.W = 1f;
            return c;
        }

        static Color Desaturate(Color color, float reduceBy)
        {
            var hsv = color.ColorToHSVDX11();
            hsv.Y -= reduceBy;
            return hsv.HSVtoColor();
        }

        public void Draw()
        {
            if(MyCubeGrid.ShowCenterOfMass)
            {
                // TODO work with buildinfo to not show duplicated info...
                DrawCenterOfThrust();
            }
            else if(GridDataCache.Count > 0)
            {
                foreach(var val in GridDataCache.Values)
                {
                    val.Dispose(removeFromCache: false); // no remove to avoid collection modified
                }
                GridDataCache.Clear();
            }
        }

        class GridCache
        {
            public readonly IMyCubeGrid Grid;
            public const int TicksBetweenRecalc = 60 * 3;

            public int RecalculateAtTick;
            public Vector3D[] ThrustCenterLocalWorking = new Vector3D[6];
            public Vector3D[] ThrustCenterLocalAll = new Vector3D[6];

            /// <summary>
            /// To avoid recalculating all grids in the same tick
            /// </summary>
            static int GlobalTickOffset = 0;

            public GridCache(IMyCubeGrid grid)
            {
                Grid = grid;
                RecalculateAtTick = MyAPIGateway.Session.GameplayFrameCounter + TicksBetweenRecalc + GlobalTickOffset; // only the first recalc needs to be offset
                GlobalTickOffset = (GlobalTickOffset + 1) % TicksBetweenRecalc;

                Grid.OnMarkForClose += GridClosed;
            }

            public void Dispose(bool removeFromCache = true)
            {
                Grid.OnMarkForClose -= GridClosed;

                if(removeFromCache)
                    GridDataCache.Remove(Grid);
            }

            void GridClosed(IMyEntity ent)
            {
                Dispose();
            }
        }

        static Dictionary<IMyCubeGrid, GridCache> GridDataCache;

        void DrawCenterOfThrust()
        {
            try
            {
                var cam = MyAPIGateway.Session.Camera;
                Vector3D camPos = cam.Position;
                RayD camRay = new RayD(camPos, cam.WorldMatrix.Forward);

                TmpRenderedGroups.Clear();

                foreach(var logic in RealisticThrustersMod.Instance.GridLogic)
                {
                    // MyRenderComponentCubeGrid does many of these checks too, making the same ones here for consistency
                    var grid = logic.Grid;
                    if(grid.IsStatic || grid.Physics == null || !grid.Physics.HasRigidBody)
                        continue;

                    if(!cam.IsInFrustum(grid.PositionComp.WorldAABB))
                        continue;

                    Vector3D groupCoM = MyGridPhysicalGroupData.GetGroupSharedProperties(grid).CoMWorld;

                    #region Check distance and if CoM is visible
                    {
                        double distSqCoM = Vector3D.DistanceSquared(groupCoM, camPos);
                        if(distSqCoM > 200 * 200)
                            continue;

                        bool viewClear = true;
                        if(distSqCoM > 30 * 30)
                        {
                            TmpHits.Clear();
                            MyAPIGateway.Physics.CastRay(camPos, groupCoM, TmpHits, CollisionLayers.DynamicDoubledCollisionLayer);

                            foreach(var hit in TmpHits)
                            {
                                if(hit.HitEntity != grid)
                                {
                                    viewClear = false;
                                    break;
                                }
                            }
                        }

                        if(!viewClear)
                            continue;
                    }
                    #endregion

                    TmpAimed.Clear();
                    MatrixD gridMatrix = grid.PositionComp.WorldMatrixRef;
                    BoundingBox gridLocalBB = grid.PositionComp.LocalAABB;
                    gridLocalBB.Inflate(grid.GridSizeHalfVector);

                    const float thick = 0.025f;

                    bool forceRecalculate = false;
                    GridCache cache;
                    if(!GridDataCache.TryGetValue(grid, out cache))
                    {
                        cache = new GridCache(grid);
                        GridDataCache.Add(grid, cache);
                        forceRecalculate = true;
                    }

                    #region Gather per-thrust data
                    int tick = MyAPIGateway.Session.GameplayFrameCounter;
                    if(forceRecalculate || tick >= cache.RecalculateAtTick)
                    {
                        if(!forceRecalculate)
                            cache.RecalculateAtTick = tick + GridCache.TicksBetweenRecalc;

                        for(int i = 0; i < 6; i++)
                        {
                            PerSideWorking[i].Reset();
                            PerSideAll[i].Reset();
                        }

                        foreach(MyCubeBlock block in grid.GetFatBlocks())
                        {
                            var thruster = block as IMyThrust;
                            if(thruster == null)
                                continue;

                            // must match where the forces are being applied by this mod!
                            Vector3D localPos = (thruster.Max + thruster.Min) * grid.GridSizeHalf;
                            float maxForce = thruster.MaxEffectiveThrust; // includes current atmosphere conditions and modAPI multiplier

                            int idx = (int)thruster.Orientation.Forward;

                            if(thruster.IsWorking)
                            {
                                var dataW = PerSideWorking[idx];
                                dataW.ForceWeightedLocalPositions += localPos * maxForce;
                                dataW.TotalForce += maxForce;
                                //dataW.BlockPositions.Add(localPos);
                            }

                            var dataA = PerSideAll[idx];
                            dataA.ForceWeightedLocalPositions += localPos * maxForce;
                            dataA.TotalForce += maxForce;
                            //dataA.BlockPositions.Add(localPos);
                        }

                        for(int i = 0; i < 6; i++)
                        {
                            var data = PerSideWorking[i];
                            if(Math.Abs(data.TotalForce) < 1e-9)
                                cache.ThrustCenterLocalWorking[i] = new Vector3D(double.NaN);
                            else
                                cache.ThrustCenterLocalWorking[i] = data.ThrustCenterLocal;
                        }

                        for(int i = 0; i < 6; i++)
                        {
                            var data = PerSideAll[i];
                            if(Math.Abs(data.TotalForce) < 1e-9)
                                cache.ThrustCenterLocalAll[i] = new Vector3D(double.NaN);
                            else
                                cache.ThrustCenterLocalAll[i] = data.ThrustCenterLocal;
                        }

                        //MyCubeBlock refBlock = grid.MainCockpit
                        //                    ?? grid.MainRemoteControl
                        //                    ?? ((IMyCubeGrid)grid).ControlSystem.CurrentShipController as MyCubeBlock
                        //                    ?? grid.OccupiedBlocks.FirstOrDefault()
                        //                    ?? grid.GetFatBlocks<MyShipController>().FirstOrDefault(); // TODO include in said cache too
                        //MyBlockOrientation shipOrient = refBlock?.Orientation ?? new MyBlockOrientation();
                    }
                    #endregion

                    #region Draw group CoM
                    // draw group CoM as game doesn't show it
                    // only render once per group
                    var gridGroup = grid.GetGridGroup(GridLinkTypeEnum.Physical);
                    if(TmpRenderedGroups.Add(gridGroup))
                    {
                        Vector3D groupCoMOnTop = groupCoM;
                        float depth = ConvertToAlwaysOnTop(ref groupCoMOnTop);

                        Vector4 centerColor = ColorTweak(Color.Magenta);
                        Vector4 lineColor = ColorTweak(Color.Magenta);

                        float dotRadius = thick * 4;
                        //MyTransparentGeometry.AddPointBillboard(DotMaterial, centerColor, groupCoM, dotRadius, 0, blendType: BlendTypeEnum.PostPP);
                        MyTransparentGeometry.AddPointBillboard(DotMaterial, centerColor, groupCoMOnTop, dotRadius * depth, 0, blendType: BlendTypeEnum.PostPP);

                        for(int dirIdx = 0; dirIdx < 6; dirIdx += 2)
                        {
                            Vector3D dirVec = gridMatrix.GetDirectionVector((Base6Directions.Direction)dirIdx);
                            int axisIdx = dirIdx / 2;

                            Vector3D lineStart = SnapToBoxFace(gridLocalBB, groupCoM, dirVec, gridMatrix);
                            Vector3D lineEnd = SnapToBoxFace(gridLocalBB, groupCoM, -dirVec, gridMatrix);

                            AimedAtLine(lineStart, lineEnd, camRay, "Group center of mass");

                            //MyTransparentGeometry.AddLineBillboard(LineMaterial, lineColor, lineStart, (lineEnd - lineStart), 1f, thick, blendType: BlendTypeEnum.PostPP);
                            //MyTransparentGeometry.AddPointBillboard(DotMaterial, lineColor, lineEnd, thick, 0, blendType: BlendTypeEnum.PostPP);

                            ConvertToAlwaysOnTop(ref lineStart);
                            ConvertToAlwaysOnTop(ref lineEnd);
                            MyTransparentGeometry.AddLineBillboard(LineMaterial, lineColor, lineStart, (lineEnd - lineStart), 1f, thick * depth, blendType: BlendTypeEnum.PostPP);

                            // round both line ends
                            MyTransparentGeometry.AddPointBillboard(DotMaterial, lineColor, lineStart, thick * depth, 0, blendType: BlendTypeEnum.PostPP);
                            MyTransparentGeometry.AddPointBillboard(DotMaterial, lineColor, lineEnd, thick * depth, 0, blendType: BlendTypeEnum.PostPP);
                        }

                        /*
                        var aimTarget = new BoundingSphereD(groupCoM, thick * 3);
                        double? hitDist = camRay.Intersects(aimTarget);
                        if(hitDist.HasValue)
                        {
                            TempSB.Clear().Append("Group center of mass").Append('\n');

                            //var biggestGrid = grid.GetBiggestGridInGroup();
                            //Vector3D distanceVec = (biggestGrid.PositionComp.WorldAABB.Center - groupCoM);
                            //TempSB.Append("Distance from biggest grid's geometric center:\n");
                            //TempSB.Append("  X: ").Append(distanceVec.Dot(gridMatrix.Right).ToString(NumFormat)).Append(" m\n");
                            //TempSB.Append("  Y: ").Append(distanceVec.Dot(gridMatrix.Up).ToString(NumFormat)).Append(" m\n");
                            //TempSB.Append("  Z: ").Append(distanceVec.Dot(gridMatrix.Backward).ToString(NumFormat)).Append(" m\n");

                            TempSB.Length -= 1; // remove last newline

                            DrawTextAtWorld(groupCoM, TempSB.ToString(), Color.White, scaleWithDistance: true);
                        }
                        */
                    }
                    #endregion

                    float pulse = Pulse(0.8f, 1.5f, 0.5f);

                    bool shiftHeld = MyAPIGateway.Input.IsAnyShiftKeyPressed();

                    #region Draw per-side center of thrust
                    Vector3D[] thrustCenters = shiftHeld ? cache.ThrustCenterLocalAll : cache.ThrustCenterLocalWorking;

                    for(int i = 0; i < 6; i++)
                    {
                        Vector3D thrustCenterLocal = thrustCenters[i];
                        if(double.IsNaN(thrustCenterLocal.X))
                            continue;

                        Vector3D thrustCenter = Vector3D.Transform(thrustCenterLocal, ref gridMatrix);

                        var dir = (Base6Directions.Direction)i;
                        Vector3D forceDir = gridMatrix.GetDirectionVector(dir);

                        Vector3D lineStart = thrustCenter;
                        Vector3D lineEnd = SnapToBoxFace(gridLocalBB, thrustCenter, forceDir, gridMatrix);

                        // offset start towards groupCOM
                        //lineStart += forceDir * Vector3D.Dot(groupCoM - lineStart, forceDir);

                        AimedAtLine(lineStart, lineEnd, camRay, shiftHeld ? "Center of thrust (all)" : "Center of thrust (working)\n(hold Shift to include non-working)");

                        //Vector3D lineDirVec = (groupCoM - lineStart);
                        //lineDirVec = forceDir * Vector3D.Dot(lineDirVec, forceDir); // project, aka remove other directions from dirVec

                        Vector3D perpendicular = Vector3D.CalculatePerpendicularVector(forceDir);
                        Vector3D coneRadiusVec = perpendicular * (thick * 8);
                        Vector3D coneHeightVec = forceDir * (thick * 15);
                        Vector3D conePosOffset = coneHeightVec * -0.25;

                        var color = (shiftHeld ? PerSideAll[i] : PerSideWorking[i]).Color;

                        /*
                        Vector4 colorUnobstructed = ColorTweak(color);
                        MyTransparentGeometry.AddLineBillboard(LineMaterial, colorUnobstructed, lineStart, (lineEnd - lineStart), 1f, thick, BlendTypeEnum.PostPP);
                        DrawThrustCone(lineStart + conePosOffset, coneRadiusVec, coneHeightVec, colorUnobstructed);
                        */

                        {
                            Vector3D lineStartTop = lineStart;
                            Vector3D lineEndTop = lineEnd;
                            Vector3D thrustCenterTop = thrustCenter;
                            float depth = ConvertToAlwaysOnTop(ref lineStartTop);
                            ConvertToAlwaysOnTop(ref lineEndTop);
                            ConvertToAlwaysOnTop(ref thrustCenterTop);

                            Vector4 colorSeeThrough = ColorTweak(color);
                            MyTransparentGeometry.AddLineBillboard(LineMaterial, colorSeeThrough, lineStartTop, (lineEndTop - lineStartTop), 1f, thick * depth, BlendTypeEnum.PostPP);

                            DrawThrustCone(thrustCenterTop + conePosOffset * depth, coneRadiusVec * depth, coneHeightVec * depth, colorSeeThrough);

                            // round off the line end
                            MyTransparentGeometry.AddPointBillboard(DotMaterial, colorSeeThrough, lineEndTop, thick * depth, 0, blendType: BlendTypeEnum.PostPP);
                        }

                        /*
                        var aimTarget = new BoundingSphereD(lineStart, thick * 3);
                        double? hitDist = camRay.Intersects(aimTarget);
                        if(hitDist.HasValue)
                        {
                            foreach(var local in data.BlockPositions)
                            {
                                Vector3D thrusterPos = Vector3D.Transform(local, ref gridMatrix);
                                MyTransparentGeometry.AddLineBillboard(LineMaterial, data.Color * pulse, thrusterPos, (lineStart - thrusterPos), 1f, thick * 0.5f, BlendTypeEnum.AdditiveTop);
                                MyTransparentGeometry.AddPointBillboard(DotMaterial, data.Color * pulse, thrusterPos, thick * 0.25f, 0, blendType: BlendTypeEnum.AdditiveTop);
                            }

                            var nameDir = GetThrustDirectionName(shipOrient.TransformDirection(dir));
                            TempSB.Clear().Append("Center of thrust for ").Append(nameDir.ToLower()).Append(" side \n");

                            var perp1 = Base6Directions.GetPerpendicular(dir);
                            var perp2 = Base6Directions.GetCross(dir, perp1);

                            Vector3D distanceVec = thrustCenter - groupCoM;
                            double onAxis = Vector3D.Dot(distanceVec, gridMatrix.GetDirectionVector(dir));
                            double distP1 = Vector3D.Dot(distanceVec, gridMatrix.GetDirectionVector(perp1));
                            double distP2 = Vector3D.Dot(distanceVec, gridMatrix.GetDirectionVector(perp2));

                            if(distP1 < 0)
                            {
                                distP1 = -distP1;
                                perp1 = Base6Directions.GetOppositeDirection(perp1);
                            }

                            if(distP2 < 0)
                            {
                                distP2 = -distP2;
                                perp2 = Base6Directions.GetOppositeDirection(perp2);
                            }

                            string axisLabel = nameDir;
                            if(onAxis < 0)
                            {
                                onAxis = -onAxis;
                                axisLabel = GetThrustDirectionName(shipOrient.TransformDirection(Base6Directions.GetOppositeDirection(dir)));
                            }

                            string distP1label = GetThrustDirectionName(shipOrient.TransformDirection(perp1));
                            string distP2label = GetThrustDirectionName(shipOrient.TransformDirection(perp2));

                            TempSB.Append("Distances relative to Group CoM:\n");
                            TempSB.Append("  ").Append(distP1label).Append(": ").Append(distP1.ToString(NumFormat)).Append(" m\n");
                            TempSB.Append("  ").Append(distP2label).Append(": ").Append(distP2.ToString(NumFormat)).Append(" m\n");
                            TempSB.Append("  ").Append(axisLabel).Append(": ").Append(onAxis.ToString(NumFormat)).Append(" m\n");

                            TempSB.Length -= 1; // remove last newline

                            DrawTextAtWorld(lineStart, TempSB.ToString(), Color.White, scaleWithDistance: true);
                        }
                        */
                    }
                    #endregion

                    #region Draw aimed info
                    if(TmpAimed.Count > 0)
                    {
                        AimInfo closestAim = default(AimInfo);
                        double closestDistSq = double.MaxValue;

                        foreach(AimInfo aim in TmpAimed)
                        {
                            double distSq = Vector3D.DistanceSquared(aim.Point, camPos);
                            if(closestDistSq > distSq)
                            {
                                closestDistSq = distSq;
                                closestAim = aim;
                            }
                        }

                        if(closestAim.Info != null)
                        {
                            DrawTextAtWorld(closestAim.Point, closestAim.Info, Color.White, scaleWithDistance: true);
                        }
                    }
                    #endregion
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }

            TmpHits.Clear();
            TmpRenderedGroups.Clear();
        }

        readonly List<AimInfo> TmpAimed = new List<AimInfo>();

        struct AimInfo
        {
            public Vector3D Point;
            public string Info;
        }

        void AimedAtLine(Vector3D lineStart, Vector3D lineEnd, RayD aimRay, string info)
        {
            const double MaxDistance = 50;
            const double AimableRadius = 0.5;

            Vector3D lineDir = lineEnd - lineStart;
            double lineLen = lineDir.Normalize();

            Vector3D point, ignore;
            if(!ClosestPointsOnLines(out point, out ignore, lineEnd, lineDir, aimRay.Position, aimRay.Direction))
                return;

            if(Vector3D.DistanceSquared(point, aimRay.Position) > MaxDistance * MaxDistance)
                return;

            // check if point is on the line
            double distanceAlongLine = Vector3D.Dot(lineEnd - point, lineDir);
            if(distanceAlongLine <= 0 || distanceAlongLine > lineLen)
                return;

            // check if aimed line is close enough to the other line
            double radiusSq = Vector3D.Cross(aimRay.Direction, point - aimRay.Position).LengthSquared(); // from MyUtils.GetPointLineDistance
            if(radiusSq <= AimableRadius * AimableRadius)
            {
                TmpAimed.Add(new AimInfo()
                {
                    Point = point,
                    Info = info,
                });
            }
        }

        static string GetThrustDirectionName(Base6Directions.Direction dir)
        {
            switch(dir)
            {
                case Base6Directions.Direction.Right: return "Right";
                case Base6Directions.Direction.Left: return "Left";
                case Base6Directions.Direction.Up: return "Top";
                case Base6Directions.Direction.Down: return "Bottom";
                case Base6Directions.Direction.Backward: return "Back";
                case Base6Directions.Direction.Forward: return "Front";
                default: return "UNKNOWN";
            }
        }

        static Vector3D SnapToBoxFace(BoundingBox localBB, Vector3D worldPos, Vector3D worldDir, MatrixD gridWorld)
        {
            Vector3D d;
            d.X = Vector3D.Dot(worldDir, gridWorld.Right);
            d.Y = Vector3D.Dot(worldDir, gridWorld.Up);
            d.Z = Vector3D.Dot(worldDir, gridWorld.Backward);
            Vector3D a = Vector3D.Abs(d);

            Vector3D axis;
            double face;

            if(a.X >= a.Y && a.X >= a.Z)
            {
                axis = gridWorld.Right;
                face = d.X > 0 ? localBB.Max.X : localBB.Min.X;
            }
            else if(a.Y >= a.Z)
            {
                axis = gridWorld.Up;
                face = d.Y > 0 ? localBB.Max.Y : localBB.Min.Y;
            }
            else
            {
                axis = gridWorld.Backward;
                face = d.Z > 0 ? localBB.Max.Z : localBB.Min.Z;
            }

            double current = Vector3D.Dot(worldPos - gridWorld.Translation, axis);

            return worldPos + axis * (face - current);
        }

        void DrawThrustCone(Vector3D pointPosition, Vector3D perpendicularScaled, Vector3D heightScaled, Vector4 color)
        {
            const int wireDivideRatio = 8;
            Vector3 axis = heightScaled;
            axis.Normalize();

            float angleStep = (float)(Math.PI * 2.0 / (double)wireDivideRatio);
            MyQuadD quad = default(MyQuadD);

            for(int i = 0; i < wireDivideRatio; i++)
            {
                float angle = i * angleStep;
                float angle2 = (i + 1) * angleStep;
                quad.Point0 = pointPosition + heightScaled + Vector3.Transform(perpendicularScaled, Matrix.CreateFromAxisAngle(axis, angle));
                quad.Point1 = pointPosition + heightScaled + Vector3.Transform(perpendicularScaled, Matrix.CreateFromAxisAngle(axis, angle2));
                quad.Point2 = pointPosition;
                quad.Point3 = pointPosition;
                MyTransparentGeometry.AddQuad(FlatMaterial, ref quad, color, ref Vector3D.Zero, blendType: BlendTypeEnum.PostPP);
                // TODO use triangle billboard instead?
            }
        }

        public void DrawDebug()
        {
            try
            {
                var material = MyStringId.GetOrCompute("WhiteDot");

                bool blink = MyAPIGateway.Session.GameplayFrameCounter % 60 > 30;

                foreach(var logic in RealisticThrustersMod.Instance.GridLogicPerTick)
                {
                    if(logic.Grid.MarkedForClose)
                        continue;

                    MyCubeGrid hasDisconnected = null;

                    foreach(var thruster in logic.ActiveThrusters)
                    {
                        if(thruster.CubeGrid != logic.Grid)
                        {
                            Vector4 color = (blink ? Color.Red : Color.Blue).ToVector4() * 10;
                            var sphere = thruster.PositionComp.WorldVolume;
                            MyTransparentGeometry.AddPointBillboard(material, color,
                                sphere.Center, (float)sphere.Radius, 0f,
                                blendType: BlendTypeEnum.AdditiveTop);

                            MyTransparentGeometry.AddLineBillboard(material, color, sphere.Center, (logic.Grid.PositionComp.WorldVolume.Center - sphere.Center), 1f, 0.5f, BlendTypeEnum.AdditiveTop);

                            hasDisconnected = thruster.CubeGrid;
                        }
                    }

                    foreach(var thruster in logic.Grid.GetFatBlocks<MyThrust>())
                    {
                        bool active = logic.ActiveThrusters.Contains(thruster);
                        var sphere = thruster.PositionComp.WorldVolume;
                        MyTransparentGeometry.AddPointBillboard(material, (active ? Color.Lime : Color.Red),
                            sphere.Center, (float)sphere.Radius / 2f, 0f,
                            blendType: BlendTypeEnum.AdditiveTop);
                    }

                    if(hasDisconnected != null)
                        MyAPIGateway.Utilities.ShowNotification($"Unexpected disconneced thrusters! {logic.Grid.DisplayName} and {hasDisconnected.DisplayName}", 16, MyFontEnum.Red);
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        const float DepthRatio = 0.01f;

        // TODO use parenting to camera...
        static float ConvertToAlwaysOnTop(ref Vector3D vector)
        {
            MatrixD camMatrix = MyAPIGateway.Session.Camera.WorldMatrix;
            vector = camMatrix.Translation + ((vector - camMatrix.Translation) * DepthRatio);
            return DepthRatio;
        }

        void DrawTextAtWorld(Vector3D worldPos, string text, Color color, float scale = 0.75f, bool scaleWithDistance = false)
        {
            var cam = MyAPIGateway.Session.Camera;
            var screen = cam.WorldToScreen(ref worldPos);

            MatrixD viewProj = cam.ViewMatrix * cam.ProjectionMatrix;

            Vector4D clip;
            Vector4D.Transform(ref worldPos, ref viewProj, out clip);
            if(clip.W <= 0)
                return; // behind the camera

            // -1..1, Y up
            double ndcX = clip.X / clip.W;
            double ndcY = clip.Y / clip.W;

            Vector2 vp = cam.ViewportSize;
            var pixels = new Vector2(
                (float)((ndcX * 0.5 + 0.5) * vp.X),
                (float)((1.0 - (ndcY * 0.5 + 0.5)) * vp.Y));

            Vector2 pos2D = MyScreenSpace.PixelsToNormalized(pixels);

            const float refHeightPxAtScale1 = 12f;
            if(scaleWithDistance)
            {
                float originalScale = scale;
                float pxPerMeter = (float)(cam.ProjectionMatrix.M22 * 0.5 * cam.ViewportSize.Y / clip.W);
                // M22 = 1 / tan(verticalFov / 2), so FOV is handled automatically

                float worldTextHeight = 0.5f;
                float targetPx = worldTextHeight * pxPerMeter;

                // convert to a scale using a measured reference
                scale = targetPx / refHeightPxAtScale1;
                scale = MathHelper.Clamp(scale, 0.4f, 1f) * originalScale;
            }

            Vector2 textSize = MyScreenSpaceText.Measure(MyFontEnum.Debug, text, scale);

            textSize += MyScreenSpace.PixelSizeToNormalized(new Vector2(16, 16));
            float bgOpacity = MyAPIGateway.Session?.Config?.UIBkOpacity ?? 0.75f;

            MyScreenSpaceSprite.Draw(FlatMaterial, pos2D, textSize, new Color(41, 54, 62) * bgOpacity, MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_CENTER);

            MyScreenSpaceText.Draw(MyFontEnum.Debug, text, pos2D, scale, color, MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_CENTER);
        }

        /// <summary>
        /// Pulse between <paramref name="min"/> to <paramref name="max"/> and back to <paramref name="min"/>, <paramref name="freq"/> times per second.
        /// <para><paramref name="seconds"/> is optional, if not provided it will use game time (affected by sim speed and pause).</para>
        /// </summary>
        public static float Pulse(float min, float max, float freq, float seconds = -1)
        {
            if(seconds <= 0)
                seconds = MyAPIGateway.Session.GameplayFrameCounter / 60f;

            float sin = (float)Math.Sin(Math.PI * 2 * seconds * freq);
            float ratio = (sin + 1) * 0.5f;
            return MathHelper.Lerp(min, max, ratio);
        }

        /// <summary>
        /// From https://stackoverflow.com/questions/22303495/translate-python-in-to-unity-c-sharp-maths-or-how-to-find-shortest-distance-be
        /// </summary>
        public static bool ClosestPointsOnLines(out Vector3D closestPointLine1, out Vector3D closestPointLine2,
            Vector3D linePoint1, Vector3D lineVec1, Vector3D linePoint2, Vector3D lineVec2)
        {
            closestPointLine1 = Vector3D.Zero;
            closestPointLine2 = Vector3D.Zero;

            float a = Vector3.Dot(lineVec1, lineVec1);
            float b = Vector3.Dot(lineVec1, lineVec2);
            float e = Vector3.Dot(lineVec2, lineVec2);

            float d = a * e - b * b;

            if(d == 0.0f) // lines are parallel
                return false;

            Vector3 r = linePoint1 - linePoint2;
            float c = Vector3.Dot(lineVec1, r);
            float f = Vector3.Dot(lineVec2, r);

            float s = (b * f - c * e) / d;
            float t = (a * f - c * b) / d;

            closestPointLine1 = linePoint1 + lineVec1 * s;
            closestPointLine2 = linePoint2 + lineVec2 * t;
            return true;
        }

    }
}
