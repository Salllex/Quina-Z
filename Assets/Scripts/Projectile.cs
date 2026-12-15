using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Put this on the projectile prefab (spear, arrow, grenade model). Motion is simulated on the server only:
/// it sweeps a small sphere along the flight path so fast projectiles never skip through walls.
///
/// Multiplayer prefab setup: add a NetworkObject and a NetworkTransform (server authoritative),
/// and register the prefab in the NetworkManager's prefab list.
/// Without networking it just works as a normal object.
///
/// Rede (autoridade no cliente): quando quem dispara é um cliente, o projétil do servidor atravessa os alvos
/// (OwnerReportsTargets). Quem decide em que alvo acertou é o atirador, com um ProjectileHitProbe local que
/// simula o mesmo voo contra o que ele vê. O servidor recebe o hit e chama ServerForceTargetHit, que faz
/// o mesmo que um impacto normal (dano, espetar no alvo, explodir, atravessar).
/// </summary>
public class Projectile : NetworkBehaviour
{
    [Header("Effects (optional)")]
    [Tooltip("Spawned on every client when the projectile explodes (particles + sound).")]
    public GameObject explosionEffect;
    public float explosionEffectLifetime = 5f;
    [Tooltip("Raio de explosao para o qual o prefab do efeito foi desenhado. O efeito e escalado por explosionRadius / este valor, " +
             "por isso explosoes com raio maior (holygrenade, spear_explosive) ficam com um efeito maior.")]
    public float effectReferenceRadius = 4f;

    [Header("Collision")]
    [Tooltip("Radius (world units) of the sphere that sweeps along the flight path and bounces off things. " +
             "Shown as a magenta wire sphere while Debug is on. Right-click this component > 'Fit collision sphere to model' to set it automatically.")]
    public float collisionRadius = 0.1f;
    [Tooltip("Center of the collision sphere relative to this object. Move it if the model's pivot isn't in the middle.")]
    public Vector3 collisionCenter = Vector3.zero;

    [Header("Sticking & pickup")]
    [Tooltip("How far a stuck arrow / spear sinks into the surface or enemy, in meters.")]
    public float embedDepth = 0.1f;
    [Tooltip("Players this close can pick the projectile up (only if the weapon's ProjectileData allows retrieving).")]
    public float retrieveRadius = 1.75f;

    [Header("Debug")]
    [Tooltip("Draw the flight path (cyan), impact points (yellow) and the explosion (red sphere, green lines to targets hit, " +
             "gray lines to targets shielded by a wall). Drawn on the host. Visible in the Scene view, " +
             "and in the Game view with Gizmos on.")]
    public bool drawDebug = true;
    [Tooltip("Seconds the debug lines stay on screen.")]
    public float debugDuration = 5f;

    private const float SkinWidth = 0.01f; // gap kept between the sphere and a surface, so it never starts a sweep inside it

    private Vector3 CenterWorld => transform.TransformPoint(collisionCenter);

    private ProjectileData data;
    private Vector3 velocity;
    private float damageMultiplier = 1f;
    private Transform ignoreRoot;
    private Weapon source;
    private LayerMask mask;

    private bool launched, stuck, resting, finished;
    private float age, dieAt, fuseLeft;
    private int pierced;
    private readonly HashSet<IDamageable> damaged = new HashSet<IDamageable>();

    private Vector3 angularVelocity; // world space, degrees per second

    /// <summary>Só no servidor: os alvos são reportados pelo atirador (cliente); o voo do servidor atravessa-os.</summary>
    public bool OwnerReportsTargets { get; set; }
    /// <summary>Só no servidor: número do disparo, para a arma encontrar este projétil quando o hit chega.</summary>
    public int LaunchId { get; set; }
    public bool IsFinished => finished;
    /// <summary>Já parou (espetado, em repouso ou acabado): um hit reportado já não o pode desviar.</summary>
    public bool HasStopped => finished || stuck || resting;
    /// <summary>Dano de impacto real deste projétil (com a tensão do arco).</summary>
    public float ImpactDamage => data != null ? data.damage * damageMultiplier : 0f;

    // Stuck in a moving target (zombie bone): the pose is kept relative to it
    private bool following;
    private Transform followTarget;
    private Vector3 followLocalPos;
    private Quaternion followLocalRot;

