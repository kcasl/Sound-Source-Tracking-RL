using Unity.MLAgents;
using Unity.MLAgents.Actuators;
using Unity.MLAgents.Sensors;
using UnityEngine;

/// <summary>
/// SoundSensor 기반 음원 추적 RL 에이전트.
///
/// 스텝 파이프라인:
///   OnActionReceived → ApplyMovement → ApplyAllRewards → CheckTermination → CheckTimeout
///
/// Inspector 블록(Observations / Actions / Rewards)으로 관측·행동·보상을 튜닝.
/// Ray Perception은 ML-Agents Ray Perception Sensor 3D 컴포넌트를 별도 추가.
/// </summary>
[RequireComponent(typeof(SoundSensor))]
public class SoundSourceTrackingAgent : Agent
{
    // ── Inspector tuning blocks ───────────────────────────────────────

    /// <summary>에피소드 시작 시 에이전트만 재스폰. SoundSourceSpawner와 무관.</summary>
    [System.Serializable]
    public class AgentRespawnSettings
    {
        [Tooltip("에피소드 시작 시 이 Collider bounds 안에서 에이전트만 재배치")]
        public Collider spawnVolume;
        public float edgeInset = 0.35f;
        public int maxPlacementAttempts = 32;
        public bool snapToGround = true;
        public LayerMask groundMask = ~0;
        public float groundRayStartHeight = 2f;
        public float groundRayLength = 6f;
        public bool randomizeYaw = true;
    }

    [System.Serializable]
    public class ObservationSettings
    {
        [Header("Sound (from SoundSensor)")]
        [Tooltip("1=소리 들림, 0=무음. 무음이면 다른 sound obs도 0")]
        public bool soundHasSignal = true;
        public bool soundDirectionXZ = true;
        public bool soundTotalGain = true;
        public bool soundDistanceNormalized = true;
        public bool soundOcclusion = true;
        [Tooltip("좌/우 가청성 비교 [-1,1]. 문/코너 쪽 힌트")]
        public bool soundLateralGainBias = true;

        [Header("Body")]
        public bool velocityLocalXZ = true;
        public bool forwardXZ = true;

        [Header("Optional cheat / curriculum")]
        [Tooltip("true면 음원까지 GT 방향·거리 추가. 초기 학습 가속용")]
        public bool groundTruthToSource = false;
    }

    public enum ActionSpaceMode { Continuous, Discrete }

    [System.Serializable]
    public class ActionSettings
    {
        public ActionSpaceMode mode = ActionSpaceMode.Continuous;
        [Tooltip("Continuous: [0]=전진, [1]=회전, [2]=좌우 스트레이프")]
        public bool enableLateralMovement = true;
        public float moveSpeed = 4f;
        public float strafeSpeed = 3f;
        public float turnSpeedDeg = 140f;
        public float continuousMoveScale = 1f;
        public float continuousTurnScale = 1f;
        public float continuousStrafeScale = 1f;
    }

    /// <summary>보상 튜닝. 각 Apply*Reward 메서드와 1:1 대응.</summary>
    [System.Serializable]
    public class RewardSettings
    {
        [Header("① 성공 / 실패 종료")]
        [Tooltip("음원 successDistance 이내 도달 시 1회 지급 → EndEpisode")]
        public float successReward = 1f;
        [Tooltip("이 거리(m) 이내면 성공 처리")]
        public float successDistance = 1.5f;
        [Tooltip("0=비활성. 음원과 이 거리(m) 이상 벌어지면 실패 종료")]
        public float failDistance = 0f;
        [Tooltip("실패 종료 시 패널티 (양수 입력 → 음수 보상으로 적용)")]
        public float failPenalty = 0.5f;

        [Header("② 스텝 비용")]
        [Tooltip("매 결정 스텝마다 더함")]
        public float stepPenalty = -0.0008f;
        [Tooltip("MaxStep 타임아웃 시 패널티")]
        public float timeoutPenalty = -0.25f;

