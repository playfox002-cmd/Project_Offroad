using System.Collections.Generic;
using UnityEngine;

public sealed class DrivelineWheel
{
    public int axle;
    public bool left, driven = true;
    public float omega, radius = 0.32f, inertia = 1f;
    public bool grounded, ownSpin;
    public float frictionLimit, surfaceMu;
    public float driveTorque, couplingTorque;
    public bool diffLocked, windup;

    [Tooltip("Реактивный момент инерции: колесо принимает момент на раскрутку.")]
    public float inertiaCap;
    [Tooltip("Реактивный момент тормоза EDL — проходит через дифф на второе колесо.")]
    public float edlBrakeTorque;
    [Tooltip("Постоянное сопротивление привода, Н·м.")]
    public float dragTorque;

    /// <summary>
    /// Сколько момента колесо может принять. Вывешенное колесо НЕ ноль:
    /// оно раскручивается (I·α) и через открытый дифф пропускает столько же на второе колесо.
    /// </summary>
    public float ReactionCap
    {
        get
        {
            if (!driven) return 0f;
            float contact = grounded ? frictionLimit * radius : 0f;
            float reaction = inertiaCap + edlBrakeTorque + dragTorque;
            return Mathf.Max(contact, reaction);
        }
    }
}

public sealed class DrivelineAxle
{
    public int index;
    public bool isFront;
    public DrivelineWheel left, right;
    public float AvgOmega => (left.omega + right.omega) * 0.5f;
    public float InertiaSum => left.inertia + right.inertia;
}

public sealed class EngineModule
{
    private VehicleConfig.EngineSpec cfg;
    private CurveLut torque, friction;

    public float Rpm { get; private set; }
    public float CutFactor { get; private set; } = 1f;
    public bool FuelCut { get; private set; }
    public float IdleRpm => cfg.idleRpm;
    public float RedlineRpm => cfg.redlineRpm;
    public float LaunchRpm => cfg.launchRpm;
    public float Inertia => cfg.inertia;
    public float FrictionTorque => friction.Evaluate(Rpm);
    public float EngineBrakeMultiplier => cfg.engineBrakeMultiplier;
    public float EngineBrakeRpmLow => cfg.engineBrakeRpmLow;
    public float EngineBrakeRpmHigh => cfg.engineBrakeRpmHigh;

    public void Init(VehicleConfig.EngineSpec c)
    {
        cfg = c;
        torque = new CurveLut(c.torqueCurve, 0f, c.redlineRpm * 1.05f, 256);
        friction = new CurveLut(c.frictionCurve, 0f, c.redlineRpm * 1.05f, 256);
        Rpm = c.idleRpm; CutFactor = 1f; FuelCut = false;
    }

    public void Step(float dt, float targetRpm, bool locked)
    {
        if (locked) Rpm = Mathf.Clamp(Mathf.Abs(targetRpm), 0f, cfg.redlineRpm);
        else
        {
            float a = 1f - Mathf.Exp(-cfg.rpmResponse * Mathf.Max(0f, dt));
            Rpm = Mathf.Lerp(Rpm, Mathf.Clamp(targetRpm, 0f, cfg.redlineRpm), a);
        }
        CutFactor = Mathf.Clamp01(1f - Mathf.InverseLerp(cfg.redlineRpm - cfg.fuelCutBand, cfg.redlineRpm, Rpm));
        FuelCut = CutFactor <= 0.001f;
    }

    public float DriveTorque(float throttle)
    {
        float indicated = torque.Evaluate(Rpm) * throttle * CutFactor;
        float gov = 0f;
        if (Rpm < cfg.idleRpm)
            gov = cfg.idleGovernorTorque * Mathf.Clamp01((cfg.idleRpm - Rpm) / cfg.idleGovernorBand);
        return indicated + gov;
    }
}

public struct GearboxInput
{
    public float dt, engineRpm, inputRpm, effThrottle, rawThrottle, rawBrake;
    public float fwdSpeed, speedMs, wheelRadius, rangeRatio;
    public int shiftRequest;
    public bool reverseRequest;
    public bool anyWheelGrounded;
}

