using System;
using System.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Launches a physical projectile: bow, spear, grenade... Stats come from a ProjectileData asset.
/// The projectile itself (flight, sticking, bouncing, explosion) is handled by the Projectile script
/// on the prefab assigned in the data.
///
/// ReserveAmmo is the number of items you have left (arrows, grenades, spears).
/// </summary>
public class WeaponProjectile : Weapon
{
    [Header("Projectile weapon")]
    public ProjectileData data;
    [Tooltip("Optional. Where the projectile spawns (a hand, the bow...). Falls back to the camera.")]
    public Transform launchPoint;

    public override WeaponData BaseData => data;

    private float nextFireTime;
    private bool isThrowing;

    protected override void ResetState()
    {
        isThrowing = false;
        // Trocar de arma a meio de esticar o arco não pode deixar o Animator parado
        if (animator != null) animator.speed = 1f;
        if (audioSource != null) audioSource.UnPause();
    }

    // With 'Requires Reload' one item is "loaded" (AmmoInMagazine, 0 or 1) and the rest are in ReserveAmmo.
    // Without it (grenades, spears) everything is in ReserveAmmo.
    private int TotalAmmo => ReserveAmmo + AmmoInMagazine;

    /// <summary>Max items you can carry: data.maxAmmo x the Max Reserve Ammo perk (Ovos Moles) of the owner.</summary>
    private int MaxAmmo
    {
        get
        {
            if (data == null) return 0;
            float mult = OwnerPerks != null ? OwnerPerks.MaxReserveAmmoMultiplier : 1f;
            return Mathf.RoundToInt(data.maxAmmo * mult);
        }
    }
    private bool HasShot => data.requiresReload ? AmmoInMagazine > 0 : ReserveAmmo > 0;

    protected override bool IsEmptyForAnimation => data != null && !HasShot;

    public override void ResetAmmo()
    {
        if (data == null) return;

        if (data.requiresReload)
        {
            AmmoInMagazine = Mathf.Min(1, data.startingAmmo); // starts with an arrow nocked
            ReserveAmmo = data.startingAmmo - AmmoInMagazine;
        }
        else
        {
            AmmoInMagazine = 0;
            ReserveAmmo = data.startingAmmo;
        }
        RaiseAmmoChanged();
    }

    /// <summary>Adds items (arrows, grenades...). Returns true if any was added.</summary>
    public override bool AddAmmo(int amount)
    {
        if (TotalAmmo >= MaxAmmo) return false;
        ReserveAmmo = Mathf.Min(MaxAmmo - AmmoInMagazine, ReserveAmmo + amount);
        RaiseAmmoChanged();
        return true;
    }

    /// <summary>Adds a fraction (0.2 = 20%) of maxAmmo, at least 1 item. Used by the round-end ammo bonus.</summary>
    public override bool AddReserveAmmoFraction(float fraction)
    {
        if (TotalAmmo >= MaxAmmo) return false;
        int add = Mathf.Max(1, Mathf.RoundToInt(MaxAmmo * fraction));
        ReserveAmmo = Mathf.Min(MaxAmmo - AmmoInMagazine, ReserveAmmo + add);
        RaiseAmmoChanged();
        return true;
    }

    /// <summary>True if this weapon takes projectiles with this ammo key and has room for another one.</summary>
    public bool AcceptsAmmo(int ammoKey) =>
        data != null && data.retrieveProjectiles && data.AmmoKey == ammoKey && TotalAmmo < MaxAmmo;

    public override string GetAmmoText() => data != null && data.requiresReload
        ? AmmoInMagazine + " / " + ReserveAmmo
        : ReserveAmmo.ToString();

    /// <summary>With 'Can Equip When Empty' unticked (grenades, spears) you can't pull the weapon out with 0 left.</summary>
    public override bool CanEquip => data == null || data.canEquipWhenEmpty || TotalAmmo > 0;

    // A used-up grenade/spear is put away, but not in the middle of the throw
    public override bool WantsToUnequip => !CanEquip && !isThrowing && Time.time >= nextFireTime;

