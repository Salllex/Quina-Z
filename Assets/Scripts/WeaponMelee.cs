using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Melee weapon (knife, bat, machete...). Stats come from a MeleeData asset.
///
/// A swing fires a ray every 'rayInterval' seconds, sweeping from the start angle to the end angle of the arc
/// relative to where the camera is looking. A target caught by several rays is only damaged once per swing.
///
/// Rede (autoridade no cliente):
///   Quem decide se o golpe acertou é o jogador que ataca, com aquilo que vê no ecrã. O feedback (som de
///   impacto, parar o golpe) é imediato. Depois envia ao host "acertei no alvo X, no collider Y" e o host só
///   valida (dono da arma, ritmo dos golpes, distância plausível, um dano por alvo por golpe) e aplica o dano.
///   Antes, o cliente mandava os raios e o host fazia o raycast contra as posições DELE dos zombies, que chegam
///   com atraso: no ecrã do cliente acertava, no host falhava. Num co-op PvE a batota não é uma preocupação,
///   por isso esta troca compensa.
///
/// Profundidade (configurável no MeleeData):
///   - Ataque pesado: segurar o botão esquerdo e largar. Mais dano e alcance, varre vários alvos e atordoa,
///     mas é mais lento. Com isto ligado, o ataque normal sai ao largar o botão.
///   - Bloquear (botão direito): reduz o dano dos golpes de zombies vindos da frente. Começar a bloquear
///     mesmo antes do golpe é um parry: dano 0 e o zombie fica atordoado.
///   - Posições do modelo (puxar atrás ao carregar, baixar ao bloquear) são feitas por código, porque não há
///     animações para isso: afina-as em "Poses" ou desliga-as.
/// </summary>
public class WeaponMelee : Weapon
{
    [Header("Melee")]
    public MeleeData data;

    [Header("Rede (validação no host)")]
    [Tooltip("Metros de folga na verificação de distância do host. O host vê o atacante e o alvo com atraso, " +
             "por isso aceita hits um pouco para lá do alcance da arma.")]
    public float serverRangeSlack = 3f;

    [Header("Poses (sem animações próprias)")]
    [Tooltip("Mexe o modelo da arma por código ao carregar o golpe pesado e ao bloquear. Só no ecrã de quem a usa.")]
    public bool proceduralPoses = true;
    [Tooltip("Objeto que se mexe (não pode ser animado). Vazio = cria um pivot por cima do objeto do Animator, " +
             "para as poses nunca lutarem com as animações.")]
    public Transform poseRoot;
    public Vector3 chargePoseOffset = new Vector3(0.03f, -0.02f, -0.08f);
    public Vector3 chargePoseEuler = new Vector3(-8f, 0f, 6f);
    public Vector3 blockPoseOffset = new Vector3(-0.08f, -0.03f, 0.02f);
    public Vector3 blockPoseEuler = new Vector3(0f, 0f, 55f);
    [Tooltip("Rapidez com que entra e sai das poses.")]
    public float poseSpeed = 14f;

    public override WeaponData BaseData => data;

    private float nextAttackTime;
    private bool isSwinging;
    private int swingCounter;

    // Ataque pesado e bloqueio (no dono)
    private bool charging;
    private float chargeStartedAt;
    public bool IsBlocking { get; private set; }
    private float parryUntil;   // até quando este bloqueio ainda conta como parry
    private PlayerHealth ownerHealth;

    // Poses
    private Transform posePivot;
    private bool posePivotFailed;
    private float chargeBlend, blockBlend;

    // Só no dono: o que este golpe já acertou
    private readonly HashSet<IDamageable> localHitThisSwing = new HashSet<IDamageable>();
    private bool localWallSoundPlayed;
    private bool localSwingStopped;

    // Só no servidor: validação dos hits que os clientes reportam
    private int serverSwingId = -1;
    private bool serverSwingHeavy;
    private readonly HashSet<IDamageable> serverHitThisSwing = new HashSet<IDamageable>();

