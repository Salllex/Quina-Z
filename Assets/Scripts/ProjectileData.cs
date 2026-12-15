using UnityEngine;

public enum ExplosionTrigger { None, OnImpact, Fuse }

/// <summary>
/// Create via: Create > Weapons > Projectile Data
/// For things you throw or shoot as a physical object: spears, arrows, grenades...
///
/// Examples:
///   Spear   : speed 25, gravityScale 1, stickInSurfaces on, no explosion.
///   Grenade : speed 14, launchUpAngle 10, bounciness 0.4, explosionTrigger Fuse, fuseTime 3.
///   Impact grenade / rocket : explosionTrigger OnImpact.
/// </summary>
[CreateAssetMenu(fileName = "NewProjectile", menuName = "Weapons/Projectile Data")]
public class ProjectileData : WeaponData
{
    [Header("Projectile object")]
    [Tooltip("Prefab with the Projectile script (and the model). For multiplayer it also needs a NetworkObject + NetworkTransform and must be in the NetworkManager prefab list.")]
    public GameObject projectilePrefab;

    [Header("Flight")]
    public float projectileSpeed = 25f;
    [Tooltip("0 = flies straight, 1 = normal gravity.")]
    public float gravityScale = 1f;
    [Tooltip("Degrees the throw is angled upwards from the crosshair (useful for grenades).")]
    public float launchUpAngle = 0f;
    [Tooltip("Random spread in degrees.")]
    public float spread = 0f;
    [Tooltip("Seconds before the projectile removes itself.")]
    public float lifetime = 15f;
    [Tooltip("Point the model along its velocity (arrows, spears).")]
    public bool alignToVelocity = true;

    [Header("On hitting a surface")]
    [Tooltip("Stay stuck in walls/floors (spear, arrow). Ignored if bounciness is above 0.")]
    public bool stickInSurfaces = true;
    [Tooltip("Seconds a stuck projectile stays before disappearing.")]
    public float stuckLifetime = 20f;
    [Tooltip("0 = no bounce, 1 = perfect bounce (grenades ~0.4).")]
    [Range(0f, 1f)] public float bounciness = 0f;
    [Tooltip("Speed lost along the surface on each bounce.")]
    [Range(0f, 1f)] public float surfaceFriction = 0.3f;
    [Tooltip("Below this speed on a floor, the projectile stops moving.")]
    public float restSpeed = 0.6f;
    [Tooltip("Targets (zombies) the projectile can pass through after the first. 0 = stops at the first.")]
    public int pierceTargets = 0;

    [Tooltip("Arrows / spears that hit an enemy stay stuck in it and move with it (and drop to the floor if it disappears). " +
             "Untick to remove the projectile on hit. Ignored if bounciness is above 0 or it pierces.")]
    public bool stickInTargets = true;

    [Header("Rotation (projectiles that don't point along their flight, e.g. grenades)")]
    [Tooltip("Rotation added when thrown, in degrees (x, y, z relative to the throw direction).")]
    public Vector3 initialRotation = Vector3.zero;
    [Tooltip("Spin when thrown, in degrees per second around the projectile's own x, y, z axes.")]
    public Vector3 initialSpin = new Vector3(360f, 0f, 0f);
    [Tooltip("Random extra spin (+/-) added to each axis of the initial spin.")]
    public float spinRandomness = 120f;
    [Tooltip("How much a bounce makes it roll with the surface (0 = keeps its spin, 1 = spin matches the sliding speed).")]
    [Range(0f, 1f)] public float bounceSpinTransfer = 0.8f;
    [Tooltip("Random spin added on every bounce, in degrees per second.")]
    public float bounceSpinKick = 90f;
    [Tooltip("Fraction of spin lost per second in the air.")]
    public float spinDrag = 0.3f;
    public float maxSpinSpeed = 1080f;

    [Header("Retrieving (pick resting projectiles back up)")]
    [Tooltip("Resting projectiles of this weapon can be picked up by walking over them, if the player holds a weapon " +
             "that takes them as ammo (a weapon with this ticked and the same Ammo Type).")]
    public bool retrieveProjectiles = false;
    [Tooltip("Weapons with the same Ammo Type share projectiles (a bow and a crossbow both using 'Arrow'). " +
             "Leave empty to only pick up this asset's own projectiles.")]
    public string ammoType = "";
    public int AmmoKey => Animator.StringToHash(string.IsNullOrEmpty(ammoType) ? name : ammoType);

