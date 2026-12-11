using System.Collections.Generic;
using UnityEngine;

/// <summary>Режим качения колеса: свободное качение, буксовка, юз.</summary>
public enum WheelMode { Rolling, Spinning, Locked }

/// <summary>Параметры подвески и шины, которые Vehicle собирает один раз на шаг физики.</summary>
public struct WheelSuspensionParams
{
    public float springK, damperC, damperR;
    public float kTire, cTire, tireForceMax;
    public float unsprungMass, gravityUp;
    public float travel, stroke, preloadComp, scale;
    public float maxCompressionRate;
    public float bumpStopFraction, bumpStopRate, bumpStopDamping, bumpStopExponent;
    public float loadDamperClamp, damperDeadzone;
    public AnimationCurve springProgression;
}

/// <summary>
/// Одно колесо машины. Компонент висит на объекте колеса и хранит всё, что относится
/// к этому колесу: позу, ход подвески, вертикальную динамику (грунт → шина → колесо →
/// стойка → кузов), состояние пятна контакта и визуал.
/// Vehicle только вызывает его методы и складывает силы на кузов.
/// </summary>
[AddComponentMenu("Vehicles/Wheel")]
public class Wheel : MonoBehaviour
{
    [Header("Колесо")]
    [Tooltip("Имя колеса для логов, HUD и отладочного рекордера.")]
    public string wheelName = "Wheel";
    [Tooltip("Transform меша колеса в статической позе. Пусто = этот объект.")]
    public Transform visual;
    public bool isSteering;
    public bool isMotor = true;
    public int axleIndex;
    [Tooltip("Смещение крепления подвески относительно визуала.")]
    public Vector3 suspensionOffset;
    [Range(0.25f, 4f)] public float springScale = 1f;
    [Range(0.25f, 4f)] public float damperScale = 1f;
    [Tooltip("Пустой GameObject-маркер под колесом — точка начала следа.")]
    public Transform skidMarkPoint;
    [Tooltip("Временная отладка: рисовать веер контактных лучей в окне Scene (только в Play).")]
    public bool drawContactFan;

    // ─────────────────────────── Состояние ───────────────────────────

    [HideInInspector] public DrivelineWheel dl;
    [HideInInspector] public Rigidbody probeBody;
    [HideInInspector] public MeshCollider probeCollider;
    // Твёрдый коллайдер колеса: выпуклый цилиндр по форме покрышки. null, если выключен.
    [HideInInspector] public MeshCollider hardCollider;
    // Коллайдер поверхности под колесом (последний скана): с ним твёрдый коллайдер не сталкивается.
    [HideInInspector] public Collider groundCollider;
    [HideInInspector] public Vector3 baseLocalPos;
    [HideInInspector] public Quaternion baseLocalRot = Quaternion.identity;
    [HideInInspector] public float extension, spinDeg, omega, shownOmega;
    [HideInInspector] public bool grounded;
    [HideInInspector] public float compression, compressionRate;
    [HideInInspector] public float load, camberDeg;
    // Вертикальная степень свободы колеса: неподрессоренная масса между шиной и стойкой.
    [HideInInspector] public float hubDisp, hubVel, bodyUp, groundUp;
    // Силы по звеньям цепи: пружина/демпфер → кузов, шина → грунт, упор хода.
    [HideInInspector] public float springForce, damperForce, strutForce, chassisForce;
    // Шина: радиальная деформация и нормальная сила пятна контакта.
    [HideInInspector] public float tireDefl, tireForce;
    // Расстояние от крепления стойки до поверхности вдоль оси стойки (сэмпл кадра).
    [HideInInspector] public float groundDist;
    [HideInInspector] public bool groundValid, clamped, poseReady;
    [HideInInspector] public Vector3 contactPoint, contactNormal;
    [HideInInspector] public Rigidbody groundBody;
    [HideInInspector] public Vector3 groundVelocity;
    [HideInInspector] public SurfaceContact surf;
    [HideInInspector] public float loadSens = 1f;
    [HideInInspector] public float sinkage, mudPack, muNoise = 1f, muPeak;
    [HideInInspector] public float surfaceResistance;
    [HideInInspector] public Vector3 fwd, right;
    [HideInInspector] public float vLong, vLat, contactSpeed, slipSpeed, kappa, alphaDeg, displayKappa;
    [HideInInspector] public float driveTorque;
    [HideInInspector] public float gx, gy, prevGy, frictionUsage;
    // Упругая деформация пятна контакта для статического трения (м).
    [HideInInspector] public float stDispLat, stDispLon;
    [HideInInspector] public float speedLatFactor = 1f;
    [HideInInspector] public float steerDeg, brakeTorque, edlBrake, handbrakeTorque;
    [HideInInspector] public WheelMode mode;
    [HideInInspector] public bool absActive, absWithinPeak, handbrakeApplied, edlActive;
    [HideInInspector] public bool climbing;
    [HideInInspector] public Vector3 climbForce;
    [HideInInspector] public bool isLeft, ackValid;
    [HideInInspector] public float ackWheelbase, ackHalfTrack;
    [HideInInspector] public bool reboundLimited;

