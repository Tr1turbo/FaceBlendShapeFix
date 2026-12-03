using System.Collections.Generic;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEngine;

namespace Triturbo.FaceBlendShapeFix
{
    internal sealed class BlendShapeFixPlan
    {
        internal struct Coefficients
        {
            public Vector2 Constant;
            public Vector2 Inverse;
            public Vector2 Evaluate(float weight) => Constant - Inverse * (weight / 100f);
        }

        internal sealed class Target
        {
            public float BaseScale = 1f;
            public readonly Dictionary<(int Source, float Width), Coefficients> Terms = new();
        }

        // Ordered stages preserve float operation order and reads of a source shape
        // already modified by a previous component when materializing the mesh.
        internal sealed class StageTarget
        {
            public float Scale;
            public readonly List<(int Source, float Width, Vector2 Sides, bool Inverse)> Entries = new();
        }

        internal readonly List<Dictionary<int, StageTarget>> Stages = new();
        internal readonly Dictionary<int, float> Weights = new();

        internal static BlendShapeFixPlan Resolve(Mesh sourceMesh, SkinnedMeshRenderer weightSource,
            IReadOnlyList<FaceBlendShapeFixComponent> components,
            IReadOnlyDictionary<FaceBlendShapeFixComponent, string> excludedTargetNames = null,
            ISet<int> onlyTargetIndices = null, Dictionary<int, float> inverseSourceWeights = null)
        {
            var plan = new BlendShapeFixPlan();
            if (!sourceMesh || !weightSource || components == null || sourceMesh.vertexCount == 0) return plan;
            var weightMesh = weightSource.sharedMesh;
            foreach (var component in components)
            {
                if (!component || component.m_TargetShapes == null) continue;
                string excluded = null;
                excludedTargetNames?.TryGetValue(component, out excluded);
                var definitions = MeshBlendShapeProcessor.BuildDefinitionLookup(component.m_BlendShapeDefinitions);
                var stage = new Dictionary<int, StageTarget>();
                foreach (var target in component.m_TargetShapes)
                {
                    string name = target?.m_TargetShapeName;
                    if (string.IsNullOrEmpty(name) || name == excluded) continue;
                    int index = sourceMesh.GetBlendShapeIndex(name);
                    if (index < 0 || stage.ContainsKey(index) || onlyTargetIndices?.Contains(index) == false) continue;
                    var step = new StageTarget { Scale = target.m_Weight };
                    stage.Add(index, step);
                    AddEntries(target.m_BlendData, true);
                    AddEntries(target.m_AdditiveBlendData, false);

                    void AddEntries(BlendData[] entries, bool inverse)
                    {
                        if (entries == null) return;
                        foreach (var entry in entries)
                        {
                            if (string.IsNullOrEmpty(entry?.m_TargetShapeName) ||
                                !MeshBlendShapeProcessor.TryResolveWeights(target, entry, inverse, definitions,
                                    out float left, out float right)) continue;
                            int source = sourceMesh.GetBlendShapeIndex(entry.m_TargetShapeName);
                            if (source < 0 || sourceMesh.GetBlendShapeFrameCount(source) == 0) continue;
                            var sides = new Vector2(left, right);
                            if (inverse)
                            {
                                int wi = weightMesh ? weightMesh.GetBlendShapeIndex(entry.m_TargetShapeName) : -1;
                                if (wi < 0) continue;
                                float weight = weightSource.GetBlendShapeWeight(wi);
                                plan.Weights[source] = weight;
                                if (inverseSourceWeights != null) inverseSourceWeights[wi] = weight;
                            }
                            step.Entries.Add((source, component.m_SmoothWidth, sides, inverse));
                        }
                    }
                }
                if (stage.Count > 0) plan.Stages.Add(stage);
            }
            return plan;
        }

        internal Dictionary<(int Target, int Source, float Width), Coefficients> CompensateTerms()
        {
            var targets = new Dictionary<int, Target>();
            foreach (var stage in Stages)
            {
                foreach (var (index, step) in stage)
                {
                    if (!targets.TryGetValue(index, out var recipe))
                        targets.Add(index, recipe = new Target());
                    recipe.BaseScale *= step.Scale;
                    if (step.Scale != 1f)
                    {
                        foreach (var key in new List<(int, float)>(recipe.Terms.Keys))
                        {
                            var coefficients = recipe.Terms[key];
                            coefficients.Constant *= step.Scale;
                            coefficients.Inverse *= step.Scale;
                            recipe.Terms[key] = coefficients;
                        }
                    }

                    foreach (var entry in step.Entries)
                    {
                        var key = (entry.Source, entry.Width);
                        recipe.Terms.TryGetValue(key, out var coefficients);
                        if (entry.Inverse) coefficients.Inverse += entry.Sides;
                        else coefficients.Constant += entry.Sides;
                        recipe.Terms[key] = coefficients;
                    }
                }
            }

            var terms = new Dictionary<(int, int, float), Coefficients>();
            foreach (var pair in targets)
            {
                foreach (var term in pair.Value.Terms)
                    terms.Add((pair.Key, term.Key.Source, term.Key.Width), term.Value);
                if (pair.Value.BaseScale == 1f) continue;
                var key = (pair.Key, pair.Key, 0f);
                terms.TryGetValue(key, out var coefficient);
                coefficient.Constant += Vector2.one * (pair.Value.BaseScale - 1f);
                terms[key] = coefficient;
            }
            return terms;
        }
    }
}
