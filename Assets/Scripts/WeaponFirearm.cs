using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Hitscan gun: pistols, rifles, shotguns... Stats come from a FirearmData asset.
///
/// Recoil: the camera kick is exposed through ConsumeRecoil(). The player's look script must call it
/// every frame and add the result to the view (x = degrees UP, y = degrees to the RIGHT).
/// </summary>
public class WeaponFirearm : Weapon
{
    [Header("Firearm")]
    public FirearmData data;
    [Tooltip("Animator triggers used by single shell reloads: one per shell inserted, and one when finished.")]
    public string reloadShellTrigger = "ReloadShell";
    public string reloadEndTrigger = "ReloadEnd";
    [Tooltip("Bolt action: trigger and state TAG of the bolt cycling animation.")]
    public string cycleTrigger = "Cycle";
    public string cycleTag = "Cycle";
    [Tooltip("Single shell reload: optional State TAGS on the reload START and END states in the Animator. When set, the script waits " +
             "for those animations to start and play through (the state doesn't need an exit transition of its own) instead of using " +
             "the fixed times in the FirearmData (shellReloadStartTime / shellReloadEndTime). Leave empty to keep using the fixed times.")]
    public string reloadStartTag = "";
    public string reloadEndTag = "";

    public override WeaponData BaseData => data;

    /// <summary>Bolt action only: a round is in the chamber and the gun can fire. (AmmoInMagazine includes the chambered round.)</summary>
    public bool Chambered { get; private set; }
    public bool IsCycling { get; private set; }

    // Cycling counts as busy: no firing and no reloading while the bolt moves
    public override bool IsBusy => base.IsBusy || IsCycling;

    public float CurrentSpread { get; private set; }
    public int SpareMagazines => MagazineSize <= 0
        ? 0 : Mathf.CeilToInt((float)ReserveAmmo / MagazineSize);

    /// <summary>
    /// Real magazine size: data.magazineSize plus the Magazine Size perk (Manjerico de Viana) of the owner.
    /// Each perk level adds the percentage bonus of the base size, but never less than +1 round per level
    /// (so small magazines, like a 2-shell shotgun, still gain a round every level).
    /// Use this instead of data.magazineSize everywhere in this script.
    /// </summary>
    public int MagazineSize
    {
        get
        {
            if (data == null) return 0;
            var perks = OwnerPerks;
            if (perks == null) return data.magazineSize;

            int level = perks.GetLevel(PerkType.MagazineSize);
            if (level <= 0) return data.magazineSize;

            int percentBonus = Mathf.RoundToInt(data.magazineSize * perks.GetBonus(PerkType.MagazineSize));
            return data.magazineSize + Mathf.Max(level, percentBonus);
        }
    }

    private const int MaxWallPasses = 8;

    private float nextFireTime;
    private bool isBursting;
    private float bloom;
    private float movementBlend; // 0 = stationary accuracy, 1 = moving accuracy
    private Coroutine reloadRoutine;

    private Vector2 pendingRecoil;      // kick not yet applied by the player's look script
    private Vector2 accumulatedRecoil;  // total kick since the last recovery, used to return the view
    private float lastShotTime;

    private bool isShotPending;
    private Coroutine delayedFireRoutine;
    private Coroutine autoReloadRoutine;
    private Coroutine cycleRoutine;
    private Coroutine autoCycleRoutine;
    private bool isClosingBolt; // a cancelled shell reload is still closing the bolt

    // Where a single shell reload is: opening (Start), inserting shells (Loop), finishing (End)
    private enum ShellPhase { None, Start, Loop, End }
    private ShellPhase shellPhase;
    private bool interruptRequested; // fire was pressed during the shell loop: end the reload after the current shell

    private readonly HashSet<IDamageable> hitThisShot = new HashSet<IDamageable>();

    // Rede: cada disparo (com todos os chumbos) tem um id; o servidor limita os hits por disparo
    private int shotCounter;
    private int serverShotId = -1;
    private int serverHitsThisShot;

    [Header("Rede (validação no host)")]
    [Tooltip("Metros de folga na verificação de distância do host (o host vê o atirador e o alvo com atraso).")]
    public float serverRangeSlack = 5f;

