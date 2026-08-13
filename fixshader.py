#!/usr/bin/env python3
"""fixshader -- make Unity asset-bundle mods light correctly in deferred games.

The problem this solves
-----------------------
Games built on Unity's built-in deferred rendering path light geometry by
writing it into a G-buffer. A shader with no `LightMode = Deferred` pass never
reaches that G-buffer, so the game's sun, shadows and dynamic lights never
touch it and the model renders flat and fullbright no matter what is happening
around it.

Mod bundles ripped from VRM/VRChat/MMD pipelines routinely carry forward-only
shaders -- `VRM/MToon` above all, but also `Unlit/*` and `Mobile/*`. They look
correct in a preview window and wrong in game. That is not a broken asset; it
is the wrong shader for the renderer.

What it does
------------
Rebuilding an avatar in Unity means recreating its humanoid Avatar, spring-bone
chains, blendshapes and prefab hierarchy -- a lot of fragile work to change a
material setting. So this rewrites only what is wrong, in place, inside the
bundle:

  * the offending Shader objects are overwritten with deferred-capable
    replacements compiled by `shaders/` (see `build`), and
  * each affected material's property block is rebuilt against them, carrying
    over the albedo texture, cull mode, alpha cutoff and outline colour.

Meshes, skinning, blendshapes, bones, animators, avatars and prefab trees are
never touched. Existing Shader objects are reused as hosts so every PPtr in the
bundle stays valid and no objects have to be added.

Usage
-----
    python fixshader.py scan  <bundle|dir> [...]
    python fixshader.py fix   <bundle|dir> [...] [--in-place] [--dry-run]
    python fixshader.py build [--unity PATH]

Requires UnityPy (`pip install UnityPy`).
"""

from __future__ import annotations

import argparse
import copy
import fnmatch
import glob
import json
import os
import re
import shutil
import subprocess
import sys

try:
    import UnityPy
except ImportError:
    sys.exit("UnityPy is required:  pip install UnityPy")

HERE = os.path.dirname(os.path.abspath(__file__))
SHADER_PROJECT = os.path.join(HERE, "shaders")
DONOR = os.path.join(SHADER_PROJECT, "Build", "shaderdonor.unity3d")

OPAQUE_SHADER = "FixShader/AvatarOpaque"
TRANSPARENT_SHADER = "FixShader/AvatarTransparent"
DONOR_OPAQUE_MAT = "DonorOpaque"
DONOR_TRANSPARENT_MAT = "DonorTransparent"

QUEUE_CUTOUT = 2450
QUEUE_TRANSPARENT = 3000

# Cull modes, matching UnityEngine.Rendering.CullMode.
CULL_OFF, CULL_FRONT, CULL_BACK = 0.0, 1.0, 2.0

# Candidate property names, most specific first, for reading a source material
# written against an unknown shader.
MAIN_TEX_KEYS = ("_MainTex", "_BaseMap", "_BaseColorMap", "_Diffuse", "_AlbedoMap")
COLOR_KEYS = ("_Color", "_BaseColor", "_TintColor")
CULL_KEYS = ("_CullMode", "_Cull", "_CullModeForward")
BLEND_MODE_KEYS = ("_BlendMode", "_Mode", "_Surface")


# --------------------------------------------------------------------------
# typetree helpers -- Unity maps deserialize as lists of (key, value) pairs
# --------------------------------------------------------------------------

def amap(entries):
    return {k: v for k, v in (entries or [])}


def set_if_present(entries, key, value):
    for i, (k, _) in enumerate(entries):
        if k == key:
            entries[i] = (k, value)
            return True
    return False


def set_entry(entries, key, value):
    if not set_if_present(entries, key, value):
        entries.append((key, value))


def recolor(template, value, alpha):
    """Build a colour dict reusing whatever field names the typetree uses."""
    out = copy.deepcopy(template)
    for k in list(out.keys()):
        out[k] = alpha if k.lower() == "a" else value
    return out


def color_alpha(color, default=1.0):
    if not color:
        return default
    for k, v in color.items():
        if k.lower() == "a":
            return float(v)
    return default


NAMED_COLORS = {
    "black": (0.0, 0.0, 0.0),
    "white": (1.0, 1.0, 1.0),
    "grey": (0.5, 0.5, 0.5),
    "gray": (0.5, 0.5, 0.5),
}


