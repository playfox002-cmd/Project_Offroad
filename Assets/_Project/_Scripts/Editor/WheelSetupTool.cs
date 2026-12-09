#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

public class WheelSetupTool : EditorWindow
{
    [System.Serializable]
    private class Entry
    {
        public string name = "Wheel";
        public Transform source;
        public bool isSteering;
        public bool isMotor = true;
        public int axleIndex;
    }

    [SerializeField] private Vehicle vehicle;
    [SerializeField] private List<Entry> entries = new List<Entry>();
    [SerializeField] private bool replaceExisting = true;
    private Vector2 scroll;

    [MenuItem("Tools/Offroad/Wheel Setup Tool")]
    private static void Show_()
    {
        var w = GetWindow<WheelSetupTool>("Wheel Setup");
        w.minSize = new Vector2(660f, 500f);
        if (w.entries == null || w.entries.Count == 0) w.Reset();
    }

    private void Reset()
    {
        entries = new List<Entry>
        {
            new Entry { name = "FL", isSteering = true, axleIndex = 0 },
            new Entry { name = "FR", isSteering = true, axleIndex = 0 },
            new Entry { name = "RL", axleIndex = 1 },
            new Entry { name = "RR", axleIndex = 1 },
        };
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Wheel Setup Tool", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "Шаблон — GameObject с MeshFilter+MeshRenderer.\n" +
            "• Пивот в центре колеса, ось вращения — локальная X, масштаб (1,1,1).\n" +
            "• Ставь шаблон в СТАТИЧЕСКУЮ позу.\n" +
            "Создаются только визуалы. Пробник Vehicle строит сам из конфига.",
            MessageType.Info);

        vehicle = (Vehicle)EditorGUILayout.ObjectField("Vehicle", vehicle, typeof(Vehicle), true);
        EditorGUILayout.Space(4);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Сбросить FL/FR/RL/RR")) Reset();
        if (GUILayout.Button("+ Добавить"))
            entries.Add(new Entry { name = $"Wheel{entries.Count + 1}", axleIndex = entries.Count / 2 });
        EditorGUILayout.EndHorizontal();

        EditorGUILayout.Space(6);
        EditorGUILayout.BeginHorizontal();
        EditorGUILayout.LabelField("Имя", GUILayout.Width(70));
        EditorGUILayout.LabelField("Шаблон", GUILayout.MinWidth(160));
        EditorGUILayout.LabelField("Steer", GUILayout.Width(44));
        EditorGUILayout.LabelField("Motor", GUILayout.Width(44));
        EditorGUILayout.LabelField("Axle", GUILayout.Width(40));
        EditorGUILayout.LabelField("", GUILayout.Width(24));
        EditorGUILayout.EndHorizontal();

