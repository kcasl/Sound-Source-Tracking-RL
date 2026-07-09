using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SteamAudio;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_EDITOR
using UnityEditor;
#endif
using SteamAudioVector3 = SteamAudio.Vector3;

/// <summary>
/// 거리 음압 감쇠 모델 (음압 레벨 dB 기준).
/// 점음원: Lp(R2) = Lp(R1) - 20·log10(R2/R1)
/// 선음원: Lp(R2) = Lp(R1) - 10·log10(R2/R1)
/// Unity 볼륨(진폭) 게인으로 변환해 적용.
/// </summary>
public enum SoundSourceAttenuationModel
{
    /// <summary>점음원 — 진폭 ∝ 1/R, R1/R2</summary>
    Point,
    /// <summary>선음원 — 진폭 ∝ 1/√R, √(R1/R2)</summary>
    Line
}

/// <summary>
/// 청취 에이전트용 사운드 센서.
/// Audibility = 거리(maxDistance 하드 컷) × Direct(차폐) + Pathing(우회).
/// Steam Audio는 HRTF·차폐·패싱 시뮬, 최종 거리 게인은 SoundSensor가 통제.
/// </summary>
[RequireComponent(typeof(AudioListener))]
[DefaultExecutionOrder(200)]
public class SoundSensor : MonoBehaviour
{
    [Header("Movement")]
    public bool enableWasdMovement = true;
    public float moveSpeed = 6f;

    [Header("Sound Sources")]
    public SteamAudioSource[] soundSources;
    public AudioClip clip;
    public bool loop = true;
    [Range(0f, 1f)]
    public float volume = 1f;

    [Header("Distance (SoundSensor controls cutoff)")]
    [Tooltip("R1: 기준 거리. 이 거리 이내에서는 Lp(R1) 유지")]
    public float minDistance = 1f;
    [Tooltip("이 거리 이상이면 완전 무음 (Direct·Pathing 모두)")]
    public float maxDistance = 20f;
    [Tooltip("점음원: -20log10(R2/R1), 선음원: -10log10(R2/R1)")]
    public SoundSourceAttenuationModel attenuationModel = SoundSourceAttenuationModel.Point;

    [Header("Steam Audio - Occlusion")]
    public bool directBinaural = true;
    public bool occlusion = true;
    public OcclusionType occlusionType = OcclusionType.Volumetric;
    [Range(0.1f, 4f)]
    public float occlusionRadius = 1f;
    [Range(1, 128)]
    public int occlusionSamples = 128;

    [Header("Steam Audio - Pathing")]
    public bool pathing = true;
    public SteamAudioProbeBatch pathingProbeBatch;
    public bool autoFindProbeBatch = true;
    public bool pathValidation = true;
    public bool findAlternatePaths = true;
    public bool applyHRTFToPathing = true;
    [Range(0f, 10f)]
    public float pathingMixLevel = 0.68f;

    [Header("Opening Diffraction")]
    [Tooltip("Steam Pathing Bake 없거나 약할 때, 구멍/코너 우회 경로를 레이로 보정")]
    public bool useOpeningDiffraction = true;
    public float portalSearchStep = 0.45f;
    [Range(0f, 1f)]
    public float diffractionStrength = 0.75f;
    [Range(0f, 1f)]
    [Tooltip("구멍 회절 시 직접음으로 허용할 최대 차폐 해제량")]
    public float diffractionOcclusionCap = 0.55f;
    [Tooltip("구멍 경로 샘플 높이. 0이면 리스너 높이 사용")]
    public float diffractionEarHeightOffset = 0f;

    [Header("Stability")]
    [Tooltip("가청성·화살표·차폐 보정 스무딩 (먼 거리 깜빡임 방지)")]
    public float audibilitySmoothTime = 0.32f;
    public float arrowShowThreshold = 0.028f;
    public float arrowHideThreshold = 0.014f;

    [Header("Direction Arrows")]
    public bool showArrows = true;
    public bool showDirect = true;
    public bool showInGameView = true;
    public bool showGizmos = true;
    [Tooltip("콜라이더/렌더러 크기에 맞춰 화살표 높이·시작 반경 자동 계산")]
    public bool autoFitArrowLayout = true;
    [Tooltip("autoFitArrowLayout 사용 시 에이전트 표면에서 추가로 띄울 거리")]
    public float arrowLayoutPadding = 0.18f;
    public float originHeight = 0.15f;
    [Tooltip("autoFitArrowLayout 끄면 중심에서 이 거리만큼 밖에서 화살표 시작")]
    public float arrowStartOffset = 0.65f;
    public float maxArrowLength = 3.5f;
    public float minArrowLength = 0.5f;
    public float lineWidth = 0.22f;
    public float headLength = 0.35f;
    public float headAngle = 22f;
    public Color directColor = new Color(0.25f, 1f, 0.35f, 0.95f);
    [Tooltip("리스너 주변 이 반경 내 패싱 세그먼트만 회절 방향 계산에 사용")]
    public float pathingSegmentRadius = 8f;
    public bool showDebugInfo = true;

    readonly List<TrackedSource> mTracked = new List<TrackedSource>();
    readonly List<ArrowVisual> mArrowPool = new List<ArrowVisual>();
    int mActiveArrowCount;
    bool mInitialized;
    ArrowLayout mArrowLayout;
    static UnityEngine.Material sLineMaterial;

