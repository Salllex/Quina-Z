using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using TMPro;
using UnityEngine.AI;

public class ZombieSpawner : NetworkBehaviour
{
    [Header("Início da partida")]
    [Tooltip("Tecla que o HOST carrega para começar as rondas. Até lá ninguém aparece e dá tempo aos outros jogadores de entrar.")]
    public UnityEngine.InputSystem.Key startKey = UnityEngine.InputSystem.Key.B;

    [Header("Wave Settings")]
    [Tooltip("Index 0 is Wave 1. If wave exceeds list, it uses the last number plus extraZombiesPerRoundAfterList per extra round.")]
    public int[] zombiesPerWave = new int[] { 5, 8, 12, 19, 24, 30 };

    [Tooltip("Zombies a mais por cada ronda depois do fim da lista acima (antes da escala por jogadores). 0 = fica no último valor.")]
    [Min(0)] public int extraZombiesPerRoundAfterList = 3;

    [Header("Vida por ronda (estilo COD Zombies)")]
    [Tooltip("Desligado = os zombies têm sempre a vida do prefab.")]
    public bool scaleHealthPerRound = true;
    [Tooltip("Até esta ronda (inclusive) a vida sobe de forma linear; depois cresce em percentagem.")]
    [Min(1)] public int linearHealthUntilRound = 9;
    [Tooltip("Vida extra por ronda na fase linear, em fração da vida do prefab. 0.15 = ronda 9 tem 2.2x.")]
    [Min(0f)] public float linearHealthPerRound = 0.15f;
    [Tooltip("Depois da fase linear, a vida é multiplicada por isto a cada ronda. 1.08 = +8% por ronda.")]
    [Min(1f)] public float healthGrowthPerRound = 1.08f;
    [Tooltip("Limite do multiplicador de vida. 0 = sem limite.")]
    [Min(0f)] public float maxHealthMultiplier = 0f;
    [Tooltip("Aplica também a escala de vida aos camelos. Desligado por defeito: o número de camelos já sobe com a ronda, " +
             "e com as duas escalas juntas a ronda 20 tinha 20 camelos com 5x a vida.")]
    public bool scaleCamelHealth = false;

    public GameObject zombiePrefab;
    public int maxZombiesOnMap = 10;
    public float timeBetweenWaves = 5f;
    [Tooltip("Segundos que os jogadores têm, no fim de cada ronda, para escolher o perk.")]
    public float perkSelectionTime = 15f;
    public float spawnDelay = 1.5f;

    [Header("Escala com o número de jogadores")]
    [Tooltip("Zombies extra por cada jogador além do primeiro, em fração da ronda. 0.5 = 2 jogadores têm 1.5x, 3 têm 2x, 4 têm 2.5x. 0 = desligado.")]
    [Min(0f)] public float extraZombiesPerPlayer = 0.5f;
    [Tooltip("Aplica também a escala às rondas de camelos.")]
    public bool scaleCamelRounds = true;
    [Tooltip("Aplica também a escala ao Max Zombies On Map (mais zombies vivos ao mesmo tempo).")]
    public bool scaleMapLimit = true;

    [Header("Rondas de Camelos")]
    [Tooltip("Prefab do camelo (tem de estar nos Network Prefabs).")]
    public GameObject camelPrefab;
    [Tooltip("Desligado = nunca aparecem camelos.")]
    public bool enableCamelRounds = true;
    [Tooltip("Só há camelos a partir desta ronda (inclusive).")]
    [Min(1)] public int camelFirstRound = 5;
    [Tooltip("Só há camelos nas rondas múltiplas deste número. 5 = rondas 5, 10, 15, 20...")]
    [Min(1)] public int camelRoundInterval = 5;
    [Tooltip("Escreve na Console, no início de cada ronda, se é de camelos ou de zombies (para confirmares).")]
    public bool logRoundType = true;
    [Tooltip("Camelos = ronda x este valor (arredondado). 1 = ronda 5 tem 5 camelos, ronda 10 tem 10... 0.5 = metade.")]
    [Min(0f)] public float camelsPerRoundMultiplier = 1f;
    [Tooltip("Camelos extra somados ao total (pode ser negativo).")]
    public int camelBonusCount = 0;
    [Tooltip("Maximo de camelos numa ronda. 0 = sem limite.")]
    [Min(0)] public int camelMaxPerRound = 0;
    [Tooltip("Maximo de camelos vivos ao mesmo tempo. 0 = usa o Max Zombies On Map.")]
    [Min(0)] public int maxCamelsOnMap = 0;
    [Tooltip("Segundos entre o aparecimento de cada camelo nas rondas de camelos.")]
    public float camelSpawnDelay = 1.5f;