def parse_color(text):
    """'source', a name, '#RRGGBB' or 'r,g,b' (0-1) -> (r, g, b) or 'source'."""
    value = (text or "").strip().lower()
    if value == "source":
        return "source"
    if value in NAMED_COLORS:
        return NAMED_COLORS[value]
    if value.startswith("#"):
        hexed = value[1:]
        if len(hexed) == 3:
            hexed = "".join(c * 2 for c in hexed)
        if len(hexed) != 6:
            raise argparse.ArgumentTypeError("expected #RGB or #RRGGBB, got %r" % text)
        try:
            return tuple(int(hexed[i:i + 2], 16) / 255.0 for i in (0, 2, 4))
        except ValueError:
            raise argparse.ArgumentTypeError("bad hex colour %r" % text)
    parts = value.replace(" ", "").split(",")
    if len(parts) == 3:
        try:
            return tuple(float(p) for p in parts)
        except ValueError:
            pass
    raise argparse.ArgumentTypeError(
        "expected 'source', a colour name, #RRGGBB or r,g,b -- got %r" % text)


def light_modes(shader_tree):
    modes = []
    for sub in shader_tree["m_ParsedForm"]["m_SubShaders"]:
        for p in sub["m_Passes"]:
            modes.append(amap(p["m_State"].get("m_Tags", {}).get("tags", [])).get("LIGHTMODE"))
    return modes


def is_deferred_capable(shader_tree):
    return "DEFERRED" in light_modes(shader_tree)


# --------------------------------------------------------------------------
# material inspection
# --------------------------------------------------------------------------

def material_floats(tree):
    return amap(tree["m_SavedProperties"]["m_Floats"])


def material_keywords(tree):
    out = []
    for key in ("m_ValidKeywords", "m_InvalidKeywords", "m_ShaderKeywords"):
        v = tree.get(key)
        if isinstance(v, str):
            out.extend(v.split())
        elif isinstance(v, list):
            out.extend(v)
    return out


def is_transparent(tree):
    """Would this material be alpha-blended? Such geometry can never be deferred."""
    if int(tree.get("m_CustomRenderQueue", -1) or -1) >= QUEUE_TRANSPARENT:
        return True

    floats = material_floats(tree)
    for key in BLEND_MODE_KEYS:
        v = floats.get(key)
        # MToon _BlendMode and Standard _Mode agree: 2 and 3 are blended.
        if v is not None and float(v) in (2.0, 3.0):
            return True

    kws = material_keywords(tree)
    if "_ALPHABLEND_ON" in kws or "_ALPHAPREMULTIPLY_ON" in kws:
        return True

    # SrcAlpha / OneMinusSrcAlpha
    if float(floats.get("_SrcBlend", 0) or 0) == 5.0 and float(floats.get("_DstBlend", 0) or 0) == 10.0:
        return True
    return False


def find_main_texture(tex_envs):
    for key in MAIN_TEX_KEYS:
        env = tex_envs.get(key)
        if env and env.get("m_Texture", {}).get("m_PathID"):
            return env
    for _, env in tex_envs.items():
        if env.get("m_Texture", {}).get("m_PathID"):
            return env
    return None


def source_cull(tree):
    floats = material_floats(tree)
    for key in CULL_KEYS:
        v = floats.get(key)
        if v is not None:
            return float(v)
    return None


# --------------------------------------------------------------------------
# bundle survey
# --------------------------------------------------------------------------

class Survey:
    def __init__(self, path):
        self.path = path
        self.env = UnityPy.load(path)
        self.engine = getattr(self.env.file, "version_engine", "?")
        self.shaders = {}    # path_id -> (obj, name, deferred_capable)
        self.materials = []  # (obj, tree, shader_path_id, transparent)

        for obj in self.env.objects:
            if obj.type.name == "Shader":
                tree = obj.read_typetree()
                self.shaders[obj.path_id] = (obj, tree["m_ParsedForm"]["m_Name"], is_deferred_capable(tree))
            elif obj.type.name == "Material":
                tree = obj.read_typetree()
                self.materials.append((obj, tree, tree["m_Shader"]["m_PathID"], is_transparent(tree)))

    def users(self, shader_id):
        return [m for m in self.materials if m[2] == shader_id]

    @property
    def unused_shaders(self):
        used = {m[2] for m in self.materials}
        return [pid for pid in self.shaders if pid not in used]

    @property
    def broken_shaders(self):
        """Shaders that materials use but that can never be lit in deferred."""
        out = []
        for pid, (_, name, deferred) in self.shaders.items():
            if deferred:
                continue
            # A material that is alpha-blended would be forward-lit anyway, so a
            # forward-only shader is only a bug when opaque geometry uses it.
            if any(not m[3] for m in self.users(pid)):
                out.append(pid)
        return out

    @property
    def healthy(self):
        return not self.broken_shaders


