"""Verifies which shader families may have their UV0 rotated by the shared texture repack when the material
binds t_xml_distortion / t_xml_distortion_noise.

Both slots are pass-through for the repack: never cropped or repacked, bound as authored (a shared tiling noise
texture, commontextures/winds_of_magic_*.dds), but the mesh part's UV0 is rewritten (uv' = uv * scale + offset;
with rotation: swapped axes / flipped).  The textures are therefore always sampled at the new UVs.  That is only
harmless for rotation when the shader reads them as an isotropic, direction-less haze pattern.  This script proves,
per pixel-shader variant that binds one of them:

  * the blob is the ps_main_distortion pass (FASTBIN entry point) and no other stage / entry point binds the slots,
  * every read is a plain `sample` (no gather, no explicit LOD/gradient/bias operand, no ld/resinfo),
  * both coordinate axes have the shape   A * UV0.axis + R   with ONE common coefficient A for x and y (a uniform
    scale: a rotation or axis swap of the chart only turns the noise lookup), UV0 entering linearly, without
    swizzle crossing (x uses UV0.x only, y uses UV0.y only), and R independent of UV0 except for reads of these same
    two (proven) samples and UV independent terms (time, parameters),
  * the sampled values (and anything derived from them) reach only render-target outputs: no other texture
    coordinate / LOD operand, no control flow condition, no derivative (ddx/ddy), no structured-buffer index,
  * raw UV0 itself reaches no output, other texture coordinate it is not allowed to reach, or control flow
    (it reuses the rules of verify_slot_families_uv.py / verify_emissive_uv.py),
  * UV0 is anchored by the vertex-shader provenance of verify_slot_families_uv.py (the interpolator of the
    ps_main_gbuffer raw base-colour sample is the model UV0, and the distortion pass reads the same
    semantic components x/y).

A family qualifies only if every variant passes AND every family of its _alpha / _blood / _alpha_blood /
_clean_alpha / _alpha_tint group that binds the slots also passes (the engine can swap a shader for its sibling at
run time).  Families whose name starts with vfx_ stay excluded (file names flatten the shader folder, so the
shader path is ambiguous).  Everything unknown fails closed.

Usage:
    python3 verify_distortion_rotation.py <fxc folder with *.hlsl_compiled> [--asm-cache <dir>] [--verbose]

Output: a per family report and the C# allowlist SharedRepackDistortionRotationVerifiedShaders.
"""
import collections
import hashlib
import json
import os
import re
import sys
import tempfile

import verify_emissive_uv as v
import verify_slot_families_uv as sfu
from shader_slot_provenance import signatures

DISTORTION = 't_xml_distortion'
NOISE = 't_xml_distortion_noise'
SLOTS = (DISTORTION, NOISE)
HAZE = 'haze'
DISTORTION_ENTRYPOINT = 'ps_main_distortion'
GBUFFER_ENTRYPOINT = 'ps_main_gbuffer'
NEEDLES = [b't_xml_distortion']   # also matches t_xml_distortion_noise, not t_xml_emissive_distortion


def level(poly):
    """0 = independent of UV0 and of the distortion samples, 1 = derived from a distortion sample, 2 = raw UV0."""
    result = 0
    for monomial in poly:
        for a in monomial:
            if a[-1] is True:
                return 2
            if a[-1] == HAZE:
                result = 1
    return result


def taint_value(lv):
    return True if lv == 2 else (HAZE if lv == 1 else False)


def hard(a):
    return a[-1] is True


