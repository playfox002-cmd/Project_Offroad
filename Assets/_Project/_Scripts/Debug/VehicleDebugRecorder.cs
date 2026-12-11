using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// Отладочный сборщик данных. Пишет в файлы всё, что нужно для разбора физики:
/// кадровый CSV по кузову и колёсам, лог событий (отрывы, срывы, удары, раскачка),
/// сводку со сценой, конфигом и параметрами Rigidbody.
/// Папка: Application.persistentDataPath/VehicleDebug/session_&lt;дата&gt;_&lt;объект&gt;/
/// F8 — старт/стоп записи, F9 — метка в логе. Сам по себе лог не пишется:
/// запись включается вручную (F8 или меню компонента) или флагом recordOnStart.
/// </summary>
[AddComponentMenu("Vehicles/Vehicle Debug Recorder")]
[RequireComponent(typeof(Vehicle))]
[DefaultExecutionOrder(1000)]
public class VehicleDebugRecorder : MonoBehaviour
{
    [Header("Запись")]
    [Tooltip("Начинать запись автоматически при старте Play. По умолчанию выключено: без этого флага файлы не создаются.")]
    public bool recordOnStart = false;
    [Tooltip("Писать каждый N-й шаг физики. 1 = каждый шаг FixedUpdate.")]
    [Range(1, 20)] public int sampleEveryNthStep = 1;
    [Tooltip("Сброс буфера на диск, с. 0 = только в конце сессии.")]
    public float flushInterval = 1f;
    [Tooltip("Подпапка внутри Application.persistentDataPath.")]
    public string subFolder = "VehicleDebug";

    [Header("Экран")]
    [Tooltip("Показывать путь к файлам и состояние записи на экране.")]
    public bool showOnScreen = true;
    [Tooltip("Автоматически добавлять рекордер на все машины в сцене.")]
    public static bool autoAttach = true;
    // Главный выключатель отладки. false — рекордер не добавляется, клавиши не работают,
    // файлы не создаются. Меняется из кода до старта Play.
    public static bool debugEnabled = true;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private Vehicle vehicle;
    private bool recording;
    private string sessionDir;
    private StreamWriter frames, events, summary;
    private readonly StringBuilder row = new StringBuilder(2048);
    private readonly StringBuilder eventText = new StringBuilder(256);

    private int step;
    private int frameRows;
    private float nextFlush;
    private float startTime;
    // Сводка пишется после инициализации машины: сразу после старта Play колёс ещё нет.
    private bool summaryPending;
    private string startReason;

    // Статистика и детекторы аномалий.
    private float maxSpeed, maxVLat, maxYawRate, maxRoll, maxHubVel, maxSink;
    private float maxSlope, maxBodyTilt;
    private float maxLoad, minLoad = float.MaxValue, maxTireForce, maxChassisForce;
    private int eventCount, airEvents, spinEvents, clampEvents;
    private bool[] prevGrounded;
    private int[] prevMode;
    private bool[] prevClamped;
    private float[] prevHubVel;
    private int[] hubFlips;
    private float[] hubFlipTimer;
    private float lastRestEvent, lastDriftEvent, lastShakeEvent, lastAirEvent;

    private static readonly string[] ModeNames = { "ROLL", "SPIN", "LOCK" };

    // ─────────────────────────── Автозапуск ───────────────────────────

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void AttachToVehicles()
    {
        if (!debugEnabled || !autoAttach) return;
        var cars = UnityEngine.Object.FindObjectsByType<Vehicle>(FindObjectsSortMode.None);
        foreach (var car in cars)
            if (!car.TryGetComponent(out VehicleDebugRecorder _))
                car.gameObject.AddComponent<VehicleDebugRecorder>();
    }

    private void Awake()
    {
        vehicle = GetComponent<Vehicle>();
    }

    private void OnEnable()
    {
        if (debugEnabled && recordOnStart) StartRecording("автостарт");
    }

