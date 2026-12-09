using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Кастомная физика машины на SweepTestAll. Вертикаль несёт подвеска (один раз),
/// шина прикладывает касательные силы. Rolling — квазистатический slip из баланса моментов,
/// Spinning/Locked — динамика вращения. Комбинированный slip с коэффициентом связи,
/// эллипс сцепления с раздельными пиками осей, плато поперечного сцепления за пиком.
/// Скоростная нормализация поперечного сцепления. Прижимная сила. Продвинутый ARB.
/// Droop-stop: единый ограничитель отбоя для воздуха и контакта (stroke = travel·fraction).
/// Раскрут колеса честный в воздухе и на грунте: hub-момент ограничен способностью
/// сцепления/коробки, а не грипом пятна. Погружение/вязкость/шум μ/грязь — на колесо.
/// </summary>
[RequireComponent(typeof(Rigidbody))]
public class Vehicle : MonoBehaviour
{
    [Header("Конфигурация")]
    [SerializeField] private VehicleConfig config;

    [Header("Компоновка")]
    [SerializeField] private Transform centerOfMass;
    [SerializeField] private LayerMask drivableLayers = ~0;
    [SerializeField] private List<WheelSetup> wheels = new List<WheelSetup>();

    [Header("Покрытия")]
    [Tooltip("Покрытие по умолчанию, если у коллайдера/террейна нет конфига. Пусто = кривые из VehicleConfig.tire.")]
    [SerializeField] private SurfaceConfig fallbackSurface;

    [Header("Устойчивость / занос")]
    [Tooltip("Связь продольного и поперечного проскальзывания. 1 = изотропно, 0.5–0.7 = шина дольше держит бок под тягой.")]
    [Range(0.3f, 1f)][SerializeField] private float combinedSlipCoupling = 0.6f;
    [Tooltip("Множитель поперечного сцепления передней оси.")]
    [Range(0.7f, 1.3f)][SerializeField] private float frontLateralGrip = 1f;
    [Tooltip("Множитель поперечного сцепления задней оси. >1 = лёгкая недостаточная поворачиваемость.")]
    [Range(0.7f, 1.3f)][SerializeField] private float rearLateralGrip = 1.15f;
    [Tooltip("Ширина окна угла скольжения задней оси. >1 = срыв кормы прогрессивный.")]
    [Range(0.8f, 1.6f)][SerializeField] private float rearSlipWindowScale = 1.2f;
    [Tooltip("Доля пикового поперечного сцепления, сохраняемая в глубоком скольжении (плато за пиком).")]
    [Range(0.5f, 1f)][SerializeField] private float slideLateralGripFloor = 0.88f;

    [Header("Ввод")]
    [SerializeField] private InputActionAsset inputActions;
    [SerializeField] private string actionMapName = "Driving";
    [Range(0f, 0.5f)][SerializeField] private float steerDeadzone = 0.08f;
    [SerializeField] private float throttleRiseRate = 8f, throttleFallRate = 8f;
    [SerializeField] private float brakeRiseRate = 10f, brakeFallRate = 12f;

    [Header("Отладка")]
    [SerializeField] private bool showDebug = true;
    [SerializeField] private bool showHud = true;
    [SerializeField] private float debugForceScale = 0.6f;
    [SerializeField] private float debugLoadScale = 0.8f;
    [SerializeField] private bool drawAxleBeams = true;
    [Tooltip("Масштаб столбика погружения в GL-дебаге (м визуала на м погружения).")]
    [SerializeField] private float debugSinkageScale = 3f;

    [System.Serializable]
    public class WheelSetup
    {
        public string name = "Wheel";
        [Tooltip("Transform меша колеса в статической позе.")] public Transform visual;
        public bool isSteering;
        public bool isMotor = true;
        public int axleIndex;
        [Tooltip("Смещение крепления подвески относительно визуала.")]
        public Vector3 suspensionOffset;
        [Range(0.25f, 4f)] public float springScale = 1f;
        [Range(0.25f, 4f)] public float damperScale = 1f;
        [Tooltip("Пустой GameObject-маркер под колесом — точка начала следа.")]
        public Transform skidMarkPoint;
    }

    private enum WheelMode { Rolling, Spinning, Locked }

    private sealed class WheelState
    {
        public WheelSetup setup;
        public DrivelineWheel dl;
        public Rigidbody probeBody;
        public MeshCollider probeCollider;
        // Твёрдый коллайдер колеса (сфера на ободе). null, если выключен.
        public SphereCollider hardCollider;
        public Vector3 baseLocalPos;
        public Quaternion baseLocalRot = Quaternion.identity;
        public float extension, spinDeg, omega, shownOmega;
        public bool grounded, groundedRaw, wasGrounded;
        public float compressionRaw, compression, prevCompression, rateRaw, compressionRate;
        public float suspensionForce, load, camberDeg;
        public Vector3 contactPoint, contactNormal;
        public Rigidbody groundBody;
        public Vector3 groundVelocity;
        public SurfaceContact surf;
        public float loadSens = 1f;
        public float sinkage, mudPack, muNoise = 1f, muPeak;
        public float surfaceResistance;
        public Vector3 fwd, right;
        public float vLong, vLat, contactSpeed, slipSpeed, kappa, alphaDeg, displayKappa;
        public float driveTorque;
        public float gx, gy, prevGy, frictionUsage;
        public float speedLatFactor = 1f;
        public float steerDeg, brakeTorque, edlBrake, handbrakeTorque;
        public WheelMode mode;
        public bool absActive, absWithinPeak, handbrakeApplied, edlActive;
        public bool climbing;
        public Vector3 climbForce;
        public bool isLeft, ackValid;
        public float ackWheelbase, ackHalfTrack;
        public int scanGroup = -1;
        public bool reboundLimited;
        public Vector3 MountLocal => baseLocalPos + setup.suspensionOffset;
        public Vector3 VisualLocal => MountLocal - Vector3.up * extension;
    }

    private sealed class AxleRuntime
    {
        public int index;
        public WheelState left, right;
        public VehicleConfig.AxleSpec spec;
        public float trackLocal = 1.5f;
        public float beamRollDeg, articulation01, stopForce, appliedCouple;
        public bool limitActive, limitLatched;
    }

    // ─────────────────────────── Поля ───────────────────────────

    private Rigidbody rb;
    private readonly DrivetrainSystem drivetrain = new DrivetrainSystem();
    private TireRuntime tire;
    private SurfaceRuntime legacySurface;

    private readonly List<WheelState> states = new List<WheelState>();
    private readonly List<DrivelineAxle> axleList = new List<DrivelineAxle>();
    private readonly List<(int l, int r)> axlePairs = new List<(int, int)>();
    private readonly List<AxleRuntime> axleBeams = new List<AxleRuntime>();
    private readonly Dictionary<Collider, SurfaceProperties> surfaceCache = new Dictionary<Collider, SurfaceProperties>();
    private readonly Dictionary<Collider, TerrainSurfaceSampler> terrainSamplers = new Dictionary<Collider, TerrainSurfaceSampler>();
    private readonly List<Collider> deadKeys = new List<Collider>();
    private readonly HashSet<Collider> ownColliders = new HashSet<Collider>();
    private readonly List<RaycastHit> hitBuffer = new List<RaycastHit>(16);
    private float cacheTimer;

    private int scanGroup, scanGroupCount = 1;
    private bool scanPrimed;
    private const int MaxWheelScanGroups = 4;

    private float rawThrottle, rawBrake, throttleInput, brakeInput, steerInput;
    private bool handbrakeInput, parkingBrake;
    private int shiftRequest;
    private bool reverseRequest, transferRequest, diffLockRequest, centerLockRequest;

    private InputActionAsset runtimeActions;
    private InputActionMap drivingMap;
    private InputAction throttleAct, brakeAct, steerAct, handbrakeAct;
    private InputAction shiftUpAct, shiftDownAct, reverseAct, gearboxModeAct, parkingAct;
    private InputAction debugAct, hudAct, transferAct, diffLockAct, centerLockAct;

    private float steerAngle, effThrottle, effBrake, handbrakeLevel;
    private float burnoutLevel;
    private bool reversePedals;
    private int groundedCount, frontCount, rearCount;
    private float drivenTorqueSum;

    private float scale = 1f, radius, travel, safetyOffset;
    private float stroke, preloadComp;
    private float springK, damperC, damperR, wheelInertia, torqueScale;
    private float minTrack, comHeight;
    private string suspLabel = "";

    private static Material lineMaterial;
    private static readonly Dictionary<(int, int), Mesh> probeMeshes = new Dictionary<(int, int), Mesh>();
    private static readonly Vector3 ProbePark = new Vector3(0f, -30000f, 0f);

    private GUIStyle hudStyle;
    private string hudHeader = "";
    private string[] hudLines = System.Array.Empty<string>();
    private float hudTimer;

    private const float ScanMargin = 0.5f;
    private const float MaxCombinedAlpha = 1.5f;
    private const float MinStrutAlignment = 0.25f;
    private const float LevelNormalY = 0.9986f;
    private const float TiltedNormalY = 0.985f;
    private const float SteepNormalY = 0.5f;
    private const float AckMaxAngle = 89f;
    private const float HudInterval = 0.1f;
    private const float CacheTtl = 5f;
    private const float EdlMinExcess = 0.5f;
    private const float NoiseOffset = 37.2f;
    private const float SlideFloorWindow = 3f;
    private const float StopRateDead = 0.02f;
    private const float StopRateRef = 0.12f;

    private static readonly bool DebugUiAllowed =
#if UNITY_EDITOR
        true;
#else
        Debug.isDebugBuild;
#endif

    public bool ShowDebug => showDebug && DebugUiAllowed;
    public float WheelRadius => radius;
    public float WheelWidth => config ? config.chassis.wheelWidth * scale : 0f;
    public float SuspensionTravel => travel;
    public float SuspensionStroke => stroke;
    public float SuspensionSafetyOffset => safetyOffset;
    public float SpeedKmh => rb ? rb.linearVelocity.magnitude * 3.6f : 0f;
    public float RolloverThresholdG { get; private set; } = float.PositiveInfinity;

    /// <summary>
    /// Очистка статических кэшей между сессиями play-mode без домена reload.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticCaches()
    {
        probeMeshes.Clear();
        lineMaterial = null;
    }

    // ─────────────────────────── Ввод ───────────────────────────

    private void OnEnable()
    {
        if (!inputActions) { Debug.LogWarning($"[Vehicle] Не назначен InputActionAsset на {name}.", this); return; }
        if (runtimeActions) Destroy(runtimeActions);
        runtimeActions = Instantiate(inputActions);
        drivingMap = runtimeActions.FindActionMap(actionMapName);
        if (drivingMap == null) { Debug.LogWarning($"[Vehicle] Нет карты '{actionMapName}'.", this); return; }
        throttleAct = Enable(drivingMap, "Throttle", true);
        brakeAct = Enable(drivingMap, "Brake", true);
        steerAct = Enable(drivingMap, "Steer", true);
        handbrakeAct = Enable(drivingMap, "Handbrake", true);
        shiftUpAct = Enable(drivingMap, "ShiftUp", false);
        shiftDownAct = Enable(drivingMap, "ShiftDown", false);
        reverseAct = Enable(drivingMap, "Reverse", false);
        gearboxModeAct = Enable(drivingMap, "ToggleGearbox", false);
        parkingAct = Enable(drivingMap, "ParkingBrake", false);
        transferAct = Enable(drivingMap, "CycleTransferMode", false);
        diffLockAct = Enable(drivingMap, "ToggleDiffLock", false);
        centerLockAct = Enable(drivingMap, "ToggleCenterLock", false);
        var ui = runtimeActions.FindActionMap("UI");
        debugAct = Enable(ui ?? drivingMap, "ToggleDebug", false);
        hudAct = Enable(ui ?? drivingMap, "ToggleHud", false);
    }

