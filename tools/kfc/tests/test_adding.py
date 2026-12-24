# SPDX-License-Identifier: MIT
"""Deterministic sum() across Python 3.10–3.14 (kfc/adding.py):
- pinned expected IEEE-754 bits for 340+ sums generated on Python 3.14 (runs on every Python),
- random comparison of our _sum against built-in sum on Python 3.12+ (pure floats on 3.12–3.13, all types on 3.14+),
- AST guard failing whenever any cook module calls sum() without importing it from kfc.adding.

    python3 -m unittest discover -s tools/kfc/tests -p test_adding.py -v
"""
import ast
import builtins
import decimal
import fractions
import math
import random
import struct
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))

from kfc import adding  # noqa: E402

COOK_TOOLS = ("kfc", "modelcook", "animcook", "soundcook", "impact", "bootsnap", "vfxcook")
SKIP_DIRS = {"tests", "samples", "lab", "native", "__pycache__", "node_modules"}


class SubFloat(float):
    pass


class SubInt(int):
    pass


# Python changed this within 3.14: 3.14.10 compensates bools and int subclasses between floats, 3.14.11 does not (kfc/adding.py).
BUILTIN_LIKE_OURS = sys.version_info < (3, 14) or builtins.sum([1.0, 1e100, True, -1e100]) == 0.0
NOT_COVERED = ("bool_between_floats", "subint_mid")


def bits(x):
    """Canonical bit representation distinguishing float -0.0/NaN, complex, int, bool."""
    if type(x) is bool:
        return f"b:{int(x)}"
    if type(x) is int:
        return f"i:{x}"
    if type(x) is float:
        if math.isnan(x):
            return "f:nan"
        return "f:" + struct.pack("<d", x).hex()
    if type(x) is complex:
        r = "nan" if math.isnan(x.real) else struct.pack("<d", x.real).hex()
        i = "nan" if math.isnan(x.imag) else struct.pack("<d", x.imag).hex()
        return f"c:{r}:{i}"
    return f"{type(x).__name__}:{x!r}"


def _rand_float(rng, mode):
    if mode == 0:
        return rng.uniform(-1.0, 1.0)
    if mode == 1:
        return rng.uniform(-1000.0, 1000.0)
    if mode == 2:
        return math.ldexp(rng.uniform(-1.0, 1.0), rng.randint(-60, 60))
    return rng.choice((-1.0, 1.0)) * (10.0 ** rng.randint(-18, 18)) * rng.random()


