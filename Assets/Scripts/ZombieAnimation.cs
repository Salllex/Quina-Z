using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Animações de um zombie: o estado de movimento (Run / Walk / Crawl) e os ataques.
/// Põe no objeto RAIZ do prefab (junto ao ZombieAI). O CamelAI não usa isto.
///
/// Os nomes dos estados têm de existir no ZombieAnimator, e cada estado tem de ter um clip
/// com o MESMO nome (é assim que se descobre a duração de cada ataque).
///
/// Multiplayer: só o servidor decide; manda tocar o estado em todas as máquinas com um Rpc.
/// </summary>
public class ZombieAnimation : NetworkBehaviour
{
    [Header("Estados no ZombieAnimator (maiúsculas incluídas)")]
    [Tooltip("Movimento deste zombie: Run (normal), Walk (armored) ou Crawl (crawler).")]
    public string moveState = "Run";
    [Tooltip("Velocidade da animação de movimento (1 = normal). Sobe-a em zombies mais rápidos para os pés não deslizarem.")]
    [Min(0.1f)] public float moveAnimSpeed = 1f;
    [Tooltip("Animações de ataque (uma é sorteada em cada ataque). Vazio = sem animação de ataque (ex.: crawler): o dano é imediato.")]
    public string[] attackStates = { "Attack1", "Attack2", "Attack3", "Attack4" };
    [Tooltip("Momento do golpe em cada ataque, de 0 (início da animação) a 1 (fim). Um valor por ataque; se faltar, usa 0.5.")]
    public float[] attackHitPoints = { 0.5f, 0.5f, 0.5f, 0.5f };
    [Tooltip("Velocidade das animações de ataque (1 = normal, 1.5 = 50% mais rápidas). O tempo que o zombie fica parado encurta na mesma proporção.")]
    [Min(0.1f)] public float attackSpeed = 1.5f;
    [Min(0f)] public float crossFadeTime = 0.15f;

    private const float DefaultAttackLength = 1.2f;

    private Animator animator;
    private float[] attackLengths = new float[0];

    public bool HasAttackAnimations => attackStates != null && attackStates.Length > 0;

    private void Awake()
    {
        animator = GetComponentInChildren<Animator>(true);

        int count = attackStates != null ? attackStates.Length : 0;
        attackLengths = new float[count];
        for (int i = 0; i < count; i++) attackLengths[i] = DefaultAttackLength;

        if (animator == null || animator.runtimeAnimatorController == null)
        {
            Debug.LogError($"{name}: o ZombieAnimation precisa de um Animator com controller.", this);
            return;
        }

        AnimationClip[] clips = animator.runtimeAnimatorController.animationClips;

        CheckState(moveState);
        for (int i = 0; i < count; i++)
        {
            CheckState(attackStates[i]);
            attackLengths[i] = ClipLength(clips, attackStates[i]);
        }

        // O controller só tem um estado por defeito: cada tipo de zombie começa no seu movimento
        if (animator.HasState(0, Animator.StringToHash(moveState)))
        {
            animator.Play(moveState, 0, 0f);
            animator.speed = moveAnimSpeed;
        }
    }

    private void CheckState(string stateName)
    {
        if (!animator.HasState(0, Animator.StringToHash(stateName)))
            Debug.LogError($"{name}: o ZombieAnimator não tem nenhum estado chamado '{stateName}' (cuidado com maiúsculas e espaços).", this);
    }

    private float ClipLength(AnimationClip[] clips, string clipName)
    {
        foreach (AnimationClip clip in clips)
            if (clip.name == clipName) return clip.length;

        Debug.LogWarning($"{name}: não encontrei nenhum clip chamado '{clipName}'. Dá ao clip o mesmo nome do estado. A usar {DefaultAttackLength}s.", this);
        return DefaultAttackLength;
    }

    // ------------------------------------------------------------------ usado pelo ZombieAI (servidor)

    public int PickAttack() => Random.Range(0, attackStates.Length);

    /// <summary>Duração real do ataque em segundos (já com o Attack Speed).</summary>
    public float GetAttackLength(int index) => attackLengths[index] / Mathf.Max(0.1f, attackSpeed);

    /// <summary>Segundos desde o início do ataque até ao golpe.</summary>
    public float GetAttackHitDelay(int index)
    {
        float point = (attackHitPoints != null && index < attackHitPoints.Length) ? attackHitPoints[index] : 0.5f;
        return GetAttackLength(index) * Mathf.Clamp01(point);
    }

    public void PlayAttack(int index) { if (IsServer) PlayStateRpc(index); }

    public void PlayMove() { if (IsServer) PlayStateRpc(-1); }

    // ------------------------------------------------------------------ todas as máquinas

    [Rpc(SendTo.ClientsAndHost)]
    private void PlayStateRpc(int attackIndex)
    {
        if (animator == null) return;

        bool isAttack = attackIndex >= 0 && attackStates != null && attackIndex < attackStates.Length;
        string state = isAttack ? attackStates[attackIndex] : moveState;

        if (!animator.HasState(0, Animator.StringToHash(state))) return;

        animator.speed = isAttack ? Mathf.Max(0.1f, attackSpeed) : moveAnimSpeed;
        animator.CrossFadeInFixedTime(state, crossFadeTime, 0, 0f);
    }
}
