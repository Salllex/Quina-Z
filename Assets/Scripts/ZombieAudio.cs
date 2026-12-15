using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Pain and footstep sounds for a zombie or camel. Put it on the ENEMY ROOT of each prefab (next to ZombieHealth)
/// and assign the clips there, so every variant (normal zombie, armored zombie, camel...) has its own sounds.
///
/// Footsteps are played from the distance walked, on every machine, so they follow the real movement
/// (walk, trot, charge) and stop while the enemy is standing or stunned. Pain is triggered by ZombieHealth on
/// the server and played on every machine.
/// </summary>
public class ZombieAudio : NetworkBehaviour
{
    [Header("Footsteps")]
    public AudioClip[] footsteps;
    [Range(0f, 1f)] public float footstepVolume = 0.7f;
    [Tooltip("Metres walked between two steps. Bigger for big enemies (camel), smaller for small ones.")]
    [Min(0.1f)] public float strideLength = 1.5f;
    [Tooltip("Random pitch range for each step (x = min, y = max).")]
    public Vector2 footstepPitch = new Vector2(0.92f, 1.08f);
    [Tooltip("Distance at which the footsteps can no longer be heard.")]
    [Min(1f)] public float footstepMaxDistance = 25f;

    [Header("Pain")]
    public AudioClip[] pain;
    [Range(0f, 1f)] public float painVolume = 1f;
    [Tooltip("Minimum seconds between two pain sounds (shotgun pellets hit in the same frame).")]
    [Min(0f)] public float painCooldown = 0.4f;
    [Tooltip("Chance that a hit makes a pain sound (1 = every hit, after the cooldown).")]
    [Range(0f, 1f)] public float painChance = 0.6f;
    public Vector2 painPitch = new Vector2(0.9f, 1.1f);
    [Tooltip("Multiplica o tom da voz (gritos de dor). >1 = mais agudo, ex.: 1.25 no zombie rápido.")]
    [Min(0.1f)] public float voicePitchMultiplier = 1f;
    [Min(1f)] public float painMaxDistance = 35f;

    private AudioSource footSource;
    private AudioSource painSource;

    private Vector3 lastPosition;
    private bool hasLastPosition;
    private float walked;
    private int lastFootstep = -1;
    private int lastPain = -1;
    private float nextPainTime;

    private void Awake()
    {
        footSource = CreateSource(footstepMaxDistance);
        painSource = CreateSource(painMaxDistance);
    }

    private AudioSource CreateSource(float maxDistance)
    {
        AudioSource source = gameObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.loop = false;
        source.spatialBlend = 1f;
        source.rolloffMode = AudioRolloffMode.Linear;
        source.minDistance = 1.5f;
        source.maxDistance = maxDistance;
        return source;
    }

    public override void OnNetworkSpawn()
    {
        lastPosition = transform.position;
        hasLastPosition = true;
        walked = 0f;
    }

    // ---------------------------------------------------------------- Footsteps (every machine)
    private void Update()
    {
        if (!IsSpawned) return;

        Vector3 position = transform.position;
        if (!hasLastPosition)
        {
            lastPosition = position;
            hasLastPosition = true;
            return;
        }

        Vector3 delta = position - lastPosition;
        lastPosition = position;
        delta.y = 0f;

        float distance = delta.magnitude;
        if (distance > 3f) return; // teleported / spawned somewhere else: not a step

        walked += distance;
        if (walked < strideLength) return;

        walked = 0f;
        PlayFootstep();
    }

    private void PlayFootstep()
    {
        int index = Pick(footsteps, ref lastFootstep);
        if (index < 0) return;

        footSource.pitch = Random.Range(footstepPitch.x, footstepPitch.y);
        footSource.PlayOneShot(footsteps[index], footstepVolume);
    }

    // ---------------------------------------------------------------- Pain (server decides, everyone plays)
    /// <summary>Called by ZombieHealth on the server when this enemy is hurt but not killed.</summary>
    public void PlayPain()
    {
        if (!IsServer || !IsSpawned) return;
        if (Time.time < nextPainTime) return;
        if (Random.value > painChance) return;

        int index = Pick(pain, ref lastPain);
        if (index < 0) return;

        nextPainTime = Time.time + painCooldown;
        PainRpc(index);
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void PainRpc(int clipIndex)
    {
        if (pain == null || clipIndex < 0 || clipIndex >= pain.Length || pain[clipIndex] == null) return;

        painSource.pitch = Random.Range(painPitch.x, painPitch.y) * voicePitchMultiplier;
        painSource.PlayOneShot(pain[clipIndex], painVolume);
    }

    // ---------------------------------------------------------------- Helpers
    /// <summary>Random clip that is not the same as the last one (skips empty slots).</summary>
    private static int Pick(AudioClip[] clips, ref int last)
    {
        if (clips == null || clips.Length == 0) return -1;

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int i = Random.Range(0, clips.Length);
            if (clips[i] == null) continue;
            if (clips.Length > 1 && i == last) continue;
            last = i;
            return i;
        }

        // Unlucky or only one valid clip: take the first valid one
        for (int i = 0; i < clips.Length; i++)
        {
            if (clips[i] == null) continue;
            last = i;
            return i;
        }
        return -1;
    }
}