    // Pickup state, written by the server and read by every client's ProjectileCollector
    private readonly NetworkVariable<bool> isRetrievable = new NetworkVariable<bool>(false);
    private readonly NetworkVariable<int> ammoKey = new NetworkVariable<int>(0);
    private bool retrieved;

    /// <summary>Every spawned projectile (the collector looks through this for ones to pick up).</summary>
    public static readonly List<Projectile> All = new List<Projectile>();
    public bool IsRetrievable => isRetrievable.Value;
    public int AmmoKey => ammoKey.Value;
    public Vector3 Center => CenterWorld;

    private static readonly RaycastHit[] sweepBuffer = new RaycastHit[16];
    private static readonly Collider[] overlapBuffer = new Collider[1024];

    // ---------------------------------------------------------------- Network / pickup
    public override void OnNetworkSpawn()
    {
        All.Add(this);
        if (IsServer && data != null) ammoKey.Value = data.AmmoKey; // Launch() ran just before the spawn
    }

    public override void OnNetworkDespawn()
    {
        All.Remove(this);
    }

    private void SetRetrievable(bool value)
    {
        if (data == null || !data.retrieveProjectiles) return;
        if (IsSpawned && IsServer) isRetrievable.Value = value;
    }

    /// <summary>A player walked over it. The server checks, gives the ammo to that player and removes the projectile.</summary>
    [Rpc(SendTo.Server, RequireOwnership = false)]
    public void RequestRetrieveRpc(RpcParams rpcParams = default)
    {
        if (retrieved || finished || !isRetrievable.Value) return;

        ulong sender = rpcParams.Receive.SenderClientId;
        var manager = NetworkManager;
        if (!manager.ConnectedClients.TryGetValue(sender, out var client) || client.PlayerObject == null) return;

        var collector = client.PlayerObject.GetComponentInChildren<ProjectileCollector>();
        if (collector == null) return;

        // A bit of slack for lag, but not from across the map
        if (Vector3.Distance(client.PlayerObject.transform.position, CenterWorld) > retrieveRadius + 2f) return;

        retrieved = true;
        isRetrievable.Value = false;
        collector.GrantAmmoRpc(ammoKey.Value);
        Finish();
    }

    /// <summary>Called by the weapon, on the server, right after spawning.</summary>
    /// <param name="damageScale">Multiplica o dano de impacto (ex.: arco pouco esticado). Não afeta explosões.</param>
    public void Launch(ProjectileData projectileData, Vector3 startVelocity, Transform ignore, Weapon fromWeapon, LayerMask hitMask,
                       float damageScale = 1f)
    {
        data = projectileData;
        damageMultiplier = damageScale;
        velocity = startVelocity;
        ignoreRoot = ignore;
        source = fromWeapon;
        mask = hitMask;

        fuseLeft = data.fuseTime;
        dieAt = data.lifetime;
        if (velocity.sqrMagnitude > 0.0001f)
            transform.rotation = Quaternion.LookRotation(velocity);

        // Grenade-style projectiles: start rotated and spinning (arrows / spears just point along their flight)
        if (!data.alignToVelocity)
        {
            transform.rotation *= Quaternion.Euler(data.initialRotation);
            Vector3 random = new Vector3(Random.Range(-1f, 1f), Random.Range(-1f, 1f), Random.Range(-1f, 1f))
                             * data.spinRandomness;
            angularVelocity = transform.rotation * (data.initialSpin + random); // spin axes are the projectile's own
        }

        launched = true;
    }

    private void Update()
    {
        // Clients never call Launch(), so only the server moves the projectile (NetworkTransform syncs it)
        if (!launched || finished) return;

        float dt = Time.deltaTime;
        age += dt;

        if (data.explosionTrigger == ExplosionTrigger.Fuse)
        {
            fuseLeft -= dt;
            if (fuseLeft <= 0f)
            {
                Explode(CenterWorld);
                return;
            }
        }

        if (age >= dieAt)
        {
            Finish();
            return;
        }

        // Stuck in an enemy: follow the bone it hit. If the enemy is gone, the projectile falls to the floor.
        if (following)
        {
            if (followTarget == null)
            {
                following = false;
                stuck = false;
                SetRetrievable(false);
                dieAt = age + data.stuckLifetime;
            }
            else
            {
                transform.SetPositionAndRotation(followTarget.TransformPoint(followLocalPos),
                                                 followTarget.rotation * followLocalRot);
                return;
            }
        }

        if (stuck || resting) return;
        Move(dt);
    }

