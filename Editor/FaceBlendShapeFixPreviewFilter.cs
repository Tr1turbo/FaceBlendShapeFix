#if FBF_NDMF
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Triturbo.FaceBlendShapeFix
{
    internal sealed class FaceBlendShapeFixPreviewFilter : IRenderFilter
    {
        private static readonly TogglablePreviewNode EnableNode = TogglablePreviewNode.Create(
            () => "Face BlendShape Fix Preview", "triturbo.face-blendshape-fix/preview", true);

        public IEnumerable<TogglablePreviewNode> GetPreviewControlNodes()
        {
            yield return EnableNode;
        }

        public bool IsEnabled(ComputeContext context)
        {
            bool passive = ObservePassive(context);
            context.Observe(FaceBlendShapeFixPreviewState.ExplicitPreviewActiveVersion);
            return passive || FaceBlendShapeFixPreviewState.Active.Count > 0;
        }

        internal static bool ObservePassive(ComputeContext context)
        {
            bool enabled = context.Observe(EnableNode.IsEnabled);
            bool passive = context.Observe(FaceBlendShapeFixPreviewState.PassivePreviewEnabled);
            return enabled && passive;
        }

        public ImmutableList<RenderGroup> GetTargetGroups(ComputeContext context)
        {
            bool passive = ObservePassive(context);
            if (!passive) context.Observe(FaceBlendShapeFixPreviewState.ExplicitPreviewActiveVersion);
            return context.GetComponentsByType<FaceBlendShapeFixComponent>()
                .Where(component => component != null && context.ActiveAndEnabled(component))
                .GroupBy(component => FaceBlendShapeFixPreviewState.ObserveTargetRenderer(context, component))
                .Where(group => group.Key != null && (passive || group.Any(FaceBlendShapeFixPreviewState.Active.Contains)))
#if FBF_NDMF_1_15_1
                .Select(group => RenderGroup.For(group.Key).WithData(group.ToImmutableList(), (a, b) => a.SequenceEqual(b)))
#else
                .Select(group => RenderGroup.For(group.Key).WithData(group.ToImmutableList()))
#endif
                .ToImmutableList();
        }

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context)
        {
            var node = new PreviewNode(group.GetData<ImmutableList<FaceBlendShapeFixComponent>>());
            return node.Refresh(proxyPairs, context, RenderAspects.Everything);
        }
    }

    internal sealed class PreviewNode : IRenderFilterNode
    {
        private sealed class ActiveCompensateGroup
        {
            public int PosIndex = -1;
            public int NegIndex = -1;
            public bool IsSplit;
            public readonly List<(int Target, BlendShapeFixPlan.Coefficients Current, Vector2 Baked)> Diffs = new();
        }

        internal static double ExternalSettleDelaySeconds = 1.0;
        internal static double CapSettleDelaySeconds = 2.0;
        internal static int MaxCompensateFrames = 64;

        private readonly ImmutableList<FaceBlendShapeFixComponent> _components;
        private readonly float[] _bakedSmoothWidths;
        private readonly int[] _explicitTargets;
        private readonly Dictionary<(int Source, float Width), ActiveCompensateGroup> _appended = new();
        private readonly List<int> _zeroedCompensateIndices = new();
        private readonly PreviewMeshBuilder.CompensateScratch _scratch = new();
        private readonly PublishedValue<int> _settleVersion = new(0);
        private SkinnedMeshRenderer _originalRenderer;
        private Mesh _sourceMesh, _bakedMesh;
        private BlendShapeFixPlan _bakedPlan;
        private Dictionary<(int Target, int Source, float Width), BlendShapeFixPlan.Coefficients> _bakedTerms;
        private bool _bakedPassive;
        private bool _initialized, _firstFrameAfterRefresh;
        private bool _hasCompensations, _hasPendingDiffs;
        private bool _watchingSelection, _watchingTimer, _settleRequested;
        private int _compensateFrameCount;
        private double _settleDeadline;
        public RenderAspects WhatChanged { get; private set; }

        internal PreviewNode(ImmutableList<FaceBlendShapeFixComponent> components)
        {
            _components = components;
            _bakedSmoothWidths = new float[components.Count];
            _explicitTargets = new int[components.Count];
            for (int i = 0; i < _explicitTargets.Length; i++) _explicitTargets[i] = -1;
        }

        public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> proxyPairs, ComputeContext context,
            RenderAspects updatedAspects)
        {
            Stopwatch timer = Stopwatch.StartNew();
            SkinnedMeshRenderer original = null;
            SkinnedMeshRenderer proxy = null;
            foreach (var pair in proxyPairs)
            {
                if (pair.Item2 is SkinnedMeshRenderer p)
                {
                    original = pair.Item1 as SkinnedMeshRenderer;
                    proxy = p;
                    break;
                }
            }

            _originalRenderer = original;
            var incoming = proxy ? proxy.sharedMesh : null;
            _firstFrameAfterRefresh = true;
            WhatChanged = 0;
            context.Observe(_settleVersion);
            context.Observe(FaceBlendShapeFixPreviewState.ExplicitPreviewTargetVersion);
            bool passive = FaceBlendShapeFixPreviewFilter.ObservePassive(context);
            var scope = passive ? null : new HashSet<int>();
            bool widthChanged = false;
            for (int i = 0; i < _components.Count; i++)
            {
                var component = _components[i];
                int explicitIndex = -1;
                if (component)
                {
                    context.Observe(component);
                    widthChanged |= component.m_SmoothWidth != _bakedSmoothWidths[i];
                    if (incoming && component.TryGetPreviewRequest(out var req) && req.IsPreviewEnable &&
                        !string.IsNullOrEmpty(req.Target?.m_TargetShapeName))
                        explicitIndex = incoming.GetBlendShapeIndex(req.Target.m_TargetShapeName);
                }
                if (explicitIndex != _explicitTargets[i] || explicitIndex >= 0) WhatChanged |= RenderAspects.Shapes;
                _explicitTargets[i] = explicitIndex;
                if (explicitIndex >= 0) scope?.Add(explicitIndex);
            }

            if (!incoming)
            {
                Dispose();
                return Task.FromResult<IRenderFilterNode>(this);
            }

            var current = BlendShapeFixPlan.Resolve(incoming, proxy, _components, onlyTargetIndices: scope);
            bool resetNeeded = !_initialized || !ReferenceEquals(incoming, _sourceMesh) ||
                               (updatedAspects & RenderAspects.Mesh) != 0 || widthChanged || passive != _bakedPassive;
            if (resetNeeded)
            {
                if (passive)
                {
                    BakeStatic(incoming, current);
                }
                else
                {
                    ResetForExplicitOnly(incoming);
                    UpdateCompensations(current, proxy);
                }
            }
            else if (!passive)
            {
                UpdateCompensations(current, proxy);
            }
            else
            {
                bool changed = UpdateCompensations(current, proxy);
                _hasPendingDiffs = changed;
                if (_settleRequested)
                {
                    _settleRequested = false;
                    if (changed || _hasCompensations) BakeStatic(incoming, current);
                    else ClearSettleWatchers();
                }
                else if (changed || _hasCompensations)
                {
                    UpdateSettleWatchers();
                }
                else
                {
                    ClearSettleWatchers();
                }
            }

            FaceBlendShapeFixDiagnostics.LogIfSlow("Preview refresh", timer.Elapsed.TotalMilliseconds);
            return Task.FromResult<IRenderFilterNode>(this);
        }

        private void ResetForExplicitOnly(Mesh source)
        {
            ClearSettleWatchers();
            if (_bakedMesh) Object.DestroyImmediate(_bakedMesh);
            if (!ReferenceEquals(source, _sourceMesh)) _scratch.Clear();
            _sourceMesh = source;
            _bakedMesh = null;
            _bakedPlan = new BlendShapeFixPlan();
            _bakedTerms = new Dictionary<(int Target, int Source, float Width), BlendShapeFixPlan.Coefficients>();
            _bakedPassive = false;
            _hasCompensations = false;
            _hasPendingDiffs = false;
            _compensateFrameCount = 0;
            _appended.Clear();
            _zeroedCompensateIndices.Clear();
            for (int i = 0; i < _components.Count; i++)
                _bakedSmoothWidths[i] = _components[i] ? _components[i].m_SmoothWidth : 0f;
            _initialized = true;
            WhatChanged |= RenderAspects.Mesh;
        }

        private void BakeStatic(Mesh source, BlendShapeFixPlan plan)
        {
            Stopwatch timer = Stopwatch.StartNew();
            var mesh = MeshBlendShapeProcessor.BakeCorrectedShapes(source, plan);
            ClearSettleWatchers();
            if (_bakedMesh) Object.DestroyImmediate(_bakedMesh);
            if (!ReferenceEquals(source, _sourceMesh)) _scratch.Clear();
            _sourceMesh = source;
            _bakedMesh = mesh;
            _bakedPlan = plan;
            _bakedTerms = plan.CompensateTerms();
            _bakedPassive = true;
            _hasCompensations = false;
            _hasPendingDiffs = false;
            _compensateFrameCount = 0;
            _appended.Clear();
            _zeroedCompensateIndices.Clear();
            for (int i = 0; i < _components.Count; i++)
                _bakedSmoothWidths[i] = _components[i] ? _components[i].m_SmoothWidth : 0f;
            _initialized = true;
            WhatChanged |= RenderAspects.Mesh;
            FaceBlendShapeFixDiagnostics.LogIfSlow(
                "Bake static preview mesh",
                timer.Elapsed.TotalMilliseconds,
                $"mesh={source.name}, vertices={source.vertexCount}, blendShapes={source.blendShapeCount}",
                thresholdMilliseconds: 4d);
        }

        private bool UpdateCompensations(BlendShapeFixPlan current, SkinnedMeshRenderer proxy)
        {
            var baked = _bakedTerms;
            var now = current.CompensateTerms();
            bool changed = false;
            foreach (var group in _appended.Values) group.Diffs.Clear();
            foreach (var grouping in now.Keys.Union(baked.Keys).GroupBy(k => (k.Source, k.Width)))
            {
                var key = grouping.Key;
                _appended.TryGetValue(key, out var group);
                _bakedPlan.Weights.TryGetValue(key.Source, out float bakedWeight);
                float weight = proxy.GetBlendShapeWeight(key.Source);

                bool needsSplit = false;
                bool needsPos = false;
                bool needsNeg = false;
                foreach (var term in grouping)
                {
                    baked.TryGetValue(term, out var before);
                    now.TryGetValue(term, out var after);
                    if (before.Constant.x != before.Constant.y || before.Inverse.x != before.Inverse.y ||
                        after.Constant.x != after.Constant.y || after.Inverse.x != after.Inverse.y)
                        needsSplit = true;

                    var baseline = before.Evaluate(bakedWeight);
                    var currentVal = after.Evaluate(weight);
                    if (before.Constant.Equals(after.Constant) && before.Inverse.Equals(after.Inverse) &&
                        currentVal.Equals(baseline)) continue;

                    changed = true;
                    if (Mathf.Approximately(proxy.GetBlendShapeWeight(term.Target), 0f) &&
                        System.Array.IndexOf(_explicitTargets, term.Target) < 0) continue;

                    var delta = currentVal - baseline;
                    if (delta.x > 0f || delta.y > 0f) needsPos = true;
                    if (delta.x < 0f || delta.y < 0f) needsNeg = true;
                }

                if ((needsPos || needsNeg) && !_settleRequested)
                {
                    if (group == null)
                    {
                        group = new ActiveCompensateGroup { IsSplit = needsSplit };
                        _appended.Add(key, group);
                    }
                    else if (!group.IsSplit && needsSplit)
                    {
                        if (group.PosIndex >= 0) _zeroedCompensateIndices.Add(group.PosIndex);
                        if (group.NegIndex >= 0) _zeroedCompensateIndices.Add(group.NegIndex);
                        group.PosIndex = -1;
                        group.NegIndex = -1;
                        group.IsSplit = true;
                    }

                    int framesPerSide = group.IsSplit ? 2 : 1;
                    if (needsPos && group.PosIndex < 0)
                    {
                        EnsureWorkingMesh();
                        int first = PreviewMeshBuilder.AppendCompensateShape(
                            _sourceMesh, _bakedMesh, key.Source, key.Width, positive: true, group.IsSplit, _scratch);
                        if (first >= 0)
                        {
                            group.PosIndex = first;
                            _hasCompensations = true;
                            _compensateFrameCount += framesPerSide;
                            WhatChanged |= RenderAspects.Mesh;
                        }
                    }

                    if (needsNeg && group.NegIndex < 0)
                    {
                        EnsureWorkingMesh();
                        int first = PreviewMeshBuilder.AppendCompensateShape(
                            _sourceMesh, _bakedMesh, key.Source, key.Width, positive: false, group.IsSplit, _scratch);
                        if (first >= 0)
                        {
                            group.NegIndex = first;
                            _hasCompensations = true;
                            _compensateFrameCount += framesPerSide;
                            WhatChanged |= RenderAspects.Mesh;
                        }
                    }
                }

                if (group == null || (group.PosIndex < 0 && group.NegIndex < 0)) continue;
                WhatChanged |= RenderAspects.Shapes;
                foreach (var term in grouping)
                {
                    baked.TryGetValue(term, out var before);
                    now.TryGetValue(term, out var after);
                    group.Diffs.Add((term.Target, after, before.Evaluate(bakedWeight)));
                }
            }
            return changed;
        }

        private void EnsureWorkingMesh()
        {
            if (_bakedMesh) return;
            Stopwatch timer = Stopwatch.StartNew();
            _bakedMesh = Object.Instantiate(_sourceMesh);
            _bakedMesh.name = _sourceMesh.name + "_Preview";
            WhatChanged |= RenderAspects.Mesh;
            FaceBlendShapeFixDiagnostics.LogIfSlow(
                "Instantiate preview working mesh",
                timer.Elapsed.TotalMilliseconds,
                $"mesh={_sourceMesh.name}, blendShapes={_sourceMesh.blendShapeCount}",
                thresholdMilliseconds: 4d);
        }

        private bool HasAnyExplicitTarget()
        {
            for (int i = 0; i < _explicitTargets.Length; i++)
                if (_explicitTargets[i] >= 0) return true;
            return false;
        }

        private bool IsInspectingTargetOrComponents()
        {
            if (_originalRenderer && Selection.Contains(_originalRenderer.gameObject)) return true;
            for (int i = 0; i < _components.Count; i++)
                if (_components[i] && Selection.Contains(_components[i].gameObject)) return true;
            return false;
        }

        private void UpdateSettleWatchers()
        {
            if (!_watchingSelection)
            {
                Selection.selectionChanged += OnSelectionChanged;
                _watchingSelection = true;
            }

            bool hasExplicit = HasAnyExplicitTarget();
            bool inspecting = IsInspectingTargetOrComponents();

            if (!hasExplicit && !inspecting)
            {
                ArmTimer(ExternalSettleDelaySeconds);
            }
            else if (!hasExplicit && _compensateFrameCount >= MaxCompensateFrames)
            {
                ArmTimer(CapSettleDelaySeconds);
            }
            else
            {
                DisarmTimer();
            }
        }

        private void ArmTimer(double delaySeconds)
        {
            _settleDeadline = EditorApplication.timeSinceStartup + delaySeconds;
            if (!_watchingTimer)
            {
                EditorApplication.update += CheckSettleTimer;
                _watchingTimer = true;
            }
        }

        private void DisarmTimer()
        {
            if (!_watchingTimer) return;
            EditorApplication.update -= CheckSettleTimer;
            _watchingTimer = false;
        }

        private void ClearSettleWatchers()
        {
            DisarmTimer();
            if (_watchingSelection)
            {
                Selection.selectionChanged -= OnSelectionChanged;
                _watchingSelection = false;
            }
            _settleRequested = false;
        }

        private void OnSelectionChanged()
        {
            if ((!_hasPendingDiffs && !_hasCompensations) || HasAnyExplicitTarget() || IsInspectingTargetOrComponents())
                return;

            if (GUIUtility.hotControl == 0) RequestSettleNow();
            else ArmTimer(0d);
        }

        private void CheckSettleTimer()
        {
            if (EditorApplication.timeSinceStartup < _settleDeadline || GUIUtility.hotControl != 0) return;
            if (HasAnyExplicitTarget())
            {
                DisarmTimer();
                return;
            }
            RequestSettleNow();
        }

        private void RequestSettleNow()
        {
            ClearSettleWatchers();
            _settleRequested = true;
            _settleVersion.Value++;
        }

        public void OnFrame(Renderer original, Renderer proxy)
        {
            if (!_firstFrameAfterRefresh) WhatChanged = 0;
            _firstFrameAfterRefresh = false;
            if (!(proxy is SkinnedMeshRenderer smr)) return;
            for (int i = 0; i < _explicitTargets.Length; i++)
                if (_explicitTargets[i] >= 0 && _components[i] && _components[i].TryGetPreviewRequest(out var req))
                    smr.SetBlendShapeWeight(_explicitTargets[i], req.Weight);
            if (_bakedMesh) smr.sharedMesh = _bakedMesh;
            if (!_hasCompensations) return;
            for (int i = 0; i < _zeroedCompensateIndices.Count; i++)
                smr.SetBlendShapeWeight(_zeroedCompensateIndices[i], 0f);
            foreach (var pair in _appended)
            {
                var group = pair.Value;
                if (group.PosIndex < 0 && group.NegIndex < 0) continue;
                float weight = smr.GetBlendShapeWeight(pair.Key.Source);
                var sum = Vector2.zero;
                var diffs = group.Diffs;
                for (int i = 0; i < diffs.Count; i++)
                {
                    var diff = diffs[i];
                    float targetWeight = smr.GetBlendShapeWeight(diff.Target);
                    if (!Mathf.Approximately(targetWeight, 0f))
                        sum += (diff.Current.Evaluate(weight) - diff.Baked) * targetWeight;
                }
                if (!group.IsSplit)
                {
                    if (group.NegIndex >= 0) smr.SetBlendShapeWeight(group.NegIndex, Mathf.Max(-sum.x, 0f));
                    if (group.PosIndex >= 0) smr.SetBlendShapeWeight(group.PosIndex, Mathf.Max(sum.x, 0f));
                }
                else
                {
                    if (group.NegIndex >= 0)
                    {
                        smr.SetBlendShapeWeight(group.NegIndex, Mathf.Max(-sum.x, 0f));
                        smr.SetBlendShapeWeight(group.NegIndex + 1, Mathf.Max(-sum.y, 0f));
                    }
                    if (group.PosIndex >= 0)
                    {
                        smr.SetBlendShapeWeight(group.PosIndex, Mathf.Max(sum.x, 0f));
                        smr.SetBlendShapeWeight(group.PosIndex + 1, Mathf.Max(sum.y, 0f));
                    }
                }
            }
        }

        public void Dispose()
        {
            ClearSettleWatchers();
            _scratch.Clear();
            if (_bakedMesh) Object.DestroyImmediate(_bakedMesh);
            _bakedMesh = _sourceMesh = null;
            _originalRenderer = null;
            _bakedPlan = null;
            _bakedTerms = null;
            _bakedPassive = false;
            _appended.Clear();
            _zeroedCompensateIndices.Clear();
            _hasCompensations = _hasPendingDiffs = false;
            _compensateFrameCount = 0;
            _initialized = false;
        }
    }
}
#endif
