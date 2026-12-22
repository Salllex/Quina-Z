using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using System.Linq;
using System.Reflection;

/// <summary>
/// Cooldowns de combate partilhados por todas as armas de um jogador (guardados no WeaponManager).
/// Se vivessem em cada arma, trocar de arma dava logo outro empurrão ou outro parry.
/// </summary>
public class CombatCooldowns
{
    // No dono
    public float nextShoveTime;
    public int shoveCounter;
    public float nextParryTime;

    // Só no servidor: validação dos empurrões reportados
    public int serverShoveId = -1;
    public float serverNextShoveTime;
    public int serverShoveTargets;
}

/// <summary>
/// Base class for every weapon. Don't add this directly, add one of:
///   Firearm, MeleeWeapon, ProjectileWeapon
///
/// Common stuff lives here: references, draw animation, busy state, damage helper, events.
/// Hits are applied on the server (host). Firearms: clients send their aim to the server with an RPC.
/// Melee: the attacking player detects the hit locally and the server validates it (see WeaponMelee).
///
/// Hooks for other systems:
///   - Player movement: set weapon.IsMoving every frame, read weapon.MovementSpeedMultiplier.
///   - Targets: implement IDamageable on anything that can be damaged.
///   - HUD/FX: subscribe to the On... events (hit events only fire on the server/host).
/// </summary>
public abstract class Weapon : NetworkBehaviour
{
    [Header("References")]
    [Tooltip("Where rays start/aim from. Assign the player camera (falls back to Camera.main).")]
    public Transform aimOrigin;
    [Tooltip("Optional. Colliders under this transform are ignored by shots (assign the player root).")]
    public Transform ignoreRoot;
    [Tooltip("Optional. Used for weapon sounds.")]
    public AudioSource audioSource;
    [Tooltip("Layers the weapon can hit. The 'Ignore Raycast' layer is always excluded.")]
    public LayerMask hitMask = Physics.DefaultRaycastLayers;
    [Tooltip("Layers (by name) that shots always pass through, e.g. ragdoll corpses and players. " +
             "Names of layers that don't exist are skipped.")]
    public string[] alwaysIgnoreLayers = { "Corpse", "Player" };

    [Header("Empurrão (tecla V, com qualquer arma)")]
    [Tooltip("Empurra e atordoa os zombies à frente, para abrir espaço quando se está cercado. Não afeta camelos.")]
    public bool shoveEnabled = true;
    public Key shoveKey = Key.V;
    public float shoveRange = 2.2f;
    [Tooltip("Ângulo (graus) à frente da mira.")]
    public float shoveAngle = 100f;
    public float shoveCooldown = 2.5f;
    [Tooltip("Segundos que os zombies empurrados ficam atordoados.")]
    public float shoveStun = 0.7f;
    [Tooltip("Metros que os zombies são empurrados.")]
    public float shovePushDistance = 1.5f;
    [Tooltip("Opcional. Som do empurrão (só para quem empurra).")]
    public AudioClip shoveSound;

    [Header("Debug")]
    [Tooltip("Draw shots as lines for half a second: yellow = aim to max range, red = until it hit something, " +
             "green = inside a wall it went through. Visible in the Scene view (and the Game view with Gizmos on).")]
    public bool drawDebugRays = true;

    [Header("Animation (optional - leave the Animator empty to run without animations)")]
    public Animator animator;

    [Tooltip("Animator trigger parameters. Names must match your Animator Controller.")]
    public string drawTrigger = "Draw";
    [Tooltip("Name of the Draw state in the Animator. The draw is played by jumping straight to this state, " +
             "so it restarts every time (even if the Animator has no Any State > Draw transition). " +
             "Leave empty to use the trigger only.")]
    public string drawStateName = "Draw";
    [Tooltip("Optional Animator Bool, true while the weapon has nothing loaded (empty magazine, no arrow nocked). " +
             "Use it to pick the empty version of the Fire / Idle animation. Ignored if the Animator has no such parameter.")]
    public string emptyBool = "Empty";
    [Tooltip("Optional. Draw state played instead of 'Draw State Name' when the weapon is empty (no arrow, empty chamber). " +
             "Leave empty to always use the normal draw.")]
    public string drawEmptyStateName = "";
    public string reloadTrigger = "Reload";
    [Tooltip("Played on every shot / swing / throw.")]
    public string fireTrigger = "Fire";
    [Tooltip("State TAGS set on the Draw and Reload states in the Animator. " +
             "The weapon is busy (can't fire) while the animator is in a state with these tags.")]
    public string drawTag = "Draw";
    public string drawEmptyTag = "Draw_Empty";
    public string reloadTag = "Reload";