    // ---------------------------------------------------------------- Movement
    private void Move(float dt)
    {
        velocity += Physics.gravity * data.gravityScale * dt;

        Vector3 step = velocity * dt;
        float length = step.magnitude;
        if (length < 0.00001f) return;
        Vector3 dir = step / length;

        Vector3 start = CenterWorld;

        if (Sweep(dir, length, out RaycastHit hit))
        {
            transform.position += dir * Mathf.Max(0f, hit.distance - SkinWidth); // up to the surface, minus the skin
            HandleHit(hit.collider, hit.point, hit.normal, dir);
        }
        else
        {
            transform.position += step;
        }

        DebugLine(start, CenterWorld, Color.cyan); // the path it takes

        if (!stuck && !resting && !finished)
        {
            if (data.alignToVelocity)
            {
                if (velocity.sqrMagnitude > 0.01f) transform.rotation = Quaternion.LookRotation(velocity);
            }
            else
            {
                ApplySpin(dt);
            }
        }
    }

    private void ApplySpin(float dt)
    {
        if (angularVelocity.sqrMagnitude < 0.01f) return;

        angularVelocity *= Mathf.Max(0f, 1f - data.spinDrag * dt);
        // Rotate around the middle of the collision sphere, so a grenade spins in place instead of orbiting its pivot
        transform.RotateAround(CenterWorld, angularVelocity.normalized, angularVelocity.magnitude * dt);
    }

    /// <summary>A bounce makes it roll along the surface it hit, plus a random kick.</summary>
    private void BounceSpin(Vector3 normal, Vector3 sideways)
    {
        if (data.alignToVelocity) return;

        // Rolling without slipping: angular speed = (normal x sliding velocity) / radius
        Vector3 rolling = Vector3.Cross(normal, sideways) / Mathf.Max(0.05f, collisionRadius) * Mathf.Rad2Deg;
        angularVelocity = Vector3.Lerp(angularVelocity, rolling, data.bounceSpinTransfer)
                          + Random.onUnitSphere * data.bounceSpinKick;
        angularVelocity = Vector3.ClampMagnitude(angularVelocity, data.maxSpinSpeed);
    }

    private bool Sweep(Vector3 dir, float length, out RaycastHit best)
    {
        int count = Physics.SphereCastNonAlloc(CenterWorld, Mathf.Max(0.01f, collisionRadius), dir,
            sweepBuffer, length, mask, QueryTriggerInteraction.Ignore);

        best = default;
        float bestDistance = float.MaxValue;
        bool found = false;

        for (int i = 0; i < count; i++)
        {
            RaycastHit h = sweepBuffer[i];
            if (h.collider.transform.IsChildOf(transform)) continue;                       // ourselves
            if (ignoreRoot != null && h.collider.transform.IsChildOf(ignoreRoot)) continue; // the thrower

            IDamageable target = Weapon.FindDamageable(h.collider);
            if (target != null && damaged.Contains(target)) continue;                      // already hit this one
            if (target != null && OwnerReportsTargets) continue;                           // o atirador é que decide

            if (h.distance < bestDistance)
            {
                bestDistance = h.distance;
                best = h;
                found = true;
            }
        }
        return found;
    }

    // ---------------------------------------------------------------- Hits
    /// <summary>
    /// Só no servidor. O atirador (cliente) reportou que, no ecrã dele, este projétil acertou em 'col'.
    /// Leva o projétil até ao ponto e trata o impacto como se o voo do servidor o tivesse encontrado.
    /// Devolve false se o projétil já tinha parado (a arma aplica então o dano diretamente).
    /// </summary>
    public bool ServerForceTargetHit(Collider col, Vector3 point, Vector3 dir)
    {
        if (HasStopped || col == null) return false;

        IDamageable target = Weapon.FindDamageable(col);
        if (target == null || damaged.Contains(target)) return false;

        transform.position += point - CenterWorld;
        HandleHit(col, point, -dir, dir);
        return true;
    }