# --------------------------------------------------------------------------
# donor bundle
# --------------------------------------------------------------------------

def load_donor():
    if not os.path.isfile(DONOR):
        sys.exit(
            "donor bundle missing: %s\nBuild it first:  python fixshader.py build" % DONOR
        )

    env = UnityPy.load(DONOR)
    shaders, materials = {}, {}
    for obj in env.objects:
        if obj.type.name == "Shader":
            tree = obj.read_typetree()
            shaders[tree["m_ParsedForm"]["m_Name"]] = tree
        elif obj.type.name == "Material":
            tree = obj.read_typetree()
            materials[tree["m_Name"]] = tree

    for name in (OPAQUE_SHADER, TRANSPARENT_SHADER):
        if name not in shaders:
            sys.exit("donor bundle has no %s -- rebuild it: python fixshader.py build" % name)
    for name in (DONOR_OPAQUE_MAT, DONOR_TRANSPARENT_MAT):
        if name not in materials:
            sys.exit("donor bundle has no %s template material" % name)

    # A donor built without a deferred tier would silently reintroduce the bug.
    if not is_deferred_capable(shaders[OPAQUE_SHADER]):
        sys.exit(
            "donor %s has no DEFERRED pass -- it was built with shader stripping on.\n"
            "Rebuild it: python fixshader.py build" % OPAQUE_SHADER
        )
    return shaders, materials


# --------------------------------------------------------------------------
# patching
# --------------------------------------------------------------------------

def build_properties(template_mat, source_tree, opts, transparent):
    props = copy.deepcopy(template_mat["m_SavedProperties"])
    src = source_tree["m_SavedProperties"]
    src_tex = amap(src["m_TexEnvs"])
    src_floats = amap(src["m_Floats"])
    src_colors = amap(src["m_Colors"])

    main_tex = find_main_texture(src_tex)
    if main_tex is None:
        raise ValueError("no albedo texture found on material %r" % source_tree["m_Name"])
    set_entry(props["m_TexEnvs"], "_MainTex", copy.deepcopy(main_tex))

    set_if_present(props["m_Floats"], "_Cutoff", float(src_floats.get("_Cutoff", 0.5) or 0.5))
    set_if_present(props["m_Floats"], "_Glossiness", opts.smoothness)
    set_if_present(props["m_Floats"], "_Metallic", opts.metallic)
    set_if_present(props["m_Floats"], "_FlatLift", opts.flat_lift)
    set_if_present(props["m_Floats"], "_OutlineWidth", 0.0 if transparent else opts.outline_width)

    if opts.cull == "source":
        cull = source_cull(source_tree)
        cull = CULL_OFF if cull is None else cull
    else:
        cull = {"off": CULL_OFF, "front": CULL_FRONT, "back": CULL_BACK}[opts.cull]
    set_if_present(props["m_Floats"], "_Cull", cull)

    colors = amap(props["m_Colors"])
    template_color = colors.get("_Color") or next(iter(colors.values()))

    src_color = None
    for key in COLOR_KEYS:
        if key in src_colors:
            src_color = src_colors[key]
            break

    # Toon shaders commonly author _Color well below white to suit their own
    # ramp; that reads muddy once Standard lighting is doing the work. Alpha is
    # preserved because blended materials depend on it.
    set_if_present(props["m_Colors"], "_Color",
                   recolor(template_color, opts.albedo, color_alpha(src_color)))
    set_if_present(props["m_Colors"], "_EmissionColor", recolor(template_color, 0.0, 1.0))

    # Toon outlines read as black. MToon commonly authors _OutlineColor as a mid
    # grey (~0.38) which the shader emits directly, and in a Linear project that
    # lands lighter still, so the line comes out washed out rather than drawn.
    if opts.outline_color == "source":
        outline = src_colors.get("_OutlineColor")
        if outline is not None:
            set_if_present(props["m_Colors"], "_OutlineColor", copy.deepcopy(outline))
    else:
        r, g, b = opts.outline_color
        outline = copy.deepcopy(template_color)
        for k in list(outline.keys()):
            kl = k.lower()
            outline[k] = 1.0 if kl == "a" else r if kl == "r" else g if kl == "g" else b
        set_if_present(props["m_Colors"], "_OutlineColor", outline)

    return props, cull


