using UnityEngine;

public enum DriveType { FWD, RWD, AWD }
public enum TransferMode { TwoH, FourH, FourL }
public enum DiffType { Open, LimitedSlip, Locked }
public enum SuspensionType { Independent, SemiIndependent, SolidAxle }
public enum ReverseSpeedRule { Ignore, Neutral }

[CreateAssetMenu(fileName = "VehicleConfig", menuName = "Offroad/Vehicle Config")]
public class VehicleConfig : ScriptableObject
{
    [Header("Шасси")] public ChassisSpec chassis = new ChassisSpec();
    [Header("Подвеска")] public SuspensionSpec suspension = new SuspensionSpec();
    [Header("Рулевое")] public SteeringSpec steering = new SteeringSpec();
    [Header("Тормоза")] public BrakeSpec brakes = new BrakeSpec();
    [Header("Двигатель")] public EngineSpec engine = new EngineSpec();
    [Header("Трансмиссия")] public TransmissionSpec transmission = new TransmissionSpec();
    [Header("Шины")] public TireSpec tire = new TireSpec();
    [Header("Штатные системы")] public AssistSpec assists = new AssistSpec();

    [Header("Грунт по умолчанию")]
    [Tooltip("μ, если у коллайдера нет ни SurfaceConfig, ни PhysicMaterial.")]
    [Range(0.05f, 1.5f)] public float defaultSurfaceMu = 0.9f;
    [Tooltip("Если у грунта нет SurfaceConfig, брать μ из его PhysicMaterial " +
             "(среднее static/dynamic friction). Само трение PhysX при этом не работает: колёса — лучи.")]
    public bool usePhysicMaterialMu = true;

    [System.Serializable]
    public class ChassisSpec
    {
        public float mass = 1400f;

        [Header("Аэродинамика")]
        [Tooltip("CdA, м². Сила = 0.5·ρ·CdA·v². Седан ~0.6, SUV ~1.0, грузовик ~2.5.")]
        public float dragArea = 0.6f;
        [Tooltip("ClA, м². Коэффициент прижимной силы. Спорткар ~1.0, SUV ~0.3, грузовик ~0.")]
        public float downforceArea = 0f;
        [Tooltip("Доля прижимной силы на передней оси (0-1). 0.5 = равномерно.")]
        [Range(0f, 1f)] public float downforceFrontBias = 0.5f;
        public float airDensity = 1.225f;

        public float wheelRadius = 0.32f;
        public float wheelWidth = 0.2f;
        [Tooltip("Масса колеса с покрышкой, кг. Инерция = ½·m·r².")]
        public float wheelMass = 18f;
        public float maxAngularVelocity = 15f;
        [Range(0f, 1f)] public float linearDamping = 0.01f;
        [Range(0f, 2f)] public float angularDamping = 0.12f;
        public float airborneDragTorque = 5f;
        public float freeSpinOmegaMax = 200f;

        [Header("Реакция вывешенного колеса")]
        public float airborneReactionAccel = 110f;
        public float drivelineDragTorque = 35f;

        [Header("Заезд на препятствия (реакция кромки)")]
        [Range(0f, 1f)] public float obstacleClimb = 0.85f;
        [Range(0.3f, 1.2f)] public float climbProbeReach = 0.85f;
        [Range(0.05f, 0.6f)] public float climbMinNormalY = 0.18f;
        [Range(0.2f, 1f)] public float climbMaxHeightFraction = 0.75f;

        [Header("Удар о препятствие (анти-туннелирование)")]
        public float wallImpactStiffness = 250000f;
        public float wallImpactDamping = 5000f;
        public float wallImpactMaxG = 30f;

        public bool scalePhysics = false;

        [Header("Скан колёс")]
        [Tooltip("Сколько групп колёс опрашивать по очереди. 1 = все колёса каждый FixedUpdate (как раньше). " +
                 "2..4 = часть колёс в кадре, остальные берут контакт из прошлого скана (меньше лучей, чуть больше дрожание).")]
        [Range(1, 4)] public int wheelScanGroups = 1;

        [Header("Твёрдый коллайдер колеса")]
        [Tooltip("Твёрдый коллайдер колеса: выпуклый цилиндр по форме покрышки, прикреплённый к кузову. " +
                 "Колесо упирается в стены и ящики, не проходя сквозь них визуалом. " +
                 "Поверхность под самим колесом на него не давит, её считает шина. Выкл = колесо только луч.")]
        public bool wheelHardCollider = true;
        [Tooltip("Радиус цилиндра как доля радиуса колеса. Меньше 1 — коллайдер не выступает за покрышку.")]
        [Range(0.5f, 1f)] public float wheelHardColliderScale = 0.95f;