    private Vehicle owner;
    // Коллайдеры поверхности, с которыми твёрдый коллайдер колеса не сталкивается.
    // Держим список, чтобы вернуть столкновение, когда колесо с них съехало.
    private readonly List<Collider> ignoredTerrain = new List<Collider>(8);
    private static readonly Collider[] overlapHits = new Collider[32];
    // Размер меша твёрдого коллайдера, который сейчас стоит: 0 = ещё не создан.
    private float tireRadius, tireWidth;
    private readonly List<RaycastHit> hitBuffer = new List<RaycastHit>(16);
    private readonly RaycastHit[] groundHits = new RaycastHit[8];

    private static readonly Dictionary<(int, int), Mesh> probeMeshes = new Dictionary<(int, int), Mesh>();
    private static readonly Vector3 ProbePark = new Vector3(0f, -30000f, 0f);
    private const float ScanMargin = 0.1f;
    // Пятно контакта: веер лучей из центра колеса, как в референсе (Multi-Raycast).
    // 6 углов × 3 поперечных ряда = 18 лучей. Углы идут от вертикали в обе стороны
    // в плоскости качения, поэтому колесо «видит» бугор до того, как он под центром.
    private const int ContactFanAngles = 6;
    private const int ContactFanWidths = 3;
    private const float ContactFanArc = 0.75f;      // половина веера, рад (~43°)
    private const float ContactFanWidthSpan = 0.7f; // доля полуширины покрышки
    // Скорость, с которой пятно подтягивает поверхность, м/с (в масштабе машины):
    // шина сглатывает кромку, а не бьёт в неё.
    private const float ContactRiseRate = 5f;
    private const float ContactFallRate = 30f;
    // Доля, на которую нормаль контакта подтягивается к новой за шаг: у кромки ящика
    // нормаль меняется скачком, а кузов не должен получать удар.
    private const float NormalBlend = 0.35f;
    // Постоянные времени силы шины, секунды: сила растёт за десятки миллисекунд,
    // как у настоящей резины, а не мгновенно, как у стального катка.
    private const float TireRiseTau = 0.03f;
    private const float TireFallTau = 0.006f;
    // На удар шина набирает силу почти сразу: время роста падает с TireRiseTau
    // до TireImpactTau, когда скорость деформации доходит до ImpactDeflRate.
    // Иначе на падении с высоты колесо успевает уйти под землю.
    private const float TireImpactTau = 0.005f;
    private const float ImpactDeflRate = 1.5f;
    // Потолок силы на ободе: когда шина сжата до предела, колесо держит диск,
    // и потолок силы поднимается до RimForceCap от обычного.
    private const float RimForceCap = 6f;

    public string WheelName => string.IsNullOrEmpty(wheelName) ? name : wheelName;
    public Vehicle Owner => owner;
    public Transform Visual => visual ? visual : transform;
    public Vector3 MountLocal => baseLocalPos + suspensionOffset;
    public Vector3 VisualLocal => MountLocal - Vector3.up * extension;

    // ─────────────────────────── Инициализация ───────────────────────────