def plan_slots(survey):
    """Choose which existing Shader objects host the replacements.

    Reusing existing objects means every PPtr in the bundle stays valid and
    nothing has to be added to the serialized file.
    """
    broken = survey.broken_shaders
    if not broken:
        return None, None, []

    # The shader most materials depend on becomes the opaque host.
    broken.sort(key=lambda pid: len(survey.users(pid)), reverse=True)
    opaque_slot = broken[0]

    affected = [m for m in survey.materials if m[2] in broken]
    needs_transparent = any(m[3] for m in affected)

    transparent_slot = None
    if needs_transparent:
        spare = survey.unused_shaders
        if spare:
            transparent_slot = spare[0]
        elif len(broken) > 1:
            transparent_slot = broken[1]
        else:
            raise RuntimeError(
                "bundle has alpha-blended materials but only one Shader object to "
                "host a replacement; cannot place the transparent shader without "
                "adding objects"
            )
    return opaque_slot, transparent_slot, affected


def fix_bundle(path, out_path, opts, donor_shaders, donor_mats):
    survey = Survey(path)
    label = os.path.basename(path)

    if survey.healthy:
        print("  %-38s already deferred-capable, skipped" % label)
        return False

    opaque_slot, transparent_slot, affected = plan_slots(survey)

    print("  %s  (Unity %s)" % (label, survey.engine))
    print("     %-14s PathID %-6s %s -> %s"
          % ("opaque host:", opaque_slot, survey.shaders[opaque_slot][1], OPAQUE_SHADER))
    if transparent_slot is not None:
        print("     %-14s PathID %-6s %s -> %s"
              % ("blended host:", transparent_slot, survey.shaders[transparent_slot][1], TRANSPARENT_SHADER))

    rows = []
    for _, tree, _, transparent in sorted(affected, key=lambda m: m[1]["m_Name"]):
        cull = source_cull(tree)
        rows.append((tree["m_Name"], "blended" if transparent else "cutout",
                     {0.0: "off", 1.0: "front", 2.0: "back"}.get(cull, "?")))
    width = max(len(r[0]) for r in rows)
    for name, kind, cull in rows:
        print("       %-*s  %-8s cull=%s" % (width, name, kind, cull))

    if opts.dry_run:
        print("     dry run, nothing written")
        return False

    survey.shaders[opaque_slot][0].save_typetree(copy.deepcopy(donor_shaders[OPAQUE_SHADER]))
    if transparent_slot is not None:
        survey.shaders[transparent_slot][0].save_typetree(copy.deepcopy(donor_shaders[TRANSPARENT_SHADER]))

    for obj, tree, _, transparent in affected:
        template = donor_mats[DONOR_TRANSPARENT_MAT if transparent else DONOR_OPAQUE_MAT]
        slot = transparent_slot if transparent else opaque_slot
        props, _ = build_properties(template, tree, opts, transparent)
        tree["m_Shader"] = {"m_FileID": 0, "m_PathID": slot}
        tree["m_SavedProperties"] = props
        tree["m_CustomRenderQueue"] = QUEUE_TRANSPARENT if transparent else QUEUE_CUTOUT
        # The replacements declare no shader_feature keywords, so anything
        # inherited from the old shader could only ever be an invalid keyword.
        for key in ("m_ValidKeywords", "m_InvalidKeywords"):
            if key in tree:
                tree[key] = []
        if "m_LightmapFlags" in tree and "m_LightmapFlags" in template:
            tree["m_LightmapFlags"] = template["m_LightmapFlags"]
        obj.save_typetree(tree)

    # "original" reuses the source bundle's compression flags. The default
    # writes it back uncompressed, roughly 2.5x larger.
    data = survey.env.file.save(packer="original")

    if opts.in_place:
        backup = path + ".bak"
        if not os.path.exists(backup):
            shutil.copy2(path, backup)
            print("     backup -> %s" % os.path.basename(backup))
        else:
            print("     backup already exists, left alone")

    with open(out_path, "wb") as fh:
        fh.write(data)
    print("     wrote %s (%.1f MB)" % (out_path, len(data) / 1048576.0))

    verify(out_path)
    return True


