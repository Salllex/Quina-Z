using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Simulação local (sem rede, invisível) do voo de um projétil, no PC de quem disparou.
///
/// O projétil "verdadeiro" é simulado no servidor, que vê os zombies onde eles estão no servidor. O atirador
/// apontou para os zombies que vê no ecrã dele, que estão um pouco atrasados. Esta sonda faz o mesmo voo
/// (velocidade, gravidade, raio) contra o mundo que o atirador vê e avisa quando acerta num alvo. A arma
/// envia esse hit ao servidor, que o valida e o aplica ao projétil verdadeiro (Projectile.ServerForceTargetHit).
///
/// Para ao bater numa superfície que não leva dano, ao fim de 'maxTargets' alvos ou quando acaba o tempo.
/// Não depende da arma estar equipada: continua a voar mesmo que o jogador troque de arma.
/// </summary>
public class ProjectileHitProbe : MonoBehaviour
{
    private Vector3 position;
    private Vector3 velocity;
    private float gravityScale;
    private float radius;
    private int mask;
    private Transform ignoreRoot;
    private float lifeLeft;
    private int targetsLeft;
    private Action<IDamageable, Collider, Vector3, Vector3> onTargetHit;

    private readonly HashSet<IDamageable> hitTargets = new HashSet<IDamageable>();
    private static readonly RaycastHit[] buffer = new RaycastHit[16];
    private static readonly IComparer<RaycastHit> ByDistance =
        Comparer<RaycastHit>.Create((a, b) => a.distance.CompareTo(b.distance));

    /// <param name="onTargetHit">Chamado em cada alvo: (alvo, collider, ponto, direção do voo).</param>
    public static void Launch(Vector3 origin, Vector3 startVelocity, float gravityScale, float radius, int mask,
                              Transform ignoreRoot, float lifetime, int maxTargets,
                              Action<IDamageable, Collider, Vector3, Vector3> onTargetHit)
    {
        var go = new GameObject("ProjectileHitProbe") { hideFlags = HideFlags.HideInHierarchy };
        var probe = go.AddComponent<ProjectileHitProbe>();
        probe.position = origin;
        probe.velocity = startVelocity;
        probe.gravityScale = gravityScale;
        probe.radius = Mathf.Max(0.01f, radius);
        probe.mask = mask;
        probe.ignoreRoot = ignoreRoot;
        probe.lifeLeft = lifetime;
        probe.targetsLeft = Mathf.Max(1, maxTargets);
        probe.onTargetHit = onTargetHit;
    }

    private void Update()
    {
        float dt = Time.deltaTime;
        lifeLeft -= dt;
        if (lifeLeft <= 0f) { Destroy(gameObject); return; }

        velocity += Physics.gravity * gravityScale * dt;
        Vector3 step = velocity * dt;
        float length = step.magnitude;
        if (length < 0.00001f) return;
        Vector3 dir = step / length;

        int count = Physics.SphereCastNonAlloc(position, radius, dir, buffer, length, mask, QueryTriggerInteraction.Ignore);
        Array.Sort(buffer, 0, count, ByDistance);

        for (int i = 0; i < count; i++)
        {
            RaycastHit hit = buffer[i];
            if (ignoreRoot != null && hit.collider.transform.IsChildOf(ignoreRoot)) continue; // quem disparou

            IDamageable target = Weapon.FindDamageable(hit.collider);
            if (target == null)
            {
                Destroy(gameObject); // parede, chão, adereço: o voo acaba aqui
                return;
            }

            if (!hitTargets.Add(target)) continue; // vários ossos do mesmo alvo contam uma vez

            Vector3 point = hit.distance > 0f ? hit.point : hit.collider.ClosestPoint(position);
            onTargetHit?.Invoke(target, hit.collider, point, dir);

            if (--targetsLeft <= 0)
            {
                Destroy(gameObject);
                return;
            }
        }

        position += step;
    }
}
