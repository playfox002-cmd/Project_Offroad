using UnityEditor;
using UnityEngine;

/// <summary>
/// Создаёт SurfaceConfig на каждую поверхность + TerrainSurfaceMap.
/// Пресеты — СУХИЕ условия: трава/грунт проходимы легковой, песок/грязь/болото — испытание.
/// Галка «Обновить существующие» перезаписывает числа уже созданных пресет-ассетов.
/// </summary>
public class TerrainSurfaceMapCreator : EditorWindow
{
    private string folder = "Assets/_Project/Configs/Surfaces";
    private string mapName = "WorldSurfaceMap";
    private bool overwriteExisting = true;

    [MenuItem("Tools/Offroad/Create Surface Configs + Map")]
    public static void ShowWindow()
    {
        var w = GetWindow<TerrainSurfaceMapCreator>("Surface Creator");
        w.minSize = new Vector2(480f, 260f);
        w.Show();
    }

    private void OnGUI()
    {
        EditorGUILayout.Space(8f);
        EditorGUILayout.LabelField("SurfaceConfig × 8 + TerrainSurfaceMap (сухие условия)", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "Трава и грунт — уверенная езда легковой (μ 0.68–0.75, низкое сопротивление).\n" +
            "Песок / грязь / болото — вязкость и погружение, нужен момент и momentum.\n" +
            "«Обновить существующие» перезапишет числа пресет-ассетов (кастомные правки в них потеряются).",
            MessageType.Info);
        folder = EditorGUILayout.TextField("Папка", folder);
        mapName = EditorGUILayout.TextField("Имя карты", mapName);
        overwriteExisting = EditorGUILayout.Toggle("Обновить существующие", overwriteExisting);
        EditorGUILayout.Space(6f);
        GUI.backgroundColor = new Color(0.35f, 0.8f, 0.35f);
        if (GUILayout.Button("Создать / обновить", GUILayout.Height(32f))) CreateAll();
        GUI.backgroundColor = Color.white;
    }

    private static AnimationCurve Curve(params (float x, float y)[] keys)
    {
        var k = new Keyframe[keys.Length];
        for (int i = 0; i < keys.Length; i++) k[i] = new Keyframe(keys[i].x, keys[i].y);
        var c = new AnimationCurve(k);
        for (int i = 0; i < k.Length; i++) c.SmoothTangents(i, 0f);
        return c;
    }

    private SurfaceConfig Make(string name, string label, Color color,
        float mu, float peakK, float peakA, AnimationCurve lon, AnimationCurve lat,
        float crr, float maxSink, float sinkRes, float sinkFade, float rest, float dig, float sinkResp,
        float soft, float visc, float viscLim, float spinVisc,
        float nScale, float nAmp, float nSpeed, float packF, float packRec, float packBuild)
    {
        string path = $"{folder}/{name}.asset";
        var c = AssetDatabase.LoadAssetAtPath<SurfaceConfig>(path);
        if (c == null) c = CreateInstance<SurfaceConfig>();
        else if (!overwriteExisting) return c;

        c.label = label; c.debugColor = color;
        c.peakMu = mu; c.slipPeakLong = peakK; c.slipPeakLatDeg = peakA;
        c.longitudinal = lon; c.lateral = lat;
        c.rollingResistance = crr;
        c.maxSinkage = maxSink; c.sinkageResistance = sinkRes; c.sinkSpeedFade = sinkFade;
        c.restSinkFactor = rest; c.slipDigFactor = dig; c.sinkResponse = sinkResp;
        c.softness = soft;
        c.viscousDrag = visc; c.viscousLimit = viscLim; c.spinViscousDrag = spinVisc;
        c.noiseScale = nScale; c.noiseAmplitude = nAmp; c.noiseSpeed = nSpeed;
        c.mudPackFactor = packF; c.mudPackRecovery = packRec; c.mudPackBuild = packBuild;

        if (AssetDatabase.LoadAssetAtPath<SurfaceConfig>(path) == null)
            AssetDatabase.CreateAsset(c, path);
        else EditorUtility.SetDirty(c);
        return c;
    }