    // 차폐 판정: EvaluateAudibility(차단) vs RL 읽기(차폐 방향 전환) 기준
    const float OcclusionBlockedThreshold = 0.15f;
    const float OcclusionReadingThreshold = 0.2f;
    const float FlatDirEpsilonSq = 1e-6f;
    const float MinLateralProbeOffset = 0.1f;

    // PathBlocked 레이캐스트 버퍼 (GC 방지)
    static readonly RaycastHit[] sPathHits = new RaycastHit[24];

    /// <summary>통합 가청성 모델 — 화살표·HUD·볼륨 모두 동일 공식</summary>
    struct AudibilityState
    {
        public float distance;
        public float distanceGain;
        public float occlusion;
        public float portalGain;
        public float directGain;
        public float pathingGain;
        public float totalGain;
        public bool inRange;
        public UnityEngine.Vector3 pathingDirection;
        public bool hasPathingDirection;
        public bool pathingBaked;
    }

    class TrackedSource
    {
        public SteamAudioSource steam;
        public AudioSource audio;
        public AudibilityState audibility;
        public AudibilityState displayAudibility;
        public bool smoothingInitialized;
        public bool arrowVisible;
        public bool portalOverrideActive;
        public float smoothOcclusion;
        public float smoothPortalGain;
        public float smoothPathingGain;
        public float smoothTotalGain;
    }

    class ArrowVisual
    {
        public GameObject root;
        public LineRenderer shaft;
        public LineRenderer headLeft;
        public LineRenderer headRight;
    }

    struct ArrowLayout
    {
        public UnityEngine.Vector3 center;
        public float radialOffset;
    }

    /// <summary>RL·추적 에이전트용 SoundSensor 읽기 값 (스무딩 적용 display 기준).</summary>
    public struct SoundSensorReading
    {
        public bool valid;
        /// <summary>에이전트가 써야 할 청각 방향 (XZ). 차폐 시 회절 방향 우선.</summary>
        public UnityEngine.Vector3 directionXZ;
        public float totalGain;
        public float distanceGain;
        public float distance;
        public float occlusion;
        public bool isOccluded;
        public UnityEngine.Vector3 sourceWorldPosition;
        public string sourceName;
    }

    [Header("RL / Agent")]
    [Tooltip("TryGetPrimaryReading 유효 판정 최소 totalGain")]
    public float minReadingGain = 0.0005f;
    [Tooltip("좌/우 가청성 비교 프로브 오프셋 (m). 문/코너 방향 힌트용")]
    public float lateralGainProbeOffset = 0.55f;

    public bool IsSensorReady => mInitialized;

    // ── RL API (에이전트 관측·보상용) ─────────────────────────────────

    /// <summary>displayAudibility.totalGain이 가장 큰 소스 선택.</summary>
    bool TryFindDominantSource(out TrackedSource best, out float bestGain)
    {
        best = null;
        bestGain = -1f;
        if (!mInitialized || mTracked.Count == 0)
            return false;

        foreach (var tracked in mTracked)
        {
            var gain = tracked.displayAudibility.totalGain;
            if (gain > bestGain)
            {
                bestGain = gain;
                best = tracked;
            }
        }

        return best != null && bestGain >= minReadingGain;
    }

    /// <summary>가장 강하게 들리는 소스 기준 읽기. 무음이면 valid=false.</summary>
    public bool TryGetPrimaryReading(out SoundSensorReading reading)
    {
        reading = default;
        if (!TryFindDominantSource(out var best, out _))
            return false;

        return TryBuildReading(best, out reading);
    }

    bool TryBuildReading(TrackedSource best, out SoundSensorReading reading)
    {
        reading = default;
        var aud = best.displayAudibility;
        var toSource = best.steam.transform.position - transform.position;
        var isOccluded = aud.occlusion < OcclusionReadingThreshold;

        UnityEngine.Vector3 dir;
        if (isOccluded)
        {
            if (!aud.hasPathingDirection || !TryProjectToXZ(aud.pathingDirection, out dir))
                return false;
        }
        else if (!TryProjectToXZ(toSource, out dir))
        {
            return false;
        }

        reading = new SoundSensorReading
        {
            valid = true,
            directionXZ = dir,
            totalGain = aud.totalGain,
            distanceGain = aud.distanceGain,
            distance = aud.distance,
            occlusion = aud.occlusion,
            isOccluded = isOccluded,
            sourceWorldPosition = best.steam.transform.position,
            sourceName = best.steam.name
        };
        return true;
    }

    /// <summary>
    /// 좌/우 프로브 위치에서 가청성 비교 → [-1,1].
    /// 양수=오른쪽이 더 크게 들림.
    /// </summary>
    public bool TryGetLateralGainBias(out float bias)
    {
        bias = 0f;
        if (!TryFindDominantSource(out var best, out var bestGain))
            return false;

        var listenerOrigin = FlatOrigin(transform.position, originHeight);
        var right = transform.right;
        right.y = 0f;
        if (right.sqrMagnitude < FlatDirEpsilonSq)
            return false;
        right.Normalize();

        var offset = Mathf.Max(lateralGainProbeOffset, MinLateralProbeOffset);
        var leftAud = EvaluateAudibility(best, listenerOrigin - right * offset);
        var rightAud = EvaluateAudibility(best, listenerOrigin + right * offset);

        var delta = rightAud.totalGain - leftAud.totalGain;
        var scale = Mathf.Max(leftAud.totalGain, rightAud.totalGain, bestGain, 0.001f);
        bias = Mathf.Clamp(delta / scale, -1f, 1f);
        return true;
    }