    // ---------------------------------------------------------------- Lifecycle / ammo
    protected override void OnDisable()
    {
        base.OnDisable();
        CancelDelayedFire();
    }

    // Drives the Animator "Empty" bool and the empty draw animation.
    // Bolt action: nothing in the chamber (even with rounds in the magazine). Other guns: empty magazine.
    protected override bool IsEmptyForAnimation =>
        data != null && data.requiresCycling ? !Chambered : AmmoInMagazine <= 0;

    protected override void ResetState()
    {
        isBursting = false;
        reloadRoutine = null;
        autoReloadRoutine = null;
        cycleRoutine = null;
        autoCycleRoutine = null;
        isClosingBolt = false;
        shellPhase = ShellPhase.None;
        interruptRequested = false;
        IsCycling = false; // putting the weapon away cancels a cycle: Chambered stays false until one finishes
    }

    protected override void ResetAnimatorTriggers()
    {
        base.ResetAnimatorTriggers();
        if (animator == null) return;
        ResetTriggerIfExists(reloadShellTrigger);
        ResetTriggerIfExists(reloadEndTrigger);
        ResetTriggerIfExists(cycleTrigger);
    }

    /// <summary>
    /// Max reserve ammo (bullets outside the magazine) = Spare Magazines x Magazine Size of the FirearmData,
    /// multiplied by the Max Reserve Ammo perk (Ovos Moles) of the weapon's owner.
    /// Everything that needs "the max reserve" uses this.
    /// </summary>
    public int MaxReserveAmmo
    {
        get
        {
            if (data == null) return 0;
            int baseMax = data.spareMagazines * data.magazineSize;
            float mult = OwnerPerks != null ? OwnerPerks.MaxReserveAmmoMultiplier : 1f;
            return Mathf.RoundToInt(baseMax * mult);
        }
    }

    public override void ResetAmmo()
    {
        if (data == null) return;
        Chambered = true; // starts loaded and ready
        AmmoInMagazine = MagazineSize;
        ReserveAmmo = MaxReserveAmmo;
        RaiseAmmoChanged();
    }

    /// <summary>Adds full magazines of spare ammo. Returns true if any was added.</summary>
    public override bool AddAmmo(int magazines)
    {
        int max = MaxReserveAmmo;
        if (ReserveAmmo >= max) return false;
        ReserveAmmo = Mathf.Min(max, ReserveAmmo + magazines * data.magazineSize);
        RaiseAmmoChanged();
        return true;
    }

    /// <summary>
    /// Round-end ammo bonus: adds 'fraction' (0.25 = 25%) of the CURRENT max reserve, capped at the max reserve.
    /// The max reserve itself never changes here, only how much of it is refilled.
    /// </summary>
    public override bool AddReserveAmmoFraction(float fraction)
    {
        if (data == null || MagazineSize <= 0) return false;
        int max = MaxReserveAmmo;
        if (ReserveAmmo >= max) return false;
        int add = Mathf.Max(1, Mathf.RoundToInt(max * fraction));
        ReserveAmmo = Mathf.Min(max, ReserveAmmo + add);
        RaiseAmmoChanged();
        return true;
    }

    // ---------------------------------------------------------------- Per-frame
    protected override void Tick()
    {
        UpdateSpread();
        UpdateRecoil();

        var mouse = Mouse.current;
        var keyboard = Keyboard.current;
        if (mouse == null) return;

        if (keyboard != null && keyboard.rKey.wasPressedThisFrame)
            TryReload();

        bool wantsFire = data.fireMode == FireMode.FullAuto
            ? mouse.leftButton.isPressed
            : mouse.leftButton.wasPressedThisFrame;

        if (IsReloading)
        {
            // Firing can interrupt the shell loop. Not the opening (the Animator can only go to the end from the loop),
            // and not the closing of a bolt action. A normal gun may fire during the end animation.
            bool interruptiblePhase = shellPhase == ShellPhase.Loop
                                      || (shellPhase == ShellPhase.End && !data.requiresCycling);
            bool canInterrupt = data.reloadMode == ReloadMode.SingleShell
                                && data.canFireInterruptReload && AmmoInMagazine > 0 && !isClosingBolt
                                && interruptiblePhase;
            if (wantsFire && canInterrupt)
            {
                if (data.interruptAfterCurrentShell && shellPhase == ShellPhase.Loop)
                {
                    interruptRequested = true; // the reload routine ends after the current shell, then fires
                    return;
                }
                CancelReload();
            }
            else return;
        }

        if (IsBusy) return; // drawing

        if (wantsFire) TryFire();
    }

