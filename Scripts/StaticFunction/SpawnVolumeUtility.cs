using UnityEngine;

/// <summary>
/// Collider bounds 내부 랜덤 위치 유틸. 스포너·RL 에이전트 공용.
/// </summary>
public static class SpawnVolumeUtility
{
    const float InsideEpsilonSq = 1e-4f;
    const float BoundsEpsilonSq = 1e-6f;

    /// <summary>
    /// Collider 내부 임의 점. ClosestPoint로 포함 여부 검사 (회전 BoxCollider 지원).
    /// </summary>
    public static bool TryGetRandomPoint(Collider volume, float edgeInset, int maxAttempts, out Vector3 point)
    {
        point = default;
        if (volume == null)
            return false;

        var bounds = volume.bounds;
        if (bounds.size.sqrMagnitude <= BoundsEpsilonSq)
            return false;

        edgeInset = Mathf.Max(0f, edgeInset);
        var min = bounds.min + Vector3.one * edgeInset;
        var max = bounds.max - Vector3.one * edgeInset;
        if (min.x >= max.x || min.y >= max.y || min.z >= max.z)
        {
            point = bounds.center;
            return true;
        }

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var candidate = new Vector3(
                Random.Range(min.x, max.x),
                Random.Range(min.y, max.y),
                Random.Range(min.z, max.z));

            if (!IsInside(volume, candidate))
                continue;

            point = candidate;
            return true;
        }

        point = volume.ClosestPoint(bounds.center);
        return true;
    }

    /// <summary>
    /// Collider 내부 XZ 샘플 후 바닥 Raycast로 Y 스냅.
    /// </summary>
    public static bool TryGetRandomGroundPoint(
        Collider volume,
        float edgeInset,
        int maxAttempts,
        LayerMask groundMask,
        float rayStartHeight,
        float rayLength,
        out Vector3 point)
    {
        if (!TryGetRandomPoint(volume, edgeInset, maxAttempts, out point))
            return false;

        var origin = point + Vector3.up * rayStartHeight;
        if (Physics.Raycast(origin, Vector3.down, out var hit, rayLength, groundMask, QueryTriggerInteraction.Ignore))
            point = hit.point;

        return true;
    }

    /// <summary>ClosestPoint가 원점과 같으면 내부로 간주.</summary>
    public static bool IsInside(Collider volume, Vector3 worldPoint) =>
        (volume.ClosestPoint(worldPoint) - worldPoint).sqrMagnitude < InsideEpsilonSq;
}
