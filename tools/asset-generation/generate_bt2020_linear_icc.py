#!/usr/bin/env python3
"""Little CMS で BT.2020、D65、ガンマ 1.0 の ICC プロファイルを生成する。

既定では製品に埋め込む ICC を上書きする。比較用の出力先は --output で指定する。
Windows では --lcms-library に Little CMS ライブラリのパスを指定する。
"""

from __future__ import annotations

import argparse
import ctypes
import os
import pathlib
import sys


class CIExyY(ctypes.Structure):
    _fields_ = [("x", ctypes.c_double), ("y", ctypes.c_double), ("Y", ctypes.c_double)]


class CIExyYTriple(ctypes.Structure):
    _fields_ = [("Red", CIExyY), ("Green", CIExyY), ("Blue", CIExyY)]


def main() -> int:
    repository = pathlib.Path(__file__).resolve().parents[2]
    parser = argparse.ArgumentParser(description=__doc__)
    profile_path = (
        repository / "src" / "YMM4ColorManagementPlugin" / "ColorModel" / "Icc"
        / "ITU-R_BT2020_D65_linear.icc"
    )
    parser.add_argument("--output", type=pathlib.Path, default=profile_path)
    parser.add_argument(
        "--lcms-library",
        required=os.name == "nt",
        default=None if os.name == "nt" else "liblcms2.so.2",
    )
    arguments = parser.parse_args()
    output = arguments.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)

    lcms = ctypes.CDLL(arguments.lcms_library)
    lcms.cmsBuildGamma.argtypes = [ctypes.c_void_p, ctypes.c_double]
    lcms.cmsBuildGamma.restype = ctypes.c_void_p
    lcms.cmsCreateRGBProfile.argtypes = [
        ctypes.POINTER(CIExyY),
        ctypes.POINTER(CIExyYTriple),
        ctypes.POINTER(ctypes.c_void_p),
    ]
    lcms.cmsCreateRGBProfile.restype = ctypes.c_void_p
    lcms.cmsSetProfileVersion.argtypes = [ctypes.c_void_p, ctypes.c_double]
    lcms.cmsSetProfileVersion.restype = None
    lcms.cmsMD5computeID.argtypes = [ctypes.c_void_p]
    lcms.cmsMD5computeID.restype = ctypes.c_int
    lcms.cmsSaveProfileToFile.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
    lcms.cmsSaveProfileToFile.restype = ctypes.c_int
    lcms.cmsCloseProfile.argtypes = [ctypes.c_void_p]
    lcms.cmsCloseProfile.restype = None
    lcms.cmsFreeToneCurve.argtypes = [ctypes.c_void_p]
    lcms.cmsFreeToneCurve.restype = None

    d65 = CIExyY(0.3127, 0.3290, 1.0)
    bt2020 = CIExyYTriple(
        CIExyY(0.708, 0.292, 1.0),
        CIExyY(0.170, 0.797, 1.0),
        CIExyY(0.131, 0.046, 1.0),
    )
    linear = lcms.cmsBuildGamma(None, 1.0)
    if not linear:
        raise RuntimeError("cmsBuildGamma(gamma=1.0) failed")

    # 同じ線形カーブを RGB の 3 成分に渡す。カーブの解放は呼び出し元が一度行う。
    curves = (ctypes.c_void_p * 3)(linear, linear, linear)
    profile = lcms.cmsCreateRGBProfile(ctypes.byref(d65), ctypes.byref(bt2020), curves)
    if not profile:
        lcms.cmsFreeToneCurve(linear)
        raise RuntimeError("cmsCreateRGBProfile failed")

    try:
        lcms.cmsSetProfileVersion(profile, 4.3)
        # プロファイル ID は、保存するバージョンを設定してから計算する。
        if not lcms.cmsMD5computeID(profile):
            raise RuntimeError("cmsMD5computeID failed")
        if not lcms.cmsSaveProfileToFile(profile, str(output).encode()):
            raise RuntimeError(f"cmsSaveProfileToFile failed: {output}")
    finally:
        lcms.cmsCloseProfile(profile)
        lcms.cmsFreeToneCurve(linear)

    print(output)
    return 0


if __name__ == "__main__":
    sys.exit(main())