    private void OnDisable()
    {
        drivingMap?.Disable(); drivingMap = null;
        throttleAct = brakeAct = steerAct = handbrakeAct = null;
        shiftUpAct = shiftDownAct = reverseAct = gearboxModeAct = parkingAct = null;
        debugAct = hudAct = transferAct = diffLockAct = centerLockAct = null;
        if (runtimeActions) { Destroy(runtimeActions); runtimeActions = null; }
    }

    private void OnDestroy()
    {
        if (runtimeActions) Destroy(runtimeActions);
        runtimeActions = null;
        foreach (var s in states)
        {
            if (s.probeBody) Destroy(s.probeBody.gameObject);
            if (s.hardCollider) Destroy(s.hardCollider.gameObject);
        }
    }

    private InputAction Enable(InputActionMap map, string n, bool required)
    {
        if (map == null) return null;
        var a = map.FindAction(n);
        if (a == null) { if (required) Debug.LogWarning($"[Vehicle] Нет экшена '{n}'.", this); return null; }
        a.Enable(); return a;
    }

    private static float Axis(InputAction a) => a != null ? a.ReadValue<float>() : 0f;
    private static bool Pressed(InputAction a) => a != null && a.WasPressedThisFrame();

    private static float Deadzone(float v, float dz)
    {
        float a = Mathf.Abs(v);
        if (a < dz) return 0f;
        return Mathf.Sign(v) * Mathf.Min(1f, (a - dz) / Mathf.Max(1e-4f, 1f - dz));
    }

    private void ReadInput()
    {
        rawThrottle = Mathf.Clamp01(Axis(throttleAct));
        rawBrake = Mathf.Clamp01(Axis(brakeAct));
        steerInput = Deadzone(Axis(steerAct), steerDeadzone);
        handbrakeInput = handbrakeAct != null && handbrakeAct.IsPressed();
        if (Pressed(parkingAct)) { parkingBrake = !parkingBrake; rb?.WakeUp(); }
        if (Pressed(gearboxModeAct)) { drivetrain.Gearbox.Auto = !drivetrain.Gearbox.Auto; rb?.WakeUp(); }
        if (Pressed(shiftUpAct)) shiftRequest = 1;
        if (Pressed(shiftDownAct)) shiftRequest = -1;
        if (Pressed(reverseAct)) reverseRequest = true;
        if (Pressed(transferAct)) transferRequest = true;
        if (Pressed(diffLockAct)) diffLockRequest = true;
        if (Pressed(centerLockAct)) centerLockRequest = true;
        if (Pressed(debugAct)) showDebug = !showDebug;
        if (Pressed(hudAct)) showHud = !showHud;
    }

    private bool AnyDriverInput() =>
        rawThrottle > 0.02f || rawBrake > 0.02f || Mathf.Abs(steerInput) > 0.02f || handbrakeInput
        || shiftRequest != 0 || reverseRequest || transferRequest || diffLockRequest || centerLockRequest;

    private void ClearOneShotInput()
    {
        shiftRequest = 0;
        reverseRequest = transferRequest = diffLockRequest = centerLockRequest = false;
    }

    // ─────────────────────────── Инициализация ───────────────────────────

    private void Start()
    {
        if (config == null) { Fail("config не назначен"); return; }
        if (centerOfMass == null) { Fail("centerOfMass не назначен"); return; }
        rb = GetComponent<Rigidbody>();
        tire = new TireRuntime(config.tire);
        legacySurface = SurfaceRuntime.Legacy(tire);
        ApplyScale(true);
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        rb.maxAngularVelocity = config.chassis.maxAngularVelocity;
        rb.linearDamping = config.chassis.linearDamping;
        rb.angularDamping = config.chassis.angularDamping;
        rb.centerOfMass = transform.InverseTransformPoint(centerOfMass.position);
        BuildWheels();
        if (states.Count == 0) { Fail("нет колёс с назначенным visual"); return; }
        IsolateProbes();
        BuildSteeringGeometry();
        BuildAxleBeams();
        BuildWheelScanGroups();

        // Реальная высота ЦМ над плоскостью контакта: среднее по нижним точкам колёс.
        Vector3 comWorld = rb.worldCenterOfMass;
        float avgWheelY = 0f;
        foreach (var s in states) avgWheelY += transform.TransformPoint(s.baseLocalPos).y - radius;
        avgWheelY /= Mathf.Max(1, states.Count);
        comHeight = Mathf.Max(0.1f, comWorld.y - avgWheelY);
        RolloverThresholdG = minTrack * scale / (2f * comHeight);

        drivetrain.Init(config.engine, config.transmission, axleList);

        float staticComp = rb.mass * 9.81f / Mathf.Max(1, states.Count) / Mathf.Max(1f, springK);
        if (travel - staticComp > stroke - 0.005f * scale)
            Debug.LogWarning(
                $"[Vehicle] '{name}': airborneDroopFraction {config.suspension.airborneDroopFraction:F2} мал " +
                "для массы/пружины — статическая поза ниже ограничителя отбоя. " +
                "Увеличьте долю, travel или springRate.", this);
    }

    private void Fail(string reason) { Debug.LogError($"[Vehicle] {reason} на '{name}'.", this); enabled = false; }

    private void ApplyScale(bool force)
    {
        float s = Mathf.Max(0.001f, transform.lossyScale.y);
        if (!force && Mathf.Abs(s - scale) < 1e-4f) return;
        scale = s;
        var ch = config.chassis; var su = config.suspension;
        radius = ch.wheelRadius * s;
        travel = su.travel * s;
        safetyOffset = su.safetyOffset * s;
        stroke = travel * Mathf.Clamp01(su.airborneDroopFraction);
        preloadComp = travel - stroke;
        wheelInertia = Mathf.Max(0.05f, 0.5f * ch.wheelMass * ch.wheelRadius * ch.wheelRadius);
        Vector3 ls = transform.lossyScale;
        if (Mathf.Abs(ls.x - ls.y) > 1e-3f || Mathf.Abs(ls.z - ls.y) > 1e-3f)
            Debug.LogWarning($"[Vehicle] '{name}': неравномерный масштаб {ls}, физика использует Y.", this);
        if (ch.scalePhysics && Mathf.Abs(s - 1f) > 1e-3f)
        {
            float s2 = s * s, s3 = s2 * s;
            springK = su.springRate * s;
            damperC = su.damperCompression * s2;
            damperR = su.damperRebound * s2;
            wheelInertia *= s2 * s3;
            torqueScale = s3;
            rb.mass = ch.mass * s3;
        }
        else
        {
            springK = su.springRate; damperC = su.damperCompression; damperR = su.damperRebound;
            torqueScale = 1f; rb.mass = ch.mass;
        }
    }

    private void BuildWheels()
    {
        states.Clear(); axlePairs.Clear(); axleList.Clear();
        frontCount = rearCount = 0;
        var axleMap = new Dictionary<int, DrivelineAxle>();
        var pairMap = new Dictionary<int, (int l, int r)>();
        Quaternion invRot = Quaternion.Inverse(transform.rotation);
        for (int i = 0; i < wheels.Count; i++)
        {
            var setup = wheels[i];
            if (setup?.visual == null) { Debug.LogWarning($"[Vehicle] '{name}': слот #{i} пуст.", this); continue; }
            var st = new WheelState { setup = setup };
            st.baseLocalPos = transform.InverseTransformPoint(setup.visual.position);
            st.baseLocalRot = invRot * setup.visual.rotation;
            // Стартовая поза — на ограничителе отбоя, единая точка для воздуха и контакта.
            st.extension = stroke / scale;
            st.isLeft = st.baseLocalPos.x < -0.001f;
            st.fwd = transform.forward;
            st.right = transform.right;
            st.dl = new DrivelineWheel
            {
                axle = setup.axleIndex,
                left = st.isLeft,
                driven = setup.isMotor,
                radius = radius,
                inertia = wheelInertia
            };
            CreateProbe(st, i);
            states.Add(st);
            int idx = states.Count - 1;
            if (setup.axleIndex == 0) frontCount++; else rearCount++;
            if (!axleMap.TryGetValue(setup.axleIndex, out var axle))
            {
                axle = new DrivelineAxle { index = setup.axleIndex, isFront = setup.axleIndex == 0 };
                axleMap[setup.axleIndex] = axle;
            }
            if (st.isLeft) axle.left = st.dl; else axle.right = st.dl;
            if (!pairMap.TryGetValue(setup.axleIndex, out var p)) p = (-1, -1);
            // Дубли колёс на одной стороне оси диагностируем явно.
            if (st.isLeft)
            {
                if (p.l >= 0)
                    Debug.LogError($"[Vehicle] '{name}': ось {setup.axleIndex} — дубль левого колеса " +
                                   $"(#{p.l} '{states[p.l].setup.name}' и #{idx} '{setup.name}').", this);
                else p.l = idx;
            }
            else
            {
                if (p.r >= 0)
                    Debug.LogError($"[Vehicle] '{name}': ось {setup.axleIndex} — дубль правого колеса " +
                                   $"(#{p.r} '{states[p.r].setup.name}' и #{idx} '{setup.name}').", this);
                else p.r = idx;
            }
            pairMap[setup.axleIndex] = p;
        }
        foreach (var kv in pairMap) if (kv.Value.l >= 0 && kv.Value.r >= 0) axlePairs.Add(kv.Value);
        foreach (var kv in axleMap)
            if (kv.Value.left == null || kv.Value.right == null)
                Debug.LogError($"[Vehicle] '{name}': ось {kv.Key} без пары колёс.", this);
        var keys = new List<int>(axleMap.Keys); keys.Sort();
        foreach (int k in keys)
            if (axleMap[k].left != null && axleMap[k].right != null) axleList.Add(axleMap[k]);
    }

    private void CreateProbe(WheelState st, int index)
    {
        var go = new GameObject($"{name}_Probe{index}");
        go.hideFlags = HideFlags.DontSave;
        go.layer = gameObject.layer;
        go.transform.position = ProbePark;
        st.probeBody = go.AddComponent<Rigidbody>();
        st.probeBody.isKinematic = true;
        st.probeBody.useGravity = false;
        st.probeBody.interpolation = RigidbodyInterpolation.None;
        st.probeBody.collisionDetectionMode = CollisionDetectionMode.Discrete;
        st.probeCollider = go.AddComponent<MeshCollider>();
        st.probeCollider.sharedMesh = GetProbeMesh(config.chassis.wheelRadius, config.chassis.wheelWidth);
        st.probeCollider.convex = true;
        st.probeCollider.isTrigger = false;
        if (config.chassis.wheelHardCollider) CreateHardCollider(st, index);
    }

    /// <summary>
    /// Сфера на ободе, дочерняя к кузову. Кузов получает удар колесом, а тонкая кромка
    /// не проскакивает между лучами. Трение нулевое: тягу дают только шины.
    /// </summary>
    private void CreateHardCollider(WheelState st, int index)
    {
        var go = new GameObject($"{name}_WheelCollider{index}");
        go.hideFlags = HideFlags.DontSave;
        go.layer = gameObject.layer;
        go.transform.SetParent(transform, false);
        go.transform.localPosition = st.baseLocalPos;
        var sc = go.AddComponent<SphereCollider>();
        sc.radius = HardColliderRadius();
        sc.sharedMaterial = GetHardColliderMaterial();
        st.hardCollider = sc;
    }

    private float HardColliderRadius()
    {
        float k = Mathf.Clamp(config.chassis.wheelHardColliderScale, 0.5f, 1f);
        return Mathf.Max(0.02f, config.chassis.wheelRadius * k);
    }

    private static PhysicsMaterial hardColliderMaterial;