        [Header("③ Shaping — 거리 (GT)")]
        [Tooltip("벽 우회 학습 시 끄는 것 권장")]
        public bool enableDistanceShaping = false;
        [Tooltip("보상 = (이전거리 - 현재거리) × 이 값")]
        public float distanceShaping = 0.03f;

        [Header("④ Shaping — 가청성")]
        public bool enableAudibilityShaping = true;
        [Tooltip("보상 = (현재Gain - 이전Gain) × 이 값")]
        public float audibilityShaping = 0.045f;

        [Header("⑤ Shaping — 소리 방향 정렬")]
        public bool enableAlignmentReward = true;
        [Tooltip("보상 = dot(전방, 소리방향) × 전진입력 × 이 값")]
        public float alignmentReward = 0.008f;

        [Header("⑥ 정지 억제 (선택)")]
        public bool enableIdlePenalty = false;
        public float idleSpeedThreshold = 0.05f;
        public float idlePenalty = -0.0003f;

        [Header("⑦ 벽 근접 패널티")]
        [Tooltip("벽 따라 탐색 시 끄는 것 권장")]
        public bool enableWallProximityPenalty = false;
        public bool autoFitWallCheckRadius = true;
        public float wallCheckDistance = 1.2f;
        public float wallCheckRadius = 0.38f;
        public LayerMask wallLayerMask = ~0;
        [Tooltip("벽에 가까울수록 penalty × (1 - dist/checkDist) × 이 값")]
        public float wallProximityPenalty = -0.0015f;

        [Header("⑧ Active listening — 회전 탐색")]
        public bool enableActiveListeningReward = true;
        [Tooltip("보상 = |회전입력| × gain증가분 × 이 값")]
        public float activeListeningReward = 0.04f;
        public float activeListeningTurnThreshold = 0.15f;
        [Tooltip("true면 벽 근처에서만 active listening 보상")]
        public bool activeListeningNearWallOnly = true;
    }

    // ── Inspector references ──────────────────────────────────────────

    [Header("Agent Respawn")]
    public AgentRespawnSettings agentRespawn = new AgentRespawnSettings();

    [Header("Sound Source (선택)")]
    public SoundSourceSpawner sourceSpawner;
    public bool respawnSoundSourceOnEpisodeBegin;

    [Header("Observations")]
    public ObservationSettings observations = new ObservationSettings();

    [Header("Actions")]
    public ActionSettings actions = new ActionSettings();

    [Header("Rewards")]
    public RewardSettings rewards = new RewardSettings();

    [Header("Training")]
    public int maxStepsPerEpisode = 2000;
    public bool disableManualSoundSensorMovement = true;

    // ── Constants ─────────────────────────────────────────────────────

    const int DiscreteForward = 1;
    const int DiscreteTurnLeft = 2;
    const int DiscreteTurnRight = 3;
    const float MinInputThreshold = 0.05f;
    const float WallCastOriginHeight = 0.35f;
    const float FlatDirEpsilon = 1e-6f;

    // ── Runtime cache (GC 없음) ───────────────────────────────────────

    SoundSensor mSensor;
    int mCachedObservationCount;

    Vector3 mCachedVelocityLocalXZ;
    Vector3 mCachedForwardXZ = Vector3.forward;

    float mLastDistanceToSource = float.MaxValue;
    float mLastAudibility;
    float mLastMoveInput;
    float mLastTurnInput;

    Transform mCurrentTarget;
    bool mEpisodeSucceeded;

    // 스텝당 센서 1회 샘플 (보상·관측 중복 호출 방지)
    SoundSensor.SoundSensorReading mStepReading;
    bool mHasStepReading;
    float mStepLateralBias;
    bool mHasStepLateralBias;

    // 벽 SphereCast 재사용
    RaycastHit mWallHit;
    Vector3 mWallCastOrigin;
    Vector3 mWallCastDir;

    // ── ML-Agents lifecycle ───────────────────────────────────────────

