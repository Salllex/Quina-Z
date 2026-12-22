using UnityEngine;
using UnityEngine.InputSystem;
using Unity.Netcode;


// 2. Changed from MonoBehaviour to NetworkBehaviour
public class WeaponManager : NetworkBehaviour
{
    [Header("Setup")]
    public Transform weaponHolder;
    public Weapon[] startingWeapons;

    [Header("Munição de fim de ronda")]
    [Tooltip("Fração do máximo de reserva que cada arma recebe no fim de cada ronda (0.25 = 25%). O perk Alheira aumenta isto.")]
    [Range(0f, 1f)] public float roundEndAmmoPercent = 0.25f;

    [Header("Player References")]
    [SerializeField] private AudioSource playerAudioSource;
    [SerializeField] private Camera playerCamera;

    [Header("Viewmodel (optional)")]
    [Tooltip("Layer name for YOUR OWN weapon/arms (e.g. 'Viewmodel'), drawn by a separate viewmodel camera so they don't clip into walls. Leave empty to skip.")]
    public string viewmodelLayerName = "";

    [Header("Visto pelos outros jogadores")]
    [Tooltip("Desvio (no espaço da câmara) da arma+braços nos jogadores dos OUTROS, para os braços saírem dos ombros do corpo sem braços. Y negativo = mais abaixo, Z negativo = mais para trás.")]
    public Vector3 remoteViewmodelOffset = Vector3.zero;

    private AmmoHUD localAmmoHUD;
    // Using NetworkVariable so late-joiners instantly see the correct weapon
    public NetworkVariable<int> activeSlotIndex = new NetworkVariable<int>(0);
    private Weapon[] inventory = new Weapon[3];

    /// <summary>Cooldowns do empurrão e do parry. São do jogador, não da arma: trocar de arma não os repõe.</summary>
    public readonly CombatCooldowns Cooldowns = new CombatCooldowns();

    public void RefreshVisuals() => UpdateVisuals(activeSlotIndex.Value); 
    public int ActiveSlot => activeSlotIndex.Value;

    /// <summary>The weapon currently in hand (null if the slot is empty).</summary>
    public Weapon ActiveWeapon
    {
        get
        {
            int i = activeSlotIndex.Value;
            return i >= 0 && i < inventory.Length ? inventory[i] : null;
        }
    }

    public Weapon GetWeapon(int slot)
    {
        return slot >= 0 && slot < inventory.Length ? inventory[slot] : null;
    }

    private void Start()
    {
        activeSlotIndex.OnValueChanged += (oldValue, newValue) =>
        {
            UpdateVisuals(newValue);
        };
    }

    public override void OnNetworkSpawn()
    {
        // Não cria as armas já aqui: se forem criadas durante o spawn do jogador, o cliente que está a entrar
        // recebe-as duas vezes ("object with that NetworkObjectId is already in the spawned list").
        if (IsServer) StartCoroutine(GiveStartingWeaponsRoutine());

        if (IsOwner)
        {
            localAmmoHUD = FindAnyObjectByType<AmmoHUD>();
        }

        UpdateVisuals(activeSlotIndex.Value);
    }

    private System.Collections.IEnumerator GiveStartingWeaponsRoutine()
    {
        // Espera que o jogador (e o cliente que o recebe) acabem de ser criados
        yield return null;
        yield return null;

        for (int i = 0; i < startingWeapons.Length && i < 3; i++)
        {
            if (startingWeapons[i] != null)
                GiveWeapon(startingWeapons[i], i);
        }
    }

    private void Update()
    {
        if (!IsOwner) return;
        if (PerkMenu.IsOpen || PauseMenu.IsOpen || ChatBox.IsTyping) return; // 1/2/3 escolhem perks (ou nada com o menu ESC aberto), não armas

        var kb = Keyboard.current;
        if (kb == null) return;

        // Ask the server to swap weapons (weapons that can't be equipped right now, e.g. empty grenades, are skipped)
        if (kb.digit1Key.wasPressedThisFrame) TrySwap(0);
        if (kb.digit2Key.wasPressedThisFrame) TrySwap(1);
        if (kb.digit3Key.wasPressedThisFrame) TrySwap(2);

        // A used-up grenade / spear puts itself away and you go back to your previous weapon
        Weapon active = ActiveWeapon;
        if (active != null && active.WantsToUnequip && Time.time >= nextAutoSwapTime)
        {
            nextAutoSwapTime = Time.time + 0.5f; // don't spam requests while the swap is travelling to the server
            SwapToFallback();
        }
    }

