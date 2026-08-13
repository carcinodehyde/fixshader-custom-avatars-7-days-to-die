using System.IO;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

// Builds the donor bundle: nothing but the two replacement shaders and one
// material per shader. The materials exist so both compile paths survive into
// the bundle and so fixshader.py has a well-formed property block to clone;
// they are never shipped themselves.
//
// Run from fixshader.py:  python fixshader.py build
public static class BuildDonor
{
    const string OpaqueShader      = "FixShader/AvatarOpaque";
    const string TransparentShader = "FixShader/AvatarTransparent";
    const string BundleName        = "shaderdonor.unity3d";

    [MenuItem("Build/Build Donor Bundle")]
    public static void Build()
    {
        // Without a deferred tier Unity strips the DEFERRED pass at build time
        // and we would ship exactly the bug this tool exists to fix.
        foreach (var tier in new[] { GraphicsTier.Tier1, GraphicsTier.Tier2, GraphicsTier.Tier3 })
        {
            var ts = EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.Standalone, tier);
            ts.renderingPath = RenderingPath.DeferredShading;
            ts.hdr = true;
            EditorGraphicsSettings.SetTierSettings(BuildTargetGroup.Standalone, tier, ts);
        }
        PlayerSettings.colorSpace = ColorSpace.Linear;

        // Match the graphics APIs the working game bundles were built with.
        // Building D3D11-only breaks anyone launching with -force-vulkan or
        // -force-glcore, who would get an unrendered or pink model.
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[]
        {
            GraphicsDeviceType.Direct3D11,
            GraphicsDeviceType.OpenGLCore,
            GraphicsDeviceType.Vulkan,
        });

        KeepAllVariants();
        AssetDatabase.Refresh();

        var shOpaque      = Shader.Find(OpaqueShader);
        var shTransparent = Shader.Find(TransparentShader);
        if (shOpaque == null)      { Fail("missing shader " + OpaqueShader); return; }
        if (shTransparent == null) { Fail("missing shader " + TransparentShader); return; }

        if (!AssetDatabase.IsValidFolder("Assets/Materials"))
            AssetDatabase.CreateFolder("Assets", "Materials");

        MakeMaterial(shOpaque, "Assets/Materials/DonorOpaque.mat", m =>
        {
            m.SetFloat("_Cutoff", 0.5f);
            m.SetFloat("_Glossiness", 0.1f);
            m.SetFloat("_Metallic", 0f);
            m.SetFloat("_Cull", 0f);
            m.SetFloat("_FlatLift", 0.25f);
            m.renderQueue = 2450;
        });

        MakeMaterial(shTransparent, "Assets/Materials/DonorTransparent.mat", m =>
        {
            m.SetFloat("_Glossiness", 0.1f);
            m.SetFloat("_Metallic", 0f);
            m.SetFloat("_Cull", 0f);
            m.SetFloat("_FlatLift", 0.25f);
            m.renderQueue = 3000;
        });

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        var outDir = Path.Combine(Directory.GetCurrentDirectory(), "Build");
        Directory.CreateDirectory(outDir);

        var build = new AssetBundleBuild
        {
            assetBundleName = BundleName,
            assetNames = new[]
            {
                "Assets/Shaders/AvatarOpaque.shader",
                "Assets/Shaders/AvatarTransparent.shader",
                "Assets/Materials/DonorOpaque.mat",
                "Assets/Materials/DonorTransparent.mat",
            }
        };

        var manifest = BuildPipeline.BuildAssetBundles(
            outDir, new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.StandaloneWindows64);

        if (manifest == null) { Fail("BuildAssetBundles returned null"); return; }

        Debug.Log("DONOR_OK " + Path.Combine(outDir, BundleName));
        EditorApplication.Exit(0);
    }

    // This project has no scenes, so Unity's "automatic" variant stripping has
    // nothing to infer from and drops fog and lightmap variants. Games render
    // fog, so those variants have to survive.
    static void KeepAllVariants()
    {
        var assets = AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/GraphicsSettings.asset");
        if (assets == null || assets.Length == 0) { Debug.LogWarning("DONOR_WARN no GraphicsSettings asset"); return; }

        var so = new SerializedObject(assets[0]);
        SetInt(so, "m_LightmapStripping", 1);   // 1 = Custom
        SetInt(so, "m_FogStripping", 1);
        foreach (var p in new[]
        {
            "m_LightmapKeepPlain", "m_LightmapKeepDirCombined", "m_LightmapKeepDynamicPlain",
            "m_LightmapKeepDynamicDirCombined", "m_LightmapKeepShadowMask", "m_LightmapKeepSubtractive",
            "m_FogKeepLinear", "m_FogKeepExp", "m_FogKeepExp2",
        }) SetBool(so, p, true);
        so.ApplyModifiedProperties();
        AssetDatabase.SaveAssets();
    }

    static void SetInt(SerializedObject so, string name, int value)
    {
        var p = so.FindProperty(name);
        if (p == null) { Debug.LogWarning("DONOR_WARN missing property " + name); return; }
        p.intValue = value;
    }

    static void SetBool(SerializedObject so, string name, bool value)
    {
        var p = so.FindProperty(name);
        if (p == null) { Debug.LogWarning("DONOR_WARN missing property " + name); return; }
        p.boolValue = value;
    }

    static void MakeMaterial(Shader shader, string path, System.Action<Material> configure)
    {
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.shader = shader;
        configure(mat);
        EditorUtility.SetDirty(mat);
    }

    static void Fail(string message)
    {
        Debug.LogError("DONOR_FAIL " + message);
        EditorApplication.Exit(2);
    }
}