def golden_cases():
    """Deterministic list of (label, items, start_or_None) covering floats, ints between floats, complex, edges."""
    cases = [
        ("empty", [], None),
        ("empty_int", [], 7),
        ("empty_f0", [], 0.0),
        ("empty_neg0", [], -0.0),
        ("neg0_default", [-0.0], None),
        ("neg0_neg0", [-0.0], -0.0),
        ("neg0_pair", [-0.0, -0.0], -0.0),
        ("neg0_pos0", [-0.0, 0.0], -0.0),
        ("pos0_neg0", [0.0, -0.0], -0.0),
        ("cancel_pos", [1.0, -1.0], None),
        ("cancel_neg0", [-1.0, 1.0], -0.0),
        ("cancel_tiny", [-0.0, 1e-300, -1e-300], -0.0),
        ("neumaier_classic", [1.0, 1e100, 1.0, -1e100], None),
        ("neumaier_start_f", [1e100, 1.0, -1e100], 1.0),
        ("neumaier_int_small", [0.1, 1, 0.2, 2, 0.3], None),
        ("neumaier_int_tiny", [1e-16, 1, 1e-16], None),
        ("neumaier_int_between", [1.0, 10**18, 1.0, -(10**18)], None),
        ("neumaier_bigint_between", [1.0, 10**30, 1.0, -(10**30)], None),
        ("neumaier_int53_plus1", [0.0, 2**53 + 1, 0.5], None),
        ("ints_then_float", [1, 2, 0.1, 0.2, 0.3], None),
        ("ints_then_cancel", [1, 2, 1e100, 0.5, -1e100], None),
        ("bool_only", [True, True, False], None),
        ("bool_between_floats", [1.0, 1e100, True, -1e100], None),
        ("subint_mid", [1.0, 1e100, SubInt(1), -1e100], None),
        ("subfloat_item", [SubFloat(1.0), 1e100, 1.0, -1e100], None),
        ("subfloat_start", [1e100, 1.0, -1e100], SubFloat(1.0)),
        ("subfloat_mid", [1.0, 1e100, SubFloat(1.0), -1e100], None),
        ("subint_start", [1.0, 1e100, 1.0, -1e100], SubInt(0)),
        ("bool_start", [1.0, 1e100, 1.0, -1e100], False),
        ("inf_pos", [1.0, float("inf"), 2.0], None),
        ("inf_neg", [1.0, float("-inf"), 2.0], None),
        ("inf_cancel", [float("inf"), float("-inf")], None),
        ("overflow_pos", [1e308, 1e308, -1e308], None),
        ("overflow_pos2", [1.7e308, 1.7e308], None),
        ("overflow_neg", [-1e308, -1e308, 1e308], None),
        ("nan_mid", [1.0, float("nan"), 2.0], None),
        ("nan_start", [1.0, 2.0], float("nan")),
        ("complex_cancel", [1 + 2j, 1e100 + 0j, 1 + 0j, -1e100 + 0j], None),
        ("complex_start", [1e100, 1.0, -1e100], 1 + 0j),
        ("float_then_complex", [1.0, 1j, 1e100, 1.0, -1e100], None),
        ("complex_mixed_int", [0.1 + 0.1j, 1, 0.2, 2, 0.3 - 0.1j], None),
    ]
    rng = random.Random(20261223)
    # 250 random float lists covering dot3, matmul4, skin weights, long cancellation lists, and float starts
    for i in range(250):
        kind = i % 5
        if kind == 0:  # 3-vector norm-sq / dot
            vals = [_rand_float(rng, 0) * _rand_float(rng, 0) for _ in range(3)]
            st = None
        elif kind == 1:  # 4-element matmul row
            vals = [_rand_float(rng, 1) * _rand_float(rng, 0) for _ in range(4)]
            st = None
        elif kind == 2:  # 4 skin weights
            vals = [rng.random() for _ in range(4)]
            st = None
        elif kind == 3:  # longer varied-exponent list
            n = rng.randint(5, 32)
            vals = [_rand_float(rng, i % 4) for _ in range(n)]
            st = None
        else:  # float start + cancellation
            n = rng.randint(4, 16)
            vals = [_rand_float(rng, 2) for _ in range(n)]
            vals.append(-vals[0])
            st = _rand_float(rng, 0)
        cases.append((f"rf_{i:03d}", vals, st))
    # 40 mixed int + float lists
    for i in range(40):
        n = rng.randint(3, 14)
        vals = [rng.randint(-50, 50) if rng.random() < 0.35 else _rand_float(rng, i % 3) for _ in range(n)]
        st = None if i % 3 else _rand_float(rng, 0)
        cases.append((f"mix_{i:02d}", vals, st))
    # 20 complex lists
    for i in range(20):
        n = rng.randint(3, 12)
        vals = [complex(_rand_float(rng, i % 3), _rand_float(rng, (i + 1) % 3)) for _ in range(n)]
        cases.append((f"cx_{i:02d}", vals, None if i % 2 else complex(_rand_float(rng, 0), _rand_float(rng, 0))))
    return cases