    // Ручной старт и стоп без клавиш: правой кнопкой по компоненту в Play.
    [ContextMenu("Начать запись")]
    private void MenuStartRecording() => StartRecording("меню компонента");

    [ContextMenu("Остановить запись")]
    private void MenuStopRecording() => StopRecording("меню компонента");

    public void ToggleRecording()
    {
        if (recording) StopRecording("F8");
        else StartRecording("F8");
    }

    public bool IsRecording => recording;

    private void OnDisable()
    {
        StopRecording("выключение объекта / стоп Play");
    }

    private void OnApplicationQuit()
    {
        StopRecording("выход из приложения");
    }

    private void Update()
    {
        ProcessHotkeys();
        if (!recording) return;
        if (flushInterval > 0f && Time.unscaledTime >= nextFlush)
        {
            nextFlush = Time.unscaledTime + flushInterval;
            FlushFiles();
        }
    }

    private void FixedUpdate()
    {
        if (!recording || !vehicle || !vehicle.Body) return;
        if (summaryPending)
        {
            if (vehicle.WheelCount <= 0) return;
            summaryPending = false;
            WriteSummary(startReason);
            frames.WriteLine(BuildHeader());
            ResetStats();
        }
        step++;
        if (sampleEveryNthStep > 1 && step % sampleEveryNthStep != 0) return;
        WriteFrame();
        DetectEvents();
    }

    // ─────────────────────────── Клавиши ───────────────────────────

    private void ProcessHotkeys()
    {
        if (!debugEnabled) return;
#if ENABLE_INPUT_SYSTEM
        var kb = UnityEngine.InputSystem.Keyboard.current;
        if (kb == null) return;
        if (kb.f8Key.wasPressedThisFrame) ToggleRecording();
        if (recording && kb.f9Key.wasPressedThisFrame) LogEvent("--- метка пользователя ---");
#endif
    }

    // ─────────────────────────── Файлы ───────────────────────────

    public void StartRecording(string reason)
    {
        if (recording || !vehicle) return;
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv);
            string root = Path.Combine(Application.persistentDataPath, subFolder);
            string safeName = string.Join("_", gameObject.name.Split(Path.GetInvalidFileNameChars()));
            sessionDir = Path.Combine(root, $"session_{stamp}_{safeName}");
            Directory.CreateDirectory(sessionDir);

            frames = new StreamWriter(Path.Combine(sessionDir, "frames.csv"), false, Encoding.UTF8);
            events = new StreamWriter(Path.Combine(sessionDir, "events.txt"), false, Encoding.UTF8);
            summary = new StreamWriter(Path.Combine(sessionDir, "summary.txt"), false, Encoding.UTF8);

