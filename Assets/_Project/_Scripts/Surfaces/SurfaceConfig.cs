using UnityEngine;

/// <summary>
/// Поверхность как набор параметров шинной модели и динамики контакта.
/// Одна физика — разные числа. Кривые нормализованы: X = slip/slipPeak (1 = пик), Y = доля сцепления.
/// </summary>
[CreateAssetMenu(fileName = "SurfaceConfig", menuName = "Offroad/Surface Config")]
public class SurfaceConfig : ScriptableObject
{
    [Header("Идентификация")]
    public string label = "Surface";
    public Color debugColor = Color.gray;

    [Header("Сцепление")]
    [Tooltip("Пиковый μ поверхности.")]
    [Range(0.05f, 1.5f)] public float peakMu = 0.9f;
    [Tooltip("Slip ratio в пике продольной кривой (асфальт ~0.10–0.15, рыхлые ~0.2–0.3).")]
    [Range(0.02f, 0.5f)] public float slipPeakLong = 0.12f;
    [Tooltip("Угол скольжения (град) в пике поперечной кривой.")]
    [Range(2f, 20f)] public float slipPeakLatDeg = 7f;
    [Tooltip("X = slip/slipPeakLong (1 — пик), Y = доля сцепления 0..1. Узкий пик+резкий спад = скользко; широкий пик+мягкий спад = асфальт.")]
    public AnimationCurve longitudinal = DefaultLon();
    [Tooltip("X = angle/slipPeakLatDeg (1 — пик), Y = доля сцепления 0..1.")]
    public AnimationCurve lateral = DefaultLat();
    [Range(0.2f, 1.5f)] public float longitudinalGripMultiplier = 1f;
    [Range(0.2f, 1.5f)] public float lateralGripMultiplier = 1f;

    [Header("Сопротивление качению")]
    [Tooltip("Базовый Crr. Погружение добавляет сверху.")]
    [Range(0f, 0.3f)] public float rollingResistance = 0.015f;

    [Header("Погружение (sinkage)")]
    [Tooltip("Максимальная глубина погружения колеса, м. Асфальт/камни = 0.")]
    [Range(0f, 0.5f)] public float maxSinkage = 0f;
    [Tooltip("Прирост Crr на метр погружения.")]
    [Range(0f, 5f)] public float sinkageResistance = 0f;
    [Tooltip("Скорость (м/с), при которой погружение падает вдвое: с ходу песок проходится легче.")]
    [Range(0.5f, 20f)] public float sinkSpeedFade = 5f;
    [Tooltip("Множитель погружения на стоянке (песок наказывает остановку).")]
    [Range(1f, 3f)] public float restSinkFactor = 1f;
    [Tooltip("Насколько пробуксовка «копает» (прирост погружения от slip).")]
    [Range(0f, 3f)] public float slipDigFactor = 0f;
    [Tooltip("Скорость подхода погружения к цели, Гц.")]
    [Range(0.1f, 10f)] public float sinkResponse = 2f;

    [Header("Мягкость поверхности")]
    [Tooltip("Доля снижения эффективной жёсткости пружины (мягкий грунт амортизирует сам). Демпферы усиливаются.")]
    [Range(0f, 0.6f)] public float softness = 0f;

    [Header("Вязкость (грязь, болото)")]
    [Tooltip("F = −k·Fz·v — линейное вязкое торможение.")]
    [Range(0f, 0.2f)] public float viscousDrag = 0f;
    [Tooltip("Потолок вязкой силы как доля нагрузки.")]
    [Range(0.05f, 1f)] public float viscousLimit = 0.35f;
    [Tooltip("Момент сопротивления вращению колеса: Н·м на (рад/с · м погружения). Болото: колёса «загребают».")]
    [Range(0f, 100f)] public float spinViscousDrag = 0f;

    [Header("Микрошероховатость μ (Perlin)")]
    [Range(0.05f, 5f)] public float noiseScale = 0.6f;
    [Range(0f, 0.4f)] public float noiseAmplitude = 0.05f;
    [Range(0f, 2f)] public float noiseSpeed = 0.3f;

    [Header("Налипание грязи на колесо")]
    [Tooltip("Максимальная доля потери сцепления от налипшей грязи (на каждое колесо отдельно).")]
    [Range(0f, 0.6f)] public float mudPackFactor = 0f;
    [Tooltip("Время очистки колеса, с.")]
    [Range(0.2f, 30f)] public float mudPackRecovery = 8f;
    [Tooltip("Время налипания при пробуксовке, с.")]
    [Range(0.2f, 10f)] public float mudPackBuild = 2f;