    /// <summary>Привязка к машине: статическая поза, ось привода, пробник и твёрдый коллайдер.</summary>
    public void Initialize(Vehicle ownerVehicle, float initialDisp, int index)
    {
        owner = ownerVehicle;
        if (!visual) visual = transform;
        baseLocalPos = owner.transform.InverseTransformPoint(visual.position);
        baseLocalRot = Quaternion.Inverse(owner.transform.rotation) * visual.rotation;
        isLeft = baseLocalPos.x < -0.001f;
        fwd = owner.transform.forward;
        right = owner.transform.right;

        // Стартовая поза — на ограничителе отбоя, единая точка для воздуха и контакта.
        extension = initialDisp / Mathf.Max(0.001f, owner.Scale);
        hubDisp = initialDisp;
        hubVel = 0f;
        groundDist = owner.SuspensionStroke + owner.WheelRadius;

        dl = new DrivelineWheel
        {
            axle = axleIndex,
            left = isLeft,
            driven = isMotor,
            radius = owner.WheelRadius,
            inertia = owner.WheelInertia
        };

        var ch = owner.Config.chassis;
        CreateProbe(ch.wheelRadius, ch.wheelWidth, index);
        // Твёрдое тело колеса нужно для правильного контакта со стенами и ящиками.
        if (ch.wheelHardCollider) CreateTireCollider();
    }

    private void CreateProbe(float wheelRadius, float wheelWidth, int index)
    {
        var go = new GameObject($"{owner.name}_{WheelName}_Probe{index}");
        go.hideFlags = HideFlags.DontSave;
        go.layer = owner.gameObject.layer;
        go.transform.position = ProbePark;
        probeBody = go.AddComponent<Rigidbody>();
        probeBody.isKinematic = true;
        probeBody.useGravity = false;
        probeBody.interpolation = RigidbodyInterpolation.None;
        probeBody.collisionDetectionMode = CollisionDetectionMode.Discrete;
        probeCollider = go.AddComponent<MeshCollider>();
        probeCollider.sharedMesh = GetProbeMesh(wheelRadius, wheelWidth);
        probeCollider.convex = true;
        probeCollider.isTrigger = false;
    }

    /// <summary>
    /// Твёрдое тело колеса: выпуклый цилиндр ровно по размеру покрышки.
    /// Колесо упирается в стену или ящик там, где кончается резина, а не после
    /// того, как визуал уже прошёл сквозь них. Трение нулевое: тягу дают только шины.
    /// </summary>
    private void CreateTireCollider()
    {
        var go = new GameObject($"{owner.name}_TireCollider_{WheelName}");
        go.hideFlags = HideFlags.DontSave;
        go.layer = owner.gameObject.layer;
        go.transform.SetParent(owner.transform, false);
        go.transform.localPosition = baseLocalPos;
        var mc = go.AddComponent<MeshCollider>();
        mc.convex = true;
        tireRadius = HardColliderRadius();
        tireWidth = HardColliderWidth();
        mc.sharedMesh = GetProbeMesh(tireRadius, tireWidth);
        mc.isTrigger = false;
        mc.sharedMaterial = GetHardColliderMaterial();
        hardCollider = mc;
        IgnoreOwnerColliders();
    }

    // Размеры в локальном пространстве машины: коллайдер — её дочерний объект, масштаб
    // кузова применится сам. Поэтому масштаб здесь не учитываем (owner.WheelRadius уже с ним).
    private float HardColliderRadius()
    {
        var ch = owner.Config.chassis;
        float k = Mathf.Clamp(ch.wheelHardColliderScale, 0.5f, 1f);
        return Mathf.Max(0.02f, ch.wheelRadius * k);
    }

    private float HardColliderWidth() => Mathf.Max(0.02f, owner.Config.chassis.wheelWidth);

