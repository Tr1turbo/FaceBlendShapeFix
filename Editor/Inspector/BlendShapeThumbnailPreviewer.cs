using System;
using System.Collections.Generic;
using System.Diagnostics;
using Triturbo.FaceBlendShapeFix.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Triturbo.FaceBlendShapeFix.Inspector
{
    internal enum ThumbnailFramingMode
    {
        FullFace = 0,
        ZoomToBounds = 1,
        SceneCamera = 2
    }

    internal sealed class BlendShapeThumbnailPreviewer : IDisposable
    {
        internal sealed class ThumbnailEntry : IDisposable
        {
            public string BlendShapeName;
            public int ShapeIndex;
            public float CaptureMaxWeight;
            public Texture ShapeTexture;
            public Texture HeatmapTexture;
            public bool HasDeformation;
            public int AffectedVertexCount;
            public float MaxDisplacement;

            // Compact affected geometry for fast zero-GC heatmap updates
            public int[] AffectedVertexIndices;
            public int[] AffectedTriangles;

            // Saved camera framing for high-res interactive popup
            public Vector3 FocusCenter;
            public float BaseCameraDistance;
            public float CameraFov;
            public Vector3 BaseForward;
            public Vector3 BaseUp;

            public void Dispose()
            {
                DestroyTexture(ref ShapeTexture);
                DestroyTexture(ref HeatmapTexture);
            }
        }

        private const int ThumbnailResolution = 160;
        private const int PopupRenderResolution = 512;
        private const float DefaultFieldOfView = 24f;
        private const float DeformationEpsilonSqr = 1e-10f; // (1e-5 m)^2
        private const float HeatmapMinReferenceDisplacement = 0.002f; // 2 mm floor
        private const float HeatmapSurfaceBias = 0.00025f;
        private const double FrameBudgetMilliseconds = 16.0;

        private readonly Dictionary<string, ThumbnailEntry> _cache = new(StringComparer.Ordinal);
        private readonly Queue<string> _pendingQueue = new();
        private readonly HashSet<string> _pendingSet = new(StringComparer.Ordinal);
        private readonly Queue<string> _pendingHeatmapQueue = new();
        private readonly HashSet<string> _pendingHeatmapSet = new(StringComparer.Ordinal);

        private SkinnedMeshRenderer _renderer;
        private Mesh _sourceMesh;
        private FaceBlendShapeFixComponent _component;
        private ThumbnailFramingMode _framingMode = ThumbnailFramingMode.FullFace;
        private Color _backgroundColor = new Color(0.255f, 0.255f, 0.255f, 1f);

        // GPU direct-render capability check
        private bool _gpuCapabilityChecked;
        private bool _useGpuDirectCopy;

        // Single reusable MSAA + resolve scratch RenderTextures for static thumbnail capture
        private RenderTexture _scratchRenderRt;
        private RenderTexture _scratchResolveRt;
        private int _scratchResolution;

        // Shared baking resources (isolated from user's SkinnedMeshRenderer)
        private PreviewRenderUtility _previewUtility;
        private GameObject _bakerObject;
        private SkinnedMeshRenderer _bakerRenderer;
        private bool _bakerAttached;
        private Mesh _baseBakedMesh;
        private Mesh _shapeBakedMesh;
        private Mesh _heatmapOverlayMesh;
        private Material _heatmapMaterial;
        private Vector3[] _baseWorldVertices;
        private int[][] _baseSubmeshTriangles;
        private bool[] _affectedMaskScratch;
        private Vector3[] _heatmapVertsScratch;
        private Color32[] _heatmapColorsScratch;
        private Matrix4x4 _bakedToWorld;

        // Shared camera framing for FullFace / SceneCamera modes
        private bool _contextInitialized;
        private Vector3 _faceForward;
        private Vector3 _faceUp;
        private readonly List<Vector3> _fullFaceVertices = new();
        private Vector3 _sharedFocusCenter;
        private float _sharedCameraDistance;
        private Vector3 _sharedCameraForward;
        private Vector3 _sharedCameraUp;
        private float _sharedCameraFov = DefaultFieldOfView;

        public ThumbnailFramingMode FramingMode
        {
            get => _framingMode;
            set
            {
                if (_framingMode == value) return;
                _framingMode = value;
                Invalidate();
            }
        }

        public bool HasPendingCaptures => _pendingQueue.Count > 0 || _pendingHeatmapQueue.Count > 0;
        public int Generation { get; private set; }
        public bool IsDisposed { get; private set; }

        public void SyncContext(FaceBlendShapeFixComponent component, SkinnedMeshRenderer renderer, Color backgroundColor)
        {
            Mesh mesh = renderer != null ? renderer.sharedMesh : null;
            bool bgChanged = !ColorsApproximatelyEqual(_backgroundColor, backgroundColor);
            if (_component == component && _renderer == renderer && _sourceMesh == mesh && !bgChanged)
            {
                return;
            }

            _component = component;
            _renderer = renderer;
            _sourceMesh = mesh;
            _backgroundColor = backgroundColor;
            Invalidate();
        }

        public void Invalidate()
        {
            Generation++;
            ClearEntries();
            _pendingQueue.Clear();
            _pendingSet.Clear();
            _pendingHeatmapQueue.Clear();
            _pendingHeatmapSet.Clear();
            DetachBaker();
            _contextInitialized = false;
            _baseWorldVertices = null;
            _baseSubmeshTriangles = null;
            _affectedMaskScratch = null;
            _heatmapVertsScratch = null;
            _heatmapColorsScratch = null;
        }

        public bool TryGetThumbnail(string blendShapeName, bool requireHeatmap, bool requestCapture, out ThumbnailEntry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(blendShapeName) || _renderer == null || _sourceMesh == null)
            {
                return false;
            }

            if (_cache.TryGetValue(blendShapeName, out entry))
            {
                if (requestCapture && requireHeatmap &&
                    entry != null &&
                    entry.HasDeformation &&
                    entry.HeatmapTexture == null &&
                    _pendingHeatmapSet.Add(blendShapeName))
                {
                    _pendingHeatmapQueue.Enqueue(blendShapeName);
                }

                return true;
            }

            if (requestCapture && _pendingSet.Add(blendShapeName))
            {
                _pendingQueue.Enqueue(blendShapeName);
            }

            return false;
        }

        public bool ProcessPendingCaptures(bool heatmapEnabled)
        {
            if ((_pendingQueue.Count == 0 && _pendingHeatmapQueue.Count == 0) ||
                _renderer == null ||
                _sourceMesh == null)
            {
                return false;
            }

            if (!EnsureRenderContext())
            {
                _pendingQueue.Clear();
                _pendingSet.Clear();
                _pendingHeatmapQueue.Clear();
                _pendingHeatmapSet.Clear();
                return false;
            }

            bool capturedAny = false;
            var stopwatch = Stopwatch.StartNew();

            try
            {
                AttachBakerToSource();

                while (_pendingQueue.Count > 0)
                {
                    string shapeName = _pendingQueue.Dequeue();
                    _pendingSet.Remove(shapeName);

                    if (string.IsNullOrEmpty(shapeName) || _cache.ContainsKey(shapeName))
                    {
                        continue;
                    }

                    ThumbnailEntry entry = CaptureBlendShape(shapeName, heatmapEnabled);
                    if (entry != null)
                    {
                        _cache[shapeName] = entry;
                        capturedAny = true;
                    }

                    if (stopwatch.Elapsed.TotalMilliseconds >= FrameBudgetMilliseconds)
                    {
                        return capturedAny;
                    }
                }

                while (_pendingHeatmapQueue.Count > 0)
                {
                    string shapeName = _pendingHeatmapQueue.Dequeue();
                    _pendingHeatmapSet.Remove(shapeName);

                    if (string.IsNullOrEmpty(shapeName) ||
                        !_cache.TryGetValue(shapeName, out ThumbnailEntry entry) ||
                        entry == null ||
                        entry.HeatmapTexture != null)
                    {
                        continue;
                    }

                    CaptureHeatmapForEntry(entry);
                    capturedAny = true;

                    if (stopwatch.Elapsed.TotalMilliseconds >= FrameBudgetMilliseconds)
                    {
                        return capturedAny;
                    }
                }
            }
            finally
            {
                if (!HasPendingCaptures)
                {
                    DetachBaker();
                }
            }

            return capturedAny;
        }

        /// <summary>
        /// Renders a high-resolution preview directly into <paramref name="reusableOutput"/> in a single pass.
        /// Caller owns <paramref name="reusableOutput"/> and must destroy it when done.
        /// </summary>
        public Texture RenderInteractivePreview(
            ThumbnailEntry entry,
            float weight,
            float yawDegrees,
            float pitchDegrees,
            float zoomScale,
            bool showHeatmap,
            Color backgroundColor,
            ref Texture reusableOutput)
        {
            if (entry == null || entry.ShapeIndex < 0 || !EnsureRenderContext())
            {
                return reusableOutput;
            }

            if (entry.ShapeIndex >= _sourceMesh.blendShapeCount ||
                !string.Equals(_sourceMesh.GetBlendShapeName(entry.ShapeIndex), entry.BlendShapeName, StringComparison.Ordinal))
            {
                Invalidate();
                return reusableOutput;
            }

            try
            {
                AttachBakerToSource();

                // Lazily scan deformed vertices at max weight once if heatmap is requested in popup.
                if (showHeatmap && entry.AffectedVertexIndices == null)
                {
                    _bakerRenderer.SetBlendShapeWeight(entry.ShapeIndex, entry.CaptureMaxWeight);
                    _shapeBakedMesh.Clear();
                    _bakerRenderer.BakeMesh(_shapeBakedMesh, true);
                    ScanDeformedVertices(_shapeBakedMesh, out entry.AffectedVertexIndices, out _, out entry.MaxDisplacement);
                    entry.AffectedVertexCount = entry.AffectedVertexIndices.Length;
                    entry.HasDeformation = entry.AffectedVertexCount > 0;
                }

                _bakerRenderer.SetBlendShapeWeight(entry.ShapeIndex, weight);
                _shapeBakedMesh.Clear();
                _bakerRenderer.BakeMesh(_shapeBakedMesh, true);
                _bakerRenderer.SetBlendShapeWeight(entry.ShapeIndex, 0f);
            }
            finally
            {
                DetachBaker();
            }

            Vector3 baseForward = entry.BaseForward.sqrMagnitude > 1e-6f ? entry.BaseForward.normalized : _faceForward;
            Vector3 baseUp = entry.BaseUp.sqrMagnitude > 1e-6f ? entry.BaseUp.normalized : _faceUp;
            Vector3 baseRight = Vector3.Cross(baseUp, baseForward).normalized;
            if (baseRight.sqrMagnitude < 1e-6f) baseRight = Vector3.right;
            baseUp = Vector3.Cross(baseForward, baseRight).normalized;

            Quaternion orbitRot = Quaternion.AngleAxis(yawDegrees, baseUp) * Quaternion.AngleAxis(-pitchDegrees, baseRight);
            Vector3 camDirFromCenter = orbitRot * baseForward;
            Vector3 camUp = orbitRot * baseUp;
            float distance = Mathf.Max(0.02f, entry.BaseCameraDistance / Mathf.Clamp(zoomScale, 0.35f, 3.0f));
            Vector3 camPos = entry.FocusCenter + camDirFromCenter * distance;
            Quaternion camRot = Quaternion.LookRotation(-camDirFromCenter, camUp);

            Mesh heatmapMesh = null;
            if (showHeatmap && entry.HasDeformation && !Mathf.Approximately(weight, 0f))
            {
                float referenceMax = Mathf.Max(entry.MaxDisplacement, HeatmapMinReferenceDisplacement);
                heatmapMesh = BuildCompactHeatmapOverlayMesh(entry, _shapeBakedMesh, camPos, referenceMax);
            }

            RenderSinglePassInto(
                _shapeBakedMesh,
                heatmapMesh,
                camPos,
                camRot,
                entry.CameraFov,
                PopupRenderResolution,
                backgroundColor,
                keepAsRenderTexture: true,
                ref reusableOutput);

            return reusableOutput;
        }

        public void Dispose()
        {
            IsDisposed = true;
            Invalidate();
            ReleaseScratchRenderTexture();

            if (_previewUtility != null)
            {
                _previewUtility.Cleanup();
                _previewUtility = null;
            }

            if (_bakerObject != null)
            {
                Object.DestroyImmediate(_bakerObject);
                _bakerObject = null;
                _bakerRenderer = null;
            }

            if (_baseBakedMesh != null)
            {
                Object.DestroyImmediate(_baseBakedMesh);
                _baseBakedMesh = null;
            }

            if (_shapeBakedMesh != null)
            {
                Object.DestroyImmediate(_shapeBakedMesh);
                _shapeBakedMesh = null;
            }

            if (_heatmapOverlayMesh != null)
            {
                Object.DestroyImmediate(_heatmapOverlayMesh);
                _heatmapOverlayMesh = null;
            }

            if (_heatmapMaterial != null)
            {
                Object.DestroyImmediate(_heatmapMaterial);
                _heatmapMaterial = null;
            }

            _renderer = null;
            _sourceMesh = null;
            _component = null;
        }

        internal static void DestroyTexture(ref Texture texture)
        {
            if (texture == null) return;

            if (texture is RenderTexture rt)
            {
                if (RenderTexture.active == rt)
                {
                    RenderTexture.active = null;
                }
                rt.Release();
            }

            Object.DestroyImmediate(texture);
            texture = null;
        }

        private void ClearEntries()
        {
            foreach (var entry in _cache.Values)
            {
                entry?.Dispose();
            }
            _cache.Clear();
        }

        private bool EnsureRenderContext()
        {
            if (_renderer == null || _sourceMesh == null)
            {
                return false;
            }

            if (_contextInitialized && _previewUtility != null && _bakerRenderer != null && _baseBakedMesh != null)
            {
                return true;
            }

            EnsureGpuCapability();
            EnsurePreviewUtility();
            EnsureBakerRenderer();
            EnsureHeatmapMaterial();

            try
            {
                AttachBakerToSource();

                int blendShapeCount = _sourceMesh.blendShapeCount;
                for (int i = 0; i < blendShapeCount; i++)
                {
                    _bakerRenderer.SetBlendShapeWeight(i, 0f);
                }

                _baseBakedMesh.Clear();
                _bakerRenderer.BakeMesh(_baseBakedMesh, true);
            }
            finally
            {
                DetachBaker();
            }

            Transform smrTransform = _renderer.transform;
            _bakedToWorld = Matrix4x4.TRS(smrTransform.position, smrTransform.rotation, Vector3.one);

            Vector3[] localBaseVerts = _baseBakedMesh.vertices;
            int vertCount = localBaseVerts.Length;
            _baseWorldVertices = new Vector3[vertCount];
            for (int i = 0; i < vertCount; i++)
            {
                _baseWorldVertices[i] = _bakedToWorld.MultiplyPoint3x4(localBaseVerts[i]);
            }

            _baseSubmeshTriangles = null;
            _affectedMaskScratch = null;
            _heatmapVertsScratch = null;
            _heatmapColorsScratch = null;

            ResolveFaceOrientationAndBounds();

            if (_framingMode == ThumbnailFramingMode.SceneCamera)
            {
                ResolveSceneCamera(
                    out _sharedFocusCenter,
                    out _sharedCameraDistance,
                    out _sharedCameraForward,
                    out _sharedCameraUp,
                    out _sharedCameraFov);
            }
            else
            {
                ComputeCameraFramingForPoints(
                    _fullFaceVertices,
                    1.06f,
                    0.035f,
                    out _sharedFocusCenter,
                    out _sharedCameraDistance,
                    out _sharedCameraForward,
                    out _sharedCameraUp);
                _sharedCameraFov = DefaultFieldOfView;
            }

            _contextInitialized = true;
            return true;
        }

        private void EnsureGpuCapability()
        {
            if (_gpuCapabilityChecked) return;
            _gpuCapabilityChecked = true;

            bool supportsHalfRender = SystemInfo.IsFormatSupported(GraphicsFormat.R16G16B16A16_SFloat, FormatUsage.Render);
            bool supportsRtToTexCopy = (SystemInfo.copyTextureSupport & CopyTextureSupport.RTToTexture) != 0;
            _useGpuDirectCopy = supportsHalfRender && supportsRtToTexCopy;
        }

        private void EnsurePreviewUtility()
        {
            if (_previewUtility != null) return;

            _previewUtility = new PreviewRenderUtility();
            _previewUtility.cameraFieldOfView = DefaultFieldOfView;
            _previewUtility.camera.clearFlags = CameraClearFlags.SolidColor;
            _previewUtility.camera.nearClipPlane = 0.005f;
            _previewUtility.camera.farClipPlane = 100f;
            _previewUtility.ambientColor = new Color(0.5f, 0.5f, 0.5f, 1f);
        }

        private void EnsureBakerRenderer()
        {
            if (_bakerObject == null)
            {
                _bakerObject = new GameObject("__FBF_ThumbnailBaker")
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                _bakerRenderer = _bakerObject.AddComponent<SkinnedMeshRenderer>();
                _bakerRenderer.enabled = false;
            }

            if (_baseBakedMesh == null)
            {
                _baseBakedMesh = new Mesh
                {
                    name = "__FBF_BaseBakedMesh",
                    hideFlags = HideFlags.HideAndDontSave
                };
            }

            if (_shapeBakedMesh == null)
            {
                _shapeBakedMesh = new Mesh
                {
                    name = "__FBF_ShapeBakedMesh",
                    hideFlags = HideFlags.HideAndDontSave
                };
            }

            if (_heatmapOverlayMesh == null)
            {
                _heatmapOverlayMesh = new Mesh
                {
                    name = "__FBF_HeatmapOverlayMesh",
                    hideFlags = HideFlags.HideAndDontSave
                };
            }
        }

        private void EnsureHeatmapMaterial()
        {
            if (_heatmapMaterial != null) return;

            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) return;

            _heatmapMaterial = new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            _heatmapMaterial.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _heatmapMaterial.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _heatmapMaterial.SetInt("_Cull", (int)CullMode.Off);
            _heatmapMaterial.SetInt("_ZWrite", 0);
            _heatmapMaterial.SetInt("_ZTest", (int)CompareFunction.LessEqual);
        }

        private void AttachBakerToSource()
        {
            if (_bakerAttached || _bakerObject == null || _bakerRenderer == null || _renderer == null || _sourceMesh == null)
            {
                return;
            }

            Transform smrTransform = _renderer.transform;
            _bakerObject.transform.SetPositionAndRotation(smrTransform.position, smrTransform.rotation);
            _bakerObject.transform.localScale = smrTransform.lossyScale;

            _bakerRenderer.sharedMesh = _sourceMesh;
            _bakerRenderer.bones = _renderer.bones;
            _bakerRenderer.rootBone = _renderer.rootBone;
            _bakerRenderer.updateWhenOffscreen = true;
            _bakerAttached = true;
        }

        private void DetachBaker()
        {
            if (!_bakerAttached || _bakerRenderer == null)
            {
                return;
            }

            _bakerRenderer.updateWhenOffscreen = false;
            _bakerRenderer.sharedMesh = null;
            _bakerRenderer.bones = Array.Empty<Transform>();
            _bakerRenderer.rootBone = null;
            _bakerAttached = false;
        }

        private void EnsureHeatmapScratchData()
        {
            if (_baseBakedMesh == null || _baseWorldVertices == null)
            {
                return;
            }

            int vertCount = _baseWorldVertices.Length;
            if (_baseSubmeshTriangles == null)
            {
                int subMeshCount = _baseBakedMesh.subMeshCount;
                _baseSubmeshTriangles = new int[subMeshCount][];
                for (int sub = 0; sub < subMeshCount; sub++)
                {
                    _baseSubmeshTriangles[sub] = _baseBakedMesh.GetTriangles(sub);
                }
            }

            if (_affectedMaskScratch == null || _affectedMaskScratch.Length != vertCount)
            {
                _affectedMaskScratch = new bool[vertCount];
            }

            if (_heatmapVertsScratch == null || _heatmapVertsScratch.Length != vertCount)
            {
                _heatmapVertsScratch = new Vector3[vertCount];
            }

            if (_heatmapColorsScratch == null || _heatmapColorsScratch.Length != vertCount)
            {
                _heatmapColorsScratch = new Color32[vertCount];
            }
        }

        private void EnsureEntryAffectedTriangles(ThumbnailEntry entry)
        {
            if (entry == null || entry.AffectedTriangles != null || entry.AffectedVertexIndices == null || entry.AffectedVertexIndices.Length == 0)
            {
                return;
            }

            EnsureHeatmapScratchData();
            if (_baseSubmeshTriangles == null || _affectedMaskScratch == null)
            {
                entry.AffectedTriangles = Array.Empty<int>();
                return;
            }

            Array.Clear(_affectedMaskScratch, 0, _affectedMaskScratch.Length);
            int[] affected = entry.AffectedVertexIndices;
            for (int k = 0; k < affected.Length; k++)
            {
                int idx = affected[k];
                if (idx >= 0 && idx < _affectedMaskScratch.Length)
                {
                    _affectedMaskScratch[idx] = true;
                }
            }

            var triList = new List<int>(affected.Length * 6);
            for (int sub = 0; sub < _baseSubmeshTriangles.Length; sub++)
            {
                int[] tris = _baseSubmeshTriangles[sub];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int i0 = tris[t];
                    int i1 = tris[t + 1];
                    int i2 = tris[t + 2];
                    if (_affectedMaskScratch[i0] || _affectedMaskScratch[i1] || _affectedMaskScratch[i2])
                    {
                        triList.Add(i0);
                        triList.Add(i1);
                        triList.Add(i2);
                    }
                }
            }

            entry.AffectedTriangles = triList.ToArray();
        }

        private bool EnsureScratchRenderTexture(int resolution)
        {
            if (_scratchResolution == resolution &&
                _scratchRenderRt != null && _scratchRenderRt.IsCreated() &&
                _scratchResolveRt != null && _scratchResolveRt.IsCreated())
            {
                return true;
            }

            ReleaseScratchRenderTexture();
            _scratchRenderRt = CreateRenderTexture(resolution, depth: 24, antiAliasing: 4);
            _scratchResolveRt = CreateRenderTexture(resolution, depth: 0, antiAliasing: 1);
            if (_scratchRenderRt == null || _scratchResolveRt == null)
            {
                ReleaseScratchRenderTexture();
                return false;
            }

            _scratchResolution = resolution;
            return true;
        }

        private void ReleaseScratchRenderTexture()
        {
            if (_scratchRenderRt != null)
            {
                if (RenderTexture.active == _scratchRenderRt) RenderTexture.active = null;
                _scratchRenderRt.Release();
                Object.DestroyImmediate(_scratchRenderRt);
                _scratchRenderRt = null;
            }

            if (_scratchResolveRt != null)
            {
                if (RenderTexture.active == _scratchResolveRt) RenderTexture.active = null;
                _scratchResolveRt.Release();
                Object.DestroyImmediate(_scratchResolveRt);
                _scratchResolveRt = null;
            }

            _scratchResolution = 0;
        }

        private static RenderTexture CreateRenderTexture(int resolution, int depth, int antiAliasing)
        {
            int aa = Mathf.Clamp(antiAliasing, 1, 4);
            var rt = new RenderTexture(resolution, resolution, depth, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                hideFlags = HideFlags.HideAndDontSave,
                enableRandomWrite = false,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                antiAliasing = aa
            };
            if (!rt.Create())
            {
                // Retry without MSAA if the hardware does not support 4x MSAA on ARGBHalf.
                if (aa > 1)
                {
                    rt.antiAliasing = 1;
                    if (rt.Create())
                    {
                        return rt;
                    }
                }
                Object.DestroyImmediate(rt);
                return null;
            }
            return rt;
        }

        private void ResolveFaceOrientationAndBounds()
        {
            Animator animator = _renderer.GetComponentInParent<Animator>();
            Transform rootTransform = animator != null ? animator.transform : _renderer.transform.root;

            _faceForward = rootTransform != null ? rootTransform.forward : _renderer.transform.forward;
            _faceUp = rootTransform != null ? rootTransform.up : Vector3.up;
            if (_faceForward.sqrMagnitude < 1e-6f) _faceForward = Vector3.forward;
            if (_faceUp.sqrMagnitude < 1e-6f) _faceUp = Vector3.up;
            _faceForward.Normalize();
            _faceUp.Normalize();

            _fullFaceVertices.Clear();

            // Priority 1: Use TargetShapes (eye/mouth targets) to locate the face tightly even on full-body meshes.
            if (_component != null && _component.m_TargetShapes != null && _component.m_TargetShapes.Length > 0)
            {
                var deltaBuffer = new Vector3[_sourceMesh.vertexCount];
                int sampled = 0;
                for (int i = 0; i < _component.m_TargetShapes.Length && sampled < 8; i++)
                {
                    TargetShape target = _component.m_TargetShapes[i];
                    if (target == null || string.IsNullOrEmpty(target.m_TargetShapeName)) continue;
                    if (target.m_TargetShapeType == ShapeType.Others) continue;

                    int idx = _sourceMesh.GetBlendShapeIndex(target.m_TargetShapeName);
                    if (idx < 0 || _sourceMesh.GetBlendShapeFrameCount(idx) <= 0) continue;

                    _sourceMesh.GetBlendShapeFrameVertices(idx, 0, deltaBuffer, null, null);
                    for (int v = 0; v < deltaBuffer.Length && v < _baseWorldVertices.Length; v++)
                    {
                        if (deltaBuffer[v].sqrMagnitude > DeformationEpsilonSqr)
                        {
                            _fullFaceVertices.Add(_baseWorldVertices[v]);
                        }
                    }
                    sampled++;
                }
            }

            // Priority 2: Humanoid Head bone region fallback.
            if (_fullFaceVertices.Count == 0 && animator != null && animator.isHuman)
            {
                Transform headBone = animator.GetBoneTransform(HumanBodyBones.Head);
                if (headBone != null)
                {
                    Vector3 headPos = headBone.position;
                    float maxDistSqr = 0.20f * 0.20f;
                    for (int v = 0; v < _baseWorldVertices.Length; v++)
                    {
                        Vector3 p = _baseWorldVertices[v];
                        if (p.y >= headPos.y - 0.04f && (p - headPos).sqrMagnitude <= maxDistSqr)
                        {
                            _fullFaceVertices.Add(p);
                        }
                    }

                    if (_fullFaceVertices.Count == 0)
                    {
                        Vector3 center = headPos + _faceUp * 0.06f;
                        _fullFaceVertices.Add(center - Vector3.one * 0.09f);
                        _fullFaceVertices.Add(center + Vector3.one * 0.09f);
                    }
                }
            }

            // Priority 3: Whole mesh fallback.
            if (_fullFaceVertices.Count == 0)
            {
                for (int v = 0; v < _baseWorldVertices.Length; v++)
                {
                    _fullFaceVertices.Add(_baseWorldVertices[v]);
                }
            }

            if (_fullFaceVertices.Count == 0)
            {
                Vector3 pos = _renderer.transform.position;
                _fullFaceVertices.Add(pos - Vector3.one * 0.1f);
                _fullFaceVertices.Add(pos + Vector3.one * 0.1f);
            }
        }

        private ThumbnailEntry CaptureBlendShape(string shapeName, bool captureHeatmapNow)
        {
            int shapeIndex = _sourceMesh.GetBlendShapeIndex(shapeName);
            if (shapeIndex < 0)
            {
                return null;
            }

            int frameCount = _sourceMesh.GetBlendShapeFrameCount(shapeIndex);
            float captureWeight = 100f;
            if (frameCount > 0)
            {
                float maxFrameWeight = _sourceMesh.GetBlendShapeFrameWeight(shapeIndex, frameCount - 1);
                if (!Mathf.Approximately(maxFrameWeight, 0f))
                {
                    captureWeight = maxFrameWeight;
                }
            }

            _bakerRenderer.SetBlendShapeWeight(shapeIndex, captureWeight);
            _shapeBakedMesh.Clear();
            _bakerRenderer.BakeMesh(_shapeBakedMesh, true);
            _bakerRenderer.SetBlendShapeWeight(shapeIndex, 0f);

            bool needVertexScan = _framingMode == ThumbnailFramingMode.ZoomToBounds || captureHeatmapNow;
            bool hasDeformation = true;
            int affectedCount = 0;
            float maxDisplacement = 0f;
            int[] affectedVertexIndices = null;
            List<Vector3> affectedPoints = null;

            if (needVertexScan)
            {
                ScanDeformedVertices(_shapeBakedMesh, out affectedVertexIndices, out affectedPoints, out maxDisplacement);
                affectedCount = affectedVertexIndices.Length;
                hasDeformation = affectedCount > 0;
            }

            Vector3 focusCenter;
            float camDistance;
            Vector3 camForward;
            Vector3 camUp;
            float camFov;

            if (_framingMode == ThumbnailFramingMode.ZoomToBounds && hasDeformation && affectedPoints != null)
            {
                ComputeCameraFramingForPoints(
                    affectedPoints,
                    1.06f,
                    0.015f,
                    out focusCenter,
                    out camDistance,
                    out camForward,
                    out camUp);
                camFov = DefaultFieldOfView;
            }
            else
            {
                focusCenter = _sharedFocusCenter;
                camDistance = _sharedCameraDistance;
                camForward = _sharedCameraForward;
                camUp = _sharedCameraUp;
                camFov = _sharedCameraFov;
            }

            Vector3 camPos = focusCenter + camForward * camDistance;
            Quaternion camRot = Quaternion.LookRotation(-camForward, camUp);

            var entry = new ThumbnailEntry
            {
                BlendShapeName = shapeName,
                ShapeIndex = shapeIndex,
                CaptureMaxWeight = captureWeight,
                HasDeformation = hasDeformation,
                AffectedVertexCount = affectedCount,
                MaxDisplacement = maxDisplacement,
                AffectedVertexIndices = affectedVertexIndices,
                AffectedTriangles = null,
                FocusCenter = focusCenter,
                BaseCameraDistance = camDistance,
                CameraFov = camFov,
                BaseForward = camForward,
                BaseUp = camUp
            };

            try
            {
                RenderSinglePassInto(
                    _shapeBakedMesh,
                    null,
                    camPos,
                    camRot,
                    camFov,
                    ThumbnailResolution,
                    _backgroundColor,
                    keepAsRenderTexture: false,
                    ref entry.ShapeTexture);

                if (captureHeatmapNow && hasDeformation)
                {
                    float referenceMax = Mathf.Max(maxDisplacement, HeatmapMinReferenceDisplacement);
                    Mesh heatmapMesh = BuildCompactHeatmapOverlayMesh(entry, _shapeBakedMesh, camPos, referenceMax);
                    RenderSinglePassInto(
                        _shapeBakedMesh,
                        heatmapMesh,
                        camPos,
                        camRot,
                        camFov,
                        ThumbnailResolution,
                        _backgroundColor,
                        keepAsRenderTexture: false,
                        ref entry.HeatmapTexture);
                }

                return entry;
            }
            catch
            {
                entry.Dispose();
                throw;
            }
        }

        private void ScanDeformedVertices(
            Mesh shapeBakedMesh,
            out int[] affectedIndices,
            out List<Vector3> affectedPoints,
            out float maxDisplacement)
        {
            Vector3[] localShapeVerts = shapeBakedMesh.vertices;
            int vertCount = Mathf.Min(localShapeVerts.Length, _baseWorldVertices.Length);

            var indices = new List<int>(256);
            affectedPoints = new List<Vector3>(512);
            float maxDispSqr = 0f;

            for (int v = 0; v < vertCount; v++)
            {
                Vector3 shapeWorld = _bakedToWorld.MultiplyPoint3x4(localShapeVerts[v]);
                Vector3 baseWorld = _baseWorldVertices[v];
                float dispSqr = (shapeWorld - baseWorld).sqrMagnitude;

                if (dispSqr > DeformationEpsilonSqr)
                {
                    indices.Add(v);
                    if (dispSqr > maxDispSqr)
                    {
                        maxDispSqr = dispSqr;
                    }
                    affectedPoints.Add(baseWorld);
                    affectedPoints.Add(shapeWorld);
                }
            }

            affectedIndices = indices.ToArray();
            maxDisplacement = Mathf.Sqrt(maxDispSqr);
        }

        private void CaptureHeatmapForEntry(ThumbnailEntry entry)
        {
            if (entry == null || entry.ShapeIndex < 0 || entry.ShapeIndex >= _sourceMesh.blendShapeCount)
            {
                return;
            }

            _bakerRenderer.SetBlendShapeWeight(entry.ShapeIndex, entry.CaptureMaxWeight);
            _shapeBakedMesh.Clear();
            _bakerRenderer.BakeMesh(_shapeBakedMesh, true);
            _bakerRenderer.SetBlendShapeWeight(entry.ShapeIndex, 0f);

            if (entry.AffectedVertexIndices == null)
            {
                ScanDeformedVertices(_shapeBakedMesh, out entry.AffectedVertexIndices, out _, out entry.MaxDisplacement);
                entry.AffectedVertexCount = entry.AffectedVertexIndices.Length;
                entry.HasDeformation = entry.AffectedVertexCount > 0;
            }

            if (!entry.HasDeformation)
            {
                return;
            }

            Vector3 camPos = entry.FocusCenter + entry.BaseForward * entry.BaseCameraDistance;
            Quaternion camRot = Quaternion.LookRotation(-entry.BaseForward, entry.BaseUp);
            float referenceMax = Mathf.Max(entry.MaxDisplacement, HeatmapMinReferenceDisplacement);
            Mesh heatmapMesh = BuildCompactHeatmapOverlayMesh(entry, _shapeBakedMesh, camPos, referenceMax);

            RenderSinglePassInto(
                _shapeBakedMesh,
                heatmapMesh,
                camPos,
                camRot,
                entry.CameraFov,
                ThumbnailResolution,
                _backgroundColor,
                keepAsRenderTexture: false,
                ref entry.HeatmapTexture);
        }

        private Mesh BuildCompactHeatmapOverlayMesh(
            ThumbnailEntry entry,
            Mesh shapeBakedMesh,
            Vector3 camPos,
            float referenceMaxDisplacement)
        {
            EnsureEntryAffectedTriangles(entry);
            EnsureHeatmapScratchData();

            if (entry == null ||
                entry.AffectedTriangles == null ||
                entry.AffectedTriangles.Length == 0 ||
                shapeBakedMesh == null ||
                _heatmapOverlayMesh == null ||
                _heatmapMaterial == null ||
                _baseWorldVertices == null ||
                _heatmapVertsScratch == null ||
                _heatmapColorsScratch == null)
            {
                return null;
            }

            Vector3[] srcVerts = shapeBakedMesh.vertices;
            int vertCount = srcVerts.Length;
            if (vertCount == 0 || vertCount != _baseWorldVertices.Length)
            {
                return null;
            }

            Array.Copy(srcVerts, _heatmapVertsScratch, vertCount);
            Array.Clear(_heatmapColorsScratch, 0, vertCount);

            Matrix4x4 worldToBaked = _bakedToWorld.inverse;
            float invRef = 1f / Mathf.Max(referenceMaxDisplacement, 1e-5f);
            int[] affected = entry.AffectedVertexIndices;

            for (int k = 0; k < affected.Length; k++)
            {
                int i = affected[k];
                Vector3 shapeWorld = _bakedToWorld.MultiplyPoint3x4(srcVerts[i]);
                float disp = Vector3.Distance(shapeWorld, _baseWorldVertices[i]);

                Vector3 toCam = (camPos - shapeWorld).normalized;
                _heatmapVertsScratch[i] = worldToBaked.MultiplyPoint3x4(shapeWorld + toCam * HeatmapSurfaceBias);

                if (disp > 1e-5f)
                {
                    float norm = Mathf.Clamp01(disp * invRef);
                    float intensity = Mathf.Pow(norm, 0.65f);
                    _heatmapColorsScratch[i] = EvaluateHeatmapColor(intensity);
                }
            }

            _heatmapOverlayMesh.Clear();
            _heatmapOverlayMesh.indexFormat = shapeBakedMesh.indexFormat;
            _heatmapOverlayMesh.vertices = _heatmapVertsScratch;
            _heatmapOverlayMesh.colors32 = _heatmapColorsScratch;
            _heatmapOverlayMesh.SetTriangles(entry.AffectedTriangles, 0, false);
            _heatmapOverlayMesh.RecalculateBounds();
            return _heatmapOverlayMesh;
        }

        private static Color32 EvaluateHeatmapColor(float t)
        {
            Color c;
            if (t < 0.35f)
            {
                float k = t / 0.35f;
                c = Color.Lerp(new Color(0.10f, 0.72f, 1.00f), new Color(0.20f, 0.95f, 0.65f), k);
            }
            else if (t < 0.70f)
            {
                float k = (t - 0.35f) / 0.35f;
                c = Color.Lerp(new Color(0.20f, 0.95f, 0.65f), new Color(1.00f, 0.88f, 0.12f), k);
            }
            else
            {
                float k = (t - 0.70f) / 0.30f;
                c = Color.Lerp(new Color(1.00f, 0.88f, 0.12f), new Color(1.00f, 0.22f, 0.18f), k);
            }

            float alpha = Mathf.Lerp(0.18f, 0.82f, t);
            return new Color32(
                (byte)Mathf.RoundToInt(c.r * 255f),
                (byte)Mathf.RoundToInt(c.g * 255f),
                (byte)Mathf.RoundToInt(c.b * 255f),
                (byte)Mathf.RoundToInt(alpha * 255f));
        }

        private void ComputeCameraFramingForPoints(
            List<Vector3> points,
            float paddingFactor,
            float minRadius,
            out Vector3 focusCenter,
            out float distance,
            out Vector3 camForward,
            out Vector3 camUp)
        {
            Vector3 right = Vector3.Cross(_faceUp, _faceForward).normalized;
            if (right.sqrMagnitude < 1e-6f) right = Vector3.right;
            Vector3 up = Vector3.Cross(_faceForward, right).normalized;

            float minR = float.MaxValue, maxR = float.MinValue;
            float minU = float.MaxValue, maxU = float.MinValue;
            float minF = float.MaxValue, maxF = float.MinValue;

            if (points != null && points.Count > 0)
            {
                for (int i = 0; i < points.Count; i++)
                {
                    Vector3 p = points[i];
                    float pr = Vector3.Dot(p, right);
                    float pu = Vector3.Dot(p, up);
                    float pf = Vector3.Dot(p, _faceForward);

                    if (pr < minR) minR = pr;
                    if (pr > maxR) maxR = pr;
                    if (pu < minU) minU = pu;
                    if (pu > maxU) maxU = pu;
                    if (pf < minF) minF = pf;
                    if (pf > maxF) maxF = pf;
                }
            }
            else
            {
                Vector3 fallback = _renderer != null ? _renderer.transform.position : Vector3.zero;
                minR = Vector3.Dot(fallback, right) - 0.1f;
                maxR = minR + 0.2f;
                minU = Vector3.Dot(fallback, up) - 0.1f;
                maxU = minU + 0.2f;
                minF = Vector3.Dot(fallback, _faceForward) - 0.1f;
                maxF = minF + 0.2f;
            }

            float halfW = (maxR - minR) * 0.5f;
            float halfH = (maxU - minU) * 0.5f;
            float radius = Mathf.Max(Mathf.Max(halfW, halfH) * paddingFactor, minRadius);

            float halfFovRad = DefaultFieldOfView * 0.5f * Mathf.Deg2Rad;
            distance = radius / Mathf.Tan(halfFovRad);

            float frontF = Mathf.Lerp((minF + maxF) * 0.5f, maxF, 0.85f);
            focusCenter =
                right * ((minR + maxR) * 0.5f) +
                up * ((minU + maxU) * 0.5f) +
                _faceForward * frontF;

            camForward = _faceForward;
            camUp = up;
        }

        private void ResolveSceneCamera(
            out Vector3 focusCenter,
            out float distance,
            out Vector3 camForward,
            out Vector3 camUp,
            out float camFov)
        {
            SceneView sceneView = SceneView.lastActiveSceneView;
            if (sceneView != null && sceneView.camera != null)
            {
                Camera sceneCam = sceneView.camera;
                focusCenter = sceneView.pivot;
                Vector3 offset = sceneCam.transform.position - focusCenter;
                distance = Mathf.Max(0.05f, offset.magnitude);
                camForward = offset.sqrMagnitude > 1e-6f ? offset.normalized : -sceneCam.transform.forward;
                camUp = sceneCam.transform.up;
                camFov = sceneCam.fieldOfView;
                return;
            }

            ComputeCameraFramingForPoints(
                _fullFaceVertices,
                1.06f,
                0.035f,
                out focusCenter,
                out distance,
                out camForward,
                out camUp);
            camFov = DefaultFieldOfView;
        }

        private void RenderSinglePassInto(
            Mesh mesh,
            Mesh heatmapOverlayMesh,
            Vector3 camPos,
            Quaternion camRot,
            float fov,
            int resolution,
            Color srgbBackgroundColor,
            bool keepAsRenderTexture,
            ref Texture targetTexture)
        {
            if (_previewUtility == null || mesh == null)
            {
                return;
            }

            // Camera.backgroundColor expects sRGB and converts to Linear internally when needed.
            Color clearColor = new Color(srgbBackgroundColor.r, srgbBackgroundColor.g, srgbBackgroundColor.b, 1f);

            if (_useGpuDirectCopy)
            {
                if (keepAsRenderTexture)
                {
                    RenderTexture outputRt = targetTexture as RenderTexture;
                    if (outputRt == null || !outputRt.IsCreated() || outputRt.width != resolution || outputRt.height != resolution)
                    {
                        DestroyTexture(ref targetTexture);
                        outputRt = CreateRenderTexture(resolution, depth: 24, antiAliasing: 4);
                        if (outputRt == null)
                        {
                            _useGpuDirectCopy = false;
                            RenderStaticPreviewFallbackInto(mesh, heatmapOverlayMesh, camPos, camRot, fov, resolution, srgbBackgroundColor, ref targetTexture);
                            return;
                        }
                        targetTexture = outputRt;
                    }

                    RenderMeshToRenderTexture(mesh, heatmapOverlayMesh, camPos, camRot, fov, clearColor, outputRt);
                    return;
                }

                if (EnsureScratchRenderTexture(resolution))
                {
                    RenderMeshToRenderTexture(mesh, heatmapOverlayMesh, camPos, camRot, fov, clearColor, _scratchRenderRt);

                    // Resolve 4x MSAA into non-MSAA RT before GPU-to-GPU CopyTexture, restoring RenderTexture.active.
                    RenderTexture prevActive = RenderTexture.active;
                    try
                    {
                        Graphics.Blit(_scratchRenderRt, _scratchResolveRt);
                    }
                    finally
                    {
                        RenderTexture.active = prevActive;
                    }

                    Texture2D cachedTex = targetTexture as Texture2D;
                    if (cachedTex == null || cachedTex.width != resolution || cachedTex.height != resolution)
                    {
                        DestroyTexture(ref targetTexture);
                        cachedTex = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true)
                        {
                            hideFlags = HideFlags.HideAndDontSave,
                            wrapMode = TextureWrapMode.Clamp,
                            filterMode = FilterMode.Bilinear
                        };
                        cachedTex.Apply(false, makeNoLongerReadable: true);
                        targetTexture = cachedTex;
                    }

                    Graphics.CopyTexture(_scratchResolveRt, cachedTex);
                    return;
                }

                _useGpuDirectCopy = false;
            }

            RenderStaticPreviewFallbackInto(mesh, heatmapOverlayMesh, camPos, camRot, fov, resolution, srgbBackgroundColor, ref targetTexture);
        }

        private void RenderMeshToRenderTexture(
            Mesh mesh,
            Mesh heatmapOverlayMesh,
            Vector3 camPos,
            Quaternion camRot,
            float fov,
            Color bgColor,
            RenderTexture destination)
        {
            Camera cam = _previewUtility.camera;
            cam.transform.SetPositionAndRotation(camPos, camRot);
            cam.fieldOfView = fov;
            cam.aspect = 1f;
            cam.nearClipPlane = 0.005f;
            cam.farClipPlane = 100f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = bgColor;
            cam.allowMSAA = destination.antiAliasing > 1;

            ConfigurePreviewLights(camRot);

            RenderTexture prevActive = RenderTexture.active;
            try
            {
                SetPreviewLightsEnabled(true);
                cam.targetTexture = destination;

                SubmitPreviewMeshes(mesh, heatmapOverlayMesh);
                cam.Render();
            }
            finally
            {
                cam.targetTexture = null;
                SetPreviewLightsEnabled(false);
                RenderTexture.active = prevActive;
            }
        }

        private void RenderStaticPreviewFallbackInto(
            Mesh mesh,
            Mesh heatmapOverlayMesh,
            Vector3 camPos,
            Quaternion camRot,
            float fov,
            int resolution,
            Color srgbBackgroundColor,
            ref Texture targetTexture)
        {
            Camera cam = _previewUtility.camera;
            cam.transform.SetPositionAndRotation(camPos, camRot);
            cam.fieldOfView = fov;
            cam.nearClipPlane = 0.005f;
            cam.farClipPlane = 100f;
            cam.backgroundColor = new Color(srgbBackgroundColor.r, srgbBackgroundColor.g, srgbBackgroundColor.b, 1f);

            ConfigurePreviewLights(camRot);

            Rect previewRect = new Rect(0, 0, resolution, resolution);
            _previewUtility.BeginStaticPreview(previewRect);
            bool succeeded = false;
            Texture2D result = null;
            try
            {
                SubmitPreviewMeshes(mesh, heatmapOverlayMesh);
                cam.Render();
                succeeded = true;
            }
            finally
            {
                result = _previewUtility.EndStaticPreview();
                if (!succeeded && result != null)
                {
                    Object.DestroyImmediate(result);
                    result = null;
                }
            }

            if (result != null)
            {
                result.hideFlags = HideFlags.HideAndDontSave;
                result.wrapMode = TextureWrapMode.Clamp;
                result.filterMode = FilterMode.Bilinear;
                DestroyTexture(ref targetTexture);
                targetTexture = result;
            }
        }

        private void ConfigurePreviewLights(Quaternion camRot)
        {
            if (_previewUtility.lights != null && _previewUtility.lights.Length > 0 && _previewUtility.lights[0] != null)
            {
                _previewUtility.lights[0].transform.rotation = camRot * Quaternion.Euler(15f, -15f, 0f);
                _previewUtility.lights[0].intensity = 1.15f;
                _previewUtility.lights[0].color = Color.white;
            }

            if (_previewUtility.lights != null && _previewUtility.lights.Length > 1 && _previewUtility.lights[1] != null)
            {
                _previewUtility.lights[1].transform.rotation = camRot * Quaternion.Euler(-15f, 30f, 0f);
                _previewUtility.lights[1].intensity = 0.55f;
                _previewUtility.lights[1].color = new Color(0.95f, 0.97f, 1f, 1f);
            }
        }

        private void SetPreviewLightsEnabled(bool enabled)
        {
            if (_previewUtility.lights == null) return;
            for (int i = 0; i < _previewUtility.lights.Length; i++)
            {
                if (_previewUtility.lights[i] != null)
                {
                    _previewUtility.lights[i].enabled = enabled;
                }
            }
        }

        private void SubmitPreviewMeshes(Mesh mesh, Mesh heatmapOverlayMesh)
        {
            Material[] materials = _renderer != null ? _renderer.sharedMaterials : null;
            int subMeshCount = mesh.subMeshCount;
            for (int sub = 0; sub < subMeshCount; sub++)
            {
                Material mat = (materials != null && sub < materials.Length) ? materials[sub] : null;
                if (mat == null) continue;
                _previewUtility.DrawMesh(mesh, _bakedToWorld, mat, sub);
            }

            if (heatmapOverlayMesh != null && _heatmapMaterial != null)
            {
                _previewUtility.DrawMesh(heatmapOverlayMesh, _bakedToWorld, _heatmapMaterial, 0);
            }
        }

        private static bool ColorsApproximatelyEqual(Color a, Color b)
        {
            return Mathf.Abs(a.r - b.r) < 0.002f &&
                   Mathf.Abs(a.g - b.g) < 0.002f &&
                   Mathf.Abs(a.b - b.b) < 0.002f &&
                   Mathf.Abs(a.a - b.a) < 0.002f;
        }
    }
}