    // ---------------------------------------------------------------- Accuracy
    private void UpdateSpread()
    {
        // Accuracy gets worse and recovers at different speeds
        float blendTime = IsMoving ? data.spreadWorsenTime : data.spreadRecoverTime;
        float step = Time.deltaTime / Mathf.Max(0.01f, blendTime);
        movementBlend = Mathf.MoveTowards(movementBlend, IsMoving ? 1f : 0f, step);

        bloom = Mathf.Max(0f, bloom - data.bloomRecovery * Time.deltaTime);

        CurrentSpread = Mathf.Lerp(data.spreadStationary, data.spreadMoving, movementBlend) + bloom;
    }

    // ---------------------------------------------------------------- Recoil
    private void ApplyRecoil()
    {
        Vector2 kick = new Vector2(
            UnityEngine.Random.Range(data.recoilPitchMin, data.recoilPitchMax),
            UnityEngine.Random.Range(data.recoilYawMin, data.recoilYawMax));

        pendingRecoil += kick;
        accumulatedRecoil += kick;
        lastShotTime = Time.time;
    }

    private void UpdateRecoil()
    {
        if (accumulatedRecoil == Vector2.zero) return;
        if (Time.time - lastShotTime < data.recoilRecoveryDelay) return;

        // Bring the view back towards where it was before the burst of fire
        Vector2 next = Vector2.MoveTowards(accumulatedRecoil, Vector2.zero, data.recoilRecoverySpeed * Time.deltaTime);
        pendingRecoil += next - accumulatedRecoil;
        accumulatedRecoil = next;
    }

    /// <summary>
    /// Returns the camera movement (degrees) to apply this frame and clears it.
    /// x = pitch UP (positive looks up), y = yaw to the RIGHT. Call once per frame from the look script.
    /// </summary>
    public override Vector2 ConsumeRecoil()
    {
        Vector2 r = pendingRecoil;
        pendingRecoil = Vector2.zero;
        return r;
    }

    // ---------------------------------------------------------------- Firing
    private void TryFire()
    {
        if (isBursting || isShotPending || Time.time < nextFireTime) return;

        // Bolt action, nothing chambered: pulling the trigger works the bolt (if there is a round to load)
        if (data.requiresCycling && !Chambered && AmmoInMagazine > 0)
        {
            TryCycle();
            return;
        }

        if (AmmoInMagazine <= 0)
        {
            PlaySound(data.emptySound);
            nextFireTime = Time.time + 0.25f;
            AutoReloadIfEmpty(false);
            return;
        }

        // Start the fire-rate cooldown when the trigger is accepted.
        nextFireTime = Time.time + data.SecondsBetweenShots;

        if (data.fireMode == FireMode.Burst)
        {
            StartCoroutine(BurstRoutine());
        }
        else
        {
            if (data.useFireDelay && data.fireDelay > 0f)
                delayedFireRoutine = StartCoroutine(DelayedFireRoutine());
            else
                FireShot();

            // Reload only after the shot has actually fired.
            if (!data.useFireDelay || data.fireDelay <= 0f)
                AutoReloadIfEmpty();
        }
    }

    private IEnumerator DelayedFireRoutine()
    {
        isShotPending = true;

        // Play the animation immediately, but delay the actual bullet.
        SetTrigger(fireTrigger);

        yield return new WaitForSeconds(data.fireDelay);

        if (isActiveAndEnabled && !IsReloading && !IsDrawing && AmmoInMagazine > 0)
        {
            FireShot(false); // the animation is already playing
            AutoReloadIfEmpty();
        }

        isShotPending = false;

        isShotPending = false;
        delayedFireRoutine = null;
    }

    private void CancelDelayedFire()
    {
        if (delayedFireRoutine != null)
        {
            StopCoroutine(delayedFireRoutine);
            delayedFireRoutine = null;
        }

        isShotPending = false;
    }