    public override void Initialize()
    {
        mSensor = GetComponent<SoundSensor>();
        if (disableManualSoundSensorMovement && mSensor != null)
            mSensor.enableWasdMovement = false;

        MaxStep = maxStepsPerEpisode;
        mCachedObservationCount = ComputeObservationCount();
        AutoFitWallCheckRadius();

        Debug.Log(
            $"[SoundSourceTrackingAgent] VectorObs={mCachedObservationCount} | " +
            $"ContinuousActions={GetContinuousActionCount()} | MaxStep={MaxStep}",
            this);
    }

    public override void OnEpisodeBegin()
    {
        mEpisodeSucceeded = false;
        RespawnAgentInVolume();

        if (respawnSoundSourceOnEpisodeBegin && sourceSpawner != null)
            sourceSpawner.RespawnAll();

        ResetEpisodeStats();
    }

    public override void CollectObservations(VectorSensor sensor)
    {
        RefreshStepSensorCache();

        CollectSoundObservations(sensor);
        CollectBodyObservations(sensor);

        if (observations.groundTruthToSource)
            CollectGroundTruthObservations(sensor);
    }

    public int GetExpectedObservationCount() => mCachedObservationCount;

    public int GetContinuousActionCount()
    {
        if (actions.mode != ActionSpaceMode.Continuous)
            return 0;
        return actions.enableLateralMovement ? 3 : 2;
    }

    public int GetDiscreteBranchCount() =>
        actions.mode == ActionSpaceMode.Discrete ? 1 : 0;

    public int GetDiscreteBranchSize() => 4;

    public override void OnActionReceived(ActionBuffers actionBuffers)
    {
        ApplyMovement(actionBuffers);
        RefreshStepSensorCache();
        ApplyAllRewards();
        CheckTermination();
        CheckTimeout();
    }

    public override void Heuristic(in ActionBuffers actionsOut)
    {
        var continuous = actionsOut.ContinuousActions;
        if (continuous.Length < 2)
            return;

        continuous[0] = Input.GetKey(KeyCode.W) ? 1f : Input.GetKey(KeyCode.S) ? -1f : 0f;
        continuous[1] = Input.GetKey(KeyCode.A) ? -1f : Input.GetKey(KeyCode.D) ? 1f : 0f;

        if (continuous.Length >= 3 && actions.enableLateralMovement)
            continuous[2] = Input.GetKey(KeyCode.Q) ? -1f : Input.GetKey(KeyCode.E) ? 1f : 0f;
    }

    // ── Observations ──────────────────────────────────────────────────

    int ComputeObservationCount()
    {
        var count = 0;
        if (observations.soundHasSignal) count++;
        if (observations.soundDirectionXZ) count += 2;
        if (observations.soundTotalGain) count++;
        if (observations.soundDistanceNormalized) count++;
        if (observations.soundOcclusion) count++;
        if (observations.soundLateralGainBias) count++;
        if (observations.velocityLocalXZ) count += 2;
        if (observations.forwardXZ) count += 2;
        if (observations.groundTruthToSource) count += 3;
        return count;
    }

    /// <summary>스텝당 SoundSensor 읽기 1회. CollectObservations·보상에서 공유.</summary>
    void RefreshStepSensorCache()
    {
        mHasStepReading = mSensor != null &&
                          mSensor.IsSensorReady &&
                          mSensor.TryGetPrimaryReading(out mStepReading);

        mHasStepLateralBias = false;
        mStepLateralBias = 0f;
        if (mHasStepReading && observations.soundLateralGainBias && mSensor.TryGetLateralGainBias(out mStepLateralBias))
            mHasStepLateralBias = true;
    }