    // ── Lifecycle ─────────────────────────────────────────────────────
    public void SetSoundSources(SteamAudioSource[] sources)
    {
        soundSources = sources;
        if (!Application.isPlaying)
            return;

        CollectSources();
        foreach (var tracked in mTracked)
            tracked.smoothingInitialized = false;
    }

    void OnEnable()
    {
        NotifyListener();
        SoundSensorPathingViz.Register();
    }

    void NotifyListener()
    {
        if (SteamAudioManager.Singleton != null)
            SteamAudioManager.NotifyAudioListenerChangedTo(transform);
    }

    void Start() => StartCoroutine(InitializeRoutine());

    IEnumerator InitializeRoutine()
    {
        for (var i = 0; i < 120 && SteamAudioManager.Simulator == null; i++)
            yield return null;

        yield return null;
        yield return null;

        NotifyListener();
        ResolveProbeBatch();
        yield return null;

        if (pathingProbeBatch != null)
            pathingProbeBatch.TryInitializeFromAsset();

        CollectSources();
        ApplySteamAudioSettings();
        yield return RefreshSteamSourcesRoutine();

        var interval = SteamAudioSettings.Singleton != null
            ? SteamAudioSettings.Singleton.simulationUpdateInterval
            : 0.15f;
        yield return new WaitForSeconds(interval * 3f + 0.1f);

        mInitialized = true;
        if (pathing && !IsPathingBaked())
            Debug.LogWarning("[SoundSensor] Pathing Probes가 Bake되지 않았습니다. Steam Audio > Generate Probes → Bake All Pathing 실행. 구멍 회절은 레이 보정으로 동작합니다.");

        yield return StartSourcesRoutine();
    }

    IEnumerator RefreshSteamSourcesRoutine()
    {
        foreach (var tracked in mTracked)
            tracked.steam.enabled = false;
        yield return null;
        foreach (var tracked in mTracked)
            tracked.steam.enabled = true;
        yield return null;
        yield return null;
    }

    void Update()
    {
        if (!enableWasdMovement)
            return;

        var move = new UnityEngine.Vector3(Input.GetAxisRaw("Horizontal"), 0f, Input.GetAxisRaw("Vertical"));
        if (move.sqrMagnitude > 1f)
            move.Normalize();

        transform.position += (transform.forward * move.z + transform.right * move.x) * moveSpeed * Time.deltaTime;

        if (Input.GetKey(KeyCode.E))
            transform.position += UnityEngine.Vector3.up * moveSpeed * Time.deltaTime;
        if (Input.GetKey(KeyCode.Q))
            transform.position += UnityEngine.Vector3.down * moveSpeed * Time.deltaTime;
    }

    void LateUpdate()
    {
        if (!Application.isPlaying)
            return;

        NotifyListener();

        if (!mInitialized)
            return;

        var listenerOrigin = FlatOrigin(transform.position, originHeight);
        mArrowLayout = ComputeArrowLayout();

        foreach (var tracked in mTracked)
        {
            tracked.audibility = EvaluateAudibility(tracked, listenerOrigin);
            UpdateSmoothedAudibility(tracked);
            ApplyAudibilityToSource(tracked);
        }

        if (showArrows)
            DrawArrows(mArrowLayout);

        SoundSensorPathingViz.ClearSegments();
    }

    // ── Audibility model ──────────────────────────────────────────────
    // totalGain = directGain + pathingGain
    //   directGain  = distanceGain × occlusion
    //   pathingGain = Steam bake 경로 또는 portal 회절(레이 탐색) 중 큰 값

    /// <summary>
    /// SPL 감쇠식을 진폭(linear) 게인으로 변환.
    /// R ≤ R1 → 1, R ≥ maxDistance → 0.
    /// </summary>
    float EvaluateDistanceGain(float distance)
    {
        if (distance >= maxDistance)
            return 0f;
        return EvaluateDistanceGainUnclamped(distance, minDistance, attenuationModel);
    }

    /// <summary>
    /// Lp(R2)=Lp(R1)-k·log10(R2/R1) → linear gain. k=20(점), k=10(선).
    /// </summary>
    public static float EvaluateDistanceGainUnclamped(
        float distance, float referenceDistance, SoundSourceAttenuationModel model)
    {
        if (distance <= referenceDistance || referenceDistance <= 0f)
            return 1f;

        var ratio = referenceDistance / distance;
        return model == SoundSourceAttenuationModel.Line
            ? Mathf.Sqrt(ratio)
            : ratio;
    }

    /// <summary>음압 레벨 감쇠량(dB). Lp(R2)-Lp(R1) = -k·log10(R/R1).</summary>
    public static float EvaluateSplAttenuationDb(
        float distance, float referenceDistance, SoundSourceAttenuationModel model)
    {
        if (distance <= referenceDistance || referenceDistance <= 0f)
            return 0f;

        var k = model == SoundSourceAttenuationModel.Line ? 10f : 20f;
        return -k * Mathf.Log10(distance / referenceDistance);
    }