public struct DrivetrainInput
{
    public float dt, effThrottle, rawThrottle, rawBrake;
    public float fwdSpeed, speedMs, wheelRadius, torqueScale;
    public int shiftRequest;
    public bool reverseRequest, transferRequest, diffLockRequest, centerLockRequest;
    public bool anyWheelGrounded;
}

public sealed class GearboxModule
{
    private VehicleConfig.TransmissionSpec cfg;
    public int Gear = 1;
    public bool Auto;
    public float Clutch;
    public bool Shifting { get; private set; }
    public bool ClutchLocked { get; private set; }
    public float idleRpmRef, redlineRef;

    private int pending;
    private float shiftTimer, cooldown;
    private const float PedalAction = 0.5f, ThrottleEngage = 0.02f, Engaged = 0.9f;
    private const float RadToRpm = 9.549297f;

    public void Init(VehicleConfig.TransmissionSpec c)
    {
        cfg = c; Auto = c.autoByDefault; Gear = 1; Clutch = 0f;
        Shifting = false; ClutchLocked = false; pending = 0; shiftTimer = 0f; cooldown = 0f;
    }

    public float Ratio(int g)
    {
        if (g == 0) return 0f;
        if (g < 0) return -cfg.reverseRatio * cfg.finalDrive;
        return cfg.forwardRatios[Mathf.Clamp(g - 1, 0, cfg.forwardRatios.Length - 1)] * cfg.finalDrive;
    }

    public float CurrentRatio => Ratio(Gear);
    public int ForwardCount => cfg.forwardRatios.Length;

    public float CeilingMs(int g, float rangeRatio, float wheelRadius)
    {
        float ratio = Mathf.Abs(Ratio(g) * rangeRatio);
        if (ratio < 1e-4f || wheelRadius <= 0f) return 0f;
        return redlineRef / (ratio * RadToRpm) * wheelRadius;
    }

    public void Step(in GearboxInput i)
    {
        cooldown = Mathf.Max(0f, cooldown - i.dt);
        if (Shifting)
        {
            shiftTimer -= i.dt;
            if (shiftTimer <= 0f) { Gear = pending; Shifting = false; Clutch = 0f; cooldown = cfg.shiftCooldown; }
        }
        else if (Auto)
        {
            bool nearStop = Mathf.Abs(i.fwdSpeed) < cfg.reverseEngageSpeed;
            if (Gear >= 1 && i.rawBrake > PedalAction && nearStop) BeginShift(-1);
            else if (Gear == -1 && i.rawThrottle > PedalAction && nearStop) BeginShift(1);
            else if (Gear >= 1 && Clutch > Engaged && cooldown <= 0f)
            {
                if (i.effThrottle > cfg.kickdownThreshold && Gear > 1 && DownshiftOk(Gear - 1, i.inputRpm)) BeginShift(Gear - 1);
                else if (ShouldUpshift(in i)) BeginShift(Gear + 1);
                else if (i.engineRpm < cfg.shiftDownRpm && Gear > 1 && DownshiftOk(Gear - 1, i.inputRpm)) BeginShift(Gear - 1);
            }
        }
        else
        {
            if (i.shiftRequest != 0)
            {
                int requested = Gear + i.shiftRequest;
                if (requested >= 1 && requested <= ForwardCount && (requested > Gear || DownshiftOk(requested, i.inputRpm)))
                    BeginShift(requested);
                else if (requested == 0) BeginShift(0);
                else if (requested == -1 && Mathf.Abs(i.fwdSpeed) < cfg.reverseEngageSpeed) BeginShift(-1);
            }
            if (i.reverseRequest && Mathf.Abs(i.fwdSpeed) < cfg.reverseEngageSpeed)
                BeginShift(Gear == -1 ? 1 : -1);
        }

        float clutchTarget;
        if (Shifting || Gear == 0) clutchTarget = 0f;
        else if (i.effThrottle > ThrottleEngage) clutchTarget = 1f;
        // Ключевая правка: сцепление держится замкнутым по RPM только если есть контакт с землёй
        else if (i.inputRpm > idleRpmRef * cfg.antiStallFactor && i.anyWheelGrounded) clutchTarget = 1f;
        else clutchTarget = 0f;

        float engage = cfg.clutchEngageTime;
        if (i.speedMs < 1.4f && i.effThrottle > 0.3f) engage *= 0.5f;
        float time = clutchTarget > Clutch ? engage : cfg.clutchDisengageTime;
        Clutch = Mathf.MoveTowards(Clutch, clutchTarget, i.dt / Mathf.Max(0.01f, time));
        ClutchLocked = !Shifting && Gear != 0 && Clutch > Engaged
                       && Mathf.Abs(i.engineRpm - i.inputRpm) < cfg.clutchLockBand;
    }