        scroll = EditorGUILayout.BeginScrollView(scroll, GUILayout.MaxHeight(300));
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            EditorGUILayout.BeginHorizontal();
            e.name = EditorGUILayout.TextField(e.name, GUILayout.Width(70));
            e.source = (Transform)EditorGUILayout.ObjectField(e.source, typeof(Transform), true, GUILayout.MinWidth(160));
            e.isSteering = EditorGUILayout.Toggle(e.isSteering, GUILayout.Width(44));
            e.isMotor = EditorGUILayout.Toggle(e.isMotor, GUILayout.Width(44));
            e.axleIndex = EditorGUILayout.IntField(e.axleIndex, GUILayout.Width(40));
            bool rm = GUILayout.Button("X", GUILayout.Width(24));
            EditorGUILayout.EndHorizontal();
            if (rm) { entries.RemoveAt(i); i--; }
        }
        EditorGUILayout.EndScrollView();

        EditorGUILayout.Space(6);
        replaceExisting = EditorGUILayout.Toggle("Удалять существующие колёса", replaceExisting);
        EditorGUILayout.Space(6);
        GUI.enabled = vehicle != null && entries.Count > 0;
        if (GUILayout.Button("Проверить компоновку", GUILayout.Height(24))) Validate(false);
        if (GUILayout.Button("Создать колёса", GUILayout.Height(32))) Create();
        GUI.enabled = true;
    }

    private VehicleConfig Config()
    {
        if (!vehicle) return null;
        var so = new SerializedObject(vehicle);
        var p = so.FindProperty("config");
        return p?.objectReferenceValue as VehicleConfig;
    }

    private static float MeasureRadius(Transform root)
    {
        float r = 0f;
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
        {
            if (!mf.sharedMesh) continue;
            Vector3 lp = root.InverseTransformPoint(mf.transform.position);
            Vector3 ext = mf.sharedMesh.bounds.extents;
            r = Mathf.Max(r, Mathf.Abs(lp.y) + ext.y, Mathf.Abs(lp.z) + ext.z);
        }
        return r;
    }

    private bool Validate(bool silent)
    {
        bool ok = true;
        var perAxle = new Dictionary<int, List<Entry>>();
        foreach (var e in entries)
        {
            if (!perAxle.TryGetValue(e.axleIndex, out var l)) { l = new List<Entry>(); perAxle[e.axleIndex] = l; }
            l.Add(e);
        }
        foreach (var kv in perAxle)
        {
            if (kv.Value.Count != 2)
            { Debug.LogError($"[WheelSetupTool] Ось {kv.Key}: колёс {kv.Value.Count}, нужно 2."); ok = false; continue; }
            float x0 = kv.Value[0].source ? kv.Value[0].source.localPosition.x : 0f;
            float x1 = kv.Value[1].source ? kv.Value[1].source.localPosition.x : 0f;
            if (Mathf.Abs(x0 - x1) < 0.01f)
            { Debug.LogError($"[WheelSetupTool] Ось {kv.Key}: оба колеса на одной стороне."); ok = false; }
        }

        var cfg = Config();
        if (cfg == null) Debug.LogWarning("[WheelSetupTool] У Vehicle нет config.");
        else foreach (var e in entries)
        {
            if (!e.source) continue;
            float r = MeasureRadius(e.source);
            if (r > 0f && Mathf.Abs(r - cfg.chassis.wheelRadius) > Mathf.Max(0.02f, cfg.chassis.wheelRadius * 0.1f))
                Debug.LogWarning($"[WheelSetupTool] '{e.name}': радиус меша {r:F3} ≠ config {cfg.chassis.wheelRadius:F3}.");
        }
        if (ok && !silent) Debug.Log("[WheelSetupTool] Компоновка корректна.");
        return ok;
    }

    private void Create()
    {
        if (!vehicle) { Debug.LogError("[WheelSetupTool] Vehicle не назначен."); return; }
        if (!Validate(true)) { Debug.LogError("[WheelSetupTool] Создание отменено."); return; }
        var cfg = Config();
        float halfTravel = cfg ? cfg.suspension.travel * 0.5f : 0.17f;

        Undo.SetCurrentGroupName("Wheel Setup");
        int group = Undo.GetCurrentGroup();

        if (replaceExisting)
        {
            var so0 = new SerializedObject(vehicle);
            var wp0 = so0.FindProperty("wheels");
            if (wp0 != null)
                for (int i = 0; i < wp0.arraySize; i++)
                {
                    var vis = wp0.GetArrayElementAtIndex(i).FindPropertyRelative("visual").objectReferenceValue as Transform;
                    if (vis && vis != vehicle.transform) Undo.DestroyObjectImmediate(vis.gameObject);
                }
        }

        var created = new List<Transform>();
        foreach (var e in entries)
        {
            if (!e.source) { Debug.LogError($"[WheelSetupTool] '{e.name}': нет шаблона."); return; }

            var root = new GameObject($"Wheel_{e.name}");
            Undo.RegisterCreatedObjectUndo(root, "Create Wheel");
            root.transform.SetParent(vehicle.transform, false);
            root.transform.localPosition = vehicle.transform.InverseTransformPoint(e.source.position);
            root.transform.localRotation = Quaternion.Inverse(vehicle.transform.rotation) * e.source.rotation;
            root.transform.localScale = Vector3.one;

            foreach (var mf in e.source.GetComponentsInChildren<MeshFilter>(true))
            {
                if (!mf.sharedMesh) continue;
                var mr = mf.GetComponent<MeshRenderer>();
                var child = new GameObject(mf.gameObject.name);
                child.transform.SetParent(root.transform, false);
                child.transform.localPosition = e.source.InverseTransformPoint(mf.transform.position);
                child.transform.localRotation = Quaternion.Inverse(e.source.rotation) * mf.transform.rotation;
                child.transform.localScale = Vector3.one;
                child.AddComponent<MeshFilter>().sharedMesh = mf.sharedMesh;
                var r = child.AddComponent<MeshRenderer>();
                if (mr) r.sharedMaterials = mr.sharedMaterials;
            }
            created.Add(root.transform);
        }

        var so = new SerializedObject(vehicle);
        var wp = so.FindProperty("wheels");
        if (wp == null) { Debug.LogError("[WheelSetupTool] Не найдено поле 'wheels'."); return; }
        wp.ClearArray();
        for (int i = 0; i < entries.Count; i++)
        {
            wp.InsertArrayElementAtIndex(i);
            var el = wp.GetArrayElementAtIndex(i);
            el.FindPropertyRelative("name").stringValue = entries[i].name;
            el.FindPropertyRelative("visual").objectReferenceValue = created[i];
            el.FindPropertyRelative("isSteering").boolValue = entries[i].isSteering;
            el.FindPropertyRelative("isMotor").boolValue = entries[i].isMotor;
            el.FindPropertyRelative("axleIndex").intValue = entries[i].axleIndex;
            el.FindPropertyRelative("suspensionOffset").vector3Value = Vector3.up * halfTravel;
            el.FindPropertyRelative("springScale").floatValue = 1f;
            el.FindPropertyRelative("damperScale").floatValue = 1f;
        }
        so.ApplyModifiedProperties();
        EditorUtility.SetDirty(vehicle);
        Undo.CollapseUndoOperations(group);
        Selection.activeObject = vehicle;
        Debug.Log($"[WheelSetupTool] Создано колёс: {created.Count}.");
    }
}