    private static PhysicsMaterial GetHardColliderMaterial()
    {
        if (hardColliderMaterial) return hardColliderMaterial;
        hardColliderMaterial = new PhysicsMaterial("WheelHardCollider")
        {
            dynamicFriction = 0f,
            staticFriction = 0f,
            bounciness = 0f,
            frictionCombine = PhysicsMaterialCombine.Minimum,
            bounceCombine = PhysicsMaterialCombine.Minimum
        };
        hardColliderMaterial.hideFlags = HideFlags.DontSave;
        return hardColliderMaterial;
    }

    /// <summary>
    /// Ставит сферы в центры колёс. Вызывается после подвески, когда extension уже обновлён.
    /// </summary>
    private void UpdateHardColliders()
    {
        float want = HardColliderRadius();
        foreach (var w in states)
        {
            if (!w.hardCollider) continue;
            w.hardCollider.transform.localPosition = w.VisualLocal;
            if (!Mathf.Approximately(w.hardCollider.radius, want)) w.hardCollider.radius = want;
        }
    }

    private void IsolateProbes()
    {
        ownColliders.Clear();
        foreach (var c in GetComponentsInChildren<Collider>(true)) ownColliders.Add(c);
        foreach (var s in states)
        {
            if (s.probeCollider) ownColliders.Add(s.probeCollider);
            if (s.hardCollider) ownColliders.Add(s.hardCollider);
        }
        // Свои коллайдеры не сталкиваются между собой: кузов, пробники, твёрдые коллайдеры колёс.
        // С миром твёрдые коллайдеры сталкиваются — в этом и смысл.
        foreach (var s in states)
        {
            if (s.probeCollider)
                foreach (var c in ownColliders)
                    if (c && c != s.probeCollider) Physics.IgnoreCollision(s.probeCollider, c);
            if (s.hardCollider)
                foreach (var c in ownColliders)
                    if (c && c != s.hardCollider) Physics.IgnoreCollision(s.hardCollider, c);
        }
    }

    private static Mesh GetProbeMesh(float r, float w)
    {
        var key = (Mathf.RoundToInt(r * 1000f), Mathf.RoundToInt(w * 1000f));
        if (probeMeshes.TryGetValue(key, out var m) && m) return m;
        m = BuildCylinder(Mathf.Max(0.02f, r), Mathf.Max(0.02f, w));
        probeMeshes[key] = m;
        return m;
    }

    private static Mesh BuildCylinder(float r, float w)
    {
        const int N = 16;
        float hw = w * 0.5f;
        var v = new Vector3[2 * N + 2];
        for (int i = 0; i < N; i++)
        {
            float a = i * (2f * Mathf.PI / N);
            float y = Mathf.Cos(a) * r, z = Mathf.Sin(a) * r;
            v[i] = new Vector3(-hw, y, z);
            v[N + i] = new Vector3(hw, y, z);
        }
        v[2 * N] = new Vector3(-hw, 0f, 0f);
        v[2 * N + 1] = new Vector3(hw, 0f, 0f);
        var t = new int[N * 12];
        int k = 0;
        for (int i = 0; i < N; i++)
        {
            int j = (i + 1) % N;
            t[k++] = i; t[k++] = j; t[k++] = N + j;
            t[k++] = i; t[k++] = N + j; t[k++] = N + i;
            t[k++] = 2 * N; t[k++] = j; t[k++] = i;
            t[k++] = 2 * N + 1; t[k++] = N + i; t[k++] = N + j;
        }
        var mesh = new Mesh { name = "WheelProbe", vertices = v, triangles = t };
        mesh.RecalculateBounds();
        mesh.hideFlags = HideFlags.HideAndDontSave;
        return mesh;
    }

    private void BuildSteeringGeometry()
    {
        float zSum = 0f; int n = 0;
        foreach (var s in states)
            if (!s.setup.isSteering) { zSum += s.MountLocal.z; n++; }
        float zRef = n > 0 ? zSum / n : 0f;
        minTrack = float.MaxValue;
        foreach (var (l, r) in axlePairs)
        {
            var wl = states[l]; var wr = states[r];
            float axleZ = (wl.MountLocal.z + wr.MountLocal.z) * 0.5f;
            float half = Mathf.Abs(wl.baseLocalPos.x - wr.baseLocalPos.x) * 0.5f;
            float wb = Mathf.Abs(axleZ - zRef);
            bool ok = axleZ > zRef + 0.05f && half > 0.01f && wb > 0.05f;
            wl.ackValid = wr.ackValid = ok;
            wl.ackWheelbase = wr.ackWheelbase = wb;
            wl.ackHalfTrack = wr.ackHalfTrack = half;
            minTrack = Mathf.Min(minTrack, half * 2f);
        }
        if (minTrack == float.MaxValue) minTrack = 1.5f;
    }

    private void BuildAxleBeams()
    {
        axleBeams.Clear();
        foreach (var (l, r) in axlePairs)
        {
            var L = states[l]; var R = states[r];
            int idx = L.setup.axleIndex;
            axleBeams.Add(new AxleRuntime
            {
                index = idx,
                left = L,
                right = R,
                spec = config.suspension.ResolveAxle(idx),
                trackLocal = Mathf.Max(0.2f, Mathf.Abs(L.baseLocalPos.x - R.baseLocalPos.x))
            });
        }
        // Метка подвесок по всем осям (3+ осные машины), а не жёстко 0/1.
        var parts = new List<string>(axleBeams.Count);
        foreach (var ax in axleBeams) parts.Add(ShortType(ax.spec.type));
        suspLabel = parts.Count > 0 ? string.Join("/", parts) : "—";
    }

    private static string ShortType(SuspensionType t) => t switch
    {
        SuspensionType.SolidAxle => "SLD",
        SuspensionType.SemiIndependent => "SEMI",
        _ => "IND"
    };

    private void OnValidate()
    {
        combinedSlipCoupling = Mathf.Clamp(combinedSlipCoupling, 0.3f, 1f);
        frontLateralGrip = Mathf.Clamp(frontLateralGrip, 0.7f, 1.3f);
        rearLateralGrip = Mathf.Clamp(rearLateralGrip, 0.7f, 1.3f);
        rearSlipWindowScale = Mathf.Clamp(rearSlipWindowScale, 0.8f, 1.6f);
        slideLateralGripFloor = Mathf.Clamp(slideLateralGripFloor, 0.5f, 1f);
        for (int i = 0; i < wheels.Count; i++)
        {
            var w = wheels[i];
            if (w == null) continue;
            if (string.IsNullOrEmpty(w.name)) w.name = $"Wheel {i}";
            if (w.skidMarkPoint == null)
                Debug.LogWarning($"[Vehicle] '{name}': у колеса '{w.name}' не назначен skidMarkPoint — следы будут использовать contactPoint.", this);
        }
        // Автопоиск InputActionAsset убран: он фризит редактор. Назначай ассет вручную.
#if UNITY_EDITOR
        if (!inputActions)
            Debug.LogWarning($"[Vehicle] '{name}': inputActions не назначен. " +
                             "Перетащите InputActionAsset в инспекторе.", this);
#endif
    }

    // ─────────────────────────── Тик ───────────────────────────

    private void Update()
    {
        ReadInput();
        UpdateVisuals();
        TickHud();
    }

    private void UpdateVisuals()
    {
        if (!config) return;
        float dt = Time.deltaTime;
        foreach (var w in states)
        {
            w.spinDeg = Mathf.Repeat(w.spinDeg + w.shownOmega * Mathf.Rad2Deg * dt, 360f);
            var t = w.setup.visual;
            if (!t) continue;
            t.position = transform.TransformPoint(w.VisualLocal);
            // Вращаем вокруг реальной оси колеса из baseLocalRot.
            Vector3 axleAxisLocal = w.baseLocalRot * Vector3.right;
            Quaternion spin = Quaternion.AngleAxis(w.spinDeg, axleAxisLocal);
            t.rotation = transform.rotation
                         * Quaternion.Euler(0f, w.steerDeg, 0f)
                         * Quaternion.Euler(0f, 0f, w.camberDeg)
                         * spin
                         * w.baseLocalRot;
        }
        UpdateSkidMarkers();
    }

    private void UpdateSkidMarkers()
    {
        foreach (var w in states)
        {
            if (w.setup.skidMarkPoint == null) continue;
            Vector3 wheelBottom = transform.TransformPoint(w.VisualLocal);
            if (Physics.Raycast(wheelBottom, Vector3.down, out RaycastHit hit,
                stroke + safetyOffset + 0.5f, drivableLayers))
            {
                w.setup.skidMarkPoint.position = hit.point + hit.normal * 0.01f;
            }
            else if (w.grounded)
            {
                w.setup.skidMarkPoint.position = w.contactPoint + w.contactNormal * 0.01f;
            }
            else
            {
                w.setup.skidMarkPoint.position = wheelBottom;
            }
        }
    }

    private void FixedUpdate()
    {
        if (!rb || !config || tire == null) return;
        float dt = Time.fixedDeltaTime;
        ApplyScale(false);
        throttleInput = Mathf.MoveTowards(throttleInput, rawThrottle,
            (rawThrottle > throttleInput ? throttleRiseRate : throttleFallRate) * dt);
        brakeInput = Mathf.MoveTowards(brakeInput, rawBrake,
            (rawBrake > brakeInput ? brakeRiseRate : brakeFallRate) * dt);
        reversePedals = drivetrain.Gearbox.Auto && drivetrain.Gearbox.Gear < 0;
        effThrottle = reversePedals ? brakeInput : throttleInput;
        effBrake = reversePedals ? throttleInput : brakeInput;
        handbrakeLevel = Mathf.MoveTowards(handbrakeLevel, handbrakeInput ? 1f : 0f,
            dt / Mathf.Max(dt, config.brakes.handbrakeRampTime));
        UpdateSteering(dt);
        SurfaceGeometrySync.SyncIfDirty();
        RunSuspension(dt);
        UpdateHardColliders();
        UpdateBurnout(dt);
        RunAxleBeams();
        RunDrivetrain(dt);
        RunTires(dt);
        RunObstacleClimb();
        RunChassisForces();
        TickCache(dt);
        ClearOneShotInput();
    }

    /// <summary>
    /// Burnout: газ и тормоз вместе. На ведущих колёсах тормоз отпускается, боковое
    /// сцепление падает — колесо буксует. Выкл = уровень всегда 0, поведение как раньше.
    /// </summary>
    private void UpdateBurnout(float dt)
    {
        var ch = config.chassis;
        if (!ch.burnout) { burnoutLevel = 0f; return; }
        float th = Mathf.Clamp01(ch.burnoutThreshold);
        bool want = groundedCount > 0 && !reversePedals && !handbrakeInput
                    && effThrottle > th && effBrake > th;
        float target = want ? Mathf.Min(effThrottle, effBrake) : 0f;
        burnoutLevel = Mathf.MoveTowards(burnoutLevel, target, Mathf.Max(0.1f, ch.burnoutRampRate) * dt);
    }

    private void UpdateSteering(float dt)
    {
        var s = config.steering;
        float target = steerInput * s.maxAngle * s.speedFalloff.Evaluate(rb.linearVelocity.magnitude);
        steerAngle = Mathf.MoveTowards(steerAngle, target, s.steerRate * dt);
        float abs = Mathf.Abs(steerAngle);
        float sign = abs > 1e-4f ? Mathf.Sign(steerAngle) : 0f;
        float ack = Mathf.Clamp01(s.ackermann);
        foreach (var w in states)
        {
            if (!w.setup.isSteering || sign == 0f) { w.steerDeg = 0f; continue; }
            float angle = abs;
            if (ack > 0f && w.ackValid && abs > 0.5f)
            {
                float wb = s.wheelbaseOverride > 0f ? s.wheelbaseOverride : w.ackWheelbase * scale;
                float ht = s.trackOverride > 0f ? s.trackOverride * 0.5f : w.ackHalfTrack * scale;
                if (wb > 0.05f && ht > 0.01f)
                {
                    float R = wb / Mathf.Tan(abs * Mathf.Deg2Rad);
                    float inner = Mathf.Atan(wb / Mathf.Max(R - ht, 0.1f)) * Mathf.Rad2Deg;
                    float outer = Mathf.Atan(wb / (R + ht)) * Mathf.Rad2Deg;
                    bool isInner = sign > 0f ? !w.isLeft : w.isLeft;
                    angle = Mathf.Lerp(abs, isInner ? inner : outer, ack);
                }
            }
            w.steerDeg = sign * Mathf.Min(angle, AckMaxAngle);
        }
    }