    private bool ShouldUpshift(in GearboxInput i)
    {
        if (Gear >= ForwardCount || i.effThrottle <= cfg.minUpshiftThrottle) return false;
        if (i.inputRpm > cfg.shiftUpRpm) return true;
        float ceiling = CeilingMs(Gear, i.rangeRatio, i.wheelRadius);
        return ceiling > 0.01f && i.speedMs > ceiling * cfg.upshiftCeilingFraction;
    }

    private bool DownshiftOk(int target, float inputRpm)
    {
        float cur = Mathf.Abs(CurrentRatio);
        if (cur <= 0f) return true;
        return inputRpm * Mathf.Abs(Ratio(target)) / cur < redlineRef * cfg.downshiftProtection;
    }

    private void BeginShift(int g) { pending = g; shiftTimer = cfg.shiftTime; Shifting = true; }
}

public sealed class TransferCaseModule
{
    private VehicleConfig.TransmissionSpec cfg;
    public TransferMode Mode { get; private set; }
    public bool Engaging { get; private set; }
    public bool DiffLockOn, CenterLockOn;
    private TransferMode target;
    private float timer;

    public void Init(VehicleConfig.TransmissionSpec c)
    {
        cfg = c;
        Mode = IsAllowed(c.defaultMode) ? c.defaultMode : FirstAllowed();
        target = Mode; Engaging = false; timer = 0f; DiffLockOn = false; CenterLockOn = false;
    }

    public float RangeRatio => Mode == TransferMode.FourL ? cfg.lowRangeRatio : cfg.highRangeRatio;
    public bool AwdActive => cfg.driveType == DriveType.AWD && Mode != TransferMode.TwoH;

    public bool IsAllowed(TransferMode m) => m switch
    {
        TransferMode.TwoH => cfg.allow2H,
        TransferMode.FourH => cfg.allow4H,
        TransferMode.FourL => cfg.allow4L,
        _ => false
    };

    private TransferMode FirstAllowed() => cfg.allow2H ? TransferMode.TwoH : cfg.allow4H ? TransferMode.FourH : TransferMode.FourL;

    private static TransferMode Next(TransferMode m) => m switch
    {
        TransferMode.TwoH => TransferMode.FourH,
        TransferMode.FourH => TransferMode.FourL,
        _ => TransferMode.TwoH
    };

    public void CycleMode(float speed)
    {
        var n = Next(Mode);
        for (int k = 0; k < 3 && !IsAllowed(n); k++) n = Next(n);
        Request(n, speed);
    }

    /// <summary>
    /// Запрос режима раздатки. Разрешает смену target во время Engaging,
    /// если новый режим отличается от текущего target — таймер сбрасывается.
    /// </summary>
    public void Request(TransferMode m, float speed)
    {
        if (m == Mode && !Engaging) return;
        if (!IsAllowed(m)) return;
        if (m == target && Engaging) return;  // уже едем туда — no-op
        bool low = m == TransferMode.FourL || Mode == TransferMode.FourL;
        if (speed > (low ? cfg.lowSwitchMaxSpeed : cfg.highSwitchMaxSpeed)) return;
        target = m; timer = cfg.engagementTime; Engaging = true;
    }

