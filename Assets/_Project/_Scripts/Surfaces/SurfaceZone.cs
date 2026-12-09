using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Локальный участок покрытия (брод, лужа). Геометрия бокса, не физический триггер.
/// Приоритетная поверхность читается в точке контакта, как и остальные — не глобальный флаг.
/// </summary>
[RequireComponent(typeof(BoxCollider))]
[DisallowMultipleComponent]
public class SurfaceZone : MonoBehaviour
{
    public SurfaceConfig surface;
    [Tooltip("Выше приоритет — перекрывает нижние при пересечении.")]
    public int priority = 0;
    [Tooltip("Мягкая граница, м.")]
    public float edgeFade = 0.5f;

    private static readonly List<SurfaceZone> zones = new List<SurfaceZone>(16);
    private BoxCollider box;
    private Bounds worldBounds;

    private void OnEnable()
    {
        box = GetComponent<BoxCollider>();
        box.isTrigger = true;
        box.enabled = false;
        RefreshBounds();
        zones.Add(this);
        zones.Sort((a, b) => b.priority.CompareTo(a.priority));
    }

    private void OnDisable() => zones.Remove(this);

    public void RefreshBounds()
    {
        if (box == null) box = GetComponent<BoxCollider>();
        Vector3 c = transform.TransformPoint(box.center);
        Vector3 e = Vector3.Scale(box.size * 0.5f, transform.lossyScale);
        Vector3 abs = new Vector3(
            Mathf.Abs(transform.right.x) * e.x + Mathf.Abs(transform.up.x) * e.y + Mathf.Abs(transform.forward.x) * e.z,
            Mathf.Abs(transform.right.y) * e.x + Mathf.Abs(transform.up.y) * e.y + Mathf.Abs(transform.forward.y) * e.z,
            Mathf.Abs(transform.right.z) * e.x + Mathf.Abs(transform.up.z) * e.y + Mathf.Abs(transform.forward.z) * e.z);
        worldBounds = new Bounds(c, abs * 2f);
    }

    public static void Apply(Vector3 world, ref SurfaceContact s)
    {
        for (int i = 0; i < zones.Count; i++)
        {
            var z = zones[i];
            if (z.box == null || z.surface == null || !z.worldBounds.Contains(world)) continue;

            Vector3 lp = z.transform.InverseTransformPoint(world) - z.box.center;
            Vector3 half = z.box.size * 0.5f;
            if (Mathf.Abs(lp.x) > half.x || Mathf.Abs(lp.y) > half.y || Mathf.Abs(lp.z) > half.z) continue;

            float t = 1f;
            if (z.edgeFade > 0.001f)
            {
                float dx = (half.x - Mathf.Abs(lp.x)) / z.edgeFade;
                float dy = (half.y - Mathf.Abs(lp.y)) / z.edgeFade;
                float dz = (half.z - Mathf.Abs(lp.z)) / z.edgeFade;
                t = Mathf.Clamp01(Mathf.Min(dx, Mathf.Min(dy, dz)));
            }
            if (t <= 0f) continue;

            var b = SurfaceContact.From(z.surface);
            SurfaceContact.Blend(ref s, in b, t);
            return;
        }
    }

    private void OnValidate() => edgeFade = Mathf.Max(0f, edgeFade);
}