    /// <summary>
    /// Коллайдер колеса — часть того же тела, что и кузов. С кузовом и с другими коллайдерами
    /// колёс он сталкиваться не должен, иначе машина опирается на жёсткие цилиндры.
    /// Игнорируем сразу при создании: порядок создания колёс тогда не важен.
    /// </summary>
    private void IgnoreOwnerColliders()
    {
        if (!hardCollider) return;
        foreach (var c in owner.GetComponentsInChildren<Collider>(true))
            if (c && c != hardCollider) Physics.IgnoreCollision(hardCollider, c);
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
    /// Ставит коллайдер в центр колеса и поворачивает вместе с рулём.
    /// Вызывается после подвески, когда поза колеса уже известна.
    /// </summary>
    public void UpdateHardCollider()
    {
        if (!hardCollider) return;
        var t = hardCollider.transform;
        t.localPosition = VisualLocal;
        t.localRotation = Quaternion.Euler(0f, steerDeg, 0f);
        SyncTerrainIgnore();
        // Меш меняем только когда изменился размер колеса, а не каждый шаг физики.
        float r = HardColliderRadius(), w = HardColliderWidth();
        if (Mathf.Abs(r - tireRadius) > 1e-4f || Mathf.Abs(w - tireWidth) > 1e-4f)
        {
            tireRadius = r; tireWidth = w;
            hardCollider.sharedMesh = GetProbeMesh(r, w);
        }
    }

    public void Dispose()
    {
        if (probeBody) Destroy(probeBody.gameObject);
        if (hardCollider) Destroy(hardCollider.gameObject);
        probeBody = null;
        probeCollider = null;
        hardCollider = null;
        ignoredTerrain.Clear();
        tireRadius = tireWidth = 0f;
    }

    /// <summary>
    /// Твёрдый цилиндр колеса не должен сталкиваться с проходимой поверхностью
    /// (земля, капсулы, кубы-горки). Раньше он сталкивался, и колесо работало как
    /// квадратный камень: упиралось в кромку, застревало, переворачивало кузов.
    /// Опору на грунте целиком считает шина (мягкая пружина), а цилиндр остаётся
    /// только для стен и ящиков.
    /// Столкновение возвращаем, когда колесо уже вышло из коллайдера: иначе PhysX
    /// выталкивает вдавленный цилиндр и даёт толчок.
    /// </summary>
    private void SyncTerrainIgnore()
    {
        if (!hardCollider || !owner) return;
        Vector3 center = hardCollider.transform.position;
        float r = owner.WheelRadius * 1.1f + 0.05f;
        int n = Physics.OverlapSphereNonAlloc(center, r, overlapHits,
            owner.DrivableLayers, QueryTriggerInteraction.Ignore);

        for (int i = ignoredTerrain.Count - 1; i >= 0; i--)
        {
            var col = ignoredTerrain[i];
            if (!col) { ignoredTerrain.RemoveAt(i); continue; }
            bool stillInside = false;
            for (int k = 0; k < n; k++)
                if (overlapHits[k] == col) { stillInside = true; break; }
            if (stillInside) continue;
            if (!ClearOf(col)) continue;
            Physics.IgnoreCollision(hardCollider, col, false);
            ignoredTerrain.RemoveAt(i);
        }

        for (int k = 0; k < n; k++)
        {
            var col = overlapHits[k];
            if (!col || col == hardCollider || owner.OwnsCollider(col)) continue;
            if (ignoredTerrain.Contains(col)) continue;
            if (ignoredTerrain.Count >= 24) break;
            Physics.IgnoreCollision(hardCollider, col, true);
            ignoredTerrain.Add(col);
        }
    }

    /// <summary>Центр колеса дальше своего радиуса от коллайдера, то есть колесо из него вышло.</summary>
    private bool ClearOf(Collider other)
    {
        if (!hardCollider || !other) return true;
        Vector3 c = hardCollider.transform.position;
        Vector3 near = other.ClosestPoint(c);
        float r = owner ? owner.WheelRadius : tireRadius;
        return (near - c).sqrMagnitude > r * r;
    }

    // ─────────────────────────── Грунт ───────────────────────────

    /// <summary>
    /// Геометрия контакта: луч вдоль стойки находит поверхность и её расстояние от крепления.
    /// Скан больше не даёт силу: он только говорит, где земля. Силу считает шина в StepSuspension.
    /// </summary>
    public void SampleGround(Vector3 up)
    {
        groundValid = false;
        groundCollider = null;
        groundBody = null; groundVelocity = Vector3.zero;
        climbing = false; climbForce = Vector3.zero;
        surfaceResistance = 0f;

        // Ниже ограничителя отбоя колесо физически не дотягивается.
        float scan = owner.SuspensionStroke + owner.WheelRadius + ScanMargin * owner.Scale;
        Vector3 mount = owner.transform.TransformPoint(MountLocal);
        if (ScanContact(mount, -up, scan, out float target, out RaycastHit hit, out Vector3 normal))
        {
            groundValid = true;
            // Первый скан: колесо ставим на грунт без удара, а не на упор отбоя.
            if (!poseReady)
            {
                groundDist = target;
                hubDisp = Mathf.Clamp(groundDist - owner.WheelRadius, 0f, owner.SuspensionStroke);
                hubVel = 0f;
                contactNormal = normal;
                poseReady = true;
            }
            else
            {
                // Шина сглатывает кромку: поверхность подтягивается к замеру с
                // ограниченной скоростью, а не встаёт на неё за один шаг.
                float dt = Time.fixedDeltaTime;
                // Но падающий кузов должен догоняться сразу. Иначе замер поверхности
                // отстаёт от реальности (за шаг кузов проходит больше, чем успевает
                // подтянуться groundDist), шина недосчитывает деформацию — и колесо
                // проваливается под землю.
                float closing = Mathf.Max(0f, -bodyUp);
                float rate = (target < groundDist ? ContactRiseRate + closing : ContactFallRate)
                             * owner.Scale * dt;
                groundDist = Mathf.MoveTowards(groundDist, target, rate);
                // Нормаль к кромке меняется скачком — сглаживаем её во времени,
                // иначе сила опоры в кузов бьёт боком.
                contactNormal = Vector3.Lerp(contactNormal, normal, NormalBlend).normalized;
            }
            contactPoint = hit.point;
            groundCollider = hit.collider;
            groundBody = hit.collider.attachedRigidbody;
            if (groundBody && !groundBody.isKinematic)
                groundVelocity = groundBody.GetPointVelocity(hit.point);
            surf = owner.ResolveSurface(hit.collider, hit.point);
        }
        else
        {
            // Колесо в воздухе: старый контакт не используем.
            groundDist = scan;
            contactNormal = up;
            contactPoint = mount - up * (hubDisp + owner.WheelRadius);
            surf = owner.DefaultContact();
            sinkage = Mathf.MoveTowards(sinkage, 0f, Time.fixedDeltaTime);
        }
    }

    /// <summary>
    /// Пятно контакта веером лучей из центра колеса. Лучи расходятся в плоскости
    /// качения на ±ContactFanArc и стоят в трёх рядах по ширине покрышки (18 лучей).
    /// Колесо — диск радиуса R: луч, попавший ближе R от центра, это вдавливание.
    /// Берём самый близкий луч: он и есть точка опоры. Веер ловит кромку ящика или
    /// капсулу сбоку, поэтому колесо въезжает по дуге, а не бьёт под центром.
    /// </summary>
    private bool ScanContact(Vector3 mount, Vector3 down, float scan,
        out float dist, out RaycastHit hit, out Vector3 normal)
    {
        hit = default;
        normal = -down;
        dist = scan;
        ContactFanFrame(mount, down, out Vector3 center, out Vector3 roll, out Vector3 lateral,
            out float halfWidth);
        // Дальше этого луч ничего полезного не найдёт.
        float reach = ContactFanReach;

        bool found = false;
        float best = float.MaxValue;
        for (int w = 0; w < ContactFanWidths; w++)
        {
            Vector3 origin = ContactFanOrigin(center, lateral, halfWidth, w);
            for (int i = 0; i < ContactFanAngles; i++)
            {
                Vector3 dir = ContactFanDir(down, roll, i);
                if (!FindGround(origin, dir, reach, out RaycastHit h)) continue;
                // Самый короткий луч — самый глубокий контакт.
                if (found && h.distance >= best) continue;
                best = h.distance;
                hit = h;
                normal = h.normal.sqrMagnitude < 0.5f ? -dir : h.normal;
                found = true;
            }
        }
        if (!found) return false;
        // Расстояние от крепления стойки до поверхности: R даёт касание без
        // деформации, меньше R — вдавливание шины (его считает StepSuspension).
        dist = Mathf.Max(0f, hubDisp + best);
        return true;
    }

    /// <summary>Дальность веера: ход подвески, диаметр колеса и запас.</summary>
    private float ContactFanReach =>
        owner.SuspensionStroke + owner.WheelRadius * 2f + ScanMargin * owner.Scale;

    /// <summary>
    /// Кадр веера. Центр колеса, а не крепление стойки: так веер повторяет профиль
    /// покрышки и видит бугор, который ещё подходит под шину. Roll — ось качения,
    /// lateral — поперёк покрышки, halfWidth — полуширина ряда лучей.
    /// </summary>
    private void ContactFanFrame(Vector3 mount, Vector3 down,
        out Vector3 center, out Vector3 roll, out Vector3 lateral, out float halfWidth)
    {
        center = mount + down * hubDisp;
        roll = Vector3.ProjectOnPlane(owner.transform.forward, down);
        roll = roll.sqrMagnitude > 1e-6f ? roll.normalized : Vector3.zero;
        lateral = Vector3.Cross(down, roll);
        lateral = lateral.sqrMagnitude > 1e-6f ? lateral.normalized : Vector3.zero;
        halfWidth = Mathf.Max(0.02f, owner.WheelWidth) * ContactFanWidthSpan * 0.5f;
    }

    /// <summary>Начало луча: центр колеса, сдвинутый на ряд w по ширине покрышки.</summary>
    private static Vector3 ContactFanOrigin(Vector3 center, Vector3 lateral, float halfWidth, int w)
    {
        float lat = ContactFanWidths == 1 ? 0f
            : (w / (float)(ContactFanWidths - 1) * 2f - 1f) * halfWidth;
        return center + lateral * lat;
    }

    /// <summary>Направление луча: наклон i в плоскости качения (a = 0 — вниз).</summary>
    private static Vector3 ContactFanDir(Vector3 down, Vector3 roll, int i)
    {
        float a = ContactFanAngles == 1 ? 0f
            : (i / (float)(ContactFanAngles - 1) * 2f - 1f) * ContactFanArc;
        return down * Mathf.Cos(a) + roll * Mathf.Sin(a);
    }

    /// <summary>
    /// Ближайшая поверхность вдоль луча, кроме своих коллайдеров.
    /// Луч проходит через собственный твёрдый коллайдер колеса: без этой проверки
    /// грунт терялся, шина не работала, и машина стояла на жёстких цилиндрах.
    /// </summary>
    private bool FindGround(Vector3 mount, Vector3 down, float scan, out RaycastHit hit)
    {
        int n = Physics.RaycastNonAlloc(mount, down, groundHits, scan, owner.DrivableLayers, QueryTriggerInteraction.Ignore);
        hit = default;
        bool found = false;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (!h.collider || owner.OwnsCollider(h.collider)) continue;
            if (!found || h.distance < hit.distance) { hit = h; found = true; }
        }
        return found;
    }

