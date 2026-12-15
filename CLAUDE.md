# Quina-Z

Jogo co-op de sobrevivência contra hordas (estilo COD Zombies), em ambiente medieval. Há armas medievais e,
no final do jogo, armas modernas. Até 4 jogadores, com um deles como host.

## Stack
- Unity **6000.6.2f1** (Unity 6.6). Não fazer upgrade da versão sem pedir.
- URP, Input System (`Assets/Inputs/PlayerInputActions.cs` é gerado: não editar à mão).
- Netcode for GameObjects 2.14 com Unity Relay (`NetworkMenu.cs`). Também há ligação direta por IP.
- Multiplayer Play Mode para testar host e clientes na mesma máquina.

## Estrutura
- `Assets/Scripts/`: todo o código de jogo, numa pasta plana.
- `Assets/Prefabs/`: jogador (`characters/player.prefab`), zombies (`characters/zombie_moor*.prefab`) e armas (`weapons/`).
- `Assets/Scenes/`: `MainMenu`, `Castelo` e `Masmorra` (mapas) e `WeaponTest` (testes de armas).
- Os dados das armas estão em ScriptableObjects (`WeaponData`, com as subclasses `FirearmData`, `MeleeData` e `ProjectileData`). Os perks usam `PerkData`.
- Pontos: `PointsRules` e `PlayerPoints`.

## Sistemas principais
- **Armas:** `Weapon` (base abstrata, `NetworkBehaviour`) com as subclasses `WeaponFirearm`, `WeaponMelee` e `WeaponProjectile`. `WeaponManager` gere o inventário. A lógica de input corre em `Tick()`, só no dono.
- **Dano:** tudo o que leva dano implementa `IDamageable.TakeDamage(DamageInfo)`. O dano é sempre aplicado no servidor: as implementações fazem `if (!IsServer) return;`.
- **Zombies:** `ZombieAI` (com `CamelAI` como subclasse) e `NavMeshAgent` correm **só no servidor**. Nos clientes estão desligados, e é o `NetworkTransform` que move os zombies. `ZombieHealth` trata da vida, das hit zones (headshot pelo nome do collider) e do ragdoll. `ZombieAnimation` toca as animações por RPC. As ondas vêm do `ZombieSpawner`.
- **Jogador:** `PlayerHealth` (vida em `NetworkVariable`, estados caído/revive/morto), `PlayerMovement`, `PlayerPerks` e `PlayerPoints`.

## Modelo de rede (importante)
- O jogador tem **autoridade sobre a própria posição** (`NetworkTransform` com AuthorityMode Owner). O host vê os clientes com atraso, e os clientes veem os zombies interpolados, ou seja, no passado.
- Por isso, nas interações de curto alcance, **decide quem é afetado, e o host só valida**:
  - **Melee** (`WeaponMelee`): o atacante deteta o hit localmente, dá o feedback logo e envia `MeleeHitServerRpc(alvo, nome do collider, …)`. O host verifica o dono da arma, o ritmo dos golpes, a distância com folga e que há só um dano por alvo por golpe.
  - **Ataques de zombies** (`ZombieAI.ResolveHit`): se o alvo é o jogador do host, o servidor decide logo. Se é um cliente, o servidor envia `PlayerHealth.ZombieAttackRpc` ao dono. O dono verifica a distância com a sua posição real e responde com `ConfirmZombieHitRpc`. Por fim, `ZombieAI.ServerConfirmHit` valida com folga e aplica o dano.
- Num co-op PvE a batota não é prioridade, por isso a sensação de jogo para quem não é host pesa mais.
- **Ainda com autoridade no host:** `WeaponFirearm` (o cliente envia origem e direção com `FireServerRpc`), os projéteis e a charge do `CamelAI`. O próximo passo é aplicar-lhes o mesmo modelo.
- Colliders não viajam pela rede. Identificam-se por `NetworkObjectReference` mais o nome do collider ou do osso.

## Convenções
- RPCs com o atributo universal `[Rpc(SendTo.X)]`, e o nome do método tem de acabar em `Rpc`.
- Num RPC enviado ao servidor por um cliente, valida sempre o remetente (`rpcParams.Receive.SenderClientId`).
- Os comentários estão misturados entre português e inglês. Código novo: comentários em português.
- Configuração exposta no Inspector com `[Header]` e `[Tooltip]`, como no resto do código.
- Não editar à mão cenas (`.unity`), prefabs nem assets YAML, a não ser para alterações triviais e bem localizadas. Preferir código e indicar ao utilizador o que tem de ligar no editor.

## Testar
- Abrir `MainMenu` e usar o Multiplayer Play Mode (menu Window > Multiplayer) com pelo menos um jogador virtual, ligado por IP direto (sem Relay).
- **Testar sempre como cliente, não só como host.** Simular latência (100–200 ms) com a secção Debug Simulator do componente `UnityTransport`, ou instalar o pacote `com.unity.multiplayer.tools` (que ainda não está no projeto) e usar o Network Simulator.
- Critério de sucesso para alterações de rede: jogar como cliente tem de saber ao mesmo que jogar como host.