public static class VehicleConfigPresets
{
    private const string Root = "Assets/Create/Offroad/Vehicle Presets/";

    [MenuItem(Root + "1. Легковой (RWD) — IND / торсион", priority = 201)]
    private static void P1() => Save("Sedan_RWD", Sedan());

    [MenuItem(Root + "2. Внедорожник (AWD) — IND / мост", priority = 202)]
    private static void P2() => Save("SUV_AWD", Suv());

    [MenuItem(Root + "3. Лёгкий грузовик (RWD) — мост / мост", priority = 203)]
    private static void P3() => Save("LightTruck_RWD", Light());

    [MenuItem(Root + "4. Тяжёлый грузовик (6x6) — все мосты", priority = 204)]
    private static void P4() => Save("HeavyTruck_6x6", Heavy());

    private static void Save(string name, VehicleConfig c)
    {
        string folder = Folder();
        string path = AssetDatabase.GenerateUniqueAssetPath($"{folder}/{name}.asset");
        AssetDatabase.CreateAsset(c, path);
        AssetDatabase.SaveAssets();
        Selection.activeObject = c;
        EditorGUIUtility.PingObject(c);
        Debug.Log($"[Presets] {path}");
    }

    private static string Folder()
    {
        string p = AssetDatabase.GetAssetPath(Selection.activeObject);
        if (!string.IsNullOrEmpty(p) && AssetDatabase.IsValidFolder(p)) return p;
        if (!string.IsNullOrEmpty(p) && System.IO.File.Exists(p))
            return System.IO.Path.GetDirectoryName(p)?.Replace('\\', '/') ?? "Assets";
        return "Assets";
    }

    private static AnimationCurve C(params (float t, float v)[] k)
    {
        var f = new Keyframe[k.Length];
        for (int i = 0; i < k.Length; i++) f[i] = new Keyframe(k[i].t, k[i].v);
        return new AnimationCurve(f);
    }

