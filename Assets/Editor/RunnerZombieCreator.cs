#if UNITY_EDITOR
using System.IO;
using Unity.Netcode;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// Cria o prefab do zombie runner (rápido mas mais fraco) como Prefab Variant do zombie normal,
/// regista-o nos Network Prefabs e liga-o ao ZombieSpawner da cena aberta.
///
/// O aspeto é gerado a partir da textura do zombie normal, usando as máscaras UV que já existem no projeto
/// (uv_zombie_moor_*.png): pele mais escura, camisa vermelha escura e turbante cinzento escuro.
/// Resultado: zombie_moor_runner.png + zombie_moor_runner.mat (podem ser retocados à mão depois).
///
/// Uso: Tools > Quina-Z > Criar zombie runner. Pode ser corrido outra vez: volta a aplicar os valores abaixo
/// ao variant que já existe (útil para afinar e repetir).
/// Para criar o variant à mão: clique direito no zombie_moor > Create > Prefab Variant, mudar os campos
/// listados no RunnerZombie.cs e adicionar o componente RunnerZombie.
/// </summary>
public static class RunnerZombieCreator
{
    const string BasePrefabPath    = "Assets/Prefabs/characters/zombie_moor.prefab";
    const string VariantPath       = "Assets/Prefabs/characters/zombie_moor_runner.prefab";
    const string BaseMaterialPath  = "Assets/Models/characters/zombie_moor.mat";
    const string RunnerMaterialPath = "Assets/Models/characters/zombie_moor_runner.mat";
    const string BaseTexturePath   = "Assets/Models/characters/zombie_moor.tga";
    const string RunnerTexturePath = "Assets/Models/characters/zombie_moor_runner.png";
    const string MaskPathFormat    = "Assets/Models/characters/uv_zombie_moor_{0}.png";
    const string NetworkPrefabsPath = "Assets/DefaultNetworkPrefabs.asset";

    // ---- Stats do runner (o jogador anda a 4 e corre a 6) ----
    const float MoveSpeed     = 5f;     // normal: 3.5
    const float MaxHealth     = 60f;    // normal: 100
    const float AttackDamage  = 12f;    // normal: 18
    const float MoveAnimSpeed = 1.35f;  // acompanha a velocidade extra
    const float VoicePitch    = 1.25f;  // grunhido mais agudo

    [MenuItem("Tools/Quina-Z/Criar zombie runner")]
    public static void Create()
    {
        GameObject basePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(BasePrefabPath);
        if (basePrefab == null)
        {
            EditorUtility.DisplayDialog("Zombie runner", $"Não encontrei o prefab base em {BasePrefabPath}.", "OK");
            return;
        }

        // Instância do variant existente (para reaplicar) ou do prefab base (para criar o variant)
        GameObject existing = AssetDatabase.LoadAssetAtPath<GameObject>(VariantPath);
        GameObject instance = (GameObject)PrefabUtility.InstantiatePrefab(existing != null ? existing : basePrefab);
        instance.name = "zombie_moor_runner";

        try
        {
            ApplyRunnerSettings(instance);
            GameObject variant = PrefabUtility.SaveAsPrefabAsset(instance, VariantPath, out bool saved);
            if (!saved || variant == null)
            {
                EditorUtility.DisplayDialog("Zombie runner", "Não foi possível guardar o prefab.", "OK");
                return;
            }

            bool registered = RegisterNetworkPrefab(variant);
            bool assigned = AssignToSpawnerInOpenScene(variant);

            Selection.activeObject = variant;
            EditorGUIUtility.PingObject(variant);

            EditorUtility.DisplayDialog("Zombie runner",
                $"Prefab {(existing != null ? "atualizado" : "criado")}: {VariantPath}\n" +
                $"Network Prefabs: {(registered ? "registado" : "já estava registado ou a lista não foi encontrada")}\n" +
                $"ZombieSpawner da cena aberta: {(assigned ? "ligado (guarda a cena)" : "não encontrado: arrasta o prefab para 'Runner Zombie Prefab' em cada mapa")}",
                "OK");
        }
        finally
        {
            Object.DestroyImmediate(instance);
        }
    }

