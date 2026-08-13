using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Turns a shipped .unity3d avatar bundle back into an editable Unity project:
// native mesh assets with their skinning, blendshapes and bindposes intact, a
// real humanoid Avatar, PNG textures with sane import settings, .mat files and
// a self-contained prefab. After this runs the bundle is no longer needed --
// nothing references it.
//
// The one thing that cannot come back is shader *source*. Bundles store
// compiled bytecode per graphics API, not code, so `VRM/MToon` can be rendered
// from a bundle but never recovered as a .shader file. Install UniVRM (which
// is where MToon actually comes from) and this will bind materials to the real
// thing; otherwise it falls back and says so.
//
// Menu: Tools > Mod Project > Import Avatar Bundle…
public static class ImportAvatarBundle
{
    const string ImportRoot = "Assets/Avatars";

    // Fallbacks, in order, used only when a material's original shader is not
    // present in the project. The original is always preferred so an avatar
    // authored against Standard does not silently come back as MToon.
    static readonly string[] OpaqueShaderCandidates =
    {
        "FixShader/AvatarOpaque",         // deferred-capable stand-in
        "Standard",
    };

    static readonly string[] TransparentShaderCandidates =
    {
        "FixShader/AvatarTransparent",
        "Standard",
    };

    [MenuItem("Tools/Mod Project/Import Avatar Bundle…", false, 0)]
    public static void ImportDialog()
    {
        var start = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "samples"));
        if (!Directory.Exists(start)) start = Application.dataPath;
        var path = EditorUtility.OpenFilePanel("Import avatar bundle", start, "unity3d");
        if (!string.IsNullOrEmpty(path)) Import(path);
    }

    // Entry point for a batchmode run: -bundle "<path>"
    public static void RunBatch()
    {
        var args = Environment.GetCommandLineArgs();
        var idx = Array.IndexOf(args, "-bundle");
        if (idx < 0 || idx + 1 >= args.Length)
        {
            Debug.LogError("IMPORT_FAIL missing -bundle <path>");
            EditorApplication.Exit(2);
            return;
        }
        try
        {
            Import(args[idx + 1]);
            EditorApplication.Exit(0);
        }
        catch (Exception e)
        {
            Debug.LogError("IMPORT_FAIL " + e);
            EditorApplication.Exit(3);
        }
    }

    public static void Import(string bundlePath)
    {
        if (!File.Exists(bundlePath)) throw new FileNotFoundException(bundlePath);

        // A bundle can only be open once per session.
        foreach (var b in AssetBundle.GetAllLoadedAssetBundles().ToList()) b.Unload(false);

        var bundle = AssetBundle.LoadFromFile(bundlePath);
        if (bundle == null) throw new Exception("Unity could not open bundle: " + bundlePath);

        var name = Path.GetFileNameWithoutExtension(bundlePath);
        var root = ImportRoot + "/" + name;
        foreach (var sub in new[] { "", "/Meshes", "/Textures", "/Materials" })
            Directory.CreateDirectory(root + sub);
        AssetDatabase.Refresh();

        try
        {
            var textures = ImportTextures(bundle, root + "/Textures");
            var meshes = ImportMeshes(bundle, root + "/Meshes");
            var materials = ImportMaterials(bundle, root + "/Materials", textures);
            BuildPrefabs(bundle, root, meshes, materials);
        }
        finally
        {
            EditorUtility.ClearProgressBar();
            bundle.Unload(true);   // safe: everything has been copied out
        }

        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        WarnAboutMissingScripts(root);
        Debug.Log("IMPORT_OK " + root);
    }

    // ---------------------------------------------------------------- textures

    static Dictionary<Texture, Texture2D> ImportTextures(AssetBundle bundle, string dir)
    {
        var map = new Dictionary<Texture, Texture2D>();
        var source = bundle.LoadAllAssets<Texture2D>();

        for (var i = 0; i < source.Length; i++)
        {
            var tex = source[i];
            EditorUtility.DisplayProgressBar("Importing", "Texture: " + tex.name, (float)i / source.Length);
            var path = dir + "/" + Sanitize(tex.name) + ".png";
            var hasAlpha = FormatHasAlpha(tex.format);
            File.WriteAllBytes(path, ToPng(tex));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);

            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer != null)
            {
                importer.textureType = TextureImporterType.Default;
                importer.sRGBTexture = true;
                // Extraction always writes an alpha channel, so without this
                // every texture would keep it and compress to DXT5 -- double the
                // VRAM of DXT1 for no gain on fully opaque art.
                importer.alphaSource = hasAlpha
                    ? TextureImporterAlphaSource.FromInput
                    : TextureImporterAlphaSource.None;
                importer.alphaIsTransparency = hasAlpha;
                importer.mipmapEnabled = true;
                importer.wrapMode = tex.wrapMode;
                importer.filterMode = tex.filterMode;
                importer.anisoLevel = Mathf.Max(1, tex.anisoLevel);
                // Never downscale below what shipped.
                importer.maxTextureSize = Mathf.Max(tex.width, tex.height) <= 2048 ? 2048 : 4096;
                importer.SaveAndReimport();
            }

            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (imported != null) map[tex] = imported;
        }
        return map;
    }

    // Whether the shipped texture was authored with an alpha channel, taken from
    // its compressed format rather than by inspecting pixels.
    //
    // Scanning decoded pixels looks more rigorous but is wrong here: DXT1/BC1
    // has a 1-bit punch-through alpha mode, so decoding a perfectly opaque DXT1
    // texture can still yield stray non-opaque texels. That misreads every
    // opaque texture as needing alpha and pushes them all to DXT5, doubling
    // texture memory. The source format already records the intent.
    static bool FormatHasAlpha(TextureFormat format)
    {
        switch (format)
        {
            case TextureFormat.DXT1:
            case TextureFormat.DXT1Crunched:
            case TextureFormat.RGB24:
            case TextureFormat.RGB565:
            case TextureFormat.BC4:
            case TextureFormat.BC5:
            case TextureFormat.BC6H:
            case TextureFormat.ETC_RGB4:
            case TextureFormat.ETC2_RGB:
            case TextureFormat.PVRTC_RGB2:
            case TextureFormat.PVRTC_RGB4:
                return false;
            default:
                return true;
        }
    }

    // Bundle textures are not CPU-readable, so round-trip through a RenderTexture.
    static byte[] ToPng(Texture2D source)
    {
        var rt = RenderTexture.GetTemporary(source.width, source.height, 0,
            RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        var previous = RenderTexture.active;
        try
        {
            Graphics.Blit(source, rt);
            RenderTexture.active = rt;
            var readable = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false);
            readable.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
            readable.Apply();
            var png = readable.EncodeToPNG();
            UnityEngine.Object.DestroyImmediate(readable);
            return png;
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    // ------------------------------------------------------------------ meshes

    static Dictionary<Mesh, Mesh> ImportMeshes(AssetBundle bundle, string dir)
    {
        var map = new Dictionary<Mesh, Mesh>();
        var source = bundle.LoadAllAssets<Mesh>();
        for (var i = 0; i < source.Length; i++)
        {
            EditorUtility.DisplayProgressBar("Importing", "Mesh: " + source[i].name, (float)i / source.Length);
            // Instantiate deep-copies vertices, bone weights, bindposes and
            // every blendshape frame, so the skinning survives intact.
            var copy = UnityEngine.Object.Instantiate(source[i]);
            copy.name = source[i].name;
            AssetDatabase.CreateAsset(copy, dir + "/" + Sanitize(source[i].name) + ".asset");
            map[source[i]] = copy;
        }
        return map;
    }

    // --------------------------------------------------------------- materials

    static Dictionary<Material, Material> ImportMaterials(
        AssetBundle bundle, string dir, Dictionary<Texture, Texture2D> textures)
    {
        var map = new Dictionary<Material, Material>();
        var reported = new HashSet<string>();

        foreach (var src in bundle.LoadAllAssets<Material>())
        {
            var blended = IsTransparent(src);
            var copy = new Material(ResolveShader(src, blended, reported)) { name = src.name };
            PortProperties(src, copy, textures);
            copy.renderQueue = src.renderQueue;
            foreach (var kw in src.shaderKeywords)
                if (Array.IndexOf(copy.shader.keywordSpace.keywordNames, kw) >= 0)
                    copy.EnableKeyword(kw);
            AssetDatabase.CreateAsset(copy, dir + "/" + Sanitize(src.name) + ".mat");
            map[src] = copy;
        }
        return map;
    }

    // Copy by the destination shader's property list, so this works no matter
    // which shader the materials land on.
    static void PortProperties(Material src, Material dst, Dictionary<Texture, Texture2D> textures)
    {
        var shader = dst.shader;
        for (var i = 0; i < ShaderUtil.GetPropertyCount(shader); i++)
        {
            var prop = ShaderUtil.GetPropertyName(shader, i);
            if (!src.HasProperty(prop)) continue;
            switch (ShaderUtil.GetPropertyType(shader, i))
            {
                case ShaderUtil.ShaderPropertyType.Color:
                    dst.SetColor(prop, src.GetColor(prop));
                    break;
                case ShaderUtil.ShaderPropertyType.Vector:
                    dst.SetVector(prop, src.GetVector(prop));
                    break;
                case ShaderUtil.ShaderPropertyType.Float:
                case ShaderUtil.ShaderPropertyType.Range:
                    dst.SetFloat(prop, src.GetFloat(prop));
                    break;
                case ShaderUtil.ShaderPropertyType.TexEnv:
                    var tex = src.GetTexture(prop);
                    if (tex != null && textures.TryGetValue(tex, out var imported))
                        dst.SetTexture(prop, imported);
                    dst.SetTextureScale(prop, src.GetTextureScale(prop));
                    dst.SetTextureOffset(prop, src.GetTextureOffset(prop));
                    break;
            }
        }
    }

    static bool IsTransparent(Material m)
    {
        if (m.renderQueue >= 3000) return true;
        foreach (var key in new[] { "_BlendMode", "_Mode" })
            if (m.HasProperty(key) && (m.GetFloat(key) == 2f || m.GetFloat(key) == 3f)) return true;
        return m.shaderKeywords.Contains("_ALPHABLEND_ON");
    }

    // Keep each material on the shader it actually shipped with, when the
    // project has that shader. Shader *source* is not recoverable from a
    // bundle, so this only succeeds for shaders that exist here already:
    // Unity built-ins like Standard, or VRM/MToon once UniVRM is installed.
    static Shader ResolveShader(Material src, bool blended, HashSet<string> reported)
    {
        var original = src.shader != null ? src.shader.name : null;
        if (!string.IsNullOrEmpty(original))
        {
            var exact = Shader.Find(original);
            if (exact != null) return exact;

            if (reported.Add(original))
            {
                var hint = original == "VRM/MToon"
                    ? " Install UniVRM (which is where MToon comes from) and re-run the import to keep it."
                    : string.Empty;
                Debug.LogWarning(
                    "[ImportAvatarBundle] '" + original + "' is not in this project, so materials using it " +
                    "were bound to a fallback. Shader source cannot be recovered from a bundle." + hint);
            }
        }
        return FindFirst(blended ? TransparentShaderCandidates : OpaqueShaderCandidates);
    }

    static Shader FindFirst(string[] candidates)
    {
        foreach (var n in candidates)
        {
            var s = Shader.Find(n);
            if (s != null) return s;
        }
        return Shader.Find("Standard");
    }

    // ----------------------------------------------------------------- prefabs

    static void BuildPrefabs(AssetBundle bundle, string dir,
        Dictionary<Mesh, Mesh> meshes, Dictionary<Material, Material> materials)
    {
        // Avatars are shared between roots (the body and the first-person arms
        // point at the same one). Saving per-Animator would CreateAsset twice at
        // one path, destroying the object the earlier Animator now references
        // and silently leaving it with no rig.
        var savedAvatars = new Dictionary<Avatar, Avatar>();

        foreach (var source in bundle.LoadAllAssets<GameObject>())
        {
            var instance = UnityEngine.Object.Instantiate(source);
            instance.name = source.name;
            try
            {
                foreach (var smr in instance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    if (smr.sharedMesh != null && meshes.TryGetValue(smr.sharedMesh, out var m))
                        smr.sharedMesh = m;
                    smr.sharedMaterials = Remap(smr.sharedMaterials, materials);
                }
                foreach (var mf in instance.GetComponentsInChildren<MeshFilter>(true))
                    if (mf.sharedMesh != null && meshes.TryGetValue(mf.sharedMesh, out var m))
                        mf.sharedMesh = m;
                foreach (var mr in instance.GetComponentsInChildren<MeshRenderer>(true))
                    mr.sharedMaterials = Remap(mr.sharedMaterials, materials);

                SaveAvatars(instance, dir, savedAvatars);
                RebindScripts(instance);

                PrefabUtility.SaveAsPrefabAsset(instance, dir + "/" + Sanitize(source.name) + ".prefab");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }
        }
    }

    static Material[] Remap(Material[] mats, Dictionary<Material, Material> map)
    {
        return mats.Select(x => x != null && map.TryGetValue(x, out var m) ? m : x).ToArray();
    }

    // Components loaded out of a bundle reference that bundle's MonoScript.
    // The types resolve fine while the bundle is open, but saving a prefab
    // writes the bundle-local reference, which dangles the moment the bundle is
    // unloaded -- the components then read as "missing script" and are dropped
    // from anything rebuilt. Repointing m_Script at the project's own MonoScript
    // for the same type fixes that while leaving every other serialized field,
    // including the spring bones' Transform references, untouched.
    static void RebindScripts(GameObject instance)
    {
        var scripts = ProjectScripts();
        var rebound = 0;

        foreach (var mb in instance.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (mb == null) continue;
            if (!scripts.TryGetValue(mb.GetType(), out var script)) continue;

            var so = new SerializedObject(mb);
            var prop = so.FindProperty("m_Script");
            if (prop == null || prop.objectReferenceValue == script) continue;
            prop.objectReferenceValue = script;
            so.ApplyModifiedPropertiesWithoutUndo();
            rebound++;
        }

        if (rebound > 0)
            Debug.Log("[ImportAvatarBundle] rebound " + rebound + " script reference(s) to project assemblies");
    }

    static Dictionary<Type, MonoScript> ProjectScripts()
    {
        var map = new Dictionary<Type, MonoScript>();

        // Types from .cs files in the project.
        foreach (var guid in AssetDatabase.FindAssets("t:MonoScript"))
        {
            var ms = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid));
            var cls = ms != null ? ms.GetClass() : null;
            if (cls != null) map[cls] = ms;
        }

        // Types from managed plugins, whose MonoScripts are sub-assets of the dll.
        foreach (var path in AssetDatabase.GetAllAssetPaths())
        {
            if (!path.StartsWith("Assets/") || !path.EndsWith(".dll")) continue;
            foreach (var obj in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                var ms = obj as MonoScript;
                var cls = ms != null ? ms.GetClass() : null;
                if (cls != null) map[cls] = ms;
            }
        }
        return map;
    }

    // The humanoid Avatar has to become a project asset too, or the prefab's
    // Animator loses its rig the moment the bundle goes away.
    static void SaveAvatars(GameObject instance, string dir, Dictionary<Avatar, Avatar> cache)
    {
        foreach (var animator in instance.GetComponentsInChildren<Animator>(true))
        {
            var avatar = animator.avatar;
            if (avatar == null) continue;

            if (cache.TryGetValue(avatar, out var already))
            {
                animator.avatar = already;
                continue;
            }

            Avatar saved = null;
            try
            {
                var copy = UnityEngine.Object.Instantiate(avatar);
                copy.name = avatar.name;
                AssetDatabase.CreateAsset(copy, dir + "/" + Sanitize(avatar.name) + ".asset");
                saved = copy;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[ImportAvatarBundle] could not copy Avatar '" + avatar.name +
                                 "' (" + e.GetType().Name + "); rebuilding from its HumanDescription");
                try
                {
                    var rebuilt = avatar.isHuman
                        ? AvatarBuilder.BuildHumanAvatar(instance, avatar.humanDescription)
                        : AvatarBuilder.BuildGenericAvatar(instance, "");
                    rebuilt.name = avatar.name;
                    AssetDatabase.CreateAsset(rebuilt, dir + "/" + Sanitize(avatar.name) + ".asset");
                    saved = rebuilt;
                }
                catch (Exception e2)
                {
                    Debug.LogError("[ImportAvatarBundle] Avatar rebuild failed: " + e2.Message);
                }
            }

            if (saved != null)
            {
                cache[avatar] = saved;
                animator.avatar = saved;
            }
        }
    }

    // A MonoBehaviour whose type cannot be resolved imports as a "missing
    // script" and is then dropped from any bundle rebuilt out of this project,
    // silently losing spring bones. Unity disables managed plugins for the
    // Editor platform by default, which is exactly how that happens.
    static void WarnAboutMissingScripts(string root)
    {
        foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { root }))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) continue;

            var missing = prefab.GetComponentsInChildren<Transform>(true)
                .Sum(t => t.GetComponents<Component>().Count(c => c == null));
            if (missing == 0) continue;

            Debug.LogWarning(string.Format(
                "[ImportAvatarBundle] {0} has {1} unresolved script component(s). The assembly " +
                "defining them is not loaded — check that Assets/Plugins/VRoidModSpringBones.dll " +
                "is enabled for the Editor platform in its import settings, then re-run the import. " +
                "Building now would drop those components.", Path.GetFileName(path), missing));
        }
    }

    static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return string.IsNullOrEmpty(s) ? "unnamed" : s;
    }
}