    public void ToggleDiffLock() { if (cfg.diffLockAvailable) DiffLockOn = !DiffLockOn; }
    public void ToggleCenterLock() { if (cfg.centerLockAvailable && cfg.driveType == DriveType.AWD) CenterLockOn = !CenterLockOn; }

    public void Step(float dt)
    {
        if (!Engaging) return;
        timer -= dt;
        if (timer <= 0f) { Mode = target; Engaging = false; }
    }
}

public static class Differential
{
    public static float Acceptance(DiffType type, float capA, float capB, float splitA, float bias)
    {
        if (type == DiffType.Locked) return capA + capB;
        if (type == DiffType.LimitedSlip) return Mathf.Min((1f + bias) * Mathf.Min(capA, capB), capA + capB);
        float sa = Mathf.Max(0.01f, splitA), sb = Mathf.Max(0.01f, 1f - splitA);
        return Mathf.Min(capA / sa, capB / sb);
    }

    public static void Distribute(DiffType type, float torqueIn, float splitA, float bias, float preload,
        float lockK, float capA, float capB, float omegaA, float omegaB,
        out float tA, out float tB, out float cA, out float cB)
    {
        cA = cB = 0f;
        if (type == DiffType.Locked)
        {
            float sum = capA + capB;
            tA = sum > 1e-3f ? torqueIn * (capA / sum) : torqueIn * 0.5f;
            tB = torqueIn - tA;
            float c = Mathf.Clamp((omegaB - omegaA) * lockK, -1e5f, 1e5f);
            cA = c; cB = -c;
            return;
        }
        if (type == DiffType.LimitedSlip)
        {
            // Момент делим поровну (на прямой рыскания нет).
            // Разницу скоростей гасит момент трения муфты: он парный (±c), поэтому
            // не даёт момента рыскания. Предел муфты задаёт lsdBiasRatio:
            // медленное колесо получает не больше bias × момента быстрого.
            // Раздача момента блоку скорости — положительная обратная связь:
            // медленное колесо за шаг перекручивалось, момент скакал ±1800 Н·м.
            float T = Mathf.Abs(torqueIn);
            float b = Mathf.Max(1f, bias);
            float share = T > 1e-4f ? Mathf.Min(1f, 2f * Mathf.Min(capA, capB) / T) : 1f;
            tA = torqueIn * 0.5f * share;
            tB = tA;
            float lockMax = Mathf.Max(0f, preload) + T * 0.5f * (b - 1f) / (b + 1f);
            float c = Mathf.Clamp((omegaB - omegaA) * lockK, -lockMax, lockMax);
            cA = c; cB = -c;
            return;
        }
        {
            float sa = Mathf.Max(0.01f, splitA), sb = Mathf.Max(0.01f, 1f - splitA);
            float T = Mathf.Abs(torqueIn);
            float scale = T > 1e-4f ? Mathf.Min(1f, Mathf.Min(capA / (T * sa), capB / (T * sb))) : 1f;
            tA = torqueIn * sa * scale;
            tB = torqueIn * sb * scale;
        }
    }
}

public sealed class DrivetrainSystem
{
    public readonly EngineModule Engine = new EngineModule();
    public readonly GearboxModule Gearbox = new GearboxModule();
    public readonly TransferCaseModule Transfer = new TransferCaseModule();

    private VehicleConfig.TransmissionSpec cfg;
    private readonly List<DrivelineAxle> axles = new List<DrivelineAxle>();
    private readonly List<DrivelineAxle> rear = new List<DrivelineAxle>();
    private DrivelineAxle front;
    private float stepDt = 0.02f;
    private bool warnedAwdNoAxles;

    public float InputRpm { get; private set; }
    public float InputOmega { get; private set; }
    public float TotalRatio { get; private set; }
    public float TransmittedTorque { get; private set; }
    public float EngineBrakeTorque { get; private set; }
    public float WheelTotalTorque { get; private set; }
    public bool Redline => Engine.FuelCut;
    public float DrivelineInertiaAtWheel { get; private set; }
    public float CurrentGearCeilingKmh { get; private set; }
    public float GovernorFactor { get; private set; } = 1f;
    public bool Governing => GovernorFactor < 0.999f;