    // ─────────────────────────── Подвеска ───────────────────────────

    /// <summary>
    /// Один скан колеса: контакт, нормаль, сжатие, скорость сжатия и покрытие.
    /// scanDt — время с прошлого скана этого колеса (при группах больше fixedDeltaTime).
    /// </summary>
    private void ScanWheelContact(WheelState w, float scanDt, Vector3 up, float scanDist, float rateAlpha)
    {
        var su = config.suspension;
        w.grounded = false; w.groundedRaw = false;
        w.load = 0f; w.suspensionForce = 0f;
        w.compression = 0f; w.compressionRaw = 0f; w.rateRaw = 0f;
        w.groundBody = null; w.groundVelocity = Vector3.zero;
        w.climbing = false; w.climbForce = Vector3.zero;
        w.surfaceResistance = 0f;
        Vector3 mountLocal = w.MountLocal;
        Vector3 origin = transform.TransformPoint(mountLocal + Vector3.up * su.safetyOffset);
        Quaternion rot = transform.rotation * Quaternion.Euler(0f, w.steerDeg, 0f);
        int count = Sweep(w, origin, rot, -up, scanDist);
        float best = float.MaxValue; RaycastHit bestHit = default;
        for (int i = 0; i < count; i++)
            if (hitBuffer[i].distance < best) { best = hitBuffer[i].distance; bestHit = hitBuffer[i]; }
        if (best < float.MaxValue && best - safetyOffset <= stroke)
        {
            float dist = Mathf.Max(0f, best - safetyOffset);
            w.compressionRaw = Mathf.Clamp(travel - dist, 0f, travel);
            w.groundedRaw = true;
            bool deep = best <= 1e-4f;
            w.contactPoint = deep ? transform.TransformPoint(mountLocal) : bestHit.point;
            w.contactNormal = deep || bestHit.normal.sqrMagnitude < 0.5f ? up : bestHit.normal;
            w.groundBody = bestHit.collider ? bestHit.collider.attachedRigidbody : null;
            if (w.groundBody && !w.groundBody.isKinematic)
                w.groundVelocity = w.groundBody.GetPointVelocity(w.contactPoint);
            float rate = 0f;
            if (w.wasGrounded) rate = (w.compressionRaw - w.prevCompression) / scanDt;
            Vector3 relVel = rb.GetPointVelocity(w.contactPoint) - w.groundVelocity;
            float align = Mathf.Max(Vector3.Dot(up, w.contactNormal), MinStrutAlignment);
            float exact = -Vector3.Dot(relVel, w.contactNormal) / align;
            float levelBlend = Mathf.InverseLerp(TiltedNormalY, LevelNormalY, w.contactNormal.y);
            rate = Mathf.Lerp(exact, w.wasGrounded ? rate : exact, levelBlend);
            rate = Mathf.Clamp(rate, -su.maxCompressionRate, su.maxCompressionRate);
            w.prevCompression = w.compressionRaw;
            w.wasGrounded = true;
            w.rateRaw = Mathf.Lerp(w.rateRaw, rate, rateAlpha);
            w.surf = ResolveSurface(bestHit.collider, w.contactPoint);
        }
        else
        {
            w.surf = DefaultContact();
            w.sinkage = Mathf.MoveTowards(w.sinkage, 0f, scanDt);
            w.wasGrounded = false; w.prevCompression = 0f; w.rateRaw = 0f;
        }
        w.compression = w.compressionRaw;
        w.compressionRate = w.rateRaw;
        w.grounded = w.groundedRaw;
    }

    /// <summary>
    /// Разложить колёса по группам скана. Колёса одной оси идут в одной группе:
    /// иначе баланс оси видит контакт разного возраста слева и справа.
    /// wheelScanGroups = 1 — все в группе 0, скан каждый FixedUpdate (как раньше).
    /// </summary>
    private void BuildWheelScanGroups()
    {
        int want = Mathf.Clamp(config.chassis.wheelScanGroups, 1, MaxWheelScanGroups);
        for (int i = 0; i < states.Count; i++) states[i].scanGroup = -1;
        scanGroup = -1;
        scanPrimed = false;

        if (want <= 1 || axleBeams.Count == 0)
        {
            for (int i = 0; i < states.Count; i++) states[i].scanGroup = 0;
            scanGroupCount = 1;
            return;
        }

        int next = 0;
        foreach (var ax in axleBeams)
        {
            ax.left.scanGroup = next;
            ax.right.scanGroup = next;
            next++;
        }
        for (int i = 0; i < states.Count; i++)
            if (states[i].scanGroup < 0) states[i].scanGroup = next++;

        // Групп не больше, чем нужно: пустых кадров без скана быть не должно.
        scanGroupCount = Mathf.Clamp(next, 1, want);
        for (int i = 0; i < states.Count; i++)
            states[i].scanGroup %= scanGroupCount;
    }

    private void RunSuspension(float dt)
    {
        var su = config.suspension;
        // Скан только до ограничителя отбоя: ниже колесо физически не дотягивается.
        float scan = stroke + safetyOffset + ScanMargin * scale;
        Vector3 up = transform.up;

        // Группы: по умолчанию 1 — скан всех колёс каждый FixedUpdate, как раньше.
        int groups = Mathf.Max(1, scanGroupCount);
        bool scanAll = groups <= 1 || !scanPrimed;
        float scanDt = scanAll ? dt : dt * groups;
        float scanAlpha = 1f - Mathf.Exp(-su.rateSmoothing * scanDt);
        if (!scanAll) scanGroup = (scanGroup + 1) % groups;

        for (int idx = 0; idx < states.Count; idx++)
        {
            var w = states[idx];
            // Эти поля всегда сбрасываются: их заполняют заново в этом кадре.
            w.load = 0f; w.suspensionForce = 0f;
            w.climbing = false; w.climbForce = Vector3.zero;
            w.surfaceResistance = 0f;
            if (scanAll || w.scanGroup == scanGroup)
                ScanWheelContact(w, scanDt, up, scan, scanAlpha);
            // Иначе остаётся контакт прошлого скана: силы считаются по нему.
        }
        scanPrimed = true;
        foreach (var ax in axleBeams) SolveAxleKinematics(ax);
        groundedCount = 0;
        foreach (var w in states)
        {
            if (w.grounded)
            {
                float soft = Mathf.Clamp01(w.surf.softness);
                float k = springK * w.setup.springScale * (1f - soft);
                float c = damperC * w.setup.damperScale * (1f + soft);
                float r = damperR * w.setup.damperScale * (1f + soft);

                // Ход от ограничителя отбоя (0 = стойка на упоре).
                float cStop = Mathf.Max(0f, w.compression - preloadComp);
                float x01 = Mathf.Clamp01(cStop / Mathf.Max(1e-4f, stroke));
                float prog = su.springProgression != null && su.springProgression.length > 0
                    ? Mathf.Max(0f, su.springProgression.Evaluate(x01)) : 1f;

                // Пружина с преднагрузкой ограничителя: на упоре сила не ноль, как у реального преднатяга.
                float spring = w.compression * k * prog;

                float bump = 0f, bumpDamp = 0f;
                float stopTravel = stroke * su.bumpStopFraction;
                if (stopTravel > 1e-4f && su.bumpStopRate > 0f)
                {
                    float pen = cStop - (stroke - stopTravel);
                    if (pen > 0f)
                    {
                        float t = Mathf.Clamp01(pen / stopTravel);
                        bump = su.bumpStopRate * w.setup.springScale * scale * pen
                               * Mathf.Pow(t, su.bumpStopExponent - 1f);
                        if (w.compressionRate > 0f)
                            bumpDamp = w.compressionRate * su.bumpStopDamping * w.setup.damperScale * t;
                    }
                }

                float elastic = spring + bump;
                float damp = bumpDamp;
                float absRate = Mathf.Abs(w.compressionRate);
                if (absRate > 1e-5f)
                {
                    float fade = Mathf.Clamp01((absRate - su.damperDeadzone * 0.25f)
                                               / Mathf.Max(1e-4f, su.damperDeadzone));
                    damp += w.compressionRate * (w.compressionRate > 0f ? c : r) * fade;
                }

                // Натяжение ограничителя отбоя: когда шасси тянет стойку вверх на упоре,
                // преднагрузка не идёт в кузов — иначе скачок силы и дребезг на отрыве.
                float stopTension = 0f;
                if (cStop < stroke * 0.02f && w.compressionRate < -StopRateDead)
                    stopTension = spring * Mathf.Clamp01((-w.compressionRate - StopRateDead) / StopRateRef);

                w.suspensionForce = Mathf.Clamp(elastic + damp - stopTension, 0f, elastic * su.loadDamperClamp);
                w.load = w.suspensionForce;
                w.loadSens = tire.LoadSensitivity(w.load / tire.referenceLoad);
                float upright = up.y;
                if (w.contactNormal.y < SteepNormalY)
                    upright = Mathf.Lerp(Vector3.Dot(up, w.contactNormal), up.y,
                        Mathf.Max(w.contactNormal.y, 0f) / SteepNormalY);
                Vector3 support = w.contactNormal * (w.suspensionForce * upright);
                AddBodyForce(support, w.contactPoint);
                if (w.groundBody && !w.groundBody.isKinematic)
                    w.groundBody.AddForceAtPosition(-support, w.contactPoint);
                groundedCount++;
            }
            else
            {
                w.suspensionForce = 0f; w.load = 0f; w.loadSens = 1f;
                w.compressionRate = 0f;
            }

            // Единый предел расширения: и в воздухе, и при контакте — одна точка отбоя.
            float maxExtLocal = stroke / scale;
            float targetExt = Mathf.Clamp((travel - w.compression) / scale, su.minExtension, maxExtLocal);
            w.extension = Mathf.MoveTowards(w.extension, targetExt, su.visualSmoothing * dt);
            if (Mathf.Abs(w.extension - targetExt) < su.snapThreshold) w.extension = targetExt;
            w.reboundLimited = w.extension >= maxExtLocal - 1e-4f;
        }
    }

    private void SolveAxleKinematics(AxleRuntime ax)
    {
        var L = ax.left; var R = ax.right;
        var spec = ax.spec;
        float track = ax.trackLocal * scale;
        ax.beamRollDeg = Mathf.Atan2(L.compression - R.compression, Mathf.Max(0.1f, track)) * Mathf.Rad2Deg;
        float camber = ax.beamRollDeg * spec.camberCoupling;
        L.camberDeg = camber;
        R.camberDeg = camber;
        ax.stopForce = 0f;
        ax.articulation01 = 0f;
        if (spec.maxArticulationAngle <= 0f)
        {
            ax.limitActive = false; ax.limitLatched = false;
            return;
        }
        float roll = Mathf.Abs(ax.beamRollDeg);
        float lim = spec.maxArticulationAngle;
        ax.articulation01 = Mathf.Clamp01(roll / lim);
        float hyst = lim * Mathf.Clamp01(spec.articulationHysteresis);
        if (ax.limitLatched) { if (roll < lim - hyst) ax.limitLatched = false; }
        else if (roll > lim) ax.limitLatched = true;
        ax.limitActive = ax.limitLatched;
        if (ax.limitActive)
        {
            float excessMeters = (roll - lim) * Mathf.Deg2Rad * track;
            float dir = Mathf.Sign(L.compression - R.compression);
            ax.stopForce = -dir * spec.articulationStopStiffness * excessMeters;
        }
    }