    [Header("Zombies Armored")]
    [Tooltip("Prefab do zombie armored (tem de estar nos Network Prefabs). Vazio = nunca aparecem.")]
    public GameObject armoredZombiePrefab;
    [Tooltip("Fração dos zombies de cada ronda normal que são armored. 0.1 = 10%. Nunca há armored nas rondas de camelos.")]
    [Range(0f, 1f)] public float armoredFraction = 0.1f;

    [Header("Zombies Crawler")]
    [Tooltip("Prefab do zombie crawler (tem de estar nos Network Prefabs). Vazio = nunca aparecem.")]
    public GameObject crawlerZombiePrefab;
    [Tooltip("Fração dos zombies de cada ronda normal que são crawlers. 0.2 = 20%. Nunca há crawlers nas rondas de camelos.")]
    [Range(0f, 1f)] public float crawlerFraction = 0.2f;

    [Header("Zombies Runner (rápidos mas mais fracos)")]
    [Tooltip("Prefab do zombie runner (zombie_moor_runner; Tools > Quina-Z > Criar zombie runner). Vazio = nunca aparecem.")]
    public GameObject runnerZombiePrefab;
    [Tooltip("Fração dos zombies de cada ronda normal que são runners. 0.12 = 12%. Nunca há runners nas rondas de camelos.")]
    [Range(0f, 1f)] public float runnerFraction = 0.12f;
    [Tooltip("Só há runners a partir desta ronda (inclusive).")]
    [Min(1)] public int runnerFirstRound = 3;

    [Header("Spawn Locations & UI")]
    public Transform[] spawnPoints;
    public TextMeshProUGUI waveText;

    [Header("Zombies perdidos/presos")]
    [Tooltip("Mais longe do que isto de TODOS os jogadores = perdido.")]
    public float lostDistance = 45f;
    [Tooltip("Sem caminho até ao jogador e mais longe do que isto = preso (metros).")]
    public float stuckDistance = 12f;
    [Tooltip("Segundos seguidos perdido/preso até ser reposto numa zona ativa.")]
    public float lostTime = 8f;

    private float nextLostCheck;

    // Ronda partilhada: só o servidor escreve, todos leem
    private NetworkVariable<int> currentWave = new NetworkVariable<int>(0);

    // As rondas só arrancam quando o host carregar na tecla (startKey)
    private NetworkVariable<bool> gameStarted = new NetworkVariable<bool>(false);
    public bool GameStarted => gameStarted.Value;
    /// <summary>Só no servidor: Time.time em que o host começou as rondas (0 = ainda não começou).</summary>
    public float StartedAt { get; private set; }

    private int zombiesLeftToSpawnInWave = 0;
    private int armoredLeftToSpawnInWave = 0; // quantos dos zombiesLeftToSpawnInWave ainda têm de ser armored
    private int crawlersLeftToSpawnInWave = 0; // quantos dos zombiesLeftToSpawnInWave ainda têm de ser crawlers
    private int runnersLeftToSpawnInWave = 0;  // quantos dos zombiesLeftToSpawnInWave ainda têm de ser runners
    private bool isCamelRound = false;
    private float spawnTimer;
    private bool isWaitingForNextWave = false;
    public int CurrentWave => currentWave.Value;

    private List<GameObject> activeZombies = new List<GameObject>();

    public override void OnNetworkSpawn()
    {
        currentWave.OnValueChanged += OnWaveChanged;
        OnWaveChanged(0, currentWave.Value); // para quem entra a meio da partida
        // As rondas não começam aqui: esperam que o host carregue em startKey (ver BeginGame)
    }

    private void BeginGame()
    {
        if (!IsServer || gameStarted.Value) return;
        gameStarted.Value = true;
        StartedAt = Time.time;
        StartCoroutine(StartNextWave());
    }