        [Header("Применение сил")]
        [Tooltip("Силы машины применять через ForceMode.Acceleration: сила делится на массу кузова. " +
                 "Выкл = ForceMode.Force, поведение как раньше (по умолчанию). " +
                 "При включении результат численно совпадает: это первый шаг к числам, не зависящим от массы.")]
        public bool accelerationForces = false;

        [Header("Burnout (пробуксовка)")]
        [Tooltip("Газ и тормоз вместе дают пробуксовку: тормоз отпускается на ведущих колёсах, " +
                 "боковое сцепление падает. Выкл = как раньше (по умолчанию).")]
        public bool burnout = false;
        [Tooltip("Оба педали должны быть нажаты сильнее этого значения.")]
        [Range(0.5f, 1f)] public float burnoutThreshold = 0.9f;
        [Tooltip("Насколько падает боковое сцепление ведущих колёс на полной пробуксовке.")]
        [Range(0f, 1f)] public float burnoutLateralLoss = 0.7f;
        [Tooltip("Скорость нарастания и спада пробуксовки, 1/с.")]
        [Range(0.5f, 10f)] public float burnoutRampRate = 3f;
    }

    [System.Serializable]
    public class AxleSpec
    {
        public SuspensionType type = SuspensionType.Independent;

        [Header("Артикуляция балки")]
        public float maxArticulationAngle = 0f;
        public float articulationStopStiffness = 250000f;
        public float articulationDamping = 0f;
        [Range(0f, 0.3f)] public float articulationHysteresis = 0.08f;

        [Header("Упругость балки")]
        public float torsionStiffness = 0f;
        public float antiRollOverride = -1f;

        [Header("Продвинутый стабилизатор (ARB)")]
        [Tooltip("Жёсткость ARB при отбое (расширение). -1 = использовать antiRollOverride.")]
        public float arbRebound = -1f;
        [Tooltip("Прогрессия ARB: 1 = линейно, 2 = квадратично на больших кренах. " +
                 "Мягкое начало, жёсткий упор на больших кренах.")]
        [Range(1f, 3f)] public float arbProgression = 1f;

        [Header("Геометрия")]
        [Range(0f, 1f)] public float camberCoupling = 0f;

        public static AxleSpec Independent(float arb = -1f) => new AxleSpec
        {
            type = SuspensionType.Independent,
            maxArticulationAngle = 0f,
            articulationStopStiffness = 250000f,
            articulationDamping = 0f,
            torsionStiffness = 0f,
            antiRollOverride = arb,
            arbRebound = -1f,
            arbProgression = 1f,
            camberCoupling = 0f
        };

        public static AxleSpec TorsionBeam(float torsion = 14000f, float camber = 0.35f) => new AxleSpec
        {
            type = SuspensionType.SemiIndependent,
            maxArticulationAngle = 15f,
            articulationStopStiffness = 50000f,
            articulationDamping = 600f,
            torsionStiffness = torsion,
            antiRollOverride = 0f,
            arbRebound = -1f,
            arbProgression = 1.2f,
            camberCoupling = camber
        };

        public static AxleSpec LiveAxle(float angle = 22f, float damping = 3000f, float torsion = 8000f) => new AxleSpec
        {
            type = SuspensionType.SolidAxle,
            maxArticulationAngle = angle,
            articulationStopStiffness = 240000f,
            articulationDamping = damping,
            torsionStiffness = torsion,
            antiRollOverride = 0f,
            arbRebound = -1f,
            arbProgression = 1f,
            camberCoupling = 1f
        };
    }

    [System.Serializable]
    public class AxleOverride
    {
        public int axleIndex = 2;
        public AxleSpec spec = AxleSpec.LiveAxle();
    }

    [System.Serializable]
    public class SuspensionSpec
    {
        [Header("Типы подвесок по осям")]
        public AxleSpec frontAxle = AxleSpec.Independent();
        public AxleSpec rearAxle = AxleSpec.Independent();
        public AxleOverride[] axleOverrides;

