using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Adjusts the toon outline across a whole avatar at once, so it can be tuned
// in the editor instead of re-running the fixshader pipeline for every change.
//
// Only touches materials that actually declare the properties, so it is safe to
// point at a mixed selection.
//
// Menu: Tools > Mod Project > Outline Settings
public class OutlineSettings : EditorWindow
{
    const string OutlineColor = "_OutlineColor";
    const string OutlineWidth = "_OutlineWidth";
    const string FlatLift = "_FlatLift";

    Color color = Color.black;
    float width = 0.0015f;
    float flatLift = 0.25f;
    bool applyColor = true;
    bool applyWidth = true;
    bool applyFlatLift = false;

    [MenuItem("Tools/Mod Project/Outline Settings", false, 40)]
    static void Open()
    {
        GetWindow<OutlineSettings>(true, "Outline Settings").minSize = new Vector2(340, 260);
    }

    void OnGUI()
    {
        EditorGUILayout.HelpBox(
            "Select an avatar prefab, a folder, or materials, then Apply.\n\n" +
            "Outline colour is emitted directly, so in a Linear project a mid grey " +
            "reads much lighter than it looks in the swatch. Black is the usual choice.",
            MessageType.Info);

        EditorGUILayout.Space();

        applyColor = EditorGUILayout.BeginToggleGroup("Outline colour", applyColor);
        color = EditorGUILayout.ColorField("Colour", color);
        EditorGUILayout.EndToggleGroup();

        applyWidth = EditorGUILayout.BeginToggleGroup("Outline width", applyWidth);
        width = EditorGUILayout.Slider("Width", width, 0f, 0.02f);
        EditorGUILayout.LabelField(" ", "0 disables the outline pass", EditorStyles.miniLabel);
        EditorGUILayout.EndToggleGroup();

        applyFlatLift = EditorGUILayout.BeginToggleGroup("Flat shade lift", applyFlatLift);
        flatLift = EditorGUILayout.Slider("Lift", flatLift, 0f, 1f);
        EditorGUILayout.LabelField(" ", "higher = flatter, more toon; 0 = plain PBR", EditorStyles.miniLabel);
        EditorGUILayout.EndToggleGroup();

        EditorGUILayout.Space();

        var materials = Gather();
        EditorGUILayout.LabelField("Matching materials", materials.Count.ToString());

        using (new EditorGUI.DisabledScope(materials.Count == 0))
        {
            if (GUILayout.Button("Apply", GUILayout.Height(28))) Apply(materials);
        }
    }

    // Materials reachable from the current selection: prefabs and their
    // renderers, folders, or materials picked directly.
    List<Material> Gather()
    {
        var found = new HashSet<Material>();

        foreach (var obj in Selection.objects)
        {
            if (obj is Material mat) { found.Add(mat); continue; }

            if (obj is GameObject go)
            {
                foreach (var r in go.GetComponentsInChildren<Renderer>(true))
                    foreach (var m in r.sharedMaterials)
                        if (m != null) found.Add(m);
                continue;
            }

            var path = AssetDatabase.GetAssetPath(obj);
            if (!string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path))
                foreach (var guid in AssetDatabase.FindAssets("t:Material", new[] { path }))
                {
                    var m = AssetDatabase.LoadAssetAtPath<Material>(AssetDatabase.GUIDToAssetPath(guid));
                    if (m != null) found.Add(m);
                }
        }

        return found.Where(m =>
            (applyColor && m.HasProperty(OutlineColor)) ||
            (applyWidth && m.HasProperty(OutlineWidth)) ||
            (applyFlatLift && m.HasProperty(FlatLift))).ToList();
    }

    void Apply(List<Material> materials)
    {
        Undo.RecordObjects(materials.ToArray(), "Outline settings");
        var changed = 0;

        foreach (var m in materials)
        {
            var touched = false;
            if (applyColor && m.HasProperty(OutlineColor)) { m.SetColor(OutlineColor, color); touched = true; }
            if (applyWidth && m.HasProperty(OutlineWidth)) { m.SetFloat(OutlineWidth, width); touched = true; }
            if (applyFlatLift && m.HasProperty(FlatLift)) { m.SetFloat(FlatLift, flatLift); touched = true; }
            if (touched) { EditorUtility.SetDirty(m); changed++; }
        }

        AssetDatabase.SaveAssets();
        Debug.Log("[OutlineSettings] updated " + changed + " material(s)");
    }
}
