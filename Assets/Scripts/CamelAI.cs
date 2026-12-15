using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// IA do camelo. Herda do ZombieAI (por isso o ZombieSpawner continua a tratar dele como um zombie).
/// No prefab, TIRA o componente ZombieAI e poe este no lugar.
///
/// Fase 1 (vida > 50%): anda com "Walk"; de 10 em 10 s, se tiver linha reta na NavMesh ate um jogador,
///                      faz charge com "Run" ate bater no limite da NavMesh e fica atordoado por uns instantes.
/// Fase 2 (vida <= 50%): anda mais depressa com "Trot", ataca mais depressa e ja nao faz charge.
/// Ataque corpo a corpo: para e faz "Head_But".
///
/// Usa os campos herdados do ZombieAI: Attack Damage, Attack Range e Attack Cooldown (= cabecada).
/// Multiplayer: so o servidor decide; o estado da animacao e sincronizado com um NetworkVariable.
/// </summary>
public class CamelAI : ZombieAI
{
    public enum AnimState { Walk = 0, Charge = 1, HeadBut = 2, Trot = 3, HeadButFast = 4, Stunned = 5, Windup = 6 }
    private enum Mode { Chase, Windup, Charging, Attacking, Stunned }

    [Header("Nomes dos estados no Animator (iguais aos do CamelController, maiusculas incluidas)")]
    public string walkState = "Walk";
    public string runState = "Run";
    public string trotState = "Trot";
    public string headButState = "Head_But";

    [Header("Movimento normal (fase 1)")]
    public float walkSpeed = 2.5f;

    [Header("Aviso antes da charge (so na fase 1)")]
    [Tooltip("Segundos que o camelo pára e olha para o jogador antes de arrancar.")]
    public float chargeWindup = 0.9f;
    [Tooltip("Estado do Animator tocado durante o aviso.")]
    public string windupStateName = "Walk";
    [Tooltip("Velocidade dessa animacao. Walk acelerado, parado no sitio, parece o camelo a raspar o chao. 0 = congelado.")]
    public float windupAnimSpeed = 1.8f;

    [Header("Charge (so na fase 1)")]
    [Tooltip("Segundos minimos entre o inicio de duas charges.")]
    public float chargeCooldown = 10f;
    public float chargeSpeed = 12f;
    public float chargeAcceleration = 60f;
    [Tooltip("So faz charge se o jogador estiver a pelo menos esta distancia.")]
    public float chargeMinDistance = 8f;
    [Tooltip("So faz charge se o jogador estiver a no maximo esta distancia.")]
    public float chargeMaxDistance = 35f;
    [Tooltip("Ate onde corre se nao encontrar nenhuma parede pelo caminho.")]
    public float chargeRunDistance = 60f;
    [Tooltip("Limite de seguranca de duracao da charge (segundos).")]
    public float chargeMaxTime = 6f;
    public float chargeDamage = 40f;
    [Tooltip("Distancia ao jogador a que a charge o atinge (uma vez por charge e por jogador).")]
    public float chargeHitRadius = 2.2f;

    [Header("Atordoamento depois da charge")]
    [Tooltip("Segundos parado depois de bater na parede. 0 = sem atordoamento.")]
    public float stunDuration = 1.5f;
    [Tooltip("Multiplicador do dano recebido enquanto esta atordoado (2 = o dobro).")]
    public float stunDamageMultiplier = 2f;
    [Tooltip("Estado do Animator tocado durante o atordoamento. Se nao tiveres uma animacao propria, deixa Walk com velocidade 0 (pose parada).")]
    public string stunStateName = "Walk";
    [Tooltip("Velocidade dessa animacao. 0 = congelada no primeiro frame.")]
    public float stunAnimSpeed = 0f;

    [Header("Cabecada (Head_But)")]
    [Tooltip("Em que ponto da animacao o dano acontece (0 = inicio, 1 = fim).")]
    [Range(0.1f, 0.9f)] public float headButHitPoint = 0.5f;

    [Header("Pisos diferentes")]
    [Tooltip("Diferenca maxima de altura (metros) entre o camelo e o jogador para o camelo o conseguir atacar ou atingir com a charge. Poe um pouco menos que a altura de um andar (ex.: andar de 3 m -> 2). Se o pivot do jogador estiver a meio do corpo, conta com ~1 m a mais.")]
    [Min(0.1f)] public float maxVerticalReach = 2f;