class DistortionEvaluator(sfu.SlotEvaluator):
    """The slot evaluator with one extra proof rule: the two distortion textures."""

    def __init__(self, shader, anchor_semantic, input_uv_components=None, provenance_error=None,
                 provenance_complete=True):
        super().__init__(shader, 'distortion', input_uv_components, provenance_error, provenance_complete)
        self.anchor_semantic = anchor_semantic

    # ---- anchor ---------------------------------------------------------
    def find_uv0(self):
        if self.provenance_error:
            self.issues.append(self.provenance_error)
        info = signatures(self.sh.text, 'Input signature:').get(self.anchor_semantic)
        if info is None or not info[1].startswith('xy'):
            self.issues.append('the model UV0 semantic %s is not an x/y input of this pixel shader' %
                               (self.anchor_semantic,))
            return
        self.uv0 = 'v%d' % info[0]

    # ---- flow rules -------------------------------------------------------
    def write(self, dst, comps, polys):
        if dst is not None and dst.startswith('o'):
            # Render-target outputs may receive the haze, never raw UV0.
            for p in polys:
                if level(p) == 2:
                    self.issues.append('UV0 reaches output %s' % dst)
            return None
        return super().write(dst, comps, polys)

    def generic_dsts(self, op, args, tainted, keys):
        ndst = 2 if op == 'sincos' or op in ('udiv', 'umul', 'imul', 'uaddc', 'usubb') and len(args) >= 4 else 1
        dsts, srcs = args[:ndst], args[ndst:]
        source_polys = [self.src_comp(src, comp) for src in srcs for comp in range(4)]
        lv = max([level(p) for p in source_polys] or [0])
        if op.startswith('deriv_') and lv:
            raise v.Fail('derivative (%s) of a UV0 / distortion dependent value' % op)
        digest = hashlib.md5(''.join(v.p_key(p) for p in source_polys).encode()).hexdigest()[:12]
        for index, dst in enumerate(dsts):
            name, comps = self.dst_comps(dst)
            if name and name != 'null' and name.startswith('r'):
                self.write(name, comps, [v.poly_atom(('op', op, index, c, digest, taint_value(lv))) for c in comps])
            elif name and name != 'null' and name.startswith('o') and lv == 2:
                self.issues.append('UV0 reaches output %s via %s' % (name, op))
        if lv and not dsts:
            self.issues.append('UV0 used by %s' % op)

    def step(self, op, args):
        for index, arg in enumerate(args):
            m = re.match(r'^(t\d+)(?:\.[xyzwrgba]+)?$', arg.strip())
            if m and self.sh.tex.get(m.group(1)) in SLOTS:
                if not (op in ('sample_indexable', 'sample') and len(args) == 4 and index == 2):
                    raise v.Fail('%s is accessed by %s (only a plain sample is allowed)' %
                                 (self.sh.tex[m.group(1)], op))
        return super().step(op, args)

    def do_sample(self, op, args):
        slot = self.tex_slot(args[2])
        if slot not in SLOTS:
            coords = [self.src_comp(args[1], c) for c in range(4)]
            extras = [self.src_comp(a, c) for a in args[4:] for c in range(4)]
            if any(level(p) == 1 for p in coords + extras):
                raise v.Fail('a distortion sample feeds a coordinate / LOD operand of %s' % slot)
            return super().do_sample(op, args)
        register = re.match(r'^(t\d+)', args[2].strip())
        if self.texture_dimensions.get(register.group(1)) != '2d':
            raise v.Fail(slot + ' is not a 2D resource')
        if len(args) != 4:
            raise v.Fail(slot + ' sampled with an explicit LOD / gradient / bias operand')
        self.check_coordinates(slot, self.src_comp(args[1], 0), self.src_comp(args[1], 1))
        dst, dcomps = self.dst_comps(args[0])
        res = re.match(r'^(t\d+)\.([xyzw]+)$', args[2].strip())
        swizzle = res.group(2) if res else 'xyzw'
        key = v.p_key(self.src_comp(args[1], 0)) + v.p_key(self.src_comp(args[1], 1))
        out = []
        for c in dcomps:
            ch = v.COMP[swizzle[c]] if c < len(swizzle) else v.COMP[swizzle[-1]]
            out.append(v.poly_atom(('tex', slot, key, ch, HAZE)))
        self.write(dst, dcomps, out)

    def check_coordinates(self, slot, uvx, uvy):
        if self.uv0 is None:
            raise v.Fail(slot + ' without a UV0 anchor')
        coefficients = []
        for axis, poly in enumerate((uvx, uvy)):
            own = ('in', self.uv0, axis, True)
            a = {}
            for monomial, coeff in poly.items():
                tainted = [x for x in monomial if hard(x)]
                if not tainted:
                    continue
                if tainted != [own]:
                    raise v.Fail('%s axis %d: UV0 enters other than as a linear, same-axis term' % (slot, axis))
                rest = list(monomial)
                rest.remove(own)
                if level({tuple(rest): 1}):
                    raise v.Fail('%s axis %d: the UV0 coefficient depends on UV0 / a distortion sample' % (slot, axis))
                a[tuple(rest)] = coeff
            coefficients.append(a)
        if coefficients[0] != coefficients[1]:
            raise v.Fail('%s: the UV0 scale differs between the axes (not isotropic)' % slot)
        self.found[slot] += 1
        if coefficients[0]:
            self.found['uv_linear'] += 1