    private const float RadToRpm = 9.549297f;
    private const float CoastThrottle = 0.05f, WindupOmega = 2f;

    public void Init(VehicleConfig.EngineSpec e, VehicleConfig.TransmissionSpec t, List<DrivelineAxle> list)
    {
        cfg = t;
        axles.Clear(); rear.Clear(); front = null;
        foreach (var a in list) { axles.Add(a); if (a.isFront) front = a; else rear.Add(a); }
        Engine.Init(e);
        Gearbox.Init(t); Gearbox.idleRpmRef = e.idleRpm; Gearbox.redlineRef = e.redlineRpm;
        Transfer.Init(t);
        warnedAwdNoAxles = false;
    }

    public void Step(in DrivetrainInput input)
    {
        float dt = Mathf.Max(1e-5f, input.dt);
        stepDt = dt;
        Transfer.Step(dt);
        if (input.transferRequest) Transfer.CycleMode(input.speedMs);
        if (input.diffLockRequest) Transfer.ToggleDiffLock();
        if (input.centerLockRequest) Transfer.ToggleCenterLock();
        RefreshInputState();
        var gi = new GearboxInput
        {
            dt = dt,
            engineRpm = Engine.Rpm,
            inputRpm = InputRpm,
            effThrottle = input.effThrottle,
            rawThrottle = input.rawThrottle,
            rawBrake = input.rawBrake,
            fwdSpeed = input.fwdSpeed,
            speedMs = input.speedMs,
            wheelRadius = input.wheelRadius,
            rangeRatio = Transfer.RangeRatio,
            shiftRequest = input.shiftRequest,
            reverseRequest = input.reverseRequest,
            anyWheelGrounded = input.anyWheelGrounded
        };
        Gearbox.Step(in gi);
        RefreshInputState();
        CurrentGearCeilingKmh = Gearbox.CeilingMs(Gearbox.Gear, Transfer.RangeRatio, input.wheelRadius) * 3.6f;
        GovernorFactor = 1f;
        if (cfg.speedGovernorEnabled && cfg.speedGovernorKmh > 0f)
        {
            float band = Mathf.Max(1f, cfg.governorBandKmh);
            float kmh = input.speedMs * 3.6f;
            GovernorFactor = 1f - Mathf.Clamp01((kmh - (cfg.speedGovernorKmh - band)) / band);
        }

        // Инерция привода: двигатель + короб/кардан. Короб остаётся связан с колёсами
        // даже при разомкнутом сцеплении — иначе на переключении инерция падает в разы.
        float ratioAbs = Mathf.Abs(TotalRatio);
        float reflectedDrivelineInertia = Gearbox.Gear == 0
            ? 0f
            : (Engine.Inertia * Gearbox.Clutch + Mathf.Max(0f, cfg.drivelineInertia)) * ratioAbs * ratioAbs;
        DrivelineInertiaAtWheel = Mathf.Min(
            reflectedDrivelineInertia,
            Mathf.Max(0.1f, cfg.maxDrivelineInertiaAtWheel));

        float freeRpm = Gearbox.Gear == 0
            ? Engine.IdleRpm + input.rawThrottle * (Engine.RedlineRpm - Engine.IdleRpm)
            : Engine.IdleRpm + input.effThrottle * (Engine.LaunchRpm - Engine.IdleRpm);
        float lockProgress = Mathf.InverseLerp(Engine.IdleRpm * cfg.antiStallFactor,
            Mathf.Max(Engine.LaunchRpm, Engine.IdleRpm + 200f), InputRpm);
        float target = Mathf.Lerp(freeRpm, InputRpm, Gearbox.Clutch * lockProgress);
        Engine.Step(dt, Gearbox.ClutchLocked ? InputRpm : target, Gearbox.ClutchLocked);
        float cap = cfg.maxClutchTorque * Gearbox.Clutch;
        TransmittedTorque = Mathf.Clamp(Engine.DriveTorque(input.effThrottle * GovernorFactor), -cap, cap);
        float wheelTotal = TransmittedTorque * TotalRatio * cfg.efficiency;
        EngineBrakeTorque = 0f;
        if (input.effThrottle < CoastThrottle && Gearbox.Gear != 0
            && !Gearbox.Shifting && !Transfer.Engaging)
        {
            float wheelSpeed = Mathf.Abs(InputOmega) * Mathf.Max(0.01f, input.wheelRadius);
            float motionFade = Mathf.InverseLerp(0.05f, 0.6f, wheelSpeed);
            float rpmFade = Mathf.InverseLerp(Engine.IdleRpm * Engine.EngineBrakeRpmLow,
                                              Engine.IdleRpm * Engine.EngineBrakeRpmHigh, InputRpm);
            float fade = motionFade * rpmFade * Gearbox.Clutch;
            if (fade > 0.001f)
            {
                float friction = Engine.FrictionTorque * Engine.EngineBrakeMultiplier;
                EngineBrakeTorque = Mathf.Min(friction, cap) * fade;
                wheelTotal -= Mathf.Sign(InputOmega) * EngineBrakeTorque * ratioAbs * cfg.efficiency;
            }
        }
        if (Gearbox.Gear == 0 || Transfer.Engaging) wheelTotal = 0f;
        WheelTotalTorque = wheelTotal * Mathf.Max(0f, input.torqueScale);
        DistributeToWheels(WheelTotalTorque);
    }