    /// <summary>The stats asset of this weapon (each subclass has its own typed 'data' field).</summary>
    public abstract WeaponData BaseData { get; }

    // ---- Set by the player later ----
    /// <summary>Set this from your movement script. Moving uses the "moving" spread.</summary>
    public bool IsMoving { get; set; }
    /// <summary>Read this from your movement script to slow the player with heavier weapons.</summary>
    public float MovementSpeedMultiplier => BaseData != null ? BaseData.movementSpeedMultiplier : 1f;

    // ---- Runtime state (read these from your HUD) ----
    /// <summary>Rounds in the magazine (firearms only).</summary>
    public int AmmoInMagazine { get; protected set; }
    /// <summary>Spare rounds (firearms) or items left (projectile weapons).</summary>
    public int ReserveAmmo { get; protected set; }
    public bool IsReloading { get; protected set; }
    public bool IsDrawing { get; private set; }
    /// <summary>True while a draw or reload is in progress. You can't attack then.</summary>
    public virtual bool IsBusy => IsDrawing || IsReloading;

    // ---- Inventory slot (synced, late joiners get it too) ----
    public NetworkVariable<int> slotIndex = new NetworkVariable<int>(-1);

    public override void OnNetworkSpawn()
    {
        slotIndex.OnValueChanged += OnSlotChanged;
        RegisterWithOwner();
    }

    public override void OnNetworkDespawn()
    {
        slotIndex.OnValueChanged -= OnSlotChanged;
    }

    private void OnSlotChanged(int oldValue, int newValue) => RegisterWithOwner();

    // On clients the parent can arrive after the spawn, so try again when it does
    public override void OnNetworkObjectParentChanged(NetworkObject parentNetworkObject) => RegisterWithOwner();

    private void RegisterWithOwner()
    {
        if (slotIndex.Value < 0) return;
        var manager = GetComponentInParent<WeaponManager>(true);
        if (manager != null) manager.RegisterWeapon(this, slotIndex.Value);
    }

    public event Action OnAmmoChanged;
    public event Action OnFired;
    public event Action OnReloadStarted;
    public event Action OnReloadFinished;
    /// <summary>Hit info, and whether the thing hit was an IDamageable.
    /// Firearms: fires on the server/host. Melee: fires on the attacking player's machine.</summary>
    public event Action<RaycastHit, bool> OnHit;

    protected void RaiseAmmoChanged() => OnAmmoChanged?.Invoke();
    protected void RaiseFired() => OnFired?.Invoke();
    protected void RaiseReloadStarted() => OnReloadStarted?.Invoke();
    protected void RaiseReloadFinished() => OnReloadFinished?.Invoke();
    protected void RaiseHit(RaycastHit hit, bool wasDamageable) => OnHit?.Invoke(hit, wasDamageable);

    protected readonly RaycastHit[] hitBuffer = new RaycastHit[32];
    protected static readonly IComparer<RaycastHit> DistanceComparer =
        Comparer<RaycastHit>.Create((a, b) => a.distance.CompareTo(b.distance));

    /// <summary>True on the host/server, and also when running without networking (e.g. testing a lone scene).</summary>
    protected bool RunsOnServer => !IsSpawned || IsServer;

    // ---- Perks do dono da arma ----
    // A arma só é ligada ao jogador depois de nascer, por isso o Awake ainda não os encontra:
    // o WeaponManager chama SetOwnerPerks, e em último caso procura nos pais.
    private PlayerPerks ownerPerks;
    protected PlayerPerks OwnerPerks =>
        ownerPerks != null ? ownerPerks : (ownerPerks = GetComponentInParent<PlayerPerks>(true));