    private int previousSlot = -1;
    private float nextAutoSwapTime;

    private void TrySwap(int slot)
    {
        if (slot < 0 || slot >= inventory.Length || slot == activeSlotIndex.Value) return;

        Weapon target = inventory[slot];
        // Ammo lives on the owner's copy of the weapon, so this check has to happen here, not on the server
        if (target == null || !target.CanEquip) return;

        previousSlot = activeSlotIndex.Value;
        RequestSwapServerRpc(slot);
    }

    private void SwapToFallback()
    {
        int current = activeSlotIndex.Value;

        // Previous weapon first, then any other weapon that can be equipped
        if (previousSlot >= 0 && previousSlot != current
            && inventory[previousSlot] != null && inventory[previousSlot].CanEquip)
        {
            TrySwap(previousSlot);
            return;
        }

        for (int i = 0; i < inventory.Length; i++)
        {
            if (i != current && inventory[i] != null && inventory[i].CanEquip)
            {
                TrySwap(i);
                return;
            }
        }
    }

    /// <summary>
    /// Hit de um projétil decidido no PC do atirador (ProjectileHitProbe). Passa por aqui, e não pela arma,
    /// porque o WeaponManager está sempre ativo: a arma pode já ter sido guardada quando a flecha acerta.
    /// </summary>
    [Rpc(SendTo.Server)]
    public void ReportProjectileHitRpc(NetworkObjectReference weaponRef, int launchId, NetworkObjectReference targetRef,
                                       string colliderName, Vector3 point, Vector3 dir, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return;
        if (!weaponRef.TryGet(out NetworkObject weaponObj)) return;

        WeaponProjectile weapon = weaponObj.GetComponent<WeaponProjectile>();
        if (weapon != null)
            weapon.ServerProjectileHit(rpcParams.Receive.SenderClientId, launchId, targetRef, colliderName, point, dir);
    }

    [Rpc(SendTo.Server)]
    private void RequestSwapServerRpc(int slotIndex)
    {
        if (inventory[slotIndex] != null)
        {
            // Changing this variable automatically updates everyone's screens
            activeSlotIndex.Value = slotIndex;
        }
    }

    private void UpdateVisuals(int index)
    {
        // Turn off all weapons first
        for (int i = 0; i < inventory.Length; i++)
        {
            if (inventory[i] != null)
            {
                inventory[i].gameObject.SetActive(false);
            }
        }

        // Turn on the requested weapon
        if (inventory[index] != null)
        {
            inventory[index].gameObject.SetActive(true);

            if (IsOwner && localAmmoHUD != null)
            {
                localAmmoHUD.SetWeapon(inventory[index]);
            }
        }
    }

    public void GiveWeapon(Weapon weaponPrefab, int slotIndex)
    {
        if (!IsServer) return;

        if (inventory[slotIndex] != null)
        {
            inventory[slotIndex].GetComponent<NetworkObject>().Despawn();
        }

        Weapon newWeapon = Instantiate(weaponPrefab, weaponHolder.position, weaponHolder.rotation);

        NetworkObject netObj = newWeapon.GetComponent<NetworkObject>();
        netObj.SpawnWithOwnership(OwnerClientId);
        netObj.TrySetParent(gameObject, false);

        newWeapon.slotIndex.Value = slotIndex;
    }

    /// <summary>Primeiro slot vazio, ou -1 se estiverem todos ocupados.</summary>
    public int FindEmptySlot()
    {
        for (int i = 0; i < inventory.Length; i++)
            if (inventory[i] == null) return i;
        return -1;
    }

    /// <summary>Slot onde o jogador já tem esta arma, ou -1 se não a tiver.</summary>
    public int FindOwnedSlot(Weapon weaponPrefab)
    {
        if (weaponPrefab == null || weaponPrefab.BaseData == null) return -1;

        for (int i = 0; i < inventory.Length; i++)
            if (inventory[i] != null && inventory[i].BaseData == weaponPrefab.BaseData) return i;
        return -1;
    }

