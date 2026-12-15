using UnityEngine;

/// <summary>
/// Marca o zombie como "runner" (rápido mas mais fraco): o ZombieSpawner usa isto para o repor como runner
/// se ele for reciclado (perdido/preso).
///
/// Os stats ficam no próprio prefab (zombie_moor_runner, criado por Quina-Z > Criar zombie runner):
///   NavMeshAgent    -> Speed (mais do que o jogador a andar, menos do que a correr)
///   ZombieHealth    -> Max Health
///   ZombieAI        -> Attack Damage
///   ZombieAnimation -> Move Anim Speed (para os pés não deslizarem)
///   ZombieAudio     -> Voice Pitch Multiplier (grunhido mais agudo)
///   Renderers       -> material zombie_moor_runner (pele mais escura, camisa vermelha, turbante escuro)
/// </summary>
public class RunnerZombie : MonoBehaviour
{
}
