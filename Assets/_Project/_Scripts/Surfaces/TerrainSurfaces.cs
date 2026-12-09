using UnityEngine;

/// <summary>Карта «TerrainLayer → SurfaceConfig». Один ассет шарится между террейнами.</summary>
[CreateAssetMenu(fileName = "TerrainSurfaceMap", menuName = "Offroad/Terrain Surface Map")]
public class TerrainSurfaceMap : ScriptableObject
{
    [System.Serializable]
    public class Entry
    {
        public TerrainLayer layer;
        public string label = "Surface";
        public SurfaceConfig surface;
    }

    [Tooltip("Сопоставление по ссылке на TerrainLayer при запекании.")]
    public Entry[] entries;

    [Tooltip("Конфиг для слоя, которого нет в entries.")]
    public SurfaceConfig fallback;
}