        public AxleSpec ResolveAxle(int axleIndex)
        {
            if (axleOverrides != null)
                for (int i = 0; i < axleOverrides.Length; i++)
                    if (axleOverrides[i] != null && axleOverrides[i].axleIndex == axleIndex && axleOverrides[i].spec != null)
                        return axleOverrides[i].spec;
            return (axleIndex == 0 ? frontAxle : rearAxle) ?? AxleSpec.Independent();
        }

        [Header("Пружины и демпферы (на колесо)")]
        public float travel = 0.34f;
        public float springRate = 20000f;
        public float damperCompression = 1700f;
        public float damperRebound = 2600f;
        public float antiRollStiffness = 4000f;
        public float safetyOffset = 0.5f;
        [Range(1f, 120f)] public float rateSmoothing = 40f;
        public float maxCompressionRate = 8f;
        [Range(0.001f, 0.05f)] public float damperDeadzone = 0.005f;
        [Range(1f, 5f)] public float loadDamperClamp = 2.5f;

        [Header("Прогрессия и отбойник")]
        public AnimationCurve springProgression = new AnimationCurve(new Keyframe(0, 1), new Keyframe(1, 1));
        [Range(0f, 0.5f)] public float bumpStopFraction = 0.22f;
        public float bumpStopRate = 120000f;
        [Range(1f, 4f)] public float bumpStopExponent = 2f;
        public float bumpStopDamping = 2500f;

        [Header("Визуал")]
        public float minExtension = 0.03f;
        public float visualSmoothing = 22f;
        [Range(0.0001f, 0.005f)] public float snapThreshold = 0.001f;

        [Header("Ограничитель отбоя (droop stop)")]
        [Tooltip("Доля полного хода, на которой стоит ограничитель отбоя — единая точка для воздуха и контакта. " +
                 "Колесо не опускается ниже ни в воздухе, ни при касании с нулевой нагрузкой. " +
                 "Off-road: 0.8–1.0, кроссовер/седан: 0.55–0.75. 1 = полный ход.")]
        [Range(0.3f, 1f)] public float airborneDroopFraction = 0.55f;
        [Tooltip("Запас хода между статической позой колеса и ограничителем отбоя, м. " +
                 "Под весом колесо должно висеть на пружине, а не лежать на упоре: без запаса " +
                 "флаг упора переключается каждый подшаг и кузов дрожит на стоянке. " +
                 "0 = взять 0.06 м.")]
        [Range(0f, 0.2f)] public float droopReserve = 0.06f;
    }

    [System.Serializable]
    public class SteeringSpec
    {
        public float maxAngle = 33f;
        public float steerRate = 130f;
        public AnimationCurve speedFalloff = new AnimationCurve(
            new Keyframe(0f, 1f), new Keyframe(10f, 0.55f), new Keyframe(20f, 0.32f),
            new Keyframe(35f, 0.18f), new Keyframe(50f, 0.12f));
        [Range(0f, 1f)] public float ackermann = 1f;
        public float wheelbaseOverride = 0f;
        public float trackOverride = 0f;
    }

    [System.Serializable]
    public class BrakeSpec
    {
        public enum HandbrakeAxleMode { Rear, Front, All }
        public float maxTorque = 6000f;
        [Range(0f, 1f)] public float frontBias = 0.62f;
        public HandbrakeAxleMode handbrakeAxle = HandbrakeAxleMode.Rear;
        public float handbrakeTorque = 3000f;
        [Range(0.02f, 0.5f)] public float handbrakeRampTime = 0.1f;
        public float parkingTorque = 3500f;
        public float holdSpeed = 0.4f;
    }

    [System.Serializable]
    public class EngineSpec
    {
        public float idleRpm = 850f;
        public float redlineRpm = 6500f;
        public float fuelCutBand = 400f;
        public float launchRpm = 3600f;
        public float rpmResponse = 35f;
        [Tooltip("Постоянная времени фильтра RPM от колёс, с.")]
        public float rpmFilterTime = 0.1f;

        public AnimationCurve torqueCurve = new AnimationCurve(
            new Keyframe(850f, 150f), new Keyframe(2500f, 220f), new Keyframe(4200f, 240f), new Keyframe(6500f, 180f));
        public AnimationCurve frictionCurve = new AnimationCurve(
            new Keyframe(850f, 15f), new Keyframe(2000f, 32f), new Keyframe(4000f, 55f), new Keyframe(6500f, 85f));

