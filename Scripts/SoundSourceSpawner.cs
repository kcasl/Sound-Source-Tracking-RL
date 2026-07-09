using System.Collections.Generic;
using UnityEngine;
using SteamAudioSource = SteamAudio.SteamAudioSource;

/// <summary>
/// 지정 Collider(스폰 볼륨) 안에 Sound Source를 에피소드마다 랜덤 배치.
/// ML-Agents 에피소드 시작 시 <see cref="RespawnAll"/> 호출.
/// </summary>
public class SoundSourceSpawner : MonoBehaviour
{
    [Header("Spawn Volume")]
    [Tooltip("이 Collider bounds 내부에 소스 생성")]
    public Collider spawnVolume;
    public float edgeInset = 0.35f;
    public int maxPlacementAttempts = 32;

    [Header("Ground Snap (optional)")]
    public bool snapToGround = true;
    public LayerMask groundMask = ~0;
    public float groundRayStartHeight = 2f;
    public float groundRayLength = 6f;

    [Header("Sources")]
    [Tooltip("비우면 existingSources만 이동. 채우면 Instantiate")]
    public GameObject sourcePrefab;
    [Min(1)]
    public int sourceCount = 1;
    [Tooltip("씬에 이미 있는 소스 Transform. prefab 없을 때 위치만 재배치")]
    public Transform[] existingSources;
    public bool destroyInstancesOnDisable = true;

    [Header("Listeners")]
    [Tooltip("SoundSensor.soundSources 자동 갱신")]
    public bool updateSoundSensors = true;
    public SoundSensor[] soundSensors;
    public bool autoFindSoundSensors = true;

    [Header("Debug")]
    public bool logSpawnPositions;

    readonly List<GameObject> mSpawnedInstances = new List<GameObject>();
    readonly List<SteamAudioSource> mSteamSourceBuffer = new List<SteamAudioSource>();
    SteamAudioSource[] mActiveSteamSources = System.Array.Empty<SteamAudioSource>();

    public IReadOnlyList<GameObject> SpawnedInstances => mSpawnedInstances;
    public SteamAudioSource[] ActiveSteamSources => mActiveSteamSources;

    void Awake()
    {
        if (autoFindSoundSensors && (soundSensors == null || soundSensors.Length == 0))
            soundSensors = FindObjectsOfType<SoundSensor>();
    }

    /// <summary>ML-Agents OnEpisodeBegin 등에서 호출.</summary>
    public void RespawnAll()
    {
        if (spawnVolume == null)
        {
            Debug.LogWarning("[SoundSourceSpawner] spawnVolume이 없습니다.", this);
            return;
        }

        ClearSpawnedInstances();
        mSteamSourceBuffer.Clear();

        if (sourcePrefab != null)
            SpawnFromPrefab(mSteamSourceBuffer);
        else if (existingSources != null && existingSources.Length > 0)
            RepositionExistingSources(mSteamSourceBuffer);
        else
            Debug.LogWarning("[SoundSourceSpawner] sourcePrefab 또는 existingSources를 할당하세요.", this);

        mActiveSteamSources = mSteamSourceBuffer.ToArray();
        PushSourcesToSensors();
    }

    void SpawnFromPrefab(List<SteamAudioSource> steamSources)
    {
        for (var i = 0; i < sourceCount; i++)
        {
            if (!TrySampleSpawnPoint(out var point))
                point = spawnVolume.bounds.center;

            var instance = Instantiate(sourcePrefab, point, GetRandomYawRotation(), transform);
            instance.name = $"{sourcePrefab.name}_{i}";
            mSpawnedInstances.Add(instance);

            if (instance.TryGetComponent(out SteamAudioSource steam))
                steamSources.Add(steam);

            if (logSpawnPositions)
                Debug.Log($"[SoundSourceSpawner] Spawn {instance.name} @ {point}", instance);
        }
    }

    void RepositionExistingSources(List<SteamAudioSource> steamSources)
    {
        foreach (var sourceTransform in existingSources)
        {
            if (sourceTransform == null)
                continue;

            if (!TrySampleSpawnPoint(out var point))
                point = spawnVolume.bounds.center;

            sourceTransform.SetPositionAndRotation(point, GetRandomYawRotation());
            if (sourceTransform.TryGetComponent(out SteamAudioSource steam))
                steamSources.Add(steam);

            if (logSpawnPositions)
                Debug.Log($"[SoundSourceSpawner] Move {sourceTransform.name} @ {point}", sourceTransform);
        }
    }

    void ClearSpawnedInstances()
    {
        if (!destroyInstancesOnDisable)
            return;

        for (var i = mSpawnedInstances.Count - 1; i >= 0; i--)
        {
            if (mSpawnedInstances[i] != null)
                Destroy(mSpawnedInstances[i]);
        }

        mSpawnedInstances.Clear();
    }

    void PushSourcesToSensors()
    {
        if (!updateSoundSensors || mActiveSteamSources.Length == 0)
            return;

        if (soundSensors == null || soundSensors.Length == 0)
            soundSensors = FindObjectsOfType<SoundSensor>();

        foreach (var sensor in soundSensors)
        {
            if (sensor == null)
                continue;
            sensor.SetSoundSources(mActiveSteamSources);
        }
    }

    bool TrySampleSpawnPoint(out Vector3 point)
    {
        if (snapToGround)
        {
            return SpawnVolumeUtility.TryGetRandomGroundPoint(
                spawnVolume, edgeInset, maxPlacementAttempts, groundMask,
                groundRayStartHeight, groundRayLength, out point);
        }

        return SpawnVolumeUtility.TryGetRandomPoint(
            spawnVolume, edgeInset, maxPlacementAttempts, out point);
    }

    static Quaternion GetRandomYawRotation()
    {
        return Quaternion.Euler(0f, Random.Range(0f, 360f), 0f);
    }

    void OnDisable() => ClearSpawnedInstances();

#if UNITY_EDITOR
    void OnDrawGizmosSelected()
    {
        if (spawnVolume == null)
            return;

        Gizmos.color = new Color(1f, 0.85f, 0.2f, 0.9f);
        var bounds = spawnVolume.bounds;
        Gizmos.DrawWireCube(bounds.center, bounds.size);
    }
#endif
}