    private static VehicleConfig Base(float mass, float cda, float r, float width, float wheelMass,
        float travel, float spring, float dc, float dr, float arb,
        float steerAngle, float steerRate, float brakeTorque, float bias, float hb, float park, float refLoad)
    {
        var c = ScriptableObject.CreateInstance<VehicleConfig>();
        c.chassis = new VehicleConfig.ChassisSpec
        {
            mass = mass,
            dragArea = cda,
            wheelRadius = r,
            wheelWidth = width,
            wheelMass = wheelMass,
            maxAngularVelocity = 14f,
            linearDamping = 0.01f,
            angularDamping = 0.12f,
            airborneDragTorque = 4f,
            freeSpinOmegaMax = 220f,
            airborneReactionAccel = 110f,
            drivelineDragTorque = 35f,
            obstacleClimb = 0.85f,
            climbProbeReach = 0.85f,
            climbMinNormalY = 0.18f,
            climbMaxHeightFraction = 0.75f,
            scalePhysics = false
        };
        c.suspension = new VehicleConfig.SuspensionSpec
        {
            frontAxle = VehicleConfig.AxleSpec.Independent(),
            rearAxle = VehicleConfig.AxleSpec.Independent(),
            travel = travel,
            springRate = spring,
            damperCompression = dc,
            damperRebound = dr,
            antiRollStiffness = arb,
            safetyOffset = Mathf.Max(0.4f, travel * 1.5f),
            rateSmoothing = 40f,
            maxCompressionRate = 9f,
            damperDeadzone = 0.005f,
            loadDamperClamp = 2.5f,
            springProgression = C((0, 1), (0.7f, 1.1f), (1, 1.35f)),
            bumpStopFraction = 0.22f,
            bumpStopRate = spring * 6f,
            bumpStopExponent = 2f,
            bumpStopDamping = dc * 1.4f,
            minExtension = 0.03f,
            visualSmoothing = 22f,
            snapThreshold = 0.001f
        };
        c.steering = new VehicleConfig.SteeringSpec
        {
            maxAngle = steerAngle,
            steerRate = steerRate,
            speedFalloff = C((0, 1), (12, 0.65f), (25, 0.4f), (45, 0.22f)),
            ackermann = 1f
        };
        c.brakes = new VehicleConfig.BrakeSpec
        {
            maxTorque = brakeTorque,
            frontBias = bias,
            handbrakeTorque = hb,
            parkingTorque = park,
            handbrakeRampTime = 0.1f,
            holdSpeed = 0.4f
        };
        c.tire = new VehicleConfig.TireSpec
        {
            referenceLoad = refLoad,
            relaxationLongitudinal = 0.008f,
            relaxationLateral = 0.006f,
            relaxMotionSpeed = 0.6f,
            relaxMotionRate = 60f,
            rollingResistance = 0.011f,
            spinOverload = 1.45f,
            minSpinSpeed = 1f,
            slipSpeedFloor = 0.5f,
            longitudinal = C((0, 0), (0.15f, 1f), (0.4f, 0.88f), (1, 0.74f)),
            lateral = C((0, 0), (7, 1.05f), (18, 1f), (90, 0.78f)),
            loadSensitivity = C((0, 1.12f), (1, 1), (2, 0.92f), (3, 0.84f))
        };
        c.assists = new VehicleConfig.AssistSpec
        {
            abs = 1f,
            minCorneringBrakeShare = 0.2f,
            tractionBrake = 0.8f,
            tractionBrakeTorque = 2400f,
            tractionBrakeAirborne = true
        };
        return c;
    }

    private static void Engine(VehicleConfig c, float idle, float red, float inertia,
        AnimationCurve tq, AnimationCurve fr, float gov)
    {
        c.engine = new VehicleConfig.EngineSpec
        {
            idleRpm = idle,
            redlineRpm = red,
            inertia = inertia,
            torqueCurve = tq,
            frictionCurve = fr,
            launchRpm = Mathf.Lerp(idle, red, 0.58f),
            rpmResponse = 35f,
            fuelCutBand = 400f,
            idleGovernorTorque = gov,
            idleGovernorBand = 200f
        };
    }

