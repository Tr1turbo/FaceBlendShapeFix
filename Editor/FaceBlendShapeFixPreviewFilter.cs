#if FBF_NDMF
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using nadena.dev.ndmf.preview;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using static Triturbo.FaceBlendShapeFix.PreviewMeshBuilder;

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
            // Match the depth-first component order used by the avatar build pass.
            var ordered = context.GetSceneRoots()
                .SelectMany(root => context.GetComponentsInChildren<FaceBlendShapeFixComponent>(root, true))
                .Where(component => component != null && context.ActiveAndEnabled(component))
                .Select(c => (FaceBlendShapeFixPreviewState.ObserveTargetRenderer(context, c), c));
            return BlendShapeFixPlan.GroupComponents(ordered)
                .Where(g => passive || g.Any(FaceBlendShapeFixPreviewState.Active.Contains))
#if FBF_NDMF_1_15_1
                .Select(g => RenderGroup.For(g.Key).WithData(g.ToArray(), SameComponents))
#else
                .Select(g => RenderGroup.For(g.Key).WithData(g.ToArray()))
#endif
                .ToImmutableList();
        }

#if FBF_NDMF_1_15_1
        private static bool SameComponents(FaceBlendShapeFixComponent[] a, FaceBlendShapeFixComponent[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!ReferenceEquals(a[i], b[i])) return false;
            return true;
        }