    AudibilityState EvaluateAudibility(TrackedSource tracked, UnityEngine.Vector3 listenerOrigin)
    {
        var sourcePos = tracked.steam.transform.position;
        var distance = UnityEngine.Vector3.Distance(listenerOrigin, sourcePos);
        var distanceGain = EvaluateDistanceGain(distance);
        var occlusion = tracked.steam.occlusionValue;
        var blocked = occlusion < OcclusionBlockedThreshold;

        var portalGain = 0f;
        var portalDir = UnityEngine.Vector3.zero;
        var hasPortalDir = false;
        if (useOpeningDiffraction && blocked && distanceGain > 0f)
        {
            portalGain = EvaluatePortalDiffraction(
                listenerOrigin, sourcePos, transform, tracked.steam.transform,
                portalSearchStep, diffractionEarHeightOffset,
                out portalDir, out hasPortalDir);
        }

        var directGain = distanceGain * occlusion;

        var pathingGain = 0f;
        var pathDir = UnityEngine.Vector3.zero;
        var hasPathDir = false;

        if (tracked.steam.pathing && pathingMixLevel > 0f && distanceGain > 0f)
        {
            var pathStrength = 0f;

            if (TryGetPathingShDirection(tracked.steam, out var shDir, out var shEnergy))
            {
                pathDir = shDir;
                hasPathDir = TryProjectToXZ(pathDir, out pathDir);
                pathStrength = hasPathDir ? Mathf.Clamp01(shEnergy) : 0f;
            }
            else if (SoundSensorPathingViz.TryGetArrivalDirection(
                         listenerOrigin, pathingSegmentRadius, out var cbDir, out var cbWeight))
            {
                pathDir = cbDir;
                hasPathDir = TryProjectToXZ(pathDir, out pathDir);
                pathStrength = hasPathDir ? cbWeight : 0f;
            }
            else if (hasPortalDir)
            {
                pathDir = portalDir;
                hasPathDir = true;
                pathStrength = portalGain;
            }
            else if (!blocked)
            {
                var toSource = sourcePos - listenerOrigin;
                if (TryProjectToXZ(toSource, out pathDir))
                {
                    hasPathDir = true;
                    pathStrength = 1f;
                }
            }

            if (hasPathDir && pathStrength > 0f)
            {
                var steamPath = distanceGain * (1f - occlusion) * pathStrength * pathingMixLevel;
                var portalPath = distanceGain * portalGain * portalGain * diffractionStrength;
                pathingGain = Mathf.Max(steamPath, portalPath);
            }
        }
        else if (portalGain > 0f)
        {
            pathingGain = distanceGain * portalGain * portalGain * diffractionStrength;
            if (hasPortalDir)
            {
                pathDir = portalDir;
                hasPathDir = true;
            }
        }

        return new AudibilityState
        {
            distance = distance,
            distanceGain = distanceGain,
            occlusion = occlusion,
            portalGain = portalGain,
            directGain = directGain,
            pathingGain = pathingGain,
            totalGain = Mathf.Clamp01(directGain + pathingGain),
            inRange = distanceGain > 0f,
            pathingDirection = pathDir,
            hasPathingDirection = hasPathDir,
            pathingBaked = IsPathingBaked()
        };
    }

    float SmoothStep(float smoothTime)
    {
        if (smoothTime <= 0.001f)
            return 1f;
        return 1f - Mathf.Exp(-Time.deltaTime / smoothTime);
    }

    void UpdateSmoothedAudibility(TrackedSource tracked)
    {
        var raw = tracked.audibility;
        if (!tracked.smoothingInitialized)
        {
            tracked.smoothingInitialized = true;
            tracked.smoothOcclusion = raw.occlusion;
            tracked.smoothPortalGain = raw.portalGain;
            tracked.smoothPathingGain = raw.pathingGain;
            tracked.smoothTotalGain = raw.totalGain;
            tracked.arrowVisible = raw.totalGain >= arrowHideThreshold;
            tracked.portalOverrideActive = useOpeningDiffraction &&
                                           raw.portalGain > raw.occlusion + 0.04f;
            tracked.displayAudibility = raw;
            return;
        }

        var t = SmoothStep(audibilitySmoothTime);
        tracked.smoothOcclusion = Mathf.Lerp(tracked.smoothOcclusion, raw.occlusion, t);
        tracked.smoothPortalGain = Mathf.Lerp(tracked.smoothPortalGain, raw.portalGain, t);
        tracked.smoothPathingGain = Mathf.Lerp(tracked.smoothPathingGain, raw.pathingGain, t);
        tracked.smoothTotalGain = Mathf.Lerp(tracked.smoothTotalGain, raw.totalGain, t);

        if (tracked.smoothTotalGain >= arrowShowThreshold)
            tracked.arrowVisible = true;
        else if (tracked.smoothTotalGain <= arrowHideThreshold)
            tracked.arrowVisible = false;

        if (useOpeningDiffraction)
        {
            if (tracked.portalOverrideActive)
            {
                if (tracked.smoothPortalGain <= tracked.smoothOcclusion + 0.02f)
                    tracked.portalOverrideActive = false;
            }
            else if (tracked.smoothPortalGain > tracked.smoothOcclusion + 0.05f)
            {
                tracked.portalOverrideActive = true;
            }
        }
        else
        {
            tracked.portalOverrideActive = false;
        }

        tracked.displayAudibility = raw;
        tracked.displayAudibility.occlusion = tracked.smoothOcclusion;
        tracked.displayAudibility.portalGain = tracked.smoothPortalGain;
        tracked.displayAudibility.pathingGain = tracked.smoothPathingGain;
        tracked.displayAudibility.directGain = raw.distanceGain * tracked.smoothOcclusion;
        tracked.displayAudibility.totalGain = Mathf.Clamp01(
            tracked.displayAudibility.directGain + tracked.smoothPathingGain);
    }