    private static void Trans(VehicleConfig c, DriveType dt, float[] ratios, float rev, float fd,
        float clutch, float up, float down, bool awd, bool low, bool diffLock, bool centerLock, float preload)
    {
        c.transmission = new VehicleConfig.TransmissionSpec
        {
            driveType = dt,
            forwardRatios = ratios,
            reverseRatio = rev,
            finalDrive = fd,
            efficiency = 0.92f,
            maxClutchTorque = clutch,
            clutchEngageTime = 0.14f,
            clutchDisengageTime = 0.1f,
            clutchLockBand = 200f,
            antiStallFactor = 1.05f,
            shiftTime = 0.18f,
            shiftUpRpm = up,
            shiftDownRpm = down,
            shiftCooldown = 0.25f,
            kickdownThreshold = 0.8f,
            minUpshiftThrottle = 0.12f,
            downshiftProtection = 0.95f,
            reverseEngageSpeed = 1f,
            allow2H = true,
            allow4H = awd,
            allow4L = low,
            defaultMode = awd && dt == DriveType.AWD ? TransferMode.FourH : TransferMode.TwoH,
            highRangeRatio = 1f,
            lowRangeRatio = 2.7f,
            engagementTime = 0.4f,
            highSwitchMaxSpeed = 10f,
            lowSwitchMaxSpeed = 1.2f,
            frontDiff = DiffType.Open,
            rearDiff = DiffType.Open,
            centerDiff = DiffType.Open,
            diffLockAvailable = diffLock,
            centerLockAvailable = centerLock,
            lsdBiasRatio = 2.8f,
            lsdPreload = preload,
            lockCouplingStiffness = 2500f,
            windupResistance = 0.02f,
            windupMinMu = 0.6f
        };
    }

    private static VehicleConfig Sedan()
    {
        // k_расч = 350·19.62/0.34 ≈ 20200 → просадка ~50%, ζ ≈ 0.32
        var c = Base(1400, 0.58f, 0.32f, 0.2f, 17f, 0.34f, 20000, 1700, 2600, 4000,
            34, 140, 6500, 0.62f, 3000, 3500, 3500);
        c.defaultSurfaceMu = 0.95f;
        c.suspension.frontAxle = VehicleConfig.AxleSpec.Independent();
        c.suspension.rearAxle = VehicleConfig.AxleSpec.TorsionBeam(14000f, 0.35f);
        Engine(c, 850, 6800, 0.26f,
            C((850, 150), (2400, 225), (4300, 245), (6800, 185)),
            C((850, 14), (2000, 30), (4000, 52), (6800, 80)), 120);
        Trans(c, DriveType.RWD, new[] { 3.9f, 2.3f, 1.5f, 1.05f, 0.82f }, 3.6f, 4.3f, 400f, 5800, 2100,
            false, false, true, false, 90);
        c.transmission.rearDiff = DiffType.LimitedSlip;
        return c;
    }

    private static VehicleConfig Suv()
    {
        // k_расч = 550·19.62/0.52 ≈ 20750 → 24000 даёт просадку 43%, ζ ≈ 0.29
        var c = Base(2200, 0.95f, 0.4f, 0.25f, 28f, 0.52f, 24000, 2100, 3200, 2500,
            33, 110, 10000, 0.6f, 3500, 4500, 5500);
        c.defaultSurfaceMu = 0.8f;
        c.suspension.frontAxle = VehicleConfig.AxleSpec.Independent(2500f);
        c.suspension.rearAxle = VehicleConfig.AxleSpec.LiveAxle(24f, 3000f, 8000f);
        c.tire.longitudinal = C((0, 0), (0.17f, 1f), (0.45f, 0.86f), (1, 0.76f));
        c.tire.lateral = C((0, 0), (8, 1.02f), (22, 0.96f), (90, 0.76f));
        c.tire.relaxationLongitudinal = 0.012f;
        c.tire.relaxationLateral = 0.009f;
        c.tire.rollingResistance = 0.014f;
        Engine(c, 800, 5600, 0.38f,
            C((800, 240), (2000, 330), (3300, 345), (5600, 240)),
            C((800, 22), (2000, 48), (3500, 76), (5600, 105)), 180);
        Trans(c, DriveType.AWD, new[] { 4.2f, 2.5f, 1.6f, 1.1f, 0.85f }, 3.9f, 4.5f, 550f, 4800, 1800,
            true, true, true, true, 150);
        c.transmission.rearDiff = DiffType.LimitedSlip;
        c.transmission.frontDiff = DiffType.LimitedSlip;
        return c;
    }