#endif

        public Task<IRenderFilterNode> Instantiate(RenderGroup group, IEnumerable<(Renderer, Renderer)> proxyPairs,
            ComputeContext context)
        {
            var node = new PreviewNode(group.GetData<FaceBlendShapeFixComponent[]>());
            return node.Refresh(proxyPairs, context, RenderAspects.Everything);
        }
    }

    internal sealed class PreviewNode : IRenderFilterNode
    {
        private enum SettleState { Idle, Inspecting, Waiting, Requested }

        private readonly FaceBlendShapeFixComponent[] _components;
        private readonly Dictionary<int, (FaceBlendShapeFixComponent Component, float Weight)> _explicitWeights = new();
        private readonly Dictionary<int, float> _liveWeights = new();
        private readonly Dictionary<int, FrameCurve> _curves = new();
        private readonly Dictionary<int, ScaleBasis> _scaleBases = new();
        private readonly Dictionary<(int Source, float Width), CompensateChannel> _appended = new();
        private readonly PreviewMeshBuilder.CompensateScratch _scratch = new();
        private readonly PublishedValue<int> _settleVersion = new(0);
        private SkinnedMeshRenderer _originalRenderer;
        private Mesh _sourceMesh, _staticBakedMesh, _workingMesh;
        private ComputeContext _sourceMeshMonitor;
        private int _sourceDirtyCount;
        private BlendShapeFixPlan _bakedPlan;
        private Dictionary<(int Target, int Source, float Width), BlendShapeFixPlan.Coefficients> _bakedTerms;
        private bool _bakedPassive, _firstFrameAfterRefresh, _refreshQueued, _lastClampWeights;
        private SettleState _settle;
        private double _settleDeadline;
        private bool CanSettle => _bakedPassive && (_scaleBases.Count + _appended.Count > 0)
            && _explicitWeights.Count == 0 && !IsInspectingTargetOrComponents();
        internal static double ExternalSettleDelaySeconds = 1.0;
        public RenderAspects WhatChanged { get; private set; }

        internal PreviewNode(FaceBlendShapeFixComponent[] components) => _components = components;

        public Task<IRenderFilterNode> Refresh(IEnumerable<(Renderer, Renderer)> proxyPairs, ComputeContext context,
            RenderAspects updatedAspects)
        {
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

            if (!ReferenceEquals(_originalRenderer, original))
            {
                FaceBlendShapeFixPreviewState.ClearUpstreamBlendShapes(this, _originalRenderer);
            }
            _originalRenderer = original;
            var incoming = proxy ? proxy.sharedMesh : null;
            FaceBlendShapeFixPreviewState.SetUpstreamBlendShapes(this, original, incoming);
            _firstFrameAfterRefresh = true;
            WhatChanged = 0;
            context.Observe(_settleVersion);
            context.Observe(FaceBlendShapeFixPreviewState.ExplicitPreviewTargetVersion);
            bool passive = FaceBlendShapeFixPreviewFilter.ObservePassive(context);
            if (_explicitWeights.Count != 0) WhatChanged |= RenderAspects.Shapes;
            foreach (var target in _explicitWeights.Keys) _liveWeights.Remove(target);
            foreach (var component in _components)
                if (component) context.Observe(component);
            ReadExplicitRequests(incoming);
            if (!incoming)
            {
                if (_bakedPlan != null) WhatChanged |= RenderAspects.Mesh | RenderAspects.Shapes;
                Dispose();
                return Task.FromResult<IRenderFilterNode>(this);
            }
            if (_explicitWeights.Count != 0) WhatChanged |= RenderAspects.Shapes;
            bool meshChanged = HasSourceMeshChanged(incoming, updatedAspects);
            bool resetNeeded = meshChanged || _bakedPlan == null || passive != _bakedPassive;
            if (meshChanged) _scratch.Clear();
            if (resetNeeded || (updatedAspects & RenderAspects.Shapes) != 0) _liveWeights.Clear();
            float? Lookup(int source, string name)
            {
                if (_explicitWeights.TryGetValue(source, out var request)) return request.Weight;
                if (_liveWeights.TryGetValue(source, out var cached)) return cached;
                return proxy.GetBlendShapeWeight(source);
            }

            var current = BlendShapeFixPlan.Resolve(incoming, Lookup, _components,
                passive ? null : new HashSet<int>(_explicitWeights.Keys));
            _refreshQueued = false;
            _lastClampWeights = PlayerSettings.legacyClampBlendShapeWeights;
            if (resetNeeded || (_settle == SettleState.Requested && CanSettle))
                Rebase(incoming, passive ? current : BlendShapeFixPlan.Empty, passive);
            if (!ReferenceEquals(current, _bakedPlan)) UpdateChannels(current, proxy);
            WatchSettle();
            return Task.FromResult<IRenderFilterNode>(this);
        }

        private void ReadExplicitRequests(Mesh mesh)
        {
            _explicitWeights.Clear();
            if (!mesh) return;
            foreach (var component in _components)
            {
                if (!component || !component.TryGetPreviewRequest(out var req) || !req.IsPreviewEnable ||
                    string.IsNullOrEmpty(req.Target?.m_TargetShapeName)) continue;
                int target = mesh.GetBlendShapeIndex(req.Target.m_TargetShapeName);
                if (target >= 0) _explicitWeights[target] = (component, req.Weight);
            }
        }

        private bool HasSourceMeshChanged(Mesh incoming, RenderAspects updatedAspects)
        {
            if (!ReferenceEquals(incoming, _sourceMesh)) return true;
            if ((updatedAspects & RenderAspects.Mesh) == 0) return false;
            if (!EditorUtility.IsPersistent(incoming)) return true;
            return _sourceMeshMonitor == null || _sourceMeshMonitor.IsInvalidated ||
                EditorUtility.GetDirtyCount(incoming) != _sourceDirtyCount;
        }

        private void Rebase(Mesh source, BlendShapeFixPlan baselinePlan, bool passive)
        {
            var mesh = passive ? MeshBlendShapeProcessor.BakeCorrectedShapes(source, baselinePlan) : null;
            if (_workingMesh) Object.DestroyImmediate(_workingMesh);
            if (_staticBakedMesh) Object.DestroyImmediate(_staticBakedMesh);
            _sourceMesh = source;
            _sourceMeshMonitor = new ComputeContext("FaceBlendShapeFix SourceMesh");
            _sourceMeshMonitor.Observe(source);
            _sourceDirtyCount = EditorUtility.GetDirtyCount(source);
            _staticBakedMesh = mesh;
            _workingMesh = null;
            _bakedPlan = baselinePlan;
            _bakedTerms = baselinePlan.CompensateTerms();
            _bakedPassive = passive;
            if (_scaleBases.Count + _appended.Count > 0) WhatChanged |= RenderAspects.Shapes;
            _curves.Clear();
            _scaleBases.Clear();
            _appended.Clear();
            WhatChanged |= RenderAspects.Mesh;
        }

        private void CompactWorkingMesh()
        {
            if (_workingMesh) Object.DestroyImmediate(_workingMesh);
            _workingMesh = null;
            _appended.Clear();
            _scaleBases.Clear();
            WhatChanged |= RenderAspects.Mesh | RenderAspects.Shapes;
        }

        private readonly struct Diff
        {
            internal readonly int Target;
            internal readonly BlendShapeFixPlan.Coefficients Current;
            internal readonly Vector2 Baseline;
            internal Diff(int target, BlendShapeFixPlan.Coefficients current, Vector2 baseline)
            {
                Target = target;
                Current = current;
                Baseline = baseline;
            }
        }

        private Dictionary<(int Source, float Width), List<Diff>> ComputeDiffs(BlendShapeFixPlan current)
        {
            var result = new Dictionary<(int Source, float Width), List<Diff>>();
            var now = current.CompensateTerms();
            foreach (var group in now.Keys.Union(_bakedTerms.Keys).GroupBy(k => (k.Source, k.Width)))
            {
                current.Weights.TryGetValue(group.Key.Source, out float weight);
                _bakedPlan.Weights.TryGetValue(group.Key.Source, out float bakedWeight);
                var diffs = new List<Diff>();
                bool needed = _appended.ContainsKey(group.Key);
                foreach (var key in group)
                {
                    now.TryGetValue(key, out var after);
                    _bakedTerms.TryGetValue(key, out var before);
                    var baseline = before.Evaluate(bakedWeight);
                    needed |= !after.Inverse.Equals(before.Inverse) || !after.Constant.Equals(before.Constant)
                        || !after.Evaluate(weight).Equals(baseline);
                    diffs.Add(new Diff(key.Target, after, baseline));
                }
                if (needed) result.Add(group.Key, diffs);
            }
            return result;
        }

        private FrameCurve Curve(int index)
        {
            if (!_curves.TryGetValue(index, out var curve))
                _curves[index] = curve = new FrameCurve(_sourceMesh, index);
            return curve;
        }

        private int Append(int source, float width, CompensateSide side, bool positive, int frame = -1)
        {
            if (!_workingMesh)
            {
                var baseMesh = _staticBakedMesh ? _staticBakedMesh : _sourceMesh;
                _workingMesh = Object.Instantiate(baseMesh);
                _workingMesh.name = _sourceMesh.name + "_Preview";
            }
            WhatChanged |= RenderAspects.Mesh;
            return PreviewMeshBuilder.AppendCompensate(_sourceMesh, _workingMesh, source, width, side, positive, _scratch, frame);
        }

        private const int MinRetiredSlotCompactThreshold = 32;

        private void UpdateChannels(BlendShapeFixPlan current, SkinnedMeshRenderer proxy)
        {
            float CurrentTargetWeight(int target) =>
                _explicitWeights.TryGetValue(target, out var req) ? req.Weight :
                _liveWeights.TryGetValue(target, out var cached) ? cached :
                proxy.GetBlendShapeWeight(target);

            var groups = ComputeDiffs(current);
            int retiredSlots = 0, activeSlots = 0;
            List<(int Source, float Width)> pruneChannels = null;
            foreach (var (key, channel) in _appended)
            {
                if (!groups.ContainsKey(key))
                {
                    if (channel.Diffs.Count > 0)
                    {
                        channel.Diffs.Clear();
                        WhatChanged |= RenderAspects.Shapes;
                    }
                    int total = channel.TotalSlots;
                    if (total == 0) (pruneChannels ??= new()).Add(key);
                    else retiredSlots += total;
                }
                else
                {
                    int retired = channel.RetiredSlots;
                    retiredSlots += retired;
                    activeSlots += channel.TotalSlots - retired;
                }
            }
            if (pruneChannels != null)
                foreach (var key in pruneChannels) _appended.Remove(key);
            List<int> pruneScales = null;
            foreach (var (index, basis) in _scaleBases)
            {
                current.Targets.TryGetValue(index, out var now);
                _bakedPlan.Targets.TryGetValue(index, out var before);
                float delta = (now?.Scale ?? 1f) - (before?.Scale ?? 1f);
                int total = basis.TotalSlots;
                if (delta == 0f)
                {
                    if (total == 0) (pruneScales ??= new()).Add(index);
                    else retiredSlots += total;
                }
                else activeSlots += total;
            }
            if (pruneScales != null)
                foreach (var index in pruneScales) _scaleBases.Remove(index);
            if (retiredSlots >= Mathf.Max(MinRetiredSlotCompactThreshold, activeSlots * 2))
            {
                CompactWorkingMesh();
                groups = ComputeDiffs(current);
            }
            foreach (var (key, diffs) in groups)
            {
                if (!_appended.TryGetValue(key, out var channel))
                    _appended[key] = channel = new CompensateChannel();
                channel.Diffs = diffs;
                current.Weights.TryGetValue(key.Source, out float weight);
                bool split = false;
                var currentSum = Vector2.zero;
                foreach (var diff in diffs)
                {
                    var curve = Curve(diff.Target);
                    var sides = diff.Current.Evaluate(weight) - diff.Baseline;
                    split |= sides.x != sides.y || diff.Current.Inverse.x != diff.Current.Inverse.y;
                    float ratio = curve.EvaluateCorrectionRatio(CurrentTargetWeight(diff.Target), _lastClampWeights);
                    currentSum += sides * (100f * ratio);
                }
                channel.Ensure(split, currentSum, _lastClampWeights, (side, pos) => Append(key.Source, key.Width, side, pos));
                WhatChanged |= RenderAspects.Shapes;
            }
            foreach (int index in current.Targets.Keys.Union(_bakedPlan.Targets.Keys).Union(_scaleBases.Keys).ToArray())
            {
                current.Targets.TryGetValue(index, out var now);
                _bakedPlan.Targets.TryGetValue(index, out var before);
                float delta = (now?.Scale ?? 1f) - (before?.Scale ?? 1f);
                if (!_scaleBases.TryGetValue(index, out var basis))
                {
                    if (delta == 0 || _sourceMesh.GetBlendShapeFrameCount(index) == 0) continue;
                    _scaleBases[index] = basis = new ScaleBasis(Curve(index));
                }
                basis.Ensure(delta, CurrentTargetWeight(index), _lastClampWeights,
                    (frame, pos) => Append(index, 0f, CompensateSide.Both, pos, frame));
                WhatChanged |= RenderAspects.Shapes;
            }
        }

        private sealed class CompensateChannel
        {
            private SignedSlotList _left = new(), _right, _retired;
            internal List<Diff> Diffs = new();
            internal int RetiredSlots => _retired?.SlotCount ?? 0;
            internal int TotalSlots => _left.SlotCount + (_right?.SlotCount ?? 0) + RetiredSlots;

            internal void Ensure(bool split, Vector2 currentSum, bool clamp, System.Func<CompensateSide, bool, int> append)
            {
                if (split && _right == null)
                {
                    _retired = _left;
                    _left = new();
                    _right = new();
                }
                if (_right == null)
                {
                    _left.Ensure(currentSum.x, clamp, pos => append(CompensateSide.Both, pos));
                }
                else
                {
                    _left.Ensure(currentSum.x, clamp, pos => append(CompensateSide.Left, pos));
                    _right.Ensure(currentSum.y, clamp, pos => append(CompensateSide.Right, pos));
                }
            }

            internal bool Apply(SkinnedMeshRenderer smr, Vector2 sum, bool clamp)
            {
                _retired?.Apply(smr, 0f, clamp);
                bool overflow = _left.Apply(smr, sum.x, clamp);
                if (_right != null) overflow |= _right.Apply(smr, sum.y, clamp);
                return overflow;
            }
        }

        private sealed class ScaleBasis
        {
            private readonly FrameCurve _curve;
            private readonly SignedSlotList[] _frames;
            private float _delta;
            internal int TotalSlots
            {
                get
                {
                    int sum = 0;
                    for (int i = 0; i < _frames.Length; i++) sum += _frames[i].SlotCount;
                    return sum;
                }
            }
            internal ScaleBasis(FrameCurve curve)
            {
                _curve = curve;
                _frames = new SignedSlotList[curve.Count];
                for (int i = 0; i < _frames.Length; i++) _frames[i] = new SignedSlotList();
            }
            internal void Ensure(float delta, float currentWeight, bool clamp, System.Func<int, bool, int> append)
            {
                _delta = delta;
                var (upper, hi, lo) = _curve.Evaluate(currentWeight, clamp);
                for (int i = 0; i < _frames.Length; i++)
                {
                    float currentValue = 100f * delta * (i == upper ? hi : i == upper - 1 ? lo : 0f);
                    _frames[i].Ensure(currentValue, clamp, pos => append(i, pos));
                }
            }
            internal bool Apply(SkinnedMeshRenderer smr, float weight, bool clamp)
            {
                var (upper, hi, lo) = _curve.Evaluate(weight, clamp);
                bool overflow = false;
                for (int i = 0; i < _frames.Length; i++)
                {
                    float value = 100f * _delta * (i == upper ? hi : i == upper - 1 ? lo : 0f);
                    overflow |= _frames[i].Apply(smr, value, clamp);
                }
                return overflow;
            }
        }

        private bool IsInspectingTargetOrComponents() =>
            (_originalRenderer && (Selection.Contains(_originalRenderer) || Selection.Contains(_originalRenderer.gameObject))) ||
            _components.Any(c => c && (Selection.Contains(c) || Selection.Contains(c.gameObject)));

        private void SetState(SettleState state)
        {
            if (_settle == state) return;
            Selection.selectionChanged -= OnSelectionChanged;
            EditorApplication.update -= CheckTimer;
            _settle = state;
            if (state == SettleState.Inspecting || state == SettleState.Waiting)
                Selection.selectionChanged += OnSelectionChanged;
            if (state == SettleState.Waiting) EditorApplication.update += CheckTimer;
        }

        private void WatchSettle()
        {
            _settleDeadline = EditorApplication.timeSinceStartup + ExternalSettleDelaySeconds;
            SetState(!_bakedPassive || _scaleBases.Count + _appended.Count == 0 ? SettleState.Idle :
                CanSettle ? SettleState.Waiting : SettleState.Inspecting);
        }

        private void OnSelectionChanged()
        {
            WatchSettle();
            if (CanSettle && GUIUtility.hotControl == 0) RequestSettle();
        }

        private void CheckTimer()
        {
            if (EditorApplication.timeSinceStartup >= _settleDeadline && GUIUtility.hotControl == 0 && CanSettle)
                RequestSettle();
        }

        private void RequestSettle()
        {
            SetState(SettleState.Requested);
            QueueRefresh();
        }

        private void QueueRefresh()
        {
            if (_refreshQueued) return;
            _refreshQueued = true;
            _settleVersion.Value++;
        }

        public void OnFrame(Renderer original, Renderer proxy)
        {
            if (!_firstFrameAfterRefresh) WhatChanged = 0;
            _firstFrameAfterRefresh = false;
            if (!(proxy is SkinnedMeshRenderer smr) || _bakedPlan == null) return;
            var activeMesh = _workingMesh ? _workingMesh : _staticBakedMesh;
            if (activeMesh) smr.sharedMesh = activeMesh;
            foreach (var (target, winner) in _explicitWeights)
            {
                var component = winner.Component;
                if (component && component.TryGetPreviewRequest(out var request) && request.IsPreviewEnable &&
                    request.Target?.m_TargetShapeName == _sourceMesh.GetBlendShapeName(target))
                    smr.SetBlendShapeWeight(target, request.Weight);
            }

            foreach (var (source, baseline) in _bakedPlan.Weights)
            {
                float live = smr.GetBlendShapeWeight(source);
                float previous = _liveWeights.TryGetValue(source, out var cached) ? cached : baseline;
                _liveWeights[source] = live;
                if (live.Equals(previous)) continue;
                foreach (var (key, coefficients) in _bakedTerms)
                    if (key.Source == source && !coefficients.Inverse.Equals(Vector2.zero) &&
                        (!_appended.TryGetValue((source, key.Width), out var channel) || channel.Diffs.Count == 0))
                    {
                        QueueRefresh();
                        break;
                    }
            }
            bool clamp = PlayerSettings.legacyClampBlendShapeWeights;
            if (clamp != _lastClampWeights) QueueRefresh();
            foreach (var (target, basis) in _scaleBases)
                if (basis.Apply(smr, smr.GetBlendShapeWeight(target), clamp)) QueueRefresh();
            foreach (var (key, channel) in _appended)
            {
                float weight = smr.GetBlendShapeWeight(key.Source);
                var sum = Vector2.zero;
                foreach (var diff in channel.Diffs)
                {
                    float ratio = _curves[diff.Target].EvaluateCorrectionRatio(smr.GetBlendShapeWeight(diff.Target), clamp);
                    sum += (diff.Current.Evaluate(weight) - diff.Baseline) * (100f * ratio);
                }
                if (channel.Apply(smr, sum, clamp)) QueueRefresh();
            }
        }

        public void Dispose()
        {
            SetState(SettleState.Idle);
            _scratch.Clear();
            if (_workingMesh) Object.DestroyImmediate(_workingMesh);
            if (_staticBakedMesh) Object.DestroyImmediate(_staticBakedMesh);
            _sourceMesh = _staticBakedMesh = _workingMesh = null;
            _sourceMeshMonitor = null;
            _sourceDirtyCount = 0;
            _bakedPlan = null;
            _bakedTerms = null;
            FaceBlendShapeFixPreviewState.ClearUpstreamBlendShapes(this, _originalRenderer);
            _originalRenderer = null;
            _appended.Clear();
            _scaleBases.Clear();
            _curves.Clear();
            _liveWeights.Clear();
            _explicitWeights.Clear();
        }
    }
}
#endif