    [Header("Fase 2 (vida <= esta fracao)")]
    [Range(0.1f, 1f)] public float enrageHealthFraction = 0.5f;
    public float trotSpeed = 5f;
    [Tooltip("Multiplica o Attack Cooldown. Menor = ataca mais depressa.")]
    public float rageAttackCooldownMultiplier = 0.6f;
    [Tooltip("Velocidade da animacao Head_But na fase 2.")]
    public float rageAttackAnimSpeed = 1.4f;

    [Header("Som")]
    [Tooltip("Tocado em todas as máquinas quando o camelo arranca para a charge (depois do aviso).")]
    public AudioClip chargeSound;
    [Range(0f, 1f)] public float chargeSoundVolume = 1f;
    [Tooltip("Além desta distância (metros) o som já não se ouve.")]
    [Min(1f)] public float chargeSoundMaxDistance = 40f;

    [Header("Debug")]
    [Tooltip("Escreve na Console cada mudanca de estado (para ver se a Head_But e pedida).")]
    public bool debugLogs = false;

    private readonly NetworkVariable<int> animState = new NetworkVariable<int>((int)AnimState.Walk);

    private Animator animator;
    private ZombieHealth health;
    private AudioSource chargeSource;

    private Mode mode = Mode.Chase;
    private bool enraged;

    private PlayerHealth chaseTarget;
    private float camelNextRetarget;
    private float nextRepath;
    private float camelNextAttackTime;
    private float nextChargeTime;

    private float chargeStart;
    private float chargeEnd;
    private readonly HashSet<PlayerHealth> chargeHits = new HashSet<PlayerHealth>();
    // Charge com rede: quando o servidor perguntou pela última vez a cada jogador se a charge o apanhou
    private readonly Dictionary<PlayerHealth, float> chargeAskedAt = new Dictionary<PlayerHealth, float>();
    private const int ChargeHitTag = 1;
    private const float ChargeAskInterval = 0.2f;
    private float stunEnd;
    private float windupEnd;
    private float defaultAcceleration;
    private bool defaultAutoBraking;

    private float headButLength = 1.2f;
    private float attackStart;
    private float attackDuration;
    private bool attackDamageDone;

    private void Awake()
    {
        animator = GetComponentInChildren<Animator>(true);
        health = GetComponent<ZombieHealth>();

        chargeSource = gameObject.AddComponent<AudioSource>();
        chargeSource.playOnAwake = false;
        chargeSource.loop = false;
        chargeSource.spatialBlend = 1f; // som 3D, sai do camelo
        chargeSource.rolloffMode = AudioRolloffMode.Linear;
        chargeSource.minDistance = 2f;
        chargeSource.maxDistance = chargeSoundMaxDistance;

        // Avisos uteis na Console
        if (GetComponents<ZombieAI>().Length > 1)
            Debug.LogError($"{name}: ha mais do que um ZombieAI/CamelAI neste objeto. Remove o ZombieAI antigo (o CamelAI ja e um ZombieAI), senao os dois controlam o agente e o ZombieAI da dano sem animacao.", this);

        if (animator != null && animator.runtimeAnimatorController != null)
        {
            string clipNames = string.Join(", ", System.Array.ConvertAll(animator.runtimeAnimatorController.animationClips, c => c.name));
            foreach (string stateName in new[] { walkState, runState, trotState, headButState, stunStateName, windupStateName })
                if (!animator.HasState(0, Animator.StringToHash(stateName)))
                    Debug.LogError($"{name}: o Animator nao tem nenhum estado chamado '{stateName}'. Abre o CamelController, clica no estado e copia o nome exato (cuidado com maiusculas e espacos) para o campo correspondente do CamelAI. Clips no controller: {clipNames}", this);
        }

        // Duracao real da animacao Head_But
        if (animator != null && animator.runtimeAnimatorController != null)
        {
            foreach (AnimationClip clip in animator.runtimeAnimatorController.animationClips)
            {
                if (clip.name == headButState || clip.name == "Head_But") { headButLength = clip.length; break; }
            }
        }
    }