# Generated on Python 3.14.11 (Linux x86_64) via builtins.sum on golden_cases().
EXPECTED_314 = (
    "i:0", "i:7", "f:0000000000000000", "f:0000000000000080", "f:0000000000000000", "f:0000000000000080",
    "f:0000000000000080", "f:0000000000000000", "f:0000000000000000", "f:0000000000000000", "f:0000000000000000", "f:0000000000000000",
    "f:0000000000000040", "f:0000000000000040", "f:cdcccccccccc0c40", "f:010000000000f03f", "f:0000000000000040", "f:0000000000000040",
    "f:0000000000004043", "f:cdcccccccccc0c40", "f:000000000000e03f", "i:2", "f:0000000000000000", "f:0000000000000000",
    "f:0000000000000040", "f:0000000000000000", "f:0000000000000000", "f:0000000000000000", "f:0000000000000000", "f:000000000000f07f",
    "f:000000000000f0ff", "f:nan", "f:000000000000f07f", "f:000000000000f07f", "f:000000000000f0ff", "f:nan",
    "f:nan", "c:0000000000000040:0000000000000040", "c:0000000000000040:0000000000000000", "c:0000000000000040:000000000000f03f", "c:cdcccccccccc0c40:0000000000000000", "f:33b21dc6372bcb3f",
    "f:4b1ac7e4d8c26740", "f:5e5603ec428a0640", "f:f63d772cb4a4a7c3", "f:092f8ac02d5c3e43", "f:726c6be891bee13f", "f:6013e2e0e20f98c0",
    "f:18af978c1eb7f53f", "f:f0e91f558319f1bf", "f:602469b38f547ac0", "f:6ece4c1b7bc5cbbf", "f:86730408c9b97f40", "f:437e1e63a43c0840",
    "f:b400af207f5bb4c0", "f:4d95d6c264e968c3", "f:d26c12f0731ae03f", "f:b93227b652876bc0", "f:d56e6ee5f41a0840", "f:277fca4db88d73c2",
    "f:e7e8f9e8e98b2d43", "f:48e5b808ea88e8bf", "f:a9e8324a98588140", "f:b9922cf3f2c2f83f", "f:8beac949abb1a143", "f:02ea0e2595cd41c3",
    "f:c29aa8730422bf3f", "f:18fad80d04f13c40", "f:697fb28301cc0940", "f:68c31dc9351bf3bf", "f:13ababe6103f4942", "f:f19a782ef8a9c5bf",
    "f:1115d9007bad7ec0", "f:4211db2453dc0840", "f:d14539e6c81b9240", "f:ba426cc47268a7c3", "f:094090e9baa0e33f", "f:ea939cfd08694f40",
    "f:600c4e0a76e20940", "f:e82f8531de82b043", "f:f7b5580869ae2bc3", "f:118b65f78d3ae5bf", "f:de7ffeda7dfb7040", "f:f261a99e98ae0040",
    "f:d14a05cb90cef041", "f:c2f451984dfa6843", "f:8f70c3b98101e13f", "f:e90e71c0fc189bc0", "f:feeb6f75e3befd3f", "f:26efad93f3d3fbbf",
    "f:cdca684772f75a43", "f:54e109f4c5a5f03f", "f:9293c7ae6c448940", "f:7df4b5df38150340", "f:4d7dd56c8645a140", "f:a0869d08a77130c3",
    "f:4c26c6ba2efed1bf", "f:2b06377f1be07cc0", "f:d13bd2a11c8c0040", "f:1561324b43c156c2", "f:bf6ba27e03c6cec2", "f:00ef3213aaef5bbf",
    "f:d1cddc84ee2290c0", "f:dceb2c411fe60740", "f:f34e0617b42d8243", "f:edb8d9c1d18f5143", "f:5494b38af3f8de3f", "f:7db9252597548b40",
    "f:ff69703a0063f83f", "f:d401d1e788c4ddbf", "f:fd1bb62f8a16b7c1", "f:9ff7a3c15ddde3bf", "f:86c2c09aa72971c0", "f:0d2fe87474770140",
    "f:68299df596415a40", "f:007c68e106694543", "f:ab555f9650e1d4bf", "f:f2acec6753dc86c0", "f:f2441063b307f53f", "f:81525b0484938743",
    "f:f38a2cf7647802c2", "f:0696df38ec79ca3f", "f:e9be92f0b6798f40", "f:56f1b3435e12f43f", "f:88686ae9014f3ec3", "f:5a83be39af7a1b43",
    "f:94b2dd6a2ea5d3bf", "f:ca55d8f854356a40", "f:7c72ce2b3f340240", "f:6de6f01912dafabf", "f:1477cc4ab01d1643", "f:02d22f75cbccb43f",
    "f:ae85ebca667f8040", "f:34a3eba3e4a9f73f", "f:0064d50b1a0dea3f", "f:3426c99025f66842", "f:d7fdc791a2fed6bf", "f:d851748013a574c0",
    "f:f37df20d1efdfd3f", "f:5464a49123fee1c2", "f:126bbfda72e83842", "f:ca274f7f6d61c1bf", "f:7f83ff7788ac8740", "f:eecb30b153740240",
    "f:338f20a48c43a8c3", "f:6e1ca81cfbaa4943", "f:5ab04a33638ae8bf", "f:bc5da1abd7ea7bc0", "f:aa196e716421ff3f", "f:02a2a8c1495af23f",
    "f:0c1afbd1080eb13f", "f:acd081d905b4d2bf", "f:9048ec74e55479c0", "f:a8b718152b9f0240", "f:3ea947e7ffc4b6c0", "f:624a548217e2e2c2",
    "f:989a00c464cfd53f", "f:5317bb2e60ab9740", "f:1415ca0017a0f73f", "f:b97fd66bbeac5143", "f:0eff84cd9cb16d40", "f:10da30732264c8bf",
    "f:00a7cb098c73de3f", "f:bf6b18c18ae40140", "f:4c2cd974b7dac043", "f:c5842332fab61243", "f:f52fb3844c9ff73f", "f:5c24eac53e1d7840",
    "f:99b2caeea83f0140", "f:bd6f9ed30af1f0bf", "f:af16ea7ac59c6143", "f:d1ee8be36822d8bf", "f:64e0175857178740", "f:503785551c1dfc3f",
    "f:3c2446d09a099740", "f:f8ec4188bce6bf41", "f:b97bd8e28dbdd7bf", "f:9420fe6cfaaa99c0", "f:38e50e60a3cefb3f", "f:e24428e4525252c3",
    "f:143b75ae8e091cc3", "f:ee4e489b790cbbbf", "f:b8ddcb62881787c0", "f:e2eb3321f2b80440", "f:06f39de2f36137c3", "f:88df164eee899843",
    "f:a4993f5c0f1dcebf", "f:d9a5449fa24a6040", "f:15bd9191ccbcf73f", "f:e37761e6fce10a40", "f:397985e0eb94fd41", "f:36a9719f1452dbbf",
    "f:9c3be9afa15280c0", "f:080066ad64890840", "f:480fc362383088c0", "f:3a226436c6188bc3", "f:0bc580a6d438cf3f", "f:8eb077ed376c93c0",
    "f:3a2c35b24f5dfd3f", "f:9e3c35f98c139b42", "f:84f0381efd59d2c2", "f:6e575658df4dd53f", "f:cbc9f7d93b418040", "f:4a509ed5a3eef23f",
    "f:8d7ee04b2e592042", "f:fb581e0dbb6cfac1", "f:447b953e1fdde13f", "f:6c6e14c47f768040", "f:5959a24c95b40040", "f:5a02f40637de15c0",
    "f:803ff0666492f9c2", "f:7696535d47e4d9bf", "f:27086031aa7a7240", "f:eed6174fd9f00340", "f:317a9ce458f295c0", "f:2bd489bd84d325c3",
    "f:2cbc988992c4c23f", "f:77cf1dd525c84240", "f:50ce6732060bef3f", "f:77043c35cd8e7b42", "f:ba2aacf229b1f741", "f:f4fec118991ad93f",
    "f:dca084b35ec78240", "f:7ff5d6b63b14fb3f", "f:af4f4bb439de7543", "f:c29ad33ef3866f43", "f:972dd3923942debf", "f:d05819857f8b7dc0",
    "f:12f6dbc77908f73f", "f:20be526a604ca4bf", "f:879b07ddb02b4943", "f:f2cea41056f3d03f", "f:949a9e16647c6240", "f:7f6f063c34090640",
    "f:843c563ddf0da040", "f:0fa438005ee8f741", "f:ab6639fb3711e4bf", "f:71274cb5f7468740", "f:18e0500dc8b3ff3f", "f:ee9b97c118dcaa43",
    "f:4052a6553e176fc3", "f:5586812f3e14e03f", "f:db5f0d52de345dc0", "f:76d1a2b0af910140", "f:8b95fff71835a643", "f:9ace3ce6527764c2",
    "f:c2807bc0f3e9de3f", "f:90e61ec614f574c0", "f:489b8f61b80cf33f", "f:4e5ab1e8c60900c0", "f:20ea6cce94ad1e42", "f:e4d8faf8ff31a63f",
    "f:332a20fcd7d37940", "f:a1034add61b80740", "f:3a780c5340548240", "f:d71f32567b4e93c3", "f:b75f91eefa808cbf", "f:bd4f81ed78bb47c0",
    "f:993906ae2191ec3f", "f:9a40b4a19dc19fc3", "f:508f07d99f7b72c3", "f:46b4b3a17d1cd0bf", "f:8bedf2abbab974c0", "f:e1d8fd3836f20140",
    "f:5c7c194f04bb7143", "f:180dbd23019e4ac3", "f:37d70463e223f5bf", "f:75998dfb9be475c0", "f:880262241da6fd3f", "f:11a43fe2ee04f0bf",
    "f:bbd5703125bae242", "f:64bd19f8a5b3e8bf", "f:eeaf3c0a476b5340", "f:57ee788e59560140", "f:a1b48825b826a240", "f:00d9014e3d568dc2",
    "f:d993450912fcc9bf", "f:f6b1d5e7729564c0", "f:f9b795ecef23f13f", "f:c68c136dca813dc3", "f:c75340d23ecd2342", "f:7ded5938e0bdcc3f",
    "f:e3bc0d4bbfc69840", "f:f6e53f4db029f93f", "f:6623450adde496c3", "f:625df26cfb672fc3", "f:324813e1f8e9da3f", "f:47ee2d19f41379c0",
    "f:e49c4f22b9abfc3f", "f:3c4261d367fff5bf", "f:1058932225b298c1", "f:1b5be9a7ce3c4a40", "f:ea79b6d7abc7a640", "f:29aca70a16d75e43",
    "f:d2643d8b1f19eabf", "f:3cce3fce273283c0", "f:0aba566dca3315c0", "f:8843c19d6b690340", "f:d626738d6d5c97c0", "f:ff077663c9ad6b43",
    "f:faa298dd8f2a1040", "f:1a0aa7f2af5e70c0", "f:d7706fc47e7448c2", "f:c4623eb4c30f4bc0", "f:710425f5c01d9140", "f:71ef6b1301e70ac0",
    "f:4b7645fb70e859c0", "f:eb8da752bb358040", "f:f4329e4a0bdb22c3", "f:f48f7566b55c5740", "f:bac4907600368640", "f:867ec923899df4c2",
    "f:95bb8612d41a4cc0", "f:c7b80b19a7c18c40", "f:04465c0dff654dc3", "f:87fdc65abb2227c0", "f:fe144268886762c0", "f:5e47057a2401cdc2",
    "f:744fef6d7a0242c0", "f:ddc4b68328599fc0", "f:8cf09eb963c96343", "f:41d58399b85041c0", "f:ba8b24e2a5388240", "f:e5365e1a67fa8ec1",
    "f:b608dfceb2d71240", "f:53cb8501e6858340", "f:8c027abd47f16243", "f:70adb33cdf9f5440", "f:b244c71fc5249140", "f:d0a3bab0e9916042",
    "f:e4ddbe63e2596740", "c:332beb29f2f40ec0:077edeb2480059c0", "c:7d238cabfde1a0c0:122a1b7fc7a027c3", "c:2ec100d736364342:cc18e5158454f8bf", "c:3ce9c3c75f8ef43f:d0746ddee49f86c0", "c:eea2f4539f8ca740:9b7d9b973a1496c3",
    "c:27180d6bb3ef90c3:a28dd4c6d5560540", "c:e879e82aee8c0740:c71f41b1967d9dc0", "c:c020ce324a677340:4748fd01f3d296c3", "c:5061741f412e59c3:7e27c3222991f93f", "c:e425a90c32e4f1bf:7048fc0fc61193c0", "c:cedc237e6731a4c0:f6c36c37ef0d8143",
    "c:32bcb23f78a91043:a628881b4bd3e83f", "c:387971d57375f13f:5e5aac3c74b69e40", "c:a0717f4af1757ec0:eba99317ababa3c2", "c:b5a15ecf366ed740:62415bf15455ecbf", "c:198713ad439df5bf:9b82b08918f08f40", "c:ff9848a71d9e8540:c5cc00dd3105c942",
    "c:cf1695fa5b4e79c3:58486fa11495dc3f", "c:8cf3428cf3e3f9bf:6194c34424b38c40", "c:9209db583c639fc0:526a3049272493c3",
)


