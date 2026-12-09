using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Следы колёс при заносе и торможении.
/// Условия: пробуксовка (isSpinning), блокировка (isLocked), высокий продольный slip
/// или большой боковой slip angle (занос без ручника).
/// Каждый сегмент хранит свой буфер точек для сглаживания.
/// Точка начала — skidMarkPosition из Vehicle (маркер под колесом, иначе contactPoint).
/// </summary>
[RequireComponent(typeof(Vehicle))]
[DisallowMultipleComponent]
public class VehicleEffects : MonoBehaviour
{
    [Header("Ссылки")]
    [SerializeField] private Vehicle vehicle;
    [SerializeField] private SkidMarkConfig skidConfig;

    [Header("Режим")]
    [Tooltip("Включить отрисовку следов.")]
    [SerializeField] private bool enableSkidMarks = true;

    [Header("Порог бокового скольжения")]
    [Tooltip("Минимальный угол скольжения (градусы) для появления следа при заносе. " +
             "Машина идёт боком — след рисуется даже без пробуксовки/блокировки.")]
    [Range(5f, 30f)][SerializeField] private float lateralSlipThreshold = 10f;

    private sealed class SkidSegment
    {
        public GameObject go;
        public LineRenderer lr;
        public SkidMarkConfig.SurfaceType type;
        public Color baseColor;
        public float width;
        public Vector3 normal;
        public Vector3 lastPoint;
        public int pointCount;
        public float closeTime = -1f;

        public List<Vector3> pointBuffer = new List<Vector3>(8);
    }

    private SkidSegment[] currentPerWheel;
    private readonly List<SkidSegment> live = new List<SkidSegment>(16);
    private readonly Stack<SkidSegment> pool = new Stack<SkidSegment>(16);
    private float normalSplitDot;
    private bool warnedMaterial;

    private const int SmoothBufferSize = 4;

    private void Awake()
    {
        if (vehicle == null) vehicle = GetComponent<Vehicle>();
    }

    private void Update()
    {
        if (!enableSkidMarks || vehicle == null) return;

        if (skidConfig == null || skidConfig.material == null)
        {
            if (!warnedMaterial)
            {
                Debug.LogWarning("[VehicleEffects] Не назначен SkidMarkConfig или материал — следы отключены.", this);
                warnedMaterial = true;
            }
            return;
        }

        int wheelCount = vehicle.WheelCount;
        if (wheelCount == 0) return;
        if (currentPerWheel == null || currentPerWheel.Length != wheelCount)
            currentPerWheel = new SkidSegment[wheelCount];

        normalSplitDot = Mathf.Cos(skidConfig.normalSplitAngle * Mathf.Deg2Rad);

        for (int i = 0; i < wheelCount; i++)
        {
            var data = vehicle.GetWheelEffectData(i);
            UpdateWheel(i, data);
            UpdateAudio(i, data);
        }

        UpdateFade();
    }

    private void UpdateWheel(int wheelIndex, Vehicle.WheelEffectData data)
    {
        var seg = currentPerWheel[wheelIndex];

        if (!ShouldDrawSkidMark(data))
        {
            if (seg != null) CloseSegment(wheelIndex);
            return;
        }

        var type = skidConfig.Classify(data.surfaceMu);
        Vector3 point = data.skidMarkPosition;

        bool needNew = seg == null
                       || seg.type != type
                       || seg.pointCount >= skidConfig.maxPointsPerSegment
                       || Vector3.Dot(data.contactNormal, seg.normal) < normalSplitDot;

        if (needNew)
        {
            if (seg != null) CloseSegment(wheelIndex);
            StartSegment(wheelIndex, type, point, data.contactNormal, data.surf);
        }
        else
        {
            AppendPointSmooth(seg, point);
        }
    }

    private bool ShouldDrawSkidMark(Vehicle.WheelEffectData data)
    {
        if (!data.grounded || data.speed < skidConfig.minSpeed) return false;

        // Покрытие само просит след (рыхлый песок, снег, грязь)
        if (data.surf.fx && data.surf.alwaysScrape) return true;

        // Пробуксовка или блокировка — всегда след
        if (data.isSpinning || data.isLocked) return true;

        // Высокий продольный slip (юз)
        if (Mathf.Abs(data.slipRatio) >= skidConfig.slipThreshold) return true;

        // Большой боковой slip angle (занос без ручника)
        if (data.alphaDeg >= lateralSlipThreshold) return true;

        return false;
    }

