using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

// Rebuilds an imported avatar back into a .unity3d the mod can load, closing
// the loop: bundle -> editable project -> bundle.
//
// Select the avatar prefab under Assets/Avatars/ and run
// Tools > Mod Project > Build Selected Avatar. The output keeps the prefab's
// name, which is what Custom Avatars keys the in-game avatar list on, so drop
// it into Mods/Z_CustomAvatars/Avatars/ under that same name.
public static class BuildAvatarBundle
{
    const string OutDir = "Build";

    [MenuItem("Tools/Mod Project/Build Selected Avatar", true)]
    static bool ValidateBuild()
    {
        return Selection.activeObject != null &&
               PrefabUtility.GetPrefabAssetType(Selection.activeObject) != PrefabAssetType.NotAPrefab;
    }

    [MenuItem("Tools/Mod Project/Build Selected Avatar", false, 20)]
    public static void BuildSelected()
    {
        var prefabPath = AssetDatabase.GetAssetPath(Selection.activeObject);
        if (string.IsNullOrEmpty(prefabPath) || !prefabPath.EndsWith(".prefab"))
        {
            EditorUtility.DisplayDialog("Build avatar",
                "Select an avatar prefab under Assets/Avatars/ first.", "OK");
            return;
        }
        Build(prefabPath);
    }

    // Entry point for a batchmode run: -prefab "<path>" (defaults to the first
    // prefab under Assets/Avatars).
    public static void RunBatch()
    {
        var args = System.Environment.GetCommandLineArgs();
        var i = System.Array.IndexOf(args, "-prefab");
        var path = i >= 0 && i + 1 < args.Length
            ? args[i + 1]
            : AssetDatabase.FindAssets("t:Prefab", new[] { "Assets/Avatars" })
                .Select(AssetDatabase.GUIDToAssetPath).FirstOrDefault();
        if (string.IsNullOrEmpty(path))
        {
            Debug.LogError("BUILD_FAIL no prefab found under Assets/Avatars");
            EditorApplication.Exit(2);
            return;
        }
        Build(path);
        EditorApplication.Exit(0);
    }

    // bundleName overrides the output file name. Custom Avatars keys its avatar
    // list on that name, so when rebuilding an existing avatar it must match the
    // original file rather than whatever the root GameObject happens to be called.
    public static void Build(string prefabPath, string bundleName = null)
    {
        ApplyGameRenderSettings();

        var name = string.IsNullOrEmpty(bundleName)
            ? Path.GetFileNameWithoutExtension(prefabPath)
            : bundleName;
        var outDir = Path.Combine(Directory.GetCurrentDirectory(), OutDir);
        Directory.CreateDirectory(outDir);

        var build = new AssetBundleBuild
        {
            assetBundleName = name + ".unity3d",
            assetNames = new[] { prefabPath },
        };

        var manifest = BuildPipeline.BuildAssetBundles(
            outDir, new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        if (manifest == null)
        {
            Debug.LogError("BUILD_FAIL BuildAssetBundles returned null");
            return;
        }

        // Unity forces asset bundle names to lower case, but Custom Avatars
        // keys the in-game avatar list on the file name, so restore it.
        var produced = RestoreCase(outDir, name + ".unity3d");
        Debug.Log("BUILD_OK " + produced);

        ReportShaders(prefabPath);

        if (!Application.isBatchMode) EditorUtility.RevealInFinder(produced);
    }

    static string RestoreCase(string dir, string wanted)
    {
        var desired = Path.Combine(dir, wanted);
        var actual = Directory.GetFiles(dir)
            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), wanted, System.StringComparison.OrdinalIgnoreCase));
        if (actual == null || actual == desired) return desired;

        // Windows paths are case-insensitive, so rename via a temporary name.
        var temp = Path.Combine(dir, System.Guid.NewGuid().ToString("N") + ".tmp");
        File.Move(actual, temp);
        if (File.Exists(desired)) File.Delete(desired);
        File.Move(temp, desired);
        return desired;
    }

    // Whether a shader ends up with a Deferred pass decides whether the avatar
    // reacts to torches, so it is worth checking after every build. There is no
    // reliable in-editor way to ask: Shader.FindPassTagValue only reports the
    // active subshader, and ShaderData does not surface passes that a surface
    // shader generates -- both report "no Deferred pass" for shaders that
    // demonstrably have one. So list the shaders and point at the tool that
    // reads the compiled bundle, rather than emit a verdict that may be wrong.
    static void ReportShaders(string prefabPath)
    {
        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        if (prefab == null) return;

        var shaders = prefab.GetComponentsInChildren<Renderer>(true)
            .SelectMany(r => r.sharedMaterials)
            .Where(m => m != null && m.shader != null)
            .Select(m => m.shader.name)
            .Distinct()
            .OrderBy(x => x);

        Debug.Log("[BuildAvatarBundle] shaders in this build: " + string.Join(", ", shaders) +
                  "\nVerify deferred support (i.e. whether it will light from torches) with:" +
                  "\n  python fixshader.py scan \"" + Path.Combine(OutDir, Path.GetFileNameWithoutExtension(prefabPath) + ".unity3d") + "\"");
    }

    // These four are load-bearing; see CLAUDE.md in the parent folder. Each one
    // silently degrades the bundle if left at Unity's default.
    static void ApplyGameRenderSettings()
    {
        foreach (var tier in new[] { GraphicsTier.Tier1, GraphicsTier.Tier2, GraphicsTier.Tier3 })
        {
            var ts = EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.Standalone, tier);
            ts.renderingPath = RenderingPath.DeferredShading;
            ts.hdr = true;
            EditorGraphicsSettings.SetTierSettings(BuildTargetGroup.Standalone, tier, ts);
        }
        PlayerSettings.colorSpace = ColorSpace.Linear;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[]
        {
            GraphicsDeviceType.Direct3D11,
            GraphicsDeviceType.OpenGLCore,
            GraphicsDeviceType.Vulkan,
        });
        KeepAllVariants();
    }

    static void KeepAllVariants()
    {
        var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset");
        if (assets == null || assets.Length == 0) return;
        var so = new SerializedObject(assets[0]);
        Set(so, "m_LightmapStripping", 1);
        Set(so, "m_FogStripping", 1);
        foreach (var p in new[]
        {
            "m_LightmapKeepPlain", "m_LightmapKeepDirCombined", "m_LightmapKeepDynamicPlain",
            "m_LightmapKeepDynamicDirCombined", "m_LightmapKeepShadowMask", "m_LightmapKeepSubtractive",
            "m_FogKeepLinear", "m_FogKeepExp", "m_FogKeepExp2",
        })
        {
            var prop = so.FindProperty(p);
            if (prop != null) prop.boolValue = true;
        }
        so.ApplyModifiedProperties();
        AssetDatabase.SaveAssets();
    }

    static void Set(SerializedObject so, string name, int value)
    {
        var p = so.FindProperty(name);
        if (p != null) p.intValue = value;
    }
}