def unimported_sum_lines(source, filename="<string>", *, allow_relative=True):
    """Line numbers where `source` uses builtin sum without importing it from kfc.adding (or .adding in tools/kfc/kfc)."""
    tree = ast.parse(source, filename=filename)
    imported = False
    builtin_names = {"builtins", "__builtins__"}
    for node in tree.body:
        if isinstance(node, ast.ImportFrom) and node.module in ("kfc.adding", "adding"):
            if node.module == "kfc.adding" or (allow_relative and node.level >= 1):
                if any(a.name == "sum" and (a.asname is None or a.asname == "sum") for a in node.names):
                    imported = True
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for a in node.names:
                if a.name == "builtins":
                    builtin_names.add(a.asname or a.name)
    lines = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.ImportFrom) and node.module == "builtins":
            if any(a.name == "sum" for a in node.names):
                lines.add(node.lineno)
        elif (isinstance(node, ast.Attribute) and node.attr == "sum"
              and isinstance(node.value, ast.Name) and node.value.id in builtin_names):
            lines.add(node.lineno)
        elif (isinstance(node, ast.Subscript)
              and isinstance(node.value, ast.Name) and node.value.id == "__builtins__"
              and isinstance(node.slice, ast.Constant) and node.slice.value == "sum"):
            lines.add(node.lineno)
        elif not imported and isinstance(node, ast.Name) and node.id == "sum" and isinstance(node.ctx, ast.Load):
            lines.add(node.lineno)
    return sorted(lines)


