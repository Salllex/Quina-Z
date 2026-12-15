using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Netcode;
using System;
using System.Collections.Generic;

// Inherit from NetworkBehaviour AND your existing IDamageable interface
public class PlayerHealth : NetworkBehaviour, IDamageable 
{
    [Header("Stats")]
    [Tooltip("Vida base. A vida máxima real inclui o bonus do perk Pastel de Nata (usa MaxHealth).")]
    public float maxHealth = 100f;

    [Header("Regeneração")]
    [Tooltip("A regeneração durante a ronda só sobe a vida até esta fração da vida máxima (0.30 = 30%), sem perks.")]
    [Range(0f, 1f)] public float regenCapPercent = 0.30f;
    [Tooltip("Quanto o limite sobe por cada nível do perk Bolinho de Bacalhau (0.05 = +5 pontos percentuais).")]
    [Range(0f, 1f)] public float regenCapPerLevel = 0.05f;
    [Tooltip("Vida por segundo (base). O perk Bolinho de Bacalhau aumenta isto.")]
    public float regenPerSecond = 1f;
    [Tooltip("Segundos sem levar dano antes de começar a regenerar.")]
    public float regenDelay = 3f;
    [Tooltip("Vida recebida no fim de cada ronda, em fração da vida máxima (0.25 = 25%).")]
    [Range(0f, 1f)] public float roundEndHealPercent = 0.25f;

    [Header("Caído / Revive")]
    [Tooltip("Segundos caído até morrer de vez, se ninguém o reanimar.")]
    public float bleedOutTime = 45f;
    [Tooltip("Distância máxima para reanimar um colega caído (metros).")]
    public float reviveRange = 2.5f;
    [Tooltip("Vida com que o jogador volta, em fração da vida máxima (0.5 = 50%).")]
    [Range(0.05f, 1f)] public float reviveHealthPercent = 0.5f;

    [Header("Cheats")]
    public bool godMode = false;

    // NetworkVariable syncs
    public NetworkVariable<float> currentHealth = new NetworkVariable<float>(100f);

    // Hora do servidor (NetworkManager.ServerTime) a que o jogador caído morre de vez
    private NetworkVariable<double> bleedOutAt = new NetworkVariable<double>(0);
    // Sangrou até ao fim: morto de vez, já não pode ser reanimado
    private NetworkVariable<bool> isDead = new NetworkVariable<bool>(false);

    /// <summary>Todos os jogadores em jogo (usado pelos zombies e pelo revive), em todos os PCs.</summary>
    public static readonly List<PlayerHealth> All = new List<PlayerHealth>();

    /// <summary>Vida a 0 (caído OU morto de vez). Os zombies ignoram-no.</summary>
    public bool IsDowned => currentHealth.Value <= 0f;
    /// <summary>Morreu de vez (o tempo de sangrar acabou).</summary>
    public bool IsDead => isDead.Value;
    /// <summary>Caído e ainda a tempo de ser reanimado.</summary>
    public bool CanBeRevived => IsDowned && !isDead.Value;
    /// <summary>Segundos que faltam até morrer de vez (igual em todos os PCs, usa o relógio do servidor).</summary>
    public float BleedOutSecondsLeft =>
        Mathf.Max(0f, (float)(bleedOutAt.Value - NetworkManager.ServerTime.Time));

    private PlayerPerks perks;
    private float lastDamageTime = -999f;
    private float nextRegenTick;
    private const float RegenTickSeconds = 0.25f;   // não escreve a NetworkVariable todos os frames

    // Só usados no dono
    private LocalPlayerHUD hud;
    private string shownPrompt;          // texto que ESTE script pôs no ecrã (null = nenhum)
    private float downedYaw;             // para onde estava virado quando caiu

    // Só no dono: depois de cair, o corpo desce até tocar no chão (não fica a flutuar)
    private bool settlingOnGround;
    private float settleFallSpeed;
    private const float SettleMaxSpeed = 30f;
    private const float GroundSkin = 0.02f;