def analyze(path, anchor_semantic, input_uv_components, provenance_error):
    with open(path, errors='replace') as stream:
        text = stream.read()
    shader = v.Shader(text)
    # Resource registers that name the target slots (all stages are checked by the caller).
    if shader.stage != 'ps':
        return shader, None
    evaluator = DistortionEvaluator(shader, anchor_semantic, input_uv_components, provenance_error)
    evaluator.run()
    return shader, evaluator


def binds(shader):
    return any(name in SLOTS for name in shader.tex.values())


def main(argv=None):
    argv = list(sys.argv[1:] if argv is None else argv)
    verbose = '--verbose' in argv
    argv = [a for a in argv if a != '--verbose']
    cache = None
    if '--asm-cache' in argv:
        index = argv.index('--asm-cache')
        cache = argv[index + 1]
        del argv[index:index + 2]
    folders = [a for a in argv if not a.startswith('--')]
    if len(folders) != 1:
        print(__doc__)
        return 2
    source = folders[0]
    global_errors = []
    sfu.NEEDLES = NEEDLES
    cache_root = cache or tempfile.mkdtemp(prefix='verify-distortion-')
    os.makedirs(cache_root, exist_ok=True)
    run_cache = tempfile.mkdtemp(prefix='run-', dir=cache_root)
    asm, metadata_errors = sfu.disassemble_slots(source, os.path.join(run_cache, 'asm'))
    global_errors.extend(metadata_errors)
    global_errors.extend(sfu.disassembly_errors(source, asm))
    with open(os.path.join(asm, '_entrypoints.json'), encoding='utf-8') as stream:
        source_metadata = json.load(stream)
    metadata = {}
    by_family = collections.defaultdict(list)
    seen = set()
    for name in sorted(os.listdir(asm)):
        if not name.endswith('.asm'):
            continue
        match = sfu.SLOT_FAMILY_RE.match(name)
        if not match:
            global_errors.append('malformed shader filename ' + name)
            continue
        path = os.path.abspath(os.path.join(asm, name))
        source_name = sfu.source_name_for_asm(path)
        if source_name in source_metadata:
            metadata[path] = source_metadata[source_name]
        with open(path, 'rb') as stream:
            digest = hashlib.sha256(stream.read()).hexdigest()
        if (name, digest) in seen:
            continue
        seen.add((name, digest))
        by_family[match.group(1)].append(path)

    shaders = {}
    for paths in by_family.values():
        for path in paths:
            with open(path, errors='replace') as stream:
                shaders[path] = v.Shader(stream.read())

    results = {}
    for family, paths in sorted(by_family.items()):
        binding = [p for p in paths if binds(shaders[p])]
        if not binding:
            continue
        res = results[family] = {'ok': 0, 'bad': 0, 'reasons': collections.Counter(), 'found': collections.Counter()}
        # Slots in a non-pixel stage, or a pixel entry point other than the distortion pass.
        for path in binding:
            meta = metadata.get(path)
            if shaders[path].stage != 'ps':
                res['reasons']['%s binds the slots in a non-pixel stage' % os.path.basename(path)] += 1
                res['bad'] += 1
            elif not meta or meta.get('stage') != 'PS' or meta.get('entrypoint') != DISTORTION_ENTRYPOINT:
                res['reasons']['%s binds the slots outside %s (%s)' % (
                    os.path.basename(path), DISTORTION_ENTRYPOINT, (meta or {}).get('entrypoint'))] += 1
                res['bad'] += 1
        # Model UV0 semantic from the gbuffer raw atlas samples of the same family.
        anchors = set()
        for path in paths:
            meta = metadata.get(path)
            if meta and meta.get('stage') == 'PS' and meta.get('entrypoint') == GBUFFER_ENTRYPOINT:
                found, error = sfu.raw_anchor_semantics(path, v.ATLAS_SLOTS)
                if error:
                    res['reasons'][error] += 1
                    res['bad'] += 1
                else:
                    anchors.update(semantic for _, semantic in found)
        if len(anchors) != 1:
            res['reasons']['the %s raw UV0 anchor semantic is not unique: %r' % (GBUFFER_ENTRYPOINT, sorted(anchors))] += 1
            res['bad'] += 1
            continue
        anchor = next(iter(anchors))
        model_uv, ps_components, errors = sfu.vertex_proofs_for_family(family, paths, metadata, 'distortion')
        for path in binding:
            if shaders[path].stage != 'ps':
                continue
            components, error = ps_components.get(path, ({}, 'missing vertex provenance'))
            try:
                _, ev = analyze(path, anchor, components, error)
            except Exception as exc:
                res['bad'] += 1
                res['reasons']['analysis exception: %s' % exc] += 1
                continue
            res['found'].update(ev.found)
            if ev.issues:
                res['bad'] += 1
                for reason in set(ev.issues):
                    res['reasons'][reason] += 1
            elif ev.found[DISTORTION] + ev.found[NOISE] == 0:
                res['bad'] += 1
                res['reasons']['no sample of the slots found in a blob that binds them'] += 1
            else:
                res['ok'] += 1

    groups = collections.defaultdict(list)
    for family in results:
        groups[sfu.family_group(family)].append(family)
    good, bad = [], []
    for family in sorted(results):
        res = results[family]
        verified = res['bad'] == 0 and res['ok'] > 0
        for sibling in groups[sfu.family_group(family)]:
            if sibling != family and (results[sibling]['bad'] or results[sibling]['ok'] == 0):
                res['reasons']['sibling shader %s does not verify' % sibling] += 1
                verified = False
        if verified and family.startswith('vfx_'):
            res['reasons']['verified, but the shader path is ambiguous (vfx_ prefix)'] += 1
            verified = False
        (good if verified else bad).append(family)

    print('Selected disassembly blobs: %d, families in the corpus: %d, families binding %s / %s: %d' % (
        len(seen), len(by_family), DISTORTION, NOISE, len(results)))
    print('QUALIFYING: %d, EXCLUDED: %d' % (len(good), len(bad)))
    print('\nQUALIFYING (all variants and siblings verified):')
    for family in good:
        res = results[family]
        print('  %-55s PS=%d  %s' % (family, res['ok'], dict(res['found'])))
    print('\nEXCLUDED:')
    for family in bad:
        res = results[family]
        shown = res['reasons'].most_common(None if verbose else 2)
        print('  %-55s ok=%d bad=%d  %s' % (family, res['ok'], res['bad'],
                                           '; '.join('%s (x%d)' % kv for kv in shown) or 'no verified sample'))
    if global_errors:
        print('\nDISASSEMBLY / CORPUS ERRORS: %d' % len(global_errors))
        for error in global_errors[:25]:
            print('  ' + error)
        print('\n// Allowlist suppressed because corpus errors exist.')
        return 1
    print('\n// C# SharedRepackDistortionRotationVerifiedShaders (generated by Tools/ShaderChannels/verify_distortion_rotation.py)')
    for family in good:
        print('"shaders/%s.xml.shader",' % family)
    return 0


if __name__ == '__main__':
    sys.exit(main())