class GoldenBits(unittest.TestCase):
    def test_expected_314_bits(self):
        cases = golden_cases()
        self.assertEqual(len(EXPECTED_314), len(cases), "EXPECTED_314 table size matches golden_cases()")
        for (label, items, st), want in zip(cases, EXPECTED_314):
            with self.subTest(case=label):
                got_pub = adding.sum(items) if st is None else adding.sum(items, st)
                got_impl = adding._sum(items) if st is None else adding._sum(items, st)
                if BUILTIN_LIKE_OURS or label not in NOT_COVERED:
                    self.assertEqual(bits(got_pub), want, f"adding.sum({label})")
                self.assertEqual(bits(got_impl), want, f"adding._sum({label})")

    def test_public_sum_identity(self):
        if sys.version_info >= (3, 14):
            self.assertIs(adding.sum, builtins.sum)
        else:
            self.assertIs(adding.sum, adding._sum)

    def test_three_tuple_fast_path_matches_general(self):
        """3-tuples of floats take the unrolled fast path; verify it matches list inputs bit for bit."""
        triples = [
            (-0.0, -0.0, -0.0),
            (0.0, -0.0, -0.0),
            (1e308, 1e308, -1e308),
            (-1e308, -1e308, 1e308),
            (float("inf"), float("-inf"), 1.0),
            (1.0, float("nan"), 2.0),
            (1.0, 1e100, -1e100),
            (1e100, 1.0, -1e100),
            (0.1, 0.2, 0.3),
            (SubFloat(1.0), 1e100, -1e100),
        ]
        for t in triples:
            for st in (None, 0, False, 0.0, -0.0):
                got_t = adding._sum(t) if st is None else adding._sum(t, st)
                got_l = adding._sum(list(t)) if st is None else adding._sum(list(t), st)
                self.assertEqual(bits(got_t), bits(got_l), f"triple={t!r} start={st!r}")

    def test_semantics_and_errors(self):
        self.assertEqual(adding._sum(x * 0.1 for x in range(1, 5)), adding._sum([0.1, 0.2, 0.3, 0.4]))
        self.assertEqual(adding._sum([0.1, 0.2], start=0.3), adding._sum([0.1, 0.2], 0.3))
        self.assertEqual(adding._sum([[1], [2]], []), [1, 2])
        self.assertEqual(adding._sum([decimal.Decimal("0.1"), decimal.Decimal("0.2")]), decimal.Decimal("0.3"))
        self.assertEqual(adding._sum([fractions.Fraction(1, 3), fractions.Fraction(1, 6)]), fractions.Fraction(1, 2))
        empty = []
        self.assertEqual(adding._sum([[1], [2]], empty), [1, 2])
        self.assertEqual(empty, [], "start list must not be mutated")
        with self.assertRaises(TypeError):
            adding._sum(["a"], "")
        with self.assertRaises(TypeError):
            adding._sum([b"a"], b"")
        with self.assertRaises(TypeError):
            adding._sum([b"a"], bytearray())
        with self.assertRaises(TypeError):
            adding._sum(123)
        with self.assertRaises(TypeError):
            adding._sum(123, "")
        with self.assertRaises(OverflowError):
            adding._sum([1.0, 10**400])

    def test_large_int_overflow_exits_fast_loop(self):
        """CPython 3.14 leaves the int loop on C long / Py_ssize_t overflow and finishes in the generic loop."""
        long_max = (1 << (8 * struct.calcsize("l") - 1)) - 1
        long_min = -long_max - 1
        ssize_max = sys.maxsize
        zero = bits(0.0)
        two = bits(2.0)
        # Overflowing start or item skips compensated float/complex loops
        for items, st in (
            ([1.0, 1e100, 1.0, -1e100], long_max + 1),
            ([1.0, 1e100, 1.0, -1e100], long_min - 1),
            ([1.0, 1e100, 1.0, -1e100], 10**20),
            ([long_max + 1, -(long_max + 1), 1.0, 1e100, 1.0, -1e100], None),
            ([long_min - 1, -(long_min - 1), 1.0, 1e100, 1.0, -1e100], None),
            ([10**30, -(10**30), 1.0, 1e100, 1.0, -1e100], None),
            ([ssize_max, 1, 1.0, 1e100, 1.0, -1e100], None),
            ([1 << 62, 1 << 62, 1.0, 1e100, 1.0, -1e100], None),
        ):
            got = adding._sum(items) if st is None else adding._sum(items, st)
            self.assertEqual(bits(got), zero, f"items={items!r} start={st!r}")
            if sys.version_info >= (3, 14):
                want = builtins.sum(items) if st is None else builtins.sum(items, st)
                self.assertEqual(bits(got), bits(want))
        # Within C long / Py_ssize_t bounds, the int loop stays active and transitions to compensated float
        self.assertEqual(bits(adding._sum([long_max, -long_max, 1.0, 1e100, 1.0, -1e100])), two)
        self.assertEqual(bits(adding._sum([long_max + 1, 1j, 1e100, 1.0, -1e100])), bits(1j))

    def test_complex_negative_zero_sign_preserved(self):
        """Python 3.14 preserves -0.0j across mixed complex+real addition (including bool / plain int & float subclasses)."""
        c = complex(1.0, -0.0)
        for items, st, want in (
            ([True], c, complex(2.0, -0.0)),
            ([c, True], None, complex(2.0, -0.0)),
            ([c, SubInt(1)], None, complex(2.0, -0.0)),
            ([c, SubFloat(2.0)], None, complex(3.0, -0.0)),
            ([1.0, c], None, complex(2.0, -0.0)),
            ([-0.0, c], None, complex(1.0, -0.0)),
        ):
            got = adding._sum(items) if st is None else adding._sum(items, st)
            self.assertEqual(bits(got), bits(want), f"items={items!r} start={st!r}")
            if sys.version_info >= (3, 14):
                b = builtins.sum(items) if st is None else builtins.sum(items, st)
                self.assertEqual(bits(got), bits(b))
        # Fuzzed regression: int in complex loop followed by bool must keep -0.0j on Python 3.10-3.13
        got = adding._sum([-7322831772, True], complex(-9.597483830495643e16, -0.0))
        self.assertEqual(bits(got), "c:bb4650d1894f75c3:0000000000000080")
        if sys.version_info >= (3, 14):
            self.assertEqual(bits(got), bits(builtins.sum([-7322831772, True], complex(-9.597483830495643e16, -0.0))))