    // A munição vive na cópia das armas do dono, por isso é ele que a recebe
    [Rpc(SendTo.Owner)]
    private void RefillAmmoRpc(int slot)
    {
        Weapon weapon = GetWeapon(slot);
        if (weapon != null) weapon.AddReserveAmmoFraction(1f); // enche a reserva
    }

    /// <summary>
    /// Dá uma arma apanhada. Se o jogador já a tiver, recebe munição. Senão vai para o primeiro slot livre; só se estiverem todos ocupados
    /// é que substitui a arma que o jogador tem na mão. Só no servidor.
    /// </summary>
    public void PickUpWeapon(Weapon weaponPrefab, bool equip = true)
    {
        if (!IsServer || weaponPrefab == null) return;

        int owned = FindOwnedSlot(weaponPrefab);
        if (owned >= 0)
        {
            RefillAmmoRpc(owned);
            if (equip) activeSlotIndex.Value = owned;
            return;
        }

        int slot = FindEmptySlot();
        if (slot < 0) slot = activeSlotIndex.Value;

        GiveWeapon(weaponPrefab, slot);

        if (equip) activeSlotIndex.Value = slot;
    }

    public void RegisterWeapon(Weapon newWeapon, int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= inventory.Length) return;
        if (inventory[slotIndex] == newWeapon) return; // already registered (spawn + parent change both call this)

        // Pass references from THIS player's prefab to the weapon
        newWeapon.aimOrigin = playerCamera != null
            ? playerCamera.transform
            : GetComponentInChildren<Camera>().transform;

        newWeapon.ignoreRoot = transform.root;
        newWeapon.audioSource = playerAudioSource;

        // Perks do jogador (carregador / munição de reserva) e munição inicial já com o bónus
        newWeapon.SetOwnerPerks(GetComponent<PlayerPerks>());
        newWeapon.ResetAmmo();

        // Own weapon goes on the viewmodel layer
        if (IsOwner && !string.IsNullOrEmpty(viewmodelLayerName))
        {
            int layer = LayerMask.NameToLayer(viewmodelLayerName);

            if (layer >= 0)
                SetLayerRecursive(newWeapon.transform, layer);
            else
                Debug.LogWarning(
                    $"Layer '{viewmodelLayerName}' doesn't exist. Create it in Project Settings > Tags and Layers.",
                    this);
        }

        inventory[slotIndex] = newWeapon;
        UpdateVisuals(activeSlotIndex.Value);
    }

    // ---------------------------------------------------------------- Munição de fim de ronda
    /// <summary>Chamado pelo ZombieSpawner no fim de cada ronda. Só no servidor.</summary>
    public void GiveRoundEndAmmo()
    {
        if (!IsServer) return;

        var perks = GetComponent<PlayerPerks>();
        float fraction = roundEndAmmoPercent * (perks != null ? perks.RoundEndAmmoMultiplier : 1f);
        GiveRoundEndAmmoRpc(Mathf.Clamp01(fraction));
    }

    // A munição vive na cópia das armas do dono, por isso é ele que a recebe
    [Rpc(SendTo.Owner)]
    private void GiveRoundEndAmmoRpc(float fraction)
    {
        for (int i = 0; i < inventory.Length; i++)
            if (inventory[i] != null) inventory[i].AddReserveAmmoFraction(fraction);
    }

    private static void SetLayerRecursive(Transform t, int layer)
    {
        t.gameObject.layer = layer;
        foreach (Transform child in t)
            SetLayerRecursive(child, layer);
    }

    private void LateUpdate()
    {
        if (inventory.Length > activeSlotIndex.Value && inventory[activeSlotIndex.Value] != null)
        {
            Weapon activeWeapon = inventory[activeSlotIndex.Value];
            if (activeWeapon.gameObject.activeSelf)
            {
                Vector3 offset = IsOwner ? Vector3.zero : weaponHolder.rotation * remoteViewmodelOffset;
                activeWeapon.transform.position = weaponHolder.position + offset;
                activeWeapon.transform.rotation = weaponHolder.rotation;
            }
        }
    }
}