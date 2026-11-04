import unittest

import verify_distortion_rotation as dist

v = dist.v

HEADER = (
    '// t_xml_distortion                  texture  float4          2d             t0      1 \n'
    '// t_xml_distortion_noise            texture  float4          2d             t1      1 \n'
    '// t_xml_unrelated                   texture  float4          2d             t2      1 \n'
    '// Input signature:\n'
    '//\n'
    '// Name                 Index   Mask Register SysValue  Format   Used\n'
    '// -------------------- ----- ------ -------- -------- ------- ------\n'
    '// TEXCOORD                 0   xyzw        2     NONE   float       \n'
    '// TEXCOORD                 1   xyzw        3     NONE   float   xy  \n'
    '// Output signature:\n'
    '//\n'
    '// Name                 Index   Mask Register SysValue  Format   Used\n'
    '// -------------------- ----- ------ -------- -------- ------- ------\n'
    '// SV_Target                0   xyzw        0   TARGET   float   xyzw\n'
    'ps_5_0\n')
S = 'sample_indexable(texture2d)(float,float,float,float)'

# The shape of the vanilla ps_main_distortion pass.
VANILLA = (
    'add r0.x, cb0[35].x, l(1.000000)\n'
    'mul r0.x, r0.x, l(0.030000)\n'
    'sincos r0.y, null, r0.x\n'
    'mul r0.z, cb0[35].x, l(0.030000)\n'
    'sincos r0.x, null, r0.z\n'
    'mad r0.xy, v3.xyxx, l(0.350000, 0.350000, 0.000000, 0.000000), r0.xyxx\n'
    + S + ' r0.xy, r0.xyxx, t1.xzyw, s0\n'
    'mul r0.xyzw, r0.xxyy, l(1.000000, 0.000000, 0.000000, 1.000000)\n'
    'add r0.xy, r0.zwzz, r0.xyxx\n'
    'mad r0.xy, r0.xyxx, l(0.500000, 0.500000, 0.000000, 0.000000), v3.xyxx\n'
    + S + ' r0.x, r0.xyxx, t0.xyzw, s0\n'
    'mov o0.xy, r0.xxxx\n'
    'mov o0.zw, l(0,0,0,1.000000)\n'
    'ret\n')


def run(body, header=HEADER):
    ev = dist.DistortionEvaluator(v.Shader(header + body), ('TEXCOORD', 1))
    ev.run()
    return ev


class DistortionProof(unittest.TestCase):
    def assertRefused(self, body, text=None, header=HEADER):
        ev = run(body, header)
        self.assertTrue(ev.issues, 'expected a refusal')
        if text:
            self.assertTrue(any(text in issue for issue in ev.issues), ev.issues)

    def test_vanilla_pass_is_proven(self):
        ev = run(VANILLA)
        self.assertEqual(ev.issues, [])
        self.assertEqual(ev.found[dist.DISTORTION], 1)
        self.assertEqual(ev.found[dist.NOISE], 1)
        self.assertEqual(ev.found['uv_linear'], 2)

    def test_swizzle_crossing_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.yxxx\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\nmov o0, r1.xxxx\nret\n', 'linear, same-axis')

    def test_anisotropic_scale_refused(self):
        self.assertRefused(
            'mul r0.xy, v3.xyxx, l(0.35, 0.7, 0, 0)\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\nmov o0, r1.xxxx\nret\n',
            'not isotropic')

    def test_nonlinear_uv_refused(self):
        self.assertRefused(
            'mul r0.x, v3.x, v3.x\nmov r0.y, v3.y\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\nmov o0, r1.xxxx\nret\n')

    def test_uv_through_opaque_op_refused(self):
        self.assertRefused(
            'sqrt r0.x, v3.x\nmov r0.y, v3.y\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\nmov o0, r1.xxxx\nret\n')

    def test_uv_scale_from_distortion_value_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.xyxx\n' + S + ' r1.x, r0.xyxx, t1.xyzw, s0\n'
            'mul r2.xy, v3.xyxx, r1.xxxx\n' + S + ' r1.y, r2.xyxx, t0.xyzw, s0\nmov o0, r1.yyyy\nret\n',
            'coefficient')

    def test_raw_uv_to_output_refused(self):
        self.assertRefused(VANILLA.replace('mov o0.zw, l(0,0,0,1.000000)', 'mov o0.zw, v3.xyxx'), 'reaches output')

    def test_haze_into_other_texture_coordinate_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.xyxx\n' + S + ' r1.xy, r0.xyxx, t1.xyzw, s0\n'
            + S + ' r2.x, r1.xyxx, t2.xyzw, s0\nmov o0, r2.xxxx\nret\n', 'feeds a coordinate')

    def test_derivative_of_haze_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.xyxx\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\n'
            'deriv_rtx r2.x, r1.x\nmov o0, r2.xxxx\nret\n', 'derivative')

    def test_haze_controlled_discard_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.xyxx\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\n'
            'discard_nz r1.x\nmov o0, r1.xxxx\nret\n', 'control flow')

    def test_haze_controlled_branch_refused(self):
        self.assertRefused(
            'mov r0.xy, v3.xyxx\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\n'
            'if_nz r1.x\nmov o0, l(1)\nendif\nret\n', 'control flow')

    def test_gather_refused(self):
        self.assertRefused(
            'gather4_indexable(texture2d)(float,float,float,float) r0.xyzw, v3.xyxx, t0.xyzw, s0.x\n'
            'mov o0, r0\nret\n', 'plain sample')

    def test_explicit_lod_refused(self):
        self.assertRefused(
            'sample_l_indexable(texture2d)(float,float,float,float) r0.xyzw, v3.xyxx, t0.xyzw, s0, l(0)\n'
            'mov o0, r0\nret\n', 'plain sample')

    def test_indexed_load_refused(self):
        self.assertRefused('ld_indexable(texture2d)(float,float,float,float) r0.xyzw, l(1,1,0,0), t0.xyzw\n'
                           'mov o0, r0\nret\n', 'plain sample')

    def test_missing_anchor_refused(self):
        header = HEADER.replace('TEXCOORD                 1   xyzw        3', 'TEXCOORD                 5   xyzw        3')
        self.assertRefused(VANILLA, 'semantic', header)

    def test_uv_independent_sample_is_accepted(self):
        ev = run('mul r0.xy, cb0[35].xxxx, l(0.5, 0.5, 0, 0)\n' + S + ' r1.x, r0.xyxx, t0.xyzw, s0\n'
                 'mov o0, r1.xxxx\nret\n')
        self.assertEqual(ev.issues, [])
        self.assertEqual(ev.found['uv_linear'], 0)

    def test_binds(self):
        self.assertTrue(dist.binds(v.Shader(HEADER)))
        self.assertFalse(dist.binds(v.Shader('// t_xml_emissive_distortion texture float4 2d t0 1\nps_5_0\n')))


if __name__ == '__main__':
    unittest.main()