    private void RefreshInputState()
    {
        TotalRatio = Gearbox.CurrentRatio * Transfer.RangeRatio;
        InputOmega = ComputeInputOmega();
        InputRpm = Mathf.Abs(InputOmega * TotalRatio) * RadToRpm;
    }

    private float ComputeInputOmega()
    {
        float sum = 0f, weight = 0f;
        foreach (var a in axles)
        {
            float w = NominalShare(a);
            if (w <= 0f) continue;
            sum += a.AvgOmega * w; weight += w;
        }
        return weight > 0f ? sum / weight : 0f;
    }

    private float RearWeight(int i)
    {
        var w = cfg.rearAxleWeights;
        if (w != null && w.Length == rear.Count && rear.Count > 0)
        {
            float sum = 0f;
            for (int k = 0; k < w.Length; k++) sum += Mathf.Max(0f, w[k]);
            if (sum > 1e-4f) return Mathf.Max(0f, w[i]) / sum;
        }
        return 1f / Mathf.Max(1, rear.Count);
    }

    private float NominalShare(DrivelineAxle a)
    {
        if (cfg.driveType == DriveType.FWD) return a.isFront ? 1f : 0f;
        int ri = rear.IndexOf(a);
        float rw = ri >= 0 ? RearWeight(ri) : 0f;
        if (cfg.driveType == DriveType.RWD || !Transfer.AwdActive) return a.isFront ? 0f : rw;
        return a.isFront ? cfg.frontTorqueSplit : (1f - cfg.frontTorqueSplit) * rw;
    }

    private DiffType AxleDiff(DrivelineAxle a)
    {
        if (Transfer.DiffLockOn && cfg.diffLockAvailable) return DiffType.Locked;
        return a.isFront ? cfg.frontDiff : cfg.rearDiff;
    }

    private float AxleAcceptance(DrivelineAxle a)
    {
        var t = AxleDiff(a);
        float l = a.left.ReactionCap, r = a.right.ReactionCap;
        if (t == DiffType.Open) return 2f * Mathf.Min(l, r);
        return Differential.Acceptance(t, l, r, 0.5f, cfg.lsdBiasRatio);
    }

    /// <summary>
    /// Если наблюдаются колебания при жёсткой блокировке на высоких ω —
    /// уменьшите lockCouplingStiffness в конфиге.
    /// </summary>
    private static float Deadbeat(float ia, float ib, float dt, float configured)
    {
        ia = Mathf.Max(1e-3f, ia); ib = Mathf.Max(1e-3f, ib);
        return Mathf.Min(configured, 2f * ia * ib / (ia + ib) / Mathf.Max(1e-5f, dt));
    }