    public void SetOwnerPerks(PlayerPerks perks) => ownerPerks = perks;

    // Cooldowns do jogador dono da arma. Sem WeaponManager (arma solta numa cena de teste) usa uns só desta arma.
    private WeaponManager ownerManager;
    private CombatCooldowns looseCooldowns;
    protected CombatCooldowns Cooldowns
    {
        get
        {
            if (ownerManager == null) ownerManager = GetComponentInParent<WeaponManager>(true);
            return ownerManager != null ? ownerManager.Cooldowns : (looseCooldowns ??= new CombatCooldowns());
        }
    }

    // ---------------------------------------------------------------- Lifecycle
    private int effectiveHitMask;
    /// <summary>hitMask without 'Ignore Raycast' and without the layers in alwaysIgnoreLayers. Use this for every cast.</summary>
    protected int HitMaskValue => effectiveHitMask;

    private int ComputeHitMask()
    {
        int mask = hitMask.value & Physics.DefaultRaycastLayers; // removes the Ignore Raycast layer
        if (alwaysIgnoreLayers != null)
        {
            foreach (string layerName in alwaysIgnoreLayers)
            {
                if (string.IsNullOrEmpty(layerName)) continue;
                int layer = LayerMask.NameToLayer(layerName);
                if (layer >= 0) mask &= ~(1 << layer);
            }
        }
        int playerBlocker = LayerMask.NameToLayer("PlayerBlocker");
        if (playerBlocker >= 0) mask &= ~(1 << playerBlocker);
        
        return mask;
    }

    protected virtual void Awake()
    {
        effectiveHitMask = ComputeHitMask();

        if (aimOrigin == null && Camera.main != null)
            aimOrigin = Camera.main.transform;

        SetupAnimator();

        ResetAmmo();
    }

    protected virtual void OnEnable()
    {
        ResetState();
        StartCoroutine(DrawRoutine()); // equipping plays the draw animation
    }

    protected virtual void OnDisable()
    {
        // Unequipping cancels draw / reload / burst / swing
        StopAllCoroutines();
        IsDrawing = false;
        IsReloading = false;
        ResetState();
        ResetAnimatorTriggers();

        // Cut any sound still playing (gunshot tail, reload, draw...) when switching away
        if (audioSource != null) audioSource.Stop();
    }

    private void Update()
    {
        if (BaseData == null || aimOrigin == null) return;
        if (IsSpawned && !IsOwner) return; // only the owning player controls this weapon
        if (PerkMenu.IsOpen || PauseMenu.IsOpen || ChatBox.IsTyping) // menu de perks / menu ESC / chat aberto: nada de disparar
        {
            OnInputBlocked();
            return;
        }
        SyncEmptyParameter();

        var keyboard = Keyboard.current;
        if (shoveEnabled && keyboard != null && keyboard[shoveKey].wasPressedThisFrame && !IsBusy
            && Time.time >= Cooldowns.nextShoveTime)
        {
            DoShove();
            return;
        }

        Tick();
    }

    // ---------------------------------------------------------------- Empurrão
    private static readonly Collider[] shoveBuffer = new Collider[64];
    private readonly HashSet<ZombieAI> shoveFound = new HashSet<ZombieAI>();