    protected override void Tick()
    {
        var mouse = Mouse.current;
        if (mouse == null) return;

        // Nock the next arrow automatically: after a shot, after equipping an empty weapon, or after picking up ammo
        if (data.requiresReload && !IsBusy && !isThrowing && AmmoInMagazine <= 0
            && ReserveAmmo > 0 && Time.time >= nextFireTime)
        {
            StartCoroutine(ReloadRoutine());
            return;
        }

        if (IsBusy || isThrowing) return;
        if (!mouse.leftButton.wasPressedThisFrame) return;
        if (Time.time < nextFireTime || !HasShot) return;

        StartCoroutine(data.holdToDraw ? BowDrawRoutine() : ThrowRoutine());
    }

    // ---------------------------------------------------------------- Segurar para esticar (arco)
    /// <summary>
    /// Segurar estica o arco; largar dispara. A animação de disparo corre até ao momento de largar
    /// (releaseDelay) e fica parada aí enquanto o botão estiver carregado. A força (velocidade e dano)
    /// é a fração esticada. Largar abaixo de minDrawFraction cancela e volta a levantar o arco.
    /// Ficar muito tempo esticado aumenta a dispersão (cansaço).
    /// </summary>
    private IEnumerator BowDrawRoutine()
    {
        isThrowing = true;

        SetTrigger(fireTrigger);
        PlaySound(data.attackSound);

        float fullDraw = Mathf.Max(0.01f, data.releaseDelay);
        float start = Time.time;
        bool frozen = false;

        while (true)
        {
            var mouse = Mouse.current;
            if (mouse == null || !mouse.leftButton.isPressed) break;

            // Totalmente esticado: congela a animação no ponto de largar
            if (!frozen && Time.time - start >= fullDraw)
            {
                frozen = true;
                if (animator != null) animator.speed = 0f;
                if (audioSource != null) audioSource.Pause();   // o som da corda espera pelo largar
            }
            yield return null;
        }

        float heldFor = Time.time - start;
        float power = Mathf.Clamp01(heldFor / fullDraw);

        if (power < data.minDrawFraction || !HasShot)
        {
            // Pouco esticado: não dispara, levanta o arco outra vez (a flecha continua carregada)
            if (animator != null) animator.speed = 1f;
            if (audioSource != null) audioSource.Stop();
            PlayDraw();
            nextFireTime = Time.time + data.cooldown;
            isThrowing = false;
            yield break;
        }

        // Largou antes do fim: salta a animação para o momento de largar, para a corda soltar já
        if (!frozen) JumpAnimationToRelease(fullDraw);
        if (animator != null) animator.speed = 1f;
        if (frozen && audioSource != null) audioSource.UnPause();

        float fatigue = Mathf.Max(0f, heldFor - fullDraw - data.steadyHoldTime);
        float extraSpread = Mathf.Min(data.maxFatigueSpread, fatigue * data.fatigueSpreadPerSecond);

        if (data.requiresReload) AmmoInMagazine--;
        else ReserveAmmo--;
        Launch(power, extraSpread);
        RaiseFired();
        RaiseAmmoChanged();

        nextFireTime = Time.time + data.cooldown;
        if (data.cooldown > 0f)
            yield return new WaitForSeconds(data.cooldown);

        isThrowing = false;
    }

    private void JumpAnimationToRelease(float releaseSeconds)
    {
        if (animator == null || animator.IsInTransition(0)) return;

        AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
        if (state.length <= 0.01f) return;

        animator.Play(state.fullPathHash, 0, Mathf.Clamp01(releaseSeconds / state.length));
    }

    private IEnumerator ReloadRoutine()
    {
        IsReloading = true;
        RaiseReloadStarted();

        SetTrigger(reloadTrigger);
        yield return WaitForAnimation(reloadTag, data.reloadTime, () => PlaySound(data.reloadSound));

        // The arrow only counts as loaded once the animation has finished. Putting the weapon away mid-reload
        // stops this routine, so you come back to an empty weapon that reloads again: no skipping the reload.
        if (ReserveAmmo > 0)
        {
            ReserveAmmo--;
            AmmoInMagazine = 1;
            RaiseAmmoChanged();
        }

        IsReloading = false;
        RaiseReloadFinished();
    }