    private void DistributeToWheels(float total)
    {
        foreach (var a in axles)
        {
            a.left.driveTorque = a.right.driveTorque = 0f;
            a.left.couplingTorque = a.right.couplingTorque = 0f;
            a.left.diffLocked = a.right.diffLocked = false;
            a.left.windup = a.right.windup = false;
        }
        float fT = 0f, rT = 0f, cF = 0f, cR = 0f;

        // Защитные ветки для AWD без осей — иначе момент уходит «в никуда».
        if (cfg.driveType == DriveType.AWD && front == null && rear.Count == 0)
        {
            if (!warnedAwdNoAxles)
            {
                Debug.LogWarning("[Drivetrain] AWD без осей (front=null, rear пуст) — момент потерян. Проверьте компоновку машины.");
                warnedAwdNoAxles = true;
            }
        }
        else if (cfg.driveType == DriveType.FWD || (cfg.driveType == DriveType.AWD && rear.Count == 0))
        {
            fT = total;
        }
        else if (cfg.driveType == DriveType.RWD || !Transfer.AwdActive || (cfg.driveType == DriveType.AWD && front == null))
        {
            rT = total;
        }
        else
        {
            float fCap = front != null ? AxleAcceptance(front) : 0f;
            float rCap = 0f, iR = 0f, wR = 0f;
            foreach (var a in rear) { rCap += AxleAcceptance(a); iR += a.InertiaSum; wR += a.AvgOmega; }
            wR /= Mathf.Max(1, rear.Count);
            var ct = Transfer.CenterLockOn && cfg.centerLockAvailable ? DiffType.Locked : cfg.centerDiff;
            float kC = Deadbeat(front != null ? front.InertiaSum : 1f, iR, stepDt, cfg.lockCouplingStiffness);
            Differential.Distribute(ct, total, cfg.frontTorqueSplit, cfg.lsdBiasRatio, cfg.lsdPreload, kC,
                fCap, rCap, front != null ? front.AvgOmega : 0f, wR, out fT, out rT, out cF, out cR);
        }

        if (front != null) DistributeAxle(front, fT);
        for (int i = 0; i < rear.Count; i++) DistributeAxle(rear[i], rT * RearWeight(i));
        if (front != null && Mathf.Abs(cF) > 1e-4f)
        { front.left.couplingTorque += cF * 0.5f; front.right.couplingTorque += cF * 0.5f; }
        if (rear.Count > 0 && Mathf.Abs(cR) > 1e-4f)
        {
            float per = cR / (2f * rear.Count);
            foreach (var a in rear) { a.left.couplingTorque += per; a.right.couplingTorque += per; }
        }
    }

    private void DistributeAxle(DrivelineAxle a, float torqueIn)
    {
        var type = AxleDiff(a);
        float capL = a.left.ReactionCap, capR = a.right.ReactionCap;
        float k = Deadbeat(a.left.inertia, a.right.inertia, stepDt, cfg.lockCouplingStiffness);
        Differential.Distribute(type, torqueIn, 0.5f, cfg.lsdBiasRatio, cfg.lsdPreload, k,
            capL, capR, a.left.omega, a.right.omega, out float tL, out float tR, out float cL, out float cR);
        if (!a.left.driven) { tL = 0f; cL = 0f; }
        if (!a.right.driven) { tR = 0f; cR = 0f; }
        a.left.driveTorque = tL; a.right.driveTorque = tR;
        a.left.couplingTorque = cL; a.right.couplingTorque = cR;
        a.left.diffLocked = a.right.diffLocked = type == DiffType.Locked;
        bool windup = type == DiffType.Locked && a.left.grounded && a.right.grounded
                      && Mathf.Abs(a.left.omega - a.right.omega) > WindupOmega
                      && Mathf.Min(a.left.surfaceMu, a.right.surfaceMu) > cfg.windupMinMu;
        a.left.windup = a.right.windup = windup;
    }
}