    void ApplyAudibilityToSource(TrackedSource tracked)
    {
        var aud = tracked.displayAudibility;
        var audio = tracked.audio;
        var steam = tracked.steam;

        if (clip != null && audio.clip == null)
            audio.clip = clip;

        if (!aud.inRange)
        {
            audio.volume = 0f;
            if (audio.isPlaying)
                audio.Pause();
            return;
        }

        if (!audio.isPlaying)
            audio.Play();

        steam.occlusionInput = OcclusionInput.UserDefined;
        if (tracked.portalOverrideActive)
        {
            var diffractionOcc = Mathf.Min(aud.portalGain * diffractionStrength, diffractionOcclusionCap);
            steam.occlusionValue = Mathf.Clamp01(Mathf.Max(aud.occlusion, diffractionOcc));
        }
        else
        {
            steam.occlusionValue = aud.occlusion;
        }

        audio.volume = volume * aud.distanceGain;
    }

    static bool IsPathingBaked(SteamAudioProbeBatch batch)
    {
        if (batch == null)
            return false;

        return batch.probeDataSize > 0 && batch.GetNumLayers() > 0;
    }

    bool IsPathingBaked() => IsPathingBaked(pathingProbeBatch);

    /// <summary>
    /// 직선 경로가 막혔을 때 리스너↔소스 사이를 횡으로 스캔해
    /// 통과 가능한 portal(문/코너) 방향·gain을 찾음.
    /// </summary>
    static float EvaluatePortalDiffraction(
        UnityEngine.Vector3 listenerOrigin,
        UnityEngine.Vector3 sourcePos,
        Transform listenerRoot,
        Transform sourceRoot,
        float searchStep,
        float earHeightOffset,
        out UnityEngine.Vector3 direction,
        out bool hasDirection)
    {
        direction = UnityEngine.Vector3.zero;
        hasDirection = false;

        var listenerEar = listenerOrigin;
        listenerEar.y += earHeightOffset;
        var sourceEar = sourcePos;
        sourceEar.y = listenerEar.y;

        var delta = sourceEar - listenerEar;
        var flatDelta = new UnityEngine.Vector3(delta.x, 0f, delta.z);
        var straight = flatDelta.magnitude;
        if (straight < 0.05f)
            return 0f;

        var flatDir = flatDelta / straight;
        var lateral = UnityEngine.Vector3.Cross(UnityEngine.Vector3.up, flatDir).normalized;

        if (!PathBlocked(listenerEar, sourceEar, listenerRoot, sourceRoot))
        {
            direction = flatDir;
            hasDirection = true;
            return 1f;
        }

        var bestGain = 0f;
        var bestDir = UnityEngine.Vector3.zero;

        for (var t = 0.12f; t <= 0.88f; t += 0.08f)
        {
            var anchor = UnityEngine.Vector3.Lerp(listenerEar, sourceEar, t);
            for (var i = -8; i <= 8; i++)
            {
                if (i == 0)
                    continue;

                var portal = anchor + lateral * (i * searchStep);
                portal.y = listenerEar.y;

                if (PathBlocked(listenerEar, portal, listenerRoot, sourceRoot) ||
                    PathBlocked(portal, sourceEar, listenerRoot, sourceRoot))
                    continue;

                var pathLength = UnityEngine.Vector3.Distance(listenerEar, portal) +
                                 UnityEngine.Vector3.Distance(portal, sourceEar);
                var gain = straight / pathLength;
                gain *= 1f / (1f + Mathf.Abs(i) * 0.1f);

                if (gain <= bestGain)
                    continue;

                bestGain = gain;
                var toPortal = portal - listenerEar;
                toPortal.y = 0f;
                if (toPortal.sqrMagnitude > 1e-6f)
                    bestDir = toPortal.normalized;
            }
        }

        if (bestGain <= 0f || bestDir.sqrMagnitude <= 1e-6f)
            return 0f;

        direction = bestDir;
        hasDirection = true;
        return Mathf.Clamp01(bestGain);
    }

    /// <summary>두 점 사이에 차폐 콜라이더가 있으면 true. RaycastNonAlloc 사용.</summary>
    static bool PathBlocked(
        UnityEngine.Vector3 from,
        UnityEngine.Vector3 to,
        Transform ignoreA,
        Transform ignoreB)
    {
        var delta = to - from;
        var dist = delta.magnitude;
        if (dist < 0.05f)
            return false;

        var count = Physics.RaycastNonAlloc(
            from, delta / dist, sPathHits, dist - 0.03f,
            Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);

        for (var i = 0; i < count; i++)
        {
            if (!IsIgnoredCollider(sPathHits[i].transform, ignoreA, ignoreB))
                return true;
        }

        return false;
    }

    static bool IsIgnoredCollider(Transform hit, Transform ignoreA, Transform ignoreB)
    {
        if (ignoreA != null && (hit == ignoreA || hit.IsChildOf(ignoreA)))
            return true;
        if (ignoreB != null && (hit == ignoreB || hit.IsChildOf(ignoreB)))
            return true;
        return false;
    }

    // ── Steam Audio setup (once) ──────────────────────────────────────