    private void StartSegment(int wheelIndex, SkidMarkConfig.SurfaceType type, Vector3 firstPoint,
                              Vector3 normal, SurfaceContact surf)
    {
        var seg = pool.Count > 0 ? pool.Pop() : CreateSegment();
        if (seg == null) return;

        Color color;
        float widthMul;
        if (surf.fx)
        {
            // Цвет и ширина из SurfaceConfig; Classify(mu) остаётся запасным путём.
            color = surf.skidColor;
            widthMul = Mathf.Max(0.01f, surf.skidWidth);
        }
        else
        {
            skidConfig.GetSurfaceVisual(type, out color, out widthMul);
        }
        float width = skidConfig.baseWidth * widthMul;

        seg.type = type;
        seg.baseColor = color;
        seg.width = width;
        seg.normal = normal;
        seg.pointCount = 0;
        seg.closeTime = -1f;
        seg.lastPoint = firstPoint;
        seg.pointBuffer.Clear();

        seg.go.transform.rotation = Quaternion.FromToRotation(Vector3.forward, normal);
        seg.go.SetActive(true);

        var lr = seg.lr;
        lr.sharedMaterial = skidConfig.material;
        lr.useWorldSpace = true;
        lr.positionCount = 0;
        lr.startWidth = width;
        lr.endWidth = width;
        lr.startColor = color;
        lr.endColor = color;

        currentPerWheel[wheelIndex] = seg;
        live.Add(seg);

        seg.pointBuffer.Add(firstPoint);
        AppendSmoothed(seg);
    }

    private void AppendPointSmooth(SkidSegment seg, Vector3 newPoint)
    {
        seg.pointBuffer.Add(newPoint);
        if (seg.pointBuffer.Count > SmoothBufferSize)
            seg.pointBuffer.RemoveAt(0);

        if (seg.pointBuffer.Count < SmoothBufferSize)
            return;

        Vector3 smoothed = Vector3.zero;
        for (int i = 0; i < seg.pointBuffer.Count; i++)
            smoothed += seg.pointBuffer[i];
        smoothed /= seg.pointBuffer.Count;

        if (Vector3.Distance(smoothed, seg.lastPoint) >= skidConfig.minPointDistance)
        {
            AppendSmoothed(seg);
        }
    }

    private void AppendSmoothed(SkidSegment seg)
    {
        Vector3 smoothed = Vector3.zero;
        for (int i = 0; i < seg.pointBuffer.Count; i++)
            smoothed += seg.pointBuffer[i];
        smoothed /= seg.pointBuffer.Count;

        seg.pointCount++;
        seg.lr.positionCount = seg.pointCount;
        seg.lr.SetPosition(seg.pointCount - 1, smoothed);
        seg.lastPoint = smoothed;

        seg.pointBuffer.Clear();
        seg.pointBuffer.Add(smoothed);
    }

    private void CloseSegment(int wheelIndex)
    {
        var seg = currentPerWheel[wheelIndex];
        if (seg == null) return;
        seg.closeTime = Time.time;
        currentPerWheel[wheelIndex] = null;
    }

    private void UpdateFade()
    {
        float now = Time.time;

        for (int i = live.Count - 1; i >= 0; i--)
        {
            var seg = live[i];
            if (seg.closeTime < 0f) continue;

            float age = now - seg.closeTime;
            if (age <= skidConfig.lifetime) continue;

            float alpha = 1f - (age - skidConfig.lifetime) / Mathf.Max(0.01f, skidConfig.fadeDuration);
            if (alpha <= 0f)
            {
                Recycle(seg);
                live.RemoveAt(i);
                continue;
            }

            Color c = seg.baseColor;
            c.a *= alpha;
            seg.lr.startColor = c;
            seg.lr.endColor = c;
        }
    }