    public override void OnNetworkSpawn()
    {
        base.OnNetworkSpawn(); // o ZombieAI desliga o agente e este script nos clientes

        animState.OnValueChanged += OnAnimStateChanged;
        PlayAnim((AnimState)animState.Value, false); // para quem entra a meio (sem repetir o som de uma charge que já vai a meio)

        if (IsServer && agent != null)
        {
            defaultAcceleration = agent.acceleration;
            defaultAutoBraking = agent.autoBraking;
            agent.speed = walkSpeed;
        }
    }

    public override void OnNetworkDespawn()
    {
        animState.OnValueChanged -= OnAnimStateChanged;
        base.OnNetworkDespawn();
    }

    // ------------------------------------------------------------------ servidor

    protected override void Update()
    {
        if (agent == null || !agent.enabled || !agent.isOnNavMesh) return;

        if (!enraged && health != null && health.CurrentHealth <= health.maxHealth * enrageHealthFraction)
            EnterRage();

        switch (mode)
        {
            case Mode.Chase:     UpdateChase();  break;
            case Mode.Windup:    UpdateWindup(); break;
            case Mode.Charging:  UpdateCharge(); break;
            case Mode.Attacking: UpdateAttack(); break;
            case Mode.Stunned:   UpdateStun();   break;
        }
    }

    private void EnterRage()
    {
        enraged = true;

        // Ja nao faz charge: cancela um aviso em curso (uma charge ja a correr acaba primeiro)
        if (mode == Mode.Windup)
        {
            mode = Mode.Chase;
            agent.isStopped = false;
            nextRepath = 0f;
        }

        if (mode == Mode.Chase) SetChaseState();
    }

    private void SetChaseState()
    {
        agent.speed = enraged ? trotSpeed : walkSpeed;
        SetState(enraged ? AnimState.Trot : AnimState.Walk);
    }

    // ---- Perseguir

    private void UpdateChase()
    {
        if (Time.time >= camelNextRetarget || (chaseTarget != null && chaseTarget.IsDowned))
        {
            chaseTarget = FindClosestPlayer();
            camelNextRetarget = Time.time + 0.5f;
        }

        if (chaseTarget == null)
        {
            agent.isStopped = true;
            return;
        }

        Vector3 toTarget = chaseTarget.transform.position - transform.position;
        toTarget.y = 0f;
        float dist = toTarget.magnitude;

        // Perto: para e da cabecadas
        if (dist <= attackRange && CanReachVertically(chaseTarget.transform.position))
        {
            agent.isStopped = true;
            FaceDirection(toTarget);
            if (Time.time >= camelNextAttackTime) StartAttack();
            return;
        }

        // Charge: so na fase 1, com cooldown, e se houver linha reta na NavMesh
        if (!enraged && Time.time >= nextChargeTime &&
            dist >= chargeMinDistance && dist <= chargeMaxDistance &&
            CanReachVertically(chaseTarget.transform.position) &&
            HasClearNavLine(transform.position, chaseTarget.transform.position))
        {
            StartWindup();
            return;
        }

        agent.isStopped = false;
        if (Time.time >= nextRepath)
        {
            agent.SetDestination(chaseTarget.transform.position);
            nextRepath = Time.time + 0.15f;
        }
    }

    /// <summary>True se nao ha nenhum limite da NavMesh entre os dois pontos.</summary>
    private static bool HasClearNavLine(Vector3 from, Vector3 to)
    {
        if (!NavMesh.SamplePosition(to, out NavMeshHit onMesh, 2f, NavMesh.AllAreas)) return false;
        return !NavMesh.Raycast(from, onMesh.position, out _, NavMesh.AllAreas);
    }

    // ---- Aviso antes da charge

    private void StartWindup()
    {
        mode = Mode.Windup;
        nextChargeTime = Time.time + chargeCooldown; // os 10 s contam desde o inicio do aviso
        windupEnd = Time.time + chargeWindup;

        agent.ResetPath();
        agent.velocity = Vector3.zero;
        agent.isStopped = true;

        SetState(AnimState.Windup);
    }

    private void UpdateWindup()
    {
        if (chaseTarget == null || chaseTarget.IsDowned) { AbortWindup(true); return; }

        Vector3 to = chaseTarget.transform.position - transform.position;
        to.y = 0f;
        FaceDirection(to); // acompanha o jogador durante o aviso

        if (Time.time < windupEnd) return;

        float dist = to.magnitude;
        if (dist <= attackRange && CanReachVertically(chaseTarget.transform.position)) { AbortWindup(false); return; } // o jogador chegou ao pe: cabecada normal
        if (!CanReachVertically(chaseTarget.transform.position) ||
            !HasClearNavLine(transform.position, chaseTarget.transform.position)) { AbortWindup(true); return; } // mudou de piso ou perdeu a linha

        StartCharge(to / dist); // a direcao fica fixa a partir daqui
    }

