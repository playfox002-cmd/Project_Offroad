using UnityEngine;
using UnityEngine.InputSystem;

public class CameraOrbit : MonoBehaviour
{
    public enum CameraMode
    {
        [Tooltip("Орбита вокруг цели. Камера всегда смотрит в pivot.")]
        Orbit,
        [Tooltip("Свободное вращение. Камера крутится независимо, но всё равно следует за целью по позиции.")]
        FreeLook
    }

    [Header("Mode")]
    public CameraMode mode = CameraMode.Orbit;

    [Header("Target")]
    [Tooltip("Цель камеры (кузов машины). Pivot считается от неё. Без цели pivot — от позиции самой камеры.")]
    public Transform target;

    [Header("Look")]
    public float sensitivity = 2.5f;
    public float minPitch = -35f;
    public float maxPitch = 60f;

    [Header("Rotation Smoothing")]
    [Tooltip("Сглаживание поворота. 0 = мгновенно, 20+ = очень плавно")]
    public float rotationSmooth = 18f;

    [Header("Distance")]
    public float distance = 4f;
    public Vector3 pivotOffset = new Vector3(0f, 1.6f, 0f);

    [Header("Smoothing")]
    public float distanceLerpSpeed = 5f;
    public float pivotLerpSpeed = 6f;

    [Header("Collision")]
    public LayerMask collisionMask = ~0;
    public float collisionRadius = 0.25f;
    public float minCollisionDistance = 0.6f;

    [Header("FreeLook")]
    [Tooltip("Следовать за целью по позиции. Выключено — камера стоит на якоре " +
             "(позиция на момент входа в режим) и только вращается на месте.")]
    public bool followTarget = true;
    [Tooltip("Скорость подтягивания позиции к цели (0 = мгновенно).")]
    public float followLerpSpeed = 10f;

    private float _targetYaw;
    private float _targetPitch;
    private float _yaw;
    private float _pitch;
    private float _currentDistance;
    private Vector3 _currentPivotOffset;
    private Vector3 _smoothedPivot;
    private Vector3 _freeLookAnchor;
    private bool _anchoredLastFrame;
    private bool warnedRoll;
    private bool warnedCollisionMask;

    private void Start()
    {
        if (target == null)
            Debug.LogWarning("[CameraOrbit] target не назначен — pivot будет считаться от позиции камеры. " +
                             "Назначь кузов машины в поле Target.", this);

        _targetYaw = transform.eulerAngles.y;
        _targetPitch = Mathf.Clamp(
            Mathf.DeltaAngle(0f, transform.eulerAngles.x),
            minPitch, maxPitch);
        _yaw = _targetYaw;
        _pitch = _targetPitch;
        _currentDistance = distance;
        _currentPivotOffset = pivotOffset;
        _smoothedPivot = GetPivotWorld();
        _freeLookAnchor = transform.position;

        // Предупреждение о стартовом roll: LateUpdate обнулит его в первом кадре.
        float roll = Mathf.DeltaAngle(0f, transform.eulerAngles.z);
        if (Mathf.Abs(roll) > 5f && !warnedRoll)
        {
            Debug.LogWarning($"[CameraOrbit] '{name}': стартовый roll {roll:F1}° будет " +
                             "обнулён в первом кадре. Поставьте камеру с roll = 0.", this);
            warnedRoll = true;
        }

        // Предупреждение: если collisionMask включает слой цели, камера будет прижиматься к кузову.
        if (target != null && (collisionMask.value & (1 << target.gameObject.layer)) != 0 && !warnedCollisionMask)
        {
            Debug.LogWarning($"[CameraOrbit] collisionMask включает слой '{LayerMask.LayerToName(target.gameObject.layer)}' " +
                             "цели — камера будет прижиматься к кузову. Исключите слой машины.", this);
            warnedCollisionMask = true;
        }
    }

    private Vector3 GetPivotWorld()
    {
        if (target != null)
            return target.TransformPoint(_currentPivotOffset);
        return transform.position + _currentPivotOffset;
    }