    [Header("Эффекты (следы и звук)")]
    [Tooltip("Брать цвет, ширину следа и звуки из этого конфига. " +
             "Выкл = старый путь: тип следа по μ из SkidMarkConfig (по умолчанию).")]
    public bool useEffects = false;
    [Tooltip("Цвет следа на этой поверхности.")]
    public Color skidColor = new Color(0.08f, 0.08f, 0.08f, 0.8f);
    [Tooltip("Множитель ширины следа относительно SkidMarkConfig.baseWidth.")]
    [Range(0.5f, 2f)] public float skidWidthMultiplier = 1f;
    [Tooltip("Рисовать след даже без скольжения: рыхлый песок, снег, грязь.")]
    public bool alwaysScrape = false;
    [Tooltip("Звук качения шины по этой поверхности. Пусто — тишина.")]
    public AudioClip rollClip;
    [Tooltip("Звук скрипа/пробуксовки. Пусто — тишина.")]
    public AudioClip skidClip;

    private SurfaceRuntime runtime;
    public SurfaceRuntime Runtime => runtime ?? (runtime = new SurfaceRuntime(this));
    private void OnEnable() => runtime = null;
    private void OnValidate() => runtime = null;

    public static AnimationCurve DefaultLon() => new AnimationCurve(
        new Keyframe(0f, 0f), new Keyframe(1f, 1f), new Keyframe(2f, 0.9f),
        new Keyframe(4f, 0.82f), new Keyframe(8f, 0.75f));
    public static AnimationCurve DefaultLat() => new AnimationCurve(
        new Keyframe(0f, 0f), new Keyframe(1f, 1f), new Keyframe(2f, 0.88f),
        new Keyframe(4f, 0.78f), new Keyframe(8f, 0.7f));
}

/// <summary>Запечённые кривые поверхности (LUT без аллокаций в FixedUpdate).</summary>
public sealed class SurfaceRuntime
{
    public readonly float peakLon, peakLat;
    private readonly CurveLut lon, lat;
    private readonly TireRuntime legacy;

    public SurfaceRuntime(SurfaceConfig c)
    {
        peakLon = Mathf.Max(0.02f, c.slipPeakLong);
        peakLat = Mathf.Max(2f, c.slipPeakLatDeg);
        lon = new CurveLut(c.longitudinal, 0f, 8f, 256);
        lat = new CurveLut(c.lateral, 0f, 8f, 256);
    }

    private SurfaceRuntime(TireRuntime t) { legacy = t; peakLon = t.peakKappa; peakLat = t.peakAlphaDeg; }
    public static SurfaceRuntime Legacy(TireRuntime t) => new SurfaceRuntime(t);

    /// <summary>x = slip/peak. Возврат: доля сцепления 0..1.</summary>
    public float Lon(float x) => legacy != null
        ? legacy.Longitudinal(x * peakLon) / Mathf.Max(0.01f, legacy.peakLonValue)
        : Mathf.Clamp01(lon.Evaluate(x));
    public float Lat(float x) => legacy != null
        ? legacy.Lateral(x * peakLat) / Mathf.Max(0.01f, legacy.peakLatValue)
        : Mathf.Clamp01(lat.Evaluate(x));
    public float InvLon(float grip) => legacy != null
        ? legacy.SlipAtGrip(grip * legacy.peakLonValue) / Mathf.Max(0.01f, peakLon)
        : lon.InverseRising(grip);
}

/// <summary>Разрешённый контакт покрытия в точке (бленд слоёв террейна + конфиг).</summary>
public struct SurfaceContact
{
    public SurfaceRuntime rt;
    public float mu, crr, visc, viscLimit, lonMult, latMult;
    public float maxSink, sinkRes, sinkFade, restSink, slipDig, sinkResp, softness, spinVisc;
    public float nScale, nAmp, nSpeed, packF, packRec, packBuild;
    public Color color;

    // Данные эффектов. fx = false — брать тип следа по μ, как раньше.
    public bool fx;
    public Color skidColor;
    public float skidWidth;
    public bool alwaysScrape;
    public AudioClip rollClip, skidClip;