    protected override void ResetState()
    {
        isSwinging = false;
        charging = false;
        StopBlocking();
        if (animator != null) animator.speed = 1f;
        chargeBlend = blockBlend = 0f;
        ApplyPose();
    }

    private bool HeavyEnabled => data.heavyAttackEnabled && !data.holdToAttack;

    // Alcance, dano e limite de alvos de um golpe normal ou pesado
    private float SwingRange(bool heavy) => data.range * (heavy ? data.heavyRangeMultiplier : 1f);
    private int SwingMaxTargets(bool heavy) => heavy ? data.heavyMaxTargets : data.maxTargetsPerSwing;

    public override string GetAmmoText() => ""; // melee has no ammo

    protected override void Tick()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        // ---- Bloquear (botão direito): enquanto bloqueia não ataca
        bool wantsBlock = data.blockEnabled && mouse.rightButton.isPressed && !IsBusy && !isSwinging;
        if (wantsBlock && !IsBlocking) StartBlocking();
        else if (!wantsBlock && IsBlocking) StopBlocking();
        if (IsBlocking)
        {
            charging = false;
            return;
        }

        if (IsBusy || isSwinging || Time.time < nextAttackTime)
        {
            charging = false;
            return;
        }

        // ---- Sem ataque pesado: como antes (ao carregar, ou a segurar com Hold To Attack)
        if (!HeavyEnabled)
        {
            bool wantsAttack = data.holdToAttack ? mouse.leftButton.isPressed : mouse.leftButton.wasPressedThisFrame;
            if (wantsAttack) StartCoroutine(SwingRoutine(false));
            return;
        }