    private void AbortWindup(bool retrySoon)
    {
        if (retrySoon) nextChargeTime = Time.time + 1f;
        mode = Mode.Chase;
        agent.isStopped = false;
        nextRepath = 0f;
        SetChaseState();
    }

    // ---- Charge

    private void StartCharge(Vector3 direction)
    {
        Vector3 start = transform.position;
        Vector3 far = start + direction * chargeRunDistance;

        // Corre em linha reta ate ao limite da NavMesh (a "parede") ou ao fim da distancia maxima
        Vector3 end = NavMesh.Raycast(start, far, out NavMeshHit edge, NavMesh.AllAreas) ? edge.position : far;
        if (NavMesh.SamplePosition(end, out NavMeshHit snapped, 2f, NavMesh.AllAreas)) end = snapped.position;

        mode = Mode.Charging;
        chargeHits.Clear();
        chargeAskedAt.Clear();
        chargeStart = Time.time;
        chargeEnd = Time.time + chargeMaxTime;

        agent.isStopped = false;
        agent.speed = chargeSpeed;
        agent.acceleration = chargeAcceleration;
        agent.autoBraking = false; // nao abranda ao chegar ao fim
        agent.SetDestination(end);

        SetState(AnimState.Charge);
    }

    private void UpdateCharge()
    {
        // Dano a quem apanhar pelo caminho (uma vez por jogador)
        foreach (PlayerHealth p in PlayerHealth.All)
        {
            if (p == null || p.IsDowned || chargeHits.Contains(p)) continue;
            if (FlatDistance(p.transform.position) <= chargeHitRadius && CanReachVertically(p.transform.position))
            {
                // O jogador atacado confirma com a posição real dele (ZombieAI.ResolveHit). Enquanto parecer
                // estar ao alcance, volta a perguntar de vez em quando; só conta uma vez por charge.
                if (chargeAskedAt.TryGetValue(p, out float askedAt) && Time.time - askedAt < ChargeAskInterval) continue;
                chargeAskedAt[p] = Time.time;
                ResolveHit(p, chargeDamage, chargeHitRadius, ChargeHitTag);
            }
        }

        float elapsed = Time.time - chargeStart;
        bool arrived = elapsed > 0.15f && !agent.pathPending && agent.remainingDistance <= 0.6f;
        bool stuck = elapsed > 0.5f && agent.velocity.sqrMagnitude < 1f;

        if (arrived || stuck || Time.time >= chargeEnd) EndCharge(arrived || stuck);
    }

    /// <param name="hitWall">true se a charge acabou por bater no limite da NavMesh (atordoa); false se foi so o limite de tempo.</param>
    private void EndCharge(bool hitWall)
    {
        agent.acceleration = defaultAcceleration;
        agent.autoBraking = defaultAutoBraking;
        agent.ResetPath();
        nextRepath = 0f;

        if (hitWall && stunDuration > 0f)
        {
            StartStun();
            return;
        }

        mode = Mode.Chase;
        SetChaseState();
    }

    // ---- Atordoamento

    private void StartStun()
    {
        mode = Mode.Stunned;
        stunEnd = Time.time + stunDuration;
        if (health != null) health.damageTakenMultiplier = stunDamageMultiplier;
        agent.isStopped = true; // trava com a aceleracao normal do agente (derrapa um pouco)
        SetState(AnimState.Stunned);
    }

    private void UpdateStun()
    {
        if (Time.time < stunEnd) return;

        if (health != null) health.damageTakenMultiplier = 1f;
        mode = Mode.Chase;
        agent.isStopped = false;
        nextRepath = 0f;
        SetChaseState();
    }

    // ---- Cabecada

    private void StartAttack()
    {
        mode = Mode.Attacking;
        agent.ResetPath();
        agent.velocity = Vector3.zero;
        agent.isStopped = true;

        attackStart = Time.time;
        attackDuration = headButLength / (enraged ? rageAttackAnimSpeed : 1f);
        attackDamageDone = false;

        SetState(enraged ? AnimState.HeadButFast : AnimState.HeadBut);
    }