    private void OnGUI()
    {
        if (!IsSpawned || gameStarted.Value) return;
        if (GameManager.Instance != null && GameManager.Instance.IsGameOver) return;

        string text;
        if (IsHost)
        {
            int players = NetworkManager.Singleton != null ? NetworkManager.Singleton.ConnectedClientsIds.Count : 1;
            text = $"Jogadores: {players}\nCarrega em [{startKey.ToString().ToUpper()}] para começar as rondas";
        }
        else
        {
            text = "À espera que o host comece as rondas...";
        }

        var style = new GUIStyle(GUI.skin.label)
        {
            alignment = TextAnchor.UpperCenter,
            fontSize = Mathf.Max(18, Screen.height / 28),
            fontStyle = FontStyle.Bold,
            wordWrap = true
        };
        style.normal.textColor = Color.white;

        var area = new Rect(0f, Screen.height * 0.12f, Screen.width, Screen.height * 0.25f);
        // sombra simples para ler bem sobre qualquer fundo
        var shadow = new GUIStyle(style);
        shadow.normal.textColor = new Color(0f, 0f, 0f, 0.8f);
        GUI.Label(new Rect(area.x + 2f, area.y + 2f, area.width, area.height), text, shadow);
        GUI.Label(area, text, style);
    }

    public override void OnNetworkDespawn()
    {
        currentWave.OnValueChanged -= OnWaveChanged;
    }

    private void OnWaveChanged(int oldValue, int newValue)
    {
        if (waveText != null) waveText.text = newValue > 0 ? newValue.ToString() : "";
    }

    [Rpc(SendTo.ClientsAndHost)]
    private void PlayRoundSoundRpc(bool roundStart)
    {
        if (GameAudio.Instance == null) return;
        if (roundStart) GameAudio.Instance.PlayRoundStart();
        else GameAudio.Instance.PlayRoundEnd();
    }
    void Update()
    {
        if (!IsServer) return; // clientes não decidem nada

        // Só o host (que é o servidor) pode começar as rondas
        if (!gameStarted.Value)
        {
            var kb = UnityEngine.InputSystem.Keyboard.current;
            if (IsHost && kb != null && !ChatBox.IsTyping && kb[startKey].wasPressedThisFrame) BeginGame();
            return;
        }

        activeZombies.RemoveAll(z => z == null);

        if (Time.time >= nextLostCheck)
        {
            nextLostCheck = Time.time + 1f;
            RecycleLostZombies();
        }

        // Começa a ronda seguinte quando a atual está toda limpa
        if (zombiesLeftToSpawnInWave <= 0 && activeZombies.Count == 0 && !isWaitingForNextWave && currentWave.Value > 0)
        {
            StartCoroutine(StartNextWave());
        }

        // Cria zombies ao longo do tempo
        int mapLimit = (isCamelRound && maxCamelsOnMap > 0) ? maxCamelsOnMap : maxZombiesOnMap;
        if (scaleMapLimit) mapLimit = Mathf.RoundToInt(mapLimit * PlayerScale());
        float currentSpawnDelay = isCamelRound ? camelSpawnDelay : spawnDelay;

        if (zombiesLeftToSpawnInWave > 0 && activeZombies.Count < mapLimit && !isWaitingForNextWave)
        {
            spawnTimer += Time.deltaTime;
            if (spawnTimer >= currentSpawnDelay)
            {
                if (SpawnZombie()) zombiesLeftToSpawnInWave--;
                spawnTimer = 0f;
            }
        }
    }

