using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// Simple zombie health. Implements IDamageable so Weapon can shoot it.
/// Put this on the zombie ROOT (same object as the NavMeshAgent).
///
/// Multiplayer: only the server applies damage and decides when the zombie dies.
/// On death the server tells every player (DieClientRpc) to turn the zombie model into a
/// ragdoll corpse, then despawns the root, so anything that counts zombies by
/// "does the object still exist" (like the wave spawner) sees it as dead right away.
///
/// Requires a ragdoll: select the zombie model and use GameObject > 3D Object > Ragdoll...
/// Don't put a Rigidbody on the root object.
///
/// Layers (create them in Project Settings > Tags and Layers):
///   ZombieHitbox : the bone colliders while alive (shots hit them, the player walks through them)
///   Corpse       : the ragdoll after death
///   Player       : put the player (and its children) on this layer
/// The script makes ZombieHitbox and Corpse ignore Player by itself.
/// </summary>
public class ZombieHealth : NetworkBehaviour, IDamageable
{
    [Header("Health")]
    public float maxHealth = 100f;

    [Header("Hit zones (matched against the name of the collider that was hit)")]
    public string headName = "spine.005";
    public float headMultiplier = 2.5f;

    [Header("Points System")]
    [Tooltip("Recompensa base da kill (sem bónus de headshot ou perks).")]
    public int killReward = 80;

    [Header("Layers (leave a name empty to skip that step)")]
    [Tooltip("Layer for the bone colliders while the zombie is alive.")]
    public string hitboxLayerName = "ZombieHitbox";
    [Tooltip("Layer for the ragdoll after death.")]
    public string corpseLayerName = "Corpse";
    [Tooltip("The layer your player is on. Hitbox and Corpse layers will not collide with it.")]
    public string playerLayerName = "Player";
    [Tooltip("The root capsule still blocks the player physically, but shots pass through it " +
             "so they always reach the bone hitboxes (headshots).")]
    public bool rootIgnoresShots = true;

    [Header("Death")]
    [Tooltip("Seconds the ragdoll corpse stays in the world before it's destroyed.")]
    public float corpseLifetime = 10f;
    [Tooltip("Scales the push from the bullet on the ragdoll.")]
    public float deathForceMultiplier = 1f;
    [Tooltip("Hard limit (m/s) for the push on the body, so shots never launch it.")]
    public float maxPushSpeed = 15f;
    [Tooltip("Limits how much of the push can go upwards (0 = none, 1 = unlimited).")]
    [Range(0f, 1f)] public float maxUpwardPush = 1f;

    public float CurrentHealth { get; private set; }
    public bool IsDead { get; private set; }

    /// <summary>Multiplicador de TODO o dano recebido (so no servidor). 1 = normal. O CamelAI poe >1 enquanto esta atordoado.</summary>
    [System.NonSerialized] public float damageTakenMultiplier = 1f;

    private Rigidbody[] ragdollBodies;
    private float nextBloodTime;
    private ZombieAudio zombieAudio;

    private int hitsTaken;          // acertos que levou até agora (de todos os jogadores)
    private Weapon lastHitSource;
    private float lastHitTime = -1f;

    private void Awake()
    {
        CurrentHealth = maxHealth;
        zombieAudio = GetComponent<ZombieAudio>();

        // Ragdoll bones = Rigidbodies on children. Keep them off while the zombie is alive.
        var found = new System.Collections.Generic.List<Rigidbody>();
        foreach (var rb in GetComponentsInChildren<Rigidbody>())
            if (rb.gameObject != gameObject) found.Add(rb);
        ragdollBodies = found.ToArray();

        foreach (var rb in ragdollBodies)
            rb.isKinematic = true;

        if (ragdollBodies.Length == 0)
            Debug.LogWarning($"{name}: no ragdoll Rigidbodies found on children. " +
                             "Create the ragdoll on the zombie model (GameObject > 3D Object > Ragdoll...).", this);

        SetupLayers();
    }

    /// <summary>
    /// Só no servidor, logo depois de criar o zombie: multiplica a vida máxima (escala por ronda do ZombieSpawner).
    /// Atualiza também maxHealth, para quem usa frações da vida (ex.: a raiva do CamelAI) continuar certo.
    /// </summary>
    public void ApplyHealthMultiplier(float multiplier)
    {
        if (multiplier <= 0f) return;
        maxHealth *= multiplier;
        CurrentHealth = maxHealth;
    }

