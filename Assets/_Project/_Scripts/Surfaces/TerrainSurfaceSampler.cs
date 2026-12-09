using UnityEngine;

/// <summary>
/// Запекает веса слоёв террейна в byte[], билинейный сэмпл параметров покрытия
/// без аллокаций. Кривые берутся из доминирующего слоя, скаляры блендятся —
/// плавные переходы между участками. Возвращает SurfaceContact (а не SurfaceSample).
/// </summary>
[RequireComponent(typeof(Terrain))]
[DisallowMultipleComponent]
public class TerrainSurfaceSampler : MonoBehaviour
{
    private const int P = 20; // число блендируемых скаляров в SurfaceContact

    [SerializeField] private TerrainSurfaceMap map;
    [SerializeField] private bool bakeOnAwake = true;
    [Tooltip("Прореживание запекания. 2 = в 4 раза меньше памяти.")]
    [Range(1, 4)][SerializeField] private int stride = 1;

    private Terrain terrain;
    private int aw, ah, layerCount;
    private byte[] weights;
    private float[] layerParams;          // layerCount * P
    private SurfaceRuntime[] rts;
    private Color[] colors;

    // Данные эффектов слоя: цвет/ширина следа, alwaysScrape, звуки.
    private struct FxData
    {
        public bool use;
        public Color color;
        public float width;
        public bool always;
        public AudioClip roll, skid;
    }

    private FxData[] fxData;
    private readonly float[] acc = new float[P];
    private Vector3 origin, size;
    private bool ready;

    public bool Ready => ready;
    public long MemoryBytes => weights != null ? weights.LongLength : 0L;

    private void Awake()
    {
        terrain = GetComponent<Terrain>();
        if (bakeOnAwake) Bake();
    }

    private static void Fill(float[] dst, int o, SurfaceConfig c)
    {
        if (c != null)
        {
            dst[o + 0] = c.peakMu; dst[o + 1] = c.rollingResistance;
            dst[o + 2] = c.viscousDrag; dst[o + 3] = c.viscousLimit;
            dst[o + 4] = c.longitudinalGripMultiplier; dst[o + 5] = c.lateralGripMultiplier;
            dst[o + 6] = c.maxSinkage; dst[o + 7] = c.sinkageResistance;
            dst[o + 8] = c.sinkSpeedFade; dst[o + 9] = c.restSinkFactor;
            dst[o + 10] = c.slipDigFactor; dst[o + 11] = c.sinkResponse;
            dst[o + 12] = c.softness; dst[o + 13] = c.spinViscousDrag;
            dst[o + 14] = c.noiseScale; dst[o + 15] = c.noiseAmplitude;
            dst[o + 16] = c.noiseSpeed; dst[o + 17] = c.mudPackFactor;
            dst[o + 18] = c.mudPackRecovery; dst[o + 19] = c.mudPackBuild;
        }
        else
        {
            // безопасные дефолты, если у слоя нет конфига и fallback пустой
            dst[o + 0] = 0.9f; dst[o + 1] = 0.015f;
            dst[o + 2] = 0f; dst[o + 3] = 0.35f;
            dst[o + 4] = 1f; dst[o + 5] = 1f;
            dst[o + 8] = 5f; dst[o + 9] = 1f; dst[o + 11] = 2f;
            dst[o + 14] = 0.6f; dst[o + 16] = 0.3f;
            dst[o + 18] = 8f; dst[o + 19] = 2f;
        }
    }

    public void Bake()
    {
        ready = false;
        weights = null;

        if (terrain == null) terrain = GetComponent<Terrain>();
        var td = terrain != null ? terrain.terrainData : null;
        if (td == null || map == null) return;

        int fullW = td.alphamapWidth, fullH = td.alphamapHeight;
        layerCount = td.alphamapLayers;
        if (layerCount <= 0 || fullW < 2 || fullH < 2) return;

        origin = terrain.transform.position;
        size = td.size;
        if (size.x <= 0.01f || size.z <= 0.01f) return;

        stride = Mathf.Clamp(stride, 1, 4);
        aw = Mathf.Max(2, fullW / stride);
        ah = Mathf.Max(2, fullH / stride);

        layerParams = new float[layerCount * P];
        rts = new SurfaceRuntime[layerCount];
        colors = new Color[layerCount];
        fxData = new FxData[layerCount];

        var terrainLayers = td.terrainLayers;
        for (int l = 0; l < layerCount; l++)
        {
            SurfaceConfig cfg = map.fallback;
            var tl = l < terrainLayers.Length ? terrainLayers[l] : null;
            if (tl != null && map.entries != null)
                for (int e = 0; e < map.entries.Length; e++)
                {
                    var en = map.entries[e];
                    if (en != null && en.layer == tl && en.surface != null) { cfg = en.surface; break; }
                }
            Fill(layerParams, l * P, cfg);
            rts[l] = cfg != null ? cfg.Runtime : null;
            colors[l] = cfg != null ? cfg.debugColor : Color.gray;
            fxData[l] = cfg != null
                ? new FxData
                {
                    use = cfg.useEffects,
                    color = cfg.skidColor,
                    width = cfg.skidWidthMultiplier,
                    always = cfg.alwaysScrape,
                    roll = cfg.rollClip,
                    skid = cfg.skidClip
                }
                : default;
        }

        weights = new byte[aw * ah * layerCount];
        for (int y = 0; y < ah; y++)
        {
            int sy = Mathf.RoundToInt(y * (fullH - 1f) / (ah - 1f));
            var row = td.GetAlphamaps(0, sy, fullW, 1);
            for (int x = 0; x < aw; x++)
            {
                int sx = Mathf.RoundToInt(x * (fullW - 1f) / (aw - 1f));
                int dst = (y * aw + x) * layerCount;
                for (int l = 0; l < layerCount; l++)
                    weights[dst + l] = (byte)Mathf.RoundToInt(Mathf.Clamp01(row[0, sx, l]) * 255f);
            }
        }
        ready = true;
    }