        [Header("Торможение двигателем")]
        public float engineBrakeMultiplier = 1.2f;
        public float engineBrakeRpmLow = 0.95f;
        public float engineBrakeRpmHigh = 1.6f;
        public float idleGovernorTorque = 120f;
        public float idleGovernorBand = 200f;
        public float inertia = 0.28f;
    }

    [System.Serializable]
    public class TransmissionSpec
    {
        public DriveType driveType = DriveType.RWD;
        [Range(0.1f, 0.9f)] public float frontTorqueSplit = 0.5f;
        public float[] rearAxleWeights;
        public float[] forwardRatios = { 3.9f, 2.3f, 1.5f, 1.05f, 0.82f };
        [Tooltip("Передаточное реверса. Самостоятельная передача, НЕ наследуется от ползучей первой.")]
        public float reverseRatio = 3.6f;
        public float finalDrive = 4.3f;
        [Range(0.5f, 1f)] public float efficiency = 0.92f;
        public float shiftTime = 0.18f;
        public bool autoByDefault = true;

        [Header("Инерция привода")]
        [Tooltip("Инерция короба/кардана со стороны колёс, кг·м². НЕ отключается при размыкании сцепления.")]
        public float drivelineInertia = 0.06f;
        [Tooltip("Кламп приведённой инерции I·ratio² на колесо, кг·м².")]
        public float maxDrivelineInertiaAtWheel = 8f;

        [Header("Вывешенные и буксующие колёса")]
        [Tooltip("Доля приведённой инерции привода (I·ratio²), чувствуемая вывешенным ведущим колесом. " +
                 "0.03–0.1 = наказующий открытый дифф + бодрый раскрут; 0 = полностью свободное колесо.")]
        [Range(0f, 1f)] public float airborneDrivelineInertia = 0.05f;

        [Header("Проектирование потолков передач")]
        public bool useDesignSpeeds = false;
        public float[] designSpeedsKmh = { 35f, 60f, 90f, 115f, 150f, 180f };
        [Range(0.7f, 0.98f)] public float upshiftCeilingFraction = 0.88f;

        [Header("Электронный ограничитель скорости")]
        [Tooltip("Включатель ограничителя. Выкл = скорость не ограничивается, speedGovernorKmh не читается.")]
        public bool speedGovernorEnabled = true;
        public float speedGovernorKmh = 0f;
        public float governorBandKmh = 8f;

        [Header("Сцепление")]
        public float maxClutchTorque = 400f;
        public float clutchEngageTime = 0.14f;
        public float clutchDisengageTime = 0.1f;
        public float clutchLockBand = 200f;
        public float antiStallFactor = 1.05f;

        [Header("Автомат")]
        public float shiftUpRpm = 5600f;
        public float shiftDownRpm = 2000f;
        public float shiftCooldown = 0.25f;
        [Range(0.5f, 1f)] public float kickdownThreshold = 0.8f;
        [Range(0f, 0.5f)] public float minUpshiftThrottle = 0.12f;
        [Range(0.5f, 1f)] public float downshiftProtection = 0.95f;
        public float reverseEngageSpeed = 1f;

        [Header("Реверс")]
        [Tooltip("R↔D переключается через нейтраль (как реальная АКПП/МКПП).")]
        public bool reverseThroughNeutral = true;
        [Tooltip("Что делать при запросе противоположного направления на скорости выше reverseEngageSpeed.")]
        public ReverseSpeedRule reverseSpeedRule = ReverseSpeedRule.Neutral;

        [Header("Раздатка")]
        public bool allow2H = true, allow4H, allow4L;
        public TransferMode defaultMode = TransferMode.TwoH;
        public float highRangeRatio = 1f, lowRangeRatio = 2.7f;
        public float engagementTime = 0.4f;
        public float highSwitchMaxSpeed = 10f, lowSwitchMaxSpeed = 1.2f;

        [Header("Дифференциалы")]
        public DiffType frontDiff = DiffType.Open;
        public DiffType rearDiff = DiffType.Open;
        public DiffType centerDiff = DiffType.Open;
        public bool diffLockAvailable, centerLockAvailable;
        [Range(1.2f, 6f)] public float lsdBiasRatio = 2.8f;
        [Tooltip("Преднатяг муфты LSD, Н·м: минимальный момент трения муфты на стоянке и на малой разнице скоростей.")]
        public float lsdPreload = 100f;
        public float lockCouplingStiffness = 2500f;
        [Range(0f, 0.05f)] public float windupResistance = 0.02f;
        public float windupMinMu = 0.6f;
    }