    private void SetupLayers()
    {
        int hitboxLayer = GetLayer(hitboxLayerName);
        int corpseLayer = GetLayer(corpseLayerName);
        int playerLayer = GetLayer(playerLayerName);

        // Player walks through living bone colliders and through ragdolls (maybe to be changed later)
        if (playerLayer >= 0)
        {
            if (hitboxLayer >= 0) Physics.IgnoreLayerCollision(hitboxLayer, playerLayer, true);
            if (corpseLayer >= 0) Physics.IgnoreLayerCollision(corpseLayer, playerLayer, true);
        }

        // Living bone colliders go on the hitbox layer (shots still hit them)
        if (hitboxLayer >= 0)
        {
            foreach (var col in GetComponentsInChildren<Collider>())
                if (col.gameObject != gameObject)
                    col.gameObject.layer = hitboxLayer;
        }

        // Blocks the player, but raycasts pass through it
        if (rootIgnoresShots)
            gameObject.layer = LayerMask.NameToLayer("Ignore Raycast");
    }

    private int GetLayer(string layerName)
    {
        if (string.IsNullOrEmpty(layerName)) return -1;
        int layer = LayerMask.NameToLayer(layerName);
        if (layer < 0)
            Debug.LogWarning($"Layer '{layerName}' doesn't exist. Create it in Project Settings > Tags and Layers.", this);
        return layer;
    }

    // Called by Weapon when a shot lands on this zombie (info). Only the server applies damage.
   public void TakeDamage(DamageInfo info)
    {
    if (!IsServer) return;
    if (IsDead) return;

    // Explosions hit the whole body, so they never count as headshots or leg hits
    bool bodyPartHit = info.type != DamageType.Explosion;
    bool headshot = bodyPartHit && IsHead(info.collider);

    // Headshot: multiplicador base da zombie x bónus do perk Bolo Rei de quem disparou
    float multiplier = 1f;
    if (headshot)
    {
        PlayerPerks shooterPerks = info.source != null ? info.source.GetComponentInParent<PlayerPerks>() : null;
        multiplier = headMultiplier * (shooterPerks != null ? shooterPerks.HeadshotDamageMultiplier : 1f);
    }
    CurrentHealth -= info.damage * multiplier * damageTakenMultiplier;
    bool kill = CurrentHealth <= 0f;

    PointsRules rules = PointsRules.Current;

    // Vários acertos da mesma arma quase ao mesmo tempo (chumbos de caçadeira) contam como um só
    bool sameShot = info.source != null && info.source == lastHitSource
                    && Time.time - lastHitTime <= rules.sameShotWindow;
    if (!sameShot) hitsTaken++;
    lastHitSource = info.source;
    lastHitTime = Time.time;

    bool melee = info.type == DamageType.Melee;
    bool leg = bodyPartHit && !headshot && IsLeg(info.collider);
    int pointsEarned = 0;

    // Pontos de acerto
    if ((!kill || rules.killAlsoGivesHitPoints) && (!sameShot || rules.pelletsGiveHitPointsEach))
    {
        pointsEarned += melee ? rules.meleeHitPoints
                      : headshot ? rules.headHitPoints
                      : leg ? rules.legHitPoints
                      : rules.bodyHitPoints;
    }

    // Recompensa da kill: base do inimigo x parte do corpo (melee é fixo) x bónus por poucos acertos
    if (kill)
    {
        float killPoints = melee ? rules.meleeKillPoints
                         : killReward * (headshot ? rules.headshotKillMultiplier
                                        : leg ? rules.legKillMultiplier
                                        : rules.bodyKillMultiplier);
        pointsEarned += Mathf.RoundToInt(killPoints * rules.HitCountMultiplier(hitsTaken));
    }

    // Sangue em todas as máquinas. Caçadeiras acertam com muitos pellets no mesmo frame:
    // limita a ~16 efeitos por segundo por zombie (a morte passa sempre)
    if (kill || Time.time >= nextBloodTime)
    {
        nextBloodTime = Time.time + 0.06f;
        Vector3 bloodPoint = info.point;
        // Sem ponto de impacto (ex.: dano de outra fonte): usa o centro do collider atingido
        if (bloodPoint == Vector3.zero && info.collider != null) bloodPoint = info.collider.bounds.center;
        BloodFxRpc(bloodPoint, info.direction, headshot, kill);
    }

    if (info.source != null)
    {
        PlayerPoints player = info.source.GetComponentInParent<PlayerPoints>();
        if (player != null) player.AddPoints(pointsEarned);

        // Avisa o jogador que disparou (só ele vê o marcador de acerto)
        if (info.source.IsSpawned)
            HitConfirmedRpc(headshot, kill, RpcTarget.Single(info.source.OwnerClientId, RpcTargetUse.Temp));
    }

    if (kill) Die(info);
    else if (zombieAudio != null) zombieAudio.PlayPain();
    }

// Corre em TODAS as máquinas: salpicos de sangue + manchas nas paredes
    [Rpc(SendTo.ClientsAndHost)]
    private void BloodFxRpc(Vector3 point, Vector3 direction, bool headshot, bool kill)
    {
        BloodEffect.Spawn(point, direction, headshot, kill);
    }

// Corre só na máquina de quem disparou
    [Rpc(SendTo.SpecifiedInParams)]
    private void HitConfirmedRpc(bool headshot, bool kill, RpcParams rpcParams = default)
    {
        HitMarker.Show(headshot, kill);
    }