    void ApplySteamAudioSettings()
    {
        if (soundSources == null || soundSources.Length == 0)
            CollectSources();

        var pathingActive = pathing && IsProbeBatchReady(pathingProbeBatch);

        foreach (var tracked in mTracked)
        {
            var audio = tracked.audio;
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.spatialize = true;
            audio.dopplerLevel = 0f;
            audio.minDistance = minDistance;
            audio.maxDistance = maxDistance;
            audio.loop = loop;
            if (clip != null)
                audio.clip = clip;

            var steam = tracked.steam;
            steam.directBinaural = directBinaural;
            steam.distanceAttenuation = false;
            steam.occlusion = occlusion;
            steam.occlusionInput = OcclusionInput.SimulationDefined;
            steam.occlusionType = occlusionType;
            steam.occlusionRadius = occlusionRadius;
            steam.occlusionSamples = occlusionSamples;
            steam.transmission = false;
            steam.reflections = false;
            steam.pathing = pathingActive;
            steam.pathingProbeBatch = pathingActive ? pathingProbeBatch : null;
            steam.pathValidation = pathValidation;
            steam.findAlternatePaths = findAlternatePaths;
            steam.applyHRTFToPathing = applyHRTFToPathing;
            steam.pathingMixLevel = pathingMixLevel;
            steam.directMixLevel = 1f;
        }
    }

    void CollectSources()
    {
        mTracked.Clear();
        if (soundSources == null || soundSources.Length == 0)
            soundSources = FindObjectsOfType<SteamAudioSource>();

        foreach (var steam in soundSources)
        {
            if (steam == null)
                continue;
            var audio = steam.GetComponent<AudioSource>();
            if (audio == null)
                continue;
            mTracked.Add(new TrackedSource { steam = steam, audio = audio });
        }
    }

    void ResolveProbeBatch()
    {
        if (pathingProbeBatch != null || !autoFindProbeBatch)
            return;

        pathingProbeBatch = FindObjectOfType<SteamAudioProbeBatch>();
#if UNITY_EDITOR
        if (pathingProbeBatch != null)
            return;

        var sceneName = SceneManager.GetActiveScene().name;
        var asset = AssetDatabase.LoadAssetAtPath<SerializedData>($"Assets/Scenes/{sceneName}_Pathing Probes.asset");
        if (asset == null)
            return;

        foreach (var batch in FindObjectsOfType<SteamAudioProbeBatch>())
        {
            if (batch.asset == null)
            {
                batch.asset = asset;
                EditorUtility.SetDirty(batch);
            }
            pathingProbeBatch = batch;
            return;
        }
#endif
    }

    static bool IsProbeBatchReady(SteamAudioProbeBatch batch) =>
        batch != null && batch.asset != null;

    IEnumerator StartSourcesRoutine()
    {
        CollectSources();
        if (mTracked.Count == 0)
            yield break;

        NotifyListener();
        ApplySteamAudioSettings();
        yield return RefreshSteamSourcesRoutine();

        var interval = SteamAudioSettings.Singleton != null
            ? SteamAudioSettings.Singleton.simulationUpdateInterval
            : 0.15f;
        yield return new WaitForSeconds(interval * 2f);

        foreach (var tracked in mTracked)
        {
            if (clip != null)
                tracked.audio.clip = clip;
            tracked.audio.loop = loop;
            tracked.audio.Play();
        }
    }

    // ── Arrows (XZ 평면, 수평만) ─────────────────────────────────────

    static bool TryProjectToXZ(UnityEngine.Vector3 direction, out UnityEngine.Vector3 flatDirection)
    {
        flatDirection = new UnityEngine.Vector3(direction.x, 0f, direction.z);
        if (flatDirection.sqrMagnitude < FlatDirEpsilonSq)
            return false;
        flatDirection.Normalize();
        return true;
    }

    static UnityEngine.Vector3 FlatOrigin(UnityEngine.Vector3 listenerPos, float height)
    {
        return new UnityEngine.Vector3(listenerPos.x, listenerPos.y + height, listenerPos.z);
    }

    ArrowLayout ComputeArrowLayout()
    {
        var pos = transform.position;
        var layout = new ArrowLayout
        {
            center = FlatOrigin(pos, originHeight),
            radialOffset = arrowStartOffset
        };

        if (!autoFitArrowLayout)
            return layout;

        var col = GetComponent<Collider>();
        if (col != null)
        {
            var bounds = col.bounds;
            layout.center = new UnityEngine.Vector3(pos.x, bounds.max.y + arrowLayoutPadding, pos.z);
            layout.radialOffset = Mathf.Max(bounds.extents.x, bounds.extents.z) + arrowLayoutPadding;
            return layout;
        }

        if (TryGetComponent<Renderer>(out var renderer))
        {
            var bounds = renderer.bounds;
            layout.center = new UnityEngine.Vector3(pos.x, bounds.max.y + arrowLayoutPadding, pos.z);
            layout.radialOffset = Mathf.Max(bounds.extents.x, bounds.extents.z) + arrowLayoutPadding;
        }

        return layout;
    }

    static UnityEngine.Vector3 GetArrowStart(ArrowLayout layout, UnityEngine.Vector3 flatDir)
    {
        return layout.center + flatDir * layout.radialOffset;
    }

    void DrawArrows(ArrowLayout layout)
    {
        ResetArrowPool();

        foreach (var tracked in mTracked)
        {
            if (!showDirect || !tracked.arrowVisible)
                continue;

            var aud = tracked.displayAudibility;
            if (!aud.inRange)
                continue;

            var toSource = tracked.steam.transform.position - layout.center;
            if (!TryProjectToXZ(toSource, out var sourceDir))
                continue;

            DrawArrow(sourceDir, aud.totalGain, layout, directColor);
        }

        HideUnusedArrows();
    }