    /// <summary>Vida máxima real: a base mais o bonus do perk.</summary>
    public float MaxHealth => maxHealth * (perks != null ? perks.MaxHealthMultiplier : 1f);

    /// <summary>
    /// Até que fração da vida máxima a regeneração sobe: 30% de base, mais 5% por cada nível
    /// do perk Bolinho de Bacalhau. Nunca passa de 100%.
    /// </summary>
    public float RegenCapPercent =>
        Mathf.Clamp01(regenCapPercent + regenCapPerLevel * (perks != null ? perks.GetLevel(PerkType.HealthRegen) : 0));

    // Event for the HUD to update the health bar when the health changes
    public event Action OnHealthChanged;

    public override void OnNetworkSpawn()
    {
        perks = GetComponent<PlayerPerks>();
        All.Add(this);

        // Whenever the server changes the health, update the HUD on all screens
        currentHealth.OnValueChanged += (oldHealth, newHealth) => 
        {
            OnHealthChanged?.Invoke();

            if (!IsOwner) return;
            if (oldHealth > 0f && newHealth <= 0f) Die();         // caiu
            else if (oldHealth <= 0f && newHealth > 0f) Revive(); // foi reanimado
        };

        isDead.OnValueChanged += (wasDead, nowDead) =>
        {
            if (!IsOwner || !wasDead || nowDead) return;

            var movement = GetComponent<PlayerMovement>();
            if (movement != null) movement.MoveToSpawnPoint();

            // Se o Revive() correr depois deste callback, levanta-se virado como no spawn
            downedYaw = transform.eulerAngles.y;
        };
    }

    public override void OnNetworkDespawn()
    {
        All.Remove(this);
        if (IsOwner) SetPrompt(null);
    }

    // ---------------------------------------------------------------- Golpes de zombies
    // O host vê este jogador com atraso, por isso é o próprio jogador que decide se um golpe o apanhou
    // (ver ZombieAI.ResolveHit). Fluxo: servidor -> dono (ZombieAttackRpc) -> servidor (ConfirmZombieHitRpc).

    /// <summary>Arma de melee com que este jogador está a bloquear (só no dono; definida pela WeaponMelee).</summary>
    [System.NonSerialized] public WeaponMelee ActiveBlocker;

    /// <summary>
    /// Só no dono: um golpe de melee vem de 'attackerPos'. Diz que fração do dano passa pelo bloqueio
    /// (1 = sem bloqueio) e se foi um parry.
    /// </summary>
    public void EvaluateIncomingMelee(Vector3 attackerPos, out float damageMultiplier, out bool parried)
    {
        damageMultiplier = 1f;
        parried = false;
        if (ActiveBlocker == null || !ActiveBlocker.isActiveAndEnabled) return;
        ActiveBlocker.EvaluateBlock(attackerPos, out damageMultiplier, out parried);
    }

    /// <summary>Só no servidor: avisa o dono deste jogador de que o zombie o tentou atingir.</summary>
    public void SendZombieAttack(NetworkObject zombie, int attackId, float range)
    {
        if (!IsServer) return;
        ZombieAttackRpc(zombie, attackId, range);
    }

    // Corre no PC deste jogador: compara a posição real dele com o zombie tal como o vê
    [Rpc(SendTo.Owner)]
    private void ZombieAttackRpc(NetworkObjectReference zombieRef, int attackId, float range)
    {
        if (IsDowned) return;
        if (!zombieRef.TryGet(out NetworkObject zombie)) return;

        Vector3 d = zombie.transform.position - transform.position;
        d.y = 0f;
        if (d.magnitude > range) return; // no ecrã dele, fugiu a tempo

        EvaluateIncomingMelee(zombie.transform.position, out float blockMultiplier, out bool parried);
        ConfirmZombieHitRpc(zombieRef, attackId, blockMultiplier, parried);
    }