    private void RunAxleBeams()
    {
        var su = config.suspension;
        Vector3 up = transform.up;
        foreach (var ax in axleBeams)
        {
            ax.appliedCouple = 0f;
            var L = ax.left; var R = ax.right;
            var spec = ax.spec;
            float maxLoad = Mathf.Max(L.load, R.load);
            if (maxLoad <= 0f) continue;
            float track = ax.trackLocal * scale;

            float arbCompression = spec.antiRollOverride >= 0f
                ? spec.antiRollOverride
                : (spec.type == SuspensionType.Independent ? su.antiRollStiffness : 0f);
            float arbRebound = spec.arbRebound >= 0f ? spec.arbRebound : arbCompression;
            float roll = L.compression - R.compression;

            float arb;
            if (roll > 0f) arb = arbCompression;
            else arb = arbRebound;

            if (spec.arbProgression > 1.01f)
            {
                float absRoll = Mathf.Abs(roll);
                float rollFraction = Mathf.Clamp01(absRoll / Mathf.Max(1e-4f, stroke));
                float progressiveFactor = 1f + Mathf.Pow(rollFraction, spec.arbProgression - 1f) * 0.5f;
                arb *= progressiveFactor;
            }

            float torsion = spec.torsionStiffness / Mathf.Max(0.04f, track * track);
            float rollRate = (arb + torsion) * scale;
            float f = rollRate * roll + ax.stopForce;

            if (L.grounded && R.grounded && spec.articulationDamping > 0f)
                f += spec.articulationDamping * scale * (L.compressionRate - R.compressionRate);

            f = Mathf.Clamp(f, -maxLoad, maxLoad);
            if (Mathf.Abs(f) < 1e-3f) continue;

            ax.appliedCouple = f;
            L.load = Mathf.Max(0f, L.suspensionForce + f);
            R.load = Mathf.Max(0f, R.suspensionForce - f);
            L.loadSens = tire.LoadSensitivity(L.load / tire.referenceLoad);
            R.loadSens = tire.LoadSensitivity(R.load / tire.referenceLoad);
            AddBodyForce(up * f, transform.TransformPoint(L.VisualLocal));
            AddBodyForce(-up * f, transform.TransformPoint(R.VisualLocal));
        }
    }

    private int Sweep(WheelState w, Vector3 origin, Quaternion rot, Vector3 dir, float distance)
    {
        w.probeBody.position = origin;
        w.probeBody.rotation = rot;
        var raw = w.probeBody.SweepTestAll(dir, distance, QueryTriggerInteraction.Ignore);
        w.probeBody.position = ProbePark;
        hitBuffer.Clear();
        Vector3 dirN = dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.down;
        for (int i = 0; i < raw.Length; i++)
        {
            var h = raw[i];
            if (h.collider == null || h.distance < 0f) continue;
            if (ownColliders.Contains(h.collider)) continue;
            if ((drivableLayers.value & (1 << h.collider.gameObject.layer)) == 0) continue;
            if (h.distance <= 1e-5f)
            {
                h.distance = 0f;
                if (h.normal.sqrMagnitude < 0.5f) h.normal = -dirN;
                h.point = origin;
            }
            hitBuffer.Add(h);
        }
        return hitBuffer.Count;
    }

    // ─────────────────────────── Покрытия ───────────────────────────

    private SurfaceProperties GetSurface(Collider c)
    {
        if (!c) return null;
        if (surfaceCache.TryGetValue(c, out var s)) return s;
        s = c.GetComponentInParent<SurfaceProperties>();
        surfaceCache[c] = s;
        return s;
    }

    private TerrainSurfaceSampler GetTerrainSampler(Collider c)
    {
        if (!c) return null;
        if (terrainSamplers.TryGetValue(c, out var s)) return s;
        s = c.GetComponent<TerrainSurfaceSampler>();
        terrainSamplers[c] = s;
        return s;
    }

    private SurfaceContact DefaultContact() => fallbackSurface != null
        ? SurfaceContact.From(fallbackSurface)
        : SurfaceContact.Legacy(legacySurface, config.defaultSurfaceMu, config.tire.rollingResistance);

    private SurfaceContact ResolveSurface(Collider col, Vector3 worldPoint)
    {
        var s = DefaultContact();
        if (col)
        {
            var ts = GetTerrainSampler(col);
            bool fromTerrain = ts != null && ts.Sample(worldPoint, ref s);
            if (!fromTerrain)
            {
                var sp = GetSurface(col);
                if (sp && sp.surface != null) s = SurfaceContact.From(sp.surface);
            }
        }
        SurfaceZone.Apply(worldPoint, ref s);
        if (s.rt == null) s.rt = legacySurface;
        return s;
    }

    private void TickCache(float dt)
    {
        cacheTimer += dt;
        if (cacheTimer < CacheTtl) return;
        cacheTimer = 0f;
        deadKeys.Clear();
        foreach (var kv in surfaceCache) if (kv.Key == null) deadKeys.Add(kv.Key);
        for (int i = 0; i < deadKeys.Count; i++) surfaceCache.Remove(deadKeys[i]);
        deadKeys.Clear();
        foreach (var kv in terrainSamplers) if (kv.Key == null) deadKeys.Add(kv.Key);
        for (int i = 0; i < deadKeys.Count; i++) terrainSamplers.Remove(deadKeys[i]);
    }

    // ─────────────────────────── Привод ───────────────────────────

    private void RunDrivetrain(float dt)
    {
        var ch = config.chassis;
        var tr = config.transmission;
        float drag = ch.drivelineDragTorque * torqueScale;

        float hubCap = tr.maxClutchTorque * drivetrain.Gearbox.Clutch
                       * Mathf.Abs(drivetrain.TotalRatio) * tr.efficiency * torqueScale;
        float standCap = wheelInertia * ch.airborneReactionAccel * torqueScale;

        bool anyWheelGrounded = false;
        foreach (var w in states)
        {
            if (w.grounded && w.load > 0f) { anyWheelGrounded = true; break; }
        }

        foreach (var w in states)
        {
            var d = w.dl;
            d.omega = w.omega; d.radius = radius; d.inertia = wheelInertia;
            d.grounded = w.grounded;
            d.ownSpin = w.mode == WheelMode.Spinning || !w.grounded;
            d.frictionLimit = w.muPeak * w.surf.lonMult * w.load;
            d.surfaceMu = w.surf.mu;
            d.inertiaCap = d.ownSpin ? hubCap : standCap;
            d.dragTorque = drag;
            // ПАТЧ: в воздухе EDL не должен влиять на ReactionCap, иначе возникает автоколебание.
            d.edlBrakeTorque = w.grounded ? w.edlBrake : 0f;
        }

        drivetrain.Step(new DrivetrainInput
        {
            dt = dt,
            effThrottle = effThrottle,
            rawThrottle = rawThrottle,
            rawBrake = rawBrake,
            fwdSpeed = Vector3.Dot(rb.linearVelocity, transform.forward),
            speedMs = rb.linearVelocity.magnitude,
            wheelRadius = radius,
            torqueScale = torqueScale,
            shiftRequest = shiftRequest,
            reverseRequest = reverseRequest,
            transferRequest = transferRequest,
            diffLockRequest = diffLockRequest,
            centerLockRequest = centerLockRequest,
            anyWheelGrounded = anyWheelGrounded
        });

        drivenTorqueSum = 0f;
        foreach (var w in states)
            if (w.dl.driven) drivenTorqueSum += Mathf.Abs(w.dl.driveTorque + w.dl.couplingTorque);
    }

    private bool IsHandbrakeAxle(WheelState w) => config.brakes.handbrakeAxle switch
    {
        VehicleConfig.BrakeSpec.HandbrakeAxleMode.Front => w.setup.axleIndex == 0,
        VehicleConfig.BrakeSpec.HandbrakeAxleMode.All => true,
        _ => w.setup.axleIndex > 0
    };

    private float BrakeShare(WheelState w) => w.setup.axleIndex == 0
        ? config.brakes.frontBias / Mathf.Max(1, frontCount)
        : (1f - config.brakes.frontBias) / Mathf.Max(1, rearCount);

    // ─────────────────────────── Шины ───────────────────────────

    private float LateralGripWithSlideFloor(SurfaceRuntime rt, float xNorm, float latMult)
    {
        float g = rt.Lat(xNorm);
        float past = Mathf.InverseLerp(1f, 1f + SlideFloorWindow, xNorm);
        return Mathf.Lerp(g, Mathf.Max(g, slideLateralGripFloor), past) * latMult;
    }