    private void HandleHit(Collider hitCollider, Vector3 hitPoint, Vector3 hitNormal, Vector3 dir)
    {
        Vector3 normal = hitNormal == Vector3.zero ? -dir : hitNormal;
        DebugPoint(hitPoint, Color.yellow); // every impact
        IDamageable target = Weapon.FindDamageable(hitCollider);

        // Impact sound: one for enemies, one for everything else (the speed is still the one before any bounce)
        if (velocity.magnitude >= data.minHitSoundSpeed)
            PlayHitSound(target != null, hitPoint);

        if (target != null)
        {
            damaged.Add(target);

            if (data.damage > 0f)
            {
                target.TakeDamage(new DamageInfo
                {
                    damage = data.damage * damageMultiplier,
                    point = hitPoint,
                    direction = dir,
                    force = dir * data.impactForce,
                    collider = hitCollider,
                    source = source,
                    type = DamageType.Projectile
                });
            }

            if (data.explosionTrigger == ExplosionTrigger.OnImpact)
            {
                Explode(hitPoint + normal * 0.1f);
                return;
            }

            if (pierced < data.pierceTargets)
            {
                pierced++; // keeps flying
                return;
            }

            // A bouncing grenade just bounces off the zombie. Arrows / spears stick in it and move with it.
            if (data.bounciness > 0f) Bounce(normal);
            else if (data.stickInTargets) StickToTarget(hitCollider, dir);
            else Finish();
            return;
        }

        // Wall / floor / prop
        if (data.explosionTrigger == ExplosionTrigger.OnImpact)
        {
            Explode(hitPoint + normal * 0.1f);
        }
        else if (data.bounciness > 0f)
        {
            Bounce(normal);
        }
        else if (data.stickInSurfaces)
        {
            Stick(dir);
        }
        else
        {
            Finish();
        }
    }

    private void Bounce(Vector3 normal)
    {
        Vector3 along = Vector3.Project(velocity, normal);   // part going into the surface
        Vector3 sideways = velocity - along;                  // part sliding along it
        BounceSpin(normal, sideways);
        velocity = -along * data.bounciness + sideways * (1f - data.surfaceFriction);

        transform.position += normal * SkinWidth; // keep off the surface

        // Come to rest on floors once slow enough
        if (velocity.magnitude < data.restSpeed && normal.y > 0.5f)
        {
            velocity = Vector3.zero;
            angularVelocity = Vector3.zero;
            resting = true;
            SetRetrievable(true);
        }
    }

    private void Stick(Vector3 dir)
    {
        transform.position += dir * embedDepth; // sink in a little
        stuck = true;
        velocity = Vector3.zero;
        angularVelocity = Vector3.zero;
        dieAt = age + data.stuckLifetime;
        SetRetrievable(true);
    }

    private void StickToTarget(Collider hitCollider, Vector3 dir)
    {
        Stick(dir);

        // Remember where on the bone it sits, and follow that bone from now on
        followTarget = hitCollider.transform;
        followLocalPos = followTarget.InverseTransformPoint(transform.position);
        followLocalRot = Quaternion.Inverse(followTarget.rotation) * transform.rotation;
        following = true;
    }

    // ---------------------------------------------------------------- Explosion
    private void Explode(Vector3 center)
    {
        if (finished) return;

        DebugSphere(center, data.explosionRadius, Color.red);
        DebugPoint(center, Color.red);
        DoExplosionDamage(center);

        if (IsSpawned) ExplosionEffectRpc(center, data.explosionRadius);
        else PlayExplosionEffect(center, data.explosionRadius);

        Finish();
    }

    private void DoExplosionDamage(Vector3 center)
    {
        if (data.explosionRadius <= 0f || data.explosionDamage <= 0f) return;

        int count = Physics.OverlapSphereNonAlloc(center, data.explosionRadius, overlapBuffer, mask, QueryTriggerInteraction.Ignore);

        // Closest collider of each target (a zombie has many bone colliders, but should only be hurt once)
        var found = new Dictionary<IDamageable, (Collider collider, Vector3 point, float distance)>();
        for (int i = 0; i < count; i++)
        {
            Collider col = overlapBuffer[i];
            if (col.transform.IsChildOf(transform)) continue;

            IDamageable target = Weapon.FindDamageable(col);
            if (target == null) continue;

            Vector3 point = col.ClosestPoint(center);
            float distance = Vector3.Distance(center, point);

            if (!found.TryGetValue(target, out var existing) || distance < existing.distance)
                found[target] = (col, point, distance);
        }

        foreach (var entry in found)
        {
            IDamageable target = entry.Key;
            Collider col = entry.Value.collider;
            Vector3 point = entry.Value.point;
            float distance = entry.Value.distance;

            if (data.explosionNeedsLineOfSight && IsBlocked(center, point))
            {
                DebugLine(center, point, Color.gray); // shielded by a wall
                continue;
            }
            DebugLine(center, point, Color.green);    // takes damage

            float t = Mathf.Clamp01(distance / data.explosionRadius);
            float damage = data.explosionDamage * Mathf.Lerp(1f, data.explosionDamageAtEdge, t);

            Vector3 dir = point - center;
            dir = dir.sqrMagnitude > 0.000001f ? dir.normalized : Vector3.up;

            target.TakeDamage(new DamageInfo
            {
                damage = damage,
                point = point,
                direction = dir,
                force = dir * data.explosionForce * (1f - t),
                collider = col,
                source = source,
                type = DamageType.Explosion
            });
        }
    }