    void CollectSoundObservations(VectorSensor sensor)
    {
        if (observations.soundHasSignal)
            sensor.AddObservation(mHasStepReading ? 1f : 0f);

        if (observations.soundDirectionXZ)
        {
            sensor.AddObservation(mHasStepReading ? mStepReading.directionXZ.x : 0f);
            sensor.AddObservation(mHasStepReading ? mStepReading.directionXZ.z : 0f);
        }

        if (observations.soundTotalGain)
            sensor.AddObservation(mHasStepReading ? mStepReading.totalGain : 0f);

        if (observations.soundDistanceNormalized)
        {
            var normDist = 0f;
            if (mHasStepReading && mSensor.maxDistance > 1e-3f)
                normDist = Mathf.Clamp01(mStepReading.distance / mSensor.maxDistance);
            sensor.AddObservation(normDist);
        }

        if (observations.soundOcclusion)
            sensor.AddObservation(mHasStepReading ? mStepReading.occlusion : 0f);

        if (observations.soundLateralGainBias)
            sensor.AddObservation(mHasStepLateralBias ? mStepLateralBias : 0f);
    }

    void CollectBodyObservations(VectorSensor sensor)
    {
        if (observations.velocityLocalXZ)
        {
            sensor.AddObservation(mCachedVelocityLocalXZ.x);
            sensor.AddObservation(mCachedVelocityLocalXZ.z);
        }

        if (observations.forwardXZ)
        {
            sensor.AddObservation(mCachedForwardXZ.x);
            sensor.AddObservation(mCachedForwardXZ.z);
        }
    }

    void CollectGroundTruthObservations(VectorSensor sensor)
    {
        if (mCurrentTarget == null)
        {
            sensor.AddObservation(0f);
            sensor.AddObservation(0f);
            sensor.AddObservation(0f);
            return;
        }

        var toTarget = mCurrentTarget.position - transform.position;
        toTarget.y = 0f;
        var dist = toTarget.magnitude;
        if (dist <= FlatDirEpsilon)
        {
            sensor.AddObservation(0f);
            sensor.AddObservation(0f);
            sensor.AddObservation(0f);
            return;
        }

        var dir = toTarget / dist;
        var maxDist = mSensor != null ? mSensor.maxDistance : 20f;
        sensor.AddObservation(dir.x);
        sensor.AddObservation(dir.z);
        sensor.AddObservation(Mathf.Clamp01(dist / Mathf.Max(maxDist, 1f)));
    }

    // ── Movement ──────────────────────────────────────────────────────

    void ApplyMovement(ActionBuffers actionBuffers)
    {
        ParseActionInputs(actionBuffers, out var moveInput, out var turnInput, out var strafeInput);
        mLastMoveInput = moveInput;
        mLastTurnInput = turnInput;

        var prevPos = transform.position;
        var dt = Time.deltaTime;

        transform.Rotate(0f, turnInput * actions.turnSpeedDeg * dt, 0f, Space.World);
        transform.position += transform.forward * (moveInput * actions.moveSpeed * dt);
        if (actions.enableLateralMovement)
            transform.position += transform.right * (strafeInput * actions.strafeSpeed * dt);

        CacheBodyState(prevPos, dt);
    }

    void ParseActionInputs(ActionBuffers actionBuffers, out float moveInput, out float turnInput, out float strafeInput)
    {
        moveInput = 0f;
        turnInput = 0f;
        strafeInput = 0f;

        if (actions.mode == ActionSpaceMode.Continuous)
        {
            var c = actionBuffers.ContinuousActions;
            if (c.Length > 0)
                moveInput = Mathf.Clamp(c[0], -1f, 1f) * actions.continuousMoveScale;
            if (c.Length > 1)
                turnInput = Mathf.Clamp(c[1], -1f, 1f) * actions.continuousTurnScale;
            if (actions.enableLateralMovement && c.Length > 2)
                strafeInput = Mathf.Clamp(c[2], -1f, 1f) * actions.continuousStrafeScale;
            return;
        }

        switch (actionBuffers.DiscreteActions[0])
        {
            case DiscreteForward: moveInput = 1f; break;
            case DiscreteTurnLeft: turnInput = -1f; break;
            case DiscreteTurnRight: turnInput = 1f; break;
        }
    }

