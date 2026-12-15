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
/// </summary>
public class WeaponMelee : Weapon
{
    [Header("Melee")]
    public MeleeData data;

    [Header("Rede (validação no host)")]
    [Tooltip("Metros de folga na verificação de distância do host. O host vê o atacante e o alvo com atraso, " +
             "por isso aceita hits um pouco para lá do alcance da arma.")]
    public float serverRangeSlack = 3f;

    public override WeaponData BaseData => data;

    private float nextAttackTime;
    private bool isSwinging;
    private int swingCounter;

    // Só no dono: o que este golpe já acertou
    private readonly HashSet<IDamageable> localHitThisSwing = new HashSet<IDamageable>();
    private bool localWallSoundPlayed;
    private bool localSwingStopped;

    // Só no servidor: validação dos hits que os clientes reportam
    private int serverSwingId = -1;
    private float serverSwingStartTime = -999f;
    private readonly HashSet<IDamageable> serverHitThisSwing = new HashSet<IDamageable>();

    // Cache para encontrar um collider pelo nome dentro do alvo (colliders não viajam pela rede)
    private static readonly List<Collider> colliderBuffer = new List<Collider>();

    protected override void ResetState()
    {
        isSwinging = false;
    }

    public override string GetAmmoText() => ""; // melee has no ammo

    protected override void Tick()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        bool wantsAttack = data.holdToAttack
            ? mouse.leftButton.isPressed
            : mouse.leftButton.wasPressedThisFrame;

        if (IsBusy || !wantsAttack) return;
        if (isSwinging || Time.time < nextAttackTime) return;

        StartCoroutine(SwingRoutine());
    }

    // ---------------------------------------------------------------- Golpe (corre no dono)
    private IEnumerator SwingRoutine()
    {
        isSwinging = true;
        int swingId = ++swingCounter;

        localHitThisSwing.Clear();
        localWallSoundPlayed = false;
        localSwingStopped = false;

        SetTrigger(fireTrigger);
        PlaySound(data.attackSound);
        RaiseFired();

        if (data.hitDelay > 0f)
            yield return new WaitForSeconds(data.hitDelay);

        float interval = Mathf.Max(0.01f, data.rayInterval);
        float elapsed = 0f;

        while (true)
        {
            float t = data.swingDuration > 0f ? Mathf.Clamp01(elapsed / data.swingDuration) : 1f;
            float yaw = Mathf.Lerp(data.arcStartYaw, data.arcEndYaw, t);
            float pitch = Mathf.Lerp(data.arcStartPitch, data.arcEndPitch, t); // positive = down

            // Uses the camera's current rotation, so the arc follows where you're looking
            Vector3 dir = aimOrigin.rotation * Quaternion.Euler(pitch, yaw, 0f) * Vector3.forward;
            Vector3 origin = aimOrigin.position;
            Debug.DrawRay(origin, dir * data.range, Color.cyan, 0.5f);

            LocalSwingRay(origin, dir, swingId);

            if (localSwingStopped || elapsed >= data.swingDuration) break;

            yield return new WaitForSeconds(interval);
            elapsed += interval;
        }

        nextAttackTime = Time.time + data.cooldown;
        isSwinging = false;
    }

    /// <summary>Um raio do golpe, contra o mundo tal como ESTE jogador o vê.</summary>
    private void LocalSwingRay(Vector3 origin, Vector3 dir, int swingId)
    {
        if (data.maxTargetsPerSwing > 0 && localHitThisSwing.Count >= data.maxTargetsPerSwing) return;

        // The thick ray skips anything it starts inside of (e.g. standing right against a wall),
        // which let swings reach zombies behind it. A thin ray finds the wall reliably.
        bool thinFound = TryGetHit(origin, dir, data.range, 0f, out RaycastHit thin);
        bool wallInTheWay = thinFound && FindDamageable(thin.collider) == null;

        bool found = TryGetHit(origin, dir, data.range, data.rayRadius, out RaycastHit hit);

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

        ReportHit(target, hit, dir, swingId);

        if (data.stopSwingOnHit) StopSwing();
    }

    /// <summary>Envia o hit ao servidor (ou aplica-o já, se este PC for o servidor).</summary>
    private void ReportHit(IDamageable target, RaycastHit hit, Vector3 dir, int swingId)
    {
        // Sem rede (cena de teste) ou host a atacar: aplica diretamente, com a mesma validação
        if (RunsOnServer)
        {
            ServerApplyHit(target, hit.collider, hit.point, dir, swingId);
            return;
        }

        var component = target as Component;
        NetworkObject netObj = component != null ? component.GetComponentInParent<NetworkObject>() : null;

        // Alvos sem NetworkObject só existem de verdade no servidor (ex.: WellExplosionTarget, que ignora melee)
        if (netObj == null || !netObj.IsSpawned) return;

        MeleeHitServerRpc(netObj, hit.collider != null ? hit.collider.name : "", hit.point, dir, swingId);
    }

    // ---------------------------------------------------------------- Validação no servidor
    [Rpc(SendTo.Server)]
    private void MeleeHitServerRpc(NetworkObjectReference targetRef, string colliderName, Vector3 point,
                                   Vector3 dir, int swingId, RpcParams rpcParams = default)
    {
        // Só o dono desta arma pode reportar golpes com ela
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;

        // O alvo pode já ter desaparecido (ex.: outro jogador matou-o entretanto)
        if (!targetRef.TryGet(out NetworkObject netObj)) return;

        Collider col = FindColliderByName(netObj, colliderName);
        IDamageable target = col != null ? FindDamageable(col) : netObj.GetComponentInChildren<IDamageable>();
        if (target == null) return;

        ServerApplyHit(target, col, point, dir.normalized, swingId);
    }

    private void ServerApplyHit(IDamageable target, Collider col, Vector3 point, Vector3 dir, int swingId)
    {
        if (data == null) return;

        // Novo golpe: não pode chegar mais depressa do que a arma permite (com margem para jitter da rede)
        if (swingId != serverSwingId)
        {
            if (swingId < serverSwingId) return; // golpe antigo, já ultrapassado

            float minGap = (data.hitDelay + data.swingDuration + data.cooldown) * 0.5f;
            if (Time.time - serverSwingStartTime < minGap) return;

            serverSwingId = swingId;
            serverSwingStartTime = Time.time;
            serverHitThisSwing.Clear();
        }

        if (data.maxTargetsPerSwing > 0 && serverHitThisSwing.Count >= data.maxTargetsPerSwing) return;

        // Distância plausível, na visão (atrasada) do host
        var targetComponent = target as Component;
        Vector3 targetPos = col != null ? col.bounds.center
                          : targetComponent != null ? targetComponent.transform.position
                          : point;
        Vector3 attackerPos = ignoreRoot != null ? ignoreRoot.position : transform.position;
        if (Vector3.Distance(attackerPos, targetPos) > data.range + serverRangeSlack) return;

        if (!serverHitThisSwing.Add(target)) return; // um dano por alvo por golpe

        float damage = data.damage * (OwnerPerks != null ? OwnerPerks.MeleeDamageMultiplier : 1f);
        DealDamage(target, point, col, dir, damage, DamageType.Melee);
    }

    private static Collider FindColliderByName(NetworkObject netObj, string colliderName)
    {
        if (string.IsNullOrEmpty(colliderName)) return null;

        netObj.GetComponentsInChildren(false, colliderBuffer);
        foreach (Collider c in colliderBuffer)
            if (c.name == colliderName) return c;
        return null;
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