    [Rpc(SendTo.Server)]
    private void ConfirmZombieHitRpc(NetworkObjectReference zombieRef, int attackId, float blockMultiplier, bool parried,
                                     RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return; // só o próprio jogador confirma
        if (!zombieRef.TryGet(out NetworkObject zombie)) return;      // o zombie morreu entretanto

        ZombieAI ai = zombie.GetComponent<ZombieAI>();
        if (ai == null) ai = zombie.GetComponentInChildren<ZombieAI>();
        if (ai != null) ai.ServerConfirmHit(this, attackId, Mathf.Clamp01(blockMultiplier), parried);
    }

    public void TakeDamage(DamageInfo info)
    {
        if (!IsServer) return; 

        if (godMode) return;

        if (currentHealth.Value > 0)
        {
            currentHealth.Value = Mathf.Max(0f, currentHealth.Value - info.damage);
            lastDamageTime = Time.time;

            // Acabou de cair: começa a contagem para morrer
            if (currentHealth.Value <= 0f)
                 if (All.Count <= 1) // último jogador vivo: morre 
                    isDead.Value = true;
                else
                    bleedOutAt.Value = NetworkManager.ServerTime.Time + bleedOutTime;
        }
    }

    private void Update()
    {
        if (IsOwner)
        {
            UpdateLocalPlayer();
            if (settlingOnGround) SettleOnGround();
        }
        if (IsServer)
        {
            UpdateBleedOut();
            UpdateRegen();
        }
    }

    // ---------------------------------------------------------------- Servidor
    private void UpdateBleedOut()
    {
        if (!CanBeRevived) return;
        if (NetworkManager.ServerTime.Time >= bleedOutAt.Value)
            isDead.Value = true; // ninguém chegou a tempo
    }

    private void UpdateRegen()
    {
        if (currentHealth.Value <= 0f) return;                 // caído/morto não regenera
        if (Time.time < nextRegenTick) return;
        nextRegenTick = Time.time + RegenTickSeconds;

        if (Time.time - lastDamageTime < regenDelay) return;

        float cap = MaxHealth * RegenCapPercent;
        if (currentHealth.Value >= cap) return;                // só regenera até ao limite

        float rate = regenPerSecond * (perks != null ? perks.HealthRegenMultiplier : 1f);
        currentHealth.Value = Mathf.Min(cap, currentHealth.Value + rate * RegenTickSeconds);
    }

    /// <summary>Cura uma quantidade fixa, sem passar da vida máxima. Só no servidor.</summary>
    public void Heal(float amount)
    {
        if (!IsServer || currentHealth.Value <= 0f) return;
        currentHealth.Value = Mathf.Min(MaxHealth, currentHealth.Value + amount);
    }

    /// <summary>Chamado no fim de cada ronda: dá 25% da vida máxima, mais o bónus do perk Caldo Verde.</summary>
    public void HealRoundEnd() =>
        Heal(MaxHealth * roundEndHealPercent * (perks != null ? perks.RoundEndHealMultiplier : 1f));

    [Rpc(SendTo.Server)]
    private void RequestReviveRpc(NetworkObjectReference targetRef)
    {
        if (IsDowned) return; // quem reanima tem de estar de pé
        if (!targetRef.TryGet(out NetworkObject targetObj)) return;

        var target = targetObj.GetComponent<PlayerHealth>();
        if (target == null || target == this || !target.CanBeRevived) return;

        // O servidor confirma a distância (com 1 m de folga para o atraso da rede)
        if (Vector3.Distance(transform.position, target.transform.position) > reviveRange + 1f) return;

        target.currentHealth.Value = target.MaxHealth * target.reviveHealthPercent;
        target.lastDamageTime = Time.time; // não começa logo a regenerar
    }