    private IEnumerator ThrowRoutine()
    {
        isThrowing = true;
        nextFireTime = Time.time + data.cooldown;

        SetTrigger(fireTrigger);
        PlaySound(data.attackSound);

        // Wait for the release moment of the animation
        if (data.releaseDelay > 0f)
            yield return new WaitForSeconds(data.releaseDelay);

        if (HasShot)
        {
            if (data.requiresReload) AmmoInMagazine--;
            else ReserveAmmo--;
            Launch();
            RaiseFired();
            RaiseAmmoChanged();
        }

        // Let the rest of the throw animation play (the cooldown is the length of the throw)
        float remaining = nextFireTime - Time.time;
        if (remaining > 0f)
            yield return new WaitForSeconds(remaining);

        // Grab a new grenade/spear: play the draw animation again (blocks throwing until it finishes)
        if (data.redrawAfterThrow && !data.requiresReload && ReserveAmmo > 0)
            PlayDraw();

        isThrowing = false;
    }

    // ---------------------------------------------------------------- Impact sounds
    /// <summary>Called by the projectile on the server. Plays the enemy / wall hit sound from the data on every machine.</summary>
    public void PlayImpactSound(bool enemy, Vector3 point)
    {
        if (IsSpawned) ImpactSoundRpc(enemy, point);
        else PlayImpactSoundLocal(enemy, point);
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ImpactSoundRpc(bool enemy, Vector3 point)
    {
        PlayImpactSoundLocal(enemy, point);
    }

    private void PlayImpactSoundLocal(bool enemy, Vector3 point)
    {
        AudioClip clip = enemy ? data.hitEnemySound : data.hitWallSound;
        if (clip != null) AudioSource.PlayClipAtPoint(clip, point);
    }

    /// <param name="power">Tensão do arco, de 0 a 1 (1 = força total; armas sem tensão usam sempre 1).</param>
    /// <param name="extraSpread">Dispersão extra em graus (cansaço de segurar o arco).</param>
    private void Launch(float power = 1f, float extraSpread = 0f)
    {
        // Angle upwards a bit (grenades), then add spread
        Quaternion rotation = aimOrigin.rotation * Quaternion.Euler(-data.launchUpAngle, 0f, 0f);
        Vector3 dir = ApplySpread(rotation, data.spread + extraSpread);
        Vector3 origin = launchPoint != null ? launchPoint.position : aimOrigin.position;

        if (RunsOnServer)
            ServerLaunch(origin, dir, power);
        else
            LaunchServerRpc(origin, dir, power);
    }

    [Rpc(SendTo.Server)]
    private void LaunchServerRpc(Vector3 origin, Vector3 dir, float power)
    {
        ServerLaunch(origin, dir, power);
    }

    private void ServerLaunch(Vector3 origin, Vector3 dir, float power = 1f)
    {
        if (data.projectilePrefab == null)
        {
            Debug.LogWarning($"{name}: ProjectileData '{data.name}' has no projectile prefab.", this);
            return;
        }

        GameObject go = Instantiate(data.projectilePrefab, origin, Quaternion.LookRotation(dir));

        Projectile projectile = go.GetComponent<Projectile>();
        if (projectile == null)
        {
            Debug.LogError($"Projectile prefab '{data.projectilePrefab.name}' has no Projectile script.", go);
            Destroy(go);
            return;
        }

        // Tensão do arco: entre o mínimo configurado e a força total
        float speedFactor = 1f, damageFactor = 1f;
        if (data.holdToDraw)
        {
            float t = Mathf.InverseLerp(data.minDrawFraction, 1f, Mathf.Clamp01(power));
            speedFactor = Mathf.Lerp(data.minDrawSpeedFactor, 1f, t);
            damageFactor = Mathf.Lerp(data.minDrawDamageFactor, 1f, t);
        }

        projectile.Launch(data, dir * data.projectileSpeed * speedFactor, ignoreRoot, this, HitMaskValue, damageFactor);

        // In multiplayer the projectile is spawned over the network so everyone sees it
        NetworkManager manager = NetworkManager.Singleton;
        if (manager != null && manager.IsListening && manager.IsServer)
        {
            if (go.TryGetComponent(out NetworkObject networkObject))
                networkObject.Spawn(true);
            else
                Debug.LogWarning($"Projectile prefab '{data.projectilePrefab.name}' has no NetworkObject, " +
                                 "so other players won't see it.", go);
        }
    }
}