def verify(path):
    survey = Survey(path)
    problems = []
    if not survey.healthy:
        problems.append("still has forward-only shaders on opaque materials")
    for pid, (_, name, deferred) in survey.shaders.items():
        if name.startswith("FixShader/") and "Transparent" not in name and not deferred:
            problems.append("%s lost its DEFERRED pass" % name)
    for _, tree, sid, _ in survey.materials:
        if sid not in survey.shaders:
            problems.append("material %s points at a missing shader" % tree["m_Name"])
        if find_main_texture(amap(tree["m_SavedProperties"]["m_TexEnvs"])) is None:
            problems.append("material %s lost its albedo texture" % tree["m_Name"])
    if problems:
        for p in problems:
            print("     VERIFY FAIL: %s" % p)
        raise SystemExit(1)
    print("     verified: %d shaders, %d materials, all deferred-capable"
          % (len(survey.shaders), len(survey.materials)))


# --------------------------------------------------------------------------
# Unity
# --------------------------------------------------------------------------

def hub_editors():
    appdata = os.environ.get("APPDATA", "")
    path = os.path.join(appdata, "UnityHub", "editors-v2.json")
    if not os.path.isfile(path):
        return {}
    try:
        with open(path, "r", encoding="utf-8") as fh:
            data = json.load(fh)
    except (OSError, ValueError):
        return {}
    out = {}
    for entry in data.get("data", []):
        loc = entry.get("location") or []
        if loc:
            out[entry.get("version", "?")] = loc[0]
    return out


def sample_engine_version():
    for path in sorted(glob.glob(os.path.join(HERE, "samples", "*.unity3d"))):
        try:
            return getattr(UnityPy.load(path).file, "version_engine", None)
        except Exception:
            continue
    return None


def find_unity(explicit=None, want_version=None):
    if explicit:
        return explicit
    env = os.environ.get("FIXSHADER_UNITY")
    if env:
        return env

    editors = hub_editors()
    if not editors:
        sys.exit("cannot locate Unity. Pass --unity <path to Unity.exe> or set FIXSHADER_UNITY.")

    want = want_version or sample_engine_version()
    if want and want in editors:
        return editors[want]
    if want:
        print("note: Unity %s not installed; available: %s" % (want, ", ".join(sorted(editors))))

    newest = sorted(editors, key=lambda v: [int(x) for x in re.findall(r"\d+", v)] or [0])[-1]
    return editors[newest]


def cmd_build(args):
    unity = find_unity(args.unity, args.unity_version)
    if not os.path.isfile(unity):
        sys.exit("Unity not found at %s" % unity)

    log = os.path.join(SHADER_PROJECT, "build.log")
    print("Unity   : %s" % unity)
    print("project : %s" % SHADER_PROJECT)

    result = subprocess.run(
        [unity, "-batchmode", "-nographics", "-quit",
         "-projectPath", SHADER_PROJECT,
         "-executeMethod", "BuildDonor.Build",
         "-logFile", log],
        check=False,
    )

    tail = ""
    if os.path.isfile(log):
        with open(log, "r", encoding="utf-8", errors="replace") as fh:
            lines = fh.read().splitlines()
        tail = "\n".join(l for l in lines if re.search(r"DONOR_(OK|FAIL|WARN)|error CS|Shader error", l))

    if result.returncode != 0 or "DONOR_OK" not in tail:
        print(tail or "(no diagnostic lines in %s)" % log)
        sys.exit("donor build failed (exit %d); full log: %s" % (result.returncode, log))

    print(tail)
    donor_shaders, _ = load_donor()
    for name, tree in sorted(donor_shaders.items()):
        print("  %-34s platforms=%s passes=%s"
              % (name, tree.get("platforms"), [m for m in light_modes(tree) if m]))
    return 0


# --------------------------------------------------------------------------
# CLI
# --------------------------------------------------------------------------

