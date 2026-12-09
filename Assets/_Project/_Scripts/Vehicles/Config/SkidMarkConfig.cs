using UnityEngine;

/// <summary>
/// Конфигурация следов колёс. Следы появляются только при заносе (пробуксовка/блокировка)
/// или высоком slip ratio. Тип поверхности определяется по surfaceMu.
/// </summary>
[CreateAssetMenu(fileName = "SkidMarkConfig", menuName = "Offroad/Skid Mark Config")]
public class SkidMarkConfig : ScriptableObject
{
    public enum SurfaceType { Asphalt, Dirt, Sand, Mud, Snow }

    [Header("Материал")]
    [Tooltip("Материал с шейдером Offroad/SkidMark (URP). Один на все следы.")]
    public Material material;

    [Header("Условия появления")]
    [Tooltip("Минимальная скорость точки контакта, м/с: на месте след не рисуется.")]
    public float minSpeed = 2f;  // Увеличено с 0.5

    [Tooltip("Порог slip ratio (0-1) для появления следа. 0.4 = заметное скольжение.")]
    [Range(0.1f, 0.9f)]
    public float slipThreshold = 0.4f;

    [Tooltip("Минимальная дистанция между точками следа, м. Увеличено для сглаживания.")]
    public float minPointDistance = 0.2f;  // Увеличено с 0.08

    [Tooltip("Точек в одном сегменте до перехода на новый.")]
    public int maxPointsPerSegment = 96;

    [Tooltip("Разрывать сегмент, если нормаль грунта отклонилась сильнее этого угла, градусы.")]
    [Range(1f, 90f)] public float normalSplitAngle = 25f;

    [Header("Жизненный цикл")]
    [Tooltip("Сколько секунд завершённый след остаётся полностью видимым.")]
    public float lifetime = 10f;
    [Tooltip("Время плавного исчезновения после lifetime, с.")]
    public float fadeDuration = 2f;

    [Header("Классификация поверхностей по mu")]
    [Tooltip("mu >= этого значения — асфальт.")]
    public float asphaltMinMu = 0.8f;
    [Tooltip("mu >= этого значения — грунт.")]
    public float dirtMinMu = 0.6f;
    [Tooltip("mu >= этого значения — песок.")]
    public float sandMinMu = 0.4f;
    [Tooltip("mu >= этого значения — грязь/болото; ниже — снег/лёд.")]
    public float mudMinMu = 0.2f;

    [Header("Асфальт: чёрная резина")]
    public Color asphaltColor = new Color(0.08f, 0.08f, 0.08f, 0.8f);
    [Range(0.5f, 2f)] public float asphaltWidth = 1f;

    [Header("Грунт: продавленная колея")]
    public Color dirtColor = new Color(0.35f, 0.26f, 0.17f, 0.7f);
    [Range(0.5f, 2f)] public float dirtWidth = 1.2f;

    [Header("Песок: широкая светлая борозда")]
    public Color sandColor = new Color(0.76f, 0.7f, 0.5f, 0.6f);
    [Range(0.5f, 2f)] public float sandWidth = 1.5f;

    [Header("Грязь/болото: тёмная вязкая колея")]
    public Color mudColor = new Color(0.22f, 0.14f, 0.09f, 0.75f);
    [Range(0.5f, 2f)] public float mudWidth = 1.3f;

    [Header("Снег/лёд: белёсый след")]
    public Color snowColor = new Color(0.9f, 0.92f, 0.95f, 0.5f);
    [Range(0.5f, 2f)] public float snowWidth = 1.1f;

    [Header("Геометрия")]
    [Tooltip("Базовая ширина следа, м (множитель поверхности применяется сверху).")]
    public float baseWidth = 0.16f;
    [Tooltip("Подъём ленты над поверхностью против z-fighting, м.")]
    public float groundOffset = 0.015f;

    public SurfaceType Classify(float mu)
    {
        if (mu >= asphaltMinMu) return SurfaceType.Asphalt;
        if (mu >= dirtMinMu) return SurfaceType.Dirt;
        if (mu >= sandMinMu) return SurfaceType.Sand;
        if (mu >= mudMinMu) return SurfaceType.Mud;
        return SurfaceType.Snow;
    }

    public void GetSurfaceVisual(SurfaceType type, out Color color, out float widthMultiplier)
    {
        switch (type)
        {
            case SurfaceType.Asphalt: color = asphaltColor; widthMultiplier = asphaltWidth; break;
            case SurfaceType.Dirt: color = dirtColor; widthMultiplier = dirtWidth; break;
            case SurfaceType.Sand: color = sandColor; widthMultiplier = sandWidth; break;
            case SurfaceType.Mud: color = mudColor; widthMultiplier = mudWidth; break;
            default: color = snowColor; widthMultiplier = snowWidth; break;
        }
    }

    private void OnValidate()
    {
        minSpeed = Mathf.Max(0f, minSpeed);
        slipThreshold = Mathf.Clamp(slipThreshold, 0.1f, 0.9f);
        minPointDistance = Mathf.Max(0.1f, minPointDistance);
        maxPointsPerSegment = Mathf.Max(2, maxPointsPerSegment);
        normalSplitAngle = Mathf.Clamp(normalSplitAngle, 1f, 90f);
        lifetime = Mathf.Max(0.1f, lifetime);
        fadeDuration = Mathf.Max(0.1f, fadeDuration);
        baseWidth = Mathf.Max(0.02f, baseWidth);
        groundOffset = Mathf.Max(0.001f, groundOffset);

        asphaltMinMu = Mathf.Max(asphaltMinMu, dirtMinMu);
        dirtMinMu = Mathf.Max(dirtMinMu, sandMinMu);
        sandMinMu = Mathf.Max(sandMinMu, mudMinMu);
        mudMinMu = Mathf.Max(mudMinMu, 0.05f);
    }
}