    [Header("Hit sounds (optional, played at the point of impact for everyone)")]
    [Tooltip("Played when the projectile hits an enemy (every enemy, if it pierces).")]
    public AudioClip hitEnemySound;
    [Tooltip("Played when the projectile hits a wall, floor or prop. A bouncing grenade plays it on every bounce.")]
    public AudioClip hitWallSound;
    [Tooltip("Impacts slower than this (meters per second) are silent, so a grenade settling on the floor doesn't rattle.")]
    public float minHitSoundSpeed = 1.5f;

    [Header("Explosion")]
    [Tooltip("None: no explosion. OnImpact: explodes on first contact. Fuse: explodes after 'fuseTime' seconds.")]
    public ExplosionTrigger explosionTrigger = ExplosionTrigger.None;
    public float fuseTime = 3f;
    public float explosionRadius = 5f;
    public float explosionDamage = 150f;
    [Tooltip("Damage multiplier at the edge of the radius (0 = nothing, 1 = same as the center).")]
    [Range(0f, 1f)] public float explosionDamageAtEdge = 0.2f;
    [Tooltip("Impulse pushing ragdolls away from the center.")]
    public float explosionForce = 20f;
    [Tooltip("Walls block the explosion.")]
    public bool explosionNeedsLineOfSight = true;

    [Header("Ammo & timing")]
    public int startingAmmo = 2;
    public int maxAmmo = 4;
    [Tooltip("Can this weapon be pulled out with 0 ammo? Tick for a bow (you still hold it with no arrows). " +
             "Untick for grenades: you can't equip one with none left, and it's put away after the last throw.")]
    public bool canEquipWhenEmpty = true;
    [Tooltip("Play the draw animation again after each throw, as if grabbing a new grenade/spear. " +
             "Untick for a bow that stays drawn.")]
    public bool redrawAfterThrow = true;
    [Tooltip("Delay between pressing attack and the projectile leaving (match your throw/release animation).")]
    public float releaseDelay = 0.25f;
    [Tooltip("Time after pressing attack before you can use it again (nocking an arrow, drawing a new grenade).")]
    public float cooldown = 1f;

    [Header("Segurar para esticar (arco)")]
    [Tooltip("Segurar o botão estica o arco e largar dispara. A animação de disparo pára no momento de largar " +
             "(Release Delay) e fica assim enquanto o botão estiver carregado. A força cresce até Release Delay.")]
    public bool holdToDraw = false;
    [Tooltip("Abaixo desta fração da tensão máxima, largar não dispara: o arco volta a ser levantado e a flecha fica.")]
    [Range(0f, 1f)] public float minDrawFraction = 0.3f;
    [Tooltip("Velocidade da flecha com a tensão mínima, em fração da velocidade total.")]
    [Range(0.05f, 1f)] public float minDrawSpeedFactor = 0.45f;
    [Tooltip("Dano com a tensão mínima, em fração do dano total.")]
    [Range(0f, 1f)] public float minDrawDamageFactor = 0.4f;
    [Tooltip("Segundos com o arco totalmente esticado antes de a mira começar a tremer (cansaço).")]
    public float steadyHoldTime = 2.5f;
    [Tooltip("Dispersão extra (graus) que o cansaço junta por cada segundo a mais.")]
    public float fatigueSpreadPerSecond = 0.6f;
    [Tooltip("Limite da dispersão extra por cansaço (graus).")]
    public float maxFatigueSpread = 2.5f;

    [Header("Reload between shots (crossbow, bow...)")]
    [Tooltip("After each shot the weapon is empty and nocks the next arrow with a Reload animation. Switching away " +
             "mid-reload cancels it: you come back to the empty weapon, which reloads again. " +
             "Replaces 'Redraw After Throw'. Leave off for grenades and spears.")]
    public bool requiresReload = false;
    [Tooltip("Reload duration, used when there's no Animator (with an Animator the animation length is used).")]
    public float reloadTime = 1.2f;
    public AudioClip reloadSound;
}