    void CacheBodyState(Vector3 prevPos, float dt)
    {
        var worldVel = (transform.position - prevPos) / Mathf.Max(dt, 1e-5f);
        worldVel.y = 0f;
        mCachedVelocityLocalXZ = transform.InverseTransformDirection(worldVel);
        mCachedVelocityLocalXZ.y = 0f;

        mCachedForwardXZ = transform.forward;
        mCachedForwardXZ.y = 0f;
        if (mCachedForwardXZ.sqrMagnitude > FlatDirEpsilon)
            mCachedForwardXZ.Normalize();
        else
            mCachedForwardXZ = Vector3.forward;
    }

    // ── Rewards ───────────────────────────────────────────────────────

    void ResetEpisodeStats()
    {
        mCachedVelocityLocalXZ = Vector3.zero;
        mCachedForwardXZ = Vector3.forward;
        mLastMoveInput = 0f;
        mLastTurnInput = 0f;
        mLastDistanceToSource = float.MaxValue;
        mLastAudibility = 0f;
        mCurrentTarget = ResolveTargetTransform();
        CacheShapingBaselines();
    }

    void CacheShapingBaselines()
    {
        if (mCurrentTarget != null)
            mLastDistanceToSource = GetFlatDistanceToTarget();

        RefreshStepSensorCache();
        if (mHasStepReading)
            mLastAudibility = mStepReading.totalGain;
    }

    void ApplyAllRewards()
    {
        ApplyStepPenalty();
        ApplyDistanceShapingReward();
        ApplyActiveListeningReward();
        ApplyAudibilityShapingReward();
        ApplyAlignmentReward();
        ApplyIdlePenalty();
        ApplyWallProximityPenalty();
    }

    void ApplyStepPenalty()
    {
        if (rewards.stepPenalty != 0f)
            AddReward(rewards.stepPenalty);
    }

    void ApplyDistanceShapingReward()
    {
        if (!rewards.enableDistanceShaping || mCurrentTarget == null)
            return;

        var dist = GetFlatDistanceToTarget();
        AddReward((mLastDistanceToSource - dist) * rewards.distanceShaping);
        mLastDistanceToSource = dist;
    }

    void ApplyAudibilityShapingReward()
    {
        if (!rewards.enableAudibilityShaping || !mHasStepReading)
            return;

        var audDelta = mStepReading.totalGain - mLastAudibility;
        AddReward(audDelta * rewards.audibilityShaping);
        mLastAudibility = mStepReading.totalGain;
    }

    void ApplyAlignmentReward()
    {
        if (!rewards.enableAlignmentReward || rewards.alignmentReward == 0f)
            return;
        if (mLastMoveInput <= MinInputThreshold || !mHasStepReading)
            return;

        var align = Vector3.Dot(mCachedForwardXZ, mStepReading.directionXZ);
        if (align <= 0f)
            return;

        AddReward(align * mLastMoveInput * rewards.alignmentReward);
    }

    void ApplyActiveListeningReward()
    {
        if (!rewards.enableActiveListeningReward || rewards.activeListeningReward == 0f)
            return;
        if (Mathf.Abs(mLastTurnInput) < rewards.activeListeningTurnThreshold)
            return;
        if (rewards.activeListeningNearWallOnly && !TryGetWallAhead(out _))
            return;
        if (!mHasStepReading)
            return;

        var audDelta = mStepReading.totalGain - mLastAudibility;
        if (audDelta <= 0f)
            return;

        AddReward(Mathf.Abs(mLastTurnInput) * audDelta * rewards.activeListeningReward);
    }

    void ApplyIdlePenalty()
    {
        if (!rewards.enableIdlePenalty || rewards.idlePenalty == 0f)
            return;
        if (mCachedVelocityLocalXZ.magnitude < rewards.idleSpeedThreshold)
            AddReward(rewards.idlePenalty);
    }

    void ApplyWallProximityPenalty()
    {
        if (!rewards.enableWallProximityPenalty || rewards.wallProximityPenalty == 0f)
            return;
        if (!TryGetWallAhead(out mWallHit))
            return;

        var closeness = 1f - Mathf.Clamp01(mWallHit.distance / rewards.wallCheckDistance);
        if (closeness > 0f)
            AddReward(closeness * rewards.wallProximityPenalty);
    }

    // ── Termination ───────────────────────────────────────────────────

