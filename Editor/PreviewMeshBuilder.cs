using System.Collections.Generic;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    internal static class PreviewMeshBuilder
    {
        internal enum CompensateSide { Both, Left, Right }

        internal sealed class FrameCurve
        {
            private readonly float[] _weights;
            internal int Count => _weights.Length;
            internal FrameCurve(Mesh source, int target)
            {
                _weights = new float[source.GetBlendShapeFrameCount(target)];
                for (int i = 0; i < Count; i++) _weights[i] = source.GetBlendShapeFrameWeight(target, i);
            }

            internal (int Upper, float UpperFactor, float LowerFactor) Evaluate(float weight, bool clamp)
            {
                if (Count == 0) return (-1, 0, 0);
                int last = Count - 1;
                float requested = weight;
                if (clamp) weight = last == 0 && _weights[last] < 0 ? 0 : Mathf.Min(Mathf.Max(0, weight), _weights[last]);
                int upper = 0;
                while (upper < last && weight > _weights[upper]) upper++;
                float start = upper > 0 ? _weights[upper - 1] : 0;
                float span = _weights[upper] - start;
                float t = span != 0 ? (weight - start) / span :
                    clamp && requested != 0 && (last > 0 || requested > 0) ? 1 : 0;
                return (upper, t, Mathf.Max(0, 1 - t));
            }

            internal float EvaluateCorrectionRatio(float weight, bool clamp)
            {
                var (upper, hi, lo) = Evaluate(weight, clamp);
                if (upper < 0) return 0;
                return (hi * _weights[upper] + (upper > 0 ? lo * _weights[upper - 1] : 0)) / 100f;
            }
        }

        internal sealed class SignedSlotList
        {
            private const double Epsilon = 1e-4;
            private readonly List<int> _pos = new();
            private readonly List<int> _neg = new();
            private float _observedPos, _observedNeg;

            internal int SlotCount => _pos.Count + _neg.Count;

            private static int RequiredSlots(float magnitude, bool clamp) =>
                magnitude <= Epsilon ? 0 : clamp ? Mathf.Max(1, (int)System.Math.Ceiling(((double)magnitude - Epsilon) / 100.0)) : 1;

            internal void Ensure(float currentValue, bool clamp, System.Func<bool, int> append)
            {
                int needPos = RequiredSlots(Mathf.Max(currentValue, _observedPos), clamp);
                int needNeg = RequiredSlots(Mathf.Max(-currentValue, _observedNeg), clamp);
                _observedPos = _observedNeg = 0f;
                while (_pos.Count < needPos)
                {
                    int index = append(true);
                    if (index < 0) break;
                    _pos.Add(index);
                }
                while (_neg.Count < needNeg)
                {
                    int index = append(false);
                    if (index < 0) break;
                    _neg.Add(index);
                }
            }

            internal bool Apply(SkinnedMeshRenderer smr, float value, bool clamp)
            {
                bool pos = value > 0f;
                var active = pos ? _pos : _neg;
                var inactive = pos ? _neg : _pos;
                for (int i = 0; i < inactive.Count; i++) smr.SetBlendShapeWeight(inactive[i], 0f);
                float magnitude = Mathf.Abs(value);
                float remaining = magnitude;
                for (int i = 0; i < active.Count; i++)
                {
                    float part = clamp ? Mathf.Min(100f, remaining) : remaining;
                    smr.SetBlendShapeWeight(active[i], part);
                    remaining -= part;
                }
                if (active.Count >= RequiredSlots(magnitude, clamp)) return false;
                if (pos) _observedPos = Mathf.Max(_observedPos, value);
                else _observedNeg = Mathf.Max(_observedNeg, -value);
                return true;
            }
        }

        internal sealed class CompensateScratch
        {
            private Mesh _cachedVertexMesh;
            private Vector3[] _vertices;
            private int _bufferVertexCount;
            internal Vector3[] DeltaVertices;
            internal Vector3[] DeltaNormals;
            internal Vector3[] DeltaTangents;

            internal Vector3[] GetVertices(Mesh source)
            {
                if (!ReferenceEquals(_cachedVertexMesh, source) || _vertices == null || _vertices.Length != source.vertexCount)
                {
                    _cachedVertexMesh = source;
                    _vertices = source.vertices;
                }
                return _vertices;
            }

            internal void EnsureBuffers(int vertexCount)
            {
                if (_bufferVertexCount != vertexCount || DeltaVertices == null)
                {
                    _bufferVertexCount = vertexCount;
                    DeltaVertices = new Vector3[vertexCount];
                    DeltaNormals = new Vector3[vertexCount];
                    DeltaTangents = new Vector3[vertexCount];
                }
            }

            internal void Clear()
            {
                _cachedVertexMesh = null;
                _vertices = null;
                _bufferVertexCount = 0;
                DeltaVertices = DeltaNormals = DeltaTangents = null;
            }
        }

        internal static int AppendCompensate(
            Mesh source,
            Mesh target,
            int sourceIndex,
            float smoothWidth,
            CompensateSide side,
            bool positive,
            CompensateScratch scratch,
            int frame = -1)
        {
            int frameCount = source.GetBlendShapeFrameCount(sourceIndex);
            if (frameCount <= 0) return -1;

            string name = source.GetBlendShapeName(sourceIndex);
            string tag = (positive ? ".pos" : ".neg") +
                (side == CompensateSide.Left ? ".L" : side == CompensateSide.Right ? ".R" : "");
            string suffix = ".__fbf.comp";
            for (int serial = 1; target.GetBlendShapeIndex(name + suffix + tag) >= 0; serial++)
                suffix = ".__fbf.comp." + serial;

            int index = target.blendShapeCount;
            int vertexCount = source.vertexCount;
            int targetFrame = frame < 0 ? frameCount - 1 : frame;
            const float frameWeight = 100f;

            scratch.EnsureBuffers(vertexCount);
            var dv = scratch.DeltaVertices;
            var dn = scratch.DeltaNormals;
            var dt = scratch.DeltaTangents;
            source.GetBlendShapeFrameVertices(sourceIndex, targetFrame, dv, dn, dt);

            float sign = positive ? 1f : -1f;
            if (side == CompensateSide.Both)
            {
                if (!positive)
                {
                    for (int i = 0; i < vertexCount; i++)
                    {
                        dv[i] = -dv[i];
                        dn[i] = -dn[i];
                        dt[i] = -dt[i];
                    }
                }
            }
            else
            {
                var positions = scratch.GetVertices(source);
                bool left = side == CompensateSide.Left;
                for (int i = 0; i < vertexCount; i++)
                {
                    var (leftFactor, rightFactor) = MeshBlendShapeProcessor.CalculateSideFactor(positions[i].x, smoothWidth);
                    float factor = (left ? leftFactor : rightFactor) * sign;
                    dv[i] *= factor;
                    dn[i] *= factor;
                    dt[i] *= factor;
                }
            }

            target.AddBlendShapeFrame(name + suffix + tag, frameWeight, dv, dn, dt);
            return index;
        }
    }
}