    /// <summary>No dono: encontra os zombies à frente (como este jogador os vê) e pede ao servidor para os empurrar.</summary>
    private void DoShove()
    {
        Cooldowns.nextShoveTime = Time.time + shoveCooldown;
        if (audioSource != null && shoveSound != null) audioSource.PlayOneShot(shoveSound);

        int shoveId = ++Cooldowns.shoveCounter;
        Vector3 origin = aimOrigin.position;
        Vector3 forward = aimOrigin.forward; forward.y = 0f;

        shoveFound.Clear();
        int count = Physics.OverlapSphereNonAlloc(origin, shoveRange, shoveBuffer, Physics.AllLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            ZombieAI ai = shoveBuffer[i].GetComponentInParent<ZombieAI>();
            if (ai == null || shoveFound.Contains(ai)) continue;

            Vector3 to = ai.transform.position - origin; to.y = 0f;
            if (to.sqrMagnitude > 0.0001f && Vector3.Angle(forward, to) > shoveAngle * 0.5f) continue;
            shoveFound.Add(ai);
        }

        foreach (ZombieAI ai in shoveFound)
        {
            if (RunsOnServer) ServerShove(ai, shoveId);
            else if (ai.IsSpawned) ShoveServerRpc(ai.NetworkObject, shoveId);
        }
    }

    [Rpc(SendTo.Server)]
    private void ShoveServerRpc(NetworkObjectReference zombieRef, int shoveId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
        if (!zombieRef.TryGet(out NetworkObject zombieObj)) return;

        ZombieAI ai = zombieObj.GetComponent<ZombieAI>();
        if (ai != null) ServerShove(ai, shoveId);
    }

    private void ServerShove(ZombieAI ai, int shoveId)
    {
        // Cada empurrão pode apanhar vários zombies, mas não há empurrões mais depressa do que o cooldown (com folga)
        CombatCooldowns cd = Cooldowns;
        if (shoveId != cd.serverShoveId)
        {
            if (shoveId < cd.serverShoveId || Time.time < cd.serverNextShoveTime) return;
            cd.serverShoveId = shoveId;
            cd.serverNextShoveTime = Time.time + shoveCooldown * 0.5f;
            cd.serverShoveTargets = 0;
        }
        if (++cd.serverShoveTargets > 8) return;

        Vector3 away = ai.transform.position - AttackerPosition; away.y = 0f;
        if (away.magnitude > shoveRange + 3f) return; // folga para o atraso da rede

        ai.ServerStun(shoveStun, away.sqrMagnitude > 0.0001f ? away.normalized * shovePushDistance : Vector3.zero);
    }

    /// <summary>True while nothing is loaded. Drives the Animator's Empty bool and the empty draw animation.</summary>
    protected virtual bool IsEmptyForAnimation => false;

    private bool emptyParamChecked, hasEmptyParam;

    private void SyncEmptyParameter()
    {
        if (animator == null || string.IsNullOrEmpty(emptyBool)) return;

        if (!emptyParamChecked)
        {
            emptyParamChecked = true;
            foreach (AnimatorControllerParameter p in animator.parameters)
                if (p.name == emptyBool && p.type == AnimatorControllerParameterType.Bool) { hasEmptyParam = true; break; }
        }

        if (hasEmptyParam) animator.SetBool(emptyBool, IsEmptyForAnimation);
    }

    /// <summary>Per-frame logic (input, spread, recoil...) implemented by each weapon type.</summary>
    protected abstract void Tick();

    /// <summary>
    /// Chamado no dono, em cada frame, enquanto um menu ou o chat está aberto (o Tick não corre). Serve para as
    /// subclasses largarem o que dependia de um botão carregado, porque não vão ver o botão a ser largado.
    /// </summary>
    protected virtual void OnInputBlocked() { }

    /// <summary>Called when equipped and unequipped, so subclasses can clear their own flags.</summary>
    protected virtual void ResetState() { }

    protected virtual void SetupAnimator()
    {
        if (animator == null)
            animator = GetComponentInChildren<Animator>();

        if (animator == null)
        {
            Debug.LogError($"{name}: Could not find the model Animator!", this);
            return;
        }
    }

    public virtual void ResetAmmo() { }

    /// <summary>Call from ammo pickups / wall buys. Returns true if any ammo was added.</summary>
    public virtual bool AddAmmo(int amount) { return false; }

    /// <summary>
    /// Dá munição de reserva igual a esta fração do máximo de reserva (0.2 = 20%). Usado no fim de cada ronda.
    /// Devolve true se alguma munição foi adicionada. Armas corpo-a-corpo não têm munição.
    /// </summary>
    public virtual bool AddReserveAmmoFraction(float fraction) { return false; }