    void CheckTermination()
    {
        if (mCurrentTarget == null)
            return;

        var dist = Vector3.Distance(transform.position, mCurrentTarget.position);

        if (dist <= rewards.successDistance)
        {
            AddReward(rewards.successReward);
            mEpisodeSucceeded = true;
            EndEpisode();
            return;
        }

        if (rewards.failDistance > 0f && dist >= rewards.failDistance)
        {
            AddReward(-Mathf.Abs(rewards.failPenalty));
            EndEpisode();
        }
    }

    void CheckTimeout()
    {
        if (mEpisodeSucceeded || rewards.timeoutPenalty == 0f)
            return;
        if (StepCount + 1 < MaxStep)
            return;

        AddReward(rewards.timeoutPenalty);
    }

    // ── Physics helpers ───────────────────────────────────────────────

    /// <summary>전방 XZ SphereCast. 벽 근접 패널티·active listening 공용.</summary>
    bool TryGetWallAhead(out RaycastHit hit)
    {
        hit = default;
        if (rewards.wallCheckDistance <= 0.01f)
            return false;

        mWallCastOrigin = transform.position + Vector3.up * WallCastOriginHeight;
        mWallCastDir = mCachedForwardXZ;

        return Physics.SphereCast(
            mWallCastOrigin, rewards.wallCheckRadius, mWallCastDir, out hit,
            rewards.wallCheckDistance, rewards.wallLayerMask, QueryTriggerInteraction.Ignore);
    }

    void AutoFitWallCheckRadius()
    {
        if (!rewards.autoFitWallCheckRadius)
            return;

        var col = GetComponent<Collider>();
        if (col == null)
            return;

        var ext = col.bounds.extents;
        rewards.wallCheckRadius = Mathf.Max(ext.x, ext.z) * 0.85f;
    }

    float GetFlatDistanceToTarget()
    {
        var flat = transform.position;
        var target = mCurrentTarget.position;
        flat.y = 0f;
        target.y = 0f;
        return Vector3.Distance(flat, target);
    }

    // ── Respawn & target ──────────────────────────────────────────────

    void RespawnAgentInVolume()
    {
        var volume = agentRespawn.spawnVolume;
        if (volume == null)
        {
            Debug.LogWarning("[SoundSourceTrackingAgent] agentRespawn.spawnVolume 미할당", this);
            return;
        }

        Vector3 point;
        if (agentRespawn.snapToGround)
        {
            if (!SpawnVolumeUtility.TryGetRandomGroundPoint(
                    volume, agentRespawn.edgeInset, agentRespawn.maxPlacementAttempts,
                    agentRespawn.groundMask, agentRespawn.groundRayStartHeight,
                    agentRespawn.groundRayLength, out point))
                point = volume.bounds.center;
        }
        else if (!SpawnVolumeUtility.TryGetRandomPoint(
                     volume, agentRespawn.edgeInset, agentRespawn.maxPlacementAttempts, out point))
        {
            point = volume.bounds.center;
        }

        var yaw = agentRespawn.randomizeYaw ? Random.Range(0f, 360f) : transform.eulerAngles.y;
        transform.SetPositionAndRotation(point, Quaternion.Euler(0f, yaw, 0f));
    }

    Transform ResolveTargetTransform()
    {
        if (mSensor?.soundSources != null)
        {
            foreach (var src in mSensor.soundSources)
            {
                if (src != null)
                    return src.transform;
            }
        }

        if (sourceSpawner != null && sourceSpawner.ActiveSteamSources.Length > 0)
            return sourceSpawner.ActiveSteamSources[0].transform;

        return null;
    }

#if UNITY_EDITOR
    void OnDrawGizmosSelected()
    {
        if (agentRespawn.spawnVolume == null)
            return;

        Gizmos.color = new Color(0.2f, 0.75f, 1f, 0.9f);
        Gizmos.DrawWireCube(agentRespawn.spawnVolume.bounds.center, agentRespawn.spawnVolume.bounds.size);
    }
#endif
}
