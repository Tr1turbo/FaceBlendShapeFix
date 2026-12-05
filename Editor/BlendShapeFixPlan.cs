using System;
using System.Collections.Generic;
using System.Linq;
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
            public float Scale;
            public readonly List<(int Source, float Width, Vector2 Sides, bool Inverse)> Entries = new();
        }

        internal readonly Dictionary<int, Target> Targets = new();
        internal readonly Dictionary<int, float> Weights = new();

        internal static readonly BlendShapeFixPlan Empty = new();

        internal static IEnumerable<IGrouping<SkinnedMeshRenderer, FaceBlendShapeFixComponent>> GroupComponents(
            IEnumerable<(SkinnedMeshRenderer Renderer, FaceBlendShapeFixComponent Component)> ordered) =>
            ordered.Where(item => item.Renderer).GroupBy(item => item.Renderer, item => item.Component);

        internal static BlendShapeFixPlan Resolve(Mesh sourceMesh, SkinnedMeshRenderer renderer,
            IReadOnlyList<FaceBlendShapeFixComponent> components, ISet<int> onlyTargetIndices = null,
            List<(string Shape, List<FaceBlendShapeFixComponent> Overridden, FaceBlendShapeFixComponent Winner)> conflicts = null)
        {
            var mesh = renderer ? renderer.sharedMesh : null;
            return Resolve(sourceMesh, (index, name) =>
            {
                int mapped = mesh == sourceMesh ? index : mesh ? mesh.GetBlendShapeIndex(name) : -1;
                return mapped >= 0 ? renderer.GetBlendShapeWeight(mapped) : (float?)null;
            }, components, onlyTargetIndices, conflicts);
        }

        internal static BlendShapeFixPlan Resolve(Mesh sourceMesh, Func<int, string, float?> lookup,
            IReadOnlyList<FaceBlendShapeFixComponent> components, ISet<int> onlyTargetIndices = null,
            List<(string Shape, List<FaceBlendShapeFixComponent> Overridden, FaceBlendShapeFixComponent Winner)> conflicts = null)
        {
            var plan = new BlendShapeFixPlan();
            if (!sourceMesh || sourceMesh.vertexCount == 0) return plan;
            var owners = new Dictionary<int, (FaceBlendShapeFixComponent Component, TargetShape Target)>();
            var overriddenByTarget = conflicts != null ? new Dictionary<int, (string Shape, List<FaceBlendShapeFixComponent> List)>() : null;
            foreach (var component in components)
            {
                if (!component || component.m_TargetShapes == null) continue;
                foreach (var target in component.m_TargetShapes)
                {
                    var name = target?.m_TargetShapeName;
                    if (string.IsNullOrEmpty(name)) continue;
                    int index = sourceMesh.GetBlendShapeIndex(name);
                    if (index < 0 || onlyTargetIndices?.Contains(index) == false) continue;
                    if (owners.TryGetValue(index, out var previous))
                    {
                        if (ReferenceEquals(previous.Component, component)) continue;
                        if (overriddenByTarget != null)
                        {
                            if (!overriddenByTarget.TryGetValue(index, out var record))
                            {
                                record = (name, new List<FaceBlendShapeFixComponent>());
                                overriddenByTarget.Add(index, record);
                            }
                            record.List.Add(previous.Component);
                        }
                    }
                    owners[index] = (component, target);
                }
            }
            if (overriddenByTarget != null)
                foreach (var (index, record) in overriddenByTarget)
                    conflicts.Add((record.Shape, record.List, owners[index].Component));
            var definitionsByOwner = owners.Values.Select(o => o.Component).Distinct().ToDictionary(
                c => c, c => MeshBlendShapeProcessor.BuildDefinitionLookup(c.m_BlendShapeDefinitions));
            foreach (var (index, owner) in owners)
            {
                var (component, target) = owner;
                var definitions = definitionsByOwner[component];
                var step = new Target { Scale = target.m_Weight };
                plan.Targets.Add(index, step);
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
                        if (inverse && !plan.Weights.ContainsKey(source))
                        {
                            var weight = lookup(source, entry.m_TargetShapeName);
                            if (!weight.HasValue) continue;
                            plan.Weights[source] = weight.Value;
                        }
                        step.Entries.Add((source, left == right ? 0f : component.m_SmoothWidth, sides, inverse));
                    }
                }
            }
            return plan;
        }

        internal Dictionary<(int Target, int Source, float Width), Coefficients> CompensateTerms()
        {
            var terms = new Dictionary<(int Target, int Source, float Width), Coefficients>();
            foreach (var (index, target) in Targets)
            {
                foreach (var entry in target.Entries)
                {
                    var key = (index, entry.Source, entry.Width);
                    terms.TryGetValue(key, out var coefficients);
                    if (entry.Inverse) coefficients.Inverse += entry.Sides;
                    else coefficients.Constant += entry.Sides;
                    terms[key] = coefficients;
                }
            }
            return terms;
        }
    }
}