    static void ApplyRunnerSettings(GameObject zombie)
    {
        if (zombie.GetComponent<RunnerZombie>() == null) zombie.AddComponent<RunnerZombie>();

        var agent = zombie.GetComponent<NavMeshAgent>();
        if (agent != null) agent.speed = MoveSpeed;

        var health = zombie.GetComponent<ZombieHealth>();
        if (health != null) health.maxHealth = MaxHealth;

        var ai = zombie.GetComponent<ZombieAI>();
        if (ai != null) ai.attackDamage = AttackDamage;

        var anim = zombie.GetComponent<ZombieAnimation>();
        if (anim != null) anim.moveAnimSpeed = MoveAnimSpeed;

        var audio = zombie.GetComponent<ZombieAudio>();
        if (audio != null) audio.voicePitchMultiplier = VoicePitch;

        // Aspeto: troca o material do zombie normal pelo do runner
        Material baseMat = AssetDatabase.LoadAssetAtPath<Material>(BaseMaterialPath);
        Material runnerMat = CreateRunnerMaterial(baseMat);
        if (runnerMat == null)
        {
            Debug.LogWarning("RunnerZombieCreator: não foi possível criar o material do runner; fica com o aspeto normal.");
            return;
        }

        foreach (Renderer renderer in zombie.GetComponentsInChildren<Renderer>(true))
        {
            Material[] mats = renderer.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] != null && (mats[i] == baseMat || mats[i].name == "zombie_moor"))
                {
                    mats[i] = runnerMat;
                    changed = true;
                }
            }
            if (changed) renderer.sharedMaterials = mats;
        }
    }

    // ---------------------------------------------------------------- Textura e material
    static Material CreateRunnerMaterial(Material baseMat)
    {
        if (baseMat == null) return null;

        Texture2D runnerTex = CreateRunnerTexture();
        if (runnerTex == null) return null;

        Material mat = AssetDatabase.LoadAssetAtPath<Material>(RunnerMaterialPath);
        if (mat == null)
        {
            mat = new Material(baseMat) { name = "zombie_moor_runner" };
            AssetDatabase.CreateAsset(mat, RunnerMaterialPath);
        }
        else
        {
            mat.CopyPropertiesFromMaterial(baseMat);
        }

        if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", runnerTex); // URP Lit
        if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", runnerTex);
        EditorUtility.SetDirty(mat);
        AssetDatabase.SaveAssets();
        return mat;
    }

    static Texture2D CreateRunnerTexture()
    {
        Color32[] pixels = ReadPixels(BaseTexturePath, out int w, out int h);
        if (pixels == null)
        {
            Debug.LogWarning($"RunnerZombieCreator: não consegui ler {BaseTexturePath}.");
            return null;
        }

        bool[] skin   = Union(Union(LoadMask("face", w, h), LoadMask("hands", w, h)), LoadMask("legs", w, h));
        bool[] shirt  = LoadMask("shirt", w, h);
        bool[] turban = LoadMask("turban", w, h);

        for (int i = 0; i < pixels.Length; i++)
        {
            Color c = pixels[i];
            float mean = (c.r + c.g + c.b) / 3f;

            if (turban != null && turban[i])
            {
                float g = mean * 0.45f;                                  // creme -> cinzento escuro
                c = new Color(g, g, g, c.a);
            }
            else if (shirt != null && shirt[i])
            {
                float l = Mathf.Max(c.r, Mathf.Max(c.g, c.b));          // verde-azulado -> vermelho escuro
                c = new Color(Mathf.Clamp01(l * 1.25f), l * 0.35f, l * 0.30f, c.a);
            }
            else if (skin != null && skin[i])
            {
                c = new Color(c.r * 0.55f + mean * 0.05f, c.g * 0.55f + mean * 0.05f,
                              c.b * 0.55f + mean * 0.05f, c.a);          // pele mais escura
            }
            pixels[i] = c;
        }

        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        tex.SetPixels32(pixels);
        tex.Apply();
        File.WriteAllBytes(RunnerTexturePath, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);

        AssetDatabase.ImportAsset(RunnerTexturePath, ImportAssetOptions.ForceUpdate);

        // Mesmas definições de importação da textura original
        var baseImporter = AssetImporter.GetAtPath(BaseTexturePath) as TextureImporter;
        var newImporter = AssetImporter.GetAtPath(RunnerTexturePath) as TextureImporter;
        if (baseImporter != null && newImporter != null)
        {
            var settings = new TextureImporterSettings();
            baseImporter.ReadTextureSettings(settings);
            settings.readable = false;
            newImporter.SetTextureSettings(settings);
            newImporter.maxTextureSize = baseImporter.maxTextureSize;
            newImporter.textureCompression = baseImporter.textureCompression;
            newImporter.SaveAndReimport();
        }

        return AssetDatabase.LoadAssetAtPath<Texture2D>(RunnerTexturePath);
    }

    /// <summary>Lê os pixels de uma textura do projeto, ligando "Read/Write" só durante a leitura.</summary>
    static Color32[] ReadPixels(string path, out int width, out int height)
    {
        width = height = 0;
        var importer = AssetImporter.GetAtPath(path) as TextureImporter;
        if (importer == null) return null;

        bool wasReadable = importer.isReadable;
        if (!wasReadable)
        {
            importer.isReadable = true;
            importer.SaveAndReimport();
        }

        try
        {
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (tex == null) return null;
            width = tex.width;
            height = tex.height;
            // GetPixels (e não GetPixels32) também lê texturas comprimidas
            Color[] colors = tex.GetPixels();
            var result = new Color32[colors.Length];
            for (int i = 0; i < colors.Length; i++) result[i] = colors[i];
            return result;
        }
        finally
        {
            if (!wasReadable)
            {
                importer.isReadable = false;
                importer.SaveAndReimport();
            }
        }
    }

    /// <summary>Máscara de uma parte do corpo (ilhas UV), alargada 2 pixels para não deixar costuras.</summary>
    static bool[] LoadMask(string part, int w, int h)
    {
        Color32[] px = ReadPixels(string.Format(MaskPathFormat, part), out int mw, out int mh);
        if (px == null)
        {
            Debug.LogWarning($"RunnerZombieCreator: máscara '{part}' não encontrada; essa parte fica com a cor original.");
            return null;
        }

        var mask = new bool[w * h];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int mx = x * mw / w, my = y * mh / h; // as máscaras podem ter outro tamanho
            mask[y * w + x] = px[my * mw + mx].a > 0;
        }
        return Dilate(mask, w, h, 2);
    }

    static bool[] Dilate(bool[] mask, int w, int h, int radius)
    {
        var horizontal = new bool[mask.Length];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            bool on = false;
            for (int dx = -radius; dx <= radius && !on; dx++)
            {
                int xx = x + dx;
                on = xx >= 0 && xx < w && mask[y * w + xx];
            }
            horizontal[y * w + x] = on;
        }

        var result = new bool[mask.Length];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            bool on = false;
            for (int dy = -radius; dy <= radius && !on; dy++)
            {
                int yy = y + dy;
                on = yy >= 0 && yy < h && horizontal[yy * w + x];
            }
            result[y * w + x] = on;
        }
        return result;
    }

    static bool[] Union(bool[] a, bool[] b)
    {
        if (a == null) return b;
        if (b == null) return a;
        var r = new bool[a.Length];
        for (int i = 0; i < a.Length; i++) r[i] = a[i] || b[i];
        return r;
    }

    // ---------------------------------------------------------------- Rede e cena
    static bool RegisterNetworkPrefab(GameObject prefab)
    {
        var list = AssetDatabase.LoadAssetAtPath<NetworkPrefabsList>(NetworkPrefabsPath);
        if (list == null) return false;
        foreach (NetworkPrefab entry in list.PrefabList)
            if (entry.Prefab == prefab) return false;

        list.Add(new NetworkPrefab { Prefab = prefab });
        EditorUtility.SetDirty(list);
        AssetDatabase.SaveAssets();
        return true;
    }

    static bool AssignToSpawnerInOpenScene(GameObject prefab)
    {
        var spawner = Object.FindFirstObjectByType<ZombieSpawner>();
        if (spawner == null) return false;

        Undo.RecordObject(spawner, "Ligar zombie runner ao spawner");
        spawner.runnerZombiePrefab = prefab;
        EditorUtility.SetDirty(spawner);
        EditorSceneManager.MarkSceneDirty(spawner.gameObject.scene);
        return true;
    }
}
#endif