    private void UpdateAttack()
    {
        if (chaseTarget != null)
        {
            Vector3 to = chaseTarget.transform.position - transform.position;
            to.y = 0f;
            FaceDirection(to);
        }

        float t = Time.time - attackStart;

        if (!attackDamageDone && t >= attackDuration * headButHitPoint)
        {
            attackDamageDone = true;
            // A distância no chão é decidida pelo jogador atacado (ZombieAI.ResolveHit); a altura fica no servidor
            if (chaseTarget != null && !chaseTarget.IsDowned &&
                CanReachVertically(chaseTarget.transform.position))
            {
                ResolveHit(chaseTarget, attackDamage, attackRange * hitRangeMultiplier);
            }
        }

        if (t >= attackDuration)
        {
            mode = Mode.Chase;
            camelNextAttackTime = Time.time + attackCooldown * (enraged ? rageAttackCooldownMultiplier : 1f);
            agent.isStopped = false;
            SetChaseState();
        }
    }

    // ---- Utilitarios

    /// <summary>False se o ponto esta num piso diferente (demasiado acima ou abaixo do camelo).</summary>
    // A charge não se bloqueia; a cabeçada sim, e um parry deixa o camelo atordoado (e vulnerável)
    protected override bool CanBeBlocked(int tag) => tag != ChargeHitTag;

    protected override void OnParried(PlayerHealth by)
    {
        if (mode == Mode.Attacking || mode == Mode.Chase) StartStun();
    }

    // Pesado demais para ser empurrado ou atordoado por golpes e empurrões
    public override void ServerStun(float seconds, Vector3 push) { }

    protected override bool AcceptConfirmedHit(PlayerHealth player, int tag)
    {
        if (tag != ChargeHitTag) return true;
        return chargeHits.Add(player); // false se esta charge já o tinha apanhado
    }

    private bool CanReachVertically(Vector3 point)
    {
        return Mathf.Abs(point.y - transform.position.y) <= maxVerticalReach;
    }

    private float FlatDistance(Vector3 point)
    {
        Vector3 d = point - transform.position;
        d.y = 0f;
        return d.magnitude;
    }

    private void FaceDirection(Vector3 flatDirection)
    {
        if (flatDirection.sqrMagnitude < 0.0001f) return;
        Quaternion look = Quaternion.LookRotation(flatDirection.normalized, Vector3.up);
        transform.rotation = Quaternion.RotateTowards(transform.rotation, look, 360f * Time.deltaTime);
    }

    // ------------------------------------------------------------------ animacao (todas as maquinas)

    private void SetState(AnimState s)
    {
        if (animState.Value == (int)s) return;
        if (debugLogs) Debug.Log($"[CamelAI] estado -> {s}", this);
        animState.Value = (int)s; // sincroniza com os clientes
        PlayAnim(s);              // o servidor/host toca logo
    }

    private void OnAnimStateChanged(int previous, int current)
    {
        if (IsServer) return; // o servidor ja tocou em SetState
        PlayAnim((AnimState)current);
    }

    private void PlayAnim(AnimState s, bool playSound = true)
    {
        if (playSound && s == AnimState.Charge && chargeSound != null)
            chargeSource.PlayOneShot(chargeSound, chargeSoundVolume);

        if (animator == null) return;

        string clip = walkState;
        float speed = 1f;
        switch (s)
        {
            case AnimState.Walk:        clip = walkState; break;
            case AnimState.Charge:      clip = runState; break;
            case AnimState.HeadBut:     clip = headButState; break;
            case AnimState.Trot:        clip = trotState; break;
            case AnimState.HeadButFast: clip = headButState; speed = rageAttackAnimSpeed; break;
            case AnimState.Stunned:     clip = stunStateName; speed = stunAnimSpeed; break;
            case AnimState.Windup:      clip = windupStateName; speed = windupAnimSpeed; break;
        }

        animator.speed = speed;

        // Com velocidade 0 uma transicao nunca terminaria (ficava a meio): entra logo no estado, parado no 1.o frame
        if (speed <= 0f) animator.Play(clip, 0, 0f);
        else animator.CrossFadeInFixedTime(clip, 0.15f, 0, 0f);
    }
}