    IEnumerator StartNextWave()
    {
        isWaitingForNextWave = true;

        PlayerPoints[] allPlayers = FindObjectsByType<PlayerPoints>(FindObjectsInactive.Exclude);
        foreach (PlayerPoints player in allPlayers)
        {
            player.CommitPoints();
        }

        // Fim de uma ronda (não na primeira): cura 25%, dá munição e abre a escolha de perks
        bool roundJustEnded = currentWave.Value > 0;
        float wait = timeBetweenWaves;
        if (roundJustEnded)
        {
            PlayRoundSoundRpc(false); // NEW: som de fim de ronda, logo que morre o último zombie

            foreach (PlayerHealth health in FindObjectsByType<PlayerHealth>(FindObjectsSortMode.None))
            {
                // Todos os jogadores caídos ou mortos são reanimados (vida cheia) antes da cura/munição/perks
                health.ReviveAtRoundEnd();

                health.HealRoundEnd();

                // Munição de fim de ronda (só para quem está vivo)
                WeaponManager weapons = health.GetComponent<WeaponManager>();
                if (weapons != null && health.currentHealth.Value > 0f)
                    weapons.GiveRoundEndAmmo();
            }

            if (PerkManager.Instance != null)
            {
                PerkManager.Instance.BeginSelection(perkSelectionTime);
                wait = perkSelectionTime;
            }
        }

        yield return new WaitForSeconds(wait);

        if (GameManager.Instance != null && GameManager.Instance.IsGameOver) yield break;

        // Quem não escolheu recebe um perk ao acaso e o menu fecha
        if (roundJustEnded && PerkManager.Instance != null)
            PerkManager.Instance.EndSelection();

        currentWave.Value++;

        isCamelRound = IsCamelRound(currentWave.Value);

        if (isCamelRound)
        {
            // Ronda de camelos: so camelos, e o numero vem da ronda (ver "Rondas de Camelos" no Inspector)
            zombiesLeftToSpawnInWave = GetCamelCount(currentWave.Value);
            armoredLeftToSpawnInWave = 0;  // camelos: nunca armored
            crawlersLeftToSpawnInWave = 0; // nem crawlers
            runnersLeftToSpawnInWave = 0;  // nem runners
        }
        else
        {
            int waveIndex = currentWave.Value - 1; // Wave 1 is Index 0
            if (waveIndex < zombiesPerWave.Length)
                zombiesLeftToSpawnInWave = zombiesPerWave[waveIndex];
            else
                zombiesLeftToSpawnInWave = zombiesPerWave[zombiesPerWave.Length - 1]
                    + extraZombiesPerRoundAfterList * (waveIndex - (zombiesPerWave.Length - 1));

            // Mais jogadores = mais zombies (os 10% armored / 20% crawlers são calculados já com este total)
            zombiesLeftToSpawnInWave = Mathf.RoundToInt(zombiesLeftToSpawnInWave * PlayerScale());

            // 10% armored e 20% crawlers (arredondado); a ordem em que aparecem é sorteada no SpawnZombie
            int total = zombiesLeftToSpawnInWave;
            armoredLeftToSpawnInWave = armoredZombiePrefab != null
                ? Mathf.Min(total, Mathf.RoundToInt(total * armoredFraction))
                : 0;
            crawlersLeftToSpawnInWave = crawlerZombiePrefab != null
                ? Mathf.Min(total - armoredLeftToSpawnInWave, Mathf.RoundToInt(total * crawlerFraction))
                : 0;
            runnersLeftToSpawnInWave = runnerZombiePrefab != null && currentWave.Value >= runnerFirstRound
                ? Mathf.Min(total - armoredLeftToSpawnInWave - crawlersLeftToSpawnInWave, Mathf.RoundToInt(total * runnerFraction))
                : 0;
        }

        spawnTimer = 0f;

        if (logRoundType)
            Debug.Log($"ZombieSpawner: ronda {currentWave.Value} -> {(isCamelRound ? "CAMELOS" : "zombies")} ({zombiesLeftToSpawnInWave}, escala x{PlayerScale():0.##}, vida x{HealthMultiplier(currentWave.Value):0.##})", this);

        PlayRoundSoundRpc(true);
        isWaitingForNextWave = false;
    }

    /// <summary>
    /// Multiplicador da vida dos zombies nesta ronda (1 = vida do prefab). Linear até linearHealthUntilRound
    /// e depois cresce healthGrowthPerRound por ronda, como no COD Zombies.
    /// </summary>
    public float HealthMultiplier(int round)
    {
        if (!scaleHealthPerRound || round <= 1) return 1f;

        int linearRounds = Mathf.Min(round, linearHealthUntilRound) - 1;
        float mult = 1f + linearHealthPerRound * linearRounds;

        int growthRounds = round - linearHealthUntilRound;
        if (growthRounds > 0) mult *= Mathf.Pow(healthGrowthPerRound, growthRounds);

        if (maxHealthMultiplier > 0f) mult = Mathf.Min(mult, maxHealthMultiplier);
        return mult;
    }

