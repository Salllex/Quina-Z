using UnityEngine;

/// <summary>
/// Create via: Create > Weapons > Melee Data
///
/// A swing sweeps an arc: one ray is fired every 'rayInterval' seconds, moving from the start angle
/// to the end angle over 'swingDuration'. Yaw: negative = left, positive = right.
/// Pitch: positive = down. A target hit by several rays in the same swing is only damaged once.
/// </summary>
[CreateAssetMenu(fileName = "NewMelee", menuName = "Weapons/Melee Data")]
public class MeleeData : WeaponData
{
    [Header("Reach")]
    [Tooltip("How far each ray reaches, in meters.")]
    public float range = 2.5f;
    [Tooltip("Radius of each ray (0 = thin ray). A small radius makes hits more forgiving.")]
    public float rayRadius = 0.1f;

    [Header("Swing arc (degrees, relative to the crosshair)")]
    public float arcStartYaw = -30f;
    public float arcEndYaw = 30f;
    public float arcStartPitch = 0f;
    [Tooltip("Positive = down.")]
    public float arcEndPitch = 5f;

    [Header("Swing timing (seconds)")]
    [Tooltip("Delay between pressing attack and the first ray (match the wind-up of the animation).")]
    public float hitDelay = 0.15f;
    [Tooltip("Time it takes the rays to sweep from the start to the end of the arc.")]
    public float swingDuration = 0.3f;
    [Tooltip("Time between rays during the swing.")]
    public float rayInterval = 0.1f;
    [Tooltip("Time after the swing ends before you can attack again.")]
    public float cooldown = 0.4f;

    [Header("Hits")]
    [Tooltip("Max different targets one swing can damage. 0 = unlimited.")]
    public int maxTargetsPerSwing = 0;
    [Tooltip("Keep attacking while the button is held.")]
    public bool holdToAttack = false;

    [Tooltip("The swing ends the moment it hits an enemy or a wall: no more rays, and the swing sound is cut off " +
             "(the hit sounds still play).")]
    public bool stopSwingOnHit = false;

    [Header("Ataque pesado (segurar o botão)")]
    [Tooltip("Segurar o botão esquerdo mais do que Heavy Hold Time e largar faz um ataque pesado. " +
             "Com isto ligado, o ataque normal sai ao largar o botão. Ignorado com Hold To Attack.")]
    public bool heavyAttackEnabled = true;
    [Tooltip("Segundos a segurar para o golpe ser pesado.")]
    public float heavyHoldTime = 0.35f;
    [Tooltip("Dano do ataque pesado, em múltiplos do dano normal.")]
    public float heavyDamageMultiplier = 2f;
    [Tooltip("Alcance do ataque pesado, em múltiplos do alcance normal.")]
    public float heavyRangeMultiplier = 1.2f;
    [Tooltip("O golpe pesado é mais lento: o atraso, a duração e a animação são multiplicados por isto.")]
    public float heavySwingSlowdown = 1.4f;
    [Tooltip("Cooldown depois do ataque pesado, em múltiplos do cooldown normal.")]
    public float heavyCooldownMultiplier = 1.6f;
    [Tooltip("Alvos diferentes que um golpe pesado pode atingir. 0 = sem limite (varre a horda).")]
    public int heavyMaxTargets = 0;
    [Tooltip("Segundos que um zombie fica atordoado ao levar um golpe pesado.")]
    public float heavyStagger = 0.4f;

    [Header("Bloquear e parry (botão direito)")]
    public bool blockEnabled = true;
    [Tooltip("Fração do dano de um zombie que o bloqueio evita (0.7 = leva só 30%).")]
    [Range(0f, 1f)] public float blockDamageReduction = 0.7f;
    [Tooltip("Ângulo (graus) à frente da mira em que o bloqueio funciona.")]
    public float blockAngle = 120f;
    [Tooltip("Começar a bloquear até estes segundos antes do golpe é um parry: dano 0 e o zombie fica atordoado.")]
    public float parryWindow = 0.25f;
    [Tooltip("Segundos entre tentativas de parry (conta quando se começa a bloquear). Durante o cooldown o bloqueio funciona, mas sem parry.")]
    [Min(0f)] public float parryCooldown = 1f;
    public AudioClip blockSound;
    public AudioClip parrySound;

    [Header("Hit sounds (optional, played at the point of impact; attackSound plays on the swing itself)")]
    [Tooltip("Played when the swing damages an enemy.")]
    public AudioClip hitEnemySound;
    [Tooltip("Played when the swing hits a wall or other surface (once per swing).")]
    public AudioClip hitWallSound;
}