    [System.Serializable]
    public class TireSpec
    {
        public AnimationCurve longitudinal = new AnimationCurve(
            new Keyframe(0f, 0f),
            new Keyframe(0.08f, 0.85f),
            new Keyframe(0.13f, 1.0f),
            new Keyframe(0.25f, 0.95f),
            new Keyframe(0.45f, 0.85f),
            new Keyframe(0.7f, 0.74f),
            new Keyframe(1f, 0.62f));

        public AnimationCurve lateral = new AnimationCurve(
            new Keyframe(0f, 0f),
            new Keyframe(4f, 0.85f),
            new Keyframe(8f, 1.1f),
            new Keyframe(15f, 1.15f),
            new Keyframe(25f, 1.05f),
            new Keyframe(45f, 0.82f),
            new Keyframe(90f, 0.5f));

        public AnimationCurve loadSensitivity = new AnimationCurve(
            new Keyframe(0f, 1.15f),
            new Keyframe(1f, 1f),
            new Keyframe(2f, 0.88f),
            new Keyframe(3f, 0.78f));

        public float referenceLoad = 4000f;

        [Header("Проминание шины (tire deflection)")]
        [Range(50000f, 500000f)] public float tireStiffness = 180000f;
        [Range(500f, 10000f)] public float tireDamping = 3000f;
        [Range(0.005f, 0.1f)] public float maxDeflection = 0.03f;

        [Header("Релаксация")]
        [Range(0.002f, 0.1f)] public float relaxationLongitudinal = 0.01f;
        [Range(0.002f, 0.1f)] public float relaxationLateral = 0.008f;
        public float relaxMotionSpeed = 0.6f;
        public float relaxMotionRate = 60f;

        [Header("Сопротивление качению")]
        [Range(0.002f, 0.06f)] public float rollingResistance = 0.011f;
        public float rollingFadeSpeed = 0.15f;

        [Header("Сцепление у нуля")]
        [Tooltip("Скорость точки контакта (м/с), ниже которой боковая сила шины растёт плавно " +
                 "от нуля, а не переключает знак скачком. Убирает дрожь и «ползание» на стоянке.")]
        [Range(0.02f, 0.5f)] public float gripBlendSpeed = 0.15f;

        [Header("Статическое трение (стоянка)")]
        [Tooltip("Скорость точки контакта (м/с), ниже которой включается упругое трение пятна: " +
                 "машина держится на уклоне, а не ползёт с постоянной скоростью.")]
        [Range(0.05f, 0.6f)] public float stictionSpeed = 0.25f;
        [Tooltip("Смещение пятна контакта (м) до пика сцепления. Меньше — жёстче удержание, " +
                 "больше — плавнее трогание.")]
        [Range(0.005f, 0.1f)] public float stictionTravel = 0.03f;

        [Header("Срыв колеса")]
        [Range(1.05f, 2.5f)] public float spinOverload = 1.6f;
        public float minSpinSpeed = 1f;
        public float slipSpeedFloor = 0.3f;

        [Header("Скоростная нормализация поперечного сцепления")]
        [Tooltip("Множитель поперечного сцепления от скорости точки контакта. " +
                 "X = скорость (м/с), Y = множитель (1 = полное сцепление). " +
                 "На высоких скоростях шина хуже держит бок — занос развивается естественнее.")]
        public AnimationCurve lateralSpeedFalloff = new AnimationCurve(
            new Keyframe(0f, 1f),
            new Keyframe(3f, 1f),
            new Keyframe(10f, 0.95f),
            new Keyframe(20f, 0.85f),
            new Keyframe(35f, 0.72f),
            new Keyframe(50f, 0.6f));
    }

    [System.Serializable]
    public class AssistSpec
    {
        [Header("ABS")]
        [Tooltip("Включатель ABS. Выкл = ABS не трогает тормозной момент, поле abs ниже не читается.")]
        public bool absEnabled = true;
        [Tooltip("Сила ABS. По умолчанию ВЫКЛ (Spintires-style): перетормаживание блокирует колёса.")]
        [Range(0f, 1f)] public float abs = 0f;
        [Tooltip("Минимальная доля тормозного момента, которую ABS оставляет колесу в повороте.")]
        [Range(0.05f, 0.5f)] public float minCorneringBrakeShare = 0.2f;

