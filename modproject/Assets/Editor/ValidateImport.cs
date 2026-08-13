using System.Linq;
using UnityEditor;
using UnityEngine;

// Sanity check on an imported avatar: confirms the things that are easy to
// lose in a bundle -> project round trip actually survived.
// Menu: Tools > Mod Project > Validate Selected Avatar
public static class ValidateImport
{
    [MenuItem("Tools/Mod Project/Validate Selected Avatar", false, 21)]
    public static void ValidateSelected()
    {
        var path = AssetDatabase.GetAssetPath(Selection.activeObject);
        if (string.IsNullOrEmpty(path) || !path.EndsWith(".prefab"))
        {
            EditorUtility.DisplayDialog("Validate", "Select an avatar prefab first.", "OK");
            return;
        }
        Report(path);
    }

    public static void RunBatch()
    {
        var args = System.Environment.GetCommandLineArgs();
        var i = System.Array.IndexOf(args, "-prefab");
        var path = i >= 0 && i + 1 < args.Length
            ? args[i + 1]
            : AssetDatabase.FindAssets("t:Prefab", new[] { "Assets/Avatars" })
                .Select(AssetDatabase.GUIDToAssetPath).FirstOrDefault();
        if (path == null) { Debug.LogError("VALIDATE_FAIL no prefab found"); EditorApplication.Exit(2); return; }
        Report(path);
        EditorApplication.Exit(0);
    }

    static void Report(string path)
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
        if (prefab == null) { Debug.LogError("VALIDATE_FAIL cannot load " + path); return; }

        var transforms = prefab.GetComponentsInChildren<Transform>(true);
        var smrs = prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true);
        var blendShapes = smrs.Where(s => s.sharedMesh != null).Sum(s => s.sharedMesh.blendShapeCount);
        var bones = smrs.Where(s => s.bones != null).Sum(s => s.bones.Length);
        var bindposes = smrs.Where(s => s.sharedMesh != null).Sum(s => s.sharedMesh.bindposes.Length);
        var verts = smrs.Where(s => s.sharedMesh != null).Sum(s => s.sharedMesh.vertexCount);
        var mats = smrs.SelectMany(s => s.sharedMaterials).Where(m => m != null).Distinct().ToArray();
        var missingMesh = smrs.Count(s => s.sharedMesh == null);
        var missingMat = smrs.SelectMany(s => s.sharedMaterials).Count(m => m == null);

        Debug.Log(string.Format(
            "VALIDATE {0}\n" +
            "  transforms      {1}\n" +
            "  skinned meshes  {2}   (missing mesh: {3}, missing material: {4})\n" +
            "  vertices        {5}\n" +
            "  bone bindings   {6}   bindposes {7}\n" +
            "  blendshapes     {8}\n" +
            "  materials       {9}   shaders: {10}",
            path, transforms.Length, smrs.Length, missingMesh, missingMat, verts, bones, bindposes,
            blendShapes, mats.Length,
            string.Join(", ", mats.Select(m => m.shader != null ? m.shader.name : "<null>").Distinct())));

        foreach (var animator in prefab.GetComponentsInChildren<Animator>(true))
        {
            var a = animator.avatar;
            Debug.Log(string.Format("  Animator '{0}': avatar={1} valid={2} human={3} persisted={4}",
                animator.name,
                a == null ? "<none>" : a.name,
                a != null && a.isValid,
                a != null && a.isHuman,
                a != null && AssetDatabase.Contains(a)));
        }

        var missingScripts = transforms
            .Sum(t => t.GetComponents<Component>().Count(c => c == null));
        Debug.Log("  missing scripts " + missingScripts);

        var behaviours = prefab.GetComponentsInChildren<MonoBehaviour>(true)
            .Where(b => b != null).Select(b => b.GetType().Name).Distinct().OrderBy(x => x);
        Debug.Log("  MonoBehaviours  " + string.Join(", ", behaviours));

        var textures = mats.SelectMany(m =>
        {
            var ids = m.GetTexturePropertyNames();
            return ids.Select(n => m.GetTexture(n)).Where(t => t != null);
        }).Distinct().ToArray();
        Debug.Log("  bound textures  " + textures.Length + "  all persisted: " +
                  textures.All(AssetDatabase.Contains));
    }
}