    private IEnumerator BurstRoutine()
    {
        isBursting = true;
        for (int i = 0; i < data.burstCount; i++)
        {
            FireShot();

            if (AmmoInMagazine <= 0) break;

            if (i < data.burstCount - 1)
                yield return new WaitForSeconds(data.SecondsBetweenShots);
        }
        nextFireTime = Time.time + data.burstCooldown;
        isBursting = false;

        AutoReloadIfEmpty();
    }

    /// <param name="afterShot">True when called right after firing: the reload then waits for the fire animation.</param>
    private void AutoReloadIfEmpty(bool afterShot = true)
    {
        if (!data.autoReload || AmmoInMagazine > 0) return;

        if (!afterShot || data.lastShotReloadDelay <= 0f)
        {
            TryReload();
            return;
        }

        if (autoReloadRoutine == null)
            autoReloadRoutine = StartCoroutine(AutoReloadAfterLastShotRoutine());
    }

    private IEnumerator AutoReloadAfterLastShotRoutine()
    {
        // Starting the reload resets the animator triggers. Doing that in the same frame as the shot
        // wipes the Fire trigger before the animator sees it, so the last round never plays its fire animation.
        yield return new WaitForSeconds(data.lastShotReloadDelay);

        autoReloadRoutine = null;
        if (AmmoInMagazine <= 0) TryReload();
    }

    /// <param name="playAnimation">False for delayed shots: their fire animation already started when the trigger was pressed.</param>
    private void FireShot(bool playAnimation = true)
    {
        AmmoInMagazine--;
        if (data.requiresCycling) Chambered = false; // the fired round has to be replaced by cycling the bolt

        int shotId = ++shotCounter;
        for (int i = 0; i < Mathf.Max(1, data.pellets); i++)
            FireRay(CurrentSpread, shotId);

        // Every shot makes the next one less accurate (bloom) and kicks the view (recoil)
        bloom = Mathf.Min(data.maxBloom, bloom + data.bloomPerShot);
        ApplyRecoil();

        if (playAnimation) SetTrigger(fireTrigger);
        PlaySound(data.attackSound);
        RaiseFired();
        RaiseAmmoChanged();

        // Bolt action: work the bolt after the shot, if there is a round left (an empty magazine reloads instead)
        if (data.requiresCycling && data.autoCycleAfterShot && AmmoInMagazine > 0 && autoCycleRoutine == null)
            autoCycleRoutine = StartCoroutine(AutoCycleAfterShotRoutine());
    }

    private void FireRay(float spreadDegrees, int shotId)
    {
        Vector3 origin = aimOrigin.position;
        Vector3 dir = ApplySpread(aimOrigin.rotation, spreadDegrees);
        DebugLine(origin, origin + dir * data.range, Color.yellow); // where this shot is aimed (drawn on your machine)

        // Autoridade no cliente: a bala é calculada contra o mundo que ESTE jogador vê; os hits vão para o host validar
        LocalFire(origin, dir, shotId);
    }

    /// <summary>Envia um hit ao servidor (ou aplica-o já, se este PC for o servidor).</summary>
    private void ReportBulletHit(IDamageable target, RaycastHit hit, Vector3 dir, float damage, int shotId)
    {
        if (RunsOnServer)
        {
            ServerApplyBulletHit(target, hit.collider, hit.point, dir, damage, shotId);
            return;
        }

        NetworkObject netObj = FindNetworkObject(target);
        if (netObj == null) return; // alvos fora da rede só existem de verdade no servidor

        BulletHitServerRpc(netObj, hit.collider != null ? hit.collider.name : "", hit.point, dir, damage, shotId);
    }

    [Rpc(SendTo.Server)]
    private void BulletHitServerRpc(NetworkObjectReference targetRef, string colliderName, Vector3 point, Vector3 dir,
                                    float damage, int shotId, RpcParams rpcParams = default)
    {
        if (rpcParams.Receive.SenderClientId != OwnerClientId) return; // só o dono da arma
        if (!targetRef.TryGet(out NetworkObject netObj)) return;          // alvo já desapareceu

        IDamageable target = ResolveReportedTarget(netObj, colliderName, out Collider col);
        if (target == null) return;

        ServerApplyBulletHit(target, col, point, dir.normalized, damage, shotId);
    }