    private void RunTires(float dt)
    {
        var br = config.brakes;
        var assist = config.assists;
        float tc = Mathf.Clamp01(assist.tractionControl);
        float noiseTime = Time.fixedTime;

        foreach (var w in states)
        {
            float driveTorque = w.dl.driveTorque + w.dl.couplingTorque;
            float footBrake = effBrake * br.maxTorque * torqueScale * BrakeShare(w);
            // Burnout: на ведущих колёсах тормоз отпускается, колесо раскручивается.
            if (burnoutLevel > 0f && w.dl.driven) footBrake *= 1f - burnoutLevel;
            bool hbAxle = IsHandbrakeAxle(w);
            float handbrake = hbAxle ? handbrakeLevel * br.handbrakeTorque * torqueScale : 0f;
            if (hbAxle && parkingBrake) handbrake = Mathf.Max(handbrake, br.parkingTorque * torqueScale);
            w.handbrakeApplied = hbAxle && handbrake > 1f;
            w.handbrakeTorque = handbrake;

            if (w.grounded && w.load > 0f)
            {
                Vector3 pointVel = rb.GetPointVelocity(w.contactPoint) - w.groundVelocity;
                Quaternion steerRot = transform.rotation * Quaternion.Euler(0f, w.steerDeg, 0f);
                Vector3 fwd = Vector3.ProjectOnPlane(steerRot * Vector3.forward, w.contactNormal);
                if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.ProjectOnPlane(transform.forward, w.contactNormal);
                w.fwd = fwd.normalized;
                w.right = Vector3.Cross(w.contactNormal, w.fwd).normalized;
                w.vLong = Vector3.Dot(pointVel, w.fwd);
                w.vLat = Vector3.Dot(pointVel, w.right);
                w.contactSpeed = Mathf.Sqrt(w.vLong * w.vLong + w.vLat * w.vLat);
            }
            else
            {
                w.fwd = transform.forward; w.right = transform.right;
                w.vLong = 0f; w.vLat = 0f; w.contactSpeed = 0f;
            }

            float absV = Mathf.Abs(w.vLong);
            float denom = Mathf.Max(absV, tire.slipSpeedFloor);
            w.slipSpeed = w.omega * radius - w.vLong;
            w.kappa = w.grounded ? Mathf.Clamp(w.slipSpeed / denom, -1f, 1f)
                                 : Mathf.Clamp(Mathf.Sign(w.slipSpeed), -1f, 1f);
            w.alphaDeg = w.grounded
                ? Mathf.Atan2(Mathf.Abs(w.vLat), absV + tire.slipSpeedFloor) * Mathf.Rad2Deg : 0f;

            var sc = w.surf;
            float peakK = sc.PeakLon;

            if (w.grounded && sc.maxSink > 0f)
            {
                float speedFade = 1f / (1f + absV / Mathf.Max(0.5f, sc.sinkFade));
                float rest = Mathf.Lerp(sc.restSink, 1f, Mathf.Clamp01(absV / Mathf.Max(0.5f, sc.sinkFade)));
                float dig = 1f + sc.slipDig * Mathf.Clamp01(Mathf.Abs(w.kappa));
                float target = Mathf.Clamp(sc.maxSink * speedFade * rest * dig, 0f, sc.maxSink * sc.restSink);
                w.sinkage = Mathf.Lerp(w.sinkage, target, 1f - Mathf.Exp(-sc.sinkResp * dt));
            }
            else w.sinkage = Mathf.MoveTowards(w.sinkage, 0f, dt);

            if (sc.packF > 0f && w.grounded && w.dl.driven && Mathf.Abs(w.kappa) > peakK)
                w.mudPack = Mathf.MoveTowards(w.mudPack, 1f, dt / Mathf.Max(0.2f, sc.packBuild));
            else
                w.mudPack = Mathf.MoveTowards(w.mudPack, 0f, dt / Mathf.Max(0.2f, sc.packRec));

            if (sc.nAmp > 0f && w.grounded)
            {
                float nx = w.contactPoint.x * sc.nScale + noiseTime * sc.nSpeed;
                float nz = w.contactPoint.z * sc.nScale + NoiseOffset - noiseTime * sc.nSpeed;
                w.muNoise = 1f + sc.nAmp * (Mathf.PerlinNoise(nx, nz) * 2f - 1f);
            }
            else w.muNoise = 1f;

            w.muPeak = Mathf.Max(0.02f, sc.mu * w.loadSens * w.muNoise * (1f - w.mudPack * sc.packF));
            float peakTorque = w.muPeak * sc.lonMult * w.load * radius;

            if (tc > 0f && w.grounded && w.load > 1f)
            {
                float tcCap = peakTorque * Mathf.Lerp(tire.spinOverload, 1f, tc);
                if (Mathf.Abs(driveTorque) > tcCap) driveTorque = Mathf.Sign(driveTorque) * tcCap;
            }

            bool handbrakeDominant = handbrake > footBrake + 1f;
            w.absActive = false; w.absWithinPeak = false;
            if (assist.abs > 0f && w.grounded && w.load > 1f && !handbrakeDominant && footBrake > 1f)
            {
                float latUse = Mathf.Clamp01(Mathf.Abs(w.prevGy) / Mathf.Max(1e-3f, sc.latMult));
                float share = Mathf.Max(Mathf.Sqrt(Mathf.Max(0f, 1f - latUse * latUse)), assist.minCorneringBrakeShare);
                float rearWeight = w.setup.axleIndex > 0 ? assist.abs : 0f;
                float limit = peakTorque * Mathf.Lerp(1f, share, rearWeight);
                float limited = Mathf.Lerp(footBrake, Mathf.Min(footBrake, limit), assist.abs);
                w.absActive = limited < footBrake - 1e-3f && absV >= br.holdSpeed;
                w.absWithinPeak = limited <= limit + 1e-3f;
                footBrake = limited;
                if (w.absActive && driveTorque * w.vLong < 0f) driveTorque = Mathf.Lerp(driveTorque, 0f, assist.abs);
            }

            w.brakeTorque = Mathf.Max(footBrake, handbrake);
            w.driveTorque = driveTorque;

            if (!w.grounded || w.load <= 0f)
            {
                w.mode = WheelMode.Spinning;
                w.displayKappa = w.kappa;
                continue;
            }

            float absDrive = Mathf.Abs(driveTorque);
            bool brakeOverGrip = w.brakeTorque > tire.spinOverload * peakTorque;
            bool lockedWheel = w.brakeTorque > 1f && w.brakeTorque > absDrive
                               && !w.absWithinPeak
                               && (Mathf.Abs(w.omega) < 0.05f || brakeOverGrip);
            bool overload = absDrive > tire.spinOverload * peakTorque;
            bool wasLoose = w.mode == WheelMode.Spinning && w.dl.driven;
            bool stillLoose = wasLoose
                && Mathf.Abs(w.slipSpeed) > Mathf.Max(peakK * absV, tire.minSpinSpeed);
            bool spinning = !lockedWheel && (overload || stillLoose);

            w.mode = lockedWheel ? WheelMode.Locked
                : spinning ? WheelMode.Spinning
                : WheelMode.Rolling;
        }

        foreach (var w in states)
        {
            var sc = w.surf;
            float muPeak = w.muPeak;
            float inertiaEff = wheelInertia + (w.dl.driven ? DrivelineInertia(w) : 0f);
            var ch = config.chassis;

            if (!w.grounded || w.load <= 0f)
            {
                w.gx = w.gy = 0f; w.frictionUsage = 0f; w.surfaceResistance = 0f;
                w.speedLatFactor = 1f;
                // ПАТЧ: EDL в воздухе отключён. Он не имеет физического смысла без сцепления
                // и вызывает автоколебания при подаче в ReactionCap дифференциала.
                w.edlActive = false;
                w.edlBrake = 0f;
                w.omega += w.driveTorque / inertiaEff * dt;
                w.omega = Mathf.MoveTowards(w.omega, 0f, ch.airborneDragTorque / inertiaEff * dt);
                w.omega = Mathf.MoveTowards(w.omega, 0f, w.brakeTorque / inertiaEff * dt);
                w.omega = Mathf.Clamp(w.omega, -ch.freeSpinOmegaMax, ch.freeSpinOmegaMax);
                w.shownOmega = w.omega;
                continue;
            }

            float absV = Mathf.Abs(w.vLong);
            float alphaRad = w.alphaDeg * Mathf.Deg2Rad;
            float peakK = sc.PeakLon;
            float slipWindow = w.setup.axleIndex == 0 ? 1f : rearSlipWindowScale;
            float peakA = sc.PeakLat * slipWindow;
            float tanPeakA = Mathf.Tan(Mathf.Min(peakA * Mathf.Deg2Rad, MaxCombinedAlpha));
            float lonMult = sc.lonMult;
            float axleLat = w.setup.axleIndex == 0 ? frontLateralGrip : rearLateralGrip;

            float speedLatFactor = config.tire.lateralSpeedFalloff.Evaluate(w.contactSpeed);
            w.speedLatFactor = speedLatFactor;
            float latMult = sc.latMult * axleLat * speedLatFactor;
            // Burnout: ведущее колесо теряет боковое сцепление и уходит в скольжение.
            if (burnoutLevel > 0f && w.dl.driven)
                latMult *= 1f - burnoutLevel * Mathf.Clamp01(config.chassis.burnoutLateralLoss);

            float baseForce = Mathf.Max(1e-3f, muPeak * w.load);
            float peakForce = baseForce * lonMult;
            float targetX, targetY;

            if (w.mode == WheelMode.Rolling)
            {
                float signV = 0f;
                if (Mathf.Abs(w.omega) > 0.01f) signV = Mathf.Sign(w.omega);
                else if (Mathf.Abs(w.vLong) > 0.01f) signV = Mathf.Sign(w.vLong);
                float net = w.driveTorque - w.brakeTorque * signV - sc.spinVisc * w.sinkage * w.omega;
                float fReq = net / Mathf.Max(0.01f, radius);
                float fUse = Mathf.Clamp(fReq, -peakForce, peakForce);
                targetX = fUse / baseForce;
                targetY = LateralGripWithSlideFloor(sc.rt, w.alphaDeg / peakA, latMult) * -Mathf.Sign(w.vLat);
                float slipN = sc.rt.InvLon(Mathf.Clamp01(Mathf.Abs(fUse) / peakForce));
                float slip = Mathf.Clamp(slipN, 0f, 1f) * peakK * Mathf.Sign(fUse);
                w.omega = (w.vLong + slip * Mathf.Max(absV, tire.slipSpeedFloor)) / radius;
                w.displayKappa = slip;
            }
            else
            {
                float lonSlip = w.mode == WheelMode.Spinning && absV > 0.01f
                    ? Mathf.Abs(w.slipSpeed) / Mathf.Max(absV, tire.slipSpeedFloor)
                    : Mathf.Abs(w.kappa);
                float latSlip = Mathf.Tan(Mathf.Min(alphaRad, MaxCombinedAlpha));
                float cL = combinedSlipCoupling * lonSlip;
                float s = Mathf.Sqrt(cL * cL + latSlip * latSlip);
                if (s < 1e-6f) { targetX = 0f; targetY = 0f; }
                else
                {
                    float rho = Mathf.Sqrt(Sqr(cL / Mathf.Max(1e-4f, peakK))
                                         + Sqr(latSlip / Mathf.Max(1e-4f, tanPeakA)));
                    float gLon = sc.rt.Lon(rho) * lonMult;
                    float alphaEffNorm = Mathf.Atan(rho * tanPeakA) * Mathf.Rad2Deg / peakA;
                    float gLat = LateralGripWithSlideFloor(sc.rt, alphaEffNorm, latMult);
                    targetX = gLon * (cL / s) * Mathf.Sign(w.slipSpeed);
                    targetY = gLat * (latSlip / s) * -Mathf.Sign(w.vLat);
                }
                w.displayKappa = w.kappa;
            }

            {
                float motionBlend = Mathf.Clamp01(w.contactSpeed / tire.relaxMotionSpeed);
                float axSlip = Mathf.Abs(w.slipSpeed) * dt / tire.relaxLon;
                float aySlip = Mathf.Abs(w.vLat) * dt / tire.relaxLat;
                float fast = dt * tire.relaxMotionRate;
                float ax = Mathf.Clamp01(Mathf.Lerp(axSlip, Mathf.Max(axSlip, fast), motionBlend));
                float ay = Mathf.Clamp01(Mathf.Lerp(aySlip, Mathf.Max(aySlip, fast), motionBlend));
                w.gx = Mathf.Lerp(w.gx, targetX, ax);
                w.gy = Mathf.Lerp(w.gy, targetY, ay);
            }

            w.prevGy = w.gy;
            float invLon = 1f / Mathf.Max(0.05f, lonMult);
            float invLat = 1f / Mathf.Max(0.05f, latMult);
            float c = Mathf.Sqrt(Sqr(w.gx * invLon) + Sqr(w.gy * invLat));
            w.frictionUsage = Mathf.Clamp01(c);
            if (c > 1f) { w.gx /= c; w.gy /= c; }

            float fade = Mathf.Clamp(w.vLong / Mathf.Max(0.02f, config.tire.rollingFadeSpeed), -1f, 1f);
            float crr = sc.crr + sc.sinkRes * w.sinkage;
            if (w.dl.windup) crr += config.transmission.windupResistance;
            float roll = -crr * w.load * fade;
            if (sc.visc > 0f)
            {
                float visc = Mathf.Clamp(-sc.visc * w.vLong, -sc.viscLimit, sc.viscLimit);
                roll += visc * w.load * fade;
            }
            w.surfaceResistance = roll;

            Vector3 force = w.fwd * (w.gx * muPeak * w.load + roll)
                            + w.right * (w.gy * muPeak * w.load);
            AddBodyForce(force, w.contactPoint);
            if (w.groundBody && !w.groundBody.isKinematic)
                w.groundBody.AddForceAtPosition(-force, w.contactPoint);

            float spinBrake = 0f;
            w.edlActive = false;
            if (assist.tractionBrake > 0f && w.mode == WheelMode.Spinning && w.dl.driven)
            {
                float excess = Mathf.Abs(w.slipSpeed) - peakK * absV;
                if (excess > EdlMinExcess)
                {
                    spinBrake = assist.tractionBrakeTorque * torqueScale * assist.tractionBrake
                                * Mathf.Clamp01(excess / 3f);
                    w.edlActive = spinBrake > 1f;
                }
            }
            w.edlBrake = spinBrake;

            if (w.mode == WheelMode.Spinning)
            {
                float reaction = w.gx * muPeak * w.load * radius;
                float fluidDrag = sc.spinVisc * w.sinkage * w.omega;
                w.omega += (w.driveTorque - reaction - fluidDrag) / inertiaEff * dt;
                if (spinBrake > 0f)
                    w.omega = Mathf.MoveTowards(w.omega, w.vLong / radius, spinBrake / inertiaEff * dt);
                w.omega = Mathf.MoveTowards(w.omega, 0f, w.brakeTorque / inertiaEff * dt);
            }
            else if (w.mode == WheelMode.Locked)
            {
                w.omega += w.driveTorque / inertiaEff * dt;
                w.omega = Mathf.MoveTowards(w.omega, 0f, w.brakeTorque / inertiaEff * dt);
            }

            w.omega = Mathf.Clamp(w.omega, -ch.freeSpinOmegaMax, ch.freeSpinOmegaMax);
            w.shownOmega = w.omega;
        }

        SolveLockedAxles();
    }