    /// <summary>True if a solid, non-damageable object sits between the explosion and the point.</summary>
    private bool IsBlocked(Vector3 from, Vector3 to)
    {
        Vector3 delta = to - from;
        float length = delta.magnitude;
        if (length < 0.01f) return false;

        int count = Physics.RaycastNonAlloc(from, delta / length, sweepBuffer, length, mask, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            Collider col = sweepBuffer[i].collider;
            if (col.transform.IsChildOf(transform)) continue;
            if (Weapon.FindDamageable(col) != null) continue; // other targets don't shield
            return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- Hit sounds
    // Only the server knows the ProjectileData (it launched the projectile). Every client has the weapon that threw it,
    // with the same data asset, so the weapon plays the sound on everyone's machine.
    private void PlayHitSound(bool enemy, Vector3 point)
    {
        if (data.hitEnemySound == null && data.hitWallSound == null) return;

        if (source is WeaponProjectile weapon)
            weapon.PlayImpactSound(enemy, point);
        else
            AudioSource.PlayClipAtPoint(enemy ? data.hitEnemySound : data.hitWallSound, point); // no weapon: local only
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void ExplosionEffectRpc(Vector3 position, float radius)
    {
        PlayExplosionEffect(position, radius);
    }

    // The radius travels in the RPC because only the server knows the ProjectileData.
    private void PlayExplosionEffect(Vector3 position, float radius)
    {
        if (explosionEffect == null) return;
        GameObject fx = Instantiate(explosionEffect, position, Quaternion.identity);
        if (effectReferenceRadius > 0f && radius > 0f)
            fx.transform.localScale *= radius / effectReferenceRadius;
        Destroy(fx, explosionEffectLifetime);
    }

    // ---------------------------------------------------------------- Debug drawing
    // Scene view, or Game view with Gizmos on. Also drawn while editing the prefab, so you can size the sphere to the model.
    private void OnDrawGizmos()
    {
        if (!drawDebug) return;

        // The sphere the projectile actually collides with
        Gizmos.color = Color.magenta;
        Gizmos.DrawWireSphere(CenterWorld, collisionRadius);

        // Pickup range, shown while the projectile can be picked up (select the prefab to see it while editing)
        if (IsSpawned && isRetrievable.Value)
        {
            Gizmos.color = Color.green;
            Gizmos.DrawWireSphere(CenterWorld, retrieveRadius);
        }

#if UNITY_EDITOR
        // Says what each sphere belongs to: name, network id and state. Handy to tell two projectiles apart.
        if (Application.isPlaying)
        {
            string state = finished ? "finished" : following ? "stuck in enemy" : stuck ? "stuck" : resting ? "resting"
                         : launched ? "flying" : "not launched (copy on a client)";
            UnityEditor.Handles.Label(CenterWorld + Vector3.up * (collisionRadius + 0.1f),
                $"{name} [{(IsSpawned ? "net id " + NetworkObjectId : "not spawned")}]\n{state}" +
                (IsSpawned && isRetrievable.Value ? ", can be picked up" : ""));
        }
#endif

        // Wire sphere around a live projectile that will explode
        if (!launched || finished || data == null) return;
        if (data.explosionTrigger == ExplosionTrigger.None || data.explosionRadius <= 0f) return;

        Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.4f);
        Gizmos.DrawWireSphere(CenterWorld, data.explosionRadius);
    }

    // Pickup radius while the projectile (or its prefab) is selected
    private void OnDrawGizmosSelected()
    {
        if (!drawDebug) return;
        Gizmos.color = Color.green;
        Gizmos.DrawWireSphere(CenterWorld, retrieveRadius);
    }

#if UNITY_EDITOR
    // Warns in the Console when the prefab is set up in a way that breaks spawning or movement
    private void OnValidate()
    {
        var networkObjects = GetComponentsInChildren<NetworkObject>(true);
        if (networkObjects.Length > 1)
        {
            var names = new List<string>();
            foreach (var n in networkObjects) if (n.gameObject != gameObject) names.Add(n.name);
            Debug.LogWarning($"{name}: the prefab has NetworkObjects on child objects ({string.Join(", ", names)}). " +
                             "Only the root may have one, or the projectile won't spawn properly. Remove the others.", this);
        }

        if (GetComponentsInChildren<Projectile>(true).Length > 1)
            Debug.LogWarning($"{name}: there is more than one Projectile script in this prefab. Keep only the one on the root.", this);

        Rigidbody body = GetComponentInChildren<Rigidbody>(true);
        if (body != null && !body.isKinematic)
            Debug.LogWarning($"{name}: the prefab has a non-kinematic Rigidbody on '{body.name}'. The projectile moves itself, " +
                             "so remove it (or tick Is Kinematic).", this);
    }

    /// <summary>Right-click the component header to use this: sizes the collision sphere to the model's renderers.</summary>
    [ContextMenu("Fit collision sphere to model")]
    private void FitCollisionToModel()
    {
        Renderer[] renderers = GetComponentsInChildren<Renderer>();
        Bounds bounds = default;
        bool any = false;

        foreach (Renderer r in renderers)
        {
            if (r is ParticleSystemRenderer || r is TrailRenderer || r is LineRenderer) continue; // effects aren't the model
            if (!any) { bounds = r.bounds; any = true; }
            else bounds.Encapsulate(r.bounds);
        }

        if (!any)
        {
            Debug.LogWarning($"{name}: no model renderers found to fit the collision sphere to.", this);
            return;
        }

        UnityEditor.Undo.RecordObject(this, "Fit collision sphere");
        collisionCenter = transform.InverseTransformPoint(bounds.center);
        // Smallest half-size: a spear gets its thickness, a grenade its radius (a longer sphere would snag on walls)
        collisionRadius = Mathf.Min(bounds.extents.x, Mathf.Min(bounds.extents.y, bounds.extents.z));
        UnityEditor.EditorUtility.SetDirty(this);
    }
#endif

    private void DebugLine(Vector3 from, Vector3 to, Color color)
    {
        if (drawDebug) Debug.DrawLine(from, to, color, debugDuration);
    }

    private void DebugPoint(Vector3 point, Color color)
    {
        if (!drawDebug) return;
        const float size = 0.15f;
        Debug.DrawLine(point - Vector3.right * size, point + Vector3.right * size, color, debugDuration);
        Debug.DrawLine(point - Vector3.up * size, point + Vector3.up * size, color, debugDuration);
        Debug.DrawLine(point - Vector3.forward * size, point + Vector3.forward * size, color, debugDuration);
    }

    private void DebugSphere(Vector3 center, float radius, Color color)
    {
        if (!drawDebug) return;
        DebugCircle(center, Vector3.right, Vector3.up, radius, color);
        DebugCircle(center, Vector3.right, Vector3.forward, radius, color);
        DebugCircle(center, Vector3.up, Vector3.forward, radius, color);
    }

    private void DebugCircle(Vector3 center, Vector3 axisA, Vector3 axisB, float radius, Color color)
    {
        const int steps = 32;
        Vector3 previous = center + axisA * radius;
        for (int i = 1; i <= steps; i++)
        {
            float angle = i * Mathf.PI * 2f / steps;
            Vector3 next = center + (axisA * Mathf.Cos(angle) + axisB * Mathf.Sin(angle)) * radius;
            Debug.DrawLine(previous, next, color, debugDuration);
            previous = next;
        }
    }

    // ---------------------------------------------------------------- Cleanup
    private void Finish()
    {
        if (finished) return;
        finished = true;

        if (IsSpawned)
        {
            if (IsServer) NetworkObject.Despawn(true);
        }
        else
        {
            Destroy(gameObject);
        }
    }
}