            step = frameRows = eventCount = 0;
            startTime = Time.fixedTime;
            nextFlush = Time.unscaledTime + flushInterval;
            ResetStats();
            // Сводка и шапка CSV — на первом шаге физики, когда машина уже собрана.
            summaryPending = true;
            startReason = reason;
            recording = true;
            Debug.Log($"[VehicleDebug] Запись лога: {sessionDir}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[VehicleDebug] Не удалось начать запись: {e.Message}");
        }
    }

    public void StopRecording(string reason)
    {
        if (!recording) return;
        recording = false;
        try
        {
            if (vehicle && vehicle.Body) WriteFrame();
            LogEvent($"--- стоп записи: {reason} ---");
            summary?.WriteLine();
            summary?.WriteLine("════════ ИТОГИ СЕССИИ ════════");
            summary?.WriteLine($"Причина остановки : {reason}");
            summary?.WriteLine($"Время записи, с   : {Time.fixedTime - startTime:F2}");
            summary?.WriteLine($"Кадров записано   : {frameRows}");
            summary?.WriteLine($"Событий           : {eventCount}");
            summary?.WriteLine($"Макс. скорость    : {maxSpeed * 3.6f:F1} km/h");
            summary?.WriteLine($"Макс. |vLat|      : {maxVLat:F3} m/s");
            summary?.WriteLine($"Макс. рыскание    : {maxYawRate:F1} deg/s");
            summary?.WriteLine($"Макс. крен / дифферент: {maxRoll:F1} deg");
            summary?.WriteLine($"Макс. наклон кузова к грунту: {maxBodyTilt:F1} deg");
            summary?.WriteLine($"Макс. уклон под колёсами: {maxSlope:F1} deg");
            summary?.WriteLine($"Макс. |hubVel|    : {maxHubVel:F2} m/s");
            summary?.WriteLine($"Макс. погружение  : {maxSink * 100f:F2} cm");
            summary?.WriteLine($"Fz: min {minLoad:F0} N, max {maxLoad:F0} N");
            summary?.WriteLine($"Макс. F шины      : {maxTireForce:F0} N");
            summary?.WriteLine($"Макс. F стойки    : {maxChassisForce:F0} N");
            summary?.WriteLine($"Отрывов колеса    : {airEvents}");
            summary?.WriteLine($"Вход в буксовку   : {spinEvents}");
            summary?.WriteLine($"Упоров хода       : {clampEvents}");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[VehicleDebug] Ошибка при закрытии лога: {e.Message}");
        }
        FlushFiles();
        frames?.Dispose(); frames = null;
        events?.Dispose(); events = null;
        summary?.Dispose(); summary = null;
        Debug.Log($"[VehicleDebug] Лог закрыт: {sessionDir}");
    }

    private void FlushFiles()
    {
        try
        {
            frames?.Flush(); events?.Flush(); summary?.Flush();
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[VehicleDebug] Ошибка сброса на диск: {e.Message}");
        }
    }

    // ─────────────────────────── Сводка ───────────────────────────

    private void WriteSummary(string reason)
    {
        var b = new StringBuilder(8192);
        b.AppendLine("════════ СВОДКА СЕССИИ ════════");
        b.AppendLine($"Старт          : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        b.AppendLine($"Причина старта : {reason}");
        b.AppendLine($"Сцена          : {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}");
        b.AppendLine($"Объект         : {gameObject.name}");
        b.AppendLine($"Unity          : {Application.unityVersion}, {Application.platform}");
        b.AppendLine($"Путь данных    : {Application.persistentDataPath}");
        b.AppendLine($"fixedDeltaTime : {Time.fixedDeltaTime:F4} s ({1f / Mathf.Max(1e-4f, Time.fixedDeltaTime):F1} Hz)");
        b.AppendLine($"timeScale      : {Time.timeScale:F2}");
        b.AppendLine($"gravity        : {Physics.gravity:F3}");
        b.AppendLine($"maxDepenetrationVelocity: {Physics.defaultMaxDepenetrationVelocity:F2}");
        b.AppendLine($"solverIterations: {Physics.defaultSolverIterations}, solverVelocityIterations: {Physics.defaultSolverVelocityIterations}");
        b.AppendLine($"Колёс          : {vehicle.WheelCount}, радиус: {vehicle.WheelRadius:F3}, ход: {vehicle.SuspensionTravel:F3}");
        b.AppendLine($"Порог опрокидывания: {vehicle.RolloverThresholdG:F2} g");

        var rb = vehicle.Body;
        if (rb)
        {
            b.AppendLine();
            b.AppendLine("─── Rigidbody кузова ───");
            b.AppendLine($"mass            : {rb.mass:F2} kg");
            b.AppendLine($"linearDamping   : {rb.linearDamping:F3}");
            b.AppendLine($"angularDamping  : {rb.angularDamping:F3}");
            b.AppendLine($"interpolation   : {rb.interpolation}");
            b.AppendLine($"collisionDetect : {rb.collisionDetectionMode}");
            b.AppendLine($"constraints     : {rb.constraints}");
            b.AppendLine($"centerOfMass    : {rb.centerOfMass:F3} (local)");
            b.AppendLine($"worldCenterOfMass: {rb.worldCenterOfMass:F3}");
            b.AppendLine($"inertiaTensor   : {rb.inertiaTensor:F3}");
            b.AppendLine($"isKinematic     : {rb.isKinematic}, useGravity: {rb.useGravity}");
            b.AppendLine($"position        : {rb.position:F3}");
            b.AppendLine($"rotation(euler) : {rb.rotation.eulerAngles:F2}");
        }

        var cfg = vehicle.Config;
        if (cfg)
        {
            b.AppendLine();
            b.AppendLine("─── Конфиг (JSON) ───");
            try { b.AppendLine(JsonUtility.ToJson(cfg, true)); }
            catch (Exception e) { b.AppendLine($"не удалось сериализовать: {e.Message}"); }
        }

        b.AppendLine();
        b.AppendLine("─── Коллайдеры машины ───");
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            b.Append($"  {col.name} [{col.GetType().Name}] enabled={col.enabled} trigger={col.isTrigger}");
            if (col is BoxCollider bc) b.Append($" size={bc.size:F3} center={bc.center:F3}");
            if (col is SphereCollider sc) b.Append($" radius={sc.radius:F3} center={sc.center:F3}");
            if (col is CapsuleCollider cc) b.Append($" radius={cc.radius:F3} height={cc.height:F3}");
            b.AppendLine($" material={(col.sharedMaterial ? col.sharedMaterial.name : "-")}");
            var sp = col.GetComponent<SurfaceProperties>();
            if (sp && sp.surface) b.AppendLine($"    поверхность: {sp.surface.name}");
        }

        b.AppendLine();
        b.AppendLine("─── КОЛЁСА ───");
        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            var d = vehicle.GetWheelDebugData(i);
            b.AppendLine($"  {d.name}: ось {d.axleIndex}, ведущее={d.driven}, рулевое={d.steering}, " +
                        $"позиция={d.wheelPos:F3}, земля={(string.IsNullOrEmpty(d.groundName) ? "-" : d.groundName)}");
        }

        b.AppendLine();
        b.AppendLine("─── Rigidbody в сцене ───");
        var bodies = UnityEngine.Object.FindObjectsByType<Rigidbody>(FindObjectsSortMode.None);
        foreach (var other in bodies)
        {
            if (!other) continue;
            b.AppendLine($"  {other.name}: mass={other.mass:F2}, kinematic={other.isKinematic}, " +
                        $"sleeping={other.IsSleeping()}, pos={other.position:F2}, " +
                        $"vel={other.linearVelocity.magnitude:F2} m/s, angVel={other.angularVelocity.magnitude:F2} rad/s");
        }

        b.AppendLine();
        b.AppendLine("─── Прочие машины ───");
        foreach (var car in UnityEngine.Object.FindObjectsByType<Vehicle>(FindObjectsSortMode.None))
        {
            if (car == vehicle) continue;
            b.AppendLine($"  {car.name}: {car.SpeedKmh:F1} km/h, колёс {car.WheelCount}");
        }

        summary.Write(b.ToString());
        summary.Flush();
    }

    // ─────────────────────────── CSV ───────────────────────────

    private string BuildHeader()
    {
        var b = new StringBuilder(1024);
        // Скорости и угловые скорости — в осях машины: справа / вверх / вперёд.
        b.Append("t;frame;speed_kmh;v_right;v_up;v_fwd;w_right;w_up;w_fwd;posY;roll;pitch;yaw;");
        b.Append("grounded;thr;brk;hbk;steer;gear;rpm;wheelTq;burnout;");
        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            string n = vehicle.GetWheelDebugData(i).name;
            b.Append($"{n}_gnd;{n}_mode;{n}_Fz;{n}_mu;{n}_alpha;{n}_kappa;{n}_vLong;{n}_vLat;");
            b.Append($"{n}_omega;{n}_slip;{n}_use;{n}_sink;{n}_defl;{n}_hubDisp;{n}_hubVel;");
            b.Append($"{n}_spring;{n}_damper;{n}_strut;{n}_chassis;{n}_tireF;{n}_gdist;");
            b.Append($"{n}_steer;{n}_driveTq;{n}_brkTq;{n}_flags;");
        }
        return b.ToString();
    }

    private void WriteFrame()
    {
        var rb = vehicle.Body;
        if (!rb) return;
                    Vector3 vLocal = transform.InverseTransformDirection(rb.linearVelocity);
        Vector3 wLocal = transform.InverseTransformDirection(rb.angularVelocity) * Mathf.Rad2Deg;
        BodyTilt(out float rollDeg, out float pitchDeg);


        row.Clear();
        N(Time.fixedTime); I(step); N(rb.linearVelocity.magnitude * 3.6f);
        N(vLocal.x); N(vLocal.y); N(vLocal.z);
        N(wLocal.x); N(wLocal.y); N(wLocal.z);
        N(rb.position.y); N(rollDeg); N(pitchDeg); N(Mathf.DeltaAngle(0f, rb.rotation.eulerAngles.y));
        I(vehicle.GroundedWheels);
        N(vehicle.ThrottleInput); N(vehicle.BrakeInput); N(vehicle.HandbrakeInput); N(vehicle.SteerAngleDeg);
        I(vehicle.GearIndex); N(vehicle.EngineRpm); N(vehicle.WheelTorqueTotal); N(vehicle.Burnout);

        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            var d = vehicle.GetWheelDebugData(i);
            I(d.grounded ? 1 : 0); I(d.mode);
            N(d.load); N(d.muPeak); N(d.alphaDeg); N(d.kappa);
            N(d.vLong); N(d.vLat); N(d.omega); N(d.slipSpeed);
            N(d.frictionUsage); N(d.sinkage * 100f); N(d.tireDefl * 100f);
            N(d.hubDisp * 100f); N(d.hubVel);
            N(d.springForce); N(d.damperForce); N(d.strutForce);
            N(d.chassisForce); N(d.tireForce); N(d.groundDist);
            N(d.steerDeg); N(d.driveTorque); N(d.brakeTorque);
            int flags = (d.clamped ? 1 : 0) | (d.reboundLimited ? 2 : 0) | (d.climbing ? 4 : 0)
                        | (d.grounded ? 8 : 0) | (d.driven ? 16 : 0) | (d.steering ? 32 : 0);
            I(flags);
        }

        frames.WriteLine(row.ToString());
        frameRows++;

        // Накопление статистики.
        float speed = rb.linearVelocity.magnitude;
        maxSpeed = Mathf.Max(maxSpeed, speed);
        maxVLat = Mathf.Max(maxVLat, Mathf.Abs(vLocal.x));
        maxYawRate = Mathf.Max(maxYawRate, Mathf.Abs(wLocal.y));
        maxRoll = Mathf.Max(maxRoll, Mathf.Abs(rollDeg));
        GroundNormal(out Vector3 gndUp);
        maxBodyTilt = Mathf.Max(maxBodyTilt, Vector3.Angle(transform.up, gndUp));
        maxSlope = Mathf.Max(maxSlope, Vector3.Angle(gndUp, Vector3.up));
        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            var d = vehicle.GetWheelDebugData(i);
            maxHubVel = Mathf.Max(maxHubVel, Mathf.Abs(d.hubVel));
            maxSink = Mathf.Max(maxSink, d.sinkage);
            maxLoad = Mathf.Max(maxLoad, d.load);
            if (d.grounded) minLoad = Mathf.Min(minLoad, d.load);
            maxTireForce = Mathf.Max(maxTireForce, Mathf.Abs(d.tireForce));
            maxChassisForce = Mathf.Max(maxChassisForce, Mathf.Abs(d.chassisForce));
        }
    }

    private void ResetStats()
    {
        maxSpeed = maxVLat = maxYawRate = maxRoll = maxHubVel = maxSink = 0f;
        maxSlope = maxBodyTilt = 0f;
        maxLoad = maxTireForce = maxChassisForce = 0f;
        minLoad = float.MaxValue;
        airEvents = spinEvents = clampEvents = 0;
        int n = Mathf.Max(1, vehicle.WheelCount);
        prevGrounded = new bool[n];
        prevMode = new int[n];
        prevClamped = new bool[n];
        prevHubVel = new float[n];
        hubFlips = new int[n];
        hubFlipTimer = new float[n];
    }

    // Крен и дифферент кузова по осям. Не зависят от рыскания (в отличие от углов Эйлера).
    private void BodyTilt(out float rollDeg, out float pitchDeg)
    {
        Vector3 up = transform.up;
        Vector3 fwd = transform.forward;
        float flat = new Vector2(fwd.x, fwd.z).magnitude;
        pitchDeg = Mathf.Atan2(fwd.y, flat) * Mathf.Rad2Deg;
        rollDeg = Mathf.Atan2(transform.right.y, Mathf.Max(1e-3f, up.y)) * Mathf.Rad2Deg;
    }

    // Средняя нормаль грунта по колёсам: показывает уклон, на котором стоит машина.
    private void GroundNormal(out Vector3 normal)
    {
        Vector3 sum = Vector3.zero;
        int n = 0;
        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            var d = vehicle.GetWheelDebugData(i);
            if (!d.grounded) continue;
            sum += d.contactNormal;
            n++;
        }
        normal = n > 0 && sum.sqrMagnitude > 1e-4f ? sum.normalized : Vector3.up;
    }

    // ─────────────────────────── События ───────────────────────────

    private void DetectEvents()
    {
        if (prevGrounded == null || prevGrounded.Length != vehicle.WheelCount) ResetStats();
        var rb = vehicle.Body;
        float speed = rb.linearVelocity.magnitude;
        Vector3 vLocal = transform.InverseTransformDirection(rb.linearVelocity);
        Vector3 wLocal = transform.InverseTransformDirection(rb.angularVelocity) * Mathf.Rad2Deg;
        float now = Time.fixedTime;

        GroundNormal(out Vector3 groundUp);
        float slopeDeg = Vector3.Angle(groundUp, Vector3.up);

        // Боковой снос на малой скорости — «машина едет сама в сторону». Уклон пишем рядом:
        // на склоне снос объясняется гравитацией, а не ошибкой шин.
        if (speed < 2f && Mathf.Abs(vLocal.x) > 0.05f && now - lastDriftEvent > 0.5f)
        {
            lastDriftEvent = now;
            LogEvent($"боковой снос на малой скорости: v_right={vLocal.x:F3} m/s, speed={speed:F3} m/s, уклон={slopeDeg:F1} deg");
        }
        // Вращение на месте без ввода.
        if (speed < 0.5f && Mathf.Abs(wLocal.y) > 5f && now - lastRestEvent > 0.5f)
        {
            lastRestEvent = now;
            LogEvent($"вращение на месте: yaw={wLocal.y:F1} deg/s, speed={speed:F3} m/s");
        }
        // Раскачка кузова. Считаем наклон к грунту: на уклоне кузов наклонён целиком,
        // и мировой угол крена вводит в заблуждение (при рыскании он вообще не равен крену).
        float bodyTiltDeg = Vector3.Angle(transform.up, groundUp);
        if (bodyTiltDeg > 8f && speed < 1f && now - lastShakeEvent > 0.5f)
        {
            lastShakeEvent = now;
            LogEvent($"крен кузова к грунту: {bodyTiltDeg:F1} deg, уклон={slopeDeg:F1} deg");
        }

        for (int i = 0; i < vehicle.WheelCount; i++)
        {
            var d = vehicle.GetWheelDebugData(i);
            string nm = string.IsNullOrEmpty(d.name) ? $"wheel{i}" : d.name;

            if (d.grounded != prevGrounded[i] && now - lastAirEvent > 0.25f)
            {
                lastAirEvent = now;
                airEvents++;
                LogEvent(d.grounded
                    ? $"{nm}: касание земли, Fz={d.load:F0} N, defl={d.tireDefl * 100f:F1} cm, hubVel={d.hubVel:F2}"
                    : $"{nm}: отрыв от земли, hubVel={d.hubVel:F2}, gdist={d.groundDist:F3}");
            }
            if (d.mode != prevMode[i])
            {
                if (d.mode == 1) spinEvents++;
                LogEvent($"{nm}: режим {ModeNames[Mathf.Clamp(prevMode[i], 0, 2)]} → {ModeNames[Mathf.Clamp(d.mode, 0, 2)]}, " +
                      $"κ={d.kappa:F2}, vLong={d.vLong:F2}, ω={d.omega:F1}");
            }
            if (d.clamped != prevClamped[i])
            {
                if (d.clamped) clampEvents++;
                LogEvent($"{nm}: упор хода {(d.clamped ? "ВКЛ" : "выкл")}, hubDisp={d.hubDisp * 100f:F2} cm, " +
                      $"F_стойки={d.strutForce:F0} N");
            }

            // Раскачка колеса: частая смена знака вертикальной скорости.
            float t = now - hubFlipTimer[i];
            hubFlipTimer[i] = now;
            if (t > 1e-4f && prevHubVel[i] != 0f && Mathf.Sign(d.hubVel) != Mathf.Sign(prevHubVel[i])
                && Mathf.Abs(d.hubVel) > 0.05f)
            {
                hubFlips[i]++;
            }
            prevHubVel[i] = d.hubVel;
            if (hubFlips[i] >= 15 && now - lastShakeEvent > 1f)
            {
                lastShakeEvent = now;
                LogEvent($"{nm}: тряска колеса, смен знака hubVel за шаг: {hubFlips[i]}");
                hubFlips[i] = 0;
            }

            prevGrounded[i] = d.grounded;
            prevMode[i] = d.mode;
            prevClamped[i] = d.clamped;
        }
    }

    private void LogEvent(string text)
    {
        if (!recording) return;
        eventCount++;
        eventText.Clear();
        eventText.Append('[').Append(Time.fixedTime.ToString("F3", Inv)).Append("] ")
                 .Append(text);
        events?.WriteLine(eventText.ToString());
    }

    // ─────────────────────────── Форматирование ───────────────────────────

    private void N(float v)
    {
        if (float.IsNaN(v) || float.IsInfinity(v)) row.Append("nan");
        else row.Append(v.ToString("0.####", Inv));
        row.Append(';');
    }

    private void I(int v) { row.Append(v.ToString(Inv)); row.Append(';'); }

    // ─────────────────────────── GUI ───────────────────────────

    private void OnGUI()
    {
        if (!showOnScreen) return;
        if (Event.current.type != EventType.Repaint) return;
        const float w = 560f;
        var rect = new Rect(Screen.width - w - 10f, 10f, w,
            recording ? 74f : 46f);
        GUI.Box(rect, GUIContent.none);
        var style = GUI.skin.label;
        style.wordWrap = true;
        GUI.Label(new Rect(rect.x + 6f, rect.y + 4f, w - 12f, 20f),
            recording
                ? $"DEBUG LOG ● {frameRows} кадров, {eventCount} событий   [F8 стоп] [F9 метка]"
                : "DEBUG LOG ○ не пишется, файлов нет   [F8 — начать запись]");
        GUI.Label(new Rect(rect.x + 6f, rect.y + 24f, w - 12f, 40f),
            string.IsNullOrEmpty(sessionDir) ? "файлы: ещё не созданы" : $"файлы: {sessionDir}");
    }
}
