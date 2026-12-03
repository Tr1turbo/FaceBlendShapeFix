using System.Diagnostics;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    internal static class PreviewMeshBuilder
    {
        internal sealed class CompensateScratch
        {
            private Mesh _cachedVertexMesh;
            private Vector3[] _vertices;
            private int _bufferVertexCount;
            internal Vector3[] DeltaVertices;
            internal Vector3[] DeltaNormals;
            internal Vector3[] DeltaTangents;
            internal Vector3[] LeftVertices;
            internal Vector3[] LeftNormals;
            internal Vector3[] LeftTangents;
            internal Vector3[] RightVertices;
            internal Vector3[] RightNormals;
            internal Vector3[] RightTangents;

            internal Vector3[] GetVertices(Mesh source)
            {
                if (!ReferenceEquals(_cachedVertexMesh, source) || _vertices == null || _vertices.Length != source.vertexCount)
                {
                    _cachedVertexMesh = source;
                    _vertices = source.vertices;
                }
                return _vertices;
            }

            internal void EnsureBuffers(int vertexCount, bool needLeft, bool needRight)
            {
                if (_bufferVertexCount != vertexCount || DeltaVertices == null)
                {
                    _bufferVertexCount = vertexCount;
                    DeltaVertices = new Vector3[vertexCount];
                    DeltaNormals = new Vector3[vertexCount];
                    DeltaTangents = new Vector3[vertexCount];
                    LeftVertices = LeftNormals = LeftTangents = null;
                    RightVertices = RightNormals = RightTangents = null;
                }

                if (needLeft && LeftVertices == null)
                {
                    LeftVertices = new Vector3[vertexCount];
                    LeftNormals = new Vector3[vertexCount];
                    LeftTangents = new Vector3[vertexCount];
                }

                if (needRight && RightVertices == null)
                {
                    RightVertices = new Vector3[vertexCount];
                    RightNormals = new Vector3[vertexCount];
                    RightTangents = new Vector3[vertexCount];
                }
            }

            internal void Clear()
            {
                _cachedVertexMesh = null;
                _vertices = null;
                _bufferVertexCount = 0;
                DeltaVertices = DeltaNormals = DeltaTangents = null;
                LeftVertices = LeftNormals = LeftTangents = null;
                RightVertices = RightNormals = RightTangents = null;
            }
        }

        internal static int AppendCompensateShape(
            Mesh source,
            Mesh target,
            int sourceIndex,
            float smoothWidth,
            bool positive,
            bool split,
            CompensateScratch scratch = null)
        {
            int frameCount = source.GetBlendShapeFrameCount(sourceIndex);
            if (frameCount <= 0) return -1;

            Stopwatch stopwatch = Stopwatch.StartNew();
            string name = source.GetBlendShapeName(sourceIndex);
            string dir = positive ? ".pos" : ".neg";
            string suffix = ".__fbf.comp";
            for (int serial = 1; HasCompensateName(target, name + suffix + dir, split); serial++)
                suffix = ".__fbf.comp." + serial;

            int first = target.blendShapeCount;
            int vertexCount = source.vertexCount;
            int targetFrame = frameCount - 1;
            const float frameWeight = 100f;

            scratch ??= new CompensateScratch();
            scratch.EnsureBuffers(vertexCount, needLeft: split || !positive, needRight: split);

            source.GetBlendShapeFrameVertices(
                sourceIndex,
                targetFrame,
                scratch.DeltaVertices,
                scratch.DeltaNormals,
                scratch.DeltaTangents);

            if (!split)
            {
                if (positive)
                {
                    target.AddBlendShapeFrame(
                        name + suffix + dir,
                        frameWeight,
                        scratch.DeltaVertices,
                        scratch.DeltaNormals,
                        scratch.DeltaTangents);
                }
                else
                {
                    var dv = scratch.DeltaVertices;
                    var dn = scratch.DeltaNormals;
                    var dt = scratch.DeltaTangents;
                    var nv = scratch.LeftVertices;
                    var nn = scratch.LeftNormals;
                    var nt = scratch.LeftTangents;
                    for (int v = 0; v < vertexCount; v++)
                    {
                        nv[v] = -dv[v];
                        nn[v] = -dn[v];
                        nt[v] = -dt[v];
                    }
                    target.AddBlendShapeFrame(name + suffix + dir, frameWeight, nv, nn, nt);
                }
            }
            else
            {
                Vector3[] sourceVertices = scratch.GetVertices(source);
                AddSplitPair(target, name, sourceVertices, scratch, smoothWidth, positive ? 1f : -1f, suffix + dir);
            }

            stopwatch.Stop();
            FaceBlendShapeFixDiagnostics.LogIfSlow(
                "Append compensate shape",
                stopwatch.Elapsed.TotalMilliseconds,
                $"mesh={source.name}, shape={name}, positive={positive}, split={split}, frames={(split ? 2 : 1)}, targetBlendShapes={target.blendShapeCount}",
                thresholdMilliseconds: 4d);
            return first;
        }

        private static bool HasCompensateName(Mesh mesh, string prefix, bool split)
        {
            if (!split) return mesh.GetBlendShapeIndex(prefix) >= 0;
            return mesh.GetBlendShapeIndex(prefix + ".L") >= 0 || mesh.GetBlendShapeIndex(prefix + ".R") >= 0;
        }

        private static void AddSplitPair(
            Mesh targetMesh,
            string shapeName,
            Vector3[] sourceVertices,
            CompensateScratch scratch,
            float smoothWidth,
            float factor,
            string suffix)
        {
            int vertexCount = sourceVertices.Length;
            const float frameWeight = 100f;
            var dv = scratch.DeltaVertices;
            var dn = scratch.DeltaNormals;
            var dt = scratch.DeltaTangents;
            var lv = scratch.LeftVertices;
            var ln = scratch.LeftNormals;
            var lt = scratch.LeftTangents;
            var rv = scratch.RightVertices;
            var rn = scratch.RightNormals;
            var rt = scratch.RightTangents;

            for (int v = 0; v < vertexCount; v++)
            {
                var (leftFactor, rightFactor) = MeshBlendShapeProcessor.CalculateSideFactor(sourceVertices[v].x, smoothWidth);
                float lf = factor * leftFactor;
                float rf = factor * rightFactor;
                lv[v] = lf * dv[v];
                ln[v] = lf * dn[v];
                lt[v] = lf * dt[v];
                rv[v] = rf * dv[v];
                rn[v] = rf * dn[v];
                rt[v] = rf * dt[v];
            }

            targetMesh.AddBlendShapeFrame(shapeName + $"{suffix}.L", frameWeight, lv, ln, lt);
            targetMesh.AddBlendShapeFrame(shapeName + $"{suffix}.R", frameWeight, rv, rn, rt);
        }
    }
}