    // ─────────────────────────── Вертикальная динамика ───────────────────────────

    /// <summary>
    /// Один подшаг вертикальной динамики колеса. Цепочка: грунт → шина → колесо
    /// (неподрессоренная масса) → пружина и демпфер → кузов. Каждое звено получает
    /// свою силу, поэтому масса распределена по всей машине, а не висит на кузове.
    /// </summary>
    public void StepSuspension(float h, in WheelSuspensionParams p)
    {
        float soft = Mathf.Clamp01(surf.softness);
        float k = p.springK * springScale * (1f - soft);
        float c = p.damperC * damperScale * (1f + soft);
        float r = p.damperR * damperScale * (1f + soft);

        // Сжатие стойки и скорость сжатия (колесо идёт вверх = сжатие).
        float comp = Mathf.Clamp(p.travel - hubDisp, 0f, p.travel);
        float compRate = Mathf.Clamp(-hubVel, -p.maxCompressionRate, p.maxCompressionRate);
        float cStop = Mathf.Max(0f, comp - p.preloadComp);
        float x01 = Mathf.Clamp01(cStop / Mathf.Max(1e-4f, p.stroke));
        float prog = p.springProgression != null && p.springProgression.length > 0
            ? Mathf.Max(0f, p.springProgression.Evaluate(x01)) : 1f;
        float spring = comp * k * prog;

        // Прогрессивный отбойник сжатия.
        float bump = 0f, bumpDamp = 0f;
        float stopTravel = p.stroke * p.bumpStopFraction;
        if (stopTravel > 1e-4f && p.bumpStopRate > 0f)
        {
            float pen = cStop - (p.stroke - stopTravel);
            if (pen > 0f)
            {
                float t = Mathf.Clamp01(pen / stopTravel);
                bump = p.bumpStopRate * springScale * p.scale * pen
                       * Mathf.Pow(t, p.bumpStopExponent - 1f);
                if (compRate > 0f)
                    bumpDamp = compRate * p.bumpStopDamping * damperScale * t;
            }
        }

        // Демпфер без «мёртвой зоны»: минимальная доля отбоя работает всегда.
        float damper = bumpDamp;
        float absRate = Mathf.Abs(compRate);
        if (absRate > 1e-5f)
        {
            float fade = Mathf.Clamp01(absRate / Mathf.Max(1e-4f, p.damperDeadzone));
            float coef = Mathf.Max((compRate > 0f ? c : r) * fade, 0.25f * r);
            damper += compRate * coef;
        }

        // Стойка не тянет кузов вниз: на отбое работает упор хода, а не пружина.
        springForce = spring + bump;
        damperForce = damper;
        strutForce = Mathf.Clamp(spring + bump + damper, 0f, p.springK * p.travel * p.loadDamperClamp);

        // Шина: деформация берётся из геометрии контакта, сила идёт в пятно и на грунт.
        float tireN = 0f, defl = 0f, deflRate = 0f;
        if (groundValid)
        {
            // Мять шину можно до самого радиуса: дальше держит диск колеса.
            defl = Mathf.Clamp(hubDisp + owner.WheelRadius - groundDist, 0f, owner.WheelRadius);
            if (defl > 1e-5f)
            {
                // Скорость деформации: ход колеса вниз (+) и опускание кузова к земле
                // (bodyUp < 0) обе увеличивают деформацию, подъём кузова — уменьшает.
                deflRate = hubVel - bodyUp + groundUp;
                // Мягкой шина остаётся, пока сила не дошла до потолка: это и есть сжатие
                // kTire*defl = tireForceMax. Дальше сжатие идёт по ободу, и потолок силы
                // растёт до RimForceCap. Без этого на падении с высоты сила запирается
                // на мягком пределе, шина «кончается», колесо уходит под землю.
                float softLimit = Mathf.Min(owner.WheelRadius,
                    p.tireForceMax / Mathf.Max(1f, p.kTire));
                float rim01 = Mathf.Clamp01((defl - softLimit) /
                    Mathf.Max(1e-4f, owner.WheelRadius - softLimit));
                float cap = p.tireForceMax * Mathf.Lerp(1f, RimForceCap, rim01);
                tireN = Mathf.Clamp(p.kTire * defl + p.cTire * deflRate, 0f, cap);
            }
        }
        tireDefl = defl;
        // Время роста силы: на удар (быстрое сжатие) оно плавно падает до TireImpactTau.
        float riseTau = Mathf.Lerp(TireRiseTau, TireImpactTau,
            Mathf.Clamp01(Mathf.Abs(deflRate) / ImpactDeflRate));
        float tau = tireN > tireForce ? riseTau : TireFallTau;
        tireForce += (tireN - tireForce) * (1f - Mathf.Exp(-h / tau));

        // Неподрессоренная масса колеса: hubDisp растёт вниз (отбой), поэтому стойка
        // удлиняет ход, шина укорачивает, своё вес колеса всегда тянет вниз.
        float accel = (strutForce - tireForce) / p.unsprungMass - p.gravityUp;
        hubVel += accel * h;
        hubDisp += hubVel * h;

        // Жёсткие пределы хода. В упоре сила идёт в кузов напрямую: иначе на отбое
        // вывешенное колесо своей предварительной пружиной тянуло бы кузов вверх.
        clamped = false;
        if (hubDisp > p.stroke)
        {
            hubDisp = p.stroke;
            if (hubVel > 0f) hubVel = 0f;
            clamped = true;
        }
        else if (hubDisp < 0f)
        {
            hubDisp = 0f;
            if (hubVel < 0f) hubVel = 0f;
            clamped = true;
        }
        chassisForce = clamped ? tireForce + p.unsprungMass * p.gravityUp : strutForce;
    }