        [Header("Контроль тяги (TC)")]
        [Tooltip("Включатель TC. Выкл = момент не ограничивается, поле tractionControl ниже не читается.")]
        public bool tractionControlEnabled = true;
        [Tooltip("Сила TC. По умолчанию ВЫКЛ: избыток момента уходит в пробуксовку.")]
        [Range(0f, 1f)] public float tractionControl = 0f;

        [Header("EDL — подтормаживание буксующего колеса")]
        [Tooltip("Включатель EDL. Выкл = буксующее колесо не подтормаживается, поля ниже не читаются.")]
        public bool tractionBrakeEnabled = true;
        [Tooltip("Сила EDL.")]
        [Range(0f, 1f)] public float tractionBrake = 0f;
        public float tractionBrakeTorque = 2400f;
        public bool tractionBrakeAirborne = true;
    }

    [ContextMenu("Штатные системы/Выключить все (Spintires-style)")]
    private void DisableAssists()
    {
        assists.absEnabled = false;
        assists.tractionControlEnabled = false;
        assists.tractionBrakeEnabled = false;
        transmission.speedGovernorEnabled = false;
        MarkDirty();
    }

    [ContextMenu("Штатные системы/Включить все")]
    private void EnableAssists()
    {
        assists.absEnabled = true;
        assists.tractionControlEnabled = true;
        assists.tractionBrakeEnabled = true;
        transmission.speedGovernorEnabled = true;
        MarkDirty();
    }

