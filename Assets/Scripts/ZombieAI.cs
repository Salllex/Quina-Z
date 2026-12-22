using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

public class ZombieAI : NetworkBehaviour
{
    [System.NonSerialized] public float lostSince = -1f;
    
    [Header("Stats")]
    public float attackDamage = 30f;
    public float attackRange = 2f;
    public float attackCooldown = 1.5f;

    [Header("Rede (golpes decididos por quem é atacado)")]
    [Tooltip("O golpe acerta se, no ecrã do jogador atacado, a distância ao zombie for até attackRange x isto.")]
    public float hitRangeMultiplier = 1.3f;
    [Tooltip("Metros de folga na verificação final do host. O host vê os clientes com atraso, por isso é tolerante.")]
    public float serverHitSlack = 4f;
    [Tooltip("Segundos que o host espera pela resposta do jogador atacado. Depois disso o golpe conta como falhado.")]
    public float hitConfirmTimeout = 1.5f;

    [Header("Parry")]
    [Tooltip("Segundos que o zombie fica atordoado quando um jogador lhe faz parry.")]
    public float parryStunTime = 1.2f;
    [Tooltip("Metros que o parry empurra o zombie para trás.")]
    public float parryPushDistance = 0.8f;

    protected NavMeshAgent agent;
    private PlayerHealth target;
    private float nextRetarget;
    private float nextAttackTime;

    // Ataque com animação (só se o prefab tiver um ZombieAnimation com animações de ataque)
    private ZombieAnimation zombieAnim;
    private bool attacking;
    private bool attackHitDone;
    private float attackHitTime;
    private float attackEndTime;
    private bool moveAnimPlaying = true;

    // Golpes à espera da confirmação do jogador atacado (só no servidor)
    private struct PendingHit
    {
        public int id;
        public PlayerHealth target;
        public float damage;
        public float range;
        public float expiresAt;
        public int tag;
    }
    private readonly List<PendingHit> pendingHits = new List<PendingHit>();
    private int attackCounter;

    // Atordoado (parry, empurrão, golpe pesado): não se mexe nem ataca (só no servidor)
    private float stunnedUntil;
    public bool IsStunned => Time.time < stunnedUntil;

    public override void OnNetworkSpawn()
    {
        agent = GetComponent<NavMeshAgent>();
        zombieAnim = GetComponent<ZombieAnimation>();

        if (!IsServer)
        {
            // nos clientes quem move o zombie é o NetworkTransform
            agent.enabled = false;
            enabled = false;
        }
    }

    protected virtual void Update()
    {
        if (agent == null || !agent.enabled) return;

        if (IsStunned)
        {
            if (agent.isOnNavMesh) agent.isStopped = true;
            return;
        }

        // A meio de um ataque: fica parado até a animação acabar (o golpe acontece a meio dela)
        if (attacking)
        {
            UpdateAttack();
            return;
        }

        // escolhe o jogador vivo mais próximo, 2 vezes por segundo,
        // ou logo que o alvo atual caia
        if (Time.time >= nextRetarget || (target != null && target.IsDowned))
        {
            target = FindClosestPlayer();
            nextRetarget = Time.time + 0.5f;
        }

        if (target == null)
        {
            // ninguém de pé para perseguir: fica parado
            if (agent.isOnNavMesh) agent.isStopped = true;
            return;
        }

        float distance = Vector3.Distance(transform.position, target.transform.position);

        if (distance <= attackRange)
        {
            agent.isStopped = true;
            if (Time.time >= nextAttackTime) Attack();
            else ResumeMoveAnim(); // à espera do próximo ataque
        }
        else
        {
            ResumeMoveAnim();
            agent.isStopped = false;
            agent.SetDestination(target.transform.position);
        }
    }