    public virtual bool CanEquip => true;
    public virtual bool WantsToUnequip => false;

    /// <summary>Text for the ammo HUD: "30 / 150" for guns, the item count for throwables, empty for melee.</summary>
    public virtual string GetAmmoText() => AmmoInMagazine + " / " + ReserveAmmo;

    /// <summary>
    /// Camera kick (degrees) to apply this frame, then cleared. x = pitch UP, y = yaw to the RIGHT.
    /// Only firearms have recoil; the player's look script should call this every frame.
    /// </summary>
    public virtual Vector2 ConsumeRecoil() => Vector2.zero;

    // ---------------------------------------------------------------- Animation helpers
    protected void SetTrigger(string trigger)
    {
        if (animator != null && animator.isActiveAndEnabled && !string.IsNullOrEmpty(trigger))
            animator.SetTrigger(trigger);
    }

    protected virtual void ResetAnimatorTriggers()
    {
        if (animator == null) return;
        ResetTriggerIfExists(drawTrigger);
        ResetTriggerIfExists(reloadTrigger);
        ResetTriggerIfExists(fireTrigger);
    }

    private System.Collections.Generic.HashSet<string> animatorParameters;

    /// <summary>ResetTrigger sem o aviso "Parameter does not exist" quando o Animator não tem esse parametro.</summary>
    protected void ResetTriggerIfExists(string trigger)
    {
        if (animator == null || string.IsNullOrEmpty(trigger)) return;

        if (animatorParameters == null)
        {
            animatorParameters = new System.Collections.Generic.HashSet<string>();
            foreach (var p in animator.parameters) animatorParameters.Add(p.name);
        }

        if (animatorParameters.Contains(trigger)) animator.ResetTrigger(trigger);
    }

    /// <summary>True if the animator is in (or transitioning into) a state with this tag.</summary>
    private bool AnimatorInTag(string tag)
    {
        if (animator == null || string.IsNullOrEmpty(tag)) return false;
        if (animator.GetCurrentAnimatorStateInfo(0).IsTag(tag)) return true;
        return animator.IsInTransition(0) && animator.GetNextAnimatorStateInfo(0).IsTag(tag);
    }

    /// <summary>
    /// Waits until the animation tagged 'tag' has started and then finished.
    /// If the animator never enters it (trigger/tag not set up), logs a warning and waits 'fallbackSeconds' instead.
    /// </summary>
    protected IEnumerator WaitForAnimation(string tag, float fallbackSeconds, Action onStarted = null)
    {
        if (animator == null)
        {
            onStarted?.Invoke();
            if (fallbackSeconds > 0f) yield return new WaitForSeconds(fallbackSeconds);
            yield break;
        }

        float waited = 0f;
        while (!AnimatorInTag(tag))
        {
            waited += Time.deltaTime;
            if (waited > 1.5f) // generous: the previous animation (e.g. a long fire anim) may still be finishing
            {
                Debug.LogWarning($"{name}: animator never entered a state tagged '{tag}'. " +
                                 "Check the trigger name, the transition and the state's Tag.", this);
                onStarted?.Invoke();
                if (fallbackSeconds > 0f) yield return new WaitForSeconds(fallbackSeconds);
                yield break;
            }
            yield return null;
        }

        onStarted?.Invoke(); // the animation has really started now
        while (AnimatorInTag(tag))
            yield return null;
    }

    /// <summary>Plays the draw animation and sound again, e.g. after throwing a grenade to grab the next one.</summary>
    protected void PlayDraw()
    {
        if (!isActiveAndEnabled || IsDrawing) return;
        StartCoroutine(DrawRoutine());
    }