    private void OnValidate()
    {
        chassis.mass = Mathf.Max(1f, chassis.mass);
        chassis.wheelRadius = Mathf.Max(0.05f, chassis.wheelRadius);
        chassis.wheelWidth = Mathf.Max(0.02f, chassis.wheelWidth);
        chassis.wheelMass = Mathf.Max(1f, chassis.wheelMass);
        chassis.dragArea = Mathf.Max(0f, chassis.dragArea);
        chassis.downforceArea = Mathf.Max(0f, chassis.downforceArea);
        chassis.downforceFrontBias = Mathf.Clamp01(chassis.downforceFrontBias);
        chassis.airborneReactionAccel = Mathf.Max(0f, chassis.airborneReactionAccel);
        chassis.drivelineDragTorque = Mathf.Max(0f, chassis.drivelineDragTorque);
        chassis.wallImpactStiffness = Mathf.Max(0f, chassis.wallImpactStiffness);
        chassis.wallImpactDamping = Mathf.Max(0f, chassis.wallImpactDamping);
        chassis.wallImpactMaxG = Mathf.Max(1f, chassis.wallImpactMaxG);

        suspension.travel = Mathf.Max(0.02f, suspension.travel);
        suspension.springRate = Mathf.Max(0f, suspension.springRate);
        suspension.maxCompressionRate = Mathf.Max(0.5f, suspension.maxCompressionRate);
        suspension.bumpStopRate = Mathf.Max(0f, suspension.bumpStopRate);
        suspension.airborneDroopFraction = Mathf.Clamp(suspension.airborneDroopFraction, 0.3f, 1f);
        suspension.droopReserve = Mathf.Clamp(suspension.droopReserve, 0f, 0.2f);

        ValidateAxle(suspension.frontAxle);
        ValidateAxle(suspension.rearAxle);
        if (suspension.axleOverrides != null)
            for (int i = 0; i < suspension.axleOverrides.Length; i++)
                if (suspension.axleOverrides[i] != null) ValidateAxle(suspension.axleOverrides[i].spec);

        engine.idleRpm = Mathf.Max(100f, engine.idleRpm);
        engine.redlineRpm = Mathf.Max(engine.idleRpm + 200f, engine.redlineRpm);
        engine.launchRpm = Mathf.Clamp(engine.launchRpm, engine.idleRpm, engine.redlineRpm);
        engine.inertia = Mathf.Max(0.01f, engine.inertia);
        engine.rpmFilterTime = Mathf.Max(0.01f, engine.rpmFilterTime);
        engine.engineBrakeMultiplier = Mathf.Max(0f, engine.engineBrakeMultiplier);
        engine.engineBrakeRpmLow = Mathf.Max(0.2f, engine.engineBrakeRpmLow);
        engine.engineBrakeRpmHigh = Mathf.Max(engine.engineBrakeRpmLow + 0.1f, engine.engineBrakeRpmHigh);

        transmission.maxClutchTorque = Mathf.Max(10f, transmission.maxClutchTorque);
        transmission.drivelineInertia = Mathf.Max(0f, transmission.drivelineInertia);
        transmission.maxDrivelineInertiaAtWheel = Mathf.Max(0.1f, transmission.maxDrivelineInertiaAtWheel);
        transmission.airborneDrivelineInertia = Mathf.Clamp01(transmission.airborneDrivelineInertia);
        transmission.lowRangeRatio = Mathf.Max(1f, transmission.lowRangeRatio);
        transmission.shiftUpRpm = Mathf.Max(transmission.shiftDownRpm + 200f, transmission.shiftUpRpm);
        transmission.governorBandKmh = Mathf.Max(1f, transmission.governorBandKmh);
        transmission.speedGovernorKmh = Mathf.Max(0f, transmission.speedGovernorKmh);
        transmission.reverseRatio = Mathf.Clamp(transmission.reverseRatio, 0.5f, 12f);

        if (transmission.forwardRatios == null || transmission.forwardRatios.Length == 0)
            transmission.forwardRatios = new[] { 3.5f, 2f, 1.3f, 1f };
        if (transmission.useDesignSpeeds)
            RebuildRatiosFromDesignSpeeds();

        tire.referenceLoad = Mathf.Max(100f, tire.referenceLoad);
        tire.tireStiffness = Mathf.Max(50000f, tire.tireStiffness);
        tire.tireDamping = Mathf.Max(500f, tire.tireDamping);
        tire.maxDeflection = Mathf.Clamp(tire.maxDeflection, 0.005f, 0.1f);
        tire.slipSpeedFloor = Mathf.Max(0.05f, tire.slipSpeedFloor);
        tire.relaxMotionSpeed = Mathf.Max(0.05f, tire.relaxMotionSpeed);
        tire.relaxMotionRate = Mathf.Max(1f, tire.relaxMotionRate);
        tire.rollingFadeSpeed = Mathf.Max(0.02f, tire.rollingFadeSpeed);
        tire.gripBlendSpeed = Mathf.Clamp(tire.gripBlendSpeed, 0.02f, 0.5f);
        tire.stictionSpeed = Mathf.Clamp(tire.stictionSpeed, 0.05f, 0.6f);
        tire.stictionTravel = Mathf.Clamp(tire.stictionTravel, 0.005f, 0.1f);

        if (tire.lateralSpeedFalloff == null || tire.lateralSpeedFalloff.length == 0)
            tire.lateralSpeedFalloff = new AnimationCurve(
                new Keyframe(0f, 1f), new Keyframe(50f, 0.6f));

        brakes.maxTorque = Mathf.Max(0f, brakes.maxTorque);
        brakes.holdSpeed = Mathf.Max(0.05f, brakes.holdSpeed);

        assists.tractionBrakeTorque = Mathf.Max(0f, assists.tractionBrakeTorque);
    }

    private static void ValidateAxle(AxleSpec a)
    {
        if (a == null) return;
        a.maxArticulationAngle = Mathf.Clamp(a.maxArticulationAngle, 0f, 45f);
        a.articulationStopStiffness = Mathf.Max(0f, a.articulationStopStiffness);
        a.articulationDamping = Mathf.Max(0f, a.articulationDamping);
        a.torsionStiffness = Mathf.Max(0f, a.torsionStiffness);
        a.camberCoupling = Mathf.Clamp01(a.camberCoupling);
        a.arbRebound = Mathf.Max(-1f, a.arbRebound);
        a.arbProgression = Mathf.Clamp(a.arbProgression, 1f, 3f);
    }

    public void RebuildRatiosFromDesignSpeeds()
    {
        var t = transmission;
        if (t.designSpeedsKmh == null || t.designSpeedsKmh.Length == 0) return;
        float r = Mathf.Max(0.05f, chassis.wheelRadius);
        float redline = Mathf.Max(500f, engine.redlineRpm);
        float fd = Mathf.Max(0.1f, t.finalDrive) * Mathf.Max(0.1f, t.highRangeRatio);
        t.forwardRatios = new float[t.designSpeedsKmh.Length];
        for (int i = 0; i < t.designSpeedsKmh.Length; i++)
        {
            float v = Mathf.Max(2f, t.designSpeedsKmh[i]) / 3.6f;
            float total = redline * r / (9.549297f * v);
            t.forwardRatios[i] = Mathf.Max(0.05f, total / fd);
        }
    }