    // ─────────────────────────── Свип пробником ───────────────────────────

    /// <summary>Свип коллайдером колеса. Нужен для зацепа за препятствие. Возвращает число попаданий.</summary>
    public int Sweep(Vector3 origin, Quaternion rot, Vector3 dir, float distance, List<RaycastHit> outHits)
    {
        if (!probeBody) return 0;
        probeBody.position = origin;
        probeBody.rotation = rot;
        var raw = probeBody.SweepTestAll(dir, distance, QueryTriggerInteraction.Ignore);
        probeBody.position = ProbePark;
        hitBuffer.Clear();
        Vector3 dirN = dir.sqrMagnitude > 1e-8f ? dir.normalized : Vector3.down;
        for (int i = 0; i < raw.Length; i++)
        {
            var h = raw[i];
            if (h.collider == null || h.distance < 0f) continue;
            if (owner.OwnsCollider(h.collider)) continue;
            if ((owner.DrivableLayers.value & (1 << h.collider.gameObject.layer)) == 0) continue;
            if (h.distance <= 1e-5f)
            {
                h.distance = 0f;
                if (h.normal.sqrMagnitude < 0.5f) h.normal = -dirN;
                h.point = origin;
            }
            hitBuffer.Add(h);
        }
        outHits.Clear();
        outHits.AddRange(hitBuffer);
        return hitBuffer.Count;
    }