        // ---- Com ataque pesado: carregar começa a "carregar", largar decide normal ou pesado
        // (isPressed e não wasPressed: quem já está a segurar quando o golpe anterior acaba começa logo a carregar)
        if (!charging && mouse.leftButton.isPressed)
        {
            charging = true;
            chargeStartedAt = Time.time;
        }
        else if (charging && !mouse.leftButton.isPressed)
        {
            charging = false;
            bool heavy = Time.time - chargeStartedAt >= data.heavyHoldTime;
            StartCoroutine(SwingRoutine(heavy));
        }
    }

    // Menu ou chat aberto: baixa a guarda e cancela o golpe que estava a carregar
    protected override void OnInputBlocked()
    {
        charging = false;
        if (IsBlocking) StopBlocking();
    }

    // ---------------------------------------------------------------- Bloquear e parry (dono)
    private void StartBlocking()
    {
        IsBlocking = true;

        // Só há parry se o cooldown já passou: clicar sem parar no botão direito não o mantém sempre ativo
        CombatCooldowns cd = Cooldowns;
        bool canParry = Time.time >= cd.nextParryTime;
        parryUntil = canParry ? Time.time + data.parryWindow : -1f;
        if (canParry) cd.nextParryTime = Time.time + data.parryCooldown;

        if (ownerHealth == null) ownerHealth = GetComponentInParent<PlayerHealth>(true);
        if (ownerHealth != null) ownerHealth.ActiveBlocker = this;
    }

    private void StopBlocking()
    {
        IsBlocking = false;
        if (ownerHealth != null && ownerHealth.ActiveBlocker == this) ownerHealth.ActiveBlocker = null;
    }

    /// <summary>
    /// No dono: um golpe vem de 'attackerPos'. Bloqueia se vier da frente; se o bloqueio começou há menos
    /// de parryWindow segundos (e o parry não estava em cooldown), é um parry (dano 0).
    /// Chamado por PlayerHealth.EvaluateIncomingMelee.
    /// </summary>
    public void EvaluateBlock(Vector3 attackerPos, out float damageMultiplier, out bool parried)
    {
        damageMultiplier = 1f;
        parried = false;
        if (!IsBlocking || data == null || aimOrigin == null) return;

        Vector3 forward = aimOrigin.forward; forward.y = 0f;
        Vector3 toAttacker = attackerPos - aimOrigin.position; toAttacker.y = 0f;
        if (forward.sqrMagnitude < 0.0001f || toAttacker.sqrMagnitude < 0.0001f) return;
        if (Vector3.Angle(forward, toAttacker) > data.blockAngle * 0.5f) return; // veio de lado ou de trás

        if (Time.time <= parryUntil)
        {
            parried = true;
            damageMultiplier = 0f;
            PlaySound(data.parrySound);
        }
        else
        {
            damageMultiplier = 1f - data.blockDamageReduction;
            PlaySound(data.blockSound);
        }
    }

    // ---------------------------------------------------------------- Poses (só no ecrã do dono)
    private void LateUpdate()
    {
        if (!proceduralPoses || (IsSpawned && !IsOwner)) return;

        float dt = Time.deltaTime * poseSpeed;
        float chargeTarget = charging && HeavyEnabled
            ? Mathf.Clamp01((Time.time - chargeStartedAt) / Mathf.Max(0.01f, data.heavyHoldTime)) : 0f;
        chargeBlend = Mathf.Lerp(chargeBlend, chargeTarget, dt);
        blockBlend = Mathf.Lerp(blockBlend, IsBlocking ? 1f : 0f, dt);
        ApplyPose();
    }

    /// <summary>
    /// Pivot que recebe as poses. Por defeito é um objeto novo, posto entre o modelo (Animator) e o pai dele,
    /// na mesma posição: as animações continuam a mexer o modelo e as poses mexem só o pivot.
    /// </summary>
    private Transform GetPosePivot()
    {
        if (poseRoot != null) return poseRoot;
        if (posePivot != null || posePivotFailed) return posePivot;

        Transform model = animator != null ? animator.transform : null;
        if (model == null || model == transform || model.parent == null)
        {
            // O Animator está na raiz da arma: não dá para pôr um pivot por cima sem mexer no objeto de rede
            posePivotFailed = true;
            Debug.LogWarning($"{name}: poses desligadas (o Animator está na raiz da arma). Atribui 'Pose Root' para as ligar.", this);
            return null;
        }

        var pivot = new GameObject("PosePivot").transform;
        pivot.SetParent(model.parent, false);
        pivot.localPosition = model.localPosition;
        pivot.localRotation = model.localRotation;
        pivot.localScale = Vector3.one;
        model.SetParent(pivot, true);
        posePivot = pivot;
        return posePivot;
    }

    private void ApplyPose()
    {
        if (!proceduralPoses || (IsSpawned && !IsOwner)) return;
        if (chargeBlend < 0.0001f && blockBlend < 0.0001f && posePivot == null && poseRoot == null) return; // ainda nada a fazer

        Transform pivot = GetPosePivot();
        if (pivot == null) return;

        // O pivot começou na pose do modelo; as poses são relativas a essa posição inicial
        if (!pivotBaseCaptured)
        {
            pivotBasePos = pivot.localPosition;
            pivotBaseRot = pivot.localRotation;
            pivotBaseCaptured = true;
        }

        pivot.localPosition = pivotBasePos + chargePoseOffset * chargeBlend + blockPoseOffset * blockBlend;
        pivot.localRotation = pivotBaseRot * Quaternion.Euler(chargePoseEuler * chargeBlend + blockPoseEuler * blockBlend);
    }

    private Vector3 pivotBasePos;
    private Quaternion pivotBaseRot;
    private bool pivotBaseCaptured;

    // ---------------------------------------------------------------- Golpe (corre no dono)
    private IEnumerator SwingRoutine(bool heavy)
    {
        isSwinging = true;
        int swingId = ++swingCounter;

        // O golpe pesado é mais lento: atraso, duração e animação esticados
        float slow = heavy ? Mathf.Max(1f, data.heavySwingSlowdown) : 1f;
        if (animator != null) animator.speed = 1f / slow;

        localHitThisSwing.Clear();
        localWallSoundPlayed = false;
        localSwingStopped = false;

        SetTrigger(fireTrigger);
        PlaySound(data.attackSound);
        RaiseFired();

        if (data.hitDelay > 0f)
            yield return new WaitForSeconds(data.hitDelay * slow);

        float interval = Mathf.Max(0.01f, data.rayInterval);
        float elapsed = 0f;

        while (true)
        {
            float duration = data.swingDuration * slow;
            float t = duration > 0f ? Mathf.Clamp01(elapsed / duration) : 1f;
            float yaw = Mathf.Lerp(data.arcStartYaw, data.arcEndYaw, t);
            float pitch = Mathf.Lerp(data.arcStartPitch, data.arcEndPitch, t); // positive = down

            // Uses the camera's current rotation, so the arc follows where you're looking
            Vector3 dir = aimOrigin.rotation * Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward;
            Vector3 origin = aimOrigin.position;
            Debug.DrawRay(origin, dir * SwingRange(heavy), heavy ? Color.magenta : Color.cyan, 0.5f);

            LocalSwingRay(origin, dir, swingId, heavy);

            if (localSwingStopped || elapsed >= duration) break;

            yield return new WaitForSeconds(interval);
            elapsed += interval;
        }

        nextAttackTime = Time.time + data.cooldown * (heavy ? data.heavyCooldownMultiplier : 1f);
        if (animator != null) animator.speed = 1f;
        isSwinging = false;
    }

    /// <summary>Um raio do golpe, contra o mundo tal como ESTE jogador o vê.</summary>
    private void LocalSwingRay(Vector3 origin, Vector3 dir, int swingId, bool heavy)
    {
        int maxTargets = SwingMaxTargets(heavy);
        if (maxTargets > 0 && localHitThisSwing.Count >= maxTargets) return;
        float range = SwingRange(heavy);

        // The thick ray skips anything it starts inside of (e.g. standing right against a wall),
        // which let swings reach zombies behind it. A thin ray finds the wall reliably.
        bool thinFound = TryGetHit(origin, dir, range, 0f, out RaycastHit thin);
        bool wallInTheWay = thinFound && FindDamageable(thin.collider) == null;

        bool found = TryGetHit(origin, dir, range, data.rayRadius, out RaycastHit hit);

        if (wallInTheWay && (!found || (FindDamageable(hit.collider) != null && hit.distance > thin.distance)))
        {
            hit = thin;   // the wall is closer than the target, so the target is behind it
            found = true;
        }

        if (!found) return;

        IDamageable target = FindDamageable(hit.collider);
        if (target == null)
        {
            if (!localWallSoundPlayed)
            {
                localWallSoundPlayed = true;
                PlayHitSound(false, hit.point);
            }
            RaiseHit(hit, false);
            if (data.stopSwingOnHit) StopSwing();
            return;
        }

        if (!localHitThisSwing.Add(target)) return; // already hit by an earlier ray of this swing

        // Feedback imediato, sem esperar pelo host
        PlayHitSound(true, hit.point);
        RaiseHit(hit, true);

        ReportHit(target, hit, dir, swingId, heavy);

        // O golpe pesado varre vários alvos: só uma parede o para (acima)
        if (data.stopSwingOnHit && !heavy) StopSwing();
    }

    /// <summary>Envia o hit ao servidor (ou aplica-o já, se este PC for o servidor).</summary>
    private void ReportHit(IDamageable target, RaycastHit hit, Vector3 dir, int swingId, bool heavy)
    {
        // Sem rede (cena de teste) ou host a atacar: aplica diretamente, com a mesma validação
        if (RunsOnServer)
        {
            ServerApplyHit(target, hit.collider, hit.point, dir, swingId, heavy);
            return;
        }

        // Alvos sem NetworkObject só existem de verdade no servidor (ex.: WellExplosionTarget, que ignora melee)
        NetworkObject netObj = FindNetworkObject(target);
        if (netObj == null) return;

        MeleeHitServerRpc(netObj, hit.collider != null ? hit.collider.name : "", hit.point, dir, swingId, heavy);
    }

    // ---------------------------------------------------------------- Validação no servidor
    [Rpc(SendTo.Server)]
    private void MeleeHitServerRpc(NetworkObjectReference targetRef, string colliderName, Vector3 point,
                                   Vector3 dir, int swingId, bool heavy, RpcParams rpcParams = default)
    {
        // Só o dono desta arma pode reportar golpes com ela
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;

        // O alvo pode já ter desaparecido (ex.: outro jogador matou-o entretanto)
        if (!targetRef.TryGet(out NetworkObject netObj)) return;

        IDamageable target = ResolveReportedTarget(netObj, colliderName, out Collider col);
        if (target == null) return;

        ServerApplyHit(target, col, point, dir.normalized, swingId, heavy);
    }

    private void ServerApplyHit(IDamageable target, Collider col, Vector3 point, Vector3 dir, int swingId, bool heavy)
    {
        if (data == null) return;

        // Novo golpe: não pode chegar mais depressa do que a arma permite (com margem para jitter da rede)
        if (swingId != serverSwingId)
        {
            if (swingId < serverSwingId) return; // golpe antigo, já ultrapassado
            if (!ServerAllowAction(data.hitDelay + data.swingDuration + data.cooldown)) return;

            serverSwingId = swingId;
            serverSwingHeavy = heavy;
            serverHitThisSwing.Clear();
        }

        heavy = serverSwingHeavy; // o tipo de golpe é o do primeiro hit desse golpe
        int maxTargets = SwingMaxTargets(heavy);
        if (maxTargets > 0 && serverHitThisSwing.Count >= maxTargets) return;

        // Distância plausível, na visão (atrasada) do host
        var targetComponent = target as Component;
        Vector3 targetPos = col != null ? col.bounds.center
                          : targetComponent != null ? targetComponent.transform.position
                          : point;
        if (Vector3.Distance(AttackerPosition, targetPos) > SwingRange(heavy) + serverRangeSlack) return;

        if (!serverHitThisSwing.Add(target)) return; // um dano por alvo por golpe

        float damage = data.damage * (OwnerPerks != null ? OwnerPerks.MeleeDamageMultiplier : 1f);
        if (heavy) damage *= data.heavyDamageMultiplier;
        DealDamage(target, point, col, dir, damage, DamageType.Melee);

        // O golpe pesado faz o zombie cambalear
        if (heavy && data.heavyStagger > 0f && targetComponent != null)
        {
            ZombieAI ai = targetComponent.GetComponentInParent<ZombieAI>();
            if (ai != null)
            {
                Vector3 push = dir; push.y = 0f;
                ai.ServerStun(data.heavyStagger, push.normalized * 0.4f);
            }
        }
    }

    // ---------------------------------------------------------------- Stop swing on hit
    private void StopSwing()
    {
        localSwingStopped = true;                       // o ciclo do golpe vê isto e acaba
        if (audioSource != null) audioSource.Stop();    // cuts the swing sound; hit sounds use their own source
        if (IsSpawned) StopSwingSoundRpc();
    }

    // Nos outros jogadores: corta também o som do golpe
    [Rpc(SendTo.NotOwner)]
    private void StopSwingSoundRpc()
    {
        if (audioSource != null) audioSource.Stop();
    }

    // ---------------------------------------------------------------- Hit sounds
    private void PlayHitSound(bool enemy, Vector3 point)
    {
        PlayHitSoundLocal(enemy, point);       // quem ataca ouve logo
        if (IsSpawned) HitSoundRpc(enemy, point);
    }

    [Rpc(SendTo.NotOwner)]
    private void HitSoundRpc(bool enemy, Vector3 point)
    {
        PlayHitSoundLocal(enemy, point);
    }

    private void PlayHitSoundLocal(bool enemy, Vector3 point)
    {
        AudioClip clip = enemy ? data.hitEnemySound : data.hitWallSound;
        if (clip != null) AudioSource.PlayClipAtPoint(clip, point);
    }
}