    private SkidSegment CreateSegment()
    {
        var go = new GameObject("SkidMark");
        go.hideFlags = HideFlags.DontSave;
        go.transform.SetParent(transform, false);
        go.SetActive(false);

        var lr = go.AddComponent<LineRenderer>();
        lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        lr.receiveShadows = false;
        lr.generateLightingData = false;
        lr.alignment = LineAlignment.TransformZ;
        lr.numCornerVertices = 2;
        lr.numCapVertices = 0;
        lr.useWorldSpace = true;
        lr.positionCount = 0;

        return new SkidSegment { go = go, lr = lr };
    }

    private void Recycle(SkidSegment seg)
    {
        seg.lr.positionCount = 0;
        seg.pointBuffer.Clear();
        seg.go.SetActive(false);
        pool.Push(seg);
    }

    // ─────────────────────────── Звук шин ───────────────────────────

    private AudioSource[] rollSources, skidSources;
    private AudioClip[] rollClips, skidClips;

    /// <summary>
    /// Звук качения и скрипа. Играет только если в SurfaceConfig назначены клипы
    /// и включён useEffects. Без клипов — тишина, как раньше.
    /// </summary>
    private void UpdateAudio(int i, Vehicle.WheelEffectData data)
    {
        int n = vehicle.WheelCount;
        if (rollSources == null || rollSources.Length != n)
        {
            rollSources = new AudioSource[n];
            skidSources = new AudioSource[n];
            rollClips = new AudioClip[n];
            skidClips = new AudioClip[n];
        }

        var fx = data.surf;
        AudioClip roll = fx.fx ? fx.rollClip : null;
        AudioClip skid = fx.fx ? fx.skidClip : null;

        float rollVol = data.grounded ? Mathf.Clamp01(data.speed / 10f) * 0.7f : 0f;
        float rollPitch = 0.7f + Mathf.Clamp01(data.speed / 30f) * 0.7f;
        UpdateLoop(rollSources, rollClips, i, roll, rollVol, rollPitch);

        float skidVol = data.grounded && ShouldDrawSkidMark(data)
            ? Mathf.Clamp01(Mathf.Abs(data.slipRatio) * 2f + data.alphaDeg / 30f) * 0.8f
            : 0f;
        UpdateLoop(skidSources, skidClips, i, skid, skidVol, 1f);
    }

    private void UpdateLoop(AudioSource[] sources, AudioClip[] clips, int i,
                            AudioClip clip, float volume, float pitch)
    {
        var src = sources[i];
        if (clip == null || volume <= 0.001f)
        {
            if (src != null && src.isPlaying) src.Stop();
            clips[i] = null;
            return;
        }
        if (src == null)
        {
            var go = new GameObject($"WheelAudio{i}");
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(transform, false);
            src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = true;
            src.spatialBlend = 1f;
            src.rolloffMode = AudioRolloffMode.Linear;
            src.minDistance = 3f;
            src.maxDistance = 40f;
            sources[i] = src;
        }
        if (clips[i] != clip) { src.clip = clip; clips[i] = clip; }
        src.volume = volume;
        src.pitch = pitch;
        if (!src.isPlaying) src.Play();
    }

    private void DestroyAudio()
    {
        if (rollSources != null)
            foreach (var s in rollSources) if (s) Destroy(s.gameObject);
        if (skidSources != null)
            foreach (var s in skidSources) if (s) Destroy(s.gameObject);
        rollSources = skidSources = null;
        rollClips = skidClips = null;
    }

    private void OnDisable()
    {
        DestroyAudio();
        if (currentPerWheel != null)
            for (int i = 0; i < currentPerWheel.Length; i++) currentPerWheel[i] = null;
        for (int i = live.Count - 1; i >= 0; i--) Recycle(live[i]);
        live.Clear();
    }

    private void OnDestroy()
    {
        DestroyAudio();
        foreach (var seg in live)
            if (seg.go != null) Destroy(seg.go);
        live.Clear();
        while (pool.Count > 0)
        {
            var seg = pool.Pop();
            if (seg.go != null) Destroy(seg.go);
        }
    }

    private void OnValidate()
    {
        if (vehicle == null) vehicle = GetComponent<Vehicle>();
        lateralSlipThreshold = Mathf.Clamp(lateralSlipThreshold, 5f, 30f);
    }
}