    // ---------------------------------------------------------------- Jogador local
    private void UpdateLocalPlayer()
    {

        if (GameManager.Instance != null && GameManager.Instance.IsGameOver)
        {
            SetPrompt(null);
            return;
        }
        
        if (IsDowned)
        {
            SetPrompt(IsDead
                ? "Morreste! Espera pela próxima ronda"
                : $"Estás a sangrar! Tempo até morreres {Mathf.CeilToInt(BleedOutSecondsLeft)}s");
            return;
        }

        // De pé: procura o colega caído mais próximo que ainda possa ser reanimado
        PlayerHealth target = null;
        float bestDist = reviveRange * reviveRange;
        foreach (PlayerHealth other in All)
        {
            if (other == null || other == this || !other.CanBeRevived) continue;
            float d = (other.transform.position - transform.position).sqrMagnitude;
            if (d <= bestDist) { bestDist = d; target = other; }
        }

        SetPrompt(target != null
            ? $"Pressione [F] para reanimar ({Mathf.CeilToInt(target.BleedOutSecondsLeft)}s)"
            : null);

        if (target != null && !PerkMenu.IsOpen && !PauseMenu.IsOpen && !ChatBox.IsTyping)
        {
            var kb = Keyboard.current;
            if (kb != null && kb.fKey.wasPressedThisFrame)
                RequestReviveRpc(target.NetworkObject);
        }
    }

    /// <summary>Só mexe no HUD quando o texto muda (não apaga os textos das portas/armas a cada frame).</summary>
    private void SetPrompt(string text)
    {
        if (text == shownPrompt) return;
        shownPrompt = text;

        if (hud == null) hud = FindAnyObjectByType<LocalPlayerHUD>();
        if (hud == null) return;

        if (text != null) hud.ShowPrompt(text);
        else hud.HidePrompt();
    }

    // Corre no PC do jogador reanimado: desfaz o Die()
    private void Revive()
    {
        Debug.Log("PLAYER REVIVED!");

        settlingOnGround = false;

        // Levanta-se, virado para onde estava
        transform.rotation = Quaternion.Euler(0f, downedYaw, 0f);

        var controller = GetComponent<CharacterController>();

        // Deitado, o pivot estava ~0.5 m acima do chão; de pé tem de ficar à altura certa
        // (senão o CharacterController nasce enterrado no chão)
        if (controller != null) SnapStandingOnGround(controller);

        if (controller != null) controller.enabled = true;

        var movementScript = GetComponent<PlayerMovement>();
        if (movementScript != null)
        {
            movementScript.enabled = true;
            movementScript.ResetMotionState(); // sem dano de queda nem velocidade antiga ao levantar
        }

        foreach (Weapon w in GetComponentsInChildren<Weapon>(true))
            w.enabled = true;

        var weaponManager = GetComponent<WeaponManager>();
        if (weaponManager != null)
        {
            weaponManager.enabled = true;
            weaponManager.RefreshVisuals(); // volta a ligar só a arma que estava na mão
        }
    }

    /// <summary>
    /// Fim de ronda (só no servidor): TODOS os jogadores caídos ou mortos voltam com a vida cheia.
    /// Quem estava caído (ainda a sangrar) levanta-se onde está; quem já tinha morrido de vez
    /// volta ao ponto de spawn (ver o callback de isDead em OnNetworkSpawn).
    /// </summary>
    public void ReviveAtRoundEnd()
    {
        if (!IsServer || currentHealth.Value > 0f) return; // já está de pé

        isDead.Value = false;
        currentHealth.Value = MaxHealth;
        lastDamageTime = Time.time;
    }

    /// <summary>Mantido por compatibilidade com código antigo.</summary>
    public void RespawnIfDead() => ReviveAtRoundEnd();

    private void Die()
    {
        Debug.Log("PLAYER DOWNED!");
        downedYaw = transform.eulerAngles.y;

        var movementScript = GetComponent<PlayerMovement>(); 
        if (movementScript != null) movementScript.enabled = false;

        var controller = GetComponent<CharacterController>();
        if (controller != null) controller.enabled = false;

        var weaponManager = GetComponent<WeaponManager>();
        if (weaponManager != null) weaponManager.enabled = false;

        foreach (Weapon w in GetComponentsInChildren<Weapon>(true))
        {
            w.enabled = false;
            w.gameObject.SetActive(false);
        }
        transform.Rotate(new Vector3(0, 0, 90));

        // O pivot do Player é o centro da cápsula: deitado ficava ~0.5 m no ar (e, se caísse a meio
        // de um salto, ficava parado no ar porque o CharacterController está desligado).
        // Por isso o corpo desce até tocar no chão.
        settleFallSpeed = 0f;
        settlingOnGround = true;
    }