def expand_targets(patterns):
    out = []
    for pattern in patterns:
        if os.path.isdir(pattern):
            out.extend(sorted(glob.glob(os.path.join(pattern, "*.unity3d"))))
        elif any(c in pattern for c in "*?["):
            out.extend(sorted(glob.glob(pattern)))
        elif os.path.isfile(pattern):
            out.append(pattern)
        else:
            print("skipping, not found: %s" % pattern)
    # A previous --in-place run leaves .bak files that are not bundles to fix.
    return [p for p in out if not fnmatch.fnmatch(p, "*.bak")]


def cmd_scan(args):
    targets = expand_targets(args.targets)
    if not targets:
        sys.exit("nothing to scan")
    broken = 0
    for path in targets:
        try:
            survey = Survey(path)
        except Exception as exc:
            print("  %-38s unreadable (%s: %s)" % (os.path.basename(path), type(exc).__name__, exc))
            continue
        status = "OK" if survey.healthy else "NEEDS FIX"
        if not survey.healthy:
            broken += 1
        print("  %-38s %-10s Unity %s" % (os.path.basename(path), status, survey.engine))
        for pid, (_, name, deferred) in sorted(survey.shaders.items()):
            users = len(survey.users(pid))
            print("       %-34s %-16s %d material(s)"
                  % (name, "deferred" if deferred else "FORWARD ONLY", users))
    print("\n%d of %d bundle(s) need fixing" % (broken, len(targets)))
    return 0


def cmd_tune(args):
    """Adjust material floats without touching shaders.

    The gentler alternative to `fix`. A forward-only toon shader still receives
    the scene's main directional light and its shadows -- what it usually loses
    are the *other* lights. Unity delivers non-"Important" point lights to an
    object as vertex/SH light rather than through FORWARD_ADD, and MToon scales
    that whole term by _IndirectLightIntensity, which VRM exports habitually
    author at 0.1. Raising it lets torches and campfires register while leaving
    the toon look, the outline and the sun response exactly as authored.
    """
    targets = expand_targets(args.targets)
    if not targets:
        sys.exit("nothing to tune")

    edits = {}
    for item in (args.set or ["_IndirectLightIntensity=1.0"]):
        if "=" not in item:
            sys.exit("--set expects KEY=VALUE, got %r" % item)
        key, _, value = item.partition("=")
        try:
            edits[key.strip()] = float(value)
        except ValueError:
            sys.exit("--set value must be a number, got %r" % value)

    print("setting: %s" % ", ".join("%s=%g" % kv for kv in sorted(edits.items())))

    touched_bundles = 0
    for path in targets:
        survey = Survey(path)
        changes = []
        for obj, tree, _, _ in survey.materials:
            applied = {}
            floats = tree["m_SavedProperties"]["m_Floats"]
            for key, value in edits.items():
                before = amap(floats).get(key)
                if before is None:
                    continue  # property does not exist on this material's shader
                if float(before) != value:
                    set_if_present(floats, key, value)
                    applied[key] = (float(before), value)
            if applied:
                changes.append((obj, tree, applied))

        label = os.path.basename(path)
        if not changes:
            print("  %-38s no matching properties, skipped" % label)
            continue

        print("  %s  (%d material(s))" % (label, len(changes)))
        for _, tree, applied in sorted(changes, key=lambda c: c[1]["m_Name"])[:5]:
            detail = ", ".join("%s %g -> %g" % (k, a, b) for k, (a, b) in sorted(applied.items()))
            print("       %-24s %s" % (tree["m_Name"], detail))
        if len(changes) > 5:
            print("       ... and %d more" % (len(changes) - 5))

        if args.dry_run:
            print("     dry run, nothing written")
            continue

        for obj, tree, _ in changes:
            obj.save_typetree(tree)

        out_path = path if args.in_place else os.path.splitext(path)[0] + ".tuned.unity3d"
        if args.in_place:
            backup = path + ".bak"
            if not os.path.exists(backup):
                shutil.copy2(path, backup)
                print("     backup -> %s" % os.path.basename(backup))

        data = survey.env.file.save(packer="original")
        with open(out_path, "wb") as fh:
            fh.write(data)
        print("     wrote %s (%.1f MB)" % (out_path, len(data) / 1048576.0))
        touched_bundles += 1

    print("\ntuned %d of %d bundle(s)" % (touched_bundles, len(targets)))
    return 0