    private void ServerApplyBulletHit(IDamageable target, Collider col, Vector3 point, Vector3 dir, float damage, int shotId)
    {
        if (data == null) return;

        // Novo disparo: ritmo máximo da arma, com folga para o jitter da rede
        if (shotId != serverShotId)
        {
            if (shotId < serverShotId) return;
            if (!ServerAllowAction(data.SecondsBetweenShots * 0.8f, 6)) return;

            serverShotId = shotId;
            serverHitsThisShot = 0;
        }

        // Um disparo não pode acertar em mais alvos do que os chumbos x penetrações permitem
        int maxHits = Mathf.Max(1, data.pellets) * (data.maxTargetPenetrations + 1);
        if (++serverHitsThisShot > maxHits) return;

        if (Vector3.Distance(AttackerPosition, point) > data.range + serverRangeSlack) return;

        // O dano já vem com queda por distância e perdas por penetração; nunca pode passar do dano base
        damage = Mathf.Clamp(damage, 0f, data.damage);
        DealDamage(target, point, col, dir, damage, DamageType.Bullet);
    }

    // Corre nos outros jogadores: põe o buraco de bala na parede (o atirador já o pôs)
    [Rpc(SendTo.NotOwner)]
    private void BulletHoleFxRpc(Vector3 point, Vector3 normal)
    {
        BulletHoles.Spawn(point, normal);
    }

    [Header("Buracos de bala")]
    [Tooltip("Escreve na Console o nome do objeto onde cada buraco é criado (ou recusado). Útil para descobrir em que objeto aparece um buraco a flutuar.")]
    public bool debugBulletHoles = false;

    private void SpawnBulletHole(RaycastHit hit)
    {
        // Só em superfícies fixas: em zombies, camelos, cadáveres e objetos com física o buraco ficava
        // parado no ar quando o objeto se mexia ou desaparecia.
        bool fixedSurface = IsFixedSurface(hit.collider);
        if (debugBulletHoles)
            Debug.Log($"[BulletHole] {(fixedSurface ? "criado em" : "recusado em")} '{hit.collider.name}' (layer {LayerMask.LayerToName(hit.collider.gameObject.layer)}, rigidbody: {hit.collider.attachedRigidbody != null})", hit.collider);
        if (!fixedSurface) return;

        BulletHoles.Spawn(hit.point, hit.normal);                // o atirador vê logo
        if (IsSpawned) BulletHoleFxRpc(hit.point, hit.normal);   // e os outros jogadores também
    }

    /// <summary>False para tudo o que se mexe ou pode desaparecer: física, zombies, camelos, cadáveres.</summary>
    private static bool IsFixedSurface(Collider col)
    {
        if (col == null) return false;
        if (col.attachedRigidbody != null) return false;            // ragdolls, cadáveres, caixas com física
        if (col.GetComponentInParent<ZombieAI>() != null) return false; // qualquer collider de um zombie/camelo vivo
        return true;
    }

    /// <summary>
    /// One bullet, on the shooter's machine. Walks along the ray hit by hit: reports targets to the server
    /// (losing some damage for each one passed), and tries to go through walls using the data's penetration settings.
    /// </summary>
    private void LocalFire(Vector3 origin, Vector3 dir, int shotId)
    {
        hitThisShot.Clear();
        float travelled = 0f;      // distance from the muzzle so far
        float damageScale = 1f;    // reduced by every wall / target passed
        int targetsHit = 0;

        // Each pass is one ray. After passing a wall we start a new ray from the far side of it.
        for (int pass = 0; pass < MaxWallPasses; pass++)
        {
            float remaining = data.range - travelled;
            if (remaining <= 0f || damageScale <= 0f) return;

            int count = Physics.RaycastNonAlloc(origin, dir, hitBuffer, remaining, HitMaskValue, QueryTriggerInteraction.Ignore);
            Array.Sort(hitBuffer, 0, count, DistanceComparer);

            bool passedWall = false;

            for (int i = 0; i < count && !passedWall; i++)
            {
                RaycastHit hit = hitBuffer[i];
                if (IsIgnored(hit.collider)) continue;
                DebugLine(origin, hit.point, Color.red); // how far the bullet really got

                float distance = travelled + hit.distance;
                IDamageable target = FindDamageable(hit.collider);

                if (target != null)
                {
                    // A target has many colliders (bones): only the first one the bullet touches counts
                    if (!hitThisShot.Add(target)) continue;

                    float falloff = ComputeFalloff(distance, data.range, data.falloffStartDistance, data.damageAtMaxRange);
                    ReportBulletHit(target, hit, dir, data.damage * falloff * damageScale, shotId);
                    RaiseHit(hit, true);

                    if (targetsHit >= data.maxTargetPenetrations) return; // bullet stops here
                    targetsHit++;
                    damageScale *= data.targetDamageRetained;
                    continue;
                }

                // Solid, non-damageable surface
                RaiseHit(hit, false);
                SpawnBulletHole(hit);   // buraco de bala (novo)

                if (!TryPassWall(hit, dir, out Vector3 exitPoint, out float thickness)) return;

                DebugLine(hit.point, exitPoint, Color.green); // the part inside the wall
                damageScale *= data.wallDamageRetained;
                travelled = distance + thickness + 0.01f;
                origin = exitPoint + dir * 0.01f;
                passedWall = true;
            }

            if (!passedWall) return; // nothing left to hit
        }
    }