    static bool TryGetPathingShDirection(SteamAudioSource source, out UnityEngine.Vector3 direction, out float energy)
    {
        direction = UnityEngine.Vector3.zero;
        energy = 0f;
#if STEAMAUDIO_ENABLED
        var outputs = source.GetOutputs(SimulationFlags.Pathing);
        var order = Mathf.Max(1, outputs.pathing.order);
        var count = (order + 1) * (order + 1);
        if (outputs.pathing.shCoeffs == System.IntPtr.Zero || count < 4)
            return false;

        var sh = new float[count];
        Marshal.Copy(outputs.pathing.shCoeffs, sh, 0, count);
        var steamDir = new SteamAudioVector3 { x = sh[1], y = sh[2], z = sh[3] };
        direction = Common.ConvertVector(steamDir);
        energy = Mathf.Sqrt(Mathf.Max(0f, sh[1] * sh[1] + sh[2] * sh[2] + sh[3] * sh[3]));
        if (direction.sqrMagnitude <= 1e-6f)
            return false;
        direction.Normalize();
        return energy > 1e-4f;
#else
        return false;
#endif
    }

    void DrawArrow(UnityEngine.Vector3 direction, float weight, ArrowLayout layout, Color color)
    {
        if (!showInGameView || !TryProjectToXZ(direction, out var flatDir))
            return;

        var length = Mathf.Lerp(minArrowLength, maxArrowLength, Mathf.Clamp01(weight));
        var start = GetArrowStart(layout, flatDir);
        var tip = start + flatDir * length;
        DrawArrowLines(GetArrowVisual(), start, tip, flatDir, color);
    }

    void OnDrawGizmos()
    {
        if (!Application.isPlaying || !showGizmos || !showArrows || !mInitialized)
            return;

        var layout = ComputeArrowLayout();
        foreach (var tracked in mTracked)
        {
            if (!showDirect || !tracked.arrowVisible)
                continue;

            var aud = tracked.displayAudibility;
            if (!aud.inRange)
                continue;

            var toSource = tracked.steam.transform.position - layout.center;
            if (TryProjectToXZ(toSource, out var sourceDir))
                GizmosArrow(sourceDir, aud.totalGain, layout, directColor);
        }
    }

    void GizmosArrow(UnityEngine.Vector3 direction, float weight, ArrowLayout layout, Color color)
    {
        if (!TryProjectToXZ(direction, out var flatDir))
            return;

        var length = Mathf.Lerp(minArrowLength, maxArrowLength, Mathf.Clamp01(weight));
        var start = GetArrowStart(layout, flatDir);
        var tip = start + flatDir * length;
        var headBack = flatDir * headLength;
        var side = UnityEngine.Vector3.Cross(flatDir, UnityEngine.Vector3.up).normalized;
        var spread = Quaternion.AngleAxis(headAngle, side) * -flatDir;
        Gizmos.color = color;
        Gizmos.DrawLine(start, tip);
        Gizmos.DrawLine(tip, tip - headBack + spread * headLength * 0.35f);
        Gizmos.DrawLine(tip, tip - headBack - spread * headLength * 0.35f);
    }

    void DrawArrowLines(ArrowVisual visual, UnityEngine.Vector3 origin, UnityEngine.Vector3 tip, UnityEngine.Vector3 flatDir, Color color)
    {
        visual.root.SetActive(true);
        SetLine(visual.shaft, origin, tip, color);
        var back = flatDir * headLength;
        var side = UnityEngine.Vector3.Cross(flatDir, UnityEngine.Vector3.up).normalized;
        var spread = Quaternion.AngleAxis(headAngle, side) * -flatDir;
        SetLine(visual.headLeft, tip, tip - back + spread * headLength * 0.35f, color);
        SetLine(visual.headRight, tip, tip - back - spread * headLength * 0.35f, color);
    }

    void SetLine(LineRenderer line, UnityEngine.Vector3 start, UnityEngine.Vector3 end, Color color)
    {
        line.startColor = color;
        line.endColor = color;
        line.SetPosition(0, start);
        line.SetPosition(1, end);
    }

    ArrowVisual GetArrowVisual()
    {
        if (mActiveArrowCount < mArrowPool.Count)
            return mArrowPool[mActiveArrowCount++];
        var visual = CreateArrowVisual(mActiveArrowCount);
        mArrowPool.Add(visual);
        mActiveArrowCount++;
        return visual;
    }

    ArrowVisual CreateArrowVisual(int index)
    {
        var root = new GameObject($"SoundArrow_{index}");
        root.transform.SetParent(transform, false);
        return new ArrowVisual
        {
            root = root,
            shaft = CreateLineRenderer(root.transform, "Shaft"),
            headLeft = CreateLineRenderer(root.transform, "HeadLeft"),
            headRight = CreateLineRenderer(root.transform, "HeadRight")
        };
    }