    private void PlayDrawAnimation()
    {
        if (animator == null) return;

        SyncEmptyParameter(); // make sure the Empty bool is right before the draw starts

        // An empty weapon (no arrow, empty chamber) uses its own draw animation if one is set
        string stateName = IsEmptyForAnimation && !string.IsNullOrEmpty(drawEmptyStateName)
            ? drawEmptyStateName
            : drawStateName;

        // Jumping straight to the Draw state always restarts it, whatever state the animator is in
        if (!string.IsNullOrEmpty(stateName))
        {
            int stateHash = Animator.StringToHash(stateName);
            if (animator.HasState(0, stateHash))
            {
                animator.Play(stateHash, 0, 0f);
                return;
            }
            Debug.LogWarning($"{name}: the Animator has no state called '{stateName}'. Using the '{drawTrigger}' trigger instead.", this);
        }

        SetTrigger(drawTrigger);
    }

    private IEnumerator DrawRoutine()
    {
        IsDrawing = true;

        // Wait a frame: weapons that are switched off straight after spawning never make a sound
        yield return null;
        PlaySound(BaseData != null ? BaseData.drawSound : null);

        if (animator != null)
        {
            ResetAnimatorTriggers();
            PlayDrawAnimation();

            if (IsEmptyForAnimation && !string.IsNullOrEmpty(drawEmptyStateName))
                yield return WaitForAnimation(drawEmptyTag, 0f);
            else
                yield return WaitForAnimation(drawTag, 0f);
        }
        IsDrawing = false;
    }

    // ---------------------------------------------------------------- Validação de hits reportados (servidor)
    // Os clientes decidem os seus próprios hits e o servidor só valida. O ritmo é controlado por um "balde de
    // fichas": cada ação gasta uma ficha e as fichas voltam ao ritmo da arma. A folga (burst) absorve RPCs que
    // chegam juntos depois de um pico de latência, sem rejeitar golpes ou tiros legítimos.
    private float serverActionTokens = -1f;
    private float serverTokensUpdatedAt;

    /// <summary>Só no servidor. True se o dono da arma pode fazer mais uma ação (golpe, tiro) agora.</summary>
    protected bool ServerAllowAction(float minInterval, int burst = 4)
    {
        minInterval = Mathf.Max(0.01f, minInterval);
        float now = Time.time;
        if (serverActionTokens < 0f) { serverActionTokens = burst; serverTokensUpdatedAt = now; }

        serverActionTokens = Mathf.Min(burst, serverActionTokens + (now - serverTokensUpdatedAt) / minInterval);
        serverTokensUpdatedAt = now;

        if (serverActionTokens < 1f) return false;
        serverActionTokens -= 1f;
        return true;
    }

    /// <summary>Posição do jogador dono da arma, para as verificações de distância do servidor.</summary>
    protected Vector3 AttackerPosition => ignoreRoot != null ? ignoreRoot.position : transform.position;

    /// <summary>NetworkObject do alvo, ou null se o alvo não estiver na rede (só existe de verdade no servidor).</summary>
    protected static NetworkObject FindNetworkObject(IDamageable target)
    {
        var component = target as Component;
        NetworkObject netObj = component != null ? component.GetComponentInParent<NetworkObject>() : null;
        return netObj != null && netObj.IsSpawned ? netObj : null;
    }

    private static readonly List<Collider> colliderLookup = new List<Collider>();

    /// <summary>Colliders não viajam pela rede: encontra-o pelo nome dentro do alvo.</summary>
    protected static Collider FindColliderByName(NetworkObject netObj, string colliderName)
    {
        if (netObj == null || string.IsNullOrEmpty(colliderName)) return null;
        netObj.GetComponentsInChildren(false, colliderLookup);
        foreach (Collider c in colliderLookup)
            if (c.name == colliderName) return c;
        return null;
    }

    /// <summary>Resolve o alvo de um hit reportado por um cliente.</summary>
    protected static IDamageable ResolveReportedTarget(NetworkObject netObj, string colliderName, out Collider col)
    {
        col = FindColliderByName(netObj, colliderName);
        return col != null ? FindDamageable(col) : netObj.GetComponentInChildren<IDamageable>();
    }

    // ---------------------------------------------------------------- Hit helpers
    public static IDamageable FindDamageable(Collider col)
    {
        return col != null ? col.GetComponentInParent<IDamageable>() : null;
    }