    public bool Sample(Vector3 world, ref SurfaceContact s)
    {
        if (!ready) return false;

        float u = Mathf.Clamp01((world.x - origin.x) / size.x) * (aw - 1);
        float v = Mathf.Clamp01((world.z - origin.z) / size.z) * (ah - 1);
        int x0 = (int)u, y0 = (int)v;
        int x1 = Mathf.Min(x0 + 1, aw - 1), y1 = Mathf.Min(y0 + 1, ah - 1);
        float fx = u - x0, fy = v - y0;

        for (int i = 0; i < P; i++) acc[i] = 0f;
        Accum(x0, y0, (1f - fx) * (1f - fy));
        Accum(x1, y0, fx * (1f - fy));
        Accum(x0, y1, (1f - fx) * fy);
        Accum(x1, y1, fx * fy);

        s.mu = Mathf.Max(0.05f, acc[0]); s.crr = Mathf.Max(0f, acc[1]);
        s.visc = Mathf.Max(0f, acc[2]); s.viscLimit = Mathf.Clamp(acc[3], 0.05f, 1f);
        s.lonMult = Mathf.Max(0.05f, acc[4]); s.latMult = Mathf.Max(0.05f, acc[5]);
        s.maxSink = Mathf.Max(0f, acc[6]); s.sinkRes = Mathf.Max(0f, acc[7]);
        s.sinkFade = Mathf.Max(0.5f, acc[8]); s.restSink = Mathf.Max(1f, acc[9]);
        s.slipDig = Mathf.Max(0f, acc[10]); s.sinkResp = Mathf.Max(0.1f, acc[11]);
        s.softness = Mathf.Clamp01(acc[12]); s.spinVisc = Mathf.Max(0f, acc[13]);
        s.nScale = Mathf.Max(0.05f, acc[14]); s.nAmp = Mathf.Clamp01(acc[15]);
        s.nSpeed = Mathf.Max(0f, acc[16]); s.packF = Mathf.Clamp01(acc[17]);
        s.packRec = Mathf.Max(0.2f, acc[18]); s.packBuild = Mathf.Max(0.2f, acc[19]);

        // Цвет и кривые — от доминирующего слоя ближайшего пикселя
        int near = (Mathf.RoundToInt(v) * aw + Mathf.RoundToInt(u)) * layerCount;
        int best = 0; byte bestW = 0;
        for (int l = 0; l < layerCount; l++)
            if (weights[near + l] > bestW) { bestW = weights[near + l]; best = l; }
        if (rts[best] != null) s.rt = rts[best];
        s.color = colors[best];
        s.fx = fxData[best].use;
        s.skidColor = fxData[best].color;
        s.skidWidth = fxData[best].width;
        s.alwaysScrape = fxData[best].always;
        s.rollClip = fxData[best].roll;
        s.skidClip = fxData[best].skid;
        return true;
    }

    private void Accum(int x, int y, float w)
    {
        if (w <= 0f) return;
        int idx = (y * aw + x) * layerCount;
        float sum = 0f;
        for (int l = 0; l < layerCount; l++) sum += weights[idx + l];
        if (sum <= 0f) return;
        float inv = w / sum;
        for (int l = 0; l < layerCount; l++)
        {
            float lw = weights[idx + l];
            if (lw <= 0f) continue;
            float k = lw * inv;
            int o = l * P;
            for (int p = 0; p < P; p++) acc[p] += layerParams[o + p] * k;
        }
    }

#if UNITY_EDITOR
    [ContextMenu("Bake Now")]
    private void BakeContext() => Bake();
#endif
}