    private void RunObstacleClimb()
    {
        var ch = config.chassis;
        if (ch.obstacleClimb <= 0f) return;
        Vector3 up = transform.up;
        float reach = radius * ch.climbProbeReach;
        float maxHeight = radius * ch.climbMaxHeightFraction;
        foreach (var w in states)
        {
            if (!w.grounded || w.load <= 0f) continue;
            float drive = w.driveTorque;
            if (Mathf.Abs(drive) < 5f) continue;
            if (w.mode == WheelMode.Locked) continue;
            Vector3 center = transform.TransformPoint(w.VisualLocal);
            Vector3 flatFwd = Vector3.ProjectOnPlane(w.fwd, up);
            if (flatFwd.sqrMagnitude < 1e-6f) continue;
            Vector3 dir = flatFwd.normalized * Mathf.Sign(drive);
            Quaternion rot = transform.rotation * Quaternion.Euler(0f, w.steerDeg, 0f);
            int n = Sweep(w, center, rot, dir, reach);
            float bestD = float.MaxValue; RaycastHit wall = default;
            for (int i = 0; i < n; i++)
                if (hitBuffer[i].distance < bestD) { bestD = hitBuffer[i].distance; wall = hitBuffer[i]; }
            if (bestD >= float.MaxValue) continue;
            Vector3 overTop = center + dir * (bestD + radius * 0.35f) + up * radius;
            int m = Sweep(w, overTop, rot, -up, radius * 2f);
            float topD = float.MaxValue; RaycastHit top = default;
            for (int i = 0; i < m; i++)
                if (hitBuffer[i].distance < topD) { topD = hitBuffer[i].distance; top = hitBuffer[i]; }
            if (topD >= float.MaxValue) continue;
            float height = top.point.y - w.contactPoint.y;
            if (height <= 0.01f || height > maxHeight) continue;
            Vector3 edge = new Vector3(wall.point.x, top.point.y, wall.point.z);
            Vector3 toCenter = center - edge;
            Vector3 axleAxis = rot * Vector3.right;
            toCenter -= axleAxis * Vector3.Dot(toCenter, axleAxis);
            if (toCenter.sqrMagnitude < 1e-6f) continue;
            Vector3 nrm = toCenter.normalized;
            if (nrm.y < ch.climbMinNormalY) continue;
            float muFz = w.muPeak * w.load;
            float budget = Mathf.Min(Mathf.Abs(drive) / Mathf.Max(0.01f, radius), muFz);
            float mag = budget * ch.obstacleClimb;
            w.climbForce = nrm * mag;
            w.climbing = mag > 1f;
            AddBodyForce(w.climbForce, center);
            var gb = w.groundBody;
            if (gb && !gb.isKinematic) gb.AddForceAtPosition(-w.climbForce, center);
        }
    }

    private static float Sqr(float x) => x * x;

    private float DrivelineInertia(WheelState w)
    {
        if (!w.dl.driven) return 0f;
        float total = drivetrain.DrivelineInertiaAtWheel;
        // В воздухе ведущее колесо не тащит привод целиком: сцепление пробуксовывает,
        // остаётся лишь доля сопротивления (airborneDrivelineInertia). На грунте — полная цепь.
        // ПАТЧ: воздушный фактор удалён, так как DrivetrainSystem уже учитывает Clutch
        // при расчёте DrivelineInertiaAtWheel. Двойное урезание вызывало мгновенный стоп.
        foreach (var a in axleList)
        {
            if (a.index != w.setup.axleIndex) continue;
            bool both = a.left.ownSpin && a.right.ownSpin;
            return total * (both ? 0.5f : 0.25f);
        }
        return total * 0.25f;
    }

    /// <summary>
    /// Жёсткое усреднение ω при заблокированном диффе и обоих Spinning — для численной
    /// стабильности. Ограничение оси слабейшим колесом возникает из баланса реакции на отсечке.
    /// </summary>
    private void SolveLockedAxles()
    {
        foreach (var a in axleList)
        {
            if (!a.left.diffLocked) continue;
            WheelState wl = null, wr = null;
            foreach (var s in states)
            {
                if (s.setup.axleIndex != a.index) continue;
                if (s.isLeft) wl = s; else wr = s;
            }
            if (wl == null || wr == null) continue;
            if (wl.mode != WheelMode.Spinning && wr.mode != WheelMode.Spinning) continue;
            float avg = (wl.omega + wr.omega) * 0.5f;
            wl.omega = avg; wr.omega = avg;
            wl.mode = wr.mode = WheelMode.Spinning;
        }
    }

    // ─────────────────────────── Применение сил ───────────────────────────

    /// <summary>
    /// Приложить силу к кузову в точке контакта.
    /// accelerationForces = false: ForceMode.Force, как раньше.
    /// accelerationForces = true: сила делится на массу и идёт в ForceMode.Acceleration.
    /// Результат совпадает: F/m в Acceleration даёт то же ускорение, что F в Force.
    /// Силы реакции на чужое тело (groundBody) остаются в Ньютонах — там своя масса.
    /// </summary>
    private void AddBodyForce(Vector3 force, Vector3 point)
    {
        if (config != null && config.chassis.accelerationForces)
        {
            float m = rb.mass;
            if (m > 1e-4f)
                rb.AddForceAtPosition(force / m, point, ForceMode.Acceleration);
            return;
        }
        rb.AddForceAtPosition(force, point);
    }

    private void RunChassisForces()
    {
        Vector3 v = rb.linearVelocity;
        float speed = v.magnitude;
        if (speed < 0.01f) return;
        var ch = config.chassis;

        float drag = 0.5f * ch.airDensity * ch.dragArea * scale * scale;
        AddBodyForce(-v * (drag * speed), rb.worldCenterOfMass);

        if (ch.downforceArea > 0f)
        {
            float downforce = 0.5f * ch.airDensity * ch.downforceArea * scale * scale * speed * speed;
            float frontForce = downforce * ch.downforceFrontBias;
            float rearForce = downforce * (1f - ch.downforceFrontBias);
            Vector3 frontPos = Vector3.zero, rearPos = Vector3.zero;
            int fc = 0, rc = 0;
            foreach (var w in states)
            {
                if (!w.grounded) continue;
                if (w.setup.axleIndex == 0) { frontPos += w.contactPoint; fc++; }
                else { rearPos += w.contactPoint; rc++; }
            }
            if (fc > 0) frontPos /= fc; else frontPos = rb.worldCenterOfMass;
            if (rc > 0) rearPos /= rc; else rearPos = rb.worldCenterOfMass;
            AddBodyForce(Vector3.down * frontForce, frontPos);
            AddBodyForce(Vector3.down * rearForce, rearPos);
        }
    }

    // ─────────────────────────── Отладка ───────────────────────────

    private void OnRenderObject()
    {
        if (!ShowDebug || !config || !rb || tire == null) return;
        var cam = Camera.current;
        if (cam == null || (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView)) return;
        if (!EnsureLineMaterial()) return;
        GL.PushMatrix();
        lineMaterial.SetPass(0);
        GL.Begin(GL.LINES);
        Vector3 com = rb.worldCenterOfMass;
        GL.Color(drivetrain.Redline ? Color.red : Color.cyan);
        WireSphere(com, 0.1f);
        float refLoad = Mathf.Max(1f, tire.referenceLoad);

        foreach (var w in states)
        {
            Vector3 mount = transform.TransformPoint(w.MountLocal);
            Vector3 wheelPos = transform.TransformPoint(w.VisualLocal);
            float c01 = Mathf.Clamp01((w.compression - preloadComp) / Mathf.Max(0.001f, stroke));
            Color strut = Color.Lerp(Color.blue, Color.green, c01);
            if (c01 > 0.8f) strut = Color.Lerp(Color.green, Color.red, (c01 - 0.8f) * 5f);
            if (w.reboundLimited) strut = new Color(0.2f, 0.7f, 1f);
            GL.Color(Color.white); WireSphere(mount, 0.04f);
            GL.Color(strut); GL.Vertex(mount); GL.Vertex(wheelPos);

            if (w.reboundLimited)
            {
                Vector3 stop = transform.TransformPoint(w.MountLocal - Vector3.up * (stroke / scale));
                GL.Color(new Color(0.2f, 0.7f, 1f));
                GL.Vertex(stop - transform.right * 0.09f);
                GL.Vertex(stop + transform.right * 0.09f);
            }

            if (w.setup.isSteering)
            {
                Vector3 h = transform.rotation * Quaternion.Euler(0f, w.steerDeg, 0f) * Vector3.forward;
                GL.Color(new Color(1f, 0.85f, 0.2f));
                GL.Vertex(wheelPos); GL.Vertex(wheelPos + h * (radius * 1.8f));
            }

            if (w.climbing)
            {
                GL.Color(new Color(0.4f, 1f, 0.4f));
                GL.Vertex(wheelPos);
                GL.Vertex(wheelPos + w.climbForce * (debugForceScale / refLoad));
            }

            if (!w.grounded) continue;

            Color surfCol = w.surf.color;
            if (w.speedLatFactor < 0.98f)
                surfCol = Color.Lerp(surfCol, new Color(1f, 0.6f, 0.2f),
                    Mathf.Clamp01((1f - w.speedLatFactor) * 2.5f));
            GL.Color(surfCol); WireSphere(w.contactPoint, 0.05f);

            float l01 = w.load / refLoad;
            GL.Color(Color.Lerp(Color.green, Color.red, Mathf.Clamp01(l01 * 0.5f)));
            GL.Vertex(w.contactPoint);
            GL.Vertex(w.contactPoint + w.contactNormal * (l01 * debugLoadScale));

            GL.Color(w.frictionUsage > 0.95f ? Color.red : Color.yellow);
            Vector3 f = w.fwd * (w.gx * w.muPeak * w.load) + w.right * (w.gy * w.muPeak * w.load);
            GL.Vertex(w.contactPoint);
            GL.Vertex(w.contactPoint + f * (debugForceScale / refLoad));

            GL.Color(Color.Lerp(Color.green, Color.red, w.frictionUsage));
            Circle(w.contactPoint, w.contactNormal, w.muPeak * w.load * debugForceScale / refLoad);

            Color modeColor = w.mode switch
            {
                WheelMode.Locked => w.handbrakeTorque > 1f ? new Color(1f, 0.5f, 0f) : Color.red,
                WheelMode.Spinning => new Color(1f, 0.4f, 0f),
                _ => Color.white
            };
            GL.Color(modeColor);
            Circle(w.contactPoint + w.contactNormal * 0.03f, w.contactNormal, radius * 0.7f);

            if (w.sinkage > 0.001f)
            {
                GL.Color(new Color(0.45f, 0.3f, 0.15f));
                Vector3 sinkEnd = w.contactPoint - Vector3.up * (w.sinkage * debugSinkageScale);
                GL.Vertex(w.contactPoint); GL.Vertex(sinkEnd);
                Circle(sinkEnd, Vector3.up, radius * 0.4f);
            }

            if (w.mudPack > 0.02f)
            {
                GL.Color(new Color(0.6f, 0.3f, 0.6f));
                Circle(w.contactPoint + w.contactNormal * 0.05f, w.contactNormal, radius * 0.5f * w.mudPack);
            }

            if (w.absActive) { GL.Color(Color.cyan); WireSphere(w.contactPoint + w.contactNormal * 0.1f, 0.05f); }
            if (w.edlActive) { GL.Color(Color.magenta); WireSphere(w.contactPoint + w.contactNormal * 0.14f, 0.05f); }

            if (w.handbrakeTorque > 1f)
            {
                GL.Color(new Color(1f, 0.5f, 0f, 0.9f));
                Vector3 dir = -w.fwd;
                float mag = (w.handbrakeTorque / Mathf.Max(0.1f, radius)) * (debugForceScale / refLoad);
                Vector3 start = w.contactPoint + w.contactNormal * 0.08f;
                Vector3 end = start + dir * mag;
                GL.Vertex(start); GL.Vertex(end);
                Vector3 side = Vector3.Cross(w.contactNormal, dir).normalized * 0.05f;
                GL.Vertex(end); GL.Vertex(end - dir * 0.1f + side);
                GL.Vertex(end); GL.Vertex(end - dir * 0.1f - side);
            }
        }

        // Прижимная сила
        float speed = rb.linearVelocity.magnitude;
        if (config.chassis.downforceArea > 0f && speed > 1f)
        {
            float downforce = 0.5f * config.chassis.airDensity * config.chassis.downforceArea
                              * scale * scale * speed * speed;
            float frontForce = downforce * config.chassis.downforceFrontBias;
            float rearForce = downforce * (1f - config.chassis.downforceFrontBias);
            Vector3 frontPos = Vector3.zero, rearPos = Vector3.zero;
            int fc = 0, rc = 0;
            foreach (var w in states)
            {
                if (!w.grounded) continue;
                if (w.setup.axleIndex == 0) { frontPos += w.contactPoint; fc++; }
                else { rearPos += w.contactPoint; rc++; }
            }
            if (fc > 0) frontPos /= fc; else frontPos = rb.worldCenterOfMass;
            if (rc > 0) rearPos /= rc; else rearPos = rb.worldCenterOfMass;
            GL.Color(new Color(0f, 0.8f, 1f, 0.8f));
            float arrowScale = debugForceScale / refLoad;
            GL.Vertex(frontPos);
            GL.Vertex(frontPos + Vector3.down * (frontForce * arrowScale));
            Circle(frontPos + Vector3.down * (frontForce * arrowScale), Vector3.down, radius * 0.3f);
            GL.Vertex(rearPos);
            GL.Vertex(rearPos + Vector3.down * (rearForce * arrowScale));
            Circle(rearPos + Vector3.down * (rearForce * arrowScale), Vector3.down, radius * 0.3f);
        }

        // Балки мостов
        if (drawAxleBeams)
            foreach (var ax in axleBeams)
            {
                if (ax.spec.type == SuspensionType.Independent
                    && ax.spec.antiRollOverride < 0f && ax.spec.arbRebound < 0f)
                    continue;
                Vector3 pl = transform.TransformPoint(ax.left.VisualLocal);
                Vector3 pr = transform.TransformPoint(ax.right.VisualLocal);
                Color col = ax.limitActive ? Color.red
                    : Color.Lerp(new Color(0.4f, 0.8f, 1f), Color.yellow, Mathf.Clamp01(ax.articulation01));
                if (Mathf.Abs(ax.appliedCouple) > 100f)
                    col = Color.Lerp(col, Color.white, 0.3f);
                GL.Color(col);
                GL.Vertex(pl); GL.Vertex(pr);
                Vector3 mid = (pl + pr) * 0.5f;
                GL.Vertex(mid); GL.Vertex(mid + transform.up * (0.15f + 0.25f * Mathf.Clamp01(ax.articulation01)));
                if (ax.spec.type == SuspensionType.SolidAxle)
                {
                    GL.Vertex(pl + transform.forward * 0.06f); GL.Vertex(pr + transform.forward * 0.06f);
                    GL.Vertex(pl - transform.forward * 0.06f); GL.Vertex(pr - transform.forward * 0.06f);
                }
            }

        GL.End();
        GL.PopMatrix();
    }