    protected bool IsIgnored(Collider col)
    {
        return ignoreRoot != null && col.transform.IsChildOf(ignoreRoot);
    }

    /// <summary>Closest hit of a ray (or sphere cast if radius > 0) that isn't the player.</summary>
    protected bool TryGetHit(Vector3 origin, Vector3 dir, float range, float radius, out RaycastHit best)
    {
        int count = radius > 0f
            ? Physics.SphereCastNonAlloc(origin, radius, dir, hitBuffer, range, HitMaskValue, QueryTriggerInteraction.Ignore)
            : Physics.RaycastNonAlloc(origin, dir, hitBuffer, range, HitMaskValue, QueryTriggerInteraction.Ignore);

        Array.Sort(hitBuffer, 0, count, DistanceComparer);

        for (int i = 0; i < count; i++)
        {
            RaycastHit h = hitBuffer[i];
            if (IsIgnored(h.collider)) continue;
            if (h.distance <= 0f && radius > 0f) continue; // sphere started inside something
            best = h;
            return true;
        }

        best = default;
        return false;
    }

    protected void DealDamage(IDamageable target, RaycastHit hit, Vector3 dir, float damage, DamageType type)
    {
        DealDamage(target, hit.point, hit.collider, dir, damage, type);
    }

    /// <summary>Same as above, for hits reported over the network (there is no RaycastHit on the server).</summary>
    protected void DealDamage(IDamageable target, Vector3 point, Collider collider, Vector3 dir, float damage, DamageType type)
    {
        target.TakeDamage(new DamageInfo
        {
            damage = damage,
            point = point,
            direction = dir,
            force = dir * BaseData.impactForce,
            collider = collider,
            source = this,
            type = type
        });
    }

    protected static float ComputeFalloff(float distance, float range, float falloffStart, float damageAtMaxRange)
    {
        if (distance <= falloffStart || range <= falloffStart) return 1f;
        float t = Mathf.Clamp01((distance - falloffStart) / (range - falloffStart));
        return Mathf.Lerp(1f, damageAtMaxRange, t);
    }

    protected static Vector3 ApplySpread(Quaternion rotation, float degrees)
    {
        Vector3 forward = rotation * Vector3.forward;
        if (degrees <= 0f) return forward;
        Vector2 r = UnityEngine.Random.insideUnitCircle * Mathf.Tan(degrees * Mathf.Deg2Rad);
        return (forward + (rotation * Vector3.right) * r.x + (rotation * Vector3.up) * r.y).normalized;
    }

    protected void DebugLine(Vector3 from, Vector3 to, Color color, float duration = 0.5f)
    {
        if (drawDebugRays) Debug.DrawLine(from, to, color, duration);
    }
    private AudioClip[] soundTable;
    private AudioClip[] SoundTable
    {
        get
        {
            if (soundTable == null && BaseData != null)
                soundTable = BaseData.GetType()
                    .GetFields(BindingFlags.Public | BindingFlags.Instance)
                    .Where(f => f.FieldType == typeof(AudioClip))
                    .OrderBy(f => f.Name)
                    .Select(f => (AudioClip)f.GetValue(BaseData))
                    .ToArray();
            return soundTable;
        }
    }

    protected void PlaySound(AudioClip clip)
    {
        if (clip == null) return;

        if (IsSpawned && !IsOwner) return;

        if (audioSource != null) audioSource.PlayOneShot(clip);

        if (IsSpawned)
        {
            int index = Array.IndexOf(SoundTable, clip);
            if (index >= 0) PlaySoundRpc((byte)index);
        }
    }

     [Rpc(SendTo.NotOwner)]
    private void PlaySoundRpc(byte index)
    {
        var table = SoundTable;
        if (audioSource == null || table == null || index >= table.Length || table[index] == null) return;

        // Another player's gun: 3D sound, quieter the farther away it is
        audioSource.spatialBlend = 1f;
        audioSource.rolloffMode = AudioRolloffMode.Logarithmic;
        audioSource.minDistance = 5f;
        audioSource.maxDistance = 100f;

        audioSource.PlayOneShot(table[index]);
    }
}