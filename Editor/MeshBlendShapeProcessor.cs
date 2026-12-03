using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Triturbo.FaceBlendShapeFix
{
    internal static class MeshBlendShapeProcessor
    {
        private sealed class Deltas
        {
            public readonly Vector3[] Vertices;
            public readonly Vector3[] Normals;
            public readonly Vector3[] Tangents;

            public Deltas(int count)
            {
                Vertices = new Vector3[count];
                Normals = new Vector3[count];
                Tangents = new Vector3[count];
            }

            public bool HasDelta()
            {
                for (int i = 0; i < Vertices.Length; i++)
                {
                    if (!Vertices[i].Equals(Vector3.zero) || !Normals[i].Equals(Vector3.zero) ||
                        !Tangents[i].Equals(Vector3.zero)) return true;
                }
                return false;
            }
        }

        private sealed class SparseSourceShape
        {
            public readonly int[] Indices;
            public readonly Vector3[] Vertices;
            public readonly Vector3[] Normals;
            public readonly Vector3[] Tangents;

            public SparseSourceShape(int[] indices, Vector3[] vertices, Vector3[] normals, Vector3[] tangents)
            {
                Indices = indices;
                Vertices = vertices;
                Normals = normals;
                Tangents = tangents;
            }
        }

        private sealed class SideMask
        {
            public readonly float[] Left;
            public readonly float[] Right;

            public SideMask(int count)
            {
                Left = new float[count];
                Right = new float[count];
            }
        }

        private sealed class Scratch
        {
            public Deltas Frame;
            public Vector3[] Positions;
        }

        public static Mesh BakeCorrectedShapes(FaceBlendShapeFixComponent component)
        {
            var renderer = component != null ? component.TargetRenderer : null;
            return renderer == null ? null : BakeCorrectedShapes(renderer.sharedMesh, renderer, new[] { component });
        }

        public static Mesh BakeCorrectedShapes(Mesh sourceMesh, SkinnedMeshRenderer weightSource,
            IReadOnlyList<FaceBlendShapeFixComponent> components,
            IReadOnlyDictionary<FaceBlendShapeFixComponent, string> excludedTargetNames = null,
            Dictionary<int, float> inverseSourceWeights = null)
        {
            return BakeCorrectedShapes(sourceMesh, BlendShapeFixPlan.Resolve(sourceMesh, weightSource, components,
                excludedTargetNames, inverseSourceWeights: inverseSourceWeights));
        }

        internal static Mesh BakeCorrectedShapes(Mesh sourceMesh, BlendShapeFixPlan plan)
        {
            var scratch = new Scratch();
            Mesh baked = null;
            try
            {
                foreach (var stage in plan.Stages)
                {
                    var next = BakeComponent(baked != null ? baked : sourceMesh, stage, plan.Weights, scratch);
                    if (next == null) continue;
                    if (baked != null) Object.DestroyImmediate(baked);
                    baked = next;
                }
                return baked;
            }
            catch
            {
                if (baked != null) Object.DestroyImmediate(baked);
                throw;
            }
        }

        private static Mesh BakeComponent(Mesh source, Dictionary<int, BlendShapeFixPlan.StageTarget> targets,
            Dictionary<int, float> weights, Scratch scratch)
        {
            if (targets.Count == 0) return null;

            int vertexCount = source.vertexCount;
            int shapeCount = source.blendShapeCount;

            // 1. Collect unique active source shapes and split smoothWidths needed by this stage.
            var neededSources = new HashSet<int>();
            var neededWidths = new HashSet<float>();
            var targetList = new List<(int Shape, BlendShapeFixPlan.StageTarget Target)>(targets.Count);
            foreach (var pair in targets)
            {
                targetList.Add((pair.Key, pair.Value));
                foreach (var (index, smoothWidth, sides, inverse) in pair.Value.Entries)
                {
                    float intensity = inverse ? -weights[index] : 100f;
                    if (Mathf.Approximately(intensity, 0f)) continue;
                    neededSources.Add(index);
                    if (sides.x != sides.y) neededWidths.Add(smoothWidth);
                }
            }

            // 2. Read each unique active source shape ONCE and compact to non-zero vertices.
            var sourceCache = new Dictionary<int, SparseSourceShape>(neededSources.Count);
            if (neededSources.Count > 0)
            {
                var frame = scratch.Frame ??= new Deltas(vertexCount);
                foreach (int srcIndex in neededSources)
                {
                    int last = source.GetBlendShapeFrameCount(srcIndex) - 1;
                    if (last < 0) continue;
                    source.GetBlendShapeFrameVertices(srcIndex, last, frame.Vertices, frame.Normals, frame.Tangents);
                    sourceCache[srcIndex] = CompactSourceShape(frame, vertexCount);
                }
            }

            // 3. Precompute L/R side masks ONCE per distinct smoothWidth.
            var maskCache = new Dictionary<float, SideMask>(neededWidths.Count);
            if (neededWidths.Count > 0)
            {
                scratch.Positions ??= source.vertices;
                var positions = scratch.Positions;
                foreach (float width in neededWidths)
                {
                    var mask = new SideMask(vertexCount);
                    for (int i = 0; i < vertexCount; i++)
                    {
                        var (l, r) = CalculateSideFactor(positions[i].x, width);
                        mask.Left[i] = l;
                        mask.Right[i] = r;
                    }
                    maskCache[width] = mask;
                }
            }

            // 4. Accumulate all target corrections in parallel across CPU cores.
            var corrections = new Deltas[targetList.Count];
            var hasAnyModify = false;
            if (targetList.Count == 1)
            {
                corrections[0] = AccumulateTarget(targetList[0].Target, weights, sourceCache, maskCache, vertexCount);
            }
            else if (targetList.Count > 1)
            {
                Parallel.For(0, targetList.Count, t =>
                {
                    corrections[t] = AccumulateTarget(targetList[t].Target, weights, sourceCache, maskCache, vertexCount);
                });
            }

            var correctionByShape = new Dictionary<int, (float Scale, Deltas Correction)>(targetList.Count);
            for (int t = 0; t < targetList.Count; t++)
            {
                var (shape, target) = targetList[t];
                var corr = corrections[t];
                bool modify = corr != null || !Mathf.Approximately(target.Scale, 1f);
                if (modify)
                {
                    hasAnyModify = true;
                    correctionByShape[shape] = (target.Scale, corr);
                }
            }

            if (!hasAnyModify) return null;

            // 5. Write output mesh on the main thread.
            Mesh output = null;
            try
            {
                output = Object.Instantiate(source);
                output.name = source.name;
                output.ClearBlendShapes();
                var frame = scratch.Frame ??= new Deltas(vertexCount);
                for (int shape = 0; shape < shapeCount; shape++)
                {
                    string name = source.GetBlendShapeName(shape);
                    if (correctionByShape.TryGetValue(shape, out var edit))
                        WriteShape(source, shape, name, output, frame, edit.Scale, edit.Correction);
                    else
                        WriteShape(source, shape, name, output, frame, 1f, null);
                }
                return output;
            }
            catch
            {
                if (output != null) Object.DestroyImmediate(output);
                throw;
            }
        }

        private static SparseSourceShape CompactSourceShape(Deltas frame, int vertexCount)
        {
            var fv = frame.Vertices;
            var fn = frame.Normals;
            var ft = frame.Tangents;
            int nonZero = 0;
            for (int i = 0; i < vertexCount; i++)
            {
                if (!fv[i].Equals(Vector3.zero) || !fn[i].Equals(Vector3.zero) || !ft[i].Equals(Vector3.zero))
                    nonZero++;
            }

            var indices = new int[nonZero];
            var v = new Vector3[nonZero];
            var n = new Vector3[nonZero];
            var t = new Vector3[nonZero];
            int dst = 0;
            for (int i = 0; i < vertexCount; i++)
            {
                if (fv[i].Equals(Vector3.zero) && fn[i].Equals(Vector3.zero) && ft[i].Equals(Vector3.zero))
                    continue;
                indices[dst] = i;
                v[dst] = fv[i];
                n[dst] = fn[i];
                t[dst] = ft[i];
                dst++;
            }

            return new SparseSourceShape(indices, v, n, t);
        }

        private static Deltas AccumulateTarget(
            BlendShapeFixPlan.StageTarget target,
            Dictionary<int, float> weights,
            Dictionary<int, SparseSourceShape> sourceCache,
            Dictionary<float, SideMask> maskCache,
            int vertexCount)
        {
            Deltas correction = null;
            foreach (var (index, smoothWidth, sides, inverse) in target.Entries)
            {
                float intensity = inverse ? -weights[index] : 100f;
                if (Mathf.Approximately(intensity, 0f)) continue;
                if (!sourceCache.TryGetValue(index, out var src) || src.Indices.Length == 0) continue;

                correction ??= new Deltas(vertexCount);
                var cv = correction.Vertices;
                var cn = correction.Normals;
                var ct = correction.Tangents;
                var indices = src.Indices;
                var sv = src.Vertices;
                var sn = src.Normals;
                var st = src.Tangents;
                int len = indices.Length;
                float left = sides.x, right = sides.y;
                float scaleFactor = intensity / 100f;

                if (left == right)
                {
                    float multiplier = left * scaleFactor;
                    for (int k = 0; k < len; k++)
                    {
                        int idx = indices[k];
                        cv[idx] += sv[k] * multiplier;
                        cn[idx] += sn[k] * multiplier;
                        ct[idx] += st[k] * multiplier;
                    }
                }
                else
                {
                    var mask = maskCache[smoothWidth];
                    var maskL = mask.Left;
                    var maskR = mask.Right;
                    for (int k = 0; k < len; k++)
                    {
                        int idx = indices[k];
                        float multiplier = (left * maskL[idx] + right * maskR[idx]) * scaleFactor;
                        cv[idx] += sv[k] * multiplier;
                        cn[idx] += sn[k] * multiplier;
                        ct[idx] += st[k] * multiplier;
                    }
                }
            }

            return correction != null && correction.HasDelta() ? correction : null;
        }

        private static void WriteShape(Mesh source, int shape, string name, Mesh output, Deltas frame, float scale,
            Deltas correction)
        {
            int count = source.GetBlendShapeFrameCount(shape);
            var fv = frame.Vertices;
            var fn = frame.Normals;
            var ft = frame.Tangents;
            for (int f = 0; f < count; f++)
            {
                float weight = source.GetBlendShapeFrameWeight(shape, f);
                source.GetBlendShapeFrameVertices(shape, f, fv, fn, ft);
                if (scale != 1f || correction != null)
                {
                    float ratio = weight / 100f;
                    var cv = correction?.Vertices;
                    var cn = correction?.Normals;
                    var ct = correction?.Tangents;
                    for (int i = 0; i < fv.Length; i++)
                    {
                        fv[i] *= scale;
                        fn[i] *= scale;
                        ft[i] *= scale;
                        if (cv == null) continue;
                        fv[i] += cv[i] * ratio;
                        fn[i] += cn[i] * ratio;
                        ft[i] += ct[i] * ratio;
                    }
                }
                output.AddBlendShapeFrame(name, weight, fv, fn, ft);
            }
        }

        internal static bool TryResolveWeights(TargetShape target, BlendData entry, bool inverse,
            IReadOnlyDictionary<string, BlendShapeDefinition> definitions, out float left, out float right)
        {
            var data = entry;
            if (inverse && definitions != null && entry != null)
            {
                string name = entry.m_TargetShapeName;
                if (name == target.m_TargetShapeName) data = null;
                else if (name != null && definitions.TryGetValue(name, out var definition))
                {
                    if (definition.m_Protected) data = null;
                    else if (target.m_UseGlobalDefinitions) data = definition.ResolveBlendData(target.m_TargetShapeType);
                }
            }
            return TryGetEffectiveWeights(data, out left, out right);
        }

        internal static bool TryGetEffectiveWeights(BlendData data, out float leftWeight, out float rightWeight)
        {
            leftWeight = rightWeight = 0f;
            if (data == null) return false;
            leftWeight = Mathf.Clamp01(data.m_SplitLeftRight ? data.m_LeftWeight : data.m_Weight);
            rightWeight = Mathf.Clamp01(data.m_SplitLeftRight ? data.m_RightWeight : data.m_Weight);
            return leftWeight > 0f || rightWeight > 0f;
        }

        internal static IReadOnlyDictionary<string, BlendShapeDefinition> BuildDefinitionLookup(
            BlendShapeDefinition[] definitions)
        {
            if (definitions == null || definitions.Length == 0)
            {
                return null;
            }

            var lookup = new Dictionary<string, BlendShapeDefinition>(StringComparer.Ordinal);
            foreach (var definition in definitions)
            {
                if (definition == null || string.IsNullOrEmpty(definition.m_BlendShapeName))
                {
                    continue;
                }

                lookup[definition.m_BlendShapeName] = definition;
            }

            return lookup;
        }

        /// <summary>
        /// Calculates left/right blend factors for a vertex based on its X position and smooth width.
        /// </summary>
        /// <param name="x">Vertex X position in local space</param>
        /// <param name="smoothWidth">Width of the transition zone. 0 = hard cut at x=0</param>
        /// <returns>Tuple of (leftFactor, rightFactor) where each is in range [0,1]</returns>
        internal static (float leftFactor, float rightFactor) CalculateSideFactor(float x, float smoothWidth)
        {
            if (smoothWidth <= 0f)
            {
                return x < 0f ? (1f, 0f) : (0f, 1f);
            }

            if (x <= -smoothWidth) return (1f, 0f);
            if (x >= smoothWidth) return (0f, 1f);

            float t = (x + smoothWidth) / (2f * smoothWidth);
            return (1f - t, t);
        }
    }
}