    // ---------------------------------------------------------------- Assentar no chão (só o dono)
    /// <summary>Cada frame: faz o corpo caído descer (com gravidade) até a parte de baixo tocar no chão.</summary>
    private void SettleOnGround()
    {
        if (!TryGetBodyBounds(out Bounds bounds))
        {
            settlingOnGround = false;
            return;
        }

        if (!TryFindGroundBelow(bounds.center + Vector3.up * 0.25f, out float groundY))
        {
            settlingOnGround = false; // sem chão por baixo (fora do mapa): não o persegue para sempre
            return;
        }

        float gap = bounds.min.y - groundY; // > 0 no ar, < 0 enterrado

        if (gap <= GroundSkin)
        {
            // Chegou: encosta ao chão (e sobe, se estiver enterrado)
            transform.position += Vector3.up * (-gap + GroundSkin * 0.5f);
            settlingOnGround = false;
            return;
        }

        settleFallSpeed = Mathf.Min(SettleMaxSpeed, settleFallSpeed + Mathf.Abs(Physics.gravity.y) * Time.deltaTime);
        float step = Mathf.Min(gap, settleFallSpeed * Time.deltaTime);
        transform.position += Vector3.down * step;
    }

    /// <summary>Caixa à volta do corpo visível (a cápsula do Player). Se não houver, usa o raio do CharacterController.</summary>
    private bool TryGetBodyBounds(out Bounds bounds)
    {
        bool found = false;
        bounds = new Bounds(transform.position, Vector3.zero);

        foreach (Renderer r in GetComponentsInChildren<Renderer>())
        {
            if (!r.enabled || r.GetComponentInParent<Weapon>() != null) continue;
            if (!found) { bounds = r.bounds; found = true; }
            else bounds.Encapsulate(r.bounds);
        }

        if (found) return true;

        var controller = GetComponent<CharacterController>();
        if (controller == null) return false;

        // Deitado: a parte de baixo está a um raio do centro
        float radius = controller.radius * Mathf.Max(transform.lossyScale.x, transform.lossyScale.z);
        bounds = new Bounds(transform.position, new Vector3(radius * 2f, radius * 2f, radius * 2f));
        return true;
    }

    /// <summary>Procura o chão por baixo de um ponto, ignorando o próprio jogador, outros jogadores, zombies e triggers.</summary>
    private bool TryFindGroundBelow(Vector3 origin, out float groundY)
    {
        groundY = 0f;
        RaycastHit[] hits = Physics.RaycastAll(origin, Vector3.down, 200f,
                                               Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        if (hits.Length == 0) return false;

        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));

        foreach (RaycastHit hit in hits)
        {
            if (hit.transform.IsChildOf(transform)) continue;                 // o próprio corpo
            if (hit.collider.GetComponentInParent<PlayerHealth>() != null) continue; // outro jogador
            if (hit.collider.GetComponentInParent<ZombieHealth>() != null) continue; // um zombie

            groundY = hit.point.y;
            return true;
        }
        return false;
    }

    /// <summary>Ao levantar: põe o pivot à altura certa para o CharacterController ficar em cima do chão.</summary>
    private void SnapStandingOnGround(CharacterController controller)
    {
        float scaleY = transform.lossyScale.y;
        // Distância do pivot até aos pés (a cápsula do CharacterController inclui as semiesferas)
        float feetOffset = (controller.height * 0.5f - controller.center.y) * scaleY;

        if (!TryFindGroundBelow(transform.position + Vector3.up * 0.25f, out float groundY)) return;

        Vector3 pos = transform.position;
        pos.y = groundY + feetOffset + GroundSkin;
        transform.position = pos;
    }
}