    /// <summary>
    /// Checks whether the bullet can go through the wall that was hit, and where it comes out.
    /// Works by casting back from beyond the wall at the same collider to find the far surface.
    /// </summary>
    private bool TryPassWall(RaycastHit hit, Vector3 dir, out Vector3 exitPoint, out float thickness)
    {
        exitPoint = hit.point;
        thickness = 0f;

        if (data.maxWallThickness <= 0f) return false;
        if ((data.penetrableLayers.value & (1 << hit.collider.gameObject.layer)) == 0) return false;

        Vector3 far = hit.point + dir * data.maxWallThickness;
        Ray back = new Ray(far, -dir);

        // No hit = the far side is further than maxWallThickness, so the wall is too thick
        if (!hit.collider.Raycast(back, out RaycastHit exit, data.maxWallThickness)) return false;

        exitPoint = exit.point;
        thickness = Vector3.Distance(hit.point, exit.point);
        return true;
    }

    // ---------------------------------------------------------------- Bolt action cycling
    /// <summary>Starts cycling the bolt. Not possible while drawing, reloading or already cycling, or with an empty magazine.</summary>
    private bool TryCycle()
    {
        if (!data.requiresCycling || Chambered || IsBusy || isBursting || AmmoInMagazine <= 0) return false;

        cycleRoutine = StartCoroutine(CycleRoutine());
        return true;
    }

    private IEnumerator CycleRoutine()
    {
        IsCycling = true;

        SetTrigger(cycleTrigger);
        yield return WaitForAnimation(cycleTag, data.cycleTime, () => PlaySound(data.cycleSound));

        // The round only counts as chambered once the animation has finished. Putting the weapon away mid-cycle
        // stops this routine, so you come back to an unchambered rifle: no skipping the cycle.
        Chambered = true;
        IsCycling = false;
        cycleRoutine = null;
        RaiseAmmoChanged();
    }