@unittest.skipIf(sys.version_info < (3, 12), "built-in compensated sum starts in Python 3.12")
class MatchesBuiltin(unittest.TestCase):
    def test_random_pure_floats_match_builtin_312_plus(self):
        rng = random.Random(123456789)
        for i in range(2000):
            n = rng.randint(0, 48)
            mode = i % 4
            vals = [_rand_float(rng, mode) for _ in range(n)]
            if i % 17 == 0 and vals:
                vals[rng.randrange(n)] = rng.choice((0.0, -0.0, float("inf"), float("-inf"), float("nan"), 1e308, -1e308))
            st = None if i % 3 else rng.choice((0.0, -0.0, _rand_float(rng, 0)))
            got = adding._sum(vals) if st is None else adding._sum(vals, st)
            want = builtins.sum(vals) if st is None else builtins.sum(vals, st)
            self.assertEqual(bits(got), bits(want), f"pure float trial {i}: st={st!r}")

    @unittest.skipIf(sys.version_info < (3, 14), "int-between-floats and complex compensation starts in Python 3.14")
    def test_random_mixed_and_complex_match_builtin_314_plus(self):
        rng = random.Random(987654321)
        for i in range(1000):
            n = rng.randint(1, 32)
            vals = []
            seen_float = False
            for _ in range(n):
                r = rng.random()
                if r < 0.3:
                    vals.append(rng.randint(-10**12, 10**12) if seen_float else rng.randint(-10**8, 10**8))
                elif r < 0.35:
                    flag = rng.choice((True, False))
                    vals.append(flag if BUILTIN_LIKE_OURS else int(flag))
                else:
                    vals.append(_rand_float(rng, i % 4))
                    seen_float = True
            st = None if i % 3 else rng.choice((0, 0.0, -0.0, _rand_float(rng, 0), rng.randint(-100, 100)))
            got = adding._sum(vals) if st is None else adding._sum(vals, st)
            want = builtins.sum(vals) if st is None else builtins.sum(vals, st)
            self.assertEqual(bits(got), bits(want), f"mixed trial {i}: st={st!r} vals={vals!r}")
        for i in range(500):
            n = rng.randint(1, 20)
            vals = []
            for _ in range(n):
                r = rng.random()
                if r < 0.5:
                    vals.append(complex(_rand_float(rng, i % 3), _rand_float(rng, (i + 1) % 3)))
                elif r < 0.8:
                    vals.append(_rand_float(rng, i % 3))
                else:
                    vals.append(rng.randint(-10**6, 10**6))
            st = None if i % 2 else complex(_rand_float(rng, 0), _rand_float(rng, 0))
            got = adding._sum(vals) if st is None else adding._sum(vals, st)
            want = builtins.sum(vals) if st is None else builtins.sum(vals, st)
            self.assertEqual(bits(got), bits(want), f"complex trial {i}: st={st!r}")