    private void Attack()
    {
        nextAttackTime = Time.time + attackCooldown;

        // Sem animações de ataque (ex.: crawler): dano imediato, como antes
        if (zombieAnim == null || !zombieAnim.HasAttackAnimations)
        {
            ResolveHit(target, attackDamage, attackRange * hitRangeMultiplier);
            return;
        }

        int index = zombieAnim.PickAttack();
        float length = zombieAnim.GetAttackLength(index);

        zombieAnim.PlayAttack(index); // o servidor manda tocar em todas as máquinas
        moveAnimPlaying = false;

        attacking = true;
        attackHitDone = false;
        attackHitTime = Time.time + zombieAnim.GetAttackHitDelay(index);
        attackEndTime = Time.time + length;

        // O cooldown nunca é menor do que a própria animação
        nextAttackTime = Mathf.Max(nextAttackTime, attackEndTime);
    }

    private void UpdateAttack()
    {
        if (agent.isOnNavMesh) agent.isStopped = true;
        FaceTarget();

        if (!attackHitDone && Time.time >= attackHitTime)
        {
            attackHitDone = true;

            // Só acerta se o jogador ainda estiver ao alcance (pode ter fugido ou caído durante o golpe).
            // Quem decide a distância é o próprio jogador atacado (ver ResolveHit).
            if (target != null && !target.IsDowned)
                ResolveHit(target, attackDamage, attackRange * hitRangeMultiplier);
        }

        if (Time.time >= attackEndTime) attacking = false;
    }

    // ---------------------------------------------------------------- Golpes com rede
    /// <summary>
    /// Só no servidor. Decide se o golpe deste zombie acerta em 'victim', dentro de 'range' metros (distância no chão).
    ///
    /// Os clientes têm autoridade sobre a própria posição, por isso o host vê-os sempre com atraso:
    /// quem estava a fugir ainda parece estar perto, e o golpe acertava "de longe". Por isso:
    ///   - jogador do host (ou sem rede): o servidor vê a posição real e decide já;
    ///   - jogador de um cliente: o servidor pergunta-lhe (PlayerHealth.SendZombieAttack). O cliente verifica a
    ///     distância com a sua posição real e o zombie como o vê, e se estiver ao alcance confirma
    ///     (ServerConfirmHit). O host só aplica o dano depois de uma verificação larga.
    /// </summary>
    /// <param name="tag">Identifica o tipo de golpe (0 = normal) para as subclasses (ex.: a charge do camelo).</param>
    protected void ResolveHit(PlayerHealth victim, float damage, float range, int tag = 0)
    {
        if (victim == null || victim.IsDowned) return;

        if (!IsSpawned || !victim.IsSpawned || victim.IsOwnedByServer)
        {
            if (FlatDistanceTo(victim) > range) return;

            // O jogador do host está neste PC: o bloqueio dele avalia-se aqui mesmo
            float blockMultiplier = 1f;
            bool parried = false;
            if (CanBeBlocked(tag)) victim.EvaluateIncomingMelee(transform.position, out blockMultiplier, out parried);

            ApplyConfirmedHit(victim, damage, tag, blockMultiplier, parried);
            return;
        }

        DropExpiredHits();

        int id = ++attackCounter;
        pendingHits.Add(new PendingHit
        {
            id = id,
            target = victim,
            damage = damage,
            range = range,
            expiresAt = Time.time + hitConfirmTimeout,
            tag = tag
        });

        victim.SendZombieAttack(NetworkObject, id, range);
    }

    /// <summary>
    /// Só no servidor. O jogador atacado confirmou que, no ecrã dele, o golpe 'attackId' acertou.
    /// 'blockMultiplier' (0 a 1) e 'parried' vêm do bloqueio dele (WeaponMelee.EvaluateBlock).
    /// </summary>
    public void ServerConfirmHit(PlayerHealth player, int attackId, float blockMultiplier = 1f, bool parried = false)
    {
        if (!IsServer) return;

        for (int i = 0; i < pendingHits.Count; i++)
        {
            PendingHit hit = pendingHits[i];
            if (hit.id != attackId || hit.target != player) continue;

            pendingHits.RemoveAt(i);

            if (Time.time > hit.expiresAt) return;   // resposta demasiado tardia
            if (player.IsDowned) return;
            if (FlatDistanceTo(player) > hit.range + serverHitSlack) return; // muito longe até para o host

            ApplyConfirmedHit(player, hit.damage, hit.tag, blockMultiplier, parried);
            return;
        }
    }