    // ─────────────────────────── Отладка веера ───────────────────────────

    /// <summary>
    /// Временная отладка: рисует те же 18 лучей веера, что и ScanContact.
    /// Красный — луч попал ближе радиуса (шина сжата), зелёный — просто касание,
    /// жёлтый — попадание дальше радиуса, серый — луч ничего не нашёл.
    /// Работает только в Play: до Initialize у колеса нет владельца и размеров.
    /// </summary>
    private void OnDrawGizmos()
    {
        if (!drawContactFan || !Application.isPlaying || !owner) return;
        Vector3 down = -owner.transform.up;
        Vector3 mount = owner.transform.TransformPoint(MountLocal);
        ContactFanFrame(mount, down, out Vector3 center, out Vector3 roll, out Vector3 lateral,
            out float halfWidth);
        float reach = ContactFanReach;
        float R = owner.WheelRadius;

        for (int w = 0; w < ContactFanWidths; w++)
        {
            Vector3 origin = ContactFanOrigin(center, lateral, halfWidth, w);
            for (int i = 0; i < ContactFanAngles; i++)
            {
                Vector3 dir = ContactFanDir(down, roll, i);
                if (FindGround(origin, dir, reach, out RaycastHit h))
                {
                    Gizmos.color = h.distance < R ? Color.red : Color.green;
                    Gizmos.DrawLine(origin, h.point);
                    Gizmos.DrawSphere(h.point, 0.01f);
                }
                else
                {
                    Gizmos.color = Color.grey;
                    Gizmos.DrawLine(origin, origin + dir * reach);
                }
            }
        }
        // Контур покрышки в плоскости качения: видно, где лучи заканчиваются.
        Gizmos.color = Color.cyan;
        Gizmos.DrawWireSphere(center, R);
    }