    public float PeakLon => rt != null ? rt.peakLon : 0.12f;
    public float PeakLat => rt != null ? rt.peakLat : 7f;

    public static SurfaceContact From(SurfaceConfig c) => new SurfaceContact
    {
        rt = c.Runtime,
        mu = c.peakMu,
        crr = c.rollingResistance,
        visc = c.viscousDrag,
        viscLimit = c.viscousLimit,
        lonMult = c.longitudinalGripMultiplier,
        latMult = c.lateralGripMultiplier,
        maxSink = c.maxSinkage,
        sinkRes = c.sinkageResistance,
        sinkFade = c.sinkSpeedFade,
        restSink = c.restSinkFactor,
        slipDig = c.slipDigFactor,
        sinkResp = c.sinkResponse,
        softness = c.softness,
        spinVisc = c.spinViscousDrag,
        nScale = c.noiseScale,
        nAmp = c.noiseAmplitude,
        nSpeed = c.noiseSpeed,
        packF = c.mudPackFactor,
        packRec = c.mudPackRecovery,
        packBuild = c.mudPackBuild,
        color = c.debugColor,
        fx = c.useEffects,
        skidColor = c.skidColor,
        skidWidth = c.skidWidthMultiplier,
        alwaysScrape = c.alwaysScrape,
        rollClip = c.rollClip,
        skidClip = c.skidClip
    };

    public static SurfaceContact Legacy(SurfaceRuntime rt, float mu, float crr) => new SurfaceContact
    {
        rt = rt,
        mu = mu,
        crr = crr,
        visc = 0f,
        viscLimit = 0.35f,
        lonMult = 1f,
        latMult = 1f,
        maxSink = 0f,
        sinkRes = 0f,
        sinkFade = 5f,
        restSink = 1f,
        slipDig = 0f,
        sinkResp = 2f,
        softness = 0f,
        spinVisc = 0f,
        nScale = 0.6f,
        nAmp = 0f,
        nSpeed = 0.3f,
        packF = 0f,
        packRec = 8f,
        packBuild = 2f,
        color = Color.gray,
        fx = false,
        skidColor = Color.black,
        skidWidth = 1f,
        alwaysScrape = false,
        rollClip = null,
        skidClip = null
    };

    public static void Blend(ref SurfaceContact a, in SurfaceContact b, float t)
    {
        a.mu = Mathf.Lerp(a.mu, b.mu, t);
        a.crr = Mathf.Lerp(a.crr, b.crr, t);
        a.visc = Mathf.Lerp(a.visc, b.visc, t);
        a.viscLimit = Mathf.Lerp(a.viscLimit, b.viscLimit, t);
        a.lonMult = Mathf.Lerp(a.lonMult, b.lonMult, t);
        a.latMult = Mathf.Lerp(a.latMult, b.latMult, t);
        a.maxSink = Mathf.Lerp(a.maxSink, b.maxSink, t);
        a.sinkRes = Mathf.Lerp(a.sinkRes, b.sinkRes, t);
        a.sinkFade = Mathf.Lerp(a.sinkFade, b.sinkFade, t);
        a.restSink = Mathf.Lerp(a.restSink, b.restSink, t);
        a.slipDig = Mathf.Lerp(a.slipDig, b.slipDig, t);
        a.sinkResp = Mathf.Lerp(a.sinkResp, b.sinkResp, t);
        a.softness = Mathf.Lerp(a.softness, b.softness, t);
        a.spinVisc = Mathf.Lerp(a.spinVisc, b.spinVisc, t);
        a.nScale = Mathf.Lerp(a.nScale, b.nScale, t);
        a.nAmp = Mathf.Lerp(a.nAmp, b.nAmp, t);
        a.nSpeed = Mathf.Lerp(a.nSpeed, b.nSpeed, t);
        a.packF = Mathf.Lerp(a.packF, b.packF, t);
        a.packRec = Mathf.Lerp(a.packRec, b.packRec, t);
        a.packBuild = Mathf.Lerp(a.packBuild, b.packBuild, t);
        if (t > 0.5f)
        {
            a.rt = b.rt; a.color = b.color;
            a.fx = b.fx; a.skidColor = b.skidColor; a.skidWidth = b.skidWidth;
            a.alwaysScrape = b.alwaysScrape; a.rollClip = b.rollClip; a.skidClip = b.skidClip;
        }
    }
}