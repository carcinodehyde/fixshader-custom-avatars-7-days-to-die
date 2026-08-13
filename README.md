# fixshader

Make Unity asset-bundle mods light correctly in games that render **deferred**.

Mod avatars ripped from VRM / VRChat / MMD pipelines usually ship forward-only
shaders — `VRM/MToon` above all. They look right in a preview window and wrong
in game: lit by the sun, ignored by torches and every other dynamic light.

This edits the bundle in place at the object level. Meshes, skinning,
blendshapes, bones, animators and prefab hierarchies are never touched.

    pip install UnityPy

## Which command do I want?

**Start with `tune`.** It changes material values only and leaves the shader
alone, so the toon look, outline and colours survive untouched.

    python fixshader.py tune MyAvatar.unity3d --in-place

A forward-only shader already receives the main directional light. What it
loses are the *other* lights, because Unity delivers non-"Important" point
lights as vertex/SH light and MToon scales that whole term by
`_IndirectLightIntensity` — which VRM exports habitually author at `0.1`.
`tune` raises it to `1.0`. Adjust with `--set _IndirectLightIntensity=0.6`,
or set any other material float the same way.

**Use `fix` only if that is not enough.** It swaps in a deferred-capable
shader: lighting from every source becomes genuinely correct, but Unity's
deferred path has a fixed PBR lighting model, so the toon ramp is gone and the
result reads flatter and more muted than the original.

    python fixshader.py scan "path/to/Mods/SomeMod/Avatars"
    python fixshader.py fix  MyAvatar.unity3d --in-place --albedo 1.0

Both write a `.bak` next to the file with `--in-place`. Add `--dry-run` to see
the plan first.

## Commands

| | |
|---|---|
| `scan <bundle\|dir\|glob>` | report which bundles have forward-only shaders |
| `tune <target> [--set K=V]` | change material floats, keep the shader |
| `fix <target>` | replace the shader with a deferred-capable one |
| `build` | recompile the replacement shaders with Unity |

Useful `fix` flags: `--flat-lift` (0.25 default; higher is flatter and more
toon, 0 is plain PBR), `--outline-color` (black by default; `source` keeps the
original, or pass `#RRGGBB` / `r,g,b`), `--outline-width 0` to drop the outline
pass, `--cull` to override the per-material cull mode, `-o DIR` to write
elsewhere.

**The best results come from pairing this with `modproject`:** run `fix`, import
the result there, and build the final bundle from Unity. `fixshader` does what
Unity cannot (rewriting a compiled bundle), Unity does what it should (emitting
the shipped bundle).

`scan` judges purely on whether a shader has a deferred pass, so a bundle you
deliberately kept on MToon and `tune`d still reports `NEEDS FIX`. That is
expected.

## Editing an avatar in Unity

`modproject/` is a Unity project that turns a `.unity3d` back into editable
assets and builds a new one from them — the authoring route, rather than
patching a shipped file.

Add it in Unity Hub (Unity 2022.3.54f1), then **Tools > Mod Project > Import
Avatar Bundle…**. You get meshes with their skinning and blendshapes, PNG
textures, `.mat` files, a humanoid Avatar and a prefab, none of which reference
the original bundle. Edit, then **Build Selected Avatar**.

Install [UniVRM](https://github.com/vrm-c/UniVRM) first if you want materials
bound to the genuine `VRM/MToon`; shader source cannot be recovered from a
bundle, so without it the importer falls back to the shaders in this repo. See
`modproject/README.md`.

## Rebuilding the shaders

Only needed if you edit `shaders/Assets/Shaders/`. Requires the Unity Editor
version matching your target game (2022.3.54f1 for 7 Days to Die).

    python fixshader.py build [--unity "C:/.../Unity.exe"]

Unity is located automatically from Unity Hub, preferring the version that
matches the bundles in `samples/`. The build settings in
`Assets/Editor/BuildDonor.cs` are load-bearing — see `CLAUDE.md`.
