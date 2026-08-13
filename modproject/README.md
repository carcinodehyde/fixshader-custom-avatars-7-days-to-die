# Avatar mod project

A Unity 2022.3.54f1 project for working on a Custom Avatars avatar **as its
author would**: real editable assets in `Assets/`, edit them, build a new
`.unity3d`.

Add this folder in Unity Hub (*Add project from disk*) and open it with
**2022.3.54f1** — the version the mod's bundles were built with.

## Importing an avatar

**Tools > Mod Project > Import Avatar Bundle…** and pick a `.unity3d`. The
picker starts in `../samples`; the mod's own avatars live in
`<7 Days To Die>/Mods/Z_CustomAvatars/Avatars/`.

Everything lands under `Assets/Avatars/<name>/`:

```
GF2SoppoDefault.prefab      the avatar, ready to drop in a scene
VrmAvatar.asset             humanoid Avatar (shared by body and arms)
Meshes/    17 × .asset      skinning, bindposes and blendshapes intact
Textures/  11 × .png        sRGB, alpha-as-transparency, mipmapped
Materials/ 27 × .mat        values ported from the originals
```

Nothing references the bundle afterwards — it is fully self-contained. The
import is idempotent, so re-running it after installing UniVRM (below) is
fine.

For the sample avatar this reproduces the source exactly: 63 blendshapes,
74,829 vertices, 756 bone bindings, 817 transforms, both Animators bound to a
valid humanoid Avatar, and the `VRoidSpringBone` / `VRoidAvatarMetadata`
components resolved rather than left as missing scripts.

Check any import with **Tools > Mod Project > Validate Selected Avatar**.

## About the shaders

Each material keeps **the shader it actually shipped with**, whenever that
shader exists in the project. An avatar authored against `Standard` comes back
on `Standard`; one authored against `VRM/MToon` comes back on MToon once UniVRM
is installed.

Shader **source cannot be recovered from a bundle** — bundles store compiled
bytecode per graphics API, not code — so that only works for shaders already
present here: Unity built-ins, or MToon via **UniVRM**, which is where it comes
from in the first place. Install it (`https://github.com/vrm-c/UniVRM` releases,
or the package manager) and re-run the import; every property is carried across.

When the original is missing the importer falls back to
`FixShader/AvatarOpaque` / `FixShader/AvatarTransparent` (in `Assets/Shaders/`,
from the parent `fixshader` tool), then `Standard`, and logs which shader was
unavailable.

## Seeing the lighting bug in the editor

This project is set up Deferred + Linear on purpose, matching the game, and
that is enough to reproduce the whole problem on the desktop: put an
MToon avatar and a Standard avatar in a scene with a point light, and the
Standard one lights up while the MToon one ignores it.

That is the bug, in miniature. **MToon has no deferred pass**, so it never
reaches the G-buffer; it still receives the main directional light and its
shadows through Unity's forward fallback, which is why it looks fine until a
point light is involved. `FixShader/AvatarOpaque` does have a deferred pass, at
the cost of Unity's fixed PBR lighting model instead of a toon ramp.

Switch the camera to Forward and the difference vanishes — which is exactly why
this is easy to miss when authoring. See `CLAUDE.md` in the parent folder.

## Doing several avatars at once

Importing and building one avatar at a time means two cold Unity starts each,
which dominates the wall clock. `BatchPipeline` does the whole set in one
session:

    "<Unity>/Editor/Unity.exe" -batchmode -nographics -quit \
      -projectPath modproject -executeMethod BatchPipeline.RunBatch \
      -input "<absolute path>/staging" -logFile batch.log

Every `.unity3d` in the input folder is imported and built straight back out to
`Build/`, named after the **source file** rather than the prefab — Custom
Avatars keys its avatar list on the file name.

## Tuning the toon look

**Tools > Mod Project > Outline Settings** — select an avatar prefab, a folder,
or materials, and set outline colour, outline width and flat-shade lift across
all of them at once. Only materials that declare those properties are touched.

Outline colour is emitted straight into the G-buffer, so in a Linear project a
mid grey renders much lighter than the swatch suggests. Black is the usual
choice; MToon's own ~0.38 grey comes out washed out. Width `0` disables the
outline pass entirely. Flat lift trades light response for flatness — higher is
more toon, `0` is plain PBR.

## Building

Select the avatar prefab and run **Tools > Mod Project > Build Selected
Avatar**. Output goes to `Build/<Name>.unity3d`.

Copy it into `<7 Days To Die>/Mods/Z_CustomAvatars/Avatars/`, keeping the file
name — Custom Avatars keys the in-game avatar list on it. (Unity forces bundle
names to lower case during the build; the script restores the original casing
afterwards.)

The build applies the four settings that the game needs and that Unity gets
wrong by default: Deferred rendering path on all three Standalone tiers, Linear
colour space, graphics APIs pinned to D3D11 + OpenGLCore + Vulkan, and fog /
lightmap variant stripping disabled. Each is explained in the parent
`CLAUDE.md`.

To confirm what a built bundle will actually do about lighting:

    python ../fixshader.py scan Build/GF2SoppoDefault.unity3d

That reads the compiled bundle. Don't trust an in-editor check for this —
`Shader.FindPassTagValue` only sees the active subshader and `ShaderData` does
not surface surface-shader-generated passes, so both report "no Deferred pass"
for shaders that demonstrably have one.

## Assets/Plugins

`VRoidModSpringBones.dll` is the mod's own spring-bone assembly (its file name
in the mod is `CustomAvatarsSpringBones.dll`; the assembly inside is
`VRoidModSpringBones`). It is here so `VRoidSpringBone` and
`VRoidAvatarMetadata` resolve to real components and survive into rebuilt
bundles. It references only UnityEngine core modules, so it pulls in no
dependency on the game.

It must stay **enabled for the Editor platform** in its import settings. Unity
disables managed plugins for the editor by default, and if it is disabled the
components import as missing scripts and are silently dropped from anything you
build. The importer warns if it detects this.