    private void TickHud()
    {
        if (!DebugUiAllowed || !showHud || !config || !rb) return;
        hudTimer -= Time.unscaledDeltaTime;
        if (hudTimer > 0f) return;
        hudTimer = HudInterval;
        var gb = drivetrain.Gearbox; var tc = drivetrain.Transfer;
        string gear = gb.Shifting ? "…" : gb.Gear == -1 ? "R" : gb.Gear == 0 ? "N" : gb.Gear.ToString();
        string mode = config.transmission.driveType == DriveType.AWD
            ? tc.Mode.ToString() : config.transmission.driveType.ToString();
        if (tc.Engaging) mode += "…";
        string locks = (tc.DiffLockOn ? " DL" : "") + (tc.CenterLockOn ? " CL" : "");
        string rp = reversePedals ? "  [REV-PED]" : "";
        string roll = RolloverThresholdG < 1.5f ? $"  roll@{RolloverThresholdG:F2}g" : "";
        string art = "";
        foreach (var ax in axleBeams) if (ax.limitActive) { art = "  [ART]"; break; }
        string climb = "";
        foreach (var w in states) if (w.climbing) { climb = "  [CLIMB]"; break; }
        string blocked = effThrottle > 0.1f && Mathf.Abs(drivetrain.WheelTotalTorque) > 1f && drivenTorqueSum < 1f
            ? "  [DIFF-BLOCKED]" : "";
        hudHeader = $"{SpeedKmh:F0} km/h  {gear}  {mode}{locks}  susp {suspLabel}{art}{climb}  " +
                    $"E:{drivetrain.Engine.Rpm:F0}/I:{drivetrain.InputRpm:F0}  " +
                    $"T:{drivetrain.TransmittedTorque:F0}→{drivetrain.WheelTotalTorque:F0}Nm  " +
                    $"EB:{drivetrain.EngineBrakeTorque:F0}Nm  clutch {gb.Clutch * 100f:F0}%  " +
                    $"{(gb.Auto ? "AUTO" : "MANUAL")}{(parkingBrake ? " [P]" : "")}{rp}{roll}{blocked}";
        if (hudLines.Length != states.Count) hudLines = new string[states.Count];
        for (int i = 0; i < states.Count; i++)
        {
            var w = states[i];
            string st = !w.grounded ? "AIR" : w.mode.ToString().ToUpper();
            if (w.absActive) st += "+ABS";
            if (w.edlActive) st += "+EDL";
            if (w.climbing) st += "+CLIMB";
            if (w.reboundLimited) st += "+REB";
            hudLines[i] = $"{w.setup.name}: μ{w.muPeak,4:F2} κ{w.displayKappa,5:F2} α{w.alphaDeg,5:F1} " +
                          $"Fz{w.load / 1000f,5:F1}kN use{w.frictionUsage * 100f,3:F0}% " +
                          $"latSpd{w.speedLatFactor * 100f,3:F0}% " +
                          $"sink{w.sinkage * 100f,3:F0}cm pack{w.mudPack * 100f,3:F0}% " +
                          $"Tq{w.driveTorque,6:F0} ω{w.omega,6:F1} {st}";
        }
    }

    private void OnGUI()
    {
        if (!DebugUiAllowed || !showHud || !config || !rb) return;
        if (Event.current.type != EventType.Repaint) return;
        hudStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 13 };
        hudStyle.normal.textColor = Color.white;
        float h = 30f + states.Count * 18f;
        GUI.Box(new Rect(8f, 8f, 1080f, h), GUIContent.none);
        GUI.Label(new Rect(14f, 12f, 1070f, 20f), hudHeader, hudStyle);
        for (int i = 0; i < hudLines.Length; i++)
            GUI.Label(new Rect(14f, 32f + i * 18f, 1070f, 18f), hudLines[i], hudStyle);
    }

    private void OnDrawGizmosSelected()
    {
        if (centerOfMass) { Gizmos.color = Color.cyan; Gizmos.DrawWireSphere(centerOfMass.position, 0.12f); }
        if (!config) return;
        Gizmos.color = Color.yellow;
        foreach (var s in wheels)
        {
            if (s?.visual == null) continue;
            Vector3 mount = s.visual.position + transform.TransformDirection(s.suspensionOffset);
            Gizmos.DrawWireSphere(mount, 0.06f);
            Gizmos.DrawLine(mount, mount - transform.up *
                (config.suspension.travel * Mathf.Clamp01(config.suspension.airborneDroopFraction)
                 * transform.lossyScale.y));
        }
    }

    private static bool EnsureLineMaterial()
    {
        if (lineMaterial) return true;
        var sh = Shader.Find("Hidden/Internal-Colored");
        if (!sh) return false;
        lineMaterial = new Material(sh) { hideFlags = HideFlags.HideAndDontSave };
        lineMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        lineMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        lineMaterial.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
        lineMaterial.SetInt("_ZWrite", 0);
        return true;
    }

    private static void Circle(Vector3 c, Vector3 n, float r)
    {
        if (r <= 0f || n.sqrMagnitude < 1e-6f) return;
        const int N = 24;
        var basis = Quaternion.FromToRotation(Vector3.forward, n.normalized);
        Vector3 prev = c + basis * new Vector3(r, 0f, 0f);
        for (int i = 1; i <= N; i++)
        {
            float a = i * (2f * Mathf.PI / N);
            Vector3 next = c + basis * new Vector3(Mathf.Cos(a) * r, Mathf.Sin(a) * r, 0f);
            GL.Vertex(prev); GL.Vertex(next); prev = next;
        }
    }

    private static void WireSphere(Vector3 c, float r)
    {
        Circle(c, Vector3.up, r); Circle(c, Vector3.right, r); Circle(c, Vector3.forward, r);
    }

    // ─────────────────────────── API для эффектов ───────────────────────────

    public struct WheelEffectData
    {
        public bool grounded;
        public Vector3 contactPoint;
        public Vector3 contactNormal;
        public float frictionUsage;
        public bool isSpinning;
        public bool isLocked;
        public float surfaceMu;
        public float speed;
        public float slipRatio;
        public float alphaDeg;
        public float sinkage;
        public Vector3 skidMarkPosition;
        // Покрытие в точке контакта: μ, цвет/ширина следа, звуки, alwaysScrape.
        public SurfaceContact surf;
    }

    public int WheelCount => states.Count;

    /// <summary>Текущая доля пробуксовки 0..1. 0 — burnout выключен или не идёт.</summary>
    public float BurnoutLevel => burnoutLevel;

    public WheelEffectData GetWheelEffectData(int index)
    {
        if (index < 0 || index >= states.Count) return default;
        var w = states[index];
        Vector3 skidPos = w.setup.skidMarkPoint != null
            ? w.setup.skidMarkPoint.position
            : w.contactPoint;
        return new WheelEffectData
        {
            grounded = w.grounded,
            contactPoint = w.contactPoint,
            contactNormal = w.contactNormal,
            frictionUsage = w.frictionUsage,
            isSpinning = w.mode == WheelMode.Spinning,
            isLocked = w.mode == WheelMode.Locked,
            surfaceMu = w.surf.mu,
            speed = w.contactSpeed,
            slipRatio = w.displayKappa,
            alphaDeg = w.alphaDeg,
            sinkage = w.sinkage,
            skidMarkPosition = skidPos,
            surf = w.surf
        };
    }
}

/// <summary>Синхронизация геометрии грунта перед physics-запросами.</summary>
public static class SurfaceGeometrySync
{
    private static bool dirty;
    public static bool IsDirty => dirty;
    public static void MarkDirty() => dirty = true;
    public static void SyncIfDirty()
    {
        if (!dirty) return;
        dirty = false;
        Physics.SyncTransforms();
    }
}