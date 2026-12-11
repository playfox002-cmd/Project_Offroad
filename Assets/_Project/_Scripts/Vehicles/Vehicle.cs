using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Координатор физики машины. Всё, что относится к одному колесу (поза, ход подвески,
/// вертикальная динамика, пятно контакта, визуал), живёт в компоненте Wheel на самом колесе.
/// Вертикаль — цепочка масс: грунт → шина → колесо
/// (неподрессоренная масса со своей степенью свободы) → пружина и демпфер → кузов.
/// Луч только ищет поверхность, силу дают шина и стойка. Rolling — квазистатический slip из баланса моментов,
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
    [Tooltip("Устарело: настройки колеса теперь живут на компоненте Wheel. Список нужен только для перехода.")]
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

    private sealed class AxleRuntime
    {
        public int index;
        public Wheel left, right;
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

    private readonly List<Wheel> states = new List<Wheel>();
    private readonly List<DrivelineAxle> axleList = new List<DrivelineAxle>();
    private readonly List<(int l, int r)> axlePairs = new List<(int, int)>();
    private readonly List<AxleRuntime> axleBeams = new List<AxleRuntime>();
    private readonly Dictionary<Collider, SurfaceProperties> surfaceCache = new Dictionary<Collider, SurfaceProperties>();
    private readonly Dictionary<Collider, TerrainSurfaceSampler> terrainSamplers = new Dictionary<Collider, TerrainSurfaceSampler>();
    private readonly List<Collider> deadKeys = new List<Collider>();
    private readonly HashSet<Collider> ownColliders = new HashSet<Collider>();
    private readonly List<RaycastHit> hitBuffer = new List<RaycastHit>(16);
    private float cacheTimer;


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
    // Шина и неподрессоренная масса колеса.
    private float kTire, cTire, unsprungMass, tireForceMax, gravityUp;
    private float minTrack, comHeight;
    private string suspLabel = "";

    private static Material lineMaterial;

    private GUIStyle hudStyle;
    private string hudHeader = "";
    private string[] hudLines = System.Array.Empty<string>();
    private float hudTimer;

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
    private const int MaxSuspensionSubsteps = 32;
    // Стабилизация кузова: слабый демпфер скорости и угловой скорости в точке крепления.
    // Это не замена подвеске, а защита от численного дребезга и раскачки на большой скорости.
    private const float BodyDampingPerMass = 0.35f;
    private const float BodyAngularDampingPerMass = 0.8f;

    private static readonly bool DebugUiAllowed =
#if UNITY_EDITOR
        true;
#else
        Debug.isDebugBuild;
#endif

    public bool ShowDebug => showDebug && DebugUiAllowed;
    public float WheelRadius => radius;
    // Доступ для компонентов Wheel: масштаб, инерция колеса, слои и свои коллайдеры.
    internal float Scale => scale;
    internal float WheelInertia => wheelInertia;
    internal LayerMask DrivableLayers => drivableLayers;
    internal bool OwnsCollider(Collider c) => c && ownColliders.Contains(c);
    public float WheelWidth => config ? config.chassis.wheelWidth * scale : 0f;
    public float SuspensionTravel => travel;
    public float SuspensionStroke => stroke;
    public float SuspensionSafetyOffset => safetyOffset;
    public float SpeedKmh => rb ? rb.linearVelocity.magnitude * 3.6f : 0f;
    public float RolloverThresholdG { get; private set; } = float.PositiveInfinity;

    // ────────────────────── Снимок для отладочного рекордера ──────────────────────

    public VehicleConfig Config => config;
    public Rigidbody Body => rb;
    public float SteerAngleDeg => steerAngle;
    public float ThrottleInput => effThrottle;
    public float BrakeInput => effBrake;
    public float HandbrakeInput => handbrakeLevel;
    public bool ParkingBrakeOn => parkingBrake;
    public int GearIndex => drivetrain.Gearbox.Gear;
    public bool GearShifting => drivetrain.Gearbox.Shifting;
    public bool GearboxAuto => drivetrain.Gearbox.Auto;
    public float Clutch => drivetrain.Gearbox.Clutch;
    public float EngineRpm => drivetrain.Engine.Rpm;
    public float InputRpm => drivetrain.InputRpm;
    public float WheelTorqueTotal => drivetrain.WheelTotalTorque;
    public float TransmittedTorque => drivetrain.TransmittedTorque;
    public float EngineBrake => drivetrain.EngineBrakeTorque;
    public int GroundedWheels => groundedCount;
    public float Burnout => burnoutLevel;
    public string SuspensionLabel => suspLabel;

    /// <summary>
    /// Очистка статических кэшей между сессиями play-mode без домена reload.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticCaches()
    {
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
        foreach (var s in states) s.Dispose();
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

        // Реальная высота ЦМ над плоскостью контакта: среднее по нижним точкам колёс.
        Vector3 comWorld = rb.worldCenterOfMass;
        float avgWheelY = 0f;
        foreach (var s in states) avgWheelY += transform.TransformPoint(s.baseLocalPos).y - radius;
        avgWheelY /= Mathf.Max(1, states.Count);
        comHeight = Mathf.Max(0.1f, comWorld.y - avgWheelY);
        RolloverThresholdG = minTrack * scale / (2f * comHeight);

        drivetrain.Init(config.engine, config.transmission, axleList);

        // Статическая поза должна висеть на пружине, а не лежать на ограничителе отбоя.
        EnsureDroopReserve();
    }

    /// <summary>
    /// Ограничитель отбоя ставится не ниже статической позы плюс запас (droopReserve).
    /// Если запас меньше, машина стоит на упоре: флаг упора переключается каждый подшаг,
    /// сила стойки то идёт в кузов, то нет — отсюда дрожь, «прыжки» и увод на стоянке.
    /// </summary>
    private void EnsureDroopReserve()
    {
        if (states.Count == 0) return;
        var su = config.suspension;
        float perWheel = rb.mass * Physics.gravity.magnitude / states.Count;
        float staticComp = perWheel / Mathf.Max(1f, springK);
        float staticDefl = Mathf.Clamp(perWheel / Mathf.Max(1f, kTire), 0f, radius * 0.6f);
        float staticHub = travel - staticComp + staticDefl;
        float reserve = su.droopReserve > 1e-4f ? su.droopReserve : 0.06f;
        float need = staticHub + reserve * scale;
        if (need > travel) need = travel;
        if (stroke >= need - 1e-6f) return;
        stroke = need;
        preloadComp = travel - stroke;
        foreach (var w in states)
            w.hubDisp = Mathf.Min(w.hubDisp, stroke);
        if (staticHub > travel - 1e-3f)
            Debug.LogWarning(
                $"[Vehicle] '{name}': хода {travel:F3} м не хватает — статика {staticHub:F3} м. " +
                "Увеличьте travel или springRate.", this);
        else
            Debug.Log($"[Vehicle] '{name}': ограничитель отбоя {stroke:F3} м " +
                      $"(статика {staticHub:F3} м, запас {reserve:F3} м), полный ход {travel:F3} м.", this);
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
            unsprungMass = Mathf.Max(4f, ch.wheelMass * s3);
        }
        else
        {
            springK = su.springRate; damperC = su.damperCompression; damperR = su.damperRebound;
            torqueScale = 1f; rb.mass = ch.mass;
            unsprungMass = Mathf.Max(4f, ch.wheelMass);
        }
        kTire = Mathf.Max(1000f, config.tire.tireStiffness * s);
        cTire = Mathf.Max(0f, config.tire.tireDamping * s);
        tireForceMax = Mathf.Max(5000f, config.tire.referenceLoad) * 4f;
        // Масштаб мог измениться — запас над ограничителем отбоя пересчитываем.
        EnsureDroopReserve();
    }

    private void BuildWheels()
    {
        states.Clear(); axlePairs.Clear(); axleList.Clear();
        frontCount = rearCount = 0;

        // Колёсами считаются компоненты Wheel на объектах колёс. Старый список на Vehicle
        // нужен только для перехода: из него создаются компоненты, и настройки переезжают
        // на сам объект колеса.
        MigrateLegacyWheels();
        if (wheels.Count > 0)
        {
            // Список задаёт порядок колёс в логах и эффектах.
            foreach (var su in wheels)
            {
                if (su?.visual == null) continue;
                if (su.visual.TryGetComponent(out Wheel wheel) && wheel && !states.Contains(wheel))
                    states.Add(wheel);
            }
        }
        foreach (var wheel in GetComponentsInChildren<Wheel>(true))
            if (wheel && wheel.Visual && !states.Contains(wheel)) states.Add(wheel);
        if (states.Count == 0) return;

        var axleMap = new Dictionary<int, DrivelineAxle>();
        var pairMap = new Dictionary<int, (int l, int r)>();
        for (int i = 0; i < states.Count; i++)
        {
            var st = states[i];
            st.Initialize(this, stroke, i);
            int idx = i;
            if (st.axleIndex == 0) frontCount++; else rearCount++;
            if (!axleMap.TryGetValue(st.axleIndex, out var axle))
            {
                axle = new DrivelineAxle { index = st.axleIndex, isFront = st.axleIndex == 0 };
                axleMap[st.axleIndex] = axle;
            }
            if (st.isLeft) axle.left = st.dl; else axle.right = st.dl;
            if (!pairMap.TryGetValue(st.axleIndex, out var p)) p = (-1, -1);
            // Дубли колёс на одной стороне оси диагностируем явно.
            if (st.isLeft)
            {
                if (p.l >= 0)
                    Debug.LogError($"[Vehicle] '{name}': ось {st.axleIndex} — дубль левого колеса " +
                                   $"(#{p.l} '{states[p.l].WheelName}' и #{idx} '{st.WheelName}').", this);
                else p.l = idx;
            }
            else
            {
                if (p.r >= 0)
                    Debug.LogError($"[Vehicle] '{name}': ось {st.axleIndex} — дубль правого колеса " +
                                   $"(#{p.r} '{states[p.r].WheelName}' и #{idx} '{st.WheelName}').", this);
                else p.r = idx;
            }
            pairMap[st.axleIndex] = p;
        }
        foreach (var kv in pairMap) if (kv.Value.l >= 0 && kv.Value.r >= 0) axlePairs.Add(kv.Value);
        foreach (var kv in axleMap)
            if (kv.Value.left == null || kv.Value.right == null)
                Debug.LogError($"[Vehicle] '{name}': ось {kv.Key} без пары колёс.", this);
        var keys = new List<int>(axleMap.Keys); keys.Sort();
        foreach (int k in keys)
            if (axleMap[k].left != null && axleMap[k].right != null) axleList.Add(axleMap[k]);
    }

    /// <summary>
    /// Переносит старый список колёс Vehicle в компоненты Wheel на объектах колёс.
    /// Если компонент уже есть, его настройки не трогаем.
    /// </summary>
    private void MigrateLegacyWheels()
    {
        foreach (var su in wheels)
        {
            if (su?.visual == null) continue;
            if (su.visual.TryGetComponent(out Wheel _)) continue;
            var wheel = su.visual.gameObject.AddComponent<Wheel>();
            wheel.wheelName = su.name;
            wheel.visual = su.visual;
            wheel.isSteering = su.isSteering;
            wheel.isMotor = su.isMotor;
            wheel.axleIndex = su.axleIndex;
            wheel.suspensionOffset = su.suspensionOffset;
            wheel.springScale = su.springScale;
            wheel.damperScale = su.damperScale;
            wheel.skidMarkPoint = su.skidMarkPoint;
        }
    }

    /// <summary>Правой кнопкой по Vehicle: создать компоненты Wheel по старому списку.</summary>
    [ContextMenu("Колёса/Создать компоненты Wheel из списка")]
    private void MigrateLegacyWheelsMenu()
    {
        MigrateLegacyWheels();
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
#endif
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
        // Пробник — отдельное кинематическое тело: с коллайдерами машины он не сталкивается.
        // Твёрдый коллайдер колеса игнорирует свои коллайдеры сам, при создании (Wheel).
        foreach (var s in states)
        {
            if (!s.probeCollider) continue;
            foreach (var c in ownColliders)
                if (c && c != s.probeCollider) Physics.IgnoreCollision(s.probeCollider, c);
        }
    }

    private void BuildSteeringGeometry()
    {
        float zSum = 0f; int n = 0;
        foreach (var s in states)
            if (!s.isSteering) { zSum += s.MountLocal.z; n++; }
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
            int idx = L.axleIndex;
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
        TickHud();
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
        foreach (var w in states) w.UpdateHardCollider();
        UpdateBurnout(dt);
        RunAxleBeams();
        RunDrivetrain(dt);
        RunTires(dt);
        RunObstacleClimb();
        RunChassisForces(transform.up);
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
            if (!w.isSteering || sign == 0f) { w.steerDeg = 0f; continue; }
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
    /// Подвеска и шина как цепочка масс. Кузов держит стойка, стойку — колесо
    /// (неподрессоренная масса со своей степенью свободы), колесо — шина в пятне.
    /// Масса распределена по всем звеньям: земля → шина → колесо → пружина → кузов.
    /// </summary>
    private void RunSuspension(float dt)
    {
        var su = config.suspension;
        Vector3 up = transform.up;
        gravityUp = Vector3.Dot(Physics.gravity, up);

        // 1. Геометрия: где поверхность под каждым колесом (один луч на колесо за кадр).
        foreach (var w in states) w.SampleGround(up);

        // 2. Скорости звеньев вдоль стойки: кузов над колесом и поверхность под ним.
        foreach (var w in states)
        {
            w.strutForce = 0f; w.tireDefl = 0f; w.chassisForce = 0f;
            w.bodyUp = Vector3.Dot(rb.GetPointVelocity(transform.TransformPoint(w.MountLocal)), up);
            w.groundUp = Vector3.Dot(w.groundVelocity, up);
        }

        // 3. Вертикальная динамика колёс подшагами: жёсткая шина на лёгком колесе
        //    требует шага меньше 0.2/ω, иначе явная схема разваливается.
        int steps = Mathf.Clamp(
            Mathf.CeilToInt(dt * Mathf.Sqrt(kTire / unsprungMass) / 0.12f),
            4, MaxSuspensionSubsteps);
        float h = dt / steps;
        var susp = SuspensionParams();
        for (int s = 0; s < steps; s++)
            foreach (var w in states) w.StepSuspension(h, susp);

        // 4. Кинематика осей по текущему ходу, затем раздача сил:
        //    стойка или упор хода — в кузов, шина — в грунт.
        groundedCount = 0;
        foreach (var w in states)
        {
            w.compression = Mathf.Clamp(travel - w.hubDisp, 0f, travel);
            w.compressionRate = -w.hubVel;
            w.grounded = w.groundValid && w.tireDefl > 1e-4f;
            w.load = w.grounded ? w.tireForce : 0f;
            w.loadSens = tire.LoadSensitivity(w.load / tire.referenceLoad);
            if (w.grounded) groundedCount++;

            // Сила на кузов — по нормали поверхности, как в старой модели:
            // на ровном месте нормаль ≈ up, на склоне кузов толкает перпендикулярно склону.
            // На крутой поверхности (>60°) вклад снижаем к вертикали, иначе кузов унесёт.
            if (Mathf.Abs(w.chassisForce) > 1e-3f)
            {
                float upright = up.y;
                if (w.contactNormal.y < SteepNormalY)
                    upright = Mathf.Lerp(Vector3.Dot(up, w.contactNormal), up.y,
                        Mathf.Max(w.contactNormal.y, 0f) / SteepNormalY);
                Vector3 support = w.contactNormal * (w.chassisForce * upright);
                AddBodyForce(support, w.contactPoint);
                if (w.tireForce > 0f && w.groundBody && !w.groundBody.isKinematic)
                    w.groundBody.AddForceAtPosition(-support, w.contactPoint);
            }

            // Ход показываем прямо из физики колеса: сглаживать больше нечего.
            float maxExtLocal = stroke / scale;
            w.extension = Mathf.Clamp(w.hubDisp / scale, su.minExtension, maxExtLocal);
            w.reboundLimited = w.extension >= maxExtLocal - 1e-4f;
        }
        foreach (var ax in axleBeams) SolveAxleKinematics(ax);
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
            // Шум sweep'а при почти нулевом roll даёт ложные силы, а Clamp по maxLoad
            // режет их в произвольную сторону.
            const float rollDead = 2e-4f;
            if (Mathf.Abs(roll) < rollDead) continue;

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
            if (Mathf.Abs(f) < 2f) continue;

            ax.appliedCouple = f;
            L.load = Mathf.Max(0f, L.tireForce + f);
            R.load = Mathf.Max(0f, R.tireForce - f);
            L.loadSens = tire.LoadSensitivity(L.load / tire.referenceLoad);
            R.loadSens = tire.LoadSensitivity(R.load / tire.referenceLoad);
            AddBodyForce(up * f, transform.TransformPoint(L.VisualLocal));
            AddBodyForce(-up * f, transform.TransformPoint(R.VisualLocal));
        }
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

    internal SurfaceContact DefaultContact() => fallbackSurface != null
        ? SurfaceContact.From(fallbackSurface)
        : SurfaceContact.Legacy(legacySurface, config.defaultSurfaceMu, config.tire.rollingResistance);

    internal SurfaceContact ResolveSurface(Collider col, Vector3 worldPoint)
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
                else if (config.usePhysicMaterialMu)
                {
                    // Нет SurfaceConfig — берём μ из PhysicMaterial грунта (среднее
                    // статического и динамического трения). Это только параметр шины:
                    // трение PhysX в колёсах не участвует, колёса — лучи.
                    var pm = col.sharedMaterial;
                    if (pm) s.mu = Mathf.Clamp((pm.staticFriction + pm.dynamicFriction) * 0.5f, 0.05f, 1.5f);
                }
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

    private bool IsHandbrakeAxle(Wheel w) => config.brakes.handbrakeAxle switch
    {
        VehicleConfig.BrakeSpec.HandbrakeAxleMode.Front => w.axleIndex == 0,
        VehicleConfig.BrakeSpec.HandbrakeAxleMode.All => true,
        _ => w.axleIndex > 0
    };

    private float BrakeShare(Wheel w) => w.axleIndex == 0
        ? config.brakes.frontBias / Mathf.Max(1, frontCount)
        : (1f - config.brakes.frontBias) / Mathf.Max(1, rearCount);

    // ─────────────────────────── Шины ───────────────────────────

    private float LateralGripWithSlideFloor(SurfaceRuntime rt, float xNorm, float latMult)
    {
        if (xNorm < 1e-4f) return 0f;
        float g = rt.Lat(xNorm);
        float past = Mathf.InverseLerp(1f, 1f + SlideFloorWindow, xNorm);
        return Mathf.Lerp(g, Mathf.Max(g, slideLateralGripFloor), past) * latMult;
    }

    // Знак боковой силы шины. У нуля боковой скорости сила плавно уходит в ноль,
    // а не переключает знак каждый шаг: скачок знака давал дрожь и медленное «ползание».
    private float LateralSign(Wheel w)
    {
        float blend = Mathf.Max(0.02f, config.tire.gripBlendSpeed);
        return -Mathf.Clamp(w.vLat / blend, -1f, 1f);
    }

    private void RunTires(float dt)
    {
        var br = config.brakes;
        var assist = config.assists;
        // Штатные системы: выключенный включатель полностью снимает влияние.
        float tc = assist.tractionControlEnabled ? Mathf.Clamp01(assist.tractionControl) : 0f;
        float absStrength = assist.absEnabled ? Mathf.Clamp01(assist.abs) : 0f;
        float edlStrength = assist.tractionBrakeEnabled ? Mathf.Clamp01(assist.tractionBrake) : 0f;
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
            if (absStrength > 0f && w.grounded && w.load > 1f && !handbrakeDominant && footBrake > 1f)
            {
                float latUse = Mathf.Clamp01(Mathf.Abs(w.prevGy) / Mathf.Max(1e-3f, sc.latMult));
                float share = Mathf.Max(Mathf.Sqrt(Mathf.Max(0f, 1f - latUse * latUse)), assist.minCorneringBrakeShare);
                float rearWeight = w.axleIndex > 0 ? absStrength : 0f;
                float limit = peakTorque * Mathf.Lerp(1f, share, rearWeight);
                float limited = Mathf.Lerp(footBrake, Mathf.Min(footBrake, limit), absStrength);
                w.absActive = limited < footBrake - 1e-3f && absV >= br.holdSpeed;
                w.absWithinPeak = limited <= limit + 1e-3f;
                footBrake = limited;
                if (w.absActive && driveTorque * w.vLong < 0f) driveTorque = Mathf.Lerp(driveTorque, 0f, absStrength);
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
                w.stDispLat = w.stDispLon = 0f;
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
            float slipWindow = w.axleIndex == 0 ? 1f : rearSlipWindowScale;
            float peakA = sc.PeakLat * slipWindow;
            float tanPeakA = Mathf.Tan(Mathf.Min(peakA * Mathf.Deg2Rad, MaxCombinedAlpha));
            float lonMult = sc.lonMult;
            float axleLat = w.axleIndex == 0 ? frontLateralGrip : rearLateralGrip;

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
                // Величина — по углу увода (alphaDeg по модулю), знак — против боковой скорости.
                targetY = LateralGripWithSlideFloor(sc.rt, w.alphaDeg / peakA, latMult) * LateralSign(w);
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
                    targetY = gLat * (latSlip / s) * LateralSign(w);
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
                // Покой: при contactSpeed → 0 коэффициенты ax/ay → 0, gx/gy «замерзают»
                // и продолжают давить на кузов — самоподдерживающийся дребезг. Гасим силы.
                bool atRest =
                    w.contactSpeed < 0.08f &&
                    Mathf.Abs(w.driveTorque) < 2f &&
                    w.brakeTorque < 2f &&
                    rb.linearVelocity.sqrMagnitude < 0.04f &&
                    rb.angularVelocity.sqrMagnitude < 0.04f;

                if (atRest)
                {
                    // Покой: силы больше не обнуляем. Ноль силы отпускает машину на склоне,
                    // и она снова ползёт (цикл «толчок-отпускание»). У нуля боковая сила
                    // уже плавная (LateralSign), поэтому дребезга от знака нет.
                    w.displayKappa = 0f;
                    w.omega = Mathf.MoveTowards(
                        w.omega, w.vLong / Mathf.Max(0.05f, radius), 20f * dt);
                }
                else
                {
                    w.gx = Mathf.Lerp(w.gx, targetX, ax);
                    w.gy = Mathf.Lerp(w.gy, targetY, ay);
                }
            }

            // ── Статическое трение пятна контакта ─────────────────────────────
            // Сила пропорциональна упругой деформации пятна (а не скорости), поэтому
            // на уклоне она уравновешивает скатывающую силу, и машина стоит, а не ползёт
            // с постоянной скоростью 5 см/с, как при чисто скоростной модели.
            float stSpeed = Mathf.Max(0.05f, config.tire.stictionSpeed);
            float stBlend = 1f - Mathf.Clamp01(w.contactSpeed / stSpeed);
            stBlend = stBlend * stBlend * (3f - 2f * stBlend);
            // Газ срывает статическое трение: иначе тяга колеса не может стронуть машину.
            float stDriveFade = 1f - Mathf.Clamp01(Mathf.Abs(w.driveTorque) / Mathf.Max(1f, peakForce * radius));
            stBlend *= stDriveFade * stDriveFade;
            if (stBlend > 1e-3f)
            {
                float stTravel = Mathf.Max(0.005f, config.tire.stictionTravel);
                w.stDispLat = Mathf.Clamp(w.stDispLat + w.vLat * dt, -stTravel, stTravel);
                bool lockedNow = w.mode == WheelMode.Locked;
                // Продольное трение держит только заблокированное колесо: катящееся
                // должно свободно катиться под уклон.
                if (lockedNow) w.stDispLon = Mathf.Clamp(w.stDispLon + w.vLong * dt, -stTravel, stTravel);
                else w.stDispLon = 0f;

                float stK = baseForce / stTravel;              // Н/м
                float stM = Mathf.Max(1f, w.load / 9.81f);     // доля массы на колесо
                float stC = 1.4f * Mathf.Sqrt(stK * stM);      // демпфер, чтобы не качало
                float fLat = -stK * w.stDispLat - stC * w.vLat;
                float fLon = lockedNow ? -stK * w.stDispLon - stC * w.vLong : 0f;
                float gyStat = Mathf.Clamp(fLat / baseForce, -latMult, latMult);
                float gxStat = Mathf.Clamp(fLon / baseForce, -lonMult, lonMult);
                w.gx = Mathf.Lerp(w.gx, gxStat, stBlend);
                w.gy = Mathf.Lerp(w.gy, gyStat, stBlend);
            }
            else
            {
                w.stDispLat = 0f;
                w.stDispLon = 0f;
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
            if (edlStrength > 0f && w.mode == WheelMode.Spinning && w.dl.driven)
            {
                float excess = Mathf.Abs(w.slipSpeed) - peakK * absV;
                if (excess > EdlMinExcess)
                {
                    spinBrake = assist.tractionBrakeTorque * torqueScale * edlStrength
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

    /// <summary>Параметры подвески и шины для подшагов вертикальной динамики колеса.</summary>
    private WheelSuspensionParams SuspensionParams()
    {
        var su = config.suspension;
        return new WheelSuspensionParams
        {
            springK = springK, damperC = damperC, damperR = damperR,
            kTire = kTire, cTire = cTire, tireForceMax = tireForceMax,
            unsprungMass = unsprungMass, gravityUp = gravityUp,
            travel = travel, stroke = stroke, preloadComp = preloadComp, scale = scale,
            maxCompressionRate = su.maxCompressionRate,
            bumpStopFraction = su.bumpStopFraction,
            bumpStopRate = su.bumpStopRate,
            bumpStopDamping = su.bumpStopDamping,
            bumpStopExponent = su.bumpStopExponent,
            loadDamperClamp = su.loadDamperClamp,
            damperDeadzone = su.damperDeadzone,
            springProgression = su.springProgression
        };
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
            int n = w.Sweep(center, rot, dir, reach, hitBuffer);
            float bestD = float.MaxValue; RaycastHit wall = default;
            for (int i = 0; i < n; i++)
                if (hitBuffer[i].distance < bestD) { bestD = hitBuffer[i].distance; wall = hitBuffer[i]; }
            if (bestD >= float.MaxValue) continue;
            Vector3 overTop = center + dir * (bestD + radius * 0.35f) + up * radius;
            int m = w.Sweep(overTop, rot, -up, radius * 2f, hitBuffer);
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

    private float DrivelineInertia(Wheel w)
    {
        if (!w.dl.driven) return 0f;
        float total = drivetrain.DrivelineInertiaAtWheel;
        // В воздухе ведущее колесо не тащит привод целиком: сцепление пробуксовывает,
        // остаётся лишь доля сопротивления (airborneDrivelineInertia). На грунте — полная цепь.
        // ПАТЧ: воздушный фактор удалён, так как DrivetrainSystem уже учитывает Clutch
        // при расчёте DrivelineInertiaAtWheel. Двойное урезание вызывало мгновенный стоп.
        foreach (var a in axleList)
        {
            if (a.index != w.axleIndex) continue;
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
            Wheel wl = null, wr = null;
            foreach (var s in states)
            {
                if (s.axleIndex != a.index) continue;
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

    private void RunChassisForces(Vector3 up)
    {
        // Демпфер кузова в точке крепления каждого колеса: гасит вертикальную и угловую
        // раскачку, не меняя статику пружин. На стоянке сила мала и не уводит кузов вверх.
        Vector3 wAng = rb.angularVelocity;
        foreach (var w in states)
        {
            Vector3 mount = transform.TransformPoint(w.MountLocal);
            Vector3 pVel = rb.GetPointVelocity(mount);
            float upVel = Mathf.Abs(Vector3.Dot(pVel, up));
            float angVel = wAng.magnitude;
            if (upVel < 0.03f && angVel < 0.03f) continue;
            float mass = Mathf.Max(1f, rb.mass);
            float fUp = -Vector3.Dot(pVel, up) * BodyDampingPerMass * mass;
            float maxF = 0.08f * mass * 9.81f;
            fUp = Mathf.Clamp(fUp, -maxF, maxF);
            if (Mathf.Abs(fUp) > 1e-3f) AddBodyForce(up * fUp, mount);
        }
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
                if (w.axleIndex == 0) { frontPos += w.contactPoint; fc++; }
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

            if (w.isSteering)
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
                if (w.axleIndex == 0) { frontPos += w.contactPoint; fc++; }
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
            hudLines[i] = $"{w.WheelName}: μ{w.muPeak,4:F2} κ{w.displayKappa,5:F2} α{w.alphaDeg,5:F1} " +
                          $"Fz{w.load / 1000f,5:F1}kN use{w.frictionUsage * 100f,3:F0}% " +
                          $"latSpd{w.speedLatFactor * 100f,3:F0}% " +
                          $"sink{w.sinkage * 100f,3:F0}cm pack{w.mudPack * 100f,3:F0}% " +
                          $"def{w.tireDefl * 100f,4:F1}cm hub{w.hubDisp * 100f,4:F1}cm " +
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
        float drop = config.suspension.travel * Mathf.Clamp01(config.suspension.airborneDroopFraction)
                     * transform.lossyScale.y;
        var comps = GetComponentsInChildren<Wheel>(true);
        if (comps.Length == 0)
        {
            // Компонентов Wheel ещё нет — рисуем по старому списку.
            foreach (var s in wheels)
            {
                if (s?.visual == null) continue;
                Vector3 mount = s.visual.position + transform.TransformDirection(s.suspensionOffset);
                Gizmos.DrawWireSphere(mount, 0.06f);
                Gizmos.DrawLine(mount, mount - transform.up * drop);
            }
            return;
        }
        foreach (var s in comps)
        {
            if (!s || s.Visual == null) continue;
            Vector3 mount = s.Visual.position + transform.TransformDirection(s.suspensionOffset);
            Gizmos.DrawWireSphere(mount, 0.06f);
            Gizmos.DrawLine(mount, mount - transform.up * drop);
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

    /// <summary>Полный снимок колеса для отладочного лога (все силы и режимы).</summary>
    public struct WheelDebugData
    {
        public string name;
        public int axleIndex;
        public bool driven, steering;
        public bool grounded, clamped, reboundLimited, climbing;
        public int mode; // 0 Rolling, 1 Spinning, 2 Locked
        public float load, muPeak, alphaDeg, kappa, displayKappa, vLong, vLat, contactSpeed;
        public float slipSpeed, omega, frictionUsage, sinkage, mudPack;
        public float tireDefl, hubDisp, hubVel, groundDist, extension;
        public float springForce, damperForce, strutForce, chassisForce, tireForce;
        public float steerDeg, driveTorque, brakeTorque, edlBrake, handbrakeTorque;
        public Vector3 contactPoint, contactNormal, wheelPos;
        public string groundName;
        public float surfaceMu;
    }

    public WheelDebugData GetWheelDebugData(int index)
    {
        if (index < 0 || index >= states.Count) return default;
        var w = states[index];
        return new WheelDebugData
        {
            name = w.WheelName,
            axleIndex = w.axleIndex,
            driven = w.dl.driven,
            steering = w.isSteering,
            grounded = w.grounded,
            clamped = w.clamped,
            reboundLimited = w.reboundLimited,
            climbing = w.climbing,
            mode = (int)w.mode,
            load = w.load,
            muPeak = w.muPeak,
            alphaDeg = w.alphaDeg,
            kappa = w.kappa,
            displayKappa = w.displayKappa,
            vLong = w.vLong,
            vLat = w.vLat,
            contactSpeed = w.contactSpeed,
            slipSpeed = w.slipSpeed,
            omega = w.omega,
            frictionUsage = w.frictionUsage,
            sinkage = w.sinkage,
            mudPack = w.mudPack,
            tireDefl = w.tireDefl,
            hubDisp = w.hubDisp,
            hubVel = w.hubVel,
            groundDist = w.groundDist,
            extension = w.extension,
            springForce = w.springForce,
            damperForce = w.damperForce,
            strutForce = w.strutForce,
            chassisForce = w.chassisForce,
            tireForce = w.tireForce,
            steerDeg = w.steerDeg,
            driveTorque = w.driveTorque,
            brakeTorque = w.brakeTorque,
            edlBrake = w.edlBrake,
            handbrakeTorque = w.handbrakeTorque,
            contactPoint = w.contactPoint,
            contactNormal = w.contactNormal,
            wheelPos = transform.TransformPoint(w.VisualLocal),
            groundName = w.groundBody ? w.groundBody.name : "",
            surfaceMu = w.surf.mu
        };
    }

    public int WheelCount => states.Count;

    /// <summary>Текущая доля пробуксовки 0..1. 0 — burnout выключен или не идёт.</summary>
    public float BurnoutLevel => burnoutLevel;

    public WheelEffectData GetWheelEffectData(int index)
    {
        if (index < 0 || index >= states.Count) return default;
        var w = states[index];
        Vector3 skidPos = w.skidMarkPoint != null
            ? w.skidMarkPoint.position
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