    // ─────────────────────────── Визуал ───────────────────────────

    private void LateUpdate()
    {
        if (!owner || !owner.Config || !owner.isActiveAndEnabled) return;
        float dt = Time.deltaTime;
        spinDeg = Mathf.Repeat(spinDeg + shownOmega * Mathf.Rad2Deg * dt, 360f);
        var t = Visual;
        if (!t) return;
        t.position = owner.transform.TransformPoint(VisualLocal);
        // Вращаем вокруг реальной оси колеса из baseLocalRot.
        Vector3 axleAxisLocal = baseLocalRot * Vector3.right;
        Quaternion spin = Quaternion.AngleAxis(spinDeg, axleAxisLocal);
        t.rotation = owner.transform.rotation
                     * Quaternion.Euler(0f, steerDeg, 0f)
                     * Quaternion.Euler(0f, 0f, camberDeg)
                     * spin
                     * baseLocalRot;
        UpdateSkidMarker();
    }

    private void UpdateSkidMarker()
    {
        if (skidMarkPoint == null) return;
        Vector3 wheelBottom = owner.transform.TransformPoint(VisualLocal);
        if (Physics.Raycast(wheelBottom, Vector3.down, out RaycastHit hit,
            owner.SuspensionStroke + owner.SuspensionSafetyOffset + 0.5f, owner.DrivableLayers))
        {
            skidMarkPoint.position = hit.point + hit.normal * 0.01f;
        }
        else if (grounded)
        {
            skidMarkPoint.position = contactPoint + contactNormal * 0.01f;
        }
        else
        {
            skidMarkPoint.position = wheelBottom;
        }
    }

    // ─────────────────────────── Меш пробника ───────────────────────────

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
        // 32 грани вместо 16: профиль покрышки гладкий, колесо не «шагает» по граням.
        const int N = 32;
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

    /// <summary>Сброс статических кэшей между сессиями play-mode без домена reload.</summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticCaches()
    {
        probeMeshes.Clear();
    }
}