    /// <summary>Multiplicador pelo número de jogadores ligados (1 jogador = 1x).</summary>
    private float PlayerScale()
    {
        int players = NetworkManager.Singleton != null ? Mathf.Max(1, NetworkManager.Singleton.ConnectedClientsIds.Count) : 1;
        return 1f + extraZombiesPerPlayer * (players - 1);
    }

    /// <summary>True se esta ronda e so de camelos (ex.: 5, 10, 15...).</summary>
    private bool IsCamelRound(int round)
    {
        if (!enableCamelRounds) return false;
        if (camelPrefab == null)
        {
            Debug.LogWarning("ZombieSpawner: 'Camel Prefab' esta vazio, por isso as rondas de camelos vao ter zombies.", this);
            return false;
        }
        if (round < camelFirstRound) return false;
        return round % Mathf.Max(1, camelRoundInterval) == 0;
    }

    private int GetCamelCount(int round)
    {
        int count = Mathf.RoundToInt(round * camelsPerRoundMultiplier) + camelBonusCount;
        if (scaleCamelRounds) count = Mathf.RoundToInt(count * PlayerScale());
        if (camelMaxPerRound > 0) count = Mathf.Min(count, camelMaxPerRound);
        return Mathf.Max(1, count);
    }

    private readonly List<ZombieSpawnPoint> candidates = new List<ZombieSpawnPoint>();

    /// <summary>Cria um zombie num ponto de uma zona ativa. Devolve false se não havia onde o pôr.</summary>
    bool SpawnZombie()
    {
        if ((isCamelRound ? camelPrefab : zombiePrefab) == null) return false;

        ZombieSpawnPoint point = PickSpawnPoint();
        if (point == null) return false;

        // Espalha um pouco e encosta à NavMesh (para não nascer dentro de uma parede)
        Vector2 offset = Random.insideUnitCircle * point.spreadRadius;
        Vector3 spawnPosition = point.transform.position + new Vector3(offset.x, 0f, offset.y);
        if (NavMesh.SamplePosition(spawnPosition, out NavMeshHit hit, 2f, NavMesh.AllAreas))
            spawnPosition = hit.position;

        GameObject prefab;
        bool armored = false;
        bool crawler = false;
        bool runner = false;
        if (isCamelRound)
        {
            prefab = camelPrefab;
        }
        else
        {
            // Sorteia entre os zombies que faltam: os primeiros "armored que faltam" números são armored,
            // os seguintes "crawlers que faltam" são crawlers, o resto é normal.
            // Assim o número de cada tipo por ronda é exato e a ordem em que aparecem é aleatória.
            int roll = Random.Range(0, zombiesLeftToSpawnInWave);
            armored = roll < armoredLeftToSpawnInWave;
            crawler = !armored && roll < armoredLeftToSpawnInWave + crawlersLeftToSpawnInWave;
            runner = !armored && !crawler
                     && roll < armoredLeftToSpawnInWave + crawlersLeftToSpawnInWave + runnersLeftToSpawnInWave;
            prefab = armored ? armoredZombiePrefab : crawler ? crawlerZombiePrefab : runner ? runnerZombiePrefab : zombiePrefab;
        }

        GameObject newZombie = Instantiate(prefab, spawnPosition, point.transform.rotation);

        // Vida da ronda (só o servidor conta a vida, por isso basta aplicar aqui, antes do Spawn)
        if (!isCamelRound || scaleCamelHealth)
        {
            ZombieHealth zombieHealth = newZombie.GetComponent<ZombieHealth>();
            if (zombieHealth != null) zombieHealth.ApplyHealthMultiplier(HealthMultiplier(currentWave.Value));
        }

        newZombie.GetComponent<NetworkObject>().Spawn(); // aparece em todos os jogadores
        if (armored) armoredLeftToSpawnInWave--;
        if (crawler) crawlersLeftToSpawnInWave--;
        if (runner) runnersLeftToSpawnInWave--;
        activeZombies.Add(newZombie);
        return true;
    }