    LineRenderer CreateLineRenderer(Transform parent, string name)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        var line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = true;
        line.alignment = LineAlignment.View;
        line.material = GetLineMaterial();
        line.startWidth = lineWidth;
        line.endWidth = lineWidth * 0.85f;
        line.numCornerVertices = 4;
        line.positionCount = 2;
        line.numCapVertices = 6;
        line.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.textureMode = LineTextureMode.Stretch;
        return line;
    }

    static UnityEngine.Material GetLineMaterial()
    {
        if (sLineMaterial != null)
            return sLineMaterial;
        var shader = Shader.Find("Sprites/Default") ?? Shader.Find("Unlit/Color");
        sLineMaterial = new UnityEngine.Material(shader);
        sLineMaterial.renderQueue = 3100;
        return sLineMaterial;
    }

    void ResetArrowPool() => mActiveArrowCount = 0;

    void HideUnusedArrows()
    {
        for (var i = mActiveArrowCount; i < mArrowPool.Count; i++)
            mArrowPool[i].root.SetActive(false);
    }

    void OnGUI()
    {
        if (!showDebugInfo || !Application.isPlaying)
            return;

        var y = 10;
        GUI.Label(new Rect(10, y, 900, 24),
            mInitialized ? $"SoundSensor @ {transform.position}" : "초기화 중…");
        y += 24;

        if (mTracked.Count == 0)
        {
            GUI.Label(new Rect(10, y, 900, 24), "SteamAudioSource 없음");
            return;
        }

        foreach (var tracked in mTracked)
        {
            var raw = tracked.audibility;
            var aud = tracked.displayAudibility;
            var range = aud.inRange ? "IN" : "OUT";
            var splDb = EvaluateSplAttenuationDb(raw.distance, minDistance, attenuationModel);
            GUI.Label(new Rect(10, y, 900, 24),
                $"[{tracked.steam.name}] {range} Dist {raw.distance:F1}/{maxDistance:F0}m | " +
                $"Model {attenuationModel} SPL {splDb:F1}dB | " +
                $"DistG {aud.distanceGain:F3} | Occ {aud.occlusion:F3} Portal {aud.portalGain:F3} | " +
                $"Direct {aud.directGain:F3} Path {aud.pathingGain:F3} Total {aud.totalGain:F3} | " +
                $"Vol {tracked.audio.volume:F3} | Bake {(aud.pathingBaked ? "OK" : "NO")}");
            y += 24;
        }

        y += 8;
        GUI.Label(new Rect(10, y, 900, 24),
            "초록=음원 방향 (XZ) | 길이=가청 강도");
    }

    static class SoundSensorPathingViz
    {
        struct Segment
        {
            public UnityEngine.Vector3 from;
            public UnityEngine.Vector3 to;
            public bool occluded;
        }

        static readonly List<Segment> sSegments = new List<Segment>();
        static readonly PathingVisualizationCallback sCallback = OnPathingVisualization;
        static bool sRegistered;

        public static void Register()
        {
            if (sRegistered) return;
            PathingVisualizationBridge.Callback = sCallback;
            sRegistered = true;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterOnLoad() => Register();

        static void OnPathingVisualization(SteamAudioVector3 from, SteamAudioVector3 to, Bool occluded, System.IntPtr userData)
        {
            lock (sSegments)
            {
                sSegments.Add(new Segment
                {
                    from = Common.ConvertVector(from),
                    to = Common.ConvertVector(to),
                    occluded = occluded == Bool.True
                });
            }
        }

        public static void ClearSegments()
        {
            lock (sSegments) sSegments.Clear();
        }

        public static bool TryGetArrivalDirection(
            UnityEngine.Vector3 listenerPosition, float maxDist,
            out UnityEngine.Vector3 direction, out float weight)
        {
            direction = UnityEngine.Vector3.zero;
            weight = 0f;

            var listenerFlat = new UnityEngine.Vector3(listenerPosition.x, 0f, listenerPosition.z);
            var sum = UnityEngine.Vector3.zero;
            var totalWeight = 0f;
            var segmentCount = 0;

            lock (sSegments)
            {
                segmentCount = sSegments.Count;
                for (var idx = 0; idx < segmentCount; idx++)
                {
                    var segment = sSegments[idx];
                    AccumulateArrivalSegment(segment, listenerFlat, maxDist, ref sum, ref totalWeight);
                }
            }

            if (totalWeight <= 1e-4f || sum.sqrMagnitude <= FlatDirEpsilonSq)
                return false;

            direction = sum.normalized;
            weight = Mathf.Clamp01(totalWeight / Mathf.Max(segmentCount, 1));
            return true;
        }

        static void AccumulateArrivalSegment(
            Segment segment,
            UnityEngine.Vector3 listenerFlat,
            float maxDist,
            ref UnityEngine.Vector3 sum,
            ref float totalWeight)
        {
            var fromFlat = new UnityEngine.Vector3(segment.from.x, 0f, segment.from.z);
            var toFlat = new UnityEngine.Vector3(segment.to.x, 0f, segment.to.z);
            var distToFrom = UnityEngine.Vector3.Distance(listenerFlat, fromFlat);
            var distToTo = UnityEngine.Vector3.Distance(listenerFlat, toFlat);

            // 리스너에 가까운 쪽 → 먼 쪽: 구멍/우회 진행 방향
            var near = distToFrom <= distToTo ? fromFlat : toFlat;
            var far = distToFrom <= distToTo ? toFlat : fromFlat;
            var dist = Mathf.Min(distToFrom, distToTo);
            if (dist > maxDist)
                return;

            var segmentDir = far - near;
            segmentDir.y = 0f;
            if (segmentDir.sqrMagnitude < FlatDirEpsilonSq)
            {
                segmentDir = near - listenerFlat;
                segmentDir.y = 0f;
            }
            if (segmentDir.sqrMagnitude < FlatDirEpsilonSq)
                return;

            segmentDir.Normalize();
            var segmentWeight = 1f / (1f + dist);
            if (!segment.occluded)
                segmentWeight *= 2f;

            sum += segmentDir * segmentWeight;
            totalWeight += segmentWeight;
        }
    }
}