    [ContextMenu("Передачи/Пересчитать ratios из целевых скоростей")]
    private void MenuRebuild()
    {
        RebuildRatiosFromDesignSpeeds();
        MarkDirty();
    }

    private void MarkDirty()
    {
#if UNITY_EDITOR
        UnityEditor.EditorUtility.SetDirty(this);
#endif
    }
}

public sealed class CurveLut
{
    private readonly float[] y;
    private readonly float x0, invStep;
    private readonly int last;
    public float PeakX { get; private set; }
    public float PeakY { get; private set; }

    public CurveLut(AnimationCurve c, float min, float max, int samples)
    {
        samples = Mathf.Max(4, samples);
        x0 = min;
        float x1 = Mathf.Max(min + 1e-4f, max);
        invStep = (samples - 1) / (x1 - x0);
        last = samples - 1;
        y = new float[samples];
        PeakY = float.NegativeInfinity;
        for (int i = 0; i < samples; i++)
        {
            float x = x0 + i / invStep;
            y[i] = c != null ? c.Evaluate(x) : 0f;
            if (y[i] > PeakY) { PeakY = y[i]; PeakX = x; }
        }
        if (PeakY <= 0f) { PeakY = 1f; PeakX = x0 + (x1 - x0) * 0.15f; }
    }

    public float Evaluate(float x)
    {
        if (x <= x0) return y[0];
        float f = (x - x0) * invStep;
        if (f >= last) return y[last];
        int i = (int)f;
        return y[i] + (y[i + 1] - y[i]) * (f - i);
    }

    public float InverseRising(float value)
    {
        if (value <= y[0]) return x0;
        if (value >= PeakY) return PeakX;
        int lo = 0, hi = Mathf.Max(1, Mathf.RoundToInt((PeakX - x0) * invStep));
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (y[mid] < value) lo = mid; else hi = mid;
        }
        float a = y[lo], b = y[hi];
        float t = b - a > 1e-6f ? (value - a) / (b - a) : 0f;
        return x0 + (lo + t) / invStep;
    }
}

public sealed class TireRuntime
{
    public readonly float referenceLoad, relaxLon, relaxLat, rollingResistance;
    public readonly float spinOverload, minSpinSpeed, slipSpeedFloor;
    public readonly float relaxMotionSpeed, relaxMotionRate;
    public readonly float peakKappa, peakLonValue, peakAlphaDeg, peakLatValue, tanPeakAlpha;
    private readonly CurveLut lon, lat, load;

    public TireRuntime(VehicleConfig.TireSpec s)
    {
        referenceLoad = Mathf.Max(100f, s.referenceLoad);
        relaxLon = Mathf.Max(0.002f, s.relaxationLongitudinal);
        relaxLat = Mathf.Max(0.002f, s.relaxationLateral);
        rollingResistance = Mathf.Max(0f, s.rollingResistance);
        spinOverload = Mathf.Max(1.05f, s.spinOverload);
        minSpinSpeed = Mathf.Max(0.1f, s.minSpinSpeed);
        slipSpeedFloor = Mathf.Max(0.05f, s.slipSpeedFloor);
        relaxMotionSpeed = Mathf.Max(0.05f, s.relaxMotionSpeed);
        relaxMotionRate = Mathf.Max(1f, s.relaxMotionRate);
        lon = new CurveLut(s.longitudinal, 0f, 1f, 256);
        lat = new CurveLut(s.lateral, 0f, 90f, 256);
        load = new CurveLut(s.loadSensitivity, 0f, 3f, 128);
        peakKappa = Mathf.Max(0.01f, lon.PeakX);
        peakLonValue = Mathf.Max(0.05f, lon.PeakY);
        peakAlphaDeg = Mathf.Max(0.5f, lat.PeakX);
        peakLatValue = Mathf.Max(0.05f, lat.PeakY);
        tanPeakAlpha = Mathf.Tan(peakAlphaDeg * Mathf.Deg2Rad);
    }

    public float Longitudinal(float absKappa) => lon.Evaluate(absKappa);
    public float Lateral(float absAlphaDeg) => lat.Evaluate(absAlphaDeg);
    public float LoadSensitivity(float ratio) => load.Evaluate(ratio);
    public float SlipAtGrip(float absGrip) => lon.InverseRising(absGrip);
}