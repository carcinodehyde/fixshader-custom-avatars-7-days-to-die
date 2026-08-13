using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Imports every .unity3d in a folder and builds each one back out, in a single
// editor session. Ten cold Unity starts for five avatars is most of the wall
// clock, so batching matters.
//
// Batchmode: -executeMethod BatchPipeline.RunBatch -input "<folder of bundles>"
public static class BatchPipeline
{
    public static void RunBatch()
    {
        var args = Environment.GetCommandLineArgs();
        var i = Array.IndexOf(args, "-input");
        if (i < 0 || i + 1 >= args.Length)
        {
            Debug.LogError("BATCH_FAIL missing -input <folder>");
            EditorApplication.Exit(2);
            return;
        }

        var input = args[i + 1];
        if (!Directory.Exists(input))
        {
            Debug.LogError("BATCH_FAIL not a folder: " + input);
            EditorApplication.Exit(2);
            return;
        }

        var bundles = Directory.GetFiles(input, "*.unity3d").OrderBy(x => x).ToArray();
        if (bundles.Length == 0)
        {
            Debug.LogError("BATCH_FAIL no .unity3d in " + input);
            EditorApplication.Exit(2);
            return;
        }

        var failures = 0;
        foreach (var bundle in bundles)
        {
            var name = Path.GetFileNameWithoutExtension(bundle);
            try
            {
                Debug.Log("BATCH_IMPORT " + name);
                ImportAvatarBundle.Import(bundle);

                var folder = "Assets/Avatars/" + name;
                var prefabs = AssetDatabase.FindAssets("t:Prefab", new[] { folder })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .OrderBy(x => x)
                    .ToArray();

                if (prefabs.Length == 0)
                {
                    Debug.LogError("BATCH_FAIL no prefab produced for " + name);
                    failures++;
                    continue;
                }
                if (prefabs.Length > 1)
                {
                    Debug.LogWarning("BATCH " + name + ": " + prefabs.Length +
                                     " prefabs produced; building the first (" + prefabs[0] + ")");
                }

                // Keep the original bundle's file name, not the prefab's.
                BuildAvatarBundle.Build(prefabs[0], name);
            }
            catch (Exception e)
            {
                Debug.LogError("BATCH_FAIL " + name + ": " + e);
                failures++;
            }
        }

        Debug.Log(string.Format("BATCH_DONE {0} of {1} bundle(s)", bundles.Length - failures, bundles.Length));
        EditorApplication.Exit(failures == 0 ? 0 : 1);
    }
}
