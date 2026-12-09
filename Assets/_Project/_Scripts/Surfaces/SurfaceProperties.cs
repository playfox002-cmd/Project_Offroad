using UnityEngine;

/// <summary>Покрытие меша/коллайдера. Идентификация поверхности — через hit.collider.</summary>
[DisallowMultipleComponent]
public class SurfaceProperties : MonoBehaviour
{
    [Tooltip("Конфиг поверхности этого коллайдера.")]
    public SurfaceConfig surface;
}