    private void LateUpdate()
    {
        // --- 1. Ввод мыши ---
        if (Mouse.current != null)
        {
            Vector2 delta = Mouse.current.delta.ReadValue() * sensitivity * 0.1f;
            _targetYaw += delta.x;
            _targetPitch -= delta.y;
            _targetPitch = Mathf.Clamp(_targetPitch, minPitch, maxPitch);
        }

        // --- 2. Сглаживание углов (0 = мгновенно) ---
        float t = rotationSmooth <= 0f
            ? 1f
            : 1f - Mathf.Exp(-rotationSmooth * Time.deltaTime);
        _yaw = Mathf.LerpAngle(_yaw, _targetYaw, t);
        _pitch = Mathf.LerpAngle(_pitch, _targetPitch, t);

        // --- 3. Сглаживание дистанции/pivot ---
        _currentDistance = Mathf.MoveTowards(
            _currentDistance, distance, distanceLerpSpeed * Time.deltaTime);
        _currentPivotOffset = Vector3.Lerp(
            _currentPivotOffset, pivotOffset,
            1f - Mathf.Exp(-pivotLerpSpeed * Time.deltaTime));

        // --- 4. Поворот ---
        Quaternion rot = Quaternion.Euler(_pitch, _yaw, 0f);

        // --- 5. Позиция pivot ---
        Vector3 pivotWorld = GetPivotWorld();

        if (mode == CameraMode.Orbit)
        {
            _smoothedPivot = pivotWorld;
        }
        else // FreeLook
        {
            if (followTarget)
            {
                float pt = followLerpSpeed <= 0f
                    ? 1f
                    : 1f - Mathf.Exp(-followLerpSpeed * Time.deltaTime);
                _smoothedPivot = Vector3.Lerp(_smoothedPivot, pivotWorld, pt);
            }
        }

        // --- 6. Якорь FreeLook без следования: фиксируем позицию при входе в режим ---
        bool anchored = mode == CameraMode.FreeLook && !followTarget;
        if (anchored && !_anchoredLastFrame)
            _freeLookAnchor = transform.position;
        _anchoredLastFrame = anchored;

        // --- 7. Итоговая позиция ---
        Vector3 finalPos;
        if (anchored)
        {
            finalPos = _freeLookAnchor;
        }
        else
        {
            Vector3 backDir = rot * Vector3.back;
            float dist = _currentDistance;
            if (dist > 0.01f && Physics.SphereCast(
                    _smoothedPivot, collisionRadius, backDir,
                    out RaycastHit hit, dist, collisionMask,
                    QueryTriggerInteraction.Ignore))
            {
                dist = Mathf.Clamp(hit.distance - collisionRadius,
                                   minCollisionDistance, _currentDistance);
            }
            // Pivot уже внутри коллайдера: SphereCast из перекрытия слеп — прижимаем камеру.
            if (Physics.CheckSphere(_smoothedPivot, collisionRadius,
                    collisionMask, QueryTriggerInteraction.Ignore))
                dist = minCollisionDistance;
            finalPos = _smoothedPivot + backDir * dist;
        }
        transform.SetPositionAndRotation(finalPos, rot);
    }

    /// <summary>
    /// Сбросить углы камеры к текущему трансформу. Полезно после телепорта машины.
    /// Якорь FreeLook без следования обновляется только в этом режиме — иначе
    /// между ResetAngles и первым LateUpdate возможен прыжок камеры.
    /// </summary>
    public void ResetAngles()
    {
        _targetYaw = transform.eulerAngles.y;
        _targetPitch = Mathf.Clamp(
            Mathf.DeltaAngle(0f, transform.eulerAngles.x),
            minPitch, maxPitch);
        _yaw = _targetYaw;
        _pitch = _targetPitch;

        if (mode == CameraMode.FreeLook && !followTarget)
            _freeLookAnchor = transform.position;
    }
}