    /// <summary>
    /// Bolt action: a reload right after a shot waits until the fire animation has had time to play (the same time the
    /// automatic cycle waits). Otherwise the reload trigger is sent while the Animator is still busy with the Fire
    /// animation, so the reload start begins late while the script's start timer is already running, and the shell
    /// loop gets triggered too early. The automatic cycle is blocked meanwhile, because a reload is in progress.
    /// </summary>
    private IEnumerator WaitForFireAnimation()
    {
        if (!data.requiresCycling) yield break;

        float wait = data.cycleDelayAfterShot - (Time.time - lastShotTime);
        if (wait > 0f) yield return new WaitForSeconds(wait);

        // The Fire animation can be longer than that delay (the automatic reload after the last round starts after
        // 'lastShotReloadDelay'). If the reload trigger is sent while Fire is still playing, the reload start only begins
        // once Fire ends, but its timer is already running. So also wait until the Animator has finished its current
        // one-shot animation. Only right after a shot, and for at most a second.
        if (animator == null || Time.time - lastShotTime > 1.5f) yield break;

        float waited = 0f;
        while (waited < 1f)
        {
            AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);
            bool playingOneShot = animator.IsInTransition(0) || (!state.loop && state.normalizedTime < 1f);
            if (!playingOneShot) break;

            waited += Time.deltaTime;
            yield return null;
        }
    }

    private IEnumerator AutoCycleAfterShotRoutine()
    {
        // Same reason as the last-shot reload delay: starting the cycle in the same frame as the shot would
        // replace the Fire animation before it is seen
        yield return new WaitForSeconds(data.cycleDelayAfterShot);

        autoCycleRoutine = null;
        if (isActiveAndEnabled && !isShotPending && !IsReloading) TryCycle();
    }

    // ---------------------------------------------------------------- Reload
    public bool TryReload()
    {
        if (IsBusy || isBursting) return false;

        if (AmmoInMagazine >= MagazineSize || ReserveAmmo <= 0) return false;

        reloadRoutine = StartCoroutine(data.reloadMode == ReloadMode.SingleShell
            ? ShellReloadRoutine()
            : MagazineReloadRoutine());
        return true;
    }

    private IEnumerator MagazineReloadRoutine()
    {
        IsReloading = true;
        RaiseReloadStarted();

        yield return WaitForFireAnimation();

        // Bolt action: the reload animation opens the bolt, loads the clip and closes it again
        if (data.requiresCycling) Chambered = false;

        ResetAnimatorTriggers();
        SetTrigger(reloadTrigger);
        // With an Animator the animation decides the duration; otherwise reloadTime is used
        yield return WaitForAnimation(reloadTag, data.reloadTime, () => PlaySound(data.reloadSound));

        int needed = MagazineSize - AmmoInMagazine;
        int taken = Mathf.Min(needed, ReserveAmmo);
        AmmoInMagazine += taken;
        ReserveAmmo -= taken;

        // The bolt is closed again at the end of the animation, so a round is chambered: no cycling needed
        if (data.requiresCycling && AmmoInMagazine > 0) Chambered = true;

        IsReloading = false;
        reloadRoutine = null;
        RaiseReloadFinished();
        RaiseAmmoChanged();
    }

    private IEnumerator ShellReloadRoutine()
    {
        IsReloading = true;
        RaiseReloadStarted();

        shellPhase = ShellPhase.Start;

        yield return WaitForFireAnimation();

        // Bolt action: the reload start opens the bolt
        if (data.requiresCycling) Chambered = false;

        ResetAnimatorTriggers();
        SetTrigger(reloadTrigger);
        // Start sound (falls back to the general reload sound). With a start tag it plays when the animation really starts.
        yield return WaitStage(reloadStartTag, data.shellReloadStartTime,
            () => PlaySound(data.shellReloadStartSound != null ? data.shellReloadStartSound : data.reloadSound));

        shellPhase = ShellPhase.Loop;

        // One shell at a time, until full or out of spare ammo. Pressing fire ends the loop after the shell being
        // inserted: that also means the loop animation is always reached (at least one shell goes in), so the
        // Animator is never asked to go to the end from the opening.
        bool firstShell = true;
        while (AmmoInMagazine < MagazineSize && ReserveAmmo > 0 && (firstShell || !interruptRequested))
        {
            firstShell = false;

            SetTrigger(reloadShellTrigger);
            PlaySound(data.shellInsertSound); // one per shell
            yield return new WaitForSeconds(data.shellInsertTime);

            AmmoInMagazine++;
            ReserveAmmo--;
            RaiseAmmoChanged();
        }

        shellPhase = ShellPhase.End;

        // A normal gun that was interrupted skips the end animation and goes straight to firing.
        // (Sending the end trigger together with the fire trigger would replay the end animation afterwards.)
        bool skipEnd = interruptRequested && !data.requiresCycling;

        // Bolt action: the reload end closes the bolt, which chambers a round. Set as the end animation starts,
        // so the Animator's Empty bool is already false when that animation exits to the idle.
        if (data.requiresCycling && AmmoInMagazine > 0) Chambered = true;

        if (!skipEnd)
        {
            SetTrigger(reloadEndTrigger);
            yield return WaitStage(reloadEndTag, data.shellReloadEndTime, () => PlaySound(data.shellReloadEndSound));
        }

        shellPhase = ShellPhase.None;
        IsReloading = false;
        reloadRoutine = null;
        RaiseReloadFinished();

        // The press that interrupted the reload fires now
        if (interruptRequested)
        {
            interruptRequested = false;
            TryFire();
        }
    }

    /// <summary>
    /// Waits for a reload stage (start / end) to finish. With a state tag set, it waits for that animation to really end;
    /// without one it waits the fixed time from the FirearmData. 'onStarted' runs when the stage begins
    /// (when the animation really starts if there is a tag, otherwise immediately).
    /// </summary>
    private IEnumerator WaitStage(string tag, float fixedSeconds, Action onStarted = null)
    {
        if (string.IsNullOrEmpty(tag))
        {
            onStarted?.Invoke();
            yield return new WaitForSeconds(fixedSeconds);
        }
        else
        {
            yield return WaitForStateFinished(tag, fixedSeconds, onStarted);
        }
    }

    private bool InTaggedState(string tag)
    {
        if (animator.GetCurrentAnimatorStateInfo(0).IsTag(tag)) return true;
        return animator.IsInTransition(0) && animator.GetNextAnimatorStateInfo(0).IsTag(tag);
    }

    /// <summary>
    /// Waits for the Animator to enter the state with this tag, then until that state has played through once.
    /// Unlike WaitForAnimation it does not wait for the state to be left: the reload start only leaves its state when the
    /// script sends the next trigger, so waiting for it to exit would never end.
    /// </summary>
    private IEnumerator WaitForStateFinished(string tag, float fallbackSeconds, Action onStarted)
    {
        if (animator == null)
        {
            onStarted?.Invoke();
            if (fallbackSeconds > 0f) yield return new WaitForSeconds(fallbackSeconds);
            yield break;
        }

        // 1. The Animator may still be finishing another animation (e.g. Fire) before it enters this state
        float waited = 0f;
        while (!InTaggedState(tag))
        {
            waited += Time.deltaTime;
            if (waited > 1.5f)
            {
                Debug.LogWarning($"{name}: animator never entered a state tagged '{tag}'. " +
                                 "Check the trigger name, the transition and the state's Tag.", this);
                onStarted?.Invoke();
                if (fallbackSeconds > 0f) yield return new WaitForSeconds(fallbackSeconds);
                yield break;
            }
            yield return null;
        }

        onStarted?.Invoke(); // the animation really started now

        // 2. Until it has played to its end (or the Animator moved on by itself)
        while (true)
        {
            AnimatorStateInfo state = animator.GetCurrentAnimatorStateInfo(0);

            if (state.IsTag(tag))
            {
                if (state.normalizedTime >= 1f) yield break;
            }
            else if (!(animator.IsInTransition(0) && animator.GetNextAnimatorStateInfo(0).IsTag(tag)))
            {
                yield break;
            }

            yield return null;
        }
    }

    /// <summary>Stops a single shell reload early (the shells already inserted stay loaded).</summary>
    private void CancelReload()
    {
        if (isClosingBolt) return;

        interruptRequested = false;
        if (reloadRoutine != null) StopCoroutine(reloadRoutine);
        reloadRoutine = null;

        // Only ask for the end animation if it hasn't been started yet (sending it again would replay it)
        if (shellPhase != ShellPhase.End)
        {
            SetTrigger(reloadEndTrigger);
            PlaySound(data.shellReloadEndSound);
        }

        if (data.requiresCycling && AmmoInMagazine > 0)
        {
            // Bolt action: the bolt has to close first (that chambers a round), then you can fire
            Chambered = true;
            shellPhase = ShellPhase.End;
            reloadRoutine = StartCoroutine(CloseBoltRoutine());
            return;
        }

        shellPhase = ShellPhase.None;
        IsReloading = false;
        RaiseReloadFinished();
        RaiseAmmoChanged();
    }

    private IEnumerator CloseBoltRoutine()
    {
        isClosingBolt = true; // still counts as reloading, so you can't fire until the bolt is closed
        yield return WaitStage(reloadEndTag, data.shellReloadEndTime);

        isClosingBolt = false;
        shellPhase = ShellPhase.None;
        IsReloading = false;
        reloadRoutine = null;
        RaiseReloadFinished();
        RaiseAmmoChanged();
    }
}