class CookModulesImportSum(unittest.TestCase):
    def test_every_cook_module_calling_sum_imports_it(self):
        missing = []
        checked = 0
        for tool in COOK_TOOLS:
            root = REPO / "tools" / tool
            if not root.is_dir():
                continue
            for path in sorted(root.rglob("*.py")):
                rel = path.relative_to(REPO)
                if any(part in SKIP_DIRS for part in rel.parts):
                    continue
                if rel.as_posix() == "tools/kfc/kfc/adding.py":
                    continue
                checked += 1
                allow_relative = rel.parts[:3] == ("tools", "kfc", "kfc")
                lines = unimported_sum_lines(path.read_text(encoding="utf-8"), str(rel), allow_relative=allow_relative)
                if lines:
                    missing.append(f"{rel.as_posix()}:{','.join(map(str, lines))}")
        self.assertGreater(checked, 40, "expected to scan cook tool modules")
        self.assertEqual(missing, [], "cook modules using builtin sum without `from kfc.adding import sum`: " + ", ".join(missing))

    def test_guard_catches_unimported_sum(self):
        self.assertEqual(unimported_sum_lines("x = sum([0.1, 0.2])\n"), [1])
        self.assertEqual(unimported_sum_lines("xs = list(map(sum, [[0.1, 0.2]]))\n"), [1])
        self.assertEqual(unimported_sum_lines("fn = sum\n"), [1])
        self.assertEqual(unimported_sum_lines("from kfc.adding import sum\nx = sum([0.1, 0.2])\n"), [])
        self.assertEqual(unimported_sum_lines("from kfc.adding import sum\nimport builtins\nx = builtins.sum([0.1, 0.2])\n"), [3])
        self.assertEqual(unimported_sum_lines("import builtins as b\nx = b.sum([0.1, 0.2])\n"), [2])
        self.assertEqual(unimported_sum_lines("from builtins import sum as raw_sum\nx = raw_sum([0.1, 0.2])\n"), [1])
        self.assertEqual(unimported_sum_lines("x = __builtins__['sum']([0.1, 0.2])\n"), [1])
        self.assertEqual(unimported_sum_lines("from .adding import sum\nx = sum([0.1, 0.2])\n", allow_relative=True), [])
        self.assertEqual(unimported_sum_lines("from .adding import sum\nx = sum([0.1, 0.2])\n", allow_relative=False), [2])
        self.assertEqual(unimported_sum_lines("x = obj.sum([0.1, 0.2])\n"), [])


if __name__ == "__main__":
    unittest.main()