    private void CreateAll()
    {
        folder = folder.Replace('\\', '/').TrimEnd('/');
        if (!folder.StartsWith("Assets"))
        { EditorUtility.DisplayDialog("Ошибка", "Папка должна быть внутри Assets.", "OK"); return; }
        EnsureFolder(folder);

        // Продольные: широкий пик + мягкий спад (твёрдые), поздний пик + плато (рыхлые).
        var lonHard = Curve((0, 0), (1, 1), (2, 0.93f), (4, 0.86f), (8, 0.8f));
        var lonMid = Curve((0, 0), (1, 1), (2, 0.9f), (4, 0.85f), (8, 0.8f));
        var lonSoft = Curve((0, 0), (1, 1), (2, 0.96f), (4, 0.92f), (8, 0.88f));
        // Поперечные: мягкий спад за пиком = прогрессивный срыв, машина восстанавливается сама.
        var latHard = Curve((0, 0), (1, 1), (2, 0.92f), (4, 0.86f), (8, 0.8f));
        var latMid = Curve((0, 0), (1, 1), (2, 0.9f), (4, 0.84f), (8, 0.78f));
        var latSoft = Curve((0, 0), (1, 1), (2, 0.94f), (4, 0.9f), (8, 0.86f));

        var asphalt = Make("Surface_Asphalt", "Asphalt", new Color(0.25f, 0.25f, 0.25f),
            0.95f, 0.12f, 8f, lonHard, latHard,
            0.012f, 0f, 0f, 5f, 1f, 0f, 2f, 0f, 0f, 0.35f, 0f, 0.8f, 0.03f, 0.3f, 0f, 8f, 2f);

        var wet = Make("Surface_WetAsphalt", "Wet Asphalt", new Color(0.3f, 0.35f, 0.42f),
            0.68f, 0.1f, 7f, Curve((0, 0), (1, 1), (2, 0.8f), (4, 0.7f), (8, 0.64f)),
            Curve((0, 0), (1, 1), (2, 0.78f), (4, 0.68f), (8, 0.6f)),
            0.013f, 0f, 0f, 5f, 1f, 0f, 2f, 0f, 0.004f, 0.35f, 0f, 0.9f, 0.05f, 0.4f, 0f, 8f, 2f);

        // СУХОЙ укатанный грунт: почти как асфальт, чуть мягче и шумнее.
        var dirt = Make("Surface_PackedDirt", "Packed Dirt", new Color(0.45f, 0.3f, 0.15f),
            0.75f, 0.14f, 9f, lonMid, latMid,
            0.022f, 0.01f, 1f, 6f, 1.2f, 0.4f, 2f, 0.06f, 0f, 0.35f, 0f, 0.5f, 0.07f, 0.3f, 0.08f, 6f, 2f);

        // СУХАЯ трава / целина: легковая едет уверенно. Без вязкости, погружение минимально.
        var meadow = Make("Surface_Meadow", "Meadow", new Color(0.35f, 0.55f, 0.25f),
            0.68f, 0.14f, 9f, lonMid, latMid,
            0.028f, 0.008f, 0.8f, 4f, 1.2f, 0.3f, 2f, 0.08f, 0f, 0.35f, 0f, 0.5f, 0.06f, 0.3f, 0.05f, 6f, 2f);

        var rocky = Make("Surface_Rocky", "Rocky Ground", new Color(0.55f, 0.55f, 0.5f),
            0.75f, 0.13f, 8f, lonMid, latMid,
            0.03f, 0f, 0f, 5f, 1f, 0f, 2f, 0f, 0f, 0.35f, 0f, 1.5f, 0.15f, 0.5f, 0f, 8f, 2f);

        // Песок: наказывает остановку и пробуксовку, с ходу проходится.
        var sand = Make("Surface_Sand", "Sand", new Color(0.8f, 0.7f, 0.4f),
            0.55f, 0.2f, 11f, lonSoft, latSoft,
            0.05f, 0.1f, 2.2f, 3f, 2f, 1.6f, 1.2f, 0.3f, 0.015f, 0.4f, 6f, 0.6f, 0.05f, 0.2f, 0f, 8f, 2f);

        // Грязь: вязкость + налипающая грязь, но momentum и пониженная вытаскивают.
        var mud = Make("Surface_Mud", "Mud", new Color(0.3f, 0.2f, 0.1f),
            0.45f, 0.22f, 12f, lonSoft, latSoft,
            0.06f, 0.15f, 1.6f, 2.5f, 1.6f, 2f, 1.5f, 0.4f, 0.04f, 0.45f, 10f, 0.35f, 0.1f, 0.3f, 0.3f, 8f, 1.5f);

        // Болото: предельный случай — квази-жидкость.
        var swamp = Make("Surface_Swamp", "Swamp", new Color(0.2f, 0.3f, 0.15f),
            0.3f, 0.28f, 13f, lonSoft, latSoft,
            0.09f, 0.28f, 2.2f, 2f, 1.5f, 1.5f, 1f, 0.5f, 0.07f, 0.55f, 28f, 0.3f, 0.08f, 0.2f, 0.25f, 10f, 2f);

        string mapPath = $"{folder}/{mapName}.asset";
        var map = AssetDatabase.LoadAssetAtPath<TerrainSurfaceMap>(mapPath);
        bool newMap = map == null;
        if (newMap) map = CreateInstance<TerrainSurfaceMap>();

        var cfgs = new[] { asphalt, wet, dirt, meadow, rocky, sand, mud, swamp };
        if (newMap || map.entries == null || map.entries.Length == 0)
        {
            map.entries = new TerrainSurfaceMap.Entry[cfgs.Length];
            for (int i = 0; i < cfgs.Length; i++)
                map.entries[i] = new TerrainSurfaceMap.Entry { layer = null, label = cfgs[i].label, surface = cfgs[i] };
        }
        else
        {
            // Существующую карту не перестраиваем: только обновляем ссылки по метке, слои сохраняем.
            foreach (var e in map.entries)
            {
                if (e == null) continue;
                for (int i = 0; i < cfgs.Length; i++)
                    if (e.label == cfgs[i].label) { e.surface = cfgs[i]; break; }
            }
        }
        map.fallback = dirt;

        if (newMap) AssetDatabase.CreateAsset(map, mapPath);
        else EditorUtility.SetDirty(map);

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Selection.activeObject = map;
        EditorGUIUtility.PingObject(map);
        EditorUtility.DisplayDialog("Готово",
            "Конфиги обновлены (сухие пресеты).\n\n" +
            "1. Проверь TerrainLayer в записях карты.\n" +
            "2. ПКМ по TerrainSurfaceSampler → Bake Now.\n" +
            "3. На Vehicle: rearLateralGrip 1.12, coupling 0.6 (по умолчанию).", "OK");
    }

    private static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        string[] parts = path.Split('/');
        string cur = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string next = cur + "/" + parts[i];
            if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(cur, parts[i]);
            cur = next;
        }
    }
}