    private void ApplyConfirmedHit(PlayerHealth player, float damage, int tag, float blockMultiplier, bool parried)
    {
        if (!AcceptConfirmedHit(player, tag)) return;

        if (CanBeBlocked(tag))
        {
            if (parried)
            {
                OnParried(player);
                return;
            }
            damage *= Mathf.Clamp01(blockMultiplier);
        }

        if (damage > 0f) player.TakeDamage(new DamageInfo { damage = damage });
    }

    /// <summary>Golpes que um bloqueio ou parry podem travar. As subclasses podem excluir alguns (ex.: a charge do camelo).</summary>
    protected virtual bool CanBeBlocked(int tag) => true;

    /// <summary>Só no servidor: um jogador fez parry a este zombie. Por defeito fica atordoado e é empurrado.</summary>
    protected virtual void OnParried(PlayerHealth by)
    {
        Vector3 away = transform.position - by.transform.position;
        away.y = 0f;
        ServerStun(parryStunTime, away.sqrMagnitude > 0.0001f ? away.normalized * parryPushDistance : Vector3.zero);
    }

    /// <summary>
    /// Só no servidor. Atordoa o zombie durante 'seconds' (não se mexe nem ataca; um ataque a meio é cancelado)
    /// e empurra-o 'push' metros pela NavMesh. Usado pelo parry, pelo empurrão e pelos golpes pesados.
    /// </summary>
    public virtual void ServerStun(float seconds, Vector3 push)
    {
        if (IsSpawned && !IsServer) return;
        if (TryGetComponent(out ZombieHealth health) && health.IsDead) return; // o próprio golpe pode tê-lo matado

        stunnedUntil = Mathf.Max(stunnedUntil, Time.time + seconds);
        attacking = false;
        attackHitDone = true;
        nextAttackTime = Mathf.Max(nextAttackTime, stunnedUntil + 0.3f);

        if (agent != null && agent.enabled && agent.isOnNavMesh)
        {
            agent.isStopped = true;
            if (push.sqrMagnitude > 0.0001f) agent.Move(push);
        }

        // Interrompe a animação de ataque
        moveAnimPlaying = false;
        ResumeMoveAnim();
    }

    /// <summary>
    /// Última palavra antes de aplicar um golpe confirmado. As subclasses podem recusá-lo
    /// (ex.: o camelo só acerta uma vez por charge em cada jogador).
    /// </summary>
    protected virtual bool AcceptConfirmedHit(PlayerHealth player, int tag) => true;

    private void DropExpiredHits()
    {
        float now = Time.time;
        pendingHits.RemoveAll(h => h.target == null || now > h.expiresAt);
    }

    private float FlatDistanceTo(PlayerHealth player)
    {
        Vector3 d = player.transform.position - transform.position;
        d.y = 0f;
        return d.magnitude;
    }

    /// <summary>Volta à animação de movimento (Run/Walk/Crawl) depois de um ataque.</summary>
    private void ResumeMoveAnim()
    {
        if (zombieAnim == null || moveAnimPlaying) return;
        moveAnimPlaying = true;
        zombieAnim.PlayMove();
    }

    private void FaceTarget()
    {
        if (target == null) return;
        Vector3 d = target.transform.position - transform.position;
        d.y = 0f;
        if (d.sqrMagnitude < 0.0001f) return;

        Quaternion look = Quaternion.LookRotation(d.normalized, Vector3.up);
        transform.rotation = Quaternion.RotateTowards(transform.rotation, look, 360f * Time.deltaTime);
    }

    /// <summary>Jogador mais próximo que não esteja caído.</summary>
    protected PlayerHealth FindClosestPlayer()
    {
        PlayerHealth best = null;
        float bestDist = float.MaxValue;

        foreach (PlayerHealth player in PlayerHealth.All)
        {
            if (player == null || player.IsDowned) continue;

            float d = (player.transform.position - transform.position).sqrMagnitude;
            if (d < bestDist)
            {
                bestDist = d;
                best = player;
            }
        }
        return best;
    }
}