    private static VehicleConfig Light()
    {
        var c = Base(4200, 1.5f, 0.38f, 0.22f, 42f, 0.42f, 48000, 3600, 5400, 6000,
            30, 85, 18000, 0.6f, 5000, 7000, 10500);
        c.defaultSurfaceMu = 0.85f;
        c.suspension.frontAxle = VehicleConfig.AxleSpec.LiveAxle(13f, 5000f, 9000f);
        c.suspension.rearAxle = VehicleConfig.AxleSpec.LiveAxle(16f, 5500f, 12000f);
        c.tire.rollingResistance = 0.009f;
        c.tire.relaxationLongitudinal = 0.014f;
        Engine(c, 750, 4000, 0.6f,
            C((750, 300), (1800, 480), (2500, 490), (4000, 300)),
            C((750, 35), (1500, 80), (2500, 135), (4000, 200)), 300);
        Trans(c, DriveType.RWD, new[] { 5.4f, 3.0f, 1.8f, 1.1f, 0.8f }, 4.8f, 4.6f, 800f, 3300, 1300,
            false, false, true, false, 250);
        c.transmission.rearDiff = DiffType.LimitedSlip;
        return c;
    }

    private static VehicleConfig Heavy()
    {
        var c = Base(12000, 2.5f, 0.55f, 0.4f, 85f, 0.55f, 95000, 7500, 11000, 12000,
            28, 65, 65000, 0.55f, 10000, 16000, 20000);
        c.defaultSurfaceMu = 0.65f;
        c.chassis.maxAngularVelocity = 9f;
        c.chassis.airborneReactionAccel = 55f;
        c.chassis.drivelineDragTorque = 140f;
        c.chassis.climbMaxHeightFraction = 0.8f;
        c.suspension.frontAxle = VehicleConfig.AxleSpec.LiveAxle(16f, 8000f, 14000f);
        c.suspension.rearAxle = VehicleConfig.AxleSpec.LiveAxle(21f, 9000f, 18000f);
        c.suspension.rateSmoothing = 32f;
        c.suspension.maxCompressionRate = 7f;
        c.suspension.bumpStopExponent = 2.4f;
        c.tire.rollingResistance = 0.008f;
        c.tire.relaxationLongitudinal = 0.018f;
        c.tire.relaxationLateral = 0.012f;
        c.tire.longitudinal = C((0, 0), (0.2f, 0.94f), (0.5f, 0.82f), (1, 0.72f));
        c.tire.lateral = C((0, 0), (9, 0.95f), (24, 0.88f), (90, 0.68f));
        c.assists.abs = 0f;
        c.assists.tractionBrake = 0f;
        Engine(c, 650, 2800, 1.2f,
            C((650, 900), (1400, 1800), (1900, 1750), (2800, 900)),
            C((650, 75), (1200, 165), (2000, 275), (2800, 370)), 600);
        Trans(c, DriveType.AWD, new[] { 7.2f, 4.2f, 2.5f, 1.6f, 1.05f }, 6.8f, 5.6f, 2600f, 2300, 1000,
            true, true, true, true, 500);
        c.transmission.shiftTime = 0.35f;
        c.transmission.clutchEngageTime = 0.25f;
        c.transmission.lowRangeRatio = 3.8f;
        c.transmission.rearAxleWeights = new[] { 0.5f, 0.5f };
        c.transmission.rearDiff = DiffType.Locked;
        c.transmission.centerDiff = DiffType.Locked;
        return c;
    }
}
#endif