def cmd_fix(args):
    targets = expand_targets(args.targets)
    if not targets:
        sys.exit("nothing to fix")
    donor_shaders, donor_mats = load_donor()

    if args.out and not os.path.isdir(args.out):
        os.makedirs(args.out, exist_ok=True)

    fixed = 0
    for path in targets:
        if args.in_place:
            out_path = path
        elif args.out:
            out_path = os.path.join(args.out, os.path.basename(path))
        else:
            out_path = os.path.splitext(path)[0] + ".fixed.unity3d"
        try:
            if fix_bundle(path, out_path, args, donor_shaders, donor_mats):
                fixed += 1
        except Exception as exc:
            print("  %-38s FAILED (%s: %s)" % (os.path.basename(path), type(exc).__name__, exc))
    print("\nfixed %d of %d bundle(s)" % (fixed, len(targets)))
    return 0


def main():
    # Asset names routinely contain CJK characters. Windows consoles default to
    # a legacy codepage that cannot encode them, which would otherwise crash the
    # run while merely printing a progress line.
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except (AttributeError, ValueError):
            pass

    ap = argparse.ArgumentParser(
        prog="fixshader",
        description="Make forward-only Unity mod bundles light correctly in deferred games.",
    )
    sub = ap.add_subparsers(dest="command", required=True)

    p_scan = sub.add_parser("scan", help="report which bundles have forward-only shaders")
    p_scan.add_argument("targets", nargs="+", help="bundle files, directories or globs")
    p_scan.set_defaults(func=cmd_scan)

    p_fix = sub.add_parser("fix", help="patch bundles to use deferred-capable shaders")
    p_fix.add_argument("targets", nargs="+", help="bundle files, directories or globs")
    p_fix.add_argument("-o", "--out", help="write results into this directory")
    p_fix.add_argument("--in-place", action="store_true",
                       help="overwrite the input, keeping a .bak beside it")
    p_fix.add_argument("--dry-run", action="store_true", help="report the plan, write nothing")
    p_fix.add_argument("--albedo", type=float, default=1.0,
                       help="albedo tint, 0-1 (default 1.0; lower to darken)")
    p_fix.add_argument("--smoothness", type=float, default=0.1, help="default 0.1")
    p_fix.add_argument("--metallic", type=float, default=0.0, help="default 0.0")
    p_fix.add_argument("--flat-lift", type=float, default=0.25,
                       help="fraction of albedo emitted as fill, keeping shadows coloured "
                            "the way a toon shader does (default 0.25; 0 = straight PBR)")
    p_fix.add_argument("--outline-width", type=float, default=0.0015,
                       help="hull extrusion per unit view distance; 0 disables outlines")
    p_fix.add_argument("--cull", choices=("source", "off", "back", "front"), default="source",
                       help="cull mode; 'source' keeps each material's own (default)")
    p_fix.add_argument("--outline-color", type=parse_color, default=(0.0, 0.0, 0.0),
                       metavar="COLOR",
                       help="outline colour: black (default), white, #RRGGBB, r,g,b, "
                            "or 'source' to keep the original shader's value")
    p_fix.set_defaults(func=cmd_fix)

    p_tune = sub.add_parser(
        "tune", help="adjust material floats in place, leaving the original shader alone")
    p_tune.add_argument("targets", nargs="+", help="bundle files, directories or globs")
    p_tune.add_argument("--set", action="append", metavar="KEY=VALUE",
                        help="material float to set; repeatable "
                             "(default: _IndirectLightIntensity=1.0)")
    p_tune.add_argument("--in-place", action="store_true",
                        help="overwrite the input, keeping a .bak beside it")
    p_tune.add_argument("--dry-run", action="store_true", help="report the plan, write nothing")
    p_tune.set_defaults(func=cmd_tune)

    p_build = sub.add_parser("build", help="compile the replacement shaders with Unity")
    p_build.add_argument("--unity", help="path to Unity.exe")
    p_build.add_argument("--unity-version", help="Unity version to pick from Unity Hub")
    p_build.set_defaults(func=cmd_build)

    args = ap.parse_args()
    return args.func(args)


if __name__ == "__main__":
    sys.exit(main() or 0)