    private static void SetLayerRecursive(Transform t, int layer)
    {
        t.gameObject.layer = layer;
        foreach (Transform child in t)
            SetLayerRecursive(child, layer);
    }

    private bool IsHead(Collider col)
    {
        return col != null && col.name.ToLowerInvariant().Contains(headName.ToLowerInvariant());
    }

    private bool IsLeg(Collider col)
    {
        if (col == null) return false;
        string n = col.name.ToLowerInvariant();
        return n.Contains("leg") || n.Contains("shin") || n.Contains("thigh") || n.Contains("calf");
    }

    // Runs on the server: tells everyone to show the ragdoll, then removes the zombie
    private void Die(DamageInfo info)
    {
        if (GameManager.Instance != null) GameManager.Instance.AddKill();

        IsDead = true;

        string hitBone = info.collider != null ? info.collider.name : "";
        DieClientRpc(hitBone, info.force);   // ragdoll on every player (host included)

        // Root is gone -> the wave spawner counts this zombie as dead
        NetworkObject.Despawn();
    }

    // Runs on EVERY machine: turns the zombie model into a ragdoll corpse
    [Rpc(SendTo.ClientsAndHost)]
    private void DieClientRpc(string hitBoneName, Vector3 force)
    {
        IsDead = true;

        // Stop the zombie acting alive
        foreach (var script in GetComponents<MonoBehaviour>())
            if (script != this && !(script is NetworkObject))
                script.enabled = false;

        var agent = GetComponent<NavMeshAgent>();
        if (agent != null) agent.enabled = false;

        // Stop every animation so the physics fully controls the bones
        foreach (var animator in GetComponentsInChildren<Animator>())
            animator.enabled = false;

        // The root capsule would overlap the bones when they switch to physics
        foreach (var col in GetComponents<Collider>())
            col.enabled = false;

        // No ragdoll set up: nothing to leave behind (the server removes the root)
        if (ragdollBodies.Length == 0) return;

        // Detach the model(s) from the root so they survive when the root is removed
        var corpseParts = new System.Collections.Generic.List<Transform>();
        foreach (Transform child in transform)
            corpseParts.Add(child);

        int corpseLayer = GetLayer(corpseLayerName);
        foreach (var part in corpseParts)
        {
            part.SetParent(null, true);
            if (corpseLayer >= 0) SetLayerRecursive(part, corpseLayer);
            Destroy(part.gameObject, corpseLifetime);
        }

        // Hand the bones to physics. Low depenetration speed stops overlapping colliders
        // from violently pushing the body away when physics turns on.
        foreach (var rb in ragdollBodies)
        {
            rb.isKinematic = false;
            rb.maxDepenetrationVelocity = 1.5f;
        }

        PushBody(hitBoneName, force);
    }

    private void PushBody(string hitBoneName, Vector3 force)
    {
        // Colliders can't be sent over the network, so find the bone by name
        Rigidbody hitBody = null;
        foreach (var rb in ragdollBodies)
        {
            if (rb.name == hitBoneName) { hitBody = rb; break; }
        }
        if (hitBody == null || hitBody.isKinematic) return;

        Vector3 push = force * deathForceMultiplier;
        if (push.sqrMagnitude < 0.0001f) return;

        //cap ragdoll speed if you hate fun
        //float speed = Mathf.Min(push.magnitude / hitBody.mass, maxPushSpeed); 

        //no limit to the launch
        float speed = push.magnitude / hitBody.mass;

        hitBody.AddForce(push.normalized * speed, ForceMode.VelocityChange);
    }
}