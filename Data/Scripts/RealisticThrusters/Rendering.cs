using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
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

            public Vector3D ForceWeightedPositions;
            public double TotalForce;
            public List<Vector3> ThrusterPositions = new List<Vector3>();

            public PerSideData(int axisIndex, Vector4 lineColor)
            {
                AxisIndex = axisIndex;
                Color = lineColor;
            }

            public void Reset()
            {
                ThrusterPositions.Clear();
                TotalForce = 0;
                ForceWeightedPositions = Vector3D.Zero;
            }
        }

        readonly PerSideData[] PerSideDatas = new PerSideData[6];

        readonly MyStringId LineMaterial = MyStringId.GetOrCompute("WeaponLaser");
        readonly MyStringId DotMaterial = MyStringId.GetOrCompute("WhiteDot");
        readonly MyStringId FlatMaterial = MyStringId.GetOrCompute("Square");

        readonly List<IHitInfo> TmpHits = new List<IHitInfo>();

        public Rendering()
        {
            PerSideDatas[(int)Base6Directions.Direction.Right] = new PerSideData(0, Color.Red);
            PerSideDatas[(int)Base6Directions.Direction.Left] = new PerSideData(0, new Color(255, 175, 45));
            PerSideDatas[(int)Base6Directions.Direction.Up] = new PerSideData(1, Color.Lime);
            PerSideDatas[(int)Base6Directions.Direction.Down] = new PerSideData(1, new Color(175, 255, 45));
            PerSideDatas[(int)Base6Directions.Direction.Backward] = new PerSideData(2, Color.Blue);
            PerSideDatas[(int)Base6Directions.Direction.Forward] = new PerSideData(2, new Color(45, 175, 226));
        }

        public void Draw()
        {
            if(MyCubeGrid.ShowCenterOfMass)
            {
                DrawCenterOfThrust();
            }

            if(RealisticThrustersMod.TestDebugDraw)
            {
                DrawDebug();
            }
        }

        void DrawCenterOfThrust()
        {
            try
            {
                var cam = MyAPIGateway.Session.Camera;
                Vector3D camPos = cam.Position;
                RayD camRay = new RayD(camPos, cam.WorldMatrix.Forward);

                float pulse = Pulse(0.8f, 1.5f, 0.5f);

                foreach(var logic in RealisticThrustersMod.Instance.GridLogic)
                {
                    // MyRenderComponentCubeGrid does many of these checks too, making the same ones here for consistency

                    if(logic.Grid.IsStatic || logic.Grid.Physics == null || !logic.Grid.Physics.HasRigidBody)
                        continue;

                    Vector3D groupCoM = MyGridPhysicalGroupData.GetGroupSharedProperties(logic.Grid).CoMWorld;
                    double distSq = Vector3D.DistanceSquared(groupCoM, camPos);

                    if(distSq > 200 * 200)
                        continue;

                    bool viewClear = true;
                    if(distSq > 30 * 30)
                    {
                        TmpHits.Clear();
                        MyAPIGateway.Physics.CastRay(camPos, groupCoM, TmpHits, CollisionLayers.DynamicDoubledCollisionLayer);

                        foreach(var hit in TmpHits)
                        {
                            if(hit.HitEntity != logic.Grid)
                            {
                                viewClear = false;
                                break;
                            }
                        }
                    }

                    if(!viewClear)
                        continue;

                    for(int i = 0; i < 6; i++)
                    {
                        PerSideDatas[i].Reset();
                    }

                    MatrixD gridMatrix = logic.Grid.PositionComp.WorldMatrixRef;

                    foreach(var thruster in logic.Grid.GetFatBlocks<MyThrust>())
                    {
                        // must match where the forces are being applied by this mod!
                        Vector3D localPos = (thruster.Max + thruster.Min) * logic.Grid.GridSizeHalf;
                        float force = thruster.BlockDefinition.ForceMagnitude;

                        int idx = (int)thruster.Orientation.Forward;
                        var data = PerSideDatas[idx];
                        data.ForceWeightedPositions += localPos * force;
                        data.TotalForce += force;
                        data.ThrusterPositions.Add(localPos);
                    }

                    BoundingBox gridBB = logic.Grid.PositionComp.LocalAABB;
                    float thick = logic.Grid.GridSizeEnum == MyCubeSize.Large ? 0.25f : 0.05f;
                    const float OnTopAlpha = 0.6f;

                    // draw group CoM as game doesn't show it
                    {
                        Vector3D groupCoMOnTop = groupCoM;
                        float depth = ConvertToAlwaysOnTop(ref groupCoMOnTop);

                        MyTransparentGeometry.AddPointBillboard(DotMaterial, Color.White, groupCoM, thick, 0, blendType: BlendTypeEnum.PostPP);
                        MyTransparentGeometry.AddPointBillboard(DotMaterial, Color.White * OnTopAlpha, groupCoMOnTop, thick * depth, 0, blendType: BlendTypeEnum.PostPP);

                        float lineLen = thick * 10;
                        float lineThick = thick * 0.5f;
                        for(int i = 0; i < 6; i += 2)
                        {
                            var dir = gridMatrix.GetDirectionVector((Base6Directions.Direction)i);
                            MyTransparentGeometry.AddLineBillboard(LineMaterial, Color.Magenta, groupCoM - dir * lineLen, dir * lineLen, 2f, lineThick, blendType: BlendTypeEnum.PostPP);
                            MyTransparentGeometry.AddLineBillboard(LineMaterial, Color.Magenta * OnTopAlpha, groupCoMOnTop - dir * (lineLen * depth), dir * (lineLen * depth), 2f, lineThick * depth, blendType: BlendTypeEnum.PostPP);
                        }

                        var aimTarget = new BoundingSphereD(groupCoM, thick * 3);
                        double? hitDist = camRay.Intersects(aimTarget);
                        if(hitDist.HasValue)
                        {
                            DrawTextAtWorld(groupCoM, "Combined center of mass", Color.Yellow, scaleWithDistance: true);
                        }
                    }

                    //MyBlockOrientation shipOrientationRef = logic.Grid.MainCockpit?.Orientation ?? logic.Grid.MainRemoteControl?.Orientation ?? new MyBlockOrientation();

                    for(int i = 0; i < 6; i++)
                    {
                        var data = PerSideDatas[i];
                        if(Math.Abs(data.TotalForce) < 1e-9)
                            continue;

                        Vector3D thrustCenter = Vector3D.Transform(data.ForceWeightedPositions / data.TotalForce, ref gridMatrix);

                        var dir = (Base6Directions.Direction)i;
                        Vector3D forceDir = gridMatrix.GetDirectionVector(dir);

                        Vector3D lineStart = SnapToBoxFace(gridBB, thrustCenter, forceDir, gridMatrix);
                        Vector3D lineDirVec = (groupCoM - lineStart);
                        lineDirVec = forceDir * Vector3D.Dot(lineDirVec, forceDir); // project, aka remove other directions from dirVec

                        MyTransparentGeometry.AddLineBillboard(LineMaterial, data.Color, lineStart, lineDirVec, 1f, thick, BlendTypeEnum.PostPP);

                        Vector3D perpendicular = Vector3D.CalculatePerpendicularVector(forceDir);
                        Vector3D conePosOffset = forceDir * -thick; // offset to blend with the line
                        Vector3D coneRadiusVec = perpendicular * (thick * 2);
                        Vector3D coneHeightVec = forceDir * (thick * 3);
                        DrawThrustCone(lineStart + conePosOffset, coneRadiusVec, coneHeightVec, data.Color);

                        {
                            Vector3D centerWorldOnTop = lineStart;
                            float depth = ConvertToAlwaysOnTop(ref centerWorldOnTop);

                            Vector4 colorOnTop = data.Color * OnTopAlpha;
                            MyTransparentGeometry.AddLineBillboard(LineMaterial, colorOnTop, centerWorldOnTop, lineDirVec * depth, 1f, thick * depth, BlendTypeEnum.PostPP);

                            DrawThrustCone(centerWorldOnTop + conePosOffset * depth, coneRadiusVec * depth, coneHeightVec * depth, data.Color);
                        }

                        var aimTarget = new BoundingSphereD(lineStart, thick * 3);
                        double? hitDist = camRay.Intersects(aimTarget);
                        if(hitDist.HasValue)
                        {
                            foreach(var local in data.ThrusterPositions)
                            {
                                Vector3D thrusterPos = Vector3D.Transform(local, ref gridMatrix);
                                MyTransparentGeometry.AddLineBillboard(LineMaterial, data.Color * pulse, thrusterPos, (lineStart - thrusterPos), 1f, thick * 0.5f, BlendTypeEnum.AdditiveTop);
                                MyTransparentGeometry.AddPointBillboard(DotMaterial, data.Color * pulse, thrusterPos, thick * 0.25f, 0, blendType: BlendTypeEnum.AdditiveTop);
                            }

                            DrawTextAtWorld(lineStart, "Center of thrust", Color.Yellow, scaleWithDistance: true);
                        }
                    }
                }
            }
            catch(Exception e)
            {
                Log.Error(e);
            }

            TmpHits.Clear();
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

        void DrawDebug()
        {
            try
            {
                var material = MyStringId.GetOrCompute("WhiteDot");

                foreach(var logic in RealisticThrustersMod.Instance.GridLogicPerTick)
                {
                    if(logic.Grid.MarkedForClose)
                        continue;

                    foreach(var thruster in logic.Grid.GetFatBlocks<MyThrust>())
                    {
                        bool active = logic.ActiveThrusters.Contains(thruster);
                        var sphere = thruster.PositionComp.WorldVolume;
                        MyTransparentGeometry.AddPointBillboard(material, (active ? Color.Lime : Color.Red),
                            sphere.Center, (float)sphere.Radius / 2f, 0f,
                            blendType: BlendTypeEnum.AdditiveTop);
                    }
                }

                //foreach(var logic in RealisticThrustersMod.Instance.GridLogic)
                //{
                //    var pos = logic.Grid.PositionComp.WorldVolume.Center;
                //    var screen = MyAPIGateway.Session.Camera.WorldToScreen(ref pos);

                //    Vector2 pos2D;
                //    if(TryWorldToNormalized(pos, out pos2D))
                //    {
                //        MyScreenSpaceText.Draw(MyFontEnum.Debug, logic.ToString(), pos2D, 0.75f, Color.Yellow, MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_CENTER);
                //    }
                //}
            }
            catch(Exception e)
            {
                Log.Error(e);
            }
        }

        const float DepthRatio = 0.01f;

        static float ConvertToAlwaysOnTop(ref Vector3D vector)
        {
            MatrixD camMatrix = MyAPIGateway.Session.Camera.WorldMatrix;
            vector = camMatrix.Translation + ((vector - camMatrix.Translation) * DepthRatio);
            return DepthRatio;
        }

        void DrawTextAtWorld(Vector3D worldPos, string text, Color color, bool scaleWithDistance = false)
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
            float scale = 0.6f;
            if(scaleWithDistance)
            {
                float pxPerMeter = (float)(cam.ProjectionMatrix.M22 * 0.5 * cam.ViewportSize.Y / clip.W);
                // M22 = 1 / tan(verticalFov / 2), so FOV is handled automatically

                float worldTextHeight = 0.5f;
                float targetPx = worldTextHeight * pxPerMeter;

                // convert to a scale using a measured reference
                scale = targetPx / refHeightPxAtScale1;
                scale = MathHelper.Clamp(scale, 0.4f, 1f);
            }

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
    }
}