    private ZombieSpawnPoint PickSpawnPoint()
    {
        candidates.Clear();
        foreach (SpawnZone zone in SpawnZone.All)
        {
            if (!zone.IsActive()) continue;
            foreach (ZombieSpawnPoint p in zone.Points)
                if (p != null && p.isActiveAndEnabled && p.IsFarFromPlayers())
                    candidates.Add(p);
        }

        if (candidates.Count > 0)
            return candidates[Random.Range(0, candidates.Count)];

        // Plano B
        ZombieSpawnPoint best = null;
        float bestDist = float.MaxValue;
        foreach (SpawnZone zone in SpawnZone.All)
        {
            if (!zone.IsUnlocked) continue;
            foreach (ZombieSpawnPoint p in zone.Points)
            {
                if (p == null || !p.isActiveAndEnabled) continue;
                float d = p.DistanceToClosestPlayer();
                if (d < bestDist) { bestDist = d; best = p; }
            }
        }

        if (best == null)
            Debug.LogWarning("ZombieSpawner: não há nenhuma SpawnZone desbloqueada com pontos na cena.", this);
        return best;
    }

     private void RecycleLostZombies()
    {
        for (int i = activeZombies.Count - 1; i >= 0; i--)
        {
            GameObject zombie = activeZombies[i];
            var ai = zombie.GetComponent<ZombieAI>();
            if (ai == null) continue;

            if (!IsLost(zombie)) { ai.lostSince = -1f; continue; }     // encontrou o caminho: reset
            if (ai.lostSince < 0f) { ai.lostSince = Time.time; continue; } // começou agora a contar
            if (Time.time - ai.lostSince < lostTime) continue;              // ainda não chegou aos 8 s

            activeZombies.RemoveAt(i);
            RequeueZombie(zombie);                         // o spawner volta a criá-lo numa zona ativa
            zombie.GetComponent<NetworkObject>().Despawn(); // desaparece em todos, sem contar como kill nem dar pontos
        }
    }

    /// <summary>Devolve um zombie despawnado à fila de spawn (se era armored, crawler ou runner, volta a sê-lo).</summary>
    private void RequeueZombie(GameObject zombie)
    {
        zombiesLeftToSpawnInWave++;
        if (zombie.GetComponent<ArmoredZombie>() != null) armoredLeftToSpawnInWave++;
        if (zombie.GetComponent<CrawlerZombie>() != null) crawlersLeftToSpawnInWave++;
        if (zombie.GetComponent<RunnerZombie>() != null) runnersLeftToSpawnInWave++;
    }

    private bool IsLost(GameObject zombie)
    {
        var health = zombie.GetComponent<ZombieHealth>();
        if (health != null && health.IsDead) return false;

        float closest = float.MaxValue;
        foreach (PlayerHealth player in PlayerHealth.All)
        {
            if (player == null || player.IsDowned) continue;
            closest = Mathf.Min(closest, Vector3.Distance(player.transform.position, zombie.transform.position));
        }
        if (closest == float.MaxValue) return false; // ninguém de pé (fim de jogo / todos caídos): não mexe

        if (closest > lostDistance) return true;      // ficou para trás

        // Preso: o caminho até ao jogador não está completo e ainda está longe dele
        var agent = zombie.GetComponent<NavMeshAgent>();
        return agent != null && agent.enabled && !agent.pathPending
            && agent.pathStatus != NavMeshPathStatus.PathComplete
            && closest > stuckDistance;
    }

    public int RecycleZombiesWhere(System.Func<Vector3, bool> isInside)
    {
        if (!IsServer || isInside == null) return 0;

        int count = 0;
        for (int i = activeZombies.Count - 1; i >= 0; i--)
        {
            GameObject zombie = activeZombies[i];
            if (zombie == null) { activeZombies.RemoveAt(i); continue; }

            var health = zombie.GetComponent<ZombieHealth>();
            if (health != null && health.IsDead) continue;      // já morreu: deixa o corpo em paz
            if (!isInside(zombie.transform.position)) continue;

            activeZombies.RemoveAt(i);
            RequeueZombie(zombie);
            zombie.GetComponent<NetworkObject>().Despawn();
            count++;
        }
        return count;
    }
}